using System;
using System.Collections.Generic;
using System.Linq;
using ShadowverseFan.KernelV3.Core;

namespace ShadowverseFan.KernelV3.Ast;

// ============================================================================
// 动作节点 —— 16 个正交原子指令 + 1 个宏节点
//
// V2 的 93 个 Verb 里实际只用了 9 个，其余 84 个都是从 SV1 枚举抄来、
// 与本引擎的语义完全无关（InvokeVoice / InvokeEmote / ForceAvarice …）。
//
// 更严重的是「正交维度污染」：
//   Damage / DamageAll / DamageRandom 是三个 Verb，
//   但 TargetSpec 里已经有 Mode = Choose / All / Random —— 两处都能表达「打全体」，会打架。
//
// V3 的收敛原则：一个物理变化 = 一个节点类型；如何选目标由 TargetSpec 决定。
// ============================================================================

public abstract class EffectNode
{
    /// <summary>
    /// 本节点可选的前置条件（满足才执行）。
    ///
    /// 必须是 set 而不是 init：PyAST 的 @if 装饰器要在构造之后把条件挂到
    /// 已有节点上。改成包一层 ConditionalNode 会让 AST 节点类型变化，
    /// 往返回来就从 @if 变成了 if，结构不同构。
    /// </summary>
    public BoolExpr If { get; set; }
}

// ---------- 1. 选择目标 ----------

/// <summary>显式选择目标并写入槽位（Select X...）。</summary>
public sealed class SelectTargetNode : EffectNode
{
    public TargetSpec Target { get; init; }
    public string OutSlot { get; init; } = TargetSpec.SlotSelected;

    /// <summary>
    /// true = 把本次选中的目标**追加**到 OutSlot 已有的列表末尾，而不是清空覆盖。
    ///
    /// "Select an allied and enemy follower on the field and destroy them"（10151310）
    /// 需要连选两次、最后一起处理 —— 第二次必须累加而不是覆盖，
    /// 否则只会破坏最后一个目标。
    /// </summary>
    public bool AppendToSlot { get; init; }
}

// ---------- 2. 伤害 ----------

/// <summary>造成伤害。分伤由 IsSplit 表达，群体由 Target.Mode 表达。</summary>
public sealed class DealDamageNode : EffectNode
{
    public TargetSpec Target { get; init; }
    public NumExpr Amount { get; init; }
    /// <summary>按已解析的目标顺序分别造成伤害。多出的目标不会受到伤害。</summary>
    public IReadOnlyList<int> OrderedAmounts { get; init; }
    /// <summary>true 表示把总伤害分配给目标们（Deal N damage split）。</summary>
    public bool IsSplit { get; init; }
    /// <summary>伤害来源是否为能力（影响「能力伤害免疫」类判定）。</summary>
    public bool IsAbility { get; init; } = true;
}

// ---------- 3. 恢复 ----------

/// <summary>恢复生命。完全恢复由 FullRestore 表达。</summary>
public sealed class RestoreLifeNode : EffectNode
{
    public TargetSpec Target { get; init; }
    public NumExpr Amount { get; init; }
    public bool FullRestore { get; init; }
}

/// <summary>通过伤害或回复向指定的当前生命值调整，保留原有生命上限。</summary>
public sealed class AdjustLifeNode : EffectNode
{
    public TargetSpec Target { get; init; }
    public NumExpr Value { get; init; }
}

/// <summary>恢复随从本回合的攻击次数。</summary>
public sealed class ResetAttackNode : EffectNode
{
    public TargetSpec Target { get; init; }
}

// ---------- 4. 属性修改 ----------

public enum StatModOp { Add = 0, Set, Swap, Multiply }

public enum DurationKind
{
    Permanent = 0,
    ThisTurn,
    ThisMatch,
    UntilEndOfOpponentTurn,
    UntilStartOfOwnTurn,
    UntilEndOfNextOwnTurn,
    NextOwnTurnOnly,
}

/// <summary>修改攻防（+2/+2 / set to X/Y / swap）。</summary>
public sealed class ModifyStatsNode : EffectNode
{
    public TargetSpec Target { get; init; }
    public StatModOp Op { get; init; } = StatModOp.Add;

    // null 表示「不修改这一项」，与「修改为 0」是两件完全不同的事。
    // 默认 Const(0) 会让「Set the attack ... to 4」把生命也赋值成 0，
    // 敌方全场随从当场因 Life<=0 被状态结算炸死。
    public NumExpr Attack { get; init; }
    public NumExpr Life { get; init; }
    public DurationKind Duration { get; init; } = DurationKind.Permanent;
    /// <summary>仅增减生命值上限、不改变当前生命值（如恩眷精灵）。</summary>
    public bool MaxLifeOnly { get; init; }
}

// ---------- 5. 费用修改 ----------

public enum CostModOp { Add = 0, Set, Halve }

/// <summary>修改费用（reduce cost by 1 / set cost to 0）。</summary>
public sealed class ModifyCostNode : EffectNode
{
    internal static bool IsHandCostRule(EffectNode node) => node switch
    {
        ModifyCostNode { Op: CostModOp.Add, Duration: DurationKind.Permanent,
            Target: { SourceKind: TargetSourceKind.Slot, Slot: TargetSpec.SlotSelf } } => true,
        ConditionalNode c => (c.Then is { Count: > 0 } || c.Else is { Count: > 0 })
            && c.Then?.All(IsHandCostRule) != false && c.Else?.All(IsHandCostRule) != false,
        _ => false,
    };

    public TargetSpec Target { get; init; }
    public CostModOp Op { get; init; } = CostModOp.Add;
    public NumExpr Value { get; init; }
    public DurationKind Duration { get; init; } = DurationKind.Permanent;
}

// ---------- 6. 关键词 ----------

public enum KeywordOp { Grant = 0, Remove, SilenceAll }

/// <summary>授予 / 移除关键词（Give Ward / Remove all abilities）。</summary>
public sealed class ModifyKeywordNode : EffectNode
{
    public TargetSpec Target { get; init; }
    public KeywordOp Op { get; init; } = KeywordOp.Grant;
    public Core.SymbolId<Core.KeywordTag> Keyword { get; init; } = Core.SymbolId<Core.KeywordTag>.Invalid;
    public DurationKind Duration { get; init; } = DurationKind.Permanent;

    /// <summary>
    /// 带参关键词的数值（可空）。
    /// 例：max_attacks_per_turn = 2 / damage_cap = 0 / damage_taken_bonus = 1 / mode_pick_bonus = 1。
    /// 没有数值时保持 null，避免把 "上限 0" 和 "没有上限" 混为一谈。
    /// </summary>
    public NumExpr Value { get; init; }
}

// ---------- 7. 授予能力 ----------

/// <summary>授予一段完整子能力（Give it "Last Words: ..."）。</summary>
public sealed class GrantAbilityNode : EffectNode
{
    public TargetSpec Target { get; init; }
    public AbilityDef Granted { get; init; }
    public DurationKind Duration { get; init; } = DurationKind.Permanent;
    public string UniqueKey { get; init; }
}

/// <summary>
/// 给一个**资源计数器**挂载能力（而非给实体）。
///
/// 例：`give your faith "Whenever an allied follower evolves, deal 1 damage to the enemy leader."`
/// —— faith 是主战者持有的计数器，不是场上的实体，所以 GrantAbilityNode 表达不了。
/// 这张能力会在该计数器每次变化时由 Battle 层的计数器监听器触发。
/// </summary>
public sealed class GrantCounterAbilityNode : EffectNode
{
    public Core.SymbolId<Core.CounterTag> Counter { get; init; } = Core.SymbolId<Core.CounterTag>.Invalid;
    public Core.ZoneScope Owner { get; init; } = Core.ZoneScope.Self;
    public AbilityDef Granted { get; init; }
}

// ---------- 8. 生成卡 ----------

public enum CardSourceKind
{
    CardId = 0,
    /// <summary>从某个目标集合复制。</summary>
    CopyOfTarget,
    /// <summary>"Summon 2 instead" —— 重复上一个动作生成的卡，只改次数。</summary>
    CopyOfPrevious,

    /// <summary>
    /// 从外部卡池检索：由 CopyFrom 的 Zone（CardPool / GlobalPool）决定是
    /// 标准发现还是混沌发现；Mode=Random 时直接抽一张，Mode=Choose 时挂起三选一。
    /// </summary>
    PoolQuery,
}

/// <summary>凭空生成（召唤衍生物 / 加手牌 / 复制体）。</summary>
public sealed class SpawnCardNode : EffectNode
{
    /// <summary>
    /// PoolQuery + Choose 时：从池中抽样展示给玩家的候选数 X（1~5，默认 3）。
    /// 玩家实际选取的张数 Y 由 Count 表达。
    /// </summary>
    public int OfferCount { get; init; } = 3;
    /// <summary>动态候选数表达式（非空时优先于 OfferCount，如 offer=ctr:X）。</summary>
    public NumExpr OfferCountExpr { get; init; }
    public CardSourceKind SourceKind { get; init; } = CardSourceKind.CardId;
    public int CardId { get; init; }
    public string CardName { get; init; } = "";
    /// <summary>
    /// 是否是「获得纹章」。
    /// 纹章与普通召唤都是「在一个区域里生成一个实体」，
    /// 但它们的规则完全不同（同名唯一 / 区域上限 5 / 不占战场）。
    /// 没有这个标志，审计时无法将「获得纹章」与「召唤一张卡」区分开。
    /// </summary>
    public bool IsCrest { get; init; }

    /// <summary>
    /// 纹章/信仰的**效果定义**，由主人卡编译期内嵌（见 CardDef.CrestDef）。
    /// 运行时 GainCrest 直接用它成立实体，不再按卡名现造空壳。
    /// </summary>
    /// <remarks>
    /// 必须是 set：解析端在子卡段（crest "..."）解析完之后才能把定义回填回来，
    /// 那时节点早已构造完成。
    /// </remarks>
    public CardDef CrestDef { get; set; }

    /// <summary>
    /// 是否是「exact copy」（完整复制）。
    /// exact：继承源目标当前的攻击力、生命值、费用、已获得的关键词与进化状态。
    /// 非 exact：取源目标对应卡号的初始白板状态。
    /// </summary>
    public bool IsExactCopy { get; init; }

    /// <summary>
    /// 生成后额外附加「亡者」兵种。标准 Reanimate 节点最终按卡池规则处理，
    /// 其他复制节点显式填写此字段时直接附加兵种。
    /// </summary>
    public bool AddDepartedTrait { get; init; }

    /// <summary>SourceKind == CopyOfTarget 时，从哪个目标复制。</summary>
    public TargetSpec CopyFrom { get; init; }
    public Core.ZoneScope ToOwner { get; init; } = Core.ZoneScope.Self;
    public Core.ZoneRef ToZone { get; init; } = Core.ZoneRef.Board;
    public NumExpr Count { get; init; } = NumExpr.Const(1);
    public string OutSlot { get; init; } = TargetSpec.SlotCreated;
}

// ---------- 9. 移区 ----------

/// <summary>现有实体跨区域移动（破坏 / 放逐 / 弃牌 / 抽牌 / 回手 / 回牌库）。</summary>
public sealed class MoveZoneNode : EffectNode
{
    public TargetSpec Target { get; init; }
    public Core.ZoneRef ToZone { get; init; }
    public string OutSlot { get; init; } = TargetSpec.SlotCreated;

    /// <summary>
    /// 这是否是「破坏」。
    /// Destroy 与弃牌 / 流放 / 回手都是「进墓场」，但只有 Destroy 会
    /// 触发谢幕曲、加墓场、记入本局被破坏池。
    /// 不分的话，弃牌会误触发谢幕曲，而法术破坏反而不触发。
    /// </summary>
    public bool IsDestroy { get; init; }
}

// ---------- 10. 变形 ----------

/// <summary>变形为另一张卡。</summary>

/// <summary>
/// 把目标牌换成「胜利的卡牌」（官方 Mjerrabaine 纹章机制）。
///
/// 影之诗规则：牌库抽空时本该判负，但如果牌库里有「胜利的卡牌」，
/// 那次抽牌改为判胜。这个节点标记的是**玩家的胜利状态**，
/// 不是把某张卡改成另一张真实卡牌 —— 它没有卡号、没有卡面。
/// </summary>
public sealed class MarkVictoryCardNode : EffectNode
{
    /// <summary>作用对象：必须是主战者（Own = Self / Opponent）。</summary>
    public Core.ZoneScope Owner { get; init; } = Core.ZoneScope.Self;
}

public sealed class GrantExtraTurnNode : EffectNode
{
    public Core.ZoneScope Owner { get; init; } = Core.ZoneScope.Self;
    public NumExpr Count { get; init; } = NumExpr.Const(1);
}

public sealed class WinMatchNode : EffectNode
{
    public Core.ZoneScope Owner { get; init; } = Core.ZoneScope.Self;
}

/// <summary>使正在执行此动作的能力失效。</summary>
public sealed class LoseThisAbilityNode : EffectNode { }

public enum MergeRemoval { Banish, Remove }

public sealed class MergeBoardNode : EffectNode
{
    public TargetSpec Partner { get; init; }
    /// <summary>从目标集合取两件素材，能力来源可以留在场上。</summary>
    public bool UseSelectedMaterials { get; init; }
    public int ResultCardId { get; init; }
    public string ResultCardName { get; init; } = "";
    public MergeRemoval Removal { get; init; }
    public string OutSlot { get; init; } = TargetSpec.SlotCreated;
}

public sealed class BurialRiteNode : EffectNode
{
    public NumExpr Count { get; init; } = NumExpr.Const(1);
    public string OutSlot { get; init; } = TargetSpec.SlotSelected;
}

public sealed class MountPilotNode : EffectNode
{
    public TargetSpec Pilot { get; init; } = TargetSpec.Trigger;
    public bool PreserveState { get; init; }
}

public sealed class ChangeAffiliationNode : EffectNode
{
    public TargetSpec Target { get; init; } = TargetSpec.Self;
    public SymbolId<ClanTag> Clan { get; init; } = SymbolId<ClanTag>.Invalid;
    public SymbolId<TraitTag> Trait { get; init; } = SymbolId<TraitTag>.Invalid;
    /// <summary>只在目标拥有此兵种时，将其替换为 Trait。</summary>
    public SymbolId<TraitTag> FromTrait { get; init; } = SymbolId<TraitTag>.Invalid;
    public bool ReplaceTraits { get; init; }
}

public sealed class CopyTriggeredAbilitiesNode : EffectNode
{
    public TargetSpec Donor { get; init; }
    public CoreEvent Event { get; init; } = CoreEvent.OnDestroy;
    public bool Steal { get; init; }
}

public sealed class DuplicateHandAdditionsNode : EffectNode
{
    public int CardId { get; init; }
    public string CardName { get; init; } = "";
    public ZoneScope Owner { get; init; } = ZoneScope.Self;
}

public sealed class TransformNode : EffectNode
{
    public TargetSpec Target { get; init; }
    public int IntoCardId { get; init; }
    public string IntoCardName { get; init; } = "";

    /// <summary>
    /// 变形源不是具体卡名而是目标集合时使用。
    /// 例："transform all allied followers into exact copies of random followers in your deck"。
    /// </summary>
    public TargetSpec CopySource { get; init; }
}

// ---------- 11. 进化 ----------

/// <summary>进化 / 超进化。</summary>
public sealed class EvolveNode : EffectNode
{
    public TargetSpec Target { get; init; }
    public bool IsSuperEvolve { get; init; }
}

// ---------- 12. 计数器 ----------

public enum CounterOp { Add = 0, Set, Fill, SpendNecromancy, SpendPlayPoints, SpendEvolutionPoints, SpendEarthRite }

/// <summary>修改计数器（PP / EP / 墓地 / 连击 / 增幅 / 玩家自定义资源）。</summary>
public sealed class ModifyCounterNode : EffectNode
{
    public Core.SymbolId<Core.CounterTag> Counter { get; init; } = Core.SymbolId<Core.CounterTag>.Invalid;
    public CounterOp Op { get; init; } = CounterOp.Add;
    public NumExpr Delta { get; init; } = NumExpr.Const(1);

    /// <summary>
    /// 计数器持有者：
    ///   null  -> 修改主战者级计数器（pp / ep / faith / combo…）
    ///   非 null -> 修改每个目标实体自己的计数器（倒计时 / 魔力增幅 / 单卡变量 X）
    /// </summary>
    public TargetSpec Target { get; init; }

    /// <summary>Target 为 null 时的玩家归属。</summary>
    public Core.ZoneScope Owner { get; init; } = Core.ZoneScope.Self;
}

// ---------- 13. 复刻能力 ----------

/// <summary>复刻本卡某时机的能力（Replicate the effects of this card Fanfare）。</summary>
public sealed class InvokeAbilityNode : EffectNode
{
    public TargetSpec Target { get; init; }
    public Core.CoreEvent Event { get; init; }
}

// ---------- 14. 条件 ----------

/// <summary>条件分支。</summary>
public sealed class ConditionalNode : EffectNode
{
    public BoolExpr Condition { get; init; }
    public IReadOnlyList<EffectNode> Then { get; init; } = Array.Empty<EffectNode>();
    public IReadOnlyList<EffectNode> Else { get; init; } = Array.Empty<EffectNode>();
}

// ---------- 15. 循环 ----------

public enum LoopKind { Times = 0, ForEach, RepeatUntil }

/// <summary>循环控制流（Do this N times / For each / Repeat until）。</summary>
public sealed class LoopNode : EffectNode
{
    public LoopKind Kind { get; init; }
    public NumExpr Count { get; init; }
    public TargetSpec Collection { get; init; }
    public BoolExpr Until { get; init; }
    public IReadOnlyList<EffectNode> Body { get; init; } = Array.Empty<EffectNode>();
    /// <summary>硬上限，防止玩家 DIY 出无限循环。默认 30。</summary>
    public int MaxIterations { get; init; } = 30;
}

// ---------- 16. 模式分支 ----------

// 几种引导句是**互不相同**的语义，不能压成一种：
//
//   "Select a Mode to activate."                                 → Choose      玩家手选
//   "Activate 2 random abilities from the following."            → Random      随机取 N
//   "Activate an ability in sequence from the following."        → Sequence    按 1→2→3 全部自动执行
//
// 后两个带 "that hasn't been activated yet"（"未激活过"）时，必须再分出两种：
// 它们与前面两种**正交**——「未激活」是跨回合的持久状态，不是选取方式。
// 把它硬塞进 Random 会让同一项被重复激活（Slaus 的 3 个选项会重复），
// 塞进 Sequence 会让它一次把 3 项全跑完。所以单独给两个值。
//
// "未激活"状态的载体是**源实体**上的位掩码计数器 mode_activated_mask，
// 而不是玩家级计数器：同一张卡的两个实例各有各的进度，互不干扰。
// 见 CardVm.ActivationMaskKey / ResolveActivationOwner。
/// <summary>伤害来源分类：区分「战斗伤害」与「能力伤害」。</summary>
[Flags]
public enum DamageSourceMask
{
    None = 0,
    /// <summary>随从主动攻击与反击交换的伤害。</summary>
    Combat = 1 << 0,
    /// <summary>法术、入场曲、谢幕曲、超进化击飞溢出等能力伤害。</summary>
    Ability = 1 << 1,
    OwnAbility = 1 << 2,
    SpellAndLeader = 1 << 3,
    All = Combat | Ability | OwnAbility | SpellAndLeader,
}

/// <summary>伤害修正的种类。</summary>
public enum DamageAuraKind
{
    /// <summary>受到的伤害 +X / -X（减伤时 IsReduction = true）。</summary>
    TakenDelta,
    /// <summary>受到的伤害不能超过 X；X = 0 即不受该类伤害。</summary>
    TakenCap,
    /// <summary>造成的伤害 +X / -X。</summary>
    DealtDelta,
    /// <summary>造成的伤害不能超过 X。</summary>
    DealtCap,
}

/// <summary>
/// 伤害修正与护盾节点。
///
/// 放在 Trigger.Event == PassiveAura 的能力体里就是「在场即生效、离场即消失」的光环；
/// 放在 Fanfare / Evolve 里则是挂到目标身上的限时修正。
/// </summary>
public sealed class DamageModifierNode : EffectNode
{
    /// <summary>受保护或受限制的目标。</summary>
    public TargetSpec Target { get; init; } = TargetSpec.Self;
    public DamageAuraKind Kind { get; init; }
    public DamageSourceMask SourceMask { get; init; } = DamageSourceMask.All;

    /// <summary>动态数值表达式（可以是 Const(3)，也可以是「己方战场随从数」）。</summary>
    public NumExpr Amount { get; init; } = NumExpr.Const(0);
    public NumExpr MaxIncoming { get; init; }
    public int Charges { get; init; }

    /// <summary>TakenDelta / DealtDelta：true 表示减伤，false 表示增伤。</summary>
    public bool IsReduction { get; init; } = true;

    public DurationKind Duration { get; init; } = DurationKind.Permanent;
}

/// <summary>
/// 公开一张牌：把手牌里的某张卡亮给对手看。
///
/// 只影响可见性，不改动任何数值或区域。
/// </summary>
public sealed class RevealCardNode : EffectNode
{
    public TargetSpec Target { get; init; } = TargetSpec.Self;
}

public enum ModeDispatchKind
{
    Choose = 0,
    Random,
    Sequence,
    /// <summary>随机取一个尚未激活过的选项（"activate a random ability that hasn't been activated yet"）。</summary>
    RandomUnused,
    /// <summary>按卡面顺序取尚未激活过的下一个选项，取 PickCount 个。</summary>
    SequenceUnused,
}

/// <summary>模式抉择 / 随机分支 / 顺序分支（Select a Mode）。</summary>
public sealed class BranchModeNode : EffectNode
{
    public ModeDispatchKind Kind { get; init; } = ModeDispatchKind.Choose;
    public NumExpr PickCount { get; init; } = NumExpr.Const(1);
    public IReadOnlyList<IReadOnlyList<EffectNode>> Options { get; init; } = Array.Empty<IReadOnlyList<EffectNode>>();

    /// <summary>
    /// 模式选项作用的目标（"give this follower 3 random abilities from the following"）。
    /// null 表示选项自己携带目标。
    /// </summary>
    public TargetSpec GrantTarget { get; init; }
}

// ---------- 17. 牌库替换 ----------

/// <summary>
/// 整副牌库替换（"Replace your deck with the Apocalypse Deck"）。
///
/// 这不是"生成一张卡"，而是一次原子操作：
///   · 丢弃当前牌库的全部内容（**不进任何区域**，不污染 BanishedCount）
///   · 装入具名牌组定义的整套卡，使用本场对局的随机源洗牌一次
///
/// 旧实现把它拆成 MoveZone(Banished) + SpawnCard(单卡)，两个后果：
///   1. "Apocalypse Deck" 是全库 0 命中的名字，实际生成一张查不到的卡
///   2. 旧牌库进 Banished，BanishedCount 一次性 +30，此后所有读它的条件全错
/// </summary>
public sealed class ReplaceDeckNode : EffectNode
{
    /// <summary>具名牌组名（"Apocalypse Deck"）。由 DeckDefTable 解析成卡表。</summary>
    public string DeckName { get; init; } = "";
    public Core.ZoneScope Owner { get; init; } = Core.ZoneScope.Self;
}

// ---------- 18. 宏 ----------

/// <summary>机制宏（Reanimate(4) / SpellboostHand(2) / 玩家自定义复合动作）。</summary>
public sealed class MacroNode : EffectNode
{
    public Core.SymbolId<Core.MacroTag> Macro { get; init; } = Core.SymbolId<Core.MacroTag>.Invalid;
    public IReadOnlyList<NumExpr> Args { get; init; } = Array.Empty<NumExpr>();
}
