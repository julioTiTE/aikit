/* AiKit · Assistente (painel). Servido por {RoutePrefix}/widget.js.
   Uso em qualquer página: <script src="~/aikit/assistente/widget.js" defer></script>
   - Lê a configuração em {base}/config (textos, sugestões, token). Sem permissão: não aparece nada.
   - Pergunta em {base}/ask e lê a resposta em streaming (Server-Sent Events).
   - API opcional: AiKitAssistant.setStage("Paciente"), .open(), .close(), .ask("texto"). */
(function () {
    'use strict';
    if (window.AiKitAssistant) return;

    var script = document.currentScript;
    var base = (script && script.src ? script.src : '/aikit/assistente/widget.js').replace(/\/widget\.js(\?.*)?$/, '');
    var cfg = null;
    var el = {};
    var busy = false;
    var stageOverride = null;
    var started = false;

    window.AiKitAssistant = {
        setStage: function (s) { stageOverride = s || null; if (el.panel && !el.panel.hidden) renderSuggestions(); },
        open: function () { if (cfg) open(); },
        close: function () { if (cfg) close(); },
        ask: function (t) { if (cfg) { open(); ask(t); } }
    };

    fetch(base + '/config', { credentials: 'same-origin', headers: { 'Accept': 'application/json' } })
        .then(function (r) {
            var type = r.headers.get('content-type') || '';
            return r.ok && type.indexOf('json') >= 0 ? r.json() : null;
        })
        .then(function (c) { if (c && c.enabled) { cfg = c; build(); } })
        .catch(function () { /* sem assistente nesta página */ });

    // ---------------- montagem ----------------
    var ICON = {
        spark: '<svg viewBox="0 0 24 24" aria-hidden="true"><path d="M12 2l1.8 5.2L19 9l-5.2 1.8L12 16l-1.8-5.2L5 9l5.2-1.8zM19 14l.9 2.6 2.6.9-2.6.9L19 21l-.9-2.6-2.6-.9 2.6-.9zM5 15l.7 1.8 1.8.7-1.8.7L5 20l-.7-1.8L2.5 17.5l1.8-.7z"/></svg>',
        close: '<svg viewBox="0 0 24 24" aria-hidden="true"><path d="M6 6l12 12M18 6L6 18" stroke-width="2" stroke-linecap="round"/></svg>',
        send: '<svg viewBox="0 0 24 24" aria-hidden="true"><path d="M4 12l16-8-6 16-2.5-6.5z"/></svg>',
        lock: '<svg viewBox="0 0 24 24" aria-hidden="true"><path d="M7 11V8a5 5 0 0110 0v3M5 11h14v10H5z" stroke-width="2" fill="none"/></svg>',
        up: '<svg viewBox="0 0 24 24" aria-hidden="true"><path d="M7 11v9H4v-9zM7 11l4-8c1.4 0 2.5 1.1 2.5 2.5V9h5a2 2 0 012 2.3l-1.2 7A2 2 0 0117.3 20H7" stroke-width="1.8" fill="none" stroke-linejoin="round"/></svg>',
        down: '<svg viewBox="0 0 24 24" aria-hidden="true"><g transform="rotate(180 12 12)"><path d="M7 11v9H4v-9zM7 11l4-8c1.4 0 2.5 1.1 2.5 2.5V9h5a2 2 0 012 2.3l-1.2 7A2 2 0 0117.3 20H7" stroke-width="1.8" fill="none" stroke-linejoin="round"/></g></svg>',
        doc: '<svg viewBox="0 0 24 24" aria-hidden="true"><path d="M6 2h8l4 4v16H6zM14 2v4h4" stroke-width="1.8" fill="none"/></svg>'
    };

    function build() {
        var css = document.createElement('link');
        css.rel = 'stylesheet';
        css.href = base + '/widget.css';
        document.head.appendChild(css);

        var root = document.createElement('div');
        root.className = 'akw';
        root.style.setProperty('--akw-cor', cfg.color || '#0e7c86');
        root.innerHTML =
            '<button type="button" class="akw-fab" aria-expanded="false" aria-controls="akw-panel">' +
            ICON.spark + '<span>' + esc(cfg.buttonLabel || 'Dúvidas?') + '</span></button>' +
            '<section class="akw-panel" id="akw-panel" role="dialog" aria-label="' + esc(cfg.title) + '" hidden>' +
            '  <header class="akw-head">' +
            '    <div class="akw-title"><b>' + esc(cfg.title) + '</b>' +
            (cfg.badge ? '<span class="akw-badge">' + ICON.lock + esc(cfg.badge) + '</span>' : '') + '</div>' +
            '    <button type="button" class="akw-x" aria-label="Fechar">' + ICON.close + '</button>' +
            '  </header>' +
            (cfg.notice ? '  <p class="akw-notice">' + esc(cfg.notice) + '</p>' : '') +
            '  <div class="akw-msgs" role="log" aria-live="polite"></div>' +
            '  <div class="akw-sugs" aria-label="Sugestões"></div>' +
            '  <form class="akw-form">' +
            '    <label class="akw-sr" for="akw-q">Sua dúvida</label>' +
            '    <textarea id="akw-q" rows="1" maxlength="' + (cfg.maxLength || 1000) + '" placeholder="' + esc(cfg.placeholder) + '"></textarea>' +
            '    <button type="submit" class="akw-send" aria-label="Enviar" disabled>' + ICON.send + '</button>' +
            '  </form>' +
            '  <div class="akw-count" aria-live="polite"></div>' +
            '</section>';
        document.body.appendChild(root);

        el.fab = root.querySelector('.akw-fab');
        el.panel = root.querySelector('.akw-panel');
        el.msgs = root.querySelector('.akw-msgs');
        el.sugs = root.querySelector('.akw-sugs');
        el.form = root.querySelector('.akw-form');
        el.q = root.querySelector('textarea');
        el.send = root.querySelector('.akw-send');
        el.count = root.querySelector('.akw-count');

        el.fab.onclick = open;
        root.querySelector('.akw-x').onclick = close;
        document.addEventListener('keydown', function (e) { if (e.key === 'Escape' && !el.panel.hidden) close(); });
        el.form.addEventListener('submit', function (e) { e.preventDefault(); ask(el.q.value); });
        el.q.addEventListener('keydown', function (e) {
            if (e.key === 'Enter' && !e.shiftKey) { e.preventDefault(); ask(el.q.value); }
        });
        el.q.addEventListener('input', onType);
    }

    function open() {
        el.panel.hidden = false;
        el.fab.setAttribute('aria-expanded', 'true');
        el.fab.classList.add('akw-fab--hidden');
        if (!started) {
            started = true;
            bubble('ai').innerHTML = '<div class="akw-text"><p>' + esc(cfg.greeting) + '</p></div>';
        }
        renderSuggestions();
        setTimeout(function () { el.q.focus(); }, 50);
    }

    function close() {
        el.panel.hidden = true;
        el.fab.setAttribute('aria-expanded', 'false');
        el.fab.classList.remove('akw-fab--hidden');
        el.fab.focus();
    }

    function onType() {
        el.q.style.height = 'auto';
        el.q.style.height = Math.min(el.q.scrollHeight, 120) + 'px';
        el.send.disabled = busy || !el.q.value.trim();
        var max = cfg.maxLength || 1000, n = el.q.value.length;
        el.count.textContent = n >= max * 0.8 ? n + '/' + max : '';
    }

    // ---------------- etapa e sugestões ----------------
    function currentStage() {
        if (stageOverride) return stageOverride;
        var n = cfg.stageSelector ? document.querySelector(cfg.stageSelector) : null;
        if (n && n.textContent.trim()) return n.textContent.trim();
        var m = document.querySelector('[data-aikit-stage]');
        return m ? m.getAttribute('data-aikit-stage') : '';
    }

    function renderSuggestions() {
        el.sugs.innerHTML = '';
        if (el.msgs.querySelector('.akw-me')) return; // só antes da primeira pergunta
        var all = cfg.suggestions || {}, stage = (currentStage() || '').toLowerCase(), list = null;
        Object.keys(all).forEach(function (k) { if (k.toLowerCase() === stage) list = all[k]; });
        list = list || all['*'] || [];
        list.forEach(function (t) {
            var b = document.createElement('button');
            b.type = 'button';
            b.textContent = t;
            b.onclick = function () { ask(t); };
            el.sugs.appendChild(b);
        });
    }

    // ---------------- conversa ----------------
    function bubble(who) {
        var m = document.createElement('div');
        m.className = 'akw-msg ' + (who === 'me' ? 'akw-me' : 'akw-ai');
        el.msgs.appendChild(m);
        scroll();
        return m;
    }

    function ask(text) {
        text = (text || '').trim();
        if (!text || busy) return;
        busy = true;
        el.q.value = '';
        onType();
        el.sugs.innerHTML = '';

        var me = bubble('me');
        me.innerHTML = '<div class="akw-text">' + esc(text) + '</div>';

        var ai = bubble('ai');
        ai.innerHTML =
            '<div class="akw-typing"><i></i><i></i><i></i><span></span></div>' +
            '<div class="akw-text" hidden></div>' +
            '<div class="akw-src" hidden></div>';
        var typing = ai.querySelector('.akw-typing'), stageTxt = typing.querySelector('span');
        var out = ai.querySelector('.akw-text'), srcEl = ai.querySelector('.akw-src');
        var raw = '', sources = [], refusal = false, smallTalk = false, errored = false, stage = currentStage();

        function paint(final) {
            out.hidden = false;
            out.innerHTML = markdown(clean(raw)) + (final ? '' : '<span class="akw-caret" aria-hidden="true"></span>');
        }
        function fail(msg) {
            errored = true;
            typing.hidden = true;
            out.hidden = false;
            out.innerHTML = (raw ? markdown(clean(raw)) : '') + '<p class="akw-err">' + esc(msg) + '</p>';
        }

        var headers = { 'Content-Type': 'application/json', 'Accept': 'text/event-stream' };
        headers[cfg.headerName || 'RequestVerificationToken'] = cfg.token;

        fetch(base + '/ask', {
            method: 'POST', credentials: 'same-origin', headers: headers,
            body: JSON.stringify({ question: text, stage: stage })
        })
            .then(function (r) {
                var type = r.headers.get('content-type') || '';
                if (!r.ok || type.indexOf('text/event-stream') < 0)
                    return r.json().then(
                        function (j) { throw new Error(j.erro || 'Não foi possível responder agora.'); },
                        function () { throw new Error(r.status === 403 ? 'Você não tem permissão para usar o assistente.' : 'Não foi possível responder agora.'); });
                return readSse(r, function (ev, data) {
                    if (ev === 'stage') stageTxt.textContent = data || '';
                    else if (ev === 'privacy' && data && data.types && data.types.length) {
                        var p = document.createElement('div');
                        p.className = 'akw-privacy';
                        p.innerHTML = ICON.lock + 'Ocultei ' + esc(data.types.join(', ')) + ' antes de enviar.';
                        me.appendChild(p);
                    }
                    else if (ev === 'sources') sources = data || [];
                    else if (ev === 'token') { typing.hidden = true; raw += data; paint(false); scroll(); }
                    else if (ev === 'error') fail(data);
                    else if (ev === 'done') { refusal = !!(data && data.refusal); smallTalk = !!(data && data.smallTalk); }
                });
            })
            .catch(function (e) { fail(e.message || 'Falha de conexão.'); })
            .then(function () {
                typing.hidden = true;
                if (raw && !out.querySelector('.akw-err')) paint(true);
                if (!refusal && cfg.sources === 'cited') showSources(srcEl, sources, cited(raw));
                if (cfg.feedback && raw && !errored && !smallTalk) {
                    var nums = cited(raw), names = [];
                    sources.forEach(function (s) { if (nums.indexOf(s.number) >= 0 && names.indexOf(s.name) < 0) names.push(s.name); });
                    showFeedback(ai, { question: text, answer: clean(raw), stage: stage, sources: names });
                }
                busy = false;
                onType();
                scroll();
                el.q.focus();
            });
    }

    // "Fonte: Regras do Sistema de Notificações" discreto; clique mostra o trecho usado
    function showSources(box, all, numbers) {
        var used = all.filter(function (s) { return numbers.indexOf(s.number) >= 0; });
        if (!used.length) return;
        var seen = {}, names = [];
        used.forEach(function (s) { if (!seen[s.name]) { seen[s.name] = 1; names.push(s.name); } });
        box.hidden = false;
        box.innerHTML =
            '<button type="button" class="akw-src-btn" aria-expanded="false">' + ICON.doc +
            '<span>Fonte: ' + esc(names.join(' · ')) + '</span></button>' +
            '<div class="akw-src-body" hidden>' + used.map(function (s) {
                return '<p><b>' + esc(s.name) + '</b><br>' + esc(s.excerpt) + '</p>';
            }).join('') + '</div>';
        var btn = box.querySelector('button'), body = box.querySelector('.akw-src-body');
        btn.onclick = function () {
            body.hidden = !body.hidden;
            btn.setAttribute('aria-expanded', String(!body.hidden));
            scroll();
        };
    }

    // "Ajudou? 👍 👎": cada 👎 é uma pergunta real para melhorar documentos e avaliador
    function showFeedback(msg, payload) {
        var row = document.createElement('div');
        row.className = 'akw-fb';
        row.innerHTML = '<span>Ajudou?</span>' +
            '<button type="button" data-v="1" aria-label="Ajudou" title="Ajudou">' + ICON.up + '</button>' +
            '<button type="button" data-v="0" aria-label="Não ajudou" title="Não ajudou">' + ICON.down + '</button>';
        msg.appendChild(row);

        Array.prototype.forEach.call(row.querySelectorAll('button'), function (b) {
            b.onclick = function () {
                if (b.getAttribute('data-v') === '1') { send(true, null); return; }
                row.className = 'akw-fb akw-fb--open';
                row.innerHTML =
                    '<textarea rows="2" maxlength="500" placeholder="O que faltou ou estava errado? (opcional)"></textarea>' +
                    '<div class="akw-fb-acts"><button type="button" class="akw-fb-skip">Pular</button>' +
                    '<button type="button" class="akw-fb-send">Enviar</button></div>';
                var ta = row.querySelector('textarea');
                row.querySelector('.akw-fb-send').onclick = function () { send(false, ta.value); };
                row.querySelector('.akw-fb-skip').onclick = function () { send(false, null); };
                ta.focus();
                scroll();
            };
        });

        function send(helpful, comment) {
            row.className = 'akw-fb';
            row.innerHTML = '<span class="akw-fb-ok">Obrigado pelo retorno!</span>';
            var h = { 'Content-Type': 'application/json' };
            h[cfg.headerName || 'RequestVerificationToken'] = cfg.token;
            var body = { helpful: helpful, comment: comment || null };
            Object.keys(payload).forEach(function (k) { body[k] = payload[k]; });
            fetch(base + '/feedback', { method: 'POST', credentials: 'same-origin', headers: h, body: JSON.stringify(body) })
                .catch(function () { /* avaliação é opcional: não incomoda o usuário */ });
        }
    }

    // ---------------- texto ----------------
    function cited(text) {
        var n = [], m, re = /\[(\d+(?:\s*,\s*\d+)*)\]/g;
        while ((m = re.exec(text))) m[1].split(',').forEach(function (x) { n.push(+x.trim()); });
        return n;
    }

    // tira as marcas [1] e frases como "De acordo com o trecho [1]," que não dizem nada ao usuário
    function clean(text) {
        var t = text
            .replace(/(de acordo com|conforme|segundo)\s+(o\s+)?(trecho|a regra|o documento)\s*\[\d+(\s*,\s*\d+)*\],?\s*/gi, '')
            .replace(/,?\s*(conforme|como)\s+(mencionado|descrito|indicado)?\s*(no|na)\s+(trecho|regra)\s*\[\d+(\s*,\s*\d+)*\]/gi, '')
            .replace(/\s*\[\d+(\s*,\s*\d+)*\]/g, '')
            .replace(/[ \t]+([.,;:!?])/g, '$1');
        return t.trim().replace(/(^|\n)[ \t]*([a-zà-ú])/g, function (_, a, b) { return a + b.toUpperCase(); });
    }

    function markdown(text) {
        return text.split(/\n{2,}/).map(function (block) {
            var lines = block.split('\n').filter(function (l) { return l.trim(); });
            if (!lines.length) return '';
            var inline = function (s) { return esc(s).replace(/\*\*([^*]+)\*\*/g, '<strong>$1</strong>'); };
            if (lines.every(function (l) { return /^\s*[-*•]\s+/.test(l); }))
                return '<ul>' + lines.map(function (l) { return '<li>' + inline(l.replace(/^\s*[-*•]\s+/, '')) + '</li>'; }).join('') + '</ul>';
            if (lines.every(function (l) { return /^\s*\d+[.)]\s+/.test(l); }))
                return '<ol>' + lines.map(function (l) { return '<li>' + inline(l.replace(/^\s*\d+[.)]\s+/, '')) + '</li>'; }).join('') + '</ol>';
            return '<p>' + inline(lines.join(' ')) + '</p>';
        }).join('');
    }

    function esc(s) {
        return String(s == null ? '' : s).replace(/[&<>"']/g, function (c) {
            return { '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c];
        });
    }

    function scroll() { el.msgs.scrollTop = el.msgs.scrollHeight; }

    // Server-Sent Events via fetch (EventSource só faz GET)
    function readSse(resp, onEvent) {
        var reader = resp.body.getReader(), decoder = new TextDecoder(), buf = '';
        function step() {
            return reader.read().then(function (r) {
                if (r.done) return;
                buf += decoder.decode(r.value, { stream: true });
                var cut;
                while ((cut = buf.indexOf('\n\n')) >= 0) {
                    var chunk = buf.slice(0, cut), ev = 'message', data = '';
                    buf = buf.slice(cut + 2);
                    chunk.split('\n').forEach(function (l) {
                        if (l.indexOf('event:') === 0) ev = l.slice(6).trim();
                        else if (l.indexOf('data:') === 0) data += l.slice(5).trim();
                    });
                    var v = null;
                    try { v = data ? JSON.parse(data) : null; } catch (e) { v = data; }
                    onEvent(ev, v);
                }
                return step();
            });
        }
        return step();
    }
})();
