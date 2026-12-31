using System;
using System.Collections.Generic;
using Godot;
using ShadowverseFan.Ui.Theme;

namespace ShadowverseFan.Ui.Live2D;

/// <summary>
/// 通用主战角色选择弹窗（零活模型、纯静态预览图高速模式）：
///   · 与职业完全解耦，任何职业牌组都可以从全部外置主战中任选（也可恢复默认职业纹章）；
///   · 列表卡片与右侧大图预览统一加载 leaders/thumbs/&lt;safe_id&gt;.png 静态预渲染图，
///     绝不在选人界面实例化 Live2D / Spine 活模型，彻底消除 500+ 主战切换卡顿与显存暴涨；
///   · 进入战斗后仍正常加载完整实时 Live2D / Spine 动态模型与进化演出。
/// </summary>
public partial class LeaderPickerModal : Control
{
    public event Action<string> OnConfirmed;
    public event Action OnCancelled;

    private string _selectedId = "";
    private string _titleText = "选择主战角色";
    private string _activeFilter = "ALL"; // ALL | ORIGINAL | SPINE2 | SPINE1
    private string _searchQuery = "";
    private HashSet<string> _allowedLeaderIds;

    private HBoxContainer _filterBar;
    private GridContainer _grid;
    private TextureRect _previewTex;
    private Label _previewPlaceholder;
    private Label _previewName;
    private Label _previewBadge;
    private Label _previewHint;

    // 卡片索引与复用样式：点击切换选中时仅局部更新 2 张卡片边框，绝不重建 500+ 卡片网格、不跳动滚动条
    private readonly Dictionary<string, (PanelContainer card, Label nameLbl)> _cardViews = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (TextureRect rect, Label fallbackLbl)> _pendingThumbTargets = new(StringComparer.OrdinalIgnoreCase);
    private StyleBoxFlat _cardNormalStyle;
    private StyleBoxFlat _cardSelectedStyle;
    private StyleBoxFlat _thumbFrameStyle;
    private double _searchDebounce;
    private bool _searchDirty;

    public void Setup(string currentLeaderId, string titleText = "选择主战角色（全职业通用）",
                      IEnumerable<string> allowedLeaderIds = null)
    {
        _selectedId = currentLeaderId?.Trim() ?? "";
        _titleText = titleText;
        _allowedLeaderIds = allowedLeaderIds != null
            ? new HashSet<string>(allowedLeaderIds, StringComparer.OrdinalIgnoreCase)
            : null;
    }

    public override void _Ready()
    {
        SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        MouseFilter = MouseFilterEnum.Stop;
        ZIndex = 120;

        var dim = new ColorRect { Color = new Color(0, 0, 0, 0.76f) };
        dim.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        AddChild(dim);

        var panel = new PanelContainer();
        AddChild(panel);
        panel.SetAnchorsPreset(LayoutPreset.TopLeft);
        SvWbTheme.KeepCentered(this, panel, new Vector2(980, 600));
        panel.AddThemeStyleboxOverride("panel", SvWbTheme.MakePanelBox(
            SvWbTheme.BgPanel, SvWbTheme.AccentGold, 14, 2, 18));

        var root = new VBoxContainer();
        root.AddThemeConstantOverride("separation", 12);
        panel.AddChild(root);

        var header = new VBoxContainer();
        header.AddThemeConstantOverride("separation", 2);
        root.AddChild(header);

        var title = new Label { Text = _titleText };
        title.AddThemeFontSizeOverride("font_size", 20);
        title.AddThemeColorOverride("font_color", new Color("FDE68A"));
        header.AddChild(title);

        var sub = new Label
        {
            Text = _allowedLeaderIds != null
                ? $"联机共有模式：仅显示双方本地共有的外置主战（{_allowedLeaderIds.Count} 位）与默认职业纹章。"
                : "所有职业均可自由选择任意外置主战（Live2D / 二代 Spine / 一代 Spine）；选人界面使用异步轻量预览图，进战斗自动启用实时动态模型。",
        };
        sub.AddThemeFontSizeOverride("font_size", 12);
        sub.AddThemeColorOverride("font_color", SvWbTheme.TextMuted);
        header.AddChild(sub);

        _filterBar = new HBoxContainer();
        _filterBar.AddThemeConstantOverride("separation", 8);
        root.AddChild(_filterBar);
        RebuildFilterBar();

        var body = new HBoxContainer { SizeFlagsVertical = SizeFlags.ExpandFill };
        body.AddThemeConstantOverride("separation", 16);
        root.AddChild(body);

        // 左侧：主战卡片网格
        var scroll = new ScrollContainer
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill,
            SizeFlagsStretchRatio = 1.50f,
            HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled,
        };
        SvWbTheme.StyleScroll(scroll);
        body.AddChild(scroll);

        _grid = new GridContainer
        {
            Columns = 4,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
        };
        _grid.AddThemeConstantOverride("h_separation", 8);
        _grid.AddThemeConstantOverride("v_separation", 8);
        scroll.AddChild(_grid);

        // 右侧：静态高清大图预览区（绝不实例化活模型）
        var previewBox = new PanelContainer
        {
            CustomMinimumSize = new Vector2(300, 0),
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill,
            SizeFlagsStretchRatio = 1.0f,
        };
        previewBox.AddThemeStyleboxOverride("panel", SvWbTheme.MakePanelBox(
            new Color(0.06f, 0.05f, 0.09f, 0.92f), SvWbTheme.BorderSubtle, 10, 1, 12));
        body.AddChild(previewBox);

        var pv = new VBoxContainer { SizeFlagsVertical = SizeFlags.ExpandFill };
        pv.AddThemeConstantOverride("separation", 8);
        previewBox.AddChild(pv);

        var previewStage = new PanelContainer
        {
            SizeFlagsVertical = SizeFlags.ExpandFill,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            ClipContents = true,
        };
        previewStage.AddThemeStyleboxOverride("panel", SvWbTheme.MakePanelBox(
            new Color(0.04f, 0.04f, 0.07f, 0.9f), SvWbTheme.BorderSubtle, 8, 1, 0));
        pv.AddChild(previewStage);

        _previewTex = new TextureRect
        {
            ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
            StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _previewTex.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        previewStage.AddChild(_previewTex);

        _previewPlaceholder = new Label
        {
            Text = "纹",
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _previewPlaceholder.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        _previewPlaceholder.AddThemeFontSizeOverride("font_size", 56);
        _previewPlaceholder.AddThemeColorOverride("font_color", SvWbTheme.AccentGold);
        previewStage.AddChild(_previewPlaceholder);

        var infoRow = new HBoxContainer();
        infoRow.AddThemeConstantOverride("separation", 8);
        pv.AddChild(infoRow);

        _previewName = new Label { Text = "职业纹章", SizeFlagsHorizontal = SizeFlags.ExpandFill, ClipText = true };
        _previewName.AddThemeFontSizeOverride("font_size", 18);
        _previewName.AddThemeColorOverride("font_color", Colors.White);
        infoRow.AddChild(_previewName);

        _previewBadge = new Label { Text = "" };
        _previewBadge.AddThemeFontSizeOverride("font_size", 12);
        _previewBadge.AddThemeColorOverride("font_color", new Color("FDE68A"));
        infoRow.AddChild(_previewBadge);

        _previewHint = new Label
        {
            Text = "",
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
        };
        _previewHint.AddThemeFontSizeOverride("font_size", 11);
        _previewHint.AddThemeColorOverride("font_color", SvWbTheme.TextMuted);
        pv.AddChild(_previewHint);

        // 底部按钮栏
        var bottom = new HBoxContainer();
        bottom.AddThemeConstantOverride("separation", 10);
        root.AddChild(bottom);

        bottom.AddChild(new Control { SizeFlagsHorizontal = SizeFlags.ExpandFill });

        var cancel = new Button { Text = "取消", CustomMinimumSize = new Vector2(110, 40) };
        SvWbTheme.StyleButton(cancel);
        cancel.Pressed += () => { OnCancelled?.Invoke(); QueueFree(); };
        bottom.AddChild(cancel);

        var confirm = new Button { Text = "确认使用该主战", CustomMinimumSize = new Vector2(180, 40) };
        SvWbTheme.StyleButton(confirm, isPrimary: true, customAccent: SvWbTheme.AccentGold);
        confirm.Pressed += () => { OnConfirmed?.Invoke(_selectedId); QueueFree(); };
        bottom.AddChild(confirm);

        _cardNormalStyle = SvWbTheme.MakePanelBox(SvWbTheme.BgSurface, SvWbTheme.BorderSubtle, 10, 1, 5);
        _cardSelectedStyle = SvWbTheme.MakePanelBox(new Color(0.16f, 0.12f, 0.05f, 0.96f), SvWbTheme.AccentGold, 10, 2, 6);
        _thumbFrameStyle = SvWbTheme.MakePanelBox(new Color(0.05f, 0.05f, 0.08f, 0.95f), SvWbTheme.BorderSubtle, 6, 1, 0);

        RebuildGrid();
        RefreshPreview();
    }

    public override void _Process(double delta)
    {
        if (_searchDirty)
        {
            _searchDebounce -= delta;
            if (_searchDebounce <= 0)
            {
                _searchDirty = false;
                RebuildGrid();
            }
        }

        if (_pendingThumbTargets.Count == 0) return;
        LeaderPortraitRegistry.PumpReadyThumbs(4, (id, tex) =>
        {
            if (!_pendingThumbTargets.Remove(id, out var target)) return;
            if (tex == null || target.rect == null || !IsInstanceValid(target.rect)) return;
            target.rect.Texture = tex;
            if (target.fallbackLbl != null && IsInstanceValid(target.fallbackLbl))
                target.fallbackLbl.Visible = false;
        });
    }

    private void RebuildFilterBar()
    {
        if (_filterBar == null) return;
        foreach (var c in _filterBar.GetChildren()) c.QueueFree();

        AddFilterBtn($"全部 ({LeaderPortraitRegistry.All.Count})", "ALL");
        AddFilterBtn($"Live2D ({LeaderPortraitRegistry.BuiltInOriginals.Count})", "ORIGINAL");
        AddFilterBtn($"二代 Spine ({LeaderPortraitRegistry.Gen2SpineCount})", "SPINE2");
        AddFilterBtn($"一代 Spine ({LeaderPortraitRegistry.Gen1SpineCount})", "SPINE1");

        var search = new LineEdit
        {
            Text = _searchQuery,
            PlaceholderText = "搜索名称或编号（如 罗赛尔 / 1001）...",
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            CustomMinimumSize = new Vector2(160, 30),
        };
        search.TextChanged += txt =>
        {
            _searchQuery = (txt ?? "").Trim();
            _searchDirty = true;
            _searchDebounce = 0.12;
        };
        _filterBar.AddChild(search);

        var reloadBtn = new Button { Text = "↻ 热重载", CustomMinimumSize = new Vector2(82, 30) };
        SvWbTheme.StyleButton(reloadBtn, customAccent: SvWbTheme.AccentCyan);
        reloadBtn.Pressed += () =>
        {
            LeaderPortraitRegistry.Reload();
            RebuildFilterBar();
            RebuildGrid();
            RefreshPreview();
        };
        _filterBar.AddChild(reloadBtn);
    }

    private void AddFilterBtn(string text, string key)
    {
        bool active = _activeFilter == key;
        var b = new Button { Text = text, CustomMinimumSize = new Vector2(0, 30) };
        SvWbTheme.StyleButton(b, isPrimary: active, customAccent: active ? SvWbTheme.AccentGold : null);
        b.Pressed += () =>
        {
            _activeFilter = key;
            RebuildFilterBar();
            RebuildGrid();
        };
        _filterBar.AddChild(b);
    }

    private void RebuildGrid()
    {
        _pendingThumbTargets.Clear();
        _cardViews.Clear();
        foreach (var c in _grid.GetChildren()) c.QueueFree();

        // 1) 符合当前筛选条件的主战角色
        foreach (var def in LeaderPortraitRegistry.All)
        {
            if (_allowedLeaderIds != null && !_allowedLeaderIds.Contains(def.Id)) continue;
            if (_activeFilter == "ORIGINAL" && !def.IsBuiltInOriginal) continue;
            if (_activeFilter == "SPINE2" && !def.IsGen2Spine) continue;
            if (_activeFilter == "SPINE1" && !def.IsGen1Spine) continue;

            if (_searchQuery.Length > 0)
            {
                bool hit = def.DisplayNameZh.Contains(_searchQuery, StringComparison.OrdinalIgnoreCase)
                        || def.DisplayNameEn.Contains(_searchQuery, StringComparison.OrdinalIgnoreCase)
                        || def.ClassHintZh.Contains(_searchQuery, StringComparison.OrdinalIgnoreCase)
                        || def.Id.Contains(_searchQuery, StringComparison.OrdinalIgnoreCase);
                if (!hit) continue;
            }

            bool selected = string.Equals(_selectedId, def.Id, StringComparison.OrdinalIgnoreCase);
            string badge = "";
            Color badgeColor = SvWbTheme.TextMuted;
            if (def.HasLive2DModel && !string.IsNullOrEmpty(LeaderPortraitRegistry.ResolveLive2DModelPath(def.Id)))
            {
                badge = "Live2D";
                badgeColor = new Color("34D399");
            }
            else if (def.IsGen1Spine)
            {
                string rankTag = def.IsHighRank ? "★" : "";
                badge = string.IsNullOrEmpty(def.ClassHintZh) ? $"一代{rankTag}" : $"一代{rankTag}·{def.ClassHintZh}";
                badgeColor = def.IsHighRank ? new Color("F59E0B") : new Color("C084FC");
            }
            else if (def.HasSpineModel)
            {
                badge = string.IsNullOrEmpty(def.ClassHintZh) ? "二代" : $"二代·{def.ClassHintZh}";
                badgeColor = new Color("38BDF8");
            }

            _grid.AddChild(BuildCharacterCard(def.Id, def.DisplayNameZh, badge, badgeColor, selected));
        }

        // 2) 恢复默认职业纹章选项（仅在无搜索词且非纯 Spine 过滤时展示）
        if (_searchQuery.Length == 0 && _activeFilter != "SPINE2" && _activeFilter != "SPINE1")
        {
            bool noneSelected = string.IsNullOrEmpty(_selectedId);
            _grid.AddChild(BuildCharacterCard("", "默认职业纹章", "", SvWbTheme.TextMuted, noneSelected));
        }
    }

    private Control BuildCharacterCard(string id, string zhName, string badgeText, Color badgeColor, bool selected)
    {
        var card = new PanelContainer
        {
            CustomMinimumSize = new Vector2(128, 148),
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            MouseFilter = MouseFilterEnum.Stop,
        };
        card.AddThemeStyleboxOverride("panel", selected ? _cardSelectedStyle : _cardNormalStyle);

        var v = new VBoxContainer { MouseFilter = MouseFilterEnum.Ignore };
        v.AddThemeConstantOverride("separation", 4);
        card.AddChild(v);

        var thumbFrame = new PanelContainer
        {
            CustomMinimumSize = new Vector2(0, 102),
            SizeFlagsVertical = SizeFlags.ExpandFill,
            ClipContents = true,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        thumbFrame.AddThemeStyleboxOverride("panel", _thumbFrameStyle);
        v.AddChild(thumbFrame);

        if (!string.IsNullOrEmpty(id))
        {
            var rect = new TextureRect
            {
                ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
                StretchMode = TextureRect.StretchModeEnum.KeepAspectCovered,
                MouseFilter = MouseFilterEnum.Ignore,
            };
            rect.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
            thumbFrame.AddChild(rect);

            var fallbackLbl = new Label
            {
                Text = zhName.Length > 0 ? zhName.Substring(0, 1) : "?",
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                MouseFilter = MouseFilterEnum.Ignore,
            };
            fallbackLbl.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
            fallbackLbl.AddThemeFontSizeOverride("font_size", 24);
            fallbackLbl.AddThemeColorOverride("font_color", SvWbTheme.TextMuted);
            thumbFrame.AddChild(fallbackLbl);

            if (LeaderPortraitRegistry.TryGetCachedThumb(id, out var cached))
            {
                if (cached != null)
                {
                    rect.Texture = cached;
                    fallbackLbl.Visible = false;
                }
            }
            else
            {
                _pendingThumbTargets[id] = (rect, fallbackLbl);
                LeaderPortraitRegistry.RequestThumbAsync(id);
            }
        }
        else
        {
            var icon = new Label
            {
                Text = "纹",
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                MouseFilter = MouseFilterEnum.Ignore,
            };
            icon.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
            icon.AddThemeFontSizeOverride("font_size", 28);
            icon.AddThemeColorOverride("font_color", SvWbTheme.AccentGold);
            thumbFrame.AddChild(icon);
        }

        var row = new HBoxContainer { MouseFilter = MouseFilterEnum.Ignore };
        row.AddThemeConstantOverride("separation", 4);
        v.AddChild(row);

        var nm = new Label
        {
            Text = zhName,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            ClipText = true,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        nm.AddThemeFontSizeOverride("font_size", 12);
        nm.AddThemeColorOverride("font_color", selected ? new Color("FDE68A") : SvWbTheme.TextPrimary);
        row.AddChild(nm);

        if (!string.IsNullOrEmpty(badgeText))
        {
            var tag = new Label { Text = badgeText, MouseFilter = MouseFilterEnum.Ignore };
            tag.AddThemeFontSizeOverride("font_size", 10);
            tag.AddThemeColorOverride("font_color", badgeColor);
            row.AddChild(tag);
        }

        string capId = id;
        _cardViews[capId] = (card, nm);
        card.GuiInput += (InputEvent e) =>
        {
            if (e is InputEventMouseButton mb && mb.Pressed && mb.ButtonIndex == MouseButton.Left)
            {
                if (string.Equals(_selectedId, capId, StringComparison.OrdinalIgnoreCase)) return;
                string prevId = _selectedId;
                _selectedId = capId;
                ApplyCardSelectedStyle(prevId, false);
                ApplyCardSelectedStyle(_selectedId, true);
                RefreshPreview();
            }
        };

        return card;
    }

    private void ApplyCardSelectedStyle(string id, bool selected)
    {
        if (!_cardViews.TryGetValue(id ?? "", out var view)) return;
        if (view.card != null && IsInstanceValid(view.card))
            view.card.AddThemeStyleboxOverride("panel", selected ? _cardSelectedStyle : _cardNormalStyle);
        if (view.nameLbl != null && IsInstanceValid(view.nameLbl))
            view.nameLbl.AddThemeColorOverride("font_color", selected ? new Color("FDE68A") : SvWbTheme.TextPrimary);
    }

    private void RefreshPreview()
    {
        var def = LeaderPortraitRegistry.Find(_selectedId);
        if (def == null)
        {
            _previewTex.Texture = null;
            _previewPlaceholder.Text = "纹";
            _previewPlaceholder.Visible = true;
            _previewName.Text = "默认职业纹章";
            _previewBadge.Text = "";
            _previewHint.Text = "使用当前牌组职业的传统汉字纹章（无角色立绘）。";
            return;
        }

        var thumb = LeaderPortraitRegistry.GetLeaderPreviewThumb(def.Id);
        _previewTex.Texture = thumb;
        if (thumb != null)
        {
            _previewPlaceholder.Visible = false;
        }
        else
        {
            _previewPlaceholder.Text = def.DisplayNameZh.Length > 0 ? def.DisplayNameZh.Substring(0, 1) : "?";
            _previewPlaceholder.Visible = true;
        }

        _previewName.Text = $"{def.DisplayNameZh} ({def.DisplayNameEn})";
        if (def.HasLive2DModel && !string.IsNullOrEmpty(LeaderPortraitRegistry.ResolveLive2DModelPath(def.Id)))
        {
            _previewBadge.Text = "✦ Live2D 动态模型";
            _previewBadge.AddThemeColorOverride("font_color", new Color("34D399"));
            _previewHint.Text = "选人界面以轻量静态图预览；进入战斗后自动启用 Cubism Live2D 实时呼吸、眨眼与头发物理。";
        }
        else if (def.IsGen1Spine)
        {
            _previewBadge.Text = def.IsHighRank ? "★ 一代高阶 Spine 3.8" : "✦ 一代 Spine 3.8";
            _previewBadge.AddThemeColorOverride("font_color", def.IsHighRank ? new Color("F59E0B") : new Color("C084FC"));
            _previewHint.Text = "选人界面以轻量静态图预览；进入战斗后自动启用一代 Spine 实时骨骼待机、点击互动与手动进化演出。";
        }
        else if (def.HasSpineModel)
        {
            _previewBadge.Text = "✦ 二代 Spine 4.2";
            _previewBadge.AddThemeColorOverride("font_color", new Color("38BDF8"));
            _previewHint.Text = "选人界面以轻量静态图预览；进入战斗后自动启用二代 Spine 4.2 实时骨骼待机、点击互动与全屏手动进化演出。";
        }
        else
        {
            _previewBadge.Text = "静态立绘";
            _previewBadge.AddThemeColorOverride("font_color", SvWbTheme.TextMuted);
            _previewHint.Text = "高清静态立绘主战，支持外置进化视频热加载。";
        }
    }
}
