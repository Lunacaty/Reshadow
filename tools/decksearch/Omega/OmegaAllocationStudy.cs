using System.Collections.Concurrent;
using System.Diagnostics;

namespace ShadowverseFan.DeckSearch.Omega;

internal static class OmegaAllocationStudy
{
    internal static int Run(string weights, int pairsPerCell, int workers, int seed)
    {
        if (pairsPerCell < 1 || workers is < 1 or > 128 || seed == 0) throw new ArgumentException("Invalid allocation budget.");
        string root = Stage1SelfTest.FindGameRoot();
        string run = OmegaResearchRun.CreateRunDirectory(root, "allocation-study");
        var settings = OmegaTrainingPipeline.CreateStandardSubsetSettings(root);
        var pools = Enumerable.Range(0, workers).Select(_ => settings.LoadPool(root)).ToArray();
        var encoder = new OmegaEncoder(pools[0]);
        var profiles = encoder.SemanticProfiles.ToDictionary();
        var (training, holdout) = OmegaTrainingPipeline.BuildDisjointTrainAndHoldoutDecks(pools[0], pools[0].ToCardPoolView(),
            settings, encoder, OmegaTrainingPipeline.SelectHeldOutZeroShotCardIds(pools[0]));
        var candidates = training.GroupBy(d => d.Deck.LeaderClan).SelectMany(g => g.Take(2)).ToArray();
        var panel = holdout.GroupBy(d => d.Deck.LeaderClan).Select(g => g.First()).ToArray();
        var cells = candidates.SelectMany((candidate, ci) => panel.Select(opponent => (Candidate: candidate, Opponent: opponent, Index: ci))).ToArray();
        using var frozen = new OmegaFrozenModel(root, run, "frozen", weights, encoder);
        var identity = new { protocol = "allocation-budget-comparison-v1", pairsPerCell, seed,
            rosters = candidates.Concat(panel).Select(OmegaEvidence.DescribeDeck).ToArray(),
            artifacts = frozen.Artifacts.Select(OmegaResearchRun.HashFile).ToArray(), runtime = OmegaEvidence.RuntimeIdentity() };
        string evidence = Path.Combine(run, OmegaEvidence.Fingerprint(identity));
        OmegaResearchRun.WriteJson(Path.Combine(run, "inputs.json"), identity);
        var reports = new List<object>();
        var rankings = new Dictionary<string, int[]>();
        int invalid = 0;
        foreach (string mode in new[] { "uniform", "adaptive" })
        {
            var cache = new ConcurrentDictionary<(string A, string B), List<double>>();
            var visits = new int[cells.Length];
            int budget = cells.Length * pairsPerCell;
            var watch = Stopwatch.StartNew();
            for (int allocated = 0, wave = 0; allocated < budget; wave++)
            {
                int count = Math.Min(Math.Max(8, workers * 4), budget - allocated);
                int[] chosen;
                if (mode == "uniform") chosen = Enumerable.Range(allocated, count).Select(i => i % cells.Length).ToArray();
                else chosen = OmegaAdaptiveAllocation.Allocate(cells.Select(cell => new OmegaAllocationCell(cell.Index,
                    cell.Candidate.Deck.LeaderClan, cell.Candidate.Key + "|" + cell.Opponent.Key, 1.0 / panel.Length,
                    cache.TryGetValue((cell.Candidate.Key, cell.Opponent.Key), out var values) ? values.Order().ToArray() : [], 1)).ToArray(),
                    count, Seeds.Combine(seed, wave));
                var jobs = chosen.Select(index => new OmegaPairJob(cells[index].Candidate, cells[index].Opponent,
                    OmegaAdaptiveAllocation.PairSeed(seed, cells[index].Candidate.Key, cells[index].Opponent.Key, visits[index]++))).ToArray();
                OmegaResearchRun.WriteJson(Path.Combine(run, $"{mode}-wave-{wave:D5}.json"), jobs.Select(j => new { j.Seed,
                    a = j.A.Key, b = j.B.Key }).ToArray());
                OmegaPairEvaluation.Run(pools, encoder, profiles, frozen.Model, jobs, 8, 900, cache,
                    evidence, mode + "-" + wave, ref invalid, default);
                if (invalid != 0) throw new InvalidDataException("Allocation wave contains invalid pairs; raw attempts remain in the journal.");
                allocated += count;
            }
            var ranking = candidates.Select((candidate, index) => new { index, candidate.Key,
                score = panel.Average(opponent => cache[(candidate.Key, opponent.Key)].Average()) }).OrderByDescending(x => x.score).ToArray();
            rankings[mode] = ranking.Select(x => x.index).ToArray();
            reports.Add(new { mode, requestedPairs = budget, seconds = watch.Elapsed.TotalSeconds, visits, ranking });
        }
        // Independent terminal panel does not reuse any screening seed or adaptive stopping decision.
        var terminal = new ConcurrentDictionary<(string A, string B), List<double>>();
        var finalJobs = cells.SelectMany(cell => Enumerable.Range(0, Math.Max(4, pairsPerCell)).Select(pair =>
            new OmegaPairJob(cell.Candidate, cell.Opponent, OmegaAdaptiveAllocation.PairSeed(Seeds.Combine(seed, 19501),
                cell.Candidate.Key, cell.Opponent.Key, pair)))).ToArray();
        OmegaPairEvaluation.Run(pools, encoder, profiles, frozen.Model, finalJobs, 8, 900, terminal,
            evidence, "independent-terminal-panel", ref invalid, default);
        if (invalid != 0) throw new InvalidDataException("Independent terminal panel contains invalid pairs.");
        double Value(int index) => panel.Average(opponent => terminal[(candidates[index].Key, opponent.Key)].Average());
        double best = Enumerable.Range(0, candidates.Length).Max(Value);
        var assessment = rankings.Select(entry => new { mode = entry.Key, selected = candidates[entry.Value[0]].Key,
            independentScore = Value(entry.Value[0]), selectionRegret = best - Value(entry.Value[0]) }).ToArray();
        frozen.RequireHealthy();
        OmegaResearchRun.WriteJson(Path.Combine(run, "allocation-report.json"), new { identity, reports, assessment,
            invalidPairs = invalid, counters = (frozen.Model as ManagedCudaInferencer)?.Counters,
            status = invalid == 0 ? "completed-development-comparison" : "invalid-pairs" });
        ProgressDocLogger.Log("", "Allocation study " + run);
        return invalid == 0 ? 0 : 2;
    }
}
