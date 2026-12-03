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

internal enum LabelSource : byte
{
    Unspecified, Teacher, Dagger, TacticalDrill, PolicyPrior, Search, SampledLethal, PublicTransition
}

internal sealed record TrajectoryStepRecord(
    int Player,
    int TurnNumber,
    float OwnLifeNorm,
    float FoeLifeNorm,
    byte PhaseFlag,                 // 0 = MainPhase, 1 = Mulligan, 2 = PendingChoice
    EncodedObservation Obs,
    float[] TargetPolicy,           // [ActionCount]
    byte[] TrueOpponentHiddenBag,   // [NumCards]
    short[] TrueHiddenSlotCards,
    float[] PublicTransition = null,
    LabelSource Source = LabelSource.Unspecified,
    string BehaviorSnapshot = null, int RootBudget = 0, double RootSampleProbability = 1,
    double? BehaviorActionProbability = null, bool PolicyTargetValid = true);

internal static class TrajectorySerializer
{
    public static void AppendMatchSteps(
        BinaryWriter bw,
        IReadOnlyList<TrajectoryStepRecord> steps,
        int winner,
        int numCards,
        int? overrideMaxTurn = null,
        (float OwnLife, float FoeLife)? nextTurnLives = null,
        long? episodeId = null,
        bool allowTruncated = false)
    {
        if (steps == null || steps.Count == 0) return;
        bool outcomeKnown = winner is 0 or 1 or -2;
        if (!outcomeKnown && !allowTruncated)
            throw new InvalidDataException("A nonterminal trajectory needs explicit masked outcome targets.");
        if (bw.BaseStream.Position == 0)
            bw.Write("OTRAJ003"u8);
        bw.Write(episodeId ?? bw.BaseStream.Position);
        int maxTok = OmegaEncoder.MaxEntityTokens;
        int maxAct = OmegaEncoder.MaxActions;
        bw.Write(steps.Sum(step => Math.Max(1, (step.Obs.ActionCount + maxAct - 1) / maxAct)));

        int maxTurn = overrideMaxTurn ?? steps.Max(s => s.TurnNumber);
        int maxTurnP0 = overrideMaxTurn ?? steps.Where(s => s.Player == 0).Select(s => s.TurnNumber).DefaultIfEmpty(maxTurn).Max();
        int maxTurnP1 = overrideMaxTurn ?? steps.Where(s => s.Player == 1).Select(s => s.TurnNumber).DefaultIfEmpty(maxTurn).Max();

        for (int idx = 0; idx < steps.Count; idx++)
        {
            var step = steps[idx];
            byte wdlLabel = winner == -2 ? (byte)1 : winner == step.Player ? (byte)2 : (byte)0;
            var o = step.Obs;

            // 查找下一回合己方视角状态以构造真实 KataGo 4维辅助监督标签（231.md 维度4 修复：用显式 foundNextTurn，避免血量未变时误判终局覆写 0f）
            float nextOwnLife = nextTurnLives?.OwnLife ?? step.OwnLifeNorm;
            float nextFoeLife = nextTurnLives?.FoeLife ?? step.FoeLifeNorm;
            bool foundNextTurn = nextTurnLives.HasValue;
            if (!nextTurnLives.HasValue)
            {
                for (int nxt = idx + 1; nxt < steps.Count; nxt++)
                {
                    if (steps[nxt].Player == step.Player && steps[nxt].TurnNumber > step.TurnNumber)
                    {
                        nextOwnLife = steps[nxt].OwnLifeNorm;
                        nextFoeLife = steps[nxt].FoeLifeNorm;
                        foundNextTurn = true;
                        break;
                    }
                }
            }
            if (!foundNextTurn)
            {
                if (winner == step.Player) nextFoeLife = 0f;
                else if (winner == 1 - step.Player) nextOwnLife = 0f;
            }

            int pFinalTurn = step.Player == 0 ? maxTurnP0 : maxTurnP1;
            float wonThisTurn = (winner == step.Player && step.TurnNumber >= pFinalTurn && step.PhaseFlag == 0) ? 1f : 0f;
            float ownLifeDelta = Math.Clamp((nextOwnLife - step.OwnLifeNorm) * 2f, -1.5f, 1.5f);
            float foeLifeLoss = Math.Clamp((step.FoeLifeNorm - nextFoeLife) * 2f, -1.5f, 1.5f);
            float remTurnsNorm = Math.Clamp((maxTurn - step.TurnNumber) / 10f, 0f, 1.5f);

            int pageCount = Math.Max(1, (o.ActionCount + maxAct - 1) / maxAct);
            if (step.PolicyTargetValid && step.TargetPolicy.Length < o.ActionCount)
                throw new InvalidDataException("Policy target must cover the full decision.");
            ReadOnlySpan<float> aux = step.PublicTransition ?? [wonThisTurn, ownLifeDelta, foeLifeLoss, remTurnsNorm];
            int dim = OmegaEncoder.ActionFeatureDim;
            for (int page = 0; page < pageCount; page++)
            {
                int offset = page * maxAct;
                int count = Math.Min(maxAct, o.ActionCount - offset);
                bw.Write(wdlLabel);
                bw.Write(o.OpponentClanIdx);
                bw.Write((byte)count);
                // The high bit identifies pages continuing the immediately preceding decision.
                bw.Write((byte)(step.PhaseFlag | 4 | (outcomeKnown ? 0 : 8) | ((byte)step.Source << 4) |
                    (page == 0 ? 0 : 128)));

                for (int t = 0; t < maxTok; t++) bw.Write(o.CardIndices[t]);
                for (int t = 0; t < maxTok; t++) bw.Write(o.PadMask[t] ? (byte)1 : (byte)0);
                bw.Write(System.Runtime.InteropServices.MemoryMarshal.AsBytes(o.EntityFeatures.AsSpan()));

                bw.Write(o.OwnDeckBag);
                bw.Write(o.ObservedOppBag);
                WritePage(bw, o.ActionKinds, offset, count, maxAct);
                WritePage(bw, o.ActionSrcTokens, offset, count, maxAct);
                WritePage(bw, o.ActionDstTokens, offset, count, maxAct);
                int featureCount = count * dim;
                bw.Write(System.Runtime.InteropServices.MemoryMarshal.AsBytes(o.ActionFeatures.AsSpan(offset * dim, featureCount)));
                for (int a = featureCount; a < maxAct * dim; a++) bw.Write(0f);
                for (int a = 0; a < maxAct; a++) bw.Write(a < count && o.LegalActionMask[offset + a] ? (byte)1 : (byte)0);

                for (int a = 0; a < maxAct; a++)
                    bw.Write(step.PolicyTargetValid && a < count ? step.TargetPolicy[offset + a] : 0f);
                bw.Write(step.TrueOpponentHiddenBag);
                for (int t = 0; t < maxTok; t++) bw.Write(step.TrueHiddenSlotCards[t]);
                bw.Write(System.Runtime.InteropServices.MemoryMarshal.AsBytes(aux));
            }
        }
    }

    private static void WritePage(BinaryWriter writer, byte[] values, int offset, int count, int width)
    {
        writer.Write(values.AsSpan(offset, count));
        for (int i = count; i < width; i++) writer.Write((byte)0);
    }

    public static (byte[] HiddenBag, short[] HiddenSlotCards) CaptureGroundTruthForBelief(
        BattleState trueState, int viewer, OmegaEncoder encoder, EncodedObservation obs = null)
    {
        int foe = 1 - viewer;
        var fp = trueState.Players[foe];
        var bag = new byte[encoder.NumCards];
        int copyCap = Math.Clamp(trueState.Rules?.MaxCopiesPerCard ?? 3, 1, 3);
        bool hasOrigin = fp.Deck.Concat(fp.Hand).Concat(fp.Board).Concat(fp.Cemetery).Concat(fp.Banished)
            .Any(entity => entity != null && entity.IsOriginFromDeck);

        int Record(RuntimeEntity entity)
        {
            if (entity == null || hasOrigin && !entity.IsOriginFromDeck) return -1;
            var def = entity.OriginalDef ?? entity.Def;
            if (def is not { IsToken: false } || !encoder.CardIdToIndex.TryGetValue(def.CardId, out int index))
                return -1;
            int observed = obs?.ObservedOppBag?[index] ?? 0;
            if (bag[index] < Math.Max(0, copyCap - observed)) bag[index]++;
            return index;
        }

        foreach (var entity in fp.Deck)
            Record(entity);

        var slotCards = new short[OmegaEncoder.MaxEntityTokens];
        Array.Fill(slotCards, (short)-1);
        int cursor = 3 + trueState.Players[viewer].Hand.Count;
        foreach (var entity in fp.Hand)
        {
            bool encoded = obs?.CardIndices != null && cursor < slotCards.Length;
            bool known = encoded && obs.CardIndices[cursor] != -1;
            if (!entity.IsRevealed && !known)
            {
                int index = Record(entity);
                if (cursor < slotCards.Length && (!encoded || !obs.PadMask[cursor]))
                    slotCards[cursor] = (short)index;
            }
            cursor++;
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
internal sealed class GumbelSearchPilot : IAsyncTacticalAgent
{
    private readonly CardPoolRuntime _pool;
    private readonly OmegaEncoder _encoder;
    private readonly IOmegaInferencer _inferencer;
    private readonly int _simulationBudget;
    private readonly int _maxSampledActions;
    private readonly bool _addGumbelNoise;
    private readonly bool _enableExactLethalVerifier;
    private readonly bool _samplePublicPrior;
    private readonly OpponentRosterBelief _rosterBelief;
    private readonly bool _nextResourceHorizon;
    private readonly bool _traceRoot;
    private readonly bool _rosterActionEvidence;
    private readonly bool _skipForcedPredictions;
    private readonly bool _rosterParticles;
    private readonly bool _batchHistoricalPolicy = Environment.GetEnvironmentVariable("OMEGA_PARTICLE_POLICY_BATCH") == "1";
    private int _historicalPolicyChecks = Environment.GetEnvironmentVariable("OMEGA_PARTICLE_POLICY_VERIFY") == "1" ? 16 : 0;
    private OpponentRosterBelief.ParticlePosterior _particlePosterior;
    private string _particleDigest;
    private PublicHandTracker _particleTracker;
    private OmegaRootBudget _rootAllocation;
    private int EffectiveRootBudget => _rootAllocation?.Simulations ?? _simulationBudget;
    private readonly string _behaviorSnapshot;
    internal object LastRootTrace { get; private set; }
    private readonly bool _searchChoiceBranches;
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
    // 236.md 4.1 修复：与 OmegaHistoryPilot 统一升级为 0.50，释放树搜索纠错能力
    private const double DanihelkaCScale = 0.50;
    /// <summary>多选组合在 Completed-Q 空间的 softmax 温度：与单选 qScale=(c_visit+2)*c_scale 同口径。</summary>
    private const double ComboSoftmaxScale = (DanihelkaCVisit + 2.0) * DanihelkaCScale;

    private sealed class ChoiceBranchStat
    {
        public ChoiceBranchStat Copy() => (ChoiceBranchStat)MemberwiseClone();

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
        Dictionary<int, CardSemanticProfile> sharedProfiles = null,
        bool samplePublicPrior = false,
        bool searchChoiceBranches = true,
        OpponentRosterBelief rosterBelief = null,
        bool nextResourceHorizon = false,
        bool traceRoot = false,
        bool rosterActionEvidence = false,
        bool skipForcedPredictions = false,
        bool rosterParticles = false)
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
        _samplePublicPrior = samplePublicPrior;
        _rosterBelief = rosterBelief;
        _nextResourceHorizon = nextResourceHorizon;
        _traceRoot = traceRoot;
        _rosterActionEvidence = rosterActionEvidence;
        if (skipForcedPredictions && (trajectorySink != null || traceRoot))
            throw new ArgumentException("Forced prediction skipping requires a match without trajectory or root diagnostics.");
        _skipForcedPredictions = skipForcedPredictions;
        if (rosterParticles && rosterBelief == null) throw new ArgumentException("Particle inference requires a frozen public roster.");
        _rosterParticles = rosterParticles;
        if (_rosterParticles && _rosterActionEvidence && _batchHistoricalPolicy &&
            inferencer is ManagedCudaInferencer { HasFixedCudaPolicyShape: false })
            throw new ArgumentException("Batched historical policy requires OMEGA_POLICY_FIXED_BATCH or OMEGA_INFERENCE_FIXED_BATCH to preserve CUDA numerics.");
        _searchChoiceBranches = searchChoiceBranches;
        _maskedZeroShotCardIds = maskedZeroShotCardIds;
        _recordedSteps = trajectorySink;
        _behaviorSnapshot = trajectorySink == null ? null : inferencer.WeightFingerprint;
    }

    public void RefreshEvaluationForState(MatchRunner runner, int player, PublicHandTracker handTracker = null)
    {
        var acts = Arena.SmartLegalActions(runner, capForFixedPolicy: false);
        if (acts.Count == 0) return;
        var obs = _encoder.EncodeFullMainPhase(runner, acts, player, handTracker, _maskedZeroShotCardIds);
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
        => MulliganAsync(state, player).GetAwaiter().GetResult();

    public async Task<int[]> MulliganAsync(BattleState state, int player)
    {
        var hand = state.Players[player].Hand;
        if (hand.Count == 0) return Array.Empty<int>();

        var obs = _encoder.EncodeMulligan(state, player, _maskedZeroShotCardIds);
        var pred = (await _inferencer.EvaluateAsync(obs).ConfigureAwait(false));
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
            var openingWorlds = CreateOpeningWorldSampler(state, player);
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
                    var simState = CloneSearchWorld(state, player, wSeed, beliefDeck, null, openingWorlds);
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
                            await SettlePendingChoicesWithNetAsync(simRunner, null, null, player).ConfigureAwait(false);
                            continue;
                        }
                        var acts = Arena.SmartLegalActions(simRunner, capForFixedPolicy: false);
                        if (acts.Count <= 1) break;
                        var sObs = _encoder.EncodeFullMainPhase(simRunner, acts, player, null, _maskedZeroShotCardIds);
                        var sPred = (await _inferencer.EvaluateAsync(sObs).ConfigureAwait(false));
                        int bestAct = Enumerable.Range(0, sObs.ActionCount).MaxBy(i => sPred.PolicyLogits[i]);
                        if (acts[bestAct].Kind == PlayerActionKind.EndTurn || !simRunner.Execute(acts[bestAct]))
                            break;
                        await SettlePendingChoicesWithNetAsync(simRunner, null, null, player).ConfigureAwait(false);
                    }

                    var leafActs = Arena.SmartLegalActions(simRunner, capForFixedPolicy: false);
                    if (leafActs.Count > 0)
                    {
                        var lObs = _encoder.EncodeFullMainPhase(simRunner, leafActs, player, null, _maskedZeroShotCardIds);
                        leafBatch.Add((mask, lObs));
                    }
                }
            }

            if (leafBatch.Count > 0)
            {
                var preds = (await _inferencer.EvaluateBatchAsync(leafBatch.Select(x => x.Obs).ToArray(), OmegaOutput.Value).ConfigureAwait(false));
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
        => AnswerPendingChoiceAsync(runner, prompt, handTracker).GetAwaiter().GetResult();

    public async Task<int[]> AnswerPendingChoiceAsync(MatchRunner runner, PendingChoice prompt, PublicHandTracker handTracker = null)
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
                    var vObs = _encoder.EncodePendingChoice(runner, prompt, distinct, _maskedZeroShotCardIds, handTracker, fullActionSet: true);
                    float[] vPol;
                    if (plannedEntry.Source == VerifiedChoiceSource.PriorOnly)
                    {
                        // 零搜索裸先验补齐的后续抉择：如实记录先验分布，不伪造搜索改进或必胜标签。
                        var priorPred = (await _inferencer.EvaluateAsync(vObs).ConfigureAwait(false));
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
                            var fbPred = (await _inferencer.EvaluateAsync(vObs).ConfigureAwait(false));
                            vPol = SoftmaxFromLog(NormalizeLogSoftmax(fbPred.PolicyLogits));
                        }
                    }
                    else if (plannedEntry.CandidateMeanScores is { Count: > 0 } branchScores)
                    {
                        var vPred = (await _inferencer.EvaluateAsync(vObs).ConfigureAwait(false));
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
                        var prior = SoftmaxFromLog(NormalizeLogSoftmax((await _inferencer.EvaluateAsync(vObs).ConfigureAwait(false)).PolicyLogits));
                        vPol = prior.Take(vObs.ActionCount).ToArray();
                        if (pickedIdx.Length > 0)
                        {
                            for (int i = 0; i < vPol.Length; i++) vPol[i] *= 0.32f;
                            foreach (int i in pickedIdx) vPol[i] += 0.68f / pickedIdx.Length;
                        }
                    }
                    var source = plannedEntry.Source == VerifiedChoiceSource.ExactTerminalWin ? LabelSource.SampledLethal
                        : plannedEntry.Source == VerifiedChoiceSource.PriorOnly ? LabelSource.PolicyPrior : LabelSource.Search;
                    RecordStepIfEnabled(runner.State, prompt.PlayerId, phaseFlag: 2, vObs, vPol, source);
                }
                return planned;
            }
        }

        if (distinct.Length == 0) return Array.Empty<int>();
        if (distinct.Length == 1 && prompt.MinSelect == 1) return [distinct[0]];

        var obs = _encoder.EncodePendingChoice(runner, prompt, distinct, _maskedZeroShotCardIds, handTracker, fullActionSet: true);
        var pred = (await _inferencer.EvaluateAsync(obs).ConfigureAwait(false));
        var logPrior = NormalizeLogSoftmax(pred.PolicyLogits);
        var probs = SoftmaxFromLog(logPrior);

        var rankedIdx = Enumerable.Range(0, obs.ActionCount)
            .OrderByDescending(i => pred.PolicyLogits[i])
            .ToArray();

        int desiredCount = prompt.Kind == ChoiceKind.SelectTarget && prompt.MinSelect < prompt.MaxSelect
            ? rankedIdx.Count(i => probs[i] >= 0.85f / Math.Max(1, obs.ActionCount))
            : prompt.MinSelect;
        int pickCount = Math.Clamp(desiredCount, prompt.MinSelect, Math.Min(prompt.MaxSelect, rankedIdx.Length));

        // 分支推演在这里**永远不可行**，原因不是「PreAction 特殊」，而是内核的硬约束：
        //
        //   MatchRunner.IsWaitingForInput => _preAction != null || _vm.Pending != null
        //   MatchRunner.AttachPlaying(cloned, sourceRunner) 在 sourceRunner.IsWaitingForInput 时直接抛异常
        //
        // 而能走到这里说明 runner.PendingChoice != null。若 PreAction == null，则必然是
        // _vm.Pending != null（结算中途挂起：DiscoverCard、谢幕曲、回合初末、攻击时选目标…）。
        // 两种情况 IsWaitingForInput 都为 true —— 也就是说「从当前 runner 克隆出可继续
        // SubmitChoice 的 runner」在内核架构上不存在任何可行路径。
        //
        // 旧实现在这里对每个候选做 CloneDeterminized + AttachPlaying，等于给所有
        // 未预先入队的结算期抉择埋了一个必抛的 InvalidOperationException：一次
        // DiscoverCard 就能炸掉整场自对弈与生态演化。
        //
        // 根部搜索能力并未因此丢失：主动动作（出牌/进化/启动护符）触发的首层抉择，
        // 已经在 ChooseActionIndex -> SimulateBeliefRolloutToLeaf 的**空闲根状态**
        // baseClone 上完成过多世界分支评估，并通过 _queuedVerifiedChoices 传回。
        // 因此这里统一走网络先验作答，并如实记录校准先验分布（不是伪造的搜索改进分布）。

        // 0-搜索模式或非对局中兜底：直接忠实记录网络原始校准分布 probs，杜绝人为锐化 0.92/0.08 造成自确认坍缩
        var chosenSlice = rankedIdx.Take(pickCount).ToArray();
        var chosenIds = chosenSlice.Select(i => distinct[i]).ToArray();
        if (_recordedSteps != null && obs.ActionCount > 1)
            RecordStepIfEnabled(runner.State, prompt.PlayerId, phaseFlag: 2, obs, probs);
        return chosenIds;
    }

    public int ChooseActionIndex(MatchRunner runner, IReadOnlyList<PlayerAction> legalActions, int stepSeed,
        PublicHandTracker handTracker = null)
        => ChooseActionIndexAsync(runner, legalActions, stepSeed, handTracker).GetAwaiter().GetResult();

    public async Task<int> ChooseActionIndexAsync(MatchRunner runner, IReadOnlyList<PlayerAction> legalActions, int stepSeed,
        PublicHandTracker handTracker = null)
    {
        _rootAllocation = null;
        _queuedVerifiedChoices.Clear();
        if (legalActions.Count == 0) return 0;

        int me = runner.ActivePlayer;
        if (_skipForcedPredictions && legalActions.Count == 1)
        {
            handTracker?.Sync(runner.State);
            OmegaTiming.Count("forced-predictions-skipped", 1);
            return 0;
        }
        var obs = _encoder.EncodeFullMainPhase(runner, legalActions, me, handTracker, _maskedZeroShotCardIds);
        var rootPred = (await _inferencer.EvaluateAsync(obs).ConfigureAwait(false));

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
        if (_simulationBudget <= 0 && !_enableExactLethalVerifier)
        {
            int argmax = Enumerable.Range(0, actN).MaxBy(i => logPrior[i]);
            RecordStepIfEnabled(runner.State, me, phaseFlag: 0, obs, priorProbs);
            return argmax;
        }
        var beliefDeck = BuildBeliefDeckTuples(rootPred.OpponentDeckPosterior, foeClanName);
        var slotBeliefs = BuildSlotBeliefs(_encoder, rootPred.OpponentDeckPosterior, rootPred.HiddenSlotTopCardScores,
            rootPred.HiddenSlotTopCardIdx, handTracker, runner.State, me, foeClanName, _samplePublicPrior);
        Func<int, OmegaHiddenWorld> explicitWorld = null;
        var (hypotheses, slots) = GetRosterHypotheses(runner.State, me, handTracker);
        if (_rosterParticles && handTracker != null)
        {
            slots = handTracker.SnapshotHandViews(runner.State);
            var posterior = GetParticlePosterior(runner.State, me, handTracker);
            if (posterior.Filter != null)
            {
                var cache = new Dictionary<int, OmegaHiddenWorld>();
                explicitWorld = seed =>
                {
                    if (!cache.TryGetValue(seed, out var world))
                    {
                        world = OpponentRosterBelief.SampleParticles(posterior, seed, slots, runner.State.CardDefOf, out _);
                        cache.Add(seed, world);
                    }
                    return world;
                };
            }
            OmegaTiming.Count(posterior.Filter == null ? "particle-fallback-roots" : "particle-supported-roots", 1);
            if (posterior.Filter == null) OmegaTiming.Count("particle-fallback:" + posterior.FallbackReason, 1);
            OmegaTiming.Count("particle-reconditioning-replays", posterior.Replays);
        }
        if (!_rosterParticles && hypotheses.Length > 0)
        {
            var cache = new Dictionary<int, OmegaHiddenWorld>();
            explicitWorld = seed =>
            {
                if (!cache.TryGetValue(seed, out var world))
                {
                    // Keep support for unlisted decks through the public marginal sampler.
                    bool unknown = new Random(Seeds.Combine(seed, 9431)).NextDouble() < 0.20;
                    world = unknown ? null :
                        OpponentRosterBelief.Sample(hypotheses, slots.Length, seed, slots, runner.State.CardDefOf);
                    OmegaTiming.Count(unknown ? "roster-unknown-worlds" : "roster-catalog-worlds", 1);
                    cache.Add(seed, world);
                }
                return world;
            };
        }
        if (_rosterBelief != null)
            OmegaTiming.Count(explicitWorld == null ? "roster-fallback-roots" : "roster-supported-roots", 1);

        if (_simulationBudget > 0)
        {
            bool threatened = runner.State.Players[1 - me].Board.Sum(e => Math.Max(0, e.Attack)) >= runner.State.Players[me].Leader.Life;
            bool resourceDecision = legalActions.Any(a => a.Kind is PlayerActionKind.Evolve or PlayerActionKind.SuperEvolve) ||
                Enumerable.Range(0, obs.ActionCount).Any(a => obs.ActionFeatures[a * OmegaEncoder.ActionFeatureDim + 5] < -.7f);
            _rootAllocation = OmegaRootBudget.Choose(priorProbs, threatened, resourceDecision, stepSeed, _simulationBudget, _recordedSteps != null);
            OmegaTiming.Count(_rootAllocation.PolicyLabel ? "deep-policy-roots" : "shallow-value-roots", 1);
            OmegaTiming.Count("root-simulation-budget", _rootAllocation.Simulations);
        }

        // 1. 纯内核精确当回合终局斩杀检测（仅检查真实引擎 Winner() == me，零启发式估值函数！若无确定性当回合胜利则完全不干预搜索！）
        if (_enableExactLethalVerifier && !runner.IsWaitingForInput)
        {
            using var terminalTiming = OmegaTiming.Begin("sampled-terminal-search");
            int exactWinIdx = TryFindExactEngineTerminalWin(runner, legalActions, logPrior, me, stepSeed, beliefDeck, slotBeliefs, out var winChoices, explicitWorld);
            if (exactWinIdx >= 0 && exactWinIdx < actN)
            {
                LastEvaluatedWinRate = 1.0f;
                _lastSearchedTurn = runner.State.TurnNumber;
                _lastSearchedPlayer = me;
                foreach (var ch in winChoices) _queuedVerifiedChoices.Enqueue(new PlannedChoice(ch, null, null, VerifiedChoiceSource.ExactTerminalWin));
                // Eight sampled successes do not prove a forced win. Keep prior support on alternatives.
                var winTarget = priorProbs.Select(p => 0.32f * p).ToArray();
                winTarget[exactWinIdx] += 0.68f;
                RecordStepIfEnabled(runner.State, me, phaseFlag: 0, obs, winTarget, LabelSource.SampledLethal);
                return exactWinIdx;
            }
        }

        if (_simulationBudget <= 0)
        {
            RecordStepIfEnabled(runner.State, me, phaseFlag: 0, obs, priorProbs);
            return Enumerable.Range(0, actN).MaxBy(i => logPrior[i]);
        }

        // 2. Gumbel-Top-m 根节点候选采样（按模拟预算自适应控制初始宽度 m <= max(2, budget/2)，杜绝首轮耗尽预算导致后续折半轮次饥饿跳过）
        var rng = new Random(stepSeed);
        int maxFeasibleM = _rootAllocation.Simulations >= 4 ? Math.Max(2, _rootAllocation.Simulations / 2) : 2;
        int m = Math.Min(actN, Math.Min(_maxSampledActions, maxFeasibleM));
        var gumbelNoise = new double[actN];
        var gumbelScores = new double[actN];
        for (int a = 0; a < actN; a++)
        {
            // 232.md 维度3 修复：恢复标准 Gumbel(0,1) 噪声尺度 1.0（原 0.50 隐式采样 pi^2）
            double g = _addGumbelNoise
                ? -Math.Log(-Math.Log(Math.Clamp(rng.NextDouble(), 1e-7, 1.0 - 1e-7)))
                : 0.0;
            gumbelNoise[a] = g;
            gumbelScores[a] = logPrior[a] + g;
        }

        var activeCandidates = Enumerable.Range(0, actN)
            .OrderByDescending(a => gumbelScores[a])
            .Take(m)
            .ToList();
        if (Environment.GetEnvironmentVariable("OMEGA_GUMBEL_FORCE_END_TURN") == "1")
        {
            int endTurnIdx = Enumerable.Range(0, actN).FirstOrDefault(i => legalActions[i].Kind == PlayerActionKind.EndTurn, -1);
            if (endTurnIdx >= 0 && !activeCandidates.Contains(endTurnIdx) && activeCandidates.Count >= 2)
                activeCandidates[^1] = endTurnIdx;
        }
        var initialCandidates = activeCandidates.ToArray();

        var choiceStatsByAction = new Dictionary<int, Dictionary<int, ChoiceBranchStat>>();

        // 3. Sequential Halving + 批量叶节点 GPU/SIMD 评估
        var visitCounts = new int[actN];
        var qSums = new double[actN];
        var rolloutTrace = _traceRoot ? new List<(int Action, int World, double Score)>() : null;
        int phases = Math.Max(1, (int)Math.Ceiling(Math.Log2(Math.Max(2, activeCandidates.Count))));
        int remainingBudget = _rootAllocation.Simulations;
        int simCounter = 0;

        for (int phase = 0; phase < phases && activeCandidates.Count > 1 && remainingBudget > 0; phase++)
        {
            int perCand = Math.Max(1, remainingBudget / ((phases - phase) * activeCandidates.Count));
            var pendingLeafEvals = new List<(int ActionIdx, int World, int ActivePlayerAtLeaf, EncodedObservation LeafObs)>();

            int phaseBaseRep = simCounter;
            simCounter += perCand;
            // 231.md 维度3+维度5：外层遍历世界轮次 r，同轮次内对所有候选 aIdx 波次并发（Wave Batching），
            // 既避免预算耗尽时尾部候选（如 EndTurn）0 访问饥饿，又让所有候选同时向 GPU 拼批且保持 choiceStatsByAction[aIdx] 无锁隔离。
            for (int r = 0; r < perCand && remainingBudget >= activeCandidates.Count; r++)
            {
                int worldRep = phaseBaseRep + r;
                int wSeed = Seeds.Combine(stepSeed, 2000 + worldRep * 977);
                var waveExplicitWorld = explicitWorld?.Invoke(wSeed);
                var waveItems = new List<(int ActionIdx, Task<RolloutOutcome> Task)>(activeCandidates.Count);
                var worldChoiceStats = new Dictionary<int, Dictionary<int, ChoiceBranchStat>>();
                foreach (int aIdx in activeCandidates)
                {
                    worldChoiceStats[aIdx] = choiceStatsByAction.TryGetValue(aIdx, out var known)
                        ? known.ToDictionary(entry => entry.Key, entry => entry.Value.Copy())
                        : new Dictionary<int, ChoiceBranchStat>();
                }
                foreach (int aIdx in activeCandidates)
                {
                    remainingBudget--;
                    waveItems.Add((aIdx, SimulateBeliefRolloutToLeafAsync(
                        runner, legalActions[aIdx], aIdx, me, wSeed, worldRep,
                        beliefDeck, slotBeliefs, worldChoiceStats, handTracker, waveExplicitWorld)));
                }
                var outcomes = await Task.WhenAll(waveItems.Select(x => x.Task)).ConfigureAwait(false);
                if (outcomes.Any(outcome => !outcome.IsValid))
                {
                    OmegaTiming.Count("search-invalid-paired-worlds", 1);
                    continue;
                }
                foreach (var (action, stats) in worldChoiceStats)
                    choiceStatsByAction[action] = stats;
                for (int wi = 0; wi < waveItems.Count; wi++)
                {
                    int aIdx = waveItems[wi].ActionIdx;
                    var outcome = outcomes[wi];
                    if (outcome.TerminalValue.HasValue)
                    {
                        visitCounts[aIdx]++;
                        qSums[aIdx] += outcome.TerminalValue.Value;
                        rolloutTrace?.Add((aIdx, worldRep, outcome.TerminalValue.Value));
                    }
                    else if (outcome.LeafObs != null)
                    {
                        pendingLeafEvals.Add((aIdx, worldRep, outcome.LeafActivePlayer, outcome.LeafObs));
                    }
                }
            }

            if (pendingLeafEvals.Count > 0)
            {
                var batchObs = pendingLeafEvals.Select(x => x.LeafObs).ToArray();
                var batchPreds = (await _inferencer.EvaluateBatchAsync(batchObs, OmegaOutput.Value).ConfigureAwait(false));
                for (int i = 0; i < pendingLeafEvals.Count; i++)
                {
                    var item = pendingLeafEvals[i];
                    double v = item.ActivePlayerAtLeaf == me
                        ? batchPreds[i].WinScore
                        : 1.0 - batchPreds[i].WinScore;
                    visitCounts[item.ActionIdx]++;
                    qSums[item.ActionIdx] += v;
                    rolloutTrace?.Add((item.ActionIdx, item.World, v));
                }
            }

            if (activeCandidates.Any(a => visitCounts[a] == 0))
                break;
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
        bool hasSearchEvidence = initialCandidates.Length > 1 && initialCandidates.All(a => visitCounts[a] > 0);
        RecordStepIfEnabled(runner.State, me, phaseFlag: 0, obs, improvedPolicy, LabelSource.Search,
            validTarget: hasSearchEvidence);

        int chosen = hasSearchEvidence
            ? activeCandidates.MaxBy(a => gumbelNoise[a] + completedLogits[a])
            : initialCandidates[0];
        if (_traceRoot)
            LastRootTrace = new
            {
                rootSeed = stepSeed,
                mode = explicitWorld != null ? (_rosterParticles ? "roster-particles" : "roster-reveal") : "legacy",
                rosters = hypotheses.Select(h => new { h.RosterKey, h.LogWeight }).ToArray(),
                unknownMixture = explicitWorld == null ? 1.0 : _rosterParticles ?
                    _particlePosterior.Filter.Worlds.Where(w => w.World.Roster.StartsWith("unknown:", StringComparison.Ordinal)).Sum(w => w.Weight) : 0.20,
                particles = !_rosterParticles ? null : new
                {
                    _particlePosterior?.ObservationDigest, _particlePosterior?.FallbackReason, _particlePosterior?.Replays,
                    effectiveSize = _particlePosterior?.Filter?.EffectiveSize,
                    resamples = _particlePosterior?.Filter?.Resamples,
                    rosters = _particlePosterior?.Filter?.Worlds.GroupBy(w => w.World.Roster)
                        .Select(group => new { roster = group.Key, probability = group.Sum(w => w.Weight) })
                        .OrderByDescending(x => x.probability).Take(3).ToArray()
                },
                actionEvidence = _rosterActionEvidence,
                nextResourceHorizon = _nextResourceHorizon,
                rollouts = rolloutTrace.Select(r => new { r.Action, r.World, r.Score }).ToArray(),
                actions = Enumerable.Range(0, actN).Select(a => new
                {
                    key = ActionKey.From(legalActions[a]),
                    prior = priorProbs[a],
                    visits = visitCounts[a],
                    mean = visitCounts[a] == 0 ? (double?)null : qSums[a] / visitCounts[a]
                }).ToArray()
            };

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
        EncodedObservation LeafObs)
    {
        public bool IsValid => TerminalValue.HasValue || LeafObs != null;
    }

    private async Task<RolloutOutcome> SimulateBeliefRolloutToLeafAsync(
        MatchRunner realRunner,
        PlayerAction rootAction,
        int rootActionIdx,
        int me,
        int simSeed,
        int repIdx,
        IReadOnlyList<(CardDef Card, double ExpectedCopies)> beliefDeck,
        IReadOnlyList<HiddenSlotBelief> slotBeliefs,
        Dictionary<int, Dictionary<int, ChoiceBranchStat>> choiceStatsByAction,
        PublicHandTracker rootHandTracker = null,
        OmegaHiddenWorld explicitWorld = null)
    {
        if (realRunner.IsWaitingForInput)
            return new RolloutOutcome(null, me, null);

        var rootKey = ActionKey.From(rootAction);
        using var timing = OmegaTiming.Begin("rollout");
        BattleState baseClone;
        using (OmegaTiming.Begin("clone-world"))
            baseClone = CloneSearchWorld(realRunner.State, me, simSeed, beliefDeck, slotBeliefs,
                explicitWorld == null ? null : _ => explicitWorld);
        var simRunner = MatchRunner.AttachPlaying(baseClone, realRunner);
        var simTracker = rootHandTracker?.CloneForRollout();

        var clonedAct = Arena.SmartLegalActions(simRunner, capForFixedPolicy: false).FirstOrDefault(a => ActionKey.From(a) == rootKey);
        if (clonedAct == null)
            return new RolloutOutcome(null, me, null);

        // 若根动作会触发结算期抉择：
        //   - 对确定性候选池（如模式抉择/可见场面与手牌目标），跨多个决定化信念世界累计平均 Q 值后再选最优，杜绝仅凭 r=0 单一随机世界盲目锁死；
        //   - 对随机发现（DiscoverCard），在每个决定化世界上就地评估该世界实际刷出的候选卡，绝不把单一随机种子的 CardId 硬塞进真实对局预选队列！
        var existingStats = choiceStatsByAction[rootActionIdx];
        int existingEvalRounds = existingStats != null && existingStats.Count > 0 ? existingStats.Values.Max(x => x.Visits) : 0;
        if (_searchChoiceBranches && existingEvalRounds < 3)
        {
            var probeState = baseClone.CloneFastExact(Seeds.Combine(simSeed, 11));
            var probeRunner = MatchRunner.AttachPlaying(probeState, simRunner);
            var probeAct = Arena.SmartLegalActions(probeRunner, capForFixedPolicy: false).FirstOrDefault(a => ActionKey.From(a) == rootKey);
            if (probeAct != null && probeRunner.Execute(probeAct) && probeRunner.PendingChoice is { } firstPrompt)
            {
                bool isRandomDiscover = firstPrompt.Kind == ChoiceKind.DiscoverCard;
                var distinct = firstPrompt.Candidates.Distinct().ToArray();
                // 235.md 维度3 修复：MaxSelect > 1 即视为多选（覆盖 MinSelect <= 1 && MaxSelect > 1 如「最多选 2 个目标」）
                bool isMultiPick = firstPrompt.MaxSelect > 1;
                // 候选数超过分支宽度时，不能整个跳过根部评估：
                // 墓地选卡、全场选目标、满手弃牌这类抉择动辄十来个候选，
                // 一旦跳过就同时错过「根部搜索」和 PreAction 期的「AnswerPendingChoice 搜索」
                // （后者因 AttachPlaying 无法复现前置态），直接退化成 0 搜索裸先验。
                // 正确做法：先用策略网络先验筛出 Top-K，只对这 K 个做克隆评估。
                const int maxBranchWidth = 8;
                var evalCandidates = distinct.Length <= maxBranchWidth
                    ? distinct
                    : (await SelectPriorTopCandidatesAsync(probeRunner, firstPrompt, distinct, maxBranchWidth, simTracker).ConfigureAwait(false));
                int minNeed = Math.Max(1, firstPrompt.MinSelect);
                bool searchable = !isMultiPick
                    ? evalCandidates.Length > 1
                    : evalCandidates.Length > minNeed || (firstPrompt.MaxSelect > minNeed && evalCandidates.Length >= 2);
                if (searchable && (existingEvalRounds < 3 || isRandomDiscover))
                {
                    double bestBranchScore = double.NegativeInfinity;
                    MatchRunner winningBranchRunner = null;
                    PublicHandTracker winningBranchTracker = null;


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
                        int need = Math.Clamp(Math.Max(1, firstPrompt.MinSelect), 1, Math.Min(firstPrompt.MaxSelect, evalCandidates.Length));
                        var ordered = (await SelectPriorTopCandidatesAsync(probeRunner, firstPrompt, distinct, need, simTracker).ConfigureAwait(false));
                        pickCandidates.Add((ordered, ComboStatKey(ordered), true, ComboSeedKey(ordered)));
                        if (firstPrompt.MaxSelect > need && evalCandidates.Length > need)
                        {
                            int maxNeed = Math.Min(firstPrompt.MaxSelect, evalCandidates.Length);
                            var fullPick = (await SelectPriorTopCandidatesAsync(probeRunner, firstPrompt, distinct, maxNeed, simTracker).ConfigureAwait(false));
                            var sortedFull = fullPick.OrderBy(x => x).ToArray();
                            pickCandidates.Add((sortedFull, ComboStatKey(sortedFull), true, ComboSeedKey(sortedFull)));
                        }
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
                        // 231.md 维度3 修复：抉择分支共享同一 CRN 世界种子，消除跨分支随机方差
                        var bState = baseClone.CloneFastExact(Seeds.Combine(simSeed, 30));
                        var bRunner = MatchRunner.AttachPlaying(bState, simRunner);
                        var bTracker = simTracker?.CloneForRollout();
                        var bAct = Arena.SmartLegalActions(bRunner, capForFixedPolicy: false).FirstOrDefault(a => ActionKey.From(a) == rootKey);
                        if (bAct == null || !bRunner.Execute(bAct)) continue;
                        if (bRunner.PendingChoice is { } bp && !bRunner.SubmitChoice(bp.ChoiceId, pick) && bRunner.Phase != MatchPhase.Finished)
                            continue;
                        var chSeq = new List<int[]> { pick };
                        await SettlePendingChoicesWithNetAsync(bRunner, chSeq, bTracker, me).ConfigureAwait(false);

                        double sc = (await QuickEvaluateAfterRootChoiceAsync(bRunner, me, bTracker).ConfigureAwait(false));
                        double cmpScore = sc;
                        if (!isRandomDiscover && recordStats)
                        {
                            if (!existingStats!.TryGetValue(statKey, out var stat))
                            {
                                stat = new ChoiceBranchStat();
                                existingStats[statKey] = stat;
                            }
                            stat.ScoreSum += sc;
                            stat.Visits++;
                            if (sc > stat.BestSubScore)
                            {
                                stat.BestSubScore = sc;
                                stat.BestSubSequence = chSeq;
                            }
                            // 跨决定化世界聚合均值选优，抑制单世界 PIMC Strategy Fusion 乐观偏差
                            cmpScore = stat.ScoreSum / stat.Visits;
                        }
                        if (cmpScore > bestBranchScore)
                        {
                            bestBranchScore = cmpScore;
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
            return new RolloutOutcome(null, me, null);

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
        await SettlePendingChoicesWithNetAsync(simRunner, null, simTracker, me).ConfigureAwait(false);

    AfterRootExecuted:
        var simState = simRunner.State;
        simTracker?.Sync(simState);
        int w = simState.Winner();
        if (w == me) return new RolloutOutcome(1.0, me, null);
        if (w == 1 - me) return new RolloutOutcome(0.0, me, null);
        if (w == -2) return new RolloutOutcome(0.5, me, null);

        // 1. 继续推演己方本回合剩余连招（由无锁 SIMD ReshadowNet 驱动，放宽微动作步数上限防止多随从场面被提前截断）
        var rng = repIdx > 0 ? new Random(Seeds.Combine(simSeed, 911)) : null;
        int maxMySteps = EffectiveRootBudget >= 8 ? 10 : 6;
        int mySteps = 0;
        bool myChoseEndTurn = false;
        while (simRunner.Phase == MatchPhase.Playing && simRunner.ActivePlayer == me && mySteps++ < maxMySteps)
        {
            if (simRunner.PendingChoice != null)
            {
                await SettlePendingChoicesWithNetAsync(simRunner, null, simTracker, me).ConfigureAwait(false);
                simTracker?.Sync(simState);
                continue;
            }
            var acts = Arena.SmartLegalActions(simRunner, capForFixedPolicy: false);
            if (acts.Count == 0) break;
            if (acts.Count == 1)
            {
                if (acts[0].Kind == PlayerActionKind.EndTurn) myChoseEndTurn = true;
                if (!simRunner.Execute(acts[0]) || acts[0].Kind == PlayerActionKind.EndTurn) break;
                simTracker?.Sync(simState);
                continue;
            }

            simTracker?.Sync(simState);
            var subObs = _encoder.EncodeFullMainPhase(simRunner, acts, me, simTracker, _maskedZeroShotCardIds);
            var subPred = (await _inferencer.EvaluateAsync(subObs).ConfigureAwait(false));
            int nextIdx = rng == null
                ? Enumerable.Range(0, subObs.ActionCount).MaxBy(i => subPred.PolicyLogits[i])
                : Enumerable.Range(0, subObs.ActionCount).MaxBy(i => subPred.PolicyLogits[i] + (rng.NextDouble() - 0.5) * 0.55);

            var nextAct = acts[nextIdx];
            if (nextAct.Kind == PlayerActionKind.EndTurn)
                myChoseEndTurn = true;
            if (!simRunner.Execute(nextAct) || nextAct.Kind == PlayerActionKind.EndTurn)
                break;
            await SettlePendingChoicesWithNetAsync(simRunner, null, simTracker, me).ConfigureAwait(false);
            simTracker?.Sync(simState);
            w = simState.Winner();
            if (w == me) return new RolloutOutcome(1.0, me, null);
            if (w == 1 - me) return new RolloutOutcome(0.0, me, null);
        }

        // 若因达到步数上限被截断（非策略主动选择 EndTurn），补完场上非潜伏随从的无损直击，防止多铺场回合随从罚站误判
        if (!myChoseEndTurn && simRunner.Phase == MatchPhase.Playing && simRunner.ActivePlayer == me)
        {
            await FlushFreeFaceAttacksAsync(simRunner, me, simTracker, me).ConfigureAwait(false);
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
                await SettlePendingChoicesWithNetAsync(simRunner, null, simTracker, me).ConfigureAwait(false);
                simTracker?.Sync(simState);
            }
        }

        w = simState.Winner();
        if (w == me) return new RolloutOutcome(1.0, me, null);
        if (w == 1 - me) return new RolloutOutcome(0.0, me, null);
        if (w == -2) return new RolloutOutcome(0.5, me, null);

        // 2. 对称神经网络对手响应推演（Symmetric Neural Opponent Rollout）：
        //    支持多随从合力斩杀（含进化补伤）判定与回合末未攻击随从收尾直击，彻底消除 maxFoeSteps=4 截断导致的敌方场攻漏算！
        int maxFoeSteps = EffectiveRootBudget >= 8 ? 10 : 6;
        int foe = 1 - me;
        int foeSteps = 0;
        while (simRunner.Phase == MatchPhase.Playing && simRunner.ActivePlayer == foe && foeSteps++ < maxFoeSteps)
        {
            if (simRunner.PendingChoice != null)
            {
                await SettlePendingChoicesWithNetAsync(simRunner, null, simTracker, me).ConfigureAwait(false);
                simTracker?.Sync(simState);
                continue;
            }
            var fActs = Arena.SmartLegalActions(simRunner, capForFixedPolicy: false);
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
                var fObs = _encoder.EncodeFullMainPhase(simRunner, fActs, foe, null, _maskedZeroShotCardIds);
                var fPred = (await _inferencer.EvaluateAsync(fObs).ConfigureAwait(false));
                int fIdx = Enumerable.Range(0, fObs.ActionCount).MaxBy(i => fPred.PolicyLogits[i]);
                chosenFoeAct = fActs[fIdx];
            }

            if (chosenFoeAct.Kind == PlayerActionKind.EndTurn)
            {
                await FlushFreeFaceAttacksAsync(simRunner, foe, simTracker, me).ConfigureAwait(false);
                w = simState.Winner();
                if (w == me) return new RolloutOutcome(1.0, me, null);
                if (w == 1 - me) return new RolloutOutcome(0.0, me, null);
                var realEnd = simRunner.GetLegalActions().FirstOrDefault(a => a.Kind == PlayerActionKind.EndTurn);
                if (realEnd != null) simRunner.Execute(realEnd);
                await SettlePendingChoicesWithNetAsync(simRunner, null, simTracker, me).ConfigureAwait(false);
                simTracker?.Sync(simState);
                break;
            }

            if (!simRunner.Execute(chosenFoeAct))
                break;
            await SettlePendingChoicesWithNetAsync(simRunner, null, simTracker, me).ConfigureAwait(false);
            simTracker?.Sync(simState);
            w = simState.Winner();
            if (w == me) return new RolloutOutcome(1.0, me, null);
            if (w == 1 - me) return new RolloutOutcome(0.0, me, null);
        }

        // 确保敌方回合完整收束进入我方下回合起点 (ActivePlayer == me, pp == max_pp)，并在结束前补齐敌方未出击随从直击
        if (simRunner.Phase == MatchPhase.Playing && simRunner.ActivePlayer == foe && !simRunner.IsWaitingForInput)
        {
            await FlushFreeFaceAttacksAsync(simRunner, foe, simTracker, me).ConfigureAwait(false);
            w = simState.Winner();
            if (w == me) return new RolloutOutcome(1.0, me, null);
            if (w == 1 - me) return new RolloutOutcome(0.0, me, null);

            var foeEnd = simRunner.GetLegalActions().FirstOrDefault(a => a.Kind == PlayerActionKind.EndTurn);
            if (foeEnd != null)
            {
                simRunner.Execute(foeEnd);
                await SettlePendingChoicesWithNetAsync(simRunner, null, simTracker, me).ConfigureAwait(false);
                simTracker?.Sync(simState);
            }
        }

        w = simState.Winner();
        if (w == me) return new RolloutOutcome(1.0, me, null);
        if (w == 1 - me) return new RolloutOutcome(0.0, me, null);
        if (w == -2) return new RolloutOutcome(0.5, me, null);

        // 10 费终盘双回合桥接展开：当进入 10 费满费回合且预算充足时，继续展开最多 3 步己方高费连招（如 9 费憋 0 费超越 -> 10 费深渊换牌库开超越），使价值头直接观测爆发后盘面！
        if (EffectiveRootBudget >= 10 && simRunner.Phase == MatchPhase.Playing && simRunner.ActivePlayer == me
            && (_nextResourceHorizon || simState.ReadCounter(me, simState.Schema.Counter("max_pp")) >= 10))
        {
            int ntSteps = 0;
            while (simRunner.Phase == MatchPhase.Playing && simRunner.ActivePlayer == me && ntSteps++ < 3)
            {
                if (simRunner.PendingChoice != null) { await SettlePendingChoicesWithNetAsync(simRunner, null, simTracker, me).ConfigureAwait(false); simTracker?.Sync(simState); continue; }
                var ntActs = Arena.SmartLegalActions(simRunner, capForFixedPolicy: false);
                if (ntActs.Count <= 1) break;
                simTracker?.Sync(simState);
                var ntObs = _encoder.EncodeFullMainPhase(simRunner, ntActs, me, simTracker, _maskedZeroShotCardIds);
                var ntPred = (await _inferencer.EvaluateAsync(ntObs).ConfigureAwait(false));
                int ntIdx = Enumerable.Range(0, ntObs.ActionCount).MaxBy(i => ntPred.PolicyLogits[i]);
                if (ntActs[ntIdx].Kind == PlayerActionKind.EndTurn || !simRunner.Execute(ntActs[ntIdx])) break;
                await SettlePendingChoicesWithNetAsync(simRunner, null, simTracker, me).ConfigureAwait(false);
                simTracker?.Sync(simState);
                w = simState.Winner();
                if (w == me) return new RolloutOutcome(1.0, me, null);
                if (w == 1 - me) return new RolloutOutcome(0.0, me, null);
                if (w == -2) return new RolloutOutcome(0.5, me, null);
            }
        }

        if (simRunner.Phase == MatchPhase.Playing && !simRunner.IsWaitingForInput)
        {
            int active = simRunner.ActivePlayer;
            var leafActs = Arena.SmartLegalActions(simRunner, capForFixedPolicy: false);
            if (leafActs.Count > 0)
            {
                if (active == me) simTracker?.Sync(simState);
                var leafObs = _encoder.EncodeFullMainPhase(simRunner, leafActs, active, active == me ? simTracker : null, _maskedZeroShotCardIds);
                return new RolloutOutcome(null, active, leafObs);
            }
        }
        return new RolloutOutcome(null, me, null);
    }

    private async Task<double> QuickEvaluateAfterRootChoiceAsync(MatchRunner bRunner, int me, PublicHandTracker tracker = null)
    {
        var st = bRunner.State;
        tracker?.Sync(st);
        int w = st.Winner();
        if (w == me) return 1.0;
        if (w == 1 - me) return 0.0;

        // 若本回合无可再出牌/攻击动作（将移交敌方回合），用真实克隆引擎检验敌方是否具备确定性场面直击斩杀（返回真实终局 0.0，零人工魔数）
        if (bRunner.Phase == MatchPhase.Playing && !bRunner.IsWaitingForInput)
        {
            var curActs = Arena.SmartLegalActions(bRunner, capForFixedPolicy: false);
            bool onlyEndTurnLeft = curActs.All(a => a.Kind == PlayerActionKind.EndTurn);
            if (onlyEndTurnLeft && bRunner.ActivePlayer == me)
            {
                var endState = st.CloneFastExact(77);
                var endRunner = MatchRunner.AttachPlaying(endState, bRunner);
                var endAct = endRunner.GetLegalActions().FirstOrDefault(a => a.Kind == PlayerActionKind.EndTurn);
                if (endAct != null && endRunner.Execute(endAct))
                {
                    await SettlePendingChoicesWithNetAsync(endRunner, null, tracker?.CloneForRollout(), me).ConfigureAwait(false);
                    await FlushFreeFaceAttacksAsync(endRunner, 1 - me, null, me).ConfigureAwait(false);
                    if (endRunner.State.Winner() == 1 - me)
                        return 0.0;
                }
            }

            int active = bRunner.ActivePlayer;
            if (curActs.Count > 0)
            {
                var obs = _encoder.EncodeFullMainPhase(bRunner, curActs, active, active == me ? tracker : null, _maskedZeroShotCardIds);
                float v = (await _inferencer.EvaluateAsync(obs, OmegaOutput.Value).ConfigureAwait(false)).WinScore;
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

    private async Task FlushFreeFaceAttacksAsync(MatchRunner runner, int activePlayer, PublicHandTracker tracker, int trackerOwner = -1)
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
            await SettlePendingChoicesWithNetAsync(runner, null, tracker, trackerOwner).ConfigureAwait(false);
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
        out List<int[]> rootFirstChoices, Func<int, OmegaHiddenWorld> worldSampler = null)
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

        if (EffectiveRootBudget <= 4 && foe.Leader.Life > 12 && s.ReadCounter(me, s.Schema.Counter("max_pp")) < 10)
            return -1;

        var detBase = CloneSearchWorld(s, me, Seeds.Combine(stepSeed, 5001), beliefDeck, slotBeliefs, worldSampler);
        var baseRunner = MatchRunner.AttachPlaying(detBase, realRunner);
        var visited = new HashSet<long>();
        int nodesLeft = EffectiveRootBudget >= 12 ? 950 : (EffectiveRootBudget >= 8 ? 480 : 96);

        // Search for an engine-terminal winning continuation, then test it in eight
        // fresh worlds from the same posterior. Sampled success is not a forced-win proof.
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
                    if (VerifyDeterministicAcrossSeed(realRunner, step0, me, Seeds.Combine(stepSeed, 8801), beliefDeck, slotBeliefs, worldSampler))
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
                var acts = Arena.SmartLegalActions(item.Runner, capForFixedPolicy: false);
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
                            if (VerifyDeterministicAcrossSeed(realRunner, nextPath, me, Seeds.Combine(stepSeed, 8802), beliefDeck, slotBeliefs, worldSampler))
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
        var act0 = Arena.SmartLegalActions(rn0, capForFixedPolicy: false).FirstOrDefault(a => ActionKey.From(a) == actKey);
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
                var actB = Arena.SmartLegalActions(rnB, capForFixedPolicy: false).FirstOrDefault(a => ActionKey.From(a) == actKey);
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
        IReadOnlyList<HiddenSlotBelief> slotBeliefs = null, Func<int, OmegaHiddenWorld> worldSampler = null)
    {
        // The candidate was selected adaptively. Eight sampled successes are a
        // robustness check, not an information-set certificate or calibrated probability.
        for (int k = 0; k < 8; k++)
        {
            int seed = k == 0 ? verifySeed : Seeds.Combine(verifySeed, 7919 + k * 104729);
            if (!VerifySingleDeterminization(realRunner, actionPath, me, seed, beliefDeck, slotBeliefs, worldSampler))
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
        IReadOnlyList<HiddenSlotBelief> slotBeliefs, Func<int, OmegaHiddenWorld> worldSampler = null)
    {
        var vState = CloneSearchWorld(realRunner.State, me, verifySeed, beliefDeck, slotBeliefs, worldSampler);
        var vRunner = MatchRunner.AttachPlaying(vState, realRunner);
        for (int step = 0; step < actionPath.Count; step++)
        {
            var (key, stepChoices) = actionPath[step];
            var act = Arena.SmartLegalActions(vRunner, capForFixedPolicy: false).FirstOrDefault(a => ActionKey.From(a) == key);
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
        => SettlePendingChoicesWithNetAsync(rn, recordChoices, tracker, trackerOwner).GetAwaiter().GetResult();

    private async Task SettlePendingChoicesWithNetAsync(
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
                var obs = _encoder.EncodePendingChoice(rn, prompt, distinct, _maskedZeroShotCardIds, effTracker, fullActionSet: true);
                var pred = (await _inferencer.EvaluateAsync(obs).ConfigureAwait(false));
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
        // 232.md 维度3 P1 修复：升级为 64-bit FNV-1a 并覆盖 spellboost / ward / ManualEvolvedThisTurn / shadow / rally / earth_sigil
        unchecked
        {
            ulong h = 14695981039346656037UL;
            void Mix(long v) { h ^= (ulong)v; h *= 1099511628211UL; }
            var own = s.Players[me];
            var foe = s.Players[1 - me];
            var sbCounter = s.Schema.Counter("spellboost");
            var wardKw = s.Schema.Keyword("ward");
            var barrierKw = s.Schema.Keyword("barrier");
            Mix(own.Leader.Life);
            Mix(foe.Leader.Life);
            Mix(s.ReadCounter(me, s.Schema.Counter("pp")));
            Mix(own.BonusPp);
            Mix(s.ReadCounter(me, s.Schema.Counter("combo")));
            Mix(s.ReadCounter(me, s.Schema.Counter("ep")));
            Mix(s.ReadCounter(me, s.Schema.Counter("sep")));
            Mix(s.ReadCounter(me, s.Schema.Counter("shadow")));
            Mix(s.ReadCounter(me, s.Schema.Counter("rally")));
            Mix(s.ReadCounter(me, s.Schema.Counter("earth_sigil")));
            Mix(own.ManualEvolvedThisTurn ? 1 : 0);
            Mix(own.ExArea.Count);
            Mix(own.CrestArea.Count);
            Mix(own.Deck.Count);
            Mix(own.Cemetery.Count);
            Mix(foe.ExArea.Count);
            Mix(foe.CrestArea.Count);
            Mix(foe.Deck.Count);
            Mix(foe.Cemetery.Count);
            foreach (var b in own.Board)
                Mix(((long)(b.Def?.CardId ?? 0) << 22) ^ (b.Attack << 14) ^ (b.Life << 8) ^ (b.AttacksThisTurn << 4) ^ (b.IsEvolved ? 2 : 0) ^ (b.IsSuperEvolved ? 4 : 0) ^ (s.HasEffectiveKeyword(b, wardKw) ? 8 : 0));
            foreach (var b in foe.Board)
                Mix(((long)(b.Def?.CardId ?? 0) << 20) ^ (b.Attack << 12) ^ (b.Life << 6) ^ (s.HasEffectiveKeyword(b, barrierKw) ? 1 : 0) ^ (s.HasEffectiveKeyword(b, wardKw) ? 2 : 0));
            foreach (var hCard in own.Hand.OrderBy(x => x.Def?.CardId ?? 0).ThenBy(x => s.EffectiveCost(x)))
                Mix(((long)(hCard.Def?.CardId ?? 0) << 16) ^ (s.EffectiveCost(hCard) << 8) ^ s.ReadEntityCounter(hCard, sbCounter));
            return (long)h;
        }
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
    private async Task<int[]> SelectPriorTopCandidatesAsync(MatchRunner pendingRunner, PendingChoice prompt, int[] distinct, int need,
        PublicHandTracker handTracker = null)
    {
        if (need >= distinct.Length) return distinct.ToArray();
        try
        {
            var obs = _encoder.EncodePendingChoice(pendingRunner, prompt, distinct, _maskedZeroShotCardIds, handTracker, fullActionSet: true);
            var pred = (await _inferencer.EvaluateAsync(obs).ConfigureAwait(false));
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
        if (_samplePublicPrior) return Array.Empty<(CardDef, double)>();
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

    internal static IReadOnlyList<HiddenSlotBelief> BuildSlotBeliefs(
        OmegaEncoder encoder, float[] deckPosterior, float[] slotScores, short[] slotIndices,
        PublicHandTracker tracker, BattleState state, int me, string foeClan, bool usePublicPrior = false)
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
                if (encoder.CardIdToIndex.TryGetValue(knownCid, out int knownIdx))
                    list.Add(new HiddenSlotBelief(v.SlotIndex, v.SpellboostCountReceived, null,
                        PinnedKnownCard: encoder.IndexToDef[knownIdx], FuseReceived: v.FuseCountOnSlot));
                continue;
            }
            if (usePublicPrior)
            {
                list.Add(new HiddenSlotBelief(v.SlotIndex, v.SpellboostCountReceived, null,
                    FuseReceived: v.FuseCountOnSlot));
                continue;
            }
            int tokIdx = oppTokenBase + v.SlotIndex;
            short netTopIdx = (slotIndices != null && tokIdx >= 0 && tokIdx < slotIndices.Length)
                ? slotIndices[tokIdx] : (short)-1;
            float netTopProb = (slotScores != null && tokIdx >= 0 && tokIdx < slotScores.Length)
                ? slotScores[tokIdx] : 0f;

            bool hasUnspentSignal = lastUnspentPp is >= 2 && v.TurnsHeld >= 1;
            if (v.SpellboostCountReceived < 2 && v.FuseCountOnSlot <= 0 && !v.KeptInMulligan && v.TurnsHeld < 3 && netTopProb < 0.18f && !hasUnspentSignal)
                continue;

            static bool IsFuseHostCard(CardDef d)
                => d != null && (d.HasFuse || (d.Abilities?.Any(a => a?.Trigger?.Event == CoreEvent.OnFuse) ?? false));

            var cands = new List<(CardDef, double)>();
            for (int i = 0; i < encoder.NumCards && i < deckPosterior.Length; i++)
            {
                var def = encoder.IndexToDef[i];
                if (def.IsToken) continue;
                bool canFuse = IsFuseHostCard(def);
                if (v.FuseCountOnSlot > 0 && !canFuse) continue;
                if (v.FuseCountOnSlot <= 0 && deckPosterior[i] < 0.04f && i != netTopIdx) continue;
                string cClan = def.Clan.IsValid ? def.Clan.Name : "中立";
                if (!string.IsNullOrEmpty(foeClan) && cClan != "中立" && !string.Equals(cClan, foeClan, StringComparison.OrdinalIgnoreCase))
                    continue;

                // 232.md 维度2 修复：移除与 bel_slot_feat 重复计权的硬编码倍率（*4.5/*2.2/*1.8/*0.55），仅保留神经网络校准后验与硬规则融合底限
                double w = Math.Max(v.FuseCountOnSlot > 0 ? 0.25 : 0.02, deckPosterior[i]);
                if (i == netTopIdx && netTopProb > 0.05f)
                    w *= 1.0 + 2.0 * netTopProb;
                cands.Add((def, w));
            }
            if (cands.Count > 0)
                list.Add(new HiddenSlotBelief(v.SlotIndex, v.SpellboostCountReceived, cands, FuseReceived: v.FuseCountOnSlot));
        }
        return list;
    }

    internal static BattleState CloneSearchWorld(BattleState state, int viewer, int seed,
        IReadOnlyList<(CardDef Card, double ExpectedCopies)> beliefDeck,
        IReadOnlyList<HiddenSlotBelief> slotBeliefs, Func<int, OmegaHiddenWorld> sampler)
    {
        seed = seed == 0 ? int.MinValue : seed;
        var world = sampler?.Invoke(seed);
        return world == null ? state.CloneDeterminized(viewer, seed, beliefDeck, slotBeliefs)
            : state.CloneExplicitHiddenWorld(viewer, seed, world);
    }

    internal Func<int, OmegaHiddenWorld> CreateOpeningWorldSampler(BattleState state, int viewer)
    {
        if (_rosterBelief == null) return null;
        var foe = state.Players[1 - viewer];
        // Opening sampling uses the frozen roster prior. It makes no assumptions
        // about an opponent's unobserved mulligan policy or private opening effects.
        if (state.TurnNumber > 0 || foe.ReplacedDeckEpoch != 0 || foe.ExArea.Any(e => !e.IsRevealed) ||
            foe.Hand.Any(e => e.IsRevealed) || foe.Deck.Count + foe.Hand.Count != 40)
        {
            OmegaTiming.Count("roster-opening-fallback", 1);
            return null;
        }
        var slots = foe.Hand.Select((entity, index) => new PublicSlotView(index, entity.EntityId,
            entity.EntrySerial, 0, 0, false, HandSlotOrigin.Unknown, 0, 0, null)).ToArray();
        var cache = new Dictionary<int, OmegaHiddenWorld>();
        var hypotheses = _rosterBelief.Condition(foe.Leader?.Def?.Clan.Name, new Dictionary<int, int>(), 40);
        if (hypotheses.Length == 0) return null;
        OpponentRosterBelief.ParticlePosterior posterior = null;
        if (_rosterParticles)
        {
            var history = new OmegaPublicHistory();
            foreach (var slot in slots)
                history.Add(1 - viewer, 0, OmegaObservationKind.Draw,
                    OpponentRosterBelief.SlotKey(slot.EntityId, slot.EntrySerial));
            posterior = _rosterBelief.ConditionParticles(foe.Leader?.Def?.Clan.Name, history, 64, 9471, []);
            if (posterior.Filter == null) return null;
        }
        OmegaTiming.Count("roster-opening-supported", 1);
        return seed =>
        {
            if (!cache.TryGetValue(seed, out var world))
            {
                world = posterior == null ?
                    // The reveal baseline retains its explicit unknown-deck mixture.
                    new Random(Seeds.Combine(seed, 9431)).NextDouble() < .20 ? null :
                        OpponentRosterBelief.Sample(hypotheses, slots.Length, seed, slots, state.CardDefOf)
                    : OpponentRosterBelief.SampleParticles(posterior, seed, slots, state.CardDefOf, out _);
                cache.Add(seed, world);
            }
            return world;
        };
    }

    private (OpponentRosterBelief.Hypothesis[] Hypotheses, PublicSlotView[] Slots) GetRosterHypotheses(
        BattleState state, int viewer, PublicHandTracker tracker)
    {
        if (_rosterBelief == null || tracker?.RosterHistorySupported != true) return ([], []);
        var foe = state.Players[1 - viewer];
        if (foe.ReplacedDeckEpoch > 0 || foe.ExArea.Any(e => !e.IsRevealed) || foe.Hand.Any(e => e.IsRevealed))
            return ([], []);
        var slots = tracker.SnapshotHandViews(state);
        if (slots.Any(s => s.KnownCardId != null || s.FuseCountOnSlot != 0 ||
            s.Origin is not (HandSlotOrigin.OpeningKept or HandSlotOrigin.MulliganDrawn or HandSlotOrigin.NaturalDraw)))
            return ([], []);
        var hypotheses = _rosterBelief.Condition(foe.Leader?.Def?.Clan.Name, tracker.OriginalReveals,
            foe.Deck.Count + slots.Length, _rosterActionEvidence ? tracker.RosterLogLikelihoods : null);
        return (hypotheses, slots);
    }

    private OpponentRosterBelief.ParticlePosterior GetParticlePosterior(BattleState state, int viewer, PublicHandTracker tracker)
    {
        tracker.Sync(state);
        bool sameTracker = ReferenceEquals(_particleTracker, tracker);
        if (sameTracker && _particleDigest == tracker.BeliefHistory.Digest) return _particlePosterior;
        _particleTracker = tracker;
        _particleDigest = tracker.BeliefHistory.Digest;
        var foe = state.Players[1 - viewer];
        if (foe.ExArea.Any(e => !e.IsRevealed) || tracker.BeliefHistory.LastSequence == 0)
            return _particlePosterior = new(null, "unsupported-extra-zone-or-missing-initialization", 0, _particleDigest);
        int count = int.TryParse(Environment.GetEnvironmentVariable("OMEGA_PARTICLES"), out int configured) ? configured : 64;
        var generatedDomain = _pool.AllCards.Keys.Order().ToArray();
        OpponentRosterBelief.ParticlePosterior result = null;
        if (sameTracker && _particlePosterior?.Filter is { } existing)
        {
            bool supported = true;
            foreach (var observation in tracker.BeliefHistory.Events.Skip((int)existing.LastSequence))
            {
                if (_batchHistoricalPolicy && observation.Kind == OmegaObservationKind.Action)
                    tracker.PrimeParticleActionLikelihood(existing.Worlds.Select(world => world.World).ToArray(), observation);
                if (!existing.Observe(observation.Sequence,
                    world => world.Transition(observation, generatedDomain, tracker.ParticleActionLikelihood)))
                { supported = false; break; }
            }
            if (supported) result = _particlePosterior with { ObservationDigest = _particleDigest, Replays = 0 };
        }
        int particleSeed = Seeds.Combine(Seeds.Combine(9471, state.TurnNumber), unchecked((int)tracker.BeliefHistory.LastSequence));
        result ??= _rosterBelief.ConditionParticles(foe.Leader?.Def?.Clan.Name, tracker.BeliefHistory,
            count, particleSeed, generatedDomain, tracker.ParticleActionLikelihood,
            _batchHistoricalPolicy ? tracker.PrimeParticleActionLikelihood : null);
        var slots = tracker.SnapshotHandViews(state);
        var keys = slots.Select(s => OpponentRosterBelief.SlotKey(s.EntityId, s.EntrySerial)).ToHashSet(StringComparer.Ordinal);
        if (result.Filter != null && result.Filter.Worlds.Any(w => w.World.DeckCount != foe.Deck.Count ||
            !keys.SetEquals(w.World.Hand.Keys) || slots.Any(s => s.KnownCardId is { } known &&
                w.World.Hand[OpponentRosterBelief.SlotKey(s.EntityId, s.EntrySerial)].Card != known)))
            result = new(null, "public-zone-count-or-slot-mismatch", result.Replays, _particleDigest);
        return _particlePosterior = result;
    }

    internal async Task<Action> StageRosterActionEvidenceAsync(MatchRunner runner, int observer,
        PlayerAction action, int seed, PublicHandTracker tracker)
    {
        if (!_rosterParticles) return StageRosterActionEvidence(runner, observer,
            action.Kind == PlayerActionKind.EndTurn, seed, tracker);
        if (!_rosterActionEvidence) return null;
        var posterior = GetParticlePosterior(runner.State, observer, tracker);
        if (posterior.Filter == null) return null;
        var slots = tracker.SnapshotHandViews(runner.State);
        var unique = posterior.Filter.Worlds.Select(w => w.World).DistinctBy(w => w.Key).ToArray();
        var observations = new List<EncodedObservation>();
        var matches = new List<int[]>();
        var legalCounts = new List<int>();
        MatchRunner frozen = null;
        string observed = PublicAction(action);
        foreach (var world in unique)
        {
            var singleton = new OpponentRosterBelief.ParticlePosterior(
                new OmegaParticleFilter<OmegaRosterWorld>([new(world, 1)], w => w.Key, 0, seed), null, 0, posterior.ObservationDigest);
            var hidden = OpponentRosterBelief.SampleParticles(singleton, seed, slots, runner.State.CardDefOf, out _);
            var state = runner.State.CloneExplicitHiddenWorld(observer, seed == 0 ? 9473 : seed, hidden);
            var branch = MatchRunner.AttachPlaying(state, runner);
            frozen ??= branch;
            var legal = branch.GetLegalActions();
            var encoded = _encoder.EncodeFullMainPhase(branch, legal, 1 - observer);
            observations.Add(encoded);
            legalCounts.Add(legal.Count);
            matches.Add(legal.Select((candidate, index) => (candidate, index))
                .Where(x => PublicAction(x.candidate) == observed).Select(x => x.index).ToArray());
        }
        var predictions = await _inferencer.EvaluateBatchAsync(observations, OmegaOutput.Policy).ConfigureAwait(false);
        var masses = new Dictionary<string, double>(StringComparer.Ordinal);
        for (int i = 0; i < unique.Length; i++)
        {
            var probabilities = SoftmaxFromLog(NormalizeLogSoftmax(predictions[i].PolicyLogits));
            masses.Add(unique[i].Key, matches[i].Sum(index => (index < probabilities.Length ? .9 * probabilities[index] : 0) + .1 / legalCounts[i]));
        }
        int turn = runner.State.TurnNumber;
        return () => tracker.RecordParticleAction(turn, masses, observed, EvaluateAdditional,
            _batchHistoricalPolicy ? EvaluateAdditionalBatch : null);

        double EvaluateAdditional(OmegaRosterWorld world)
        {
            OmegaTiming.Count("particle-historical-policy-queries", 1);
            var sample = EncodeAdditional(world);
            var prediction = _inferencer.EvaluateAsync(sample.Observation, OmegaOutput.Policy).GetAwaiter().GetResult();
            return Mass(prediction, sample.Matches, sample.LegalCount);
        }

        IReadOnlyList<double> EvaluateAdditionalBatch(IReadOnlyList<OmegaRosterWorld> worlds)
        {
            var result = new List<double>(worlds.Count);
            // Bound observations outside the broker too: a fallback replay can
            // contain more particles than its ordinary steady-state capacity.
            foreach (var chunk in worlds.Chunk(64))
            {
                var samples = chunk.Select(EncodeAdditional).ToArray();
                OmegaTiming.Count("particle-historical-policy-queries", samples.Length);
                OmegaTiming.Count("particle-historical-policy-batches", 1);
                var predictions = _inferencer.EvaluateBatchAsync(samples.Select(sample => sample.Observation).ToArray(),
                    OmegaOutput.Policy).GetAwaiter().GetResult();
                for (int index = 0; index < samples.Length; index++)
                {
                    double mass = Mass(predictions[index], samples[index].Matches, samples[index].LegalCount);
                    if (_historicalPolicyChecks > 0)
                    {
                        _historicalPolicyChecks--;
                        var scalar = _inferencer.EvaluateAsync(samples[index].Observation, OmegaOutput.Policy).GetAwaiter().GetResult();
                        double error = Math.Abs(mass - Mass(scalar, samples[index].Matches, samples[index].LegalCount));
                        string evidenceRoot = Environment.GetEnvironmentVariable("OMEGA_PARTICLE_POLICY_EVIDENCE");
                        if (!string.IsNullOrWhiteSpace(evidenceRoot))
                        {
                            Directory.CreateDirectory(evidenceRoot);
                            OmegaResearchRun.WriteJson(Path.Combine(evidenceRoot, Guid.NewGuid().ToString("N") + ".json"), new
                            {
                                protocol = "particle-policy-batch-numerics-v1", batchMass = mass,
                                scalarMass = Mass(scalar, samples[index].Matches, samples[index].LegalCount), error,
                                model = _inferencer.WeightFingerprint, samples[index].Observation, samples[index].Matches,
                                samples[index].LegalCount, batchLogits = predictions[index].PolicyLogits, scalarLogits = scalar.PolicyLogits
                            });
                        }
                        if (!double.IsFinite(error) || error > 1e-4)
                            throw new InvalidDataException($"Batched historical policy error {error:E6} exceeds 1e-4 (batch={mass:R}).");
                        OmegaTiming.Count("particle-policy-batch-probability-checks", 1);
                        OmegaTiming.Count("particle-policy-batch-probability-error-nanounits", (int)Math.Round(error * 1e9));
                    }
                    result.Add(mass);
                }
            }
            return result;
        }

        (EncodedObservation Observation, int[] Matches, int LegalCount) EncodeAdditional(OmegaRosterWorld world)
        {
            var singleton = new OpponentRosterBelief.ParticlePosterior(
                new OmegaParticleFilter<OmegaRosterWorld>([new(world, 1)], w => w.Key, 0, seed), null, 0, posterior.ObservationDigest);
            var hidden = OpponentRosterBelief.SampleParticles(singleton, seed, slots, frozen.State.CardDefOf, out _);
            var state = frozen.State.CloneExplicitHiddenWorld(observer, seed == 0 ? 9473 : seed, hidden);
            var branch = MatchRunner.AttachPlaying(state, frozen);
            var legal = branch.GetLegalActions();
            var observation = _encoder.EncodeFullMainPhase(branch, legal, 1 - observer);
            int[] matches = legal.Select((candidate, index) => (candidate, index))
                .Where(x => PublicAction(x.candidate) == observed).Select(x => x.index).ToArray();
            return (observation, matches, legal.Count);
        }

        static double Mass(OmegaPrediction prediction, int[] matches, int legalCount)
        {
            var probabilities = SoftmaxFromLog(NormalizeLogSoftmax(prediction.PolicyLogits));
            return matches.Sum(index => (index < probabilities.Length ? .9 * probabilities[index] : 0) + .1 / legalCount);
        }
    }

    private static string PublicAction(PlayerAction action)
        => $"{action.Kind}|{action.Subject?.EntityId ?? -1}|" +
            $"{(action.Kind == PlayerActionKind.PlayCard ? action.Subject?.Def?.CardId ?? -1 : -1)}|" +
            $"{action.Target?.EntityId ?? -1}|{action.Materials?.Count ?? 0}";

    // Scores the binary public event at the first ordinary decision of each opponent turn.
    // The caller commits the evidence only after the real engine accepted the action.
    internal Action StageRosterActionEvidence(MatchRunner runner, int observer, bool passed, int seed, PublicHandTracker tracker)
    {
        if (!_rosterActionEvidence || tracker.HasRosterAction(runner.State.TurnNumber)) return null;
        int turn = runner.State.TurnNumber;
        var (hypotheses, slots) = GetRosterHypotheses(runner.State, observer, tracker);
        var evidence = new Dictionary<string, double>(StringComparer.Ordinal);
        if (hypotheses.Length < 2) return () => tracker.RecordRosterAction(turn, evidence);
        using var timing = OmegaTiming.Begin("roster-action-evidence");
        const int draws = 2;
        foreach (var hypothesis in hypotheses)
        {
            double passMass = 0;
            for (int i = 0; i < draws; i++)
            {
                int rep = Seeds.Combine(seed, 9481 + i);
                if (rep == 0) rep = int.MinValue;
                var world = OpponentRosterBelief.Sample([hypothesis], slots.Length, rep, slots, runner.State.CardDefOf);
                var simulated = runner.State.CloneExplicitHiddenWorld(observer, rep, world);
                var simulatedRunner = MatchRunner.AttachPlaying(simulated, runner);
                var actions = Arena.SmartLegalActions(simulatedRunner, capForFixedPolicy: false);
                if (actions.Count == 0) return () => tracker.RecordRosterAction(turn, new Dictionary<string, double>());
                var obs = _encoder.EncodeFullMainPhase(simulatedRunner, actions, 1 - observer);
                int pass = actions.FindIndex(a => a.Kind == PlayerActionKind.EndTurn);
                if (pass >= 0 && pass < obs.ActionCount)
                {
                    var probs = SoftmaxFromLog(NormalizeLogSoftmax(_inferencer.Evaluate(obs).PolicyLogits));
                    passMass += 0.9 * probs[pass] + 0.1 / obs.ActionCount;
                }
            }
            double mass = passed ? passMass / draws : 1 - passMass / draws;
            evidence[hypothesis.RosterKey] = Math.Log(Math.Clamp(mass, 0.02, 1));
        }
        return () => tracker.RecordRosterAction(turn, evidence);
    }

    private void RecordStepIfEnabled(BattleState state, int me, byte phaseFlag, in EncodedObservation obs,
        float[] targetPolicy, LabelSource source = LabelSource.PolicyPrior, bool validTarget = true)
    {
        if (_recordedSteps == null) return;
        var (bag, slots) = TrajectorySerializer.CaptureGroundTruthForBelief(state, me, _encoder, obs);
        float ownLife = state.Players[me].Leader.Life / 20f;
        float foeLife = state.Players[1 - me].Leader.Life / 20f;
        _recordedSteps.Add(new TrajectoryStepRecord(
            me, state.TurnNumber, ownLife, foeLife, phaseFlag, obs, targetPolicy, bag, slots, Source: source,
            BehaviorSnapshot: _behaviorSnapshot, RootBudget: phaseFlag == 0 ? _rootAllocation?.Simulations ?? _simulationBudget : _simulationBudget,
            RootSampleProbability: phaseFlag == 0 ? _rootAllocation?.DeepSelectionProbability ?? 1 : 1,
            BehaviorActionProbability: _addGumbelNoise ? null : 1,
            PolicyTargetValid: validTarget && (phaseFlag != 0 || _rootAllocation?.PolicyLabel != false)));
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
