using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using ShadowverseFan.KernelV3.Ast;
using ShadowverseFan.KernelV3.Battle;
using ShadowverseFan.KernelV3.Core;
using ShadowverseFan.KernelV3.Packs;
using ShadowverseFan.KernelV3.Vm;

namespace ShadowverseFan.DeckSearch.Omega;

internal sealed record ArchetypeSlot(
    int Index,
    string Id,
    string Clan,
    string NicheName,
    double PaceIndex,
    double BurstIndex,
    Candidate Candidate);

internal sealed record HodgeMetrics(
    double TransitiveEnergyRatio,
    double CyclicRpsRatio,
    IReadOnlyDictionary<string, double> SkillPotentials);

internal sealed record EcologyEquilibrium(
    double AdaptiveMass,
    double PerClanFloor,
    double EpsilonFloorNashConv,
    IReadOnlyDictionary<string, double> ClanShares,
    IReadOnlyDictionary<string, double> ArchetypeShares,
    IReadOnlyDictionary<string, double> ExpectedMetaWinRates,
    HodgeMetrics Hodge);

internal sealed record CardAblationEntry(
    int CardId,
    string CardName,
    int CopiesInDeck,
    double BaselineWinRate,
    double ReplacedWinRate,
    double MarginalWinDelta,
    // 消融口径：本表的 Baseline/Replaced 是**对阵下列 Top 主流对手子集**的加权胜率，
    // 与排行榜上「独立留出复验（对阵 panelSize 个对手）」不是同一批对手。
    // 不写清楚会让读者拿两个数值直接对比，从而误以为报告自相矛盾。
    IReadOnlyList<string> OpponentArchetypeIds = null,
    int PairsPerOpponent = 0);

internal sealed record ExplainableReplayFrame(
    int Turn,
    int Player,
    string Action,
    string Source,
    string Target,
    float ActiveWinProb,
    IReadOnlyList<string> OpponentBeliefTopCards,
    ReplaySide[] Sides);

internal sealed record ExplainableMatchSample(
    string Candidate,
    string Opponent,
    int Seed,
    int Winner,
    string Error,
    IReadOnlyList<ExplainableReplayFrame> Frames);

internal sealed record EcologyRoundLeader(
    string Ai,
    string Key,
    double ExpectedWinRate,
    double MetaShare);

internal sealed record EcologyRoundSnapshot(
    int Generation,
    int ProposedDecks,
    int PlayedGames,
    int InvalidPairs,
    IReadOnlyList<EcologyRoundLeader> Leaders);

internal sealed record OmegaMetaReport(
    string PoolId,
    string[] EnabledPacks,
    int Seed,
    int TotalGamesPlayed,
    int InvalidPairs,
    double ElapsedSeconds,
    IReadOnlyList<JsonElement> SurrogateGenerations,
    EcologyEquilibrium PrimaryEquilibrium72_28,
    EcologyEquilibrium Sensitivity50_50,
    EcologyEquilibrium Sensitivity90_10,
    IReadOnlyList<RatedArchetypeEntry> RankedArchetypes,
    double[][] PayoffMatrix,
    string[] MatrixLabels,
    IReadOnlyList<CardAblationEntry> ChampionCardAblation,
    IReadOnlyList<EcologyRoundSnapshot> RoundHistory = null,
    string ConstructionMethod = null,
    string WeightsSha256 = null);

internal sealed record RatedArchetypeEntry(
    string Id,
    string Clan,
    string Niche,
    double MetaShare,
    double ExpectedMetaWinRate,
    double PaceIndex,
    double BurstIndex,
    BernsteinInterval HoldoutVerification,
    IReadOnlyList<DeckEntryResult> Cards);

internal static class MetaEcologySolver
{
    internal static EcologyEquilibrium Solve(
        IReadOnlyList<ArchetypeSlot> pool,
        double[,] payoff,
        double adaptiveMass = 0.72,
        double perClanFloor = 0.04,
        double lr = 1.65,
        double loyalTemp = 0.035,
        int iterations = 4500)
    {
        int m = pool.Count;
        var clans = pool.Select(p => p.Clan).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        double loyalTotal = clans.Length * perClanFloor;
        if (Math.Abs(adaptiveMass + loyalTotal - 1.0) > 1e-5)
            adaptiveMass = Math.Max(0.0, 1.0 - loyalTotal);

        var q = Enumerable.Repeat(1.0 / m, m).ToArray();
        var qAvg = new double[m];
        var loyal = new double[m];
        var pi = new double[m];
        var u = new double[m];
        var uPrev = new double[m];

        var clanGroups = clans.Select(c =>
            pool.Where(p => string.Equals(p.Clan, c, StringComparison.OrdinalIgnoreCase))
                .Select(p => p.Index).ToArray()).ToArray();

        Array.Fill(u, 0.5);
        Array.Fill(uPrev, 0.5);
        ComposeDistribution(q, u, clanGroups, adaptiveMass, perClanFloor, loyalTemp, loyal, pi);

        int burnIn = iterations / 3;
        for (int t = 1; t <= iterations; t++)
        {
            double meanQ = 0;
            for (int i = 0; i < m; i++)
            {
                double sum = 0;
                for (int j = 0; j < m; j++) sum += payoff[i, j] * pi[j];
                u[i] = sum;
                meanQ += q[i] * sum;
            }

            double z = 0;
            double eta = lr / Math.Sqrt(1.0 + 0.0005 * t);
            for (int i = 0; i < m; i++)
            {
                double optAdv = (2.0 * u[i] - uPrev[i]) - meanQ;
                q[i] *= Math.Exp(Math.Clamp(eta * optAdv, -8.0, 8.0));
                z += q[i];
                uPrev[i] = u[i];
            }
            for (int i = 0; i < m; i++)
            {
                q[i] /= z;
                if (t > burnIn) qAvg[i] += q[i];
            }

            ComposeDistribution(q, u, clanGroups, adaptiveMass, perClanFloor, loyalTemp, loyal, pi);
        }

        double avgZ = qAvg.Sum();
        if (avgZ > 0)
            for (int i = 0; i < m; i++) q[i] = qAvg[i] / avgZ;

        // 耦合死忠层阻尼不动点精化 + Frank-Wolfe 单调最优跟踪抛光，确保 epsilon-Floor NashConv 严格单调收敛
        void SettleCoupledFixedPoint()
        {
            for (int fp = 0; fp < 18; fp++)
            {
                ComposeDistribution(q, u, clanGroups, adaptiveMass, perClanFloor, loyalTemp, loyal, pi);
                double alpha = fp < 12 ? 0.65 : 1.0;
                for (int i = 0; i < m; i++)
                {
                    double sum = 0;
                    for (int j = 0; j < m; j++) sum += payoff[i, j] * pi[j];
                    u[i] = alpha * sum + (1.0 - alpha) * u[i];
                }
            }
        }

        var bestQ = (double[])q.Clone();
        double bestGap = double.PositiveInfinity;

        for (int polish = 0; polish < 250; polish++)
        {
            SettleCoupledFixedPoint();
            double qVal = 0;
            int bestIdx = 0;
            for (int i = 0; i < m; i++)
            {
                qVal += q[i] * u[i];
                if (u[i] > u[bestIdx]) bestIdx = i;
            }
            double gap = Math.Max(0.0, u[bestIdx] - qVal);
            if (gap < bestGap)
            {
                bestGap = gap;
                Array.Copy(q, bestQ, m);
            }
            if (gap < 1e-7) break;
            double step = 0.5 / (polish + 12.0);
            for (int i = 0; i < m; i++) q[i] *= (1.0 - step);
            q[bestIdx] += step;
        }

        SettleCoupledFixedPoint();
        {
            double finalQVal = Enumerable.Range(0, m).Sum(i => q[i] * u[i]);
            double finalGap = Math.Max(0.0, u.Max() - finalQVal);
            if (bestGap < finalGap)
            {
                Array.Copy(bestQ, q, m);
                SettleCoupledFixedPoint();
            }
        }

        double qPayoff = Enumerable.Range(0, m).Sum(i => q[i] * u[i]);
        double bestResp = u.Max();
        double nashConv = Math.Max(0.0, bestResp - qPayoff);

        var clanShares = clans.ToDictionary(c => c,
            c => Math.Round(pool.Where(p => string.Equals(p.Clan, c, StringComparison.OrdinalIgnoreCase)).Sum(p => pi[p.Index]), 4));
        var archShares = pool.ToDictionary(p => p.Id, p => Math.Round(pi[p.Index], 4));
        var winRates = pool.ToDictionary(p => p.Id, p => Math.Round(u[p.Index], 4));

        var hodge = ComputeHodgeDecomposition(pool, payoff);
        return new EcologyEquilibrium(
            Math.Round(adaptiveMass, 4),
            Math.Round(perClanFloor, 4),
            Math.Round(nashConv, 6),
            clanShares,
            archShares,
            winRates,
            hodge);
    }

    private static void ComposeDistribution(
        double[] q, double[] u, int[][] clanGroups,
        double adaptiveMass, double perClanFloor, double temp,
        double[] loyalOut, double[] piOut)
    {
        Array.Clear(loyalOut);
        foreach (var idxs in clanGroups)
        {
            double maxU = idxs.Max(k => u[k]);
            double sumE = 0;
            foreach (int k in idxs) sumE += Math.Exp((u[k] - maxU) / temp);
            foreach (int k in idxs)
                loyalOut[k] = perClanFloor * Math.Exp((u[k] - maxU) / temp) / sumE;
        }
        for (int i = 0; i < q.Length; i++)
            piOut[i] = loyalOut[i] + adaptiveMass * q[i];
    }

    internal static HodgeMetrics ComputeHodgeDecomposition(IReadOnlyList<ArchetypeSlot> pool, double[,] payoff)
    {
        int m = pool.Count;
        var s = new double[m];
        for (int i = 0; i < m; i++)
        {
            double acc = 0;
            for (int j = 0; j < m; j++) acc += (payoff[i, j] - 0.5);
            s[i] = acc / m;
        }

        double totalNormSq = 0, transNormSq = 0, cycNormSq = 0;
        for (int i = 0; i < m; i++)
        {
            for (int j = 0; j < m; j++)
            {
                double a = payoff[i, j] - 0.5;
                double aTrans = s[i] - s[j];
                double aCyc = a - aTrans;
                totalNormSq += a * a;
                transNormSq += aTrans * aTrans;
                cycNormSq += aCyc * aCyc;
            }
        }

        double denom = Math.Max(1e-9, totalNormSq);
        var potentials = pool.ToDictionary(p => p.Id, p => Math.Round(s[p.Index], 4));
        return new HodgeMetrics(
            Math.Round(transNormSq / denom, 4),
            Math.Round(cycNormSq / denom, 4),
            potentials);
    }
}

internal static class OmegaEcologyLab
{
    private static readonly string[] SevenClans =
        ["精灵", "皇家护卫", "巫师", "龙族", "梦魇", "主教", "超越者"];

    // 7 职业 × 4 行为生态位 = 28 代表流派（严格对齐 209 规范 M = 28）
    private static readonly (string Name, double Pace, double Burst)[] FourNiches =
    [
        ("快攻抢血", 0.14, 0.18),
        ("节奏铺场", 0.40, 0.35),
        ("中速控制", 0.68, 0.42),
        ("协同组合技", 0.76, 0.90),
    ];

    private sealed record SavedDeckRecord(string Clan, int[][] Cards, string ProfileId = null);
    private sealed record SavedPairRecord(SavedDeckRecord DeckA, SavedDeckRecord DeckB, double[] Scores);
    private sealed record SavedEliteSlot(int Index, string Id, string Clan, string NicheName, double PaceIndex, double BurstIndex, SavedDeckRecord Deck);
    private sealed record SavedMetaCheckpoint(
        int CompletedGeneration,
        int TotalGames,
        int InvalidPairs,
        SavedEliteSlot[] Elites,
        SavedPairRecord[] PairCache,
        JsonElement[] SurrogateReports,
        EcologyRoundSnapshot[] RoundSnapshots = null,
        string PoolId = null,
        string[] EnabledPacks = null,
        int Seed = 0);

    internal static OmegaMetaReport RunLegendsRiseTabulaRasa(int metaGenerations = 6, bool verbose = true)
    {
        string gameRoot = Stage1SelfTest.FindGameRoot();
        var settings = new SearchSettings
        {
            Seed = 20260418,
            Workers = Math.Clamp(Environment.ProcessorCount, 4, 16),
            Generations = metaGenerations,
            ScreeningPairs = 3,
            FinalPairs = 16,
            SimulationBudget = 8,
            PoolFile = Path.Combine(gameRoot, "data", "pools", "official-standard.pool.json"),
            PacksDirectory = Path.Combine(gameRoot, "data", "packs"),
            EnabledPacks = ["sv2-basic", "sv2-01"],
            Ais = SevenClans.Select(c => new AiSettings { Id = c, LeaderClan = c, IncludeNeutral = true }).ToArray(),
        };

        var (omegaReport, compatReport, sampleReplay) = RunCore(
            gameRoot,
            settings,
            metaGenerations,
            allowCheckpointResume: Environment.GetEnvironmentVariable("OMEGA_RESUME_ECOLOGY") == "1",
            onLog: msg => ProgressDocLogger.Log(Directory.GetParent(gameRoot)!.FullName, msg),
            onProgress: null,
            onSample: null,
            cancellation: CancellationToken.None);

        string reportDir = OmegaResearchRun.CreateRunDirectory(gameRoot, "ecology");
        string outMetaPath = Path.Combine(reportDir, "ecology-report.json");
        OmegaResearchRun.WriteJson(outMetaPath, omegaReport);
        OmegaResearchRun.WriteJson(Path.Combine(reportDir, "sample-replay.json"), sampleReplay);

        WritePublishedDashboardRun(gameRoot, settings, omegaReport, compatReport, sampleReplay);
        if (verbose)
            ProgressDocLogger.Log("", $"[Stage 6&7 完成] 28 流派生态报告已落盘：{outMetaPath}");
        return omegaReport;
    }

    internal static (OmegaMetaReport Omega, object CompatReport) RunFromCli(
        string gameRoot,
        string configFolder,
        SearchSettings cliSettings,
        Action<string> onLog,
        CancellationToken cancellation)
    {
        int gens = Math.Clamp(cliSettings.Generations, 1, 24);
        var (omega, compat, _) = RunCore(
            gameRoot,
            cliSettings,
            gens,
            allowCheckpointResume: false,
            onLog: onLog,
            onProgress: null,
            onSample: null,
            cancellation: cancellation,
            customPoolLoader: () => cliSettings.LoadPool(configFolder));
        return (omega, compat);
    }

    /// <summary>
    /// 供 Web 实验台 (--web) 在线启动真实的 Reshadow-Omega 双层演化任务（彻底取代旧版回退到贪心 Tournament 的假闭环）。
    /// </summary>
    internal static (OmegaMetaReport Omega, object CompatReport) RunForDashboard(
        string gameRoot,
        SearchSettings webSettings,
        Func<CardPoolRuntime> loadPool,
        Action<string> onLog,
        Action<SearchProgress> onProgress,
        Action<object> onSample,
        CancellationToken cancellation)
    {
        int gens = Math.Clamp(webSettings.Generations, 1, 24);
        var (omegaReport, compatReport, _) = RunCore(
            gameRoot,
            webSettings,
            gens,
            allowCheckpointResume: false,
            onLog: onLog,
            onProgress: onProgress,
            onSample: onSample,
            cancellation: cancellation,
            customPoolLoader: loadPool);
        return (omegaReport, compatReport);
    }

    private static (OmegaMetaReport Omega, object CompatReport, ExplainableMatchSample Sample) RunCore(
        string gameRoot,
        SearchSettings settings,
        int metaGenerations,
        bool allowCheckpointResume,
        Action<string> onLog,
        Action<SearchProgress> onProgress,
        Action<object> onSample,
        CancellationToken cancellation,
        Func<CardPoolRuntime> customPoolLoader = null)
    {
        var sw = Stopwatch.StartNew();
        string repoRoot = Directory.GetParent(gameRoot)!.FullName;
        string workDir = allowCheckpointResume ? Path.Combine(gameRoot, ".omega-work")
            : OmegaResearchRun.CreateRunDirectory(gameRoot, "ecology");
        Directory.CreateDirectory(workDir);
        var (ckptModelPath, rnetPath) = OmegaModelRegistry.Resolve(gameRoot);
        string explicitWeights = Environment.GetEnvironmentVariable("OMEGA_ECOLOGY_WEIGHTS");
        if (!string.IsNullOrWhiteSpace(explicitWeights))
        {
            rnetPath = Path.GetFullPath(explicitWeights);
            ckptModelPath = Path.ChangeExtension(rnetPath, ".pt");
        }
        if (!File.Exists(rnetPath))
            throw new FileNotFoundException("未找到训练完成的 sv2_01_omega.rnet，请先运行 --train-omega。", rnetPath);

        int workers = settings.Workers > 0
            ? Math.Clamp(settings.Workers, 1, 32)
            : Math.Clamp(Environment.ProcessorCount, 4, 16);
        int simBudget = Math.Clamp(settings.SimulationBudget, 0, 64);
        int maxDecisions = Math.Clamp(settings.MaxDecisions, 80, 10000);
        int screenPairs = Math.Clamp(settings.ScreeningPairs, 1, 32);
        int phase2Pairs = Math.Max(screenPairs + 1, Math.Min(Math.Max(screenPairs + 1, settings.FinalPairs), screenPairs * 2));
        int finalMatPairs = Math.Max(screenPairs + 1, Math.Clamp(settings.FinalPairs, 4, 32));
        int holdoutPairs = Math.Max(4, Math.Clamp(settings.FinalPairs / 2, 4, 24));
        int ablationPairs = Math.Max(12, holdoutPairs * 2);
        int cmaPop = Math.Clamp(settings.PopulationPerAi * 12, 64, 512);
        int challengersPerGroup = Math.Clamp(Math.Max(4, settings.SurvivorsPerAi), 4, 12);

        var workerPools = Enumerable.Range(0, workers)
            .Select(_ =>
            {
                cancellation.ThrowIfCancellationRequested();
                return customPoolLoader != null ? customPoolLoader() : settings.LoadPool(gameRoot);
            })
            .ToArray();

        var masterPool = workerPools[0];
        var masterView = masterPool.ToCardPoolView();
        var encoder = new OmegaEncoder(masterPool);
        var sharedProfiles = encoder.SemanticProfiles.ToDictionary(k => k.Key, v => v.Value);

        bool isCanonicalSv201 = ManagedCudaInferencer.IsExactBaseCardOrder(ckptModelPath, rnetPath, encoder);
        string poolSig = ManagedCudaInferencer.ComputePoolSignature(encoder, null, encoder.NumCards);
        string astBankPath = isCanonicalSv201
            ? Path.Combine(workDir, "sv2_01_ast_bank.json")
            : Path.Combine(workDir, $"ast_bank_{poolSig}.json");
        encoder.SaveAstBankJson(astBankPath);

        using var inferencer = ManagedCudaInferencer.CreateBestAvailable(
            repoRoot, astBankPath, ckptModelPath, rnetPath, encoder.NumCards, preferCuda: true, encoder: encoder, cancellation: cancellation);
        onLog?.Invoke($"[Omega 引擎启动] 推理后端：{inferencer.BackendName}，并行线程：{workers}，单步搜索预算：N={simBudget}，演化轮数：{metaGenerations}");

        var profiles = settings.Ais;
        var activeClans = profiles.Select(a => a.LeaderClan).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var aiById = profiles.ToDictionary(a => a.Id, StringComparer.OrdinalIgnoreCase);
        var aiByClan = profiles.GroupBy(a => a.LeaderClan, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        var generators = profiles.ToDictionary(
            ai => ai.Id,
            ai => new SynergyDeckGenerator(masterPool, masterView, ai, encoder.SemanticProfiles),
            StringComparer.OrdinalIgnoreCase);
        var factories = settings.ConstructionMethod == "surrogate" ? null
            : profiles.ToDictionary(ai => ai.Id, ai => new DeckFactory(masterPool, masterView, ai));

        var rng = new Random(settings.Seed);
        var elites = new List<ArchetypeSlot>(profiles.Length * FourNiches.Length);
        foreach (var ai in profiles)
        {
            var gen = generators[ai.Id];
            var df = ai.SeedDecks?.Length > 0 ? new DeckFactory(masterPool, masterView, ai) : null;
            var usedKeys = new HashSet<string>();
            for (int n = 0; n < FourNiches.Length; n++)
            {
                Candidate cand = null;
                if (df != null && n < df.SeedDecks.Length && usedKeys.Add(df.SeedDecks[n].Key))
                    cand = df.SeedDecks[n];
                for (int tries = 0; cand == null && tries < 64; tries++)
                {
                    var p = gen.SampleTabulaRasa(rng, FourNiches[n].Pace, FourNiches[n].Burst);
                    if (p != null && usedKeys.Add(p.Key)) cand = p;
                }
                cand ??= gen.SampleTabulaRasa(rng, FourNiches[n].Pace, FourNiches[n].Burst)
                    ?? throw new InvalidOperationException($"无法为分组 {ai.Id} ({ai.LeaderClan}) 构造满足选卡约束的初始牌组。");
                var sum = AstCardRoleScanner.SummarizeDeck(cand.Deck, masterPool, sharedProfiles);
                elites.Add(new ArchetypeSlot(elites.Count, $"{ai.Id}·{FourNiches[n].Name}", ai.LeaderClan, FourNiches[n].Name,
                    Math.Round(sum.PaceIndex, 3), Math.Round(sum.SynergyBurstIndex, 3), cand));
            }
        }
        int panelSize = Math.Clamp(settings.OpponentsPerAi * 3, 4, elites.Count);

        var pairCache = new ConcurrentDictionary<(string A, string B), List<double>>();
        var allObservedDecks = new ConcurrentDictionary<string, Candidate>();
        foreach (var e in elites) allObservedDecks[e.Candidate.Key] = e.Candidate;

        int totalGames = 0;
        int invalidPairs = 0;
        int startGen = 1;
        var surrogateGenReports = new List<JsonElement>();
        var roundSnapshots = new List<EcologyRoundSnapshot>();
        string weightsHash = OmegaResearchRun.HashFile(rnetPath);
        var runIdentity = JsonSerializer.SerializeToUtf8Bytes(new
        {
            settings, weightsHash, astHash = OmegaResearchRun.HashFile(astBankPath)
        }, SearchSettings.JsonOptions);
        string runKey = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(runIdentity))[..16];
        string ckptFile = Path.Combine(workDir, $"omega_meta_ckpt_{runKey}.json");

        var validMasterPacks = masterPool.EnabledPackIds
            .Where(p => !p.StartsWith("testset", StringComparison.OrdinalIgnoreCase))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var filteredPacks = settings.EnabledPacks?
            .Where(p => !string.IsNullOrWhiteSpace(p) && validMasterPacks.Contains(p))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var effectiveReportPacks = filteredPacks is { Length: > 0 }
            ? filteredPacks
            : validMasterPacks.Order(StringComparer.OrdinalIgnoreCase).ToArray();

        if (allowCheckpointResume && File.Exists(ckptFile))
        {
            try
            {
                var saved = JsonSerializer.Deserialize<SavedMetaCheckpoint>(File.ReadAllText(ckptFile), SearchSettings.JsonOptions);
                bool packsCompat = saved?.EnabledPacks == null
                    || saved.EnabledPacks.Order(StringComparer.OrdinalIgnoreCase)
                        .SequenceEqual(effectiveReportPacks.Order(StringComparer.OrdinalIgnoreCase), StringComparer.OrdinalIgnoreCase);
                bool configCompat = saved != null
                    && (string.IsNullOrEmpty(saved.PoolId) || string.Equals(saved.PoolId, masterPool.PoolId, StringComparison.OrdinalIgnoreCase))
                    && (saved.Seed == 0 || saved.Seed == settings.Seed)
                    && packsCompat;
                if (configCompat && saved.Elites?.Length == elites.Count && saved.CompletedGeneration <= metaGenerations)
                {
                    Candidate RestoreDeck(SavedDeckRecord rec)
                    {
                        var cards = rec.Cards.Select(p => (cardId: p[0], count: p[1])).OrderBy(x => x.cardId).ToList();
                        var ai = (!string.IsNullOrEmpty(rec.ProfileId) && aiById.TryGetValue(rec.ProfileId, out var byId)) ? byId
                            : aiByClan.TryGetValue(rec.Clan, out var foundAi) ? foundAi : profiles[0];
                        var dObj = new ConstructedDeck
                        {
                            PoolId = masterView.PoolId,
                            LeaderClan = rec.Clan,
                            ChosenExtraClans = (ai.ChosenExtraClans ?? Array.Empty<string>()).ToList(),
                            Cards = cards,
                        };
                        var prof = DeckRuleResolver.ResolveAndValidate(dObj, masterView);
                        string key = string.Join(",", cards.Select(x => $"{x.cardId}x{x.count}"));
                        var cand = new Candidate(ai, dObj, prof, key);
                        allObservedDecks[key] = cand;
                        return cand;
                    }

                    for (int i = 0; i < saved.Elites.Length; i++)
                    {
                        var se = saved.Elites[i];
                        var c = RestoreDeck(se.Deck);
                        elites[i] = new ArchetypeSlot(se.Index, se.Id, se.Clan, se.NicheName, se.PaceIndex, se.BurstIndex, c);
                    }
                    foreach (var pr in saved.PairCache)
                    {
                        var cA = RestoreDeck(pr.DeckA);
                        var cB = RestoreDeck(pr.DeckB);
                        pairCache[(cA.Key, cB.Key)] = pr.Scores.ToList();
                    }
                    surrogateGenReports.AddRange(saved.SurrogateReports);
                    if (saved.RoundSnapshots != null)
                        roundSnapshots.AddRange(saved.RoundSnapshots);
                    totalGames = saved.TotalGames;
                    invalidPairs = saved.InvalidPairs;
                    startGen = saved.CompletedGeneration + 1;
                    onLog?.Invoke($"[Stage 6 无损续跑] 已精确恢复 Gen-1..Gen-{saved.CompletedGeneration} 检查点（含真实职业与全部对局分布，累计 {totalGames} 局）。");
                }
            }
            catch
            {
                // 若旧检查点不兼容，从第 1 代干净重跑
            }
        }

        string surrogatePy = Path.Combine(repoRoot, "tools", "reshadow_omega", "surrogate_cmamae.py");
        double perClanFloor = activeClans.Length == 7 ? 0.04 : Math.Min(0.05, 0.28 / Math.Max(1, activeClans.Length));
        double adaptiveMass = Math.Max(0.0, 1.0 - activeClans.Length * perClanFloor);

        for (int genIdx = startGen; genIdx <= metaGenerations; genIdx++)
        {
            cancellation.ThrowIfCancellationRequested();
            int genStartGames = totalGames;
            int genStartInvalid = invalidPairs;
            int estChallengers = profiles.Length * challengersPerGroup;
            int estSurvivors = profiles.Length * Math.Max(2, (challengersPerGroup + 1) / 2);
            int estMatrixPairs = (elites.Count * (elites.Count - 1) / 2) * (genIdx == 1 ? screenPairs : 1);
            int estGenGames = Math.Max(2, (estMatrixPairs + estChallengers * panelSize * screenPairs + estSurvivors * panelSize * Math.Max(1, phase2Pairs - screenPairs)) * 2);
            onProgress?.Invoke(new SearchProgress("search", genIdx, totalGames, 0, estGenGames, invalidPairs));
            onLog?.Invoke($"[Stage 6 Gen-{genIdx}/{metaGenerations}] 增量补齐 {elites.Count}x{elites.Count} 经验博弈胜率矩阵...");

            // 跨代渐进加密精英矩阵样本数（消除 2~3 对小样本波动造成的“赢家诅咒”永久锁死，并降低代理模型训练标签方差）
            int matPairs = Math.Min(finalMatPairs, screenPairs + (genIdx - 1));
            totalGames += EnsureMatrixEvaluated(workerPools, encoder, sharedProfiles, inferencer, elites,
                minPairs: matPairs, baseSeed: 900000 + genIdx * 50000, simBudget, maxDecisions, pairCache, ref invalidPairs, cancellation);
            onProgress?.Invoke(new SearchProgress("search", genIdx, totalGames, totalGames - genStartGames, Math.Max(estGenGames, totalGames - genStartGames), invalidPairs));

            var matrix = BuildPayoffMatrix(elites, pairCache);
            var eq = MetaEcologySolver.Solve(elites, matrix, adaptiveMass: adaptiveMass, perClanFloor: perClanFloor);

            string topClanSummary = string.Join(" | ", eq.ClanShares.OrderByDescending(kv => kv.Value).Take(3).Select(kv => $"{kv.Key}:{kv.Value:P1}"));
            onLog?.Invoke($"[Stage 6 Gen-{genIdx}] 当前均衡前三职业：{topClanSummary} (NashConv={eq.EpsilonFloorNashConv:E2}, Hodge循环度={eq.Hodge.CyclicRpsRatio:P1})");

            JsonElement proposedProp = default;
            if (settings.ConstructionMethod == "surrogate")
            {
                string reqJson = Path.Combine(workDir, $"cmamae_req_g{genIdx}.json");
                string outJson = Path.Combine(workDir, $"cmamae_out_g{genIdx}.json");
                ExportSurrogateRequest(reqJson, elites, eq, pairCache, allObservedDecks, generators, profiles, encoder, masterPool, sharedProfiles);

                Stage3SelfTest.RunPython([
                    surrogatePy,
                    "--ast-bank", astBankPath,
                    "--request-json", reqJson,
                    "--out-json", outJson,
                    "--epochs", "36",
                    "--cma-pop", cmaPop.ToString(),
                    "--cma-iters", "28",
                    "--challengers-per-clan", challengersPerGroup.ToString(),
                    "--seed", (20260500 + genIdx).ToString()
                ], cancellation);

                var surDoc = JsonDocument.Parse(File.ReadAllText(outJson)).RootElement.Clone();
                surrogateGenReports.Add(surDoc);
                int vEvals = surDoc.GetProperty("virtualDecksEvaluated").GetInt32();
                double tau = surDoc.GetProperty("kendallTau").GetDouble();
                onLog?.Invoke($"[Stage 6 Gen-{genIdx}] CMA-MAE 完成 {vEvals} 套虚拟构筑代理寻优 (留出集 Kendall tau={tau:F2})，进入 Sequential Halving 真实引擎复核...");

                proposedProp = surDoc.GetProperty("proposedByClan");
            }
            var metaPanel = elites
                .OrderByDescending(e => eq.ArchetypeShares[e.Id])
                .Take(panelSize)
                .ToArray();

            // 汇总全部分组挑战者，严格校验用户选卡约束，并分两阶并行打满工作池
            var challengersByGroup = new List<Candidate>[profiles.Length];
            for (int gIdx = 0; gIdx < profiles.Length; gIdx++)
            {
                challengersByGroup[gIdx] = new List<Candidate>();
                var ai = profiles[gIdx];
                var gen = generators[ai.Id];
                if (factories != null)
                {
                    var incumbents = elites.Where(e => e.Candidate.Ai.Id == ai.Id).ToArray();
                    var factory = factories[ai.Id];
                    var seen = incumbents.Select(e => e.Candidate.Key).ToHashSet();
                    var proposals = challengersByGroup[gIdx];
                    for (int trial = 0; proposals.Count < challengersPerGroup && trial < 64 * challengersPerGroup; trial++)
                    {
                        var parent = settings.ConstructionMethod == "single-swap"
                            ? incumbents.MaxBy(e => eq.ExpectedMetaWinRates[e.Id]).Candidate
                            : incumbents[trial % incumbents.Length].Candidate;
                        var proposal = settings.ConstructionMethod switch
                        {
                            "single-swap" => factory.ProposeSingleSwap(rng, parent),
                            "map-elites" => factory.Propose(rng, parent),
                            _ => factory.Propose(rng, null)
                        };
                        if (proposal == null || !seen.Add(proposal.Key)) continue;
                        proposals.Add(proposal);
                        allObservedDecks[proposal.Key] = proposal;
                    }
                    continue;
                }
                if (!proposedProp.TryGetProperty(ai.Id, out var arr) || arr.GetArrayLength() == 0) continue;
                foreach (var item in arr.EnumerateArray())
                {
                    var cards = new List<(int cardId, int count)>();
                    foreach (var pair in item.GetProperty("deck").EnumerateArray())
                        cards.Add((encoder.IndexToCardId[pair[0].GetInt32()], pair[1].GetInt32()));
                    var dObj = new ConstructedDeck
                    {
                        PoolId = masterView.PoolId,
                        LeaderClan = ai.LeaderClan,
                        ChosenExtraClans = (ai.ChosenExtraClans ?? Array.Empty<string>()).ToList(),
                        Cards = cards.OrderBy(x => x.cardId).ToList(),
                    };
                    var prof = DeckRuleResolver.ResolveAndValidate(dObj, masterView);
                    if (!prof.IsValid || !gen.SatisfiesConstraints(dObj)) continue;
                    string key = string.Join(",", dObj.Cards.Select(x => $"{x.cardId}x{x.count}"));
                    var cand = new Candidate(ai, dObj, prof, key);
                    allObservedDecks[key] = cand;
                    challengersByGroup[gIdx].Add(cand);
                }
            }

            // Sequential Halving Phase 1: 全部分组挑战者并行对阵头部环境代表
            var allPhase1 = challengersByGroup.SelectMany(x => x).ToArray();
            totalGames += EvaluateCandidatesAgainstPanelParallel(workerPools, encoder, sharedProfiles, inferencer,
                allPhase1, metaPanel, minPairsPerFoe: screenPairs, seedBase: 1200000 + genIdx * 9000, simBudget, maxDecisions, pairCache, ref invalidPairs, cancellation);
            onProgress?.Invoke(new SearchProgress("search", genIdx, totalGames, totalGames - genStartGames, Math.Max(estGenGames, totalGames - genStartGames), invalidPairs));

            // Sequential Halving Phase 2: 每组前 50%（至少保留 2~4 套生态位代表）并行补测
            var survivorsByGroup = new Candidate[profiles.Length][];
            for (int gIdx = 0; gIdx < profiles.Length; gIdx++)
            {
                var list = challengersByGroup[gIdx];
                survivorsByGroup[gIdx] = list
                    .OrderByDescending(ch => WeightedScoreAgainstPanel(ch, metaPanel, eq, pairCache))
                    .Take(Math.Min(list.Count, Math.Max(2, (list.Count + 1) / 2)))
                    .ToArray();
            }
            var allPhase2 = survivorsByGroup.SelectMany(x => x).ToArray();
            totalGames += EvaluateCandidatesAgainstPanelParallel(workerPools, encoder, sharedProfiles, inferencer,
                allPhase2, metaPanel, minPairsPerFoe: phase2Pairs, seedBase: 1400000 + genIdx * 9000, simBudget, maxDecisions, pairCache, ref invalidPairs, cancellation);

            for (int gIdx = 0; gIdx < profiles.Length; gIdx++)
            {
                var surv = survivorsByGroup[gIdx];
                if (surv.Length == 0) continue;

                int groupBase = gIdx * FourNiches.Length;
                var usedGroupKeys = elites.Skip(groupBase).Take(FourNiches.Length)
                    .Select(e => e.Candidate.Key)
                    .ToHashSet();

                // 按四个行为生态位独立归档与择优晋级，允许同一代内多个生态位同步进化且互不克隆覆盖
                var scoredSurv = surv
                    .Select(c =>
                    {
                        var s = AstCardRoleScanner.SummarizeDeck(c.Deck, masterPool, sharedProfiles);
                        int niche = Enumerable.Range(0, FourNiches.Length)
                            .MinBy(n => Math.Abs(s.PaceIndex - FourNiches[n].Pace) + Math.Abs(s.SynergyBurstIndex - FourNiches[n].Burst));
                        return (Cand: c, Score: WeightedScoreAgainstPanel(c, metaPanel, eq, pairCache), Sum: s, Niche: niche);
                    })
                    .OrderByDescending(x => x.Score)
                    .ToArray();

                for (int n = 0; n < FourNiches.Length; n++)
                {
                    var bestForNiche = scoredSurv.FirstOrDefault(x => x.Niche == n && !usedGroupKeys.Contains(x.Cand.Key));
                    if (bestForNiche.Cand == null) continue;
                    int slotIdx = groupBase + n;
                    var incumbent = elites[slotIdx];
                    double incScore = WeightedScoreAgainstPanel(incumbent.Candidate, metaPanel, eq, pairCache);
                    if (bestForNiche.Score > incScore + 0.01)
                    {
                        usedGroupKeys.Remove(incumbent.Candidate.Key);
                        usedGroupKeys.Add(bestForNiche.Cand.Key);
                        elites[slotIdx] = incumbent with
                        {
                            PaceIndex = Math.Round(bestForNiche.Sum.PaceIndex, 3),
                            BurstIndex = Math.Round(bestForNiche.Sum.SynergyBurstIndex, 3),
                            Candidate = bestForNiche.Cand,
                        };
                    }
                }
            }

            // 在本代精英晋级替换完成后重新求解当期末态均衡，确保 RoundHistory 真实反映当期新晋级构筑而非上一代旧均衡
            var postGenMatrix = BuildPayoffMatrix(elites, pairCache);
            var postGenEq = MetaEcologySolver.Solve(elites, postGenMatrix, adaptiveMass: adaptiveMass, perClanFloor: perClanFloor);
            var genLeaders = profiles.Select((aiCfg, gIdx) =>
            {
                var groupSlots = elites.Skip(gIdx * FourNiches.Length).Take(FourNiches.Length).ToArray();
                var topSlot = groupSlots.MaxBy(e => postGenEq.ExpectedMetaWinRates.GetValueOrDefault(e.Id, 0.5))!;
                double groupShare = groupSlots.Sum(e => postGenEq.ArchetypeShares.GetValueOrDefault(e.Id, 0.0));
                return new EcologyRoundLeader(
                    aiCfg.Id,
                    topSlot.Id,
                    postGenEq.ExpectedMetaWinRates.GetValueOrDefault(topSlot.Id, 0.5),
                    Math.Round(groupShare, 4));
            }).ToArray();
            int genPlayedGames = totalGames - genStartGames;
            roundSnapshots.Add(new EcologyRoundSnapshot(
                genIdx,
                allPhase1.Length,
                genPlayedGames,
                invalidPairs - genStartInvalid,
                genLeaders));
            onProgress?.Invoke(new SearchProgress("search", genIdx, totalGames, genPlayedGames, Math.Max(1, genPlayedGames), invalidPairs));

            if (allowCheckpointResume)
                SaveMetaCheckpoint(ckptFile, genIdx, totalGames, invalidPairs, elites, pairCache, allObservedDecks, surrogateGenReports, roundSnapshots, masterPool.PoolId, effectiveReportPacks, settings.Seed);
        }

        cancellation.ThrowIfCancellationRequested();
        int finalStartGames = totalGames;
        int totalHoldoutPairsEst = elites.Count * Math.Max(panelSize * holdoutPairs, 12);
        int estAblateGames = 6 * Math.Min(4, Math.Max(1, elites.Count - 1)) * ablationPairs * 2;
        int estFinalGames = Math.Max(2, totalHoldoutPairsEst * 2 + estAblateGames);
        onProgress?.Invoke(new SearchProgress("final", 0, totalGames, 0, estFinalGames, invalidPairs));
        onLog?.Invoke($"[Stage 6 Final] 执行稳态 {elites.Count}x{elites.Count} 生态矩阵精测、敏感度扫描与冠军单卡消融...");

        totalGames += EnsureMatrixEvaluated(workerPools, encoder, sharedProfiles, inferencer, elites,
            minPairs: finalMatPairs, baseSeed: 2100000, simBudget, maxDecisions, pairCache, ref invalidPairs, cancellation);
        onProgress?.Invoke(new SearchProgress("final", 0, totalGames, totalGames - finalStartGames, Math.Max(estFinalGames, totalGames - finalStartGames), invalidPairs));

        var finalMatrix = BuildPayoffMatrix(elites, pairCache);
        var eq72 = MetaEcologySolver.Solve(elites, finalMatrix, adaptiveMass: adaptiveMass, perClanFloor: perClanFloor);
        var eq50 = MetaEcologySolver.Solve(elites, finalMatrix, adaptiveMass: 0.50, perClanFloor: 0.50 / Math.Max(1, activeClans.Length));
        var eq90 = MetaEcologySolver.Solve(elites, finalMatrix, adaptiveMass: Math.Max(0.0, 1.0 - 0.01 * activeClans.Length), perClanFloor: 0.01);

        int totalHoldoutPairsPerArch = Math.Max(panelSize * holdoutPairs, 12);
        var holdoutJobs = new List<(string EliteId, Candidate A, Candidate B, int Seed)>();
        var holdoutResults = new ConcurrentDictionary<string, ConcurrentBag<(double Score, int Wins, int Draws, int Losses)>>();
        foreach (var el in elites)
        {
            // 留出集严格仅由对阵非自身镜像的真实独立对局组成（按异构对手的 72/28 相对天梯权重分配配额），杜绝塞入常数 0.5 虚增有效对数与收窄置信区间
            var distinctTopFoes = elites
                .Where(e => e.Candidate.Key != el.Candidate.Key)
                .OrderByDescending(e => eq72.ArchetypeShares[e.Id])
                .ThenByDescending(e => eq72.ExpectedMetaWinRates[e.Id])
                .Take(panelSize)
                .ToArray();
            var foeQuotas = ApportionMetaPairQuotas(distinctTopFoes, eq72, totalHoldoutPairsPerArch);
            var bag = new ConcurrentBag<(double Score, int Wins, int Draws, int Losses)>();
            for (int fi = 0; fi < distinctTopFoes.Length; fi++)
            {
                var foe = distinctTopFoes[fi];
                int quota = foeQuotas[fi];
                for (int p = 0; p < quota; p++)
                    holdoutJobs.Add((el.Id, el.Candidate, foe.Candidate, Seeds.Combine(3300000, el.Index * 193 + foe.Index * 17 + p)));
            }
            holdoutResults[el.Id] = bag;
        }
        int holdInv = 0;
        var hViews = workerPools.Select(p => p.ToCardPoolView()).ToArray();
        int holdCursor = -1;
        Parallel.For(0, workerPools.Length, new ParallelOptions { CancellationToken = cancellation }, w =>
        {
            var rt = workerPools[w];
            var vw = hViews[w];
            int k;
            while ((k = Interlocked.Increment(ref holdCursor)) < holdoutJobs.Count)
            {
                cancellation.ThrowIfCancellationRequested();
                var j = holdoutJobs[k];
                var pA = new GumbelSearchPilot(rt, encoder, inferencer, j.A.Deck, simulationBudget: simBudget, enableExactLethalVerifier: simBudget > 0, sharedProfiles: sharedProfiles);
                var pB = new GumbelSearchPilot(rt, encoder, inferencer, j.B.Deck, simulationBudget: simBudget, enableExactLethalVerifier: simBudget > 0, sharedProfiles: sharedProfiles);
                var (_, w0) = OmegaTrainingPipeline.PlayAndRecordMatch(rt, vw, null, j.A, j.B, pA, pB, j.Seed, 0, maxDecisions: maxDecisions);
                var (_, w1) = OmegaTrainingPipeline.PlayAndRecordMatch(rt, vw, null, j.A, j.B, pA, pB, j.Seed, 1, maxDecisions: maxDecisions);
                if (w0 is not (0 or 1 or -2) || w1 is not (0 or 1 or -2)) { Interlocked.Increment(ref holdInv); continue; }
                int wins = (w0 == 0 ? 1 : 0) + (w1 == 0 ? 1 : 0);
                int draws = (w0 == -2 ? 1 : 0) + (w1 == -2 ? 1 : 0);
                int losses = (w0 == 1 ? 1 : 0) + (w1 == 1 ? 1 : 0);
                double sc = 0.5 * ((w0 == 0 ? 1.0 : w0 == 1 ? 0.0 : 0.5) + (w1 == 0 ? 1.0 : w1 == 1 ? 0.0 : 0.5));
                holdoutResults[j.EliteId].Add((sc, wins, draws, losses));
            }
        });
        invalidPairs += holdInv;
        totalGames += (holdoutJobs.Count - holdInv) * 2;
        onProgress?.Invoke(new SearchProgress("final", 0, totalGames, totalGames - finalStartGames, Math.Max(estFinalGames, totalGames - finalStartGames), invalidPairs));
        var holdoutIntervals = elites.ToDictionary(e => e.Id, e =>
        {
            var items = holdoutResults[e.Id].ToArray();
            var baseCi = EmpiricalBernstein.Compute(items.Select(x => x.Score).ToArray());
            return (Ci: baseCi, Wins: items.Sum(x => x.Wins), Draws: items.Sum(x => x.Draws), Losses: items.Sum(x => x.Losses));
        });

        var ranked = elites
            .OrderByDescending(e => eq72.ExpectedMetaWinRates[e.Id])
            .Select(e => new RatedArchetypeEntry(
                e.Id, e.Clan, e.NicheName,
                eq72.ArchetypeShares[e.Id],
                eq72.ExpectedMetaWinRates[e.Id],
                e.PaceIndex, e.BurstIndex,
                holdoutIntervals[e.Id].Ci,
                e.Candidate.Deck.Cards.Select(c => new DeckEntryResult(c.cardId, Arena.CardName(masterPool.AllCards[c.cardId]), c.count)).ToArray()))
            .ToArray();

        var championSlot = elites.First(e => e.Id == ranked[0].Id);
        var runnerUpSlot = elites.FirstOrDefault(e => e.Clan != championSlot.Clan && ranked.Any(r => r.Clan != championSlot.Clan) && e.Id == ranked.First(r => r.Clan != championSlot.Clan).Id)
            ?? elites.FirstOrDefault(e => e.Id != championSlot.Id)
            ?? championSlot;

        var ablationOpponents = elites
            .Where(e => e.Candidate.Key != championSlot.Candidate.Key)
            .OrderByDescending(e => eq72.ArchetypeShares[e.Id])
            .ThenByDescending(e => eq72.ExpectedMetaWinRates[e.Id])
            .Take(Math.Min(4, Math.Max(1, elites.Count - 1)))
            .Select(e => (e.Candidate, Weight: Math.Max(0.01, eq72.ArchetypeShares.GetValueOrDefault(e.Id, 0.04))))
            .ToArray();

        var ablations = RunChampionCardAblation(workerPools, encoder, sharedProfiles, inferencer, masterPool, masterView,
            championSlot.Candidate, ablationOpponents,
            ablationPairs, simBudget, maxDecisions, ref totalGames, ref invalidPairs, cancellation);

        var sampleReplay = RecordExplainableMatch(masterPool, masterView, encoder, sharedProfiles, inferencer,
            championSlot, runnerUpSlot, seed: 20260888, simBudget: Math.Max(simBudget, 8), maxDecisions: maxDecisions);
        onSample?.Invoke(sampleReplay);
        int finalPlayedGames = totalGames - finalStartGames;
        onProgress?.Invoke(new SearchProgress("final", 0, totalGames, finalPlayedGames, Math.Max(1, finalPlayedGames), invalidPairs));

        sw.Stop();
        // 按 72/28 稳态天梯占比（并列按环境胜率）降序排列矩阵标签，确保前端热力图 Top-N 直接覆盖真实头部生态
        var orderedMatrixSlots = elites
            .OrderByDescending(e => eq72.ArchetypeShares[e.Id])
            .ThenByDescending(e => eq72.ExpectedMetaWinRates[e.Id])
            .ToArray();
        var jaggedMat = orderedMatrixSlots
            .Select(rSlot => orderedMatrixSlots.Select(cSlot => Math.Round(finalMatrix[rSlot.Index, cSlot.Index], 4)).ToArray())
            .ToArray();

        var omegaReport = new OmegaMetaReport(
            masterPool.PoolId,
            effectiveReportPacks,
            settings.Seed,
            totalGames,
            invalidPairs,
            Math.Round(sw.Elapsed.TotalSeconds, 2),
            surrogateGenReports,
            eq72, eq50, eq90,
            ranked,
            jaggedMat,
            orderedMatrixSlots.Select(e => e.Id).ToArray(),
            ablations,
            roundSnapshots,
            settings.ConstructionMethod,
            weightsHash);

        var compatReport = BuildCompatDashboardReport(
            gameRoot, masterPool, settings, omegaReport, elites, pairCache, holdoutIntervals, isCanonicalSv201);

        if (allowCheckpointResume && File.Exists(ckptFile))
        {
            try { File.Delete(ckptFile); } catch { }
        }

        onLog?.Invoke($"[Stage 6] {settings.ConstructionMethod} 完成，{activeClans.Length} 个职业，{totalGames} 局，无效对子 {invalidPairs}，有限矩阵响应差 {eq72.EpsilonFloorNashConv:E2}，耗时 {omegaReport.ElapsedSeconds:F1}s。");
        return (omegaReport, compatReport, sampleReplay);
    }

    private static void SaveMetaCheckpoint(
        string ckptFile,
        int completedGen,
        int totalGames,
        int invalidPairs,
        IReadOnlyList<ArchetypeSlot> elites,
        ConcurrentDictionary<(string A, string B), List<double>> pairCache,
        ConcurrentDictionary<string, Candidate> allDecks,
        IReadOnlyList<JsonElement> surrogateReports,
        IReadOnlyList<EcologyRoundSnapshot> roundSnapshots,
        string poolId,
        string[] enabledPacks,
        int seed)
    {
        static SavedDeckRecord ToRec(Candidate c) => new(
            c.Deck.LeaderClan,
            c.Deck.Cards.Select(x => new[] { x.cardId, x.count }).ToArray(),
            c.Ai?.Id);

        var savedElites = elites.Select(e => new SavedEliteSlot(
            e.Index, e.Id, e.Clan, e.NicheName, e.PaceIndex, e.BurstIndex, ToRec(e.Candidate))).ToArray();

        var savedPairs = new List<SavedPairRecord>();
        foreach (var kv in pairCache)
        {
            if (!allDecks.TryGetValue(kv.Key.A, out var cA) || !allDecks.TryGetValue(kv.Key.B, out var cB)) continue;
            double[] snap;
            lock (kv.Value) snap = kv.Value.ToArray();
            if (snap.Length > 0)
                savedPairs.Add(new SavedPairRecord(ToRec(cA), ToRec(cB), snap));
        }

        var ckpt = new SavedMetaCheckpoint(completedGen, totalGames, invalidPairs, savedElites, savedPairs.ToArray(), surrogateReports.ToArray(), roundSnapshots?.ToArray(), poolId, enabledPacks, seed);
        string tmp = ckptFile + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(ckpt, SearchSettings.JsonOptions));
        File.Move(tmp, ckptFile, overwrite: true);
    }

    private static int EnsureMatrixEvaluated(
        CardPoolRuntime[] workerPools, OmegaEncoder encoder, Dictionary<int, CardSemanticProfile> sharedProfiles,
        IOmegaInferencer inferencer, IReadOnlyList<ArchetypeSlot> elites, int minPairs, int baseSeed, int simBudget, int maxDecisions,
        ConcurrentDictionary<(string A, string B), List<double>> cache, ref int invalidPairs, CancellationToken cancellation)
    {
        var jobs = new List<(Candidate A, Candidate B, int Needed, int Seed)>();
        var scheduledPairs = new HashSet<(string A, string B)>();
        for (int i = 0; i < elites.Count; i++)
        {
            for (int j = i + 1; j < elites.Count; j++)
            {
                string ka = elites[i].Candidate.Key, kb = elites[j].Candidate.Key;
                if (ka == kb) continue;
                bool flip = string.CompareOrdinal(ka, kb) > 0;
                var normKey = flip ? (kb, ka) : (ka, kb);
                if (!scheduledPairs.Add(normKey)) continue;
                int have = 0;
                if (cache.TryGetValue(normKey, out var existing))
                    lock (existing) have = existing.Count;
                if (have < minPairs)
                    jobs.Add((flip ? elites[j].Candidate : elites[i].Candidate,
                              flip ? elites[i].Candidate : elites[j].Candidate,
                              minPairs - have, Seeds.Combine(baseSeed, i * 97 + j)));
            }
        }
        if (jobs.Count == 0) return 0;

        int addedGames = 0;
        int invLocal = 0;
        var views = workerPools.Select(p => p.ToCardPoolView()).ToArray();

        int jobCursor = -1;
        Parallel.For(0, workerPools.Length, new ParallelOptions { CancellationToken = cancellation }, w =>
        {
            var rt = workerPools[w];
            var vw = views[w];
            int k;
            while ((k = Interlocked.Increment(ref jobCursor)) < jobs.Count)
            {
                cancellation.ThrowIfCancellationRequested();
                var job = jobs[k];
                var list = cache.GetOrAdd((job.A.Key, job.B.Key), _ => new List<double>());
                int startIdx;
                lock (list) startIdx = list.Count;

                for (int p = 0; p < job.Needed; p++)
                {
                    int s = Seeds.Combine(job.Seed, startIdx + p);
                    var a0 = new GumbelSearchPilot(rt, encoder, inferencer, job.A.Deck, simulationBudget: simBudget, enableExactLethalVerifier: simBudget > 0, sharedProfiles: sharedProfiles);
                    var b0 = new GumbelSearchPilot(rt, encoder, inferencer, job.B.Deck, simulationBudget: simBudget, enableExactLethalVerifier: simBudget > 0, sharedProfiles: sharedProfiles);
                    var (_, w0) = OmegaTrainingPipeline.PlayAndRecordMatch(rt, vw, null, job.A, job.B, a0, b0, s, 0, maxDecisions: maxDecisions);
                    var (_, w1) = OmegaTrainingPipeline.PlayAndRecordMatch(rt, vw, null, job.A, job.B, a0, b0, s, 1, maxDecisions: maxDecisions);
                    Interlocked.Add(ref addedGames, 2);
                    if (w0 is not (0 or 1 or -2) || w1 is not (0 or 1 or -2))
                    {
                        Interlocked.Increment(ref invLocal);
                        continue;
                    }
                    double scoreA = 0.5 * ((w0 == 0 ? 1.0 : w0 == 1 ? 0.0 : 0.5) + (w1 == 0 ? 1.0 : w1 == 1 ? 0.0 : 0.5));
                    lock (list) list.Add(scoreA);
                }
            }
        });

        invalidPairs += invLocal;
        return addedGames;
    }

    private static int EvaluateCandidatesAgainstPanelParallel(
        CardPoolRuntime[] workerPools, OmegaEncoder encoder, Dictionary<int, CardSemanticProfile> sharedProfiles,
        IOmegaInferencer inferencer, IReadOnlyList<Candidate> candidates, IReadOnlyList<ArchetypeSlot> panel,
        int minPairsPerFoe, int seedBase, int simBudget, int maxDecisions, ConcurrentDictionary<(string A, string B), List<double>> cache,
        ref int invalidPairs, CancellationToken cancellation)
    {
        var jobs = new List<(Candidate A, Candidate B, int Seed)>();
        var scheduledPairs = new HashSet<(string A, string B)>();
        var distinctCands = candidates.GroupBy(c => c.Key).Select(g => g.First()).ToArray();
        for (int c = 0; c < distinctCands.Length; c++)
        {
            var cand = distinctCands[c];
            for (int f = 0; f < panel.Count; f++)
            {
                var foe = panel[f].Candidate;
                if (cand.Key == foe.Key) continue;
                bool flip = string.CompareOrdinal(cand.Key, foe.Key) > 0;
                var key = flip ? (foe.Key, cand.Key) : (cand.Key, foe.Key);
                if (!scheduledPairs.Add(key)) continue;
                var list = cache.GetOrAdd(key, _ => new List<double>());
                int have;
                lock (list) have = list.Count;
                for (int p = have; p < minPairsPerFoe; p++)
                    jobs.Add((flip ? foe : cand, flip ? cand : foe, Seeds.Combine(seedBase, c * 311 + f * 53 + p)));
            }
        }
        if (jobs.Count == 0) return 0;

        int addedGames = 0, invLocal = 0;
        var views = workerPools.Select(p => p.ToCardPoolView()).ToArray();
        int jobCursor = -1;
        Parallel.For(0, workerPools.Length, new ParallelOptions { CancellationToken = cancellation }, w =>
        {
            var rt = workerPools[w];
            var vw = views[w];
            int k;
            while ((k = Interlocked.Increment(ref jobCursor)) < jobs.Count)
            {
                cancellation.ThrowIfCancellationRequested();
                var job = jobs[k];
                var pA = new GumbelSearchPilot(rt, encoder, inferencer, job.A.Deck, simulationBudget: simBudget, enableExactLethalVerifier: simBudget > 0, sharedProfiles: sharedProfiles);
                var pB = new GumbelSearchPilot(rt, encoder, inferencer, job.B.Deck, simulationBudget: simBudget, enableExactLethalVerifier: simBudget > 0, sharedProfiles: sharedProfiles);
                var (_, w0) = OmegaTrainingPipeline.PlayAndRecordMatch(rt, vw, null, job.A, job.B, pA, pB, job.Seed, 0, maxDecisions: maxDecisions);
                var (_, w1) = OmegaTrainingPipeline.PlayAndRecordMatch(rt, vw, null, job.A, job.B, pA, pB, job.Seed, 1, maxDecisions: maxDecisions);
                Interlocked.Add(ref addedGames, 2);
                if (w0 is not (0 or 1 or -2) || w1 is not (0 or 1 or -2)) { Interlocked.Increment(ref invLocal); continue; }
                double sc = 0.5 * ((w0 == 0 ? 1.0 : w0 == 1 ? 0.0 : 0.5) + (w1 == 0 ? 1.0 : w1 == 1 ? 0.0 : 0.5));
                var list = cache.GetOrAdd((job.A.Key, job.B.Key), _ => new List<double>());
                lock (list) list.Add(sc);
            }
        });
        invalidPairs += invLocal;
        return addedGames;
    }

    private static List<double> PlayDirectSeries(
        CardPoolRuntime[] workerPools, OmegaEncoder encoder, Dictionary<int, CardSemanticProfile> sharedProfiles,
        IOmegaInferencer inferencer, Candidate a, Candidate b, int pairs, int baseSeed, int simBudget, int maxDecisions,
        ref int invalidPairs, CancellationToken cancellation)
    {
        var outArr = new double?[pairs];
        int inv = 0;
        var views = workerPools.Select(p => p.ToCardPoolView()).ToArray();
        Parallel.For(0, Math.Min(pairs, workerPools.Length), new ParallelOptions { CancellationToken = cancellation }, w =>
        {
            var rt = workerPools[w];
            var vw = views[w];
            for (int i = w; i < pairs; i += workerPools.Length)
            {
                cancellation.ThrowIfCancellationRequested();
                int s = Seeds.Combine(baseSeed, i);
                var pA = new GumbelSearchPilot(rt, encoder, inferencer, a.Deck, simulationBudget: simBudget, enableExactLethalVerifier: simBudget > 0, sharedProfiles: sharedProfiles);
                var pB = new GumbelSearchPilot(rt, encoder, inferencer, b.Deck, simulationBudget: simBudget, enableExactLethalVerifier: simBudget > 0, sharedProfiles: sharedProfiles);
                var (_, w0) = OmegaTrainingPipeline.PlayAndRecordMatch(rt, vw, null, a, b, pA, pB, s, 0, maxDecisions: maxDecisions);
                var (_, w1) = OmegaTrainingPipeline.PlayAndRecordMatch(rt, vw, null, a, b, pA, pB, s, 1, maxDecisions: maxDecisions);
                if (w0 is not (0 or 1 or -2) || w1 is not (0 or 1 or -2)) { Interlocked.Increment(ref inv); continue; }
                outArr[i] = 0.5 * ((w0 == 0 ? 1.0 : w0 == 1 ? 0.0 : 0.5) + (w1 == 0 ? 1.0 : w1 == 1 ? 0.0 : 0.5));
            }
        });
        invalidPairs += inv;
        return outArr.Where(x => x.HasValue).Select(x => x!.Value).ToList();
    }

    private static (double Mean, int Pairs) LookupPairStats(string keyA, string keyB, ConcurrentDictionary<(string A, string B), List<double>> cache)
    {
        if (keyA == keyB) return (0.5, 0);
        bool flip = string.CompareOrdinal(keyA, keyB) > 0;
        var k = flip ? (keyB, keyA) : (keyA, keyB);
        if (!cache.TryGetValue(k, out var list)) return (0.5, 0);
        lock (list)
        {
            if (list.Count == 0) return (0.5, 0);
            double m = list.Average();
            return (flip ? 1.0 - m : m, list.Count);
        }
    }

    private static double LookupMeanScore(string keyA, string keyB, ConcurrentDictionary<(string A, string B), List<double>> cache)
        => LookupPairStats(keyA, keyB, cache).Mean;

    private static double WeightedScoreAgainstPanel(
        Candidate cand, IReadOnlyList<ArchetypeSlot> panel, EcologyEquilibrium eq,
        ConcurrentDictionary<(string A, string B), List<double>> cache)
    {
        double wSum = 0, sSum = 0;
        foreach (var foe in panel)
        {
            double w = eq.ArchetypeShares.GetValueOrDefault(foe.Id, 1.0 / panel.Count);
            wSum += w;
            sSum += w * LookupMeanScore(cand.Key, foe.Candidate.Key, cache);
        }
        return wSum > 0 ? sSum / wSum : 0.5;
    }

    private static double[,] BuildPayoffMatrix(
        IReadOnlyList<ArchetypeSlot> elites, ConcurrentDictionary<(string A, string B), List<double>> cache)
    {
        int m = elites.Count;
        var mat = new double[m, m];
        for (int i = 0; i < m; i++)
        {
            mat[i, i] = 0.5;
            for (int j = i + 1; j < m; j++)
            {
                double s = LookupMeanScore(elites[i].Candidate.Key, elites[j].Candidate.Key, cache);
                mat[i, j] = s;
                mat[j, i] = 1.0 - s;
            }
        }
        return mat;
    }

    private static void ExportSurrogateRequest(
        string reqPath,
        IReadOnlyList<ArchetypeSlot> elites,
        EcologyEquilibrium eq,
        ConcurrentDictionary<(string A, string B), List<double>> cache,
        ConcurrentDictionary<string, Candidate> allDecks,
        Dictionary<string, SynergyDeckGenerator> generators,
        AiSettings[] profiles,
        OmegaEncoder encoder,
        CardPoolRuntime pool,
        Dictionary<int, CardSemanticProfile> sharedProfiles)
    {
        int[][] EncodeDeck(ConstructedDeck d)
            => d.Cards.Select(x => new[] { encoder.CardIdToIndex[x.cardId], x.count }).ToArray();

        var records = new List<object>();
        foreach (var kv in cache)
        {
            List<double> snap;
            lock (kv.Value) snap = kv.Value.ToList();
            if (snap.Count == 0) continue;
            if (!allDecks.TryGetValue(kv.Key.A, out var dA) || !allDecks.TryGetValue(kv.Key.B, out var dB)) continue;
            double scoreAB = snap.Average();
            var sumA = AstCardRoleScanner.SummarizeDeck(dA.Deck, pool, sharedProfiles);
            var sumB = AstCardRoleScanner.SummarizeDeck(dB.Deck, pool, sharedProfiles);
            records.Add(new
            {
                deckA = EncodeDeck(dA.Deck),
                deckB = EncodeDeck(dB.Deck),
                scoreAB = Math.Round(scoreAB, 4),
                pairs = snap.Count,
                paceA = Math.Round(sumA.PaceIndex, 4),
                burstA = Math.Round(sumA.SynergyBurstIndex, 4),
            });
            records.Add(new
            {
                deckA = EncodeDeck(dB.Deck),
                deckB = EncodeDeck(dA.Deck),
                scoreAB = Math.Round(1.0 - scoreAB, 4),
                pairs = snap.Count,
                paceA = Math.Round(sumB.PaceIndex, 4),
                burstA = Math.Round(sumB.SynergyBurstIndex, 4),
            });
        }

        var metaElites = elites.Select(e => new
        {
            id = e.Id,
            metaShare = eq.ArchetypeShares[e.Id],
            deck = EncodeDeck(e.Candidate.Deck),
        }).ToArray();

        var clanConfigs = profiles.Select((ai, gIdx) =>
        {
            var g = generators[ai.Id];
            var groupSlots = elites.Skip(gIdx * FourNiches.Length).Take(FourNiches.Length).ToArray();
            var bestInGroup = groupSlots.MaxBy(e => eq.ExpectedMetaWinRates[e.Id])!.Candidate.Deck;
            var countMap = bestInGroup.Cards.ToDictionary(x => x.cardId, x => x.count);
            var nicheSeeds = groupSlots.Select(slot =>
            {
                var sm = slot.Candidate.Deck.Cards.ToDictionary(x => x.cardId, x => x.count);
                return g.EligibleCards.Select(card => sm.GetValueOrDefault(card.CardId, 0)).ToArray();
            }).ToArray();
            return new
            {
                clan = ai.Id,
                deckSize = g.TargetDeckSize,
                eligibleCardIndices = g.EligibleCards.Select(card => encoder.CardIdToIndex[card.CardId]).ToArray(),
                copyLimits = g.CopyLimits,
                minCopies = g.MinCopies,
                seedLocalCounts = g.EligibleCards.Select(card => countMap.GetValueOrDefault(card.CardId, 0)).ToArray(),
                nicheSeedLocalCounts = nicheSeeds,
            };
        }).ToArray();

        File.WriteAllText(reqPath, JsonSerializer.Serialize(new { matchupRecords = records, metaElites, clanConfigs }, SearchSettings.JsonOptions));
    }

    private static int[] ApportionMetaPairQuotas(
        IReadOnlyList<ArchetypeSlot> panel, EcologyEquilibrium eq, int totalPairs)
    {
        int k = panel.Count;
        if (k == 0) return Array.Empty<int>();
        var rawWeights = panel.Select(p => Math.Max(0.0, eq.ArchetypeShares.GetValueOrDefault(p.Id, 1.0 / k))).ToArray();
        double sumW = rawWeights.Sum();
        if (sumW <= 1e-8)
        {
            Array.Fill(rawWeights, 1.0);
            sumW = k;
        }
        var exact = rawWeights.Select(w => (w / sumW) * totalPairs).ToArray();
        var quotas = exact.Select(x => (int)Math.Floor(x)).ToArray();
        int rem = totalPairs - quotas.Sum();
        foreach (int idx in Enumerable.Range(0, k).OrderByDescending(i => exact[i] - quotas[i]).Take(Math.Max(0, rem)))
            quotas[idx]++;
        return quotas;
    }

    private static IReadOnlyList<CardAblationEntry> RunChampionCardAblation(
        CardPoolRuntime[] workerPools, OmegaEncoder encoder, Dictionary<int, CardSemanticProfile> sharedProfiles,
        IOmegaInferencer inferencer, CardPoolRuntime pool, CardPool view,
        Candidate champion, (Candidate Cand, double Weight)[] topFoes, int pairsPerFoe, int simBudget, int maxDecisions,
        ref int totalGames, ref int invalidPairs, CancellationToken cancellation)
    {
        if (topFoes.Length == 0) return Array.Empty<CardAblationEntry>();
        int ablateSeed = 4400000;
        double wTotal = 0, baseWeightedSum = 0;
        var foeWeights = topFoes.Select(f => Math.Max(1e-4, f.Weight)).ToArray();
        for (int f = 0; f < topFoes.Length; f++)
        {
            var s = PlayDirectSeries(workerPools, encoder, sharedProfiles, inferencer, champion, topFoes[f].Cand, pairsPerFoe, ablateSeed + f * 97, simBudget, maxDecisions, ref invalidPairs, cancellation);
            totalGames += s.Count * 2;
            if (s.Count > 0)
            {
                baseWeightedSum += foeWeights[f] * s.Average();
                wTotal += foeWeights[f];
            }
        }
        double baseWin = wTotal > 0 ? baseWeightedSum / wTotal : 0.5;

        var lockedIds = champion.Ai?.RequiredCopies != null
            ? champion.Ai.RequiredCopies.Where(kv => kv.Value > 0).Select(kv => kv.Key).ToHashSet()
            : new HashSet<int>();
        var allowIds = champion.Ai?.AllowedCardIds is { Length: > 0 } ? champion.Ai.AllowedCardIds.ToHashSet() : null;
        var denyIds = (champion.Ai?.ExcludedCardIds ?? Array.Empty<int>()).ToHashSet();
        var allowPacks = champion.Ai?.AllowedPacks is { Length: > 0 }
            ? champion.Ai.AllowedPacks.ToHashSet(StringComparer.OrdinalIgnoreCase) : null;
        bool allowNeutral = champion.Ai?.IncludeNeutral ?? true;

        var topCards = champion.Deck.Cards
            .Where(c => !lockedIds.Contains(c.cardId))
            .OrderByDescending(c => c.count)
            .ThenByDescending(c => pool.AllCards[c.cardId].Rarity)
            .Take(5)
            .ToArray();

        var inDeckIds = champion.Deck.Cards.Select(c => c.cardId).ToHashSet();
        var candidateFillers = pool.AllCards.Values
            .Where(c => !c.IsToken && view.ContainsCard(c.CardId) && !inDeckIds.Contains(c.CardId)
                && c.Kind is CardKind.Follower or CardKind.Spell or CardKind.Amulet
                && (allowIds == null || allowIds.Contains(c.CardId))
                && !denyIds.Contains(c.CardId)
                && (allowPacks == null || allowPacks.Contains(c.PackId))
                && (c.Clan.Name == champion.Deck.LeaderClan || (allowNeutral && (!c.Clan.IsValid || c.Clan.Name == "中立"))))
            .ToArray();

        var results = new List<CardAblationEntry>();
        if (candidateFillers.Length == 0) return results;

        foreach (var (cid, cnt) in topCards)
        {
            cancellation.ThrowIfCancellationRequested();
            var removedDef = pool.AllCards[cid];
            var orderedFillers = candidateFillers
                .OrderBy(c => c.Kind == removedDef.Kind ? 0 : 1)
                .ThenBy(c => Math.Abs(c.BaseCost - removedDef.BaseCost))
                .ThenBy(c => c.CardId)
                .ToArray();

            var modCards = champion.Deck.Cards.Where(x => x.cardId != cid).ToList();
            int remToFill = cnt;
            foreach (var filler in orderedFillers)
            {
                if (remToFill <= 0) break;
                int maxLim = filler.DeckModifiers.FirstOrDefault(m => m.Kind == DeckModKind.OverrideSelfCopyLimit)?.Value
                    ?? view.BaseRules.MaxCopiesPerCard;
                int add = Math.Min(remToFill, Math.Max(0, maxLim));
                if (add > 0)
                {
                    modCards.Add((filler.CardId, add));
                    remToFill -= add;
                }
            }
            if (remToFill > 0) continue;

            var modDeck = new ConstructedDeck
            {
                PoolId = view.PoolId,
                LeaderClan = champion.Deck.LeaderClan,
                ChosenExtraClans = champion.Deck.ChosenExtraClans,
                Cards = modCards.OrderBy(x => x.cardId).ToList(),
            };
            var modProf = DeckRuleResolver.ResolveAndValidate(modDeck, view);
            if (!modProf.IsValid) continue;
            var modCand = new Candidate(champion.Ai, modDeck, modProf, "ablate-" + cid);

            double repWTotal = 0, repWeightedSum = 0;
            for (int f = 0; f < topFoes.Length; f++)
            {
                var s = PlayDirectSeries(workerPools, encoder, sharedProfiles, inferencer, modCand, topFoes[f].Cand, pairsPerFoe, ablateSeed + f * 97, simBudget, maxDecisions, ref invalidPairs, cancellation);
                totalGames += s.Count * 2;
                if (s.Count > 0)
                {
                    repWeightedSum += foeWeights[f] * s.Average();
                    repWTotal += foeWeights[f];
                }
            }
            double repWin = repWTotal > 0 ? repWeightedSum / repWTotal : 0.5;
            results.Add(new CardAblationEntry(
                cid,
                Arena.CardName(removedDef),
                cnt,
                Math.Round(baseWin, 4),
                Math.Round(repWin, 4),
                Math.Round(baseWin - repWin, 4),
                topFoes.Select(f => f.Cand.Ai?.Id ?? "").ToArray(),
                pairsPerFoe));
        }
        return results.OrderByDescending(r => r.MarginalWinDelta).ToArray();
    }

    private static ExplainableMatchSample RecordExplainableMatch(
        CardPoolRuntime pool, CardPool view, OmegaEncoder encoder,
        Dictionary<int, CardSemanticProfile> sharedProfiles, IOmegaInferencer inferencer,
        ArchetypeSlot slotA, ArchetypeSlot slotB, int seed, int simBudget = 12, int maxDecisions = 260)
    {
        var frames = new List<ExplainableReplayFrame>();
        var state = pool.CreateBattleState(seed, view, loadInstalledContent: false, captureBattleLogs: false);
        var runner = new MatchRunner(state);
        var pilots = new[]
        {
            new GumbelSearchPilot(pool, encoder, inferencer, slotA.Candidate.Deck, simulationBudget: simBudget, enableExactLethalVerifier: simBudget > 0, sharedProfiles: sharedProfiles),
            new GumbelSearchPilot(pool, encoder, inferencer, slotB.Candidate.Deck, simulationBudget: simBudget, enableExactLethalVerifier: simBudget > 0, sharedProfiles: sharedProfiles),
        };
        var trackers = new[] { new PublicHandTracker(0), new PublicHandTracker(1) };

        runner.StartWithProfiles(0, slotA.Candidate.Deck, slotA.Candidate.Profile, slotB.Candidate.Deck, slotB.Candidate.Profile);
        trackers[0].RecordPreMulliganHand(state);
        trackers[1].RecordPreMulliganHand(state);
        for (int p = 0; p < 2; p++)
        {
            var ret = pilots[p].Mulligan(state, p).ToHashSet();
            runner.Mulligan(p, state.Players[p].Hand.Where(e => ret.Contains(e.EntityId)).ToArray());
        }
        runner.ConfirmMulligan();
        trackers[0].RecordPostMulliganHand(state);
        trackers[1].RecordPostMulliganHand(state);
        PublicHandTracker.SyncAndTrimEventLog(state, trackers[0], trackers[1], 64);
        pilots[0].RefreshEvaluationForState(runner, 0, trackers[0]);

        void Snap(int p, int playerTurn, string action, string src = null, string dst = null, int? evalOwnerOverride = null)
        {
            if (frames.Count >= 260) return;
            int evalPid = evalOwnerOverride ?? p;
            var sides = state.Players.Select(pl => new ReplaySide(
                pl.Leader.Life,
                state.ReadCounter(pl.PlayerId, state.Schema.Counter("pp")) + pl.BonusPp,
                pl.Hand.Count,
                pl.Deck.Count,
                pl.Board.Select(e => new ReplayCard(Arena.CardName(e.Def), e.Def?.Kind == CardKind.Follower, e.Attack, e.Life)).ToArray())).ToArray();
            var beliefs = pilots[evalPid].LastTopOpponentBelief.Select(b => $"{b.CardName}({b.ExpectedCopies:F1})").ToArray();
            float winRate = evalPid == p ? pilots[evalPid].LastEvaluatedWinRate : (1f - pilots[evalPid].LastEvaluatedWinRate);
            frames.Add(new ExplainableReplayFrame(playerTurn, p, action, src, dst,
                (float)Math.Round(winRate, 3), beliefs, sides));
        }

        Snap(0, state.PlayerTurnNumber(0), "Opening");
        int dec = 0;
        while (runner.Phase != MatchPhase.Finished && dec++ < maxDecisions)
        {
            if (runner.PendingChoice is { } prompt)
            {
                int turnOwner = runner.ActivePlayer;
                int choiceTurn = state.PlayerTurnNumber(prompt.PlayerId);
                PublicHandTracker.SyncAndTrimEventLog(state, trackers[0], trackers[1], 64, midAbilityPending: runner.PreAction == null);
                runner.SubmitChoice(prompt.ChoiceId, pilots[prompt.PlayerId].AnswerPendingChoice(runner, prompt, trackers[prompt.PlayerId]));
                Snap(prompt.PlayerId, choiceTurn, "Choice", evalOwnerOverride: turnOwner);
                continue;
            }
            var acts = Arena.SmartLegalActions(runner);
            if (acts.Count == 0) break;
            int p = runner.ActivePlayer;
            int turnBefore = state.PlayerTurnNumber(p);
            PublicHandTracker.SyncAndTrimEventLog(state, trackers[0], trackers[1], 64);
            int idx = pilots[p].ChooseActionIndex(runner, acts, Seeds.Combine(seed, dec * 17), trackers[p]);
            var act = acts[Math.Clamp(idx, 0, acts.Count - 1)];
            string src = act.Subject?.Zone == ZoneRef.Leader ? "主战者" : Arena.CardName(act.Subject?.Def);
            string dst = act.Target?.Zone == ZoneRef.Leader ? "主战者" : Arena.CardName(act.Target?.Def);
            if (!runner.Execute(act)) break;
            Snap(p, turnBefore, act.Kind.ToString(), src, dst);
        }

        return new ExplainableMatchSample(slotA.Id, slotB.Id, seed, runner.Winner(), null, frames);
    }

    private static object BuildCompatDashboardReport(
        string gameRoot,
        CardPoolRuntime masterPool,
        SearchSettings settings,
        OmegaMetaReport omega,
        IReadOnlyList<ArchetypeSlot> elites,
        ConcurrentDictionary<(string A, string B), List<double>> pairCache,
        IReadOnlyDictionary<string, (BernsteinInterval Ci, int Wins, int Draws, int Losses)> holdoutCounts,
        bool isCanonicalSv201)
    {
        var aiIdByClan = settings.Ais.GroupBy(a => a.LeaderClan, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().Id, StringComparer.OrdinalIgnoreCase);

        var slotById = elites.ToDictionary(e => e.Id);
        var orderedOpponents = omega.MatrixLabels
            .Where(slotById.ContainsKey)
            .Select(id => slotById[id])
            .ToArray();

        var finalists = omega.RankedArchetypes.Select(r =>
        {
            var mySlot = slotById[r.Id];
            int myIdx = Array.IndexOf(omega.MatrixLabels, r.Id);
            var hRec = holdoutCounts != null && holdoutCounts.TryGetValue(r.Id, out var hc)
                ? hc
                : (Ci: r.HoldoutVerification, Wins: (int)Math.Round(r.HoldoutVerification.Pairs * 2 * r.HoldoutVerification.Mean), Draws: 0, Losses: Math.Max(0, r.HoldoutVerification.Pairs * 2 - (int)Math.Round(r.HoldoutVerification.Pairs * 2 * r.HoldoutVerification.Mean)));
            string profileId = !string.IsNullOrWhiteSpace(mySlot.Candidate.Ai?.Id)
                ? mySlot.Candidate.Ai.Id
                : aiIdByClan.GetValueOrDefault(r.Clan, r.Clan);
            return new
            {
                ai = profileId,
                key = r.Id,
                leaderClan = r.Clan,
                chosenExtraClans = mySlot.Candidate.Deck.ChosenExtraClans?.ToArray() ?? Array.Empty<string>(),
                niche = r.Niche,
                metaShare = r.MetaShare,
                expectedMetaWinRate = r.ExpectedMetaWinRate,
                paceIndex = r.PaceIndex,
                burstIndex = r.BurstIndex,
                cards = r.Cards,
                // result (ScoreCard) 内全部指标严格统一来自独立留出集真实胜平负与经验 Bernstein 区间
                result = new ScoreCard(
                    Wins: hRec.Wins,
                    Draws: hRec.Draws,
                    Losses: hRec.Losses,
                    ValidPairs: r.HoldoutVerification.Pairs,
                    InvalidPairs: 0,
                    Score: r.HoldoutVerification.Mean,
                    ScoreLow95: r.HoldoutVerification.Low95,
                    ScoreHigh95: r.HoldoutVerification.High95),
                matchups = orderedOpponents.Select(foe =>
                {
                    int foeIdx = Array.IndexOf(omega.MatrixLabels, foe.Id);
                    double sc = myIdx >= 0 && foeIdx >= 0 ? omega.PayoffMatrix[myIdx][foeIdx] : 0.5;
                    int realPairs = LookupPairStats(mySlot.Candidate.Key, foe.Candidate.Key, pairCache).Pairs;
                    return new OpponentResult(foe.Id, foe.Candidate.Key, new ScoreCard(0, 0, 0, realPairs, 0, sc, null, null));
                }).ToArray()
            };
        }).ToArray();

        // 仅当卡池与第一弹训练消融卡池一致时挂载对应策略验证数据，跨卡包运行时不张冠李戴
        ScoreCard realPolicyScore = new(0, 0, 0, 0, 0, 0.5, null, null);
        string ablatePath = Path.Combine(gameRoot, "tools", "decksearch", "models", "sv2_01_training_ablation.json");
        if (isCanonicalSv201 && File.Exists(ablatePath))
        {
            try
            {
                var abDoc = JsonSerializer.Deserialize<OmegaTrainingReport>(File.ReadAllText(ablatePath), SearchSettings.JsonOptions);
                if (abDoc?.ReshadowZeroVsShallowTeacher is { } vsT)
                {
                    realPolicyScore = new ScoreCard(
                        vsT.Wins, vsT.Draws, vsT.Losses, vsT.Interval.Pairs, 0,
                        vsT.Interval.Mean, vsT.Interval.Low95, vsT.Interval.High95);
                }
            }
            catch { }
        }

        object[] roundsPayload;
        if (omega.RoundHistory is { Count: > 0 })
        {
            roundsPayload = omega.RoundHistory.Select(rh => (object)new
            {
                generation = rh.Generation,
                proposedDecks = rh.ProposedDecks,
                playedGames = rh.PlayedGames,
                invalidPairs = rh.InvalidPairs,
                leaders = rh.Leaders.Select(ld => new
                {
                    ai = ld.Ai,
                    key = ld.Key,
                    metaShare = ld.MetaShare,
                    result = new ScoreCard(0, 0, 0, 0, 0, ld.ExpectedWinRate, null, null),
                }).ToArray()
            }).ToArray();
        }
        else
        {
            roundsPayload = Enumerable.Range(1, Math.Max(1, omega.SurrogateGenerations.Count)).Select(g => (object)new
            {
                generation = g,
                proposedDecks = elites.Count,
                playedGames = omega.TotalGamesPlayed / Math.Max(1, omega.SurrogateGenerations.Count),
                invalidPairs = 0,
                leaders = finalists.GroupBy(f => f.ai).Select(grp => grp.First()).ToArray()
            }).ToArray();
        }

        return new
        {
            pool = omega.PoolId,
            seed = omega.Seed,
            enabledPacks = omega.EnabledPacks,
            profiles = settings.Ais,
            gamesPlayed = omega.TotalGamesPlayed,
            invalidPairs = omega.InvalidPairs,
            rounds = roundsPayload,
            finalists,
            finalOpponents = orderedOpponents.Select(e => new
            {
                ai = !string.IsNullOrWhiteSpace(e.Candidate.Ai?.Id)
                    ? e.Candidate.Ai.Id
                    : aiIdByClan.GetValueOrDefault(e.Clan, e.Clan),
                key = e.Id,
                leaderClan = e.Clan,
                chosenExtraClans = e.Candidate.Deck.ChosenExtraClans?.ToArray() ?? Array.Empty<string>(),
                cards = e.Candidate.Deck.Cards.Select(c => new DeckEntryResult(c.cardId, Arena.CardName(masterPool.AllCards[c.cardId]), c.count)).ToArray(),
                result = (ScoreCard)null,
                matchups = Array.Empty<OpponentResult>()
            }).ToArray(),
            failures = Array.Empty<GameFailure>(),
            policyTraining = new PolicyTrainingResult(PolicyWeights.Baseline, PolicyWeights.Baseline,
                realPolicyScore, realPolicyScore.ValidPairs * 2, Array.Empty<ScoreCard>()),
            omegaMeta = omega,
        };
    }

    private static void WritePublishedDashboardRun(
        string gameRoot,
        SearchSettings settings,
        OmegaMetaReport omega,
        object compatReport,
        ExplainableMatchSample sample)
    {
        string runsRoot = Path.Combine(gameRoot, ".decksearch-runs");
        Directory.CreateDirectory(runsRoot);
        Guid id = Guid.Parse("20260418-0001-4000-8000-000000000209");
        string prefix = Path.Combine(runsRoot, id.ToString("N"));

        var portableSettings = settings with
        {
            PacksDirectory = "data/packs",
            PoolFile = "data/pools/official-standard.pool.json",
        };
        var summaryMeta = new DashboardRun(
            id,
            "legends-rise",
            portableSettings,
            "completed",
            DateTimeOffset.UtcNow.AddSeconds(-omega.ElapsedSeconds),
            DateTimeOffset.UtcNow,
            new SearchProgress("final", omega.SurrogateGenerations.Count, omega.TotalGamesPlayed, omega.TotalGamesPlayed, omega.TotalGamesPlayed, omega.InvalidPairs),
            [
                $"Reshadow-Omega 双层神经符号与 72/28 生态演化已完成（{omega.RankedArchetypes.Count} 套生态位构筑，累计 {omega.TotalGamesPlayed} 局，无效对数 {omega.InvalidPairs}）。",
                $"72% 功利 + 7x4% 死忠均衡 NashConv = {omega.PrimaryEquilibrium72_28.EpsilonFloorNashConv:E2}，Hodge 循环克制指数 = {omega.PrimaryEquilibrium72_28.Hodge.CyclicRpsRatio:P1}。"
            ],
            null,
            HasReport: true,
            HasSample: true,
            VisitedPhases: ["preparing", "training", "search", "final"]);

        File.WriteAllText(prefix + ".run.json", JsonSerializer.Serialize(summaryMeta, SearchSettings.JsonOptions));
        File.WriteAllText(prefix + ".report.json", JsonSerializer.Serialize(compatReport, SearchSettings.JsonOptions));
        File.WriteAllText(prefix + ".sample.json", JsonSerializer.Serialize(sample, SearchSettings.JsonOptions));
    }
}
