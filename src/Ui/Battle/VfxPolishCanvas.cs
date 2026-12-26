using System;
using Godot;

namespace ShadowverseFan.Ui.Battle;

/// <summary>Actual additive light pass, separate from the opaque VFX base/UI.</summary>
internal partial class VfxPolishCanvas : Control
{
    internal Action<CanvasItem> Paint;
    public override void _Ready()
    {
        MouseFilter = MouseFilterEnum.Ignore;
        SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        Material = new CanvasItemMaterial { BlendMode = CanvasItemMaterial.BlendModeEnum.Add };
    }
    public override void _Draw()
    {
        using var managedTrace = BattleFrameTrace.MeasureManaged("polish.draw");
        Paint?.Invoke(this);
    }
}
