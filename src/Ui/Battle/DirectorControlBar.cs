using System;
using Godot;
using ShadowverseFan.Ui.Theme;

namespace ShadowverseFan.Ui.Battle;

/// <summary>
/// 导演编排模式控制栏：开局定制确认、双边牌库置顶/调牌、视角切换、无限撤销、AI 建议、一键保存标准回放。
/// </summary>
public partial class DirectorControlBar : PanelContainer
{
    public event Action OnStartMatch;
    public event Action<int> OnOpenDeckEditor;
    public event Action OnTogglePerspective;
    public event Action OnUndo;
    public event Action OnAskAiHint;
    public event Action OnSaveReplay;
    public event Action OnExit;

    private Button _startBtn;
    private Button _saveBtn;
    private Label _statusLabel;

    public void Setup(string p0Name, string p1Name)
    {
        ZIndex = 76;
        MouseFilter = MouseFilterEnum.Stop;
        AddThemeStyleboxOverride("panel", SvWbTheme.MakePanelBox(
            new Color(0.06f, 0.08f, 0.14f, 0.94f),
            SvWbTheme.AccentGold, 10, 2, 8));

        var root = new VBoxContainer();
        root.AddThemeConstantOverride("separation", 5);
        AddChild(root);

        var row1 = new HBoxContainer();
        row1.AddThemeConstantOverride("separation", 6);
        root.AddChild(row1);

        _startBtn = MakeBtn("▶ 开始第 1 回合", 124, primary: true);
        _startBtn.Pressed += () => OnStartMatch?.Invoke();
        row1.AddChild(_startBtn);

        var deck0Btn = MakeBtn($"🎴 调牌库:{Trunc(p0Name, 5)}", 122);
        deck0Btn.Pressed += () => OnOpenDeckEditor?.Invoke(0);
        row1.AddChild(deck0Btn);

        var deck1Btn = MakeBtn($"🎴 调牌库:{Trunc(p1Name, 5)}", 122);
        deck1Btn.Pressed += () => OnOpenDeckEditor?.Invoke(1);
        row1.AddChild(deck1Btn);

        var flipBtn = MakeBtn("🔄 换视角", 82);
        flipBtn.Pressed += () => OnTogglePerspective?.Invoke();
        row1.AddChild(flipBtn);

        var undoBtn = MakeBtn("↩ 撤销", 74);
        undoBtn.Pressed += () => OnUndo?.Invoke();
        row1.AddChild(undoBtn);

        var aiBtn = MakeBtn("💡 问 AI", 76);
        aiBtn.Pressed += () => OnAskAiHint?.Invoke();
        row1.AddChild(aiBtn);

        _saveBtn = MakeBtn("💾 保存回放", 96, primary: true);
        _saveBtn.Pressed += () => OnSaveReplay?.Invoke();
        row1.AddChild(_saveBtn);

        var exitBtn = MakeBtn("✕ 退出", 66);
        exitBtn.Pressed += () => OnExit?.Invoke();
        row1.AddChild(exitBtn);

        _statusLabel = new Label
        {
            Text = "🎬 导演准备阶段：可先点「调牌库」定制双方起手 4 张牌，再点「▶ 开始第 1 回合」",
            ClipText = true,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
        };
        _statusLabel.AddThemeFontSizeOverride("font_size", 12);
        _statusLabel.AddThemeColorOverride("font_color", new Color("E2E8F0"));
        root.AddChild(_statusLabel);
    }

    public void UpdateState(bool inMulligan, int activePlayer, int viewPlayer, string p0Name, string p1Name, int recordedSteps, string customHint = null)
    {
        if (_startBtn != null) _startBtn.Visible = inMulligan;
        if (_statusLabel == null) return;
        if (!string.IsNullOrWhiteSpace(customHint))
        {
            _statusLabel.Text = customHint;
            return;
        }
        string viewName = viewPlayer == 0 ? p0Name : p1Name;
        string actName = activePlayer == 0 ? p0Name : p1Name;
        _statusLabel.Text = inMulligan
            ? $"🎬 准备阶段（已录 {recordedSteps} 步）· 点「调牌库」可精确设定双方起手与抽牌序"
            : $"🎬 当前回合：{actName}  |  当前操作视角：{viewName}  |  已录制 {recordedSteps} 步";
    }

    public void SetSaveButtonText(string txt)
    {
        if (_saveBtn != null && IsInstanceValid(_saveBtn)) _saveBtn.Text = txt;
    }

    public void LayoutAt(Vector2 viewportSize)
    {
        float w = Math.Min(860f, Math.Max(680f, viewportSize.X - 300f));
        Size = new Vector2(w, 72f);
        Position = new Vector2((viewportSize.X - w) * 0.5f, 8f);
    }

    private static Button MakeBtn(string text, float minW, bool primary = false)
    {
        var b = new Button { Text = text, CustomMinimumSize = new Vector2(minW, 30) };
        b.AddThemeFontSizeOverride("font_size", 12);
        SvWbTheme.StyleButton(b, isPrimary: primary);
        return b;
    }

    private static string Trunc(string s, int max)
        => string.IsNullOrEmpty(s) ? "玩家" : (s.Length <= max ? s : s[..max] + "…");
}
