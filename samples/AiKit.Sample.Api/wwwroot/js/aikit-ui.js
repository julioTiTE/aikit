// aikit-ui.js — micro-interações reutilizáveis: botão magnético, abas com "tinta",
// cadeado LGPD com física de mola e contadores. Cada init devolve { dispose }.
// Requer GSAP global (window.gsap) para o botão magnético e contadores.
//
// Blazor (OnAfterRenderAsync, firstRender):
//   _ui = await JS.InvokeAsync<IJSObjectReference>("import", "./js/aikit-ui.js");
//   _magnet = await _ui.InvokeAsync<IJSObjectReference>("initMagnetic", _sendRef);
//   _lock   = await _ui.InvokeAsync<IJSObjectReference>("createLock", _sealRef);
//   await _lock.InvokeVoidAsync("secure", piiCount);

// Fonte única: a classe definida no <head> (Windows, botão do topo ou ?motion=)
const reduceMotion = () => document.documentElement.classList.contains("reduce-motion");

/** Mola amortecida (integração semi-implícita de Euler). Devolve função para cancelar. */
export function spring({ from, to, velocity = 0, stiffness = 420, damping = 14, mass = 1, onUpdate, onComplete }) {
  let x = from, v = velocity, last = performance.now(), id = 0;
  const step = (t) => {
    const dt = Math.min((t - last) / 1000, 1 / 30);
    last = t;
    const force = -stiffness * (x - to) - damping * v;
    v += (force / mass) * dt;
    x += v * dt;
    onUpdate(x);
    if (Math.abs(v) < 0.02 && Math.abs(x - to) < 0.02) { onUpdate(to); onComplete?.(); return; }
    id = requestAnimationFrame(step);
  };
  id = requestAnimationFrame(step);
  return () => cancelAnimationFrame(id);
}

/** Botão que é "puxado" pelo cursor quando ele se aproxima. */
export function initMagnetic(el, { strength = 0.38, radius = 80, inner = el.firstElementChild } = {}) {
  const coarse = matchMedia("(pointer: coarse)").matches;
  if (coarse || reduceMotion() || !window.gsap) return { dispose() {} };

  const ease = "elastic.out(1, 0.45)";
  const xTo = gsap.quickTo(el, "x", { duration: 0.7, ease });
  const yTo = gsap.quickTo(el, "y", { duration: 0.7, ease });
  const ixTo = inner ? gsap.quickTo(inner, "x", { duration: 0.5, ease }) : null;
  const iyTo = inner ? gsap.quickTo(inner, "y", { duration: 0.5, ease }) : null;

  const onMove = (e) => {
    const r = el.getBoundingClientRect();
    const dx = e.clientX - (r.left + r.width / 2);
    const dy = e.clientY - (r.top + r.height / 2);
    const near = Math.hypot(dx, dy) < radius + r.width / 2;
    const f = near ? strength : 0;
    xTo(dx * f); yTo(dy * f);
    ixTo?.(dx * f * 0.45); iyTo?.(dy * f * 0.45);
    el.classList.toggle("is-near", near);
  };
  const onLeave = () => { xTo(0); yTo(0); ixTo?.(0); iyTo?.(0); el.classList.remove("is-near"); };
  const onDown = () => gsap.to(el, { scale: 0.9, duration: 0.12, ease: "power2.out" });
  const onUp = () => gsap.to(el, { scale: 1, duration: 0.6, ease: "elastic.out(1, 0.35)" });

  window.addEventListener("pointermove", onMove, { passive: true });
  document.addEventListener("pointerleave", onLeave);
  el.addEventListener("pointerdown", onDown);
  window.addEventListener("pointerup", onUp);

  return {
    dispose() {
      window.removeEventListener("pointermove", onMove);
      document.removeEventListener("pointerleave", onLeave);
      el.removeEventListener("pointerdown", onDown);
      window.removeEventListener("pointerup", onUp);
      gsap.set([el, inner].filter(Boolean), { clearProps: "transform" });
    },
  };
}

/** Abas com indicador deslizante e navegação por setas (padrão ARIA tabs). */
export function initTabs(list, onChange) {
  // onChange pode ser uma função JS ou um DotNetObjectReference (Blazor → [JSInvokable] OnModeChanged)
  const notify = typeof onChange === "function"
    ? onChange
    : (mode) => onChange?.invokeMethodAsync("OnModeChanged", mode);
  const tabs = [...list.querySelectorAll('[role="tab"]')];
  const ink = list.querySelector(".tab-ink");

  const moveInk = (tab) => {
    if (!ink) return;
    ink.style.width = `${tab.offsetWidth}px`;
    ink.style.transform = `translateX(${tab.offsetLeft}px)`;
  };
  const select = (tab, focus = false) => {
    tabs.forEach((t) => {
      const on = t === tab;
      t.setAttribute("aria-selected", String(on));
      t.tabIndex = on ? 0 : -1;
    });
    moveInk(tab);
    if (focus) tab.focus();
    notify(tab.dataset.mode);
  };
  const onClick = (e) => { const t = e.target.closest('[role="tab"]'); if (t) select(t); };
  const onKey = (e) => {
    const i = tabs.indexOf(document.activeElement);
    if (i < 0) return;
    if (e.key === "ArrowRight") { e.preventDefault(); select(tabs[(i + 1) % tabs.length], true); }
    if (e.key === "ArrowLeft") { e.preventDefault(); select(tabs[(i - 1 + tabs.length) % tabs.length], true); }
  };
  const onResize = () => moveInk(tabs.find((t) => t.getAttribute("aria-selected") === "true") || tabs[0]);

  list.addEventListener("click", onClick);
  list.addEventListener("keydown", onKey);
  window.addEventListener("resize", onResize);
  document.fonts?.ready.then(onResize);
  onResize();

  return {
    select: (mode) => { const t = tabs.find((x) => x.dataset.mode === mode); if (t) select(t); },
    dispose() {
      list.removeEventListener("click", onClick);
      list.removeEventListener("keydown", onKey);
      window.removeEventListener("resize", onResize);
    },
  };
}

/**
 * Selo LGPD: o arco do cadeado abre e fecha com física de mola.
 * secure(n): abre rápido ("verificando") e fecha com quique; liga o estado verde.
 */
export function createLock(sealEl) {
  const shackle = sealEl.querySelector(".shackle");
  const body = sealEl.querySelector(".lock-body");
  const OPEN = -7;
  let y = 0, cancel = null, timer = 0;

  const setY = (val) => { y = val; shackle.style.transform = `translateY(${val}px) rotate(${val * 1.6}deg)`; };
  const animateTo = (to, cfg) => {
    cancel?.();
    if (reduceMotion()) { setY(to); return Promise.resolve(); }
    return new Promise((res) => { cancel = spring({ from: y, to, ...cfg, onUpdate: setY, onComplete: res }); });
  };

  setY(0);
  return {
    async secure(count = 0) {
      clearTimeout(timer);
      sealEl.classList.remove("is-locked");
      await animateTo(OPEN, { stiffness: 260, damping: 22 });
      await new Promise((r) => (timer = setTimeout(r, 260)));
      const closing = animateTo(0, { stiffness: 620, damping: 11, velocity: 40 });
      setTimeout(() => {
        sealEl.classList.add("is-locked");
        if (window.gsap && !reduceMotion())
          gsap.fromTo(body, { scale: 1.12 }, { scale: 1, duration: 0.7, ease: "elastic.out(1, 0.35)" });
      }, 90);
      await closing;
      return count;
    },
    open() { sealEl.classList.remove("is-locked"); return animateTo(OPEN, { stiffness: 260, damping: 22 }); },
    dispose() { cancel?.(); clearTimeout(timer); },
  };
}

/** Conta de um número a outro (tabular) */
export function countTo(el, value, { suffix = "", duration = 0.8, decimals = 0 } = {}) {
  if (!window.gsap || reduceMotion()) { el.textContent = value.toFixed(decimals) + suffix; return; }
  const from = parseFloat(el.textContent) || 0;
  const o = { v: from };
  gsap.to(o, { v: value, duration, ease: "power3.out", onUpdate: () => { el.textContent = o.v.toFixed(decimals) + suffix; } });
}

/** Textarea que cresce com o conteúdo */
export function autoGrow(ta, max = 160) {
  const fit = () => { ta.style.height = "auto"; ta.style.height = Math.min(ta.scrollHeight, max) + "px"; };
  ta.addEventListener("input", fit);
  fit();
  return { fit, dispose() { ta.removeEventListener("input", fit); } };
}

/**
 * Entrada com mola: o elemento sobe, passa um pouco do ponto, "bate" e assenta.
 * Amortecimento ~0,5 do crítico → um quique leve, sem ficar balançando.
 */
export function springIn(el, { x = 0, y = 26, scale = 0.94, stiffness = 320, damping = 17 } = {}) {
  if (reduceMotion()) return Promise.resolve();
  const apply = (k) => {
    el.style.transform = `translate3d(${x * k}px, ${y * k}px, 0) scale(${1 - (1 - scale) * k})`;
  };
  el.style.opacity = "0";
  el.style.willChange = "transform, opacity";
  apply(1);
  requestAnimationFrame(() => {
    el.style.transition = "opacity 0.28s ease-out";
    el.style.opacity = "1";
  });
  return new Promise((res) => {
    spring({
      from: 1, to: 0, stiffness, damping, onUpdate: apply,
      onComplete: () => {
        el.style.transform = el.style.transition = el.style.willChange = "";
        res();
      },
    });
  });
}

/** Inclinação 3D que acompanha o mouse, com reflexo de luz (usa --gx/--gy no CSS). */
export function initTilt(el, { max = 7 } = {}) {
  if (matchMedia("(pointer: coarse)").matches || reduceMotion() || !window.gsap) return { dispose() {} };

  gsap.set(el, { transformPerspective: 900 });
  const rx = gsap.quickTo(el, "rotationX", { duration: 0.6, ease: "power3.out" });
  const ry = gsap.quickTo(el, "rotationY", { duration: 0.6, ease: "power3.out" });
  let rect = null;

  const enter = () => { rect = el.getBoundingClientRect(); el.classList.add("is-tilting"); };
  const move = (e) => {
    rect ??= el.getBoundingClientRect();
    const px = (e.clientX - rect.left) / rect.width;
    const py = (e.clientY - rect.top) / rect.height;
    ry((px - 0.5) * 2 * max);
    rx(-(py - 0.5) * 2 * max);
    el.style.setProperty("--gx", `${(px * 100).toFixed(1)}%`);
    el.style.setProperty("--gy", `${(py * 100).toFixed(1)}%`);
  };
  const leave = () => { rx(0); ry(0); rect = null; el.classList.remove("is-tilting"); };

  el.addEventListener("pointerenter", enter);
  el.addEventListener("pointermove", move);
  el.addEventListener("pointerleave", leave);
  return {
    dispose() {
      el.removeEventListener("pointerenter", enter);
      el.removeEventListener("pointermove", move);
      el.removeEventListener("pointerleave", leave);
      gsap.set(el, { clearProps: "transform" });
    },
  };
}

/**
 * Digita `text` no campo como se fosse uma pessoa. Para se o usuário tocar no campo.
 * Só o evento final borbulha, então o Blazor (@bind) recebe uma atualização, não uma por letra.
 * @returns {Promise<boolean>} true se terminou de digitar
 */
export async function typeInto(el, text, { min = 14, max = 36 } = {}) {
  let aborted = false;
  const stop = () => (aborted = true);
  el.addEventListener("keydown", stop, { once: true });
  el.addEventListener("pointerdown", stop, { once: true });
  const local = () => el.dispatchEvent(new Event("input", { bubbles: false })); // só o autoGrow ouve

  if (reduceMotion()) { el.value = text; local(); }
  else {
    for (let i = 1; i <= text.length && !aborted; i++) {
      el.value = text.slice(0, i);
      local();
      await new Promise((r) => setTimeout(r, min + Math.random() * (max - min)));
    }
  }
  el.removeEventListener("keydown", stop);
  el.removeEventListener("pointerdown", stop);
  if (!aborted) el.dispatchEvent(new Event("input", { bubbles: true }));
  return !aborted;
}

/** Rola um container até o fim (usado durante o streaming). */
export function scrollToEnd(el) { if (el) el.scrollTop = el.scrollHeight; }
