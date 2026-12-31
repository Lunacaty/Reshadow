using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Godot;
using ShadowverseFan.Ui.Spine;

namespace ShadowverseFan.Ui.Live2D;

/// <summary>
/// 主战角色元数据条目（完全外置热加载，与职业彻底解耦：任何职业均可自由选择）。
/// 支持 Live2D、Spine 4.2、静态立绘三种渲染后端平滑共存。
/// </summary>
public sealed class LeaderCharacterDef
{
    public string Id { get; init; } = "";
    public string DisplayNameZh { get; init; } = "";
    public string DisplayNameEn { get; init; } = "";
    public string ClassHintZh { get; init; } = "";

    /// <summary>外置静态立绘绝对路径（供静态展示、缩略图或动态模型失败回退）。</summary>
    public string StaticPortraitPath { get; init; } = "";

    /// <summary>外置进化全屏视频路径（leaders/videos/&lt;id&gt;_evolve.ogv，热加载）。</summary>
    public string EvolveVideoPath { get; init; } = "";

    /// <summary>外置 Live2D model3.json 绝对路径。</summary>
    public string Live2DModelPath { get; init; } = "";

    /// <summary>外置 Spine 模型绝对路径（二代 4.2 .skel 或一代 3.8 .prefab/.json + .atlas）及可选伴生背景特效。</summary>
    public string SpineSkelPath { get; init; } = "";
    public string SpineAtlasPath { get; init; } = "";
    public string SpineBgSkelPath { get; init; } = "";
    public string SpineBgAtlasPath { get; init; } = "";

    /// <summary>一代主战者元数据（Spine 3.8.97 JSON）。</summary>
    public bool IsGen1Spine { get; init; }
    public bool IsHighRank { get; init; }
    public bool IsNoEvolveShift { get; init; }
    public bool IsEvolveSkin { get; init; }
    public Gen1BattlePrefabParam Gen1BattlePrefab { get; init; }
    public string Gen1InitialSkinName { get; init; } = "";
    public bool BattleSkinReverse { get; init; }
    public bool IsOpponentReverse { get; init; }
    public int EvolutionDelayFrame { get; init; }
    public float Gen1PosX { get; init; }
    public float Gen1PosY { get; init; }
    public float Gen1Scale { get; init; } = 1f;

    /// <summary>在勋章半身特写中的 Live2D 缩放与垂直聚焦。</summary>
    public float MedallionZoom { get; init; } = 2.30f;
    public float MedallionOffsetY { get; init; } = 0.27f;

    /// <summary>在选人/预览窗口中的 Live2D 缩放与垂直聚焦。</summary>
    public float PreviewZoom { get; init; } = 1.04f;
    public float PreviewOffsetY { get; init; } = 0.0f;

    /// <summary>静态立绘在勋章拱形框内的竖向裁切锚点与缩放。</summary>
    public float StaticFocusY { get; init; } = 0.16f;
    public float StaticZoom { get; init; } = 1.38f;

    public bool HasLive2DModel => !string.IsNullOrWhiteSpace(Live2DModelPath) && File.Exists(Live2DModelPath);
    public bool HasSpineModel => !string.IsNullOrWhiteSpace(SpineSkelPath) && !string.IsNullOrWhiteSpace(SpineAtlasPath);
    public bool IsGen2Spine => HasSpineModel && !IsGen1Spine;
    public bool HasEvolveVideo => !string.IsNullOrWhiteSpace(EvolveVideoPath) && File.Exists(EvolveVideoPath);
    public bool IsBuiltInOriginal => !HasSpineModel;
}

/// <summary>
/// 全外置热加载主战注册表（零内嵌版权资源）：
///
/// 统一扫描外置目录 <c>&lt;ContentPaths.Root&gt;/leaders/</c>：
///   · <c>leaders/live2d/&lt;id&gt;/*.model3.json</c>  — Live2D 主战（可选 leader.json 配置名称与缩放）
///   · <c>leaders/portraits/*.png</c>             — 静态立绘主战（可选 manifest.json 配置中文名）
///   · <c>leaders/spine/</c> 与外置 Spine 目录     — Spine 4.2 主战（读取 LeaderSkin_index.json 真实名称）
///
/// 调用 <see cref="Reload"/> 可在运行期间随时热重载用户新增或移除的外置主战包；
/// 联机模式通过 <see cref="GetAvailableIds"/> 交换本地清单以做双方共有校验。
/// </summary>
public static class LeaderPortraitRegistry
{
    private static readonly object SyncLock = new();
    private static readonly List<LeaderCharacterDef> _all = new();
    private static readonly List<LeaderCharacterDef> _originals = new();
    private static readonly Dictionary<string, LeaderCharacterDef> _byId = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, Texture2D> _staticCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, Texture2D> _thumbCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, Texture2D> _previewCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, byte> _thumbInFlight = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentQueue<(string id, Image img)> _readyThumbImages = new();
    private static volatile bool _prewarmStarted;
    private static bool _initialized;

    /// <summary>在主菜单后台线程预热全部外置主战目录与 Spine 参数表，消除首次打开选人/进对局卡顿。</summary>
    public static void PrewarmCatalogsAsync()
    {
        if (_prewarmStarted) return;
        _prewarmStarted = true;
        Task.Run(() =>
        {
            try
            {
                EnsureLoaded();
                _ = SpineParamCatalog.LoadedCount;
                _ = Gen2NativePrefabCatalog.LoadedCount;
            }
            catch { }
        });
    }

    /// <summary>后台预热指定主战者的 Spine 图集解码，降低进入对局时的首帧卡顿。</summary>
    public static void PrewarmLeaderAssetsAsync(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) return;
        var def = Find(id);
        if (def == null || !def.HasSpineModel) return;
        SpineAssetCache.PrewarmAtlasAsync(def.SpineAtlasPath);
        if (!string.IsNullOrWhiteSpace(def.SpineBgAtlasPath))
            SpineAssetCache.PrewarmAtlasAsync(def.SpineBgAtlasPath);
    }

    public static bool TryGetCachedThumb(string id, out Texture2D tex)
    {
        tex = null;
        if (string.IsNullOrWhiteSpace(id)) return false;
        lock (SyncLock)
            return _thumbCache.TryGetValue(id.Trim(), out tex);
    }

    /// <summary>在后台线程解码并缩放缩略图（最大 220px），彻底消除选人界面主线程 PNG 解码卡顿。</summary>
    public static void RequestThumbAsync(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) return;
        string norm = id.Trim();
        lock (SyncLock)
        {
            if (_thumbCache.ContainsKey(norm)) return;
        }
        if (!_thumbInFlight.TryAdd(norm, 1)) return;

        Task.Run(() =>
        {
            Image img = null;
            try
            {
                string path = ResolveThumbPath(norm);
                if (!string.IsNullOrEmpty(path) && File.Exists(path))
                {
                    var bytes = File.ReadAllBytes(path);
                    var decoded = new Image();
                    if (decoded.LoadPngFromBuffer(bytes) == Error.Ok)
                    {
                        const int MaxGridThumb = 220;
                        int w = decoded.GetWidth();
                        int h = decoded.GetHeight();
                        if (w > MaxGridThumb || h > MaxGridThumb)
                        {
                            float k = (float)MaxGridThumb / Math.Max(w, h);
                            decoded.Resize(Math.Max(16, (int)MathF.Round(w * k)),
                                Math.Max(16, (int)MathF.Round(h * k)),
                                Image.Interpolation.Bilinear);
                        }
                        img = decoded;
                    }
                    else
                    {
                        decoded.Dispose();
                    }
                }
            }
            catch { img?.Dispose(); img = null; }
            _readyThumbImages.Enqueue((norm, img));
        });
    }

    /// <summary>主线程每帧轻量上传少量已解码缩略图到 GPU 纹理缓存。</summary>
    public static void PumpReadyThumbs(int maxPerFrame, Action<string, Texture2D> onUploaded)
    {
        int budget = maxPerFrame;
        while (budget-- > 0 && _readyThumbImages.TryDequeue(out var item))
        {
            _thumbInFlight.TryRemove(item.id, out _);
            Texture2D tex = null;
            try
            {
                if (item.img != null)
                {
                    tex = ImageTexture.CreateFromImage(item.img);
                    item.img.Dispose();
                }
            }
            catch { item.img?.Dispose(); }

            lock (SyncLock)
                _thumbCache[item.id] = tex;
            onUploaded?.Invoke(item.id, tex);
        }
    }

    /// <summary>选人界面右侧高清大图预览（单张按需加载并缓存）。</summary>
    public static Texture2D GetLeaderPreviewThumb(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        string norm = id.Trim();
        lock (SyncLock)
        {
            if (_previewCache.TryGetValue(norm, out var cached)) return cached;
        }
        string path = ResolveThumbPath(norm);
        Texture2D tex = !string.IsNullOrEmpty(path) ? LoadTextureFromDisk(path) : null;
        lock (SyncLock)
            _previewCache[norm] = tex;
        return tex;
    }

    public static string ThumbsDirectory => Path.Combine(ContentPaths.Root ?? "", "leaders", "thumbs");

    public static string ThumbFileNameOf(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) return "";
        var sb = new System.Text.StringBuilder(id.Length + 4);
        foreach (char ch in id.Trim().ToLowerInvariant())
            sb.Append(char.IsLetterOrDigit(ch) || ch == '_' || ch == '-' ? ch : '_');
        sb.Append(".png");
        return sb.ToString();
    }

    public static string ResolveThumbPath(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) return "";
        // 1) 若角色自身文件夹内自带 thumb.png / portrait.png，优先使用（一角色一目录自包含）
        var def = Find(id);
        if (def != null && !string.IsNullOrWhiteSpace(def.Live2DModelPath))
        {
            string dir = Path.GetDirectoryName(def.Live2DModelPath);
            if (!string.IsNullOrEmpty(dir))
            {
                string ownThumb = Path.Combine(dir, "thumb.png");
                if (File.Exists(ownThumb)) return ownThumb;
            }
        }
        // 2) 回退共享缩略图缓存 leaders/thumbs/<safe_id>.png
        string file = ThumbFileNameOf(id);
        if (!string.IsNullOrEmpty(file))
        {
            string p = Path.Combine(ThumbsDirectory, file);
            if (File.Exists(p)) return p;
        }
        if (def != null && !string.IsNullOrWhiteSpace(def.StaticPortraitPath) && File.Exists(def.StaticPortraitPath))
            return def.StaticPortraitPath;
        return "";
    }

    /// <summary>
    /// 选人界面专用静态预览图加载器（优先读取 leaders/thumbs/&lt;safe_id&gt;.png，绝不加载活模型）。
    /// </summary>
    public static Texture2D GetLeaderThumb(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        string norm = id.Trim();
        lock (SyncLock)
        {
            if (_thumbCache.TryGetValue(norm, out var cached)) return cached;
        }
        string path = ResolveThumbPath(norm);
        Texture2D tex = !string.IsNullOrEmpty(path) ? LoadTextureFromDisk(path) : null;
        lock (SyncLock)
            _thumbCache[norm] = tex;
        return tex;
    }

    public static IReadOnlyList<LeaderCharacterDef> All
    {
        get { EnsureLoaded(); return _all; }
    }

    public static IReadOnlyList<LeaderCharacterDef> BuiltInOriginals
    {
        get { EnsureLoaded(); return _originals; }
    }

    public static int SpineLeaderCount
    {
        get { EnsureLoaded(); return _all.Count - _originals.Count; }
    }

    public static int Gen2SpineCount
    {
        get { EnsureLoaded(); return _all.Count(d => d.IsGen2Spine); }
    }

    public static int Gen1SpineCount
    {
        get { EnsureLoaded(); return _all.Count(d => d.IsGen1Spine); }
    }

    /// <summary>当前本地全部可用的外置主战 ID 清单（供联机共有性校验交换）。</summary>
    public static List<string> GetAvailableIds()
    {
        EnsureLoaded();
        lock (SyncLock)
            return _all.Select(d => d.Id).ToList();
    }

    /// <summary>运行时热重载全部外置 Live2D / 静态立绘 / Spine 主战资源。</summary>
    public static void Reload()
    {
        SpineLeaderCatalog.Reload();
        SpineParamCatalog.Invalidate();
        Gen2NativePrefabCatalog.Invalidate();
        lock (SyncLock)
        {
            _initialized = false;
            _all.Clear();
            _originals.Clear();
            _byId.Clear();
            _staticCache.Clear();
            _thumbCache.Clear();
            _previewCache.Clear();
            _thumbInFlight.Clear();
            while (_readyThumbImages.TryDequeue(out var stale)) stale.img?.Dispose();
        }
        EnsureLoaded();
    }

    public static LeaderCharacterDef Find(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        EnsureLoaded();
        lock (SyncLock)
            return _byId.TryGetValue(id.Trim(), out var def) ? def : null;
    }

    public static string DisplayNameOf(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) return "职业纹章";
        var def = Find(id);
        return def != null ? def.DisplayNameZh : id;
    }

    public static string ResolveLive2DModelPath(string id)
    {
        var def = Find(id);
        if (def == null || !def.HasLive2DModel) return null;
        if (!CubismCoreNative.TryEnsureLoaded()) return null;
        return def.Live2DModelPath;
    }

    public static Texture2D GetStaticPortrait(string id)
    {
        var def = Find(id);
        if (def == null || string.IsNullOrWhiteSpace(def.StaticPortraitPath)) return null;
        lock (SyncLock)
        {
            if (_staticCache.TryGetValue(def.Id, out var cached)) return cached;
        }
        var tex = LoadTextureFromDisk(def.StaticPortraitPath);
        lock (SyncLock)
            _staticCache[def.Id] = tex;
        return tex;
    }

    private static void EnsureLoaded()
    {
        if (_initialized) return;
        lock (SyncLock)
        {
            if (_initialized) return;
            ScanAllExternalLeadersLocked();
            _initialized = true;
        }
    }

    private static void ScanAllExternalLeadersLocked()
    {
        _all.Clear();
        _originals.Clear();
        _byId.Clear();

        string root = ContentPaths.Root ?? "";
        var portraitFiles = DiscoverPortraitFiles(root, out var portraitNames);
        var evolveVideos = DiscoverEvolveVideos(root);

        // 1) 扫描外置 Live2D 主战目录（支持一角色一目录自包含）：
        //    leaders/live2d/<id>/、leaders/custom/<id>/（兼容旧 assets/live2d/models/<id>/）
        var live2dDirs = new[]
        {
            Path.Combine(root, "leaders", "live2d"),
            Path.Combine(root, "leaders", "custom"),
            Path.Combine(root, "assets", "live2d", "models"),
        };

        var seenOriginalIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var l2dRoot in live2dDirs)
        {
            if (!Directory.Exists(l2dRoot)) continue;
            foreach (var sub in Directory.GetDirectories(l2dRoot).OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
            {
                string modelJson = Directory.GetFiles(sub, "*.model3.json")
                    .OrderBy(f => f.Contains("_nophys", StringComparison.OrdinalIgnoreCase) ? 1 : 0)
                    .FirstOrDefault();
                if (string.IsNullOrEmpty(modelJson)) continue;

                string folderId = Path.GetFileName(sub).ToLowerInvariant();
                var meta = ReadLive2DMeta(Path.Combine(sub, "leader.json"), folderId);
                if (!seenOriginalIds.Add(meta.id)) continue;

                // 静态立绘：优先读角色自身目录（portrait.png / thumb.png / <id>.png），再回退 leaders/portraits/
                string staticPng = FindSelfContainedPortrait(sub, meta.id);
                if (string.IsNullOrEmpty(staticPng))
                    portraitFiles.TryGetValue(meta.id, out staticPng);

                // 进化视频：优先读角色自身目录（evolve.ogv / <id>_evolve.ogv），再回退 leaders/videos/
                string l2dEvoVid = FindSelfContainedEvolveVideo(sub, meta.id);
                if (string.IsNullOrEmpty(l2dEvoVid))
                    evolveVideos.TryGetValue(meta.id, out l2dEvoVid);

                var def = new LeaderCharacterDef
                {
                    Id = meta.id,
                    DisplayNameZh = meta.nameZh,
                    DisplayNameEn = meta.nameEn,
                    ClassHintZh = "Live2D",
                    Live2DModelPath = modelJson,
                    StaticPortraitPath = staticPng ?? "",
                    EvolveVideoPath = l2dEvoVid ?? "",
                    MedallionZoom = meta.medZoom,
                    MedallionOffsetY = meta.medOffY,
                    PreviewZoom = meta.preZoom,
                    PreviewOffsetY = meta.preOffY,
                    StaticFocusY = 0.15f,
                    StaticZoom = 1.42f,
                };
                RegisterDefLocked(def, isOriginal: true);
            }
        }

        // 注：不再注册仅有单张静态 PNG 而无 Live2D/Spine 活模型的副本主战（仅保留真实可动模型）。

        // 2) 扫描外置 Spine 主战（二代 4.2 + 一代 3.8.97）
        foreach (var sp in SpineLeaderCatalog.All)
        {
            if (_byId.ContainsKey(sp.Id)) continue;
            var def = new LeaderCharacterDef
            {
                Id = sp.Id,
                DisplayNameZh = sp.DisplayNameZh,
                DisplayNameEn = sp.RawCode,
                ClassHintZh = sp.ClassHintZh,
                SpineSkelPath = sp.SkelPath,
                SpineAtlasPath = sp.AtlasPath,
                SpineBgSkelPath = sp.BgSkelPath,
                SpineBgAtlasPath = sp.BgAtlasPath,
                IsGen1Spine = sp.IsGen1,
                IsHighRank = sp.IsHighRank,
                IsNoEvolveShift = sp.IsNoEvolveShift,
                IsEvolveSkin = sp.IsEvolveSkin,
                Gen1BattlePrefab = sp.Gen1BattlePrefab,
                Gen1InitialSkinName = sp.Gen1InitialSkinName,
                BattleSkinReverse = sp.BattleSkinReverse,
                IsOpponentReverse = sp.IsOpponentReverse,
                EvolutionDelayFrame = sp.EvolutionDelayFrame,
                Gen1PosX = sp.Gen1PosX,
                Gen1PosY = sp.Gen1PosY,
                Gen1Scale = sp.Gen1Scale,
            };
            RegisterDefLocked(def, isOriginal: false);
            if (!string.IsNullOrWhiteSpace(sp.RawCode) && !_byId.ContainsKey(sp.RawCode))
                _byId[sp.RawCode] = def;
        }
    }

    private static void RegisterDefLocked(LeaderCharacterDef def, bool isOriginal)
    {
        _all.Add(def);
        if (isOriginal) _originals.Add(def);
        _byId[def.Id] = def;
        if (!string.IsNullOrWhiteSpace(def.DisplayNameEn) && !_byId.ContainsKey(def.DisplayNameEn))
            _byId[def.DisplayNameEn] = def;
    }

    private static Dictionary<string, string> DiscoverPortraitFiles(
        string root, out Dictionary<string, string> nameMap)
    {
        var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        nameMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        string[] portraitDirs =
        {
            Path.Combine(root, "leaders", "portraits"),
            Path.Combine(root, "src", "Ui", "Artwork", "Live2D"),
        };

        foreach (var dir in portraitDirs)
        {
            if (!Directory.Exists(dir)) continue;

            string manifestPath = Path.Combine(dir, "manifest.json");
            if (File.Exists(manifestPath))
            {
                try
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(manifestPath));
                    if (doc.RootElement.ValueKind == JsonValueKind.Object)
                    {
                        foreach (var prop in doc.RootElement.EnumerateObject())
                        {
                            if (prop.Value.ValueKind == JsonValueKind.String && !nameMap.ContainsKey(prop.Name))
                                nameMap[prop.Name] = prop.Value.GetString() ?? "";
                        }
                    }
                }
                catch { }
            }

            // 优先匹配 *_clean.png（透明背景），再匹配普通 .png
            var allPngs = Directory.GetFiles(dir, "*.png")
                .OrderBy(f => f.EndsWith("_clean.png", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                .ThenBy(f => f, StringComparer.OrdinalIgnoreCase);

            foreach (var png in allPngs)
            {
                string stem = Path.GetFileNameWithoutExtension(png);
                string id = stem.EndsWith("_clean", StringComparison.OrdinalIgnoreCase)
                    ? stem.Substring(0, stem.Length - 6).ToLowerInvariant()
                    : stem.ToLowerInvariant();
                if (!files.ContainsKey(id))
                    files[id] = png;
            }
        }

        return files;
    }

    private static string FindSelfContainedPortrait(string dir, string id)
    {
        string[] preferred = { "portrait.png", $"{id}_clean.png", $"{id}.png", "thumb.png" };
        foreach (var name in preferred)
        {
            string p = Path.Combine(dir, name);
            if (File.Exists(p)) return p;
        }
        return Directory.GetFiles(dir, "*.png")
            .FirstOrDefault(p =>
            {
                string fn = Path.GetFileName(p);
                return !fn.StartsWith("texture_", StringComparison.OrdinalIgnoreCase)
                    && !fn.Contains("wallpaper", StringComparison.OrdinalIgnoreCase);
            }) ?? "";
    }

    private static string FindSelfContainedEvolveVideo(string dir, string id)
    {
        string[] preferred = { "evolve.ogv", $"{id}_evolve.ogv" };
        foreach (var name in preferred)
        {
            string p = Path.Combine(dir, name);
            if (File.Exists(p)) return p;
        }
        return Directory.GetFiles(dir, "*evolve*.ogv").FirstOrDefault() ?? "";
    }

    private static Dictionary<string, string> DiscoverEvolveVideos(string root)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string videoDir = Path.Combine(root, "leaders", "videos");
        if (!Directory.Exists(videoDir)) return map;
        try
        {
            foreach (var ogv in Directory.GetFiles(videoDir, "*_evolve.ogv"))
            {
                string stem = Path.GetFileNameWithoutExtension(ogv);
                if (stem.Length <= 7) continue;
                string id = stem.Substring(0, stem.Length - 7).ToLowerInvariant();
                if (!map.ContainsKey(id))
                    map[id] = ogv;
            }
        }
        catch { }
        return map;
    }

    private static (string id, string nameZh, string nameEn, float medZoom, float medOffY, float preZoom, float preOffY)
        ReadLive2DMeta(string jsonPath, string fallbackId)
    {
        string id = fallbackId;
        string nameZh = fallbackId == "rochelle" ? "罗赛尔" : Capitalize(fallbackId);
        string nameEn = Capitalize(fallbackId);
        float medZoom = 2.30f, medOffY = 0.27f, preZoom = 1.04f, preOffY = 0.0f;

        if (File.Exists(jsonPath))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(jsonPath));
                var r = doc.RootElement;
                if (r.TryGetProperty("id", out var v) && v.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(v.GetString()))
                    id = v.GetString().Trim().ToLowerInvariant();
                if (r.TryGetProperty("name", out var vn) && vn.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(vn.GetString()))
                    nameZh = vn.GetString().Trim();
                if (r.TryGetProperty("name_en", out var ve) && ve.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(ve.GetString()))
                    nameEn = ve.GetString().Trim();
                if (r.TryGetProperty("medallion_zoom", out var vmz) && vmz.ValueKind == JsonValueKind.Number)
                    medZoom = (float)vmz.GetDouble();
                if (r.TryGetProperty("medallion_offset_y", out var vmo) && vmo.ValueKind == JsonValueKind.Number)
                    medOffY = (float)vmo.GetDouble();
                if (r.TryGetProperty("preview_zoom", out var vpz) && vpz.ValueKind == JsonValueKind.Number)
                    preZoom = (float)vpz.GetDouble();
                if (r.TryGetProperty("preview_offset_y", out var vpo) && vpo.ValueKind == JsonValueKind.Number)
                    preOffY = (float)vpo.GetDouble();
            }
            catch { }
        }
        return (id, nameZh, nameEn, medZoom, medOffY, preZoom, preOffY);
    }

    private static string Capitalize(string s)
        => string.IsNullOrEmpty(s) ? "" : char.ToUpperInvariant(s[0]) + s.Substring(1);

    private static Texture2D LoadTextureFromDisk(string path)
    {
        if (!File.Exists(path)) return null;
        try
        {
            var bytes = File.ReadAllBytes(path);
            using var img = new Image();
            if (img.LoadPngFromBuffer(bytes) != Error.Ok) return null;
            img.GenerateMipmaps();
            return ImageTexture.CreateFromImage(img);
        }
        catch { return null; }
    }
}
