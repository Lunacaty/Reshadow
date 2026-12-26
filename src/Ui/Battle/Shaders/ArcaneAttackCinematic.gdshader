shader_type canvas_item;
render_mode unshaded, blend_add;

// Additional attack-only optical pass. Same exact indexed MultiMesh as the
// authored silhouettes; no new textures, CPU particles, rules, or clock.
uniform vec2 source_px;
uniform vec2 target_px;
uniform float phase : hint_range(0.0,1.0) = 0.0;
uniform float strength : hint_range(0.0,2.0) = 1.0;
uniform int kind = 0;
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

float sat(float x){return clamp(x,0.0,1.0);}
float ease(float x){x=sat(x);return x*x*(3.0-2.0*x);}
float range01(float t,float a,float b){return sat((t-a)/max(.0001,b-a));}
float env(float t,float a,float b,float c,float d){return smoothstep(a,b,t)*(1.0-smoothstep(c,d,t));}
float rnd(float x){return fract(sin(x*91.3458+17.37)*43758.5453);}
vec2 unit(float x){return vec2(cos(x),sin(x));}
vec2 perp(vec2 d){return vec2(-d.y,d.x);}
vec2 rotate2(vec2 p,float a){float c=cos(a),s=sin(a);return vec2(c*p.x-s*p.y,s*p.x+c*p.y);}
vec2 direction(vec2 a,vec2 b){vec2 v=b-a;return length(v)>.1?normalize(v):vec2(1.0,0.0);}
vec2 flight(float f,float bend){f=sat(f);return mix(source_px,target_px,f)+perp(direction(source_px,target_px))*sin(PI0*f)*bend;}
vec2 tangent(float f,float bend){return direction(flight(max(0.0,f-.025),bend),flight(min(1.0,f+.025),bend));}

void vertex(){
    float id=floor(INSTANCE_CUSTOM.r*255.0+.5);
    float k=rnd(id+3.0),h=rnd(id+27.0),j=rnd(id+59.0);
    float t=phase,z=clamp(strength,.30,1.95);
    float dist=length(target_px-source_px);
    float s=clamp(dist/260.0,.75,1.18)*z;
    vec2 d=direction(source_px,target_px), n=perp(d);
    float theta=atan(d.y,d.x);
    bool thrown=kind==0||(kind>=7&&kind<=11);
    bool beam=kind==1||(kind>=12&&kind<=16);
    bool fall=kind==2||(kind>=17&&kind<=21);
    bool arc=kind==3||(kind>=22&&kind<=26);
    float a=0.0,role=0.0,tone=k,angle=0.0,age=0.0;
    vec2 p=target_px,dim=vec2(0.0);
    if(thrown||beam||fall||arc){
        // 0..47 family-specific moving optics. Short overlapping quads
        // move along the real source/target line instead of spanning screen.
        if(id<48.0){
            if(thrown){
                float bend=(kind==0?12.0:kind==10?30.0:kind==8||kind==9?14.0:0.0)*s;
                float lead=range01(t,.20,HIT);
                // Match the director's accelerated flight, with a delayed
                // optical wake and a faster tail fade after contact.
                float lag=id<6.0?.018+id*.025:.035+.35*k;
                float f=max(0.0,lead-lag);
                vec2 v=tangent(f,bend);
                float spread=(kind==8||kind==9?18.0:9.0)*s;
                p=flight(f,bend)+perp(v)*(h-.5)*(spread+lag*53.0*s);
                float longTail=id<6.0?1.0:0.0;
                dim=mix(vec2(7.0+28.0*j,2.0+5.0*h),vec2(57.0-5.0*id,7.0+9.0*h),longTail)*s;
                p-=v*dim.x*.24;
                angle=atan(v.y,v.x);
                role=id<6.0?1.0:((kind==7||kind==11)&&id<28.0?2.0:(kind==8||kind==9)&&id>25.0?3.0:1.0);
                // Flame needles fan further from the nose; rune/orb seeds spiral.
                if(kind==10)p+=perp(v)*sin(k*TAU0-f*9.0)*lag*21.0*s;
                if(kind==8||kind==9)p+=perp(v)*sin(k*TAU0+t*12.0)*10.0*s*(1.0-f);
                a=env(t,.20,.29,HIT+.018,HIT+.17)*(1.0-.75*lag)*(.24+.42*h)*smoothstep(lag,lag+.055,lead);
                if(id<6.0)a*=.70;
                tone=id<6.0?.30+.12*id:(.14+.72*j);age=lag;
            }else if(beam){
                float reach=ease(range01(t,.19,.65));
                float live=env(t,.20,.34,.71,.86);
                if(id<8.0){
                    // Segmented thin luminous stream with turbulent filaments.
                    // Segment visibility follows the advancing beam front.
                    float x0=id/8.0,x1=min(reach,(id+1.02)/8.0);
                    float span=max(0.0,x1-x0);
                    p=mix(source_px,target_px,(x0+x1)*.5);
                    dim=vec2(min(160.0,max(1.0,dist*span+7.0*s)),(kind==12?41.0:kind==15?33.0:25.0)*s);
                    angle=theta;role=4.0;tone=.40+.30*k;
                    a=live*smoothstep(.0,.020,span)*(kind==15?.34:.45);
                    age=x0;
                }else{
                    float f=fract(k+t*(1.4+1.7*h));
                    float x=f*reach;
                    float amp=kind==12?26.0:kind==13?19.0:kind==15?23.0:12.0;
                    float wave=sin(x*(kind==13?36.0:17.0)-t*(kind==16?26.0:19.0)+j*TAU0);
                    float side=(h-.5)*amp*s+(kind==1||kind==14?.30:.72)*amp*wave*s;
                    p=mix(source_px,target_px,x)+n*side;
                    angle=theta+wave*(kind==13?.40:.10);
                    dim=vec2(9.0+28.0*j,2.0+4.5*h)*s;
                    role=kind==14||kind==16?2.0:((id>37.0&&kind==1)?3.0:1.0);
                    a=live*(.24+.45*h)*smoothstep(.03,.10,reach);
                    tone=.22+.60*j;age=f;
                }
            }else if(fall){
                // No projectile leaves the attacker's unit: vertical magical
                // pressure starts above the target instead, even on leaders.
                float altitude=kind==2?178.0:kind==19||kind==21?176.0:152.0;
                float lead=ease(range01(t,.20,HIT));
                float lag=id<8.0?.012+.025*id:.03+.25*k;
                float f=max(0.0,lead-lag);
                float lane=(h-.5)*(kind==17?72.0:kind==20?49.0:31.0)*s;
                float side=lane*(1.0-f);
                vec2 v=vec2(0.0,1.0);
                if(kind==2){side-=69.0*(1.0-f)*s;v=normalize(vec2(.34,1.0));}
                if(kind==17){side+=(id<24.0?-1.0:1.0)*65.0*(1.0-f)*s;v=normalize(vec2(id<24.0?.50:-.50,1.0));}
                if(kind==21)side+=sin(f*32.0+j*TAU0)*(1.0-f)*16.0*s;
                p=target_px+vec2(side,-altitude*(1.0-f)*s);
                float len=id<8.0?41.0+34.0*j:10.0+25.0*j;
                dim=vec2(len,2.0+(id<8.0?8.0:4.0)*h)*s;
                angle=atan(v.y,v.x);role=kind==20&&id>12.0?2.0:kind==18&&id>29.0?3.0:1.0;
                a=env(t,.24,.37,HIT+.004,HIT+.12)*(.20+.44*h)*(1.0-.55*lag)*smoothstep(lag,lag+.06,lead);
                if(kind==18)a*=.74; // keep the new engraved seals readable
                tone=.18+.74*j;age=lag;
            }else{
                // Trail paths mirror each real double-blade or claw stroke;
                // don't substitute a generic single curved attack for either.
                float strokes=kind==23?2.0:kind==26?3.0:1.0;
                float stroke=mod(id,strokes);
                float bend=(kind==25?118.0:kind==24?64.0:88.0)*s;
                float start=.20;
                if(kind==23){bend=(stroke<.5?82.0:-82.0)*s;start=stroke<.5?.20:.23;}
                if(kind==26){bend=(stroke<.5?64.0:stroke<1.5?91.0:118.0)*s;start=.19+.045*stroke;}
                float u=range01(t,start,HIT);
                float head=(kind==23||kind==26)?pow(u,1.65):kind==3?u:ease(u);
                float lag=.014+.31*k;
                if(id<9.0)lag=.012+.024*floor(id/strokes);
                float f=max(0.0,head-lag);
                vec2 v=tangent(f,bend);
                float width=kind==24?23.0:kind==25?34.0:12.0;
                p=flight(f,bend)+perp(v)*(h-.5)*(width+lag*34.0)*s;
                dim=vec2(id<9.0?35.0+22.0*j:8.0+26.0*j,2.0+(id<9.0?6.0:3.0)*h)*s;
                angle=atan(v.y,v.x);role=id<9.0||id<40.0?1.0:2.0;
                a=env(t,start,start+.085,HIT+.035,HIT+.20)*(.24+.47*h)*(1.0-.66*lag)*smoothstep(lag,lag+.055,head);
                if(kind==23||kind==26)a*=.82;
                tone=kind==23?(stroke<.5?.20:.79):kind==26?.20+.25*stroke:.20+.65*j;
                age=lag;
            }
        }else if(id<104.0){
            // 48..95 are contact debris. All emerge at/after the one
            // established contact, never from a later artificial strike.
            if(id<96.0){
                float born=HIT+.040*k;
                float f=range01(t,born,1.0);
                float coast=1.0-pow(1.0-f,2.7);
                bool jet=id<70.0;
                float side=mod(id,2.0)<.5?-1.0:1.0;
                float ang=jet?(h-.5)*(beam?.54:.86):side*(.63+1.10*h);
                vec2 v=rotate2(d,ang);
                if(beam){
                    // Compressed recoil sends the long sparks forward but
                    // smaller fragments backward/sideways along the channel.
                    v=rotate2(jet?d:-d,jet?(h-.5)*.58:side*(.34+.70*h));
                }else if(fall){
                    // Target-centered vertical strike erupts up and outward.
                    v=normalize(vec2(side*(.30+1.26*h),-(jet?.85:.42)-j*.77));
                }else if(arc){
                    float bend=(kind==25?118.0:kind==24?64.0:88.0)*s;
                    if(kind==23)bend=side*82.0*s;
                    if(kind==26)bend=(64.0+27.0*mod(id,3.0))*s;
                    vec2 cut=tangent(1.0,bend);
                    v=rotate2(cut,jet?(h-.5)*.62:side*(.62+.88*h));
                }
                float spread=(jet?42.0+65.0*j:29.0+64.0*j)*s;
                if(beam)spread*=.82;
                if(fall)spread*=1.08;
                p=target_px+v*(5.0+spread*coast);
                if(!beam)p+=vec2(0.0,12.0*f*f*s);
                dim=vec2((jet?12.0+26.0*h:6.0+14.0*h),(jet?2.0+4.0*j:3.0+6.0*j))*s*(1.0-.55*f);
                angle=atan(v.y,v.x)+.25*f*side;
                role=jet?1.0:(id<87.0?2.0:3.0);
                a=env(t,born,born+.022,HIT+.15,1.0)*pow(1.0-f,.62)*(.36+.52*j);
                tone=.15+.72*h;age=f;
            }else{
                // Directional contact glints and short broken caustic rings:
                // 8 small local quads, no opaque fullscreen flash.
                float born=HIT+(id<100.0?.0:.045);
                float f=range01(t,born,1.0);
                float coast=1.0-pow(1.0-f,3.0);
                if(id<98.0){
                    p=target_px+rotate2(vec2((id==96.0?5.0:-4.0)*s,0.0),theta);
                    dim=vec2(54.0+52.0*coast,22.0+21.0*coast)*s;
                    angle=fall?PI0*.5:theta;role=3.0;
                    a=env(t,born,born+.015,HIT+.047,HIT+.18)*.68;
                }else if(id<100.0){
                    p=target_px;role=5.0;
                    dim=(beam?vec2(35.0+48.0*coast,46.0+96.0*coast):
                        fall?vec2(73.0+97.0*coast,32.0+45.0*coast):
                        arc?vec2(81.0+91.0*coast,25.0+48.0*coast):
                        vec2(43.0+95.0*coast,53.0+75.0*coast))*s;
                    angle=fall?0.0:arc?atan(tangent(1.0,88.0*s).y,tangent(1.0,88.0*s).x):theta;
                    if(kind==23)angle=atan(tangent(1.0,(id==98.0?82.0:-82.0)*s).y,tangent(1.0,(id==98.0?82.0:-82.0)*s).x);
                    a=env(t,born,born+.024,HIT+.16,1.0)*(.42+.15*k)*pow(1.0-f,.58);
                }else{
                    float side=mod(id,2.0)<.5?-1.0:1.0;
                    vec2 axis=fall?vec2(side,0.0):rotate2(d,side*(.55+.23*h));
                    p=target_px+axis*(10.0+44.0*coast)*s;
                    dim=vec2(46.0+16.0*j,3.0+7.0*h)*s*(1.0-.4*f);
                    role=1.0;angle=atan(axis.y,axis.x);
                    a=env(t,born,born+.025,HIT+.13,1.0)*.55*(1.0-f);
                }
                tone=.60+.30*j;age=f;
            }
        }else if(id<120.0){
            // Last 16 small anticipation sparks are centered around the
            // actual source, except a falling spell's target omen.
            float q=range01(t,.026,.22);
            float ang=TAU0*k+t*(4.0+2.0*j);
            float distance0=(10.0+35.0*h*(1.0-ease(q)))*s;
            vec2 anchor=fall?target_px:source_px;
            p=anchor+unit(ang)*distance0;
            dim=vec2(6.0+12.0*j,2.0+3.0*h)*s;
            angle=ang+PI0*.5;role=id<116.0?1.0:3.0;
            a=env(t,.018,.09,.18,.29)*(.25+.47*h);
            tone=.24+.56*k;age=q;
        }else{
            // Eight reserved optical volumes. Wide colored energy behind the
            // thin hot particles: four travel/charge bodies and four impact
            // clouds. Bounded local footprints (no fullscreen fill).
            role=6.0;
            if(id<124.0){
                float rank=id-120.0;
                float f=range01(t,.20,HIT),u=max(0.0,f-(.035+.065*rank));
                if(beam){
                    float along=(rank+.5)/4.0;
                    p=mix(source_px,target_px,along);angle=theta;
                    dim=vec2(dist*.31+24.0*s,(30.0+12.0*sin(rank*2.0))*s);
                    a=env(t,.25,.42,.69,.85)*smoothstep(along-.19,along+.08,ease(f))*.38;
                }else if(fall){
                    float rise=pow(u,1.25);p=target_px+vec2((kind==2?-55.0*(1.0-rise):0.0)+(h-.5)*22.0,-(132.0+24.0*rank)*(1.0-rise))*s;
                    angle=PI0*.5;dim=vec2(93.0-10.0*rank,48.0+8.0*rank)*s;
                    a=env(t,.26,.40,HIT+.015,HIT+.12)*.42*smoothstep(.02,.17,f);
                }else{
                    float bend=arc?(kind==25?118.0:kind==24?64.0:88.0)*s:(kind==0?12.0:kind==10?30.0:0.0)*s;
                    if(kind==23)bend=(mod(rank,2.0)<.5?82.0:-82.0)*s;
                    if(kind==26)bend=(64.0+27.0*mod(rank,3.0))*s;
                    if(kind==23||kind==26)u=pow(u,1.65);
                    vec2 v=tangent(u,bend);p=flight(u,bend)-v*(12.0+5.0*rank)*s;angle=atan(v.y,v.x);
                    dim=(arc?vec2(83.0+11.0*rank,38.0+8.0*rank):vec2(82.0-8.0*rank,36.0+6.0*rank))*s;
                    a=env(t,.25,.38,HIT+.018,HIT+.15)*.44*smoothstep(.03,.22,f);
                }
                tone=.12+.18*rank;age=u;
            }else{
                float rank=id-124.0;
                float born=HIT+.010*rank;
                float f=range01(t,born,1.0),coast=1.0-pow(1.0-f,3.0);
                vec2 axis=beam?rotate2(d,(rank-.5)*.63):fall?normalize(vec2((rank-1.5)*.52,-1.0)):arc?rotate2(tangent(1.0,88.0*s),(rank-1.5)*.33):rotate2(d,(rank-1.5)*.66);
                if(kind==23)axis=rotate2(tangent(1.0,(mod(rank,2.0)<.5?82.0:-82.0)*s),(rank-1.5)*.28);
                if(kind==26)axis=rotate2(tangent(1.0,(64.0+27.0*mod(rank,3.0))*s),(rank-1.5)*.28);
                p=target_px+axis*(7.0+(25.0+12.0*rank)*coast)*s;angle=atan(axis.y,axis.x);
                dim=(fall?vec2(63.0+56.0*coast,46.0+35.0*coast):beam?vec2(67.0+38.0*coast,33.0+53.0*coast):arc?vec2(83.0+44.0*coast,32.0+24.0*coast):vec2(72.0+43.0*coast,44.0+36.0*coast))*s;
                a=env(t,born,born+.017,HIT+.19,1.0)*(.57-.06*rank);
                tone=.23+.17*rank;age=f;
            }
        }
    }
    v_alpha=a;v_role=role;v_seed=k;v_tone=tone;v_age=age;
    VERTEX=p+rotate2(VERTEX*dim*step(.002,a),angle);
}

float hash2(vec2 p){return fract(sin(dot(p,vec2(127.1,311.7)))*43758.5453);}
float noise2(vec2 p){
    vec2 i=floor(p),f=fract(p);f=f*f*(3.0-2.0*f);
    return mix(mix(hash2(i),hash2(i+vec2(1.0,0.0)),f.x),
               mix(hash2(i+vec2(0.0,1.0)),hash2(i+vec2(1.0,1.0)),f.x),f.y);
}
float soft(float x,float width){return exp(-x*x/max(.00001,width*width));}
float taper(float x){return smoothstep(0.0,.08,x)*(1.0-smoothstep(.86,1.0,x));}
void fragment(){
    if(v_alpha<=.002)discard;
    vec2 q=UV*2.0-1.0;
    float f=UV.x,t=phase;
    float mask=0.0,hot=0.0,tone=v_tone;
    if(v_role==1.0){
        // Sharpened comet/thread: narrow secondary edge and lit spear-tip,
        // a rolling texture within the colored trailing volume.
        float plume=clamp(1.0-abs(q.x),0.0,1.0);
        float tex=noise2(vec2(f*9.0-t*8.0,q.y*4.0+v_seed*7.0));
        float y=q.y-.06*sin(f*19.0+v_seed*TAU0-t*13.0);
        float w=.10+.19*plume;
        float core=soft(y,w*.42),veil=soft(y,w*1.55);
        float seam=soft(y-.12*sin(f*17.0-t*10.0),.045);
        float tip=exp(-pow((f-.80)/.12,2.0)-pow(y/.21,2.0));
        mask=taper(f)*(core*.93+veil*(.22+.41*tex)+seam*.35+tip*.54);
        hot=core*.65+tip*.79;tone=mix(tone,.68,.24*tex);
    }else if(v_role==2.0){
        // Translucent hard facets: don't make all debris a glowing dot.
        float edge=abs(q.x)*.84+abs(q.y)*1.62;
        if(edge>=1.0)discard;
        float hull=1.0-smoothstep(.78,1.0,edge);
        float v=soft(q.y-.24*q.x,.055)+.63*soft(q.y+.51*q.x,.036);
        float tex=noise2(q*6.0+vec2(v_seed*5.0,t*.8));
        mask=hull*(.28+.33*tex+.51*v);hot=v*.70*hull;tone=mix(tone,.75,.27*tex);
    }else if(v_role==3.0){
        float r=length(q);
        if(r>=1.0)discard;
        float radial=1.0-smoothstep(.65,1.0,r);
        float flare=soft(q.y,.075)*exp(-2.6*abs(q.x))+soft(q.x,.065)*exp(-3.8*abs(q.y));
        float core=exp(-r*r*19.0);
        mask=radial*(flare*.72+core*.85);hot=core*.86+flare*.48;
    }else if(v_role==4.0){
        // Thin layered beam, not an opaque giant tube: a colored turbulent
        // skin, fast moving braided inner stream, and slim emissive spine.
        float tex=noise2(vec2((f+v_age)*14.0-t*17.0,q.y*6.0+v_seed));
        float bend=.09*sin((f+v_age)*17.0-t*16.0);
        float y=q.y-bend;
        float stripe=soft(y,.085);
        float braid=soft(y-.23*sin((f+v_age)*18.0+t*16.0),.055)+.63*soft(y+.20*cos((f+v_age)*20.0-t*12.0),.052);
        float skin=soft(y,.47)*(.18+.49*tex);
        mask=taper(f)*(stripe*.87+braid*.62+skin*.45);hot=stripe*.78+braid*.39;
        tone=mix(tone,.67,.35*tex);
    }else if(v_role==5.0){
        // Four different contact caustics; no universal white expanding disc.
        bool beam=kind==1||(kind>=12&&kind<=16);
        bool fall=kind==2||(kind>=17&&kind<=21);
        bool arc=kind==3||(kind>=22&&kind<=26);
        float r=length(q);
        if(r>=1.0)discard;
        float rim=1.0-smoothstep(.83,1.0,r);
        if(beam){
            // A pair of transverse, deforming pressure fins; opening recoil.
            float bend=.38+.25*q.y*q.y+.09*sin(q.y*9.0+v_age*8.0);
            float fin=soft(abs(q.x)-bend,.042);
            float ripple=soft(abs(q.x)-(bend+.14),.026);
            float open=smoothstep(.16,.44,abs(q.y));
            mask=(fin*.84+ripple*.46)*open*rim;hot=fin*.57;
        }else if(fall){
            // Flattened ground shock, visible as fractured outward arcs.
            float ar=atan(q.y,q.x);
            float seam=soft(r-(.70+.03*sin(ar*6.0+v_age*9.0)),.037);
            float cuts=smoothstep(.20,.56,abs(cos(ar*4.0+v_seed*4.0)));
            mask=(seam*.91+soft(r-.52,.025)*.40)*cuts*rim;hot=seam*.58;
        }else if(arc){
            // Tangential incision and peeled cross-edge, aligned with each
            // cutting path; no second damage event or radial disc.
            float edge=q.y+.30*(1.0-q.x*q.x)-.08*sin(f*14.0+v_age*6.0);
            float cut=soft(edge,.038),wake=soft(edge+.18,.085);
            mask=taper(f)*(cut*.94+wake*.42)*rim;hot=cut*.66;
        }else{
            float ar=atan(q.y,q.x);
            float forward=smoothstep(-.40,.10,q.x);
            float band=soft(r-(.70+.03*sin(ar*7.0+v_age*8.0)),.035);
            float feather=soft(r-.57,.023);
            mask=(band*.86+feather*.44)*forward*rim;hot=band*.61;
        }
    }else if(v_role==6.0){
        // Low-frequency turbulent colored volume around the small hot cores.
        // True local elliptical falloff avoids dirty opaque square sprites.
        float r=length(q);
        if(r>=1.0)discard;
        float body=1.0-smoothstep(.28,1.0,r);
        float tex=noise2(q*4.8+vec2(v_seed*17.0,t*6.0));
        bool beam=kind==1||(kind>=12&&kind<=16);
        bool fall=kind==2||(kind>=17&&kind<=21);
        bool arc=kind==3||(kind>=22&&kind<=26);
        if(beam){
            float y=q.y-.17*sin(q.x*8.0-t*14.0+v_seed*7.0);
            float ribbons=soft(y-.25*cos(q.x*9.0+t*11.0),.20)+.6*soft(y+.27,.28);
            mask=body*(.28+.57*tex+.38*ribbons);
            hot=soft(y,.13)*body*.18;
        }else if(fall){
            float billow=soft(r-(.40+.11*sin(atan(q.y,q.x)*5.0+v_seed*TAU0)),.20);
            mask=body*(.37+.61*tex+.27*billow);hot=body*.11;
        }else if(arc){
            float y=q.y+.30*(1.0-q.x*q.x)-.10*sin(q.x*8.0+v_seed*4.0);
            float ribbon=soft(y,.25)+.55*soft(y+.32,.29);
            mask=body*(.20+.44*tex+.48*ribbon);hot=soft(y,.13)*body*.23;
        }else{
            float plume=soft(q.y*(1.0+.4*q.x)+.11*sin(q.x*8.0+v_seed*5.0),.40);
            mask=body*(.26+.43*tex+.47*plume);hot=body*.12;
        }
        tone=mix(tone,.45+.37*tex,.35);
    }
    // The user's palette owns both range endpoints. Only microscopic
    // emissive center seams lean towards white; preserve colored halos.
    vec3 col=mix(primary.rgb,secondary.rgb,smoothstep(.18,.83,sat(tone)));
    col=mix(col,vec3(1.0,.98,.94),sat(hot*.38));
    COLOR=vec4(col,clamp(mask*v_alpha,0.0,1.0));
}
