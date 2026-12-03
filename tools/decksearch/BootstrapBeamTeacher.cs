using System;
using System.Collections.Generic;
using System.Linq;
using ShadowverseFan.KernelV3.Ast;
using ShadowverseFan.KernelV3.Battle;
using ShadowverseFan.KernelV3.Core;
using ShadowverseFan.KernelV3.Packs;
using ShadowverseFan.KernelV3.Vm;

namespace ShadowverseFan.DeckSearch;

internal readonly record struct ActionKey(
    PlayerActionKind Kind,
    int SubjectId,
    int TargetId,
    string MaterialSig)
{
    public static ActionKey From(PlayerAction a)
    {
        string mat = a.Materials is { Count: > 0 }
            ? string.Join(",", a.Materials.Select(m => m.EntityId).OrderBy(x => x))
            : "";
        return new ActionKey(a.Kind, a.Subject?.EntityId ?? -1, a.Target?.EntityId ?? -1, mat);
    }
}

internal sealed record MacroMovePlan(
    ActionKey RootKey,
    IReadOnlyList<int[]> PreferredChoices);

internal interface ITacticalAgent
{
    int[] Mulligan(BattleState state, int player);
    int ChooseActionIndex(MatchRunner runner, IReadOnlyList<PlayerAction> legalActions, int stepSeed, PublicHandTracker handTracker = null);
    int[] AnswerPendingChoice(MatchRunner runner, PendingChoice prompt, PublicHandTracker handTracker = null);
}

internal interface IAsyncTacticalAgent : ITacticalAgent
{
    Task<int[]> MulliganAsync(BattleState state, int player) => Task.FromResult(Mulligan(state, player));
    Task<int> ChooseActionIndexAsync(MatchRunner runner, IReadOnlyList<PlayerAction> legalActions,
        int stepSeed, PublicHandTracker handTracker = null);
    Task<int[]> AnswerPendingChoiceAsync(MatchRunner runner, PendingChoice prompt, PublicHandTracker handTracker = null)
        => Task.FromResult(AnswerPendingChoice(runner, prompt, handTracker));
}

internal sealed class BootstrapBeamTeacher : ITacticalAgent
{
    private readonly CardPoolRuntime _pool;
    private readonly Dictionary<int, CardSemanticProfile> _cardProfiles;
    private readonly DeckSemanticSummary _deckSummary;
    private readonly int _beamWidth;
    private readonly int _maxDepth;
    private readonly int _bridgeTopK;
    private readonly int _determinizations;
    private readonly bool _usePrivilegedDeckMultiset;
    private readonly Queue<int[]> _queuedChoices = new();
    public bool LastSearchFoundLethal { get; private set; }
    public double LastBestScore { get; private set; }

    /// <summary>
    /// 上一次 AnswerPendingChoice 的答案是否有**束搜索支撑**：
    ///   · true  —— 命中了根部空闲态 StepAndBranchAll 真实克隆束搜索排好的计划，
    ///             或 SelectTarget 由 ScoreTarget 按公开场面做了明确价值排序；
    ///   · false —— 队列未命中，退回无克隆启发式兜底（随机刷新的 DiscoverCard、
    ///             学生改道后的未预排 SelectMode 等）。
    ///
    /// 外部录制器必须据此决定是否落盘高置信度标签：启发式兜底虽然能让对局正常推进，
    /// 但它不是树搜索的结论，把它标成 0.94/0.96 的「专家正解」就是把噪声写成监督信号
    /// —— 这正是上一版把「恒选第 0 项」灌回训练集的机制。
    /// </summary>
    public bool LastChoiceWasSearched { get; private set; }

    public BootstrapBeamTeacher(
        CardPoolRuntime pool,
        ConstructedDeck ownDeck,
        Dictionary<int, CardSemanticProfile> sharedProfiles = null,
        int beamWidth = 18,
        int maxDepth = 13,
        int bridgeTopK = 2,
        int determinizations = 2,
        bool usePrivilegedDeckMultiset = false)
    {
        _pool = pool;
        _cardProfiles = sharedProfiles ?? pool.AllCards.Values.ToDictionary(c => c.CardId, c => AstCardRoleScanner.AnalyzeCard(c, pool));
        _deckSummary = ownDeck != null ? AstCardRoleScanner.SummarizeDeck(ownDeck, pool, _cardProfiles) : null;
        _beamWidth = beamWidth;
        _maxDepth = maxDepth;
        _bridgeTopK = bridgeTopK;
        _determinizations = determinizations;
        _usePrivilegedDeckMultiset = usePrivilegedDeckMultiset;
    }

    /// <summary>
    /// 丢弃教师已规划但未被采纳的抉择序列。
    ///
    /// DAgger 会以一定概率改走学生动作；此时教师先前为**另一个**根动作排好的抉择答案必须作废，
    /// 否则学生打出任何卡触发抉择时，会把上一张未打出牌的答案出队并写成高置信度专家标签
    /// （模式抉择候选恒为 0/1，极易命中，形成跨动作串槽的假标签）。
    /// </summary>
    public void ClearPlannedChoices() => _queuedChoices.Clear();

    /// <summary>
    /// 当前抉择是否已有本模型排好的答案（且与候选池、选择数量约束相符）。
    /// 供 DAgger / 轨迹采集判断「专家对这一步到底有没有真实意见」，
    /// 而不是靠 Kind 一刀切去猜。
    /// </summary>
    public bool HasPlannedChoiceFor(PendingChoice prompt)
    {
        if (prompt == null || _queuedChoices.Count == 0) return false;
        var planned = _queuedChoices.Peek();
        return planned != null
            && planned.Length >= prompt.MinSelect
            && planned.Length <= prompt.MaxSelect
            && planned.All(id => prompt.Candidates.Contains(id));
    }

    /// <summary>
    /// 对「没有预排队列」的抉择做一次启发式评估（而不是退化成恒选第 0 项）。
    ///
    /// 覆盖场景：DiscoverCard（每个决定化世界刷出的候选不同，预排必然失配）、
    /// 回合开始/结束自动触发的 SelectMode、以及 DAgger 中学生改道后专家队列被清空的情况。
    ///
    /// 关键事实：调用本方法的每一处都在 `runner.PendingChoice != null` 之后，
    /// 因此 `runner.IsWaitingForInput` **恒为 true**，`AttachPlaying` 必然抛异常 ——
    /// 克隆评估在挂起态是架构上不可能的，不能写在那条路径上。
    ///
    /// 所以这里是一个**无需克隆的真实启发式打分器**：
    ///   · DiscoverCard / PlayVariant：按候选卡面的角色与当前局势（血量危局、可用 PP、
    ///     敌方场攻）打分，而不是恒取 distinct[0]；
    ///   · SelectMode：按分支解析出的解场/回血/直伤/铺场收益，结合局势打分。
    /// 它是启发式，不宣称等价于束搜索；外部录制器通过 `LastChoiceWasSearched`
    /// 判断这一步是否具备树搜索支撑，据此决定是否落盘高置信度标签。
    /// </summary>
    public int[] SearchImmediateChoice(MatchRunner runner, PendingChoice prompt, int seed)
    {
        var distinct = prompt.Candidates.Distinct().ToArray();
        if (distinct.Length == 0) return Array.Empty<int>();
        if (distinct.Length <= prompt.MinSelect)
            return distinct.Take(prompt.MinSelect).ToArray();

        int need = prompt.MinSelect;
        List<int[]> combos = new();
        if (need <= 1)
        {
            foreach (int c in distinct) combos.Add(new[] { c });
        }
        else
        {
            // 多选：枚举 C(n, need) 组合，上限 10 组，按候选顺序去重。
            var buffer = new int[need];
            void Rec(int start, int depth)
            {
                if (combos.Count >= 10) return;
                if (depth == need) { combos.Add((int[])buffer.Clone()); return; }
                for (int i = start; i <= distinct.Length - (need - depth); i++)
                {
                    buffer[depth] = distinct[i];
                    Rec(i + 1, depth + 1);
                }
            }
            Rec(0, 0);
        }
        if (combos.Count == 0) return distinct.Take(need).ToArray();

        // 逐个组合打分：分数来自「当前局面 + 候选内容」的静态评估，不做任何状态克隆。
        double bestScore = double.NegativeInfinity;
        int[] best = null;
        for (int ci = 0; ci < combos.Count; ci++)
        {
            double sc = 0;
            foreach (int id in combos[ci]) sc += ScoreChoiceCandidate(runner, prompt, id);
            if (sc > bestScore) { bestScore = sc; best = combos[ci]; }
        }
        return best ?? distinct.Take(need).ToArray();
    }

    /// <summary>
    /// 挂起态下对单个候选项打分（不做任何状态克隆）。
    ///
    /// 分两类候选：
    ///   · 卡号候选（DiscoverCard / PlayVariant）：候选值是 CardId，读卡面角色与费用，
    ///     结合「己方濒死 → 优先守护/回血/解场」「敌方场面大 → 优先 AOE」等局势权重；
    ///   · 模式候选（SelectMode）：候选值是模式下标，从当前帧或卡面 BranchModeNode 取分支，
    ///     解析解场/回血/直伤/铺场收益后按局势加权。
    ///
    /// 明确不做的事：绝不读取敌方暗牌的 CardId / 攻防（战争迷雾），
    /// 也绝不返回「恒定第 0 项」—— 那正是上一版把毒标签灌回训练集的根因。
    /// </summary>
    private double ScoreChoiceCandidate(MatchRunner runner, PendingChoice prompt, int candidate)
    {
        var st = runner.State;
        int me = prompt.PlayerId;
        var own = st.Players[me];
        var foe = st.Players[1 - me];

        int foeBoardAtk = foe.Board
            .Where(e => e.Def?.Kind == CardKind.Follower && !st.HasEffectiveKeyword(e, st.Schema.Keyword("cannot_attack")))
            .Sum(e => Math.Max(0, e.Attack));
        int ownWardLife = own.Board
            .Where(e => e.Def?.Kind == CardKind.Follower && st.HasEffectiveKeyword(e, st.Schema.Keyword("ward")))
            .Sum(e => Math.Max(0, e.Life));
        bool lethalThreat = foeBoardAtk - ownWardLife >= own.Leader.Life || own.Leader.Life <= 7;
        int foeFollowerCount = foe.Board.Count(e => e.Def?.Kind == CardKind.Follower);
        int availPp = st.ReadCounter(me, st.Schema.Counter("pp")) + own.BonusPp;

        // ---- 模式候选：解析分支效果（SelectMode 的候选是下标）----
        var sourceEntity = runner.PreAction?.Subject;
        if (sourceEntity == null && runner.Vm.Frames.LastOrDefault()?.Scope.Source is { } srcRef)
            sourceEntity = st.GetLive(srcRef.EntityId, srcRef.EntrySerial);
        var frame = runner.Vm.Frames.LastOrDefault();
        // 预选阶段（PreAction）没有 VM 帧可查 —— 这正是《理光的证明》这类
        // 「先选模式再扣费上场」的卡所处的状态。必须回退到卡面 AST 解析分支，
        // 且复用 OmegaEncoder 的同一套判据，避免两份实现漂移。
        var branches = (frame != null && frame.Ip >= 0 && frame.Ip < frame.Code.Count
            ? frame.Code[frame.Ip] as BranchModeNode : null)?.Options
            ?? Omega.OmegaEncoder.ResolvePreActionModeOptions(runner, sourceEntity, prompt.Kind);
        if (branches != null && candidate >= 0 && candidate < branches.Count)
        {
            var (aid, harm, aoeDmg, healAmt) = AnalyzeModeBranchForScoring(st, me, sourceEntity, branches[candidate]);
            double s = aid + harm;
            if (aoeDmg > 0)
                s += foe.Board.Count(e => e.Def?.Kind == CardKind.Follower
                        && e.Life <= aoeDmg
                        && !st.HasEffectiveKeyword(e, st.Schema.Keyword("barrier"))) * 3.0;
            if (lethalThreat && healAmt > 0) s += healAmt * 2.0;
            if (foeFollowerCount <= 1 && aoeDmg > 0) s -= 4.0;  // 单只杂毛不值得交 AOE
            return s;
        }

        // ---- 卡号候选：按卡面角色与局势打分 ----
        if (!_pool.AllCards.TryGetValue(candidate, out var def) || def == null) return 0;
        var roles = GetRoles(candidate, def);
        double v2 = 0;
        int cost = def.BaseCost;
        if (cost <= availPp) v2 += 1.0; else v2 -= 2.0;      // 打不出的牌价值低
        if (roles.HasFlag(TacticalRole.HasWard) && lethalThreat) v2 += 6.0;
        if (roles.HasFlag(TacticalRole.HealsLeader) && lethalThreat) v2 += 5.0;
        if (roles.HasFlag(TacticalRole.BoardAoeClear))
            v2 += foeFollowerCount >= 2 ? 3.0 + foeFollowerCount : -3.0;
        if (roles.HasFlag(TacticalRole.SingleRemoval))
            v2 += foeFollowerCount > 0 ? 2.5 : -1.0;
        if (roles.HasFlag(TacticalRole.HasStorm)) v2 += 2.0;
        if (roles.HasFlag(TacticalRole.TerminalBoss)) v2 += 2.5;
        if (roles.HasFlag(TacticalRole.DrawsCards)) v2 += 1.2;
        if (roles.HasFlag(TacticalRole.SpellboostPayoff) || roles.HasFlag(TacticalRole.ComboScaling))
            v2 += 1.5;
        v2 += Math.Max(0, def.BaseAttack) * 0.15 + Math.Max(0, def.BaseLife) * 0.12;
        return v2;
    }

    /// <summary>
    /// 解析模式分支的战术收益（解场伤害 / 单体伤害 / 主战者回血 / 铺场增益）。
    ///
    /// 与 OmegaEncoder 里同名逻辑同源，但这里**只用于候选排序**，
    /// 不做任何「依据敌方隐藏信息」的判断：分支内容来自卡面 AST，
    /// 是否命中敌方随从只按公开场面计数。
    /// </summary>
    /// <remarks>
    /// ⚠ 与 OmegaEncoder.AnalyzeModeBranch 是**同一套语义**的两份实现，必须同步演进：
    /// 那份负责喂给网络的边特征，这份负责教师在挂起态给候选排序。
    /// 曾经只修了前者而漏掉这里，导致教师仍按「条件两支取最大 + 单体算 AOE +
    /// 无视支付能力」打分：《理光的证明》在 0 土印与 3 土印下都选模式 0（加土印），
    /// 5 血面对 3 个 3/3 场攻时等于主动放弃清场苟活。
    /// </remarks>
    private static (double Aid, double Harm, int AoeDmg, int HealAmt) AnalyzeModeBranchForScoring(
        BattleState s, int viewer, RuntimeEntity source, IEnumerable<EffectNode> nodes)
    {
        double aid = 0, harm = 0;
        int aoeDmg = 0, healAmt = 0;

        var scope = new VmScope
        {
            Owner = ZoneScope.Self,
            Controller = viewer,
            Source = source != null ? EntityRef.From(source) : default,
            Trigger = source != null ? EntityRef.From(source) : default,
        };
        var own = s.Players[viewer];

        bool ResourcePayable(ModifyCounterNode mc)
        {
            string name = mc.Counter.Name ?? "";
            if (mc.Op is not (CounterOp.SpendEarthRite or CounterOp.SpendNecromancy
                or CounterOp.SpendPlayPoints or CounterOp.SpendEvolutionPoints)) return true;
            int need = mc.Delta is { Op: NumOp.Const } d ? Math.Max(0, d.Value) : 1;
            int have = name switch
            {
                "earth_sigil" => s.ReadCounter(viewer, s.Schema.Counter("earth_sigil")),
                "shadow" => s.ReadCounter(viewer, s.Schema.Counter("shadow")),
                "pp" => s.ReadCounter(viewer, s.Schema.Counter("pp")) + own.BonusPp,
                "ep" => s.ReadCounter(viewer, s.Schema.Counter("ep")),
                "sep" => s.ReadCounter(viewer, s.Schema.Counter("sep")),
                _ => int.MaxValue,
            };
            return have >= need;
        }

        foreach (var n in nodes ?? Enumerable.Empty<EffectNode>())
        {
            if (n == null) continue;
            // 挂在节点上的前置条件是权威判据；不成立则整段效果不生效。
            if (n.If != null && !EvalBoolSafe(s, scope, n.If)) continue;

            switch (n)
            {
                case ModifyCounterNode mc:
                    if (!ResourcePayable(mc))
                        return (aid, harm, aoeDmg, healAmt);   // 支付失败：后续效果全不生效
                    // 「加土印 / 存资源」本身不是即时战力，给极小权重，
                    // 避免它在危局里盖过真正的解场与回血（这正是原来的 bug）。
                    aid += 0.2;
                    break;

                case DealDamageNode d:
                {
                    int dv = d.Amount is { Op: NumOp.Const } c ? c.Value : 3;
                    harm += dv * 0.8;
                    bool hitsFoeBoard = d.Target == null
                        || (d.Target.Owner != ZoneScope.Self && d.Target.Zone == ZoneRef.Board);
                    if (!hitsFoeBoard) break;
                    bool isAll = d.Target?.Mode == SelectMode.All && !d.IsSplit;
                    if (isAll) aoeDmg = Math.Max(aoeDmg, dv);
                    break;
                }

                case RestoreLifeNode r:
                {
                    int rv = r.Amount is { Op: NumOp.Const } rc ? rc.Value : 3;
                    aid += rv * 0.6;
                    bool healsLeader = r.Target == null
                        || (r.Target.Owner != ZoneScope.Opponent
                            && (r.Target.Zone == ZoneRef.Leader || r.Target.IncludeLeader));
                    if (healsLeader) healAmt += rv;
                    break;
                }

                case MoveZoneNode m when m.IsDestroy || m.ToZone == ZoneRef.Banished:
                    harm += 3.0;
                    break;
                case SpawnCardNode:
                    aid += 2.0;
                    break;
                case ModifyStatsNode:
                    aid += 1.8;
                    break;

                case ConditionalNode cond:
                {
                    bool takeThen = EvalBoolSafe(s, scope, cond.Condition);
                    var sub = AnalyzeModeBranchForScoring(s, viewer, source, takeThen ? cond.Then : cond.Else);
                    aid += sub.Aid;
                    harm += sub.Harm;
                    aoeDmg = Math.Max(aoeDmg, sub.AoeDmg);
                    healAmt += sub.HealAmt;
                    break;
                }

                case LoopNode lp when lp.Count is { Op: NumOp.Const, Value: > 0 and <= 10 } lc:
                {
                    for (int k = 0; k < lc.Value; k++)
                    {
                        var sub = AnalyzeModeBranchForScoring(s, viewer, source, lp.Body);
                        aid += sub.Aid;
                        harm += sub.Harm;
                        aoeDmg = Math.Max(aoeDmg, sub.AoeDmg);
                        healAmt += sub.HealAmt;
                    }
                    break;
                }
            }
        }
        return (aid, harm, aoeDmg, healAmt);
    }

    /// <summary>条件求值：不可判时保守按成立，与 OmegaEncoder.EvalBoolSafe 同策。</summary>
    private static bool EvalBoolSafe(BattleState s, VmScope scope, BoolExpr cond)
    {
        if (cond == null) return true;
        try { return new VmEval(s).EvalBool(cond, scope); }
        catch { return true; }
    }

    public int[] Mulligan(BattleState state, int player)
    {
        var hand = state.Players[player].Hand;
        var summary = _deckSummary ?? InferLiveSummary(state, player);
        bool hasEarlyDrop = hand.Any(e => e.Def is { Kind: CardKind.Follower, BaseCost: <= 2 });
        var keptCardIds = new HashSet<int>();
        var returning = new List<int>();

        foreach (var entity in hand.OrderBy(e => e.Def?.BaseCost ?? 99))
        {
            var def = entity.Def;
            if (def == null) continue;
            var roles = GetRoles(def.CardId, def);

            double keepScore;
            if (roles.HasFlag(TacticalRole.SpellboostPayoff))
                keepScore = keptCardIds.Contains(def.CardId) ? -2.0 : 2.8;
            else if (def.Kind == CardKind.Follower && def.BaseCost <= 2)
                keepScore = 2.0;
            else if (def.BaseCost <= 2 && roles.HasFlag(TacticalRole.SpellboostDriver) && summary.HasSpellboostCore)
                keepScore = 1.6;
            else if (def.Kind == CardKind.Follower && def.BaseCost == 3 && !hasEarlyDrop && !roles.HasFlag(TacticalRole.ComboScaling))
                keepScore = 0.8;
            else if (def.BaseCost <= 2 && roles.HasFlag(TacticalRole.SpawnsCheapTokens) && summary.HasComboStormCore)
                keepScore = 1.4;
            else
                keepScore = -2.0;

            if (keepScore >= 0) keptCardIds.Add(def.CardId);
            else returning.Add(entity.EntityId);
        }

        return returning.ToArray();
    }

    public int ChooseActionIndex(MatchRunner runner, IReadOnlyList<PlayerAction> legalActions, int stepSeed,
        PublicHandTracker handTracker = null)
    {
        _queuedChoices.Clear();
        LastSearchFoundLethal = false;
        if (legalActions.Count <= 1) return 0;

        int me = runner.ActivePlayer;
        var summary = _deckSummary ?? InferLiveSummary(runner.State, me);
        var posterior = _usePrivilegedDeckMultiset ? null : Array.Empty<(CardDef, double)>();
        var publicSlots = handTracker?.SnapshotHandViews(runner.State).Select(slot => new HiddenSlotBelief(
            slot.SlotIndex, slot.SpellboostCountReceived, null,
            slot.KnownCardId is int id ? _pool.AllCards.GetValueOrDefault(id) : null,
            slot.FuseCountOnSlot)).ToArray();

        // 先在第一个决定化世界展开根节点宏动作列表（单遍克隆执行，零重复开销）
        int w0Seed = Seeds.Combine(stepSeed, 601);
        var w0RootState = runner.State.CloneDeterminized(me, w0Seed, posterior, publicSlots);
        var w0RootRunner = MatchRunner.AttachPlaying(w0RootState, runner);
        var rootExpanded = StepAndBranchAll(w0RootState, w0RootRunner, me, summary, w0Seed, maxChoiceBranches: 4);
        if (rootExpanded.Count == 0) return 0;
        if (rootExpanded.Count == 1)
        {
            EnqueueChoices(rootExpanded[0].Plan);
            return MatchLegalIndex(legalActions, rootExpanded[0].Plan.RootKey);
        }

        var rootPlans = rootExpanded.Select(x => x.Plan).ToArray();
        bool hasRandomDrawRoot = rootPlans.Any(m =>
        {
            var act = ResolveAction(legalActions, m.RootKey);
            if (act?.Subject?.Def == null) return false;
            var r = GetRoles(act.Subject.Def.CardId, act.Subject.Def);
            return r.HasFlag(TacticalRole.DrawsCards) || r.HasFlag(TacticalRole.RefillsPlayPoints);
        });
        int worlds = (_determinizations > 1 && hasRandomDrawRoot) ? Math.Max(_determinizations, 3) : Math.Max(1, _determinizations);
        var totalScores = new double[rootPlans.Length];

        for (int w = 0; w < worlds; w++)
        {
            int wSeed = Seeds.Combine(stepSeed, 601 + w * 37);
            var beam = new List<BeamItem>(_beamWidth * 2);

            if (w == 0)
            {
                for (int rIdx = 0; rIdx < rootExpanded.Count; rIdx++)
                {
                    var item = rootExpanded[rIdx];
                    double sc = EvaluateState(item.State, me, summary, item.TurnEnded, depth: 1);
                    beam.Add(new BeamItem(item.State, item.Runner, rIdx, sc, item.TurnEnded, 1));
                }
            }
            else
            {
                var detRoot = runner.State.CloneDeterminized(me, wSeed, posterior, publicSlots);
                var detRunner = MatchRunner.AttachPlaying(detRoot, runner);
                for (int rIdx = 0; rIdx < rootPlans.Length; rIdx++)
                {
                    var st = detRoot.CloneFastExact(Seeds.Combine(wSeed, rIdx + 1));
                    var rn = MatchRunner.AttachPlaying(st, detRunner);
                    if (!ExecuteMacroPlan(rn, rootPlans[rIdx], summary)) continue;
                    bool ended = rn.Phase == MatchPhase.Finished
                        || rootPlans[rIdx].RootKey.Kind == PlayerActionKind.EndTurn
                        || rn.ActivePlayer != me;
                    beam.Add(new BeamItem(st, rn, rIdx, EvaluateState(st, me, summary, ended, 1), ended, 1));
                }
            }

            for (int depth = 2; depth <= _maxDepth && beam.Any(b => !b.TurnEnded); depth++)
            {
                if (beam.Any(b => b.Score >= 900_000)) break;

                var nextCandidates = new List<BeamItem>(_beamWidth * 4);
                foreach (var node in beam)
                {
                    if (node.TurnEnded)
                    {
                        nextCandidates.Add(node);
                        continue;
                    }

                    var children = StepAndBranchAll(node.State, node.Runner, me, summary,
                        Seeds.Combine(wSeed, depth * 131 + nextCandidates.Count), maxChoiceBranches: 2);
                    foreach (var ch in children)
                    {
                        double sc = EvaluateState(ch.State, me, summary, ch.TurnEnded, depth);
                        nextCandidates.Add(new BeamItem(ch.State, ch.Runner, node.RootMacroIdx, sc, ch.TurnEnded, depth));
                    }
                }

                var finishedBestPerRoot = nextCandidates
                    .Where(x => x.TurnEnded)
                    .GroupBy(x => x.RootMacroIdx)
                    .Select(g => g.MaxBy(x => x.Score))
                    .ToList();

                var activeTop = nextCandidates
                    .Where(x => !x.TurnEnded)
                    .GroupBy(x => ComputeTranspositionKey(x.State, me))
                    .Select(g => g.MaxBy(x => x.Score))
                    .OrderByDescending(x => x.Score)
                    .Take(_beamWidth)
                    .ToList();

                beam = finishedBestPerRoot.Concat(activeTop).ToList();
            }

            for (int i = 0; i < beam.Count; i++)
            {
                if (!beam[i].TurnEnded && beam[i].State.Winner() == -1)
                {
                    double endSc = EvaluateState(beam[i].State, me, summary, turnEnded: true, beam[i].Depth);
                    beam[i] = beam[i] with { Score = endSc, TurnEnded = true };
                }
            }

            // 仅当手牌存在需要跨回合抉择的高价值保留组件（0费连击、减费回费核、高费AOE）且未斩杀时才启动二步跨回合桥接，大幅降低常规回合耗时！
            bool needsCrossTurnBridge = runner.State.Players[me].Hand.Any(h => h.Def != null &&
                (runner.State.EffectiveCost(h) == 0
                 || GetRoles(h.Def.CardId, h.Def).HasFlag(TacticalRole.RefillsPlayPoints)
                 || GetRoles(h.Def.CardId, h.Def).HasFlag(TacticalRole.BoardAoeClear)));
            if (w == 0 && _bridgeTopK > 0 && needsCrossTurnBridge && beam.All(b => b.Score < 900_000))
            {
                var topRoots = beam
                    .Where(b => b.TurnEnded && b.State.Winner() == -1 && IsRunnerIdle(b.Runner))
                    .GroupBy(b => b.RootMacroIdx)
                    .Select(g => g.MaxBy(x => x.Score))
                    .OrderByDescending(x => x.Score)
                    .Take(_bridgeTopK)
                    .ToArray();

                for (int k = 0; k < topRoots.Length; k++)
                {
                    var leaf = topRoots[k];
                    double bridgeVal = RolloutTwoTurnBridge(leaf.State, leaf.Runner, me, summary, Seeds.Combine(wSeed, 8000 + k));
                    double combined = leaf.Score * 0.45 + bridgeVal * 0.55;
                    int idx = beam.IndexOf(leaf);
                    if (idx >= 0) beam[idx] = leaf with { Score = combined };
                }
            }

            foreach (var grp in beam.GroupBy(b => b.RootMacroIdx))
                totalScores[grp.Key] += grp.Max(x => x.Score) / worlds;
        }

        int bestMacroIdx = Enumerable.Range(0, rootPlans.Length).MaxBy(i => totalScores[i]);
        LastBestScore = totalScores[bestMacroIdx];
        LastSearchFoundLethal = LastBestScore >= 200_000;
        EnqueueChoices(rootPlans[bestMacroIdx]);
        return MatchLegalIndex(legalActions, rootPlans[bestMacroIdx].RootKey);
    }

    public int[] AnswerPendingChoice(MatchRunner runner, PendingChoice prompt, PublicHandTracker handTracker = null)
    {
        _ = handTracker;
        while (_queuedChoices.Count > 0)
        {
            var planned = _queuedChoices.Dequeue();
            if (planned != null
                && planned.Length >= prompt.MinSelect
                && planned.Length <= prompt.MaxSelect
                && planned.All(id => prompt.Candidates.Contains(id)))
            {
                // 命中根部空闲态束搜索排好的计划：这才是「有搜索支撑」的答案。
                LastChoiceWasSearched = true;
                return planned;
            }
        }

        // 以下全是队列未命中的兜底路径：如实标记为「未经束搜索验证」。
        LastChoiceWasSearched = false;
        var summary = _deckSummary ?? InferLiveSummary(runner.State, prompt.PlayerId);

        // 模式 / 变体 / 发现三类抉择：RankChoiceOptions 对它们只能给出候选顺序，
        // FirstOrDefault() 恒等于第 0 项。改走无克隆启发式打分，至少按局势选出一个合理解，
        // 而不是「永远选第 0 项」；但因为没有树搜索支撑，外部不应据此落盘高置信度标签。
        if (prompt.Kind is ChoiceKind.SelectMode or ChoiceKind.PlayVariant or ChoiceKind.DiscoverCard)
            return SearchImmediateChoice(runner, prompt, Seeds.Combine(prompt.ChoiceId, prompt.PlayerId));

        // SelectTarget 是唯一例外：ScoreTarget 依据**公开场面**做过明确价值排序，
        // 这个排序本身是可验证的专家判断（守护/斩杀/换牌都按公开信息算），故视为有支撑。
        if (prompt.Kind == ChoiceKind.SelectTarget)
            LastChoiceWasSearched = true;

        return RankChoiceOptions(runner, prompt, summary).FirstOrDefault()
            ?? prompt.Candidates.Take(prompt.MinSelect).ToArray();
    }

    private sealed record BranchedStep(MacroMovePlan Plan, BattleState State, MatchRunner Runner, bool TurnEnded);
    private sealed record BeamItem(BattleState State, MatchRunner Runner, int RootMacroIdx, double Score, bool TurnEnded, int Depth);

    /// <summary>单遍克隆推进并展开第一层抉择分支（消除先探测再重跑的双倍克隆开销）。</summary>
    private List<BranchedStep> StepAndBranchAll(BattleState state, MatchRunner runner, int me,
        DeckSemanticSummary summary, int seed, int maxChoiceBranches)
    {
        var results = new List<BranchedStep>(12);
        if (!IsRunnerIdle(runner)) return results;

        var actions = Arena.SmartLegalActions(runner, capForFixedPolicy: false);
        // 同名同费手牌并不等价：sv2-01 的《威廉》《暴风破》《符文剑操控师》《做作业啦！》等在魔力增幅后
        // 费用不变但每张实体的 ctr:X / ctr:spellboost / 攻防 / 进化态截然不同。只按 (CardId, Cost) 去重
        // 会把更优的那张同名手牌静默剪掉，导致教师与精确斩杀验证器都看不到正确分支。
        var seenHandPlaySigs = new HashSet<(int CardId, int Cost, int FuseCount, int Spellboost, int X, int Attack, int Life, bool Evolved, bool SuperEvolved)>();

        for (int aIdx = 0; aIdx < actions.Count; aIdx++)
        {
            var act = actions[aIdx];
            if (act.Kind == PlayerActionKind.PlayCard && act.Subject?.Def != null)
            {
                var subj = act.Subject;
                int cost = state.EffectiveCost(subj);
                int fc = state.ReadEntityCounter(subj, state.Schema.Counter("fuse_count"));
                int sb = state.ReadEntityCounter(subj, state.Schema.Counter("spellboost"));
                int x = state.ReadEntityCounter(subj, state.Schema.Counter("X"));
                var sig = (subj.Def.CardId, cost, fc, sb, x, subj.Attack, subj.Life, subj.IsEvolved, subj.IsSuperEvolved);
                if (!seenHandPlaySigs.Add(sig))
                    continue;
            }

            var rootKey = ActionKey.From(act);
            var st1 = state.CloneFastExact(Seeds.Combine(seed, aIdx * 17 + 3));
            var rn1 = MatchRunner.AttachPlaying(st1, runner);
            var clonedAct = ResolveAction(Arena.SmartLegalActions(rn1, capForFixedPolicy: false), rootKey);
            if (clonedAct == null || !rn1.Execute(clonedAct)) continue;

            if (rn1.PendingChoice is not { } firstPrompt || rn1.Phase == MatchPhase.Finished)
            {
                if (IsRunnerIdle(rn1) || rn1.Phase == MatchPhase.Finished)
                {
                    bool ended = rn1.Phase == MatchPhase.Finished || rootKey.Kind == PlayerActionKind.EndTurn || rn1.ActivePlayer != me;
                    results.Add(new BranchedStep(new MacroMovePlan(rootKey, Array.Empty<int[]>()), st1, rn1, ended));
                }
                continue;
            }

            var options = RankChoiceOptions(rn1, firstPrompt, summary)
                .Take(firstPrompt.Kind == ChoiceKind.SelectMode ? 5 : maxChoiceBranches)
                .ToArray();

            for (int o = 0; o < options.Length; o++)
            {
                BattleState stBranch;
                MatchRunner rnBranch;
                if (o == options.Length - 1)
                {
                    // 最后一个分支直接复用已执行完前置动作的 st1/rn1，再省一次克隆！
                    stBranch = st1;
                    rnBranch = rn1;
                    if (!rnBranch.SubmitChoice(firstPrompt.ChoiceId, options[o]) && rnBranch.Phase != MatchPhase.Finished)
                        continue;
                }
                else
                {
                    stBranch = state.CloneFastExact(Seeds.Combine(seed, aIdx * 97 + o + 50));
                    rnBranch = MatchRunner.AttachPlaying(stBranch, runner);
                    var reAct = ResolveAction(Arena.SmartLegalActions(rnBranch, capForFixedPolicy: false), rootKey);
                    if (reAct == null || !rnBranch.Execute(reAct) || rnBranch.PendingChoice == null) continue;
                    if (!rnBranch.SubmitChoice(rnBranch.PendingChoice.ChoiceId, options[o]) && rnBranch.Phase != MatchPhase.Finished)
                        continue;
                }

                // 自动消解后续次级必选直至回到空闲态。
                // 关键：这些次级答案必须与首个抉择一起存进 MacroMovePlan ——
                // 旧实现只保存 options[o]，把后续抉择全丢掉，导致真实对局里
                // ExecuteMacroPlan 走到第 2 个抉择时无计划可用，只能靠 RankChoiceOptions 兜底
                // （对模式/变体类恒等于第 0 项），教师标签因此与实际搜索路径脱节。
                var plannedSeq = new List<int[]> { options[o] };
                int guard = 0;
                while (rnBranch.PendingChoice is { } subPrompt && rnBranch.Phase != MatchPhase.Finished && guard++ < 12)
                {
                    // DiscoverCard 的候选在真实对局里会随决定化世界重刷，
                    // 把克隆世界的 CardId 硬塞进计划反而会在校验时全部失配；
                    // 其余类型（SelectTarget/SelectMode/PlayVariant）候选确定，可以安全传递。
                    int[] ans;
                    if (subPrompt.Kind == ChoiceKind.DiscoverCard)
                        ans = subPrompt.Candidates.Take(subPrompt.MinSelect).ToArray();
                    else
                        ans = RankChoiceOptions(rnBranch, subPrompt, summary).FirstOrDefault()
                              ?? subPrompt.Candidates.Take(subPrompt.MinSelect).ToArray();
                    if (!rnBranch.SubmitChoice(subPrompt.ChoiceId, ans) && rnBranch.Phase != MatchPhase.Finished)
                        break;
                    if (subPrompt.Kind != ChoiceKind.DiscoverCard) plannedSeq.Add(ans);
                }

                if (rnBranch.Vm.Status != VmStatus.Faulted && (IsRunnerIdle(rnBranch) || rnBranch.Phase == MatchPhase.Finished))
                {
                    bool ended = rnBranch.Phase == MatchPhase.Finished || rootKey.Kind == PlayerActionKind.EndTurn || rnBranch.ActivePlayer != me;
                    results.Add(new BranchedStep(new MacroMovePlan(rootKey, plannedSeq), stBranch, rnBranch, ended));
                }
            }
        }

        return results;
    }

    private bool ExecuteMacroPlan(MatchRunner simRunner, MacroMovePlan plan, DeckSemanticSummary summary)
    {
        if (!IsRunnerIdle(simRunner)) return false;
        var act = ResolveAction(Arena.SmartLegalActions(simRunner, capForFixedPolicy: false), plan.RootKey);
        if (act == null || !simRunner.Execute(act)) return false;

        int choiceIdx = 0, safety = 0;
        while (simRunner.PendingChoice is { } prompt && simRunner.Phase != MatchPhase.Finished && safety++ < 14)
        {
            if (simRunner.Vm.Status == VmStatus.Faulted) return false;
            int[] answer = null;
            if (choiceIdx < plan.PreferredChoices.Count)
            {
                var pref = plan.PreferredChoices[choiceIdx];
                if (pref.Length >= prompt.MinSelect && pref.Length <= prompt.MaxSelect
                    && pref.All(id => prompt.Candidates.Contains(id)))
                    answer = pref;
            }
            choiceIdx++;
            // 计划未覆盖的抉择（次级连携超出计划长度、或 DiscoverCard 刷出不同候选）：
            // 模式/变体/发现三类必须先做真实克隆评估，否则会恒选第 0 项。
            answer ??= prompt.Kind is ChoiceKind.SelectMode or ChoiceKind.PlayVariant or ChoiceKind.DiscoverCard
                ? SearchImmediateChoice(simRunner, prompt, Seeds.Combine(prompt.ChoiceId, safety))
                : RankChoiceOptions(simRunner, prompt, summary).FirstOrDefault();
            // 注：此处在推演里消解次级抉择，结果不进训练集，故不更新 LastChoiceWasSearched。
            answer ??= prompt.Candidates.Take(prompt.MinSelect).ToArray();
            if (!simRunner.SubmitChoice(prompt.ChoiceId, answer) && simRunner.Phase != MatchPhase.Finished)
                return false;
        }
        return simRunner.Vm.Status != VmStatus.Faulted && (IsRunnerIdle(simRunner) || simRunner.Phase == MatchPhase.Finished);
    }

    private double RolloutTwoTurnBridge(BattleState leafEndState, MatchRunner leafRunner, int me,
        DeckSemanticSummary summary, int seed)
    {
        if (!IsRunnerIdle(leafRunner)) return EvaluateState(leafEndState, me, summary, turnEnded: true, depth: 1);
        var sim = leafEndState.CloneFastExact(seed);
        var rn = MatchRunner.AttachPlaying(sim, leafRunner);
        int foe = 1 - me;

        if (rn.Phase == MatchPhase.Playing && rn.ActivePlayer == me && IsRunnerIdle(rn))
        {
            var endAct = Arena.SmartLegalActions(rn, capForFixedPolicy: false).FirstOrDefault(a => a.Kind == PlayerActionKind.EndTurn);
            if (endAct != null) rn.Execute(endAct);
        }

        var foeSummary = InferLiveSummary(sim, foe);
        int guard = 0;
        while (rn.PendingChoice is { } openP && rn.Phase != MatchPhase.Finished && guard++ < 12)
            rn.SubmitChoice(openP.ChoiceId, RankChoiceOptions(rn, openP, foeSummary).First());

        // 1. 敌方 1 回合快速贪心应手
        while (rn.Phase == MatchPhase.Playing && rn.ActivePlayer == foe && guard++ < 22)
        {
            if (rn.PendingChoice is { } pChoice)
            {
                rn.SubmitChoice(pChoice.ChoiceId, RankChoiceOptions(rn, pChoice, foeSummary).First());
                continue;
            }
            var acts = Arena.SmartLegalActions(rn, capForFixedPolicy: false);
            if (acts.Count == 0) break;
            var picked = PickFastOpponentAction(rn, acts, foe);
            if (!rn.Execute(picked) || picked.Kind == PlayerActionKind.EndTurn) break;
        }
        while (rn.PendingChoice is { } postChoice && rn.Phase != MatchPhase.Finished && guard++ < 32)
            rn.SubmitChoice(postChoice.ChoiceId, RankChoiceOptions(rn, postChoice, foeSummary).First());

        if (sim.Winner() != -1 || rn.Phase == MatchPhase.Finished || rn.ActivePlayer != me || !IsRunnerIdle(rn))
            return EvaluateState(sim, me, summary, turnEnded: true, depth: 1);

        // 2. 我方下回合（t+1）轻量窄集束（宽度 4，深度 5）
        var miniBeam = new List<(BattleState St, MatchRunner Rn, double Sc, bool Done)>
        {
            (sim, rn, EvaluateState(sim, me, summary, turnEnded: false, depth: 0), false)
        };

        for (int d = 1; d <= 5 && miniBeam.Any(x => !x.Done); d++)
        {
            if (miniBeam.Any(x => x.Sc >= 900_000)) break;
            var next = new List<(BattleState St, MatchRunner Rn, double Sc, bool Done)>(16);
            foreach (var b in miniBeam)
            {
                if (b.Done || !IsRunnerIdle(b.Rn)) { next.Add(b); continue; }
                var children = StepAndBranchAll(b.St, b.Rn, me, summary, Seeds.Combine(seed, d * 71 + next.Count), maxChoiceBranches: 1);
                foreach (var ch in children)
                    next.Add((ch.State, ch.Runner, EvaluateState(ch.State, me, summary, ch.TurnEnded, d), ch.TurnEnded));
            }
            if (next.Count == 0) break;
            miniBeam = next
                .GroupBy(x => ComputeTranspositionKey(x.St, me))
                .Select(g => g.MaxBy(x => x.Sc))
                .OrderByDescending(x => x.Sc)
                .Take(4)
                .ToList();
        }

        double bestNext = double.NegativeInfinity;
        foreach (var item in miniBeam)
        {
            double finalSc = item.Done || item.St.Winner() != -1
                ? item.Sc
                : EvaluateState(item.St, me, summary, turnEnded: true, depth: 5);
            if (finalSc > bestNext) bestNext = finalSc;
        }
        return double.IsNegativeInfinity(bestNext) ? EvaluateState(sim, me, summary, turnEnded: true, depth: 1) : bestNext;
    }

    internal double EvaluateState(BattleState s, int me, DeckSemanticSummary summary, bool turnEnded, int depth)
    {
        int winner = s.Winner();
        if (winner == me) return 1_000_000.0 - depth * 12.0;
        if (winner == 1 - me) return -1_000_000.0 + depth * 5.0;
        if (winner == -2) return 0.0;

        var own = s.Players[me];
        var foe = s.Players[1 - me];
        double score = 0;

        score += LifeUtility(own.Leader.Life) * 2.35 - LifeUtility(foe.Leader.Life) * 2.55;
        if (foe.Leader.Life <= 3) score += (4 - foe.Leader.Life) * 22.0;

        bool hasKw(RuntimeEntity e, string k) => s.HasEffectiveKeyword(e, s.Schema.Keyword(k));
        int foeReadyAtk = foe.Board
            .Where(e => e.Def?.Kind == CardKind.Follower && !hasKw(e, "cannot_attack") && !hasKw(e, "cannot_attack_leaders"))
            .Sum(e => Math.Max(0, e.Attack));
        int ownWardEffectiveHp = own.Board
            .Where(e => e.Def?.Kind == CardKind.Follower && hasKw(e, "ward"))
            .Sum(e => e.Life + (hasKw(e, "barrier") ? 3 : 0));

        if (turnEnded && foeReadyAtk - ownWardEffectiveHp >= own.Leader.Life)
            score -= 25_000.0 + (foeReadyAtk - ownWardEffectiveHp - own.Leader.Life) * 500.0;

        double ownBoardVal = own.Board.Sum(e => ScoreBoardEntity(s, e));
        double foeBoardVal = foe.Board.Sum(e => ScoreBoardEntity(s, e));
        score += ownBoardVal * 1.05 - foeBoardVal * 1.28;

        int ep = s.ReadCounter(me, s.Schema.Counter("ep"));
        int sep = s.ReadCounter(me, s.Schema.Counter("sep"));
        score += ep * 2.6 + sep * 4.8;
        if (!own.UsedEarlyExtraPp) score += 1.4;
        if (!own.UsedLateExtraPp) score += 1.8;

        score += own.CrestArea.Count * 2.8 - foe.CrestArea.Count * 2.5;
        score += Math.Min(6, s.ReadCounter(me, s.Schema.Counter("earth_sigil"))) * 0.65;

        bool playedDeckReplacer = own.PlayedThisMatch.Any(d => d != null && GetRoles(d.CardId, d).HasFlag(TacticalRole.TerminalBoss)
            && d.Abilities.Any(a => a.Body?.OfType<ReplaceDeckNode>().Any() == true));
        if (playedDeckReplacer) score += 24.0;

        bool handHasComboStorm = own.Hand.Any(h => h.Def != null
            && GetRoles(h.Def.CardId, h.Def).HasFlag(TacticalRole.ComboScaling)
            && GetRoles(h.Def.CardId, h.Def).HasFlag(TacticalRole.HasStorm));
        bool boardHasComboStorm = own.Board.Any(b => b.Def != null
            && GetRoles(b.Def.CardId, b.Def).HasFlag(TacticalRole.ComboScaling)
            && GetRoles(b.Def.CardId, b.Def).HasFlag(TacticalRole.HasStorm));
        bool comboActivePlan = summary.HasComboStormCore || handHasComboStorm || boardHasComboStorm;

        bool hasUnplayedBoss = !playedDeckReplacer && (own.Hand.Concat(own.Deck)).Any(c => c.Def != null
            && c.Def.Abilities.Any(a => a.Body?.OfType<ReplaceDeckNode>().Any() == true));

        bool inDanger = own.Leader.Life <= 8 || foeBoardVal >= 9.0;
        double holdMultiplier = inDanger ? 0.30 : 1.0;
        int foeFollowerCount = foe.Board.Count(e => e.Def?.Kind == CardKind.Follower);

        if (!turnEnded)
        {
            if (handHasComboStorm || boardHasComboStorm)
            {
                int comboNow = s.ReadCounter(me, s.Schema.Counter("combo"));
                int curPp = s.ReadCounter(me, s.Schema.Counter("pp")) + own.BonusPp;
                score += comboNow * 3.5 + curPp * 0.85;
            }
            // 场上站着带超进化专属回费/爆发技能（如年幼宝石兽回3PP）且本回合尚有 SEP 可点时，防止在点超进化前那半步被集束误剪！
            if (sep > 0 && s.IsSuperEvolveUnlocked(me) && !own.ManualEvolvedThisTurn
                && own.Board.Any(b => b.Def != null && !b.IsEvolved && GetRoles(b.Def.CardId, b.Def).HasFlag(TacticalRole.HasSuperEvolveSkill)))
            {
                score += 8.5;
            }
        }

        score += own.Hand.Count * 0.95;
        foreach (var h in own.Hand)
        {
            if (h.Def == null) continue;
            var r = GetRoles(h.Def.CardId, h.Def);
            int effCost = s.EffectiveCost(h);

            if (comboActivePlan && own.Hand.Count < s.Rules.MaxHandSize)
            {
                if (effCost == 0) score += 6.8 * holdMultiplier;
                if (r.HasFlag(TacticalRole.ComboScaling) && r.HasFlag(TacticalRole.HasStorm))
                    score += 7.5 * holdMultiplier;
                if (r.HasFlag(TacticalRole.SelfBounce))
                    score += 4.2 * holdMultiplier;
            }

            if (hasUnplayedBoss && r.HasFlag(TacticalRole.RefillsPlayPoints))
                score += (effCost <= 3 ? 16.0 : 8.0) * holdMultiplier;

            // 大型全场 AOE 在敌方场上随从 <= 1 且无生命危险时保留在手，绝不浪费在单只 1/1 杂毛上！
            if (r.HasFlag(TacticalRole.BoardAoeClear) && h.Def.BaseCost >= 5)
                score += (foeFollowerCount <= 1 ? 11.5 : 5.5) * holdMultiplier;

            if (r.HasFlag(TacticalRole.SetsEnemyLeaderLowLife))
                score += 18.0;

            int discount = Math.Max(0, h.Def.BaseCost - effCost);
            if (discount > 0 && r.HasFlag(TacticalRole.SpellboostPayoff))
                score += discount * 0.55;
        }

        return score;
    }

    private static bool IsRunnerIdle(MatchRunner rn)
        => rn != null && !rn.IsWaitingForInput && rn.Vm.Frames.Count == 0 && rn.Vm.PendingTriggerCount == 0;

    private double ScoreBoardEntity(BattleState s, RuntimeEntity e)
    {
        if (e?.Def == null) return 0;
        if (e.Def.Kind != CardKind.Follower) return 1.1;
        bool has(string k) => s.HasEffectiveKeyword(e, s.Schema.Keyword(k));
        return Math.Max(0, e.Attack) * 0.95
            + Math.Max(0, e.Life) * 0.62
            + (has("ward") ? 1.35 : 0)
            + (has("barrier") ? 1.15 : 0)
            + (has("bane") ? 1.10 : 0)
            + (has("ambush") || has("intimidate") ? 0.85 : 0)
            + (e.IsSuperEvolved ? 0.9 : 0);
    }

    private static double LifeUtility(int hp)
        => hp <= 0 ? -150.0 : Math.Sqrt(Math.Max(0, hp)) * 5.2 + hp * 0.45;

    private List<int[]> RankChoiceOptions(MatchRunner runner, PendingChoice prompt, DeckSemanticSummary summary)
    {
        var state = runner.State;
        int me = prompt.PlayerId;
        var distinct = prompt.Candidates.Distinct().ToArray();
        if (distinct.Length == 0) return new List<int[]> { Array.Empty<int>() };

        // 模式 / 变体 / 发现这三类抉择的候选是「序号或卡号」，不是场上 EntityId，
        // 因此绝不能落进下方按 entityLookup 打分的 ScoreTarget —— 那会把 0,1,2,3
        // 当成实体编号去查表，查不到就一律返回 0，最终退化成按候选顺序排列。
        // 单选：逐候选项；多选：给出一个合法组合。
        // 真实优劣不在这里决定 —— 挂起态无法克隆，由 SearchImmediateChoice 的启发式打分排序。
        if (prompt.Kind is ChoiceKind.SelectMode or ChoiceKind.PlayVariant or ChoiceKind.DiscoverCard)
        {
            if (prompt.MinSelect == 1)
                return distinct.Select(id => new[] { id }).ToList();
            int takeN = Math.Clamp(distinct.Length, prompt.MinSelect, prompt.MaxSelect);
            return new List<int[]> { distinct.Take(takeN).ToArray() };
        }

        var sourceEntity = runner.PreAction?.Subject;
        if (sourceEntity == null && runner.Vm.Frames.LastOrDefault()?.Scope.Source is { } srcRef)
            sourceEntity = state.GetLive(srcRef.EntityId, srcRef.EntrySerial);
        var srcRoles = sourceEntity?.Def != null ? GetRoles(sourceEntity.Def.CardId, sourceEntity.Def) : TacticalRole.None;

        // 必须包含 ZoneRef.Deck：牌库定向检索的候选实体就在牌库里，漏掉会让所有候选
        // 查表失败、打分一律为 0（退化成永远盲拿第 0 张）。
        var entityLookup = new[] { ZoneRef.Board, ZoneRef.Hand, ZoneRef.Cemetery, ZoneRef.Banished, ZoneRef.Leader, ZoneRef.ExArea, ZoneRef.CrestArea, ZoneRef.Deck }
            .SelectMany(z => state.EnumerateZone(z, -1))
            .GroupBy(e => e.EntityId)
            .ToDictionary(g => g.Key, g => g.First());

        double ScoreTarget(int id)
        {
            if (!entityLookup.TryGetValue(id, out var ent) || ent.Def == null) return 0;
            var tRoles = GetRoles(ent.Def.CardId, ent.Def);

            if (ent.PlayerId == me && ent.Zone == ZoneRef.Board)
            {
                if (srcRoles.HasFlag(TacticalRole.SelfBounce))
                {
                    double bounceVal = 0;
                    if (tRoles.HasFlag(TacticalRole.ComboScaling)) bounceVal += 50.0;
                    if (ent.AttackedThisTurn) bounceVal += 12.0;
                    bounceVal += Math.Max(0, 5 - ent.Def.BaseCost) * 1.5;
                    if (ent.IsSuperEvolved || ent.IsEvolved) bounceVal -= 15.0;
                    return bounceVal;
                }
                return ent.Attack * 1.4 + ent.Life * 0.6 + (tRoles.HasFlag(TacticalRole.HasStorm) ? 4.0 : 0);
            }

            if (ent.PlayerId != me)
            {
                // 战争迷雾：敌方的暗手牌 / 牌库 / 未公开 ExArea 绝不允许按真实攻防打分。
                // 放入 ZoneRef.Deck 之后这条守卫是硬要求 —— 否则一个针对敌方牌库的干扰抉择
                // 会按真实 CardDef 给出最优解，等于透视。
                if (!ent.IsRevealed && ent.Zone is ZoneRef.Hand or ZoneRef.Deck or ZoneRef.ExArea)
                    return 1.0;
                if (ent.Zone == ZoneRef.Leader)
                    return state.Players[1 - me].Leader.Life <= 5 ? 30.0 : 4.0;
                bool isWard = state.HasEffectiveKeyword(ent, state.Schema.Keyword("ward"));
                return ent.Attack * 1.5 + ent.Life * 0.7 + (isWard ? 4.5 : 0);
            }

            // 己方牌库检索：候选对本人合法可见（内核只把候选下发给本人），
            // 按战术价值打分，让「定向检索」真正具备启发式区分度。
            if (ent.Zone == ZoneRef.Deck && ent.PlayerId == me)
            {
                double deckVal = 1.0 - Math.Min(4.0, Math.Max(0, ent.Def.BaseCost)) * 0.2;
                if (tRoles.HasFlag(TacticalRole.TerminalBoss)) deckVal += 3.0;
                if (tRoles.HasFlag(TacticalRole.BoardAoeClear)) deckVal += 2.0;
                if (tRoles.HasFlag(TacticalRole.DrawsCards)) deckVal += 1.5;
                if (tRoles.HasFlag(TacticalRole.SingleRemoval)) deckVal += 1.0;
                if (tRoles.HasFlag(TacticalRole.SpellboostPayoff) || tRoles.HasFlag(TacticalRole.ComboScaling)) deckVal += 1.2;
                return deckVal;
            }

            if (ent.Zone == ZoneRef.Hand && ent.PlayerId == me)
            {
                if (srcRoles.HasFlag(TacticalRole.SpellboostDriver))
                    return tRoles.HasFlag(TacticalRole.SpellboostPayoff) ? 30.0 : 1.0;
                return -ent.Def.BaseCost;
            }
            return 1.0;
        }

        var sorted = distinct.OrderByDescending(ScoreTarget).ToArray();
        if (prompt.MaxSelect == 1 && prompt.MinSelect == 1)
            return sorted.Select(id => new[] { id }).ToList();

        int pickCount = Math.Clamp(sorted.Length, prompt.MinSelect, prompt.MaxSelect);
        return new List<int[]> { sorted.Take(pickCount).ToArray() };
    }

    private static PlayerAction PickFastOpponentAction(MatchRunner rn, List<PlayerAction> acts, int foe)
    {
        var st = rn.State;
        int myLife = st.Players[1 - foe].Leader.Life;
        var faceKill = acts.FirstOrDefault(a => a.Kind == PlayerActionKind.Attack
            && a.Target?.Zone == ZoneRef.Leader && (a.Subject?.Attack ?? 0) >= myLife);
        if (faceKill != null) return faceKill;

        // 限制敌方快速应手不要选需要复杂目标弹窗的牌，保持桥接高速纯净
        return acts.MaxBy(a => a.Kind switch
        {
            PlayerActionKind.Attack when a.Target?.Zone == ZoneRef.Leader => 4.2 + (a.Subject?.Attack ?? 0) * 0.5,
            PlayerActionKind.PlayCard when a.Subject?.Def?.Kind == CardKind.Follower => 3.0 + (a.Subject.Def.BaseCost) * 0.5,
            PlayerActionKind.Attack => 2.6 + (a.Target?.Attack ?? 0) * 0.4,
            PlayerActionKind.EndTurn => 0.2,
            _ => 0.1,
        });
    }

    private TacticalRole GetRoles(int cardId, CardDef fallbackDef)
    {
        if (_cardProfiles != null && _cardProfiles.TryGetValue(cardId, out var prof))
            return prof.Roles;
        return fallbackDef != null ? AstCardRoleScanner.AnalyzeCard(fallbackDef, _pool).Roles : TacticalRole.None;
    }

    private DeckSemanticSummary InferLiveSummary(BattleState s, int player)
    {
        var p = s.Players[player];
        var allKnown = p.Hand.Concat(p.Deck).Concat(p.Board).Concat(p.Cemetery)
            .Where(e => e.Def != null && !e.Def.IsToken)
            .GroupBy(e => e.Def.CardId)
            .Select(g => (g.Key, g.Count()))
            .ToList();
        var tempDeck = new ConstructedDeck { Cards = allKnown };
        return AstCardRoleScanner.SummarizeDeck(tempDeck, _pool, _cardProfiles);
    }

    private static long ComputeTranspositionKey(BattleState s, int me)
    {
        var own = s.Players[me];
        var foe = s.Players[1 - me];
        var hc = new HashCode();
        hc.Add(s.Winner());
        hc.Add(own.Leader.Life);
        hc.Add(foe.Leader.Life);
        hc.Add(s.ReadCounter(me, s.Schema.Counter("pp")));
        hc.Add(own.BonusPp);
        hc.Add(s.ReadCounter(me, s.Schema.Counter("combo")));
        hc.Add(s.ReadCounter(me, s.Schema.Counter("ep")));
        hc.Add(s.ReadCounter(me, s.Schema.Counter("sep")));
        hc.Add(own.Deck.Count);
        foreach (var b in own.Board)
            hc.Add((b.Def?.CardId ?? 0, b.Attack, b.Life, b.AttackedThisTurn, b.IsEvolved, b.IsSuperEvolved));
        foreach (var b in foe.Board)
            hc.Add((b.Def?.CardId ?? 0, b.Attack, b.Life, s.HasEffectiveKeyword(b, s.Schema.Keyword("barrier"))));
        foreach (var h in own.Hand.OrderBy(x => x.Def?.CardId ?? 0).ThenBy(x => s.EffectiveCost(x)))
            hc.Add((h.Def?.CardId ?? 0, s.EffectiveCost(h)));
        return hc.ToHashCode();
    }

    private void EnqueueChoices(MacroMovePlan plan)
    {
        foreach (var c in plan.PreferredChoices)
            _queuedChoices.Enqueue(c);
    }

    private static PlayerAction ResolveAction(IReadOnlyList<PlayerAction> legal, ActionKey key)
        => legal.FirstOrDefault(a => ActionKey.From(a) == key);

    private static int MatchLegalIndex(IReadOnlyList<PlayerAction> legal, ActionKey key)
    {
        for (int i = 0; i < legal.Count; i++)
            if (ActionKey.From(legal[i]) == key) return i;
        return 0;
    }
}
