using System;
using System.IO;
using System.Text.Json;
using Godot;

namespace ShadowverseFan.Ui.Settings;

/// <summary>游戏全局设置（持久化至 user://reshadow_settings.json）。</summary>
public sealed class GameSettings
{
    public float MasterVolume { get; set; } = 1.0f;
    public float BgmVolume { get; set; } = 0.70f;
    public bool BgmMuted { get; set; } = false;
    public bool Fullscreen { get; set; } = false;
    public bool VSync { get; set; } = true;
    public int MaxFps { get; set; } = 60;

    private static string SettingsPath => ProjectSettings.GlobalizePath("user://reshadow_settings.json");

    public static GameSettings Load()
    {
        try
        {
            string p = SettingsPath;
            if (File.Exists(p))
            {
                var loaded = JsonSerializer.Deserialize<GameSettings>(File.ReadAllText(p));
                if (loaded != null)
                {
                    loaded.MasterVolume = Math.Clamp(loaded.MasterVolume, 0f, 1f);
                    loaded.BgmVolume = Math.Clamp(loaded.BgmVolume, 0f, 1f);
                    if (loaded.MaxFps is not (0 or 60 or 120)) loaded.MaxFps = 60;
                    return loaded;
                }
            }
        }
        catch (Exception ex)
        {
            GD.PushWarning($"[Settings] load failed, using defaults: {ex.Message}");
        }
        return new GameSettings();
    }

    public void Save()
    {
        try
        {
            string p = SettingsPath;
            string dir = Path.GetDirectoryName(p);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var opts = new JsonSerializerOptions { WriteIndented = true };
            File.WriteAllText(p, JsonSerializer.Serialize(this, opts));
        }
        catch (Exception ex)
        {
            GD.PushWarning($"[Settings] save failed: {ex.Message}");
        }
    }

    public void ResetDefaults()
    {
        MasterVolume = 1.0f;
        BgmVolume = 0.70f;
        BgmMuted = false;
        Fullscreen = false;
        VSync = true;
        MaxFps = 60;
    }

    public void ApplyAudio(AudioStreamPlayer bgmPlayer)
    {
        try
        {
            int masterIdx = AudioServer.GetBusIndex("Master");
            if (masterIdx >= 0)
            {
                bool muted = MasterVolume <= 0.001f;
                AudioServer.SetBusMute(masterIdx, muted);
                if (!muted)
                    AudioServer.SetBusVolumeDb(masterIdx, Mathf.LinearToDb(MasterVolume));
            }
        }
        catch { }

        if (bgmPlayer != null && GodotObject.IsInstanceValid(bgmPlayer))
        {
            bool silent = BgmMuted || BgmVolume <= 0.001f;
            bgmPlayer.StreamPaused = silent;
            if (!silent)
            {
                // 100% BGM 对应 -4 dB，70% 约 -7 dB，柔和耐听不炸耳
                bgmPlayer.VolumeDb = Mathf.LinearToDb(BgmVolume) - 4f;
                if (!bgmPlayer.Playing && bgmPlayer.Stream != null)
                    bgmPlayer.Play();
            }
        }
    }

    public void ApplyDisplay(bool allowWindowMode = true)
    {
        if (DisplayServer.GetName() == "headless") return;
        try
        {
            DisplayServer.WindowSetVsyncMode(VSync
                ? DisplayServer.VSyncMode.Enabled
                : DisplayServer.VSyncMode.Disabled);
            Engine.MaxFps = MaxFps;

            if (allowWindowMode)
            {
                var curMode = DisplayServer.WindowGetMode();
                var target = Fullscreen
                    ? DisplayServer.WindowMode.Fullscreen
                    : DisplayServer.WindowMode.Windowed;
                if (curMode != target)
                    DisplayServer.WindowSetMode(target);
            }
        }
        catch (Exception ex)
        {
            GD.PushWarning($"[Settings] apply display failed: {ex.Message}");
        }
    }
}
