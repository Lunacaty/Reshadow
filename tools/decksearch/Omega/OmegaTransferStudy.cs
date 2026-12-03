using System.Text.Json;
using ShadowverseFan.KernelV3.Packs;

namespace ShadowverseFan.DeckSearch.Omega;

internal sealed record TransferDeck(string Family, ConstructedDeck Deck);
internal sealed record TransferPanel(string Kind, int Seed, int BlocksPerDeck, int Workers,
    string TrainingRoster, TransferDeck[] Decks, TransferDeck[] Opponents, int[] UnseenCardIds = null,
    int[][] HeldOutCoreCombinations = null, string[] ExposureManifests = null,
    bool RuleAblations = false, int RuleAblationBlocks = 0, string[] EnabledPacks = null);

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
        if (panel.EnabledPacks is { Length: > 0 })
            settings = settings with { EnabledPacks = panel.EnabledPacks };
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
        string exposureBundle = Environment.GetEnvironmentVariable("OMEGA_EXPOSURE_BUNDLE");
        string[] exposurePaths = panel.ExposureManifests ?? [];
        if (!string.IsNullOrWhiteSpace(exposureBundle))
        {
            if (exposurePaths.Length != 0) throw new InvalidDataException("Multiple exposure manifest providers.");
            exposurePaths = JsonSerializer.Deserialize<string[]>(File.ReadAllText(exposureBundle))
                ?? throw new InvalidDataException("Empty exposure bundle.");
        }
        bool completeExposure = exposurePaths.Length > 0;
        bool completeGradientIsolation = exposurePaths.Length > 0, recordedGradientExposure = false;
        bool completeCoreExposure = exposurePaths.Length > 0, recordedCoreExposure = false;
        foreach (string relative in exposurePaths)
        {
            string path = Path.GetFullPath(relative, Path.GetDirectoryName(configPath)!);
            using var metrics = JsonDocument.Parse(File.ReadAllText(path));
            exposed.UnionWith(metrics.RootElement.GetProperty("recordedExposureCardIds").EnumerateArray().Select(x => x.GetInt32()));
            completeExposure &= OmegaExposureAudit.IsComplete(metrics.RootElement,
                OmegaResearchRun.HashFile(challengerPath), OmegaResearchRun.HashFile(Path.ChangeExtension(challengerPath, ".pt")),
                OmegaResearchRun.HashFile(rosterPath), OmegaResearchRun.HashFile(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(challengerPath))!,
                    Path.GetFileNameWithoutExtension(challengerPath) + "_base_vocab.json")));
            if (panel.Kind == "C")
            {
                completeGradientIsolation &= OmegaExposureAudit.GradientIsolationComplete(metrics.RootElement, novelIds);
                recordedGradientExposure |= metrics.RootElement.TryGetProperty("gradientIsolationStatus", out var gradientStatus) &&
                    gradientStatus.GetString() == "failed";
            }
            if (panel.Kind == "D")
            {
                completeCoreExposure &= OmegaExposureAudit.CoreIsolationComplete(metrics.RootElement, combinations);
                recordedCoreExposure |= metrics.RootElement.TryGetProperty("heldOutCoreExposures", out var coreEvidence) &&
                    coreEvidence.ValueKind == JsonValueKind.Array && coreEvidence.EnumerateArray().Any(core =>
                        core.ValueKind == JsonValueKind.Object && core.TryGetProperty("rows", out var rows) &&
                        rows.TryGetInt32(out int n) && n > 0);
            }
            evidence.Add(path, OmegaResearchRun.HashFile(path));
        }
        var knownExposure = novelIds.Where(exposed.Contains).Order().ToArray();
        if (panel.RuleAblations && (panel.Kind != "C" || novelIds.Count < 2 || knownExposure.Length != 0 ||
            recordedGradientExposure || !(completeExposure && completeGradientIsolation)))
            throw new InvalidDataException("Rule ablations require physically isolated panel-C cards with verified training exposure evidence.");

        string run = OmegaResearchRun.CreateRunDirectory(root, "transfer");
        string candidate = Path.Combine(run, "candidate.rnet");
        string reference = Path.Combine(run, "reference.rnet");
        using var candidateSnapshot = new OmegaFrozenModel(root, run, "candidate", challengerPath, encoder);
        using var referenceSnapshot = new OmegaFrozenModel(root, run, "reference", referencePath, encoder);
        var model = candidateSnapshot.Model;
        var refModel = referenceSnapshot.Model;
        if (model.NumCards != encoder.NumCards || refModel.NumCards != encoder.NumCards)
            throw new InvalidDataException("Transfer weights must match the test card bank.");
        var gamesWithNovelPlay = new int[2];
        var results = new TransferBlock[checked(decks.Length * panel.BlocksPerDeck)];
        var schedule = Enumerable.Range(0, results.Length).Select(i =>
        {
            int di = i / panel.BlocksPerDeck, block = i % panel.BlocksPerDeck;
            var ours = decks[di]; var foe = opponents[(di + block) % opponents.Length];
            return new OmegaScheduleBlock(i, Seeds.Combine(panel.Seed, i), ours.Key, foe.Key, ours.Deck.LeaderClan, foe.Deck.LeaderClan);
        }).ToArray();
        using var journal = OmegaEvidence.OpenDuel(Path.Combine(run, "duels", "transfer"), "candidate", "reference", schedule,
            [configPath, rosterPath, .. evidence.Keys, .. candidateSnapshot.Artifacts, .. referenceSnapshot.Artifacts], decks.Concat(opponents).ToArray());
        // A common frozen reference is one shared paired control, not a new
        // independent sample for every training seed. Its cost is paid once.
        string cacheRoot = Environment.GetEnvironmentVariable("OMEGA_REFERENCE_CACHE");
        var referenceInputs = new { protocol = "transfer-common-reference-v1", schedule,
            panel = OmegaResearchRun.HashFile(configPath), roster = OmegaResearchRun.HashFile(rosterPath),
            artifacts = referenceSnapshot.Artifacts.Select(OmegaResearchRun.HashFile).ToArray(),
            simulations = 8, exactLethal = false, maxDecisions = 900,
            decks = decks.Concat(opponents).Select(OmegaEvidence.DescribeDeck).ToArray(),
            runtime = OmegaEvidence.RuntimeIdentity(new HashSet<string>(StringComparer.Ordinal) { "OMEGA_EXPOSURE_BUNDLE", "OMEGA_REFERENCE_CACHE" }) };
        string referenceKey = OmegaEvidence.Fingerprint(referenceInputs);
        using var referenceJournal = string.IsNullOrWhiteSpace(cacheRoot) ? null :
            new OmegaDuelJournal(Path.Combine(cacheRoot, referenceKey), referenceKey, gamesPerBlock: 2);
        if (referenceJournal != null) OmegaResearchRun.WriteJson(Path.Combine(referenceJournal.EvidenceDirectory, "inputs.json"), referenceInputs);
        string rules = OmegaReplayTrace.Rules(pools[0]);
        int newlyPlayedReferenceGames = 0;
        Parallel.ForEachAsync(Enumerable.Range(0, pools.Length), new ParallelOptions { MaxDegreeOfParallelism = pools.Length }, async (w, workerCancellation) =>
        {
            for (int i = w; i < results.Length; i += pools.Length)
            {
                int di = i / panel.BlocksPerDeck;
                int block = i % panel.BlocksPerDeck;
                int oi = (di + block) % opponents.Length;
                int seed = Seeds.Combine(panel.Seed, i);
                var ours = decks[di];
                var foe = opponents[oi];
                var fixture = schedule[i];
                var blockResult = journal.Restore(fixture);
                if (blockResult == null)
                {
                    var watch = System.Diagnostics.Stopwatch.StartNew();
                    var replays = new List<OmegaReplayReference>(4);
                    int[] actual = await Play(model, "candidate", journal.EvidenceDirectory, replays).ConfigureAwait(false);
                    var referenceBlock = referenceJournal?.Restore(fixture);
                    if (referenceBlock == null)
                    {
                        var controlTraces = new List<OmegaReplayReference>(2);
                        var controlTimer = System.Diagnostics.Stopwatch.StartNew();
                        int[] controlWinners = await Play(refModel, "reference", referenceJournal?.EvidenceDirectory ?? journal.EvidenceDirectory,
                            controlTraces).ConfigureAwait(false);
                        Interlocked.Add(ref newlyPlayedReferenceGames, 2);
                        referenceBlock = new(i, seed, ours.Key, foe.Key, fixture.ClanA, fixture.ClanB,
                            controlWinners, controlTimer.Elapsed.TotalSeconds, controlTraces.ToArray());
                        referenceJournal?.Commit(referenceBlock);
                    }
                    replays.AddRange(referenceBlock.Replays.Select(r => referenceJournal == null ? r :
                        OmegaReplayTrace.Import(referenceJournal.EvidenceDirectory, journal.EvidenceDirectory, r)));
                    int[] control = referenceBlock.Winners;
                    blockResult = new(i, seed, ours.Key, foe.Key, fixture.ClanA, fixture.ClanB,
                        [.. actual, .. control], watch.Elapsed.TotalSeconds, replays.ToArray());
                    journal.Commit(blockResult);
                }
                if (novelIds.Count != 0 && blockResult.Replays is { Length: 4 })
                    for (int game = 0; game < blockResult.Replays.Length; game++)
                        if (blockResult.Replays[game] is { } replay &&
                            OmegaReplayTrace.PlayedAny(journal.EvidenceDirectory, replay, novelIds))
                            Interlocked.Increment(ref gamesWithNovelPlay[game / 2]);
                results[i] = new(panel.Decks[di].Family, ours.Key, foe.Key, seed,
                    blockResult.Winners[..2], blockResult.Winners[2..]);

                async Task<int[]> Play(IOmegaInferencer inf, string role, string traceDirectory, List<OmegaReplayReference> replays)
                {
                    var scores = new int[2];
                    for (int first = 0; first < 2; first++)
                    {
                        var pilot = new GumbelSearchPilot(pools[w], encoder, inf, ours.Deck,
                            simulationBudget: 8, enableExactLethalVerifier: false);
                        var opponent = new GumbelSearchPilot(pools[w], encoder, refModel, foe.Deck,
                            simulationBudget: 8, enableExactLethalVerifier: false);
                        var trace = new OmegaReplayTrace();
                        (_, scores[first]) = await OmegaTrainingPipeline.PlayAndRecordMatchAsync(
                            pools[w], views[w], null, ours, foe, pilot, opponent, seed, first, replayTrace: trace).ConfigureAwait(false);
                        replays.Add(trace.Save(traceDirectory, $"{i:D8}-{role}-{first}", rules,
                            ours, foe, seed, first, 900, scores[first]));
                    }
                    return scores;
                }
            }
        }).GetAwaiter().GetResult();
        candidateSnapshot.RequireHealthy();
        referenceSnapshot.RequireHealthy();

        var groups = results.GroupBy(x => x.Family, StringComparer.Ordinal).Select(group =>
        {
            var values = group.Where(x => x.Valid).Select(x => (x.Difference.Value + 1) / 2).ToArray();
            var ci = EmpiricalBernstein.Compute(values, 0.05 / panel.Decks.Select(d => d.Family).Distinct().Count());
            return new { family = group.Key, ci, difference = 2 * ci.Mean - 1,
                lower95 = 2 * ci.Low95 - 1, upper95 = 2 * ci.High95 - 1,
                invalidBlocks = group.Count() - values.Length };
        }).ToArray();
        bool failedIsolation = panel.Kind == "C" && (knownExposure.Length > 0 || recordedGradientExposure) || panel.Kind == "D" && recordedCoreExposure;
        bool missingIsolation = panel.Kind == "C" && !(completeExposure && completeGradientIsolation) || panel.Kind == "D" && !(completeExposure && completeCoreExposure);
        var status = groups.Any(g => g.invalidBlocks > 0 || g.upper95 <= -0.03) || failedIsolation ? "failed"
            : missingIsolation ? "missing-evidence"
            : groups.All(g => g.lower95 > -0.03) ? "passed" : "insufficient-precision";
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
            candidateBackend = model.BackendName, referenceBackend = refModel.BackendName,
            candidateCounters = (model as ManagedCudaInferencer)?.Counters,
            referenceCounters = (refModel as ManagedCudaInferencer)?.Counters,
            commonReference = new { enabled = referenceJournal != null, referenceKey, newlyPlayedReferenceGames,
                reusedReferenceGames = (referenceJournal?.RestoredBlocks ?? 0) * 2,
                interpretation = "shared paired control across candidates; never count cache hits as newly played games" },
            recordedExposureEvidence = evidence, completeExposureAudit = completeExposure,
            completeGradientIsolation, recordedGradientExposure,
            completeCoreExposureAudit = completeCoreExposure, recordedCoreExposure,
            recordedExposureOfDeclaredUnseen = knownExposure,
            gamesPlayingNovelCards = new { candidate = gamesWithNovelPlay[0], reference = gamesWithNovelPlay[1] },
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
        if (panel.RuleAblations)
            RunRuleAblations(root, run, panel, pools, encoder, decks, opponents, challengerPath, novelIds, configPath);
        ProgressDocLogger.Log("", $"Transfer {panel.Kind}: {status}. {run}");
        return status == "passed" ? 0 : status == "insufficient-precision" ? 2 : 1;
    }

    private static void RunRuleAblations(string root, string run, TransferPanel panel, CardPoolRuntime[] pools,
        OmegaEncoder encoder, Candidate[] decks, Candidate[] opponents, string weights, HashSet<int> novelIds, string configPath)
    {
        string checkpoint = Path.ChangeExtension(weights, ".pt");
        if (!File.Exists(checkpoint)) throw new FileNotFoundException("Rule ablations require the frozen policy checkpoint.", checkpoint);
        string bank = Path.Combine(run, "rule-ablation-bank.json");
        encoder.SaveAstBankJson(bank);
        var indices = novelIds.Order().Select(id => encoder.CardIdToIndex[id].ToString()).ToArray();
        var population = decks.Concat(opponents).DistinctBy(deck => deck.Key).ToArray();
        int clans = population.Select(deck => deck.Deck.LeaderClan).Distinct().Count();
        int strata = clans * (clans + 1) / 2;
        int minimum = OmegaEvaluationProtocol.BlocksForHoeffdingRadius(strata, .03);
        int blocks = panel.RuleAblationBlocks == 0 ? minimum : panel.RuleAblationBlocks;
        if (blocks < strata) throw new ArgumentOutOfRangeException(nameof(panel.RuleAblationBlocks));
        string script = Path.Combine(Directory.GetParent(root)!.FullName, "tools", "reshadow_omega", "omega_core.py");
        string Export(string candidate, bool ablate)
        {
            string target = Path.Combine(run, candidate + ".rnet");
            var args = new List<string> { script, "--mode", "adapt", "--ast-bank", bank,
                "--ckpt", checkpoint, "--rnet", target, "--unseen-id-only", "--zero-shot-indices" };
            args.AddRange(indices);
            if (ablate) args.AddRange(["--rule-ablation", candidate]);
            Stage3SelfTest.RunPython(args);
            return target;
        }
        string fullPath = Export("full-ast", false);
        using var full = new NativeSimdInferencer(fullPath);
        var reports = new Dictionary<string, AblationMatchupSummary>();
        foreach (string controlName in new[] { "attributes", "shuffled" })
        {
            string controlPath = Export(controlName, true);
            using var control = new NativeSimdInferencer(controlPath);
            reports[controlName] = OmegaTrainingPipeline.EvaluatePairedDuel("full-ast", controlName, pools,
                population, blocks, panel.Seed, (rt, deck) => new OmegaHistoryPilot(encoder, full),
                (rt, deck) => new OmegaHistoryPilot(encoder, control),
                evidenceDirectory: Path.Combine(run, "duels", "rule-ablation", controlName),
                evidenceFiles: [configPath, checkpoint, bank, script, fullPath, controlPath]);
        }
        OmegaResearchRun.WriteJson(Path.Combine(run, "rule-ablation-report.json"), new
        {
            protocol = OmegaEvaluationProtocol.Version,
            novelCardIds = novelIds.Order(), blocks, minimumBlocksAtThreePercentagePoints = minimum,
            precision = blocks < minimum ? "screening" : "registered-precision",
            candidateDecksWithNovelCards = decks.Count(d => d.Deck.Cards.Any(c => novelIds.Contains(c.cardId))),
            comparisons = reports
        });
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
