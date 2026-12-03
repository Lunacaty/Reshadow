using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using ShadowverseFan.KernelV3.Ast;
using ShadowverseFan.KernelV3.Battle;
using ShadowverseFan.KernelV3.Core;
using ShadowverseFan.KernelV3.Vm;

namespace ShadowverseFan.DeckSearch.Omega;

/// <summary>
/// V2 最高上限合体搜索器：Gumbel-IS-MCTS（Gumbel 根部 Sequential Halving + 多步共享观测历史树 + 敌方 1 回合响应展开）：
///   1. 根节点（Depth 0）：采用 Danihelka Gumbel Sequential Halving + Completed-Q，在小预算（N=8~32）下零浪费、严格单调策略改进；
///   2. 树内部（Depth 1..D）：沿根方共享观测历史树递归展开多步连招，随算力提升（N=32~256）持续突破 1 步搜索天花板；
///   3. 敌方回合展开：己方结束回合后，在信念决定化世界中用冻结网络展开敌方 1 回合贪心响应，精准识别敌方反杀与清场；
///   4. 严格战争迷雾隔离：始终传入由 OpponentDeckPosterior 构造的非空信念先验给 CloneDeterminized；
///   5. 完整保留 227 全部契约（换牌返回 EntityId、精确采样分布 old_logp、65+ 跨页记录、跨进程确定性 Seeds.Combine）。
/// </summary>
internal sealed class OmegaHistoryPilot : IAsyncTacticalAgent
{
    private readonly OmegaEncoder _encoder;
    private readonly IOmegaInferencer _inferencer;
    private readonly int _simulationBudget;
    private readonly int _leafBatchSize;
    private readonly int _maxSearchDepth;
    private readonly double _cPuct;
    private readonly double _virtualLoss;
    private readonly bool _sampleFromVisitDistribution;
    private readonly float _temperature;
    private readonly bool _enableEnemyResponse;
    private readonly List<OnPolicyStepRecord> _onPolicyLog;
    private readonly long _episodeId;
    private int _loggedDecisionCounter;
    private Random _evaluationRng;

    private const double GumbelCVisit = 50.0;
    // 236.md 4.1 修复：由 0.15 提升至 0.50，使搜索实测的高胜率动作 (ΔQ >= 0.12) 能果断覆盖过自信错误先验
    private const double GumbelCScale = 0.50;

    private sealed class HistoryNode
    {
        public readonly string HistoryKey;
        public readonly int ActiveSeat;
        public readonly float[] Priors;
        public readonly float[] RawLogits;
        public readonly string[] ActionKeys;
        public readonly int[] Visits;
        public readonly double[] ValueSum;
        public readonly int[] VirtualInFlight;
        public int TotalVisits;
        // 229.md P2-8：按 (父动作索引, 动作后公开可观察哈希) 定位子节点，避免把不同公开结果混并到同一子树
        public readonly Dictionary<(int ActIdx, ulong PostHash), HistoryNode> Children = new();

        public HistoryNode(string key, float[] priors, float[] rawLogits, string[] actionKeys, int activeSeat)
        {
            HistoryKey = key;
            ActiveSeat = activeSeat;
            Priors = priors;
            RawLogits = rawLogits;
            ActionKeys = actionKeys;
            Visits = new int[priors.Length];
            ValueSum = new double[priors.Length];
            VirtualInFlight = new int[priors.Length];
        }
    }

    public int LastTranspositionHits { get; private set; }
    public int LastBatchedWaves { get; private set; }
    public int LastSimulationsRun { get; private set; }
    public int LastSimulationsRequested { get; private set; }
    public int LastSimulationsSucceeded { get; private set; }
    public int LastDeepTruncations { get; private set; }
    public int LastMaxDepthReached { get; private set; }
    public int LastActionMatchFailures { get; private set; }
    public float[] LastRootSamplingProbs { get; private set; } = Array.Empty<float>();

    public OmegaHistoryPilot(
        OmegaEncoder encoder,
        IOmegaInferencer inferencer,
        int simulationBudget = 16,
        int leafBatchSize = 4,
        int maxSearchDepth = 3,
        double cPuct = 1.5,
        double virtualLoss = 1.0,
        bool sampleFromVisitDistribution = false,
        float temperature = 1.0f,
        List<OnPolicyStepRecord> onPolicyLog = null,
        long episodeId = 0,
        bool enableEnemyResponse = true)
    {
        _encoder = encoder;
        _inferencer = inferencer;
        _simulationBudget = Math.Max(0, simulationBudget);
        _leafBatchSize = Math.Clamp(leafBatchSize, 1, 16);
        _maxSearchDepth = Math.Clamp(maxSearchDepth, 1, 8);
        _cPuct = cPuct;
        _virtualLoss = virtualLoss;
        _sampleFromVisitDistribution = sampleFromVisitDistribution;
        _temperature = Math.Max(1e-3f, temperature);
        _onPolicyLog = onPolicyLog;
        _episodeId = episodeId;
        _enableEnemyResponse = enableEnemyResponse;
        if (_onPolicyLog != null && _simulationBudget > 0)
            throw new InvalidOperationException("On-policy PPO logging requires simulationBudget=0; route search-improved policies to distillation.");
    }

    /// <summary>返回要换掉的手牌 EntityId（与 GumbelSearchPilot 及对局执行器严格一致）。</summary>
    internal bool UsesSampledPolicy => _simulationBudget == 0 && _sampleFromVisitDistribution;

    internal void InitializeMatchSampling(int seed)
    {
        if (UsesSampledPolicy)
            _evaluationRng = new Random(seed);
    }

    public int[] Mulligan(BattleState state, int player)
        => SampleMulligan(state, player, _evaluationRng?.Next(), null);

    public int[] AnswerPendingChoice(MatchRunner runner, PendingChoice prompt, PublicHandTracker handTracker = null)
    {
        return ChoosePending(runner, prompt, handTracker, _evaluationRng?.Next());
    }

    internal int[] SampleMulligan(BattleState state, int player, int? seed, PublicHandTracker tracker)
    {
        var obs = _encoder.EncodeMulligan(state, player);
        var pred = _inferencer.Evaluate(obs);
        var hand = state.Players[player].Hand;
        var selected = new List<int>();
        var order = new byte[obs.ActionCount];
        var rng = seed.HasValue ? new Random(seed.Value) : null;
        double logp = 0;
        for (int i = 0; i + 1 < obs.ActionCount; i += 2)
        {
            var policy = i == 0 ? pred : _inferencer.Evaluate(WithSelectionPrefix(obs, order, i / 2, obs.ActionCount / 2));
            var pick = SelectFromLogits(policy.PolicyLogits, [i, i + 1], rng, _temperature);
            order[pick.Action] = (byte)(i / 2 + 1);
            logp += pick.Logp;
            if (pick.Action == i + 1) selected.Add(hand[i / 2].EntityId);
        }
        OmegaActionAudit.Record("mulligan", hand.Count * 2, hand.Count * 2, obs.ActionCount);
        if (seed.HasValue && obs.ActionCount > 0)
            LogDecision(state, player, tracker, obs, 1, Array.FindIndex(order, rank => rank == 1), logp,
                pred.WinScore, order);
        return selected.ToArray();
    }

    internal int[] ChoosePending(MatchRunner runner, PendingChoice prompt, PublicHandTracker tracker, int? seed)
    {
        var candidates = prompt.Candidates.Distinct().ToArray();
        int maximum = Math.Min(prompt.MaxSelect, candidates.Length);
        if (maximum == 0) return [];
        if (prompt.MinSelect > maximum || maximum >= byte.MaxValue)
            throw new InvalidDataException($"Unsupported selection bounds {prompt.MinSelect}..{maximum}.");
        var obs = _encoder.EncodePendingChoice(runner, prompt, candidates, null, tracker, fullActionSet: true);
        if (prompt.MinSelect < maximum)
            obs = AppendStopAction(obs);
        var pred = _inferencer.Evaluate(obs);
        var order = new byte[obs.ActionCount];
        var remaining = Enumerable.Range(0, candidates.Length).ToList();
        var selected = new List<int>(maximum);
        var rng = seed.HasValue ? new Random(seed.Value) : null;
        double logp = 0;
        while (selected.Count < maximum)
        {
            bool mayStop = prompt.MinSelect < maximum && selected.Count >= prompt.MinSelect;
            if (mayStop) remaining.Add(candidates.Length);
            var policy = selected.Count == 0 ? pred : _inferencer.Evaluate(
                WithSelectionPrefix(obs, order, selected.Count, maximum));
            var pick = SelectFromLogits(policy.PolicyLogits, remaining, rng, _temperature);
            if (mayStop) remaining.RemoveAt(remaining.Count - 1);
            order[pick.Action] = (byte)(selected.Count + 1);
            logp += pick.Logp;
            if (pick.Action == candidates.Length) break;
            selected.Add(candidates[pick.Action]);
            remaining.Remove(pick.Action);
        }
        OmegaActionAudit.Record("pending", candidates.Length, candidates.Length, candidates.Length);
        if (seed.HasValue && obs.ActionCount > 1)
            LogDecision(runner.State, prompt.PlayerId, tracker, obs, 2,
                Array.FindIndex(order, rank => rank == 1), logp, pred.WinScore, order, prompt.MinSelect, maximum,
                midAbilityPending: runner.PreAction == null);
        return selected.ToArray();
    }

    internal static EncodedObservation WithSelectionPrefix(EncodedObservation observation, byte[] order, int selected, int capacity)
    {
        var features = (float[])observation.ActionFeatures.Clone();
        for (int i = 0; i < observation.ActionCount; i++)
        {
            int offset = i * OmegaEncoder.ActionFeatureDim;
            features[offset + 8] = order[i] / (float)capacity;
            features[offset + 9] = selected / (float)capacity;
        }
        return observation with { ActionFeatures = features };
    }

    private static EncodedObservation AppendStopAction(EncodedObservation obs)
    {
        int count = obs.ActionCount + 1;
        int width = Math.Max(count, OmegaEncoder.MaxActions);
        var result = obs with
        {
            ActionCount = count,
            ActionKinds = new byte[width], ActionSrcTokens = new byte[width], ActionDstTokens = new byte[width],
            ActionFeatures = new float[width * OmegaEncoder.ActionFeatureDim], LegalActionMask = new bool[width],
        };
        Array.Copy(obs.ActionKinds, result.ActionKinds, obs.ActionCount);
        Array.Copy(obs.ActionSrcTokens, result.ActionSrcTokens, obs.ActionCount);
        Array.Copy(obs.ActionDstTokens, result.ActionDstTokens, obs.ActionCount);
        Array.Copy(obs.ActionFeatures, result.ActionFeatures, obs.ActionCount * OmegaEncoder.ActionFeatureDim);
        Array.Fill(result.LegalActionMask, true, 0, count);
        result.ActionKinds[count - 1] = OmegaEncoder.KindStopChoice;
        return result;
    }

    internal static (int Action, double Logp) SelectFromLogits(float[] logits, IReadOnlyList<int> candidates,
        Random rng, float temperature)
    {
        int best = candidates[0];
        foreach (int i in candidates)
        {
            if (!float.IsFinite(logits[i])) throw new InvalidDataException("Non-finite behavior logits.");
            if (logits[i] > logits[best]) best = i;
        }
        if (rng == null) return (best, 0);
        double max = logits[best];
        double sum = 0;
        foreach (int i in candidates) sum += Math.Exp((logits[i] - max) / temperature);
        double draw = rng.NextDouble() * sum;
        foreach (int i in candidates)
        {
            double scaled = (logits[i] - max) / temperature;
            draw -= Math.Exp(scaled);
            if (draw < 0) return (i, scaled - Math.Log(sum));
        }
        return (best, -Math.Log(sum)); // Double rounding at the endpoint.
    }

    public int ChooseActionIndex(MatchRunner runner, IReadOnlyList<PlayerAction> legalActions, int stepSeed, PublicHandTracker handTracker = null)
        => ChooseActionIndexAsync(runner, legalActions, stepSeed, handTracker).GetAwaiter().GetResult();

    public async Task<int> ChooseActionIndexAsync(
        MatchRunner runner,
        IReadOnlyList<PlayerAction> legalActions,
        int stepSeed,
        PublicHandTracker handTracker = null)
    {
        LastTranspositionHits = 0;
        LastBatchedWaves = 0;
        LastSimulationsRun = 0;
        LastSimulationsRequested = 0;
        LastSimulationsSucceeded = 0;
        LastDeepTruncations = 0;
        LastMaxDepthReached = 0;
        LastActionMatchFailures = 0;

        if (legalActions == null || legalActions.Count == 0)
        {
            LastRootSamplingProbs = Array.Empty<float>();
            return 0;
        }
        if (legalActions.Count == 1)
        {
            LastRootSamplingProbs = new[] { 1f };
            return 0;
        }

        int viewer = runner.ActivePlayer;
        var paginated = _encoder.EncodeMainPhasePaginated(runner, legalActions, viewer, handTracker, maxPages: 0);
        var rootEval = OmegaActionAudit.EvaluatePaginated(_inferencer, paginated);

        float[] baseProbs = rootEval.PolicyProbs;

        if (_simulationBudget > 0 && !runner.IsWaitingForInput)
        {
            var beliefPrior = BuildBeliefDeckPrior(rootEval.OpponentDeckPosterior, runner.State, viewer);
            string opponentClan = runner.State.Players[1 - viewer].Leader?.Def?.Clan.Name;
            var slotBeliefs = GumbelSearchPilot.BuildSlotBeliefs(_encoder, rootEval.OpponentDeckPosterior,
                rootEval.HiddenSlotTopCardScores, rootEval.HiddenSlotTopCardIdx, handTracker, runner.State,
                viewer, opponentClan);
            var rootNode = new HistoryNode("ROOT", rootEval.PolicyProbs, rootEval.RawLogits, paginated.CanonicalKeys, viewer);
            // 235.md P0 修复：置换表必须绑定 (worldSeed, leafActive, viewer公共/手牌哈希, foe公共/手牌哈希)，
            // 彻底杜绝 leafActive == 1 - viewer 时不同己方手牌被别名碰撞成同一 TT 槽位
            var transposition = new Dictionary<(int WorldSeed, int LeafActive, ulong HashViewer, ulong HashFoe), float>();

            // 231.md 维度3 修复：标准 Gumbel(0,1) 噪声采样（确定性绑定 stepSeed），实现真正的 Gumbel Sequential Halving
            var gumbelNoise = new double[legalActions.Count];
            if (_sampleFromVisitDistribution)
            {
                var gRng = new Random(Seeds.Combine(stepSeed, 4099));
                for (int i = 0; i < legalActions.Count; i++)
                {
                    double u = Math.Clamp(gRng.NextDouble(), 1e-7, 1.0 - 1e-7);
                    gumbelNoise[i] = -Math.Log(-Math.Log(u));
                }
            }

            // 235.md 维度3 修复：限制 maxM <= budget/2（当 budget>=4 时），确保 Sequential Halving 至少完成 2 轮淘汰而非首轮耗尽预算
            int maxM = _simulationBudget >= 4
                ? Math.Min(legalActions.Count, Math.Clamp(_simulationBudget / 2, 2, 8))
                : Math.Min(legalActions.Count, Math.Max(1, _simulationBudget));
            var activeCandidates = Enumerable.Range(0, legalActions.Count)
                .OrderByDescending(i => gumbelNoise[i] + rootEval.RawLogits[i])
                .Take(maxM)
                .ToList();

            int rounds = Math.Max(1, (int)Math.Ceiling(Math.Log2(Math.Max(2, activeCandidates.Count))));
            int simsDone = 0;

            for (int r = 0; r < rounds && simsDone < _simulationBudget && activeCandidates.Count > 0; r++)
            {
                int remBudget = _simulationBudget - simsDone;
                int visitsPerCand = Math.Max(1, remBudget / Math.Max(1, (rounds - r) * activeCandidates.Count));
                var roundBatch = new List<int>(activeCandidates.Count * visitsPerCand);
                for (int v = 0; v < visitsPerCand && roundBatch.Count < remBudget; v++)
                    for (int ci = 0; ci < activeCandidates.Count && roundBatch.Count < remBudget; ci++)
                        roundBatch.Add(activeCandidates[ci]);
                // 每轮按 _leafBatchSize 切片批量评估
                for (int offset = 0; offset < roundBatch.Count && simsDone < _simulationBudget; offset += _leafBatchSize)
                {
                    int waveSize = Math.Min(_leafBatchSize, Math.Min(roundBatch.Count - offset, _simulationBudget - simsDone));
                    var pendingLeaves = new List<(List<(HistoryNode Node, int ActIdx)> Path, HistoryNode ExpandParent, int ExpandActIdx, ulong ExpandPostHash, string ExpandKey, int WorldSeed, ulong HashViewer, ulong HashFoe, EncodedObservation[] LeafPages, int LeafActivePlayer, string[] LeafActionKeys, float? ImmediateValue)>(waveSize);

                    for (int w = 0; w < waveSize; w++)
                    {
                        LastSimulationsRequested++;
                        int rootActIdx = roundBatch[offset + w];
                        // The seed shares the same world across candidates at a visit index.
                        int sampleSlot = (offset + w) / Math.Max(1, activeCandidates.Count);
                        int worldSeed = Seeds.Combine(stepSeed, (r * 997) + sampleSlot * 31 + 7);
                        var detState = GumbelSearchPilot.CloneSearchWorld(runner.State, viewer, worldSeed, beliefPrior, slotBeliefs, null);
                        var simRunner = MatchRunner.AttachPlaying(detState, runner);
                        var simTracker = handTracker?.CloneForRollout();

                        var path = new List<(HistoryNode Node, int ActIdx)>(_maxSearchDepth);
                        var curNode = rootNode;
                        bool simFailed = false;
                        float? immediateVal = null;
                        EncodedObservation[] leafPages = null;
                        int leafActive = viewer;
                        string[] leafKeys = null;
                        ulong leafHashViewer = 0;
                        ulong leafHashFoe = 0;
                        HistoryNode expandParent = null;
                        int expandActIdx = -1;
                        ulong expandPostHash = 0;
                        string expandKey = null;

                        try
                        {
                            for (int depth = 0; depth < _maxSearchDepth; depth++)
                            {
                                // Depth 0 由 Gumbel Sequential Halving 精确分配；Depth >= 1 由双向共享观测历史树 PUCT（己方最大化 V，敌方最大化 1-V）选择
                                int actIdx = depth == 0 ? rootActIdx : SelectPuctAction(curNode, viewer);
                                curNode.VirtualInFlight[actIdx]++;
                                path.Add((curNode, actIdx));
                                if (depth + 1 > LastMaxDepthReached) LastMaxDepthReached = depth + 1;

                                var simActs = Arena.SmartLegalActions(simRunner, capForFixedPolicy: false);
                                int matchedIdx = MatchActionByKeyExact(simActs, simRunner.State, curNode.ActionKeys[actIdx]);
                                if (matchedIdx < 0)
                                {
                                    LastActionMatchFailures++;
                                    simFailed = true;
                                    break;
                                }

                                if (!simRunner.Execute(simActs[matchedIdx]) && simRunner.Phase != MatchPhase.Finished)
                                {
                                    simFailed = true;
                                    break;
                                }
                                SettleChoicesGreedy(simRunner, viewer, simTracker);

                                if (simRunner.Phase == MatchPhase.Finished)
                                {
                                    int win = simRunner.State.Winner();
                                    immediateVal = win == viewer ? 1f : (win == 1 - viewer ? 0f : 0.5f);
                                    break;
                                }

                                // 双向共享观测历史树（V3 Opponent-PUCT）：己方或敌方节点若子树已存在且未达最大深度，沿 (actIdx, postActionPublicHash) 深入
                                // 若已达最大树深但轮到敌方回合且启用敌方响应：用冻结网络贪心收尾模拟敌方回合，精准识别反杀/清场
                                if (_enableEnemyResponse && simRunner.ActivePlayer != viewer && depth + 1 >= _maxSearchDepth)
                                {
                                    int foeSeat = simRunner.ActivePlayer;
                                    int foeSteps = 0;
                                    while (simRunner.Phase != MatchPhase.Finished && simRunner.ActivePlayer == foeSeat && foeSteps++ < 6)
                                    {
                                        if (simRunner.IsWaitingForInput) { SettleChoicesGreedy(simRunner, viewer, simTracker); continue; }
                                        var foeActs = Arena.SmartLegalActions(simRunner, capForFixedPolicy: false);
                                        if (foeActs.Count == 0) break;
                                        if (foeActs.Count == 1)
                                        {
                                            simRunner.Execute(foeActs[0]);
                                            SettleChoicesGreedy(simRunner, viewer, simTracker);
                                            continue;
                                        }
                                        var foeObs = _encoder.EncodeMainPhasePaginated(simRunner, foeActs, foeSeat, maxPages: 0);
                                        var foePred = OmegaActionAudit.EvaluatePaginated(_inferencer, foeObs);
                                        int bestFoe = 0;
                                        for (int fa = 1; fa < foePred.RawLogits.Length; fa++)
                                            if (foePred.RawLogits[fa] > foePred.RawLogits[bestFoe]) bestFoe = fa;
                                        simRunner.Execute(foeActs[bestFoe]);
                                        SettleChoicesGreedy(simRunner, viewer, simTracker);
                                    }
                                    if (simRunner.Phase == MatchPhase.Finished)
                                    {
                                        int win = simRunner.State.Winner();
                                        immediateVal = win == viewer ? 1f : (win == 1 - viewer ? 0f : 0.5f);
                                        break;
                                    }
                                }

                                leafActive = simRunner.ActivePlayer;
                                var nextActs = Arena.SmartLegalActions(simRunner, capForFixedPolicy: false);
                                bool willExpand = !simRunner.IsWaitingForInput && nextActs.Count > 1 &&
                                    (leafActive == viewer || _enableEnemyResponse) && depth + 1 < _maxSearchDepth;
                                var nextPag = _encoder.EncodeMainPhasePaginated(simRunner, nextActs, leafActive,
                                    leafActive == viewer ? simTracker : null,
                                    maxPages: willExpand ? 0 : 1);
                                leafPages = nextPag.Pages;
                                leafHashViewer = ComputePublicStateHash(simRunner.State, viewer);
                                leafHashFoe = ComputePublicStateHash(simRunner.State, 1 - viewer);
                                if (!willExpand && transposition.TryGetValue((worldSeed, leafActive, leafHashViewer, leafHashFoe), out float cachedVal))
                                {
                                    LastTranspositionHits++;
                                    immediateVal = cachedVal;
                                }
                                else if (willExpand)
                                {
                                    leafKeys = nextPag.CanonicalKeys;
                                    ulong nodeHash = ComputePolicyObservationHash(leafPages[0], leafActive, leafKeys);
                                    if (curNode.Children.TryGetValue((actIdx, nodeHash), out var childNode))
                                    {
                                        curNode = childNode;
                                        continue;
                                    }
                                    expandParent = curNode;
                                    expandActIdx = actIdx;
                                    expandPostHash = nodeHash;
                                    expandKey = $"{curNode.HistoryKey}|{curNode.ActionKeys[actIdx]}@{nodeHash:X16}";
                                }
                                break;
                            }
                        }
                        catch
                        {
                            simFailed = true;
                        }

                        if (simFailed)
                        {
                            foreach (var (node, actIdx) in path)
                                node.VirtualInFlight[actIdx]--;
                            continue;
                        }

                        pendingLeaves.Add((path, expandParent, expandActIdx, expandPostHash, expandKey, worldSeed, leafHashViewer, leafHashFoe, leafPages, leafActive, leafKeys, immediateVal));
                    }

                    var evalItems = new List<(int PendingIdx, int PageIdx, EncodedObservation Obs, OmegaOutput Mode)>();
                    for (int i = 0; i < pendingLeaves.Count; i++)
                    {
                        if (pendingLeaves[i].LeafPages is { Length: > 0 } pages)
                        {
                            var mode = pendingLeaves[i].ExpandParent != null ? OmegaOutput.Full : OmegaOutput.Value;
                            var obs = mode == OmegaOutput.Full ? OmegaActionAudit.MergeActionPages(pages) : pages[0];
                            evalItems.Add((i, 0, obs, mode));
                        }
                    }

                    var predMap = new Dictionary<(int PendingIdx, int PageIdx), OmegaPrediction>();
                    if (evalItems.Count > 0)
                    {
                        LastBatchedWaves++;
                        foreach (var grp in evalItems.GroupBy(x => x.Mode))
                        {
                            var arr = grp.ToArray();
                            var preds = await _inferencer.EvaluateBatchAsync(arr.Select(x => x.Obs).ToArray(), grp.Key).ConfigureAwait(false);
                            for (int k = 0; k < arr.Length; k++)
                                predMap[(arr[k].PendingIdx, arr[k].PageIdx)] = preds[k];
                        }
                    }

                    for (int i = 0; i < pendingLeaves.Count; i++)
                    {
                        var leaf = pendingLeaves[i];
                        float v;
                        if (leaf.ImmediateValue.HasValue)
                        {
                            v = leaf.ImmediateValue.Value;
                        }
                        else if (predMap.TryGetValue((i, 0), out var pr0))
                        {
                            v = leaf.LeafActivePlayer == viewer ? pr0.WinScore : (1f - pr0.WinScore);
                            if (leaf.HashViewer != 0 || leaf.HashFoe != 0)
                                transposition[(leaf.WorldSeed, leaf.LeafActivePlayer, leaf.HashViewer, leaf.HashFoe)] = v;
                            if (leaf.ExpandParent != null && leaf.LeafActionKeys is { Length: > 0 } && !leaf.ExpandParent.Children.ContainsKey((leaf.ExpandActIdx, leaf.ExpandPostHash)))
                            {
                                var combinedLogits = pr0.PolicyLogits;
                                if (combinedLogits.Length != leaf.LeafActionKeys.Length)
                                    throw new InvalidDataException("Search leaf policy does not cover its action set.");
                                var childPriors = SoftmaxLogits(combinedLogits, leaf.LeafActionKeys.Length);
                                leaf.ExpandParent.Children[(leaf.ExpandActIdx, leaf.ExpandPostHash)] = new HistoryNode(leaf.ExpandKey, childPriors, combinedLogits, leaf.LeafActionKeys, leaf.LeafActivePlayer);
                            }
                        }
                        else
                        {
                            foreach (var (node, actIdx) in leaf.Path)
                                node.VirtualInFlight[actIdx]--;
                            continue;
                        }

                        LastSimulationsSucceeded++;

                        foreach (var (node, actIdx) in leaf.Path)
                        {
                            node.VirtualInFlight[actIdx]--;
                            node.Visits[actIdx]++;
                            node.ValueSum[actIdx] += v;
                            node.TotalVisits++;
                        }
                        simsDone++;
                    }
                }

                // 本轮淘汰赛结束后，按 Gumbel Completed-Q 分数淘汰后半候选（保留 Top ceil(k/2)，未访问动作使用 v_mix 估值）
                if (activeCandidates.Count > 1)
                {
                    int maxVisit = rootNode.Visits.Length > 0 ? rootNode.Visits.Max() : 0;
                    double qScale = (GumbelCVisit + maxVisit) * GumbelCScale;
                    double visPrior = 0.0, wQSum = 0.0;
                    for (int a = 0; a < rootNode.Priors.Length; a++)
                    {
                        if (rootNode.Visits[a] > 0)
                        {
                            visPrior += rootNode.Priors[a];
                            wQSum += rootNode.Priors[a] * (rootNode.ValueSum[a] / rootNode.Visits[a]);
                        }
                    }
                    double vMix = (rootEval.WinScore + rootNode.TotalVisits * (visPrior > 1e-6 ? wQSum / visPrior : rootEval.WinScore))
                                  / (1.0 + rootNode.TotalVisits);
                    int keep = Math.Max(1, (activeCandidates.Count + 1) / 2);
                    activeCandidates = activeCandidates
                        .OrderByDescending(a =>
                        {
                            double q = rootNode.Visits[a] > 0 ? rootNode.ValueSum[a] / rootNode.Visits[a] : vMix;
                            return gumbelNoise[a] + rootNode.RawLogits[a] + qScale * q;
                        })
                        .Take(keep)
                        .ToList();
                }
            }

            LastSimulationsRun = simsDone;
            // 用 Danihelka Completed-Q 构造改进根分布（保证小预算下严格单调策略改进）
            baseProbs = BuildGumbelCompletedQDistribution(rootNode, rootEval.WinScore);
        }

        if (_simulationBudget == 0 && _sampleFromVisitDistribution)
        {
            LastRootSamplingProbs = SoftmaxLogits(rootEval.RawLogits, rootEval.RawLogits.Length, _temperature);
            var pick = SelectFromLogits(rootEval.RawLogits, Enumerable.Range(0, legalActions.Count).ToArray(),
                new Random(stepSeed), _temperature);
            LogDecision(runner.State, viewer, handTracker, paginated.Pages, 0, pick.Action, pick.Logp, rootEval.WinScore);
            return pick.Action;
        }
        LastRootSamplingProbs = BuildExactSamplingDistribution(baseProbs, _sampleFromVisitDistribution, _temperature);
        return SampleFromExactDistribution(LastRootSamplingProbs, stepSeed);
    }

    private void LogDecision(BattleState state, int viewer, PublicHandTracker tracker, EncodedObservation obs,
        byte phase, int chosen, double logp, float value, byte[] order, int min = 0, int max = 0,
        bool midAbilityPending = false)
    {
        if (_onPolicyLog == null) return;
        int width = OmegaEncoder.MaxActions;
        if (obs.ActionCount <= width)
        {
            LogDecision(state, viewer, tracker, [obs], phase, chosen, logp, value, order, min, max, midAbilityPending);
            return;
        }
        var pages = new EncodedObservation[(obs.ActionCount + width - 1) / width];
        for (int page = 0; page < pages.Length; page++)
        {
            int start = page * width;
            int count = Math.Min(width, obs.ActionCount - start);
            int dim = OmegaEncoder.ActionFeatureDim;
            var storage = obs with
            {
                ActionCount = count,
                ActionKinds = new byte[width], ActionSrcTokens = new byte[width], ActionDstTokens = new byte[width],
                ActionFeatures = new float[width * dim], LegalActionMask = new bool[width],
            };
            Array.Copy(obs.ActionKinds, start, storage.ActionKinds, 0, count);
            Array.Copy(obs.ActionSrcTokens, start, storage.ActionSrcTokens, 0, count);
            Array.Copy(obs.ActionDstTokens, start, storage.ActionDstTokens, 0, count);
            Array.Copy(obs.ActionFeatures, start * dim, storage.ActionFeatures, 0, count * dim);
            Array.Copy(obs.LegalActionMask, start, storage.LegalActionMask, 0, count);
            pages[page] = storage;
        }
        LogDecision(state, viewer, tracker, pages, phase, chosen, logp, value, order, min, max, midAbilityPending);
    }

    private void LogDecision(BattleState state, int viewer, PublicHandTracker tracker, EncodedObservation[] pages,
        byte phase, int chosen, double logp, float value, byte[] order = null, int min = 0, int max = 0,
        bool midAbilityPending = false)
    {
        if (_onPolicyLog == null) return;
        int width = OmegaEncoder.MaxActions;
        var hiddenBag = ExtractTrueHiddenBag(state, viewer, tracker, pages[0].ObservedOppBag, midAbilityPending);
        var hiddenSlots = new short[OmegaEncoder.MaxEntityTokens];
        Array.Fill(hiddenSlots, (short)-1);
        var opponentHand = state.Players[1 - viewer].Hand;
        int start = 3 + state.Players[viewer].Hand.Count;
        for (int i = 0; i < opponentHand.Count && start + i < hiddenSlots.Length; i++)
        {
            int token = start + i;
            var card = opponentHand[i];
            var def = card.OriginalDef ?? card.Def;
            if (card.IsOriginFromDeck && !card.IsRevealed && def is { IsToken: false } &&
                pages[0].CardIndices[token] == -1 && !pages[0].PadMask[token] &&
                Math.Abs(pages[0].EntityFeatures[token * OmegaEncoder.EntityFeatureDim] - 5f) < .1f &&
                _encoder.CardIdToIndex.TryGetValue(def.CardId, out int index))
                hiddenSlots[token] = (short)index;
        }
        int step = _loggedDecisionCounter++;
        long decision = (_episodeId << 12) ^ (uint)(step * 2 + viewer);
        for (int page = 0; page < pages.Length; page++)
        {
            bool chosenPage = page == chosen / width;
            byte[] ranks = null;
            if (order != null)
            {
                ranks = new byte[width];
                Array.Copy(order, page * width, ranks, 0, pages[page].ActionCount);
            }
            _onPolicyLog.Add(new OnPolicyStepRecord(
                _episodeId, (byte)viewer, (short)state.TurnNumber, phase, chosenPage, false, 1,
                chosenPage ? (short)(chosen % width) : (short)-1, chosenPage ? (float)logp : 0f, value,
                0f, null, pages[page], hiddenBag, AuxValidMask: 0,
                StepIndex: step, DecisionId: decision, PageIndex: (short)page, PageCount: (short)pages.Length,
                OwnLifeNorm: Math.Max(0, state.Players[viewer].Leader.Life) / 20f,
                FoeLifeNorm: Math.Max(0, state.Players[1 - viewer].Leader.Life) / 20f,
                SelectionOrder: ranks, MinSelections: (short)min, MaxSelections: (short)max, TrueHiddenSlotCards: hiddenSlots));
        }
    }

    private void SettleChoicesGreedy(MatchRunner simRunner, int viewer, PublicHandTracker tracker)
    {
        int guard = 0;
        while (simRunner.IsWaitingForInput && simRunner.Phase != MatchPhase.Finished && guard++ < 8)
        {
            var p = simRunner.PendingChoice;
            if (p == null) break;
            var ans = AnswerPendingChoice(simRunner, p, p.PlayerId == viewer ? tracker : null);
            if (!simRunner.SubmitChoice(p.ChoiceId, ans)) break;
        }
    }

    /// <summary>生成 Gumbel Sequential Halving 多轮预算分配表。</summary>
    private static List<List<int>> BuildSequentialHalvingSchedule(List<int> initialCandidates, int budget)
    {
        var schedule = new List<List<int>>();
        if (initialCandidates.Count == 0 || budget <= 0) return schedule;
        int rounds = Math.Max(1, (int)Math.Ceiling(Math.Log2(Math.Max(2, initialCandidates.Count))));
        int remaining = budget;
        int k = initialCandidates.Count;
        for (int r = 0; r < rounds && remaining > 0; r++)
        {
            int visitsPerCand = Math.Max(1, remaining / Math.Max(1, (rounds - r) * k));
            var roundList = new List<int>(k * visitsPerCand);
            for (int v = 0; v < visitsPerCand && remaining > 0; v++)
            {
                for (int i = 0; i < k && remaining > 0; i++)
                {
                    roundList.Add(initialCandidates[i % initialCandidates.Count]);
                    remaining--;
                }
            }
            if (roundList.Count > 0) schedule.Add(roundList);
            k = Math.Max(1, (k + 1) / 2);
        }
        return schedule;
    }

    /// <summary>Danihelka Completed-Q 改进策略分布：已访问动作使用真实 Q，未访问动作使用 v_mix 混合估值。</summary>
    private static float[] BuildGumbelCompletedQDistribution(HistoryNode node, float rootV)
    {
        int n = node.Priors.Length;
        if (n == 0 || node.TotalVisits <= 0)
            return (float[])node.Priors.Clone();

        double visitedPriorSum = 0.0;
        double weightedQSum = 0.0;
        int maxVisit = 0;
        for (int a = 0; a < n; a++)
        {
            if (node.Visits[a] > maxVisit) maxVisit = node.Visits[a];
            if (node.Visits[a] > 0)
            {
                double q = node.ValueSum[a] / node.Visits[a];
                visitedPriorSum += node.Priors[a];
                weightedQSum += node.Priors[a] * q;
            }
        }
        double vMix = (rootV + node.TotalVisits * (visitedPriorSum > 1e-6 ? weightedQSum / visitedPriorSum : rootV))
                      / (1.0 + node.TotalVisits);
        double qScale = (GumbelCVisit + maxVisit) * GumbelCScale;

        var improvedLogits = new float[n];
        for (int a = 0; a < n; a++)
        {
            double q = node.Visits[a] > 0 ? node.ValueSum[a] / node.Visits[a] : vMix;
            improvedLogits[a] = (float)(node.RawLogits[a] + qScale * q);
        }
        return SoftmaxLogits(improvedLogits, n);
    }

    internal IReadOnlyList<(CardDef Card, double ExpectedCopies)> BuildBeliefDeckPrior(
        float[] posterior, BattleState state, int viewer)
    {
        var list = new List<(CardDef Card, double ExpectedCopies)>();
        if (posterior != null)
        {
            int n = Math.Min(posterior.Length, _encoder.IndexToDef.Count);
            for (int i = 0; i < n; i++)
            {
                if (posterior[i] > 1e-4f && !_encoder.IndexToDef[i].IsToken)
                    list.Add((_encoder.IndexToDef[i], posterior[i]));
            }
        }
        if (list.Count == 0)
        {
            string foeClan = state.Players[1 - viewer].Leader?.Def?.Clan.Name ?? "中立";
            foreach (var def in _encoder.IndexToDef)
            {
                if (def.IsToken) continue;
                string cName = def.Clan.IsValid ? (def.Clan.Name ?? "中立") : "中立";
                if (cName == "中立" || cName == foeClan)
                    list.Add((def, 1.0));
            }
        }
        return list;
    }

    private static float[] SoftmaxLogits(float[] logits, int count, float temperature = 1f)
    {
        int n = Math.Min(count, logits?.Length ?? 0);
        if (n <= 0) return Array.Empty<float>();
        float maxL = float.NegativeInfinity;
        for (int i = 0; i < n; i++) if (logits[i] > maxL) maxL = logits[i];
        var res = new float[count];
        double sum = 0.0;
        for (int i = 0; i < n; i++)
        {
            double e = Math.Exp(((double)logits[i] - maxL) / temperature);
            res[i] = (float)e;
            sum += e;
        }
        double inv = sum > 0.0 ? 1.0 / sum : 1.0 / n;
        for (int i = 0; i < n; i++) res[i] = (float)(res[i] * inv);
        return res;
    }

    private int SelectPuctAction(HistoryNode node, int viewer)
    {
        if (node.ActiveSeat != viewer)
        {
            // Root-world returns can depend on cards this actor cannot see.
            // Its frozen observation policy alone selects the simulated response.
            int response = 0;
            for (int a = 1; a < node.Priors.Length; a++)
                if (node.Priors[a] > node.Priors[response]) response = a;
            return response;
        }
        int totalInFlight = 0;
        for (int a = 0; a < node.VirtualInFlight.Length; a++)
            totalInFlight += node.VirtualInFlight[a];
        double sqrtTotal = Math.Sqrt(Math.Max(1.0, node.TotalVisits + totalInFlight + 1.0));
        // 232.md 维度3 修复：KataGo 风格动态 FPU（替代写死 0.5）+ 接入真实 _virtualLoss
        double parentQViewer = node.TotalVisits > 0
            ? node.ValueSum.Sum() / node.TotalVisits
            : 0.5;
        double fpu = Math.Clamp(parentQViewer - 0.15, 0.05, 0.95);
        double vl = Math.Max(0.1, _virtualLoss);
        int best = 0;
        double bestScore = double.NegativeInfinity;
        for (int a = 0; a < node.Priors.Length; a++)
        {
            double effN = node.Visits[a] + node.VirtualInFlight[a] * vl;
            double q = effN > 0.0
                ? node.ValueSum[a] / effN
                : fpu;
            double u = _cPuct * node.Priors[a] * sqrtTotal / (1.0 + effN);
            double score = q + u;
            if (score > bestScore) { bestScore = score; best = a; }
        }
        return best;
    }

    internal static float[] BuildExactSamplingDistribution(float[] baseProbs, bool stochastic, float temperature)
    {
        int n = baseProbs.Length;
        var dist = new float[n];
        if (n == 0) return dist;
        if (!stochastic)
        {
            int best = 0;
            for (int i = 1; i < n; i++)
                if (baseProbs[i] > baseProbs[best]) best = i;
            dist[best] = 1f;
            return dist;
        }
        double invT = 1.0 / Math.Max(1e-3, temperature);
        double maxLog = double.NegativeInfinity;
        var logScaled = new double[n];
        for (int i = 0; i < n; i++)
        {
            double lv = Math.Log(Math.Max(1e-8, baseProbs[i])) * invT;
            logScaled[i] = lv;
            if (lv > maxLog) maxLog = lv;
        }
        double sum = 0.0;
        for (int i = 0; i < n; i++)
        {
            double e = Math.Exp(logScaled[i] - maxLog);
            logScaled[i] = e;
            sum += e;
        }
        double inv = sum > 0.0 ? 1.0 / sum : 1.0 / n;
        for (int i = 0; i < n; i++) dist[i] = (float)(logScaled[i] * inv);
        return dist;
    }

    private static int SampleFromExactDistribution(float[] samplingProbs, int seed)
    {
        var rng = new Random(seed);
        double r = rng.NextDouble();
        double acc = 0.0;
        for (int i = 0; i < samplingProbs.Length; i++)
        {
            acc += samplingProbs[i];
            if (acc >= r) return i;
        }
        return Math.Max(0, samplingProbs.Length - 1);
    }

    private static int MatchActionByKeyExact(IReadOnlyList<PlayerAction> acts, BattleState state, string targetKey)
    {
        for (int i = 0; i < acts.Count; i++)
            if (OmegaActionAudit.CanonicalActionKey(acts[i], state) == targetKey)
                return i;
        return -1;
    }

    internal static ulong ComputePolicyObservationHash(EncodedObservation obs, int actor,
        IReadOnlyList<string> actionKeys = null)
    {
        unchecked
        {
            ulong hash = 14695981039346656037UL;
            void Mix(uint value) => hash = (hash ^ value) * 1099511628211UL;
            Mix((uint)actor);
            Mix(obs.OpponentClanIdx);
            foreach (var card in obs.CardIndices) Mix((uint)card);
            foreach (var padding in obs.PadMask) Mix(padding ? 1u : 0u);
            foreach (var feature in obs.EntityFeatures) Mix(BitConverter.SingleToUInt32Bits(feature));
            foreach (var count in obs.OwnDeckBag) Mix(count);
            foreach (var count in obs.ObservedOppBag) Mix(count);
            if (actionKeys != null)
            {
                foreach (var key in actionKeys)
                {
                    Mix((uint)key.Length);
                    foreach (char c in key) Mix(c);
                }
            }
            return hash;
        }
    }

    internal static ulong ComputePublicStateHash(BattleState s, int viewer)
    {
        unchecked
        {
            ulong h = 14695981039346656037UL;
            void Mix(long v) { h ^= (ulong)v; h *= 1099511628211UL; }
            bool HasKw(RuntimeEntity e, string k) => e != null && s.HasEffectiveKeyword(e, s.Schema.Keyword(k));
            long KwBits(RuntimeEntity e)
            {
                long bits = 0;
                if (HasKw(e, "ward")) bits |= 1L << 0;
                if (HasKw(e, "barrier")) bits |= 1L << 1;
                if (HasKw(e, "bane")) bits |= 1L << 2;
                if (HasKw(e, "storm")) bits |= 1L << 3;
                if (HasKw(e, "rush")) bits |= 1L << 4;
                if (HasKw(e, "ambush")) bits |= 1L << 5;
                if (HasKw(e, "intimidate")) bits |= 1L << 6;
                if (HasKw(e, "cannot_attack")) bits |= 1L << 7;
                if (e.IsEvolved) bits |= 1L << 8;
                if (e.IsSuperEvolved) bits |= 1L << 9;
                return bits;
            }

            int foeSeat = 1 - viewer;
            var own = s.Players[viewer];
            var foe = s.Players[foeSeat];
            Mix(s.TurnNumber);
            Mix(s.ActivePlayer);
            Mix(own.Leader.Life);
            Mix(foe.Leader.Life);
            Mix(own.Leader.MaxLife);
            Mix(foe.Leader.MaxLife);
            Mix(KwBits(own.Leader));
            Mix(KwBits(foe.Leader));
            // 232.md 维度3 P1 修复：双方全量公开资源计数器 + ManualEvolvedThisTurn + 纹章 CardId
            Mix(s.ReadCounter(viewer, s.Schema.Counter("pp")));
            Mix(s.ReadCounter(viewer, s.Schema.Counter("max_pp")));
            Mix(own.BonusPp);
            Mix(s.ReadCounter(viewer, s.Schema.Counter("ep")));
            Mix(s.ReadCounter(viewer, s.Schema.Counter("sep")));
            Mix(s.ReadCounter(viewer, s.Schema.Counter("combo")));
            Mix(s.ReadCounter(viewer, s.Schema.Counter("shadow")));
            Mix(s.ReadCounter(viewer, s.Schema.Counter("rally")));
            Mix(s.ReadCounter(viewer, s.Schema.Counter("earth_sigil")));
            Mix(own.ManualEvolvedThisTurn ? 1 : 0);

            Mix(s.ReadCounter(foeSeat, s.Schema.Counter("pp")));
            Mix(s.ReadCounter(foeSeat, s.Schema.Counter("max_pp")));
            Mix(foe.BonusPp);
            Mix(s.ReadCounter(foeSeat, s.Schema.Counter("ep")));
            Mix(s.ReadCounter(foeSeat, s.Schema.Counter("sep")));
            Mix(s.ReadCounter(foeSeat, s.Schema.Counter("combo")));
            Mix(s.ReadCounter(foeSeat, s.Schema.Counter("shadow")));
            Mix(s.ReadCounter(foeSeat, s.Schema.Counter("rally")));
            Mix(s.ReadCounter(foeSeat, s.Schema.Counter("earth_sigil")));
            Mix(foe.ManualEvolvedThisTurn ? 1 : 0);

            Mix(own.Hand.Count);
            Mix(foe.Hand.Count);
            Mix(own.Deck.Count);
            Mix(foe.Deck.Count);
            Mix(own.Cemetery.Count);
            Mix(foe.Cemetery.Count);
            Mix(own.CrestArea.Count);
            Mix(foe.CrestArea.Count);
            foreach (var cr in own.CrestArea) Mix(((long)(cr.Def?.CardId ?? 0) << 8) ^ cr.Life ^ 0x1111);
            foreach (var cr in foe.CrestArea) Mix(((long)(cr.Def?.CardId ?? 0) << 8) ^ cr.Life ^ 0x2222);
            Mix(own.ExArea.Count);
            Mix(foe.ExArea.Count);

            var sbCounter = s.Schema.Counter("spellboost");
            var fuseCounter = s.Schema.Counter("fuse_count");
            foreach (var c in own.Hand)
                Mix(((long)(c.Def?.CardId ?? 0) << 16) ^ (s.EffectiveCost(c) << 8) ^ (s.ReadEntityCounter(c, sbCounter) << 4) ^ s.ReadEntityCounter(c, fuseCounter) ^ (c.Attack << 2) ^ c.Life);
            foreach (var c in foe.Hand)
                if (c.IsRevealed) Mix(((long)(c.Def?.CardId ?? 0) << 12) ^ (s.EffectiveCost(c) << 4) ^ 0x5A5A);
            foreach (var b in own.Board)
                Mix(((long)(b.Def?.CardId ?? 0) << 20) ^ (b.Attack << 12) ^ (b.Life << 6) ^ (b.AttacksThisTurn << 3) ^ KwBits(b));
            foreach (var b in foe.Board)
                Mix(((long)(b.Def?.CardId ?? 0) << 20) ^ (b.Attack << 12) ^ (b.Life << 6) ^ (b.AttacksThisTurn << 3) ^ KwBits(b));
            return h;
        }
    }

    internal byte[] ExtractTrueHiddenBag(BattleState s, int viewer, PublicHandTracker handTracker = null,
        byte[] obsOppBag = null, bool midAbilityPending = false)
    {
        // 232.md 维度2 P0 修复：严格排除 Token、非初始牌组衍生卡、已明牌与追踪器已知手牌，并保证 <= 3 - obsOppBag[c]
        var bag = new byte[_encoder.NumCards];
        var foe = s.Players[1 - viewer];
        int maxCopyCap = Math.Clamp(s.Rules?.MaxCopiesPerCard ?? 3, 1, 3);
        bool hasDeckOriginInfo = foe.Deck.Any(x => x != null && x.IsOriginFromDeck)
            || foe.Hand.Any(x => x != null && x.IsOriginFromDeck)
            || foe.Board.Any(x => x != null && x.IsOriginFromDeck)
            || foe.Cemetery.Any(x => x != null && x.IsOriginFromDeck);
        var foeSlots = handTracker?.SnapshotHandViews(s, midAbilityPending);

        for (int i = 0; i < foe.Hand.Count; i++)
        {
            var e = foe.Hand[i];
            if (e == null || e.IsRevealed) continue;
            if (foeSlots != null && i < foeSlots.Length && foeSlots[i]?.KnownCardId != null) continue;
            if (hasDeckOriginInfo && !e.IsOriginFromDeck) continue;
            var baseDef = e.OriginalDef ?? e.Def;
            if (baseDef == null || baseDef.IsToken) continue;
            if (_encoder.CardIdToIndex.TryGetValue(baseDef.CardId, out int idx) && bag[idx] < maxCopyCap)
                bag[idx]++;
        }
        for (int i = 0; i < foe.Deck.Count; i++)
        {
            var e = foe.Deck[i];
            if (e == null) continue;
            if (hasDeckOriginInfo && !e.IsOriginFromDeck) continue;
            var baseDef = e.OriginalDef ?? e.Def;
            if (baseDef == null || baseDef.IsToken) continue;
            if (_encoder.CardIdToIndex.TryGetValue(baseDef.CardId, out int idx) && bag[idx] < maxCopyCap)
                bag[idx]++;
        }
        if (obsOppBag != null)
        {
            for (int c = 0; c < bag.Length && c < obsOppBag.Length; c++)
            {
                int remCap = Math.Max(0, maxCopyCap - obsOppBag[c]);
                if (bag[c] > remCap) bag[c] = (byte)remCap;
            }
        }
        return bag;
    }
}
