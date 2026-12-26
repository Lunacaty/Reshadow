using Godot;

namespace ShadowverseFan.Ui;

/// <summary>
/// 开发期截图辅助：延迟若干帧后把当前视口存成 PNG 并退出。
///
/// 只在命令行带 --shot=&lt;path&gt; 时生效，正常运行完全不受影响。
/// 存在的理由：这个仓库没有 Godot 编辑器的手动截图流程，
/// 而「UI 到底长什么样」必须眼见为实，不能只靠编译通过。
/// </summary>
public partial class DevShot : Node
{
    private string _path;
    private int _frames;
    private bool _openBuilder;
    private bool _openWizard;
    private bool _openHover;
    private bool _openBattle;
    private bool _battleExpanded;
    private bool _battleBadges;
    private bool _battleMulligan;
    private bool _openDiy;
    private bool _openPackMgr;
    private bool _openMenu;
    private bool _openBattleSelect;
    private bool _openDeckList;
    private bool _openRarity;
    private bool _battleBoard;
    private bool _boardDropZone;
    private bool _leaderOutlineProbe;
    private bool _leaderBackgroundPass;
    private Vector2I _resize;
    private bool _demoDamage;
    private string _flowShot;
    private string _vfxShot;
    private bool _genLeaderThumbs;
    private bool _skipExistingThumbs;
    private bool _openLeaderPicker;

    public override void _Ready()
    {
        foreach (var a in OS.GetCmdlineUserArgs())
        {
            if (a.StartsWith("--shot=")) _path = a.Substring(7);
            if (a.StartsWith("--flow-shot=")) _flowShot = a.Substring(12);
            if (a.StartsWith("--vfx-shot=")) _vfxShot = a.Substring(11);
            if (a.StartsWith("--frames=")) int.TryParse(a.Substring(9), out _frames);
            if (a == "--builder") _openBuilder = true;
            if (a == "--wizard") _openWizard = true;
            if (a == "--hover") _openHover = true;
            if (a == "--battle") _openBattle = true;
            if (a == "--battle-expanded") { _openBattle = true; _battleExpanded = true; }
            if (a == "--battle-badges") { _openBattle = true; _battleBadges = true; }
            if (a == "--mulligan") { _openBattle = true; _battleMulligan = true; }
            if (a == "--diy") _openDiy = true;
            if (a == "--packmgr") _openPackMgr = true;
            if (a == "--menu") _openMenu = true;
            if (a == "--battle-select") _openBattleSelect = true;
            if (a == "--decklist") _openDeckList = true;
            if (a == "--rarity") _openRarity = true;
            if (a == "--board") { _openBattle = true; _battleBoard = true; }
            if (a == "--board-drop-zone") { _openBattle = true; _battleBoard = true; _boardDropZone = true; }
            if (a == "--leader-outline-probe") { _openBattle = true; _battleBoard = true; _leaderOutlineProbe = true; }
            if (a == "--demo-damage") _demoDamage = true;
            if (a == "--gen-leader-thumbs") _genLeaderThumbs = true;
            if (a == "--skip-existing") _skipExistingThumbs = true;
            if (a == "--leader-picker") _openLeaderPicker = true;
            if (a.StartsWith("--resize="))
            {
                var parts = a.Substring(9).Split('x');
                if (parts.Length == 2) _resize = new Vector2I(
                    int.TryParse(parts[0], out var rw) ? rw : 1280,
                    int.TryParse(parts[1], out var rh) ? rh : 720);
            }
        }

        // 必须在解析完 --resize= 之后再应用窗口尺寸。
        // 早先这段写在参数解析之前，_resize 还是零值 —— --resize 永远不生效。
        if (_resize.X > 0 && _resize.Y > 0)
        {
            // stretch 模式是 canvas_items + expand，
            // 视口会自动跟着窗口走，布局的 Resized 回调随即触发。
            GetWindow().Size = _resize;
        }
        if (_frames <= 0) _frames = 30;
        SetProcess(true);

        // Explicit additional proof modes only in a screenshot invocation. The
        // normal game never sees their test-only scene or overlay entry points.
        if (_genLeaderThumbs)
        {
            CallDeferred(nameof(RunLeaderThumbGenerator));
            return;
        }
        if (_openLeaderPicker)
            CallDeferred(nameof(OpenLeaderPicker));
        else if (!string.IsNullOrEmpty(_path) && !string.IsNullOrEmpty(_vfxShot))
            CallDeferred(nameof(OpenVfx));
        else if (!string.IsNullOrEmpty(_path) && !string.IsNullOrEmpty(_flowShot))
            CallDeferred(nameof(OpenFlowShot));
        else if (_openBuilder)
            CallDeferred(nameof(OpenBuilder));
        else if (_openWizard)
            CallDeferred(nameof(OpenWizard));
        else if (_openHover)
            CallDeferred(nameof(OpenHover));
        else if (_openBattle)
            CallDeferred(nameof(OpenBattle));
        else if (_openDiy)
            CallDeferred(nameof(OpenDiy));
        else if (_openPackMgr)
            CallDeferred(nameof(OpenPackMgr));
        else if (_openMenu)
            CallDeferred(nameof(OpenMenu));
        else if (_openBattleSelect)
            CallDeferred(nameof(OpenBattleSelect));
        else if (_openDeckList)
            CallDeferred(nameof(OpenDeckList));
        else if (_openRarity)
            CallDeferred(nameof(OpenRarity));
    }

    private void RunLeaderThumbGenerator()
    {
        var gen = new Live2D.LeaderThumbGenerator();
        gen.Configure(_skipExistingThumbs);
        GetTree().Root.AddChild(gen);
    }

    private void OpenLeaderPicker()
    {
        var root = FindRoot();
        root?.OpenMainMenuForShot();
        var modal = new Live2D.LeaderPickerModal();
        modal.Setup("spine1:1", "选择主战角色（全职业通用）");
        GetTree().Root.AddChild(modal);
    }

    private void OpenVfx() => FindRoot()?.OpenVfxForShot(_vfxShot);

    private void OpenFlowShot()
    {
        var root = FindRoot();
        if (root == null) return;
        switch (_flowShot)
        {
            case "menu-video": root.RunMenuVideoForShot(); return;
            case "diy-vfx-follower":
            case "diy-vfx-spell":
            case "diy-vfx-amulet":
            case "diy-vfx-saveas":
            case "diy-vfx-reset": root.OpenDiyVfxForShot(_flowShot); return;
            case "decks": root.OpenDeckListForShot(); return;
            case "deck-overview": root.OpenDeckOverviewForShot(); return;
            case "gallery": root.OpenCardGalleryForShot(); return;
            case "gallery-return": root.OpenGalleryReturnForShot(); return;
            case "gallery-open-first": root.OpenGalleryReturnForShot(firstPage: true); return;
            case "gallery-return-alt": root.OpenGalleryReturnForShot(true); return;
            case "gallery-alt": root.OpenCardGalleryForShot(true); return;
            case "gallery-alt-detail": root.OpenCardGalleryForShot(true, true); return;
            case "gallery-alt-evolved": root.OpenCardGalleryForShot(true, true, true); return;
            case "faith-before":
            case "faith-attached":
            case "faith-flash":
            case "faith-source":
            case "evolve-actions":
                root.OpenFaithForShot(_flowShot);
                return;
            case "log":
            case "result":
            case "defeat":
                root.OpenBattleOverlayForShot(_flowShot);
                return;
        }
        if (_flowShot.StartsWith("scene") &&
            int.TryParse(_flowShot.Substring(5), out int scene) && scene >= 1 && scene <= 7)
            root.OpenMainMenuSceneForShot(scene - 1);
        else
        {
            GD.PushError("[DevShot] invalid --flow-shot option: " + _flowShot);
            GetTree().Quit(2);
        }
    }

    private void OpenMenu()
    {
        var root = FindRoot();
        root?.OpenMainMenuForShot();
    }

    private void OpenRarity()
    {
        var root = FindRoot();
        root?.OpenRaritySheetForShot();
    }

    private void OpenDeckList()
    {
        var root = FindRoot();
        root?.OpenDeckListForShot();
    }

    private void OpenBattleSelect()
    {
        var root = FindRoot();
        root?.OpenBattleSelectForShot();
    }

    private void OpenDiy()
    {
        var root = FindRoot();
        root?.OpenDiyForShot();
    }

    private void OpenPackMgr()
    {
        var root = FindRoot();
        root?.OpenPackMgrForShot();
    }

    private void OpenBattle()
    {
        var root = FindRoot();
        GD.Print("[art] root=" + ShadowverseFan.Ui.ContentPaths.Root);
        GD.Print("[art] 立绘按卡包存放：data/<卡池>/<卡包>/cards/<卡号>.png");
        root?.OpenBattleForShot(_battleExpanded, _battleBadges, _battleMulligan, _battleBoard);
        if (_demoDamage) root?.PlayDamageDemoForShot();
        if (_boardDropZone) root?.ShowDropZoneForShot();
    }

    private void OpenWizard()
    {
        var root = FindRoot();
        root?.OpenWizardForShot();
    }

    private void OpenHover()
    {
        var root = FindRoot();
        root?.OpenHoverForShot();
    }

    /// <summary>
    /// 找 DeckManagementRoot。两种场景结构都要兼容：
    ///   · Shot.tscn —— 根是 ShotRoot，DeckManagementRoot 是它的子节点；
    ///   · DeckManagement.tscn —— 根自己就是 DeckManagementRoot（导出后的主场景）。
    /// 早先只写了第一种，导致打包版带 --shot 参数时截图永远不生成。
    /// </summary>
    private Decks.DeckManagementRoot FindRoot()
    {
        var p = GetParent();
        if (p is Decks.DeckManagementRoot direct) return direct;
        return p?.GetNodeOrNull<Decks.DeckManagementRoot>("DeckManagementRoot")
               ?? GetTree().Root.FindChild("DeckManagementRoot", true, false) as Decks.DeckManagementRoot;
    }

    private void OpenBuilder()
    {
        var root = FindRoot();
        root?.OpenFirstDeckForShot();
    }

    public override void _Process(double delta)
    {
        if (string.IsNullOrEmpty(_path)) return;
        if (_frames-- > 0) return;

        // 打印节点树尺寸：截图只能看到「结果」，布局塌了要看是哪个节点没撑开。
        DumpTree(GetTree().Root, 0);

        var img = GetViewport().GetTexture().GetImage();
        img.SavePng(_path);
        GD.Print("[DevShot] saved: " + _path);
        if (_leaderOutlineProbe && !_leaderBackgroundPass)
        {
            if (FindRoot()?.HideLeadersForOutlineProbe() != true)
            {
                GD.PushError("[leader-outline] no live leader controls");
                GetTree().Quit(3);
                return;
            }
            _leaderBackgroundPass = true;
            _path = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(_path) ?? "",
                System.IO.Path.GetFileNameWithoutExtension(_path) + "-background.png");
            _frames = 3;
            return;
        }
        GetTree().Quit();
    }

    private static void DumpTree(Node n, int depth)
    {
        if (depth > 6) return;
        string size = n is Control c ? $"{c.Size.X}x{c.Size.Y} min={c.CustomMinimumSize.X}x{c.CustomMinimumSize.Y} pos={c.Position.X},{c.Position.Y}" : "";
        GD.Print(new string(' ', depth * 2) + n.Name + " [" + n.GetType().Name + "] " + size);
        foreach (var child in n.GetChildren()) DumpTree(child, depth + 1);
    }
}
