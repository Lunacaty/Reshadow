using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Godot;
using Spine;

namespace ShadowverseFan.Ui.Spine;

/// <summary>
/// Spine 4.2 共享资产缓存（Atlas + 贴图 + SkeletonData）：
///   · 避免战斗中拱形勋章与全屏进化演出重复从磁盘解码同一张 8K PNG 图集；
///   · 触发进化时可 <1ms 直接复用内存中已解码贴图与骨架数据，彻底消除单帧卡顿掉帧。
/// </summary>
public static class SpineAssetCache
{
    public sealed class CachedAsset
    {
        public string Key { get; init; } = "";
        public Atlas Atlas { get; init; }
        public SkeletonData SkeletonData { get; init; }
        internal long ApproxTextureBytes { get; init; }
    }

    private const int MaxEntries = 8;
    // Budget for textures retained by the LRU; active skeletons can still own pages.
    private const long CacheTextureBudget = 256L * 1024 * 1024;
    private static long _cachedTextureBytes;
    private static readonly object SyncLock = new();
    private static readonly Dictionary<string, CachedAsset> Map = new(StringComparer.OrdinalIgnoreCase);
    private static readonly LinkedList<string> Lru = new();
    private static readonly ConcurrentDictionary<string, (Image img, int origW, int origH, bool hasMipmaps)> PrewarmedImages
        = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, byte> PrewarmInFlight = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 在后台线程预先解码 Spine 图集 PNG、4K 缩放、合通道 (_A.png) 与生成 Mipmaps，
    /// 进入对局时主线程只需极快完成 GPU 纹理上传，大幅消除开局卡顿。
    /// </summary>
    public static void PrewarmAtlasAsync(string atlasPath)
    {
        if (string.IsNullOrWhiteSpace(atlasPath) || !File.Exists(atlasPath)) return;
        string fullAtlas = Path.GetFullPath(atlasPath);
        if (!PrewarmInFlight.TryAdd(fullAtlas, 1)) return;

        Task.Run(() =>
        {
            try
            {
                string dir = Path.GetDirectoryName(fullAtlas) ?? "";
                foreach (string rawLine in File.ReadLines(fullAtlas))
                {
                    string line = rawLine.Trim();
                    if (line.Length == 0 || !line.EndsWith(".png", StringComparison.OrdinalIgnoreCase)) continue;
                    string texPath = Path.Combine(dir, line);
                    string file = Path.GetFileName(texPath);
                    if (!File.Exists(texPath) && (file == "class_3308_Multiply.png" || file == "class_500310_Multiply.png"))
                        texPath = Path.Combine(dir, file.Replace("_Multiply.png", ".png"));
                    if (!File.Exists(texPath) || PrewarmedImages.ContainsKey(texPath)) continue;
                    // 限制预热缓存上限避免占过多内存
                    if (PrewarmedImages.Count >= 6) break;
                    var decoded = SharedTextureLoader.DecodePageImageOffThread(texPath, generateMipmaps: true);
                    if (decoded.img != null)
                        PrewarmedImages[texPath] = decoded;
                }
            }
            catch { }
            finally { PrewarmInFlight.TryRemove(fullAtlas, out _); }
        });
    }

    public static CachedAsset GetOrLoad(string skelPath, string atlasPath)
    {
        if (string.IsNullOrWhiteSpace(skelPath) || !File.Exists(skelPath)) return null;
        if (string.IsNullOrWhiteSpace(atlasPath) || !File.Exists(atlasPath)) return null;

        string key = Path.GetFullPath(skelPath) + "|" + Path.GetFullPath(atlasPath);

        lock (SyncLock)
        {
            if (Map.TryGetValue(key, out var hit))
            {
                Lru.Remove(key);
                Lru.AddFirst(key);
                return hit;
            }
        }

        try
        {
            var loader = new SharedTextureLoader();
            var atlas = new Atlas(atlasPath, loader);
            SkeletonData data;

            // 自动识别 Spine 4.2 二进制 (.skel) 与 Spine 3.8/4.x JSON (.prefab / .json)
            bool isJson = skelPath.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
                       || skelPath.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase);
            if (!isJson)
            {
                // 兜底探测首字节是否为 '{'
                using var fs = File.OpenRead(skelPath);
                int b = fs.ReadByte();
                if (b == '{') isJson = true;
            }

            if (isJson)
            {
                string rawJson = File.ReadAllText(skelPath);
                bool convertedFrom3x = Spine38JsonUpgrader.IsSpine38Json(rawJson);
                bool legacy38 = false;
                if (convertedFrom3x)
                {
                    // IsSpine38Json also accepts older 3.x files. Enable this narrowly
                    // verified solver compatibility only for an actual 3.8 version.
                    int header = rawJson.IndexOf("\"spine\"", StringComparison.Ordinal);
                    int colon = rawJson.IndexOf(':', header);
                    int versionQuote = rawJson.IndexOf('"', colon);
                    legacy38 = rawJson.AsSpan(versionQuote + 1)
                        .StartsWith("3.8.", StringComparison.Ordinal);
                }
                string jsonText = convertedFrom3x ? Spine38JsonUpgrader.UpgradeTo42(rawJson, legacy38) : rawJson;
                var reader = new SkeletonJson(new AtlasAttachmentLoader(atlas)) { Scale = 1.0f };
                using var sr = new StringReader(jsonText);
                data = reader.ReadSkeletonData(sr);
                data.Legacy38RawBoneUpdates = legacy38;
            }
            else
            {
                var bin = new SkeletonBinary(new AtlasAttachmentLoader(atlas)) { Scale = 1.0f };
                data = bin.ReadSkeletonData(skelPath);
            }

            var asset = new CachedAsset
            {
                Key = key,
                Atlas = atlas,
                SkeletonData = data,
                ApproxTextureBytes = EstimateTextureBytes(atlas),
            };

            lock (SyncLock)
            {
                if (!Map.ContainsKey(key))
                {
                    Map[key] = asset;
                    Lru.AddFirst(key);
                    _cachedTextureBytes += asset.ApproxTextureBytes;
                    while (Lru.Count > MaxEntries || (Lru.Count > 1 && _cachedTextureBytes > CacheTextureBudget))
                    {
                        var last = Lru.Last;
                        if (last == null) break;
                        string evictKey = last.Value;
                        Lru.RemoveLast();
                        if (Map.Remove(evictKey, out var old))
                        {
                            _cachedTextureBytes -= old.ApproxTextureBytes;
                            // Release only the cache's references. Visible skeleton
                            // attachments and meshes can still own this atlas page.
                        }
                    }
                }
                return Map[key];
            }
        }
        catch (Exception ex)
        {
            GD.PushWarning($"[SpineCache] 加载 Spine 资产失败 ({skelPath}): {ex.Message}");
            return null;
        }
    }

    public static void Clear()
    {
        lock (SyncLock)
        {
            // Do not destroy atlas textures still referenced by live skeletons.
            Map.Clear();
            Lru.Clear();
            _cachedTextureBytes = 0;
        }
    }

    private static long EstimateTextureBytes(Atlas atlas)
    {
        long bytes = 0;
        var accounted = new HashSet<Texture2D>();
        foreach (var page in atlas.Pages)
        {
            if (page.rendererObject is not Texture2D tex || !accounted.Add(tex)) continue;
            long baseBytes = (long)tex.GetWidth() * tex.GetHeight() * 4;
            bytes += page.pma ? baseBytes : (baseBytes * 4 + 2) / 3;
        }
        return bytes;
    }

    private sealed class SharedTextureLoader : TextureLoader
    {
        // 放宽至 4096px 上限：保留 4K 高清线稿与细节，同时对 8K(256MB) 超大图集保留 4K 显存保护。
        private const int MaxTextureDim = 4096;
        private const int MaxSplitAlphaTextureDim = 4096;

        private readonly Dictionary<string,(Texture2D texture,int width,int height)> _loadedPages = new(StringComparer.OrdinalIgnoreCase);
        public void Load(AtlasPage page, string path)
        {
            // Original Unity materials for these two atlas page aliases share exactly
            // the same MainTex+MaskTex PathIDs. The extractor saved the texture only once.
            string file = Path.GetFileName(path);
            if (!File.Exists(path) && (file == "class_3308_Multiply.png" || file == "class_500310_Multiply.png"))
                path = Path.Combine(Path.GetDirectoryName(path) ?? "", file.Replace("_Multiply.png", ".png"));
            if (!File.Exists(path)) return;
            if (_loadedPages.TryGetValue(path,out var known))
            {
                page.rendererObject = known.texture;
                if (page.width <= 0) page.width = known.width;
                if (page.height <= 0) page.height = known.height;
                return;
            }
            try
            {
                Image finalImg;
                int origW, origH;
                if (PrewarmedImages.TryRemove(path, out var pre) && pre.img != null)
                {
                    finalImg = pre.img;
                    origW = pre.origW;
                    origH = pre.origH;
                    if (!page.pma && !pre.hasMipmaps) finalImg.GenerateMipmaps();
                }
                else
                {
                    var decoded = DecodePageImageOffThread(path, generateMipmaps: !page.pma);
                    if (decoded.img == null) return;
                    finalImg = decoded.img;
                    origW = decoded.origW;
                    origH = decoded.origH;
                }

                var tex = ImageTexture.CreateFromImage(finalImg);
                finalImg.Dispose();
                page.rendererObject = tex;
                _loadedPages[path] = (tex, origW, origH);
                // 保持 atlas 原始逻辑宽高（若 atlas 未声明才填实际值），避免影响任何像素坐标计算
                if (page.width <= 0) page.width = origW;
                if (page.height <= 0) page.height = origH;
            }
            catch (Exception ex)
            {
                GD.PushWarning($"[SpineCache] 贴图加载失败 ({path}): {ex.Message}");
            }
        }

        internal static (Image img, int origW, int origH, bool hasMipmaps) DecodePageImageOffThread(string path, bool generateMipmaps)
        {
            byte[] bytes = File.ReadAllBytes(path);
            var img = new Image();
            if (img.LoadPngFromBuffer(bytes) != Error.Ok)
            {
                img.Dispose();
                return (null, 0, 0, false);
            }

            int origW = img.GetWidth();
            int origH = img.GetHeight();
            string alphaPath = Path.Combine(
                Path.GetDirectoryName(path) ?? "",
                Path.GetFileNameWithoutExtension(path) + "_A.png");
            bool separateAlpha = File.Exists(alphaPath);
            int maxDim = separateAlpha ? MaxSplitAlphaTextureDim : MaxTextureDim;
            if (origW > maxDim || origH > maxDim)
            {
                float k = (float)maxDim / Math.Max(origW, origH);
                int nw = Math.Max(64, (int)MathF.Round(origW * k));
                int nh = Math.Max(64, (int)MathF.Round(origH * k));
                img.Resize(nw, nh, Image.Interpolation.Bilinear);
            }

            Image finalImg = img;
            if (separateAlpha)
            {
                using var alphaImg = new Image();
                if (alphaImg.LoadPngFromBuffer(File.ReadAllBytes(alphaPath)) == Error.Ok)
                {
                    int tw = img.GetWidth();
                    int th = img.GetHeight();
                    if (alphaImg.GetWidth() != tw || alphaImg.GetHeight() != th)
                        alphaImg.Resize(tw, th, Image.Interpolation.Bilinear);

                    if (img.GetFormat() != Image.Format.Rgba8) img.Convert(Image.Format.Rgba8);
                    if (alphaImg.GetFormat() != Image.Format.Rgba8) alphaImg.Convert(Image.Format.Rgba8);

                    byte[] rgbData = img.GetData();
                    byte[] alpData = alphaImg.GetData();
                    int len = Math.Min(rgbData.Length, alpData.Length);
                    for (int i = 0; i + 3 < len; i += 4)
                        rgbData[i + 3] = alpData[i];

                    finalImg = Image.CreateFromData(tw, th, false, Image.Format.Rgba8, rgbData);
                    img.Dispose();
                }
            }

            if (generateMipmaps) finalImg.GenerateMipmaps();
            return (finalImg, origW, origH, generateMipmaps);
        }

        public void Unload(object texture)
        {
            if (texture is ImageTexture it)
                it.Dispose();
        }
    }
}
