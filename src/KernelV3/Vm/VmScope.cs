using System;
using System.Collections.Generic;
using System.Linq;
using ShadowverseFan.KernelV3.Core;

namespace ShadowverseFan.KernelV3.Vm;

// ============================================================================
// 执行作用域 (VmScope)
//
// 这是对 Bloodymoon「五个上下文元素散落在参数里」的正面解法。
// Bloodymoon 的 AddEffect 签名：
//   AddEffect(group, source, manualTargets, EffectsIndex, log)
// 五个参数全是上下文的一个片段，没有一个是完整的上下文。
//
// V3 把它们统一成一个对象：
//   Registers   ← manualTargets / ctxEntities 的强类型版本（槽位寄存器）
//   TriggerEvent← log
//   Source/Trigger/Chosen ← 对应 SVLab 的 context 五字段
// ============================================================================

public sealed class VmScope
{
    /// <summary>
    /// 谁在发起这次效果（AST 的相对视角：Self / Opponent）。
    /// 注意：这不是玩家编号，不能直接传给世界。传给世界前必须经 ResolvePlayer()。
    /// </summary>
    public ZoneScope Owner { get; init; }

    /// <summary>
    /// 绝对玩家编号：0 = 先手，1 = 后手。
    /// AST 是相对视角（这张卡的拥有者 vs 他的对手），战斗世界是绝对身份。
    /// 两者混用会导致「后手玩家打出的『伤害所有敌方随从』打在自己随从上」。
    /// </summary>
    public int Controller { get; init; }

    /// <summary>
    /// 上一次真正召唤成功的卡 ID。
    /// "Summon a X. ... summon 2 instead." 里第二句没有卡名，
    /// 靠这个记录补上前一句的卡（CardSourceKind.CopyOfPrevious）。
    /// </summary>
    private int _lastSpawnedCardId;

    /// <summary>
    /// 上一次真正召唤成功的卡 ID。写入时同步向上传播到父帧 ——
    /// if/else、modes、repeat 块内召唤的卡，块外的 spawn_previous 也要能读到
    /// （175 号第二部分 2 的同类问题）。
    /// </summary>
    public int LastSpawnedCardId
    {
        get => _lastSpawnedCardId;
        set
        {
            _lastSpawnedCardId = value;
            if (Parent != null) Parent.LastSpawnedCardId = value;
        }
    }

    /// <summary>把 AST 的相对视角翻译成世界的绝对玩家编号。</summary>
    public int ResolvePlayer(ZoneScope relative) => relative switch
    {
        ZoneScope.Self => Controller,
        ZoneScope.Opponent => 1 - Controller,
        _ => -1,   // Any：双方
    };

    /// <summary>来源卡（可能已离场，所以同时存快照）。</summary>
    public EntityRef? Source { get; set; }

    /// <summary>触发本次能力的实体。</summary>
    public EntityRef? Trigger { get; set; }

    /// <summary>触发事件本身（对应 Bloodymoon 的 PowerLogEntry）。</summary>
    public VmEvent? Event { get; set; }

    /// <summary>本次选择的结果（对应 SVLab 的 context.chosen）。</summary>
    public EntityRef? Chosen { get; set; }

    /// <summary>
    /// 槽位寄存器 —— 取代 V2 的单槽位 Scope.Previous。
    /// 键是槽位名（$self / $selected / $created / $trigger / $item / 玩家自定义）。
    /// </summary>
    public Dictionary<string, List<EntityRef>> Registers { get; } = new(StringComparer.Ordinal);

    /// <summary>当前循环的迭代次数（防死循环用）。</summary>
    public int LoopDepth { get; set; }

    // ---------- 槽位操作 ----------

    public void Bind(string slot, IEnumerable<RuntimeEntity> entities)
    {
        if (string.IsNullOrEmpty(slot)) return;
        SetSlot(slot, entities?.Where(e => e != null).Select(EntityRef.From).ToList()
                        ?? new List<EntityRef>());
    }

    /// <summary>
    /// 写槽位。$item 是循环/过滤的**局部**变量，只在当前帧可见；
    /// 其余槽位（$selected / $created / $choose1..N）是本次能力的共享状态，
    /// 必须同步给父帧，否则 if/else、modes、repeat 块里选中的目标
    /// 传不出块外（174 号文档 三.2）。
    /// </summary>
    private void SetSlot(string slot, List<EntityRef> list)
    {
        Registers[slot] = list;
        bool isItem = string.Equals(slot, Ast.TargetSpec.SlotItem, StringComparison.Ordinal);
        if (!isItem && Parent != null) Parent.SetSlot(slot, list);
    }

    public void BindRefs(string slot, IEnumerable<EntityRef> refs)
    {
        if (string.IsNullOrEmpty(slot)) return;
        // 必须走 SetSlot：向父帧传播，否则 if/else、modes、repeat 块内
        // 生成的 $created 传不出块外（175 号第二部分 2）。
        SetSlot(slot, refs?.ToList() ?? new List<EntityRef>());
    }

    /// <summary>本能力域内已执行过多少次 Select（供 $choose1..$chooseN 分槽）。</summary>
    public int SelectSequence { get; set; }

    /// <summary>
    /// 登记一次 Select 的结果：
    ///   · 写入序数槽位 $choose{K}（K = 本次是第几次 Select）
    ///   · 同时照常写入/追加 outSlot（通常是 $selected）
    ///
    /// 双写是刻意的：
    ///   "Select an allied and enemy follower and destroy them" 的 them 需要
    ///   $selected 里同时有两个；而 "the second selected follower's attack"
    ///   需要 $choose2 单独指第二张。
    /// </summary>
    public void BindSelection(string outSlot, IEnumerable<EntityRef> refs, bool append)
    {
        var list = refs?.ToList() ?? new List<EntityRef>();
        // 序数编号必须由**根作用域**统一分配：子帧各自 ++ 会让
        // 「第 1 次 / 第 2 次 Select」在父子帧里撞号，$choose1 被覆盖。
        int idx = NextSelectIndex();
        SetSlot(Ast.TargetSpec.SlotChoose(idx), list);

        string slot = string.IsNullOrEmpty(outSlot) ? Ast.TargetSpec.SlotSelected : outSlot;
        if (append)
        {
            var merged = Read(slot).ToList();
            merged.AddRange(list);
            SetSlot(slot, merged);
        }
        else
        {
            SetSlot(slot, list);
        }
    }

    /// <summary>
    /// 在根作用域递增 Select 序号，并把结果同步回**当前子帧**。
    ///
    /// 只返回根序号而不回写，会让子帧自己的 SelectSequence 停在 0；
    /// CardVm.SubmitChoice 备份跨时机 LastChooseRefs 时按
    /// frame.Scope.SelectSequence 循环，于是少备份一次（175 号后续 2）。
    /// </summary>
    private int NextSelectIndex()
        => SelectSequence = (Parent != null ? Parent.NextSelectIndex() : SelectSequence + 1);

    public IReadOnlyList<EntityRef> Read(string slot)
        => slot != null && Registers.TryGetValue(slot, out var list)
           ? list
           : Array.Empty<EntityRef>();

    public void Clear(string slot) => Registers.Remove(slot);

    /// <summary>派生一个子作用域（循环体 / 子帧）。寄存器独立，来源信息继承。</summary>
    /// <summary>
    /// 玩家在发动前预选阶段已选好的答案队列。
    ///
    /// **挂在作用域上而不是帧上**：条件分支、模式分支、替代分支都会
    /// PushBody 出新帧，帧上的属性不会传下去；而 Derive() 会把作用域
    /// 一路继承给所有子帧。挂在 scope 上，整棵子帧树共享同一个队列。
    /// </summary>
    public Queue<IReadOnlyList<int>> PreCommittedChoices { get; set; }

    /// <summary>重发的两次指定均等待玩家确认，即使只有一个合法目标。</summary>
    internal bool PromptForSingleTarget { get; set; }

    /// <summary>是否允许从本卡以前的能力结算中读取目标和序数槽位。</summary>
    internal bool AllowSelectionHistoryFallback { get; set; } = true;

    /// <summary>
    /// 本次能力结算所对应的那条 AbilityDef。
    /// 用于给 RuntimeEntity.EffectHistory 记「是哪一段能力造成的」，
    /// 左上角弹窗据此在来源卡的完整卡面里精准高亮那一段。
    /// </summary>
    public Ast.AbilityDef SourceAbility { get; set; }
    internal AuraGrantSource? SourceAura { get; set; }

    /// <summary>父作用域。子帧绑定非 $item 槽位时同步向上传播。</summary>
    public VmScope Parent { get; set; }

    private Dictionary<(int Counter, int Count), int[]> _splitResults;

    internal Dictionary<(int Counter, int Count), int[]> SplitResults
        => Parent != null && Controller == Parent.Controller && Source?.EntityId == Parent.Source?.EntityId
            && ReferenceEquals(SourceAbility, Parent.SourceAbility)
            ? Parent.SplitResults : _splitResults ??= new();

    public VmScope Derive(int? controller = null)
    {
        var s = new VmScope
        {
            Owner = Owner,
            Controller = controller ?? Controller,
            Source = Source,
            Trigger = Trigger,
            Event = Event,
            Chosen = Chosen,
            LoopDepth = LoopDepth + 1,
            // 关键：子帧共享同一个队列引用，而不是复制一份。
            PreCommittedChoices = PreCommittedChoices,
            PromptForSingleTarget = PromptForSingleTarget,
            AllowSelectionHistoryFallback = AllowSelectionHistoryFallback,
            SourceAbility = SourceAbility,
            SourceAura = SourceAura,
            // 序数槽位编号必须跟着子帧走：
            //   loop / 分支里的 Select 若把计数归零，第二次迭代会重新写 $choose1，
            //   把上一轮选中的目标覆盖掉。
            SelectSequence = SelectSequence,
            // 必拷：跨时机 CopyOfPrevious（"入场曲召唤 X，超进化时改为召唤 2 个"）
            // 的第二句跑在全新 scope 里，不拷就永远是 0（174 号文档 四.11）。
            LastSpawnedCardId = LastSpawnedCardId,
            Parent = this,
        };
        foreach (var kv in Registers) s.Registers[kv.Key] = new List<EntityRef>(kv.Value);
        return s;
    }
}

/// <summary>触发事件的描述（对应 Bloodymoon 的 PowerLogEntry）。</summary>
public sealed class VmEvent
{
    public CoreEvent Kind { get; init; }
    /// <summary>能力主动发动的上下文，只用于该能力的结算。</summary>
    internal bool IsDirectInvocation { get; init; }
    /// <summary>事件主体。</summary>
    public EntityRef? Subject { get; init; }
    /// <summary>事件副体（攻击目标 / 被弃的牌…）。</summary>
    public EntityRef? Object { get; init; }
    public IReadOnlyList<EntityRef> RelatedCards { get; init; }
    /// <summary>事件携带的数值。OnAddToHand 使用该张牌入手时的手牌张数。</summary>
    public int Amount { get; init; }

    // UI-only source category for OnDamaged; null for legacy/unknown. Internal
    // keeps native observation and ordinary serialized event fields unchanged.
    internal bool? VisualAbilityDamage { get; init; }

    /// <summary>
    /// 事件携带的第二个数值。
    /// 身材变化时 Amount 放攻击分量、这里放生命分量 ——
    /// 少了它，UI 只能显示 +2 却显示不出 +2/+2。
    /// OnSummon 用 1 表示由能力进入战场，用 0 表示从手牌正常或结晶打出。
    /// OnKeywordModified 用 1 表示本次实际获得该关键词。OnBanish 保存来源区域的 ZoneRef。
    /// </summary>
    public int SecondaryAmount { get; init; }

    /// <summary>OnAbilityActivated 专用：本次发动的那条具体 AbilityDef。</summary>
    public Ast.AbilityDef ActivatedAbility { get; init; }

    /// <summary>
    /// 这次进化是不是玩家手动花 EP/SEP 触发的。
    /// 只有手动进化才发动卡面的 Evolve: / Super-Evolve: 冒号头；
    /// 能力效果自动进化只触发 When/Whenever ... evolves 类事件从句。
    /// </summary>
    public bool IsManualEvolve { get; init; }

    /// <summary>
    /// 本次破坏（OnDestroy）是否为本次超进化攻击选定的防守者、
    /// 且已走过唯一一次原生溢出伤害结算路径。旁侧扫场死亡不是击飞。
    /// 前端据此播放该实体撞向所属主战者的演出；不通过全局攻击布尔推断。
    /// </summary>
    public bool KnockedBackBySuperEvolve { get; init; }

    /// <summary>变动的计数器名（OnCounterChange 专用）。</summary>
    public string CounterName { get; init; }

    /// <summary>该事件归属的玩家（绝对编号）。</summary>
    public int PlayerId { get; init; } = -1;

    /// <summary>
    /// 待机列入列优先级（数值越小越先），见 R-3.3：
    ///   10 入场曲 / 进化时 / 超进化时 / 启动
    ///   20 场上出现时
    ///   30 攻击方 攻撃时 / 交戦时
    ///   40 被攻击方 交戦时
    ///   50 当前回合玩家 纹章 / 信仰
    ///   60 当前回合玩家 场上卡
    ///   70 非当前回合玩家 纹章
    ///   80 非当前回合玩家 场上卡
    ///   90 直接召唤
    /// </summary>
    public int Priority { get; init; } = -1;

    /// <summary>
    /// 事件的默认入列优先级（R-3.3）。
    /// 没有显式指定 Priority 时按这里取值。
    /// </summary>
    public int EffectivePriority => Priority >= 0 ? Priority : DefaultPriorityOf(Kind);

    private static int DefaultPriorityOf(CoreEvent k) => k switch
    {
        // 5：魔力增幅 —— 必须排在法术自身效果（10）**之前**结算，
        // 否则「打出过牌法术」会先把牌抽进手牌，再由增幅给刚抽上手的牌减费（174 号文档 一.1）。
        CoreEvent.OnSpellboost => 5,

        // 10：入场曲 / 进化时 / 超进化时 / 启动
        CoreEvent.OnPlay or CoreEvent.OnEvolve or CoreEvent.OnSuperEvolve
            or CoreEvent.OnEngage or CoreEvent.OnFuse => 10,

        // 15：回合开始 / 结束 —— 必须排在吟唱归零触发的 OnDestroy(20) 之前，
        // 否则「回合开始时」能力会被自己的倒计时抢先送进墓地（174 号文档 二.6）。
        //    协作计数同理：入场曲(10)之后、进入战场时(20)之前（174 号文档 一.3）。
        CoreEvent.TurnStart or CoreEvent.TurnEnd or CoreEvent.OnRallyCount => 15,

        // 20：场上出现时 / 离场与破坏 / 受伤回复
        CoreEvent.OnEnterField or CoreEvent.OnLeaveField or CoreEvent.OnDestroy
            or CoreEvent.OnDamaged or CoreEvent.OnHealed or CoreEvent.OnSummon or CoreEvent.OnInvoke => 20,

        // 30/40：攻撃时 / 交戦时
        CoreEvent.OnAttack => 30,
        CoreEvent.OnAttacked => 35,
        CoreEvent.OnClash => 40,

        // 90：直接召唤
        _ => 60,
    };
}
