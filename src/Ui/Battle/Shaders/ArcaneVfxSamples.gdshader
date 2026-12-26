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

// Directional arc strokes share a contact point and differ only in visual
// route/start/weight. The director's remapped phase and hit=.65 stay unchanged.
float arc_stroke_offset(int effect,float stroke,float scale){
    if(effect==23) return (stroke<.5?82.0:-82.0)*scale;
    return (stroke<.5?64.0:(stroke<1.5?91.0:118.0))*scale;
}
float arc_stroke_start(int effect,float stroke){
    return effect==23?(stroke<.5?.20:.23):(.19+.045*stroke);
}
float arc_stroke_u(int effect,float stroke,float t,float hit_phase){
    return pow(range01(t,arc_stroke_start(effect,stroke),hit_phase),1.65);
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
    }else if(kind==23 || kind==26){
        // Heavy arc attacks: distinct moving actors use the existing MultiMesh
        // slots; charge, paths, one contact event, then directional follow-through.
        bool dual=kind==23;
        float count=dual?2.0:3.0;
        float launch=arc_stroke_start(kind,0.0);
        float charge=env(t,.015,.105,launch-.015,launch+.055);
        float wake=range01(t,hit-.012,1.0);
        float expansion=1.0-pow(1.0-wake,3.0);
        float pressure=env(t,hit-.018,hit+.025,hit+.07,1.0);
        if(id==0.0 || id==5.0 || (id==6.0&&!dual)){
            float stroke=id==0.0?0.0:(id==5.0?1.0:2.0);
            float start=arc_stroke_start(kind,stroke);
            float f=arc_stroke_u(kind,stroke,t,hit);
            float bend=arc_stroke_offset(kind,stroke,s);
            vec2 v=direction(path_at(max(0.0,f-.025),bend),
                path_at(min(1.0,f+.025),bend));
            p=path_at(f,bend);
            ang=atan(v.y,v.x);
            float width=dual?(stroke<.5?1.0:.79):(1.0-.13*stroke);
            dim=(dual?vec2(165.0,110.0):vec2(151.0,56.0))*s*width;
            // Keep the bright cutting nose at the endpoint, not beyond it.
            p-=v*dim.x*.21;
            role=float(kind)+8.0;
            opacity=env(t,start-.045,start+.035,hit+.008+.018*stroke,
                hit+.075+.026*stroke)*(1.0-.115*stroke);
            tone=dual?(stroke<.5?.19:.79):(.24+.21*stroke);
        }else if(id==1.0){
            p=source_px;dim=vec2(94.0,67.0)*s;ang=theta;
            role=5.0;opacity=charge*.58;
        }else if(id==2.0){
            p=target_px;dim=vec2(58.0+99.0*expansion,38.0+43.0*expansion)*s;
            role=6.0;ang=theta;opacity=pressure*.69*pow(1.0-wake,1.25);
        }else if(id==3.0){
            p=target_px;dim=vec2(36.0+151.0*expansion,58.0+117.0*expansion)*s;
            role=7.0;ang=theta;opacity=pressure*.50*(1.0-wake);
        }else if(id==4.0){
            float f=max(0.0,arc_stroke_u(kind,0.0,t,hit)-.09);
            float bend=arc_stroke_offset(kind,0.0,s);
            vec2 v=direction(path_at(max(0.0,f-.025),bend),path_at(min(1.0,f+.025),bend));
            p=path_at(f,bend);dim=vec2(116.0,73.0)*s;ang=atan(v.y,v.x);
            role=8.0;opacity=env(t,launch,launch+.06,hit+.025,hit+.14)*.24;
        }else if(id==7.0){
            p=target_px;dim=vec2(84.0+53.0*expansion,25.0+24.0*expansion)*s;
            role=10.0;ang=theta;opacity=env(t,hit-.018,hit+.018,hit+.04,hit+.14)*.72;
        }else if(id>=8.0 && id<48.0){
            float stroke=mod(id-8.0,count);
            float start=arc_stroke_start(kind,stroke);
            float bend=arc_stroke_offset(kind,stroke,s);
            if(t<start){
                float gather=range01(t,.025,start);
                float a0=TAU0*k+t*1.7;
                p=source_px+unit(a0)*(10.0+62.0*h*(1.0-ease(gather)))*s;
                dim=vec2(7.0+12.0*j,2.0+3.0*k)*s;
                role=10.0;ang=a0+PI0*.5;opacity=charge*(.23+.55*h);
            }else{
                float f=arc_stroke_u(kind,stroke,t,hit);
                float lag=.035+.24*k;
                float trail=max(0.0,f-lag);
                vec2 v=direction(path_at(max(0.0,trail-.02),bend),path_at(min(1.0,trail+.02),bend));
                p=path_at(trail,bend)+ortho(v)*(h-.5)*(11.0+38.0*lag)*s;
                dim=vec2(10.0+27.0*h,2.0+3.4*j)*s;
                role=10.0;ang=atan(v.y,v.x);
                opacity=env(t,start,start+.06,hit+.05,hit+.17)*(1.0-lag)*(.25+.65*j)*step(lag,f);
                tone=dual?(stroke<.5?.24:.77):(.22+.23*stroke);
            }
        }else if(id>=48.0 && id<96.0){
            // Most debris continues through the strike; smaller faceted shards
            // peel off to the two sides. Motion decelerates rapidly after contact.
            float born=hit-.006+.043*k;
            float release=range01(t,born,1.0);
            float drift=1.0-pow(1.0-release,3.0);
            bool forward=id<71.0;
            float side=mod(id,2.0)<.5?-1.0:1.0;
            float deviation=forward?(h-.5)*.76:side*(.72+.65*h);
            vec2 v=turn(d,deviation);
            float radius=(forward?43.0+75.0*j:29.0+57.0*j)*s;
            p=target_px+v*(5.0+radius*drift);
            dim=(forward?vec2(12.0+25.0*h,2.0+3.0*j):
                vec2(7.0+13.0*j,3.0+6.0*h))*s*(1.0-.58*release);
            ang=atan(v.y,v.x)+(.18*release*side)*(forward?0.0:1.0);
            role=forward?10.0:11.0;
            opacity=env(t,born,born+.018,hit+.095,1.0)*pow(1.0-release,1.1)*(.32+.53*h);
            age=release;
        }
    }else if(kind==18){
        // Rune rupture: the descending spell is two independent engraved
        // seals. Their single contact is fixed at hit=.65, not a second hit.
        float descent=pow(range01(t,.21,hit),1.30);
        float innerDescent=pow(range01(t,.26,hit),1.55);
        float wake=range01(t,hit,1.0);
        float scatter=1.0-pow(1.0-wake,3.0);
        float warning=env(t,.02,.14,.56,hit+.025);
        if(id==0.0||id==5.0){
            bool outer=id==0.0;
            float f=outer?descent:innerDescent;
            p=target_px-vec2(0.0,(outer?166.0:112.0)*(1.0-f))*s;
            dim=(outer?vec2(148.0,110.0):vec2(99.0,79.0))*s*(.76+.24*f);
            ang=outer?(.58+2.45*f):(-.33-3.15*f);
            role=26.0;age=outer?0.0:1.0;tone=outer?.19:.81;
            opacity=(outer?env(t,.10,.23,hit,hit+.105):env(t,.20,.30,hit,hit+.075))*.86;
        }else if(id==1.0){
            p=target_px;dim=vec2(89.0+41.0*descent,57.0+23.0*descent)*s;
            ang=-.65*descent;role=26.0;age=2.0;tone=.27;opacity=warning*.55;
        }else if(id==2.0){
            p=target_px;dim=vec2(43.0+56.0*scatter,35.0+43.0*scatter)*s;
            role=6.0;opacity=env(t,hit-.012,hit+.018,hit+.055,hit+.18)*.64;
        }else if(id==3.0||id==6.0){
            float start=hit+(id==3.0?0.0:.035);
            float w=range01(t,start,1.0);
            float ex=1.0-pow(1.0-w,3.0);
            p=target_px;dim=vec2(79.0+112.0*ex,61.0+82.0*ex)*s*(id==3.0?1.0:.75);
            ang=id==3.0?.18+w*.26:-.22-w*.37;
            role=26.0;age=3.0;tone=id==3.0?.26:.79;
            opacity=env(t,start,start+.023,start+.055,1.0)*(1.0-w)*(id==3.0?.67:.49);
        }else if(id==4.0){
            p=target_px-vec2(0.0,40.0*(1.0-descent))*s;
            dim=vec2(122.0,101.0)*s;role=8.0;opacity=warning*.20;
        }else if(id==7.0){
            p=target_px;dim=vec2(65.0+23.0*scatter)*s;
            role=9.0;opacity=env(t,hit-.006,hit+.018,hit+.035,hit+.15)*.60;
        }else if(id>=8.0&&id<40.0){
            float gather=pow(range01(t,.035+.035*k,hit),1.15);
            float a0=TAU0*k+(id<24.0?1.0:-1.0)*(1.0-gather)*2.3;
            float radius=(11.0+(48.0+29.0*h)*(1.0-gather))*s;
            p=target_px+vec2(cos(a0)*radius,sin(a0)*radius*.70-94.0*(1.0-gather)*j*s);
            dim=vec2(8.0+11.0*h,2.0+3.5*j)*s;
            ang=a0+PI0*.5;role=id<24.0?10.0:11.0;tone=id<24.0?.25:.77;
            opacity=env(t,.055,.15,hit-.012,hit+.045)*(.24+.48*j);
        }else if(id>=48.0&&id<96.0){
            float born=hit+.038*k;
            float release=range01(t,born,1.0);
            float drift=1.0-pow(1.0-release,3.0);
            float sector=TAU0*floor(h*6.0)/6.0;
            float a0=sector+(j-.5)*.52+(id<72.0?.0:.32);
            vec2 v=unit(a0);
            p=target_px+vec2(v.x,v.y*.78)*(9.0+(39.0+64.0*k)*drift)*s;
            dim=(id<72.0?vec2(8.0+15.0*h,4.0+6.0*j):vec2(10.0+19.0*h,2.0+3.0*j))*s*(1.0-.57*release);
            ang=a0+.36*release*(j-.5);role=id<72.0?11.0:10.0;tone=id<72.0?.76:.27;
            opacity=env(t,born,born+.024,hit+.105,1.0)*pow(1.0-release,1.1)*(.28+.51*h);
        }
    }else if(kind>=7 && kind<=26){
        // New attack kinds: family-specific analytic path and a dedicated textured
        // main silhouette, herald/impact lights and sequential trail particles.
        bool thrown=kind<=11;
        bool beam=kind>=12&&kind<=16;
        bool fall=kind>=17&&kind<=21;
        bool curved=kind>=22;
        float u=range01(t,.20,hit);
        float advance=beam||fall||curved?ease(u):u;
        float curve=curved?(kind==25?118.0:kind==24?64.0:88.0)*s:(kind==10?30.0*s:kind==8||kind==9?14.0*s:0.0);
        vec2 head=path_at(advance,curve);
        vec2 tangent=direction(path_at(max(0.0,advance-.023),curve),path_at(min(1.0,advance+.023),curve));
        if(fall){
            head=target_px+vec2(0.0,-176.0)*s*(1.0-advance);
            tangent=vec2(0.0,1.0);
        }
        if(beam){head=mix(source_px,target_px,advance);tangent=d;}
        float angle=atan(tangent.y,tangent.x);
        float charge=env(t,.015,.09,.18,.26);
        float travel=env(t,.17,.24,.65,.75);
        if(id==0.0){
            role=float(kind)+8.0;
            opacity=travel;
            if(thrown){
                float longshot=kind==7||kind==10||kind==11?1.0:0.0;
                dim=mix(vec2(94.0),vec2(154.0,63.0),longshot)*s;
                p=head-tangent*dim.x*.27*longshot;ang=angle;
            }else if(beam){
                float len=max(1.0,dist*advance);
                p=mix(source_px,head,.5);dim=vec2(len+4.0*s,(kind==12?116.0:kind==15?103.0:82.0)*s);
                ang=theta;opacity=env(t,.21,.34,.69,.86);
            }else if(fall){
                p=head;ang=0.0;
                dim=vec2(kind==17?123.0:kind==18?116.0:kind==20?112.0:80.0)*s;
                if(kind==19||kind==21){
                    vec2 origin=target_px-vec2(0.0,176.0*s);
                    p=mix(origin,head,.5);dim=vec2(max(1.0,length(head-origin)),(kind==19?84.0:100.0)*s);
                    ang=PI0*.5;
                }
            }else{
                p=head;dim=vec2(176.0,kind==24?77.0:122.0)*s;ang=angle;
                if(kind==25){dim=vec2(180.0,84.0)*s;p=head-tangent*dim.x*.27;}
            }
        }else if(id==1.0){
            p=fall?target_px:source_px;
            dim=vec2(fall?138.0:100.0)*s;role=5.0;
            ang=t*(fall?-2.0:2.8);opacity=(fall?env(t,.06,.22,.58,.71):charge)*.63;
        }else if(id==2.0){
            p=target_px;dim=vec2(66.0+122.0*ease(burst))*s;role=6.0;opacity=impact*.78;
        }else if(id==3.0){
            p=target_px;dim=vec2(60.0+142.0*ease(burst))*s;role=7.0;opacity=impact*.57;
        }else if(id==4.0){
            p=head;dim=vec2(93.0)*s;role=8.0;opacity=travel*.26;ang=angle;
        }else if(id==5.0 && curved){
            float delay=kind==23?.10:.17;
            p=path_at(max(0.0,advance-delay),curve);dim=vec2(125.0,82.0)*s;
            ang=angle-.22;role=kind==24?32.0:kind==25?33.0:4.0;opacity=travel*.34;
        }else if(id==6.0 && (kind==9||kind==18||kind==21)){
            p=target_px;dim=vec2((80.0+84.0*burst)*s);role=5.0;opacity=impact*.39;ang=-t*1.9;
        }else if(id==7.0){
            p=target_px;dim=vec2(37.0+24.0*burst)*s;role=9.0;opacity=impact*.72;ang=theta;
        }else if(id<48.0){
            if(t<.25){
                float cu=range01(t,.015,.23);float a=TAU0*k+t*(1.4+2.0*j);
                p=(fall?target_px:source_px)+unit(a)*(14.0+(32.0+29.0*h)*(1.0-ease(cu)))*s;
                dim=vec2(7.0+13.0*k,2.0+4.0*h)*s;ang=a+PI0*.5;role=10.0;
                opacity=charge*(.30+.57*h);
            }else if(beam){
                float w=fract(k+t*(1.5+1.3*h));
                float jitter=kind==13?sin(w*25.0)*24.0:(kind==15?sin(w*14.0-t*8.0)*24.0:0.0);
                p=mix(source_px,head,w)+ortho(d)*(jitter+(h-.5)*(16.0+23.0*j))*s;
                dim=vec2(10.0+18.0*j,2.0+3.2*h)*s;ang=theta;role=kind==14?11.0:(id<24.0?10.0:9.0);
                opacity=env(t,.24,.32,.71,.86)*(.36+.54*k);
            }else{
                float lag=.025+.27*k;float f=max(0.0,advance-lag);
                vec2 v=direction(path_at(max(0.0,f-.02),curve),path_at(min(1.0,f+.02),curve));
                p=path_at(f,curve)+ortho(v)*(h-.5)*(13.0+46.0*lag)*s;
                if(fall){
                    v=vec2(0.0,1.0);
                    p=target_px+vec2((h-.5)*43.0,-176.0*(1.0-f)-(j*11.0))*s;
                }
                ang=atan(v.y,v.x);dim=vec2(7.0+22.0*h,2.0+5.0*j)*s;
                role=(kind==7||kind==20||kind==11)?11.0:(kind==8||kind==9?9.0:10.0);
                opacity=travel*(1.0-lag)*(.30+.70*j)*(advance>lag?1.0:0.0);
            }
        }else if(id<112.0){
            float release=range01(t,hit-.012+.05*k,1.0);
            float a=k*TAU0+.31*h;vec2 v=unit(a);
            float radius=(42.0+100.0*pow(h,1.42))*s;
            p=target_px+v*(9.0+radius*ease(release))+vec2(0,12.0*release*release*s);
            dim=vec2(4.0+15.0*j,2.2+7.0*k)*s*(1.0-.55*release);
            ang=a+.25*release;
            role=(kind==7||kind==14||kind==20)?11.0:(id<68.0?10.0:9.0);
            opacity=env(t,hit-.02+.025*k,hit+.035+.055*k,hit+.11,1.0)*(1.0-release)*(.35+.56*h);
        }
    }else if(kind==31){
        // Local magitek assembly: three meshing wheels, independently rotating
        // and settling together at the unchanged .45 entry reveal.
        float lockIn=ease(range01(t,.035,.43));
        float spin=1.60*ease(range01(t,.035,.45))+.20*ease(range01(t,.49,.78));
        float release=range01(t,.66,1.0);
        float body=env(t,.025,.14,.68,1.0);
        vec2 foot=target_px+vec2(0.0,36.0)*z;
        if(id==0.0||id==4.0||id==5.0){
            bool main=id==0.0;
            float side=id==4.0?-1.0:1.0;
            // 16:10 tooth ratio; pitch radii .65*72 and .65*46.
            // At lock distance ~76.5, both pitch circles meet. Small
            // gears rotate in opposition at the matched angular ratio.
            vec2 axis=vec2(side*67.0,-side*37.0);
            p=target_px+(main?vec2(0.0):axis*(1.42-.42*lockIn+.20*release))*z;
            dim=vec2(main?144.0:92.0)*z*(.84+.16*lockIn);
            ang=main?spin:(-1.60*spin+(side<0.0?.08:.40));
            role=39.0;age=main?0.0:1.0;tone=main?.24:.78;
            opacity=body*(main?.82:.72)*(1.0-.47*release);
        }else if(id==1.0){
            p=foot;dim=vec2(117.0+75.0*lockIn,53.0+32.0*lockIn)*z;
            role=39.0;age=2.0;tone=.26;ang=-.22*(1.0-lockIn);
            opacity=body*.59;
        }else if(id==2.0){
            p=target_px;dim=vec2(55.0+46.0*lockIn)*z;
            role=6.0;opacity=env(t,.36,.44,.47,.67)*.45;
        }else if(id==3.0){
            p=foot;dim=vec2(181.0,84.0)*z;
            role=8.0;opacity=body*.24;
        }else if(id==6.0||id==7.0){
            float side=id==6.0?-1.0:1.0;
            vec2 axis=vec2(side*67.0,-side*37.0);
            p=target_px+axis*(.44+.19*(1.0-lockIn))*z;
            dim=vec2(43.0,12.0)*z;ang=atan(axis.y,axis.x);
            role=10.0;tone=.81;opacity=env(t,.20,.36,.47,.68)*.61;
        }else if(id>=8.0&&id<36.0){
            float group=mod(id-8.0,6.0);
            float a0=group*TAU0/6.0+(h-.5)*.37+spin;
            float pull=ease(range01(t,.045+.025*j,.43));
            float radius=(59.0+35.0*(1.0-pull)+8.0*k)*z;
            p=target_px+unit(a0)*radius;
            dim=vec2(7.0+6.0*j,3.0+3.0*h)*z;
            ang=a0+PI0*.5;role=11.0;tone=id<22.0?.25:.81;
            opacity=env(t,.08,.18,.42,.55)*(.28+.49*h);
        }else if(id>=36.0&&id<83.0){
            float born=.435+.10*j;
            float f=range01(t,born,1.0);
            float drift=1.0-pow(1.0-f,2.6);
            float a0=floor(k*3.0)*TAU0/3.0+(h-.5)*.72+spin*.18;
            vec2 axis=unit(a0);
            p=target_px+axis*(18.0+(22.0+55.0*j)*drift)*z+vec2(0.0,-18.0*f)*z;
            dim=vec2(6.0+12.0*h,2.0+5.0*j)*z*(1.0-.52*f);
            ang=a0;role=id<57.0?10.0:11.0;tone=id<57.0?.8:.26;
            opacity=env(t,born,born+.035,.65,1.0)*(.28+.49*h)*(1.0-f);
        }
    }else if(kind>=27 && kind<=36){
        // Local entries: each textured silhouette leaves transparent openings.
        // A shallow ground ring and sparse rising flecks anchor it to the real unit.
        float open=ease(range01(t,.03,.43)), release=range01(t,.36,1.0);
        float body=env(t,.025,.14,.56,1.0),peak=env(t,.17,.43,.48,.78);
        vec2 foot=target_px+vec2(0.0,36.0)*z;
        if(id==0.0){
            p=target_px+vec2(0.0,-7.0)*z;
            dim=vec2((kind==31?176.0:kind==29?147.0:kind==36?180.0:151.0)*( .69+.31*open),
                (kind==27||kind==34?225.0:kind==35?174.0:195.0))*z;
            role=float(kind)+8.0;ang=0.0;opacity=body*.88;
        }else if(id==1.0){
            p=foot;dim=vec2(132.0+96.0*open,66.0+45.0*open)*z;
            role=(kind==31||kind==33||kind==34)?5.0:12.0;ang=0.0;opacity=body*.63;
        }else if(id==2.0){
            p=target_px;dim=vec2(75.0+70.0*peak)*z;role=6.0;opacity=peak*.46;
        }else if(id==3.0){
            p=foot;dim=vec2(176.0+58.0*release,87.0+28.0*release)*z;role=8.0;opacity=body*.34;
        }else if(id==4.0 && (kind==31||kind==33||kind==34)){
            p=target_px;dim=vec2(98.0+66.0*open)*z;role=5.0;ang=t*(kind==31?-1.7:1.9);opacity=peak*.52;
        }else if(id<102.0){
            float began=.03+.38*k;float f=range01(t,began,min(.99,began+.47+.24*h));
            float a=h*TAU0;
            if(kind==29||kind==31||kind==33||kind==36)a+=f*2.7;
            float rad=(20.0+60.0*j)*(1.0+.32*f)*z;
            float rise=(28.0+132.0*k)*f*z;
            if(kind==30)rise=sin(PI0*f)*(30.0+76.0*k)*z;
            p=foot+vec2(cos(a)*rad,sin(a)*rad*.39-rise);
            dim=vec2(4.0+12.0*k,3.0+9.0*h)*z*(1.0-.4*f);
            role=(kind==27||kind==30||kind==31)?11.0:(kind==35?14.0:(kind==29||kind==28?10.0:9.0));
            ang=a+.5*f;
            opacity=env(t,began,began+.07,min(.94,began+.25),min(.99,began+.47+.24*h))*(.32+.58*j);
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
    float r=length(q);
    // These two authored cores finish with rim(q,.99). Beyond exactly
    // that radius their additive alpha was zero: avoid expensive fragments.
    if(((kind==18 && v_role==26.0)||(kind==31 && v_role==39.0)) && r>=.99) discard;
    float a=atan(q.y,q.x);
    float mask=0.0, hot=0.0, tone=v_tone;
    float t=phase;
    if(v_role>=15.0 && v_role<=44.0){
        // Unified palette and high-frequency detail; every extended core has a
        // different signed shape / mask, rather than a color swap of samples.
        float id=v_role-8.0;
        float f=UV.x;
        float n=fbm(q*vec2(8.0,11.0)+vec2(-t*6.0,t*5.0+v_seed));
        float flow=fbm(vec2(f*11.0-t*19.0,q.y*5.0+v_seed));
        float ends=smoothstep(0.0,.04,f)*(1.0-smoothstep(.94,1.0,f));
        float center=exp(-r*r*9.0);
        if(id==7.0){
            // Faceted ice lance, pointed convex edge and internal fault lines.
            float blade=1.0-smoothstep(.76,.98,abs(q.x)*.74+abs(q.y)*1.55);
            float planes=softline(q.y-.25*q.x,.042)+.8*softline(q.y+.23*q.x,.046)+.6*softline(q.y,.028);
            float point=exp(-pow((f-.84)/.1,2.0)-pow(q.y/.17,2.0));
            mask=(blade*(.30+.56*n)+planes*blade*.59+point*.9)*rim(q,1.0);
            hot=planes*blade*.69+point;tone=.27+.54*n;
        }else if(id==8.0){
            // Rotating orbital sphere: rippling membrane and three elliptic bands.
            float orb=1.0-smoothstep(.64,.88,r);
            vec2 orbit=turn(q,t*5.9);float e1=length(orbit*vec2(1.0,2.6));
            float e2=length(turn(orbit,1.05)*vec2(1.0,2.6));
            float band=ringline(e1,.68,.038)+ringline(e2,.68,.043);
            float shell=ringline(r,.73+.035*sin(a*7.0-t*13.0),.055);
            mask=(orb*(.28+.52*n)+shell*.64+band*.65+center*.8)*rim(q,1.0);
            hot=band*.78+center*.84;tone=.1+.79*smoothstep(.35,.77,n);
        }else if(id==9.0){
            // Running spell seal: ring edges, heptagonal petals and radial notches.
            float ar=a-t*4.5;
            float lattice=ringline(r,.49+.10*cos(ar*7.0),.024)+ringline(r,.76,.018)+ringline(r,.65,.014);
            float marks=softline(sin(ar*14.0),.13)*ringline(r,.82,.048);
            mask=(lattice*.8+marks*.74+ringline(r,.70,.10)*(.21+.37*n)+center*.25)*rim(q,.98);
            hot=lattice*.82+marks*.51;tone=.28+.6*n;
        }else if(id==10.0){
            // Fire dart: broad taper fed by rolling, jagged flame tongues.
            float y=q.y-.12*sin(f*23.0-t*17.0);
            float w=.05+.54*pow(f,.68)*(1.0-smoothstep(.82,1.0,f));
            float flame=softline(y,w+.035)*smoothstep(.18,.77,flow);
            float tongue=softline(y-.18*sin(f*28.0-t*24.0),w*.55+.015);
            float heat=exp(-pow((f-.84)/.16,2.0)-pow(y/.18,2.0));
            mask=ends*(.83*flame+.48*tongue+.9*heat);
            hot=heat+softline(y,w*.24+.01)*.5;tone=.04+.76*f;
        }else if(id==11.0){
            // Mechanical pulse bolt: three synchronized channels, transverse hard seams.
            float rails=softline(q.y,.055)+.6*softline(abs(q.y)-.35,.045);
            float bands=step(.28,fract(f*8.0-t*8.0));
            float edge=ringline(length(vec2(q.x,q.y*.6)),.83,.035);
            mask=ends*(rails*(.68+.32*bands)+softline(q.y,.28)*.22+edge*.30);
            hot=rails*.86;tone=.26+.68*bands;
        }else if(id==12.0){
            // Flame beam: corrugated tongue plume and thin, flowing white spine.
            float y=q.y-.16*sin(f*21.0-t*17.0);
            float tongue=softline(y,(.21+.20*flow))*(.28+.72*flow);
            float tendril=softline(y-.28*sin(f*30.0-t*21.0),.10+.10*flow);
            float core=softline(y,.085);
            mask=ends*(tongue*.82+tendril*.44+core*.65);hot=core*.91;tone=.1+.73*flow;
        }else if(id==13.0||id==21.0){
            // Electric bolt and descending thunder share an electrical mask, but
            // their actual path, flow and branching geometry differ.
            float cells=f*(id==13.0?13.0:9.0);
            float cell=floor(cells),u=fract(cells);
            float a0=(rnd(cell+v_seed*17.0)-.5)*.85;
            float a1=(rnd(cell+1.0+v_seed*17.0)-.5)*.85;
            float path=mix(a0,a1,u)*sin(PI0*f);
            float core=softline(q.y-path,.049);
            float branch=softline(q.y-path-(u-.24)*.76,.026)*sin(PI0*u)*step(.58,rnd(cell+4.0));
            mask=ends*(core*.96+softline(q.y-path,.18)*.34+branch*.72);
            hot=core*.98+branch*.55;tone=.56+.25*flow;
        }else if(id==14.0){
            // Glacial beam: crystalline arrow ribs repeated along one narrow spine.
            float cell=abs(fract(f*10.0-t*6.0)-.5);
            float facets=softline(abs(q.y)-cell*.91,.043)*softline(q.y,.46);
            float core=softline(q.y,.086);
            mask=ends*(facets*.79+core*.78+softline(q.y,.39)*.25*n);
            hot=core*.9+facets*.48;tone=.38+.51*n;
        }else if(id==15.0){
            // Void: empty dark channel edged by counter-rotating filaments.
            float bend=.26+.07*sin(f*21.0-t*13.0);
            float edge=softline(abs(q.y)-bend,.046);
            float outer=softline(abs(q.y)-bend,.15)*(.25+.75*flow);
            float coils=softline(abs(q.y)-(.55+.08*cos(f*25.0+t*15.0)),.027);
            mask=ends*(edge*.92+outer*.44+coils*.38);
            hot=edge*.82;tone=.1+.64*flow;
        }else if(id==16.0){
            // Pulse: traveling packets remain distinct, their narrow edges flicker.
            float x=fract(f*6.0-t*5.5);
            float pack=smoothstep(.08,.25,x)*(1.0-smoothstep(.64,.88,x));
            float bar=softline(x-.47,.065)*softline(q.y,.57);
            float rails=softline(q.y,.10)+.46*softline(abs(q.y)-.30,.075);
            mask=ends*(pack*(rails+.17*softline(q.y,.42))+bar*.79);
            hot=bar*.87+pack*softline(q.y,.055)*.8;tone=.25+.62*pack;
        }else if(id==17.0){
            // Two broad crossing cutting edges with sharply tapered corners.
            vec2 k=turn(q,.72),l=turn(q,-.72);
            float slit=softline(k.y,.075)*pow(sat(1.0-abs(k.x)),.46)+softline(l.y,.075)*pow(sat(1.0-abs(l.x)),.46);
            float veil=softline(k.y,.19)+softline(l.y,.19);
            mask=(slit*.95+veil*.16*(.42+.58*n))*rim(q,.98);
            hot=slit*.9;tone=.3+.57*n;
        }else if(id==18.0){
            // Engraved rune stamps remain open in the center. Distinct
            // geometry for each real descending layer and each stamp fragment.
            float ar=a;
            float radial=r;
            if(v_age<.5){
                float hexs=abs(cos(mod(ar+PI0/6.0,TAU0/6.0)-PI0/6.0));
                float edge=ringline(radial*hexs,.67,.022)+ringline(radial,.86,.013);
                float inlay=ringline(radial*hexs,.58,.014)+ringline(radial,.77,.012);
                float ticks=softline(sin(ar*18.0),.15)*ringline(radial,.80,.035);
                float studs=pow(abs(cos(ar*3.0)),20.0)*ringline(radial,.55,.045);
                mask=(edge*.84+inlay*.61+ticks*.73+studs*.51+ringline(radial,.73,.065)*n*.27)*rim(q,.99);
                hot=edge*.72+studs*.47;tone=mix(v_tone,.52,.36*n);
            }else if(v_age<1.5){
                float tris=abs(cos(mod(ar+PI0/3.0,TAU0/3.0)-PI0/3.0));
                float lattice=ringline(radial*tris,.43,.024)+ringline(radial*tris,.34,.013);
                float arc=ringline(radial,.78,.018)*(.42+.58*pow(abs(cos(ar*3.0)),3.0));
                float etch=softline(sin(ar*9.0),.13)*ringline(radial,.66,.054);
                mask=(lattice*.91+arc*.56+etch*.69+ringline(radial*tris,.40,.08)*flow*.23)*rim(q,.99);
                hot=lattice*.79+etch*.42;tone=mix(v_tone,.52,.29*flow);
            }else if(v_age<2.5){
                float hexs=abs(cos(mod(ar+PI0/6.0,TAU0/6.0)-PI0/6.0));
                float stamp=ringline(radial*hexs,.62,.024)+ringline(radial,.81,.018);
                float lockMarks=pow(abs(cos(ar*3.0)),10.0)*ringline(radial,.70,.07);
                mask=(stamp*.79+lockMarks*.62)*rim(q,.99);hot=stamp*.63;tone=.22+.40*n;
            }else{
                float hexs=abs(cos(mod(ar+PI0/6.0,TAU0/6.0)-PI0/6.0));
                float breaks=smoothstep(.26,.53,abs(sin(ar*3.0+.34*t)));
                float edge=ringline(radial*hexs,.69,.022)+ringline(radial,.82,.018);
                float fracture=softline(sin(ar*6.0),.11)*ringline(radial,.61,.13);
                mask=(edge*.82+fracture*.54+ringline(radial,.75,.075)*flow*.20)*breaks*rim(q,.99);
                hot=edge*.74*breaks+fracture*.38;tone=mix(v_tone,.52,.25*n);
            }
        }else if(id==19.0){
            // Light pillar: lit rectangular colonnade tapering into a focal point.
            float g=.21+.13*smoothstep(.15,.8,f);
            float columns=softline(q.y,.075)+softline(abs(q.y)-g,.043)+.55*softline(abs(q.y)-g*1.65,.036);
            float cloud=softline(q.y,.48)*(.31+.69*flow);
            mask=ends*(columns*.88+cloud*.2);hot=columns*.9;tone=.58+.28*flow;
        }else if(id==20.0){
            // Ice shatter: radial five-sided prisms, crossing shard reflections.
            float wedge=abs(fract(a/TAU0*5.0+.5)-.5);
            float spear=softline(wedge,.11)*smoothstep(.16,.38,r)*(1.0-smoothstep(.73,.99,r));
            float facet=softline(wedge-(.13+.12*r),.027)*ringline(r,.57,.23);
            mask=(spear*.83+facet*.35+center*.50)*rim(q,1.0);
            hot=spear*.74+facet*.63;tone=.24+.67*n;
        }else if(id==23.0){
            // One tapered blade per quad: the vertex stage sends a matched
            // pair along true opposing paths, rather than drawing two at once.
            float arch=q.x-.06-.56*(1.0-q.y*q.y);
            float taper=pow(sat(1.0-abs(q.y)),.69);
            float edge=softline(arch,.034+.018*taper);
            float body=softline(arch+.13,.10+.09*taper)*(.38+.62*n);
            float veins=softline(arch+.13+.051*sin(q.y*19.0-f*7.0-t*11.0),.022);
            float haze=softline(arch+.09,.25)*(.21+.48*flow);
            mask=(edge*.92+body*.57+veins*body*.55+haze*.26)*taper*rim(q,.99);
            hot=(edge*.95+veins*body*.44)*taper;
            tone=mix(v_tone,.42,.24*n);
        }else if(id==26.0){
            // One claw per quad with a pointed leading edge, serrated wake,
            // and thin internal hot streak; the other strokes are real slots.
            float cut=q.y-.15*sin(f*PI0)-.19*(f-.45);
            float taper=smoothstep(.015,.19,f)*(1.0-smoothstep(.79,.99,f));
            float core=softline(cut,.046+.043*taper);
            float veil=softline(cut,.14+.15*taper)*(.28+.72*flow);
            float serr=softline(cut+.10+.05*sin(f*31.0-t*17.0),.045);
            float nose=exp(-pow((f-.78)/.15,2.0)-pow((cut)/.15,2.0));
            mask=(core*.91+veil*.61+serr*.39+nose*.52)*taper;
            hot=(core*.86+nose*.55)*taper;
            tone=mix(v_tone,.37,.25*n);
        }else if(id==22.0){
            // Original crescent unchanged; heavy arcs use separate strokes.
            float k=length(q-vec2(-.38,0.0));
            float cres=ringline(k,.88,.036);
            float broad=ringline(k,.77,.13)*(.35+.65*n);
            float v=1.0-smoothstep(.80,1.0,abs(q.y));
            cres+=ringline(k,.66,.022)*.46;
            mask=(cres*.88+broad*.51)*v*rim(q,.99);hot=cres*.86;tone=.2+.73*n;
        }else if(id==24.0){
            // Wisp: crossing translucent silk ribbons with braided internal light.
            float fy=.25*sin(f*15.0-t*12.0);
            float ribbon=softline(q.y-fy,.17+.07*flow)+softline(q.y+fy*.73,.11);
            float thread=softline(q.y-fy,.028)+softline(q.y+fy*.73,.035);
            mask=ends*(ribbon*.46+thread*.84);hot=thread*.85;tone=.48+.45*flow;
        }else if(id==25.0){
            // Comet: bright orb at the nose, serrated asymmetric vapor tail.
            float head=exp(-pow((f-.83)/.13,2.0)-pow(q.y/.24,2.0));
            float tail=softline(q.y-.08*sin(f*21.0-t*13.0),.09+.28*f)*(.28+.72*flow);
            mask=ends*(head*.98+tail*.68);hot=head*.99+tail*.3;tone=.15+.75*f;
        }else{
            // Local entry silhouettes, each with independent geometric and temporal
            // motifs. The original lower ring anchors all these to the unit.
            float plume=smoothstep(-.94,-.64,q.y)*(1.0-smoothstep(.76,.99,q.y));
            float open=smoothstep(.03,.39,t);
            if(id==27.0){
                float prism=1.0-smoothstep(.65,.88,abs(q.x)*1.23+abs(q.y)*.68);
                float facets=softline(q.x-.4*q.y,.043)+softline(q.x+.4*q.y,.037)+.7*softline(q.x,.023);
                mask=(prism*.26*n+prism*facets*.9+center*.32)*plume;
                hot=facets*prism*.82;tone=.28+.57*n;
            }else if(id==28.0){
                float w=.25+.20*(1.0-q.y)*.5;
                float tongue=softline(q.x-.17*sin(q.y*12.0-t*17.0),w)*smoothstep(.21,.79,n);
                float core=softline(q.x+.12*sin(q.y*16.0-t*20.0),.12);
                mask=(tongue*.86+core*.34)*plume;hot=core*.68;tone=.12+.66*n;
            }else if(id==29.0){
                float path=.4*sin(q.y*3.7+t*2.4);
                float vines=softline(q.x-path,.035)+softline(q.x+path,.041);
                float leaves=softline(abs(q.x)-(.26+.16*sin(q.y*13.0)),.09)*(.4+.6*n);
                mask=(vines*.87+leaves*.34)*plume;hot=vines*.68;tone=.35+.5*n;
            }else if(id==30.0){
                float axis=pow(abs(sin(a*3.0)),19.0)*ringline(r,.53,.32);
                float branch=pow(abs(cos(a*6.0+r*7.0)),16.0)*ringline(r,.66,.16);
                mask=(axis*.85+branch*.54+ringline(r,.76,.045)*.52+center*.26)*rim(q,.99);
                hot=axis*.77;tone=.3+.6*n;
            }else if(id==31.0){
                // Independent wheels move/rotate in vertex space. A clear
                // central hole, etched metal rims and tapered tooth shoulders
                // keep the actual board actor readable under the assembly.
                float ar=a;
                if(v_age<1.5){
                    float teeth=v_age<.5?16.0:10.0;
                    float tooth=.65+.070*smoothstep(-.34,.51,cos(ar*teeth));
                    float rimEdge=ringline(r,tooth,.024);
                    float shoulder=smoothstep(.49,.57,r)*(1.0-smoothstep(tooth-.018,tooth+.012,r));
                    float collar=ringline(r,.48,.019)+ringline(r,.32,.013);
                    float spokes=pow(abs(cos(ar*(v_age<.5?4.0:3.0))),16.0)*ringline(r,.40,.095);
                    float rivets=pow(abs(cos(ar*teeth*.5)),22.0)*ringline(r,.55,.027);
                    float etch=softline(sin(ar*teeth),.115)*ringline(r,.61,.033);
                    mask=(rimEdge*.93+shoulder*(.24+.30*n)+collar*.61+spokes*.47+rivets*.72+etch*.40)*rim(q,.99);
                    hot=rimEdge*.72+rivets*.56+etch*.34;tone=mix(v_tone,.54,.29*n);
                }else{
                    float ring=ringline(r,.72,.032)+ringline(r,.56,.020);
                    float teeth=pow(abs(cos(ar*8.0)),12.0)*ringline(r,.63,.065);
                    float traces=softline(sin(ar*12.0),.14)*ringline(r,.82,.040);
                    mask=(ring*.72+teeth*.64+traces*.51)*rim(q,.99);
                    hot=teeth*.60+ring*.52;tone=.25+.41*n;
                }
            }else if(id==32.0){
                float jaws=softline(abs(q.x)-(.26+.1*sin(q.y*8.0+t*6.0)),.055);
                float shade=softline(q.x,.43)*smoothstep(.31,.77,n);
                mask=(jaws*.65+shade*.31)*plume;hot=jaws*.59;tone=.10+.77*n;
            }else if(id==33.0){
                float ar=a+t*1.4;
                float edge=ringline(r,.61+.09*sin(ar*5.0),.038);
                float star=pow(abs(cos(ar*3.0)),13.0)*exp(-r*r*2.6);
                mask=(edge*.9+star*.62+center*.38+ringline(r,.78,.023)*.45)*rim(q,.99);
                hot=edge*.79+star*.63;tone=.25+.7*n;
            }else if(id==34.0){
                float columns=softline(q.x,.055)+.78*softline(abs(q.x)-.31,.056)+.48*softline(abs(q.x)-.58,.048);
                float flare=pow(abs(cos(a*4.0)),15.0)*exp(-r*r*3.0);
                mask=(columns*.65*plume+flare*.61+center*.45)*rim(q,.99);
                hot=columns*.75+flare*.57;tone=.62+.36*n;
            }else if(id==35.0){
                float arch=abs(q.y+.27+.42*q.x*q.x);
                float wings=softline(arch-.15*abs(q.x),.077);
                float feather=softline(sin(abs(q.x)*15.0+q.y*4.0+t*4.0),.26)*wings;
                mask=(wings*.54+feather*.68+center*.24)*rim(q,.98);
                hot=feather*.74;tone=.4+.55*n;
            }else{
                // Ghost gate: arch contour opens on two independent translucent sides.
                float arch=length(vec2(q.x*.92,(q.y+.14)*.76));
                float sides=softline(abs(q.x)-(.42+.08*open),.051)*(1.0-smoothstep(.3,.88,abs(q.y)));
                float halo=ringline(arch,.63,.041);
                mask=(sides*.75+halo*.65+ringline(arch,.77,.023)*.45+center*.18*n)*plume;
                hot=sides*.74+halo*.51;tone=.20+.7*n;
            }
        }
        mask=clamp(mask,0.0,1.0);
    }else if(v_role==2.0){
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
