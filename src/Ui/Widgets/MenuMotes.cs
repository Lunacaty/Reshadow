using Godot;
using ShadowverseFan.Ui.Theme;

namespace ShadowverseFan.Ui.Widgets;

/// <summary>单独重绘光尘，背景、字标和菜单无需随帧重画。</summary>
internal partial class MenuMotes : Control
{
    public int Scene { get; set; }
    private int _next;
    private float _alpha;
    private float _time, _sinceDraw;

    public void Blend(int from, int to, float amount)
    {
        Scene = from;
        _next = to;
        _alpha = amount;
        if (amount >= 1) { Scene = to; _alpha = 0; }
    }

    public override void _Ready()
    {
        MouseFilter = MouseFilterEnum.Ignore;
        SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
    }

    public override void _Process(double delta)
    {
        _sinceDraw += (float)delta;
        if (_sinceDraw < 1f / 30) return;
        _time += _sinceDraw;
        _sinceDraw = 0;
        QueueRedraw();
    }

    public override void _Draw()
    {
        if (Size.X <= 0 || Size.Y <= 0) return;
        DrawLayer(Scene, 1 - _alpha);
        if (_alpha > 0) DrawLayer(_next, _alpha);
    }

    private void DrawLayer(int scene, float opacity)
    {
        // 工坊的泡泡缓升，信使的羽片斜落，日曜之城的金尘上扬。
        float unit = Mathf.Min(Size.X / 1280, Size.Y / 720);
        for (int i = 0; i < 57; i++)
        {
            int seed = i + 29 * scene;
            float f = Mathf.PosMod(seed * .618f + _time * (.033f + i % 5 * .008f), 1f);
            float x = .32f + (seed * .3819f % .71f) + .026f * Mathf.Sin(f * 7 + seed);
            var p = new Vector2(Size.X * (x - (scene == 1 ? .14f * f : 0)), Size.Y * (scene == 1 ? f : 1 - f));
            float alpha = opacity * Mathf.Sin(f * Mathf.Pi) * (.67f + .29f * Mathf.Cos(i + _time * 2));
            if (p.X > .55f * Size.X && p.X < .9f * Size.X && p.Y < .53f * Size.Y) alpha *= .32f;
            float r = (2 + seed % 6) * unit;
            var light = new Color(SunCourt.Light, alpha);
            if (scene == 0 && i % 4 == 0)
            {
                DrawArc(p, r * 1.65f, 0, Mathf.Tau, 24, new Color(SunCourt.Light, alpha * .52f), 1, true);
                DrawArc(p, r * 1.31f, 3.5f, 4.9f, 10, light, 1.6f, true);
                SunCourt.Star(this, p + Vector2.Right * r, r * .75f, light);
            }
            else if (scene == 1 && i % 4 == 0)
            {
                var axis = Vector2.Right.Rotated(seed + f * 4 + .35f * Mathf.Sin(_time * 1.7f + seed)) * r;
                var side = axis.Orthogonal() * .46f;
                DrawColoredPolygon([p - axis * 1.7f, p + side, p + axis * 1.4f, p - side * .58f], light);
                DrawLine(p - axis * 2, p + axis, new Color(SunCourt.Gold, alpha), 1, true);
            }
            else if (scene == 3)
            {
                // Fine magitech sparks, matching the new tram scene's neon rim light.
                var neon = seed % 2 == 0 ? new Color("61E4FC") : new Color("FF90E7");
                DrawCircle(p, r * 1.25f, new Color(neon, alpha * .09f), true, -1, true);
                DrawCircle(p, r * .42f, new Color(neon, alpha * .68f), true, -1, true);
                if (i % 3 == 0)
                    SunCourt.Star(this, p, r * .88f, new Color(neon.Lerp(Colors.White, .48f), alpha));
            }
            else
            {
                DrawCircle(p, r, new Color(SunCourt.Gold, alpha * .18f), true, -1, true);
                if (i % 3 == 0) SunCourt.Star(this, p, r * 1.3f, light);
                else DrawCircle(p, r * .34f, light, true, -1, true);
            }
        }
    }
}
