using Godot;
using ShadowverseFan.Ui.Theme;

namespace ShadowverseFan.Ui.Widgets;

internal enum MenuSymbol { Battle, Lan, Deck, Book, Replay, Director, Quill, Pack, Settings, Exit }

internal partial class CourtMenuButton : BaseButton
{
    public MenuSymbol Symbol { get; init; }
    public string Caption { get; init; }
    private float _lit;
    private bool _focused;

    public override void _Ready()
    {
        FocusMode = FocusModeEnum.All;
        MouseEntered += Animate;
        MouseExited += Animate;
        FocusEntered += () => { _focused = !IsHovered(); Animate(); };
        FocusExited += () => { _focused = false; Animate(); };
        ButtonDown += QueueRedraw;
        ButtonUp += QueueRedraw;
        SetProcess(false);
    }

    private void Animate() => SetProcess(true);

    public override void _Process(double delta)
    {
        float target = IsHovered() || _focused ? 1f : 0f;
        _lit = Mathf.MoveToward(_lit, target, (float)delta * 7f);
        QueueRedraw();
        if (_lit == target) SetProcess(false);
    }

    public override void _Draw()
    {
        var center = Size / 2;
        bool primary = Symbol == MenuSymbol.Battle;
        bool small = Symbol >= MenuSymbol.Replay;
        var gold = SunCourt.Gold.Lerp(SunCourt.Light, _lit);
        var ink = new Color("3C1F16");
        DrawSetTransform(new Vector2(0, GetDrawMode() == DrawMode.Pressed ? 2 : 0), 0, Vector2.One);
        if (primary)
        {
            var plate = new Rect2(10, 5, Size.X - 20, Size.Y - 10);
            SunCourt.Plaque(this, plate.Grow(3), ink, SunCourt.Bronze, 24);
            SunCourt.Plaque(this, plate, gold, SunCourt.Light, 23);
            SunCourt.Plaque(this, plate.Grow(-3), new Color("9B1F25").Lerp(new Color("DB462C"), _lit), ink, 21);
            SunCourt.Plaque(this, plate.Grow(-7), new Color("9B1F25").Lerp(new Color("CE432C"), _lit), gold, 17);
            foreach (int side in new[] { -1, 1 })
            {
                var dx = Vector2.Right * side;
                SunCourt.Gem(this, center + dx * 174, 12, 15, SunCourt.Bronze);
                SunCourt.Gem(this, center + dx * 174, 6, 9, gold);
                SunCourt.Star(this, center + dx * (131 + 5 * _lit), 7, gold);
                DrawLine(center + dx * 165, center + dx * (140 + 5 * _lit), gold, 1.4f, true);
            }
        }
        else
        {
            var mid = new Color(new Color("B2602F"), (small ? 0f : .13f) + _lit * .62f);
            SunCourt.Fade(this, new Rect2(0, 1, center.X, Size.Y-2), SunCourt.Clear, mid, true);
            SunCourt.Fade(this, new Rect2(center.X, 1, center.X, Size.Y-2), mid, SunCourt.Clear, true);
            if (!small)
            {
                var edge = new Color(gold, .32f + .55f * _lit);
                SunCourt.Fade(this, new Rect2(0, Size.Y - 1, center.X, 1), SunCourt.Clear, edge, true);
                SunCourt.Fade(this, new Rect2(center.X, Size.Y - 1, center.X, 1), edge, SunCourt.Clear, true);
                var p = center + Vector2.Right * (110 + _lit * 7);
                DrawPolyline([p + new Vector2(-4,-6),p + new Vector2(2,0),p + new Vector2(-4,6)], edge, 1.8f, true);
            }
        }

        string caption = small ? Caption : string.Join(" ", Caption.ToCharArray());
        float shift = _lit * 4;
        SunCourt.Center(this, SunCourt.Display, caption, center + Vector2.Right * ((primary ? 19 : small ? 15 : 5) + shift),
            primary ? 29 : small ? 18 : 22, SunCourt.Light.Lerp(Colors.White, _lit), 2);
        DrawSetTransform(new Vector2((primary ? 111 : small ? center.X - 43 : 65) + shift, center.Y),
            0, Vector2.One * (primary ? 1.27f : small ? .82f : 1));
        DrawIcon(primary ? SunCourt.Light : gold);
    }

    private void DrawIcon(Color c)
    {
        void Path(params Vector2[] v) => DrawPolyline(v, c, 1.85f, true);
        void Ring(float x, float y, float r) => DrawArc(new(x,y),r,0,Mathf.Tau,32,c,1.7f,true);
        switch (Symbol)
        {
            case MenuSymbol.Battle:
                for (int d = -1; d <= 1; d += 2)
                {
                    DrawColoredPolygon([new(-11*d,-11),new(-6*d,-9),new(6*d,6),new(-9*d,-6)],c);
                    Path(new(3*d,9),new(9*d,3));
                    Path(new(5*d,5),new(11*d,11));
                    DrawCircle(new(11*d,11),1.7f,c);
                }
                break;
            case MenuSymbol.Lan:
                Ring(0,0,11);
                DrawArc(Vector2.Zero, 5, 0, Mathf.Tau, 20, c, 1.3f, true);
                Path(new(-12,0),new(12,0));
                Path(new(0,-12),new(0,12));
                break;
            case MenuSymbol.Deck:
                if (SunCourt.FlowArt("07_deck_case") is {} box)
                {
                    DrawTextureRect(box, new Rect2(-16, -16, 32, 32), false);
                    break;
                }
                Path(new(-7,8),new(-12,-7),new(-5,-10));
                Path(new(-3,9),new(-6,-10),new(1,-11));
                Path(new(0,10),new(2,-9),new(13,-7),new(11,12),new(0,10));
                SunCourt.Star(this,new(6,1),4,c);
                break;
            case MenuSymbol.Book:
                Path(new(0,10),new(-5,7),new(-12,7),new(-12,-9),new(-5,-9),new(0,-6),
                    new(5,-9),new(12,-9),new(12,7),new(5,7),new(0,10),new(0,-6));
                break;
            case MenuSymbol.Replay:
                DrawArc(Vector2.Zero,11,-2.65f,3.1f,32,c,2,true);
                Path(new(-10,-12),new(-10,-5),new(-3,-5));
                DrawColoredPolygon([new(-3,-5),new(5,0),new(-3,5)],c);
                break;
            case MenuSymbol.Director:
                Path(new(-11,-7),new(10,-12),new(11,-7),new(-11,-2),new(11,-2),
                    new(11,10),new(-11,10),new(-11,-7));
                Path(new(-5,-8),new(-1,-5));
                Path(new(3,-10),new(7,-7));
                break;
            case MenuSymbol.Quill:
                Path(new(-11,11),new(6,-6));
                Path(new(-6,6),new(-4,-3),new(4,-10),new(12,-12),new(9,-3),new(4,-2),
                    new(6,0),new(2,4),new(-6,6));
                break;
            case MenuSymbol.Pack:
                Path(new(0,12),new(11,6),new(11,-6),new(0,-12),new(-11,-6),new(-11,6),new(0,12),new(0,0),
                    new(-11,-6),new(0,0),new(11,-6));
                break;
            case MenuSymbol.Settings:
                Ring(0, 0, 5.2f);
                for (int i = 0; i < 6; ++i)
                {
                    var dir = Vector2.Right.Rotated(i * Mathf.Tau / 6f);
                    Path(dir * 7.2f, dir * 10.8f);
                }
                break;
            case MenuSymbol.Exit:
                Path(new(2,-5),new(2,-11),new(-10,-11),new(-10,11),new(2,11),new(2,5));
                Path(new(-4,0),new(11,0),new(6,-5));
                Path(new(11,0),new(6,5));
                break;
        }
    }
}
