using System;
using Godot;

namespace ShadowverseFan.Ui.Theme;

/// <summary>主菜单和对战共用的原画、珐琅底板与金属镶边。只在绘制线程创建资源。</summary>
internal static class SunCourt
{
    public static readonly Color Ink = new("271510"), Gold = new("E2AE61"), Light = new("FFF0C5"),
        Bronze = new("88502B"), Wine = new("89252A"), Clear = new("27151000");

    private static Font _roman, _display;
    public static Font Roman => _roman ??= new SystemFont { FontNames = ["Baskerville Old Face", "Georgia", "Times New Roman", "serif"] };
    public static Font Display => _display ??= new SystemFont { FontNames = ["STZhongsong", "SimSun", "Songti SC", "Noto Serif CJK SC"], FontWeight = 650 };

    private static Texture2D _court;
    private static readonly string[] MenuNames = ["Clockwork", "Airmail", "Dawn", "Lotus", "Shrine", "Tideglass", "Starweaver"];
    private static readonly Texture2D[] _menu = new Texture2D[MenuNames.Length];
    // 菜单第一次打开时解码一次，切图时只变更绘制透明度。
    public static Texture2D MenuPainting(int id) => _menu[id] ??= LoadPainting(MenuNames[id]);
    internal static string MenuVideoPath(int id) => $"res://src/Ui/MenuVideo/{MenuNames[id]}.ogv";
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
    public static void StatBadge(CanvasItem c, Vector2 pos, bool attack, int value, Font font, Color number, float scale = 1)
    {
        Vector2[] face = attack
            ? [new(0,-19), new(14,-3), new(11,10), new(0,15), new(-11,10), new(-14,-3)]
            : [new(0,-16), new(14,-11), new(13,4), new(8,11), new(0,17), new(-8,11), new(-13,4), new(-14,-11)];
        Color tint = attack ? new("107789") : new("B21F35");
        var colors = new Color[face.Length];
        for (int i = 0; i < face.Length; i++)
        {
            colors[i] = face[i].Y < 0 ? tint.Lightened(i == 0 ? .35f : .04f) : tint.Darkened(.52f);
            face[i] = pos + face[i] * scale;
        }
        Vector2[] edge = [..face,face[0]];
        c.DrawPolyline(edge, Ink, 4 * scale, true);
        c.DrawPolygon(face, colors);
        c.DrawPolyline(edge, Gold, 2 * scale, true);
        c.DrawPolyline([face[^1],face[0],face[1]], Light, scale, true);
        Center(c, font, value.ToString(), pos, (int)((value >= 100 ? 11 : value >= 10 ? 15 : 19) * scale), number, 4);
    }

    public static void Center(CanvasItem c, Font font, string text, Vector2 p, int size, Color color, int stroke = 0)
    {
        float w = font.GetStringSize(text, HorizontalAlignment.Left, -1, size).X;
        var pos = (p + new Vector2(-w * .5f, (font.GetAscent(size) - font.GetDescent(size)) * .5f)).Round();
        if (stroke > 0) c.DrawStringOutline(font, pos, text, HorizontalAlignment.Left, -1, size, stroke, Ink);
        c.DrawString(font, pos, text, HorizontalAlignment.Left, -1, size, color);
    }
}
