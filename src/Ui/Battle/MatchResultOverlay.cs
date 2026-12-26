using System;
using Godot;
using ShadowverseFan.Ui.Bridge;
using ShadowverseFan.Ui.Theme;

namespace ShadowverseFan.Ui.Battle;

/// <summary>
/// 终局胜负结算浮层：VICTORY（璀璨金）/ DEFEAT（深绯红）。
/// 提供 [再战一局] 与 [返回牌组一览] 两个出口。
/// </summary>
public partial class MatchResultOverlay : Control
{
    public event Action OnRematch;
    public event Action OnBackToDecks;
    public event Action<Action<string>> OnSaveReplay;

    public void Setup(bool isVictory, int turnCount, bool isNetworkMatch = false)
    {
        SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        MouseFilter = MouseFilterEnum.Stop;
        ZIndex = 85;

        var dim = new ColorRect
        {
            Color = isVictory ? new Color(0.04f, 0.06f, 0.10f, 0.82f)
                              : new Color(0.10f, 0.02f, 0.03f, 0.85f),
        };
        dim.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        AddChild(dim);

        Color accent = isVictory ? new Color("FDE047") : new Color("DC2626");

        var panel = new PanelContainer();
        AddChild(panel);
        panel.SetAnchorsPreset(LayoutPreset.TopLeft);
        SvWbTheme.KeepCentered(this, panel, new Vector2(560, 320));
        panel.AddThemeStyleboxOverride("panel", SvWbTheme.MakePanelBox(
            isVictory ? new Color(0.10f, 0.09f, 0.04f, 0.96f)
                      : new Color(0.12f, 0.04f, 0.05f, 0.96f),
            accent, 14, 3, 20));

        var v = new VBoxContainer();
        v.AddThemeConstantOverride("separation", 14);
        v.Alignment = BoxContainer.AlignmentMode.Center;
        panel.AddChild(v);

        var main = new Label
        {
            Text = isVictory ? "VICTORY" : "DEFEAT",
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        main.AddThemeFontSizeOverride("font_size", 52);
        main.AddThemeColorOverride("font_color", accent);
        main.AddThemeColorOverride("font_outline_color", new Color("271510"));
        main.AddThemeConstantOverride("outline_size", 5);
        v.AddChild(main);

        // The artwork frames the title only; it does not add a layout row or intercept input.
        if (SunCourt.FlowArt("05_result_laurel") is { } laurel)
        {
            var frame = new TextureRect
            {
                Texture = laurel,
                ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
                StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered,
                MouseFilter = MouseFilterEnum.Ignore,
                ShowBehindParent = true,
                Modulate = isVictory ? Colors.White : new Color(0.80f, 0.54f, 0.48f, 0.72f),
            };
            main.AddChild(frame);
            frame.SetAnchorsAndOffsetsPreset(LayoutPreset.Center);
            frame.OffsetLeft = -188f;
            frame.OffsetRight = 188f;
            frame.OffsetTop = -119f;
            frame.OffsetBottom = 69f;
        }

        var sub = new Label
        {
            Text = isVictory ? "胜  利" : "败  北",
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        sub.AddThemeFontSizeOverride("font_size", 22);
        sub.AddThemeColorOverride("font_color", Colors.White);
        v.AddChild(sub);

        var turns = new Label
        {
            Text = "共 " + turnCount + " 回合",
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        turns.AddThemeFontSizeOverride("font_size", 13);
        turns.AddThemeColorOverride("font_color", SvWbTheme.TextMuted);
        v.AddChild(turns);

        var row = new HBoxContainer { Alignment = BoxContainer.AlignmentMode.Center };
        row.AddThemeConstantOverride("separation", 16);
        v.AddChild(row);

        if (!isNetworkMatch)
        {
            var rematch = new Button { Text = "⚔ 再战一局", CustomMinimumSize = new Vector2(160, 46) };
            SvWbTheme.StyleButton(rematch, isPrimary: true, customAccent: accent);
            rematch.Pressed += () => OnRematch?.Invoke();
            row.AddChild(rematch);

            var saveBtn = new Button { Text = "💾 保存回放", CustomMinimumSize = new Vector2(150, 46) };
            SvWbTheme.StyleButton(saveBtn, isPrimary: false);
            saveBtn.Pressed += () =>
            {
                saveBtn.Disabled = true;
                OnSaveReplay?.Invoke(msg =>
                {
                    saveBtn.Text = string.IsNullOrEmpty(msg) ? "✓ 已保存回放" : msg;
                });
            };
            row.AddChild(saveBtn);
        }

        var back = new Button
        {
            Text = isNetworkMatch ? "← 返回主菜单" : "← 返回主菜单",
            CustomMinimumSize = new Vector2(160, 46)
        };
        SvWbTheme.StyleButton(back, isPrimary: isNetworkMatch, customAccent: isNetworkMatch ? accent : null);
        back.Pressed += () => OnBackToDecks?.Invoke();
        row.AddChild(back);
    }
}