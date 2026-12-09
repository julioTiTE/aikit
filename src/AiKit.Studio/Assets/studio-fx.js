// studio-fx.js — a experiência imersiva do AiKit Studio, em duas camadas independentes:
//
//   1. Coreografia da rolagem (sempre, não depende de placa de vídeo)
//      Lenis (rolagem suave) + GSAP ScrollTrigger (painéis em órbita, profundidade de campo, varredura),
//      mira de precisão e painéis de vidro que inclinam com o mouse.
//   2. Fundo animado, escolhido automaticamente:
//      • "3d"  → studio-3d.js (Three.js/WebGL): reator de partículas com shaders. Só com placa de vídeo de verdade.
//      • "2d"  → studio-2d.js (Canvas 2D): o mesmo reator desenhado na CPU, leve, para máquinas sem GPU,
//                 máquinas virtuais ou navegador com aceleração desligada.
//
// Como a escolha é feita:
//   • Antes de começar: o WebGL é pedido com failIfMajorPerformanceCaveat (o navegador recusa se for
//     emulado na CPU) e o nome do renderizador é conferido (SwiftShader, llvmpipe, Microsoft Basic Render…).
//   • Durante: um vigia mede os quadros por segundo; se o 3D ficar lento, ou se o WebGL não desenhar nada,
//     troca sozinho para o modo leve. No modo leve, se ainda estiver pesado, baixa a qualidade.
//   • Para testar: ?render=2d ou ?render=3d força um modo (fica salvo); ?render=auto volta ao automático.
//
// Os dois fundos recebem o mesmo "estado" a cada quadro (câmera em órbita, velocidade da rolagem,
// energia do reator, alerta, cores), calculado aqui uma vez só.

import { gsap, ScrollTrigger } from "./lib-gsap.js";   // gsap 3.15.1 + ScrollTrigger (licença padrão GSAP, sem custo)
import Lenis from "./lib-lenis.js";                   // lenis 1.3.30 (MIT)

// Cores em sRGB (0..1): ciano em repouso, violeta processando, coral/âmbar em alerta
const C = {
  cyan: [0.227, 0.902, 1.0],
  mint: [0.49, 0.961, 0.831],
  violet: [0.663, 0.545, 1.0],
  alarm: [1.0, 0.478, 0.522],
  amber: [1.0, 0.769, 0.42],
};

const smooth = (t) => t * t * (3 - 2 * t);
const damp = (a, b, k, dt) => a + (b - a) * (1 - Math.exp(-k * dt));
const mix3 = (a, b, t, out) => { out[0] = a[0] + (b[0] - a[0]) * t; out[1] = a[1] + (b[1] - a[1]) * t; out[2] = a[2] + (b[2] - a[2]) * t; return out; };
const median = (xs) => { const s = [...xs].sort((a, b) => a - b); return s[s.length >> 1]; };

const SOFTWARE = /swiftshader|llvmpipe|softpipe|software|basic render|mesa offscreen|subzero/i;

function rendererName(gl) {
  try {
    const ext = gl.getExtension("WEBGL_debug_renderer_info");
    return String(gl.getParameter(ext ? ext.UNMASKED_RENDERER_WEBGL : gl.RENDERER) || "");
  } catch { return ""; }
}
function release(gl) { try { gl?.getExtension("WEBGL_lose_context")?.loseContext(); } catch { } }

// O navegador tem WebGL acelerado de verdade?
export function probeGpu() {
  const strict = { failIfMajorPerformanceCaveat: true };
  const c1 = document.createElement("canvas");
  const fast = c1.getContext("webgl2", strict) || c1.getContext("webgl", strict);
  if (fast) {
    const name = rendererName(fast);
    release(fast);
    if (SOFTWARE.test(name)) return { ok: false, renderer: name, reason: `o WebGL está sendo emulado na CPU (${name})` };
    return { ok: true, renderer: name };
  }
  const c2 = document.createElement("canvas");
  const any = c2.getContext("webgl2") || c2.getContext("webgl");
  const name = any ? rendererName(any) : "";
  release(any);
  return {
    ok: false, renderer: name,
    reason: any
      ? `sem aceleração de vídeo: o WebGL só funciona emulado na CPU${name ? " (" + name + ")" : ""}`
      : "o navegador não tem WebGL (sem placa de vídeo ou aceleração de hardware desligada)",
  };
}

export async function start({ onMode = () => { } } = {}) {
  gsap.registerPlugin(ScrollTrigger);
  const root = document.documentElement;
  root.classList.add("fx");

  // ─────────────── rolagem suave ───────────────
  const lenis = new Lenis({ lerp: 0.085, wheelMultiplier: 0.9, smoothWheel: true });
  lenis.on("scroll", ScrollTrigger.update);
  gsap.ticker.lagSmoothing(0);

  // ─────────────── trajetória da câmera (órbita ligada à rolagem) ───────────────
  // Cada estação fica num ângulo ao redor do reator. Vale para os dois fundos.
  const ids = ["overview", "tools", "agents", "review", "evals"];
  let anchors = [];
  function measure() {
    const vh = innerHeight, top = (el) => el.getBoundingClientRect().top + scrollY;
    anchors = [{ y: 0, th: -0.55, r: 6.3, el: 0.12, k: 0 }];
    ids.forEach((id, i) => {
      const el = document.getElementById(id);
      if (!el) return;
      const a = { th: (i * 2 * Math.PI) / ids.length, r: 9.6, el: [0.32, -0.12, 0.22, 0.38, 0.05].at(i), k: 1 };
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

  // O que os fundos recebem a cada quadro
  const s = {
    t: 0, dt: 0, vel: 0, energy: 0, energyTarget: 0, alarmPulse: 0, shift: 0, lift: 0,
    cam: { th: -0.55, r: 6.3, el: 0.12, k: 0 },
    mouse: { x: 0, y: 0, sx: 0, sy: 0 },
    colA: [...C.cyan], colB: [...C.mint],
  };
  const tmpA = [0, 0, 0], tmpB = [0, 0, 0];

  // ─────────────── mouse: paralaxe, mira e lanterna ───────────────
  const fine = matchMedia("(pointer: fine)").matches;
  const ch = document.getElementById("crosshair"), chLabel = ch?.querySelector(".ch-label");
  addEventListener("pointermove", (e) => {
    s.mouse.x = (e.clientX / innerWidth) * 2 - 1;
    s.mouse.y = (e.clientY / innerHeight) * 2 - 1;
    if (ch && fine) {
      ch.style.setProperty("--cx", e.clientX + "px");
      ch.style.setProperty("--cy", e.clientY + "px");
      ch.classList.add("on");
      chLabel.textContent = `X ${String(Math.round(e.clientX)).padStart(4, "0")} · Y ${String(Math.round(e.clientY)).padStart(4, "0")} · θ ${String(Math.round(((s.cam.th * 180) / Math.PI + 360) % 360)).padStart(3, "0")}°`;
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

  // ─────────────── fundo: 3D ou modo leve ───────────────
  let canvas = document.getElementById("scene");
  let scene = null, mode = null, switching = false;
  let force = null;
  try { force = localStorage.getItem("aikit-render"); } catch { }
  const gpu = force === "2d" ? { ok: false, renderer: "", reason: "" } : probeGpu();

  // Um canvas que já teve contexto WebGL não aceita contexto 2D: cada troca usa um canvas novo.
  function freshCanvas() {
    const c = canvas.cloneNode(false);
    c.classList.remove("ready");
    canvas.replaceWith(c);
    canvas = c;
  }

  async function use(kind, why) {
    switching = true;
    try {
      scene?.dispose();
      scene = null;
      freshCanvas();
      if (kind === "3d") {
        const m = await import("./studio-3d.js");
        scene = m.createScene(canvas);
      } else {
        const m = await import("./studio-2d.js");
        const cores = navigator.hardwareConcurrency || 4;
        scene = m.createScene(canvas, { quality: cores <= 4 ? 1 : 0 });
      }
      mode = kind;
      root.classList.toggle("fx-lite", kind === "2d");
      scene.resize(innerWidth, innerHeight);
      const mine = canvas;   // ao trocar de modo, o canvas antigo também "perde o contexto": esse não conta
      mine.addEventListener("webglcontextlost", (e) => {
        e.preventDefault();
        if (mine === canvas && mode === "3d" && !switching) use("2d", "O WebGL parou de funcionar (contexto perdido); trocado pelo modo leve.");
      });
      requestAnimationFrame(() => canvas.classList.add("ready"));
      resetWatch();
      onMode(kind, why, gpu.renderer);
      console.info(`AiKit Studio: fundo ${kind === "3d" ? "3D (WebGL)" : "modo leve (Canvas 2D)"}. ${why}${gpu.renderer ? " Renderizador: " + gpu.renderer : ""}`);
    } finally {
      switching = false;
    }
  }

  // ─────────────── vigia de desempenho ───────────────
  const watch = { n: 0, samples: [], sum: 0, done: false };
  function resetWatch() { watch.n = 0; watch.samples = []; watch.sum = 0; watch.done = false; }
  function checkPerf(raw) {
    if (watch.done || switching || raw > 1) return;        // aba escondida/voltando não conta
    if (++watch.n <= 15) return;                            // primeiros quadros compilam shaders
    watch.samples.push(raw);
    watch.sum += raw;
    if (watch.samples.length < 60 && watch.sum < 2.5) return;
    const fps = Math.round(1 / median(watch.samples));
    if (mode === "3d" && fps < 24 && force !== "3d") {
      watch.done = true;
      use("2d", `O 3D ficou lento nesta máquina (${fps} quadros/s); trocado pelo modo leve.`);
    } else if (mode === "2d" && fps < 28 && scene?.degrade?.()) {
      console.info(`AiKit Studio: modo leve a ${fps} quadros/s; qualidade reduzida.`);
      resetWatch();                                         // mede de novo na qualidade nova
    } else {
      watch.done = true;
    }
  }

  // ─────────────── laço único (GSAP ticker): rolagem, estado e desenho ───────────────
  let last = performance.now();
  gsap.ticker.add(() => {
    const now = performance.now(), raw = (now - last) / 1000;
    last = now;
    lenis.raf(now);
    const dt = Math.min(raw, 0.05);

    s.dt = dt;
    s.t += dt * (1 + s.energy * 1.5);
    const tg = target(scrollY);
    s.cam.th = damp(s.cam.th, tg.th, 3.2, dt);
    s.cam.r = damp(s.cam.r, tg.r, 3.2, dt);
    s.cam.el = damp(s.cam.el, tg.el, 3.2, dt);
    s.cam.k = damp(s.cam.k, tg.k, 3.2, dt);
    s.mouse.sx = damp(s.mouse.sx, s.mouse.x, 2.5, dt);
    s.mouse.sy = damp(s.mouse.sy, s.mouse.y, 2.5, dt);
    s.vel = damp(s.vel, Math.abs(lenis.velocity || 0), 6, dt);
    s.energy = damp(s.energy, Math.max(energyTarget, kick * 0.45), energyTarget ? 3 : 1.6, dt);
    s.energyTarget = energyTarget;
    kick = damp(kick, 0, 1.4, dt);

    // abertura de palco: nas estações o reator vai para a direita e dá espaço aos painéis
    s.shift = innerWidth > 900 ? s.cam.k * 0.24 * innerWidth : 0;
    s.lift = s.cam.k * innerHeight * 0.04;

    s.alarmPulse = alarmOn ? 0.5 + 0.5 * Math.sin(s.t * 3) : 0;
    mix3(C.cyan, C.alarm, s.alarmPulse * 0.8, tmpA);
    mix3(mix3(C.mint, C.violet, energyTarget ? s.energy : 0, tmpB), C.amber, s.alarmPulse * 0.6, tmpB);
    mix3(s.colA, tmpA, 1 - Math.exp(-4 * dt), s.colA);
    mix3(s.colB, tmpB, 1 - Math.exp(-4 * dt), s.colB);

    if (!scene || switching) return;
    scene.render(s);
    if (scene.failed && mode === "3d") { use("2d", "O WebGL não desenhou nada nesta máquina; trocado pelo modo leve."); return; }
    checkPerf(raw);
  });

  // ─────────────── tamanho e medições ───────────────
  addEventListener("resize", () => { scene?.resize(innerWidth, innerHeight); measure(); });
  new ResizeObserver(() => { measure(); ScrollTrigger.refresh(); }).observe(document.querySelector("main"));
  measure();

  if (force === "2d") await use("2d", "Modo leve escolhido por você (?render=2d).");
  else if (gpu.ok || force === "3d") {
    try { await use("3d", force === "3d" && !gpu.ok ? "3D forçado (?render=3d) mesmo sem aceleração de vídeo." : "Placa de vídeo com aceleração."); }
    catch (e) { await use("2d", `O 3D não iniciou (${e.message}); usando o modo leve.`); }
  } else await use("2d", `Modo leve: ${gpu.reason}.`);

  return {
    get mode() { return mode; },
    scrollTo(el) { lenis.scrollTo(el, { offset: -64, duration: 1.8, easing: (x) => 1 - Math.pow(1 - x, 4) }); },
  };
}
