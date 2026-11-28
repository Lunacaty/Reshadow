using System.Text.Json;
using ShadowverseFan.KernelV3.Packs;

namespace ShadowverseFan.DeckSearch.Omega;

internal sealed record TransferDeck(string Family, ConstructedDeck Deck);
internal sealed record TransferPanel(string Kind, int Seed, int BlocksPerDeck, int Workers,
    string TrainingRoster, TransferDeck[] Decks, TransferDeck[] Opponents, int[] UnseenCardIds = null,
    int[][] HeldOutCoreCombinations = null, string[] ExposureManifests = null);

internal static class OmegaTransferStudy
{
    public static int Run(string configPath, string challengerPath, string referencePath)
    {
        configPath = Path.GetFullPath(configPath);
        var panel = JsonSerializer.Deserialize<TransferPanel>(File.ReadAllText(configPath), SearchSettings.JsonOptions)
            ?? throw new InvalidDataException("Transfer panel is empty.");
        if (panel.Kind is not ("A" or "B" or "C" or "D") || panel.BlocksPerDeck < 1 || panel.Workers is < 1 or > 128
            || panel.Decks is not { Length: > 0 } || panel.Opponents is not { Length: > 0 })
            throw new ArgumentException("A transfer panel requires A/B/C/D, decks, opponents, blocks, and workers.");
        if (panel.Decks.Concat(panel.Opponents).Any(x => x.Deck == null || string.IsNullOrWhiteSpace(x.Family)))
            throw new ArgumentException("Every deck requires a family and a deck list.");

        string root = Stage1SelfTest.FindGameRoot();
        var settings = OmegaTrainingPipeline.CreateStandardSubsetSettings(root);
        var pools = Enumerable.Range(0, panel.Workers).Select(_ => settings.LoadPool(root)).ToArray();
        var views = pools.Select(p => p.ToCardPoolView()).ToArray();
        var encoder = new OmegaEncoder(pools[0]);
        var decks = panel.Decks.Select(x => ToCandidate(x.Deck, views[0])).ToArray();
        var opponents = panel.Opponents.Select(x => ToCandidate(x.Deck, views[0])).ToArray();
        string rosterPath = Path.GetFullPath(panel.TrainingRoster, Path.GetDirectoryName(configPath)!);
        using var roster = JsonDocument.Parse(File.ReadAllText(rosterPath));
        var training = roster.RootElement.GetProperty("train").EnumerateArray()
            .Select(x => x.GetProperty("deck").Deserialize<ConstructedDeck>(SearchSettings.JsonOptions)).ToArray();
        if (training.Length == 0) throw new InvalidDataException("Training roster is empty.");
        var trainingKeys = training.Select(d => ToCandidate(d, views[0]).Key).ToHashSet();
        if (decks.Concat(opponents).Any(d => trainingKeys.Contains(d.Key)))
            throw new InvalidDataException("The transfer panel reuses a training deck.");
        var trainingCards = training.SelectMany(d => d.Cards).Select(x => x.cardId).ToHashSet();
        var novelIds = (panel.UnseenCardIds ?? []).ToHashSet();
        if (panel.Kind == "B" && decks.Any(d => d.Deck.Cards.Any(c => !trainingCards.Contains(c.cardId))))
            throw new InvalidDataException("Panel B requires cards represented in the frozen training roster.");
        if (panel.Kind == "C" && (novelIds.Count == 0 || novelIds.Overlaps(trainingCards)
            || !decks.Any(d => d.Deck.Cards.Any(c => novelIds.Contains(c.cardId)))))
            throw new InvalidDataException("Panel C requires held-out cards present in test decks and absent from the training roster.");
        var overlaps = panel.Decks.Select(d => training.Max(t => Overlap(d.Deck, t))).ToArray();
        if (panel.Kind is "B" or "D" && overlaps.Any(n => n >= 0.85))
            throw new InvalidDataException("A test deck shares at least 85% of its cards with a training deck.");
        var combinations = panel.HeldOutCoreCombinations ?? [];
        bool HasCore(ConstructedDeck deck, int[] core) => core.All(id => deck.Cards.Any(c => c.cardId == id));
        if (combinations.Any(c => c.Distinct().Count() < 2)
            || combinations.Any(c => training.Any(d => HasCore(d, c)))
            || (panel.Kind == "D" && decks.Any(d => !combinations.Any(c => HasCore(d.Deck, c)))))
            throw new InvalidDataException("Held-out combinations must occur on the test side and be absent from the training roster.");
        var evidence = new Dictionary<string, string>();
        var exposed = new HashSet<int>();
        foreach (string relative in panel.ExposureManifests ?? [])
        {
            string path = Path.GetFullPath(relative, Path.GetDirectoryName(configPath)!);
            using var metrics = JsonDocument.Parse(File.ReadAllText(path));
            exposed.UnionWith(metrics.RootElement.GetProperty("recordedExposureCardIds").EnumerateArray().Select(x => x.GetInt32()));
            evidence.Add(relative, OmegaResearchRun.HashFile(path));
        }
        var knownExposure = novelIds.Where(exposed.Contains).Order().ToArray();

        string run = OmegaResearchRun.CreateRunDirectory(root, "transfer");
        string candidate = Path.Combine(run, "candidate.rnet");
        string reference = Path.Combine(run, "reference.rnet");
        File.Copy(challengerPath, candidate);
        File.Copy(referencePath, reference);
        using var model = new NativeSimdInferencer(candidate);
        using var refModel = new NativeSimdInferencer(reference);
        if (model.NumCards != encoder.NumCards || refModel.NumCards != encoder.NumCards)
            throw new InvalidDataException("Transfer weights must match the test card bank.");
        var results = new TransferBlock[checked(decks.Length * panel.BlocksPerDeck)];
        Parallel.For(0, pools.Length, w =>
        {
            for (int i = w; i < results.Length; i += pools.Length)
            {
                int di = i / panel.BlocksPerDeck;
                int block = i % panel.BlocksPerDeck;
                int oi = (di + block) % opponents.Length;
                int seed = Seeds.Combine(panel.Seed, i);
                var ours = decks[di];
                var foe = opponents[oi];
                results[i] = new(panel.Decks[di].Family, ours.Key, foe.Key, seed, Play(model), Play(refModel));

                int[] Play(IOmegaInferencer inf)
                {
                    var scores = new int[2];
                    for (int first = 0; first < 2; first++)
                    {
                        var pilot = new GumbelSearchPilot(pools[w], encoder, inf, ours.Deck,
                            simulationBudget: 8, enableExactLethalVerifier: false);
                        var opponent = new GumbelSearchPilot(pools[w], encoder, refModel, foe.Deck,
                            simulationBudget: 8, enableExactLethalVerifier: false);
                        (_, scores[first]) = OmegaTrainingPipeline.PlayAndRecordMatch(
                            pools[w], views[w], null, ours, foe, pilot, opponent, seed, first);
                    }
                    return scores;
                }
            }
        });

        var groups = results.GroupBy(x => x.Family, StringComparer.Ordinal).Select(group =>
        {
            var values = group.Where(x => x.Valid).Select(x => (x.Difference.Value + 1) / 2).ToArray();
            var ci = EmpiricalBernstein.Compute(values, 0.05 / panel.Decks.Select(d => d.Family).Distinct().Count());
            return new { family = group.Key, ci, difference = 2 * ci.Mean - 1,
                lower95 = 2 * ci.Low95 - 1, upper95 = 2 * ci.High95 - 1,
                invalidBlocks = group.Count() - values.Length };
        }).ToArray();
        var status = groups.Any(g => g.invalidBlocks > 0 || g.upper95 <= -0.03) || (panel.Kind == "C" && knownExposure.Length > 0) ? "failed"
            : groups.All(g => g.lower95 > -0.03) && (panel.Kind != "C" || evidence.Count > 0) ? "passed" : "insufficient-precision";
        var ranking = results.GroupBy(x => x.Deck).Where(g => g.All(x => x.Valid)).Select(g => new
        {
            deck = g.Key, candidateScore = g.Average(x => x.CandidateScore), referenceScore = g.Average(x => x.ReferenceScore)
        }).OrderByDescending(x => x.candidateScore).ToArray();
        var refRank = ranking.OrderByDescending(x => x.referenceScore).ToArray();
        int concordant = 0, discordant = 0, tiesCandidate = 0, tiesReference = 0;
        for (int i = 0; i < ranking.Length; i++)
            for (int j = i + 1; j < ranking.Length; j++)
            {
                int a = ranking[i].candidateScore.CompareTo(ranking[j].candidateScore);
                int b = ranking[i].referenceScore.CompareTo(ranking[j].referenceScore);
                if (a * b > 0) concordant++;
                else if (a * b < 0) discordant++;
                else if (a == 0 && b != 0) tiesCandidate++;
                else if (b == 0 && a != 0) tiesReference++;
            }
        double denominator = Math.Sqrt((concordant + discordant + (double)tiesCandidate)
            * (concordant + discordant + (double)tiesReference));
        OmegaResearchRun.WriteJson(Path.Combine(run, "transfer-report.json"), new
        {
            protocol = "frozen-transfer-v1", panel, status, groups, results, overlaps,
            recordedExposureEvidence = evidence, recordedExposureOfDeclaredUnseen = knownExposure,
            initialNovelCopies = decks.Select(d => new
            {
                d.Key, copies = d.Deck.Cards.Where(x => novelIds.Contains(x.cardId)).Sum(x => x.count),
                size = d.Deck.Cards.Sum(x => x.count)
            }),
            ranking, rankingKendallTau = denominator == 0 ? (double?)null : (concordant - discordant) / denominator,
            topThreeOverlap = ranking.Take(3).Select(x => x.deck).Intersect(refRank.Take(3).Select(x => x.deck)).Count(),
            selectedDeckReferenceRegret = ranking.Length == 0 ? (double?)null : refRank[0].referenceScore - ranking[0].referenceScore,
            trainingRosterSha256 = OmegaResearchRun.HashFile(rosterPath),
            panelSha256 = OmegaResearchRun.HashFile(configPath),
            candidateSha256 = OmegaResearchRun.HashFile(candidate),
            referenceSha256 = OmegaResearchRun.HashFile(reference)
        });
        ProgressDocLogger.Log("", $"Transfer {panel.Kind}: {status}. {run}");
        return status == "passed" ? 0 : status == "insufficient-precision" ? 2 : 1;
    }

    internal static Candidate ToCandidate(ConstructedDeck deck, CardPool pool)
    {
        var profile = DeckRuleResolver.ResolveAndValidate(deck, pool);
        if (!profile.IsValid) throw new InvalidDataException($"Illegal deck {deck.Name} ({deck.LeaderClan}).");
        string key = deck.LeaderClan + "|" + string.Join(",", deck.Cards.OrderBy(x => x.cardId)
            .Select(x => $"{x.cardId}:{x.count}")) + "|" + string.Join(",", deck.ChosenExtraClans.Order());
        return new(new AiSettings { Id = key, LeaderClan = deck.LeaderClan }, deck, profile, key);
    }

    internal static double Overlap(ConstructedDeck a, ConstructedDeck b)
    {
        if (a.LeaderClan != b.LeaderClan) return 0;
        var other = b.Cards.ToDictionary(x => x.cardId, x => x.count);
        return a.Cards.Sum(x => Math.Min(x.count, other.GetValueOrDefault(x.cardId))) /
            (double)Math.Max(a.Cards.Sum(x => x.count), b.Cards.Sum(x => x.count));
    }

    private sealed record TransferBlock(string Family, string Deck, string Opponent, int Seed, int[] Candidate, int[] Reference)
    {
        public bool Valid => Candidate.Concat(Reference).All(w => w is 0 or 1 or -2);
        public double CandidateScore => Candidate.Average(Score);
        public double ReferenceScore => Reference.Average(Score);
        public double? Difference => Valid ? CandidateScore - ReferenceScore : null;
        private static double Score(int winner) => winner == 0 ? 1 : winner == 1 ? 0 : 0.5;
    }
}
