// Single-pass raw WebGL ray-marched silver liquid mercury sculpture.
// Inspired by ThreeUI's free Liquid Form renderer contract (raw WebGL, 70 fixed steps,
// pixelRatio <= 1.5, zero external assets). Neutral studio softbox lighting — zero neon.

(function initMercuryHero() {
  const canvas = document.getElementById('hero-webgl');
  if (!canvas) return;

  const reducedMotion = (() => {
    try { return localStorage.getItem('nothing_motion') === 'reduced'; } catch { return false; }
  })();
  const gl = canvas.getContext('webgl', {
    alpha: true,
    antialias: true,
    depth: false,
    stencil: false,
    powerPreference: 'default',
    premultipliedAlpha: true,
  });

  if (!gl) {
    canvas.classList.add('webgl-fallback');
    return;
  }

  const vertSrc = `
    attribute vec2 a_pos;
    void main() {
      gl_Position = vec4(a_pos, 0.0, 1.0);
    }
  `;

  const fragSrc = `
    precision highp float;
    uniform vec2 u_res;
    uniform float u_time;
    uniform vec2 u_mouse;
    uniform float u_scroll;

    float hash31(vec3 p) {
      p = fract(p * 0.1031);
      p += dot(p, p.yzx + 33.33);
      return fract((p.x + p.y) * p.z);
    }

    float noise3(vec3 p) {
      vec3 i = floor(p);
      vec3 f = fract(p);
      f = f * f * (3.0 - 2.0 * f);
      return mix(
        mix(mix(hash31(i + vec3(0,0,0)), hash31(i + vec3(1,0,0)), f.x),
            mix(hash31(i + vec3(0,1,0)), hash31(i + vec3(1,1,0)), f.x), f.y),
        mix(mix(hash31(i + vec3(0,0,1)), hash31(i + vec3(1,0,1)), f.x),
            mix(hash31(i + vec3(0,1,1)), hash31(i + vec3(1,1,1)), f.x), f.y),
        f.z
      );
    }

    float fbm(vec3 p) {
      float v = 0.0;
      float a = 0.5;
      mat3 rot = mat3(
        0.80,  0.60, 0.00,
       -0.60,  0.80, 0.00,
        0.00,  0.00, 1.00
      );
      for (int i = 0; i < 4; i++) {
        v += a * (noise3(p) - 0.5);
        p = rot * p * 1.9 + vec3(1.7, -1.2, 0.9);
        a *= 0.5;
      }
      return v;
    }

    float mapScene(vec3 p) {
      float t = u_time * 0.30;
      float wave = sin(p.x * 2.4 + t * 1.4) * sin(p.y * 2.2 - t * 1.0) * sin(p.z * 2.3 + t * 1.2);
      float n = fbm(p * 1.35 + vec3(t * 0.45, -t * 0.28, t * 0.38));
      // Jewel-sized organic liquid-chrome form with clean silhouette margins
      float r = 0.88 + 0.22 * n + 0.065 * wave;
      return length(p) - r;
    }

    vec3 calcNormal(vec3 p) {
      vec2 e = vec2(0.0022, -0.0022);
      return normalize(
        e.xyy * mapScene(p + e.xyy) +
        e.yyx * mapScene(p + e.yyx) +
        e.yxy * mapScene(p + e.yxy) +
        e.xxx * mapScene(p + e.xxx)
      );
    }

    // Pure molten liquid-titanium studio softbox reflections (smooth broad gradients, zero thin cracks)
    vec3 studioEnv(vec3 r) {
      float sky = smoothstep(-0.85, 0.90, r.y);
      vec3 base = mix(vec3(0.05, 0.055, 0.065), vec3(0.30, 0.31, 0.33), sky);

      // Broad overhead key softbox
      float key = pow(max(dot(r, normalize(vec3(-0.42, 0.80, 0.42))), 0.0), 3.0);
      base += vec3(0.96, 0.97, 1.0) * key * 0.92;

      // Wide side wrap strip
      float rimR = pow(max(dot(r, normalize(vec3(0.92, 0.22, 0.30))), 0.0), 4.0);
      base += vec3(0.84, 0.86, 0.90) * rimR * 0.72;

      // Soft lower cool bounce card
      float bounce = pow(max(dot(r, normalize(vec3(-0.62, -0.58, 0.52))), 0.0), 2.5);
      base += vec3(0.45, 0.47, 0.52) * bounce * 0.45;

      // Gentle wide dark horizon band (liquid mercury mirror contrast without sharp lines)
      float band = exp(-pow((r.y - 0.05) * 4.2, 2.0)) * 0.52;
      base *= (1.0 - band);

      // Soft rear rim light
      float back = pow(max(dot(r, normalize(vec3(0.18, 0.35, -0.92))), 0.0), 5.0);
      base += vec3(0.76, 0.78, 0.82) * back * 0.65;
      return base;
    }

    void main() {
      vec2 frag = gl_FragCoord.xy;
      float minDim = min(u_res.x, u_res.y);
      vec2 uv = (frag - 0.5 * u_res) / max(minDim, 1.0);
      float aspect = u_res.x / max(u_res.y, 1.0);

      // Clean placement: poised on right side on desktop; discreet top-right accent on phones
      float mobileScale = aspect > 1.1 ? 1.0 : 0.72;
      vec2 shift = aspect > 1.1
        ? vec2(0.46, 0.04 + u_scroll * 0.16)
        : vec2(0.0, 0.24 + u_scroll * 0.12);
      vec2 p2 = (uv - shift) / mobileScale;

      float yaw = (u_mouse.x - 0.5) * 0.60 + u_time * 0.08;
      float pitch = (u_mouse.y - 0.5) * 0.36;
      vec3 ro = vec3(sin(yaw) * 4.4, pitch * 1.9, cos(yaw) * 4.4);
      vec3 ta = vec3(0.0);
      vec3 fw = normalize(ta - ro);
      vec3 rt = normalize(cross(vec3(0.0, 1.0, 0.0), fw));
      vec3 up = cross(fw, rt);
      vec3 rd = normalize(p2.x * rt + p2.y * up + 1.65 * fw);

      // Fixed 70-step ray march matching ThreeUI Liquid Form contract
      float t = 0.0;
      bool hit = false;
      vec3 p = ro;
      for (int i = 0; i < 70; i++) {
        p = ro + rd * t;
        float d = mapScene(p);
        if (d < 0.002) {
          hit = true;
          break;
        }
        t += d * 0.85;
        if (t > 8.5) break;
      }

      if (!hit) {
        float halo = exp(-dot(p2, p2) * 3.2) * 0.09;
        gl_FragColor = vec4(vec3(halo), halo);
        return;
      }

      vec3 n = calcNormal(p);
      vec3 v = -rd;
      vec3 r = reflect(-v, n);
      float ndv = clamp(dot(n, v), 0.0, 1.0);
      float fresnel = pow(1.0 - ndv, 2.8);

      vec3 refl = studioEnv(r);
      vec3 body = mix(refl * 0.72, refl * 1.15, fresnel);

      vec3 keyDir = normalize(vec3(-0.45, 0.82, 0.38));
      vec3 h = normalize(keyDir + v);
      float spec = pow(max(dot(n, h), 0.0), 42.0);
      body += vec3(0.98) * spec * 0.55;

      // Soft tone mapping (ACES-like curve)
      body = (body * (2.51 * body + 0.03)) / (body * (2.43 * body + 0.59) + 0.14);
      body = clamp(body, 0.0, 1.0);

      // Lower visual dominance on narrow viewports so mobile text stays effortlessly legible
      float mobileDim = aspect > 1.1 ? 0.94 : 0.28;
      float alpha = smoothstep(0.0, 0.06, ndv + 0.04) * mobileDim * clamp(1.0 - u_scroll * 0.7, 0.15, 1.0);
      gl_FragColor = vec4(body * alpha, alpha);
    }
  `;

  function compile(type, src) {
    const s = gl.createShader(type);
    gl.shaderSource(s, src);
    gl.compileShader(s);
    return gl.getShaderParameter(s, gl.COMPILE_STATUS) ? s : null;
  }

  const vs = compile(gl.VERTEX_SHADER, vertSrc);
  const fs = compile(gl.FRAGMENT_SHADER, fragSrc);
  if (!vs || !fs) {
    canvas.classList.add('webgl-fallback');
    return;
  }

  const prog = gl.createProgram();
  gl.attachShader(prog, vs);
  gl.attachShader(prog, fs);
  gl.linkProgram(prog);
  if (!gl.getProgramParameter(prog, gl.LINK_STATUS)) {
    canvas.classList.add('webgl-fallback');
    return;
  }
  gl.useProgram(prog);

  const buf = gl.createBuffer();
  gl.bindBuffer(gl.ARRAY_BUFFER, buf);
  gl.bufferData(gl.ARRAY_BUFFER, new Float32Array([-1, -1, 1, -1, -1, 1, 1, 1]), gl.STATIC_DRAW);
  const aPos = gl.getAttribLocation(prog, 'a_pos');
  gl.enableVertexAttribArray(aPos);
  gl.vertexAttribPointer(aPos, 2, gl.FLOAT, false, 0, 0);

  const uRes = gl.getUniformLocation(prog, 'u_res');
  const uTime = gl.getUniformLocation(prog, 'u_time');
  const uMouse = gl.getUniformLocation(prog, 'u_mouse');
  const uScroll = gl.getUniformLocation(prog, 'u_scroll');

  const mouse = { x: 0.5, y: 0.5, tx: 0.5, ty: 0.5 };
  let scrollProgress = 0;
  let scrollVelocity = 0;
  let lastScrollY = window.scrollY;
  let visible = true;
  let rafId = 0;
  const start = performance.now();

  function resize() {
    const dpr = Math.min(window.devicePixelRatio || 1, 1.5);
    const rect = canvas.getBoundingClientRect();
    const w = Math.max(1, Math.floor(rect.width * dpr));
    const h = Math.max(1, Math.floor(rect.height * dpr));
    if (canvas.width !== w || canvas.height !== h) {
      canvas.width = w;
      canvas.height = h;
      gl.viewport(0, 0, w, h);
    }
  }

  let timeAcc = 0;
  let lastNow = start;

  function renderFrame(elapsedSec) {
    resize();
    mouse.x += (mouse.tx - mouse.x) * 0.075;
    mouse.y += (mouse.ty - mouse.y) * 0.075;
    scrollVelocity *= 0.90;
    gl.clearColor(0, 0, 0, 0);
    gl.clear(gl.COLOR_BUFFER_BIT);
    gl.uniform2f(uRes, canvas.width, canvas.height);
    gl.uniform1f(uTime, elapsedSec);
    gl.uniform2f(uMouse, mouse.x, mouse.y);
    gl.uniform1f(uScroll, scrollProgress);
    gl.drawArrays(gl.TRIANGLE_STRIP, 0, 4);
  }

  function loop(now) {
    if (!visible) {
      rafId = 0;
      return;
    }
    const dt = Math.min(0.05, Math.max(0.001, (now - lastNow) / 1000));
    lastNow = now;
    // Scroll velocity subtly accelerates molten liquid-titanium surface swirl
    timeAcc += dt * (1.0 + Math.min(2.6, Math.abs(scrollVelocity) * 0.04));
    renderFrame(timeAcc);
    rafId = requestAnimationFrame(loop);
  }

  window.addEventListener('pointermove', (e) => {
    mouse.tx = e.clientX / Math.max(window.innerWidth, 1);
    mouse.ty = 1.0 - e.clientY / Math.max(window.innerHeight, 1);
  }, { passive: true });

  window.addEventListener('scroll', () => {
    const sy = window.scrollY;
    scrollVelocity = sy - lastScrollY;
    lastScrollY = sy;
    scrollProgress = Math.max(0, Math.min(1, sy / Math.max(window.innerHeight, 1)));
  }, { passive: true });

  window.addEventListener('resize', () => {
    if (reducedMotion) renderFrame(2.2);
    else resize();
  }, { passive: true });

  if ('IntersectionObserver' in window) {
    const io = new IntersectionObserver((entries) => {
      visible = entries[0]?.isIntersecting ?? true;
      if (visible && !reducedMotion && !rafId) rafId = requestAnimationFrame(loop);
    }, { threshold: 0.01 });
    io.observe(canvas);
  }

  if (reducedMotion) renderFrame(2.2);
  else rafId = requestAnimationFrame(loop);
})();
