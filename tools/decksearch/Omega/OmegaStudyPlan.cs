using ShadowverseFan.KernelV3.Packs;

namespace ShadowverseFan.DeckSearch.Omega;

internal static class OmegaStudyPlan
{
    internal static int Prepare(string directory, int blocksPerDeck, int workers, int seed)
    {
        directory = Path.GetFullPath(directory);
        if (Directory.Exists(directory) && Directory.EnumerateFileSystemEntries(directory).Any())
            throw new InvalidDataException("A frozen study plan must use a new directory.");
        if (blocksPerDeck < 1 || workers is < 1 or > 128 || seed == 0) throw new ArgumentException("Invalid study plan.");
        Directory.CreateDirectory(directory);
        string root = Stage1SelfTest.FindGameRoot();
        var settings = OmegaTrainingPipeline.CreateStandardSubsetSettings(root);
        var pool = settings.LoadPool(root);
        OmegaTrainingPipeline.RequireStandardSubset(pool);
        var encoder = new OmegaEncoder(pool, new Dictionary<string, int>(StringComparer.Ordinal) { ["PAD"] = 0, ["UNK"] = 1 });
        var heldOut = OmegaTrainingPipeline.SelectHeldOutZeroShotCardIds(pool);
        int[][] cores = [[TacticalBenchmarkSuite.CardCocytus, TacticalBenchmarkSuite.CardDimensionClimb],
            [TacticalBenchmarkSuite.CardCarbuncle, TacticalBenchmarkSuite.CardKillerRoach]];
        if (cores.Any(core => core.Any(heldOut.Contains))) throw new InvalidDataException("Mechanism cores must use individually seen cards.");
        var exclusions = new TrainingExclusions(heldOut.Order().ToArray(), cores);
        OmegaResearchRun.WriteJson(Path.Combine(directory, "exclusions.json"), exclusions);
        var (train, holdout) = OmegaTrainingPipeline.BuildDisjointTrainAndHoldoutDecks(pool, pool.ToCardPoolView(), settings, encoder,
            heldOut, cores);
        string rosterPath = Path.Combine(directory, "rosters.json");
        OmegaResearchRun.WriteJson(rosterPath, new { train = train.Select(d => new { d.Key, d.Deck }),
            holdout = holdout.Select(d => new { d.Key, d.Deck }), heldOutCardIds = heldOut.Order(), heldOutCoreCombinations = cores });
        var seen = train.SelectMany(d => d.Deck.Cards).Select(c => c.cardId).ToHashSet();
        var profiles = encoder.SemanticProfiles;
        var rng = new Random(seed);
        var panels = new Dictionary<string, string>();
        foreach (string kind in new[] { "B", "C", "D" })
        {
            var decks = new List<TransferDeck>();
            foreach (var ai in settings.Ais)
            {
                var legalCores = cores.Where(core => core.All(id => !pool.AllCards[id].Clan.IsValid ||
                    pool.AllCards[id].Clan.Name == "中立" || pool.AllCards[id].Clan.Name == ai.LeaderClan)).ToArray();
                if (kind == "D" && legalCores.Length == 0) continue;
                var eligibleHeldOut = heldOut.Where(id => !pool.AllCards[id].Clan.IsValid || pool.AllCards[id].Clan.Name is "中立" ||
                    pool.AllCards[id].Clan.Name == ai.LeaderClan).Order().ToArray();
                if (kind == "C" && eligibleHeldOut.Length == 0) continue;
                var required = kind == "D" ? legalCores[0].ToDictionary(id => id, _ => 1) :
                    kind == "C" ? new Dictionary<int, int> { [eligibleHeldOut[0]] = 1 } : new Dictionary<int, int>();
                var constraints = new AiSettings { Id = ai.Id, LeaderClan = ai.LeaderClan, IncludeNeutral = ai.IncludeNeutral, RequiredCopies = required,
                    AllowedCardIds = kind == "B" ? seen.Order().ToArray() : ai.AllowedCardIds };
                var generator = new SynergyDeckGenerator(pool, pool.ToCardPoolView(), constraints, profiles);
                for (int family = 0; family < 3; family++)
                {
                    Candidate chosen = null;
                    for (int attempt = 0; attempt < 2048; attempt++)
                    {
                        var candidate = generator.SampleTabulaRasa(rng, .15 + family * .35, .2 + family * .3);
                        if (candidate == null || train.Any(t => OmegaTransferStudy.Overlap(t.Deck, candidate.Deck) >= .85) ||
                            decks.Any(d => OmegaEvidence.DeckKey(d.Deck) == candidate.Key)) continue;
                        chosen = candidate;
                        break;
                    }
                    if (chosen == null) throw new InvalidDataException($"Cannot isolate panel {kind}, {ai.LeaderClan}, family {family}.");
                    decks.Add(new(kind + "-" + ai.LeaderClan, OmegaEvidence.FrozenDeck(chosen.Deck)));
                }
            }
            var opponentGenerator = settings.Ais.Select(ai => new SynergyDeckGenerator(pool, pool.ToCardPoolView(), ai, profiles,
                extraExcludedCardIds: heldOut)).ToArray();
            var opponents = new List<TransferDeck>();
            foreach (var generator in opponentGenerator)
            {
                Candidate chosen = null;
                for (int attempt = 0; attempt < 1024; attempt++)
                {
                    var candidate = generator.SampleTabulaRasa(rng, .5, .5);
                    if (candidate != null && !train.Any(t => OmegaTransferStudy.Overlap(t.Deck, candidate.Deck) >= .85))
                    { chosen = candidate; break; }
                }
                if (chosen == null) throw new InvalidDataException("Cannot isolate a transfer opponent.");
                opponents.Add(new("opponent-" + generator.Clan, OmegaEvidence.FrozenDeck(chosen.Deck)));
            }
            var panel = new TransferPanel(kind, Seeds.Combine(seed, kind[0]), blocksPerDeck, workers, "rosters.json",
                decks.ToArray(), opponents.ToArray(), kind == "C" ? heldOut.Order().ToArray() : [], kind == "D" ? cores : []);
            string path = Path.Combine(directory, "panel-" + kind + ".json");
            OmegaResearchRun.WriteJson(path, panel);
            panels.Add(kind, OmegaResearchRun.HashFile(path));
        }
        OmegaResearchRun.WriteJson(Path.Combine(directory, "plan.json"), new { protocol = "omega-sealed-study-v1", seed, blocksPerDeck, workers,
            trainingSeeds = new[] { 20261203, 20261204, 20261205 }, exclusions,
            rulesSha256 = OmegaEvidence.Fingerprint(encoder.BuildAstBank()), rosterSha256 = OmegaResearchRun.HashFile(rosterPath),
            panels, runtime = OmegaEvidence.RuntimeIdentity() });
        ProgressDocLogger.Log("", "Frozen study plan " + directory);
        return 0;
    }
}
