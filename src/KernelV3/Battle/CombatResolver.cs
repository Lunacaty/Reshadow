using ShadowverseFan.KernelV3.Ast;
using System;
using System.Collections.Generic;
using System.Linq;
using ShadowverseFan.KernelV3.Core;
using ShadowverseFan.KernelV3.Vm;

namespace ShadowverseFan.KernelV3.Battle;

// ============================================================================
// 攻击合法性校验 + 战斗五步时序
//
// 这一层把「随从乱打人」的错误挡在门外：
//   · 召唤失调的随从不能攻击
//   · 突进/进化只能打随从，不能打脸
//   · 有守护时只能打守护
//   · 潜伏/威慑永远不能被选为目标
// ============================================================================

public sealed class CombatResolver
{
    private readonly BattleState _state;
    private readonly GameSchema _schema;

    public CombatResolver(BattleState state, GameSchema schema)
    {
        _state = state;
        _schema = schema ?? state.Schema;
    }

    /// <summary>
    /// 该实体此刻是否有效持有某个关键词。
    ///
    /// 必须走 BattleState.HasEffectiveKeyword 而不是直接查 Keywords：
    /// 「当本卡在场时，我方所有其他随从获得【守护】」这类光环授予的词条
    /// 根本不在目标实体的 Keywords 里，直接查会让守护彻底失效。
    /// </summary>
    private bool Has(RuntimeEntity e, string keyword)
        => _state.HasEffectiveKeyword(e, _schema.Keyword(keyword));

    /// <summary>攻击是否合法。返回 false 时 reason 说明原因。</summary>
    public bool CanAttack(RuntimeEntity attacker, RuntimeEntity defender, out string reason)
        => CanAttack(attacker, defender, skipWard: false, out reason);

    public bool CanAttackIgnoringWard(RuntimeEntity attacker, RuntimeEntity defender)
        => CanAttack(attacker, defender, skipWard: true, out _);

    private bool CanAttack(RuntimeEntity attacker, RuntimeEntity defender, bool skipWard, out string reason)
    {
        reason = null;
        if (attacker == null) { reason = "攻击者为空"; return false; }
        if (attacker.Zone != ZoneRef.Board) { reason = "攻击者不在场上"; return false; }
        if (!_state.Rules.AllowZeroDamageAttacks && CombatDamage(attacker) <= 0)
        { reason = "战斗伤害为 0"; return false; }

        // 「不能攻击」关键词（cannot_attack）。
        // 卡面写 Can't attack 的随从之前照样能打人。
        if (Has(attacker, "cannot_attack")) { reason = "该随从不能攻击"; return false; }
        if (Has(attacker, "maneuver") && !attacker.IsManeuvering) { reason = "操控随从需要驾驶者"; return false; }
        if (defender == null) { reason = "目标为空"; return false; }

        bool isLeaderTarget = defender.Zone == ZoneRef.Leader;
        if (!isLeaderTarget && defender.Zone != ZoneRef.Board) { reason = "目标不在场上"; return false; }
        if (defender.PlayerId == attacker.PlayerId) { reason = "不能攻击自己方的目标"; return false; }

        // 护符没有攻击力和生命值，不能被攻击，也不会被打（76-c 1.1）。
        // 少了这道守卫，护符的 Life 会被打成负数并永久留在场上：
        // ProcessStateBasedActions 按 Kind 跳过非随从，没人回收它。
        if (!isLeaderTarget && defender.Def != null && defender.Def.Kind != Ast.CardKind.Follower)
        { reason = "护符不能被攻击"; return false; }

        // 「Can't attack leaders」只封主战者；随从照打（76-c 3.1 第 1 条）。
        // 「Can't attack followers」是对称的另一半。
        if (isLeaderTarget && Has(attacker, "cannot_attack_leaders"))
        { reason = "该随从不能攻击主战者"; return false; }
        if (!isLeaderTarget && Has(attacker, "cannot_attack_followers"))
        { reason = "该随从不能攻击随从"; return false; }
        if (!isLeaderTarget && Has(attacker, "cannot_attack_followers_without_ward") && !Has(defender, "ward"))
        { reason = "该随从只能攻击有守护的随从或主战者"; return false; }

        // 攻击次数上限
        int maxAttacks = 1;
        var maxKey = _schema.Keyword("max_attacks_per_turn");
        if (attacker.KeywordValues.TryGetValue(maxKey, out var mv)) maxAttacks = mv;
        if (attacker.AttacksThisTurn >= maxAttacks) { reason = "本回合攻击次数已用尽"; return false; }

        // 召唤失调
        if (attacker.EnteredTurn >= _state.PlayerTurnNumber(attacker.PlayerId))
        {
            bool storm = Has(attacker, "storm");
            bool rush = Has(attacker, "rush") || attacker.IsEvolved || attacker.IsSuperEvolved;
            if (!storm && !rush) { reason = "召唤失调，且没有疾走或突进"; return false; }
            if (!storm && isLeaderTarget) { reason = "突进/进化当回合不能攻击主战者"; return false; }
        }

        // 目标过滤（官方术语表：潜行 / 威慑 / 灵气）
        if (!isLeaderTarget)
        {
            if (Has(defender, "ambush"))    { reason = "潜行(Ambush)的随从不能被攻击"; return false; }
            if (Has(defender, "intimidate")){ reason = "威慑(Intimidate)的随从不能被随从攻击"; return false; }
            if (AttackValueBlocksTarget(attacker, defender))
            { reason = "该目标不能被此攻击力的随从攻击"; return false; }
            // 灵气(aura) 不在这里：它只阻止被对手能力选中，
            // 随从仍然可以正常攻击它。写在这里会让灵气随从无法被打。
        }

        // 守护
        bool ignoresWard = skipWard || Has(attacker, "ignores ward");
        if (!ignoresWard)
        {
            // 守护与威慑同时拥有时「守护失效」（76-c 3.1 / 76-d Phase 5 第 5 条）：
            // 威慑随从本来就不能被随从攻击，若它还参与守护过滤，
            // 就会出现「只能打守护」与「守护不能被打」同时成立 —— 玩家一手都打不出。
            var guards = _state.EnumerateZone(ZoneRef.Board, defender.PlayerId)
                .Where(e => Has(e, "ward") && !Has(e, "ambush") && !Has(e, "intimidate") && !AttackValueBlocksTarget(attacker, e))
                .ToList();
            if (guards.Count > 0)
            {
                if (isLeaderTarget) { reason = "敌方有守护随从，不能攻击主战者"; return false; }
                if (!guards.Any(g => g.EntityId == defender.EntityId))
                { reason = "敌方有守护随从，只能攻击守护"; return false; }
            }
        }

        return true;
    }

    private bool AttackValueBlocksTarget(RuntimeEntity attacker, RuntimeEntity defender)
    {
        var keyword = _schema.Keyword("cannot_be_attacked_by_attack");
        return _state.HasEffectiveKeywordValue(defender, keyword, Math.Max(0, attacker.Attack), fallback: 1);
    }

    /// <summary>战斗五步时序：宣告 -> OnAttack -> 伤害 -> OnDamaged -> SBA。</summary>
    /// <summary>
    /// 攻击结算 12 步（R-5.2）。
    /// 每一步都要先检查双方是否还在场，离场则跳过后续的交战与伤害交换。
    /// </summary>
    public void ExecuteCombat(RuntimeEntity attacker, RuntimeEntity defender, CardVm vm)
    {
        if (!CanAttack(attacker, defender, out var reason))
            throw new InvalidOperationException("非法攻击：" + reason);

        // 交战上下文：超进化溢出 1 点要绑定到「破坏防守方的那一瞬间」，
        // 由 BattleState.DestroyEntity 在发出 OnDestroy 之前结算，
        // 保证飞脸伤害永远先于谢幕曲（179 号文档 P0-4）。
        var prevAttacker = _state.CurrentCombatAttacker;
        var prevDefender = _state.CurrentCombatDefender;
        var prevCombat = _state.CurrentCombat;
        int attackEntry = attacker.EntrySerial;
        var attackTarget = EntityRef.From(defender);
        _state.CurrentCombatAttacker = attacker;
        _state.CurrentCombatDefender = defender;
        // 超进化溢出由 DestroyEntity/DestroyByState 在破坏瞬间唯一结算，
        // 且必须复用本 resolver 的统一伤害管线（180 号文档 A1）。
        _state.CurrentCombat = this;

        // 1. 攻击宣言：计数与潜行解除
        attacker.AttacksThisTurn++;
        attacker.AttackedThisTurn = true;

        // 我方随从本回合攻击次数 +1。
        // 用计数器而不是「遍历战场数 AttackedThisTurn」：
        // 随从可能在这一击之后就被消灭，遍历会漏掉它已经攻击过的事实。
        var allyAtkKey = _schema.Counter("turn_ally_attacks");
        _state.WriteCounter(attacker.PlayerId, allyAtkKey,
                            _state.ReadCounter(attacker.PlayerId, allyAtkKey) + 1);
        attacker.CurrentAttackHitLeader = defender.Zone == ZoneRef.Leader;

        // 玩家级历史记录：本回合是否有我方随从打过主战者。
        // 与上面的 attacker.CurrentAttackHitLeader 是**两件事**：
        // 前者描述「这一个随从这一击打的是谁」，后者是「我方上回合有没有打过脸」，
        // 供《利牙》这类法术读取（法术自身永远不会有 CurrentAttackHitLeader）。
        if (defender.Zone == ZoneRef.Leader)
            _state.WriteCounter(attacker.PlayerId,
                                _schema.Counter("ally_attacked_leader_this_turn"), 1);
        var ambushKw = _schema.Keyword("ambush");
        if (attacker.Keywords.Contains(ambushKw)) attacker.Keywords.Remove(ambushKw);

        // 2. 攻击方【攻撃時】/【交戦時】
        // Object 必须带上被攻击方：「每当 X 攻击随从/主战者时」
        // 的 SecondaryFilter 就是靠它判断目标类型的，缺了它谓词恒假。
        EmitOrEnqueue(vm, new VmEvent
        {
            Kind = CoreEvent.OnAttack,
            Subject = EntityRef.From(attacker),
            Object = EntityRef.From(defender),
        });

        bool isFollowerTarget = defender.Zone == ZoneRef.Board;
        EmitOrEnqueue(vm, new VmEvent
        {
            Kind = CoreEvent.OnAttacked,
            Subject = EntityRef.From(defender),
            Object = EntityRef.From(attacker),
        });

        // 3. 交战（Clash）——**双方各触发一次**。
        // 事件主体永远是「这张卡自己」，Object 永远是对面的那一方，
        // 于是 $self 指自己、$opposing 指对面，两侧的 Clash: 都写得通。
        if (isFollowerTarget)
        {
            // 攻击方的交戦時
            EmitOrEnqueue(vm, new VmEvent
            {
                Kind = CoreEvent.OnClash,
                Subject = EntityRef.From(attacker),
                Object = EntityRef.From(defender),
            });
            vm?.StepUntilBlocked();
            _state.ProcessStateBasedActions(attacker != null && attacker.IsSuperEvolved);

            // 被攻击方的交戦時。只有双方都还在场才触发：
            // 若攻击方在第 2 步就用能力破坏了对方，对方已经不在场，跳过。
            //
            // 这一步**也必须进续体**：攻击方的 Strike:/Clash: 可能弹出手选目标，
            // 上面那次 StepUntilBlocked 会挂起。此时玩家还没选、防守方还活着，
            // 直接往下走就会把防守方的 Clash 提前塞进队列 —— 等玩家选完把防守方
            // 打死后，它的 Clash 依然会诈尸执行。
            if (vm != null)
            {
                vm.EnqueueContinuation(() =>
                {
                    if (attacker.Zone != ZoneRef.Board || defender.Zone != ZoneRef.Board) return;
                    // 必须走 EmitOrEnqueue：这条是**被攻击方**的交战事件。
                    // 漏改会绕过 EventLog，前端读不到防守方的 Clash，
                    // 「交战时」的防守方演出与能力触发全都不响应。
                    EmitOrEnqueue(vm, new VmEvent
                    {
                        Kind = CoreEvent.OnClash,
                        Subject = EntityRef.From(defender),
                        Object = EntityRef.From(attacker),
                        PlayerId = defender.PlayerId,
                    });
                });
            }
            else if (attacker.Zone == ZoneRef.Board && defender.Zone == ZoneRef.Board)
            {
                EmitOrEnqueue(vm, new VmEvent
                {
                    Kind = CoreEvent.OnClash,
                    Subject = EntityRef.From(defender),
                    Object = EntityRef.From(attacker),
                });
            }
        }

        _state.ProcessStateBasedActions(attacker != null && attacker.IsSuperEvolved);

        // 超进化溢出 1 点**不在这里**结算（180 号文档 A1）。
        //
        // 它已由 BattleState.DestroyEntity / DestroyByState 在「破坏防守方的那一瞬间」
        // 唯一结算（SettleSuperEvolveOverflowOnDestroy），从而保证飞脸伤害
        // 永远先于谢幕曲入列（174 号文档 二.5 / 76-c 3.2 第 4、10 步）。
        // 这里再判一次 defender.Zone == Cemetery 会与破坏瞬间重复结算，
        // 实测每次超进化击杀打敌方主战者 **2 血**。
        bool overflowPaid = true;

        // ── 第 4～12 步：战斗结算主体 ──
        //
        // 必须排进宿主续体：第 2/3 步的【攻撃時】/【交戦時】能力可能弹出手选目标，
        // VM 会挂起等玩家输入。若这之后仍写成同步代码，玩家还没选，
        // 双方伤害就已经交换、Bane 就已经判死 —— 战斗时序被整个跳过。
        if (vm != null)
        {
            vm.EnqueueContinuation(() =>
            {
                ResolveCombatBody(attacker, defender, vm, isFollowerTarget, overflowPaid);
                // 交战结束：清掉上下文，避免下一次不相干的破坏被误判成溢出。
                _state.CurrentCombatAttacker = prevAttacker;
                _state.CurrentCombatDefender = prevDefender;
                _state.CurrentCombat = prevCombat;
                vm.EnqueueContinuation(EmitAfterAttack);
            });
            vm.StepUntilBlocked();
        }
        else
        {
            ResolveCombatBody(attacker, defender, vm, isFollowerTarget, overflowPaid);
            _state.CurrentCombatAttacker = prevAttacker;
            _state.CurrentCombatDefender = prevDefender;
            _state.CurrentCombat = prevCombat;
            EmitAfterAttack();
        }

        void EmitAfterAttack()
        {
            if (attacker.Zone != ZoneRef.Board || attacker.EntrySerial != attackEntry) return;
            EmitOrEnqueue(vm, new VmEvent
            {
                Kind = CoreEvent.OnAfterAttack, PlayerId = attacker.PlayerId,
                Subject = EntityRef.From(attacker), Object = attackTarget,
            });
        }
    }

    /// <summary>战斗第 4～12 步：能力溢出伤害 → 伤害交换 → Bane 判死 → 谢幕曲。</summary>
    private void ResolveCombatBody(RuntimeEntity attacker, RuntimeEntity defender, CardVm vm,
                                   bool isFollowerTarget, bool overflowPaid = false)
    {
        if (attacker == null) return;

        // 第 2～3 步的能力可能已经把某一方带走，主体结算前必须重新确认。
        if (attacker.Zone != ZoneRef.Board) { _state.ProcessStateBasedActions(); return; }

        // 超进化溢出已由破坏瞬间唯一结算（180 号文档 A1），此处不再判、不再扣。

        // 5/6. 双方因【攻撃時】/【交戦時】诱发的效果
        vm?.StepUntilBlocked();

        if (attacker.Zone != ZoneRef.Board) { _state.ProcessStateBasedActions(); return; }

        int atk = CombatDamage(attacker);
        bool defenderHasBane = isFollowerTarget && Has(defender, "bane");
        bool attackerHasBane = Has(attacker, "bane");
        bool exchangedWithFollower = false;
        int attackDamage = 0;
        int retaliation = defender.Zone == ZoneRef.Board ? CombatDamage(defender) : 0;
        int retaliationDamage = 0;
        EntityRef? visualAttacker = null, visualDefender = null;
        // Presentation fences are log-only, never emitted to the VM and never
        // read by combat resolution. Capture the same pre-exchange public refs
        // before any damage/departure to keep exact visual participant IDs.
        void VisualFence(string name,int first,int second)
        {
            if(visualAttacker==null||visualDefender==null)return;
            _state.EventLog.Add(new VmEvent{Kind=CoreEvent.OnCounterChange,CounterName=name,
                PlayerId=attacker.PlayerId,Subject=visualAttacker,Object=visualDefender,
                Amount=first,SecondaryAmount=second});
        }

        // 仅供战斗画面在攻击时/交战时效果之后播放冲撞。跳过推演分支，不进入触发队列。
        if (_state.CaptureBattleLogs && defender.Zone is ZoneRef.Leader or ZoneRef.Board)
        {
            visualAttacker=EntityRef.From(attacker);
            visualDefender=EntityRef.From(defender);
            VisualFence("combat_clash",atk,retaliation);
        }

        // 7. 攻击方造成伤害
        if (defender.Zone == ZoneRef.Leader)
        {
            // 必须标成 Combat：否则主战者的「不受战斗伤害 / 战斗减伤 / 上限」
            // 对随从平 A 完全失效，反而被「不受能力伤害」莫名挡住。
            int dealt = ApplyDamage(defender, atk, attacker.PlayerId, vm,
                                    Ast.DamageSourceMask.Combat, attacker);
            attackDamage = dealt;
            ApplyDrain(attacker, dealt, vm);
            VisualFence("combat_exchange_end",attackDamage,retaliationDamage);
        }
        else if (defender.Zone == ZoneRef.Board)
        {
            exchangedWithFollower = true;
            // 双方在交换伤害前取值，避免本次受伤先降低了反击伤害。
            // The pre-exchange value above is reused unchanged by the actual rule.
            // 8. 被攻击方反击
            int dealtToDefender = ApplyDamage(defender, atk, attacker.PlayerId, vm,
                                               Ast.DamageSourceMask.Combat, attacker, out bool blockedByBarrier);
            attackDamage = dealtToDefender;
            ApplyDrain(attacker, dealtToDefender, vm);
            int dealtToAttacker = ApplyDamage(attacker, retaliation, defender.PlayerId, vm,
                                               Ast.DamageSourceMask.Combat, defender, out bool blockedAttackerByBarrier);
            retaliationDamage=dealtToAttacker;
            VisualFence("combat_exchange_end",attackDamage,retaliationDamage);
            // 【虹吸 Drain】只在「主动发动攻击造成伤害」时回血。
            // 被攻击方的反击不触发它自己的 Drain（官方定义）。
            // 之前这里也调了 ApplyDrain(defender, ...)，
            // 于是带 Drain 的随从被打时也会回血。

            // 9. 双方体力 <= 0 的破坏；毁灭（Bane）交战即直接破坏（即使对方有屏障也一样破坏）。
            if (attackerHasBane && defender.Zone == ZoneRef.Board)
                _state.DestroyEntity(defender, byRule: false, bySuperEvolved: attacker.IsSuperEvolved);
            if (defenderHasBane && attacker.Zone == ZoneRef.Board)
                _state.DestroyEntity(attacker, byRule: false, bySuperEvolved: false);
        }

        _state.ProcessStateBasedActions(attacker != null && attacker.IsSuperEvolved);
        VisualFence("combat_presentation_end",attackDamage,retaliationDamage);

        if (attackDamage > 0)
            EmitOrEnqueue(vm, new VmEvent { Kind = CoreEvent.OnAttackDamage,
                Subject = EntityRef.From(attacker), Object = EntityRef.From(defender), Amount = attackDamage });
        if (exchangedWithFollower && attacker.Zone == ZoneRef.Board && defender.Zone == ZoneRef.Cemetery)
            EmitOrEnqueue(vm, new VmEvent { Kind = CoreEvent.OnAttackDestroy,
                Subject = EntityRef.From(attacker), Object = EntityRef.From(defender) });

        // 10. 超进化溢出 1 点（交战破坏对方随从时）——
        // 同样已由破坏瞬间唯一结算（180 号文档 A1），这里不再重复扣。

        // 11/12. 被破坏随从的谢幕曲等诱发效果
        // 顺序铁律（R-3.2 第 11/12 步）：
        //   先结算攻击方（当前回合玩家）在第 9 步入列的谢幕曲，
        //   再结算被攻击方（非当前回合玩家）的同类能力。
        // 既然队列已按「主客场 + 旧→新」排序，这里只需在
        // 每个待机能力结算前确保它仍在正确的主客场序上。
        vm?.StepUntilBlocked();
        _state.ProcessStateBasedActions(attacker != null && attacker.IsSuperEvolved);

        // 两轮收尾：第一轮解决破坏时新产生的待机能力，
        // 第二轮解决那些能力再次引发的破坏（例如谢幕曲再造成伤害）。
        // 不做无限循环：最多两轮，避免互相触发无休止。
        vm?.StepUntilBlocked();
        _state.ProcessStateBasedActions(attacker != null && attacker.IsSuperEvolved);
    }

    /// <summary>
    /// 统一伤害管线：超进化免伤 -> 易伤 -> 伤害上限 -> 屏障 -> 扣血 -> OnDamaged。
    /// </summary>
    /// <summary>统一伤害管线。返回本次**实际扣减**的生命值（被屏障抵消时为 0）。</summary>
    /// <summary>
    /// 事件出口：优先走 _state.EmitEvent（同时写入 EventLog 并转发给 VM）。
    ///
    /// 早先这里全是 vm?.EnqueueEvent —— 绕过了 EventLog，
    /// 前端读不到任何战斗事件，所以「伤害飘字、攻击冲撞、
    /// 吸血回复」全部是空气。
    /// </summary>
    private void EmitOrEnqueue(CardVm vm, VmEvent ev)
    {
        if (ev == null) return;
        if (_state.TriggerSink != null || vm == null) _state.EmitEvent(ev);
        else { _state.EventLog.Add(ev); vm.EnqueueEvent(ev); }
    }

    private int CombatDamage(RuntimeEntity unit)
        => Has(unit, "combat_damage_by_life") ? unit.Life : unit.Attack;

    public int ApplyDamage(RuntimeEntity target, int amount, int sourcePlayerId,
                           CardVm vm = null,
                           DamageSourceMask source = DamageSourceMask.Ability,
                           RuntimeEntity sourceEntity = null,
                           bool knockedBackBySuperEvolve = false)
        => ApplyDamage(target, amount, sourcePlayerId, vm, source, sourceEntity, out _, knockedBackBySuperEvolve);

    public int ApplyDamage(RuntimeEntity target, int amount, int sourcePlayerId,
                           CardVm vm,
                           DamageSourceMask source,
                           RuntimeEntity sourceEntity,
                           out bool blockedByBarrier,
                           bool knockedBackBySuperEvolve = false)
    {
        blockedByBarrier = false;
        bool resolveZero = _state.Rules.ResolveZeroDamageEvents;
        if (target == null || amount < 0) return 0;

        if (target.Zone == ZoneRef.Leader && Has(target, "redirect_damage_to_enemy_leader"))
        {
            // 每次伤害最多改向一次，避免双方同时拥有改向能力时来回跳转。
            target = _state.Players[1 - target.PlayerId].Leader ?? target;
        }

        // 屏障最优先结算：只要受到一次伤害判定（即使伤害为 0、或处于超进化己方回合免伤、或被减伤归零），
        // 屏障都会被消耗并把该次伤害归零（仍不发 OnDamaged，避免误触发「受到伤害时」能力）。
        var barrierKey = _schema.Keyword("barrier");
        if (_state.HasEffectiveKeyword(target, barrierKey))
        {
            target.Keywords.Remove(barrierKey);
            _state.ConsumeGrantedKeyword(target, barrierKey);
            _state.RemoveTemporaryKeywordGrants(target, barrierKey);
            blockedByBarrier = true;
            EmitOrEnqueue(vm, new VmEvent
            {
                Kind = CoreEvent.OnKeywordModified,
                Subject = EntityRef.From(target),
                PlayerId = target.PlayerId,
                CounterName = "barrier",
                Amount = -1,
            });
            return 0;
        }

        if (amount == 0 && !resolveZero) return 0;

        if (target.IsSuperEvolved && _state.ActivePlayer == target.PlayerId) return 0;

        // ---- 绝对免疫：按伤害来源精确拦截 ----
        //
        // 「不受任何伤害」永远生效；
        // 「不受战斗伤害」「不受能力伤害」只拦对应来源。
        // immune_effects 蕴含免疫能力伤害，但战斗伤害照常。
        var kwImmuneAll = _schema.Keyword("immune_damage");
        var kwImmuneCombat = _schema.Keyword("immune_combat_damage");
        var kwImmuneAbility = _schema.Keyword("immune_ability_damage");
        var kwImmuneEffects = _schema.Keyword("immune_effects");
        var kwImmuneEffectsXS = _schema.Keyword("immune_effects_except_stats");

        if (_state.HasEffectiveKeyword(target, kwImmuneAll)) return 0;
        if ((source & DamageSourceMask.Combat) != 0
            && _state.HasEffectiveKeyword(target, kwImmuneCombat)) return 0;
        if ((source & DamageSourceMask.Ability) != 0
            && (_state.HasEffectiveKeyword(target, kwImmuneAbility)
                || _state.HasEffectiveKeyword(target, kwImmuneEffects)
                || _state.HasEffectiveKeyword(target, kwImmuneEffectsXS))) return 0;

        // ---- 动态伤害修正：严格按 76-c 4.2 的两阶段顺序 ----
        //
        // 第 2 步：先汇总**全部增减**（造成侧 + 受到侧 + 易伤）。
        // 第 3 步：再汇总**全部上限**（造成侧 + 受到侧 + damage_cap）。
        //
        // 早先把易伤加在 ApplyTakenModifiers（内部已含 TakenCap）之后，
        // 于是 +1 易伤能突破「受到伤害上限」；而且基础伤害被减伤扣到 0 时
        // 提前 return 0，把易伤整个吞掉（179 号文档 P1-11）。
        amount = _state.ApplyDealtDelta(sourcePlayerId, sourceEntity, amount, source);
        amount = _state.ApplyTakenDelta(target, amount, source);

        var bonusKey = _schema.Keyword("damage_taken_bonus");
        if (target.KeywordValues.TryGetValue(bonusKey, out var bonus)) amount += bonus;
        if (amount <= 0 && !resolveZero) return 0;
        amount = Math.Max(0, amount);
        // 记录上限截断前的伤害量（供疫病假面等「免伤并按原伤害减倒数」能力通过 event_secondary_amount 读取）。
        int preCapAmount = amount;

        amount = _state.ApplyDealtCap(sourcePlayerId, sourceEntity, amount, source);
        amount = _state.ApplyTakenCap(target, amount, source);

        var capKey = _schema.Keyword("damage_cap");
        if (target.KeywordValues.TryGetValue(capKey, out var cap)) amount = Math.Min(amount, cap);
        if (amount <= 0 && !resolveZero) return 0;
        amount = Math.Max(0, amount);

        if (target.Life > 0 && target.Life - amount <= 0)
            target.LifeBeforeDestruction = target.Life;
        target.Life -= amount;

        // 主战者血量归零当场锁死：之后效果链里的回血不能再把它奶回来
        // （174 号文档 BUG5；锁存必须写在真正的扣血点）。
        if (target.Zone == ZoneRef.Leader && target.Life <= 0)
            _state.Players[target.PlayerId].LostByLifeOut = true;

        if (target.Zone == ZoneRef.Leader && amount > 0)
        {
            var received = _schema.Counter("leader_damage_this_turn");
            _state.WriteCounter(target.PlayerId, received,
                _state.ReadCounter(target.PlayerId, received) + amount);
        }

        // 本回合造成的伤害累加：StatKey.DamageDealtThisTurn 读的就是它。
        // 漏了这行，该属性恒为 0（175 号第二部分 4-1）。
        if (sourcePlayerId is 0 or 1 && amount > 0)
        {
            var dmgKey = _schema.Counter("damage_dealt_this_turn");
            _state.WriteCounter(sourcePlayerId, dmgKey,
                _state.ReadCounter(sourcePlayerId, dmgKey) + amount);
        }

        // 狂乱（Wrath）：**自己回合内**我方主战者每受到一次伤害就 +1。
        //
        // 两个前提缺一不可（《影之诗WB完全攻略》12.4 与 76-c 4.2.5）：
        //   1. target 必须是主战者（随从受伤不计）；
        //   2. 必须发生在**该主战者自己的回合** —— 对手回合挨打不加狂乱。
        // 早先只判了 1，任何回合受伤都 +1，狂乱会提前 2~3 回合达成。
        if (target.Zone == ZoneRef.Leader && _state.ActivePlayer == target.PlayerId)
        {
            var wrathKey = _schema.Counter("wrath");
            _state.WriteCounter(target.PlayerId, wrathKey,
                _state.ReadCounter(target.PlayerId, wrathKey) + 1);
            if (amount > 0)
            {
                var turnDmgKey = _schema.Counter("leader_damaged_this_turn");
                _state.WriteCounter(target.PlayerId, turnDmgKey,
                    _state.ReadCounter(target.PlayerId, turnDmgKey) + 1);
            }
        }

        // 同上：入队由 vm 通道走，日志由 BattleState.ApplyDamage 补。
        // 两边都发会让「当受到伤害时」触发两次（实测 hand+2 而不是 +1）。
        EmitOrEnqueue(vm, new VmEvent
        {
            Kind = CoreEvent.OnDamaged,
            Subject = EntityRef.From(target),
            Amount = amount,
            SecondaryAmount = preCapAmount,
            VisualAbilityDamage = source == DamageSourceMask.None ? null : (source & DamageSourceMask.Combat) == 0,
            KnockedBackBySuperEvolve = knockedBackBySuperEvolve,
        });
        return amount;
    }

    /// <summary>
    /// 虹吸(Drain)：通过攻击造成伤害时，主战者回复等量生命。
    /// 官方术语表原文：通过攻击造成伤害时，将回复主战者与该伤害等量的生命值。
    /// </summary>
    private void ApplyDrain(RuntimeEntity source, int amount, CardVm vm)
    {
        if (!Has(source, "drain") || amount <= 0) return;
        var leader = _state.Players[source.PlayerId].Leader;
        // 已阵亡的主战者不能再被虹吸奶回来（174 号文档 BUG5）。
        if (leader == null || leader.Life <= 0 || _state.Players[source.PlayerId].LostByLifeOut) return;
        int healed = Healing.Apply(_state, leader, amount);
        if (healed > 0)
        {
            EmitOrEnqueue(vm, new VmEvent { Kind = CoreEvent.OnHealed, Subject = EntityRef.From(leader), Amount = healed });
            EmitOrEnqueue(vm, new VmEvent { Kind = CoreEvent.OnHealGroup, Subject = EntityRef.From(leader), PlayerId = source.PlayerId, Amount = healed });
        }
    }
}
