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
    private bool _artPrefetchOwned;
    private bool _skipArtPrefetchFixture;
    private readonly Queue<int> _startupCircleHints=new();
    private long _startupCircleDeadline,_startupCircleNext,_startupCircleMinFrame;

    private void ConfigureStartupCircleHints(IEnumerable<ShadowverseFan.KernelV3.Ast.CardDef> known)
    {
        _startupCircleHints.Clear();
        if(_authHost!=null||IsRemote||_ctrl?.IsReplayMode==true||
            Array.Exists(OS.GetCmdlineUserArgs(),a=>a=="--legacy-startup-circle-warm"))return;
        var ids=new HashSet<int>();
        foreach(var d in known)
        {
            if(d==null)continue;
            foreach(var icon in new[]{d.CrestDef,d.FaithDef,
                d.Kind is ShadowverseFan.KernelV3.Ast.CardKind.Crest or ShadowverseFan.KernelV3.Ast.CardKind.Faith?d:null})
            {
                if(icon==null)continue;
                int art=icon.ArtCardId>0?icon.ArtCardId:icon.CardId;
                if(art>0&&ids.Add(art)&&_startupCircleHints.Count<8)_startupCircleHints.Enqueue(art);
            }
        }
        long now=System.Diagnostics.Stopwatch.GetTimestamp();
        _startupCircleNext=now+System.Diagnostics.Stopwatch.Frequency/4;
        _startupCircleDeadline=now+3*System.Diagnostics.Stopwatch.Frequency;
        _startupCircleMinFrame=(long)Engine.GetProcessFrames()+8;
    }

    private void WarmKnownCircleOnIdle()
    {
        if(!_artPrefetchOwned||_startupCircleHints.Count==0)return;
        long now=System.Diagnostics.Stopwatch.GetTimestamp();
        if(now>=_startupCircleDeadline){_startupCircleHints.Clear();return;}
        if(now<_startupCircleNext||(long)Engine.GetProcessFrames()<_startupCircleMinFrame||_seq.Busy||_attacker!=null||_draggingCard!=null||_ctrl==null||_ctrl.IsFinished||
            (_ctrl.IsWaitingForInput&&!_ctrl.IsInMulligan)||CardArtLoader.PrefetchPending)return;
        // At most one cached source, no overlap with runnable base upload,
        // once per 100 ms in startup only, no animation or user drag blocked.
        _startupCircleNext=now+System.Diagnostics.Stopwatch.Frequency/10;
        int art=_startupCircleHints.Dequeue();
        if(!CardArtLoader.TryWarmKnownCachedCircle(art))_startupCircleHints.Enqueue(art);
    }

    private void StartBattleArtPrefetch(bool includeOtherDeck)
    {
        BoardUnitWidget.PrepareBoardArtRaster();
        var args=OS.GetCmdlineUserArgs();
        if(!Array.Exists(args,a=>a=="--legacy-fullscreen-atmosphere"))
            ExtendedFullscreenAtmosphere.WarmupOnce(this);
        _skipArtPrefetchFixture=Array.Exists(args,a=>a.StartsWith("--shot=",StringComparison.Ordinal))&&
            Array.Exists(args,a=>a=="--no-art-prefetch");
        if(_skipArtPrefetchFixture)return;
        CardArtLoader.BeginBattlePrefetch();_artPrefetchOwned=true;
        // A LOCAL versus-AI/director match knows both explicitly selected
        // deck compositions, not their shuffled order. LAN preloads only
        // the local selected deck. This cache never feeds model features.
        var ownIds=(_myDeck?.Cards.Select(x=>x.cardId)??Enumerable.Empty<int>()).ToHashSet();
        var ids=ownIds.Concat(includeOtherDeck?(_foeDeck?.Cards.Select(x=>x.cardId)??Enumerable.Empty<int>()):Enumerable.Empty<int>());
        // Favor local-selected base artwork over known other-deck and public
        // static dependency speculation. Stable ID order is not shuffle order.
        var known=ids.Distinct().OrderByDescending(ownIds.Contains).ThenBy(x=>x)
            .Select(id=>_ctrl.State.CardDefOf(id)).Where(d=>d!=null).ToArray();
        foreach(var def in known)QueueVisibleArt(def,false,ownDeckBase:ownIds.Contains(def.CardId));
        // Anticipate ONLY the explicit public token/alternate definitions of
        // these same known selected decks; do not sample a future outcome.
        var extra=PublicArtDependencies.Collect(known,id=>_ctrl.State.CardDefOf(id));
        foreach(var def in extra)QueueVisibleArt(def,false);
        ConfigureStartupCircleHints(known.Concat(extra));
        if(Array.Exists(args,a=>a.StartsWith("--shot=",StringComparison.Ordinal)))
            GD.Print($"[art-static-deps] known={known.Length} explicitCandidates={extra.Count}");
    }

    private void QueueVisibleArt(ShadowverseFan.KernelV3.Ast.CardDef def,bool evolved,bool urgent=false,bool ownDeckBase=false)
    {
        if(!_artPrefetchOwned||def==null)return;
        using var timing=BattleFrameTrace.Measure("art.queueVisible");
        int art=def.ArtCardId>0?def.ArtCardId:def.CardId;
        bool boardClip=def.Kind is ShadowverseFan.KernelV3.Ast.CardKind.Follower or ShadowverseFan.KernelV3.Ast.CardKind.Amulet;
        CardArtLoader.QueuePrefetch(art,def.PackId,evolved,urgent,ownDeckBase,prepareBoardClip:boardClip);
    }

    private BattlefieldCanvas _field;
    private BattleBackdropCanvas _battleBackdrop;
    private LeaderMedallionWidget _allyLeader;
    private LeaderMedallionWidget _foeLeader;
    private LeaderEvolveOverlay _leaderEvolveOverlay;
    private RightCommandColumnWidget _rightCol;
    private TopLeftCardActionPanel _actionPanel;
    private Control _handLayer;
    private Control _overlayLayer;

    /// <summary>左下角效果发动浮窗栈。</summary>
    private AbilityActivationToastStack _toastStack;

    private readonly BoardAnimDirector _anims = new();
    private readonly AnimQueue _seq = new();

    private VBoxContainer _boardAlly;
    private VBoxContainer _boardFoe;
    private Button _pageBtn;
    private Button _menuBtn;
    private Button _backdropModeBtn;
    private BattleVfxDirector _vfx;
    private FullscreenEntryFxLayer _fullEntryFx;
    private AttackFxProfile? _shotAttackProfile;
    private Queue<EntryFxProfile> _shotEntryProfiles;
    private bool _shotFxDiagnostics;
    private bool _shotLegacyCombatBlocking;
    private string _shotCombatRole;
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
    private sealed class AttackHover
    {
        public BoardUnitWidget Actor;
        public Vector2 Offset;
        public float Scale = 1f;
        public bool Defender, Returning;
        public float MotionElapsed;
        public Vector2 StartOffset, GoalOffset;
        public float StartScale, GoalScale;
    }
    private readonly Dictionary<long, AttackHover> _hoveringAttackers = new();
    private long _profiledHoverId = -1, _profiledDefenderId = -1;
    private bool ProfileAttackPending => _vfx?.HasProfiledAttack == true;
    private bool ProfileHoverPending(long id) => id >= 0 &&
        (_profiledHoverId == id || _profiledDefenderId == id) && ProfileAttackPending;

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
    /// <summary>正在执行进化动画的棋子集合：演出期间临时提升到绝对 ZIndex=110，严格位于主战进化层(95)之上。</summary>
    private readonly HashSet<long> _evolvingElevatedIds = new();
    private readonly HashSet<long> _pendingEnterIds = new();
    private readonly HashSet<(int id, int serial)> _cinematicSpellCasts = new();
    private readonly HashSet<(int id, int serial)> _cinematicEntryBatch = new();
    private readonly HashSet<(int id, int serial)> _cinematicResultBatch = new();
    // 行内顺序随演出推进。离场的棋子仍占位，即使没有可绘制的替身。
    private readonly List<long>[] _visualRows = { new(), new() };
    private readonly HashSet<long> _pendingLeaveIds = new();
    private readonly HashSet<long> _pendingDrawIds = new();
    private readonly HashSet<long> _pendingBarrierVisual = new();
    private readonly Dictionary<long,int> _pendingCombatBarrierBreak = new();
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
        || _ctrl?.IsInMulligan == true
        || (_ctrl?.IsDirectorMode == true && !_ctrl.IsMyTurn)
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
                     int firstPlayer = 0, OpponentAiMode aiMode = OpponentAiMode.V10PureNeural,
                     string leaderOverride0 = null, string leaderOverride1 = null)
    {
        DiyFxProfiles.RefreshInstalledPacks();
        _store = store;
        _myDeck = mine;
        _foeDeck = foe;
        _ctrl = new BattleSessionController(store, mine, foe, seed: 0,
                                            startInMulligan: true, firstPlayer: firstPlayer,
                                            aiMode: aiMode);
        if (leaderOverride0 != null) _ctrl.SetLeaderCharacterOverride(0, leaderOverride0);
        if (leaderOverride1 != null) _ctrl.SetLeaderCharacterOverride(1, leaderOverride1);
        BoardUnitWidget.CurrentController = _ctrl;

        _lastEventIdx = _ctrl.State.EventLog.Count;

        BuildUi();
        Rebuild();
        RefreshOverlays();
        _actionPanel?.RefreshLiveView();
        StartBattleArtPrefetch(includeOtherDeck:_authHost==null&&!IsRemote);
    }

    /// <summary>导演模式启动：双边手操 + 上帝视角明牌 + 牌库置顶/调牌 + 无限撤销 + AI 建议 + 一键保存标准回放。</summary>
    public void BootDirector(GameSessionStore store, ConstructedDeck deck0, ConstructedDeck deck1,
                             int firstPlayer = 0,
                             string leaderOverride0 = null, string leaderOverride1 = null)
    {
        DiyFxProfiles.RefreshInstalledPacks();
        _store = store;
        _myDeck = deck0;
        _foeDeck = deck1;
        _ctrl = BattleSessionController.CreateDirector(store, deck0, deck1, firstPlayer);
        if (leaderOverride0 != null) _ctrl.SetLeaderCharacterOverride(0, leaderOverride0);
        if (leaderOverride1 != null) _ctrl.SetLeaderCharacterOverride(1, leaderOverride1);
        BoardUnitWidget.CurrentController = _ctrl;

        _lastEventIdx = _ctrl.State.EventLog.Count;

        BuildUi();
        BuildDirectorUi();
        Rebuild();
        RefreshOverlays();
        _actionPanel?.RefreshLiveView();
        SyncDirectorBar();
        StartBattleArtPrefetch(includeOtherDeck:true);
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

        _directorBar.OnOpenDeckEditor += pid =>
        {
            var modal = new DirectorDeckModal();
            AddChild(modal);
            modal.Setup(_ctrl, pid, pid == 0 ? n0 : n1);
            modal.OnChanged += () =>
            {
                if (_mulligan?.PlayerId == pid) _mulligan.RebuildCards();
                Rebuild();
            };
        };
        _directorBar.OnTogglePerspective += () =>
        {
            _ctrl.DirectorTogglePerspective();
            Rebuild();
        };
        _directorBar.OnUndo += () =>
        {
            if (_ctrl.DirectorUndo())
            {
                _lastEventIdx = _ctrl.State.EventLog.Count;
                ResetBoardAnimations();
                _mulligan?.QueueFree();
                _mulligan = null;
                Rebuild();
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
        if (!_ctrl.IsDirectorMode || _allyLeader?.Leader?.PlayerId == _ctrl.MyPlayerId) return;
        _actionPanel?.HidePanel();
        _leaderEvolveOverlay?.StopAndCleanup();
        int me = _ctrl.MyPlayerId;
        _allyLeader?.Setup(_ctrl, me, false, _leaderEvolveOverlay?.HasManuallyEvolved(me) == true);
        _foeLeader?.Setup(_ctrl, 1 - me, true, _leaderEvolveOverlay?.HasManuallyEvolved(1 - me) == true);
    }

    private void SyncDirectorBar(string customHint = null)
    {
        if (_directorBar == null || !IsInstanceValid(_directorBar) || _ctrl == null) return;
        _directorBar.UpdateState(
            _ctrl.IsInMulligan,
            _ctrl.IsWaitingForInput,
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
        DiyFxProfiles.RefreshInstalledPacks();
        _store = store;
        _ctrl = new BattleSessionController(store, replay, OpponentAiMode.V10PureNeural);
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
        StartBattleArtPrefetch(includeOtherDeck:_ctrl.GodView);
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
                ResetBoardAnimations();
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
                ResetBoardAnimations();
                Rebuild();
                SyncReplayBar();
            }
        };
        _replayBar.OnSeek += step =>
        {
            _replayPlaying = false;
            _ctrl.JumpReplayTo(step);
            _lastEventIdx = _ctrl.State.EventLog.Count;
            ResetBoardAnimations();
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
        _ctrl.TakeOverFromReplay(humanPlayerId, OpponentAiMode.V10PureNeural);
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
        using var frameTrace=BattleFrameTrace.Measure("rebuild.godHand");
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
                           ShadowverseFan.Ui.Net.RemoteBattleClient client, int firstPlayer = 0,
                           string leaderOverride0 = null, string leaderOverride1 = null)
    {
        DiyFxProfiles.RefreshInstalledPacks();
        _store = store;
        _myDeck = mine;
        _foeDeck = foe;
        _remoteClient = client;

        // firstPlayer 是本地视角（0=我方先手，1=敌方先手）；权威端下发的
        // ResolvedFirstPlayer 用服务端座位号，客机换算由调用方负责，这里原样传入。
        _ctrl = new BattleSessionController(store, mine, foe, seed: 0,
                                            startInMulligan: false, firstPlayer: firstPlayer);
        if (leaderOverride0 != null) _ctrl.SetLeaderCharacterOverride(0, leaderOverride0);
        if (leaderOverride1 != null) _ctrl.SetLeaderCharacterOverride(1, leaderOverride1);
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
        StartBattleArtPrefetch(includeOtherDeck:false);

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
                         int firstPlayer = 0,
                         string leaderOverride0 = null, string leaderOverride1 = null)
    {
        _authHost = host;
        // 房主就是权威端 player0：ResolvedFirstPlayer 直接用服务端编号。
        Boot(store, mine, foe, firstPlayer, OpponentAiMode.V10PureNeural, leaderOverride0, leaderOverride1);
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
        if(_artPrefetchOwned){CardArtLoader.EndBattlePrefetch();_artPrefetchOwned=false;}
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
        using var frameTrace=BattleFrameTrace.Measure("rebuild.overlays");
        if (_ctrl == null) return;
        if (_ctrl.IsReplayMode) return;

        // ① 导演模式依次展示两位玩家的起手，顶部调牌库仍可用。
        if (_ctrl.IsInMulligan)
        {
            if (_mulligan == null || !IsInstanceValid(_mulligan))
            {
                _mulligan = new MulliganOverlay();
                AddChild(_mulligan);
                // Godot 的输入优先级按节点顺序决定，换牌遮罩要在导演栏下方。
                if (_ctrl.IsDirectorMode) MoveChild(_mulligan, _directorBar.GetIndex());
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

        _battleBackdrop = new BattleBackdropCanvas();
        AddChild(_battleBackdrop);
        _field = new BattlefieldCanvas { Controller = _ctrl };
        _field.OnCrestClicked += e => _actionPanel.ShowForEntity(e);
        AddChild(_field);

        _foeLeader = new LeaderMedallionWidget { ZIndex = 5 };
        _foeLeader.Setup(_ctrl, 1 - _ctrl.MyPlayerId, true);
        _foeLeader.OnLeaderClicked += () =>
        {
            var ldr = _foeLeader.Leader;
            if (!_seq.Busy && _pending != null && IsInstanceValid(_pending)
                && _pending.TryPickBoardOrHandEntity(ldr.EntityId)) return;
            _actionPanel.ShowForEntity(ldr);
        };
        AddChild(_foeLeader);

        _allyLeader = new LeaderMedallionWidget { ZIndex = 5 };
        _allyLeader.Setup(_ctrl, _ctrl.MyPlayerId, false);
        _allyLeader.OnLeaderClicked += () =>
        {
            var ldr = _allyLeader.Leader;
            if (!_seq.Busy && _pending != null && IsInstanceValid(_pending)
                && _pending.TryPickBoardOrHandEntity(ldr.EntityId)) return;
            _actionPanel.ShowForEntity(ldr);
        };

        // 已移除「选中随从时点进化点直接进化」：防止误触，进化统一通过操作面板按钮触发。
        // 敌方主战者的进化球**不接线**（179 号文档 D3）：
        // 它属于对手，点它不该让我方随从进化。
        // 早先这里也绑了 TryEvolve，点敌方 EP/SEP 球会触发我方进化。
        AddChild(_allyLeader);

        _leaderEvolveOverlay = new LeaderEvolveOverlay();
        AddChild(_leaderEvolveOverlay);

        _rightCol = new RightCommandColumnWidget();
        _rightCol.Setup(_ctrl);
        _rightCol.OnEndTurnClicked += () =>
        {
            if (IsInputBlocked) return;
            if (IsRemote) { RemoteEndTurn(); return; }
            _ctrl.EndTurn();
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

        _handLayer = new Control { MouseFilter = MouseFilterEnum.Pass, ZIndex = 30 };
        AddChild(_handLayer);

        _overlayLayer = new Control { MouseFilter = MouseFilterEnum.Ignore };
        _overlayLayer.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        AddChild(_overlayLayer);

        _toastStack = new AbilityActivationToastStack();
        _toastStack.Setup(_ctrl);
        AddChild(_toastStack);

        _vfx = new BattleVfxDirector();
        AddChild(_vfx);
        var cinematicLayer = new CanvasLayer { Layer = 30 };
        AddChild(cinematicLayer);
        _fullEntryFx = new FullscreenEntryFxLayer();
        cinematicLayer.AddChild(_fullEntryFx);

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
        // Lightweight, session-local accessibility/performance option. No match state changes.
        _backdropModeBtn = new Button { Position = new Vector2(112, 32), CustomMinimumSize = new Vector2(72, 36),
            TooltipText = "切换战场动态/静态背景" };
        _backdropModeBtn.Size = new Vector2(72, 36);
        _backdropModeBtn.AddThemeFontSizeOverride("font_size", 13);
        SvWbTheme.StyleButton(_backdropModeBtn);
        _backdropModeBtn.Pressed += () => { _battleBackdrop.SetMotionEnabled(!_battleBackdrop.MotionEnabled); UpdateBackdropModeButton(); };
        AddChild(_backdropModeBtn);
        UpdateBackdropModeButton();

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
        if(BattleFrameTrace.IsEnabled)BattleFrameTrace.BeginFrame((long)Engine.GetProcessFrames());
        if(_artPrefetchOwned)
        {
            bool runnableBefore=CardArtLoader.PrefetchPending;
            CardArtLoader.PumpPrefetch();
            if(!runnableBefore)WarmKnownCircleOnIdle();
        }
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
        // 钳制单帧步长 <= 50ms，防止偶发磁盘 I/O 尖峰一帧跳完随从进化翻面等短动画。
        float animDt = Mathf.Min(dt, 0.05f);
        StepDragFollow(dt);
        StepHandSmoothLayout(dt);
        _anims.Step(animDt);
        StepHoverMotions(dt);

        // 2. 第二/三层（事件动画队列）：FIFO 推进
        bool wasBusy = _seq.Busy;
        bool stepped;
        using(BattleFrameTrace.Measure("frame.queue")) stepped=_seq.Step(animDt);
        if (stepped)
        {
            _boardAlly?.QueueRedraw();
            _boardFoe?.QueueRedraw();
            foreach (var p in _dyingProxies.Values)
                if (IsInstanceValid(p)) p.QueueRedraw();
        }

        // 在队列回调后统一同步，替身显隐与坐标换算在同一帧生效。
        if (wasBusy && !_seq.Busy && !_ctrl.IsWaitingForInput
            && _ctrl.State.CurrentCombatAttacker == null && _hoveringAttackers.Count != 0)
            foreach (var id in _hoveringAttackers.Keys.ToArray()) EndAttackHover(id);
        ApplyMotionsToWidgets();

        // 当队列刚好从 Busy 变为 Idle 时：立刻唤醒等待中的 Choose 弹窗、候选高亮或终局结算窗！
        if (_seq.Busy)
        {
            // Each successful movie/frame-progress pulse is evidence of a
            // working blocking step, not a deadlocked animation. This lets
            // multiple full 4s clips play serially without globally disabling
            // the existing stuck-queue watchdog.
            if(_fullEntryFx?.ConsumeProgressPulse()==true) _seqBusyElapsed=0;
            else _seqBusyElapsed += delta;
            if (_seqBusyElapsed >= 8.0)
            {
                BattleSessionController.LogAiDiag($"动画队列持续 Busy 超过 8.0s（Pending={_seq.PendingCount}），强制清空防界面假死");
                ResetBoardAnimations();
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
        BattleFrameTrace.EndFrame();
    }

    /// <summary>出牌判定线：距窗口底部恒定 220px，随视口高度走。</summary>
    private float PlayLineY
    {
        get
        {
            var vp = Size;
            if (vp.Y <= 0f) vp = GetViewportRect().Size;
            return PlayLineYFor(vp.Y);
        }
    }

    internal static float PlayLineYFor(float viewportHeight)
    {
        float h = viewportHeight > 0f ? viewportHeight : DesignH;
        float previousLine = BattleSessionController.HandZoneTopYFor(h);
        // Keep the UI drop boundary beyond the visible allied pieces,
        // but before the ordinary hand tray. Rules still validate the action.
        float boardBottom = (BattlefieldCanvas.ArenaCenter.Y + AllyRowGap) * h / DesignH
                            + BoardUnitWidget.UnitH * .5f;
        float handLimit = Mathf.Max(previousLine, h - HandTrayBottomGap - 126f - 14f - 8f);
        return Mathf.Clamp(boardBottom + 10f, previousLine, handLimit);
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
        // 导演切去查看另一方时只改变视角，不能触发自动行动或抢回操作权。
        if (IsRemote || _authHost != null || _ctrl?.IsDirectorMode == true) return;
        StepOpponentIfNeededCore(delta);
    }

    private void StepOpponentIfNeededCore(double delta)
    {
        using var frameTrace=BattleFrameTrace.Measure("ai.main");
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
                    using(BattleFrameTrace.Measure("ai.pendingChoice"))_ctrl.ResolveAiPendingIfAny();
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
                using(BattleFrameTrace.Measure("ai.commit"))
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
            var snapshotTrace=BattleFrameTrace.Measure("ai.snapshot");
            var snap = ctrlRef.PrepareOpponentThinkSnapshot();
            snapshotTrace.Dispose();
            if (snap == null)
            {
                // 仅剩 0~1 个合法动作、无 Omega 权重或非搜索模式：主线程直接瞬间执行，零线程开销
                using(BattleFrameTrace.Measure("ai.direct"))ctrlRef.StepOpponentTurn(skipOmegaSearch: true);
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
        using var frameTrace=BattleFrameTrace.Measure("rebuild.total");
        SyncDirectorLeaders();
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
        var hand = _ctrl.Hand(_ctrl.MyPlayerId)
            .Where(c => !_pendingDrawIds.Contains(c.EntityId))
            .ToList();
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

        const float sep = UnitSpacing;
        float totalW = count <= 0 ? BoardUnitWidget.UnitW
                     : count * BoardUnitWidget.UnitW + (count - 1) * sep;
        float startX = arena.X - totalW * 0.5f;

        float halfUnit = BoardUnitWidget.UnitH * 0.5f;
        // 与 LayoutBattlefield 共用常量，绝不再各写一个数字。
        float rowY = playerId != _ctrl.MyPlayerId
            ? arena.Y - FoeRowGap * sy - halfUnit
            : arena.Y + AllyRowGap * sy - halfUnit;

        return new Vector2(startX + index * (BoardUnitWidget.UnitW + sep), rowY);
    }

    private void RebuildBoards()
    {
        using var frameTrace=BattleFrameTrace.Measure("rebuild.boards");
        _anims.SafeAimPose = SafeAimPose;
        // QueueFree 延迟到帧末，先摘下旧行，避免本帧继续参与排版和命中。
        using(BattleFrameTrace.MeasureManaged("boards.removeRows"))
        foreach (var host in new[] { _boardAlly, _boardFoe })
            foreach (var row in host.GetChildren())
            {
                host.RemoveChild(row);
                row.QueueFree();
            }

        AddBoardRow(_boardFoe, 1 - _ctrl.MyPlayerId);
        AddBoardRow(_boardAlly, _ctrl.MyPlayerId);
        using(BattleFrameTrace.MeasureManaged("boards.applyMotions"))
            ApplyMotionsToWidgets();
    }

    // 就绪光和合法攻击分开。敌方空场或全潜行时仍可显示突进，但不能拖出非法攻击。
    private bool HasUnusedRush(RuntimeEntity unit)
    {
        if (unit.Def?.Kind != ShadowverseFan.KernelV3.Ast.CardKind.Follower || _ctrl.IsWaitingForInput || _ctrl.IsFinished || _ctrl.IsInMulligan)
            return false;
        var state = _ctrl.State;
        bool Has(string name) => state.HasEffectiveKeyword(unit, state.Schema.Keyword(name));
        bool entered = unit.EnteredTurn >= state.PlayerTurnNumber(unit.PlayerId);
        if (!Has("rush") && !(entered && (unit.IsEvolved || unit.IsSuperEvolved))) return false;
        if (Has("cannot_attack") || Has("cannot_attack_followers") || (Has("maneuver") && !unit.IsManeuvering))
            return false;
        if (!state.Rules.AllowZeroDamageAttacks && (Has("combat_damage_by_life") ? unit.Life : unit.Attack) <= 0)
            return false;
        int limit = unit.KeywordValues.GetValueOrDefault(state.Schema.Keyword("max_attacks_per_turn"), 1);
        return unit.AttacksThisTurn < limit;
    }

    private void AddBoardRow(VBoxContainer host, int playerId)
    {
        HBoxContainer row;
        List<RuntimeEntity> boardList;
        using(BattleFrameTrace.MeasureManaged("boards.rowCreate"))
        {
        row = new HBoxContainer
        {
            Alignment = BoxContainer.AlignmentMode.Center,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
        };
        row.AddThemeConstantOverride("separation", UnitSpacing);
        host.AddChild(row);

        boardList = _ctrl.Board(playerId).Take(5).ToList();
        }
        int count = boardList.Count;

        for (int i = 0; i < count; i++)
        {
            var e = boardList[i];
            using(BattleFrameTrace.MeasureManaged("boards.position"))
            {
            _lastBoardEntities[e.EntityId] = e;

            Vector2 topLeft = ComputeSlotTopLeft(playerId, i, count);

            // 仅在容器基准槽位变动时换算坐标，保留拖拽高度与正在播放的重排进度。
            if (_unitTops.TryGetValue(e.EntityId, out var oldTop) && oldTop != topLeft)
            {
                _anims.RebaseLayout(e.EntityId, oldTop - topLeft);
                if (_dyingProxies.TryGetValue(e.EntityId, out var proxy)) proxy.Position = topLeft;
            }
            _unitTops[e.EntityId] = topLeft;
            _unitCenters[e.EntityId] = topLeft + new Vector2(BoardUnitWidget.UnitW * 0.5f,
                                                             BoardUnitWidget.UnitH * 0.5f);

            }

            BoardUnitWidget w;
            using(BattleFrameTrace.MeasureManaged("boards.widgetInitSetup"))
            {
                w = new BoardUnitWidget();
                w.BindDirector(_anims);
            }
            bool canAtk,selected,canAtkLeader,rushOnly;
            using(BattleFrameTrace.MeasureManaged("boards.legality"))
            {
            int oppId = 1 - playerId;
            bool isActiveSide = _ctrl?.State != null && playerId == _ctrl.State.ActivePlayer;
            bool canAtkFace = isActiveSide && _ctrl?.Runner?.Combat != null
                              && _ctrl.State.Players[oppId].Leader != null
                              && _ctrl.Runner.Combat.CanAttackIgnoringWard(e, _ctrl.State.Players[oppId].Leader);
            bool canAtkFollower = isActiveSide && !canAtkFace && _ctrl?.Runner?.Combat != null
                                  && _ctrl.State.Players[oppId].Board.Any(t => _ctrl.Runner.Combat.CanAttack(e, t, out _));
            // Preserve the original single side comparison and conditional
            // native read at this exact point; first own widget can pay for
            // the legal-action cache that subsequent widgets reuse.
            bool ownSide = playerId == _ctrl.MyPlayerId;
            using(BattleFrameTrace.MeasureManaged(ownSide
                ? (i==0?"boards.canAttackOwnFirst":"boards.canAttackOwnRest")
                : "boards.canAttackOther"))
                canAtk = ownSide ? _ctrl.CanAttackWith(e) : (canAtkFace || canAtkFollower);
            selected = _actionPanel != null && _actionPanel.Visible
                            && _actionPanel.BoundEntity != null
                            && _actionPanel.BoundEntity.Zone == ZoneRef.Board
                            && _actionPanel.BoundEntity.EntityId == e.EntityId;
            canAtkLeader = canAtk && canAtkFace;
            rushOnly = isActiveSide && !canAtk && !canAtkFace && HasUnusedRush(e);
            }
            using(BattleFrameTrace.MeasureManaged("boards.widgetInitSetup"))
                w.Setup(e, selected, canAtk, canAtkLeader, rushOnly);

            using(BattleFrameTrace.MeasureManaged("boards.callbacks"))
            {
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

            }
            using(BattleFrameTrace.MeasureManaged("boards.addChild"))
                row.AddChild(w);
        }
        using(BattleFrameTrace.MeasureManaged("boards.reflow"))
            TriggerBoardReflow(playerId);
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

        // 替身只读事件快照，不回写已移区或再次入场的真实实体。
        if (subjRef?.Snapshot != null)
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
                    IsSilenced = sn.IsSilenced,
                    BoardEntryOrder = sn.BoardEntryOrder,
                };
                ent.Keywords.UnionWith(sn.Keywords);
                ent.Traits.UnionWith(sn.Traits);
                foreach (var (key, value) in sn.Counters) ent.Counters[key] = value;
                foreach (var (key, value) in sn.KeywordValues) ent.KeywordValues[key] = value;
            }
        }
        ent ??= _lastBoardEntities.GetValueOrDefault(entityId);
        if (ent?.Def == null) return;

        int pid = ent.PlayerId >= 0 ? ent.PlayerId : 1;
        Vector2 topLeft = _unitTops.TryGetValue(entityId, out var t0)
            ? t0
            : ComputeSlotTopLeft(pid, 0, 1);

        // 同批入场即离场的单位没有容器槽位，在真正入场时再计算视觉位置。
        _unitTops[entityId] = topLeft;
        _unitCenters[entityId] = topLeft + new Vector2(BoardUnitWidget.UnitW, BoardUnitWidget.UnitH) * 0.5f;
        var proxy = new BoardUnitWidget();
        proxy.BindDirector(_anims);
        proxy.Setup(ent, false, false);
        proxy.MouseFilter = MouseFilterEnum.Ignore;
        proxy.Position = topLeft;
        proxy.ZIndex = 52;
        proxy.ApplyMotion(_anims.MotionOf(entityId));
        if (_hoveringAttackers.ContainsKey(entityId))
            proxy.SuppressDraw = true;
        _overlayLayer.AddChild(proxy);
        _dyingProxies[entityId] = proxy;
    }

    private void FinishDeparture(long entityId, int ownerPid)
    {
        if(_shotFxDiagnostics)GD.Print($"[combat-show] departure-end id={entityId} frame={Engine.GetProcessFrames()}");
        if (_dyingProxies.TryGetValue(entityId, out var proxy))
        {
            if (IsInstanceValid(proxy)) proxy.QueueFree();
            _dyingProxies.Remove(entityId);
        }
        _anims.Clear(entityId);
        _pendingLeaveIds.Remove(entityId);
        _visualRows[ownerPid].Remove(entityId);
        if (_pendingEnterIds.Contains(entityId))
            _anims.PrepareEnter(entityId, BoardUnitWidget.UnitH);
        else
        {
            _unitTops.Remove(entityId);
            _unitCenters.Remove(entityId);
            _lastBoardEntities.Remove(entityId);
        }
        TriggerBoardReflow(ownerPid);
    }

    private Vector2 CenterOf(EntityRef? r, int fallbackPlayerId)
    {
        if (r != null)
        {
            long id = r.Value.EntityId;
            if (_unitCenters.TryGetValue(id, out var c))
            {
                c += _anims.MotionOf(id).LayoutOffset;
                if (_hoveringAttackers.TryGetValue(id, out var hover)) c += hover.Offset;
                return c;
            }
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
        var w = playerId == _ctrl.MyPlayerId ? _allyLeader : _foeLeader;
        if (w != null && IsInstanceValid(w))
            return w.PortraitCenterInParent;
        return new Vector2(595f, playerId == _ctrl.MyPlayerId ? 650f : 65f);
    }

    /// <summary>
    /// 消费 BattleState.EventLog 中新增的事件并排入 _seq 队列。
    /// 注意：先在 RebuildBoards 之前消费事件，这样刚阵亡的随从坐标和实体快照仍在，可生成 DyingProxy！
    /// 入场者的视觉位置到对应的队列步骤才确定。
    /// </summary>
    private void ConsumeNewEventsToVfx()
    {
        using var frameTrace=BattleFrameTrace.Measure("rebuild.consumeEvents");
        if (_vfx == null || _ctrl?.State == null) return;

        var log = _ctrl.State.EventLog;
        if (_ctrl.IsDirectorMode && _ctrl.IsInMulligan)
        {
            // 换牌与调牌库直接刷新起手，避免把先手的补牌动画带到后手视角。
            _lastEventIdx = log.Count;
            return;
        }
        List<VmEvent> batch;
        using(BattleFrameTrace.MeasureManaged("events.batchCopy"))
        {
            batch = new List<VmEvent>(Math.Max(0, log.Count - _lastEventIdx));
            for (int i = _lastEventIdx; i < log.Count; i++) batch.Add(log[i]);
        }
        // Ahead of queued reveal, decode only public/own-visible art.
        // No inspection of unseen opponent hand, shuffled deck or future cards.
        if(_artPrefetchOwned&&batch.Count>0)
        using(BattleFrameTrace.Measure("art.prefetchEvents"))
        {
        var requestedArt=new HashSet<(int id,string pack,bool evolved)>();
        void RequestOnce(ShadowverseFan.KernelV3.Ast.CardDef d,bool evolved)
        {
            if(d==null||!_artPrefetchOwned)return;
            // This event was already visible to the local viewer; urgent
            // admission outranks only unused future texture speculation.
            if(requestedArt.Add((d.ArtCardId>0?d.ArtCardId:d.CardId,d.PackId,evolved)))QueueVisibleArt(d,evolved,urgent:true);
        }
        foreach(var ev in batch)
        {
            if(ev.Subject?.Snapshot is not {} snap)continue;
            bool visibleDraw=ev.Kind==CoreEvent.OnDraw&&
                (snap.PlayerId==_ctrl.MyPlayerId||_ctrl.GodView);
            bool publicPlay=ev.Kind is CoreEvent.OnPlay or CoreEvent.OnEnterField or CoreEvent.OnEvolve or CoreEvent.OnSuperEvolve;
            if(!visibleDraw&&!publicPlay)continue;
            if(!visibleDraw&&IsHiddenFromLocalViewer(ev.Subject))continue;
            var visibleDef=snap.Def??_ctrl.State.CardDefOf(snap.CardId);
            RequestOnce(visibleDef,ev.Kind is CoreEvent.OnEvolve or CoreEvent.OnSuperEvolve);
            // The remaining observed >50 ms frame was a first evolved-art
            // decode. Once a follower is visibly on board, its evolved art
            // is already a public asset; prepare it before a later evolution.
            if(ev.Kind==CoreEvent.OnEnterField&&visibleDef?.Kind==ShadowverseFan.KernelV3.Ast.CardKind.Follower)
                RequestOnce(visibleDef,true);
        }
        }

        // 破坏快照通常停在 Board，放逐/回手快照则已经移区。先登记占位，再重建最终棋盘。
        // 普通离场（如洗回牌库）也有 OnLeaveField，但不能和专用事件重复演出。
        HashSet<int?> departures;
        using(BattleFrameTrace.MeasureManaged("events.departures"))
        {
        departures = batch.Where(e => e.Kind is CoreEvent.OnDestroy or CoreEvent.OnBanish or CoreEvent.OnReturnToHand)
                              .Select(e => e.Subject?.EntityId).ToHashSet();
        var beforeReset = new Dictionary<int, EntityRef>();
        foreach (var ev in batch)
        {
            if (ev.Subject is not { } subject || subject.EntityId < 0) continue;
            if (ev.Kind == CoreEvent.OnLeaveField) beforeReset[subject.EntityId] = subject;
            int id = subject.EntityId;
            bool fromBoard = ev.Kind switch
            {
                CoreEvent.OnDestroy => subject.Snapshot?.Zone == ZoneRef.Board || _unitTops.ContainsKey(id),
                CoreEvent.OnBanish => ev.SecondaryAmount == (int)ZoneRef.Board || subject.Snapshot?.Zone == ZoneRef.Board,
                CoreEvent.OnReturnToHand => true,
                CoreEvent.OnLeaveField => !departures.Contains(id) && (_unitTops.ContainsKey(id)
                    || batch.Any(e => e.Kind == CoreEvent.OnEnterField && e.Subject?.EntityId == id && !IsCrestEvent(e))),
                _ => false,
            };
            if (fromBoard && _pendingLeaveIds.Add(id))
                EnsureDyingProxy(id, beforeReset.GetValueOrDefault(id, subject));
        }
        }

        // 不再使用冗余的抽牌飞牌遮罩：手牌区自带新卡滑入动画。

        // 敌方（或回放观战时的双方 AI）从手牌打出随从/护符时，内核先发 OnEnterField 再发 OnPlay；
        // 视觉上必须先悬浮展示打出的牌（OnPlay），再让棋子入场现身（OnEnterField），
        List<VmEvent> visualBatch;
        using(BattleFrameTrace.MeasureManaged("events.visualFilter"))
        {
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
                    var playEv = batch[i];
                    batch.RemoveAt(i);
                    batch.Insert(j, playEv);
                    break;
                }
            }
        }

        // 先过滤掉无视觉表现的纯内核计数/触发事件（如 OnBuff / OnRallyCount / 普通计数器变更），
        // 避免这些隐形事件把同一实体发出的连续周期性动作序列（如阿玛利亚的 增益+守护 × 4）错误打断！
        visualBatch = new List<VmEvent>(batch.Count);
        foreach (var ev0 in batch)
        {
            if (HasVisualEffect(ev0) || (ev0.Kind == CoreEvent.OnLeaveField
                && !departures.Contains(ev0.Subject?.EntityId) && _pendingLeaveIds.Contains(ev0.Subject?.EntityId ?? -1)))
                visualBatch.Add(ev0);
        }

        }

        _cinematicEntryBatch.Clear();
        _cinematicResultBatch.Clear();
        _deferredKnockbackLeaderDamage.Clear();
        // 预先统计本批次是否存在超进化撞飞 OnDestroy，供主战者 1 点溢出伤害延后到“撞击主战者那一帧”再播
        var knockbackDestroyOwners = new HashSet<int>();
        foreach (var e0 in visualBatch)
        {
            if (e0.Kind == CoreEvent.OnDestroy && e0.KnockedBackBySuperEvolve)
            {
                int kPid = e0.Subject?.Snapshot?.PlayerId ?? e0.PlayerId;
                if (kPid is 0 or 1) knockbackDestroyOwners.Add(kPid);
            }
        }
        using(BattleFrameTrace.MeasureManaged("events.enqueue"))
        for (int i = 0; i < visualBatch.Count; i++)
        {
            var ev = visualBatch[i];
            // Native visual fences bound direct results. Never consume
            // unrecognized events or look past another attack/clash.
            if(IsCombatFence(ev,"combat_clash"))
            {
                int end=FindDirectCombatExchangeEnd(visualBatch,i);
                List<VmEvent> direct = null;
                if(end>=0)
                {
                    var cand=visualBatch.GetRange(i+1,end-i-1);
                    if(cand.All(IsDirectCombatResult))
                    {
                        direct=cand;
                        EnqueueCrestPulses(direct);
                        i=end;
                    }
                }
                // 随从互殴时，将直接战斗结算按「攻方命中守方」与「守方反击攻方」拆为两拍，
                // 紧贴各自攻击特效命中结束的瞬间分别播放受击与扣血数字！
                EnqueueCombatCasts(ev, end>=0 ? visualBatch[end].SecondaryAmount : 0, direct);
                continue;
            }

            // 超进化撞飞敌方随从引发的主战者 1 点穿透伤害（内核早于 OnDestroy 发出）：
            // 先暂扣主战者血量显示，严格等到被撞飞棋子撞到主战者中心的那一帧再同步触发扣血与伤害数字！
            if (ev.Kind == CoreEvent.OnDamaged
                && ev.KnockedBackBySuperEvolve
                && ev.Subject?.Snapshot?.Zone == ZoneRef.Leader)
            {
                int kPid = ev.Subject?.Snapshot?.PlayerId ?? ev.PlayerId;
                if (knockbackDestroyOwners.Contains(kPid))
                {
                    long lid = ev.Subject?.EntityId ?? -1;
                    if (lid >= 0 && ev.Amount > 0)
                        _pendingLifeDelta[lid] = _pendingLifeDelta.GetValueOrDefault(lid) + ev.Amount;
                    if (!_deferredKnockbackLeaderDamage.TryGetValue(kPid, out var dq))
                        _deferredKnockbackLeaderDamage[kPid] = dq = new Queue<VmEvent>();
                    dq.Enqueue(ev);
                    continue;
                }
            }

            // 合并同一效果/同一来源引起的连续能力自动进化（含自动超进化），全员同拍并行起浮、3D 甩翻回弹并同时下砸；
            // 手动进化 / 手动超进化不参与合并，仍走原有单次主战者+随从联动演出。
            if (TryMatchAutoEvolveWave(visualBatch, i, out var autoEvoEvents, out bool autoEvoSuper, out int autoEvoEnd))
            {
                var rawWave = visualBatch.GetRange(i, autoEvoEnd - i);
                EnqueueCrestPulses(rawWave);
                EnqueueAutoEvolveWave(rawWave, autoEvoEvents, autoEvoSuper);
                i = autoEvoEnd - 1;
                continue;
            }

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
            if (IsFollowerEntryEvent(ev))
            {
                var entries = new List<VmEvent> { ev };
                int next = i + 1;
                while (next < visualBatch.Count && IsFollowerEntryEvent(visualBatch[next])
                    && SameUninterruptedEntryRun(batch, entries[^1], visualBatch[next]))
                {
                    entries.Add(visualBatch[next++]);
                }
                EnqueueFollowerEntries(entries);
                i = next - 1;
                continue;
            }

            if (TryMatchPeriodicSameSourceWave(visualBatch, i, out int periodicEnd))
            {
                var wave = visualBatch.GetRange(i, periodicEnd - i);
                EnqueueCrestPulses(wave);
                EnqueuePeriodicMergedWave(wave);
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
                    var wave = visualBatch.GetRange(i, j - i);
                    EnqueueCrestPulses(wave);
                    EnqueueCostModWave(wave);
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
                    var wave = visualBatch.GetRange(i, j - i);
                    EnqueueCrestPulses(wave);
                    EnqueueBuffWave(wave);
                    i = j - 1;
                    continue;
                }
            }

            EnqueueCrestPulses(new[] { ev });
            EnqueueEvent(ev);
        }

        // 兜底：若存在未被 OnDestroy 消费的暂扣超进化撞飞主战伤害，安全按序补播并销账，绝不残留 _pendingLifeDelta
        foreach (var kv in _deferredKnockbackLeaderDamage)
        {
            int kPid = kv.Key;
            while (kv.Value.Count > 0)
            {
                var rem = kv.Value.Dequeue();
                int dmg = rem.Amount;
                long lid = rem.Subject?.EntityId ?? -1;
                _seq.Enqueue(new Seq().Do(() =>
                {
                    var leader = LeaderCenterOf(kPid);
                    ShakeDamageAmount(dmg);
                    PlayDamageEvent(rem, leader);
                    if (dmg > 0) SpawnDamageFloat(leader, dmg, false);
                    if (lid >= 0 && dmg > 0)
                    {
                        int left = _pendingLifeDelta.GetValueOrDefault(lid) - dmg;
                        if (left > 0) _pendingLifeDelta[lid] = left;
                        else _pendingLifeDelta.Remove(lid);
                        ApplyMotionsToWidgets();
                    }
                }).Wait(0.28f));
            }
        }
        _deferredKnockbackLeaderDamage.Clear();

        _lastEventIdx = log.Count;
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
            CoreEvent.OnAttack or CoreEvent.OnAfterAttack or CoreEvent.OnDamaged or CoreEvent.OnHealed
                or CoreEvent.OnDestroy or CoreEvent.OnBanish or CoreEvent.OnReturnToHand
                or CoreEvent.OnEvolve or CoreEvent.OnSuperEvolve or CoreEvent.OnPlay
                or CoreEvent.OnAbilityActivated or CoreEvent.OnStatsModified or CoreEvent.OnKeywordModified
                or CoreEvent.OnBurialRite or CoreEvent.OnBoardMerge or CoreEvent.OnManeuver
                or CoreEvent.OnInvoke or CoreEvent.OnEnterField or CoreEvent.OnDraw
                or CoreEvent.OnCardBurned or CoreEvent.TurnStart or CoreEvent.TurnEnd
                or CoreEvent.OnTransform or CoreEvent.OnFuse => true,
            CoreEvent.OnCounterChange =>
                ev.CounterName is "combat_clash" or "combat_exchange_end" or "combat_presentation_end"
                || (string.Equals(ev.CounterName, "extra_turn", StringComparison.OrdinalIgnoreCase) && ev.Amount > 0)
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
        var dominantDamage = DominantAbilityDamage(wave);
        if (_shotFxDiagnostics && dominantDamage != null) GD.Print("[ability-damage] path=mixed count=" + wave.Count);
        _seq.Enqueue(new Seq()
            .Do(() =>
            {
                ShakeDamageBeat(wave);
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
                    else if (ev.Kind == CoreEvent.OnDamaged)
                    {
                        if (ev.Amount > 0)
                        {
                            _pendingLifeDelta[sid] = _pendingLifeDelta.GetValueOrDefault(sid) - ev.Amount;
                            if (_pendingLifeDelta[sid] == 0) _pendingLifeDelta.Remove(sid);
                        }
                        PlayDamageEvent(ev, c, ReferenceEquals(ev, dominantDamage));
                        if (ev.Amount > 0) _anims.PlayHitShake(sid);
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
                        var kc = c;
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
            .Wait(Mathf.Max(0.28f, AbilityDamageDuration(dominantDamage))));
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

    private static bool TryReadAutoEvolveStep(List<VmEvent> visualBatch, int index, out VmEvent evolveEv, out bool isSuper, out int nextIndex)
    {
        evolveEv = null;
        isSuper = false;
        nextIndex = index;
        if (index >= visualBatch.Count) return false;

        var cur = visualBatch[index];
        if (cur.IsManualEvolve) return false;

        if (cur.Kind == CoreEvent.OnEvolve)
        {
            if (index + 1 < visualBatch.Count
                && visualBatch[index + 1].Kind == CoreEvent.OnSuperEvolve
                && !visualBatch[index + 1].IsManualEvolve
                && visualBatch[index + 1].Subject?.EntityId == cur.Subject?.EntityId)
            {
                evolveEv = visualBatch[index + 1];
                isSuper = true;
                nextIndex = index + 2;
                return true;
            }
            evolveEv = cur;
            isSuper = false;
            nextIndex = index + 1;
            return true;
        }

        if (cur.Kind == CoreEvent.OnSuperEvolve)
        {
            evolveEv = cur;
            isSuper = true;
            nextIndex = index + 1;
            return true;
        }

        return false;
    }

    /// <summary>
    /// 检测从 start 开始是否存在由同一效果/同一来源连续触发的多个不同随从的能力自动进化（或自动超进化）序列。
    /// 手动进化绝不匹配；遇到不同类型事件、不同能力激活或同一随从重复进化时立即停止，确保后续触发因果顺序不变。
    /// </summary>
    private static bool TryMatchAutoEvolveWave(
        List<VmEvent> visualBatch,
        int start,
        out List<VmEvent> evolveEvents,
        out bool waveIsSuper,
        out int end)
    {
        evolveEvents = null;
        waveIsSuper = false;
        end = start;
        if (start >= visualBatch.Count) return false;

        int j = start;
        object firstAb = null;
        long firstAbSrc = -1;

        var first = visualBatch[start];
        if (first.Kind == CoreEvent.OnAbilityActivated)
        {
            if (!TryReadAutoEvolveStep(visualBatch, start + 1, out _, out _, out _))
                return false;
            firstAb = first.ActivatedAbility;
            firstAbSrc = first.Subject?.EntityId ?? -1;
            j = start + 1;
        }
        else if (!TryReadAutoEvolveStep(visualBatch, start, out _, out _, out _))
        {
            return false;
        }

        if (!TryReadAutoEvolveStep(visualBatch, j, out var firstEvo, out bool expectedSuper, out int nextIdx))
            return false;

        long firstObjSrc = firstEvo.Object?.EntityId ?? -1;
        long firstSid = firstEvo.Subject?.EntityId ?? -1;
        if (firstSid < 0) return false;

        var list = new List<VmEvent> { firstEvo };
        var seenIds = new HashSet<long> { firstSid };
        j = nextIdx;

        while (j < visualBatch.Count)
        {
            if (TryReadAutoEvolveStep(visualBatch, j, out var stepEvo, out bool stepSuper, out int stepNext))
            {
                long stepSid = stepEvo.Subject?.EntityId ?? -1;
                long stepObjSrc = stepEvo.Object?.EntityId ?? -1;
                if (stepSuper == expectedSuper
                    && stepObjSrc == firstObjSrc
                    && stepSid >= 0
                    && seenIds.Add(stepSid))
                {
                    list.Add(stepEvo);
                    j = stepNext;
                    continue;
                }
                break;
            }

            var cur = visualBatch[j];
            if (cur.Kind == CoreEvent.OnAbilityActivated
                && firstAb != null
                && ReferenceEquals(cur.ActivatedAbility, firstAb)
                && (cur.Subject?.EntityId ?? -1) == firstAbSrc
                && TryReadAutoEvolveStep(visualBatch, j + 1, out var bridgedEvo, out bool bridgedSuper, out int bridgedNext))
            {
                long bSid = bridgedEvo.Subject?.EntityId ?? -1;
                long bObjSrc = bridgedEvo.Object?.EntityId ?? -1;
                if (bridgedSuper == expectedSuper
                    && bObjSrc == firstObjSrc
                    && bSid >= 0
                    && seenIds.Add(bSid))
                {
                    list.Add(bridgedEvo);
                    j = bridgedNext;
                    continue;
                }
            }
            break;
        }

        if (list.Count < 2) return false;
        evolveEvents = list;
        waveIsSuper = expectedSuper;
        end = j;
        return true;
    }

    /// <summary>
    /// 将同一效果引起的多个随从能力自动进化/自动超进化合并为同一拍并行播放，
    /// 队列仅等待这一整批并行动画播完一次，随后按原顺序继续执行进化触发的后续事件。
    /// </summary>
    private void EnqueueAutoEvolveWave(List<VmEvent> rawWave, List<VmEvent> evolveEvents, bool isSuper)
    {
        // 先将本批全部目标挂入「未播进化」账本，保持进化前立绘与身材，直到统一翻面中点同帧变身
        foreach (var ev in evolveEvents)
        {
            long sid = ev.Subject?.EntityId ?? -1;
            if (sid >= 0) _pendingEvolveVisual.Add(sid);
        }

        VmEvent firstAbEv = rawWave.FirstOrDefault(e => e.Kind == CoreEvent.OnAbilityActivated);
        var trackIds = new List<long>(evolveEvents.Count);

        _seq.Enqueue(new Seq()
            .MarkBlocking(false)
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

                float totalDur = isSuper ? 0.78f : 0.72f;
                bool shakePlayed = false;

                foreach (var ev in evolveEvents)
                {
                    long sid = ev.Subject?.EntityId ?? -1;
                    if (sid >= 0) _evolvingElevatedIds.Add(sid);
                }
                ApplyMotionsToWidgets();

                foreach (var ev in evolveEvents)
                {
                    var itemEv = ev;
                    long itemSid = itemEv.Subject?.EntityId ?? -1;
                    int itemOwnerPid = itemEv.Subject?.Snapshot?.PlayerId ?? (itemEv.PlayerId >= 0 ? itemEv.PlayerId : 1);

                    if (itemSid >= 0)
                    {
                        trackIds.Add(itemSid);
                        _anims.PlayEvolve(
                            itemSid,
                            super: isSuper,
                            isManual: false,
                            duration: totalDur,
                            onFlipMidpoint: () =>
                            {
                                Vector2 c = CenterOf(itemEv.Subject, itemOwnerPid) + new Vector2(0f, isSuper ? -88f : -74f);
                                _vfx.PlayEvolve(c, isSuper);
                                SpawnBurst(
                                    c,
                                    isSuper ? 34 : 28,
                                    isSuper ? 210f : 180f,
                                    isSuper ? new Color("C084FC") : new Color("F59E0B"),
                                    isSuper ? 0.75f : 0.70f,
                                    isSuper ? -40f : -30f,
                                    isSuper ? 3.6f : 3.4f);
                                _pendingEvolveVisual.Remove(itemSid);
                                ApplyMotionsToWidgets();
                            },
                            onSlamImpact: () =>
                            {
                                Vector2 basePos = CenterOf(itemEv.Subject, itemOwnerPid) + new Vector2(0f, BoardUnitWidget.UnitH * 0.36f);
                                _vfx.PlayEvolveSlamImpact(basePos, isManual: false, isSuper: isSuper);
                                if (!shakePlayed)
                                {
                                    shakePlayed = true;
                                    _battleBackdrop?.PlayEvolveImpact(isSuper ? 4.5f : 3.8f, 0.11f);
                                }
                            },
                            onFinished: () =>
                            {
                                _pendingEvolveVisual.Remove(itemSid);
                                _evolvingElevatedIds.Remove(itemSid);
                                ApplyMotionsToWidgets();
                            },
                            peakOffsetOverride: null);
                    }
                    else
                    {
                        Vector2 c = CenterOf(itemEv.Subject, itemOwnerPid);
                        _vfx.PlayEvolve(c, isSuper);
                        SpawnBurst(
                            c,
                            isSuper ? 32 : 26,
                            isSuper ? 200f : 170f,
                            isSuper ? new Color("C084FC") : new Color("F59E0B"),
                            isSuper ? 0.70f : 0.65f,
                            isSuper ? -40f : -30f,
                            isSuper ? 3.5f : 3.2f);
                    }
                }
            })
            .WaitWhile(() => trackIds.Any(id => _anims.IsTrackRunning(id))));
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
                        var c = CenterOf(ev.Subject, ownerPid);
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

    private static VmEvent DominantAbilityDamage(IEnumerable<VmEvent> wave)
        => wave.Where(e => e.Kind == CoreEvent.OnDamaged && e.VisualAbilityDamage == true)
            .OrderByDescending(e => e.Amount).FirstOrDefault();

    private static float AbilityDamageDuration(VmEvent ev)
        => ev?.VisualAbilityDamage == true ? AbilityDamageFxLibrary.Duration(ev.Amount) : 0f;

    private void ShakeDamageAmount(int amount)
    {
        if(_battleBackdrop?.PlayDamageImpact(amount)==true&&_shotFxDiagnostics)
            GD.Print($"[damage-impact] amount={amount} count={_battleBackdrop.ImpactShakeCount} frame={Engine.GetProcessFrames()}");
    }

    private void ShakeDamageBeat(IReadOnlyList<VmEvent> events)
    {
        int largest=0;
        for(int i=0;i<events.Count;i++)
            if(events[i].Kind==CoreEvent.OnDamaged)
                largest=Math.Max(largest,events[i].Amount);
        ShakeDamageAmount(largest);
    }

    private void PlayDamageEvent(VmEvent ev, Vector2 center, bool dominant = true)
    {
        _vfx.PlayDamage(center, ev.Amount);
        if (ev.VisualAbilityDamage == true)
            _vfx.DisplayAbilityDamage(center, ev.Amount, dominant);
        if (_shotFxDiagnostics)
            GD.Print($"[ability-damage] amount={ev.Amount} source={(ev.VisualAbilityDamage == true ? "ability" : ev.VisualAbilityDamage == false ? "combat" : "unknown")} tier={(ev.VisualAbilityDamage == true ? AbilityDamageFxLibrary.Tier(ev.Amount) : -1)} dominant={dominant}");
    }

    private static bool IsCombatFence(VmEvent ev,string name)
        => ev.Kind==CoreEvent.OnCounterChange && string.Equals(ev.CounterName,name,StringComparison.Ordinal);

    private static bool SameCombatPair(VmEvent a,VmEvent b)
        => a.Subject?.EntityId>=0 && a.Object?.EntityId>=0 &&
            a.Subject?.EntityId==b.Subject?.EntityId && a.Object?.EntityId==b.Object?.EntityId;

    private static int FindDirectCombatExchangeEnd(List<VmEvent> wave,int start)
    {
        for(int i=start+1;i<wave.Count;i++)
        {
            var e=wave[i];
            if(IsCombatFence(e,"combat_exchange_end"))
                return SameCombatPair(wave[start],e)?i:-1;
            if(e.Kind==CoreEvent.OnAttack || IsCombatFence(e,"combat_clash") ||
                IsCombatFence(e,"combat_presentation_end"))break;
        }
        return -1;
    }

    private static bool IsDirectCombatResult(VmEvent e)
        => (e.Kind==CoreEvent.OnDamaged && e.VisualAbilityDamage==false) ||
            e.Kind==CoreEvent.OnHealed ||
            (e.Kind==CoreEvent.OnKeywordModified && e.CounterName=="barrier" && e.Amount==-1);

    private void AdjustPendingCombatLife(long id,int change)
    {
        if(id<0||change==0)return;
        int next=_pendingLifeDelta.GetValueOrDefault(id)+change;
        if(next==0)_pendingLifeDelta.Remove(id);else _pendingLifeDelta[id]=next;
    }

    // Combat is a serial visual queue, not a global input lock. A later
    // legal mouse attack can be submitted while this pair's effects play.
    // Only the explicit regression fixture restores the three old gate bits.
    private Seq NewCombatPresentationSeq()
        => _shotLegacyCombatBlocking ? new Seq().MarkBlocking() : new Seq();

    private readonly Dictionary<int, Queue<VmEvent>> _deferredKnockbackLeaderDamage = new();

    private void ReserveCombatResultDeltas(List<VmEvent> direct)
    {
        if (direct == null) return;
        foreach(var ev in direct)
        {
            long id=ev.Subject?.EntityId??-1;
            if(ev.Kind==CoreEvent.OnDamaged && ev.Amount>0)AdjustPendingCombatLife(id,ev.Amount);
            if(ev.Kind==CoreEvent.OnHealed && ev.Amount>0)AdjustPendingCombatLife(id,-ev.Amount);
            if(id>=0 && ev.Kind==CoreEvent.OnKeywordModified)
                _pendingCombatBarrierBreak[id]=_pendingCombatBarrierBreak.GetValueOrDefault(id)+1;
        }
    }

    private void PlayCombatResultBeatNow(List<VmEvent> beat)
    {
        if (beat == null || beat.Count == 0) return;
        if(_shotFxDiagnostics)GD.Print($"[combat-show] result-beat frame={Engine.GetProcessFrames()} events={beat.Count} damage={beat.Count(e=>e.Kind==CoreEvent.OnDamaged&&e.Amount>0)}");
        ShakeDamageBeat(beat);
        foreach(var ev in beat)
        {
            long id=ev.Subject?.EntityId??-1;
            int owner=ev.Subject?.Snapshot?.PlayerId??(ev.PlayerId>=0?ev.PlayerId:1);
            Vector2 c=CenterOf(ev.Subject,owner);
            if(_shotFxDiagnostics)GD.Print($"[combat-show] result frame={Engine.GetProcessFrames()} kind={ev.Kind} id={id} amount={ev.Amount}");
            if(ev.Kind==CoreEvent.OnDamaged && ev.Amount>0)
            {
                PlayDamageEvent(ev,c);
                SpawnDamageFloat(c,ev.Amount,false);
                if(id>=0 && !_hoveringAttackers.ContainsKey(id)) _anims.PlayHitShake(id);
                AdjustPendingCombatLife(id,-ev.Amount);
            }
            else if(ev.Kind==CoreEvent.OnHealed && ev.Amount>0)
            {
                _vfx.PlayHeal(c,ev.Amount);
                SpawnDamageFloat(c,ev.Amount,true);
                AdjustPendingCombatLife(id,ev.Amount);
            }
            else if(ev.Kind==CoreEvent.OnKeywordModified)
            {
                if(id>=0)
                {
                    int pending=_pendingCombatBarrierBreak.GetValueOrDefault(id)-1;
                    if(pending<=0)_pendingCombatBarrierBreak.Remove(id);else _pendingCombatBarrierBreak[id]=pending;
                }
                _vfx.PlayBarrierBreak(c);
                SpawnBurst(c,14,115f,new Color("38BDF8"),.45f,-15f,2.8f);
            }
        }
        ApplyMotionsToWidgets();
    }

    private void EnqueueCombatResults(List<VmEvent> direct)
    {
        ReserveCombatResultDeltas(direct);
        _seq.Enqueue(NewCombatPresentationSeq().Do(() => PlayCombatResultBeatNow(direct))
            .Wait(direct.Count>0 ? .42f : 0f));
    }

    private void EnqueueDamageWave(List<VmEvent> wave)
    {
        var dominantDamage = DominantAbilityDamage(wave);
        if (_shotFxDiagnostics && dominantDamage != null) GD.Print("[ability-damage] path=wave count=" + wave.Count);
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
                ShakeDamageBeat(wave);
                foreach (var ev in wave)
                {
                    int ownerPid = ev.Subject?.Snapshot?.PlayerId ?? (ev.PlayerId >= 0 ? ev.PlayerId : 1);
                    long sid = ev.Subject?.EntityId ?? -1;
                    int dmg = ev.Amount;
                    Vector2 c = CenterOf(ev.Subject, ownerPid);
                    PlayDamageEvent(ev, c, ReferenceEquals(ev, dominantDamage));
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
            .Wait(Mathf.Max(0.42f, AbilityDamageDuration(dominantDamage))));
    }

    private bool IsFollowerEntryEvent(VmEvent ev)
    {
        if (ev.Kind != CoreEvent.OnEnterField || ev.Subject is not { } s || s.EntityId < 0
            || s.Snapshot?.Zone != ZoneRef.Board) return false;
        var def = s.Snapshot.Def ?? _ctrl.State.CardDefOf(s.Snapshot.CardId);
        return def?.Kind == ShadowverseFan.KernelV3.Ast.CardKind.Follower ||
            BattleFxProfiles.ManualAmuletEntry(def)!=null;
    }

    private static bool SameUninterruptedEntryRun(List<VmEvent> raw, VmEvent previous, VmEvent next)
    {
        if (previous.Subject?.EntityId == next.Subject?.EntityId) return false;
        int a = raw.IndexOf(previous), b = raw.IndexOf(next);
        if (a < 0 || b <= a) return false;
        // Only paired entry bookkeeping may cross the grouping boundary.
        // Abilities, attacks, death and any new action remain hard barriers.
        int owner = next.Subject?.Snapshot?.PlayerId ?? next.PlayerId;
        for (int i = a + 1; i < b; i++)
        {
            var e = raw[i];
            if (e.Kind == CoreEvent.OnSummon && e.Subject?.EntityId == previous.Subject?.EntityId) continue;
            if ((e.Kind == CoreEvent.OnRallyCount || (e.Kind == CoreEvent.OnCounterChange
                    && string.Equals(e.CounterName, "rally", StringComparison.OrdinalIgnoreCase)))
                && (e.PlayerId == owner || e.Subject?.Snapshot?.PlayerId == owner)) continue;
            return false;
        }
        return true;
    }

    private sealed record VisualEntry(EntityRef Subject, int PlayerId, EntryFxProfile Profile);

    private void EnqueueFollowerEntries(IReadOnlyList<VmEvent> events)
    {
        var entries = new List<VisualEntry>();
        foreach (var ev in events)
        {
            if (ev.Subject is not { } s || s.EntityId < 0) continue;
            int pid = s.Snapshot?.PlayerId ?? ev.PlayerId;
            if (pid is < 0 or > 1) continue;
            var def = s.Snapshot?.Def ?? _ctrl.State.CardDefOf(s.Snapshot?.CardId ?? 0);
            var fx = _shotEntryProfiles is { Count: > 0 } ? _shotEntryProfiles.Dequeue() : BattleFxProfiles.Entry(def,_ctrl.State.Pool?.PoolId);
            _pendingEnterIds.Add(s.EntityId);
            if (!_visualRows[pid].Contains(s.EntityId))
                _anims.PrepareEnter(s.EntityId, BoardUnitWidget.UnitH);
            entries.Add(new VisualEntry(s, pid, fx));
        }
        // A fullscreen is a true ordering barrier. Only adjacent locals in the
        // same uninterrupted native entry run may play in parallel.
        var locals = new List<VisualEntry>();
        void Flush()
        {
            if (locals.Count == 0) return;
            QueueLocalEntryRun(locals.ToArray());
            locals.Clear();
        }
        foreach (var entry in entries)
        {
            if (!entry.Profile.FullScreen) { locals.Add(entry); continue; }
            Flush();
            QueueFullscreenEntry(entry);
        }
        Flush();
    }

    private Dictionary<long, Vector2> PredictEntryCenters(IReadOnlyList<VisualEntry> entries)
    {
        var result = new Dictionary<long, Vector2>();
        foreach (var side in entries.GroupBy(e => e.PlayerId))
        {
            int pid = side.Key;
            var arriving = side.Select(e => (long)e.Subject.EntityId).ToHashSet();
            var board = _ctrl.Board(pid).Take(5).Select(e => (long)e.EntityId).ToList();
            var row = new List<long>(_visualRows[pid]);
            bool IsStillPending(long id) => _pendingEnterIds.Contains(id) && !arriving.Contains(id);
            row.RemoveAll(id => !_pendingLeaveIds.Contains(id) && (!board.Contains(id) || IsStillPending(id)));
            for (int i = 0; i < board.Count; i++)
            {
                long id = board[i];
                if (IsStillPending(id) || row.Contains(id)) continue;
                int next = board.FindIndex(i + 1, row.Contains);
                if (next < 0) row.Add(id);
                else row.Insert(row.IndexOf(board[next]), id);
            }
            foreach (long id in arriving)
                if (_pendingLeaveIds.Contains(id) && !row.Contains(id)) row.Add(id);
            foreach (var e in side)
            {
                int index = row.IndexOf(e.Subject.EntityId);
                result[e.Subject.EntityId] = index >= 0
                    ? ComputeSlotTopLeft(pid, index, row.Count)
                        + new Vector2(BoardUnitWidget.UnitW, BoardUnitWidget.UnitH) * .5f
                    : CenterOf(e.Subject, pid);
            }
        }
        return result;
    }

    private bool ReflowExistingForEntries(IReadOnlyList<VisualEntry> entries)
    {
        bool anyShifted = false;
        foreach (var e in entries) _pendingEnterIds.Remove(e.Subject.EntityId);
        foreach (var side in entries.GroupBy(e => e.PlayerId))
        {
            int pid = side.Key;
            var arriving = side.Select(e => (long)e.Subject.EntityId).ToHashSet();
            foreach (long id in arriving)
                if (_pendingLeaveIds.Contains(id) && !_visualRows[pid].Contains(id))
                    _visualRows[pid].Add(id);
            var offsets = new Dictionary<long, Vector2>();
            foreach (var (id, target) in ComputeVisualSlotTargets(pid))
            {
                if (!_unitTops.TryGetValue(id, out var top)) continue;
                if (arriving.Contains(id))
                {
                    _anims.PinAtOldSlot(id, target, top);
                }
                else
                {
                    Vector2 delta = target - top;
                    if (delta.LengthSquared() > 4f) anyShifted = true;
                    offsets[id] = delta;
                }
            }
            _anims.PlayLayoutReflowTo(offsets);
        }
        return anyShifted;
    }

    private void RevealEntries(IReadOnlyList<VisualEntry> entries)
    {
        ReflowExistingForEntries(entries);
        foreach (var entry in entries)
            _anims.PlayEnter(entry.Subject.EntityId, BoardUnitWidget.UnitH);
        if (_shotFxDiagnostics) GD.Print($"[vfx-shot] reveal group={entries.Count}");
    }

    private void QueueLocalEntryRun(VisualEntry[] entries)
    {
        float duration = entries.Max(e => e.Profile.Duration);
        Dictionary<long, Vector2> centers = null;
        bool existingShifted = false;
        var visuals = new (EntryFxProfile profile, Vector2 center, float progress)[entries.Length];
        // 先让既有随从让道移位，再在新随从真正出场落位的那一刻同步播放出场特效与新棋子入场动画！
        _seq.Enqueue(new Seq()
            .Do(() =>
            {
                centers = PredictEntryCenters(entries);
                existingShifted = ReflowExistingForEntries(entries);
                if (_shotFxDiagnostics) GD.Print($"[vfx-shot] local batch={entries.Length} duration={duration:F2} shifted={existingShifted} ids={string.Join(",", entries.Select(e => e.Profile.Template))}");
            })
            .ThenIf(() => existingShifted, new Anim(0.16f, Ease.Linear, _ => { }))
            .Do(() =>
            {
                foreach (var entry in entries)
                    _anims.PlayEnter(entry.Subject.EntityId, BoardUnitWidget.UnitH);
                if (_shotFxDiagnostics) GD.Print($"[vfx-shot] reveal group={entries.Length}");
            })
            .Then(new Anim(duration, Ease.Linear, t =>
            {
                for (int i = 0; i < entries.Length; i++)
                {
                    var e = entries[i];
                    visuals[i] = (e.Profile, centers[e.Subject.EntityId], t);
                }
                _vfx?.DisplayLocalEntries(visuals);
            }, () =>
            {
                _vfx?.DisplayLocalEntries(null);
            })));
    }

    private void QueueFullscreenEntry(VisualEntry entry)
    {
        _cinematicEntryBatch.Add((entry.Subject.EntityId, entry.Subject.EntrySerial));
        QueueFullscreenMovie(entry.Profile, () => RevealEntries(new[]{entry}), "follower");
    }

    // Native result callbacks are not a second cinematic for a source whose
    // entry/cast already owns one. Unrelated sources still get their own FIFO
    // movie. Batch-local sets must not suppress later activations of a follower.
    private void QueueResultMovie(EntityRef? origin, string template, string source)
    {
        if(origin is {} entity)
        {
            var key=(entity.EntityId,entity.EntrySerial);
            if(_cinematicSpellCasts.Contains(key) || _cinematicEntryBatch.Contains(key) ||
                !_cinematicResultBatch.Add(key)) return;
        }
        QueueFullscreenMovie(new(template,new Color("FDE047"),new Color("A855F7"),1f,
            BattleFxProfiles.DefaultEntryDuration(template),true),null,source);
    }

    // Both board entrance and spell cast use the same exclusive FIFO movie.
    // A spell has no board-reveal callback: its normal native events remain
    // queued behind the movie, never constructing an artificial board entity.
    private void QueueFullscreenMovie(EntryFxProfile profile, Action reveal, string source)
    {
        bool revealed=false;
        _seq.Enqueue(new Seq().MarkBlocking().Do(()=>
        {
            if(_shotFxDiagnostics)GD.Print($"[vfx-shot] full start={profile.Template} source={source}");
            _fullEntryFx?.Begin(profile);
        }).WaitWhile(()=>
        {
            if(_fullEntryFx==null)return false;
            if(!revealed && _fullEntryFx.Progress>=.45f)
            {
                revealed=true;
                if(reveal!=null)
                {
                    if(_shotFxDiagnostics)GD.Print($"[full-media] reveal template={profile.Template} progress={_fullEntryFx.Progress:F3} position={_fullEntryFx.MediaPosition:F3} video={_fullEntryFx.UsingVideo}");
                    reveal();
                }
            }
            return _fullEntryFx.Running;
        }).Do(()=>
        {
            if(!revealed)reveal?.Invoke();
            _fullEntryFx?.ClearFx();
            if(_shotFxDiagnostics)GD.Print($"[vfx-shot] full end={profile.Template} decoder={_fullEntryFx?.DecoderActive??false}");
        }));
    }

    private void EnqueueEvent(VmEvent ev)
    {
        int ownerPid = ev.Subject?.Snapshot?.PlayerId ?? (ev.PlayerId >= 0 ? ev.PlayerId : 1);
        long sid = ev.Subject?.EntityId ?? -1;


        switch (ev.Kind)
        {
            case CoreEvent.OnAttack:
                if(sid>=0)_seq.Enqueue(new Seq().WaitWhile(()=>ProfileAttackPending)
                    .Do(()=>{if(_profiledHoverId>=0)FinishCombatHoverPair(_profiledHoverId);})
                    .WaitWhile(()=>_hoveringAttackers.Values.Any(h=>h.Returning)).Then(CreateAttackLift(sid,ev.Object)));
                break;
            case CoreEvent.OnCounterChange when ev.CounterName=="combat_clash":
                EnqueueCombatCasts(ev,0);
                break;
            case CoreEvent.OnCounterChange when ev.CounterName=="combat_presentation_end":
                _seq.Enqueue(NewCombatPresentationSeq().WaitWhile(()=>ProfileAttackPending)
                    .Do(()=>FinishCombatHoverPair(sid))
                    .WaitWhile(()=>_hoveringAttackers.Values.Any(h=>h.Returning)));
                break;
            case CoreEvent.OnCounterChange when ev.CounterName=="combat_exchange_end":
                break; // non-groupable or split batch retains individual events
            case CoreEvent.OnAfterAttack:
                _seq.Enqueue(new Seq().WaitWhile(()=>ProfileHoverPending(sid)).Do(()=>
                {
                    if(_profiledHoverId==sid)FinishCombatHoverPair(sid);
                    else if(!_pendingLeaveIds.Contains(sid))EndAttackHover(sid);
                }));
                break;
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
                        ShakeDamageAmount(dmg);
                        PlayDamageEvent(ev, c);
                        if (dmg > 0) SpawnDamageFloat(c, dmg, false);
                        if (sid >= 0 && ev.VisualAbilityDamage != false && !_hoveringAttackers.ContainsKey(sid))
                            _anims.PlayHitShake(sid);

                        // 播到这一帧才销账：盾牌数字与伤害飘字同帧跳变。
                        if (sid >= 0 && dmg > 0)
                        {
                            int left = _pendingLifeDelta.GetValueOrDefault(sid) - dmg;
                            if (left > 0) _pendingLifeDelta[sid] = left;
                            else _pendingLifeDelta.Remove(sid);
                            ApplyMotionsToWidgets();
                        }
                    })
                    .Wait(Mathf.Max(0.36f, AbilityDamageDuration(ev))));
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
            case CoreEvent.OnBanish:
            case CoreEvent.OnReturnToHand:
            case CoreEvent.OnLeaveField:
            {
                if (!_pendingLeaveIds.Contains(sid)) break;
                bool knock = ev.Kind == CoreEvent.OnDestroy && ev.KnockedBackBySuperEvolve;
                var leave = new Seq().WaitWhile(() => ProfileHoverPending(sid)).Do(()=>
                {
                    if(_shotFxDiagnostics)GD.Print($"[combat-show] departure-start id={sid} frame={Engine.GetProcessFrames()} knock={knock}");
                    EndAttackHover(sid,leaving:true);
                });
                leave.Then(_anims.CreateDeparture(sid, knock, () =>
                {
                    var c = CenterOf(ev.Subject, ownerPid) + _anims.MotionOf(sid).Offset;
                    if (knock) return LeaderCenterOf(ownerPid) - c;
                    if (ev.Kind == CoreEvent.OnDestroy)
                    {
                        _vfx.PlayDestroy(c);
                        SpawnBurst(c, 22, 150f, new Color("93C5FD"), 0.65f);
                    }
                    else if (ev.Kind == CoreEvent.OnBanish)
                    {
                        _vfx.PlayBanish(c);
                        SpawnBurst(c, 18, 140f, new Color("A78BFA"), 0.60f);
                    }
                    else if (ev.Kind == CoreEvent.OnReturnToHand)
                        return (ownerPid == _ctrl.MyPlayerId ? _handRect.GetCenter() : EnemyHandAnchor()) - c;
                    return new Vector2(0f, -20f);
                }));
                if (knock)
                {
                    // 取出此前暂扣的敌方主战者 1 点超进化穿透伤害，严格等到棋子撞上主战者中心的这一帧才同步结算！
                    VmEvent deferredLeaderDmg = null;
                    if (_deferredKnockbackLeaderDamage.TryGetValue(ownerPid, out var dq) && dq.Count > 0)
                        deferredLeaderDmg = dq.Dequeue();
                    leave.Do(() =>
                    {
                        var leader = LeaderCenterOf(ownerPid);
                        _vfx.PlayDestroy(leader);
                        SpawnBurst(leader, 24, 165f, new Color("C084FC"), 0.65f);
                        if (deferredLeaderDmg != null)
                        {
                            int dmg = deferredLeaderDmg.Amount;
                            long lid = deferredLeaderDmg.Subject?.EntityId ?? -1;
                            ShakeDamageAmount(dmg);
                            PlayDamageEvent(deferredLeaderDmg, leader);
                            if (dmg > 0) SpawnDamageFloat(leader, dmg, false);
                            if (lid >= 0 && dmg > 0)
                            {
                                int left = _pendingLifeDelta.GetValueOrDefault(lid) - dmg;
                                if (left > 0) _pendingLifeDelta[lid] = left;
                                else _pendingLifeDelta.Remove(lid);
                                ApplyMotionsToWidgets();
                            }
                        }
                    }).Wait(0.24f);
                }
                _seq.Enqueue(leave.Do(() => FinishDeparture(sid, ownerPid)).Wait(0.22f));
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
                // TurnRunner emits a genuine spell OnPlay from Zone.None after
                // payment and removal from hand. No movie for merely viewing or
                // selecting the card, or for replaying a board ability.
                if (ev.Subject is {} cast && cast.Snapshot?.Zone == ZoneRef.None &&
                    BattleFxProfiles.Spell(playedDef,_ctrl.State.Pool?.PoolId) is {} spellFx)
                {
                    _cinematicSpellCasts.Add((cast.EntityId, cast.EntrySerial));
                    QueueFullscreenMovie(spellFx, null, "spell");
                }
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
                                Vector2 uc = CenterOf(evSubj, ownerPid);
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
                        var c = CenterOf(ev.Subject, ownerPid);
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
                    // Preserve the real rule result without the legacy second
                    // screen-wide overlay. The gate stays reserved for its named cards.
                    QueueResultMovie(ev.Subject, "full_rift", "extra-turn-result");
                    int recipient = ev.PlayerId >= 0 ? ev.PlayerId : ownerPid;
                    _seq.Enqueue(new Seq().Do(() =>
                    {
                        _vfx.PlayExtraTurnNotice(LeaderCenterOf(recipient), extraCnt);
                        if (_shotFxDiagnostics) GD.Print($"[gate-fixture] extra-turn presentation=notice amount={extraCnt}");
                    }).Wait(.45f));
                }
                else if (string.Equals(cname, "special_win", StringComparison.OrdinalIgnoreCase))
                {
                    QueueResultMovie(ev.Subject, "full_cathedral", "special-win-result");
                    int recipient = ev.PlayerId >= 0 ? ev.PlayerId : ownerPid;
                    _seq.Enqueue(new Seq().Do(() =>
                    {
                        _vfx.PlaySpecialWinNotice(LeaderCenterOf(recipient));
                        if(_shotFxDiagnostics)GD.Print("[legacy-movie-proof] special-win presentation=notice");
                    }).Wait(.45f));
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

                if (sid < 0) break;
                _pendingEnterIds.Add(sid);
                // 同一张牌回手后立即重打时，让旧替身先完成离场。
                if (!_visualRows[ownerPid].Contains(sid))
                    _anims.PrepareEnter(sid, BoardUnitWidget.UnitH);

                bool shifted = false;
                _seq.Enqueue(new Seq()
                    .Do(() =>
                    {
                        _pendingEnterIds.Remove(sid);
                        shifted = TriggerBoardReflow(ownerPid, sid);
                    })
                    .ThenIf(() => shifted, new Anim(0.16f, Ease.Linear, _ => { }))
                    .Do(() =>
                    {
                        Vector2 c = CenterOf(ev.Subject, ownerPid);
                        _vfx.PlayEnterField(c);
                        SpawnBurst(c + new Vector2(0f, BoardUnitWidget.UnitH * 0.4f),
                                   12, 95f, new Color("A5B4FC"), 0.45f, -40f, 2.6f);
                        _anims.PlayEnter(sid, BoardUnitWidget.UnitH);
                    })
                    .Wait(0.28f));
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
                // 取消冗余的卡背飞入动画（手牌区自身已有卡片加入动画，避免重复播放）
                bool isMine = ev.PlayerId < 0 || ev.PlayerId == _ctrl.MyPlayerId;
                if (!isMine)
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
                // 先挂进「未播进化」账本，棋子保持进化前的外框与身材，直到高空翻转正中瞬间才变身！
                if (sid >= 0) _pendingEvolveVisual.Add(sid);
                bool isManualEvo = ev.IsManualEvolve;

                // 仅「手动进化」阻塞玩家输入；能力自动进化不锁输入，允许玩家正常预操作！
                _seq.Enqueue(new Seq()
                    .MarkBlocking(isManualEvo)
                    .Do(() =>
                    {
                        // 仅「手动进化」播放主战者进化动画/视频；能力效果自动进化只播随从棋子自身进化动画
                        float leaderDur = isManualEvo ? TriggerLeaderEvolveCutIn(ownerPid, isSuper: false) : 0f;
                        float totalDur = leaderDur > 0.65f ? leaderDur : 0.72f;
                        if (sid >= 0)
                        {
                            Vector2? peakOff = ComputeAllyManualEvolvePeakOffset(ev.Subject, ownerPid, isManualEvo);
                            _evolvingElevatedIds.Add(sid);
                            ApplyMotionsToWidgets();
                            _anims.PlayEvolve(
                                sid,
                                super: false,
                                isManual: isManualEvo,
                                duration: totalDur,
                                onFlipMidpoint: () =>
                                {
                                    Vector2 c = CenterOf(ev.Subject, ownerPid) + (peakOff ?? new Vector2(0f, isManualEvo ? -108f : -74f));
                                    _vfx.PlayEvolve(c, false);
                                    SpawnBurst(c, 28, 180f, new Color("F59E0B"), 0.70f, -30f, 3.4f);
                                    _pendingEvolveVisual.Remove(sid);
                                    ApplyMotionsToWidgets();
                                },
                                onSlamImpact: () =>
                                {
                                    Vector2 basePos = CenterOf(ev.Subject, ownerPid) + new Vector2(0f, BoardUnitWidget.UnitH * 0.36f);
                                    _vfx.PlayEvolveSlamImpact(basePos, isManual: isManualEvo, isSuper: false);
                                    if (isManualEvo)
                                        _battleBackdrop?.PlayEvolveImpact(10.5f, 0.20f);
                                    else
                                        _battleBackdrop?.PlayEvolveImpact(3.5f, 0.10f);
                                },
                                onFinished: () =>
                                {
                                    _pendingEvolveVisual.Remove(sid);
                                    _evolvingElevatedIds.Remove(sid);
                                    ApplyMotionsToWidgets();
                                },
                                peakOffsetOverride: peakOff);
                        }
                        else
                        {
                            Vector2 c = CenterOf(ev.Subject, ownerPid);
                            _vfx.PlayEvolve(c, false);
                            SpawnBurst(c, 26, 170f, new Color("F59E0B"), 0.65f, -30f, 3.2f);
                        }
                    })
                    .WaitWhile(() => (sid >= 0 && _anims.IsTrackRunning(sid))
                                     || (_leaderEvolveOverlay != null
                                         && GodotObject.IsInstanceValid(_leaderEvolveOverlay)
                                         && _leaderEvolveOverlay.IsPlaying)));
                break;

            case CoreEvent.OnSuperEvolve:
                if (sid >= 0) _pendingEvolveVisual.Add(sid);
                bool isManualSuperEvo = ev.IsManualEvolve;

                // 仅「手动超进化」阻塞玩家输入；能力自动超进化不锁输入，允许玩家正常预操作！
                _seq.Enqueue(new Seq()
                    .MarkBlocking(isManualSuperEvo)
                    .Do(() =>
                    {
                        // 仅「手动超进化」播放主战者进化动画/视频；能力效果自动超进化只播随从棋子自身动画
                        float leaderDur = isManualSuperEvo ? TriggerLeaderEvolveCutIn(ownerPid, isSuper: true) : 0f;
                        float totalDur = leaderDur > 0.65f ? leaderDur : 0.78f;
                        if (sid >= 0)
                        {
                            Vector2? peakOff = ComputeAllyManualEvolvePeakOffset(ev.Subject, ownerPid, isManualSuperEvo);
                            _evolvingElevatedIds.Add(sid);
                            ApplyMotionsToWidgets();
                            _anims.PlayEvolve(
                                sid,
                                super: true,
                                isManual: isManualSuperEvo,
                                duration: totalDur,
                                onFlipMidpoint: () =>
                                {
                                    Vector2 c = CenterOf(ev.Subject, ownerPid) + (peakOff ?? new Vector2(0f, isManualSuperEvo ? -124f : -88f));
                                    _vfx.PlayEvolve(c, true);
                                    SpawnBurst(c, 34, 210f, new Color("C084FC"), 0.75f, -40f, 3.6f);
                                    _pendingEvolveVisual.Remove(sid);
                                    ApplyMotionsToWidgets();
                                },
                                onWindupStart: () =>
                                {
                                    if (isManualSuperEvo)
                                    {
                                        Vector2 airCenter = CenterOf(ev.Subject, ownerPid) + (peakOff ?? new Vector2(0f, -124f));
                                        _vfx.PlaySuperEvolveCharge(airCenter, 0.30f);
                                    }
                                },
                                onSlamImpact: () =>
                                {
                                    Vector2 basePos = CenterOf(ev.Subject, ownerPid) + new Vector2(0f, BoardUnitWidget.UnitH * 0.36f);
                                    _vfx.PlayEvolveSlamImpact(basePos, isManual: isManualSuperEvo, isSuper: true);
                                    if (isManualSuperEvo)
                                        _battleBackdrop?.PlayEvolveImpact(15.5f, 0.25f);
                                    else
                                        _battleBackdrop?.PlayEvolveImpact(4.0f, 0.10f);
                                },
                                onFinished: () =>
                                {
                                    _pendingEvolveVisual.Remove(sid);
                                    _evolvingElevatedIds.Remove(sid);
                                    ApplyMotionsToWidgets();
                                },
                                peakOffsetOverride: peakOff);
                        }
                        else
                        {
                            Vector2 c = CenterOf(ev.Subject, ownerPid);
                            _vfx.PlayEvolve(c, true);
                            SpawnBurst(c, 32, 200f, new Color("C084FC"), 0.70f, -40f, 3.5f);
                        }
                    })
                    .WaitWhile(() => (sid >= 0 && _anims.IsTrackRunning(sid))
                                     || (_leaderEvolveOverlay != null
                                         && GodotObject.IsInstanceValid(_leaderEvolveOverlay)
                                         && _leaderEvolveOverlay.IsPlaying)));
                break;
        }
    }

    /// <summary>
    /// 己方手动进化/超进化时，将进化中棋子平滑移至画面左上角安全区（约 22% 宽、31% 高），
    /// 彻底避让中右侧主战者全屏演出且不被屏幕边缘或左上角按钮裁切；敌方进化与能力自动进化返回 null 保持原位。
    /// </summary>
    private Vector2? ComputeAllyManualEvolvePeakOffset(EntityRef? subject, int ownerPid, bool isManual)
    {
        if (!isManual || _ctrl == null || ownerPid != _ctrl.MyPlayerId || subject == null)
            return null;
        var vp = GetEffectiveViewportSize();
        Vector2 targetCenter = new(vp.X * 0.24f, vp.Y * 0.38f);
        Vector2 slotCenter = CenterOf(subject, ownerPid);
        return targetCenter - slotCenter;
    }

    /// <summary>供实机截图自检：手动触发一次主战者进化全屏演出并快进到中段关键帧。</summary>
    // Explicit DevShot-only native engine gate. Never fabricate an evolution event:
    // use the existing director fixture and normal controller entry point.
    internal void NativeLeaderEvolveForShot(bool super, bool observeEnemy = false, bool cleanBoard = false)
    {
        if (_ctrl == null || !_ctrl.IsDirectorMode || _ctrl.IsInMulligan) { GetTree().Quit(3);return; }
        int seat = _ctrl.State.ActivePlayer;
        var e = _ctrl.Board(seat).FirstOrDefault(x => !x.IsEvolved && (super
            ? _ctrl.Runner.Turns.CanSuperEvolve(seat, x)
            : _ctrl.Runner.Turns.CanEvolve(seat, x)));
        if(e==null || !_ctrl.TryEvolve(e,super) || !e.IsEvolved || (super && !e.IsSuperEvolved))
        {
            GD.PushError("[leader-native-proof] FAIL actual legal evolution");
            GetTree().Quit(3);return;
        }
        GD.Print($"[leader-native-proof] PASS seat={seat} id={e.EntityId} super={super}");
        // The controller has already accepted the active player's action.
        // Change the viewing seat before the queued animation starts.
        if (observeEnemy) _ctrl.DirectorTogglePerspective();
        if (cleanBoard)
        {
            if (_directorBar != null) _directorBar.Visible = false;
            if (_godHandLayer != null) _godHandLayer.Visible = false;
        }
        GD.Print($"[leader-proof] active={seat} observer={_ctrl.MyPlayerId} clean={cleanBoard}");
        Rebuild();
    }

    public void PreviewLeaderEvolveForShot(int playerId = 0, float seekSeconds = 1.0f)
    {
        TriggerLeaderEvolveCutIn(playerId, isSuper: false, commitEvolution:false);
        if (_leaderEvolveOverlay != null && IsInstanceValid(_leaderEvolveOverlay) && seekSeconds > 0f)
        {
            int steps = Math.Max(1, (int)(seekSeconds / 0.05f));
            for (int i = 0; i < steps; i++)
                _leaderEvolveOverlay._Process(0.05);
        }
    }

    public void PreviewEvolveFrameShowcaseForShot()
    {
        var list = _ctrl?.Board(0);
        if (list == null || list.Count == 0) return;
        var wardKw = _ctrl.Schema.Keyword("ward");
        for (int i = 0; i < list.Count; i++)
        {
            var u = list[i];
            if (i == 1) { u.IsEvolved = true; u.IsSuperEvolved = false; }
            else if (i == 2) { u.IsEvolved = true; u.IsSuperEvolved = true; }
            else if (i == 3) { u.IsEvolved = true; u.IsSuperEvolved = false; u.Keywords.Add(wardKw); }
            else if (i == 4) { u.IsEvolved = true; u.IsSuperEvolved = true; u.Keywords.Add(wardKw); }
        }
        Rebuild();
    }

    public void PreviewEvolveSlamForShot(bool isSuper = false)
    {
        var list = _ctrl?.Board(0);
        if (list == null || list.Count == 0) return;
        var target = list[list.Count / 2];
        long sid = target.EntityId;
        _evolvingElevatedIds.Add(sid);
        _anims.PlayEvolve(
            sid,
            super: isSuper,
            isManual: true,
            duration: 0.72f,
            onSlamImpact: () =>
            {
                Vector2 center = _unitCenters.TryGetValue(sid, out var uc) ? uc : new Vector2(Size.X * 0.5f, Size.Y * 0.60f);
                Vector2 basePos = center + new Vector2(0f, BoardUnitWidget.UnitH * 0.36f);
                _vfx.PlayEvolveSlamImpact(basePos, isManual: true, isSuper: isSuper);
                _battleBackdrop?.PlayEvolveImpact(isSuper ? 16.0f : 12.5f, isSuper ? 0.24f : 0.20f);
            });
        // 快进至砸地后 ~0.07s（棋子稳稳钉死原位 + 灰尘云团/冲击环/裂纹火星清晰展开）
        for (int i = 0; i < 33; i++)
        {
            _anims.Step(0.02f);
            _vfx._Process(0.02);
        }
        ApplyMotionsToWidgets();
    }

    /// <summary>与随从进化动画同帧并发触发主战者全屏进化演出，返回演出总时长（秒）。</summary>
    private float TriggerLeaderEvolveCutIn(int playerId, bool isSuper, bool commitEvolution=true)
    {
        if (_leaderEvolveOverlay == null || !IsInstanceValid(_leaderEvolveOverlay) || _ctrl == null)
            return 0f;
        if (playerId is not (0 or 1)) return 0f;

        string charId = _ctrl.LeaderCharacterIdOf(playerId);
        if (string.IsNullOrWhiteSpace(charId)) return 0f;

        bool isEnemy = playerId != _ctrl.MyPlayerId;
        var medallion = isEnemy ? _foeLeader : _allyLeader;
        return _leaderEvolveOverlay.Play(charId, isSuper, playerId, isEnemy, medallion, commitEvolution);
    }

    /// <summary>敌方手牌区中心（顶部约 (265,4) 起的一排牌背）。</summary>
    private Vector2 EnemyHandAnchor()
    {
        var vp = GetEffectiveViewportSize();
        float sx = vp.X / 1280f;
        return new Vector2(265f * sx, 48f * (vp.Y / 720f));
    }

    // 浮层只负责冲撞姿态，槽位、触发光效和伤害账本每帧取最新值。
    // Work in the same logical coordinates as ComputeSlotTopLeft and
    // DrawSetTransform. Normal board separation is 176 while UnitH is 147.4;
    // a fixed 30px lift plus 12% zoom crosses the opposing row even before
    // ready/evolve outlines are considered. Reserve an explicit 5px air gap.
    private const float AttackAirGap = 5f;
    private float OpposingOutlineEdge(BoardUnitWidget actor, bool upper, bool includeIdle = true)
    {
        if (actor?.Entity == null || !_unitTops.TryGetValue(actor.Entity.EntityId,out var actorTop))
            return upper ? float.PositiveInfinity : float.NegativeInfinity;
        int other = 1 - actor.Entity.PlayerId;
        float edge = upper ? float.PositiveInfinity : float.NegativeInfinity;
        var actorMotion=_anims.MotionOf(actor.Entity.EntityId);
        float actorCenter=actorTop.X+BoardUnitWidget.UnitW*.5f+actorMotion.LayoutOffset.X;
        float actorHalf=(BoardUnitWidget.UnitW*.5f+actor.OutlinePaddingX())
            * Mathf.Abs(actor.Scale.X)*1.045f;
        var foes = other == _ctrl.MyPlayerId ? _boardAlly : _boardFoe;
        foreach (var original in BoardUnitsOf(foes).Concat(_dyingProxies.Values))
        {
            if (original.Entity == null || original.Entity.PlayerId != other ||
                !_unitTops.TryGetValue(original.Entity.EntityId, out var top)) continue;
            long peerId=original.Entity.EntityId;
            var mo=_anims.MotionOf(peerId);
            if(mo.Alpha<=.001f)continue;
            void Consider(BoardUnitWidget w,Vector2 offset,float scale)
            {
                float cx=top.X+BoardUnitWidget.UnitW*.5f+offset.X+mo.LayoutOffset.X;
                float hx=(BoardUnitWidget.UnitW*.5f+w.OutlinePaddingX())*Mathf.Abs(scale*w.Scale.X);
                if(Mathf.Abs(cx-actorCenter)>actorHalf+hx)return;
                var pad=w.OutlinePaddingY();
                float center=top.Y+BoardUnitWidget.UnitH*.5f+offset.Y+mo.LayoutOffset.Y;
                float sy=Mathf.Abs(scale*w.Scale.Y);
                float y=upper?center-(BoardUnitWidget.UnitH*.5f+pad.X)*sy:
                    center+(BoardUnitWidget.UnitH*.5f+pad.Y)*sy;
                edge=upper?Mathf.Min(edge,y):Mathf.Max(edge,y);
            }
            if(_hoveringAttackers.TryGetValue(peerId,out var peer))
            {
                Consider(peer.Actor,peer.Offset,peer.Scale);
                // Never depend on the opposite floating actor staying lifted:
                // its eventual base pose must also be clear.
                if(includeIdle)Consider(original,Vector2.Zero,1f);
            }
            else Consider(original,mo.Offset,mo.Scale);
        }
        return edge;
    }

    private (float lift, float scale) SafeRisePose(BoardUnitWidget actor, float requestedLift, float requestedScale)
    {
        if (actor?.Entity == null || !_unitTops.TryGetValue(actor.Entity.EntityId, out var top))
            return (requestedLift, requestedScale);
        bool upper = actor.Entity.PlayerId != _ctrl.MyPlayerId;
        var motion = _anims.MotionOf(actor.Entity.EntityId);
        float center = top.Y + BoardUnitWidget.UnitH * .5f + motion.LayoutOffset.Y;
        var pad = actor.OutlinePaddingY();
        float half = (BoardUnitWidget.UnitH * .5f + (upper ? pad.Y : pad.X)) * Mathf.Abs(actor.Scale.Y);
        float edge = OpposingOutlineEdge(actor, upper);
        // Moving visually up takes the upper attacker away from the other row.
        // For the lower attacker use available space before zooming; prefer
        // lift rather than zoom where both would not fit.
        float room = upper ? edge - center + requestedLift - AttackAirGap
                           : center - edge - AttackAirGap;
        if (float.IsInfinity(room)) return (requestedLift, requestedScale);
        float lift = upper ? requestedLift : Mathf.Clamp(room - half, 0f, requestedLift);
        float scale = Mathf.Clamp((room - (upper ? 0f : lift)) / Mathf.Max(half, .01f), .70f, requestedScale);
        return (lift, scale);
    }

    private (float lift, float scale) SafeAimPose(long id, float lift, float scale)
    {
        var widget = BoardUnitsOf(_boardAlly).Concat(BoardUnitsOf(_boardFoe))
            .FirstOrDefault(w => w.Entity?.EntityId == id);
        return SafeRisePose(widget, lift, scale);
    }

    private float HoverOutlineGap(AttackHover hover, long id)
    {
        if (hover?.Actor?.Entity == null || !_unitTops.TryGetValue(id, out var top)) return float.NaN;
        var w = hover.Actor;
        bool upper = w.Entity.PlayerId != _ctrl.MyPlayerId;
        var mo = _anims.MotionOf(id);
        float center = top.Y + BoardUnitWidget.UnitH * .5f + mo.LayoutOffset.Y + hover.Offset.Y;
        var pad = w.OutlinePaddingY();
        float extent = (BoardUnitWidget.UnitH * .5f + (upper ? pad.Y : pad.X))
            * Mathf.Abs(hover.Scale * w.Scale.Y);
        float edge = OpposingOutlineEdge(w, upper, includeIdle:false);
        return upper ? edge - (center + extent) : (center - extent) - edge;
    }

    // OnAttack is emitted only for a confirmed native attack, and its Object
    // is the actual chosen target. One shared easing clock lifts the two
    // pieces before any attack VFX begins. A drag without confirmation does
    // not lift an opponent, and a leader never gets a piece actor.
    private Anim CreateAttackLift(long id, EntityRef? defender)
    {
        AttackHover hover=null, defending=null;
        long defenderId=-1;
        return new Anim(.14f,Ease.OutCubic,v=>
        {
            if(hover==null)
            {
                if(_overlayLayer==null || !_unitTops.ContainsKey(id) || _hoveringAttackers.ContainsKey(id))return;
                var entity=_dyingProxies.TryGetValue(id,out var proxy)?proxy.Entity:_lastBoardEntities.GetValueOrDefault(id);
                if(entity?.Def==null)return;
                var start=_anims.MotionOf(id);
                _anims.ClearAimingPeak(id);
                var actor=new BoardUnitWidget{ZIndex=62};
                actor.Setup(entity,false,false);
                actor.MouseFilter=MouseFilterEnum.Ignore;
                _overlayLayer.AddChild(actor);
                var peak=SafeRisePose(actor,12f,1.035f);
                var initial=SafeRisePose(actor,Mathf.Clamp(-start.Offset.Y,0f,12f),Mathf.Clamp(start.Scale,.70f,1.035f));
                hover=new AttackHover{Actor=actor,Offset=new Vector2(0,-initial.lift),Scale=initial.scale,
                    StartOffset=new Vector2(0,-initial.lift),StartScale=initial.scale,
                    GoalOffset=new Vector2(0,-peak.lift),GoalScale=peak.scale};
                _hoveringAttackers[id]=hover;
                _profiledHoverId=id;
                _profiledDefenderId=-1;
                defending=CreateDefenderHover(defender);
                defenderId=_profiledDefenderId;
                if(_shotFxDiagnostics)
                {
                    LogAttackHover("paired-lift-start",id);
                    if(defending!=null)LogAttackHover("paired-lift-start",defenderId);
                }
            }
            hover.Offset=hover.StartOffset.Lerp(hover.GoalOffset,v);
            hover.Scale=Mathf.Lerp(hover.StartScale,hover.GoalScale,v);
            if(defending!=null)
            {
                defending.Offset=defending.StartOffset.Lerp(defending.GoalOffset,v);
                defending.Scale=Mathf.Lerp(defending.StartScale,defending.GoalScale,v);
            }
            if(_shotFxDiagnostics)
            {
                LogAttackHover("paired-lift-step",id);
                if(defending!=null)LogAttackHover("paired-lift-step",defenderId);
            }
        },()=>
        {
            if(!_shotFxDiagnostics)return;
            if(hover!=null)LogAttackHover("paired-lift-peak",id);
            if(defending!=null)LogAttackHover("paired-lift-peak",defenderId);
        });
    }

    private ShadowverseFan.KernelV3.Ast.CardDef CombatFxDef(EntityRef? entity)
        => entity?.Snapshot?.Def ?? _lastBoardEntities.GetValueOrDefault(entity?.EntityId??-1)?.Def
            ?? _ctrl.State.CardDefOf(entity?.Snapshot?.CardId??0);

    private void EnqueueCombatCasts(VmEvent clash,int actualCounter,List<VmEvent> directResults=null)
    {
        long id=clash.Subject?.EntityId??-1;
        if(id<0)return;
        int owner=clash.Subject?.Snapshot?.PlayerId??(clash.PlayerId>=0?clash.PlayerId:1);
        var outgoing=_shotAttackProfile??BattleFxProfiles.Attack(CombatFxDef(clash.Subject),_ctrl.State.Pool?.PoolId);
        bool counter=clash.Object?.EntityId>=0 && clash.Object?.Snapshot?.Zone!=ZoneRef.Leader
            && (clash.SecondaryAmount>0 || actualCounter>0);

        List<VmEvent> defenderBeat = null;
        List<VmEvent> attackerBeat = null;
        if (directResults != null && directResults.Count > 0)
        {
            ReserveCombatResultDeltas(directResults);
            if (counter)
            {
                defenderBeat = new List<VmEvent>();
                attackerBeat = new List<VmEvent>();
                foreach (var r in directResults)
                {
                    long rId = r.Subject?.EntityId ?? -1;
                    // 归属守方反击造成的攻方受击/破盾放在反击命中后，其余（守方受击/破盾及吸血等）紧贴攻方命中后立刻播
                    if (rId == id && r.Kind != CoreEvent.OnHealed)
                        attackerBeat.Add(r);
                    else
                        defenderBeat.Add(r);
                }
            }
            else
            {
                defenderBeat = directResults;
            }
        }

        var seq=NewCombatPresentationSeq().WaitWhile(()=>ProfileAttackPending)
            .Do(()=>
            {
                if(_profiledHoverId>=0 && _profiledHoverId!=id)FinishCombatHoverPair(_profiledHoverId);
                if(_shotFxDiagnostics)GD.Print($"[combat-show] exchange frame={Engine.GetProcessFrames()} attack={clash.Amount} rawCounter={clash.SecondaryAmount} actualCounter={actualCounter} visualCounter={counter}");
            })
            .WaitWhile(()=>_hoveringAttackers.Values.Any(h=>h.Returning))
            .ThenIf(()=>!_hoveringAttackers.ContainsKey(id),CreateAttackLift(id,clash.Object))
            .Then(CreateProfiledAttackAnim(clash.Subject,clash.Object,owner,outgoing,false))
            .WaitWhile(()=>ProfileAttackPending);
        if (defenderBeat is { Count: > 0 })
        {
            var capDef = defenderBeat;
            seq.Do(() => PlayCombatResultBeatNow(capDef))
               .Wait(counter ? 0.24f : 0.36f);
        }
        if(counter)
        {
            // Defender's own deterministic template and palette, not the
            // initiator's selected fixture/override profile.
            var incoming=BattleFxProfiles.Attack(CombatFxDef(clash.Object),_ctrl.State.Pool?.PoolId);
            seq.Then(CreateProfiledAttackAnim(clash.Object,clash.Subject,1-owner,incoming,true))
                .WaitWhile(()=>ProfileAttackPending);
            if (attackerBeat is { Count: > 0 })
            {
                var capAtk = attackerBeat;
                seq.Do(() => PlayCombatResultBeatNow(capAtk))
                   .Wait(0.32f);
            }
        }
        _seq.Enqueue(seq);
    }

    private Anim CreateProfiledAttackAnim(EntityRef? source,EntityRef? defender,int ownerPid,AttackFxProfile fx,bool retaliation)
    {
        fx=BattleFxProfiles.PresentationAttack(fx);
        long id=source?.EntityId??-1, targetId=defender?.EntityId??-1;
        bool started=false;
        Vector2 origin=Vector2.Zero,target=Vector2.Zero;
        string role=retaliation?"counter":"attack";
        return new Anim(Mathf.Max(.1f,fx.Duration*.65f),Ease.Linear,progress=>
        {
            if(!started)
            {
                started=true;
                origin=CenterOf(source,ownerPid);
                target=CenterOf(defender,1-ownerPid);
                if(_shotFxDiagnostics)
                {
                    _shotCombatRole=role;
                    GD.Print($"[combat-show] cast-start role={role} frame={Engine.GetProcessFrames()} template={fx.Template} source={origin} target={target} primary={fx.Primary} secondary={fx.Secondary}");
                    LogAttackHover(retaliation?"counter-cast-start":"cast-start",id);
                    if(targetId>=0)LogAttackHover(retaliation?"counter-target":"cast-start-defender",targetId);
                }
            }
            _vfx?.DisplayAttack(fx,origin,target,progress*.65f);
        },()=>
        {
            if(_shotFxDiagnostics)GD.Print($"[combat-show] contact role={role} frame={Engine.GetProcessFrames()}");
            void CompleteTail()
            {
                if(_shotFxDiagnostics)GD.Print($"[combat-show] tail-finished role={role} frame={Engine.GetProcessFrames()}");
                // No release here. Both actors remain raised through the
                // actual result beat and real death presentation.
            }
            if(_vfx==null)CompleteTail();
            else _vfx.FinishAttackImpact(CompleteTail);
        });
    }

    private void FinishCombatHoverPair(long id)
    {
        if(id<0||_profiledHoverId!=id)return;
        long defender=_profiledDefenderId;
        _profiledHoverId=_profiledDefenderId=-1;
        if(_shotFxDiagnostics)GD.Print($"[combat-show] presentation-end frame={Engine.GetProcessFrames()} attacker={id} defender={defender}");
        if(!_pendingLeaveIds.Contains(id))EndAttackHover(id);
        if(defender>=0&&!_pendingLeaveIds.Contains(defender))EndAttackHover(defender);
    }

    private AttackHover CreateDefenderHover(EntityRef? defender)
    {
        long id=defender?.EntityId??-1;
        if(id<0 || _overlayLayer==null || !_unitTops.ContainsKey(id) || _hoveringAttackers.ContainsKey(id))return null;
        var e=_dyingProxies.TryGetValue(id,out var proxy)?proxy.Entity:_lastBoardEntities.GetValueOrDefault(id);
        if(e?.Def==null || e.Def.Kind!=ShadowverseFan.KernelV3.Ast.CardKind.Follower)return null;
        var start=_anims.MotionOf(id);
        _anims.ClearAimingPeak(id);
        var actor=new BoardUnitWidget{ZIndex=61};
        actor.Setup(e,false,false);
        actor.MouseFilter=MouseFilterEnum.Ignore;
        _overlayLayer.AddChild(actor);
        var peak=SafeRisePose(actor,12f,1.035f);
        var initial=SafeRisePose(actor,Mathf.Clamp(-start.Offset.Y,0f,12f),Mathf.Clamp(start.Scale,.70f,1.035f));
        var h=new AttackHover{Actor=actor,Defender=true,Offset=new Vector2(0,-initial.lift),
            Scale=initial.scale,StartOffset=new Vector2(0,-initial.lift),StartScale=initial.scale,
            GoalOffset=new Vector2(0,-peak.lift),GoalScale=peak.scale};
        _hoveringAttackers[id]=h;
        _profiledDefenderId=id;
        return h;
    }

    // Hold presentation ownership through the entire return. A concurrent hit
    // shake or track reset can no longer cause an instantaneous snap.
    private void StepHoverMotions(float dt)
    {
        if(_hoveringAttackers.Count==0)return;
        var moving=_hoveringAttackers.Where(kv=>kv.Value.Returning).ToArray();
        // Advance both simultaneously before checking a real rendered frame.
        foreach(var (_,h) in moving)
        {
            h.MotionElapsed+=dt;
            float norm=Mathf.Clamp(h.MotionElapsed/.24f,0f,1f);
            float progress=Ease.InOutCubic(norm);
            h.Offset=h.StartOffset.Lerp(h.GoalOffset,progress);
            h.Scale=Mathf.Lerp(h.StartScale,h.GoalScale,progress);
        }
        foreach(var (id,h) in moving)
        {
            if(_shotFxDiagnostics)LogAttackHover("return-step",id);
            if(h.MotionElapsed<.24f)continue;
            if(_shotFxDiagnostics)LogAttackHover("return-complete",id);
            RemoveHover(id,h,leaving:false);
        }
    }

    private void LogAttackHover(string phase, long id)
    {
        bool active = _hoveringAttackers.TryGetValue(id, out var hover);
        GD.Print($"[vfx-shot] hover={phase} frame={Engine.GetProcessFrames()} id={id} active={active} offsetX={hover?.Offset.X ?? 0f:F2} offsetY={hover?.Offset.Y ?? 0f:F2} scale={hover?.Scale ?? 1f:F2} fx={ProfileAttackPending}");
        if (active) GD.Print($"[hover-clearance] phase={phase} role={(hover.Defender?"defender":"attacker")} id={id} owner={hover.Actor.Entity.PlayerId} perspective={_ctrl.MyPlayerId} gap={HoverOutlineGap(hover,id):F2} own={_ctrl.Board(_ctrl.MyPlayerId).Count} foe={_ctrl.Board(1-_ctrl.MyPlayerId).Count}");
    }

    private void EndAttackHover(long id, bool leaving = false)
    {
        if (ProfileHoverPending(id) || !_hoveringAttackers.TryGetValue(id,out var h))return;
        if(leaving){RemoveHover(id,h,leaving:true);return;}
        if(h.Returning || _pendingLeaveIds.Contains(id))return;
        h.Returning=true;
        h.MotionElapsed=0;
        h.StartOffset=h.Offset;
        h.StartScale=h.Scale;
        h.GoalOffset=Vector2.Zero;
        var normal=BoardUnitsOf(_boardAlly).Concat(BoardUnitsOf(_boardFoe))
            .FirstOrDefault(w=>w.Entity?.EntityId==id);
        h.GoalScale=normal?.Scale.Y??1f;
        if(_shotFxDiagnostics)LogAttackHover("return-start",id);
    }

    private void RemoveHover(long id,AttackHover h,bool leaving)
    {
        if(!_hoveringAttackers.Remove(id))return;
        if(_shotFxDiagnostics)GD.Print($"[vfx-shot] hover=release frame={Engine.GetProcessFrames()} id={id} offsetY={h.Offset.Y:F2} fx={ProfileAttackPending} leaving={leaving}");
        if(IsInstanceValid(h.Actor)){h.Actor.Hide();h.Actor.QueueFree();}
        _anims.ClearAimingPeak(id);
        if(leaving)_anims.ReleaseHover(id,h.Offset,h.Scale,true);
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

    private Anim CreateDrawFlyIn(Action<Vector2> onTargetResolved = null)
    {
        if (_overlayLayer == null)
            return new Anim(0f, Ease.Linear, _ => { });

        // 延迟到本步真正开始播放的那一帧才创建飞牌节点并计算实时目标槽位，
        // 避免入队时提前生成卡片、或目标坐标与实际手牌托盘脱节。
        PanelContainer card = null;
        Vector2 from = default;
        Vector2 to = default;

        return new Anim(0.24f, Ease.OutCubic, v =>
        {
            if (card == null)
            {
                if (_overlayLayer == null || !IsInstanceValid(_overlayLayer)) return;
                var vp = GetEffectiveViewportSize();
                float tExp = Ease.OutCubic(Mathf.Clamp(_handAnim, 0f, 1f));
                float cardW = Mathf.Lerp(96f, 146f, tExp);
                float cardH = Mathf.Lerp(126f, 193f, tExp);
                card = new PanelContainer();
                card.AddThemeStyleboxOverride("panel", SvWbTheme.MakePanelBox(
                    SvWbTheme.BgHover, SvWbTheme.AccentGold, 8, 2, 10));
                card.Size = new Vector2(cardW * 0.78f, cardH * 0.78f);
                from = new Vector2(vp.X - 20f, vp.Y - cardH - 36f);
                if (_handRect.Size.X > 10f && _handRect.Size.Y > 10f)
                {
                    float tx = Mathf.Clamp(_handRect.Position.X + _handRect.Size.X - cardW - 10f,
                                           _handRect.Position.X + 10f, vp.X - cardW - 16f);
                    float ty = _handRect.Position.Y + 7f;
                    to = new Vector2(tx, ty);
                }
                else
                {
                    to = new Vector2(vp.X - 180f, vp.Y - cardH - 15f);
                }
                onTargetResolved?.Invoke(to);
                card.Position = from;
                card.MouseFilter = MouseFilterEnum.Ignore;
                card.ZIndex = 57;
                _overlayLayer.AddChild(card);
            }
            if (!IsInstanceValid(card)) return;
            card.Position = from.Lerp(to, v);
            card.Scale = Vector2.One * Mathf.Lerp(0.86f, 1.0f, v);
            card.Modulate = new Color(1, 1, 1, 1f - Mathf.Max(0f, (v - 0.82f) / 0.18f));
        }, () => { if (card != null && IsInstanceValid(card)) card.QueueFree(); });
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
        if (w.SuppressDraw || w.Motion.Alpha <= 0.001f) return default;
        var r = w.GetGlobalRect();
        r.Position += w.Motion.LayoutOffset + w.Motion.Offset;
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
        using var frameTrace=BattleFrameTrace.Measure("frame.applyMotions");
        ApplyMotionsIn(_boardAlly);
        ApplyMotionsIn(_boardFoe);

        foreach (var (id, proxy) in _dyingProxies)
        {
            if (!IsInstanceValid(proxy)) continue;
            proxy.SuppressDraw = _hoveringAttackers.ContainsKey(id);
            SyncUnitMotion(proxy, id, _anims.MotionOf(id));
        }
        foreach (var (id, hover) in _hoveringAttackers)
        {
            if (!IsInstanceValid(hover.Actor) || !_unitTops.TryGetValue(id, out var top)) continue;
            var motion = _anims.MotionOf(id);
            hover.Actor.Position = top + motion.LayoutOffset + hover.Offset;
            motion.LayoutOffset = Vector2.Zero;
            // Retaliatory hit shake belongs to the damage presentation, not
            // the hovering attacker. The actor's pose stays fixed until tail.
            motion.Offset = Vector2.Zero;
            motion.Scale = hover.Scale;
            SyncUnitMotion(hover.Actor, id, motion);
        }

        if (_attacker != null && _field.IsDraggingAttack && _unitCenters.TryGetValue(_attacker.EntityId, out var center))
        {
            var motion = _anims.MotionOf(_attacker.EntityId);
            _field.AttackDragStart = center + motion.LayoutOffset + motion.Offset;
            _field.QueueRedraw();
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
            long id = w.Entity.EntityId;
            w.SuppressDraw = _hoveringAttackers.ContainsKey(id) || _dyingProxies.ContainsKey(id);
            SyncUnitMotion(w, id, _anims.MotionOf(id));
            var filter = w.SuppressDraw || w.Motion.Alpha <= 0.001f ? MouseFilterEnum.Ignore : MouseFilterEnum.Stop;
            if (w.MouseFilter != filter) w.MouseFilter = filter;
        }
    }

    private void SyncUnitMotion(BoardUnitWidget widget, long id, UnitMotion motion)
    {
        widget.ApplyMotion(motion);
        widget.VisualAttackOffset = _pendingAtkDelta.GetValueOrDefault(id);
        widget.VisualLifeOffset = _pendingLifeDelta.GetValueOrDefault(id);
        widget.HideEvolveVisual = _pendingEvolveVisual.Contains(id);
        widget.HideBarrierVisual = _pendingBarrierVisual.Contains(id);
        widget.ForceBarrierVisual = _pendingCombatBarrierBreak.ContainsKey(id);

        // 进化中的随从棋子临时提升到绝对 ZIndex=110，严格位于主战进化层(95)之上
        bool elevated = _evolvingElevatedIds.Contains(id);
        if (elevated)
        {
            widget.ZAsRelative = false;
            widget.ZIndex = 110;
        }
        else if (!widget.ZAsRelative && widget.ZIndex == 110)
        {
            widget.ZAsRelative = true;
            widget.ZIndex = 0;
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
            int lid = _foeLeader.Leader?.EntityId ?? -1;
            bool isLegal = legal != null && legal.Contains(lid);
            bool hover = hoverLeader;
            string reason = null;
            if (!isLegal && hover)
            {
                try
                {
                    _ctrl.Runner.Combat.CanAttack(_attacker, _foeLeader.Leader, out string why);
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

    private void EnqueueCrestPulses(IEnumerable<VmEvent> events)
    {
        var activated = events.Where(e => e.Kind == CoreEvent.OnAbilityActivated
                && e.Subject?.Snapshot?.Zone == ZoneRef.CrestArea)
            .Select(e => e.Subject.Value)
            .GroupBy(s => (s.EntityId, s.EntrySerial)).Select(g => g.First()).ToArray();
        if (activated.Length == 0) return;
        _seq.Enqueue(new Seq().Do(() =>
        {
            foreach (var source in activated) _field?.PulseCrest(source);
        }).Wait(.08f));
    }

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
        using var frameTrace=BattleFrameTrace.Measure("rebuild.hand");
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
        using var frameTrace=BattleFrameTrace.Measure("frame.handLayout");
        if (_handLayer == null || _ctrl == null) return;

        var hand = _ctrl.Hand(_ctrl.MyPlayerId)
            .Where(c => !_pendingDrawIds.Contains(c.EntityId))
            .ToList();
        int n = hand.Count;

        var vp = GetEffectiveViewportSize();
        float sx = vp.X / DesignW;

        // 手牌尺寸与距窗口底部距离（HandTrayBottomGap = 8px）保持恒定，不随窗口宽度纵向膨胀。
        float t = Ease.OutCubic(Mathf.Clamp(_handAnim, 0f, 1f));
        // Like the original hand, expansion is an intentional foreground
        // interaction. Do not clamp it to the idle leader's free space.
        // Keep the refreshed card-frame scale in both states.
        float cardW = Mathf.Lerp(96f, 146f, t);
        float cardH = Mathf.Lerp(126f, 193f, t);

        // 手牌托盘固定在**右下角、能量点面板正下方**，右边界贴窗口内边距。
        // ⚠ 绝不能用「指令栏左边缘」当右边界：那会把整块手牌向左推 240px，
        // 既改变了原本的版面（手牌跑到战场中间），又把可用宽度压窄到
        // 连 5 张牌都放不下、被迫重叠。
        // 「能量点 +1」按钮被手牌遮住的问题改从**指令栏上移**解决
        // （见 LayoutBattlefield 里 _rightCol 的 Y 偏移）。
        float rightEdge = vp.X - 14f;

        float minLeft = Mathf.Lerp(750f, 420f, t) * sx;
        if (_allyLeader != null && IsInstanceValid(_allyLeader))
        {
            float idleLeft = Mathf.Max(750f * sx, _allyLeader.Position.X
                + _allyLeader.Size.X * _allyLeader.DisplayScale + 12f);
            minLeft = Mathf.Lerp(idleLeft, 420f * sx, t);
        }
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

    private Dictionary<long, Vector2> ComputeVisualSlotTargets(int playerId)
    {
        var row = _visualRows[playerId];
        var board = _ctrl.Board(playerId).Take(5).Select(e => (long)e.EntityId).ToList();
        // 离场者保留原来的相对顺序。待入场者不占位，短命随从也能在两段演出之间占位。
        row.RemoveAll(id => !_pendingLeaveIds.Contains(id) && (!board.Contains(id) || _pendingEnterIds.Contains(id)));
        for (int i = 0; i < board.Count; i++)
        {
            var id = board[i];
            if (_pendingEnterIds.Contains(id) || row.Contains(id)) continue;
            int next = board.FindIndex(i + 1, row.Contains);
            if (next < 0) row.Add(id);
            else row.Insert(row.IndexOf(board[next]), id);
        }

        var targets = new Dictionary<long, Vector2>();
        for (int i = 0; i < row.Count; i++)
            targets[row[i]] = ComputeSlotTopLeft(playerId, i, row.Count);
        return targets;
    }

    private bool TriggerBoardReflow(int playerId, long enteringId = -1)
    {
        bool anyShifted = false;
        var row = _visualRows[playerId];
        if (enteringId >= 0 && _pendingLeaveIds.Contains(enteringId) && !row.Contains(enteringId))
            row.Add(enteringId);
        var offsets = new Dictionary<long, Vector2>();
        foreach (var (id, target) in ComputeVisualSlotTargets(playerId))
        {
            if (!_unitTops.TryGetValue(id, out var top)) continue;
            if (id == enteringId)
                _anims.PinAtOldSlot(id, target, top);
            else
            {
                Vector2 delta = target - top;
                if (delta.LengthSquared() > 4f) anyShifted = true;
                offsets[id] = delta;
            }
        }
        _anims.PlayLayoutReflowTo(offsets);
        return anyShifted;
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
                if (VisualGlobalRect(w).HasPoint(at)) return true;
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
        // Later siblings draw above earlier cards. Hit the actual visible
        // topmost widget, not the first obscured target rectangle.
        for (int i = Math.Min(_handHitRects.Count, _handWidgets.Count) - 1; i >= 0; --i)
        {
            var widget = _handWidgets[i];
            if (IsInstanceValid(widget) && widget.IsVisibleInTree() && widget.GetGlobalRect().HasPoint(at))
                return _handHitRects[i].Card;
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
                if (IsInstanceValid(w) && VisualGlobalRect(w).HasPoint(globalPos)) return true;
        if (_boardFoe != null)
            foreach (var w in BoardUnitsOf(_boardFoe))
                if (IsInstanceValid(w) && VisualGlobalRect(w).HasPoint(globalPos)) return true;

        // 双方主战者：点它会打开详情面板，不该同时把手牌收起来。
        if (_allyLeader != null && IsInstanceValid(_allyLeader)
            && _allyLeader.GetGlobalRect().HasPoint(globalPos)) return true;
        if (_foeLeader != null && IsInstanceValid(_foeLeader)
            && _foeLeader.GetGlobalRect().HasPoint(globalPos)) return true;

        // 纹章槽：只认**非空**槽位。空槽点上去是地面，不该豁免 ——
        // 否则每局开头 5 个空槽各自一块 44px 的死区，点哪儿都不收手牌。
        var sz = GetEffectiveViewportSize();
        var allyCenters = BattlefieldCanvas.GetAllyCrestCenters(sz);
        var allyCrests = _ctrl?.Crests(_ctrl.MyPlayerId);
        for (int i = 0; i < allyCenters.Length && allyCrests != null && i < allyCrests.Count; i++)
            if (allyCrests[i] != null && globalPos.DistanceTo(allyCenters[i]) <= BattlefieldCanvas.CrestHitRadius) return true;

        var foeCenters = BattlefieldCanvas.GetEnemyCrestCenters(sz);
        var foeCrests = _ctrl?.Crests(1 - _ctrl.MyPlayerId);
        for (int i = 0; i < foeCenters.Length && foeCrests != null && i < foeCrests.Count; i++)
            if (foeCrests[i] != null && globalPos.DistanceTo(foeCenters[i]) <= BattlefieldCanvas.CrestHitRadius) return true;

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
        if (_backdropModeBtn != null && IsInstanceValid(_backdropModeBtn)
            && _backdropModeBtn.GetGlobalRect().HasPoint(globalPos)) return true;
        // 豁免 3：正在拖拽攻击，或点在场上单位/纹章/手牌上
        if (_attacker != null) return true;
        if (IsPointOnAnyCardOrUnit(globalPos)) return true;
        // 豁免 4：点在左上角详情弹窗内部
        if (IsPointOnActionPanel(globalPos)) return true;
        return false;
    }

    public override void _Input(InputEvent @event)
    {
        if (_ctrl?.IsInMulligan == true) return;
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
        if (SunCourt.FlowArt("06_log_book") is {} book)
        {
            SunCourt.Plaque(host, new Rect2(4, 4, 44, 44), SunCourt.Ink, SunCourt.Gold);
            host.DrawTextureRect(book, new Rect2(9, 9, 34, 34), false);
            return;
        }
        var rect = new Rect2(14f, 12f, 24f, 28f);
        SunCourt.Plaque(host, new Rect2(4, 4, 44, 44), SunCourt.Ink, SunCourt.Gold);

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
        SunCourt.Plaque(host, new Rect2(4, 4, 44, 44), SunCourt.Ink, SunCourt.Gold);
        for (int i = 0; i < 3; i++)
        {
            float y = 19f + i * 7f;
            host.DrawLine(new Vector2(15f, y), new Vector2(37f, y), new Color("F8FAFC"), 2.4f);
        }
    }

    private void ResetBoardAnimations()
    {
        _seq.Clear();
        _seqBusyElapsed = 0;
        _vfx?.ClearProfileEffects();
        _battleBackdrop?.ClearDamageImpact();
        _profiledHoverId = _profiledDefenderId = -1;
        _fullEntryFx?.ClearFx();
        _anims.ClearAll();
        foreach (var hover in _hoveringAttackers.Values)
            if (IsInstanceValid(hover.Actor)) hover.Actor.QueueFree();
        foreach (var proxy in _dyingProxies.Values)
            if (IsInstanceValid(proxy)) proxy.QueueFree();
        _hoveringAttackers.Clear();
        _dyingProxies.Clear();
        foreach (var row in _visualRows) row.Clear();
        _pendingLeaveIds.Clear();
        _pendingEnterIds.Clear();
        _cinematicSpellCasts.Clear();
        _cinematicEntryBatch.Clear();
        _cinematicResultBatch.Clear();
        _pendingDrawIds.Clear();
        _pendingLifeDelta.Clear();
        _pendingAtkDelta.Clear();
        _pendingEvolveVisual.Clear();
        _evolvingElevatedIds.Clear();
        _pendingBarrierVisual.Clear();
        _pendingCombatBarrierBreak.Clear();
        _unitTops.Clear();
        _unitCenters.Clear();
        _lastBoardEntities.Clear();
    }

    private void RestartMatch()
    {
        bool director = _ctrl?.IsDirectorMode == true;
        var prevAiMode = _ctrl?.RequestedAiMode ?? OpponentAiMode.V10PureNeural;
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
        _directorBar = null;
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
        ResetBoardAnimations();
        _handVisualPos.Clear();
        _handTargetPos.Clear();
        _aiThinkTask = null;
        _aiThinkElapsed = 0;

        int first = System.Random.Shared.Next(2);
        if (director) BootDirector(_store, _myDeck, _foeDeck, first);
        else Boot(_store, _myDeck, _foeDeck, firstPlayer: first, aiMode: prevAiMode);
    }

    /// <summary>
    /// 左侧书页统计弹窗。记下引用是为了让手牌收起判定能豁免它：
    /// 弹窗打开时玩家点页签（1 日志 / 2 使用 / 3 破坏 / 4 计数）或关闭，
    /// _Input 会先于弹窗内的按钮执行，把手牌收掉。
    /// </summary>
    private BattleInfoModal _infoModal;

    public void OpenInfoModalForShot() => OpenInfoModal();

    // Screenshot-only layout preview of the real result widget. Never assign a
    // match winner, alter the rules, or persist a result/replay for this preview.
    public void OpenResultPreviewForShot(bool victory)
    {
        if (_ctrl == null) return;
        if (_result != null && IsInstanceValid(_result)) return;
        var preview = new MatchResultOverlay();
        AddChild(preview);
        preview.Setup(victory, _ctrl.State.PlayerTurnNumber(_ctrl.State.ActivePlayer));
        GD.Print("[DevShot] real result widget: layout preview, not a played match result");
    }

    private void OpenInfoModal()
    {
        if (_infoModal != null && IsInstanceValid(_infoModal)) return;
        _infoModal = new BattleInfoModal();
        AddChild(_infoModal);
        _infoModal.Setup(_ctrl);
        _infoModal.TreeExited += () => _infoModal = null;
    }

    // ---------------------------------------------------------------- 布局与截图辅助

    // DevShot-only isolated real-native combat/entry fixtures. Profile overrides
    // select demo colors/templates, never alter card rules or real assignments.
    private async void VerifyDamageImpactForShot(int before,int expected,int max)
    {
        var sw=System.Diagnostics.Stopwatch.StartNew();
        while(sw.Elapsed.TotalSeconds<12&&(_seq.Busy||sw.Elapsed.TotalSeconds<.65||_battleBackdrop.ImpactActive))
            await ToSignal(GetTree(),SceneTree.SignalName.ProcessFrame);
        int actual=_battleBackdrop.ImpactShakeCount-before;
        if(_seq.Busy||_battleBackdrop.ImpactActive||_battleBackdrop.ImpactOffset!=Vector2.Zero||
            actual!=expected||(expected>0&&_battleBackdrop.LastImpactDamage!=max))
        {GD.PushError($"[damage-impact-proof] FAIL expected={expected} actual={actual} max={max}");GetTree().Quit(3);return;}
        GD.Print($"[damage-impact-proof] PASS native results expected={expected} actual={actual} max={max} tailOffset={_battleBackdrop.ImpactOffset} frame={Engine.GetProcessFrames()}");
        GetTree().Quit(0);
    }

    public void RunVfxForShot(string mode)
    {
        void Missing(string reason)
        {
            GD.PushError("[vfx-shot] MISSING " + reason);
            GetTree().Quit(3);
        }
        var st = _ctrl?.State;
        if (st == null || !_ctrl.IsDirectorMode) { Missing("director state"); return; }
        if (_ctrl.IsInMulligan) _ctrl.ConfirmPlayerMulligan(Array.Empty<RuntimeEntity>());
        if (_ctrl.IsInMulligan) _ctrl.ConfirmPlayerMulligan(Array.Empty<RuntimeEntity>());
        if (_ctrl.IsInMulligan || st.ActivePlayer != 0) { Missing("active seat"); return; }
        _ctrl.SyncDirectorActivePerspective();
        st.TurnNumber = 7;
        st.WriteCounter(0, st.Schema.Counter("max_pp"), 10);
        st.WriteCounter(0, st.Schema.Counter("pp"), 7);
        _shotFxDiagnostics = true;
        if (Array.Exists(OS.GetCmdlineUserArgs(), a => a == "--vfx-perf"))
        {
            DisplayServer.WindowSetVsyncMode(DisplayServer.VSyncMode.Disabled);
            Engine.MaxFps=0;
            SetBattleBackdropForShot(0);
        }
        var parts = (mode ?? "").Split(':', 2);
        string kind = parts[0], template = parts.Length == 2 ? parts[1] : "";
        Color p = new("42D9FF"), q = new("F7DB81");
        // VFX sample fixtures deliberately vary both cosmetic colors. Production
        // keyword/hash assignment and color configuration are untouched.
        (Color, Color) DemoColors(string t) => t switch
        {
            "throw_arrow" => (new Color("37C9FF"),new Color("EAF9FF")),
            "beam_holy" => (new Color("A477FF"),new Color("FFD5F2")),
            "fall_meteor" => (new Color("FF6D35"),new Color("FFF2A4")),
            "arc_blade" => (new Color("28E5B3"),new Color("ADFFF1")),
            "local_runes" => (new Color("8B78FF"),new Color("F7D381")),
            "local_ripple" => (new Color("38B8F4"),new Color("D9F9FF")),
            _ => (p,q)
        };
        AttackFxProfile AttackDemo(string t)
        {
            var (a,b)=DemoColors(t); return new(t,a,b,1.05f,.65f);
        }
        EntryFxProfile EntryDemo(string t)
        {
            var (a,b)=DemoColors(t);
            return new(t,a,b,1.05f,BattleFxProfiles.IsFullTemplate(t)?BattleFxProfiles.DefaultEntryDuration(t):.60f,
                t.StartsWith("full_", StringComparison.Ordinal));
        }
        if(kind=="keyword-read-proof")
        {
            RunKeywordReadProofForShot();return;
        }
        if(kind=="high-cost-full-map")
        {
            int all=0,high=0,oldFull=0,added=0,lowUnchanged=0,tokens=0,manualLocal=0,violations=0,legacyFullChanged=0;
            foreach(var pool in _store.PoolRuntimes.OrderBy(p=>p.Key))
            {
                int poolHigh=0,poolAdded=0,poolOld=0,poolTokens=0,poolNonHigh=0;
                foreach(var d in pool.Value.AllCards.Values.OrderBy(d=>d.CardId))
                {
                    all++;
                    var old=BattleFxProfiles.AutomaticEntryBeforeHighCost(d);
                    var current=BattleFxProfiles.AutomaticEntry(d);
                    if(old.FullScreen && !old.Equals(current)) { legacyFullChanged++; violations++; }
                    if(!BattleFxProfiles.RequiresFullEntry(d))
                    {
                        if(!old.Equals(current))violations++; else { lowUnchanged++; poolNonHigh++; }
                        continue;
                    }
                    poolHigh++;high++;if(d.IsToken){poolTokens++;tokens++;}
                    if(old.FullScreen){poolOld++;oldFull++;}else {poolAdded++;added++; if(current.Template=="full_gate")violations++;}
                    if(!current.FullScreen || !BattleFxProfiles.IsFullTemplate(current.Template))violations++;
                    var effective=BattleFxProfiles.Entry(d,pool.Key);
                    bool manual=DiyFxProfiles.Get(d.PackId,d.CardId).Entry is {FullScreen:false};
                    if(!effective.FullScreen){if(manual)manualLocal++;else violations++;}
                    string name=(d.NameChs??d.Name??"").Replace('\t',' ').Replace('\n',' ');
                    GD.Print($"[high-cost-row]\t{pool.Key}\t{d.CardId}\t{d.BaseCost}\t{d.IsToken}\t{old.Template}\t{old.FullScreen}\t{current.Template}\t{effective.Template}\t{effective.FullScreen}\t{manual}\t{name}");
                }
                GD.Print($"[high-cost-pool] pool={pool.Key} high={poolHigh} existing={poolOld} added={poolAdded} tokens={poolTokens} unchangedNonHigh={poolNonHigh}");
            }
            GD.Print($"[high-cost-map] checked={all} high={high} existing={oldFull} added={added} tokens={tokens} unchangedNonHigh={lowUnchanged} legacyFullChanged={legacyFullChanged} explicitDiyLocal={manualLocal} violations={violations}");
            if(high==0||violations!=0){Missing("high cost default map violation");return;}
            GD.Print("[high-cost-map] PASS all high-cost follower defaults; prior full and other profiles unchanged");
            GetTree().Quit(0);return;
        }
        if(kind=="full-media-inventory")
        {
            foreach(string id in BattleFxProfiles.FullTemplates)
            {
                string path=FullscreenEntryFxLayer.MediaPath(id);
                if(path==null || !ResourceLoader.Exists(path) || ResourceLoader.Load<VideoStream>(path)==null)
                { Missing("embedded fullscreen video "+id);return; }
                GD.Print($"[full-media-inventory] embedded {id}");
            }
            GD.Print($"[full-media-inventory] PASS count={BattleFxProfiles.FullTemplates.Count}");
            return;
        }
        if(kind=="legacy-extra" || kind=="legacy-special-win-one")
        {
            // Only the unmatched extra-turn fixture needs an in-memory resultCard;
            // current official extra-turn spell is already covered by the gated movie.
            bool win=kind=="legacy-special-win-one";
            int id=win?118334010:2147000000;
            if(!win)st.RegisterCard(new ShadowverseFan.KernelV3.Ast.CardDef
            {
                CardId=id,Name="Temporary extra turn probe",Kind=ShadowverseFan.KernelV3.Ast.CardKind.Spell,BaseCost=0,
                Abilities=new[]{new ShadowverseFan.KernelV3.Ast.AbilityDef
                {
                    Trigger=ShadowverseFan.KernelV3.Ast.TriggerSpec.Of(CoreEvent.OnPlay),
                    Body=new ShadowverseFan.KernelV3.Ast.EffectNode[]{
                        new ShadowverseFan.KernelV3.Ast.GrantExtraTurnNode{Count=ShadowverseFan.KernelV3.Ast.NumExpr.Const(2)}}
                }}
            });
            var resultCard=st.SpawnCard(id,ZoneRef.Hand,0);
            if(resultCard?.Def==null || BattleFxProfiles.Spell(resultCard.Def)!=null){Missing("unmatched result resultCard");return;}
            if(win)st.WriteEntityCounter(resultCard,st.Schema.Counter("spellboost"),50);
            _lastEventIdx=st.EventLog.Count;ResetBoardAnimations();Rebuild();
            int resultStart=st.EventLog.Count,extra=st.Players[0].PendingExtraTurns;
            if(!_ctrl.TryPlayCard(resultCard,out var reason)){Missing("result native play "+reason);return;}
            var result=st.EventLog.Skip(resultStart).Where(e=>e.Kind==CoreEvent.OnCounterChange &&
                e.CounterName==(win?"special_win":"extra_turn") && e.Subject?.EntityId==resultCard.EntityId).ToArray();
            if(result.Length!=1 || (win?st.Winner()!=0:st.Players[0].PendingExtraTurns!=extra+2))
            {Missing($"native result event={result.Length} winner={st.Winner()} extra={st.Players[0].PendingExtraTurns}");return;}
            Rebuild();
            GD.Print($"[legacy-movie-proof] PASS native kind={kind} subject={resultCard.EntityId} winner={st.Winner()} extra={st.Players[0].PendingExtraTurns}");
            return;
        }
        if(kind=="high-entry"||kind=="high-entry-one")
        {
            if(!int.TryParse(template,out int chosen)){Missing("high-cost card ID");return;}
            var highCard=st.SpawnCard(chosen,ZoneRef.Hand,0);
            if(highCard?.Def==null||!BattleFxProfiles.RequiresFullEntry(highCard.Def)||highCard.Def.BaseCost>10){Missing("legal high-cost follower missing");return;}
            var old=BattleFxProfiles.AutomaticEntryBeforeHighCost(highCard.Def);
            var actual=BattleFxProfiles.Entry(highCard.Def,st.Pool?.PoolId);
            if(old.FullScreen||!actual.FullScreen||actual.Template=="full_gate"){Missing("new high-cost entry contract");return;}
            st.WriteCounter(0,st.Schema.Counter("pp"),10);
            _lastEventIdx=st.EventLog.Count;ResetBoardAnimations();Rebuild();
            int highBefore=_ctrl.Board(0).Count,highStart=st.EventLog.Count;
            bool highPlayed=_ctrl.TryPlayCard(highCard,out string highReason);
            var highEntered=st.EventLog.Skip(highStart).Count(IsFollowerEntryEvent);
            Rebuild();
            if(!highPlayed||highEntered!=1||_ctrl.Board(0).Count!=highBefore+1||_ctrl.Runner.IsWaitingForInput){Missing($"high-cost legal entry {highReason}");return;}
            int ppAfter=st.ReadCounter(0,st.Schema.Counter("pp"));
            GD.Print($"[high-cost-entry] PASS real baseCost={highCard.Def.BaseCost} id={chosen} from={old.Template} to={actual.Template} entries={highEntered} ppRemaining={ppAfter}");
            return;
        }
        if(kind=="auto-full-map")
        {
            foreach(var pool in _store.PoolRuntimes.OrderBy(p=>p.Key))
            foreach(var d in pool.Value.AllCards.Values.OrderBy(d=>d.CardId))
            {
                var fx=d.Kind==ShadowverseFan.KernelV3.Ast.CardKind.Spell?BattleFxProfiles.AutomaticSpell(d):
                    d.Kind==ShadowverseFan.KernelV3.Ast.CardKind.Follower?BattleFxProfiles.AutomaticEntry(d):null;
                if(fx is {FullScreen:true} f)
                    GD.Print($"[auto-full-map] pool={pool.Key} id={d.CardId} template={f.Template} name={d.NameChs??d.Name}");
            }
            GD.Print("[auto-full-map] PASS compiled default map");
            return;
        }
        if(kind=="diy-native")
        {
            if(!int.TryParse(template,out int chosenId)){Missing("DIY card ID");return;}
            var diyCard=st.SpawnCard(chosenId,ZoneRef.Hand,0);
            if(diyCard?.Def==null){Missing("DIY card");return;}
            var draft=DiyFxProfiles.Get(diyCard.Def.PackId,chosenId);
            if(draft.Attack==null&&draft.Entry==null){Missing("DIY saved profile not loaded");return;}
            diyCard.Cost=Math.Min(diyCard.Cost,7);
            _lastEventIdx=st.EventLog.Count;ResetBoardAnimations();Rebuild();
            RunDiyNativeProbe(diyCard,draft,st.EventLog.Count);
            return;
        }
        if (kind is "gate-one" or "gate-two")
        {
            // Test only, real compiled CardDef and native payment/OnPlay/entry.
            // Establish an affordable hand cost to simulate prior discounts,
            // not a fake event or a synthetic profile.
            if (!int.TryParse(template, out int cardId1)) { Missing("gate fixture card ID"); return; }
            var actual = st.CardDefOf(cardId1);
            if (actual == null) { Missing("gate fixture definition"); return; }
            bool spell = actual.Kind == ShadowverseFan.KernelV3.Ast.CardKind.Spell;
            var profile = spell ? BattleFxProfiles.Spell(actual) : BattleFxProfiles.Entry(actual);
            var gates = _store.PoolRuntimes[kind == "gate-one" ? "一代" : "二代"].AllCards.Values.Where(d => d.Kind == ShadowverseFan.KernelV3.Ast.CardKind.Spell
                ? BattleFxProfiles.Spell(d)?.Template == "full_gate"
                : d.Kind == ShadowverseFan.KernelV3.Ast.CardKind.Follower && BattleFxProfiles.Entry(d).Template == "full_gate")
                .Select(d => d.CardId).OrderBy(id => id).ToArray();
            int[] gateExpected = kind == "gate-one" ? [101334020,103341010,116341010] : [10134310,11134120];
            if (!gates.SequenceEqual(gateExpected)) { Missing("gate mapping " + string.Join(",", gates)); return; }
            GD.Print($"[gate-fixture] actual compiled gate IDs={string.Join(",", gates)}");
            var gatePlayed = st.SpawnCard(cardId1, ZoneRef.Hand, 0);
            if (gatePlayed == null) { Missing("gate hand entity"); return; }
            gatePlayed.Cost = Math.Min(gatePlayed.Cost, 7);
            _lastEventIdx = st.EventLog.Count; ResetBoardAnimations(); Rebuild();
            int n = st.EventLog.Count, gateBefore = _ctrl.Board(0).Count;
            int extra = st.Players[0].PendingExtraTurns;
            if (!_ctrl.TryPlayCard(gatePlayed, out var reason)) { Missing("native gate play: " + reason); return; }
            var evs = st.EventLog.Skip(n).ToArray();
            int entries = evs.Count(e => IsFollowerEntryEvent(e) && e.Subject?.EntityId == gatePlayed.EntityId);
            var play = evs.Where(e => e.Kind == CoreEvent.OnPlay && e.Subject?.EntityId == gatePlayed.EntityId).ToArray();
            if (play.Length != 1 || entries != (spell ? 0 : 1) ||
                (spell && (play[0].Subject?.Snapshot?.Zone != ZoneRef.None || gatePlayed.Zone != ZoneRef.Cemetery || _ctrl.Board(0).Count != gateBefore)) ||
                (cardId1 == 101334020 && st.Players[0].PendingExtraTurns != extra + 1) ||
                (cardId1 == 10134310 && st.ReadCounter(0,st.Schema.Counter("pp")) != 10) ||
                _ctrl.Runner.IsWaitingForInput)
            { Missing($"gate native result spell={spell} play={play.Length} entries={entries} zone={gatePlayed.Zone}"); return; }
            Rebuild();
            GD.Print($"[gate-fixture] PASS id={cardId1} template={profile?.Template??"none"} spell={spell} board={gateBefore}->{_ctrl.Board(0).Count} zone={gatePlayed.Zone} extra={st.Players[0].PendingExtraTurns} pp={st.ReadCounter(0,st.Schema.Counter("pp"))}");
            return;
        }
        if (kind is "ability-damage" or "ability-wave" or "ability-mixed")
        {
            int[] boundary = [0, 4, 5, 9, 10, 14, 15, 19, 20, 99];
            if (!boundary.Select(AbilityDamageFxLibrary.Tier).SequenceEqual(new[] { 0,0,1,1,2,2,3,3,4,4 }))
            { Missing("damage tier boundary"); return; }
            // Native damage resolver fixture: real source/target entities and the
            // real amount/cap pipeline, with no synthetic visual event injection.
            if (kind == "ability-damage")
            {
                bool immune=template=="shake-immune",barrier=template=="shake-barrier";
                bool shakeProbe=immune||barrier||template.StartsWith("shake-",StringComparison.Ordinal);
                string amountText=immune||barrier?"20":shakeProbe?template.Substring(6):template;
                if (!int.TryParse(amountText, out int amount) || amount < 0 || amount > 35)
                { Missing("fixture amount 0..35"); return; }
                var sourceCard = st.SpawnCard(10132310, ZoneRef.Hand, 0);
                var targetCard = st.SpawnCard(10001130, ZoneRef.Board, 1);
                if (sourceCard == null || targetCard == null) { Missing("damage fixture cards"); return; }
                targetCard.MaxLife = targetCard.Life = 40;
                if(immune)targetCard.Keywords.Add(st.Schema.Keyword("immune_damage"));
                if(barrier)targetCard.Keywords.Add(st.Schema.Keyword("barrier"));
                int impactsBefore=_battleBackdrop.ImpactShakeCount;
                _lastEventIdx = st.EventLog.Count; ResetBoardAnimations(); Rebuild();
                int n0 = st.EventLog.Count;
                st.ApplyDamage(targetCard, amount, 0, ShadowverseFan.KernelV3.Ast.DamageSourceMask.Ability, sourceCard);
                var damage = st.EventLog.Skip(n0).Where(e => e.Kind == CoreEvent.OnDamaged).ToList();
                if(immune||barrier)
                {
                    if(damage.Any(e=>e.Amount>0)||targetCard.Life!=40)
                    {Missing("native blocked damage contract");return;}
                    Rebuild();VerifyDamageImpactForShot(impactsBefore,0,0);return;
                }
                if (amount == 0 && damage.Count == 0)
                {
                    GD.Print("[ability-fixture] zero event suppressed by native rules; no synthetic VFX");
                    Rebuild(); return;
                }
                if (damage.Count != 1 || damage[0].Amount != amount || damage[0].VisualAbilityDamage != true || targetCard.Life != 40 - amount)
                { Missing("native ability damage contract"); return; }
                Rebuild(); GD.Print($"[ability-fixture] PASS actual resolver amount={amount} life=40->{targetCard.Life}");
                if(shakeProbe)VerifyDamageImpactForShot(impactsBefore,amount>=7?1:0,amount);
                return;
            }
            if (kind == "ability-wave")
            {
                var spell = st.SpawnCard(10132310, ZoneRef.Hand, 0);
                if (spell == null) { Missing("actual proof spell"); return; }
                for (int i = 0; i < 3; i++)
                {
                    var victim = st.SpawnCard(10001130, ZoneRef.Board, 1);
                    if (victim == null) { Missing("actual area victim"); return; }
                    victim.MaxLife = victim.Life = 10;
                }
                st.WriteCounter(0, st.Schema.Counter("earth_sigil"), 5);
                _lastEventIdx = st.EventLog.Count; ResetBoardAnimations(); Rebuild();
                int n0 = st.EventLog.Count;
                if (!_ctrl.TryPlayCard(spell, out var reason) || _ctrl.EffectivePendingChoice?.Kind != ChoiceKind.SelectMode)
                { Missing("actual spell choice: " + reason); return; }
                _ctrl.SubmitChoice(_ctrl.EffectivePendingChoice.ChoiceId, 2);
                var damage = st.EventLog.Skip(n0).Where(e => e.Kind == CoreEvent.OnDamaged).ToList();
                if (damage.Count != 3 || damage.Any(e => e.Amount != 4 || e.VisualAbilityDamage != true)
                    || st.ReadCounter(0, st.Schema.Counter("earth_sigil")) != 2)
                { Missing("native spell area/payment contract"); return; }
                Rebuild(); GD.Print("[ability-fixture] PASS real Proof mode3, 3 x 4 damage, sigil 5->2"); return;
            }
            var source = st.SpawnCard(10544110, ZoneRef.Board, 0);
            if (source == null) { Missing("real end-turn mixed source"); return; }
            for (int i = 0; i < 2; i++)
            {
                var victim = st.SpawnCard(10001130, ZoneRef.Board, 1);
                if (victim == null) { Missing("mixed victim"); return; }
                victim.MaxLife = victim.Life = 20;
            }
            _ctrl.Leader(0).Life = 10;
            _lastEventIdx = st.EventLog.Count; ResetBoardAnimations(); Rebuild();
            int mixedImpactsBefore=_battleBackdrop.ImpactShakeCount;
            int startMixed = st.EventLog.Count;
            _ctrl.Runner.EndTurn();
            var eventsMixed = st.EventLog.Skip(startMixed).ToList();
            var hits = eventsMixed.Where(e => e.Kind == CoreEvent.OnDamaged).ToList();
            if (hits.Count != 2 || hits.Any(e => e.Amount != 8 || e.VisualAbilityDamage != true)
                || eventsMixed.Count(e => e.Kind == CoreEvent.OnHealed && e.Amount == 8) != 1)
            { Missing("native mixed periodic damage/heal contract"); return; }
            Rebuild(); GD.Print("[ability-fixture] PASS real end-turn, 2 x 8 damage plus 8 heal");
            if(template=="shake")VerifyDamageImpactForShot(mixedImpactsBefore,1,8);
            return;
        }
        if (kind == "earth-rite-text")
        {
            // Exercise the real loaded proofCard and actual mode-choice panel.
            var proofCard = st.SpawnCard(10132310, ZoneRef.Hand, 0);
            if (proofCard == null) { Missing("earth rite proofCard 10132310"); return; }
            st.WriteCounter(0, st.Schema.Counter("earth_sigil"), 5);
            var modes = proofCard.Def.Abilities.SelectMany(a => a.Body)
                .OfType<ShadowverseFan.KernelV3.Ast.BranchModeNode>().SingleOrDefault();
            if (modes == null || modes.Options.Count != 3 || modes.Options[2].Count != 1
                || modes.Options[2][0] is not ShadowverseFan.KernelV3.Ast.ConditionalNode pay
                || pay.Then[0] is not ShadowverseFan.KernelV3.Ast.ModifyCounterNode { Op: ShadowverseFan.KernelV3.Ast.CounterOp.SpendEarthRite } cost
                || cost.Delta.Value != 3)
            { Missing("proofCard's real spend AST"); return; }
            var legacy = new ShadowverseFan.KernelV3.Lang.ChineseCardPrinter(_store.Catalog.Glossary);
            string prior = legacy.PrintNodes(modes.Options[2]);
            string first = _store.CardPrinter.PrintNodes(modes.Options[0]);
            string third = _store.CardPrinter.PrintNodes(modes.Options[2]);
            string full = _store.CardPrinter.PrintCardBody(proofCard.Def);
            if (!prior.Contains("获得3层【土之印】")
                || !first.Contains("获得4层【土之印】")
                || !third.StartsWith("【土之秘术3】", StringComparison.Ordinal)
                || third.Contains("获得") || full.Contains("获得3层【土之印】"))
            { Missing($"display mismatch old={prior} first={first} third={third} full={full}"); return; }
            GD.Print($"[earth-render] legacy={prior} option1={first} option3={third}");
            _lastEventIdx = st.EventLog.Count;
            ResetBoardAnimations(); Rebuild();
            if (!_ctrl.TryPlayCard(proofCard, out var reason) || _ctrl.EffectivePendingChoice?.Kind != ChoiceKind.SelectMode
                || _ctrl.GetPendingBranchModeNode()?.Options.Count != 3)
            { Missing("actual mode choice: " + reason); return; }
            Rebuild();
            GD.Print("[earth-render] PASS real pending UI, no mode selected; engine AST SpendEarthRite(3), legacy exporter retained");
            return;
        }
        if (kind == "albert-overflow")
        {
            // Real native enhanced card, manual super evolution, then actual
            // user mouse input. Set only starting scene HP/PP/SEP.
            st.WriteCounter(0,st.Schema.Counter("pp"),10);
            st.WriteCounter(0,st.Schema.Counter("sep"),2);
            var albert=st.SpawnCard(11124110,ZoneRef.Hand,0);
            if(albert==null||!_ctrl.TryPlayCard(albert,out _)||_ctrl.Board(0).Count!=3||
               st.ReadCounter(0,st.Schema.Counter("pp"))!=1||!_ctrl.TryEvolve(albert,true)||!albert.IsSuperEvolved)
            {Missing("Albert native enhance9 + manual super evolve");return;}
            int power=albert.Attack;
            var opponents=new List<RuntimeEntity>();
            for(int i=0;i<4;i++)
            {
                var unit=st.SpawnCard(10001130,ZoneRef.Board,1);
                if(unit==null){Missing("Albert fixture enemy");return;}
                int hp=power*2+5;
                if(i==1)hp=template=="sweep"?power:template=="combat"?power+1:power*2+5;
                else if(i==0||template=="multi")hp=power;
                unit.MaxLife=unit.Life=hp;
                opponents.Add(unit);
            }
            _lastEventIdx=st.EventLog.Count;ResetBoardAnimations();Rebuild();
            RunAlbertOverflowProbe(albert,opponents,st.EventLog.Count,template,power,_ctrl.Leader(1).Life);
            return;
        }
        if (kind == "precontrol")
        {
            bool counter = template.StartsWith("counter", StringComparison.Ordinal);
            _shotLegacyCombatBlocking = template.EndsWith("-legacy", StringComparison.Ordinal);
            var allies = new List<RuntimeEntity>();
            var foes = new List<RuntimeEntity>();
            for(int i=0;i<5;i++)
            {
                var ally=st.SpawnCard(10001110,ZoneRef.Board,0);
                var foe=st.SpawnCard(10001130,ZoneRef.Board,1);
                if(ally==null || foe==null){Missing("precontrol full-board entities");return;}
                ally.EnteredTurn=st.PlayerTurnNumber(0)-1;
                ally.MaxLife=ally.Life=20;
                foe.MaxLife=foe.Life=20;
                foe.Attack=counter?4:0;
                allies.Add(ally);foes.Add(foe);
            }
            _shotAttackProfile=AttackDemo("throw_arrow");
            _lastEventIdx=st.EventLog.Count;ResetBoardAnimations();Rebuild();
            RunPrecontrolProbe(allies[1],foes[1],allies[3],foes[3],st.EventLog.Count,counter,_shotLegacyCombatBlocking);
            return;
        }
        if (kind is "attack" or "face" or "invalid" or "attack-full" or "attack-full-upper" or "attack-full-drag" or "attack-lethal-defender" or "attack-both-die" or "attack-zero-counter" or "attack-counter-barrier" or "attack-drain" or "attack-shake-counter")
        {
            bool dense = kind.StartsWith("attack-full", StringComparison.Ordinal);
            bool upper = kind == "attack-full-upper";
            if (dense)
            {
                for (int i=0;i<2;i++)
                {
                    var ally = st.SpawnCard(10001110, ZoneRef.Board, 0);
                    var foe = st.SpawnCard(10001130, ZoneRef.Board, 1);
                    if (ally == null || foe == null) { Missing("full board prefix"); return; }
                    ally.EnteredTurn = st.PlayerTurnNumber(0)-1;
                    // Include the evolved border/crown in the real footprint.
                    foe.IsSuperEvolved = (i==1);
                }
            }
            var attacker = st.SpawnCard(10001110, ZoneRef.Board, 0);
            var defender = kind == "face" ? _ctrl.Leader(1) : st.SpawnCard(10001130, ZoneRef.Board, 1);
            if (dense && attacker != null && defender != null)
            {
                attacker.MaxLife = attacker.Life = 20;
                defender.MaxLife = defender.Life = 20;
                for (int i=0;i<2;i++)
                {
                    var ally = st.SpawnCard(10001110, ZoneRef.Board, 0);
                    var foe = st.SpawnCard(10001130, ZoneRef.Board, 1);
                    if (ally == null || foe == null) { Missing("full board suffix"); return; }
                    ally.EnteredTurn = st.PlayerTurnNumber(0)-1;
                    foe.IsSuperEvolved = (i==0);
                }
                if (upper) _ctrl.DirectorTogglePerspective();
                if (_ctrl.Board(0).Count!=5 || _ctrl.Board(1).Count!=5)
                { Missing("full board size"); return; }
            }
            if (attacker == null || defender == null) { Missing("real cards"); return; }
            if(kind=="attack-lethal-defender"){attacker.MaxLife=attacker.Life=20;defender.MaxLife=defender.Life=1;}
            if(kind=="attack-both-die"){attacker.MaxLife=attacker.Life=1;defender.MaxLife=defender.Life=1;}
            if(kind is "attack-zero-counter" or "attack-counter-barrier" or "attack-drain")
            {
                attacker.MaxLife=attacker.Life=20;defender.MaxLife=defender.Life=20;
                if(kind=="attack-zero-counter")defender.Attack=0;
                if(kind=="attack-counter-barrier")attacker.Keywords.Add(st.Schema.Keyword("barrier"));
                if(kind=="attack-drain")
                {
                    attacker.Keywords.Add(st.Schema.Keyword("drain"));
                    _ctrl.Leader(0).Life=10;
                }
            }
            if(kind=="attack-shake-counter")
            {
                attacker.MaxLife=attacker.Life=20;defender.MaxLife=defender.Life=20;
                attacker.Attack=6;defender.Attack=7;
            }
            int combatImpactsBefore=_battleBackdrop.ImpactShakeCount;
            attacker.EnteredTurn = st.PlayerTurnNumber(0) - 1;
            _lastEventIdx = st.EventLog.Count;
            ResetBoardAnimations();
            Rebuild();
            if (!string.IsNullOrEmpty(template)) _shotAttackProfile = AttackDemo(template);
            int old = st.EventLog.Count;
            int life = defender.Life;
            var target = kind == "invalid" ? _ctrl.Leader(1) : defender;
            if(kind=="attack-full-drag"){RunFullBoardAttackDragProbe(attacker,defender,old,life);return;}
            string reason = "";
            bool ok;
            if (upper)
            {
                // Real engine call with spectator orientation reversed; the UI
                // controller ordinarily allows only the perspective player's input.
                ok = _ctrl.Runner.Combat.CanAttack(attacker, target, out reason);
                if (ok) _ctrl.Runner.Attack(attacker, target);
            }
            else ok = _ctrl.TryAttack(attacker, target, out reason);
            var events = st.EventLog.Skip(old).ToList();
            int clash = events.Count(e => e.Kind == CoreEvent.OnCounterChange && e.CounterName == "combat_clash");
            int dmg = events.Count(e => e.Kind == CoreEvent.OnDamaged);
            var exchange=events.FirstOrDefault(e=>IsCombatFence(e,"combat_exchange_end"));
            if(exchange!=null)
                GD.Print($"[combat-fixture] native kind={kind} outgoing={exchange.Amount} retaliation={exchange.SecondaryAmount} deaths={events.Count(e=>e.Kind==CoreEvent.OnDestroy)} heals={events.Count(e=>e.Kind==CoreEvent.OnHealed)} barriers={events.Count(e=>e.Kind==CoreEvent.OnKeywordModified&&e.CounterName=="barrier"&&e.Amount==-1)} attackerHp={attacker.Life} targetHp={defender.Life}");
            Rebuild();
            if (kind == "invalid")
            {
                if (ok || clash != 0) { Missing("illegal ward bypass unexpectedly accepted"); return; }
                GD.Print("[vfx-shot] PASS invalid attack rejected without clash");
            }
            else
            {
                if (!ok || clash != 1 || dmg == 0 || defender.Life >= life)
                { Missing($"real attack ok={ok} clash={clash} damage={dmg} reason={reason}"); return; }
                GD.Print($"[vfx-shot] PASS real {kind} clash={clash} damageEvents={dmg} targetHp={life}->{defender.Life}");
                if(kind=="attack-shake-counter")
                {
                    if(exchange==null||exchange.Amount!=6||exchange.SecondaryAmount!=7)
                    {Missing("native counter threshold contract");return;}
                    VerifyDamageImpactForShot(combatImpactsBefore,1,7);
                }
            }
            return;
        }
        bool multiple = kind is "local-many" or "full-many" or "full-three" or "full-extended-three" or "full-extended-other-three" or "mixed";
        if (!multiple && kind != "entry") { Missing("unknown fixture"); return; }
        int cardId = multiple ? 10211310 : 10001120;
        var card = st.SpawnCard(cardId, ZoneRef.Hand, 0);
        if (card == null) { Missing("real entry card"); return; }
        _shotEntryProfiles = kind switch
        {
            "local-many" => new Queue<EntryFxProfile>(new[] { EntryDemo("local_ripple"), EntryDemo("local_clockwork"), EntryDemo("local_star_rift") }),
            "full-many" => new Queue<EntryFxProfile>(new[] { EntryDemo("full_gate"), EntryDemo("full_rift"), EntryDemo("local_ripple") }),
            "full-three" => new Queue<EntryFxProfile>(new[] { EntryDemo("full_eclipse"), EntryDemo("full_grimoire"), EntryDemo("full_dragon_storm") }),
            "full-extended-three" => new Queue<EntryFxProfile>(new[] { EntryDemo("full_aurora"), EntryDemo("full_sigil_forge"), EntryDemo("full_phoenix") }),
            "full-extended-other-three" => new Queue<EntryFxProfile>(new[] { EntryDemo("full_tidal_maelstrom"), EntryDemo("full_crystal_bloom"), EntryDemo("full_sword_ascension") }),
            "mixed" => new Queue<EntryFxProfile>(new[] { EntryDemo("local_ripple"), EntryDemo("full_gate"), EntryDemo("local_holy") }),
            _ => new Queue<EntryFxProfile>(new[] { EntryDemo(string.IsNullOrEmpty(template) ? "local_ripple" : template) })
        };
        _lastEventIdx = st.EventLog.Count;
        ResetBoardAnimations();
        Rebuild();
        int start = st.EventLog.Count, before = _ctrl.Board(0).Count;
        bool atmosphereBench=kind is ("full-extended-three" or "full-extended-other-three")&&Array.Exists(OS.GetCmdlineUserArgs(),a=>a=="--full-atmosphere-bench");
        if(atmosphereBench && Array.Exists(OS.GetCmdlineUserArgs(),a=>a=="--full-double-decode-bench"))
        {
            RunDoubleDecodeForShot(card,start,before);return;
        }
        if(atmosphereBench)
        {
            DisplayServer.WindowSetVsyncMode(DisplayServer.VSyncMode.Disabled);Engine.MaxFps=0;
            SetBattleBackdropForShot(0);_battleBackdrop.SetMotionEnabled(false,persist:false);
            BattleFrameTrace.Start();
        }
        bool played = _ctrl.Runner.PlayCard(card);
        var entered = st.EventLog.Skip(start).Where(e => IsFollowerEntryEvent(e)).ToList();
        GD.Print("[vfx-shot] raw " + string.Join(" ", st.EventLog.Skip(start).Select(e =>
            $"{e.Kind}:{e.CounterName}:{e.Subject?.EntityId}:{e.PlayerId}")));
        Rebuild();
        int expected = multiple ? 3 : 1;
        if (!played || entered.Count != expected || _ctrl.Board(0).Count != before + expected || _ctrl.Runner.IsWaitingForInput)
        { Missing($"real entry played={played} entered={entered.Count} board={_ctrl.Board(0).Count}"); return; }
        GD.Print($"[vfx-shot] PASS real summon events={entered.Count} board={before}->{_ctrl.Board(0).Count}");
        if(atmosphereBench)FinishAtmosphereBenchForShot();
    }

    private void RunKeywordReadProofForShot()
    {
        try
        {
            var st=_ctrl.State;var schema=st.Schema;
            var words=new[]{"barrier","ward","ambush","intimidate","aura","immune_effects","immune_effects_except_stats",
                "immune_damage","immune_ability_damage","immune_combat_damage","bane","drain","free_evolve","free_super_evolve",
                "max_attacks_per_turn","damage_cap"};
            var ordinary=st.SpawnCard(10001120,ZoneRef.Board,0);
            var foe=st.SpawnCard(10001110,ZoneRef.Board,1);
            if(ordinary==null||foe==null)throw new InvalidOperationException("real baseline card definition");
            var subjects=new List<RuntimeEntity>{ordinary,foe};int checks=0;
            void Check(string phase,bool expected)
            {
                bool direct=BoardKeywordReadGuard.CanReadDirect(st);
                if(direct!=expected)throw new InvalidOperationException($"{phase}: guard={direct} expected={expected}");
                int positive=0,damageMods=0;
                foreach(var e in subjects)
                {
                    foreach(var word in words)
                    {
                        var key=schema.Keyword(word);
                        bool actual=st.HasEffectiveKeyword(e,key),display=BoardKeywordReadGuard.Has(st,e,key,direct);
                        checks++;if(actual)positive++;
                        if(actual!=display)throw new InvalidOperationException($"{phase}: {e.Def.CardId} {word} mismatch");
                    }
                    // The shortcut may skip this enumeration only when its
                    // actual native result is empty for every current subject.
                    damageMods+=st.QueryDamageModifiers(e).Count();
                }
                if(direct&&damageMods!=0)throw new InvalidOperationException("direct read suppressed real modifier");
                GD.Print($"[keyword-read-proof] phase={phase} direct={direct} subjects={subjects.Count} words={words.Length} positive={positive} nativeDamageMods={damageMods} activeGrants={st.GrantedAbilities.Count}");
            }
            Check("ordinary-real",true);
            if(!st.HasEffectiveKeyword(ordinary,schema.Keyword("ward")))throw new InvalidOperationException("real ward control missing");
            var aura=st.SpawnCard(10123110,ZoneRef.Board,0);var shield=st.SpawnCard(10401110,ZoneRef.Board,1);
            if(aura==null||shield==null)throw new InvalidOperationException("actual printed aura cards missing");
            subjects.Add(aura);subjects.Add(shield);
            var realAura=aura.Def.Abilities.FirstOrDefault(ab=>ab.Trigger?.Event==CoreEvent.PassiveAura);
            if(realAura==null||!st.HasEffectiveKeyword(aura,schema.Keyword("max_attacks_per_turn")))
                throw new InvalidOperationException("real printed passive multihit missing");
            Check("printed-real-aura",false);
            aura.IsSilenced=true;shield.IsSilenced=true;
            Check("silenced-only-aura",true);
            st.GrantAbility(ordinary,realAura);
            if(!st.HasEffectiveKeyword(ordinary,schema.Keyword("max_attacks_per_turn")))
                throw new InvalidOperationException("real granted passive positive missing");
            Check("granted-real-aura",false);
            st.ClearGrantedAbilities(ordinary);
            Check("grant-cleared",true);
            var lastWords=ordinary.Def.Abilities.FirstOrDefault(ab=>ab.Trigger?.Event==CoreEvent.OnDestroy);
            if(lastWords==null)throw new InvalidOperationException("real nonpassive grant control missing");
            st.GrantAbility(ordinary,lastWords);
            Check("nonpassive-grant-ignored",true);
            st.ClearGrantedAbilities(ordinary);
            Check("nonpassive-cleared",true);
            var hand=st.SpawnCard(10002120,ZoneRef.Hand,0);
            if(hand==null)throw new InvalidOperationException("actual hand control missing");
            st.GrantAbility(hand,realAura);
            Check("hand-source-ignored",true); // engine never considers this source zone for an aura.
            st.ClearGrantedAbilities(hand);
            var leader=st.Players[0].Leader;
            if(leader==null)throw new InvalidOperationException("actual public leader missing");
            st.GrantAbility(leader,realAura);
            if(!st.HasEffectiveKeyword(leader,schema.Keyword("max_attacks_per_turn")))throw new InvalidOperationException("actual public leader grant not effective");
            Check("leader-passive-grant",false);
            st.ClearGrantedAbilities(leader);
            Check("leader-grant-cleared",true);
            var balth=st.CardDefOf(10153140);
            if(balth?.CrestDef==null)throw new InvalidOperationException("actual source crest definition missing");
            var crest=st.GainCrest(balth.CardId,balth.Name,0,balth.CrestDef);
            if(crest==null||crest.Zone!=ZoneRef.CrestArea)throw new InvalidOperationException("actual native crest creation failed");
            subjects.Add(crest);Check("ordinary-real-crest",true);
            st.GrantAbility(crest,realAura);
            if(!st.HasEffectiveKeyword(crest,schema.Keyword("max_attacks_per_turn")))throw new InvalidOperationException("actual public crest grant not effective");
            Check("crest-passive-grant",false);
            st.ClearGrantedAbilities(crest);Check("crest-grant-cleared",true);
            GD.Print($"[keyword-read-proof] PASS nativeEquals={checks} actualCards=10001120,10001110,10123110,10401110 plus actual public crest");GetTree().Quit(0);
        }
        catch(Exception ex){GD.PushError("[keyword-read-proof] FAIL "+ex.Message);GetTree().Quit(3);}
    }

    // Test-only controlled three-cinematic interval. Do not alter either
    // stream. Both actual stream clocks must advance to prove overlap.
    private async void RunDoubleDecodeForShot(RuntimeEntity card,int eventStart,int boardBefore)
    {
        async System.Threading.Tasks.Task Frame()=>await ToSignal(GetTree(),SceneTree.SignalName.ProcessFrame);
        try
        {
            bool moving=!Array.Exists(OS.GetCmdlineUserArgs(),a=>a=="--static-double-decode-control");
            DisplayServer.WindowSetVsyncMode(DisplayServer.VSyncMode.Disabled);Engine.MaxFps=0;
            SetBattleBackdropForShot(0);_battleBackdrop.SetMotionEnabled(moving,persist:false);
            var warm=System.Diagnostics.Stopwatch.StartNew();
            while(warm.Elapsed.TotalSeconds<.6||moving&&(!_battleBackdrop.VideoReady||_battleBackdrop.VideoPosition<.6))
            {
                if(warm.Elapsed.TotalSeconds>3)throw new InvalidOperationException("controlled backdrop did not warm");
                await Frame();
            }
            var clock=System.Diagnostics.Stopwatch.StartNew();
            var proc=System.Diagnostics.Process.GetCurrentProcess();var cpuStart=proc.TotalProcessorTime;long rssStart=proc.WorkingSet64;
            var counts=new int[4];var both=new int[4];var bgAdv=new double[4];var movieAdv=new double[4];
            var intervals=new double[4,4096];double prevSec=clock.Elapsed.TotalSeconds;
            double prevBg=_battleBackdrop.VideoPosition,prevMovie=_fullEntryFx.MediaPosition;int prevPhase=3;
            bool prevMovieActive=false,prevBgReady=_battleBackdrop.VideoReady;
            BattleFrameTrace.Start();
            bool played=_ctrl.Runner.PlayCard(card);
            var entered=_ctrl.State.EventLog.Skip(eventStart).Where(e=>IsFollowerEntryEvent(e)).ToList();
            Rebuild();
            if(!played||entered.Count!=3||_ctrl.Board(0).Count!=boardBefore+3||_ctrl.Runner.IsWaitingForInput)
                throw new InvalidOperationException("controlled actual summon failed");
            GD.Print("[double-decode] PASS real summon=3");
            double doneAt=-1;
            do
            {
                await Frame();double now=clock.Elapsed.TotalSeconds;
                if(now>16)throw new InvalidOperationException("controlled trilogy did not finish");
                double bg=_battleBackdrop.VideoPosition,mov=_fullEntryFx.MediaPosition;
                bool movieActive=_fullEntryFx.UsingVideo&&_fullEntryFx.DecoderActive;
                bool bgReady=_battleBackdrop.VideoReady;
                int phase=movieActive?(_fullEntryFx.Progress<.12f?0:_fullEntryFx.Progress<=.78f?1:2):3;
                if(counts[prevPhase]>=4096)throw new InvalidOperationException("controlled trace ring limit");
                intervals[prevPhase,counts[prevPhase]++]=(now-prevSec)*1000;
                if(bgReady&&prevBgReady&&movieActive&&prevMovieActive&&bg>=prevBg&&mov>=prevMovie&&phase==prevPhase)
                {both[phase]++;bgAdv[phase]+=bg-prevBg;movieAdv[phase]+=mov-prevMovie;}
                prevSec=now;prevBg=bg;prevMovie=mov;prevPhase=phase;prevMovieActive=movieActive;prevBgReady=bgReady;
                if(!_seq.Busy&&!_fullEntryFx.Running&&!_fullEntryFx.DecoderActive&&doneAt<0)doneAt=now;
            }while(doneAt<0||clock.Elapsed.TotalSeconds-doneAt<.5);
            string summary=BattleFrameTrace.StopAndReport(moving?"double-decode-dynamic":"double-decode-static");
            proc.Refresh();GD.Print(summary);
            for(int phase=0;phase<4;phase++)
            {
                var values=new double[counts[phase]];for(int i=0;i<values.Length;i++)values[i]=intervals[phase,i];Array.Sort(values);
                double Q(double q)=>values.Length==0?0:values[Math.Clamp((int)Math.Ceiling(values.Length*q)-1,0,values.Length-1)];
                GD.Print($"[double-decode] moving={moving} phase={phase} count={values.Length} bothActiveIntervals={both[phase]} bgAdvance={bgAdv[phase]:F3} fullAdvance={movieAdv[phase]:F3} p95Ms={Q(.95):F3} p99Ms={Q(.99):F3} maxMs={Q(1):F3}");
            }
            if(moving&&(both[1]<20||bgAdv[1]<4||movieAdv[1]<4))throw new InvalidOperationException("two progressing actual video players not proven");
            if(!moving&&both[1]!=0)throw new InvalidOperationException("static backdrop decoded");
            GD.Print($"[double-decode] PASS moving={moving} elapsed={clock.Elapsed.TotalSeconds:F3} cpu={(proc.TotalProcessorTime-cpuStart).TotalSeconds:F3} rssStart={rssStart} rssEnd={proc.WorkingSet64}");
            GetTree().Quit(0);
        }
        catch(Exception ex){GD.PushError("[double-decode] FAIL "+ex.Message);GetTree().Quit(3);}
    }

    private async void FinishAtmosphereBenchForShot()
    {
        try
        {
            var timer=System.Diagnostics.Stopwatch.StartNew();
            await ToSignal(GetTree(),SceneTree.SignalName.ProcessFrame);
            while(_seq.Busy&&timer.Elapsed.TotalSeconds<14)await ToSignal(GetTree(),SceneTree.SignalName.ProcessFrame);
            if(_seq.Busy||_fullEntryFx.Running||_fullEntryFx.DecoderActive)
                throw new InvalidOperationException("three actual fullscreen events did not finish");
            GD.Print(BattleFrameTrace.StopAndReport("three-fullscreen-actual"));
            GD.Print($"[full-atmosphere-bench] PASS serial three actual reveals elapsed={timer.Elapsed.TotalSeconds:F3}");
            GetTree().Quit(0);
        }
        catch(Exception ex){GD.PushError("[full-atmosphere-bench] FAIL "+ex.Message);GetTree().Quit(3);}
    }

    // Actual Godot GUI mouse dispatch with physical-window coordinate conversion,
    // rather than a synthetic damage or direct call to TryAttack.
    private async void RunFullBoardAttackDragProbe(RuntimeEntity attacker,RuntimeEntity defender,int old,int hp)
    {
        async System.Threading.Tasks.Task Frames(int n)
        {
            for(int i=0;i<n;i++)await ToSignal(GetTree(),SceneTree.SignalName.ProcessFrame);
        }
        Vector2 ToWindow(Vector2 v)=>GetViewport().GetFinalTransform()*v;
        void Move(Vector2 pos,bool pressed)
        {
            pos=ToWindow(pos);
            Input.ParseInputEvent(new InputEventMouseMotion{Position=pos,GlobalPosition=pos,
                ButtonMask=pressed?MouseButtonMask.Left:(MouseButtonMask)0});
            Input.FlushBufferedEvents();
        }
        void Button(Vector2 pos,bool pressed)
        {
            pos=ToWindow(pos);
            Input.ParseInputEvent(new InputEventMouseButton{Position=pos,GlobalPosition=pos,
                ButtonIndex=MouseButton.Left,Pressed=pressed,ButtonMask=pressed?MouseButtonMask.Left:(MouseButtonMask)0});
            Input.FlushBufferedEvents();
        }
        try
        {
            await Frames(5);
            bool trace=Array.Exists(OS.GetCmdlineUserArgs(),a=>a=="--trace-vfx-rebuild");
            if(trace)BattleFrameTrace.Start();
            var source=BoardUnitsOf(_boardAlly).First(w=>w.Entity.EntityId==attacker.EntityId);
            var target=BoardUnitsOf(_boardFoe).First(w=>w.Entity.EntityId==defender.EntityId);
            Vector2 a=VisualGlobalRect(source).GetCenter(),d=VisualGlobalRect(target).GetCenter();
            Move(a,false);Button(a,true);await Frames(1);
            Move(a.Lerp(d,.30f),true);await Frames(3);
            Move(d,true);await Frames(3);Button(d,false);await Frames(2);
            var events=_ctrl.State.EventLog.Skip(old).ToList();
            int clash=events.Count(e=>e.Kind==CoreEvent.OnCounterChange&&e.CounterName=="combat_clash");
            int damage=events.Count(e=>e.Kind==CoreEvent.OnDamaged);
            if(clash!=1 || damage==0 || defender.Life>=hp)
                throw new InvalidOperationException($"GUI attack clash={clash} damage={damage} hp={hp}->{defender.Life}");
            GD.Print($"[vfx-shot] PASS real GUI drag full board clash={clash} damageEvents={damage} targetHp={hp}->{defender.Life}");
            if(trace)
            {
                var watch=System.Diagnostics.Stopwatch.StartNew();
                while((_seq.Busy||ProfileAttackPending||_hoveringAttackers.Count>0)&&watch.Elapsed.TotalSeconds<8)await Frames(1);
                if(_seq.Busy||ProfileAttackPending||_hoveringAttackers.Count>0)
                    throw new InvalidOperationException("real GUI attack diagnostic not settled");
                GD.Print(BattleFrameTrace.StopAndReport("real-gui-full-board-attack-rebuild"));
                GD.Print("[board-rebuild-probe] PASS real GUI attack and retaliation settled");GetTree().Quit(0);
            }
        }
        catch(Exception e){GD.PushError("[vfx-shot] MISSING "+e.Message);GetTree().Quit(3);}
    }

    // Same real mouse input as normal BoardUnitWidget: hit-tested press,
    // motion, target highlighting and release. No direct TryAttack in this probe.
    private async void RunPrecontrolProbe(RuntimeEntity first,RuntimeEntity target1,
        RuntimeEntity second,RuntimeEntity target2,int old,bool counter,bool legacy)
    {
        async System.Threading.Tasks.Task Frames(int n)
        {for(int i=0;i<n;i++)await ToSignal(GetTree(),SceneTree.SignalName.ProcessFrame);}
        Vector2 ToWindow(Vector2 v)=>GetViewport().GetFinalTransform()*v;
        void Move(Vector2 pos,bool pressed)
        {
            pos=ToWindow(pos);
            Input.ParseInputEvent(new InputEventMouseMotion{Position=pos,GlobalPosition=pos,
                ButtonMask=pressed?MouseButtonMask.Left:(MouseButtonMask)0});
            Input.FlushBufferedEvents();
        }
        void Button(Vector2 pos,bool pressed)
        {
            pos=ToWindow(pos);
            Input.ParseInputEvent(new InputEventMouseButton{Position=pos,GlobalPosition=pos,
                ButtonIndex=MouseButton.Left,Pressed=pressed,ButtonMask=pressed?MouseButtonMask.Left:(MouseButtonMask)0});
            Input.FlushBufferedEvents();
        }
        Vector2 At(RuntimeEntity e,bool ally)=>VisualGlobalRect(BoardUnitsOf(ally?_boardAlly:_boardFoe)
            .First(w=>w.Entity?.EntityId==e.EntityId)).GetCenter();
        int Clashes()=>_ctrl.State.EventLog.Skip(old).Count(e=>IsCombatFence(e,"combat_clash"));
        try
        {
            await Frames(6);
            var a=At(first,true);var d=At(target1,false);
            Move(a,false);Button(a,true);await Frames(1);
            Move(a.Lerp(d,.30f),true);await Frames(2);
            Move(d,true);await Frames(2);Button(d,false);await Frames(2);
            if(Clashes()!=1)throw new InvalidOperationException("first native GUI attack not accepted");
            string phase=counter?"counter":"attack";
            for(int i=0;i<75 && (!ProfileAttackPending||_shotCombatRole!=phase);i++)await Frames(1);
            if(!ProfileAttackPending||_shotCombatRole!=phase)throw new InvalidOperationException("first actual cast phase not reached");
            if(!_ctrl.CanAttackWith(second)||!_ctrl.LegalAttackTargets(second).Contains(target2.EntityId))
                throw new InvalidOperationException("precontrol candidate not engine-legal");
            bool blocked=IsInputBlocked;ulong started=Engine.GetProcessFrames();
            a=At(second,true);d=At(target2,false);
            Move(a,false);Button(a,true);await Frames(1);
            Move(a.Lerp(d,.35f),true);await Frames(2);
            Move(d,true);await Frames(1);
            bool aiming=_attacker?.EntityId==second.EntityId&&_field.IsDraggingAttack;
            bool stillFirst=ProfileAttackPending&&_profiledHoverId==first.EntityId;
            ulong released=Engine.GetProcessFrames();
            Button(d,false);await Frames(1);
            int count=Clashes();
            GD.Print($"[precontrol] legacy={legacy} phase={phase} blocked={blocked} aimed={aiming} firstStillPlaying={stillFirst} down={started} release={released} clashes={count} first={first.EntityId} second={second.EntityId} hp1={target1.Life} hp2={target2.Life}");
            if(!stillFirst||blocked!=legacy||aiming==legacy||count!=(legacy?1:2))
                throw new InvalidOperationException("GUI precontrol regression expectation failed");
            for(int i=0;i<160&&(_seq.Busy||ProfileAttackPending||_hoveringAttackers.Count>0);i++)await Frames(1);
            if(_seq.Busy||ProfileAttackPending||_hoveringAttackers.Count>0||_attacker!=null)
                throw new InvalidOperationException("serial presentation did not settle");
            if(!legacy && (target1.Life>=20||target2.Life>=20))throw new InvalidOperationException("native attack results missing");
            GD.Print($"[precontrol] PASS legacy={legacy} phase={phase} settledFrame={Engine.GetProcessFrames()} clashes={Clashes()}");
        }
        catch(Exception e){GD.PushError("[vfx-shot] MISSING "+e.Message);GetTree().Quit(3);}
    }

    private async void RunAlbertOverflowProbe(RuntimeEntity albert,List<RuntimeEntity> opponents,int old,string mode,int power,int leaderBefore)
    {
        async System.Threading.Tasks.Task Frames(int n)
        {for(int i=0;i<n;i++)await ToSignal(GetTree(),SceneTree.SignalName.ProcessFrame);}
        Vector2 At(RuntimeEntity e,bool ally)=>GetViewport().GetFinalTransform()*VisualGlobalRect(
            BoardUnitsOf(ally?_boardAlly:_boardFoe).First(w=>w.Entity?.EntityId==e.EntityId)).GetCenter();
        void Move(Vector2 p,bool pressed)
        {Input.ParseInputEvent(new InputEventMouseMotion{Position=p,GlobalPosition=p,ButtonMask=pressed?MouseButtonMask.Left:(MouseButtonMask)0});Input.FlushBufferedEvents();}
        void Button(Vector2 p,bool pressed)
        {Input.ParseInputEvent(new InputEventMouseButton{Position=p,GlobalPosition=p,ButtonIndex=MouseButton.Left,
            Pressed=pressed,ButtonMask=pressed?MouseButtonMask.Left:(MouseButtonMask)0});Input.FlushBufferedEvents();}
        try
        {
            await Frames(6);
            var target=opponents[1];
            var a=At(albert,true);var d=At(target,false);
            Move(a,false);Button(a,true);await Frames(1);
            Move(a.Lerp(d,.30f),true);await Frames(2);Move(d,true);await Frames(2);Button(d,false);await Frames(2);
            var evs=_ctrl.State.EventLog.Skip(old).ToArray();
            var death=evs.Where(e=>e.Kind==CoreEvent.OnDestroy&&e.Subject?.Snapshot?.PlayerId==1).ToArray();
            var knock=death.Where(e=>e.KnockedBackBySuperEvolve).Select(e=>e.Subject?.EntityId??-1).ToArray();
            int[] expected=mode is "sweep" or "combat" ? [target.EntityId] : [];
            int expectedDeaths=mode=="multi"?3:mode is "sweep" or "combat"?2:1;
            var leader=_ctrl.Leader(1);
            int leaderDamage=evs.Where(e=>e.Kind==CoreEvent.OnDamaged&&e.Subject?.EntityId==leader.EntityId).Sum(e=>e.Amount);
            bool clash=evs.Any(e=>IsCombatFence(e,"combat_clash"));
            var aoe=evs.Where(e=>e.Kind==CoreEvent.OnDamaged&&e.VisualAbilityDamage==true&&
                opponents.Any(o=>o.EntityId==e.Subject?.EntityId)).ToArray();
            GD.Print($"[albert-overflow] mode={mode} albert={albert.EntityId} target={target.EntityId} power={power} dead={string.Join(",",death.Select(e=>e.Subject?.EntityId))} knock={string.Join(",",knock)} leader={leaderBefore}->{leader.Life} leaderDamage={leaderDamage} clash={clash} aoe={aoe.Length}");
            if(death.Length!=expectedDeaths||!knock.SequenceEqual(expected)||leaderBefore-leader.Life!=expected.Length||
                leaderDamage!=expected.Length||clash!=(mode!="sweep")||aoe.Length!=4||
                (target.Zone==ZoneRef.Cemetery)!=(expected.Length==1))
                throw new InvalidOperationException("native Albert overflow target binding");
            for(int i=0;i<180&&(_seq.Busy||ProfileAttackPending||_hoveringAttackers.Count>0);i++)await Frames(1);
            if(_seq.Busy||ProfileAttackPending||_hoveringAttackers.Count>0)
                throw new InvalidOperationException("Albert presentation did not settle");
            GD.Print($"[albert-overflow] PASS mode={mode} target={target.EntityId} marked={string.Join(",",knock)}");
        }
        catch(Exception e){GD.PushError("[vfx-shot] MISSING "+e.Message);GetTree().Quit(3);}
    }

    private async void RunDiyNativeProbe(RuntimeEntity card,DiyVfxDraft draft,int start)
    {
        async System.Threading.Tasks.Task Frames(int n)
        {for(int i=0;i<n;i++)await ToSignal(GetTree(),SceneTree.SignalName.ProcessFrame);}
        try
        {
            int initial=_ctrl.Board(0).Count;
            if(!_ctrl.TryPlayCard(card,out string reason))throw new InvalidOperationException(reason);
            Rebuild();
            bool spell=card.Def.Kind==ShadowverseFan.KernelV3.Ast.CardKind.Spell;
            bool native=_ctrl.State.EventLog.Skip(start).Any(e=>e.Kind==CoreEvent.OnPlay&&e.Subject?.EntityId==card.EntityId);
            if(!native||_ctrl.Board(0).Count!=initial+(spell?0:1))throw new InvalidOperationException("actual DIY native play");
            var actual=spell?BattleFxProfiles.Spell(card.Def,_ctrl.State.Pool?.PoolId):BattleFxProfiles.Entry(card.Def,_ctrl.State.Pool?.PoolId);
            if(draft.Entry!=null&&actual?.Template!=draft.Entry?.Template)throw new InvalidOperationException("saved entry not used");
            for(int i=0;i<240&&_seq.Busy;i++)await Frames(1);
            if(_seq.Busy)throw new InvalidOperationException("DIY entry queue stuck");
            if(draft.Attack is {} attack)
            {
                if(BattleFxProfiles.Attack(card.Def).Template!=attack.Template)throw new InvalidOperationException("saved attack not used");
                var st=_ctrl.State;
                card.EnteredTurn=st.PlayerTurnNumber(0)-1;
                var foe=st.SpawnCard(10001130,ZoneRef.Board,1);
                foe.Life=foe.MaxLife=20;
                _lastEventIdx=st.EventLog.Count;ResetBoardAnimations();Rebuild();
                int attackEventStart=st.EventLog.Count;
                if(!_ctrl.TryAttack(card,foe,out reason))throw new InvalidOperationException("DIY real attack "+reason);
                Rebuild();
                for(int i=0;i<120&&_seq.Busy;i++)await Frames(1);
                // Real starter is naturally zero-attack; do not invent foe
                // damage. Require the actual combat and positive retaliation.
                var combat=st.EventLog.Skip(attackEventStart).ToArray();
                if(_seq.Busy||!combat.Any(e=>IsCombatFence(e,"combat_clash"))||
                    !combat.Any(e=>e.Kind==CoreEvent.OnDamaged&&e.Amount>0))
                    throw new InvalidOperationException("DIY real attack not resolved");
            }
            GD.Print($"[diy-vfx-native] PASS id={card.Def.CardId} entry={draft.Entry?.Template??"auto"} attack={draft.Attack?.Template??"auto"} spell={spell}");
        }
        catch(Exception ex){GD.PushError("[diy-vfx-native] FAIL "+ex.Message);GetTree().Quit(3);}
    }

    private static void DumpPrefetchLifecycleForShot()
    {
        if(!Array.Exists(OS.GetCmdlineUserArgs(),a=>a=="--art-prefetch-lifecycle"))return;
        CardArtLoader.StopPrefetchLifecycleTrace();
        var events=CardArtLoader.PrefetchLifecycleSnapshot();
        foreach(var e in events) GD.Print($"[art-lifecycle] kind={e.Kind} png={e.Png} generation={e.Generation} reserved={e.ReservedBytes} ownBase={e.OwnDeckBase}");
        GD.Print($"[art-lifecycle] summary events={events.Length} dropped={CardArtLoader.PrefetchLifecycleDroppedCount}");
    }

    internal async void RunBoardClipPrefetchProofForShot()
    {
        async System.Threading.Tasks.Task Frame()=>await ToSignal(GetTree(),SceneTree.SignalName.ProcessFrame);
        async System.Threading.Tasks.Task Drain()
        {
            var sw=System.Diagnostics.Stopwatch.StartNew();
            while(CardArtLoader.PrefetchPending&&sw.Elapsed.TotalSeconds<12)await Frame();
            if(CardArtLoader.PrefetchPending)throw new InvalidOperationException("board clip fixture did not drain");
        }
        const int variantId=10104110;int oldVariant=CardArtLoader.GetPreferredVariant(variantId);bool changedVariant=false;
        try
        {
            await Frame();_startupCircleHints.Clear();BoardUnitWidget.PrepareBoardArtRaster();
            if(!BoardUnitWidget.CanUsePreparedBoardClip())throw new InvalidOperationException("native pixel codec not admitted");
            void Reset()
            {
                CardArtLoader.ClearCache();CardArtLoader.BeginBattlePrefetch();_artPrefetchOwned=true;
                if(CardArtLoader.PreparedBoardClipCount!=0||CardArtLoader.PreparedBoardClipBytes!=0)
                    throw new InvalidOperationException("clip generation not cleared");
            }
            string Pack(int id)=>_ctrl.State.CardDefOf(id)?.PackId??throw new InvalidOperationException("actual definition unavailable "+id);
            void Queue(int id,bool evolved=false,bool urgent=false)
            {
                if(!CardArtLoader.QueuePrefetch(id,Pack(id),evolved,urgent,prepareBoardClip:true))throw new InvalidOperationException("real prefetch not accepted "+id);
            }
            Texture2D Texture(int id,bool evolved)=>evolved?(CardArtLoader.LoadEvolved(id,Pack(id))??CardArtLoader.Load(id,Pack(id))):CardArtLoader.Load(id,Pack(id));
            int samples=0;
            void Compare(int id,bool amulet,bool evolved)
            {
                var t=Texture(id,evolved);
                using var prepared=CardArtLoader.TryTakePreparedBoardClip(id,t,amulet);
                if(prepared==null||t==null)throw new InvalidOperationException("worker sidecar unavailable for actual image "+id);
                using var gpu=t.GetImage();
                using var decoded=gpu?.Duplicate() as Image;
                if(decoded==null||decoded.IsEmpty())throw new InvalidOperationException("native readback unavailable "+id);
                if(decoded.IsCompressed())decoded.Decompress();decoded.Convert(Image.Format.Rgba8);
                using var reference=BoardUnitWidget.BuildBoardClipFromDecoded(decoded);
                var legacy=BoardUnitWidget.CompareArtRasterForShot(id,amulet,evolved);
                if(reference==null||!prepared.HasMipmaps()||!prepared.GetData().SequenceEqual(reference.GetData())||legacy is not { ByteExact:true })
                    throw new InvalidOperationException("native source/raster mismatch "+id);
                samples++;GD.Print($"[board-clip-proof] exact id={id} amulet={amulet} evolved={evolved} variant={CardArtLoader.GetPreferredVariant(id)} bytes={prepared.GetDataSize()} allMips=true");
            }
            Reset();Queue(10001110);Queue(10153120,evolved:true);Queue(10001210);Queue(10001130);
            await Drain();
            if(CardArtLoader.PreparedBoardClipCount!=4||CardArtLoader.PreparedBoardClipBytes>4L*1024*1024)
                throw new InvalidOperationException($"actual clip prewarm count={CardArtLoader.PreparedBoardClipCount}");
            Compare(10001110,false,false);Compare(10153120,false,true);
            if(CardArtLoader.LoadEvolved(10001210,Pack(10001210))!=null)throw new InvalidOperationException("missing-evolved resource fallback fixture changed");
            Compare(10001210,true,true); // resource fallback only; no amulet evolution simulated.
            long taken0=CardArtLoader.PreparedBoardClipTakeCount,uploaded0=CardArtLoader.PreparedBoardClipUploadCount;
            BattleFrameTrace.Start();await Frame();
            var f=_ctrl.State.SpawnCard(10001130,ZoneRef.Board,0);
            if(f==null)throw new InvalidOperationException("native board fixture card unavailable");
            _lastEventIdx=_ctrl.State.EventLog.Count;ResetBoardAnimations();Rebuild();
            for(int i=0;i<12;i++)await Frame();
            string report=BattleFrameTrace.StopAndReport("actual-board-clip-upload");GD.Print(report);
            if(CardArtLoader.PreparedBoardClipTakeCount-taken0!=1||CardArtLoader.PreparedBoardClipUploadCount-uploaded0!=1||
                !report.Contains("name=art.boardPreparedUpload calls=",StringComparison.Ordinal)||report.Contains("name=art.boardGetData calls=",StringComparison.Ordinal)||
                report.Contains("name=art.boardGpuReadback calls=",StringComparison.Ordinal))
                throw new InvalidOperationException("actual board draw did not consume sidecar");
            GD.Print("[board-clip-proof] real board draw preparedUpload=1 noMainGpuReadback=True noMainFullGetData=True");
            // Existing actual alternate pair in the same isolated install.
            CardArtLoader.SetPreferredVariant(variantId,3);changedVariant=true;Reset();Queue(variantId);Queue(variantId,evolved:true);await Drain();
            Compare(variantId,false,false);Compare(variantId,false,true);
            // Requeue another generation and ensure switching preference cannot
            // use a stale prepared source/texture even when the old object lives.
            Reset();Queue(variantId);await Drain();var stale=Texture(variantId,false);
            if(stale==null||CardArtLoader.PreparedBoardClipCount!=1)throw new InvalidOperationException("variant stale fixture source missing");
            CardArtLoader.SetPreferredVariant(variantId,0);
            if(CardArtLoader.PreparedBoardClipCount!=0||CardArtLoader.PreparedBoardClipBytes!=0||CardArtLoader.TryTakePreparedBoardClip(variantId,stale,false)!=null)
                throw new InvalidOperationException("stale alternate sidecar survived variant reset");
            CardArtLoader.SetPreferredVariant(variantId,oldVariant);changedVariant=false;
            Reset();Queue(10002120,urgent:true);await Drain();
            if(CardArtLoader.PreparedBoardClipCount!=0||Texture(10002120,false)==null)
                throw new InvalidOperationException("urgent base blocked by optional clip");
            Reset();int queued=0;
            foreach(var d in _store.Catalog.AllCards.Values.Where(d=>_ctrl.State.CardDefOf(d.CardId)!=null&&d.Kind is ShadowverseFan.KernelV3.Ast.CardKind.Follower or ShadowverseFan.KernelV3.Ast.CardKind.Amulet).OrderBy(d=>d.CardId))
            {
                if(CardArtLoader.QueuePrefetch(d.CardId,d.PackId,prepareBoardClip:true))queued++;
                if(queued>=20)break;
            }
            await Drain();if(queued<12||CardArtLoader.PreparedBoardClipCount==0||CardArtLoader.PreparedBoardClipCount>8||CardArtLoader.PreparedBoardClipBytes>4L*1024*1024)
                throw new InvalidOperationException("board clip ceiling fixture failed");
            GD.Print($"[board-clip-proof] bounded actual queue={queued} clipCount={CardArtLoader.PreparedBoardClipCount} clipBytes={CardArtLoader.PreparedBoardClipBytes}");
            CardArtLoader.EndBattlePrefetch();_artPrefetchOwned=false;
            if(CardArtLoader.PreparedBoardClipCount!=0||CardArtLoader.PreparedBoardClipBytes!=0)throw new InvalidOperationException("clip teardown not empty");
            DumpPrefetchLifecycleForShot();GD.Print($"[board-clip-proof] PASS samples={samples} exact allMips actualDraw=true altReset=true urgentBase=true capAndReset=true");GetTree().Quit(0);
        }
        catch(Exception ex){GD.PushError("[board-clip-proof] FAIL "+ex.Message);GetTree().Quit(3);}
        finally{if(changedVariant)CardArtLoader.SetPreferredVariant(variantId,oldVariant);}
    }

    internal async void RunUrgentEvolvedArtProofForShot()
    {
        async System.Threading.Tasks.Task Frame()=>await ToSignal(GetTree(),SceneTree.SignalName.ProcessFrame);
        async System.Threading.Tasks.Task Drain()
        {
            var sw=System.Diagnostics.Stopwatch.StartNew();
            while(CardArtLoader.PrefetchPending&&sw.Elapsed.TotalSeconds<8)await Frame();
            if(CardArtLoader.PrefetchPending)throw new InvalidOperationException("urgent fixture did not drain");
        }
        try
        {
            await Frame();
            const int id=10153120;
            var def=_ctrl.State.CardDefOf(id);
            if(def==null||!_myDeck.Cards.Any(c=>c.cardId==id))throw new InvalidOperationException("actual known 10153120 missing");
            int art=def.ArtCardId>0?def.ArtCardId:def.CardId;
            CardArtLoader.ClearCache();CardArtLoader.BeginBattlePrefetch();_artPrefetchOwned=true;
            _startupCircleHints.Clear();
            bool ownOnly=Array.Exists(OS.GetCmdlineUserArgs(),a=>a=="--art-own-only-proof");
            const int baseId=10152110;
            var baseDef=_ctrl.State.CardDefOf(baseId);
            if(baseDef==null||!_myDeck.Cards.Any(c=>c.cardId==baseId))throw new InvalidOperationException("actual own base card unavailable");
            int baseArt=baseDef.ArtCardId>0?baseDef.ArtCardId:baseDef.CardId;
            if(!CardArtLoader.QueuePrefetch(baseArt,baseDef.PackId,ownDeckBase:true))throw new InvalidOperationException("actual own base prefetch missing");
            var accepted=new List<(int id,string pack)>();
            var candidates=_store.Catalog.AllCards.Values.Where(d=>_ctrl.State.CardDefOf(d.CardId)!=null)
                .Select(d=>(id:d.ArtCardId>0?d.ArtCardId:d.CardId,pack:d.PackId)).Where(d=>d.id>0&&d.id!=art&&d.id!=baseArt)
                .DistinctBy(d=>d.id).OrderBy(d=>d.id).Take(100);
            foreach(var d in candidates)
            {
                if(CardArtLoader.QueuePrefetch(d.id,d.pack,false,ownDeckBase:ownOnly||accepted.Count<5))accepted.Add(d);
                if(CardArtLoader.PrefetchDeferredCount>=8)break;
            }
            await Drain();
            if(accepted.Count<16||CardArtLoader.PrefetchDeferredCount<4)
                throw new InvalidOperationException("saturated actual PNG queue not reached");
            var warmCard=accepted[0];var protectedCard=accepted[1];
            var actualRef=CardArtLoader.Load(warmCard.id,warmCard.pack);
            if(actualRef==null)throw new InvalidOperationException("baseline actual texture missing");
            // Protect a second already uploaded (but not yet actually used)
            // public texture; reclaim must not evict this or actualRef.
            if(!CardArtLoader.QueuePrefetch(protectedCard.id,protectedCard.pack,urgent:true))throw new InvalidOperationException("protected public prep missing");
            await Drain();
            long normalDeferred=CardArtLoader.PrefetchDeferredAddedCount;
            if(!CardArtLoader.QueuePrefetch(art,def.PackId,evolved:true)||CardArtLoader.PrefetchDeferredAddedCount<=normalDeferred)
                throw new InvalidOperationException("actual evolved card was not deferred before priority");
            long reclaimed0=CardArtLoader.PrefetchUrgentReclaimedCount,urgent0=CardArtLoader.PrefetchUrgentDeferredCount;
            long ownReclaimed0=CardArtLoader.PrefetchUrgentReclaimedOwnDeckBaseCount,otherReclaimed0=CardArtLoader.PrefetchUrgentReclaimedOtherCount;
            if(!CardArtLoader.QueuePrefetch(art,def.PackId,evolved:true,urgent:true))
                throw new InvalidOperationException("urgent public evolved admission failed");
            await Drain();
            long reclaimed=CardArtLoader.PrefetchUrgentReclaimedCount-reclaimed0;
            long ownReclaimed=CardArtLoader.PrefetchUrgentReclaimedOwnDeckBaseCount-ownReclaimed0;
            long otherReclaimed=CardArtLoader.PrefetchUrgentReclaimedOtherCount-otherReclaimed0;
            if(reclaimed<1||reclaimed>3||CardArtLoader.PrefetchUrgentDeferredCount<=urgent0||
                ownReclaimed+otherReclaimed!=reclaimed||(!ownOnly&&(ownReclaimed!=0||otherReclaimed==0))||
                (ownOnly&&(otherReclaimed!=0||ownReclaimed==0)))
                throw new InvalidOperationException($"bounded priority tier reclaim failed: {reclaimed} own={ownReclaimed} other={otherReclaimed}");
            if(CardArtLoader.PrefetchReservedBytes>96L*1024*1024||CardArtLoader.PreparedCircleBytes>3L*1024*1024)
                throw new InvalidOperationException("prefetch memory cap exceeded");
            BattleFrameTrace.Start();await Frame();
            var evo=CardArtLoader.LoadEvolved(art,def.PackId);
            var protectedTex=CardArtLoader.Load(protectedCard.id,protectedCard.pack);
            var again=CardArtLoader.Load(warmCard.id,warmCard.pack);
            // The actual natural-miss local base must still be warm when
            // lower-tier victims suffice; the all-own control permits eviction.
            var preservedBase=ownOnly?null:CardArtLoader.Load(baseArt,baseDef.PackId);
            await Frame();await Frame();
            string report=BattleFrameTrace.StopAndReport(ownOnly?"urgent-high-fallback":"urgent-own-base-retention");
            GD.Print(report);
            if(evo==null||protectedTex==null||(!ownOnly&&preservedBase==null)||!ReferenceEquals(actualRef,again)||
                !report.Contains("name=art.prefetchHit calls=",StringComparison.Ordinal)||
                report.Contains("name=art.decode calls=",StringComparison.Ordinal))
                throw new InvalidOperationException("urgent/protected/actual textures failed demand without synchronous decode");
            using var actual=evo.GetImage();
            using var source=Image.LoadFromFile(System.IO.Path.Combine(ContentPaths.PackCardsDirectory(def.PackId),$"{art}_e.png"));
            if(actual==null||source==null||source.IsEmpty())throw new InvalidOperationException("actual evolved art proof missing");
            if(source.IsCompressed())source.Decompress();source.Convert(Image.Format.Rgba8);source.GenerateMipmaps();
            if(!actual.HasMipmaps()||!actual.GetData().SequenceEqual(source.GetData()))
                throw new InvalidOperationException("urgent route changed evolved texture pixels/mips");
            CardArtLoader.EndBattlePrefetch();_artPrefetchOwned=false;
            if(CardArtLoader.PrefetchReservedBytes!=0||CardArtLoader.PrefetchScheduledCount!=0||
                CardArtLoader.PrefetchUrgentScheduledCount!=0||CardArtLoader.PreparedCircleCount!=0)
                throw new InvalidOperationException("urgent generation reset failed");
            DumpPrefetchLifecycleForShot();
            GD.Print($"[art-urgent-proof] PASS real evolved={id} reclaimed={reclaimed} own={ownReclaimed} other={otherReclaimed} ownBase={baseId} ownOnly={ownOnly} sameRGBA+mips protectedNoDecode=True actualTexturePreserved=True reset=zero");
            GetTree().Quit(0);
        }
        catch(Exception ex){GD.PushError("[art-urgent-proof] FAIL "+ex.Message);GetTree().Quit(3);}
    }

    internal async void RunCrestWarmProofForShot()
    {
        async System.Threading.Tasks.Task Frame()=>await ToSignal(GetTree(),SceneTree.SignalName.ProcessFrame);
        try
        {
            const int cardId=10153140;bool legacy=Array.Exists(OS.GetCmdlineUserArgs(),a=>a=="--legacy-startup-circle-warm");
            if(!_myDeck.Cards.Any(c=>c.cardId==cardId))throw new InvalidOperationException("actual known Balth deck missing");
            var def=_ctrl.State.CardDefOf(cardId);
            if(def?.CrestDef==null)throw new InvalidOperationException("actual Balth crest definition missing");
            int art=def.CrestDef.ArtCardId>0?def.CrestDef.ArtCardId:def.CrestDef.CardId;
            CardArtLoader.ClearCache();CardArtLoader.BeginBattlePrefetch();_artPrefetchOwned=true;
            // Simulate the actual source art already loaded by the opening
            // hand. No hidden draw state; exact same texture remains cached.
            if(CardArtLoader.Load(art)==null)throw new InvalidOperationException("source art not cached");
            CardArtLoader.ClearCircleCache();ConfigureStartupCircleHints(new[]{def});
            long warmBefore=CardArtLoader.StartupCircleWarmCount;
            BattleFrameTrace.Start();
            var sw=System.Diagnostics.Stopwatch.StartNew();
            while(sw.Elapsed.TotalSeconds<.7)await Frame();
            GD.Print(BattleFrameTrace.StopAndReport("crest-startup-idle"));
            bool warmed=CardArtLoader.HasCircleForShot(art);
            if(warmed==legacy||(!legacy&&CardArtLoader.StartupCircleWarmCount<=warmBefore))
                throw new InvalidOperationException("startup cached-circle gate failed");
            var st=_ctrl.State;
            st.WriteCounter(0,st.Schema.Counter("pp"),7);
            var card=st.SpawnCard(cardId,ZoneRef.Hand,0);
            if(card==null)throw new InvalidOperationException("real Balth fixture");
            _lastEventIdx=st.EventLog.Count;ResetBoardAnimations();Rebuild();
            long coldBefore=CardArtLoader.CircleColdBuildCount,hitBefore=CardArtLoader.CircleCacheHitCount;
            int prior=_ctrl.Crests(0).Count;
            BattleFrameTrace.Start();await Frame();
            if(!_ctrl.TryPlayCard(card,out string why))throw new InvalidOperationException("real visible legal crest play: "+why);
            Rebuild();
            sw.Restart();while((_seq.Busy||!CardArtLoader.HasCircleForShot(art))&&sw.Elapsed.TotalSeconds<5)await Frame();
            for(int i=0;i<3;i++)await Frame();
            GD.Print(BattleFrameTrace.StopAndReport("crest-native-entry"));
            long cold=CardArtLoader.CircleColdBuildCount-coldBefore,hit=CardArtLoader.CircleCacheHitCount-hitBefore;
            if(_seq.Busy||_ctrl.Crests(0).Count!=prior+1||!CardArtLoader.HasCircleForShot(art)||
                (!legacy&&(cold!=0||hit<=0))||(legacy&&cold<1))
                throw new InvalidOperationException($"native crest not exact legacy={legacy} cold={cold} hit={hit}");
            GD.Print($"[crest-warm-proof] PASS native actual Balth card={cardId} legacy={legacy} startupWarmed={warmed} crest={prior}->{_ctrl.Crests(0).Count} duringActionCold={cold} cacheHits={hit}");
            GetTree().Quit(0);
        }
        catch(Exception ex){GD.PushError("[crest-warm-proof] FAIL "+ex.Message);GetTree().Quit(3);}
    }

    internal async void RunArtDeferredProofForShot()
    {
        async System.Threading.Tasks.Task Frame()=>await ToSignal(GetTree(),SceneTree.SignalName.ProcessFrame);
        async System.Threading.Tasks.Task Drain()
        {
            var sw=System.Diagnostics.Stopwatch.StartNew();
            while(CardArtLoader.PrefetchPending&&sw.Elapsed.TotalSeconds<8)await Frame();
            if(CardArtLoader.PrefetchPending)throw new InvalidOperationException("runnable prefetch did not finish bounded wait");
        }
        try
        {
            await Frame();
            // Pure static branch fixture: explicit two-layer references only;
            // an arbitrary pool query containing an ID must not be predicted.
            var synthetic=new Dictionary<int,ShadowverseFan.KernelV3.Ast.CardDef>();
            foreach(int id in new[]{2,3,4,5,99})
                synthetic[id]=new ShadowverseFan.KernelV3.Ast.CardDef{CardId=id,PackId="test"};
            synthetic[2]=new ShadowverseFan.KernelV3.Ast.CardDef{CardId=2,PackId="test",Abilities=new[]{
                new ShadowverseFan.KernelV3.Ast.AbilityDef{Body=new ShadowverseFan.KernelV3.Ast.EffectNode[]{
                    new ShadowverseFan.KernelV3.Ast.TransformNode{IntoCardId=5}}}}};
            var seed=new ShadowverseFan.KernelV3.Ast.CardDef{CardId=1,PackId="test",PlayVariants=new[]{
                new ShadowverseFan.KernelV3.Ast.PlayVariant(4)},Abilities=new[]{new ShadowverseFan.KernelV3.Ast.AbilityDef{
                Body=new ShadowverseFan.KernelV3.Ast.EffectNode[]{
                new ShadowverseFan.KernelV3.Ast.SpawnCardNode{SourceKind=ShadowverseFan.KernelV3.Ast.CardSourceKind.CardId,CardId=2},
                new ShadowverseFan.KernelV3.Ast.SpawnCardNode{SourceKind=ShadowverseFan.KernelV3.Ast.CardSourceKind.PoolQuery,CardId=99},
                new ShadowverseFan.KernelV3.Ast.ConditionalNode{Then=new ShadowverseFan.KernelV3.Ast.EffectNode[]{
                    new ShadowverseFan.KernelV3.Ast.SpawnCardNode{CardId=3}}}}}}};
            var ids=PublicArtDependencies.Collect(new[]{seed},id=>synthetic.GetValueOrDefault(id)).Select(d=>d.CardId).OrderBy(x=>x).ToArray();
            if(!ids.SequenceEqual(new[]{2,3,4,5}))throw new InvalidOperationException("static public branch proof differs");
            var artifactDeck=_store.SavedDecks.FirstOrDefault(d=>d.Name?.Contains("造物鱼")==true);
            if(artifactDeck==null)throw new InvalidOperationException("real artifact deck missing");
            var artRoots=artifactDeck.Cards.Select(c=>_ctrl.State.CardDefOf(c.cardId)).Where(d=>d!=null).ToArray();
            var artExtra=PublicArtDependencies.Collect(artRoots,id=>_ctrl.State.CardDefOf(id));
            if(artExtra.Count==0||artExtra.Count>PublicArtDependencies.MaxExtra||!artExtra.Any(d=>d.IsToken))
                throw new InvalidOperationException("real artifact explicit generated-art coverage missing");
            GD.Print($"[art-deferred-proof] actual artifact deck known={artRoots.Length} public extra={artExtra.Count} ids={string.Join(",",artExtra.Select(d=>d.CardId))}, synthetic branches no dynamic pool pass");
            CardArtLoader.ClearCache();CardArtLoader.BeginBattlePrefetch();_artPrefetchOwned=true;
            long added0=CardArtLoader.PrefetchDeferredAddedCount,admitted0=CardArtLoader.PrefetchDeferredAdmittedCount,cancel0=CardArtLoader.PrefetchDeferredCancelledCount;
            var accepted=new List<(int id,string pack)>();var deferred=new List<(int id,string pack)>();
            var candidates=_store.Catalog.AllCards.Values.Where(d=>_ctrl.State.CardDefOf(d.CardId)!=null)
                .Select(d=>(id:d.ArtCardId>0?d.ArtCardId:d.CardId,pack:d.PackId)).Where(d=>d.id>0)
                .DistinctBy(d=>d.id).OrderBy(d=>d.id).Take(100);
            foreach(var d in candidates)
            {
                long before=CardArtLoader.PrefetchDeferredAddedCount;
                if(CardArtLoader.QueuePrefetch(d.id,d.pack,false))
                {
                    accepted.Add(d);
                    if(CardArtLoader.PrefetchDeferredAddedCount>before)deferred.Add(d);
                }
                if(CardArtLoader.PrefetchReservedBytes>96L*1024*1024||CardArtLoader.PrefetchScheduledCount>128)
                    throw new InvalidOperationException("prefetch cap exceeded");
                if(deferred.Count>=10)break;
            }
            if(deferred.Count<4||accepted.Count<8)throw new InvalidOperationException("insufficient actual capacity coverage");
            await Drain();
            int blocked=CardArtLoader.PrefetchDeferredCount;long held=CardArtLoader.PrefetchReservedBytes;
            if(blocked<=0)throw new InvalidOperationException("no real blocked metadata after initial upload");
            // Last of real deferred items must still be blocked by FIFO; a
            // direct demand removes it before synchronous decoding.
            var last=deferred[^1];
            long beforeCancel=CardArtLoader.PrefetchDeferredCancelledCount;
            if(CardArtLoader.Load(last.id,last.pack)==null||CardArtLoader.PrefetchDeferredCancelledCount<=beforeCancel)
                throw new InvalidOperationException("actual deferred demand cancellation missing");
            long beforeAdmit=CardArtLoader.PrefetchDeferredAdmittedCount;
            foreach(var d in accepted.Take(Math.Max(8,accepted.Count-deferred.Count)))
            {
                if(CardArtLoader.Load(d.id,d.pack)==null)throw new InvalidOperationException("real reserved texture missing");
                await Frame();
                if(CardArtLoader.PrefetchReservedBytes>96L*1024*1024)throw new InvalidOperationException("reserved overshoot");
            }
            await Drain();
            long promoted=CardArtLoader.PrefetchDeferredAdmittedCount-beforeAdmit;
            if(promoted<1)throw new InvalidOperationException("actual freed capacity did not admit backlog");
            CardArtLoader.EndBattlePrefetch();_artPrefetchOwned=false;
            if(CardArtLoader.PrefetchDeferredCount!=0||CardArtLoader.PrefetchScheduledCount!=0||CardArtLoader.PrefetchReservedBytes!=0||CardArtLoader.PreparedCircleCount!=0)
                throw new InvalidOperationException("generation reset did not clear speculative metadata and images");
            GD.Print($"[art-deferred-proof] PASS actual PNG candidates={accepted.Count} deferredAdded={CardArtLoader.PrefetchDeferredAddedCount-added0} initiallyBlocked={blocked} heldBytes={held} admitted={CardArtLoader.PrefetchDeferredAdmittedCount-admitted0} cancelled={CardArtLoader.PrefetchDeferredCancelledCount-cancel0} promotedAfterActualDemand={promoted} reset=zero");
            GetTree().Quit(0);
        }
        catch(Exception ex){GD.PushError("[art-deferred-proof] FAIL "+ex.Message);GetTree().Quit(3);}
    }

    internal async void RunCircleArtProofForShot()
    {
        try
        {
            await ToSignal(GetTree(),SceneTree.SignalName.ProcessFrame);
            var icons=_store.Catalog.AllCards.Values.Where(d=>_ctrl.State.CardDefOf(d.CardId)!=null)
                .OrderBy(d=>d.CardId).SelectMany(d=>new[]{d.CrestDef,d.FaithDef})
                .Where(d=>d!=null).Where(d=>d.CardId>0||d.ArtCardId>0)
                .DistinctBy(d=>(d.ArtCardId>0?d.ArtCardId:d.CardId)).Take(24).ToArray();
            var deck=_myDeck.Cards.Select(x=>_ctrl.State.CardDefOf(x.cardId)).Where(d=>d!=null&&d.Kind==ShadowverseFan.KernelV3.Ast.CardKind.Follower)
                .DistinctBy(d=>d.CardId).OrderBy(d=>d.CardId).Take(8).ToArray();
            int samples=0,crestSamples=0,workerSamples=0;double before=0,after=0;
            var items=icons.Select(d=>(def:d,evo:false,crest:true))
                .Concat(deck.SelectMany(d=>new[]{(def:d,evo:false,crest:false),(def:d,evo:true,crest:false)}));
            foreach(var item in items)
            {
                int art=item.def.ArtCardId>0?item.def.ArtCardId:item.def.CardId;
                var result=CardArtLoader.CompareCircleArtForShot(art,item.evo);
                if(!result.HasValue)continue;
                var r=result.Value;
                GD.Print($"[circle-art-check] id={item.def.CardId} art={art} crest={item.crest} evolved={item.evo} size={r.Width}x{r.Height} codec={r.CodecMode} baseDiff={r.BaseDifferingBytes} mipDiff={r.MipDifferingBytes} oldMs={r.LegacyRasterMs:F3} newMs={r.FastRasterMs:F3}");
                if(!r.ByteExact)throw new InvalidOperationException($"circle byte difference for {item.def.CardId}");
                var worker=CardArtLoader.CompareCircleWorkerSourceForShot(art,item.evo);
                if(worker==false)throw new InvalidOperationException($"CPU/GPU source circle mismatch {item.def.CardId}");
                if(worker==true)workerSamples++;
                samples++;if(item.crest)crestSamples++;before+=r.LegacyRasterMs;after+=r.FastRasterMs;
            }
            if(samples<16||crestSamples<2||workerSamples<16)
                throw new InvalidOperationException($"actual crest/CPU worker art coverage too small: {crestSamples}/{samples}/{workerSamples}");
            GD.Print($"[circle-art-proof] PASS samples={samples} actualCrests={crestSamples} workerSourceExact={workerSamples} 96x96 feather=.8 base+mips exact oldMs={before:F3} fastMs={after:F3}");
            var chosen=icons.Select(d=>(id:d.ArtCardId>0?d.ArtCardId:d.CardId,pack:d.PackId))
                .Where(d=>d.id>0).DistinctBy(d=>d.id).Take(6).ToArray();
            if(chosen.Length<4)throw new InvalidOperationException("actual crest prefetch sample missing");
            CardArtLoader.ClearCache();CardArtLoader.ClearCircleCache();CardArtLoader.BeginBattlePrefetch();_artPrefetchOwned=true;
            foreach(var d in chosen)CardArtLoader.QueuePrefetch(d.id,d.pack,false);
            var warm=System.Diagnostics.Stopwatch.StartNew();
            while(CardArtLoader.PrefetchPending&&warm.Elapsed.TotalSeconds<5)
                await ToSignal(GetTree(),SceneTree.SignalName.ProcessFrame);
            int ready=CardArtLoader.PreparedCircleCount;
            long hits=CardArtLoader.PreparedCircleTakeCount;
            async System.Threading.Tasks.Task<List<Texture2D>> ReadCircles(string label)
            {
                var results=new List<Texture2D>();BattleFrameTrace.Start();
                await ToSignal(GetTree(),SceneTree.SignalName.ProcessFrame);
                foreach(var d in chosen)
                {
                    var tex=CardArtLoader.LoadCircleCenter(d.id);
                    if(tex==null)throw new InvalidOperationException("actual circle unavailable");
                    results.Add(tex);
                    await ToSignal(GetTree(),SceneTree.SignalName.ProcessFrame);
                }
                await ToSignal(GetTree(),SceneTree.SignalName.ProcessFrame);
                GD.Print(BattleFrameTrace.StopAndReport(label));return results;
            }
            string[] HashCircleTextures(List<Texture2D> items)
            {
                var hashes=new List<string>();
                foreach(var tex in items)
                {
                    using var img=tex.GetImage();
                    if(img==null||!img.HasMipmaps()||img.GetWidth()!=96||img.GetHeight()!=96)
                        throw new InvalidOperationException("actual crest texture quality missing");
                    hashes.Add(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(img.GetData())));
                }
                return hashes.ToArray();
            }
            var preparedTextures=await ReadCircles("actual-crest-cpu-prepared");
            long consumed=CardArtLoader.PreparedCircleTakeCount-hits;
            if(consumed<4)throw new InvalidOperationException($"exact worker-source prepared hit coverage {consumed}/{chosen.Length}");
            var preparedHashes=HashCircleTextures(preparedTextures);
            CardArtLoader.EndBattlePrefetch();_artPrefetchOwned=false;CardArtLoader.ClearCircleCache();
            var originalTextures=await ReadCircles("same-actual-crest-gpu-readback");
            if(!preparedHashes.SequenceEqual(HashCircleTextures(originalTextures)))
                throw new InvalidOperationException("actual GPU circle texture SHA mismatch");
            GD.Print($"[circle-art-proof] PASS actual prepared source hits={consumed}/{chosen.Length} readyBefore={ready} sameTextureHashes={chosen.Length}");
            GetTree().Quit(0);
        }
        catch(Exception ex){GD.PushError("[circle-art-proof] FAIL "+ex.Message);GetTree().Quit(3);}
    }

    internal async void RunArtPathProofForShot()
    {
        try
        {
            await ToSignal(GetTree(),SceneTree.SignalName.ProcessFrame);
            var defs=_myDeck.Cards.Select(x=>_ctrl.State.CardDefOf(x.cardId)).Where(d=>d!=null).DistinctBy(d=>d.CardId).OrderBy(d=>d.CardId).Take(12).ToArray();
            if(defs.Length<8)throw new InvalidOperationException("actual deck missing");
            int samples=0,found=0,miss=0;double eager=0,lazy=0,hitEager=0,hitLazy=0;
            foreach(var d in defs)foreach(int variant in new[]{0,3,5,7,9})foreach(bool evo in new[]{false,true})
            foreach(string pack in new[]{d.PackId,null})
            {
                int art=d.ArtCardId>0?d.ArtCardId:d.CardId;
                var r=CardArtLoader.CompareArtPathForShot(art,variant,evo,pack,(samples&1)!=0);
                if(!string.Equals(r.eager,r.lazy,StringComparison.Ordinal))
                    throw new InvalidOperationException($"path mismatch: {d.CardId}/{variant}/{evo}");
                samples++;eager+=r.eagerMs;lazy+=r.lazyMs;
                if(r.eager==null)miss++;else{found++;hitEager+=r.eagerMs;hitLazy+=r.lazyMs;}
            }
            if(found<16||miss<16)throw new InvalidOperationException("path coverage inadequate");
            GD.Print($"[art-path-proof] PASS identical actual file/missing resolution {samples} queries hits={found} missing={miss} eagerMs={eager:F3} lazyMs={lazy:F3} hitEagerMs={hitEager:F3} hitLazyMs={hitLazy:F3}");
            GetTree().Quit(0);
        }
        catch(Exception ex){GD.PushError("[art-path-proof] FAIL "+ex.Message);GetTree().Quit(3);}
    }

    internal async void RunBoardRasterProofForShot()
    {
        async System.Threading.Tasks.Task Frame()=>await ToSignal(GetTree(),SceneTree.SignalName.ProcessFrame);
        try
        {
            await Frame();await Frame();
            var watch=System.Diagnostics.Stopwatch.StartNew();
            if(!BoardArtRasterizer.PrepareCodec())throw new InvalidOperationException("native RGBA8 codec unavailable; original path preserved");
            var deck=_myDeck.Cards.Select(x=>_ctrl.State.CardDefOf(x.cardId)).Where(d=>d!=null&&d.Kind==ShadowverseFan.KernelV3.Ast.CardKind.Follower).DistinctBy(d=>d.CardId).OrderBy(d=>d.CardId).Take(12).ToArray();
            var amulets=_store.Catalog.AllCards.Values.Where(d=>d.Kind==ShadowverseFan.KernelV3.Ast.CardKind.Amulet&&_ctrl.State.CardDefOf(d.CardId)!=null).OrderBy(d=>d.CardId).Take(4).ToArray();
            if(deck.Length<6||amulets.Length<2)throw new InvalidOperationException("insufficient actual follower/amulet art");
            int samples=0;double before=0,after=0;
            foreach(var item in deck.SelectMany(d=>new[]{(def:d,amulet:false,evo:false),(def:d,amulet:false,evo:true)})
                .Concat(amulets.Select(d=>(def:d,amulet:true,evo:false))))
            {
                var result=BoardUnitWidget.CompareArtRasterForShot(item.def.CardId,item.amulet,item.evo);
                if(!result.HasValue)continue;
                var r=result.Value;
                GD.Print($"[board-raster-check] id={item.def.CardId} amulet={item.amulet} evolved={item.evo} size={r.Width}x{r.Height} codec={r.CodecMode} baseDiff={r.BaseDifferingBytes} mipDiff={r.MipDifferingBytes} oldMs={r.LegacyRasterMs:F3} newMs={r.FastRasterMs:F3}");
                if(!r.ByteExact)throw new InvalidOperationException($"board art byte mismatch: {item.def.CardId} {r.FirstBaseDifference}/{r.FirstMipDifference}");
                samples++;before+=r.LegacyRasterMs;after+=r.FastRasterMs;
            }
            if(samples<16)throw new InvalidOperationException("insufficient successful actual image pairs");
            GD.Print($"[board-raster-proof] PASS samples={samples} SS=3 identical base+mips native oldMs={before:F3} fastMs={after:F3} elapsedMs={watch.Elapsed.TotalMilliseconds:F3}");
            GetTree().Quit(0);
        }
        catch(Exception ex){GD.PushError("[board-raster-proof] FAIL "+ex.Message);GetTree().Quit(3);}
    }

    internal async void RunArtPrefetchProofForShot()
    {
        async System.Threading.Tasks.Task Frame()=>await ToSignal(GetTree(),SceneTree.SignalName.ProcessFrame);
        async System.Threading.Tasks.Task WaitWall(double seconds)
        {
            var sw=System.Diagnostics.Stopwatch.StartNew();
            while(sw.Elapsed.TotalSeconds<seconds)await Frame();
        }
        try
        {
            DisplayServer.WindowSetVsyncMode(DisplayServer.VSyncMode.Disabled);Engine.MaxFps=0;
            SetBattleBackdropForShot(0);_battleBackdrop.SetMotionEnabled(false,persist:false);
            if(_artPrefetchOwned)CardArtLoader.EndBattlePrefetch();
            _artPrefetchOwned=false;
            var defs=_myDeck.Cards.Select(x=>_ctrl.State.CardDefOf(x.cardId)).Where(d=>d!=null)
                .DistinctBy(d=>d.CardId).OrderBy(d=>d.CardId).Take(12).ToArray();
            if(defs.Length<8)throw new InvalidOperationException("not enough actual deck art");
            string[] HashTextures(List<Texture2D> textures)
            {
                var hashes=new List<string>();
                foreach(var tex in textures)
                {
                    using var img=tex.GetImage();
                    if(img==null||img.IsEmpty()||!img.HasMipmaps())
                        throw new InvalidOperationException("actual full quality texture/mipmap missing");
                    hashes.Add(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(img.GetData())));
                }
                return hashes.ToArray();
            }
            async System.Threading.Tasks.Task<List<Texture2D>> DisplayCards(string label)
            {
                var textures=new List<Texture2D>();BattleFrameTrace.Start();await Frame();
                foreach(var d in defs)
                {
                    using(BattleFrameTrace.Measure("probe.artVisibility"))
                    {
                        int art=d.ArtCardId>0?d.ArtCardId:d.CardId;
                        var tex=CardArtLoader.Load(art,d.PackId);
                        if(tex==null)throw new InvalidOperationException("selected real card art unavailable");
                        // Board and CardVisualWidget use two different pack
                        // key forms. The exact same resolved PNG must share.
                        var boardTexture=CardArtLoader.Load(art);
                        if(!ReferenceEquals(tex,boardTexture))throw new InvalidOperationException("resolved-path dedup mismatch");
                        textures.Add(tex);
                    }
                    await WaitWall(.055);
                }
                await WaitWall(.20);
                GD.Print(BattleFrameTrace.StopAndReport(label));
                return textures;
            }
            CardArtLoader.ClearCache();await WaitWall(.20);
            var cold=await DisplayCards("same12.cold");
            var coldHash=HashTextures(cold);cold.Clear();
            CardArtLoader.ClearCache();CardArtLoader.BeginBattlePrefetch();_artPrefetchOwned=true;
            BattleFrameTrace.Start();await Frame();
            foreach(var d in defs)QueueVisibleArt(d,false);
            await WaitWall(3);
            GD.Print(BattleFrameTrace.StopAndReport("same12.prefetch-warmup"));
            var warm=await DisplayCards("same12.prefetched");
            var warmHash=HashTextures(warm);
            if(!coldHash.SequenceEqual(warmHash))throw new InvalidOperationException("prefetch changed texture pixels");
            GD.Print($"[art-prefetch-proof] PASS identical {defs.Length} full mipmapped textures SHA, shared explicit/implicit path; actual card IDs={string.Join(",",defs.Select(d=>d.CardId))}");
            GetTree().Quit(0);
        }
        catch(Exception ex)
        {
            GD.Print(BattleFrameTrace.StopAndReport("art-proof-failed"));
            GD.PushError("[art-prefetch-proof] FAIL "+ex.Message);GetTree().Quit(3);
        }
    }

    internal async void RunFrameTraceForShot(bool active)
    {
        async System.Threading.Tasks.Task Frame()=>await ToSignal(GetTree(),SceneTree.SignalName.ProcessFrame);
        async System.Threading.Tasks.Task WaitWall(double seconds)
        {
            var sw=System.Diagnostics.Stopwatch.StartNew();
            while(sw.Elapsed.TotalSeconds<seconds)await Frame();
        }
        try
        {
            DisplayServer.WindowSetVsyncMode(DisplayServer.VSyncMode.Disabled);
            Engine.MaxFps=0;
            SetBattleBackdropForShot(0);
            if(!active)
            {
                bool crestBench=Array.Exists(OS.GetCmdlineUserArgs(),a=>a=="--trace-balth-crest");
                if(crestBench)
                {
                    var st=_ctrl.State;var balth=st.CardDefOf(10153140);
                    if(balth?.CrestDef==null)throw new InvalidOperationException("real countdown crest missing");
                    var crest=st.GainCrest(balth.CardId,balth.Name,0,balth.CrestDef);
                    if(crest==null||crest.Zone!=ZoneRef.CrestArea||_ctrl.Board(0).Count!=5||_ctrl.Board(1).Count!=5)
                        throw new InvalidOperationException("controlled public crest/full board missing");
                    _lastEventIdx=st.EventLog.Count;ResetBoardAnimations();Rebuild();
                    GD.Print("[frame-crest-bench] actual Balth countdown crest and 5+5 board");
                }
                foreach(bool moving in crestBench?new[]{false}:new[]{false,true})
                {
                    _battleBackdrop.SetMotionEnabled(moving,persist:false);
                    await WaitWall(1.5);
                    BattleFrameTrace.Start();
                    await WaitWall(crestBench?12:21);
                    GD.Print(BattleFrameTrace.StopAndReport(crestBench?"full-board.crest":moving?"full-board.dynamic":"full-board.static"));
                }
            }
            else
            {
                _battleBackdrop.SetMotionEnabled(true,persist:false);
                await WaitWall(1);
                int windows=1;
                var winArg=Array.Find(OS.GetCmdlineUserArgs(),a=>a.StartsWith("--trace-windows=",StringComparison.Ordinal));
                if(winArg!=null&&int.TryParse(winArg.Substring(16),out int chosen))windows=Math.Clamp(chosen,1,3);
                int totalMoves=0;
                for(int window=0;window<windows&&!_ctrl.IsFinished;window++)
                {
                BattleFrameTrace.Start();
                var sw=System.Diagnostics.Stopwatch.StartNew();
                int moves=0;
                // Ordinary match controller, actual legal actions, including
                // real card plays and the opponent's native turn. Optional
                // consecutive bounded windows never restart the live match.
                while(sw.Elapsed.TotalSeconds<35&&!_ctrl.IsFinished)
                {
                    if(_ctrl.IsMyTurn&&!_seq.Busy&&!IsInputBlocked)
                    {
                        using(BattleFrameTrace.Measure("probe.playerAction"))
                        {
                            RuntimeEntity candidate;
                            using(BattleFrameTrace.Measure("probe.findLegalCandidate"))
                                candidate=_ctrl.Hand(0).FirstOrDefault(c=>c.Def?.Kind==ShadowverseFan.KernelV3.Ast.CardKind.Follower&&
                                    _ctrl.State.EffectiveCost(c)<=_ctrl.State.ReadCounter(0,_ctrl.State.Schema.Counter("pp"))&&_ctrl.Board(0).Count<5);
                            bool played=false;
                            if(candidate!=null)
                                using(BattleFrameTrace.Measure("probe.tryPlayCallback"))
                                    played=_ctrl.TryPlayCard(candidate,out _);
                            if(played){moves++;Rebuild();}
                            else
                            {
                                using(BattleFrameTrace.Measure("probe.endTurnCallback"))_ctrl.EndTurn();
                                Rebuild();moves++;
                            }
                        }
                    }
                    await Frame();
                }
                GD.Print(BattleFrameTrace.StopAndReport(windows==1?"normal-action-and-opponent":$"normal-window-{window+1}"));
                totalMoves+=moves;
                GD.Print($"[frame-trace] active window={window+1}/{windows} moves={moves} turn={_ctrl.State.TurnNumber} totalMoves={totalMoves}");
                }
            }
            DumpPrefetchLifecycleForShot();
            GD.Print("[frame-trace] PASS actual game wall-clock capture, no movie/fixed fps");
            GetTree().Quit(0);
        }
        catch(Exception ex)
        {
            GD.Print(BattleFrameTrace.StopAndReport("failed"));
            GD.PushError("[frame-trace] FAIL "+ex.Message);GetTree().Quit(3);
        }
    }

    public void RunFaithForShot(string mode)
    {
        void Missing(string reason)
        {
            GD.PushError("[faith-shot] MISSING " + reason);
            GetTree().Quit(3);
        }
        var st = _ctrl?.State;
        if (st == null || !_ctrl.IsDirectorMode) { Missing("director state"); return; }
        if (_ctrl.IsInMulligan) _ctrl.ConfirmPlayerMulligan(Array.Empty<RuntimeEntity>());
        if (_ctrl.IsInMulligan) _ctrl.ConfirmPlayerMulligan(Array.Empty<RuntimeEntity>());
        if (_ctrl.IsInMulligan || st.ActivePlayer != 0) { Missing("playing seat 0"); return; }
        _ctrl.SyncDirectorActivePerspective();
        var faith = st.FindFaith(0);
        if (faith == null || faith.Def?.ArtCardId != 10624120) { Missing("real Idmeta faith"); return; }

        // Isolated screenshot starting conditions only; no fake ability events.
        st.TurnNumber = 7;
        st.WriteCounter(0, st.Schema.Counter("ep"), 2);
        st.WriteCounter(0, st.Schema.Counter("sep"), 2);
        st.WriteCounter(0, st.Schema.Counter("pp"), 3);
        st.WriteCounter(0, st.Schema.Counter("faith"), 5);
        var unit = st.SpawnCard(10624120, ZoneRef.Board, 0);
        var enhance = st.SpawnCard(10621110, ZoneRef.Hand, 0);
        if (unit == null || enhance == null || !_ctrl.Runner.Turns.CanEvolve(0, unit))
        { Missing("legal evolve context"); return; }
        _lastEventIdx = st.EventLog.Count;
        ResetBoardAnimations();
        Rebuild();
        if (mode == "evolve-actions") { _actionPanel.ShowForEntity(unit); GD.Print("[faith-shot] PASS legal evolve controls"); return; }
        if (mode == "faith-before") { _actionPanel.ShowForEntity(faith); GD.Print("[faith-shot] PASS initial faith=5"); return; }

        var countBefore = st.GrantedCounterAbilities.Count;
        if (!_ctrl.Runner.Evolve(unit, false) || _ctrl.Runner.IsWaitingForInput)
        { Missing("real manual evolve"); return; }
        var grants = st.GrantedCounterAbilities.Skip(countBefore).Where(g => g.playerId == 0 && g.ctr.Name == "faith").ToList();
        if (grants.Count != 1 || st.ReadCounter(0, st.Schema.Counter("faith")) != 0)
        { Missing("faith payment and real grant"); return; }
        var grant = grants[0].ab;
        GD.Print("[faith-shot] PASS manual evolve, real faith paid 5, attached=1");
        Rebuild();
        if (mode == "faith-attached") { _actionPanel.ShowForEntity(faith); return; }

        int attack = unit.Attack, life = unit.Life;
        if (!_ctrl.Runner.PlayCard(enhance) || _ctrl.Runner.IsWaitingForInput)
        { Missing("real enhanced follower play"); return; }
        var history = unit.EffectHistory.FirstOrDefault(h => ReferenceEquals(h.SourceAbility, grant)
            && ReferenceEquals(h.SourceCard, faith.Def));
        if (!enhance.PlayedWithEnhance || unit.Attack != attack + 1 || unit.Life != life + 1 || history == null)
        { Missing("enhance +1/+1 or exact real faith instance history"); return; }
        GD.Print("[faith-shot] PASS real enhancement, faith grant triggered, unit +1/+1, exact source instance");
        Rebuild();
        if (mode == "faith-source" && !_actionPanel.OpenFaithInfluenceForShot(unit, grant))
            Missing("open precise source inspector");
    }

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
        ResetBoardAnimations();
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
    private const int UnitSpacing = 32;
    private const float FoeRowGap = 80f;
    private const float AllyRowGap = 96f;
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
        using var frameTrace=BattleFrameTrace.Measure("rebuild.layout");
        var vp = GetEffectiveViewportSize();

        // 浮窗栈锚在左下角纹章区正上方，跟随视口高度。
        _toastStack?.UpdateAnchor(vp);
        float sx = vp.X / DesignW;
        float sy = vp.Y / DesignH;

        Vector2 arena = new(
            BattlefieldCanvas.ArenaCenter.X * sx,
            BattlefieldCanvas.ArenaCenter.Y * sy);

        if (_foeLeader != null)
        {
            _foeLeader.PlaceAtViewportEdge(arena.X, vp.Y);
            var ldr1 = _ctrl?.Leader(1 - _ctrl.MyPlayerId);
            if (ldr1 != null)
                _unitCenters[ldr1.EntityId] = _foeLeader.PortraitCenterInParent;
        }

        if (_allyLeader != null)
        {
            // 我方主战者距窗口底部距离恒定（FlatEdgeY = 112px）
            _allyLeader.PlaceAtViewportEdge(arena.X, vp.Y);
            var ldr0 = _ctrl?.Leader(_ctrl.MyPlayerId);
            if (ldr0 != null)
                _unitCenters[ldr0.EntityId] = _allyLeader.PortraitCenterInParent;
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

        float boardW = Mathf.Max(700f * sx, BoardUnitWidget.UnitW * 5 + UnitSpacing * 4);
        float boardX = arena.X - boardW * 0.5f;
        float halfUnit = BoardUnitWidget.UnitH * 0.5f;

        // Board rows are mirrored about the viewport midpoint; the shared drop line follows the allied row.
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


    public bool HideLeadersForOutlineProbe()
    {
        if (_allyLeader == null || _foeLeader == null) return false;
        foreach (Control leader in new Control[] { _foeLeader, _allyLeader })
        {
            GD.Print($"[leader-outline] control={leader.GetType().Name} pos={leader.Position} size={leader.Size} scale={leader.Scale} globalRect={leader.GetGlobalRect()} clip={leader.ClipContents}");
            for (Node n = leader.GetParent(); n != null; n = n.GetParent())
                if (n is Control control)
                    GD.Print($"[leader-outline] parent={control.GetType().Name} rect={control.GetGlobalRect()} clip={control.ClipContents} visible={control.IsVisibleInTree()}");
            leader.Hide();
        }
        return true;
    }


    private void UpdateBackdropModeButton()
    {
        if (_backdropModeBtn != null && _battleBackdrop != null)
            _backdropModeBtn.Text = _battleBackdrop.MotionEnabled ? "动景" : "静景";
    }

    // Runs only on the explicit DevShot entry: one ordinary local battle,
    // same full board and hand throughout; real wall-clock, no fixed FPS.
    internal async void RunBattleVideoBenchmarkForShot()
    {
        void Check(bool ok, string why) { if (!ok) throw new InvalidOperationException(why); }
        async System.Threading.Tasks.Task Frame() => await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        async System.Threading.Tasks.Task Warm(double seconds)
        {
            var watch=System.Diagnostics.Stopwatch.StartNew();
            while (watch.Elapsed.TotalSeconds < seconds) await Frame();
        }
        string StateStamp() => $"{_ctrl.State.TurnNumber}/{_ctrl.State.EventLog.Count}/"
            + string.Join(",", _ctrl.Board(0).Select(x=>x.EntityId)) + "/"
            + string.Join(",", _ctrl.Board(1).Select(x=>x.EntityId)) + "/"
            + string.Join(",", _ctrl.Hand(0).Select(x=>x.EntityId)) + "/"
            + string.Join(",", _ctrl.Hand(1).Select(x=>x.EntityId));
        void Shot(string suffix)
        {
            string arg = Array.Find(OS.GetCmdlineUserArgs(), a => a.StartsWith("--shot="));
            if (arg == null) return;
            string f=arg.Substring(7);
            string dest=System.IO.Path.Combine(System.IO.Path.GetDirectoryName(f) ?? "",
                System.IO.Path.GetFileNameWithoutExtension(f)+"-"+suffix+".png");
            Check(GetViewport().GetTexture().GetImage().SavePng(dest)==Error.Ok,"battle screenshot");
        }
        string FrameHash()
        {
            var texture=_battleBackdrop.VideoFrame;
            Check(texture != null && texture.GetWidth()==1280 && texture.GetHeight()==720,"missing live battle frame");
            using var image=texture.GetImage();
            Check(image != null && !image.IsEmpty(),"empty battle frame");
            return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(image.GetData()));
        }
        async System.Threading.Tasks.Task SetMode(bool dynamic)
        {
            if (_battleBackdrop.MotionEnabled != dynamic)
            {
                // Real GUI toggle, not just a private setter. Input path is identical
                // to the player's button and must not touch battle state.
                var pos=GetViewport().GetFinalTransform()*_backdropModeBtn.GetGlobalRect().GetCenter();
                Input.ParseInputEvent(new InputEventMouseMotion { Position=pos, GlobalPosition=pos });
                Input.ParseInputEvent(new InputEventMouseButton { Position=pos, GlobalPosition=pos,
                    ButtonIndex=MouseButton.Left, Pressed=true, ButtonMask=MouseButtonMask.Left });
                Input.FlushBufferedEvents(); await Frame();
                Input.ParseInputEvent(new InputEventMouseButton { Position=pos, GlobalPosition=pos,
                    ButtonIndex=MouseButton.Left, Pressed=false });
                Input.FlushBufferedEvents(); await Frame();
            }
            Check(_battleBackdrop.MotionEnabled==dynamic,"actual motion toggle failed");
            // Move off UI before timing so hover draw state is identical in both modes.
            Input.ParseInputEvent(new InputEventMouseMotion { Position=new Vector2(1,1), GlobalPosition=new Vector2(1,1) });
            Input.FlushBufferedEvents();
        }
        async System.Threading.Tasks.Task Sample(int profile, bool dynamic, int block, string stamp)
        {
            await SetMode(dynamic);
            await Warm(1.2);
            Check(!dynamic || _battleBackdrop.VideoReady,"video decoder did not become ready");
            Check(dynamic || !_battleBackdrop.VideoReady,"static mode still decodes");
            Check(StateStamp()==stamp,"battle state changed before measure");
            string before=dynamic ? FrameHash() : "";
            using var proc=System.Diagnostics.Process.GetCurrentProcess();
            proc.Refresh();
            double cpuStart=proc.TotalProcessorTime.TotalSeconds;
            long wsStart=proc.WorkingSet64, wsPeak=wsStart, pvStart=proc.PrivateMemorySize64, pvPeak=pvStart;
            var times=new List<double>(1000);
            var watch=System.Diagnostics.Stopwatch.StartNew(); double last=0,memMark=0;
            long startMs=DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            while (watch.Elapsed.TotalSeconds < 3.0)
            {
                await Frame();
                double now=watch.Elapsed.TotalSeconds;
                times.Add((now-last)*1000); last=now;
                if (now-memMark>=.45) { proc.Refresh(); wsPeak=Math.Max(wsPeak,proc.WorkingSet64); pvPeak=Math.Max(pvPeak,proc.PrivateMemorySize64); memMark=now; }
            }
            long endMs=DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            double seconds=last;
            proc.Refresh(); double cpu=proc.TotalProcessorTime.TotalSeconds-cpuStart;
            long wsEnd=proc.WorkingSet64,pvEnd=proc.PrivateMemorySize64;
            times.Sort();
            double Quant(double f)=>times[Math.Clamp((int)Math.Ceiling(times.Count*f)-1,0,times.Count-1)];
            double videoMem=Performance.GetMonitor(Performance.Monitor.RenderVideoMemUsed);
            Check(StateStamp()==stamp,"battle state changed during test");
            if (dynamic) Check(_battleBackdrop.VideoReady && before!=FrameHash(),"battle picture did not animate");
            string mode=dynamic?"dynamic":"static";
            GD.Print(FormattableString.Invariant($"[battle-video-bench] profile={profile} mode={mode} block={block} frames={times.Count} seconds={seconds:F4} fps={times.Count/seconds:F2} meanMs={seconds*1000/times.Count:F3} p50Ms={Quant(.5):F3} p95Ms={Quant(.95):F3} p99Ms={Quant(.99):F3} cpuCores={cpu/seconds:F3} wsStart={wsStart} wsEnd={wsEnd} wsPeak={wsPeak} privateStart={pvStart} privateEnd={pvEnd} privatePeak={pvPeak} godotVideoMem={videoMem:F0} startMs={startMs} endMs={endMs}"));
            Shot($"profile{profile}-{mode}-{block}");
        }
        try
        {
            Check(_ctrl != null && !_ctrl.IsDirectorMode && _ctrl.IsMyTurn && !_ctrl.IsInMulligan,"ordinary battle not ready");
            Check(_ctrl.Board(0).Count==5 && _ctrl.Board(1).Count==5,"full battle fixture missing");
            DisplayServer.WindowSetVsyncMode(DisplayServer.VSyncMode.Disabled);
            Engine.MaxFps=0;
            await Warm(1.5);
            string stamp=StateStamp();
            GD.Print($"[battle-video-bench] window={GetWindow().Size} logical={Size} board=5/5 hand={_ctrl.Hand(0).Count}/{_ctrl.Hand(1).Count} vsync={DisplayServer.WindowGetVsyncMode()}");
            for (int profile=0;profile<4;profile++)
            {
                Check(_battleBackdrop.SelectForShot(profile),"theme unavailable");
                if (profile==0)
                {
                    await Sample(profile,false,1,stamp);await Sample(profile,true,2,stamp);
                    await Sample(profile,true,3,stamp);await Sample(profile,false,4,stamp);
                }
                else if (profile%2==1)
                {
                    await Sample(profile,true,1,stamp);await Sample(profile,false,2,stamp);
                }
                else
                {
                    await Sample(profile,false,1,stamp);await Sample(profile,true,2,stamp);
                }
            }
            // Prove the 16-second 0.5x stream actually loops once in the real board.
            Check(_battleBackdrop.SelectForShot(0),"gold theme unavailable");
            await SetMode(true);await Warm(.8);
            double previous=_battleBackdrop.VideoPosition;
            bool wrapped=false;
            var loopWatch=System.Diagnostics.Stopwatch.StartNew();
            while(loopWatch.Elapsed.TotalSeconds<20)
            {
                await Frame();double now=_battleBackdrop.VideoPosition;
                if(previous>14 && now<1)
                {
                    Check(_battleBackdrop.VideoReady,"battle loop lost decoder");
                    GD.Print(FormattableString.Invariant($"[battle-video-bench] loop {previous:F3}->{now:F3} ready=true"));
                    Shot("loop");wrapped=true;break;
                }
                previous=now;
            }
            Check(wrapped && StateStamp()==stamp,"loop or board integrity failed");
            GD.Print("[battle-video-bench] PASS 10 paired performance blocks, four themes, actual motion toggle, unchanged normal battle, 16-second loop");
            GetTree().Quit(0);
        }
        catch(Exception ex) { GD.PushError("[battle-video-bench] FAIL "+ex.Message); GetTree().Quit(3); }
    }

    internal void SetBattleBackdropForShot(int profile)
    {
        if (_battleBackdrop == null || (profile >= 0 && !_battleBackdrop.SelectForShot(profile)))
        {
            GD.PushError($"[battle-backdrop] unavailable profile {profile}");
            GetTree().Quit(3);
            return;
        }
        GD.Print($"[battle-backdrop] actual profile={_battleBackdrop.Profile} ({(profile < 0 ? "normal random selection" : "fixed visual test only")})");
    }

    public void ShowDropZoneForShot()
    {
        if (_field == null) return;
        var vp = GetEffectiveViewportSize();
        var lowerEdge = (BattlefieldCanvas.ArenaCenter.Y + AllyRowGap) * vp.Y / DesignH + BoardUnitWidget.UnitH * .5f;
        GD.Print($"[drop-zone-shot] boardBottom={lowerEdge:F1}, inputBoundary={PlayLineY:F1}, handTop={vp.Y - HandTrayBottomGap - 126f - 14f:F1}");
        _field.IsDraggingPlayCard = true;
        _field.QueueRedraw();
    }

    public void SpawnBoardDemo()
    {
        if (_ctrl?.State == null) return;
        // DevShot-only layout fixture: visibly populated evolution gauges on both seats.
        _ctrl.State.TurnNumber = 7;
        foreach (int pid in new[] { 0, 1 })
        {
            _ctrl.State.WriteCounter(pid, _ctrl.Schema.Counter("ep"), 2);
            if (_ctrl.State.Rules.SuperEvolutionEnabled)
                _ctrl.State.WriteCounter(pid, _ctrl.Schema.Counter("sep"), 2);
        }
        var ids = new[] { 10001120, 10001110, 10001130, 10002120, 10001120 };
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
        ResetBoardAnimations();
        Rebuild();
    }

    // Use the ordinary battle scene (not Director/preview controls).
    internal void RunNormalHandInputForShot()
    {
        if (_ctrl == null || _ctrl.IsDirectorMode) { GetTree().Quit(3); return; }
        if (_ctrl.IsInMulligan) _ctrl.ConfirmPlayerMulligan(Array.Empty<RuntimeEntity>());
        if (_ctrl.IsInMulligan || !_ctrl.IsMyTurn) { GetTree().Quit(3); return; }
        var st = _ctrl.State;
        st.TurnNumber = 7;
        st.WriteCounter(0, st.Schema.Counter("max_pp"), 10);
        st.WriteCounter(0, st.Schema.Counter("pp"), 7);
        RunHandInputProbe();
    }

    // DevShot-only real input probe: events travel through Godot's input and
    // GUI dispatch, rather than calling SetHandExpanded, BindHandCardClicks or TryPlayCard.
    private async void RunHandInputProbe()
    {
        void Check(bool ok, string why)
        {
            if (!ok) throw new InvalidOperationException(why);
        }
        async System.Threading.Tasks.Task Frames(int n)
        {
            for (int i = 0; i < n; i++) await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        }
        // ParseInputEvent uses window-local physical coordinates. Convert
        // from the actual control geometry so canvas_items DPI is respected.
        Vector2 ToWindow(Vector2 position) => GetViewport().GetFinalTransform() * position;
        void Move(Vector2 position, bool pressed = false)
        {
            position = ToWindow(position);
            Input.ParseInputEvent(new InputEventMouseMotion
            {
                Position = position, GlobalPosition = position,
                ButtonMask = pressed ? MouseButtonMask.Left : (MouseButtonMask)0
            });
            Input.FlushBufferedEvents();
        }
        void Button(Vector2 position, bool pressed)
        {
            position = ToWindow(position);
            Input.ParseInputEvent(new InputEventMouseButton
            {
                Position = position, GlobalPosition = position, ButtonIndex = MouseButton.Left,
                Pressed = pressed, ButtonMask = pressed ? MouseButtonMask.Left : (MouseButtonMask)0
            });
            Input.FlushBufferedEvents();
        }
        async System.Threading.Tasks.Task Click(Vector2 pos)
        {
            Move(pos); Button(pos, true); await Frames(1); Button(pos, false); await Frames(25);
        }
        try
        {
            var st = _ctrl.State;
            while (_ctrl.Hand(0).Count < 9)
                Check(st.SpawnCard(10001120, ZoneRef.Hand, 0) != null, "cannot spawn real follower");
            _lastEventIdx = st.EventLog.Count;
            ResetBoardAnimations(); Rebuild(); await Frames(25);
            Check(!_handExpanded && _handHitRects.Count == 9, "initial collapsed hand");
            var vp = GetEffectiveViewportSize();
            float idleWidth = _handRect.Size.X;
            GD.Print($"[hand-input] collapsed viewport={vp} window={GetWindow().Size} inputTransform={GetViewport().GetFinalTransform()} tray={_handRect} card={_handWidgets[0].Size}");
            var enemyFrame = _foeLeader.FrameInParent;
            var ownFrame = _allyLeader.FrameInParent;
            Check(enemyFrame.Size.IsEqualApprox(ownFrame.Size) && Mathf.IsEqualApprox(enemyFrame.Position.Y, vp.Y - ownFrame.End.Y), "leader frame parity");
            GD.Print($"[leader-frame-live] enemy={enemyFrame} own={ownFrame} viewport={vp} window={GetWindow().Size} rowCenters={FoeRowGap+AllyRowGap:F1} unitH={BoardUnitWidget.UnitH:F1}");
            SaveNormalHandShot("collapsed");

            await Click(_handWidgets[^1].GetGlobalRect().GetCenter());
            Check(_handExpanded && _handAnim > .99f, "mouse click did not expand");
            float expandedWidth = _handRect.Size.X;
            Check(expandedWidth >= idleWidth + 300f * vp.X / DesignW, "expanded tray still constrained");
            Check(Mathf.Abs(_handWidgets[0].Size.X - 146f) < 1f && Mathf.Abs(_handWidgets[0].Size.Y - 193f) < 1f, "expanded card size");
            GD.Print($"[hand-input] expanded via mouse viewport={vp} tray={_handRect} card={_handWidgets[0].Size} deltaWidth={expandedWidth-idleWidth:F1}");
            SaveNormalHandShot("expanded");

            await Click(new Vector2(250f * vp.X / DesignW, 360f * vp.Y / DesignH));
            Check(!_handExpanded && _handAnim < .01f, "blank mouse click did not collapse");
            GD.Print($"[hand-input] collapsed via blank click tray={_handRect}");
            await Click(_handWidgets[^1].GetGlobalRect().GetCenter());
            Check(_handExpanded && _handAnim > .99f, "second click did not re-expand");

            // The last follower is visibly on top of its covered neighbor.
            var last = _handWidgets[^1].GetGlobalRect();
            var previous = _handWidgets[^2].GetGlobalRect();
            var pick = last.Position + new Vector2(5f, last.Size.Y * .48f);
            if (vp.X <= 1500f) Check(previous.HasPoint(pick), "overlapping-card fixture invalid");
            var intended = _handHitRects[^1].Card;
            int board = _ctrl.Board(0).Count, old = st.EventLog.Count;
            Move(pick); Button(pick, true); await Frames(2);
            Check(_draggingPlay && _draggingCard?.EntityId == intended.EntityId, "mouse selected wrong top card");
            var drop = new Vector2(vp.X * .79f, PlayLineY - 50f);
            Move(drop, true); await Frames(8);
            Check(_dragFollow && _dragGhost != null, "mouse motion did not start real drag preview");
            Button(drop, false); await Frames(48);
            Check(!_draggingPlay && !_dragFollow && _ctrl.Board(0).Count == board + 1, "mouse release did not play follower");
            Check(st.EventLog.Skip(old).Any(e => e.Kind == CoreEvent.OnPlay && e.Subject?.EntityId == intended.EntityId), "wrong native OnPlay entity");
            GD.Print($"[hand-input] PASS mouse expand/collapse/re-expand/drag/drop actualCard={intended.EntityId} board={board}->{_ctrl.Board(0).Count}");
        }
        catch (Exception ex)
        {
            GD.PushError("[hand-input] FAIL " + ex.Message);
            GetTree().Quit(3);
        }
    }

    private void SaveNormalHandShot(string suffix)
    {
        var shot = OS.GetCmdlineUserArgs().FirstOrDefault(a => a.StartsWith("--shot="));
        if (shot == null) return;
        var path = shot.Substring(7);
        var result = GetViewport().GetTexture().GetImage().SavePng(System.IO.Path.Combine(
            System.IO.Path.GetDirectoryName(path) ?? "", System.IO.Path.GetFileNameWithoutExtension(path) + "-" + suffix + ".png"));
        if (result != Error.Ok) throw new InvalidOperationException("save hand-input evidence: " + result);
    }

    public void SetHandExpanded(bool v) { _handExpanded = v; RebuildHand(); }
    public BattleSessionController Controller => _ctrl;
}
