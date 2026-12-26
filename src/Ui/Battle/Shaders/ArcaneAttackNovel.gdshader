shader_type canvas_item;
render_mode unshaded, blend_add;

// Four original attack-only silhouettes. Stable 8-bit instance index, one
// shared 128-quad mesh. No texture dependency and no extra attack clock.
uniform vec2 source_px;
uniform vec2 target_px;
uniform float phase : hint_range(0.0,1.0) = 0.0;
uniform float strength : hint_range(0.0,2.0) = 1.0;
uniform int kind = 37;
uniform int tier = 0;
uniform vec4 primary : source_color = vec4(.25,.85,1.0,1.0);
uniform vec4 secondary : source_color = vec4(1.0,.85,.45,1.0);
const float PI0=3.141592654;
const float TAU0=6.283185307;
const float HIT=.65;
varying float v_alpha;
varying float v_role;
varying float v_seed;
varying float v_tone;
varying float v_age;
varying float v_variant;

float sat(float x){return clamp(x,0.0,1.0);}
float u01(float t,float a,float b){return sat((t-a)/max(.0001,b-a));}
float smooth01(float x){x=sat(x);return x*x*(3.0-2.0*x);}
float out3(float x){return 1.0-pow(1.0-sat(x),3.0);}
float env(float t,float a,float b,float c,float d){return smoothstep(a,b,t)*(1.0-smoothstep(c,d,t));}
float rnd(float x){return fract(sin(x*91.3458+17.37)*43758.5453);}
vec2 uvec(float a){return vec2(cos(a),sin(a));}
vec2 perp(vec2 d){return vec2(-d.y,d.x);}
vec2 turn2(vec2 p,float a){float c=cos(a),s=sin(a);return vec2(c*p.x-s*p.y,s*p.x+c*p.y);}
vec2 direction(vec2 a,vec2 b){vec2 v=b-a;return length(v)>.1?normalize(v):vec2(1.0,0.0);}
vec2 flight(float f,float lift){f=sat(f);return mix(source_px,target_px,f)+perp(direction(source_px,target_px))*sin(PI0*f)*lift;}
vec2 tangent(float f,float lift){return direction(flight(max(0.0,f-.026),lift),flight(min(1.0,f+.026),lift));}
vec2 helix(float f,float side,float t,float scale){
    f=sat(f);
    vec2 d=direction(source_px,target_px);
    float width=24.0*scale*sin(PI0*f);
    return mix(source_px,target_px,f)+perp(d)*side*width*sin(f*TAU0*1.5-t*16.0);
}
vec2 cage(float t,float lane,float scale){
    float f=pow(u01(t,.20+.026*abs(lane),HIT),1.5);
    return target_px+vec2(lane*(32.0+43.0*(1.0-f)),-(170.0+15.0*(1.0-abs(lane)))*(1.0-f))*scale;
}

void vertex(){
    float id=floor(INSTANCE_CUSTOM.r*255.0+.5);
    float k=rnd(id+3.0),h=rnd(id+27.0),j=rnd(id+59.0);
    float t=phase,z=clamp(strength,.30,1.95);
    float dist=length(target_px-source_px);
    float s=clamp(dist/260.0,.74,1.16)*z;
    float a=0.0,role=0.0,tone=k,ang=0.0,age=0.0,variant=0.0;
    vec2 p=target_px,dim=vec2(0.0);
    vec2 d=direction(source_px,target_px),n=perp(d);
    float theta=atan(d.y,d.x);
    float hitAge=u01(t,HIT,1.0),coast=out3(hitAge);
    if(kind==37){
        // Gravity crystal: dense pointed gemstone, orbital satellites pulled
        // inwards during flight, then a forward fan of actual hard shards.
        float f=pow(u01(t,.205,HIT),1.22);
        float lift=28.0*s;
        vec2 v=tangent(f,lift);
        vec2 head=flight(f,lift);
        float live=env(t,.14,.26,HIT,HIT+.090);
        if(id==0.0){
            dim=vec2(133.0,75.0)*s*(.82+.18*f);
            p=head-v*dim.x*.30;ang=atan(v.y,v.x);
            role=1.0;tone=.31;a=live*.94;age=f;
        }else if(id==1.0){
            // Shearing gravity halo, not a radial white disk.
            p=head-v*24.0*s;dim=vec2(97.0,112.0)*s;ang=atan(v.y,v.x)+.20;
            role=2.0;tone=.73;a=live*.61;age=f;
        }else if(id>=2.0&&id<10.0){
            float orbit=(id-2.0)*TAU0/8.0+t*13.6;
            float radius=(34.0-17.0*f+8.0*j)*s;
            p=head-v*(32.0+16.0*k)*s+v*cos(orbit)*radius+perp(v)*sin(orbit)*radius;
            dim=vec2(14.0+14.0*h,8.0+8.0*j)*s;ang=orbit+atan(v.y,v.x);
            role=3.0;tone=.20+.61*k;a=live*(.46+.31*h);age=f;
        }else if(id>=10.0&&id<45.0){
            float lag=.032+.33*k;
            float trail=max(0.0,f-lag);
            vec2 tv=tangent(trail,lift);
            float swirl=sin(k*TAU0+t*16.0+trail*7.0)*(6.0+31.0*lag)*s;
            p=flight(trail,lift)-tv*11.0*s+perp(tv)*swirl;
            dim=(id<24.0?vec2(12.0+17.0*j,5.0+9.0*h):vec2(14.0+33.0*j,3.0+4.0*h))*s;
            ang=atan(tv.y,tv.x)+.35*sin(k*TAU0+t*14.0);
            role=id<24.0?3.0:4.0;tone=.19+.62*j;
            a=env(t,.20,.32,HIT+.027,HIT+.19)*(.28+.46*h)*(1.0-.55*lag)*smoothstep(lag,lag+.045,f);age=lag;
        }else if(id>=48.0&&id<96.0){
            float born=HIT+.040*k,u=u01(t,born,1.0),e=out3(u);
            float side=mod(id,2.0)<.5?-1.0:1.0;
            vec2 axis=turn2(d,id<76.0?(h-.5)*.88:side*(.68+.8*h));
            p=target_px+axis*(7.0+(41.0+77.0*j)*e)*s+vec2(0.0,9.0*u*u*s);
            dim=vec2(10.0+26.0*h,4.0+9.0*k)*s*(1.0-.53*u);
            ang=atan(axis.y,axis.x)+u*(j-.5);role=3.0;tone=.22+.66*j;
            a=env(t,born,born+.023,.80,1.0)*pow(1.0-u,.60)*(.40+.47*j);age=u;
        }else if(id==96.0||id==97.0){
            float born=HIT+(id==96.0?0.0:.045),u=u01(t,born,1.0),e=out3(u);
            p=target_px+d*9.0*e*s;dim=vec2(54.0+97.0*e,39.0+78.0*e)*s;
            role=8.0;tone=id==96.0?.25:.81;ang=theta;
            a=env(t,born,born+.021,.82,1.0)*pow(1.0-u,.58)*.63;age=u;variant=0.0;
        }else if(id>=100.0&&id<116.0){
            float draw=smooth01(u01(t,.02,.22));
            float orbit=k*TAU0+t*9.0;
            p=source_px+uvec(orbit)*(17.0+35.0*(1.0-draw)*h)*s;
            dim=vec2(9.0+13.0*j,4.0+5.0*h)*s;ang=orbit;
            role=3.0;tone=.38+.44*k;a=env(t,.018,.10,.20,.30)*(.43+.31*h);
        }
    }else if(kind==38){
        // Solar helix: separate positive/negative plasma lanes, interweaving
        // along the real ray. Instanced short segments retain a readable core.
        float reach=out3(u01(t,.21,HIT));
        float live=env(t,.18,.30,.73,.86);
        float compress=smooth01(u01(t,.52,HIT));
        if(id<32.0){
            float strand=mod(id,2.0)<.5?-1.0:1.0;
            float segment=floor(id/2.0);
            float a0=segment/16.0;
            float a1=min(reach,(segment+1.08)/16.0);
            float seg=max(0.0,a1-a0);
            // Tighten the braided field around contact instead of expanding
            // to an opaque tube. The target and source are exact endpoints.
            float hs=s*(1.0-.20*compress);
            vec2 p0=helix(a0,strand,t,hs),p1=helix(max(a0,a1),strand,t,hs);
            p=(p0+p1)*.5;
            vec2 v=direction(p0,p1);ang=atan(v.y,v.x);
            dim=vec2(min(116.0,max(1.0,length(p1-p0)+11.0*s)),(14.0+11.0*(1.0-compress))*s);
            role=5.0;tone=strand<0.0?.20:.78;age=a0;
            a=live*smoothstep(.0,.017,seg)*.83;
        }else if(id>=32.0&&id<56.0){
            float strand=mod(id,2.0)<.5?-1.0:1.0;
            float x=fract(k+t*(1.45+1.10*h))*reach;
            vec2 v=direction(helix(max(0.0,x-.018),strand,t,s),helix(min(1.0,x+.018),strand,t,s));
            p=helix(x,strand,t,s)+perp(v)*(h-.5)*18.0*s;
            dim=vec2(13.0+26.0*j,3.0+6.0*h)*s;ang=atan(v.y,v.x);
            role=4.0;tone=strand<0.0?.24:.77;a=live*(.37+.40*j)*smoothstep(.01,.13,reach);age=x;
        }else if(id>=56.0&&id<64.0){
            // Compact emitting corona at source and compressed target focus.
            bool targetSide=id>=60.0;
            float open=targetSide?reach:1.0;
            p=targetSide?target_px:source_px;
            dim=vec2(57.0+12.0*j,41.0+19.0*h)*s;ang=theta+id*PI0*.25;
            role=6.0;tone=targetSide?.77:.23;
            a=(targetSide?env(t,.43,.62,.73,.86):env(t,.025,.18,.39,.65))*(.20+.33*j)*open;
        }else if(id>=64.0&&id<106.0){
            float born=HIT+.055*k,u=u01(t,born,1.0),e=out3(u);
            float side=mod(id,2.0)<.5?-1.0:1.0;
            vec2 v=turn2(id<84.0?d:-d,side*(.26+.62*h));
            p=target_px+v*(5.0+(32.0+64.0*j)*e)*s;
            dim=vec2(11.0+27.0*j,2.0+5.0*h)*s*(1.0-.58*u);ang=atan(v.y,v.x);
            role=4.0;tone=side<0.0?.25:.80;
            a=env(t,born,born+.020,.79,1.0)*pow(1.0-u,.58)*(.36+.53*h);age=u;
        }else if(id==106.0||id==107.0){
            float born=HIT+(id==106.0?0.0:.040),u=u01(t,born,1.0),e=out3(u);
            p=target_px+d*5.0*e*s;dim=vec2(31.0+56.0*e,58.0+73.0*e)*s;ang=theta;
            role=8.0;variant=1.0;tone=id==106.0?.80:.21;
            a=env(t,born,born+.023,.81,1.0)*pow(1.0-u,.62)*.68;age=u;
        }
    }else if(kind==39){
        // Prism cage: three upright refracting columns descend over the
        // target. The side pillars narrow into a cage; no caster projectile.
        float shrink=out3(hitAge);
        float glow=env(t,.09,.28,HIT+.010,HIT+.14);
        if(id<3.0){
            float lane=id-1.0;vec2 point=cage(t,lane,s);
            float f=pow(u01(t,.20+.026*abs(lane),HIT),1.5);
            float collapse=1.0-.47*shrink;
            dim=vec2((lane==0.0?151.0:130.0)*collapse,(lane==0.0?70.0:55.0)*(1.0-.15*shrink))*s;
            p=point-vec2(0.0,dim.x*.27);
            ang=PI0*.5+lane*.105*(1.0-f);
            role=7.0;variant=abs(lane);tone=lane<0.0?.22:lane>0.0?.79:.49;
            a=glow*.98;age=f;
        }else if(id>=3.0&&id<9.0){
            // Thin diagonal refraction links between the moving pillars.
            float f0=mod(id-3.0,3.0)-1.0;
            float f1=f0<1.0?f0+1.0:-1.0;
            vec2 a0=cage(t,f0,s)-vec2(0.0,(20.0+18.0*k)*s);
            vec2 a1=cage(t,f1,s)-vec2(0.0,(79.0-19.0*j)*s);
            vec2 v=direction(a0,a1);p=(a0+a1)*.5;
            dim=vec2(length(a1-a0)+6.0*s,8.0+5.0*h*s);ang=atan(v.y,v.x);
            role=4.0;tone=.43+.36*k;a=env(t,.26,.43,HIT,HIT+.105)*.51;
        }else if(id==9.0||id==10.0){
            p=target_px;float lock=smooth01(u01(t,.07,HIT));
            dim=vec2(145.0-35.0*lock,63.0-12.0*lock)*s;ang=id==9.0?.15:-.18;
            role=8.0;variant=2.0;tone=id==9.0?.30:.80;age=lock;
            a=env(t,.025,.15,.60,HIT+.055)*.50;
        }else if(id>=11.0&&id<45.0){
            float lane=mod(id,3.0)-1.0;
            float f=u01(t,.17,HIT),lag=.040+.16*k;
            vec2 point=cage(max(.0,t-lag),lane,s);
            p=point+vec2((h-.5)*18.0,-(15.0+38.0*j))*s;
            dim=vec2(13.0+20.0*j,5.0+7.0*h)*s;ang=PI0*.5+(k-.5)*.38;
            role=id<30.0?3.0:4.0;tone=.18+.66*j;
            a=env(t,.20,.35,HIT+.025,HIT+.15)*(.30+.44*h)*smoothstep(.03,.22,f);age=f;
        }else if(id>=48.0&&id<102.0){
            float born=HIT+.045*k,u=u01(t,born,1.0),e=out3(u);
            float side=mod(id,2.0)<.5?-1.0:1.0;
            float lane=mod(id,3.0)-1.0;
            vec2 v=normalize(vec2(side*(.31+1.02*h),-(.55+.90*j)));
            p=target_px+vec2(lane*17.0*s,0.0)+v*(7.0+(38.0+72.0*j)*e)*s+vec2(0.0,8.0*u*u*s);
            dim=vec2(11.0+21.0*h,5.0+10.0*k)*s*(1.0-.56*u);
            ang=atan(v.y,v.x)+u*(h-.5);role=id<87.0?3.0:4.0;tone=.19+.73*j;
            a=env(t,born,born+.027,.80,1.0)*pow(1.0-u,.61)*(.37+.50*k);age=u;
        }else if(id==102.0||id==103.0){
            float born=HIT+(id==102.0?0.0:.047),u=u01(t,born,1.0),e=out3(u);
            p=target_px;dim=vec2(71.0+93.0*e,35.0+43.0*e)*s;
            role=8.0;variant=2.0;ang=id==102.0?.04:-.22;tone=id==102.0?.25:.77;
            a=env(t,born,born+.022,.81,1.0)*pow(1.0-u,.60)*.62;age=u;
        }
    }else if(kind==40){
        // Vortex scythe: spinning broad crescent in a strong curved sweep,
        // distinct inner hooked blade and wind-shear ribbons that lag behind.
        float f=smooth01(u01(t,.19,HIT));
        float lift=104.0*s;
        vec2 head=flight(f,lift),v=tangent(f,lift);
        float live=env(t,.14,.26,HIT+.012,HIT+.105);
        if(id==0.0||id==1.0){
            bool main=id==0.0;
            float lag=main?.0:.052;
            float u=max(0.0,f-lag);
            vec2 av=tangent(u,lift);
            p=flight(u,lift)-av*(main?18.0:23.0)*s+perp(av)*(main?0.0:-8.0*s);
            dim=(main?vec2(154.0,113.0):vec2(120.0,84.0))*s;
            // Blade rotates through its sweep, but the leading edge remains
            // aimed at the real target when contact phase arrives.
            ang=atan(av.y,av.x)+(main?-.72:.78)*(1.0-u);
            role=9.0;variant=main?0.0:1.0;tone=main?.22:.75;age=u;
            a=live*(main?.91:.67);
        }else if(id>=2.0&&id<45.0){
            float lag=.025+.34*k;
            if(id<8.0)lag=.028+.045*(id-2.0);
            float u=max(0.0,f-lag);
            vec2 tv=tangent(u,lift);
            float curl=sin(u*PI0*1.7+t*8.0+k*TAU0)*(8.0+24.0*lag)*s;
            p=flight(u,lift)+perp(tv)*(curl+(h-.5)*29.0*s);
            dim=(id<8.0?vec2(72.0-6.0*id,12.0+9.0*h):vec2(12.0+29.0*j,3.0+5.0*h))*s;
            ang=atan(tv.y,tv.x)+.19*sin(k*TAU0+t*9.0);
            role=id<8.0?10.0:4.0;tone=.19+.68*j;age=lag;
            a=env(t,.20,.28,HIT+.04,HIT+.20)*(.35+.43*h)*(1.0-.63*lag)*smoothstep(lag,lag+.05,f);
        }else if(id>=48.0&&id<99.0){
            float born=HIT+.036*k,u=u01(t,born,1.0),e=out3(u);
            vec2 endDir=tangent(1.0,lift);
            float side=mod(id,2.0)<.5?-1.0:1.0;
            float angle=side*(.20+.65*h)+(id<73.0?0.0:side*.72);
            vec2 tv=turn2(endDir,angle);
            p=target_px+tv*(6.0+(38.0+75.0*j)*e)*s+perp(tv)*side*12.0*sin(PI0*u)*s;
            dim=(id<82.0?vec2(15.0+29.0*h,2.0+5.0*j):vec2(7.0+14.0*j,4.0+6.0*h))*s*(1.0-.55*u);
            ang=atan(tv.y,tv.x)+side*u*.24;role=id<82.0?4.0:3.0;tone=.20+.64*h;
            a=env(t,born,born+.023,.80,1.0)*pow(1.0-u,.60)*(.40+.48*k);age=u;
        }else if(id==99.0||id==100.0){
            float born=HIT+(id==99.0?0.0:.038),u=u01(t,born,1.0),e=out3(u);
            vec2 tv=tangent(1.0,lift);
            p=target_px+tv*11.0*e*s;dim=vec2(87.0+75.0*e,38.0+48.0*e)*s;
            ang=atan(tv.y,tv.x)+(id==99.0?-.10:.19);role=8.0;variant=3.0;
            tone=id==99.0?.26:.79;a=env(t,born,born+.024,.82,1.0)*pow(1.0-u,.58)*.67;age=u;
        }else if(id>=104.0&&id<120.0){
            float u=smooth01(u01(t,.02,.19)),x=k*TAU0+t*10.0;
            p=source_px+uvec(x)*(20.0+42.0*(1.0-u)*h)*s;
            dim=vec2(10.0+17.0*j,3.0+4.0*h)*s;ang=x+PI0*.5;
            role=4.0;tone=.23+.53*k;a=env(t,.018,.10,.18,.28)*(.28+.46*h);
        }
    }
    // Previously unused 120..127: chromatic material-specific impact volume.
    // It persists after the fast strike contact, without extending the cast.
    if(id>=120.0&&kind>=37&&kind<=40){
        float rank=id-120.0,side=mod(rank,2.0)<.5?-1.0:1.0;
        float born=HIT+.004*rank,u=u01(t,born,1.0),e=out3(u);
        vec2 axis=d;
        if(kind==37){
            axis=turn2(d,(rank-3.5)*.27);
            dim=vec2(69.0+56.0*e,54.0+36.0*e)*s;
        }else if(kind==38){
            axis=turn2(d,side*(rank<4.0?.42:1.08));
            dim=vec2(64.0+57.0*e,51.0+47.0*e)*s;
        }else if(kind==39){
            axis=normalize(vec2(side*(.32+.19*rank),-(.88+.07*rank)));
            dim=vec2(75.0+52.0*e,56.0+41.0*e)*s;
        }else{
            axis=turn2(tangent(1.0,104.0*s),(rank-3.5)*.20);
            dim=vec2(90.0+66.0*e,39.0+29.0*e)*s;
        }
        p=target_px+axis*(rank<2.0?4.0+8.0*e:8.0+(22.0+rank*5.0)*e)*s;
        ang=atan(axis.y,axis.x);role=11.0;variant=float(kind-37);tone=.15+.10*rank;age=u;
        a=env(t,born,born+.014,.84,1.0)*(rank<2.0?.58:.43);
    }
    v_alpha=a;v_role=role;v_seed=k;v_tone=tone;v_age=age;v_variant=variant;
    VERTEX=p+turn2(VERTEX*dim*step(.002,a),ang);
}

float hash2(vec2 p){return fract(sin(dot(p,vec2(127.1,311.7)))*43758.5453);}
float noise2(vec2 p){vec2 i=floor(p),f=fract(p);f=f*f*(3.0-2.0*f);
    return mix(mix(hash2(i),hash2(i+vec2(1.0,0.0)),f.x),mix(hash2(i+vec2(0.0,1.0)),hash2(i+vec2(1.0,1.0)),f.x),f.y);}
float soft(float x,float w){return exp(-x*x/max(.00001,w*w));}
float taper(float f){return smoothstep(0.0,.08,f)*(1.0-smoothstep(.88,1.0,f));}

void fragment(){
    if(v_alpha<=.002)discard;
    vec2 q=UV*2.0-1.0;
    float f=UV.x,t=phase;
    float mask=0.0,hot=0.0,tone=v_tone;
    if(v_role==1.0){
        // Asymmetric faceted gravity stone, broad dark-purple/colored planes
        // contrasted with sharp bright refraction seams and pointed nose.
        float bound=abs(q.x+.04)*.82+abs(q.y)*1.29;
        if(bound>=1.0)discard;
        float shell=1.0-smoothstep(.83,1.0,bound);
        float tex=noise2(q*vec2(8.0,13.0)+vec2(v_seed,t*1.4));
        float facetA=soft(q.y-.38*q.x-.08,.038);
        float facetB=soft(q.y+.37*q.x+.07,.043);
        float fault=soft(q.x+.25+.27*q.y,.030);
        float ridge=soft(bound-.88,.029);
        float center=soft(q.y+.06,.15)*smoothstep(.12,.83,f);
        mask=shell*(.31+.38*tex+.44*facetA+.39*facetB+.29*fault+.52*ridge)+center*.35*shell;
        hot=(facetA*.72+facetB*.65+ridge*.81+center*.36)*shell;
        tone=mix(tone,.78,smoothstep(-.4,.5,q.y)*.55+.16*tex);
    }else if(v_role==2.0){
        // Open warped orbital field with two broken lenses around the rock.
        float r=length(q);
        if(r>=1.0)discard;
        float a=atan(q.y,q.x)+v_age*3.2;
        float lens=soft(r-(.63+.11*sin(a*3.0)),.040);
        float rim=soft(r-.82,.022)*smoothstep(.1,.6,abs(cos(a*2.0)));
        float trail=soft(q.y-.32*sin(q.x*5.0+t*6.0),.071)*taper(f);
        mask=(lens*.71+rim*.68+trail*.32)*(1.0-smoothstep(.83,1.0,r));hot=lens*.59+rim*.48;
    }else if(v_role==3.0){
        float edge=abs(q.x)*.84+abs(q.y)*1.45;
        if(edge>=1.0)discard;
        float hull=1.0-smoothstep(.82,1.0,edge);
        float tex=noise2(q*5.0+vec2(v_seed*5.0,t*.7));
        float facet=soft(q.y-.28*q.x,.043)+.63*soft(q.y+.47*q.x,.037);
        mask=hull*(.25+.43*tex+.45*facet);hot=facet*.69*hull;
        tone=mix(tone,.74,.25*tex);
    }else if(v_role==4.0){
        float tex=noise2(vec2(f*8.0-t*7.0,q.y*3.0+v_seed*6.0));
        float y=q.y-.07*sin(f*14.0-t*10.0+v_seed*TAU0);
        float core=soft(y,.105),halo=soft(y,.32);
        float tip=exp(-pow((f-.80)/.15,2.0)-pow(y/.19,2.0));
        mask=taper(f)*(core*.93+halo*(.29+.36*tex)+tip*.55);hot=core*.73+tip*.70;
        tone=mix(tone,.68,.23*tex);
    }else if(v_role==5.0){
        // Braided plasma lane with two fine internal filaments and rolling
        // colored solar texture. Lanes remain actual separate geometries.
        float x=f/16.0+v_age;
        float tex=noise2(vec2(x*82.0-t*19.0,q.y*6.0+v_seed));
        float y=q.y-.10*sin(x*105.0-t*21.0);
        float core=soft(y,.075);
        float filament=soft(y-.21*sin(x*126.0-t*19.0),.051)+.72*soft(y+.22*cos(x*104.0+t*18.0),.048);
        float corona=soft(y,.47)*(.25+.55*tex);
        mask=taper(f)*(core*.95+filament*.60+corona*.52);hot=core*.84+filament*.38;
        tone=mix(tone,.52,.23*tex);
    }else if(v_role==6.0){
        float r=length(q);
        if(r>=1.0)discard;
        float a=atan(q.y,q.x);
        float flare=pow(abs(cos(a*4.0)),13.0)*exp(-r*r*3.1);
        float ring=soft(r-(.59+.07*sin(a*5.0-t*10.0)),.055);
        float core=exp(-r*r*18.0);
        mask=(flare*.73+ring*.61+core*.52)*(1.0-smoothstep(.75,1.0,r));hot=flare*.52+core*.79;
    }else if(v_role==7.0){
        // Long tapered three-faced prism. The strongly defined point and
        // repeated discontinuous ribs resemble actual magical crystal, not a laser.
        float w=.27+.52*sin(PI0*clamp(f,.001,.999));
        float bound=abs(q.y)/max(w,.05)+.18*abs(q.x);
        if(bound>=1.0)discard;
        float hull=1.0-smoothstep(.82,1.0,bound);
        float tex=noise2(vec2(f*14.0-t*3.0,q.y*5.0+v_seed));
        float plane=soft(q.y,.038)+.66*soft(q.y-.38*w,.035)+.59*soft(q.y+.35*w,.040);
        float rib=soft(fract(f*7.0+v_seed)-.52,.035)*soft(q.y,.53);
        float rim=soft(bound-.89,.031);
        mask=taper(f)*hull*(.49+.38*tex+plane*.69+rib*.47+rim*.62);
        hot=(plane*.73+rim*.71+rib*.39)*hull;tone=mix(tone,.68,.31*tex);
    }else if(v_role==8.0){
        float r=length(q);
        if(r>=1.0)discard;
        float rim=1.0-smoothstep(.84,1.0,r);
        if(v_variant<.5){
            float a=atan(q.y,q.x);
            float front=smoothstep(-.28,.22,q.x);
            float wave=soft(r-(.69+.035*sin(a*7.0+v_age*8.0)),.036);
            float fracture=soft(sin(a*4.0+v_seed*2.0),.12)*soft(r-.60,.12);
            mask=(wave*.91+fracture*.58+soft(r-.51,.024)*.39)*front*rim;hot=wave*.65;
        }else if(v_variant<1.5){
            float bend=.35+.29*q.y*q.y+.06*sin(q.y*10.0+v_age*9.0);
            float fin=soft(abs(q.x)-bend,.039);
            float thin=soft(abs(q.x)-(bend+.15),.022);
            mask=(fin*.91+thin*.45)*smoothstep(.10,.32,abs(q.y))*rim;hot=fin*.68;
        }else if(v_variant<2.5){
            float a=atan(q.y,q.x);
            float poly=abs(cos(mod(a+PI0/3.0,TAU0/3.0)-PI0/3.0));
            float edge=soft(r*poly-.61,.032)+.52*soft(r-.79,.020);
            float gaps=smoothstep(.14,.45,abs(sin(a*3.0+v_age*4.0)));
            mask=edge*gaps*rim;hot=edge*.59*gaps;
        }else{
            float helix=q.y+.34*(1.0-q.x*q.x)-.07*sin(f*12.0+v_age*7.0);
            float cut=soft(helix,.045),wake=soft(helix+.19,.083);
            mask=taper(f)*(cut*.97+wake*.54)*rim;hot=cut*.70;
        }
    }else if(v_role==9.0){
        // Wide hooked scythe: one forward crescent and smaller independent
        // trailing crescent, layered light edge, colored metallic energy veil.
        float r=length(q);
        if(r>=1.0)discard;
        float ty=q.y;
        float crest=q.x-.04-(v_variant<.5?.60:.43)*(1.0-ty*ty);
        float width=pow(sat(1.0-abs(ty)),.57);
        float tex=noise2(q*vec2(9.0,13.0)+vec2(-t*9.0,v_seed+t*6.0));
        float edge=soft(crest,.035+.020*width);
        float broad=soft(crest+.15,.115+.10*width);
        float inner=soft(crest+.28+.038*sin(ty*22.0-t*19.0),.033);
        float fork=soft(crest+.08+.10*sin(ty*9.0),.047)*smoothstep(.31,.72,abs(ty));
        mask=(edge*.96+broad*(.39+.45*tex)+inner*.52+fork*.34)*width*(1.0-smoothstep(.83,1.0,r));
        hot=(edge*.88+inner*.49+fork*.38)*width;tone=mix(tone,.61,.28*tex);
    }else if(v_role==10.0){
        float y=q.y-.20*sin(f*PI0)-.09*sin(f*15.0-t*12.0);
        float tex=noise2(vec2(f*10.0-t*12.0,q.y*5.0+v_seed));
        float core=soft(y,.056),veil=soft(y,.25+.07*tex);
        float strand=soft(y+.14*sin(f*17.0+t*13.0),.035);
        mask=taper(f)*(core*.91+veil*.52+strand*.55);hot=core*.76+strand*.39;
    }else if(v_role==11.0){
        float r=length(q);
        if(r>=1.0)discard;
        float body=1.0-smoothstep(.26,1.0,r);
        float tex=noise2(q*5.4+vec2(v_seed*17.0,t*6.0));
        if(v_variant<.5){
            // Crystal implosion and hard facet glints through broad energy.
            float edge=abs(q.x)*.85+abs(q.y)*1.3;
            float facet=soft(q.y-.35*q.x,.12)+.65*soft(q.y+.38*q.x,.10);
            mask=body*(.29+.55*tex+.34*facet)+.24*soft(edge-.62,.12)*body;
            hot=facet*.21*body;
        }else if(v_variant<1.5){
            // Two compression filaments inside the solar corona.
            float y=q.y-.19*sin(q.x*8.0-t*16.0);
            float rope=soft(y-.28,.23)+.7*soft(y+.28,.23);
            mask=body*(.33+.48*tex+.40*rope);hot=body*rope*.22;
        }else if(v_variant<2.5){
            // Broad crystalline blossom after the three pillars collapse.
            float edge=abs(q.x)*.64+abs(q.y)*1.1;
            float seam=soft(edge-.54,.16)+.7*soft(q.y-.31*q.x,.13);
            mask=body*(.39+.58*tex+.35*seam);hot=.18*body*seam;
        }else{
            // Broad curved pressure cut keeps the tangent direction legible.
            float y=q.y+.32*(1.0-q.x*q.x)-.09*sin(q.x*7.0+v_seed*4.0);
            float blade=soft(y,.27)+.58*soft(y+.31,.30);
            mask=body*(.25+.46*tex+.45*blade);hot=.21*body*blade;
        }
        tone=mix(tone,.37+.43*tex,.37);
    }
    vec3 col=mix(primary.rgb,secondary.rgb,smoothstep(.16,.84,sat(tone)));
    col=mix(col,vec3(1.0,.98,.94),sat(hot*.41));
    // Avoid a common white patch when eight additive volumes overlap at peak.
    if(v_role==11.0)col*=.78;
    COLOR=vec4(col,clamp(mask*v_alpha,0.0,1.0));
}
