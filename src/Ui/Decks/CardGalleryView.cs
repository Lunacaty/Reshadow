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
    private const int PageSize = 10;   // 5 列 × 2 行
    private int _currentPage;
    private int _totalPages = 1;
    private Label _pageLabel;
    private Button _prevPageBtn;
    private Button _nextPageBtn;
    private int _lastFilteredCount;
    private ScrollContainer _gridScroll;
    private VBoxContainer _detail;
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
        _search.TextChanged += _ => { _currentPage = 0; RefreshGrid(); };
        bar.AddChild(_search);

        _kindPicker = new OptionButton { CustomMinimumSize = new Vector2(120, 30) };
        SvWbTheme.StyleButton(_kindPicker);
        SvWbTheme.StyleOptionPopup(_kindPicker);
        _kindPicker.AddItem("全部卡种", 0);
        _kindPicker.AddItem("随从", 1);
        _kindPicker.AddItem("法术", 2);
        _kindPicker.AddItem("护符", 3);
        _kindPicker.ItemSelected += _ => { _currentPage = 0; RefreshGrid(); };
        bar.AddChild(_kindPicker);

        root.AddChild(bar);
        root.AddChild(BuildFilterBar());

        var split = new HBoxContainer { SizeFlagsVertical = SizeFlags.ExpandFill };
        split.AddThemeConstantOverride("separation", 12);
        root.AddChild(split);

        // 左半屏：网格 + 底部分页栏
        var gridCol = new VBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill, SizeFlagsVertical = SizeFlags.ExpandFill };
        gridCol.AddThemeConstantOverride("separation", 6);
        split.AddChild(gridCol);

        _gridScroll = new ScrollContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill, SizeFlagsVertical = SizeFlags.ExpandFill };
        SvWbTheme.StyleScroll(_gridScroll);
        gridCol.AddChild(_gridScroll);

        _grid = new GridContainer { Columns = 5 };
        _grid.AddThemeConstantOverride("h_separation", 8);
        _grid.AddThemeConstantOverride("v_separation", 8);
        _gridScroll.AddChild(_grid);

        // 分页栏：千卡图鉴只实例化当前页，翻页不重建整表。
        var pageBar = new HBoxContainer { CustomMinimumSize = new Vector2(0, 34) };
        pageBar.AddThemeConstantOverride("separation", 8);
        _prevPageBtn = new Button { Text = "◀ 上一页", CustomMinimumSize = new Vector2(96, 30) };
        SvWbTheme.StyleButton(_prevPageBtn);
        _prevPageBtn.Pressed += () => { if (_currentPage > 0) { _currentPage--; RefreshGrid(); } };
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
        _nextPageBtn.Pressed += () => { if (_currentPage < _totalPages - 1) { _currentPage++; RefreshGrid(); } };
        pageBar.AddChild(_nextPageBtn);

        gridCol.AddChild(pageBar);

        _detail = new VBoxContainer { CustomMinimumSize = new Vector2(360, 0) };
        _detail.AddThemeConstantOverride("separation", 6);
        split.AddChild(_detail);

        RefreshGrid();
    }


    // ---------------- 多维筛选器（126 专题六 + 卡池/卡包联动筛选） ----------------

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
            _currentPage = 0;
            RefreshGrid();
        };
        flow.AddChild(_poolPicker);

        // 卡包（随卡池联动过滤，并显示中文卡包名）
        _packPicker = new OptionButton { CustomMinimumSize = new Vector2(180, 28) };
        SvWbTheme.StyleButton(_packPicker); SvWbTheme.StyleOptionPopup(_packPicker);
        RebuildPackPicker();
        _packPicker.ItemSelected += _ => { _currentPage = 0; RefreshGrid(); };
        flow.AddChild(_packPicker);

        // 职业（随卡池联动过滤）
        _clanPicker = new OptionButton { CustomMinimumSize = new Vector2(110, 28) };
        SvWbTheme.StyleButton(_clanPicker); SvWbTheme.StyleOptionPopup(_clanPicker);
        RebuildClanPicker();
        _clanPicker.ItemSelected += _ => { _currentPage = 0; RefreshGrid(); };
        flow.AddChild(_clanPicker);

        // 费用
        _costPicker = new OptionButton { CustomMinimumSize = new Vector2(96, 28) };
        SvWbTheme.StyleButton(_costPicker); SvWbTheme.StyleOptionPopup(_costPicker);
        _costPicker.AddItem("全部费用", 0);
        for (int i = 0; i <= 8; i++) _costPicker.AddItem(i == 8 ? "8+ 费" : i + " 费", i + 1);
        _costPicker.ItemSelected += _ => { _currentPage = 0; RefreshGrid(); };
        flow.AddChild(_costPicker);

        // 稀有度
        _rarityPicker = new OptionButton { CustomMinimumSize = new Vector2(100, 28) };
        SvWbTheme.StyleButton(_rarityPicker); SvWbTheme.StyleOptionPopup(_rarityPicker);
        _rarityPicker.AddItem("全部稀有度", 0);
        _rarityPicker.AddItem("青铜", 1); _rarityPicker.AddItem("白银", 2);
        _rarityPicker.AddItem("黄金", 3); _rarityPicker.AddItem("虹彩", 4);
        _rarityPicker.ItemSelected += _ => { _currentPage = 0; RefreshGrid(); };
        flow.AddChild(_rarityPicker);

        // 兵种
        _traitPicker = new OptionButton { CustomMinimumSize = new Vector2(120, 28) };
        SvWbTheme.StyleButton(_traitPicker); SvWbTheme.StyleOptionPopup(_traitPicker);
        _traitPicker.AddItem("全部兵种", 0);
        var traitNames = _store.Catalog.Schema.Traits.All
            .Select(t => t.Name).Where(n => !string.IsNullOrWhiteSpace(n))
            .OrderBy(x => x, StringComparer.Ordinal).ToList();
        for (int i = 0; i < traitNames.Count; i++) _traitPicker.AddItem(traitNames[i], i + 1);
        _traitPicker.ItemSelected += _ => { _currentPage = 0; RefreshGrid(); };
        flow.AddChild(_traitPicker);

        // 关键词
        _keywordPicker = new OptionButton { CustomMinimumSize = new Vector2(130, 28) };
        SvWbTheme.StyleButton(_keywordPicker); SvWbTheme.StyleOptionPopup(_keywordPicker);
        _keywordPicker.AddItem("全部关键词", 0);
        var kwNames = DiyZh.Keywords.ToList();
        for (int i = 0; i < kwNames.Count; i++) _keywordPicker.AddItem(kwNames[i].Zh, i + 1);
        _keywordPicker.ItemSelected += _ => { _currentPage = 0; RefreshGrid(); };
        flow.AddChild(_keywordPicker);

        // 特殊筛选
        _altOnlyCheck = new CheckBox { Text = "★ 仅看含异画" };
        _altOnlyCheck.Toggled += _ => { _currentPage = 0; RefreshGrid(); };
        flow.AddChild(_altOnlyCheck);

        _tokenCheck = new CheckBox { Text = "含衍生 Token" };
        _tokenCheck.Toggled += _ => { _currentPage = 0; RefreshGrid(); };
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
            _currentPage = 0;
            RefreshGrid();
        };
        flow.AddChild(resetBtn);

        return flow;
    }

    private void RefreshGrid()
    {
        foreach (var c in _grid.GetChildren()) { _grid.RemoveChild(c); c.QueueFree(); }
        _shown.Clear();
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

        Func<CardDef, bool> altPred = _altOnlyCheck?.ButtonPressed == true
            ? c => CardArtLoader.GetAvailableVariants(c.ArtCardId > 0 ? c.ArtCardId : c.CardId, c.PackId).Count > 1
            : null;

        var all = CardGalleryQuery.Filter(_store, criteria, altPred);
        _lastFilteredCount = all.Count;

        _totalPages = Math.Max(1, (all.Count + PageSize - 1) / PageSize);
        _currentPage = Math.Clamp(_currentPage, 0, _totalPages - 1);
        var cards = all.Skip(_currentPage * PageSize).Take(PageSize).ToList();

        if (_pageLabel != null)
            _pageLabel.Text = $"第 {_currentPage + 1} / {_totalPages} 页　（共 {all.Count} 张）";
        if (_prevPageBtn != null) _prevPageBtn.Disabled = _currentPage <= 0;
        if (_nextPageBtn != null) _nextPageBtn.Disabled = _currentPage >= _totalPages - 1;

        foreach (var def in cards)
        {
            _shown.Add(def);
            int idx = _shown.Count - 1;
            var w = new Widgets.CardVisualWidget();
            w.Setup(def, _store.CardPrinter, 0, 3, showCopyPips: false);
            w.SetCardSize(150f, 180f);
            w.OnLeftClick += _ => ShowDetail(_shown[idx]);
            _grid.AddChild(w);
        }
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
            }
            catch { }
            dlg.QueueFree();
        };
        dlg.Canceled += () => dlg.QueueFree();
        AddChild(dlg);
        dlg.PopupCentered();
    }

    private void ShowDetail(CardDef def)
    {
        _selected = def;
        foreach (var c in _detail.GetChildren()) { _detail.RemoveChild(c); c.QueueFree(); }
        if (def == null) return;

        var title = new Label { Text = def.NameChs ?? def.Name, AutowrapMode = TextServer.AutowrapMode.WordSmart };
        title.AddThemeFontSizeOverride("font_size", 17);
        title.AddThemeColorOverride("font_color", new Color("FEF08A"));
        _detail.AddChild(title);

        string packLabel = string.IsNullOrEmpty(def.PackId) ? "" : CardGalleryQuery.FormatPackLabel(_store, def.PackId);
        string traitsText = (def.Traits != null && def.Traits.Count > 0)
            ? string.Join(" · ", def.Traits
                .Select(t => _store?.CardPrinter?.TraitZh(t.Name) ?? t.Name)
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
        _detail.AddChild(formRow);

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
        var tex = _showEvolved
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
            int cur = CardArtLoader.GetPreferredVariant(def.CardId);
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
        var bodyScroll = new ScrollContainer
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill,
            HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled,
            VerticalScrollMode = ScrollContainer.ScrollMode.ShowNever,
        };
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
        bodyScroll.AddChild(body);
        _detail.AddChild(bodyScroll);
    }
}
