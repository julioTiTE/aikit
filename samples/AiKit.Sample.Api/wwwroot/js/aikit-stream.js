// aikit-stream.js — renderização de respostas em streaming e espelho do mascaramento de PII.
// Na versão real, os tokens chegam do endpoint SSE (/api/chat/stream). Aqui, `streamInto`
// recebe o texto completo e o "solta" token a token; `appendToken` é a mesma função que
// o consumidor SSE real chama a cada evento "token".
//
// Blazor: o C# recebe os tokens (HttpClient + SSE ou IChatClient direto no servidor) e chama
//   await _stream.InvokeVoidAsync("appendToken", _bodyRef, token);
// para manter o efeito de digitação sem re-renderizar o componente inteiro a cada token.

// ── Mascaramento (espelho do BrazilianPiiRedactor do C#) ───────────────────────────
const digits = (s) => [...s].filter((c) => c >= "0" && c <= "9").map(Number);

export function isValidCpf(v) {
  const d = digits(v);
  if (d.length !== 11 || d.every((x) => x === d[0])) return false;
  let s = 0; for (let i = 0; i < 9; i++) s += d[i] * (10 - i);
  let r = s % 11; if (d[9] !== (r < 2 ? 0 : 11 - r)) return false;
  s = 0; for (let i = 0; i < 10; i++) s += d[i] * (11 - i);
  r = s % 11; return d[10] === (r < 2 ? 0 : 11 - r);
}

export function isValidCns(v) {
  const d = digits(v);
  if (d.length !== 15 || ![1, 2, 7, 8, 9].includes(d[0])) return false;
  let s = 0; for (let i = 0; i < 15; i++) s += d[i] * (15 - i);
  return s % 11 === 0;
}

const RULES = [
  ["EMAIL", /[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\.[A-Za-z]{2,}/g],
  ["CNS", /(?<!\d)[1-27-9]\d{2}[ .]?\d{4}[ .]?\d{4}[ .]?\d{4}(?!\d)/g, isValidCns],
  ["CPF", /(?<!\d)\d{3}\.?\d{3}\.?\d{3}-?\d{2}(?!\d)/g, isValidCpf],
  ["TELEFONE", /(?<!\d)(?:\+?55[\s-]?)?(?:\(\d{2}\)\s?|\d{2}[\s-]?)9?\d{4}[\s-]?\d{4}(?!\d)/g],
  ["CEP", /(?<!\d)\d{5}-\d{3}(?!\d)/g],
];

/** @returns {{ masked: string, matches: {type:string, value:string, placeholder:string}[] }} */
export function redact(text) {
  const byValue = new Map(), counters = {}, matches = [];
  let masked = text;
  for (const [type, re, valid] of RULES) {
    masked = masked.replace(re, (v) => {
      if (valid && !valid(v)) return v;
      const key = `${type}|${v}`;
      if (!byValue.has(key)) {
        counters[type] = (counters[type] || 0) + 1;
        const placeholder = `[${type}_${counters[type]}]`;
        byValue.set(key, placeholder);
        matches.push({ type, value: v, placeholder });
      }
      return byValue.get(key);
    });
  }
  return { masked, matches };
}

export const escapeHtml = (s) =>
  s.replace(/[&<>"']/g, (c) => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;" }[c]));

/** HTML da mensagem do usuário com cada dado pessoal destacado e o marcador no tooltip. */
export function highlightPii(text, matches) {
  let html = escapeHtml(text);
  for (const m of matches) {
    const v = escapeHtml(m.value);
    html = html.split(v).join(`<span class="pii is-scan" data-mask="enviado como ${m.placeholder}">${v}</span>`);
  }
  return html;
}

/** HTML do texto mascarado com os marcadores destacados. */
export function highlightPlaceholders(masked) {
  return escapeHtml(masked).replace(/\[[A-Z]+_\d+\]/g, (p) => `<span class="ph">${p}</span>`);
}

// ── Streaming ──────────────────────────────────────────────────────────────────────
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));

/** Blocos: parágrafos separados por linha em branco; linhas "- " viram itens de lista. */
function parseBlocks(text) {
  const out = [];
  for (const para of text.split(/\n{2,}/)) {
    const lines = para.split("\n");
    if (lines.every((l) => l.trimStart().startsWith("- "))) {
      lines.forEach((l) => out.push({ kind: "li", text: l.trimStart().slice(2) }));
    } else {
      out.push({ kind: "p", text: para.replace(/\n/g, " ") });
    }
  }
  return out;
}

/** Tokens: palavras, espaços, citações [n] e trechos em **negrito**. */
function* tokenize(text) {
  const re = /\*\*([^*]+)\*\*|\[(\d+)\]|(\s+)|([^\s[*]+|[[*])/g;
  let m;
  while ((m = re.exec(text))) {
    if (m[1]) { for (const w of m[1].split(/(\s+)/)) if (w) yield { t: "b", v: w }; }
    else if (m[2]) yield { t: "cite", v: m[2] };
    else if (m[3]) yield { t: "s", v: m[3] };
    else yield { t: "w", v: m[4] };
  }
}

function tokenNode(tok) {
  if (tok.t === "cite") {
    const b = document.createElement("button");
    b.type = "button";
    b.className = "cite";
    b.dataset.src = tok.v;
    b.textContent = tok.v;
    b.setAttribute("aria-label", `Fonte ${tok.v}`);
    return b;
  }
  if (tok.t === "b") {
    const s = document.createElement("strong");
    s.textContent = tok.v;
    return s;
  }
  return document.createTextNode(tok.v);
}

function delayFor(tok) {
  if (tok.t === "s") return 0;
  const base = 18 + Math.random() * 34;
  return /[.,:;!?]$/.test(tok.v) ? base + 110 : base;
}

/**
 * Escreve `text` em `root` token a token, com cursor piscando e blocos entrando em fade.
 * @returns {Promise<number>} quantidade de tokens escritos
 */
export async function streamInto(root, text, { onToken, reduce = false, instant = false } = {}) {
  const caret = document.createElement("span");
  caret.className = "caret";
  caret.setAttribute("aria-hidden", "true");
  let list = null, n = 0;

  for (const b of parseBlocks(text)) {
    let el;
    if (b.kind === "li") {
      if (!list) { list = document.createElement("ul"); list.className = "blk"; root.appendChild(list); }
      el = document.createElement("li");
      el.className = "li-in";
      list.appendChild(el);
    } else {
      list = null;
      el = document.createElement("p");
      el.className = "blk";
      root.appendChild(el);
    }
    if (!instant) el.appendChild(caret);

    for (const tok of tokenize(b.text)) {
      el.insertBefore(tokenNode(tok), instant ? null : caret);
      if (tok.t !== "s") { n++; onToken?.(n); }
      if (!instant && !reduce) {
        const d = delayFor(tok);
        if (d) await sleep(d);
      }
    }
    if (!instant && reduce) await sleep(60);
  }

  if (!instant) {
    caret.classList.add("caret--done");
    setTimeout(() => caret.remove(), 500);
  }
  return n;
}

/** Para o streaming real: adiciona um token ao último bloco (cria um <p> se preciso). */
export function appendToken(root, token) {
  let el = root.lastElementChild;
  if (!el || el.tagName !== "P") { el = document.createElement("p"); el.className = "blk"; root.appendChild(el); }
  el.appendChild(document.createTextNode(token));
}

// ── Renderizador incremental (streaming real vindo do C#) ─────────────────────────
/**
 * Recebe pedaços de texto em qualquer tamanho e mantém o Markdown simples correto:
 * parágrafos já fechados são renderizados uma vez; só o último é refeito a cada push.
 * Blazor:
 *   var r = await _stream.InvokeAsync<IJSObjectReference>("createRenderer", answerRef);
 *   await r.InvokeVoidAsync("push", pedaco);  ...  await r.InvokeVoidAsync("finish");
 */
export function createRenderer(root) {
  let buffer = "";
  let closed = 0;
  let live = null;

  const caret = document.createElement("span");
  caret.className = "caret";
  caret.setAttribute("aria-hidden", "true");

  function paint(container, para, withCaret) {
    container.replaceChildren();
    let list = null, last = null;
    for (const b of parseBlocks(para)) {
      if (b.kind === "li") {
        if (!list) { list = document.createElement("ul"); container.appendChild(list); }
        last = document.createElement("li");
        list.appendChild(last);
      } else {
        list = null;
        last = document.createElement("p");
        container.appendChild(last);
      }
      for (const tok of tokenize(b.text)) last.appendChild(tokenNode(tok));
    }
    if (withCaret) (last ?? container).appendChild(caret);
  }

  function block() {
    const el = document.createElement("div");
    el.className = "blk";
    root.appendChild(el);
    return el;
  }

  return {
    push(text) {
      if (!text) return;
      buffer += text;
      const paras = buffer.split(/\n{2,}/);
      while (closed < paras.length - 1) {
        live ??= block();
        paint(live, paras[closed], false);
        live = null;
        closed++;
      }
      live ??= block();
      paint(live, paras[paras.length - 1], true);
    },
    finish() {
      if (live) paint(live, buffer.split(/\n{2,}/).pop(), false);
      live = null;
    },
  };
}

/** Destaque cruzado: citação [n] na conversa ↔ cartão #src-n no painel de fontes. */
export function linkCitations(container) {
  const reduce = document.documentElement.classList.contains("reduce-motion");
  const card = (e) => {
    const c = e.target.closest?.(".cite");
    return c ? document.getElementById(`src-${c.dataset.src}`) : null;
  };
  const over = (e) => card(e)?.classList.add("is-hot");
  const out = (e) => card(e)?.classList.remove("is-hot");
  const click = (e) => {
    const el = card(e);
    if (!el) return;
    el.scrollIntoView({ behavior: reduce ? "auto" : "smooth", block: "nearest" });
    el.classList.add("is-hot");
    setTimeout(() => el.classList.remove("is-hot"), 1400);
  };
  container.addEventListener("pointerover", over);
  container.addEventListener("pointerout", out);
  container.addEventListener("click", click);
  return {
    dispose() {
      container.removeEventListener("pointerover", over);
      container.removeEventListener("pointerout", out);
      container.removeEventListener("click", click);
    },
  };
}

// ── Cliente SSE (fetch + POST) ─────────────────────────────────────────────────────
/**
 * Lê um fluxo Server-Sent Events de uma resposta fetch e chama onEvent(evento, dadoJson).
 * EventSource não serve aqui porque só faz GET; o AiKit recebe o histórico via POST.
 */
export async function readSse(response, onEvent) {
  const reader = response.body.getReader();
  const decoder = new TextDecoder();
  let buffer = "";
  for (;;) {
    const { value, done } = await reader.read();
    if (done) break;
    buffer += decoder.decode(value, { stream: true });
    let cut;
    while ((cut = buffer.indexOf("\n\n")) >= 0) {
      const raw = buffer.slice(0, cut);
      buffer = buffer.slice(cut + 2);
      let evt = "message", data = "";
      for (const line of raw.split("\n")) {
        if (line.startsWith("event:")) evt = line.slice(6).trim();
        else if (line.startsWith("data:")) data += line.slice(5).trim();
      }
      let parsed = data;
      try { parsed = data ? JSON.parse(data) : null; } catch { /* texto puro */ }
      onEvent(evt, parsed);
    }
  }
}
