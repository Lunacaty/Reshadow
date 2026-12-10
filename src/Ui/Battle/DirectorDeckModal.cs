using System;
using System.Collections.Generic;
using Godot;
using ShadowverseFan.KernelV3.Core;
using ShadowverseFan.Ui.Bridge;
using ShadowverseFan.Ui.Theme;
using ShadowverseFan.Ui.Widgets;

namespace ShadowverseFan.Ui.Battle;

/// <summary>
/// 导演可视化调牌库与手牌弹窗：
///   - 牌库区按真实抽牌顺序列出全部剩余卡牌（顶部 3 张带金色 TOP #1/#2/#3 徽章）
///   - 左键点牌库卡：📌 置顶（下一张必抽）；右键点牌库卡：✋ 直接调入手牌
///   - 手牌区点击任意卡：↩ 放回牌库（方便精确复现录像的 4 张起手牌）
/// </summary>
public partial class DirectorDeckModal : Control
{
    public event Action OnChanged;
    public event Action OnClosed;

    private BattleSessionController _ctrl;
    private int _playerId;
    private string _playerName;
    private Label _headerLabel;
    private GridContainer _deckGrid;
    private HBoxContainer _handRow;
    private CardHoverTooltip _tooltip;

    public void Setup(BattleSessionController ctrl, int playerId, string playerName)
    {
        _ctrl = ctrl;
        _playerId = playerId;
        _playerName = string.IsNullOrWhiteSpace(playerName) ? $"玩家 {playerId}" : playerName;

        SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        ZIndex = 92;
        MouseFilter = MouseFilterEnum.Stop;

        var dim = new ColorRect { Color = new Color(0.02f, 0.03f, 0.07f, 0.78f) };
        dim.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        AddChild(dim);

        var margin = new MarginContainer();
        margin.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        margin.AddThemeConstantOverride("margin_left", 56);
        margin.AddThemeConstantOverride("margin_right", 56);
        margin.AddThemeConstantOverride("margin_top", 40);
        margin.AddThemeConstantOverride("margin_bottom", 40);
        AddChild(margin);

        var panel = new PanelContainer();
        panel.AddThemeStyleboxOverride("panel", SvWbTheme.MakePanelBox(
            new Color(0.08f, 0.11f, 0.18f, 0.97f),
            SvWbTheme.AccentGold, 14, 2, 16));
        margin.AddChild(panel);

        var root = new VBoxContainer();
        root.AddThemeConstantOverride("separation", 10);
        panel.AddChild(root);

        // 顶栏
        var top = new HBoxContainer();
        top.AddThemeConstantOverride("separation", 12);
        root.AddChild(top);

        _headerLabel = new Label { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        _headerLabel.AddThemeFontSizeOverride("font_size", 20);
        _headerLabel.AddThemeColorOverride("font_color", SvWbTheme.AccentGold);
        top.AddChild(_headerLabel);

        var closeBtn = new Button { Text = "✕ 完成关闭", CustomMinimumSize = new Vector2(116, 34) };
        SvWbTheme.StyleButton(closeBtn, isPrimary: true);
        closeBtn.Pressed += () =>
        {
            OnClosed?.Invoke();
            QueueFree();
        };
        top.AddChild(closeBtn);

        var tip = new Label
        {
            Text = "操作提示：左键点击牌库卡牌 = 📌 移至牌库顶（下一张必抽）  |  右键点击牌库卡牌 = ✋ 直接调入手牌  |  点击下方手牌 = ↩ 放回牌库",
        };
        tip.AddThemeFontSizeOverride("font_size", 13);
        tip.AddThemeColorOverride("font_color", SvWbTheme.AccentCyan);
        root.AddChild(tip);

        // 牌库滚动网格
        var deckScroll = new ScrollContainer { SizeFlagsVertical = SizeFlags.ExpandFill };
        root.AddChild(deckScroll);

        _deckGrid = new GridContainer { Columns = 8, SizeFlagsHorizontal = SizeFlags.ExpandFill };
        _deckGrid.AddThemeConstantOverride("h_separation", 10);
        _deckGrid.AddThemeConstantOverride("v_separation", 10);
        deckScroll.AddChild(_deckGrid);

        // 分割线 + 手牌区
        var handTitle = new Label { Text = "当前手牌（点击放回牌库）：" };
        handTitle.AddThemeFontSizeOverride("font_size", 14);
        handTitle.AddThemeColorOverride("font_color", SvWbTheme.AccentGold);
        root.AddChild(handTitle);

        var handScroll = new ScrollContainer { CustomMinimumSize = new Vector2(0, 152) };
        root.AddChild(handScroll);

        _handRow = new HBoxContainer();
        _handRow.AddThemeConstantOverride("separation", 8);
        handScroll.AddChild(_handRow);

        _tooltip = new CardHoverTooltip();
        _tooltip.ZIndex = 98;
        AddChild(_tooltip);

        Rebuild();
    }

    private void Rebuild()
    {
        if (_ctrl?.State == null) return;
        foreach (var ch in _deckGrid.GetChildren()) ch.QueueFree();
        foreach (var ch in _handRow.GetChildren()) ch.QueueFree();

        var p = _ctrl.State.Players[_playerId];
        _headerLabel.Text = $"🎬 {_playerName} 牌库与手牌编排  （牌库 {p.Deck.Count} 张 · 手牌 {p.Hand.Count} 张）";

        // 按真实牌库顺序展示（index 0 = 下一张抽到的牌）
        for (int i = 0; i < p.Deck.Count; i++)
        {
            var ent = p.Deck[i];
            if (ent?.Def == null) continue;
            var slot = new Control { CustomMinimumSize = new Vector2(114, 154) };
            var wd = new CardVisualWidget();
            wd.Setup(ent.Def, _ctrl.Store.CardPrinter, 0, 3, showCopyPips: false);
            wd.SetCardSize(112, 148);
            int cid = ent.Def.CardId;
            string cname = ent.Def.NameChs ?? ent.Def.Name ?? $"#{cid}";
            wd.OnLeftClick += _ =>
            {
                if (_ctrl.DirectorStackToTop(_playerId, cid, cname))
                {
                    Rebuild();
                    OnChanged?.Invoke();
                }
            };
            wd.OnRightClick += _ =>
            {
                if (_ctrl.DirectorDrawSpecific(_playerId, cid, cname))
                {
                    Rebuild();
                    OnChanged?.Invoke();
                }
            };
            wd.OnHoverEntered += (cd, cc) => _tooltip.ShowForCard(cd, _ctrl.Store.CardPrinter, cc);
            wd.OnHoverExited += _ => _tooltip.HideTooltip();
            slot.AddChild(wd);

            if (i < 3)
            {
                var badge = new PanelContainer
                {
                    Position = new Vector2(4, 4),
                    MouseFilter = MouseFilterEnum.Ignore,
                };
                badge.AddThemeStyleboxOverride("panel", SvWbTheme.MakePanelBox(
                    i == 0 ? new Color("B45309") : new Color("1E3A8A"),
                    SvWbTheme.AccentGold, 5, 1, 2));
                var lbl = new Label { Text = $"TOP #{i + 1}" };
                lbl.AddThemeFontSizeOverride("font_size", 11);
                lbl.AddThemeColorOverride("font_color", Colors.White);
                badge.AddChild(lbl);
                slot.AddChild(badge);
            }
            _deckGrid.AddChild(slot);
        }

        // 手牌行
        foreach (var h in p.Hand)
        {
            if (h?.Def == null) continue;
            var bound = h;
            var slot = new Control { CustomMinimumSize = new Vector2(104, 140) };
            var wd = new CardVisualWidget();
            wd.Setup(h.Def, _ctrl.Store.CardPrinter, 0, 3, showCopyPips: false);
            wd.SetCardSize(102, 134);
            wd.OnLeftClick += _ =>
            {
                if (_ctrl.DirectorReturnToDeck(_playerId, bound))
                {
                    Rebuild();
                    OnChanged?.Invoke();
                }
            };
            wd.OnHoverEntered += (cd, cc) => _tooltip.ShowForCard(cd, _ctrl.Store.CardPrinter, cc);
            wd.OnHoverExited += _ => _tooltip.HideTooltip();
            slot.AddChild(wd);
            _handRow.AddChild(slot);
        }
    }
}
