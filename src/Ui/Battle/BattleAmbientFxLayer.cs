using Godot;

namespace ShadowverseFan.Ui.Battle;

/// <summary>
/// Lightweight ambient layer. Position and time are strictly visual; no match state,
/// gameplay random stream, input handling, or textures. Insert after the background
/// but below interactive battlefield controls.
/// </summary>
public partial class BattleAmbientFxLayer : Control
{
    private const int GoldDust = 0, Frost = 1, ForestPollen = 2, StarMotes = 3;
    private const float DrawInterval = 1f / 30f;
    private const float Tau = Mathf.Tau;

    private struct Particle
    {
        public float Path, Phase, Speed, Radius, Wave, Shimmer;
        public int Band;
    }
    private Particle[] _particles = System.Array.Empty<Particle>();
    private int _profile = GoldDust;
    private double _elapsed;
    private float _untilDraw;

    /// <summary>
    /// Profiles: 0 golden rising dust, 1 drifting frost, 2 floating forest pollen,
    /// 3 slow twinkling stars. The seed affects only this layer's visual arrangement.
    /// </summary>
    public void Configure(int profile, int visualSeed)
    {
        _profile = Mathf.Clamp(profile, GoldDust, StarMotes);
        int count = _profile switch { GoldDust => 38, Frost => 34, ForestPollen => 40, _ => 29 };
        // Explicit bounded, private PRNG makes layout repeatable across redraws while
        // remaining completely independent from the simulator's RNG.
        uint state = unchecked((uint)visualSeed) ^ 0x9E3779B9u ^ ((uint)_profile * 0x85EBCA6Bu);
        if (state == 0) state = 1;
        float Next()
        {
            state ^= state << 13; state ^= state >> 17; state ^= state << 5;
            return (state & 0x00FFFFFFu) / 16777216f;
        }
        _particles = new Particle[count];
        for (int i = 0; i < count; i++)
        {
            _particles[i] = new Particle
            {
                Path = Next(), Phase = Next(), Speed = Next(), Radius = Next(),
                Wave = Next(), Shimmer = Next(), Band = i % 4
            };
        }
        _elapsed = 0;
        _untilDraw = 0;
        QueueRedraw();
    }

    public override void _Ready()
    {
        MouseFilter = MouseFilterEnum.Ignore;
        FocusMode = FocusModeEnum.None;
        SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        if (_particles.Length == 0) Configure(GoldDust, 1);
        SetProcess(true);
    }

    public override void _Process(double delta)
    {
        _elapsed += delta;
        _untilDraw += (float)delta;
        if (_untilDraw < DrawInterval) return;
        _untilDraw = 0;
        if (IsVisibleInTree()) QueueRedraw();
    }

    public override void _Draw()
    {
        Vector2 v = Size;
        if (v.X < 2 || v.Y < 2) return;
        float u = Mathf.Clamp(Mathf.Min(v.X / 1280f, v.Y / 720f), .45f, 1.65f);
        float time = (float)_elapsed;
        foreach (var mote in _particles)
        {
            float speed = _profile switch
            {
                GoldDust => .037f + mote.Speed * .030f,
                Frost => .025f + mote.Speed * .019f,
                ForestPollen => .023f + mote.Speed * .023f,
                _ => .012f + mote.Speed * .011f
            };
            float f = Mathf.PosMod(mote.Phase + time * speed, 1f);
            // Fade to zero before every wrapped edge so particles never teleport visibly.
            float phase = Mathf.Sin(f * Mathf.Pi);
            float wave = Mathf.Sin(mote.Wave * Tau + time * (.36f + mote.Speed * .16f));
            float slowWave = Mathf.Sin(mote.Path * Tau + time * .21f);
            float vertical = _profile == Frost ? f : 1f - f;
            float x, y;
            if (mote.Band < 2)
            {
                // Side corridors leave the board center and most hand cards uncovered.
                float inset = .025f + mote.Path * .13f + wave * .015f;
                x = mote.Band == 0 ? inset : 1f - inset;
                y = .115f + vertical * .77f;
            }
            else
            {
                // Four outer crescent regions avoid both central leader medallions.
                float side = mote.Band == 2 ? -1f : 1f;
                float sweep = .16f + f * .23f;
                x = .5f + side * sweep + wave * .013f;
                y = mote.Path < .5f ? .048f + mote.Path * .13f : .91f - (mote.Path - .5f) * .12f;
                y += slowWave * .015f;
            }
            var p = new Vector2(x * v.X, y * v.Y);
            // Keep silhouettes gentle even at their brightest: the actual game widgets
            // render above us, and only faint color lands on the background itself.
            float shimmer = .67f + .33f * Mathf.Sin(time * (1.15f + mote.Shimmer * .85f) + mote.Shimmer * Tau);
            float opacity = phase * shimmer * (.17f + mote.Radius * .24f);
            float r = u * (1.05f + mote.Radius * 2.4f);
            switch (_profile)
            {
                case Frost: DrawFrost(p, r, opacity, mote, time); break;
                case ForestPollen: DrawPollen(p, r, opacity, mote, wave); break;
                case StarMotes: DrawStar(p, r, opacity, mote, time); break;
                default: DrawDust(p, r, opacity, mote, wave); break;
            }
        }
    }

    private static Color WithA(Color c, float a) => new(c.R, c.G, c.B, Mathf.Clamp(a, 0, 1));
    private void Halo(Vector2 p, float r, Color c, float alpha)
    {
        DrawCircle(p, r * 2.7f, WithA(c, alpha * .105f), true, -1, true);
        DrawCircle(p, r * 1.7f, WithA(c, alpha * .22f), true, -1, true);
    }

    private void DrawDust(Vector2 p, float r, float alpha, Particle mote, float wave)
    {
        var col = mote.Shimmer < .30f ? new Color("FFF2BF") : new Color("F6B56B");
        Halo(p, r, col, alpha);
        DrawCircle(p, r * .52f, WithA(col, alpha), true, -1, true);
        if (mote.Radius > .73f)
            DrawLine(p + new Vector2(wave * r, r * 3.2f), p, WithA(col, alpha * .32f), 1, true);
    }

    private void DrawFrost(Vector2 p, float r, float alpha, Particle mote, float time)
    {
        var col = mote.Shimmer < .52f ? new Color("D7F9FF") : new Color("9DD4F1");
        Halo(p, r, col, alpha * .70f);
        DrawCircle(p, r * .44f, WithA(col, alpha), true, -1, true);
        if (mote.Radius > .66f)
        {
            float angle = mote.Wave * Tau + time * .09f;
            for (int k = 0; k < 3; k++)
            {
                Vector2 d = new Vector2(Mathf.Cos(angle + k * Tau / 6), Mathf.Sin(angle + k * Tau / 6)) * r;
                DrawLine(p - d, p + d, WithA(col, alpha * .64f), .85f, true);
            }
        }
    }

    private void DrawPollen(Vector2 p, float r, float alpha, Particle mote, float wave)
    {
        var col = mote.Shimmer < .46f ? new Color("E9DF9E") : new Color("B3E4A0");
        Halo(p, r * 1.1f, col, alpha);
        var stem = new Vector2(wave * r * 1.2f, -r * .6f);
        DrawCircle(p, r * .66f, WithA(col, alpha * .58f), true, -1, true);
        DrawCircle(p + stem * .35f, r * .32f, WithA(new Color("F8FFE3"), alpha), true, -1, true);
    }

    private void DrawStar(Vector2 p, float r, float alpha, Particle mote, float time)
    {
        var col = mote.Shimmer < .4f ? new Color("C9DAFF") : new Color("E6C5EB");
        float twinkle = .7f + .3f * Mathf.Sin(time * 1.6f + mote.Wave * Tau);
        Halo(p, r, col, alpha * twinkle);
        if (mote.Radius > .52f)
        {
            float tall = r * (1.05f + twinkle);
            Vector2[] rays = [p + new Vector2(0, -tall), p + new Vector2(r * .34f, 0),
                p + new Vector2(0, tall), p - new Vector2(r * .34f, 0)];
            DrawColoredPolygon(rays, WithA(col, alpha * twinkle));
            DrawLine(p + new Vector2(-r, 0), p + new Vector2(r, 0), WithA(col, alpha * .62f), 1, true);
        }
        else DrawCircle(p, r * .45f, WithA(col, alpha), true, -1, true);
    }
}
