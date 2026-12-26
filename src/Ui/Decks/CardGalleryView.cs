using System;
using System.Collections.Generic;
using System.Linq;
using Godot;
using ShadowverseFan.KernelV3.Ast;
using ShadowverseFan.KernelV3.Packs;
using ShadowverseFan.Ui.Bridge;
using ShadowverseFan.Ui.Diy;
using ShadowverseFan.Ui.Theme;

namespace ShadowverseFan.Ui.Decks;

/// <summary>
/// 卡片一览 / 图鉴：全量浏览卡池，查看大图与完整效果，切换原画⇄异画。
///
/// 右栏的变体切换调 CardArtLoader.SetPreferredVariant ——
/// 一处切换，手牌 / 详情 / 构筑台 / 战场棋子全部同步生效。
/// </summary>
public partial class CardGalleryView : Control
{
    public event Action OnBack;

    private GameSessionStore _store;
    private GridContainer _grid;

    // 分页：千卡一次性实例化会卡死 UI。
    // 每页 2 行 —— 3 行时最后一排会被窗口裁掉，必须滚动才看得到，
    // 而分页存在的意义就是「一屏看全」。
    private int _pageSize = 10;   // 5 列 × 2 行
    private int _currentPage;
    // Intentional page anchor survives temporary detail widths and repeated
    // responsive reflow; only explicit page/filter changes move it.
    private int _galleryAnchorIndex;
    private int _columns = 5;
    private float _cardWidth = 150f;
    private bool _readyLayout;
    private bool _layoutQueued;
    private bool _filterQueued;
    private bool _showFirstAltDetailForShot;
    private List<CardDef> _filtered = new();
    private int _totalPages = 1;
    private Label _pageLabel;
    private Button _prevPageBtn;
    private Button _nextPageBtn;
    private int _lastFilteredCount;
    private ScrollContainer _gridScroll;
    private VBoxContainer _detail;
    private HBoxContainer _galleryBody;
    private Panel _detailPanel;
    private VBoxContainer _detailLayout;
    private CenterContainer _emptyDetail;
    private Label _detailTitle;
    private Button _detailClose;
    private ScrollContainer _detailScroll;
    private LineEdit _search;
    private OptionButton _kindPicker;
    private readonly List<CardDef> _shown = new();
    private CardDef _selected;
    private bool _showEvolved;

    public void Boot(GameSessionStore store)
    {
        _store = store;
        SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);

        // 三块内容（顶栏 / 筛选栏 / 卡片区）放进一个纵向容器，让 Godot 自己算高度。
        //
        // 早先三者各自 SetAnchorsPreset + 写死 OffsetTop（36 / 76），
        // 而筛选栏是 HFlowContainer —— 筛选项多、窗口一窄就折成两行，
        // 第二行直接压到从 76px 开始的卡片网格上，按钮和卡图重叠。
        var root = new VBoxContainer();
        root.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        root.AddThemeConstantOverride("separation", 6);
        AddChild(root);

        var bar = new HBoxContainer();
        bar.AddThemeConstantOverride("separation", 8);

        var back = new Button { Text = "← 返回主菜单" };
        SvWbTheme.StyleButton(back);
        back.Pressed += () => OnBack?.Invoke();
        bar.AddChild(back);

        _search = new LineEdit { PlaceholderText = "搜卡名 / 效果…", CustomMinimumSize = new Vector2(220, 30) };
        _search.TextChanged += _ => { ResetFilterPage(); };
        bar.AddChild(_search);

        _kindPicker = new OptionButton { CustomMinimumSize = new Vector2(120, 30) };
        SvWbTheme.StyleButton(_kindPicker);
        SvWbTheme.StyleOptionPopup(_kindPicker);
        _kindPicker.AddItem("全部卡种", 0);
        _kindPicker.AddItem("随从", 1);
        _kindPicker.AddItem("法术", 2);
        _kindPicker.AddItem("护符", 3);
        _kindPicker.ItemSelected += _ => { ResetFilterPage(); };
        bar.AddChild(_kindPicker);

        root.AddChild(bar);
        root.AddChild(BuildFilterBar());

        var split = new HBoxContainer { SizeFlagsVertical = SizeFlags.ExpandFill };
        split.AddThemeConstantOverride("separation", 12);
        root.AddChild(split);
        _galleryBody = split;

        // 左半屏：网格 + 底部分页栏
        var gridCol = new VBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill, SizeFlagsVertical = SizeFlags.ExpandFill };
        gridCol.AddThemeConstantOverride("separation", 6);
        split.AddChild(gridCol);

        _gridScroll = new ScrollContainer
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill,
            HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled,
        };
        SvWbTheme.StyleScroll(_gridScroll);
        gridCol.AddChild(_gridScroll);

        _grid = new GridContainer { Columns = _columns, SizeFlagsHorizontal = SizeFlags.ExpandFill };
        _grid.AddThemeConstantOverride("h_separation", 8);
        _grid.AddThemeConstantOverride("v_separation", 8);
        _gridScroll.AddChild(_grid);
        _gridScroll.Resized += QueueGalleryLayout;

        // 分页栏：千卡图鉴只实例化当前页，翻页不重建整表。
        var pageBar = new HBoxContainer { CustomMinimumSize = new Vector2(0, 34) };
        pageBar.AddThemeConstantOverride("separation", 8);
        _prevPageBtn = new Button { Text = "◀ 上一页", CustomMinimumSize = new Vector2(96, 30) };
        SvWbTheme.StyleButton(_prevPageBtn);
        _prevPageBtn.Pressed += () => { if (_currentPage > 0) { _currentPage--; RenderPage(); } };
        pageBar.AddChild(_prevPageBtn);

        _pageLabel = new Label
        {
            Text = "第 1 / 1 页",
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        _pageLabel.AddThemeFontSizeOverride("font_size", 12);
        pageBar.AddChild(_pageLabel);

        _nextPageBtn = new Button { Text = "下一页 ▶", CustomMinimumSize = new Vector2(96, 30) };
        SvWbTheme.StyleButton(_nextPageBtn);
        _nextPageBtn.Pressed += () => { if (_currentPage < _totalPages - 1) { _currentPage++; RenderPage(); } };
        pageBar.AddChild(_nextPageBtn);

        gridCol.AddChild(pageBar);

        // Reserve the information area on the very first layout. Selecting or
        // clearing a card only toggles children inside this always-present panel.
        BuildFixedDetail();
        QueueGalleryLayout();
        RefreshGrid();
    }


    // ---------------- 多维筛选器（126 专题六 + 卡池/卡包联动筛选） ----------------


    private void BuildFixedDetail()
    {
        _detailPanel = new Panel { CustomMinimumSize = new Vector2(360, 0),
            SizeFlagsHorizontal = SizeFlags.Fill, SizeFlagsVertical = SizeFlags.ExpandFill,
            MouseFilter = MouseFilterEnum.Stop };
        _detailPanel.AddThemeStyleboxOverride("panel", SvWbTheme.MakePanelBox(
            new Color("291B13F7"), new Color("AE895F"), 12, 2, 7));
        _galleryBody.AddChild(_detailPanel);

        _emptyDetail = new CenterContainer { MouseFilter = MouseFilterEnum.Ignore };
        _detailPanel.AddChild(_emptyDetail);
        _emptyDetail.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        var hint = new Label { Text = "选择一张卡片，查看详细信息",
                               HorizontalAlignment = HorizontalAlignment.Center };
        hint.AddThemeFontSizeOverride("font_size", 17);
        hint.AddThemeColorOverride("font_color", SvWbTheme.TextMuted);
        _emptyDetail.AddChild(hint);

        _detailLayout = new VBoxContainer { MouseFilter = MouseFilterEnum.Ignore, Visible = false };
        var layout = _detailLayout;
        _detailPanel.AddChild(layout);
        layout.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        layout.OffsetLeft = 12; layout.OffsetRight = -12;
        layout.OffsetTop = 10; layout.OffsetBottom = -10;
        layout.AddThemeConstantOverride("separation", 8);

        var header = new HBoxContainer();
        layout.AddChild(header);
        _detailTitle = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart,
                                  SizeFlagsHorizontal = SizeFlags.ExpandFill };
        _detailTitle.AddThemeFontSizeOverride("font_size", 17);
        _detailTitle.AddThemeColorOverride("font_color", new Color("FEF08A"));
        header.AddChild(_detailTitle);
        _detailClose = new Button { Text = "关闭", CustomMinimumSize = new Vector2(54, 30) };
        SvWbTheme.StyleButton(_detailClose);
        _detailClose.Pressed += CloseDetail;
        header.AddChild(_detailClose);

        _detailScroll = new ScrollContainer
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill, SizeFlagsVertical = SizeFlags.ExpandFill,
            HorizontalScrollMode = ScrollContainer.ScrollMode.ShowNever,
        };
        SvWbTheme.StyleScroll(_detailScroll);
        layout.AddChild(_detailScroll);
        _detail = new VBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        _detail.AddThemeConstantOverride("separation", 6);
        _detailScroll.AddChild(_detail);
    }

    private OptionButton _poolPicker;
    private OptionButton _packPicker;
    private OptionButton _clanPicker;
    private OptionButton _costPicker;
    private OptionButton _rarityPicker;
    private OptionButton _traitPicker;
    private OptionButton _keywordPicker;
    private CheckBox _altOnlyCheck;
    private CheckBox _tokenCheck;
    private readonly List<string> _poolIds = new();
    private readonly List<string> _packIds = new();

    private string SelectedPoolId =>
        _poolPicker != null && _poolPicker.Selected > 0 && _poolPicker.Selected - 1 < _poolIds.Count
            ? _poolIds[_poolPicker.Selected - 1]
            : null;

    private string SelectedPackId =>
        _packPicker != null && _packPicker.Selected > 0 && _packPicker.Selected - 1 < _packIds.Count
            ? _packIds[_packPicker.Selected - 1]
            : null;

    private void RebuildPackPicker(string preservePackId = null)
    {
        if (_packPicker == null) return;
        _packPicker.Clear();
        _packIds.Clear();
        _packPicker.AddItem("全部卡包", 0);

        var packs = CardGalleryQuery.GetPackOptions(_store, SelectedPoolId);
        int restoreIdx = 0;
        for (int i = 0; i < packs.Count; i++)
        {
            _packIds.Add(packs[i].PackId);
            _packPicker.AddItem(packs[i].Label, i + 1);
            if (!string.IsNullOrEmpty(preservePackId)
                && string.Equals(packs[i].PackId, preservePackId, StringComparison.OrdinalIgnoreCase))
            {
                restoreIdx = i + 1;
            }
        }
        _packPicker.Selected = restoreIdx;
    }

    private void RebuildClanPicker(string preserveClan = null)
    {
        if (_clanPicker == null) return;
        _clanPicker.Clear();
        _clanPicker.AddItem("全部职业", 0);

        var clans = CardGalleryQuery.GetClanOptions(_store, SelectedPoolId);
        int restoreIdx = 0;
        for (int i = 0; i < clans.Count; i++)
        {
            _clanPicker.AddItem(clans[i], i + 1);
            if (!string.IsNullOrEmpty(preserveClan)
                && string.Equals(clans[i], preserveClan, StringComparison.OrdinalIgnoreCase))
            {
                restoreIdx = i + 1;
            }
        }
        _clanPicker.Selected = restoreIdx;
    }

    private Control BuildFilterBar()
    {
        var flow = new HFlowContainer();
        flow.AddThemeConstantOverride("h_separation", 6);
        flow.AddThemeConstantOverride("v_separation", 4);

        // 卡池
        _poolPicker = new OptionButton { CustomMinimumSize = new Vector2(140, 28) };
        SvWbTheme.StyleButton(_poolPicker); SvWbTheme.StyleOptionPopup(_poolPicker);
        _poolPicker.AddItem("全部卡池", 0);
        _poolIds.Clear();
        var pools = CardGalleryQuery.GetPoolOptions(_store);
        for (int i = 0; i < pools.Count; i++)
        {
            _poolIds.Add(pools[i].PoolId);
            _poolPicker.AddItem(pools[i].Label, i + 1);
        }
        _poolPicker.ItemSelected += _ =>
        {
            string prevPack = SelectedPackId;
            string prevClan = _clanPicker != null && _clanPicker.Selected > 0
                ? _clanPicker.GetItemText(_clanPicker.Selected)
                : null;
            RebuildPackPicker(prevPack);
            RebuildClanPicker(prevClan);
            ResetFilterPage();
        };
        flow.AddChild(_poolPicker);

        // 卡包（随卡池联动过滤，并显示中文卡包名）
        _packPicker = new OptionButton { CustomMinimumSize = new Vector2(180, 28) };
        SvWbTheme.StyleButton(_packPicker); SvWbTheme.StyleOptionPopup(_packPicker);
        RebuildPackPicker();
        _packPicker.ItemSelected += _ => { ResetFilterPage(); };
        flow.AddChild(_packPicker);

        // 职业（随卡池联动过滤）
        _clanPicker = new OptionButton { CustomMinimumSize = new Vector2(110, 28) };
        SvWbTheme.StyleButton(_clanPicker); SvWbTheme.StyleOptionPopup(_clanPicker);
        RebuildClanPicker();
        _clanPicker.ItemSelected += _ => { ResetFilterPage(); };
        flow.AddChild(_clanPicker);

        // 费用
        _costPicker = new OptionButton { CustomMinimumSize = new Vector2(96, 28) };
        SvWbTheme.StyleButton(_costPicker); SvWbTheme.StyleOptionPopup(_costPicker);
        _costPicker.AddItem("全部费用", 0);
        for (int i = 0; i <= 8; i++) _costPicker.AddItem(i == 8 ? "8+ 费" : i + " 费", i + 1);
        _costPicker.ItemSelected += _ => { ResetFilterPage(); };
        flow.AddChild(_costPicker);

        // 稀有度
        _rarityPicker = new OptionButton { CustomMinimumSize = new Vector2(100, 28) };
        SvWbTheme.StyleButton(_rarityPicker); SvWbTheme.StyleOptionPopup(_rarityPicker);
        _rarityPicker.AddItem("全部稀有度", 0);
        _rarityPicker.AddItem("青铜", 1); _rarityPicker.AddItem("白银", 2);
        _rarityPicker.AddItem("黄金", 3); _rarityPicker.AddItem("虹彩", 4);
        _rarityPicker.ItemSelected += _ => { ResetFilterPage(); };
        flow.AddChild(_rarityPicker);

        // 兵种
        _traitPicker = new OptionButton { CustomMinimumSize = new Vector2(120, 28) };
        SvWbTheme.StyleButton(_traitPicker); SvWbTheme.StyleOptionPopup(_traitPicker);
        _traitPicker.AddItem("全部兵种", 0);
        var traitNames = _store.Catalog.Schema.Traits.All
            .Select(t => TraitPresentation.Canonical(t.Name)).Where(n => !string.IsNullOrWhiteSpace(n)).Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(x => x, StringComparer.Ordinal).ToList();
        for (int i = 0; i < traitNames.Count; i++) _traitPicker.AddItem(traitNames[i], i + 1);
        _traitPicker.ItemSelected += _ => { ResetFilterPage(); };
        flow.AddChild(_traitPicker);

        // 关键词
        _keywordPicker = new OptionButton { CustomMinimumSize = new Vector2(130, 28) };
        SvWbTheme.StyleButton(_keywordPicker); SvWbTheme.StyleOptionPopup(_keywordPicker);
        _keywordPicker.AddItem("全部关键词", 0);
        var kwNames = DiyZh.Keywords.ToList();
        for (int i = 0; i < kwNames.Count; i++) _keywordPicker.AddItem(kwNames[i].Zh, i + 1);
        _keywordPicker.ItemSelected += _ => { ResetFilterPage(); };
        flow.AddChild(_keywordPicker);

        // 特殊筛选
        _altOnlyCheck = new CheckBox { Text = "★ 仅看含异画" };
        _altOnlyCheck.Toggled += enabled =>
        {
            if (enabled) CardArtLoader.RefreshVariantIndex();
            ResetFilterPage();
        };
        flow.AddChild(_altOnlyCheck);

        _tokenCheck = new CheckBox { Text = "含衍生 Token" };
        _tokenCheck.Toggled += _ => { ResetFilterPage(); };
        flow.AddChild(_tokenCheck);

        // 重置筛选
        var resetBtn = new Button { Text = "重置筛选", CustomMinimumSize = new Vector2(80, 28) };
        SvWbTheme.StyleButton(resetBtn);
        resetBtn.Pressed += () =>
        {
            if (_search != null) _search.Text = "";
            if (_kindPicker != null) _kindPicker.Selected = 0;
            if (_poolPicker != null) _poolPicker.Selected = 0;
            RebuildPackPicker();
            RebuildClanPicker();
            if (_costPicker != null) _costPicker.Selected = 0;
            if (_rarityPicker != null) _rarityPicker.Selected = 0;
            if (_traitPicker != null) _traitPicker.Selected = 0;
            if (_keywordPicker != null) _keywordPicker.Selected = 0;
            if (_altOnlyCheck != null) _altOnlyCheck.ButtonPressed = false;
            if (_tokenCheck != null) _tokenCheck.ButtonPressed = false;
            ResetFilterPage();
        };
        flow.AddChild(resetBtn);

        return flow;
    }

    public void ShowAltOnlyForShot(bool detail = false, bool evolved = false)
    {
        _showFirstAltDetailForShot = detail;
        _showEvolved = evolved;
        _altOnlyCheck.ButtonPressed = true;
    }

    // Actual Godot click dispatch regression, not direct ShowDetail/Hide calls.
    internal async void RunGalleryReturnForShot(bool altOnly, bool firstPage = false)
    {
        void Check(bool ok, string reason) { if (!ok) throw new InvalidOperationException(reason); }
        async System.Threading.Tasks.Task Frames(int count)
        {
            for (int i=0;i<count;i++) await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        }
        async System.Threading.Tasks.Task Click(Control control)
        {
            var local = control.GetGlobalRect().GetCenter();
            var p = GetViewport().GetFinalTransform() * local;
            Input.ParseInputEvent(new InputEventMouseMotion { Position=p, GlobalPosition=p });
            Input.ParseInputEvent(new InputEventMouseButton { Position=p, GlobalPosition=p,
                ButtonIndex=MouseButton.Left, Pressed=true, ButtonMask=MouseButtonMask.Left });
            Input.FlushBufferedEvents(); await Frames(1);
            Input.ParseInputEvent(new InputEventMouseButton { Position=p, GlobalPosition=p,
                ButtonIndex=MouseButton.Left, Pressed=false });
            Input.FlushBufferedEvents(); await Frames(35);
        }
        void Save(string phase)
        {
            GD.Print($"[gallery-return] {phase} window={GetWindow().Size} view={Size} gridScroll={_gridScroll.Size} grid={_grid.Size} columns={_grid.Columns} page={_currentPage} pageSize={_pageSize} cardWidth={_cardWidth:F1} visible={_detailLayout.Visible} first={_shown.FirstOrDefault()?.CardId} count={_shown.Count} alt={_altOnlyCheck.ButtonPressed}");
            string arg = OS.GetCmdlineUserArgs().FirstOrDefault(a=>a.StartsWith("--shot="));
            if (arg == null) return;
            var path=arg.Substring(7);
            var dest=System.IO.Path.Combine(System.IO.Path.GetDirectoryName(path) ?? "",System.IO.Path.GetFileNameWithoutExtension(path)+"-"+phase+".png");
            Check(GetViewport().GetTexture().GetImage().SavePng(dest)==Error.Ok,"save diagnostic screenshot");
        }
        try
        {
            await Frames(35);
            if (altOnly) await Click(_altOnlyCheck);
            Check(_readyLayout && _shown.Count > 0 && !_detailLayout.Visible && _emptyDetail.Visible
                && _detailPanel.Visible, "initial reserved gallery and empty inspector");
            if (!firstPage && !_nextPageBtn.Disabled) await Click(_nextPageBtn);
            var initialWidth=_gridScroll.Size.X; var initialCols=_grid.Columns; var initialPageSize=_pageSize;
            var initialPage=_currentPage; var initialFirst=_shown[0].CardId; var initialFilter=_lastFilteredCount;
            var initialPanel = _detailPanel.GetGlobalRect();
            Check(initialPanel.Size.X >= 359 && _gridScroll.GetGlobalRect().End.X <= initialPanel.Position.X,
                "reserved inspector overlaps gallery or missing");
            var initialGeometry = _grid.GetChildren().OfType<Widgets.CardVisualWidget>()
                .Select(w => (w.GetInstanceId(), w.GetGlobalRect(), w.Card.CardId)).ToArray();
            void VerifyGalleryUnchanged(string phase)
            {
                var now = _grid.GetChildren().OfType<Widgets.CardVisualWidget>()
                    .Select(w => (w.GetInstanceId(), w.GetGlobalRect(), w.Card.CardId)).ToArray();
                Check(now.SequenceEqual(initialGeometry), phase + ": gallery cards moved/rebuilt");
                Check(_detailPanel.Visible && _detailPanel.GetGlobalRect() == initialPanel,
                    phase + ": reserved inspector moved");
                Check(Mathf.Abs(_gridScroll.Size.X-initialWidth)<2 && _grid.Columns==initialCols && _pageSize==initialPageSize,
                    phase + ": responsive layout changed");
                Check(_currentPage==initialPage && _shown.Count>0 && _shown[0].CardId==initialFirst,
                    phase + ": pagination changed");
            }
            Save("before");
            var card=_grid.GetChildren().OfType<Widgets.CardVisualWidget>().First();
            await Click(card);
            Check(_detailLayout.Visible && !_emptyDetail.Visible && _selected != null,"actual card click did not open detail");
            Save("detail");
            VerifyGalleryUnchanged("while detail open");
            Check(_detailPanel.GetGlobalRect().End.X <= GetGlobalRect().End.X + 1, "fixed panel overflow");
            GD.Print($"[gallery-return] PASS actual selected detail open: all card positions/IDs/instances unchanged; fixed inspector={initialPanel} cardSize={_grid.GetChildren().OfType<Widgets.CardVisualWidget>().First().Size}");
            var second = _grid.GetChildren().OfType<Widgets.CardVisualWidget>().Skip(1).FirstOrDefault();
            if (second != null && !_detailPanel.GetGlobalRect().HasPoint(second.GetGlobalRect().GetCenter()))
            {
                await Click(second);
                Check(_selected?.CardId == second.Card.CardId, "second card click failed");
                VerifyGalleryUnchanged("while switching detail");
                Save("switch");
            }
            await Click(_detailClose); Save("after");
            VerifyGalleryUnchanged("after close");
            Check(!_detailLayout.Visible && _emptyDetail.Visible && _detailPanel.Visible && _selected == null, "actual close failed");
            Check(Mathf.Abs(_gridScroll.Size.X-initialWidth)<2 && _grid.Columns==initialCols && _pageSize==initialPageSize,
                "responsive layout changed after actual return");
            Check(_currentPage==initialPage && _shown.Count>0 && _shown[0].CardId==initialFirst,
                "page/card anchor changed after actual return");
            Check(_lastFilteredCount==initialFilter && _altOnlyCheck.ButtonPressed==altOnly,"filter not preserved");
            GD.Print("[gallery-return] PASS actual click detail/close, responsive layout and selection state preserved");
        }
        catch(Exception e)
        {
            GD.PushError("[gallery-return] FAIL "+e.Message);
            GetTree().Quit(3);
        }
    }

    private void QueueGalleryLayout()
    {
        if (_layoutQueued) return;
        _layoutQueued = true;
        CallDeferred(nameof(ApplyGalleryLayout));
    }

    private void ApplyGalleryLayout()
    {
        _layoutQueued = false;
        if (_gridScroll == null || !IsInstanceValid(_gridScroll) || _gridScroll.Size.X <= 0 || _gridScroll.Size.Y <= 0) return;
        const float gap = 8f;
        const float aspect = 254f / 192f; // Full frame shape, no copy-pip area.
        float available = Mathf.Max(80, _gridScroll.Size.X - 18f);
        // One fewer column than the previous density; grow to the available
        // width, balancing against height so two generous rows still fit.
        int columns = Math.Clamp((int)((available + gap) / 152f) - 1, 1, 11);
        float widthLimit = Mathf.Clamp((available - gap * (columns - 1)) / columns, 80f, 240f);
        int rows = Math.Clamp(Mathf.RoundToInt((_gridScroll.Size.Y + gap) / (widthLimit * aspect + gap)),
            1, Math.Max(1, 48 / columns));
        float heightLimit = Mathf.Max(20f, (_gridScroll.Size.Y - gap * (rows - 1)) / rows);
        float width = Mathf.Floor(Mathf.Min(widthLimit, heightLimit / aspect));
        float height = Mathf.Floor(width * aspect);
        int gapX = columns > 1 ? Math.Max(8, Mathf.FloorToInt((available - width * columns) / (columns - 1))) : 8;
        int gapY = rows > 1 ? Math.Clamp(Mathf.FloorToInt((_gridScroll.Size.Y - height * rows) / (rows - 1)), 8, 30) : 8;
        _grid.AddThemeConstantOverride("h_separation", gapX);
        _grid.AddThemeConstantOverride("v_separation", gapY);
        int newPageSize = columns * rows;
        int first = Math.Clamp(_galleryAnchorIndex, 0, Math.Max(0, _filtered.Count - 1));
        bool pageChanged = !_readyLayout || newPageSize != _pageSize;
        _readyLayout = true;
        _columns = columns;
        _cardWidth = width;
        _grid.Columns = _filtered.Count == 0 ? 1 : columns;
        _pageSize = newPageSize;
        if (pageChanged)
        {
            _currentPage = first / newPageSize;
            if (!_filterQueued) RenderPage(preserveAnchor: true);
        }
        else
        {
            foreach (var node in _grid.GetChildren())
                if (node is Widgets.CardVisualWidget card)
                    card.SetCardSize(width, height);
        }
    }

    private void ResetFilterPage()
    {
        _currentPage = 0;
        _galleryAnchorIndex = 0;
        RefreshGrid();
    }

    private void RefreshGrid()
    {
        if (_filterQueued) return;
        _filterQueued = true;
        CallDeferred(nameof(RebuildFilteredGallery));
    }

    private void RebuildFilteredGallery()
    {
        _filterQueued = false;
        if (_store?.Catalog == null) return;

        var criteria = new CardGalleryFilterCriteria
        {
            PoolId = SelectedPoolId,
            PackId = SelectedPackId,
            Kind = _kindPicker?.Selected ?? 0,
            Clan = _clanPicker != null && _clanPicker.Selected > 0
                ? _clanPicker.GetItemText(_clanPicker.Selected)
                : null,
            CostBucket = _costPicker != null && _costPicker.Selected > 0
                ? _costPicker.Selected - 1
                : null,
            Rarity = _rarityPicker?.Selected ?? 0,
            Trait = _traitPicker != null && _traitPicker.Selected > 0
                ? _traitPicker.GetItemText(_traitPicker.Selected)
                : null,
            Keyword = _keywordPicker != null && _keywordPicker.Selected > 0 && _keywordPicker.Selected <= DiyZh.Keywords.Length
                ? DiyZh.Keywords[_keywordPicker.Selected - 1].Key
                : null,
            IncludeTokens = _tokenCheck?.ButtonPressed == true,
            SearchQuery = _search?.Text ?? "",
        };

        // Cheap card-data filters first. Do not enumerate art for excluded cards,
        // and reuse the filtered list when paging or resizing.
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var all = CardGalleryQuery.Filter(_store, criteria);
        int candidateCount = all.Count;
        long cardFilterMs = watch.ElapsedMilliseconds;
        if (_altOnlyCheck?.ButtonPressed == true)
            all = all.Where(c => CardArtLoader.GetAvailableVariants(c.ArtCardId > 0 ? c.ArtCardId : c.CardId, c.PackId).Count > 1).ToList();
        if (OS.GetCmdlineUserArgs().Any(a => a.StartsWith("--shot=")) &&
            OS.GetCmdlineUserArgs().Any(a => a.StartsWith("--flow-shot=gallery")))
            GD.Print($"[gallery-shot] alt={_altOnlyCheck?.ButtonPressed == true} candidates={candidateCount} count={all.Count} cardFilterMs={cardFilterMs} elapsedMs={watch.ElapsedMilliseconds}");
        _filtered = all;
        _lastFilteredCount = all.Count;
        if (_showFirstAltDetailForShot)
        {
            _showFirstAltDetailForShot = false;
            if (all.Count > 0)
            {
                var first = all.FirstOrDefault(c => c.CardId == 10104110)
                    ?? all.FirstOrDefault(c => c.Kind == CardKind.Follower) ?? all[0];
                int artId = first.ArtCardId > 0 ? first.ArtCardId : first.CardId;
                int variant = CardArtLoader.GetAvailableVariants(artId, first.PackId).First(x => x.Code > 0).Code;
                ShowDetail(first, variant); // Read-only preview: never SetPreferredVariant.
            }
        }
        _galleryAnchorIndex = Math.Clamp(_galleryAnchorIndex, 0, Math.Max(0, _filtered.Count - 1));
        _currentPage = _galleryAnchorIndex / Math.Max(1, _pageSize);
        if (_readyLayout) RenderPage(preserveAnchor: true);
        else QueueGalleryLayout();
    }

    private void RenderPage(bool preserveAnchor = false)
    {
        foreach (var c in _grid.GetChildren()) { _grid.RemoveChild(c); c.QueueFree(); }
        _shown.Clear();
        _grid.Columns = _filtered.Count == 0 ? 1 : _columns;
        if (_filtered.Count == 0)
        {
            var empty = new Label
            {
                Text = _altOnlyCheck?.ButtonPressed == true
                    ? "当前筛选范围内未找到可用的异画图片。可取消仅看含异画，或选择原卡导入异画。"
                    : "没有符合筛选条件的卡片。",
                AutowrapMode = TextServer.AutowrapMode.WordSmart,
                CustomMinimumSize = new Vector2(Mathf.Clamp(_gridScroll.Size.X - 24f, 50f, 560f), 58f),
            };
            empty.AddThemeColorOverride("font_color", SvWbTheme.TextSecondary);
            _grid.AddChild(empty);
        }
        _totalPages = Math.Max(1, (_filtered.Count + _pageSize - 1) / _pageSize);
        _currentPage = Math.Clamp(_currentPage, 0, _totalPages - 1);
        if (!preserveAnchor)
        {
            _galleryAnchorIndex = _currentPage * _pageSize;
        }
        var cards = _filtered.Skip(_currentPage * _pageSize).Take(_pageSize);
        if (_pageLabel != null)
            _pageLabel.Text = $"第 {_currentPage + 1} / {_totalPages} 页（共 {_filtered.Count} 张）";
        if (_prevPageBtn != null) _prevPageBtn.Disabled = _currentPage <= 0;
        if (_nextPageBtn != null) _nextPageBtn.Disabled = _currentPage >= _totalPages - 1;

        foreach (var def in cards)
        {
            _shown.Add(def);
            var card = new Widgets.CardVisualWidget();
            card.Setup(def, _store.CardPrinter, 0, 3, showCopyPips: false);
            card.SetCardSize(_cardWidth, Mathf.Floor(_cardWidth * 254f / 192f));
            card.OnLeftClick += _ => ShowDetail(def);
            _grid.AddChild(card);
        }
        _gridScroll.ScrollVertical = 0;
    }


    /// <summary>
    /// 在图鉴里直接导入/替换某张卡的异画。
    ///
    /// 落盘到该卡所属卡包的 cards/ 目录（自包含），命名 <ArtCardId>_3.png；
    /// 保存后清缓存并把该卡的偏好切到异画，网格与详情立刻刷新。
    /// </summary>
    /// <summary>只刷新网格中指定卡号的那一张立绘，避免切换异画时整网销毁重建导致严重卡顿。</summary>
    private void RefreshSingleCardInGrid(int cardId)
    {
        if (_grid == null || !IsInstanceValid(_grid)) return;
        foreach (Node ch in _grid.GetChildren())
        {
            if (ch is Widgets.CardVisualWidget w && IsInstanceValid(w) && w.Card != null && w.Card.CardId == cardId)
                w.RefreshArt();
        }
    }

    private void OpenImportAltArt(CardDef def)
    {
        if (def == null) return;

        var dlg = new FileDialog
        {
            FileMode = FileDialog.FileModeEnum.OpenFile,
            Access = FileDialog.AccessEnum.Filesystem,
            Filters = new[] { "*.png, *.jpg, *.jpeg, *.webp ; 图片文件" },
            Title = "选择异画图片（" + (def.NameChs ?? def.Name) + "）",
            Size = new Vector2I(760, 480),
        };
        dlg.FileSelected += srcPath =>
        {
            try
            {
                var img = Image.LoadFromFile(srcPath);
                if (img == null || img.IsEmpty()) { dlg.QueueFree(); return; }

                // 沿用源素材原号，跨创作者撞号时各读各的目录。
                int artId = def.ArtCardId > 0 ? def.ArtCardId : def.CardId;
                string packId = string.IsNullOrEmpty(def.PackId) ? "testset-v2" : def.PackId;

                string dir = ShadowverseFan.Ui.ContentPaths.PackCardsDirectory(packId)
                          ?? System.IO.Path.Combine(ShadowverseFan.Ui.ContentPaths.DataRoot, "未分类", packId, "cards");
                System.IO.Directory.CreateDirectory(dir);
                string dst = System.IO.Path.Combine(dir, artId + "_3.png");
                img.SavePng(dst);

                CardArtLoader.InvalidateCard(artId);
                CardArtLoader.SetPreferredVariant(artId, 3);

                ShowDetail(def);
                RefreshSingleCardInGrid(def.CardId);
                if (_altOnlyCheck?.ButtonPressed == true) RefreshGrid();
            }
            catch { }
            dlg.QueueFree();
        };
        dlg.Canceled += () => dlg.QueueFree();
        AddChild(dlg);
        dlg.PopupCentered();
    }

    private void CloseDetail()
    {
        _selected = null;
        _detailLayout.Hide();
        _emptyDetail.Show();
    }

    private void ShowDetail(CardDef def, int? shotVariant = null)
    {
        _selected = def;
        foreach (var c in _detail.GetChildren()) { _detail.RemoveChild(c); c.QueueFree(); }
        if (def == null) { CloseDetail(); return; }
        if (def.Kind != CardKind.Follower) _showEvolved = false;
        _detailTitle.Text = string.IsNullOrWhiteSpace(def.NameChs) ? def.Name : def.NameChs;
        _detailScroll.ScrollVertical = 0;
        _emptyDetail.Hide();
        _detailLayout.Show();

        string packLabel = string.IsNullOrEmpty(def.PackId) ? "" : CardGalleryQuery.FormatPackLabel(_store, def.PackId);
        string traitsText = (def.Traits != null && def.Traits.Count > 0)
            ? string.Join(" · ", def.Traits
                .Select(t => TraitPresentation.Canonical(_store?.CardPrinter?.TraitZh(t.Name) ?? t.Name))
                .Where(x => !string.IsNullOrEmpty(x))
                .Distinct())
            : "";
        var sub = new Label
        {
            Text = $"{def.CardId}　{(def.Name ?? "")}　{(def.Clan.IsValid ? def.Clan.Name : "")}"
                 + (string.IsNullOrEmpty(traitsText) ? "" : $"　兵种：{traitsText}")
                 + (string.IsNullOrEmpty(packLabel) ? "" : $"　[{packLabel}]")
                 + (def.IsToken ? "　Token" : ""),
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
        };
        sub.AddThemeFontSizeOverride("font_size", 11);
        sub.AddThemeColorOverride("font_color", SvWbTheme.TextMuted);
        _detail.AddChild(sub);

        // 形态切换：进化前 / 进化后。
        var formRow = new HBoxContainer();
        formRow.AddThemeConstantOverride("separation", 6);
        var f0 = new Button { Text = "👁 进化前", CustomMinimumSize = new Vector2(0, 30) };
        var f1 = new Button { Text = "🔥 进化后", CustomMinimumSize = new Vector2(0, 30) };
        SvWbTheme.StyleButton(f0, isPrimary: !_showEvolved);
        SvWbTheme.StyleButton(f1, isPrimary: _showEvolved);
        f0.Pressed += () => { _showEvolved = false; ShowDetail(def); };
        f1.Pressed += () => { _showEvolved = true; ShowDetail(def); };
        formRow.AddChild(f0);
        formRow.AddChild(f1);
        if (def.Kind == CardKind.Follower) _detail.AddChild(formRow);
        else formRow.Free();

        // 大图预览（5:6 原作比例，当前形态 + 当前变体）。
        var artWrap = new CenterContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        var art = new TextureRect
        {
            ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
            StretchMode = TextureRect.StretchModeEnum.KeepAspectCovered,
            CustomMinimumSize = new Vector2(240, 288),
            ClipContents = true,
        };
        int artId = def.ArtCardId > 0 ? def.ArtCardId : def.CardId;
        var tex = shotVariant.HasValue
            ? CardArtLoader.LoadVariant(artId, shotVariant.Value, _showEvolved, def.PackId)
            : _showEvolved
                ? CardArtLoader.LoadEvolved(artId, def.PackId) ?? CardArtLoader.Load(artId, def.PackId)
                : CardArtLoader.Load(artId, def.PackId);
        if (tex != null) art.Texture = tex;
        artWrap.AddChild(art);
        _detail.AddChild(artWrap);

        // 历史版本快速切换（仅当该卡存有历史版本时展示）
        var histList = !string.IsNullOrEmpty(def.PackId)
            ? _store.GetCardHistory(def.PackId, def.CardId)
            : new System.Collections.Generic.List<ShadowverseFan.KernelV3.Packs.CardHistoryEntry>();
        if (histList.Count > 0)
        {
            var hHead = new Label { Text = $"历史版本（共 {histList.Count} 个，点击快速切换）" };
            hHead.AddThemeFontSizeOverride("font_size", 13);
            hHead.AddThemeColorOverride("font_color", new Color("7DD3FC"));
            _detail.AddChild(hHead);

            var hRow = new HFlowContainer();
            hRow.AddThemeConstantOverride("h_separation", 6);
            hRow.AddThemeConstantOverride("v_separation", 6);
            for (int hi = 0; hi < histList.Count; hi++)
            {
                var h = histList[hi];
                int capturedIdx = hi;
                string hLabel = !string.IsNullOrWhiteSpace(h.Label) ? h.Label : (h.SavedAt ?? $"版本 #{hi + 1}");
                var hb = new Button { Text = $"↺ {hLabel} ({h.Cost}费)", CustomMinimumSize = new Vector2(0, 28) };
                SvWbTheme.StyleButton(hb);
                hb.Pressed += () =>
                {
                    if (_store.RestoreCardHistoryVersion(def.PackId, def.CardId, capturedIdx, out _))
                    {
                        var updated = _store.Catalog?.TryGetCard(def.CardId);
                        RefreshGrid();
                        if (updated != null) ShowDetail(updated);
                    }
                };
                hRow.AddChild(hb);
            }
            _detail.AddChild(hRow);
        }

        // 立绘版本切换台（原画 ⇄ 异画）+
        // ★ 无论有没有现成异画文件都要显示 —— 早先整个区块包在
        //   variants.Count > 1 里，没异画的卡连「导入异画」的入口都没有。
        {
            var vHead = new Label { Text = "立绘版本" };
            vHead.AddThemeFontSizeOverride("font_size", 13);
            vHead.AddThemeColorOverride("font_color", new Color("FDE68A"));
            _detail.AddChild(vHead);

            var variants = CardArtLoader.GetAvailableVariants(artId, def.PackId);
            var vRow = new HFlowContainer();
            vRow.AddThemeConstantOverride("h_separation", 6);
            int cur = shotVariant ?? CardArtLoader.GetPreferredVariant(artId);
            foreach (var (code, label) in variants)
            {
                var b = new Button { Text = (code == cur ? "● " : "") + label, CustomMinimumSize = new Vector2(0, 28) };
                SvWbTheme.StyleButton(b, isPrimary: code == cur);
                int captured = code;
                b.Pressed += () =>
                {
                    CardArtLoader.SetPreferredVariant(artId, captured);
                    ShowDetail(def);                       // 详情大图跟着换
                    RefreshSingleCardInGrid(def.CardId);   // 只刷新网格里这一张卡，不再重建数百个控件！
                };
                vRow.AddChild(b);
            }

            // 图鉴里直接导入/替换异画：选一张本地图片落盘为 _3，并立刻切过去。
            var importBtn = new Button { Text = "🎨 导入/替换异画", CustomMinimumSize = new Vector2(0, 28) };
            SvWbTheme.StyleButton(importBtn);
            importBtn.Pressed += () => OpenImportAltArt(def);
            vRow.AddChild(importBtn);

            _detail.AddChild(vRow);
        }

        // 完整效果文本（隐形滚动条，长文本可滚轮上下滚动）。
        var body = new RichTextLabel
        {
            BbcodeEnabled = true,
            Text = SvWbTheme.FormatFullCardText(def, _store.CardPrinter),
            FitContent = true,
            ScrollActive = false,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
        };
        body.AddThemeFontSizeOverride("normal_font_size", 12);
        SvWbTheme.EnableCardRefLinks(body, _store);
        _detail.AddChild(body);
    }
}
