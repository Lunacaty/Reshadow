using System;
using Godot;
using ShadowverseFan.Ui.Theme;

namespace ShadowverseFan.Ui.Battle;

/// <summary>
/// 回放模式控制浮条：播放/暂停、倍速、单步前进/后退、进度条跳转、上帝视角明牌、随时接管对弈。
/// </summary>
public partial class ReplayControlBar : PanelContainer
{
    public event Action OnTogglePlay;
    public event Action OnStepBack;
    public event Action OnStepForward;
    public event Action<int> OnSeek;
    public event Action<float> OnSpeedChanged;
    public event Action<bool> OnGodViewToggled;
    public event Action<int> OnTakeOver;
    public event Action OnExit;

    private Button _playBtn;
    private Button _speedBtn;
    private Button _godBtn;
    private HSlider _slider;
    private Label _stepLabel;
    private Label _summaryLabel;
    private bool _suppressSlider;
    private bool _isPlaying;
    private bool _godView = true;
    private int _speedIdx;
    private static readonly float[] Speeds = { 1.0f, 2.0f, 3.0f };

    public void Setup(string p0Label, string p1Label, int totalSteps)
    {
        ZIndex = 75;
        MouseFilter = MouseFilterEnum.Stop;
        AddThemeStyleboxOverride("panel", SvWbTheme.MakePanelBox(
            new Color(0.06f, 0.08f, 0.14f, 0.94f),
            SvWbTheme.AccentGold, 10, 2, 10));

        var root = new VBoxContainer();
        root.AddThemeConstantOverride("separation", 6);
        AddChild(root);

        // 第一行：播放控制 + 接管按钮
        var row1 = new HBoxContainer();
        row1.AddThemeConstantOverride("separation", 6);
        root.AddChild(row1);

        var prevBtn = MakeBtn("⏮ 上步", 76);
        prevBtn.Pressed += () => OnStepBack?.Invoke();
        row1.AddChild(prevBtn);

        _playBtn = MakeBtn("▶ 播放", 82, primary: true);
        _playBtn.Pressed += () => OnTogglePlay?.Invoke();
        row1.AddChild(_playBtn);

        var nextBtn = MakeBtn("下步 ⏭", 76);
        nextBtn.Pressed += () => OnStepForward?.Invoke();
        row1.AddChild(nextBtn);

        _speedBtn = MakeBtn("1x", 48);
        _speedBtn.Pressed += () =>
        {
            _speedIdx = (_speedIdx + 1) % Speeds.Length;
            _speedBtn.Text = $"{Speeds[_speedIdx]:0}x";
            OnSpeedChanged?.Invoke(Speeds[_speedIdx]);
        };
        row1.AddChild(_speedBtn);

        _godBtn = MakeBtn("👁 明牌:开", 94);
        _godBtn.Pressed += () =>
        {
            _godView = !_godView;
            _godBtn.Text = _godView ? "👁 明牌:开" : "👁 明牌:关";
            OnGodViewToggled?.Invoke(_godView);
        };
        row1.AddChild(_godBtn);

        var sep = new Control { CustomMinimumSize = new Vector2(8, 1), SizeFlagsHorizontal = SizeFlags.ExpandFill };
        row1.AddChild(sep);

        var take0 = MakeBtn($"🎮 接管:{Trunc(p0Label, 6)}", 130, primary: true);
        take0.Pressed += () => OnTakeOver?.Invoke(0);
        row1.AddChild(take0);

        var take1 = MakeBtn($"🎮 接管:{Trunc(p1Label, 6)}", 130);
        take1.Pressed += () => OnTakeOver?.Invoke(1);
        row1.AddChild(take1);

        var exitBtn = MakeBtn("✕ 退出", 70);
        exitBtn.Pressed += () => OnExit?.Invoke();
        row1.AddChild(exitBtn);

        // 第二行：进度条 + 步数 + 中文动作摘要
        var row2 = new HBoxContainer();
        row2.AddThemeConstantOverride("separation", 10);
        root.AddChild(row2);

        _stepLabel = new Label { Text = $"0 / {totalSteps}", CustomMinimumSize = new Vector2(76, 0) };
        _stepLabel.AddThemeFontSizeOverride("font_size", 12);
        _stepLabel.AddThemeColorOverride("font_color", SvWbTheme.AccentGold);
        row2.AddChild(_stepLabel);

        _slider = new HSlider
        {
            MinValue = 0,
            MaxValue = Math.Max(1, totalSteps),
            Step = 1,
            Value = 0,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            CustomMinimumSize = new Vector2(220, 20),
        };
        _slider.ValueChanged += v =>
        {
            if (_suppressSlider) return;
            OnSeek?.Invoke((int)Math.Round(v));
        };
        row2.AddChild(_slider);

        _summaryLabel = new Label
        {
            Text = "开局准备",
            CustomMinimumSize = new Vector2(280, 0),
            ClipText = true,
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        _summaryLabel.AddThemeFontSizeOverride("font_size", 12);
        _summaryLabel.AddThemeColorOverride("font_color", Colors.White);
        row2.AddChild(_summaryLabel);
    }

    public void UpdateState(int currentStep, int totalSteps, bool isPlaying, string summary)
    {
        _isPlaying = isPlaying;
        if (_playBtn != null) _playBtn.Text = _isPlaying ? "⏸ 暂停" : "▶ 播放";
        if (_stepLabel != null) _stepLabel.Text = $"{currentStep} / {totalSteps}";
        if (_summaryLabel != null && !string.IsNullOrEmpty(summary)) _summaryLabel.Text = summary;
        if (_slider != null)
        {
            _suppressSlider = true;
            _slider.MaxValue = Math.Max(1, totalSteps);
            _slider.Value = Math.Clamp(currentStep, 0, Math.Max(1, totalSteps));
            _suppressSlider = false;
        }
    }

    private static Button MakeBtn(string text, float minW, bool primary = false)
    {
        var b = new Button { Text = text, CustomMinimumSize = new Vector2(minW, 32) };
        SvWbTheme.StyleButton(b, isPrimary: primary);
        b.AddThemeFontSizeOverride("font_size", 12);
        return b;
    }

    private static string Trunc(string s, int max)
        => string.IsNullOrEmpty(s) ? "玩家" : (s.Length <= max ? s : s[..max]);
}
