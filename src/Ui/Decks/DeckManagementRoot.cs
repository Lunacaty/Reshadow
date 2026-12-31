using System;
using System.Linq;
using Godot;
using ShadowverseFan.KernelV3.Packs;
using ShadowverseFan.KernelV3.Vm;
using ShadowverseFan.Ui.Bridge;
using ShadowverseFan.Ui.Theme;
using ShadowverseFan.Ui.Widgets;

namespace ShadowverseFan.Ui.Decks;

/// <summary>
/// 卡组管理根控制器：管理三大界面的切换。
///
/// 这是 .tscn 里唯一挂载的脚本 —— 其余节点全部在 C# 中程序化生成。
/// 手拖几十个节点会让锚点与引用在改分辨率时全线错乱，
/// 而程序化布局只需要调常量。
/// </summary>
public partial class DeckManagementRoot : Control
{
    private GameSessionStore _store;
    private Control _current;
    private AudioStreamPlayer _bgmPlayer;
    private Settings.GameSettings _settings;

    public override void _Ready()
    {
        SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        // 代码启动兜底：主视口在非 GLES3 渲染器下显式开启 4x MSAA + LinearWithMipmaps，根 Control 启用各向异性过滤并向全树继承
        var vp = GetViewport();
        if (RenderingServer.GetCurrentRenderingMethod() != "gl_compatibility")
            vp.Msaa2D = Viewport.Msaa.Msaa4X;
        vp.CanvasItemDefaultTextureFilter = Viewport.DefaultCanvasItemTextureFilter.LinearWithMipmaps;
        TextureFilter = TextureFilterEnum.LinearWithMipmapsAnisotropic;

        var userArgs = OS.GetCmdlineUserArgs();
        bool isFixedShot = Array.Exists(userArgs,
            a => a.Contains("shot", StringComparison.OrdinalIgnoreCase)
              || a.Contains("resize", StringComparison.OrdinalIgnoreCase)
              || a.Contains("evolve-preview", StringComparison.OrdinalIgnoreCase)
              || a.Contains("gen-leader-thumbs", StringComparison.OrdinalIgnoreCase));

        // 正常桌面启动时，若仍为默认 1280×720 小窗且屏幕 >= 1080p，自动升级为高清窗口并居中
        if (!isFixedShot && DisplayServer.GetName() != "headless")
        {
            var curWin = DisplayServer.WindowGetSize();
            int scr = DisplayServer.WindowGetCurrentScreen();
            var scrSize = DisplayServer.ScreenGetSize(scr);
            if (curWin.X <= 1280 && curWin.Y <= 720 && scrSize.X >= 1920 && scrSize.Y >= 1080)
            {
                var usable = DisplayServer.ScreenGetUsableRect(scr);
                var wanted = (scrSize.X >= 2560 && scrSize.Y >= 1440)
                    ? new Vector2I(1920, 1080)
                    : new Vector2I(1600, 900);
                var target = new Vector2I(
                    Mathf.Min(wanted.X, Mathf.Max(1280, usable.Size.X - 24)),
                    Mathf.Min(wanted.Y, Mathf.Max(720, usable.Size.Y - 48)));
                DisplayServer.WindowSetSize(target);
                DisplayServer.WindowSetPosition(usable.Position + (usable.Size - target) / 2);
            }
        }

        // 正常游玩开启 VSync + 60fps 上限，为录屏编码器（OBS/QQ/NVENC）留足 GPU 队列余量，避免高刷屏空跑占满 OpenGL 管线
        bool isBench = Array.Exists(userArgs,
            a => a.Contains("bench", StringComparison.OrdinalIgnoreCase)
              || a.Contains("trace", StringComparison.OrdinalIgnoreCase));
        // 加载并应用持久化游戏设置（音量、全屏、VSync、帧率上限）
        _settings = Settings.GameSettings.Load();
        if (!isBench && !isFixedShot)
            _settings.ApplyDisplay(allowWindowMode: true);
        else if (!isBench)
        {
            DisplayServer.WindowSetVsyncMode(DisplayServer.VSyncMode.Enabled);
            Engine.MaxFps = 60;
        }

        // 189 号文档 问题 3：全游戏 Label 自动渐变。
        // 在应用根节点装一次，覆盖所有界面（含以后新增的），
        // 不必去 55 个 UI 文件里逐个改 new Label。
        SvWbTheme.InstallGlobalLabelGradientHook(GetTree());

        // 非战斗页面共用石庭背景。
        var bg = new AstralBackgroundCanvas();
        AddChild(bg);

        _store = new GameSessionStore();
        try
        {
            _store.Initialize();
            Battle.BattleFxProfiles.WarmDiyProfiles();
            Live2D.LeaderPortraitRegistry.PrewarmCatalogsAsync();
        }
        catch (Exception ex)
        {
            ShowFatal(ex.Message);
            return;
        }

        ShowMainMenu();
        if (!isFixedShot && DisplayServer.GetName() != "headless")
            StartBgm();
    }

    /// <summary>外部热加载循环爵士 BGM（music/midnight_parlor.ogg）。</summary>
    private void StartBgm()
    {
        try
        {
            string exeDir = System.IO.Path.GetDirectoryName(OS.GetExecutablePath()) ?? "";
            string resDir = ProjectSettings.GlobalizePath("res://");
            string[] candidates =
            {
                System.IO.Path.Combine(exeDir, "music", "midnight_parlor.ogg"),
                System.IO.Path.Combine(resDir, "music", "midnight_parlor.ogg"),
                System.IO.Path.Combine(resDir, "build", "music", "midnight_parlor.ogg"),
            };
            string found = Array.Find(candidates, System.IO.File.Exists);
            if (string.IsNullOrEmpty(found)) return;

            var stream = AudioStreamOggVorbis.LoadFromFile(found);
            if (stream == null) return;
            stream.Loop = true;

            _bgmPlayer = new AudioStreamPlayer
            {
                Name = "GlobalBgmPlayer",
                Stream = stream,
                VolumeDb = -10f,
                ProcessMode = ProcessModeEnum.Always,
            };
            AddChild(_bgmPlayer);
            _settings?.ApplyAudio(_bgmPlayer);
            if (!_bgmPlayer.StreamPaused && !_bgmPlayer.Playing)
                _bgmPlayer.Play();
        }
        catch (Exception ex)
        {
            GD.PushWarning($"[BGM] load failed: {ex.Message}");
        }
    }

    /// <summary>
    /// 主界面。
    ///
    /// 它是所有流程的中庭：牌组一览、DIY 工坊、卡包管理、开战都从这里进，
    /// 各自的「← 返回」也回到这里 —— 而不是像早先那样一进来就
    /// 直接把牌组一览铺在启动画面上。
    /// </summary>
    private void ShowMainMenu()
    {
        var menu = new MainMenuView();
        Swap(menu);
        menu.Boot(_store);

        menu.OnStartBattle    += () => ShowBattleSelect();
        menu.OnLanBattle      += ShowLanLobby;
        menu.OnReplayCenter   += ShowReplayCenter;
        menu.OnDirectorStudio += ShowDirectorSelect;
        // 本机双开第二实例：直接开大厅并自动 127.0.0.1 加入，绕开 VPN fake-ip 广播。
        menu.OnAutoJoinLocal  += poolId =>
        {
            var lobby = OpenLanLobby();
            lobby.AutoJoinLocal(poolId);
        };
        menu.OnDeckManagement += ShowDeckList;
        menu.OnDiyWorkshop    += ShowDiyWorkshop;
        menu.OnPackManager    += ShowPackManager;
        menu.OnCardGallery    += ShowCardGallery;
        menu.OnSettings       += ShowSettings;
        menu.OnQuit           += () => GetTree().Quit();
    }

    private void ShowSettings()
    {
        _settings ??= Settings.GameSettings.Load();
        var modal = new Settings.SettingsModal();
        AddChild(modal);
        modal.Boot(_settings, () =>
        {
            _settings.ApplyAudio(_bgmPlayer);
            _settings.ApplyDisplay(allowWindowMode: true);
        });
    }

    /// <summary>局域网 / Radmin 联机大厅：建房或加入房间，成功后进独立房间场景。</summary>
    private void ShowLanLobby() => OpenLanLobby();

    /// <summary>创建并接线大厅；返回大厅实例，供 --join-local 自动加入复用。</summary>
    private Net.LanLobbyModal OpenLanLobby()
    {
        var lobby = new Net.LanLobbyModal();
        AddChild(lobby);
        lobby.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        lobby.Boot(_store);

        lobby.OnCancelled += () => lobby.QueueFree();

        // 加入成功 = 客机已连入房间，绝不在这里建对局/Attach。
        lobby.OnJoinRoom += info =>
        {
            // 加入动作已完成，大厅是覆盖层（不在 _current 里），必须显式关掉，
            // 否则它会盖在房间界面上。_ExitTree 会再停一次发现服务，幂等。
            lobby.QueueFree();
            var deck = lobby.PendingJoinDeck
                       ?? _store.SavedDecks.FirstOrDefault(d => d.PoolId == info.PoolId);
            if (deck == null) return;

            var client = new Net.RemoteBattleClient();
            _remoteClient = client;
            client.MyDeck = deck;
            // 握手带上卡池指纹与我方牌组，供权威端校验（铁律一）。
            client.PoolHash = ShadowverseFan.KernelV3.Net.PoolIntegrityHasher
                .ComputePoolHash(_store.GetPoolView(deck.PoolId));

            var room = new Net.LanRoomView();
            Swap(room);
            room.BootGuestRoom(_store, info.PoolId, deck, client);
            room.OnLeaveRoom += LeaveLanRoom;
            room.OnStartMatchRequested += first => StartNetworkBattle(first, isHost: false);
            // 连接发起后服务端回 ACK + 首包 ROOM，房间界面据此刷新。
            _ = client.ConnectAsync(info.Ip, info.Port, 1);
        };

        // 建房成功 = 房主起监听并**立刻**进入房间界面，大厅生命周期结束，广播由房间接管（176 号文档 二.3）。
        lobby.OnHostRoom += (poolId, deck) =>
        {
            lobby.QueueFree();
            _hostingPoolId = poolId;
            _hostingDeck = deck;

            var host = new ShadowverseFan.KernelV3.Net.AuthoritativeMatchHost();
            _authoritativeHost = host;
            var poolView = _store.GetPoolView(poolId);
            host.BeginHosting(poolView, deck);

            var room = new Net.LanRoomView();
            Swap(room);
            room.BootHostRoom(_store, poolId, deck, host);
            room.OnLeaveRoom += LeaveLanRoom;
            room.OnStartMatchRequested += first => StartNetworkBattle(first, isHost: true);
        };
        return lobby;
    }

    private Net.RemoteBattleClient _remoteClient;
    private ShadowverseFan.KernelV3.Net.AuthoritativeMatchHost _authoritativeHost;
    private string _hostingPoolId;
    private ShadowverseFan.KernelV3.Packs.ConstructedDeck _hostingDeck;

    /// <summary>
    /// 只有 START 到达才建对局。房主用 BeginHosting 期间登记的最新牌组，
    /// 客机用自己最新提交的 MyDeck；resolvedFirstPlayer 两端来自同一条 START 消息。
    /// </summary>
    private void StartNetworkBattle(int firstPlayer, bool isHost)
    {
        var view = new Battle.BattleScreenRoot();
        Swap(view);
        view.OnExitToDecks += () =>
        {
            _authoritativeHost?.Dispose();
            _authoritativeHost = null;
            _remoteClient?.Dispose();
            _remoteClient = null;
            ShowMainMenu();
        };

        if (isHost)
        {
            var hostDeck = _authoritativeHost?.HostDeck ?? _hostingDeck;
            var clientDeck = _authoritativeHost?.ClientDeck;
            var room = _authoritativeHost?.RoomState;
            // 房主即权威端 player0，firstPlayer 直接用服务端编号；
            // BootHost 结束后才 Attach(state, runner) 推首份快照。
            view.BootHost(_store, hostDeck, clientDeck ?? hostDeck, _authoritativeHost, firstPlayer,
                room?.HostLeaderId, room?.GuestLeaderId);
        }
        else
        {
            var deck = _remoteClient?.MyDeck ?? _hostingDeck;
            var room = _remoteClient?.LatestRoomState;
            // 客机本地 UI 以 0=我方 / 1=敌方：服务端 1（客机先手）= 本地 0，
            // 服务端 0（房主先手）= 本地 1。换算后后手补偿才落在正确一侧。
            int localFirst = firstPlayer == 1 ? 0 : 1;
            // 客机视角：0 = 客机自己 (GuestLeaderId)，1 = 房主对手 (HostLeaderId)
            view.BootRemote(_store, deck, deck, _remoteClient, localFirst,
                room?.GuestLeaderId, room?.HostLeaderId);
        }
    }

    /// <summary>离开房间：关掉连接/监听，回主菜单。</summary>
    private void LeaveLanRoom()
    {
        _authoritativeHost?.Dispose();
        _authoritativeHost = null;
        _remoteClient?.Dispose();
        _remoteClient = null;
        _hostingDeck = null;
        ShowMainMenu();
    }

    /// <summary>对局回放与接管中心。</summary>
    private void ShowReplayCenter()
    {
        var view = new Decks.ReplayListView();
        Swap(view);
        view.Boot(_store);
        view.OnBack += ShowMainMenu;
        view.OnOpenReplay += replay => StartReplayBattle(replay);
    }

    private void StartReplayBattle(ShadowverseFan.KernelV3.Battle.BattleReplayFile replay)
    {
        var view = new Battle.BattleScreenRoot();
        Swap(view);
        try
        {
            view.BootReplay(_store, replay);
            view.OnExitToDecks += ShowReplayCenter;
        }
        catch (Exception ex)
        {
            GD.PrintErr("[Replay] 启动回放失败：" + ex);
            ShowReplayCenter();
        }
    }

    /// <summary>卡片一览 / 图鉴：浏览全量卡池并切换原画⇄异画。</summary>
    private void ShowCardGallery()
    {
        var view = new Decks.CardGalleryView();
        Swap(view);
        view.Boot(_store);
        view.OnBack += ShowMainMenu;
    }

    /// <summary>对战选择窗：先卡池、再双方牌组，然后直接开局。</summary>
    private void ShowBattleSelect(ConstructedDeck presetMine = null)
    {
        var dlg = new BattleSelectDialog();
        AddChild(dlg);
        dlg.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        dlg.Boot(_store, presetMine);

        dlg.OnCancelled += () => dlg.QueueFree();
        dlg.OnStart += (my, foe, firstPlayer, aiMode) =>
        {
            string myLeader = dlg.SelectedMyLeaderId;
            string foeLeader = dlg.SelectedFoeLeaderId;
            dlg.QueueFree();
            StartBattle(my, foe, firstPlayer, aiMode, myLeader, foeLeader);
        };
    }

    private void ShowDirectorSelect()
    {
        var dlg = new BattleSelectDialog();
        AddChild(dlg);
        dlg.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        dlg.Boot(_store, null);

        dlg.OnCancelled += () => dlg.QueueFree();
        dlg.OnStart += (my, foe, firstPlayer, _) =>
        {
            string myLeader = dlg.SelectedMyLeaderId;
            string foeLeader = dlg.SelectedFoeLeaderId;
            dlg.QueueFree();
            var view = new Battle.BattleScreenRoot();
            Swap(view);
            view.BootDirector(_store, my, foe, firstPlayer, myLeader, foeLeader);
            view.OnExitToDecks += ShowMainMenu;
        };
    }

    private void StartBattle(ConstructedDeck my, ConstructedDeck foe, int firstPlayer = 0,
                             OpponentAiMode aiMode = OpponentAiMode.V10PureNeural,
                             string myLeaderOverride = null, string foeLeaderOverride = null)
    {
        var view = new Battle.BattleScreenRoot();
        Swap(view);
        view.Boot(_store, my, foe, firstPlayer, aiMode, myLeaderOverride, foeLeaderOverride);
        view.OnExitToDecks += ShowMainMenu;
    }

    private void Swap(Control next)
    {
        if (_current != null)
        {
            _current.QueueFree();
            _current = null;
        }
        _current = next;
        AddChild(next);

        // 必须显式铺满父容器。
        // Control 节点 AddChild 后默认是 0x0 —— 只有 _Ready 里自己调
        // SetAnchorsPreset 才有效，而那时父容器尺寸可能还没定。
        // 这里由父级统一设置，子视图就不必各自处理。
        // FullRect 只设锚点，offset 仍是 0 —— 宽高会保持 0。
        // 必须用 AndOffsets 版本才会真正铺满。
        next.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
    }

    private void ShowDeckList()
    {
        var view = new DeckListView(_store);
        view.OnExitToMainMenu += ShowMainMenu;
        view.OnCreateDeck += ShowWizard;
        view.OnEditDeck += d => ShowBuilder(d);
        view.OnBattleDeck += d => ShowBattle(d);
        view.OnOpenDiyWorkshop += ShowDiyWorkshop;
        view.OnOpenPackManager += ShowPackManager;
        Swap(view);
    }

    private void ShowBattle(ConstructedDeck deck)
    {
        // 从牌组列表「直接开打」也走同一个选择窗：先后手是开局必须能选的，
        // 不能因为入口不同就写死我方先手。这里预选好这副牌组，只需补对手与先后手。
        ShowBattleSelect(deck);
    }

    private void ShowDiyWorkshop()
    {
        if (_store == null) return;
        var view = new ShadowverseFan.Ui.Diy.DiyWorkshopView();
        view.OnBackToDecks += ShowDeckList;
        Swap(view);
        view.Boot(_store);
    }

    private void ShowPackManager()
    {
        if (_store == null) return;
        var view = new ShadowverseFan.Ui.Diy.PackAndPoolManagerView();
        view.OnBackToDecks += ShowDeckList;
        // 「编辑此卡」直接跳进 DIY 工坊并装载该卡。
        view.OnEditCardInWorkshop += (def, packId) =>
        {
            var ws = new ShadowverseFan.Ui.Diy.DiyWorkshopView();
            Swap(ws);
            ws.BootForCard(_store, def);
        };
        Swap(view);
        view.Boot(_store);
    }

    private void ShowWizard()
    {
        var modal = new CreateDeckWizardModal(_store);
        modal.OnCreated += deck =>
        {
            _store.SaveDeck(deck);
            ShowBuilder(deck);
        };
        modal.OnCancelled += () => { };
        AddChild(modal);

        // 模态层必须自己铺满：Control 的子节点 AddChild 后默认 0x0，
        // 而模态内部靠 SetAnchorsPreset(FullRect) 定位遮罩 ——
        // 父级是 0x0 时遮罩与居中面板全部不可见。
        modal.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
    }

    private void ShowBuilder(ConstructedDeck deck)
    {
        var view = new DeckBuilderView(_store, deck);
        view.OnSaveAndBack += _ => ShowDeckList();
        Swap(view);
    }

    /// <summary>开发期入口：稀有度对照页（截图用）。</summary>
    public void OpenRaritySheetForShot() => ShowRaritySheet();

    /// <summary>
    /// 稀有度对照：铜/银/金/虹 各抽两张并排，用来肉眼校验卡框配色。
    /// </summary>
    private void ShowRaritySheet()
    {
        var view = new Control();
        Swap(view);

        var bg = new Widgets.AstralBackgroundCanvas();
        view.AddChild(bg);

        var title = new Label { Text = "稀有度卡框对照 · 铜 / 银 / 金 / 虹" };
        view.AddChild(title);
        title.SetAnchorsPreset(LayoutPreset.TopLeft);
        title.Position = new Vector2(40, 24);
        title.AddThemeFontSizeOverride("font_size", 24);
        title.AddThemeColorOverride("font_color", new Color("FEF08A"));

        var pool = _store.GetPoolView("二代");
        string[] names = { "青铜", "白银", "黄金", "虹彩" };
        Color[] hues = { new("B07A4A"), new("C8D0DC"), new("E6B23C"), new("C77DFF") };

        const float CW = 122f, CH = 148f, GAP = 18f;

        for (int r = 1; r <= 4; r++)
        {
            float y = 62 + (r - 1) * (CH + 16f);

            var lbl = new Label { Text = names[r - 1] };
            view.AddChild(lbl);
            lbl.SetAnchorsPreset(LayoutPreset.TopLeft);
            lbl.Position = new Vector2(36, y + CH * 0.5f - 14);
            lbl.Size = new Vector2(56, 0);
            lbl.AddThemeFontSizeOverride("font_size", 17);
            lbl.AddThemeColorOverride("font_color", hues[r - 1]);

            var picks = pool.EnumerateCollectibleCards()
                .Where(c => c.Rarity == r).OrderBy(c => c.CardId).Take(4).ToList();

            for (int i = 0; i < picks.Count; i++)
            {
                var def = picks[i];
                var w = new Widgets.CardVisualWidget();
                view.AddChild(w);
                w.Setup(def, _store.CardPrinter, 1, 3);
                w.SetCardSize(CW, CH);
                w.Position = new Vector2(110 + i * (CW + GAP), y);
            }
        }
    }

    /// <summary>开发期入口：牌组一览（截图用）。</summary>
    public void OpenDeckListForShot() => ShowDeckList();
    public void OpenCardGalleryForShot(bool altOnly = false, bool altDetail = false, bool evolved = false)
    {
        ShowCardGallery();
        if (altOnly && _current is CardGalleryView gallery) gallery.ShowAltOnlyForShot(altDetail, evolved);
    }

    public void OpenGalleryReturnForShot(bool altOnly = false, bool firstPage = false)
    {
        ShowCardGallery();
        if (_current is CardGalleryView gallery) gallery.RunGalleryReturnForShot(altOnly, firstPage);
    }

    public void OpenDeckOverviewForShot()
    {
        ShowDeckList();
        if (_current is DeckListView deckList) deckList.OpenDeckOverviewForShot();
    }

    /// <summary>开发期入口：主界面（截图用）。</summary>
    public void OpenMainMenuForShot() => ShowMainMenu();

    public void RunMenuVideoForShot() { if (_current is MainMenuView menu) menu.RunMenuVideoForShot(); }

    public void OpenMainMenuSceneForShot(int scene)
    {
        ShowMainMenu();
        if (_current is MainMenuView menu) menu.SelectSceneForShot(scene);
    }

    public void OpenVfxForShot(string mode)
    {
        if (mode.StartsWith("atlas:", StringComparison.Ordinal))
        {
            var atlas = new Battle.VfxAtlasPreview();
            Swap(atlas);
            atlas.Setup(mode);
            return;
        }
        var fixturePool = (mode.StartsWith("gate-one:", StringComparison.Ordinal) || mode.StartsWith("high-entry-one:",StringComparison.Ordinal) || mode=="legacy-special-win-one") ? "一代" : "二代";
        var deck = _store?.SavedDecks.FirstOrDefault(d => d.PoolId == fixturePool
            && DeckRuleResolver.ResolveAndValidate(d, _store.GetPoolView(d.PoolId)).IsValid);
        if (deck == null) { GD.Print("[vfx-shot] MISSING legal deck for " + fixturePool); GetTree().Quit(3); return; }
        var battle = new Battle.BattleScreenRoot();
        Swap(battle);
        if (mode == "hand-input")
        {
            battle.Boot(_store, deck, deck);
            battle.RunNormalHandInputForShot();
            return;
        }
        if(mode is "frame-trace-art" or "board-art-raster" or "art-path-proof" or "circle-art-proof" or "art-deferred-proof" or "crest-warm-proof" or "art-urgent-proof" or "board-clip-proof")
        {
            battle.Boot(_store,deck,deck,firstPlayer:0,aiMode:OpponentAiMode.BuiltInLegacy);
            if(battle.Controller.IsInMulligan)battle.Controller.ConfirmPlayerMulligan(Array.Empty<RuntimeEntity>());
            if(mode=="board-art-raster")battle.RunBoardRasterProofForShot();
            else if(mode=="art-path-proof")battle.RunArtPathProofForShot();
            else if(mode=="circle-art-proof")battle.RunCircleArtProofForShot();
            else if(mode=="art-deferred-proof")battle.RunArtDeferredProofForShot();
            else if(mode=="crest-warm-proof")battle.RunCrestWarmProofForShot();
            else if(mode=="art-urgent-proof")battle.RunUrgentEvolvedArtProofForShot();
            else if(mode=="board-clip-proof")battle.RunBoardClipPrefetchProofForShot();
            else battle.RunArtPrefetchProofForShot();
            return;
        }
        if(mode is "frame-trace-idle" or "frame-trace-active")
        {
            bool active=mode=="frame-trace-active";
            battle.Boot(_store,deck,deck,firstPlayer:0,aiMode:active?OpponentAiMode.V10PureNeural:OpponentAiMode.BuiltInLegacy);
            if(battle.Controller.IsInMulligan)battle.Controller.ConfirmPlayerMulligan(Array.Empty<RuntimeEntity>());
            if(!active)battle.SpawnBoardDemo();
            battle.RunFrameTraceForShot(active);
            return;
        }
        if (mode == "battle-video-bench")
        {
            battle.Boot(_store, deck, deck, firstPlayer: 0, aiMode: OpponentAiMode.BuiltInLegacy);
            if (battle.Controller.IsInMulligan) battle.Controller.ConfirmPlayerMulligan(Array.Empty<RuntimeEntity>());
            battle.SpawnBoardDemo();
            battle.RunBattleVideoBenchmarkForShot();
            return;
        }
        int backdrop = -1;
        if (mode == "battle-bg:random" || (mode.StartsWith("battle-bg:", StringComparison.Ordinal)
            && int.TryParse(mode.Substring(10), out backdrop)))
        {
            battle.Boot(_store, deck, deck);
            if (battle.Controller.IsInMulligan) battle.Controller.ConfirmPlayerMulligan(Array.Empty<RuntimeEntity>());
            battle.SetBattleBackdropForShot(backdrop);
            battle.SpawnBoardDemo();
            return;
        }
        battle.BootDirector(_store, deck, deck);
        battle.RunVfxForShot(mode);
    }

    public void OpenFaithForShot(string mode)
    {
        // Use a real existing valid Enhance deck, read only; no deck or replay save.
        var deck = _store?.SavedDecks.FirstOrDefault(d => d.Cards.Any(x => x.cardId == 10624120));
        if (deck == null) { GD.Print("[faith-shot] MISSING valid deck containing 10624120"); GetTree().Quit(3); return; }
        var battle = new Battle.BattleScreenRoot();
        Swap(battle);
        battle.BootDirector(_store, deck, deck);
        battle.RunFaithForShot(mode);
    }

    public void OpenBattleOverlayForShot(string mode)
    {
        OpenBattleForShot(false);
        if (_current is not Battle.BattleScreenRoot b) return;
        if (mode == "log") b.OpenInfoModalForShot();
        else if (mode is "result" or "defeat") b.OpenResultPreviewForShot(mode == "result");
    }

    /// <summary>开发期入口：对战选择窗（截图用）。</summary>
    public void OpenBattleSelectForShot()
    {
        ShowMainMenu();
        ShowBattleSelect();
    }

    /// <summary>开发期入口：直接打开第一副牌组的构筑台（截图用）。</summary>
    public void OpenFirstDeckForShot()
    {
        if (_store == null) return;
        // 挑一副有卡的，没有就现造一副
        var deck = _store.SavedDecks.OrderByDescending(d => d.Cards.Count).FirstOrDefault()
                   ?? _store.CreateDeck("二代", "皇家护卫", "截图牌组");
        ShowBuilder(deck);
    }

    /// <summary>开发期入口：直接弹创建向导（截图用）。</summary>
    public void OpenWizardForShot()
    {
        if (_store == null) return;
        ShowDeckList();
        ShowWizard();
    }

    /// <summary>开发期入口：进构筑台并让浮窗显示第一张卡的效果（截图用）。</summary>
    public void OpenHoverForShot()
    {
        if (_store == null) return;
        var deck = _store.SavedDecks.OrderByDescending(d => d.Cards.Count).FirstOrDefault()
                   ?? _store.CreateDeck("二代", "皇家护卫", "截图牌组");
        var view = new DeckBuilderView(_store, deck);
        view.OnSaveAndBack += _ => ShowDeckList();
        Swap(view);
        CallDeferred(nameof(ForceHover));
    }

    private void ForceHover()
    {
        if (_current is DeckBuilderView bv) bv.ShowFirstTooltipForShot();
    }

    /// <summary>开发期入口：直接进战斗桌面（截图用）。</summary>
    public void OpenBattleForShot(bool expanded, bool badges = false, bool mulligan = false, bool board = false)
    {
        if (_store == null) return;
        var deck = _store.SavedDecks.FirstOrDefault(d => DeckRuleResolver.ResolveAndValidate(d, _store.GetPoolView(d.PoolId)).IsValid);
        if (deck == null) { GD.Print("[board-shot] MISSING valid saved deck"); GetTree().Quit(3); return; }

        var args = OS.GetCmdlineUserArgs();
        string l0 = Array.Find(args, a => a.StartsWith("--leader0=", StringComparison.Ordinal))?.Substring(10);
        string l1 = Array.Find(args, a => a.StartsWith("--leader1=", StringComparison.Ordinal))?.Substring(10);
        bool director = Array.Exists(args, a => a == "--director");

        var view = new Battle.BattleScreenRoot();
        Swap(view);
        if (director)
            view.BootDirector(_store, deck, deck, 0, l0, l1);
        else
            view.Boot(_store, deck, deck, 0, OpponentAiMode.V10PureNeural, l0, l1);

        // 截图分流：--mulligan 停在换牌画面，
        // 其余模式（--battle / --battle-expanded / --battle-badges）跳过换牌直接进交战画面。
        // 否则 Boot 默认停在 Mulligan，后几种截到的永远是换牌界面。
        // board 模式也必须跳过换牌：否则截图里只有换牌遮罩，
        // 战场上的随从全被压在后面看不见。
        if (!mulligan)
        {
            if (view.Controller != null && view.Controller.IsInMulligan)
            {
                view.Controller.ConfirmPlayerMulligan(Array.Empty<RuntimeEntity>());
                view.Rebuild();
            }
        }

        if (expanded) view.SetHandExpanded(true);
        if (badges) view.SpawnBadgeDemo();

        // board 模式：确认换牌之后再放随从。
        // 反过来的话，SpawnBoardDemo 里的 Rebuild() 会先跑一遍，
        // 而那时仍是 Mulligan 阶段，换牌遮罩被重新建出来盖住战场。
        if (board)
        {
            GD.Print("[board] before confirm: mulligan=" + (view.Controller?.IsInMulligan));
            if (view.Controller != null && view.Controller.IsInMulligan)
                view.Controller.ConfirmPlayerMulligan(Array.Empty<RuntimeEntity>());
            GD.Print("[board] after confirm: mulligan=" + (view.Controller?.IsInMulligan)
                     + " phase=" + view.Controller?.Runner.Phase);
            view.SpawnBoardDemo();
            if (director && Array.Exists(args, a => a == "--leader-native-evolve" || a == "--leader-native-super"))
            {
                view.NativeLeaderEvolveForShot(Array.Exists(args, a => a == "--leader-native-super"),
                    Array.Exists(args, a => a == "--leader-native-foe"),
                    Array.Exists(args, a => a == "--leader-shot-clean"));
                return;
            }
        }
        // Confirming a director mulligan can change the viewing seat.
        int viewer = view.Controller?.MyPlayerId ?? 0;
        if (Array.Exists(args, a => a == "--evolve-preview"))
            view.PreviewLeaderEvolveForShot(viewer, 1.0f);
        else if (Array.Exists(args, a => a == "--evolve-preview-enemy"))
            view.PreviewLeaderEvolveForShot(1 - viewer, 1.0f);
        else if (Array.Exists(args, a => a == "--evolve-slam-preview"))
            view.PreviewEvolveSlamForShot(isSuper: false);
        else if (Array.Exists(args, a => a == "--super-evolve-slam-preview"))
            view.PreviewEvolveSlamForShot(isSuper: true);
        else if (Array.Exists(args, a => a == "--evolve-frame-showcase"))
            view.PreviewEvolveFrameShowcaseForShot();
    }

    /// <summary>开发期入口：在战斗界面制造一次伤害（截图用）。</summary>
    public bool HideLeadersForOutlineProbe()
        => _current is Battle.BattleScreenRoot b && b.HideLeadersForOutlineProbe();

    public void ShowDropZoneForShot()
    {
        if (_current is Battle.BattleScreenRoot b) b.ShowDropZoneForShot();
    }

    public void PlayDamageDemoForShot()
    {
        if (_current is Battle.BattleScreenRoot b) b.PlayDamageDemo();
    }

    /// <summary>开发期入口：直接打开 DIY 造卡工坊（截图用）。</summary>
    public void OpenDiyForShot() => ShowDiyWorkshop();
    public void OpenDiyVfxForShot(string mode)
    {
        ShowDiyWorkshop();
        if(_current is Diy.DiyWorkshopView workshop)workshop.RunDiyVfxForShot(mode);
    }

    /// <summary>开发期入口：直接打开卡包/卡池管理（截图用）。</summary>
    public void OpenPackMgrForShot() => ShowPackManager();

    private void ShowFatal(string msg)
    {
        var lbl = new Label
        {
            Text = "加载失败：" + msg,
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
        };
        lbl.AddThemeColorOverride("font_color", SvWbTheme.StatusDanger);
        lbl.SetAnchorsPreset(LayoutPreset.Center);
        AddChild(lbl);
    }
}
