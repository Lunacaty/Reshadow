using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ShadowverseFan.Ui.Spine;

// Local Unity transforms, not CSV portrait offsets or screen pixels.
public sealed record SpinePrefabTransform(Godot.Vector3 Position, Godot.Vector3 Scale, Godot.Quaternion Rotation);
public sealed class Gen1BattlePrefabParam
{
    public SpinePrefabTransform RootTransform { get; init; }
    public SpinePrefabTransform AnimationTransform { get; init; }
    public SpinePrefabTransform FrontTransform { get; init; }
    public SpinePrefabTransform BackTransform { get; init; }
    public SpinePrefabTransform FrontMecanim { get; init; }
    public SpinePrefabTransform BackMecanim { get; init; }
    public IReadOnlyDictionary<string, float> ClipDurations { get; init; } = new Dictionary<string, float>();
    public IReadOnlyDictionary<string, (int MotionId, int FaceId)> Emotes { get; init; } = new Dictionary<string, (int, int)>();
}

// Exact original SkeletonMecanim.skeletonDataAsset path ID binding, extracted
// from local Unity bundles. Blank native skin is Spine's default skin.
public sealed class Gen1SkeletonIdentityParam
{
    public string AssetName { get; init; } = "";
    public string MecanimGameObject { get; init; } = "";
    public long SkeletonDataAssetPathId { get; init; }
    public long? SkeletonJsonPathId { get; init; }
    public IReadOnlyList<long> AtlasPathIds { get; init; } = Array.Empty<long>();
    public float Scale { get; init; }
    public float DefaultMix { get; init; }
    public string NativeInitialSkinName { get; init; } = "";
    public string InitialSkinName => string.IsNullOrEmpty(NativeInitialSkinName) ? "default" : NativeInitialSkinName;
    public bool InitialFlipX { get; init; }
    public bool InitialFlipY { get; init; }
}

public sealed class SpineLeaderEntry
{
    public string Id { get; init; } = "";          // e.g. "spine:class_1001" or "spine1:1"
    public string RawCode { get; init; } = "";     // e.g. "class_1001" or "gen1_1"
    public string NumericCode { get; init; } = ""; // e.g. "1001" or "1"
    public string DisplayNameZh { get; init; } = "";
    public string ClassHintZh { get; init; } = "";
    public string SkelPath { get; init; } = "";
    public string AtlasPath { get; init; } = "";
    public string BgSkelPath { get; init; } = "";
    public string BgAtlasPath { get; init; } = "";

    // 一代主战者（Spine 3.8.97 JSON）扩展元数据（来自 class_chara_master.csv / gen1_leaders.json）
    public bool IsGen1 { get; init; }
    public float Gen1PosX { get; init; }
    public float Gen1PosY { get; init; }
    public float Gen1Scale { get; init; } = 1f;
    public bool IsHighRank { get; init; }
    public bool BattleSkinReverse { get; init; }
    public bool IsOpponentReverse { get; init; }
    public int EvolutionDelayFrame { get; init; }
    public bool IsNoEvolveShift { get; init; }
    public bool IsEvolveSkin { get; init; }
    public bool HasGen1Master { get; init; }
    public string Gen1InitialSkinName { get; init; } = "";
    public string Gen1ResetFaceSkinName { get; init; } = "";
    public string Gen1BgInitialSkinName { get; init; } = "";
    public Gen1SkeletonIdentityParam Gen1FrontIdentity { get; init; }
    public Gen1SkeletonIdentityParam Gen1BackIdentity { get; init; }
    public Gen1BattlePrefabParam Gen1BattlePrefab { get; init; }
    public int? SkinType { get; init; }
    public bool? IsOnlyJpn { get; init; }
    public int? BaseSkinId { get; init; }
}

/// <summary>
/// 外置 Spine 4.2 主战者热加载扫描器：
///   · 优先扫描 <ContentPaths.Root>/leaders/spine/（及子目录），并兼容读取外置 05-Spine主战者/LeaderSkin 目录；
///   · 自动加载 LeaderSkin_index.json（源自 docs/272-主战者资源交接.md），补全全部 137 个真实角色名与职业标签；
///   · 支持运行时调用 Reload() 热重载外置主战包，无需重启游戏。
/// </summary>
public static class SpineLeaderCatalog
{
    private static readonly Regex MainClassRegex = new(@"^class_(\d+)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly HashSet<string> StoryEnemyIds = new(StringComparer.OrdinalIgnoreCase)
    {
        "9011", "9013", "9015", "9016", "9017"
    };

    private static readonly object LockObj = new();
    private static List<SpineLeaderEntry> _cached;
    private static readonly List<string> _resolvedDirs = new();

    public static IReadOnlyList<string> ResolvedDirectories
    {
        get
        {
            EnsureScanned();
            return _resolvedDirs;
        }
    }

    public static IReadOnlyList<SpineLeaderEntry> All
    {
        get
        {
            EnsureScanned();
            return _cached;
        }
    }

    public static void Reload()
    {
        lock (LockObj)
        {
            _cached = null;
            _resolvedDirs.Clear();
        }
        EnsureScanned();
    }

    private static List<string> FindAllSpineSearchDirs()
    {
        string root = ContentPaths.Root ?? "";
        string baseDir = AppContext.BaseDirectory ?? "";
        string cwd = Directory.GetCurrentDirectory();

        string[] candidates =
        {
            Path.Combine(root, "leaders", "spine"),
            Path.Combine(root, "leaders", "spine", "LeaderSkin"),
            Path.Combine(root, "assets", "spine", "LeaderSkin"),
            Path.Combine(root, "assets", "影之诗素材", "05-Spine主战者", "LeaderSkin"),
            Path.GetFullPath(Path.Combine(root, "..", "assets", "影之诗素材", "05-Spine主战者", "LeaderSkin")),
            Path.GetFullPath(Path.Combine(root, "..", "..", "assets", "影之诗素材", "05-Spine主战者", "LeaderSkin")),
            Path.Combine(baseDir, "leaders", "spine"),
            Path.GetFullPath(Path.Combine(baseDir, "..", "..", "assets", "影之诗素材", "05-Spine主战者", "LeaderSkin")),
            Path.Combine(cwd, "leaders", "spine"),
            Path.GetFullPath(Path.Combine(cwd, "..", "assets", "影之诗素材", "05-Spine主战者", "LeaderSkin")),
            Path.GetFullPath(Path.Combine(cwd, "..", "..", "assets", "影之诗素材", "05-Spine主战者", "LeaderSkin")),
        };

        var dirs = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var c in candidates)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(c) || !Directory.Exists(c)) continue;
                string full = Path.GetFullPath(c);
                if (seen.Add(full)) dirs.Add(full);
            }
            catch { }
        }
        return dirs;
    }

    private static Dictionary<string, string> LoadChineseNameOverrides(List<string> spineDirs)
    {
        var zh = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string root = ContentPaths.Root ?? "";
        var candidates = new List<string>
        {
            Path.Combine(root, "leaders", "spine", "names_zh.json"),
            Path.Combine(root, "leaders", "names_zh.json"),
        };
        foreach (var d in spineDirs)
            candidates.Add(Path.Combine(d, "names_zh.json"));

        foreach (var p in candidates)
        {
            try
            {
                if (!File.Exists(p)) continue;
                using var doc = JsonDocument.Parse(File.ReadAllText(p));
                if (doc.RootElement.ValueKind != JsonValueKind.Object) continue;
                foreach (var prop in doc.RootElement.EnumerateObject())
                {
                    if (prop.Value.ValueKind == JsonValueKind.String && !zh.ContainsKey(prop.Name))
                    {
                        string val = (prop.Value.GetString() ?? "").Trim();
                        if (val.Length > 0) zh[prop.Name] = val;
                    }
                }
                if (zh.Count > 0) break;
            }
            catch { }
        }
        return zh;
    }

    private static Dictionary<string, (string name, int classId, int? skinType, bool? onlyJpn, int? baseSkin)> LoadNameIndex(List<string> spineDirs)
    {
        var map = new Dictionary<string, (string, int, int?, bool?, int?)>(StringComparer.OrdinalIgnoreCase);
        string root = ContentPaths.Root ?? "";

        var indexCandidates = new List<string>
        {
            Path.Combine(root, "leaders", "spine", "LeaderSkin_index.json"),
            Path.Combine(root, "leaders", "LeaderSkin_index.json"),
            Path.GetFullPath(Path.Combine(root, "..", "assets", "影之诗素材", "05-Spine主战者", "LeaderSkin_index.json")),
            Path.GetFullPath(Path.Combine(root, "..", "..", "assets", "影之诗素材", "05-Spine主战者", "LeaderSkin_index.json")),
        };
        foreach (var d in spineDirs)
        {
            indexCandidates.Add(Path.Combine(d, "LeaderSkin_index.json"));
            var parent = Directory.GetParent(d)?.FullName;
            if (!string.IsNullOrEmpty(parent))
                indexCandidates.Add(Path.Combine(parent, "LeaderSkin_index.json"));
        }

        foreach (var path in indexCandidates)
        {
            try
            {
                if (!File.Exists(path)) continue;
                using var doc = JsonDocument.Parse(File.ReadAllText(path));
                if (!doc.RootElement.TryGetProperty("master", out var master)
                    || master.ValueKind != JsonValueKind.Object)
                    continue;

                foreach (var prop in master.EnumerateObject())
                {
                    if (map.ContainsKey(prop.Name)) continue;
                    string name = "";
                    int classId = 0;
                    if (prop.Value.TryGetProperty("LeaderSkinName", out var nm) && nm.ValueKind == JsonValueKind.String)
                        name = (nm.GetString() ?? "").Trim();
                    if (prop.Value.TryGetProperty("ClassId", out var cid) && cid.ValueKind == JsonValueKind.Number)
                        classId = cid.GetInt32();
                    int? skinType = prop.Value.TryGetProperty("SkinType", out var st) && st.TryGetInt32(out int stv) ? stv : null;
                    bool? onlyJpn = prop.Value.TryGetProperty("IsOnlyJpn", out var jp) &&
                        jp.ValueKind is JsonValueKind.True or JsonValueKind.False ? jp.GetBoolean() : null;
                    int? baseSkin = prop.Value.TryGetProperty("BaseSkinId", out var bs) && bs.TryGetInt32(out int bsv) ? bsv : null;
                    if (!string.IsNullOrEmpty(name))
                        map[prop.Name] = (name, classId, skinType, onlyJpn, baseSkin);
                }
                if (map.Count > 0) break;
            }
            catch { }
        }
        return map;
    }

    private static string ClassIdToZh(int classId) => classId switch
    {
        1 => "精灵",
        2 => "皇家",
        3 => "巫师",
        4 => "龙族",
        5 => "梦魇",
        6 => "主教",
        7 => "超越者",
        99 => "全职业",
        _ => "",
    };

    // Story variant 1334 has only allied a clips. Its declared base 1004
    // has the same idle and all three b clips. Keep the entire original rig
    // together: the two exports differ in slot names and atlas packing.
    internal static SpineLeaderEntry OpponentModel(string id)
    {
        if (id != "spine:class_1334") return null;
        var variant = All.FirstOrDefault(x => x.Id == id);
        if (variant?.BaseSkinId != 1004) return null;
        var basis = All.FirstOrDefault(x => x.Id == "spine:class_1004");
        if (basis == null || !IsPackagedFront(variant.RawCode, variant.SkelPath)
            || !IsPackagedFront(basis.RawCode, basis.SkelPath)) return null;
        return basis;
    }

    private static bool IsPackagedFront(string code, string path)
        => Gen2NativePrefabCatalog.Bind(Gen2NativePrefabCatalog.Find(code)?.Front, path) != null;

    private static void EnsureScanned()
    {
        if (_cached != null) return;
        lock (LockObj)
        {
            if (_cached != null) return;
            var list = new List<SpineLeaderEntry>();
            var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            var dirs = FindAllSpineSearchDirs();
            _resolvedDirs.Clear();
            _resolvedDirs.AddRange(dirs);

            var nameIndex = LoadNameIndex(dirs);
            var zhNames = LoadChineseNameOverrides(dirs);

            foreach (var dir in dirs)
            {
                try
                {
                    // 同时扫描当前目录和一层子目录（便于用户按包放入 leaders/spine/<pack>/）
                    var scanTargets = new List<string> { dir };
                    foreach (var sub in Directory.GetDirectories(dir))
                        scanTargets.Add(sub);

                    foreach (var target in scanTargets)
                    {
                        foreach (var skel in Directory.GetFiles(target, "*.skel"))
                        {
                            string baseName = Path.GetFileNameWithoutExtension(skel);
                            if (baseName.EndsWith("_bg", StringComparison.OrdinalIgnoreCase)
                                || baseName.EndsWith("_beijing", StringComparison.OrdinalIgnoreCase)
                                || baseName.StartsWith("vs_", StringComparison.OrdinalIgnoreCase))
                                continue;
                            // This specific export contains only shop_* clips. Leave
                            // custom replacements under the same filename usable.
                            if (baseName == "class_8007" && IsPackagedFront(baseName, skel)) continue;

                            string atlas = Path.Combine(target, baseName + ".atlas");
                            if (!File.Exists(atlas)) continue;

                            string id = "spine:" + baseName.ToLowerInvariant();
                            if (!seenIds.Add(id)) continue;

                            string num = "";
                            string display = baseName;
                            string classHint = "";

                            var m = MainClassRegex.Match(baseName);
                            if (m.Success)
                            {
                                num = m.Groups[1].Value;
                                bool hasMaster = nameIndex.TryGetValue(num, out var info);
                                if (hasMaster) classHint = ClassIdToZh(info.classId);

                                if (zhNames.TryGetValue(num, out var zhName))
                                {
                                    display = zhName;
                                }
                                else if (hasMaster)
                                {
                                    display = info.name;
                                }
                                else if (StoryEnemyIds.Contains(num))
                                {
                                    display = $"剧情主战 #{num}";
                                    classHint = "剧情/敌方";
                                }
                                else
                                {
                                    display = $"主战 #{num}";
                                }
                            }

                            string bgSkel = "";
                            string bgAtlas = "";
                            foreach (string suffix in new[] { "_bg", "_beijing" })
                            {
                                string candSkel = Path.Combine(target, baseName + suffix + ".skel");
                                string candAtlas = Path.Combine(target, baseName + suffix + ".atlas");
                                if (File.Exists(candSkel) && File.Exists(candAtlas))
                                {
                                    bgSkel = candSkel;
                                    bgAtlas = candAtlas;
                                    break;
                                }
                            }

                            list.Add(new SpineLeaderEntry
                            {
                                Id = id,
                                RawCode = baseName,
                                NumericCode = num,
                                DisplayNameZh = display,
                                ClassHintZh = classHint,
                                SkelPath = skel,
                                AtlasPath = atlas,
                                BgSkelPath = bgSkel,
                                BgAtlasPath = bgAtlas,
                                SkinType = num.Length > 0 && nameIndex.TryGetValue(num, out var info2) ? info2.skinType : null,
                                IsOnlyJpn = num.Length > 0 && nameIndex.TryGetValue(num, out var info3) ? info3.onlyJpn : null,
                                BaseSkinId = num.Length > 0 && nameIndex.TryGetValue(num, out var info4) ? info4.baseSkin : null,
                            });
                        }
                    }
                }
                catch { }
            }

            // 扫描一代主战者（Spine 3.8.97 JSON）
            ScanGen1Leaders(list, seenIds);

            list.Sort((a, b) =>
            {
                if (a.IsGen1 != b.IsGen1) return a.IsGen1 ? 1 : -1;
                bool pa = long.TryParse(a.NumericCode, out long na);
                bool pb = long.TryParse(b.NumericCode, out long nb);
                if (pa && pb && na != nb) return na.CompareTo(nb);
                return string.Compare(a.RawCode, b.RawCode, StringComparison.OrdinalIgnoreCase);
            });

            _cached = list;
        }
    }

    private sealed class Gen1Meta
    {
        public string Name = "";
        public int Clan;
        public float PosX;
        public float PosY;
        public float Scale = 1f;
        public bool IsHighRank;
        public bool BattleSkinReverse;
        public bool IsOpponentReverse;
        public int EvolutionDelayFrame;
        public bool IsNoEvolveShift;
        public bool IsEvolveSkin;
        public string InitialSkinName = ""; // ResetFace inventory fallback, not prefab initial.
        public Gen1BattlePrefabParam BattlePrefab;
        public Gen1SkeletonIdentityParam FrontIdentity;
        public Gen1SkeletonIdentityParam BackIdentity;
    }

    private static string Gen1ClanToZh(int clan) => clan switch
    {
        1 => "精灵",
        2 => "皇家",
        3 => "巫师",
        4 => "龙族",
        5 => "死灵",
        6 => "吸血鬼",
        7 => "主教",
        8 => "复仇者",
        _ => "",
    };

    private static List<string> FindAllGen1SearchDirs()
    {
        string root = ContentPaths.Root ?? "";
        string baseDir = AppContext.BaseDirectory ?? "";
        string cwd = Directory.GetCurrentDirectory();

        string[] candidates =
        {
            Path.Combine(root, "leaders", "spine_gen1"),
            Path.GetFullPath(Path.Combine(root, "..", "leaders", "spine_gen1")),
            Path.Combine(root, "assets", "影之诗素材", "06-一代主战者"),
            Path.GetFullPath(Path.Combine(root, "..", "assets", "影之诗素材", "06-一代主战者")),
            Path.GetFullPath(Path.Combine(root, "..", "..", "assets", "影之诗素材", "06-一代主战者")),
            Path.Combine(baseDir, "leaders", "spine_gen1"),
            Path.GetFullPath(Path.Combine(baseDir, "..", "..", "assets", "影之诗素材", "06-一代主战者")),
            Path.Combine(cwd, "leaders", "spine_gen1"),
            Path.GetFullPath(Path.Combine(cwd, "..", "assets", "影之诗素材", "06-一代主战者")),
            Path.GetFullPath(Path.Combine(cwd, "..", "..", "assets", "影之诗素材", "06-一代主战者")),
        };

        var dirs = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var c in candidates)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(c) || !Directory.Exists(c)) continue;
                string full = Path.GetFullPath(c);
                if (seen.Add(full)) dirs.Add(full);
            }
            catch { }
        }
        return dirs;
    }

    private static Dictionary<string, Gen1Meta> LoadGen1Metadata(List<string> gen1Dirs)
    {
        var map = new Dictionary<string, Gen1Meta>(StringComparer.OrdinalIgnoreCase);

        // 1) 优先读取 _meta/class_chara_master.csv（或目录内 class_chara_master.csv）
        foreach (var dir in gen1Dirs)
        {
            string[] csvCands =
            {
                Path.Combine(dir, "_meta", "class_chara_master.csv"),
                Path.Combine(dir, "class_chara_master.csv"),
            };
            foreach (var csv in csvCands)
            {
                if (!File.Exists(csv)) continue;
                try
                {
                    var lines = File.ReadAllLines(csv);
                    if (lines.Length < 2) continue;
                    var headers = lines[0].Split(',');
                    int idxId = Array.IndexOf(headers, "skin_id");
                    if (idxId < 0) idxId = Array.IndexOf(headers, "class_chara_id");
                    int idxName = Array.IndexOf(headers, "class_chara_name");
                    int idxDesc = Array.IndexOf(headers, "description");
                    int idxClan = Array.IndexOf(headers, "clan");
                    int idxPx = Array.IndexOf(headers, "position_x");
                    int idxPy = Array.IndexOf(headers, "position_y");
                    int idxScale = Array.IndexOf(headers, "scale");
                    int idxHr = Array.IndexOf(headers, "is_high_rank");
                    int idxRev = Array.IndexOf(headers, "battle_skin_reverse");
                    int idxOppRev = Array.IndexOf(headers, "is_opponent_reverse");
                    int idxDelay = Array.IndexOf(headers, "evolution_delay_frame");

                    for (int i = 1; i < lines.Length; i++)
                    {
                        if (string.IsNullOrWhiteSpace(lines[i])) continue;
                        var cols = lines[i].Split(',');
                        if (idxId < 0 || idxId >= cols.Length) continue;
                        string key = cols[idxId].Trim();
                        if (string.IsNullOrEmpty(key) || map.ContainsKey(key)) continue;

                        string rawName = idxName >= 0 && idxName < cols.Length ? cols[idxName].Trim() : "";
                        if (rawName.StartsWith("CC_", StringComparison.OrdinalIgnoreCase))
                            rawName = rawName.Substring(3);
                        if (string.IsNullOrEmpty(rawName) && idxDesc >= 0 && idxDesc < cols.Length)
                            rawName = cols[idxDesc].Trim();

                        var meta = new Gen1Meta { Name = rawName };
                        if (idxClan >= 0 && idxClan < cols.Length && int.TryParse(cols[idxClan], out int cl)) meta.Clan = cl;
                        if (idxPx >= 0 && idxPx < cols.Length && float.TryParse(cols[idxPx], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float px)) meta.PosX = px;
                        if (idxPy >= 0 && idxPy < cols.Length && float.TryParse(cols[idxPy], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float py)) meta.PosY = py;
                        if (idxScale >= 0 && idxScale < cols.Length && float.TryParse(cols[idxScale], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float sc) && sc > 0.05f) meta.Scale = sc;
                        if (idxHr >= 0 && idxHr < cols.Length) meta.IsHighRank = cols[idxHr].Trim() == "1";
                        if (idxRev >= 0 && idxRev < cols.Length) meta.BattleSkinReverse = cols[idxRev].Trim() == "1";
                        if (idxOppRev >= 0 && idxOppRev < cols.Length) meta.IsOpponentReverse = cols[idxOppRev].Trim() == "1";
                        if (idxDelay >= 0 && idxDelay < cols.Length && int.TryParse(cols[idxDelay], out int dl)) meta.EvolutionDelayFrame = dl;

                        map[key] = meta;
                    }
                }
                catch { }
            }
            if (map.Count > 0) break;
        }

        // 2) 补充读取 gen1_leaders.json（以防仅有 gen1_leaders.json）
        foreach (var dir in gen1Dirs)
        {
            string jsonPath = Path.Combine(dir, "gen1_leaders.json");
            if (!File.Exists(jsonPath)) continue;
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(jsonPath));
                if (doc.RootElement.ValueKind != JsonValueKind.Object) continue;
                foreach (var prop in doc.RootElement.EnumerateObject())
                {
                    if (!prop.Value.TryGetProperty("master", out var m) || m.ValueKind != JsonValueKind.Object) continue;

                    string rawName = m.TryGetProperty("class_chara_name", out var cn) ? (cn.GetString() ?? "").Trim() : "";
                    if (rawName.StartsWith("CC_", StringComparison.OrdinalIgnoreCase))
                        rawName = rawName.Substring(3);
                    if (string.IsNullOrEmpty(rawName) && m.TryGetProperty("description", out var ds))
                        rawName = (ds.GetString() ?? "").Trim();

                    if (!map.TryGetValue(prop.Name, out var meta)) meta = new Gen1Meta { Name = rawName };
                    if (m.TryGetProperty("clan", out var cl) && int.TryParse(cl.GetString(), out int cli)) meta.Clan = cli;
                    if (m.TryGetProperty("position_x", out var px) && float.TryParse(px.GetString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float pxv)) meta.PosX = pxv;
                    if (m.TryGetProperty("position_y", out var py) && float.TryParse(py.GetString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float pyv)) meta.PosY = pyv;
                    if (m.TryGetProperty("scale", out var sc) && float.TryParse(sc.GetString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float scv) && scv > 0.05f) meta.Scale = scv;
                    if (m.TryGetProperty("is_high_rank", out var hr)) meta.IsHighRank = hr.GetString() == "1";
                    if (m.TryGetProperty("battle_skin_reverse", out var rv)) meta.BattleSkinReverse = rv.GetString() == "1";
                    if (m.TryGetProperty("is_opponent_reverse", out var orv)) meta.IsOpponentReverse = orv.GetString() == "1";
                    if (m.TryGetProperty("evolution_delay_frame", out var ed) && int.TryParse(ed.GetString(), out int edv)) meta.EvolutionDelayFrame = edv;

                    if (m.TryGetProperty("is_no_evolve_shift", out var ns)) meta.IsNoEvolveShift = ns.GetString() == "1";
                    if (m.TryGetProperty("is_evolve_skin", out var es)) meta.IsEvolveSkin = es.GetString() == "1";
                    if (prop.Value.TryGetProperty("skins", out var names) && names.ValueKind == JsonValueKind.Array)
                    {
                        var available = names.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String)
                            .Select(x => x.GetString()).ToHashSet(StringComparer.Ordinal);
                        meta.InitialSkinName = available.Contains("skin_01") ? "skin_01"
                            : available.Contains("default") ? "default" : "";
                    }
                    map[prop.Name] = meta;
                }
            }
            catch { }
        }

        foreach (var dir in gen1Dirs)
        {
            string file = Path.Combine(dir, "gen1_battle_prefab.json");
            if (!File.Exists(file)) continue;
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(file));
                foreach (var prop in doc.RootElement.EnumerateObject())
                {
                    if (!map.TryGetValue(prop.Name, out var meta))
                        map[prop.Name] = meta = new Gen1Meta();
                    if (meta.BattlePrefab != null || !prop.Value.TryGetProperty("transforms", out var transforms)) continue;
                    string front = "class_" + prop.Name;
                    var clips = new Dictionary<string, float>(StringComparer.Ordinal);
                    var emotes = new Dictionary<string, (int, int)>(StringComparer.Ordinal);
                    if (prop.Value.TryGetProperty("clips", out var rawClips))
                        foreach (var clip in rawClips.EnumerateObject())
                            if (clip.Value.ValueKind == JsonValueKind.Array && clip.Value.GetArrayLength() >= 2)
                                clips[clip.Name] = clip.Value[1].GetSingle();
                    if (prop.Value.TryGetProperty("emote", out var rawEmotes))
                        foreach (var em in rawEmotes.EnumerateObject())
                            if (em.Value.ValueKind == JsonValueKind.Array && em.Value.GetArrayLength() >= 2)
                                emotes[em.Name] = (em.Value[0].GetInt32(), em.Value[1].GetInt32());
                    meta.BattlePrefab = new Gen1BattlePrefabParam
                    {
                        RootTransform = ReadPrefabTransform(transforms, front),
                        AnimationTransform = ReadPrefabTransform(transforms, "AnimationTransform"),
                        FrontTransform = ReadPrefabTransform(transforms, "front"),
                        BackTransform = ReadPrefabTransform(transforms, "back"),
                        FrontMecanim = ReadPrefabTransform(transforms, "Spine Mecanim GameObject (" + front + ")"),
                        BackMecanim = ReadPrefabTransform(transforms, "Spine Mecanim GameObject (" + front + "1)"),
                        ClipDurations = clips, Emotes = emotes,
                    };
                    if (prop.Value.TryGetProperty("master", out var master))
                    {
                        if (master.TryGetProperty("is_no_evolve_shift", out var ns)) meta.IsNoEvolveShift = ns.GetString() == "1";
                        if (master.TryGetProperty("is_evolve_skin", out var es)) meta.IsEvolveSkin = es.GetString() == "1";
                    }
                }
            }
            catch (Exception ex) { Godot.GD.PushWarning($"[SpineLeader] unavailable Gen1 battle metadata ({file}): {ex.Message}"); }
        }
        foreach (var dir in gen1Dirs)
        {
            string file = Path.Combine(dir, "gen1_skeleton_identity.json");
            if (!File.Exists(file)) continue;
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(file));
                var root = doc.RootElement;
                if (!root.TryGetProperty("expected", out var expected) || expected.GetInt32() != 374
                    || !root.TryGetProperty("observed", out var observed) || observed.GetInt32() != 374
                    || root.GetProperty("errors").GetArrayLength() != 0 || root.GetProperty("unboundMecanim").GetArrayLength() != 0)
                    continue;
                foreach (var prop in root.GetProperty("leaders").EnumerateObject())
                {
                    if (!map.TryGetValue(prop.Name, out var meta))
                        map[prop.Name] = meta = new Gen1Meta();
                    var entry = prop.Value;
                    string stem = "class_" + prop.Name;
                    meta.FrontIdentity ??= ReadGen1Identity(entry, stem + "_SkeletonData");
                    meta.BackIdentity ??= ReadGen1Identity(entry, stem + "1_SkeletonData");
                }
            }
            catch (Exception ex) { Godot.GD.PushWarning($"[SpineLeader] original Gen1 identity metadata unavailable ({file}): {ex.Message}"); }
        }
        return map;
    }

    private static Gen1SkeletonIdentityParam ReadGen1Identity(JsonElement row, string assetName)
    {
        if (!row.TryGetProperty("skeletonDataAssets", out var assets) || !row.TryGetProperty("mecanim", out var mecs)) return null;
        var matches = assets.EnumerateArray().Where(x => x.TryGetProperty("name", out var n)
            && n.GetString() == assetName).ToArray();
        if (matches.Length != 1) return null;
        var sd = matches[0];
        long id = sd.GetProperty("pathId").GetInt64();
        var bindings = mecs.EnumerateArray().Where(x => x.TryGetProperty("skeletonDataAsset", out var ptr)
            && ptr.TryGetProperty("m_PathID", out var path) && path.GetInt64() == id).ToArray();
        if (bindings.Length != 1) return null;
        var m = bindings[0];
        return new Gen1SkeletonIdentityParam
        {
            AssetName = assetName, MecanimGameObject = m.GetProperty("gameObject").GetString() ?? "",
            SkeletonDataAssetPathId = id,
            SkeletonJsonPathId = sd.TryGetProperty("skeletonJson", out var sk) && sk.TryGetProperty("m_PathID", out var skp) ? skp.GetInt64() : null,
            AtlasPathIds = sd.GetProperty("atlases").EnumerateArray().Select(x => x.GetProperty("m_PathID").GetInt64()).ToList(),
            Scale = sd.GetProperty("scale").GetSingle(), DefaultMix = sd.GetProperty("defaultMix").GetSingle(),
            NativeInitialSkinName = m.GetProperty("initialSkinName").GetString() ?? "",
            InitialFlipX = m.GetProperty("initialFlipX").GetInt32() != 0,
            InitialFlipY = m.GetProperty("initialFlipY").GetInt32() != 0,
        };
    }

    private static SpinePrefabTransform ReadPrefabTransform(JsonElement transforms, string name)
    {
        if (!transforms.TryGetProperty(name, out var a) || a.ValueKind != JsonValueKind.Array || a.GetArrayLength() != 10) return null;
        float[] v = a.EnumerateArray().Select(x => x.GetSingle()).ToArray();
        if (v.Any(x => !float.IsFinite(x))) return null;
        return new SpinePrefabTransform(new Godot.Vector3(v[0], v[1], v[2]),
            new Godot.Vector3(v[3], v[4], v[5]), new Godot.Quaternion(v[6], v[7], v[8], v[9]));
    }

    private static Dictionary<string, string> LoadGen1ChineseNameOverrides(List<string> gen1Dirs)
    {
        var zh = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string root = ContentPaths.Root ?? "";
        var candidates = new List<string>
        {
            Path.Combine(root, "leaders", "spine_gen1", "names_zh.json"),
        };
        foreach (var d in gen1Dirs)
            candidates.Add(Path.Combine(d, "names_zh.json"));

        foreach (var p in candidates)
        {
            try
            {
                if (!File.Exists(p)) continue;
                using var doc = JsonDocument.Parse(File.ReadAllText(p));
                if (doc.RootElement.ValueKind != JsonValueKind.Object) continue;
                foreach (var prop in doc.RootElement.EnumerateObject())
                {
                    if (prop.Value.ValueKind == JsonValueKind.String && !zh.ContainsKey(prop.Name))
                    {
                        string val = (prop.Value.GetString() ?? "").Trim();
                        if (val.Length > 0) zh[prop.Name] = val;
                    }
                }
                if (zh.Count > 0) break;
            }
            catch { }
        }
        return zh;
    }

    private static (string skel, string atlas)? FindExactGen1Pair(string directory, string stem)
    {
        foreach (var ext in new[] { ".prefab", ".json" })
            foreach (string skel in Directory.GetFiles(directory, stem + ext, SearchOption.AllDirectories)
                         .OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
            {
                if (!string.Equals(Path.GetFileNameWithoutExtension(skel), stem, StringComparison.OrdinalIgnoreCase)) continue;
                string atlas = Path.Combine(Path.GetDirectoryName(skel) ?? directory, stem + ".atlas");
                if (File.Exists(atlas)) return (skel, atlas);
            }
        return null;
    }

    private static void ScanGen1Leaders(List<SpineLeaderEntry> list, HashSet<string> seenIds)
    {
        var gen1Dirs = FindAllGen1SearchDirs();
        if (gen1Dirs.Count == 0) return;
        foreach (var d in gen1Dirs)
            if (!_resolvedDirs.Contains(d)) _resolvedDirs.Add(d);

        var metaMap = LoadGen1Metadata(gen1Dirs);
        var zhNames = LoadGen1ChineseNameOverrides(gen1Dirs);

        foreach (var rootDir in gen1Dirs)
        {
            try
            {
                foreach (var sub in Directory.GetDirectories(rootDir))
                {
                    string folderName = Path.GetFileName(sub);
                    if (string.IsNullOrEmpty(folderName) || folderName.StartsWith("_")) continue;

                    string id = "spine1:" + folderName.ToLowerInvariant();
                    if (seenIds.Contains(id)) continue;

                    // Exact class_<id> pair, never arbitrary first prefab or metadata JSON.
                    string stem = "class_" + folderName;
                    var pair = FindExactGen1Pair(sub, stem);
                    if (pair == null) continue;
                    var backPair = FindExactGen1Pair(sub, stem + "1");

                    seenIds.Add(id);

                    metaMap.TryGetValue(folderName, out var meta);
                    string display = zhNames.TryGetValue(folderName, out var zhNm) && !string.IsNullOrWhiteSpace(zhNm)
                        ? zhNm
                        : (!string.IsNullOrWhiteSpace(meta?.Name) ? meta.Name : $"一代主战 #{folderName}");
                    string clanHint = meta != null ? Gen1ClanToZh(meta.Clan) : "";

                    list.Add(new SpineLeaderEntry
                    {
                        Id = id,
                        RawCode = "gen1_" + folderName,
                        NumericCode = folderName,
                        DisplayNameZh = display,
                        ClassHintZh = clanHint,
                        SkelPath = pair.Value.skel,
                        AtlasPath = pair.Value.atlas,
                        BgSkelPath = meta?.IsHighRank == true && backPair.HasValue ? backPair.Value.skel : "",
                        BgAtlasPath = meta?.IsHighRank == true && backPair.HasValue ? backPair.Value.atlas : "",
                        IsGen1 = true,
                        Gen1PosX = meta?.PosX ?? 0f,
                        Gen1PosY = meta?.PosY ?? 0f,
                        Gen1Scale = meta?.Scale ?? 1f,
                        IsHighRank = meta?.IsHighRank ?? false,
                        BattleSkinReverse = meta?.BattleSkinReverse ?? false,
                        IsOpponentReverse = meta?.IsOpponentReverse ?? false,
                        EvolutionDelayFrame = meta?.EvolutionDelayFrame ?? 0,
                        IsNoEvolveShift = meta?.IsNoEvolveShift ?? false,
                        IsEvolveSkin = meta?.IsEvolveSkin ?? false,
                        HasGen1Master = meta != null,
                        Gen1InitialSkinName = meta?.FrontIdentity?.InitialSkinName ?? meta?.InitialSkinName ?? "",
                        Gen1ResetFaceSkinName = meta?.InitialSkinName ?? "",
                        Gen1BgInitialSkinName = meta?.BackIdentity?.InitialSkinName ?? "",
                        Gen1FrontIdentity = meta?.FrontIdentity,
                        Gen1BackIdentity = meta?.BackIdentity,
                        Gen1BattlePrefab = meta?.BattlePrefab,
                    });
                }
            }
            catch { }
        }
    }
}
