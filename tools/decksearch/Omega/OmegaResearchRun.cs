using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using ShadowverseFan.KernelV3.Packs;

namespace ShadowverseFan.DeckSearch.Omega;

internal static class OmegaResearchRun
{
    private static readonly string[] Conditions =
    [
        "legacy-mirror", "policy-vs-legacy", "search8", "search16", "lethal-only",
        "search16-lethal", "fair-teacher", "privileged-teacher",
        "search8-public-prior", "search8-fixed-continuation"
    ];

    internal static string CreateRunDirectory(string gameRoot, string kind)
    {
        string path = Path.Combine(gameRoot, ".omega-work", $"{kind}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    internal static string HashFile(string path)
    {
        using var file = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(file));
    }

    internal static void WriteJson(string path, object value)
    {
        string tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(tmp, JsonSerializer.Serialize(value, SearchSettings.JsonOptions));
            File.Move(tmp, path, overwrite: true);
        }
        finally { File.Delete(tmp); }
    }

    public static int Run(string kind, int blocks, int firstBlock, int workers, int baseSeed, string weights = null)
    {
        if (blocks < 1 || firstBlock < 0 || workers < 1 || workers > 128)
            throw new ArgumentOutOfRangeException(nameof(blocks), "Positive block and worker counts are required.");
        string[] conditions = kind == "all" ? Conditions : [kind];
        if (conditions.Any(c => !Conditions.Contains(c)))
            throw new ArgumentException("Available conditions: all, " + string.Join(", ", Conditions));

        string root = Stage1SelfTest.FindGameRoot();
        string run = CreateRunDirectory(root, "baseline");
        var settings = OmegaTrainingPipeline.CreateStandardSubsetSettings(root);
        var pools = Enumerable.Range(0, Math.Min(workers, blocks)).Select(_ => settings.LoadPool(root)).ToArray();
        var pool = pools[0];
        var encoder = new OmegaEncoder(pool);
        string bank = Path.Combine(run, "ast-bank.json");
        encoder.SaveAstBankJson(bank);
        var profiles = encoder.SemanticProfiles.ToDictionary();
        var (train, holdout) = OmegaTrainingPipeline.BuildDisjointTrainAndHoldoutDecks(pool,
            pool.ToCardPoolView(), settings, encoder, OmegaTrainingPipeline.SelectHeldOutZeroShotCardIds(pool));
        string checkpoint = Path.GetFullPath(weights ?? Path.Combine(root, "tools", "decksearch", "models", "sv2_01_omega.rnet"));
        string frozen = Path.Combine(run, "frozen.rnet");
        File.Copy(checkpoint, frozen);
        // 默认走 cuda；显式设 OMEGA_BASELINE_BACKEND=simd 才退回 CPU 对照。
        string backend = Environment.GetEnvironmentVariable("OMEGA_BASELINE_BACKEND") ?? "cuda";
        if (backend is not ("simd" or "cuda")) throw new ArgumentException("OMEGA_BASELINE_BACKEND must be simd or cuda.");
        string frozenCheckpoint = null;
        if (backend == "cuda")
        {
            frozenCheckpoint = Path.Combine(run, "frozen.pt");
            File.Copy(Path.ChangeExtension(checkpoint, ".pt"), frozenCheckpoint);
            File.SetLastWriteTimeUtc(frozen, File.GetLastWriteTimeUtc(frozenCheckpoint));
            string vocabulary = Path.Combine(Path.GetDirectoryName(checkpoint)!, Path.GetFileNameWithoutExtension(checkpoint) + "_base_vocab.json");
            if (!File.Exists(vocabulary) && Path.GetFileName(checkpoint) == "sv2_01_omega.rnet")
                vocabulary = Path.Combine(Path.GetDirectoryName(checkpoint)!, "sv2_01_base_vocab.json");
            File.Copy(vocabulary, Path.Combine(run, "frozen_base_vocab.json"));
        }

        var roster = new { train = train.Select(Describe), holdout = holdout.Select(Describe) };
        WriteJson(Path.Combine(run, "rosters.json"), roster);
        WriteJson(Path.Combine(run, "manifest.json"), new
        {
            protocol = "four-game-block-v1", pool.PoolId, settings.EnabledPacks,
            conditions, blocks, firstBlock, baseSeed, workers = pools.Length, backend,
            aggregateSingles = Environment.GetEnvironmentVariable("OMEGA_CUDA_AGGREGATE") == "1",
            weightsSha256 = HashFile(frozen), astBankSha256 = HashFile(bank),
            executableSha256 = HashFile(typeof(OmegaResearchRun).Assembly.Location),
            rosterSha256 = HashFile(Path.Combine(run, "rosters.json")),
            runtime = Environment.Version.ToString(),
            os = Environment.OSVersion.ToString(),
            processorCount = Environment.ProcessorCount
        });
        ProgressDocLogger.Log("", $"Omega research run {run}");

        bool success = true;
        foreach (string condition in conditions)
        {
            using var phases = new OmegaTiming();
            string defender = condition is "legacy-mirror" or "policy-vs-legacy" ? "legacy"
                : condition is "search8-public-prior" or "search8-fixed-continuation" ? "search8" : "policy";
            using var model = frozenCheckpoint == null ? new NativeSimdInferencer(frozen)
                : ManagedCudaInferencer.CreateBestAvailable(Directory.GetParent(root)!.FullName, bank,
                    frozenCheckpoint, frozen, encoder.NumCards, preferCuda: true, encoder: encoder);
            if (model.NumCards != encoder.NumCards) throw new InvalidDataException("Model and pool card counts differ.");
            var wall = Stopwatch.StartNew();
            using var process = Process.GetCurrentProcess();
            var cpu = process.TotalProcessorTime;
            long allocated = GC.GetTotalAllocatedBytes();
            var result = OmegaTrainingPipeline.EvaluatePairedDuel(
                condition, defender,
                pools, holdout, blocks, baseSeed, (rt, d) => Make(condition, rt, d, model),
                (rt, d) => Make(defender, rt, d, model),
                firstBlock);
            process.Refresh();
            WriteJson(Path.Combine(run, condition + ".json"), new
            {
                result,
                timing = new
                {
                    wallSeconds = wall.Elapsed.TotalSeconds,
                    cpuSeconds = (process.TotalProcessorTime - cpu).TotalSeconds,
                    allocatedBytes = GC.GetTotalAllocatedBytes() - allocated,
                    validGamesPerSecond = result.Games / wall.Elapsed.TotalSeconds,
                    actualBackend = model.BackendName,
                    profile = phases.Snapshot()
                }
            });
            if (condition == "legacy-mirror" && result.Games > 0 &&
                result.Blocks.Any(b => b.Winners.All(w => w is 0 or 1 or -2)
                    && (b.Winners.Sum(w => w == 0 ? 1 : w == 1 ? -1 : 0) != 0)))
                throw new InvalidOperationException("Identical pilots diverged in a mirrored block.");
            success &= result.InvalidGames == 0;
            ProgressDocLogger.Log("", $"{condition} {result.Games}/{result.RequestedGames}, score {result.Interval.Mean:P2}, {wall.Elapsed.TotalSeconds:F1}s");
        }
        return success ? 0 : 1;

        object Describe(Candidate d) => new { d.Key, d.Deck };

        ITacticalAgent Make(string mode, CardPoolRuntime runtime, Candidate deck, IOmegaInferencer model) => mode switch
        {
            "legacy" or "legacy-mirror" => new LegacyPilotAdapter(new Pilot(deck.Ai, 77)),
            "fair-teacher" or "privileged-teacher" => new BootstrapBeamTeacher(runtime, deck.Deck, profiles,
                beamWidth: 5, maxDepth: 4, bridgeTopK: 0, determinizations: 1,
                usePrivilegedDeckMultiset: mode == "privileged-teacher"),
            _ => new GumbelSearchPilot(runtime, encoder, model, deck.Deck,
                simulationBudget: mode.StartsWith("search8", StringComparison.Ordinal) ? 8
                    : mode is "search16" or "search16-lethal" ? 16 : 0,
                enableExactLethalVerifier: mode is "lethal-only" or "search16-lethal", sharedProfiles: profiles,
                samplePublicPrior: mode == "search8-public-prior",
                searchChoiceBranches: mode != "search8-fixed-continuation")
        };
    }
}
