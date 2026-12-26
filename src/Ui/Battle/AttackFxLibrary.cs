using System;
using Godot;

namespace ShadowverseFan.Ui.Battle;

/// <summary>Time-parametric drawing only. Geometry uses the supplied attack endpoints.
/// No scene nodes, RNG, side effects, input or battle state.</summary>
internal static class AttackFxLibrary
{
    private const float Hit = .65f;
    private static float Clamp(float v) => Mathf.Clamp(v, 0f, 1f);
    private static float Ease(float v) { v = Clamp(v); return v * v * (3 - 2 * v); }
    private static float Phase(float t, float a, float b) => Clamp((t - a) / (b - a));
    private static Color Tint(Color c, float a) => new(c.R, c.G, c.B, c.A * Clamp(a));
    private static Color Shine(Color c) => c.Lightened(.65f);
    private static Vector2 Dir(Vector2 a, Vector2 b) => a.DistanceSquaredTo(b) > 1 ? (b - a).Normalized() : Vector2.Right;
    private static Vector2 Ortho(Vector2 d) => new(-d.Y, d.X);
    private static Vector2 V(float a) => new(Mathf.Cos(a), Mathf.Sin(a));

    public static void Draw(CanvasItem c, string template, Vector2 source, Vector2 target,
        Color primary, Color secondary, float t, float strength = 1f)
    {
        if (c == null || t <= 0 || t >= 1f || strength <= 0) return;
        t = Clamp(t);
        float z = Mathf.Clamp(strength, .35f, 2f);
        float s = source.DistanceTo(target);
        float scale = Mathf.Clamp(s / 250f, .65f, 1.2f) * z;
        switch (template)
        {
            case "throw_arrow": Throw(c, 0, source, target, primary, secondary, t, scale); break;
            case "throw_ice_lance": Throw(c, 1, source, target, primary, secondary, t, scale); break;
            case "throw_arcane_orb": Throw(c, 2, source, target, primary, secondary, t, scale); break;
            case "throw_rune_disc": Throw(c, 3, source, target, primary, secondary, t, scale); break;
            case "throw_fire_dart": Throw(c, 4, source, target, primary, secondary, t, scale); break;
            case "throw_magitek_bolt": Throw(c, 5, source, target, primary, secondary, t, scale); break;
            case "beam_holy": Beam(c, 0, source, target, primary, secondary, t, scale); break;
            case "beam_flame": Beam(c, 1, source, target, primary, secondary, t, scale); break;
            case "beam_lightning": Beam(c, 2, source, target, primary, secondary, t, scale); break;
            case "beam_frost": Beam(c, 3, source, target, primary, secondary, t, scale); break;
            case "beam_void": Beam(c, 4, source, target, primary, secondary, t, scale); break;
            case "beam_pulse": Beam(c, 5, source, target, primary, secondary, t, scale); break;
            case "fall_cross_slash": Fall(c, 0, source, target, primary, secondary, t, scale); break;
            case "fall_rune_burst": Fall(c, 1, source, target, primary, secondary, t, scale); break;
            case "fall_meteor": Fall(c, 2, source, target, primary, secondary, t, scale); break;
            case "fall_light_pillar": Fall(c, 3, source, target, primary, secondary, t, scale); break;
            case "fall_ice_shatter": Fall(c, 4, source, target, primary, secondary, t, scale); break;
            case "fall_thunder": Fall(c, 5, source, target, primary, secondary, t, scale); break;
            case "arc_blade": Arc(c, 0, source, target, primary, secondary, t, scale); break;
            case "arc_crescent": Arc(c, 1, source, target, primary, secondary, t, scale); break;
            case "arc_double_blades": Arc(c, 2, source, target, primary, secondary, t, scale); break;
            case "arc_wisp": Arc(c, 3, source, target, primary, secondary, t, scale); break;
            case "arc_comet": Arc(c, 4, source, target, primary, secondary, t, scale); break;
            case "arc_claw": Arc(c, 5, source, target, primary, secondary, t, scale); break;
            // Geometry fallback for the four new GPU silhouettes. Keep the
            // appropriate trajectory and a visible impact on headless/missing shader.
            case "throw_gravity_shard": Throw(c, 1, source, target, primary, secondary, t, scale); break;
            case "beam_solar_helix": Beam(c, 5, source, target, primary, secondary, t, scale); break;
            case "fall_prism_cage": Fall(c, 4, source, target, primary, secondary, t, scale); break;
            case "arc_vortex_scythe": Arc(c, 1, source, target, primary, secondary, t, scale); break;
            default: return;
        }
    }

    private static void Line(CanvasItem c, Vector2 a, Vector2 b, Color p, float w, float opacity = 1f)
    {
        if (a.DistanceSquaredTo(b) < .01f || opacity <= 0 || w <= 0) return;
        c.DrawLine(a, b, Tint(p, opacity), w, true);
    }

    private static void Streak(CanvasItem c, Vector2 a, Vector2 b, Color p, Color q, float w, float alpha)
    {
        Line(c, a, b, p, w * 3f, alpha * .15f);
        Line(c, a, b, p, w * 1.8f, alpha * .37f);
        Line(c, a, b, q, w, alpha * .95f);
        Line(c, a, b, Shine(q), Mathf.Max(1f, w * .3f), alpha);
    }

    private static void Ring(CanvasItem c, Vector2 p, float radius, Color color, float width, float alpha,
        float start = 0f, float extent = Mathf.Tau)
    {
        if (radius <= .1f || alpha <= 0) return;
        c.DrawArc(p, radius, start, start + extent, 40, Tint(color, alpha), width, true);
    }

    private static void Diamond(CanvasItem c, Vector2 p, Vector2 d, float length, float width, Color color, float alpha)
    {
        Vector2 n = Ortho(d);
        c.DrawColoredPolygon([p + d * length, p + n * width, p - d * length, p - n * width], Tint(color, alpha));
    }

    private static void Charge(CanvasItem c, Vector2 a, Vector2 d, Color p, Color q, float t, float z, float end)
    {
        if (t >= end) return;
        float u = Phase(t, 0, end);
        float alpha = Mathf.Sin(Mathf.Pi * u) * .9f;
        Vector2 center = a + d * (8 * z);
        Ring(c, center, (7f + 22f * (1-u)) * z, p, 1.5f * z, alpha * .65f);
        for (int i = 0; i < 6; ++i)
        {
            Vector2 v = V(i * Mathf.Tau / 6 + u * 1.4f);
            Line(c, center + v * (18f * (1-u) + 5f) * z, center + v * 4f * z, q, 1.3f * z, alpha);
        }
        Diamond(c, center, d, (3 + 6 * u) * z, 2 * z, Shine(q), alpha);
    }

    private static void Impact(CanvasItem c, Vector2 b, Vector2 d, Color p, Color q, float t, float z, int seed = 0)
    {
        if (t < Hit - .025f) return;
        float u = Phase(t, Hit - .025f, 1f);
        float alpha = (1-u) * (1-u);
        Ring(c, b, (3 + 36 * Ease(u)) * z, p, (3 - 1.9f * u) * z, alpha * .88f);
        if (u < .28f)
        {
            float f = 1 - u / .28f;
            Diamond(c, b, d, 20f * z * f, 5 * z * f, Shine(q), f * .85f);
            Diamond(c, b, Ortho(d), 13f * z * f, 3 * z * f, q, f * .75f);
        }
        for (int i = 0; i < 8; ++i)
        {
            float ang = i * Mathf.Tau / 8 + seed * .31f;
            Vector2 v = V(ang);
            float radius = (11 + i % 3 * 3 + 43 * u) * z;
            Line(c, b + v * radius, b + v * (radius + 7 * z * (1-u)), i % 2 == 0 ? p : q, 1.7f * z, alpha);
        }
    }

    private static Vector2 Flight(Vector2 a, Vector2 b, float u, float lift)
        => a.Lerp(b, Clamp(u)) + Vector2.Up * (Mathf.Sin(Mathf.Pi * Clamp(u)) * lift);

    // Two rim rings, a diffuse aura and a hot core. Used only where the template
    // depicts a spherical spell; all sizes evolve deterministically in time.
    private static void Orb(CanvasItem c, Vector2 pos, float r, Color p, Color q, float alpha)
    {
        c.DrawCircle(pos,r*1.65f,Tint(p,alpha*.16f),true,-1,true);
        c.DrawCircle(pos,r,Tint(p,alpha*.86f),true,-1,true);
        Ring(c,pos,r*.78f,q,1.5f,alpha*.86f);
        c.DrawCircle(pos-Vector2.One*r*.19f,r*.32f,Tint(Shine(q),alpha),true,-1,true);
    }

    private static void PolygonRing(CanvasItem c, Vector2 pos, int sides, float r,
        float angle, Color col, float width, float alpha)
    {
        for(int i=0;i<sides;++i)
            Line(c,pos+V(angle+i*Mathf.Tau/sides)*r,pos+V(angle+(i+1)*Mathf.Tau/sides)*r,col,width,alpha);
    }

    private static void Throw(CanvasItem c, int kind, Vector2 a, Vector2 b, Color p, Color q, float t, float z)
    {
        Charge(c, a, Dir(a,b), p,q,t,z,.22f);
        float u = Phase(t,.20f,Hit);
        if (t >= .2f && t <= Hit + .025f)
        {
            float lift = kind switch { 1 => 0, 2 => 18*z, 3 => 12*z, 4 => 34*z, 5 => 0, _ => 8*z };
            Vector2 pos = Flight(a,b,u,lift);
            Vector2 tail = Flight(a,b,Mathf.Max(0,u-.28f),lift);
            Vector2 d = u>.01f ? Dir(tail,pos) : Dir(a,b), n=Ortho(d);
            float fade = 1f - Phase(t,Hit,Hit+.025f);
            switch(kind)
            {
                case 0: // Arrow: sharpened head, shaft and two trailing flights.
                    Streak(c,tail,pos,p,q,3*z,fade);
                    Diamond(c,pos,d,11*z,3.6f*z,q,fade);
                    Line(c,pos-d*12*z,pos+d*11*z,Shine(q),1.5f*z,fade);
                    Line(c,pos-d*15*z+n*5*z,pos-d*9*z,p,1.7f*z,fade);
                    Line(c,pos-d*15*z-n*5*z,pos-d*9*z,p,1.7f*z,fade);
                    break;
                case 1: // Ice lance: broad faceted prism and loose ice slivers.
                    Streak(c,tail,pos,p,q,4*z,fade);
                    Vector2[] lance=[pos+d*13*z,pos+n*6*z-d*3*z,pos-d*17*z,pos-n*6*z-d*3*z];
                    c.DrawPolygon(lance,[Tint(Shine(q),fade),Tint(q,fade),Tint(p,fade*.6f),Tint(Shine(p),fade)]);
                    Line(c,lance[0],lance[2],Shine(q),1.5f*z,fade);
                    for(int i=0;i<4;i++)
                        Diamond(c,pos-d*(17+i*8)*z+n*Mathf.Sin(i*3.1f+u*7)*6*z,d,(4-i*.65f)*z,1.7f*z,p,fade*(1-i*.2f));
                    break;
                case 2: // Arcane orb: orbital beads and a curving dotted wake.
                    for(int i=1;i<=6;i++)
                    {
                        Vector2 trail=Flight(a,b,u-i*.047f,lift);
                        Orb(c,trail,(6-i*.65f)*z,p,q,fade*(1-i/7f)*.7f);
                    }
                    Orb(c,pos,10*z,p,q,fade);
                    Ring(c,pos,14*z,p,1.7f*z,fade,u*8,Mathf.Pi*1.6f);
                    for(int i=0;i<3;i++)
                        c.DrawCircle(pos+V(u*8+i*Mathf.Tau/3)*14*z,2*z,Tint(q,fade),true,-1,true);
                    break;
                case 3: // Rune disc: rotating thin seal, connected angular lattice.
                    PolygonRing(c,pos,6,13*z,u*9,p,2*z,fade);
                    Ring(c,pos,15*z,q,1.1f*z,fade, u*9,Mathf.Pi*1.8f);
                    PolygonRing(c,pos,3,9*z,-u*7,Shine(q),1.5f*z,fade);
                    for(int i=0;i<5;i++)
                        Ring(c,Flight(a,b,u-i*.05f,lift), (5+i)*z,p,1.1f*z,fade*(1-i/5f)*.6f);
                    break;
                case 4: // Fire dart: tapered flame teardrop and flickering tongues.
                    c.DrawColoredPolygon([pos+d*12*z,pos+n*6*z,pos-d*24*z+n*3*z,pos-d*14*z-n*6*z,pos-n*6*z],Tint(p,fade*.7f));
                    Diamond(c,pos+d*2*z,d,10*z,4*z,Shine(q),fade);
                    for(int i=0;i<5;i++)
                    {
                        Vector2 f=Flight(a,b,u-i*.045f,lift);
                        float bend=Mathf.Sin(t*25+i*2.2f);
                        Line(c,f+n*bend*5*z,f-d*(9+i)*z+n*bend*11*z,q,(3-i*.3f)*z,fade*(1-i/5f));
                    }
                    break;
                case 5: // Magitek bolt: three hard-edged segmented electrical rails.
                    for(int lane=-1;lane<=1;lane++)
                    {
                        Vector2 end=pos+n*lane*5*z;
                        Streak(c,end-d*(17+Mathf.Abs(lane)*7)*z,end,p,q,(lane==0?3:1.5f)*z,fade);
                        Diamond(c,end,d,5*z,1.8f*z,Shine(q),fade);
                    }
                    for(int i=0;i<3;i++)
                        PolygonRing(c,pos-d*(21+i*9)*z,4,(5+i*1.5f)*z,Mathf.Pi*.25f,p,1.3f*z,fade*(1-i/3f));
                    break;
            }
        }
        Impact(c,b,Dir(a,b),p,q,t,z,kind);
    }

    // Half-cell synthetic bend, deterministic across frames and anchored exactly at tip.
    private static Vector2 Jag(Vector2 a, Vector2 b, float u, int index, float wave, int count)
    {
        if(index==0 || index==count) return a.Lerp(b,u);
        Vector2 n=Ortho(Dir(a,b));
        return a.Lerp(b,u)+n*(Mathf.Sin(index*2.7f+wave*.8f)*.72f+Mathf.Sin(index*5.3f)*.28f)*wave;
    }

    private static void Beam(CanvasItem c, int kind, Vector2 a, Vector2 b, Color p, Color q, float t, float z)
    {
        Vector2 d = Dir(a,b), n = Ortho(d);
        Charge(c,a,d,p,q,t,z,.22f);
        if (t >= .22f && t < .88f)
        {
            float u = Ease(Phase(t,.22f,Hit));
            float alpha = Ease(Phase(t,.22f,.37f)) * (1 - Ease(Phase(t,.69f,.88f)));
            Vector2 tip = a.Lerp(b,u);
            switch(kind)
            {
                case 0:
                    Streak(c,a,tip,p,q,8*z,alpha);
                    Line(c,a+n*10*z,tip+n*4*z,p,1.9f*z,alpha*.75f);
                    Line(c,a-n*10*z,tip-n*4*z,p,1.9f*z,alpha*.75f);
                    for (int i = 1; i <= 4; ++i)
                        Ring(c,a.Lerp(tip,i/5f),(7+i%2*4)*z,q,1.2f*z,alpha*.55f,Mathf.Pi*.2f,Mathf.Pi*1.3f);
                    break;
                case 1: // Flame: flowing broad plume over a coherent central beam.
                    Streak(c,a,tip,p,q,11*z,alpha*.7f);
                    for(int i=0;i<9;i++)
                    {
                        float phase=Phase(t,.22f,Hit);
                        float x=(i+.5f)/9f;
                        Vector2 center=a.Lerp(tip,x);
                        float side=Mathf.Sin(i*2.43f+phase*8);
                        c.DrawColoredPolygon([center-d*17*z,center+n*side*18*z,center+d*15*z,center-n*side*5*z],Tint(i%2==0?p:q,alpha*.48f));
                        Streak(c,center-d*9*z+n*side*7*z,center+d*10*z,p,q,2.7f*z,alpha*.8f);
                    }
                    break;
                case 2: // Lightning: zigzag channels and short forked branches.
                    for(int i=0;i<11;i++)
                    {
                        Vector2 x=Jag(a,tip,i/11f,i,12*z,11), y=Jag(a,tip,(i+1)/11f,i+1,12*z,11);
                        Streak(c,x,y,p,Shine(q),3.4f*z,alpha);
                        if(i%3==0)
                            Line(c,x,x-d*10*z+n*(i%2==0?16:-16)*z,q,1.3f*z,alpha*.65f);
                    }
                    break;
                case 3: // Frost: angular crystal tunnel and sharp edge.
                    Streak(c,a,tip,p,q,5*z,alpha);
                    for(int i=1;i<=8;i++)
                    {
                        Vector2 v=a.Lerp(tip,i/9f);
                        Diamond(c,v,d,11*z,5.5f*z,p,alpha*.45f);
                        Line(c,v-n*(i%2==0?9:5)*z,v+d*8*z,q,1.7f*z,alpha);
                        Line(c,v+n*(i%2==0?9:5)*z,v+d*8*z,Shine(q),1.7f*z,alpha);
                    }
                    break;
                case 4: // Void: dark channel enclosed by bright, spiralling rims.
                    Line(c,a,tip,p.Darkened(.78f),17*z,alpha*.86f);
                    for(int side=-1;side<=1;side+=2)
                        for(int i=0;i<16;i++)
                        {
                            float u0=i/16f,u1=(i+1)/16f;
                            Vector2 x=a.Lerp(tip,u0)+n*side*Mathf.Sin(Mathf.Pi*u0)*(8+3*Mathf.Cos(u0*19-t*15))*z;
                            Vector2 y=a.Lerp(tip,u1)+n*side*Mathf.Sin(Mathf.Pi*u1)*(8+3*Mathf.Cos(u1*19-t*15))*z;
                            Streak(c,x,y,p,q,1.9f*z,alpha);
                        }
                    Ring(c,a,16*z,q,2*z,alpha*.82f);
                    break;
                case 5: // Pulse: discrete wave-packets with square crossbars.
                    Line(c,a,tip,p,3*z,alpha*.32f);
                    for(int i=1;i<=6;i++)
                    {
                        float f=i/6f;
                        Vector2 v=a.Lerp(tip,f);
                        float packet=.55f+.45f*Mathf.Sin(f*19-t*22);
                        Streak(c,v-d*8*z,v,p,q,4*z,alpha*packet);
                        Line(c,v-n*9*z,v+n*9*z,Shine(q),2*z,alpha*packet);
                        PolygonRing(c,v,4,9*z,Mathf.Pi*.25f,p,1.2f*z,alpha*packet);
                    }
                    break;
            }
        }
        Impact(c,b,d,p,q,t,z,kind+2);
    }

    private static void Fall(CanvasItem c, int kind, Vector2 a, Vector2 b, Color p, Color q, float t, float z)
    {
        Vector2 d=Dir(a,b);
        Charge(c,a,d,p,q,t,z,.18f);
        float u=Phase(t,.20f,Hit);
        if (t >= .20f && t < .84f)
        {
            float fade=1-Ease(Phase(t,Hit,.84f));
            Vector2 center=b+Vector2.Up*(120*z*(1-Ease(u)));
            float telegraph=fade*(.2f+.45f*u);
            Ring(c,b,21*z,p,1.8f*z,telegraph);
            switch(kind)
            {
                case 0:
                    for(int i=-1;i<=1;i+=2)
                    {
                        Vector2 axis=new Vector2(i*.74f,.67f).Normalized();
                        Streak(c,center-axis*37*z,center+axis*37*z,p,q,6*z,fade);
                    }
                    break;
                case 1: // Rune burst: descending rotating sigil and growing target stamp.
                    PolygonRing(c,center,6,20*z,u*4,p,3*z,fade);
                    PolygonRing(c,center,3,15*z,-u*6,q,2*z,fade);
                    Ring(c,b,(9+24*u)*z,q,1.7f*z,telegraph);
                    for(int i=0;i<6;i++)
                        Diamond(c,center+V(i*Mathf.Tau/6+u*4)*24*z,V(i*Mathf.Tau/6+u*4),3*z,2*z,Shine(q),fade);
                    break;
                case 2: // Meteor: oblique incandescent descent and embers.
                    center+=Vector2.Left*75*z*(1-Ease(u));
                    Vector2 down=new Vector2(.54f,.84f).Normalized();
                    Streak(c,center-down*70*z,center,p,q,11*z,fade*.85f);
                    Orb(c,center,15*z,p,q,fade);
                    for(int i=0;i<7;i++)
                    {
                        Vector2 v=center-down*(20+i*9)*z+Ortho(down)*Mathf.Sin(i*2.5f+u*8)*11*z;
                        Diamond(c,v,down,(3+i%3)*z,2*z,p,fade*(1-i/7f));
                    }
                    break;
                case 3: // Pillar: luminous vertical columns expanding to the target.
                    Vector2 top=b + Vector2.Up*142*z;
                    for(int i=-1;i<=1;i++)
                        Streak(c,top+Vector2.Right*i*12*z,center+Vector2.Right*i*4*z,p,q,(i==0?8:3)*z,fade*.86f);
                    Ring(c,b,(12+10*u)*z,q,1.9f*z,fade*.7f);
                    break;
                case 4: // Ice shatter: staggered spear tips converging on target.
                    for(int i=-2;i<=2;i++)
                    {
                        Vector2 x=center+Vector2.Right*i*12*z*(1-Ease(u));
                        Vector2 v=new Vector2(i*.16f+.06f,1).Normalized();
                        Diamond(c,x,v,(21-Mathf.Abs(i)*3)*z,(4+Mathf.Abs(i))*z,p,fade);
                        Line(c,x-v*17*z,x+v*18*z,Shine(q),1.6f*z,fade);
                    }
                    break;
                case 5: // Thunder: broken main channel, lateral branches at fixed vertices.
                    Vector2 from=b+Vector2.Up*148*z;
                    for(int i=0;i<8;i++)
                    {
                        Vector2 x=Jag(from,center,i/8f,i,11*z,8),y=Jag(from,center,(i+1)/8f,i+1,11*z,8);
                        Streak(c,x,y,p,q,4*z,fade);
                        if(i%2==0) Line(c,x,x+new Vector2((i%4==0?-16:16)*z,-9*z),Shine(q),1.5f*z,fade*.7f);
                    }
                    break;
            }
        }
        Impact(c,b,d,p,q,t,z,kind+4);
        if(kind==4 && t>=Hit)
            for(int i=0;i<6;i++)
            {
                float age=Phase(t,Hit,1f);Vector2 v=V(i*Mathf.Tau/6+.3f);
                Diamond(c,b+v*(9+29*age)*z,v,(6-4*age)*z,2*z,q,1-age);
            }
    }

    private static void BladeSweep(CanvasItem c,Vector2 pos,Vector2 d,Color p,Color q,float length,float lift,float width,float alpha)
    {
        for(int i=1;i<=12;i++)
        {
            float k0=(i-1)/12f,k1=i/12f;
            Vector2 p0=pos+d*((k0-.5f)*length)+Ortho(d)*(Mathf.Sin(Mathf.Pi*k0)*lift);
            Vector2 p1=pos+d*((k1-.5f)*length)+Ortho(d)*(Mathf.Sin(Mathf.Pi*k1)*lift);
            Streak(c,p0,p1,p,q,width*Mathf.Sin(Mathf.Pi*(k0+k1)*.5f),alpha);
        }
    }

    private static void Arc(CanvasItem c, int kind, Vector2 a, Vector2 b, Color p, Color q, float t, float z)
    {
        Vector2 d=Dir(a,b), n=Ortho(d);
        Charge(c,a,d,p,q,t,z,.2f);
        if(t>=.2f && t < .87f)
        {
            float u=Ease(Phase(t,.20f,Hit));
            float alpha=1-Ease(Phase(t,Hit,.87f));
            Vector2 pos=Flight(a,b,u,27*z);
            switch(kind)
            {
                case 0: BladeSweep(c,pos,d,p,q,65*z,19*z,3.2f*z,alpha);break;
                case 1: // Crescent: widening arc with a second fine, luminous edge.
                    BladeSweep(c,pos,d,p,q,76*z,27*z,4*z,alpha);
                    BladeSweep(c,pos-n*4*z,d,q,Shine(p),64*z,18*z,1.3f*z,alpha*.82f);
                    break;
                case 2: // Double blades: mirrored opposing sweeps meeting at target.
                    BladeSweep(c,pos+n*8*z,d,p,q,57*z,17*z,3*z,alpha);
                    BladeSweep(c,pos-n*8*z,d,p,q,57*z,-17*z,3*z,alpha);
                    break;
                case 3: // Wisp: sinuous trailing magical ribbon with fading beadlets.
                    for(int i=0;i<12;i++)
                    {
                        float x0=Mathf.Max(0,u-i*.035f),x1=Mathf.Max(0,u-(i+1)*.035f);
                        Vector2 k0=Flight(a,b,x0,32*z)+n*Mathf.Sin(x0*17)*7*z*Mathf.Sin(Mathf.Pi*x0);
                        Vector2 k1=Flight(a,b,x1,32*z)+n*Mathf.Sin(x1*17)*7*z*Mathf.Sin(Mathf.Pi*x1);
                        Streak(c,k0,k1,p,q,(3.5f-i*.21f)*z,alpha*(1-i/12f));
                    }
                    Orb(c,Flight(a,b,u,32*z)+n*Mathf.Sin(u*17)*7*z*Mathf.Sin(Mathf.Pi*u),5*z,p,q,alpha);
                    break;
                case 4: // Comet: wider bowed trail, dense core and fading star shards.
                    for(int i=0;i<10;i++)
                    {
                        Vector2 k0=Flight(a,b,Mathf.Max(0,u-i*.05f),50*z);
                        Vector2 k1=Flight(a,b,Mathf.Max(0,u-(i+1)*.05f),50*z);
                        Streak(c,k1,k0,p,q,(6-i*.42f)*z,alpha*(1-i/10f));
                    }
                    Orb(c,Flight(a,b,u,50*z),8*z,p,q,alpha);
                    for(int i=1;i<=4;i++)
                    {
                        Vector2 spark=Flight(a,b,Mathf.Max(0,u-i*.08f),50*z)+n*Mathf.Sin(i*2.4f)*8*z;
                        Diamond(c,spark,d,(4-i*.4f)*z,1.5f*z,q,alpha*(1-i/5f));
                    }
                    break;
                case 5: // Claw: three staggered rising slashes of contrasting lengths.
                    for(int i=-1;i<=1;i++)
                        BladeSweep(c,pos+n*i*10*z-d*Mathf.Abs(i)*6*z,d,p,q,
                            (65-Mathf.Abs(i)*12)*z, (15+Mathf.Abs(i)*4)*z, (i==0?3.8f:2.8f)*z,alpha);
                    break;
            }
        }
        Impact(c,b,d,p,q,t,z,kind+6);
    }
}
