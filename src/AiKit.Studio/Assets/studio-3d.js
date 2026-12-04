// studio-3d.js — a experiência imersiva do AiKit Studio (scrollytelling 3D).
//
//   Three.js        → reator central (núcleo de partículas + anéis giroscópicos), sinapses e estrelas
//   GSAP + ScrollTrigger → painéis entram em órbita, profundidade de campo, abertura da página
//   Lenis           → rolagem suave e "cinematográfica" (e a velocidade que estica as estrelas)
//
// A câmera orbita o reator conforme a rolagem: cada estação (Visão geral, Ferramentas, Revisor, Evals)
// fica em um ângulo ao redor do núcleo. O reator reage ao estado do Studio:
//   ocioso → respira devagar · processando (studio:state busy) → acelera, brilha e muda de cor
//   servidor fora do ar (studio:alarm) → pulsa em alerta
// Nada aqui é necessário para o Studio funcionar: se este arquivo não carregar, a página só rola normal.
// O 3D também precisa de WebGL: sem ele (máquina virtual, aceleração desligada), start() lança erro e o studio.js avisa.

// Bibliotecas embutidas no pacote (nada vem de CDN): funciona em rede corporativa e sem internet.
// Versões e licenças: src/AiKit.Studio/THIRD-PARTY-NOTICES.md
import * as THREE from "./lib-three.js";        // three 0.160.0 (MIT)
import { gsap, ScrollTrigger } from "./lib-gsap.js";   // gsap 3.15.1 + ScrollTrigger (licença padrão GSAP, sem custo)
import Lenis from "./lib-lenis.js";             // lenis 1.3.30 (MIT)

const COLORS = {
  cyan: new THREE.Color("#3ae6ff"),
  mint: new THREE.Color("#7df5d4"),
  violet: new THREE.Color("#a98bff"),
  alarm: new THREE.Color("#ff7a85"),
  amber: new THREE.Color("#ffc46b"),
};

const CORE_VERT = /* glsl */ `
  attribute float aSeed;
  uniform float uTime;
  uniform float uEnergy;
  uniform float uVel;
  uniform float uPx;
  varying float vA;
  varying float vSeed;
  void main() {
    vec3 p = position;
    float n = sin(p.x * 2.1 + uTime * 0.9 + aSeed * 6.2831) * sin(p.y * 2.3 - uTime * 0.7) * sin(p.z * 1.9 + uTime * 0.8);
    float breathe = 0.045 * sin(uTime * (1.1 + uEnergy * 2.4));
    p *= 1.0 + breathe + n * (0.09 + 0.22 * uEnergy);
    float ang = uVel * 0.5 * (aSeed - 0.5) + uTime * (0.04 + 0.3 * uEnergy) * (aSeed - 0.3);
    float c = cos(ang), s = sin(ang);
    p.xz = mat2(c, -s, s, c) * p.xz;
    vec4 mv = modelViewMatrix * vec4(p, 1.0);
    gl_Position = projectionMatrix * mv;
    gl_PointSize = min((1.1 + aSeed * 2.3) * uPx * (10.0 / max(-mv.z, 0.1)) * (1.0 + uEnergy * 0.7), 22.0 * uPx);
    vA = 0.35 + 0.65 * smoothstep(-1.0, 1.0, n);
    vSeed = aSeed;
  }`;

const CORE_FRAG = /* glsl */ `
  uniform vec3 uColorA;
  uniform vec3 uColorB;
  uniform float uEnergy;
  varying float vA;
  varying float vSeed;
  void main() {
    vec2 d = gl_PointCoord - 0.5;
    float r = length(d);
    if (r > 0.5) discard;
    float a = smoothstep(0.5, 0.0, r);
    vec3 col = mix(uColorA, uColorB, clamp(vSeed * 0.7 + uEnergy * 0.3, 0.0, 1.0));
    gl_FragColor = vec4(col, a * vA * (0.5 + 0.5 * uEnergy));
  }`;

const STAR_VERT = /* glsl */ `
  attribute float aEnd;
  uniform float uStretch;
  varying float vEnd;
  void main() {
    vec3 p = position * (1.0 + aEnd * uStretch);
    vEnd = aEnd;
    gl_Position = projectionMatrix * modelViewMatrix * vec4(p, 1.0);
  }`;

const STAR_FRAG = /* glsl */ `
  uniform float uAlpha;
  varying float vEnd;
  void main() { gl_FragColor = vec4(0.72, 0.92, 1.0, uAlpha * (1.0 - vEnd * 0.85)); }`;

const smooth = (t) => t * t * (3 - 2 * t);
const damp = (a, b, k, dt) => a + (b - a) * (1 - Math.exp(-k * dt));

export function start() {
  // Sem WebGL não há 3D: falha antes de mexer na página
  const probe = document.createElement("canvas");
  if (!(probe.getContext("webgl2") || probe.getContext("webgl"))) throw new Error("WebGL indisponível neste navegador");

  gsap.registerPlugin(ScrollTrigger);
  const root = document.documentElement;
  root.classList.add("fx");

  // ─────────────── rolagem suave ───────────────
  const lenis = new Lenis({ lerp: 0.085, wheelMultiplier: 0.9, smoothWheel: true });
  lenis.on("scroll", ScrollTrigger.update);
  gsap.ticker.add((t) => lenis.raf(t * 1000));
  gsap.ticker.lagSmoothing(0);

  // ─────────────── cena ───────────────
  const canvas = document.getElementById("scene");
  const renderer = new THREE.WebGLRenderer({ canvas, antialias: true, powerPreference: "high-performance" });
  const px = Math.min(devicePixelRatio || 1, 1.75);
  renderer.setPixelRatio(px);
  renderer.setClearColor(0x04080c, 1);
  const scene = new THREE.Scene();
  scene.fog = new THREE.FogExp2(0x04080c, 0.012);
  const camera = new THREE.PerspectiveCamera(42, 1, 0.1, 400);

  const reactor = new THREE.Group();
  scene.add(reactor);

  // Núcleo: esfera de partículas (Fibonacci) deformada no shader
  const N = 5200, R = 1.55;
  const pos = new Float32Array(N * 3), seed = new Float32Array(N);
  for (let i = 0; i < N; i++) {
    const y = 1 - (i / (N - 1)) * 2, r = Math.sqrt(1 - y * y), th = i * Math.PI * (3 - Math.sqrt(5));
    const shell = R * (0.82 + Math.random() * 0.22);
    pos.set([Math.cos(th) * r * shell, y * shell, Math.sin(th) * r * shell], i * 3);
    seed[i] = Math.random();
  }
  const coreGeo = new THREE.BufferGeometry();
  coreGeo.setAttribute("position", new THREE.BufferAttribute(pos, 3));
  coreGeo.setAttribute("aSeed", new THREE.BufferAttribute(seed, 1));
  const coreMat = new THREE.ShaderMaterial({
    vertexShader: CORE_VERT, fragmentShader: CORE_FRAG, transparent: true, depthWrite: false,
    blending: THREE.AdditiveBlending,
    uniforms: {
      uTime: { value: 0 }, uEnergy: { value: 0 }, uVel: { value: 0 }, uPx: { value: px },
      uColorA: { value: COLORS.cyan.clone() }, uColorB: { value: COLORS.mint.clone() },
    },
  });
  reactor.add(new THREE.Points(coreGeo, coreMat));

  // Brilho interno
  const glowTex = (() => {
    const c = document.createElement("canvas"); c.width = c.height = 128;
    const g = c.getContext("2d"), grd = g.createRadialGradient(64, 64, 0, 64, 64, 64);
    grd.addColorStop(0, "rgba(160,245,255,0.9)"); grd.addColorStop(0.25, "rgba(58,230,255,0.35)"); grd.addColorStop(1, "rgba(58,230,255,0)");
    g.fillStyle = grd; g.fillRect(0, 0, 128, 128);
    return new THREE.CanvasTexture(c);
  })();
  const glow = new THREE.Sprite(new THREE.SpriteMaterial({ map: glowTex, color: 0x3ae6ff, transparent: true, blending: THREE.AdditiveBlending, depthWrite: false }));
  glow.scale.setScalar(4.2);
  reactor.add(glow);

  // Anéis giroscópicos (cada um uma camada: processamento, memória, rede, ferramentas)
  const ringMat = (op) => new THREE.MeshBasicMaterial({ color: 0x3ae6ff, transparent: true, opacity: op, blending: THREE.AdditiveBlending, depthWrite: false });
  const rings = [
    { r: 2.25, arc: Math.PI * 1.65, axis: new THREE.Vector3(1, 0.2, 0).normalize(), speed: 0.32, tilt: [1.2, 0, 0.3], op: 0.55 },
    { r: 2.75, arc: Math.PI * 1.25, axis: new THREE.Vector3(0, 1, 0.3).normalize(), speed: -0.22, tilt: [0.3, 0.6, 0], op: 0.42 },
    { r: 3.3, arc: Math.PI * 1.8, axis: new THREE.Vector3(0.4, 0.1, 1).normalize(), speed: 0.16, tilt: [-0.5, 0.2, 0.9], op: 0.3 },
    { r: 4.0, arc: Math.PI * 0.9, axis: new THREE.Vector3(0.2, 1, -0.4).normalize(), speed: -0.11, tilt: [0.9, -0.4, 0.2], op: 0.22 },
  ].map((d) => {
    const g = new THREE.Group();
    g.rotation.set(...d.tilt);
    const mat = ringMat(d.op);
    const mesh = new THREE.Mesh(new THREE.TorusGeometry(d.r, 0.0085, 6, 220, d.arc), mat);
    g.add(mesh);
    // "pacotes de dados" correndo no anel
    const pk = new THREE.Mesh(new THREE.SphereGeometry(0.035, 8, 8), new THREE.MeshBasicMaterial({ color: 0xbff8ff, transparent: true, blending: THREE.AdditiveBlending }));
    g.add(pk);
    reactor.add(g);
    return { ...d, g, mesh, mat, pk, phase: Math.random() * 6.28 };
  });

  // Sinapses ao fundo: pontos que se ligam quando ficam perto
  const S = 120, SMAX = 1200, LINK = 9;
  const syn = Array.from({ length: S }, () => ({
    p: new THREE.Vector3((Math.random() - 0.5) * 90, (Math.random() - 0.5) * 50, -25 - Math.random() * 45),
    v: new THREE.Vector3((Math.random() - 0.5) * 0.6, (Math.random() - 0.5) * 0.4, (Math.random() - 0.5) * 0.3),
  }));
  const synPts = new THREE.BufferGeometry();
  synPts.setAttribute("position", new THREE.BufferAttribute(new Float32Array(S * 3), 3));
  const synDots = new THREE.Points(synPts, new THREE.PointsMaterial({ color: 0x5fd8ff, size: 0.18, transparent: true, opacity: 0.6, blending: THREE.AdditiveBlending, depthWrite: false }));
  const linePos = new Float32Array(SMAX * 6), lineCol = new Float32Array(SMAX * 6);
  const synLineGeo = new THREE.BufferGeometry();
  synLineGeo.setAttribute("position", new THREE.BufferAttribute(linePos, 3));
  synLineGeo.setAttribute("color", new THREE.BufferAttribute(lineCol, 3));
  const synLines = new THREE.LineSegments(synLineGeo, new THREE.LineBasicMaterial({ vertexColors: true, transparent: true, opacity: 0.55, blending: THREE.AdditiveBlending, depthWrite: false }));
  const synGroup = new THREE.Group();
  synGroup.add(synDots, synLines);
  scene.add(synGroup);

  // Estrelas que esticam com a velocidade da rolagem (viagem espacial)
  const ST = 1400, starPos = new Float32Array(ST * 6), starEnd = new Float32Array(ST * 2);
  for (let i = 0; i < ST; i++) {
    const v = new THREE.Vector3().randomDirection().multiplyScalar(45 + Math.random() * 90);
    starPos.set([v.x, v.y, v.z, v.x, v.y, v.z], i * 6);
    starEnd.set([0, 1], i * 2);
  }
  const starGeo = new THREE.BufferGeometry();
  starGeo.setAttribute("position", new THREE.BufferAttribute(starPos, 3));
  starGeo.setAttribute("aEnd", new THREE.BufferAttribute(starEnd, 1));
  const starMat = new THREE.ShaderMaterial({
    vertexShader: STAR_VERT, fragmentShader: STAR_FRAG, transparent: true, depthWrite: false, blending: THREE.AdditiveBlending,
    uniforms: { uStretch: { value: 0.004 }, uAlpha: { value: 0.55 } },
  });
  scene.add(new THREE.LineSegments(starGeo, starMat));

  // ─────────────── trajetória da câmera (órbita ligada à rolagem) ───────────────
  const ids = ["overview", "tools", "review", "evals"];
  let anchors = [];
  function measure() {
    const vh = innerHeight, top = (el) => el.getBoundingClientRect().top + scrollY;
    anchors = [{ y: 0, th: -0.55, r: 6.3, el: 0.12, k: 0 }];
    ids.forEach((id, i) => {
      const el = document.getElementById(id);
      if (!el) return;
      const a = { th: (i * Math.PI) / 2, r: 9.6, el: [0.32, -0.12, 0.38, 0.05][i], k: 1 };
      const y0 = top(el) - vh * 0.35, y1 = top(el) + el.offsetHeight - vh * 0.9;
      anchors.push({ ...a, y: y0 });
      if (y1 > y0 + 40) anchors.push({ ...a, y: y1 });   // segura a câmera enquanto a pessoa lê a estação
    });
  }
  function target(y) {
    if (y <= anchors[0].y) return anchors[0];
    for (let i = 0; i < anchors.length - 1; i++) {
      const a = anchors[i], b = anchors[i + 1];
      if (y <= b.y) {
        const t = smooth(Math.min(1, Math.max(0, (y - a.y) / Math.max(1, b.y - a.y))));
        return { th: a.th + (b.th - a.th) * t, r: a.r + (b.r - a.r) * t, el: a.el + (b.el - a.el) * t, k: a.k + (b.k - a.k) * t };
      }
    }
    return anchors[anchors.length - 1];
  }

  // ─────────────── estado (vindo do studio.js) ───────────────
  let energyTarget = 0, alarmOn = false, kick = 0;
  document.addEventListener("studio:state", (e) => { energyTarget = e.detail.state === "busy" ? 1 : 0; });
  document.addEventListener("studio:alarm", (e) => { alarmOn = !!e.detail.on; });
  document.addEventListener("studio:station", () => { kick = 1; });

  // ─────────────── mouse: paralaxe, mira e lanterna ───────────────
  const mouse = { x: 0, y: 0, sx: 0, sy: 0 };
  const fine = matchMedia("(pointer: fine)").matches;
  const ch = document.getElementById("crosshair"), chLabel = ch?.querySelector(".ch-label");
  let cam = { th: -0.55, r: 6.3, el: 0.12, k: 0 };
  addEventListener("pointermove", (e) => {
    mouse.x = (e.clientX / innerWidth) * 2 - 1;
    mouse.y = (e.clientY / innerHeight) * 2 - 1;
    if (ch && fine) {
      ch.style.setProperty("--cx", e.clientX + "px");
      ch.style.setProperty("--cy", e.clientY + "px");
      ch.classList.add("on");
      chLabel.textContent = `X ${String(Math.round(e.clientX)).padStart(4, "0")} · Y ${String(Math.round(e.clientY)).padStart(4, "0")} · θ ${String(Math.round(((cam.th * 180) / Math.PI + 360) % 360)).padStart(3, "0")}°`;
    }
  }, { passive: true });
  document.addEventListener("pointerleave", () => ch?.classList.remove("on"));

  // Painéis de vidro: inclinam com o mouse e a borda acende onde o cursor está
  if (fine) {
    document.querySelectorAll(".glass").forEach((card) => {
      card.addEventListener("pointermove", (e) => {
        if (card.matches(":focus-within")) return;   // não inclina enquanto a pessoa digita
        const r = card.getBoundingClientRect();
        const x = (e.clientX - r.left) / r.width, y = (e.clientY - r.top) / r.height;
        card.style.setProperty("--mx", (x * 100).toFixed(1) + "%");
        card.style.setProperty("--my", (y * 100).toFixed(1) + "%");
        card.style.setProperty("--rx", ((0.5 - y) * 4).toFixed(2) + "deg");
        card.style.setProperty("--ry", ((x - 0.5) * 5).toFixed(2) + "deg");
      });
      card.addEventListener("pointerleave", () => { card.style.setProperty("--rx", "0deg"); card.style.setProperty("--ry", "0deg"); });
    });
  }

  // ─────────────── painéis entram em órbita (GSAP + ScrollTrigger) ───────────────
  gsap.to(".intro-copy", { y: -140, opacity: 0, ease: "none", scrollTrigger: { trigger: ".intro", start: "top top", end: "bottom 25%", scrub: true } });
  gsap.to(".scroll-hint", { opacity: 0, ease: "none", scrollTrigger: { trigger: ".intro", start: "top top", end: "30% top", scrub: true } });

  document.querySelectorAll(".station").forEach((station, i) => {
    const inner = station.querySelector(".station-inner");
    const side = i % 2 === 0 ? 1 : -1;   // estações alternam o lado de onde chegam, como numa órbita
    gsap.fromTo(inner,
      { rotateY: 18 * side, z: -260, opacity: 0, transformPerspective: 1600 },
      { rotateY: 0, z: 0, opacity: 1, ease: "none", scrollTrigger: { trigger: station, start: "top 92%", end: "top 35%", scrub: 0.6 } });
    gsap.to(inner, {
      rotateY: -14 * side, z: -200, opacity: 0.12, ease: "none", immediateRender: false,
      scrollTrigger: { trigger: station, start: "bottom 55%", end: "bottom -5%", scrub: 0.6 },
    });
    // profundidade de campo: a estação ativa fica nítida, as outras desfocam
    ScrollTrigger.create({
      trigger: station, start: "top 55%", end: "bottom 45%", toggleClass: { targets: station, className: "is-active" },
      onEnter: () => station.classList.add("scanned"), onEnterBack: () => station.classList.add("scanned"),
    });
    gsap.from(station.querySelectorAll(".card"), {
      y: 46, opacity: 0, duration: 0.9, stagger: 0.08, ease: "power3.out",
      scrollTrigger: { trigger: station, start: "top 70%", once: true },
    });
  });

  // ─────────────── tamanho e medições ───────────────
  function resize() {
    renderer.setSize(innerWidth, innerHeight, false);
    camera.aspect = innerWidth / innerHeight;
    camera.updateProjectionMatrix();
    measure();
  }
  addEventListener("resize", resize);
  new ResizeObserver(() => { measure(); ScrollTrigger.refresh(); }).observe(document.querySelector("main"));
  resize();

  // ─────────────── laço de renderização ───────────────
  const clock = new THREE.Clock();
  let vel = 0, energy = 0, t = 0;
  const colA = COLORS.cyan.clone(), colB = COLORS.mint.clone(), tmpA = new THREE.Color(), tmpB = new THREE.Color();

  function frame() {
    const dt = Math.min(clock.getDelta(), 0.05);
    t += dt * (1 + energy * 1.5);

    // rolagem → câmera em órbita (suavizada)
    const tg = target(scrollY);
    cam.th = damp(cam.th, tg.th, 3.2, dt);
    cam.r = damp(cam.r, tg.r, 3.2, dt);
    cam.el = damp(cam.el, tg.el, 3.2, dt);
    cam.k = damp(cam.k, tg.k, 3.2, dt);
    mouse.sx = damp(mouse.sx, mouse.x, 2.5, dt);
    mouse.sy = damp(mouse.sy, mouse.y, 2.5, dt);
    const th = cam.th + mouse.sx * 0.08, el = cam.el - mouse.sy * 0.06;
    camera.position.set(Math.sin(th) * Math.cos(el) * cam.r, Math.sin(el) * cam.r, Math.cos(th) * Math.cos(el) * cam.r);
    camera.lookAt(0, 0, 0);

    // abertura de palco: nas estações o reator vai para a direita e dá espaço aos painéis
    const shift = innerWidth > 900 ? cam.k * 0.24 * innerWidth : 0;
    camera.setViewOffset(innerWidth, innerHeight, -shift, cam.k * innerHeight * 0.04, innerWidth, innerHeight);

    // velocidade da rolagem → giro dos anéis, redemoinho do núcleo e estrelas esticadas
    vel = damp(vel, Math.abs(lenis.velocity || 0), 6, dt);
    energy = damp(energy, Math.max(energyTarget, kick * 0.45), energyTarget ? 3 : 1.6, dt);
    kick = damp(kick, 0, 1.4, dt);

    // cores: ciano em repouso, violeta processando, coral em alerta (pulsando)
    const alarmPulse = alarmOn ? 0.5 + 0.5 * Math.sin(t * 3) : 0;
    tmpA.copy(COLORS.cyan).lerp(COLORS.alarm, alarmPulse * 0.8);
    tmpB.copy(COLORS.mint).lerp(COLORS.violet, energyTarget ? energy : 0).lerp(COLORS.amber, alarmPulse * 0.6);
    colA.lerp(tmpA, 1 - Math.exp(-4 * dt));
    colB.lerp(tmpB, 1 - Math.exp(-4 * dt));
    coreMat.uniforms.uColorA.value.copy(colA);
    coreMat.uniforms.uColorB.value.copy(colB);
    coreMat.uniforms.uTime.value = t;
    coreMat.uniforms.uEnergy.value = energy;
    coreMat.uniforms.uVel.value = Math.min(vel * 0.05, 3);
    glow.material.color.copy(colA);
    glow.scale.setScalar(4.2 + energy * 1.6 + Math.sin(t * 1.3) * 0.15);

    const spin = 1 + energy * 2.5 + Math.min(vel * 0.04, 4);
    rings.forEach((rg, i) => {
      rg.mesh.rotateOnAxis(rg.axis, rg.speed * spin * dt);
      rg.mat.color.copy(i % 2 ? colB : colA);
      rg.mat.opacity = rg.op * (0.8 + energy * 0.6);
      const a = rg.phase + t * (0.6 + i * 0.25) * Math.sign(rg.speed) * spin * 0.5;
      rg.pk.position.set(Math.cos(a) * rg.r, Math.sin(a) * rg.r, 0);
    });
    reactor.rotation.y += dt * 0.05 * spin;

    // sinapses
    const sp = synPts.attributes.position.array;
    let n = 0;
    for (let i = 0; i < S; i++) {
      const s = syn[i];
      s.p.addScaledVector(s.v, dt);
      if (Math.abs(s.p.x) > 46) s.v.x *= -1;
      if (Math.abs(s.p.y) > 26) s.v.y *= -1;
      if (s.p.z > -22 || s.p.z < -72) s.v.z *= -1;
      sp[i * 3] = s.p.x; sp[i * 3 + 1] = s.p.y; sp[i * 3 + 2] = s.p.z;
    }
    for (let i = 0; i < S && n < SMAX; i++)
      for (let j = i + 1; j < S && n < SMAX; j++) {
        const d = syn[i].p.distanceTo(syn[j].p);
        if (d > LINK) continue;
        const a = (1 - d / LINK) * (0.6 + energy * 0.6);
        linePos.set([syn[i].p.x, syn[i].p.y, syn[i].p.z, syn[j].p.x, syn[j].p.y, syn[j].p.z], n * 6);
        lineCol.set([colA.r * a, colA.g * a, colA.b * a, colB.r * a, colB.g * a, colB.b * a], n * 6);
        n++;
      }
    synLineGeo.setDrawRange(0, n * 2);
    synLineGeo.attributes.position.needsUpdate = true;
    synLineGeo.attributes.color.needsUpdate = true;
    synPts.attributes.position.needsUpdate = true;
    synGroup.rotation.y = cam.th * 0.25;   // o fundo gira mais devagar: sensação de profundidade

    starMat.uniforms.uStretch.value = 0.004 + Math.min(vel * 0.0035, 0.32);

    renderer.render(scene, camera);
  }

  renderer.setAnimationLoop(frame);
  document.addEventListener("visibilitychange", () => renderer.setAnimationLoop(document.hidden ? null : frame));
  requestAnimationFrame(() => canvas.classList.add("ready"));

  return {
    scrollTo(el) { lenis.scrollTo(el, { offset: -64, duration: 1.8, easing: (x) => 1 - Math.pow(1 - x, 4) }); },
  };
}
