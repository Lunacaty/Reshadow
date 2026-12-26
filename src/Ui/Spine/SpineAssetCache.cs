using System;
using System.Collections.Generic;
using System.IO;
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
                string jsonText = convertedFrom3x ? Spine38JsonUpgrader.UpgradeTo42(rawJson) : rawJson;
                var reader = new SkeletonJson(new AtlasAttachmentLoader(atlas)) { Scale = 1.0f };
                using var sr = new StringReader(jsonText);
                data = reader.ReadSkeletonData(sr);
                if (convertedFrom3x)
                {
                    // IsSpine38Json also accepts older 3.x files. Enable this narrowly
                    // verified solver compatibility only for an actual 3.8 version.
                    int header = rawJson.IndexOf("\"spine\"", StringComparison.Ordinal);
                    int colon = rawJson.IndexOf(':', header);
                    int versionQuote = rawJson.IndexOf('"', colon);
                    data.Legacy38RawBoneUpdates = rawJson.AsSpan(versionQuote + 1)
                        .StartsWith("3.8.", StringComparison.Ordinal);
                }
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
                byte[] bytes = File.ReadAllBytes(path);
                using var img = new Image();
                if (img.LoadPngFromBuffer(bytes) != Error.Ok) return;

                int origW = img.GetWidth();
                int origH = img.GetHeight();
                string alphaPath = Path.Combine(
                    Path.GetDirectoryName(path) ?? "",
                    Path.GetFileNameWithoutExtension(path) + "_A.png");
                bool separateAlpha = File.Exists(alphaPath);
                // Gen1 separate straight RGB and alpha pages retain 4x the art
                // texels of the old 2K cap, but 8K sources are still capped at 4K.
                int maxDim = separateAlpha ? MaxSplitAlphaTextureDim : MaxTextureDim;
                if (origW > maxDim || origH > maxDim)
                {
                    float k = (float)maxDim / Math.Max(origW, origH);
                    int nw = Math.Max(64, (int)MathF.Round(origW * k));
                    int nh = Math.Max(64, (int)MathF.Round(origH * k));
                    img.Resize(nw, nh, Image.Interpolation.Bilinear);
                }

                // 一代主战者采用独立灰度 Alpha 通道贴图 (<name>_A.png)：合并 R 通道到主贴图 Alpha
                Image finalImg = img;
                Image composited = null;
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
                            rgbData[i + 3] = alpData[i]; // _A.png 灰度值在 R 通道

                        composited = Image.CreateFromData(tw, th, false, Image.Format.Rgba8, rgbData);
                        finalImg = composited;
                    }
                }

                if (!page.pma) finalImg.GenerateMipmaps();
                var tex = ImageTexture.CreateFromImage(finalImg);
                composited?.Dispose();
                page.rendererObject = tex;
                _loadedPages[path]=(tex,origW,origH);
                // 保持 atlas 原始逻辑宽高（若 atlas 未声明才填实际值），避免影响任何像素坐标计算
                if (page.width <= 0) page.width = origW;
                if (page.height <= 0) page.height = origH;
            }
            catch (Exception ex)
            {
                GD.PushWarning($"[SpineCache] 贴图加载失败 ({path}): {ex.Message}");
            }
        }

        public void Unload(object texture)
        {
            if (texture is ImageTexture it)
                it.Dispose();
        }
    }
}
