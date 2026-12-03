using System.Collections.Concurrent;
using System.Diagnostics;

namespace ShadowverseFan.DeckSearch.Omega;

// The performance workload calls the ecology pair executor itself, including
// its two-seat pairing, forced-action shortcut and durable result journal.
internal static class OmegaMatrixWork
{
    internal static int Run(string weights, string output, int games, int workers, int seed)
    {
        if (games < 2 || games % 2 != 0 || workers is < 1 or > 128 || seed == 0)
            throw new ArgumentException("Matrix work requires a positive even game budget.");
        output = Path.GetFullPath(output);
        Directory.CreateDirectory(output);
        string root = Stage1SelfTest.FindGameRoot();
        var settings = OmegaTrainingPipeline.CreateStandardSubsetSettings(root);
        var pools = Enumerable.Range(0, Math.Min(workers, games / 2)).Select(_ => settings.LoadPool(root)).ToArray();
        OmegaTrainingPipeline.RequireStandardSubset(pools[0]);
        var encoder = new OmegaEncoder(pools[0]);
        var (_, holdout) = OmegaTrainingPipeline.BuildDisjointTrainAndHoldoutDecks(pools[0], pools[0].ToCardPoolView(),
            settings, encoder, OmegaTrainingPipeline.SelectHeldOutZeroShotCardIds(pools[0]));
        var byKey = holdout.ToDictionary(d => d.Key);
        var jobs = OmegaEvaluationProtocol.BuildSchedule(holdout, games / 2, 0, seed)
            .Select(block => new OmegaPairJob(byKey[block.DeckA], byKey[block.DeckB], block.Seed)).ToArray();
        using var frozen = new OmegaFrozenModel(root, output, "frozen", weights, encoder);
        using var telemetry = new OmegaTiming();
        using var process = Process.GetCurrentProcess();
        var cpu = process.TotalProcessorTime;
        long allocated = GC.GetTotalAllocatedBytes();
        var watch = Stopwatch.StartNew();
        var scores = new ConcurrentDictionary<(string A, string B), List<double>>();
        var blocks = new ConcurrentBag<OmegaDuelBlock>();
        int invalid = 0;
        int completed = OmegaPairEvaluation.Run(pools, encoder, encoder.SemanticProfiles.ToDictionary(), frozen.Model,
            jobs, 8, 900, scores, Path.Combine(output, "duels"), "matrix", ref invalid, default,
            onBlock: blocks.Add, recordReplays: true);
        frozen.RequireHealthy();
        OmegaResearchRun.WriteJson(Path.Combine(output, "matrix-work.json"), new
        {
            protocol = "ecology-matrix-work-v1", games, completedGames = completed, invalidPairs = invalid,
            workers = pools.Length, seed, simulations = 8, seconds = watch.Elapsed.TotalSeconds,
            cpuSeconds = (process.TotalProcessorTime - cpu).TotalSeconds,
            allocatedBytes = GC.GetTotalAllocatedBytes() - allocated,
            blocks = blocks.OrderBy(b => b.Index).ToArray(), counters = (frozen.Model as ManagedCudaInferencer)?.Counters,
            timing = telemetry.Snapshot(), bankSha256 = OmegaEvidence.Fingerprint(encoder.BuildAstBank()),
            weights = frozen.Model.WeightFingerprint
        });
        return invalid == 0 && completed == games ? 0 : 2;
    }
}
