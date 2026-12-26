using Godot;
using ShadowverseFan.Ui.Theme;

namespace ShadowverseFan.Ui.Widgets;

/// <summary>牌组、工坊和联机页面共用的石庭底图。压暗纹理以衬托卡面和文字。</summary>
public partial class AstralBackgroundCanvas : Control
{
    public override void _Ready()
    {
        SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        MouseFilter = MouseFilterEnum.Ignore;
        TextureFilter = TextureFilterEnum.LinearWithMipmaps;
        Resized += QueueRedraw;
    }

    public override void _Draw()
    {
        if (Size.X <= 0 || Size.Y <= 0) return;
        SunCourt.Cover(this, SunCourt.Court, Vector2.One * .5f);
        SunCourt.Fade(this, new Rect2(Vector2.Zero, Size), new Color("2E1312C9"), new Color("1D110DFC"));
        DrawLine(new(0, 3), new(Size.X, 3), SunCourt.Gold, 1);
    }
}
