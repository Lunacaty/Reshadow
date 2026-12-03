using System.Diagnostics;
using System.Text.Json;
using ShadowverseFan.KernelV3.Packs;

namespace ShadowverseFan.DeckSearch.Omega;

// A process owns its immutable predictors and worker pools for the entire work item.
internal static class OmegaSelfPlayWork
{
    internal static int Run(string sourceRun, string current, string anchor, string output,
        int games, int firstEpisode, int workers, int seed)
    {
        if (games < 1 || firstEpisode < 0 || workers is < 1 or > 128 || seed == 0)
            throw new ArgumentException("Invalid complete-episode work budget.");
        sourceRun = Path.GetFullPath(sourceRun);
        output = Path.GetFullPath(output);
        Directory.CreateDirectory(Path.GetDirectoryName(output)!);
        string root = Stage1SelfTest.FindGameRoot();
        string repository = Directory.GetParent(root)!.FullName;
        var settings = OmegaTrainingPipeline.CreateStandardSubsetSettings(root);
        var pools = Enumerable.Range(0, workers).Select(_ => settings.LoadPool(root)).ToArray();
        OmegaTrainingPipeline.RequireStandardSubset(pools[0]);
        string bankPath = Path.Combine(sourceRun, "sv2_01_ast_bank.json");
        var bank = JsonSerializer.Deserialize<ExportedAstBank>(File.ReadAllText(bankPath), SearchSettings.JsonOptions)
            ?? throw new InvalidDataException("Missing frozen source bank.");
        var encoder = new OmegaEncoder(pools[0], bank.TokenVocab);
        if (OmegaEvidence.Fingerprint(bank) != OmegaEvidence.Fingerprint(encoder.BuildAstBank()))
            throw new InvalidDataException("Self-play work changed the source rule bank or vocabulary.");
        string rosterPath = Path.Combine(sourceRun, "rosters.json");
        using var roster = JsonDocument.Parse(File.ReadAllText(rosterPath));
        var decks = roster.RootElement.GetProperty("train").EnumerateArray().Select(x =>
            OmegaTransferStudy.ToCandidate(x.GetProperty("deck").Deserialize<ConstructedDeck>(SearchSettings.JsonOptions),
                pools[0].ToCardPoolView())).ToArray();
        var heldOut = roster.RootElement.GetProperty("heldOutCardIds").EnumerateArray().Select(x => x.GetInt32()).ToHashSet();
        var cores = roster.RootElement.GetProperty("heldOutCoreCombinations").Deserialize<int[][]>() ?? [];
        if (decks.Length == 0) throw new InvalidDataException("Self-play work requires frozen training rosters.");
        string artifactDirectory = output + ".models";
        Directory.CreateDirectory(artifactDirectory);
        using var currentSnapshot = new OmegaFrozenModel(root, artifactDirectory, "current", current, encoder);
        using var anchorSnapshot = Path.GetFullPath(current) == Path.GetFullPath(anchor) ? null :
            new OmegaFrozenModel(root, artifactDirectory, "anchor", anchor, encoder);
        var historical = anchorSnapshot ?? currentSnapshot;
        using var telemetry = new OmegaTiming();
        using var process = Process.GetCurrentProcess();
        var cpu = process.TotalProcessorTime;
        long allocations = GC.GetTotalAllocatedBytes();
        var watch = Stopwatch.StartNew();
        int rows = OmegaTrainingPipeline.CollectGumbelSelfPlayStreaming(repository, pools, encoder,
            encoder.SemanticProfiles.ToDictionary(), currentSnapshot.Model, historical.Model, decks,
            games, seed, output, heldOut, cores, firstEpisode);
        currentSnapshot.RequireHealthy();
        historical.RequireHealthy();
        var episodes = Directory.GetFiles(output + ".episodes", "*.episode").Order(StringComparer.Ordinal).ToArray();
        OmegaResearchRun.WriteJson(output + ".work.json", new
        {
            protocol = "complete-selfplay-work-v1", games, firstEpisode, workers, seed, rows,
            completeEpisodes = episodes.Length, seconds = watch.Elapsed.TotalSeconds,
            cpuSeconds = (process.TotalProcessorTime - cpu).TotalSeconds,
            allocatedBytes = GC.GetTotalAllocatedBytes() - allocations,
            current = currentSnapshot.Model.WeightFingerprint, anchor = historical.Model.WeightFingerprint,
            sharedPredictor = anchorSnapshot == null,
            bank = OmegaResearchRun.HashFile(bankPath), rosters = OmegaResearchRun.HashFile(rosterPath),
            trajectory = OmegaResearchRun.HashFile(output),
            episodes = episodes.Select(path => new { path, sha256 = OmegaResearchRun.HashFile(path) }).ToArray(),
            currentCounters = (currentSnapshot.Model as ManagedCudaInferencer)?.Counters,
            anchorCounters = (anchorSnapshot?.Model as ManagedCudaInferencer)?.Counters,
            timing = telemetry.Snapshot()
        });
        ProgressDocLogger.Log("", "Committed self-play work " + output + ".work.json");
        return 0;
    }
}
