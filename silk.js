// Bends the silk artwork in a fragment shader. Falls back to the still image in CSS.
window.silk = { level: 1, zoom: 1, rise: 0.21, wind: 0, tint: [1, 1, 1], mix: 0 };
(() => {
  const root = document.documentElement;
  if (!root.classList.contains("motion")) return;
  const canvas = document.getElementById("silk");
  const gl = canvas.getContext("webgl", { antialias: false, alpha: false, powerPreference: "high-performance" });
  if (!gl) return;
  const shader = (type, source) => {
    const s = gl.createShader(type);
    gl.shaderSource(s, source);
    gl.compileShader(s);
    return s;
  };
  const program = gl.createProgram();
  gl.attachShader(program, shader(gl.VERTEX_SHADER, "attribute vec2 p;void main(){gl_Position=vec4(p,0.,1.);}"));
  gl.attachShader(program, shader(gl.FRAGMENT_SHADER, `precision highp float;
uniform vec2 res;uniform vec4 trail[7];uniform vec4 wave[5];vec2 push;float heat;uniform float t,level,zoom,rise,wind,blend;uniform vec3 tint;uniform sampler2D art;
vec3 layer(vec2 p,float s,float d){
  vec2 u=p;
  u.y+=sin(u.x*4.2+t*.42*s+d)*.035+sin(u.x*9.-t*.31*s+d*2.)*.012+wind*.09*sin(u.x*6.+t);
  u.x+=sin(u.y*5.+t*.27*s+d)*.03;
  u+=push*(.65+.35*s);
  float c=.0025+abs(wind)*.018;
  vec2 q=clamp(u,.002,.998);
  vec3 a=vec3(texture2D(art,q+vec2(c,0.)).r,texture2D(art,q).g,texture2D(art,q-vec2(c,0.)).b);
  return a*smoothstep(0.,.2,u.y)*smoothstep(1.05,.86,u.y);
}
void main(){
  vec2 p=gl_FragCoord.xy/res;p.y=1.-p.y;
  float aspect=res.x/res.y;
  push=vec2(0.);heat=0.;
  vec2 fix=vec2(aspect,1.);
  for(int i=0;i<7;i++){
    vec2 d=(p-trail[i].xy)*fix;float g=exp(-dot(d,d)*34.);float f=1.-float(i)/7.;
    push-=trail[i].zw*g*f*.55;push-=d*g*f*.09;heat+=g*f*(.12+min(length(trail[i].zw)*3.,.5));
  }
  for(int i=0;i<5;i++){
    float age=wave[i].z;if(age<0.||age>2.6)continue;
    vec2 d=(p-wave[i].xy)*fix;float r=length(d),edge=r-age*.62;
    float ring=exp(-edge*edge*190.)*exp(-age*1.5);
    push+=d/(r+.001)*ring*sin(edge*34.)*.13;heat+=ring*1.5;
  }
  vec2 u=p-.5;u.x*=min(1.,aspect/1.5);u/=zoom;u.y-=rise;u+=.5;
  vec3 c=layer(u,1.,0.);
  c+=layer((u-.5)*vec2(-1.18,1.2)+vec2(.5,.46),-.8,2.4)*.42;
  float band=exp(-pow((u.x-fract(t*.07)*1.8+.4)*5.,2.));
  c*=1.+band*.75+heat*1.25;c+=heat*dot(c,vec3(.33))*mix(vec3(.5,.42,1.),tint,blend)*.8;
  float grey=dot(c,vec3(.35,.4,.25));
  c=mix(c,grey*tint*1.7,blend);
  c=(1.-exp(-c*1.12))*level+vec3(.0196,.0196,.0314);
  c+=(fract(sin(dot(gl_FragCoord.xy,vec2(12.9898,78.233))+t)*43758.5453)-.5)*.014;
  gl_FragColor=vec4(c,1.);
}`));
  gl.linkProgram(program);
  if (!gl.getProgramParameter(program, gl.LINK_STATUS)) {
    console.warn("Silk shader unavailable", gl.getProgramInfoLog(program));
    return;
  }
  gl.useProgram(program);
  gl.bindBuffer(gl.ARRAY_BUFFER, gl.createBuffer());
  gl.bufferData(gl.ARRAY_BUFFER, new Float32Array([-1, -1, 3, -1, -1, 3]), gl.STATIC_DRAW);
  gl.enableVertexAttribArray(0);
  gl.bindAttribLocation(program, 0, "p");
  gl.vertexAttribPointer(gl.getAttribLocation(program, "p"), 2, gl.FLOAT, false, 0, 0);
  const at = {};
  for (const name of ["res", "trail", "wave", "t", "level", "zoom", "rise", "wind", "blend", "tint"]) at[name] = gl.getUniformLocation(program, name);
  let quality = Math.min(devicePixelRatio, 1.25), slow = 0, last = 0, ready = false;
  const aim = [0.5, 1.5];
  const trail = new Float32Array(28).map((_, i) => (i % 4 === 0 ? 0.5 : i % 4 === 1 ? 1.5 : 0));
  const waves = Array.from({ length: 5 }, () => [0, 0, -99]);
  const wave = new Float32Array(20);
  let next = 0;
  window.silk.ripple = (x, y) => { waves[next++ % 5] = [x / innerWidth, y / innerHeight, gsap.ticker.time]; };
  addEventListener("pointerdown", (e) => window.silk.ripple(e.clientX, e.clientY), { passive: true });
  const size = () => {
    canvas.width = Math.round(innerWidth * quality);
    canvas.height = Math.round(innerHeight * quality);
    gl.viewport(0, 0, canvas.width, canvas.height);
  };
  addEventListener("resize", size);
  addEventListener("pointermove", (e) => { aim[0] = e.clientX / innerWidth; aim[1] = e.clientY / innerHeight; }, { passive: true });
  const art = new Image();
  art.onload = () => {
    gl.bindTexture(gl.TEXTURE_2D, gl.createTexture());
    gl.texImage2D(gl.TEXTURE_2D, 0, gl.RGB, gl.RGB, gl.UNSIGNED_BYTE, art);
    for (const [key, value] of [[gl.TEXTURE_WRAP_S, gl.CLAMP_TO_EDGE], [gl.TEXTURE_WRAP_T, gl.CLAMP_TO_EDGE], [gl.TEXTURE_MIN_FILTER, gl.LINEAR]])
      gl.texParameteri(gl.TEXTURE_2D, key, value);
    size();
    ready = true;
    root.classList.add("live");
  };
  art.src = "media/current.webp";
  const s = window.silk;
  gsap.ticker.add((time) => {
    if (!ready || document.hidden || document.querySelector("dialog").open) { last = 0; return; }
    if (last && time - last > 0.034) slow++; else slow = Math.max(0, slow - 1);
    last = time;
    if (slow > 40 && quality > 0.4) { quality *= 0.7; slow = 0; size(); }
    // Each point chases the one ahead of it, so fast moves leave a longer wake.
    for (let i = 6; i >= 0; i--) {
      const k = i * 4, tx = i ? trail[k - 4] : aim[0], ty = i ? trail[k - 3] : aim[1], ease = i ? 0.3 : 0.2;
      const dx = (tx - trail[k]) * ease, dy = (ty - trail[k + 1]) * ease;
      trail[k] += dx;
      trail[k + 1] += dy;
      trail[k + 2] += (gsap.utils.clamp(-0.12, 0.12, dx * 3) - trail[k + 2]) * 0.2;
      trail[k + 3] += (gsap.utils.clamp(-0.12, 0.12, dy * 3) - trail[k + 3]) * 0.2;
    }
    waves.forEach(([x, y, start], i) => wave.set([x, y, time - start, 0], i * 4));
    gl.uniform2f(at.res, canvas.width, canvas.height);
    gl.uniform4fv(at.trail, trail);
    gl.uniform4fv(at.wave, wave);
    gl.uniform1f(at.t, time);
    gl.uniform1f(at.level, s.level);
    gl.uniform1f(at.zoom, s.zoom);
    gl.uniform1f(at.rise, s.rise);
    gl.uniform1f(at.wind, s.wind);
    gl.uniform1f(at.blend, s.mix);
    gl.uniform3f(at.tint, ...s.tint);
    gl.drawArrays(gl.TRIANGLES, 0, 3);
  });
})();
