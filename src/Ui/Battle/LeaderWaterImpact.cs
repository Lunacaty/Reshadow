using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text.Json;
using Godot;
using ShadowverseFan.KernelV3.Packs;

namespace ShadowverseFan.Ui.Battle;

/// <summary>
/// Ally timeline Evolve_1223 (Unity Control Track, skn_1223_1). The prefab is a
/// sibling of the Spine rig under Scale, so its clock starts before the Spine delay.
/// The supplied meshes and particle channels are imported by tools/import_leader_water.py.
/// </summary>
internal sealed class LeaderWaterImpact
{
    private sealed record Geometry(float[] Vertices, int[] Indices);
    private sealed record Track(string Name, string Mesh, string Material, float Start, float Life, int Count, bool Custom);
    private sealed record Clip(string Leader, string Skeleton, float Start, float Duration, float LastVisible,
        float X, float Y, int Rate, Dictionary<string, Dictionary<string, string>> Materials,
        Dictionary<string, Geometry> Meshes, Track[] Tracks);

    private const int Stride = 17; // position, size, angle, tint, Custom1.xyzw and Custom2.xyzw
    private static readonly Dictionary<string, Assets> _cache = new(StringComparer.OrdinalIgnoreCase);
    private static string _scannedDir;
    private static readonly List<string> _candidateZips = new();

    private readonly Assets _pack;
    private readonly Node2D _root;
    private readonly List<(Track Track, int First, MeshInstance2D Node, ShaderMaterial Material)> _layers = new();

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

    private static Assets FindMatchingPack(string classId, string skeletonHash)
    {
        string dir = ResolveEffectsDir();
        if (string.IsNullOrEmpty(dir)) return null;
        if (!string.Equals(_scannedDir, dir, StringComparison.OrdinalIgnoreCase))
        {
            _scannedDir = dir;
            _candidateZips.Clear();
            _cache.Clear();
            try
            {
                foreach (var zpath in Directory.GetFiles(dir, "*.zip"))
                    _candidateZips.Add(zpath);
            }
            catch { return null; }
        }
        foreach (var zpath in _candidateZips)
        {
            if (!_cache.TryGetValue(zpath, out var assets))
            {
                assets = Assets.TryLoad(zpath);
                _cache[zpath] = assets;
            }
            if (assets == null) continue;
            bool hashMatch = !string.IsNullOrEmpty(assets.Clip.Skeleton) && !string.IsNullOrEmpty(skeletonHash)
                && string.Equals(assets.Clip.Skeleton, skeletonHash, StringComparison.OrdinalIgnoreCase);
            bool idMatch = string.IsNullOrEmpty(assets.Clip.Skeleton) && !string.IsNullOrEmpty(classId)
                && string.Equals(assets.Clip.Leader, classId, StringComparison.OrdinalIgnoreCase);
            if (hashMatch || idMatch) return assets;
        }
        return null;
    }

    internal static LeaderWaterImpact TryCreate(Node parent, string classId, string skeletonHash)
    {
        if (string.IsNullOrEmpty(classId) && string.IsNullOrEmpty(skeletonHash))
            return null;
        try
        {
            var pack = FindMatchingPack(classId, skeletonHash);
            if (pack == null) return null;
            return new LeaderWaterImpact(parent, pack);
        }
        catch (Exception ex)
        {
            GD.PushWarning($"[leader-water] Failed to load external effect pack for {classId}: {ex.Message}");
            return null;
        }
    }

    private LeaderWaterImpact(Node parent, Assets pack)
    {
        _pack = pack;
        _root = new Node2D { Name = pack.PackName, ZIndex = 3, Visible = false };
        int first = 0;
        try
        {
            foreach (var track in _pack.Clip.Tracks)
            {
                var template = _pack.Materials[track.Material];
                var mat = track.Custom ? (ShaderMaterial)template.Duplicate() : template;
                var node = new MeshInstance2D { Mesh = _pack.Meshes[track.Mesh], Material = mat, Visible = false };
                _root.AddChild(node);
                _layers.Add((track, first, node, mat));
                first += Stride * track.Count;
            }
            if (first != _pack.Values.Length) throw new InvalidDataException("Unexpected particle track length");
            parent.AddChild(_root);
            GD.Print($"[leader-water] {_pack.PackName} start={_pack.Clip.Start:F4} end={_pack.Clip.Start + _pack.Clip.LastVisible:F4} particles={_layers.Count}");
        }
        catch
        {
            _root.Free();
            throw;
        }
    }

    internal void Stop() => _root.QueueFree();

    internal void Draw(float elapsed, Vector2 origin, float pixelsPerUnit)
    {
        var clip = _pack.Clip;
        float time = elapsed - clip.Start;
        _root.Visible = time >= 0 && time < MathF.Min(clip.Duration, clip.LastVisible);
        if (!_root.Visible) return;
        _root.Position = origin + new Vector2(clip.X, -clip.Y) * pixelsPerUnit;
        _root.Scale = Vector2.One * pixelsPerUnit;
        var data = _pack.Values;
        foreach (var (track, first, node, mat) in _layers)
        {
            float age = time - track.Start;
            node.Visible = age >= 0 && age < track.Life;
            if (!node.Visible) continue;
            float frame = age * clip.Rate;
            int step = Math.Min((int)frame, track.Count - 2);
            int offset = first + step * Stride;
            float t = frame - step;
            float Sample(int c) => Mathf.Lerp(data[offset + c], data[offset + Stride + c], t);
            Vector4 Read4(int c) => new(Sample(c), Sample(c + 1), Sample(c + 2), Sample(c + 3));
            var size = new Vector2(Sample(2), Sample(3));
            var position = new Vector2(Sample(0), -Sample(1));
            node.Transform = new Transform2D(-Sample(4), size, 0, position);
            node.SelfModulate = new Color(Sample(5), Sample(6), Sample(7), Sample(8));
            if (!track.Custom) continue;
            mat.SetShaderParameter("custom1", Read4(9));
            mat.SetShaderParameter("custom2", Read4(13));
        }
    }

    private sealed class Assets
    {
        public readonly string PackName;
        public readonly Clip Clip;
        public readonly float[] Values;
        public readonly Dictionary<string, ArrayMesh> Meshes = new();
        public readonly Dictionary<string, ShaderMaterial> Materials = new();

        public static Assets TryLoad(string zipPath)
        {
            if (string.IsNullOrEmpty(zipPath) || !File.Exists(zipPath)) return null;
            using var fs = File.OpenRead(zipPath);
            using var zip = new ZipArchive(fs, ZipArchiveMode.Read);
            if (zip.GetEntry("effect.json") == null) return null;
            return new Assets(Path.GetFileNameWithoutExtension(zipPath), zip);
        }

        private Assets(string packName, ZipArchive zip)
        {
            PackName = packName;
            using (var input = zip.GetEntry("effect.json").Open())
                Clip = JsonSerializer.Deserialize<Clip>(input);
            var binary = zip.GetEntry("tracks.bin");
            Values = new float[checked((int)binary.Length) / sizeof(float)];
            using (var input = binary.Open())
                input.ReadExactly(System.Runtime.InteropServices.MemoryMarshal.AsBytes(Values.AsSpan()));
            foreach (var (name, mesh) in Clip.Meshes)
                Meshes[name] = BuildMesh(mesh);

            var textures = new Dictionary<string, Texture2D>();
            var shaders = new Dictionary<string, Shader>();
            foreach (var (name, maps) in Clip.Materials)
            {
                string program = ProgramFor(name);
                if (!shaders.TryGetValue(program, out var shader))
                {
                    shader = new Shader { Code = Prelude + "\n" + program };
                    shaders[program] = shader;
                }
                var material = new ShaderMaterial { Shader = shader };
                foreach (var (channel, key) in maps)
                {
                    if (!textures.TryGetValue(key, out var texture))
                    {
                        var png = zip.GetEntry(key + ".png");
                        using var stream = png.Open();
                        byte[] bytes = new byte[checked((int)png.Length)];
                        stream.ReadExactly(bytes);
                        using var image = new Image();
                        if (image.LoadPngFromBuffer(bytes) != Error.Ok) throw new InvalidDataException(key);
                        image.GenerateMipmaps();
                        textures[key] = texture = ImageTexture.CreateFromImage(image);
                    }
                    material.SetShaderParameter(channel, texture);
                }
                Materials[name] = material;
            }
        }

        private static ArrayMesh BuildMesh(Geometry mesh)
        {
            // Camera-facing orthographic projection. The hemisphere's authored
            // radial UVs and the distortion meshes' vertex alpha are essential.
            var vertices = mesh.Vertices;
            var points = new Vector2[vertices.Length / 6];
            var uv = new Vector2[points.Length];
            var colors = new Color[points.Length];
            for (int i = 0, j = 0; i < points.Length; i++, j += 6)
            {
                points[i] = new Vector2(vertices[j], -vertices[j + 1]);
                uv[i] = new Vector2(vertices[j + 3], vertices[j + 4]);
                colors[i] = new Color(1, 1, 1, vertices[j + 5]);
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

    // The Unity material references are available, but the original compiled
    // shaders are external. Approximate their blend, flow and bloom in canvas space.
    private static string ProgramFor(string material) => material switch
    {
        "ef_Dis_Bumps003_001" => Distort,
        "ef_circle002_add_nor_001" or "ef_circle004_add_nor_001" => Flash,
        "ef_color001_tra_nor_003" => Wash,
        "ef_water002_nov_add_001" => WetScreen,
        "ef_water003_nov_alpadd_B001" => Splash,
        "ef_water001_nov_alp_002" => Foam,
        "ef_aqua001_nov_add_B002" => Drops,
        _ => throw new InvalidDataException(material)
    };

    private const string Prelude = """
        shader_type canvas_item;
        render_mode unshaded, blend_premul_alpha;
        uniform vec4 custom1;
        uniform vec4 custom2;
        varying vec4 tint;
        void vertex() { tint = COLOR; }
        vec2 uv_at(vec2 p) { return vec2(p.x, 1.0 - p.y); }
        float dissolve(float mask_value, float progress, float sharpness) {
            float width = 1.0 - sharpness;
            float edge = progress * (1.0 + width);
            return smoothstep(edge - width, edge, mask_value);
        }
        """;

    private const string Distort = """
        uniform sampler2D screen_tex : hint_screen_texture, filter_linear, repeat_disable;
        uniform sampler2D _BaseMap : filter_linear_mipmap, repeat_enable;
        uniform sampler2D _FlowMap : filter_linear_mipmap, repeat_enable;
        uniform sampler2D _AlphaTransitionMap : filter_linear_mipmap, repeat_enable;
        void fragment() {
            vec2 f = texture(_FlowMap, uv_at(UV + custom1.yz)).rg - 0.5;
            vec2 p = UV + f * custom1.x;
            vec2 ripple = texture(_BaseMap, uv_at(p)).rg - 0.5;
            float n = texture(_AlphaTransitionMap, uv_at(p * vec2(1.0, 2.0))).r;
            float a = dissolve(n, custom1.w, 0.65) * tint.a;
            vec2 offset = ripple * custom1.x * vec2(SCREEN_PIXEL_SIZE.x / SCREEN_PIXEL_SIZE.y, -1.0);
            COLOR = vec4(textureLod(screen_tex, SCREEN_UV + offset, 0.0).rgb * a, a);
        }
        """;

    private const string Flash = """
        uniform sampler2D _MainTex : filter_linear_mipmap, repeat_disable;
        void fragment() {
            vec2 p = abs(2.0 * UV - 1.0);
            float light = texture(_MainTex, vec2(1.0 - p.x, p.y)).r;
            COLOR = vec4(tint.rgb * tint.a * light * 1.55, 0.0);
        }
        """;

    private const string Wash = """
        uniform sampler2D _MainTex : filter_linear, repeat_disable;
        void fragment() {
            vec4 c = tint * texture(_MainTex, uv_at(UV));
            COLOR = vec4(c.rgb * c.a, c.a);
        }
        """;

    private const string WaterMaps = """
        uniform sampler2D _BaseMap : filter_linear_mipmap, repeat_enable;
        uniform sampler2D _FlowMap : filter_linear_mipmap, repeat_enable;
        uniform sampler2D _AlphaTransitionMap : filter_linear_mipmap, repeat_enable;

        """;

    private const string WetScreen = WaterMaps + """
        void fragment() {
            vec2 f = texture(_FlowMap, uv_at(UV + vec2(0.0, custom1.w))).rg - 0.5;
            vec2 p = UV * custom1.xy;
            vec4 wave = texture(_BaseMap, uv_at(p + f * custom1.z));
            float n = texture(_AlphaTransitionMap, uv_at(p)).r;
            float a = tint.a * wave.a * dissolve(n, custom2.y, 0.5);
            COLOR = vec4(tint.rgb * (wave.rgb + wave.r * custom2.x) * a, 0.0);
        }
        """;

    private const string Splash = WaterMaps + """
        uniform sampler2D _GradientMap : filter_linear, repeat_disable;
        uniform sampler2D _EmissionMap : filter_linear_mipmap, repeat_enable;
        uniform sampler2D _TintMap : filter_linear_mipmap, repeat_enable;
        void fragment() {
            vec2 f = texture(_FlowMap, uv_at(UV * vec2(2.0, 1.0) + custom2.yz)).rg - 0.5;
            vec2 p = vec2(UV.x * custom1.y, UV.y + custom1.z) + f * custom2.x;
            float v = texture(_BaseMap, uv_at(p)).r;
            vec4 water = texture(_GradientMap, vec2(v, 0.5));
            float n = texture(_AlphaTransitionMap, uv_at(2.0 * UV + vec2(0.0, custom2.z))).r;
            float light = texture(_TintMap, uv_at(UV * vec2(3.0, -0.5) + vec2(0.0, 0.61))).r;
            float foam = texture(_EmissionMap, uv_at(UV * vec2(5.0, 1.0))).r;
            float a = water.a * tint.a * dissolve(n, custom1.x, 0.5);
            vec3 c = water.rgb * tint.rgb + vec3(0.18, 0.83, 1.0) * light * v;
            c += vec3(0.8, 0.625, 0.468) * foam * custom1.w * v;
            COLOR = vec4(c * a, a * (1.0 - v));
        }
        """;

    private const string Foam = WaterMaps + """
        uniform sampler2D _GradientMap : filter_linear, repeat_disable;
        uniform sampler2D _EmissionMap : filter_linear_mipmap, repeat_enable;
        void fragment() {
            vec2 f = texture(_FlowMap, uv_at(vec2(UV.x * custom2.x, UV.y + custom2.y))).rg - 0.5;
            vec2 p = vec2(UV.x * custom1.x, UV.y * 1.25 - 0.17) + f * custom2.z;
            float v = texture(_BaseMap, uv_at(vec2(p.x, clamp(p.y, 0.0, 1.0)))).r;
            float n = texture(_AlphaTransitionMap, uv_at(UV)).r;
            float gleam = texture(_EmissionMap, uv_at(UV * vec2(0.5, 3.0) - vec2(0.98, 0.9))).r;
            vec4 water = texture(_GradientMap, vec2(v, 0.5));
            float a = tint.a * water.a * dissolve(n, custom1.z, 0.5);
            vec3 c = water.rgb * tint.rgb * mix(vec3(1.0), vec3(2.314, 2.599, 3.4), custom1.y);
            c += vec3(0.8, 0.545, 0.318) * gleam * custom1.w * v;
            COLOR = vec4(c * a, a);
        }
        """;

    private const string Drops = WaterMaps + """
        void fragment() {
            vec2 f = texture(_FlowMap, uv_at(UV)).rg - 0.5;
            vec2 p = clamp(UV + f * custom1.y, vec2(0.001), vec2(0.999));
            float v = texture(_BaseMap, uv_at(p)).r;
            float a = tint.a * dissolve(texture(_AlphaTransitionMap, uv_at(p)).r, custom1.x, 0.85);
            vec3 c = tint.rgb * mix(vec3(1.0), vec3(1.908, 3.039, 4.237), custom1.w);
            COLOR = vec4(c * a * v, 0.0);
        }
        """;
}
