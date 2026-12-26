using System;
using System.Collections.Generic;
using System.Linq;
using ShadowverseFan.DeckSearch;
using ShadowverseFan.KernelV3.Ast;
using ShadowverseFan.KernelV3.Battle;
using ShadowverseFan.KernelV3.Core;
using ShadowverseFan.KernelV3.Packs;
using ShadowverseFan.KernelV3.Vm;
using BattleFrameTrace = ShadowverseFan.Ui.Battle.BattleFrameTrace;

namespace ShadowverseFan.Ui.Bridge;

/// <summary>
/// 战斗桌面的纯 C# 控制器（零 Godot 依赖，可在无头工程里直接单测）。
///
/// 职责边界：
///   · 只做「把 UI 意图翻译成 MatchRunner 调用」与「把状态翻译成 UI 可读的值」；
///   · 不画任何东西、不碰任何节点；
///   · 所有规则判定一律问 MatchRunner / BattleState，自己不猜。
///
/// 一旦这里 using Godot，Regress.BattleUi 就再也编不过 —— 这是硬边界。
/// </summary>
public sealed class BattleSessionController
{
    public GameSessionStore Store { get; }
    public BattleState State { get; private set; }
    public MatchRunner Runner { get; private set; }
    public GameSchema Schema => State.Schema;

    /// <summary>我方玩家 id（本地视角）。回放接管后可为 0 或 1。</summary>
    public int MyPlayerId { get; private set; }

    /// <summary>请求的 AI 模式与当前实际生效的 AI 标签（供 UI 展示）。</summary>
    public OpponentAiMode RequestedAiMode { get; private set; }
    public string ActiveAiLabel { get; private set; }
    public bool IsUsingOmegaAi => _omegaAgent != null;

    /// <summary>对局录制器（人机/接管对战均实时记录，随时可保存为 .replay.json）。</summary>
    public BattleReplayRecorder Recorder { get; } = new();
    public bool IsReplayMode { get; private set; }
    public bool IsDirectorMode { get; private set; }
    public bool GodView { get; set; }
    public BattleReplayPlayer ReplayPlayer { get; private set; }
    public string ReplaySourcePath { get; set; }

    private CardPoolRuntime _pool;
    private ConstructedDeck _deck0;
    private ConstructedDeck _deck1;
    private string _leaderOverride0;
    private string _leaderOverride1;
    private int _firstPlayer;
    private ITacticalAgent _omegaAgent;
    private PublicHandTracker _aiHandTracker;
    private int _aiStepCounter;
    private int _aiTurnNumber = -1;
    private int _aiTurnActionCount;
    private int _matchSeed;

    public BattleSessionController(GameSessionStore store, ConstructedDeck myDeck,
                                   ConstructedDeck foeDeck, int seed = 0,
                                   bool startInMulligan = false, int firstPlayer = 0,
                                   OpponentAiMode aiMode = OpponentAiMode.V10PureNeural)
    {
        Store = store ?? throw new ArgumentNullException(nameof(store));
        Store.Initialize();

        var pool = Store.GetPoolRuntime(myDeck.PoolId)
                   ?? throw new InvalidOperationException("找不到卡池：" + myDeck.PoolId);

        MyPlayerId = 0;
        _pool = pool;
        _matchSeed = seed == 0 ? Random.Shared.Next(1, int.MaxValue) : seed;
        _firstPlayer = firstPlayer;
        RequestedAiMode = aiMode;

        State = pool.CreateBattleState(_matchSeed);
        Runner = new MatchRunner(State, State.Schema);

        // 关键：**不设** AutoChoicePolicy。
        // 之前为了让第二轮先跑起来，设成 FirstLegalChoicePolicy 让 VM 替玩家
        // 自动乱选第 1 个目标 —— 那样 SelectTarget / SelectMode / Discover
        // 永远不会挂起，第三轮的交互层就无从谈起。
        // 现在玩家自己的选择真正挂起，由 PendingChoiceOverlay 接管；
        // 只有 AI 对手的选择才走 ResolveAiPendingIfAny 自动消解。
        Runner.AutoChoicePolicy = null;

        // firstPlayer 由开局界面传入：0 = 我方先手，1 = 我方后手（AI 先手）。
        // 内核按 State.FirstPlayer 决定后手补偿，不再写死玩家 0 先手。
        var effectiveFoeDeck = foeDeck ?? myDeck;
        _deck0 = myDeck;
        _deck1 = effectiveFoeDeck;
        Runner.StartWithConstructedDecks(pool, firstPlayer, myDeck, effectiveFoeDeck);

        _omegaAgent = OmegaBattleAiProvider.TryCreateAgent(pool, effectiveFoeDeck, aiMode, out string label, myDeck: myDeck, runner: Runner);
        ActiveAiLabel = label;
        if (_omegaAgent != null)
        {
            _aiHandTracker = new PublicHandTracker(1 - MyPlayerId);
            _aiHandTracker.RecordPreMulliganHand(State);
        }

        if (startInMulligan)
            ResolveAiPendingIfAny();
        else
            ConfirmPlayerMulligan(Array.Empty<RuntimeEntity>());
    }

    /// <summary>回放模式构造：以确定性回放器加载 .replay.json，默认开启上帝视角，可随时接管。</summary>
    public BattleSessionController(GameSessionStore store, BattleReplayFile replay,
                                   OpponentAiMode takeoverAiMode = OpponentAiMode.V10PureNeural)
    {
        Store = store ?? throw new ArgumentNullException(nameof(store));
        Store.Initialize();
        if (replay == null) throw new ArgumentNullException(nameof(replay));

        string poolId = !string.IsNullOrWhiteSpace(replay.PoolId) ? replay.PoolId : replay.Deck0?.PoolId ?? "二代";
        _pool = ResolveReplayPool(Store, poolId, replay.Deck0, replay.Deck1)
                ?? throw new InvalidOperationException("回放卡池不存在：" + poolId);

        ReplayPlayer = new BattleReplayPlayer(_pool, replay);
        State = ReplayPlayer.State;
        Runner = ReplayPlayer.Runner;
        _deck0 = ReplayPlayer.Deck0;
        _deck1 = ReplayPlayer.Deck1;
        _matchSeed = replay.Seed;
        _firstPlayer = replay.FirstPlayer;
        MyPlayerId = 0;
        IsReplayMode = true;
        GodView = true;
        RequestedAiMode = takeoverAiMode;
        ActiveAiLabel = $"回放 · {replay.Player0Label} vs {replay.Player1Label}";
    }

    /// <summary>
    /// 按精确 PoolId → 包含回放全部/最多卡号的卡池 → "二代" → 首个可用卡池 的顺序解析回放卡池，
    /// 解决联赛回放中 "二代-subset" 回落到一代卡池导致构筑校验失败、打开回放空屏的问题。
    /// </summary>
    private static CardPoolRuntime ResolveReplayPool(
        GameSessionStore store, string poolId, ReplayDeckSnapshot d0, ReplayDeckSnapshot d1)
    {
        if (!string.IsNullOrWhiteSpace(poolId) && store.PoolRuntimes.TryGetValue(poolId, out var exact))
            return store.GetPoolRuntime(exact.PoolId);

        var cardIds = new HashSet<int>();
        if (d0?.Cards != null) foreach (var c in d0.Cards) cardIds.Add(c.CardId);
        if (d1?.Cards != null) foreach (var c in d1.Cards) cardIds.Add(c.CardId);

        CardPoolRuntime best = null;
        int bestHits = -1;
        foreach (var rt in store.PoolRuntimes.Values)
        {
            int hits = 0;
            foreach (int cid in cardIds)
                if (rt.AllCards.ContainsKey(cid)) hits++;
            if (hits > bestHits || (hits == bestHits && string.Equals(rt.PoolId, "二代", StringComparison.OrdinalIgnoreCase)))
            {
                bestHits = hits;
                best = rt;
            }
        }
        return best != null ? store.GetPoolRuntime(best.PoolId) : store.GetPoolRuntime("二代");
    }

    public string StepReplayForward()
    {
        if (!IsReplayMode || ReplayPlayer == null) return null;
        string summary = ReplayPlayer.StepForward();
        State = ReplayPlayer.State;
        Runner = ReplayPlayer.Runner;
        InvalidateLegalActions();
        return summary;
    }

    public bool StepReplayBackward()
    {
        if (!IsReplayMode || ReplayPlayer == null) return false;
        bool ok = ReplayPlayer.StepBackward();
        State = ReplayPlayer.State;
        Runner = ReplayPlayer.Runner;
        InvalidateLegalActions();
        return ok;
    }

    public void JumpReplayTo(int logicalStep)
    {
        if (!IsReplayMode || ReplayPlayer == null) return;
        ReplayPlayer.JumpTo(logicalStep);
        State = ReplayPlayer.State;
        Runner = ReplayPlayer.Runner;
        InvalidateLegalActions();
    }

    /// <summary>
    /// 在回放任意停顿点无缝接管对局！
    /// humanPlayerId = 0（接管玩家0）或 1（接管玩家1），对手由 Omega V5 AI 接手。
    /// </summary>
    public void TakeOverFromReplay(int humanPlayerId, OpponentAiMode aiMode = OpponentAiMode.V10PureNeural)
    {
        if (!IsReplayMode || ReplayPlayer == null) return;
        humanPlayerId = humanPlayerId == 1 ? 1 : 0;

        // 若还在换牌阶段，先确认换牌进入实战
        if (Runner.Phase == MatchPhase.Mulligan)
            Runner.ConfirmMulligan();

        IsReplayMode = false;
        GodView = false;
        MyPlayerId = humanPlayerId;
        RequestedAiMode = aiMode;

        var foeDeck = humanPlayerId == 0 ? _deck1 : _deck0;
        _omegaAgent = OmegaBattleAiProvider.TryCreateAgent(_pool, foeDeck, aiMode, out string label, myDeck: humanPlayerId == 0 ? _deck0 : _deck1, runner: Runner);
        ActiveAiLabel = "已接管 · " + label;
        if (_omegaAgent != null)
        {
            _aiHandTracker = new PublicHandTracker(1 - MyPlayerId);
            _aiHandTracker.RecordPreMulliganHand(State);
            _aiHandTracker.Sync(State);
        }
        InvalidateLegalActions();
        ResolveAiPendingIfAny();
    }

    /// <summary>导演模式构造：双边完全手操、关闭 AI 自动行动、上帝视角明牌，支持随时调牌库/置顶/撤销/保存标准回放。</summary>
    public static BattleSessionController CreateDirector(
        GameSessionStore store, ConstructedDeck deck0, ConstructedDeck deck1, int firstPlayer = 0)
    {
        var ctrl = new BattleSessionController(
            store, deck0, deck1, seed: 0,
            startInMulligan: true, firstPlayer: firstPlayer, aiMode: OpponentAiMode.BuiltInLegacy);
        ctrl.IsDirectorMode = true;
        ctrl.IsPvpMatch = true;
        ctrl.GodView = true;
        ctrl.SyncDirectorActivePerspective();
        ctrl.ActiveAiLabel = "🎬 导演编排模式";
        return ctrl;
    }

    public void SyncDirectorActivePerspective()
    {
        if (!IsDirectorMode || State == null) return;
        // 撤销会用回放重建对局。直接从已录制的换牌步骤恢复当前应操作的一方。
        if (IsInMulligan)
            MyPlayerId = Recorder.Steps.Any(s => s.Kind == "mulligan") ? 1 - State.FirstPlayer : State.FirstPlayer;
        else if (Runner.PendingChoice != null)
            MyPlayerId = Runner.PendingChoice.PlayerId;
        else if (Runner.Phase == MatchPhase.Playing)
            MyPlayerId = State.ActivePlayer;
    }

    public void DirectorTogglePerspective()
    {
        if (!IsDirectorMode || IsInMulligan || IsWaitingForInput) return;
        MyPlayerId = 1 - MyPlayerId;
    }

    public bool DirectorStackToTop(int playerId, int cardId, string cardName)
    {
        if (!IsDirectorMode || State == null) return false;
        int turn = State.PlayerTurnNumber(playerId);
        var step = new BattleReplayStep { Kind = "director-stack", Player = playerId, Turn = turn, Values = new[] { cardId } };
        if (!BattleReplayRecorder.ApplyDirectorStep(State, step)) return false;
        Recorder.RecordDirectorStack(playerId, turn, cardId, cardName);
        return true;
    }

    public bool DirectorDrawSpecific(int playerId, int cardId, string cardName)
    {
        if (!IsDirectorMode || State == null) return false;
        int turn = State.PlayerTurnNumber(playerId);
        var step = new BattleReplayStep { Kind = "director-draw", Player = playerId, Turn = turn, Values = new[] { cardId } };
        if (!BattleReplayRecorder.ApplyDirectorStep(State, step)) return false;
        Recorder.RecordDirectorDraw(playerId, turn, cardId, cardName);
        return true;
    }

    public bool DirectorReturnToDeck(int playerId, RuntimeEntity card)
    {
        if (!IsDirectorMode || State == null || card == null) return false;
        int turn = State.PlayerTurnNumber(playerId);
        string cardName = card.Def?.NameChs ?? card.Def?.Name ?? $"#{card.Def?.CardId}";
        var step = new BattleReplayStep { Kind = "director-return", Player = playerId, Turn = turn, Values = new[] { card.EntityId } };
        if (!BattleReplayRecorder.ApplyDirectorStep(State, step)) return false;
        Recorder.RecordDirectorReturn(playerId, turn, card.EntityId, cardName);
        return true;
    }

    public bool DirectorUndo()
    {
        if (!IsDirectorMode || !Recorder.RemoveLastLogicalStep()) return false;
        int turnCount = Math.Max(State.PlayerTurnNumber(0), State.PlayerTurnNumber(1));
        var file = Recorder.Build(
            "director_undo", "director", _pool.PoolId, _matchSeed, _firstPlayer,
            _deck0, _deck1, _deck0?.Name ?? "玩家0", _deck1?.Name ?? "玩家1",
            Runner.Winner(), turnCount);
        var player = new BattleReplayPlayer(_pool, file);
        player.JumpTo(player.TotalLogicalSteps);
        State = player.State;
        Runner = player.Runner;
        _cachedLegalActions = null;
        SyncDirectorActivePerspective();
        return true;
    }

    public string DirectorAskAiHint()
    {
        if (!IsDirectorMode || Runner.Phase != MatchPhase.Playing)
            return "请先完成双方换牌，再询问 AI";
        int active = State.ActivePlayer;
        var deck = active == 0 ? _deck0 : _deck1;
        var agent = OmegaBattleAiProvider.TryCreateAgent(_pool, deck, OpponentAiMode.V10PureNeural, out _, myDeck: active == 0 ? _deck1 : _deck0, runner: Runner);
        if (agent == null) return "未检测到 V10 模型文件";
        try
        {
            var legal = Runner.GetLegalActions();
            if (legal.Count == 0) return "当前无合法动作，建议结束回合";
            int idx = agent.ChooseActionIndex(Runner, legal, Random.Shared.Next(1, int.MaxValue));
            if (idx < 0 || idx >= legal.Count) idx = 0;
            var act = legal[idx];
            string sn = act.Subject?.Def?.NameChs ?? act.Subject?.Def?.Name ?? "";
            string tn = act.Target?.Zone == ZoneRef.Leader ? "敌方主战者"
                      : (act.Target?.Def?.NameChs ?? act.Target?.Def?.Name ?? "");
            string desc = act.Kind switch
            {
                PlayerActionKind.PlayCard => $"打出 {sn}",
                PlayerActionKind.Attack => $"攻击 {sn} → {tn}",
                PlayerActionKind.Evolve => $"进化 {sn}",
                PlayerActionKind.SuperEvolve => $"超进化 {sn}",
                PlayerActionKind.EngageAmulet => $"启动 {sn}",
                PlayerActionKind.FuseCards => $"融合 {sn}（{act.Materials?.Count ?? 0} 张素材）",
                PlayerActionKind.UseExtraPp => "使用额外能量点",
                PlayerActionKind.EndTurn => "结束回合",
                _ => act.Kind.ToString(),
            };
            return $"💡 AI 建议：{desc}";
        }
        catch (Exception ex)
        {
            return "AI 评估异常：" + ex.Message;
        }
    }

    /// <summary>保存当前对局为标准 .replay.json 文件，返回完整路径。</summary>
    public string SaveCurrentReplay(string directory = null, string source = "local")
    {
        string dir = string.IsNullOrWhiteSpace(directory)
            ? System.IO.Path.Combine(ContentPaths.Root, "replays")
            : directory;
        string p0 = _deck0?.Name ?? "我方";
        string p1 = _deck1?.Name ?? "对手";
        string ts = DateTime.Now.ToString("yyyyMMdd_HHmmss");
        string safe0 = SanitizeFilePart(p0);
        string safe1 = SanitizeFilePart(p1);
        string matchId = $"{ts}_{safe0}_vs_{safe1}";
        int turnCount = Math.Max(State.PlayerTurnNumber(0), State.PlayerTurnNumber(1));
        var file = Recorder.Build(matchId, source, _pool?.PoolId ?? _deck0?.PoolId ?? "",
            _matchSeed, _firstPlayer, _deck0, _deck1, p0, p1, Winner, turnCount);
        string fullPath = System.IO.Path.Combine(dir, matchId + ".replay.json");
        BattleReplayFile.Save(fullPath, file);
        return fullPath;
    }

    private static string SanitizeFilePart(string s)
    {
        if (string.IsNullOrWhiteSpace(s)) return "deck";
        foreach (char c in System.IO.Path.GetInvalidFileNameChars())
            s = s.Replace(c, '_');
        return s.Replace(' ', '_');
    }


    // ---------------------------------------------------------------- 联机镜像

    /// <summary>
    /// 客机模式：把权威端下发的裁剪快照铺到本地 State 上。
    ///
    /// 本地 State 只是**只读镜像**，不是真相源。所有数值都来自快照，
    /// 所以改本地内存毫无意义 —— 下一包快照推进来就覆盖回去了。
    /// 玩家操作也不在这里结算，一律经 RemoteBattleClient 上行给权威端。
    ///
    /// 隐藏卡（IsHidden / CardId == -1）用一张占位卡面填充：
    /// 客机的内存里根本不存在对手的真实卡号，这是防读牌的最后一道。
    /// </summary>
    /// <summary>注入 RemoteClient，统一拦截所有主动操作入口（176 号文档 二.1）。</summary>
    public ShadowverseFan.Ui.Net.RemoteBattleClient RemoteClient { get; set; }
    public bool IsRemote => RemoteClient != null;

    /// <summary>远端权威端推过来的挂起选择（客机模式专用）。</summary>
    public PendingChoice RemotePendingChoice { get; private set; }
    public int RemotePendingChoiceSourceEntityId { get; private set; } = -1;
    public int RemotePendingChoiceSourceCardId { get; private set; } = 0;

    /// <summary>
    /// 当前生效的挂起选择：客机优先读远端快照带来的那一份。
    /// UI 一律读这个属性，不直接碰 Runner.PendingChoice ——
    /// 客机本地根本不跑 VM，Runner 里永远是空的。
    /// </summary>
    public PendingChoice EffectivePendingChoice => RemotePendingChoice ?? Runner.PendingChoice;

    /// <summary>是否为真人联机对战（房主或客机）。真人对战下彻底禁用 AI 代选与自动换牌逻辑（178 号文档 2.1）。</summary>
    public bool IsPvpMatch { get; set; }

    /// <summary>清空客机本地保存的远端挂起对象（乐观清理，避免弹窗重绘闪烁，178 号文档 2.2）。</summary>
    public void ClearRemotePendingChoice() => RemotePendingChoice = null;

    public MatchPhase? RemotePhase { get; private set; }
    public int? RemoteWinner { get; private set; }

    /// <summary>
    /// 上一包已应用的快照引用（幂等守卫用）。
    ///
    /// 194 号文档 缺陷 2 的第 2 处防线：即便 UI 侧因为订阅时序问题
    /// （BootRemote 里先订阅、又手动应用一次 _remoteClient.Latest）
    /// 把同一个实例送进来两次，这里也直接挡掉。
    /// </summary>
    private ShadowverseFan.KernelV3.Net.NetStateSnapshot _lastAppliedSnap;
    private int _lastAppliedEventIndex = -1;
    private bool _hasAppliedOnce;

    public void ApplyRemoteSnapshot(ShadowverseFan.KernelV3.Net.NetStateSnapshot snap)
    {
        if (snap == null || State == null) return;

        // 幂等守卫：拦掉真正的重发包，但**绝不拦纯状态包**。
        //
        // 195 号文档 致命缺陷 1：上一版直接比 EventStartIndex，把一大批
        // 「零新增事件」的合法快照全当成重复包丢弃了 ——
        //   ① PreAction 预选：牌还没打出，EventLog 一动没动，
        //      客机永远弹不出选目标框，整局卡死；
        //   ② CancelPendingChoice：同样不产生事件，取消操作被吞；
        //   ③ UseExtraPp：只改 BonusPp，不发 VmEvent，
        //      客机点「能量点 +1」界面完全不涨。
        //
        // 正确条件：必须**携带非空增量事件**且起点游标与上一条有事件包相同，
        // 才是真正的重发包。EventStartIndex 只在有事件时才推进记录。
        if (ReferenceEquals(snap, _lastAppliedSnap)) return;
        if (_hasAppliedOnce
            && snap.NewEvents is { Count: > 0 }
            && snap.EventStartIndex >= 0
            && snap.EventStartIndex == _lastAppliedEventIndex)
        {
            return;
        }
        _lastAppliedSnap = snap;
        // 只有带事件的包才推进游标基准：纯状态包不推进，
        // 否则下一个真正的事件包会被误判成重复。
        if (snap.NewEvents is { Count: > 0 })
            _lastAppliedEventIndex = snap.EventStartIndex;
        _hasAppliedOnce = true;

        // 在清空旧的 Board/Hand 之前，拍下上一帧所有存活实体的快照索引，
        // 供后续事件还原（阵亡、打出、被破坏的随从动画不至于丢失主体，176 号文档 一.3）。
        //
        // 193 号文档 真凶二：这里还必须**保留活体本身**（不只是 Snapshot）。
        // 客机不跑 CombatResolver，上一帧对象里的 Life 是受击前的值；
        // 若只留快照，阵亡实体拿去当 DyingProxy 时血量仍是满血，
        // 再叠加前端 _pendingLifeDelta 就会凭空多加一次伤害值。
        var prevLiveEntities = State.Players
            .SelectMany(pl => pl.Board.Concat(pl.Hand).Concat(pl.CrestArea)
                                .Append(pl.Leader).Where(x => x != null))
            .GroupBy(x => x.EntityId)
            .ToDictionary(g => g.Key, g => g.First());

        var prevEntities = prevLiveEntities.ToDictionary(kv => kv.Key, kv => EntityRef.From(kv.Value));

        // ★ 视角归一化：本地 UI 永远以 0 = 我方（屏幕下方）、1 = 敌方（屏幕上方）。
        // 本机在权威端若是 Player 1（客机），则把权威端的 1 映射到本地 0。
        // EntityId 一律保持原样 —— 客机上行 PlayCard(entityId) 仍旧精确命中。
        int me = snap.ViewerPlayerId is 0 or 1 ? snap.ViewerPlayerId : 0;
        int MapPid(int serverPid) => serverPid < 0 ? serverPid : (serverPid == me ? 0 : 1);

        // 映射先后手与当前活跃玩家（176 号文档 二.2）
        State.FirstPlayer = MapPid(snap.FirstPlayer);
        State.ActivePlayer = MapPid(snap.ActivePlayer);
        State.TurnNumber = snap.TurnNumber;

        // 终局状态同步（176 号文档 一.4）
        if (Enum.TryParse<MatchPhase>(snap.Phase, out var ph)) RemotePhase = ph;
        RemoteWinner = snap.Winner is 0 or 1 ? MapPid(snap.Winner) : snap.Winner;

        for (int serverPid = 0; serverPid < 2 && serverPid < snap.Players.Length; serverPid++)
        {
            var dto = snap.Players[serverPid];
            if (dto == null) continue;
            int localPid = MapPid(serverPid);
            var p = State.Players[localPid];
            p.ExtraTurnsStarted = dto.ExtraTurnsStarted;

            p.Deck.Clear();
            p.Hand.Clear();
            p.Board.Clear();
            p.CrestArea.Clear();
            p.Cemetery.Clear();
            p.Banished.Clear();

            // 牌库只发张数：补等量的占位，让界面上的张数正确，
            // 但没有任何真实卡号可读。
            for (int i = 0; i < dto.DeckCount; i++) p.Deck.Add(PlaceholderEntity(localPid, ZoneRef.Deck));
            for (int i = 0; i < dto.CemeteryCount; i++) p.Cemetery.Add(PlaceholderEntity(localPid, ZoneRef.Cemetery));
            for (int i = 0; i < dto.BanishedCount; i++) p.Banished.Add(PlaceholderEntity(localPid, ZoneRef.Banished));

            // 193 号文档 BUG1 断链 A：主战者必须**原位更新**，不能 new 一个覆盖。
            //
            // 早先直接 MaterializeEntity 重建，LeaderMedallionWidget 里缓存的引用
            // 就指向了开局那个旧对象，血量永远停在 20。
            // 原位覆写既保住引用，又避免每次快照重建一个主战者实体。
            if (dto.Leader != null)
            {
                if (p.Leader != null && p.Leader.Def != null)
                {
                    p.Leader.EntityId = dto.Leader.EntityId;
                    p.Leader.Life = dto.Leader.Life;
                    p.Leader.MaxLife = dto.Leader.MaxLife;
                    p.Leader.Attack = dto.Leader.Attack;
                    p.Leader.ClanOverride = string.IsNullOrEmpty(dto.Leader.ClanOverride)
                        ? SymbolId<ClanTag>.Invalid : State.Schema.Clan(dto.Leader.ClanOverride);
                    // 关键词与计数器也同步：护盾、狂乱这类状态全挂在上面，
                    // 只同步血量会让客机看不到这些状态变化。
                    if (dto.Leader.Keywords != null)
                    {
                        p.Leader.Keywords.Clear();
                        foreach (var kw in dto.Leader.Keywords)
                            if (!string.IsNullOrEmpty(kw)) p.Leader.Keywords.Add(State.Schema.Keyword(kw));
                    }
                    if (dto.Leader.Counters != null)
                    {
                        p.Leader.Counters.Clear();
                        foreach (var kv in dto.Leader.Counters)
                            if (!string.IsNullOrEmpty(kv.Key)) p.Leader.Counters[State.Schema.Counter(kv.Key)] = kv.Value;
                    }
                }
                else
                {
                    p.Leader = MaterializeEntity(dto.Leader, localPid, ZoneRef.Leader) ?? p.Leader;
                }
            }

            foreach (var e in dto.Board)
            {
                var made = MaterializeEntity(e, localPid, ZoneRef.Board, prevLiveEntities);
                if (made != null) p.Board.Add(made);
            }
            foreach (var e in dto.Crests)
            {
                var made = MaterializeEntity(e, localPid, ZoneRef.CrestArea, prevLiveEntities);
                if (made != null) p.CrestArea.Add(made);
            }
            foreach (var e in dto.Hand)
            {
                var made = MaterializeEntity(e, localPid, ZoneRef.Hand, prevLiveEntities);
                if (made != null) p.Hand.Add(made);
            }

            p.EpUnlocked = dto.EpUnlocked;
            p.SepUnlocked = dto.SepUnlocked;
            p.ManualEvolvedThisTurn = dto.ManualEvolvedThisTurn;
            p.UsedEarlyExtraPp = dto.UsedEarlyExtraPp;
            p.UsedLateExtraPp = dto.UsedLateExtraPp;
            p.UsedExtraPpThisTurn = dto.UsedExtraPpThisTurn;
            // 后手额外能量点独立槽位：不还原会让客机界面的可用 PP 与权威端不一致。
            p.BonusPp = dto.BonusPp;

            // 客机纯镜像写入，不走 WriteCounter 业务副作用（土印/线索召唤破坏、进化点覆写等，176 号文档 一.2）
            p.Counters.Clear();
            foreach (var kv in dto.Counters ?? new System.Collections.Generic.Dictionary<string, int>())
            {
                var key = State.Schema.Counter(kv.Key);
                p.Counters[key.Id] = kv.Value;
                if (kv.Key == "faith" && State.FindFaith(localPid) is { } faith)
                    faith.Counters[key] = kv.Value;
            }

            // 对局信息统计页签数据：使用与破坏历史还原（177 号文档 二.2）
            p.PlayedThisMatch.Clear();
            foreach (var cid in dto.PlayedCardIds ?? new List<int>())
                if (State.CardDefOf(cid) is { } cd) p.PlayedThisMatch.Add(cd);

            p.DestroyedThisMatch.Clear();
            foreach (var cid in dto.DestroyedCardIds ?? new List<int>())
                if (State.CardDefOf(cid) is { } cd)
                    p.DestroyedThisMatch.Add(new EntitySnapshot
                    {
                        CardId = cd.CardId, Def = cd, Name = cd.Name, Kind = cd.Kind, PlayerId = localPid,
                        Cost = cd.BaseCost, BaseCost = cd.BaseCost,
                        Attack = cd.BaseAttack, BaseAttack = cd.BaseAttack,
                        Life = cd.BaseLife, BaseLife = cd.BaseLife, MaxLife = cd.BaseLife,
                        Traits = cd.Traits ?? Array.Empty<SymbolId<TraitTag>>(),
                    });
        }

        // 双方区域都铺完之后**必须**重建活体索引（179 号文档 D1）。
        //
        // MaterializeEntity 是直接 new RuntimeEntity，从不经过 CreateEntity，
        // 所以 BattleState._all 里一个实体都没有 → GetLive() 恒为 null。
        // 客机端 CanPlayCard / HasLegalTargetForSpell 全部走 GetLive，
        // 结果所有指向性法术永远被判成「场上无合法目标」，既不亮绿圈也打不出去。
        State.RebuildLiveIndexFromZones();

        // 还原挂起选择：客机打出一张需要选目标/选模式/发现的牌时，
        // 权威端把 Pending 发过来，不还原就永远弹不出选择框。
        if (snap.Pending != null)
        {
            RemotePendingChoiceSourceEntityId = snap.Pending.SourceEntityId;
            RemotePendingChoiceSourceCardId = snap.Pending.SourceCardId;
            System.Enum.TryParse<ChoiceKind>(snap.Pending.Kind, true, out var ck);
            RemotePendingChoice = new PendingChoice
            {
                ChoiceId = snap.Pending.ChoiceId,
                PlayerId = MapPid(snap.Pending.PlayerId),
                Kind = ck,
                MinSelect = snap.Pending.MinSelect,
                MaxSelect = snap.Pending.MaxSelect,
                CanCancel = snap.Pending.CanCancel,
                Prompt = snap.Pending.Prompt ?? "",
                Candidates = snap.Pending.Candidates ?? new System.Collections.Generic.List<int>(),
            };
        }
        else
        {
            RemotePendingChoice = null;
            RemotePendingChoiceSourceEntityId = -1;
            RemotePendingChoiceSourceCardId = 0;
        }

        // ---- 还原增量事件日志 ----
        //
        // 房主端把本回合的战场事件打包进 snap.NewEvents 下发；客机若不还原，
        // 本地 State.EventLog 永远为空，BattleScreenRoot.ConsumeNewEventsToVfx()
        // 每次都读到 0 条 —— 攻击冲锋、伤害飘字、受击抖动、死亡碎裂、
        // 超进化砸地在客机端全部瘫痪，只剩属性僵硬跳变。
        EntityRef? ResolveEventRef(int entityId, int cardId, int mappedPid, string zoneStr)
        {
            if (entityId < 0) return null;
            if (FindLiveRef(entityId) is { } live) return live;
            // 193 号文档 真凶二：优先从**已同步过伤害**的活体取快照。
            // 上面那段把 OnDamaged 扣到了 prevLiveEntities 里的旧实体上，
            // 这里必须读它而不是残留快照，否则 DyingProxy 拿到的还是满血。
            if (prevLiveEntities.TryGetValue(entityId, out var prevEnt))
                return EntityRef.From(prevEnt);
            if (prevEntities.TryGetValue(entityId, out var prev)) return prev;
            var def = cardId > 0 ? State.CardDefOf(cardId) : null;
            if (def == null) return null;
            Enum.TryParse<ZoneRef>(zoneStr, out var z);
            return new EntityRef(entityId, 1, new EntitySnapshot
            {
                EntityId = entityId,
                CardId = cardId,
                Def = def,
                Name = def.Name,
                Kind = def.Kind,
                PlayerId = mappedPid,
                Zone = z == ZoneRef.None ? ZoneRef.Board : z,

                // 兜底分支必须给出基础身材。
                //
                // 走到这里说明这个实体既不在当前战场、也不在 prevLiveEntities 里 ——
                // 典型是「本回合刚由效果召唤、紧接着在同一包快照里被破坏」。
                // 早先没填这三个字段，默认全是 0，EnsureDyingProxy 无条件对齐后
                // 替身象棋血量变成 0，画面上就是一刀砍出个 0 血残影。
                Attack = def.BaseAttack,
                // Life 填 0 是有意的：它在本包里被打死了，真实血量本就 <= 0；
                // 前端的 _pendingLifeDelta 会在此基础上还原到受击前的数字。
                Life = 0,
                MaxLife = def.BaseLife,
            });
        }

        // 193 号文档 BUG1 清单 3：这里**不再**清空事件日志。
        //
        // 清空动作已移到 BootRemote 开局那一刻，与 _lastEventIdx = 0 配套。
        // 在这个每包都会走的方法里 Clear，会和 UI 侧游标错位：
        // 游标停在旧长度上，而日志已经变短，后续索引取到的是过期事件 ——
        // 表现为攻击时陈年 OnDamaged 诈尸、血量凭空 +1。

        if (snap.NewEvents != null && snap.NewEvents.Count > 0)
        {
            foreach (var ne in snap.NewEvents)
            {
                if (!Enum.TryParse<CoreEvent>(ne.Kind, out var kind)) continue;
                // 防范 ne.PlayerId == -1 导致 MapPid 返回 -1 越界崩溃（177 号文档 一.2）
                int rawPid = ne.PlayerId >= 0 ? ne.PlayerId : ne.SubjectPlayerId;
                int mappedPid = rawPid >= 0 ? MapPid(rawPid) : 0;
                int subjPid = ne.SubjectPlayerId >= 0 ? MapPid(ne.SubjectPlayerId) : mappedPid;

                // 193 号文档 真凶二：若事件主体在最新快照里已不存在（本次交战阵亡），
                // 必须把这次的伤害/治疗/身材变化同步到上一帧遗留的旧实体上。
                //
                // 否则 DyingProxy 的基础血量仍是受击前的满血，
                // 前端再叠加 _pendingLifeDelta（+伤害值）就会把血量凭空抬高 ——
                // 表现就是冲锋撞上去之前，敌方随从血量突然从 2 跳成 5。
                if (ne.SubjectEntityId >= 0
                    && FindLiveRef(ne.SubjectEntityId) is null
                    && prevLiveEntities.TryGetValue(ne.SubjectEntityId, out var deadEnt))
                {
                    if (kind == CoreEvent.OnDamaged)
                        deadEnt.Life -= ne.Amount;
                    else if (kind == CoreEvent.OnHealed)
                        deadEnt.Life = Math.Min(deadEnt.MaxLife, deadEnt.Life + ne.Amount);
                    else if (kind == CoreEvent.OnStatsModified)
                    {
                        deadEnt.Attack += ne.Amount;
                        deadEnt.Life += ne.SecondaryAmount;
                        deadEnt.MaxLife += ne.SecondaryAmount;
                    }
                }

                var subj = ResolveEventRef(ne.SubjectEntityId, ne.SubjectCardId, subjPid, ne.SubjectZone);
                var obj = ResolveEventRef(ne.ObjectEntityId, 0, 1 - subjPid, "");

                AbilityDef activatedAb = null;
                if (ne.AbilityIndex >= 0 && (subj?.Snapshot?.Def?.Abilities?.Count > ne.AbilityIndex))
                {
                    activatedAb = subj.Value.Snapshot.Def.Abilities[ne.AbilityIndex];
                }

                var vmEv = new VmEvent
                {
                    Kind = kind,
                    PlayerId = mappedPid,
                    Subject = subj,
                    Object = obj,
                    Amount = ne.Amount,
                    SecondaryAmount = ne.SecondaryAmount,
                    VisualAbilityDamage = kind == CoreEvent.OnDamaged ? ne.VisualAbilityDamage : null,
                    CounterName = ne.CounterName ?? "",
                    KnockedBackBySuperEvolve = ne.KnockedBackBySuperEvolve,
                    IsManualEvolve = ne.IsManualEvolve,
                    ActivatedAbility = activatedAb,
                };
                State.EventLog.Add(vmEv);
                State.AppendBattleLog(vmEv);
            }
        }

        // 客机全盘镜像刷新后作废合法动作缓存，保证按钮状态与手牌光圈实时准确（177 号深度走查 1）
        InvalidateLegalActions();
    }

    /// <summary>
    /// 按 EntityId 在双方的手牌/场上/主战者里找回活体引用。
    /// 已被破坏或消失的实体找不回来，此时返回 null —— 飘字等演出仍靠
    /// Amount / Kind 驱动，不依赖主体能否解析。
    /// </summary>
    private EntityRef? FindLiveRef(int entityId)
    {
        if (entityId < 0) return null;
        foreach (var p in State.Players)
        {
            if (p == null) continue;
            var live = p.Board.FirstOrDefault(x => x.EntityId == entityId)
                    ?? p.Hand.FirstOrDefault(x => x.EntityId == entityId);
            if (live != null) return EntityRef.From(live);
            if (p.Leader != null && p.Leader.EntityId == entityId)
                return EntityRef.From(p.Leader);
        }
        return null;
    }

    /// <summary>隐藏卡：没有卡号，用一张中性占位立绘撑住手牌张数。</summary>
    private RuntimeEntity PlaceholderEntity(int playerId, ZoneRef zone)
    {
        return new RuntimeEntity
        {
            EntityId = -9000 - playerId,
            EntrySerial = 0,
            Def = null,
            PlayerId = playerId,
            Zone = zone,
            Cost = 0,
            Attack = 0,
            Life = 1,
            MaxLife = 1,
        };
    }

    /// <param name="reusePool">
    /// 上一帧的存活实体池。命中同 EntityId 时**原位复用**而不是 new，
    /// 保证 _lastBoardEntities / prevLiveEntities / BoardUnitWidget.Entity
    /// 永远指向同一个对象引用（195 号文档 致命缺陷 2）。
    /// </param>
    private RuntimeEntity MaterializeEntity(ShadowverseFan.KernelV3.Net.NetEntityDto d, int playerId, ZoneRef zone,
                                             System.Collections.Generic.Dictionary<int, RuntimeEntity> reusePool = null)
    {
        if (d == null) return null;
        if (d.IsHidden || d.CardId <= 0) return PlaceholderEntity(playerId, zone);

        var def = State.CardDefOf(d.CardId);
        if (d.AccelerateCost is int accelerateCost)
            def = def?.AccelerateDefs.FirstOrDefault(tier => tier.BaseCost == accelerateCost) ?? def;

        // 结晶随从作为护符入场：卡种与原卡不同，必须切为 CrystallizeDef 并补齐母卡立绘与命名（177 号深度走查 2）
        if (def != null && d.Kind == nameof(CardKind.Amulet)
            && def.Kind != CardKind.Amulet && def.CrystallizeDef != null)
        {
            var cDef = def.CrystallizeDef;
            def = cDef.CardId > 0 ? cDef : new CardDef
            {
                CardId = def.CardId,
                ArtCardId = def.ArtCardId > 0 ? def.ArtCardId : def.CardId,
                Name = cDef.Name ?? def.Name,
                NameChs = !string.IsNullOrEmpty(cDef.NameChs) ? cDef.NameChs : def.NameChs,
                Kind = CardKind.Amulet,
                BaseCost = cDef.BaseCost,
                Abilities = cDef.Abilities,
                InnateKeywords = cDef.InnateKeywords,
                InnateCounters = cDef.InnateCounters,
                Traits = cDef.Traits ?? def.Traits,
                Clan = def.Clan,
            };
        }

        // 纹章/信仰溯源：按 d.IsFaith 区分，且当 sub == null 时用 hostDef 兜底构造而非丢弃（177 号深度走查 2）
        if (def == null && d.ArtCardId > 0)
        {
            var hostDef = State.CardDefOf(d.ArtCardId);
            if (hostDef != null)
            {
                var sub = d.IsFaith ? (hostDef.FaithDef ?? hostDef.CrestDef)
                                    : (hostDef.CrestDef ?? hostDef.FaithDef);
                def = new CardDef
                {
                    CardId = d.CardId,
                    ArtCardId = d.ArtCardId,
                    Name = sub?.Name ?? hostDef.Name,
                    NameChs = !string.IsNullOrEmpty(sub?.NameChs) ? sub.NameChs : hostDef.NameChs,
                    Kind = d.IsFaith ? CardKind.Faith : (sub?.Kind ?? CardKind.Crest),
                    BaseCost = sub?.BaseCost ?? 0,
                    Abilities = sub?.Abilities ?? Array.Empty<AbilityDef>(),
                    InnateKeywords = sub?.InnateKeywords ?? Array.Empty<SymbolId<KeywordTag>>(),
                    InnateCounters = sub?.InnateCounters ?? new Dictionary<SymbolId<CounterTag>, int>(),
                    Traits = sub?.Traits ?? hostDef.Traits,
                    Clan = hostDef.Clan,
                };
                State.RegisterCard(def);
            }
        }
        if (def == null) return PlaceholderEntity(playerId, zone);

        // 195 号文档 致命缺陷 2：优先原位复用上一帧的同名实例。
        //
        // 早先每包快照都无脑 new 一遍，导致三个地方各持一个不同对象：
        //   _lastBoardEntities[id]（上一帧满血）
        //   prevLiveEntities[id]（本帧）
        //   BoardUnitWidget.Entity（控件上挂的）
        // 客机连续出队两包时，伤害扣在 E_v2 上，而 _lastBoardEntities 里还是 E_v1，
        // EnsureDyingProxy 拿到满血 E_v1 再加 _pendingLifeDelta → 血量暴涨。
        RuntimeEntity e = null;
        if (reusePool != null && d.EntityId >= 0
            && reusePool.TryGetValue(d.EntityId, out var reused) && reused != null)
        {
            e = reused;
            e.EntrySerial = d.EntrySerial;
            e.Def = def;
            e.PlayerId = playerId;
            e.Zone = zone;
            e.Cost = d.Cost;
            e.Attack = d.Attack;
            e.Life = d.Life;
            e.MaxLife = d.MaxLife;
            e.IsEvolved = d.IsEvolved;
            e.IsSuperEvolved = d.IsSuperEvolved;
            e.IsSilenced = d.IsSilenced;
            e.IsRevealed = d.IsRevealed;
            e.EnteredTurn = d.EnteredTurn;
            e.BoardEntryOrder = d.BoardEntryOrder;
            e.AttacksThisTurn = d.AttacksThisTurn;
            e.AttackedThisTurn = d.AttackedThisTurn;
            e.EngagedThisTurn = d.EngagedThisTurn;
            e.FusedThisTurn = d.FusedThisTurn;
            e.IsFaith = d.IsFaith;
            // 集合类字段先清空，下面统一重填，避免旧关键词叠加。
            e.Keywords.Clear();
            e.KeywordValues.Clear();
            e.Traits.Clear();
            e.Counters.Clear();
        }
        else
        {
            e = new RuntimeEntity
            {
                EntityId = d.EntityId,
                EntrySerial = d.EntrySerial,
                Def = def,
                PlayerId = playerId,
                Zone = zone,
                Cost = d.Cost,
                Attack = d.Attack,
                Life = d.Life,
                MaxLife = d.MaxLife,
                IsEvolved = d.IsEvolved,
                IsSuperEvolved = d.IsSuperEvolved,
            IsSilenced = d.IsSilenced,
            IsManeuvering = d.IsManeuvering,
            ClanOverride = string.IsNullOrEmpty(d.ClanOverride) ? SymbolId<ClanTag>.Invalid : State.Schema.Clan(d.ClanOverride),
            LastWordsRemoved = d.LastWordsRemoved,
                IsRevealed = d.IsRevealed,
                EnteredTurn = d.EnteredTurn,
                BoardEntryOrder = d.BoardEntryOrder,
                AttacksThisTurn = d.AttacksThisTurn,
                AttackedThisTurn = d.AttackedThisTurn,
                EngagedThisTurn = d.EngagedThisTurn,
                FusedThisTurn = d.FusedThisTurn,
                IsFaith = d.IsFaith,
            };
        }

        e.NetHandCost = d.EffectiveHandCost;

        // 关键词 / 兵种 / 计数器：快照里已经发过来了，不还原的话
        // 客机画面上看不到守护外框、必杀图标，也看不到护符的吟唱倒计时。
        foreach (var kw in d.Keywords ?? new System.Collections.Generic.List<string>())
            if (!string.IsNullOrEmpty(kw)) e.Keywords.Add(State.Schema.Keyword(kw));
        foreach (var kv in d.KeywordValues ?? new System.Collections.Generic.Dictionary<string, int>())
            if (!string.IsNullOrEmpty(kv.Key)) e.KeywordValues[State.Schema.Keyword(kv.Key)] = kv.Value;
        foreach (var tr in d.Traits ?? new System.Collections.Generic.List<string>())
            if (!string.IsNullOrEmpty(tr)) e.Traits.Add(State.Schema.Trait(tr));
        foreach (var kv in d.Counters ?? new System.Collections.Generic.Dictionary<string, int>())
            if (!string.IsNullOrEmpty(kv.Key)) e.Counters[State.Schema.Counter(kv.Key)] = kv.Value;

        return e;
    }

    // ---------------------------------------------------------------- 换牌

    public bool IsInMulligan => Runner.Phase == MatchPhase.Mulligan;

    /// <summary>
    /// 导演模式先后手各确认一次，普通单机则自动处理 AI 一方。
    /// </summary>
    public void ConfirmPlayerMulligan(IReadOnlyList<RuntimeEntity> myReturningCards)
    {
        if (Runner.Phase != MatchPhase.Mulligan) return;

        if (myReturningCards != null && myReturningCards.Count > 0)
            Runner.Mulligan(MyPlayerId, myReturningCards);
        Recorder.RecordMulligan(MyPlayerId, 0, myReturningCards?.Select(c => c.EntityId));
        if (IsDirectorMode && MyPlayerId == State.FirstPlayer)
        {
            SyncDirectorActivePerspective();
            return;
        }

        // 仅在单机 AI 模式下替对手换牌；真人对战绝不篡改对手手牌（178 号文档 2.1）
        if (!IsPvpMatch && !IsRemote)
        {
            int foeId = 1 - MyPlayerId;
            List<RuntimeEntity> foeReturn = null;
            if (_omegaAgent != null)
            {
                try
                {
                    var hand = Hand(foeId);
                    var idxs = _omegaAgent.Mulligan(State, foeId);
                    if (idxs != null && idxs.Length > 0)
                    {
                        foeReturn = idxs
                            .Where(i => i >= 0 && i < hand.Count)
                            .Distinct()
                            .Select(i => hand[i])
                            .ToList();
                    }
                    else
                    {
                        foeReturn = new List<RuntimeEntity>();
                    }
                }
                catch (Exception ex)
                {
                    LogAiDiag("Mulligan 推理异常，回退默认换牌：" + ex.Message);
                    foeReturn = null;
                }
            }

            foeReturn ??= Hand(foeId).Where(c => c.Cost >= 5).ToList();
            if (foeReturn.Count > 0)
                Runner.Mulligan(foeId, foeReturn);
            Recorder.RecordMulligan(foeId, 0, foeReturn.Select(c => c.EntityId));
        }

        Runner.ConfirmMulligan();
        Recorder.RecordConfirmMulligan();
        _aiHandTracker?.RecordPostMulliganHand(State);
        if (_omegaAgent is V10BattleAgent v10PostMul)
            v10PostMul.SyncLiveState(Runner, 1 - MyPlayerId);
        ResolveAiPendingIfAny();
    }

    /// <summary>
    /// 若当前挂起的选择属于 AI 对手，自动替它完成；
    /// 属于我方或处于真人联机时**保持挂起**，交给 UI / 网络。
    /// </summary>
    public void ResolveAiPendingIfAny()
    {
        if (IsDirectorMode)
        {
            // 回合末的选择可能延迟换人，按最终行动方或当前选择方切视角。
            SyncDirectorActivePerspective();
            return;
        }
        if (IsPvpMatch || IsRemote) return; // 真人联机严禁 AI 接管对手的选择！（178 号文档 2.1）
        int guard = 0;
        while (Runner.IsWaitingForInput && Runner.PendingChoice != null)
        {
            var prompt = Runner.PendingChoice;
            if (prompt.PlayerId == MyPlayerId) return;
            if (++guard > 200) break;

            int choiceId = prompt.ChoiceId;
            int[] chosen = null;
            if (_omegaAgent != null)
            {
                try
                {
                    using(BattleFrameTrace.MeasureManaged("ai.pending.agentLock"))
                    lock (_aiAgentLock)
                    {
                        using(BattleFrameTrace.MeasureManaged("ai.pending.sync"))
                            _aiHandTracker?.Sync(State, midAbilityPending: true);
                        using(BattleFrameTrace.MeasureManaged("ai.pending.inference"))
                            chosen = _omegaAgent.AnswerPendingChoice(Runner, prompt, _aiHandTracker);
                    }
                }
                catch (Exception ex)
                {
                    LogAiDiag("PendingChoice 推理异常，回退默认选择：" + ex.Message);
                    chosen = null;
                }
            }
            if (chosen == null || (chosen.Length == 0 && prompt.MinSelect > 0))
            {
                using(BattleFrameTrace.MeasureManaged("ai.pending.fallback"))
                {
                    var fallback = FirstLegalChoicePolicy.Instance.Select(State, prompt);
                    chosen = fallback is int[] arr ? arr : fallback.ToArray();
                }
            }
            var pendingPlayer = prompt.PlayerId;
            var pendingTurn = State.PlayerTurnNumber(pendingPlayer);
            bool submitted;
            using(BattleFrameTrace.MeasureManaged("ai.pending.submit"))
                submitted = Runner.SubmitChoice(choiceId, chosen);
            if (submitted || Runner.PendingChoice?.ChoiceId != choiceId)
            {
                using(BattleFrameTrace.MeasureManaged("ai.pending.record"))
                    Recorder.RecordChoice(pendingPlayer, pendingTurn, chosen);
                continue;
            }

            // 若 AI 返回的选择被规则拒绝（未消解同一 ChoiceId），立刻回退 FirstLegalChoicePolicy 防止死循环
            int[] fbArr;
            using(BattleFrameTrace.MeasureManaged("ai.pending.fallback"))
            {
                var fb = FirstLegalChoicePolicy.Instance.Select(State, prompt);
                fbArr = fb is int[] fa ? fa : fb.ToArray();
            }
            bool fallbackSubmitted;
            using(BattleFrameTrace.MeasureManaged("ai.pending.submit"))
                fallbackSubmitted = Runner.SubmitChoice(choiceId, fbArr) || Runner.PendingChoice?.ChoiceId != choiceId;
            if (fallbackSubmitted)
            {
                using(BattleFrameTrace.MeasureManaged("ai.pending.record"))
                    Recorder.RecordChoice(pendingPlayer, pendingTurn, fbArr);
                continue;
            }

            // 仍无法提交（例如极端无合法目标的预选）：尝试取消预选或提交空集破除死锁
            using(BattleFrameTrace.MeasureManaged("ai.pending.submit"))
                if (prompt.CanCancel && Runner.CancelPendingChoice())
                    continue;
            bool emptySubmitted;
            using(BattleFrameTrace.MeasureManaged("ai.pending.submit"))
                emptySubmitted = Runner.SubmitChoice(choiceId, Array.Empty<int>()) || Runner.PendingChoice?.ChoiceId != choiceId;
            if (emptySubmitted)
            {
                using(BattleFrameTrace.MeasureManaged("ai.pending.record"))
                    Recorder.RecordChoice(pendingPlayer, pendingTurn, Array.Empty<int>());
                continue;
            }
            Console.WriteLine($"[OmegaAI] 无法消解 AI 挂起选择 choiceId={choiceId}，跳出防卡死");
            break;
        }
    }

    /// <summary>当前挂起的 BranchModeNode（供 SelectMode 弹窗渲染每个选项的中文描述）。</summary>
    public BranchModeNode GetPendingBranchModeNode()
    {
        if (EffectivePendingChoice?.Kind != ChoiceKind.SelectMode) return null;

        // 客机模式：从权威端下发的 SourceCardId 里反查 BranchModeNode（176 号文档 一.5）
        if (RemotePendingChoice != null && RemotePendingChoiceSourceCardId > 0)
        {
            var cardDef = State.CardDefOf(RemotePendingChoiceSourceCardId);
            if (cardDef?.Abilities != null)
            {
                foreach (var ab in cardDef.Abilities)
                {
                    var found = FindBranchModeRecursive(ab.Body);
                    if (found != null) return found;
                }
            }
        }

        // 发动前预选阶段 VM 还没开始跑、没有任何帧，
        // 此时要从这张卡的 AST 里把那个 BranchModeNode 找回来。
        if (Runner.PreAction?.Subject != null)
        {
            // 必须按当前动作时机匹配触发器：否则打牌时会拿进化能力里的模式节点，
            // 进化时又可能拿不到（174 号文档 BUG4）。
            var kind = Runner.PreAction.ActionKind;
            foreach (var ab in Runner.PreAction.Subject.Def?.Abilities ??
                                new System.Collections.Generic.List<AbilityDef>())
            {
                if (ab?.Trigger == null || ab.Body == null) continue;
                bool match = kind switch
                {
                    PlayerActionKind.Evolve => ab.Trigger.Event == CoreEvent.OnEvolve,
                    // 手动超进化会同时触发 Evolve: 与 Super-Evolve: 两个头，
                    // 只认 OnSuperEvolve 会让 Evolve: 下的模式抉择拿不到节点，
                    // 选项文字退化成空白占位符（175 号第二部分 4-4）。
                    PlayerActionKind.SuperEvolve => ab.Trigger.Event is CoreEvent.OnEvolve or CoreEvent.OnSuperEvolve,
                    PlayerActionKind.EngageAmulet => ab.Trigger.Event == CoreEvent.OnEngage,
                    _ => ab.Trigger.Event == CoreEvent.OnPlay,
                };
                if (!match) continue;
                // 经 MetaModeWeaver / InsteadWeaver 编织后，BranchModeNode 通常包在
                // ConditionalNode 的 Then/Else 里，必须递归查找。
                var found = FindBranchModeRecursive(ab.Body);
                if (found != null) return found;
            }
            return null;
        }

        var frames = Runner.Vm?.Frames;
        if (frames == null || frames.Count == 0) return null;
        var top = frames[^1];
        return top.Ip < top.Code.Count ? top.Code[top.Ip] as BranchModeNode : null;
    }

    private static BranchModeNode FindBranchModeRecursive(IReadOnlyList<EffectNode> nodes)
    {
        if (nodes == null) return null;
        foreach (var n in nodes)
        {
            if (n is BranchModeNode bm && bm.Kind == ModeDispatchKind.Choose) return bm;
            if (n is ConditionalNode c)
            {
                var r = FindBranchModeRecursive(c.Then) ?? FindBranchModeRecursive(c.Else);
                if (r != null) return r;
            }
        }
        return null;
    }

    /// <summary>当前挂起选择的来源实体（弹窗左侧展示「是哪张卡发起的」）。</summary>
    /// <summary>当前挂起是否可被玩家撤回（预选阶段才可）。</summary>
    // 客机模式下 Runner.PendingChoice 恒为 null，必须走 EffectivePendingChoice。
    public bool CanCancelPending => EffectivePendingChoice?.CanCancel == true;

    /// <summary>取消发动前预选：客机模式清理本地 RemotePendingChoice 并向权威端发送网络取消指令（177 号文档 二.1）。</summary>
    public bool CancelPendingChoice()
    {
        if (IsRemote)
        {
            if (RemotePendingChoice == null || !RemotePendingChoice.CanCancel) return false;
            RemotePendingChoice = null;
            _ = RemoteClient?.CancelPending();
            return true;
        }
        return Runner.CancelPendingChoice();
    }

    public RuntimeEntity GetPendingSourceEntity()
    {
        // 客机模式：从权威端下发的 SourceEntityId / SourceCardId 提取来源（176 号文档 一.5）
        if (RemotePendingChoice != null)
        {
            if (RemotePendingChoiceSourceEntityId >= 0)
            {
                var ent = State.Players.SelectMany(p => p.Board.Concat(p.Hand).Concat(p.CrestArea).Append(p.Leader))
                                       .FirstOrDefault(e => e?.EntityId == RemotePendingChoiceSourceEntityId);
                if (ent != null) return ent;
            }
            if (RemotePendingChoiceSourceCardId > 0)
            {
                var def = State.CardDefOf(RemotePendingChoiceSourceCardId);
                if (def != null) return new RuntimeEntity { Def = def, EntityId = RemotePendingChoiceSourceEntityId };
            }
        }

        // 预选阶段 VM 还没有帧，来源就是 PreAction.Subject
        if (Runner.PreAction?.Subject != null) return Runner.PreAction.Subject;

        var frames = Runner.Vm?.Frames;
        if (frames == null || frames.Count == 0) return null;
        var srcRef = frames[^1].Scope?.Source;
        if (srcRef == null) return null;
        return State.GetLive(srcRef.Value.EntityId, srcRef.Value.EntrySerial);
    }

    private readonly object _aiAgentLock = new();

    public static void LogAiDiag(string msg)
    {
        string line = $"[{DateTime.Now:HH:mm:ss.fff}] [OmegaAI] {msg}";
        Console.WriteLine(line);
        try
        {
            string logPath = System.IO.Path.Combine(ContentPaths.Root, "ai_diag.log");
            System.IO.File.AppendAllText(logPath, line + Environment.NewLine);
        }
        catch { }
    }

    internal sealed record AiThinkSnapshot(
        MatchRunner SimRunner,
        PublicHandTracker SimTracker,
        IReadOnlyList<PlayerAction> LivePoolActions,
        int StepSeed,
        int TurnNumber,
        int EventCount);

    /// <summary>
    /// 在 Godot 主线程拍摄只读状态快照（State.Clone + AttachPlaying + HandTracker 克隆），
    /// 彻底隔离后台搜索线程与主线程活状态，根治超时/并发导致的 Dictionary 死循环或状态损坏。
    /// </summary>
    internal AiThinkSnapshot PrepareOpponentThinkSnapshot()
    {
        if (IsFinished || IsMyTurn || IsWaitingForInput) return null;
        if (_omegaAgent == null) return null;

        var actions = Runner.GetLegalActions(includeExtraPpCancellation: _omegaAgent is V10BattleAgent);
        if (actions.Count <= 1) return null;

        try
        {
            _aiHandTracker?.Sync(State);
            if (_omegaAgent is V10BattleAgent v10Sync)
                v10Sync.SyncLiveState(Runner, State.ActivePlayer);
            IReadOnlyList<PlayerAction> livePool;
            if (_omegaAgent is V10BattleAgent)
            {
                livePool = actions;
            }
            else
            {
                var smart = Arena.SmartLegalActions(Runner, capForFixedPolicy: false);
                livePool = smart.Count > 0 ? smart : actions;
            }
            if (livePool.Count <= 1) return null;

            int stepSeed = Seeds.Combine(_matchSeed == 0 ? 20260418 : _matchSeed, ++_aiStepCounter);
            var clonedState = State.CloneDeterminized(State.ActivePlayer, stepSeed);
            var simRunner = MatchRunner.AttachPlaying(clonedState, Runner);
            var simTracker = _aiHandTracker?.CloneForRollout();
            return new AiThinkSnapshot(simRunner, simTracker, livePool, stepSeed, State.TurnNumber, State.EventLog.Count);
        }
        catch (Exception ex)
        {
            LogAiDiag("PrepareOpponentThinkSnapshot 异常，回退内置 AI：" + ex.Message);
            return null;
        }
    }

    /// <summary>
    /// 后台线程纯隔离推理：只触碰主线程拍好的私有克隆快照，绝不触碰活 Runner/State，
    /// 并用 _aiAgentLock 串行化 _omegaAgent 访问，杜绝多线程并发修改置换表引发死循环。
    /// </summary>
    internal (IReadOnlyList<PlayerAction> PoolActions, int ChosenIdx, bool UseFallback, int SnapTurn, int SnapEvents) ThinkOpponentAction(AiThinkSnapshot snap)
    {
        if (snap == null || _omegaAgent == null)
            return (Array.Empty<PlayerAction>(), -1, true, -1, -1);

        try
        {
            lock (_aiAgentLock)
            {
                var simActions = snap.SimRunner.GetLegalActions(includeExtraPpCancellation: _omegaAgent is V10BattleAgent);
                if (simActions.Count == 0)
                    return (snap.LivePoolActions, -1, true, snap.TurnNumber, snap.EventCount);

                IReadOnlyList<PlayerAction> simPool;
                if (_omegaAgent is V10BattleAgent)
                {
                    simPool = simActions;
                }
                else
                {
                    var simSmart = Arena.SmartLegalActions(snap.SimRunner, capForFixedPolicy: false);
                    simPool = simSmart.Count > 0 ? simSmart : simActions;
                }
                int idx = _omegaAgent.ChooseActionIndex(snap.SimRunner, simPool, snap.StepSeed, snap.SimTracker);
                if (idx >= 0 && idx < simPool.Count)
                {
                    if (simPool.Count == snap.LivePoolActions.Count)
                        return (snap.LivePoolActions, idx, false, snap.TurnNumber, snap.EventCount);

                    // 极端兜底：按 ActionKey 精确匹配回主线程活池
                    var targetKey = ActionKey.From(simPool[idx]);
                    for (int i = 0; i < snap.LivePoolActions.Count; i++)
                    {
                        if (ActionKey.From(snap.LivePoolActions[i]).Equals(targetKey))
                            return (snap.LivePoolActions, i, false, snap.TurnNumber, snap.EventCount);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            LogAiDiag("主阶段后台推理异常，回退内置 AI：" + ex.Message);
        }
        return (snap.LivePoolActions, -1, true, snap.TurnNumber, snap.EventCount);
    }

    /// <summary>检查当前是否存在属于 AI 的挂起选择（避免 UI 误判成玩家等待输入导致永久死锁）。</summary>
    public bool IsAiPendingChoice => !IsPvpMatch && !IsRemote && Runner.IsWaitingForInput
        && Runner.PendingChoice != null && Runner.PendingChoice.PlayerId != MyPlayerId;

    /// <summary>检查是否出现异常的无弹窗挂起状态（IsWaitingForInput=true 但 PendingChoice=null）。</summary>
    public bool IsOrphanWaitingInput => !IsRemote && Runner.IsWaitingForInput && Runner.PendingChoice == null;

    /// <summary>强制尝试解除无法消解的 AI 挂起选择或孤儿挂起状态，作为最后一道防死锁保险。</summary>
    public void ForceRecoverAiPendingDeadlock()
    {
        if (IsRemote) return;
        LogAiDiag($"触发 AI 挂起死锁强恢复：Waiting={Runner.IsWaitingForInput}, ChoiceId={Runner.PendingChoice?.ChoiceId}, Active={State.ActivePlayer}, Turn={State.TurnNumber}");
        try { Runner.CancelPendingChoice(); } catch { }
        if (Runner.IsWaitingForInput && Runner.PendingChoice != null)
        {
            try { Runner.SubmitChoice(Runner.PendingChoice.ChoiceId, Array.Empty<int>()); } catch { }
        }
        if (!IsMyTurn && !IsFinished && !Runner.IsWaitingForInput)
        {
            try
            {
                int actPlayer = State.ActivePlayer;
                int actTurn = State.PlayerTurnNumber(actPlayer);
                Runner.EndTurn();
                Recorder.RecordAction(actPlayer, actTurn, new PlayerAction { Kind = PlayerActionKind.EndTurn });
                InvalidateLegalActions();
            }
            catch { }
        }
    }

    private bool CheckAiTurnActionCap()
    {
        int curTurn = State.TurnNumber;
        if (_aiTurnNumber != curTurn)
        {
            _aiTurnNumber = curTurn;
            _aiTurnActionCount = 0;
        }
        if (++_aiTurnActionCount > 45)
        {
            LogAiDiag($"第 {curTurn} 回合动作数超过 45 步上限，强制结束回合防死循环");
            int actPlayer = State.ActivePlayer;
            int actTurn = State.PlayerTurnNumber(actPlayer);
            Runner.EndTurn();
            Recorder.RecordAction(actPlayer, actTurn, new PlayerAction { Kind = PlayerActionKind.EndTurn });
            InvalidateLegalActions();
            ResolveAiPendingIfAny();
            return true;
        }
        return false;
    }

    /// <summary>在 Godot 主线程提交后台线程算出的 AI 动作。</summary>
    public bool CommitOpponentAction(IReadOnlyList<PlayerAction> poolActions, int chosenIdx, bool useFallback, int snapTurn = -1, int snapEvents = -1)
    {
        using(BattleFrameTrace.MeasureManaged("ai.commit.prePending"))
            ResolveAiPendingIfAny();
        if (IsFinished || IsMyTurn || IsWaitingForInput) return false;
        if (snapTurn >= 0 && (State.TurnNumber != snapTurn || State.EventLog.Count != snapEvents))
            return false;
        using(BattleFrameTrace.MeasureManaged("ai.commit.cap"))
            if (CheckAiTurnActionCap()) return true;
        if (!useFallback && poolActions != null && chosenIdx >= 0 && chosenIdx < poolActions.Count)
        {
            var chosenAct = poolActions[chosenIdx];
            int actPlayer = State.ActivePlayer;
            int actTurn = State.PlayerTurnNumber(actPlayer);
            bool executed;
            using(BattleFrameTrace.MeasureManaged("ai.commit.nativeExecute"))
                executed = Runner.Execute(chosenAct);
            if (executed)
            {
                using(BattleFrameTrace.MeasureManaged("ai.commit.record"))
                {
                    Recorder.RecordAction(actPlayer, actTurn, chosenAct, chosenIdx);
                    InvalidateLegalActions();
                }
                using(BattleFrameTrace.MeasureManaged("ai.commit.postPending"))
                    ResolveAiPendingIfAny();
                return true;
            }
            LogAiDiag($"选定动作 {chosenAct.Kind} 执行返回 false，自动回退兜底动作");
        }
        using(BattleFrameTrace.MeasureManaged("ai.commit.fallback"))
            return StepOpponentTurn(skipOmegaSearch: true);
    }

    public bool StepOpponentTurn(bool skipOmegaSearch = false)
    {
        ResolveAiPendingIfAny();
        if (IsFinished || IsMyTurn || IsWaitingForInput) return false;
        if (CheckAiTurnActionCap()) return true;

        var actions = Runner.GetLegalActions(includeExtraPpCancellation: _omegaAgent is V10BattleAgent);
        if (actions.Count == 0)
        {
            Runner.EndTurn();
            ResolveAiPendingIfAny();
            return false;
        }

        if (_omegaAgent != null && !skipOmegaSearch)
        {
            try
            {
                _aiHandTracker?.Sync(State);
                if (_omegaAgent is V10BattleAgent v10SyncStep)
                    v10SyncStep.SyncLiveState(Runner, State.ActivePlayer);
                IReadOnlyList<PlayerAction> poolActions;
                if (_omegaAgent is V10BattleAgent)
                {
                    poolActions = actions;
                }
                else
                {
                    var smart = Arena.SmartLegalActions(Runner, capForFixedPolicy: false);
                    poolActions = smart.Count > 0 ? smart : actions;
                }
                int stepSeed = Seeds.Combine(_matchSeed == 0 ? 20260418 : _matchSeed, ++_aiStepCounter);
                int idx = _omegaAgent.ChooseActionIndex(Runner, poolActions, stepSeed, _aiHandTracker);
                if (idx >= 0 && idx < poolActions.Count)
                {
                    var chosenAct = poolActions[idx];
                    int actPlayer = State.ActivePlayer;
                    int actTurn = State.PlayerTurnNumber(actPlayer);
                    if (Runner.Execute(chosenAct))
                    {
                        Recorder.RecordAction(actPlayer, actTurn, chosenAct, idx);
                        InvalidateLegalActions();
                        ResolveAiPendingIfAny();
                        return true;
                    }
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine("[OmegaAI] 主阶段推理异常，回退内置 AI：" + ex.Message);
            }
        }

        // 优先级：额外PP → 融合 → 出牌 → 进化 → 启动护符 → 攻击 → 结束回合；逐个尝试，避免某个动作 Execute=false 死循环
        PlayerActionKind[] priorityOrder =
        {
            PlayerActionKind.UseExtraPp,
            PlayerActionKind.FuseCards,
            PlayerActionKind.PlayCard,
            PlayerActionKind.Evolve,
            PlayerActionKind.SuperEvolve,
            PlayerActionKind.EngageAmulet,
            PlayerActionKind.Attack,
            PlayerActionKind.EndTurn,
        };
        int fbPlayer = State.ActivePlayer;
        int fbTurn = State.PlayerTurnNumber(fbPlayer);
        foreach (var kind in priorityOrder)
        {
            foreach (var act in actions)
            {
                if (act.Kind != kind) continue;
                if (Runner.Execute(act))
                {
                    Recorder.RecordAction(fbPlayer, fbTurn, act);
                    InvalidateLegalActions();
                    ResolveAiPendingIfAny();
                    return true;
                }
            }
        }

        // 兜底强制结束回合，绝不卡死
        Runner.EndTurn();
        Recorder.RecordAction(fbPlayer, fbTurn, new PlayerAction { Kind = PlayerActionKind.EndTurn });
        InvalidateLegalActions();
        ResolveAiPendingIfAny();
        return true;
    }

    // ---------------------------------------------------------------- 回合状态

    public bool IsMyTurn => State.ActivePlayer == MyPlayerId;
    // 客机模式本地不跑 VM，Runner 里永远不是「等待输入」；
    // 真正在等选目标是权威端，靠远端快照的 Pending 体现。
    public bool IsWaitingForInput => RemotePendingChoice != null || Runner.IsWaitingForInput;
    public bool IsFinished => (RemotePhase ?? Runner.Phase) == MatchPhase.Finished;
    public int Winner => RemoteWinner ?? Runner.Winner();

    // ---------------------------------------------------------------- 计数读取

    public int ReadCounter(int playerId, string counterName)
    {
        if (string.IsNullOrEmpty(counterName)) return 0;
        try
        {
            var key = Schema.Counter(counterName);
            // 必须走 BattleState.ReadCounter，不能直接查字典：
            // 那里有进化/超进化解锁守卫，未解锁时恒读 0。
            return State.ReadCounter(playerId, key);
        }
        catch
        {
            return 0;
        }
    }

    public IReadOnlyList<RuntimeEntity> Hand(int playerId)
        => State.EnumerateZone(ZoneRef.Hand, playerId).ToList();

    public IReadOnlyList<RuntimeEntity> Board(int playerId)
        => State.EnumerateZone(ZoneRef.Board, playerId).ToList();

    public IReadOnlyList<RuntimeEntity> Crests(int playerId)
        => State.EnumerateZone(ZoneRef.CrestArea, playerId).ToList();

    public RuntimeEntity Leader(int playerId) => State.Players[playerId].Leader;

    /// <summary>设置本局独立的主战角色覆盖（不影响共享牌组对象，避免双方选同一套牌时串扰）。</summary>
    public void SetLeaderCharacterOverride(int playerId, string leaderCharacterId)
    {
        if (playerId == 0) _leaderOverride0 = leaderCharacterId?.Trim() ?? "";
        else if (playerId == 1) _leaderOverride1 = leaderCharacterId?.Trim() ?? "";
    }

    /// <summary>获取对应玩家本局主战角色 ID（优先使用本局独立设定，否则回退牌组默认主战）。</summary>
    public string LeaderCharacterIdOf(int playerId)
    {
        if (playerId == 0)
            return _leaderOverride0 != null ? _leaderOverride0 : (_deck0?.LeaderCharacterId ?? "");
        return _leaderOverride1 != null ? _leaderOverride1 : (_deck1?.LeaderCharacterId ?? "");
    }

    /// <summary>获取对应玩家的构筑牌组引用。</summary>
    public ConstructedDeck DeckOf(int playerId) => playerId == 0 ? _deck0 : _deck1;

    // ---------------------------------------------------------------- 手牌

    public bool TryPlayCard(RuntimeEntity card, out string reason)
    {
        reason = "";
        if (card == null) { reason = "卡不存在"; return false; }
        if (IsRemote) { _ = RemoteClient.PlayCard(card.EntityId); return true; }
        if (!Runner.PlayCard(card))
        {
            reason = "无法打出（费用不足、时机不对或该卡不可用）";
            return false;
        }
        Recorder.RecordAction(MyPlayerId, State.PlayerTurnNumber(MyPlayerId),
            new PlayerAction { Kind = PlayerActionKind.PlayCard, Subject = card });
        InvalidateLegalActions();
        ResolveAiPendingIfAny();
        return true;
    }

    public bool CanPlayCard(RuntimeEntity card)
    {
        if (card == null) return false;
        if (!IsMyTurn || IsWaitingForInput) return false;
        return GetLegalActionsCached().Any(a =>
            a.Kind == PlayerActionKind.PlayCard && a.Subject?.EntityId == card.EntityId);
    }

    // ---------------------------------------------------------------- 攻击

    public bool TryAttack(RuntimeEntity attacker, RuntimeEntity defender, out string reason)
    {
        reason = "";
        if (attacker == null || defender == null) { reason = "目标无效"; return false; }
        if (IsRemote) { _ = RemoteClient.Attack(attacker.EntityId, defender.EntityId); return true; }
        // Attack 是 void：先确认「这一对 (attacker, defender) 在合法动作里」，
        // 再调用。否则调用会被内部守卫静默吞掉，UI 却以为打出去了。
        bool legal = GetLegalActionsCached().Any(a =>
            a.Kind == PlayerActionKind.Attack
            && a.Subject?.EntityId == attacker.EntityId
            && a.Target?.EntityId == defender.EntityId);

        if (!legal)
        {
            reason = "无法攻击（未就绪、目标不合法或非我方回合）";
            return false;
        }

        Runner.Attack(attacker, defender);
        Recorder.RecordAction(MyPlayerId, State.PlayerTurnNumber(MyPlayerId),
            new PlayerAction { Kind = PlayerActionKind.Attack, Subject = attacker, Target = defender });
        ResolveAiPendingIfAny();
        return true;
    }

    /// <summary>该随从本回合能否攻击（决定是否画绿/黄光环）。</summary>
    public bool CanAttackWith(RuntimeEntity unit)
    {
        if (unit == null) return false;
        if (!IsMyTurn || IsWaitingForInput) return false;
        return GetLegalActionsCached().Any(a =>
            a.Kind == PlayerActionKind.Attack && a.Subject?.EntityId == unit.EntityId);
    }

    /// <summary>当前合法攻击目标集合（用于拖拽时点亮红色锁定圈）。</summary>
    public HashSet<long> LegalAttackTargets(RuntimeEntity attacker)
    {
        var set = new HashSet<long>();
        if (attacker == null) return set;
        foreach (var a in GetLegalActionsCached())
        {
            if (a.Kind != PlayerActionKind.Attack) continue;
            if (a.Subject?.EntityId != attacker.EntityId) continue;
            if (a.Target != null) set.Add(a.Target.EntityId);
        }
        return set;
    }

    // ---------------------------------------------------------------- 进化 / 超进化

    public bool CanEvolveUnit(RuntimeEntity e)
        => e != null && e.Zone == ZoneRef.Board
           && e.PlayerId == MyPlayerId && State.ActivePlayer == MyPlayerId
           && !e.IsEvolved && !e.IsSuperEvolved
           && GetLegalActionsCached().Any(a =>
                a.Kind == PlayerActionKind.Evolve && a.Subject?.EntityId == e.EntityId);

    public bool CanSuperEvolveUnit(RuntimeEntity e)
        => e != null && e.Zone == ZoneRef.Board
           && e.PlayerId == MyPlayerId && State.ActivePlayer == MyPlayerId
           && !e.IsEvolved && !e.IsSuperEvolved
           && GetLegalActionsCached().Any(a =>
                a.Kind == PlayerActionKind.SuperEvolve && a.Subject?.EntityId == e.EntityId);

    public bool TryEvolve(RuntimeEntity e, bool super)
    {
        if (e == null || e.PlayerId != MyPlayerId || State.ActivePlayer != MyPlayerId) return false;
        if (IsRemote) { _ = RemoteClient.Evolve(e.EntityId, super); return true; }
        bool ok = Runner.Evolve(e, super);
        if (ok)
        {
            Recorder.RecordAction(MyPlayerId, State.PlayerTurnNumber(MyPlayerId),
                new PlayerAction { Kind = super ? PlayerActionKind.SuperEvolve : PlayerActionKind.Evolve, Subject = e });
            InvalidateLegalActions();
            ResolveAiPendingIfAny();
        }
        return ok;
    }

    // ---------------------------------------------------------------- 启动 / 融合

    public bool CanEngageUnit(RuntimeEntity e, out int cost)
    {
        cost = 0;
        if (e == null || e.Zone != ZoneRef.Board || e.PlayerId != MyPlayerId || State.ActivePlayer != MyPlayerId) return false;
        Runner.Turns.CanEngageAmulet(MyPlayerId, e, out cost);
        return GetLegalActionsCached().Any(a =>
            a.Kind == PlayerActionKind.EngageAmulet && a.Subject?.EntityId == e.EntityId);
    }

    public bool TryEngage(RuntimeEntity e)
    {
        if (e == null || e.PlayerId != MyPlayerId || State.ActivePlayer != MyPlayerId) return false;
        if (IsRemote) { _ = RemoteClient.EngageAmulet(e.EntityId); return true; }
        bool ok = Runner.EngageAmulet(e);
        if (ok)
        {
            Recorder.RecordAction(MyPlayerId, State.PlayerTurnNumber(MyPlayerId),
                new PlayerAction { Kind = PlayerActionKind.EngageAmulet, Subject = e });
            InvalidateLegalActions();
            ResolveAiPendingIfAny();
        }
        return ok;
    }

    public bool CanStartFuse(RuntimeEntity card)
    {
        if (card == null || card.Zone != ZoneRef.Hand) return false;
        return GetLegalActionsCached().Any(a =>
            a.Kind == PlayerActionKind.FuseCards && a.Subject?.EntityId == card.EntityId);
    }

    // ---- 融合选材模式（状态保存在控制器里，UI 只读） ----
    public bool IsInFuseMode { get; private set; }
    public RuntimeEntity FuseBaseCard { get; private set; }
    public List<RuntimeEntity> SelectedFuseMaterials { get; } = new();

    public void StartFuseMode(RuntimeEntity baseCard)
    {
        if (!CanStartFuse(baseCard)) return;
        IsInFuseMode = true;
        FuseBaseCard = baseCard;
        SelectedFuseMaterials.Clear();
    }

    public bool CanUseAsFuseMaterial(RuntimeEntity mat)
    {
        if (!IsInFuseMode || FuseBaseCard == null || mat == null) return false;
        if (mat.Zone != ZoneRef.Hand || ReferenceEquals(mat, FuseBaseCard)) return false;
        return Runner.Turns.CanFuseCards(MyPlayerId, FuseBaseCard, new[] { mat }, out _);
    }

    public void ToggleFuseMaterial(RuntimeEntity mat)
    {
        if (!CanUseAsFuseMaterial(mat)) return;
        if (SelectedFuseMaterials.Any(m => m.EntityId == mat.EntityId))
            SelectedFuseMaterials.RemoveAll(m => m.EntityId == mat.EntityId);
        else
            SelectedFuseMaterials.Add(mat);
    }

    public bool ConfirmFuse()
    {
        if (!IsInFuseMode || FuseBaseCard == null || SelectedFuseMaterials.Count == 0) return false;
        if (IsRemote)
        {
            _ = RemoteClient.Fuse(FuseBaseCard.EntityId, SelectedFuseMaterials.Select(m => m.EntityId));
            CancelFuseMode();
            return true;
        }
        var mats = SelectedFuseMaterials.ToList();
        var baseCard = FuseBaseCard;
        bool ok = Runner.FuseCards(baseCard, mats);
        if (ok)
        {
            Recorder.RecordAction(MyPlayerId, State.PlayerTurnNumber(MyPlayerId),
                new PlayerAction { Kind = PlayerActionKind.FuseCards, Subject = baseCard, Materials = mats });
            CancelFuseMode();
            ResolveAiPendingIfAny();
        }
        return ok;
    }

    public void CancelFuseMode()
    {
        IsInFuseMode = false;
        FuseBaseCard = null;
        SelectedFuseMaterials.Clear();
    }

    // ---------------------------------------------------------------- 回合推进

    public void EndTurn()
    {
        if (IsWaitingForInput) return;

        // 只能结束自己的回合。
        //
        // 少了这道守卫，对面回合时点结束按钮也会照常执行：
        // 内核看到 ActivePlayer 是对方，于是「结束对方的回合、开始我方的回合」，
        // 表现出来就是玩家能替 AI 结束它的回合。
        if (!IsMyTurn || IsInMulligan) return;

        int turnNow = State.PlayerTurnNumber(MyPlayerId);
        Runner.EndTurn();
        Recorder.RecordAction(MyPlayerId, turnNow, new PlayerAction { Kind = PlayerActionKind.EndTurn });
        ResolveAiPendingIfAny();
    }

    // ---------------------------------------------------------------- 规则求值缓存

    private List<PlayerAction> _cachedLegalActions;
    private int _cachedEventCount = -1;
    private int _cachedTurn = -1;
    private int _cachedActivePlayer = -1;
    private int _cachedPp = -1;

    /// <summary>
    /// 带版本脏标记的合法动作查询。
    ///
    /// MatchRunner.GetLegalActions 每次都要对所有手牌求法术目标、
    /// 两两组合求融合材料、对全场随从跑 CanAttack（内含光环扫描）。
    /// 而一次界面刷新里 CanPlayCard / CanAttackWith / CanEvolveUnit …
    /// 会被调用十几遍 —— 全在裸调它。缓存后单帧规则求值开销降一个数量级。
    ///
    /// 失效条件挑「局面真的变了」的四个信号：事件数、回合数、当前玩家、PP。
    /// 挂起选择时一律重算：那意味着局面刚被推进到待输入点。
    /// </summary>
    private List<PlayerAction> GetLegalActionsCached()
    {
        int evCnt = State.EventLog.Count;
        int ap = State.ActivePlayer;
        int turn = State.PlayerTurnNumber(ap);
        int pp = ReadCounter(ap, "pp");

        if (_cachedLegalActions == null
            || _cachedEventCount != evCnt
            || _cachedTurn != turn
            || _cachedActivePlayer != ap
            || _cachedPp != pp
            || Runner.IsWaitingForInput)
        {
            _cachedLegalActions = Runner.GetLegalActions();
            _cachedEventCount = evCnt;
            _cachedTurn = turn;
            _cachedActivePlayer = ap;
            _cachedPp = pp;
        }
        return _cachedLegalActions;
    }

    /// <summary>动作已执行：立刻作废缓存，避免读到上一帧的旧结论。</summary>
    private void InvalidateLegalActions() => _cachedLegalActions = null;

    public bool CanUseExtraPp()
        => GetLegalActionsCached().Any(a => a.Kind == PlayerActionKind.UseExtraPp);

    public bool TryUseExtraPp()
    {
        if (!IsMyTurn || IsInMulligan || IsWaitingForInput || IsFinished) return false;
        if (IsRemote) { _ = RemoteClient?.UseExtraPp(); return true; }
        bool ok = Runner.UseExtraPp();
        if (ok)
        {
            Recorder.RecordAction(MyPlayerId, State.PlayerTurnNumber(MyPlayerId),
                new PlayerAction { Kind = PlayerActionKind.UseExtraPp });
            InvalidateLegalActions();
            ResolveAiPendingIfAny();
        }
        return ok;
    }

    // ---------------------------------------------------------------- Extra PP

    /// <summary>该玩家是否是后手（只有后手才有 Extra PP 框）。</summary>
    /// 注意 State.FirstPlayer 是 int（玩家 id），不是 PlayerState 对象 ——
    /// 早先拿它跟 PlayerState 比 Equals，永远不等，于是两边都被判成后手。
    public bool IsSecondPlayer(int playerId)
        => playerId != State.FirstPlayer;

    /// <summary>
    /// 后手的 Extra PP 当前是否处于「耀金可用态」。
    ///
    /// 规则：1~5 回合看 UsedEarlyExtraPp；第 6 回合起刷新，看 UsedLateExtraPp。
    /// 这不是 UI 自定义规则 —— 是内核实际使用的判定，这里只是暴露给界面。
    /// </summary>
    public bool IsExtraPpAvailableInPhase(int playerId)
    {
        if (!State.Rules.EnableExtraPpForSecondPlayer) return false;
        if (!IsSecondPlayer(playerId)) return false;

        var p = State.Players[playerId];
        if (p.UsedExtraPpThisTurn) return false;
        bool early = State.PlayerTurnNumber(playerId) <= State.Rules.ExtraPpEarlyPhaseLastTurn;
        return early ? !p.UsedEarlyExtraPp : !p.UsedLateExtraPp;
    }

    // ---------------------------------------------------------------- 拖拽判定

    /// <summary>手牌区上沿：松手位置高于这条线才算「拖到战场」。</summary>
    /// <summary>
    /// 出牌判定线的基准值（720p 下）。
    ///
    /// 真正的判定必须用 HandZoneTopYFor(视口高) —— 手牌区锚在窗口底部，
    /// 判定线也必须跟着走。窗口拉到 1080 时手牌在 Y≈950，
    /// 却要拖到 Y&lt;500（屏幕上半截）才能打出，手感完全错乱。
    /// 这个常量保留给无视口上下文的调用方与既有门禁。
    /// </summary>
    public const float HandZoneTopY = 500f;

    /// <summary>出牌判定线距窗口底部的恒定距离（720 - 500 = 220）。</summary>
    public const float HandZoneBottomGap = 220f;

    /// <summary>按实际视口高度算出的出牌判定线。</summary>
    public static float HandZoneTopYFor(float viewportHeight)
        => viewportHeight > 0f ? viewportHeight - HandZoneBottomGap : HandZoneTopY;

    /// <summary>
    /// 拖拽松手时是否应当打出这张牌。
    ///
    /// 抽成纯函数是为了可测：真实判定发生在 Godot 的 _Input 里，
    /// 而事件没法在无头工程里模拟 —— 但「松手位置 + 卡是否可打」这段
    /// 逻辑是可以完全确定的，把它留在这里就能被门禁覆盖。
    /// </summary>
    public static bool ShouldPlayOnRelease(float releaseGlobalY, bool isDraggingCard)
        => isDraggingCard && releaseGlobalY < HandZoneTopY;

    /// <summary>
    /// 攻击松手时该打谁：先判主战者，再判随从。
    /// 命中框以矩形描述，调用方传入实际屏幕矩形。
    /// </summary>
    public RuntimeEntity ResolveAttackTarget(
        RuntimeEntity attacker,
        (Rect2Like rect, RuntimeEntity entity)[] candidates,
        float releaseX, float releaseY)
    {
        if (attacker == null) return null;
        var legal = LegalAttackTargets(attacker);

        foreach (var (rect, entity) in candidates)
        {
            if (entity == null) continue;
            if (!legal.Contains(entity.EntityId)) continue;
            if (releaseX >= rect.X && releaseX <= rect.X + rect.W
                && releaseY >= rect.Y && releaseY <= rect.Y + rect.H)
                return entity;
        }
        return null;
    }

    // ---------------------------------------------------------------- 挂起选择

    public bool HasPendingChoice => Runner.IsWaitingForInput;

    public void SubmitChoice(int choiceId, params int[] selected)
    {
        int cp = Runner.PendingChoice?.PlayerId ?? MyPlayerId;
        int ct = State.PlayerTurnNumber(cp);
        Runner.SubmitChoice(choiceId, selected);
        Recorder.RecordChoice(cp, ct, selected);
        // 玩家做完选择后，若接下来轮到 AI 的选择就替它消解；
        // 若又轮到我方则保持挂起继续等 UI。
        ResolveAiPendingIfAny();
    }
}

/// <summary>卡面上的能力类型标记（由「红色书页 / 绿色旗子 / 空」三态驱动）。</summary>
public enum UnitAbilityBadge
{
    /// <summary>无谢幕曲也无时机能力 —— 底部留空，不画图标。</summary>
    None,
    /// <summary>有谢幕曲（Last Words）—— 红色书页图标。</summary>
    LastWords,
    /// <summary>有时机能力（在 XX 时）—— 绿色旗帜图标。</summary>
    Triggered,
}

/// <summary>从 CardDef 判定该显示哪种底部标记。</summary>
public static class UnitAbilityBadgeResolver
{
    public static UnitAbilityBadge Resolve(CardDef def)
    {
        if (def?.Abilities == null || def.Abilities.Count == 0) return UnitAbilityBadge.None;

        bool hasLastWords = false;
        bool hasTriggered = false;

        foreach (var ab in def.Abilities)
        {
            if (ab?.Trigger == null) continue;
            var ev = ab.Trigger.Event;

            // (1) 谢幕曲 -> 红色书页
            if (ev == CoreEvent.OnDestroy)
            {
                hasLastWords = true;
                continue;
            }

            // (2) 明确排除：这些不是「在场上持续监听的时机能力」。
            //     入场曲用完就没了，PassiveAura 是常驻关键词，
            //     OnEngage 是玩家主动启动，BattleStart 是开局一次性。
            //     把这几类画成绿旗，会让每张普通随从底部都亮一个图标。
            if (ev is CoreEvent.OnPlay or CoreEvent.PassiveAura
                   or CoreEvent.OnEngage or CoreEvent.BattleStart)
                continue;

            // (3) 手动进化冒号头也即时结算，不常驻监听
            if ((ev is CoreEvent.OnEvolve or CoreEvent.OnSuperEvolve) && ab.Trigger.ManualEvolveOnly)
                continue;

            // (4) 必须在场上才监听的才算
            if (ab.Trigger.ActiveZone != ActiveZoneScope.Board)
                continue;

            hasTriggered = true;
        }

        if (hasLastWords) return UnitAbilityBadge.LastWords;
        if (hasTriggered) return UnitAbilityBadge.Triggered;
        return UnitAbilityBadge.None;
    }

    /// <summary>该能力是否会在触发时发出一圈光效（时机能力）。</summary>
    public static bool FlashesOnTrigger(UnitAbilityBadge badge)
        => badge == UnitAbilityBadge.Triggered;
}

/// <summary>与 Godot.Rect2 字段兼容的最小矩形（避免 Bridge 层引用 Godot）。</summary>
public readonly struct Rect2Like
{
    public readonly float X, Y, W, H;
    public Rect2Like(float x, float y, float w, float h) { X = x; Y = y; W = w; H = h; }
}
