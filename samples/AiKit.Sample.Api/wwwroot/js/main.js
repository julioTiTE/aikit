// main.js — versão REAL da tela: mesmo visual do protótipo, ligado ao AiKit.
// Fala com um único endpoint: POST /api/playground/stream (SSE). Ver PlaygroundEndpoint.cs.

import { init as initCore } from "./aikit-core3d.js";
import { initMagnetic, initTabs, createLock, countTo, autoGrow, springIn, initTilt } from "./aikit-ui.js";
import { redact, highlightPii, highlightPlaceholders, createRenderer, linkCitations, readSse, escapeHtml } from "./aikit-stream.js";

const ENDPOINT = "/api/playground/stream";
const reduce = document.documentElement.classList.contains("reduce-motion");

// Botão "Animações": grava a escolha e recarrega (a decisão é feita no <head>, antes de pintar)
const motionBtn = document.querySelector("#motionToggle");
if (motionBtn) {
  motionBtn.textContent = reduce ? "Animações: reduzidas" : "Animações: ligadas";
  motionBtn.setAttribute("aria-pressed", String(!reduce));
  if (reduce && document.documentElement.classList.contains("system-reduce"))
    motionBtn.title = "O Windows está com 'Efeitos de animação' desligado. Clique para ligar só nesta página.";
  motionBtn.addEventListener("click", () => {
    try { localStorage.setItem("aikit-motion", reduce ? "on" : "off"); } catch { /* sem storage */ }
    location.reload();
  });
}
const $ = (s) => document.querySelector(s);
let busy = false;
let userTouched = false;
let demoStarted = false;
let diveST = null;

// ═════════════════════ 3D + SCROLL ═════════════════════
const canvas = $("#core");
let core = null;
try {
  core = initCore(canvas, {
    reduceMotion: reduce,
    onLowPerf: (reason) => {
      document.documentElement.classList.add("lite");
      console.info(reason === "software"
        ? "AiKit: WebGL sem placa de vídeo (software). Modo econômico: menos partículas, ~30 fps, sem desfoque."
        : "AiKit: desempenho baixo detectado, modo leve ligado (sem backdrop-filter).");
    },
  });
} catch (err) {
  console.warn("WebGL indisponível; seguindo sem o núcleo 3D.", err);
  canvas.remove();
}

const steps = [...document.querySelectorAll(".step")];
const pipes = [...document.querySelectorAll(".pipe-node")];
const topbar = $("#topbar");

function setHeroProgress(p) {
  core?.setProgress(p);
  const active = p < 0.34 ? 0 : p < 0.68 ? 1 : 2;
  steps.forEach((s, i) => s.classList.toggle("is-active", i === active));
  const lit = Math.round(p * pipes.length);
  pipes.forEach((n, i) => n.classList.toggle("is-lit", i < lit));
}

const band = (a, b, x) => { const t = Math.min(1, Math.max(0, (x - a) / (b - a))); return t * t * (3 - 2 * t); };

if (window.gsap && window.ScrollTrigger && !reduce) {
  gsap.registerPlugin(ScrollTrigger);

  ScrollTrigger.create({
    trigger: ".hero", start: "top top", end: "bottom bottom",
    onUpdate: (st) => setHeroProgress(st.progress),
  });

  // Mergulho: trava no núcleo, câmera entra, partículas se despedaçam, chat revelado do centro
  const appGrid = $(".app-grid");
  const caption = $("#diveCaption");
  let revealed = false;
  gsap.set(appGrid, { opacity: 0, scale: 0.94, clipPath: "circle(0% at 50% 50%)" });

  diveST = ScrollTrigger.create({
    trigger: "#playground", start: "top top", end: "+=170%", pin: true, anticipatePin: 1,
    onUpdate: (st) => {
      const p = st.progress;
      const zoom = band(0, 0.55, p);
      const burst = band(0.38, 0.72, p) * (1 - band(0.8, 1, p));
      const dock = band(0.76, 1, p);
      const reveal = band(0.5, 0.92, p);
      core?.setDive(zoom);
      core?.setBurst(burst);
      core?.setDock(dock);
      caption.style.opacity = String(band(0.12, 0.3, p) * (1 - band(0.42, 0.55, p)));
      caption.style.transform = `translate(-50%, -50%) scale(${1 + zoom * 0.35})`;
      if (reveal >= 0.999) {
        // Sem opacity/clip-path/transform no ancestral, o vidro dos painéis enxerga o núcleo
        if (!revealed) { gsap.set(appGrid, { clearProps: "opacity,transform,clipPath" }); revealed = true; }
      } else {
        revealed = false;
        gsap.set(appGrid, { opacity: reveal, scale: 0.94 + reveal * 0.06, clipPath: `circle(${(reveal * 86).toFixed(2)}% at 50% 50%)` });
      }
      topbar.classList.toggle("is-solid", p > 0.6);
      if (p > 0.97 && !demoStarted) {
        demoStarted = true;
        setTimeout(() => { if (!userTouched) runDemo(); }, 350);
      }
    },
  });

  gsap.from(".hero-copy > *", { y: 24, opacity: 0, duration: 0.9, stagger: 0.08, ease: "power3.out" });
} else {
  setHeroProgress(1);
  core?.setDock(1);
  topbar.classList.add("is-solid");
}

function goPlayground(e) {
  if (!diveST) return;
  e?.preventDefault();
  window.scrollTo({ top: diveST.end + 2, behavior: reduce ? "auto" : "smooth" });
}
document.querySelectorAll('a[href="#playground"]').forEach((a) => a.addEventListener("click", goPlayground));
if (location.hash === "#playground" && diveST) requestAnimationFrame(() => window.scrollTo(0, diveST.end + 2));

// ═════════════════════ PLAYGROUND ═════════════════════
const messagesEl = $("#messages");
const form = $("#composer");
const prompt = $("#prompt");
const sendBtn = $("#send");
const suggestionsEl = $("#suggestions");
const sourceList = $("#sourceList");
const sealEl = $("#seal");

const lock = createLock(sealEl);
initTilt(sealEl, { max: 6 });
initTilt($("#audit"), { max: 7 });
initMagnetic(sendBtn);
linkCitations(messagesEl);
const grow = autoGrow(prompt);
let mode = "chat";
const history = [];

const SUGGESTIONS = {
  chat: [
    "Meu CPF é 529.982.247-25 e meu e-mail é maria.souza@exemplo.com. Como funciona o Cartão SUS?",
    "Explique o que é uma UBS em duas frases",
  ],
  agent: [
    "Quais unidades existem na zona leste? Minha DUM foi 2026-05-01, qual a idade gestacional?",
    "Que horas são agora em São Paulo?",
  ],
  rag: ["Como o AiKit protege CPF e CNS antes de enviar ao modelo?", "Como plugo o AiKit no Sistema de Metas?"],
};

// ── Renderização ─────────────────────────────────────
function renderSuggestions() {
  suggestionsEl.innerHTML = "";
  for (const s of SUGGESTIONS[mode]) {
    const b = document.createElement("button");
    b.type = "button";
    b.textContent = s.length > 64 ? s.slice(0, 62) + "…" : s;
    b.title = s;
    b.addEventListener("click", () => { userTouched = true; send(s); });
    suggestionsEl.appendChild(b);
  }
}

function renderSources(list) {
  sourceList.innerHTML = "";
  $("#srcCount").textContent = list.length ? `${list.length} trecho${list.length > 1 ? "s" : ""}` : "nenhuma nesta resposta";
  if (!list.length) {
    sourceList.innerHTML = `<li class="empty">No modo RAG, os trechos usados na resposta aparecem aqui, com a distância de cada um.</li>`;
    return;
  }
  list.forEach((s, i) => {
    const rel = Math.round(Math.min(1, Math.max(0, 1 - s.distance)) * 100);
    const text = (s.excerpt ?? "").replace(/\s+/g, " ").trim();
    const li = document.createElement("li");
    li.className = "source";
    li.id = `src-${s.number}`;
    li.style.animationDelay = `${i * 90}ms`;
    li.innerHTML = `
      <div class="source-top"><span class="source-n">${s.number}</span><span class="source-name">${escapeHtml(s.source)}</span><span class="source-where">trecho ${s.chunkIndex + 1}</span></div>
      <p>${escapeHtml(text.length > 220 ? text.slice(0, 218) + "…" : text)}</p>
      <div class="rel"><span>distância ${s.distance.toFixed(2)}</span><span class="rel-bar"><i style="width:${rel}%;animation-delay:${i * 90 + 150}ms"></i></span><span>${rel}%</span></div>`;
    sourceList.appendChild(li);
  });
}

function renderSeal(masked, types, policy = "Mask") {
  const chips = $("#piiChips");
  chips.innerHTML = "";
  const byType = {};
  types.forEach((t) => (byType[t] = (byType[t] || 0) + 1));
  Object.entries(byType).forEach(([t, n], i) => {
    const c = document.createElement("span");
    c.className = "pii-chip";
    c.style.animationDelay = `${300 + i * 80}ms`;
    c.textContent = `${t} ×${n}`;
    chips.appendChild(c);
  });
  const n = types.length;
  $("#sealStatus").innerHTML = n
    ? `Política <b>${escapeHtml(policy)}</b> · ${n} dado${n > 1 ? "s" : ""} pessoa${n > 1 ? "is" : "l"} mascarado${n > 1 ? "s" : ""} antes do envio`
    : `Política <b>${escapeHtml(policy)}</b> · nenhum dado pessoal na última mensagem`;
  $("#modelView").innerHTML = highlightPlaceholders(masked);
}

function addUser(text, red) {
  const el = document.createElement("div");
  el.className = "msg msg--user";
  el.innerHTML = `<div class="bubble glass">${highlightPii(text, red.matches)}</div>`;
  messagesEl.appendChild(el);
  springIn(el, { x: 14, y: 28 });
  const first = el.querySelector(".pii");
  if (first) { setTimeout(() => first.classList.add("is-flash"), 500); setTimeout(() => first.classList.remove("is-flash"), 2600); }
  scrollDown();
}

function addAi(animate = true) {
  const el = document.createElement("div");
  el.className = "msg msg--ai is-busy";
  el.innerHTML = `<div class="avatar" aria-hidden="true"></div><div class="ai-body glass"></div>`;
  messagesEl.appendChild(el);
  if (animate) springIn(el, { x: -12, y: 30 });
  scrollDown();
  return { el, body: el.querySelector(".ai-body") };
}

function scrollDown() { messagesEl.scrollTop = messagesEl.scrollHeight; }

// ── Envio (backend real) ─────────────────────────────
async function send(text) {
  text = text.trim();
  if (!text || busy) return;
  busy = true;
  sendBtn.disabled = true;
  prompt.value = "";
  grow.fit();

  const t0 = performance.now();

  // Prévia instantânea (mesmas regras do C#); o evento "privacy" do servidor confirma
  const local = redact(text);
  addUser(text, local);
  renderSeal(local.masked, local.matches.map((m) => m.type));
  lock.secure(local.matches.length);

  history.push({ role: "user", content: text });
  const ai = addAi();
  core?.setPulse(0.85);

  const thinking = document.createElement("div");
  thinking.className = "thinking";
  thinking.innerHTML = `<div class="thinking-stage">Mascarando dados pessoais…</div><div class="skeleton"></div><div class="skeleton"></div><div class="skeleton"></div>`;
  ai.body.appendChild(thinking);
  const tools = new Map();
  const answer = document.createElement("div");
  answer.className = "answer";
  ai.body.appendChild(answer);
  const renderer = createRenderer(answer);

  let ttft = null, tokens = 0, full = "", usage = null, failed = false;
  const firstToken = () => {
    if (ttft !== null) return;
    ttft = performance.now() - t0;
    thinking.remove();
    countTo($("#aTtft"), ttft, { suffix: " ms" });
    core?.setPulse(0.3);
  };

  try {
    const res = await fetch(ENDPOINT, {
      method: "POST",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify({ mode, messages: history }),
    });
    if (!res.ok || !res.body) throw new Error(`o servidor respondeu ${res.status}`);

    await readSse(res, (evt, data) => {
      switch (evt) {
        case "privacy":
          renderSeal(data.masked, data.items.map((i) => i.type), data.policy);
          break;
        case "stage":
          if (ttft === null) thinking.querySelector(".thinking-stage").textContent = data;
          break;
        case "sources":
          renderSources(data ?? []);
          break;
        case "tool": {
          const box = document.createElement("div");
          box.className = "tool";
          box.innerHTML = `<div class="tool-head"><span>ƒ ${escapeHtml(data.name)}(${escapeHtml(JSON.stringify(data.args ?? {}))})</span><span class="tool-state">executando…</span></div>`;
          ai.body.insertBefore(box, answer);
          springIn(box, { y: 14, scale: 0.97, stiffness: 380 });
          tools.set(data.id, box);
          core?.tick();
          scrollDown();
          break;
        }
        case "tool-result": {
          const box = tools.get(data.id);
          if (!box) break;
          box.classList.add("is-done");
          box.querySelector(".tool-state").textContent = "✓ ok";
          const out = document.createElement("div");
          out.className = "tool-out";
          out.textContent = "→ " + (typeof data.result === "string" ? data.result : JSON.stringify(data.result));
          box.appendChild(out);
          break;
        }
        case "token":
          firstToken();
          renderer.push(data);
          full += data;
          tokens++;
          core?.tick();
          if (tokens % 6 === 0) scrollDown();
          break;
        case "error":
          failed = true;
          firstToken();
          renderer.push(`\n\n**Não foi possível responder.** ${data}`);
          break;
        case "usage":
          usage = data;
          break;
      }
    });
  } catch (err) {
    failed = true;
    firstToken();
    renderer.push(`**Não consegui falar com o servidor** (${err.message}). A API do AiKit está rodando?`);
  }

  thinking.remove();
  renderer.finish();
  scrollDown();

  if (failed || !full) history.pop();               // não guarda pergunta sem resposta no histórico
  else history.push({ role: "assistant", content: full });

  ai.el.classList.remove("is-busy");
  core?.setPulse(0);
  countTo($("#aTotal"), performance.now() - t0, { suffix: " ms" });
  const estimated = !usage || (!usage.input && !usage.output);
  countTo($("#aIn"), estimated ? Math.ceil(text.length / 4) + 40 : usage.input);
  countTo($("#aOut"), estimated ? tokens : usage.output);
  $("#auditHash").textContent = usage?.hash ?? "—";
  $("#auditHash").title = estimated ? "Tokens estimados: o provedor não informou no streaming" : "SHA-256 do texto mascarado";

  busy = false;
  sendBtn.disabled = false;
}

// ── Eventos ──────────────────────────────────────────
form.addEventListener("submit", (e) => { e.preventDefault(); userTouched = true; send(prompt.value); });
prompt.addEventListener("keydown", (e) => {
  if (e.key === "Enter" && (e.ctrlKey || e.metaKey)) { e.preventDefault(); userTouched = true; send(prompt.value); }
});
prompt.addEventListener("focus", () => (userTouched = true));

const tabs = initTabs($("#tabs"), (m) => {
  mode = m;
  renderSuggestions();
});

// Demonstração automática ao fim do mergulho: digita a 1ª sugestão do Chat e envia
async function runDemo() {
  if (busy) return;
  tabs.select("chat");
  const text = SUGGESTIONS.chat[0];
  if (!reduce) {
    for (let i = 1; i <= text.length; i++) {
      if (userTouched) return;
      prompt.value = text.slice(0, i);
      grow.fit();
      await new Promise((r) => setTimeout(r, 14 + Math.random() * 22));
    }
    await new Promise((r) => setTimeout(r, 250));
  }
  if (!userTouched) send(text);
}

// Mostra o modelo configurado no appsettings
fetch("/api/playground/info").then((r) => r.json()).then((info) => {
  $("#modelName").textContent = info.model;
  $("#modelName").nextElementSibling.textContent = info.local ? "· local" : "· nuvem";
  $("#sealStatus").innerHTML = `Política <b>${escapeHtml(info.policy)}</b> · aguardando a primeira mensagem`;
}).catch(() => { $("#modelName").textContent = "API indisponível"; });

// ── Estado inicial: boas-vindas (completo em repouso) ──
(function welcome() {
  const ai = addAi(false);
  ai.el.classList.remove("is-busy");
  ai.body.innerHTML = `<div class="answer"><div class="blk">
    <p>Olá! Sou o assistente do <strong>AiKit</strong>, rodando no seu provedor de verdade.</p>
    <ul>
      <li><strong>Chat</strong>: conversa livre, com CPF, CNS e e-mail mascarados antes do envio.</li>
      <li><strong>Agente</strong>: chamo funções C# quando preciso de dados.</li>
      <li><strong>RAG</strong>: respondo pelos documentos indexados, citando cada fonte.</li>
    </ul></div></div>`;
  renderSources([]);
  renderSuggestions();
})();

window.addEventListener("pagehide", () => core?.dispose());
