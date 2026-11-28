using System.Collections.Generic;
using System.Linq;
using ShadowverseFan.KernelV3.Core;
using ShadowverseFan.KernelV3.Vm;

namespace ShadowverseFan.KernelV3.Battle;

// ============================================================================
// 单个玩家的绝对状态
//
// 七大区域严格分开：Board / Hand / Deck / Cemetery / Banished / ExArea / CrestArea
// 每个玩家一份，绝不共享。这是「敌方回合涨我方 PP」这类错误的根本防线。
// ============================================================================

public sealed class PlayerState
{
    /// <summary>0 = 先手，1 = 后手。绝对身份，不随视角变化。</summary>
    public int PlayerId { get; init; }

    internal int PendingExtraTurns { get; set; }
    internal int ExtraTurnsStarted { get; set; }

    /// <summary>
    /// 后手补偿用的额外能量点。
    /// 一局两次：第 1~5 回合可用 1 次（Early），第 6 回合起可用 1 次（Late）。
    /// 前 5 回合没用不会累加到第 6 回合，且每回合最多按 1 次。
    /// </summary>
    /// <summary>本局该玩家解锁进化时应获得的初始 EP（标准 2 + 构筑修正）。</summary>
    public int InitialEpToGrant { get; set; } = 2;

    /// <summary>本局该玩家解锁超进化时应获得的初始 SEP（标准 2 + 构筑修正）。</summary>
    public int InitialSepToGrant { get; set; } = 2;

    /// <summary>
    /// 是否已到达该玩家的进化解锁时点并发放过初始 EP。
    ///
    /// 解锁前 EP 恒为 0，且任何「回复进化点」的效果都无效 ——
    /// 光把开局点数改成 0 不够，能力回复照样能加进去。
    /// </summary>
    public bool EpUnlocked { get; set; }

    /// <summary>是否已到达该玩家的超进化解锁时点并发放过初始 SEP。</summary>
    public bool SepUnlocked { get; set; }

    /// <summary>已「真正动用过」额外槽位：前半段（第 1~5 回合）的次数已用掉。</summary>
    public bool UsedEarlyExtraPp { get; set; }

    /// <summary>已「真正动用过」额外槽位：后半段（第 6 回合起）的次数已用掉。</summary>
    public bool UsedLateExtraPp { get; set; }

    /// <summary>本回合是否已「激活」过额外槽位（每回合最多激活 1 次）。</summary>
    public bool UsedExtraPpThisTurn { get; set; }

    /// <summary>
    /// 后手额外能量点的**独立槽位**（0/1），与 pp / max_pp 计数器完全分开。
    /// 激活只写这里；扣费时普通 PP 优先，只有普通 PP 不够支付时才动用本槽位。
    /// 真正动用过的那一刻才把 UsedEarly/UsedLateExtraPp 记为已消耗；
    /// 此后卡牌效果恢复的 PP 不会退还本槽位。
    /// 若本回合激活后从未动用，回合切换时清零，次数仍保留（后续回合可再激活）。
    /// </summary>
    public int BonusPp { get; set; }

    /// <summary>主战者实体（生命值、最大生命值、状态）。</summary>
    public RuntimeEntity Leader { get; set; }

    /// <summary>场上：随从 + 护符，上限 5。</summary>
    public List<RuntimeEntity> Board { get; } = new();

    /// <summary>手牌，上限 9。</summary>
    public List<RuntimeEntity> Hand { get; } = new();

    /// <summary>牌库。</summary>
    public List<RuntimeEntity> Deck { get; } = new();

    /// <summary>墓地。</summary>
    public List<RuntimeEntity> Cemetery { get; } = new();

    /// <summary>放逐区（不算「被破坏」，不触发谢幕曲）。</summary>
    public List<RuntimeEntity> Banished { get; } = new();

    /// <summary>EX 区（暂存 / 消耗区）。</summary>
    public List<RuntimeEntity> ExArea { get; } = new();

    /// <summary>纹章区，上限 5，独立于 Board，不占用场上格子。</summary>
    public List<RuntimeEntity> CrestArea { get; } = new();

    /// <summary>
    /// 融合素材区：被融合吞掉的材料实体停在这里，**不销毁**。
    /// 材料进这里不算离场（不进墓场、不加 shadow、不触发谢幕曲）。
    /// </summary>
    public List<RuntimeEntity> FuseMaterial { get; } = new();

    /// <summary>本局该玩家已使用（打出）过的卡牌定义列表，按打出顺序记录。</summary>
    public List<Ast.CardDef> PlayedThisMatch { get; } = new();

    /// <summary>玩家级计数器：pp / max_pp / ep / sep / shadow / combo / rally / faith / clues …</summary>
    public Dictionary<int, int> Counters { get; } = new();

    /// <summary>本局被破坏的卡快照（供 Reanimate 与「本局被破坏」统计）。</summary>
    public List<EntitySnapshot> DestroyedThisMatch { get; } = new();
    public List<EntitySnapshot> LeftThisMatch { get; } = new();
    internal List<EntitySnapshot> DestroyedDuringOpponentTurn { get; } = new();
    internal List<EntitySnapshot> DestroyedLastOpponentTurn { get; } = new();
    internal int OwnTurnsStarted { get; set; }

    /// <summary>本回合被破坏的卡快照。</summary>
    public List<EntitySnapshot> DestroyedThisTurn { get; } = new();

    /// <summary>本局入场过的卡快照（「本局入场过的随从」类效果）。</summary>
    public List<EntitySnapshot> EnteredThisMatch { get; } = new();

    /// <summary>本局已打出过的卡快照（供按兵种/卡种/卡号/费用统计已使用卡数）。</summary>
    public List<EntitySnapshot> PlayedSnapshotsThisMatch { get; } = new();

    /// <summary>本回合已打出过的卡快照。</summary>
    public List<EntitySnapshot> PlayedSnapshotsThisTurn { get; } = new();

    /// <summary>上个己方回合已打出过的卡快照。</summary>
    public List<EntitySnapshot> PlayedSnapshotsLastOwnTurn { get; } = new();

    /// <summary>本局作为融合素材被融合掉的卡快照。</summary>
    public List<EntitySnapshot> FusedSnapshotsThisMatch { get; } = new();

    /// <summary>本回合被舍弃的手牌快照。</summary>
    public List<EntitySnapshot> DiscardedThisTurn { get; } = new();

    /// <summary>本局被加入牌堆的卡快照。</summary>
    public List<EntitySnapshot> AddedToDeckThisMatch { get; } = new();

    // ---------- 回合内限额 ----------

    /// <summary>本回合是否已手动进化过（每回合限 1 次）。</summary>
    /// <summary>牌组抽空判负。官方：牌组为 0 张时抽牌即失败。</summary>
    public bool LostByDeckOut { get; set; }

    /// <summary>
    /// 主战者血量归零的**不可逆锁存**。一旦置真，后续任何治疗都不能把它奶回来。
    /// 与 LostByDeckOut 同性质：只靠实时判断 Life &lt;= 0 会被效果链里的回血复活（174 号文档 BUG5）。
    /// </summary>
    public bool LostByLifeOut { get; set; }

    /// <summary>牌组底部已有「胜利的卡牌」。</summary>
    public bool HasVictoryCard { get; set; }

    /// <summary>抽空牌组时持有胜利的卡牌 —— 改为胜利。</summary>
    public bool WonByVictoryCard { get; set; }

    /// <summary>公开牌库替换记录（如《深渊之主》替换为启示录牌组）：仅记录公开牌组名、起始 EntityId 与无序定义多重集，绝不暴露洗牌顺序。</summary>
    public string ReplacedDeckName { get; set; }
    public int ReplacedDeckMinEntityId { get; set; }
    public int ReplacedDeckEpoch { get; set; }
    public List<int> ReplacedDeckBaseCardIds { get; } = new();

    /// <summary>上一次观察到的共鸣状态（牌库剩余张数为偶数即为共鸣）。用于判定「由非共鸣转变为共鸣」。</summary>
    public bool WasInResonance { get; set; } = true;

    public bool ManualEvolvedThisTurn { get; set; }

    /// <summary>本回合已启动过的护符（Engage 每回合限 1 次）。</summary>
    public HashSet<int> EngagedEntityIdsThisTurn { get; } = new();

    /// <summary>本回合已融合过的卡。</summary>
    public HashSet<int> FusedEntityIdsThisTurn { get; } = new();

    // ---------- 区域容量 ----------

    internal void CopyMetadataAndSnapshotsFrom(PlayerState src)
    {
        PendingExtraTurns = src.PendingExtraTurns;
        ExtraTurnsStarted = src.ExtraTurnsStarted;
        InitialEpToGrant = src.InitialEpToGrant;
        InitialSepToGrant = src.InitialSepToGrant;
        EpUnlocked = src.EpUnlocked;
        SepUnlocked = src.SepUnlocked;
        UsedEarlyExtraPp = src.UsedEarlyExtraPp;
        UsedLateExtraPp = src.UsedLateExtraPp;
        UsedExtraPpThisTurn = src.UsedExtraPpThisTurn;
        BonusPp = src.BonusPp;
        OwnTurnsStarted = src.OwnTurnsStarted;
        LostByDeckOut = src.LostByDeckOut;
        LostByLifeOut = src.LostByLifeOut;
        HasVictoryCard = src.HasVictoryCard;
        WonByVictoryCard = src.WonByVictoryCard;
        ReplacedDeckName = src.ReplacedDeckName;
        ReplacedDeckMinEntityId = src.ReplacedDeckMinEntityId;
        ReplacedDeckEpoch = src.ReplacedDeckEpoch;
        ReplacedDeckBaseCardIds.Clear();
        ReplacedDeckBaseCardIds.AddRange(src.ReplacedDeckBaseCardIds);
        WasInResonance = src.WasInResonance;
        ManualEvolvedThisTurn = src.ManualEvolvedThisTurn;

        Counters.Clear();
        foreach (var kv in src.Counters) Counters[kv.Key] = kv.Value;

        PlayedThisMatch.Clear();
        PlayedThisMatch.AddRange(src.PlayedThisMatch);

        DestroyedThisMatch.Clear();
        DestroyedThisMatch.AddRange(src.DestroyedThisMatch);
        LeftThisMatch.Clear();
        LeftThisMatch.AddRange(src.LeftThisMatch);
        DestroyedDuringOpponentTurn.Clear();
        DestroyedDuringOpponentTurn.AddRange(src.DestroyedDuringOpponentTurn);
        DestroyedLastOpponentTurn.Clear();
        DestroyedLastOpponentTurn.AddRange(src.DestroyedLastOpponentTurn);
        DestroyedThisTurn.Clear();
        DestroyedThisTurn.AddRange(src.DestroyedThisTurn);
        EnteredThisMatch.Clear();
        EnteredThisMatch.AddRange(src.EnteredThisMatch);
        PlayedSnapshotsThisMatch.Clear();
        PlayedSnapshotsThisMatch.AddRange(src.PlayedSnapshotsThisMatch);
        PlayedSnapshotsThisTurn.Clear();
        PlayedSnapshotsThisTurn.AddRange(src.PlayedSnapshotsThisTurn);
        PlayedSnapshotsLastOwnTurn.Clear();
        PlayedSnapshotsLastOwnTurn.AddRange(src.PlayedSnapshotsLastOwnTurn);
        FusedSnapshotsThisMatch.Clear();
        FusedSnapshotsThisMatch.AddRange(src.FusedSnapshotsThisMatch);
        DiscardedThisTurn.Clear();
        DiscardedThisTurn.AddRange(src.DiscardedThisTurn);
        AddedToDeckThisMatch.Clear();
        AddedToDeckThisMatch.AddRange(src.AddedToDeckThisMatch);

        EngagedEntityIdsThisTurn.Clear();
        foreach (var id in src.EngagedEntityIdsThisTurn) EngagedEntityIdsThisTurn.Add(id);
        FusedEntityIdsThisTurn.Clear();
        foreach (var id in src.FusedEntityIdsThisTurn) FusedEntityIdsThisTurn.Add(id);
    }

    public const int MaxBoard = 5;
    public const int MaxHand = 9;
    public const int MaxCrest = 5;

    /// <summary>按区域取容器。ZoneRef 与容器的唯一映射点。</summary>
    public List<RuntimeEntity> Zone(ZoneRef z) => z switch
    {
        ZoneRef.Board => Board,
        ZoneRef.Hand => Hand,
        ZoneRef.Deck => Deck,
        ZoneRef.Cemetery => Cemetery,
        ZoneRef.Banished => Banished,
        ZoneRef.ExArea => ExArea,
        ZoneRef.CrestArea => CrestArea,
        ZoneRef.FuseMaterial => FuseMaterial,
        _ => null,
    };

    /// <summary>该区域的容量上限（-1 表示不限）。</summary>
    public static int Capacity(ZoneRef z) => z switch
    {
        ZoneRef.Board => MaxBoard,
        ZoneRef.Hand => MaxHand,
        ZoneRef.CrestArea => MaxCrest,
        _ => -1,
    };
}
