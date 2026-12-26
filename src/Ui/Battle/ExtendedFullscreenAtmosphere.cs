using System;
using Godot;

namespace ShadowverseFan.Ui.Battle;

/// <summary>
/// A presentation-only depth field for the opt-in procedural fullscreens.
/// One bounded canvas fragment material below the existing silhouettes.
/// No screen texture, render target, ray marching, particle nodes, clock,
/// external shader resource or asset dependency. Caller owns timeline/reveal.
/// </summary>
internal partial class ExtendedFullscreenAtmosphere : Control
{
    // Shared shader resource; color/progress uniforms remain private to each
    // helper. The six atlas cells can therefore preview independent palettes.
    private static Shader _sharedShader;
    private static bool _shaderChecked,_warmScheduled;
    private ShaderMaterial _fieldMaterial;
    private ColorRect _field;
    private VfxPolishCanvas _silhouette;
    private string _template;
    private int _theme=-1;
    private Color _primary,_secondary;
    private float _phase,_strength=1f;
    private bool _hasProfile;
    private static bool Diagnostic=>Array.Exists(OS.GetCmdlineUserArgs(),x=>x.StartsWith("--vfx-shot=",StringComparison.Ordinal)||x=="--vfx-perf");

    internal static bool Supports(string id)=>ThemeId(id)>=0;
    private static int ThemeId(string id)=>id switch
    {
        "full_aurora"=>0,
        "full_sigil_forge"=>1,
        "full_tidal_maelstrom"=>2,
        "full_crystal_bloom"=>3,
        "full_sword_ascension"=>4,
        "full_phoenix"=>5,
        _=>-1,
    };

    public override void _Ready()
    {
        // Do not set our own anchors: the battle caller may fill its parent,
        // while the atlas caller positions six preview rectangles manually.
        MouseFilter=MouseFilterEnum.Ignore;
        ClipContents=true;
        if(!PrepareShader())
        {
            // Caller can continue through the original cover/silhouette path.
            Hide();
            return;
        }
        _fieldMaterial=new ShaderMaterial{Shader=_sharedShader};
        _field=new ColorRect{
            Color=Colors.White,
            Material=_fieldMaterial,
            MouseFilter=MouseFilterEnum.Ignore,
        };
        AddChild(_field);
        _field.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        _silhouette=new VfxPolishCanvas{Paint=canvas=>
        {
            if(_hasProfile)
                ExtendedFullscreenFx.Draw(canvas,_template,Size,_primary,_secondary,_phase,_strength,includeSimpleAtmosphere:false);
        }};
        AddChild(_silhouette);
        _silhouette.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        // The shared VfxPolishCanvas normally uses additive blending. These
        // actual filled silhouettes must retain their original normal mixture.
        _silhouette.Material=null;
        _silhouette.UseParentMaterial=false;
        Resized+=OnResize;
        OnResize();
        if(_hasProfile) PushProfile();
        else Hide();
    }

    // Godot's uniform reflection confirms the parser recognized expected
    // parameters. It does NOT prove a particular GPU driver has compiled the
    // backend program. Headless/the parser failure always uses old geometry.
    private static bool PrepareShader()
    {
        if(_shaderChecked)return _sharedShader!=null;
        _shaderChecked=true;
        if(DisplayServer.GetName()=="headless")return false;
        try
        {
            var shader=new Shader{Code=FieldShader};
            if(shader.GetShaderUniformList(false).Count<6)
            {
                shader.Dispose();
                GD.PushWarning("Extended fullscreen atmosphere shader uniforms unavailable; using base geometry.");
                return false;
            }
            _sharedShader=shader;
            if(Diagnostic)GD.Print("[full-atmosphere] shader parser ready (6 uniforms); backend compile unverified");
            return true;
        }
        catch(Exception ex)
        {
            GD.PushWarning("Extended fullscreen atmosphere shader unavailable: "+ex.GetType().Name);
            return false;
        }
    }

    // Optional battle-boot prewarm on a VISIBLE root, not the normally hidden
    // fullscreen layer. A 1px quad with phase=0 outputs alpha 0; no user-visible
    // change and no full-screen work. FramePostDraw ensures it is submitted for
    // one rendered frame. The driver may still defer compilation, so this is a
    // best-effort warmup, not a guarantee; benchmark the first real movie.
    internal static async void WarmupOnce(Control host)
    {
        if(_warmScheduled||host==null||!IsInstanceValid(host)||!host.IsVisibleInTree()||!PrepareShader())return;
        _warmScheduled=true;
        var quad=new ColorRect{
            Material=new ShaderMaterial{Shader=_sharedShader},
            Color=Colors.White,
            MouseFilter=MouseFilterEnum.Ignore,
            Position=Vector2.Zero,
            Size=Vector2.One,
        };
        try
        {
            host.AddChild(quad);
            quad.Size=Vector2.One;
            await host.ToSignal(RenderingServer.Singleton,RenderingServer.SignalName.FramePostDraw);
            if(Diagnostic)GD.Print("[full-atmosphere] 1px transparent warmup frame submitted");
        }
        catch(Exception ex){GD.PushWarning("Extended fullscreen warmup not completed: "+ex.GetType().Name);}
        finally
        {
            if(IsInstanceValid(quad))quad.QueueFree();
        }
    }
    internal bool FieldReady=>_fieldMaterial!=null;

    // True means this is an explicitly supported procedural theme AND the
    // shader has passed its construction/parser gate.
    // Unsupported IDs hide immediately (never cover legacy movies).
    internal bool Present(EntryFxProfile profile,float progress)
        =>Present(profile.Template,profile.Primary,profile.Secondary,progress,profile.Strength);
    internal bool Present(string template,Color primary,Color secondary,float progress,float strength=1f)
    {
        int theme=ThemeId(template);
        if(theme<0||!FieldReady||!float.IsFinite(progress)||!float.IsFinite(strength))
        {
            Clear();
            return false;
        }
        float phase=Mathf.Clamp(progress,0f,1f);
        float s=Mathf.Clamp(strength,0f,1.35f);
        bool opened=!_hasProfile||_theme!=theme;
        bool profileChanged=opened||_primary!=primary||_secondary!=secondary||_strength!=s;
        bool phaseChanged=!_hasProfile||_phase!=phase;
        if(opened&&Diagnostic)GD.Print($"[full-atmosphere] active theme={template} phase={phase:F3}");
        _hasProfile=true;_template=template;_theme=theme;_primary=primary;_secondary=secondary;_phase=phase;_strength=s;
        if(!Visible)Show();
        if(_fieldMaterial!=null)
        {
            if(profileChanged)PushProfile();
            else if(phaseChanged)_fieldMaterial.SetShaderParameter("phase",_phase);
        }
        if(profileChanged||phaseChanged)_silhouette?.QueueRedraw();
        return true;
    }
    private void PushProfile()
    {
        _fieldMaterial.SetShaderParameter("theme_id",_theme);
        _fieldMaterial.SetShaderParameter("primary",_primary);
        _fieldMaterial.SetShaderParameter("secondary",_secondary);
        _fieldMaterial.SetShaderParameter("energy",_strength);
        _fieldMaterial.SetShaderParameter("phase",_phase);
        _silhouette?.QueueRedraw();
    }
    private void OnResize()
    {
        if(_fieldMaterial!=null)
            _fieldMaterial.SetShaderParameter("resolution",new Vector2(Mathf.Max(1f,Size.X),Mathf.Max(1f,Size.Y)));
        _silhouette?.QueueRedraw();
    }
    internal void Clear()
    {
        if(_hasProfile&&Diagnostic)GD.Print($"[full-atmosphere] clear theme={_template}");
        _hasProfile=false;_template=null;_theme=-1;_phase=0f;
        // Hidden nodes issue no field draw or animation work. Keep material and
        // uniform store allocated for the next cinematic to avoid churn.
        Hide();
        _silhouette?.QueueRedraw();
    }

    // Analytic depth, not literal volumetric lighting. Three small value-noise
    // fields and two sparse particle grids (no loops/texture sampling).
    // Uniform theme branching avoids evaluating six atmospheric patterns at once.
    // The field is composited once; peak color intentionally stays below white.
    private const string FieldShader = """
shader_type canvas_item;
render_mode unshaded, blend_mix;

uniform int theme_id = 0;
uniform vec4 primary : source_color = vec4(0.35, 0.95, 0.78, 1.0);
uniform vec4 secondary : source_color = vec4(0.95, 0.83, 0.55, 1.0);
uniform float phase : hint_range(0.0, 1.0) = 0.0;
uniform float energy : hint_range(0.0, 1.35) = 1.0;
uniform vec2 resolution = vec2(1280.0, 720.0);

float h21(vec2 p) {
    vec3 q = fract(vec3(p.xyx) * 0.1031);
    q += dot(q, q.yzx + 33.33);
    return fract((q.x + q.y) * q.z);
}
float value_noise(vec2 p) {
    vec2 i = floor(p);
    vec2 f = fract(p);
    vec2 s = f*f*(3.0-2.0*f);
    return mix(mix(h21(i), h21(i+vec2(1.0,0.0)), s.x),
               mix(h21(i+vec2(0.0,1.0)), h21(i+vec2(1.0,1.0)), s.x), s.y);
}
float bell(float x, float width) {
    return 1.0-smoothstep(0.0,width,abs(x));
}
float soft_dot(vec2 p,float r) {
    return 1.0-smoothstep(r*r*0.14,r*r,dot(p,p));
}
// One randomized, softly edged dot in an eligible continuous cell. The fine
// grid is slow distant depth; the coarse grid slides at a distinct rate.
// Sparse dot/glint eligibility is static, and brightness breathes smoothly.
vec2 grains(vec2 uv,vec2 drift,float scale,float stretch,float seed,float gate,float t) {
    vec2 cell = (uv+drift)*scale;
    vec2 id = floor(cell);
    vec2 f = fract(cell);
    float n = h21(id+vec2(seed,seed*0.31));
    float m = h21(id+vec2(seed*0.77+8.7,41.1));
    vec2 center = vec2(0.22+0.56*n,0.22+0.56*m);
    vec2 d = f-center;
    vec2 sd=vec2(d.x,d.y*stretch);
    float r = mix(0.018,0.061,m);
    float soft = soft_dot(sd,r);
    // Thin, short diffraction sparkle, only in a rare and bright cell.
    float cross = max(
        bell(sd.x,r*0.28)*bell(sd.y,r*2.65),
        bell(sd.y,r*0.23)*bell(sd.x,r*2.10));
    float eligible = smoothstep(gate,gate+0.035,n);
    float breathe=0.65+0.35*sin(6.2831853*(n+t*0.67));
    float faint = eligible*max(soft,cross*smoothstep(0.975,0.995,m)*0.62)*breathe;
    return vec2(faint, n);
}
void fragment() {
    float t=clamp(phase,0.0,1.0);
    float amp=clamp(energy,0.0,1.35);
    float aspect=clamp(resolution.x/max(1.0,resolution.y),0.65,3.0);
    vec2 p=(UV-vec2(0.5))*vec2(aspect,1.0);
    float r2=dot(p,p);
    float distance_fade=1.0-smoothstep(0.025,0.64,r2);
    float edge_fade=1.0-smoothstep(0.18,1.20,r2);

    // Cinematic cover opens with the existing reveal and retracts smoothly.
    float cover=smoothstep(0.0,0.18,t)*(1.0-smoothstep(0.74,1.0,t));
    float open=smoothstep(0.0,0.41,t);
    float beat=smoothstep(0.27,0.45,t)*(1.0-smoothstep(0.46,0.78,t));
    float retreat=smoothstep(0.46,0.96,t);
    vec3 ca=mix(primary.rgb,vec3(0.23),0.09);
    vec3 cb=mix(secondary.rgb,vec3(0.26),0.09);

    vec2 drift=vec2(0.025*t,-0.055*t);
    if (theme_id==0) drift=vec2(-0.055*t,0.026*t);
    else if (theme_id==1) drift=vec2(0.013*t,0.11*t);
    else if (theme_id==2) drift=vec2(-0.081*t,0.042*t);
    else if (theme_id==3) drift=vec2(0.027*t,-0.022*t);
    else if (theme_id==4) drift=vec2(0.0,0.145*t);
    else if (theme_id==5) drift=vec2(0.035*t,0.17*t);
    float n0=value_noise(p*3.1+drift*3.0+vec2(4.3,5.2));
    float n1=value_noise(p*6.7-drift*4.0+vec2(n0*0.43,7.4));
    float n2=value_noise(p*13.0+drift*7.0+vec2(3.8,n1*0.35));
    float fog=clamp(0.50*n0+0.32*n1+0.18*n2,0.0,1.0);
    float wisp=smoothstep(0.27,0.83,fog);
    vec3 picture=mix(vec3(0.013,0.017,0.032),ca*0.075,0.55);
    picture+=ca*(0.074*wisp+0.073*distance_fade)*edge_fade;
    picture+=cb*(0.040*(1.0-n0)*distance_fade);
    vec2 far_drift=drift*0.42;
    vec2 near_drift=drift*1.10;
    vec2 uv_world=vec2(UV.x*aspect,UV.y);
    float particle_stretch=1.0;
    float particle_energy=1.0;
    float glow=0.0;

    if (theme_id==0) {
        // Aurora drapery: soft folded ribbons at different depths rather than
        // a grid of hard outlines. Slow sideways parallax, bright lower edge.
        float wave=0.17*sin(p.x*4.9+1.4*t)+0.08*sin(p.x*9.6-1.3*t)+0.085*(n1-0.5);
        float curtain_a=bell(p.y+0.18-wave,0.23);
        float curtain_b=bell(p.y-0.04+0.55*wave,0.19);
        float ribs=0.45+0.55*n2;
        picture+=ca*curtain_a*(0.15+0.12*ribs+0.06*beat);
        picture+=cb*curtain_b*(0.055+0.10*wisp);
        float rim=bell(p.y+0.18-wave+0.09,0.030);
        picture+=ca*rim*(0.10+0.06*open);
        glow=0.09*bell(p.y+0.13,0.31)*distance_fade;
        particle_stretch=0.86;
        near_drift+=vec2(-0.035*t,0.012*t);
    } else if (theme_id==1) {
        // Forge: deep smoke at the shoulders, warm furnace bloom from below.
        float vertical=clamp((p.y+0.52),0.0,1.0);
        float furnace=(0.25+0.75*wisp)*vertical*distance_fade;
        float shaft=bell(p.x+0.10*(n0-0.5),0.46)*vertical;
        picture+=ca*furnace*(0.18+0.11*beat);
        picture+=cb*shaft*(0.07+0.04*open)*(0.42+0.58*n1);
        glow=distance_fade*(0.065+0.055*beat);
        particle_stretch=0.46;
        particle_energy=1.15;
        near_drift+=vec2(0.021*t,0.060*t);
    } else if (theme_id==2) {
        // Underwater caustic lace. Broad refracted light, suspended blue haze
        // and curved flow avoid a literal ring field beneath the existing tide.
        vec2 q=p*vec2(0.86,1.35);
        float wa=sin(q.x*16.0+q.y*11.0+n0*3.8-t*2.4);
        float wb=sin(q.x*9.0-q.y*14.0+n1*4.7+t*2.1);
        float caustic=smoothstep(0.70,1.32,wa+wb)*0.82;
        float depth=0.55+0.45*smoothstep(-0.42,0.35,p.y);
        picture+=ca*depth*(0.16*wisp+0.06);
        picture+=cb*caustic*(0.055+0.035*beat)*depth;
        glow=0.10*distance_fade*(0.6+0.4*n0);
        particle_stretch=1.05;
        particle_energy=0.88;
        near_drift+=vec2(-0.035*t,0.017*t);
    } else if (theme_id==3) {
        // Crystal: subtle broad spectral facets drifting through a violet
        // nebula, with genuinely sparse diffraction glints rather than grids.
        float facet_a=bell(p.x*0.83-p.y*0.73+0.08+n0*0.12,0.31);
        float facet_b=bell(p.x*0.61+p.y*0.88-0.14-n0*0.11,0.26);
        float spectral=smoothstep(0.15,0.83,n1);
        picture+=ca*facet_a*(0.08+0.12*spectral);
        picture+=cb*facet_b*(0.045+0.10*wisp);
        glow=distance_fade*(0.085+0.065*beat);
        particle_energy=1.20;
        particle_stretch=0.92;
        near_drift+=vec2(0.031*t,-0.031*t);
    } else if (theme_id==4) {
        // Wind-swept blades: high moonlit cloud layers, broad moving shafts
        // rather than static lines; the actual sword silhouettes remain crisp.
        float stripe=bell(p.x+0.09*sin(t*1.7),0.25);
        float skew=bell(p.x*0.65-p.y*0.28-0.20+n0*0.07,0.29);
        float upward=0.68+0.32*smoothstep(-0.22,0.45,p.y);
        picture+=ca*(0.095*skew+0.07*stripe)*upward*(0.42+0.58*wisp);
        picture+=cb*stripe*(0.055+0.06*beat)*upward;
        glow=0.085*distance_fade;
        particle_energy=1.04;
        particle_stretch=0.47;
        near_drift+=vec2(0.018*t,0.070*retreat);
    } else {
        // Phoenix: warm spreading wings of flame colored cloud; widening
        // curved light banks and faster rising cinders distinguish the forge.
        float wing_y=p.y+0.11+abs(p.x)*(0.30+0.14*open)-0.08*(n1-0.5);
        float wing=bell(wing_y,0.24)*smoothstep(0.04,0.38,abs(p.x));
        float ember_shroud=0.46+0.54*smoothstep(0.26,0.82,fog);
        picture+=ca*(0.15*wing+0.066*distance_fade)*ember_shroud;
        picture+=cb*wing*(0.044+0.075*beat)*(0.42+0.58*n1);
        glow=distance_fade*(0.065+0.067*beat);
        particle_energy=1.27;
        particle_stretch=0.42;
        near_drift+=vec2(p.x*0.065*retreat,0.073*t);
    }

    // Distant pinpricks and closer floating sparks. Independent depth rates,
    // smooth deterministic breathe, fixed cell budgets. No particle system.
    vec2 far_s=grains(uv_world,far_drift,31.0,0.92,23.7+float(theme_id)*4.1,0.78,t);
    vec2 near_s=grains(uv_world,near_drift,15.0,particle_stretch,74.5+float(theme_id)*3.8,0.83,t);
    vec3 far_col=mix(ca,cb,0.38+0.42*far_s.y);
    vec3 near_col=mix(cb,ca,0.22+0.42*near_s.y);
    picture+=far_col*far_s.x*0.20*particle_energy;
    picture+=near_col*near_s.x*(0.34+0.10*beat)*particle_energy;
    picture+=mix(ca,cb,0.42)*glow*(0.6+0.4*amp);
    // Low-key vignette and very subtle stationary dither prevent flat bands.
    // Keep peak below white, even if both customizable colors are white.
    picture*=0.65+0.35*edge_fade;
    picture+=vec3((h21(floor(UV*resolution))-0.5)*0.007);
    picture=clamp(picture,vec3(0.008),vec3(0.85));
    COLOR=vec4(picture,cover*(0.92+0.07*min(1.0,amp)));
}
""";
}
