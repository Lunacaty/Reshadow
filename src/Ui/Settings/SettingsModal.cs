using System;
using Godot;
using ShadowverseFan.Ui.Theme;

namespace ShadowverseFan.Ui.Settings;

/// <summary>游戏设置弹窗：支持实时调节主音量、BGM 音量/静音、全屏与帧率。</summary>
public partial class SettingsModal : Control
{
    private GameSettings _settings;
    private Action _onChanged;

    private HSlider _masterSlider;
    private Label _masterVal;
    private HSlider _bgmSlider;
    private Label _bgmVal;
    private CheckBox _bgmMute;
    private CheckBox _fullscreenCheck;
    private CheckBox _vsyncCheck;
    private OptionButton _fpsOption;

    public void Boot(GameSettings settings, Action onChanged)
    {
        _settings = settings ?? new GameSettings();
        _onChanged = onChanged;
        SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        MouseFilter = MouseFilterEnum.Stop;
        ZIndex = 200;

        // 半透明遮罩（点击空白关闭）
        var backdrop = new ColorRect { Color = new Color(0.03f, 0.04f, 0.06f, 0.72f) };
        backdrop.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        backdrop.GuiInput += ev =>
        {
            if (ev is InputEventMouseButton mb && mb.Pressed && mb.ButtonIndex == MouseButton.Left)
                CloseAndSave();
        };
        AddChild(backdrop);

        var center = new CenterContainer();
        center.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        center.MouseFilter = MouseFilterEnum.Ignore;
        AddChild(center);

        var panel = new PanelContainer { CustomMinimumSize = new Vector2(540, 0) };
        panel.AddThemeStyleboxOverride("panel", SvWbTheme.MakePanelBox(
            SvWbTheme.BgSurface, SvWbTheme.AccentGold, 10, 1, 24));
        center.AddChild(panel);

        var root = new VBoxContainer();
        root.AddThemeConstantOverride("separation", 16);
        panel.AddChild(root);

        // 标题行
        var header = new HBoxContainer();
        root.AddChild(header);
        var title = new Label
        {
            Text = "游戏设置",
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
        };
        title.AddThemeFontSizeOverride("font_size", 22);
        title.AddThemeColorOverride("font_color", SvWbTheme.AccentGold);
        header.AddChild(title);

        var closeX = new Button { Text = "✕", CustomMinimumSize = new Vector2(34, 34) };
        SvWbTheme.StyleButton(closeX, isPrimary: false);
        closeX.Pressed += CloseAndSave;
        header.AddChild(closeX);

        root.AddChild(MakeDivider());

        // ── 音频设置 ──
        root.AddChild(MakeSectionTitle("音频"));

        (_masterSlider, _masterVal) = AddSliderRow(root, "主音量", _settings.MasterVolume, v =>
        {
            _settings.MasterVolume = (float)v;
            _masterVal.Text = $"{Mathf.RoundToInt(_settings.MasterVolume * 100)}%";
            _onChanged?.Invoke();
        });

        (_bgmSlider, _bgmVal) = AddSliderRow(root, "背景音乐（BGM）", _settings.BgmVolume, v =>
        {
            _settings.BgmVolume = (float)v;
            _bgmVal.Text = $"{Mathf.RoundToInt(_settings.BgmVolume * 100)}%";
            if (_settings.BgmVolume > 0.01f && _settings.BgmMuted)
            {
                _settings.BgmMuted = false;
                _bgmMute.SetPressedNoSignal(false);
            }
            _onChanged?.Invoke();
        });

        _bgmMute = new CheckBox
        {
            Text = "静音背景音乐",
            ButtonPressed = _settings.BgmMuted,
        };
        _bgmMute.AddThemeColorOverride("font_color", SvWbTheme.TextSecondary);
        _bgmMute.Toggled += on =>
        {
            _settings.BgmMuted = on;
            _onChanged?.Invoke();
        };
        root.AddChild(_bgmMute);

        root.AddChild(MakeDivider());

        // ── 画面与性能 ──
        root.AddChild(MakeSectionTitle("画面与性能"));

        _fullscreenCheck = new CheckBox
        {
            Text = "全屏显示",
            ButtonPressed = _settings.Fullscreen,
        };
        _fullscreenCheck.AddThemeColorOverride("font_color", SvWbTheme.TextPrimary);
        _fullscreenCheck.Toggled += on =>
        {
            _settings.Fullscreen = on;
            _onChanged?.Invoke();
        };
        root.AddChild(_fullscreenCheck);

        _vsyncCheck = new CheckBox
        {
            Text = "开启垂直同步（VSync，推荐）",
            ButtonPressed = _settings.VSync,
        };
        _vsyncCheck.AddThemeColorOverride("font_color", SvWbTheme.TextPrimary);
        _vsyncCheck.Toggled += on =>
        {
            _settings.VSync = on;
            _onChanged?.Invoke();
        };
        root.AddChild(_vsyncCheck);

        var fpsRow = new HBoxContainer();
        fpsRow.AddThemeConstantOverride("separation", 12);
        root.AddChild(fpsRow);
        var fpsLbl = new Label
        {
            Text = "帧率上限",
            CustomMinimumSize = new Vector2(140, 0),
        };
        fpsLbl.AddThemeColorOverride("font_color", SvWbTheme.TextPrimary);
        fpsRow.AddChild(fpsLbl);

        _fpsOption = new OptionButton { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        _fpsOption.AddItem("60 FPS（推荐）", 60);
        _fpsOption.AddItem("120 FPS", 120);
        _fpsOption.AddItem("不限制", 0);
        SelectFpsOption(_settings.MaxFps);
        _fpsOption.ItemSelected += idx =>
        {
            _settings.MaxFps = _fpsOption.GetItemId((int)idx);
            _onChanged?.Invoke();
        };
        fpsRow.AddChild(_fpsOption);

        root.AddChild(MakeDivider());

        // 底部按钮行
        var footer = new HBoxContainer();
        footer.AddThemeConstantOverride("separation", 12);
        root.AddChild(footer);

        var resetBtn = new Button { Text = "恢复默认", CustomMinimumSize = new Vector2(110, 38) };
        SvWbTheme.StyleButton(resetBtn, isPrimary: false);
        resetBtn.Pressed += () =>
        {
            _settings.ResetDefaults();
            SyncControls();
            _onChanged?.Invoke();
        };
        footer.AddChild(resetBtn);

        footer.AddChild(new Control { SizeFlagsHorizontal = SizeFlags.ExpandFill });

        var saveBtn = new Button { Text = "完成并保存", CustomMinimumSize = new Vector2(132, 38) };
        SvWbTheme.StyleButton(saveBtn, isPrimary: true);
        saveBtn.Pressed += CloseAndSave;
        footer.AddChild(saveBtn);
    }

    public override void _UnhandledInput(InputEvent ev)
    {
        if (ev is InputEventKey k && k.Pressed && !k.Echo && k.Keycode == Key.Escape)
        {
            GetViewport().SetInputAsHandled();
            CloseAndSave();
        }
    }

    private void SyncControls()
    {
        _masterSlider.SetValueNoSignal(_settings.MasterVolume);
        _masterVal.Text = $"{Mathf.RoundToInt(_settings.MasterVolume * 100)}%";
        _bgmSlider.SetValueNoSignal(_settings.BgmVolume);
        _bgmVal.Text = $"{Mathf.RoundToInt(_settings.BgmVolume * 100)}%";
        _bgmMute.SetPressedNoSignal(_settings.BgmMuted);
        _fullscreenCheck.SetPressedNoSignal(_settings.Fullscreen);
        _vsyncCheck.SetPressedNoSignal(_settings.VSync);
        SelectFpsOption(_settings.MaxFps);
    }

    private void SelectFpsOption(int fps)
    {
        int idx = fps switch { 120 => 1, 0 => 2, _ => 0 };
        _fpsOption.Select(idx);
    }

    private void CloseAndSave()
    {
        _settings.Save();
        QueueFree();
    }

    private static (HSlider Slider, Label ValueLabel) AddSliderRow(
        VBoxContainer host, string caption, float initial, Action<double> onChange)
    {
        var row = new HBoxContainer();
        row.AddThemeConstantOverride("separation", 12);
        host.AddChild(row);

        var lbl = new Label { Text = caption, CustomMinimumSize = new Vector2(140, 0) };
        lbl.AddThemeColorOverride("font_color", SvWbTheme.TextPrimary);
        row.AddChild(lbl);

        var slider = new HSlider
        {
            MinValue = 0.0,
            MaxValue = 1.0,
            Step = 0.01,
            Value = initial,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ShrinkCenter,
        };
        slider.ValueChanged += v => onChange(v);
        row.AddChild(slider);

        var val = new Label
        {
            Text = $"{Mathf.RoundToInt(initial * 100)}%",
            CustomMinimumSize = new Vector2(48, 0),
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        val.AddThemeColorOverride("font_color", SvWbTheme.AccentGold);
        row.AddChild(val);

        return (slider, val);
    }

    private static Label MakeSectionTitle(string text)
    {
        var l = new Label { Text = text };
        l.AddThemeFontSizeOverride("font_size", 15);
        l.AddThemeColorOverride("font_color", SvWbTheme.AccentGold);
        return l;
    }

    private static ColorRect MakeDivider() => new()
    {
        Color = new Color(SvWbTheme.BorderSubtle, 0.55f),
        CustomMinimumSize = new Vector2(0, 1),
    };
}
