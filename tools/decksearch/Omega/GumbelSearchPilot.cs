using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using ShadowverseFan.KernelV3.Ast;
using ShadowverseFan.KernelV3.Battle;
using ShadowverseFan.KernelV3.Core;
using ShadowverseFan.KernelV3.Packs;
using ShadowverseFan.KernelV3.Vm;

namespace ShadowverseFan.DeckSearch.Omega;

internal sealed record TrajectoryStepRecord(
    int Player,
    int TurnNumber,
    float OwnLifeNorm,
    float FoeLifeNorm,
    byte PhaseFlag,                 // 0 = MainPhase, 1 = Mulligan, 2 = PendingChoice
    EncodedObservation Obs,
    float[] TargetPolicy,           // [ActionCount]
    byte[] TrueOpponentHiddenBag,   // [NumCards]
    short[] TrueHiddenSlotCards);   // [MaxEntityTokens]

internal static class TrajectorySerializer
{
    public static void AppendMatchSteps(
        BinaryWriter bw,
        IReadOnlyList<TrajectoryStepRecord> steps,
        int winner,
        int numCards,
        int? overrideMaxTurn = null,
        (float OwnLife, float FoeLife)? nextTurnLives = null)
    {
        if (steps == null || steps.Count == 0) return;
        int maxTok = OmegaEncoder.MaxEntityTokens;
        int maxAct = OmegaEncoder.MaxActions;

        int maxTurn = overrideMaxTurn ?? steps.Max(s => s.TurnNumber);
        int maxTurnP0 = overrideMaxTurn ?? steps.Where(s => s.Player == 0).Select(s => s.TurnNumber).DefaultIfEmpty(maxTurn).Max();
        int maxTurnP1 = overrideMaxTurn ?? steps.Where(s => s.Player == 1).Select(s => s.TurnNumber).DefaultIfEmpty(maxTurn).Max();

        for (int idx = 0; idx < steps.Count; idx++)
        {
            var step = steps[idx];
            byte wdlLabel = winner == -2 ? (byte)1 : winner == step.Player ? (byte)2 : (byte)0;
            var o = step.Obs;

            // 查找下一回合己方视角状态以构造真实 KataGo 4维辅助监督标签
            float nextOwnLife = nextTurnLives?.OwnLife ?? step.OwnLifeNorm;
            float nextFoeLife = nextTurnLives?.FoeLife ?? step.FoeLifeNorm;
            if (!nextTurnLives.HasValue)
            {
                for (int nxt = idx + 1; nxt < steps.Count; nxt++)
                {
                    if (steps[nxt].Player == step.Player && steps[nxt].TurnNumber > step.TurnNumber)
                    {
                        nextOwnLife = steps[nxt].OwnLifeNorm;
                        nextFoeLife = steps[nxt].FoeLifeNorm;
                        break;
                    }
                }
            }
            if (nextOwnLife == step.OwnLifeNorm && nextFoeLife == step.FoeLifeNorm)
            {
                if (winner == step.Player) nextFoeLife = 0f;
                else if (winner == 1 - step.Player) nextOwnLife = 0f;
            }

            int pFinalTurn = step.Player == 0 ? maxTurnP0 : maxTurnP1;
            float wonThisTurn = (winner == step.Player && step.TurnNumber >= pFinalTurn && step.PhaseFlag == 0) ? 1f : 0f;
            float ownLifeDelta = Math.Clamp((nextOwnLife - step.OwnLifeNorm) * 2f, -1.5f, 1.5f);
            float foeLifeLoss = Math.Clamp((step.FoeLifeNorm - nextFoeLife) * 2f, -1.5f, 1.5f);
            float remTurnsNorm = Math.Clamp((maxTurn - step.TurnNumber) / 10f, 0f, 1.5f);

            bw.Write(wdlLabel);
            bw.Write(o.OpponentClanIdx);
            bw.Write((byte)o.ActionCount);
            bw.Write(step.PhaseFlag);

            for (int t = 0; t < maxTok; t++) bw.Write(o.CardIndices[t]);
            for (int t = 0; t < maxTok; t++) bw.Write(o.PadMask[t] ? (byte)1 : (byte)0);
            bw.Write(System.Runtime.InteropServices.MemoryMarshal.AsBytes(o.EntityFeatures.AsSpan()));

            bw.Write(o.OwnDeckBag);
            bw.Write(o.ObservedOppBag);
            bw.Write(o.ActionKinds);
            bw.Write(o.ActionSrcTokens);
            bw.Write(o.ActionDstTokens);
            bw.Write(System.Runtime.InteropServices.MemoryMarshal.AsBytes(o.ActionFeatures.AsSpan()));
            for (int a = 0; a < maxAct; a++) bw.Write(o.LegalActionMask[a] ? (byte)1 : (byte)0);

            var polPadded = new float[maxAct];
            Array.Copy(step.TargetPolicy, 0, polPadded, 0, Math.Min(maxAct, step.TargetPolicy.Length));
            bw.Write(System.Runtime.InteropServices.MemoryMarshal.AsBytes(polPadded.AsSpan()));

            bw.Write(step.TrueOpponentHiddenBag);
            for (int t = 0; t < maxTok; t++) bw.Write(step.TrueHiddenSlotCards[t]);

            Span<float> aux = [wonThisTurn, ownLifeDelta, foeLifeLoss, remTurnsNorm];
            bw.Write(System.Runtime.InteropServices.MemoryMarshal.AsBytes(aux));
        }
    }

    public static (byte[] HiddenBag, short[] HiddenSlotCards) CaptureGroundTruthForBelief(
        BattleState trueState, int viewer, OmegaEncoder encoder, EncodedObservation obs = null)
    {
        int foe = 1 - viewer;
        var fp = trueState.Players[foe];
        var bag = new byte[encoder.NumCards];
        foreach (var e in fp.Deck)
        {
            var dDef = e.OriginalDef ?? e.Def;
            if (dDef is { IsToken: false } && encoder.CardIdToIndex.TryGetValue(dDef.CardId, out int idx) && bag[idx] < 250)
                bag[idx]++;
        }

        var slotCards = new short[OmegaEncoder.MaxEntityTokens];
        Array.Fill(slotCards, (short)-1);
        int cursor = 3 + trueState.Players[viewer].Hand.Count;
        for (int i = 0; i < fp.Hand.Count; i++, cursor++)
        {
            var fh = fp.Hand[i];
            // 若该槽位已被公开回手或确定性衍生置入手牌锚定（obs.CardIndices[cursor] != -1），
            // 则它已计入 ObservedOppBag 且不再属于暗牌槽位，严禁重复计入 HiddenBag 或暗牌交叉熵标签！
            bool knownInObs = obs?.CardIndices != null && cursor < obs.CardIndices.Length && obs.CardIndices[cursor] != -1;
            if (fh.IsRevealed || knownInObs) continue;
            var hDef = fh.OriginalDef ?? fh.Def;
            if (hDef is { IsToken: false } && encoder.CardIdToIndex.TryGetValue(hDef.CardId, out int cIdx))
            {
                if (bag[cIdx] < 250) bag[cIdx]++;
                if (cursor < OmegaEncoder.MaxEntityTokens)
                    slotCards[cursor] = (short)cIdx;
            }
        }
        return (bag, slotCards);
    }
}

/// <summary>
/// ReshadowZero 核心对弈智能体（100% 原生神经网络 + 信念采样 Gumbel Sequential-Halving 树搜索 + 纯内核终局验证）：
///   - 彻底零依赖 BootstrapBeamTeacher 人工打分器！
///   - Mulligan、MainPhase、PendingChoice 全阶段统一由 ReshadowOmegaModel 驱动；
///   - SimulationBudget == 0 时为 100% 纯裸网络（0 搜索、0 规则干预）；
///   - SimulationBudget &gt; 0 时执行信念后验决定化 + Gumbel Sequential-Halving 批评估推演 + 敌方 1 回合致死响应检验。
/// </summary>
internal sealed class GumbelSearchPilot : ITacticalAgent
{
    private readonly CardPoolRuntime _pool;
    private readonly OmegaEncoder _encoder;
    private readonly IOmegaInferencer _inferencer;
    private readonly int _simulationBudget;
    private readonly int _maxSampledActions;
    private readonly bool _addGumbelNoise;
    private readonly bool _enableExactLethalVerifier;
    private readonly HashSet<int> _maskedZeroShotCardIds;
    private readonly List<TrajectoryStepRecord> _recordedSteps;
    /// <summary>
    /// 预搜索抉择队列的三态来源：
    ///   · ExactTerminalWin —— 纯内核精确当回合斩杀验证器证明的必胜选择，可打 0.96 one-hot 硬标签；
    ///   · BranchEvaluated  —— 根部对每个候选做过跨决定化世界评估，打 Completed-Q 软分布；
    ///   · PriorOnly        —— 只是零搜索裸先验贪心补齐的后续抉择，绝不可当成「确定性必胜」，
    ///     只能如实记录网络先验（否则二次抉择会自证坍缩成 0.96 one-hot 假标签）；
    ///   · ComboEvaluated   —— 多选根动作（Choose(N)）：搜索评估的是**组合**，Q 值按组合记，
    ///     无法折算成单候选 id 的键，因此标签改走「边缘包含概率」口径。
    /// </summary>
    private enum VerifiedChoiceSource : byte { ExactTerminalWin = 0, BranchEvaluated = 1, PriorOnly = 2, ComboEvaluated = 3 }

    /// <summary>
    /// 预搜索抉择队列条目。两个分数容器的语义必须分开，混用会让下游逐候选取值全部落空：
    ///   · CandidateMeanScores —— 单选根动作：逐候选 completed-Q，键是**真实候选 id**（恒为正）；
    ///   · CandidateMarginals  —— 多选根动作：逐候选「被选入组合」的边缘包含概率，Σ = 1（已按 pickCount 均摊）。
    /// </summary>
    private sealed record PlannedChoice(
        int[] ChoiceIds,
        Dictionary<int, double> CandidateMeanScores,
        Dictionary<int, double> CandidateMarginals,
        VerifiedChoiceSource Source);

    private readonly Queue<PlannedChoice> _queuedVerifiedChoices = new();
    private readonly Dictionary<int, CardLethalPotential> _lethalCache = new();
    private int _lastSearchedTurn = -1;
    private int _lastSearchedPlayer = -1;

    private const double DanihelkaCVisit = 50.0;
    private const double DanihelkaCScale = 0.15;
    /// <summary>多选组合在 Completed-Q 空间的 softmax 温度：与单选 qScale=(c_visit+2)*c_scale 同口径。</summary>
    private const double ComboSoftmaxScale = (DanihelkaCVisit + 2.0) * DanihelkaCScale;

    private sealed class ChoiceBranchStat
    {
        public double ScoreSum;
        public int Visits;
        /// <summary>
        /// 该分支历史上取得过的最好单次评分，以及当时对应的抉择子序列。
        ///
        /// 必须单独记分：SimulateBeliefRolloutToLeaf 每次调用（= 每个决定化世界）都会把
        /// 局部 bestBranchScore 重置为 -Infinity，所以第 0 个分支的 sc 必然「大于 -Infinity」，
        /// 旧代码据此无条件覆盖 BestSubSequence —— 于是每换一个随机世界，
        /// 存下来的最优子序列就被该世界的第一个分支顶掉，统计量彻底失真。
        /// 改为只有真正超过历史最好分时才更新。
        /// </summary>
        public double BestSubScore = double.NegativeInfinity;
        public List<int[]> BestSubSequence;
    }

    private readonly record struct CardLethalPotential(
        bool HasSpecialWin,
        bool HasDeckReplace,
        bool HasCostReduction,
        bool HasStorm,
        bool GrantsAllyStorm,
        bool GrantsMultiAttack,
        bool DrawsOrTutors,
        bool CheatsToBoard,
        int MaxAltMinCost,
        int DirectBurnUpper,
        int AttackBuffUpper,
        int SpawnStormUpper);

    public float LastEvaluatedWinRate { get; private set; } = 0.5f;
    public IReadOnlyList<(string CardName, float ExpectedCopies)> LastTopOpponentBelief { get; private set; }
        = Array.Empty<(string, float)>();

    public GumbelSearchPilot(
        CardPoolRuntime pool,
        OmegaEncoder encoder,
        IOmegaInferencer inferencer,
        ConstructedDeck ownDeck = null,
        int simulationBudget = 16,
        int maxSampledActions = 8,
        bool addGumbelNoise = false,
        bool enableExactLethalVerifier = true,
        HashSet<int> maskedZeroShotCardIds = null,
        List<TrajectoryStepRecord> trajectorySink = null,
        Dictionary<int, CardSemanticProfile> sharedProfiles = null)
    {
        _pool = pool;
        _ = ownDeck;
        _ = sharedProfiles;
        _encoder = encoder;
        _inferencer = inferencer;
        _simulationBudget = simulationBudget;
        _maxSampledActions = maxSampledActions;
        _addGumbelNoise = addGumbelNoise;
        _enableExactLethalVerifier = enableExactLethalVerifier;
        _maskedZeroShotCardIds = maskedZeroShotCardIds;
        _recordedSteps = trajectorySink;
    }

    public void RefreshEvaluationForState(MatchRunner runner, int player, PublicHandTracker handTracker = null)
    {
        var acts = Arena.SmartLegalActions(runner);
        if (acts.Count == 0) return;
        var obs = _encoder.EncodeMainPhase(runner, acts, player, handTracker, _maskedZeroShotCardIds);
        var pred = _inferencer.Evaluate(obs);
        UpdateDiagnosticsFromPrediction(pred, runner.State, player, updateWinRate: true);
    }

    private void UpdateDiagnosticsFromPrediction(in OmegaPrediction pred, BattleState state, int me, bool updateWinRate = true)
    {
        if (updateWinRate)
            LastEvaluatedWinRate = pred.WinScore;

        string foeClanName = state.Players[1 - me].Leader?.Def?.Clan.Name;
        LastTopOpponentBelief = pred.OpponentDeckPosterior
            .Select((exp, idx) => (Idx: idx, Exp: exp))
            .Where(x =>
            {
                if (x.Exp <= 0.08f) return false;
                var def = _encoder.IndexToDef[x.Idx];
                if (def.IsToken) return false;
                string cClan = def.Clan.IsValid ? def.Clan.Name : "中立";
                return string.IsNullOrEmpty(foeClanName) || cClan == "中立"
                    || string.Equals(cClan, foeClanName, StringComparison.OrdinalIgnoreCase);
            })
            .OrderByDescending(x => x.Exp)
            .Take(5)
            .Select(x => (Arena.CardName(_encoder.IndexToDef[x.Idx]), x.Exp))
            .ToArray();
    }

    public int[] Mulligan(BattleState state, int player)
    {
        var hand = state.Players[player].Hand;
        if (hand.Count == 0) return Array.Empty<int>();

        var obs = _encoder.EncodeMulligan(state, player, _maskedZeroShotCardIds);
        var pred = _inferencer.Evaluate(obs);
        UpdateDiagnosticsFromPrediction(pred, state, player, updateWinRate: true);

        int nCards = Math.Min(hand.Count, obs.ActionCount / 2);
        if (nCards <= 0) return Array.Empty<int>();

        float massPerCard = 1f / nCards;
        var pairLogKeep = new double[nCards];
        var pairLogToss = new double[nCards];
        int greedyMask = 0;

        var noiseRng = _addGumbelNoise
            ? new Random(Seeds.Combine(state.TurnNumber * 31 + player * 977, hand.Sum(e => e.EntityId * 13)))
            : null;

        for (int k = 0; k < nCards; k++)
        {
            double kl = pred.PolicyLogits[2 * k];
            double tl = pred.PolicyLogits[2 * k + 1];
            double mMax = Math.Max(kl, tl);
            double logZ = mMax + Math.Log(Math.Exp(kl - mMax) + Math.Exp(tl - mMax));
            pairLogKeep[k] = kl - logZ;
            pairLogToss[k] = tl - logZ;
            double noisyDiff = (kl - tl) + (noiseRng != null
                ? (-Math.Log(-Math.Log(Math.Clamp(noiseRng.NextDouble(), 1e-6, 1.0 - 1e-6)))
                   + Math.Log(-Math.Log(Math.Clamp(noiseRng.NextDouble(), 1e-6, 1.0 - 1e-6)))) * 0.25
                : 0.0);
            if (noisyDiff < 0.0)
                greedyMask |= (1 << k);
        }

        int chosenMask = greedyMask;
        var cardKeepProb = new double[nCards];
        for (int k = 0; k < nCards; k++)
            cardKeepProb[k] = Math.Clamp(Math.Exp(pairLogKeep[k]), 0.02, 0.98);

        // 当启用搜索预算且牌库充足时，围绕先验最高概率的候选换牌组合执行 CRN 决定化开局推演，生成有搜索支撑的改进换牌策略
        if (_simulationBudget >= 4 && state.Players[player].Deck.Count >= nCards && nCards <= 6)
        {
            int totalMasks = 1 << nCards;
            var maskPriorLog = new double[totalMasks];
            for (int mask = 0; mask < totalMasks; mask++)
            {
                double lp = 0.0;
                for (int k = 0; k < nCards; k++)
                    lp += ((mask & (1 << k)) != 0) ? pairLogToss[k] : pairLogKeep[k];
                maskPriorLog[mask] = lp;
            }

            int candK = Math.Min(totalMasks, 4);
            var candidateMasks = Enumerable.Range(0, totalMasks)
                .OrderByDescending(m => m == greedyMask ? 1e6 : maskPriorLog[m])
                .Take(candK)
                .ToArray();

            string foeClanName = state.Players[1 - player].Leader?.Def?.Clan.Name;
            var beliefDeck = BuildBeliefDeckTuples(pred.OpponentDeckPosterior, foeClanName);
            int reps = Math.Clamp(_simulationBudget / 8, 1, 2);
            var leafBatch = new List<(int CandIdx, EncodedObservation Obs)>(candK * reps);
            var maskQSums = new double[totalMasks];
            var maskVisits = new int[totalMasks];
            int baseSeed = Seeds.Combine(17001 + player * 313, hand[0].EntityId * 37 + state.Players[player].Deck.Count);

            for (int r = 0; r < reps; r++)
            {
                int wSeed = Seeds.Combine(baseSeed, r * 613);
                for (int ci = 0; ci < candidateMasks.Length; ci++)
                {
                    int mask = candidateMasks[ci];
                    var simState = state.CloneDeterminized(player, wSeed, beliefDeck, null);
                    var pState = simState.Players[player];
                    var retList = new List<RuntimeEntity>(nCards);
                    for (int k = 0; k < nCards && k < pState.Hand.Count; k++)
                        if ((mask & (1 << k)) != 0)
                            retList.Add(pState.Hand[k]);

                    // 对齐真实换牌规则：先不放回从牌库顶补齐同等张数，再将换掉的牌洗回牌库
                    if (retList.Count > 0 && pState.Deck.Count >= retList.Count)
                    {
                        foreach (var oldCard in retList)
                            pState.Hand.Remove(oldCard);
                        for (int d = 0; d < retList.Count && pState.Deck.Count > 0; d++)
                        {
                            var drawn = pState.Deck[0];
                            pState.Deck.RemoveAt(0);
                            drawn.Zone = ZoneRef.Hand;
                            pState.Hand.Add(drawn);
                        }
                        foreach (var oldCard in retList)
                        {
                            oldCard.Zone = ZoneRef.Deck;
                            pState.Deck.Add(oldCard);
                        }
                        simState.ShuffleZone(ZoneRef.Deck, player);
                    }

                    simState.ActivePlayer = player;
                    if (simState.TurnNumber <= 0) simState.TurnNumber = 1;
                    int openPp = Math.Max(1, simState.ReadCounter(player, simState.Schema.Counter("max_pp")));
                    simState.WriteCounter(player, simState.Schema.Counter("max_pp"), openPp);
                    simState.WriteCounter(player, simState.Schema.Counter("pp"), openPp);

                    var simRunner = MatchRunner.AttachPlaying(simState);
                    int stepGuard = 0;
                    while (simRunner.Phase == MatchPhase.Playing && simRunner.ActivePlayer == player && stepGuard++ < 3)
                    {
                        if (simRunner.PendingChoice != null)
                        {
                            SettlePendingChoicesWithNet(simRunner, null, null, player);
                            continue;
                        }
                        var acts = Arena.SmartLegalActions(simRunner);
                        if (acts.Count <= 1) break;
                        var sObs = _encoder.EncodeMainPhase(simRunner, acts, player, null, _maskedZeroShotCardIds);
                        var sPred = _inferencer.Evaluate(sObs);
                        int bestAct = Enumerable.Range(0, sObs.ActionCount).MaxBy(i => sPred.PolicyLogits[i]);
                        if (acts[bestAct].Kind == PlayerActionKind.EndTurn || !simRunner.Execute(acts[bestAct]))
                            break;
                        SettlePendingChoicesWithNet(simRunner, null, null, player);
                    }

                    var leafActs = Arena.SmartLegalActions(simRunner);
                    if (leafActs.Count > 0)
                    {
                        var lObs = _encoder.EncodeMainPhase(simRunner, leafActs, player, null, _maskedZeroShotCardIds);
                        leafBatch.Add((mask, lObs));
                    }
                }
            }

            if (leafBatch.Count > 0)
            {
                var preds = _inferencer.EvaluateBatch(leafBatch.Select(x => x.Obs).ToArray());
                for (int i = 0; i < leafBatch.Count; i++)
                {
                    int m = leafBatch[i].CandIdx;
                    maskVisits[m]++;
                    maskQSums[m] += preds[i].WinScore;
                }

                var maskPriorProb = SoftmaxFromLog(maskPriorLog.Select(x => (float)x).ToArray());
                double vMix = ComputeMixedValue(pred.WinScore, maskPriorProb, maskVisits, maskQSums);
                LastEvaluatedWinRate = (float)Math.Clamp(vMix, 0.0, 1.0);

                // 采用温和 Completed-Q 系数 3.5：既用前期曲线推演修正边缘留换，又不喧宾夺主覆盖跨 10 回合高费核心组件先验（如超越次元）
                const double MulliganQScale = 3.5;
                var completedMaskLogits = new float[totalMasks];
                for (int m = 0; m < totalMasks; m++)
                {
                    double qm = maskVisits[m] > 0 ? maskQSums[m] / maskVisits[m] : vMix;
                    completedMaskLogits[m] = (float)(maskPriorLog[m] + MulliganQScale * qm);
                }

                var improvedMaskProbs = SoftmaxFromLog(completedMaskLogits);
                chosenMask = candidateMasks.MaxBy(m => completedMaskLogits[m] + (m == greedyMask ? 0.02f : 0f));

                for (int k = 0; k < nCards; k++)
                {
                    double pKeep = 0.0;
                    for (int m = 0; m < totalMasks; m++)
                        if ((m & (1 << k)) == 0)
                            pKeep += improvedMaskProbs[m];
                    cardKeepProb[k] = Math.Clamp(pKeep, 0.02, 0.98);
                }
            }
        }

        var returning = new List<int>(nCards);
        var targetPol = new float[obs.ActionCount];
        for (int k = 0; k < nCards; k++)
        {
            bool toss = (chosenMask & (1 << k)) != 0;
            if (toss)
                returning.Add(hand[k].EntityId);
            float pk = (float)cardKeepProb[k];
            targetPol[2 * k] = massPerCard * pk;
            targetPol[2 * k + 1] = massPerCard * (1f - pk);
        }

        RecordStepIfEnabled(state, player, phaseFlag: 1, obs, targetPol);
        return returning.ToArray();
    }

    public int[] AnswerPendingChoice(MatchRunner runner, PendingChoice prompt, PublicHandTracker handTracker = null)
    {
        var distinct = prompt.Candidates.Distinct().ToArray();
        if (_queuedVerifiedChoices.Count > 0)
        {
            var plannedEntry = _queuedVerifiedChoices.Dequeue();
            var planned = plannedEntry.ChoiceIds;
            if (planned.All(id => prompt.Candidates.Contains(id))
                && planned.Length >= prompt.MinSelect && planned.Length <= prompt.MaxSelect)
            {
                if (_recordedSteps != null && distinct.Length > 1)
                {
                    var vObs = _encoder.EncodePendingChoice(runner, prompt, distinct, _maskedZeroShotCardIds, handTracker);
                    float[] vPol;
                    if (plannedEntry.Source == VerifiedChoiceSource.PriorOnly)
                    {
                        // 零搜索裸先验补齐的后续抉择：如实记录先验分布，不伪造搜索改进或必胜标签。
                        var priorPred = _inferencer.Evaluate(vObs);
                        vPol = SoftmaxFromLog(NormalizeLogSoftmax(priorPred.PolicyLogits));
                    }
                    else if (plannedEntry.Source == VerifiedChoiceSource.ComboEvaluated)
                    {
                        // 多选根动作：搜索比的是组合分，单候选键上根本不存在可回填的 Q。
                        // 正确口径是「逐候选被选入组合的边缘包含概率」——它在单选口径下退化为
                        // 该候选的 Q 排名 softmax，在多选口径下则是各组合概率按 pickCount 均摊后的求和，
                        // 两者都严格归一化，可直接作为 PhaseFlag=2 的策略目标。
                        //
                        // 注意：这里**绝不能**在 marginals 为空时落进下面的 ExactTerminalWin 分支 ——
                        // 那会给多选抉择灌一个 0.96 one-hot 的「确定性必胜」假标签。
                        // 空 marginals 只可能是组合统计没记上（搜索没产出可用信息），
                        // 语义上等价于 PriorOnly，必须如实退回先验。
                        var comboPol = new float[vObs.ActionCount];
                        double comboSum = 0;
                        var comboMarginals = plannedEntry.CandidateMarginals;
                        if (comboMarginals is { Count: > 0 })
                        {
                            for (int i = 0; i < vObs.ActionCount; i++)
                            {
                                double m = i < distinct.Length
                                    && comboMarginals.TryGetValue(distinct[i], out var mv) ? mv : 0.0;
                                comboPol[i] = (float)Math.Max(0.0, m);
                                comboSum += comboPol[i];
                            }
                        }
                        if (comboSum > 1e-9)
                        {
                            for (int i = 0; i < comboPol.Length; i++) comboPol[i] = (float)(comboPol[i] / comboSum);
                            vPol = comboPol;
                        }
                        else
                        {
                            // 无可用组合统计：如实退回网络先验，不伪造搜索改进或必胜标签。
                            var fbPred = _inferencer.Evaluate(vObs);
                            vPol = SoftmaxFromLog(NormalizeLogSoftmax(fbPred.PolicyLogits));
                        }
                    }
                    else if (plannedEntry.CandidateMeanScores is { Count: > 0 } branchScores)
                    {
                        var vPred = _inferencer.Evaluate(vObs);
                        var vLogPrior = NormalizeLogSoftmax(vPred.PolicyLogits);
                        // 只聚合**正键**（真实候选 id）：负键是给多选组合用的旁路统计，
                        // 混进来会污染「未评估候选」的填充值 meanQ 与边界修正用的 maxQ。
                        var perCandQ = branchScores.Where(kv => kv.Key > 0).Select(kv => kv.Value).ToArray();
                        double meanQ = perCandQ.Length > 0 ? perCandQ.Average() : 0.5;
                        double maxQ = perCandQ.Length > 0 ? perCandQ.Max() : 0.5;
                        var compLogits = new float[vObs.ActionCount];
                        double qScale = (DanihelkaCVisit + 2.0) * DanihelkaCScale;
                        for (int i = 0; i < vObs.ActionCount; i++)
                        {
                            double bq = meanQ;
                            bool hasEval = i < distinct.Length && branchScores.TryGetValue(distinct[i], out bq);
                            double q = hasEval ? bq : meanQ;
                            // 对引擎验证必死分支 (q==0 且存在存活解 maxQ>0) 或必胜分支 (q==1) 施加精确终局边界修正，同时保持非终局分支间的平滑 Completed-Q 分布
                            double terminalShift = hasEval && maxQ > 1e-3 && q <= 1e-5 ? -6.0
                                : (hasEval && q >= 1.0 - 1e-4 ? 6.0 : 0.0);
                            compLogits[i] = (float)(vLogPrior[i] + qScale * q + terminalShift);
                        }
                        vPol = SoftmaxFromLog(compLogits);
                    }
                    else
                    {
                        // 来自纯内核精确当回合终局斩杀验证器的确定性必胜选择（source == ExactTerminalWin）
                        vPol = new float[vObs.ActionCount];
                        var pickedIdx = planned
                            .Select(id => Array.IndexOf(distinct, id))
                            .Where(idx => idx >= 0 && idx < vObs.ActionCount)
                            .Distinct()
                            .ToArray();
                        if (pickedIdx.Length == 0) pickedIdx = [0];
                        float mainMass = 0.96f / pickedIdx.Length;
                        float smooth = vObs.ActionCount > pickedIdx.Length
                            ? 0.04f / (vObs.ActionCount - pickedIdx.Length)
                            : 0f;
                        var pickedSet = pickedIdx.ToHashSet();
                        for (int i = 0; i < vObs.ActionCount; i++)
                            vPol[i] = pickedSet.Contains(i) ? mainMass : smooth;
                    }
                    RecordStepIfEnabled(runner.State, prompt.PlayerId, phaseFlag: 2, vObs, vPol);
                }
                return planned;
            }
        }

        if (distinct.Length == 0) return Array.Empty<int>();
        if (distinct.Length == 1 && prompt.MinSelect == 1) return [distinct[0]];

        var obs = _encoder.EncodePendingChoice(runner, prompt, distinct, _maskedZeroShotCardIds, handTracker);
        var pred = _inferencer.Evaluate(obs);
        var logPrior = NormalizeLogSoftmax(pred.PolicyLogits);
        var probs = SoftmaxFromLog(logPrior);

        var rankedIdx = Enumerable.Range(0, obs.ActionCount)
            .OrderByDescending(i => pred.PolicyLogits[i])
            .ToArray();

        int desiredCount = prompt.Kind == ChoiceKind.SelectTarget && prompt.MinSelect < prompt.MaxSelect
            ? rankedIdx.Count(i => probs[i] >= 0.85f / Math.Max(1, obs.ActionCount))
            : prompt.MinSelect;
        int pickCount = Math.Clamp(desiredCount, prompt.MinSelect, Math.Min(prompt.MaxSelect, rankedIdx.Length));

        // 当启用搜索预算时（涵盖 DiscoverCard、多选模式、墓地/牌库检索、嵌套二次抉择等未预先入队情形），执行真实的 CRN 决定化分支推演。
        //
        // 但发动前预选（PreAction）必须排除：那不是结算中途的挂起，而是「卡还没打出」的宿主会话。
        // 对它的每个候选做 CloneDeterminized + AttachPlaying 后，克隆 runner 上根本不存在这个 PendingChoice
        // （新 runner 的 _preAction 为 null，PendingChoice 只读 _vm.Pending），于是 SubmitChoice 被守卫跳过、
        // 所有候选评的是同一个未打出盘面 —— 分支推演退化成同分噪声，却仍会被 RecordStepIfEnabled
        // 记成「有搜索支撑的改进策略」，等于给训练集灌假标签。
        // 因此预选阶段一律不撒谎：直接用网络先验作答，并如实记录先验标签。
        bool isPreActionChoice = runner.PreAction != null;
        if (!isPreActionChoice && _simulationBudget >= 2 && runner.Phase == MatchPhase.Playing && obs.ActionCount > 1)
        {
            int me = prompt.PlayerId;
            string foeClan = runner.State.Players[1 - me].Leader?.Def?.Clan.Name;
            var beliefDeck = BuildBeliefDeckTuples(pred.OpponentDeckPosterior, foeClan);
            var slotBeliefs = handTracker != null && me == runner.ActivePlayer
                ? BuildSlotBeliefs(pred, handTracker, runner.State, me, foeClan)
                : null;

            if (pickCount == 1)
            {
                int candK = Math.Min(obs.ActionCount, Math.Min(6, Math.Max(2, _simulationBudget / 2)));
                var topCandIndices = rankedIdx.Take(candK).ToArray();
                int reps = Math.Clamp(_simulationBudget / Math.Max(2, candK * 2), 1, 2);
                var qSums = new double[obs.ActionCount];
                var visits = new int[obs.ActionCount];
                int seedBase = Seeds.Combine(39001 + runner.State.TurnNumber * 97 + me * 13, prompt.ChoiceId * 31 + distinct[0]);

                for (int r = 0; r < reps; r++)
                {
                    int wSeed = Seeds.Combine(seedBase, r * 499);
                    var worldClone = runner.State.CloneDeterminized(me, wSeed, beliefDeck, slotBeliefs);
                    foreach (int ci in topCandIndices)
                    {
                        var bState = worldClone.CloneFastExact(Seeds.Combine(wSeed, 70 + ci));
                        var bRunner = MatchRunner.AttachPlaying(bState, runner);
                        var bTracker = handTracker?.CloneForRollout();
                        int[] pick = [distinct[ci]];
                        if (bRunner.PendingChoice is { } bp && !bRunner.SubmitChoice(bp.ChoiceId, pick) && bRunner.Phase != MatchPhase.Finished)
                            continue;
                        SettlePendingChoicesWithNet(bRunner, null, bTracker, me);
                        double v = QuickEvaluateAfterRootChoice(bRunner, me, bTracker);
                        visits[ci]++;
                        qSums[ci] += v;
                    }
                }

                if (visits.Max() > 0)
                {
                    double vMix = ComputeMixedValue(pred.WinScore, probs, visits, qSums);
                    double maxVisQ = Enumerable.Range(0, obs.ActionCount).Where(i => visits[i] > 0).Max(i => qSums[i] / visits[i]);
                    double qScale = (DanihelkaCVisit + visits.Max()) * DanihelkaCScale;
                    var completedLogits = new float[obs.ActionCount];
                    for (int i = 0; i < obs.ActionCount; i++)
                    {
                        double qi = visits[i] > 0 ? qSums[i] / visits[i] : vMix;
                        double terminalShift = visits[i] > 0 && maxVisQ > 1e-3 && qi <= 1e-5 ? -6.0
                            : (visits[i] > 0 && qi >= 1.0 - 1e-4 ? 6.0 : 0.0);
                        completedLogits[i] = (float)(logPrior[i] + qScale * qi + terminalShift);
                    }
                    var improvedChoicePol = SoftmaxFromLog(completedLogits);
                    int bestIdx = topCandIndices.MaxBy(i => completedLogits[i]);
                    RecordStepIfEnabled(runner.State, me, phaseFlag: 2, obs, improvedChoicePol);
                    return [distinct[bestIdx]];
                }
            }
            else if (pickCount > 1 && pickCount < obs.ActionCount)
            {
                // 多选抉择（如「选择 2 个模式」或「埋葬 2 张随从」）：枚举先验最高的前若干合法子集对比推演价值
                var comboPool = rankedIdx.Take(Math.Min(obs.ActionCount, Math.Max(pickCount + 2, 5))).ToArray();
                var candidateCombos = new List<int[]>();
                void EnumCombos(int start, List<int> acc)
                {
                    if (candidateCombos.Count >= 12) return;
                    if (acc.Count == pickCount) { candidateCombos.Add(acc.OrderBy(x => x).ToArray()); return; }
                    for (int p = start; p <= comboPool.Length - (pickCount - acc.Count); p++)
                    {
                        acc.Add(comboPool[p]);
                        EnumCombos(p + 1, acc);
                        acc.RemoveAt(acc.Count - 1);
                    }
                }
                EnumCombos(0, new List<int>(pickCount));

                var topCombos = candidateCombos
                    .OrderByDescending(cb => cb.Sum(idx => logPrior[idx]))
                    .Take(4)
                    .ToArray();

                if (topCombos.Length > 1)
                {
                    int wSeed = Seeds.Combine(47001 + runner.State.TurnNumber * 89, prompt.ChoiceId * 19);
                    var worldClone = runner.State.CloneDeterminized(me, wSeed, beliefDeck, slotBeliefs);
                    var comboLogits = new float[topCombos.Length];
                    int validCount = 0;
                    double qScale = (DanihelkaCVisit + 1.0) * DanihelkaCScale;

                    for (int cIdx = 0; cIdx < topCombos.Length; cIdx++)
                    {
                        var cb = topCombos[cIdx];
                        var bState = worldClone.CloneFastExact(Seeds.Combine(wSeed, 90 + cIdx));
                        var bRunner = MatchRunner.AttachPlaying(bState, runner);
                        var bTracker = handTracker?.CloneForRollout();
                        var pickIds = cb.Select(i => distinct[i]).ToArray();
                        if (bRunner.PendingChoice is { } bp && !bRunner.SubmitChoice(bp.ChoiceId, pickIds) && bRunner.Phase != MatchPhase.Finished)
                        {
                            comboLogits[cIdx] = -1e6f;
                            continue;
                        }
                        SettlePendingChoicesWithNet(bRunner, null, bTracker, me);
                        double v = QuickEvaluateAfterRootChoice(bRunner, me, bTracker);
                        float priorSum = cb.Sum(i => logPrior[i]) / pickCount;
                        comboLogits[cIdx] = (float)(priorSum + qScale * v);
                        validCount++;
                    }

                    if (validCount > 0)
                    {
                        var comboProbs = SoftmaxFromLog(comboLogits);
                        int bestComboIdx = Enumerable.Range(0, topCombos.Length).MaxBy(i => comboLogits[i]);
                        var bestCombo = topCombos[bestComboIdx];

                        var targetDist = new float[obs.ActionCount];
                        for (int i = 0; i < obs.ActionCount; i++)
                            targetDist[i] = 0.04f * probs[i];
                        for (int cIdx = 0; cIdx < topCombos.Length; cIdx++)
                        {
                            float share = 0.96f * comboProbs[cIdx] / pickCount;
                            foreach (int idx in topCombos[cIdx])
                                targetDist[idx] += share;
                        }
                        float zSum = targetDist.Sum();
                        if (zSum > 0f)
                            for (int i = 0; i < targetDist.Length; i++) targetDist[i] /= zSum;

                        RecordStepIfEnabled(runner.State, me, phaseFlag: 2, obs, targetDist);
                        return bestCombo.Select(i => distinct[i]).ToArray();
                    }
                }
            }
        }

        // 0-搜索模式或非对局中兜底：直接忠实记录网络原始校准分布 probs，杜绝人为锐化 0.92/0.08 造成自确认坍缩
        var chosenSlice = rankedIdx.Take(pickCount).ToArray();
        var chosenIds = chosenSlice.Select(i => distinct[i]).ToArray();
        if (_recordedSteps != null && obs.ActionCount > 1)
            RecordStepIfEnabled(runner.State, prompt.PlayerId, phaseFlag: 2, obs, probs);
        return chosenIds;
    }

    public int ChooseActionIndex(MatchRunner runner, IReadOnlyList<PlayerAction> legalActions, int stepSeed,
        PublicHandTracker handTracker = null)
    {
        _queuedVerifiedChoices.Clear();
        if (legalActions.Count == 0) return 0;

        int me = runner.ActivePlayer;
        var obs = _encoder.EncodeMainPhase(runner, legalActions, me, handTracker, _maskedZeroShotCardIds);
        var rootPred = _inferencer.Evaluate(obs);

        // 当本回合已执行过 Gumbel 搜索且此刻仅剩唯一收尾动作 EndTurn 时，保留本回合搜索校准胜率 vMix，避免回放曲线在回合末发生裸网跳变
        bool preserveTurnSearchedWinRate = legalActions.Count == 1
            && legalActions[0].Kind == PlayerActionKind.EndTurn
            && _lastSearchedTurn == runner.State.TurnNumber
            && _lastSearchedPlayer == me;
        UpdateDiagnosticsFromPrediction(rootPred, runner.State, me, updateWinRate: !preserveTurnSearchedWinRate);

        if (legalActions.Count == 1)
            return 0;

        string foeClanName = runner.State.Players[1 - me].Leader?.Def?.Clan.Name;
        int actN = obs.ActionCount;
        var logPrior = NormalizeLogSoftmax(rootPred.PolicyLogits);
        var priorProbs = SoftmaxFromLog(logPrior);

        // 纯裸网络模式（0 搜索模拟、0 终局搜索、0 规则干预，严格检验 ReshadowNet 本体实力）
        if (_simulationBudget <= 0)
        {
            int argmax = Enumerable.Range(0, actN).MaxBy(i => logPrior[i]);
            RecordStepIfEnabled(runner.State, me, phaseFlag: 0, obs, priorProbs);
            return argmax;
        }
        var beliefDeck = BuildBeliefDeckTuples(rootPred.OpponentDeckPosterior, foeClanName);
        var slotBeliefs = BuildSlotBeliefs(rootPred, handTracker, runner.State, me, foeClanName);

        // 1. 纯内核精确当回合终局斩杀检测（仅检查真实引擎 Winner() == me，零启发式估值函数！若无确定性当回合胜利则完全不干预搜索！）
        if (_enableExactLethalVerifier && !runner.IsWaitingForInput)
        {
            int exactWinIdx = TryFindExactEngineTerminalWin(runner, legalActions, logPrior, me, stepSeed, beliefDeck, slotBeliefs, out var winChoices);
            if (exactWinIdx >= 0 && exactWinIdx < actN)
            {
                LastEvaluatedWinRate = 1.0f;
                _lastSearchedTurn = runner.State.TurnNumber;
                _lastSearchedPlayer = me;
                foreach (var ch in winChoices) _queuedVerifiedChoices.Enqueue(new PlannedChoice(ch, null, null, VerifiedChoiceSource.ExactTerminalWin));
                var winTarget = new float[actN];
                winTarget[exactWinIdx] = 1f;
                RecordStepIfEnabled(runner.State, me, phaseFlag: 0, obs, winTarget);
                return exactWinIdx;
            }
        }

        // 2. Gumbel-Top-m 根节点候选采样（按模拟预算自适应控制初始宽度 m <= max(2, budget/2)，杜绝首轮耗尽预算导致后续折半轮次饥饿跳过）
        var rng = new Random(stepSeed);
        int maxFeasibleM = _simulationBudget >= 4 ? Math.Max(2, _simulationBudget / 2) : 2;
        int m = Math.Min(actN, Math.Min(_maxSampledActions, maxFeasibleM));
        var gumbelNoise = new double[actN];
        var gumbelScores = new double[actN];
        for (int a = 0; a < actN; a++)
        {
            double g = _addGumbelNoise
                ? -Math.Log(-Math.Log(Math.Clamp(rng.NextDouble(), 1e-7, 1.0 - 1e-7))) * 0.50
                : 0.0;
            gumbelNoise[a] = g;
            gumbelScores[a] = logPrior[a] + g;
        }

        var activeCandidates = Enumerable.Range(0, actN)
            .OrderByDescending(a => gumbelScores[a])
            .Take(m)
            .ToList();
        int endTurnIdx = Enumerable.Range(0, actN).FirstOrDefault(i => legalActions[i].Kind == PlayerActionKind.EndTurn, -1);
        if (endTurnIdx >= 0 && !activeCandidates.Contains(endTurnIdx) && activeCandidates.Count >= 2)
            activeCandidates[^1] = endTurnIdx;

        var choiceStatsByAction = new Dictionary<int, Dictionary<int, ChoiceBranchStat>>();

        // 3. Sequential Halving + 批量叶节点 GPU/SIMD 评估
        var visitCounts = new int[actN];
        var qSums = new double[actN];
        int phases = Math.Max(1, (int)Math.Ceiling(Math.Log2(Math.Max(2, activeCandidates.Count))));
        int remainingBudget = _simulationBudget;
        int simCounter = 0;

        for (int phase = 0; phase < phases && activeCandidates.Count > 1 && remainingBudget > 0; phase++)
        {
            int perCand = Math.Max(1, remainingBudget / ((phases - phase) * activeCandidates.Count));
            var pendingLeafEvals = new List<(int ActionIdx, int ActivePlayerAtLeaf, EncodedObservation LeafObs)>();

            int phaseBaseRep = simCounter;
            simCounter += perCand;
            foreach (int aIdx in activeCandidates)
            {
                for (int r = 0; r < perCand && remainingBudget > 0; r++)
                {
                    remainingBudget--;
                    // Common Random Numbers (CRN): 同一轮采样下标 r 的所有候选动作面对完全相同的信念决定化世界，彻底消除不同随机对手手牌造成的方差淹没！
                    int worldRep = phaseBaseRep + r;
                    int wSeed = Seeds.Combine(stepSeed, 2000 + worldRep * 977);
                    var outcome = SimulateBeliefRolloutToLeaf(
                        runner, legalActions[aIdx], aIdx, me, wSeed, worldRep,
                        beliefDeck, slotBeliefs, choiceStatsByAction, handTracker);

                    if (outcome.TerminalValue.HasValue)
                    {
                        visitCounts[aIdx]++;
                        qSums[aIdx] += outcome.TerminalValue.Value;
                    }
                    else if (outcome.LeafObs != null)
                    {
                        pendingLeafEvals.Add((aIdx, outcome.LeafActivePlayer, outcome.LeafObs));
                    }
                    else
                    {
                        visitCounts[aIdx]++;
                        qSums[aIdx] += rootPred.WinScore;
                    }
                }
            }

            if (pendingLeafEvals.Count > 0)
            {
                var batchObs = pendingLeafEvals.Select(x => x.LeafObs).ToArray();
                var batchPreds = _inferencer.EvaluateBatch(batchObs);
                for (int i = 0; i < pendingLeafEvals.Count; i++)
                {
                    var item = pendingLeafEvals[i];
                    double v = item.ActivePlayerAtLeaf == me
                        ? batchPreds[i].WinScore
                        : 1.0 - batchPreds[i].WinScore;
                    visitCounts[item.ActionIdx]++;
                    qSums[item.ActionIdx] += v;
                }
            }

            int keepCount = Math.Max(1, (activeCandidates.Count + 1) / 2);
            if (phase == phases - 1) keepCount = 1;
            int maxVisitsNow = Math.Max(1, visitCounts.Max());
            double phaseScale = (DanihelkaCVisit + maxVisitsNow) * DanihelkaCScale;
            double phaseVMix = ComputeMixedValue(rootPred.WinScore, priorProbs, visitCounts, qSums);
            // 严格对齐 Danihelka et al. (ICLR 2022, Eq. 17, 20 & 24)：(c_visit + max_b N(b)) * c_scale 保持有界单调尺度，未访问动作填充混合价值 v_mix
            activeCandidates = activeCandidates
                .OrderByDescending(a => gumbelNoise[a] + logPrior[a] + (visitCounts[a] > 0 ? qSums[a] / visitCounts[a] : phaseVMix) * phaseScale)
                .Take(keepCount)
                .ToList();
        }

        // 4. Danihelka Completed Q-Values (Eq. 23-24)：对未访问动作填充 v_mix，根除根节点价值偏移导致的未搜索动作概率虚高
        int maxN = Math.Max(1, visitCounts.Max());
        double scale = (DanihelkaCVisit + maxN) * DanihelkaCScale;
        double vMix = ComputeMixedValue(rootPred.WinScore, priorProbs, visitCounts, qSums);
        LastEvaluatedWinRate = (float)Math.Clamp(vMix, 0.0, 1.0);
        _lastSearchedTurn = runner.State.TurnNumber;
        _lastSearchedPlayer = me;
        var completedLogits = new float[actN];
        for (int a = 0; a < actN; a++)
        {
            double qCompleted = visitCounts[a] > 0 ? qSums[a] / visitCounts[a] : vMix;
            completedLogits[a] = (float)(logPrior[a] + scale * qCompleted);
        }

        var improvedPolicy = SoftmaxFromLog(completedLogits);
        RecordStepIfEnabled(runner.State, me, phaseFlag: 0, obs, improvedPolicy);

        int chosen = activeCandidates.Count > 0
            ? activeCandidates[0]
            : Enumerable.Range(0, actN).MaxBy(a => completedLogits[a]);

        if (choiceStatsByAction.TryGetValue(chosen, out var cStats) && cStats.Count > 0)
        {
            var bestEntry = cStats.MaxBy(kv => kv.Value.ScoreSum / Math.Max(1, kv.Value.Visits));
            if (bestEntry.Value.BestSubSequence is { Count: > 0 } seq)
            {
                // 正键 = 单选逐候选 completed-Q；负键 = 多选组合分（组合本身无法用单候选 id 表达）。
                // 两条口径必须分开传出，否则多选的负键会在下游 branchScores.TryGetValue(distinct[i])
                // 处全部落空，标签退化成「先验 + 常数平移」= 裸先验，搜索白算。
                var meanMap = cStats
                    .Where(kv => kv.Key > 0)
                    .ToDictionary(kv => kv.Key, kv => kv.Value.ScoreSum / Math.Max(1, kv.Value.Visits));
                var comboMap = cStats
                    .Where(kv => kv.Key <= 0)
                    .ToDictionary(kv => kv.Key, kv => kv.Value.ScoreSum / Math.Max(1, kv.Value.Visits));

                if (comboMap.Count > 0)
                {
                    // 多选组合 → 逐候选边缘包含概率：P(候选被选入) = Σ_组合 P(组合) * (1{候选∈组合} / |组合|)
                    // 以组合 Completed-Q 的 softmax 为组合概率，严格归一化后作为 PhaseFlag=2 的监督目标。
                    var comboIds = comboMap.Keys.ToArray();
                    var comboLogits = comboIds.Select(k => (float)(comboMap[k] * ComboSoftmaxScale)).ToArray();
                    var comboProbs = SoftmaxFromLog(comboLogits);
                    var marginals = new Dictionary<int, double>();
                    var subSeqsByKey = new Dictionary<int, int[]>();
                    foreach (var kv in cStats)
                        if (kv.Value.BestSubSequence is { Count: > 0 } bs) subSeqsByKey[kv.Key] = bs[0];

                    for (int ci = 0; ci < comboIds.Length; ci++)
                    {
                        if (!subSeqsByKey.TryGetValue(comboIds[ci], out var pickIds) || pickIds.Length == 0) continue;
                        double share = comboProbs[ci] / pickIds.Length;
                        foreach (int pid in pickIds)
                            marginals[pid] = marginals.GetValueOrDefault(pid) + share;
                    }

                    // 落选候选仍要保留一丝先验语义，但主信息来自边缘概率；这里原样传出边缘概率，
                    // 由 AnswerPendingChoice 做最后的归一化与兜底。
                    _queuedVerifiedChoices.Enqueue(new PlannedChoice(seq[0], null, marginals, VerifiedChoiceSource.ComboEvaluated));
                }
                else
                {
                    _queuedVerifiedChoices.Enqueue(new PlannedChoice(seq[0], meanMap, null, VerifiedChoiceSource.BranchEvaluated));
                }
                for (int sIdx = 1; sIdx < seq.Count; sIdx++)
                    _queuedVerifiedChoices.Enqueue(new PlannedChoice(seq[sIdx], null, null, VerifiedChoiceSource.PriorOnly));
            }
        }

        return chosen;
    }

    private readonly record struct RolloutOutcome(
        double? TerminalValue,
        int LeafActivePlayer,
        EncodedObservation LeafObs);

    private RolloutOutcome SimulateBeliefRolloutToLeaf(
        MatchRunner realRunner,
        PlayerAction rootAction,
        int rootActionIdx,
        int me,
        int simSeed,
        int repIdx,
        IReadOnlyList<(CardDef Card, double ExpectedCopies)> beliefDeck,
        IReadOnlyList<HiddenSlotBelief> slotBeliefs,
        Dictionary<int, Dictionary<int, ChoiceBranchStat>> choiceStatsByAction,
        PublicHandTracker rootHandTracker = null)
    {
        if (realRunner.IsWaitingForInput)
            return new RolloutOutcome(null, me, null);

        var rootKey = ActionKey.From(rootAction);
        var baseClone = realRunner.State.CloneDeterminized(me, simSeed, beliefDeck, slotBeliefs);
        var simRunner = MatchRunner.AttachPlaying(baseClone, realRunner);
        var simTracker = rootHandTracker?.CloneForRollout();

        var clonedAct = Arena.SmartLegalActions(simRunner).FirstOrDefault(a => ActionKey.From(a) == rootKey);
        if (clonedAct == null)
            return new RolloutOutcome(0.0, me, null);

        // 若根动作会触发结算期抉择：
        //   - 对确定性候选池（如模式抉择/可见场面与手牌目标），跨多个决定化信念世界累计平均 Q 值后再选最优，杜绝仅凭 r=0 单一随机世界盲目锁死；
        //   - 对随机发现（DiscoverCard），在每个决定化世界上就地评估该世界实际刷出的候选卡，绝不把单一随机种子的 CardId 硬塞进真实对局预选队列！
        choiceStatsByAction.TryGetValue(rootActionIdx, out var existingStats);
        int existingEvalRounds = existingStats != null && existingStats.Count > 0 ? existingStats.Values.Max(x => x.Visits) : 0;
        if (existingEvalRounds < 3)
        {
            var probeState = baseClone.CloneFastExact(Seeds.Combine(simSeed, 11));
            var probeRunner = MatchRunner.AttachPlaying(probeState, simRunner);
            var probeAct = Arena.SmartLegalActions(probeRunner).FirstOrDefault(a => ActionKey.From(a) == rootKey);
            if (probeAct != null && probeRunner.Execute(probeAct) && probeRunner.PendingChoice is { } firstPrompt)
            {
                bool isRandomDiscover = firstPrompt.Kind == ChoiceKind.DiscoverCard;
                var distinct = firstPrompt.Candidates.Distinct().ToArray();
                // 单选与**多选**（如 Choose(2)/Choose(3) 双解、三选）都要评估：
                // 旧条件写死 MinSelect == 1，导致所有多选抉择在根部直接被跳过、退化为 0 搜索裸先验。
                bool isMultiPick = firstPrompt.MinSelect > 1;
                // 候选数超过分支宽度时，不能整个跳过根部评估：
                // 墓地选卡、全场选目标、满手弃牌这类抉择动辄十来个候选，
                // 一旦跳过就同时错过「根部搜索」和 PreAction 期的「AnswerPendingChoice 搜索」
                // （后者因 AttachPlaying 无法复现前置态），直接退化成 0 搜索裸先验。
                // 正确做法：先用策略网络先验筛出 Top-K，只对这 K 个做克隆评估。
                const int maxBranchWidth = 8;
                var evalCandidates = distinct.Length <= maxBranchWidth
                    ? distinct
                    : SelectPriorTopCandidates(probeRunner, firstPrompt, distinct, maxBranchWidth, simTracker);
                bool searchable = !isMultiPick
                    ? evalCandidates.Length > 1
                    : evalCandidates.Length > firstPrompt.MinSelect;
                if (searchable && (existingEvalRounds < 3 || isRandomDiscover))
                {
                    double bestBranchScore = double.NegativeInfinity;
                    MatchRunner winningBranchRunner = null;
                    PublicHandTracker winningBranchTracker = null;

                    if (!isRandomDiscover && existingStats == null)
                    {
                        existingStats = new Dictionary<int, ChoiceBranchStat>(distinct.Length);
                        choiceStatsByAction[rootActionIdx] = existingStats;
                    }

                    // 单选枚举单元素；多选枚举「最小合法组合」：从先验最高的开始取 MinSelect 个。
                    // 这把 Choose(2)/Choose(3) 这类抉择真正纳入评估，而不是被 MinSelect 校验静默丢弃。
                    //
                    // 关键：`existingStats` 的键是**单个候选 id**（下游 AnswerPendingChoice 按
                    // branchScores.TryGetValue(distinct[i]) 逐候选取 Q）。多选组合无法用单 id 表达，
                    // 若拿组合里的任一元素当键，[2,3] 与 [2,4] 会共用同一个 key，评分互相污染。
                    // 因此多选一律**不写入** existingStats，只用于选出胜出分支（bestBranchRunner）；
                    // 单选的统计口径保持原样。
                    // SeedKey 与 StatKey 是两件事，必须分开：
                    //   * SeedKey 决定用哪个决定化世界（每个候选必须唯一，多选也同理，否则同世界比较低估方差）；
                    //   * StatKey 是 existingStats 的键，下游 AnswerPendingChoice 用 branchScores.TryGetValue(distinct[i])
                    //     逐候选 id 取 Q，因此必须是真实候选 id。
                    // 候选 id 恒为正，故用负键承载多选组合：既不与逐候选查询冲突，又能把胜出组合的
                    // BestSubSequence 传播出去（否则多选即便搜过，结果也传不回 AnswerPendingChoice）。
                    var pickCandidates = new List<(int[] Pick, int StatKey, bool RecordStats, int SeedKey)>();
                    if (!isMultiPick)
                    {
                        foreach (int candId in evalCandidates) pickCandidates.Add((new[] { candId }, candId, true, candId));
                    }
                    else
                    {
                        // 多选播种组合必须按**网络先验**挑选，而不是按候选 id 原始顺序盲取：
                        // 候选顺序由内核枚举决定，与网络判断无关，盲取等于把最差组合当作基准。
                        // 这里用 firstPrompt 的编码后 logits 排序，取先验最高的 MinSelect 个。
                        int need = Math.Min(firstPrompt.MinSelect, evalCandidates.Length);
                        var ordered = SelectPriorTopCandidates(probeRunner, firstPrompt, distinct, need, simTracker);
                        pickCandidates.Add((ordered, ComboStatKey(ordered), true, ComboSeedKey(ordered)));
                        // 逐个替换组合内的元素，覆盖「换掉其中一个」的主要变体。
                        for (int slot = 0; slot < ordered.Length && pickCandidates.Count < 8; slot++)
                        {
                            // 替换候选同样取自先验筛后的 evalCandidates：
                            // 从全量 distinct 里随便换进来一个低先验候选，评估的就不是「最优组合的邻域」了。
                            foreach (int alt in evalCandidates)
                            {
                                if (pickCandidates.Count >= 8) break;
                                if (ordered.Contains(alt)) continue;
                                var variant = (int[])ordered.Clone();
                                variant[slot] = alt;
                                var sorted = variant.OrderBy(x => x).ToArray();
                                // 上一版用「位置常量 -1 / -2…」当 StatKey、「ids 求和」当 SeedKey：
                                //   · 位置常量让不同决定化世界里**内容不同**的组合共用同一个统计桶，
                                //     它们的 Q 被混在一起取平均，等于用一批互相抵消的样本评一个组合；
                                //   · 求和会撞键（{1,4} 与 {2,3} 同和），两个组合被塞进同一个决定化世界，
                                //     违背 CRN「每个候选一个独立世界」的前提，系统性低估方差。
                                // 改为按组合内容派生稳定键：内容相同才同世界同统计桶。
                                pickCandidates.Add((sorted, ComboStatKey(sorted), true, ComboSeedKey(sorted)));
                            }
                        }
                    }

                    foreach (var (pick, statKey, recordStats, seedKey) in pickCandidates)
                    {
                        var bState = baseClone.CloneFastExact(Seeds.Combine(simSeed, 30 + seedKey));
                        var bRunner = MatchRunner.AttachPlaying(bState, simRunner);
                        var bTracker = simTracker?.CloneForRollout();
                        var bAct = Arena.SmartLegalActions(bRunner).FirstOrDefault(a => ActionKey.From(a) == rootKey);
                        if (bAct == null || !bRunner.Execute(bAct)) continue;
                        if (bRunner.PendingChoice is { } bp && !bRunner.SubmitChoice(bp.ChoiceId, pick) && bRunner.Phase != MatchPhase.Finished)
                            continue;
                        var chSeq = new List<int[]> { pick };
                        SettlePendingChoicesWithNet(bRunner, chSeq, bTracker, me);

                        double sc = QuickEvaluateAfterRootChoice(bRunner, me, bTracker);
                        if (!isRandomDiscover && recordStats)
                        {
                            if (!existingStats!.TryGetValue(statKey, out var stat))
                            {
                                stat = new ChoiceBranchStat();
                                existingStats[statKey] = stat;
                            }
                            stat.ScoreSum += sc;
                            stat.Visits++;
                            // 只有真正刷新历史最好分时才替换最优子序列。
                            // 用 ??= 或按「本世界局部最优」赋值都会被后续世界的第一个分支顶掉。
                            if (sc > stat.BestSubScore)
                            {
                                stat.BestSubScore = sc;
                                stat.BestSubSequence = chSeq;
                            }
                        }
                        if (sc > bestBranchScore)
                        {
                            bestBranchScore = sc;
                            winningBranchRunner = bRunner;
                            winningBranchTracker = bTracker;
                        }
                    }

                    if (winningBranchRunner != null)
                    {
                        simRunner = winningBranchRunner;
                        simTracker = winningBranchTracker;
                        goto AfterRootExecuted;
                    }
                }
            }
        }

        if (!simRunner.Execute(clonedAct))
            return new RolloutOutcome(0.0, me, null);

        if (existingStats is { Count: > 0 } && simRunner.PendingChoice is { } curPrompt
            && curPrompt.Kind != ChoiceKind.DiscoverCard)
        {
            // 单选统计的键是真实候选 id（>0）；多选统计的键是负键（组合无法用单候选 id 表达）。
            // 旧实现只匹配 Candidates.Contains(kv.Key)，负键恒假 —— 多选在第 4 轮之后的推演里
            // 永远用不上前 3 轮已经搜出的最优组合，等于每轮重新盲目枚举。
            // 这里改为两种口径都接受：正键命中候选池，负键则要求其组合全部落在候选池内。
            var validEntry = existingStats
                .Where(kv => kv.Value.Visits > 0
                    && (kv.Key > 0
                        ? curPrompt.Candidates.Contains(kv.Key)
                        : (kv.Value.BestSubSequence is { Count: > 0 } bs0
                           && bs0[0].Length >= curPrompt.MinSelect && bs0[0].Length <= curPrompt.MaxSelect
                           && bs0[0].All(id => curPrompt.Candidates.Contains(id)))))
                .OrderByDescending(kv => kv.Value.ScoreSum / Math.Max(1, kv.Value.Visits))
                .FirstOrDefault();
            if (validEntry.Value?.BestSubSequence is { Count: > 0 } preSeq)
            {
                foreach (var ch in preSeq)
                    if (simRunner.PendingChoice is { } p
                        && ch.Length >= p.MinSelect && ch.Length <= p.MaxSelect
                        && ch.All(id => p.Candidates.Contains(id)))
                        simRunner.SubmitChoice(p.ChoiceId, ch);
            }
        }
        else if (simRunner.PendingChoice is { Kind: ChoiceKind.DiscoverCard } discPrompt
            && discPrompt.MinSelect == 1 && discPrompt.MaxSelect == 1)
        {
            var dList = discPrompt.Candidates.Distinct().ToArray();
            double bestD = double.NegativeInfinity;
            MatchRunner bestDiscRunner = null;
            PublicHandTracker bestDiscTracker = null;
            foreach (int cid in dList)
            {
                var dState = simRunner.State.CloneFastExact(Seeds.Combine(simSeed, 55 + cid));
                var dRunner = MatchRunner.AttachPlaying(dState, simRunner);
                var dTracker = simTracker?.CloneForRollout();
                if (dRunner.PendingChoice is { } dp && !dRunner.SubmitChoice(dp.ChoiceId, [cid]) && dRunner.Phase != MatchPhase.Finished)
                    continue;
                SettlePendingChoicesWithNet(dRunner, null, dTracker, me);
                double sc = QuickEvaluateAfterRootChoice(dRunner, me, dTracker);
                if (sc > bestD) { bestD = sc; bestDiscRunner = dRunner; bestDiscTracker = dTracker; }
            }
            if (bestDiscRunner != null)
            {
                simRunner = bestDiscRunner;
                simTracker = bestDiscTracker;
            }
        }
        SettlePendingChoicesWithNet(simRunner, null, simTracker, me);

    AfterRootExecuted:
        var simState = simRunner.State;
        simTracker?.Sync(simState);
        int w = simState.Winner();
        if (w == me) return new RolloutOutcome(1.0, me, null);
        if (w == 1 - me) return new RolloutOutcome(0.0, me, null);
        if (w == -2) return new RolloutOutcome(0.5, me, null);

        // 1. 继续推演己方本回合剩余连招（由无锁 SIMD ReshadowNet 驱动，放宽微动作步数上限防止多随从场面被提前截断）
        var rng = repIdx > 0 ? new Random(Seeds.Combine(simSeed, 911)) : null;
        int maxMySteps = _simulationBudget >= 8 ? 10 : 6;
        int mySteps = 0;
        bool myChoseEndTurn = false;
        while (simRunner.Phase == MatchPhase.Playing && simRunner.ActivePlayer == me && mySteps++ < maxMySteps)
        {
            if (simRunner.PendingChoice != null)
            {
                SettlePendingChoicesWithNet(simRunner, null, simTracker, me);
                simTracker?.Sync(simState);
                continue;
            }
            var acts = Arena.SmartLegalActions(simRunner);
            if (acts.Count == 0) break;
            if (acts.Count == 1)
            {
                if (acts[0].Kind == PlayerActionKind.EndTurn) myChoseEndTurn = true;
                if (!simRunner.Execute(acts[0]) || acts[0].Kind == PlayerActionKind.EndTurn) break;
                simTracker?.Sync(simState);
                continue;
            }

            simTracker?.Sync(simState);
            var subObs = _encoder.EncodeMainPhase(simRunner, acts, me, simTracker, _maskedZeroShotCardIds);
            var subPred = _inferencer.Evaluate(subObs);
            int nextIdx = rng == null
                ? Enumerable.Range(0, subObs.ActionCount).MaxBy(i => subPred.PolicyLogits[i])
                : Enumerable.Range(0, subObs.ActionCount).MaxBy(i => subPred.PolicyLogits[i] + (rng.NextDouble() - 0.5) * 0.55);

            var nextAct = acts[nextIdx];
            if (nextAct.Kind == PlayerActionKind.EndTurn)
                myChoseEndTurn = true;
            if (!simRunner.Execute(nextAct) || nextAct.Kind == PlayerActionKind.EndTurn)
                break;
            SettlePendingChoicesWithNet(simRunner, null, simTracker, me);
            simTracker?.Sync(simState);
            w = simState.Winner();
            if (w == me) return new RolloutOutcome(1.0, me, null);
            if (w == 1 - me) return new RolloutOutcome(0.0, me, null);
        }

        // 若因达到步数上限被截断（非策略主动选择 EndTurn），补完场上非潜伏随从的无损直击，防止多铺场回合随从罚站误判
        if (!myChoseEndTurn && simRunner.Phase == MatchPhase.Playing && simRunner.ActivePlayer == me)
        {
            FlushFreeFaceAttacks(simRunner, me, simTracker, me);
            w = simState.Winner();
            if (w == me) return new RolloutOutcome(1.0, me, null);
            if (w == 1 - me) return new RolloutOutcome(0.0, me, null);
        }

        if (simRunner.Phase == MatchPhase.Playing && simRunner.ActivePlayer == me && !simRunner.IsWaitingForInput)
        {
            var endAct = simRunner.GetLegalActions().FirstOrDefault(a => a.Kind == PlayerActionKind.EndTurn);
            if (endAct != null)
            {
                simRunner.Execute(endAct);
                SettlePendingChoicesWithNet(simRunner, null, simTracker, me);
                simTracker?.Sync(simState);
            }
        }

        w = simState.Winner();
        if (w == me) return new RolloutOutcome(1.0, me, null);
        if (w == 1 - me) return new RolloutOutcome(0.0, me, null);
        if (w == -2) return new RolloutOutcome(0.5, me, null);

        // 2. 对称神经网络对手响应推演（Symmetric Neural Opponent Rollout）：
        //    支持多随从合力斩杀（含进化补伤）判定与回合末未攻击随从收尾直击，彻底消除 maxFoeSteps=4 截断导致的敌方场攻漏算！
        int maxFoeSteps = _simulationBudget >= 8 ? 10 : 6;
        int foe = 1 - me;
        int foeSteps = 0;
        while (simRunner.Phase == MatchPhase.Playing && simRunner.ActivePlayer == foe && foeSteps++ < maxFoeSteps)
        {
            if (simRunner.PendingChoice != null)
            {
                SettlePendingChoicesWithNet(simRunner, null, simTracker, me);
                simTracker?.Sync(simState);
                continue;
            }
            var fActs = Arena.SmartLegalActions(simRunner);
            if (fActs.Count == 0) break;
            if (fActs.Count == 1)
            {
                if (!simRunner.Execute(fActs[0]) || fActs[0].Kind == PlayerActionKind.EndTurn) break;
                simTracker?.Sync(simState);
                continue;
            }

            var boardKillStep = TrySelectImmediateBoardLethalAction(simState, fActs, defender: me);
            PlayerAction chosenFoeAct;
            if (boardKillStep != null)
            {
                chosenFoeAct = boardKillStep;
            }
            else
            {
                var fObs = _encoder.EncodeMainPhase(simRunner, fActs, foe, null, _maskedZeroShotCardIds);
                var fPred = _inferencer.Evaluate(fObs);
                int fIdx = Enumerable.Range(0, fObs.ActionCount).MaxBy(i => fPred.PolicyLogits[i]);
                chosenFoeAct = fActs[fIdx];
            }

            if (chosenFoeAct.Kind == PlayerActionKind.EndTurn)
            {
                FlushFreeFaceAttacks(simRunner, foe, simTracker, me);
                w = simState.Winner();
                if (w == me) return new RolloutOutcome(1.0, me, null);
                if (w == 1 - me) return new RolloutOutcome(0.0, me, null);
                var realEnd = simRunner.GetLegalActions().FirstOrDefault(a => a.Kind == PlayerActionKind.EndTurn);
                if (realEnd != null) simRunner.Execute(realEnd);
                SettlePendingChoicesWithNet(simRunner, null, simTracker, me);
                simTracker?.Sync(simState);
                break;
            }

            if (!simRunner.Execute(chosenFoeAct))
                break;
            SettlePendingChoicesWithNet(simRunner, null, simTracker, me);
            simTracker?.Sync(simState);
            w = simState.Winner();
            if (w == me) return new RolloutOutcome(1.0, me, null);
            if (w == 1 - me) return new RolloutOutcome(0.0, me, null);
        }

        // 确保敌方回合完整收束进入我方下回合起点 (ActivePlayer == me, pp == max_pp)，并在结束前补齐敌方未出击随从直击
        if (simRunner.Phase == MatchPhase.Playing && simRunner.ActivePlayer == foe && !simRunner.IsWaitingForInput)
        {
            FlushFreeFaceAttacks(simRunner, foe, simTracker, me);
            w = simState.Winner();
            if (w == me) return new RolloutOutcome(1.0, me, null);
            if (w == 1 - me) return new RolloutOutcome(0.0, me, null);

            var foeEnd = simRunner.GetLegalActions().FirstOrDefault(a => a.Kind == PlayerActionKind.EndTurn);
            if (foeEnd != null)
            {
                simRunner.Execute(foeEnd);
                SettlePendingChoicesWithNet(simRunner, null, simTracker, me);
                simTracker?.Sync(simState);
            }
        }

        w = simState.Winner();
        if (w == me) return new RolloutOutcome(1.0, me, null);
        if (w == 1 - me) return new RolloutOutcome(0.0, me, null);
        if (w == -2) return new RolloutOutcome(0.5, me, null);

        // 10 费终盘双回合桥接展开：当进入 10 费满费回合且预算充足时，继续展开最多 3 步己方高费连招（如 9 费憋 0 费超越 -> 10 费深渊换牌库开超越），使价值头直接观测爆发后盘面！
        if (_simulationBudget >= 10 && simRunner.Phase == MatchPhase.Playing && simRunner.ActivePlayer == me
            && simState.ReadCounter(me, simState.Schema.Counter("max_pp")) >= 10)
        {
            int ntSteps = 0;
            while (simRunner.Phase == MatchPhase.Playing && simRunner.ActivePlayer == me && ntSteps++ < 3)
            {
                if (simRunner.PendingChoice != null) { SettlePendingChoicesWithNet(simRunner, null, simTracker, me); simTracker?.Sync(simState); continue; }
                var ntActs = Arena.SmartLegalActions(simRunner);
                if (ntActs.Count <= 1) break;
                simTracker?.Sync(simState);
                var ntObs = _encoder.EncodeMainPhase(simRunner, ntActs, me, simTracker, _maskedZeroShotCardIds);
                var ntPred = _inferencer.Evaluate(ntObs);
                int ntIdx = Enumerable.Range(0, ntObs.ActionCount).MaxBy(i => ntPred.PolicyLogits[i]);
                if (ntActs[ntIdx].Kind == PlayerActionKind.EndTurn || !simRunner.Execute(ntActs[ntIdx])) break;
                SettlePendingChoicesWithNet(simRunner, null, simTracker, me);
                simTracker?.Sync(simState);
                w = simState.Winner();
                if (w == me) return new RolloutOutcome(1.0, me, null);
                if (w == 1 - me) return new RolloutOutcome(0.0, me, null);
            }
        }

        if (simRunner.Phase == MatchPhase.Playing && !simRunner.IsWaitingForInput)
        {
            int active = simRunner.ActivePlayer;
            var leafActs = Arena.SmartLegalActions(simRunner);
            if (leafActs.Count > 0)
            {
                if (active == me) simTracker?.Sync(simState);
                var leafObs = _encoder.EncodeMainPhase(simRunner, leafActs, active, active == me ? simTracker : null, _maskedZeroShotCardIds);
                return new RolloutOutcome(null, active, leafObs);
            }
        }
        return new RolloutOutcome(null, me, null);
    }

    private double QuickEvaluateAfterRootChoice(MatchRunner bRunner, int me, PublicHandTracker tracker = null)
    {
        var st = bRunner.State;
        tracker?.Sync(st);
        int w = st.Winner();
        if (w == me) return 1.0;
        if (w == 1 - me) return 0.0;

        // 若本回合无可再出牌/攻击动作（将移交敌方回合），用真实克隆引擎检验敌方是否具备确定性场面直击斩杀（返回真实终局 0.0，零人工魔数）
        if (bRunner.Phase == MatchPhase.Playing && !bRunner.IsWaitingForInput)
        {
            var curActs = Arena.SmartLegalActions(bRunner);
            bool onlyEndTurnLeft = curActs.All(a => a.Kind == PlayerActionKind.EndTurn);
            if (onlyEndTurnLeft && bRunner.ActivePlayer == me)
            {
                var endState = st.CloneFastExact(77);
                var endRunner = MatchRunner.AttachPlaying(endState, bRunner);
                var endAct = endRunner.GetLegalActions().FirstOrDefault(a => a.Kind == PlayerActionKind.EndTurn);
                if (endAct != null && endRunner.Execute(endAct))
                {
                    SettlePendingChoicesWithNet(endRunner, null, tracker?.CloneForRollout(), me);
                    FlushFreeFaceAttacks(endRunner, 1 - me, null, me);
                    if (endRunner.State.Winner() == 1 - me)
                        return 0.0;
                }
            }

            int active = bRunner.ActivePlayer;
            if (curActs.Count > 0)
            {
                var obs = _encoder.EncodeMainPhase(bRunner, curActs, active, active == me ? tracker : null, _maskedZeroShotCardIds);
                float v = _inferencer.Evaluate(obs).WinScore;
                return active == me ? v : 1.0 - v;
            }
        }
        return 0.5;
    }

    /// <summary>
    /// 纯内核有界当回合精确胜负树搜索（Exact Terminal Win Check）：
    ///   - 完全不使用任何人工局面打分公式！仅检验真实 KernelV3 引擎是否在本回合达到 Winner() == me！
    ///   - 若路径上涉及随机抽牌，强制在独立随机种子决定化世界上二次复核以排除神抽幻觉；
    ///   - 若本回合不存在 100% 确定性斩杀，立即返回 -1，对主策略不做任何偏置修改。
    /// </summary>
    private static double ComputeMixedValue(float rootValue, float[] priorProbs, int[] visitCounts, double[] qSums)
    {
        int totalN = 0;
        double visitedPriorSum = 0.0;
        double weightedQSum = 0.0;
        for (int i = 0; i < visitCounts.Length && i < priorProbs.Length; i++)
        {
            if (visitCounts[i] <= 0) continue;
            totalN += visitCounts[i];
            double p = priorProbs[i];
            visitedPriorSum += p;
            weightedQSum += p * (qSums[i] / visitCounts[i]);
        }
        if (totalN <= 0 || visitedPriorSum <= 1e-8)
            return rootValue;
        double empiricalMeanQ = weightedQSum / visitedPriorSum;
        return (rootValue + totalN * empiricalMeanQ) / (1.0 + totalN);
    }

    private static PlayerAction TrySelectImmediateBoardLethalAction(
        BattleState state,
        IReadOnlyList<PlayerAction> legalActions,
        int defender)
    {
        var defLeader = state.Players[defender].Leader;
        if (defLeader == null) return null;
        bool has(RuntimeEntity e, string k) => e != null && state.HasEffectiveKeyword(e, state.Schema.Keyword(k));
        if (has(defLeader, "immune_damage") || has(defLeader, "immune_combat_damage")
            || has(defLeader, "damage_cap") || state.QueryDamageModifiers(defLeader).Any())
            return null;

        var faceAttacks = legalActions
            .Where(a => a.Kind == PlayerActionKind.Attack && a.Target?.Zone == ZoneRef.Leader && a.Subject != null)
            .Select(a => (Action: a, Dmg: has(a.Subject, "combat_damage_by_life") ? Math.Max(0, a.Subject.Life) : Math.Max(0, a.Subject.Attack)))
            .OrderBy(x => x.Dmg)
            .ToArray();
        if (faceAttacks.Length == 0) return null;

        bool barrier = has(defLeader, "barrier");
        int totalDmg = faceAttacks.Sum(x => x.Dmg) - (barrier ? faceAttacks[0].Dmg : 0);
        if (totalDmg >= defLeader.Life)
            return barrier ? faceAttacks[0].Action : faceAttacks[^1].Action;

        // 若单次手动进化/超进化已有可打脸随从即可补齐斩杀，优先进化该随从
        var faceAttackerIds = faceAttacks.Select(x => x.Action.Subject.EntityId).ToHashSet();
        var bestEvo = legalActions
            .Where(a => a.Subject != null && faceAttackerIds.Contains(a.Subject.EntityId)
                && a.Kind is PlayerActionKind.SuperEvolve or PlayerActionKind.Evolve)
            .Select(a => (Action: a, Bonus: a.Kind == PlayerActionKind.SuperEvolve ? 3 : 2))
            .OrderByDescending(x => x.Bonus)
            .FirstOrDefault();
        if (bestEvo.Action != null && totalDmg + bestEvo.Bonus >= defLeader.Life)
            return bestEvo.Action;

        return null;
    }

    private void FlushFreeFaceAttacks(MatchRunner runner, int activePlayer, PublicHandTracker tracker, int trackerOwner = -1)
    {
        var st = runner.State;
        var ambushKw = st.Schema.Keyword("ambush");
        var byLifeKw = st.Schema.Keyword("combat_damage_by_life");
        var barrierKw = st.Schema.Keyword("barrier");
        int guard = 0;
        while (runner.Phase == MatchPhase.Playing && runner.ActivePlayer == activePlayer && !runner.IsWaitingForInput && guard++ < 6)
        {
            int foeId = 1 - activePlayer;
            bool foeHasBarrier = st.Players[foeId].Leader != null
                && st.HasEffectiveKeyword(st.Players[foeId].Leader, barrierKw);

            int DamageOf(PlayerAction a)
            {
                var s = a.Subject;
                return s != null && st.HasEffectiveKeyword(s, byLifeKw) ? Math.Max(0, s.Life) : Math.Max(0, s?.Attack ?? 0);
            }

            var faceActs = runner.GetLegalActions()
                .Where(a => a.Kind == PlayerActionKind.Attack
                    && a.Target?.Zone == ZoneRef.Leader
                    && a.Subject != null
                    && (a.Subject.Attack > 0 || (a.Subject.Life > 0 && st.HasEffectiveKeyword(a.Subject, byLifeKw)))
                    && !st.HasEffectiveKeyword(a.Subject, ambushKw))
                .ToArray();
            if (faceActs.Length == 0) break;

            // 敌方主战者带屏障时，屏障总共只吃一张牌的伤害：
            // 必须让**最小伤害**的随从去撞屏障，把高伤随从留给屏障破碎之后。
            // 旧实现取 GetLegalActions() 的第一个动作（枚举顺序），等于随机挑一个随从去喂屏障，
            // 在「[8/8, 1/1] vs 屏障 + 8 血」这类局面下会把 8 点伤害白白喂掉，
            // 使 QuickEvaluateAfterRootChoice 里的叫杀判定系统性偏乐观。
            var faceAct = foeHasBarrier
                ? faceActs.OrderBy(DamageOf).First()
                : faceActs[0];

            if (!runner.Execute(faceAct))
                break;
            SettlePendingChoicesWithNet(runner, null, tracker, trackerOwner);
            tracker?.Sync(st);
        }
    }

    private CardLethalPotential GetLethalPotential(CardDef card)
    {
        if (card == null) return default;
        if (_lethalCache.TryGetValue(card.CardId, out var cached)) return cached;

        bool specialWin = false, deckReplace = false, costRed = false;
        bool hasStorm = false, grantsAllyStorm = false, multiAtk = false, draws = false, cheatsToBoard = false;
        int minAltCost = card.BaseCost;
        int burnUpper = 0, atkBuffUpper = 0, spawnStormUpper = 0;

        foreach (var kw in card.InnateKeywords ?? Array.Empty<SymbolId<KeywordTag>>())
        {
            if (!kw.IsValid) continue;
            if (string.Equals(kw.Name, "storm", StringComparison.OrdinalIgnoreCase)) hasStorm = true;
            if (string.Equals(kw.Name, "max_attacks_per_turn", StringComparison.OrdinalIgnoreCase)) multiAtk = true;
        }

        int ScanNodes(IReadOnlyList<EffectNode> nodes, int depth)
        {
            if (nodes == null || depth > 8) return 0;
            int localBurn = 0;
            foreach (var n in nodes)
            {
                switch (n)
                {
                    case WinMatchNode or GrantExtraTurnNode:
                        specialWin = true;
                        break;
                    case AdjustLifeNode adj:
                        if (adj.Target == null || adj.Target.Owner != ZoneScope.Self)
                            specialWin = true;
                        break;
                    case ReplaceDeckNode:
                        deckReplace = true;
                        break;
                    case ModifyCostNode cm:
                        if (cm.Op != CostModOp.Add || (cm.Value is { Op: NumOp.Const } cv && cv.Value < 0))
                            costRed = true;
                        break;
                    case ResetAttackNode:
                        multiAtk = true;
                        break;
                    case ModifyKeywordNode kwMod when kwMod.Op == KeywordOp.Grant:
                    {
                        string kn = kwMod.Keyword.Name ?? "";
                        if (string.Equals(kn, "storm", StringComparison.OrdinalIgnoreCase))
                        {
                            hasStorm = true;
                            if (kwMod.Target is not { SourceKind: TargetSourceKind.Slot, Slot: TargetSpec.SlotSelf })
                                grantsAllyStorm = true;
                        }
                        else if (string.Equals(kn, "max_attacks_per_turn", StringComparison.OrdinalIgnoreCase))
                        {
                            multiAtk = true;
                        }
                        break;
                    }
                    case DealDamageNode dmg:
                    {
                        bool onlyEnemyBoard = dmg.Target is { Zone: ZoneRef.Board, IncludeLeader: false };
                        bool onlySelf = dmg.Target is { Owner: ZoneScope.Self };
                        if (!onlyEnemyBoard && !onlySelf)
                            localBurn += dmg.Amount is { Op: NumOp.Const } c ? Math.Max(0, c.Value) : 20;
                        break;
                    }
                    case ModifyStatsNode st:
                    {
                        if (st.Op == StatModOp.Set && st.Target?.Owner == ZoneScope.Opponent
                            && (st.Target.Zone == ZoneRef.Leader || st.Target.IncludeLeader))
                        {
                            specialWin = true;
                        }
                        else if (st.Attack != null || st.Life != null)
                        {
                            int mult = st.Target?.Mode == SelectMode.All ? 5 : 1;
                            int atkAdd = st.Attack is { Op: NumOp.Const } ac ? Math.Max(0, ac.Value) : (st.Attack != null ? 10 : 0);
                            int lifeAdd = st.Life is { Op: NumOp.Const } lc ? Math.Max(0, lc.Value) : (st.Life != null ? 6 : 0);
                            int bestStatAdd = Math.Max(atkAdd, lifeAdd);
                            if (bestStatAdd > 0) atkBuffUpper += bestStatAdd * mult;
                        }
                        break;
                    }
                    case MoveZoneNode mv:
                        if (mv.ToZone == ZoneRef.Hand && mv.Target?.Zone == ZoneRef.Deck && mv.Target.Owner == ZoneScope.Self)
                            draws = true;
                        else if (mv.ToZone == ZoneRef.Board && mv.Target?.Owner == ZoneScope.Self)
                            cheatsToBoard = true;
                        break;
                    case SpawnCardNode sp when sp.ToOwner == ZoneScope.Self && sp.ToZone is ZoneRef.Board or ZoneRef.Hand:
                    {
                        int cnt = sp.Count is { Op: NumOp.Const, Value: > 0 } sc ? Math.Min(5, sc.Value) : 5;
                        if (sp.SourceKind == CardSourceKind.CardId && sp.CardId > 0 && _pool != null
                            && _pool.AllCards.TryGetValue(sp.CardId, out var tokDef))
                        {
                            bool tokStorm = (tokDef.InnateKeywords?.Any(k => string.Equals(k.Name, "storm", StringComparison.OrdinalIgnoreCase)) ?? false)
                                || (tokDef.Abilities?.Any(ab => ab.Body?.OfType<ModifyKeywordNode>().Any(km => km.Op == KeywordOp.Grant && string.Equals(km.Keyword.Name, "storm", StringComparison.OrdinalIgnoreCase)) ?? false) ?? false);
                            if (tokStorm)
                                spawnStormUpper += cnt * Math.Max(1, Math.Max(tokDef.BaseAttack, tokDef.BaseLife) + 2);
                            if (depth <= 4 && tokDef.Abilities != null)
                            {
                                foreach (var tAb in tokDef.Abilities)
                                    if (tAb?.Body != null)
                                        localBurn += cnt * ScanNodes(tAb.Body, depth + 2);
                            }
                        }
                        else if (sp.SourceKind != CardSourceKind.CardId && sp.ToZone == ZoneRef.Board)
                        {
                            cheatsToBoard = true;
                            spawnStormUpper += cnt * 8;
                        }
                        break;
                    }
                    case TransformNode tn:
                    {
                        if (tn.IntoCardId > 0 && _pool != null && _pool.AllCards.TryGetValue(tn.IntoCardId, out var intoDef) && depth <= 4)
                        {
                            bool intoStorm = intoDef.InnateKeywords?.Any(k => string.Equals(k.Name, "storm", StringComparison.OrdinalIgnoreCase)) ?? false;
                            if (intoStorm)
                                spawnStormUpper += Math.Max(1, Math.Max(intoDef.BaseAttack, intoDef.BaseLife) + 2);
                            if (intoDef.Abilities != null)
                                foreach (var iAb in intoDef.Abilities)
                                    if (iAb?.Body != null)
                                        localBurn += ScanNodes(iAb.Body, depth + 2);
                        }
                        else
                        {
                            spawnStormUpper += 6;
                            localBurn += 4;
                        }
                        break;
                    }
                    case InvokeAbilityNode:
                        cheatsToBoard = true;
                        localBurn += 8;
                        spawnStormUpper += 8;
                        break;
                    case MacroNode mac:
                    {
                        string mn = mac.Macro.Name ?? "";
                        if (mn.Contains("draw", StringComparison.OrdinalIgnoreCase)) draws = true;
                        if (mn.Contains("damage", StringComparison.OrdinalIgnoreCase)) localBurn += 10;
                        if (mn.Contains("reanimate", StringComparison.OrdinalIgnoreCase))
                        {
                            cheatsToBoard = true;
                            spawnStormUpper += 10;
                            localBurn += 6;
                        }
                        break;
                    }
                    case ConditionalNode cond:
                        localBurn += Math.Max(ScanNodes(cond.Then, depth + 1), ScanNodes(cond.Else, depth + 1));
                        break;
                    case BranchModeNode br:
                        foreach (var opt in br.Options ?? Array.Empty<IReadOnlyList<EffectNode>>())
                            localBurn += ScanNodes(opt, depth + 1);
                        break;
                    case LoopNode lp:
                    {
                        int mult = lp.Count is { Op: NumOp.Const, Value: > 0 } lc ? Math.Min(10, lc.Value) : 6;
                        localBurn += mult * ScanNodes(lp.Body, depth + 1);
                        break;
                    }
                    case GrantAbilityNode ga when ga.Granted?.Body != null:
                        localBurn += ScanNodes(ga.Granted.Body, depth + 1);
                        break;
                }
            }
            return localBurn;
        }

        void ScanDef(CardDef sub)
        {
            if (sub?.Abilities == null) return;
            foreach (var ab in sub.Abilities)
            {
                if (ab?.Body == null) continue;
                if (ab.Trigger?.Event == CoreEvent.OnSpellboost) costRed = true;
                burnUpper += ScanNodes(ab.Body, 0);
            }
        }

        ScanDef(card);
        foreach (var acc in card.AccelerateDefs ?? Array.Empty<CardDef>())
        {
            if (acc != null) { minAltCost = Math.Min(minAltCost, acc.BaseCost); ScanDef(acc); }
        }
        if (card.CrystallizeDef != null)
        {
            minAltCost = Math.Min(minAltCost, card.CrystallizeDef.BaseCost);
            ScanDef(card.CrystallizeDef);
        }
        ScanDef(card.CrestDef);
        if (_pool != null && card.PlayVariants is { Count: > 0 })
        {
            foreach (var pv in card.PlayVariants)
                if (_pool.AllCards.TryGetValue(pv.CardId, out var vDef) && vDef.CardId != card.CardId)
                    ScanDef(vDef);
        }

        var res = new CardLethalPotential(
            specialWin, deckReplace, costRed, hasStorm, grantsAllyStorm, multiAtk, draws, cheatsToBoard,
            minAltCost, Math.Min(30, burnUpper), Math.Min(25, atkBuffUpper), Math.Min(25, spawnStormUpper));
        if (card.CardId > 0) _lethalCache[card.CardId] = res;
        return res;
    }

    private int TryFindExactEngineTerminalWin(
        MatchRunner realRunner,
        IReadOnlyList<PlayerAction> rootLegal,
        float[] rootLogPrior,
        int me,
        int stepSeed,
        IReadOnlyList<(CardDef Card, double ExpectedCopies)> beliefDeck,
        IReadOnlyList<HiddenSlotBelief> slotBeliefs,
        out List<int[]> rootFirstChoices)
    {
        rootFirstChoices = new List<int[]>();
        var s = realRunner.State;
        var own = s.Players[me];
        var foe = s.Players[1 - me];

        // 完备理论伤害上界剪枝（Sound AST-Backed Reachability Bound）：
        //   严格对齐 TurnRunner.CanUseExtraPp，全面计入爆能多段连击（如雷维翁剑士·阿尔贝尔九费二次攻击）、
        //   随从/护符/纹章直伤、群体加攻、疾驰召唤物、特殊胜负/调血节点，杜绝漏剪任何真实可斩杀残局，同时秒剪无望满血局。
        bool canActivateExtraPp = s.Rules.EnableExtraPpForSecondPlayer
            && me != s.FirstPlayer
            && !own.UsedExtraPpThisTurn
            && (s.PlayerTurnNumber(me) <= s.Rules.ExtraPpEarlyPhaseLastTurn ? !own.UsedEarlyExtraPp : !own.UsedLateExtraPp);
        int availPp = s.ReadCounter(me, s.Schema.Counter("pp")) + own.BonusPp + (canActivateExtraPp ? 1 : 0);
        int maxPpCounter = s.ReadCounter(me, s.Schema.Counter("max_pp"));

        bool hasFreeEvo = !own.ManualEvolvedThisTurn && own.Board.Concat(own.Hand).Any(e => e?.Def != null
            && (s.HasEffectiveKeyword(e, s.Schema.Keyword("free_evolve"))
                || s.HasEffectiveKeyword(e, s.Schema.Keyword("free_super_evolve"))
                || e.Def.Abilities.Any(ab => ab.Body.OfType<EvolveNode>().Any())));
        bool canEvo = (s.IsEvolveUnlocked(me) && !own.ManualEvolvedThisTurn && s.ReadCounter(me, s.Schema.Counter("ep")) > 0) || hasFreeEvo;
        bool canSep = (s.IsSuperEvolveUnlocked(me) && !own.ManualEvolvedThisTurn && s.ReadCounter(me, s.Schema.Counter("sep")) > 0) || hasFreeEvo;
        int evoAtkBonus = canSep ? 3 : (canEvo ? 2 : 0);
        int sepBlowthrough = canSep && foe.Board.Count > 0 ? 1 : 0;

        int ppRefillUpper = 0;
        foreach (var b in own.Board)
        {
            if (b?.Def == null || !_encoder.SemanticProfiles.TryGetValue(b.Def.CardId, out var bp)) continue;
            if (bp.Roles.HasFlag(TacticalRole.RefillsPlayPoints)) ppRefillUpper += 10;
            if (canSep && !b.IsEvolved && bp.Roles.HasFlag(TacticalRole.HasSuperEvolveSkill)) ppRefillUpper += 3;
        }
        foreach (var h in own.Hand)
        {
            if (h?.Def == null || !_encoder.SemanticProfiles.TryGetValue(h.Def.CardId, out var hp)) continue;
            int hc = Math.Min(s.EffectiveCost(h), GetLethalPotential(h.Def).MaxAltMinCost);
            if (hp.Roles.HasFlag(TacticalRole.RefillsPlayPoints) && hc <= availPp)
                ppRefillUpper += 10;
            if (canSep && hp.Roles.HasFlag(TacticalRole.HasSuperEvolveSkill) && hc <= availPp)
                ppRefillUpper += 3;
        }

        int maxSingleCardPp = ppRefillUpper > 0
            ? Math.Max(availPp, maxPpCounter + (canActivateExtraPp ? 1 : 0))
            : availPp;
        int maxTurnPp = availPp + ppRefillUpper;
        int handDiscountSlack = Math.Min(8, own.Hand.Count(h => h?.Def?.Kind == CardKind.Spell) + 2);

        int MinReachableCost(RuntimeEntity h, in CardLethalPotential pot)
        {
            int cur = Math.Min(s.EffectiveCost(h), pot.MaxAltMinCost);
            return pot.HasCostReduction ? Math.Max(0, cur - handDiscountSlack) : cur;
        }

        bool bypassBound = own.Deck.Count == 0 || foe.Deck.Count <= 2;
        bool anyGrantsAllyStorm = false;
        bool hasPlayableDraw = false;
        bool anyCheatsToBoard = false;

        foreach (var zEnt in own.Board.Concat(own.CrestArea))
        {
            if (zEnt?.Def == null) continue;
            var zp = GetLethalPotential(zEnt.Def);
            if (zp.HasSpecialWin) bypassBound = true;
            if (zp.GrantsAllyStorm) anyGrantsAllyStorm = true;
            if (zp.DrawsOrTutors) hasPlayableDraw = true;
            if (zp.CheatsToBoard) anyCheatsToBoard = true;
        }
        foreach (var h in own.Hand)
        {
            if (h?.Def == null) continue;
            var hp = GetLethalPotential(h.Def);
            int minCost = MinReachableCost(h, hp);
            if (minCost > maxSingleCardPp) continue;
            if (hp.HasSpecialWin) bypassBound = true;
            if (hp.HasDeckReplace && ppRefillUpper >= 3) bypassBound = true;
            if (hp.GrantsAllyStorm) anyGrantsAllyStorm = true;
            if (hp.DrawsOrTutors) hasPlayableDraw = true;
            if (hp.CheatsToBoard) anyCheatsToBoard = true;
        }

        if (!bypassBound)
        {
            var stormKw = s.Schema.Keyword("storm");
            var maxAtkKw = s.Schema.Keyword("max_attacks_per_turn");
            int myTurn = s.PlayerTurnNumber(me);
            int maxSwingsOnAnyFollower = 1;
            int totalUpper = 0;

            foreach (var b in own.Board)
            {
                if (b?.Def == null) continue;
                var bp = GetLethalPotential(b.Def);
                totalUpper += bp.DirectBurnUpper + bp.AttackBuffUpper + bp.SpawnStormUpper;
                if (b.Def.Kind == CardKind.Follower)
                {
                    int maxAtk = b.KeywordValues.TryGetValue(maxAtkKw, out int mv) ? Math.Max(1, mv) : (bp.GrantsMultiAttack ? 3 : 1);
                    int remAtk = Math.Max(0, maxAtk - b.AttacksThisTurn);
                    bool canGoFace = b.EnteredTurn < myTurn || s.HasEffectiveKeyword(b, stormKw) || bp.HasStorm || anyGrantsAllyStorm;
                    if (canGoFace && remAtk > 0)
                    {
                        maxSwingsOnAnyFollower = Math.Max(maxSwingsOnAnyFollower, remAtk);
                        totalUpper += remAtk * Math.Max(0, Math.Max(b.Attack, b.Life));
                    }
                }
            }
            foreach (var c in own.CrestArea)
            {
                if (c?.Def == null) continue;
                var cp = GetLethalPotential(c.Def);
                totalUpper += cp.DirectBurnUpper + cp.AttackBuffUpper + cp.SpawnStormUpper;
            }

            int curCombo = s.ReadCounter(me, s.Schema.Counter("combo"));
            int maxCardsCastable = Math.Min(9, own.Hand.Count(h => h?.Def != null && MinReachableCost(h, GetLethalPotential(h.Def)) <= maxSingleCardPp) + 2);
            bool hasBounce = own.Hand.Any(h => h?.Def != null && MinReachableCost(h, GetLethalPotential(h.Def)) <= maxSingleCardPp
                && _encoder.SemanticProfiles.TryGetValue(h.Def.CardId, out var bp) && bp.Roles.HasFlag(TacticalRole.SelfBounce));
            int bestSingleHandStormUpper = 0;

            foreach (var h in own.Hand)
            {
                if (h?.Def == null) continue;
                var hp = GetLethalPotential(h.Def);
                int minCost = MinReachableCost(h, hp);
                bool canCheatFollower = anyCheatsToBoard && h.Def.Kind == CardKind.Follower;
                if (!canCheatFollower && (minCost > maxSingleCardPp || minCost > maxTurnPp)) continue;

                totalUpper += hp.DirectBurnUpper + hp.AttackBuffUpper + hp.SpawnStormUpper;
                if (h.Def.Kind == CardKind.Follower && (hp.HasStorm || anyGrantsAllyStorm))
                {
                    int swings = hp.GrantsMultiAttack ? 3 : 1;
                    maxSwingsOnAnyFollower = Math.Max(maxSwingsOnAnyFollower, swings);
                    bool comboScales = _encoder.SemanticProfiles.TryGetValue(h.Def.CardId, out var sp) && sp.Roles.HasFlag(TacticalRole.ComboScaling);
                    int scaleBonus = comboScales ? (curCombo + maxCardsCastable) : 0;
                    int unitUpper = swings * Math.Max(1, Math.Max(h.Attack, h.Life) + scaleBonus);
                    bestSingleHandStormUpper = Math.Max(bestSingleHandStormUpper, unitUpper);
                    totalUpper += unitUpper;
                }
            }

            if (hasBounce && bestSingleHandStormUpper > 0)
                totalUpper += bestSingleHandStormUpper + 2;

            if (hasPlayableDraw && own.Deck.Count > 0)
            {
                int bestDeckCardUpper = 0;
                foreach (var d in own.Deck)
                {
                    if (d?.Def == null) continue;
                    var dp = GetLethalPotential(d.Def);
                    int dMinCost = dp.HasCostReduction ? Math.Max(0, dp.MaxAltMinCost - handDiscountSlack) : dp.MaxAltMinCost;
                    if (dMinCost > maxSingleCardPp) continue;
                    if (dp.HasSpecialWin) { bypassBound = true; break; }
                    int dUpper = dp.DirectBurnUpper + dp.AttackBuffUpper + dp.SpawnStormUpper;
                    if (d.Def.Kind == CardKind.Follower && (dp.HasStorm || anyGrantsAllyStorm))
                    {
                        int swings = dp.GrantsMultiAttack ? 3 : 1;
                        maxSwingsOnAnyFollower = Math.Max(maxSwingsOnAnyFollower, swings);
                        dUpper += swings * Math.Max(1, Math.Max(d.Def.BaseAttack, d.Def.BaseLife) + curCombo + maxCardsCastable);
                    }
                    bestDeckCardUpper = Math.Max(bestDeckCardUpper, dUpper);
                }
                totalUpper += bestDeckCardUpper * Math.Min(3, own.Deck.Count);
            }

            totalUpper += maxSwingsOnAnyFollower * evoAtkBonus + sepBlowthrough;
            if (!bypassBound && totalUpper < foe.Leader.Life)
                return -1;
        }

        if (_simulationBudget <= 4 && foe.Leader.Life > 12 && s.ReadCounter(me, s.Schema.Counter("max_pp")) < 10)
            return -1;

        var detBase = s.CloneDeterminized(me, Seeds.Combine(stepSeed, 5001), beliefDeck, slotBeliefs);
        var baseRunner = MatchRunner.AttachPlaying(detBase, realRunner);
        var visited = new HashSet<long>();
        int nodesLeft = _simulationBudget >= 12 ? 950 : (_simulationBudget >= 8 ? 480 : 96);

        // 严格目标导向终局检验器（Goal-Directed Exact Win Verifier）：
        //   仅当跨独立决定化种子 100% 证明当回合达成引擎 Winner() == me 时才采纳，未达成时返回 -1 对 Gumbel 搜索零偏置干预；
        //   根节点按模型策略对数先验排序，内层按距终局谓词 (Life <= 0) 的 A* 余量推进以避免内层重复调用 Transformer。
        var frontier = new List<(MatchRunner Runner, int RootIdx, List<(ActionKey Key, List<int[]> StepChoices)> Path, List<int[]> FirstChoices, double GoalOrder)>();

        var orderedRoots = Enumerable.Range(0, Math.Min(rootLegal.Count, rootLogPrior.Length))
            .Where(i => rootLegal[i].Kind != PlayerActionKind.EndTurn)
            .OrderByDescending(i => rootLogPrior[i])
            .ToArray();

        // 同名同费手牌的实体状态不同（增幅后 ctr:X / ctr:spellboost / 攻防 / 进化态），
        // 只按 (CardId, Cost) 去重会让精确斩杀验证器漏掉右侧高伤的那张同名卡。
        var rootHandDedup = new HashSet<(int CardId, int Cost, int Spellboost, int X, int Attack, int Life, int Fuse, bool Ev, bool Sep)>();
        static (int, int, int, int, int, int, int, bool, bool) HandSig(BattleState st, RuntimeEntity e)
            => (e.Def?.CardId ?? 0, st.EffectiveCost(e),
                st.ReadEntityCounter(e, st.Schema.Counter("spellboost")),
                st.ReadEntityCounter(e, st.Schema.Counter("X")),
                e.Attack, e.Life,
                st.ReadEntityCounter(e, st.Schema.Counter("fuse_count")),
                e.IsEvolved, e.IsSuperEvolved);
        foreach (int rIdx in orderedRoots)
        {
            if (nodesLeft <= 0) break;
            var rAct = rootLegal[rIdx];
            if (rAct.Kind == PlayerActionKind.PlayCard && rAct.Subject?.Def != null
                && !rootHandDedup.Add(HandSig(s, rAct.Subject)))
                continue;

            var key = ActionKey.From(rAct);
            foreach (var branch in ExpandActionBranches(detBase, baseRunner, key, me, Seeds.Combine(stepSeed, 5100 + rIdx), ref nodesLeft))
            {
                var step0 = new List<(ActionKey, List<int[]>)> { (key, branch.Choices) };
                if (branch.Runner.State.Winner() == me)
                {
                    if (VerifyDeterministicAcrossSeed(realRunner, step0, me, Seeds.Combine(stepSeed, 8801), beliefDeck, slotBeliefs))
                    {
                        rootFirstChoices = branch.Choices;
                        return rIdx;
                    }
                    continue;
                }
                if (branch.Runner.Phase == MatchPhase.Playing && branch.Runner.ActivePlayer == me && !branch.Runner.IsWaitingForInput)
                {
                    frontier.Add((branch.Runner, rIdx, step0, branch.Choices, rootLogPrior[rIdx] - branch.Runner.State.Players[1 - me].Leader.Life * 0.25));
                }
            }
        }

        for (int depth = 1; depth < 12 && frontier.Count > 0 && nodesLeft > 0; depth++)
        {
            var nextFrontier = new List<(MatchRunner Runner, int RootIdx, List<(ActionKey Key, List<int[]> StepChoices)> Path, List<int[]> FirstChoices, double GoalOrder)>();
            foreach (var item in frontier.OrderByDescending(x => x.GoalOrder).Take(22))
            {
                if (nodesLeft <= 0) break;
                var acts = Arena.SmartLegalActions(item.Runner);
                var subHandDedup = new HashSet<(int CardId, int Cost, int Spellboost, int X, int Attack, int Life, int Fuse, bool Ev, bool Sep)>();
                foreach (var act in acts)
                {
                    if (act.Kind == PlayerActionKind.EndTurn) continue;
                    if (act.Kind == PlayerActionKind.PlayCard && act.Subject?.Def != null
                        && !subHandDedup.Add(HandSig(item.Runner.State, act.Subject)))
                        continue;
                    if (nodesLeft <= 0) break;
                    var aKey = ActionKey.From(act);
                    foreach (var br in ExpandActionBranches(item.Runner.State, item.Runner, aKey, me, Seeds.Combine(stepSeed, 6000 + nodesLeft), ref nodesLeft))
                    {
                        var nextPath = new List<(ActionKey, List<int[]>)>(item.Path) { (aKey, br.Choices) };
                        if (br.Runner.State.Winner() == me)
                        {
                            if (VerifyDeterministicAcrossSeed(realRunner, nextPath, me, Seeds.Combine(stepSeed, 8802), beliefDeck, slotBeliefs))
                            {
                                rootFirstChoices = item.FirstChoices;
                                return item.RootIdx;
                            }
                            continue;
                        }
                        if (br.Runner.Phase == MatchPhase.Playing && br.Runner.ActivePlayer == me && !br.Runner.IsWaitingForInput)
                        {
                            long sig = ComputeTurnStateHash(br.Runner.State, me);
                            if (visited.Add(sig))
                            {
                                var bs = br.Runner.State;
                                int remLife = bs.Players[1 - me].Leader.Life;
                                int remPp = bs.ReadCounter(me, bs.Schema.Counter("pp")) + bs.Players[me].BonusPp;
                                int curCombo = bs.ReadCounter(me, bs.Schema.Counter("combo"));
                                double goalOrd = -remLife + 0.5 * (curCombo + remPp);
                                nextFrontier.Add((br.Runner, item.RootIdx, nextPath, item.FirstChoices, goalOrd));
                            }
                        }
                    }
                }
            }
            frontier = nextFrontier;
        }

        return -1;
    }

    private List<(MatchRunner Runner, List<int[]> Choices)> ExpandActionBranches(
        BattleState idleParentState,
        MatchRunner idleParentRunner,
        ActionKey actKey,
        int me,
        int seed,
        ref int nodesLeft)
    {
        var results = new List<(MatchRunner Runner, List<int[]> Choices)>();
        nodesLeft--;
        var st0 = idleParentState.CloneFastExact(seed);
        var rn0 = MatchRunner.AttachPlaying(st0, idleParentRunner);
        var act0 = Arena.SmartLegalActions(rn0).FirstOrDefault(a => ActionKey.From(a) == actKey);
        if (act0 == null || !rn0.Execute(act0))
            return results;

        if (rn0.PendingChoice is not { } p0)
        {
            results.Add((rn0, new List<int[]>()));
            return results;
        }

        var distinct = p0.Candidates.Distinct().ToArray();
        if (p0.MinSelect == 1 && p0.MaxSelect == 1 && distinct.Length > 1 && distinct.Length <= 5)
        {
            foreach (int cid in distinct)
            {
                if (nodesLeft-- <= 0) break;
                var stB = idleParentState.CloneFastExact(Seeds.Combine(seed, cid + 17));
                var rnB = MatchRunner.AttachPlaying(stB, idleParentRunner);
                var actB = Arena.SmartLegalActions(rnB).FirstOrDefault(a => ActionKey.From(a) == actKey);
                if (actB == null || !rnB.Execute(actB)) continue;
                int[] pick = [cid];
                if (rnB.PendingChoice is { } pb && !rnB.SubmitChoice(pb.ChoiceId, pick) && rnB.Phase != MatchPhase.Finished)
                    continue;
                var chList = new List<int[]> { pick };
                SettlePendingChoicesWithNet(rnB, chList);
                results.Add((rnB, chList));
            }
        }
        else
        {
            var chList = new List<int[]>();
            SettlePendingChoicesWithNet(rn0, chList);
            results.Add((rn0, chList));
        }
        return results;
    }

    private bool VerifyDeterministicAcrossSeed(
        MatchRunner realRunner,
        IReadOnlyList<(ActionKey Key, List<int[]> StepChoices)> actionPath,
        int me,
        int verifySeed,
        IReadOnlyList<(CardDef Card, double ExpectedCopies)> beliefDeck = null,
        IReadOnlyList<HiddenSlotBelief> slotBeliefs = null)
    {
        // 8 颗独立种子而非 4 颗。
        // 这条验证只有在主模拟已经打出 Winner()==me 时才触发（调用极稀疏），多测几个种子几乎零开销；
        // 而它守护的是一个很硬的结论：「本回合确定性斩杀」。五五开的随机斩杀（例如随机破坏 1 个
        // 敌方随从后再疾驰打脸）在 4 次独立采样下全部命中的概率是 0.5^4 = 6.25%，
        // 一旦误判，实战会短路全部搜索，训练侧还会写入 1.0 的绝对 one-hot 标签。
        // 提到 8 颗后假阳性率降到 0.5^8 ≈ 0.39%。
        for (int k = 0; k < 8; k++)
        {
            int seed = k == 0 ? verifySeed : Seeds.Combine(verifySeed, 7919 + k * 104729);
            if (!VerifySingleDeterminization(realRunner, actionPath, me, seed, beliefDeck, slotBeliefs))
                return false;
        }
        return true;
    }

    private bool VerifySingleDeterminization(
        MatchRunner realRunner,
        IReadOnlyList<(ActionKey Key, List<int[]> StepChoices)> actionPath,
        int me,
        int verifySeed,
        IReadOnlyList<(CardDef Card, double ExpectedCopies)> beliefDeck,
        IReadOnlyList<HiddenSlotBelief> slotBeliefs)
    {
        var vState = realRunner.State.CloneDeterminized(me, verifySeed, beliefDeck, slotBeliefs);
        var vRunner = MatchRunner.AttachPlaying(vState, realRunner);
        for (int step = 0; step < actionPath.Count; step++)
        {
            var (key, stepChoices) = actionPath[step];
            var act = Arena.SmartLegalActions(vRunner).FirstOrDefault(a => ActionKey.From(a) == key);
            if (act == null || !vRunner.Execute(act)) return false;
            if (stepChoices is { Count: > 0 })
            {
                foreach (var ch in stepChoices)
                    if (vRunner.PendingChoice is { } p
                        && ch.Length >= p.MinSelect && ch.Length <= p.MaxSelect
                        && ch.All(id => p.Candidates.Contains(id)))
                        vRunner.SubmitChoice(p.ChoiceId, ch);
            }
            SettlePendingChoicesWithNet(vRunner);
            if (vState.Winner() == me) return true;
        }
        return vState.Winner() == me;
    }

    private void SettlePendingChoicesWithNet(
        MatchRunner rn,
        List<int[]> recordChoices = null,
        PublicHandTracker tracker = null,
        int trackerOwner = -1)
    {
        int safety = 0;
        while (rn.PendingChoice is { } prompt && rn.Phase != MatchPhase.Finished && safety++ < 12)
        {
            var distinct = prompt.Candidates.Distinct().ToArray();
            int[] ans;
            if (distinct.Length <= 1)
            {
                ans = distinct.Take(prompt.MinSelect).ToArray();
            }
            else
            {
                var effTracker = tracker != null && prompt.PlayerId == trackerOwner ? tracker : null;
                // 结算期挂起意味着能力结算到一半（还有帧 / 触发队列）：抽牌后的群体增幅
                // 此刻绝不能提前结算，否则会加到尚未抽牌的旧手牌槽位上。
                // 判据与 PlayAndRecordMatch 的同步点保持一致：PreAction 为空即真·能力中途。
                effTracker?.Sync(rn.State, midAbilityPending: rn.PreAction == null);
                var obs = _encoder.EncodePendingChoice(rn, prompt, distinct, _maskedZeroShotCardIds, effTracker);
                var pred = _inferencer.Evaluate(obs);
                var probs = SoftmaxFromLog(NormalizeLogSoftmax(pred.PolicyLogits));
                var ranked = Enumerable.Range(0, obs.ActionCount).OrderByDescending(i => pred.PolicyLogits[i]).ToArray();
                int desired = prompt.Kind == ChoiceKind.SelectTarget && prompt.MinSelect < prompt.MaxSelect
                    ? ranked.Count(i => probs[i] >= 0.85f / Math.Max(1, obs.ActionCount))
                    : prompt.MinSelect;
                int cnt = Math.Clamp(desired, prompt.MinSelect, Math.Min(prompt.MaxSelect, ranked.Length));
                ans = ranked.Take(cnt).Select(i => distinct[i]).ToArray();
            }
            recordChoices?.Add(ans);
            if (!rn.SubmitChoice(prompt.ChoiceId, ans) && rn.Phase != MatchPhase.Finished)
                break;
        }
    }

    private static long ComputeTurnStateHash(BattleState s, int me)
    {
        var own = s.Players[me];
        var foe = s.Players[1 - me];
        var hc = new HashCode();
        hc.Add(own.Leader.Life);
        hc.Add(foe.Leader.Life);
        hc.Add(s.ReadCounter(me, s.Schema.Counter("pp")));
        hc.Add(own.BonusPp);
        hc.Add(s.ReadCounter(me, s.Schema.Counter("combo")));
        hc.Add(s.ReadCounter(me, s.Schema.Counter("ep")));
        hc.Add(s.ReadCounter(me, s.Schema.Counter("sep")));
        foreach (var b in own.Board)
            hc.Add((b.Def?.CardId ?? 0, b.Attack, b.Life, b.AttackedThisTurn, b.IsEvolved, b.IsSuperEvolved));
        foreach (var b in foe.Board)
            hc.Add((b.Def?.CardId ?? 0, b.Attack, b.Life, s.HasEffectiveKeyword(b, s.Schema.Keyword("barrier"))));
        foreach (var h in own.Hand.OrderBy(x => x.Def?.CardId ?? 0).ThenBy(x => s.EffectiveCost(x)))
            hc.Add((h.Def?.CardId ?? 0, s.EffectiveCost(h)));
        return hc.ToHashCode();
    }

    /// <summary>按组合内容派生稳定哈希：同一组合恒定得同一值，内容不同则几乎必然不同。</summary>
    private static int ComboContentHash(int[] ids)
    {
        int h = 17;
        foreach (int id in ids.OrderBy(x => x))
            h = unchecked(h * 23 + id);
        return h & 0x7FFFFFF;
    }

    /// <summary>多选组合的统计键：恒为负（不与单选的真实候选 id 冲突），且按内容区分。</summary>
    private static int ComboStatKey(int[] ids) => -(1 + ComboContentHash(ids));

    /// <summary>
    /// 多选组合的决定化世界种子键：直接返回内容哈希**完整值**（不做取模截断）。
    /// 上一版取模 1_000_003 会把不同组合压缩进同一个余数类，让两个内容不同的组合
    /// 落进同一个随机世界，违背 CRN「每个候选一个独立世界」的前提。
    /// 返回值随后会被 Seeds.Combine 混合，本身不大幅溢出，故无需截断。
    /// </summary>
    private static int ComboSeedKey(int[] ids) => ComboContentHash(ids);

    /// <summary>
    /// 按网络先验选出 Top-N 候选（多选播种组合专用）。
    /// 候选顺序来自内核枚举，与网络判断无关；直接 Take(N) 等于盲取，
    /// 会让根部多选评估以一个任意组合为基准，组合分失去可比性。
    /// </summary>
    private int[] SelectPriorTopCandidates(MatchRunner pendingRunner, PendingChoice prompt, int[] distinct, int need,
        PublicHandTracker handTracker = null)
    {
        if (need >= distinct.Length) return distinct.ToArray();
        try
        {
            var obs = _encoder.EncodePendingChoice(pendingRunner, prompt, distinct, _maskedZeroShotCardIds, handTracker);
            var pred = _inferencer.Evaluate(obs);
            int n = Math.Min(distinct.Length, obs.ActionCount);
            return Enumerable.Range(0, n)
                .OrderByDescending(i => pred.PolicyLogits[i])
                .Take(need)
                .Select(i => distinct[i])
                .ToArray();
        }
        catch
        {
            // 编码失败时退回原始顺序（保守，不伪造先验）
            return distinct.Take(need).ToArray();
        }
    }

    private IReadOnlyList<(CardDef Card, double ExpectedCopies)> BuildBeliefDeckTuples(float[] posterior, string foeClan)
    {
        var list = new List<(CardDef, double)>(48);
        for (int i = 0; i < posterior.Length && i < _encoder.NumCards; i++)
        {
            var def = _encoder.IndexToDef[i];
            if (def.IsToken || posterior[i] < 0.04f) continue;
            string cClan = def.Clan.IsValid ? def.Clan.Name : "中立";
            if (!string.IsNullOrEmpty(foeClan) && cClan != "中立" && !string.Equals(cClan, foeClan, StringComparison.OrdinalIgnoreCase))
                continue;
            list.Add((def, posterior[i]));
        }
        return list;
    }

    private IReadOnlyList<HiddenSlotBelief> BuildSlotBeliefs(
        OmegaPrediction pred, PublicHandTracker tracker, BattleState state, int me, string foeClan)
    {
        if (tracker == null) return null;
        var views = tracker.SnapshotHandViews(state);
        int? lastUnspentPp = tracker.LastOpponentUnspentPp;
        var list = new List<HiddenSlotBelief>();
        int oppTokenBase = 3 + state.Players[me].Hand.Count;

        foreach (var v in views)
        {
            if (v.KnownCardId is { } knownCid)
            {
                if (_encoder.CardIdToIndex.TryGetValue(knownCid, out int knownIdx))
                    list.Add(new HiddenSlotBelief(v.SlotIndex, v.SpellboostCountReceived, null,
                        PinnedKnownCard: _encoder.IndexToDef[knownIdx], FuseReceived: v.FuseCountOnSlot));
                continue;
            }
            int tokIdx = oppTokenBase + v.SlotIndex;
            short netTopIdx = (pred.HiddenSlotTopCardIdx != null && tokIdx >= 0 && tokIdx < pred.HiddenSlotTopCardIdx.Length)
                ? pred.HiddenSlotTopCardIdx[tokIdx] : (short)-1;
            float netTopProb = (pred.HiddenSlotTopCardScores != null && tokIdx >= 0 && tokIdx < pred.HiddenSlotTopCardScores.Length)
                ? pred.HiddenSlotTopCardScores[tokIdx] : 0f;

            bool hasUnspentSignal = lastUnspentPp is >= 2 && v.TurnsHeld >= 1;
            if (v.SpellboostCountReceived < 2 && v.FuseCountOnSlot <= 0 && !v.KeptInMulligan && v.TurnsHeld < 3 && netTopProb < 0.18f && !hasUnspentSignal)
                continue;

            static bool IsFuseHostCard(CardDef d)
                => d != null && (d.HasFuse || (d.Abilities?.Any(a => a?.Trigger?.Event == CoreEvent.OnFuse) ?? false));

            var cands = new List<(CardDef, double)>();
            for (int i = 0; i < _encoder.NumCards && i < pred.OpponentDeckPosterior.Length; i++)
            {
                var def = _encoder.IndexToDef[i];
                if (def.IsToken) continue;
                bool canFuse = IsFuseHostCard(def);
                if (v.FuseCountOnSlot > 0 && !canFuse) continue;
                if (v.FuseCountOnSlot <= 0 && pred.OpponentDeckPosterior[i] < 0.04f && i != netTopIdx) continue;
                string cClan = def.Clan.IsValid ? def.Clan.Name : "中立";
                if (!string.IsNullOrEmpty(foeClan) && cClan != "中立" && !string.Equals(cClan, foeClan, StringComparison.OrdinalIgnoreCase))
                    continue;

                var prof = _encoder.SemanticProfiles[def.CardId];
                double w = Math.Max(v.FuseCountOnSlot > 0 ? 0.25 : 0.02, pred.OpponentDeckPosterior[i]);
                if (v.FuseCountOnSlot > 0)
                    w *= 4.0;
                if (i == netTopIdx && netTopProb > 0.05f)
                    w *= 1.0 + 6.0 * netTopProb;
                if (v.SpellboostCountReceived >= 4 && prof.Roles.HasFlag(TacticalRole.SpellboostPayoff))
                    w *= 4.5;
                if (v.KeptInMulligan && (prof.Roles.HasFlag(TacticalRole.SpellboostPayoff) || def.BaseCost <= 2))
                    w *= 2.2;
                if (v.TurnsHeld >= 4 && (def.BaseCost >= 7 || prof.Roles.HasFlag(TacticalRole.TerminalBoss) || prof.Roles.HasFlag(TacticalRole.SpellboostPayoff)))
                    w *= 1.8;
                if (hasUnspentSignal && lastUnspentPp is { } remPp)
                {
                    bool reactiveOrCombo = (prof.Roles & (TacticalRole.ComboScaling | TacticalRole.HasStorm
                        | TacticalRole.BoardAoeClear | TacticalRole.SingleRemoval | TacticalRole.SelfBounce
                        | TacticalRole.TerminalBoss | TacticalRole.SpellboostPayoff)) != 0;
                    if (def.Kind == CardKind.Follower && def.BaseCost >= 1 && def.BaseCost <= remPp && !reactiveOrCombo)
                        w *= 0.55;
                    else if (def.BaseCost > remPp && v.TurnsHeld >= 2)
                        w *= 1.15;
                }
                cands.Add((def, w));
            }
            if (cands.Count > 0)
                list.Add(new HiddenSlotBelief(v.SlotIndex, v.SpellboostCountReceived, cands, FuseReceived: v.FuseCountOnSlot));
        }
        return list;
    }

    private void RecordStepIfEnabled(BattleState state, int me, byte phaseFlag, in EncodedObservation obs, float[] targetPolicy)
    {
        if (_recordedSteps == null) return;
        var (bag, slots) = TrajectorySerializer.CaptureGroundTruthForBelief(state, me, _encoder, obs);
        float ownLife = state.Players[me].Leader.Life / 20f;
        float foeLife = state.Players[1 - me].Leader.Life / 20f;
        _recordedSteps.Add(new TrajectoryStepRecord(
            me, state.PlayerTurnNumber(me), ownLife, foeLife, phaseFlag, obs, targetPolicy, bag, slots));
    }

    private static float[] NormalizeLogSoftmax(float[] logits)
    {
        if (logits.Length == 0) return Array.Empty<float>();
        float max = logits.Max();
        double sumExp = 0;
        for (int i = 0; i < logits.Length; i++) sumExp += Math.Exp(logits[i] - max);
        float logZ = max + (float)Math.Log(Math.Max(1e-12, sumExp));
        var res = new float[logits.Length];
        for (int i = 0; i < logits.Length; i++) res[i] = logits[i] - logZ;
        return res;
    }

    private static float[] SoftmaxFromLog(float[] logits)
    {
        if (logits.Length == 0) return Array.Empty<float>();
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
}
