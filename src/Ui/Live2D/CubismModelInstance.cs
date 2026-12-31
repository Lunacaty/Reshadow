using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using Godot;

namespace ShadowverseFan.Ui.Live2D;

/// <summary>
/// 单个 Live2D Cubism 模型运行时实例：
///   · 负责对齐内存分配/释放 (.moc3 + csmModel)
///   · 加载 model3.json、physics3.json 与贴图集
///   · 驱动自然待机动画（呼吸、随机眨眼、头部/身体轻缓微晃、视线微动、点击微反应）
///   · 运行 physics3.json 物理模拟并调用 csmUpdateModel()
/// </summary>
public sealed unsafe class CubismModelInstance : IDisposable
{
    private void* _mocBuffer;
    private void* _modelBuffer;
    private IntPtr _moc;
    private IntPtr _model;
    private bool _disposed;

    private readonly Dictionary<string, int> _paramIndices = new(StringComparer.Ordinal);
    private readonly List<int> _eyeBlinkParamIndices = new();
    private readonly List<Texture2D> _textures = new();
    private CubismPhysicsEngine _physics;

    // 动画状态
    private float _elapsed;
    private float _blinkTimer;
    private float _blinkPhase;     // 0=睁眼, >0 正在眨眼
    private bool _doubleBlinkPending;
    private float _lookTargetX;
    private float _lookTargetY;
    private float _lookCurX;
    private float _lookCurY;
    private float _tapImpulse;
    private readonly Random _rng;

    // 常用参数索引缓存
    private int _idxAngleX = -1, _idxAngleY = -1, _idxAngleZ = -1;
    private int _idxBodyX = -1, _idxBodyY = -1, _idxBodyZ = -1;
    private int _idxEyeBallX = -1, _idxEyeBallY = -1;
    private int _idxBreath = -1;
    private int _idxMouthOpenY = -1;
    private int _idxEyeLSmile = -1, _idxEyeRSmile = -1;

    // 前发/刘海、胸前侧发、后发/马尾物理输出参数索引（兼容多套命名规范）
    private readonly List<(int Index, float PhaseLag, float AmpRatio)> _hairBreezeParams = new();

    public IntPtr ModelPtr => _model;
    public Vector2 CanvasSizeInPixels { get; private set; }
    public Vector2 CanvasOriginInPixels { get; private set; }
    public float PixelsPerUnit { get; private set; } = 1000f;
    public float CanvasWidthUnits => PixelsPerUnit > 1e-4f ? CanvasSizeInPixels.X / PixelsPerUnit : 2f;
    public float CanvasHeightUnits => PixelsPerUnit > 1e-4f ? CanvasSizeInPixels.Y / PixelsPerUnit : 2f;
    public int DrawableCount { get; private set; }
    public IReadOnlyList<Texture2D> Textures => _textures;
    public bool IsValid => !_disposed && _model != IntPtr.Zero;

    private CubismModelInstance(int seed)
    {
        _rng = new Random(seed);
        _blinkTimer = 1.6f + (float)_rng.NextDouble() * 2.5f;
    }

    public static CubismModelInstance TryLoad(string model3JsonPath, int? seed = null)
    {
        if (string.IsNullOrWhiteSpace(model3JsonPath) || !File.Exists(model3JsonPath))
            return null;
        if (!CubismCoreNative.TryEnsureLoaded())
            return null;

        string dir = Path.GetDirectoryName(model3JsonPath) ?? "";
        CubismModelInstance inst = null;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(model3JsonPath));
            var root = doc.RootElement;
            if (!root.TryGetProperty("FileReferences", out var fileRefs))
                return null;

            string mocRel = fileRefs.TryGetProperty("Moc", out var mocEl) ? (mocEl.GetString() ?? "") : "";
            string mocPath = Path.Combine(dir, mocRel);
            if (!File.Exists(mocPath)) return null;

            byte[] mocBytes = File.ReadAllBytes(mocPath);
            if (mocBytes.Length == 0) return null;

            inst = new CubismModelInstance(seed ?? HashCode.Combine(model3JsonPath, System.Environment.TickCount));

            // 64-byte 对齐分配 moc3 内存
            inst._mocBuffer = NativeMemory.AlignedAlloc((nuint)mocBytes.Length, CubismCoreNative.AlignofMoc);
            Marshal.Copy(mocBytes, 0, (IntPtr)inst._mocBuffer, mocBytes.Length);

            inst._moc = CubismCoreNative.csmReviveMocInPlace(inst._mocBuffer, (uint)mocBytes.Length);
            if (inst._moc == IntPtr.Zero)
            {
                inst.Dispose();
                return null;
            }

            uint modelSize = CubismCoreNative.csmGetSizeofModel(inst._moc);
            if (modelSize == 0)
            {
                inst.Dispose();
                return null;
            }

            // 16-byte 对齐分配 model 内存
            inst._modelBuffer = NativeMemory.AlignedAlloc(modelSize, CubismCoreNative.AlignofModel);
            inst._model = CubismCoreNative.csmInitializeModelInPlace(inst._moc, inst._modelBuffer, modelSize);
            if (inst._model == IntPtr.Zero)
            {
                inst.Dispose();
                return null;
            }

            CubismCoreNative.csmReadCanvasInfo(inst._model, out var sizePx, out var originPx, out float ppu);
            inst.CanvasSizeInPixels = new Vector2(sizePx.X, sizePx.Y);
            inst.CanvasOriginInPixels = new Vector2(originPx.X, originPx.Y);
            inst.PixelsPerUnit = ppu > 1e-4f ? ppu : 1000f;
            inst.DrawableCount = CubismCoreNative.csmGetDrawableCount(inst._model);

            // 构建参数索引表
            int paramCount = CubismCoreNative.csmGetParameterCount(inst._model);
            byte** paramIds = CubismCoreNative.csmGetParameterIds(inst._model);
            for (int i = 0; i < paramCount; i++)
            {
                string id = Marshal.PtrToStringUTF8((IntPtr)paramIds[i]) ?? "";
                if (id.Length > 0 && !inst._paramIndices.ContainsKey(id))
                    inst._paramIndices[id] = i;
            }
            inst.CacheStandardParameterIndices();

            // 读取 EyeBlink 参数组
            if (root.TryGetProperty("Groups", out var groups) && groups.ValueKind == JsonValueKind.Array)
            {
                foreach (var g in groups.EnumerateArray())
                {
                    string gName = g.TryGetProperty("Name", out var gn) ? (gn.GetString() ?? "") : "";
                    if (!string.Equals(gName, "EyeBlink", StringComparison.OrdinalIgnoreCase)) continue;
                    if (!g.TryGetProperty("Ids", out var ids) || ids.ValueKind != JsonValueKind.Array) continue;
                    foreach (var idEl in ids.EnumerateArray())
                    {
                        string pid = idEl.GetString() ?? "";
                        if (inst._paramIndices.TryGetValue(pid, out int idx) && !inst._eyeBlinkParamIndices.Contains(idx))
                            inst._eyeBlinkParamIndices.Add(idx);
                    }
                }
            }
            if (inst._eyeBlinkParamIndices.Count == 0)
            {
                if (inst._paramIndices.TryGetValue("ParamEyeLOpen", out int l)) inst._eyeBlinkParamIndices.Add(l);
                if (inst._paramIndices.TryGetValue("ParamEyeROpen", out int r)) inst._eyeBlinkParamIndices.Add(r);
            }

            // 加载贴图
            if (fileRefs.TryGetProperty("Textures", out var texArr) && texArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var tEl in texArr.EnumerateArray())
                {
                    string texRel = tEl.GetString() ?? "";
                    string texPath = Path.Combine(dir, texRel);
                    Texture2D tex = LoadTextureFromFile(texPath);
                    inst._textures.Add(tex);
                }
            }

            // 加载物理配置
            if (fileRefs.TryGetProperty("Physics", out var physEl))
            {
                string physRel = physEl.GetString() ?? "";
                string physPath = Path.Combine(dir, physRel);
                inst._physics = CubismPhysicsEngine.TryLoad(physPath, inst._paramIndices);
            }

            // 初始更新一次以填充顶点
            CubismCoreNative.csmUpdateModel(inst._model);
            return inst;
        }
        catch (Exception ex)
        {
            GD.PushWarning($"[Live2D] 加载模型失败 ({model3JsonPath}): {ex.Message}");
            inst?.Dispose();
            return null;
        }
    }

    private void CacheStandardParameterIndices()
    {
        _paramIndices.TryGetValue("ParamAngleX", out _idxAngleX);
        _paramIndices.TryGetValue("ParamAngleY", out _idxAngleY);
        _paramIndices.TryGetValue("ParamAngleZ", out _idxAngleZ);
        _paramIndices.TryGetValue("ParamBodyAngleX", out _idxBodyX);
        _paramIndices.TryGetValue("ParamBodyAngleY", out _idxBodyY);
        _paramIndices.TryGetValue("ParamBodyAngleZ", out _idxBodyZ);
        _paramIndices.TryGetValue("ParamEyeBallX", out _idxEyeBallX);
        _paramIndices.TryGetValue("ParamEyeBallY", out _idxEyeBallY);
        _paramIndices.TryGetValue("ParamBreath", out _idxBreath);
        _paramIndices.TryGetValue("ParamMouthOpenY", out _idxMouthOpenY);
        _paramIndices.TryGetValue("ParamEyeLSmile", out _idxEyeLSmile);
        _paramIndices.TryGetValue("ParamEyeRSmile", out _idxEyeRSmile);

        // TryGetValue 找不到时会赋 0，必须区分未找到 (-1)
        if (!_paramIndices.ContainsKey("ParamAngleX")) _idxAngleX = -1;
        if (!_paramIndices.ContainsKey("ParamAngleY")) _idxAngleY = -1;
        if (!_paramIndices.ContainsKey("ParamAngleZ")) _idxAngleZ = -1;
        if (!_paramIndices.ContainsKey("ParamBodyAngleX")) _idxBodyX = -1;
        if (!_paramIndices.ContainsKey("ParamBodyAngleY")) _idxBodyY = -1;
        if (!_paramIndices.ContainsKey("ParamBodyAngleZ")) _idxBodyZ = -1;
        if (!_paramIndices.ContainsKey("ParamEyeBallX")) _idxEyeBallX = -1;
        if (!_paramIndices.ContainsKey("ParamEyeBallY")) _idxEyeBallY = -1;
        if (!_paramIndices.ContainsKey("ParamBreath")) _idxBreath = -1;
        if (!_paramIndices.ContainsKey("ParamMouthOpenY")) _idxMouthOpenY = -1;
        if (!_paramIndices.ContainsKey("ParamEyeLSmile")) _idxEyeLSmile = -1;
        if (!_paramIndices.ContainsKey("ParamEyeRSmile")) _idxEyeRSmile = -1;

        // Only the matching wind channels receive this second gust. Sleeves,
        // wing roots and equipment have their own tuned physics3 chains.
        _hairBreezeParams.Clear();
        AddHairParam("ParamHairFront",   0.00f, 0.24f);
        AddHairParam("ParamHairFront1",  0.00f, 0.22f);
        AddHairParam("ParamHairFront2",  0.55f, 0.34f);
        AddHairParam("ParamHairSide",    0.20f, 0.28f);
        AddHairParam("ParamHairSide1",   0.20f, 0.26f);
        AddHairParam("ParamHairSide2",   0.78f, 0.38f);
        AddHairParam("ParamHairBack",    0.35f, 0.22f);
        AddHairParam("ParamTailSwing1",  0.30f, 0.20f);
        AddHairParam("ParamTailSwing2",  0.85f, 0.30f);
        AddHairParam("ParamTailRSwing1", 0.35f, 0.22f);
        AddHairParam("ParamTailRSwing2", 0.90f, 0.32f);
        AddHairParam("ParamTailLSwing1", 0.25f, 0.22f);
        AddHairParam("ParamTailLSwing2", 0.80f, 0.32f);
        AddHairParam("ParamRibbonSwing", 0.45f, 0.22f);
    }

    private void AddHairParam(string name, float phaseLag, float ampRatio)
    {
        if (_paramIndices.TryGetValue(name, out int idx))
            _hairBreezeParams.Add((idx, phaseLag, ampRatio));
    }

    /// <summary>设置柔和视线/头部跟随目标（归一化范围 [-1, 1]）。</summary>
    public void SetLookTarget(float nx, float ny)
    {
        _lookTargetX = Math.Clamp(nx, -1f, 1f);
        _lookTargetY = Math.Clamp(ny, -1f, 1f);
    }

    /// <summary>触发一次轻微交互反应（如点击或受击时的点头与微笑微动）。</summary>
    public void TriggerTapReaction()
    {
        _tapImpulse = 1.0f;
    }

    // A return pose sits above the continuously running idle simulation. In these
    // rigs the physics outputs also own AngleX/Y/Z, the torso and the eyes.
    internal readonly ref struct Pose
    {
        private readonly Dictionary<string, int> _indices;
        private readonly float* _values;
        private readonly float* _mins;
        private readonly float* _maxs;

        internal Pose(Dictionary<string, int> indices, float* values, float* mins, float* maxs)
        {
            _indices = indices;
            _values = values;
            _mins = mins;
            _maxs = maxs;
        }

        internal void Blend(string id, float target, float weight)
        {
            if (!_indices.TryGetValue(id, out int i)) return;
            float v = Math.Clamp(target, _mins[i], _maxs[i]);
            _values[i] += (v - _values[i]) * weight;
        }
    }

    internal interface IPoseLayer
    {
        void Apply(Pose pose);
    }

    internal void PrepareForReturn(float duration)
    {
        _tapImpulse = _blinkPhase = 0f;
        _doubleBlinkPending = false;
        _blinkTimer = MathF.Max(_blinkTimer, duration + 0.65f);
    }

    public void Update(float deltaTime) => Update(deltaTime, null);

    internal void Update(float deltaTime, IPoseLayer layer)
    {
        if (!IsValid) return;
        float dt = Math.Clamp(deltaTime, 0f, 0.08f);
        _elapsed += dt;

        int paramCount = CubismCoreNative.csmGetParameterCount(_model);
        float* values = CubismCoreNative.csmGetParameterValues(_model);
        float* mins = CubismCoreNative.csmGetParameterMinimumValues(_model);
        float* maxs = CubismCoreNative.csmGetParameterMaximumValues(_model);
        float* defs = CubismCoreNative.csmGetParameterDefaultValues(_model);

        // 1) 重置参数到默认值（防止残留漂移）
        for (int i = 0; i < paramCount; i++)
            values[i] = defs[i];

        // 2) 平滑视线插值
        float smooth = 1f - MathF.Exp(-dt * 5.5f);
        _lookCurX += (_lookTargetX - _lookCurX) * smooth;
        _lookCurY += (_lookTargetY - _lookCurY) * smooth;

        if (_tapImpulse > 0f)
            _tapImpulse = MathF.Max(0f, _tapImpulse - dt * 1.8f);

        float t = _elapsed;

        // 3) 自然呼吸（周期 ~3.6 秒）
        float breath = 0.5f + 0.5f * MathF.Sin(t * (MathF.PI * 2f / 3.6f));
        SetParam(values, mins, maxs, _idxBreath, breath);

        // 4) 头部与身体自然多频微晃（避免机械单频循环，同时为头发物理提供充足惯性激励）
        float idleHeadX = 6.4f * MathF.Sin(t * 0.58f) + 2.4f * MathF.Sin(t * 1.23f + 0.7f);
        float idleHeadY = 2.8f * MathF.Sin(t * 0.44f + 0.4f) + 1.2f * MathF.Cos(t * 0.95f);
        float idleHeadZ = 3.6f * MathF.Sin(t * 0.41f + 1.1f) + 1.3f * MathF.Sin(t * 0.89f);

        float tapNod = MathF.Sin(_tapImpulse * MathF.PI) * 5.0f;

        float angleX = idleHeadX + _lookCurX * 14.0f;
        float angleY = idleHeadY + _lookCurY * 10.0f - tapNod;
        float angleZ = idleHeadZ + _lookCurX * -4.0f;
        SetParam(values, mins, maxs, _idxAngleX, angleX);
        SetParam(values, mins, maxs, _idxAngleY, angleY);
        SetParam(values, mins, maxs, _idxAngleZ, angleZ);

        SetParam(values, mins, maxs, _idxBodyX, angleX * 0.28f + 1.2f * MathF.Sin(t * 0.31f));
        SetParam(values, mins, maxs, _idxBodyY, (breath - 0.5f) * 2.2f + _lookCurY * 2.5f);
        SetParam(values, mins, maxs, _idxBodyZ, angleZ * 0.32f);
        // 5) 眼球轻微游动 + 跟随
        float eyeX = Math.Clamp(_lookCurX * 0.65f + 0.15f * MathF.Sin(t * 0.67f), -1f, 1f);
        float eyeY = Math.Clamp(_lookCurY * 0.55f + 0.10f * MathF.Cos(t * 0.49f), -1f, 1f);
        SetParam(values, mins, maxs, _idxEyeBallX, eyeX);
        SetParam(values, mins, maxs, _idxEyeBallY, eyeY);

        // 6) 自然自动眨眼（含偶发双眨眼）
        float eyeOpen = EvaluateBlink(dt);
        foreach (int idx in _eyeBlinkParamIndices)
            SetParam(values, mins, maxs, idx, eyeOpen);

        float smile = _tapImpulse > 0.01f ? MathF.Sin(_tapImpulse * MathF.PI) * 0.45f : 0f;
        if (smile > 0.005f)
        {
            SetParam(values, mins, maxs, _idxEyeLSmile, smile);
            SetParam(values, mins, maxs, _idxEyeRSmile, smile);
        }

        // Let the ordinary breeze continue under the gesture so its phase survives the cut.
        if (_physics != null)
        {
            float windX = 0.14f * MathF.Sin(t * 1.08f) + 0.07f * MathF.Sin(t * 1.72f + 0.8f);
            float windY = 0.03f * MathF.Sin(t * 1.35f + 0.3f);
            _physics.SetWind(windX, windY);
            _physics.Evaluate(dt, values, mins, maxs, defs, paramCount);
        }

        for (int h = 0; h < _hairBreezeParams.Count; h++)
        {
            var (idx, lag, ampRatio) = _hairBreezeParams[h];
            float halfSpan = MathF.Max(0.5f * (maxs[idx] - mins[idx]), 0.001f);
            float wave = 0.65f * MathF.Sin(t * 1.38f - lag)
                       + 0.35f * MathF.Sin(t * 2.41f - lag * 1.3f + 0.6f);
            float boost = wave * ampRatio * halfSpan;
            values[idx] = Math.Clamp(values[idx] + boost, mins[idx], maxs[idx]);
        }

        layer?.Apply(new Pose(_paramIndices, values, mins, maxs));
        CubismCoreNative.csmUpdateModel(_model);
    }

    private float EvaluateBlink(float dt)
    {
        const float closeDur = 0.075f;
        const float holdDur = 0.035f;
        const float openDur = 0.135f;
        const float totalDur = closeDur + holdDur + openDur;

        if (_blinkPhase <= 0f)
        {
            _blinkTimer -= dt;
            if (_blinkTimer <= 0f)
            {
                _blinkPhase = 0.0001f;
                if (!_doubleBlinkPending && _rng.NextDouble() < 0.18)
                    _doubleBlinkPending = true;
            }
            return 1f;
        }

        _blinkPhase += dt;
        if (_blinkPhase >= totalDur)
        {
            _blinkPhase = 0f;
            if (_doubleBlinkPending)
            {
                _doubleBlinkPending = false;
                _blinkTimer = 0.12f;
            }
            else
            {
                _blinkTimer = 2.6f + (float)_rng.NextDouble() * 3.2f;
            }
            return 1f;
        }

        if (_blinkPhase < closeDur)
        {
            float u = _blinkPhase / closeDur;
            return 1f - u * u;
        }
        if (_blinkPhase < closeDur + holdDur)
            return 0f;

        float v = (_blinkPhase - closeDur - holdDur) / openDur;
        return 1f - (1f - v) * (1f - v);
    }

    private static void SetParam(float* values, float* mins, float* maxs, int idx, float val)
    {
        if (idx < 0) return;
        values[idx] = Math.Clamp(val, mins[idx], maxs[idx]);
    }

    private static Texture2D LoadTextureFromFile(string path)
    {
        if (!File.Exists(path)) return null;
        try
        {
            byte[] bytes = File.ReadAllBytes(path);
            using var img = new Image();
            if (img.LoadPngFromBuffer(bytes) != Error.Ok) return null;
            // 保留 4K 高清贴图（上限 4096px），仅对超过 4K 的超大贴图做 Lanczos 降采样保护
            const int maxDim = 4096;
            int w = img.GetWidth(), h = img.GetHeight();
            if (w > maxDim || h > maxDim)
            {
                float k = (float)maxDim / Math.Max(w, h);
                img.Resize(Math.Max(64, (int)MathF.Round(w * k)),
                           Math.Max(64, (int)MathF.Round(h * k)),
                           Image.Interpolation.Lanczos);
            }
            img.GenerateMipmaps();
            return ImageTexture.CreateFromImage(img);
        }
        catch
        {
            return null;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _model = IntPtr.Zero;
        _moc = IntPtr.Zero;
        if (_modelBuffer != null)
        {
            NativeMemory.AlignedFree(_modelBuffer);
            _modelBuffer = null;
        }
        if (_mocBuffer != null)
        {
            NativeMemory.AlignedFree(_mocBuffer);
            _mocBuffer = null;
        }
        _textures.Clear();
    }
}
