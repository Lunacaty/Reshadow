using System;
using System.Collections.Generic;
using System.Linq;
using Godot;
using ShadowverseFan.KernelV3.Battle;
using ShadowverseFan.KernelV3.Core;
using ShadowverseFan.KernelV3.Packs;
using ShadowverseFan.KernelV3.Vm;
using ShadowverseFan.Ui.Bridge;
using ShadowverseFan.Ui.Theme;
using ShadowverseFan.Ui.Widgets;

namespace ShadowverseFan.Ui.Battle;

/// <summary>
/// 战斗桌面根节点：实现《影之诗：超凡世界》三层动画与输入管理架构。
///
///   第一层（无条件动画）：拖拽手牌 _dragGhost、随从攻击瞄准浮动 _anims.SetAiming。
///                        在非阻塞事件动画播放期间随时可用、实时响应。
///   第二层（非阻塞事件动画）：出牌、入场、攻击冲撞、受击抖动、伤害飘字、破坏碎裂、超进化击飞、抽牌、回合切换。
///                        按 FIFO 在 _seq 中排队播放，不锁死玩家的后续出牌与攻击指令（动画落后于后端）。
///                        离场随从通过 _dyingProxies 保留视觉替身，直至其死亡/击飞动画播放完毕。
///   第三层（阻塞性动画/状态）：进化/超进化（Seq.IsBlocking = true）、需要 Choose 的挂起交互（PendingChoice）、终局结算。
///                        进入队列即锁定玩家状态操作；Choose 与终局弹窗等待前置动画全部播完后才弹出。
/// </summary>
public partial class BattleScreenRoot : Control
{
    private GameSessionStore _store;
    private BattleSessionController _ctrl;

    private BattlefieldCanvas _field;
    private LeaderMedallionWidget _allyLeader;
    private LeaderMedallionWidget _foeLeader;
    private RightCommandColumnWidget _rightCol;
    private TopLeftCardActionPanel _actionPanel;
    private Control _handLayer;
    private Control _overlayLayer;

    /// <summary>左下角效果发动浮窗栈。</summary>
    private AbilityActivationToastStack _toastStack;

    private readonly BoardAnimDirector _anims = new();
    private readonly AnimQueue _seq = new();

    private bool _lastHitBySuperEvolved;
    private VBoxContainer _boardAlly;
    private VBoxContainer _boardFoe;
    private Button _pageBtn;
    private Button _menuBtn;
    private BattleVfxDirector _vfx;
    private MulliganOverlay _mulligan;
    private PendingChoiceOverlay _pending;
    private MatchResultOverlay _result;
    private double _aiTimer;
    private double _aiThinkElapsed;
    private double _seqBusyElapsed;
    private int _aiPendingStuckChoiceId = -1;
    private int _aiPendingStuckFrames;
    private System.Threading.Tasks.Task<(IReadOnlyList<PlayerAction> Pool, int Idx, bool Fallback, int SnapTurn, int SnapEvents)> _aiThinkTask;
    private int _lastEventIdx;

    private readonly Dictionary<long, Vector2> _unitCenters = new();
    private readonly Dictionary<long, Vector2> _unitTops = new();
    private readonly Dictionary<long, RuntimeEntity> _lastBoardEntities = new();
    private readonly Dictionary<long, BoardUnitWidget> _dyingProxies = new();
    /// <summary>当前正由浮层攻击替身接管绘制的棋子 ID，防止攻击中途 RebuildBoards 重建出重复静止棋子。</summary>
    private readonly HashSet<long> _hiddenAttackingIds = new();

    /// <summary>
    /// 未播伤害账本：entityId -> 需要**补回去**的生命值。
    ///
    /// 后端伤害立即结算，但受击动画还排在 _seq 里。若不记账，
    /// Rebuild 出来的棋子当场就显示扣完血的数值 ——
    /// 玩家看到的是「还没被打，盾牌先掉」。
    /// 账上记为正值，_Draw 用它加回可见血量；
    /// 等 _seq 真正播到那一段 OnDamaged 时才销账，盾牌与飘字同帧跳变。
    /// </summary>
    private readonly Dictionary<long, int> _pendingLifeDelta = new();
    private readonly Dictionary<long, int> _pendingAtkDelta = new();

    /// <summary>
    /// 未播进化账本：后端已进化但翻面动画还在排队时，
    /// 暂时隐藏金框与进化身材加成。
    /// </summary>
    private readonly HashSet<long> _pendingEvolveVisual = new();
    private readonly HashSet<long> _pendingEnterIds = new();
    private readonly HashSet<long> _pendingDrawIds = new();
    private readonly HashSet<long> _pendingBarrierVisual = new();
    private readonly Dictionary<long, Vector2> _handVisualPos = new();
    private readonly Dictionary<long, Vector2> _handTargetPos = new();

    private bool _handExpanded;
    private bool _externalAttackDrag;

    /// <summary>当前手牌区矩形（全局坐标），由 RebuildHand 更新。</summary>
    private Rect2 _handRect;

    /// <summary>
    /// 按下瞬间命中的那张手牌。
    ///
    /// 缩小态按下会立即展开并重建手牌，此时卡片控件全部换新、位置也变了。
    /// 在重建**之前**按旧布局算一遍，才能保证拖出来的是玩家真正按住的那张。
    /// </summary>
    private RuntimeEntity _pressedCard;

    /// <summary>缩小态下每张手牌的左边界，供按下时的命中判定。</summary>
    private readonly List<(Rect2 Rect, RuntimeEntity Card)> _handHitRects = new();

    /// <summary>
    /// 手牌展开/收起的过渡进度：0 = 常态（缩小），1 = 放大。
    ///
    /// 早先切换是瞬时的：RebuildHand 一重建，卡片直接从 88x116 跳到 138x182，
    /// 图标和位置「啪」地换掉，观感很硬。现在用一个缓动把两者插值出来，
    /// 逻辑等价于 CSS 的 transition。
    /// </summary>
    private float _handAnim;
    private bool _handAnimTarget;
    private RuntimeEntity _attacker;
    private bool _draggingPlay;
    private RuntimeEntity _draggingCard;

    private CardVisualWidget _dragGhost;
    private bool _dragFollow;
    private Vector2 _dragPos;
    private Vector2 _dragTarget;

    private ConstructedDeck _myDeck;
    private ConstructedDeck _foeDeck;

    public event Action OnExitToDecks;

    /// <summary>
    /// 三层输入门禁：
    /// 只有当存在【阻塞性动画】（进化/超进化）、或后端正在等待【Choose 选择】、或【对局已结束】时，才阻塞玩家状态操作。
    /// 普通非阻塞事件动画（入场、攻击、受伤、抽牌）播放期间返回 false，允许玩家连拍疾驰随从并立即操控攻击！
    /// </summary>
    public bool IsInputBlocked
        => _seq.HasBlocking
        || _ctrl?.IsReplayMode == true
        || _ctrl?.IsWaitingForInput == true
        || _ctrl?.IsFinished == true;

    private ReplayControlBar _replayBar;
    private DirectorControlBar _directorBar;
    private Control _godHandLayer;
    private bool _replayPlaying;
    private float _replaySpeed = 1.0f;
    private double _replayTimer;

    public void Boot(GameSessionStore store, ConstructedDeck mine, ConstructedDeck foe,
                     int firstPlayer = 0, OpponentAiMode aiMode = OpponentAiMode.OmegaFast)
    {
        _store = store;
        _myDeck = mine;
        _foeDeck = foe;
        _ctrl = new BattleSessionController(store, mine, foe, seed: 0,
                                            startInMulligan: true, firstPlayer: firstPlayer,
                                            aiMode: aiMode);
        BoardUnitWidget.CurrentController = _ctrl;

        _lastEventIdx = _ctrl.State.EventLog.Count;

        BuildUi();
        Rebuild();
        RefreshOverlays();
        _actionPanel?.RefreshLiveView();
    }

    /// <summary>导演模式启动：双边手操 + 上帝视角明牌 + 牌库置顶/调牌 + 无限撤销 + AI 建议 + 一键保存标准回放。</summary>
    public void BootDirector(GameSessionStore store, ConstructedDeck deck0, ConstructedDeck deck1, int firstPlayer = 0)
    {
        _store = store;
        _myDeck = deck0;
        _foeDeck = deck1;
        _ctrl = BattleSessionController.CreateDirector(store, deck0, deck1, firstPlayer);
        BoardUnitWidget.CurrentController = _ctrl;

        _lastEventIdx = _ctrl.State.EventLog.Count;

        BuildUi();
        BuildDirectorUi();
        Rebuild();
        RefreshOverlays();
        _actionPanel?.RefreshLiveView();
        SyncDirectorBar();
    }

    private void BuildDirectorUi()
    {
        _godHandLayer = new Control
        {
            MouseFilter = MouseFilterEnum.Ignore,
            ZIndex = 45,
        };
        _godHandLayer.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        AddChild(_godHandLayer);

        _directorBar = new DirectorControlBar();
        AddChild(_directorBar);
        _directorBar.SetAnchorsPreset(LayoutPreset.TopLeft);
        string n0 = _myDeck?.Name ?? "玩家 0";
        string n1 = _foeDeck?.Name ?? "玩家 1";
        _directorBar.Setup(n0, n1);
        _directorBar.LayoutAt(GetEffectiveViewportSize());

        _directorBar.OnStartMatch += () =>
        {
            _ctrl.DirectorStartMatch();
            SyncDirectorLeaders();
            Rebuild();
            RefreshOverlays();
        _actionPanel?.RefreshLiveView();
            SyncDirectorBar();
        };
        _directorBar.OnOpenDeckEditor += pid =>
        {
            var modal = new DirectorDeckModal();
            AddChild(modal);
            modal.Setup(_ctrl, pid, pid == 0 ? n0 : n1);
            modal.OnChanged += () =>
            {
                Rebuild();
                SyncDirectorBar();
            };
        };
        _directorBar.OnTogglePerspective += () =>
        {
            _ctrl.DirectorTogglePerspective();
            SyncDirectorLeaders();
            Rebuild();
            SyncDirectorBar();
        };
        _directorBar.OnUndo += () =>
        {
            if (_ctrl.DirectorUndo())
            {
                _lastEventIdx = _ctrl.State.EventLog.Count;
                _seq.Clear();
                SyncDirectorLeaders();
                Rebuild();
                RefreshOverlays();
        _actionPanel?.RefreshLiveView();
                SyncDirectorBar("↩ 已撤销上一步");
            }
            else
            {
                SyncDirectorBar("已回到开局，无可撤销步骤");
            }
        };
        _directorBar.OnAskAiHint += () =>
        {
            string hint = _ctrl.DirectorAskAiHint();
            SyncDirectorBar(hint);
        };
        _directorBar.OnSaveReplay += () =>
        {
            try
            {
                string path = _ctrl.SaveCurrentReplay(source: "director");
                _directorBar.SetSaveButtonText("✓ 已保存");
                SyncDirectorBar("💾 已保存导演回放：" + System.IO.Path.GetFileName(path));
            }
            catch (Exception ex)
            {
                SyncDirectorBar("保存失败：" + ex.Message);
            }
        };
        _directorBar.OnExit += () => OnExitToDecks?.Invoke();
    }

    private void SyncDirectorLeaders()
    {
        if (_ctrl == null || !_ctrl.IsDirectorMode) return;
        _allyLeader?.Setup(_ctrl, _ctrl.MyPlayerId, false);
        _foeLeader?.Setup(_ctrl, 1 - _ctrl.MyPlayerId, true);
    }

    private void SyncDirectorBar(string customHint = null)
    {
        if (_directorBar == null || !IsInstanceValid(_directorBar) || _ctrl == null) return;
        _directorBar.UpdateState(
            _ctrl.IsInMulligan,
            _ctrl.State?.ActivePlayer ?? 0,
            _ctrl.MyPlayerId,
            _myDeck?.Name ?? "玩家 0",
            _foeDeck?.Name ?? "玩家 1",
            _ctrl.Recorder.Steps.Count,
            customHint);
    }

    /// <summary>回放模式启动：复用完整战场与动画，底部挂接回放控制条，支持单步/暂停/明牌/随时接管。</summary>
    public void BootReplay(GameSessionStore store, BattleReplayFile replay)
    {
        _store = store;
        _ctrl = new BattleSessionController(store, replay, OpponentAiMode.OmegaSearch);
        _myDeck = _ctrl.ReplayPlayer.Deck0;
        _foeDeck = _ctrl.ReplayPlayer.Deck1;
        BoardUnitWidget.CurrentController = _ctrl;

        _lastEventIdx = _ctrl.State.EventLog.Count;
        _replayPlaying = false;
        _replaySpeed = 1.0f;
        _replayTimer = 0;

        BuildUi();
        BuildReplayUi(replay);
        Rebuild();
        RefreshOverlays();
        _actionPanel?.RefreshLiveView();
        SyncReplayBar();
    }

    private void BuildReplayUi(BattleReplayFile replay)
    {
        _godHandLayer = new Control
        {
            MouseFilter = MouseFilterEnum.Ignore,
            ZIndex = 45,
        };
        _godHandLayer.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        AddChild(_godHandLayer);

        _replayBar = new ReplayControlBar();
        AddChild(_replayBar);
        _replayBar.SetAnchorsPreset(LayoutPreset.TopLeft);
        _replayBar.Setup(replay.Player0Label, replay.Player1Label, _ctrl.ReplayPlayer.TotalLogicalSteps);

        _replayBar.OnTogglePlay += () =>
        {
            if (_ctrl?.ReplayPlayer == null) return;
            if (_ctrl.ReplayPlayer.IsAtEnd)
            {
                _ctrl.JumpReplayTo(0);
                _lastEventIdx = _ctrl.State.EventLog.Count;
                Rebuild();
            }
            _replayPlaying = !_replayPlaying;
            _replayTimer = 0;
            SyncReplayBar();
        };
        _replayBar.OnStepForward += () =>
        {
            _replayPlaying = false;
            ExecuteReplayStepForward();
        };
        _replayBar.OnStepBack += () =>
        {
            _replayPlaying = false;
            if (_ctrl.StepReplayBackward())
            {
                _lastEventIdx = _ctrl.State.EventLog.Count;
                Rebuild();
                SyncReplayBar();
            }
        };
        _replayBar.OnSeek += step =>
        {
            _replayPlaying = false;
            _ctrl.JumpReplayTo(step);
            _lastEventIdx = _ctrl.State.EventLog.Count;
            Rebuild();
            SyncReplayBar();
        };
        _replayBar.OnSpeedChanged += spd => _replaySpeed = spd;
        _replayBar.OnGodViewToggled += on =>
        {
            _ctrl.GodView = on;
            RebuildGodHand();
        };
        _replayBar.OnTakeOver += humanId => TakeOverReplay(humanId);
        _replayBar.OnExit += () => OnExitToDecks?.Invoke();
    }

    private void ExecuteReplayStepForward()
    {
        if (_ctrl?.ReplayPlayer == null || _ctrl.ReplayPlayer.IsAtEnd)
        {
            _replayPlaying = false;
            SyncReplayBar();
            return;
        }
        _ctrl.StepReplayForward();
        Rebuild();
        SyncReplayBar();
    }

    private void SyncReplayBar()
    {
        if (_replayBar == null || !IsInstanceValid(_replayBar) || _ctrl?.ReplayPlayer == null) return;
        _replayBar.UpdateState(
            _ctrl.ReplayPlayer.CurrentLogicalStep,
            _ctrl.ReplayPlayer.TotalLogicalSteps,
            _replayPlaying,
            _ctrl.ReplayPlayer.LastSummary);
    }

    private void TakeOverReplay(int humanPlayerId)
    {
        _replayPlaying = false;
        _ctrl.TakeOverFromReplay(humanPlayerId, OpponentAiMode.OmegaSearch);
        if (_replayBar != null && IsInstanceValid(_replayBar))
        {
            _replayBar.QueueFree();
            _replayBar = null;
        }
        if (_godHandLayer != null && IsInstanceValid(_godHandLayer))
        {
            _godHandLayer.QueueFree();
            _godHandLayer = null;
        }
        int myId = _ctrl.MyPlayerId;
        int foeId = 1 - myId;
        _allyLeader?.Setup(_ctrl, myId, false);
        _foeLeader?.Setup(_ctrl, foeId, true);
        _lastEventIdx = _ctrl.State.EventLog.Count;
        Rebuild();
        RefreshOverlays();
        _actionPanel?.RefreshLiveView();
    }

    private void RebuildGodHand()
    {
        if (_godHandLayer == null || !IsInstanceValid(_godHandLayer)) return;
        foreach (var ch in _godHandLayer.GetChildren()) ch.QueueFree();
        if (_ctrl == null || !_ctrl.GodView) return;

        int oppId = 1 - _ctrl.MyPlayerId;
        var hand = _ctrl.Hand(oppId);
        if (hand.Count == 0) return;

        var vp = Size.X > 0 ? Size : GetViewportRect().Size;
        float cardW = 66f, cardH = 88f, gap = 6f;
        float totalW = hand.Count * cardW + Math.Max(0, hand.Count - 1) * gap;
        float startX = Mathf.Max(12f, (vp.X - totalW) * 0.5f);
        float y = 86f;

        for (int i = 0; i < hand.Count; i++)
        {
            var e = hand[i];
            var w = new CardVisualWidget();
            _godHandLayer.AddChild(w);
            w.Rebind(e.Def, e, _store.CardPrinter);
            w.CustomMinimumSize = new Vector2(cardW, cardH);
            w.Size = new Vector2(cardW, cardH);
            w.Position = new Vector2(startX + i * (cardW + gap), y);
            w.MouseFilter = MouseFilterEnum.Stop;
            w.GuiInput += ev =>
            {
                if (ev is InputEventMouseButton mb && mb.Pressed && mb.ButtonIndex == MouseButton.Left)
                    _actionPanel?.ShowForEntity(e);
            };
        }
    }

    /// <summary>
    /// 客机模式启动：本地 State 只作只读镜像，所有操作上行给权威端。
    ///
    /// 与 Boot 的区别：不跑本地 AI、不做本地换牌 —— 权威端说了算；
    /// 快照到达时把状态铺进镜像再重绘，而不是本地结算。
    /// </summary>
    public void BootRemote(GameSessionStore store, ConstructedDeck mine, ConstructedDeck foe,
                           ShadowverseFan.Ui.Net.RemoteBattleClient client, int firstPlayer = 0)
    {
        _store = store;
        _myDeck = mine;
        _foeDeck = foe;
        _remoteClient = client;

        // firstPlayer 是本地视角（0=我方先手，1=敌方先手）；权威端下发的
        // ResolvedFirstPlayer 用服务端座位号，客机换算由调用方负责，这里原样传入。
        _ctrl = new BattleSessionController(store, mine, foe, seed: 0,
                                            startInMulligan: false, firstPlayer: firstPlayer);
        _ctrl.IsPvpMatch = true;
        _ctrl.RemoteClient = client;
        BoardUnitWidget.CurrentController = _ctrl;

        // 193 号文档 BUG1 清单 3：清空本地假开局的残留事件，游标归零。
        //
        // 早先这里把游标设成 Count，而 ApplyRemoteSnapshot 收到首包时又
        // Clear 了 EventLog —— 两边一对冲，游标指向了不存在的位置，
        // 攻击时的陈年 OnDamaged 事件会诈尸重放，血量凭空 +1。
        // 现在统一在开局清空，快照侧不再 Clear。
        _ctrl.State.EventLog.Clear();
        _ctrl.State.BattleLogs.Clear();
        _lastEventIdx = 0;

        BuildUi();
        Rebuild();
        RefreshOverlays();
        _actionPanel?.RefreshLiveView();

        if (_remoteClient != null)
        {
            _remoteClient.SnapshotReceived += OnRemoteSnapshot;
            if (_pending != null)
                _pending.RemoteSubmit = (cid, sel) => RemoteSubmitChoice(cid, sel);
            _remoteClient.Failed += msg =>
            {
                System.Console.WriteLine("[联机] " + msg);
                CallDeferred(MethodName.ShowDisconnectNotification, msg);
            };

            // 关键：消费在 CallDeferred 切场景期间**已经到达**的首包快照
            // （179 号文档 D2）。
            //
            // 房主点「开始对战」时先发 START| 再发 Attach() 触发的首包 SNAP|，
            // 局域网或本机双开下两包会在同一毫秒到达客机后台接收线程。
            // 客机收到 START| 后走 CallDeferred 等主线程下一帧才切场景，
            // 而 SNAP| 已经先一步被 RemoteBattleClient.Latest 接住并触发了
            // SnapshotReceived —— 那时本方法还没执行、还没订阅。
            // 结果客机只能干瞪着本地随机生成的假牌面，直到有人操作触发第二包。
            // 订阅之后立刻补读一次 Latest，把这个窗口补上。
            if (_remoteClient.Latest != null)
                OnRemoteSnapshot(_remoteClient.Latest);
        }
    }

    /// <summary>房主端权威服务（客机模式为 null）。</summary>
    private ShadowverseFan.KernelV3.Net.AuthoritativeMatchHost _authHost;

    /// <summary>
    /// 房主模式启动：本地就是权威对局，客机通过快照跟随。
    ///
    /// 与 Boot 的差别：跳过单人换牌遮罩、挂接权威服务端、
    /// 并在每次 Rebuild 后向客机推送脱敏快照。
    /// </summary>
    public void BootHost(GameSessionStore store, ConstructedDeck mine, ConstructedDeck foe,
                         ShadowverseFan.KernelV3.Net.AuthoritativeMatchHost host,
                         int firstPlayer = 0)
    {
        _authHost = host;
        // 房主就是权威端 player0：ResolvedFirstPlayer 直接用服务端编号。
        Boot(store, mine, foe, firstPlayer);
        if (_ctrl != null) _ctrl.IsPvpMatch = true;

        // 联机不做本地换牌遮罩：双方直接进第 1 回合。
        if (_ctrl.IsInMulligan)
            _ctrl.ConfirmPlayerMulligan(Array.Empty<RuntimeEntity>());

        _authHost?.Attach(_ctrl.State, _ctrl.Runner);
        if (_authHost != null)
        {
            _authHost.ClientDisconnected += pid => CallDeferred(MethodName.ShowDisconnectNotification, "客机已断开连接");
        }
        Rebuild();
    }

    private void ShowDisconnectNotification(string message)
    {
        if (IsInstanceValid(_result)) return;
        var panel = new PanelContainer();
        _overlayLayer.AddChild(panel);
        SvWbTheme.KeepCentered(this, panel, new Vector2(460, 200));
        panel.AddThemeStyleboxOverride("panel", SvWbTheme.MakePanelBox(
            new Color(0.12f, 0.04f, 0.05f, 0.96f), new Color("DC2626"), 14, 2, 20));

        var v = new VBoxContainer();
        v.AddThemeConstantOverride("separation", 14);
        v.Alignment = BoxContainer.AlignmentMode.Center;
        panel.AddChild(v);

        var title = new Label { Text = "⚠ 联机对局中断", HorizontalAlignment = HorizontalAlignment.Center };
        title.AddThemeFontSizeOverride("font_size", 20);
        title.AddThemeColorOverride("font_color", new Color("DC2626"));
        v.AddChild(title);

        var note = new Label { Text = message ?? "网络连接已中断", HorizontalAlignment = HorizontalAlignment.Center };
        note.AddThemeFontSizeOverride("font_size", 14);
        note.AddThemeColorOverride("font_color", SvWbTheme.TextSecondary);
        v.AddChild(note);

        var backBtn = new Button { Text = "← 返回牌组与大厅", CustomMinimumSize = new Vector2(180, 40) };
        SvWbTheme.StyleButton(backBtn, isPrimary: true, customAccent: new Color("DC2626"));
        backBtn.Pressed += () => OnExitToDecks?.Invoke();
        v.AddChild(backBtn);
    }

    private ShadowverseFan.Ui.Net.RemoteBattleClient _remoteClient;

    public override void _ExitTree()
    {
        if (_remoteClient != null)
        {
            _remoteClient.SnapshotReceived -= OnRemoteSnapshot;
        }
    }

    // ---------------------------------------------------------------- 远程模式输入路由

    /// <summary>客机模式下所有操作都必须上行给权威端，绝不在本地结算。</summary>
    private bool IsRemote => _remoteClient != null;

    private void RemotePlayCard(int entityId) { if (_remoteClient != null) _ = _remoteClient.PlayCard(entityId); }
    private void RemoteAttack(int attackerId, int targetId) { if (_remoteClient != null) _ = _remoteClient.Attack(attackerId, targetId); }
    private void RemoteEvolve(int entityId, bool super) { if (_remoteClient != null) _ = _remoteClient.Evolve(entityId, super); }
    private void RemoteEngage(int entityId) { if (_remoteClient != null) _ = _remoteClient.EngageAmulet(entityId); }
    private void RemoteEndTurn() { if (_remoteClient != null) _ = _remoteClient.EndTurn(); }
    private void RemoteSubmitChoice(int choiceId, int[] selected) { if (_remoteClient != null) _ = _remoteClient.SubmitChoice(choiceId, selected); }

    /// <summary>最近一帧远端快照。网络线程只写它，主线程取走消费。</summary>
    /// <summary>
    /// 后台接收线程投递过来的快照队列。
    ///
    /// 194 号文档 缺陷 2：早先只用一个字段 `_latestRemoteSnap` 暂存，
    /// 而每收到一包都会 CallDeferred 排一次「应用快照」。
    /// 一帧内到达两包时：后一包把前一包覆盖掉，
    /// 但主线程仍会按排队的次数执行两遍 —— 于是**同一包被应用两次**。
    ///
    /// 快照里的面板状态是幂等覆盖（应用两遍还是那点血），
    /// 但 NewEvents 是 `State.EventLog.Add` 追加的！
    /// 同一包应用两遍 = OnDamaged(1) 变成两条 = 前端 _pendingLifeDelta 记两笔 +1
    /// = 被攻击随从在挨打前的 0.34 秒里血量凭空 +1（攻方攻击力越大加得越多）。
    /// 改用线程安全队列后，一包只入队一次、只出队一次。
    /// </summary>
    private readonly System.Collections.Concurrent.ConcurrentQueue<ShadowverseFan.KernelV3.Net.NetStateSnapshot> _remoteSnapQueue = new();

    private void OnRemoteSnapshot(ShadowverseFan.KernelV3.Net.NetStateSnapshot snap)
    {
        // ReceiveLoop 跑在 Task.Run 的后台线程。直接在这里动 Godot 场景树
        // （Rebuild 会增删控件）属于跨线程操作，轻则闪烁重则崩溃。
        // 只入队，切回主线程再应用。
        if (snap == null) return;
        _remoteSnapQueue.Enqueue(snap);
        CallDeferred(MethodName.ApplyRemoteSnapshotOnMainThread);
    }

    private void ApplyRemoteSnapshotOnMainThread()
    {
        if (_ctrl == null) return;
        if (_ctrl.IsReplayMode) return;

        // 把这一帧积压的所有快照按到达顺序全部应用，再统一重绘一次。
        // 早先「只取最后一包」会丢单，而「按次数重复取同一包」会重复应用 ——
        // 队列两者都根治了。
        bool appliedAny = false;
        while (_remoteSnapQueue.TryDequeue(out var snap))
        {
            if (snap == null) continue;
            _ctrl.ApplyRemoteSnapshot(snap);
            appliedAny = true;
        }
        if (!appliedAny) return;

        Rebuild();
        RefreshOverlays();
        _actionPanel?.RefreshLiveView();
    }

    private void RefreshOverlays()
    {
        if (_ctrl == null) return;
        if (_ctrl.IsReplayMode) return;

        // ① 换牌阶段（导演模式不弹遮罩，直接用顶部导演栏的「调牌库」定制起手并点「开始第 1 回合」）
        if (_ctrl.IsInMulligan && !_ctrl.IsDirectorMode)
        {
            if (_mulligan == null || !IsInstanceValid(_mulligan))
            {
                _mulligan = new MulliganOverlay();
                AddChild(_mulligan);
                _mulligan.Setup(_ctrl);
                _mulligan.OnMulliganConfirmed += () => { _mulligan = null; Rebuild(); };
            }
            return;
        }
        else if (_mulligan != null && IsInstanceValid(_mulligan))
        {
            _mulligan.QueueFree();
            _mulligan = null;
        }

        // ② 终局：必须等待前置动画（如最后一击、超进化击飞、主战者掉血飘字）全部播完才弹出结算窗
        if (_ctrl.IsFinished)
        {
            if (_seq.Busy) return;

            if (_result == null || !IsInstanceValid(_result))
            {
                int winner = _ctrl.Winner;
                bool victory = winner == _ctrl.MyPlayerId;
                bool isNet = IsRemote || _authHost != null;
                _result = new MatchResultOverlay();
                AddChild(_result);
                _result.Setup(victory, _ctrl.State.PlayerTurnNumber(_ctrl.State.ActivePlayer), isNet);
                if (isNet)
                {
                    _result.OnRematch += () => OnExitToDecks?.Invoke();
                    _result.OnBackToDecks += () => OnExitToDecks?.Invoke();
                }
                else
                {
                    _result.OnRematch += () => RestartMatch();
                    _result.OnSaveReplay += cb =>
                    {
                        try
                        {
                            string path = _ctrl.SaveCurrentReplay();
                            cb?.Invoke("✓ 已保存");
                            System.Console.WriteLine("[Replay] 已保存回放：" + path);
                        }
                        catch (Exception ex)
                        {
                            cb?.Invoke("保存失败");
                            System.Console.WriteLine("[Replay] 保存失败：" + ex.Message);
                        }
                    };
                    _result.OnBackToDecks += () => OnExitToDecks?.Invoke();
                } 
            }
            return;
        }

        // ③ VM 挂起（Choose 目标/模式/发现）：
        // 铁律：打出需要 Choose 的卡片或触发 Choose 时，玩家输入已被 IsInputBlocked 锁定，
        // 但必须等此前的动画队列（_seq.Busy）全部播放完毕后，才展示选择界面与金色候选高亮！
        if (_pending == null || !IsInstanceValid(_pending))
        {
            _pending = new PendingChoiceOverlay();
            AddChild(_pending);
            _pending.Setup(_ctrl);
            _pending.OnChoiceSubmitted += Rebuild;
        }

        if (_ctrl.IsWaitingForInput && _seq.Busy)
        {
            _pending.Visible = false;
            return;
        }

        _pending.RefreshState();
    }

    private void BuildUi()
    {
        SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        Resized += LayoutBattlefield;

        _field = new BattlefieldCanvas { Controller = _ctrl };
        _field.OnCrestClicked += e => _actionPanel.ShowForEntity(e);
        AddChild(_field);

        _foeLeader = new LeaderMedallionWidget();
        _foeLeader.Setup(_ctrl, 1, true);
        _foeLeader.OnLeaderClicked += () =>
        {
            var ldr = _ctrl.Leader(1);
            if (!_seq.Busy && _pending != null && IsInstanceValid(_pending)
                && _pending.TryPickBoardOrHandEntity(ldr.EntityId)) return;
            _actionPanel.ShowForEntity(ldr);
        };
        AddChild(_foeLeader);

        _allyLeader = new LeaderMedallionWidget();
        _allyLeader.Setup(_ctrl, 0, false);
        _allyLeader.OnLeaderClicked += () =>
        {
            var ldr = _ctrl.Leader(0);
            if (!_seq.Busy && _pending != null && IsInstanceValid(_pending)
                && _pending.TryPickBoardOrHandEntity(ldr.EntityId)) return;
            _actionPanel.ShowForEntity(ldr);
        };

        // 已移除「选中随从时点进化点直接进化」：防止误触，进化统一通过操作面板按钮触发。
        // 敌方主战者的进化球**不接线**（179 号文档 D3）：
        // 它属于对手，点它不该让我方随从进化。
        // 早先这里也绑了 TryEvolve，点敌方 EP/SEP 球会触发我方进化。
        AddChild(_allyLeader);

        _rightCol = new RightCommandColumnWidget();
        _rightCol.Setup(_ctrl);
        _rightCol.OnEndTurnClicked += () =>
        {
            if (IsInputBlocked) return;
            if (IsRemote) { RemoteEndTurn(); return; }
            _ctrl.EndTurn();
            if (_ctrl.IsDirectorMode) SyncDirectorLeaders();
            Rebuild();
        };
        _rightCol.OnExtraPpClicked += () =>
        {
            if (IsInputBlocked) return;
            if (IsRemote) { _ = _remoteClient.UseExtraPp(); return; }
            _ctrl.TryUseExtraPp();
            Rebuild();
        };
        AddChild(_rightCol);

        _boardFoe = new VBoxContainer { MouseFilter = MouseFilterEnum.Pass };
        AddChild(_boardFoe);

        _boardAlly = new VBoxContainer { MouseFilter = MouseFilterEnum.Pass };
        AddChild(_boardAlly);

        _handLayer = new Control { MouseFilter = MouseFilterEnum.Pass };
        AddChild(_handLayer);

        _overlayLayer = new Control { MouseFilter = MouseFilterEnum.Ignore };
        _overlayLayer.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        AddChild(_overlayLayer);

        _toastStack = new AbilityActivationToastStack();
        _toastStack.Setup(_ctrl);
        AddChild(_toastStack);

        _vfx = new BattleVfxDirector();
        AddChild(_vfx);

        _actionPanel = new TopLeftCardActionPanel();
        // 左上角面板的进化/超进化/启动/融合按钮同样受阻塞门禁约束。
        _actionPanel.IsInputBlocked = () => IsInputBlocked;
        _actionPanel.Setup(_ctrl);
        _actionPanel.OnEntityChanged += _ => Rebuild();
        _actionPanel.OnSelectionChanged += SyncBoardSelection;
        AddChild(_actionPanel);

        _pageBtn = new Button { Text = "", Position = new Vector2(52, 312) };
        _pageBtn.CustomMinimumSize = new Vector2(52, 52);
        _pageBtn.Size = new Vector2(52, 52);
        SvWbTheme.StyleButton(_pageBtn);
        _pageBtn.Pressed += OpenInfoModal;
        _pageBtn.Draw += () => DrawPageIcon(_pageBtn);
        AddChild(_pageBtn);

        _menuBtn = new Button { Text = "", Position = new Vector2(52, 24) };
        _menuBtn.CustomMinimumSize = new Vector2(52, 52);
        _menuBtn.Size = new Vector2(52, 52);
        SvWbTheme.StyleButton(_menuBtn);
        _menuBtn.Pressed += () => OnExitToDecks?.Invoke();
        _menuBtn.Draw += () => DrawMenuIcon(_menuBtn);
        AddChild(_menuBtn);

        // 手牌收起与弹窗消隐统一由 _Input 判定。
        // 这里原本还绑了一句 _actionPanel.HidePanel()，会和 OnCrestClicked 抢时序：
        // 点非空纹章槽时先被它关掉面板，纹章详情就再也打不开。
        _field.GuiInput += (InputEvent e) =>
        {
            if (e is InputEventMouseButton mb && mb.Pressed && mb.ButtonIndex == MouseButton.Left)
            {
                // 只吞掉战场空白处的点击，不做任何面板操作。
            }
        };

        LayoutBattlefield();
        CallDeferred(nameof(LayoutBattlefield));
    }

    public override void _Process(double delta)
    {
        float dt = (float)delta;

        // 房主端：主线程单线程出队执行客机网络指令，有指令被处理时只重绘本地画面、不再重入触发快照（177 号文档 一.1）
        if (_authHost != null && _authHost.PumpActionsOnMainThread())
            Rebuild(broadcastToGuest: false);

        if (_draggingPlay && _draggingCard != null)
        {
            var mp = GetGlobalMousePosition();
            _dragTarget = mp;
            _field.IsDraggingPlayCard = mp.Y < PlayLineY;
            _field.QueueRedraw();
        }

        // 0. 手牌展开/收起的过渡：每帧逼近目标，变化时重排手牌。
        //    这就是 CSS transition 的等价物 —— 开关只是一个目标值，
        //    真正的尺寸/位置由 _handAnim 连续插出来。
        {
            float target = _handExpanded ? 1f : 0f;
            if (Mathf.Abs(_handAnim - target) > 0.001f)
            {
                float speed = 6.5f;          // 约 0.15 秒走完
                _handAnim = Mathf.MoveToward(_handAnim, target, speed * dt);
                // 过渡期间只做纯几何重排：这里每帧调 RebuildHand 会把
                // 全部手牌控件销毁重建，0.15 秒内造出上百个对象。
                LayoutHandWidgetsOnly();
            }
            else if (_handAnim != target)
            {
                _handAnim = target;
                LayoutHandWidgetsOnly();
            }
        }

        // 1. 第一层（无条件动画）：手牌拖拽跟随 + 手牌平滑让位 + 棋子瞄准浮动与轨道推进
        StepDragFollow(dt);
        StepHandSmoothLayout(dt);
        _anims.Step(dt);
        ApplyMotionsToWidgets();

        // 2. 第二/三层（事件动画队列）：FIFO 推进
        bool wasBusy = _seq.Busy;
        if (_seq.Step(dt))
        {
            _boardAlly?.QueueRedraw();
            _boardFoe?.QueueRedraw();
            foreach (var p in _dyingProxies.Values)
                if (IsInstanceValid(p)) p.QueueRedraw();
        }

        // 当队列刚好从 Busy 变为 Idle 时：立刻唤醒等待中的 Choose 弹窗、候选高亮或终局结算窗！
        if (_seq.Busy)
        {
            _seqBusyElapsed += delta;
            if (_seqBusyElapsed >= 8.0)
            {
                BattleSessionController.LogAiDiag($"动画队列持续 Busy 超过 8.0s（Pending={_seq.PendingCount}），强制清空防界面假死");
                _seq.Clear();
                _seqBusyElapsed = 0;
                _pendingDrawIds.Clear();
                _hiddenAttackingIds.Clear();
                Rebuild();
            }
        }
        else
        {
            _seqBusyElapsed = 0;
        }

        if (wasBusy && !_seq.Busy)
        {
            if (_pendingDrawIds.Count > 0)
            {
                _pendingDrawIds.Clear();
                RebuildHand();
            }
            ApplyChoiceHighlightToLeaders();
            ApplyChoiceHighlightToBoards();
            RefreshOverlays();
        _actionPanel?.RefreshLiveView();
        }

        if (_ctrl != null && _ctrl.IsReplayMode)
        {
            if (_replayPlaying && !_seq.Busy)
            {
                _replayTimer += delta * _replaySpeed;
                if (_replayTimer >= 0.75)
                {
                    _replayTimer = 0;
                    ExecuteReplayStepForward();
                }
            }
        }
        else
        {
            StepOpponentIfNeeded(delta);
        }
        UpdateAimLine();
    }

    /// <summary>出牌判定线：距窗口底部恒定 220px，随视口高度走。</summary>
    private float PlayLineY
    {
        get
        {
            var vp = Size;
            if (vp.Y <= 0f) vp = GetViewportRect().Size;
            return BattleSessionController.HandZoneTopYFor(vp.Y);
        }
    }

    private void UpdateAimLine()
    {
        if (_field == null || _ctrl == null) return;

        // 客机模式下 Runner.PendingChoice 恒为 null —— 必须走 EffectivePendingChoice。
        var p = _ctrl?.EffectivePendingChoice;
        bool aiming = !_seq.Busy
                      && p != null
                      && p.Kind == ChoiceKind.SelectTarget
                      && p.PlayerId == _ctrl.MyPlayerId
                      && _pending != null && IsInstanceValid(_pending);

        if (_field.IsAiming != aiming || aiming)
        {
            _field.IsAiming = aiming;
            if (aiming) _field.AimTarget = GetGlobalMousePosition();
            _field.QueueRedraw();
        }
    }

    private void StepOpponentIfNeeded(double delta)
    {
        // 联机模式下绝不跑本地 AI：
        // 房主的 _remoteClient 为 null，回合切到客机时这段会把客机当 AI 操作，
        // 替对手乱出牌；客机自己也不该有任何本地推进。
        if (IsRemote || _authHost != null) return;
        StepOpponentIfNeededCore(delta);
    }

    private void StepOpponentIfNeededCore(double delta)
    {
        if (_ctrl == null || _ctrl.IsFinished || _ctrl.IsReplayMode) { _aiThinkTask = null; _aiThinkElapsed = 0; return; }
        if (_ctrl.IsInMulligan) return;

        try
        {
            // 若出现孤儿挂起（IsWaitingForInput=true 但 PendingChoice=null），立即强恢复防死锁
            if (_ctrl.IsOrphanWaitingInput)
            {
                _aiThinkTask = null;
                _aiThinkElapsed = 0;
                _ctrl.ForceRecoverAiPendingDeadlock();
                Rebuild();
                return;
            }

            // 若当前挂起选择属于 AI（而非玩家），立刻消解，绝不让 IsWaitingForInput 把对局永久锁死！
            if (_ctrl.IsAiPendingChoice)
            {
                _aiThinkTask = null;
                _aiThinkElapsed = 0;
                int cid = _ctrl.Runner.PendingChoice?.ChoiceId ?? -1;
                if (cid == _aiPendingStuckChoiceId)
                    _aiPendingStuckFrames++;
                else
                {
                    _aiPendingStuckChoiceId = cid;
                    _aiPendingStuckFrames = 0;
                }
                if (_aiPendingStuckFrames >= 2)
                {
                    _ctrl.ForceRecoverAiPendingDeadlock();
                    _aiPendingStuckFrames = 0;
                    _aiPendingStuckChoiceId = -1;
                }
                else
                {
                    _ctrl.ResolveAiPendingIfAny();
                }
                Rebuild();
                return;
            }
            _aiPendingStuckChoiceId = -1;
            _aiPendingStuckFrames = 0;

            if (_ctrl.IsMyTurn || _ctrl.IsWaitingForInput) { _aiTimer = 0; _aiThinkTask = null; _aiThinkElapsed = 0; return; }

            // 后台线程正在为 AI 思考时，主线程直接返回保持 60 FPS 丝滑渲染；
            // 后台仅使用主线程克隆的私有快照，因此即使触发 5.0s 硬上限兜底也不会与活状态产生任何数据竞争！
            if (_aiThinkTask != null)
            {
                if (!_aiThinkTask.IsCompleted)
                {
                    _aiThinkElapsed += delta;
                    if (_aiThinkElapsed >= 5.0)
                    {
                        BattleSessionController.LogAiDiag("后台思考超过 5.0s，触发超时熔断并执行兜底动作");
                        _aiThinkTask = null;
                        _aiThinkElapsed = 0;
                        _ctrl.StepOpponentTurn(skipOmegaSearch: true);
                        Rebuild();
                    }
                    return;
                }
                var res = _aiThinkTask.IsCompletedSuccessfully ? _aiThinkTask.Result : (null, -1, true, -1, -1);
                _aiThinkTask = null;
                _aiThinkElapsed = 0;
                _ctrl.CommitOpponentAction(res.Pool, res.Idx, res.Fallback, res.SnapTurn, res.SnapEvents);
                Rebuild();
                return;
            }

            // 对手回合等待当前动画段播完再走下一步，防止动作堆叠
            if (_seq.Busy) return;

            _aiTimer += delta;
            if (_aiTimer < 0.35) return;
            _aiTimer = 0;
            _aiThinkElapsed = 0;

            var ctrlRef = _ctrl;
            var snap = ctrlRef.PrepareOpponentThinkSnapshot();
            if (snap == null)
            {
                // 仅剩 0~1 个合法动作、无 Omega 权重或非搜索模式：主线程直接瞬间执行，零线程开销
                ctrlRef.StepOpponentTurn(skipOmegaSearch: true);
                Rebuild();
                return;
            }
            _aiThinkTask = System.Threading.Tasks.Task.Run(() => ctrlRef.ThinkOpponentAction(snap));
        }
        catch (Exception ex)
        {
            BattleSessionController.LogAiDiag("StepOpponentIfNeededCore 异常，强制回退兜底：" + ex);
            _aiThinkTask = null;
            _aiThinkElapsed = 0;
            try
            {
                _ctrl.StepOpponentTurn(skipOmegaSearch: true);
                Rebuild();
            }
            catch (Exception ex2)
            {
                BattleSessionController.LogAiDiag("兜底回退仍异常：" + ex2.Message);
            }
        }
    }

    // ---------------------------------------------------------------- 重建与坐标计算

    public void Rebuild() => Rebuild(true);

    public void Rebuild(bool broadcastToGuest)
    {
        LayoutBattlefield();
        ConsumeNewEventsToVfx();
        RebuildBoards();
        RebuildHand();
        RebuildGodHand();
        ApplyChoiceHighlightToLeaders();
        ApplyChoiceHighlightToBoards();

        _allyLeader.QueueRedraw();
        _foeLeader.QueueRedraw();
        if (_ctrl.IsDirectorMode) SyncDirectorBar();
        _rightCol.QueueRedraw();
        _field.QueueRedraw();

        RefreshOverlays();
        _actionPanel?.RefreshLiveView();

        // 房主每次状态变化后把脱敏快照推给客机。
        // 当由客机指令出队驱动刷新时，避免重入再次广播。
        if (broadcastToGuest) _authHost?.BroadcastSnapshot();
    }

    private void ApplyChoiceHighlightToLeaders()
    {
        var p = _ctrl?.EffectivePendingChoice;
        bool choosing = !_seq.Busy
                        && p != null
                        && p.Kind == ChoiceKind.SelectTarget
                        && p.PlayerId == _ctrl.MyPlayerId;

        ApplyLeader(_allyLeader, _ctrl.Leader(_ctrl.MyPlayerId), choosing, p);
        ApplyLeader(_foeLeader, _ctrl.Leader(1 - _ctrl.MyPlayerId), choosing, p);

        static void ApplyLeader(LeaderMedallionWidget w, RuntimeEntity e,
                                bool choosing, PendingChoice p)
        {
            if (w == null || e == null) return;
            if (!choosing) { w.SetChoiceState(false, false); return; }
            bool isCand = p.Candidates.Contains(e.EntityId);
            w.SetChoiceState(isCand, !isCand);
        }
    }

    private void ApplyChoiceHighlightToBoards()
    {
        var p = _ctrl?.EffectivePendingChoice;
        bool choosing = !_seq.Busy
                        && p != null
                        && p.Kind == ChoiceKind.SelectTarget
                        && p.PlayerId == _ctrl.MyPlayerId;

        foreach (var w in BoardUnitsOf(_boardAlly).Concat(BoardUnitsOf(_boardFoe)))
        {
            if (w.Entity == null) continue;
            if (!choosing) { w.SetChoiceState(false, false); continue; }
            bool isCand = p.Candidates.Contains(w.Entity.EntityId);
            w.SetChoiceState(isCand, !isCand);
        }

        // 手牌高亮：融合模式下高亮可选材料，选牌模式下高亮目标候选（178 号文档 3.1）
        var hand = _ctrl.Hand(_ctrl.MyPlayerId);
        if (_ctrl.IsInFuseMode)
        {
            for (int i = 0; i < _handWidgets.Count && i < hand.Count; i++)
            {
                var card = hand[i];
                bool valid = _ctrl.CanUseAsFuseMaterial(card);
                bool picked = _ctrl.SelectedFuseMaterials.Any(m => m.EntityId == card.EntityId);
                _handWidgets[i].SetCandidate(valid, picked);
            }
        }
        else
        {
            for (int i = 0; i < _handWidgets.Count && i < hand.Count; i++)
            {
                var wd = _handWidgets[i];
                if (!IsInstanceValid(wd)) continue;
                if (!choosing) { wd.SetCandidate(false); continue; }
                int eid = hand[i].EntityId;
                bool cand = p.Candidates.Contains(eid);
                wd.SetCandidate(cand, false);
            }
        }

        // 候选里包含手牌时自动展开手牌托盘：
        // 折叠态下第一次点击会被 _Input 的「展开手牌」分支吞掉，
        // 玩家必须连点两次才选得上（174 号文档 4.2）。
        if (choosing)
        {
            bool anyHandCand = p.Candidates.Any(id => hand.Any(h => h.EntityId == id));
            if (anyHandCand && !_handExpanded)
            {
                _handExpanded = true;
                RebuildHand();
            }
        }
    }

    /// <summary>
    /// 确定性计算某玩家场上第 index/count 颗棋子的左上角全局坐标。
    /// 不依赖 HBoxContainer 的异步延迟排版，哪怕在第 0 帧也能算准每个随从的精确坐标！
    /// </summary>
    private Vector2 ComputeSlotTopLeft(int playerId, int index, int count)
    {
        var vp = GetEffectiveViewportSize();
        float sx = vp.X / DesignW;
        float sy = vp.Y / DesignH;
        Vector2 arena = new(BattlefieldCanvas.ArenaCenter.X * sx,
                            BattlefieldCanvas.ArenaCenter.Y * sy);

        const float sep = 14f;
        float totalW = count <= 0 ? BoardUnitWidget.UnitW
                     : count * BoardUnitWidget.UnitW + (count - 1) * sep;
        float startX = arena.X - totalW * 0.5f;

        float halfUnit = BoardUnitWidget.UnitH * 0.5f;
        // 与 LayoutBattlefield 共用常量，绝不再各写一个数字。
        float rowY = playerId == 1
            ? arena.Y - FoeRowGap * sy - halfUnit
            : arena.Y + AllyRowGap * sy - halfUnit;

        return new Vector2(startX + index * (BoardUnitWidget.UnitW + sep), rowY);
    }

    private void RebuildBoards()
    {
        foreach (var c in _boardAlly.GetChildren()) c.QueueFree();
        foreach (var c in _boardFoe.GetChildren()) c.QueueFree();

        AddBoardRow(_boardFoe, 1 - _ctrl.MyPlayerId);
        AddBoardRow(_boardAlly, _ctrl.MyPlayerId);
        ApplyMotionsToWidgets();
    }

    private void AddBoardRow(VBoxContainer host, int playerId)
    {
        var row = new HBoxContainer
        {
            Alignment = BoxContainer.AlignmentMode.Center,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
        };
        row.AddThemeConstantOverride("separation", 14);
        host.AddChild(row);

        var boardList = _ctrl.Board(playerId).Take(5).ToList();
        int count = boardList.Count;

        for (int i = 0; i < count; i++)
        {
            var e = boardList[i];
            _lastBoardEntities[e.EntityId] = e;

            Vector2 topLeft = ComputeSlotTopLeft(playerId, i, count);

            // 取「上一帧的真实视觉位置」：旧槽位 + 尚未走完的 LayoutOffset。
            //
            // 只比 _unitTops 是不够的 —— 连续两次 Rebuild 之间，上一轮
            // PlayLayoutReflow 可能才走到一半，此时旧槽位已经写成新值了，
            // 再按它判断就会把「还在滑动的随从」当成没动过，位移直接吞掉。
            Vector2 prevVisualTop = _unitTops.TryGetValue(e.EntityId, out var oldSlotTop)
                ? oldSlotTop + _anims.MotionOf(e.EntityId).LayoutOffset
                : topLeft;

            bool movedSlot = _unitTops.ContainsKey(e.EntityId)
                             && prevVisualTop.DistanceTo(topLeft) > 1f;

            _unitTops[e.EntityId] = topLeft;
            _unitCenters[e.EntityId] = topLeft + new Vector2(BoardUnitWidget.UnitW * 0.5f,
                                                             BoardUnitWidget.UnitH * 0.5f);

            var w = new BoardUnitWidget();
            w.BindDirector(_anims);
            int oppId = 1 - playerId;
            bool isActiveSide = _ctrl?.State != null && playerId == _ctrl.State.ActivePlayer;
            bool canAtkFace = isActiveSide && _ctrl?.Runner?.Combat != null
                              && _ctrl.State.Players[oppId].Leader != null
                              && _ctrl.Runner.Combat.CanAttackIgnoringWard(e, _ctrl.State.Players[oppId].Leader);
            bool canAtkFollower = isActiveSide && !canAtkFace && _ctrl?.Runner?.Combat != null
                                  && _ctrl.State.Players[oppId].Board.Any(t => _ctrl.Runner.Combat.CanAttack(e, t, out _));
            bool canAtk = playerId == 0 ? _ctrl.CanAttackWith(e) : (canAtkFace || canAtkFollower);
            bool selected = _actionPanel != null && _actionPanel.Visible
                            && _actionPanel.BoundEntity != null
                            && _actionPanel.BoundEntity.Zone == ZoneRef.Board
                            && _actionPanel.BoundEntity.EntityId == e.EntityId;
            bool canAtkLeader = canAtk && canAtkFace;
            w.Setup(e, selected, canAtk, canAtkLeader);

            if (movedSlot)
            {
                _anims.PinAtOldSlot(e.EntityId, prevVisualTop, topLeft);

                // 两种重排语义完全不同，必须分开处理：
                //   · 有人阵亡：先钉住，等离场动画播完再由 TriggerBoardReflow 合拢；
                //   · 新随从入场挤压：本侧没有阵亡替身，当场滑开让位。
                // 早先不分情况一律等 TriggerBoardReflow，而它只在 OnDestroy/OnBanish
                // 触发 —— 新随从入场时旧随从被永久钉死，和第 4 个随从叠在一起。
                bool hasDyingOnThisSide = _dyingProxies.Values.Any(
                    p => p != null && IsInstanceValid(p)
                         && p.Entity != null && p.Entity.PlayerId == playerId);
                bool hasPendingEnterOnThisSide = boardList.Any(u => _pendingEnterIds.Contains(u.EntityId));
                if (!hasDyingOnThisSide && !hasPendingEnterOnThisSide)
                    _anims.PlayLayoutReflow(new[] { (long)e.EntityId }, 0.20f);
            }
            w.ApplyMotion(_anims.MotionOf(e.EntityId));
            if (_hiddenAttackingIds.Contains(e.EntityId))
                w.SuppressDraw = true;

            w.OnClicked = ent =>
            {
                // 本次点击被「选择目标」消费时必须返回 true：
                // 告诉大家不要再启动拖拽攻击，否则选我方随从当目标会让它上浮成攻击姿态。
                if (!_seq.Busy && _pending != null && IsInstanceValid(_pending)
                    && _pending.TryPickBoardOrHandEntity(ent.EntityId))
                    return true;

                _actionPanel.ShowForEntity(ent);
                SyncBoardSelection();
                return false;
            };
            w.OnRightClicked += ent => { _actionPanel.ShowForEntity(ent); SyncBoardSelection(); };

            // 第一层（无条件动画）：只要未处于阻塞态，随时可拿起就绪随从进入浮动瞄准状态！
            w.OnDragAttackStarted += (ent, pos) =>
            {
                if (IsInputBlocked) return;
                // 发起攻击时绝不保留详情弹窗：它会挡住瞄准线，
                // 而且玩家此刻的注意力在攻击目标上。
                _actionPanel?.HidePanel();
                SyncBoardSelection();
                _anims.SetAiming(ent.EntityId);
                _attacker = ent;
                _field.IsDraggingAttack = true;
                _field.AttackDragStart = _unitCenters.TryGetValue(ent.EntityId, out var c)
                    ? c + _anims.MotionOf(ent.EntityId).LayoutOffset
                    : pos;
                _field.AttackDragCurrent = pos;
                _field.QueueRedraw();
                // 立刻把敌方所有合法目标点亮、非法目标标好原因。
                RefreshAttackTargetStates(pos);
            };
            w.OnDragAttackMoved += (ent, pos) =>
            {
                if (_attacker == null) return;
                _field.AttackDragCurrent = pos;
                _field.QueueRedraw();
                RefreshAttackTargetStates(pos);
            };
            w.OnDragAttackReleased += (ent, pos) => ReleaseAttack(pos);

            row.AddChild(w);
        }
    }

    /// <summary>
    /// 为已被破坏/消失、但死亡动画还在 _seq 中排队的随从生成视觉替身棋子（Dying Proxy）。
    /// 这样它能继续在原座位挨刀、抖动、冒伤害数字，然后播放超进化击飞或碎裂消散！
    /// </summary>
    private void EnsureDyingProxy(long entityId, EntityRef? subjRef)
    {
        if (entityId < 0 || _overlayLayer == null) return;
        if (_dyingProxies.TryGetValue(entityId, out var existing) && IsInstanceValid(existing))
            return;

        RuntimeEntity ent = null;

        // 195 号文档 修改 2（双保险）：
        // 若 _lastBoardEntities 里已有该实体，且死亡事件带了快照，
        // 强制把血量/攻防对齐到快照值。
        //
        // 有了 MaterializeEntity 的原位复用，此时两者本该是同一对象；
        // 但多包快照、分步快照等边缘路径仍可能出现偏差，
        // 一旦带着「受击前的满血」去叠 _pendingLifeDelta，就会凭空多出 +dmg。
        if (_lastBoardEntities.TryGetValue(entityId, out ent) && ent != null
            && subjRef?.Snapshot != null)
        {
            // 195 号文档原稿：无条件对齐，不加任何「有效性」判断。
            // 这里多一个 if 就会在边界情况（如快照 Life/MaxLife 同为 0）下
            // 放过满血实体，让 _pendingLifeDelta 再叠一次伤害 —— 正是要修的 bug。
            var fixSn = subjRef.Value.Snapshot;
            ent.Life = fixSn.Life;
            ent.MaxLife = fixSn.MaxLife;
            ent.Attack = fixSn.Attack;
        }
        else if (ent == null && subjRef?.Snapshot != null)
        {
            var sn = subjRef.Value.Snapshot;
            var def = sn.Def ?? _ctrl.State.CardDefOf(sn.CardId);
            if (def != null)
            {
                ent = new RuntimeEntity
                {
                    EntityId = sn.EntityId,
                    EntrySerial = sn.EntrySerial,
                    Def = def,
                    PlayerId = sn.PlayerId,
                    Zone = ZoneRef.Board,
                    Attack = sn.Attack,
                    Life = sn.Life,
                    MaxLife = sn.MaxLife,
                    Cost = sn.Cost,
                    IsEvolved = sn.IsEvolved,
                    IsSuperEvolved = sn.IsSuperEvolved,
                };
            }
        }
        if (ent?.Def == null) return;

        int pid = ent.PlayerId >= 0 ? ent.PlayerId : 1;
        Vector2 topLeft = _unitTops.TryGetValue(entityId, out var t0)
            ? t0
            : ComputeSlotTopLeft(pid, 0, 1);

        var proxy = new BoardUnitWidget();
        proxy.BindDirector(_anims);
        proxy.Setup(ent, false, false);
        proxy.MouseFilter = MouseFilterEnum.Ignore;
        proxy.Position = topLeft;
        proxy.ZIndex = 52;
        proxy.ApplyMotion(_anims.MotionOf(entityId));
        if (_hiddenAttackingIds.Contains(entityId))
            proxy.SuppressDraw = true;
        _overlayLayer.AddChild(proxy);
        _dyingProxies[entityId] = proxy;
    }

    private void RemoveDyingProxy(long entityId)
    {
        if (_dyingProxies.TryGetValue(entityId, out var proxy))
        {
            if (IsInstanceValid(proxy)) proxy.QueueFree();
            _dyingProxies.Remove(entityId);
        }
        _anims.Clear(entityId);
    }

    private Vector2 CenterOf(EntityRef? r, int fallbackPlayerId)
    {
        if (r != null)
        {
            long id = r.Value.EntityId;
            if (_unitCenters.TryGetValue(id, out var c)) return c;
            // 手牌区精确命中：减费/增幅特效直接播在该手牌中心，不再回落到主战者身上
            foreach (var (rect, card) in _handHitRects)
                if (card != null && card.EntityId == id)
                    return rect.GetCenter();
            if (r.Value.Snapshot?.Zone == ZoneRef.Hand)
            {
                int hPid = r.Value.Snapshot.PlayerId;
                if (hPid == _ctrl?.MyPlayerId && _handRect.Size.X > 0f)
                    return _handRect.GetCenter();
                var vp = GetEffectiveViewportSize();
                return new Vector2(Mathf.Min(vp.X * 0.5f, 460f), 44f);
            }
            if (r.Value.Snapshot?.Zone == ZoneRef.Leader)
                return LeaderCenterOf(r.Value.Snapshot.PlayerId);
        }
        return LeaderCenterOf(fallbackPlayerId >= 0 ? fallbackPlayerId : 1);
    }

    private Vector2 LeaderCenterOf(int playerId)
    {
        var leader = _ctrl?.Leader(playerId);
        if (leader != null && _unitCenters.TryGetValue(leader.EntityId, out var lp))
            return lp;
        var w = playerId == 0 ? _allyLeader : _foeLeader;
        if (w != null && IsInstanceValid(w))
            return w.Position + w.Size * 0.5f;
        return new Vector2(595f, playerId == 0 ? 650f : 65f);
    }

    /// <summary>
    /// 消费 BattleState.EventLog 中新增的事件并排入 _seq 队列。
    /// 注意：先在 RebuildBoards 之前消费事件，这样刚阵亡的随从坐标和实体快照仍在，可生成 DyingProxy！
    /// 同时预先计算本轮在场随从的精确坐标，供新入场随从使用。
    /// </summary>
    private void ConsumeNewEventsToVfx()
    {
        if (_vfx == null || _ctrl?.State == null) return;

        // 只登记实体，**绝不在这里覆盖 _unitTops**。
        //
        // 早先这段会把每个存活随从的槽位按「当前棋盘」重算一遍写回去，
        // 而阵亡随从已经不在 Board 里了 —— 它们死前的座位就此丢失，
        // EnsureDyingProxy 拿不到旧坐标、幸存者也判定不出自己「原来在哪」，
        // 离场动画与新槽位之间的那段过渡就此断掉。
        // 坐标一律由 RebuildBoards / RelayoutBoardAnimated 负责。
        for (int pid = 0; pid <= 1; pid++)
            foreach (var e in _ctrl.Board(pid).Take(5).ToList())
                _lastBoardEntities[e.EntityId] = e;

        var log = _ctrl.State.EventLog;
        var batch = new List<VmEvent>(Math.Max(0, log.Count - _lastEventIdx));
        for (int i = _lastEventIdx; i < log.Count; i++) batch.Add(log[i]);

        // 为同批次中「入场后又立刻离场」的短命随从（如久苑 10 费爆能强化招式神再献祭）
        // 预先分配互不重叠的独立棋盘槽位，避免所有短命随从被当成不存在或挤在同一个点上。
        var ephemeralIds = new HashSet<long>();
        var ephemeralByOwner = new Dictionary<int, List<long>> { [0] = new(), [1] = new() };
        var aliveBoardIds = new HashSet<long>();
        for (int pid = 0; pid <= 1; pid++)
            foreach (var e in _ctrl.Board(pid)) aliveBoardIds.Add(e.EntityId);

        foreach (var ev in batch)
        {
            if (ev.Kind != CoreEvent.OnEnterField || ev.Subject == null) continue;
            if (IsCrestEvent(ev)) continue;
            long eid = ev.Subject.Value.EntityId;
            if (eid < 0 || aliveBoardIds.Contains(eid) || !ephemeralIds.Add(eid)) continue;
            int pid = ev.Subject.Value.Snapshot?.PlayerId ?? (ev.PlayerId >= 0 ? ev.PlayerId : 0);
            if (!ephemeralByOwner.ContainsKey(pid)) ephemeralByOwner[pid] = new();
            ephemeralByOwner[pid].Add(eid);
        }
        foreach (var (pid, eids) in ephemeralByOwner)
        {
            if (eids.Count == 0) continue;
            int aliveCnt = _ctrl.Board(pid).Count;
            int totalSlots = Math.Clamp(aliveCnt + eids.Count, eids.Count, 5);
            int startSlot = Math.Max(0, totalSlots - eids.Count);
            for (int k = 0; k < eids.Count; k++)
            {
                int slot = Math.Min(totalSlots - 1, startSlot + k);
                Vector2 tl = ComputeSlotTopLeft(pid, slot, totalSlots);
                _unitTops[eids[k]] = tl;
                _unitCenters[eids[k]] = tl + new Vector2(BoardUnitWidget.UnitW * 0.5f, BoardUnitWidget.UnitH * 0.5f);
            }
        }

        // 敌方（或回放观战时的双方 AI）从手牌打出随从/护符时，内核先发 OnEnterField 再发 OnPlay；
        // 视觉上必须先悬浮展示打出的牌（OnPlay），再让棋子入场现身（OnEnterField），
        // 同时立刻把该棋子置为隐身预备态（PrepareEnter），避免卡面还没展示完棋子就先蹦出来。
        for (int i = 0; i < batch.Count; i++)
        {
            if (batch[i].Kind != CoreEvent.OnPlay) continue;
            bool isHumanLocalPlay = !_ctrl.IsReplayMode && (batch[i].PlayerId < 0 || batch[i].PlayerId == _ctrl.MyPlayerId);
            long playEid = batch[i].Subject?.EntityId ?? -1;
            if (isHumanLocalPlay || playEid < 0) continue;

            for (int j = 0; j < i; j++)
            {
                if (batch[j].Kind == CoreEvent.OnEnterField && (batch[j].Subject?.EntityId ?? -1) == playEid)
                {
                    _anims.PrepareEnter(playEid, BoardUnitWidget.UnitH);
                    var playEv = batch[i];
                    batch.RemoveAt(i);
                    batch.Insert(j, playEv);
                    break;
                }
            }
        }

        // 先过滤掉无视觉表现的纯内核计数/触发事件（如 OnBuff / OnRallyCount / 普通计数器变更），
        // 避免这些隐形事件把同一实体发出的连续周期性动作序列（如阿玛利亚的 增益+守护 × 4）错误打断！
        var visualBatch = new List<VmEvent>(batch.Count);
        foreach (var ev0 in batch)
        {
            if (HasVisualEffect(ev0))
                visualBatch.Add(ev0);
        }

        for (int i = 0; i < visualBatch.Count; i++)
        {
            var ev = visualBatch[i];

            // 手动超进化会先后发出 OnEvolve 与 OnSuperEvolve 两条事件；
            // 合并为一次【超进化阻塞动画】，避免同一个随从连翻两次面。
            if (ev.Kind == CoreEvent.OnEvolve
                && i + 1 < visualBatch.Count
                && visualBatch[i + 1].Kind == CoreEvent.OnSuperEvolve
                && visualBatch[i + 1].Subject?.EntityId == ev.Subject?.EntityId)
            {
                continue;
            }

            // 通用规则：同一实体发出的、连续且周期性重复的可合并动作序列（如阿玛利亚连续发出 [能力发动, 增益, 守护] × 4），
            // 中途无违反“同源 + 周期重复”的动画 → 全部合并同时播放！
            if (TryMatchPeriodicSameSourceWave(visualBatch, i, out int periodicEnd))
            {
                EnqueuePeriodicMergedWave(visualBatch.GetRange(i, periodicEnd - i));
                i = periodicEnd - 1;
                continue;
            }

            // 合并同一波次连续的群体伤害（如毁灭创造物γ扫场），同波次同时命中，不同能力之间严格轮流播放
            if (ev.Kind == CoreEvent.OnDamaged)
            {
                int j = i + 1;
                while (j < visualBatch.Count && visualBatch[j].Kind == CoreEvent.OnDamaged) j++;
                if (j - i > 1)
                {
                    EnqueueDamageWave(visualBatch.GetRange(i, j - i));
                    i = j - 1;
                    continue;
                }
            }

            // 合并连续的手牌减费/魔力增幅特效（跨越夹杂的 OnAbilityActivated，让魔力增幅涉及的所有手牌减费真正同帧同步播放）
            if (IsCostOrSpellboostEvent(ev)
                || (ev.Kind == CoreEvent.OnAbilityActivated
                    && i + 1 < visualBatch.Count
                    && IsCostOrSpellboostEvent(visualBatch[i + 1])))
            {
                int j = i;
                int costEvents = 0;
                while (j < visualBatch.Count)
                {
                    if (IsCostOrSpellboostEvent(visualBatch[j]))
                    {
                        costEvents++;
                        j++;
                    }
                    else if (visualBatch[j].Kind == CoreEvent.OnAbilityActivated
                             && j + 1 < visualBatch.Count
                             && IsCostOrSpellboostEvent(visualBatch[j + 1]))
                    {
                        j++;
                    }
                    else break;
                }
                if (costEvents > 1 || (costEvents == 1 && j - i > 1))
                {
                    EnqueueCostModWave(visualBatch.GetRange(i, j - i));
                    i = j - 1;
                    continue;
                }
            }

            // 合并连续的同类 Buff / 关键词赋予
            if (ev.Kind is CoreEvent.OnStatsModified or CoreEvent.OnKeywordModified
                || (ev.Kind == CoreEvent.OnAbilityActivated
                    && i + 1 < visualBatch.Count
                    && visualBatch[i + 1].Kind is CoreEvent.OnStatsModified or CoreEvent.OnKeywordModified))
            {
                int j = i;
                var firstAb = ev.Kind == CoreEvent.OnAbilityActivated ? ev.ActivatedAbility : null;
                long firstAbSrc = ev.Kind == CoreEvent.OnAbilityActivated ? (ev.Subject?.EntityId ?? -1) : -1;
                int buffCount = 0;
                while (j < visualBatch.Count)
                {
                    var cur = visualBatch[j];
                    if (cur.Kind is CoreEvent.OnStatsModified or CoreEvent.OnKeywordModified)
                    {
                        buffCount++;
                        j++;
                    }
                    else if (cur.Kind == CoreEvent.OnAbilityActivated
                             && firstAb != null
                             && ReferenceEquals(cur.ActivatedAbility, firstAb)
                             && (cur.Subject?.EntityId ?? -1) == firstAbSrc
                             && j + 1 < visualBatch.Count
                             && visualBatch[j + 1].Kind is CoreEvent.OnStatsModified or CoreEvent.OnKeywordModified)
                    {
                        j++;
                    }
                    else break;
                }
                if (buffCount > 1)
                {
                    EnqueueBuffWave(visualBatch.GetRange(i, j - i));
                    i = j - 1;
                    continue;
                }
            }

            EnqueueEvent(ev, ephemeralIds);
        }

        _lastEventIdx = log.Count;
        _lastHitBySuperEvolved = false;
    }

    /// <summary>
    /// 战争迷雾铁律：敌方未明牌的手牌/牌库/EX区卡牌的任何减费、增益、关键词、手牌触发能力，
    /// 绝不向本机玩家播放动画或弹出能力提示（上帝视角/回放模式除外）。
    /// </summary>
    private bool IsHiddenFromLocalViewer(EntityRef? er)
    {
        if (_ctrl == null || _ctrl.GodView || er == null) return false;
        var snap = er.Value.Snapshot;
        if (snap == null) return false;
        if (snap.Zone is not (ZoneRef.Hand or ZoneRef.Deck or ZoneRef.ExArea)) return false;
        if (snap.PlayerId == _ctrl.MyPlayerId) return false;
        var live = _ctrl.State?.GetLive(er.Value.EntityId, er.Value.EntrySerial);
        if (live != null && live.IsRevealed) return false;
        return true;
    }

    private bool HasVisualEffect(VmEvent ev)
    {
        if (ev.Kind is CoreEvent.OnCounterChange or CoreEvent.OnStatsModified
                or CoreEvent.OnKeywordModified or CoreEvent.OnAbilityActivated or CoreEvent.OnTransform
            && IsHiddenFromLocalViewer(ev.Subject))
        {
            return false;
        }

        return ev.Kind switch
        {
            CoreEvent.OnAttack or CoreEvent.OnDamaged or CoreEvent.OnHealed
                or CoreEvent.OnDestroy or CoreEvent.OnBanish or CoreEvent.OnReturnToHand
                or CoreEvent.OnEvolve or CoreEvent.OnSuperEvolve or CoreEvent.OnPlay
                or CoreEvent.OnAbilityActivated or CoreEvent.OnStatsModified or CoreEvent.OnKeywordModified
                or CoreEvent.OnBurialRite or CoreEvent.OnBoardMerge or CoreEvent.OnManeuver
                or CoreEvent.OnInvoke or CoreEvent.OnEnterField or CoreEvent.OnDraw
                or CoreEvent.OnCardBurned or CoreEvent.TurnStart or CoreEvent.TurnEnd
                or CoreEvent.OnTransform or CoreEvent.OnFuse => true,
            CoreEvent.OnCounterChange =>
                (string.Equals(ev.CounterName, "extra_turn", StringComparison.OrdinalIgnoreCase) && ev.Amount > 0)
                || string.Equals(ev.CounterName, "special_win", StringComparison.OrdinalIgnoreCase)
                || string.Equals(ev.CounterName, "replace_deck", StringComparison.OrdinalIgnoreCase)
                || string.Equals(ev.CounterName, "reset_attack", StringComparison.OrdinalIgnoreCase)
                || (string.Equals(ev.CounterName, "cost_mod", StringComparison.OrdinalIgnoreCase) && ev.Amount != 0),
            _ => false,
        };
    }

    private static bool IsMergeablePeriodicEvent(VmEvent ev)
    {
        return ev.Kind switch
        {
            CoreEvent.OnAbilityActivated or CoreEvent.OnStatsModified or CoreEvent.OnKeywordModified
                or CoreEvent.OnDamaged or CoreEvent.OnHealed => true,
            CoreEvent.OnCounterChange =>
                string.Equals(ev.CounterName, "cost_mod", StringComparison.OrdinalIgnoreCase) && ev.Amount != 0,
            _ => false,
        };
    }

    private static long GetVisualSourceEntityId(VmEvent ev)
    {
        if (ev.Kind == CoreEvent.OnAbilityActivated)
            return ev.Subject?.EntityId ?? -1;
        return ev.Object?.EntityId ?? -1;
    }

    private static bool SamePeriodicEventSignature(VmEvent a, VmEvent b)
    {
        if (a.Kind != b.Kind) return false;
        if (a.Kind == CoreEvent.OnAbilityActivated)
            return ReferenceEquals(a.ActivatedAbility, b.ActivatedAbility);
        if (a.Kind == CoreEvent.OnKeywordModified || a.Kind == CoreEvent.OnCounterChange)
            return string.Equals(a.CounterName, b.CounterName, StringComparison.OrdinalIgnoreCase);
        return true;
    }

    /// <summary>
    /// 检测从 start 开始是否存在“同一实体发出、连续且周期性重复（周期 P=1..6，重复次数 K>=2）”的动作序列。
    /// 中途一旦出现不同来源或破坏周期签名的动画立即停止。
    /// </summary>
    private static bool TryMatchPeriodicSameSourceWave(List<VmEvent> visualBatch, int start, out int end)
    {
        end = start;
        if (start >= visualBatch.Count || !IsMergeablePeriodicEvent(visualBatch[start]))
            return false;

        long srcId = GetVisualSourceEntityId(visualBatch[start]);
        if (srcId < 0) return false;

        // 先找出连续满足“同一来源实体且可合并”的最长前缀 [start, runEnd)
        int runEnd = start;
        while (runEnd < visualBatch.Count
               && IsMergeablePeriodicEvent(visualBatch[runEnd])
               && GetVisualSourceEntityId(visualBatch[runEnd]) == srcId)
        {
            runEnd++;
        }
        int runLen = runEnd - start;
        if (runLen < 2) return false;

        // 寻找最小周期 P (1..6)，使至少连续重复 K>=2 个完整周期，且周期内包含实际效果事件（不只是孤立 OnAbilityActivated）
        int bestEnd = start;
        for (int p = 1; p <= 6 && p * 2 <= runLen; p++)
        {
            bool hasEffect = false;
            for (int k = 0; k < p; k++)
            {
                if (visualBatch[start + k].Kind != CoreEvent.OnAbilityActivated)
                {
                    hasEffect = true;
                    break;
                }
            }
            if (!hasEffect) continue;

            int cycles = 1;
            while (start + (cycles + 1) * p <= runEnd)
            {
                bool match = true;
                for (int k = 0; k < p; k++)
                {
                    if (!SamePeriodicEventSignature(visualBatch[start + k], visualBatch[start + cycles * p + k]))
                    {
                        match = false;
                        break;
                    }
                }
                if (!match) break;
                cycles++;
            }
            if (cycles >= 2)
            {
                int candEnd = start + cycles * p;
                if (candEnd > bestEnd)
                    bestEnd = candEnd;
            }
        }

        if (bestEnd > start)
        {
            end = bestEnd;
            return true;
        }
        return false;
    }

    /// <summary>将同一实体的连续周期性重复动作序列合并为单帧同步播放。</summary>
    private void EnqueuePeriodicMergedWave(List<VmEvent> wave)
    {
        bool hasDamage = wave.Any(e => e.Kind == CoreEvent.OnDamaged);
        bool hasBuffOrKw = wave.Any(e => e.Kind is CoreEvent.OnStatsModified or CoreEvent.OnKeywordModified);
        bool hasHeal = wave.Any(e => e.Kind == CoreEvent.OnHealed);
        bool hasCost = wave.Any(e => e.Kind == CoreEvent.OnCounterChange
            && string.Equals(e.CounterName, "cost_mod", StringComparison.OrdinalIgnoreCase) && e.Amount != 0);

        // 若整波次全为纯伤害，复用成熟的 EnqueueDamageWave；若全为纯 Buff/关键词，复用 EnqueueBuffWave；否则统一同帧齐发
        if (hasDamage && !hasBuffOrKw && !hasHeal && !hasCost)
        {
            EnqueueDamageWave(wave.Where(e => e.Kind == CoreEvent.OnDamaged).ToList());
            return;
        }
        if (hasBuffOrKw && !hasDamage && !hasHeal && !hasCost)
        {
            EnqueueBuffWave(wave);
            return;
        }
        if (hasCost && !hasDamage && !hasBuffOrKw && !hasHeal)
        {
            EnqueueCostModWave(wave);
            return;
        }

        // 混合效果波次（例如同时含回血+加攻+守护或伤害+Buff）：先统一登记视觉账本，再同帧齐播
        foreach (var ev in wave)
        {
            long sid = ev.Subject?.EntityId ?? -1;
            if (sid < 0) continue;
            if (ev.Kind == CoreEvent.OnStatsModified)
            {
                _pendingAtkDelta[sid] = _pendingAtkDelta.GetValueOrDefault(sid) - ev.Amount;
                _pendingLifeDelta[sid] = _pendingLifeDelta.GetValueOrDefault(sid) - ev.SecondaryAmount;
            }
            else if (ev.Kind == CoreEvent.OnDamaged && ev.Amount > 0)
            {
                _pendingLifeDelta[sid] = _pendingLifeDelta.GetValueOrDefault(sid) + ev.Amount;
            }
            else if (ev.Kind == CoreEvent.OnHealed && ev.Amount > 0)
            {
                _pendingLifeDelta[sid] = _pendingLifeDelta.GetValueOrDefault(sid) - ev.Amount;
            }
            else if (ev.Kind == CoreEvent.OnKeywordModified
                     && string.Equals(ev.CounterName, "barrier", StringComparison.OrdinalIgnoreCase)
                     && ev.Amount > 0)
            {
                _pendingBarrierVisual.Add(sid);
            }
        }

        VmEvent firstAbEv = wave.FirstOrDefault(e => e.Kind == CoreEvent.OnAbilityActivated);
        _seq.Enqueue(new Seq()
            .Do(() =>
            {
                if (firstAbEv != null)
                {
                    var cardDef = firstAbEv.Subject?.Snapshot?.Def
                               ?? _ctrl.State.CardDefOf(firstAbEv.Subject?.Snapshot?.CardId ?? 0);
                    int abPid = firstAbEv.PlayerId >= 0 ? firstAbEv.PlayerId : (firstAbEv.Subject?.Snapshot?.PlayerId ?? 1);
                    if (cardDef != null && firstAbEv.ActivatedAbility != null)
                        _toastStack?.PushToast(cardDef, firstAbEv.ActivatedAbility, abPid);
                    long abSid = firstAbEv.Subject?.EntityId ?? -1;
                    if (abSid >= 0 && firstAbEv.Subject?.Snapshot?.Zone == ZoneRef.Board)
                        _anims.PlayTriggerGlow(abSid);
                }

                foreach (var ev in wave)
                {
                    long sid = ev.Subject?.EntityId ?? -1;
                    if (sid < 0) continue;
                    int ownerPid = ev.Subject?.Snapshot?.PlayerId ?? (ev.PlayerId >= 0 ? ev.PlayerId : 1);
                    var c = CenterOf(ev.Subject, ownerPid);

                    if (ev.Kind == CoreEvent.OnStatsModified)
                    {
                        int da = ev.Amount, dl = ev.SecondaryAmount;
                        bool buff = da + dl >= 0;
                        _pendingAtkDelta[sid] = _pendingAtkDelta.GetValueOrDefault(sid) + da;
                        _pendingLifeDelta[sid] = _pendingLifeDelta.GetValueOrDefault(sid) + dl;
                        if (_pendingAtkDelta[sid] == 0) _pendingAtkDelta.Remove(sid);
                        if (_pendingLifeDelta[sid] == 0) _pendingLifeDelta.Remove(sid);
                        _anims.PlayStatPulse(sid, buff);
                        string S(int v) => (v >= 0 ? "+" : "") + v;
                        string txt = S(da) + "/" + S(dl);
                        if (buff) _vfx.PlayBuff(c, txt); else _vfx.PlayDebuff(c, txt);
                    }
                    else if (ev.Kind == CoreEvent.OnDamaged && ev.Amount > 0)
                    {
                        _pendingLifeDelta[sid] = _pendingLifeDelta.GetValueOrDefault(sid) - ev.Amount;
                        if (_pendingLifeDelta[sid] == 0) _pendingLifeDelta.Remove(sid);
                        _vfx.PlayDamage(c, ev.Amount);
                        _anims.PlayHitShake(sid);
                    }
                    else if (ev.Kind == CoreEvent.OnHealed && ev.Amount > 0)
                    {
                        _pendingLifeDelta[sid] = _pendingLifeDelta.GetValueOrDefault(sid) + ev.Amount;
                        if (_pendingLifeDelta[sid] == 0) _pendingLifeDelta.Remove(sid);
                        _vfx.PlayHeal(c, ev.Amount);
                        _anims.PlayStatPulse(sid, true);
                    }
                    else if (ev.Kind == CoreEvent.OnKeywordModified)
                    {
                        var kc = c + _anims.MotionOf(sid).LayoutOffset;
                        if (string.Equals(ev.CounterName, "barrier", StringComparison.OrdinalIgnoreCase) && ev.Amount > 0)
                        {
                            _pendingBarrierVisual.Remove(sid);
                            _vfx.PlayBarrierGrant(kc);
                            _anims.PlayStatPulse(sid, true);
                        }
                        else if (string.Equals(ev.CounterName, "barrier", StringComparison.OrdinalIgnoreCase) && ev.Amount == -1)
                        {
                            _vfx.PlayBarrierBreak(kc);
                            _anims.PlayHitShake(sid);
                        }
                        else if (ev.Amount == -99)
                        {
                            _vfx.PlaySilence(kc);
                        }
                        else if (ev.Amount > 0)
                        {
                            string key = ev.CounterName switch
                            {
                                "bane" => "badge_bane",
                                "drain" => "badge_drain",
                                "free_evolve" or "free_super_evolve" => "badge_free_evolve",
                                "max_attacks_per_turn" => "badge_multi_attack",
                                _ => "badge_shield",
                            };
                            _vfx.PlayKeywordGrant(kc, key);
                            _anims.PlayStatPulse(sid, true);
                        }
                    }
                    else if (ev.Kind == CoreEvent.OnCounterChange
                             && string.Equals(ev.CounterName, "cost_mod", StringComparison.OrdinalIgnoreCase)
                             && ev.Amount != 0)
                    {
                        _vfx.PlayCostModify(c, ev.Amount);
                    }
                }
                ApplyMotionsToWidgets();
            })
            .Wait(0.28f));
    }

    private static bool IsCostOrSpellboostEvent(VmEvent ev)
        => ev.Kind == CoreEvent.OnCounterChange
           && (string.Equals(ev.CounterName, "cost_mod", StringComparison.OrdinalIgnoreCase)
               || string.Equals(ev.CounterName, "spellboost", StringComparison.OrdinalIgnoreCase));

    private void EnqueueCostModWave(List<VmEvent> wave)
    {
        var mods = wave.Where(e => string.Equals(e.CounterName, "cost_mod", StringComparison.OrdinalIgnoreCase) && e.Amount != 0).ToList();
        if (mods.Count == 0) return;
        _seq.Enqueue(new Seq()
            .Do(() =>
            {
                foreach (var ev in mods)
                {
                    int ownerPid = ev.Subject?.Snapshot?.PlayerId ?? (ev.PlayerId >= 0 ? ev.PlayerId : 1);
                    _vfx.PlayCostModify(CenterOf(ev.Subject, ownerPid), ev.Amount);
                }
            })
            .Wait(0.22f));
    }

    private void EnqueueBuffWave(List<VmEvent> wave)
    {
        // 先把整波次的身材/护盾增量统一记入视觉账本，播放瞬间全员同帧跳变
        foreach (var ev in wave)
        {
            long sid = ev.Subject?.EntityId ?? -1;
            if (sid < 0) continue;
            if (ev.Kind == CoreEvent.OnStatsModified)
            {
                _pendingAtkDelta[sid] = _pendingAtkDelta.GetValueOrDefault(sid) - ev.Amount;
                _pendingLifeDelta[sid] = _pendingLifeDelta.GetValueOrDefault(sid) - ev.SecondaryAmount;
            }
            else if (ev.Kind == CoreEvent.OnKeywordModified
                     && string.Equals(ev.CounterName, "barrier", StringComparison.OrdinalIgnoreCase)
                     && ev.Amount > 0)
            {
                _pendingBarrierVisual.Add(sid);
            }
        }

        VmEvent firstAbEv = wave.FirstOrDefault(e => e.Kind == CoreEvent.OnAbilityActivated);
        _seq.Enqueue(new Seq()
            .Do(() =>
            {
                if (firstAbEv != null)
                {
                    var cardDef = firstAbEv.Subject?.Snapshot?.Def
                               ?? _ctrl.State.CardDefOf(firstAbEv.Subject?.Snapshot?.CardId ?? 0);
                    int abPid = firstAbEv.PlayerId >= 0 ? firstAbEv.PlayerId : (firstAbEv.Subject?.Snapshot?.PlayerId ?? 1);
                    if (cardDef != null && firstAbEv.ActivatedAbility != null)
                        _toastStack?.PushToast(cardDef, firstAbEv.ActivatedAbility, abPid);
                    long abSid = firstAbEv.Subject?.EntityId ?? -1;
                    if (abSid >= 0 && firstAbEv.Subject?.Snapshot?.Zone == ZoneRef.Board)
                        _anims.PlayTriggerGlow(abSid);
                }

                foreach (var ev in wave)
                {
                    long sid = ev.Subject?.EntityId ?? -1;
                    if (sid < 0) continue;
                    int ownerPid = ev.Subject?.Snapshot?.PlayerId ?? (ev.PlayerId >= 0 ? ev.PlayerId : 1);
                    if (ev.Kind == CoreEvent.OnStatsModified)
                    {
                        int da = ev.Amount, dl = ev.SecondaryAmount;
                        bool buff = da + dl >= 0;
                        _pendingAtkDelta[sid] = _pendingAtkDelta.GetValueOrDefault(sid) + da;
                        _pendingLifeDelta[sid] = _pendingLifeDelta.GetValueOrDefault(sid) + dl;
                        if (_pendingAtkDelta[sid] == 0) _pendingAtkDelta.Remove(sid);
                        if (_pendingLifeDelta[sid] == 0) _pendingLifeDelta.Remove(sid);
                        var c = CenterOf(ev.Subject, ownerPid);
                        _anims.PlayStatPulse(sid, buff);
                        string S(int v) => (v >= 0 ? "+" : "") + v;
                        string txt = S(da) + "/" + S(dl);
                        if (buff) _vfx.PlayBuff(c, txt); else _vfx.PlayDebuff(c, txt);
                    }
                    else if (ev.Kind == CoreEvent.OnKeywordModified)
                    {
                        bool isBarrierGrant = string.Equals(ev.CounterName, "barrier", StringComparison.OrdinalIgnoreCase) && ev.Amount > 0;
                        bool isBarrierBreak = string.Equals(ev.CounterName, "barrier", StringComparison.OrdinalIgnoreCase) && ev.Amount == -1;
                        var c = CenterOf(ev.Subject, ownerPid) + _anims.MotionOf(sid).LayoutOffset;
                        if (isBarrierGrant)
                        {
                            _pendingBarrierVisual.Remove(sid);
                            _vfx.PlayBarrierGrant(c);
                            _anims.PlayStatPulse(sid, true);
                        }
                        else if (isBarrierBreak)
                        {
                            _vfx.PlayBarrierBreak(c);
                            _anims.PlayHitShake(sid);
                        }
                        else if (ev.Amount == -99)
                        {
                            _vfx.PlaySilence(c);
                        }
                        else if (ev.Amount > 0)
                        {
                            string key = ev.CounterName switch
                            {
                                "bane" => "badge_bane",
                                "drain" => "badge_drain",
                                "free_evolve" or "free_super_evolve" => "badge_free_evolve",
                                "max_attacks_per_turn" => "badge_multi_attack",
                                _ => "badge_shield",
                            };
                            _vfx.PlayKeywordGrant(c, key);
                            _anims.PlayStatPulse(sid, true);
                        }
                    }
                }
                ApplyMotionsToWidgets();
            })
            .Wait(0.28f));
    }

    private void EnqueueDamageWave(List<VmEvent> wave)
    {
        foreach (var ev in wave)
        {
            long sid = ev.Subject?.EntityId ?? -1;
            int dmg = ev.Amount;
            if (sid >= 0 && dmg > 0)
                _pendingLifeDelta[sid] = _pendingLifeDelta.GetValueOrDefault(sid) + dmg;
        }

        _seq.Enqueue(new Seq()
            .Do(() =>
            {
                foreach (var ev in wave)
                {
                    int ownerPid = ev.Subject?.Snapshot?.PlayerId ?? (ev.PlayerId >= 0 ? ev.PlayerId : 1);
                    long sid = ev.Subject?.EntityId ?? -1;
                    int dmg = ev.Amount;
                    Vector2 c = CenterOf(ev.Subject, ownerPid);
                    if (sid >= 0) c += _anims.MotionOf(sid).LayoutOffset;
                    _vfx.PlayDamage(c, dmg);
                    if (dmg > 0) SpawnDamageFloat(c, dmg, false);
                    if (sid >= 0) _anims.PlayHitShake(sid);

                    if (sid >= 0 && dmg > 0)
                    {
                        int left = _pendingLifeDelta.GetValueOrDefault(sid) - dmg;
                        if (left > 0) _pendingLifeDelta[sid] = left;
                        else _pendingLifeDelta.Remove(sid);
                    }
                }
                ApplyMotionsToWidgets();
            })
            .Wait(0.42f));
    }

    private void EnqueueEvent(VmEvent ev, HashSet<long> ephemeralIds = null)
    {
        int ownerPid = ev.Subject?.Snapshot?.PlayerId ?? (ev.PlayerId >= 0 ? ev.PlayerId : 1);
        Vector2 center = CenterOf(ev.Subject, ownerPid);
        long sid = ev.Subject?.EntityId ?? -1;

        bool hitBySuper = ev.KnockedBackBySuperEvolve || _lastHitBySuperEvolved;

        switch (ev.Kind)
        {
            case CoreEvent.OnAttack:
            {
                if (sid >= 0 && ev.Object != null)
                {
                    var subjRef = ev.Subject;
                    var objRef = ev.Object;
                    int atkPid = ownerPid;
                    int defPid = objRef.Value.Snapshot?.PlayerId ?? (1 - ownerPid);

                    _seq.Enqueue(new Seq()
                        .Then(CreateAttackLungeAnim(sid, subjRef, atkPid, objRef, defPid))
                        .Wait(0.26f));
                }
                break;
            }
            case CoreEvent.OnDamaged:
            {
                int dmg = ev.Amount;

                // 先在账上记一笔「已扣但还没播」的血量，让盾牌维持受击前的数值。
                if (sid >= 0 && dmg > 0)
                    _pendingLifeDelta[sid] = _pendingLifeDelta.GetValueOrDefault(sid) + dmg;

                _seq.Enqueue(new Seq()
                    .Do(() =>
                    {
                        Vector2 c = CenterOf(ev.Subject, ownerPid);
                        if (sid >= 0) c += _anims.MotionOf(sid).LayoutOffset;
                        _vfx.PlayDamage(c, dmg);
                        if (dmg > 0) SpawnDamageFloat(c, dmg, false);
                        if (sid >= 0) _anims.PlayHitShake(sid);

                        // 播到这一帧才销账：盾牌数字与伤害飘字同帧跳变。
                        if (sid >= 0 && dmg > 0)
                        {
                            int left = _pendingLifeDelta.GetValueOrDefault(sid) - dmg;
                            if (left > 0) _pendingLifeDelta[sid] = left;
                            else _pendingLifeDelta.Remove(sid);
                            ApplyMotionsToWidgets();
                        }
                    })
                    .Wait(0.36f));
                break;
            }

            case CoreEvent.OnHealed:
            {
                int heal = ev.Amount;

                // 治疗同理但方向相反：显示治疗前的血量，播到该段才补上。
                if (sid >= 0 && heal > 0)
                    _pendingLifeDelta[sid] = _pendingLifeDelta.GetValueOrDefault(sid) - heal;

                _seq.Enqueue(new Seq()
                    .Do(() =>
                    {
                        Vector2 c = CenterOf(ev.Subject, ownerPid);
                        if (sid >= 0) c += _anims.MotionOf(sid).LayoutOffset;
                        _vfx.PlayHeal(c, heal);
                        if (heal > 0) SpawnDamageFloat(c, heal, true);

                        if (sid >= 0 && heal > 0)
                        {
                            int left = _pendingLifeDelta.GetValueOrDefault(sid) + heal;
                            if (left < 0) _pendingLifeDelta[sid] = left;
                            else _pendingLifeDelta.Remove(sid);
                            ApplyMotionsToWidgets();
                        }
                    })
                    .Wait(0.36f));
                break;
            }

            case CoreEvent.OnDestroy:
            {
                if (sid >= 0 && ev.Subject?.Snapshot?.Zone == ZoneRef.Board)
                    EnsureDyingProxy(sid, ev.Subject);

                if (hitBySuper && sid >= 0)
                {
                    Vector2 leaderCenter = LeaderCenterOf(ownerPid);

                    // 超进化击飞演出：替身棋子高速撞向所属主战者 → 主战者处爆开紫金粒子与斩击 → 销毁替身
                    _seq.Enqueue(new Seq()
                        .Do(() =>
                        {
                            Vector2 curCenter = _unitTops.TryGetValue(sid, out var t0)
                                ? t0 + _anims.MotionOf(sid).LayoutOffset + new Vector2(BoardUnitWidget.UnitW * 0.5f, BoardUnitWidget.UnitH * 0.5f)
                                : center;
                            _anims.PlayKnockToLeader(sid, leaderCenter - curCenter);
                        })
                        .Wait(0.34f)
                        .Do(() =>
                        {
                            _vfx.PlayDestroy(leaderCenter);
                            SpawnBurst(leaderCenter, 24, 165f, new Color("C084FC"), 0.65f);
                            RemoveDyingProxy(sid);
                        })
                        .Wait(0.12f)
                        // 飞走之后再让幸存者合拢。
                        .Do(() => TriggerBoardReflow(ownerPid))
                        .Wait(0.22f));
                }
                else
                {
                    // 普通破坏演出：在原座位碎裂成蓝白光点并缩小消散
                    _seq.Enqueue(new Seq()
                        .Do(() =>
                        {
                            Vector2 curCenter = (sid >= 0 && _unitTops.TryGetValue(sid, out var t0))
                                ? t0 + _anims.MotionOf(sid).LayoutOffset + new Vector2(BoardUnitWidget.UnitW * 0.5f, BoardUnitWidget.UnitH * 0.5f)
                                : center;
                            _vfx.PlayDestroy(curCenter);
                            SpawnBurst(curCenter, 22, 150f, new Color("93C5FD"), 0.65f);
                            if (sid >= 0) _anims.PlayLeave(sid);
                        })
                        .Wait(0.26f)
                        .Do(() =>
                        {
                            if (sid >= 0) RemoveDyingProxy(sid);
                        })
                        // 碎裂播完再合拢。
                        .Do(() => TriggerBoardReflow(ownerPid))
                        .Wait(0.22f));
                }
                break;
            }

            case CoreEvent.OnBanish:
            {
                if (sid >= 0 && ev.Subject?.Snapshot?.Zone == ZoneRef.Board)
                    EnsureDyingProxy(sid, ev.Subject);

                _seq.Enqueue(new Seq()
                    .Do(() =>
                    {
                        Vector2 curCenter = (sid >= 0 && _unitTops.TryGetValue(sid, out var t0))
                            ? t0 + _anims.MotionOf(sid).LayoutOffset + new Vector2(BoardUnitWidget.UnitW * 0.5f, BoardUnitWidget.UnitH * 0.5f)
                            : center;
                        _vfx.PlayBanish(curCenter);
                        SpawnBurst(curCenter, 18, 140f, new Color("A78BFA"), 0.60f);
                        if (sid >= 0) _anims.PlayLeave(sid);
                    })
                    .Wait(0.24f)
                    .Do(() =>
                    {
                        if (sid >= 0) RemoveDyingProxy(sid);
                    })
                    // 放逐播完再合拢。
                    .Do(() => TriggerBoardReflow(ownerPid))
                    .Wait(0.22f));
                break;
            }

            case CoreEvent.OnPlay:
            {
                // 按值捕获这张卡的定义。用成员变量的话，一回合内连续出牌
                // 会让后一张覆盖前一张，前面排队的动画全部画成同一张卡。
                // 玩家自己操作/接管后已有拖拽动画不再播；回放观战时我方 AI 同样播放出牌展示动画（从己方底部升起，与敌方顶部区分）。
                bool isAllyActor = ev.PlayerId < 0 || ev.PlayerId == _ctrl.MyPlayerId;
                bool isHumanLocalPlay = !_ctrl.IsReplayMode && isAllyActor;
                var playedDef = ev.Subject?.Snapshot?.Def
                             ?? _ctrl.State.CardDefOf(ev.Subject?.Snapshot?.CardId ?? 0);
                if (!isHumanLocalPlay && playedDef != null)
                    _seq.Enqueue(BuildEnemyPlayCardSeq(playedDef, fromAllySide: isAllyActor));
                break;
            }
            case CoreEvent.OnAbilityActivated:
            {
                // 按值捕获：AbilityDef 与卡定义都可能在后续被改写。
                var abDef = ev.ActivatedAbility;
                var cardDef = ev.Subject?.Snapshot?.Def
                           ?? _ctrl.State.CardDefOf(ev.Subject?.Snapshot?.CardId ?? 0);
                int pid2 = ev.PlayerId >= 0 ? ev.PlayerId : ownerPid;
                if (cardDef != null && abDef != null)
                {
                    var evSubj = ev.Subject;
                    _seq.Enqueue(new Seq()
                        .Do(() =>
                        {
                            _toastStack?.PushToast(cardDef, abDef, pid2);
                            if (sid >= 0 && evSubj?.Snapshot?.Zone == ZoneRef.Board)
                            {
                                _anims.PlayTriggerGlow(sid);
                                Vector2 uc = CenterOf(evSubj, ownerPid) + _anims.MotionOf(sid).LayoutOffset;
                                _vfx.PlayFlagGlow(new Vector2(uc.X, uc.Y + BoardUnitWidget.UnitH * 0.5f - 12f));
                            }
                        })
                        .Wait(0.32f));
                }
                break;
            }

            case CoreEvent.OnStatsModified:
            {
                // 身材变化：接入视觉账本，动画播放前先抵消后端立即修改，播放时同步跳变（178 号文档 4.1）
                if (sid >= 0)
                {
                    int da = ev.Amount;
                    int dl = ev.SecondaryAmount;
                    bool buff = da + dl >= 0;
                    _pendingAtkDelta[sid] = _pendingAtkDelta.GetValueOrDefault(sid) - da;
                    _pendingLifeDelta[sid] = _pendingLifeDelta.GetValueOrDefault(sid) - dl;

                    _seq.Enqueue(new Seq().Do(() =>
                    {
                        _pendingAtkDelta[sid] = _pendingAtkDelta.GetValueOrDefault(sid) + da;
                        _pendingLifeDelta[sid] = _pendingLifeDelta.GetValueOrDefault(sid) + dl;
                        if (_pendingAtkDelta[sid] == 0) _pendingAtkDelta.Remove(sid);
                        if (_pendingLifeDelta[sid] == 0) _pendingLifeDelta.Remove(sid);
                        ApplyMotionsToWidgets();

                        var c = CenterOf(ev.Subject, ownerPid);
                        _anims.PlayStatPulse(sid, buff);
                        if (sid < 0 && da == 0 && dl != 0)
                        {
                            _vfx.PlayMaxLifeChange(c, dl);
                        }
                        else
                        {
                            // 攻击/生命两个分量都显示：「+2/+2」「-2/-0」。
                            string S(int v) => (v >= 0 ? "+" : "") + v;
                            string txt = S(da) + "/" + S(dl);
                            if (buff) _vfx.PlayBuff(c, txt); else _vfx.PlayDebuff(c, txt);
                        }
                    }).Wait(0.26f));
                }
                break;
            }

            case CoreEvent.OnKeywordModified:
            {
                if (sid >= 0)
                {
                    bool isBarrierGrant = string.Equals(ev.CounterName, "barrier", StringComparison.OrdinalIgnoreCase) && ev.Amount > 0;
                    bool isBarrierBreak = string.Equals(ev.CounterName, "barrier", StringComparison.OrdinalIgnoreCase) && ev.Amount == -1;
                    if (isBarrierGrant) _pendingBarrierVisual.Add(sid);

                    _seq.Enqueue(new Seq().Do(() =>
                    {
                        var c = CenterOf(ev.Subject, ownerPid) + _anims.MotionOf(sid).LayoutOffset;
                        int kind = ev.Amount;
                        if (isBarrierGrant)
                        {
                            _pendingBarrierVisual.Remove(sid);
                            ApplyMotionsToWidgets();
                            _vfx.PlayBarrierGrant(c);
                            SpawnBurst(c, 16, 120f, new Color("38BDF8"), 0.50f, -20f, 3.0f);
                        }
                        else if (isBarrierBreak)
                        {
                            _vfx.PlayBarrierBreak(c);
                            SpawnBurst(c, 14, 115f, new Color("38BDF8"), 0.45f, -15f, 2.8f);
                        }
                        else if (kind == -99) _vfx.PlaySilence(c);
                        else if (kind > 0)
                        {
                            // 按实际被赋予的关键词挑贴图，不能一律用护盾徽章。
                            string key = ev.CounterName switch
                            {
                                "bane" => "badge_bane",
                                "drain" => "badge_drain",
                                "free_evolve" or "free_super_evolve" => "badge_free_evolve",
                                "max_attacks_per_turn" => "badge_multi_attack",
                                _ => "badge_shield",
                            };
                            _vfx.PlayKeywordGrant(c, key);
                        }
                    }).Wait(isBarrierGrant ? 0.30f : isBarrierBreak ? 0.24f : 0.22f));
                }
                break;
            }

            case CoreEvent.OnCardRevealed:
            {
                // 公开手牌：只是可见性变化，播一圈提示光即可。
                if (sid >= 0) RebuildHand();
                break;
            }
            case CoreEvent.OnBurialRite:
            {
                _seq.Enqueue(new Seq().Do(() =>
                {
                    Vector2 c = CenterOf(ev.Subject, ownerPid);
                    _vfx.PlayBurialRite(c);
                    SpawnBurst(c, 16, 110f, new Color("A855F7"), 0.55f, -35f, 3.0f);
                }));
                break;
            }
            case CoreEvent.OnBoardMerge:
            {
                _seq.Enqueue(new Seq().Do(() =>
                {
                    Vector2 c = CenterOf(ev.Subject, ownerPid);
                    _vfx.PlayBoardMerge(c);
                    SpawnBurst(c, 20, 140f, new Color("22D3EE"), 0.55f, -30f, 3.2f);
                }));
                break;
            }
            case CoreEvent.OnManeuver:
            {
                _seq.Enqueue(new Seq().Do(() =>
                {
                    Vector2 c = CenterOf(ev.Subject, ownerPid);
                    _vfx.PlayManeuver(c);
                }));
                break;
            }
            case CoreEvent.OnCounterChange:
            {
                string cname = ev.CounterName ?? "";
                if (string.Equals(cname, "extra_turn", StringComparison.OrdinalIgnoreCase) && ev.Amount > 0)
                {
                    int extraCnt = ev.Amount;
                    _seq.Enqueue(new Seq()
                        .Do(() =>
                        {
                            Vector2 c = Size * 0.5f;
                            _vfx.PlayDimensionShiftGate(c, extraCnt);
                            SpawnBurst(c, 32, 220f, new Color("38BDF8"), 0.85f, -30f, 3.8f);
                            SpawnBurst(c, 24, 180f, new Color("FDE047"), 0.75f, -40f, 3.2f);
                        })
                        .Wait(1.25f));
                }
                else if (string.Equals(cname, "special_win", StringComparison.OrdinalIgnoreCase))
                {
                    _seq.Enqueue(new Seq()
                        .Do(() =>
                        {
                            Vector2 c = Size * 0.5f;
                            _vfx.PlaySpecialWin(c);
                            SpawnBurst(c, 36, 240f, new Color("FACC15"), 0.90f, -40f, 3.6f);
                        })
                        .Wait(1.10f));
                }
                else if (string.Equals(cname, "replace_deck", StringComparison.OrdinalIgnoreCase))
                {
                    _seq.Enqueue(new Seq()
                        .Do(() =>
                        {
                            Vector2 c = Size * 0.5f;
                            _vfx.PlayReplaceDeck(c);
                            SpawnBurst(c, 22, 160f, new Color("F43F5E"), 0.65f, -30f, 3.0f);
                        })
                        .Wait(0.45f));
                }
                else if (string.Equals(cname, "reset_attack", StringComparison.OrdinalIgnoreCase))
                {
                    _seq.Enqueue(new Seq().Do(() => _vfx.PlayResetAttack(CenterOf(ev.Subject, ownerPid))));
                }
                else if (string.Equals(cname, "cost_mod", StringComparison.OrdinalIgnoreCase) && ev.Amount != 0)
                {
                    int delta = ev.Amount;
                    _seq.Enqueue(new Seq().Do(() => _vfx.PlayCostModify(CenterOf(ev.Subject, ownerPid), delta)));
                }
                break;
            }

            case CoreEvent.OnInvoke:
            {
                _seq.Enqueue(new Seq()
                    .Do(() =>
                    {
                        Vector2 c = CenterOf(ev.Subject, ownerPid);
                        _vfx.PlayInvoke(c);
                        SpawnBurst(c, 18, 130f, new Color("38BDF8"), 0.55f, -50f, 3.0f);
                    })
                    .Wait(0.28f));
                break;
            }

            case CoreEvent.OnEnterField:
            {
                // 纹章（CrestArea）入场绝不能当作战场棋子生成替身：仅刷新主战者旁的纹章槽并在槽位播轻光效。
                if (IsCrestEvent(ev))
                {
                    int cPid = ownerPid;
                    long crestSid = sid;
                    _seq.Enqueue(new Seq()
                        .Do(() =>
                        {
                            _field?.QueueRedraw();
                            var sz = GetEffectiveViewportSize();
                            var centers = cPid == (_ctrl?.MyPlayerId ?? 0)
                                ? BattlefieldCanvas.GetAllyCrestCenters(sz)
                                : BattlefieldCanvas.GetEnemyCrestCenters(sz);
                            var list = _ctrl?.Crests(cPid);
                            int idx = 0;
                            if (list != null)
                            {
                                for (int ci = 0; ci < list.Count; ci++)
                                    if (list[ci].EntityId == crestSid) { idx = ci; break; }
                            }
                            if (centers.Length > 0)
                                SpawnBurst(centers[Math.Min(idx, centers.Length - 1)], 10, 55f, SvWbTheme.AccentGold, 0.40f, -20f, 2.2f);
                        })
                        .Wait(0.16f));
                    break;
                }

                // 入队瞬间先将随从设为隐身预备态（Alpha = 0）并记入待入场集合，
                // 让同排旧随从先钉在原位，等到真正轮到本段入场时再一边滑开让位一边现身！
                // 若该随从在本批次内入场后又立刻离场（如久苑爆能强化），先在独立槽位建视觉替身再演入场！
                bool isEphemeral = sid >= 0 && ephemeralIds != null && ephemeralIds.Contains(sid);
                if (isEphemeral)
                    EnsureDyingProxy(sid, ev.Subject);
                if (sid >= 0)
                {
                    _pendingEnterIds.Add(sid);
                    _anims.PrepareEnter(sid, BoardUnitWidget.UnitH);
                }

                _seq.Enqueue(new Seq()
                    .Do(() =>
                    {
                        if (sid >= 0) _pendingEnterIds.Remove(sid);
                        TriggerBoardReflow(ownerPid);
                        Vector2 c = CenterOf(ev.Subject, ownerPid);
                        _vfx.PlayEnterField(c);
                        SpawnBurst(c + new Vector2(0f, BoardUnitWidget.UnitH * 0.4f),
                                   12, 95f, new Color("A5B4FC"), 0.45f, -40f, 2.6f);
                        if (sid >= 0) _anims.PlayEnter(sid, BoardUnitWidget.UnitH);
                    })
                    .Wait(0.24f));
                break;
            }

            case CoreEvent.OnCardBurned:
            {
                bool isMine = ev.PlayerId < 0 || ev.PlayerId == _ctrl.MyPlayerId;
                bool revealFace = isMine || _ctrl.GodView;
                var burnedDef = revealFace
                    ? (ev.Subject?.Snapshot?.Def ?? _ctrl.State.CardDefOf(ev.Subject?.Snapshot?.CardId ?? 0))
                    : null;
                if (revealFace && burnedDef == null)
                {
                    _seq.Enqueue(new Seq().Do(() => _rightCol?.QueueRedraw()).Wait(0.18f));
                }
                else
                {
                    _seq.Enqueue(BuildCardBurnedSeq(burnedDef, isMine, revealFace));
                }
                break;
            }

            case CoreEvent.OnDraw:
            {
                // 只有我方抽牌才播「飞进手牌区」的动画。
                // 先将刚抽到的牌记入 _pendingDrawIds 暂不显现在手牌中，待飞入动画落地后再销账并 RebuildHand，
                // 彻底根除「牌先瞬移到手上再播抽牌动画」的视觉穿帮。
                bool isMine = ev.PlayerId < 0 || ev.PlayerId == _ctrl.MyPlayerId;

                if (isMine)
                {
                    long drawnSid = sid;
                    if (drawnSid >= 0) _pendingDrawIds.Add(drawnSid);
                    _seq.Enqueue(new Seq()
                        .Then(CreateDrawFlyIn())
                        .Do(() =>
                        {
                            if (drawnSid >= 0) _pendingDrawIds.Remove(drawnSid);
                            RebuildHand();
                        }));
                }
                else
                {
                    // 敌方抽牌：只在屏幕右上（敌方牌库计数）给一个轻微提示
                    _seq.Enqueue(new Seq()
                        .Do(() => _rightCol?.QueueRedraw())
                        .Wait(0.12f));
                }
                break;
            }

            case CoreEvent.TurnStart:
            {
                int tPid = ev.PlayerId >= 0 ? ev.PlayerId : (_ctrl?.State?.ActivePlayer ?? 0);
                int tNum = _ctrl?.State?.PlayerTurnNumber(tPid) ?? 1;
                bool isMyTurnStart = tPid == (_ctrl?.MyPlayerId ?? 0);
                string mainTitle = isMyTurnStart ? "YOUR TURN" : "ENEMY TURN";
                string subTitle = isMyTurnStart ? $"第 {tNum} 回合 · 我方回合" : $"第 {tNum} 回合 · 敌方回合";
                if (_ctrl?.IsReplayMode == true || _ctrl?.IsDirectorMode == true)
                {
                    string who = tPid == 0 ? (_myDeck?.Name ?? "玩家 0") : (_foeDeck?.Name ?? "玩家 1");
                    mainTitle = $"TURN {tNum}";
                    subTitle = $"{who} 的回合";
                }
                Color accent = isMyTurnStart ? SvWbTheme.AccentGold : new Color("F43F5E");
                _seq.Enqueue(new Seq()
                    .Do(() =>
                    {
                        _rightCol?.QueueRedraw();
                        _vfx.PlayTurnBanner(mainTitle, subTitle, accent, 0.72f);
                    })
                    .Wait(0.32f));
                break;
            }

            case CoreEvent.TurnEnd:
            {
                int tPid = ev.PlayerId >= 0 ? ev.PlayerId : (_ctrl?.State?.ActivePlayer ?? 0);
                bool isMyTurnEnd = tPid == (_ctrl?.MyPlayerId ?? 0);
                Color accent = isMyTurnEnd ? SvWbTheme.AccentCyan : new Color("94A3B8");
                _seq.Enqueue(new Seq()
                    .Do(() =>
                    {
                        _rightCol?.QueueRedraw();
                        _vfx.PlayTurnBanner("TURN END", "回合结束", accent, 0.44f);
                    })
                    .Wait(0.20f));
                break;
            }

            case CoreEvent.OnTransform:
                _seq.Enqueue(new Seq()
                    .Do(() => _vfx.PlayTransform(CenterOf(ev.Subject, ownerPid)))
                    .Wait(0.16f));
                break;

            // 第三层（阻塞性动画）：进化与超进化标记 MarkBlocking(true)！
            // 一旦进入队列，IsInputBlocked 立即为 true，玩家必须等待进化动画播完才能继续操作！
            case CoreEvent.OnEvolve:
                // 后端已结算 +2/+2，但翻面动画还排在队列里。
                // 先挂进「未播进化」账本，棋子保持进化前的外框与身材。
                if (sid >= 0) _pendingEvolveVisual.Add(sid);

                _seq.Enqueue(new Seq()
                    .MarkBlocking(true)
                    .Do(() =>
                    {
                        // 192 号文档 3-A：CenterOf 给的是**新槽位**中心，
                        // 但进化动画第 0 帧棋子还停在旧槽位（LayoutOffset 未走完），
                        // 不补这份偏移，金色光柱会劈在旁边的空地上。
                        Vector2 c = CenterOf(ev.Subject, ownerPid)
                                   + (sid >= 0 ? _anims.MotionOf(sid).LayoutOffset : Vector2.Zero);
                        _vfx.PlayEvolve(c, false);
                        SpawnBurst(c, 26, 170f, new Color("F59E0B"), 0.65f, -30f, 3.2f);
                        if (sid >= 0)
                        {
                            // 翻面开始的这一刻才切换成进化态：金框与身材同帧到位。
                            _pendingEvolveVisual.Remove(sid);
                            ApplyMotionsToWidgets();
                            bool hasPendingEnter = _ctrl != null && _ctrl.Board(ownerPid).Any(u => _pendingEnterIds.Contains(u.EntityId));
                            _anims.PlayEvolve(sid, false, keepPinnedLayout: hasPendingEnter);
                        }
                    })
                    .Wait(0.58f));
                break;

            case CoreEvent.OnSuperEvolve:
                if (sid >= 0) _pendingEvolveVisual.Add(sid);

                _seq.Enqueue(new Seq()
                    .MarkBlocking(true)
                    .Do(() =>
                    {
                        Vector2 c = CenterOf(ev.Subject, ownerPid)
                                   + (sid >= 0 ? _anims.MotionOf(sid).LayoutOffset : Vector2.Zero);
                        _vfx.PlayEvolve(c, true);
                        SpawnBurst(c, 32, 200f, new Color("C084FC"), 0.70f, -40f, 3.5f);
                        if (sid >= 0)
                        {
                            _pendingEvolveVisual.Remove(sid);
                            ApplyMotionsToWidgets();
                            bool hasPendingEnter = _ctrl != null && _ctrl.Board(ownerPid).Any(u => _pendingEnterIds.Contains(u.EntityId));
                            _anims.PlayEvolve(sid, true, keepPinnedLayout: hasPendingEnter);
                        }
                    })
                    .Wait(0.58f));
                break;
        }
    }

    /// <summary>敌方手牌区中心（顶部约 (265,4) 起的一排牌背）。</summary>
    private Vector2 EnemyHandAnchor()
    {
        var vp = GetEffectiveViewportSize();
        float sx = vp.X / 1280f;
        return new Vector2(265f * sx, 48f * (vp.Y / 720f));
    }

    /// <summary>
    /// 敌方出牌：一张牌背从敌方手牌区微微抬起并放大。
    ///
    /// 敌方手牌是盖着的，所以用牌背表现；停 1 秒由外层 Seq.Wait 负责。
    /// </summary>
    /// <summary>
    /// 在顶层 _overlayLayer 上创建攻击冲撞替身。
    ///
    /// 为什么不用原座位的棋子直接位移：
    /// 攻击者可能在这一击里被打死，RebuildBoards 会当场把它的控件删掉，
    /// 等动画播到时场上已经没有那个控件了 —— 表现就是「对着空气播」。
    /// 另外 _boardFoe 的层级在主战者与手牌之下，往下冲撞会钻到别的东西背面。
    /// 因此在 ZIndex 62 的浮层上另起一个替身，无论生死敌我都稳定可见。
    ///
    /// 三段：后仰蓄力 -> 高速俯冲 -> 弹回原位。
    /// </summary>
    private Anim CreateAttackLungeAnim(
        long atkId, EntityRef? atkRef, int atkPid,
        EntityRef? defRef, int defPid)
    {
        BoardUnitWidget actor = null;
        Vector2 startTopLeft = Vector2.Zero;
        Vector2 initialLift = Vector2.Zero;
        float initialScale = 1f;
        Vector2 targetDelta = Vector2.Zero;
        bool hitFired = false;

        void SetStationaryVisible(bool vis)
        {
            // 只隐藏绘制，绝不改 Visible：
            // HBoxContainer 见到子节点不可见会立刻把其余兄弟挤压重排，
            // 表现就是「一个随从攻击，其他随从瞬间位移」。
            foreach (var wd in BoardUnitsOf(_boardAlly).Concat(BoardUnitsOf(_boardFoe)))
                if (wd.Entity != null && wd.Entity.EntityId == atkId) wd.SuppressDraw = !vis;
            if (_dyingProxies.TryGetValue(atkId, out var dp) && IsInstanceValid(dp))
                dp.SuppressDraw = !vis;
        }

        return new Anim(0.34f, Ease.Linear, v =>
        {
            if (actor == null)
            {
                // 第一帧才建节点：入队时建会让多段动画同时抢同一个位置。
                RuntimeEntity ent = null;
                if (!_lastBoardEntities.TryGetValue(atkId, out ent) && atkRef?.Snapshot != null)
                {
                    var sn = atkRef.Value.Snapshot;
                    var df = sn.Def ?? _ctrl.State.CardDefOf(sn.CardId);
                    if (df != null)
                    {
                        ent = new RuntimeEntity
                        {
                            EntityId = sn.EntityId,
                            EntrySerial = sn.EntrySerial,
                            Def = df,
                            PlayerId = sn.PlayerId,
                            Attack = sn.Attack,
                            Life = Math.Max(1, sn.Life),
                            MaxLife = sn.MaxLife,
                            Cost = sn.Cost,
                            IsEvolved = sn.IsEvolved,
                            IsSuperEvolved = sn.IsSuperEvolved,
                        };
                    }
                }
                if (ent?.Def == null || _overlayLayer == null) return;

                var curMotion = _anims.MotionOf(atkId);
                Vector2 atkLayout = curMotion.LayoutOffset;
                initialLift = curMotion.Offset;
                initialScale = Mathf.Max(1f, curMotion.Scale);
                long defId = defRef?.EntityId ?? -1;
                Vector2 defLayout = (defId >= 0 && defRef?.Snapshot?.Zone == ZoneRef.Board)
                    ? _anims.MotionOf(defId).LayoutOffset : Vector2.Zero;
                Vector2 atkCenter = CenterOf(atkRef, atkPid) + atkLayout;
                Vector2 defCenter = CenterOf(defRef, defPid) + defLayout;
                startTopLeft = (_unitTops.TryGetValue(atkId, out var tl)
                    ? tl
                    : atkCenter - atkLayout - new Vector2(BoardUnitWidget.UnitW * 0.5f,
                                                          BoardUnitWidget.UnitH * 0.5f)) + atkLayout;
                targetDelta = defCenter - atkCenter;

                actor = new BoardUnitWidget();
                actor.Setup(ent, false, false);
                actor.VisualLifeOffset = _pendingLifeDelta.GetValueOrDefault(atkId, 0);
                actor.MouseFilter = MouseFilterEnum.Ignore;
                actor.Position = startTopLeft + initialLift;
                actor.Scale = new Vector2(initialScale, initialScale);
                actor.ZIndex = 62;
                _overlayLayer.AddChild(actor);

                _hiddenAttackingIds.Add(atkId);
                SetStationaryVisible(false);
            }

            if (!IsInstanceValid(actor)) return;

            // 攻击中途若发生板面重排，实时跟随攻击者当前视觉槽位，确保落地像素与本体严丝合缝
            if (_unitTops.TryGetValue(atkId, out var liveTop))
                startTopLeft = liveTop + _anims.MotionOf(atkId).LayoutOffset;

            Vector2 offset;
            float scale;
            var dir = targetDelta.Length() > 0.01f ? targetDelta.Normalized() : Vector2.Zero;
            if (v < 0.25f)
            {
                float k = Ease.OutQuad(v / 0.25f);
                offset = initialLift.Lerp(initialLift - dir * 18f, k);
                scale = Mathf.Lerp(initialScale, 1.12f, k);
            }
            else if (v < 0.52f)
            {
                float k = Ease.InQuad((v - 0.25f) / 0.27f);
                Vector2 windup = initialLift - dir * 18f;
                offset = windup.Lerp(targetDelta * 0.84f, k);
                scale = 1.12f + 0.06f * k;
            }
            else
            {
                if (!hitFired)
                {
                    hitFired = true;
                    long defId = defRef?.EntityId ?? -1;
                    Vector2 atkC = CenterOf(atkRef, atkPid) + _anims.MotionOf(atkId).LayoutOffset;
                    Vector2 defC = CenterOf(defRef, defPid)
                        + ((defId >= 0 && defRef?.Snapshot?.Zone == ZoneRef.Board)
                            ? _anims.MotionOf(defId).LayoutOffset : Vector2.Zero);
                    _vfx?.PlayAttackLunge(null, atkC, defC);
                }
                float k = Ease.OutCubic((v - 0.52f) / 0.48f);
                offset = targetDelta * (0.84f * (1f - k));
                scale = 1.18f - 0.18f * k;
            }

            // 194 号文档 缺陷 1：冲锋这 0.34 秒里必须实时同步视觉账本。
            //
            // 早先只在创建时设了一次 VisualLifeOffset，
            // 之后 _pendingLifeDelta 变了替身棋子也不刷新 ——
            // 表现为血量显示滞后，撞上去那一刻才突然跳到正确值。
            if (actor != null && IsInstanceValid(actor))
            {
                actor.VisualLifeOffset = _pendingLifeDelta.GetValueOrDefault(atkId, 0);
                actor.VisualAttackOffset = _pendingAtkDelta.GetValueOrDefault(atkId, 0);
            }

            actor.Position = startTopLeft + offset;
            actor.Scale = new Vector2(scale, scale);
        }, () =>
        {
            if (actor != null && IsInstanceValid(actor)) actor.QueueFree();
            _hiddenAttackingIds.Remove(atkId);
            _anims.ClearAimingPeak(atkId);
            SetStationaryVisible(true);
            // 立刻把 ClearAimingPeak 后的 (0,0,Scale=1) 同步到本体控件，杜绝当帧本体还在浮空位闪一下再瞬移落回
            ApplyMotionsToWidgets();
        });
    }

    /// <summary>
    /// 敌方出牌：从我方手牌区方向飞出一张**完整正面卡**，停留 1 秒后淡出。
    ///
    /// 节点必须在轮到这一段播放时才创建 ——
    /// 入队时创建会让连续出牌的几张卡同时抢同一个起点，
    /// 而且 CreateEnemyPlayOut 在入队那一刻读坐标时第一段还没跑，拿到的是起点。
    /// </summary>
    private Seq BuildEnemyPlayCardSeq(ShadowverseFan.KernelV3.Ast.CardDef def, bool fromAllySide = false)
    {
        CardVisualWidget widget = null;
        Vector2 from = Vector2.Zero;
        Vector2 showPos = Vector2.Zero;

        return new Seq()
            .Then(new Anim(0.28f, Ease.OutCubic, v =>
            {
                if (widget == null && _overlayLayer != null)
                {
                    if (fromAllySide)
                    {
                        var vp = GetEffectiveViewportSize();
                        from = new Vector2(vp.X * 0.5f - 69f, vp.Y - 196f);
                        showPos = from + new Vector2(0f, -84f);
                    }
                    else
                    {
                        from = EnemyHandAnchor();
                        showPos = from + new Vector2(0f, 68f);
                    }

                    widget = new CardVisualWidget();
                    widget.Setup(def, _ctrl.Store.CardPrinter, showCopyPips: false);
                    widget.SetCardSize(138f, 182f);
                    widget.MouseFilter = MouseFilterEnum.Ignore;
                    widget.Position = from;
                    widget.ZIndex = 64;
                    _overlayLayer.AddChild(widget);
                }
                if (widget == null || !IsInstanceValid(widget)) return;
                widget.Position = from.Lerp(showPos, v);
                widget.Scale = Vector2.One * (0.85f + 0.15f * v);
                widget.Modulate = new Color(1, 1, 1, v);
            }))
            // 停留时长：出牌卡面亮多久再淡出。
            .Wait(0.70f)
            .Then(new Anim(0.24f, Ease.InCubic, v =>
            {
                if (widget == null || !IsInstanceValid(widget)) return;
                float exitDy = fromAllySide ? -24f : -28f;
                widget.Position = showPos.Lerp(showPos + new Vector2(0f, exitDy), v);
                widget.Modulate = new Color(1, 1, 1, 1f - v);
            }, () =>
            {
                if (widget != null && IsInstanceValid(widget)) widget.QueueFree();
            }));
    }
    /// <summary>爆牌动画：我方（或上帝视角）展示具体卡面，敌方实战严守战争迷雾只展示暗面卡背并燃成火星烧毁。</summary>
    private Seq BuildCardBurnedSeq(ShadowverseFan.KernelV3.Ast.CardDef def, bool isMine, bool revealFace)
    {
        Control widget = null;
        Label badge = null;
        Vector2 from = Vector2.Zero;
        Vector2 showPos = Vector2.Zero;
        bool burnBurstFired = false;

        return new Seq()
            .Then(new Anim(0.24f, Ease.OutCubic, v =>
            {
                if (widget == null && _overlayLayer != null)
                {
                    var vp = GetEffectiveViewportSize();
                    float cardW = 132f, cardH = 176f;
                    from = isMine
                        ? new Vector2(vp.X - 40f, vp.Y - cardH - 72f)
                        : new Vector2(vp.X - 40f, 72f);
                    showPos = isMine
                        ? new Vector2(vp.X - cardW - 140f, vp.Y - cardH - 130f)
                        : new Vector2(vp.X - cardW - 140f, 118f);

                    if (revealFace && def != null)
                    {
                        var cv = new CardVisualWidget();
                        cv.Setup(def, _ctrl.Store.CardPrinter, showCopyPips: false);
                        cv.SetCardSize(cardW, cardH);
                        widget = cv;
                    }
                    else
                    {
                        // 敌方爆牌：仅展示暗面卡背，不公开任何卡图/卡名/费用信息
                        var back = new Panel
                        {
                            CustomMinimumSize = new Vector2(cardW, cardH),
                            Size = new Vector2(cardW, cardH),
                        };
                        var sb = new StyleBoxFlat
                        {
                            BgColor = new Color("4A1D24"),
                            BorderColor = new Color("D4AF37"),
                            BorderWidthLeft = 3,
                            BorderWidthRight = 3,
                            BorderWidthTop = 3,
                            BorderWidthBottom = 3,
                            CornerRadiusTopLeft = 8,
                            CornerRadiusTopRight = 8,
                            CornerRadiusBottomLeft = 8,
                            CornerRadiusBottomRight = 8,
                        };
                        back.AddThemeStyleboxOverride("panel", sb);
                        var emblem = new Label
                        {
                            Text = "◆",
                            HorizontalAlignment = HorizontalAlignment.Center,
                            VerticalAlignment = VerticalAlignment.Center,
                            Size = new Vector2(cardW, cardH),
                            MouseFilter = MouseFilterEnum.Ignore,
                        };
                        emblem.AddThemeFontSizeOverride("font_size", 42);
                        emblem.AddThemeColorOverride("font_color", new Color("FDE68A", 0.78f));
                        back.AddChild(emblem);
                        widget = back;
                    }
                    widget.MouseFilter = MouseFilterEnum.Ignore;
                    widget.Position = from;
                    widget.ZIndex = 66;
                    _overlayLayer.AddChild(widget);

                    badge = new Label
                    {
                        Text = isMine ? "我方爆牌！" : "敌方爆牌！",
                        HorizontalAlignment = HorizontalAlignment.Center,
                        Size = new Vector2(cardW + 24f, 26f),
                        Position = new Vector2(-12f, -30f),
                        MouseFilter = MouseFilterEnum.Ignore,
                    };
                    badge.AddThemeFontSizeOverride("font_size", 16);
                    badge.AddThemeColorOverride("font_color", new Color("FCA5A5"));
                    badge.AddThemeColorOverride("font_outline_color", new Color("450A0A"));
                    badge.AddThemeConstantOverride("outline_size", 4);
                    widget.AddChild(badge);
                }
                if (widget == null || !IsInstanceValid(widget)) return;
                widget.Position = from.Lerp(showPos, v);
                widget.Scale = Vector2.One * (0.80f + 0.22f * v);
                widget.Modulate = new Color(1f, 1f, 1f, v);
            }))
            .Wait(0.42f)
            .Then(new Anim(0.32f, Ease.InCubic, v =>
            {
                if (widget == null || !IsInstanceValid(widget)) return;
                if (!burnBurstFired)
                {
                    burnBurstFired = true;
                    Vector2 center = showPos + new Vector2(66f, 88f);
                    SpawnBurst(center, 22, 145f, new Color("F97316"), 0.55f, -55f, 3.2f);
                    SpawnBurst(center, 14, 110f, new Color("EF4444"), 0.48f, -40f, 2.6f);
                    _rightCol?.QueueRedraw();
                }
                widget.Position = showPos + new Vector2(0f, -18f * v);
                widget.Scale = Vector2.One * (1.02f - 0.22f * v);
                // 炽红灼烧渐变 + 灰烬消散
                widget.Modulate = new Color(1.0f, 1.0f - 0.65f * v, 1.0f - 0.85f * v, 1f - v);
            }, () =>
            {
                if (widget != null && IsInstanceValid(widget)) widget.QueueFree();
            }));
    }

    private Anim CreateDrawFlyIn()
    {
        if (_overlayLayer == null)
            return new Anim(0f, Ease.Linear, _ => { });

        var vp = GetEffectiveViewportSize();
        var card = new PanelContainer();
        card.AddThemeStyleboxOverride("panel", SvWbTheme.MakePanelBox(
            new Color("1A2438"), SvWbTheme.AccentCyan, 8, 2, 10));
        card.Size = new Vector2(64, 88);
        var from = new Vector2(vp.X + 20f, vp.Y - 124f);
        var to = new Vector2(vp.X - 160f, vp.Y - 110f);
        card.Position = from;
        card.MouseFilter = MouseFilterEnum.Ignore;
        card.ZIndex = 57;
        _overlayLayer.AddChild(card);

        return new Anim(0.22f, Ease.OutCubic, v =>
        {
            if (!IsInstanceValid(card)) return;
            card.Position = from.Lerp(to, v);
            card.Modulate = new Color(1, 1, 1, 1f - Mathf.Max(0f, (v - 0.7f) / 0.3f));
        }, () => { if (IsInstanceValid(card)) card.QueueFree(); });
    }

    private static IEnumerable<BoardUnitWidget> BoardUnitsOf(Node container)
    {
        if (container == null) yield break;
        foreach (var child in container.GetChildren())
        {
            if (child is BoardUnitWidget w) { yield return w; continue; }
            foreach (var sub in BoardUnitsOf(child)) yield return sub;
        }
    }

    /// <summary>返回棋子包含 LayoutOffset 后的真实可见全局矩形（不改写 HBoxContainer 的 Position）。</summary>
    private static Rect2 VisualGlobalRect(BoardUnitWidget w)
    {
        var r = w.GetGlobalRect();
        r.Position += w.Motion.LayoutOffset;
        return r;
    }

    /// <summary>同步战场棋子的选中态，使点击棋子时立刻出现/消失底部金菱箭头。</summary>
    private void SyncBoardSelection()
    {
        long boundId = (_actionPanel != null && _actionPanel.Visible
                        && _actionPanel.BoundEntity != null
                        && _actionPanel.BoundEntity.Zone == ZoneRef.Board)
            ? _actionPanel.BoundEntity.EntityId : -1;
        void SyncIn(Node container)
        {
            if (container == null || !IsInstanceValid(container)) return;
            foreach (var w in BoardUnitsOf(container))
                if (IsInstanceValid(w))
                    w.SetSelected(boundId >= 0 && w.Entity != null && w.Entity.EntityId == boundId);
        }
        SyncIn(_boardAlly);
        SyncIn(_boardFoe);
    }

    private void ApplyMotionsToWidgets()
    {
        ApplyMotionsIn(_boardAlly);
        ApplyMotionsIn(_boardFoe);

        foreach (var kv in _dyingProxies)
        {
            if (IsInstanceValid(kv.Value))
            {
                kv.Value.ApplyMotion(_anims.MotionOf(kv.Key));
                kv.Value.VisualLifeOffset = _pendingLifeDelta.GetValueOrDefault(kv.Key, 0);
                kv.Value.HideEvolveVisual = _pendingEvolveVisual.Contains(kv.Key);
            }
        }

        // 主战者的盾牌同样要延后跳变
        if (_allyLeader?.Leader != null)
            _allyLeader.VisualLifeOffset =
                _pendingLifeDelta.GetValueOrDefault(_allyLeader.Leader.EntityId, 0);
        if (_foeLeader?.Leader != null)
            _foeLeader.VisualLifeOffset =
                _pendingLifeDelta.GetValueOrDefault(_foeLeader.Leader.EntityId, 0);
    }

    private void ApplyMotionsIn(Node container)
    {
        if (container == null || _anims == null) return;
        foreach (var w in BoardUnitsOf(container))
        {
            if (w.Entity == null) continue;
            w.ApplyMotion(_anims.MotionOf(w.Entity.EntityId));

            // 视觉血量 / 进化延迟：账本上是「已扣但未播」的部分
            w.VisualAttackOffset = _pendingAtkDelta.GetValueOrDefault(w.Entity.EntityId, 0);
            w.VisualLifeOffset = _pendingLifeDelta.GetValueOrDefault(w.Entity.EntityId, 0);
            w.HideEvolveVisual = _pendingEvolveVisual.Contains(w.Entity.EntityId);
            w.HideBarrierVisual = _pendingBarrierVisual.Contains(w.Entity.EntityId);

            // 不再用控件的实时坐标回写 _unitTops / _unitCenters。
            //
            // RebuildBoards 刚把棋子塞进 HBoxContainer 的同一帧里，
            // Godot 还没排版，所有 w.GlobalPosition 都是 (0,0)/(容器左上角)，
            // 这一段会把 ComputeSlotTopLeft 算出的确定坐标全覆盖成容器原点 ——
            // 攻击动画据此算出的位移就变成从屏幕左上角飞出去。
            // 坐标一律只信 ComputeSlotTopLeft。
        }
    }

    private void SpawnBurst(Vector2 globalPos, int count, float spread, Color tint,
                            float life = 0.7f, float gravity = 60f, float size = 3.2f)
    {
        if (_overlayLayer == null) return;
        var b = new ParticleBurst();
        _overlayLayer.AddChild(b);
        b.Setup(globalPos, count, spread, tint, life, gravity, size);
    }

    private void SpawnDamageFloat(Vector2 center, int amount, bool heal)
    {
        if (amount == 0 || _overlayLayer == null) return;
        var f = new DamageFloat();
        _overlayLayer.AddChild(f);
        f.Setup(amount, center, heal);
    }

    /// <summary>
    /// 拖拽攻击时刷新所有敌方单位的目标态。
    ///
    /// 合法目标亮绯红呼吸框；非法目标在鼠标悬停时画红叉并给出原因。
    /// 原因来自 Combat.CanAttack 的具体拒绝理由，不是笼统的「不能攻击」。
    /// </summary>
    private void RefreshAttackTargetStates(Vector2 pointer)
    {
        if (_attacker == null || _ctrl == null) return;

        HashSet<long> legal = null;
        try { legal = _ctrl.LegalAttackTargets(_attacker); }
        catch { }

        // 命中判定用控件真实矩形，不用 _unitCenters 的距离：
        // _unitCenters 是上一帧的缓存，已阵亡随从的残留坐标会让判定飘到空地。
        BoardUnitWidget hoveredW = null;
        foreach (var wd in BoardUnitsOf(_boardFoe))
        {
            if (wd.Entity == null || !IsInstanceValid(wd)) continue;
            if (VisualGlobalRect(wd).HasPoint(pointer)) { hoveredW = wd; break; }
        }
        long hoveredId = hoveredW?.Entity?.EntityId ?? -1;
        bool hoverLeader = _foeLeader != null && IsInstanceValid(_foeLeader)
                           && _foeLeader.GetGlobalRect().HasPoint(pointer);

        foreach (var wd in BoardUnitsOf(_boardFoe))
        {
            var e = wd.Entity;
            if (e == null) continue;
            bool isLegal = legal != null && legal.Contains(e.EntityId);
            bool hover = e.EntityId == hoveredId;
            string reason = null;
            if (!isLegal && hover)
            {
                try
                {
                    _ctrl.Runner.Combat.CanAttack(_attacker, e, out string why);
                    reason = why;
                }
                catch { reason = "不可攻击"; }
            }
            wd.SetAttackTargetState(isLegal, hover, reason);
        }

        // 敌方主战者
        if (_foeLeader != null)
        {
            int lid = _ctrl.State?.Players[1].Leader?.EntityId ?? -1;
            bool isLegal = legal != null && legal.Contains(lid);
            bool hover = hoverLeader;
            string reason = null;
            if (!isLegal && hover)
            {
                try
                {
                    _ctrl.Runner.Combat.CanAttack(_attacker, _ctrl.State.Players[1].Leader, out string why);
                    reason = why;
                }
                catch { reason = "不可攻击"; }
            }
            _foeLeader.SetAttackTargetState(isLegal, hover, reason);
        }
    }

    /// <summary>拖拽结束时把所有单位的目标态清空。</summary>
    private void ClearAttackTargetStates()
    {
        foreach (var wd in BoardUnitsOf(_boardFoe)) wd.SetAttackTargetState(false, false);
        _foeLeader?.SetAttackTargetState(false, false);
    }
    private void ReleaseAttack(Vector2 screenPos)
    {
        // 必须在最前面清态：玩家拖起来又松手取消时，敌方身上的红框/准星
        // 没有这一句就永远留在屏幕上。
        ClearAttackTargetStates();

        _field.IsDraggingAttack = false;
        _field.QueueRedraw();

        if (_attacker == null)
        {
            _anims.ReleaseAimingSmooth();
            return;
        }

        // 只有在阻塞状态（IsInputBlocked）下才拒绝攻击；
        // 普通非阻塞动画播放期间完全允许发起攻击，攻击动画会自动排进 _seq 尾部！
        if (IsInputBlocked)
        {
            _attacker = null;
            _anims.ReleaseAimingSmooth();
            RebuildBoards();
            return;
        }

        var atk = _attacker;
        _attacker = null;

        var legal = _ctrl.LegalAttackTargets(atk);

        var foeLeader = _ctrl.Leader(1 - _ctrl.MyPlayerId);
        if (foeLeader != null && legal.Contains(foeLeader.EntityId)
            && _foeLeader.GetGlobalRect().HasPoint(screenPos))
        {
            _lastHitBySuperEvolved = atk.IsSuperEvolved;
            if (IsRemote)
            {
                _anims.HoldAimingPeak(atk.EntityId);
                RemoteAttack(atk.EntityId, foeLeader.EntityId);
                return;
            }
            if (_ctrl.TryAttack(atk, foeLeader, out _))
            {
                _anims.HoldAimingPeak(atk.EntityId);
                Rebuild();
                return;
            }
            _anims.ReleaseAimingSmooth();
            return;
        }

        foreach (var w in BoardUnitsOf(_boardFoe))
        {
            if (w.Entity == null) continue;
            if (!VisualGlobalRect(w).HasPoint(screenPos)) continue;
            if (!legal.Contains(w.Entity.EntityId)) continue;

            _lastHitBySuperEvolved = atk.IsSuperEvolved;
            if (IsRemote)
            {
                _anims.HoldAimingPeak(atk.EntityId);
                RemoteAttack(atk.EntityId, w.Entity.EntityId);
                return;
            }
            if (_ctrl.TryAttack(atk, w.Entity, out _))
            {
                _anims.HoldAimingPeak(atk.EntityId);
                Rebuild();
                return;
            }
            _anims.ReleaseAimingSmooth();
            return;
        }

        // 未命中任何合法目标：平滑从浮空态落回原位
        _anims.ReleaseAimingSmooth();
    }

    /// <summary>手牌控件池。数量只跟手牌张数走，不随布局变化重建。</summary>
    private readonly List<CardVisualWidget> _handWidgets = new();
    private Control _handTray;

    private bool IsCrestEvent(VmEvent ev)
    {
        if (ev.Subject == null) return false;
        var snap = ev.Subject.Value.Snapshot;
        if (snap != null && snap.Zone == ZoneRef.CrestArea) return true;
        long eid = ev.Subject.Value.EntityId;
        if (eid >= 0 && _ctrl != null)
        {
            if (_ctrl.Crests(0).Any(c => c.EntityId == eid) || _ctrl.Crests(1).Any(c => c.EntityId == eid))
                return true;
        }
        return false;
    }

    private void RebuildHand()
    {
        if (_handLayer == null || _ctrl == null) return;

        var hand = _ctrl.Hand(_ctrl.MyPlayerId)
            .Where(c => !_pendingDrawIds.Contains(c.EntityId))
            .ToList();
        int n = hand.Count;

        // 先清理已被 QueueFree 的失效控件（防止再战一局重建场景树后残留僵尸引用，导致手牌少画/补抽的牌看不见）
        _handWidgets.RemoveAll(w => w == null || !IsInstanceValid(w));

        // 多退少补：只在手牌张数变化时增删控件。
        // 原来无条件 foreach QueueFree 再 new，展开/收起过渡的 0.15 秒里
        // 每帧都会把全部手牌销毁重建，一秒钟造出上百个控件。
        while (_handWidgets.Count > n)
        {
            var last = _handWidgets[^1];
            _handWidgets.RemoveAt(_handWidgets.Count - 1);
            if (IsInstanceValid(last)) last.QueueFree();
        }
        while (_handWidgets.Count < n)
        {
            var nw = new CardVisualWidget();
            _handLayer.AddChild(nw);
            _handWidgets.Add(nw);
        }

        // 逐张换绑：牌变了才重新 Setup，同一个实体只刷新运行时数值。
        for (int i = 0; i < n; i++)
        {
            var card = hand[i];
            var wd = _handWidgets[i];
            if (!IsInstanceValid(wd)) continue;
            wd.Rebind(card.Def, card, _store.CardPrinter);
            BindHandCardClicks(wd, card);

            // 专题二：按当前 PP 刷新这张手牌的形态与显示费用（决定光圈颜色）。
            var (mode, displayCost) = _ctrl.Runner.EvaluateHandCardPresentation(
                _ctrl.MyPlayerId, card, _ctrl.IsMyTurn && !_ctrl.IsWaitingForInput);
            wd.SetHandPlayState(mode, displayCost);
        }

        LayoutHandWidgetsOnly();
    }

    /// <summary>给手牌控件挂点击与右键回调（先清空再挂，避免复用后叠加）。</summary>
    private void BindHandCardClicks(CardVisualWidget wd, RuntimeEntity card)
    {
        wd.ClearClickHandlers();

        var bound = card;
        wd.OnLeftClick += _ =>
        {
            if (!_seq.Busy && _pending != null && IsInstanceValid(_pending)
                && _pending.TryPickBoardOrHandEntity(bound.EntityId))
                return;

            _actionPanel.ShowForEntity(bound);
            if (!IsInputBlocked && _ctrl.IsInFuseMode && !ReferenceEquals(_ctrl.FuseBaseCard, bound))
            {
                _ctrl.ToggleFuseMaterial(bound);
                _actionPanel.ShowForEntity(_ctrl.FuseBaseCard);
                RebuildHand();
                // RebuildHand 只重排位置，不刷候选高亮 ——
                // 必须补一次 ApplyChoiceHighlightToBoards，否则手牌顶的
                // 「✔ 已选 / ▼ 可选」标记与绿框点了没反应（179 号文档 D3）。
                ApplyChoiceHighlightToBoards();
                return;
            }
            if (IsInputBlocked) return;

            // 若这次按下发生在「缩小态 -> 放大态」那一瞬间，
            // 用按下时按原布局算出的那张牌，而不是重建后正好压在这个位置的牌。
            var pressed = _pressedCard;
            _pressedCard = null;
            _draggingCard = pressed ?? bound;
            _draggingPlay = true;
        };
        wd.OnRightClick += _ => _actionPanel.ShowForEntity(bound);
    }

    /// <summary>
    /// 纯几何重排：只改位置与尺寸，零节点分配。
    ///
    /// 展开/收起的每帧插值走这里，绝不再调 RebuildHand。
    /// </summary>
    private void LayoutHandWidgetsOnly()
    {
        if (_handLayer == null || _ctrl == null) return;

        var hand = _ctrl.Hand(_ctrl.MyPlayerId)
            .Where(c => !_pendingDrawIds.Contains(c.EntityId))
            .ToList();
        int n = hand.Count;

        var vp = GetEffectiveViewportSize();
        float sx = vp.X / DesignW;

        // 手牌尺寸与距窗口底部距离（HandTrayBottomGap = 8px）保持恒定，不随窗口宽度纵向膨胀。
        float t = Ease.OutCubic(Mathf.Clamp(_handAnim, 0f, 1f));
        float cardW = Mathf.Lerp(88f, 138f, t);
        float cardH = Mathf.Lerp(116f, 182f, t);

        // 手牌托盘固定在**右下角、能量点面板正下方**，右边界贴窗口内边距。
        // ⚠ 绝不能用「指令栏左边缘」当右边界：那会把整块手牌向左推 240px，
        // 既改变了原本的版面（手牌跑到战场中间），又把可用宽度压窄到
        // 连 5 张牌都放不下、被迫重叠。
        // 「能量点 +1」按钮被手牌遮住的问题改从**指令栏上移**解决
        // （见 LayoutBattlefield 里 _rightCol 的 Y 偏移）。
        float rightEdge = vp.X - 14f;

        float minLeft = Mathf.Lerp(750f, 420f, t) * sx;
        float maxTrayW = Mathf.Max(220f, rightEdge - minLeft);

        float idealStep = cardW + Mathf.Lerp(4f, 6f, t);
        float neededW = n <= 0 ? 180f : cardW + (n - 1) * idealStep + 20f;
        float trayW = Mathf.Clamp(neededW, 180f, maxTrayW);
        float trayLeft = rightEdge - trayW;
        float bottomY = vp.Y - HandTrayBottomGap;
        float trayH = cardH + 14f;
        float trayTop = bottomY - trayH;

        if (_handTray == null || !IsInstanceValid(_handTray))
        {
            _handTray = new Control { MouseFilter = MouseFilterEnum.Ignore };
            _handLayer.AddChild(_handTray);
        }
        _handTray.Position = new Vector2(trayLeft, trayTop);
        _handTray.Size = new Vector2(trayW, trayH);

        // 记下当前手牌区矩形，供 _Input 判断「按下是否落在手牌区」。
        _handRect = new Rect2(trayLeft, trayTop, trayW, trayH);
        _handHitRects.Clear();

        if (n == 0) return;

        float stepX = n == 1 ? 0f : Mathf.Min(idealStep, (trayW - 20f - cardW) / (n - 1));
        float startX = trayLeft + 10f;
        bool isExpandTransition = Mathf.Abs(_handAnim - (_handExpanded ? 1f : 0f)) > 0.002f;

        var aliveHandIds = new HashSet<long>(n);
        for (int i = 0; i < n && i < _handWidgets.Count; i++)
        {
            var wd = _handWidgets[i];
            if (!IsInstanceValid(wd)) continue;
            long cid = hand[i].EntityId;
            aliveHandIds.Add(cid);
            var targetPos = new Vector2(startX + i * stepX, trayTop + 7f);
            _handTargetPos[cid] = targetPos;
            if (isExpandTransition)
            {
                _handVisualPos[cid] = targetPos;
            }
            else if (!_handVisualPos.ContainsKey(cid))
            {
                // 新落入手牌的卡片：从右侧微偏位置平滑滑入目标槽位
                _handVisualPos[cid] = targetPos + new Vector2(28f, 12f);
            }
            wd.Position = _handVisualPos[cid];
            wd.SetCardSize(cardW, cardH);
            _handHitRects.Add((new Rect2(targetPos, new Vector2(cardW, cardH)), hand[i]));
        }
        // 清理已离开手牌的旧坐标缓存
        if (_handVisualPos.Count > aliveHandIds.Count)
        {
            foreach (var oldId in _handVisualPos.Keys.Where(id => !aliveHandIds.Contains(id)).ToList())
            {
                _handVisualPos.Remove(oldId);
                _handTargetPos.Remove(oldId);
            }
        }
    }

    private void StepHandSmoothLayout(float dt)
    {
        if (_handTargetPos.Count == 0 || _handWidgets.Count == 0 || _handHitRects.Count == 0) return;
        float blend = 1f - Mathf.Exp(-14f * dt);
        int cnt = Math.Min(_handWidgets.Count, _handHitRects.Count);
        for (int i = 0; i < cnt; i++)
        {
            var wd = _handWidgets[i];
            if (!IsInstanceValid(wd) || _handHitRects[i].Card == null) continue;
            long cid = _handHitRects[i].Card.EntityId;
            if (!_handTargetPos.TryGetValue(cid, out var tgt)) continue;
            Vector2 cur = _handVisualPos.TryGetValue(cid, out var prev) ? prev : tgt;
            if (cur.DistanceSquaredTo(tgt) > 0.25f)
            {
                cur = cur.Lerp(tgt, blend);
                _handVisualPos[cid] = cur;
                wd.Position = cur;
            }
            else if (cur != tgt)
            {
                _handVisualPos[cid] = tgt;
                wd.Position = tgt;
            }
        }
    }

    /// <summary>
    /// 离场动画播完后调用：让本侧所有被钉在旧槽位的幸存者滑到新槽位。
    ///
    /// 必须等 RemoveDyingProxy 之后 —— 先看着阵亡者碎裂/击飞播完，
    /// 再让剩下的随从合拢，这才是「先离场、后重排」的观感。
    /// </summary>
    private void TriggerBoardReflow(int playerId)
    {
        if (_ctrl == null || _anims == null) return;
        var ids = _ctrl.Board(playerId).Take(5).Select(e => (long)e.EntityId).ToList();
        _anims.PlayLayoutReflow(ids);
    }

    /// <summary>该点是否落在某个合法候选（棋子 / 主战者）上。</summary>
    private bool HitAnyCandidate(Vector2 at)
    {
        var pending = _ctrl?.EffectivePendingChoice;
        if (pending == null) return false;

        foreach (var id in pending.Candidates)
        {
            foreach (var w in BoardUnitsOf(_boardAlly).Concat(BoardUnitsOf(_boardFoe)))
            {
                if (w.Entity == null || w.Entity.EntityId != id) continue;
                if (w.GetGlobalRect().HasPoint(at)) return true;
            }
            if (_allyLeader?.Leader?.EntityId == id
                && _allyLeader.GetGlobalRect().HasPoint(at)) return true;
            if (_foeLeader?.Leader?.EntityId == id
                && _foeLeader.GetGlobalRect().HasPoint(at)) return true;

            // 手牌候选：如「选择 1 张手牌舍弃」
            foreach (var (rect, card) in _handHitRects)
                if (card != null && card.EntityId == id && rect.HasPoint(at)) return true;
        }
        return false;
    }

    /// <summary>
    /// 按当前已布局的手牌矩形做命中判定。
    ///
    /// 用登记表而不是遍历控件：控件是 Godot 节点，RebuildHand 之后
    /// 到下一帧之前位置尚未刷新，直接读 GlobalPosition 会拿到旧值。
    /// </summary>
    private RuntimeEntity HitTestHandCard(Vector2 at)
    {
        foreach (var (rect, card) in _handHitRects)
        {
            if (rect.HasPoint(at)) return card;
        }
        return null;
    }

    // ---------------------------------------------------------------- 输入

    /// <summary>该屏幕坐标是否落在左上角详情弹窗（含二级历史弹窗）内。</summary>
    // 必须问面板自己的子控件矩形：本类继承 Control，Size.Y 恒为 0，
    // 用 GetGlobalRect() 会把「点在弹窗内」判成窗外，
    // 于是 _Input 先 HidePanel，弹窗里的进化/启动按钮永远点不中。
    private bool IsPointOnActionPanel(Vector2 globalPos)
        => _actionPanel != null && _actionPanel.HasGlobalPoint(globalPos);

    /// <summary>该屏幕坐标是否落在手牌区、场上随从或纹章槽上。</summary>
    private bool IsPointOnAnyCardOrUnit(Vector2 globalPos)
    {
        // 展开态要判是否真的命中了某张手牌：手牌少时托盘里大块是空白，
        // 直接按矩形判会把「点托盘缝隙」也当成点中卡牌，弹窗就关不掉了。
        if (_handExpanded ? HitTestHandCard(globalPos) != null : _handRect.HasPoint(globalPos))
            return true;

        if (_boardAlly != null)
            foreach (var w in BoardUnitsOf(_boardAlly))
                if (IsInstanceValid(w) && w.GetGlobalRect().HasPoint(globalPos)) return true;
        if (_boardFoe != null)
            foreach (var w in BoardUnitsOf(_boardFoe))
                if (IsInstanceValid(w) && w.GetGlobalRect().HasPoint(globalPos)) return true;

        // 双方主战者：点它会打开详情面板，不该同时把手牌收起来。
        if (_allyLeader != null && IsInstanceValid(_allyLeader)
            && _allyLeader.GetGlobalRect().HasPoint(globalPos)) return true;
        if (_foeLeader != null && IsInstanceValid(_foeLeader)
            && _foeLeader.GetGlobalRect().HasPoint(globalPos)) return true;

        // 纹章槽：只认**非空**槽位。空槽点上去是地面，不该豁免 ——
        // 否则每局开头 5 个空槽各自一块 44px 的死区，点哪儿都不收手牌。
        var sz = GetEffectiveViewportSize();
        var allyCenters = BattlefieldCanvas.GetAllyCrestCenters(sz);
        var allyCrests = _ctrl?.Crests(0);
        for (int i = 0; i < allyCenters.Length && allyCrests != null && i < allyCrests.Count; i++)
            if (allyCrests[i] != null && globalPos.DistanceTo(allyCenters[i]) <= 22f) return true;

        var foeCenters = BattlefieldCanvas.GetEnemyCrestCenters(sz);
        var foeCrests = _ctrl?.Crests(1);
        for (int i = 0; i < foeCenters.Length && foeCrests != null && i < foeCrests.Count; i++)
            if (foeCrests[i] != null && globalPos.DistanceTo(foeCenters[i]) <= 22f) return true;

        return false;
    }

    /// <summary>
    /// 手牌收起豁免：命中任一情况说明玩家不是「点空地」，手牌保持展开。
    ///
    /// 没有这个白名单时，点书页、点菜单、选目标、点随从都会被无差别
    /// 收起手牌 —— 玩家只是在操作界面，手牌却一直往下缩。
    /// </summary>
    private bool IsHandCollapseExempt(Vector2 globalPos)
    {
        // 豁免 1：正在选目标（此时点击是游戏输入，不是界面操作）
        if (_ctrl != null && _ctrl.IsWaitingForInput) return true;
        // 豁免 2a：书页统计弹窗正打开时，点它内部任何地方都不收起手牌。
        // 只豁免 52x52 的按钮本身不够 —— 弹窗会盖住大半个屏幕。
        if (_infoModal != null && IsInstanceValid(_infoModal) && _infoModal.Visible) return true;
        // 豁免 2b：右侧指令栏（能量点+1 / 结束回合）。
        // 后手玩家经常展开手牌算费用再点 +1，那一下不该把手牌缩回去。
        if (_rightCol != null && IsInstanceValid(_rightCol)
            && _rightCol.GetGlobalRect().HasPoint(globalPos)) return true;
        // 豁免 2c：左侧书页 / 左上角菜单
        if (_pageBtn != null && IsInstanceValid(_pageBtn)
            && _pageBtn.GetGlobalRect().HasPoint(globalPos)) return true;
        if (_menuBtn != null && IsInstanceValid(_menuBtn)
            && _menuBtn.GetGlobalRect().HasPoint(globalPos)) return true;
        // 豁免 3：正在拖拽攻击，或点在场上单位/纹章/手牌上
        if (_attacker != null) return true;
        if (IsPointOnAnyCardOrUnit(globalPos)) return true;
        // 豁免 4：点在左上角详情弹窗内部
        if (IsPointOnActionPanel(globalPos)) return true;
        return false;
    }

    public override void _Input(InputEvent @event)
    {
        // 死亡/重排动画期间，存活随从由 LayoutOffset 视觉滞留在旧位置：
        // 在 _Input 阶段按 VisualGlobalRect 优先命中屏幕上看到的随从并完整驱动拖拽攻击，
        // 避免 Godot 按未偏移的 HBoxContainer 槽位点空或误点到隔壁随从。
        if (_externalAttackDrag && _attacker != null)
        {
            if (@event is InputEventMouseMotion emm)
            {
                _field.AttackDragCurrent = emm.Position;
                _field.QueueRedraw();
                RefreshAttackTargetStates(emm.Position);
                return;
            }
            if (@event is InputEventMouseButton emb && !emb.Pressed && emb.ButtonIndex == MouseButton.Left)
            {
                _externalAttackDrag = false;
                ReleaseAttack(emb.Position);
                GetViewport().SetInputAsHandled();
                return;
            }
        }
        else if (!IsInputBlocked && _attacker == null && !_draggingPlay
                 && _boardAlly != null && IsInstanceValid(_boardAlly)
                 && @event is InputEventMouseButton amb && amb.Pressed && amb.ButtonIndex == MouseButton.Left)
        {
            foreach (var w in BoardUnitsOf(_boardAlly))
            {
                if (!IsInstanceValid(w) || w.Entity == null) continue;
                if (w.Motion.LayoutOffset.LengthSquared() <= 1f) continue;
                var vr = VisualGlobalRect(w);
                if (!vr.HasPoint(amb.Position)) continue;

                if (_ctrl != null && _ctrl.CanAttackWith(w.Entity))
                {
                    _externalAttackDrag = true;
                    _actionPanel?.HidePanel();
                    SyncBoardSelection();
                    _anims.SetAiming(w.Entity.EntityId);
                    _attacker = w.Entity;
                    _field.IsDraggingAttack = true;
                    _field.AttackDragStart = vr.GetCenter();
                    _field.AttackDragCurrent = amb.Position;
                    _field.QueueRedraw();
                    RefreshAttackTargetStates(amb.Position);
                }
                else
                {
                    _actionPanel?.ShowForEntity(w.Entity);
                    SyncBoardSelection();
                }
                GetViewport().SetInputAsHandled();
                return;
            }
        }

        if (@event is InputEventMouseMotion mm && _draggingPlay && _draggingCard != null)
        {
            _dragTarget = mm.Position;

            const float PLAY_THRESHOLD = 20f;
            if (!_dragFollow && mm.Position.Y < PlayLineY - PLAY_THRESHOLD)
                BeginDragFollow();
            return;
        }

        // ---- 发动前预选：右键或点空白处取消 ----
        //
        // 只对 CanCancel 的挂起有效：那意味着卡还没上场、PP/EP 还没扣，
        // 取消是零成本的。结算中必选（已抽牌 / 已发现）不允许反悔。
        if (_ctrl != null && _ctrl.CanCancelPending)
        {
            if (@event is InputEventMouseButton rmb
                && rmb.Pressed && rmb.ButtonIndex == MouseButton.Right)
            {
                // 网络上行统一由 Controller 收敛（179 号文档 暗坑二）：
                // CancelPendingChoice 在客机分支里已经发过一次 CancelPending，
                // 这里再发一次会在同一微秒向房主灌两包 ACTION|CancelPending，
                // 权威端第二包必然被丢弃，只留下并发抖动与日志脏数据。
                _ctrl.CancelPendingChoice();
                Rebuild();
                GetViewport().SetInputAsHandled();
                return;
            }

            if (@event is InputEventMouseButton lmb
                && lmb.Pressed && lmb.ButtonIndex == MouseButton.Left)
            {
                // 点在模式弹窗 / 查看战场 / 多选确认按钮上时交给控件自己处理。
                // _Input 先于 GuiInput 执行，不先让一步的话，
                // 预选阶段任何模式都点不了，一点就被当成「点空白取消」。
                if (_pending != null && IsInstanceValid(_pending)
                    && _pending.IsPointOnOverlayUi(lmb.GlobalPosition))
                    return;

                // 191 号文档 问题 4：预选阶段点空白必须能放弃本次进化/出牌。
                //
                // 选目标：点在非候选目标上 = 放弃。
                // 选模式：点在弹窗 UI **之外**的暗区 = 放弃（点在弹窗内交给控件）。
                //   早先只处理了 SelectTarget，进化带模式抉择时点空白毫无反应，
                //   玩家只能被迫做出选择，无法反悔。
                // 客机模式本地不跑 VM，Runner 里永远空；必须读远端快照带来的那一份。
                var pc = _ctrl.EffectivePendingChoice;
                bool onTarget = pc != null && pc.Kind == ChoiceKind.SelectTarget
                                && HitAnyCandidate(lmb.GlobalPosition);
                bool cancelOnBlank = pc != null
                    && (pc.Kind == ChoiceKind.SelectTarget
                        // 模式抉择：只要没点在挂起弹窗的 UI 上就算点空白
                        || pc.Kind == ChoiceKind.SelectMode);
                if (cancelOnBlank && !onTarget)
                {
                    // 同上：发包由 Controller 统一负责，不在这里重复。
                    _ctrl.CancelPendingChoice();
                    Rebuild();
                    GetViewport().SetInputAsHandled();
                    return;
                }
            }
        }


        if (@event is not InputEventMouseButton mb || mb.ButtonIndex != MouseButton.Left) return;

        // ---- 左上角详情弹窗消隐 ----
        //
        // 之前 HidePanel 只绑在 _field.GuiInput 上，点顶栏、右侧能量柱、
        // 主战者空白处都不会关，弹窗会一直挂在左上角挡住战场。
        // 规则：点在弹窗自身、手牌、场上单位/纹章之外 → 关闭。
        if (mb.Pressed && _actionPanel != null && _actionPanel.Visible
            && !IsPointOnActionPanel(mb.GlobalPosition)
            && !IsPointOnAnyCardOrUnit(mb.GlobalPosition))
        {
            _actionPanel.HidePanel();
        }

        // ---- 手牌展开态：只有点到**真正的空白**才收起 ----
        //
        // 原来只要不在手牌区就收起。但 _Input 的优先级高于所有子控件的
        // _GuiInput，点书页、点菜单、选目标、点随从全被它无差别拦截了 ——
        // 玩家只是在操作界面，手牌却一直往下缩。
        // 现在走白名单：命中任一豁免就不收起。
        //
        // 拖拽中不收起：手上的牌还举着，这时候收手牌会把它一起抹掉。
        if (mb.Pressed && _handExpanded && !_draggingPlay
            && !_handRect.HasPoint(mb.GlobalPosition)
            && !IsHandCollapseExempt(mb.GlobalPosition))
        {
            _handExpanded = false;
            RebuildHand();
            return;
        }

        // ---- 手牌区：按下即展开 ----
        //
        // 规则：
        //   · 常态（未展开）下，在手牌区任意位置按下 → 展开
        //   · 已经在拖拽手牌时**不打断**（拖拽优先）
        //   · 已展开状态下按下去不做任何事，交给卡片自己的拖拽逻辑
        //
        // 放在这里而不是给卡片加 GuiInput，是因为要覆盖
        // 「按在卡片间隙/留白上」的情况；同时卡片的 OnLeftClick
        // 在按下时也会触发拖拽，所以必须靠 _draggingPlay 做互斥。
        if (mb.Pressed && !_handExpanded && !_draggingPlay && _handRect.HasPoint(mb.GlobalPosition))
        {
            // 按下这一刻必须**先按当前（缩小态）布局**算出命中的是哪张牌。
            //
            // 因为 _Input 早于卡片的 GuiInput 执行：等 RebuildHand() 把布局
            // 换成放大态之后，卡片控件已经是新的一批、位置也全变了，
            // 卡片自己的回调拿到的 bound 与玩家实际按下的那张对不上 ——
            // 表现就是「拖出来的不是我按的那张」。
            _pressedCard = HitTestHandCard(mb.GlobalPosition);

            _handExpanded = true;
            RebuildHand();
            // 若正在选目标或融合选材，第一次点击仅展开手牌，吞掉事件防止盲选误触（178 号文档 3.2）
            if (_ctrl.IsWaitingForInput || _ctrl.IsInFuseMode)
            {
                _pressedCard = null;
                GetViewport().SetInputAsHandled();
            }
            return;
        }

        if (!mb.Pressed && _draggingPlay && _draggingCard != null)
        {
            if (IsInputBlocked)
            {
                _draggingPlay = false;
                _draggingCard = null;
                _field.IsDraggingPlayCard = false;
                _field.QueueRedraw();
                EndDragFollow();
                RebuildHand();
                return;
            }

            _draggingPlay = false;
            var card = _draggingCard;
            _draggingCard = null;
            _field.IsDraggingPlayCard = false;
            _field.QueueRedraw();

            // 松手判定必须与拖拽时的高亮用同一条动态线。
            //
            // ShouldPlayOnRelease 内部比的是写死的 HandZoneTopY(500f)，
            // 1600x900 下把牌拖到战场下半区（Y≈580）时蓝框已经亮了，
            // 松手却判为不出牌。
            bool shouldPlay = _dragFollow && mb.GlobalPosition.Y < PlayLineY;
            EndDragFollow();

            if (shouldPlay)
            {
                _actionPanel?.HidePanel();
                SpawnBurst(_dragPos, 26, 190f, new Color("FDE68A"), 0.62f, -20f, 3.0f);
                if (IsRemote) { RemotePlayCard(card.EntityId); return; }
                _ctrl.TryPlayCard(card, out _);
                Rebuild();
            }
            else
            {
                RebuildHand();
            }
        }
    }

    private void BeginDragFollow()
    {
        if (_draggingCard == null) return;
        _dragFollow = true;

        _dragGhost = new CardVisualWidget();
        _dragGhost.Setup(_draggingCard.Def, _store.CardPrinter, 0, 3, false);
        _dragGhost.SetCardSize(150f, 198f);
        _dragGhost.MouseFilter = MouseFilterEnum.Ignore;
        _dragGhost.ZIndex = 55;
        _dragGhost.Modulate = new Color(1, 1, 1, 0.94f);
        _overlayLayer.AddChild(_dragGhost);

        _dragPos = _dragTarget;
        _dragGhost.Position = _dragPos - new Vector2(75f, 99f);
    }

    private void EndDragFollow()
    {
        _dragFollow = false;
        if (_dragGhost != null && IsInstanceValid(_dragGhost))
            _dragGhost.QueueFree();
        _dragGhost = null;
    }

    private void StepDragFollow(float dt)
    {
        if (!_dragFollow || _dragGhost == null || !IsInstanceValid(_dragGhost)) return;

        float k = 1f - Mathf.Pow(0.001f, dt * 1.9f);
        _dragPos = _dragPos.Lerp(_dragTarget, Mathf.Clamp(k, 0f, 1f));
        _dragGhost.Position = _dragPos - new Vector2(75f, 99f);

        float inHand = Mathf.Clamp((PlayLineY - _dragPos.Y) / 120f, 0f, 1f);
        _dragGhost.Scale = Vector2.One * (0.96f + 0.10f * inHand);
    }

    private static void DrawPageIcon(Control host)
    {
        var rect = new Rect2(14f, 12f, 24f, 28f);
        host.DrawRect(new Rect2(4f, 4f, 44f, 44f), new Color(0.06f, 0.09f, 0.16f, 0.9f));
        host.DrawRect(new Rect2(4f, 4f, 44f, 44f), new Color("D4AF37"), false, 1.5f);

        Vector2[] page =
        {
            new(rect.Position.X, rect.Position.Y),
            new(rect.Position.X + rect.Size.X - 8f, rect.Position.Y),
            new(rect.Position.X + rect.Size.X, rect.Position.Y + 8f),
            new(rect.Position.X + rect.Size.X, rect.Position.Y + rect.Size.Y),
            new(rect.Position.X, rect.Position.Y + rect.Size.Y),
        };
        host.DrawColoredPolygon(page, new Color("F8FAFC"));

        Vector2[] fold =
        {
            new(rect.Position.X + rect.Size.X - 8f, rect.Position.Y),
            new(rect.Position.X + rect.Size.X - 8f, rect.Position.Y + 8f),
            new(rect.Position.X + rect.Size.X, rect.Position.Y + 8f),
        };
        host.DrawColoredPolygon(fold, new Color("CBD5E1"));

        for (int i = 0; i < 3; i++)
        {
            float y = rect.Position.Y + 12f + i * 6f;
            host.DrawLine(new Vector2(rect.Position.X + 5f, y),
                          new Vector2(rect.Position.X + rect.Size.X - 5f, y),
                          new Color(0.35f, 0.40f, 0.50f), 1.2f);
        }
    }

    private static void DrawMenuIcon(Control host)
    {
        host.DrawRect(new Rect2(4f, 4f, 44f, 44f), new Color(0.06f, 0.09f, 0.16f, 0.9f));
        host.DrawRect(new Rect2(4f, 4f, 44f, 44f), new Color("D4AF37"), false, 1.5f);
        for (int i = 0; i < 3; i++)
        {
            float y = 19f + i * 7f;
            host.DrawLine(new Vector2(15f, y), new Vector2(37f, y), new Color("F8FAFC"), 2.4f);
        }
    }

    private void RestartMatch()
    {
        var prevAiMode = _ctrl?.RequestedAiMode ?? OpponentAiMode.OmegaFast;
        Resized -= LayoutBattlefield;
        foreach (Node ch in GetChildren())
        {
            RemoveChild(ch);
            ch.QueueFree();
        }
        _mulligan = null;
        _pending = null;
        _result = null;
        _infoModal = null;
        _replayBar = null;
        _godHandLayer = null;
        _handTray = null;
        _handWidgets.Clear();
        _handHitRects.Clear();
        _attacker = null;
        _pressedCard = null;
        _draggingCard = null;
        _draggingPlay = false;
        _dragGhost = null;
        _handExpanded = false;
        _handAnim = 0f;
        _aiTimer = 0;
        _lastEventIdx = 0;
        _unitCenters.Clear();
        _unitTops.Clear();
        _lastBoardEntities.Clear();
        _pendingLifeDelta.Clear();
        _pendingAtkDelta.Clear();
        _pendingEvolveVisual.Clear();
        _pendingEnterIds.Clear();
        _pendingDrawIds.Clear();
        _pendingBarrierVisual.Clear();
        _handVisualPos.Clear();
        _handTargetPos.Clear();
        _aiThinkTask = null;
        _aiThinkElapsed = 0;
        _dyingProxies.Clear();
        _hiddenAttackingIds.Clear();
        _anims.ClearAll();
        _seq.Clear();

        Boot(_store, _myDeck, _foeDeck, firstPlayer: System.Random.Shared.Next(2), aiMode: prevAiMode);
    }

    /// <summary>
    /// 左侧书页统计弹窗。记下引用是为了让手牌收起判定能豁免它：
    /// 弹窗打开时玩家点页签（1 日志 / 2 使用 / 3 破坏 / 4 计数）或关闭，
    /// _Input 会先于弹窗内的按钮执行，把手牌收掉。
    /// </summary>
    private BattleInfoModal _infoModal;

    private void OpenInfoModal()
    {
        if (_infoModal != null && IsInstanceValid(_infoModal)) return;
        _infoModal = new BattleInfoModal();
        AddChild(_infoModal);
        _infoModal.Setup(_ctrl);
        _infoModal.TreeExited += () => _infoModal = null;
    }

    // ---------------------------------------------------------------- 布局与截图辅助

    public void SpawnBadgeDemo()
    {
        if (_ctrl == null) return;
        if (_ctrl.IsReplayMode) return;
        var pool = _ctrl.Store.GetPoolView("二代");
        var cards = pool.EnumerateCollectibleCards().ToList();

        var none = cards.FirstOrDefault(c => UnitAbilityBadgeResolver.Resolve(c) == UnitAbilityBadge.None);
        var lw = cards.FirstOrDefault(c => UnitAbilityBadgeResolver.Resolve(c) == UnitAbilityBadge.LastWords);
        var trg = cards.FirstOrDefault(c => UnitAbilityBadgeResolver.Resolve(c) == UnitAbilityBadge.Triggered);

        foreach (var def in new[] { lw, trg, none })
        {
            if (def == null) continue;
            var e = _ctrl.State.SpawnCard(def.CardId, ZoneRef.Board, 0);
            if (e != null) e.EnteredTurn = _ctrl.State.PlayerTurnNumber(e.PlayerId) - 1;
        }

        // 与 SpawnBoardDemo 同理：推游标必须在 Rebuild 之前。
        _lastEventIdx = _ctrl.State.EventLog.Count;
        _seq.Clear();
        _anims.ClearAll();
        Rebuild();
    }

    public void PlayDamageDemo()
    {
        if (_ctrl?.State == null) return;

        var foeUnits = _ctrl.State.EnumerateZone(ZoneRef.Board, 1).Take(2).ToList();
        foreach (var u in foeUnits)
            _ctrl.State.ApplyDamage(u, 3, _ctrl.MyPlayerId);

        _ctrl.State.ApplyDamage(_ctrl.Leader(_ctrl.MyPlayerId), 5, 1);

        Rebuild();
    }

    private const float DesignW = 1280f;
    private const float DesignH = 720f;

    // 战场两排随从相对竞技场中心的垂直间距。
    // ComputeSlotTopLeft（算「槽位左上角」用于位移补算）与 LayoutBattlefield
    // （真正摆放 HBoxContainer）必须共用同一组常量 ——
    // 早先一个写 96f、一个写 64f，导致攻击/破坏时视觉替身瞬间下跳 32 像素。
    private const float FoeRowGap = 104f;
    private const float AllyRowGap = 64f;
    private const float HandTrayBottomGap = 8f;
    private const float RightColumnRightMargin = 245f;

    private Vector2 GetEffectiveViewportSize()
    {
        var vp = Size;
        if (vp.X <= 0f || vp.Y <= 0f) vp = GetViewportRect().Size;
        if (vp.X <= 0f || vp.Y <= 0f) vp = new Vector2(DesignW, DesignH);
        return vp;
    }

    /// <summary>
    /// 按实际视口重排全部战场元素。
    /// 铁律：手牌区、纹章区、三个信息栏（左下/右上计数栏、右侧能量点栏、左侧书页按钮）、主战者
    /// 距窗口底部的距离严格保持恒定！
    /// </summary>
    private void LayoutBattlefield()
    {
        var vp = GetEffectiveViewportSize();

        // 浮窗栈锚在左下角纹章区正上方，跟随视口高度。
        _toastStack?.UpdateAnchor(vp);
        float sx = vp.X / DesignW;
        float sy = vp.Y / DesignH;

        Vector2 arena = new(
            BattlefieldCanvas.ArenaCenter.X * sx,
            BattlefieldCanvas.ArenaCenter.Y * sy);

        const float LeaderHalfW = 120f;

        if (_foeLeader != null)
        {
            _foeLeader.Position = new Vector2(
                arena.X - LeaderHalfW, -LeaderMedallionWidget.DomeTopY);
            var ldr1 = _ctrl?.Leader(1 - _ctrl.MyPlayerId);
            if (ldr1 != null)
                _unitCenters[ldr1.EntityId] = _foeLeader.Position + new Vector2(LeaderHalfW, 58f);
        }

        if (_allyLeader != null)
        {
            // 我方主战者距窗口底部距离恒定（FlatEdgeY = 112px）
            _allyLeader.Position = new Vector2(
                arena.X - LeaderHalfW,
                vp.Y - LeaderMedallionWidget.FlatEdgeY);
            var ldr0 = _ctrl?.Leader(_ctrl.MyPlayerId);
            if (ldr0 != null)
                _unitCenters[ldr0.EntityId] = _allyLeader.Position + new Vector2(LeaderHalfW, 54f);
        }

        if (_replayBar != null && IsInstanceValid(_replayBar))
        {
            float barW = Mathf.Min(940f, vp.X - 24f);
            _replayBar.Size = new Vector2(barW, 74f);
            _replayBar.Position = new Vector2(Mathf.Max(12f, (vp.X - barW) * 0.5f), 6f);
        }
        if (_directorBar != null && IsInstanceValid(_directorBar))
            _directorBar.LayoutAt(vp);

        // 右侧指令栏：距窗口底部恒定（720 - 115 = 605）。
        //
        // 但手牌托盘展开后顶到 y = vp.Y-204（720p 下 = 516），而「能量点+1」
        // 按钮在栏内 y=374..416（全局 489..531）—— 托盘会压住按钮下 15px，
        // 后手玩家展开手牌算完费再点 +1 就没反应。
        //
        // 修法只能是**把指令栏整体上移**，绝不能反过来把手上托盘左移：
        // 手牌必须留在右下角（能量点面板正下方），这是原始版面。
        // 上移量按「按钮底边 + 留白 <= 托盘顶边」实时算，随窗口高度自适应。
        if (_rightCol != null)
        {
            const float extraLift = 10f;   // 留白余量
            float trayTopNow = (vp.Y - HandTrayBottomGap) - (Mathf.Lerp(116f, 182f, 1f) + 14f);
            float btnBottomRel = 374f + 42f;   // 栏内局部：按钮底边
            float wantedRailTop = trayTopNow - extraLift - btnBottomRel;
            float baseRailTop = vp.Y - 605f;
            // 只在会重叠时上移，且不许顶出屏幕上缘。
            float railTop = Mathf.Min(baseRailTop, Mathf.Max(0f, wantedRailTop));
            _rightCol.Position = new Vector2(vp.X - RightColumnRightMargin, railTop);
        }

        // 左侧对局信息书页按钮：距窗口底部距离恒定（720 - 312 = 408）
        if (_pageBtn != null)
        {
            _pageBtn.Position = new Vector2(52f, vp.Y - 408f);
        }

        float boardW = 700f * sx;
        float boardX = arena.X - boardW * 0.5f;
        float halfUnit = BoardUnitWidget.UnitH * 0.5f;

        // 两排棋子的竖直偏移**不对称**：
        //   敌方可以贴中线往上，我方必须给「出牌判定线」留出空间。
        // 720p 下原先是 ±96，我方底边落在 510，而出牌线在 500 ——
        // 随从压进了拖牌时的提示区域，蓝框一亮就盖住半张卡。
        // 现在把我方那排上收，底边与判定线保持 24px 间隔。
        float foeGap = FoeRowGap * sy;
        float allyGap = AllyRowGap * sy;

        if (_boardFoe != null)
        {
            _boardFoe.Position = new Vector2(boardX, arena.Y - foeGap - halfUnit);
            _boardFoe.Size = new Vector2(boardW, 0);
            _boardFoe.CustomMinimumSize = new Vector2(boardW, 0);
        }

        if (_boardAlly != null)
        {
            _boardAlly.Position = new Vector2(boardX, arena.Y + allyGap - halfUnit);
            _boardAlly.Size = new Vector2(boardW, 0);
            _boardAlly.CustomMinimumSize = new Vector2(boardW, 0);
        }

        if (_handLayer != null && _ctrl != null)
            RebuildHand();

        _field?.QueueRedraw();
    }


    public void SpawnBoardDemo()
    {
        if (_ctrl?.State == null) return;
        var ids = new[] { 10001120, 10001110, 10001130, 10002120 };
        for (int i = 0; i < ids.Length; i++)
        {
            // EnteredTurn 设为上一回合，解除召唤失调 ——
            // 否则演示场面里的随从全都不能攻击，
            // 实机摸不到「按住随从选目标」那套交互。
            var ally = _ctrl.State.SpawnCard(ids[i], ZoneRef.Board, _ctrl.MyPlayerId);
            if (ally != null) ally.EnteredTurn = _ctrl.State.PlayerTurnNumber(ally.PlayerId) - 1;

            var foe = _ctrl.State.SpawnCard(ids[i], ZoneRef.Board,
                                            _ctrl.MyPlayerId == 0 ? 1 : 0);
            if (foe != null) foe.EnteredTurn = _ctrl.State.PlayerTurnNumber(foe.PlayerId) - 1;
        }

        // 演示随从应当**直接就位**，不要排队播入场动画。
        //
        // 这是截图工具的场面布置，不是真实对局：8 个随从各播 0.34 秒入场，
        // 队列要跑近 3 秒才轮到后面塞进去的 --demo-damage 伤害飘字，
        // 而 DevShot 默认只等几十帧 —— 截图里当然什么都看不到。
        //
        // 顺序很要紧：**先推游标，再 Rebuild**。
        //
        // 反过来的话，Rebuild 里的 ConsumeNewEventsToVfx 会读到 8 条
        // OnEnterField，给每颗棋子挂 PrepareEnter（Alpha=0 隐身）。
        // 之后即使 _anims.Clear() 清了轨道，控件身上的 _motion 缓存
        // 仍停在 Alpha=0 —— 第 0 帧整排随从全是隐形的。
        _lastEventIdx = _ctrl.State.EventLog.Count;
        _seq.Clear();
        _anims.ClearAll();
        Rebuild();
    }

    public void SetHandExpanded(bool v) { _handExpanded = v; RebuildHand(); }
    public BattleSessionController Controller => _ctrl;
}
