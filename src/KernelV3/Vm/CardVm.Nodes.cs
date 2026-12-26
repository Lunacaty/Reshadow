using System;
using System.Collections.Generic;
using System.Linq;
using ShadowverseFan.KernelV3.Ast;
using ShadowverseFan.KernelV3.Core;

namespace ShadowverseFan.KernelV3.Vm;

// ============================================================================
// 原子节点执行器
//
// 每个节点的执行分两种结局：
//   · 立即完成 → 返回 false，主循环推进 Ip
//   · 需要玩家选 → 返回 true，主循环挂起；玩家选完后 Ip 不动，节点重跑
//
// 「重跑」之所以安全，是因为 Choose 型节点在挂起前不产生任何副作用 ——
// 它只是解析出候选列表然后返回 true。
// ============================================================================

public sealed partial class CardVm
{
    /// <summary>
    /// 登记「本实体受到了来自 scope.Source 这条能力的某次影响」。
    ///
    /// 只写进 EffectHistory 供左上角弹窗溯源，不参与任何规则判定。
    /// 同一来源卡的同一段能力对同一目标重复命中时只保留最早一条，
    /// 避免「每回合 +2/+2」把列表刷成几百条。
    /// </summary>
    private void RecordEffect(RuntimeEntity target, VmScope scope, string tag)
    {
        if (target == null || scope?.Source == null) return;

        var srcSnap = scope.Source.Value.Snapshot;
        var srcDef = srcSnap?.Def ?? (_world as Battle.BattleState)?.CardDefOf(srcSnap?.CardId ?? 0);
        if (srcDef == null) return;

        foreach (var old in target.EffectHistory)
            if (ReferenceEquals(old.SourceCard, srcDef)
                && ReferenceEquals(old.SourceAbility, scope.SourceAbility))
                return;

        target.EffectHistory.Add(new AppliedEffectRecord
        {
            SourceCard = srcDef,
            SourceAbility = scope.SourceAbility,
            Tag = tag ?? "",
        });
    }

    /// <summary>执行一个原子节点。返回 true 表示已挂起等输入。</summary>
    private bool ExecNode(EffectNode node, VmFrame frame)
    {
        var scope = frame.Scope;

        switch (node)
        {
            case RevealCardNode n: return DoReveal(n, scope);
            case DamageModifierNode n: return DoDamageModifier(n, frame);
            case SelectTargetNode n: return DoSelect(n, frame);
            case DealDamageNode n: return DoDamage(n, frame);
            case RestoreLifeNode n: return DoRestore(n, frame);
            case AdjustLifeNode n: return DoAdjustLife(n, frame);
            case ResetAttackNode n:
            {
                bool r = DoResetAttack(n, frame);
                if (!r)
                    _world.EmitEvent(new VmEvent
                    {
                        Kind = CoreEvent.OnCounterChange, Subject = scope.Source,
                        CounterName = "reset_attack", Amount = 1, PlayerId = scope.Controller,
                    });
                return r;
            }
            case ModifyStatsNode n: return DoModifyStats(n, frame);
            case ModifyCostNode n:
            {
                bool r = DoModifyCost(n, frame);
                if (!r)
                    _world.EmitEvent(new VmEvent
                    {
                        Kind = CoreEvent.OnCounterChange, Subject = scope.Source,
                        CounterName = "cost_mod", Amount = n.Op == CostModOp.Add ? _eval.EvalNum(n.Value, scope) : -1,
                        PlayerId = scope.Controller,
                    });
                return r;
            }
            case ModifyKeywordNode n: return DoModifyKeyword(n, frame);
            case ModifyCounterNode n: return DoModifyCounter(n, frame);
            case MoveZoneNode n: return DoMoveZone(n, frame);
            case SpawnCardNode n: return DoSpawn(n, scope);
            case ReplaceDeckNode n:
            {
                bool r = DoReplaceDeck(n, scope);
                _world.EmitEvent(new VmEvent
                {
                    Kind = CoreEvent.OnCounterChange, Subject = scope.Source,
                    CounterName = "replace_deck", Amount = 1, PlayerId = scope.Controller,
                });
                return r;
            }
            case EvolveNode n: return DoEvolve(n, frame);
            case TransformNode n: return DoTransform(n, frame);
            case MarkVictoryCardNode n: return DoMarkVictoryCard(n, scope);
            case GrantExtraTurnNode n:
            {
                int tp = scope.ResolvePlayer(n.Owner);
                int cnt = _eval.EvalNum(n.Count, scope);
                _world.GrantExtraTurns(tp, cnt);
                if (cnt > 0)
                    _world.EmitEvent(new VmEvent
                    {
                        Kind = CoreEvent.OnCounterChange,
                        Subject = scope.Source,
                        CounterName = "extra_turn",
                        Amount = cnt,
                        PlayerId = tp,
                    });
                return false;
            }
            case WinMatchNode n:
            {
                int wp = scope.ResolvePlayer(n.Owner);
                _world.EmitEvent(new VmEvent
                {
                    Kind = CoreEvent.OnCounterChange, Subject = scope.Source,
                    CounterName = "special_win", Amount = 1, PlayerId = wp,
                });
                _world.WinMatch(wp);
                return false;
            }
            case MergeBoardNode n: return DoMergeBoard(n, frame);
            case BurialRiteNode n: return DoBurialRite(n, frame);
            case MountPilotNode n: return DoMountPilot(n, frame);
            case ChangeAffiliationNode n: return DoChangeAffiliation(n, frame);
            case LoseThisAbilityNode: return DoLoseThisAbility(scope);
            case CopyTriggeredAbilitiesNode n: return DoCopyTriggeredAbilities(n, frame);
            case DuplicateHandAdditionsNode _: return false;
            case ConditionalNode n: return DoConditional(n, scope);
            case LoopNode n: return DoLoop(n, frame);
            case BranchModeNode n: return DoBranch(n, frame);
            case GrantAbilityNode n: return DoGrant(n, frame);
            case GrantCounterAbilityNode n: return DoGrantCounter(n, scope);
            case InvokeAbilityNode n: return DoInvoke(n, scope, frame);
            case MacroNode n: return DoMacro(n, scope);
            default:
                throw new VmFaultException("未知的动作节点: " + node.GetType().Name);
        }
    }

    /// <summary>
    /// 解析目标，若 Mode == Choose 则挂起等玩家选。
    /// 返回 null 表示已挂起（调用方必须直接 return true，不要执行后续动作）。
    /// </summary>
    private List<RuntimeEntity> ResolveOrBlock(TargetSpec spec, VmScope scope, string slot, VmFrame frame, int exactCount = 0)
    {
        if (spec == null) return new List<RuntimeEntity>();

        var normalized = NormalizeZoneWhere(spec);
        if (normalized.Mode == SelectMode.Choose)
        {
            // 只有「**本条指令**刚被玩家选完」才复用槽位。
            // 用「槽位非空」判断会串槽：同一能力里第二处 Choose 会拿到第一处的选择。
            bool justResolved = frame != null && frame.ResolvedChoiceIp == frame.Ip;
            if (justResolved)
            {
                if (frame != null) frame.ResolvedChoiceIp = -1;
                var chosenBefore = scope.Read(slot);
                if (chosenBefore.Count > 0)
                {
                    var liveChosen = new List<RuntimeEntity>();
                    foreach (var cr in chosenBefore)
                    {
                        var lv = _world.GetLive(cr.EntityId, cr.EntrySerial);
                        if (lv != null) liveChosen.Add(lv);
                    }
                    if (liveChosen.Count > 0) return liveChosen;
                }
                // A preselected target may have gone away after the declaration.
                // The instruction has already resolved; never reopen its menu.
                return new List<RuntimeEntity>();
            }
            // 新一轮选择：清掉上一次留下的同槽位结果。
            scope.Clear(slot);

            var pool = FilterEffectChoiceTargets(_eval.Resolve(normalized, scope), scope.ResolvePlayer(ZoneScope.Self));
            if (pool.Count == 0 || exactCount > pool.Count)
            {
                TakePreselection(frame, ChoiceKind.SelectTarget, onlyTagged: true);
                scope.BindSelection(slot, Array.Empty<EntityRef>(), append: false);
                return new List<RuntimeEntity>();
            }

            int min = 1;
            int max = spec.Count != null ? _eval.EvalNum(spec.Count, scope) : 1;
            if (max <= 0) max = 1;
            if (max > pool.Count) max = pool.Count;
            if (min > max) min = max;
            if (exactCount > 0) min = max = exactCount;

            // 只有一个候选且只选一个：直接确定，不必打扰玩家
            // 有预选答案排队时**不能**走「单候选自动绑定」：
            // 预扫描阶段是按当时的局面问的（可能有多个候选），
            // 这里若自动绑定就跳过了 Block，答案永远不会被消费，
            // 后续节点会拿到错位的答案。
            // 让它照常 Block 一次，由 StepUntilBlocked 用预选答案当场消解。
            bool hasPreCommit = TakePreselection(frame, ChoiceKind.SelectTarget, consume: false) != null;

            if (!scope.PromptForSingleTarget && !hasPreCommit && pool.Count == 1 && max == 1)
            {
                var only = pool[0];
                scope.BindSelection(slot, new[] { EntityRef.From(only) }, append: false);
                return new List<RuntimeEntity> { only };
            }

            Block(new PendingChoice
            {
                Player = scope.Owner,
                Kind = ChoiceKind.SelectTarget,
                Candidates = pool.Select(x => x.EntityId).ToList(),
                MinSelect = min,
                MaxSelect = max,
                Slot = slot,
            });
            return null;   // 已挂起
        }

        return _eval.Resolve(normalized, scope);
    }

    private bool DoMergeBoard(MergeBoardNode node, VmFrame frame)
    {
        var scope = frame.Scope;
        if (frame.ResolvedChoiceIp != frame.Ip) scope.Clear(node.OutSlot);
        if (_world is not Battle.BattleState battle || battle.CardDefOf(node.ResultCardId) == null) return false;
        if (node.UseSelectedMaterials)
        {
            var materials = ResolveOrBlock(node.Partner, scope, TargetSpec.SlotSelected, frame, exactCount: 2);
            if (materials == null) return true;
            var pair = materials.Where(m => m.Zone == ZoneRef.Board && m.PlayerId == scope.Controller).Take(2).ToArray();
            if (pair.Length == 2 && !battle.IsImmuneToEffectFrom(pair[0], scope.Source))
            {
                var merged = battle.MergeBoard(pair[0], pair[1], node.ResultCardId, node.Removal, scope.Source);
                if (merged != null) scope.Bind(node.OutSlot, new[] { merged });
            }
            return false;
        }
        if (scope.Source is not { } sourceRef) return false;
        var source = _world.GetLive(sourceRef.EntityId, sourceRef.EntrySerial);
        if (source?.Zone != ZoneRef.Board) return false;
        var spec = node.Partner?.WithWhere(new NotSameEntityExpr { Of = TargetSpec.Item });
        var partners = ResolveOrBlock(spec, scope, TargetSpec.SlotSelected, frame);
        if (partners == null) return true;
        var partner = partners.FirstOrDefault(p => p.Zone == ZoneRef.Board && p.PlayerId == source.PlayerId);
        var result = battle.MergeBoard(source, partner, node.ResultCardId, node.Removal);
        if (result != null) scope.Bind(node.OutSlot, new[] { result });
        return false;
    }

    private bool DoBurialRite(BurialRiteNode node, VmFrame frame)
    {
        var scope = frame.Scope;
        // 失败同样写入本次结果，覆盖父作用域和实体上残留的旧选择。
        if (frame.ResolvedChoiceIp != frame.Ip) scope.BindRefs(node.OutSlot, Array.Empty<EntityRef>());
        if (_world is not Battle.BattleState battle) return false;
        int count = _eval.EvalNum(node.Count, scope);
        if (!battle.CanBury(scope.Controller, count)) return false;

        var select = TargetSpec.ChooseInZone(ZoneRef.Hand, ZoneScope.Self, count)
            .WithWhere(new HasKindExpr { Kind = CardKind.Follower, Of = TargetSpec.Item });
        const string materialSlot = "burial_material";
        var materials = ResolveOrBlock(select, scope, materialSlot, frame, exactCount: count);
        if (materials == null) return true;
        if (materials.Count == count && battle.BuryFollowers(scope.Controller, materials))
            scope.Bind(node.OutSlot, materials);
        return false;
    }

    private bool DoMountPilot(MountPilotNode node, VmFrame frame)
    {
        var scope = frame.Scope;
        if (_world is not Battle.BattleState battle || scope.Source is not { } sourceRef) return false;
        var vehicle = _world.GetLive(sourceRef.EntityId, sourceRef.EntrySerial);
        if (vehicle?.Zone != ZoneRef.Board || vehicle.IsManeuvering) return false;
        var pilots = ResolveOrBlock(node.Pilot, scope, TargetSpec.SlotSelected, frame);
        if (pilots == null) return true;
        foreach (var pilot in pilots)
            if (battle.MountPilot(vehicle, pilot, node.PreserveState)) break;
        return false;
    }

    private bool DoChangeAffiliation(ChangeAffiliationNode node, VmFrame frame)
    {
        var targets = ResolveOrBlock(node.Target, frame.Scope, TargetSpec.SlotSelected, frame);
        if (targets == null) return true;
        foreach (var target in targets)
        {
            if (_world is Battle.BattleState battle && battle.IsImmuneToEffectFrom(target, frame.Scope.Source)) continue;
            bool changeTraits = !node.FromTrait.IsValid || target.Traits.Remove(node.FromTrait);
            if (!changeTraits && !node.Clan.IsValid) continue;
            if (node.Clan.IsValid) target.ClanOverride = node.Clan;
            if (changeTraits)
            {
                if (node.ReplaceTraits) target.Traits.Clear();
                if (node.Trait.IsValid) target.Traits.Add(node.Trait);
            }
            RecordEffect(target, frame.Scope, "改变职业或兵种");
        }
        return false;
    }

    private bool DoLoseThisAbility(VmScope scope)
    {
        if (scope.SourceAbility != null && scope.Source is { } source)
        {
            var owner = _world.GetLive(source.EntityId, source.EntrySerial);
            // 记的是**稳定身份**（Identity），不是当前实例：
            // 决定化克隆会换掉授予能力的引用，按实例记账会让这条记录在克隆后查不到。
            if (owner != null && owner.LostAbilities.Add(new AbilityInstance(scope.SourceAbility.Identity, scope.SourceAura)))
                RecordEffect(owner, scope, "失去此能力");
        }
        return false;
    }

    private bool DoCopyTriggeredAbilities(CopyTriggeredAbilitiesNode node, VmFrame frame)
    {
        var scope = frame.Scope;
        if (scope.Source is not { } sourceRef) return false;
        var recipient = _world.GetLive(sourceRef.EntityId, sourceRef.EntrySerial);
        if (recipient?.Zone != ZoneRef.Board || (node.Steal && node.Event != CoreEvent.OnDestroy)) return false;
        var recipients = ResolveOrBlock(node.Donor, scope, TargetSpec.SlotSelected, frame);
        if (recipients == null) return true;
        foreach (var donor in recipients)
        {
            if (donor == recipient || donor.IsSilenced || donor.Zone != ZoneRef.Board) continue;
            if (node.Steal && _world is Battle.BattleState battle && battle.IsImmuneToEffectFrom(donor, sourceRef)) continue;
            var copied = SelfTriggeredAbilities(donor, node.Event).ToList();
            if (node.Steal && _world is Battle.BattleState state) state.RemoveLastWords(donor);
            foreach (var ability in copied) _world.GrantAbility(recipient, ability);
            if (copied.Count > 0) RecordEffect(recipient, scope, node.Steal ? "夺取谢幕曲" : "复制触发能力");
        }
        return false;
    }

    private IEnumerable<AbilityDef> SelfTriggeredAbilities(RuntimeEntity entity, CoreEvent moment)
    {
        bool Matches(AbilityDef ability) => ability != null && !entity.IsAbilityLost(ability)
            && (moment == CoreEvent.OnDestroy ? ability.IsOwnLastWords
                : ability.Trigger is { SubjectFilter: null } trigger && trigger.Event == moment);
        if (!entity.IsSilenced && !(moment == CoreEvent.OnDestroy && entity.LastWordsRemoved))
            foreach (var ability in entity.Def?.Abilities ?? Array.Empty<AbilityDef>())
                if (Matches(ability)) yield return ability;
        if (entity.IsSilenced) yield break;
        foreach (var (host, ability) in _world.GrantedAbilities)
            if (host == entity && Matches(ability)) yield return ability;
    }

    // ---------- 选择 ----------

    /// <summary>公开一张牌：只标记可见性，不改数值与区域。</summary>
    /// <summary>
    /// 主动能力里的伤害修正：把这条规则包装成一个挂在目标身上的
    /// PassiveAura 授予能力，由 QueryDamageModifiers 统一扫描。
    ///
    /// 这样「入场曲：直到对手回合结束，使 1 个友方随从受到的伤害 -2」
    /// 与「当本卡在场时，我方主战者受到的伤害 -2」走同一条求值路径，
    /// 不需要在伤害管线里为两种来源各写一遍。
    /// </summary>
    private bool DoDamageModifier(DamageModifierNode n, VmFrame frame)
    {
        var scope = frame.Scope;
        var targets = ResolveOrBlock(NormalizeZoneWhere(n.Target), scope, TargetSpec.SlotSelected, frame);
        if (targets == null) return true;   // 已挂起等玩家选

        foreach (var t in targets)
        {
            RecordEffect(t, scope, n.Kind + " " + n.Amount?.Op);
            var auraAb = new AbilityDef
            {
                DamageChargesRemaining = n.Charges,
                Trigger = new TriggerSpec { Event = CoreEvent.PassiveAura },
                Condition = BoolExpr.True,
                Body = new EffectNode[]
                {
                    new DamageModifierNode
                    {
                        Target = TargetSpec.Self,
                        Kind = n.Kind,
                        SourceMask = n.SourceMask,
                        Amount = n.Amount,
                        MaxIncoming = n.MaxIncoming,
                        Charges = n.Charges,
                        IsReduction = n.IsReduction,
                        Duration = n.Duration,
                    },
                },
            };
            // 必须带上施法者：否则「直到敌方回合结束伤害 -2」贴到敌方单位后，
            // UntilEndOfOpponentTurn 会按目标自己的回合算，我方回合结束就被消掉（175 号第二部分 3-1）。
            _world.GrantAbility(t, auraAb, n.Duration, scope.Controller);
        }
        return false;
    }

    private bool DoReveal(RevealCardNode n, VmScope scope)
    {
        foreach (var t in _eval.Resolve(NormalizeZoneWhere(n.Target), scope))
        {
            t.IsRevealed = true;
            // 公开手牌：UI 据此在手牌区播提示光。
            _world.EmitEvent(new VmEvent
            {
                Kind = CoreEvent.OnCardRevealed,
                Subject = EntityRef.From(t),
                PlayerId = t.PlayerId,
            });
        }
        return false;
    }

    /// <summary>
    /// 从卡包 PyAST 读进来的「区域目标」过滤条件，主语必须落在被筛的 $item 上。
    /// 打印器把 &lt;Follower&gt; / other 提权成区域修饰词，解析端用 DefaultSubject
    /// 还原 Where 时以 $self 为默认主语；执行端若照单全收，
    /// 「opponent:board&lt;Follower&gt;」会被解释成「本卡自己是随从」而恒假，
    /// 候选池静默变空。英文编译器在 TargetParser 里写的正是 $item，
    /// 这里在**执行时归一化**，只改本次解析所用的 spec，不写回 AST、不改卡面文本。
    /// </summary>
    internal static Ast.TargetSpec NormalizeZoneWhere(Ast.TargetSpec spec)
    {
        // Zone 与 CardId 都要归一化：`card:#10931110@self:board other history=...`
        // 的 SourceKind 是 CardId，漏掉它整段补丁失效（174 号文档 BUG1 第二重断链）。
        if (spec == null || (spec.SourceKind != Ast.TargetSourceKind.Zone
                          && spec.SourceKind != Ast.TargetSourceKind.CardId)) return spec;
        var w = NormalizeWhereForItem(spec.Where);
        if (ReferenceEquals(w, spec.Where)) return spec;
        return new Ast.TargetSpec
        {
            SourceKind = spec.SourceKind, Owner = spec.Owner, Zone = spec.Zone,
            Slot = spec.Slot, CardId = spec.CardId, CardName = spec.CardName,
            Where = w, Sort = spec.Sort, SortDescending = spec.SortDescending,
            TopN = spec.TopN, DistinctByName = spec.DistinctByName,
            DuplicatesOnly = spec.DuplicatesOnly, Mode = spec.Mode, Count = spec.Count,
            History = spec.History, IncludeLeader = spec.IncludeLeader,
            OmittedFields = spec.OmittedFields,
        };
    }

    /// <summary>
    /// 把 Where 树里「隐式指向本卡」的主语改写成候选实体 $item。
    ///
    /// 过滤语境下候选池里的每个实体都被绑成 $item，但 HasTrait / HasKeyword /
    /// HasState / HasClan / CompareExpr(prop:…) 的 Of 默认是 null 或 $self ——
    /// 求值时于是去读**施法者自己**的属性：
    ///   · Reanimate (2) 的 BaseCost &lt;= 2 读到 5 费施法者，恒假，什么都召不出来
    ///   · 护符/纹章监听「友方随从进场」时检查护符自己是不是随从，恒假，
    ///     全游戏所有护符和纹章的随从监听触发器 100% 哑火
    /// （179 号文档 P0-1）
    ///
    /// 只改「隐式自身」（null 或 $self）。显式写了别的锚点（$trigger / @opp）
    /// 一律保留；HasCardNameExpr 的 $self 表示「与本卡同名」，是另一种语义，不动。
    /// </summary>
    internal static Ast.BoolExpr NormalizeWhereForItem(Ast.BoolExpr w)
    {
        if (w == null || w is Ast.ConstBoolExpr) return w;

        static bool IsImplicitSelf(Ast.TargetSpec of)
            => of == null
               || (of.SourceKind == Ast.TargetSourceKind.Slot && of.Slot == Ast.TargetSpec.SlotSelf);

        switch (w)
        {
            case Ast.AndExpr and:
            {
                bool changed = false;
                var items = new List<Ast.BoolExpr>(and.Items.Count);
                foreach (var it in and.Items)
                {
                    var n = NormalizeWhereForItem(it);
                    changed |= !ReferenceEquals(n, it);
                    items.Add(n);
                }
                return changed ? new Ast.AndExpr(items) : w;
            }
            case Ast.OrExpr or:
            {
                bool changed = false;
                var items = new List<Ast.BoolExpr>(or.Items.Count);
                foreach (var it in or.Items)
                {
                    var n = NormalizeWhereForItem(it);
                    changed |= !ReferenceEquals(n, it);
                    items.Add(n);
                }
                return changed ? new Ast.OrExpr(items) : w;
            }
            case Ast.NotExpr not:
            {
                var inner = NormalizeWhereForItem(not.Inner);
                return ReferenceEquals(inner, not.Inner) ? w : new Ast.NotExpr(inner);
            }
            case Ast.CompareExpr cmp:
            {
                // 左侧是「候选实体的某属性」，右侧通常是与本卡/主战者比较，
                // 所以只归一化左侧（179 号文档的原始设计如此）。
                var left = NormalizeNumForItem(cmp.Left);
                return ReferenceEquals(left, cmp.Left)
                    ? w
                    : new Ast.CompareExpr { Left = left, Op = cmp.Op, Right = cmp.Right };
            }
            case Ast.HasKindExpr hk when IsImplicitSelf(hk.Of):
                return new Ast.HasKindExpr { Kind = hk.Kind, Of = Ast.TargetSpec.Item };
            case Ast.HasTraitExpr ht when IsImplicitSelf(ht.Of):
                return new Ast.HasTraitExpr { Trait = ht.Trait, Of = Ast.TargetSpec.Item };
            case Ast.HasKeywordExpr hkw when IsImplicitSelf(hkw.Of):
                return new Ast.HasKeywordExpr { Keyword = hkw.Keyword, Of = Ast.TargetSpec.Item };
            case Ast.HasStateExpr hs when IsImplicitSelf(hs.Of):
                return new Ast.HasStateExpr { State = hs.State, Of = Ast.TargetSpec.Item };
            case Ast.HasClanExpr hc when IsImplicitSelf(hc.Of):
                return new Ast.HasClanExpr
                {
                    Clan = hc.Clan, Clans = hc.Clans, IsSelfClan = hc.IsSelfClan,
                    Of = Ast.TargetSpec.Item,
                };
            case Ast.NotSameEntityExpr ns when IsImplicitSelf(ns.Of):
                return new Ast.NotSameEntityExpr
                {
                    ExcludeSlot = ns.ExcludeSlot, Of = Ast.TargetSpec.Item,
                };
            case Ast.SameEntityExpr same when IsImplicitSelf(same.Of):
                return new Ast.SameEntityExpr { Slot = same.Slot, Of = Ast.TargetSpec.Item };
            case Ast.SharesTraitExpr st when IsImplicitSelf(st.Of):
                return new Ast.SharesTraitExpr
                {
                    Reference = st.Reference, Of = Ast.TargetSpec.Item,
                };
            default:
                return w;
        }
    }

    /// <summary>Where 树里数值子表达式的同伴重写：prop:… 的隐式自身 → $item。</summary>
    internal static Ast.NumExpr NormalizeNumForItem(Ast.NumExpr n)
    {
        if (n == null) return null;
        static bool IsImplicitSelf(Ast.TargetSpec of)
            => of == null
               || (of.SourceKind == Ast.TargetSourceKind.Slot && of.Slot == Ast.TargetSpec.SlotSelf);

        if (n.Op == Ast.NumOp.Property && IsImplicitSelf(n.Of))
            return Ast.NumExpr.Prop(n.Stat, Ast.TargetSpec.Item);

        if (n.Op == Ast.NumOp.Arith && n.Args != null && n.Args.Count > 0)
        {
            bool changed = false;
            var args = new List<Ast.NumExpr>(n.Args.Count);
            foreach (var a in n.Args)
            {
                var na = NormalizeNumForItem(a);
                changed |= !ReferenceEquals(na, a);
                args.Add(na);
            }
            return changed
                ? new Ast.NumExpr { Op = n.Op, Arith = n.Arith, Args = args, Of = n.Of, Stat = n.Stat }
                : n;
        }
        return n;
    }

    private bool DoSelect(SelectTargetNode n, VmFrame frame)
    {
        // 只有「**本条指令**刚被玩家选完」才放行。
        // 用「槽位非空」判断会串槽：同一能力里第二句 Select 看到第一句留下的
        // $selected 非空，就跳过玩家选择，把第二个效果打在第一个目标上。
        if (frame.ResolvedChoiceIp == frame.Ip)
        {
            frame.ResolvedChoiceIp = -1;
            return false;
        }
        // AppendToSlot 时不清空："Select an allied and enemy follower" 需要连选两次，
        // 第二次必须累加到第一次的结果上，否则只剩最后一个目标。
        if (!n.AppendToSlot) frame.Scope.Clear(n.OutSlot);

        var candidates = _eval.Resolve(NormalizeZoneWhere(n.Target), frame.Scope);

        if (n.Target.Mode == SelectMode.Choose)
            candidates = FilterEffectChoiceTargets(candidates, frame.Scope.ResolvePlayer(ZoneScope.Self));

        if (candidates.Count == 0)
        {
            if (n.Target.Mode == SelectMode.Choose)
                TakePreselection(frame, ChoiceKind.SelectTarget, onlyTagged: true);
            frame.Scope.BindSelection(n.OutSlot, Array.Empty<EntityRef>(), n.AppendToSlot);
            return false;
        }

        if (n.Target.Mode == SelectMode.Choose)
        {
            int min = 1;
            int max = n.Target.Count != null ? _eval.EvalNum(n.Target.Count, frame.Scope) : 1;
            if (max <= 0) max = candidates.Count;
            // 候选不足时必须钳制，否则 PendingChoice 会要求选 3 个而只有 2 个可选。
            if (max > candidates.Count) max = candidates.Count;
            return Block(new PendingChoice
            {
                Player = frame.Scope.Owner,
                Kind = ChoiceKind.SelectTarget,
                Candidates = candidates.Select(c => c.EntityId).ToList(),
                MinSelect = min,
                MaxSelect = max,
                Slot = n.OutSlot,
                Prompt = "请选择目标",
            });
        }

        // 双写：$choose{K} 单独记本次，$selected 按 AppendToSlot 决定覆盖还是追加。
        frame.Scope.BindSelection(n.OutSlot, candidates.Select(EntityRef.From), n.AppendToSlot);
        return false;
    }

    private List<RuntimeEntity> FilterEffectChoiceTargets(List<RuntimeEntity> candidates, int controller)
    {
        if (_world is Battle.BattleState battle) return battle.FilterEffectChoiceTargets(candidates, controller);
        var ambush = _world.Schema.Keyword("ambush");
        var aura = _world.Schema.Keyword("aura");
        return candidates.Where(e => e.Zone != ZoneRef.Board || e.PlayerId == controller
            || (!_world.HasEffectiveKeyword(e, ambush) && !_world.HasEffectiveKeyword(e, aura))).ToList();
    }

    // ---------- 伤害 / 恢复 ----------

    private bool DoDamage(DealDamageNode n, VmFrame frame)
    {
        var scope = frame.Scope;
        var targets = ResolveOrBlock(NormalizeZoneWhere(n.Target), frame.Scope, TargetSpec.SlotSelected, frame);
        if (targets == null) return true;   // 已挂起
        if (targets.Count == 0) return false;
        if (n.OrderedAmounts is { } amounts)
        {
            int count = Math.Min(targets.Count, amounts.Count);
            for (int i = 0; i < count; i++) ApplyDamage(targets[i], amounts[i], n.IsAbility, scope);
            return false;
        }
        int total = _eval.EvalNum(n.Amount, scope);

        // -1 是编译期的「原文省略了数值」哨兵（"Deal damage to X instead"）。
        // 正常情况下 InsteadWeaver.ApplyLens 已经把它换成前一句的伤害量；
        // 未替换的哨兵跳过伤害结算，避免在支持零点伤害的规则中产生误触发。
        if (total < 0) return false;

        if (n.IsSplit && targets.Count > 0)
        {
            // 分伤按进场顺序依次分配 min(剩余伤害, 目标当前生命)，直到伤害分完
            // （76-c 第 5 章第 12 条）。
            // 之前用整除平均分：7 点分给 2 个 5 血随从只掉 6 点，
            // 分给 8 个随从则每份 0 点 —— 伤害凭空蒸发。
            // 主战者不是「有生命的随从」，直接吃下全部剩余伤害；
            // 屏障随从照样按分配额度扣减 —— 抵消的是伤害，不是分配。
            int remaining = total;
            foreach (var t in targets)
            {
                if (remaining <= 0) break;
                int share = t.Zone == ZoneRef.Board ? Math.Min(remaining, Math.Max(0, t.Life)) : remaining;
                if (share <= 0) continue;
                remaining -= share;
                ApplyDamage(t, share, n.IsAbility, scope);
            }
        }
        else
        {
            foreach (var t in targets) ApplyDamage(t, total, n.IsAbility, scope);
        }
        // 注意：不写 $selected —— 槽位只能由 SelectTargetNode / SpawnCardNode 显式写入。
        // 否则 `Select X, deal 4 to it, boost self, banish it` 的最后一个 it 会指向 self。
        return false;
    }

    /// <summary>
    /// 能力造成的伤害，必须走世界的统一管线（屏障 / 超进化免伤 / 伤害上限）。
    /// </summary>
    private void ApplyDamage(RuntimeEntity t, int amount, bool isAbility, VmScope scope = null)
    {
        var rules = (_world as Battle.BattleState)?.Rules ?? _world.Schema.Rules;
        bool hasBarrier = t != null && (_world is Battle.BattleState bsB
            ? bsB.HasEffectiveKeyword(t, _world.Schema.Keyword("barrier"))
            : t.Keywords.Contains(_world.Schema.Keyword("barrier")));
        if (amount < 0 || (amount == 0 && !rules.ResolveZeroDamageEvents && !hasBarrier)) return;

        // 潜行（Ambush）铁律：造成伤害的那个随从立即失去潜行。
        // 攻击宣言时已在 ExecuteCombat 里处理；这里补「能力造成伤害」的情形。
        var ambushKw = _world.Schema.Keyword("ambush");
        RuntimeEntity self = null;
        if (scope?.Source != null)
        {
            self = _world.GetLive(scope.Source.Value.EntityId, scope.Source.Value.EntrySerial);
            if (self != null && self.Keywords.Contains(ambushKw)) self.Keywords.Remove(ambushKw);
        }

        // 伤害来源玩家：优先取作用域里的施放者。
        // 硬猜「目标的对手」在 2v2 / 自伤 / 队友增益时全错，
        // 而 scope.Controller 就是这一次能力结算的真正发起方。
        int srcPlayer = scope?.Controller ?? (t.PlayerId == 0 ? 1 : 0);
        // IsAbility 必须贯通到伤害管线："不受战斗伤害" / "不受能力伤害" 等免疫
        // 按来源精确拦截，丢掉它会让两种伤害被同等对待。
        // sourceEntity 必须传：否则 DealtDelta / DealtCap 修正全被
        // QueryDamageModifiers(null) 直接 yield break 吃掉（174 号文档 二.4）。
        var dmgMask = isAbility ? Ast.DamageSourceMask.Ability : Ast.DamageSourceMask.Combat;
        if (isAbility)
        {
            if (srcPlayer == t.PlayerId) dmgMask |= Ast.DamageSourceMask.OwnAbility;
            if (self == null || self.Zone == ZoneRef.Leader || self.Def?.Kind == CardKind.Spell)
                dmgMask |= Ast.DamageSourceMask.SpellAndLeader;
        }
        _world.ApplyDamage(t, amount, srcPlayer, dmgMask, sourceEntity: self);
    }

    private bool DoRestore(RestoreLifeNode n, VmFrame frame)
    {
        var scope = frame.Scope;
        var targets = ResolveOrBlock(NormalizeZoneWhere(n.Target), frame.Scope, TargetSpec.SlotSelected, frame);
        if (targets == null) return true;   // 已挂起
        int totalHealed = 0;
        var healedByPlayer = new int[2];
        var touchedByPlayer = new bool[2];
        foreach (var t in targets)
        {
            if (IsDefeatedLeader(t)) continue;
            int amt = n.FullRestore ? t.MaxLife : _eval.EvalNum(n.Amount, scope);
            int healed = ApplyRestore(t, amt);
            totalHealed += healed;
            if (t.PlayerId is 0 or 1)
            {
                healedByPlayer[t.PlayerId] += healed;
                touchedByPlayer[t.PlayerId] = true;
            }
        }
        int pid = scope.ResolvePlayer(ZoneScope.Self);
        _world.WriteCounter(pid, _world.Schema.Counter("last_healed_amount"), totalHealed);
        for (int p = 0; p < 2; p++)
        {
            if (touchedByPlayer[p])
                _world.EmitEvent(new VmEvent { Kind = CoreEvent.OnHealGroup, PlayerId = p, Subject = scope.Source, Amount = healedByPlayer[p] });
        }

        return false;
    }

    private bool DoAdjustLife(AdjustLifeNode n, VmFrame frame)
    {
        var scope = frame.Scope;
        var targets = ResolveOrBlock(NormalizeZoneWhere(n.Target), scope, TargetSpec.SlotSelected, frame);
        if (targets == null) return true;
        if (targets.Count == 0) return false;

        int desired = Math.Max(0, _eval.EvalNum(n.Value, scope));
        var healedByPlayer = new int[2];
        var touchedByPlayer = new bool[2];
        foreach (var target in targets)
        {
            if (IsDefeatedLeader(target)) continue;
            int restoredLife = Math.Min(desired, target.MaxLife);
            if (target.Life > desired)
                ApplyDamage(target, target.Life - desired, isAbility: true, scope: scope);
            else if (target.Life < restoredLife)
            {
                int healed = ApplyRestore(target, restoredLife - target.Life);
                if (target.PlayerId is 0 or 1)
                {
                    healedByPlayer[target.PlayerId] += healed;
                    touchedByPlayer[target.PlayerId] = true;
                }
            }
        }
        for (int p = 0; p < 2; p++)
        {
            if (touchedByPlayer[p])
                _world.EmitEvent(new VmEvent { Kind = CoreEvent.OnHealGroup, PlayerId = p, Subject = scope.Source, Amount = healedByPlayer[p] });
        }
        return false;
    }

    private bool IsDefeatedLeader(RuntimeEntity entity)
        => entity.Zone == ZoneRef.Leader && (entity.Life <= 0
            || (_world is Battle.BattleState battle && battle.Players[entity.PlayerId].LostByLifeOut));

    private int ApplyRestore(RuntimeEntity target, int amount)
    {
        int healed = Healing.Apply(_world, target, amount);
        _world.EmitEvent(new VmEvent { Kind = CoreEvent.OnHealed, Subject = EntityRef.From(target), Amount = healed });
        return healed;
    }

    // ---------- 属性 / 费用 ----------

    private bool DoResetAttack(ResetAttackNode n, VmFrame frame)
    {
        var targets = ResolveOrBlock(n.Target, frame.Scope, TargetSpec.SlotSelected, frame);
        if (targets == null) return true;
        foreach (var target in targets)
        {
            if (target.Zone != ZoneRef.Board || target.Def?.Kind != CardKind.Follower) continue;
            if (_world is Battle.BattleState battle && battle.IsImmuneToEffectFrom(target, frame.Scope.Source)) continue;
            target.AttacksThisTurn = 0;
            target.AttackedThisTurn = false;
            RecordEffect(target, frame.Scope, "重置攻击状态");
        }
        return false;
    }

    private bool DoModifyStats(ModifyStatsNode n, VmFrame frame)
    {
        var scope = frame.Scope;
        var targets = ResolveOrBlock(NormalizeZoneWhere(n.Target), frame.Scope, TargetSpec.SlotSelected, frame);
        if (targets == null) return true;   // 已挂起

        var changes = new List<(RuntimeEntity Target, int Attack, int Life)>(targets.Count);
        bool hadItem = scope.Registers.TryGetValue(TargetSpec.SlotItem, out var previousItem);
        try
        {
            foreach (var t in targets)
            {
                if (_world is Battle.BattleState battle && battle.IsImmuneToEffectFrom(t, scope.Source, isStatMod: true)) continue;
                // 保留当前能力的随机缓存，同时让 $item 读取这一项修改前的属性。
                scope.Bind(TargetSpec.SlotItem, new[] { t });
                changes.Add((t, _eval.EvalNum(n.Attack, scope), _eval.EvalNum(n.Life, scope)));
            }
        }
        finally
        {
            if (hadItem) scope.Registers[TargetSpec.SlotItem] = previousItem;
            else scope.Clear(TargetSpec.SlotItem);
        }

        foreach (var (t, atk, life) in changes)
        {
            RecordEffect(t, scope, n.Op + " " + (n.Attack != null ? "攻" : "") + (n.Life != null ? "血" : ""));
            // 准确计算针对该实体的身材变化量，再发事件
            bool multiply = n.Op == StatModOp.Multiply;
            int nextAttack = multiply ? ScaleStat(t.Attack, atk) : atk;
            int nextLife = multiply ? ScaleStat(t.Life, life) : life;
            int oldAttack = t.Attack;
            int oldLife = t.Life;

            // Set 型必须在改之前抓原值快照 —— 撤销时是按原值还原，不是减增量。
            bool isSet = n.Op is StatModOp.Set or StatModOp.Multiply;
            int prevAtk = isSet && n.Attack != null ? t.Attack : 0;
            int prevLife = isSet && n.Life != null ? t.Life : 0;
            int prevMax = isSet && n.Life != null ? t.MaxLife : 0;

            switch (n.Op)
            {
                case StatModOp.Add:
                    if (n.MaxLifeOnly)
                    {
                        if (life != 0) t.MaxLife = Math.Max(1, t.MaxLife + life);
                        break;
                    }
                    if (n.Attack != null) t.Attack += atk;
                    if (n.Life != null)
                    {
                        t.Life += life;
                        // 身材增减（+X/+Y 或 -X/-Y）**总是**同步增减上限。
                        //
                        // 旧实现在 life < 0 时写 `if (t.Life < t.MaxLife) t.MaxLife = t.Life;`，
                        // 把「受伤」与「减上限」混成一件事：
                        // 5/5 受过 2 点伤变成 3/5，再吃 -0/-1 → 生命 2，
                        // 判定 `2 < 5` 成立 → MaxLife 被砍成 2，
                        // 等于额外多扣了 2 点上限，还抹掉了它的「已受伤」状态。
                        t.MaxLife += life;
                    }
                    break;

                case StatModOp.Set:
                    if (n.Attack != null) t.Attack = atk;
                    if (n.Life != null) { t.Life = life; t.MaxLife = life; }
                    break;

                case StatModOp.Multiply:
                    if (n.Attack != null) t.Attack = nextAttack;
                    if (n.Life != null)
                    {
                        t.Life = nextLife;
                        t.MaxLife = ScaleStat(t.MaxLife, life);
                    }
                    break;

                case StatModOp.Swap:
                    (t.Attack, t.Life) = (t.Life, t.Attack);
                    t.MaxLife = t.Life;
                    break;
            }

            int da = t.Attack - oldAttack;
            int dl = t.Life - oldLife;
            if (oldLife > 0 && t.Life <= 0) t.LifeBeforeDestruction = oldLife;
            if (n.Op == StatModOp.Add && (da > 0 || dl > 0) && n.Duration == DurationKind.Permanent)
                t.HasAbilityBuff = true;
            var subject = EntityRef.From(t);
            _world.EmitEvent(new VmEvent
            {
                Kind = CoreEvent.OnStatsModified, Subject = subject, Object = scope.Source,
                Amount = da, SecondaryAmount = dl, PlayerId = t.PlayerId,
            });
            if (n.Op == StatModOp.Add && (da > 0 || dl > 0))
                _world.EmitEvent(new VmEvent
                {
                    Kind = CoreEvent.OnBuff, Subject = subject, Object = scope.Source,
                    Amount = da, SecondaryAmount = dl, PlayerId = t.PlayerId,
                });

            // 主战者被属性修改扣到 0 以下同样要当场锁存致死：
            // 否则效果链里后续的一句「回复 2 点」就能把它奶回来（174 号文档 BUG5 第 3 条）。
            if (t.Zone == ZoneRef.Leader && t.Life <= 0 && _world is Battle.BattleState bsLead)
                bsLead.Players[t.PlayerId].LostByLifeOut = true;

            // 限时修正必须登记，否则回合结束时无从撤销（会永久生效）。
            // Set 型登记原值快照（到期还原），Add 型登记增量（到期减回去）。
            if (n.Duration != DurationKind.Permanent)
                t.TempModifiers.Add(new TemporaryModifier
                {
                    Duration = n.Duration,
                    Attack = isSet ? prevAtk : atk,
                    Life = isSet ? prevLife : life,
                    IsStatSet = isSet,
                    SetAttack = isSet && n.Attack != null,
                    SetLife = isSet && n.Life != null,
                    PrevMaxLife = prevMax,
                    WasEvolved = t.IsEvolved,
                    CasterPlayerId = scope.Controller,
                    ExpiresAtOwnTurn = NextOwnExpiry(n.Duration, scope.Controller),
                });
        }
        return false;
    }

    private static int ScaleStat(int value, int factor) => (int)Math.Clamp((long)value * factor, int.MinValue, int.MaxValue);

    private bool DoModifyCost(ModifyCostNode n, VmFrame frame)
    {
        var scope = frame.Scope;
        // 必须走 ResolveOrBlock：否则带 Choose 的目标会绕过玩家手选，
        // 直接把全场候选都改一遍（174 号文档 2.1）。
        var targets = ResolveOrBlock(NormalizeZoneWhere(n.Target), scope, TargetSpec.SlotSelected, frame);
        if (targets == null) return true;
        int v = _eval.EvalNum(n.Value, scope);
        foreach (var t in targets)
        {
            RecordEffect(t, scope, n.Op + " 费用");
            int before = t.Cost;
            t.Cost = n.Op switch
            {
                CostModOp.Add => Math.Max(0, t.Cost + v),
                CostModOp.Set => Math.Max(0, v),
                // 费用减半向上取整（76-c 第 5 章第 11 条）：3 费 → 2 费，1 费 → 1 费。
                CostModOp.Halve => Math.Max(0, t.Cost / 2 + t.Cost % 2),
                _ => t.Cost,
            };

            // 限时改费必须登记到临时修正里，否则到期无从撤销：
            // 之前 Duration 只写进 AST、运行时从不处理，
            // 于是「本回合费用 -1」永久生效，而卡面中文完全正常。
            if (n.Duration != DurationKind.Permanent && t.Cost != before)
            {
                t.TempModifiers.Add(new TemporaryModifier
                {
                    Duration = n.Duration,
                    IsCostMod = true,
                    Cost = t.Cost - before,
                    CasterPlayerId = scope.Controller,
                    ExpiresAtOwnTurn = NextOwnExpiry(n.Duration, scope.Controller),
                });
            }
        }
        return false;
    }

    private bool DoModifyKeyword(ModifyKeywordNode n, VmFrame frame)
    {
        var scope = frame.Scope;
        var targets = ResolveOrBlock(NormalizeZoneWhere(n.Target), scope, TargetSpec.SlotSelected, frame);
        if (targets == null) return true;
        foreach (var t in targets)
        {
            RecordEffect(t, scope, n.Op + " " + n.Keyword.Name);
            bool gainsKeyword = n.Op == KeywordOp.Grant && !HasKeyword(t);
            switch (n.Op)
            {
                case KeywordOp.Grant:
                {
                    bool hadKeyword = !t.Keywords.Add(n.Keyword);
                    // 永久授予覆盖旧授予。给已有的永久无参词条再授予一份限时效果时，无需登记到期删除。
                    if (n.Duration == DurationKind.Permanent)
                        t.TempModifiers.RemoveAll(m => m.IsKeywordGrant && m.Keyword == n.Keyword);
                    else if (!hadKeyword || n.Value != null || t.KeywordValues.ContainsKey(n.Keyword)
                        || t.TempModifiers.Exists(m => m.IsKeywordGrant && m.Keyword == n.Keyword))
                        t.TempModifiers.Add(new TemporaryModifier
                        {
                            Duration = n.Duration,
                            Keyword = n.Keyword,
                            IsKeywordGrant = true,
                            CasterPlayerId = scope.Controller,
                            ExpiresAtOwnTurn = NextOwnExpiry(n.Duration, scope.Controller),
                        });

                    // 带参关键词把数值一并存下来，否则运行时不知道上限是多少
                    if (n.Value != null) t.KeywordValues[n.Keyword] = _eval.EvalNum(n.Value, scope);
                    else t.KeywordValues.Remove(n.Keyword);
                    break;
                }
                case KeywordOp.Remove:
                    // 与 SilenceAll 同一道免疫闸门：
                    // 少了这一行，「移除守护 / 移除谢幕曲」可以绕过
                    // SilenceAll 的拦截，把免疫随从的词条一个个剥光。
                    if (_world is Battle.BattleState bsRm
                        && bsRm.IsImmuneToEffectFrom(t, scope?.Source)) continue;
                    t.Keywords.Remove(n.Keyword);
                    t.KeywordValues.Remove(n.Keyword);
                    t.TempModifiers.RemoveAll(m => m.IsKeywordGrant && m.Keyword == n.Keyword);
                    // 谢幕曲是一条 AbilityDef（OnDestroy），不是关键词 ——
                    // 光从关键词表里删掉「last words」拦不住它照常触发。
                    if (string.Equals(n.Keyword.Name, "last words", StringComparison.OrdinalIgnoreCase))
                    {
                        if (_world is Battle.BattleState bsWords) bsWords.RemoveLastWords(t);
                        else t.LastWordsRemoved = true;
                    }
                    if (n.Keyword.Name == "maneuver" && _world is Battle.BattleState bsPilot
                        && !bsPilot.HasEffectiveKeyword(t, n.Keyword)) bsPilot.CancelManeuver(t);
                    break;
                case KeywordOp.SilenceAll:
                    // 「不受能力影响」与「（攻防变化除外）」都免疫沉默。
                    // 不拦的话，一张沉默就能把免疫词条本身剥掉 —— 自相矛盾。
                    if (_world is Battle.BattleState bsKw
                        && bsKw.IsImmuneToEffectFrom(t, scope?.Source)) continue;
                    t.Keywords.Clear();
                    t.KeywordValues.Clear();
                    t.TempModifiers.RemoveAll(m => m.IsKeywordGrant);
                    t.IsSilenced = true;
                    t.HasAbilityBuff = false;
                    // 沉默同样要清掉挂上去的授予能力，否则它们还能继续触发。
                    if (_world is Battle.BattleState bsS)
                    {
                        bsS.ClearGrantedAbilities(t);
                        bsS.CancelManeuver(t);
                    }
                    break;
            }
            _world.EmitEvent(new VmEvent
            {
                Kind = CoreEvent.OnKeywordModified, Subject = EntityRef.From(t),
                Object = scope.Source, PlayerId = t.PlayerId, CounterName = n.Keyword.Name,
                Amount = n.Op == KeywordOp.Remove ? -1 : n.Op == KeywordOp.SilenceAll ? -99 : 1,
                SecondaryAmount = gainsKeyword && HasKeyword(t) ? 1 : 0,
            });
        }
        return false;

        bool HasKeyword(RuntimeEntity entity) => _world is Battle.BattleState battle
            ? battle.HasEffectiveKeyword(entity, n.Keyword) : entity.Keywords.Contains(n.Keyword);
    }

    private int NextOwnExpiry(DurationKind duration, int player)
        => duration == DurationKind.UntilEndOfNextOwnTurn && player is 0 or 1 && _world is Battle.BattleState battle
            ? battle.NextOwnTurn(player) : 0;

    private bool DoModifyCounter(ModifyCounterNode n, VmFrame frame)
    {
        var scope = frame.Scope;
        if (n.Op is CounterOp.SpendNecromancy or CounterOp.SpendPlayPoints or CounterOp.SpendEvolutionPoints or CounterOp.SpendEarthRite)
        {
            ExecuteCounterPayment(n, scope);
            return false;
        }
        int delta = _eval.EvalNum(n.Delta, scope);

        // 显式目标是主战者时，玩家资源仍由玩家资源管线结算。
        if (n.Target != null)
        {
            var ents = ResolveOrBlock(NormalizeZoneWhere(n.Target), scope, TargetSpec.SlotSelected, frame);
            if (ents == null) return true;
            foreach (var e in ents)
            {
                if (n.Counter.Name == "spellboost")
                {
                    // 按影之诗规则，魔力增幅只对手牌中的卡生效；已打出到战场或其他区域的卡不受影响。
                    if (e.Zone != ZoneRef.Hand) continue;
                    // 正在结算中的法术本身仍在手牌区，群体「对手牌发动魔力增幅」不包括该法术自身。
                    if (n.Target.SourceKind != TargetSourceKind.Slot && scope.Source.HasValue
                        && e.EntityId == scope.Source.Value.EntityId && e.Def?.Kind == CardKind.Spell)
                        continue;
                    if (n.Op is CounterOp.Add or CounterOp.Fill && !Battle.TurnRunner.ReadsSpellboost(e.Def))
                        continue;
                }
                bool playerCounter = e.Zone == ZoneRef.Leader && n.Counter.Name is "shadow" or "pp" or "max_pp" or "ep" or "sep";
                int curE = playerCounter ? _world.ReadCounter(e.PlayerId, n.Counter) : _world.ReadEntityCounter(e, n.Counter);
                int nextE = n.Op switch
                {
                    CounterOp.Add => curE + delta,
                    CounterOp.Set => delta,
                    // Fill = 填到至少 delta（不足才补，已超过不动），不是 Set。
                    CounterOp.Fill => Math.Max(curE, delta),
                    _ => curE,
                };
                if (playerCounter && n.Counter.Name == "pp" && nextE > curE)
                {
                    int maxPp = _world.ReadCounter(e.PlayerId, _world.Schema.Counter("max_pp"));
                    nextE = Math.Min(nextE, Math.Max(curE, maxPp));
                }
                if (playerCounter) _world.WriteCounter(e.PlayerId, n.Counter, nextE);
                else _world.WriteEntityCounter(e, n.Counter, nextE);
                bool reportsActualChange = playerCounter && n.Counter.Name != "shadow";
                int changed = reportsActualChange
                    ? _world.ReadCounter(e.PlayerId, n.Counter) - curE : delta;
                if (reportsActualChange && changed == 0) continue;
                _world.EmitEvent(new VmEvent
                {
                    Kind = CoreEvent.OnCounterChange,
                    Amount = changed,
                    CounterName = n.Counter.Name,
                    PlayerId = e.PlayerId,
                });
                if (!playerCounter && n.Counter.Name == "spellboost" && nextE > curE)
                {
                    for (int stepVal = curE + 1; stepVal <= nextE; stepVal++)
                    {
                        _world.EmitEvent(new VmEvent
                        {
                            Kind = CoreEvent.OnSpellboost,
                            Subject = EntityRef.From(e),
                            PlayerId = e.PlayerId,
                            Amount = 1,
                            SecondaryAmount = stepVal,
                        });
                    }
                }

                if (n.Counter.Name == "countdown" && curE != nextE)
                {
                    _world.EmitEvent(new VmEvent
                    {
                        Kind = CoreEvent.OnCountdownChange,
                        Subject = EntityRef.From(e),
                        Amount = nextE - curE,
                        SecondaryAmount = 1,
                        PlayerId = e.PlayerId,
                    });
                }

                // 吟唱被能力推进到 0：**当场**到期。
                //
                // 否则会变成不死钉子户：回合初的 StepCrestArea / StepBoardCountdown
                // 第一行是 `if (... cd <= 0) continue;`，已经归 0 的实体
                // 会被直接跳过 —— 既不当场触发谢幕曲，下回合也不会被回收。
                // curE 可能本来就是 0（这张护符没有吟唱），推进后变负；
                // 只有「从正数跨到 <= 0」才算真的到期，否则无吟唱的护符会被误杀。
                if (n.Counter.Name == "countdown" && curE > 0 && nextE <= 0)
                {
                    _world.EmitEvent(new VmEvent { Kind = CoreEvent.OnCountdownExpire, Subject = EntityRef.From(e) });
                    if (e.Zone == ZoneRef.Board) _world.DestroyEntity(e);
                    else if (e.Zone == ZoneRef.CrestArea && _world is Battle.BattleState bsCrest)
                        bsCrest.ExpireCrest(e);
                }
            }
            return false;
        }

        // Target == null：默认修改主战者级计数器。
        //
        // 例外：X/Y/Z 是「单卡变量」—— 初值由 MountInnateProperties 写在实体上，
        // 读取侧（VmEval.NumOp.Counter）也优先读实体计数器。写侧必须与读侧对称，
        // 否则增量写进玩家级、能力永远读不到（7 张 ctr:X 卡因此全废）。
        // 旧编译产物（pack.json）把这两个节点编译成 Target=null，这里兜底。
        if (n.Counter.Name is "X" or "Y" or "Z")
        {
            var srcLive = scope.Source.HasValue
                ? _world.GetLive(scope.Source.Value.EntityId, scope.Source.Value.EntrySerial)
                : null;
            if (srcLive != null)
            {
                int curE = srcLive.Counters.TryGetValue(n.Counter, out var cv) ? cv : 0;
                int nextE = n.Op switch
                {
                    CounterOp.Add => curE + delta,
                    CounterOp.Set => delta,
                    // Fill = 填到至少 delta（不足才补，已超过不动），不是 Set。
                    CounterOp.Fill => Math.Max(curE, delta),
                    _ => curE,
                };
                srcLive.Counters[n.Counter] = nextE;
                _world.EmitEvent(new VmEvent
                {
                    Kind = CoreEvent.OnCounterChange,
                    Amount = delta,
                    CounterName = n.Counter.Name,
                    PlayerId = srcLive.PlayerId,
                });
                return false;
            }
        }

        int cur = _world.ReadCounter(scope.ResolvePlayer(n.Owner), n.Counter);
        int next = n.Op switch
        {
            CounterOp.Add => cur + delta,
            CounterOp.Set => delta,
            // Fill = 填到至少 delta，不是 Set。
            CounterOp.Fill => Math.Max(cur, delta),
            _ => cur,
        };
        int owner = scope.ResolvePlayer(n.Owner);
        // SV:WB 官方规则：回复 PP 不得超过当前 max_pp（额外能量点在独立槽位 BonusPp，不抬高 max_pp）
        if (n.Counter.Name == "pp" && next > cur)
        {
            int maxPp = _world.ReadCounter(owner, _world.Schema.Counter("max_pp"));
            next = Math.Min(next, Math.Max(cur, maxPp));
        }
        _world.WriteCounter(owner, n.Counter, next);
        if (n.Counter.Name is "max_pp" or "pp")
        {
            delta = _world.ReadCounter(owner, n.Counter) - cur;
            if (delta == 0) return false;
        }
        _world.EmitEvent(new VmEvent
        {
            Kind = CoreEvent.OnCounterChange,
            Amount = delta,
            CounterName = n.Counter.Name,
            PlayerId = owner,
        });

        // 土之秘术的「消耗土之印」是独立的规则事件，
        // 与「吟唱归零」完全是两件事：
        //   · 前者是玩家主动消耗，要触发 OnEarthRite；
        //   · 后者是护符倒计时自然归零，触发 OnCountdownExpire。
        // 不在这里发的话，「每当发动土之秘术时」这类能力永远不会响应。
        int earthSpent = n.Counter.Name == "earth_sigil" ? cur - _world.ReadCounter(owner, n.Counter) : 0;
        if (earthSpent > 0)
        {
            var srcLive = scope.Source.HasValue
                ? _world.GetLive(scope.Source.Value.EntityId, scope.Source.Value.EntrySerial)
                : null;
            _world.EmitEvent(new VmEvent
            {
                Kind = CoreEvent.OnEarthRite,
                PlayerId = owner,
                Amount = earthSpent,
                Subject = srcLive != null ? EntityRef.From(srcLive) : scope.Source,
            });
        }
        return false;
    }

    /// <summary>
    /// 这个 MoveZone 是不是「普通抽牌」（牌库顶 → 手牌）。
    ///
    /// 判据必须全部成立，缺一条就不是抽牌：
    ///   · 目标来自区域枚举（不是槽位 / 具名卡）
    ///   · 来源区 = Deck、目的地 = Hand
    ///   · Mode = First（牌库顶那一张；Random / Choose / All 都是「检索」）
    ///   · 没有 Where 过滤、没有排序、没有历史池、没有 TopN / 同名校验
    ///
    /// 带过滤的「从牌库搜索一张牌加手牌」卡面同样被编译成
    /// MoveZone(Deck → Hand)，但它**不是**抽牌：不能发 OnDraw，
    /// 更不能因为牌库里没搜到就判 DECK_OUT 负。
    /// </summary>
    private static bool IsPlainDraw(MoveZoneNode n)
    {
        var t = n.Target;
        if (t == null) return false;
        if (t.SourceKind != TargetSourceKind.Zone) return false;
        if (t.Zone != ZoneRef.Deck || n.ToZone != ZoneRef.Hand) return false;
        if (t.Mode != SelectMode.First) return false;
        if (t.History != HistoryScope.None) return false;
        if (t.Sort != SortKey.None || t.SortDescending || t.TopN != 0) return false;
        if (t.DistinctByName || t.CardId != 0 || !string.IsNullOrEmpty(t.CardName)) return false;
        if (t.Where != null && !(t.Where is ConstBoolExpr cb && cb.Value)) return false;
        return true;
    }

    /// <summary>
    /// 抽牌走世界的统一管线（OnDraw / 牌库抽空 / 爆牌全部由实现层负责）。
    /// 返回抽到的实体，供 $created 使用。
    /// </summary>
    private List<RuntimeEntity> DrawThroughPipeline(MoveZoneNode n, VmScope scope)
    {
        int count = Math.Max(0, _eval.EvalNum(n.Target.Count, scope));
        // owner 为 Any 时无法落到单一玩家：只能按施放者抽，绝不猜成「双方各抽」。
        int playerId = scope.ResolvePlayer(n.Target.Owner);
        if (playerId is < 0 or > 1) playerId = scope.Controller;

        // 记录抽牌前的牌库，抽完后留在手牌且原本在牌库里的实体就是「这次真的抽到了哪些」。
        // 不能读事件：OnDraw 只进 EventLog，VM 侧拿不到本次的抽牌结果。
        var beforeDeck = new HashSet<int>(_world.EnumerateZone(ZoneRef.Deck, playerId)
                                                .Select(e => e.EntityId));
        if (count > 0) _world.DrawCards(playerId, count);
        int burned = _world.EnumerateZone(ZoneRef.Cemetery, playerId).Count(e => beforeDeck.Contains(e.EntityId));
        _world.WriteCounter(scope.Controller, _world.Schema.Counter("cards_burned_by_draw"), burned);
        return _world.EnumerateZone(ZoneRef.Hand, playerId)
                     .Where(e => beforeDeck.Contains(e.EntityId))
                     .ToList();
    }

    private bool DoMoveZone(MoveZoneNode n, VmFrame frame)
    {
        var scope = frame.Scope;
        bool canDiscard = n.ToZone == ZoneRef.Cemetery && !n.IsDestroy;
        bool captureDeparture = n.OutSlot is not (null or "" or TargetSpec.SlotCreated)
            && n.ToZone is ZoneRef.Cemetery or ZoneRef.Banished;
        var departures = captureDeparture ? new List<EntityRef>() : null;

        // 需要点选且所有候选均免疫时可以略过询问。自动选择只在执行时抽选一次。
        if (n.Target?.Mode == SelectMode.Choose && _world is Battle.BattleState battle)
        {
            var candidates = _eval.Resolve(NormalizeZoneWhere(n.Target), scope);
            if (candidates.Count > 0 && candidates.All(t => battle.IsImmuneToEffectFrom(t, scope.Source)))
            {
                if (departures != null) scope.BindRefs(n.OutSlot, departures);
                if (canDiscard)
                    _world.WriteCounter(scope.ResolvePlayer(ZoneScope.Self),
                        _world.Schema.Counter("cards_discarded_by_ability"), 0);
                return false;
            }
        }
        // 能力抽牌必须走统一管线：自己 MoveEntity 会绕开 OnDraw 与抽空判负。
        if (IsPlainDraw(n))
        {
            scope.Bind(n.OutSlot, DrawThroughPipeline(n, scope));
            return false;
        }

        var targets = ResolveOrBlock(n.Target, frame.Scope, n.OutSlot, frame);
        if (targets == null) return true;   // 已挂起等玩家选

        // 免疫目标在这里真正剔除 —— 上面的计数器只是「全免疫就整句跳过」的短路。
        {
            var bsTgt = _world as Battle.BattleState;
            if (bsTgt != null)
                targets = targets.Where(x => !bsTgt.IsImmuneToEffectFrom(x, scope?.Source)).ToList();
        }

        var moved = new List<RuntimeEntity>();
        int discardedCount = 0;
        int ownDiscarded = 0;
        int bouncedFromBoard = 0;
        var extraHandCards = n.ToZone == ZoneRef.Hand && _world is Battle.BattleState ? new List<RuntimeEntity>() : null;
        var bsDeckMove = _world is Battle.BattleState bsM && (n.ToZone == ZoneRef.Deck || targets.Any(x => x.Zone == ZoneRef.Deck))
            ? bsM : null;
        if (bsDeckMove != null) { bsDeckMove.BeginDeckBatch(0); bsDeckMove.BeginDeckBatch(1); }
        try
        {
            foreach (var t in targets)
            {
                if (t.Zone == n.ToZone) continue;
                var from = t.Zone;
                var before = captureDeparture ? EntityRef.From(t) : default;
                // 禁止瞬念召唤双保险：牌库自身直接跳场时若主战者带有 suppress_invoke 则拦截。
                if (t.Zone == ZoneRef.Deck && n.ToZone == ZoneRef.Board && IsInvokeSelfTarget(n.Target)
                    && IsInvokeSuppressed(t.PlayerId))
                    continue;

                // 破坏走 DestroyEntity（它会发 OnDestroy、加墓场、记入破坏池）；
                // 弃牌 / 流放 / 回手走 MoveEntity（只移动）。
                // 之前一律用 MoveEntity，所以法术破坏不触发谢幕曲、
                // 也不加墓场，导致 Reanimate 找不到被法术解掉的随从。
                if (n.IsDestroy && t.Zone == ZoneRef.Board && n.ToZone == ZoneRef.Cemetery)
                {
                    if (_world is Battle.BattleState destroyWorld)
                        destroyWorld.DestroyEntity(t, effectSource: scope.Source,
                            fromFanfare: scope.SourceAbility?.Trigger is { Event: CoreEvent.OnPlay, IsFanfare: true });
                    else _world.DestroyEntity(t);
                }
                else
                {
                    bool fromHand = t.Zone == ZoneRef.Hand;
                    bool fromBoard = t.Zone == ZoneRef.Board;
                    var discSnap = (fromHand && canDiscard) ? (before.Snapshot ?? t.TakeSnapshot()) : null;

                    // 「X is the number of cards you returned」的计数写入点。
                    // cards_returned_to_hand 的写入点在循环**之后**统一做（见下），
                    // 这里不再逐个累加：
                    //   "Do this 2 times: 'Return your hand to deck. Draw X cards.
                    //    X is the number of cards you returned.'"
                    // 累加会让第二轮读到第一轮的余数（5 → 10），一次抽 10 张。
                    bool isBanish = n.ToZone == ZoneRef.Banished;
                    var bsBanish = _world as Battle.BattleState;

                    if (isBanish && bsBanish != null)
                    {
                        // 放逐必须走 BanishEntity：它内部统一 MoveEntity + 发 OnBanish。
                        // 之前这里只调 MoveEntity，于是「当这张卡被放逐时」永远不触发，
                        // 「每当有卡被放逐」也全场失明。
                        bsBanish.BanishEntity(t);
                    }
                    else
                    {
                        // OnLeaveField 由 BattleState.MoveEntity 在 leftBoard 时统一发出。
                        // 这里再手发一次会让每次能力移区都触发两遍「离场时」。
                        // 只有 MemoryWorld（自测桩）不替我们发，才由这里补。
                        if (fromBoard && n.ToZone != ZoneRef.Board && bsBanish == null)
                            _world.EmitEvent(new VmEvent { Kind = CoreEvent.OnLeaveField, Subject = EntityRef.From(t) });

                        if (extraHandCards != null && bsBanish != null) bsBanish.MoveEntity(t, n.ToZone, t.PlayerId, extraHandCards);
                        else _world.MoveEntity(t, n.ToZone, t.PlayerId);

                        // 牌库自身直接跳场（invoke_self）且实际进入战场时，发出 OnInvoke 事件（《天司长的继承者·圣德芬》等「被【瞬念召唤】时」）。
                        if (from == ZoneRef.Deck && n.ToZone == ZoneRef.Board && t.Zone == ZoneRef.Board && IsInvokeSelfTarget(n.Target))
                            _world.EmitEvent(new VmEvent { Kind = CoreEvent.OnInvoke, Subject = EntityRef.From(t), PlayerId = t.PlayerId });

                        // MemoryWorld 没有 BanishEntity，放逐事件在这里补发。
                        if (isBanish && bsBanish == null)
                            _world.EmitEvent(new VmEvent { Kind = CoreEvent.OnBanish, Subject = EntityRef.From(t), SecondaryAmount = (int)from });
                    }

                    // 弃牌（Hand → Cemetery，且不是 Destroy）要发 OnDiscard 并加墓场。
                    // 官方：弃牌不触发谢幕曲、不进 DestroyedThisMatch，但 shadow +1。
                    // 之前这里只做了 MoveEntity，所以所有「弃一张牌」法术
                    // 既不会触发 Whenever you discard，也不加墓场。
                    if (fromHand && canDiscard && t.Zone == ZoneRef.Cemetery)
                    {
                        var shadowKey = _world.Schema.Counter("shadow");
                        var owner = t.PlayerId;
                        _world.WriteCounter(owner, shadowKey, _world.ReadCounter(owner, shadowKey) + 1);
                        var discKey = _world.Schema.Counter("discard_this_turn");
                        _world.WriteCounter(owner, discKey, _world.ReadCounter(owner, discKey) + 1);
                        if (_world is Battle.BattleState bsDisc && owner is 0 or 1 && discSnap != null)
                            bsDisc.Players[owner].DiscardedThisTurn.Add(discSnap);
                        _world.EmitEvent(new VmEvent { Kind = CoreEvent.OnDiscard, Subject = EntityRef.From(t) });
                        discardedCount++;
                        if (owner == scope.Controller) ownDiscarded++;
                    }
                    // 战场回手计数：统计因本次「返回手牌」能力而实际离开战场的卡片张数。
                    if (fromBoard && n.ToZone == ZoneRef.Hand && !n.IsDestroy && t.Zone != ZoneRef.Board)
                        bouncedFromBoard++;
                }
                // 仅当实体真正落入目标区域时才记入 moved 寄存器，防止爆牌进墓污染 $created（178 号文档 9.1）
                if (t.Zone == n.ToZone)
                {
                    moved.Add(t);
                    if (captureDeparture && (n.ToZone == ZoneRef.Banished || n.IsDestroy || from == ZoneRef.Hand))
                        departures.Add(before);
                }
            }
        }
        finally
        {
            if (bsDeckMove != null) { bsDeckMove.EndDeckBatch(1); bsDeckMove.EndDeckBatch(0); }
        }

        if (bouncedFromBoard > 0)
        {
            int bounceCaster = scope.ResolvePlayer(ZoneScope.Self);
            var bcKey = _world.Schema.Counter("bounce_count");
            _world.WriteCounter(bounceCaster, bcKey, _world.ReadCounter(bounceCaster, bcKey) + 1);
            var btKey = _world.Schema.Counter("bounce_this_turn");
            _world.WriteCounter(bounceCaster, btKey, _world.ReadCounter(bounceCaster, btKey) + bouncedFromBoard);
        }

        // 「X is the number of cards you returned」的计数：**按本次实际移动数覆写**。
        //
        // 必须覆写而非累加：Do this N times 里每一轮都要重新统计本轮退回的张数，
        // 累加会让第二轮读到第一轮的余数（5 → 10），一次抽 10 张。
        // 覆盖两条去向：回牌库（Shakdoh）与回手牌（"…return them to your hand"）。
        if (n.ToZone == ZoneRef.Deck
            || (n.ToZone == ZoneRef.Hand && !IsPlainDraw(n)))
        {
            var retKey = _world.Schema.Counter("cards_returned_to_hand");
            _world.WriteCounter(scope.ResolvePlayer(ZoneScope.Self), retKey, moved.Count);
        }

        // 「X is the number of ... destroyed/banished/discarded **by this ability**」
        // 这类变量读的是**本次动作实际移动的张数**，不是全局累计。
        // 三个计数器分开写：一张卡可能既放逐又丢弃，共用一个槽会互相覆盖。
        {
            int pid = scope.ResolvePlayer(ZoneScope.Self);
            var byAbility = _world.Schema.Counter("last_moved_count");
            _world.WriteCounter(pid, byAbility, moved.Count);

            if (n.ToZone == ZoneRef.Cemetery && n.IsDestroy)
                _world.WriteCounter(pid, _world.Schema.Counter("cards_destroyed_by_ability"), moved.Count);
            else if (canDiscard)
                _world.WriteCounter(pid, _world.Schema.Counter("cards_discarded_by_ability"), discardedCount);
            if (n.ToZone == ZoneRef.Banished)
                _world.WriteCounter(pid, _world.Schema.Counter("cards_banished_by_ability"), moved.Count);
        }

        // $created 只应记录「进入场上/手牌」的新对象。
        // 送去墓地或放逐时若也写入，后续的 "it" 会指向一具尸体，
        // 导致 "destroy it, then banish it" 里第二句指向错误。
        if (n.ToZone == ZoneRef.Board || n.ToZone == ZoneRef.Hand || n.ToZone == ZoneRef.ExArea)
        {
            if (extraHandCards != null) moved.AddRange(extraHandCards);
            scope.Bind(n.OutSlot, moved);
        }
        if (departures != null)
            scope.BindRefs(n.OutSlot, departures);
        else if (n.ToZone == ZoneRef.Deck && n.OutSlot is not (null or "" or TargetSpec.SlotCreated))
            scope.Bind(n.OutSlot, moved);
        if (ownDiscarded > 0)
        {
            var discAbilKey = _world.Schema.Counter("discard_ability_count");
            _world.WriteCounter(scope.Controller, discAbilKey, _world.ReadCounter(scope.Controller, discAbilKey) + 1);
            _world.EmitEvent(new VmEvent { Kind = CoreEvent.OnDiscardAbility, PlayerId = scope.Controller,
                Subject = scope.Source, Amount = ownDiscarded });
        }
        return false;
    }

    /// <summary>
    /// 第 5 步：亡者召还上场的随从**额外附加 Departed（死者）兵种标签**。
    ///
    /// GameSchema.Trait 是 GetOrRegister，首次调用即完成注册，
    /// 所以不需要在 Lexicon / GameSchema 里预先声明这个兵种。
    /// </summary>
    private void TagDeparted(RuntimeEntity e)
    {
        var schema = _world.Schema;
        var departed = schema.Trait("亡者");
        if (!e.Traits.Contains(departed)) e.Traits.Add(departed);
    }

    private bool DoSpawn(SpawnCardNode n, VmScope scope)
    {
        // 只有 Count == null 才默认 1；写了动态表达式算出 0 就是 0 个，
        // 不能被 Math.Max(1, …) 强行变成 1 个（174 号文档 四.9）。
        int count = n.Count != null ? _eval.EvalNum(n.Count, scope) : 1;
        if (count <= 0) return false;
        var created = new List<RuntimeEntity>();

        // 卡池检索 / 发现必须在循环外一次性处理：
        // 放进 for 里会变成「先挂起选 1 张」，Y>1 时第二张永远轮不到。
        if (n.SourceKind == CardSourceKind.PoolQuery)
        {
            SpawnFromPool(n, scope, count, created);
            if (Pending != null) return true;      // 已挂起等玩家从 X 张里选 Y 张
            scope.Bind(n.OutSlot, created);
            return false;
        }

        var bsDeckSpawn = n.ToZone == ZoneRef.Deck && _world is Battle.BattleState bsS ? bsS : null;
        int deckSpawnOwner = bsDeckSpawn != null ? scope.ResolvePlayer(n.ToOwner) : -1;
        if (bsDeckSpawn != null) bsDeckSpawn.BeginDeckBatch(deckSpawnOwner);
        try
        {
            for (int i = 0; i < count; i++)
            {
                RuntimeEntity e = null;
                if (n.SourceKind == CardSourceKind.CopyOfTarget)
                {
                    var refs = _eval.ResolveRef(n.CopyFrom, scope);
                    if (refs.Count == 0) break;

                    // "summon an exact copy of each" —— 必须遍历 refs 全部复制，
                    // 只取 refs[0] 会让「各自复制一份」变成「只复制第一个」。
                    int owner2 = scope.ResolvePlayer(n.ToOwner);
                    int times = n.Count != null ? _eval.EvalNum(n.Count, scope) : 1;
                    var rules = (_world as Battle.BattleState)?.Rules ?? _world.Schema.Rules;
                    bool isReanimate = Diy.ReanimateHelper.TryExtractCostCap(n, out var reanimateCapExpr);
                    bool addDeparted = n.AddDepartedTrait
                        && (rules.ReanimateGrantsDepartedTrait || !isReanimate);
                    int reanimateCap = isReanimate ? _eval.EvalNum(reanimateCapExpr, scope) : 0;

                    // "an exact copy of each" 在编译期把 Count 设为 1，靠遍历 refs
                    // 每个生成 1 份；"summon 2 exact copies of this card" 的 Count=2、
                    // refs.Count=1，则复制 2 份。所以直接按 times 即可（174 号文档 2.4）。
                    int perRef = times;
                    var made = new List<RuntimeEntity>();
                    foreach (var r in refs)
                    {
                        for (int k = 0; k < perRef; k++)
                        {
                            var extras = n.ToZone == ZoneRef.Hand && _world is Battle.BattleState ? new List<RuntimeEntity>() : null;
                            var one = _world is Battle.BattleState bs2
                                // 直接传 addDepartedTrait：让 SpawnCopy 在拍 EnteredThisMatch 快照**之前**
                                // 就带上亡者兵种，而不是等返回后再补 —— 补的话快照里永远没有亡者。
                                ? bs2.SpawnCopy(r, n.ToZone, owner2, n.IsExactCopy, addDeparted, extras)
                                : _world.SpawnCopy(r, n.ToZone, owner2, n.IsExactCopy, addDeparted);
                            // 满场/满手时 SpawnCopy 造出的实体会落在 ZoneRef.None
                            // 或爆进墓地。只有真正落进目标区域的才记入 $created，
                            // 否则后续「给予其疾驰 / 使其费用 -2」会改到虚空里的卡上
                            // （180 号文档 B2）。
                            if (one != null && one.Zone == n.ToZone)
                            {
                                made.Add(one);
                                if (isReanimate && one.Zone == ZoneRef.Board)
                                {
                                    var reanKey = _world.Schema.Counter("reanimate_this_turn");
                                    _world.WriteCounter(one.PlayerId, reanKey, _world.ReadCounter(one.PlayerId, reanKey) + 1);
                                    _world.EmitEvent(new VmEvent
                                    {
                                        Kind = CoreEvent.OnReanimate,
                                        Subject = EntityRef.From(one),
                                        PlayerId = one.PlayerId,
                                        Amount = reanimateCap,
                                    });
                                }
                            }
                            if (extras != null) made.AddRange(extras);
                        }
                    }
                    // 内层的 perRef 已经把「该复制几份」全部处理完了，
                    // 外层这个 for (i < count) 必须立刻跳出：
                    //   10333110 "summon 2 exact copies of $self"（count=2, refs.Count=1）
                    //   若继续跑外层，就是 2 次 × 2 份 = 4 个复制体。
                    // 同时必须直接 break —— 不能再落到底部的 created.Add(e)，
                    // 否则 made[0] 会被加第 2 次（B 组 10172320 会给第 1 个复制体贴两遍谢幕曲）。
                    foreach (var m in made) created.Add(m);
                    e = null;
                    break;
                }
                else if (n.SourceKind == CardSourceKind.CopyOfPrevious)
                {
                    // "Summon a Megalorca. If you're in Overflow, summon 2 instead."
                    // 这句没有卡名，宾语就是上一句召唤的那张卡。
                    // 之前这里没有任何分支，SpawnCard 收到 CardId=0，产出空实体。
                    int prevId = scope.LastSpawnedCardId;
                    // scope 里没有时回退到实体上的持久记录（跨时机第二句跑在新 scope 里）。
                    if (prevId <= 0 && scope.Source.HasValue)
                    {
                        var srcLive0 = _world.GetLive(scope.Source.Value.EntityId, scope.Source.Value.EntrySerial);
                        if (srcLive0 != null) prevId = srcLive0.LastSpawnedCardId;
                    }
                    if (prevId <= 0) break;
                    SpawnAndCollect(prevId, n.ToZone, scope.ResolvePlayer(n.ToOwner), created);
                }
                else if (n.IsCrest)
                {
                    // 纹章走自己的集成点：同名唯一与区域上限都在 GainCrest 里处理，
                    // 而且失败时安静返回 null（不进墓地、不触发事件）。
                    //
                    // 必须把主人卡内嵌的 CrestDef 一并传下去：那才是带 Abilities 的定义。
                    // 只传名字的话，GainCrest 只能现造空壳，纹章于是「拿得到但没有能力」。
                    if (_world is Battle.BattleState bsc)
                    {
                        // "Give yourself and your opponent Crest: Corruption"（10453310）
                        // 解析出的 ToOwner 是 Any —— 必须给**双方各**发一次。
                        // 早先只按 ResolvePlayer(Any) 发一次（落到自己），对手拿不到纹章。
                        if (n.ToOwner == ZoneScope.Any)
                        {
                            for (int pid = 0; pid < 2; pid++)
                            {
                                var one = bsc.GainCrest(n.CardId, n.CardName, pid, n.CrestDef);
                                if (one != null) created.Add(one);
                            }
                            e = created.Count > 0 ? created[^1] : null;
                        }
                        else
                        {
                            e = bsc.GainCrest(n.CardId, n.CardName, scope.ResolvePlayer(n.ToOwner), n.CrestDef);
                        }
                    }
                    else e = null;
                }
                else
                {
                    if (SpawnAndCollect(n.CardId, n.ToZone, scope.ResolvePlayer(n.ToOwner), created) != null)
                    {
                        scope.LastSpawnedCardId = n.CardId;
                        if (scope.Source.HasValue)
                        {
                            var srcLive1 = _world.GetLive(scope.Source.Value.EntityId, scope.Source.Value.EntrySerial);
                            if (srcLive1 != null) srcLive1.LastSpawnedCardId = n.CardId;
                        }
                    }
                }
                // 仅当实体真正落入目标区域时才记入 created，防止满场销毁卡被赋予疾驰/守护（178 号文档 9.1）
                if (e != null && e.Zone == n.ToZone) created.Add(e);
            }
        }
        finally
        {
            if (bsDeckSpawn != null) bsDeckSpawn.EndDeckBatch(deckSpawnOwner);
        }
        // ---- $created 的写入策略 ----
        //
        // 连续两个 SpawnCardNode 来自同一个句子：
        //   "Summon an Enhanced Puppet and Puppet."
        //   "Enhance (7): Give them Storm."
        // 第二个会覆盖第一个的 $created，于是 Give them 只作用到第二只。
        //
        // 判据：上一条指令也是 SpawnCardNode。此时**追加**而不是覆盖。
        var frame = _frames?.Count > 0 ? _frames[^1] : null;
        bool consecutive = frame != null && frame.Ip > 0
                           && frame.Ip - 1 < frame.Code.Count
                           && frame.Code[frame.Ip - 1] is SpawnCardNode;

        if (consecutive)
        {
            var merged = new List<RuntimeEntity>(scope.Read(n.OutSlot).Count);
            foreach (var r in scope.Read(n.OutSlot))
            {
                var prev = _world.GetLive(r.EntityId, r.EntrySerial);
                if (prev != null) merged.Add(prev);
            }
            merged.AddRange(created);
            scope.Bind(n.OutSlot, merged);
        }
        else
        {
            scope.Bind(n.OutSlot, created);
        }

        // 无论单次还是连续召唤，都把当前 $created 槽位同步到源实体上。
        //
        // 早先这段只写在 else 分支里，于是「Summon A and B」的第二只
        // 不会进 LastCreatedRefs —— 后续 "Give them Storm" 少喂一只。
        // 跨能力域的 them/it 回指（Evolve 召唤 -> Super-Evolve 强化）也依赖它。
        if (scope.Source != null && n.OutSlot == TargetSpec.SlotCreated)
        {
            var srcRef = scope.Source.Value;
            var carrier = _world.GetLive(srcRef.EntityId, srcRef.EntrySerial);
            if (carrier != null)
            {
                carrier.LastCreatedRefs.Clear();
                carrier.LastCreatedRefs.AddRange(scope.Read(n.OutSlot));
            }
        }

        // 往牌组生成卡牌后必须洗牌：
        // 「时空掌握者」进化时往牌组洗入 10 张，不洗就全垫在牌库底端。
        if (n.ToZone == ZoneRef.Deck && created.Count > 0 && _world is Battle.BattleState bsDeck)
            bsDeck.ShuffleZone(ZoneRef.Deck, scope.ResolvePlayer(n.ToOwner));

        return false;
    }

    private RuntimeEntity SpawnAndCollect(int cardId, ZoneRef zone, int owner, List<RuntimeEntity> results)
    {
        var extras = zone == ZoneRef.Hand && _world is Battle.BattleState ? new List<RuntimeEntity>() : null;
        var main = extras != null && _world is Battle.BattleState state
            ? state.SpawnCard(cardId, zone, owner, extras)
            : _world.SpawnCard(cardId, zone, owner);
        if (main?.Zone == zone) results.Add(main);
        if (extras != null) results.AddRange(extras);
        return main;
    }

    /// <summary>
    /// 整副牌库替换："Replace your deck with the Apocalypse Deck"。
    ///
    /// 牌组名必须能在 DeckDefTable 里解析；解析不到就抛错。
    /// 这里不静默装空牌库 —— 空牌库会让玩家下一回合直接 DECK_OUT 判负，
    /// 一个"看起来成功"的失败比报错危险得多。
    /// </summary>
    /// <summary>
    /// 把目标的牌库标记为「含胜利的卡牌」。
    ///
    /// 影之诗规则：牌库抽空时判负；若牌库里是胜利的卡牌，该次抽牌改判胜利。
    /// 这不是「把某张卡改成另一张真实卡牌」——胜利卡没有卡号也没有卡面，
    /// 它只是玩家身上的一个状态位，所以不能走 DoTransform。
    /// </summary>
    private bool DoMarkVictoryCard(MarkVictoryCardNode n, VmScope scope)
    {
        int pid = scope.ResolvePlayer(n.Owner);
        _world.SetVictoryCard(pid);
        return false;
    }

    private bool DoReplaceDeck(ReplaceDeckNode n, VmScope scope)
    {
        int pid = scope.ResolvePlayer(n.Owner);
        var cardIds = ((_world as Battle.BattleState)?.DeckDefs ?? DeckDefs).Expand(n.DeckName);
        if (cardIds == null)
            throw new VmFaultException("未定义的具名牌组: [" + n.DeckName + "]");

        _world.ReplaceDeck(pid, n.DeckName, cardIds);
        return false;
    }

    private bool DoEvolve(EvolveNode n, VmFrame frame)
    {
        var rules = (_world as Battle.BattleState)?.Rules ?? _world.Schema.Rules;
        if (n.IsSuperEvolve && !rules.SuperEvolutionEnabled) return false;
        var scope = frame.Scope;
        var targets = ResolveOrBlock(NormalizeZoneWhere(n.Target), scope, TargetSpec.SlotSelected, frame);
        if (targets == null) return true;
        foreach (var t in targets)
        {
            RecordEffect(t, scope, "进化");
            // 已经进化过的随从不再进化：重复执行 "Evolve this follower"
            // 会无限叠属性（+2/+2 每跑一遍加一次）。
            if (t.IsEvolved) continue;

            t.ApplyEvolution(rules, n.IsSuperEvolve);

            Battle.TurnRunner.BumpEvolutionGauges(_world, t);

            // 超进化同时触发 Evolve 与 Super-Evolve。
            // 且超进化必须把 IsEvolved 也置位——否则「if this follower is evolved」
            // 这类条件在自动超进化后仍然为假。
            // 这是「能力效果自动进化」，不是玩家花 EP/SEP 手动进化。
            // IsManualEvolve = false 让 FlushNextTrigger 跳过 Evolve: / Super-Evolve: 冒号头，
            // 只让 When/Whenever ... evolves 这类事件从句收到事件。
            // 奥义槽依赖「自己随从进化/超进化的次数」，自动进化同样计入。
            var evoKey = _world.Schema.Counter("evolve_count");
            var owner = t.PlayerId;
            _world.WriteCounter(owner, evoKey, _world.ReadCounter(owner, evoKey) + 1);

            _world.EmitEvent(new VmEvent { Kind = CoreEvent.OnEvolve, Subject = EntityRef.From(t), IsManualEvolve = false });
            if (n.IsSuperEvolve)
                _world.EmitEvent(new VmEvent { Kind = CoreEvent.OnSuperEvolve, Subject = EntityRef.From(t), IsManualEvolve = false });
        }

        // 非槽位来源的进化目标要把实际进化到的实体写进 $selected，
        // 后续 "... and give it +1/+1" 才接得上（10564110 索菲娜）。
        // 槽位来源的目标（"evolve them"）不写 —— 那是消费者，不是生产者。
        //
        // 这段曾误粘在 DoRestore 末尾：那会把 $selected 覆写成主战者，
        // 让「先选敌方随从 → 回血 → 对它造成伤害」反手打自己脸上。
        if (n.Target != null && n.Target.SourceKind != TargetSourceKind.Slot && targets.Count > 0)
            scope.Bind(TargetSpec.SlotSelected, targets);

        return false;
    }

    private bool DoTransform(TransformNode n, VmFrame frame)
    {
        var scope = frame.Scope;
        var targets = ResolveOrBlock(NormalizeZoneWhere(n.Target), scope, TargetSpec.SlotSelected, frame);
        if (targets == null) return true;
        if (targets.Count == 0) return false;

        // 变形源是具体卡名：直接变成该卡
        if (n.IntoCardId > 0)
        {
            foreach (var t in targets) _world.TransformEntity(t, n.IntoCardId);
            int caster = scope.ResolvePlayer(ZoneScope.Self);
            var trKey = _world.Schema.Counter("transform_count");
            _world.WriteCounter(caster, trKey, _world.ReadCounter(caster, trKey) + 1);
            return false;
        }

        // 变形源是目标集合（"into exact copies of random followers in your deck"）
        if (n.CopySource != null)
        {
            var refs = _eval.ResolveRef(n.CopySource, scope);
            if (refs.Count == 0) return false;
            bool anyTransformed = false;
            for (int i = 0; i < targets.Count; i++)
            {
                var src = refs[Math.Min(i, refs.Count - 1)];
                int intoId = src.Snapshot?.CardId ?? 0;
                if (intoId > 0)
                {
                    _world.TransformEntity(targets[i], intoId);
                    anyTransformed = true;
                    // 变身成「复制集合」时要连实时状态一起拷：攻防、进化、关键词。
                    // 只换卡号会变成白板印刷属性（174 号文档 2.3）。
                    var srcLive = _world.GetLive(src.EntityId, src.EntrySerial);
                    if (srcLive != null)
                    {
                        targets[i].Attack = srcLive.Attack;
                        targets[i].Life = srcLive.Life;
                        targets[i].MaxLife = srcLive.MaxLife;
                        targets[i].IsEvolved = srcLive.IsEvolved;
                        targets[i].IsSuperEvolved = srcLive.IsSuperEvolved;
                        targets[i].Keywords.Clear();
                        foreach (var k in srcLive.Keywords) targets[i].Keywords.Add(k);
                    }
                }
            }
            if (anyTransformed)
            {
                int caster = scope.ResolvePlayer(ZoneScope.Self);
                var trKey = _world.Schema.Counter("transform_count");
                _world.WriteCounter(caster, trKey, _world.ReadCounter(caster, trKey) + 1);
            }
            return false;
        }

        // 都没有：交给 Battle 层按 CardName 解析
        return false;
    }

    // ---------- 控制流 ----------

    /// <summary>
    /// 模式分支的子作用域。
    /// "give this follower 3 random abilities from the following" 会把目标写进 GrantTarget，
    /// 每个分支都应看到这个目标，因此先把它绑定到子作用域。
    /// </summary>
    /// <summary>
    /// "未激活" 状态位掩码的计数器键。
    /// 位 i 置位 = 选项 i 已被**这个源实体**激活过。
    /// 放在实体计数器上（不是玩家级计数器）是刻意的：
    /// 场上同时有两张 Slaus 时，各自的激活进度互不干扰。
    /// </summary>
    /// 注意：**不能**存成 static readonly 缓存 —— SymbolId 的 Id 由 GameSchema 分配，
    /// 而世界侧的 GameSchema 与编译期 Lexicon 的 Schema 是两个实例，
    /// 缓存下来的 Id 到了世界里会指到别的计数器上（实测写进去的位掩码读不回来）。
    /// 运行时每次从当前对局的符号表查询。
    private SymbolId<CounterTag> ActivationMaskKey => _world.Schema.Counter("mode_activated_mask");

    /// <summary>
    /// 解析「未激活」状态的持有者 —— 即发动这条能力的那个实体。
    ///
    /// 取 Source 优先、Trigger 兜底：能力由卡自己印制，Source 就是它；
    /// 而 "Whenever an allied amulet is destroyed" 这类事件里 Trigger 是那个护符，
    /// 不能拿它当持有者，否则进度会记到别人的头上。
    /// 两者都没有实体（纯玩家级效果）时返回 null，调用方退化为「每次都算未激活」。
    /// </summary>
    private RuntimeEntity ResolveActivationOwner(VmScope scope)
    {
        var s = scope?.Source;
        var live = s.HasValue ? _world.GetLive(s.Value.EntityId, s.Value.EntrySerial) : null;
        if (live != null) return live;
        var t = scope?.Trigger;
        return t.HasValue ? _world.GetLive(t.Value.EntityId, t.Value.EntrySerial) : null;
    }

    private VmScope DeriveForBranch(BranchModeNode n, VmScope parent)
    {
        var sub = parent.Derive();
        if (n.GrantTarget != null)
        {
            var ents = _eval.Resolve(n.GrantTarget, parent);
            if (ents.Count > 0) sub.Bind(TargetSpec.SlotSelected, ents);
        }
        return sub;
    }

    private bool DoConditional(ConditionalNode n, VmScope scope)
    {
        bool matches = _eval.EvalBool(n.Condition, scope);
        var branch = matches ? n.Then : n.Else;
        // 付款块先完成守卫和扣费，再执行效果。两者共用作用域中的随机值。
        if (matches && branch?.FirstOrDefault() is ModifyCounterNode
            { Op: CounterOp.SpendNecromancy or CounterOp.SpendPlayPoints or CounterOp.SpendEvolutionPoints
                or CounterOp.SpendEarthRite, If: null } payment)
            branch = ExecuteCounterPayment(payment, scope) ? branch.Skip(1).ToArray() : n.Else;
        if (branch != null && branch.Count > 0) PushBody(branch, scope.Derive());
        return false;
    }

    private bool ExecuteCounterPayment(ModifyCounterNode payment, VmScope scope)
    {
        int amount = _eval.EvalNum(payment.Delta, scope);
        int player = scope.ResolvePlayer(payment.Owner);
        var source = scope.Source is { } r ? _world.GetLive(r.EntityId, r.EntrySerial) : null;
        bool paid = payment.Op switch
        {
            CounterOp.SpendPlayPoints => CostExecutor.TrySpendPp(_world, player, amount),
            CounterOp.SpendEvolutionPoints => CostExecutor.TrySpendEp(_world, player, amount),
            CounterOp.SpendEarthRite => CostExecutor.TrySpendEarthRite(_world, player, source, payment.Counter, amount),
            _ => CostExecutor.TrySpendNecromancy(_world, player, source, amount),
        };
        if (!paid) return false;
        _world.EmitEvent(new VmEvent { Kind = CoreEvent.OnCounterChange, Amount = -amount, CounterName = payment.Counter.Name, PlayerId = player });
        return true;
    }

    private bool DoLoop(LoopNode n, VmFrame frame)
    {
        var scope = frame.Scope;
        if (n.Body == null || n.Body.Count == 0) return false;

        // 防死循环：每层循环都有硬上限
        int max = Math.Clamp(n.MaxIterations, 1, 100);

        switch (n.Kind)
        {
            case LoopKind.Times:
            {
                int cnt = Math.Clamp(_eval.EvalNum(n.Count, scope), 0, max);
                for (int i = 0; i < cnt; i++) PushBody(n.Body, scope.Derive());
                return false;
            }
            case LoopKind.ForEach:
            {
                var items = _eval.ResolveRef(n.Collection, scope);
                // 帧栈是后进先出，必须倒序压入才能按「从旧到新」正序结算（174 号文档 四.10）。
                var list = items.Take(max).ToList();
                for (int i = list.Count - 1; i >= 0; i--)
                {
                    var s = scope.Derive();
                    s.BindRefs(TargetSpec.SlotItem, new[] { list[i] });
                    PushBody(n.Body, s);
                }
                return false;
            }
            case LoopKind.RepeatUntil:
            {
                // "Repeat until <条件>"：先跑一次，条件不成立就再跑。
                //
                // 用「条件节点 + 自引用」表达，而不是在这里写 C# 循环：
                // 循环体里的每个原子节点都可能挂起等玩家输入（Choose 目标），
                // 一旦挂起就必须能从中途恢复 —— 那是帧栈的职责，
                // 在 C# 里 for/while 一圈圈跑会把挂起状态丢掉。
                //
                // 终止性由 max（MaxIterations 的夹取值）保证：
                // 每进入一次就少一次机会，到 0 就不再递归。
                int budget = _repeatBudgets.TryGetValue(n, out var b) ? b : max;
                if (budget <= 0) { _repeatBudgets.Remove(n); return false; }

                // 条件已成立：停，并清掉本节点的预算记录。
                if (_eval.EvalBool(n.Until, scope)) { _repeatBudgets.Remove(n); return false; }

                _repeatBudgets[n] = budget - 1;

                // 跑一轮 Body，**并把 n 自己接在末尾** —— 这才构成帧栈级的尾递归。
                //
                // 只压 n.Body 是不够的：DoLoop 返回后主循环会 frame.Ip++ 跨过当前
                // LoopNode，而栈顶的 body 跑完就再也不会回到这里 ——
                // 结果是 Body 只执行 1 次循环就结束，且 _repeatBudgets 永久残留。
                var pass = new List<EffectNode>(n.Body) { n };
                PushBody(pass, scope.Derive());
                return false;
            }
            default:
                throw new VmFaultException("未知循环类型：" + n.Kind);
        }
    }

    /// <summary>RepeatUntil 的剩余次数（按节点实例记账，跨挂起可恢复）。</summary>
    private readonly Dictionary<LoopNode, int> _repeatBudgets = new();

    private bool DoBranch(BranchModeNode n, VmFrame frame)
    {
        var opts = n.Options;
        if (opts == null || opts.Count == 0) return false;
        // 下限允许 0：PickCount 可能是动态值（"发动 Y 个，Y 为此卡费用"），
        // 0 费时钳到 1 会凭空多发动一个能力。
        int pickRaw = _eval.EvalNum(n.PickCount, frame.Scope);
        int pick = Math.Clamp(pickRaw, 0, opts.Count);
        if (pick <= 0) return false;

        // 「Increase the number of Modes you can select by 1」的光环。
        // mode_count 早就在卡面上编译出来了（ActionParser:177），但运行时从没人读。
        // 只对 Choose 生效：Random / Sequence 的取数由卡面自己写死，不是玩家可选数。
        if (n.Kind == ModeDispatchKind.Choose)
        {
            var bonusKey = _world.Schema.Counter("mode_count");
            int bonus = _world.ReadCounter(frame.Scope.ResolvePlayer(frame.Scope.Owner), bonusKey);
            if (bonus > 0) pick = Math.Clamp(pick + bonus, 1, opts.Count);
        }

        switch (n.Kind)
        {
            case ModeDispatchKind.Random:
            {
                var idx = Enumerable.Range(0, opts.Count)
                    .OrderBy(_ => _world.Rng.Next()).Take(pick).ToList();
                // 帧栈后进先出 —— 随机选项同样要倒序压栈
                for (int k = idx.Count - 1; k >= 0; k--)
                    PushBody(opts[idx[k]], DeriveForBranch(n, frame.Scope));
                return false;
            }
            case ModeDispatchKind.Sequence:
                // 「按顺序发动以下 N 个能力」：只取前 N 项按顺序执行。
                // pick == 选项总数时即「Activate all of them instead」，此时全部执行；
                // pick < 总数时（官方卡面「按顺序发动以下1个能力」）只执行前 pick 项。
                // 早先无条件压入全部选项，导致 pick=1 的卡把 3 项全跑了。
                for (int i = pick - 1; i >= 0; i--)
                    PushBody(opts[i], DeriveForBranch(n, frame.Scope));
                return false;

            case ModeDispatchKind.RandomUnused:
            case ModeDispatchKind.SequenceUnused:
            {
                // 「随机 / 按序取一个**尚未激活过**的」。
                // 候选池 = 还没被这个源实体激活过的选项下标。
                // 全部激活过时**什么也不做**（不崩、不重来），这是卡面语义：
                // Slaus 只有 3 项，第 4 个回合没有可激活的了。
                var live = ResolveActivationOwner(frame.Scope);
                var unused = new List<int>();
                for (int i = 0; i < opts.Count; i++)
                {
                    int bit = 1 << i;
                    if (live != null && (_world.ReadEntityCounter(live, ActivationMaskKey) & bit) != 0) continue;
                    unused.Add(i);
                }
                if (unused.Count == 0) return false;

                var chosen = n.Kind == ModeDispatchKind.RandomUnused
                    ? unused.OrderBy(_ => _world.Rng.Next()).Take(pick).ToList()
                    : unused.Take(pick).ToList();

                // 先记账再执行：选项本身可能再触发同一能力（"Destroy this crest"），
                // 后置记账会让它从头再来一遍。
                if (live != null)
                {
                    int mask = _world.ReadEntityCounter(live, ActivationMaskKey);
                    foreach (var i in chosen) mask |= 1 << i;
                    _world.WriteEntityCounter(live, ActivationMaskKey, mask);
                }

                for (int k = chosen.Count - 1; k >= 0; k--)
                    PushBody(opts[chosen[k]], DeriveForBranch(n, frame.Scope));
                return false;
            }

            default:
            {
                // Choose：挂起等玩家。
                //
                // MinSelect 必须等于 MaxSelect：
                //   「Select 2 Modes to activate」要求选满 2 个，
                //   写死 1 会让默认策略只选 1 个，第 2 个模式永远不生效。
                //
                // mode_count 光环已经在上面统一并进 pick 了（本方法开头的 Choose 分支），
                // 这里**绝不能**再读一次 —— 重复累加会让杉那查的 +1 变成 +2。
                // MinSelect 必须等于 MaxSelect：「Select 2 Modes」要求选满 2 个。
                return Block(new PendingChoice
                {
                    Player = frame.Scope.Owner,
                    Kind = ChoiceKind.SelectMode,
                    Candidates = Enumerable.Range(0, opts.Count).ToList(),
                    MinSelect = pick,
                    MaxSelect = pick,
                    Slot = "$mode",
                    Prompt = "请选择模式",
                });
            }
        }
    }

    // ---------- 授予 / 复刻 / 宏 ----------

    private bool DoGrant(GrantAbilityNode n, VmFrame frame)
    {
        var scope = frame.Scope;
        var targets = ResolveOrBlock(NormalizeZoneWhere(n.Target), scope, TargetSpec.SlotSelected, frame);
        if (targets == null) return true;
        // Duration 必须一起传：不传就等于永久授予，
        // 「本回合赋予某能力」到了下回合依然生效。
        if (n.Granted == null) return false;
        var granted = n.Granted.NewGrantedInstance();
        granted.GrantKey = n.UniqueKey;
        foreach (var t in targets)
        {
            if (!string.IsNullOrWhiteSpace(n.UniqueKey) && (_world is Battle.BattleState battle
                ? battle.HasGrantKey(t, n.UniqueKey)
                : _world.GrantedAbilities.Any(g => g.e == t
                    && string.Equals(g.ab?.GrantKey, n.UniqueKey, StringComparison.OrdinalIgnoreCase)
                    && !t.IsAbilityLost(g.ab)))) continue;
            RecordEffect(t, scope, "赋予能力");
            _world.GrantAbility(t, granted, n.Duration, scope.Controller);
        }
        return false;
    }

    /// <summary>
    /// 从外部卡池检索并生成。
    ///
    /// 关键点：**复用现成的布尔求值器**。候选卡的属性（费用/攻击/兵种/职业/关键词）
    /// 用一个临时探针实体喂给 EvalBool，于是「发现一张费用 ≤3 的机械随从」
    /// 这类条件不需要任何新语法、任何新求值逻辑。
    /// </summary>
    private void SpawnFromPool(SpawnCardNode n, VmScope scope, int pickCount, List<RuntimeEntity> created)
    {
        // 若 Where 里显式指定了 HasPackExpr（具体卡包范围），自动从全量总表取底座 ——
        // 这样哪怕指定的卡包没勾进当前卡池，只要装在硬盘上就能发现出来。
        bool chaos = (n.CopyFrom != null && n.CopyFrom.Zone == ZoneRef.GlobalPool)
                     || ContainsPackFilter(n.CopyFrom?.Where);
        var owner = scope.ResolvePlayer(n.ToOwner);

        var candidates = new List<CardDef>();
        if (_world is Battle.BattleState bst)
        {
            // 126 轮起 EnumerateDiscoverPool 已不再走混沌发现（放弃跨池）。
            // 但 **显式 pack: 点名**是另一回事：创作者明确写了 "pack.b:..."，
            // 该卡只要装在硬盘上就应该能被发现 —— 这不是混沌随机，是有意引用。
            IEnumerable<CardDef> pool = chaos && bst.Pool?.Catalog != null
                ? bst.Pool.Catalog.EnumerateChaosDiscoverPool(includeTokens: false)
                : bst.EnumerateDiscoverPool(chaos, includeTokens: false);
            foreach (var def in pool)
            {
                if (def == null) continue;
                if (def.Kind is not (CardKind.Follower or CardKind.Spell or CardKind.Amulet)) continue;
                candidates.Add(def);
            }
        }

        // 条件过滤：纯内存探针，$item 与 $self 都绑到它身上。
        if (n.CopyFrom?.Where != null
            && !(n.CopyFrom.Where is ConstBoolExpr cbTrue && cbTrue.Value)
            && candidates.Count > 0)
        {
            var filtered = new List<CardDef>();
            foreach (var def in candidates)
            {
                var probe = new RuntimeEntity
                {
                    EntityId = -1, EntrySerial = 1, Def = def, PlayerId = owner,
                    Zone = ZoneRef.None,
                    Attack = def.BaseAttack, Life = def.BaseLife, MaxLife = def.BaseLife,
                    Cost = def.BaseCost,
                };
                foreach (var tr in def.Traits ?? Array.Empty<SymbolId<TraitTag>>()) probe.Traits.Add(tr);
                if (_world is Battle.BattleState bsMount) bsMount.MountInnateProperties(probe);

                var sub = scope.Derive();
                var probeRef = new[] { EntityRef.From(probe) };
                sub.BindRefs(TargetSpec.SlotItem, probeRef);
                sub.BindRefs(TargetSpec.SlotSelf, probeRef);
                if (_eval.EvalBool(n.CopyFrom.Where, sub)) filtered.Add(def);
            }
            candidates = filtered;
        }

        if (candidates.Count == 0) return;

        bool chooseMode = n.CopyFrom != null && n.CopyFrom.Mode == SelectMode.Choose;
        if (!chooseMode)
        {
            // 随机生成 Y 张
            for (int i = 0; i < pickCount; i++)
            {
                var pick = candidates[_world.Rng.Next(candidates.Count)];
                var made = SpawnAndCollect(pick.CardId, n.ToZone, owner, created);
                if (made != null && made.Zone == n.ToZone)
                    scope.LastSpawnedCardId = pick.CardId;
            }
            return;
        }

        // 发现模式：不放回抽样 X 张（1~5），玩家从中选 Y 张。
        int rawOffer = n.OfferCountExpr != null ? _eval.EvalNum(n.OfferCountExpr, scope) : n.OfferCount;
        int offerX = Math.Clamp(rawOffer > 0 ? rawOffer : 3, 1, 5);
        int actualOffer = Math.Min(offerX, candidates.Count);
        int actualPick = Math.Clamp(pickCount, 1, Math.Max(1, actualOffer));

        var shuffled = candidates.OrderBy(_ => _world.Rng.Next()).Take(actualOffer).ToList();
        var ids = shuffled.Select(c => c.CardId).ToList();

        var slot = string.IsNullOrEmpty(n.OutSlot) ? TargetSpec.SlotCreated : n.OutSlot;
        Block(new PendingChoice
        {
            Kind = ChoiceKind.DiscoverCard,
            Player = scope.Owner,
            Candidates = ids,
            MinSelect = actualPick,
            MaxSelect = actualPick,
            Slot = slot,
            Prompt = "discover|" + (int)n.ToZone + "|" + owner,
        });
    }

    /// <summary>Where 里是否显式指定了卡包范围。</summary>
    private static bool ContainsPackFilter(BoolExpr e) => e switch
    {
        HasPackExpr => true,
        AndExpr a => a.Items.Any(ContainsPackFilter),
        OrExpr o => o.Items.Any(ContainsPackFilter),
        NotExpr nt => ContainsPackFilter(nt.Inner),
        _ => false,
    };

    /// <summary>给资源计数器挂载能力（faith 等）。</summary>
    private bool DoGrantCounter(GrantCounterAbilityNode n, VmScope scope)
    {
        _world.GrantCounterAbility(scope.ResolvePlayer(n.Owner), n.Counter, n.Granted);

        // 挂上去的是**常驻修正**（如 "Increase the number of Modes you can select by 1."）时，
        // 它不会再有第二次触发机会 —— 只登记进表就永远不会执行。
        // 常驻修正的语义就是「立刻生效并一直生效」，所以这里当场跑一遍它的 Body。
        //
        // 例：Sham-Nacha 扣 10 信仰后给信仰挂这条，玩家的 mode_count 应当立即 +1，
        // 否则「信仰满 10 之后可以多选一个模式」永远不成立。
        if (n.Granted?.Trigger != null
            && n.Granted.Trigger.Event == CoreEvent.PassiveAura
            && n.Granted.Body != null && n.Granted.Body.Count > 0)
            PushBody(n.Granted.Body, scope.Derive());
        return false;
    }

    private bool DoInvoke(InvokeAbilityNode n, VmScope scope, VmFrame frame)
    {
        // 必须走 ResolveOrBlock：目标的选法可能是 Choose（「启动 1 个己方护符」），
        // 直接调 _eval.Resolve 在 Choose 模式下返回空列表 ——
        // 既不弹选择框、也不复刻任何东西，表现为「这张卡什么都没做」。
        var targets = ResolveOrBlock(NormalizeZoneWhere(n.Target), scope, TargetSpec.SlotSelected, frame);
        if (targets == null) return true;      // 已挂起，等待玩家选目标
        if (n.Event == CoreEvent.OnDestroy)
        {
            foreach (var target in targets.AsEnumerable().Reverse()) InvokeLastWords(target, scope);
            return false;
        }
        foreach (var t in targets.AsEnumerable().Reverse())
        {
            bool isOtherTargetFanfare = n.Event == CoreEvent.OnPlay
                && scope.Source is { } callerRef && callerRef.EntityId != t.EntityId;
            if (isOtherTargetFanfare && t.Def?.PlayVariants?.Count > 0) continue;

            // 与复制和夺取共用有效能力的查询，包含运行时授予并尊重沉默。
            foreach (var ab in SelfTriggeredAbilities(t, n.Event).Reverse())
            {
                // 防自递归：复刻同卡号的自身能力会无限压栈直到熔断。
                if (ReferenceEquals(ab, frame?.Ability) || IsFanfareSuppressed(t, ab)) continue;
                if (isOtherTargetFanfare)
                {
                    if (ab.Costs?.Any(c => c.Kind == CostKind.UsePp
                        && string.Equals(c.Label, "enhance", StringComparison.OrdinalIgnoreCase)) == true) continue;
                    if (ContainsManualChoiceForInvoke(ab.Body)) continue;
                    var invocation = new VmEvent
                    {
                        Kind = CoreEvent.OnPlay, PlayerId = t.PlayerId,
                        Subject = EntityRef.From(t), IsDirectInvocation = true,
                    };
                    var activation = TriggerScope(invocation, t, ab, null);
                    activation.AllowSelectionHistoryFallback = false;
                    bool granted = _world.GrantedAbilities.Any(g => g.e == t && ReferenceEquals(g.ab, ab));
                    PushBody(ab.Body, activation, t, ab, pendingActivation: true, requiresGrantedAbility: granted);
                    continue;
                }

                // 子作用域必须把 Source 与 $self 指向**被复刻的那个实体**：
                // 「启动 $selected 里的护符」时，护符能力里的 $self 应当是护符自己，
                // 而不是施法的那张卡。
                var sub = scope.Derive(t.PlayerId);
                sub.Source = sub.Trigger = EntityRef.From(t);
                sub.SourceAbility = ab;
                sub.SourceAura = null;
                sub.Bind(TargetSpec.SlotSelf, new[] { t });
                if (ab.Condition != null && ab.Condition is not ConstBoolExpr { Value: true } && !_eval.EvalBool(ab.Condition, sub))
                    continue;
                PushBody(ab.Body, sub, t, ab);
            }
        }
        return false;
    }

    private static bool ContainsManualChoiceForInvoke(IReadOnlyList<EffectNode> body)
    {
        if (body == null) return false;
        foreach (var node in body)
        {
            if (Battle.PreChoiceInspector.ChooseTargetOf(node)?.Mode == SelectMode.Choose) return true;
            switch (node)
            {
                case BranchModeNode bm when bm.Kind == ModeDispatchKind.Choose || bm.Options?.Any(ContainsManualChoiceForInvoke) == true:
                case SpawnCardNode sp when sp.CopyFrom?.Mode == SelectMode.Choose
                    || sp.SourceKind == CardSourceKind.PoolQuery && (sp.OfferCountExpr != null || sp.OfferCount > 1):
                case BurialRiteNode:
                case MergeBoardNode { Partner.Mode: SelectMode.Choose }:
                case MountPilotNode { Pilot.Mode: SelectMode.Choose }:
                    return true;
                case ConditionalNode c when ContainsManualChoiceForInvoke(c.Then) || ContainsManualChoiceForInvoke(c.Else):
                    return true;
                case LoopNode l when ContainsManualChoiceForInvoke(l.Body):
                    return true;
            }
        }
        return false;
    }

    private void InvokeLastWords(RuntimeEntity target, VmScope caller)
    {
        if (target.Zone != ZoneRef.Board || target.IsSilenced) return;
        var battle = _world as Battle.BattleState;
        if (battle?.IsImmuneToEffectFrom(target, caller.Source) == true) return;

        var local = new VmEvent
        {
            Kind = CoreEvent.OnDestroy,
            Subject = EntityRef.From(target),
            PlayerId = target.PlayerId,
            IsDirectInvocation = true,
        };
        var printed = target.LastWordsRemoved ? Array.Empty<AbilityDef>() : target.Def?.Abilities ?? Array.Empty<AbilityDef>();
        var candidates = printed.Select(a => (Ability: a, Granted: false, Aura: (AuraGrantSource?)null))
            .Concat(_world.GrantedAbilities.Where(g => g.e == target)
                .Select(g => (Ability: g.ab, Granted: true, Aura: (AuraGrantSource?)null)));
        if (battle != null)
            candidates = candidates.Concat(battle.AuraGrantedAbilities(target, CoreEvent.OnDestroy)
                .Select(g => (Ability: g.Ability, Granted: false, Aura: (AuraGrantSource?)g.Source)));

        foreach (var (ability, granted, aura) in candidates.Reverse())
        {
            if (ability?.IsOwnLastWords != true || target.IsAbilityLost(ability, aura)) continue;
            if (_frames.Any(f => !f.PendingActivation && f.OwnerEntity == target && ReferenceEquals(f.Ability, ability)
                                 && f.AuraSource == aura)) continue;
            var activation = TriggerScope(local, target, ability, aura);
            activation.AllowSelectionHistoryFallback = false;
            PushBody(ability.Body, activation, target, ability, pendingActivation: true,
                requiresGrantedAbility: granted, auraSource: aura);
        }
    }

    /// <summary>
    /// 宏展开。
    ///
    /// 未实现的宏必须报错，不能静默跳过 ——
    /// 静默跳过意味着一张卡的能力在实战中凭空消失，而且没有任何痕迹。
    /// </summary>
    private bool DoMacro(MacroNode n, VmScope scope)
    {
        var args = n.Args?.Select(a => _eval.EvalNum(a, scope)).ToList() ?? new List<int>();
        var body = _world.ExpandMacro(n.Macro, args, scope);

        if (body == null || body.Count == 0)
            throw new VmFaultException("机制宏未实现：" + n.Macro.Name + "（展开结果为空，效果会凭空消失）");

        PushBody(body, scope.Derive());
        return false;
    }
}
