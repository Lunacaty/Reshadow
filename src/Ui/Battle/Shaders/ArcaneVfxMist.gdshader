shader_type canvas_item;
render_mode unshaded, blend_mix;
// A separate textured, chromatic underlay keeps luminous cores readable even over
// the bright sandstone or white frost boards. Small bounded quads, no screen-copy.
uniform vec2 source_px;
uniform vec2 target_px;
uniform float phase = 0.0;
uniform float strength = 1.0;
uniform int kind = 0;
uniform int tier = 0;
uniform vec4 primary : source_color = vec4(.25,.85,1.0,1.0);
uniform vec4 secondary : source_color = vec4(1.0,.85,.45,1.0);
varying float opacity;
varying float seed;
varying float shade;
varying float role;
float sat(float x){return clamp(x,0.0,1.0);}
float rnd(float x){return fract(sin(x*91.3458+17.37)*43758.5453);}
float env(float t,float a,float b,float c,float d){return smoothstep(a,b,t)*(1.0-smoothstep(c,d,t));}
vec2 unit(float a){return vec2(cos(a),sin(a));}
vec2 normal(vec2 v){return length(v)>.1?normalize(v):vec2(1.0,0.0);}
vec2 perp(vec2 v){return vec2(-v.y,v.x);}
vec2 rot(vec2 v,float a){return vec2(cos(a)*v.x-sin(a)*v.y,sin(a)*v.x+cos(a)*v.y);}
void vertex(){
 float i=floor(INSTANCE_CUSTOM.r*255.0+.5),k=rnd(i+3.0),h=rnd(i+19.0),j=rnd(i+58.0);
 float t=phase,z=clamp(strength,.3,2.0),ang=0.0;
 vec2 p=target_px, dim=vec2(0);
 opacity=0.0;seed=k;shade=h;role=0.0;
 vec2 d=normal(target_px-source_px);float dist=length(target_px-source_px);
 float u=sat((t-.20)/.45),b=sat((t-.635)/.365);
 float wave=env(t,.61,.67,.74,1.0);
 if(kind<=3){
   float travel=env(t,.15,.24,.65,.78);
   if(i==0.0 && kind==1){
     p=mix(source_px,target_px,.5);dim=vec2(dist+10.0,128.0*z);ang=atan(d.y,d.x);role=1.0;
     opacity=env(t,.09,.25,.72,.91)*.49;
   }else if(i<13.0 && t<.68){
     float lag=.03+.33*k;float f=max(0.0,u-lag);
     if(kind==2) p=target_px+vec2(-55,-216)*z*(1.0-f)+vec2((h-.5)*28.0,j*11.0);
     else if(kind==1) p=mix(source_px,target_px,k)+perp(d)*(h-.5)*83.0*z;
     else p=mix(source_px,target_px,f)+perp(d)*(sin(f*3.14159)*(kind==3?88.0:12.0)*z+(h-.5)*35.0*z);
     dim=vec2(38.0+55.0*h,21.0+42.0*j)*z;ang=kind==2?1.3:atan(d.y,d.x);
     opacity=travel*(.24+.33*k);
   }else if(i<32.0){
     p=target_px+unit(k*6.283185)*(12.0+(28.0+81.0*h)*b)*z;
     dim=vec2(30.0+58.0*j,19.0+42.0*h)*z*(.75+.42*b);
     ang=k*6.283+b*.65;opacity=wave*(.24+.40*k)*(1.0-b);
   }
 }else if(kind<=5){
   vec2 foot=target_px+vec2(0,36.0*z);
   float f=sat((t-.04)/.92);
   if(i==0.0){
      p=foot;dim=vec2(235.0,130.0)*z;role=2.0;opacity=env(t,.01,.18,.5,1.0)*.39;
   }else if(i<27.0){
      float a=k*6.283+t*1.7;
      p=foot+vec2(cos(a)*(34.0+45.0*h),sin(a)*(14.0+26.0*h)-(22.0+104.0*j)*f)*z;
      dim=vec2(26.0+52.0*h,32.0+66.0*j)*z;ang=a*.4;
      opacity=env(t,.08,.22,.57,1.0)*(.16+.28*k);
   }
 }else if(kind>=7&&kind<=26){
   bool beam=kind>=12&&kind<=16,fall=kind>=17&&kind<=21,curve=kind>=22;
   float a=beam||fall||curve?u*u*(3.0-2.0*u):u;
   float s=clamp(dist/260.0,.75,1.22)*z;
   float lift=curve?(kind==25?118.0:kind==24?64.0:88.0)*s:(kind==10?30.0*s:kind==8||kind==9?14.0*s:0.0);
   vec2 head=mix(source_px,target_px,a)+perp(d)*sin(a*3.14159)*lift;
   if(fall)head=target_px+vec2(0.0,-176.0)*s*(1.0-a);
   float travel=env(t,.16,.24,.65,.77);
   if(i==0.0&&beam){
      p=mix(source_px,head,.5);dim=vec2(max(1.0,dist*a)+3.0*s,(kind==12?128.0:kind==15?107.0:89.0)*s);
      ang=atan(d.y,d.x);role=kind==15?3.0:1.0;opacity=env(t,.19,.30,.71,.88)*.40;
   }else if(i<12.0&&t<.70){
      float f=max(0.0,a-(.04+.28*k));
      p=mix(source_px,target_px,f)+perp(d)*(sin(f*3.14159)*lift+(h-.5)*28.0*s);
      if(beam){p=mix(source_px,head,k)+perp(d)*(h-.5)*(kind==15?84.0:65.0)*s;}
      if(fall){p=target_px+vec2((h-.5)*34.0,-176.0*(1.0-f)-12.0*j)*s;}
      dim=vec2(28.0+42.0*h,18.0+29.0*j)*s;ang=fall?1.57:atan(d.y,d.x);
      opacity=travel*(.18+.32*k)*(a>0.014?1.0:0.0);
      if(kind==8||kind==9||kind==18)role=2.0;
   }else if(i<30.0){
      p=target_px+unit(k*6.283185)*(9.0+(21.0+64.0*h)*b)*s;
      dim=vec2(23.0+44.0*j,19.0+31.0*h)*s*(.72+.44*b);
      ang=k*6.283+b;opacity=wave*(.20+.29*k)*(1.0-b);
   }
 }else if(kind>=27&&kind<=36){
   vec2 foot=target_px+vec2(0,36.0*z);
   float f=sat((t-.04)/.91);
   if(i==0.0){
      p=foot;dim=vec2(195.0,103.0)*z;role=2.0;opacity=env(t,.02,.14,.55,1.0)*.31;
   }else if(i<23.0){
      float a=k*6.283+(kind==31||kind==33||kind==36?t*2.3:.5*t);
      float rise=(20.0+99.0*j)*f;
      if(kind==30)rise=sin(3.14159*f)*(24.0+56.0*j);
      p=foot+vec2(cos(a)*(22.0+56.0*h),sin(a)*(12.0+18.0*h)-rise)*z;
      dim=vec2(24.0+34.0*h,30.0+49.0*j)*z;ang=a*.4;
      role=(kind==32||kind==36)?3.0:0.0;
      opacity=env(t,.07,.21,.59,1.0)*(.15+.24*k);
   }
 }else{
   float f=sat(t);float cap=8.0+float(tier)*5.0;
   if(i<cap){
      p=target_px+unit(k*6.283)*(8.0+(22.0+float(tier)*9.0+32.0*j)*f)*z;
      dim=vec2(28.0+25.0*h+float(tier)*8.0)*z*(.7+.6*f);
      ang=k*6.283;opacity=env(t,.0,.12,.4,1.0)*(.14+.24*h);
   }
 }
 VERTEX=p+rot(VERTEX*dim*step(.002,opacity),ang);
}
float hash2(vec2 p){return fract(sin(dot(p,vec2(127.1,311.7)))*43758.5453);}
float noise2(vec2 p){vec2 i=floor(p),f=fract(p);f=f*f*(3.0-2.0*f);return mix(mix(hash2(i),hash2(i+vec2(1,0)),f.x),mix(hash2(i+vec2(0,1)),hash2(i+vec2(1,1)),f.x),f.y);}
float fbm(vec2 p){return noise2(p)*.56+noise2(p*2.04+vec2(3,8))*.29+noise2(p*4.09+vec2(8,2))*.14;}
void fragment(){
 if(opacity<.002) discard;
 vec2 q=UV*2.0-1.0;
 float n=fbm(q*vec2(5.0,7.0)+vec2(seed*19.0+phase*4.0,-phase*5.0));
 float detail=fbm(q*vec2(13.0,16.0)+seed*8.0);
 float r=length(q);
 float shape=exp(-dot(q,q)*2.4)*(1.0-smoothstep(.7,1.0,r))*smoothstep(.17,.83,n);
 if(role==1.0)shape=exp(-q.y*q.y*5.8)*(1.0-smoothstep(.86,1.0,abs(q.x)))*(.32+.68*n);
 if(role==2.0)shape=exp(-r*r*2.5)*(1.0-smoothstep(.85,1.0,r))*(.46+.54*n);
 if(role==3.0)shape=exp(-dot(q,q)*1.8)*(1.0-smoothstep(.78,1.0,r))*(.46+.54*n);
 vec3 saturated=mix(primary.rgb,secondary.rgb,smoothstep(.65,.96,shade));
 vec3 ink=mix(saturated*.22,saturated*.92,smoothstep(.35,.84,n+detail*.22));
 if(role==3.0)ink=mix(saturated*.08,saturated*.55,smoothstep(.43,.87,n+detail*.12));
 COLOR=vec4(ink,sat(shape*opacity*(.5+.5*detail)));
}
