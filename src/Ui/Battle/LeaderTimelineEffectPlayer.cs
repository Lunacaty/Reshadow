using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text.Json;
using Godot;
using ShadowverseFan.KernelV3.Packs;

namespace ShadowverseFan.Ui.Battle;

/// <summary>
/// Generalized timeline-driven Unity ParticleSystem effect player for Gen-2 leaders
/// (class_1403, class_1502, class_1505). Keeps class_1223 on its dedicated LeaderWaterImpact.
/// Imported with exact 64-bit PathID verification by tools/import_leader_effects.py.
/// </summary>
internal sealed class LeaderTimelineEffectPlayer
{
    private sealed record Geometry(float[] Vertices, int[] Indices);
    private sealed record MaterialDef(
        Dictionary<string, string> Textures,
        Dictionary<string, float[]> Colors,
        Dictionary<string, float> Floats);
    private sealed record Track(
        string Name, string Mesh, string Material,
        float Start, float Life, int Count, bool Custom, bool UvSheet);
    private sealed record ClipDef(
        string Leader, string Mode, int ZIndex, string Name, string Skeleton,
        float Start, float Duration, float LastVisible, int Rate, string Blob, Track[] Tracks);
    private sealed record Manifest(
        int Version,
        Dictionary<string, MaterialDef> Materials,
        Dictionary<string, Geometry> Meshes,
        ClipDef[] Clips);

    private const int Stride = 17; // x, y, w, h, rot, r, g, b, a, custom1(4), custom2(4)
    private static readonly Dictionary<string, Assets> _cache = new(StringComparer.OrdinalIgnoreCase);
    private static string _scannedDir;
    private static readonly List<string> _candidateZips = new();

    private readonly List<ClipInstance> _instances = new();

    private sealed class ClipInstance
    {
        public readonly ClipDef Def;
        public readonly float[] Values;
        public readonly Node2D Root;
        public readonly List<(Track Track, int First, MeshInstance2D Node, ShaderMaterial Material)> Layers = new();

        public ClipInstance(Assets pack, ClipDef def, float[] values, Node parent)
        {
            Def = def;
            Values = values;
            Root = new Node2D { Name = def.Name, ZIndex = def.ZIndex, Visible = false };
            int first = 0;
            try
            {
                foreach (var track in def.Tracks)
                {
                    var template = pack.Materials[track.Material];
                    var mat = (track.Custom || track.UvSheet) ? (ShaderMaterial)template.Duplicate() : template;
                    var node = new MeshInstance2D
                    {
                        Mesh = pack.Meshes[track.Mesh],
                        Material = mat,
                        Visible = false,
                    };
                    Root.AddChild(node);
                    Layers.Add((track, first, node, mat));
                    first += Stride * track.Count;
                }
                if (first != values.Length)
                    throw new InvalidDataException($"Unexpected particle track length for {def.Name}");
                parent.AddChild(Root);
            }
            catch
            {
                Root.Free();
                throw;
            }
        }
    }

    private static string ResolveEffectsDir()
    {
        if (!string.IsNullOrWhiteSpace(ContentPaths.Root))
        {
            string p = Path.Combine(ContentPaths.Root, "leaders", "effects");
            if (Directory.Exists(p)) return p;
        }
        string exeBase = OS.GetExecutablePath().GetBaseDir();
        if (!string.IsNullOrWhiteSpace(exeBase))
        {
            string p = Path.Combine(exeBase, "leaders", "effects");
            if (Directory.Exists(p)) return p;
        }
        return null;
    }

    internal static LeaderTimelineEffectPlayer TryCreate(Node parent, string classId, string skeletonHash, string mode = "evolve")
    {
        if (string.IsNullOrEmpty(classId) && string.IsNullOrEmpty(skeletonHash))
            return null;
        string dir = ResolveEffectsDir();
        if (string.IsNullOrEmpty(dir)) return null;
        try
        {
            if (!string.Equals(_scannedDir, dir, StringComparison.OrdinalIgnoreCase))
            {
                _scannedDir = dir;
                _candidateZips.Clear();
                _cache.Clear();
                foreach (var zpath in Directory.GetFiles(dir, "*.zip"))
                    _candidateZips.Add(zpath);
            }
            var matched = new List<(Assets Pack, ClipDef Clip)>();
            foreach (var zpath in _candidateZips)
            {
                if (!_cache.TryGetValue(zpath, out var pack))
                {
                    pack = Assets.TryLoad(zpath);
                    _cache[zpath] = pack;
                }
                if (pack == null) continue;
                foreach (var clip in pack.Manifest.Clips)
                {
                    if (!string.Equals(clip.Mode, mode, StringComparison.OrdinalIgnoreCase))
                        continue;
                    bool hashMatch = !string.IsNullOrEmpty(clip.Skeleton) && !string.IsNullOrEmpty(skeletonHash)
                        && string.Equals(clip.Skeleton, skeletonHash, StringComparison.OrdinalIgnoreCase);
                    bool idMatch = (string.IsNullOrEmpty(clip.Skeleton) || string.IsNullOrEmpty(skeletonHash))
                        && !string.IsNullOrEmpty(classId)
                        && string.Equals(clip.Leader, classId, StringComparison.OrdinalIgnoreCase);
                    if (hashMatch || idMatch)
                        matched.Add((pack, clip));
                }
            }
            if (matched.Count == 0) return null;
            return new LeaderTimelineEffectPlayer(parent, matched);
        }
        catch (Exception ex)
        {
            GD.PushWarning($"[leader-fx] Failed to load external effects for {classId}: {ex.Message}");
            return null;
        }
    }

    private LeaderTimelineEffectPlayer(Node parent, List<(Assets Pack, ClipDef Clip)> clips)
    {
        try
        {
            foreach (var (pack, clip) in clips)
            {
                var inst = new ClipInstance(pack, clip, pack.Blobs[clip.Blob], parent);
                _instances.Add(inst);
                GD.Print($"[leader-fx] {clip.Name} z={clip.ZIndex} start={clip.Start:F4} end={clip.Start + MathF.Min(clip.Duration, clip.LastVisible):F4} particles={inst.Layers.Count}");
            }
        }
        catch
        {
            Stop();
            throw;
        }
    }

    internal bool IsFinished(float elapsed)
    {
        foreach (var inst in _instances)
        {
            float end = inst.Def.Start + MathF.Min(inst.Def.Duration, inst.Def.LastVisible);
            if (elapsed < end) return false;
        }
        return true;
    }

    internal void Stop()
    {
        foreach (var inst in _instances)
            if (GodotObject.IsInstanceValid(inst.Root))
                inst.Root.QueueFree();
        _instances.Clear();
    }

    internal void Draw(float elapsed, Vector2 origin, float pixelsPerUnit)
    {
        foreach (var inst in _instances)
        {
            var clip = inst.Def;
            float time = elapsed - clip.Start;
            inst.Root.Visible = time >= 0f && time < MathF.Min(clip.Duration, clip.LastVisible);
            if (!inst.Root.Visible) continue;
            inst.Root.Position = origin;
            inst.Root.Scale = Vector2.One * pixelsPerUnit;
            var data = inst.Values;
            foreach (var (track, first, node, mat) in inst.Layers)
            {
                float age = time - track.Start;
                node.Visible = age >= 0f && age < track.Life;
                if (!node.Visible) continue;
                float frame = age * clip.Rate;
                int step = Math.Min((int)frame, Math.Max(0, track.Count - 2));
                int offset = first + step * Stride;
                float t = track.Count > 1 ? frame - step : 0f;
                int nextOffset = track.Count > 1 ? offset + Stride : offset;
                float Sample(int c) => Mathf.Lerp(data[offset + c], data[nextOffset + c], t);
                Vector4 Read4(int c) => new(Sample(c), Sample(c + 1), Sample(c + 2), Sample(c + 3));
                var size = new Vector2(Sample(2), Sample(3));
                var position = new Vector2(Sample(0), -Sample(1));
                node.Transform = new Transform2D(-Sample(4), size, 0f, position);
                node.SelfModulate = new Color(Sample(5), Sample(6), Sample(7), Sample(8));
                if (!track.Custom && !track.UvSheet) continue;
                mat.SetShaderParameter("custom1", Read4(9));
                mat.SetShaderParameter("custom2", new Vector4(data[offset + 13], data[offset + 14], data[offset + 15], data[offset + 16]));
            }
        }
    }

    private sealed class Assets
    {
        public readonly Manifest Manifest;
        public readonly Dictionary<string, float[]> Blobs = new();
        public readonly Dictionary<string, ArrayMesh> Meshes = new();
        public readonly Dictionary<string, ShaderMaterial> Materials = new();

        public static Assets TryLoad(string zipPath)
        {
            if (string.IsNullOrEmpty(zipPath) || !File.Exists(zipPath)) return null;
            using var fs = File.OpenRead(zipPath);
            using var zip = new ZipArchive(fs, ZipArchiveMode.Read);
            if (zip.GetEntry("manifest.json") == null) return null;
            return new Assets(zip);
        }

        private Assets(ZipArchive zip)
        {
            using (var input = zip.GetEntry("manifest.json").Open())
                Manifest = JsonSerializer.Deserialize<Manifest>(input);

            foreach (var clip in Manifest.Clips)
            {
                if (Blobs.ContainsKey(clip.Blob)) continue;
                var entry = zip.GetEntry(clip.Blob) ?? throw new InvalidDataException($"Missing blob {clip.Blob}");
                var arr = new float[checked((int)entry.Length) / sizeof(float)];
                using var s = entry.Open();
                s.ReadExactly(MemoryMarshal.AsBytes(arr.AsSpan()));
                Blobs[clip.Blob] = arr;
            }

            foreach (var (name, mesh) in Manifest.Meshes)
                Meshes[name] = BuildMesh(mesh);

            var textures = new Dictionary<string, Texture2D>();
            var shaders = new Dictionary<string, Shader>();
            foreach (var (name, def) in Manifest.Materials)
            {
                string program = ProgramFor(name, def);
                if (!shaders.TryGetValue(program, out var shader))
                {
                    shader = new Shader { Code = Prelude + "\n" + program };
                    shaders[program] = shader;
                }
                var material = new ShaderMaterial { Shader = shader };
                foreach (var (channel, key) in def.Textures)
                {
                    if (!textures.TryGetValue(key, out var tex))
                    {
                        var png = zip.GetEntry($"tex/{key}.png") ?? throw new InvalidDataException($"Missing texture {key}");
                        using var stream = png.Open();
                        byte[] bytes = new byte[checked((int)png.Length)];
                        stream.ReadExactly(bytes);
                        using var image = new Image();
                        if (image.LoadPngFromBuffer(bytes) != Error.Ok) throw new InvalidDataException(key);
                        image.GenerateMipmaps();
                        textures[key] = tex = ImageTexture.CreateFromImage(image);
                    }
                    material.SetShaderParameter(channel, tex);
                }
                Vector4 tintCol = ReadColor(def.Colors, "_TintColor", "_Color", Vector4.One);
                // Soft-compress Unity URP HDR bloom tints for SDR canvas space.
                tintCol = new Vector4(
                    MathF.Min(tintCol.X, 2.2f),
                    MathF.Min(tintCol.Y, 2.2f),
                    MathF.Min(tintCol.Z, 2.2f),
                    MathF.Min(tintCol.W, 1.0f));
                material.SetShaderParameter("mat_tint", tintCol);
                Vector4 emCol = ReadColor(def.Colors, "_EmissionColor", null, Vector4.Zero);
                float emInt = def.Floats.TryGetValue("_EmissionIntensity", out var ei) ? ei : 1.0f;
                material.SetShaderParameter("mat_emission", new Vector4(
                    MathF.Min(emCol.X * emInt, 1.8f),
                    MathF.Min(emCol.Y * emInt, 1.8f),
                    MathF.Min(emCol.Z * emInt, 1.8f),
                    emCol.W));
                Materials[name] = material;
            }
        }

        private static Vector4 ReadColor(Dictionary<string, float[]> dict, string primary, string fallback, Vector4 def)
        {
            if (dict != null && primary != null && dict.TryGetValue(primary, out var a) && a.Length >= 4)
                return new Vector4(a[0], a[1], a[2], a[3]);
            if (dict != null && fallback != null && dict.TryGetValue(fallback, out var b) && b.Length >= 4)
                return new Vector4(b[0], b[1], b[2], b[3]);
            return def;
        }

        private static ArrayMesh BuildMesh(Geometry mesh)
        {
            var vertices = mesh.Vertices;
            var points = new Vector2[vertices.Length / 6];
            var uv = new Vector2[points.Length];
            var colors = new Color[points.Length];
            for (int i = 0, j = 0; i < points.Length; i++, j += 6)
            {
                points[i] = new Vector2(vertices[j], -vertices[j + 1]);
                uv[i] = new Vector2(vertices[j + 3], vertices[j + 4]);
                colors[i] = new Color(1f, 1f, 1f, vertices[j + 5]);
            }
            using var arrays = new Godot.Collections.Array();
            arrays.Resize((int)Mesh.ArrayType.Max);
            arrays[(int)Mesh.ArrayType.Vertex] = points;
            arrays[(int)Mesh.ArrayType.TexUV] = uv;
            arrays[(int)Mesh.ArrayType.Color] = colors;
            arrays[(int)Mesh.ArrayType.Index] = mesh.Indices;
            var result = new ArrayMesh();
            result.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, arrays);
            return result;
        }
    }

    private static string ProgramFor(string name, MaterialDef def)
    {
        if (name.Contains("mlt_inv", StringComparison.OrdinalIgnoreCase))
            return DarkenVignette;
        if (name == "ef_aqua003_nov_alp_Y001")
            return AquaBubble;
        if (name == "ef_Bumps018_nov_add_004")
            return FlowGradientAdd;
        if (name == "ef_fire004_nov_add_001")
            return FireGradientAdd;
        if (name == "ef_fog003_nov_add_001" || name == "ef_fire006_nov_add_001")
            return FlowAlphaAdd;
        if (name == "ef_aura001_nov_add_001")
            return AuraAdd;
        if (name == "ef_btl_Ceres1c_nov_alp_001")
            return AlphaSprite;
        if (name == "ef_twinkle005_nov_alp_001")
            return LumaAlphaSprite;
        if (name == "ef_circle004_nov_alpadd_001")
            return AlphaAddBase;
        if (def.Textures.ContainsKey("_MainTex") && def.Textures.ContainsKey("_Mask") && def.Textures.ContainsKey("_UVNoiseTex"))
            return MaskNoiseAdd;
        if (def.Textures.ContainsKey("_MainTex") && def.Textures.ContainsKey("_Mask"))
            return MaskAdd;
        if (def.Textures.ContainsKey("_MainTex"))
            return MainTexAdd;
        return BaseMapAdd;
    }

    private const string Prelude = """
        shader_type canvas_item;
        render_mode unshaded, blend_premul_alpha;
        uniform vec4 custom1;
        uniform vec4 custom2;
        uniform vec4 mat_tint = vec4(1.0);
        uniform vec4 mat_emission = vec4(0.0);
        varying vec4 tint;
        void vertex() { tint = COLOR; }
        vec2 uv_at(vec2 p) { return vec2(p.x, 1.0 - p.y); }
        vec2 sheet_uv(vec2 uv) {
            if (custom2.x > 1.0 || custom2.y > 1.0) {
                float cols = max(1.0, custom2.x);
                float rows = max(1.0, custom2.y);
                float idx = floor(custom2.z);
                float col = mod(idx, cols);
                float row = floor(idx / cols);
                vec2 cell = vec2((col + uv.x) / cols, (row + (1.0 - uv.y)) / rows);
                return cell;
            }
            return uv_at(uv);
        }
        float dissolve(float mask_value, float progress, float sharpness) {
            float width = max(0.05, 1.0 - sharpness);
            float edge = clamp(progress, 0.0, 1.0) * (1.0 + width);
            return smoothstep(edge - width, edge, mask_value);
        }
        """;

    private const string MainTexAdd = """
        uniform sampler2D _MainTex : filter_linear_mipmap, repeat_disable;
        void fragment() {
            vec4 tex = texture(_MainTex, uv_at(UV));
            float mask = max(tex.a, max(tex.r, max(tex.g, tex.b)));
            vec3 c = tex.rgb * tint.rgb * mat_tint.rgb * tint.a * mask;
            COLOR = vec4(c, 0.0);
        }
        """;

    private const string MaskAdd = """
        uniform sampler2D _MainTex : filter_linear_mipmap, repeat_enable;
        uniform sampler2D _Mask : filter_linear_mipmap, repeat_disable;
        void fragment() {
            vec4 tex = texture(_MainTex, uv_at(UV));
            vec4 m = texture(_Mask, uv_at(UV));
            float mask = max(m.r, m.a) * max(tex.a, max(tex.r, max(tex.g, tex.b)));
            vec3 c = tex.rgb * tint.rgb * mat_tint.rgb * tint.a * mask;
            COLOR = vec4(c, 0.0);
        }
        """;

    private const string MaskNoiseAdd = """
        uniform sampler2D _MainTex : filter_linear_mipmap, repeat_enable;
        uniform sampler2D _Mask : filter_linear_mipmap, repeat_enable;
        uniform sampler2D _UVNoiseTex : filter_linear_mipmap, repeat_enable;
        void fragment() {
            vec2 n = texture(_UVNoiseTex, uv_at(UV + custom1.xy)).rg - 0.5;
            vec2 p = UV + n * 0.14;
            vec4 tex = texture(_MainTex, uv_at(p));
            vec4 m = texture(_Mask, uv_at(UV));
            float mask = max(m.r, m.a) * max(tex.a, max(tex.r, max(tex.g, tex.b)));
            vec3 c = tex.rgb * tint.rgb * mat_tint.rgb * tint.a * mask;
            COLOR = vec4(c, 0.0);
        }
        """;

    private const string BaseMapAdd = """
        uniform sampler2D _BaseMap : filter_linear_mipmap, repeat_disable;
        void fragment() {
            vec4 tex = texture(_BaseMap, sheet_uv(UV));
            float mask = max(tex.a, max(tex.r, max(tex.g, tex.b)));
            vec3 c = tex.rgb * tint.rgb * mat_tint.rgb * tint.a * mask;
            COLOR = vec4(c, 0.0);
        }
        """;

    private const string AlphaSprite = """
        uniform sampler2D _BaseMap : filter_linear_mipmap, repeat_disable;
        void fragment() {
            vec4 tex = texture(_BaseMap, sheet_uv(UV));
            float a = tex.a * tint.a * mat_tint.a;
            vec3 c = tex.rgb * tint.rgb * mat_tint.rgb;
            COLOR = vec4(c * a, a);
        }
        """;

    private const string LumaAlphaSprite = """
        uniform sampler2D _BaseMap : filter_linear_mipmap, repeat_disable;
        void fragment() {
            vec4 tex = texture(_BaseMap, sheet_uv(UV));
            float luma = max(tex.r, max(tex.g, tex.b));
            float a = luma * tint.a * mat_tint.a;
            vec3 c = tint.rgb * mat_tint.rgb * a;
            COLOR = vec4(c, a * 0.35);
        }
        """;

    private const string AlphaAddBase = """
        uniform sampler2D _BaseMap : filter_linear_mipmap, repeat_disable;
        void fragment() {
            vec4 tex = texture(_BaseMap, uv_at(UV));
            float a = tex.a * tint.a * mat_tint.a;
            vec3 c = tex.rgb * tint.rgb * mat_tint.rgb;
            COLOR = vec4(c * a, a * 0.5);
        }
        """;

    private const string DarkenVignette = """
        uniform sampler2D _MainTex : filter_linear_mipmap, repeat_disable;
        void fragment() {
            vec4 tex = texture(_MainTex, uv_at(UV));
            float mask = clamp(tex.r * tex.a, 0.0, 1.0);
            float a = mask * tint.a * 0.72;
            COLOR = vec4(tint.rgb * 0.08 * a, a);
        }
        """;

    private const string AquaBubble = """
        uniform sampler2D _BaseMap : filter_linear_mipmap, repeat_enable;
        uniform sampler2D _FlowMap : filter_linear_mipmap, repeat_enable;
        uniform sampler2D _GradientMap : filter_linear, repeat_disable;
        uniform sampler2D _EmissionMap : filter_linear_mipmap, repeat_enable;
        void fragment() {
            vec2 f = texture(_FlowMap, uv_at(UV + custom1.yz)).rg - 0.5;
            vec2 p = clamp(UV + f * clamp(custom1.x, -0.35, 0.35), vec2(0.001), vec2(0.999));
            vec4 base_s = texture(_BaseMap, uv_at(p));
            vec4 grad = texture(_GradientMap, vec2(base_s.r, 0.5));
            float em = texture(_EmissionMap, uv_at(p)).r;
            float a = base_s.a * grad.a * tint.a;
            vec3 c = grad.rgb * tint.rgb * mat_tint.rgb + mat_emission.rgb * em * 0.6;
            COLOR = vec4(c * a, a * 0.65);
        }
        """;

    private const string FlowGradientAdd = """
        uniform sampler2D _BaseMap : filter_linear_mipmap, repeat_enable;
        uniform sampler2D _FlowMap : filter_linear_mipmap, repeat_enable;
        uniform sampler2D _AlphaTransitionMap : filter_linear_mipmap, repeat_enable;
        uniform sampler2D _GradientMap : filter_linear, repeat_disable;
        void fragment() {
            vec2 f = texture(_FlowMap, uv_at(UV + custom2.yz)).rg - 0.5;
            vec2 p = UV + f * clamp(custom2.x, -0.3, 0.3);
            float v = texture(_BaseMap, uv_at(p)).r;
            vec4 grad = texture(_GradientMap, vec2(v, 0.5));
            float n = texture(_AlphaTransitionMap, uv_at(p)).r;
            float a = grad.a * tint.a * dissolve(n, custom1.x, 0.55);
            vec3 c = (grad.rgb * tint.rgb * mat_tint.rgb + mat_emission.rgb * v) * a;
            COLOR = vec4(c, 0.0);
        }
        """;

    private const string FireGradientAdd = """
        uniform sampler2D _BaseMap : filter_linear_mipmap, repeat_enable;
        uniform sampler2D _AlphaTransitionMap : filter_linear_mipmap, repeat_enable;
        uniform sampler2D _GradientMap : filter_linear, repeat_disable;
        void fragment() {
            vec4 b = texture(_BaseMap, uv_at(UV));
            vec4 grad = texture(_GradientMap, vec2(b.r, 0.5));
            float n = texture(_AlphaTransitionMap, uv_at(UV)).r;
            float a = b.a * grad.a * tint.a * dissolve(n, custom1.x, 0.5);
            vec3 c = (grad.rgb * tint.rgb * mat_tint.rgb + mat_emission.rgb * b.r) * a;
            COLOR = vec4(c, 0.0);
        }
        """;

    private const string FlowAlphaAdd = """
        uniform sampler2D _BaseMap : filter_linear_mipmap, repeat_enable;
        uniform sampler2D _FlowMap : filter_linear_mipmap, repeat_enable;
        uniform sampler2D _AlphaTransitionMap : filter_linear_mipmap, repeat_enable;
        void fragment() {
            vec2 f = texture(_FlowMap, uv_at(UV + vec2(0.0, custom1.w))).rg - 0.5;
            vec2 p = UV + f * clamp(custom1.z, -0.25, 0.25);
            vec4 wave = texture(_BaseMap, uv_at(p));
            float n = texture(_AlphaTransitionMap, uv_at(p)).r;
            float a = tint.a * wave.a * dissolve(n, custom2.y, 0.5);
            vec3 c = wave.rgb * tint.rgb * mat_tint.rgb * a;
            COLOR = vec4(c, 0.0);
        }
        """;

    private const string AuraAdd = """
        uniform sampler2D _BaseMap : filter_linear_mipmap, repeat_enable;
        uniform sampler2D _AlphaTransitionMap : filter_linear_mipmap, repeat_enable;
        void fragment() {
            vec4 b = texture(_BaseMap, uv_at(UV));
            float n = texture(_AlphaTransitionMap, uv_at(UV)).r;
            float a = b.a * tint.a * dissolve(n, custom1.x, 0.55);
            vec3 c = b.rgb * tint.rgb * mat_tint.rgb * a;
            COLOR = vec4(c, 0.0);
        }
        """;
}
