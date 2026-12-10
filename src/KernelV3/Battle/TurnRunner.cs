using System;
using System.Collections.Generic;
using System.Linq;
using ShadowverseFan.KernelV3.Core;
using ShadowverseFan.KernelV3.Vm;

namespace ShadowverseFan.KernelV3.Battle;

// ============================================================================
// 回合流转控制器
//
// 最要紧的一条不变量：StartTurn 只操作 ActivePlayer 的状态。
// 「敌方回合给自己涨 PP」就是从这里漏出去的 —— 一旦写错，
// 整局对局的经济系统就全乱了。
// ============================================================================

public sealed class TurnRunner
{
    private readonly BattleState _state;
    private readonly GameSchema _schema;

    public TurnRunner(BattleState state, GameSchema schema = null)
    {
        _state = state;
        _schema = schema ?? state.Schema;
    }

    /// <summary>
    /// 开始某玩家的回合。
    /// 只碰 Players[playerId]，绝不触碰 Players[1 - playerId]。
    /// </summary>
    /// <summary>
    /// 回合开始，严格 8 步（R-3.1）。
    /// 关键：抽牌在第 8 步，不是第 1 步 ——
    /// 这意味着回合初效果造成的加手牌发生在抽牌之前，
    /// 手牌 8 张时回合初先加 1 张变 9，随后的抽牌会爆掉。
    /// </summary>

    /// <summary>
    /// 驱动卡池级主战者计数器的回合生命周期。
    ///
    /// 这些计数器属于**赛制**而非某张卡：连击每回合归零、某些自定义资源
    /// 每回合自动 +1 —— 在能力节点里写不出来，因为那时候还没有实体承载它们。
    /// </summary>
    private void DrivePoolCounters(int playerId)
    {
        var defs = _state.PoolCounterDefs;
        if (defs == null || defs.Count == 0) return;

        foreach (var def in defs)
        {
            if (def == null || string.IsNullOrWhiteSpace(def.Name)) continue;
            var key = _state.Schema.Counter(def.Name);
            if (!key.IsValid) continue;

            switch (def.Lifecycle)
            {
                case ShadowverseFan.KernelV3.Packs.CounterLifecycle.ResetToMinOnTurnStart:
                    _state.WriteCounter(playerId, key, def.Min);
                    break;
                case ShadowverseFan.KernelV3.Packs.CounterLifecycle.ResetBothToMinOnTurnStart:
                    _state.WriteCounter(0, key, def.Min);
                    _state.WriteCounter(1, key, def.Min);
                    break;
                case ShadowverseFan.KernelV3.Packs.CounterLifecycle.IncrementOnTurnStart:
                    _state.WriteCounter(playerId, key, _state.ReadCounter(playerId, key) + 1);
                    break;
                default:
                    break;
            }
        }
    }

    internal void StartNextTurn(CardVm vm)
    {
        var endingPlayer = _state.Players[_state.ActivePlayer];
        if (endingPlayer.PendingExtraTurns > 0)
        {
            endingPlayer.PendingExtraTurns--;
            StartTurn(_state.ActivePlayer, vm, isExtraTurn: true);
            return;
        }

        StartTurn(1 - _state.ActivePlayer, vm);
    }

    public void StartTurn(int playerId, CardVm vm) => StartTurn(playerId, vm, isExtraTurn: false);

    private void StartTurn(int playerId, CardVm vm, bool isExtraTurn)
    {
        if (playerId is not (0 or 1))
            throw new ArgumentOutOfRangeException(nameof(playerId), "回合玩家必须是 0 或 1");

        _state.ActivePlayer = playerId;
        _state.Players[playerId].OwnTurnsStarted++;
        var receivedDamage = _schema.Counter("leader_damage_this_turn");
        var evolvedCount = _schema.Counter("evolutions_this_turn");
        for (int side = 0; side < 2; side++)
        {
            _state.WriteCounter(side, receivedDamage, 0);
            _state.WriteCounter(side, evolvedCount, 0);
        }
        if (_state.ExpireTemporaryModifiers(playerId, atTurnStart: true) > 0)
            _state.ProcessStateBasedActions();
        // 首次进入对局回合前，将双方牌库的当前奇偶性同步为共鸣基线（起手与换牌阶段不计入转变次数）。
        if (_state.TurnNumber == 0)
        {
            _state.SyncResonanceBaseline(0);
            _state.SyncResonanceBaseline(1);
        }
        // 用 FirstPlayer 而不是写死 0：玩家 1 先手时，他的第 1 回合也该让 TurnNumber 前进。
        if (isExtraTurn) _state.Players[playerId].ExtraTurnsStarted++;
        else if (_state.TurnNumber == 0 || playerId == _state.FirstPlayer) _state.TurnNumber++;

        var deckToHand = _schema.Counter("deck_cards_added_to_hand_this_turn");
        _state.WriteCounter(0, deckToHand, 0);
        _state.WriteCounter(1, deckToHand, 0);

        // 回合数推进后立刻判一次解锁：解锁前该玩家的 EP/SEP 恒为 0。
        _state.CheckAndUnlockEvolution(playerId);

        // 卡池级主战者计数器的回合生命周期（164 专题二）。
        // 放在 EP/SEP 解锁之后：解锁本身会写 ep/sep，
        // 先跑计数器再解锁会把刚重置的值覆盖掉。
        DrivePoolCounters(playerId);

        vm?.CurrentTurnOwner = playerId;
        vm?.ResetTriggerCounts();

        var p = _state.Players[playerId];

        // ── 第 1 步：涨费与回费、重置本回合计数、奥义槽 +1 ──
        var maxPpKey = _schema.Counter("max_pp");
        var ppKey = _schema.Counter("pp");
        // 涨费量与上限都走规则：DIY 卡池可以设「每回合 +2、上限 12」。
        var rules = _state.Rules;
        bool growthSuppressed = _state.HasEffectiveKeyword(p.Leader, _schema.Keyword("suppress_turn_start_pp_growth"));
        int growth = growthSuppressed ? 0 : rules.PpGainPerTurn;
        int maxPp = Math.Min(rules.MaxPpCap, _state.ReadCounter(playerId, maxPpKey) + growth);
        _state.WriteCounter(playerId, maxPpKey, maxPp);
        _state.WriteCounter(playerId, ppKey, maxPp);

        var comboKey = _schema.Counter("combo");
        _state.WriteCounter(playerId, comboKey, 0);
        _state.WriteCounter(playerId, _schema.Counter("burial_rite_this_turn"), 0);
        // 本回合伤害与「本回合启动过线索护符」计数（条件计数器，每回合清零）。
        _state.WriteCounter(playerId, _schema.Counter("damage_dealt_this_turn"), 0);
        _state.WriteCounter(playerId, _schema.Counter("ced_engage"), 0);
        _state.WriteCounter(playerId, _schema.Counter("leader_damaged_this_turn"), 0);
        _state.WriteCounter(playerId, _schema.Counter("discard_this_turn"), 0);
        _state.WriteCounter(playerId, _schema.Counter("leader_healed_this_turn"), 0);
        _state.WriteCounter(playerId, _schema.Counter("accelerate_this_turn"), 0);
        _state.WriteCounter(playerId, _schema.Counter("crystallize_this_turn"), 0);
        _state.WriteCounter(playerId, _schema.Counter("bounce_this_turn"), 0);
        _state.WriteCounter(playerId, _schema.Counter("reanimate_this_turn"), 0);

        // 本回合我方随从攻击次数清零 —— 「本回合我方随从没攻击过」的判据。
        _state.WriteCounter(playerId, _schema.Counter("turn_ally_attacks"), 0);

        // 「我方上回合是否有随从攻击过主战者」（《利牙》的替代条件）：
        // 把上一回合的 this 转存进 last，再清零 this。
        var attackedThis = _schema.Counter("ally_attacked_leader_this_turn");
        _state.WriteCounter(playerId, _schema.Counter("ally_attacked_leader_last_turn"),
                            _state.ReadCounter(playerId, attackedThis));
        _state.WriteCounter(playerId, attackedThis, 0);

        p.ManualEvolvedThisTurn = false;
        p.UsedExtraPpThisTurn = false;
        // 额外槽位是**本回合**的临时资源；激活后未动用就清零，
        // 但 Early/Late 次数未消耗，后续回合仍可再激活。
        p.BonusPp = 0;
        p.EngagedEntityIdsThisTurn.Clear();
        p.FusedEntityIdsThisTurn.Clear();
        p.DestroyedThisTurn.Clear();
        p.DiscardedThisTurn.Clear();
        _state.Players[1 - playerId].DiscardedThisTurn.Clear();
        p.PlayedSnapshotsLastOwnTurn.Clear();
        p.PlayedSnapshotsLastOwnTurn.AddRange(p.PlayedSnapshotsThisTurn);
        p.PlayedSnapshotsThisTurn.Clear();

        foreach (var e in _state.EnumerateZone(ZoneRef.Board, -1))
        {
            e.EngagedThisTurn = false;
            e.FusedThisTurn = false;
        }
        foreach (var e in _state.EnumerateZone(ZoneRef.Hand, -1))
            e.FusedThisTurn = false;

        foreach (var e in p.Board)
        {
            e.AttacksThisTurn = 0;
            e.AttackedThisTurn = false;
        }

        // 奥义槽不再在回合开始手动 +1：槽位总量 = TurnNumber + 手牌期间进化次数，
        // 由 VmEval 读取时动态合成（76-c 6.2.5 / 179 号文档 P1-7）。
        // 这里只把「手牌期间进化次数」清零 —— 该计数的生命周期是「本卡在手牌期间」，
        // 回合开始不重置（它记录的是累计进化次数，不是每回合增量）。

        // ── 第 2 步：先触发本回合开始的 TurnStart 能力 ──
        // 必须排在吟唱递减**之前**：Countdown=1 的护符/纹章在最后一回合的
        // 「回合开始时」能力要还能触发，然后才归零进场（174 号文档 二.6）。
        // 早先把 TurnStart 放在递减之后，等于先把卡送进墓地再广播事件。
        // ── 第 2 步：触发回合开始 TurnStart 能力 ──
        EmitOrEnqueue(vm, new VmEvent { Kind = CoreEvent.TurnStart, PlayerId = playerId, Priority = 15 });

        void PostCountdownDrawStep()
        {
            int drawCount = rules.TurnStartDrawCount(_state.PlayerTurnNumber(playerId), playerId, _state.FirstPlayer);
            if (drawCount > 0)
            {
                _state.DrawCards(playerId, drawCount);
                vm?.StepUntilBlocked();
            }
            _state.ProcessStateBasedActions();
        }

        void PostTurnStartSteps()
        {
            StepCrestArea(playerId, vm, ownTurn: true);
            StepBoardCountdown(playerId, vm);
            StepCrestArea(1 - playerId, vm, ownTurn: false);
            if (vm != null)
            {
                vm.EnqueueContinuation(() => { PostCountdownDrawStep(); vm.StepUntilBlocked(); });
                vm.StepUntilBlocked();
            }
            else PostCountdownDrawStep();
        }

        if (vm != null)
        {
            vm.EnqueueContinuation(() => { PostTurnStartSteps(); vm.StepUntilBlocked(); });
            vm.StepUntilBlocked();
        }
        else PostTurnStartSteps();

        // 回合易主后立即刷新常驻光环面板：
        // 「在你的回合中，本随从 +2/+0」这类 aura 的条件随 ActivePlayer 变化，
        // 不在这里重算就会一直停在上一个回合的数值（175 号第二部分 3-2）。
        _state.ProcessStateBasedActions();
    }

    /// <summary>纹章区：回合初能力排入队列 + 吟唱推进。</summary>
    private void StepCrestArea(int playerId, CardVm vm, bool ownTurn)
    {
        var cdKey = _schema.Counter("countdown");
        foreach (var e in _state.Players[playerId].CrestArea.ToList())
        {
            // 铁律：信仰（Faith）是整局永驻资源，没有吟唱倒计时，
            // 不随回合递减，也绝不到期消失 —— 哪怕信仰值被消耗回 0 也要留在纹章区。
            if (e == null || e.IsFaith || e.Def?.Kind == Ast.CardKind.Faith) continue;

            if (!e.Counters.TryGetValue(cdKey, out int cd) || cd <= 0) continue;
            if (!ownTurn) continue;          // 吟唱只在持有者回合推进
            cd--;
            e.Counters[cdKey] = cd;
            EmitOrEnqueue(vm, new VmEvent
            {
                Kind = CoreEvent.OnCountdownChange,
                Subject = EntityRef.From(e),
                Amount = -1,
                SecondaryAmount = 0,
                PlayerId = playerId,
            });
            if (cd == 0)
            {
                EmitOrEnqueue(vm, new VmEvent { Kind = CoreEvent.OnCountdownExpire, Subject = EntityRef.From(e) });
                // 吟唱归 0 的纹章**必须离开纹章区**（76-c 2.2 第 2 步）。
                // 之前只发了个事件，纹章永远留在场上，纹章区越堆越多。
                //
                // 「失去纹章」与「被破坏」不同：不进墓场、不加 shadow，
                // 但若它带谢幕曲，仍要在墓地收到 OnDestroy —— 所以走
                // DestroyEntity(byRule) 而不是静默移除。
                _state.ExpireCrest(e);
            }
        }
    }

    /// <summary>战场：护符吟唱推进，归零被破坏（会触发谢幕曲）。</summary>
    private void StepBoardCountdown(int playerId, CardVm vm)
    {
        var cdKey = _schema.Counter("countdown");
        foreach (var e in _state.Players[playerId].Board.ToList())
        {
            if (!e.Counters.TryGetValue(cdKey, out int cd) || cd <= 0) continue;
            cd--;
            e.Counters[cdKey] = cd;
            EmitOrEnqueue(vm, new VmEvent
            {
                Kind = CoreEvent.OnCountdownChange,
                Subject = EntityRef.From(e),
                Amount = -1,
                SecondaryAmount = 0,
                PlayerId = playerId,
            });
            if (cd == 0)
            {
                EmitOrEnqueue(vm, new VmEvent { Kind = CoreEvent.OnCountdownExpire, Subject = EntityRef.From(e) });
                _state.DestroyEntity(e);
            }
        }
    }

    /// <summary>
    /// 回合结束，严格 7 步（R-3.2） + 收尾清理。
    /// 清理阶段必须放在所有触发之后 ——
    /// “直到回合结束”的效果在回合结束时仍然要生效。
    /// </summary>

    /// <summary>
    /// 回合结束时的卡池级计数器生命周期。
    ///
    /// 目前只有 ResetToMinOnTurnEnd 一种（连击类的镜像场景）。
    /// 与 StartTurn 的驱动分开写：两边触发时机和顺序都不同，
    /// 合在一起会让「回合开始归零」和「回合结束归零」互相覆盖。
    /// </summary>
    private void DrivePoolCountersOnTurnEnd(int playerId)
    {
        var defs = _state.PoolCounterDefs;
        if (defs == null || defs.Count == 0) return;

        foreach (var def in defs)
        {
            if (def == null || string.IsNullOrWhiteSpace(def.Name)) continue;
            if (def.Lifecycle != ShadowverseFan.KernelV3.Packs.CounterLifecycle.ResetToMinOnTurnEnd) continue;
            var key = _state.Schema.Counter(def.Name);
            if (!key.IsValid) continue;
            _state.WriteCounter(playerId, key, def.Min);
        }
    }

    public void EndTurn(int playerId, CardVm vm)
    {
        if (_state.ReadCounter(playerId, _schema.Counter("combo")) >= 4)
        {
            var c4 = _schema.Counter("turns_played_4_cards");
            _state.WriteCounter(playerId, c4, _state.ReadCounter(playerId, c4) + 1);
        }
        if (playerId != _state.ActivePlayer)
            throw new InvalidOperationException("只能结束当前回合玩家的回合");

        // 卡池级计数器的「回合结束」生命周期（164 专题二）。
        // 放在能力结算之前：这些是赛制级资源，不该被本回合最后一条能力影响。
        DrivePoolCountersOnTurnEnd(playerId);

        // 额外能量点独立槽位只在本回合有效；回合末能力结算前就撤掉，
        // 免得「回合结束时」的效果白嫖到这一格。次数是否消耗已在借用时记账。
        _state.Players[playerId].BonusPp = 0;

        // ── 第 1〜6 步：三类“回合结束时”能力（自己纹章 / 自己战场 / 对手纹章 / 对手战场）──
        // 实现上统一由 TurnEnd 事件驱动，VM 会按触发器的 DuringTurn 限定逐个对号入座。
        // 不再手写四次循环 —— 那样反而会把同一条能力反复排队。
        EmitOrEnqueue(vm, new VmEvent { Kind = CoreEvent.TurnEnd, PlayerId = playerId });

        // ── 第 7 步：清空待机队列 → 收尾撤销限时修正 ──
        // 撤销必须排在本回合增益真正用完之后：若回合末能力挂起等选择，
        // 这时候把 Buff 清掉，玩家选完才发现「加成已经没了」。
        // ThisTurn 一律到期；UntilEndOfOpponentTurn 要等到对手回合结束才撤。
        if (vm != null)
        {
            vm.EnqueueContinuation(() =>
            {
                _state.ExpireTemporaryModifiers(playerId);
                // 在己方回合彻底结束时把本回合主战者受伤次数转存为「上个自己的回合受伤次数」，
                // 这样紧接着的「敌方回合开始时」监听就能准确读到刚刚结束的己方回合结果。
                _state.WriteCounter(playerId, _schema.Counter("leader_damaged_last_turn"),
                    _state.ReadCounter(playerId, _schema.Counter("leader_damaged_this_turn")));
                CaptureCompletedTurn(playerId);
            });
            vm.StepUntilBlocked();
        }
        else
        {
            _state.ExpireTemporaryModifiers(playerId);
            _state.WriteCounter(playerId, _schema.Counter("leader_damaged_last_turn"),
                _state.ReadCounter(playerId, _schema.Counter("leader_damaged_this_turn")));
            CaptureCompletedTurn(playerId);
        }

        // 限时属性撤销后重算常驻光环面板（175 号第二部分 3-2）。
        _state.ProcessStateBasedActions();
    }

    private void CaptureCompletedTurn(int playerId)
    {
        int opponent = 1 - playerId;
        _state.WriteCounter(opponent, _schema.Counter("leader_damage_last_opponent_turn"),
            _state.ReadCounter(opponent, _schema.Counter("leader_damage_this_turn")));
        _state.WriteCounter(playerId, _schema.Counter("evolutions_last_own_turn"),
            _state.ReadCounter(playerId, _schema.Counter("evolutions_this_turn")));
        var affected = _state.Players[opponent];
        affected.DestroyedLastOpponentTurn.Clear();
        affected.DestroyedLastOpponentTurn.AddRange(affected.DestroyedDuringOpponentTurn);
        affected.DestroyedDuringOpponentTurn.Clear();
    }

    // ---------- 能量点支付（普通 PP 优先，额外槽位兜底）----------

    /// <summary>
    /// 当前可用于支付费用的能量点总数 = 普通 pp + 独立额外槽位 BonusPp。
    /// 只用于「够不够付 / 爆能档位」的判定；真实扣费必须走 SpendPp。
    /// </summary>
    public int AvailablePp(int playerId)
        => _state.ReadCounter(playerId, _schema.Counter("pp"))
           + _state.Players[playerId].BonusPp;

    /// <summary>
    /// 扣费：普通 PP 优先，只有普通 PP 不够时才动用额外槽位。
    /// 一旦真正借用了额外槽位，立刻把该次（Early/Late）标记为已消耗；
    /// 之后即使卡牌效果恢复 PP，也不会把这次消耗退还（判定点是扣费那一刻）。
    /// </summary>
    public bool SpendPp(int playerId, int cost)
        => CostExecutor.TrySpendPp(_state, playerId, Math.Max(0, cost), allowBonus: true);

    // ---------- 出牌 ----------

    /// <summary>
    /// 从手牌打出一张卡。
    /// Fanfare(OnPlay) 只有这条路径才触发 —— 召唤/复活拉进来的随从不会触发。
    /// </summary>
    /// <summary>
    /// 从手牌打出一张牌（R-2.3 操作 A）。
    /// </summary>
    /// <summary>
    /// 这张牌现在能不能打出。纯查询，不改状态。
    ///
    /// 供 GetLegalActions 枚举与 UI 置灰使用。它与 PlayCard 的前置判定
    /// 必须逐条对齐 —— 否则「界面显示可打」和「实际打不出去」会打架。
    /// </summary>
    public bool CanPlayCard(int playerId, RuntimeEntity card, out string reason)
    {
        reason = "";
        if (playerId != _state.ActivePlayer) { reason = "不是你的回合"; return false; }
        if (card == null || card.Def == null) { reason = "卡面缺失"; return false; }
        var pp0 = _state.Players[playerId];
        if (!pp0.Hand.Contains(card)) { reason = "不在手牌"; return false; }
        if (_state.HasEffectiveKeyword(card, _schema.Keyword("cannot_be_played")))
        { reason = "这张卡不能打出"; return false; }

        var variants = LegalPlayVariants(playerId, card);
        if (variants != null)
        {
            if (variants.Count != 0) return true;
            reason = "没有可以打出的抉择形态";
            return false;
        }

        bool full = pp0.Board.Count >= _state.Rules.MaxBoardSize;

        int pp = AvailablePp(playerId);
        int pay = PlayCost(playerId, card).Cost;

        if (!CanUseNormalPlayForm(card.Def, pp, pay, full))
        {
            var alternative = SelectAlternatePlayForm(card, pp, pay, full);
            if (alternative != null)
            {
                if (IsPlayFormSuppressed(playerId, alternative.Kind)) { reason = "该出牌形态被封锁"; return false; }
                if (alternative.Kind != Ast.CardKind.Spell || CheckAltSpellTarget(card, alternative)) return true;
                reason = "没有合法目标";
                return false;
            }
            reason = pp < pay ? "费用不足" : "战场已满";
            return false;
        }
        if (IsPlayFormSuppressed(playerId, card.Def.Kind)) { reason = "该出牌形态被封锁"; return false; }
        if (card.Def.Kind == Ast.CardKind.Spell && !HasLegalTargetForSpell(card))
        { reason = "没有合法目标"; return false; }
        return true;
    }

    internal static bool CanUseNormalPlayForm(Ast.CardDef card, int pp, int cost, bool boardFull)
        => pp >= cost && !(boardFull && card.Kind is Ast.CardKind.Follower or Ast.CardKind.Amulet);

    internal bool IsPlayFormSuppressed(int playerId, Ast.CardKind kind)
    {
        var leader = _state.Players[playerId].Leader;
        return kind switch
        {
            Ast.CardKind.Spell => _state.HasEffectiveKeyword(leader, _schema.Keyword("suppress_spell")),
            Ast.CardKind.Amulet => _state.HasEffectiveKeyword(leader, _schema.Keyword("suppress_amulet")),
            _ => false,
        };
    }

    internal Ast.CardDef SelectAlternatePlayForm(RuntimeEntity card, int pp, int cost, bool boardFull)
    {
        if (CanUseNormalPlayForm(card.Def, pp, cost, boardFull)) return null;
        var eval = new VmEval(_state);
        var scope = new VmScope { Controller = card.PlayerId, Source = EntityRef.From(card) };
        bool Eligible(Ast.CardDef tier) => tier != null && tier.BaseCost <= pp
            && (tier.AlternatePlayCondition == null || eval.EvalBool(tier.AlternatePlayCondition, scope));

        var accelerate = card.Def.AccelerateDefs.Where(Eligible).MaxBy(tier => tier.BaseCost);
        if (accelerate != null) return accelerate;
        var crystallize = card.Def.CrystallizeDef;
        return !boardFull && Eligible(crystallize) ? crystallize : null;
    }

    internal (int Cost, int EnhanceTier) PlayCost(int playerId, RuntimeEntity card, int? handCost = null)
    {
        int pp = AvailablePp(playerId);
        int cost = handCost ?? _state.EffectiveCost(card);
        int tier = 0;
        foreach (var available in EnhanceTiers(card))
            if (pp >= available && available >= cost && available > tier) tier = available;
        return (tier == 0 ? cost : tier, tier);
    }

    internal IReadOnlyList<Ast.CardDef> LegalPlayVariants(int playerId, RuntimeEntity card)
    {
        if (card?.Def?.PlayVariants is not { Count: > 0 } rules) return null;
        var quote = PlayCost(playerId, card);
        if (AvailablePp(playerId) < quote.Cost) return null;

        var eval = new VmEval(_state);
        var scope = new VmScope { Controller = playerId, Owner = ZoneScope.Self, Source = EntityRef.From(card) };
        var candidates = rules.Where(v => eval.EvalBool(v.Condition, scope)).ToList();
        if (candidates.Count == 0) return null;

        var result = new List<Ast.CardDef>();
        bool full = _state.Players[playerId].Board.Count >= _state.Rules.MaxBoardSize;
        foreach (var rule in candidates)
        {
            var variant = _state.CardDefOf(rule.CardId);
            if (variant == null || variant.CardId == card.Def.CardId || IsPlayFormSuppressed(playerId, variant.Kind)) continue;
            if (variant.Kind is Ast.CardKind.Follower or Ast.CardKind.Amulet)
            {
                if (!full) result.Add(variant);
            }
            else if (variant.Kind == Ast.CardKind.Spell
                && PreviewPlayVariant(card, variant, () => HasLegalTargetForSpell(card, quote.EnhanceTier))) result.Add(variant);
        }
        return result;
    }

    internal static T PreviewPlayVariant<T>(RuntimeEntity card, Ast.CardDef variant, Func<T> inspect)
    {
        if (variant == null) return inspect();
        var before = (card.Def, card.Attack, card.Life, card.MaxLife);
        try
        {
            card.Def = variant;
            card.Attack = variant.BaseAttack;
            card.Life = card.MaxLife = variant.BaseLife;
            return inspect();
        }
        finally { (card.Def, card.Attack, card.Life, card.MaxLife) = before; }
    }

    public bool PlayCard(int playerId, RuntimeEntity card, CardVm vm, int variantId = 0)
    {
        if (playerId != _state.ActivePlayer || card?.Def == null || !_state.Players[playerId].Hand.Contains(card)
            || _state.HasEffectiveKeyword(card, _schema.Keyword("cannot_be_played"))) return false;
        var variants = LegalPlayVariants(playerId, card);
        if (variants == null) return variantId == 0 && PlayCardCore(playerId, card, vm);

        var variant = variantId == 0 && variants.Count == 1 ? variants[0] : variants.FirstOrDefault(v => v.CardId == variantId);
        if (variant == null) return false;
        var playCost = PlayCost(playerId, card);
        int originalCost = card.Cost;
        _state.ApplyCardDefinition(card, variant);
        card.Cost = originalCost;
        return PlayCardCore(playerId, card, vm, playCost);
    }

    private bool PlayCardCore(int playerId, RuntimeEntity card, CardVm vm, (int Cost, int EnhanceTier)? variantCost = null)
    {
        if (playerId != _state.ActivePlayer) return false;
        if (card == null || card.Def == null) return false;

        var p = _state.Players[playerId];
        if (!p.Hand.Contains(card)) return false;

        // ── 1. 限制与费用 ──
        // "Can't be played"（融合专用配件卡）禁止打出
        if (variantCost == null && _state.HasEffectiveKeyword(card, _schema.Keyword("cannot_be_played"))) return false;

        // 随从与护符：战场已满 5 张时禁止按**本体**打出。
        // 但「满场」不该拦住激奏 —— 激奏按法术结算，根本不占格子。
        // 所以这里只记下事实，真正的拦截放到确认走本体路径之后再判。
        bool isFollowerOrAmulet = card.Def.Kind == Ast.CardKind.Follower
                                  || card.Def.Kind == Ast.CardKind.Amulet;
        bool boardFull = p.Board.Count >= _state.Rules.MaxBoardSize;

        int pp = AvailablePp(playerId);

        // ── 爆能强化强制铁律 ──
        // pp >= N 时必须按最高可支付档付费，不能选择只付原费。
        var (pay, bestTier) = variantCost ?? PlayCost(playerId, card);
        bool isEnhanced = bestTier > 0;

        if (!CanUseNormalPlayForm(card.Def, pp, pay, boardFull))
        {
            var alternative = SelectAlternatePlayForm(card, pp, pay, boardFull);
            return alternative != null && PlayAsAltMode(playerId, card, alternative, vm);
        }

        if (IsPlayFormSuppressed(playerId, card.Def.Kind)) return false;

        // ── 2. 法术的手选目标预检（随从/护符不受限）──
        bool wasEnhanced = card.PlayedWithEnhance;
        card.PlayedWithEnhance = isEnhanced;
        if (variantCost == null && card.Def.Kind == Ast.CardKind.Spell && !HasLegalTargetForSpell(card))
        {
            card.PlayedWithEnhance = wasEnhanced;
            return false;
        }

        // ── 扣费──
        // pp_at_play 是**本次生效的爆能档位**，不是玩家当前 PP。
        //
        // 旧实现无条件写 pp：4 费卡在手握 7 PP 时打出（正常出，没有爆能），
        // pp_at_play 也被写成 7，VM 里的 `if pp_at_play >= 7` 分支被白嫖执行；
        // 场上有《米路缇欧》封印爆能时更是直接绕过封印。
        // 未发动爆能就必须写 0，让所有爆能分支走 else。
        _state.WriteCounter(playerId, _schema.Counter("pp_at_play"), isEnhanced ? bestTier : 0);
        SpendPp(playerId, pay);

        // 记入本局已使用卡牌（书页「使用」页签按它统计）。
        _state.Players[playerId].PlayedThisMatch.Add(card.Def);
        var playedSnap = card.TakeSnapshot();
        _state.Players[playerId].PlayedSnapshotsThisMatch.Add(playedSnap);
        _state.Players[playerId].PlayedSnapshotsThisTurn.Add(playedSnap);
        // distinct_base_costs_played 是 ConditionCompiler 生成的条件计数器，
        // 但从来没人写过它 —— 「本局打出过 N 种不同基准费用的卡」永远为 0（174 号文档 四.9）。
        int distinctCosts = _state.Players[playerId].PlayedThisMatch
            .Where(d => d != null && d.BaseCost >= 1 && d.BaseCost <= 8)
            .Select(d => d.BaseCost).Distinct().Count();
        _state.WriteCounter(playerId, _schema.Counter("distinct_base_costs_played"), distinctCosts);
        card.EnteredTurn = _state.PlayerTurnNumber(playerId);

        // ── 3. 连击 +1（包含当前这张）──
        var comboKey = _schema.Counter("combo");
        _state.WriteCounter(playerId, comboKey, _state.ReadCounter(playerId, comboKey) + 1);

        // ── 4. 入场 ──
        if (isFollowerOrAmulet)
        {
            // 打出的随从走「延迟协作」：MoveEntity → NotifySummoned 看到标记就跳过 +1，
            // 改由紧接着入队的 OnRallyCount（优先级 15）在入场曲(10)之后、
            // 旁观者 OnEnterField(20) 之前落账（174 号文档 一.3）。
            // 早先用「先 -1、等续体再 +1」绕弯，续体要等整个触发队列清空才跑，
            // 于是入场曲后立刻触发的旁观能力读到的还是少 1 的旧值。
            bool isFollower = card.Def.Kind == Ast.CardKind.Follower;
            if (isFollower) _state.DeferRallyFor(card);
            _state.MoveEntity(card, ZoneRef.Board, playerId, null, played: true);

            // 自身【入场曲】（优先级 10）
            EmitOrEnqueue(vm, new VmEvent
            {
                Kind = CoreEvent.OnPlay,
                Subject = EntityRef.From(card),
                // PlayerId 必须带上：它不参与触发判定（OnPlay 的判据是
                // 「打出的这张牌就是本卡」），但前端要靠它区分敌我，
                // 敌方出牌才播「从敌方手牌飞出一张」的动画。
                PlayerId = playerId,
            });

            // 协作（Rally）：入队一个优先级 15 的时点事件。
            // 它排在 OnPlay(10) 之后、OnEnterField(20) 之前，
            // 于是「入场曲里看不到自己」与「旁观者一定看到已计入」同时成立。
            if (isFollower)
            {
                EmitOrEnqueue(vm, new VmEvent
                {
                    Kind = CoreEvent.OnRallyCount,
                    Subject = EntityRef.From(card),
                    PlayerId = playerId,
                });
            }
            if (isEnhanced) NotifyPlayModeAfterResolution(vm, CoreEvent.OnEnhance, EntityRef.From(card), playerId, bestTier);
            vm?.StepUntilBlocked();
            // 没有 VM 时事件走 EmitEvent 直接丢弃（无监听者），这里补一次落账。
            if (isFollower && vm == null) _state.FlushDeferredRally(card);
        }
        else
        {
            // 法术：先离开手牌（暂驻 ZoneRef.None）→ 魔力增幅（效果生效前）→ 结算效果 → 进墓场 → shadow +1。
            //
            // 必须先移出手牌再结算效果：否则手牌=8 时打出“抽2/加2张牌”的法术，
            // 结算期间手牌仍算作 8 张，抽/加的第 2 张牌会误判满手（9 张上限）而爆牌。
            // 效果若含 Select 或选模式，VM 会挂起等玩家输入；进墓地与 shadow 仍排在
            // 效果彻底结算完之后，避免「玩家还没选，法术已经进墓地」。
            _state.MoveEntity(card, ZoneRef.None, playerId);
            BumpSpellboost(playerId, card, vm);

            EmitOrEnqueue(vm, new VmEvent
            {
                Kind = CoreEvent.OnPlay,
                Subject = EntityRef.From(card),
                // PlayerId 必须带上：它不参与触发判定（OnPlay 的判据是
                // 「打出的这张牌就是本卡」），但前端要靠它区分敌我，
                // 敌方出牌才播「从敌方手牌飞出一张」的动画。
                PlayerId = playerId,
            });

            if (vm != null)
            {
                vm.EnqueueContinuation(() =>
                {
                    _state.MoveEntity(card, ZoneRef.Cemetery, playerId);
                    var shadowKey = _schema.Counter("shadow");
                    _state.WriteCounter(playerId, shadowKey, _state.ReadCounter(playerId, shadowKey) + 1);
                });
            }
            else
            {
                _state.MoveEntity(card, ZoneRef.Cemetery, playerId);
                var shadowKey = _schema.Counter("shadow");
                _state.WriteCounter(playerId, shadowKey, _state.ReadCounter(playerId, shadowKey) + 1);
            }
            if (isEnhanced) NotifyPlayModeAfterResolution(vm, CoreEvent.OnEnhance, EntityRef.From(card), playerId, bestTier);
            vm?.StepUntilBlocked();
        }

        return true;
    }

    /// <summary>
    /// 以激奏（法术）或结晶（护符）模式打出一张本体费用不够的卡。
    ///
    /// 两者都是「同一张卡的另一张脸」：临时把实体 Def 换成模式定义，
    /// 走各自的结算路径，结算完把 Def 还原 —— 这张卡若之后被回手，
    /// 手牌里仍然应当是本体卡面。
    /// </summary>

    // ---------------------------------------------------------------- 手牌呈现状态

    /// <summary>手牌在当前 PP 下的可打出形态（决定手牌光圈颜色与显示费用）。</summary>
    public enum HandPlayMode
    {
        Unplayable = 0,
        Normal = 1,      // 可按本体打出：翠绿光圈
        Enhance = 2,     // PP 已达爆能档位：灿金黄光圈，费用球显示爆能费
        Accelerate = 3,  // 本体费不够但可激奏：天青蓝光圈
        Crystallize = 4, // 本体费不够但可结晶：天青蓝光圈
    }

    /// <summary>
    /// 计算一张手牌在当前 PP 下的显示费用与可打出模式。
    /// PP 变化时由前端逐张调用，刷新费用球颜色与光圈。
    /// </summary>
    public (HandPlayMode Mode, int DisplayCost) EvaluateHandCardPresentation(
        int playerId, RuntimeEntity card, bool isMyActiveTurn)
    {
        if (card?.Def == null) return (HandPlayMode.Unplayable, 0);

        var p = _state.Players[playerId];
        int pp = AvailablePp(playerId);
        bool boardFull = p.Board.Count >= _state.Rules.MaxBoardSize;

        int handCost = _state.EffectiveCost(card);
        var (bodyPay, enhanceTier) = PlayCost(playerId, card, handCost);
        bool isEnhancedHand = enhanceTier > 0;
        bool canPlayNow = isMyActiveTurn && p.Hand.Contains(card)
                          && !_state.HasEffectiveKeyword(card, _schema.Keyword("cannot_be_played"));

        var variants = LegalPlayVariants(playerId, card);
        if (variants != null)
            return (canPlayNow && variants.Count > 0
                ? (isEnhancedHand ? HandPlayMode.Enhance : HandPlayMode.Normal)
                : HandPlayMode.Unplayable, bodyPay);

        if (CanUseNormalPlayForm(card.Def, pp, bodyPay, boardFull))
        {
            if (!canPlayNow || IsPlayFormSuppressed(playerId, card.Def.Kind)
                || (card.Def.Kind == Ast.CardKind.Spell && !HasLegalTargetForSpell(card)))
                return (HandPlayMode.Unplayable, bodyPay);

            return (isEnhancedHand ? HandPlayMode.Enhance : HandPlayMode.Normal, bodyPay);
        }

        var alternative = SelectAlternatePlayForm(card, pp, bodyPay, boardFull);
        if (alternative == null) return (HandPlayMode.Unplayable, pp >= bodyPay ? bodyPay : handCost);
        var mode = alternative.Kind == Ast.CardKind.Spell ? HandPlayMode.Accelerate : HandPlayMode.Crystallize;
        bool legal = canPlayNow && !IsPlayFormSuppressed(playerId, alternative.Kind)
            && (mode != HandPlayMode.Accelerate || CheckAltSpellTarget(card, alternative));
        return (legal ? mode : HandPlayMode.Unplayable, alternative.BaseCost);
    }

    private bool CheckAltSpellTarget(RuntimeEntity card, Ast.CardDef altDef)
    {
        var saved = (card.Def, card.Cost, card.PlayedWithEnhance);
        try
        {
            card.Def = altDef;
            card.Cost = altDef.BaseCost;
            card.PlayedWithEnhance = false;
            return HasLegalTargetForSpell(card, AvailablePp(card.PlayerId));
        }
        finally { (card.Def, card.Cost, card.PlayedWithEnhance) = saved; }
    }

    private bool PlayAsAltMode(int playerId, RuntimeEntity card, Ast.CardDef altDef, CardVm vm)
    {
        if (IsPlayFormSuppressed(playerId, altDef.Kind)) return false;
        var p = _state.Players[playerId];
        int pp = AvailablePp(playerId);
        int cost = altDef.BaseCost;
        if (pp < cost) return false;

        var original = card.Def;

        // 激奏按法术结算，必须先在**法术形态下**做目标预检 ——
        // 否则一张需要指定目标的激奏在没有合法目标时照样能打出去。
        bool isAccelerate = altDef.Kind == Ast.CardKind.Spell;
        if (isAccelerate && !CheckAltSpellTarget(card, altDef)) return false;

        card.PlayedWithEnhance = false;
        _state.WriteCounter(playerId, _schema.Counter("pp_at_play"), pp);
        SpendPp(playerId, cost);

        // 激奏/结晶同样算「使用过这张卡」，记的仍是本体定义 ——
        // 统计页要显示「你打了几张 X」，而不是「几张激奏版 X」。
        p.PlayedThisMatch.Add(card.Def);
        _state.WriteCounter(playerId, _schema.Counter("combo"),
            _state.ReadCounter(playerId, _schema.Counter("combo")) + 1);

        card.OriginalDef = original;
        card.Def = altDef;
        card.Cost = cost;
        if (!isAccelerate)
        {
            // 结晶作为独立护符形态，上场记录也只包含这个形态的固有属性。
            card.Attack = 0;
            card.Life = 0;
            card.MaxLife = 0;
            card.Keywords.Clear();
            card.KeywordValues.Clear();
            card.Traits.Clear();
            card.Counters.Clear();
            card.TempModifiers.Clear();
            card.LostAbilities.Clear();
            card.LifeBeforeDestruction = 0;
            card.HasAbilityBuff = false;
            _state.MountInnateProperties(card);
        }
        var altPlayedSnap = card.TakeSnapshot();
        p.PlayedSnapshotsThisMatch.Add(altPlayedSnap);
        p.PlayedSnapshotsThisTurn.Add(altPlayedSnap);
        if (isAccelerate)
        {
            var acKey = _schema.Counter("accelerate_count");
            _state.WriteCounter(playerId, acKey, _state.ReadCounter(playerId, acKey) + 1);
            var acTurnKey = _schema.Counter("accelerate_this_turn");
            _state.WriteCounter(playerId, acTurnKey, _state.ReadCounter(playerId, acTurnKey) + 1);
        }
        else
        {
            var crKey = _schema.Counter("crystallize_count");
            _state.WriteCounter(playerId, crKey, _state.ReadCounter(playerId, crKey) + 1);
            var crTurnKey = _schema.Counter("crystallize_this_turn");
            _state.WriteCounter(playerId, crTurnKey, _state.ReadCounter(playerId, crTurnKey) + 1);
        }

        if (isAccelerate)
        {
            // 激奏：先离开手牌（暂驻 ZoneRef.None）→ 魔力增幅（效果生效前）→ 按法术结算 → 进墓地 → shadow +1 → 还原。
            // 与普通法术同理：先离手避免手牌上限误判爆牌；增幅排在 OnPlay 之前；效果挂起等选择时，
            // 卡不该提前进墓地，也不该提前把 Def 还原成本体随从 ——
            // 那会让后续的「这张卡是什么」读错。
            _state.MoveEntity(card, ZoneRef.None, playerId);
            var playedForm = EntityRef.From(card);
            BumpSpellboost(playerId, card, vm);

            EmitOrEnqueue(vm, new VmEvent
            {
                Kind = CoreEvent.OnPlay,
                Subject = EntityRef.From(card),
                // PlayerId 必须带上：它不参与触发判定（OnPlay 的判据是
                // 「打出的这张牌就是本卡」），但前端要靠它区分敌我，
                // 敌方出牌才播「从敌方手牌飞出一张」的动画。
                PlayerId = playerId,
            });

            if (vm != null)
            {
                vm.EnqueueContinuation(() =>
                {
                    _state.MoveEntity(card, ZoneRef.Cemetery, playerId);
                    var shadowKey = _schema.Counter("shadow");
                    _state.WriteCounter(playerId, shadowKey, _state.ReadCounter(playerId, shadowKey) + 1);
                    // 进墓地后还原：手牌 / 墓地里的这张卡必须显示本体卡面。
                    card.Def = original;
                    card.OriginalDef = null;
                });
            }
            else
            {
                _state.MoveEntity(card, ZoneRef.Cemetery, playerId);
                var shadowKey = _schema.Counter("shadow");
                _state.WriteCounter(playerId, shadowKey, _state.ReadCounter(playerId, shadowKey) + 1);
                card.Def = original;
                card.OriginalDef = null;
            }
            NotifyPlayModeAfterResolution(vm, CoreEvent.OnAccelerate, playedForm, playerId, cost);
            vm?.StepUntilBlocked();
        }
        else
        {
            // MoveEntity 内部已通过 NotifySummoned 发过 OnEnterField，这里只补 OnPlay。
            _state.MoveEntity(card, ZoneRef.Board, playerId, null, played: true);
            EmitOrEnqueue(vm, new VmEvent
            {
                Kind = CoreEvent.OnPlay,
                Subject = EntityRef.From(card),
                // PlayerId 必须带上：它不参与触发判定（OnPlay 的判据是
                // 「打出的这张牌就是本卡」），但前端要靠它区分敌我，
                // 敌方出牌才播「从敌方手牌飞出一张」的动画。
                PlayerId = playerId,
            });
            NotifyPlayModeAfterResolution(vm, CoreEvent.OnCrystallize, EntityRef.From(card), playerId, cost);
            vm?.StepUntilBlocked();
        }

        // 结晶路径**不能**在这里还原本体 Def —— 它现在是一张场上的护符，
        // 吟唱与谢幕曲都挂在 CrystallizeDef 上，还原等于把它变回随从，
        // 吟唱到期时也找不到谢幕曲了。
        // 还原交给 ResetToPrintedValues（回手 / 回收时读 OriginalDef）。
        return true;
    }

    private void NotifyPlayModeAfterResolution(CardVm vm, CoreEvent kind, EntityRef playedForm, int playerId, int paid)
    {
        var notification = new VmEvent { Kind = kind, Subject = playedForm, PlayerId = playerId, Amount = paid };
        if (vm == null) EmitOrEnqueue(null, notification);
        else vm.EnqueueContinuation(() => EmitOrEnqueue(vm, notification));
    }

    /// <summary>
    /// 法术是否有合法目标。
    /// 只检查「需要玩家手选（Choose）」的目标：
    /// 自动取（All / Random）永远合法，只有 Choose 在池子为空时才会卡住。
    /// </summary>
    private bool HasLegalTargetForSpell(RuntimeEntity card, int? enhanceTier = null)
    {
        if (card.Def?.Abilities == null) return true;

        // 预检发生在 CanPlayCard / EvaluateHandCardPresentation / PlayCard 扣费**之前**，
        // 此时玩家身上的 pp_at_play 还是上一张卡的残留值、combo 也还没 +1。
        // 带【爆能强化】或【连击】分支的法术会走到错误的分支：
        //   · 基础效果要指定敌方随从、爆能后改成全体 AOE（不需要目标）
        //   · 或反过来基础不需目标、爆能后必须指定目标
        // 读错分支就会得出「空场打不出去」或「违规打出」的结论（179 号文档 P1-12）。
        // 与 PreChoiceInspector 同口径：临时写入再严格还原。
        var ppAtPlayKey = _schema.Counter("pp_at_play");
        var comboKey0 = _schema.Counter("combo");
        int savedPpAtPlay = _state.ReadCounter(card.PlayerId, ppAtPlayKey);
        int savedCombo = _state.ReadCounter(card.PlayerId, comboKey0);
        try
        {
            int tier = enhanceTier ?? PlayCost(card.PlayerId, card).EnhanceTier;
            _state.WriteCounter(card.PlayerId, ppAtPlayKey, tier);
            _state.WriteCounter(card.PlayerId, comboKey0, savedCombo + 1);

            return HasLegalTargetForSpellCore(card);
        }
        finally
        {
            _state.Players[card.PlayerId].Counters[ppAtPlayKey.Id] = savedPpAtPlay;
            _state.Players[card.PlayerId].Counters[comboKey0.Id] = savedCombo;
        }
    }

    private bool HasLegalTargetForSpellCore(RuntimeEntity card)
    {
        if (card.Def?.Abilities == null) return true;

        // 关键：「没有 Choose 目标」与「Choose 目标全部无效」必须区分开。
        // 之前循环结束后无条件 return true，
        // 于是敌方空场时「Select an enemy follower」的法术照样能打出。
        // 语义：**每一个**顶层必选 Choose 目标都必须有候选，法术才能打出。
        //
        // 两处曾经写错：
        //   · 只匹配 5 种节点，漏了 RestoreLife / Transform / Evolve /
        //     ModifyCost / GrantAbility —— 「Restore 2 defense to an allied
        //     follower」在己方空场时也能空放。
        //   · 写成「任意一个 > 0 就 true」，于是一张要连选两个目标
        //     （先友方再敌方）的法术，只要友方有候选就能打出，敌方空场也放。
        // 带爆能 / 连击替代的指向性法术，Body 在编织后是顶层 ConditionalNode。
        // 只遍历顶层会让它绕过目标合法性预检 —— 敌方空场也能空放出去。
        // 必须按当前 PP / 连击走进**实际会走**的那个分支。
        // 出牌瞬间这张法术仍留在手牌；法术本体的能力在结算完才进墓地。
        // 预检必须把 $self 明确绑成这张卡，否则 other-than-itself 类目标
        // 会因为 $self 槽位为空而退化成「不排除任何人」。
        var eval = new Vm.VmEval(_state);
        var scope = new Vm.VmScope
        {
            Owner = Core.ZoneScope.Self,
            Controller = card.PlayerId,
            Source = Vm.EntityRef.From(card),
        };
        scope.Bind(Ast.TargetSpec.SlotSelf, new[] { card });

        bool sawChoose = false;
        bool CheckNodes(IReadOnlyList<Ast.EffectNode> nodes)
        {
            if (nodes == null) return true;
            foreach (var node in nodes)
            {
                if (node is Ast.ConditionalNode cond)
                {
                    bool take = true;
                    try { take = cond.Condition == null || eval.EvalBool(cond.Condition, scope); }
                    catch { take = true; }
                    if (!CheckNodes(take ? cond.Then : cond.Else)) return false;
                    continue;
                }

                var spec0 = GetChooseTarget(node);
                if (spec0 == null || spec0.Mode != SelectMode.Choose) continue;
                if (spec0.SourceKind == Ast.TargetSourceKind.Slot) continue;

                sawChoose = true;
                var cands = LegalTargetsOf(spec0, card, scope);
                if (spec0.Zone == Core.ZoneRef.Hand)
                    cands = cands.Where(e => e.EntityId != card.EntityId).ToList();
                if (cands.Count <= 0) return false;

                // 把本次的选择结果推进作用域，供后面的 Select 引用：
                //   "选择 1 个敌方随从，再选择另 1 个不同于第 1 个所选随从的敌方随从"
                // 敌方只有 1 个随从时，第 2 个 Select 带着 other than $choose1，
                // 候选池应当为空，法术因此不可打出。
                // 每次都新建空 scope 会让 $choose1 永远是空的，
                // 那个唯一随从会被误判成「第 2 个目标也能选中」。
                //
                // 只 bind 一次：BindSelection 每调一次都会 ++SelectSequence，
                // 连调两次会把编号推到 2，$choose1 与 $choose2 双双错位。
                // 真实打出时玩家只选 1 个，这里取第一个候选作为代表。
                scope.BindSelection(Ast.TargetSpec.SlotSelected,
                                    new[] { Vm.EntityRef.From(cands[0]) }, append: false);
            }
            return true;
        }

        foreach (var ab in card.Def.Abilities)
        {
            if (ab?.Body == null || card.IsAbilityLost(ab)) continue;
            if (!CheckNodes(ab.Body)) return false;
        }

        // 走到这里说明「所有 Choose 目标都至少有一个合法候选」。
        // 这里必须返回 true ——
        // 早先写的是 return !sawChoose，于是只要卡带手选目标就恒返回 false，
        // 全游戏的点杀/指定法术一张都打不出去（而单卡测试只测 Choose 不合法的那一面，测不出来）。
        return true;
    }

    /// <summary>
    /// 该节点作用的目标。
    ///
    /// 必须覆盖**全部**带目标的节点：漏一种，那类法术就永远被判成
    /// 「没有必选目标」，空场也能放出去。早先只列了 5 种，
    /// Restore / Transform / Evolve / ModifyCost / GrantAbility 全在漏网之列。
    /// </summary>
    private static Ast.TargetSpec GetChooseTarget(Ast.EffectNode n) => n switch
    {
        Ast.SelectTargetNode st => st.Target,
        Ast.DealDamageNode d => d.Target,
        Ast.RestoreLifeNode r => r.Target,
        Ast.AdjustLifeNode a => a.Target,
        Ast.ResetAttackNode reset => reset.Target,
        Ast.MoveZoneNode m => m.Target,
        Ast.ModifyStatsNode ms => ms.Target,
        Ast.ModifyKeywordNode mk => mk.Target,
        Ast.ModifyCostNode mc => mc.Target,
        Ast.GrantAbilityNode ga => ga.Target,
        Ast.TransformNode tn => tn.Target,
        Ast.EvolveNode ev => ev.Target,
        // 与 PreChoiceInspector.ChooseTargetOf 保持一致：
        // 漏掉这三类会让「进化：给目标加减伤/改计数器/复刻能力」的
        // Choose 判定失效，预选阶段被跳过（191 号文档 问题 4）。
        Ast.DamageModifierNode dm => dm.Target,
        Ast.ChangeAffiliationNode affiliation => affiliation.Target,
        Ast.CopyTriggeredAbilitiesNode copyAbilities => copyAbilities.Donor,
        Ast.ModifyCounterNode mc2 => mc2.Target,
        Ast.InvokeAbilityNode iv => iv.Target,
        _ => null,
    };

    private int CountLegalTargets(Ast.TargetSpec spec, RuntimeEntity source)
        => LegalTargetsOf(spec, source, null).Count;

    /// <summary>
    /// 该目标声明的**全部**合法候选实体。
    ///
    /// 与 CountLegalTargets 的区别是多带一个可累加的作用域：
    /// HasLegalTargetForSpell 要在检查过程中把前一次 Select 的结果写进 $chooseK，
    /// 好让「other than $choose1」这类排除条件有对象可比。
    /// </summary>
    private List<RuntimeEntity> LegalTargetsOf(Ast.TargetSpec spec, RuntimeEntity source, Vm.VmScope outer)
    {
        // 与 CardVm 执行时同一套归一化：PyAST 把 <Follower> / other 提权成区域修饰词，
        // 解析回来的 Where 默认主语是 $self；不归一化会让「敌方随从」候选恒空。
        spec = Vm.CardVm.NormalizeZoneWhere(spec);
        int playerId = source?.PlayerId ?? _state.ActivePlayer;
        if (spec == null || spec.Mode != SelectMode.Choose) return new List<RuntimeEntity>();
        int owner = spec.Owner switch
        {
            ZoneScope.Self => playerId,
            ZoneScope.Opponent => 1 - playerId,
            _ => -1,
        };
        // 必须走 VmEval.ResolveRef 而不是裸 EnumerateZone：
        // spec.Where（「带 Fuse」「攻击力 3 以上」等）与历史池都在那里生效，
        // 只按区域枚举会把所有不符合条件的卡也算成合法目标，
        // 于是「没有合法目标就不能打出」这道预检形同虚设。
        var eval = new Vm.VmEval(_state);
        // Source 必须绑定：像「Select another card in your hand and discard it」
        // 这类带 other-than-itself 的目标，靠 Source 才能排除法术卡自身；
        // 不绑的话，手里只剩这一张法术也会被判成「有合法目标」。
        // 有外层作用域就沿用它，把此前 Select 已经写入的 $selected / $chooseK 带过来；
        // 没有才新建。这样多目标法术的第 2 个 Select 才能看见第 1 个选了什么。
        var sc = outer ?? new Vm.VmScope
        {
            Owner = spec.Owner,
            Controller = playerId,
            Source = source != null ? Vm.EntityRef.From(source) : null,
        };
        return _state.FilterEffectChoiceTargets(eval.Resolve(spec, sc), playerId);
    }

    /// <summary>该卡声明了哪些 Enhance (N) 档位。</summary>
    private IEnumerable<int> EnhanceTiers(RuntimeEntity card)
    {
        if (card.Def?.Abilities == null) yield break;

        // 被「爆能强化无法发动」光环覆盖时，一档都不给 ——
        // 于是调用方算出来的 bestTier 等于基础费用，不会进入爆能分支。
        if (_state != null && _state.HasEffectiveKeyword(card, _schema.Keyword("suppress_enhance")))
            yield break;
        foreach (var ab in card.Def.Abilities)
        {
            if (ab?.Costs == null || card.IsAbilityLost(ab)) continue;
            foreach (var c in ab.Costs)
            {
                if (c.Kind != Ast.CostKind.UsePp) continue;
                if (c.Label == null || !c.Label.Equals("enhance", StringComparison.OrdinalIgnoreCase)) continue;
                if (c.Amount?.Op == Ast.NumOp.Const) yield return c.Amount.Value;
            }
        }
    }

    /// <summary>
    /// 打出法术时：**默认发动一次魔力增幅**，且必须发生在该法术效果生效之前。
    ///
    /// 规则：打出任何法术都会发动一次魔力增幅，与该法术自身是否写了增幅无关；
    /// 但「不包括给自己」—— 正在打出的这张法术不获得增幅。
    ///
    /// 手牌里所有带【魔力增幅时】能力的卡 +1；事件带 PlayerId 供能力按归属过滤。
    /// </summary>
    private void BumpSpellboost(int playerId, RuntimeEntity spellCard, CardVm vm)
    {
        var sbKey = _schema.Counter("spellboost");
        var boosted = new List<(RuntimeEntity Entity, int NewCount)>();
        foreach (var e in _state.Players[playerId].Hand)
        {
            if (ReferenceEquals(e, spellCard) || e == null) continue;   // 不包括给自己
            if (e.Def?.Abilities == null) continue;
            // 判据是「这张卡是否读 spellboost 计数器」，不是「有没有 OnSpellboost 触发器」。
            // 「造成 X 点伤害，X 为本卡魔力增幅次数」这类卡的触发器是 OnPlay，
            // 只在 Body 里用 NumOp.Counter(spellboost)，早先按触发器筛会 100% 漏掉
            // （179 号文档 P1-8）。
            if (!ReadsSpellboost(e.Def)) continue;

            e.Counters.TryGetValue(sbKey, out var cur);
            int next = cur + 1;
            e.Counters[sbKey] = next;
            boosted.Add((e, next));
        }
        // 只对实际被魔力增幅的手牌逐张发出带 Subject 的事件，既不触发正在打出的法术自身，也不影响战场上的随从/护符。
        foreach (var (e, next) in boosted)
        {
            EmitOrEnqueue(vm, new VmEvent
            {
                Kind = CoreEvent.OnSpellboost,
                Subject = EntityRef.From(e),
                PlayerId = playerId,
                Amount = 1,
                SecondaryAmount = next,
            });
        }
    }


    /// <summary>
    /// 这张卡是否有任何能力读 spellboost 计数器（含 Body 内的条件与嵌套分支）。
    /// </summary>
    internal static bool ReadsSpellboost(Ast.CardDef def)
    {
        if (def?.Abilities == null) return false;
        static bool InBool(Ast.BoolExpr b)
        {
            if (b == null) return false;
            if (b is Ast.CompareExpr c)
            {
                if (c.Left != null && c.Left.Op is Ast.NumOp.Counter or Ast.NumOp.SplitOf
                    && c.Left.Counter.Name == "spellboost") return true;
                if (c.Right != null && c.Right.Op is Ast.NumOp.Counter or Ast.NumOp.SplitOf
                    && c.Right.Counter.Name == "spellboost") return true;
            }
            if (b is Ast.AndExpr a2) foreach (var x in a2.Items) if (InBool(x)) return true;
            if (b is Ast.OrExpr o2) foreach (var x in o2.Items) if (InBool(x)) return true;
            if (b is Ast.NotExpr n2) return InBool(n2.Inner);
            return false;
        }
        static bool InNum(Ast.NumExpr n)
        {
            if (n == null) return false;
            if (n.Op is Ast.NumOp.Counter or Ast.NumOp.SplitOf && n.Counter.Name == "spellboost") return true;
            if (n.Args != null) foreach (var x in n.Args) if (InNum(x)) return true;
            return false;
        }
        static bool InBody(IReadOnlyList<Ast.EffectNode> body)
        {
            if (body == null) return false;
            foreach (var n in body)
            {
                if (n == null) continue;
                if (n.If != null && InBool(n.If)) return true;
                switch (n)
                {
                    case Ast.ConditionalNode cn:
                        if (InBool(cn.Condition) || InBody(cn.Then) || InBody(cn.Else)) return true;
                        break;
                    case Ast.LoopNode lp:
                        if (InBody(lp.Body)) return true;
                        break;
                    case Ast.BranchModeNode bm3:
                        if (bm3.Options != null)
                            foreach (var opt in bm3.Options) if (InBody(opt)) return true;
                        break;
                    case Ast.DealDamageNode dd:
                        if (InNum(dd.Amount)) return true;
                        break;
                    case Ast.ModifyStatsNode ms2:
                        if (InNum(ms2.Attack) || InNum(ms2.Life)) return true;
                        break;
                    case Ast.ModifyCounterNode mc2:
                        if (mc2.Counter.Name == "spellboost") return true;
                        if (InNum(mc2.Delta)) return true;
                        break;
                    // 180 号文档 B3：这五类节点的数值同样可能引用 spellboost，
                    // 例如「抽 X 张牌，X 为魔力增幅次数」「召唤 X 个随从」
                    // 「对 1 个随从造成 X 点伤害」「使费用 -X」「返回 X 张」.
                    // 漏掉它们会让这些卡在手牌里永远拿不到 +1。
                    case Ast.ModifyCostNode mc3:
                        if (InNum(mc3.Value)) return true;
                        break;
                    case Ast.SpawnCardNode sp3:
                        if (InNum(sp3.Count)) return true;
                        break;
                    case Ast.RestoreLifeNode rl3:
                        if (InNum(rl3.Amount)) return true;
                        break;
                    case Ast.AdjustLifeNode adjust:
                        if (InNum(adjust.Value)) return true;
                        break;
                    case Ast.MoveZoneNode mz3:
                        if (mz3.Target != null && InNum(mz3.Target.Count)) return true;
                        break;
                    case Ast.SelectTargetNode st3:
                        if (st3.Target != null && InNum(st3.Target.Count)) return true;
                        break;
                }
            }
            return false;
        }

        foreach (var ab in def.Abilities)
        {
            if (ab == null) continue;
            bool hasTrigger = ab.Trigger != null && ab.Trigger.Event == CoreEvent.OnSpellboost;
            if (hasTrigger) return true;
            if (InBool(ab.Condition) || InBody(ab.Body)) return true;
        }
        return false;
    }

    /// <summary>一次己方随从进化为当时在手牌中的奥义或连结爆发提供一回合进度。</summary>
    internal static void BumpEvolutionGauges(IVmWorld world, RuntimeEntity follower)
    {
        if (follower.Zone != ZoneRef.Board || follower.Def?.Kind != Ast.CardKind.Follower) return;
        var skybound = world.Schema.Counter("skybound_gauge");
        var unionBurst = world.Schema.Counter("union_burst_gauge");
        foreach (var e in world.EnumerateZone(ZoneRef.Hand, follower.PlayerId))
        {
            if (UsesGauge(e.Def, skybound.Name))
                e.Counters[skybound] = e.Counters.GetValueOrDefault(skybound) + 1;
            if (UsesGauge(e.Def, unionBurst.Name)
                || e.Def?.PlayVariants?.Any(v => world is BattleState state
                    && UsesGauge(state.CardDefOf(v.CardId), unionBurst.Name)) == true)
                world.WriteEntityCounter(e, unionBurst, world.ReadEntityCounter(e, unionBurst) + 1);
        }
    }

    private static bool UsesGauge(Ast.CardDef def, string name)
        => (def?.Abilities?.Any(a => a != null && (UsesGauge(a.Condition, name) || UsesGauge(a.Body, name))) ?? false)
            || (def?.PlayVariants?.Any(v => UsesGauge(v.Condition, name)) ?? false);

    private static bool UsesGauge(Ast.BoolExpr condition, string name) => condition switch
    {
        Ast.CompareExpr c => UsesGauge(c.Left, name) || UsesGauge(c.Right, name),
        Ast.AndExpr a => a.Items.Any(x => UsesGauge(x, name)),
        Ast.OrExpr o => o.Items.Any(x => UsesGauge(x, name)),
        Ast.NotExpr n => UsesGauge(n.Inner, name),
        _ => false,
    };

    private static bool UsesGauge(Ast.NumExpr number, string name)
        => number != null && ((number.Op == Ast.NumOp.Counter && number.Counter.Name == name)
            || number.Args?.Any(n => UsesGauge(n, name)) == true || UsesGauge(number.Cond, name)
            || UsesGauge(number.Then, name) || UsesGauge(number.Else, name));

    private static bool UsesGauge(IReadOnlyList<Ast.EffectNode> body, string name)
        => body?.Any(n => UsesGauge(n?.If, name) || (n switch
        {
            Ast.ConditionalNode c => UsesGauge(c.Condition, name) || UsesGauge(c.Then, name) || UsesGauge(c.Else, name),
            Ast.LoopNode l => UsesGauge(l.Until, name) || UsesGauge(l.Body, name),
            Ast.BranchModeNode b => b.Options?.Any(o => UsesGauge(o, name)) == true,
            Ast.ModifyCounterNode c => c.Counter.Name == name,
            _ => false,
        })) == true;

    // ---------- 启动护符 / 融合 ----------

    /// <summary>
    /// 启动护符（Engage）：支付 Engage (N) 的 PP，发 OnEngage。
    /// 每回合每个护符只能启动 1 次。
    /// </summary>
    /// <summary>
    /// 这个护符现在能不能启动。纯查询，供 UI 与 GetLegalActions 使用。
    ///
    /// 早先没有这道检查：任何白板护符都能被启动，被沉默的也能，
    /// 而且费用要外部手填 —— 卡面上印的启动费完全没被读过。
    /// </summary>
    public bool CanEngageAmulet(int playerId, RuntimeEntity amulet, out int engageCost)
    {
        engageCost = 0;
        if (playerId != _state.ActivePlayer) return false;
        if (amulet == null || amulet.Zone != ZoneRef.Board || amulet.PlayerId != playerId) return false;
        if (amulet.EngagedThisTurn) return false;
        // 被沉默的实体没有能力，自然也不能启动。
        if (amulet.IsSilenced) return false;

        // 必须真的声明了 Engage —— 没有启动能力的护符是白板。
        var engage = FindEngageAbility(amulet);
        if (engage == null) return false;

        // 启动费写在能力的 Costs 里（CostKind.UsePp + label=engage）。
        foreach (var c in engage.Costs ?? Array.Empty<Ast.CostSpec>())
        {
            if (c.Kind != Ast.CostKind.UsePp) continue;
            if (c.Amount?.Op == Ast.NumOp.Const) engageCost = c.Amount.Value;
        }

        return AvailablePp(playerId) >= engageCost;
    }

    /// <summary>实体（含运行时授予）身上声明的 OnEngage 能力。</summary>
    private Ast.AbilityDef FindEngageAbility(RuntimeEntity e)
    {
        if (e?.Def?.Abilities != null)
            foreach (var ab in e.Def.Abilities)
                if (ab?.Trigger != null && ab.Trigger.Event == CoreEvent.OnEngage && !e.IsAbilityLost(ab)) return ab;
        foreach (var (ge, gab) in _state.GrantedAbilities)
            if (ge != null && ge.EntityId == e?.EntityId
                && gab?.Trigger != null && gab.Trigger.Event == CoreEvent.OnEngage && !e.IsAbilityLost(gab)) return gab;
        return null;
    }

    /// <summary>以卡面声明的启动费启动护符。</summary>
    public bool EngageAmulet(int playerId, RuntimeEntity amulet, CardVm vm)
    {
        if (!CanEngageAmulet(playerId, amulet, out int autoCost)) return false;
        return EngageAmuletCore(playerId, amulet, autoCost, vm);
    }

    public bool EngageAmulet(int playerId, RuntimeEntity amulet, int cost, CardVm vm)
    {
        // 显式传费用时也要过能力检查：能启动的前提是「它真有 Engage 能力」。
        if (!CanEngageAmulet(playerId, amulet, out int cardCost)) return false;
        // 卡面写了启动费就以卡面为准；卡面没写（0）才采用调用方给的值。
        int pay = cardCost > 0 ? cardCost : Math.Max(0, cost);
        return EngageAmuletCore(playerId, amulet, pay, vm);
    }

    private bool EngageAmuletCore(int playerId, RuntimeEntity amulet, int cost, CardVm vm)
    {
        if (!SpendPp(playerId, cost)) return false;

        amulet.EngagedThisTurn = true;
        // ced_engage 同样是编译器生成却从未写入的条件计数器（174 号文档 四.9）。
        var engKey = _schema.Counter("ced_engage");
        _state.WriteCounter(playerId, engKey, _state.ReadCounter(playerId, engKey) + 1);
        EmitOrEnqueue(vm, new VmEvent { Kind = CoreEvent.OnEngage, Subject = EntityRef.From(amulet) });
        vm?.StepUntilBlocked();
        return true;
    }

    /// <summary>
    /// 融合（Fuse）：把关卡作为材料融合进 baseCard，累计 fuse_count / fuse_cost，发 OnFuse。
    /// 每个融合目标每回合只能融合 1 次。
    /// </summary>
    /// <summary>
    /// 这组卡能不能融合。纯查询，不改状态 —— 供 UI 判定与 GetLegalActions 枚举。
    ///
    /// 四条必须同时成立：主体可融合、材料在手、材料不是主体、材料满足声明条件。
    /// 早先 FuseCards 只检查了「都在手牌」，于是任意手牌都能喂进任意一张卡。
    /// </summary>
    public bool CanFuseCards(int playerId, RuntimeEntity baseCard,
                             IReadOnlyList<RuntimeEntity> materials, out string reason)
    {
        reason = "";
        if (playerId != _state.ActivePlayer) { reason = "不是你的回合"; return false; }
        if (baseCard == null || baseCard.Zone != ZoneRef.Hand || baseCard.PlayerId != playerId)
        { reason = "主体卡不在你的手牌"; return false; }
        if (baseCard.FusedThisTurn) { reason = "本回合已经融合过"; return false; }

        // 主体必须能融合 —— 否则任何一张手牌都能当融合台。
        // 两个判据任一成立即可：
        //   · HasFuse：卡面有 `Fuse: <材料>` 声明（编译器置位）
        //   · 存在 OnFuse 能力：手工构造的 CardDef 可能只写了能力
        if (baseCard.Def == null) { reason = "这张卡不能融合"; return false; }
        bool canFuse = baseCard.Def.HasFuse;
        if (!canFuse && baseCard.Def.Abilities != null)
            foreach (var ab in baseCard.Def.Abilities)
                if (ab?.Trigger != null && ab.Trigger.Event == CoreEvent.OnFuse) { canFuse = true; break; }
        if (!canFuse) { reason = "这张卡不能融合"; return false; }

        if (materials == null || materials.Count == 0)
        { reason = "没有融合材料"; return false; }

        var eval = new Vm.VmEval(_state);
        var seen = new HashSet<int>();
        foreach (var m in materials)
        {
            if (m == null || m.Zone != ZoneRef.Hand || m.PlayerId != playerId)
            { reason = "材料不在你的手牌"; return false; }
            if (m.EntityId == baseCard.EntityId)
            { reason = "不能把主体自己当材料"; return false; }
            if (!seen.Add(m.EntityId))
            { reason = "同一张材料出现了两次"; return false; }

            // `Fuse: Loot cards` / `Fuse: Artifact amulets` 的材料条件。
            var filter = baseCard.Def.FuseMaterialFilter;
            if (filter != null && filter.Where != null
                && !(filter.Where is Ast.ConstBoolExpr cb && cb.Value))
            {
                var sc = new Vm.VmScope { Owner = Core.ZoneScope.Self, Controller = playerId, Source = EntityRef.From(baseCard) };
                sc.BindRefs(Ast.TargetSpec.SlotItem, new[] { Vm.EntityRef.From(m) });
                // 必须归一化：Where 里的 HasKindExpr / HasTraitExpr 默认读 $self
                // （主体卡自己），而这里要判的是材料 m。
                // 不归一化时 Fuse: Loot cards / Fuse: Artifact amulets
                // 的条件恒为 false，材料一张都放不进去（180 号文档 B1）。
                if (!eval.EvalBool(Vm.CardVm.NormalizeWhereForItem(filter.Where), sc))
                { reason = "材料不满足融合条件"; return false; }
            }
        }
        return true;
    }

    public bool FuseCards(int playerId, RuntimeEntity baseCard,
                          IReadOnlyList<RuntimeEntity> materials, CardVm vm)
    {
        if (!CanFuseCards(playerId, baseCard, materials, out _)) return false;

        int totalCost = 0;
        foreach (var m in materials) totalCost += m.Cost;

        // 三个计数器全部挂在**这张卡**上，不是玩家级 —— 卡面写的是
        // 「Fused to **this card**」，是这张卡各自的累计。
        //   fuse_count：融合了几次
        //   fuse_cost ：材料总费用（Striker / Fortifier 的分档判据）
        //   fuse_kinds：不同卡号的数量（Ominous Artifact α 的 both / Sinciro 的 X）
        var fuseCountKey = _schema.Counter("fuse_count");
        var fuseCostKey = _schema.Counter("fuse_cost");
        var fuseKindsKey = _schema.Counter("fuse_kinds");

        baseCard.Counters.TryGetValue(fuseCountKey, out int fc);
        baseCard.Counters.TryGetValue(fuseCostKey, out int fcost);
        // 《76-c》2.3-C：fuse_count += **材料张数**（不是「融合了几次」）。
        // 单选材料时 +1 与 +N 无区别，但 UI 一次勾选多张、或联机同批下发的
        // 多材料融合只会 +1，导致 Sinciro 的 X（= fuse_kinds）与
        // 「已融合 N 张」类判据全部偏小（181 号文档 3）。
        baseCard.Counters[fuseCountKey] = fc + materials.Count;
        baseCard.Counters[fuseCostKey] = fcost + totalCost;

        // 种类数按「这张卡历史融合过的不同卡号」计。
        // 记录放在 FusedKinds 集合里而不是只留一个整数，
        // 否则同名材料重复喂会把 kinds 也算上去。
        var fusedRefs = new List<EntityRef>(materials.Count);
        foreach (var m in materials)
        {
            int mid = m.Def?.CardId ?? 0;
            if (mid != 0) baseCard.FusedKinds.Add(mid);
        }
        baseCard.Counters[fuseKindsKey] = baseCard.FusedKinds.Count;

        // 被融合吞掉的材料卡「离场但不在任何区域」（76-c 2.3-C）：
        // 不进墓场、不加 shadow、不触发 OnDiscard / OnLeaveField / 谢幕曲。
        // 之前走 Cemetery，于是融合反而给亡者召还喂了肥料，
        // 还顺带把墓场计数与 shadow 数都算高了。
        foreach (var m in materials)
        {
            // 材料进**融合素材区**，实体保留（不再销毁）。
            //
            // 之前是 MoveEntity(None) + RemoveEntity，材料彻底消失：
            // 既没法按卡号去重数 fuse_kinds，UI 也展示不了这张卡吃了什么。
            // 迁移仍走 MoveEntity，但目标区是 FuseMaterial —— 那里不在
            // 「离开战场」的判定范围内（材料本来就在手牌），所以不会误发
            // OnLeaveField；下方再显式挡掉 OnDiscard。
            bool wasInHand = m.Zone == ZoneRef.Hand;
            _state.Players[playerId].FusedSnapshotsThisMatch.Add(m.TakeSnapshot());
            m.FusedIntoId = baseCard.EntityId;
            _state.MoveEntity(m, ZoneRef.FuseMaterial, playerId);
            if (m.Zone == ZoneRef.FuseMaterial)
            {
                var material = EntityRef.From(m);
                fusedRefs.Add(material);
                EmitOrEnqueue(vm, new VmEvent { Kind = CoreEvent.OnFusedMaterial, Subject = material,
                    Object = EntityRef.From(baseCard), PlayerId = playerId });
            }
            if (wasInHand && m.Zone != ZoneRef.FuseMaterial)
            {
                // 极端兜底：迁移被拒时至少别让它留在手牌里当双份材料。
                m.Zone = ZoneRef.None;
                _state.RemoveEntity(m);
            }
        }

        baseCard.FusedThisTurn = true;
        EmitOrEnqueue(vm, new VmEvent { Kind = CoreEvent.OnFuse, Subject = EntityRef.From(baseCard),
            PlayerId = playerId, Amount = fusedRefs.Count, RelatedCards = fusedRefs });
        vm?.StepUntilBlocked();
        return true;
    }

    // ---------- 后手额外能量点 ----------

    /// <summary>
    /// 后手额外能量点使用独立槽位 BonusPp。只有实际扣掉这个槽位才消耗阶段次数。
    /// </summary>
    public bool CanUseExtraPp(int playerId)
    {
        if (!CanToggleExtraPpOnTurn(playerId)) return false;
        var pl = _state.Players[playerId];
        if (pl.UsedExtraPpThisTurn) return false;
        bool earlyTurn = _state.PlayerTurnNumber(playerId) <= _state.Rules.ExtraPpEarlyPhaseLastTurn;
        return earlyTurn ? !pl.UsedEarlyExtraPp : !pl.UsedLateExtraPp;
    }

    private bool CanToggleExtraPpOnTurn(int playerId)
        => _state.Rules.EnableExtraPpForSecondPlayer
           && playerId != _state.FirstPlayer
           && playerId == _state.ActivePlayer;

    public bool CanCancelExtraPp(int playerId)
        => CanToggleExtraPpOnTurn(playerId)
           && _state.Players[playerId].UsedExtraPpThisTurn
           && _state.Players[playerId].BonusPp > 0;

    public bool UseExtraPp(int playerId)
    {
        if (CanCancelExtraPp(playerId))
        {
            var active = _state.Players[playerId];
            active.BonusPp = 0;
            active.UsedExtraPpThisTurn = false;
            return true;
        }

        if (!CanUseExtraPp(playerId)) return false;
        var p = _state.Players[playerId];
        // SV:WB 官方规则：这里只记「本回合已激活」，绝不记 Early/Late 已消耗。
        // 未花到 BonusPp 时回合结束返还次数；Early/Late 的消耗发生在 SpendPp 真正借用槽位的那一刻。
        p.UsedExtraPpThisTurn = true;
        p.BonusPp = 1;
        return true;
    }

    // ---------- 进化 ----------

    /// <summary>普通进化。先手第 5 回合 / 后手第 4 回合解锁，消耗 1 ep。</summary>
    public bool CanEvolve(int playerId) => CanEvolve(playerId, null);

    /// <summary>
    /// 能否手动进化。
    ///
    /// 传入 unit 时会检查「无需进化点即可进化」：持有该关键词的随从
    /// 即使 EP 为 0 也能进化，且进化时不扣点。
    /// </summary>
    public bool CanEvolve(int playerId, RuntimeEntity unit)
    {
        if (playerId != _state.ActivePlayer) return false;
        var p = _state.Players[playerId];
        if (p.ManualEvolvedThisTurn) return false;

        if (_state.PlayerTurnNumber(playerId) < _state.Rules.EvolveUnlockTurn(playerId, _state.FirstPlayer)) return false;

        if (unit != null && _state.HasEffectiveKeyword(unit, _schema.Keyword("cannot_evolve_with_ep"))) return false;

        // 走 HasEffectiveKeyword：光环授予的「无需进化点进化」同样要生效。
        if (unit != null && _state.HasEffectiveKeyword(unit, _schema.Keyword("free_evolve")))
            return true;

        var epKey = _schema.Counter("ep");
        return _state.ReadCounter(playerId, epKey) > 0;
    }

    /// <summary>超进化。先手第 7 回合 / 后手第 6 回合解锁，消耗 1 sep。</summary>
    public bool CanSuperEvolve(int playerId) => CanSuperEvolve(playerId, null);

    /// <summary>能否手动超进化；持有 free_super_evolve 时即使是 0 点也允许。</summary>
    public bool CanSuperEvolve(int playerId, RuntimeEntity unit)
    {
        if (!_state.Rules.SuperEvolutionEnabled) return false;
        if (playerId != _state.ActivePlayer) return false;
        var p = _state.Players[playerId];
        if (p.ManualEvolvedThisTurn) return false;

        if (_state.PlayerTurnNumber(playerId) < _state.Rules.SuperEvolveUnlockTurn(playerId, _state.FirstPlayer)) return false;

        if (unit != null && _state.HasEffectiveKeyword(unit, _schema.Keyword("free_super_evolve")))
            return true;

        var sepKey = _schema.Counter("sep");
        return _state.ReadCounter(playerId, sepKey) > 0;
    }

    /// <summary>
    /// 事件出口：优先走 _state.EmitEvent（会同时写入 EventLog 并转发给 VM），
    /// 只有在没有 TriggerSink 且有 vm 时才退化为直接入列。
    ///
    /// 早先这里直接 vm?.EnqueueEvent —— 绕过了 EventLog，
    /// 前端 ConsumeNewEventsToVfx 读不到任何记录，
    /// 于是「手动进化」「回合开始/结束」的演出全是空气。
    /// </summary>
    private void EmitOrEnqueue(CardVm vm, VmEvent ev)
    {
        if (ev == null) return;
        if (_state.TriggerSink != null || vm == null) _state.EmitEvent(ev);
        else { _state.EventLog.Add(ev); vm.EnqueueEvent(ev); }
    }

    public bool Evolve(int playerId, RuntimeEntity e, bool super, CardVm vm)
    {
        // 必须把 e 传进去：否则持有 free_evolve / free_super_evolve 的随从
        // 在 EP/SEP 为 0 时会被这道守卫挡掉，关键词形同虚设。
        bool ok = super ? CanSuperEvolve(playerId, e) : CanEvolve(playerId, e);
        if (!ok) return false;
        if (e == null || e.Zone != ZoneRef.Board || e.PlayerId != playerId) return false;
        if (e.IsEvolved) return false;

        if (!super && !_state.HasEffectiveKeyword(e, _schema.Keyword("free_evolve"))
            && !CostExecutor.TrySpendEp(_state, playerId, 1))
            return false;
        var p = _state.Players[playerId];
        p.ManualEvolvedThisTurn = true;

        if (super)
        {
            // 「无需超进化点即可超进化」：不扣点，其余流程完全不变。
            if (!_state.HasEffectiveKeyword(e, _schema.Keyword("free_super_evolve")))
            {
                var sepKey = _schema.Counter("sep");
                _state.WriteCounter(playerId, sepKey, _state.ReadCounter(playerId, sepKey) - 1);
            }
        }
        e.ApplyEvolution(_state.Rules, super);

        // 超进化同时触发 Evolve 与 Super-Evolve 两种能力（官方铁律）。
        // 之前无论普通还是超进化都只发 OnEvolve，
        // 导致所有「Super-Evolve:」能力在手动超进化时永远不触发。
        var evoKey = _schema.Counter("evolve_count");
        _state.WriteCounter(playerId, evoKey, _state.ReadCounter(playerId, evoKey) + 1);

        BumpEvolutionGauges(_state, e);

        EmitOrEnqueue(vm, new VmEvent
        {
            Kind = CoreEvent.OnEvolve,
            Subject = EntityRef.From(e),
            PlayerId = playerId,
            IsManualEvolve = true,
        });
        if (super)
        {
            EmitOrEnqueue(vm, new VmEvent
            {
                Kind = CoreEvent.OnSuperEvolve,
                Subject = EntityRef.From(e),
                PlayerId = playerId,
                IsManualEvolve = true,
            });
        }
        if (e.Life <= 0) _state.ProcessStateBasedActions();
        vm?.StepUntilBlocked();
        return true;
    }

    // ---------- 胜负 ----------

    /// <summary>返回获胜方，-1 表示未结束，-2 表示平局（双方同时到 0）。</summary>
    /// <summary>
    /// 胜负判定：返回获胜方（0/1），-1 未结束，-2 平局。
    ///
    /// 三条判负来源：
    ///   1. 主战者生命归零
    ///   2. 牌组抽空（且牌组底部没有「胜利的卡牌」）
    ///   3. 抽空时持有「胜利的卡牌」-> 反而获胜
    /// </summary>
    public int Winner() => _state.Winner();
}
