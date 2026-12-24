// AiKit Studio — HTML/CSS/JS puro. Fala só com a própria API (api/*), relativa ao <base> da página.
const $ = (s) => document.querySelector(s);
const el = (tag, props = {}, ...kids) => {
  const n = document.createElement(tag);
  const { dataset, ...rest } = props;
  Object.assign(n, rest);
  if (dataset) Object.assign(n.dataset, dataset);
  for (const k of kids) n.append(k);
  return n;
};
const fmtDate = (d) => new Date(d).toLocaleString("pt-BR", { dateStyle: "short", timeStyle: "short" });
const pct = (x) => (x == null ? "–" : Math.round(x * 100) + "%");

async function api(path, opts = {}) {
  const res = await fetch("api/" + path, {
    headers: { "Content-Type": "application/json" },
    ...opts,
  });
  const body = await res.json().catch(() => ({}));
  if (!res.ok) throw new Error(body.erro || `Erro ${res.status}`);
  return body;
}

// ─────────── reator (opcional) ───────────
// A experiência imersiva fica em studio-fx.js: rolagem em órbita (GSAP + Lenis) e um fundo animado que se adapta
// à máquina: 3D (Three.js/WebGL) com placa de vídeo, ou modo leve (Canvas 2D) sem ela. Tudo vem embutido no
// pacote, sem CDN. Se nada carregar, a página funciona igual, rolando normalmente.
// Liga/desliga: segue o Windows ("Efeitos de animação"), mas o botão do topo ou ?motion=on|off forçam (fica salvo).
// Tipo de fundo: automático; ?render=2d|3d força um, ?render=auto volta ao automático.
const systemReduce = matchMedia("(prefers-reduced-motion: reduce)").matches;
let pref = null;
try {
  const qs = new URLSearchParams(location.search);
  const q = qs.get("motion"), r = qs.get("render");
  if (q === "on" || q === "off") localStorage.setItem("aikit-motion", q);
  if (r === "2d" || r === "3d") localStorage.setItem("aikit-render", r);
  if (r === "auto") localStorage.removeItem("aikit-render");
  pref = localStorage.getItem("aikit-motion");
} catch { /* navegador sem armazenamento */ }
const reduce = pref === "on" ? false : pref === "off" ? true : systemReduce;
let fx = null;

const motionBtn = $("#motion");
const LABELS = { on: "3D: ligado", lite: "Visual: modo leve", loading: "3D: carregando…", off: "3D: desligado" };
function setMotionLabel(state, why) {
  motionBtn.dataset.state = state;
  motionBtn.textContent = LABELS[state];
  motionBtn.title = why;
  motionBtn.setAttribute("aria-pressed", state === "on" || state === "lite");
}
motionBtn.addEventListener("click", () => {
  const on = motionBtn.dataset.state === "on" || motionBtn.dataset.state === "lite";
  try { localStorage.setItem("aikit-motion", on ? "off" : "on"); } catch { }
  location.reload();
});

if (reduce) {
  document.documentElement.classList.add("no-3d");
  const why = pref === "off" ? "Você desligou as animações. Clique para ligar." : "Desligado porque o Windows está com \"Efeitos de animação\" desativado. Clique para ligar mesmo assim.";
  setMotionLabel("off", why);
  console.info("AiKit Studio: " + why);
} else {
  setMotionLabel("loading", "Carregando…");
  import("./studio-fx.js")
    .then((m) => m.start({
      onMode: (mode, why) => setMotionLabel(mode === "3d" ? "on" : "lite",
        why + (mode === "3d" ? " Clique para desligar." : " As animações continuam; só o fundo é mais simples. Clique para desligar.")),
    }))
    .then((api) => { fx = api; })
    .catch((e) => {
      document.documentElement.classList.add("no-3d");
      document.documentElement.classList.remove("fx", "fx-lite");
      setMotionLabel("off", "As animações não puderam ser ligadas: " + e.message);
      console.warn("AiKit Studio: as animações não foram carregadas:", e);
    });
}

// Estado do reator: ocioso / processando / alerta. O 3D escuta o evento; o LED do topo também.
let busyCount = 0;
function busy(on, label = "processando") {
  busyCount = Math.max(0, busyCount + (on ? 1 : -1));
  const state = busyCount > 0 ? "busy" : "idle";
  document.dispatchEvent(new CustomEvent("studio:state", { detail: { state } }));
  $("#led").dataset.state = state;
  $("#ledText").textContent = busyCount > 0 ? label : "ocioso";
}
function alarm(on) {
  document.dispatchEvent(new CustomEvent("studio:alarm", { detail: { on } }));
  if (on) { $("#led").dataset.state = "alarm"; $("#ledText").textContent = "servidor fora do ar"; }
}

// Decodificação: os números passam por caracteres aleatórios até travar no valor real
const GLYPHS = "0123456789ABCDEF#%/<>*";
function decode(node, text) {
  text = String(text ?? "");
  if (reduce || !text) { node.textContent = text; return; }
  const t0 = performance.now(), dur = 520 + Math.random() * 260;
  const step = (t) => {
    const k = Math.min(1, (t - t0) / dur);
    const fixed = Math.floor(k * text.length);
    let out = text.slice(0, fixed);
    for (let i = fixed; i < text.length; i++) out += text[i] === " " ? " " : GLYPHS[(Math.random() * GLYPHS.length) | 0];
    node.textContent = out;
    if (k < 1) requestAnimationFrame(step); else node.textContent = text;
  };
  requestAnimationFrame(step);
}

// ─────────── navegação entre estações ───────────
const navLinks = [...document.querySelectorAll(".tabs a")];
function goTo(id) {
  const target = document.getElementById(id);
  if (!target) return;
  if (fx?.scrollTo) fx.scrollTo(target);
  else target.scrollIntoView({ behavior: reduce ? "auto" : "smooth", block: "start" });
  history.replaceState(null, "", "#" + id);
}
document.querySelectorAll('a[href^="#"]').forEach((a) => a.addEventListener("click", (e) => {
  e.preventDefault(); goTo(a.getAttribute("href").slice(1));
}));
const stationObserver = new IntersectionObserver((entries) => {
  for (const e of entries) {
    if (!e.isIntersecting) continue;
    const id = e.target.dataset.station;
    navLinks.forEach((a) => a.toggleAttribute("aria-current", a.dataset.station === id));
    if (a11yCurrent !== id) { a11yCurrent = id; document.dispatchEvent(new CustomEvent("studio:station", { detail: { id } })); }
  }
}, { rootMargin: "-45% 0px -45% 0px" });
let a11yCurrent = null;
document.querySelectorAll(".station").forEach((s) => stationObserver.observe(s));

// ─────────── visão geral ───────────
let info = null;
async function loadOverview() {
  info = await api("info");
  $("#sysName").textContent = info.system;
  $("#version").textContent = info.version ? "v" + info.version : "";
  $("#heroSys").textContent = info.system;
  $("#introSys").textContent = info.system;

  const kv = $("#models");
  kv.replaceChildren();
  const row = (k, v) => kv.append(el("dt", { textContent: k }), el("dd", { textContent: v ?? "–" }));
  row("Chat", info.chat ? `${info.chat.model} (${info.chat.local ? "local" : info.chat.provider})` : "não configurado");
  row("Embeddings", info.embeddings?.model);
  row("LGPD", info.pii ? `política ${info.pii}` : null);
  row("Ambiente", info.environment);

  const mods = $("#modules");
  mods.replaceChildren();
  for (const [k, label] of [["chat", "Chat"], ["assistant", "Assistente"], ["tools", "Ferramentas"], ["agents", "Agentes"], ["mcp", "MCP"], ["reviewer", "Revisor"], ["observability", "Telemetria"]])
    mods.append(el("span", { className: "chip " + (info.modules[k] ? "on" : "off"), textContent: label }));
  // Links para os painéis (Grafana) e traces (Jaeger), quando configurados e a telemetria está ligada
  const links = [["grafana", "Gráficos no Grafana"], ["jaeger", "Traces no Jaeger"]]
    .filter(([k]) => info.modules.observability && info.observability?.[k])
    .map(([k, label]) => el("a", { className: "btn small ghost", href: info.observability[k], target: "_blank", rel: "noopener", textContent: label + " ↗" }));
  $("#obsLinks").replaceChildren(...links);

  loadHealth();
  loadAssistant();
}

async function loadHealth() {
  const s = $("#hStatus");
  s.replaceChildren(el("span", { className: "dot" }), el("span", { textContent: "Verificando…" }));
  const h = await api("health").catch((e) => ({ ok: false, note: e.message }));
  const state = h.ok === true ? "ok" : h.ok === false ? "bad" : "warn";
  alarm(h.ok === false);
  decode($("#rdServer"), h.ok === true ? "ONLINE" : h.ok === false ? "OFFLINE" : "N/D");
  decode($("#rdMs"), h.ms != null ? h.ms + " ms" : "—");
  const text = h.ok === true ? "No ar" : h.ok === false ? "Fora do ar" : "Não verificado";
  s.replaceChildren(el("span", { className: "dot " + state }), el("span", { textContent: text }));
  $("#hDetail").textContent = h.ok === true
    ? `Respondeu em ${h.ms} ms · ${h.hasModel ? "o modelo configurado está instalado" : "ATENÇÃO: o modelo configurado não está na lista"}`
    : (h.note ?? "");
  const models = $("#hModels");
  models.replaceChildren(...(h.models ?? []).map((m) => el("span", { className: "chip", textContent: m })));
}

async function loadAssistant() {
  const box = $("#assistant");
  const a = await api("assistant").catch((e) => ({ error: e.message }));
  box.replaceChildren();
  if (a.registered === false) {
    box.append(el("p", { className: "muted", textContent: "Este sistema não usa o widget do assistente (AddAiKitAssistant)." }));
    return;
  }
  if (a.error) { box.append(el("p", { className: "muted", textContent: a.error })); return; }

  const s = a.status;
  const stat = (n, label) => el("div", { className: "stat" }, el("b", { textContent: n }), el("span", { textContent: label }));
  const stats = el("div", { className: "stats" },
    stat("", "documentos na base"), stat("", "trechos indexados"),
    stat("", "respostas em cache"), stat("", "última sincronização"));
  box.append(stats);
  const vals = [s.documents, s.chunks, s.cachedAnswers ?? 0, s.lastSync ? fmtDate(s.lastSync) : "–"];
  stats.querySelectorAll("b").forEach((b, i) => decode(b, vals[i]));

  const f = a.feedback;
  if (f.total > 0) {
    const ok = f.helpful / f.total;
    box.append(
      el("div", { className: "bar", title: `${pct(ok)} de 👍` }, el("i", { style: `width:${ok * 100}%` })),
      el("p", { className: "small muted", textContent: `${f.helpful} 👍 · ${f.notHelpful} 👎 nas últimas ${f.total} avaliações` }));
    if (f.recentNegative.length) {
      const list = el("ul", { className: "neg", ariaLabel: "Últimas respostas avaliadas com 👎" });
      for (const n of f.recentNegative)
        list.append(el("li", {}, el("span", { textContent: n.question }),
          el("small", { textContent: [fmtDate(n.when), n.stage, n.comment].filter(Boolean).join(" · ") })));
      box.append(el("h2", { className: "gap", textContent: "Últimos 👎 (para melhorar a base)" }), list);
    }
  } else {
    box.append(el("p", { className: "small muted", textContent: "Ainda sem avaliações 👍/👎." }));
  }
}
$("#refresh").addEventListener("click", loadOverview);

// ─────────── ferramentas ───────────
async function loadTools() {
  const list = $("#toolList");
  const tools = await api("tools");
  decode($("#rdTools"), String(tools.length));
  document.dispatchEvent(new CustomEvent("studio:tools", { detail: { count: tools.length } }));
  list.replaceChildren();
  if (!tools.length) {
    list.append(el("li", { className: "empty", textContent: "Nenhuma ferramenta registrada (AddAiKitAssistantTools)." }));
    return;
  }
  for (const t of tools) {
    const b = el("button", { type: "button" }, el("code", { textContent: t.name }), el("span", { textContent: t.description }));
    b.addEventListener("click", () => {
      list.querySelectorAll("button").forEach((x) => x.removeAttribute("aria-current"));
      b.setAttribute("aria-current", "true");
      openTool(t);
    });
    list.append(el("li", {}, b));
  }
}

function openTool(t) {
  const panel = $("#toolPanel");
  const props = t.schema?.properties ?? {};
  const required = new Set(t.schema?.required ?? []);
  const form = el("form", { className: "form" });
  for (const [name, p] of Object.entries(props)) {
    const input = el("input", { name, required: required.has(name), type: p.type === "number" || p.type === "integer" ? "number" : "text" });
    form.append(el("label", { className: "field" },
      el("span", { textContent: name + (required.has(name) ? " *" : "") }),
      input,
      el("span", { className: "hint", textContent: p.description ?? p.type ?? "" })));
  }
  const out = el("pre", { className: "out", hidden: true });
  const status = el("span", { className: "muted" });
  const run = el("button", { className: "btn", type: "submit", textContent: "Rodar" });
  form.append(el("div", { className: "actions" }, run, status));

  form.addEventListener("submit", async (e) => {
    e.preventDefault();
    const args = {};
    for (const [name, p] of Object.entries(props)) {
      const v = form.elements[name].value;
      if (v === "") continue;
      args[name] = p.type === "number" || p.type === "integer" ? Number(v) : p.type === "boolean" ? v === "true" : v;
    }
    run.disabled = true; status.textContent = "Rodando…"; busy(true, "rodando " + t.name);
    try {
      const r = await api("tools/" + encodeURIComponent(t.name), { method: "POST", body: JSON.stringify(args) });
      out.hidden = false;
      out.className = "out" + (r.ok ? "" : " err");
      out.textContent = pretty(r.result);
      status.textContent = `${r.ok ? "Concluída" : "Falhou"} em ${r.ms} ms`;
    } catch (err) {
      out.hidden = false; out.className = "out err"; out.textContent = err.message; status.textContent = "";
    } finally { run.disabled = false; busy(false); }
  });

  panel.replaceChildren(
    el("h2", { textContent: t.name }),
    el("p", { className: "muted", textContent: t.description }),
    Object.keys(props).length ? form : (form.prepend(el("p", { className: "muted small", textContent: "Sem parâmetros." })), form),
    out);
}
const pretty = (s) => { try { return JSON.stringify(JSON.parse(s), null, 2); } catch { return s ?? ""; } };

// ─────────── revisor ───────────
function fieldRow(f = { id: "", label: "", value: "" }) {
  const tr = el("tr");
  for (const k of ["id", "label", "value"])
    tr.append(el("td", {}, el("input", { value: f[k] ?? "", ariaLabel: k, dataset: { k } })));
  $("#rvFields").append(tr);
}
async function loadExample() {
  const ex = await api("review/example");
  $("#rvText").value = ex.text;
  $("#rvSheet").value = JSON.stringify(ex.sheet, null, 2);
  $("#rvPick").value = "";
  $("#rvFields").replaceChildren();
  ex.fields.forEach(fieldRow);
  checkSheet();
}
$("#loadExample").addEventListener("click", loadExample);

// ─── editor de folhas: abre as folhas do sistema, confere enquanto digita e mostra o prompt (sem chamar a IA)
let sheets = [];
async function loadSheets() {
  try { sheets = await api("sheets"); } catch { sheets = []; }
  const pick = $("#rvPick");
  for (const sh of sheets)
    pick.append(el("option", { value: sh.name, textContent: `${sh.name} · ${sh.file ?? "?"}${sh.erro ? " (erro)" : ""}` }));
}
$("#rvPick").addEventListener("change", (e) => {
  const sh = sheets.find((x) => x.name === e.target.value);
  if (!sh) { loadExample(); return; }
  $("#rvSheet").value = sh.json ?? "";
  checkSheet();
});

// Comentários // são aceitos no arquivo (o servidor ignora); para o JSON.parse do navegador, tira antes
const stripComments = (t) => t.replace(/^\s*\/\/.*$/gm, "");
let checkTimer = null, lastPrompt = "";
function checkSheet() {
  clearTimeout(checkTimer);
  checkTimer = setTimeout(async () => {
    const box = $("#rvCheck");
    let sheet;
    try { sheet = JSON.parse(stripComments($("#rvSheet").value)); }
    catch (e) { box.className = "sheet-check bad"; box.textContent = "JSON inválido: " + e.message; return; }
    try {
      const r = await api("sheets/check", { method: "POST", body: JSON.stringify({ sheet }) });
      lastPrompt = r.prompt ?? "";
      $("#rvPromptText").textContent = lastPrompt;
      if (r.ok) {
        const kinds = Object.entries(r.kinds ?? {}).map(([k, n]) => `${n} ${k}`).join(", ");
        box.className = "sheet-check ok";
        box.textContent = `✓ ${r.facts} fato(s) (${kinds}) · ${r.checks} comparação(ões)${r.evidence ? " · com evidência" : ""}`;
      } else {
        box.className = "sheet-check bad";
        box.replaceChildren(el("span", { textContent: `✗ ${r.problems.length} problema(s):` }),
          el("ul", {}, ...r.problems.map((p) => el("li", { textContent: p }))));
      }
    } catch (e) { box.className = "sheet-check"; box.textContent = e.message; }
  }, 350);
}
$("#rvSheet").addEventListener("input", checkSheet);
$("#rvPrompt").addEventListener("click", (e) => {
  const pre = $("#rvPromptText");
  pre.hidden = !pre.hidden;
  e.target.setAttribute("aria-expanded", String(!pre.hidden));
  e.target.textContent = pre.hidden ? "Ver o prompt" : "Esconder o prompt";
});
$("#rvDownload").addEventListener("click", () => {
  const name = ($("#rvPick").value || "folha-exemplo") + ".json";
  const blob = new Blob([$("#rvSheet").value], { type: "application/json" });
  const a = el("a", { href: URL.createObjectURL(blob), download: name });
  a.click();
  setTimeout(() => URL.revokeObjectURL(a.href), 1000);
});
$("#rvAddField").addEventListener("click", () => fieldRow());

$("#rvRun").addEventListener("click", async () => {
  const status = $("#rvStatus");
  let sheet;
  try { sheet = JSON.parse(stripComments($("#rvSheet").value)); }
  catch { status.textContent = "A folha não é um JSON válido."; return; }
  const fields = [...$("#rvFields").children].map((tr) => {
    const v = {}; tr.querySelectorAll("input").forEach((i) => (v[i.dataset.k] = i.value)); return v;
  }).filter((f) => f.id);

  const btn = $("#rvRun");
  btn.disabled = true; status.textContent = "A IA está lendo o texto…"; busy(true, "revisor lendo");
  try {
    const r = await api("review", { method: "POST", body: JSON.stringify({ sheet, fields, text: $("#rvText").value }) });
    $("#rvResult").hidden = false;
    const ex = $("#rvExtracted");
    const entries = Object.entries(r.extracted ?? {});
    ex.replaceChildren(...(entries.length
      ? entries.map(([k, v]) => el("span", { className: "chip hit", textContent: `${k} = ${v}` }))
      : [el("span", { className: "muted", textContent: "Nada extraído (o texto não afirma nenhum dos fatos)." })]),
      ...(r.discarded ?? []).map((d) => el("span", { className: "chip drop", title: "Resposta da IA descartada pela validação", textContent: "descartado · " + d })));
    const fl = $("#rvFindings");
    fl.replaceChildren(...(r.findings.length
      ? r.findings.map((f) => el("li", {}, el("b", { textContent: f.rotulo }), el("span", { textContent: f.problema }), el("br"), el("em", { textContent: f.sugestao ?? "" })))
      : [el("li", { className: "none", textContent: "Nenhuma contradição entre o texto e os campos." })]));
    status.textContent = `Pronto em ${(r.ms / 1000).toFixed(1)} s`;
  } catch (err) {
    status.textContent = err.message;
  } finally { btn.disabled = false; busy(false); }
});

// ─────────── evals ───────────
async function loadEvals() {
  const r = await api("evals");
  $("#evFolder").textContent = r.folder
    ? `Relatórios do AiKit.Eval em ${r.folder}`
    : "Configure AiKit:Studio:EvalResultsFolder com a pasta dos relatórios do AiKit.Eval.";
  const lastRun = r.runs.at(-1);
  decode($("#rdScore"), lastRun ? pct(lastRun.score) : "—");
  const charts = $("#evCharts");
  charts.replaceChildren();
  for (const [kind, title] of [["revisor", "Revisor · F1"], ["assistente", "Assistente · taxa de acerto"], ["ferramentas", "Ferramentas · acerto do function calling"], ["agentes", "Agentes · acerto (propõe certo, pergunta quando falta)"], ["ataques", "Ataques em documentos · acerto"]]) {
    // Um gráfico por conjunto de casos: não mistura, por exemplo, os agentes com os ataques ao agente
    const ofKind = r.runs.filter((x) => x.kind === kind);
    const suites = [...new Set(ofKind.map((x) => x.suite))];
    for (const suite of suites)
      charts.append(chart(suites.length > 1 ? `${title} · ${suite}` : title, ofKind.filter((x) => x.suite === suite)));
  }
  const rows = $("#evRows");
  rows.replaceChildren(...[...r.runs].reverse().map((x) => el("tr", {},
    ...[fmtDate(x.date), x.kind, x.model ?? "–", pct(x.score), pct(x.precision), pct(x.recall),
        x.meanMs ? (x.meanMs / 1000).toFixed(1) + " s" : "–"].map((t) => el("td", { textContent: t })))));
  if (!r.runs.length) rows.append(el("tr", {}, el("td", { className: "empty", colSpan: 7, textContent: "Nenhuma rodada encontrada." })));
}

function chart(title, runs) {
  const W = 520, H = 200, P = 24;
  const x = (i) => runs.length === 1 ? W / 2 : P + (i * (W - 2 * P)) / (runs.length - 1);
  const y = (v) => H - P - v * (H - 2 * P);
  const pts = runs.map((r, i) => `${x(i)},${y(r.score)}`).join(" ");
  const svgNs = "http://www.w3.org/2000/svg";
  const svg = document.createElementNS(svgNs, "svg");
  svg.setAttribute("viewBox", `0 0 ${W} ${H}`);
  svg.setAttribute("role", "img");
  svg.setAttribute("aria-label", `${title}: ${runs.map((r) => pct(r.score)).join(", ")}`);
  const add = (name, attrs) => { const n = document.createElementNS(svgNs, name); for (const k in attrs) n.setAttribute(k, attrs[k]); svg.append(n); return n; };
  for (const g of [0, 0.5, 1]) add("line", { x1: P, x2: W - P, y1: y(g), y2: y(g), stroke: "#1b2a36", "stroke-dasharray": g === 1 ? "" : "3 5" });
  add("polyline", { points: pts, fill: "none", stroke: "#3ae6ff", "stroke-width": 2.5, "stroke-linejoin": "round" });
  runs.forEach((r, i) => add("circle", { cx: x(i), cy: y(r.score), r: 4, fill: "#04080c", stroke: "#3ae6ff", "stroke-width": 2 })
    .append(Object.assign(document.createElementNS(svgNs, "title"), { textContent: `${fmtDate(r.date)} · ${pct(r.score)}` })));
  const last = runs.at(-1), prev = runs.at(-2);
  const delta = prev ? Math.round((last.score - prev.score) * 100) : null;
  return el("article", { className: "card glass chart" },
    el("h2", { textContent: title }),
    (() => { const n = el("div", { className: "now" }); decode(n, pct(last.score)); return n; })(),
    el("p", { className: "small muted", textContent: delta == null ? "primeira rodada" : `${delta >= 0 ? "+" : ""}${delta} p.p. em relação à rodada anterior` }),
    svg,
    el("div", { className: "legend" }, el("span", { textContent: fmtDate(runs[0].date) }), el("span", { textContent: `${runs.length} rodada(s)` }), el("span", { textContent: fmtDate(last.date) })));
}

// ─────────── início: carrega todas as estações ───────────
// ─────────── AGENTES: trilhas, propostas e taxa de aprovação (só metadados) ───────────
const STATUS = ["aprovada", "recusada", "vencida", "falhou", "pendente"];
const hhmm = (iso) => (iso ? new Date(iso).toLocaleTimeString("pt-BR", { hour: "2-digit", minute: "2-digit", second: "2-digit" }) : "–");
const secs = (ms) => (ms == null ? "–" : ms < 1000 ? `${ms} ms` : `${(ms / 1000).toFixed(1).replace(".", ",")} s`);

async function loadAgents() {
  const r = await api("agents");
  const info = $("#agInfo");
  if (!r.enabled) {
    info.textContent = "Este sistema não registrou agentes (AddAiKitAgents + MapAiKitAgents).";
    return;
  }
  const routes = r.routes.map((x) => x.name).join(", ");
  info.textContent = `Roteador ${r.router ? "ligado (" + routes + ")" : "desligado: agente geral"} · ` +
    `${r.actions.length} ação(ões) com aprovação · propostas valem ${r.approvalMinutes} min · atualiza a cada 10 s nesta estação.`;

  const a = r.activity;
  decode($("#agRuns"), String(a.runs));
  decode($("#agProps"), String(a.proposals));
  decode($("#agRate"), pct(a.approvalRate));
  decode($("#agBlocked"), String(a.blocked));

  // barra empilhada: como as propostas terminaram
  const counts = { aprovada: a.approved, recusada: a.rejected, vencida: a.expired, falhou: a.failed, pendente: a.pending };
  const total = Object.values(counts).reduce((x, y) => x + y, 0);
  $("#agStack").replaceChildren(...STATUS.filter((k) => counts[k] > 0)
    .map((k) => el("i", { className: "st-" + k, title: `${k}: ${counts[k]}`, style: `width:${(counts[k] / total) * 100}%;background:var(--c)` })));
  $("#agLegend").replaceChildren(...STATUS.map((k) => el("span", { className: "st-" + k, textContent: `${k} ${counts[k]}` })));

  // por ação
  const rows = $("#agActions");
  rows.replaceChildren(...(a.byAction.length ? a.byAction.map((x) => el("tr", {},
    el("td", {}, el("code", { textContent: x.action })), el("td", { textContent: x.proposed }), el("td", { textContent: x.approved }),
    el("td", { textContent: x.rejected }), el("td", { textContent: x.expired }), el("td", { textContent: pct(x.approvalRate) })))
    : [el("tr", {}, el("td", { colSpan: 6, className: "muted", textContent: "Nenhuma proposta ainda." }))]));
  $("#agRules").textContent = r.actions.map((x) => {
    const rules = [x.grounded.length && `ditos: ${x.grounded.join(", ")}`, x.futureDates.length && `datas futuras: ${x.futureDates.join(", ")}`, x.validates && "validação do sistema"].filter(Boolean);
    return `${x.name} confere ${rules.join(" · ") || "só os obrigatórios"}`;
  }).join(" | ");

  const chips = (box, obj) => box.replaceChildren(...(Object.keys(obj).length
    ? Object.entries(obj).sort((x, y) => y[1] - x[1]).map(([k, n]) => el("span", { className: "chip hit", textContent: `${k} · ${n}` }))
    : [el("span", { className: "muted small", textContent: "sem execuções ainda" })]));
  chips($("#agRoutes"), a.byRoute);
  chips($("#agOutcomes"), a.byOutcome);

  // trilhas
  $("#agTrails").replaceChildren(...(a.recentRuns.length ? a.recentRuns.map((run) => {
    const steps = el("div", { className: "steps" });
    run.steps.forEach((st, i) => {
      if (i) steps.append(el("i", { textContent: "→", ariaHidden: "true" }));
      steps.append(el("span", { className: st.kind, textContent: `${st.kind}: ${st.name}${st.ms ? " · " + secs(st.ms) : ""}${st.ok ? "" : " ✗"}` }));
    });
    return el("li", {},
      el("time", { dateTime: run.at, textContent: hhmm(run.at) }),
      el("div", {}, el("span", { className: "who", textContent: `${run.user} · ${run.outcome}` }), steps),
      el("span", { className: "ms", textContent: secs(run.ms) }));
  }) : [el("li", { className: "muted", textContent: "Nenhuma execução ainda. Use o agente do sistema (no exemplo: /agente.html)." })]));

  // propostas
  $("#agProposals").replaceChildren(...(a.recentProposals.length ? a.recentProposals.map((p) => el("tr", {},
    el("td", { textContent: hhmm(p.createdAt) }), el("td", {}, el("code", { textContent: p.action })),
    el("td", { textContent: p.user }), el("td", { textContent: p.route ?? "geral" }),
    el("td", {}, el("span", { className: "status st-" + p.status, textContent: p.status })),
    el("td", { textContent: hhmm(p.decidedAt) }), el("td", { textContent: secs(p.execMs) })))
    : [el("tr", {}, el("td", { colSpan: 7, className: "muted", textContent: "Nenhuma proposta ainda." }))]));
}

$("#agRefresh").addEventListener("click", () => loadAgents().catch((e) => console.warn("Studio:", e.message)));
// Atualiza sozinho só enquanto a estação está na tela (sem custo quando a pessoa está em outra parte)
let agVisible = false;
new IntersectionObserver((es) => { agVisible = es.some((e) => e.isIntersecting); }, { threshold: 0.1 }).observe($("#agents"));
setInterval(() => { if (agVisible && document.visibilityState === "visible") loadAgents().catch(() => {}); }, 10000);

for (const load of [loadOverview, loadTools, loadAgents, loadExample, loadSheets, loadEvals])
  load().catch((e) => console.warn("Studio:", e.message));
if (location.hash.length > 1) setTimeout(() => goTo(location.hash.slice(1)), 300);
