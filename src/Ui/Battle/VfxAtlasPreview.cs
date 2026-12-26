using System;
using Godot;

namespace ShadowverseFan.Ui.Battle;

/// <summary>DevShot-only sheet of actual renderer templates, not game rules.</summary>
internal partial class VfxAtlasPreview : Control
{
    private string _page;
    private float _phase;
    private ExtendedFullscreenAtmosphere[] _extendedCells;
    private static readonly string[] Throws = ["throw_arrow","throw_ice_lance","throw_arcane_orb","throw_rune_disc","throw_fire_dart","throw_magitek_bolt"];
    private static readonly string[] Beams = ["beam_holy","beam_flame","beam_lightning","beam_frost","beam_void","beam_pulse"];
    private static readonly string[] Falls = ["fall_cross_slash","fall_rune_burst","fall_meteor","fall_light_pillar","fall_ice_shatter","fall_thunder"];
    private static readonly string[] Arcs = ["arc_blade","arc_crescent","arc_double_blades","arc_wisp","arc_comet","arc_claw"];
    private static readonly string[] LocalA = ["local_ripple","local_runes","local_crystal","local_embers","local_vines","local_frost"];
    private static readonly string[] LocalB = ["local_clockwork","local_shadow","local_star_rift","local_holy","local_feathers","local_ghost_gate"];
    private static readonly string[] Full = ["full_gate","full_rift","full_eclipse","full_cathedral","full_grimoire","full_dragon_storm"];
    private static readonly Color[] ExtendedPrimary = [new("72F1C8"),new("D49946"),new("3B94E7"),new("AE87E8"),new("8CBFFF"),new("FF8648")];
    private static readonly Color[] ExtendedSecondary = [new("F5DCA5"),new("FFE5AB"),new("B2F8FC"),new("F2D5FF"),new("FFF1C8"),new("FFE9A2")];
    private static readonly Color[] P = [new("42D9FF"),new("A87BFF"),new("FCA851"),new("85EAD7"),new("FB7196"),new("9DD8FF")];
    private static readonly Color[] Q = [new("F7DB81"),new("F1C9FF"),new("FFF3A5"),new("E7FFF2"),new("FFE1C3"),new("D5E9FF")];

    public void Setup(string mode)
    {
        var parts = mode.Split(':');
        _page = parts.Length > 1 ? parts[1] : "throw";
        _phase = parts.Length > 2 && float.TryParse(parts[2], System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out float t) ? Mathf.Clamp(t,.01f,.99f) : .52f;
        SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        MouseFilter = MouseFilterEnum.Ignore;
        if(_page=="full-b"&&!Array.Exists(OS.GetCmdlineUserArgs(),a=>a=="--legacy-fullscreen-atmosphere"))
        {
            _extendedCells=new ExtendedFullscreenAtmosphere[ExtendedFullscreenFx.Templates.Length];
            for(int i=0;i<_extendedCells.Length;i++)
            {
                var cell=new ExtendedFullscreenAtmosphere();_extendedCells[i]=cell;AddChild(cell);
            }
            Resized+=LayoutExtendedCells;LayoutExtendedCells();
        }
        QueueRedraw();
    }

    private void LayoutExtendedCells()
    {
        if(_extendedCells==null||Size.X<10||Size.Y<10)return;
        float w=(Size.X-44)/3f,h=(Size.Y-66)/2f;
        for(int i=0;i<_extendedCells.Length;i++)
        {
            var cell=_extendedCells[i];cell.Position=new Vector2(18+(i%3)*(w+12),52+(i/3)*(h+8));
            cell.Size=new Vector2(w-16,h-36);
            cell.Present(ExtendedFullscreenFx.Templates[i],ExtendedPrimary[i],ExtendedSecondary[i],_phase);
        }
        QueueRedraw();
    }

    public override void _Draw()
    {
        if (Size.X < 10 || Size.Y < 10) return;
        var ids = _page switch
        {
            "beam" => Beams, "fall" => Falls, "arc" => Arcs,
            "local-a" => LocalA, "local-b" => LocalB, "full" => Full,
            "full-b" => ExtendedFullscreenFx.Templates, _ => Throws
        };
        var font = ThemeDB.FallbackFont;
        DrawRect(new Rect2(Vector2.Zero, Size), new Color("17131F"));
        DrawString(font, new Vector2(18,30), $"VFX / {_page} / phase {_phase:F2}", HorizontalAlignment.Left, -1, 22, new Color("F2DDA6"));
        float w = (Size.X - 44) / 3f, h = (Size.Y - 66) / 2f;
        for (int i=0; i<ids.Length; i++)
        {
            var pos = new Vector2(10+(i%3)*(w+12),44+(i/3)*(h+8));
            var rect = new Rect2(pos,new Vector2(w,h));
            DrawRect(rect,new Color("27243A"));
            DrawRect(rect,new Color("9A7648"),false,1);
            if (_page=="full" || _page=="full-b")
            {
                Vector2 inset = new(8,8);
                Vector2 area = rect.Size - new Vector2(16,36);
                Vector2 scale = area / new Vector2(1280,720);
                DrawSetTransform(pos+inset,0,scale);
                float cover = Mathf.SmoothStep(0f,.18f,_phase)*(1f-Mathf.SmoothStep(.72f,1f,_phase));
                var primary=_page=="full-b"?ExtendedPrimary[i]:P[i];
                var secondary=_page=="full-b"?ExtendedSecondary[i]:Q[i];
                DrawRect(new Rect2(Vector2.Zero,new Vector2(1280,720)),new Color(primary.Darkened(.94f),cover));
                bool field=_page=="full-b"&&_extendedCells!=null&&_extendedCells[i].FieldReady&&_extendedCells[i].Visible;
                if(!field&&!ExtendedFullscreenFx.Draw(this,ids[i],new Vector2(1280,720),primary,secondary,_phase))
                    EntryFxLibrary.DrawFull(this,ids[i],new Vector2(1280,720),primary,secondary,_phase);
                DrawSetTransform(Vector2.Zero,0,Vector2.One);
            }
            else if (_page.StartsWith("local",StringComparison.Ordinal))
            {
                var c=rect.GetCenter()-new Vector2(0,12);
                DrawArc(c,28,0,Mathf.Tau,24,new Color("897BA5"),1,true);
                EntryFxLibrary.DrawLocal(this,ids[i],c,P[i],Q[i],_phase,.72f);
            }
            else
            {
                var a=rect.Position+new Vector2(48,h*.72f);
                var b=rect.Position+new Vector2(w-48,h*.28f);
                DrawArc(a,17,0,Mathf.Tau,24,new Color("897BA5"),1,true);
                DrawArc(b,17,0,Mathf.Tau,24,new Color("897BA5"),1,true);
                AttackFxLibrary.Draw(this,ids[i],a,b,P[i],Q[i],_phase,.85f);
            }
            DrawString(font,pos+new Vector2(8,h-8),ids[i],HorizontalAlignment.Left,-1,15,new Color("F5E9D1"));
        }
    }
}
