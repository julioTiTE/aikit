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

// ─────────── fundo 3D (opcional) ───────────
let core = null;
(async () => {
  if (matchMedia("(prefers-reduced-motion: reduce)").matches) return;
  try {
    const { init } = await import("./core3d.js");
    core = init($("#core"));
    core.setProgress(1);
    core.setDock(1);
  } catch { /* sem internet para o Three.js: fica o gradiente */ }
})();
const busy = (on) => core?.setPulse(on ? 0.8 : 0);

// ─────────── abas ───────────
const tabs = [...document.querySelectorAll('[role="tab"]')];
const loaded = new Set();
function show(tab) {
  for (const t of tabs) {
    const on = t === tab;
    t.setAttribute("aria-selected", on);
    t.tabIndex = on ? 0 : -1;
    $("#" + t.getAttribute("aria-controls")).hidden = !on;
  }
  const id = tab.id.slice(2);
  history.replaceState(null, "", "#" + id);
  if (!loaded.has(id)) { loaded.add(id); loaders[id]?.(); }
}
tabs.forEach((t, i) => {
  t.addEventListener("click", () => show(t));
  t.addEventListener("keydown", (e) => {
    const d = e.key === "ArrowRight" ? 1 : e.key === "ArrowLeft" ? -1 : 0;
    if (!d) return;
    const next = tabs[(i + d + tabs.length) % tabs.length];
    next.focus(); show(next);
  });
});

// ─────────── visão geral ───────────
let info = null;
async function loadOverview() {
  info = await api("info");
  $("#sysName").textContent = info.system;
  $("#version").textContent = info.version ? "v" + info.version : "";
  $("#heroTitle").textContent = `Como está a IA do ${info.system}`;

  const kv = $("#models");
  kv.replaceChildren();
  const row = (k, v) => kv.append(el("dt", { textContent: k }), el("dd", { textContent: v ?? "–" }));
  row("Chat", info.chat ? `${info.chat.model} (${info.chat.local ? "local" : info.chat.provider})` : "não configurado");
  row("Embeddings", info.embeddings?.model);
  row("LGPD", info.pii ? `política ${info.pii}` : null);
  row("Ambiente", info.environment);

  const mods = $("#modules");
  mods.replaceChildren();
  for (const [k, label] of [["chat", "Chat"], ["assistant", "Assistente"], ["tools", "Ferramentas"], ["mcp", "MCP"], ["reviewer", "Revisor"]])
    mods.append(el("span", { className: "chip " + (info.modules[k] ? "on" : "off"), textContent: label }));

  loadHealth();
  loadAssistant();
}

async function loadHealth() {
  const s = $("#hStatus");
  s.replaceChildren(el("span", { className: "dot" }), el("span", { textContent: "Verificando…" }));
  const h = await api("health").catch((e) => ({ ok: false, note: e.message }));
  const state = h.ok === true ? "ok" : h.ok === false ? "bad" : "warn";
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
  box.append(el("div", { className: "stats" },
    stat(s.documents, "documentos na base"),
    stat(s.chunks, "trechos indexados"),
    stat(s.cachedAnswers ?? 0, "respostas em cache"),
    stat(s.lastSync ? fmtDate(s.lastSync) : "–", "última sincronização")));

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
    run.disabled = true; status.textContent = "Rodando…"; busy(true);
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
  $("#rvFields").replaceChildren();
  ex.fields.forEach(fieldRow);
}
$("#loadExample").addEventListener("click", loadExample);
$("#rvAddField").addEventListener("click", () => fieldRow());

$("#rvRun").addEventListener("click", async () => {
  const status = $("#rvStatus");
  let sheet;
  try { sheet = JSON.parse($("#rvSheet").value); }
  catch { status.textContent = "Os fatos não são um JSON válido."; return; }
  const fields = [...$("#rvFields").children].map((tr) => {
    const v = {}; tr.querySelectorAll("input").forEach((i) => (v[i.dataset.k] = i.value)); return v;
  }).filter((f) => f.id);

  const btn = $("#rvRun");
  btn.disabled = true; status.textContent = "A IA está lendo o texto…"; busy(true);
  try {
    const r = await api("review", { method: "POST", body: JSON.stringify({ sheet, fields, text: $("#rvText").value }) });
    $("#rvResult").hidden = false;
    const ex = $("#rvExtracted");
    const entries = Object.entries(r.extracted ?? {});
    ex.replaceChildren(...(entries.length
      ? entries.map(([k, v]) => el("span", { className: "chip hit", textContent: `${k} = ${v}` }))
      : [el("span", { className: "muted", textContent: "Nada extraído (o texto não afirma nenhum dos fatos)." })]));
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
  const charts = $("#evCharts");
  charts.replaceChildren();
  for (const [kind, title] of [["revisor", "Revisor · F1"], ["assistente", "Assistente · taxa de acerto"]]) {
    const runs = r.runs.filter((x) => x.kind === kind);
    if (runs.length) charts.append(chart(title, runs));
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
  return el("article", { className: "card chart" },
    el("h2", { textContent: title }),
    el("div", { className: "now", textContent: pct(last.score) }),
    el("p", { className: "small muted", textContent: delta == null ? "primeira rodada" : `${delta >= 0 ? "+" : ""}${delta} p.p. em relação à rodada anterior` }),
    svg,
    el("div", { className: "legend" }, el("span", { textContent: fmtDate(runs[0].date) }), el("span", { textContent: `${runs.length} rodada(s)` }), el("span", { textContent: fmtDate(last.date) })));
}

// ─────────── início ───────────
const loaders = { overview: loadOverview, tools: loadTools, review: loadExample, evals: loadEvals };
show(document.getElementById("t-" + (location.hash.slice(1) || "overview")) ?? tabs[0]);
