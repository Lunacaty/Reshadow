using System;
using Godot;

namespace ShadowverseFan.Ui.Battle;

/// <summary>Secondary luminous detail only. Calls share the original template progress
/// and pixel coordinate space; no clock, scene mutation, state, RNG, or external resources.
/// Core silhouettes remain the responsibility of the original attack and entry libraries.</summary>
internal static class VfxDetailOverlay
{
    private const float Tau = Mathf.Tau;
    private static float C(float t)=>Mathf.Clamp(t,0f,1f);
    private static float S(float a,float b,float t){float x=C((t-a)/(b-a));return x*x*(3-2*x);}
    private static float E(float t)=>S(0,.14f,t)*(1-S(.57f,1,t));
    private static float H(float t,float a,float b,float c)=>S(a,b,t)*(1-S(b,c,t));
    private static Color A(Color c,float a)=>new(c.R,c.G,c.B,C(c.A*a));
    private static Vector2 V(float a,float r=1)=>new(Mathf.Cos(a)*r,Mathf.Sin(a)*r);
    private static Vector2 D(Vector2 a,Vector2 b)=>a.DistanceSquaredTo(b)<.01f?Vector2.Right:(b-a).Normalized();
    private static Vector2 N(Vector2 a)=>new(-a.Y,a.X);
    private static bool Finite(Vector2 p)=>float.IsFinite(p.X)&&float.IsFinite(p.Y);
    private static bool Valid(CanvasItem c,float t,float strength)=>c!=null&&float.IsFinite(t)&&t>0&&t<1&&float.IsFinite(strength)&&strength>0;
    private static float R(int i,int n)
    {
        uint x=unchecked((uint)i*1597334677u+(uint)n*3812015801u+2798796415u);
        x=unchecked((x^(x>>16))*2246822519u);
        return ((x^(x>>13))&0xffffffu)/16777215f;
    }

    private static void Line(CanvasItem c,Vector2 a,Vector2 b,Color col,float w,float opacity)
    {
        if(opacity>.006f&&w>.1f&&a.DistanceSquaredTo(b)>.02f)c.DrawLine(a,b,A(col,opacity),w,true);
    }

    private static void FineGlow(CanvasItem c,Vector2 a,Vector2 b,Color p,Color q,float w,float alpha)
    {
        Line(c,a,b,p,w*4,alpha*.10f);
        Line(c,a,b,q,w*1.8f,alpha*.31f);
        Line(c,a,b,q.Lightened(.5f),w,alpha*.84f);
    }

    // Broad outer haze is deliberately low-opacity; hot cores remain tiny. Four
    // overlapping levels are cheap enough for full-screen and concurrent particles.
    private static void Mist(CanvasItem c,Vector2 pos,Color p,Color q,float r,float alpha)
    {
        if(alpha<.012f||r<1)return;
        for(int i=4;i>0;i--)
        {
            float f=i/4f;
            c.DrawCircle(pos,r*f,A(p.Lerp(q,1-f),alpha*(1.16f-f)*.12f),true,-1,true);
        }
    }

    private static void Spark(CanvasItem c,Vector2 p,Vector2 axis,Color a,Color b,float length,float w,float alpha)
    {
        if(alpha<.012f||length<.6f)return;
        Vector2 n=N(axis);
        c.DrawPolygon([p+axis*length,p+n*w,p-axis*length*.65f,p-n*w],
            [A(b.Lightened(.7f),alpha*.85f),A(b,alpha*.58f),A(a,alpha*.18f),A(b,alpha*.58f)]);
    }

    private static void ArcLine(CanvasItem c,Vector2 p,float radius,float angle,float sweep,Color col,float w,float alpha)
    {
        if(radius<=1||alpha<.012f||sweep<=.01f)return;
        int count=Mathf.Clamp(Mathf.CeilToInt(radius*sweep/15),8,32);
        c.DrawArc(p,radius,angle,angle+sweep,count,A(col,alpha),w,true);
    }

    // A short tapered quad strip with continuously changing cross-section and
    // color is used for thin painted caustics, not a solid beam or main shape.
    private static void Brush(CanvasItem c,Vector2 p,Vector2 q,Vector2 ctrl,Color a,Color b,float width,float alpha)
    {
        if(alpha<.012f)return;
        const int Seg=7;
        var points=new Vector2[(Seg+1)*2];
        var colors=new Color[points.Length];
        for(int i=0;i<=Seg;i++)
        {
            float f=i/(float)Seg;
            Vector2 mid=p.Lerp(ctrl,f).Lerp(ctrl.Lerp(q,f),f);
            Vector2 tangent=D(p.Lerp(ctrl,f),ctrl.Lerp(q,f)), n=N(tangent);
            float taper=width*(.09f+.91f*Mathf.Sin(Mathf.Pi*f));
            points[i]=mid+n*taper;points[points.Length-1-i]=mid-n*taper;
            float glow=Mathf.Sin(Mathf.Pi*f);
            colors[i]=A(b.Lightened(.2f),alpha*(.1f+.62f*glow));
            colors[points.Length-1-i]=A(a,alpha*(.04f+.25f*glow));
        }
        c.DrawPolygon(points,colors);
    }

    private static void Glyph(CanvasItem c,Vector2 p,float angle,float size,Color col,float alpha)
    {
        Vector2 v=V(angle,size), n=N(v);
        Line(c,p-v,p+v,col,.9f,alpha*.82f);
        Line(c,p+v*.35f,p+v*.8f+n*.55f,col,.9f,alpha*.72f);
        Line(c,p-v*.15f,p-v*.65f-n*.40f,col,.9f,alpha*.70f);
    }

    private static Vector2 Flight(Vector2 a,Vector2 b,float u,float lift)
        => a.Lerp(b,C(u))+Vector2.Up*(Mathf.Sin(Mathf.Pi*C(u))*lift);

    private static float FlightLift(string name,float z)
        => name switch
        {
            "throw_ice_lance" or "throw_magitek_bolt" => 0f,
            "throw_arcane_orb" => 18*z, "throw_rune_disc"=>12*z, "throw_fire_dart"=>34*z,
            "arc_wisp"=>32*z, "arc_comet"=>50*z, _=>name.StartsWith("arc_",StringComparison.Ordinal)?27*z:8*z
        };

    private static void Contact(CanvasItem c,Vector2 target,Vector2 axis,Color p,Color q,float t,float z,int count=9)
    {
        float alpha=H(t,.60f,.66f,.94f);
        if(alpha<.012f)return;
        float u=S(.62f,.93f,t);
        Mist(c,target,p,q,(18+24*u)*z,alpha*.85f);
        for(int i=0;i<count;i++)
        {
            Vector2 v=V(i*Tau/count+R(i,8)*.38f);
            float radius=(6+32*u+R(i,6)*6)*z;
            Vector2 at=target+v*radius;
            Spark(c,at,v,p,q,(3+3*R(i,3))*(1-.7f*u)*z,1.1f*z,alpha);
            if(i%3==0) FineGlow(c,at-v*5*z,at,p,q,.65f*z,alpha*.62f);
        }
        Spark(c,target,axis,p,q,8*z*(1-u),1.6f*z,alpha*.85f);
    }

    internal static void Attack(CanvasItem c,string template,Vector2 source,Vector2 target,
        Color primary,Color secondary,float progress,float strength)
    {
        if(!Valid(c,progress,strength)||!Finite(source)||!Finite(target)||string.IsNullOrEmpty(template))return;
        float t=C(progress), z=Mathf.Clamp(source.DistanceTo(target)/250f,.65f,1.2f)*Mathf.Clamp(strength,.35f,2f);
        float opacity=Mathf.Min(1f,strength), u=S(.2f,.65f,t);
        Vector2 d=D(source,target), n=N(d);
        bool thrown=template.StartsWith("throw_",StringComparison.Ordinal), curved=template.StartsWith("arc_",StringComparison.Ordinal);
        if(thrown||curved)
        {
            if(t>.19f&&t<.71f)
            {
                float f=thrown?C((t-.20f)/.45f):u;
                float faint=(1-S(.65f,.71f,t))*S(.18f,.25f,t)*opacity;
                float lift=FlightLift(template,z);
                Vector2 tip=Flight(source,target,f,lift);
                Mist(c,tip,primary,secondary,(11+4*Mathf.Sin(f*Mathf.Pi))*z,faint*.72f);
                for(int i=0;i<10;i++)
                {
                    float x=f-(i+1)*.027f;
                    if(x<=0)continue;
                    Vector2 at=Flight(source,target,x,lift);
                    Vector2 axis=D(Flight(source,target,x-.015f,lift),at);
                    float a=faint*(1-i/10f)*(.5f+.5f*R(i,2));
                    float side=(i%2==0?1:-1)*Mathf.Sin(Mathf.Pi*x)*(2.5f+6*R(i,3))*z;
                    at+=N(axis)*side;
                    Spark(c,at,axis,primary,secondary,(3+4*R(i,5))*z,1.25f*z,a);
                    if(i%3==0) Mist(c,at,primary,secondary,4.5f*z,a*.40f);
                }
            }
        }
        else if(template.StartsWith("beam_",StringComparison.Ordinal))
        {
            float e=H(t,.22f,.45f,.87f)*opacity;
            if(e>.015f)
            {
                Vector2 tip=source.Lerp(target,u);
                float transit= C((t-.22f)/.43f);
                for(int i=0;i<12;i++)
                {
                    float f=(i+.36f+(transit*3)%1)/13f;
                    Vector2 at=source.Lerp(tip,f)+n*(i%2==0?1:-1)*(4+5*R(i,7))*z;
                    Spark(c,at,d,primary,secondary,(3+8*R(i,13))*z,.95f*z,e*.8f);
                    if(i%3==0)
                    {
                        Vector2 a=at-d*5*z,b=at+d*6*z;
                        Brush(c,a,b,at+n*(i%2==0?-4:4)*z,primary,secondary,1.55f*z,e*.62f);
                    }
                }
                Mist(c,tip,primary,secondary,14*z,e*.68f);
            }
        }
        else if(template.StartsWith("fall_",StringComparison.Ordinal))
        {
            float e=H(t,.2f,.52f,.82f)*opacity;
            if(e>.015f)
            {
                // Match the original downward arrival and keep the secondary
                // detail target-local, instead of leaving a false source trail.
                Vector2 head=target+Vector2.Up*(120*z*(1-u));
                if(template=="fall_meteor")head+=Vector2.Left*(75*z*(1-u));
                Mist(c,head,primary,secondary,14*z,e*.62f);
                for(int i=0;i<8;i++)
                {
                    Vector2 at=head+new Vector2((R(i,13)-.5f)*27*z,-(4+R(i,7)*43)*z);
                    Spark(c,at,Vector2.Down,primary,secondary,(4+6*R(i,5))*z,1.2f*z,e*(.4f+.6f*R(i,4)));
                }
            }
        }
        else return;
        Contact(c,target,d,primary,secondary,t,z);
    }

    private static void Floating(CanvasItem c,Vector2 p,float t,float z,float alpha,Color a,Color b,int count,float radius,bool petals=false)
    {
        float motion=S(.12f,1f,t);
        for(int i=0;i<count;i++)
        {
            float angle=i*Tau/count+R(i,3)*.42f+t*.31f;
            Vector2 axis=V(angle);
            Vector2 q=p+axis*(radius*(.25f+.75f*R(i,8))*(.65f+.55f*motion))*z
                +Vector2.Up*(9+29*R(i,2))*motion*z;
            float w=(1.2f+1.9f*R(i,6))*z;
            float a0=alpha*(.54f+.46f*Mathf.Sin(t*19+R(i,17)*Tau));
            if(petals)
                Brush(c,q-axis*4*z,q+axis*4*z,q+N(axis)*4*z,a,b,w,a0*.63f);
            else
                Spark(c,q,axis.Rotated(t*.8f),a,b,(3+4*R(i,5))*z,w*.48f,a0*.84f);
            if(i%5==0) Mist(c,q,a,b,5.5f*z,a0*.45f);
        }
    }

    internal static void Local(CanvasItem c,string template,Vector2 center,Color primary,
        Color secondary,float progress,float strength)
    {
        if(!Valid(c,progress,strength)||!Finite(center)||string.IsNullOrEmpty(template))return;
        float t=C(progress),z=Mathf.Clamp(strength,.35f,1.6f),alpha=E(t)*Mathf.Min(strength,1),h=H(t,.22f,.43f,.74f)*alpha;
        // Center and opening curve match DrawLocal's existing sigil and grounded portal.
        Mist(c,center+Vector2.Down*12*z,primary,secondary,(35+20*S(.06f,.45f,t))*z,h*.72f);
        float r=(33+18*S(.08f,.5f,t))*z;
        switch(template)
        {
            case "local_runes":
            case "local_clockwork":
                for(int i=0;i<8;i++)
                {
                    float a=i*Tau/8+t*Tau*.12f;
                    ArcLine(c,center,r,a+.05f,Tau*.075f,secondary,1.25f*z,alpha*.58f);
                    Glyph(c,center+V(a,r),a,3.5f*z,secondary.Lightened(.42f),alpha*.83f);
                }
                break;
            case "local_crystal":
            case "local_frost":
                for(int i=0;i<5;i++)
                {
                    Vector2 v=V(i*Tau/5+.3f);
                    Spark(c,center+v*r,v,primary,secondary,8*z,2.1f*z,alpha*.67f);
                    FineGlow(c,center+v*r*.67f,center+v*r*.93f,primary,secondary,.85f*z,alpha*.63f);
                }
                break;
            case "local_vines":
            case "local_feathers":
                for(int i=0;i<6;i++)
                {
                    Vector2 v=V(i*Tau/6+.2f);
                    Vector2 a=center+v*r*.48f,b=center+v*r;
                    Brush(c,a,b,a.Lerp(b,.5f)+N(v)*8*z,primary,secondary,3*z,alpha*.62f);
                }
                break;
            case "local_shadow":
            case "local_ghost_gate":
            case "local_star_rift":
                for(int side=-1;side<=1;side+=2)
                {
                    Vector2 a=center+new Vector2(side*r*.4f,15*z),b=center+new Vector2(side*r*.9f,-r*.65f);
                    Brush(c,a,b,center+new Vector2(side*r*1.1f,-r*.13f),primary,secondary,4*z,alpha*.65f);
                }
                break;
            case "local_holy":
                for(int i=0;i<6;i++)
                {
                    Vector2 v=V(i*Tau/6);
                    Spark(c,center+v*r,v,primary,secondary,7*z,1.5f*z,h*.85f);
                }
                break;
            case "local_embers":
                for(int i=0;i<5;i++)
                {
                    float x=(i-2)*9*z;
                    Vector2 a=center+new Vector2(x,22*z),b=center+new Vector2(x*.45f,-31*z);
                    Brush(c,a,b,center+new Vector2(x+6*z,-8*z),primary,secondary,3*z,alpha*.6f);
                }
                break;
        }
        Floating(c,center,t,z,alpha,primary,secondary,14,53,template=="local_feathers"||template=="local_vines");
    }

    internal static void Full(CanvasItem c,string template,Vector2 viewport,Color primary,
        Color secondary,float progress,float strength)
    {
        if(!Valid(c,progress,strength)||!Finite(viewport)||viewport.X<2||viewport.Y<2||string.IsNullOrEmpty(template))return;
        float t=C(progress),z=Mathf.Clamp(viewport.Y/720f,.5f,1.55f),alpha=E(t)*Mathf.Clamp(strength,0,1),h=H(t,.25f,.43f,.69f)*alpha;
        Vector2 mid=viewport*.5f;
        // Never emit a screen-filling wash. Motif-specific accent detail stays on
        // the original geometry, plus sparse ambient flecks with tiny hot cores.
        switch(template)
        {
            case "full_rift":
                for(int i=0;i<8;i++)
                {
                    float f=(i+.5f)/8f;
                    Vector2 at=mid+new Vector2((f-.5f)*viewport.X*.67f,(f-.5f)*viewport.Y);
                    Mist(c,at,primary,secondary,15*z,h*.46f);
                    Spark(c,at,D(mid-viewport*.5f,mid+viewport*.5f),primary,secondary,9*z,1.8f*z,alpha*.72f);
                }
                break;
            case "full_eclipse":
                Vector2 crown=new(viewport.X*.5f,viewport.Y*.41f);
                for(int i=0;i<9;i++)
                {
                    float a=i*Tau/9+t*.4f;
                    Vector2 v=V(a), q=crown+v*126*z;
                    ArcLine(c,crown,134*z,a,Tau*.045f,secondary,1.6f*z,alpha*.75f);
                    Spark(c,q,v,primary,secondary,8*z,1.9f*z,alpha*.74f);
                }
                Mist(c,crown+Vector2.Up*115*z,primary,secondary,28*z,h*.75f);
                break;
            case "full_cathedral":
                for(int side=-1;side<=1;side+=2)
                    for(int i=0;i<4;i++)
                    {
                        Vector2 a=mid+new Vector2(side*(110+i*44)*z,-112*z);
                        Brush(c,a,a+Vector2.Down*96*z,a+new Vector2(-side*8*z,44*z),primary,secondary,3*z,alpha*.50f);
                    }
                break;
            case "full_grimoire":
                for(int side=-1;side<=1;side+=2)
                    for(int i=0;i<6;i++)
                    {
                        Vector2 at=mid+new Vector2(side*(48+i*18)*z,-38*z+Mathf.Sin(i*.87f)*10*z);
                        Glyph(c,at,side*.32f,4.5f*z,secondary,alpha*.72f);
                    }
                break;
            case "full_dragon_storm":
                for(int i=0;i<9;i++)
                {
                    float k=(-.52f+i/8f*1.48f)*Tau+t*.35f;
                    Vector2 at=mid+new Vector2(Mathf.Cos(k)*viewport.X*.30f,Mathf.Sin(k)*viewport.Y*.28f);
                    Spark(c,at,V(k+Mathf.Pi*.5f),primary,secondary,10*z,1.8f*z,alpha*.70f);
                }
                break;
            default:
                float w=(190+180*S(.17f,.50f,t))*z;
                for(int side=-1;side<=1;side+=2)
                    for(int i=0;i<4;i++)
                    {
                        Vector2 a=mid+new Vector2(side*(w*.5f+12*z),(-100+i*57)*z);
                        Glyph(c,a,side*.2f,5*z,secondary.Lightened(.3f),alpha*.7f);
                    }
                break;
        }
        for(int i=0;i<18;i++)
        {
            float x=(.12f+.76f*R(i,11))*viewport.X;
            float y=(.12f+.76f*R(i,19))*viewport.Y;
            Vector2 p=new(x+Mathf.Sin(t*5+i)*14*z,y-33*t*z);
            float f=alpha*(.26f+.59f*R(i,23))*(.58f+.42f*Mathf.Sin(t*18+i));
            Spark(c,p,V(R(i,5)*Tau),(i%3==0?secondary:primary),secondary,(2+4*R(i,3))*z,.8f*z,f);
            if(i%6==0)Mist(c,p,primary,secondary,8*z,f*.46f);
        }
    }
}
