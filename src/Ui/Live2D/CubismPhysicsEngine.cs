using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace ShadowverseFan.Ui.Live2D;

/// <summary>
/// Cubism 3/4/5 physics3.json 物理摆锤求解器（纯 C#，零外部依赖）。
/// 实现官方多节摆锤链、输入/输出归一化与权重混合，用于驱动头发、裙摆、衣袖与挂件的实时动态物理。
/// </summary>
public sealed class CubismPhysicsEngine
{
    private const float AirResistance = 5.0f;
    private const float MaxDeltaTime = 0.05f;
    private const float FixedStep = 1.0f / 60.0f;

    private struct Vec2
    {
        public float X;
        public float Y;
        public Vec2(float x, float y) { X = x; Y = y; }
        public float Length() => MathF.Sqrt(X * X + Y * Y);
        public Vec2 Normalized()
        {
            float len = Length();
            return len > 1e-6f ? new Vec2(X / len, Y / len) : new Vec2(0f, 0f);
        }
    }

    private enum AxisType { X, Y, Angle }

    private sealed class PhysicsInput
    {
        public string ParamId = "";
        public int ParamIndex = -1;
        public float Weight;
        public AxisType Type;
        public bool Reflect;
    }

    private sealed class PhysicsOutput
    {
        public string ParamId = "";
        public int ParamIndex = -1;
        public int VertexIndex;
        public float Scale;
        public float Weight;
        public AxisType Type;
        public bool Reflect;
        public float ValueBelowMinimum = float.PositiveInfinity;
        public float ValueExceededMaximum = float.NegativeInfinity;
    }

    private sealed class PhysicsParticle
    {
        public Vec2 InitialPosition;
        public Vec2 Position;
        public Vec2 LastPosition;
        public Vec2 LastGravity;
        public Vec2 Force;
        public Vec2 Velocity;
        public float Mobility;
        public float Delay;
        public float Acceleration;
        public float Radius;
    }

    private sealed class NormalizationRange
    {
        public float Min = -10f;
        public float Max = 10f;
        public float Default = 0f;
    }

    private sealed class PhysicsRig
    {
        public readonly List<PhysicsInput> Inputs = new();
        public readonly List<PhysicsOutput> Outputs = new();
        public readonly List<PhysicsParticle> Particles = new();
        public NormalizationRange PosNorm = new();
        public NormalizationRange AngleNorm = new();
    }

    private readonly List<PhysicsRig> _rigs = new();
    private Vec2 _gravity = new(0f, -1f);
    private Vec2 _wind = new(0f, 0f);
    private float _accumulator;

    private CubismPhysicsEngine() { }

    /// <summary>设置柔和环境微风激励，让待机时头发与服饰产生自然连续的物理摆动。</summary>
    public void SetWind(float windX, float windY)
    {
        _wind = new Vec2(windX, windY);
    }

    public static CubismPhysicsEngine TryLoad(string physicsJsonPath, IReadOnlyDictionary<string, int> paramIndexMap)
    {
        if (string.IsNullOrWhiteSpace(physicsJsonPath) || !File.Exists(physicsJsonPath))
            return null;

        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(physicsJsonPath));
            var root = doc.RootElement;
            var engine = new CubismPhysicsEngine();

            if (root.TryGetProperty("Meta", out var meta)
                && meta.TryGetProperty("EffectiveForces", out var ef))
            {
                if (ef.TryGetProperty("Gravity", out var g))
                    engine._gravity = new Vec2(GetFloat(g, "X", 0f), GetFloat(g, "Y", -1f));
                if (ef.TryGetProperty("Wind", out var w))
                    engine._wind = new Vec2(GetFloat(w, "X", 0f), GetFloat(w, "Y", 0f));
            }

            if (!root.TryGetProperty("PhysicsSettings", out var settings)
                || settings.ValueKind != JsonValueKind.Array)
                return engine;

            foreach (var item in settings.EnumerateArray())
            {
                var rig = new PhysicsRig();

                if (item.TryGetProperty("Normalization", out var norm))
                {
                    if (norm.TryGetProperty("Position", out var pn))
                    {
                        rig.PosNorm.Min = GetFloat(pn, "Minimum", -10f);
                        rig.PosNorm.Max = GetFloat(pn, "Maximum", 10f);
                        rig.PosNorm.Default = GetFloat(pn, "Default", 0f);
                    }
                    if (norm.TryGetProperty("Angle", out var an))
                    {
                        rig.AngleNorm.Min = GetFloat(an, "Minimum", -10f);
                        rig.AngleNorm.Max = GetFloat(an, "Maximum", 10f);
                        rig.AngleNorm.Default = GetFloat(an, "Default", 0f);
                    }
                }

                if (item.TryGetProperty("Input", out var inputs) && inputs.ValueKind == JsonValueKind.Array)
                {
                    foreach (var inp in inputs.EnumerateArray())
                    {
                        string pid = "";
                        if (inp.TryGetProperty("Source", out var src))
                            pid = GetString(src, "Id");
                        int idx = paramIndexMap.TryGetValue(pid, out var found) ? found : -1;
                        rig.Inputs.Add(new PhysicsInput
                        {
                            ParamId = pid,
                            ParamIndex = idx,
                            Weight = GetFloat(inp, "Weight", 0f),
                            Type = ParseAxis(GetString(inp, "Type")),
                            Reflect = GetBool(inp, "Reflect"),
                        });
                    }
                }

                if (item.TryGetProperty("Output", out var outputs) && outputs.ValueKind == JsonValueKind.Array)
                {
                    foreach (var outp in outputs.EnumerateArray())
                    {
                        string pid = "";
                        if (outp.TryGetProperty("Destination", out var dst))
                            pid = GetString(dst, "Id");
                        int idx = paramIndexMap.TryGetValue(pid, out var found) ? found : -1;
                        rig.Outputs.Add(new PhysicsOutput
                        {
                            ParamId = pid,
                            ParamIndex = idx,
                            VertexIndex = GetInt(outp, "VertexIndex", 1),
                            Scale = GetFloat(outp, "Scale", 1f),
                            Weight = GetFloat(outp, "Weight", 100f),
                            Type = ParseAxis(GetString(outp, "Type")),
                            Reflect = GetBool(outp, "Reflect"),
                        });
                    }
                }

                if (item.TryGetProperty("Vertices", out var verts) && verts.ValueKind == JsonValueKind.Array)
                {
                    foreach (var v in verts.EnumerateArray())
                    {
                        Vec2 pos = default;
                        if (v.TryGetProperty("Position", out var vp))
                            pos = new Vec2(GetFloat(vp, "X", 0f), GetFloat(vp, "Y", 0f));
                        rig.Particles.Add(new PhysicsParticle
                        {
                            InitialPosition = pos,
                            Position = pos,
                            LastPosition = pos,
                            LastGravity = new Vec2(0f, 1f),
                            Force = default,
                            Velocity = default,
                            Mobility = GetFloat(v, "Mobility", 1f),
                            Delay = GetFloat(v, "Delay", 1f),
                            Acceleration = GetFloat(v, "Acceleration", 1f),
                            Radius = GetFloat(v, "Radius", 0f),
                        });
                    }
                }

                if (rig.Particles.Count >= 2)
                    engine._rigs.Add(rig);
            }

            return engine;
        }
        catch
        {
            return null;
        }
    }

    public unsafe void Evaluate(
        float deltaTime,
        float* paramValues,
        float* paramMins,
        float* paramMaxs,
        float* paramDefaults,
        int paramCount)
    {
        if (_rigs.Count == 0) return;

        if (deltaTime > 0f)
        {
            float clampedDt = MathF.Min(deltaTime, MaxDeltaTime);
            _accumulator += clampedDt;

            int steps = 0;
            while (_accumulator >= FixedStep && steps < 4)
            {
                StepSimulation(FixedStep, paramValues, paramMins, paramMaxs, paramDefaults, paramCount);
                _accumulator -= FixedStep;
                steps++;
            }
            if (_accumulator > FixedStep * 2f)
                _accumulator = 0f;
        }

        // 关键：无论本帧是否推进了物理子步（例如 120/144Hz 高刷显示器），
        // 都必须无条件将当前粒子状态写回参数，彻底杜绝高帧率下隔帧回弹到默认值导致的高频闪烁！
        WriteOutputs(paramValues, paramMins, paramMaxs, paramCount);
    }

    private unsafe void StepSimulation(
        float dt,
        float* paramValues,
        float* paramMins,
        float* paramMaxs,
        float* paramDefaults,
        int paramCount)
    {
        foreach (var rig in _rigs)
        {
            float totalTx = 0f, totalTy = 0f, totalAngle = 0f;

            foreach (var inp in rig.Inputs)
            {
                if (inp.ParamIndex < 0 || inp.ParamIndex >= paramCount) continue;
                float weight = inp.Weight / 100.0f;
                if (MathF.Abs(weight) < 1e-6f) continue;

                float val = paramValues[inp.ParamIndex];
                float min = paramMins[inp.ParamIndex];
                float max = paramMaxs[inp.ParamIndex];
                float def = paramDefaults[inp.ParamIndex];

                var norm = inp.Type == AxisType.Angle ? rig.AngleNorm : rig.PosNorm;
                float normalized = NormalizeValue(val, min, max, def, norm.Min, norm.Max, norm.Default, inp.Reflect);

                switch (inp.Type)
                {
                    case AxisType.X: totalTx += normalized * weight; break;
                    case AxisType.Y: totalTy += normalized * weight; break;
                    case AxisType.Angle: totalAngle += normalized * weight; break;
                }
            }

            // 更新第 0 个锚点
            var p0 = rig.Particles[0];
            p0.Position = new Vec2(totalTx, totalTy);

            float rad = -totalAngle * (MathF.PI / 180.0f);
            float cosA = MathF.Cos(rad);
            float sinA = MathF.Sin(rad);
            // Cubism 物理坐标系里重力向下为 (0, 1)
            Vec2 baseGravity = new Vec2(_gravity.X, -_gravity.Y);
            if (baseGravity.Length() < 1e-4f) baseGravity = new Vec2(0f, 1f);
            Vec2 curGravity = new Vec2(
                baseGravity.X * cosA - baseGravity.Y * sinA,
                baseGravity.X * sinA + baseGravity.Y * cosA).Normalized();

            for (int i = 1; i < rig.Particles.Count; i++)
            {
                var prev = rig.Particles[i - 1];
                var cur = rig.Particles[i];

                cur.Force = new Vec2(
                    curGravity.X * cur.Acceleration + _wind.X,
                    curGravity.Y * cur.Acceleration + _wind.Y);

                cur.LastPosition = cur.Position;

                float delay = Math.Clamp(cur.Delay * dt * 30.0f, 0.05f, 1.0f);
                Vec2 dir = new Vec2(cur.Position.X - prev.Position.X, cur.Position.Y - prev.Position.Y);
                float angleBetween = DirectionToRadian(cur.LastGravity, curGravity) / AirResistance;
                float c = MathF.Cos(angleBetween);
                float s = MathF.Sin(angleBetween);
                dir = new Vec2(dir.X * c - dir.Y * s, dir.X * s + dir.Y * c);

                cur.Position = new Vec2(prev.Position.X + dir.X, prev.Position.Y + dir.Y);
                cur.Position = new Vec2(
                    cur.Position.X + cur.Velocity.X * delay + cur.Force.X * delay * delay,
                    cur.Position.Y + cur.Velocity.Y * delay + cur.Force.Y * delay * delay);

                Vec2 newDir = new Vec2(cur.Position.X - prev.Position.X, cur.Position.Y - prev.Position.Y).Normalized();
                if (newDir.Length() < 1e-5f) newDir = curGravity;
                cur.Position = new Vec2(prev.Position.X + newDir.X * cur.Radius, prev.Position.Y + newDir.Y * cur.Radius);

                if (MathF.Abs(cur.Position.X) < 0.001f) cur.Position.X = 0f;

                if (delay > 1e-5f)
                {
                    float vx = (cur.Position.X - cur.LastPosition.X) / delay * cur.Mobility;
                    float vy = (cur.Position.Y - cur.LastPosition.Y) / delay * cur.Mobility;
                    // 速度安全阻尼钳制，彻底杜绝长发多节链高频震荡发散
                    float maxSpeed = MathF.Max(cur.Radius * 2.5f, 1.5f);
                    float speed = MathF.Sqrt(vx * vx + vy * vy);
                    if (speed > maxSpeed)
                    {
                        float k = maxSpeed / speed;
                        vx *= k;
                        vy *= k;
                    }
                    cur.Velocity = new Vec2(vx, vy);
                }

                cur.LastGravity = curGravity;
            }
        }
    }

    private unsafe void WriteOutputs(
        float* paramValues,
        float* paramMins,
        float* paramMaxs,
        int paramCount)
    {
        Vec2 baseGravity = new Vec2(_gravity.X, -_gravity.Y);
        if (baseGravity.Length() < 1e-4f) baseGravity = new Vec2(0f, 1f);

        foreach (var rig in _rigs)
        {
            foreach (var outp in rig.Outputs)
            {
                if (outp.ParamIndex < 0 || outp.ParamIndex >= paramCount) continue;
                if (outp.VertexIndex < 1 || outp.VertexIndex >= rig.Particles.Count) continue;

                var prev = rig.Particles[outp.VertexIndex - 1];
                var cur = rig.Particles[outp.VertexIndex];
                Vec2 diff = new Vec2(cur.Position.X - prev.Position.X, cur.Position.Y - prev.Position.Y);

                float outVal;
                if (outp.Type == AxisType.Angle)
                {
                    Vec2 parentDir;
                    if (outp.VertexIndex >= 2)
                    {
                        var grand = rig.Particles[outp.VertexIndex - 2];
                        parentDir = new Vec2(prev.Position.X - grand.Position.X, prev.Position.Y - grand.Position.Y);
                    }
                    else
                    {
                        parentDir = baseGravity;
                    }
                    outVal = DirectionToRadian(parentDir, diff);
                }
                else if (outp.Type == AxisType.X)
                {
                    outVal = diff.X;
                }
                else
                {
                    outVal = diff.Y;
                }

                if (outp.Reflect) outVal = -outVal;
                outVal *= outp.Scale;

                float weight = Math.Clamp(outp.Weight / 100.0f, 0f, 1f);
                float min = paramMins[outp.ParamIndex];
                float max = paramMaxs[outp.ParamIndex];
                float blended = paramValues[outp.ParamIndex] * (1f - weight) + outVal * weight;
                paramValues[outp.ParamIndex] = Math.Clamp(blended, min, max);
            }
        }
    }

    private static float NormalizeValue(
        float value, float min, float max, float def,
        float normMin, float normMax, float normDef, bool reflect)
    {
        float clamped = Math.Clamp(value, min, max);
        float maxSpan = MathF.Abs(max - def);
        float minSpan = MathF.Abs(min - def);
        float result;

        if (clamped >= def)
        {
            float t = maxSpan > 1e-6f ? (clamped - def) / maxSpan : 0f;
            result = normDef + t * (normMax - normDef);
        }
        else
        {
            float t = minSpan > 1e-6f ? (def - clamped) / minSpan : 0f;
            result = normDef - t * (normDef - normMin);
        }

        return reflect ? -result : result;
    }

    private static float DirectionToRadian(Vec2 from, Vec2 to)
    {
        float q1 = MathF.Atan2(to.Y, to.X);
        float q2 = MathF.Atan2(from.Y, from.X);
        float ret = q1 - q2;
        while (ret < -MathF.PI) ret += MathF.PI * 2f;
        while (ret > MathF.PI) ret -= MathF.PI * 2f;
        return ret;
    }

    private static AxisType ParseAxis(string s) => s switch
    {
        "X" => AxisType.X,
        "Y" => AxisType.Y,
        _ => AxisType.Angle,
    };

    private static string GetString(JsonElement el, string prop)
        => el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String ? (v.GetString() ?? "") : "";

    private static float GetFloat(JsonElement el, string prop, float def)
        => el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.Number ? (float)v.GetDouble() : def;

    private static int GetInt(JsonElement el, string prop, int def)
        => el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : def;

    private static bool GetBool(JsonElement el, string prop)
        => el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.True;
}
