// aikit-core3d.js — "núcleo de energia" do AiKit em Three.js.
// Fases (todas suavizadas aqui dentro, o chamador só informa o alvo 0..1):
//   setProgress → partículas dispersas se montam no núcleo (scroll do hero)
//   setDive     → a câmera mergulha para dentro do núcleo
//   setBurst    → o núcleo se despedaça (partículas voam para fora)
//   setDock     → o núcleo se remonta como fundo vivo do chat (lento, suave, à deriva)
//   setPulse    → pulso suave enquanto o assistente trabalha; tick() a cada token
// Toda a animação das partículas roda na GPU (shader): por frame só mudam uniforms.
//
// Blazor:
//   _module = await JS.InvokeAsync<IJSObjectReference>("import", "./js/aikit-core3d.js");
//   _core   = await _module.InvokeAsync<IJSObjectReference>("init", _canvasRef);
//   await _core.InvokeVoidAsync("setPulse", 0.8);   // e "dispose" no DisposeAsync

import * as THREE from "https://cdn.jsdelivr.net/npm/three@0.160.0/build/three.module.js";

const VERT = /* glsl */ `
  attribute vec3 aStart;
  attribute float aSeed;
  uniform float uProgress;
  uniform float uBurst;
  uniform float uSoft;
  uniform float uTime;
  uniform float uPulse;
  uniform float uPx;
  varying float vAlpha;
  varying float vSeed;

  void main() {
    // Chegada escalonada: cada partícula tem seu "atraso" (aSeed)
    float p = clamp(uProgress * 1.35 - aSeed * 0.35, 0.0, 1.0);
    p = p * p * (3.0 - 2.0 * p);

    vec3 pos = mix(aStart, position, p);

    // Redemoinho enquanto viaja
    float ang = (1.0 - p) * 4.0 * (aSeed - 0.5);
    float c = cos(ang), s = sin(ang);
    pos.xz = mat2(c, -s, s, c) * pos.xz;

    // Explosão: cada partícula voa na direção do próprio raio, algumas passam pela câmera
    vec3 dir = normalize(position + vec3(0.0001));
    float b = uBurst * uBurst * (3.0 - 2.0 * uBurst);
    pos += dir * b * (2.5 + aSeed * 7.5);
    pos.z += b * (aSeed - 0.35) * 7.0;

    // Respiração + pulso suave (baixa frequência) enquanto o assistente trabalha
    float breathe = 0.035 * sin(uTime * 1.6 + aSeed * 6.2831);
    float pulse = uPulse * 0.06 * sin(uTime * 3.2 + aSeed * 6.2831);
    pos *= 1.0 + (breathe + pulse) * p;

    vec4 mv = modelViewMatrix * vec4(pos, 1.0);
    float depth = max(-mv.z, 0.001);
    gl_Position = projectionMatrix * mv;

    // uSoft aumenta e suaviza os pontos: efeito de "bokeh" barato no fundo do chat
    float size = (1.4 + aSeed * 2.4) * uPx * (9.0 / depth) * (1.0 + uPulse * 0.3) * (1.0 + uSoft * 1.7);
    gl_PointSize = min(size, 46.0 * uPx);

    vAlpha = mix(0.28, 1.0, p)
           * smoothstep(0.15, 1.3, depth)          // some ao encostar na câmera
           * (1.0 - b * 0.5)
           / (1.0 + uSoft * 1.3);
    vSeed = aSeed;
  }
`;

const FRAG = /* glsl */ `
  uniform vec3 uColorA;
  uniform vec3 uColorB;
  varying float vAlpha;
  varying float vSeed;

  void main() {
    vec2 c = gl_PointCoord - 0.5;
    float d = length(c);
    if (d > 0.5) discard;
    float a = smoothstep(0.5, 0.0, d);
    gl_FragColor = vec4(mix(uColorA, uColorB, vSeed), a * a * vAlpha);
  }
`;

const smooth = (x) => x * x * (3 - 2 * x);

export function init(canvas, opts = {}) {
  const reduce = opts.reduceMotion ?? document.documentElement.classList.contains("reduce-motion");
  const count = opts.count ?? ((navigator.hardwareConcurrency || 4) > 4 ? 9000 : 4800);

  const renderer = new THREE.WebGLRenderer({ canvas, antialias: false, alpha: true, powerPreference: "high-performance" });

  // WebGL por software (SwiftShader/WARP/llvmpipe): máquina virtual ou navegador sem GPU.
  // Nesse caso já começa no modo econômico, sem esperar a medição de FPS.
  const software = isSoftwareGl(renderer.getContext());
  const basePx = software ? 0.6 : Math.min(window.devicePixelRatio || 1, 1.75);
  let px = basePx;
  renderer.setPixelRatio(px);
  renderer.setClearColor(0x000000, 0);

  const scene = new THREE.Scene();
  const camera = new THREE.PerspectiveCamera(45, 1, 0.05, 100);
  const CAM_Z = 9;
  camera.position.set(0, 0, CAM_Z);

  const root = new THREE.Group();   // posição/escala (hero ↔ centro ↔ fundo)
  const spin = new THREE.Group();   // rotação + parallax do mouse
  root.add(spin);
  scene.add(root);

  // ── Partículas ────────────────────────────────────────────
  const target = new Float32Array(count * 3);
  const start = new Float32Array(count * 3);
  const seed = new Float32Array(count);
  const golden = Math.PI * (3 - Math.sqrt(5));
  const nShell = Math.floor(count * 0.55);
  const nCore = Math.floor(count * 0.2);
  const rings = [
    { r: 3.0, tilt: new THREE.Euler(1.2, 0.2, 0) },
    { r: 3.35, tilt: new THREE.Euler(-0.5, 0.9, 0.3) },
    { r: 2.7, tilt: new THREE.Euler(0.3, -0.7, 1.1) },
  ];
  const v = new THREE.Vector3();

  for (let i = 0; i < count; i++) {
    if (i < nShell) {
      const y = 1 - (i / (nShell - 1)) * 2;
      const r = Math.sqrt(1 - y * y);
      const th = golden * i;
      v.set(Math.cos(th) * r, y, Math.sin(th) * r).multiplyScalar(2.2 + (Math.random() - 0.5) * 0.06);
    } else if (i < nShell + nCore) {
      v.randomDirection().multiplyScalar(0.95 * Math.pow(Math.random(), 1.6));
    } else {
      const ring = rings[i % rings.length];
      const a = Math.random() * Math.PI * 2;
      v.set(Math.cos(a) * ring.r, (Math.random() - 0.5) * 0.06, Math.sin(a) * ring.r).applyEuler(ring.tilt);
    }
    target.set([v.x, v.y, v.z], i * 3);
    start.set([(Math.random() - 0.5) * 20, (Math.random() - 0.5) * 11, (Math.random() - 0.5) * 9 - 1.5], i * 3);
    seed[i] = Math.random();
  }

  // Embaralha a ordem: qualquer "prefixo" das partículas tem casca, núcleo e anéis.
  // Assim o modo leve pode desenhar só as primeiras N sem perder a forma.
  for (let i = count - 1; i > 0; i--) {
    const j = Math.floor(Math.random() * (i + 1));
    for (let k = 0; k < 3; k++) {
      [target[i * 3 + k], target[j * 3 + k]] = [target[j * 3 + k], target[i * 3 + k]];
      [start[i * 3 + k], start[j * 3 + k]] = [start[j * 3 + k], start[i * 3 + k]];
    }
    [seed[i], seed[j]] = [seed[j], seed[i]];
  }

  const geo = new THREE.BufferGeometry();
  geo.setAttribute("position", new THREE.BufferAttribute(target, 3));
  geo.setAttribute("aStart", new THREE.BufferAttribute(start, 3));
  geo.setAttribute("aSeed", new THREE.BufferAttribute(seed, 1));
  geo.boundingSphere = new THREE.Sphere(new THREE.Vector3(), 30);

  const uniforms = {
    uProgress: { value: reduce ? 1 : 0 },
    uBurst: { value: 0 },
    uSoft: { value: 0 },
    uTime: { value: 0 },
    uPulse: { value: 0 },
    uPx: { value: px },
    uColorA: { value: new THREE.Color(opts.colorA ?? "#3ae6ff") },
    uColorB: { value: new THREE.Color(opts.colorB ?? "#7df5d4") },
  };
  const pointsMat = new THREE.ShaderMaterial({
    vertexShader: VERT, fragmentShader: FRAG, uniforms,
    transparent: true, depthWrite: false, blending: THREE.AdditiveBlending,
  });
  spin.add(new THREE.Points(geo, pointsMat));

  const meshGeo = new THREE.EdgesGeometry(new THREE.IcosahedronGeometry(2.25, 1));
  const meshMat = new THREE.LineBasicMaterial({ color: 0x3ae6ff, transparent: true, opacity: 0, blending: THREE.AdditiveBlending, depthWrite: false });
  const mesh = new THREE.LineSegments(meshGeo, meshMat);
  spin.add(mesh);

  const glowTex = radialTexture();
  const glowMat = new THREE.SpriteMaterial({ map: glowTex, color: 0x3ae6ff, transparent: true, opacity: 0, blending: THREE.AdditiveBlending, depthWrite: false });
  const glow = new THREE.Sprite(glowMat);
  root.add(glow);

  // ── Estado (valor atual → alvo, suavizado por frame) ─────
  const ease = (o) => ({ v: o, t: o });
  const s = {
    progress: ease(uniforms.uProgress.value),
    dive: ease(0), burst: ease(0), dock: ease(0),
    pulse: 0, pulseBase: 0, kick: 0,
    mx: 0, my: 0, rx: 0, ry: 0,
    hero: { x: 0, y: 0, s: 1 }, docked: { x: 0, y: 0, s: 0.7 }, drift: { x: 1, y: 1 },
  };

  const onPointer = (e) => {
    s.mx = (e.clientX / window.innerWidth) * 2 - 1;
    s.my = (e.clientY / window.innerHeight) * 2 - 1;
  };
  window.addEventListener("pointermove", onPointer, { passive: true });

  function resize() {
    const w = window.innerWidth, h = window.innerHeight;
    renderer.setPixelRatio(px);
    renderer.setSize(w, h, false);
    uniforms.uPx.value = px;
    camera.aspect = w / h;
    camera.updateProjectionMatrix();
    const halfH = Math.tan(THREE.MathUtils.degToRad(camera.fov / 2)) * CAM_Z;
    const halfW = halfH * camera.aspect;
    const wide = camera.aspect > 1.1;
    s.hero = wide ? { x: halfW * 0.36, y: 0.15, s: 1 } : { x: 0, y: -halfH * 0.18, s: 0.72 };
    // Fundo do chat: maior, levemente à direita, à deriva por trás do chat e do painel
    s.docked = wide ? { x: halfW * 0.25, y: 0, s: 0.85 } : { x: 0, y: halfH * 0.2, s: 0.6 };
    s.drift = { x: halfW * 0.42, y: halfH * 0.3 };
  }
  window.addEventListener("resize", resize);
  resize();

  // No fundo o núcleo fica desfocado de propósito: renderizar em resolução menor
  // deixa mais suave e economiza GPU (o backdrop-filter dos painéis também custa).
  function setLowRes(on) {
    const next = on ? Math.max(0.6, basePx * 0.5) : basePx;
    if (next !== px) { px = next; resize(); }
  }

  // ── Loop ──────────────────────────────────────────────────
  const clock = new THREE.Clock();
  let raf = 0, running = true, t = 0;

  // Qualidade adaptativa: mede os primeiros ~2 s; abaixo de ~45 fps, resolução menor de vez
  // e avisa a página (opts.onLowPerf) para desligar efeitos caros como o backdrop-filter.
  let lowPerf = software, probeFrames = 0, probeTime = 0;
  if (software) {
    geo.setDrawRange(0, Math.floor(count * 0.3));
    queueMicrotask(() => opts.onLowPerf?.("software"));
  }
  const probe = (dt) => {
    if (lowPerf || probeFrames > 150) return;
    if (t < 0.8) return; // ignora o aquecimento
    probeFrames++; probeTime += dt;
    if (probeFrames === 150 && probeTime / probeFrames > 1 / 45) {
      lowPerf = true;
      px = Math.max(0.6, basePx * 0.5);
      geo.setDrawRange(0, Math.floor(count * 0.4)); // 40% das partículas
      resize();
      opts.onLowPerf?.("fps");
    }
  };

  let lastDraw = 0;
  function frame(now = 0) {
    raf = requestAnimationFrame(frame);
    if (document.hidden) return;
    if (lowPerf && now - lastDraw < 32) return;
    lastDraw = now;
    const raw = clock.getDelta();
    const dt = Math.min(raw, 1 / 20);
    probe(raw);
    const k = 1 - Math.pow(0.001, dt);
    for (const key of ["progress", "dive", "burst", "dock"]) s[key].v += (s[key].t - s[key].v) * k * 0.9;
    s.kick *= Math.pow(0.03, dt);
    s.pulse += (s.pulseBase + s.kick - s.pulse) * k * 0.6;

    const dive = smooth(s.dive.v), dock = smooth(s.dock.v);

    if (reduce) t += dt;
    else {
      t += dt;
      uniforms.uTime.value = t;
      spin.rotation.y += dt * (0.12 - dock * 0.085 + s.pulse * 0.25);
      s.rx += (s.my * 0.25 * (1 - dock * 0.6) - s.rx) * k * 0.5;
      s.ry += (s.mx * 0.35 * (1 - dock * 0.6) - s.ry) * k * 0.5;
      spin.rotation.x = s.rx;
      root.rotation.y = s.ry;
    }

    uniforms.uProgress.value = s.progress.v;
    uniforms.uBurst.value = s.burst.v;
    uniforms.uSoft.value = dock;
    uniforms.uPulse.value = s.pulse;
    meshMat.opacity = Math.max(0, s.progress.v - 0.55) * 0.32 * (1 + s.pulse) * (1 - s.burst.v) * (1 - dock * 0.6);
    const breath = 0.9 + 0.5 * Math.sin(t * 3.2);
    glowMat.opacity = (0.08 + s.progress.v * 0.32) * (1 + s.pulse * breath) * (1 - s.burst.v * 0.6);
    glow.scale.setScalar(5.5 * (1 + dock * 0.7 + s.pulse * 0.25));

    // Posição: hero → centro (mergulho) → fundo à deriva (dock)
    const h = s.hero;
    const bx = h.x * (1 - dive), by = h.y * (1 - dive), bs = h.s + (1 - h.s) * dive;
    const d = s.docked;
    const dx = d.x + Math.sin(t * 0.07) * s.drift.x;
    const dy = d.y + Math.sin(t * 0.053 + 1.3) * s.drift.y;
    root.position.set(bx + (dx - bx) * dock, by + (dy - by) * dock, 0);
    root.scale.setScalar(bs + (d.s - bs) * dock);

    // Câmera entra no núcleo e volta à distância normal quando ele vira fundo
    camera.position.z = CAM_Z - dive * (1 - dock) * 8.2;

    if (!lowPerf) {
      if (dock > 0.92 && px === basePx) setLowRes(true);
      else if (dock < 0.8 && px !== basePx) setLowRes(false);
    }

    renderer.render(scene, camera);
  }
  frame();

  const set = (key) => (p) => { s[key].t = clamp01(p); };
  return {
    setProgress: set("progress"),
    setDive: set("dive"),
    setBurst: set("burst"),
    setDock: set("dock"),
    /** Estado "trabalhando": 0..1 (pulso suave) */
    setPulse(p) { s.pulseBase = clamp01(p); },
    /** Impulso curto, chamado a cada token recebido */
    tick() { s.kick = Math.min(s.kick + 0.08, 0.4); },
    dispose() {
      if (!running) return;
      running = false;
      cancelAnimationFrame(raf);
      window.removeEventListener("pointermove", onPointer);
      window.removeEventListener("resize", resize);
      geo.dispose(); pointsMat.dispose(); meshGeo.dispose(); meshMat.dispose(); glowTex.dispose(); glowMat.dispose();
      renderer.dispose();
    },
  };
}

function isSoftwareGl(gl) {
  try {
    const ext = gl.getExtension("WEBGL_debug_renderer_info");
    const name = String(ext ? gl.getParameter(ext.UNMASKED_RENDERER_WEBGL) : gl.getParameter(gl.RENDERER));
    return /swiftshader|software|llvmpipe|basic render|warp/i.test(name);
  } catch {
    return false;
  }
}

function clamp01(x) { return Math.max(0, Math.min(1, Number(x) || 0)); }

function radialTexture() {
  const c = document.createElement("canvas");
  c.width = c.height = 128;
  const g = c.getContext("2d");
  const grd = g.createRadialGradient(64, 64, 0, 64, 64, 64);
  grd.addColorStop(0, "rgba(255,255,255,1)");
  grd.addColorStop(0.25, "rgba(255,255,255,0.35)");
  grd.addColorStop(1, "rgba(255,255,255,0)");
  g.fillStyle = grd;
  g.fillRect(0, 0, 128, 128);
  const tex = new THREE.CanvasTexture(c);
  tex.colorSpace = THREE.SRGBColorSpace;
  return tex;
}
