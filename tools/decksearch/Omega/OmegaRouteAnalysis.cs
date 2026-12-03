using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using ShadowverseFan.KernelV3.Battle;
using ShadowverseFan.KernelV3.Core;
using ShadowverseFan.KernelV3.Packs;
using ShadowverseFan.KernelV3.Vm;

namespace ShadowverseFan.DeckSearch.Omega;

/// <summary>
/// S4 动态多轮 7-忠诚 + 1-流动生态模拟 与 AnalyzePrefix 可观测策略路线 DAG（对应 223 §7–8 / 225 §6–7）：
///   1. RunDynamicEcology：8 群人口模型（7 个职业忠诚底线群 + 1 个自由流动群），支持信息滞后 lag、惯性 η、换职成本 k_class，
///      每轮严格保持 8 群质量守恒与职业底线；
///   2. AnalyzePrefix：从任意局面/决策前缀分叉，输出带 certified / estimated 标注、分支概率、动作后悔与未测质量的可观测策略 DAG。
/// </summary>
internal static class OmegaRouteAnalysis
{
    public sealed record EcologyEpochState(
        int Epoch,
        double[] DeckShares,
        double[] ClanShares,
        double TotalMass,
        double MaxClanDeviation);

    public sealed record DynamicEcologyReport(
        int Epochs,
        double InertiaEta,
        double ClassSwitchCost,
        int InfoLag,
        double[] LoyalClanFloors,
        double FreeGroupMass,
        EcologyEpochState[] Trajectory);

    /// <summary>
    /// 8 群（7 职业忠诚群 + 1 自由流动群）多轮动态环境转移核：
    ///   - 忠诚群只在各自职业内按平滑最佳响应（logit / replicator）重分配份额；
    ///   - 自由流动群可跨职业切换，但对跨职业转移施加换职成本 k_class；
    ///   - 信息滞后 lag 决定智能体看到的对手分布是 t - lag 轮的历史环境；
    ///   - 惯性 η ∈ [0, 1] 控制每轮保留上一轮策略的比例，η=0 为瞬时全响应。
    /// </summary>
    public static DynamicEcologyReport RunDynamicEcology(
        double[,] payoffMatrix,
        int[] deckClanIndices,           // 每套卡组所属职业索引 0..6（对应 7 个非中立职业）
        double[] loyalClanFloors,        // 长度 7，各职业忠诚底线质量，总和 <= 1.0
        int epochs = 20,
        double inertiaEta = 0.5,
        double classSwitchCost = 0.02,
        int infoLag = 1,
        double temperature = 0.05)
    {
        int nDecks = deckClanIndices.Length;
        if (loyalClanFloors.Length != 7)
            throw new ArgumentException("Loyal clan floors must have length 7.");
        double loyalSum = loyalClanFloors.Sum();
        if (loyalSum < 0.0 || loyalSum > 1.0 + 1e-9)
            throw new ArgumentException($"Loyal clan floor mass sum {loyalSum} must be in [0, 1].");
        double freeMass = Math.Max(0.0, 1.0 - loyalSum);
        double eta = Math.Clamp(inertiaEta, 0.0, 1.0);
        int lag = Math.Max(0, infoLag);
        double invTemp = 1.0 / Math.Max(1e-4, temperature);

        // 初始化：忠诚群在各自职业内均匀分布，自由群全卡组均匀分布
        var loyalDist = new double[7, nDecks];
        var clanDeckCounts = new int[7];
        for (int i = 0; i < nDecks; i++)
            if (deckClanIndices[i] >= 0 && deckClanIndices[i] < 7)
                clanDeckCounts[deckClanIndices[i]]++;

        for (int c = 0; c < 7; c++)
        {
            if (clanDeckCounts[c] == 0) continue;
            double u = 1.0 / clanDeckCounts[c];
            for (int i = 0; i < nDecks; i++)
                if (deckClanIndices[i] == c) loyalDist[c, i] = u;
        }
        var freeDist = Enumerable.Repeat(1.0 / Math.Max(1, nDecks), nDecks).ToArray();

        double[] CombineShares()
        {
            var x = new double[nDecks];
            for (int i = 0; i < nDecks; i++)
            {
                x[i] = freeMass * freeDist[i];
                int c = deckClanIndices[i];
                if (c >= 0 && c < 7)
                    x[i] += loyalClanFloors[c] * loyalDist[c, i];
            }
            return x;
        }

        double[] ComputeClanShares(double[] deckX)
        {
            var cs = new double[7];
            for (int i = 0; i < nDecks; i++)
                if (deckClanIndices[i] >= 0 && deckClanIndices[i] < 7)
                    cs[deckClanIndices[i]] += deckX[i];
            return cs;
        }

        var historyX = new List<double[]>();
        var trajectory = new List<EcologyEpochState>();

        for (int ep = 0; ep < epochs; ep++)
        {
            var curX = CombineShares();
            historyX.Add(curX);
            var clanX = ComputeClanShares(curX);
            double totalMass = curX.Sum();
            double maxFloorViolation = 0.0;
            for (int c = 0; c < 7; c++)
                if (clanDeckCounts[c] > 0 && clanX[c] < loyalClanFloors[c])
                    maxFloorViolation = Math.Max(maxFloorViolation, loyalClanFloors[c] - clanX[c]);

            trajectory.Add(new EcologyEpochState(ep, curX, clanX, totalMass, maxFloorViolation));

            // 读取滞后 lag 轮的环境分布计算期望收益
            var obsX = historyX[Math.Max(0, ep - lag)];
            var ev = new double[nDecks];
            for (int i = 0; i < nDecks; i++)
            {
                double s = 0.0;
                for (int j = 0; j < nDecks; j++) s += payoffMatrix[i, j] * obsX[j];
                ev[i] = s;
            }

            // 1. 更新 7 个忠诚群（仅在本职业内转移）
            for (int c = 0; c < 7; c++)
            {
                if (clanDeckCounts[c] == 0) continue;
                double maxE = double.NegativeInfinity;
                for (int i = 0; i < nDecks; i++)
                    if (deckClanIndices[i] == c && ev[i] > maxE) maxE = ev[i];
                double sumExp = 0.0;
                var br = new double[nDecks];
                for (int i = 0; i < nDecks; i++)
                {
                    if (deckClanIndices[i] != c) continue;
                    br[i] = Math.Exp((ev[i] - maxE) * invTemp);
                    sumExp += br[i];
                }
                for (int i = 0; i < nDecks; i++)
                {
                    if (deckClanIndices[i] != c) continue;
                    double target = sumExp > 0 ? br[i] / sumExp : 1.0 / clanDeckCounts[c];
                    loyalDist[c, i] = eta * loyalDist[c, i] + (1.0 - eta) * target;
                }
            }

            // 2. 更新自由流动群（带跨职业换职成本 k_class）
            int dominantFreeClan = Enumerable.Range(0, 7)
                .OrderByDescending(c => Enumerable.Range(0, nDecks).Where(i => deckClanIndices[i] == c).Sum(i => freeDist[i]))
                .First();
            var adjEv = new double[nDecks];
            double maxAdj = double.NegativeInfinity;
            for (int i = 0; i < nDecks; i++)
            {
                adjEv[i] = ev[i] - (deckClanIndices[i] == dominantFreeClan ? 0.0 : classSwitchCost);
                if (adjEv[i] > maxAdj) maxAdj = adjEv[i];
            }
            double freeSumExp = 0.0;
            var freeBr = new double[nDecks];
            for (int i = 0; i < nDecks; i++)
            {
                freeBr[i] = Math.Exp((adjEv[i] - maxAdj) * invTemp);
                freeSumExp += freeBr[i];
            }
            for (int i = 0; i < nDecks; i++)
            {
                double target = freeSumExp > 0 ? freeBr[i] / freeSumExp : 1.0 / nDecks;
                freeDist[i] = eta * freeDist[i] + (1.0 - eta) * target;
            }
        }

        return new DynamicEcologyReport(
            epochs, eta, classSwitchCost, lag, loyalClanFloors, freeMass, trajectory.ToArray());
    }

    public sealed record RouteBranchNode(
        string ActionKey,
        string ActionLabel,
        float PriorProb,
        float EstimatedValue,
        float Regret,
        string CertificationTag,   // "certified" | "estimated"
        ulong ChildPublicHash);

    public sealed record PrefixRouteDag(
        string Schema,
        int Viewer,
        int TurnNumber,
        ulong RootPublicHash,
        float RootValue,
        int TotalLegalActions,
        int EvaluatedActions,
        float OmittedActionMass,
        string CertificationStatus,
        RouteBranchNode[] Branches);

    /// <summary>
    /// AnalyzePrefix（223 §8 / 225 §7）：从当前任意合法状态分叉评估 Top-K 动作，
    /// 输出含认证标签（certified / estimated）、动作后悔与未测动作概率质量的可观测策略 DAG。
    /// </summary>
    public static PrefixRouteDag AnalyzePrefix(
        MatchRunner runner,
        OmegaEncoder encoder,
        IOmegaInferencer inferencer,
        int maxBranches = 8,
        int seed = 713001)
    {
        int viewer = runner.ActivePlayer;
        var legal = Arena.SmartLegalActions(runner);
        var paginated = encoder.EncodeMainPhasePaginated(runner, legal, viewer, maxPages: 0);
        var rootEval = OmegaActionAudit.EvaluatePaginated(inferencer, paginated);
        ulong rootHash = OmegaHistoryPilot.ComputePublicStateHash(runner.State, viewer);

        var order = Enumerable.Range(0, legal.Count)
            .OrderByDescending(i => rootEval.PolicyProbs[i])
            .ToArray();
        int evalCount = Math.Min(Math.Max(1, maxBranches), order.Length);
        float evaluatedMass = 0f;
        var rawBranches = new List<(int Idx, float Val, bool Certified, ulong ChildHash)>(evalCount);

        var priorHelper = new OmegaHistoryPilot(encoder, inferencer, simulationBudget: 0);
        var beliefPrior = priorHelper.BuildBeliefDeckPrior(rootEval.OpponentDeckPosterior, runner.State, viewer);

        for (int k = 0; k < evalCount; k++)
        {
            int idx = order[k];
            evaluatedMass += rootEval.PolicyProbs[idx];
            var det = runner.State.CloneDeterminized(viewer, Seeds.Combine(seed, idx * 31 + 7), beliefPrior);
            var sim = MatchRunner.AttachPlaying(det, runner);
            var simActs = Arena.SmartLegalActions(sim);
            float val = rootEval.WinScore;
            bool certified = false;
            ulong childHash = rootHash;

            if (idx < simActs.Count)
            {
                sim.Execute(simActs[idx]);
                if (sim.Phase == MatchPhase.Finished)
                {
                    int win = sim.State.Winner();
                    val = win == viewer ? 1f : (win == 1 - viewer ? 0f : 0.5f);
                    certified = true;
                }
                else
                {
                    childHash = OmegaHistoryPilot.ComputePublicStateHash(sim.State, viewer);
                    var nxtActs = Arena.SmartLegalActions(sim);
                    var nxtObs = encoder.EncodeMainPhase(sim, nxtActs, sim.ActivePlayer);
                    var nxtPred = inferencer.Evaluate(nxtObs);
                    val = sim.ActivePlayer == viewer ? nxtPred.WinScore : (1f - nxtPred.WinScore);
                }
            }
            rawBranches.Add((idx, val, certified, childHash));
        }

        float bestVal = rawBranches.Count > 0 ? rawBranches.Max(b => b.Val) : rootEval.WinScore;
        var nodes = rawBranches.Select(b => new RouteBranchNode(
            ActionKey: paginated.CanonicalKeys[b.Idx],
            ActionLabel: legal[b.Idx].Kind.ToString(),
            PriorProb: rootEval.PolicyProbs[b.Idx],
            EstimatedValue: b.Val,
            Regret: MathF.Max(0f, bestVal - b.Val),
            CertificationTag: b.Certified ? "certified" : "estimated",
            ChildPublicHash: b.ChildHash)).ToArray();

        float omittedMass = MathF.Max(0f, 1f - evaluatedMass);
        string status = (evalCount == legal.Count && nodes.All(n => n.CertificationTag == "certified"))
            ? "certified" : "estimated";

        return new PrefixRouteDag(
            Schema: "omega-route-dag-v1",
            Viewer: viewer,
            TurnNumber: runner.State.TurnNumber,
            RootPublicHash: rootHash,
            RootValue: rootEval.WinScore,
            TotalLegalActions: legal.Count,
            EvaluatedActions: evalCount,
            OmittedActionMass: omittedMass,
            CertificationStatus: status,
            Branches: nodes);
    }

    public static int RunFromRequestFile(CardPoolRuntime pool, string requestPath)
    {
        if (!File.Exists(requestPath))
            throw new FileNotFoundException($"Route study request not found: {requestPath}");
        using var doc = JsonDocument.Parse(File.ReadAllText(requestPath));
        var root = doc.RootElement;
        string rnetPath = root.GetProperty("rnetPath").GetString()!;
        string outPath = root.TryGetProperty("outPath", out var op) ? op.GetString()! : Path.Combine(".omega-work", "route-dag.json");
        int seed = root.TryGetProperty("seed", out var sd) ? sd.GetInt32() : 713001;
        int maxBranches = root.TryGetProperty("maxBranches", out var mb) ? mb.GetInt32() : 8;

        var encoder = new OmegaEncoder(pool);
        using var inferencer = new NativeSimdInferencer(rnetPath);

        // 构造标准起始局并推进到主阶段执行 AnalyzePrefix
        var cards = pool.AllCards.Values.Where(c => !c.IsToken && (c.Clan.Name == "精灵" || c.Clan.Name == "中立"))
            .OrderBy(c => c.BaseCost).ThenBy(c => c.CardId).ToArray();
        var entries = new List<(int cardId, int count)>();
        int total = 0;
        foreach (var c in cards)
        {
            int take = Math.Min(3, 40 - total);
            if (take <= 0) break;
            entries.Add((c.CardId, take));
            total += take;
        }
        var deck = new ConstructedDeck
        {
            DeckId = "route-probe",
            Name = "route-probe",
            PoolId = pool.PoolId,
            LeaderClan = "精灵",
            Cards = entries,
        };
        var vw = pool.ToCardPoolView();
        var state = pool.CreateBattleState(seed, vw, loadInstalledContent: false, captureBattleLogs: false);
        var runner = new MatchRunner(state);
        var prof = DeckRuleResolver.ResolveAndValidate(deck, vw);
        runner.StartWithProfiles(0, deck, prof, deck, prof);
        int openGuard = 0;
        while (runner.PendingChoice is { } openP && openGuard++ < 32)
        {
            if (!runner.SubmitChoice(openP.ChoiceId, openP.Candidates.Take(openP.MinSelect).ToArray())) break;
        }
        runner.Mulligan(0, Array.Empty<RuntimeEntity>());
        runner.Mulligan(1, Array.Empty<RuntimeEntity>());
        runner.ConfirmMulligan();

        var dag = AnalyzePrefix(runner, encoder, inferencer, maxBranches, seed);
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outPath))!);
        File.WriteAllText(outPath, JsonSerializer.Serialize(dag, SearchSettings.JsonOptions));
        Console.WriteLine($"[route-study] turn={dag.TurnNumber} legal={dag.TotalLegalActions} eval={dag.EvaluatedActions} omittedMass={dag.OmittedActionMass:F4} status={dag.CertificationStatus} -> {outPath}");
        return 0;
    }
}
