using System;
using System.Collections.Generic;

namespace ShadowverseFan.KernelV3.Core;

// ============================================================================
// 物理法则层 —— 这些是引擎的基本法则，写死为 enum，玩家不可 DIY
//
// 与「内容词条」（兵种/资源/关键词/职业）的分界线：
//   这里定义的是「宇宙怎么运转」：有哪些区域、怎么比较、有哪些基本事件
//   兵种/资源/关键词是「宇宙里有什么东西」，由 GameSchema 注册
//
// 这条分界线是 V3 的基石。一旦把 ZoneRef 做成可 DIY，
// 引擎就再也无法静态检查「这个动作会不会把卡移到一个不存在的区域」。
// ============================================================================

/// <summary>实体所处的区域。</summary>
public enum ZoneRef
{
    None = 0,
    Board,
    Hand,
    Deck,
    Cemetery,
    Banished,
    ExArea,
    CrestArea,
    Leader,

    /// <summary>
    /// 外部区域：当前对局所属的卡池（用于「发现 Discover」或从当前卡池随机生成）。
    /// 不是真的场地：这里没有实体，只有 CardDef。
    /// </summary>
    CardPool,

    /// <summary>
    /// 外部区域：GlobalCatalog 全量已安装卡包
    /// （用于「混沌发现 Chaos Discover」或全卡池随机生成）。
    /// </summary>
    GlobalPool,

    /// <summary>
    /// 融合素材区：被融合吞掉的材料实体停在这里（**实体保留**，不再销毁）。
    ///
    /// 与「彻底移除」相比，保留实体让三件事成立：
    ///   1. fuse_kinds 能按材料卡号去重计数（同名只算一种）
    ///   2. UI 可以展示「这张卡吃了什么」
    ///   3. 后续若出现「按材料属性判定的效果」有据可查
    /// 材料进这里**不算离场**：不进墓场、不加 shadow、不触发谢幕曲。
    /// </summary>
    FuseMaterial,
}

/// <summary>归属方。</summary>
public enum ZoneScope { Self = 0, Opponent = 1, Any = 2 }

/// <summary>比较算子。</summary>
public enum CompareOp { Eq = 0, Ne, Gt, Ge, Lt, Le }

/// <summary>排序依据。</summary>
public enum SortKey { None = 0, Attack, Life, Cost, BaseCost, AttackDiff, EnterOrder }

/// <summary>选取模式。</summary>
public enum SelectMode { All = 0, Choose, Random, First, Last, Distinct, RandomDistinctCost }

/// <summary>
/// 核心事件 —— 从 85 个 Timing 收敛而来。
///
/// 原 Timing 里 Play / PlayOther、Draw / DrawOther 这类
/// 「同一事件 + 不同触发者」被拆成了两个枚举值，才膨胀到 85 个。
/// 这里把「事件」与「谁触发的」分离：
///   事件由 CoreEvent 表达
///   触发者由 TriggerSpec.SubjectFilter 表达
/// </summary>
public enum CoreEvent
{
    PassiveAura = 0,

    // 对局与回合
    BattleStart,
    TurnStart,
    TurnEnd,

    // 卡牌进出场
    OnPlay,
    OnEnterField,
    OnLeaveField,
    OnDestroy,
    OnBanish,
    OnSummon,

    // 手牌与牌库
    OnDraw,
    OnDiscard,
    OnReturnToHand,
    OnAddToHand,

    // 战斗与伤害
    OnAttack,
    OnClash,
    OnDamaged,
    OnHealed,

    // 进化与变身
    OnEvolve,
    OnSuperEvolve,
    OnTransform,

    // WB 特有
    OnEngage,
    OnFuse,
    OnSpellboost,
    OnCountdownExpire,

    /// <summary>选择了 Mode（"Whenever you select Modes, increase this faith's value by 1"）。</summary>
    OnSelectMode,

    /// <summary>
    /// 发动土之秘术（Earth Rite）。
    /// 它与「吟唱到期」是两件完全不同的事：前者是玩家主动消耗土之印，
    /// 后者是护符的倒计时自然归零。之前被错编成 OnCountdownExpire。
    /// </summary>
    OnEarthRite,

    // 判负条件
    OnDeckOut,

    // 计数变化
    OnCounterChange,
    /// <summary>身材被增益/减益（Amount=攻击变化，SecondaryAmount=生命变化）。</summary>
    OnStatsModified,

    /// <summary>关键词被赋予/移除/沉默（CounterName=关键词名，Amount=1/-1/-99）。</summary>
    OnKeywordModified,

    /// <summary>手牌被公开。</summary>
    OnCardRevealed,
    /// <summary>某张卡的某条具体能力正式发动（供左下角浮窗与对局日志展示）。</summary>
    OnAbilityActivated,

    /// <summary>手牌已满导致抽牌被烧毁进墓地。</summary>
    OnCardBurned,

    /// <summary>
    /// 引擎内部的「协作计数 +1」事件（不是卡面触发词）。
    ///
    /// 存在理由：随从**打出**时，官方时点是「入场曲结算完毕、旁观者的
    /// 『进入战场时』广播之前」才 +1。用优先级 15 排在 OnPlay(10) 与
    /// OnEnterField(20) 之间，就能既保证入场曲里看不到自己、
    /// 又保证旁观者看到的一定已经计入（174 号文档 一.3）。
    /// </summary>
    OnRallyCount,
    OnBurialRite,
    OnManeuver,
    OnDismount,
    OnBoardMerge,
    OnNecromancy,
    /// <summary>能力直接给予正攻击或正生命增量，每个受益者一次。</summary>
    OnBuff,
    OnAccelerate,
    OnCrystallize,
    OnEnhance,
    OnDeckToHand,
    /// <summary>有卡片被加入到牌库（衍生进牌库或移回牌库）。</summary>
    OnAddToDeck,
    /// <summary>护符/纹章的倒数发生变化（Amount=变化量，SecondaryAmount=1 表示由能力引起、0 表示回合自然推进）。</summary>
    OnCountdownChange,
    /// <summary>随从因【亡者召还】进入战场（Amount=亡者召还费用上限）。</summary>
    OnReanimate,
    /// <summary>主战者由非共鸣状态（牌库奇数张）转变为共鸣状态（牌库偶数张）时触发（PlayerId=触发方）。</summary>
    OnResonance,
    OnSpendPp,
    OnSpendEp,
    OnAttackDestroy,
    OnAttacked,
    OnAttackDamage,
    OnDiscardAbility,
    OnFusedMaterial,
    OnHealGroup,
    OnAfterAttack,
    /// <summary>卡牌因【瞬念召唤】（Invoke）从牌库进入战场时触发。</summary>
    OnInvoke,
    /// <summary>公开的整副牌库替换；CounterName 是规则内的具名牌库，Amount 是张数。</summary>
    OnDeckReplaced,
    /// <summary>公开洗牌事件，仅携带所属玩家与区域，不携带牌序。</summary>
    OnDeckShuffled,
}

/// <summary>触发者在哪个区域监听。</summary>
public enum ActiveZoneScope { Board = 0, Hand, Deck, ExArea }

/// <summary>在谁的回合生效。</summary>
public enum TurnOwnerScope { Any = 0, Self, Opponent }

/// <summary>
/// 可读取的实体属性键 —— 这是「引擎物理」，不是「内容词条」。
/// 玩家自定义的计数器走 SymbolId&lt;CounterTag&gt;，不在这里。
/// </summary>
public enum StatKey
{
    None = 0,

    // 卡面基础值
    Attack, Life, MaxLife, Cost, BaseAttack, BaseLife, BaseCost,

    // 计数
    Countdown, ChantCount,

    // 玩家与区域计数
    HandCount, DeckCount, BoardCount, CemeteryCount, BanishedCount,
    PlayPoint, MaxPlayPoint, EvolvePoint, MaxEvolvePoint,

    // 本局累计
    TurnIndex, DamageDealtThisTurn, CardsPlayedThisTurn, CardsPlayedThisMatch,
    BaseCardId,
    BoardSpace,
    /// <summary>被破坏或受到致死伤害前的生命值快照。</summary>
    LastLife,
    EntryOrder,
    SpellboostCount,
}

/// <summary>实体状态（用于 HasState 谓词）。</summary>
public enum UnitState
{
    None = 0,
    Damaged,        // 生命值低于上限
    Evolved,        // 已进化
    SuperEvolved,   // 已超进化
    Silenced,       // 被沉默
    AttackedThisTurn,
    EnteredThisTurn,
    CostModified,
    /// <summary>带有 Fuse 能力（可作为融合主体）。</summary>
    HasFuse,
    HasLastWords,
    HasOnSpellboost,
    Destroyed,
    CurrentAttackHitLeader,

    /// <summary>本卡本次是以【爆能强化】打出的（Enhance 档位高于本体费用）。</summary>
    Enhanced,
    Vengeance,
    HasCountdown,
    Wrath,
    Avarice,
    /// <summary>攻击力或生命值正因能力/光环获得正向增益。</summary>
    Buffed,
    /// <summary>己方本局已到达进化解禁时点（与剩余 EP 无关）。</summary>
    EvolveUnlocked,
    /// <summary>己方本局已到达超进化解禁时点（与剩余 SEP 无关）。</summary>
    SuperEvolveUnlocked,
    /// <summary>卡牌带有【唤灵 / 死灵术】效果。</summary>
    HasNecromancy,
    /// <summary>卡牌带有【土之秘术】效果。</summary>
    HasEarthRite,
    HasEnhance,
    HasSkyboundArt,
    HasSuperSkyboundArt,
    HasPrintedAbility,
    HasAnyTrait,
    HasCrystallize,
    HasUnionBurst,
    HasBurialRiteFanfare,
}

/// <summary>历史池作用域（用于"本局/本回合被破坏的卡"这类统计）。</summary>
public enum HistoryScope
{
    None = 0,
    DestroyedThisTurn,
    DestroyedThisMatch,
    EnteredThisMatch,
    FusedToSelf,
    AffectedByThisAbility,
    PlayedThisTurn,
    PlayedLastOwnTurn,
    PlayedThisMatch,
    FusedThisMatch,
    LeftThisMatch,
    DestroyedLastOpponentTurn,
    DiscardedThisTurn,
    AddedToDeckThisMatch,
}

/// <summary>牌库规则（用于 DeckRule 谓词）。</summary>
public enum DeckRule
{
    None = 0,
    NoDuplicates,
    EvenCostOnly,
    OddCostOnly,
}
