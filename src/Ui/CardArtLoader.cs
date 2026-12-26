using System.Collections.Generic;
using System.IO;
using Godot;

namespace ShadowverseFan.Ui;

/// <summary>
/// 立绘加载器（Godot 侧）。
///
/// 路径拼接在 ContentPaths（纯 C#），真正的解码与纹理创建在这里 ——
/// 因为 Image / ImageTexture 是 Godot 类型，不能污染 Bridge 层。
///
/// **必须缓存**：一张立绘 PNG 动辄 70 万字节，解码 + 建纹理要几十毫秒。
/// _Draw 在动画期间每帧都会调用一次，不缓存的话：
///   · 一帧解码几十 MB，帧率掉到个位数；
///   · 纹理还没建好就画了出去 —— 表现是白块，
///     等动画停下、画面不再重绘，才在下一帧画出正常立绘。
/// </summary>
public static partial class CardArtLoader
{
    private static readonly Dictionary<(string PackId, int CardId), Texture2D> _cache = new();

    /// <summary>cardId -> 所属卡包（让 ResolveArtFile 优先查该包自己的 cards/）。</summary>
    private static readonly Dictionary<int, string> _cardPackId = new();

    /// <summary>当前激活卡池启用的卡包列表（仅允许在当前卡池的依赖包内查找，绝不跨卡池串图）。</summary>
    private static readonly List<string> _activePoolPacks = new();

    /// <summary>登记某张卡属于哪个卡包（卡池构建时调用，供查找立绘时优先定位）。</summary>
    public static void RegisterCardPack(int cardId, string packId)
    {
        if (cardId > 0 && !string.IsNullOrEmpty(packId)) _cardPackId[cardId] = packId;
    }

    /// <summary>切换当前激活卡池时，刷新卡包作用域与映射并清空缓存，防止跨卡池撞号串图。</summary>
    public static void SetActivePool(IEnumerable<string> enabledPackIds, IReadOnlyDictionary<int, string> artPackMap)
    {
        _activePoolPacks.Clear();
        if (enabledPackIds != null)
            foreach (var pid in enabledPackIds)
                if (!string.IsNullOrEmpty(pid)) _activePoolPacks.Add(pid);
        if (artPackMap != null)
            foreach (var kv in artPackMap)
                if (kv.Key > 0 && !string.IsNullOrEmpty(kv.Value))
                    _cardPackId[kv.Key] = kv.Value;
        ClearCache();
        ClearCircleCache();
    }
    private static readonly HashSet<(string PackId, int CardId)> _missing = new();

    /// <summary>
    /// 加载一张卡牌立绘：先读 exe 旁热加载的 png，再退回 pck 内的 res://。
    /// 都没有则返回 null，卡面自动回落到程序化星象魔法阵。
    /// </summary>
    public static Texture2D Load(int cardId, string packId = null)
    {
        // 玩家切换过异画版本时走变体路径（一处切换，手牌/详情/棋子全生效）。
        // 默认 0 号变体仍走原来的 _cache 快路径，行为不变。
        int variant = GetPreferredVariant(cardId);
        if (variant != 0) return LoadVariant(cardId, variant, evolved: false, packId: packId);

        var key = (packId ?? "", cardId);
        if (_cache.TryGetValue(key, out var cached)) return cached;
        if (_missing.Contains(key)) return null;

        var tex = LoadUncached(cardId, packId);
        if (tex != null) _cache[key] = tex;
        else _missing.Add(key);
        return tex;
    }

    /// <summary>
    /// 统一的高清纹理构建：Any 立绘在缩放到手牌（88×116）或棋子（84×109）时，
    /// 若没有 Mipmaps，GPU 只能做基础双线性采样，跨多个纹素必然发虚、边缘起锯齿。
    /// 生成 Mipmaps 后由硬件做三线性平滑采样（187 号文档 专题一 ①）。
    /// </summary>
    private static Texture2D CreateHighQualityTexture(Image img)
    {
        using var frameTrace = Battle.BattleFrameTrace.Measure("art.texture");
        if (img == null || img.IsEmpty()) return null;
        try
        {
            if (img.IsCompressed()) img.Decompress();
            img.Convert(Image.Format.Rgba8);
            img.GenerateMipmaps();
            // 注意：这里必须是 ImageTexture.CreateFromImage，
            // 不能在辅助方法内部再调自己（会无限递归爆栈）。
            return ImageTexture.CreateFromImage(img);
        }
        catch
        {
            // 生成 Mipmaps 失败不该让立绘整个消失：退回无 Mipmap 的原图。
            return ImageTexture.CreateFromImage(img);
        }
    }

    /// <summary>
    /// res:// 分支的补救（188 号文档 缺陷三 ②）：
    /// GD.Load 拿到的是导入后的纹理，未必带 Mipmaps。
    /// 取回 Image 重新过一遍 CreateHighQualityTexture，保证与文件分支同质。
    /// </summary>
    private static Texture2D UpgradeResourceTexture(Texture2D tex)
    {
        if (tex == null) return null;
        try
        {
            var img = tex.GetImage();
            if (img == null || img.IsEmpty()) return tex;
            var dup = img.Duplicate() as Image;
            if (dup == null) return tex;
            return CreateHighQualityTexture(dup) ?? tex;
        }
        catch { return tex; }
    }

    private static readonly System.Collections.Generic.Dictionary<(int, bool), Texture2D> _circleCache = new();

    /// <summary>
    /// 取卡面立绘的**居中方形**部分，裁成圆形透明底纹理（给纹章 / 信仰圆槽用）。
    ///
    /// 早先圆槽里印的是卡名首字（「炽」「守」这种），信息量低且和卡面对不上。
    /// 现在直接填充立绘中心，一眼就能认出是哪张纹章/信仰。
    ///
    /// 裁一次缓存，绘制时只需 1 次 DrawTextureRect —— 每帧跑扫描线会拖慢战场。
    /// </summary>
    private static long _circleColdBuildCount,_circleCacheHitCount,_startupCircleWarmCount;
    internal static long CircleColdBuildCount=>_circleColdBuildCount;
    internal static long CircleCacheHitCount=>_circleCacheHitCount;
    internal static long StartupCircleWarmCount=>_startupCircleWarmCount;
    internal static bool HasCircleForShot(int id)=>_circleCache.TryGetValue((id,false),out var tex)&&tex!=null;

    // Startup-only public crest hint. Do not load a PNG or promote an unused
    // speculative base texture merely to prewarm a circle. Existing exact
    // actual GPU image can be read while idle; later native entry uses cache.
    internal static bool TryWarmKnownCachedCircle(int artId)
    {
        if(artId<=0||_circleCache.ContainsKey((artId,false)))return true;
        int variant=GetPreferredVariant(artId);
        string resolved=variant==0?ResolveArtFile(artId,0,false):ResolveVariantArtFile(artId,variant,false,null);
        if(string.IsNullOrEmpty(resolved))return true;
        string path=CanonicalArtPath(resolved);
        if(!_resolvedTextures.TryGetValue(path,out var entry))return false;
        // If this base is speculative, the exact CPU-prepared circle will be
        // consumed when the actual asset needs it, with no additional readback.
        if(entry.SpeculativeBytes!=0)return true;
        try
        {
            using var timing=Battle.BattleFrameTrace.Measure("art.startupCircleWarm");
            var tex=BuildCircleTextureFromActual(artId,entry.Texture);
            if(tex!=null){_circleCache[(artId,false)]=tex;_startupCircleWarmCount++;}
        }
        catch { /* later actual demand retains native fallback */ }
        return true;
    }

    public static Texture2D LoadCircleCenter(int cardId, bool evolved = false)
    {
        if (cardId <= 0) return null;
        var key = (cardId, evolved);
        if(_circleCache.TryGetValue(key,out var cached)){_circleCacheHitCount++;return cached;}
        _circleColdBuildCount++;
        using var frameTrace=Battle.BattleFrameTrace.Measure("art.circleCold");

        Texture2D result = null;
        try
        {
            var tex=evolved?(LoadEvolved(cardId)??Load(cardId)):Load(cardId);
            result=BuildCircleTextureFromActual(cardId,tex);
        }
        catch { }

        _circleCache[key]=result;
        return result;
    }

    private static Texture2D BuildCircleTextureFromActual(int cardId,Texture2D tex)
    {
        if(tex==null)return null;
        using var prepared=TryTakePreparedCircle(cardId,tex);
        Battle.BattleFrameTrace.ObserveColdArt(cardId,circle:true,prepared:prepared!=null);
        if(prepared!=null)
        {
            using var timing=Battle.BattleFrameTrace.Measure("art.circleTexture");
            return CreateHighQualityTexture(prepared);
        }
        Image source;
        using(Battle.BattleFrameTrace.Measure("art.circleGpuReadback"))source=tex.GetImage();
        using var img=source;
        using var round=MakeCircleFromSource(img);
        if(round==null)return null;
        using var upload=Battle.BattleFrameTrace.Measure("art.circleTexture");
        return CreateHighQualityTexture(round);
    }

    /// <summary>把方形图缩放到 size×size，并按内切圆把圆外像素清零。</summary>
    // Exact shared CPU derivation. The input is never changed or disposed,
    // so the prefetch worker can still upload its original base image.
    private static Image MakeCircleFromSource(Image img)
    {
        if(img==null||img.IsEmpty())return null;
        Image copied;
        using(Battle.BattleFrameTrace.Measure("art.circleCopyConvert"))
        {
            copied=img.Duplicate() as Image;
            if(copied!=null){if(copied.IsCompressed())copied.Decompress();copied.Convert(Image.Format.Rgba8);}
        }
        using var dup=copied;
        if(dup==null)return null;
        int side=Mathf.Min(dup.GetWidth(),dup.GetHeight());
        if(side<=0)return null;
        Image region;
        using(Battle.BattleFrameTrace.Measure("art.circleCrop"))region=dup.GetRegion(new Rect2I((dup.GetWidth()-side)/2,(dup.GetHeight()-side)/2,side,side));
        using var sq=region;
        return MakeRound(sq,CircleArtSize);
    }

    private const int CircleArtSize = 256;
    private static readonly bool LegacyCircleRaster=System.Array.Exists(OS.GetCmdlineUserArgs(),a=>a=="--legacy-circle-art-raster");
    private static Image MakeRound(Image square,int size)
    {
        if(square==null||square.IsEmpty())return null;
        Image scaled;
        using(Battle.BattleFrameTrace.Measure("art.circleResize"))
        {
            scaled=square.Duplicate() as Image;
            if(scaled==null)return null;
            scaled.Resize(size,size,Image.Interpolation.Lanczos);scaled.Convert(Image.Format.Rgba8);
        }
        if(!LegacyCircleRaster&&Battle.BoardArtRasterizer.TryMaskCircle(scaled,.8f,out var masked))
        {
            scaled.Dispose();
            Battle.BattleFrameTrace.Mark("art.circleMaskFast");
            using(Battle.BattleFrameTrace.Measure("art.circleMipmaps"))masked.GenerateMipmaps();
            return masked;
        }
        using var legacyTrace=Battle.BattleFrameTrace.Measure("art.circleMaskLegacy");
        float r = size / 2f;
        // 边缘留 0.5px 过渡带，避免硬锯齿。
        const float feather = 0.8f;
        for (int y = 0; y < size; y++)
            for (int x = 0; x < size; x++)
            {
                float dx = x + 0.5f - r;
                float dy = y + 0.5f - r;
                float d = Mathf.Sqrt(dx * dx + dy * dy);
                if (d <= r - feather) continue;
                var c = scaled.GetPixel(x, y);
                float a = d >= r ? 0f : (r - d) / feather;
                scaled.SetPixel(x, y, new Color(c.R, c.G, c.B, c.A * a));
            }

        scaled.GenerateMipmaps();
        return scaled;
    }

    /// <summary>清空圆形立绘缓存（换素材后用）。</summary>
    public static void ClearCircleCache() => _circleCache.Clear();

    internal static bool? CompareCircleWorkerSourceForShot(int artId,bool evolved)
    {
        var tex=evolved?(LoadEvolved(artId)??Load(artId)):Load(artId);
        if(tex==null||!_pathsByCard.TryGetValue(artId,out var paths))return null;
        string path=null;
        foreach(string p in paths)
            if(_resolvedTextures.TryGetValue(p,out var entry)&&ReferenceEquals(entry.Texture,tex)){path=p;break;}
        if(path==null)return null;
        using var gpu=tex.GetImage();
        using var decoded=Image.LoadFromFile(path);
        if(gpu==null||decoded==null||decoded.IsEmpty())return null;
        if(decoded.IsCompressed())decoded.Decompress();
        decoded.Convert(Image.Format.Rgba8);decoded.GenerateMipmaps();
        using var old=MakeCircleFromSource(gpu);
        using var prepared=MakeCircleFromSource(decoded);
        if(old==null||prepared==null)return null;
        return old.HasMipmaps()&&prepared.HasMipmaps()&&
            System.MemoryExtensions.SequenceEqual<byte>((System.ReadOnlySpan<byte>)old.GetData(),(System.ReadOnlySpan<byte>)prepared.GetData());
    }

    internal static Battle.BoardArtRasterizer.RasterComparison? CompareCircleArtForShot(int artId,bool evolved)
    {
        var tex=evolved?(LoadEvolved(artId)??Load(artId)):Load(artId);
        if(tex==null)return null;
        using var img=tex.GetImage();
        if(img==null||img.IsEmpty())return null;
        using var dup=img.Duplicate() as Image;
        if(dup==null)return null;
        if(dup.IsCompressed())dup.Decompress();dup.Convert(Image.Format.Rgba8);
        int side=Mathf.Min(dup.GetWidth(),dup.GetHeight());
        using var sq=dup.GetRegion(new Rect2I((dup.GetWidth()-side)/2,(dup.GetHeight()-side)/2,side,side));
        using var scaled=sq.Duplicate() as Image;
        if(scaled==null)return null;
        scaled.Resize(CircleArtSize,CircleArtSize,Image.Interpolation.Lanczos);scaled.Convert(Image.Format.Rgba8);
        return Battle.BoardArtRasterizer.CompareCircleWithLegacy(scaled,.8f);
    }

    private static Image LoadImageForTrace(string path)
    {
        using var frameTrace = Battle.BattleFrameTrace.Measure("art.decode");
        return Image.LoadFromFile(path);
    }

    private static Texture2D LoadUncached(int cardId, string packId = null)
    {
        using var frameTrace = Battle.BattleFrameTrace.Measure("art.baseCold");
        try
        {
            var abs = ResolveArtFile(cardId, variant: 0, evolved: false, packId: packId);
            if (!string.IsNullOrEmpty(abs) && File.Exists(abs))
            {
                return LoadResolvedTexture(cardId, abs);
            }
        }
        catch { }

        try
        {
            // 卡图已全部迁入各卡包 cards/，res://assets/cards 不再存在。
        }
        catch { }

        return null;
    }

    private static readonly Dictionary<(string PackId, int CardId), Texture2D> _evolvedCache = new();
    private static readonly HashSet<(string PackId, int CardId)> _evolvedMissing = new();

    /// <summary>
    /// 加载一张卡的**进化后**立绘（assets/cards/&lt;id&gt;_e.png）。
    ///
    /// 源素材文件名是 {id}+末位：0=进化前、1=进化后；导入时把末位 1
    /// 落成 &lt;id&gt;_e.png。没有进化后立绘的卡返回 null，调用方继续用
    /// 进化前的图 —— 只换边框颜色也不影响可读性。
    /// </summary>
    public static Texture2D LoadEvolved(int cardId, string packId = null)
    {
        int variant = GetPreferredVariant(cardId);
        if (variant != 0) return LoadVariant(cardId, variant, evolved: true, packId: packId);

        var key = (packId ?? "", cardId);
        if (_evolvedCache.TryGetValue(key, out var cached)) return cached;
        if (_evolvedMissing.Contains(key)) return null;

        var tex = LoadEvolvedUncached(cardId, packId);
        if (tex != null) _evolvedCache[key] = tex;
        else _evolvedMissing.Add(key);
        return tex;
    }

    private static Texture2D LoadEvolvedUncached(int cardId, string packId = null)
    {
        using var frameTrace = Battle.BattleFrameTrace.Measure("art.evoCold");
        try
        {
            var abs = ResolveArtFile(cardId, variant: 0, evolved: true, packId: packId);
            if (!string.IsNullOrEmpty(abs) && File.Exists(abs))
            {
                return LoadResolvedTexture(cardId, abs);
            }
        }
        catch { }

        try
        {
            // 卡图已全部迁入各卡包 cards/，res://assets/cards 不再存在。
        }
        catch { }

        return null;
    }


    // ---------------------------------------------------------------- 多变体异画（126 轮）

    /// <summary>cardId -> 当前选用立绘变体代号（0=原画，3=异画I，5=异画II…）。</summary>
    private static readonly Dictionary<int, int> _preferredVariant = new();

    /// <summary>某卡当前选用的变体代号（默认 0 原画）。</summary>
    private static bool _prefsLoaded;
    private static string PrefsPath => ContentPaths.FilePath("decks", "art_variants.json");

    /// <summary>首次访问时把玩家选过的异画偏好从磁盘读回来。</summary>
    private static void EnsurePrefsLoaded()
    {
        if (_prefsLoaded) return;
        _prefsLoaded = true;
        try
        {
            if (!File.Exists(PrefsPath)) return;
            using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(PrefsPath));
            foreach (var prop in doc.RootElement.EnumerateObject())
                if (int.TryParse(prop.Name, out int cid) && prop.Value.TryGetInt32(out int v) && v > 0)
                    _preferredVariant[cid] = v;
        }
        catch { }
    }

    private static void SavePrefs()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(PrefsPath)!);
            var dict = new Dictionary<string, int>();
            foreach (var kv in _preferredVariant) dict[kv.Key.ToString()] = kv.Value;
            File.WriteAllText(PrefsPath, System.Text.Json.JsonSerializer.Serialize(dict));
        }
        catch { }
    }

    public static int GetPreferredVariant(int cardId)
    {
        EnsurePrefsLoaded();
        return _preferredVariant.TryGetValue(cardId, out int v) ? v : 0;
    }

    /// <summary>
    /// 切换某卡的立绘版本（0=原画，3=异画I…）。一处切换，全场景生效：
    /// 手牌、详情、构筑台、战场棋子全走 Load/LoadEvolved，下次取图即新版。
    /// </summary>
    public static void SetPreferredVariant(int cardId, int variantCode)
    {
        EnsurePrefsLoaded();
        if (variantCode <= 0) _preferredVariant.Remove(cardId);
        else _preferredVariant[cardId] = variantCode;
        // Old-speculation requests carry the old preference; cancel without
        // throwing away valid actual textures of each distinct variant.
        ResetBattleArtSpeculation(keepActive: true);
        foreach (var key in new List<(int, bool)>(_circleCache.Keys))
            if (key.Item1 == cardId) _circleCache.Remove(key);
        ShadowverseFan.Ui.Battle.BoardUnitWidget.InvalidateArtCache(cardId);
        // 落盘：不存的话重启游戏后图鉴里选好的异画会全部丢失。
        SavePrefs();
    }

    /// <summary>探测某卡磁盘上可用的立绘档位（图鉴渲染切换按钮用）。</summary>
    // Cache file names, not decoded images. Preserve the exact same directory
    // priority and filename forms that ResolveArtFile uses.
    private static readonly Dictionary<string, string> _variantPackDirectories = new(System.StringComparer.Ordinal);
    private static readonly Dictionary<string, HashSet<string>> _variantFileNames = new(System.StringComparer.Ordinal);
    private static readonly System.StringComparer FileNameComparer = System.OperatingSystem.IsWindows()
        ? System.StringComparer.OrdinalIgnoreCase : System.StringComparer.Ordinal;

    public static void RefreshVariantIndex()
    {
        _variantPackDirectories.Clear();
        _variantFileNames.Clear();
    }

    private static string CachedVariantDirectory(string packId)
    {
        if (string.IsNullOrEmpty(packId)) return null;
        if (!_variantPackDirectories.TryGetValue(packId, out string path))
        {
            path = ContentPaths.PackCardsDirectory(packId);
            _variantPackDirectories[packId] = path;
        }
        return path;
    }

    private static HashSet<string> IndexedFileNames(string dir)
    {
        if (_variantFileNames.TryGetValue(dir, out var hit)) return hit;
        var files = new HashSet<string>(FileNameComparer);
        try
        {
            if (Directory.Exists(dir))
                foreach (string path in Directory.EnumerateFiles(dir))
                    files.Add(Path.GetFileName(path));
        }
        catch (System.IO.IOException) { }
        catch (System.UnauthorizedAccessException) { }
        _variantFileNames[dir] = files;
        return files;
    }

    public static List<(int Code, string Label)> GetAvailableVariants(int cardId, string packId = null)
    {
        var list = new List<(int, string)> { (0, "原画") };
        int[] altCodes = { 3, 5, 7, 9 };
        string[] altNames = { "异画 I", "异画 II", "异画 III", "异画 IV" };
        var dirs = CandidateArtDirectories(cardId, packId, CachedVariantDirectory);
        for (int i = 0; i < altCodes.Length; i++)
        {
            string[] names = ArtFileNames(cardId, altCodes[i], evolved: false);
            bool exists = false;
            foreach (string dir in dirs)
            {
                var indexed = IndexedFileNames(dir);
                foreach (string name in names)
                {
                    // A card ID or stale manifest entry is not proof of actual art.
                    if (!indexed.Contains(name) || !File.Exists(Path.Combine(dir, name))) continue;
                    exists = true;
                    break;
                }
                if (exists) break;
            }
            if (exists) list.Add((altCodes[i], altNames[i]));
        }
        return list;
    }

    public static Texture2D LoadVariant(int cardId, int variant, bool evolved, string packId = null)
    {
        var key = (packId ?? "", cardId, variant, evolved);
        if (_variantCache.TryGetValue(key, out var hit)) return hit;
        using var frameTrace = Battle.BattleFrameTrace.Measure("art.variantCold");

        string path = ResolveVariantArtFile(cardId, variant, evolved, packId);
        Texture2D tex = null;
        if (path != null)
        {
            try { tex = LoadResolvedTexture(cardId, path); }
            catch { }
        }
        _variantCache[key] = tex;
        return tex;
    }

    private static string ResolveVariantArtFile(int cardId, int variant, bool evolved, string packId)
    {
        string path = ResolveArtFile(cardId, variant, evolved, packId: packId);
        // Preserve the exact old priority including the missing evolved-alternate fallback.
        if (path == null && evolved && variant > 0)
            path = ResolveArtFile(cardId, variant, evolved: false, packId: packId);
        if (path == null && variant > 0)
            path = ResolveArtFile(cardId, 0, evolved, packId: packId);
        return path;
    }

    private static readonly Dictionary<(string PackId, int CardId, int Variant, bool Evolved), Texture2D> _variantCache = new();

    /// <summary>
    /// 找立绘文件：只查卡包自己的 cards/ 目录。
    ///
    /// 布局唯一：data/&lt;卡池&gt;/&lt;卡包&gt;/cards/&lt;卡号&gt;.png
    /// 不存在全局图库兜底，也不跨卡包扫描 —— 卡图与卡包严格一对一。
    /// 兼容 &lt;id&gt;_3.png（异画）与源素材 9 位 &lt;id&gt;3.png。
    /// </summary>
    private static List<string> CandidateArtDirectories(int cardId,string packId,System.Func<string,string> directoryForPack)
        =>new(EnumerateArtDirectories(cardId,packId,directoryForPack));

    // Exact old pack priority; do not touch other packs' filesystem before
    // checking whether the explicitly selected/registered pack already has it.
    private static IEnumerable<string> EnumerateArtDirectories(int cardId,string packId,System.Func<string,string> directoryForPack)
    {
        var explicitDir=directoryForPack(packId);
        if(explicitDir!=null)yield return explicitDir;
        string regPackId=_cardPackId.TryGetValue(cardId,out var pid)?pid:null;
        if(!string.Equals(regPackId,packId,System.StringComparison.OrdinalIgnoreCase))
        {
            var regDir=directoryForPack(regPackId);
            if(regDir!=null)yield return regDir;
        }
        foreach(var ap in _activePoolPacks)
        {
            if(string.Equals(ap,packId,System.StringComparison.OrdinalIgnoreCase)||
               string.Equals(ap,regPackId,System.StringComparison.OrdinalIgnoreCase))continue;
            var d=directoryForPack(ap);
            if(d!=null)yield return d;
        }
    }

    private static string[] ArtFileNames(int cardId, int variant, bool evolved)
    {
        return variant switch
        {
            0 => evolved ? new[] { $"{cardId}_e.png", $"{cardId}1.png" }
                         : new[] { $"{cardId}.png", $"{cardId}0.png" },
            _ => evolved ? new[] { $"{cardId}_{variant}_e.png", $"{cardId}_{variant + 1}.png", $"{cardId}{variant + 1}.png" }
                         : new[] { $"{cardId}_{variant}.png", $"{cardId}{variant}.png" },
        };

    }

    private static string ResolveArtFile(int cardId,int variant,bool evolved,string packId=null)
    {
        using var frameTrace=Battle.BattleFrameTrace.Measure("art.pathResolve");
        return FindArtFile(cardId,variant,evolved,EnumerateArtDirectories(cardId,packId,ContentPaths.PackCardsDirectory));
    }

    private static string FindArtFile(int cardId,int variant,bool evolved,IEnumerable<string> dirs)
    {
        string[] names=ArtFileNames(cardId,variant,evolved);
        foreach(var dir in dirs)
        {
            if (!System.IO.Directory.Exists(dir)) continue;
            foreach (var fn in names)
            {
                string full = System.IO.Path.Combine(dir, fn);
                if (File.Exists(full)) return full;
            }
        }
        return null;
    }

    internal static (string eager,string lazy,double eagerMs,double lazyMs) CompareArtPathForShot(int cardId,int variant,bool evolved,string packId,bool lazyFirst)
    {
        string Eager()=>FindArtFile(cardId,variant,evolved,CandidateArtDirectories(cardId,packId,ContentPaths.PackCardsDirectory));
        string Lazy()=>ResolveArtFile(cardId,variant,evolved,packId);
        (string path,double ms) Timed(System.Func<string> action)
        {
            long start=System.Diagnostics.Stopwatch.GetTimestamp();string path=action();
            return (path,System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds);
        }
        // Alternate the order; either strategy may benefit from OS cache.
        (string path,double ms) eager,lazy;
        if(lazyFirst){lazy=Timed(Lazy);eager=Timed(Eager);}
        else{eager=Timed(Eager);lazy=Timed(Lazy);}
        return (eager.path,lazy.path,eager.ms,lazy.ms);
    }

    /// <summary>仅清理单张卡的立绘缓存（导入/切换异画时避免把全库数千张缓存一并清空）。</summary>
    public static void InvalidateCard(int cardId)
    {
        if (cardId <= 0) return;
        RefreshVariantIndex();
        ResetBattleArtSpeculation(keepActive: true);
        InvalidateResolvedPaths(cardId);
        foreach (var k in new List<(string, int)>(_cache.Keys)) if (k.Item2 == cardId) _cache.Remove(k);
        foreach (var k in new List<(string, int)>(_missing)) if (k.Item2 == cardId) _missing.Remove(k);
        foreach (var k in new List<(string, int)>(_evolvedCache.Keys)) if (k.Item2 == cardId) _evolvedCache.Remove(k);
        foreach (var k in new List<(string, int)>(_evolvedMissing)) if (k.Item2 == cardId) _evolvedMissing.Remove(k);
        foreach (var k in new List<(string, int, int, bool)>(_variantCache.Keys)) if (k.Item2 == cardId) _variantCache.Remove(k);
        foreach (var k in new List<(int, bool)>(_circleCache.Keys)) if (k.Item1 == cardId) _circleCache.Remove(k);
        ShadowverseFan.Ui.Battle.BoardUnitWidget.InvalidateArtCache(cardId);
    }

    /// <summary>清空缓存（换素材、热重载时调用）。</summary>
    public static void ClearCache()
    {
        RefreshVariantIndex();
        ResetBattleArtSpeculation(keepActive: true);
        _resolvedTextures.Clear();
        _pathsByCard.Clear();
        _circleCache.Clear();
        _cache.Clear();
        _missing.Clear();
        // 早先只清了这两张表：在 DIY 里上传进化后立绘或异画后预览不刷新，
        // 因为进化/异画各有自己的缓存与缺失表。
        _evolvedCache.Clear();
        _evolvedMissing.Clear();
        _variantCache.Clear();
    }
}