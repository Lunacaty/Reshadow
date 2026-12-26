shader_type canvas_item;
render_mode unshaded, blend_add;

// Analytic particle field. Seeds and roles are baked into the reusable MultiMesh;
// only these few uniforms change per effect. No CPU particle updates or timing RNG.
uniform vec2 source_px;
uniform vec2 target_px;
uniform float phase : hint_range(0.0,1.0) = 0.0;
uniform float strength : hint_range(0.0,2.0) = 1.0;
uniform int kind = 0; // arrow, beam, meteor, blade, sigil, water, ability accent
uniform int tier = 0;
uniform vec4 primary : source_color = vec4(0.25,0.85,1.0,1.0);
uniform vec4 secondary : source_color = vec4(1.0,0.85,0.45,1.0);
const float TAU0=6.283185307;
const float PI0=3.141592654;

varying float v_role;
varying float v_alpha;
varying float v_seed;
varying float v_tone;
varying float v_age;

float sat(float x){ return clamp(x,0.0,1.0); }
float ease(float x){ x=sat(x); return x*x*(3.0-2.0*x); }
float range01(float x,float a,float b){ return sat((x-a)/max(.0001,b-a)); }
float env(float t,float a,float b,float c,float d){ return smoothstep(a,b,t)*(1.0-smoothstep(c,d,t)); }
float rnd(float x){ return fract(sin(x*91.3458+17.37)*43758.5453); }
vec2 unit(float a){ return vec2(cos(a),sin(a)); }
vec2 turn(vec2 p,float a){ float c=cos(a),s=sin(a); return vec2(c*p.x-s*p.y,s*p.x+c*p.y); }
vec2 ortho(vec2 d){return vec2(-d.y,d.x);}
vec2 direction(vec2 a,vec2 b){ vec2 v=b-a;return length(v)>.1?normalize(v):vec2(1.0,0.0);}
vec2 path_at(float u,float curve){
    vec2 d=direction(source_px,target_px);
    return mix(source_px,target_px,sat(u))+ortho(d)*(sin(PI0*sat(u))*curve);
}

void vertex(){
    float id=floor(INSTANCE_CUSTOM.r*255.0+.5);
    float k=rnd(id+3.0), h=rnd(id+27.0), j=rnd(id+59.0);
    float t=phase, z=clamp(strength,.3,2.0);
    float role=1.0, opacity=0.0, ang=0.0, age=t, tone=k;
    vec2 p=target_px, dim=vec2(0.0);
    vec2 d=direction(source_px,target_px); float theta=atan(d.y,d.x);
    float dist=length(target_px-source_px);
    float s=clamp(dist/260.0,.75,1.22)*z;
    float hit=.65;
    float burst=range01(t,hit-.015,1.0);
    float impact=env(t,hit-.035,hit+.018,hit+.075,1.0);

    if(kind==0 || kind==1 || kind==2 || kind==3){
        float curve=kind==3?88.0*s:(kind==0?12.0*s:0.0);
        float u=range01(t,.20,hit); vec2 head=path_at(u,curve);
        vec2 tangent=direction(path_at(max(0.0,u-.025),curve),path_at(min(1.0,u+.025),curve));
        float flight_angle=atan(tangent.y,tangent.x);
        float travel=env(t,.155,.22,hit-.01,hit+.06);
        float charge=env(t,.015,.08,.17,.27);
        if(id<8.0){
            if(id==0.0){
                if(kind==1){
                    // Textured core spans actual endpoints; light pulses along it.
                    p=mix(source_px,target_px,.5);dim=vec2(dist+18.0*s,111.0*s);ang=theta;
                    role=2.0;opacity=env(t,.16,.25,.69,.85)*.98;
                }else if(kind==2){
                    // Vertical meteor, independent of caster geometry.
                    float m=range01(t,.24,hit);
                    p=target_px+vec2(-55.0,-216.0)*s*(1.0-ease(m));dim=vec2(210.0,82.0)*s;
                    ang=atan(216.0,55.0);role=3.0;opacity=env(t,.20,.28,.64,.70);
                }else{
                    p=head-tangent*(kind==0?66.0:6.0)*s;dim=kind==0?vec2(208.0,73.0)*s:vec2(173.0,120.0)*s;
                    ang=flight_angle;role=kind==0?3.0:4.0;opacity=travel;
                }
            }else if(id==1.0){
                p=kind==2?target_px:source_px;dim=vec2(kind==2?156.0:120.0)*s;
                ang=(t*3.4+.35);role=5.0;opacity=kind==2?env(t,.04,.15,.55,.71)*.78:charge*.83;
            }else if(id==2.0){
                p=target_px;dim=vec2((70.0+148.0*ease(burst))*s);role=6.0;opacity=impact*.83;ang=theta+.4;
            }else if(id==3.0){
                p=target_px;dim=vec2((55.0+188.0*ease(burst))*s);role=7.0;opacity=impact*.62;
            }else if(id==4.0){
                p=kind==2?target_px:(kind==1?mix(source_px,target_px,.5):head);
                dim=kind==1?vec2(dist+32.0*s,146.0*s):vec2(98.0+36.0*sin(PI0*u))*s;
                ang=kind==1?theta:flight_angle;role=8.0;opacity=(kind==2?impact:travel)*.33;
            }else if(id==5.0 && kind==3){
                p=path_at(max(0.0,u-.12),curve);dim=vec2(146.0,88.0)*s;ang=flight_angle-.24;
                role=4.0;opacity=travel*.48;
            }else if(id==6.0 && kind==2){
                p=target_px;dim=vec2((85.0+80.0*burst)*s);ang=-t*2.0;role=5.0;opacity=impact*.42;
            }else if(id==7.0){
                p=target_px;dim=vec2((30.0+22.0*burst)*s);role=9.0;opacity=impact*.78;ang=theta+PI0*.25;
            }
        }else if(id<40.0){
            float a=TAU0*k+t*(1.5+2.0*j);
            if(t<.26){
                float cu=range01(t,.015,.23);
                p=(kind==2?target_px:source_px)+unit(a)*(18.0+(57.0+26.0*h)*(1.0-ease(cu)))*s;
                dim=vec2(9.0+15.0*h,3.0+5.0*j)*s;ang=a+PI0*.5;role=10.0;
                opacity=charge*(.35+.6*k);age=cu;
            }else if(kind==1){
                float w=fract(k+t*(1.8+1.5*h));p=mix(source_px,target_px,w)+ortho(d)*(h-.5)*(35.0+20.0*j)*s;
                dim=vec2(13.0+28.0*k,2.4+3.4*j)*s;ang=theta;role=id<18.0?10.0:9.0;
                opacity=env(t,.22,.29,.71,.87)*(.32+.6*k);
            }else if(kind==2){
                float m=range01(t,.24,hit);float lag=.025+.27*k;
                float l=max(0.0,m-lag);p=target_px+vec2(-55.0,-216.0)*s*(1.0-ease(l))
                    +vec2((h-.5)*35.0,(j-.5)*16.0)*s;
                dim=vec2(7.0+18.0*k,3.0+7.0*h)*s;ang=atan(216.0,55.0);role=10.0;
                opacity=travel*(.3+.6*h)*(1.0-lag);
            }else{
                float lag=.02+.34*k;float l=max(0.0,u-lag);
                vec2 v=direction(path_at(max(0.0,l-.02),curve),path_at(min(1.0,l+.02),curve));
                p=path_at(l,curve)+ortho(v)*(h-.5)*(9.0+62.0*lag)*s;
                dim=vec2(8.0+25.0*h,2.0+5.0*j)*s;ang=atan(v.y,v.x);role=10.0;
                opacity=travel*(1.0-lag)*(.25+.75*j)*(u>lag?1.0:0.0);
            }
        }else if(id<112.0){
            float release=range01(t,hit-.012+.06*k,1.0);
            float outv=1.0-pow(1.0-release,2.1);
            float a=TAU0*k+.37*h;vec2 v=unit(a);
            float speed=(48.0+138.0*pow(h,1.55))*s;
            p=target_px+v*(9.0+speed*outv)+vec2(0.0,9.0*release*release*s);
            dim=vec2(5.0+19.0*j,2.7+10.0*k)*s*(1.0-.55*release);
            ang=a+.24*sin(release*5.0+j);
            role=id<60.0?11.0:(id<86.0?10.0:9.0);
            opacity=env(t,hit-.02+.035*k,hit+.035+.055*k,hit+.11,1.0)*(1.0-release)*(.4+.6*h);
            age=release;
        }
    }else if(kind==4 || kind==5){
        // Local entry only. Actual reveal remains owned by the existing director.
        float open=range01(t,.03,.43);float release=range01(t,.36,1.0);
        vec2 foot=target_px+vec2(0.0,36.0)*z;
        float body=env(t,.01,.10,.57,1.0);
        float peak=env(t,.18,.43,.47,.78);
        if(id<8.0){
            if(id==0.0){
                p=foot;dim=vec2(168.0+94.0*ease(open),kind==4?118.0:142.0)*z;
                ang=0.0;role=kind==4?5.0:12.0;opacity=body*.92;
            }else if(id==1.0){
                p=foot;dim=vec2((98.0+144.0*ease(release)),(64.0+96.0*ease(release)))*z;
                ang=0.0;role=kind==4?5.0:12.0;opacity=body*.5;
            }else if(id==2.0){
                p=target_px-vec2(0.0,18.0*z);dim=vec2(126.0,216.0)*z;
                role=13.0;opacity=peak*.78;
            }else if(id==3.0){
                p=foot;dim=vec2(210.0,114.0)*z;role=8.0;opacity=body*.45;
            }else if(id==4.0 && kind==5){
                p=foot;dim=vec2((55.0+165.0*ease(release)),(37.0+104.0*ease(release)))*z;
                role=12.0;opacity=peak*.78;
            }else if(id==5.0){
                p=target_px;dim=vec2(64.0+67.0*peak)*z;role=6.0;opacity=peak*.53;
            }
        }else if(id<104.0){
            float began=.02+.42*k;float f=range01(t,began,min(.99,began+.48+.23*h));
            float a=TAU0*h+(kind==4?f*2.2:0.0);
            float x=(24.0+70.0*j)*z*(kind==4?1.0-.35*f:1.0+.5*f);
            float rise=kind==4?(28.0+150.0*k)*f:sin(PI0*f)*(34.0+96.0*k);
            p=foot+vec2(cos(a)*x,sin(a)*x*.38-rise*z);
            dim=vec2(5.0+13.0*k,4.0+16.0*h)*z*(1.0-.45*f);
            ang=a+f*.6;role=kind==5?(id<58.0?14.0:9.0):(id<52.0?10.0:9.0);
            opacity=env(t,began,began+.07,min(.94,began+.25),min(.99,began+.48+.23*h))*(.4+.55*j);
            age=f;
        }
    }else{
        // Ability-damage embellishment only. Five tiers have strictly increasing
        // live density, expansion and core size; a non-dominant wave is smaller.
        float density=18.0+float(tier)*20.0;
        float f=range01(t,.05,1.0);float power=.48+float(tier)*.21;
        if(id<4.0){
            p=target_px;dim=vec2((30.0+(65.0+35.0*float(tier))*ease(f))*z);
            role=id==0.0?6.0:(id==1.0?7.0:(id==2.0?8.0:5.0));
            opacity=env(t,.0,.12,.35,1.0)*power*(id==3.0?(tier>=3?.42:0.0):.72);ang=t*2.1;
        }else if(id<density){
            float a=TAU0*k;vec2 v=unit(a);
            p=target_px+v*(8.0+(25.0+float(tier)*15.0+32.0*h)*ease(f))*z;
            dim=vec2(4.0+13.0*j+float(tier)*1.5,2.0+5.0*h)*z*(1.0-.65*f);
            ang=a;role=id<10.0?11.0:10.0;
            opacity=env(t,.0,.11,.26,1.0)*power*(.35+.65*k)*(1.0-f);
        }
    }
    v_role=role;v_alpha=opacity;v_seed=k;v_tone=tone;v_age=age;
    // Inactive instances collapse to one zero-sized point and do no fragment work.
    VERTEX=p+turn(VERTEX*dim*step(.002,opacity),ang);
}

float hash2(vec2 p){return fract(sin(dot(p,vec2(127.1,311.7)))*43758.5453);}
float noise2(vec2 p){
    vec2 i=floor(p),f=fract(p);f=f*f*(3.0-2.0*f);
    return mix(mix(hash2(i),hash2(i+vec2(1,0)),f.x),mix(hash2(i+vec2(0,1)),hash2(i+vec2(1,1)),f.x),f.y);
}
float fbm(vec2 p){return noise2(p)*.56+noise2(p*2.03+vec2(3.1,7.9))*.28+noise2(p*4.16+vec2(8.1,2.7))*.13;}
float softline(float x,float width){return exp(-x*x/max(.00001,width*width));}
float ringline(float r,float radius,float width){return softline(r-radius,width);}
float rim(vec2 q,float rad){return 1.0-smoothstep(rad*.72,rad,length(q));}

void fragment(){
    if(v_alpha<=.002) discard;
    vec2 q=UV*2.0-1.0;
    float r=length(q), a=atan(q.y,q.x);
    float mask=0.0, hot=0.0, tone=v_tone;
    float t=phase;
    if(v_role==2.0){
        // Multi-filament flowing plasma, tapered edges and turbulent corona.
        float f=UV.x;float gate=smoothstep(0.0,.055,f)*(1.0-smoothstep(.92,1.0,f));
        float n=fbm(vec2(f*13.0-t*16.0,q.y*4.0+v_seed));
        float w=.14+.07*sin(f*31.0-t*23.0)+.10*n;
        float bend=.045*sin(f*25.0-t*18.0)+.025*sin(f*57.0+t*19.0);
        float y=q.y-bend;
        float core=softline(y,w*.38);
        float mid=softline(y,w*.95);
        float halo=softline(y,w*2.8)*(.35+.65*n);
        float filament=softline(y-(.14+.09*sin(f*30.0-t*21.0)),.021)*(.5+.5*n)
                      +softline(y+(.13+.08*sin(f*34.0-t*16.0)),.026)*(.5+.5*n);
        mask=gate*clamp(.88*core+.63*mid+.37*halo+.48*filament,0.0,1.0);
        hot=core*.96; tone=.08+.18*n;
    }else if(v_role==3.0){
        // Pointed projectile: smoky serrated taper, bright leading edge, hot shaft.
        float f=UV.x, n=fbm(vec2(f*12.0-t*9.0,q.y*5.0+v_seed));
        float width=mix(.055,.47,pow(f,.72))*(1.0-smoothstep(.85,1.0,f));
        float bend=.07*sin(f*23.0-t*18.0);
        float y=abs(q.y-bend);
        float body=1.0-smoothstep(width*.36,width+.035,y);
        float shaft=softline(q.y-bend,width*.25+.012);
        float head=exp(-pow((f-.84)/.095,2.0)-pow(q.y/.20,2.0));
        float veil=softline(q.y-bend,width*1.6+.05)*(.3+.7*n);
        float pulse=smoothstep(0.0,.12,f)*(1.0-smoothstep(.93,1.0,f));
        mask=clamp((body*(.38+.5*n)+shaft*.82+veil*.23+head*.95)*pulse,0.0,1.0);
        hot=clamp(shaft*.7+head,0.0,1.0);tone=mix(.05,.52,f);
    }else if(v_role==4.0){
        // Crescent energy blade: layered moving cutting edge and wispy rear wake.
        vec2 v=q-vec2(-.40,0.0);float rr=length(v);
        float n=fbm(q*vec2(9.0,14.0)+vec2(-t*10.0,t*3.0));
        float c=.88+.025*sin(atan(v.y,v.x)*16.0-t*15.0);
        float arc=smoothstep(-.43,.05,q.x)*(1.0-smoothstep(.76,1.0,abs(q.y)));
        float edge=ringline(rr,c,.036);
        float blade=ringline(rr,c-.12,.15)*(.48+.52*n);
        float veil=ringline(rr,c-.10,.24)*(.3+.7*n);
        float inner=ringline(rr,c-.21,.024)*(.25+.75*n);
        mask=arc*clamp(.94*edge+.56*blade+.29*veil+.47*inner,0.0,1.0);
        hot=edge*.95;tone=.08+.23*n;
    }else if(v_role==5.0){
        // Ornate programmable glyph/signature: double rings, interlaced petals,
        // engraved facets, small segmented marks and drifting filaments.
        float n=fbm(q*12.0+vec2(t*2.0,-t*3.0));
        float ar=a+t*.6;
        float petals=.53+.055*sin(ar*8.0)+.022*sin(ar*16.0+.5);
        float filigree=ringline(r,petals,.012)+ringline(r,.68+.025*sin(ar*12.0),.009);
        float bands=ringline(r,.80,.012)+ringline(r,.73,.009)+ringline(r,.43,.012)+ringline(r,.28,.008);
        float segment=abs(fract(ar/TAU0*28.0+.5)-.5);
        float glyph=exp(-segment*segment/.007)*exp(-pow((r-.76)/.046,2.0));
        float cross=ringline(r,.61,.013)*softline(sin(ar*8.0),.12);
        float edge=ringline(r,.82,.058)*(.25+.75*n);
        mask=clamp(.78*bands+.56*filigree+.68*glyph+.43*cross+.25*edge,0.0,1.0)*rim(q,.98);
        hot=clamp((bands+filigree)*.64,0.0,1.0);tone=.08+.77*smoothstep(.48,.69,n);
    }else if(v_role==6.0){
        // Filament-rich impact: radial spokes, irregular energetic corona.
        float n=fbm(q*10.0+vec2(v_seed*7.0,t*4.0));
        float spoke=pow(abs(cos(a*5.0+v_seed*7.1)),10.0)*exp(-2.3*r);
        float micro=pow(abs(sin(a*13.0+n*.65)),13.0)*exp(-2.8*r);
        float core=exp(-r*r*19.0);
        mask=clamp(.9*core+.47*spoke+.23*micro+.34*exp(-r*r*4.6)*(.35+.65*n),0.0,1.0)*rim(q,1.0);
        hot=core*.9+spoke*.48;tone=.1+.75*smoothstep(.38,.72,n);
    }else if(v_role==7.0 || v_role==12.0){
        // Moving pressure/ripple caustic: irregular radial interference and
        // variable thickness, delicate high-frequency edge highlights.
        float n=fbm(q*12.0+vec2(t*4.0,v_seed));
        float radius=.69+.025*sin(a*7.0+t*11.0)+.015*n;
        float main=ringline(r,radius,.035+.016*n);
        float inner=ringline(r,radius-.15,.019);
        float outer=ringline(r,radius+.095,.019);
        float fleck=.46+.54*sin(a*19.0+n*5.7+t*12.0)*sin(a*19.0+n*5.7+t*12.0);
        float caustic=ringline(r,radius-.065,.07)*(.28+.72*n);
        mask=clamp(main*.75+inner*.24+outer*.28+caustic*.37,0.0,1.0)*fleck*rim(q,1.0);
        hot=main*.74;tone=.05+.34*n;
    }else if(v_role==8.0 || v_role==13.0){
        // Soft turbulent energy/smoke plumes; avoid flat colored discs.
        float n=fbm(q*vec2(4.0,7.0)+vec2(t*2.5,-t*5.0+v_seed*8.0));
        float n2=fbm(q*vec2(11.0,15.0)+vec2(-t*3.0,t*5.0));
        float plume=exp(-r*r*2.4)*smoothstep(.15,.83,n)*rim(q,1.0);
        if(v_role==13.0)plume*=.5+.5*softline(q.x-.14*sin(q.y*9.0-t*9.0),.30);
        mask=plume*(.45+.55*n2);hot=mask*.24;tone=n;
    }else if(v_role==9.0){
        // A sharp star lens core with asymmetrical falloff, tiny secondary rays.
        float flare=softline(q.x,.058)*exp(-abs(q.y)*3.5)+softline(q.y,.075)*exp(-abs(q.x)*3.8);
        float core=exp(-r*r*24.0);mask=clamp(core+flare*.65,0.0,1.0)*rim(q,1.0);hot=core*.9;tone=.85;
    }else if(v_role==10.0){
        float n=noise2(vec2(q.x*7.0+t*4.0,q.y*3.0+v_seed));
        float taper=pow(sat(1.0-abs(q.x)),.7);
        float core=softline(q.y,.12+.14*taper)*taper;
        float halo=softline(q.y,.36*taper+.04)*taper*(.32+.68*n);
        mask=clamp(core*.9+halo*.4,0.0,1.0);hot=core*.8;tone=.18+.7*n;
    }else if(v_role==11.0){
        // Faceted moving shard, not a flat geometric silhouette: internal light seams.
        float n=fbm(q*8.0+v_seed*5.0);
        float shape=1.0-smoothstep(.81,.99,abs(q.x)*.86+abs(q.y)*1.45);
        float facet=softline(q.y-q.x*.23,.055)+softline(q.x+q.y*.52,.035)*.65;
        mask=shape*(.28+.52*n+.4*clamp(facet,0.0,1.0));hot=shape*facet*.72;tone=.25+.6*n;
    }else{
        // Water droplet: luminous rim, curved caustic and translucent center.
        vec2 v=q*vec2(1.0,.85);float rr=length(v);
        float body=1.0-smoothstep(.72,.87,rr);
        float edge=ringline(rr,.73,.09);float reflection=exp(-length(v-vec2(-.3,-.32))*7.0);
        mask=body*.26+edge*.66+reflection*.78;hot=reflection+.25*edge;tone=.52;
    }
    vec3 c=mix(primary.rgb,secondary.rgb,smoothstep(.27,.77,sat(tone)));
    c=mix(c,vec3(1.0,.98,.94),sat(hot*.52));
    COLOR=vec4(c,clamp(mask*v_alpha,0.0,1.0));
}
