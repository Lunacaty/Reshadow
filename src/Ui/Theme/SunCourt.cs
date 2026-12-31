using System;
using Godot;

namespace ShadowverseFan.Ui.Theme;

/// <summary>主菜单和对战共用的原画、珐琅底板与金属镶边。只在绘制线程创建资源。</summary>
internal static class SunCourt
{
    public static readonly Color Ink = new("271510"), Gold = new("E2AE61"), Light = new("FFF0C5"),
        Bronze = new("88502B"), Wine = new("89252A"), Clear = new("27151000");

    private static Font _roman, _display, _statNumber;
    public static Font Roman => _roman ??= new SystemFont { FontNames = ["Baskerville Old Face", "Georgia", "Times New Roman", "serif"] };
    public static Font Display => _display ??= new SystemFont { FontNames = ["STZhongsong", "SimSun", "Songti SC", "Noto Serif CJK SC"], FontWeight = 650 };
    public static Font StatNumberFont => _statNumber ??= CreateStatNumberFont();

    private static Font CreateStatNumberFont()
    {
        using var stream = typeof(SunCourt).Assembly.GetManifestResourceStream("Reshadow.Fonts.CinzelDecorative-Bold.ttf");
        if (stream != null)
        {
            var bytes = new byte[checked((int)stream.Length)];
            stream.ReadExactly(bytes);
            return new FontFile
            {
                Data = bytes,
                Oversampling = 2.0f,
            };
        }
        return new SystemFont
        {
            FontNames = ["Georgia", "Cambria", "Times New Roman"],
            FontWeight = 800,
            Oversampling = 2.0f,
        };
    }

    private static Texture2D _court;
    private sealed record MenuWallpaperEntry(string Name, string VideoPath, string StillPath);
    private static readonly string[] DefaultMenuOrder = ["Claire", "Sylfreya", "Malu", "Velary", "Lico", "Carmilla", "Angelica", "Rochelle"];
    private static System.Collections.Generic.List<MenuWallpaperEntry> _menuEntries;
    private static Texture2D[] _menu;

    private static System.Collections.Generic.List<MenuWallpaperEntry> EnsureMenuEntries()
    {
        if (_menuEntries != null) return _menuEntries;
        var list = new System.Collections.Generic.List<MenuWallpaperEntry>();
        var seen = new System.Collections.Generic.HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void TryAddFolder(string dir)
        {
            if (!System.IO.Directory.Exists(dir)) return;
            string name = System.IO.Path.GetFileName(dir);
            if (string.IsNullOrEmpty(name) || !seen.Add(name)) return;
            string vid = FindInDir(dir, "wallpaper.ogv", $"{name}-wallpaper.ogv");
            string png = FindInDir(dir, "wallpaper.png", $"{name}-wallpaper.png");
            if (!string.IsNullOrEmpty(vid) || !string.IsNullOrEmpty(png))
                list.Add(new MenuWallpaperEntry(name, vid, png));
        }

        static string FindInDir(string dir, params string[] names)
        {
            foreach (var n in names)
            {
                string p = System.IO.Path.Combine(dir, n);
                if (System.IO.File.Exists(p)) return p;
            }
            return "";
        }

        string root = ContentPaths.Root ?? "";
        // 1) 优先按默认顺序扫描 8 位原创主战的自包含目录 leaders/live2d/<name>/
        foreach (var defName in DefaultMenuOrder)
            TryAddFolder(System.IO.Path.Combine(root, "leaders", "live2d", defName.ToLowerInvariant()));

        // 2) 自动扫描所有其他自包含主战目录（leaders/live2d/*/ 与 leaders/custom/*/）
        foreach (var parent in new[]
        {
            System.IO.Path.Combine(root, "leaders", "live2d"),
            System.IO.Path.Combine(root, "leaders", "custom"),
        })
        {
            if (!System.IO.Directory.Exists(parent)) continue;
            var dirs = System.IO.Directory.GetDirectories(parent);
            Array.Sort(dirs, StringComparer.OrdinalIgnoreCase);
            foreach (var sub in dirs) TryAddFolder(sub);
        }

        // 3) 向下兼容旧的 leaders/wallpapers/<Name>-wallpaper.ogv|.png 与内置回退
        foreach (var defName in DefaultMenuOrder)
        {
            if (!seen.Add(defName)) continue;
            string vid = ContentPaths.FilePath("leaders", "wallpapers", $"{defName}-wallpaper.ogv");
            string png = ContentPaths.FilePath("leaders", "wallpapers", $"{defName}-wallpaper.png");
            list.Add(new MenuWallpaperEntry(
                defName,
                System.IO.File.Exists(vid) ? vid : $"res://src/Ui/MenuVideo/{defName}.ogv",
                System.IO.File.Exists(png) ? png : ""));
        }

        _menuEntries = list;
        _menu = new Texture2D[list.Count];
        return _menuEntries;
    }

    internal static int MenuSceneCount => EnsureMenuEntries().Count;
    // 菜单第一次打开时从外置热加载目录解码一次，切图时只变更绘制透明度。
    public static Texture2D MenuPainting(int id)
    {
        var entries = EnsureMenuEntries();
        if (entries.Count == 0) return Court;
        if ((uint)id >= (uint)entries.Count) id = 0;
        return _menu[id] ??= LoadMenuWallpaperStill(entries[id]);
    }
    internal static string MenuVideoPath(int id)
    {
        var entries = EnsureMenuEntries();
        if (entries.Count == 0) return "";
        if ((uint)id >= (uint)entries.Count) id = 0;
        var e = entries[id];
        if (!string.IsNullOrEmpty(e.VideoPath)) return e.VideoPath;
        return $"res://src/Ui/MenuVideo/{e.Name}.ogv";
    }
    private static Texture2D LoadMenuWallpaperStill(MenuWallpaperEntry entry)
    {
        if (!string.IsNullOrEmpty(entry.StillPath) && System.IO.File.Exists(entry.StillPath))
        {
            using var img = new Image();
            if (img.Load(entry.StillPath) == Error.Ok)
            {
                img.GenerateMipmaps();
                return ImageTexture.CreateFromImage(img);
            }
        }
        return LoadPainting(entry.Name);
    }
    public static Texture2D Court => _court ??= LoadPainting("Courtyard");

    private static readonly string[] BattleNames = ["Courtyard", "BattleFrost", "BattleForest", "BattleAstral"];
    private static readonly Texture2D[] _battlePaintings = new Texture2D[BattleNames.Length];
    private static readonly string[] BattleVideoNames = ["Courtyard", "FrostSanctuary", "ElvenRuins", "CelestialObservatory"];
    private static readonly Texture2D[] _battleVideoStills = new Texture2D[BattleVideoNames.Length];
    internal static string BattleVideoPath(int id) => $"res://src/Ui/BattleVideo/{BattleVideoNames[id]}.ogv";
    internal static Texture2D BattleMotionStill(int id)
    {
        string name = "BattleMotionStill" + BattleVideoNames[id];
        if (typeof(SunCourt).Assembly.GetManifestResourceInfo($"Reshadow.Art.{name}.png") == null) return null;
        return _battleVideoStills[id] ??= LoadPainting(name);
    }
    internal static int BattlePaintingCount => BattleNames.Length;
    internal static bool HasBattlePainting(int id) => id == 0 || (id > 0 && id < BattleNames.Length
        && typeof(SunCourt).Assembly.GetManifestResourceInfo($"Reshadow.Art.{BattleNames[id]}.png") != null);
    internal static Texture2D BattlePainting(int id) => id == 0 || !HasBattlePainting(id) ? Court
        : _battlePaintings[id] ??= LoadPainting(BattleNames[id]);

    private static readonly System.Collections.Generic.Dictionary<string, Texture2D> _flowArt = new();
    public static Texture2D FlowArt(string name)
    {
        if (name is not ("01_ward_shield" or "02_turn_seal" or "03_card_back" or "04_leader_crest" or "05_result_laurel" or "06_log_book" or "07_deck_case" or "08_evolution_gem")) return null;
        if (_flowArt.TryGetValue(name, out var texture)) return texture;
        using var stream = typeof(SunCourt).Assembly.GetManifestResourceStream($"Reshadow.Art.{name}.png");
        using var image = new Image();
        if (stream != null)
        {
            var bytes = new byte[checked((int)stream.Length)];
            stream.ReadExactly(bytes);
            if (image.LoadPngFromBuffer(bytes) == Error.Ok)
            {
                image.GenerateMipmaps();
                texture = ImageTexture.CreateFromImage(image);
            }
        }
        return _flowArt[name] = texture;
    }
    private static Texture2D LoadPainting(string name)
    {
        using var stream = typeof(SunCourt).Assembly.GetManifestResourceStream($"Reshadow.Art.{name}.png");
        using var img = new Image();
        if (stream != null)
        {
            var bytes = new byte[checked((int)stream.Length)];
            stream.ReadExactly(bytes);
            if (img.LoadPngFromBuffer(bytes) == Error.Ok)
            {
                img.GenerateMipmaps();
                return ImageTexture.CreateFromImage(img);
            }
        }
        GD.PushWarning($"缺少场景原画 {name}");
        using var fallback = Image.CreateEmpty(1, 1, false, Image.Format.Rgb8);
        fallback.Fill(Ink);
        return ImageTexture.CreateFromImage(fallback);
    }

    public static void Cover(Control canvas, Texture2D tex, Vector2 focus, Color? tint = null)
    {
        var size = canvas.Size;
        if (size.X <= 0 || size.Y <= 0) return;
        var src = tex.GetSize();
        var visible = size / Mathf.Max(size.X / src.X, size.Y / src.Y);
        canvas.DrawTextureRectRegion(tex, new Rect2(Vector2.Zero, size),
            new Rect2((src - visible) * focus, visible), tint ?? Colors.White);
    }

    public static void Fade(CanvasItem c, Rect2 rect, Color start, Color end, bool horizontal = false)
    {
        var a = rect.Position;
        var b = rect.End;
        c.DrawPolygon([a, new(b.X, a.Y), b, new(a.X, b.Y)],
            [start, horizontal ? end : start, end, horizontal ? start : end]);
    }

    public static void Gem(CanvasItem c, Vector2 p, float x, float y, Color color)
    {
        Vector2[] v = [p - new Vector2(0, y), p + new Vector2(x, 0), p + new Vector2(0, y), p - new Vector2(x, 0)];
        c.DrawPolygon(v, [color.Lightened(.65f), color, color.Darkened(.45f), color]);
        c.DrawPolyline([v[0], v[1], v[2], v[3], v[0]], new Color(Light, color.A * .85f), 1, true);
    }

    public static void Star(CanvasItem c, Vector2 p, float r, Color color)
    {
        float s = r * .18f;
        c.DrawColoredPolygon([p + Vector2.Up * r, p + new Vector2(s, -s), p + Vector2.Right * r * .77f,
            p + new Vector2(s, s), p + Vector2.Down * r, p + new Vector2(-s, s),
            p + Vector2.Left * r * .77f, p - new Vector2(s, s)], color);
    }

    // 切角、窄金边和上下明暗带。绘制不改变控件尺寸或鼠标命中区域。
    public static void Plaque(CanvasItem c, Rect2 rect, Color fill, Color edge, float cut = 8)
    {
        var (x, y) = (rect.Position.X, rect.Position.Y);
        var (r, b) = (rect.End.X, rect.End.Y);
        float k = Mathf.Min(cut, Mathf.Min(rect.Size.X, rect.Size.Y) * .47f);
        Vector2[] v = [new(x+k,y),new(r-k,y),new(r,y+k),new(r,b-k),new(r-k,b),new(x+k,b),new(x,b-k),new(x,y+k)];
        var top = fill.Lightened(.10f);
        var bot = fill.Darkened(.4f);
        c.DrawPolygon(v, [top,top,fill,bot,bot,bot,bot,fill]);
        c.DrawPolyline([..v, v[0]], edge, 1.45f, true);
        c.DrawLine(new(x+k+1,y+1), new(r-k-1,y+1), new Color(Light,.4f), 1, true);
        c.DrawLine(new(x+k,b-2), new(r-k,b-2), new Color(Ink,.65f), 1);
    }

    public static void Disc(CanvasItem c, Vector2 p, float r, Color enamel, Color edge)
    {
        c.DrawCircle(p + new Vector2(0, 2), r + 1.5f, new Color("180B09B0"), true, -1, true);
        c.DrawCircle(p, r, edge.Darkened(.45f), true, -1, true);
        c.DrawArc(p, r - 1, -.91f * Mathf.Pi, .12f * Mathf.Pi, 36, edge.Lightened(.38f), 2, true);
        c.DrawCircle(p, r - 2, enamel.Darkened(.56f), true, -1, true);
        c.DrawCircle(p - Vector2.Down * r * .07f, r * .82f, enamel, true, -1, true);
        c.DrawArc(p, r * .87f, 0, Mathf.Tau, 48, edge, 1.15f, true);
        c.DrawArc(p, r * .72f, 3.62f, 4.96f, 18, new Color(Colors.White, .32f), 1.45f, true);
    }

    // 攻击用剑尖轮廓，生命用盾形，色弱玩家也能依靠形状和左右位置区分。
    // 纯代码按 SunCourt 统一几何金属画风分层绘制（无翅膀装饰）：
    //   evolveTier == 0: 素雅古铜/精钢单层剑盾
    //   evolveTier == 1: 锻金双层阶梯切角剑盾（1.08x）+ 顶部暖金小菱面
    //   evolveTier >= 2: 星界紫金+铂白双层锐棱剑盾（1.14x）+ 顶部白金小菱钻
    public static void StatBadge(CanvasItem c, Vector2 pos, bool attack, int value, Font font, Color number, float scale = 1, int evolveTier = 0)
    {
        float tierScale = evolveTier switch
        {
            >= 2 => 1.14f,
            1    => 1.08f,
            _    => 1.00f,
        };
        float s = scale * tierScale;

        Vector2[] raw = attack
            ? [new(0, -21f), new(16f, -5f), new(13f, 12f), new(0, 18f), new(-13f, 12f), new(-16f, -5f)]
            : [new(0, -18f), new(16f, -12f), new(15f, 5f), new(9f, 13f), new(0, 19f), new(-9f, 13f), new(-15f, 5f), new(-16f, -12f)];

        static Vector2[] BuildPoly(Vector2[] src, Vector2 center, float mul, Vector2 offset = default)
        {
            var dst = new Vector2[src.Length];
            for (int i = 0; i < src.Length; i++)
                dst[i] = center + offset + src[i] * mul;
            return dst;
        }
        static Vector2[] Close(Vector2[] poly) => [..poly, poly[0]];

        // 1) 柔和底影 + 纤细紧致的深墨外廓
        var shadowPoly = BuildPoly(raw, pos, s * 1.11f, new Vector2(0f, 1.5f * scale));
        c.DrawColoredPolygon(shadowPoly, new Color("12070672"));
        if (evolveTier >= 2)
        {
            var haloPoly = BuildPoly(raw, pos, s * 1.17f);
            c.DrawColoredPolygon(haloPoly, new Color("8B5CF630"));
        }

        float outerMul = evolveTier >= 1 ? 1.095f : 1.06f;
        var inkOuter = BuildPoly(raw, pos, s * outerMul);
        c.DrawColoredPolygon(inkOuter, Ink);

        // 2) 纤细精致的金属边框（厚度收窄约 25~30%，把更多空间留给通透的中心宝石底面）
        var metalOuter = BuildPoly(raw, pos, s * (evolveTier >= 1 ? 1.035f : 1.00f));
        var metalCols = new Color[metalOuter.Length];
        if (evolveTier >= 2)
        {
            // 超进化：外层深紫金 → 铂白紫晶锐棱渐变
            for (int i = 0; i < raw.Length; i++)
                metalCols[i] = raw[i].Y < -6f ? new Color("F3E8FF")
                             : raw[i].Y < 4f  ? new Color("C084FC")
                             : new Color("5B21B6");
        }
        else if (evolveTier == 1)
        {
            // 普通进化：精致暖鎏金双层阶梯
            for (int i = 0; i < raw.Length; i++)
                metalCols[i] = raw[i].Y < -6f ? new Color("FFF3B0")
                             : raw[i].Y < 4f  ? new Color("F2B93B")
                             : new Color("8A5212");
        }
        else
        {
            // 未进化：温润有质感的古铜单层金属边（不发白抢眼，亦不发黑发暗）
            for (int i = 0; i < raw.Length; i++)
                metalCols[i] = raw[i].Y < -6f ? new Color("E4BE88")
                             : raw[i].Y < 4f  ? new Color("BC8B52")
                             : new Color("754E27");
        }
        c.DrawPolygon(metalOuter, metalCols);
        c.DrawPolyline(Close(metalOuter),
            evolveTier >= 2 ? new Color("E9D5FFD4") : evolveTier == 1 ? new Color("FDE68AD4") : new Color("EDD0A4BB"),
            1.0f * scale, true);

        // 进化 / 超进化纤细双层阶梯凹槽与内金属刃
        if (evolveTier >= 1)
        {
            var groove = BuildPoly(raw, pos, s * 0.96f);
            c.DrawColoredPolygon(groove, evolveTier >= 2 ? new Color("27104A") : new Color("3A1F0A"));

            var stepRim = BuildPoly(raw, pos, s * 0.93f);
            var stepCols = new Color[stepRim.Length];
            for (int i = 0; i < raw.Length; i++)
            {
                if (evolveTier >= 2)
                    stepCols[i] = raw[i].Y < 0f ? new Color("FFFFFF") : new Color("A855F7");
                else
                    stepCols[i] = raw[i].Y < 0f ? new Color("FFF7CC") : new Color("D98A1A");
            }
            c.DrawPolygon(stepRim, stepCols);
        }

        // 3) 珐琅内腔：纯正高饱和「上暗下明」宝石渐变（绝不掺白、不见白）
        //    左剑（攻击）：未进化=纯钴蓝 / 普通进化=醇暖金 / 超进化=纯紫晶
        //    右盾（生命）：三档统一醇厚绯红宝石底面，靠古铜/锻金/紫金铂白框体区分精致度
        float cavityMul = evolveTier >= 1 ? 0.875f : 0.90f;
        var cavity = BuildPoly(raw, pos, s * cavityMul);
        Color topTint, midTint, botTint, botRimTint;
        if (attack)
        {
            if (evolveTier >= 2)
            {
                topTint = new Color("2E1065");
                midTint = new Color("6D28D9");
                botTint = new Color("9F5CF6");
                botRimTint = new Color("A86BF788");
            }
            else if (evolveTier == 1)
            {
                topTint = new Color("5E2804");
                midTint = new Color("B8660A");
                botTint = new Color("E8A818");
                botRimTint = new Color("F0B42488");
            }
            else
            {
                topTint = new Color("0A274A");
                midTint = new Color("135898");
                botTint = new Color("2B8CE0");
                botRimTint = new Color("3598EA88");
            }
        }
        else
        {
            topTint = new Color("450A14");
            midTint = new Color("9F152D");
            botTint = new Color("D9364E");
            botRimTint = new Color("E2445C88");
        }
        var cavityCols = new Color[cavity.Length];
        for (int i = 0; i < raw.Length; i++)
            cavityCols[i] = raw[i].Y < -6f ? topTint : raw[i].Y < 5f ? midTint : botTint;
        c.DrawPolygon(cavity, cavityCols);

        // 纤细内腔边缘刻线 + 同色系极轻微底沿收边（不叠白色反光面、不混白）
        int botIdx = attack ? 3 : 4;
        c.DrawPolyline(Close(cavity),
            evolveTier >= 2 ? new Color("C4B5FD99") : evolveTier == 1 ? new Color("F5C85C99") : new Color("D6AE7C80"),
            (evolveTier >= 2 ? 1.0f : 0.9f) * scale, true);
        c.DrawPolyline([cavity[botIdx - 1], cavity[botIdx], cavity[botIdx + 1]],
            botRimTint, 0.95f * scale, true);

        // 4) 进化 / 超进化顶部顶点简洁小菱面点缀（绝无翅膀）
        if (evolveTier >= 1)
        {
            Vector2 apex = metalOuter[0] + new Vector2(0f, -0.4f * scale);
            float rx = (evolveTier >= 2 ? 3.8f : 3.1f) * scale;
            float ry = (evolveTier >= 2 ? 4.4f : 3.6f) * scale;
            Vector2[] dOut = [apex + new Vector2(0, -ry - 1.0f * scale), apex + new Vector2(rx + 1.0f * scale, 0),
                              apex + new Vector2(0, ry + 1.0f * scale), apex + new Vector2(-rx - 1.0f * scale, 0)];
            c.DrawColoredPolygon(dOut, Ink);
            Gem(c, apex, rx, ry, evolveTier >= 2 ? new Color("E0F2FE") : new Color("FDE047"));
        }

        // 5) 内嵌 CinzelDecorative-Bold 攻防数字（饱满大气填满徽章中心，粗深墨描边 #1A0C06 确保 100% 高对比清晰）
        var numFont = StatNumberFont;
        var numColor = number == Colors.White ? new Color("FFFDF6") : number;
        int strokePx = Mathf.Max(4, Mathf.RoundToInt((attack && evolveTier == 1 ? 7.0f : 6.5f) * scale));
        float yOff = (attack ? 1.2f : 0.6f) * scale;
        int fontSize = Mathf.Max(12, Mathf.RoundToInt((value >= 100 ? 17f : value >= 10 ? 24f : 31f) * scale));
        Center(c, numFont, value.ToString(), pos + new Vector2(0f, yOff), fontSize, numColor, strokePx, new Color("1A0C06"));
    }

    public static void Center(CanvasItem c, Font font, string text, Vector2 p, int size, Color color, int stroke = 0, Color? strokeColor = null)
    {
        float w = font.GetStringSize(text, HorizontalAlignment.Left, -1, size).X;
        var pos = (p + new Vector2(-w * .5f, (font.GetAscent(size) - font.GetDescent(size)) * .5f)).Round();
        if (stroke > 0) c.DrawStringOutline(font, pos, text, HorizontalAlignment.Left, -1, size, stroke, strokeColor ?? Ink);
        c.DrawString(font, pos, text, HorizontalAlignment.Left, -1, size, color);
    }
}
