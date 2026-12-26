using Godot;

namespace ShadowverseFan.Ui.Battle;

/// <summary>
/// Deterministic presentation-only entrance animation shapes. All distances are drawable pixels;
/// time is supplied by the caller. No game-state reads, scene mutation, random streams or clocks.
/// </summary>
internal static class EntryFxLibrary
{
    private const float Tau = Mathf.Tau;
    private static float S(float a, float b, float t) => Mathf.SmoothStep(0f, 1f, Mathf.Clamp((t - a) / (b - a), 0f, 1f));
    private static float Envelope(float t) => S(0f,.16f,t) * (1f-S(.56f,1f,t));
    private static float Hit(float t) => S(.25f,.43f,t) * (1-S(.43f,.71f,t));
    private static Color A(Color c, float a) => new(c.R,c.G,c.B,Mathf.Clamp(c.A*a,0f,1f));
    private static Vector2 V(float angle, float radius=1) => new(Mathf.Cos(angle)*radius,Mathf.Sin(angle)*radius);
    private static void Line(CanvasItem c,Vector2 a,Vector2 b,Color col,float w=1.5f)
    {
        c.DrawLine(a,b,col,w,true);
    }
    private static void GlowLine(CanvasItem c,Vector2 a,Vector2 b,Color col,float width,float alpha)
    {
        Line(c,a,b,A(col,.10f*alpha),width*5);
        Line(c,a,b,A(col,.25f*alpha),width*2.5f);
        Line(c,a,b,A(col,alpha),width);
    }
    private static void Ring(CanvasItem c,Vector2 p,float r,Color col,float alpha,float width=2,float start=0,float sweep=Tau)
    {
        if (r<1f || alpha<=0) return;
        c.DrawArc(p,r,start,start+sweep,Mathf.Max(12,(int)(r*.48f)),A(col,.12f*alpha),width*5,true);
        c.DrawArc(p,r,start,start+sweep,Mathf.Max(12,(int)(r*.48f)),A(col,.37f*alpha),width*2.5f,true);
        c.DrawArc(p,r,start,start+sweep,Mathf.Max(12,(int)(r*.48f)),A(col,alpha),width,true);
    }
    private static void Star(CanvasItem c, Vector2 p,float r,Color col,float alpha,float rotation=0)
    {
        Vector2[] pts=new Vector2[8];
        for(int i=0;i<8;i++) pts[i]=p+V(rotation+i*Tau/8,r*(i%2==0?1f:.20f));
        c.DrawColoredPolygon(pts,A(col,alpha));
    }
    private static void Diamond(CanvasItem c,Vector2 p,float w,float h,Color light,Color dark,float alpha,float rot=0)
    {
        var u=V(rot-Mathf.Pi/2,h);var v=V(rot,w);
        c.DrawColoredPolygon([p+u,p+v,p-u,p-v],A(dark,alpha*.65f));
        c.DrawColoredPolygon([p+u,p+v,p-u,p],A(light,alpha*.80f));
        c.DrawPolyline([p+u,p+v,p-u,p-v,p+u],A(light,alpha),1.5f,true);
    }
    private static void Flash(CanvasItem c,Vector2 p,float r,Color col,float a)
    {
        if(a<=0 || r<1) return;
        for(int i=5;i>0;i--) c.DrawCircle(p,r*i/5,A(col,a*(6-i)*.042f),true,-1,true);
        Star(c,p,r*.85f,Colors.White,a*.68f);
    }
    public static void DrawLocal(CanvasItem c,string template,Vector2 position,Color primary,Color secondary,float t,float strength=1f)
    {
        t=Mathf.Clamp(t,0f,1f); strength=Mathf.Clamp(strength,0f,2f);
        float e=Envelope(t)*strength, h=Hit(t)*strength;
        if (e<=0 && h<=0) return;
        switch(template)
        {
            case "local_runes": LocalRunes(c,position,primary,secondary,t,e,h);break;
            case "local_crystal": LocalCrystal(c,position,primary,secondary,t,e,h);break;
            case "local_embers": LocalEmbers(c,position,primary,secondary,t,e,h);break;
            case "local_vines": LocalVines(c,position,primary,secondary,t,e,h);break;
            case "local_frost": LocalFrost(c,position,primary,secondary,t,e,h);break;
            case "local_clockwork": LocalClockwork(c,position,primary,secondary,t,e,h);break;
            case "local_shadow": LocalShadow(c,position,primary,secondary,t,e,h);break;
            case "local_star_rift": LocalRift(c,position,primary,secondary,t,e,h);break;
            case "local_holy": LocalHoly(c,position,primary,secondary,t,e,h);break;
            case "local_feathers": LocalFeathers(c,position,primary,secondary,t,e,h);break;
            case "local_ghost_gate": LocalGhost(c,position,primary,secondary,t,e,h);break;
            default: LocalRipple(c,position,primary,secondary,t,e,h);break;
        }
    }
    private static void LocalRipple(CanvasItem c,Vector2 p,Color a,Color b,float t,float e,float h)
    {
        float open=S(0,.43f,t), travel=S(.36f,.94f,t);
        var baseP=p+new Vector2(0,40);
        for(int j=0;j<3;j++)
        {
            float r=14+(29+j*19)*open+95*travel;
            Ring(c,baseP,r,j%2==0?a:b,e*(1-j*.20f),2.2f);
        }
        for(int i=0;i<14;i++)
        {
            var radial=V(i*Tau/14+t*.28f);
            var start=baseP+radial*(20+54*open);
            var end=start+radial*(6+46*travel);
            GlowLine(c,start,end,i%3==0?b:a,1.3f,e*(1-travel*.5f));
        }
        for(int i=0;i<7;i++)
        {
            float phase=i*.91f;
            var q=p+new Vector2(Mathf.Sin(phase)*46*(1-.45f*t),37-126*t+Mathf.Cos(phase)*12);
            Star(c,q,6+6*h,b,e*.85f);
        }
        Flash(c,p,77,a,h*.8f);
    }
    public static void DrawFull(CanvasItem c,string template,Vector2 viewport,Color primary,Color secondary,float t,float strength=1f)
    {
        t=Mathf.Clamp(t,0f,1f); strength=Mathf.Clamp(strength,0f,2f);
        if(viewport.X<2||viewport.Y<2)return;
        float e=Envelope(t)*strength, h=Hit(t)*strength;
        if(e<=0&&h<=0)return;
        switch(template)
        {
            case "full_rift": FullRift(c,viewport,primary,secondary,t,e,h);break;
            case "full_eclipse": FullEclipse(c,viewport,primary,secondary,t,e,h);break;
            case "full_cathedral": FullCathedral(c,viewport,primary,secondary,t,e,h);break;
            case "full_grimoire": FullGrimoire(c,viewport,primary,secondary,t,e,h);break;
            case "full_dragon_storm": FullDragon(c,viewport,primary,secondary,t,e,h);break;
            default: FullGate(c,viewport,primary,secondary,t,e,h);break;
        }
    }
    private static void Veil(CanvasItem c,Vector2 v,Color color,float alpha)
        => c.DrawRect(new Rect2(Vector2.Zero,v),A(color,alpha));
    private static void Arch(CanvasItem c,Vector2 mid,float w,float ht,Color col,float alpha,float thick)
    {
        Vector2[] points = [mid+new Vector2(-w*.5f,ht*.52f),mid+new Vector2(-w*.5f,-ht*.04f),
            mid+new Vector2(-w*.35f,-ht*.31f),mid+new Vector2(0,-ht*.63f),
            mid+new Vector2(w*.35f,-ht*.31f),mid+new Vector2(w*.5f,-ht*.04f),mid+new Vector2(w*.5f,ht*.52f)];
        c.DrawPolyline(points,A(col,alpha*.13f),thick*6,true);
        c.DrawPolyline(points,A(col,alpha*.35f),thick*2.5f,true);
        c.DrawPolyline(points,A(col,alpha),thick,true);
    }
    private static void FullGate(CanvasItem c,Vector2 v,Color a,Color b,float t,float e,float h)
    {
        float u=v.Y/720f;var p=v*.5f;float open=S(.17f,.50f,t), retreat=S(.54f,1,t);
        Veil(c,v,a.Darkened(.86f),.61f*e);
        float w=(190+180*open)*u, height=(380+110*open)*u;
        for(int i=0;i<3;i++)Arch(c,p,w+i*38*u,height+i*23*u,i==1?b:a,e*(1-i*.12f),3*u);
        for(int side=-1;side<=1;side+=2)
        {
            var edge=p+new Vector2(side*(w*.5f+35*u),0);
            GlowLine(c,edge+new Vector2(0,-210*u),edge+new Vector2(0,230*u),b,4*u,e);
            for(int k=0;k<6;k++)
            {
                var q=edge+new Vector2(side*k*18*u,(k-3)*45*u);
                Diamond(c,q,7*u,15*u,a,b,e*.85f);
            }
            float gap=w*.5f*open;
            var origin=p+new Vector2(side*gap,0);
            c.DrawColoredPolygon([origin+new Vector2(0,-height*.5f),origin+new Vector2(side*w*.5f,-height*.36f),
                origin+new Vector2(side*w*.5f,height*.40f),origin+new Vector2(0,height*.52f)],A(a,.19f*e*(1-retreat)));
        }
        for(int i=0;i<22;i++)
        {
            float x=(i-10.5f)*v.X/22; float y=v.Y;
            GlowLine(c,p+new Vector2(x*.09f,90*u),new Vector2(p.X+x,y),b,1.2f*u,e*.35f);
        }
        Ring(c,p+new Vector2(0,-.22f*height),45*u*(.7f+open),b,e,2.5f*u);
        Flash(c,p,190*u*(.4f+open),a,h);
    }

    // Glyphs are abstract invented marks, not fonts or static texture decals.
    private static void Glyph(CanvasItem c,Vector2 p,float size,float phase,Color col,float alpha)
    {
        var up=V(phase-Mathf.Pi/2,size); var right=up.Orthogonal()*.6f;
        GlowLine(c,p-up,p+up,col,1.6f,alpha);
        Line(c,p+up*.3f-right,p+up+right,A(col,alpha),1.5f);
        Line(c,p-up*.7f-right*.8f,p-up*.3f+right,A(col,alpha),1.5f);
        Line(c,p+right*.9f,p+up*.6f,A(col,alpha),1.3f);
    }
    private static void LocalRunes(CanvasItem c,Vector2 p,Color a,Color b,float t,float e,float h)
    {
        float r=33+43*S(0,.38f,t), spin=t*1.7f;
        Ring(c,p,r,a,e,1.8f,spin,Tau*S(0,.37f,t));
        Ring(c,p,r-13,b,e*.8f,1.4f,-spin,Tau);
        for(int i=0;i<10;i++)
        {
            float k=i*Tau/10+spin;
            Glyph(c,p+V(k,r+13),8,k+Mathf.Pi/2,i%2==0?a:b,e*.9f);
            if(i<5)GlowLine(c,p+V(k*2,r-21),p+V(k*2+Tau*.4f,r-21),b,1.4f,e*.65f);
        }
        Flash(c,p,58,b,h*.8f);
    }
    private static void LocalCrystal(CanvasItem c,Vector2 p,Color a,Color b,float t,float e,float h)
    {
        float rise=S(.04f,.39f,t), scatter=S(.45f,.92f,t);
        for(int i=0;i<9;i++)
        {
            float x=(i-4)*17f, y=38-50*rise+((i%3)-1)*9;
            var q=p+new Vector2(x*(1+scatter*.6f),y-38*scatter);
            float hh=10+(25+(i*19)%32)*rise*(1-.35f*scatter);
            Diamond(c,q,6+(i%4)*2,hh,i%2==0?a:b,a.Darkened(.48f),e,
                x*.008f+scatter*(i-4)*.08f);
            Star(c,q+new Vector2(0,-hh),5+4*h,b,e*.65f);
        }
        Flash(c,p+new Vector2(0,8),92,a,h*.65f);
    }
    private static void LocalEmbers(CanvasItem c,Vector2 p,Color a,Color b,float t,float e,float h)
    {
        for(int i=0;i<11;i++)
        {
            float q=i*Tau/11, len=36+84*S(.12f,.75f,t), bend=Mathf.Sin(q+t*2)*18;
            var root=p+V(q,23);
            var tip=p+V(q,len)+new Vector2(bend,-28*t);
            var lateral=(tip-root).Normalized().Orthogonal()*(8+(i%3)*3);
            c.DrawColoredPolygon([root-lateral,tip-lateral*.42f,tip+V(q,12),tip+lateral*.42f,root+lateral],A(a,.22f*e));
            GlowLine(c,root,tip,b,2.1f,e*.85f);
        }
        for(int i=0;i<24;i++)
        {
            float angle=i*2.39996f, r=(14+(i*27)%54)*(1+1.5f*t);
            var q=p+V(angle,r)+new Vector2(0,-76*t);
            var dir=V(angle,6+8*t)+new Vector2(0,-12);
            GlowLine(c,q-dir,q,i%3==0?b:a,1.4f,e);
        }
        Flash(c,p,110,b,h*.76f);
    }
    private static void Leaf(CanvasItem c,Vector2 p,Vector2 d,float size,Color a,Color b,float e)
    {
        var side=d.Orthogonal();
        c.DrawColoredPolygon([p,p+d*size*.62f+side*size*.24f,p+d*size,p+d*size*.58f-side*size*.22f],A(a,e*.77f));
        GlowLine(c,p,p+d*size,b,1f,e*.6f);
    }
    private static void LocalVines(CanvasItem c,Vector2 p,Color a,Color b,float t,float e,float h)
    {
        float grow=S(0,.48f,t);
        for(int side=-1;side<=1;side+=2)
        {
            var prev=p+new Vector2(side*9,59);
            int total=Mathf.Max(1,(int)(18*grow));
            for(int i=1;i<=total;i++)
            {
                float f=i/18f;
                var q=p+new Vector2(side*(9+50*f+17*Mathf.Sin(f*7+t*.2f)),59-142*f);
                GlowLine(c,prev,q,a,2.5f,e);
                if(i%3==0)Leaf(c,q,(q-prev).Normalized().Rotated(side*.8f),17,b,a,e);
                if(i%5==0)Star(c,q,6,b,h+e*.35f);
                prev=q;
            }
        }
        for(int i=0;i<8;i++)Leaf(c,p+V(i*Tau/8,28),V(i*Tau/8),31*grow,a,b,e*.82f);
    }
    private static void LocalFrost(CanvasItem c,Vector2 p,Color a,Color b,float t,float e,float h)
    {
        float grow=S(.03f,.43f,t), size=25+55*grow, rot=.13f*t;
        for(int i=0;i<6;i++)
        {
            float k=i*Tau/6+rot;var axis=V(k);var root=p+axis*8;
            GlowLine(c,root,p+axis*size,a,2.8f,e);
            for(int j=1;j<=3;j++)
            {
                var q=p+axis*size*(.3f+.16f*j);
                for(int side=-1;side<=1;side+=2)
                    GlowLine(c,q,q+V(k+side*1.08f,size*.18f),b,1.8f,e*.9f);
            }
            Diamond(c,p+axis*(size+9+40*S(.44f,.94f,t)),4,9,b,a,e,k);
        }
        Ring(c,p,(size+16)*(1+t*.22f),b,e*.65f,1.3f);
        Flash(c,p,66,b,h*.55f);
    }
    private static void Gear(CanvasItem c,Vector2 p,float r,float spin,int n,Color a,Color b,float e)
    {
        Ring(c,p,r*.68f,b,e*.70f,1.8f);
        Vector2[] teeth=new Vector2[n*4+1];
        for(int i=0;i<n*4;i++)teeth[i]=p+V(spin+i*Tau/(n*4),r*(i%4 is 1 or 2?1f:.84f));
        teeth[^1]=teeth[0];
        c.DrawPolyline(teeth,A(a,e*.9f),2.7f,true);
        for(int i=0;i<4;i++)GlowLine(c,p+V(spin+i*Tau/4,r*.2f),p+V(spin+i*Tau/4,r*.68f),b,2,e*.8f);
    }
    private static void LocalClockwork(CanvasItem c,Vector2 p,Color a,Color b,float t,float e,float h)
    {
        float lockIn=S(.03f,.40f,t), spin=2.1f*t;
        Gear(c,p,59,spin,14,a,b,e);Gear(c,p+new Vector2(-50,39)*(1.4f-.4f*lockIn),24,-spin*2,10,b,a,e);
        Gear(c,p+new Vector2(53,-34)*(1.4f-.4f*lockIn),26,-spin*1.8f,9,b,a,e);
        GlowLine(c,p,p+V(spin*3,43),b,3,e);GlowLine(c,p,p+V(-spin,29),a,2,e);
        for(int i=0;i<6;i++)Diamond(c,p+V(i*Tau/6+spin,72),4,8,a,b,e*.75f);
        Flash(c,p,45,b,h);
    }
    private static void LocalShadow(CanvasItem c,Vector2 p,Color a,Color b,float t,float e,float h)
    {
        float pull=S(0,.42f,t), spill=S(.44f,.94f,t);
        for(int i=0;i<6;i++)
        {
            float k=i*Tau/6+t*1.2f;
            Vector2[] path=new Vector2[19];
            for(int j=0;j<path.Length;j++)
            {
                float f=j/18f;
                path[j]=p+V(k+f*2.0f,(16+105*f)*(1-.44f*pull+.7f*spill));
            }
            c.DrawPolyline(path,A(a.Darkened(.80f),.65f*e),14,true);
            c.DrawPolyline(path,A(a,.53f*e),4,true);
            c.DrawPolyline(path,A(b,e*.70f),1.5f,true);
        }
        c.DrawCircle(p,29+24*pull,A(a.Darkened(.95f),.52f*e),true,-1,true);
        Ring(c,p,28+24*pull,b,e*.85f,2.1f,t*2,Tau*.7f);
        for(int i=0;i<13;i++)Star(c,p+V(i*2.3999f,(23+i*6)*(1+spill)),3+i%4,b,e*.7f);
        Flash(c,p,58,b,h*.7f);
    }
    private static void LocalRift(CanvasItem c,Vector2 p,Color a,Color b,float t,float e,float h)
    {
        float cut=S(0,.41f,t), split=(3+35*Hit(t))*cut;
        var axis=V(-.95f);var side=axis.Orthogonal();
        var top=p-axis*106*cut;var bottom=p+axis*106*cut;
        Vector2[] left=[top,p-axis*(49*cut)-side*(split*.7f),p+axis*(7*cut)-side*split,p+axis*(61*cut)-side*(11*cut),bottom];
        Vector2[] right=[top,p-axis*(49*cut)+side*(split*.7f),p+axis*(7*cut)+side*split,p+axis*(61*cut)+side*(11*cut),bottom];
        c.DrawColoredPolygon([left[0],left[1],left[2],left[3],left[4],right[3],right[2],right[1]],A(a.Darkened(.9f),e*.75f));
        c.DrawPolyline(left,A(a,e),3,true);c.DrawPolyline(right,A(b,e),3,true);
        for(int i=0;i<12;i++)Star(c,p+V(i*2.3999f,33+(i*23)%76+51*t),3+i%5,i%2==0?a:b,e*.85f);
        Flash(c,p,51,b,h);
    }
    private static void LocalHoly(CanvasItem c,Vector2 p,Color a,Color b,float t,float e,float h)
    {
        float grow=S(0,.32f,t);var top=p-new Vector2(0,135*grow);
        c.DrawColoredPolygon([top-new Vector2(12,0),top+new Vector2(12,0),p+new Vector2(47,42),p-new Vector2(47,-42)],A(a,.18f*e));
        GlowLine(c,top,p+new Vector2(0,47),b,5,e*.9f);
        GlowLine(c,p+new Vector2(-52,0),p+new Vector2(52,0),b,3,e*.85f);
        Ring(c,p+new Vector2(0,-35),45*grow,a,e,2.1f);
        for(int i=0;i<12;i++)GlowLine(c,p+V(i*Tau/12,35),p+V(i*Tau/12,57+24*t),a,1.7f,e*.7f);
        Flash(c,p,88,b,h*.92f);
    }
    private static void LocalFeathers(CanvasItem c,Vector2 p,Color a,Color b,float t,float e,float h)
    {
        float unfurl=S(0,.40f,t), fall=S(.54f,1,t);
        for(int side=-1;side<=1;side+=2)
        for(int i=0;i<7;i++)
        {
            var root=p+new Vector2(side*(12+i*7)*unfurl,32-i*8+40*fall);
            var tip=root+new Vector2(side*(47+11*i)*unfurl,-(36+i*4)*unfurl);
            var n=(tip-root).Normalized().Orthogonal()*(6+i*.5f);
            c.DrawColoredPolygon([root,root+(tip-root)*.46f+n,tip,root+(tip-root)*.62f-n],A(i%2==0?a:b,.80f*e));
            GlowLine(c,root,tip,b,1.2f,e*.75f);
            Star(c,tip,3+4*h,a,e*.7f);
        }
        Flash(c,p,65,b,h*.7f);
    }
    private static void LocalGhost(CanvasItem c,Vector2 p,Color a,Color b,float t,float e,float h)
    {
        float rise=S(.03f,.43f,t);
        Arch(c,p+new Vector2(0,9),65+31*rise,105+39*rise,a,e,3);
        Arch(c,p+new Vector2(0,9),83+30*rise,131+42*rise,b,e*.62f,1.8f);
        for(int side=-1;side<=1;side+=2)
        for(int i=0;i<5;i++)
        {
            var q=p+new Vector2(side*(34+i*9)+Mathf.Sin(t*4+i)*8,48-i*17-38*t);
            c.DrawCircle(q,14-i*1.2f,A(a,.08f*e),true,-1,true);
            GlowLine(c,q+new Vector2(0,9),q+new Vector2(side*5,-18),b,2,e*.52f);
        }
        Flash(c,p,63,b,h*.82f);
    }
    private static void FullRift(CanvasItem c,Vector2 v,Color a,Color b,float t,float e,float h)
    {
        var p=v*.5f;float u=v.Y/720, f=S(0,.45f,t), gap=(6+82*Hit(t))*u;
        Veil(c,v,a.Darkened(.91f),.65f*e);
        Vector2[] left=new Vector2[13],right=new Vector2[13];
        for(int i=0;i<13;i++)
        {
            float k=i/12f;var q=p+new Vector2((k-.5f)*v.X*.67f+Mathf.Sin(i*3.6f)*31*u*f,(k-.5f)*v.Y);
            left[i]=q-new Vector2(gap*Mathf.Sin(k*Mathf.Pi),0);
            right[i]=q+new Vector2(gap*Mathf.Sin(k*Mathf.Pi),0);
        }
        Vector2[] fill=new Vector2[24];for(int i=0;i<13;i++)fill[i]=left[i];for(int i=1;i<12;i++)fill[24-i]=right[i];
        c.DrawColoredPolygon(fill,A(a.Darkened(.95f),e*.88f));
        c.DrawPolyline(left,A(a,e*.25f),14*u,true);c.DrawPolyline(right,A(b,e*.25f),14*u,true);
        c.DrawPolyline(left,A(a,e),3*u,true);c.DrawPolyline(right,A(b,e),3*u,true);
        for(int i=1;i<12;i++)
        {
            var q=left[i];var d=new Vector2(-v.X*.16f,-46*u+((i*71)%94)*u);
            GlowLine(c,q,q+d,b,1.8f*u,e*.72f);GlowLine(c,right[i],right[i]-d,a,1.6f*u,e*.7f);
        }
        for(int i=0;i<33;i++){float k=i*2.3999f;var q=p+new Vector2(Mathf.Cos(k)*v.X*(.08f+i*.012f),Mathf.Sin(k)*v.Y*(.12f+i*.009f)); Star(c,q,(3+i%6)*u,i%3==0?a:b,e*.9f);}
        Flash(c,p,170*u,b,h*.95f);
    }
    private static void FullEclipse(CanvasItem c,Vector2 v,Color a,Color b,float t,float e,float h)
    {
        var p=new Vector2(v.X*.5f,v.Y*.41f);float u=v.Y/720, r=(66+103*S(0,.40f,t))*u;
        Veil(c,v,a.Darkened(.90f),.72f*e);
        for(int i=4;i>=1;i--)c.DrawCircle(p,r+i*14*u,A(a,e*.035f*(5-i)),true,-1,true);
        for(int i=0;i<32;i++)
        {
            float k=i*Tau/32+t*.45f;float len=(30+(i*17)%50)*u*(.7f+1.3f*h);
            var q=p+V(k,r);GlowLine(c,q,p+V(k+.08f,r+len),i%4==0?b:a,2.7f*u,e*.78f);
        }
        c.DrawCircle(p,r,A(a.Darkened(.97f),e*.96f),true,-1,true);
        Ring(c,p,r+1*u,b,e,3*u);Ring(c,p,r+8*u,a,e*.72f,1.8f*u);
        var moon=p+V(t*.85f-.5f,r*1.18f);Flash(c,moon,55*u,b,h*.9f);
        for(int i=0;i<18;i++)Star(c,p+V(i*Tau/18,r+93*u),5*u,b,e*.55f);
    }
    private static void FullCathedral(CanvasItem c,Vector2 v,Color a,Color b,float t,float e,float h)
    {
        float u=v.Y/720, reveal=S(0,.42f,t);var mid=v*.5f;
        Veil(c,v,a.Darkened(.85f),.60f*e);
        for(int side=-1;side<=1;side+=2)
        for(int i=0;i<3;i++)
        {
            float x=mid.X+side*(180+i*150)*u;var q=new Vector2(x,mid.Y);
            Arch(c,q,(94+15*i)*u,(350+26*i)*u,a,e*.65f,2.5f*u);
            c.DrawColoredPolygon([new(x-38*u,mid.Y-45*u),new(x,mid.Y-183*u),new(x+38*u,mid.Y-45*u),new(x,mid.Y+136*u)],A(b,e*.12f));
            GlowLine(c,new Vector2(x,mid.Y-175*u),new Vector2(x+side*80*u,v.Y),b,3*u,e*.42f);
            Diamond(c,q-new Vector2(0,75*u),18*u,35*u,b,a,e*.68f);
        }
        Arch(c,mid,(225+50*reveal)*u,440*u,a,e,4*u);
        var rose=mid-new Vector2(0,144*u);Ring(c,rose,76*u,b,e,3*u);
        for(int i=0;i<12;i++){var q=rose+V(i*Tau/12,48*u);Ring(c,q,25*u,i%2==0?a:b,e*.85f,2*u);GlowLine(c,rose,q,b,1.5f*u,e*.78f);}
        for(int i=0;i<9;i++){var top=mid-new Vector2((i-4)*23*u,175*u);var bottom=new Vector2(mid.X+(i-4)*71*u,v.Y);GlowLine(c,top,bottom,b,2.4f*u,e*.42f);}
        Flash(c,mid,180*u,b,h*.85f);
    }
    private static void FullGrimoire(CanvasItem c,Vector2 v,Color a,Color b,float t,float e,float h)
    {
        var p=v*.5f;float u=v.Y/720, open=S(.02f,.42f,t), width=(28+196*open)*u;
        Veil(c,v,a.Darkened(.91f),.56f*e);
        for(int side=-1;side<=1;side+=2)
        {
            var s=new Vector2(side,0);
            Vector2 spineTop=p-new Vector2(0,115*u), spineBot=p+new Vector2(0,133*u);
            Vector2 outerTop=spineTop+s*width-new Vector2(0,34*u*open);
            Vector2 outerBottom=spineBot+s*width+new Vector2(0,-27*u*open);
            c.DrawColoredPolygon([spineTop,outerTop,outerBottom,spineBot],A(a.Lightened(.62f),e*.43f));
            c.DrawPolyline([spineTop,outerTop,outerBottom,spineBot],A(b,e),3*u,true);
            for(int i=0;i<7;i++)
            {
                var q=p+new Vector2(side*width*.24f,(-90+i*30)*u);
                var z=p+new Vector2(side*width*.83f,(-112+i*30)*u);
                GlowLine(c,q,z,b,1.7f*u,e*.78f);
            }
            for(int i=0;i<6;i++)
            {
                float f=i/5f;var q=p+new Vector2(side*(width*.4f+f*140*u),(-80-140*f-70*t)*u);
                Glyph(c,q,13*u,side*.22f+t,b,e*.8f);
            }
        }
        Ring(c,p,145*u*a.A+.1f,b,e*.60f,2*u,0,Tau*open);
        Flash(c,p,100*u,b,h*.92f);
    }
    private static void FullDragon(CanvasItem c,Vector2 v,Color a,Color b,float t,float e,float h)
    {
        var p=v*.5f;float u=v.Y/720, surge=S(0,.46f,t);
        Veil(c,v,a.Darkened(.91f),.60f*e);
        // A segmented spectral serpentine silhouette curls around the field.
        Vector2[] spine=new Vector2[41];
        for(int i=0;i<spine.Length;i++)
        {
            float f=i/40f;float k=(-.52f+f*1.48f)*Tau+t*.35f;
            float r=(.26f+.19f*f)*v.Y;
            spine[i]=p+new Vector2(Mathf.Cos(k)*r*1.8f,Mathf.Sin(k)*r)*(0.7f+0.3f*surge);
        }
        for(int i=0;i<40;i++)
        {
            float w=(8+27*(i/40f))*u;GlowLine(c,spine[i],spine[i+1],a,w*.4f,e*.8f);
            if(i%3==0){var axis=(spine[i+1]-spine[i]).Normalized();var tip=spine[i]-axis*20*u+axis.Orthogonal()*36*u;
                c.DrawColoredPolygon([spine[i]-axis*6*u,tip,spine[i+1]],A(b,e*.68f));}
        }
        var head=spine[^1];var dir=(spine[^1]-spine[^2]).Normalized();var n=dir.Orthogonal();
        c.DrawColoredPolygon([head-dir*41*u+n*20*u,head+dir*33*u+n*17*u,head+dir*52*u,head+dir*26*u-n*18*u,head-dir*38*u-n*24*u],A(a,e*.8f));
        Diamond(c,head+dir*24*u+n*9*u,6*u,5*u,b,a,e);
        for(int side=-1;side<=1;side+=2)GlowLine(c,head-dir*12*u+n*side*18*u,head-dir*47*u+n*side*42*u,b,3*u,e);
        for(int i=0;i<24;i++)
        {
            float k=i*2.3999f;var q=p+new Vector2(Mathf.Cos(k)*v.X*.43f,Mathf.Sin(k)*v.Y*.47f);var z=q+V(k-.8f,60*u);
            GlowLine(c,q,z,i%3==0?b:a,1.9f*u,e*.75f);
        }
        Flash(c,p,177*u,b,h*.9f);
    }
}
