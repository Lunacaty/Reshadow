using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Godot;

namespace ShadowverseFan.Ui.Spine;

/// <summary>
/// 分层加载原版 Spine 主战者全量参数（docs/274 + docs/275）：
///   1) 优先读取热加载目录 leaders/spine/ 下的全量 leader_params_all.json（229 个 prefab）、
///      spine_params.json、spine_params_samples.json 以及单角色目录 JSON；
///   2) 完整解析 SpineDisplayParam、EvolveStagingParam、EvolveVfxVariableSettings、
///      LeaderSkinBgController、LeaderSkinSetting、SkeletonDataAsset 与 SkeletonAnimation；
///   3) 未命中的自定义/外置主战绝不硬套 class_1001 常数，由调用方自动回退到各自 .skel 的自适应 bbox/头骨归一与默认时间表。
/// </summary>
public static class SpineParamCatalog
{
    // Preserve the native start delay and return curve. The actual Spine
    // track length controls playback on both sides of the board.
    internal static (float Delay, float Return) EvolutionTiming(
        string code, LeaderSpineParam param, string motion, float duration)
    {
        var staging = param?.FindEvolveStaging(motion);
        bool fast = code != "class_100000" && (code.Contains("10000") || code == "class_1105");
        float delay = Math.Max(0, param?.EvolveVfx?.StartDelayFrame ?? 1) / 30f;
        float close = (fast ? .2f : .5f) + (staging?.EvolveOutOffsetFrame ?? 0) / 30f;
        return (delay, MathF.Min(duration, MathF.Max(.01f, close)));
    }

    public sealed class IntervalDefine
    {
        public float Aspect { get; init; }
        public Vector2 Offset { get; init; }
        public Vector2 AdditionalOffset { get; init; }
        public float Scale { get; init; } = 1f;
    }

    public sealed class EvolveStagingEntry
    {
        public string AnimationName { get; init; } = "";
        public bool UseAnimationFrameEnd { get; init; }
        public int EvolveOffsetFrame { get; init; }
        public int EvolveOutOffsetFrame { get; init; }
    }

    public sealed class EvolveVfxSettings
    {
        public int StartDelayFrame { get; init; } = 1;
        public float DelayOutFrameSecond { get; init; }
        public float ImpactScaleLeader { get; init; } = 1f;
        public bool IsSkipChangeSpineScaling { get; init; }
        public int SpineScaleDelay { get; init; } = 4;
        public int ShiftingImpactFrame { get; init; }
        public bool IsDisableCameraWork { get; init; }
        public bool IsShakeOnlyCard { get; init; }
        public bool IsShakeCamera { get; init; }
    }

    public sealed class BgControllerParam
    {
        internal readonly record struct MaskKey(float Time, float Value, float InSlope, float OutSlope,
            float InWeight, float OutWeight);
        internal MaskKey[] Curve { get; init; } = Array.Empty<MaskKey>();
        public bool ShowPostProcessing { get; init; } = true;
        public float ProcessTime { get; init; } = 1.0f;
        public float WipeScaleInitialValue { get; init; } = 4.0f;
        public Vector2 MaskOffset { get; init; } = new(0.5f, 0.5f);
        public Vector3 BackEffectOffset { get; init; } = Vector3.Zero;
        public bool ShowFrontEffectAtBackOfLeaderSkin { get; init; }
        public bool UseEmissionColor { get; init; }
        public Color EmissionColor { get; init; } = new(1f, 0.85f, 0.4f, 1f);
        public float EmissionPower { get; init; }

        // LeaderSkinBgController.StartProcess tweens the mask scale to zero
        // using the exported Unity AnimationCurve. Weighted tangents also
        // change the time coordinate, so invert that cubic before sampling.
        internal float MaskScaleAt(float seconds)
        {
            if (!ShowPostProcessing || ProcessTime <= 0f || seconds >= ProcessTime) return 0f;
            float t = Math.Clamp(seconds / ProcessTime, 0f, 1f);
            // Unity clamps to the final key outside the authored interval.
            // Several short wipes end at 0.5 or 0.6, before the tween ends.
            float progress = Curve.Length > 0 ? Curve[^1].Value : t;
            for (int i = 1; i < Curve.Length; i++)
            {
                var a = Curve[i - 1];
                var b = Curve[i];
                float span = b.Time - a.Time;
                if (span <= 0f || t > b.Time) continue;
                float x = Math.Clamp((t - a.Time) / span, 0f, 1f);
                float lo = 0, hi = 1;
                for (int j = 0; j < 16; j++)
                {
                    float u = (lo + hi) * .5f;
                    if (Cubic(0, a.OutWeight, 1f - b.InWeight, 1, u) < x) lo = u;
                    else hi = u;
                }
                progress = Cubic(a.Value, a.Value + span * a.OutWeight * a.OutSlope,
                    b.Value - span * b.InWeight * b.InSlope, b.Value, (lo + hi) * .5f);
                break;
            }
            return WipeScaleInitialValue * (1f - Math.Clamp(progress, 0f, 1f));
        }

        private static float Cubic(float a, float b, float c, float d, float t)
        {
            float v = 1f - t;
            return v * v * (v * a + 3f * t * b) + t * t * (3f * v * c + t * d);
        }
    }

    public sealed class AnimationComponentParam
    {
        public long? SkeletonDataAssetPathId { get; init; }
        public string InitialSkinName { get; init; } = "";
        public string InitialAnimationName { get; init; } = "";
        public float TimeScale { get; init; } = 1f;
        public bool? FlipX { get; init; }
        public bool? FlipY { get; init; }
        public bool? UseClipping { get; init; }
    }

    public sealed class LeaderSpineParam
    {
        public string SkelName { get; init; } = "";
        public float MainScale { get; init; } = 0.01f;
        public float BgScale { get; init; } = 0.01f;
        public float DefaultMix { get; init; } = 0.2f;
        public float BgDefaultMix { get; init; } = 0.2f;
        public string InitialSkinName { get; init; } = "";
        public string MainInitialSkinName => InitialSkinName;
        public string BgInitialSkinName { get; init; } = "";
        public string MainInitialAnimationName { get; init; } = "";
        public string BgInitialAnimationName { get; init; } = "";
        public float BgTimeScale { get; init; } = 1f;
        public bool? MainInitialFlipX { get; init; }
        public bool? MainInitialFlipY { get; init; }
        public bool? BgInitialFlipX { get; init; }
        public bool? BgInitialFlipY { get; init; }
        public bool? MainFlipX => MainInitialFlipX;
        public bool? MainFlipY => MainInitialFlipY;
        public bool? BgFlipX => BgInitialFlipX;
        public bool? BgFlipY => BgInitialFlipY;
        public bool? MainUseClipping { get; init; }
        public bool? BgUseClipping { get; init; }
        public bool? UseClipping => MainUseClipping;
        public string MainSkeletonName { get; init; } = "";
        public string BgSkeletonName { get; init; } = "";
        public long? MainSkeletonPathId { get; init; }
        public long? BgSkeletonPathId { get; init; }
        public long? MainSkeletonDataAssetPathId { get; init; }
        public long? BgSkeletonDataAssetPathId { get; init; }
        public IReadOnlyList<long> MainAtlasAssetPathIds { get; init; } = Array.Empty<long>();
        public IReadOnlyList<long> BgAtlasAssetPathIds { get; init; } = Array.Empty<long>();
        public bool HasReliableAnimationIdentity { get; init; }
        public List<AnimationComponentParam> AnimationComponents { get; init; } = new();
        public int? SkinType { get; init; }
        public int? DisplayControlScene { get; init; }
        public List<string> ShowBackSpineList { get; init; } = new();
        public List<string> HomeEmoteList { get; init; } = new();
        public bool IsPlayExcitePlayable { get; init; }
        public int? FinishBlowDestroyLeaderType { get; init; }
        public float TimeScale { get; init; } = 1f;
        public bool IsOppoExcite { get; init; }
        public bool IsSkipAdjustment { get; init; }
        public bool IsSkipOpponentEvolveTimeline { get; init; }
        public List<IntervalDefine> IntervalDefines { get; init; } = new();
        public List<IntervalDefine> BattleResultIntervalDefines { get; init; } = new();
        public List<EvolveStagingEntry> EvolveStagings { get; init; } = new();
        public EvolveVfxSettings EvolveVfx { get; init; }
        public BgControllerParam BgController { get; init; }

        public bool HasDisplayParam => IntervalDefines.Count >= 2;

        /// <summary>按 docs/274 §2.1 SpineDisplayParam.Adjust 算法对屏幕宽高比进行分段线性插值。</summary>
        public bool EvaluateDisplayParam(float aspect, out Vector2 offset, out Vector2 additionalOffset, out float scale, bool battleResult = false)
        {
            var list = battleResult && BattleResultIntervalDefines.Count > 0
                ? BattleResultIntervalDefines
                : IntervalDefines;
            offset = Vector2.Zero;
            additionalOffset = Vector2.Zero;
            scale = 1f;
            if (list.Count == 0) return false;
            if (list.Count == 1)
            {
                var d = list[0];
                offset = d.Offset;
                additionalOffset = d.AdditionalOffset;
                scale = d.Scale;
                return true;
            }

            int len = list.Count;
            IntervalDefine a = list[0];
            IntervalDefine b = list[len - 1];
            for (int i = 0; i < len - 1; i++)
            {
                var cur = list[i];
                var nxt = list[i + 1];
                if ((aspect > cur.Aspect || i == 0) && (aspect <= nxt.Aspect || i == len - 2))
                {
                    a = cur;
                    b = nxt;
                    break;
                }
            }

            float span = b.Aspect - a.Aspect;
            float t = MathF.Abs(span) > 1e-5f ? Math.Clamp((aspect - a.Aspect) / span, 0f, 1f) : 0f;
            offset = a.Offset.Lerp(b.Offset, t);
            additionalOffset = a.AdditionalOffset.Lerp(b.AdditionalOffset, t);
            scale = Mathf.Lerp(a.Scale, b.Scale, t);
            return true;
        }

        /// <summary>按动画名匹配 EvolveStagingParam（兼容 "1JP/10_extra_a1"、"1_JP/10_extra_a1" 等前缀写法）。</summary>
        public EvolveStagingEntry FindEvolveStaging(string animName)
        {
            if (string.IsNullOrEmpty(animName) || EvolveStagings.Count == 0) return null;
            string normTarget = StripLangPrefix(animName);
            foreach (var entry in EvolveStagings)
            {
                if (string.Equals(entry.AnimationName, animName, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(StripLangPrefix(entry.AnimationName), normTarget, StringComparison.OrdinalIgnoreCase))
                {
                    return entry;
                }
            }
            return null;
        }

        private static string StripLangPrefix(string name)
        {
            if (string.IsNullOrEmpty(name)) return "";
            int slash = name.LastIndexOf('/');
            return slash >= 0 && slash + 1 < name.Length ? name.Substring(slash + 1) : name;
        }
    }

    private static readonly object _lock = new();
    private static Dictionary<string, LeaderSpineParam> _cache;
    private static Dictionary<string, (HashSet<string> Skins, HashSet<string> Animations)> _inventory;
    private static Dictionary<string, int> _skinTypes;

    public static int LoadedCount
    {
        get { EnsureLoaded(); lock (_lock) return _cache.Count; }
    }

    public static void Invalidate()
    {
        lock (_lock) _cache = null;
    }

    public static LeaderSpineParam Find(string skelBaseName, string skelDirectory = null)
    {
        if (string.IsNullOrWhiteSpace(skelBaseName)) return null;
        // Gen1 class_1001 etc collide with Gen2 numeric filenames. Never
        // silently return Gen2 Home/display params for an identified Gen1 path.
        if (!string.IsNullOrWhiteSpace(skelDirectory)
            && (skelDirectory.Contains("spine_gen1", StringComparison.OrdinalIgnoreCase)
                || skelDirectory.Contains("06-一代主战者", StringComparison.OrdinalIgnoreCase))) return null;
        EnsureLoaded();

        // 若传入 class_1207_bg / class_100000_beijing，自动回退查其主 prefab class_1207 / class_100000
        string lookup = skelBaseName;
        if (lookup.EndsWith("_bg", StringComparison.OrdinalIgnoreCase))
            lookup = lookup.Substring(0, lookup.Length - 3);
        else if (lookup.EndsWith("_beijing", StringComparison.OrdinalIgnoreCase))
            lookup = lookup.Substring(0, lookup.Length - 8);

        lock (_lock)
        {
            if (_cache.TryGetValue(skelBaseName, out var exact))
                return exact;
            if (!string.Equals(lookup, skelBaseName, StringComparison.OrdinalIgnoreCase)
                && _cache.TryGetValue(lookup, out var mainHit))
                return mainHit;

            if (!string.IsNullOrWhiteSpace(skelDirectory))
            {
                string perLeaderDir = Path.Combine(skelDirectory, lookup);
                if (Directory.Exists(perLeaderDir))
                {
                    var loaded = TryLoadPerLeaderDirectory(lookup, perLeaderDir);
                    if (loaded != null)
                    {
                        _cache[lookup] = loaded;
                        return loaded;
                    }
                }
            }
        }
        return null;
    }

    private static void EnsureLoaded()
    {
        lock (_lock)
        {
            if (_cache != null) return;
            _cache = new Dictionary<string, LeaderSpineParam>(StringComparer.OrdinalIgnoreCase);

            var paramFiles = EnumerateParamFiles().ToList();
            _inventory = new(StringComparer.OrdinalIgnoreCase);
            _skinTypes = new(StringComparer.OrdinalIgnoreCase);
            foreach (string dir in paramFiles.Select(x => Path.GetDirectoryName(x)).Where(x => !string.IsNullOrEmpty(x))
                         .Distinct(StringComparer.OrdinalIgnoreCase))
                ReadCompanionIndexes(dir);

            foreach (string file in paramFiles)
            {
                if (!File.Exists(file)) continue;
                try
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(file));
                    var root = doc.RootElement;
                    if (root.ValueKind != JsonValueKind.Object) continue;

                    JsonElement container = root;
                    if (root.TryGetProperty("leaders", out var leadersProp) && leadersProp.ValueKind == JsonValueKind.Object)
                        container = leadersProp;

                    foreach (var prop in container.EnumerateObject())
                    {
                        if (!prop.Name.StartsWith("class_", StringComparison.OrdinalIgnoreCase)) continue;
                        if (prop.Value.ValueKind != JsonValueKind.Object) continue;
                        var parsed = ParseLeaderObject(prop.Name, prop.Value);
                        if (parsed != null)
                            _cache[prop.Name] = parsed;
                    }
                }
                catch (Exception ex)
                {
                    GD.PushWarning($"[SpineParam] 读取参数文件失败 ({file}): {ex.Message}");
                }
            }
        }
    }

    private static IEnumerable<string> EnumerateParamFiles()
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var roots = new List<string>();

        string exeDir = Path.GetDirectoryName(OS.GetExecutablePath()) ?? "";
        if (!string.IsNullOrEmpty(exeDir))
            roots.Add(Path.Combine(exeDir, "leaders", "spine"));

        string resDir = ProjectSettings.GlobalizePath("res://");
        if (!string.IsNullOrEmpty(resDir))
        {
            roots.Add(Path.Combine(resDir, "build", "leaders", "spine"));
            string parent = Directory.GetParent(resDir.TrimEnd('/', '\\'))?.FullName;
            if (!string.IsNullOrEmpty(parent))
                roots.Add(Path.Combine(parent, "assets", "影之诗素材", "05-Spine主战者"));
        }

        // 先加载样例，再加载全量（leader_params_all.json / spine_params.json 优先级更高）
        string[] names = { "spine_params_samples.json", "spine_params.json", "leader_params_all.json" };
        foreach (string name in names)
        {
            foreach (string dir in roots)
            {
                string full = Path.Combine(dir, name);
                if (seen.Add(full)) yield return full;
            }
        }
    }

    private static LeaderSpineParam TryLoadPerLeaderDirectory(string skelName, string dir)
    {
        string dispPath = Path.Combine(dir, "SpineDisplayParam.json");
        string evoPath = Path.Combine(dir, "EvolveStagingParam.json");
        string setPath = Path.Combine(dir, "LeaderSkinSetting.json");
        if (!File.Exists(dispPath) && !File.Exists(evoPath) && !File.Exists(setPath)) return null;

        var intervals = new List<IntervalDefine>();
        var resIntervals = new List<IntervalDefine>();
        var stagings = new List<EvolveStagingEntry>();
        bool isOppoExcite = false;

        try
        {
            if (File.Exists(dispPath))
            {
                using var d = JsonDocument.Parse(File.ReadAllText(dispPath));
                ParseIntervals(d.RootElement, "_intervalDefines", intervals);
                ParseIntervals(d.RootElement, "_intervalDefinesBattleResult", resIntervals);
            }
            if (File.Exists(evoPath))
            {
                using var d = JsonDocument.Parse(File.ReadAllText(evoPath));
                ParseEvolveStagings(d.RootElement, stagings);
            }
            if (File.Exists(setPath))
            {
                using var d = JsonDocument.Parse(File.ReadAllText(setPath));
                if (d.RootElement.TryGetProperty("IsOppoExcite", out var oe))
                    isOppoExcite = ReadBoolOrInt(oe);
            }
        }
        catch { }

        return new LeaderSpineParam
        {
            SkelName = skelName,
            IntervalDefines = intervals,
            BattleResultIntervalDefines = resIntervals,
            EvolveStagings = stagings,
            IsOppoExcite = isOppoExcite,
        };
    }

    private static void ReadCompanionIndexes(string dir)
    {
        string animFile = Path.Combine(dir, "LeaderSkin_anim.json");
        string indexFile = Path.Combine(dir, "LeaderSkin_index.json");
        try
        {
            if (File.Exists(animFile))
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(animFile));
                if (doc.RootElement.TryGetProperty("ok", out var ok))
                    foreach (var prop in ok.EnumerateObject())
                    {
                        if (_inventory.ContainsKey(prop.Name)) continue;
                        var skins = ReadStringList(prop.Value, "skins").ToHashSet(StringComparer.Ordinal);
                        var animations = new HashSet<string>(StringComparer.Ordinal);
                        if (prop.Value.TryGetProperty("animations", out var a) && a.ValueKind == JsonValueKind.Array)
                            foreach (var item in a.EnumerateArray())
                                if (item.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String)
                                    animations.Add(n.GetString());
                        _inventory[prop.Name] = (skins, animations);
                    }
            }
            if (File.Exists(indexFile))
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(indexFile));
                if (doc.RootElement.TryGetProperty("master", out var master))
                    foreach (var prop in master.EnumerateObject())
                        if (!_skinTypes.ContainsKey("class_" + prop.Name)
                            && prop.Value.TryGetProperty("SkinType", out var st) && st.TryGetInt32(out int type))
                            _skinTypes["class_" + prop.Name] = type;
            }
        }
        catch (Exception ex) { GD.PushWarning($"[SpineParam] companion metadata unavailable ({dir}): {ex.Message}"); }
    }

    private static List<string> ReadStringList(JsonElement e, string key)
        => e.TryGetProperty(key, out var a) && a.ValueKind == JsonValueKind.Array
            ? a.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()).ToList() : new();

    private static string StringField(JsonElement e, string key)
        => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    private static long? PathId(JsonElement e, string key)
        => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Object
            && v.TryGetProperty("m_PathID", out var n) && n.TryGetInt64(out long id) && id != 0 ? id : null;

    private static IReadOnlyList<long> AtlasIds(JsonElement e)
        => e.ValueKind == JsonValueKind.Object && e.TryGetProperty("atlasAssets", out var arr) && arr.ValueKind == JsonValueKind.Array
            ? arr.EnumerateArray().Where(x => x.TryGetProperty("m_PathID", out var n) && n.TryGetInt64(out long id) && id != 0)
                .Select(x => x.GetProperty("m_PathID").GetInt64()).ToList() : Array.Empty<long>();

    private static bool? OptionalBool(JsonElement e, string key)
        => e.TryGetProperty(key, out var v) ? ReadBoolOrInt(v) : null;

    private static AnimationComponentParam ReadAnimationComponent(JsonElement e) => new()
    {
        SkeletonDataAssetPathId = PathId(e, "skeletonDataAsset"),
        InitialSkinName = StringField(e, "initialSkinName"),
        InitialAnimationName = StringField(e, "_animationName"),
        TimeScale = e.TryGetProperty("timeScale", out var t) && t.TryGetSingle(out float n) && n > .01f ? n : 1f,
        FlipX = OptionalBool(e, "initialFlipX"), FlipY = OptionalBool(e, "initialFlipY"),
        UseClipping = OptionalBool(e, "useClipping"),
    };

    // The extracted MonoBehaviour JSON does not retain SkeletonDataAsset's
    // own component path ID. Never pair arrays by position: their order differs.
    // If actual exported skeleton skin/animation inventories distinguish them,
    // select the unique assignment; otherwise carry only unambiguous common fields.
    private static bool Compatible(AnimationComponentParam a, string stem)
    {
        if (!_inventory.TryGetValue(stem, out var inv)) return true;
        return (a.InitialSkinName.Length == 0 || inv.Skins.Count == 0 || inv.Skins.Contains(a.InitialSkinName))
            && (a.InitialAnimationName.Length == 0 || inv.Animations.Count == 0 || inv.Animations.Contains(a.InitialAnimationName));
    }

    private static AnimationComponentParam CommonAnimation(List<AnimationComponentParam> items)
    {
        if (items.Count == 0) return null;
        var a = items[0];
        return new AnimationComponentParam
        {
            InitialSkinName = items.All(x => x.InitialSkinName == a.InitialSkinName) ? a.InitialSkinName : "",
            InitialAnimationName = items.All(x => x.InitialAnimationName == a.InitialAnimationName) ? a.InitialAnimationName : "",
            TimeScale = items.All(x => x.TimeScale == a.TimeScale) ? a.TimeScale : 1f,
            FlipX = items.All(x => x.FlipX == a.FlipX) ? a.FlipX : null,
            FlipY = items.All(x => x.FlipY == a.FlipY) ? a.FlipY : null,
            UseClipping = items.All(x => x.UseClipping == a.UseClipping) ? a.UseClipping : null,
        };
    }

    private static LeaderSpineParam ParseLeaderObject(string skelName, JsonElement obj)
    {
        float mainScale = 0.01f, bgScale = 0.01f;
        float defaultMix = 0.2f, bgDefaultMix = 0.2f;
        string initialSkin = "";
        float timeScale = 1f;
        bool isOppoExcite = false, isSkipAdj = false, isSkipOppoEvo = false;

        if (obj.TryGetProperty("SkeletonData_defaultMix", out var dm) && dm.ValueKind == JsonValueKind.Number)
            defaultMix = dm.GetSingle();

        // leader_params_all.json: SkeletonDataAsset 为数组，按 m_Name 区分主骨架 vs _bg/_beijing 背景骨架
        JsonElement mainSda = default, bgSda = default;
        string mainStem = "", bgStem = "";
        foreach (var sda in EnumerateComponent(obj, "SkeletonDataAsset"))
        {
            string name = StringField(sda, "m_Name");
            const string suffix = "_SkeletonData";
            if (!name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) continue;
            string stem = name[..^suffix.Length];
            float sc = sda.TryGetProperty("scale", out var sv) && sv.TryGetSingle(out float scaleValue) ? scaleValue : .01f;
            float mix = sda.TryGetProperty("defaultMix", out var mv) && mv.TryGetSingle(out float mixValue) ? mixValue : .2f;
            if (string.Equals(stem, skelName, StringComparison.OrdinalIgnoreCase))
            {
                mainSda = sda; mainStem = stem; mainScale = sc; defaultMix = mix;
            }
            else if (string.Equals(stem, skelName + "_bg", StringComparison.OrdinalIgnoreCase)
                || string.Equals(stem, skelName + "_beijing", StringComparison.OrdinalIgnoreCase))
            {
                bgSda = sda; bgStem = stem; bgScale = sc; bgDefaultMix = mix;
            }
        }
        var components = EnumerateComponent(obj, "SkeletonAnimation").Select(ReadAnimationComponent).ToList();
        AnimationComponentParam mainAnim = null, bgAnim = null;
        bool reliable = false;
        if (components.Count == 1 && mainStem.Length > 0 && bgStem.Length == 0)
        { mainAnim = components[0]; reliable = true; }
        else if (components.Count == 2 && mainStem.Length > 0 && bgStem.Length > 0)
        {
            bool first = Compatible(components[0], mainStem) && Compatible(components[1], bgStem);
            bool second = Compatible(components[1], mainStem) && Compatible(components[0], bgStem);
            if (first ^ second)
            {
                mainAnim = components[first ? 0 : 1]; bgAnim = components[first ? 1 : 0];
                reliable = true;
            }
        }
        mainAnim ??= CommonAnimation(components);
        if (bgStem.Length > 0) bgAnim ??= CommonAnimation(components);
        initialSkin = mainAnim?.InitialSkinName ?? "";
        timeScale = mainAnim?.TimeScale ?? 1f;

        var showBack = new List<string>();
        var homeEmotes = new List<string>();
        bool playExcite = false;
        int? finishBlow = null, displayScene = null;
        foreach (var setting in EnumerateComponent(obj, "LeaderSkinSetting"))
        {
            if (setting.TryGetProperty("IsOppoExcite", out var oe)) isOppoExcite = ReadBoolOrInt(oe);
            if (setting.TryGetProperty("IsSkipAdjustment", out var sa)) isSkipAdj = ReadBoolOrInt(sa);
            if (setting.TryGetProperty("IsSkipOpponentEvolveTimeline", out var so)) isSkipOppoEvo = ReadBoolOrInt(so);
            showBack.AddRange(ReadStringList(setting, "_showBackSpineList"));
            homeEmotes.AddRange(ReadStringList(setting, "_homeEmoteList"));
            if (setting.TryGetProperty("IsPlayExcitePlayable", out var pe)) playExcite = ReadBoolOrInt(pe);
            if (setting.TryGetProperty("_finishBlowDestroyLeaderType", out var fb) && fb.TryGetInt32(out int ft)) finishBlow = ft;
        }

        var intervals = new List<IntervalDefine>();
        var resIntervals = new List<IntervalDefine>();
        foreach (var disp in EnumerateComponent(obj, "SpineDisplayParam"))
        {
            if (displayScene == null && disp.TryGetProperty("_controlScene", out var cs) && cs.TryGetInt32(out int cv)) displayScene = cv;
            if (intervals.Count == 0) ParseIntervals(disp, "_intervalDefines", intervals);
            if (resIntervals.Count == 0) ParseIntervals(disp, "_intervalDefinesBattleResult", resIntervals);
        }

        var stagings = new List<EvolveStagingEntry>();
        foreach (var evo in EnumerateComponent(obj, "EvolveStagingParam"))
            ParseEvolveStagings(evo, stagings);

        EvolveVfxSettings vfxSettings = null;
        foreach (var vfx in EnumerateComponent(obj, "EvolveVfxVariableSettings"))
        {
            vfxSettings = new EvolveVfxSettings
            {
                StartDelayFrame = vfx.TryGetProperty("_startDelayFrame", out var sdf) && sdf.ValueKind == JsonValueKind.Number ? sdf.GetInt32() : 1,
                DelayOutFrameSecond = vfx.TryGetProperty("DelayOutFrameSecond", out var dof) && dof.ValueKind == JsonValueKind.Number ? dof.GetSingle() : 0f,
                ImpactScaleLeader = vfx.TryGetProperty("ImpactScaleLeader", out var isl) && isl.ValueKind == JsonValueKind.Number ? isl.GetSingle() : 1f,
                IsSkipChangeSpineScaling = vfx.TryGetProperty("IsSkipChangeSpineScaling", out var iss) && ReadBoolOrInt(iss),
                SpineScaleDelay = vfx.TryGetProperty("SpineScaleDelay", out var ssd) && ssd.ValueKind == JsonValueKind.Number ? ssd.GetInt32() : 4,
                ShiftingImpactFrame = vfx.TryGetProperty("_shiftingImpactFrame", out var sif) && sif.TryGetInt32(out int sfv) ? sfv : 0,
                IsDisableCameraWork = OptionalBool(vfx, "IsDisableCameraWork") ?? false,
                IsShakeOnlyCard = OptionalBool(vfx, "IsShakeOnlyCard") ?? false,
                IsShakeCamera = OptionalBool(vfx, "IsShakeCamera") ?? false,
            };
            break;
        }

        BgControllerParam bgCtrl = null;
        foreach (var bg in EnumerateComponent(obj, "LeaderSkinBgController"))
        {
            bgCtrl = new BgControllerParam
            {
                ShowPostProcessing = OptionalBool(bg, "_showPostProcessing") ?? true,
                Curve = ReadMaskCurve(bg),
                ProcessTime = bg.TryGetProperty("_processTime", out var pt) && pt.ValueKind == JsonValueKind.Number ? MathF.Max(0f, pt.GetSingle()) : 1.3f,
                WipeScaleInitialValue = bg.TryGetProperty("_wipeScaleInitialValue", out var ws) && ws.ValueKind == JsonValueKind.Number ? ws.GetSingle() : 4.0f,
                MaskOffset = ReadVec2(bg, "_maskOffset", new Vector2(0.5f, 0.5f)),
                BackEffectOffset = ReadVec3(bg, "BackEffectOffset"),
                ShowFrontEffectAtBackOfLeaderSkin = bg.TryGetProperty("ShowFrontEffectAtBackOfLeaderSkin", out var sf) && ReadBoolOrInt(sf),
                UseEmissionColor = bg.TryGetProperty("_useEmissionColor", out var ue) && ReadBoolOrInt(ue),
                EmissionColor = ReadHdrColor(bg, "_emissionColor", new Color(1f, 0.85f, 0.4f, 1f)),
                EmissionPower = bg.TryGetProperty("_emissionPower", out var ep) && ep.ValueKind == JsonValueKind.Number ? ep.GetSingle() : 0f,
            };
            break;
        }

        return new LeaderSpineParam
        {
            SkelName = skelName,
            MainScale = mainScale,
            BgScale = bgScale,
            DefaultMix = defaultMix,
            BgDefaultMix = bgDefaultMix,
            InitialSkinName = initialSkin,
            TimeScale = timeScale,
            BgInitialSkinName = bgAnim?.InitialSkinName ?? "",
            MainInitialAnimationName = mainAnim?.InitialAnimationName ?? "",
            BgInitialAnimationName = bgAnim?.InitialAnimationName ?? "",
            BgTimeScale = bgAnim?.TimeScale ?? 1f,
            MainInitialFlipX = mainAnim?.FlipX, MainInitialFlipY = mainAnim?.FlipY,
            BgInitialFlipX = bgAnim?.FlipX, BgInitialFlipY = bgAnim?.FlipY,
            MainUseClipping = mainAnim?.UseClipping, BgUseClipping = bgAnim?.UseClipping,
            MainSkeletonName = mainStem, BgSkeletonName = bgStem,
            MainSkeletonPathId = PathId(mainSda, "skeletonJSON"),
            BgSkeletonPathId = PathId(bgSda, "skeletonJSON"),
            MainSkeletonDataAssetPathId = reliable ? mainAnim?.SkeletonDataAssetPathId : null,
            BgSkeletonDataAssetPathId = reliable ? bgAnim?.SkeletonDataAssetPathId : null,
            MainAtlasAssetPathIds = AtlasIds(mainSda), BgAtlasAssetPathIds = AtlasIds(bgSda),
            HasReliableAnimationIdentity = reliable, AnimationComponents = components,
            SkinType = _skinTypes.TryGetValue(skelName, out int skinType) ? skinType : null,
            DisplayControlScene = displayScene,
            ShowBackSpineList = showBack, HomeEmoteList = homeEmotes,
            IsPlayExcitePlayable = playExcite, FinishBlowDestroyLeaderType = finishBlow,
            IsOppoExcite = isOppoExcite,
            IsSkipAdjustment = isSkipAdj,
            IsSkipOpponentEvolveTimeline = isSkipOppoEvo,
            IntervalDefines = intervals,
            BattleResultIntervalDefines = resIntervals,
            EvolveStagings = stagings,
            EvolveVfx = vfxSettings,
            BgController = bgCtrl,
        };
    }

    /// <summary>兼容 leader_params_all.json（数组）与 spine_params_samples.json（单对象）。</summary>
    private static IEnumerable<JsonElement> EnumerateComponent(JsonElement obj, string propName)
    {
        if (!obj.TryGetProperty(propName, out var el)) yield break;
        if (el.ValueKind == JsonValueKind.Object)
        {
            yield return el;
        }
        else if (el.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in el.EnumerateArray())
                if (item.ValueKind == JsonValueKind.Object)
                    yield return item;
        }
    }

    private static void ParseIntervals(JsonElement disp, string propName, List<IntervalDefine> dst)
    {
        if (!disp.TryGetProperty(propName, out var arr) || arr.ValueKind != JsonValueKind.Array)
            return;
        foreach (var item in arr.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            float aspect = item.TryGetProperty("_aspect", out var a) && a.ValueKind == JsonValueKind.Number ? a.GetSingle() : 1.777778f;
            float scale = item.TryGetProperty("_scale", out var s) && s.ValueKind == JsonValueKind.Number ? s.GetSingle() : 1f;
            Vector2 off = ReadVec2(item, "_offset", Vector2.Zero);
            Vector2 addOff = ReadVec2(item, "_additionalOffset", Vector2.Zero);
            dst.Add(new IntervalDefine { Aspect = aspect, Offset = off, AdditionalOffset = addOff, Scale = scale });
        }
        dst.Sort((x, y) => x.Aspect.CompareTo(y.Aspect));
    }

    private static void ParseEvolveStagings(JsonElement evo, List<EvolveStagingEntry> dst)
    {
        if (!evo.TryGetProperty("_evolveStagings", out var arr) || arr.ValueKind != JsonValueKind.Array)
            return;
        foreach (var item in arr.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            string anim = item.TryGetProperty("AnimationName", out var an) && an.ValueKind == JsonValueKind.String ? an.GetString() : "";
            bool useEnd = item.TryGetProperty("UseAnimationFrameEnd", out var ue) && ReadBoolOrInt(ue);
            int offFrame = item.TryGetProperty("EvolveOffsetFrame", out var of) && of.ValueKind == JsonValueKind.Number ? of.GetInt32() : 0;
            int outFrame = item.TryGetProperty("EvolveOutOffsetFrame", out var ouf) && ouf.ValueKind == JsonValueKind.Number ? ouf.GetInt32() : 0;
            if (!string.IsNullOrEmpty(anim))
                dst.Add(new EvolveStagingEntry
                {
                    AnimationName = anim,
                    UseAnimationFrameEnd = useEnd,
                    EvolveOffsetFrame = offFrame,
                    EvolveOutOffsetFrame = outFrame,
                });
        }
    }

    private static Vector2 ReadVec2(JsonElement obj, string prop, Vector2 fallback)
    {
        if (!obj.TryGetProperty(prop, out var v) || v.ValueKind != JsonValueKind.Object)
            return fallback;
        float x = v.TryGetProperty("x", out var xv) && xv.ValueKind == JsonValueKind.Number ? xv.GetSingle() : fallback.X;
        float y = v.TryGetProperty("y", out var yv) && yv.ValueKind == JsonValueKind.Number ? yv.GetSingle() : fallback.Y;
        return new Vector2(x, y);
    }

    private static Vector3 ReadVec3(JsonElement obj, string prop)
    {
        if (!obj.TryGetProperty(prop, out var v) || v.ValueKind != JsonValueKind.Object)
            return Vector3.Zero;
        float x = v.TryGetProperty("x", out var xv) && xv.ValueKind == JsonValueKind.Number ? xv.GetSingle() : 0f;
        float y = v.TryGetProperty("y", out var yv) && yv.ValueKind == JsonValueKind.Number ? yv.GetSingle() : 0f;
        float z = v.TryGetProperty("z", out var zv) && zv.ValueKind == JsonValueKind.Number ? zv.GetSingle() : 0f;
        return new Vector3(x, y, z);
    }

    private static BgControllerParam.MaskKey[] ReadMaskCurve(JsonElement bg)
    {
        if (!bg.TryGetProperty("_processCurve", out var curve) || curve.ValueKind != JsonValueKind.Object
            || !curve.TryGetProperty("m_Curve", out var keys) || keys.ValueKind != JsonValueKind.Array)
            return Array.Empty<BgControllerParam.MaskKey>();
        var result = new List<BgControllerParam.MaskKey>();
        foreach (var key in keys.EnumerateArray())
        {
            if (key.ValueKind != JsonValueKind.Object) continue;
            float Read(string name, float fallback = 0f) => key.TryGetProperty(name, out var v)
                && v.ValueKind == JsonValueKind.Number && v.TryGetSingle(out float f) && float.IsFinite(f) ? f : fallback;
            int mode = (int)Read("weightedMode");
            result.Add(new(Read("time"), Read("value"), Read("inSlope"), Read("outSlope"),
                (mode & 1) != 0 ? Read("inWeight", 1f / 3f) : 1f / 3f,
                (mode & 2) != 0 ? Read("outWeight", 1f / 3f) : 1f / 3f));
        }
        return result.ToArray();
    }

    private static Color ReadHdrColor(JsonElement obj, string prop, Color fallback)
    {
        if (!obj.TryGetProperty(prop, out var c) || c.ValueKind != JsonValueKind.Object)
            return fallback;
        float r = c.TryGetProperty("r", out var rv) && rv.ValueKind == JsonValueKind.Number ? rv.GetSingle() : fallback.R;
        float g = c.TryGetProperty("g", out var gv) && gv.ValueKind == JsonValueKind.Number ? gv.GetSingle() : fallback.G;
        float b = c.TryGetProperty("b", out var bv) && bv.ValueKind == JsonValueKind.Number ? bv.GetSingle() : fallback.B;
        float peak = MathF.Max(1f, MathF.Max(r, MathF.Max(g, b)));
        return new Color(Math.Clamp(r / peak, 0f, 1f), Math.Clamp(g / peak, 0f, 1f), Math.Clamp(b / peak, 0f, 1f), 1f);
    }

    private static bool ReadBoolOrInt(JsonElement el) => el.ValueKind switch
    {
        JsonValueKind.True => true,
        JsonValueKind.Number => el.GetInt32() != 0,
        _ => false,
    };
}
