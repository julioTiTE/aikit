/* AiKit · Revisão em segundo plano ("a IA extrai, o código decide"). Servido por {RoutePrefix}/review.js.

   Uso em qualquer página:
     <script src="/aikit/revisor/review.js"></script>
     <script>
       const revisao = AiKitReview.attach({
         sheet: "acidente",                 // folha configurada em AiKit:Review:Sheets
         text: "#Descricao",                // o texto livre (textarea)
         fields: "[data-aikit-field]",      // campos comparados (ou função que devolve [{id, label, value}])
         start: "#etapa-relato",            // começa quando este elemento aparece (null = já começa)
         panel: "#revisaoIA",               // onde mostrar o resultado (opcional)
       });
       // No botão Gravar/Revisar: o resultado normalmente já está pronto (sem esperar a IA)
       const r = await revisao.now();
     </script>

   Como funciona:
   - Depois que a etapa aparece, cada pausa na digitação (1,2 s) manda o texto; o pedido anterior é cancelado.
   - O servidor guarda a EXTRAÇÃO por texto: mudar só um campo refaz a comparação na hora, sem chamar a IA.
   - Campos: valor "como o operador vê" (texto da opção do select, Sim/Não do checkbox). Rótulo: data-aikit-label,
     o <label for> do campo ou o id.
   - Pré-preenchimento: a mesma leitura sugere valores para campos VAZIOS ("A IA pode preencher"), com
     botão Aplicar. Nada é preenchido sem o clique do operador. Desligue com prefill: false.
   - Eventos: "aikit:review" no document (detail = resultado ou {state, error}). */
(function () {
    'use strict';
    if (window.AiKitReview) return;

    var script = document.currentScript;
    var base = (script && script.src ? script.src : '/aikit/revisor/review.js').replace(/\/review\.js(\?.*)?$/, '');
    var configPromise = null;

    function config() {
        if (!configPromise) {
            configPromise = fetch(base + '/config', { credentials: 'same-origin', headers: { 'Accept': 'application/json' } })
                .then(function (r) { if (!r.ok) throw new Error('Revisor indisponível (' + r.status + ')'); return r.json(); })
                .catch(function (e) { configPromise = null; throw e; });
        }
        return configPromise;
    }

    var $ = function (x) { return typeof x === 'string' ? document.querySelector(x) : x; };

    function labelOf(el) {
        if (el.dataset && el.dataset.aikitLabel) return el.dataset.aikitLabel;
        if (el.id) {
            var l = document.querySelector('label[for="' + CSS.escape(el.id) + '"]');
            if (l) return l.textContent.trim();
        }
        return el.dataset && el.dataset.aikitField || el.id || el.name || '';
    }

    function valueOf(el) {
        if (el.tagName === 'SELECT') {
            var o = el.options[el.selectedIndex];
            return o && o.value !== '' ? o.text.trim() : '';
        }
        if (el.type === 'checkbox') return el.checked ? 'Sim' : 'Não';
        if (el.type === 'radio' || el.querySelector) {
            var checked = el.type === 'radio' ? (el.checked ? el : null) : el.querySelector('input[type=radio]:checked');
            if (checked) {
                var lab = checked.id && document.querySelector('label[for="' + CSS.escape(checked.id) + '"]');
                return lab ? lab.textContent.trim() : checked.value;
            }
            if (el.type === 'radio') return '';
        }
        return (el.value == null ? '' : String(el.value)).trim();
    }

    function collect(fields) {
        if (typeof fields === 'function') return fields();
        return Array.prototype.map.call(document.querySelectorAll(fields), function (el) {
            return { id: (el.dataset && el.dataset.aikitField) || el.id, label: labelOf(el), value: valueOf(el) };
        }).filter(function (f) { return f.id; });
    }

    var STYLE = '.aikit-rv{font:14px/1.45 system-ui,"Segoe UI",sans-serif;border:1px solid var(--aikit-rv-line,#d5dde3);border-radius:10px;padding:12px 14px;background:var(--aikit-rv-bg,#fff);color:var(--aikit-rv-text,#1d2b36)}' +
        '.aikit-rv-head{display:flex;align-items:center;gap:8px;font-weight:600}' +
        '.aikit-rv-dot{width:9px;height:9px;border-radius:50%;background:#9aa8b3;flex:none}' +
        '.aikit-rv[data-state=running] .aikit-rv-dot{background:var(--aikit-rv-accent,#0e7c86);animation:aikit-rv-pulse .9s ease-in-out infinite alternate}' +
        '.aikit-rv[data-state=ok] .aikit-rv-dot{background:#2e9d5b}.aikit-rv[data-state=found] .aikit-rv-dot{background:#d38b12}.aikit-rv[data-state=error] .aikit-rv-dot{background:#c2414b}' +
        '.aikit-rv-note{font-weight:400;opacity:.7;font-size:12px;margin-left:auto}' +
        '.aikit-rv ul{list-style:none;margin:10px 0 0;padding:0;display:grid;gap:8px}' +
        '.aikit-rv li{border-left:3px solid #d38b12;padding:6px 10px;background:var(--aikit-rv-item,#fbf6ec);border-radius:0 8px 8px 0}' +
        '.aikit-rv li[data-sev=erro]{border-left-color:#c2414b}' +
        '.aikit-rv li small{display:block;opacity:.75;margin-top:2px}' +
        '.aikit-rv button{margin-top:6px;font:inherit;font-size:12.5px;border:1px solid currentColor;background:none;color:var(--aikit-rv-accent,#0e7c86);border-radius:6px;padding:2px 8px;cursor:pointer}' +
        '.aikit-rv-flash{outline:3px solid var(--aikit-rv-accent,#0e7c86)!important;outline-offset:2px;transition:outline-color 1.2s}' +
        '.aikit-rv-fill{margin-top:12px;padding-top:10px;border-top:1px dashed var(--aikit-rv-line,#d5dde3)}.aikit-rv-fill b{font-size:13px}' +
        '.aikit-rv-fill ul li{border-left-color:var(--aikit-rv-accent,#0e7c86)}.aikit-rv-fill .all{margin-left:8px}' +
        '@keyframes aikit-rv-pulse{to{opacity:.35}}@media (prefers-reduced-motion:reduce){.aikit-rv[data-state=running] .aikit-rv-dot{animation:none}}';

    function injectStyle() {
        if (document.getElementById('aikit-rv-style')) return;
        var s = document.createElement('style');
        s.id = 'aikit-rv-style';
        s.textContent = STYLE;
        document.head.appendChild(s);
    }

    function goToField(id) {
        var el = document.getElementById(id) || document.querySelector('[data-aikit-field="' + CSS.escape(id) + '"]');
        if (!el) return;
        el.dispatchEvent(new CustomEvent('aikit:goto', { bubbles: true }));   // a página pode abrir a etapa do campo
        el.scrollIntoView({ block: 'center', behavior: 'smooth' });
        if (el.focus) el.focus({ preventScroll: true });
        el.classList.add('aikit-rv-flash');
        setTimeout(function () { el.classList.remove('aikit-rv-flash'); }, 1600);
    }

    var fold = function (t) { return String(t == null ? '' : t).normalize('NFD').replace(/[\u0300-\u036f]/g, '').toLowerCase().trim(); };

    /** Põe o valor sugerido no campo como o operador faria (select pelo texto da opção, checkbox por Sim/Não). */
    function applyValue(id, value) {
        var el = document.getElementById(id) || document.querySelector('[data-aikit-field="' + CSS.escape(id) + '"]');
        if (!el) return false;
        if (el.tagName === 'SELECT') {
            var opt = Array.prototype.find.call(el.options, function (o) { return fold(o.text) === fold(value) || fold(o.value) === fold(value); });
            if (!opt) return false;
            el.value = opt.value;
        } else if (el.type === 'checkbox') {
            el.checked = ['sim', 's', 'true', 'yes'].indexOf(fold(value)) >= 0;
        } else {
            el.value = value;
        }
        el.dispatchEvent(new Event('input', { bubbles: true }));
        el.dispatchEvent(new Event('change', { bubbles: true }));
        return true;
    }

    function attach(opts) {
        if (!opts || !opts.sheet) throw new Error('AiKitReview.attach: informe "sheet".');
        var textEl = $(opts.text);
        if (!textEl) throw new Error('AiKitReview.attach: texto "' + opts.text + '" não encontrado.');
        var fields = opts.fields || '[data-aikit-field]';
        var idleMs = opts.idleMs || 1200;
        var panel = $(opts.panel);
        var started = !opts.start;
        var timer = null, controller = null, inflight = null, inflightKey = null, seq = 0;
        var last = { key: null, result: null };
        var state = 'idle';

        if (panel) { injectStyle(); panel.classList.add('aikit-rv'); panel.setAttribute('aria-live', 'polite'); }

        function payload() { return { fields: collect(fields), text: (textEl.value || '').trim() }; }
        function keyOf(p) { return JSON.stringify(p); }

        function emit(detail) {
            document.dispatchEvent(new CustomEvent('aikit:review', { detail: detail }));
            if (opts.onResult && detail.findings) opts.onResult(detail);
            if (opts.onState) opts.onState(detail.state, detail);
        }

        function render(st, data) {
            state = st;
            if (!panel) return;
            panel.dataset.state = st;
            var head = '<div class="aikit-rv-head"><span class="aikit-rv-dot" aria-hidden="true"></span><span></span><span class="aikit-rv-note"></span></div>';
            panel.innerHTML = head;
            var title = panel.querySelector('.aikit-rv-head span:nth-child(2)');
            var note = panel.querySelector('.aikit-rv-note');
            if (st === 'waiting') title.textContent = 'A IA revisa o relato quando ele estiver escrito.';
            else if (st === 'running') title.textContent = 'IA revisando o relato…';
            else if (st === 'error') title.textContent = 'Revisão da IA indisponível agora' + (data && data.error ? ': ' + data.error : '.');
            else if (st === 'ok') title.textContent = 'IA: nada a conferir.';
            else if (st === 'found') title.textContent = 'IA: ' + data.findings.length + (data.findings.length === 1 ? ' ponto para conferir' : ' pontos para conferir');
            else title.textContent = 'Revisão da IA';
            if (data && data.ms != null && (st === 'ok' || st === 'found'))
                note.textContent = data.cached ? 'já estava pronta' : (data.ms / 1000).toFixed(1).replace('.', ',') + ' s';
            if (st === 'found') {
                var ul = document.createElement('ul');
                data.findings.forEach(function (f) {
                    var li = document.createElement('li');
                    li.dataset.sev = f.severity || 'atencao';
                    var p = document.createElement('div'); p.textContent = f.problema;
                    li.appendChild(p);
                    if (f.sugestao) { var s = document.createElement('small'); s.textContent = f.sugestao; li.appendChild(s); }
                    var b = document.createElement('button'); b.type = 'button'; b.textContent = 'Ir para o campo: ' + f.rotulo;
                    b.addEventListener('click', function () { goToField(f.campo); });
                    li.appendChild(b);
                    ul.appendChild(li);
                });
                panel.appendChild(ul);
            }
            // "A IA propõe, o humano aprova": campos vazios que o relato já responde
            var sug = data && data.suggestions ? data.suggestions.filter(function (x) { return !x.conflict; }) : [];
            if ((st === 'ok' || st === 'found') && sug.length && opts.prefill !== false) {
                var box = document.createElement('div'); box.className = 'aikit-rv-fill';
                var h = document.createElement('b'); h.textContent = 'A IA pode preencher a partir do relato:';
                box.appendChild(h);
                var all = document.createElement('button'); all.type = 'button'; all.className = 'all'; all.textContent = 'Aplicar todas';
                all.addEventListener('click', function () { sug.forEach(function (x) { applyValue(x.field, x.value); }); });
                box.appendChild(all);
                var list = document.createElement('ul');
                sug.forEach(function (x) {
                    var li = document.createElement('li');
                    var t = document.createElement('div'); t.textContent = x.label + ': ' + x.display;
                    li.appendChild(t);
                    if (x.evidence) { var ev = document.createElement('small'); ev.textContent = 'No relato: "' + x.evidence + '"'; li.appendChild(ev); }
                    var b = document.createElement('button'); b.type = 'button'; b.textContent = 'Aplicar';
                    b.addEventListener('click', function () { if (!applyValue(x.field, x.value)) b.textContent = 'Não consegui aplicar'; });
                    li.appendChild(b);
                    list.appendChild(li);
                });
                box.appendChild(list);
                panel.appendChild(box);
            }
        }

        function run() {
            var p = payload();
            var key = keyOf(p);
            if (last.key === key && last.result) return Promise.resolve(last.result);
            if (inflight && inflightKey === key) return inflight;
            var my = ++seq;

            return config().then(function (cfg) {
                if (my !== seq) return last.result || { findings: [], extracted: {}, waiting: true };   // já veio um pedido mais novo
                if (controller) controller.abort();   // o texto mudou: o pedido anterior não interessa mais
                if (p.text.length < (cfg.minTextLength || 20)) {
                    var w = { findings: [], extracted: {}, waiting: true };
                    render('waiting'); emit({ state: 'waiting' });
                    return w;
                }
                controller = new AbortController();
                var mine = controller;
                render('running'); emit({ state: 'running' });
                var headers = { 'Content-Type': 'application/json', 'Accept': 'application/json' };
                if (cfg.token) headers[cfg.header || 'RequestVerificationToken'] = cfg.token;
                inflightKey = key;
                inflight = fetch(base + '/' + encodeURIComponent(opts.sheet), {
                    method: 'POST', credentials: 'same-origin', headers: headers, body: JSON.stringify(p), signal: mine.signal
                })
                    .then(function (r) {
                        return r.json().catch(function () { return {}; }).then(function (body) {
                            if (!r.ok) throw new Error(body.erro || ('Erro ' + r.status));
                            return body;
                        });
                    })
                    .then(function (result) {
                        last = { key: key, result: result };
                        if (my !== seq) return result;   // resposta velha: não pinta por cima da nova
                        var st = result.findings.length ? 'found' : 'ok';
                        render(st, result);
                        result.state = st;
                        emit(result);
                        return result;
                    })
                    .catch(function (e) {
                        if (e.name === 'AbortError' || my !== seq) throw e;
                        render('error', { error: e.message });
                        emit({ state: 'error', error: e.message });
                        throw e;
                    })
                    .finally(function () { if (controller === mine) { controller = null; inflight = null; inflightKey = null; } });
                return inflight;
            });
        }

        function schedule(ms) {
            if (!started) return;
            clearTimeout(timer);
            timer = setTimeout(function () { run().catch(function () { }); }, ms);
        }

        function start() {
            if (started) return;
            started = true;
            schedule(0);
        }

        textEl.addEventListener('input', function () { schedule(idleMs); });
        var onField = function (e) {
            var t = e.target;
            if (t === textEl) return;   // o texto tem a própria espera (idleMs)
            if (typeof fields === 'function' || (t.closest && t.closest(fields))) schedule(300);
        };
        document.addEventListener('change', onField);
        document.addEventListener('input', onField);

        if (opts.start) {
            var startEl = $(opts.start);
            if (!startEl) throw new Error('AiKitReview.attach: "start" não encontrado.');
            var io = new IntersectionObserver(function (entries) {
                if (entries.some(function (e) { return e.isIntersecting; })) { io.disconnect(); start(); }
            }, { threshold: 0.15 });
            io.observe(startEl);
        } else {
            schedule(0);
        }
        render(state);

        return {
            /** Começa já (ex.: a página chegou à última etapa por um botão "Próximo"). */
            start: start,
            /** Resultado para o texto e campos de agora; se já estiver pronto, volta na hora. */
            now: function () { started = true; clearTimeout(timer); return run(); },
            get state() { return state; },
            get last() { return last.result; },
            stop: function () {
                clearTimeout(timer);
                if (controller) controller.abort();
                document.removeEventListener('change', onField);
                document.removeEventListener('input', onField);
            }
        };
    }

    window.AiKitReview = { attach: attach };
})();
