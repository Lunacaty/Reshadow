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
 vec3 saturated=mix(primary.rgb,secondary.rgb,smoothstep(.65,.96,shade));
 vec3 ink=mix(saturated*.22,saturated*.92,smoothstep(.35,.84,n+detail*.22));
 COLOR=vec4(ink,sat(shape*opacity*(.5+.5*detail)));
}
