using System;
using System.Collections.Generic;
using Godot;

namespace ShadowverseFan.Ui.Battle;

/// <summary>
/// Bounded GPU particle renderer for 24 attacks and 12 local entries. Each active slot submits two
/// instanced batches (chromatic mist + additive light). All particles share fixed
/// meshes/seeds; time, colors, endpoints are shader uniforms, not per-particle CPU
/// updates. The old renderer remains the fallback and all full-screen entries.
/// </summary>
internal partial class GpuVfxSamples : Node2D
{
    public const int LocalSlots = 10;
    private const int DamageSlots = 6;
    private const int LightCount = 128, MistCount = 36;
    private static Shader _lightShader, _mistShader, _cinematicShader, _novelShader;
    // Keep the previously accepted 0..6 shaders byte-exact and small. The
    // expanded material never burdens original samples or damage accents.
    private static Shader _legacyLightShader, _legacyMistShader;
    private static MultiMesh _lightMesh, _mistMesh;
    private Slot _attack;
    private readonly Slot[] _locals = new Slot[LocalSlots];
    private readonly Slot[] _damage = new Slot[DamageSlots];
    internal bool IsUsable { get; private set; }
    internal int ActiveSlots { get; private set; }
    internal int MaxActiveSlots { get; private set; }

    private sealed class Slot
    {
        private readonly MultiMeshInstance2D _light, _mist, _cinematic, _novel;
        private readonly ShaderMaterial _lightMaterial, _mistMaterial, _cinematicMaterial, _novelMaterial;
        private int _kind = -1, _tier = -1;
        private bool _legacyPipeline, _novelActive;
        private Vector2 _source, _target;
        private Color _primary, _secondary;
        private float _strength;
        public bool Active { get; private set; }

        public Slot(GpuVfxSamples owner, bool cinematic = false, bool novel = false)
        {
            _mistMaterial = new ShaderMaterial { Shader = _mistShader };
            _lightMaterial = new ShaderMaterial { Shader = _lightShader };
            _mist = new MultiMeshInstance2D { Multimesh = _mistMesh, Material = _mistMaterial,
                Visible = false, ZIndex = -1 };
            _light = new MultiMeshInstance2D { Multimesh = _lightMesh, Material = _lightMaterial,
                Visible = false };
            owner.AddChild(_mist); owner.AddChild(_light);
            // Attack only: one optional instanced energy/debris layer, never allocated
            // for entry or damage slots. The existing light/mist remains authoritative.
            if (cinematic && _cinematicShader != null)
            {
                _cinematicMaterial = new ShaderMaterial { Shader = _cinematicShader };
                _cinematic = new MultiMeshInstance2D { Multimesh = _lightMesh,
                    Material = _cinematicMaterial, Visible = false };
                owner.AddChild(_cinematic);
            }
            // New distinct templates use their dedicated 128-instance shader
            // INSTEAD of the existing three layers, not in addition to them.
            if (novel && _novelShader != null)
            {
                _novelMaterial = new ShaderMaterial { Shader = _novelShader };
                _novel = new MultiMeshInstance2D { Multimesh = _lightMesh,
                    Material = _novelMaterial, Visible = false };
                owner.AddChild(_novel);
            }
        }

        private bool SelectPipeline(bool legacy)
        {
            if (_legacyPipeline == legacy) return false;
            _legacyPipeline = legacy;
            _lightMaterial.Shader = legacy ? _legacyLightShader : _lightShader;
            _mistMaterial.Shader = legacy ? _legacyMistShader : _mistShader;
            return true;
        }

        private void Uniform(string name, Variant value)
        {
            _mistMaterial.SetShaderParameter(name, value);
            _lightMaterial.SetShaderParameter(name, value);
            _cinematicMaterial?.SetShaderParameter(name, value);
            if (_novelActive) _novelMaterial?.SetShaderParameter(name,value);
        }

        public void Show(int kind, int tier, Vector2 source, Vector2 target, Color primary, Color secondary,
                         float t, float strength)
        {
            if (t <= 0f || t >= 1f || !float.IsFinite(t) || !float.IsFinite(strength) || strength <= 0 ||
                !float.IsFinite(source.X) || !float.IsFinite(source.Y) ||
                !float.IsFinite(target.X) || !float.IsFinite(target.Y))
            {
                Hide(); return;
            }
            bool wantsNovel=kind>=37;
            bool changedNovel=_novelActive!=wantsNovel;
            _novelActive=wantsNovel;
            bool reset = SelectPipeline(kind <= 6) || changedNovel || !Active;
            if (reset || _kind != kind) { _kind = kind; Uniform("kind", kind); }
            if (reset || _tier != tier) { _tier = tier; Uniform("tier", tier); }
            if (reset || _source != source) { _source = source; Uniform("source_px", source); }
            if (reset || _target != target) { _target = target; Uniform("target_px", target); }
            if (reset || _primary != primary) { _primary = primary; Uniform("primary", primary); }
            if (reset || _secondary != secondary) { _secondary = secondary; Uniform("secondary", secondary); }
            if (reset || _strength != strength) { _strength = strength; Uniform("strength", strength); }
            Uniform("phase", t);
            if (!Active || changedNovel)
            {
                Active = true;
                _light.Visible = !_novelActive; _mist.Visible = !_novelActive;
                if (_cinematic!=null) _cinematic.Visible = !_novelActive;
                if (_novel!=null) _novel.Visible = _novelActive;
            }
        }

        public void Hide()
        {
            if (!Active) return;
            Active = false; _light.Hide(); _mist.Hide(); _cinematic?.Hide(); _novel?.Hide();
        }

        // The initial zero-phase instance submits a silent, collapsed batch before
        // any real animation. One shared material/mesh pipeline can warm lazily.
        public void Prewarm(bool oldPipeline)
        {
            SelectPipeline(oldPipeline);
            Uniform("kind", oldPipeline ? 0 : 7); Uniform("tier", 0); Uniform("source_px", Vector2.Zero);
            Uniform("target_px", Vector2.Zero); Uniform("phase", 0f);
            Uniform("strength", 0f);
            _light.Show(); _mist.Show(); _cinematic?.Show();
            if (_novelMaterial!=null)
            {
                _novelMaterial.SetShaderParameter("kind",37);
                _novelMaterial.SetShaderParameter("tier",0);
                _novelMaterial.SetShaderParameter("source_px",Vector2.Zero);
                _novelMaterial.SetShaderParameter("target_px",Vector2.Zero);
                _novelMaterial.SetShaderParameter("phase",0f);
                _novelMaterial.SetShaderParameter("strength",0f);
                _novel.Show();
            }
        }
        public void EndPrewarm()
        {
            if (!Active) { _light.Hide(); _mist.Hide(); _cinematic?.Hide(); _novel?.Hide(); }
        }
    }

    public override void _Ready()
    {
        if (DisplayServer.GetName() == "headless" || Array.Exists(OS.GetCmdlineUserArgs(), a => a == "--legacy-vfx-samples")) return;
        _lightShader ??= ResourceLoader.Load<Shader>("res://src/Ui/Battle/Shaders/ArcaneVfxSamples.gdshader");
        _mistShader ??= ResourceLoader.Load<Shader>("res://src/Ui/Battle/Shaders/ArcaneVfxMist.gdshader");
        _legacyLightShader ??= ResourceLoader.Load<Shader>("res://src/Ui/Battle/Shaders/ArcaneVfxLegacyLight.gdshader");
        _legacyMistShader ??= ResourceLoader.Load<Shader>("res://src/Ui/Battle/Shaders/ArcaneVfxLegacyMist.gdshader");
        if (_lightShader == null || _mistShader == null || _legacyLightShader == null || _legacyMistShader == null)
        { GD.PushWarning("VFX shaders unavailable; legacy fallback"); return; }
        _lightMesh ??= CreateField(LightCount);
        _mistMesh ??= CreateField(MistCount);
        bool cinema = !Array.Exists(OS.GetCmdlineUserArgs(), a => a == "--legacy-attack-cinematic");
        const string cinemaPath = "res://src/Ui/Battle/Shaders/ArcaneAttackCinematic.gdshader";
        if (cinema && ResourceLoader.Exists(cinemaPath))
            _cinematicShader ??= ResourceLoader.Load<Shader>(cinemaPath);
        const string novelPath = "res://src/Ui/Battle/Shaders/ArcaneAttackNovel.gdshader";
        if (ResourceLoader.Exists(novelPath)) _novelShader ??= ResourceLoader.Load<Shader>(novelPath);
        _attack = new Slot(this, cinematic: cinema, novel: true);
        if (Array.Exists(OS.GetCmdlineUserArgs(), a => a.StartsWith("--vfx-shot=", StringComparison.Ordinal)))
            GD.Print($"[attack-cinematic] enabled={cinema && _cinematicShader != null} instances={LightCount} attackOnly=True novel={_novelShader!=null}");
        for (int i=0;i<_locals.Length;i++) _locals[i]=new Slot(this);
        for (int i=0;i<_damage.Length;i++) _damage[i]=new Slot(this);
        IsUsable = true;
        _attack.Prewarm(oldPipeline: true);
        _locals[0].Prewarm(oldPipeline: false);
        CallDeferred(nameof(FinishPrewarm));
    }

    private async void FinishPrewarm()
    {
        await ToSignal(RenderingServer.Singleton, RenderingServer.SignalName.FramePostDraw);
        if (IsInstanceValid(this) && IsInsideTree())
        {
            _attack.EndPrewarm();
            _locals[0].EndPrewarm();
        }
    }

    private static MultiMesh CreateField(int count)
    {
        var mesh = new MultiMesh
        {
            TransformFormat = MultiMesh.TransformFormatEnum.Transform2D,
            UseCustomData = true, Mesh = new QuadMesh { Size = Vector2.One },
            CustomAabb = new Aabb(new Vector3(-2048,-2048,-2), new Vector3(4096,4096,4)),
        };
        mesh.InstanceCount = count;
        for (int i=0;i<count;i++)
        {
            mesh.SetInstanceTransform2D(i, Transform2D.Identity);
            // Exact 8-bit index remains valid on GL compatibility custom-data storage.
            mesh.SetInstanceCustomData(i, new Color(i / 255f, 0f, 0f, 1f));
        }
        return mesh;
    }

    // Kinds 0..6 are the original approved samples and damage accent. The
    // extension deliberately keeps those assignments stable.
    private static int AttackKind(string template) => template switch
    {
        "throw_arrow" => 0, "beam_holy" => 1, "fall_meteor" => 2, "arc_blade" => 3,
        "throw_ice_lance" => 7, "throw_arcane_orb" => 8, "throw_rune_disc" => 9,
        "throw_fire_dart" => 10, "throw_magitek_bolt" => 11,
        "beam_flame" => 12, "beam_lightning" => 13, "beam_frost" => 14,
        "beam_void" => 15, "beam_pulse" => 16,
        "fall_cross_slash" => 17, "fall_rune_burst" => 18, "fall_light_pillar" => 19,
        "fall_ice_shatter" => 20, "fall_thunder" => 21,
        "arc_crescent" => 22, "arc_double_blades" => 23, "arc_wisp" => 24,
        "arc_comet" => 25, "arc_claw" => 26,
        "throw_gravity_shard" => 37, "beam_solar_helix" => 38,
        "fall_prism_cage" => 39, "arc_vortex_scythe" => 40,
        _ => -1,
    };

    private static int LocalKind(string template) => template switch
    {
        "local_runes" => 4, "local_ripple" => 5,
        "local_crystal" => 27, "local_embers" => 28, "local_vines" => 29,
        "local_frost" => 30, "local_clockwork" => 31, "local_shadow" => 32,
        "local_star_rift" => 33, "local_holy" => 34, "local_feathers" => 35,
        "local_ghost_gate" => 36,
        _ => -1,
    };

    private static bool SupportsAttackKind(int kind) => kind>=0 && (kind<37 || _novelShader!=null);
    internal bool HandlesAttack(string template) => IsUsable && SupportsAttackKind(AttackKind(template));
    internal bool HandlesLocal(int i, string template) => IsUsable && i >= 0 && i < LocalSlots && LocalKind(template) >= 0;

    internal void SetAttack(AttackFxProfile? profile, Vector2 source, Vector2 target, float progress)
    {
        if (!IsUsable) return;
        if (profile is not { } p || !SupportsAttackKind(AttackKind(p.Template))) { _attack.Hide(); return; }
        _attack.Show(AttackKind(p.Template), 0, source,target,p.Primary,p.Secondary,progress,p.Strength);
    }

    internal void SetLocals(IReadOnlyList<(EntryFxProfile profile, Vector2 center, float progress)> entries)
    {
        if (!IsUsable) return;
        for (int i=0;i<LocalSlots;i++)
        {
            if (i >= entries.Count) { _locals[i].Hide(); continue; }
            var e=entries[i];int kind=LocalKind(e.profile.Template);
            if (kind < 0) { _locals[i].Hide(); continue; }
            _locals[i].Show(kind,0,e.center,e.center,e.profile.Primary,e.profile.Secondary,e.progress,e.profile.Strength);
        }
    }

    private static readonly Color[] DamagePrimary =
        [new("D3A879"),new("DA4933"),new("895CE9"),new("DC8542"),new("9A5CDE")];
    private static readonly Color[] DamageSecondary =
        [new("FFF0DB"),new("FFB54D"),new("62D6F8"),new("FFF7D4"),new("FFD188")];

    // Existing five-tier damage renderer still owns the primary impact. Add one
    // bounded textured particle accent per visible target; overflow stays legacy.
    internal void SetDamage(int i, Vector2 center, int amount, float progress, bool dominant)
    {
        if (!IsUsable || i<0 || i>=DamageSlots) return;
        if (amount<=0) { _damage[i].Hide(); return; }
        int tier=AbilityDamageFxLibrary.Tier(amount);
        _damage[i].Show(6,tier,center,center,DamagePrimary[tier],DamageSecondary[tier],
            progress,dominant ? 1f : .58f);
    }

    internal void FinishDamage(int used)
    {
        if (!IsUsable) return;
        for(int i=Math.Clamp(used,0,DamageSlots);i<DamageSlots;i++) _damage[i].Hide();
        ActiveSlots=(_attack.Active?1:0);
        foreach(var slot in _locals) if(slot.Active) ActiveSlots++;
        foreach(var slot in _damage) if(slot.Active) ActiveSlots++;
        MaxActiveSlots=Math.Max(MaxActiveSlots,ActiveSlots);
    }
}
