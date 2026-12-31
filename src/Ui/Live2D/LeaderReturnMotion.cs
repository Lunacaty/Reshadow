using System;
using System.IO;

namespace ShadowverseFan.Ui.Live2D;

/// <summary>
/// One-shot animation for a live portrait returning from a leader cut-in.
/// The time coordinate u is measured in rises. The shoulders crest at u=1,
/// then the chin, the ends of the hair and the lightest ornaments follow.
/// </summary>
internal sealed class LeaderReturnMotion : CubismModelInstance.IPoseLayer
{
    internal enum Actor { Other, Carmilla, Angelica, Claire, Rochelle, Lico, Malu, Sylfreya, Velary }

    // Angles are native Cubism angle parameters, not rotations of the viewport.
    private readonly record struct Head(float X, float Y, float Z);
    private readonly record struct Gesture(
        float Rise, float Height, float Travel, float Flex, float HeadDelay,
        Head Entry, Head Lift, Head Dip, Head Rest);

    private readonly Actor _actor;
    private readonly Gesture _clip;
    private float _rise, _u, _weight, _turn, _drag, _tip, _trailing;
    private Spring _hair, _ends;
    private Head _head;
    private const float End = 3.95f;
    public bool Active { get; private set; }
    public float Duration => _rise * End;
    public Projection Placement { get; private set; }

    public LeaderReturnMotion(string modelPath)
    {
        string name = Path.GetFileNameWithoutExtension(Path.GetFileNameWithoutExtension(modelPath));
        _actor = name.ToLowerInvariant() switch
        {
            "carmilla" => Actor.Carmilla, "angelica" => Actor.Angelica,
            "claire" => Actor.Claire, "rochelle" => Actor.Rochelle,
            "lico" => Actor.Lico, "malu" => Actor.Malu,
            "sylfreya" => Actor.Sylfreya, "velary" => Actor.Velary,
            _ => Actor.Other
        };
        _clip = _actor switch
        {
            // Glance aside, sweep back into the frame, then settle into a slight smirk.
            Actor.Carmilla => new(.365f, .055f, -.085f, 1.00f, .22f,
                new(-16,-12, 12), new(8, 14,-10), new(-4,-9, 5), new(4,4,-6)),
            // Keep the wink from the video through the rise. Let the veil settle late.
            Actor.Angelica => new(.348f, .048f, .067f, .86f, .29f,
                new(11,-11,-21), new(-6,11,-12), new(6,-7, 8), new(1,4,-5)),
            // A short, decisive chin lift followed by a much slower ponytail.
            Actor.Claire => new(.306f, .057f, .096f, 1.08f, .12f,
                new(-19,-15,-12), new(7,18, 9), new(-4,-10,-4), new(-2,7,2)),
            // The gaze opens after the floating body has come to a stop.
            Actor.Rochelle => new(.435f, .043f, -.037f, .86f, .39f,
                new(5,-17,-8), new(-5,10,6), new(1,-6,-3), new(0,2,1)),
            Actor.Lico => new(.313f, .037f, -.077f, 1.02f, .20f,
                new(14,-15,16), new(15,14,-12), new(-7,-11,9), new(2,7,-5)),
            Actor.Malu => new(.373f, .043f, .061f, .78f, .27f,
                new(-9,-17,8), new(3,13,-8), new(-6,-10,6), new(5,4,-11)),
            Actor.Sylfreya => new(.414f, .048f, .071f, .89f, .32f,
                new(-15,9,10), new(-7,16,-6), new(5,-11,5), new(0,3,-4)),
            Actor.Velary => new(.324f, .021f, -.062f, .87f, .15f,
                new(12,-16,-10), new(-8,17,7), new(3,-13,-6), new(-3,7,3)),
            _ => new(.355f, .035f, .025f, 0f, .16f, default, default, default, default)
        };
    }

    public void Begin(float duration)
    {
        // Slightly slower, more graceful rise and settle (less snappy/jelly).
        _rise = _clip.Rise * 1.32f * Math.Clamp(duration / .52f, .5f, 2f);
        _u = 0;
        _hair = _ends = new Spring { Position = Height(0) };
        Active = true;
        Sample();
    }

    public void Cancel()
    {
        Active = false;
        Placement = default;
    }

    private static float Ease(float u, float from, float to)
    {
        float v = Math.Clamp((u - from) / (to - from), 0f, 1f);
        return v * v * (3f - 2f * v);
    }

    private static float Beats(float u, float entry, float up, float dip, float settle) =>
        entry + (up - entry) * Ease(u, .33f, 1f)
              + (dip - up) * Ease(u, 1f, 1.56f)
              + (settle - dip) * Ease(u, 1.56f, 2.34f);

    // Displacements are fractions of the visible portrait height. Never move the arch.
    private float Height(float u)
    {
        // Keep vertical overshoot and downward catch subtle so portraits settle
        // with graceful weight instead of bouncing like jelly.
        float h = _clip.Height * 0.45f;
        if (u < 1f)
        {
            float v = 1f - u;
            return (1.035f + h) * v * v * (1f + .22f * u) - h;
        }
        // Gentle single settle: slight crest (-h) -> whisper of catch (+catchDepth) -> rest (0).
        float catchDepth = _actor == Actor.Velary ? .006f : .14f * h;
        return -h + (h + catchDepth) * Ease(u, 1f, 1.72f)
                  - catchDepth * Ease(u, 1.72f, 2.48f);
    }

    // A strand follows the moving attachment point. It trails during acceleration
    // and travels above the attachment when it brakes. Integrate in small steps,
    // independent of how often the game draws the portrait.
    private struct Spring
    {
        public float Position;
        private float _velocity;

        public void Follow(float target, float w, float damping, float dt)
        {
            _velocity += ((target - Position) * w * w - 2f * damping * w * _velocity) * dt;
            Position += _velocity * dt;
        }
    }

    public void Advance(float dt)
    {
        if (!Active) return;
        float next = _u + dt / _rise;
        if (next >= End)
        {
            Cancel();
            return;
        }
        int count = Math.Max(1, (int)MathF.Ceiling((next - _u) * 90f));
        float du = (next - _u) / count;
        for (int i = 1; i <= count; i++)
        {
            float baseY = Height(_u + i * du);
            _hair.Follow(baseY, 4.4f, .86f, du);
            _ends.Follow(baseY, 3.3f, .82f, du);
        }
        _u = next;
        Sample();
    }

    private static float Lag(float differential)
    {
        // Air drag on ascent is smaller than the flare at the top of the arc.
        float response = 2.05f + 5.95f * Ease(differential, -.065f, .060f);
        return MathF.Tanh(differential * response);
    }

    private void Sample()
    {
        float u = _u;
        _weight = 1f - Ease(u, 2.26f, End);
        float y = Height(u);
        _drag = Lag(y - _hair.Position);
        _tip = Lag(y - _ends.Position);
        _turn = Beats(u, -1f, .68f, -.32f, .11f);
        _trailing = Beats(u - .47f, -.65f, 1f, -.56f, .26f);
        float a = u - _clip.HeadDelay;
        var (start, up, down, stop) = (_clip.Entry, _clip.Lift, _clip.Dip, _clip.Rest);
        _head = new Head(Beats(a,start.X,up.X,down.X,stop.X),
                         Beats(a,start.Y,up.Y,down.Y,stop.Y),
                         Beats(a,start.Z,up.Z,down.Z,stop.Z));

        float sway = _clip.Travel * .36f * _weight;
        float x = sway * Beats(u, 1f, -.20f, .08f, -.01f);
        float size = 1f + _weight * Beats(u, -.045f, -.018f, .010f, -.002f);
        float roll = sway * .30f * _turn;
        if (_actor is Actor.Sylfreya or Actor.Velary)
        {
            // The sword and spear arms are bound in world space. Carry their
            // weight through the shared pivot, including both grips.
            float sideShift = MathF.Sign(_clip.Travel) * _turn * _weight;
            x += sideShift * .012f;
            roll -= sideShift * .032f;
        }
        // Her wing roots are attached below the head warp. Transfer the larger
        // part of the roll to the shared transform so it carries the wings.
        if (_actor == Actor.Sylfreya) roll -= _head.Z * .0045f * _weight;
        Placement = new Projection(x, y, size, roll, _drag, _tip, _trailing,
            _clip.Flex * _weight, MathF.Sign(_clip.Travel), _actor);
    }

    // The projection is a single continuous map over the *posed* model. Two
    // touching meshes and the alpha mask see the same displacement at a join.
    // No guess about the free edge of a drawable is made from its name or bounds.
    internal readonly struct Projection
    {
        private readonly float _x, _y, _cos, _sin, _drag, _tip, _sweep, _flare;
        private readonly float _left, _right;

        internal Projection(float x, float y, float size, float roll,
            float drag, float tip, float swing, float flex, float side, Actor actor)
        {
            _x = x;
            _y = y;
            _cos = MathF.Cos(roll) * size;
            _sin = MathF.Sin(roll) * size;
            _drag = drag * flex * .046f;
            _tip = tip * flex * .083f;
            _sweep = side * swing * flex * .035f;
            _flare = (.028f * drag + .036f * tip) * flex;
            _left = actor switch
            {
                Actor.Carmilla => 1.15f, Actor.Claire => .37f, Actor.Malu => .65f, _ => .84f
            };
            _right = actor switch
            {
                Actor.Claire => .55f, Actor.Lico => .42f, Actor.Angelica => .38f,
                Actor.Sylfreya => .38f, Actor.Velary => 0f,
                Actor.Malu => .65f, _ => .84f
            };
        }

        // x is centred on the portrait, y starts at its top. The space inside
        // the temples moves rigidly. Further out, the longer delay dominates.
        public (float X, float Y) Project(float x, float y)
        {
            float radius = MathF.Abs(x);
            float free = Ease(radius, .168f, .515f) * (x < 0f ? _left : _right);
            float late = Ease(radius + .10f * y, .245f, .61f);
            float rise = _drag + (_tip - _drag) * late;
            float px = x + free * (_sweep + _flare * x * 1.55f);
            float py = y - free * (rise - _sweep * x * .52f) - .66f;
            return (_x + _cos * px - _sin * py, .66f + _y + _sin * px + _cos * py);
        }
    }

    public void Apply(CubismModelInstance.Pose pose)
    {
        if (_actor == Actor.Other) return;
        float u = _u, w = _weight;
        float side = MathF.Sign(_clip.Travel);
        float chest = Beats(u - .07f, -5f, 6.5f, -5f, 1.4f);
        float bodyGain = _actor is Actor.Sylfreya or Actor.Velary ? .065f : 1f;
        pose.Blend("ParamBodyAngleX", side * _turn * 6.2f * bodyGain, w);
        pose.Blend("ParamBodyAngleY", chest * bodyGain, w);
        pose.Blend("ParamBodyAngleZ", side * _turn * 6.6f * bodyGain, w);
        pose.Blend("ParamBreath", Beats(u - .18f, .12f, .99f, .32f, .69f), w);
        pose.Blend("ParamAngleX", _head.X, w);
        pose.Blend("ParamAngleY", _head.Y, w);
        pose.Blend("ParamAngleZ", _actor == Actor.Sylfreya ? .12f * _head.Z : _head.Z, w);
        Expression(pose);
        Secondary(pose, side);
    }

    private void Expression(CubismModelInstance.Pose pose)
    {
        float u = _u, w = _weight;
        float gazeX = _head.X * .018f;
        float gazeY = _head.Y * .012f;
        float brow = 0, slant = 0, smile = 0, lips = 0;
        float open = 1, wink = 0, browBias = 0;
        switch (_actor)
        {
            case Actor.Angelica:
                // ParamEyeL is the eye on the viewer's right.
                wink = 1 - Ease(u, 1.12f, 1.83f);
                smile = Beats(u, .31f, .70f, .22f, .12f);
                browBias = .36f * wink;
                lips = .78f - .5f * Ease(u, 1.36f, 2.7f);
                gazeX = 0;
                break;
            case Actor.Carmilla:
                open = .35f + .65f * Ease(u, .44f, 1.23f)
                     - .22f * (Ease(u, 1.36f, 1.88f) - Ease(u, 1.88f, 2.61f));
                browBias = .48f * Ease(u, .66f, 1.48f);
                lips = .68f * Ease(u, .61f, 1.52f);
                smile = .29f * Ease(u, .61f, 1.34f);
                break;
            case Actor.Claire:
                gazeX = -.53f * (1f - Ease(u, .63f, 1.25f));
                slant = .39f;
                brow = Beats(u, -.19f, .43f, -.23f, .12f);
                open = 1f - Ease(u, 1.24f, 1.46f) + Ease(u, 1.55f, 1.95f);
                lips = .33f * Ease(u, 1.50f, 2.55f);
                break;
            case Actor.Rochelle:
                open = Ease(u, .82f, 1.58f);
                gazeY = -.28f * (1f - Ease(u, 1.23f, 2.78f));
                break;
            case Actor.Lico:
                gazeX = .62f * (1f - Ease(u, 1.15f, 1.96f));
                open = 1f - Ease(u, 1.04f, 1.32f) + Ease(u, 1.65f, 2.11f);
                smile = .90f - .65f * Ease(u, 1.95f, 2.7f);
                brow = Beats(u, .17f, .65f, .22f, .08f);
                lips = .68f;
                break;
            case Actor.Malu:
                open = Ease(u, .54f, 1.28f);
                gazeX = -.42f * (1f - Ease(u, .97f, 2.13f));
                brow = Beats(u, -.24f, .59f, .24f, .11f);
                smile = .37f;
                lips = .58f;
                break;
            case Actor.Sylfreya:
                gazeX = -.49f * (1f - Ease(u, .84f, 1.91f));
                open = 1f - Ease(u, .92f, 1.22f) + Ease(u, 1.41f, 1.98f);
                lips = .28f * Ease(u, 1.1f, 2.54f);
                break;
            case Actor.Velary:
                open = Beats(u, .54f, .98f, .76f, 1f);
                slant = .58f;
                lips = .49f * Ease(u, 1.21f, 2.28f);
                browBias = -.25f;
                break;
        }
        pose.Blend("ParamEyeLOpen", open * (1f - wink), w);
        pose.Blend("ParamEyeROpen", open, w);
        pose.Blend("ParamEyeLSmile", smile, w);
        pose.Blend("ParamEyeRSmile", smile, w);
        pose.Blend("ParamEyeBallX", gazeX, w);
        pose.Blend("ParamEyeBallY", gazeY, w);
        pose.Blend("ParamBrowLY", brow + browBias, w);
        pose.Blend("ParamBrowRY", brow - browBias, w);
        pose.Blend("ParamBrowLAngle", slant, w);
        pose.Blend("ParamBrowRAngle", slant, w);
        pose.Blend("ParamMouthForm", lips, w);
        pose.Blend("ParamMouthOpenY", 0, w);
    }

    private void Secondary(CubismModelInstance.Pose pose, float side)
    {
        // Use the authored chains: adjacent links have their own response
        // and preserve the anchors painted into the native Live2D warp grids.
        float w = _weight;
        float near = side * (.37f * _drag + .56f * _turn);
        float far = side * (.50f * _tip + .58f * _trailing);
        float pendulum = side * Beats(_u - .29f, -.64f, .87f, -.54f, .20f);
        pose.Blend("ParamHairFront1", near * .67f, w);
        pose.Blend("ParamHairFront2", far * .63f, w);
        pose.Blend("ParamHairSide1", near, w);
        pose.Blend("ParamHairSide2", far, w);
        pose.Blend("ParamThinLock", far, w);
        float tail = _actor == Actor.Claire ? _drag * .58f : near;
        float end = _actor == Actor.Claire ? _tip * .55f : far;
        if (_actor == Actor.Angelica)
        {
            tail *= .48f;
            end *= .48f;
        }
        if (_actor == Actor.Sylfreya)
        {
            // Thin overlaps where the back hair crosses the wings.
            tail *= .26f;
            end *= .24f;
        }
        pose.Blend("ParamTailSwing1", tail, w);
        pose.Blend("ParamTailSwing2", end, w);
        pose.Blend("ParamHairBack", end * .82f, w);
        pose.Blend("ParamPendantSwing", pendulum, w);
        pose.Blend("ParamEarTwitchL", pendulum, w);
        pose.Blend("ParamEarTwitchR", pendulum * .72f + .18f * far, w);
        pose.Blend("ParamRibbonSwing", near, w);
        pose.Blend("ParamRibbonEnd", far, w);
        pose.Blend("ParamBowTipL", far, w);
        // Sleeve joins on the six standing rigs have a small underpaint margin.
        float sleeve = _actor is Actor.Carmilla or Actor.Rochelle ? .64f : .085f;
        pose.Blend("ParamSleeve1", sleeve * near, w);
        pose.Blend("ParamSleeve2", sleeve * .82f * far, w);
        pose.Blend("ParamCoatFlap1", _drag, w);
        pose.Blend("ParamCoatFlap2", _tip, w);
        pose.Blend("ParamCord", pendulum, w);
        switch (_actor)
        {
            case Actor.Angelica:
                pose.Blend("ParamTippet", far * .45f, w);
                pose.Blend("ParamWingLift", -_drag * .75f, w);
                pose.Blend("ParamWingTip", -_tip * .75f, w);
                break;
            case Actor.Claire:
                pose.Blend("ParamPlume", .38f * _tip + .24f * _trailing, w);
                pose.Blend("ParamMantle", -near * .80f, w);
                pose.Blend("ParamPauldrons", .53f * pendulum, w);
                break;
            case Actor.Malu:
                pose.Blend("ParamBrim", -.56f * _drag + .36f * _turn, w);
                pose.Blend("ParamHatFold", -_tip, w);
                pose.Blend("ParamClasp", pendulum, w);
                break;
            case Actor.Lico:
                pose.Blend("ParamWisp", Beats(_u - .54f, -.38f, .42f, -.22f, .14f), w);
                pose.Blend("ParamGuestTip", -.45f * _trailing, w);
                pose.Blend("ParamPrayer", pendulum, w);
                break;
            case Actor.Sylfreya:
                pose.Blend("ParamWingLift", -Beats(_u - .24f, -.64f, .81f, -.44f, .28f), w);
                pose.Blend("ParamWingTip", -.72f * _trailing, w);
                pose.Blend("ParamStreamer", far * .55f, w);
                break;
            case Actor.Velary:
                pose.Blend("ParamPauldrons", -pendulum, w);
                pose.Blend("ParamStreamer", far, w);
                break;
        }
    }
}
