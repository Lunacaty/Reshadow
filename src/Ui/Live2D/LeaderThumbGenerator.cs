using System;
using System.Collections.Generic;
using System.IO;
using Godot;
using ShadowverseFan.Ui.Spine;

namespace ShadowverseFan.Ui.Live2D;

/// <summary>
/// 批量离线静态预览图生成器（命令行 --gen-leader-thumbs 触发）：
///   · 在真实 Godot 渲染管线中逐一渲染全部主战者（Live2D / 静态立绘 / 二代 Spine / 一代 Spine），
///     输出 256×288 透明底直通 Alpha PNG 到 &lt;ContentPaths.Root&gt;/leaders/thumbs/&lt;safe_id&gt;.png；
///   · 选人界面直接读取这些静态图，彻底避免在选人列表/预览窗口实例化活模型造成卡顿与显存暴涨。
/// </summary>
public partial class LeaderThumbGenerator : Control
{
    private static readonly Vector2I ThumbSize = new(256, 288);

    private readonly List<LeaderCharacterDef> _queue = new();
    private string _outDir = "";
    private bool _skipExisting;
    private int _index;
    private int _generated;
    private int _skipped;
    private int _failed;

    private SpineViewportWidget _activeSpine;
    private Live2DViewportWidget _activeLive2D;
    private string _activeOutPath = "";
    private string _activeId = "";
    private int _waitFrames;

    public void Configure(bool skipExisting)
    {
        _skipExisting = skipExisting;
    }

    public override void _Ready()
    {
        SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        _outDir = LeaderPortraitRegistry.ThumbsDirectory;
        Directory.CreateDirectory(_outDir);

        _queue.AddRange(LeaderPortraitRegistry.All);
        GD.Print($"[ThumbGen] start: total={_queue.Count}, outDir={_outDir}, skipExisting={_skipExisting}");
        SetProcess(true);
    }

    public override void _Process(double delta)
    {
        // 1) 若当前有正在渲染的活模型，等待足够帧数后截帧保存并释放
        if (_activeSpine != null || _activeLive2D != null)
        {
            if (_waitFrames-- > 0) return;

            try
            {
                Image img = _activeSpine != null
                    ? _activeSpine.CaptureViewportImage()
                    : _activeLive2D.CaptureViewportImage();

                if (img != null && img.GetWidth() > 0 && img.GetHeight() > 0)
                {
                    UnpremultiplyToStraightAlpha(img);
                    var err = img.SavePng(_activeOutPath);
                    if (err == Error.Ok) _generated++;
                    else { _failed++; GD.PushWarning($"[ThumbGen] SavePng failed ({_activeId}): {err}"); }
                }
                else
                {
                    _failed++;
                    GD.PushWarning($"[ThumbGen] empty image for {_activeId}");
                }
            }
            catch (Exception ex)
            {
                _failed++;
                GD.PushWarning($"[ThumbGen] capture exception ({_activeId}): {ex.Message}");
            }

            CleanupActive();
            if ((_generated + _failed) % 20 == 0)
                SpineAssetCache.Clear();
            if (_index % 25 == 0 || _index >= _queue.Count)
                GD.Print($"[ThumbGen] progress {_index}/{_queue.Count} (gen={_generated}, skip={_skipped}, fail={_failed})");
            return;
        }

        // 2) 推进队列：静态立绘可立即同步生成，活模型挂载后交由下一轮帧渲染
        while (_index < _queue.Count)
        {
            var def = _queue[_index++];
            string outPath = Path.Combine(_outDir, LeaderPortraitRegistry.ThumbFileNameOf(def.Id));
            if (_skipExisting && File.Exists(outPath) && new FileInfo(outPath).Length > 256)
            {
                _skipped++;
                if (_index % 50 == 0)
                    GD.Print($"[ThumbGen] progress {_index}/{_queue.Count} (gen={_generated}, skip={_skipped}, fail={_failed})");
                continue;
            }

            // A) Live2D 主战
            if (def.HasLive2DModel)
            {
                string modelPath = LeaderPortraitRegistry.ResolveLive2DModelPath(def.Id);
                if (!string.IsNullOrEmpty(modelPath))
                {
                    var l2d = new Live2DViewportWidget { Size = ThumbSize };
                    l2d.ConfigureFraming(ThumbSize, def.MedallionZoom * 0.86f, def.MedallionOffsetY * 0.85f,
                        clipToArch: false, invertArchVertically: false, mouseLookEnabled: false, targetFps: 60f);
                    AddChild(l2d);
                    if (l2d.LoadModel(modelPath))
                    {
                        _activeLive2D = l2d;
                        _activeOutPath = outPath;
                        _activeId = def.Id;
                        _waitFrames = 4;
                        return;
                    }
                    l2d.QueueFree();
                }
            }

            // B) Spine 主战（二代 4.2 + 一代 3.8.97）
            if (def.HasSpineModel)
            {
                var sp = new SpineViewportWidget { Size = ThumbSize };
                sp.ConfigureFraming(ThumbSize, medallionFraming: true, clipToArch: false,
                    invertArchVertically: false, targetFps: 60f);
                AddChild(sp);
                if (sp.LoadModel(def.SpineSkelPath, def.SpineAtlasPath, isGen1: def.IsGen1Spine, flipX: false))
                {
                    _activeSpine = sp;
                    _activeOutPath = outPath;
                    _activeId = def.Id;
                    _waitFrames = 3;
                    return;
                }
                sp.QueueFree();
                _failed++;
                continue;
            }

            // C) 纯静态立绘主战：直接缩放裁剪保存
            if (!string.IsNullOrWhiteSpace(def.StaticPortraitPath) && File.Exists(def.StaticPortraitPath))
            {
                if (GenerateStaticThumb(def.StaticPortraitPath, outPath)) _generated++;
                else _failed++;
                continue;
            }

            _failed++;
        }

        // 3) 全部完成
        SpineAssetCache.Clear();
        GD.Print($"[ThumbGen] DONE: total={_queue.Count}, gen={_generated}, skip={_skipped}, fail={_failed}");
        SetProcess(false);
        GetTree().Quit(0);
    }

    private void CleanupActive()
    {
        if (_activeSpine != null && IsInstanceValid(_activeSpine))
        {
            _activeSpine.UnloadModel();
            _activeSpine.QueueFree();
        }
        _activeSpine = null;

        if (_activeLive2D != null && IsInstanceValid(_activeLive2D))
        {
            _activeLive2D.UnloadModel();
            _activeLive2D.QueueFree();
        }
        _activeLive2D = null;
        _activeOutPath = "";
        _activeId = "";
    }

    private static bool GenerateStaticThumb(string srcPath, string outPath)
    {
        try
        {
            byte[] bytes = File.ReadAllBytes(srcPath);
            using var img = new Image();
            if (img.LoadPngFromBuffer(bytes) != Error.Ok) return false;
            int w = img.GetWidth(), h = img.GetHeight();
            if (w <= 0 || h <= 0) return false;

            // 居中偏上裁剪为 256:288 比例再缩放
            float targetAspect = (float)ThumbSize.X / ThumbSize.Y;
            float srcAspect = (float)w / h;
            int cw = w, ch = h, cx = 0, cy = 0;
            if (srcAspect > targetAspect)
            {
                cw = Math.Max(1, (int)(h * targetAspect));
                cx = (w - cw) / 2;
            }
            else
            {
                ch = Math.Max(1, (int)(w / targetAspect));
                cy = Math.Min(h - ch, (int)(h * 0.04f));
            }
            using var cropped = img.GetRegion(new Rect2I(cx, cy, cw, ch));
            cropped.Resize(ThumbSize.X, ThumbSize.Y, Image.Interpolation.Lanczos);
            return cropped.SavePng(outPath) == Error.Ok;
        }
        catch { return false; }
    }

    /// <summary>
    /// 将 Godot TransparentBg SubViewport 导出的预乘 Alpha 图像反预乘为标准直通 Alpha PNG，
    /// 确保普通 TextureRect 显示时边缘与半透明发丝零发暗、零黑边。
    /// </summary>
    private static void UnpremultiplyToStraightAlpha(Image img)
    {
        if (img.GetFormat() != Image.Format.Rgba8)
            img.Convert(Image.Format.Rgba8);

        byte[] data = img.GetData();
        int len = data.Length;
        for (int i = 0; i < len; i += 4)
        {
            byte r = data[i];
            byte g = data[i + 1];
            byte b = data[i + 2];
            byte a = data[i + 3];
            if (a == 0)
            {
                // 纯加法发光像素（rgb > 0, a == 0）保留柔和可见 alpha，否则清零
                byte maxRgb = r > g ? (r > b ? r : b) : (g > b ? g : b);
                if (maxRgb > 2)
                {
                    data[i + 3] = maxRgb;
                    data[i] = (byte)Math.Min(255, r * 255 / maxRgb);
                    data[i + 1] = (byte)Math.Min(255, g * 255 / maxRgb);
                    data[i + 2] = (byte)Math.Min(255, b * 255 / maxRgb);
                }
                else
                {
                    data[i] = 0;
                    data[i + 1] = 0;
                    data[i + 2] = 0;
                }
            }
            else if (a < 255)
            {
                data[i] = (byte)Math.Min(255, (r * 255 + (a >> 1)) / a);
                data[i + 1] = (byte)Math.Min(255, (g * 255 + (a >> 1)) / a);
                data[i + 2] = (byte)Math.Min(255, (b * 255 + (a >> 1)) / a);
            }
        }
        img.SetData(img.GetWidth(), img.GetHeight(), false, Image.Format.Rgba8, data);
    }
}
