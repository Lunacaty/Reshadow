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
        "search8-public-prior", "search8-fixed-continuation", "search16-vs-teacher",
        "policy-vs-teacher", "lethal-vs-teacher", "search16-only-vs-teacher",
        "search16-roster", "search16-next-resource", "search16-roster-next-resource",
        "search16-roster-action", "search16-roster-action-next-resource", "trace-roster",
        "search16-roster-particles", "search16-roster-particles-action", "search16-roster-particles-next-resource",
        "search16-roster-particles-action-next-resource", "search16-roster-particles-lethal",
        "search16-roster-particles-action-lethal"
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
            using (var stream = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, value, SearchSettings.JsonOptions);
                stream.Flush(flushToDisk: true);
            }
            File.Move(tmp, path, overwrite: true);
        }
        finally { File.Delete(tmp); }
    }

    public static int Run(string kind, int blocks, int firstBlock, int workers, int baseSeed, string weights = null)
    {
        if (blocks < 1 || firstBlock < 0 || workers < 1 || workers > 128)
            throw new ArgumentOutOfRangeException(nameof(blocks), "Positive block and worker counts are required.");
        string[] conditions = kind == "all" ? Conditions.Where(c => c != "trace-roster").ToArray() : [kind];
        if (conditions.Any(c => !Conditions.Contains(c)))
            throw new ArgumentException("Available conditions: all, " + string.Join(", ", Conditions));

        string root = Stage1SelfTest.FindGameRoot();
        string run = CreateRunDirectory(root, "baseline");
        var settings = OmegaTrainingPipeline.CreateStandardSubsetSettings(root);
        string poolFile = Environment.GetEnvironmentVariable("OMEGA_BASELINE_POOL_FILE");
        if (!string.IsNullOrWhiteSpace(poolFile))
            settings = new SearchSettings
            {
                PoolFile = Path.GetFullPath(poolFile), PacksDirectory = Path.Combine(root, "data"),
                Ais = settings.Ais, Seed = settings.Seed
            };
        var pools = Enumerable.Range(0, Math.Min(workers, blocks)).Select(_ => settings.LoadPool(root)).ToArray();
        var pool = pools[0];
        var encoder = new OmegaEncoder(pool);
        string bank = Path.Combine(run, "ast-bank.json");
        encoder.SaveAstBankJson(bank);
        var profiles = encoder.SemanticProfiles.ToDictionary();
        var (train, holdout) = OmegaTrainingPipeline.BuildDisjointTrainAndHoldoutDecks(pool,
            pool.ToCardPoolView(), settings, encoder, OmegaTrainingPipeline.SelectHeldOutZeroShotCardIds(pool));
        string publicRoster = Environment.GetEnvironmentVariable("OMEGA_PUBLIC_ROSTER");
        string frozenPublicRoster = null;
        if (!string.IsNullOrWhiteSpace(publicRoster))
        {
            frozenPublicRoster = Path.Combine(run, "public-roster.json");
            File.Copy(publicRoster, frozenPublicRoster);
        }
        var rosterBelief = frozenPublicRoster == null
            ? new OpponentRosterBelief(train)
            : OpponentRosterBelief.Load(frozenPublicRoster, pool.ToCardPoolView(), holdout);
        if (conditions.Any(c => c.Contains("-particles", StringComparison.Ordinal)))
            rosterBelief = rosterBelief.WithUnknownVariants(pool, settings, profiles, holdout);
        string beliefPriorPath = Path.Combine(run, "belief-prior.json");
        WriteJson(beliefPriorPath, rosterBelief.Snapshot());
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
        string schedulePath = Path.Combine(run, "schedule.json");
        var schedule = OmegaEvaluationProtocol.BuildSchedule(holdout, blocks, firstBlock, baseSeed);
        WriteJson(schedulePath, schedule);
        WriteJson(Path.Combine(run, "manifest.json"), new
        {
            protocol = OmegaEvaluationProtocol.Version, pool.PoolId, settings.EnabledPacks,
            purpose = poolFile == null ? "standard-subset-research" : "explicit-pool-research",
            conditions, blocks, firstBlock, baseSeed, workers = pools.Length, backend,
            aggregateSingles = backend == "cuda" && Environment.GetEnvironmentVariable("OMEGA_CUDA_AGGREGATE") != "0",
            cudaGraphs = backend == "cuda" && Environment.GetEnvironmentVariable("OMEGA_CUDA_GRAPHS") != "0",
            scheduleSha256 = HashFile(schedulePath),
            publicRosterSha256 = frozenPublicRoster == null ? null : HashFile(frozenPublicRoster),
            beliefPriorSha256 = HashFile(beliefPriorPath),
            checkpointSha256 = frozenCheckpoint == null ? null : HashFile(frozenCheckpoint),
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
                : condition.EndsWith("-vs-teacher", StringComparison.Ordinal) ? "fair-teacher"
                : condition.StartsWith("search16-", StringComparison.Ordinal) && condition != "search16-lethal" ? "search16"
                : condition is "search8-public-prior" or "search8-fixed-continuation" ? "search8" : "policy";
            var effective = frozenCheckpoint == null ? (CkptPath: (string)null, RnetPath: frozen, AstBankPath: bank)
                : ManagedCudaInferencer.EnsurePoolCompatibleWeightsEx(Directory.GetParent(root)!.FullName,
                    bank, frozenCheckpoint, frozen, encoder.NumCards, encoder);
            using var model = frozenCheckpoint == null ? new NativeSimdInferencer(effective.RnetPath)
                : ManagedCudaInferencer.CreateBestAvailable(Directory.GetParent(root)!.FullName, effective.AstBankPath,
                    effective.CkptPath, effective.RnetPath, encoder.NumCards, preferCuda: true, encoder: encoder);
            if (model.NumCards != encoder.NumCards) throw new InvalidDataException("Model and pool card counts differ.");
            if (backend == "cuda" && model is not ManagedCudaInferencer)
                throw new InvalidOperationException("Requested CUDA backend is unavailable.");
            if (condition == "trace-roster")
            {
                WriteJson(Path.Combine(run, "first-divergence.json"), TraceRoster(schedule, model));
                continue;
            }
            string repository = Directory.GetParent(root)!.FullName;
            var identity = new
            {
                protocol = OmegaEvaluationProtocol.Version, condition, defender, backend,
                schedule = HashFile(schedulePath), roster = HashFile(Path.Combine(run, "rosters.json")),
                bank = HashFile(bank), weights = HashFile(frozen),
                effectiveBank = HashFile(effective.AstBankPath), effectiveWeights = HashFile(effective.RnetPath),
                effectiveCheckpoint = effective.CkptPath == null ? null : HashFile(effective.CkptPath),
                checkpoint = frozenCheckpoint == null ? null : HashFile(frozenCheckpoint),
                vocabulary = frozenCheckpoint == null ? null : HashFile(Path.Combine(run, "frozen_base_vocab.json")),
                publicRoster = frozenPublicRoster == null ? null : HashFile(frozenPublicRoster),
                beliefPrior = HashFile(beliefPriorPath),
                executable = HashFile(typeof(OmegaResearchRun).Assembly.Location),
                python = HashFile(Path.Combine(repository, "tools", "reshadow_omega", "omega_core.py")),
                runtime = Environment.Version.ToString(),
                gc = GC.GetConfigurationVariables(),
                environment = Environment.GetEnvironmentVariables().Keys.Cast<string>()
                    .Where(k => k.StartsWith("OMEGA_", StringComparison.Ordinal) && k != "OMEGA_BASELINE_RESUME")
                    .OrderBy(k => k, StringComparer.Ordinal)
                    .ToDictionary(k => k, Environment.GetEnvironmentVariable)
            };
            string fingerprint = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(identity)));
            string previous = Environment.GetEnvironmentVariable("OMEGA_BASELINE_RESUME");
            string journalDirectory = Path.Combine(previous ?? run, condition + ".blocks");
            if (previous != null && !File.Exists(Path.Combine(journalDirectory, "identity.json")))
                throw new InvalidDataException("Requested resume journal is missing its frozen identity.");
            using var journal = new OmegaDuelJournal(journalDirectory, fingerprint);
            WriteJson(Path.Combine(run, condition + "-journal.json"), new { journalDirectory, fingerprint });
            var wall = Stopwatch.StartNew();
            using var process = Process.GetCurrentProcess();
            var cpu = process.TotalProcessorTime;
            long allocated = GC.GetTotalAllocatedBytes();
            var result = OmegaTrainingPipeline.EvaluatePairedDuel(
                condition, defender,
                pools, holdout, blocks, baseSeed, (rt, d) => Make(condition, rt, d, model),
                (rt, d) => Make(defender, rt, d, model),
                firstBlock, journal);
            process.Refresh();
            WriteJson(Path.Combine(run, condition + ".json"), new
            {
                result,
                journalDirectory,
                effectiveWeightsSha256 = HashFile(effective.RnetPath),
                effectiveAstBankSha256 = HashFile(effective.AstBankPath),
                timing = new
                {
                    wallSeconds = wall.Elapsed.TotalSeconds,
                    cpuSeconds = (process.TotalProcessorTime - cpu).TotalSeconds,
                    allocatedBytes = GC.GetTotalAllocatedBytes() - allocated,
                    restoredBlocks = journal.RestoredBlocks,
                    validGamesPerSecond = (result.Games - 4 * journal.RestoredBlocks) / wall.Elapsed.TotalSeconds,
                    actualBackend = model.BackendName,
                    inferenceCounters = (model as ManagedCudaInferencer)?.Counters,
                    profile = phases.Snapshot()
                }
            });
            if (condition == "legacy-mirror" && result.Games > 0 &&
                result.Blocks.Any(b => b.Winners.All(w => w is 0 or 1 or -2)
                    && (b.Winners.Sum(w => w == 0 ? 1 : w == 1 ? -1 : 0) != 0)))
                throw new InvalidOperationException("Identical pilots diverged in a mirrored block.");
            success &= result.InvalidGames == 0 && (model as ManagedCudaInferencer)?.Counters.CudaFaults is null or 0;
            ProgressDocLogger.Log("", $"{condition} {result.Games}/{result.RequestedGames}, score {result.Interval.Mean:P2}, {wall.Elapsed.TotalSeconds:F1}s");
        }
        return success ? 0 : 1;

        object Describe(Candidate d) => new
        {
            d.Key,
            Deck = new ConstructedDeck
            {
                DeckId = d.Key, Name = d.Deck.Name, PoolId = d.Deck.PoolId,
                LeaderClan = d.Deck.LeaderClan, ChosenExtraClans = d.Deck.ChosenExtraClans.ToList(),
                Cards = d.Deck.Cards.ToList()
            }
        };

        object TraceRoster(OmegaScheduleBlock[] fixtures, IOmegaInferencer model)
        {
            var deckKeys = holdout.ToDictionary(d => d.Key);
            foreach (var fixture in fixtures)
            {
                var a = deckKeys[fixture.DeckA];
                var b = deckKeys[fixture.DeckB];
                for (int first = 0; first < 2; first++)
                {
                    var old = Record("search16");
                    var revised = Record("search16-roster");
                    if (!OmegaEvaluationProtocol.IsValid(old.Winner) || !OmegaEvaluationProtocol.IsValid(revised.Winner))
                        throw new InvalidDataException($"Invalid trace at block {fixture.Index}, first player {first}.");
                    for (int rootIndex = 0; rootIndex < Math.Min(old.Roots.Count, revised.Roots.Count); rootIndex++)
                    {
                        var left = old.Roots[rootIndex];
                        var right = revised.Roots[rootIndex];
                        if (left.Observation != right.Observation || left.Action != right.Action)
                            return new { fixture, first, rootIndex, oldWinner = old.Winner, revisedWinner = revised.Winner,
                                sameObservation = left.Observation == right.Observation, baseline = left, experiment = right };
                    }

                    (List<RootTrace> Roots, int Winner) Record(string mode)
                    {
                        var pilot = (GumbelSearchPilot)Make(mode, pool, a, model, traceRoot: true);
                        var roots = new List<RootTrace>();
                        var (_, winner) = OmegaTrainingPipeline.PlayAndRecordMatch(pool, pool.ToCardPoolView(), null, a, b,
                            pilot, Make("search16", pool, b, model), fixture.Seed, first,
                            onDecisionResult: (runner, actions, viewer, chosen, tracker) =>
                            {
                                if (viewer != 0) return;
                                var observation = encoder.EncodeMainPhase(runner, actions, viewer, tracker);
                                string digest = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(observation)));
                                roots.Add(new(digest, ActionKey.From(actions[chosen]), actions.Count == 1 ? null : pilot.LastRootTrace));
                            });
                        return (roots, winner);
                    }
                }
            }
            return new { fixturesTested = fixtures.Length, status = "no-divergence-in-tested-roots" };
        }

        ITacticalAgent Make(string mode, CardPoolRuntime runtime, Candidate deck, IOmegaInferencer model, bool traceRoot = false) => mode switch
        {
            "legacy" or "legacy-mirror" => new LegacyPilotAdapter(new Pilot(deck.Ai, 77)),
            "fair-teacher" or "privileged-teacher" => new BootstrapBeamTeacher(runtime, deck.Deck, profiles,
                beamWidth: 5, maxDepth: 4, bridgeTopK: 0, determinizations: 1,
                usePrivilegedDeckMultiset: mode == "privileged-teacher"),
            _ => new GumbelSearchPilot(runtime, encoder, model, deck.Deck,
                simulationBudget: mode.StartsWith("search8", StringComparison.Ordinal) ? 8
                    : mode.StartsWith("search16", StringComparison.Ordinal) ? 16 : 0,
                enableExactLethalVerifier: mode is "lethal-only" or "search16-lethal" or "search16-vs-teacher" or "lethal-vs-teacher"
                    || mode.EndsWith("-lethal", StringComparison.Ordinal),
                sharedProfiles: profiles,
                samplePublicPrior: mode == "search8-public-prior",
                searchChoiceBranches: mode != "search8-fixed-continuation",
                rosterBelief: mode.Contains("-roster", StringComparison.Ordinal) ? rosterBelief : null,
                nextResourceHorizon: mode.EndsWith("-next-resource", StringComparison.Ordinal),
                traceRoot: traceRoot,
                rosterActionEvidence: mode.Contains("-roster-action", StringComparison.Ordinal) || mode.Contains("-particles-action", StringComparison.Ordinal),
                rosterParticles: mode.Contains("-particles", StringComparison.Ordinal))
        };
    }

    private sealed record RootTrace(string Observation, ActionKey Action, object Search);
}
