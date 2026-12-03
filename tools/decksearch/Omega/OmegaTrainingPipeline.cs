using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using ShadowverseFan.KernelV3.Ast;
using ShadowverseFan.KernelV3.Battle;
using ShadowverseFan.KernelV3.Core;
using ShadowverseFan.KernelV3.Packs;
using ShadowverseFan.KernelV3.Vm;

namespace ShadowverseFan.DeckSearch.Omega;

public sealed record BernsteinInterval(int Pairs, double Mean, double Variance, double Low95, double High95);

public static class EmpiricalBernstein
{
    public static BernsteinInterval Compute(IReadOnlyList<double> pairScores, double delta = 0.05)
    {
        int n = pairScores.Count;
        if (n == 0) return new(0, 0.5, 0.0, 0.0, 1.0);
        double mean = pairScores.Average();
        if (n < 2) return new(n, mean, 0.0, 0.0, 1.0);

        double varSum = 0;
        for (int i = 0; i < n; i++)
        {
            double d = pairScores[i] - mean;
            varSum += d * d;
        }
        double sampleVar = varSum / (n - 1);

        // Split the error budget before intersecting two fixed-look confidence intervals.
        // Maurer–Pontil empirical Bernstein (union over both tails), plus Hoeffding.
        double logEb = Math.Log(8.0 / delta);
        double ebRadius = Math.Sqrt(2.0 * sampleVar * logEb / n) + 7.0 * logEb / (3.0 * (n - 1));
        double hoeffdingRadius = Math.Sqrt(Math.Log(4.0 / delta) / (2.0 * n));
        double radius = Math.Min(ebRadius, hoeffdingRadius);

        return new BernsteinInterval(
            n,
            Math.Round(mean, 4),
            Math.Round(sampleVar, 4),
            Math.Round(Math.Max(0.0, mean - radius), 4),
            Math.Round(Math.Min(1.0, mean + radius), 4));
    }
}

public sealed record AblationMatchupSummary(
    string Challenger,
    string Defender,
    int Games,
    int Wins,
    int Draws,
    int Losses,
    BernsteinInterval Interval,
    int RequestedGames = 0,
    int InvalidGames = 0,
    IReadOnlyList<OmegaDuelBlock> Blocks = null,
    IReadOnlyList<OmegaStratum> Strata = null,
    bool? CompleteCoverage = null,
    string ConfidenceMethod = null);

public sealed record OmegaDuelBlock(int Index, int Seed, string DeckA, string DeckB,
    string ClanA, string ClanB, int[] Winners, double WallSeconds, OmegaReplayReference[] Replays = null);

public sealed record OmegaTrainingReport(
    string PoolId,
    string[] EnabledPacks,
    int CardCount,
    int[] HeldOutZeroShotCardIds,
    JsonElement Stage4BootstrapMetrics,
    IReadOnlyList<JsonElement> Stage5RnadMetrics,
    AblationMatchupSummary PureNetVsLegacyGreedy,
    AblationMatchupSummary ReshadowZeroVsLegacyGreedy,
    AblationMatchupSummary ReshadowZeroVsPureNet,
    AblationMatchupSummary ReshadowZeroVsShallowTeacher,
    AblationMatchupSummary ZeroShotAstMaskedVsFullNet,
    int TacticalPuzzlesPassed,
    int TacticalPuzzlesTotal,
    string ExportedRnetPath,
    double TotalElapsedSeconds,
    IReadOnlyList<GateOutcome> Gates = null,
    string ProtocolVersion = null,
    AblationMatchupSummary Stage4PureNetVsLegacy = null,
    TacticalReview TacticalEvidence = null);

public sealed record GateOutcome(string Gate, string Requirement, double? Measured, bool Passed, string Status = null);

internal sealed record TrainingExclusions(int[] CardIds, int[][] CoreCombinations);

internal static class OmegaTrainingPipeline
{
    private static void RunLearner(List<string> arguments)
    {
        string columns = Environment.GetEnvironmentVariable("OMEGA_TRAIN_COLUMN_CACHE");
        if (!string.IsNullOrWhiteSpace(columns)) arguments.AddRange(["--columnar-cache", columns]);
        if (Environment.GetEnvironmentVariable("OMEGA_TRAIN_PRELOAD") == "1") arguments.Add("--preload-training");
        if (Environment.GetEnvironmentVariable("OMEGA_TRAIN_PREFETCH") == "1") arguments.Add("--prefetch-training");
        string resumeDirectory = Environment.GetEnvironmentVariable("OMEGA_RESUME_TRAINING_FROM");
        if (!string.IsNullOrWhiteSpace(resumeDirectory))
        {
            if (!Directory.Exists(resumeDirectory))
                throw new DirectoryNotFoundException("OMEGA_RESUME_TRAINING_FROM does not exist.");
            int output = arguments.IndexOf("--out-ckpt");
            string state = Path.Combine(resumeDirectory, Path.GetFileName(arguments[output + 1]) + ".training-state.pt");
            if (File.Exists(state)) arguments.AddRange(["--resume-training-state", state]);
        }
        Stage3SelfTest.RunPython(arguments);
    }
    private static readonly List<GateOutcome> _gates = new();

    internal static OmegaTrajectoryShards CaptureShards(string path, OmegaEncoder encoder, IReadOnlyList<Candidate> decks,
        string kind, int games, int seed, IReadOnlySet<int> excluded, string[] weights = null, string previous = null,
        object semantics = null, int[][] excludedCores = null)
    {
        string plan = Environment.GetEnvironmentVariable("OMEGA_EXCLUSION_PLAN");
        if (excludedCores == null && !string.IsNullOrWhiteSpace(plan))
            excludedCores = JsonSerializer.Deserialize<TrainingExclusions>(File.ReadAllText(plan), SearchSettings.JsonOptions)?.CoreCombinations;
        string resume = Environment.GetEnvironmentVariable("OMEGA_RESUME_TRAJECTORIES_FROM");
        if (previous == null && !string.IsNullOrWhiteSpace(resume))
        {
            if (!Directory.Exists(resume)) throw new DirectoryNotFoundException("OMEGA_RESUME_TRAJECTORIES_FROM does not exist.");
            string candidate = Path.Combine(resume, Path.GetFileName(path));
            if (Directory.Exists(candidate + ".episodes")) previous = candidate;
        }
        var inputs = new { kind, games, seed, weights, semantics, excludedCores,
            bank = encoder.BuildAstBank(), decks = decks.Select(OmegaEvidence.DescribeDeck).ToArray(),
            excluded = excluded?.Order().ToArray(), runtime = OmegaEvidence.RuntimeIdentity() };
        OmegaResearchRun.WriteJson(path + ".capture.json", inputs);
        int[][] indices = (excludedCores ?? []).Select(core => core.Select(id => encoder.CardIdToIndex[id]).ToArray()).ToArray();
        indices = indices.Concat((excluded ?? new HashSet<int>()).Select(id => new[] { encoder.CardIdToIndex[id] })).ToArray();
        return new(path, encoder.NumCards, inputs, previous, indices);
    }

    private static void RecordGate(string repoRoot, GateOutcome outcome)
    {
        lock (_gates) _gates.Add(outcome);
        ProgressDocLogger.Log(repoRoot,
            $"[GATE {outcome.Status}] {outcome.Gate}: {outcome.Measured:0.####} ({outcome.Requirement})");
    }

    private static readonly string[] SevenClans =
        ["精灵", "皇家护卫", "巫师", "龙族", "梦魇", "主教", "超越者"];

    internal static int CollectReplayFixture(int games, int workers, int seed)
    {
        if (games < 2 || workers is < 1 or > 128)
            throw new ArgumentException("Replay capture needs at least two games and 1–128 workers.");
        string root = Stage1SelfTest.FindGameRoot();
        string repo = Directory.GetParent(root)!.FullName;
        string run = OmegaResearchRun.CreateRunDirectory(root, "replay");
        var settings = CreateStandardSubsetSettings(root);
        var pools = Enumerable.Range(0, workers).Select(_ => settings.LoadPool(root)).ToArray();
        var pool = pools[0];
        var encoder = new OmegaEncoder(pool);
        var heldOut = SelectHeldOutZeroShotCardIds(pool);
        var (decks, _) = BuildDisjointTrainAndHoldoutDecks(pool, pool.ToCardPoolView(), settings, encoder, heldOut);
        var profiles = encoder.SemanticProfiles.ToDictionary();
        string modelPath = Path.Combine(root, "tools", "decksearch", "models", "sv2_01_omega.rnet");
        string bc = Path.Combine(run, "bc.otraj");
        string dagger = Path.Combine(run, "dagger.otraj");
        encoder.SaveAstBankJson(Path.Combine(run, "ast-bank.json"));
        ProgressDocLogger.Log("", $"Omega replay fixture {run}");
        using var model = new NativeSimdInferencer(modelPath);
        int bcRows = CollectTeacherTrajectoriesStreaming(repo, pools, encoder, profiles, decks,
            games, Seeds.Combine(seed, 101), bc, heldOut);
        int daggerRows = CollectDaggerInteractiveTrajectories(repo, pools, encoder, profiles, model, decks,
            games, Seeds.Combine(seed, 102), dagger, heldOut);
        OmegaResearchRun.WriteJson(Path.Combine(run, "manifest.json"), new
        {
            gamesPerSource = games, seed, workers, bcRows, daggerRows,
            bcSha256 = OmegaResearchRun.HashFile(bc), daggerSha256 = OmegaResearchRun.HashFile(dagger),
            modelSha256 = OmegaResearchRun.HashFile(modelPath),
            executableSha256 = OmegaResearchRun.HashFile(typeof(OmegaTrainingPipeline).Assembly.Location),
            zeroShotIndices = heldOut.Order().Select(id => encoder.CardIdToIndex[id]).ToArray()
        });
        ProgressDocLogger.Log("", $"Omega replay fixture committed BC={bcRows} DAgger={daggerRows}");
        return 0;
    }

    internal static int CollectDrillFixture(int count, int workers)
    {
        if (count < 1 || workers is < 1 or > 128) throw new ArgumentException("Invalid drill budget.");
        string root = Stage1SelfTest.FindGameRoot();
        string output = OmegaResearchRun.CreateRunDirectory(root, "drill-fixture");
        var settings = CreateStandardSubsetSettings(root);
        var pools = Enumerable.Range(0, workers).Select(_ => settings.LoadPool(root)).ToArray();
        var encoder = new OmegaEncoder(pools[0]);
        var heldOut = SelectHeldOutZeroShotCardIds(pools[0]);
        var (decks, _) = BuildDisjointTrainAndHoldoutDecks(pools[0], pools[0].ToCardPoolView(), settings, encoder, heldOut);
        encoder.SaveAstBankJson(Path.Combine(output, "ast-bank.json"));
        using var telemetry = new OmegaTiming();
        using var process = Process.GetCurrentProcess();
        var cpuStart = process.TotalProcessorTime;
        long allocations = GC.GetTotalAllocatedBytes();
        var pauseStart = GC.GetTotalPauseDuration();
        var collections = Enumerable.Range(0, 3).Select(GC.CollectionCount).ToArray();
        var watch = Stopwatch.StartNew();
        int rows = CollectGenericTacticalDrills(pools, pools[0].ToCardPoolView(), encoder,
            encoder.SemanticProfiles.ToDictionary(), decks, Path.Combine(output, "drills.otraj"), count, heldOut);
        OmegaResearchRun.WriteJson(Path.Combine(output, "result.json"), new { count, workers, rows,
            seconds = watch.Elapsed.TotalSeconds, cpuSeconds = (process.TotalProcessorTime - cpuStart).TotalSeconds,
            allocatedBytes = GC.GetTotalAllocatedBytes() - allocations, availableProcessors = Environment.ProcessorCount,
            serverGc = System.Runtime.GCSettings.IsServerGC, gcPauseSeconds = (GC.GetTotalPauseDuration() - pauseStart).TotalSeconds,
            collections = Enumerable.Range(0, 3).Select(g => GC.CollectionCount(g) - collections[g]).ToArray(),
            profile = telemetry.Snapshot(), sha256 = OmegaResearchRun.HashFile(Path.Combine(output, "drills.otraj")) });
        ProgressDocLogger.Log("", "Drill fixture " + output);
        return 0;
    }

    public static OmegaTrainingReport RunCleanStage5Refinement(string inputRun = null, bool verbose = true)
    {
        lock (_gates) _gates.Clear();
        var totalSw = Stopwatch.StartNew();
        string gameRoot = Stage1SelfTest.FindGameRoot();
        string repoRoot = Directory.GetParent(gameRoot)!.FullName;
        inputRun = Path.GetFullPath(inputRun ?? Path.Combine(gameRoot, ".omega-work"));
        string workDir = OmegaResearchRun.CreateRunDirectory(gameRoot, "refine");
        ProgressDocLogger.Log("", $"Omega refinement run {workDir}");
        string astBankPath = Path.Combine(workDir, "sv2_01_ast_bank.json");

        var settings = CreateStandardSubsetSettings(gameRoot);
        int workers = Math.Clamp(Environment.ProcessorCount, 4, 16);
        var workerPools = Enumerable.Range(0, workers).Select(_ => settings.LoadPool(gameRoot)).ToArray();
        var masterPool = workerPools[0];
        var masterView = masterPool.ToCardPoolView();
        var encoder = new OmegaEncoder(masterPool);
        var sharedProfiles = encoder.SemanticProfiles.ToDictionary(k => k.Key, v => v.Value);
        encoder.SaveAstBankJson(astBankPath);

        var heldOutCardIds = SelectHeldOutZeroShotCardIds(masterPool);
        int[][] excludedCores = [];
        string originalRosterPath = Path.Combine(inputRun, "rosters.json");
        if (File.Exists(originalRosterPath))
        {
            using var original = JsonDocument.Parse(File.ReadAllText(originalRosterPath));
            if (original.RootElement.TryGetProperty("heldOutCardIds", out var reserved))
                heldOutCardIds = reserved.EnumerateArray().Select(x => x.GetInt32()).ToHashSet();
            if (original.RootElement.TryGetProperty("heldOutCoreCombinations", out var combos))
                excludedCores = combos.Deserialize<int[][]>(SearchSettings.JsonOptions) ?? [];
        }
        var (trainDecks, heldOutDecks) = BuildDisjointTrainAndHoldoutDecks(masterPool, masterView, settings, encoder,
            heldOutCardIds, excludedCores);
        OmegaResearchRun.WriteJson(Path.Combine(workDir, "rosters.json"), new
        {
            train = trainDecks.Select(d => new { d.Key, d.Deck }),
            holdout = heldOutDecks.Select(d => new { d.Key, d.Deck }),
            heldOutCardIds = heldOutCardIds.Order(),
            heldOutCoreCombinations = excludedCores
        });
        var zeroShotIndices = heldOutCardIds
            .Where(cid => encoder.CardIdToIndex.ContainsKey(cid))
            .Select(cid => encoder.CardIdToIndex[cid].ToString())
            .ToArray();

        string bootTrajPath = Path.Combine(inputRun, "stage4_bootstrap.otraj");
        string drillTrajPath = Path.Combine(workDir, "stage4_tactical_drills.otraj");
        string daggerTrajPath = Path.Combine(inputRun, "stage4_dagger.otraj");
        string stage4Ckpt = Path.Combine(inputRun, "stage4_bootstrap.pt");
        string stage4Rnet = Path.Combine(inputRun, "stage4_bootstrap.rnet");
        string stage4MetricsPath = Path.Combine(inputRun, "stage4_metrics.json");
        string trainPy = Path.Combine(repoRoot, "tools", "reshadow_omega", "train_omega.py");

        string[] requiredIntermediates = [bootTrajPath, daggerTrajPath, stage4Ckpt, stage4Rnet, stage4MetricsPath];
        var missingFiles = requiredIntermediates.Where(f => !File.Exists(f)).Select(Path.GetFileName).ToArray();
        if (missingFiles.Length > 0)
            throw new InvalidOperationException(
                $"缺少 Stage 4 中间缓存文件（{string.Join(", ", missingFiles)}），无法直接运行增量精调 --refine-v6；请使用 --train-omega 执行完整课程训练。");

        // 重新导出含最新 EndTurn 保留特征且严格排除零样本留出卡的通用战术演练集 (900 步，耗时 <2s)
        CollectGenericTacticalDrills(workerPools, masterView, encoder, sharedProfiles, trainDecks, drillTrajPath, count: 900,
            zeroShotExcludedIds: heldOutCardIds, excludedCores: excludedCores);

        var stage4Json = JsonDocument.Parse(File.ReadAllText(stage4MetricsPath)).RootElement.Clone();
        RecordGate(repoRoot, OmegaEvaluationProtocol.BeliefGate(stage4Json));

        // Step A: 对阵强集束教师 (w=5, d=4) 的高强度 DAgger 在线实战纠偏 (260 局)，专门提升对阵深度搜索对手的防守与交换质量！
        string strongDaggerPath = Path.Combine(workDir, "stage5_strong_dagger.otraj");
        var swPhase = Stopwatch.StartNew();
        using (var baseSimd = ManagedCudaInferencer.CreateBestAvailable(repoRoot, astBankPath, stage4Ckpt, stage4Rnet,
            encoder.NumCards, preferCuda: true, encoder: encoder))
        {
            ProgressDocLogger.Log(repoRoot, "[Refine-A] 启动 260 局对阵强集束教师(w=5,d=4)的高阶 DAgger 在线纠偏采样...");
            int sdSteps = CollectStrongTeacherDagger(repoRoot, workerPools, encoder, sharedProfiles, baseSimd, trainDecks, 260, 520000, strongDaggerPath,
                zeroShotExcludedIds: heldOutCardIds);
            ProgressDocLogger.Log(repoRoot, $"[Refine-A] 产出 {sdSteps} 个高阶纠偏状态步 ({swPhase.Elapsed.TotalSeconds:F1}s)，执行 CUDA 聚合更新...");
        }

        string midCkpt = Path.Combine(workDir, "stage5_clean_mid.pt");
        string midRnet = Path.Combine(workDir, "stage5_clean_mid.rnet");
        string midMetrics = Path.Combine(workDir, "stage5_clean_mid_metrics.json");
        var midArgs = new List<string>
        {
            trainPy, "--ast-bank", astBankPath,
            "--traj-files", bootTrajPath, drillTrajPath, daggerTrajPath, strongDaggerPath,
            "--init-ckpt", stage4Ckpt,
            "--rnad-anchor", stage4Ckpt,
            "--rnad-kl", "0.03",
            "--out-ckpt", midCkpt,
            "--out-rnet", midRnet,
            "--out-metrics", midMetrics,
            "--epochs", "12",
            "--batch-size", "256",
            "--lr", "0.0011",
            "--seed", "20260425",
            "--zero-shot-indices"
        };
        midArgs.AddRange(zeroShotIndices);
        RunLearner(midArgs);

        // Step B: 使用修复了 CRN 同随机种子对比与对称神经对手推演的 GumbelSearchPilot 运行 220 局纯净联赛自对弈！
        swPhase.Restart();
        string cleanGumbelPath = Path.Combine(workDir, "stage5_clean_gumbel.otraj");
        using (var midInferencer = ManagedCudaInferencer.CreateBestAvailable(repoRoot, astBankPath, midCkpt, midRnet, encoder.NumCards, preferCuda: true, encoder: encoder))
        using (var anchorSimd = ManagedCudaInferencer.CreateBestAvailable(repoRoot, astBankPath, stage4Ckpt, stage4Rnet,
            encoder.NumCards, preferCuda: true, encoder: encoder))
        {
            ProgressDocLogger.Log(repoRoot, $"[Refine-B] 使用 {midInferencer.BackendName} 运行 220 局修复版 CRN-Gumbel 信念采样联赛自对弈...");
            int cgSteps = CollectGumbelSelfPlayStreaming(repoRoot, workerPools, encoder, sharedProfiles, midInferencer,
                anchorSimd, trainDecks, 220, 620000, cleanGumbelPath, heldOutCardIds, excludedCores);
            ProgressDocLogger.Log(repoRoot, $"[Refine-B] 产出 {cgSteps} 个纯净 Gumbel 改进步 ({swPhase.Elapsed.TotalSeconds:F1}s)，执行最终 R-NaD 更新...");
        }

        string finalCkpt = Path.Combine(workDir, "stage5_clean_final.pt");
        string finalRnet = Path.Combine(workDir, "stage5_clean_final.rnet");
        string finalMetrics = Path.Combine(workDir, "stage5_clean_final_metrics.json");
        var finArgs = new List<string>
        {
            trainPy, "--ast-bank", astBankPath,
            "--traj-files", bootTrajPath, drillTrajPath, daggerTrajPath, strongDaggerPath, cleanGumbelPath,
            "--init-ckpt", midCkpt,
            "--rnad-anchor", midCkpt,
            "--rnad-kl", "0.05",
            "--out-ckpt", finalCkpt,
            "--out-rnet", finalRnet,
            "--out-metrics", finalMetrics,
            "--epochs", "10",
            "--batch-size", "256",
            "--lr", "0.0007",
            "--seed", "20260426",
            "--zero-shot-indices"
        };
        finArgs.AddRange(zeroShotIndices);
        RunLearner(finArgs);

        string finalProdRnet = finalRnet;
        string finalProdCkpt = finalCkpt;

        var rnadMetricsList = new List<JsonElement>
        {
            JsonDocument.Parse(File.ReadAllText(midMetrics)).RootElement.Clone(),
            JsonDocument.Parse(File.ReadAllText(finalMetrics)).RootElement.Clone(),
        };

        using var finalInferencer = ManagedCudaInferencer.CreateBestAvailable(repoRoot, astBankPath, finalProdCkpt, finalProdRnet, encoder.NumCards, preferCuda: true, encoder: encoder);

        var pureNetVsLegacy = EvaluatePairedDuel(
            "Pure ReshadowNet (0-Search)",
            "Legacy Greedy Pilot",
            workerPools, heldOutDecks, pairCount: 56, baseSeed: 315000,
            makeChallenger: (rt, d) => new GumbelSearchPilot(rt, encoder, finalInferencer, d.Deck, simulationBudget: 0, enableExactLethalVerifier: false),
            makeDefender: (_, d) => new LegacyPilotAdapter(new Pilot(d.Ai, 77)),
            evidenceDirectory: Path.Combine(workDir, "duels", "pureNetVsLegacy"),
            evidenceFiles: [astBankPath, finalProdCkpt, finalProdRnet, Path.Combine(repoRoot, "tools", "reshadow_omega", "omega_core.py")]);
        RecordGate(repoRoot, OmegaEvaluationProtocol.DuelGate(OmegaEvaluationProtocol.FinalPolicy, pureNetVsLegacy));

        var zeroVsLegacy = EvaluatePairedDuel(
            "ReshadowZero (Belief + Gumbel N=16 + R-NaD)",
            "Legacy Greedy Pilot",
            workerPools, heldOutDecks, pairCount: 56, baseSeed: 365000,
            makeChallenger: (rt, d) => new GumbelSearchPilot(rt, encoder, finalInferencer, d.Deck, simulationBudget: 16, enableExactLethalVerifier: true),
            makeDefender: (_, d) => new LegacyPilotAdapter(new Pilot(d.Ai, 77)),
            evidenceDirectory: Path.Combine(workDir, "duels", "zeroVsLegacy"),
            evidenceFiles: [astBankPath, finalProdCkpt, finalProdRnet, Path.Combine(repoRoot, "tools", "reshadow_omega", "omega_core.py")]);

        var zeroVsPureNet = EvaluatePairedDuel(
            "ReshadowZero (Belief + Gumbel N=16 + R-NaD)",
            "Pure ReshadowNet (0-Search)",
            workerPools, heldOutDecks, pairCount: 56, baseSeed: 395000,
            makeChallenger: (rt, d) => new GumbelSearchPilot(rt, encoder, finalInferencer, d.Deck, simulationBudget: 16, enableExactLethalVerifier: true),
            makeDefender: (rt, d) => new GumbelSearchPilot(rt, encoder, finalInferencer, d.Deck, simulationBudget: 0, enableExactLethalVerifier: false),
            evidenceDirectory: Path.Combine(workDir, "duels", "zeroVsPureNet"),
            evidenceFiles: [astBankPath, finalProdCkpt, finalProdRnet, Path.Combine(repoRoot, "tools", "reshadow_omega", "omega_core.py")]);

        var zeroVsTeacher = EvaluatePairedDuel(
            "ReshadowZero (Belief + Gumbel N=16 + R-NaD)",
            "Gen-0 Symbolic Beam Teacher (w=5,d=4)",
            workerPools, heldOutDecks, pairCount: 56, baseSeed: 710000,
            makeChallenger: (rt, d) => new GumbelSearchPilot(rt, encoder, finalInferencer, d.Deck, simulationBudget: 16, enableExactLethalVerifier: true),
            makeDefender: (rt, d) => new BootstrapBeamTeacher(rt, d.Deck, sharedProfiles, beamWidth: 5, maxDepth: 4, bridgeTopK: 0, determinizations: 1),
            evidenceDirectory: Path.Combine(workDir, "duels", "zeroVsTeacher"),
            evidenceFiles: [astBankPath, finalProdCkpt, finalProdRnet, Path.Combine(repoRoot, "tools", "reshadow_omega", "omega_core.py")]);
        RecordGate(repoRoot, OmegaEvaluationProtocol.DuelGate(OmegaEvaluationProtocol.Teacher, zeroVsTeacher));

        var puzzleRes = TacticalBenchmarkSuite.EvaluateAll(masterPool,
            (rt, d) => new GumbelSearchPilot(rt, encoder, finalInferencer, d, simulationBudget: 16, enableExactLethalVerifier: true), verbose: verbose);
        int puzzlesPassed = puzzleRes.Count(p => p.Passed);
        RecordGate(repoRoot, OmegaEvaluationProtocol.TacticsGate(TacticalBenchmarkSuite.Review(puzzleRes, OmegaResearchRun.HashFile(astBankPath))));

        var zeroShotVsFull = EvaluateSeenIdAblation(
            repoRoot, workDir, astBankPath, finalProdCkpt, finalProdRnet,
            workerPools, masterPool, masterView, settings, encoder, heldOutCardIds, heldOutDecks);
        RecordGate(repoRoot, OmegaEvaluationProtocol.DuelGate(OmegaEvaluationProtocol.Mask, zeroShotVsFull));

        totalSw.Stop();
        GateOutcome[] gateSnapshot;
        lock (_gates) gateSnapshot = _gates.ToArray();
        int gatesPassed = gateSnapshot.Count(g => g.Passed);

        var report = new OmegaTrainingReport(
            masterPool.PoolId, settings.EnabledPacks, encoder.NumCards, heldOutCardIds.OrderBy(x => x).ToArray(),
            stage4Json, rnadMetricsList, pureNetVsLegacy, zeroVsLegacy, zeroVsPureNet, zeroVsTeacher, zeroShotVsFull,
            puzzlesPassed, puzzleRes.Count, finalProdRnet, Math.Round(totalSw.Elapsed.TotalSeconds, 2),
            gateSnapshot, OmegaEvaluationProtocol.Version, TacticalEvidence: TacticalBenchmarkSuite.Review(puzzleRes, OmegaResearchRun.HashFile(astBankPath)));

        string reportPath = Path.Combine(workDir, "refinement-report.json");
        File.WriteAllText(reportPath, JsonSerializer.Serialize(report, SearchSettings.JsonOptions));
        ProgressDocLogger.Log(repoRoot,
            $"[Refine 考核汇总 {gatesPassed}/{gateSnapshot.Length}] PureNet={pureNetVsLegacy.Interval.Mean:P1} | ZeroVsLegacy={zeroVsLegacy.Interval.Mean:P1} | ZeroVsTeacher={zeroVsTeacher.Interval.Mean:P1} | Puzzles={puzzlesPassed}/12 | ZeroShot={zeroShotVsFull.Interval.Mean:P1}");
        return report;
    }

    private static int CollectStrongTeacherDagger(
        string repoRoot, CardPoolRuntime[] workerPools, OmegaEncoder encoder,
        Dictionary<int, CardSemanticProfile> sharedProfiles, IOmegaInferencer studentNet,
        IReadOnlyList<Candidate> decks, int games, int baseSeed, string outPath,
        IReadOnlySet<int> zeroShotExcludedIds = null)
    {
        var views = workerPools.Select(p => p.ToCardPoolView()).ToArray();
        var zsMask = zeroShotExcludedIds != null ? new HashSet<int>(zeroShotExcludedIds) : null;
        int totalSteps = 0, completedGames = 0;
        var writeLock = new object();
        var shards = CaptureShards(outPath, encoder, decks, "strong-dagger", games, baseSeed, zeroShotExcludedIds, [studentNet.WeightFingerprint]);

        Parallel.ForEachAsync(Enumerable.Range(0, workerPools.Length), new ParallelOptions { MaxDegreeOfParallelism = workerPools.Length }, async (w, token) =>
        {
            var rt = workerPools[w];
            var vw = views[w];
            for (int g = w; g < games; g += workerPools.Length)
            {
                int seed = Seeds.Combine(baseSeed, g);
                var d0 = decks[(g * 5 + 2) % decks.Count];
                int restored = shards.Restore(g, seed);
                if (restored > 0)
                {
                    System.Threading.Interlocked.Add(ref totalSteps, restored);
                    System.Threading.Interlocked.Increment(ref completedGames);
                    continue;
                }
                var d1 = decks[(g * 3 + 1) % decks.Count];
                var steps = new List<TrajectoryStepRecord>(48);
                var dagger = new DaggerInteractiveAgent(rt, encoder, studentNet, d0.Deck, sharedProfiles, steps, studentActionProb: 0.55, expertBeamWidth: 5, expertMaxDepth: 4, maskedZeroShotCardIds: zsMask);
                ITacticalAgent foe = (g % 2 == 0)
                    ? new BootstrapBeamTeacher(rt, d1.Deck, sharedProfiles, beamWidth: 5, maxDepth: 4, bridgeTopK: 0, determinizations: 1)
                    : new LegacyPilotAdapter(new Pilot(d1.Ai, Seeds.Combine(seed, 55)));

                var (_, winner) = await PlayAndRecordMatchAsync(rt, vw, encoder, d0, d1, dagger, foe, seed, g & 1, false, false, steps,
                    maskedZeroShotCardIds: zsMask, cancellation: token).ConfigureAwait(false);
                if (steps.Count > 0 && winner is 0 or 1 or -2)
                {
                    if (!shards.Commit(g, seed, steps, winner)) continue;
                    lock (writeLock)
                    {
                        totalSteps += steps.Count;
                        int done = ++completedGames;
                        if (done % 65 == 0)
                            ProgressDocLogger.Log(repoRoot, $"  · Refine-A 高阶 DAgger 进度：{done}/{games} 局 ({totalSteps} 步)");
                    }
                }
            }
        }).GetAwaiter().GetResult();
        RequireHealthyInference(studentNet);
        shards.Assemble(games, baseSeed);
        return totalSteps;
    }

    public static void VerifySavedModelAndRunMeta(int metaGenerations = 6)
    {
        var sw = Stopwatch.StartNew();
        string gameRoot = Stage1SelfTest.FindGameRoot();
        string repoRoot = Directory.GetParent(gameRoot)!.FullName;
        string workDir = Path.Combine(gameRoot, ".omega-work");
        string modelsDir = Path.Combine(gameRoot, "tools", "decksearch", "models");
        string astBankPath = Path.Combine(workDir, "sv2_01_ast_bank.json");
        string finalProdCkpt = Path.Combine(modelsDir, "sv2_01_omega.pt");
        string finalProdRnet = Path.Combine(modelsDir, "sv2_01_omega.rnet");

        var settings = CreateStandardSubsetSettings(gameRoot);
        int workers = Math.Clamp(Environment.ProcessorCount, 4, 16);
        var workerPools = Enumerable.Range(0, workers).Select(_ => settings.LoadPool(gameRoot)).ToArray();
        var masterPool = workerPools[0];
        var masterView = masterPool.ToCardPoolView();
        var encoder = new OmegaEncoder(masterPool);
        encoder.SaveAstBankJson(astBankPath);
        var sharedProfiles = encoder.SemanticProfiles.ToDictionary(k => k.Key, v => v.Value);

        var heldOutCardIds = SelectHeldOutZeroShotCardIds(masterPool);
        var (_, heldOutDecks) = BuildDisjointTrainAndHoldoutDecks(masterPool, masterView, settings, encoder, heldOutCardIds);

        using var finalInferencer = ManagedCudaInferencer.CreateBestAvailable(
            repoRoot, astBankPath, finalProdCkpt, finalProdRnet, encoder.NumCards, preferCuda: true, encoder: encoder);

        ProgressDocLogger.Log(repoRoot, $"[Stage 5 独立复验] 使用推理后端 {finalInferencer.BackendName} 运行全量硬门禁考核...");

        var pureVsLegacy = EvaluatePairedDuel(
            "Pure ReshadowNet (0-Search)",
            "Legacy Greedy Pilot",
            workerPools, heldOutDecks, pairCount: 56, baseSeed: 310000,
            makeChallenger: (rt, d) => new GumbelSearchPilot(rt, encoder, finalInferencer, d.Deck,
                simulationBudget: 0, enableExactLethalVerifier: false),
            makeDefender: (_, d) => new LegacyPilotAdapter(new Pilot(d.Ai, 77)),
            evidenceDirectory: Path.Combine(workDir, "duels", "pureVsLegacy"),
            evidenceFiles: [astBankPath, finalProdCkpt, finalProdRnet, Path.Combine(repoRoot, "tools", "reshadow_omega", "omega_core.py")]);

        var zeroVsLegacy = EvaluatePairedDuel(
            "ReshadowZero (Belief + Gumbel N=16)",
            "Legacy Greedy Pilot",
            workerPools, heldOutDecks, pairCount: 48, baseSeed: 360000,
            makeChallenger: (rt, d) => new GumbelSearchPilot(rt, encoder, finalInferencer, d.Deck,
                simulationBudget: 16, enableExactLethalVerifier: true),
            makeDefender: (_, d) => new LegacyPilotAdapter(new Pilot(d.Ai, 77)),
            evidenceDirectory: Path.Combine(workDir, "duels", "zeroVsLegacy"),
            evidenceFiles: [astBankPath, finalProdCkpt, finalProdRnet, Path.Combine(repoRoot, "tools", "reshadow_omega", "omega_core.py")]);

        var zeroVsPure = EvaluatePairedDuel(
            "ReshadowZero (Belief + Gumbel N=16)",
            "Pure ReshadowNet (0-Search)",
            workerPools, heldOutDecks, pairCount: 48, baseSeed: 390000,
            makeChallenger: (rt, d) => new GumbelSearchPilot(rt, encoder, finalInferencer, d.Deck,
                simulationBudget: 16, enableExactLethalVerifier: true),
            makeDefender: (rt, d) => new GumbelSearchPilot(rt, encoder, finalInferencer, d.Deck,
                simulationBudget: 0, enableExactLethalVerifier: false),
            evidenceDirectory: Path.Combine(workDir, "duels", "zeroVsPure"),
            evidenceFiles: [astBankPath, finalProdCkpt, finalProdRnet, Path.Combine(repoRoot, "tools", "reshadow_omega", "omega_core.py")]);

        var zeroVsTeacher = EvaluatePairedDuel(
            "ReshadowZero (Belief + Gumbel N=16)",
            "Gen-0 Symbolic Beam Teacher (w=5,d=4)",
            workerPools, heldOutDecks, pairCount: 56, baseSeed: 710000,
            makeChallenger: (rt, d) => new GumbelSearchPilot(rt, encoder, finalInferencer, d.Deck,
                simulationBudget: 16, enableExactLethalVerifier: true),
            makeDefender: (rt, d) => new BootstrapBeamTeacher(rt, d.Deck, sharedProfiles,
                beamWidth: 5, maxDepth: 4, bridgeTopK: 0, determinizations: 1),
            evidenceDirectory: Path.Combine(workDir, "duels", "zeroVsTeacher"),
            evidenceFiles: [astBankPath, finalProdCkpt, finalProdRnet, Path.Combine(repoRoot, "tools", "reshadow_omega", "omega_core.py")]);

        var puzzleRes = TacticalBenchmarkSuite.EvaluateAll(masterPool,
            (rt, d) => new GumbelSearchPilot(rt, encoder, finalInferencer, d,
                simulationBudget: 16, enableExactLethalVerifier: true), verbose: true);
        int puzzlesPassed = puzzleRes.Count(p => p.Passed);
        if (!OmegaEvaluationProtocol.TacticsGate(TacticalBenchmarkSuite.Review(puzzleRes, OmegaResearchRun.HashFile(astBankPath))).Passed)
        {
            string failedP = string.Join(", ", puzzleRes.Where(x => !x.Passed).Select(x => $"{x.Id}({x.Detail})"));
            throw new InvalidOperationException($"Stage 5 终局结果门禁失败；历史动作匹配 {puzzlesPassed}/{puzzleRes.Count}：{failedP}");
        }

        var zeroShotVsFull = EvaluateSeenIdAblation(
            repoRoot, workDir, astBankPath, finalProdCkpt, finalProdRnet,
            workerPools, masterPool, masterView, settings, encoder, heldOutCardIds, heldOutDecks);

        lock (_gates) _gates.Clear();
        string ablateOut = Path.Combine(modelsDir, "sv2_01_training_ablation.json");
        OmegaTrainingReport prevReport = null;
        if (File.Exists(ablateOut))
        {
            try { prevReport = JsonSerializer.Deserialize<OmegaTrainingReport>(File.ReadAllText(ablateOut), SearchSettings.JsonOptions); }
            catch { }
        }

        string s4Path = Path.Combine(workDir, "stage4_metrics.json");
        JsonElement s4Elem = File.Exists(s4Path)
            ? JsonDocument.Parse(File.ReadAllText(s4Path)).RootElement.Clone()
            : (prevReport is { Stage4BootstrapMetrics.ValueKind: JsonValueKind.Object } ? prevReport.Stage4BootstrapMetrics : default);
        var rnadList = new List<JsonElement>();
        foreach (var mf in new[] { "stage5_gen1_metrics.json", "stage5_gen2_metrics.json", "stage5_gen3_metrics.json", "stage5_clean_mid_metrics.json", "stage5_clean_final_metrics.json" })
        {
            string mp = Path.Combine(workDir, mf);
            if (File.Exists(mp)) rnadList.Add(JsonDocument.Parse(File.ReadAllText(mp)).RootElement.Clone());
        }
        if (rnadList.Count == 0 && prevReport?.Stage5RnadMetrics is { Count: > 0 } prevRnad)
            rnadList.AddRange(prevRnad);
        RecordGate(repoRoot, OmegaEvaluationProtocol.BeliefGate(s4Elem));
        RecordGate(repoRoot, OmegaEvaluationProtocol.DuelGate(OmegaEvaluationProtocol.FinalPolicy, pureVsLegacy));
        RecordGate(repoRoot, OmegaEvaluationProtocol.DuelGate(OmegaEvaluationProtocol.Teacher, zeroVsTeacher));
        RecordGate(repoRoot, OmegaEvaluationProtocol.TacticsGate(TacticalBenchmarkSuite.Review(puzzleRes, OmegaResearchRun.HashFile(astBankPath))));
        RecordGate(repoRoot, OmegaEvaluationProtocol.DuelGate(OmegaEvaluationProtocol.Mask, zeroShotVsFull));

        GateOutcome[] gSnap;
        lock (_gates) gSnap = _gates.ToArray();
        var updatedAblate = new OmegaTrainingReport(
            masterPool.PoolId, settings.EnabledPacks, encoder.NumCards, heldOutCardIds.OrderBy(x => x).ToArray(),
            s4Elem, rnadList, pureVsLegacy, zeroVsLegacy, zeroVsPure, zeroVsTeacher, zeroShotVsFull,
            puzzlesPassed, puzzleRes.Count, finalProdRnet, Math.Round(sw.Elapsed.TotalSeconds, 2), gSnap, OmegaEvaluationProtocol.Version, TacticalEvidence: TacticalBenchmarkSuite.Review(puzzleRes, OmegaResearchRun.HashFile(astBankPath)));
        string verifyDir = OmegaResearchRun.CreateRunDirectory(gameRoot, "verify");
        OmegaResearchRun.WriteJson(Path.Combine(verifyDir, "training-report.json"), updatedAblate);
        ProgressDocLogger.Log("", $"Omega verification run {verifyDir}");

        ProgressDocLogger.Log(repoRoot,
            $"[Stage 5 复验结果] PureNet vs Legacy={pureVsLegacy.Interval.Mean:P1} | Zero vs Legacy={zeroVsLegacy.Interval.Mean:P1} | Zero vs PureNet={zeroVsPure.Interval.Mean:P1} | Zero vs Teacher={zeroVsTeacher.Interval.Mean:P1} | 残局={puzzlesPassed}/12 | ZeroShot={zeroShotVsFull.Interval.Mean:P1} ({sw.Elapsed.TotalSeconds:F1}s)");

        if (metaGenerations > 0)
        {
            if (!OmegaEvaluationProtocol.DuelGate(OmegaEvaluationProtocol.Teacher, zeroVsTeacher).Passed ||
                !OmegaEvaluationProtocol.TacticsGate(TacticalBenchmarkSuite.Review(puzzleRes, OmegaResearchRun.HashFile(astBankPath))).Passed)
                throw new InvalidOperationException("The fairness evaluation is saved. Ecology requires passing teacher and tactical gates.");
            OmegaEcologyLab.RunLegendsRiseTabulaRasa(metaGenerations: metaGenerations, verbose: true);
        }
    }

    public static OmegaTrainingReport RunFullCurriculum(bool verbose = true)
    {
        lock (_gates) _gates.Clear();
        using var telemetry = new OmegaTiming();
        var totalSw = Stopwatch.StartNew();
        string gameRoot = Stage1SelfTest.FindGameRoot();
        string repoRoot = Directory.GetParent(gameRoot)!.FullName;
        string workDir = OmegaResearchRun.CreateRunDirectory(gameRoot, "train");
        ProgressDocLogger.Log("", $"Omega training run {workDir}");

        var settings = CreateStandardSubsetSettings(gameRoot);
        int workers = Setting("OMEGA_WORKERS", Math.Clamp(Environment.ProcessorCount, 4, 16), 1, 128);
        int trainingSeed = Setting("OMEGA_TRAIN_SEED", 20260417, 1, int.MaxValue);
        int evaluationBlocks = Setting("OMEGA_EVAL_BLOCKS", 56, 1, 10000);
        int Seed(int original) => Seeds.Combine(trainingSeed, original);
        string Epochs(int defaultValue) => Setting("OMEGA_EPOCHS", defaultValue, 1, 1000).ToString();
        string semantics = Environment.GetEnvironmentVariable("OMEGA_SEMANTICS") ?? "ordered";
        if (semantics is not ("legacy" or "ordered" or "text" or "id")) throw new ArgumentException("Unknown OMEGA_SEMANTICS.");
        double anchorKl = double.Parse(Environment.GetEnvironmentVariable("OMEGA_ANCHOR_KL") ?? "0.06",
            System.Globalization.CultureInfo.InvariantCulture);
        if (!double.IsFinite(anchorKl) || anchorKl < 0 || anchorKl > 1)
            throw new ArgumentException("OMEGA_ANCHOR_KL must be between 0 and 1.");
        string replaySetting = Environment.GetEnvironmentVariable("OMEGA_REPLAY_BC_FRACTION");
        double replayBcFraction = double.Parse(replaySetting ?? "0", System.Globalization.CultureInfo.InvariantCulture);
        if (!double.IsFinite(replayBcFraction) || replayBcFraction < 0 || replayBcFraction >= 1)
            throw new ArgumentException("OMEGA_REPLAY_BC_FRACTION must be in [0, 1).");
        var workerPools = Enumerable.Range(0, workers).Select(_ => settings.LoadPool(gameRoot)).ToArray();
        var masterPool = workerPools[0];
        var masterView = masterPool.ToCardPoolView();
        // 从头课程训练（--train-omega）必须基于当前代码与当前卡池重新生成干净紧凑的词表：
        // 若沿用 new OmegaEncoder(pool) 的默认行为，会自动读取磁盘上历史版本的
        // sv2_01_base_vocab.json，把旧扫描器遗留的「死词」一起带进新词表（占用嵌入槽位
        // 却永不出现，等于永久浪费模型容量并让 Token ID 分布偏离真实 AST）。
        // 递增微调与推理加载仍走默认路径（读配套 {stem}_base_vocab.json）。
        var freshSeed = new Dictionary<string, int>(StringComparer.Ordinal) { ["PAD"] = 0, ["UNK"] = 1 };
        var encoder = new OmegaEncoder(masterPool, freshSeed);
        var sharedProfiles = encoder.SemanticProfiles.ToDictionary(k => k.Key, v => v.Value);

        string astBankPath = Path.Combine(workDir, "sv2_01_ast_bank.json");
        encoder.SaveAstBankJson(astBankPath);

        var exclusions = ReadTrainingExclusions(masterPool);
        var heldOutCardIds = exclusions.CardIds.ToHashSet();
        var (trainDecks, heldOutDecks) = BuildDisjointTrainAndHoldoutDecks(masterPool, masterView, settings, encoder,
            heldOutCardIds, exclusions.CoreCombinations);
        OmegaResearchRun.WriteJson(Path.Combine(workDir, "rosters.json"), new
        {
            train = trainDecks.Select(d => new { d.Key, d.Deck }),
            holdout = heldOutDecks.Select(d => new { d.Key, d.Deck }),
            heldOutCardIds = heldOutCardIds.Order(),
            heldOutCoreCombinations = exclusions.CoreCombinations
        });
        var zeroShotIndices = heldOutCardIds
            .Where(cid => encoder.CardIdToIndex.ContainsKey(cid))
            .Select(cid => encoder.CardIdToIndex[cid].ToString())
            .ToArray();

        // =========================================================================
        // Stage 4: 多步符号引导教师轨迹 + 通用战术演练场 + DAgger (Ross et al. 2011) 协变量偏移校准
        // =========================================================================
        string bootTrajPath = Path.Combine(workDir, "stage4_bootstrap.otraj");
        string drillTrajPath = Path.Combine(workDir, "stage4_tactical_drills.otraj");
        string daggerTrajPath = Path.Combine(workDir, "stage4_dagger.otraj");
        var swStage = Stopwatch.StartNew();

        int bootGames = Setting("OMEGA_STAGE4_GAMES", 720, 1, 1000000);
        var bcInputs = new
        {
            version = 1,
            games = bootGames,
            seed = Seed(110000),
            astBank = OmegaResearchRun.HashFile(astBankPath),
            roster = OmegaResearchRun.HashFile(Path.Combine(workDir, "rosters.json")),
            engine = OmegaResearchRun.HashFile(typeof(OmegaTrainingPipeline).Assembly.Location),
            pool = OmegaResearchRun.HashFile(settings.PoolFile),
            packs = settings.EnabledPacks.Select(p =>
                OmegaResearchRun.HashFile(Path.Combine(
                    p is "基本卡" or "传说揭幕" ? Path.Combine(settings.PacksDirectory, "二代") : settings.PacksDirectory,
                    p, "pack.json"))).ToArray()
        };
        string bcInputPath = Path.Combine(workDir, "bc-inputs.json");
        string expectedRoster = Environment.GetEnvironmentVariable("OMEGA_EXPECT_TRAINING_ROSTER");
        if (!string.IsNullOrWhiteSpace(expectedRoster) && OmegaResearchRun.HashFile(expectedRoster) !=
            OmegaResearchRun.HashFile(Path.Combine(workDir, "rosters.json")))
            throw new InvalidDataException("Training roster differs from the frozen study plan.");
        OmegaResearchRun.WriteJson(bcInputPath, bcInputs);
        string resumeBc = Environment.GetEnvironmentVariable("OMEGA_RESUME_BC_FROM");
        if (!string.IsNullOrWhiteSpace(resumeBc) &&
            OmegaResearchRun.HashFile(Path.Combine(resumeBc, "bc-inputs.json")) != OmegaResearchRun.HashFile(bcInputPath))
            throw new InvalidDataException("The previous Stage 4 BC capture has different inputs.");
        ProgressDocLogger.Log(repoRoot, $"[Stage 4-BC] 启动 {bootGames} 局集束教师全阶段轨迹高速采样 (workers={workers})...");
        int bootSteps = OmegaTeacherCorpus.TryImport(Path.GetFileName(bootTrajPath), "bc", trainingSeed, bootGames,
            Seed(110000), astBankPath, Path.Combine(workDir, "rosters.json"), bootTrajPath, out int importedBootSteps)
            ? importedBootSteps : CollectTeacherTrajectoriesStreaming(
            repoRoot, workerPools, encoder, sharedProfiles, trainDecks, games: bootGames, baseSeed: Seed(110000), bootTrajPath,
            zeroShotExcludedIds: heldOutCardIds,
            previousOutput: string.IsNullOrWhiteSpace(resumeBc) ? null : Path.Combine(resumeBc, Path.GetFileName(bootTrajPath)));
        int counterfactualGames = Setting("OMEGA_CF_GAMES", 0, 0, 1000000);
        string cfPath = Path.Combine(workDir, "counterfactual.otraj");
        if (counterfactualGames > 0)
        {
            int rows = OmegaCounterfactual.Collect(workerPools, encoder, trainDecks, counterfactualGames,
                Seed(150000), cfPath, heldOutCardIds);
            ProgressDocLogger.Log(repoRoot, $"[Counterfactual] {rows} public transition labels in {counterfactualGames} source games.");
        }
        void AddCounterfactualArguments(List<string> arguments)
        {
            if (counterfactualGames > 0)
                arguments.AddRange(["--counterfactual-file", cfPath, "--counterfactual-weight", "0.30"]);
        }

        int drillCount = Setting("OMEGA_DRILLS", 640, 0, 100000);
        int drillSteps = drillCount == 0 ? 0 : OmegaTeacherCorpus.TryImport(Path.GetFileName(drillTrajPath), "tactical-drills",
            trainingSeed, drillCount, 66000, astBankPath, Path.Combine(workDir, "rosters.json"), drillTrajPath, out int importedDrillSteps)
            ? importedDrillSteps : CollectGenericTacticalDrills(workerPools, masterView, encoder, sharedProfiles,
                trainDecks, drillTrajPath, count: drillCount, zeroShotExcludedIds: heldOutCardIds, excludedCores: exclusions.CoreCombinations);
        ProgressDocLogger.Log(repoRoot, $"[Stage 4-BC] 采样完成：实战 {bootSteps} 步 + 战术演练 {drillSteps} 步 ({swStage.Elapsed.TotalSeconds:F1}s)，启动第 1 轮 CUDA 预训练...");

        string trainPy = Path.Combine(repoRoot, "tools", "reshadow_omega", "train_omega.py");
        string stage4BcCkpt = Path.Combine(workDir, "stage4_bc.pt");
        string stage4BcRnet = Path.Combine(workDir, "stage4_bc.rnet");
        string stage4Ckpt = Path.Combine(workDir, "stage4_bootstrap.pt");
        string stage4Rnet = Path.Combine(workDir, "stage4_bootstrap.rnet");
        string stage4MetricsPath = Path.Combine(workDir, "stage4_metrics.json");

        var s4BcArgs = new List<string>
        {
            trainPy,
            "--ast-bank", astBankPath,
            "--semantics", semantics,
            "--traj-files", bootTrajPath, drillTrajPath,
            "--out-ckpt", stage4BcCkpt,
            "--out-rnet", stage4BcRnet,
            "--out-metrics", Path.Combine(workDir, "bc-metrics.json"),
            "--seed", trainingSeed.ToString(),
            "--epochs", Epochs(16),
            "--batch-size", "256",
            "--lr", "0.0020",
            "--rnad-kl", "0.0",
            "--zero-shot-indices"
        };
        s4BcArgs.AddRange(zeroShotIndices);
        AddCounterfactualArguments(s4BcArgs);
        using (OmegaTiming.Begin("bc-learner-process")) RunLearner(s4BcArgs);

        // Stage 4-DAgger: 在训练牌组上令 0-搜索裸网络与对手实战交互，对实际踏入的分布外状态由集束教师在线标注纠正，根除模仿学习协变量偏移！
        swStage.Restart();
        int daggerGames = Setting("OMEGA_DAGGER_GAMES", 420, 1, 1000000);
        using (var bcSimd = ManagedCudaInferencer.CreateBestAvailable(repoRoot, astBankPath, stage4BcCkpt, stage4BcRnet,
            encoder.NumCards, preferCuda: true, encoder: encoder))
        {
            ProgressDocLogger.Log(repoRoot, $"[Stage 4-DAgger] 启动 {daggerGames} 局在线专家纠偏聚合采样 (Ross et al., AISTATS 2011)...");
            int dagSteps = CollectDaggerInteractiveTrajectories(
                repoRoot, workerPools, encoder, sharedProfiles, bcSimd, trainDecks, games: daggerGames, baseSeed: Seed(220000), daggerTrajPath,
                zeroShotExcludedIds: heldOutCardIds);
            ProgressDocLogger.Log(repoRoot, $"[Stage 4-DAgger] 产出 {dagSteps} 个在线纠偏状态步 ({swStage.Elapsed.TotalSeconds:F1}s)，执行 DAgger 聚合微调...");
        }

        var s4Args = new List<string>
        {
            trainPy,
            "--ast-bank", astBankPath,
            "--semantics", semantics,
            "--traj-files", bootTrajPath, drillTrajPath, daggerTrajPath,
            "--init-ckpt", stage4BcCkpt,
            "--out-ckpt", stage4Ckpt,
            "--out-rnet", stage4Rnet,
            "--out-metrics", stage4MetricsPath,
            "--seed", (Seed(1) & int.MaxValue).ToString(),
            "--epochs", Epochs(12),
            "--batch-size", "256",
            "--lr", "0.0010",
            "--rnad-kl", "0.0",
            "--zero-shot-indices"
        };
        s4Args.AddRange(zeroShotIndices);
        AddCounterfactualArguments(s4Args);
        using (OmegaTiming.Begin("dagger-learner-process")) RunLearner(s4Args);

        var stage4Json = JsonDocument.Parse(File.ReadAllText(stage4MetricsPath)).RootElement.Clone();
        RecordGate(repoRoot, OmegaEvaluationProtocol.BeliefGate(stage4Json));

        AblationMatchupSummary s4PureVsLegacy;
        using (var stage4Inferencer = ManagedCudaInferencer.CreateBestAvailable(
                   repoRoot, astBankPath, stage4Ckpt, stage4Rnet, encoder.NumCards, preferCuda: true, encoder: encoder))
        {
            s4PureVsLegacy = EvaluatePairedDuel(
                "Stage4 Pure ReshadowNet (0-Search)",
                "Legacy Greedy Pilot",
                workerPools,
                heldOutDecks,
                pairCount: evaluationBlocks,
                baseSeed: 310000,
                makeChallenger: (rt, d) => new GumbelSearchPilot(rt, encoder, stage4Inferencer, d.Deck,
                    simulationBudget: 0, enableExactLethalVerifier: false),
                makeDefender: (_, d) => new LegacyPilotAdapter(new Pilot(d.Ai, 77)),
            evidenceDirectory: Path.Combine(workDir, "duels", "s4PureVsLegacy"),
            evidenceFiles: [astBankPath, stage4Ckpt, stage4Rnet, Path.Combine(repoRoot, "tools", "reshadow_omega", "omega_core.py")]);

            ProgressDocLogger.Log(repoRoot, $"[Stage 4 Gate-4B] 纯裸网络(0搜索) vs 旧贪心AI 留出集胜率：{s4PureVsLegacy.Interval.Mean:P1} [{s4PureVsLegacy.Interval.Low95:P1}, {s4PureVsLegacy.Interval.High95:P1}]");
            RecordGate(repoRoot, OmegaEvaluationProtocol.DuelGate(OmegaEvaluationProtocol.Stage4Policy, s4PureVsLegacy));
        }

        // =========================================================================
        // Stage 5: CUDA 批推理加速 Gumbel Sequential-Halving 信念采样联赛自对弈 + R-NaD 训练
        // =========================================================================
        var rnadMetricsList = new List<JsonElement>();
        string currentCkpt = stage4Ckpt;
        string currentRnet = stage4Rnet;
        string anchorCkpt = stage4Ckpt;
        var leagueRnets = new List<string> { stage4Rnet };
        var gumbelTrajs = new List<string>();

        int rnadGens = Setting("OMEGA_STAGE5_GENS", 3, 0, 1000);
        int selfPlayGames = Setting("OMEGA_STAGE5_GAMES", 280, 1, 1000000);

        for (int gen = 1; gen <= rnadGens; gen++)
        {
            swStage.Restart();
            string genTraj = Path.Combine(workDir, $"stage5_gumbel_gen{gen}.otraj");
            string historicalRnet = leagueRnets[Math.Max(0, leagueRnets.Count - 2)];
            using (var curModel = ManagedCudaInferencer.CreateBestAvailable(
                       repoRoot, astBankPath, currentCkpt, currentRnet, encoder.NumCards, preferCuda: true, encoder: encoder))
            using (var anchorSimd = historicalRnet == currentRnet ? null : ManagedCudaInferencer.CreateBestAvailable(repoRoot, astBankPath,
                Path.ChangeExtension(historicalRnet, ".pt"), historicalRnet, encoder.NumCards, preferCuda: true, encoder: encoder))
            {
                ProgressDocLogger.Log(repoRoot, $"[Stage 5 Gen-{gen}/{rnadGens}] 使用 {curModel.BackendName} 运行 {selfPlayGames} 局 Gumbel 信念采样联赛自对弈...");
                int gSteps = CollectGumbelSelfPlayStreaming(
                    repoRoot, workerPools, encoder, sharedProfiles, curModel, anchorSimd ?? curModel, trainDecks,
                    games: selfPlayGames, baseSeed: Seed(400000 + gen * 10000), genTraj, heldOutCardIds,
                    exclusions.CoreCombinations);
                ProgressDocLogger.Log(repoRoot, $"[Stage 5 Gen-{gen}/{rnadGens}] 产出 {gSteps} 个搜索蒸馏样本 ({swStage.Elapsed.TotalSeconds:F1}s)，执行锚点正则更新...");
            }
            gumbelTrajs.Add(genTraj);

            // 采用滑动课程窗口：Gen 1 保留完整 Stage 4 基础，Gen >= 2 移除浅层 bootTrajPath 以防 58 轮过拟合稀释高阶自对弈改进策略
            var activeTrajs = gen == 1
                ? new List<string> { bootTrajPath, drillTrajPath, daggerTrajPath }
                : new List<string> { drillTrajPath, daggerTrajPath };
            // 231.md 维度4 修复：滑动窗口硬上限保留最近 4 代 Gumbel 搜索轨迹
            activeTrajs.AddRange(gumbelTrajs.TakeLast(4));

            string nextCkpt = Path.Combine(workDir, $"stage5_gen{gen}.pt");
            string nextRnet = Path.Combine(workDir, $"stage5_gen{gen}.rnet");
            string nextMetrics = Path.Combine(workDir, $"stage5_gen{gen}_metrics.json");

            var pyArgs = new List<string> { trainPy, "--ast-bank", astBankPath, "--semantics", semantics, "--traj-files" };
            pyArgs.AddRange(activeTrajs);
            if (gen >= 2 && replaySetting != null)
                pyArgs.AddRange(["--replay-bc-file", bootTrajPath, "--replay-bc-fraction",
                    replayBcFraction.ToString(System.Globalization.CultureInfo.InvariantCulture)]);
            pyArgs.AddRange([
                "--init-ckpt", currentCkpt,
                "--rnad-anchor", anchorCkpt,
                "--rnad-kl", anchorKl.ToString(System.Globalization.CultureInfo.InvariantCulture),
                "--out-ckpt", nextCkpt,
                "--out-rnet", nextRnet,
                "--out-metrics", nextMetrics,
                "--epochs", Epochs(10),
                "--batch-size", "256",
                "--lr", "0.0008",
                "--seed", (Seed(gen) & int.MaxValue).ToString(),
                "--zero-shot-indices"
            ]);
            pyArgs.AddRange(zeroShotIndices);
            AddCounterfactualArguments(pyArgs);
            using (OmegaTiming.Begin("self-play-learner-process")) RunLearner(pyArgs);

            rnadMetricsList.Add(JsonDocument.Parse(File.ReadAllText(nextMetrics)).RootElement.Clone());
            anchorCkpt = currentCkpt;
            currentCkpt = nextCkpt;
            currentRnet = nextRnet;
            leagueRnets.Add(nextRnet);
        }

        string finalProdRnet = currentRnet;
        string finalProdCkpt = currentCkpt;

        // =========================================================================
        // Stage 5 全矩阵消融与三重学术硬门禁考核（零人工教师外挂干预！）
        // =========================================================================
        using var finalInferencer = ManagedCudaInferencer.CreateBestAvailable(
            repoRoot, astBankPath, finalProdCkpt, finalProdRnet, encoder.NumCards, preferCuda: true, encoder: encoder);

        // 消融 1 (Gate 4B 终审): 纯裸网络 (0 搜索) vs 旧贪心 AI (>= 75.0%)
        var pureNetVsLegacy = EvaluatePairedDuel(
            "Pure ReshadowNet (0-Search)",
            "Legacy Greedy Pilot",
            workerPools, heldOutDecks, pairCount: evaluationBlocks, baseSeed: 315000,
            makeChallenger: (rt, d) => new GumbelSearchPilot(rt, encoder, finalInferencer, d.Deck,
                simulationBudget: 0, enableExactLethalVerifier: false),
            makeDefender: (_, d) => new LegacyPilotAdapter(new Pilot(d.Ai, 77)),
            evidenceDirectory: Path.Combine(workDir, "duels", "pureNetVsLegacy"),
            evidenceFiles: [astBankPath, finalProdCkpt, finalProdRnet, Path.Combine(repoRoot, "tools", "reshadow_omega", "omega_core.py")]);
        ProgressDocLogger.Log(repoRoot, $"[Ablation 1] Pure ReshadowNet (0-Search) vs Legacy Greedy: {pureNetVsLegacy.Interval.Mean:P1} [{pureNetVsLegacy.Interval.Low95:P1}, {pureNetVsLegacy.Interval.High95:P1}]");
        RecordGate(repoRoot, OmegaEvaluationProtocol.DuelGate(OmegaEvaluationProtocol.FinalPolicy, pureNetVsLegacy));

        // 消融 2: 完整 ReshadowZero (Gumbel N=16) vs 旧贪心 AI
        var zeroVsLegacy = EvaluatePairedDuel(
            "ReshadowZero (Belief + Gumbel N=16 + R-NaD)",
            "Legacy Greedy Pilot",
            workerPools, heldOutDecks, pairCount: evaluationBlocks, baseSeed: 365000,
            makeChallenger: (rt, d) => new GumbelSearchPilot(rt, encoder, finalInferencer, d.Deck,
                simulationBudget: 16, enableExactLethalVerifier: true),
            makeDefender: (_, d) => new LegacyPilotAdapter(new Pilot(d.Ai, 77)),
            evidenceDirectory: Path.Combine(workDir, "duels", "zeroVsLegacy"),
            evidenceFiles: [astBankPath, finalProdCkpt, finalProdRnet, Path.Combine(repoRoot, "tools", "reshadow_omega", "omega_core.py")]);
        ProgressDocLogger.Log(repoRoot, $"[Ablation 2] ReshadowZero (Gumbel N=16) vs Legacy Greedy: {zeroVsLegacy.Interval.Mean:P1} [{zeroVsLegacy.Interval.Low95:P1}, {zeroVsLegacy.Interval.High95:P1}]");

        // 消融 3: 完整 ReshadowZero (Gumbel N=16) vs 纯裸网络 (0 搜索) — 验证 Gumbel 搜索严格策略提升
        var zeroVsPureNet = EvaluatePairedDuel(
            "ReshadowZero (Belief + Gumbel N=16 + R-NaD)",
            "Pure ReshadowNet (0-Search)",
            workerPools, heldOutDecks, pairCount: evaluationBlocks, baseSeed: 395000,
            makeChallenger: (rt, d) => new GumbelSearchPilot(rt, encoder, finalInferencer, d.Deck,
                simulationBudget: 16, enableExactLethalVerifier: true),
            makeDefender: (rt, d) => new GumbelSearchPilot(rt, encoder, finalInferencer, d.Deck,
                simulationBudget: 0, enableExactLethalVerifier: false),
            evidenceDirectory: Path.Combine(workDir, "duels", "zeroVsPureNet"),
            evidenceFiles: [astBankPath, finalProdCkpt, finalProdRnet, Path.Combine(repoRoot, "tools", "reshadow_omega", "omega_core.py")]);
        ProgressDocLogger.Log(repoRoot, $"[Ablation 3] ReshadowZero (Gumbel N=16) vs Pure ReshadowNet (0-Search): {zeroVsPureNet.Interval.Mean:P1} [{zeroVsPureNet.Interval.Low95:P1}, {zeroVsPureNet.Interval.High95:P1}]");

        // Gate 5A: 完整 ReshadowZero (Gumbel N=16) vs 多步符号集束教师 (w=5, d=4) (> 58.0%)
        var zeroVsTeacher = EvaluatePairedDuel(
            "ReshadowZero (Belief + Gumbel N=16 + R-NaD)",
            "Gen-0 Symbolic Beam Teacher (w=5,d=4)",
            workerPools, heldOutDecks, pairCount: evaluationBlocks, baseSeed: 710000,
            makeChallenger: (rt, d) => new GumbelSearchPilot(rt, encoder, finalInferencer, d.Deck,
                simulationBudget: 16, enableExactLethalVerifier: true),
            makeDefender: (rt, d) => new BootstrapBeamTeacher(rt, d.Deck, sharedProfiles,
                beamWidth: 5, maxDepth: 4, bridgeTopK: 0, determinizations: 1),
            evidenceDirectory: Path.Combine(workDir, "duels", "zeroVsTeacher"),
            evidenceFiles: [astBankPath, finalProdCkpt, finalProdRnet, Path.Combine(repoRoot, "tools", "reshadow_omega", "omega_core.py")]);
        ProgressDocLogger.Log(repoRoot, $"[Stage 5 Gate-5A] ReshadowZero vs Gen-0 Beam Teacher(w=5,d=4) 胜率：{zeroVsTeacher.Interval.Mean:P1} [{zeroVsTeacher.Interval.Low95:P1}, {zeroVsTeacher.Interval.High95:P1}]");
        RecordGate(repoRoot, OmegaEvaluationProtocol.DuelGate(OmegaEvaluationProtocol.Teacher, zeroVsTeacher));

        // Gate 5B: 12 道标准战术残局 100% 通过（GumbelSearchPilot 内部零 BootstrapBeamTeacher 引用！）
        var puzzleRes = TacticalBenchmarkSuite.EvaluateAll(masterPool,
            (rt, d) => new GumbelSearchPilot(rt, encoder, finalInferencer, d,
                simulationBudget: 16, enableExactLethalVerifier: true), verbose: verbose);
        int puzzlesPassed = puzzleRes.Count(p => p.Passed);
        string failedP = puzzlesPassed < puzzleRes.Count
            ? " 未过: " + string.Join(", ", puzzleRes.Where(x => !x.Passed).Select(x => $"{x.Id}({x.Detail})"))
            : "";
        ProgressDocLogger.Log(repoRoot, $"[Stage 5 Gate-5B] 12 题标准战术残局通过率：{puzzlesPassed}/{puzzleRes.Count}{failedP}");
        RecordGate(repoRoot, OmegaEvaluationProtocol.TacticsGate(TacticalBenchmarkSuite.Review(puzzleRes, OmegaResearchRun.HashFile(astBankPath))));

        // Gate 5C measures dependence on ID residuals for previously seen cards.
        var zeroShotVsFull = EvaluateSeenIdAblation(
            repoRoot, workDir, astBankPath, finalProdCkpt, finalProdRnet,
            workerPools, masterPool, masterView, settings, encoder, heldOutCardIds, heldOutDecks, evaluationBlocks);

        ProgressDocLogger.Log(repoRoot,
            $"[Stage 5 Gate-5C] Seen-card ID ablation: {zeroShotVsFull.Interval.Mean:P1} " +
            $"[{zeroShotVsFull.Interval.Low95:P1}, {zeroShotVsFull.Interval.High95:P1}]");
        RecordGate(repoRoot, OmegaEvaluationProtocol.DuelGate(OmegaEvaluationProtocol.Mask, zeroShotVsFull));

        totalSw.Stop();
        GateOutcome[] gateSnapshot;
        lock (_gates) gateSnapshot = _gates.ToArray();
        int gatesPassed = gateSnapshot.Count(g => g.Passed);

        var report = new OmegaTrainingReport(
            masterPool.PoolId,
            settings.EnabledPacks,
            encoder.NumCards,
            heldOutCardIds.OrderBy(x => x).ToArray(),
            stage4Json,
            rnadMetricsList,
            pureNetVsLegacy,
            zeroVsLegacy,
            zeroVsPureNet,
            zeroVsTeacher,
            zeroShotVsFull,
            puzzlesPassed,
            puzzleRes.Count,
            finalProdRnet,
            Math.Round(totalSw.Elapsed.TotalSeconds, 2),
            gateSnapshot, OmegaEvaluationProtocol.Version, s4PureVsLegacy, TacticalBenchmarkSuite.Review(puzzleRes, OmegaResearchRun.HashFile(astBankPath)));

        string reportPath = Path.Combine(workDir, "training-report.json");
        OmegaResearchRun.WriteJson(reportPath, report);
        OmegaResearchRun.WriteJson(Path.Combine(workDir, "timing.json"), telemetry.Snapshot());
        OmegaResearchRun.WriteJson(Path.Combine(workDir, "candidate.json"), new
        {
            status = "awaiting-sealed-evaluation",
            rnet = finalProdRnet, checkpoint = finalProdCkpt,
            weightsSha256 = OmegaResearchRun.HashFile(finalProdRnet),
            checkpointSha256 = OmegaResearchRun.HashFile(finalProdCkpt),
            astBankSha256 = OmegaResearchRun.HashFile(astBankPath),
            trainingRosterSha256 = OmegaResearchRun.HashFile(Path.Combine(workDir, "rosters.json")),
            reportSha256 = OmegaResearchRun.HashFile(reportPath),
            trainingSeed, semantics, anchorKl, replayBcFraction, workers, bootGames, daggerGames, drillCount, counterfactualGames,
            rnadGens, selfPlayGames, evaluationBlocks,
            teacherCorpusProvenanceSha256 = File.Exists(Path.Combine(workDir, "teacher-corpus-provenance.json"))
                ? OmegaResearchRun.HashFile(Path.Combine(workDir, "teacher-corpus-provenance.json")) : null,
            trajectoryHashes = Directory.EnumerateFiles(workDir, "*.otraj").OrderBy(x => x, StringComparer.Ordinal)
                .ToDictionary(Path.GetFileName, OmegaResearchRun.HashFile)
        });
        ProgressDocLogger.Log(repoRoot,
            $"[Stage 5 考核汇总 {gatesPassed}/{gateSnapshot.Length}] PureNet={pureNetVsLegacy.Interval.Mean:P1} | ZeroVsTeacher={zeroVsTeacher.Interval.Mean:P1} | Puzzles={puzzlesPassed}/12 | ZeroShot={zeroShotVsFull.Interval.Mean:P1} (总耗时 {report.TotalElapsedSeconds:F1}s)");
        return report;
    }

    private static int Setting(string name, int fallback, int min, int max)
    {
        string value = Environment.GetEnvironmentVariable(name);
        if (value == null) return fallback;
        if (!int.TryParse(value, out int n) || n < min || n > max)
            throw new ArgumentException($"{name} must be between {min} and {max}.");
        return n;
    }

    private static TrainingExclusions ReadTrainingExclusions(CardPoolRuntime pool)
    {
        string path = Environment.GetEnvironmentVariable("OMEGA_EXCLUSION_PLAN");
        if (string.IsNullOrWhiteSpace(path)) return new(SelectHeldOutZeroShotCardIds(pool).Order().ToArray(), []);
        var plan = JsonSerializer.Deserialize<TrainingExclusions>(File.ReadAllText(path), SearchSettings.JsonOptions)
            ?? throw new InvalidDataException("Empty training exclusion plan.");
        int[] cards = plan.CardIds ?? [];
        int[][] combinations = plan.CoreCombinations ?? [];
        if (combinations.Any(c => c == null || c.Distinct().Count() < 2)
            || cards.Concat(combinations.SelectMany(c => c)).Any(id => !pool.AllCards.TryGetValue(id, out var card) || card.IsToken))
            throw new InvalidDataException("Training exclusions require registered collectible cards and combinations of at least two cards.");
        return new(cards.Distinct().Order().ToArray(), combinations);
    }

    private static bool ContainsExcludedCore(Candidate deck, int[][] excluded)
        => excluded?.Any(core => core.All(id => deck.Deck.Cards.Any(x => x.cardId == id))) == true;

    internal static void RequireStandardSubset(CardPoolRuntime pool)
    {
        var packs = pool.EnabledPackIds.Select(p => p switch
        {
            "sv2-basic" => "基本卡", "sv2-01" => "传说揭幕", _ => p
        }).ToHashSet(StringComparer.Ordinal);
        if (!packs.SetEquals(["基本卡", "传说揭幕"]))
            throw new InvalidOperationException("正式演化要求基本卡和传说揭幕。实际启用包为 " + string.Join(", ", packs.Order()));
    }

    internal static SearchSettings CreateStandardSubsetSettings(string gameRoot)
    {
        string data = Path.Combine(gameRoot, "data");
        string oldPool = Path.Combine(data, "pools", "official-standard.pool.json");
        bool historicalLayout = File.Exists(oldPool);
        return new()
        {
            PoolFile = historicalLayout ? oldPool : Path.Combine(data, "二代", "二代.pool.json"),
            PacksDirectory = historicalLayout ? Path.Combine(data, "packs") : data,
            EnabledPacks = historicalLayout ? ["sv2-basic", "sv2-01"] : ["基本卡", "传说揭幕"],
            Ais = SevenClans.Select(c => new AiSettings { Id = c, LeaderClan = c, IncludeNeutral = true }).ToArray(),
        };
    }

    internal static HashSet<int> SelectHeldOutZeroShotCardIds(CardPoolRuntime masterPool)
        => masterPool.AllCards.Values
            .Where(c => !c.IsToken && c.PackId is ("sv2-01" or "传说揭幕") && c.Rarity >= 3)
            .OrderBy(c => c.CardId)
            .Where((_, i) => i % 4 == 0)
            .Take(10)
            .Select(c => c.CardId)
            .ToHashSet();

    /// <summary>
    /// 232.md 维度6 P1 修复：仅屏蔽 10 张已学出非零 ID 残差的高稀有度核心卡，
    /// 不再混入本就没有 id_residual 的物理留出卡（避免 50% 恒等镜像稀释真实 ID 消融退化）。
    /// </summary>
    private static HashSet<int> BuildZeroShotEvalMaskIds(CardPoolRuntime masterPool, HashSet<int> heldOutCardIds)
    {
        var mask = new HashSet<int>();
        foreach (var cid in masterPool.AllCards.Values
            .Where(c => !c.IsToken && c.PackId is ("sv2-01" or "传说揭幕") && c.Rarity >= 3 && !heldOutCardIds.Contains(c.CardId))
            .OrderBy(c => c.CardId)
            .Where((_, i) => i % 3 == 0)
            .Take(10)
            .Select(c => c.CardId))
        {
            mask.Add(cid);
        }
        return mask;
    }

    private static AblationMatchupSummary EvaluateSeenIdAblation(
        string repoRoot,
        string workDir,
        string astBankPath,
        string fullCkptPath,
        string fullRnetPath,
        CardPoolRuntime[] workerPools,
        CardPoolRuntime masterPool,
        CardPool masterView,
        SearchSettings settings,
        OmegaEncoder encoder,
        HashSet<int> heldOutCardIds,
        IReadOnlyList<Candidate> heldOutDecks,
        int blocks = 48)
    {
        blocks = Setting("OMEGA_ID_ABLATION_BLOCKS", blocks, 1, 10000);
        var zeroShotEvalMaskIds = BuildZeroShotEvalMaskIds(masterPool, heldOutCardIds);
        var zeroShotDecks = BuildZeroShotTestDecks(masterPool, masterView, settings, zeroShotEvalMaskIds, heldOutDecks);
        string zsRnetPath = Path.Combine(workDir, "zs_eval_masked.rnet");
        string zsCheckpointPath = Path.Combine(workDir, "zs_eval_masked.pt");
        string omegaCorePy = Path.Combine(repoRoot, "tools", "reshadow_omega", "omega_core.py");

        var args = new List<string>
        {
            omegaCorePy,
            "--mode", "adapt",
            "--ast-bank", astBankPath,
            "--ckpt", fullCkptPath,
            "--rnet", zsRnetPath,
            "--out-ckpt", zsCheckpointPath,
            "--zero-shot-indices"
        };
        foreach (int cid in zeroShotEvalMaskIds.OrderBy(x => x))
            if (encoder.CardIdToIndex.TryGetValue(cid, out int idx))
                args.Add(idx.ToString());

        Stage3SelfTest.RunPython(args);
        encoder.SaveBaseVocabJson(Path.Combine(workDir, "zs_eval_masked_base_vocab.json"));
        using var zsSimd = ManagedCudaInferencer.CreateBestAvailable(repoRoot, astBankPath, zsCheckpointPath, zsRnetPath,
            encoder.NumCards, preferCuda: true, encoder: encoder);
        using var fullSimd = ManagedCudaInferencer.CreateBestAvailable(repoRoot, astBankPath, fullCkptPath, fullRnetPath,
            encoder.NumCards, preferCuda: true, encoder: encoder);
        var report = EvaluatePairedDuel(
                "ReshadowZero (Seen High-Rarity AST-Only)",
                "ReshadowZero (Full ID + AST)",
                workerPools,
                zeroShotDecks,
                pairCount: blocks,
                baseSeed: 820000,
                makeChallenger: (rt, d) => new GumbelSearchPilot(rt, encoder, zsSimd, d.Deck,
                    simulationBudget: 8, enableExactLethalVerifier: true),
                makeDefender: (rt, d) => new GumbelSearchPilot(rt, encoder, fullSimd, d.Deck,
                    simulationBudget: 8, enableExactLethalVerifier: true),
            evidenceDirectory: Path.Combine(workDir, "duels", "zero-shot-ast"),
            evidenceFiles: [astBankPath, zsRnetPath, fullRnetPath, zsCheckpointPath, fullCkptPath,
                Path.Combine(repoRoot, "tools", "reshadow_omega", "omega_core.py")]);
        RequireHealthyInference(zsSimd);
        RequireHealthyInference(fullSimd);
        return report;
    }

    private static void RequireHealthyInference(IOmegaInferencer model)
    {
        if (Environment.GetEnvironmentVariable("OMEGA_USE_CUDA") == "1" && model is NativeSimdInferencer)
            throw new InvalidOperationException("CUDA was required but a native CPU predictor was supplied.");
        if (model is ManagedCudaInferencer managed &&
            (managed.Counters.CudaFaults != 0 || managed.Counters.SimdItems != 0))
            throw new InvalidOperationException("CUDA training or evaluation recorded a fault or SIMD fallback.");
    }

    internal static (List<Candidate> TrainDecks, List<Candidate> HeldOutDecks) BuildDisjointTrainAndHoldoutDecks(
        CardPoolRuntime masterPool, CardPool masterView, SearchSettings settings, OmegaEncoder encoder,
        IReadOnlySet<int> zeroShotExcludedIds = null, int[][] excludedCores = null)
    {
        var trainGenerators = settings.Ais
            .Select(ai => new SynergyDeckGenerator(masterPool, masterView, ai, encoder.SemanticProfiles, extraExcludedCardIds: zeroShotExcludedIds))
            .ToArray();
        var holdoutGenerators = settings.Ais
            .Select(ai => new SynergyDeckGenerator(masterPool, masterView, ai, encoder.SemanticProfiles))
            .ToArray();

        var trainRng = new Random(41001);
        var heldOutRng = new Random(92001);
        var trainDecks = new List<Candidate>(84);
        var heldOutDecks = new List<Candidate>(21);
        var trainKeys = new HashSet<string>();

        (double Pace, double Burst)[] trainAnchors =
        [
            (0.12, 0.15), (0.28, 0.30), (0.45, 0.42),
            (0.62, 0.55), (0.76, 0.78), (0.88, 0.92),
        ];
        (double Pace, double Burst)[] holdoutAnchors =
        [
            (0.22, 0.24), (0.52, 0.48), (0.80, 0.86),
        ];
        for (int gIdx = 0; gIdx < settings.Ais.Length; gIdx++)
        {
            var tGen = trainGenerators[gIdx];
            var hGen = holdoutGenerators[gIdx];
            foreach (var (pace, burst) in trainAnchors)
            {
                for (int rep = 0; rep < 2; rep++)
                {
                    for (int tries = 0; tries < 32; tries++)
                    {
                        var d = tGen.SampleTabulaRasa(trainRng, pace, burst);
                        if (d != null && !ContainsExcludedCore(d, excludedCores) && trainKeys.Add(d.Key))
                        { trainDecks.Add(d); break; }
                    }
                }
            }
            foreach (var (pace, burst) in holdoutAnchors)
            {
                for (int tries = 0; tries < 64; tries++)
                {
                    var d = hGen.SampleTabulaRasa(heldOutRng, pace, burst);
                    if (d != null && !trainKeys.Contains(d.Key)) { heldOutDecks.Add(d); break; }
                }
            }
        }
        if (trainDecks.Count == 0 || heldOutDecks.Count == 0)
            throw new InvalidOperationException("The training split requires nonempty train and held-out rosters.");
        Candidate Freeze(Candidate candidate)
        {
            var deck = OmegaEvidence.FrozenDeck(candidate.Deck);
            return candidate with { Deck = deck, Profile = DeckRuleResolver.ResolveAndValidate(deck, masterView) };
        }
        return (trainDecks.Select(Freeze).ToList(), heldOutDecks.Select(Freeze).ToList());
    }

    private static List<Candidate> BuildZeroShotTestDecks(
        CardPoolRuntime pool, CardPool view, SearchSettings settings,
        HashSet<int> zeroShotIds, IReadOnlyList<Candidate> fallbackDecks)
    {
        var list = new List<Candidate>();
        foreach (var cid in zeroShotIds.OrderBy(x => x))
        {
            if (!pool.AllCards.TryGetValue(cid, out var def)) continue;
            string clan = def.Clan.IsValid && !string.IsNullOrEmpty(def.Clan.Name) && def.Clan.Name != "中立"
                ? def.Clan.Name : "皇家护卫";
            var baseCand = fallbackDecks.FirstOrDefault(d => d.Deck.LeaderClan == clan) ?? fallbackDecks[0];
            var cards = baseCand.Deck.Cards.ToDictionary(x => x.cardId, x => x.count);
            if (!cards.ContainsKey(cid))
            {
                int rem = 3;
                foreach (var k in cards.Keys.OrderByDescending(k => cards[k]).ToArray())
                {
                    if (rem <= 0) break;
                    int drop = Math.Min(rem, cards[k]);
                    cards[k] -= drop;
                    if (cards[k] <= 0) cards.Remove(k);
                    rem -= drop;
                }
                cards[cid] = 3 - rem;
            }
            var modDeck = new ConstructedDeck
            {
                PoolId = view.PoolId,
                LeaderClan = baseCand.Deck.LeaderClan,
                Cards = cards.Select(kv => (kv.Key, kv.Value)).OrderBy(x => x.Key).ToList(),
            };
            var prof = DeckRuleResolver.ResolveAndValidate(modDeck, view);
            if (prof.IsValid)
                list.Add(new Candidate(baseCand.Ai, modDeck, prof, "zs-" + cid));
        }
        return list.Count >= 4 ? list : fallbackDecks.ToList();
    }

    private static int CollectTeacherTrajectoriesStreaming(
        string repoRoot,
        CardPoolRuntime[] workerPools,
        OmegaEncoder encoder,
        Dictionary<int, CardSemanticProfile> sharedProfiles,
        IReadOnlyList<Candidate> decks,
        int games,
        int baseSeed,
        string outPath,
        IReadOnlySet<int> zeroShotExcludedIds = null,
        string previousOutput = null)
    {
        var views = workerPools.Select(p => p.ToCardPoolView()).ToArray();
        // 构筑牌表剔除只能挡住「主动携带」，挡不住对局中经卡池随机生成 / 发现刷出的留出卡；
        // 这些样本必须以零样本 AST 通道编码，故全程带上掩码。
        var zsMask = zeroShotExcludedIds != null ? new HashSet<int>(zeroShotExcludedIds) : null;
        int totalSteps = 0, completedGames = 0;
        var writeLock = new object();
        var shards = CaptureShards(outPath, encoder, decks, "bc", games, baseSeed, zeroShotExcludedIds, previous: previousOutput);

        Parallel.For(0, workerPools.Length, w =>
        {
            var rt = workerPools[w];
            var vw = views[w];
            for (int g = w; g < games; g += workerPools.Length)
            {
                int seed = Seeds.Combine(baseSeed, g);
                int recovered = shards.Restore(g, seed);
                if (recovered > 0)
                {
                    lock (writeLock)
                    {
                        totalSteps += recovered;
                        completedGames++;
                    }
                    continue;
                }
                var d0 = decks[g % decks.Count];
                var d1 = decks[(g * 5 + 3) % decks.Count];

                // 多步集束教师内战 + 多步集束教师对阵旧贪心 AI（升级至 w=4,d=3 消除浅层短视偏差）
                bool vsLegacy = (g % 3 != 0);
                ITacticalAgent t0 = new BootstrapBeamTeacher(rt, d0.Deck, sharedProfiles, beamWidth: 4, maxDepth: 3, bridgeTopK: 0, determinizations: 1);
                ITacticalAgent t1 = vsLegacy
                    ? new LegacyPilotAdapter(new Pilot(d1.Ai, Seeds.Combine(seed, 77)))
                    : new BootstrapBeamTeacher(rt, d1.Deck, sharedProfiles, beamWidth: 4, maxDepth: 3, bridgeTopK: 0, determinizations: 1);

                var (steps, winner) = PlayAndRecordMatch(
                    rt, vw, encoder, d0, d1, t0, t1, seed, g & 1,
                    recordFromTeacherP0: true, recordFromTeacherP1: !vsLegacy,
                    maskedZeroShotCardIds: zsMask);

                if (steps is { Count: > 0 } && winner is 0 or 1 or -2)
                {
                    if (!shards.Commit(g, seed, steps, winner)) continue;
                    lock (writeLock)
                    {
                        totalSteps += steps.Count;
                        int done = ++completedGames;
                        if (done % 120 == 0)
                            ProgressDocLogger.Log(repoRoot, $"  · Stage 4-BC 教师采样进度：{done}/{games} 局已落盘 ({totalSteps} 步)");
                    }
                }
            }
        });
        GC.Collect(1, GCCollectionMode.Optimized);
        shards.Assemble(games, baseSeed);
        return totalSteps;
    }

    private static int CollectDaggerInteractiveTrajectories(
        string repoRoot,
        CardPoolRuntime[] workerPools,
        OmegaEncoder encoder,
        Dictionary<int, CardSemanticProfile> sharedProfiles,
        IOmegaInferencer studentNet,
        IReadOnlyList<Candidate> decks,
        int games,
        int baseSeed,
        string outPath,
        IReadOnlySet<int> zeroShotExcludedIds = null)
    {
        var views = workerPools.Select(p => p.ToCardPoolView()).ToArray();
        var zsMask = zeroShotExcludedIds != null ? new HashSet<int>(zeroShotExcludedIds) : null;
        int totalSteps = 0, completedGames = 0;
        var writeLock = new object();
        var shards = CaptureShards(outPath, encoder, decks, "dagger", games, baseSeed, zeroShotExcludedIds, [studentNet.WeightFingerprint]);

        Parallel.ForEachAsync(Enumerable.Range(0, workerPools.Length), new ParallelOptions { MaxDegreeOfParallelism = workerPools.Length }, async (w, token) =>
        {
            var rt = workerPools[w];
            var vw = views[w];
            for (int g = w; g < games; g += workerPools.Length)
            {
                int seed = Seeds.Combine(baseSeed, g);
                var d0 = decks[(g * 3 + 1) % decks.Count];
                int restored = shards.Restore(g, seed);
                if (restored > 0)
                {
                    System.Threading.Interlocked.Add(ref totalSteps, restored);
                    System.Threading.Interlocked.Increment(ref completedGames);
                    continue;
                }
                var d1 = decks[(g * 7 + 4) % decks.Count];
                var steps = new List<TrajectoryStepRecord>(44);

                var daggerAgent = new DaggerInteractiveAgent(rt, encoder, studentNet, d0.Deck, sharedProfiles, steps, studentActionProb: 0.65, maskedZeroShotCardIds: zsMask);
                ITacticalAgent foeAgent = (g % 4 < 3)
                    ? new LegacyPilotAdapter(new Pilot(d1.Ai, Seeds.Combine(seed, 91)))
                    : new BootstrapBeamTeacher(rt, d1.Deck, sharedProfiles, beamWidth: 3, maxDepth: 2, bridgeTopK: 0, determinizations: 1);

                var (_, winner) = await PlayAndRecordMatchAsync(
                    rt, vw, encoder, d0, d1, daggerAgent, foeAgent, seed, g & 1,
                    recordFromTeacherP0: false, recordFromTeacherP1: false, externalSink: steps,
                    maskedZeroShotCardIds: zsMask, cancellation: token).ConfigureAwait(false);

                if (steps.Count > 0 && winner is 0 or 1 or -2)
                {
                    if (!shards.Commit(g, seed, steps, winner)) continue;
                    lock (writeLock)
                    {
                        totalSteps += steps.Count;
                        int done = ++completedGames;
                        if (done % 100 == 0)
                            ProgressDocLogger.Log(repoRoot, $"  · Stage 4-DAgger 在线纠偏进度：{done}/{games} 局已落盘 ({totalSteps} 步)");
                    }
                }
            }
        }).GetAwaiter().GetResult();
        GC.Collect(1, GCCollectionMode.Optimized);
        RequireHealthyInference(studentNet);
        shards.Assemble(games, baseSeed);
        return totalSteps;
    }

    /// <summary>把策略 logits 转成归一化概率分布（数值稳定版，供先验标签使用）。</summary>
    private static float[] SoftmaxFromLogits(float[] logits)
    {
        if (logits == null || logits.Length == 0) return Array.Empty<float>();
        float max = logits.Max();
        var probs = new float[logits.Length];
        double sum = 0;
        for (int i = 0; i < logits.Length; i++)
        {
            float e = MathF.Exp(logits[i] - max);
            probs[i] = e;
            sum += e;
        }
        float inv = sum > 0 ? (float)(1.0 / sum) : 0f;
        for (int i = 0; i < probs.Length; i++) probs[i] *= inv;
        return probs;
    }

    // internal 而非 private：让 --self-test 能对它做「标签与实际执行是否一致」的断言。
    // 仅调整可见性，不改变任何运行时行为。
    internal sealed class DaggerInteractiveAgent(
        CardPoolRuntime rt,
        OmegaEncoder encoder,
        IOmegaInferencer studentInferencer,
        ConstructedDeck ownDeck,
        Dictionary<int, CardSemanticProfile> sharedProfiles,
        List<TrajectoryStepRecord> sink,
        double studentActionProb,
        int expertBeamWidth = 4,
        int expertMaxDepth = 3,
        HashSet<int> maskedZeroShotCardIds = null) : IAsyncTacticalAgent
    {
        // 学生网络在 DAgger 里既要作答也要落盘样本：零样本留出卡掩码必须与实战/自对弈训练路径
        // 完全一致，否则同一张留出卡在这里会走「已见卡正下标」编码，而训练期又把它的 id_residual
        // 清零 —— 同一局面在两条路径下得到不同表征，样本直接污染。
        private readonly GumbelSearchPilot _student = new(rt, encoder, studentInferencer, ownDeck,
            simulationBudget: 0, enableExactLethalVerifier: false, maskedZeroShotCardIds: maskedZeroShotCardIds);
        private readonly BootstrapBeamTeacher _expert = new(rt, ownDeck, sharedProfiles, beamWidth: expertBeamWidth, maxDepth: expertMaxDepth, bridgeTopK: 0, determinizations: 1);
        // 同一实例的类型化只读别名：AnswerPendingChoice 需要问它「这一步到底有没有排好的答案」。
        // 用属性而非字段初始化，避免「字段初始值设定项不能引用其他实例字段」的限制。
        private BootstrapBeamTeacher bootstrapExpert => _expert;

        /// <summary>
        /// 上一次 ChooseActionIndex 是否把主导权交给了学生。
        ///
        /// 抉择阶段的执行方必须与根动作保持同一套混合比例：早先根动作按 studentActionProb
        /// 混合，抉择阶段却无条件执行学生答案、把刚算出的专家答案 expAns 直接丢掉 ——
        /// 于是「专家主导的那一步」里，专家精心选定的目标被未训好的学生静默改写，
        /// 而写进轨迹的标签仍是专家的，执行与标签的意图不一致。
        /// 默认 true（学生主导）：即使没有前置根动作（回合初触发等），行为与改造前一致。
        /// </summary>
        private bool _studentInControl = true;

        /// <summary>本步是否由学生主导（供回归断言观测；只读，不参与决策）。</summary>
        internal bool StudentInControl => _studentInControl;

        public int[] Mulligan(BattleState state, int player)
            => MulliganAsync(state, player).GetAwaiter().GetResult();

        public async Task<int[]> MulliganAsync(BattleState state, int player)
        {
            var expRet = _expert.Mulligan(state, player).ToHashSet();
            if (state.Players[player].Hand.Count > 0)
            {
                var obs = encoder.EncodeMulligan(state, player, maskedZeroShotCardIds);
                var pol = BuildMulliganTargetPolicy(state, player, expRet, obs.ActionCount);
                var (bag, slots) = TrajectorySerializer.CaptureGroundTruthForBelief(state, player, encoder, obs);
                sink.Add(new TrajectoryStepRecord(player, 1, 1f, 1f, 1, obs, pol, bag, slots, Source: LabelSource.Dagger));
            }
            return await _student.MulliganAsync(state, player).ConfigureAwait(false);
        }

        public int ChooseActionIndex(MatchRunner runner, IReadOnlyList<PlayerAction> legalActions, int stepSeed, PublicHandTracker handTracker = null)
            => ChooseActionIndexAsync(runner, legalActions, stepSeed, handTracker).GetAwaiter().GetResult();

        public async Task<int> ChooseActionIndexAsync(MatchRunner runner, IReadOnlyList<PlayerAction> legalActions, int stepSeed, PublicHandTracker handTracker = null)
        {
            if (legalActions.Count <= 1)
            {
                // 唯一合法动作是强制的，没有「谁主导」这回事，专家也不会为它排计划。
                // 必须把主导权复位成学生：否则会沿用上一步的旧值，让随后的抉择
                // 去消费一条早已过期的专家计划队列（跨动作串槽）。
                _studentInControl = true;
                return 0;
            }
            int me = runner.ActivePlayer;
            int expIdx = Math.Clamp(_expert.ChooseActionIndex(runner, legalActions, stepSeed, handTracker), 0, legalActions.Count - 1);
            int stuIdx = Math.Clamp(await _student.ChooseActionIndexAsync(runner, legalActions, stepSeed, handTracker).ConfigureAwait(false), 0, legalActions.Count - 1);

            var obs = encoder.EncodeFullMainPhase(runner, legalActions, me, handTracker, maskedZeroShotCardIds);
            // 231.md 维度4 修复：若专家动作越出单页 64 槽，跳过落盘而非 clamp 污染第 63 号动作
            if (expIdx >= 0 && expIdx < obs.ActionCount)
            {
                var targetPol = new float[obs.ActionCount];
                float smooth = 0.04f / Math.Max(1, obs.ActionCount - 1);
                for (int i = 0; i < obs.ActionCount; i++)
                    targetPol[i] = i == expIdx ? 0.96f : smooth;
                var (bag, slots) = TrajectorySerializer.CaptureGroundTruthForBelief(runner.State, me, encoder, obs);
                sink.Add(new TrajectoryStepRecord(me, runner.State.TurnNumber,
                    runner.State.Players[me].Leader.Life / 20f, runner.State.Players[1 - me].Leader.Life / 20f,
                    0, obs, targetPol, bag, slots, Source: LabelSource.Dagger));
            }

            var rng = new Random(stepSeed);
            bool takeStudent = rng.NextDouble() < studentActionProb;
            // 只有**真正改道**（学生选中了与专家不同的动作）时，专家先前为该动作排好的抉择答案才作废。
            // 若 stuIdx == expIdx，实际执行的就是专家那个动作，它的抉择答案依然对得上，清掉反而丢信息。
            if (takeStudent && stuIdx != expIdx) _expert.ClearPlannedChoices();
            // 记下本步由谁主导：AnswerPendingChoice 要用同一个标志决定执行谁的答案。
            _studentInControl = takeStudent;
            return takeStudent ? stuIdx : expIdx;
        }

        public int[] AnswerPendingChoice(MatchRunner runner, PendingChoice prompt, PublicHandTracker handTracker = null)
            => AnswerPendingChoiceAsync(runner, prompt, handTracker).GetAwaiter().GetResult();

        public async Task<int[]> AnswerPendingChoiceAsync(MatchRunner runner, PendingChoice prompt, PublicHandTracker handTracker = null)
        {
            // 先问专家这一步有没有束搜索支撑（而不是按 Kind 或 PreAction 猜）。
            bool expertHasPlan = bootstrapExpert != null && bootstrapExpert.HasPlannedChoiceFor(prompt);
            if (!expertHasPlan)
            {
                // 队列未命中：专家只能给出无克隆启发式兜底。这条样本**不落盘**，
                // 但仍要用专家（而非未训练学生）的答案推进对局，避免自对弈被早期网络带偏。
                //
                // 不能退回学生作答：上一版那样做等于同时犯两个错 ——
                // 既污染了对局走向，又把学生裸先验当监督目标自蒸馏。
                _expert.ClearPlannedChoices();
                return _expert.AnswerPendingChoice(runner, prompt, handTracker);
            }

            var expAns = _expert.AnswerPendingChoice(runner, prompt, handTracker);
            var distinct = prompt.Candidates.Distinct().ToArray();
            // 标签永远来自专家 —— 这是 DAgger 的定义：专家为学生实际踏入的状态标注。
            // 且只在这里（已确认队列命中、确有束搜索支撑）落盘高置信度标签。
            if (distinct.Length > 1)
            {
                var obs = encoder.EncodePendingChoice(runner, prompt, distinct, maskedZeroShotCardIds, handTracker, fullActionSet: true);
                var pol = new float[obs.ActionCount];
                var pickedIndices = expAns
                    .Select(id => Array.IndexOf(distinct, id))
                    .Where(idx => idx >= 0 && idx < obs.ActionCount)
                    .Distinct()
                    .ToArray();
                bool completeTarget = pickedIndices.Length > 0 && pickedIndices.Length == expAns.Length;
                if (completeTarget)
                {
                    int alternatives = obs.ActionCount - pickedIndices.Length;
                    float mainMass = (alternatives > 0 ? 0.96f : 1f) / pickedIndices.Length;
                    float smooth = alternatives > 0 ? 0.04f / alternatives : 0f;
                    var pickedSet = pickedIndices.ToHashSet();
                    for (int i = 0; i < obs.ActionCount; i++)
                        pol[i] = pickedSet.Contains(i) ? mainMass : smooth;
                }
                var (bag, slots) = TrajectorySerializer.CaptureGroundTruthForBelief(runner.State, prompt.PlayerId, encoder, obs);
                sink.Add(new TrajectoryStepRecord(prompt.PlayerId, runner.State.TurnNumber,
                    runner.State.Players[prompt.PlayerId].Leader.Life / 20f, runner.State.Players[1 - prompt.PlayerId].Leader.Life / 20f,
                    2, obs, pol, bag, slots, Source: LabelSource.Dagger, PolicyTargetValid: completeTarget));
            }

            // 执行方必须与根动作的混合比例一致。
            //
            // 改造前这里无条件 return _student.AnswerPendingChoice(...)，等于：
            //   · 专家主导的回合里，专家选好的目标被学生静默改写 ——
            //     而那条 0.96 的专家标签已经落盘，训练集里「状态→动作」与实际发生的事不符；
            //   · expAns 每次都白算一遍（AnswerPendingChoice 会走 RankChoiceOptions 的完整打分）。
            // 现在按 _studentInControl 分派：学生主导时用学生答案（探索），
            // 专家主导时用专家答案（与写进轨迹的标签严格一致）。
            //
            // 注意：专家主导时必须消费掉自己的计划队列（上面 expAns 已经 Dequeue 过），
            // 所以这里直接返回 expAns 不会再触发一次队列读取。
            return _studentInControl
                ? await _student.AnswerPendingChoiceAsync(runner, prompt, handTracker).ConfigureAwait(false)
                : expAns;
        }
    }

    /// <summary>
    /// 使用卡池通用语义角色自动合成中后期关键战术演练状态（换牌留核、抉择分支、0费保留、AOE克制、防叫杀架墙），
    /// 由深度搜索教师给出示范标签，弥补随机开局中稀有高阶机制样本密度不足的问题。
    /// </summary>
    private static int CollectGenericTacticalDrills(
        CardPoolRuntime[] pools, CardPool view, OmegaEncoder encoder,
        Dictionary<int, CardSemanticProfile> sharedProfiles, IReadOnlyList<Candidate> trainDecks,
        string outPath, int count, IReadOnlySet<int> zeroShotExcludedIds = null, int[][] excludedCores = null)
    {
        var shards = CaptureShards(outPath, encoder, trainDecks, "tactical-drills", count, 66000, zeroShotExcludedIds,
            excludedCores: excludedCores);
        int total = 0;
        Parallel.For(0, pools.Length, worker =>
        {
            int rows = CollectGenericTacticalDrillsWorker(pools[worker], pools[worker].ToCardPoolView(), encoder,
                sharedProfiles, trainDecks, count, zeroShotExcludedIds, worker, pools.Length, shards, excludedCores);
            System.Threading.Interlocked.Add(ref total, rows);
        });
        shards.Assemble(count, 66000);
        return total;
    }

    private static int CollectGenericTacticalDrillsWorker(
        CardPoolRuntime pool,
        CardPool view,
        OmegaEncoder encoder,
        Dictionary<int, CardSemanticProfile> sharedProfiles,
        IReadOnlyList<Candidate> trainDecks,
        int count,
        IReadOnlySet<int> zeroShotExcludedIds, int firstIndex, int stride, OmegaTrajectoryShards shards, int[][] excludedCores)
    {
        var zsMask = zeroShotExcludedIds != null ? new HashSet<int>(zeroShotExcludedIds) : null;
        var allConstructible = pool.AllCards.Values
            .Where(c => !c.IsToken && view.ContainsCard(c.CardId) && (zeroShotExcludedIds == null || !zeroShotExcludedIds.Contains(c.CardId)))
            .ToArray();
        static bool LegalClan(CardDef card, string clan) => !card.Clan.IsValid || card.Clan.Name is "中立" || card.Clan.Name == clan;
        var spellboostPayoffs = allConstructible.Where(c => LegalClan(c, "巫师") && sharedProfiles[c.CardId].Roles.HasFlag(TacticalRole.SpellboostPayoff)).ToArray();
        var bosses = allConstructible.Where(c => LegalClan(c, "巫师") && sharedProfiles[c.CardId].Roles.HasFlag(TacticalRole.TerminalBoss)).ToArray();
        var cheapSpells = allConstructible.Where(c => LegalClan(c, "巫师") && c.Kind == CardKind.Spell && c.BaseCost <= 2).ToArray();
        var cheapFollowers = allConstructible.Where(c => (!c.Clan.IsValid || c.Clan.Name == "中立") && c.Kind == CardKind.Follower && c.BaseCost == 2).ToArray();
        var wards = allConstructible.Where(c => LegalClan(c, "主教") && c.Kind == CardKind.Follower && sharedProfiles[c.CardId].Roles.HasFlag(TacticalRole.HasWard) && c.BaseCost <= 6).ToArray();
        var aoes = allConstructible.Where(c => LegalClan(c, "巫师") && sharedProfiles[c.CardId].Roles.HasFlag(TacticalRole.BoardAoeClear) && c.BaseCost >= 5).ToArray();
        var comboStorms = allConstructible.Where(c => LegalClan(c, "精灵") && sharedProfiles[c.CardId].Roles.HasFlag(TacticalRole.ComboScaling) && sharedProfiles[c.CardId].Roles.HasFlag(TacticalRole.HasStorm)).ToArray();
        var zeroCostCards = allConstructible.Where(c => LegalClan(c, "精灵") && c.BaseCost == 0).ToArray();
        var modeCards = allConstructible.Where(c => LegalClan(c, "巫师") && c.Abilities.Any(ab => ab.Body.OfType<BranchModeNode>().Any())).ToArray();

        int recorded = 0;

        for (int i = firstIndex; i < count; i += stride)
        {
            int recovered = shards.Restore(i, Seeds.Combine(66000, i));
            if (recovered > 0) { recorded += recovered; continue; }
            var rng = new Random(Seeds.Combine(55001, i));
            using var capture = shards.Capture(i, Seeds.Combine(66000, i));
            var bw = capture.Writer;
            int kind = i % 5;
            using var templateTiming = OmegaTiming.Begin("drill-template-" + kind);
            if (kind == 1 && (zeroCostCards.Length == 0 || comboStorms.Length == 0) ||
                kind == 2 && wards.Length == 0 || kind == 3 && aoes.Length == 0) kind = 4;
            string clan = kind == 1 ? "精灵" : kind == 2 ? "主教" : "巫师";
            var ownCandidates = trainDecks.Where(d => d.Deck.LeaderClan == clan).ToArray();
            if (ownCandidates.Length == 0) throw new InvalidDataException("Tactical template lacks a legal clan roster.");
            var baseCand = ownCandidates[i % ownCandidates.Length];
            var foeCand = trainDecks[(i * 3 + 2) % trainDecks.Count];
            var state = pool.CreateBattleState(Seeds.Combine(66000, i), view, loadInstalledContent: false, captureBattleLogs: false);
            var runner = new MatchRunner(state);
            runner.StartWithProfiles(0, baseCand.Deck, baseCand.Profile, foeCand.Deck, foeCand.Profile);
            // 演练样本必须与实战/DAgger 样本共享同一套公开观测口径：对手手牌槽位（持有回合数、
            // 起手留牌、增幅/融合次数）来自 PublicHandTracker。此前 drills 全程传 null，
            // feats[24..27] 恒为 0，等于让模型在演练集上学到一个「对手永远没有暗牌历史」的伪分布。
            var drillTracker = new PublicHandTracker(0);
            drillTracker.RecordPreMulliganHand(state);

            var foeFollowerIds = foeCand.Deck.Cards
                .Select(x => x.cardId)
                .Where(cid => pool.AllCards.TryGetValue(cid, out var d) && d.Kind == CardKind.Follower)
                .ToArray();
            int PickFoeFollowerId() => foeFollowerIds.Length > 0
                ? foeFollowerIds[rng.Next(foeFollowerIds.Length)]
                : cheapFollowers[rng.Next(cheapFollowers.Length)].CardId;

            ConstructedDeck scenarioOwnDeck = null, scenarioFoeDeck = foeCand.Deck;
            bool PopulateLegalDeck(int pid, ConstructedDeck baseDeck, params int[] priorityIds)
            {
                state.Players[pid].Deck.Clear();
                // 同名 3 张上限是**整副牌组**的约束：演练会在调用本方法之前先往手牌塞入核心卡，
                // 若计数从 0 开始，同一张卡就会以「手牌 n 张 + 牌库 3 张」的形式突破上限，
                // 生成的样本在真实赛制里根本不可能出现（非法状态），价值头会被这类样本带偏。
                int maxCopies = Math.Clamp(state.Rules?.MaxCopiesPerCard ?? 3, 1, 3);
                var counts = new Dictionary<int, int>();
                foreach (var h in state.Players[pid].Hand)
                    if (h?.Def != null && !h.Def.IsToken)
                        counts[h.Def.CardId] = counts.GetValueOrDefault(h.Def.CardId) + 1;

                foreach (int cid in priorityIds)
                {
                    if (cid <= 0) continue;
                    counts[cid] = maxCopies;
                }
                var generator = new SynergyDeckGenerator(pool, view, new AiSettings
                {
                    Id = "drill-" + i + "-" + pid, LeaderClan = baseDeck.LeaderClan, IncludeNeutral = true,
                    RequiredCopies = counts
                }, sharedProfiles, zeroShotExcludedIds);
                var scenarioRng = new Random(Seeds.Combine(55011, i * 2 + pid));
                Candidate complete = null;
                for (int attempt = 0; attempt < 256; attempt++)
                {
                    var proposed = generator.SampleTabulaRasa(scenarioRng, .5, .5);
                    if (proposed != null && !ContainsExcludedCore(proposed, excludedCores)) { complete = proposed; break; }
                }
                if (complete == null)
                {
                    OmegaTiming.Count("drill-template-excluded-core", 1);
                    return false;
                }
                if (pid == 0) scenarioOwnDeck = complete.Deck;
                else scenarioFoeDeck = complete.Deck;
                var inHand = state.Players[pid].Hand.GroupBy(e => e.Def.CardId).ToDictionary(g => g.Key, g => g.Count());
                state.Players[pid].Cemetery.Clear();
                foreach (var (cid, cnt) in complete.Deck.Cards)
                    for (int k = inHand.GetValueOrDefault(cid); k < cnt; k++)
                        state.CreateEntity(cid, state.Players[pid].Deck.Count < 30 ? ZoneRef.Deck : ZoneRef.Cemetery, pid);
                if (!DeckRuleResolver.ResolveAndValidate(complete.Deck, view).IsValid)
                    throw new InvalidDataException("Tactical template generated an illegal original roster.");
                return true;
            }

            RuntimeEntity SpawnFoe(int cardId, int attack, int health)
            {
                var entity = state.Players[1].Hand.Concat(state.Players[1].Deck).Concat(state.Players[1].Cemetery)
                    .FirstOrDefault(e => e.Def.CardId == cardId);
                if (entity == null) throw new InvalidDataException("Tactical board exceeds the legal original copy count.");
                state.MoveEntity(entity, ZoneRef.Board, 1);
                entity.Attack = attack; entity.Life = entity.MaxLife = health; entity.EnteredTurn = 0;
                return entity;
                }

            if (kind == 0 && spellboostPayoffs.Length > 0 && bosses.Length > 0 && cheapSpells.Length > 0)
            {
                var runeCand = trainDecks.FirstOrDefault(d => d.Deck.LeaderClan == "巫师") ?? baseCand;
                runner = new MatchRunner(state = pool.CreateBattleState(Seeds.Combine(66000, i), view, loadInstalledContent: false, captureBattleLogs: false));
                runner.StartWithProfiles(0, runeCand.Deck, runeCand.Profile, foeCand.Deck, foeCand.Profile);
                state.Players[0].Hand.Clear();
                var sb = spellboostPayoffs[rng.Next(spellboostPayoffs.Length)];
                var boss = bosses[rng.Next(bosses.Length)];
                var sp = cheapSpells[rng.Next(cheapSpells.Length)];
                var two = cheapFollowers[rng.Next(cheapFollowers.Length)];
                state.CreateEntity(sb.CardId, ZoneRef.Hand, 0);
                state.CreateEntity(boss.CardId, ZoneRef.Hand, 0);
                state.CreateEntity(sp.CardId, ZoneRef.Hand, 0);
                state.CreateEntity(rng.NextDouble() < 0.5 ? two.CardId : boss.CardId, ZoneRef.Hand, 0);
                if (!PopulateLegalDeck(0, runeCand.Deck, sb.CardId, boss.CardId, sp.CardId)) continue;

                var deckHint = scenarioOwnDeck;
                SettleForFixture(runner);
                var teacher = new BootstrapBeamTeacher(pool, deckHint, sharedProfiles, beamWidth: 10, maxDepth: 6);
                var ret = teacher.Mulligan(state, 0).ToHashSet();
                drillTracker.Sync(state, midAbilityPending: false);
                var obs = encoder.EncodeMulligan(state, 0, zsMask);
                var tPol = BuildMulliganTargetPolicy(state, 0, ret, obs.ActionCount);
                var (bag, slots) = TrajectorySerializer.CaptureGroundTruthForBelief(state, 0, encoder, obs);
                runner.Mulligan(0, state.Players[0].Hand.Where(e => ret.Contains(e.EntityId)).ToArray());
                runner.ConfirmMulligan();
                var (trueWin, finalTurn, nextOwn, nextFoe) = RolloutTrueOutcome(pool, runner, deckHint, scenarioFoeDeck, sharedProfiles, Seeds.Combine(91000, i));
                var rec = new TrajectoryStepRecord(0, 1, 1f, 1f, 1, obs, tPol, bag, slots, Source: LabelSource.TacticalDrill);
                var tailDummy = new TrajectoryStepRecord(0, Math.Max(2, finalTurn), nextOwn, nextFoe, 0, obs, tPol, bag, slots, Source: LabelSource.TacticalDrill);
                TrajectorySerializer.AppendMatchSteps(bw, [rec], winner: trueWin, encoder.NumCards, overrideMaxTurn: Math.Max(2, finalTurn), nextTurnLives: (nextOwn, nextFoe), allowTruncated: true);
                _ = tailDummy;
                recorded++;
                continue;
            }

            runner.ConfirmMulligan();
            drillTracker.RecordPostMulliganHand(state);
            state.Players[0].Hand.Clear();
            state.Players[0].Board.Clear();
            state.Players[1].Board.Clear();
            state.ActivePlayer = 0;
            runner.Vm.CurrentTurnOwner = 0;

            if (kind == 1 && zeroCostCards.Length > 0 && comboStorms.Length > 0 && cheapFollowers.Length > 0)
            {
                int pp = rng.Next(3, 6);
                state.TurnNumber = pp;
                state.WriteCounter(0, state.Schema.Counter("pp"), pp);
                state.WriteCounter(0, state.Schema.Counter("max_pp"), pp);
                state.Players[0].Leader.Life = 20;
                state.Players[1].Leader.Life = rng.Next(15, 21);
                var zc = zeroCostCards[rng.Next(zeroCostCards.Length)];
                var cs = comboStorms[rng.Next(comboStorms.Length)];
                var cf = cheapFollowers[rng.Next(cheapFollowers.Length)];
                state.CreateEntity(zc.CardId, ZoneRef.Hand, 0);
                state.CreateEntity(cs.CardId, ZoneRef.Hand, 0);
                state.CreateEntity(cf.CardId, ZoneRef.Hand, 0);
                if (!PopulateLegalDeck(0, baseCand.Deck, cs.CardId, zc.CardId, cf.CardId)) continue;

                var dHint = scenarioOwnDeck;
                RecordSingleTeacherMainStep(bw, pool, runner, dHint, scenarioFoeDeck, encoder, sharedProfiles, i, ref recorded, drillTracker, zsMask);
            }
            else if (kind == 2 && wards.Length > 0 && cheapFollowers.Length > 0)
            {
                state.TurnNumber = 6;
                state.WriteCounter(0, state.Schema.Counter("pp"), 6);
                state.WriteCounter(0, state.Schema.Counter("max_pp"), 6);
                state.Players[0].Leader.Life = rng.Next(5, 8);
                state.Players[1].Leader.Life = rng.Next(12, 19);
                var wd = wards[rng.Next(wards.Length)];
                var cf = cheapFollowers[rng.Next(cheapFollowers.Length)];
                state.CreateEntity(wd.CardId, ZoneRef.Hand, 0);
                state.CreateEntity(cf.CardId, ZoneRef.Hand, 0);
                if (!PopulateLegalDeck(0, baseCand.Deck, wd.CardId, cf.CardId)) continue;
                int foeFid = PickFoeFollowerId();
                if (!PopulateLegalDeck(1, foeCand.Deck, foeFid)) continue;
                for (int f = 0; f < 2; f++)
                {
                    var fe = SpawnFoe(foeFid, 5, 3);
                    fe.EnteredTurn = 0;
                }
                var dHint = scenarioOwnDeck;
                RecordSingleTeacherMainStep(bw, pool, runner, dHint, scenarioFoeDeck, encoder, sharedProfiles, i, ref recorded, drillTracker, zsMask);
            }
            else if (kind == 3 && aoes.Length > 0 && cheapFollowers.Length > 0)
            {
                state.TurnNumber = 6;
                state.WriteCounter(0, state.Schema.Counter("pp"), 6);
                state.WriteCounter(0, state.Schema.Counter("max_pp"), 6);
                state.Players[0].Leader.Life = 20;
                state.Players[1].Leader.Life = 20;
                var aoe = aoes[rng.Next(aoes.Length)];
                var cf = cheapFollowers[rng.Next(cheapFollowers.Length)];
                var aEnt = state.CreateEntity(aoe.CardId, ZoneRef.Hand, 0);
                aEnt.Counters[state.Schema.Counter("spellboost")] = 5;
                aEnt.Counters[state.Schema.Counter("X")] = 5;
                state.CreateEntity(cf.CardId, ZoneRef.Hand, 0);
                if (!PopulateLegalDeck(0, baseCand.Deck, aoe.CardId, cf.CardId)) continue;
                int foeFid = PickFoeFollowerId();
                if (!PopulateLegalDeck(1, foeCand.Deck, foeFid)) continue;
                var lone = SpawnFoe(foeFid, 1, 1);
                lone.EnteredTurn = 0;
                var dHint = scenarioOwnDeck;
                RecordSingleTeacherMainStep(bw, pool, runner, dHint, scenarioFoeDeck, encoder, sharedProfiles, i, ref recorded, drillTracker, zsMask);
            }
            else if (modeCards.Length > 0 && cheapFollowers.Length > 0)
            {
                var mc = modeCards[rng.Next(modeCards.Length)];
                int pp = Math.Max(4, mc.BaseCost);
                state.TurnNumber = pp;
                state.WriteCounter(0, state.Schema.Counter("pp"), pp);
                state.WriteCounter(0, state.Schema.Counter("max_pp"), pp);
                state.Players[0].Leader.Life = 5;
                state.Players[1].Leader.Life = 18;
                var sig = state.CreateEntity(BattleState.MagicSedimentCardId, ZoneRef.Board, 0);
                sig.Counters[state.Schema.Counter("earth_sigil")] = 3;
                state.WriteCounter(0, state.Schema.Counter("earth_sigil"), 3);
                runner.Vm.StepUntilBlocked();
                state.CreateEntity(mc.CardId, ZoneRef.Hand, 0);
                if (!PopulateLegalDeck(0, baseCand.Deck, mc.CardId)) continue;
                int foeFid = PickFoeFollowerId();
                if (!PopulateLegalDeck(1, foeCand.Deck, foeFid)) continue;
                for (int f = 0; f < 3; f++)
                {
                    var fe = SpawnFoe(foeFid, 3, 3);
                    fe.EnteredTurn = 0;
                }
                var dHint = scenarioOwnDeck;
                SettleForFixture(runner);
                var teacher = new BootstrapBeamTeacher(pool, dHint, sharedProfiles, beamWidth: 14, maxDepth: 8);
                // 只认真正打出这张模式卡并挂起抉择的那一步：
                // 教师可能因节奏/AOE 保留信号而选了别的动作（如先打廉价随从），
                // 或该模式卡的条件分支未满足导致根本不产生 PendingChoice。
                // 旧实现把这两种情况一起静默丢弃 —— 演练名额被白白消耗，recorded 偏少，
                // 而分支卡样本正是最稀缺的那类。这里改为显式挑出这张卡的出牌动作。
                var acts = Arena.SmartLegalActions(runner);
                int idx = Array.FindIndex(acts.ToArray(), a =>
                    a.Kind == PlayerActionKind.PlayCard
                    && a.Subject != null
                    && a.Subject.Def != null
                    && a.Subject.Def.CardId == mc.CardId);
                if (idx < 0)
                    idx = teacher.ChooseActionIndex(runner, acts, Seeds.Combine(77000, i));
                if (idx >= 0 && idx < acts.Count && runner.Execute(acts[idx]) && runner.PendingChoice is { } prompt)
                {
                    var distinct = prompt.Candidates.Distinct().ToArray();
                    if (distinct.Length > 1)
                    {
                        drillTracker.Sync(runner.State, midAbilityPending: runner.PreAction == null);
                        var obs = encoder.EncodePendingChoice(runner, prompt, distinct, zsMask, drillTracker, fullActionSet: true);
                        // 模式抉择必须走真实的克隆评估。教师在这里的队列是空的
                        // （上面是我们自己挑出的出牌动作，没有经过 ChooseActionIndex 的束搜索），
                        // 若退回 AnswerPendingChoice 的旧行为就会恒选第 0 项 ——
                        // 在「5 血面对 3 个 3/3 场攻」的危局里，那正好等于选一个等死的模式。
                        var ans = teacher.SearchImmediateChoice(runner, prompt, Seeds.Combine(77000, i));
                        if (ans.Length == 0 || !ans.All(id => prompt.Candidates.Contains(id)))
                            ans = prompt.Candidates.Take(prompt.MinSelect).ToArray();
                        var tPol = new float[obs.ActionCount];
                        // 与 PlayAndRecordMatch 对齐：把 0.94 均分给所有被选中的候选，
                        // 而不是只取 ans[0] 标单点 —— 多选模式卡（MinSelect>1）否则会把
                        // 其余正确选项标成 0.06 的负样本。
                        var pickedIdx = ans
                            .Select(id => Array.IndexOf(distinct, id))
                            .Where(k => k >= 0 && k < obs.ActionCount)
                            .Distinct()
                            .ToArray();
                        if (pickedIdx.Length == 0) pickedIdx = [0];
                        float mainMass = 0.94f / pickedIdx.Length;
                        float tailMass = obs.ActionCount > pickedIdx.Length
                            ? 0.06f / (obs.ActionCount - pickedIdx.Length) : 0f;
                        var pickedSet = pickedIdx.ToHashSet();
                        for (int k = 0; k < obs.ActionCount; k++)
                            tPol[k] = pickedSet.Contains(k) ? mainMass : tailMass;
                        var (bag, slots) = TrajectorySerializer.CaptureGroundTruthForBelief(state, 0, encoder, obs);
                        runner.SubmitChoice(prompt.ChoiceId, ans);
                        var (trueWin, finalTurn, nextOwn, nextFoe) = RolloutTrueOutcome(pool, runner, dHint, scenarioFoeDeck, sharedProfiles, Seeds.Combine(92000, i));
                                var rec = new TrajectoryStepRecord(0, pp, 0.25f, 0.9f, 2, obs, tPol, bag, slots, Source: LabelSource.TacticalDrill);
                        TrajectorySerializer.AppendMatchSteps(bw, [rec], winner: trueWin, encoder.NumCards, overrideMaxTurn: Math.Max(pp + 1, finalTurn), nextTurnLives: (nextOwn, nextFoe), allowTruncated: true);
                        recorded++;
                    }
                }
            }
        }
        return recorded;

        static void SettleForFixture(MatchRunner runner)
        {
            runner.Vm.StepUntilBlocked();
            int guard = 0;
            while (runner.PendingChoice is { } pending && guard++ < 100)
            {
                if (!runner.SubmitChoice(pending.ChoiceId, pending.Candidates.Take(pending.MinSelect).ToArray()))
                    throw new InvalidDataException("Tactical fixture setup could not resolve a legal pending choice.");
                runner.Vm.StepUntilBlocked();
            }
            if (runner.PendingChoice != null || runner.Vm.Status == VmStatus.Faulted)
                throw new InvalidDataException("Tactical fixture setup did not reach a stable engine boundary.");
        }

        static (int Winner, int FinalTurn, float NextOwnLife, float NextFoeLife) RolloutTrueOutcome(
            CardPoolRuntime pool, MatchRunner realRunner, ConstructedDeck d0, ConstructedDeck d1,
            Dictionary<int, CardSemanticProfile> sharedProfiles, int seed)
        {
            SettleForFixture(realRunner);
            var simState = realRunner.State.CloneFastExact(seed);
            var simRunner = MatchRunner.AttachPlaying(simState, realRunner);
            var p0 = new BootstrapBeamTeacher(pool, d0, sharedProfiles, beamWidth: 4, maxDepth: 3, bridgeTopK: 0, determinizations: 1);
            var p1 = new BootstrapBeamTeacher(pool, d1, sharedProfiles, beamWidth: 4, maxDepth: 3, bridgeTopK: 0, determinizations: 1);
            int startTurn = simState.TurnNumber;
            float? nextOwn = null, nextFoe = null;
            int guard = 0;
            while (simRunner.Phase != MatchPhase.Finished && guard++ < 120)
            {
                if (simRunner.PendingChoice is { } pr)
                {
                    var ans = (pr.PlayerId == 0 ? p0 : p1).AnswerPendingChoice(simRunner, pr);
                    if (!simRunner.SubmitChoice(pr.ChoiceId, ans)) break;
                    continue;
                }
                if (nextOwn == null && simRunner.ActivePlayer == 0 && simState.TurnNumber > startTurn)
                {
                    nextOwn = simState.Players[0].Leader.Life / 20f;
                    nextFoe = simState.Players[1].Leader.Life / 20f;
                }
                var acts = Arena.SmartLegalActions(simRunner);
                if (acts.Count == 0) break;
                int ap = simRunner.ActivePlayer;
                int idx = (ap == 0 ? p0 : p1).ChooseActionIndex(simRunner, acts, Seeds.Combine(seed, guard));
                if (!simRunner.Execute(acts[Math.Clamp(idx, 0, acts.Count - 1)])) break;
            }
            int w = simRunner.Winner();
            if (w is not (0 or 1 or -2))
            {
                // No terminal outcome exists. Keep truncation out of supervised WDL data.
                OmegaTiming.Count("drill-truncated-outcomes", 1);
                w = -1;
            }
            return (w, Math.Max(startTurn + 1, simState.TurnNumber),
                nextOwn ?? (simState.Players[0].Leader.Life / 20f),
                nextFoe ?? (simState.Players[1].Leader.Life / 20f));
        }

        static void RecordSingleTeacherMainStep(
            BinaryWriter bw, CardPoolRuntime pool, MatchRunner runner, ConstructedDeck dHint, ConstructedDeck foeDeck,
            OmegaEncoder encoder, Dictionary<int, CardSemanticProfile> sharedProfiles, int seedIdx, ref int recorded,
            PublicHandTracker tracker, HashSet<int> zeroShotMask)
        {
            SettleForFixture(runner);
            var acts = Arena.SmartLegalActions(runner);
            if (acts.Count <= 1) return;
            var teacher = new BootstrapBeamTeacher(pool, dHint, sharedProfiles, beamWidth: 14, maxDepth: 8);
            int chosen = Math.Clamp(teacher.ChooseActionIndex(runner, acts, Seeds.Combine(88000, seedIdx)), 0, acts.Count - 1);
            // 先同步公开事件与槽位，再编码：编码器会消费 tracker 的 SnapshotHandViews。
            tracker?.Sync(runner.State, midAbilityPending: false);
            var obs = encoder.EncodeMainPhase(runner, acts, 0, tracker, zeroShotMask);
            var tPol = new float[obs.ActionCount];
            for (int k = 0; k < obs.ActionCount; k++)
                tPol[k] = k == chosen ? 0.94f : 0.06f / Math.Max(1, obs.ActionCount - 1);
            var (bag, slots) = TrajectorySerializer.CaptureGroundTruthForBelief(runner.State, 0, encoder, obs);
            float curOwn = runner.State.Players[0].Leader.Life / 20f;
            float curFoe = runner.State.Players[1].Leader.Life / 20f;
            int curTurn = runner.State.TurnNumber;
            runner.Execute(acts[chosen]);
            var (trueWin, finalTurn, nextOwn, nextFoe) = RolloutTrueOutcome(pool, runner, dHint, foeDeck, sharedProfiles, Seeds.Combine(95000, seedIdx));
            var rec = new TrajectoryStepRecord(0, curTurn, curOwn, curFoe, 0, obs, tPol, bag, slots, Source: LabelSource.TacticalDrill);
            TrajectorySerializer.AppendMatchSteps(bw, [rec], winner: trueWin, encoder.NumCards, overrideMaxTurn: Math.Max(curTurn + 1, finalTurn), nextTurnLives: (nextOwn, nextFoe), allowTruncated: true);
            recorded++;
        }
    }

    internal static int CollectGumbelSelfPlayStreaming(
        string repoRoot,
        CardPoolRuntime[] workerPools,
        OmegaEncoder encoder,
        Dictionary<int, CardSemanticProfile> sharedProfiles,
        IOmegaInferencer currentModel,
        IOmegaInferencer historicalAnchorModel,
        IReadOnlyList<Candidate> decks,
        int games,
        int baseSeed,
        string outPath,
        IReadOnlySet<int> zeroShotExcludedIds = null, int[][] excludedCores = null, int episodeOffset = 0)
    {
        var views = workerPools.Select(p => p.ToCardPoolView()).ToArray();
        var mutGenerators = workerPools.Select((rt, idx) =>
            SevenClans.ToDictionary(
                c => c,
                c => new SynergyDeckGenerator(rt, views[idx], new AiSettings { Id = c, LeaderClan = c, IncludeNeutral = true }, sharedProfiles, zeroShotExcludedIds),
                StringComparer.OrdinalIgnoreCase)).ToArray();
        int totalSteps = 0, completedGames = 0, failedGames = 0;
        int maxAllowedFailures = Math.Max(2, games / 50);
        var writeLock = new object();
        var shards = CaptureShards(outPath, encoder, decks, "gumbel-selfplay", games, baseSeed, zeroShotExcludedIds,
            [currentModel.WeightFingerprint, historicalAnchorModel.WeightFingerprint], excludedCores: excludedCores,
            semantics: new { episodeOffset });

        Parallel.ForEachAsync(Enumerable.Range(0, workerPools.Length), new ParallelOptions { MaxDegreeOfParallelism = workerPools.Length }, async (w, workerCancellation) =>
        {
            var rt = workerPools[w];
            var vw = views[w];
            var gensByClan = mutGenerators[w];
            for (int g = w; g < games; g += workerPools.Length)
            {
                int episode = checked(episodeOffset + g);
                int seed = Seeds.Combine(baseSeed, episode);
                var mutRng = new Random(Seeds.Combine(seed, 313));
                int restored = shards.Restore(episode, seed);
                if (restored > 0)
                {
                    System.Threading.Interlocked.Add(ref totalSteps, restored);
                    System.Threading.Interlocked.Increment(ref completedGames);
                    continue;
                }
                var d0 = decks[episode % decks.Count];
                int offset = 1 + episode / decks.Count % Math.Max(1, decks.Count - 1);
                var d1 = decks[(episode + offset) % decks.Count];
                // 40% 概率对基础训练牌组施加在线协同微变异（替换 3~9 张卡），彻底防止信念网与价值头死记固定牌表签名！
                if (episode % 5 < 2 && gensByClan.TryGetValue(d0.Deck.LeaderClan, out var g0))
                    d0 = AcceptMutation(d0, g0);
                if (episode % 5 is 1 or 3 && gensByClan.TryGetValue(d1.Deck.LeaderClan, out var g1))
                    d1 = AcceptMutation(d1, g1);

                Candidate AcceptMutation(Candidate original, SynergyDeckGenerator generator)
                {
                    var proposed = generator.SampleTabulaRasa(mutRng, 0.5, 0.5, parent: original);
                    return proposed != null && !ContainsExcludedCore(proposed, excludedCores) ? proposed : original;
                }
                var steps = new List<TrajectoryStepRecord>(48);

                // League Self-Play: 55% 最新模型自对弈 + 25% 对阵历史检查点 + 20% 对阵符号教师。
                // 必须把零样本留出卡掩码一起传下去：构筑牌表虽已剔除这 10 张卡，但对局中通过卡池随机生成 / 发现
                // （EnumerateDiscoverPool）仍可能刷出它们；不掩码就会按「已见卡正下标」编码，并污染 loss_bel_slot。
                var zsMask = zeroShotExcludedIds != null ? new HashSet<int>(zeroShotExcludedIds) : null;
                int stage5Sims = Setting("OMEGA_STAGE5_SIMS", 10, 4, 64);
                int anchorSims = Math.Max(4, stage5Sims * 3 / 5);
                ITacticalAgent a0 = new GumbelSearchPilot(rt, encoder, currentModel, d0.Deck,
                    simulationBudget: stage5Sims, maxSampledActions: 6, addGumbelNoise: true,
                    enableExactLethalVerifier: true, maskedZeroShotCardIds: zsMask, trajectorySink: steps);

                int mode = episode % 20;
                ITacticalAgent a1 = mode < 11
                    ? new GumbelSearchPilot(rt, encoder, currentModel, d1.Deck,
                        simulationBudget: stage5Sims, maxSampledActions: 6, addGumbelNoise: true,
                        enableExactLethalVerifier: true, maskedZeroShotCardIds: zsMask, trajectorySink: steps)
                    : mode < 16
                        ? new GumbelSearchPilot(rt, encoder, historicalAnchorModel, d1.Deck,
                            simulationBudget: anchorSims, maxSampledActions: 6, addGumbelNoise: false,
                            enableExactLethalVerifier: true, maskedZeroShotCardIds: zsMask)
                        : new BootstrapBeamTeacher(rt, d1.Deck, sharedProfiles, beamWidth: 5, maxDepth: 4, bridgeTopK: 1, determinizations: 1);

                var (_, winner) = Environment.GetEnvironmentVariable("OMEGA_SYNCHRONOUS_MATCHES") == "1"
                    ? PlayAndRecordMatch(rt, vw, encoder, d0, d1, a0, a1, seed, episode & 1,
                        recordFromTeacherP0: false, recordFromTeacherP1: false, externalSink: steps, maskedZeroShotCardIds: zsMask)
                    : await PlayAndRecordMatchAsync(rt, vw, encoder, d0, d1, a0, a1, seed, episode & 1,
                        recordFromTeacherP0: false, recordFromTeacherP1: false, externalSink: steps, maskedZeroShotCardIds: zsMask);

                if (winner is not (0 or 1 or -2))
                {
                    int fails = System.Threading.Interlocked.Increment(ref failedGames);
                    Console.Error.WriteLine($"[Omega] Self-play episode {episode} has no engine terminal outcome (winner={winner}, failures={fails}/{maxAllowedFailures}); skipping.");
                    if (fails > maxAllowedFailures)
                        throw new InvalidDataException($"Self-play batch failure rate exceeded threshold ({fails}/{games} episodes without terminal outcome).");
                    continue;
                }
                OmegaTiming.Count("selfplay-valid-games", 1);

                if (steps.Count > 0 && winner is 0 or 1 or -2)
                {
                    if (!shards.Commit(episode, seed, steps, winner)) continue;
                    lock (writeLock)
                    {
                        totalSteps += steps.Count;
                        int done = ++completedGames;
                        if (done % 40 == 0)
                            ProgressDocLogger.Log(repoRoot, $"  · Stage 5 Gumbel 联赛自对弈进度：{done}/{games} 局已落盘 ({totalSteps} 步)");
                    }
                }
            }
        }).GetAwaiter().GetResult();
        GC.Collect(1, GCCollectionMode.Optimized);
        RequireHealthyInference(currentModel);
        RequireHealthyInference(historicalAnchorModel);
        shards.Assemble(games, baseSeed, episodeOffset);
        return totalSteps;
    }

    /// <summary>
    /// 独立 Gumbel 搜索蒸馏自对弈采集入口（复用 Stage 5 零样本隔离、40% 牌组协同变异、CUDA Graphs 守护进程与 OTRAJ003 格式）。
    /// 通过环境变量 OMEGA_STAGE5_SIMS（如 16）控制每步模拟预算。
    /// </summary>
    public static int CollectGumbelDistillStandalone(
        string repoRoot,
        string ckptPath,
        string rnetPath,
        string rostersPath,
        string astBankPath,
        string outTrajPath,
        int games,
        int baseSeed,
        int workers = 16,
        string anchorCkptPath = null,
        string anchorRnetPath = null)
    {
        var settings = CreateStandardSubsetSettings(repoRoot);
        var basePool = settings.LoadPool(repoRoot);
        var baseView = basePool.ToCardPoolView();
        var encoder = new OmegaEncoder(basePool);
        var sharedProfiles = encoder.SemanticProfiles.ToDictionary(k => k.Key, v => v.Value);

        int workerCount = Math.Clamp(workers, 1, 32);
        var workerPools = Enumerable.Range(0, workerCount).Select(_ => settings.LoadPool(repoRoot)).ToArray();

        using var doc = JsonDocument.Parse(File.ReadAllText(rostersPath, System.Text.Encoding.UTF8));
        var root = doc.RootElement;
        var heldOutIds = new HashSet<int>();
        if (root.TryGetProperty("heldOutCardIds", out var hoEl))
            foreach (var x in hoEl.EnumerateArray()) heldOutIds.Add(x.GetInt32());
        var heldOutCores = new List<int[]>();
        if (root.TryGetProperty("heldOutCoreCombinations", out var hcEl))
            foreach (var c in hcEl.EnumerateArray()) heldOutCores.Add(c.EnumerateArray().Select(x => x.GetInt32()).ToArray());

        var (trainConstructed, _) = OnPolicyTrajectorySerializer.LoadTrainDecksFromRoster(rostersPath, basePool);
        var trainCandidates = trainConstructed.Select(d => new Candidate(
            new AiSettings { Id = d.LeaderClan, LeaderClan = d.LeaderClan, IncludeNeutral = true },
            d, DeckRuleResolver.ResolveAndValidate(d, baseView), d.DeckId)).ToArray();

        using var curInf = ManagedCudaInferencer.CreateBestAvailable(
            repoRoot, astBankPath, ckptPath, rnetPath, encoder.NumCards, preferCuda: true, encoder: encoder);
        using var ancInf = (!string.IsNullOrWhiteSpace(anchorRnetPath) && File.Exists(anchorRnetPath) &&
            !string.Equals(Path.GetFullPath(anchorRnetPath), Path.GetFullPath(rnetPath), StringComparison.OrdinalIgnoreCase))
            ? ManagedCudaInferencer.CreateBestAvailable(repoRoot, astBankPath, anchorCkptPath ?? Path.ChangeExtension(anchorRnetPath, ".pt"), anchorRnetPath, encoder.NumCards, preferCuda: true, encoder: encoder)
            : null;

        int steps = CollectGumbelSelfPlayStreaming(
            repoRoot, workerPools, encoder, sharedProfiles, curInf, ancInf ?? curInf,
            trainCandidates, games, baseSeed, outTrajPath, heldOutIds, heldOutCores.ToArray());
        Console.WriteLine($"[collect-gumbel] games={games} steps={steps} sims={Setting("OMEGA_STAGE5_SIMS", 10, 4, 64)} backend={curInf.BackendName} -> {outTrajPath}");
        return steps > 0 ? 0 : 1;
    }

    private static float[] BuildMulliganTargetPolicy(BattleState state, int p, HashSet<int> returnedIds, int actCount)
    {
        var hand = state.Players[p].Hand;
        var pol = new float[actCount];
        float mass = 1f / Math.Max(1, hand.Count);
        for (int k = 0; k < hand.Count && 2 * k + 1 < actCount; k++)
        {
            bool toss = returnedIds.Contains(hand[k].EntityId);
            pol[2 * k] = toss ? 0.02f * mass : 0.98f * mass;
            pol[2 * k + 1] = toss ? 0.98f * mass : 0.02f * mass;
        }
        return pol;
    }

    internal static (List<TrajectoryStepRecord> Steps, int Winner) PlayAndRecordMatch(
        CardPoolRuntime rt, CardPool vw, OmegaEncoder encoder,
        Candidate d0, Candidate d1, ITacticalAgent a0, ITacticalAgent a1,
        int seed, int firstPlayer,
        bool recordFromTeacherP0 = false,
        bool recordFromTeacherP1 = false,
        List<TrajectoryStepRecord> externalSink = null,
        int maxDecisions = 900,
        HashSet<int> maskedZeroShotCardIds = null,
        Action<MatchRunner, IReadOnlyList<PlayerAction>, int, PublicHandTracker> onDecision = null,
        Action<MatchRunner, IReadOnlyList<PlayerAction>, int, int, PublicHandTracker> onDecisionResult = null,
        OmegaReplayTrace replayTrace = null,
        bool wideActionCatalog = true)
        => PlayAndRecordMatchAsync(rt, vw, encoder, d0, d1, a0, a1, seed, firstPlayer, recordFromTeacherP0, recordFromTeacherP1, externalSink, maxDecisions, maskedZeroShotCardIds, onDecision, onDecisionResult, replayTrace: replayTrace, wideActionCatalog: wideActionCatalog).GetAwaiter().GetResult();

    internal static async Task<(List<TrajectoryStepRecord> Steps, int Winner)> PlayAndRecordMatchAsync(
        CardPoolRuntime rt, CardPool vw, OmegaEncoder encoder,
        Candidate d0, Candidate d1, ITacticalAgent a0, ITacticalAgent a1,
        int seed, int firstPlayer,
        bool recordFromTeacherP0 = false,
        bool recordFromTeacherP1 = false,
        List<TrajectoryStepRecord> externalSink = null,
        int maxDecisions = 900,
        HashSet<int> maskedZeroShotCardIds = null,
        Action<MatchRunner, IReadOnlyList<PlayerAction>, int, PublicHandTracker> onDecision = null,
        Action<MatchRunner, IReadOnlyList<PlayerAction>, int, int, PublicHandTracker> onDecisionResult = null,
        CancellationToken cancellation = default,
        OmegaReplayTrace replayTrace = null,
        bool wideActionCatalog = true)
    {
        bool anyTeacherRecord = recordFromTeacherP0 || recordFromTeacherP1;
        using var matchTiming = OmegaTiming.Begin("match");
        var steps = externalSink ?? (anyTeacherRecord ? new List<TrajectoryStepRecord>(48) : null);
        bool[] recPlayer = [recordFromTeacherP0, recordFromTeacherP1];

        var state = rt.CreateBattleState(seed, vw, loadInstalledContent: false, captureBattleLogs: false);
        var runner = new MatchRunner(state);
        var agents = new[] { a0, a1 };
        if (replayTrace != null) replayTrace.WideActionCatalog = wideActionCatalog;
        for (int seat = 0; seat < agents.Length; seat++)
            if (agents[seat] is OmegaHistoryPilot history)
                history.InitializeMatchSampling(Seeds.Combine(seed, seat + 5671));
        var trackers = new[] { new PublicHandTracker(0), new PublicHandTracker(1) };

        runner.StartWithProfiles(firstPlayer, d0.Deck, d0.Profile, d1.Deck, d1.Profile);
        int openGuard = 0;
        while (runner.PendingChoice is { } openP && openGuard++ < 32)
        {
            var answer = agents[openP.PlayerId] switch
            {
                IOmegaOpeningReplay replay => replay.AnswerOpeningChoice(openP),
                OmegaHistoryPilot history when history.UsesSampledPolicy => history.AnswerPendingChoice(runner, openP),
                _ => openP.Candidates.Take(openP.MinSelect).ToArray()
            };
            replayTrace?.Choice(openP, answer, opening: true);
            if (!runner.SubmitChoice(openP.ChoiceId, answer)) break;
        }

        trackers[0].RecordPreMulliganHand(state);
        trackers[1].RecordPreMulliganHand(state);
        for (int p = 0; p < 2; p++)
        {
            var returned = agents[p] is IAsyncTacticalAgent pilot
                ? await pilot.MulliganAsync(state, p).ConfigureAwait(false) : agents[p].Mulligan(state, p);
            var ret = returned.ToHashSet();
            replayTrace?.Mulligan(state, p, returned);
            if (recPlayer[p] && encoder != null && state.Players[p].Hand.Count > 0)
            {
                var mObs = encoder.EncodeMulligan(state, p, maskedZeroShotCardIds);
                var mPol = BuildMulliganTargetPolicy(state, p, ret, mObs.ActionCount);
                var (bag, slotCards) = TrajectorySerializer.CaptureGroundTruthForBelief(state, p, encoder, mObs);
                steps!.Add(new TrajectoryStepRecord(p, 1, 1f, 1f, 1, mObs, mPol, bag, slotCards, Source: LabelSource.Teacher));
            }
            runner.Mulligan(p, state.Players[p].Hand.Where(e => ret.Contains(e.EntityId)).ToArray());
        }
        runner.ConfirmMulligan();
        trackers[0].RecordPostMulliganHand(state);
        trackers[1].RecordPostMulliganHand(state);

        var turnBoundaries = steps == null ? null : new List<(int Turn, int Active, float Life0, float Life1)>();
        int dec = 0;
        while (runner.Phase != MatchPhase.Finished && dec++ < maxDecisions)
        {
            cancellation.ThrowIfCancellationRequested();
            if (turnBoundaries != null && (turnBoundaries.Count == 0 || turnBoundaries[^1].Turn != state.TurnNumber))
                turnBoundaries.Add((state.TurnNumber, runner.ActivePlayer,
                    state.Players[0].Leader.Life / 20f, state.Players[1].Leader.Life / 20f));
            if (runner.Vm.Status == VmStatus.Faulted) return (null, -1);
            if (runner.PendingChoice is { } prompt)
            {
                int cp = prompt.PlayerId;
                PublicHandTracker.SyncAndTrimEventLog(state, trackers[0], trackers[1], 64, midAbilityPending: runner.PreAction == null);
                using var choiceTiming = OmegaTiming.Begin("pending-choice");
                if (prompt.Candidates.Count > OmegaEncoder.MaxActions)
                    OmegaTiming.Count("choice-candidates-over-one-page", prompt.Candidates.Count - OmegaEncoder.MaxActions);
                var ans = agents[cp] is IAsyncTacticalAgent pilot
                    ? await pilot.AnswerPendingChoiceAsync(runner, prompt, trackers[cp]).ConfigureAwait(false)
                    : agents[cp].AnswerPendingChoice(runner, prompt, trackers[cp]);
                if (recPlayer[cp] && encoder != null)
                {
                    var distinct = prompt.Candidates.Distinct().ToArray();
                    // 落盘判据必须问教师本人「这一步是不是束搜索得出的」，而不是由外部猜测。
                    //
                    // 上一版写的是「PreAction 为 null 就算可靠」，理由误以为 SearchImmediateChoice
                    // 会现场克隆评估。实际上那个方法在挂起态只能做无克隆启发式打分，
                    // 当时更因为一句恒真的 IsWaitingForInput 早退而 100% 返回 distinct[0] ——
                    // 于是 DiscoverCard / 结算期 SelectMode 被标成 0.94 one-hot 毒标签。
                    //
                    // LastChoiceWasSearched 由教师内部在「命中根部束搜索计划」或
                    // 「SelectTarget 按公开场面排序」时置 true，其余（启发式兜底）置 false。
                    bool expertReliable = agents[cp] is not BootstrapBeamTeacher bt || bt.LastChoiceWasSearched;
                    if (distinct.Length > 1 && expertReliable)
                    {
                        var cObs = encoder.EncodePendingChoice(runner, prompt, distinct, maskedZeroShotCardIds, trackers[cp], fullActionSet: true);
                        var cPol = new float[cObs.ActionCount];
                        var pickedIndices = ans
                            .Select(id => Array.IndexOf(distinct, id))
                            .Where(idx => idx >= 0 && idx < cObs.ActionCount)
                            .Distinct()
                            .ToArray();
                        bool completeTarget = pickedIndices.Length > 0 && pickedIndices.Length == ans.Length;
                        if (completeTarget)
                        {
                            int other = cObs.ActionCount - pickedIndices.Length;
                            float mainMass = (other > 0 ? 0.94f : 1f) / pickedIndices.Length;
                            float smooth = other > 0 ? 0.06f / other : 0f;
                            var pickedSet = pickedIndices.ToHashSet();
                            for (int i = 0; i < cObs.ActionCount; i++)
                                cPol[i] = pickedSet.Contains(i) ? mainMass : smooth;
                        }
                        var (bag, slotCards) = TrajectorySerializer.CaptureGroundTruthForBelief(state, cp, encoder, cObs);
                        steps!.Add(new TrajectoryStepRecord(cp, state.TurnNumber,
                            state.Players[cp].Leader.Life / 20f, state.Players[1 - cp].Leader.Life / 20f,
                            2, cObs, cPol, bag, slotCards, Source: LabelSource.Teacher, PolicyTargetValid: completeTarget));
                    }
                }
                replayTrace?.Choice(prompt, ans);
                if (!runner.SubmitChoice(prompt.ChoiceId, ans) && runner.Phase != MatchPhase.Finished)
                    return (null, -1);
                continue;
            }

            var actions = Arena.SmartLegalActions(runner, capForFixedPolicy: !wideActionCatalog);
            if (actions.Count == 0) return (null, -1);
            int p = runner.ActivePlayer;
            PublicHandTracker.SyncAndTrimEventLog(state, trackers[0], trackers[1], 64);
            onDecision?.Invoke(runner, actions, p, trackers[p]);

            int chosenIdx;
            using (OmegaTiming.Begin("main-phase-decision"))
                {
                int choice = agents[p] is IAsyncTacticalAgent pilot
                    ? await pilot.ChooseActionIndexAsync(runner, actions, Seeds.Combine(seed, dec * 19), trackers[p]).ConfigureAwait(false)
                    : agents[p].ChooseActionIndex(runner, actions, Seeds.Combine(seed, dec * 19), trackers[p]);
                chosenIdx = Math.Clamp(choice, 0, actions.Count - 1);
            }
            onDecisionResult?.Invoke(runner, actions, p, chosenIdx, trackers[p]);

            if (recPlayer[p] && encoder != null && actions.Count > 1)
            {
                var obs = encoder.EncodeFullMainPhase(runner, actions, p, trackers[p], maskedZeroShotCardIds);
                // 231.md 维度4 修复：越出单页 64 槽时不静默 clamp 污染第 63 号动作
                if (chosenIdx >= 0 && chosenIdx < obs.ActionCount)
                {
                    var targetPol = new float[obs.ActionCount];
                    float smooth = 0.06f / Math.Max(1, obs.ActionCount - 1);
                    for (int i = 0; i < obs.ActionCount; i++)
                        targetPol[i] = i == chosenIdx ? (obs.ActionCount == 1 ? 1f : 0.94f) : smooth;
                    var (bag, slotCards) = TrajectorySerializer.CaptureGroundTruthForBelief(state, p, encoder, obs);
                    steps!.Add(new TrajectoryStepRecord(p, state.TurnNumber,
                        state.Players[p].Leader.Life / 20f, state.Players[1 - p].Leader.Life / 20f,
                        0, obs, targetPol, bag, slotCards, Source: LabelSource.Teacher));
                }
            }

            var observerPilot = agents[1 - p] as GumbelSearchPilot;
            var evidence = observerPilot == null ? null : await observerPilot.StageRosterActionEvidenceAsync(
                runner, 1 - p, actions[chosenIdx], Seeds.Combine(seed, dec * 23), trackers[1 - p]).ConfigureAwait(false);
            bool accepted;
            replayTrace?.Action(p, actions, chosenIdx);
            using (OmegaTiming.Begin("execute-live-action"))
                accepted = runner.Execute(actions[chosenIdx]);
            if (!accepted && runner.Phase != MatchPhase.Finished) return (null, -1);
            if (accepted) evidence?.Invoke();
        }

        if (runner.Vm.Status == VmStatus.Faulted || state.UnresolvedSpawnCount != 0)
            return (null, -1);
        if (steps != null && maskedZeroShotCardIds is { Count: > 0 } && CaptureContainsExcludedCard(state, maskedZeroShotCardIds))
        {
            // Offline data selection can inspect complete truth after a game; it never reaches a pilot.
            // A generated held-out card must not turn physical zero-shot isolation into a mere ID mask.
            steps.Clear();
            OmegaTiming.Count("episodes-excluded-unseen-card-exposure", 1);
        }
        if (runner.Phase != MatchPhase.Finished)
            return (null, -1);
        int winner = runner.Winner();
        if (steps != null)
        {
            float life0 = Math.Max(0, state.Players[0].Leader.Life) / 20f;
            float life1 = Math.Max(0, state.Players[1].Leader.Life) / 20f;
            for (int i = 0; i < steps.Count; i++)
            {
                var row = steps[i];
                int next = turnBoundaries.FindIndex(turn => turn.Active == row.Player && turn.Turn > row.TurnNumber);
                var lives = next >= 0 ? (turnBoundaries[next].Life0, turnBoundaries[next].Life1) : (life0, life1);
                var (ours, theirs) = row.Player == 0 ? lives : (lives.Item2, lives.Item1);
                steps[i] = row with { PublicTransition =
                [
                    winner == row.Player && row.TurnNumber >= state.TurnNumber && row.PhaseFlag != 1 ? 1f : 0f,
                    Math.Clamp((ours - row.OwnLifeNorm) * 2f, -1.5f, 1.5f),
                    Math.Clamp((row.FoeLifeNorm - theirs) * 2f, -1.5f, 1.5f),
                    Math.Clamp((state.TurnNumber - row.TurnNumber) / 10f, 0f, 1.5f)
                ] };
            }
        }
        return (steps, winner);
    }

    internal static bool CaptureContainsExcludedCard(BattleState state, IReadOnlySet<int> excluded)
        => state.Players.Any(player => player.Hand.Concat(player.Deck).Concat(player.Board).Concat(player.Cemetery)
            .Concat(player.Banished).Concat(player.ExArea).Concat(player.FuseMaterial).Any(entity =>
                excluded.Contains(entity.Def?.CardId ?? 0) || excluded.Contains(entity.OriginalDef?.CardId ?? 0)) ||
            player.PlayedSnapshotsThisMatch.Any(card => excluded.Contains(card.CardId) || excluded.Contains(card.BaseCardId)));

    internal static AblationMatchupSummary EvaluatePairedDuel(
        string challengerName,
        string defenderName,
        CardPoolRuntime[] workerPools,
        IReadOnlyList<Candidate> decks,
        int pairCount,
        int baseSeed,
        Func<CardPoolRuntime, Candidate, ITacticalAgent> makeChallenger,
        Func<CardPoolRuntime, Candidate, ITacticalAgent> makeDefender,
        int firstBlock = 0,
        OmegaDuelJournal journal = null,
        string evidenceDirectory = null,
        IReadOnlyList<string> evidenceFiles = null,
        bool wideActionCatalog = true)
    {
        var views = workerPools.Select(p => p.ToCardPoolView()).ToArray();
        if (decks.Count == 0 || pairCount <= 0) throw new ArgumentException("A duel requires decks and blocks.");
        var blocks = new OmegaDuelBlock[pairCount];
        var schedule = OmegaEvaluationProtocol.BuildSchedule(decks, pairCount, firstBlock, baseSeed);
        using var ownedJournal = evidenceDirectory == null ? null : OmegaEvidence.OpenDuel(
            evidenceDirectory, challengerName, defenderName, schedule, evidenceFiles, decks);
        if (journal != null && ownedJournal != null) throw new ArgumentException("Multiple duel journals supplied.");
        journal ??= ownedJournal;
        string replayRules = journal == null ? null : OmegaReplayTrace.Rules(workerPools[0]);
        var byKey = decks.ToDictionary(d => d.Key, StringComparer.Ordinal);
        int clans = decks.Select(d => d.Deck.LeaderClan).Distinct().Count();

        // 评估是整条流水线里最容易「看起来卡死」的一段：它在 CPU 上跑满核，
        // 但在此之前只有结束时才打印一行，中间几十分钟没有任何输出。
        // 这里按完成块数定期上报，让「还在跑」与「已经挂了」可区分。
        // 每个块固定 4 局（双方向各两局），所以 block 数就是可观测的进度单位。
        int completedBlocks = 0;
        var progressWatch = Stopwatch.StartNew();
        string repoRootForLog = Directory.GetParent(Stage1SelfTest.FindGameRoot())?.FullName;

        Parallel.ForEachAsync(Enumerable.Range(0, workerPools.Length),
            new ParallelOptions { MaxDegreeOfParallelism = workerPools.Length }, async (w, cancellation) =>
        {
            var rt = workerPools[w];
            var vw = views[w];
            for (int i = w; i < pairCount; i += workerPools.Length)
            {
                var fixture = schedule[i];
                var restored = journal?.Restore(fixture);
                if (restored != null)
                {
                    blocks[i] = restored;
                    Interlocked.Increment(ref completedBlocks);
                    OmegaTiming.Count("duel-restored-blocks", 1);
                    continue;
                }
                int index = fixture.Index, seed = fixture.Seed;
                var dA = byKey[fixture.DeckA];
                var dB = byKey[fixture.DeckB];
                var timer = Stopwatch.StartNew();
                var results = new int[4];
                var replays = journal == null ? null : new OmegaReplayReference[4];
                for (int game = 0; game < results.Length; game++)
                {
                    bool challengerAtA = game < 2;
                    var a = challengerAtA ? makeChallenger(rt, dA) : makeDefender(rt, dA);
                    var b = challengerAtA ? makeDefender(rt, dB) : makeChallenger(rt, dB);
                    var trace = journal == null ? null : new OmegaReplayTrace { WideActionCatalog = wideActionCatalog };
                    var (_, winner) = Environment.GetEnvironmentVariable("OMEGA_SYNCHRONOUS_MATCHES") == "1"
                        ? PlayAndRecordMatch(rt, vw, null, dA, dB, a, b, seed, firstPlayer: game % 2,
                            replayTrace: trace, wideActionCatalog: wideActionCatalog)
                        : await PlayAndRecordMatchAsync(rt, vw, null, dA, dB, a, b, seed, firstPlayer: game % 2,
                            replayTrace: trace, wideActionCatalog: wideActionCatalog);
                    if (replays != null) replays[game] = trace.Save(journal.EvidenceDirectory, $"{index:D8}-{game}",
                        replayRules, dA, dB, seed, game % 2, 900, winner, challengerAtA ? 0 : 1);
                    results[game] = !challengerAtA && winner is 0 or 1 ? 1 - winner : winner;
                }
                blocks[i] = new(index, seed, dA.Key, dB.Key, dA.Deck.LeaderClan, dB.Deck.LeaderClan,
                    results, timer.Elapsed.TotalSeconds, replays);
                journal?.Commit(blocks[i]);

                // 每完成若干块报一次进度（含已用时长与预估剩余），约每 1/8 触发一次。
                int done = Interlocked.Increment(ref completedBlocks);
                int step = Math.Max(1, pairCount / 8);
                if (done % step == 0 || done == pairCount)
                {
                    double elapsed = progressWatch.Elapsed.TotalSeconds;
                    int newlyCompleted = done - (journal?.RestoredBlocks ?? 0);
                    double eta = newlyCompleted > 0 ? elapsed / newlyCompleted * (pairCount - done) : 0;
                    ProgressDocLogger.Log(repoRootForLog ?? "",
                        $"[Eval] {challengerName} vs {defenderName}：{done}/{pairCount} 块（{done * 4}/{pairCount * 4} 局），已用 {elapsed:F0}s，预计还需 {eta:F0}s");
                }
            }
        }).GetAwaiter().GetResult();

        int wins = 0, draws = 0, losses = 0, invalid = 0;
        int validBlocks = 0;
        foreach (var block in blocks)
        {
            invalid += block.Winners.Count(w => w is not (0 or 1 or -2));
            if (block.Winners.Any(w => w is not (0 or 1 or -2))) continue;
            validBlocks++;
            foreach (int winner in block.Winners)
                ScorePlayer0(winner, ref wins, ref draws, ref losses);
        }

        var (interval, strata, complete) = OmegaEvaluationProtocol.Summarize(blocks, clans * (clans + 1) / 2);
        return new AblationMatchupSummary(challengerName, defenderName, validBlocks * 4, wins, draws, losses,
            interval, pairCount * 4, invalid, blocks, strata, complete, OmegaEvaluationProtocol.ConfidenceMethod);

        static double ScorePlayer0(int winner, ref int w, ref int d, ref int l)
        {
            if (winner == 0) { w++; return 1.0; }
            if (winner == 1) { l++; return 0.0; }
            d++; return 0.5;
        }
    }
}

internal sealed class LegacyPilotAdapter(Pilot pilot) : ITacticalAgent
{
    public int[] Mulligan(BattleState state, int player)
        => pilot.Mulligan(state.Players[player].Hand.Select(e => PilotObservations.VisibleCard(state, e, player)).ToArray()).ToArray();

    public int ChooseActionIndex(MatchRunner runner, IReadOnlyList<PlayerAction> legalActions, int stepSeed, PublicHandTracker handTracker = null)
    {
        var state = runner.State;
        int p = runner.ActivePlayer;
        var own = state.Players[p];
        var foe = state.Players[1 - p];
        bool has(RuntimeEntity e, string kw) => state.HasEffectiveKeyword(e, state.Schema.Keyword(kw));
        var pos = new PositionView(p, state.PlayerTurnNumber(p), own.Leader.Life, foe.Leader.Life,
            state.ReadCounter(p, state.Schema.Counter("pp")) + own.BonusPp,
            state.Rules.MaxBoardSize - own.Board.Count, has(foe.Leader, "barrier"), false,
            foe.Board.Where(e => has(e, "ward") && !has(e, "ambush")).Select(e => e.EntityId).ToArray(),
            own.Board.Sum(e => PilotObservations.VisibleCard(state, e, p)?.BoardValue ?? 0),
            foe.Board.Sum(e => PilotObservations.VisibleCard(state, e, p)?.BoardValue ?? 0),
            own.Hand.Count);

        var views = legalActions.Select(a =>
        {
            int? cost = a.Kind == PlayerActionKind.PlayCard
                ? runner.EvaluateHandCardPresentation(p, a.Subject, isMyActiveTurn: true).DisplayCost : null;
            return new ActionView(a.Kind, PilotObservations.VisibleCard(state, a.Subject, p, cost),
                PilotObservations.VisibleCard(state, a.Target, p),
                a.Materials?.Select(m => PilotObservations.VisibleCard(state, m, p)).ToArray() ?? Array.Empty<CardView>());
        }).ToArray();

        return pilot.ChooseAction(pos, views);
    }

    public int[] AnswerPendingChoice(MatchRunner runner, PendingChoice prompt, PublicHandTracker handTracker = null)
        => prompt.Candidates.Take(prompt.MinSelect).ToArray();
}
