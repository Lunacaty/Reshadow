using Godot;

namespace ShadowverseFan.Ui.Battle;

/// <summary>Non-combat damage presentation only. All geometry is in canvas-local pixels.
/// Tier and lifetime are based on actual damage; no state reads, nodes, clocks or random stream.
/// A simultaneous batch can designate one dominant wave; other targets stay local.</summary>
internal static class AbilityDamageFxLibrary
{
    private const float Tau = Mathf.Tau;
    private readonly record struct Ink(Color Shadow, Color Aura, Color Rim, Color Core);
    private static readonly Ink[] Palettes =
    [
        new(new("644A7C"),new("D3A879"),new("F4CDA0"),new("FFF0DB")),
        new(new("6D213F"),new("DA4933"),new("FFB54D"),new("FFE6AD")),
        new(new("30266E"),new("895CE9"),new("62D6F8"),new("F5EEFF")),
        new(new("804134"),new("DC8542"),new("F5D580"),new("FFF7D4")),
        new(new("452D75"),new("9A5CDE"),new("FFD188"),new("FFF9EA"))
    ];

    internal static int Tier(int damage) => damage < 5 ? 0 : damage < 10 ? 1 : damage < 15 ? 2 : damage < 20 ? 3 : 4;

    internal static float Duration(int damage) => damage <= 0 ? .30f : Tier(damage) switch
    {
        0 => .44f, 1 => .65f, 2 => .85f, 3 => 1.04f, _ => 1.26f
    };

    private static float C(float x) => Mathf.Clamp(x,0f,1f);
    private static float S(float a,float b,float t) { float x=C((t-a)/(b-a)); return x*x*(3-2*x); }
    private static float F(float t,float a,float b,float c) => S(a,b,t)*(1-S(b,c,t));
    private static Vector2 V(float a,float r=1) => new(Mathf.Cos(a)*r,Mathf.Sin(a)*r);
    private static Vector2 N(Vector2 a) => new(-a.Y,a.X);
    private static Color A(Color c,float alpha) => new(c.R,c.G,c.B,C(c.A*alpha));
    private static float Hash(int i,int j)
    {
        // Deliberately independent of frame rate, position rounding and runtime RNG state.
        uint x=unchecked((uint)i*747796405u+(uint)j*2891336453u+277803737u);
        x=unchecked((x^ (x>>16))*2246822519u);
        x=unchecked((x^(x>>13))*3266489917u);
        return ((x^(x>>16))&0x00ffffffu)/16777215f;
    }

    internal static void Draw(CanvasItem canvas, Vector2 center, int damage, float progress, bool dominantWave = true)
    {
        if(canvas==null || !float.IsFinite(progress) || !float.IsFinite(center.X) || !float.IsFinite(center.Y)
            || progress<=0 || progress>=1) return;
        float t=C(progress);
        if(damage<=0) { Quiet(canvas,center,t); return; }

        int tier=Tier(damage);
        float z=dominantWave ? 1f : .58f;
        // Local secondaries remain legible, without repeating a large screen wave.
        float alpha=dominantWave ? 1f : .72f;
        Ink ink=Palettes[tier];
        switch(tier)
        {
            case 0: Glint(canvas,center,t,z,alpha,ink); break;
            case 1: Ember(canvas,center,t,z,alpha,ink); break;
            case 2: Fracture(canvas,center,t,z,alpha,ink); break;
            case 3: Sigil(canvas,center,t,z,alpha,ink); break;
            default: Cataclysm(canvas,center,t,z,alpha,ink,dominantWave); break;
        }
    }

    private static void Stroke(CanvasItem c,Vector2 p,Vector2 q,Color col,float width,float alpha)
    {
        if(alpha<=.002f || width<.1f || p.DistanceSquaredTo(q)<.04f) return;
        c.DrawLine(p,q,A(col,alpha),width,true);
    }

    private static void GlowStroke(CanvasItem c,Vector2 p,Vector2 q,Ink ink,float width,float alpha)
    {
        Stroke(c,p,q,ink.Aura,width*4.4f,alpha*.10f);
        Stroke(c,p,q,ink.Rim,width*2.1f,alpha*.24f);
        Stroke(c,p,q,ink.Core,width,alpha*.88f);
    }

    // Layered fog rather than a flat translucent line or filled screen. Six bounded,
    // concentric discs with distributed opacity give a feathered, additive-like ramp
    // while leaving the underlying illustration visible between bright streaks.
    private static void Bloom(CanvasItem c,Vector2 p,float radius,Ink ink,float power)
    {
        if(radius<1 || power<=.003f)return;
        for(int i=6;i>=1;i--)
        {
            float x=i/6f;
            Color col=ink.Rim.Lerp(ink.Aura,x*x);
            c.DrawCircle(p,radius*x,A(col,power*(1.12f-x)*.12f),true,-1,true);
        }
        c.DrawCircle(p,radius*.095f,A(ink.Core,power*.28f),true,-1,true);
    }

    private static void Ring(CanvasItem c,Vector2 p,float r,Ink ink,float width,float alpha,
        float offset=0,float sweep=Tau,bool soft=true)
    {
        if(r<1||alpha<=.004f||sweep<.01f)return;
        int count=Mathf.Clamp(Mathf.CeilToInt(r*sweep/14f),12,56);
        if(soft)c.DrawArc(p,r,offset,offset+sweep,count,A(ink.Aura,alpha*.13f),width*3.6f,true);
        c.DrawArc(p,r,offset,offset+sweep,count,A(ink.Rim,alpha*.68f),width*1.4f,true);
        c.DrawArc(p,r,offset,offset+sweep,count,A(ink.Core,alpha*.58f),Mathf.Max(.8f,width*.62f),true);
    }

    private static void Crystal(CanvasItem c,Vector2 p,Vector2 axis,float length,float broad,Ink ink,float alpha)
    {
        if(length<.6f||alpha<=.005f)return;
        Vector2 side=N(axis);
        Vector2[] exterior=[p+axis*length,p+side*broad,p-axis*length*.6f,p-side*broad];
        c.DrawPolygon(exterior,[A(ink.Core,alpha),A(ink.Rim,alpha*.7f),
            A(ink.Shadow,alpha*.55f),A(ink.Aura,alpha*.72f)]);
        Stroke(c,exterior[0],exterior[2],ink.Core,.85f,alpha*.78f);
    }

    private static void Star(CanvasItem c,Vector2 p,float radius,float alpha,Ink ink,float angle,int arms=4)
    {
        if(radius<1||alpha<=.005f)return;
        Vector2[] a=new Vector2[arms*2];
        Color[] colors=new Color[a.Length];
        for(int i=0;i<a.Length;i++)
        {
            bool tip=i%2==0;
            a[i]=p+V(angle+i*Tau/a.Length,radius*(tip ? (i%4==0?1f:.64f):.14f));
            colors[i]=A(tip?ink.Rim:ink.Core,(tip?.52f:.93f)*alpha);
        }
        c.DrawPolygon(a,colors);
    }

    // Flecks use an integer hash for variation and analytic ballistic paths.
    // The count is fixed by tier, not damage magnitude; no uncontrolled high-number loop.
    private static void Dust(CanvasItem c,Vector2 p,float t,float radius,int count,Ink ink,float alpha,bool shards=false)
    {
        float u=S(.13f,.85f,t), fade=S(.08f,.22f,t)*(1-S(.48f,1f,t))*alpha;
        if(fade<=.004f)return;
        for(int i=0;i<count;i++)
        {
            float angle=i*Tau/count+Hash(i,count)*.48f;
            float distance=(.23f+.77f*Hash(i+13,count))*radius;
            Vector2 axis=V(angle), at=p+axis*(distance*u)+Vector2.Down*(19*u*u);
            float pulse=.6f+.4f*Mathf.Sin(Hash(i,7)*Tau+t*16);
            float size=(1.1f+2.8f*Hash(i,11))*(1-.65f*u);
            if(shards && i%3==0)
                Crystal(c,at,axis.Rotated(u*1.4f),(3+7*Hash(i,2))*(1-.65f*u),size*.64f,ink,fade*pulse);
            else
            {
                c.DrawCircle(at,size*2.3f,A(ink.Aura,fade*pulse*.13f),true,-1,true);
                c.DrawCircle(at,Mathf.Max(.8f,size),A(ink.Core,fade*pulse*.84f),true,-1,true);
                if(i%4==0) Stroke(c,at-axis*(4+4*Hash(i,3)),at,ink.Rim,size*.8f,fade*.65f);
            }
        }
    }

    // Painterly taper rendered as a gradient strip; an intentionally irregular contour
    // and two moving filigree ridges avoid the look of uniform, straight laser spokes.
    private static void Wisp(CanvasItem c,Vector2 p,float angle,float radius,float width,float curl,
        float t,Ink ink,float alpha,int id)
    {
        if(alpha<=.004f||radius<3)return;
        const int Seg=9;
        Vector2[] points=new Vector2[2*Seg+2];
        Color[] shades=new Color[2*Seg+2];
        float f=Hash(id,19)*Tau;
        for(int i=0;i<=Seg;i++)
        {
            float u=i/(float)Seg;
            float a=angle+curl*u*u+.055f*Mathf.Sin(9*u+f+t*10);
            Vector2 v=V(a);
            Vector2 q=p+v*(radius*u);
            float w=width*Mathf.Sin(Mathf.Pi*u)*(.83f+.17f*Mathf.Sin(13*u+t*9+f));
            points[i]=q+N(v)*w;
            points[points.Length-1-i]=q-N(v)*w;
            float fader=Mathf.Sin(Mathf.Pi*u);
            shades[i]=A(ink.Rim,alpha*fader*.44f);
            shades[points.Length-1-i]=A(ink.Aura,alpha*fader*.12f);
            // Avoid coincident end-points in triangulation at the tapered ends.
            if(i==0||i==Seg)
            {
                points[i]+=N(v)*.3f;
                points[points.Length-1-i]-=N(v)*.3f;
            }
        }
        c.DrawPolygon(points,shades);
        Vector2 q0=p+V(angle+curl*.12f)*radius*.28f;
        Vector2 q1=p+V(angle+curl*.50f)*radius*.70f;
        Vector2 q2=p+V(angle+curl)*radius;
        Stroke(c,q0,q1,ink.Rim,width*.17f,alpha*.5f);
        Stroke(c,q1,q2,ink.Core,width*.10f,alpha*.34f);
    }

    private static void Seal(CanvasItem c,Vector2 p,float r,float angle,int sides,Ink ink,float fade,bool elaborate)
    {
        Ring(c,p,r,ink,1.45f,fade,angle,Tau);
        Ring(c,p,r*.82f,ink,1.05f,fade*.75f,-angle,Tau);
        for(int i=0;i<sides;i++)
        {
            float a=angle+i*Tau/sides,b=angle+(i+1)*Tau/sides;
            Vector2 x=p+V(a,r*.81f),y=p+V(b,r*.81f);
            Stroke(c,x,y,ink.Rim,1.4f,fade*.75f);
            Stroke(c,p+V(a,r*.9f),p+V(a,r*1.1f),ink.Core,1.7f,fade*.82f);
            if(elaborate)
            {
                float o=angle+(i+.5f)*Tau/sides;
                Crystal(c,p+V(o,r*.91f),V(o),4.6f,1.8f,ink,fade*.85f);
                Stroke(c,p+V(o-.035f,r*.95f),p+V(o+.035f,r*.95f),ink.Rim,1.1f,fade*.7f);
            }
        }
    }

    private static void Quiet(CanvasItem c,Vector2 p,float t)
    {
        Ink ink=Palettes[0];
        float a=F(t,0,.18f,1f);
        Ring(c,p,7+18*S(0,1,t),ink,.9f,a*.43f,0,Tau,false);
        Bloom(c,p,13+8*t,ink,a*.16f);
    }

    private static void Glint(CanvasItem c,Vector2 p,float t,float z,float alpha,Ink ink)
    {
        float h=F(t,0,.17f,.48f)*alpha, e=F(t,.07f,.26f,1f)*alpha;
        Bloom(c,p,(18+26*S(.02f,.48f,t))*z,ink,h*.85f);
        Star(c,p,(7+11*h)*z,h,ink,.27f);
        Ring(c,p,(8+32*S(.05f,.85f,t))*z,ink,1.5f*z,e*.78f);
        Dust(c,p,t,42*z,7,ink,alpha);
    }

    private static void Ember(CanvasItem c,Vector2 p,float t,float z,float alpha,Ink ink)
    {
        float h=F(t,0,.18f,.55f)*alpha, e=F(t,.06f,.3f,.98f)*alpha;
        float r=(18+48*S(0,.7f,t))*z;
        Bloom(c,p,r,ink,h*1.12f);
        Star(c,p,(24+12*h)*z,h*.88f,ink,.35f);
        for(int i=0;i<5;i++)
            Wisp(c,p,i*Tau/5+.25f,r*(.68f+.23f*Hash(i,6)),8*z,.37f+Hash(i,4)*.34f,t,ink,e*.7f,i);
        Ring(c,p,r*.78f,ink,2.4f*z,e*.75f,t*1.6f,Mathf.Pi*1.78f);
        Dust(c,p,t,74*z,15,ink,alpha);
    }

    private static void Fracture(CanvasItem c,Vector2 p,float t,float z,float alpha,Ink ink)
    {
        float h=F(t,0,.18f,.51f)*alpha, e=F(t,.05f,.30f,.96f)*alpha;
        float r=(26+62*S(0,.7f,t))*z;
        Bloom(c,p,r*.93f,ink,h*.98f);
        Star(c,p,(36+14*h)*z,h*.91f,ink,-.22f,6);
        Seal(c,p,r*.66f,-t*1.1f,6,ink,e*.65f,false);
        for(int i=0;i<7;i++)
        {
            float ang=i*Tau/7+.15f+Hash(i,7)*.28f;
            float step=(.45f+.55f*Hash(i,2))*r;
            Vector2 v=V(ang), start=p+v*(step*.35f), mid=start+v*step*.25f+N(v)*5*z;
            GlowStroke(c,start,mid,ink,1.4f*z,e*.61f);
            GlowStroke(c,mid,p+v*step,ink,1.5f*z,e*.58f);
            Crystal(c,p+v*step,v,(8+7*Hash(i,9))*z,3.5f*z,ink,e*.83f);
        }
        Dust(c,p,t,100*z,22,ink,alpha,true);
    }

    private static void Sigil(CanvasItem c,Vector2 p,float t,float z,float alpha,Ink ink)
    {
        float h=F(t,0,.18f,.51f)*alpha, e=F(t,.06f,.27f,.97f)*alpha;
        float r=(44+76*S(0,.72f,t))*z;
        Bloom(c,p,r*.91f,ink,h*1.22f);
        Star(c,p,(46+20*h)*z,h*.83f,ink,.12f,8);
        Seal(c,p,r*.67f,t*1.3f,8,ink,e*.76f,true);
        Ring(c,p,r*.91f,ink,2.1f*z,e*.72f,-t*2.2f,Tau*.84f);
        for(int i=0;i<8;i++)
        {
            float angle=i*Tau/8+.33f;
            Wisp(c,p,angle,r*(.79f+.21f*Hash(i,13)),9.5f*z,(i%2==0?1:-1)*.39f,t,ink,e*.7f,i+9);
            float ca=(6+16*Hash(i,16))*z;
            Crystal(c,p+V(angle,r*.49f),V(angle+.18f),ca,3.6f*z,ink,h*.64f);
        }
        Dust(c,p,t,134*z,28,ink,alpha,true);
    }

    // True additive pass (drawn behind the exact existing damage numerals).
    // Distinct expanding physical radii make the 15+ and 20+ tiers visibly
    // monumental, rather than simply adding more tiny lines at the target.
    internal static void DrawImpactGlow(CanvasItem c, Vector2 p, int damage, float t, bool dominant)
    {
        if (damage < 5 || t <= 0f || t >= 1f || !float.IsFinite(t)) return;
        int tier = Tier(damage);
        Ink ink = Palettes[tier];
        float z = dominant ? 1f : .52f, intensity = dominant ? 1f : .48f;
        float impact = F(t, 0f, .10f, .34f) * intensity;
        float sustain = F(t, .06f, .24f, .83f) * intensity;
        float advance = S(.06f, .74f, t);
        float radius = (tier switch { 1 => 64f, 2 => 106f, 3 => 168f, _ => 235f }) * z;
        Bloom(c, p, radius * (.68f + .46f * advance), ink, impact * (tier >= 3 ? 2.4f : 1.45f));
        Star(c, p, radius * (.34f + .32f * impact), impact * .95f, ink, .11f + t * .2f, tier >= 3 ? 8 : 4);
        int rays = tier switch { 1 => 5, 2 => 8, 3 => 12, _ => 16 };
        if (!dominant) rays = Mathf.Max(4, rays / 2);
        for (int i = 0; i < rays; i++)
        {
            float theta = i * Tau / rays + .16f + .21f * Hash(i, 211);
            Vector2 v = V(theta), n = N(v);
            float reach = radius * (.62f + .55f * Hash(i, 212)) * (.32f + .75f * advance);
            float origin = radius * .11f;
            float width = (tier >= 3 ? 7.5f : 3.8f) * z * (1f - .53f * advance);
            Vector2 start = p + v * origin, end = p + v * reach;
            // Soft transparent lance edges and a brilliant, moving tapered core.
            c.DrawPolygon([start - n * width, start + n * width, end],
                [A(ink.Aura, sustain * .14f), A(ink.Rim, sustain * .30f), A(ink.Core, 0f)]);
            GlowStroke(c, p + v * (reach * .28f), p + v * (reach * .79f), ink,
                Mathf.Max(1f, width * .37f), sustain * .83f);
            Crystal(c, end, v, (4f + 10f * Hash(i, 213)) * z, width * .52f, ink, sustain * .82f);
        }
        float waveAlpha = F(t, .09f, .30f, .94f) * intensity;
        float outward = radius * (.46f + 1.04f * advance);
        float waveWidth = tier >= 3 ? 4.1f : 2.2f;
        Ring(c, p, outward, ink, waveWidth * z, waveAlpha * .94f, -.12f + t, Tau * .96f);
        if (tier >= 3 && dominant)
        {
            Ring(c, p, outward * .76f, ink, 2.4f, waveAlpha * .66f, -t * 2.1f, Tau * .88f);
            int shards = tier == 4 ? 12 : 8;
            for (int i = 0; i < shards; i++)
            {
                float a = i * Tau / shards + t * .7f;
                Vector2 q = p + V(a, outward * (tier == 4 ? 1.04f : .93f));
                Star(c, q, (tier == 4 ? 12f : 8f) * (1f - .47f * advance), waveAlpha * .83f, ink, a);
                if (tier == 4)
                    Ring(c, p, outward * 1.10f, ink, 2.7f, waveAlpha * .72f, a, Tau / shards * .64f);
            }
        }
    }

    private static void Cataclysm(CanvasItem c,Vector2 p,float t,float z,float alpha,Ink ink,bool dominant)
    {
        float h=F(t,0,.14f,.42f)*alpha, e=F(t,.035f,.24f,.94f)*alpha;
        float r=(50+100*S(0,.76f,t))*z;
        Bloom(c,p,r*1.08f,ink,h*1.18f);
        Star(c,p,(62+25*h)*z,h*.92f,ink,.06f,8);
        Seal(c,p,r*.66f,t*.9f,10,ink,e*.77f,true);
        Ring(c,p,r*.84f,ink,2.5f*z,e*.85f,-.3f-t*1.8f,Tau*.92f);
        int arms=dominant?10:6;
        for(int i=0;i<arms;i++)
        {
            float angle=i*Tau/arms+.29f;
            Wisp(c,p,angle,r*(.88f+.12f*Hash(i,17)),12*z,(i%2==0?1:-1)*(.50f+.11f*Hash(i,7)),t,ink,e*.78f,i+18);
            Vector2 v=V(angle), q=p+v*r*.78f;
            Crystal(c,q+N(v)*5*z,v.Rotated(.16f),(10+11*Hash(i,8))*z,4.4f*z,ink,e*.86f);
        }
        // Dominant only: a broken, low-opacity outward wave plus sparse glints.
        // No full-screen color rectangle, no camera shake, and no lingering overlay.
        if(dominant)
        {
            float ext=(72+113*S(.08f,.86f,t))*z;
            for(int i=0;i<6;i++)
                Ring(c,p,ext,ink,2.1f*z,e*.49f,i*Tau/6+t*.7f,Tau/8);
        }
        Dust(c,p,t,(dominant?178:134)*z,dominant?38:18,ink,alpha,true);
    }
}
