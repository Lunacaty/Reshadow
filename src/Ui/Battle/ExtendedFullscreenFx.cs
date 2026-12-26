using System;
using Godot;

namespace ShadowverseFan.Ui.Battle;

/// <summary>
/// Opt-in procedural full-screen cinematics. No scene nodes, gameplay state,
/// assets, clocks or random streams. All six share the caller's reveal beat,
/// but their geometry, timing and direction differ. Drawn only while active.
/// </summary>
internal static class ExtendedFullscreenFx
{
    internal static readonly string[] Templates =
    [
        "full_aurora", "full_sigil_forge", "full_tidal_maelstrom",
        "full_crystal_bloom", "full_sword_ascension", "full_phoenix",
    ];
    internal static bool IsSupported(string template) => Array.IndexOf(Templates, template)>=0;
    private const float Tau = Mathf.Tau;
    private static float U(float t,float a,float b)=>Mathf.Clamp((t-a)/(b-a),0f,1f);
    private static float S(float t,float a,float b){float u=U(t,a,b);return u*u*(3f-2f*u);}
    private static float Out(float t,float a,float b){float u=1f-U(t,a,b);return 1f-u*u*u;}
    private static Color A(Color c,float alpha)=>new(c.R,c.G,c.B,Mathf.Clamp(alpha*c.A,0f,1f));
    private static Vector2 D(float angle)=>new(Mathf.Cos(angle),Mathf.Sin(angle));
    private static Vector2 R(Vector2 p,float radius,float angle)=>p+D(angle)*radius;
    private static float Seed(int n,int salt)=>((n*73+salt*137+29)%199)/198f;
    private static void Light(CanvasItem c,Vector2 a,Vector2 b,Color color,float width,float alpha)
    {
        if(alpha<=.005f)return;
        c.DrawLine(a,b,A(color,alpha*.10f),width*5f,true);
        c.DrawLine(a,b,A(color,alpha*.32f),width*2f,true);
        c.DrawLine(a,b,A(color.Lightened(.38f),alpha),width,true);
    }
    private static void Glare(CanvasItem c,Vector2 p,float r,Color color,float alpha)
    {
        if(alpha<=.005f || r<=1f)return;
        for(int i=4;i>=1;i--)
            c.DrawCircle(p,r*i/4f,A(color,alpha*(5-i)*.026f),true,-1,true);
        c.DrawCircle(p,r*.13f,A(color.Lightened(.66f),alpha*.85f),true,-1,true);
        Light(c,p-Vector2.Right*r*.9f,p+Vector2.Right*r*.9f,color,Mathf.Max(1f,r*.022f),alpha*.85f);
        Light(c,p-Vector2.Down*r*.65f,p+Vector2.Down*r*.65f,color,Mathf.Max(1f,r*.015f),alpha*.66f);
    }
    private static void Spark(CanvasItem c,Vector2 p,float radius,float angle,Color color,float alpha)
    {
        if(alpha<=.008f || radius<1f)return;
        Vector2 u=D(angle)*radius, n=u.Orthogonal()*.40f;
        c.DrawColoredPolygon([p+u,p+n,p-u,p-n],A(color,alpha));
    }
    private static void Ring(CanvasItem c,Vector2 p,float r,float aspect,float from,float sweep,Color color,float alpha,float w)
    {
        if(r<2f || sweep<.02f||alpha<.007f)return;
        // Fixed cap keeps large screens from driving unbounded arc tessellation.
        int steps=Mathf.Clamp(Mathf.CeilToInt(sweep*10f),7,56);
        var pts=new Vector2[steps+1];
        for(int j=0;j<=steps;j++)
        {
            float k=from+sweep*j/steps;
            pts[j]=p+new Vector2(Mathf.Cos(k)*r,Mathf.Sin(k)*r*aspect);
        }
        c.DrawPolyline(pts,A(color,alpha*.14f),w*5f,true);
        c.DrawPolyline(pts,A(color.Lightened(.34f),alpha),w,true);
    }
    private static void Constellation(CanvasItem c,Vector2 v,float t,float z,Color a,Color b,float e,int style)
    {
        // Fixed count, stable positions and staggering; no state or RNG.
        for(int i=0;i<18;i++)
        {
            float x=(.04f+.92f*Seed(i,style))*v.X;
            float y=(.10f+.80f*Seed(i,style+9))*v.Y;
            y-=(15+35*Seed(i,style+3))*z*t;
            float phase=.36f+.64f*Mathf.Pow(Mathf.Sin(Mathf.Pi*(t+i*.12f)),2f);
            Spark(c,new Vector2(x,y),(2.4f+5.5f*Seed(i,style+4))*z,
                Tau*Seed(i,style+1),i%4==0?a:b,e*phase*.72f);
        }
    }
    // Screen-space atmospheric light, not a flat black backing. Four
    // cheap barycentric gradient wedges plus sparse rays supply depth without
    // new full-screen shaders/decoders or per-frame textures.
    private static void Atmosphere(CanvasItem c,Vector2 v,Vector2 p,Color a,Color b,float t,float z,float e,float hit)
    {
        var corners=new[]{Vector2.Zero,new Vector2(v.X,0),v,new Vector2(0,v.Y)};
        Color core=A(a.Lerp(b,.37f).Lightened(.10f),e*.19f+hit*.12f);
        for(int i=0;i<4;i++)
        {
            var tint=A((i%2==0?a:b).Darkened(.58f),e*.085f);
            c.DrawPolygon([p,corners[i],corners[(i+1)%4]],[core,tint,A(a.Darkened(.72f),e*.045f)]);
        }
        for(int i=0;i<7;i++)
        {
            float k=i*Tau/7+t*.28f,phase=Seed(i,17);
            Vector2 d=D(k),n=d.Orthogonal();
            float len=(200f+190f*phase)*z*(.4f+.6f*Out(t,.18f,.48f)),width=(16f+34f*phase)*z;
            Vector2 end=p+d*len;
            c.DrawPolygon([p,end+n*width,end-n*width],
                [A(b,hit*.12f+e*.035f),A(a,0),A(a,0)]);
        }
    }

    internal static bool Draw(CanvasItem c,string template,Vector2 v,Color a,Color b,float progress,float strength=1f,bool includeSimpleAtmosphere=true)
    {
        if(!IsSupported(template))return false;
        if(v.X<2 || v.Y<2||!float.IsFinite(progress)||!float.IsFinite(strength))return true;
        float t=Mathf.Clamp(progress,0,1),z=Mathf.Clamp(Mathf.Min(v.Y/720f,v.X/1040f),.2f,2.4f);
        // .45 is the actual game reveal. No timeline extension or nested FX.
        float e=S(t,0,.15f)*(1f-S(t,.68f,1))*Mathf.Clamp(strength,.0f,1.35f);
        float hit=S(t,.30f,.45f)*(1f-S(t,.49f,.68f))*Mathf.Clamp(strength,.0f,1.35f);
        if(e<=.001f)return true;
        var p=v*.5f;
        if(includeSimpleAtmosphere)Atmosphere(c,v,p,a,b,t,z,e,hit);
        switch(template)
        {
            case "full_aurora": Aurora(c,v,p,a,b,t,z,e,hit);break;
            case "full_sigil_forge": Forge(c,v,p,a,b,t,z,e,hit);break;
            case "full_tidal_maelstrom": Tide(c,v,p,a,b,t,z,e,hit);break;
            case "full_crystal_bloom": Crystal(c,v,p,a,b,t,z,e,hit);break;
            case "full_sword_ascension": Swords(c,v,p,a,b,t,z,e,hit);break;
            case "full_phoenix": Phoenix(c,v,p,a,b,t,z,e,hit);break;
        }
        return true;
    }

    private static void Aurora(CanvasItem c,Vector2 v,Vector2 p,Color a,Color b,float t,float z,float e,float h)
    {
        // Broad drapery with folded highlights and a descending crown: long
        // horizontal silk forms distinguish it from magical rings and gates.
        float wake=Out(t,.02f,.43f),fall=Out(t,.19f,.44f),retreat=S(t,.51f,.94f);
        const int N=15;
        var top=new Vector2[N];var bottom=new Vector2[N];var poly=new Vector2[N*2];var gradient=new Color[N*2];
        for(int layer=0;layer<4;layer++)
        {
            float offset=(-160f+72*layer)*z;
            for(int i=0;i<N;i++)
            {
                float q=i/(float)(N-1),x=v.X*q;
                float fold=Mathf.Sin(q*8.4f+layer*.87f-2.9f*t)*(.11f*v.Y)+
                    Mathf.Sin(q*17.5f+layer*.4f+3.1f*t)*(.032f*v.Y);
                float y=.39f*v.Y+offset+fold*(.35f+.65f*wake)-92f*z*retreat;
                top[i]=new Vector2(x,y);
                bottom[i]=new Vector2(x,y+(37f+23*Mathf.Sin(q*Mathf.Pi))*z*(.48f+.52f*wake));
                poly[i]=top[i];poly[N*2-i-1]=bottom[i];
            }
            Color col=layer%2==0?a:b;
            for(int i=0;i<N;i++)
            {
                float shimmer=.72f+.28f*Mathf.Sin(i*.73f-layer*.5f+t*4f);
                gradient[i]=A(col.Lightened(.13f),e*(.20f+.035f*layer)*shimmer);
                gradient[N*2-i-1]=A(col.Darkened(.18f),e*.025f);
            }
            c.DrawPolygon(poly,gradient);
            c.DrawPolyline(bottom,A(col,e*.16f),8f*z,true);
            c.DrawPolyline(top,A(col.Lightened(.34f),e*.57f),1.8f*z,true);
            // Short bright folds, not a screen of uniform moving noise.
            for(int j=1;j<N-1;j+=3)
                Light(c,top[j],bottom[j],col,1.3f*z,e*.36f);
        }
        var crown=p+Vector2.Up*(72f+130f*(1-fall))*z;
        Vector2[] rim=new Vector2[9];
        for(int i=0;i<9;i++)
        {
            float q=(i-4)/4f;
            rim[i]=crown+new Vector2(q*210f*z,35f*z-((i%2==0?30f:88f)+32f*(1-q*q))*z);
            if(i%2==1)Spark(c,rim[i],13f*z,wake*.3f,b,e);
        }
        c.DrawPolyline(rim,A(b,e*.25f),12f*z,true);
        c.DrawPolyline(rim,A(b.Lightened(.35f),e*.92f),2.4f*z,true);
        Glare(c,crown,110f*z,a,h*.86f);
        Constellation(c,v,t,z,a,b,e,3);
    }

    private static void Forge(CanvasItem c,Vector2 v,Vector2 p,Color a,Color b,float t,float z,float e,float h)
    {
        // Mechanical lock-in: two gear wheels rotate in opposite directions,
        // then six forge pistons hammer the central, angular sigil at the beat.
        float lockIn=Out(t,.05f,.37f),strike=S(t,.30f,.45f),release=Out(t,.46f,.82f);
        for(int layer=0;layer<2;layer++)
        {
            int teeth=layer==0?12:16;float r=(layer==0?184f:273f)*z*(.77f+.23f*lockIn);
            float turn=(layer==0?1f:-1f)*(.72f*(1-lockIn)+.16f*release);
            var gear=new Vector2[teeth*4+1];
            for(int i=0;i<teeth*4;i++)
            {
                float angle=i*Tau/(teeth*4)+turn;
                float rr=r*(i%4==1||i%4==2?1.075f:.965f);
                gear[i]=R(p,rr,angle);
            }
            gear[gear.Length-1]=gear[0];
            c.DrawPolyline(gear,A(a,e*.19f),12f*z,true);
            c.DrawPolyline(gear,A((layer==0?b:a).Lightened(.31f),e*.85f),2.5f*z,true);
            Ring(c,p,r*.89f,1,turn,Tau,layer==0?a:b,e*.58f,1.6f*z);
        }
        var hex=new Vector2[7];
        for(int i=0;i<6;i++)
        {
            float k=i*Tau/6-Mathf.Pi/2;
            hex[i]=R(p,(82f+21f*strike)*z,k);Vector2 dir=D(k),n=dir.Orthogonal();
            Vector2 head=p+dir*(169f-57f*strike+138f*release)*z;
            float w=22f*z;
            c.DrawColoredPolygon([head-n*w,head+n*w,head+dir*81*z+n*w*.55f,head+dir*81*z-n*w*.55f],A(a.Darkened(.23f),e*.38f));
            Light(c,head-n*w,head+n*w,b,3.0f*z,e*.90f);
            Light(c,head,head+dir*60f*z,a,4f*z,e*.68f);
            Spark(c,hex[i],9f*z,k,b,e*.9f);
        }
        hex[6]=hex[0];
        c.DrawPolyline(hex,A(a,e*.24f),14f*z,true);
        c.DrawPolyline(hex,A(b.Lightened(.4f),e),2.8f*z,true);
        for(int j=0;j<12;j++)
        {
            float angle=j*Tau/12+.13f;float r=(104f+148f*release)*z;
            Vector2 q=R(p,r,angle);
            Spark(c,q,(6+6*h)*z,angle,j%2==0?a:b,e*(.2f+.8f*h));
        }
        Glare(c,p,145f*z,b,h);
    }

    private static void Tide(CanvasItem c,Vector2 v,Vector2 p,Color a,Color b,float t,float z,float e,float h)
    {
        // A deep lens-like ocean whirlpool. Concentric ellipses are slanted by
        // their rotating crest segments; outward surge follows a fast central collapse.
        float gather=Out(t,.03f,.40f),surge=Out(t,.45f,.78f);
        var center=p+Vector2.Down*50*z;
        for(int i=6;i>=0;i--)
        {
            float r=(57f+51f*i)*(1.23f-.52f*gather+.56f*surge)*z;
            float alpha=e*(.12f+.065f*(6-i));
            Ring(c,center,r,.47f,-t*3.2f+i*.73f,Tau*.82f,i%2==0?a:b,alpha,2.6f*z);
            Ring(c,center,r*.95f,.47f,-t*3.2f+i*.73f+.66f,Tau*.24f,b,alpha*.85f,4f*z);
        }
        const int N=14;var ridge=new Vector2[N];var foam=new Vector2[N*2];var gradient=new Color[N*2];
        for(int pass=0;pass<3;pass++)
        {
            float y0=v.Y*(.31f+pass*.20f);
            float drift=surge*(pass-1)*.13f*v.Y;
            for(int i=0;i<N;i++)
            {
                float q=i/(float)(N-1),x=v.X*q;
                float y=y0+Mathf.Sin(q*Tau*1.5f+pass*.9f-t*4.4f)*z*(36f+18f*h)+drift;
                ridge[i]=new Vector2(x,y);foam[i]=ridge[i];foam[N*2-i-1]=ridge[i]+Vector2.Down*(25+30*surge)*z;
            }
            Color wave=pass%2==0?a:b;
            for(int i=0;i<N;i++){gradient[i]=A(wave.Lightened(.12f),e*.27f);gradient[N*2-i-1]=A(wave.Darkened(.4f),e*.035f);}
            c.DrawPolygon(foam,gradient);
            c.DrawPolyline(ridge,A(b,e*.20f),8f*z,true);
            c.DrawPolyline(ridge,A(b.Lightened(.27f),e*.76f),1.9f*z,true);
        }
        for(int i=0;i<16;i++)
        {
            float k=i*Tau/16-t*2.9f, rr=(28f+238f*Seed(i,12))*(.65f+.70f*surge)*z;
            Vector2 q=center+new Vector2(Mathf.Cos(k)*rr,.47f*Mathf.Sin(k)*rr-44f*surge*z);
            Spark(c,q,(5+5*Seed(i,20))*z,k,b,e*.70f);
        }
        Glare(c,center,110*z,a,h*.85f);
    }

    private static void Crystal(CanvasItem c,Vector2 v,Vector2 p,Color a,Color b,float t,float z,float e,float h)
    {
        // Faceted petal/shard geometry; a compact seed grows into a readable
        // polygonal bloom, then the outer crystals peel away from the heart.
        float grow=Out(t,.09f,.45f),scatter=Out(t,.48f,.90f);
        for(int layer=0;layer<2;layer++)
        {
            int count=layer==0?9:7;
            for(int i=0;i<count;i++)
            {
                float k=i*Tau/count+(layer==0?0f:.3f)-.3f;
                Vector2 d=D(k),n=d.Orthogonal();
                float len=(layer==0?163f:247f)*z*(.24f+.76f*grow);
                float w=(layer==0?31f:20f)*z*(.28f+.72f*grow);
                Vector2 root=p+d*(34f+120f*scatter*(layer+1))*z;
                Vector2 tip=root+d*len, l=root+d*len*.48f-n*w, r=root+d*len*.48f+n*w;
                Vector2 ridge=root+d*len*.56f+n*w*.17f;
                Color c0=layer==0?a:b;
                c.DrawColoredPolygon([root,l,tip,r],A(c0.Darkened(.26f),e*.62f));
                c.DrawColoredPolygon([root,l,tip,ridge],A(c0.Lightened(.30f),e*.82f));
                c.DrawColoredPolygon([root,ridge,tip,r],A(b,e*.32f));
                Light(c,root,tip,c0.Lightened(.4f),1.1f*z,e*.56f);
                if(layer==1)Spark(c,tip,8*z,k,b,e*.72f);
            }
        }
        var centerPoly=new Vector2[6];
        for(int i=0;i<6;i++)centerPoly[i]=R(p,(34+29*grow)*z,i*Tau/6+.25f);
        c.DrawColoredPolygon(centerPoly,A(a.Lightened(.6f),e*.73f));
        Glare(c,p,(125f+42f*scatter)*z,b,h);
        Constellation(c,v,t,z,a,b,e,43);
    }

    private static void Blade(CanvasItem c,Vector2 root,float angle,float length,float width,Color a,Color b,float e)
    {
        Vector2 d=D(angle),n=d.Orthogonal();Vector2 tip=root+d*length,basep=root+d*length*.16f;
        Vector2 l=basep-n*width,r=basep+n*width;
        c.DrawColoredPolygon([root,l,tip,r],A(a.Darkened(.21f),e*.67f));
        c.DrawPolygon([root,l,tip],[A(a.Lightened(.08f),e*.55f),A(b.Lightened(.25f),e*.77f),A(b.Lightened(.80f),e*.95f)]);
        Light(c,basep-n*width*1.48f,basep+n*width*1.48f,b,Mathf.Max(1f,width*.21f),e*.89f);
        Light(c,root,root-d*width*1.4f,a,Mathf.Max(1f,width*.18f),e);
    }
    private static void Swords(CanvasItem c,Vector2 v,Vector2 p,Color a,Color b,float t,float z,float e,float h)
    {
        // Readable blades, not a radial ring. A formation draws in from the
        // flanks, aligns into a great sword, and rises rapidly as the reveal lands.
        float set=Out(t,.02f,.38f),lift=Out(t,.42f,.67f),exit=S(t,.64f,.96f);
        for(int side=-1;side<=1;side+=2)
        for(int i=0;i<5;i++)
        {
            float q=i/4f;
            Vector2 basep=p+new Vector2(side*(270f+q*260f)*(1f-.6f*set)*z,
                (158f+85*q-560*lift)*z);
            float angle=-Mathf.Pi/2+side*(.49f-.34f*set)*(1-.3f*q);
            float len=(135f+55f*(1-q))*z;
            Blade(c,basep,angle,len,(10+4*(1-q))*z,a,b,e*(.47f+.41f*(1-q))*(1-.3f*exit));
            if(lift>.005f)
                Light(c,basep,basep+Vector2.Down*(110f+130f*q)*z,b,2.5f*z,e*(1-exit)*.60f);
        }
        var mid=p+Vector2.Down*(190f-365f*lift)*z;
        Blade(c,mid,-Mathf.Pi/2,(310f+45f*set)*z,29f*z,a,b,e);
        Glare(c,p+Vector2.Up*32f*z,120f*z,b,h);
        for(int i=0;i<12;i++)
        {
            Vector2 q=p+new Vector2((i-5.5f)*44f*z,260*z-570f*lift*z);
            Spark(c,q,8*z,-Mathf.Pi/2,i%3==0?a:b,e*(1-exit)*.7f);
        }
    }

    private static void Phoenix(CanvasItem c,Vector2 v,Vector2 p,Color a,Color b,float t,float z,float e,float h)
    {
        // An emblem with articulated luminous feathers. Each side sweeps
        // outward/upward; warm feather tips peel and scatter on the beat.
        float spread=Out(t,.06f,.45f),rise=Out(t,.45f,.82f);
        var center=p+Vector2.Down*(67f-95f*rise)*z;
        for(int side=-1;side<=1;side+=2)
        for(int i=0;i<7;i++)
        {
            float q=i/6f;
            Vector2 root=center+new Vector2(side*(28+44*q)*z,(13+12*q)*z);
            Vector2 elbow=root+new Vector2(side*(100+153*q)*z*(.45f+.55f*spread),
                -(63+122*(1-q))*z);
            Vector2 tip=root+new Vector2(side*(175+218*q)*z*(.36f+.64f*spread),
                -(145+135*(1-q)+28*rise)*z);
            Vector2 dir=(tip-root).Normalized(),n=dir.Orthogonal()*(14f+12f*(1-q))*z;
            // Project the bend onto the long axis and give it a bounded offset.
            // This keeps the filled feather a simple, non-self-crossing quad.
            float along=Mathf.Clamp((elbow-root).Dot(dir),root.DistanceTo(tip)*.28f,root.DistanceTo(tip)*.72f);
            elbow=root+dir*along+n*.28f;
            c.DrawColoredPolygon([root,elbow+n,tip,elbow-n],A(a,e*.53f));
            c.DrawPolygon([root,elbow+n,tip],[A(a,e*.18f),A(b,e*.52f),A(b.Lightened(.48f),e*.80f)]);
            Light(c,root,elbow,b,1.3f*z,e*.57f);
            Light(c,elbow,tip,b,1.7f*z,e*.77f);
        }
        // Head, crest and tapered tail distinguish the central bird silhouette.
        c.DrawColoredPolygon([center+Vector2.Up*90*z,center+new Vector2(19,-42)*z,
            center+new Vector2(36,12)*z,center+Vector2.Down*146*z,
            center+new Vector2(-36,12)*z,center+new Vector2(-19,-42)*z],A(a.Lightened(.38f),e*.91f));
        Spark(c,center+Vector2.Up*90*z,18*z,-Mathf.Pi/2,b,e);
        for(int i=0;i<18;i++)
        {
            float k=-Mathf.Pi*Seed(i,19);float rr=(75+220*Seed(i,23))*z*(.5f+.85f*rise);
            Vector2 q=center+D(k)*rr+new Vector2(0,30f*z*(1-rise));
            Spark(c,q,(5+7*Seed(i,11))*z,k+.7f,b,e*(.3f+.7f*h));
        }
        Glare(c,center,142*z,b,h*.95f);
    }
}
