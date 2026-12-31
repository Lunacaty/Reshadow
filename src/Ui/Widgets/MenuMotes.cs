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
        // 统一柔和的细碎金尘光点，不抢 8 位主战壁纸本身的画面氛围。
        float unit = Mathf.Min(Size.X / 1280, Size.Y / 720);
        for (int i = 0; i < 42; i++)
        {
            int seed = i + 29 * scene;
            float f = Mathf.PosMod(seed * .618f + _time * (.030f + i % 5 * .006f), 1f);
            float x = .30f + (seed * .3819f % .70f) + .022f * Mathf.Sin(f * 6 + seed);
            var p = new Vector2(Size.X * x, Size.Y * (1 - f));
            float alpha = opacity * 0.72f * Mathf.Sin(f * Mathf.Pi) * (.67f + .29f * Mathf.Cos(i + _time * 2));
            if (p.X > .55f * Size.X && p.X < .92f * Size.X && p.Y < .55f * Size.Y) alpha *= .28f;
            float r = (1.8f + seed % 5) * unit;
            var light = new Color(SunCourt.Light, alpha);
            DrawCircle(p, r, new Color(SunCourt.Gold, alpha * .16f), true, -1, true);
            if (i % 3 == 0) SunCourt.Star(this, p, r * 1.15f, light);
            else DrawCircle(p, r * .32f, light, true, -1, true);
        }
    }
}
