// studio-2d.js — fundo do AiKit Studio em modo leve (Canvas 2D, sem placa de vídeo).
//
// Desenha o mesmo reator do 3D, projetado "à mão" na CPU: núcleo de partículas que respira, anéis
// giroscópicos com pacotes de dados, sinapses ao fundo e estrelas que esticam com a rolagem. Usa a mesma
// câmera em órbita e as mesmas cores/estados que o studio-fx.js entrega ao 3D, então a experiência é a mesma,
// só mais simples. Feito para rodar liso em máquina sem GPU:
//   • poucas centenas de partículas (o 3D tem 5.200), desenhadas com um "carimbo" pré-renderizado
//   • resolução interna reduzida (o navegador amplia o canvas) e sem desfoque de CSS
//   • três níveis de qualidade; o studio-fx baixa o nível se os quadros por segundo caírem

const LEVELS = [
  { scale: 1.0, core: 900, syn: 64, stars: 260, seg: 72 },
  { scale: 0.75, core: 600, syn: 48, stars: 180, seg: 56 },
  { scale: 0.6, core: 380, syn: 34, stars: 120, seg: 40 },
];
const FOV = (42 * Math.PI) / 180;

// Anéis: mesmos raios, arcos, inclinações e velocidades do 3D
const RING_DEFS = [
  { r: 2.25, arc: Math.PI * 1.65, axis: [1, 0.2, 0], speed: 0.32, tilt: [1.2, 0, 0.3], op: 0.55 },
  { r: 2.75, arc: Math.PI * 1.25, axis: [0, 1, 0.3], speed: -0.22, tilt: [0.3, 0.6, 0], op: 0.42 },
  { r: 3.3, arc: Math.PI * 1.8, axis: [0.4, 0.1, 1], speed: 0.16, tilt: [-0.5, 0.2, 0.9], op: 0.3 },
  { r: 4.0, arc: Math.PI * 0.9, axis: [0.2, 1, -0.4], speed: -0.11, tilt: [0.9, -0.4, 0.2], op: 0.22 },
];

// ─── matrizes 3x3 (linha a linha) ───
const mul = (a, b) => {
  const o = new Array(9);
  for (let i = 0; i < 3; i++)
    for (let j = 0; j < 3; j++) o[i * 3 + j] = a[i * 3] * b[j] + a[i * 3 + 1] * b[3 + j] + a[i * 3 + 2] * b[6 + j];
  return o;
};
const rotX = (a) => { const c = Math.cos(a), s = Math.sin(a); return [1, 0, 0, 0, c, -s, 0, s, c]; };
const rotY = (a) => { const c = Math.cos(a), s = Math.sin(a); return [c, 0, s, 0, 1, 0, -s, 0, c]; };
const rotZ = (a) => { const c = Math.cos(a), s = Math.sin(a); return [c, -s, 0, s, c, 0, 0, 0, 1]; };
const euler = ([x, y, z]) => mul(mul(rotX(x), rotY(y)), rotZ(z));   // mesma ordem XYZ do Three.js
function axisAngle([x, y, z], a) {
  const l = Math.hypot(x, y, z); x /= l; y /= l; z /= l;
  const c = Math.cos(a), s = Math.sin(a), t = 1 - c;
  return [t * x * x + c, t * x * y - s * z, t * x * z + s * y,
    t * x * y + s * z, t * y * y + c, t * y * z - s * x,
    t * x * z - s * y, t * y * z + s * x, t * z * z + c];
}

const rgb = (c, a = 1) => `rgba(${(c[0] * 255) | 0},${(c[1] * 255) | 0},${(c[2] * 255) | 0},${a})`;

export function createScene(canvas, { quality = 0 } = {}) {
  const ctx = canvas.getContext("2d", { alpha: false });
  if (!ctx) throw new Error("Canvas 2D indisponível");

  let level = Math.min(Math.max(quality, 0), LEVELS.length - 1);
  let W = 1, H = 1, k = 1;               // k = pixels do canvas por pixel CSS
  let core, syn, stars;
  const rings = RING_DEFS.map((d) => ({ ...d, tiltM: euler(d.tilt), spin: 0, phase: Math.random() * 6.28 }));
  let rotYAcc = 0;

  // "Carimbos" de brilho: uma bolinha suave por cor, redesenhada quando a cor muda
  const sprite = (size) => { const c = document.createElement("canvas"); c.width = c.height = size; return c; };
  const dotA = sprite(32), dotB = sprite(32);
  let keyA = "", keyB = "";
  function paintDot(cv, col) {
    const g = cv.getContext("2d"), r = cv.width / 2;
    g.clearRect(0, 0, cv.width, cv.height);
    const grd = g.createRadialGradient(r, r, 0, r, r, r);
    grd.addColorStop(0, "rgba(235,252,255,1)");
    grd.addColorStop(0.25, rgb(col, 0.9));
    grd.addColorStop(1, rgb(col, 0));
    g.fillStyle = grd;
    g.fillRect(0, 0, cv.width, cv.height);
  }

  function build() {
    const L = LEVELS[level];
    // núcleo: esfera de Fibonacci (mesma distribuição do 3D, com menos pontos)
    const N = L.core, R = 1.55;
    core = new Float32Array(N * 4);
    for (let i = 0; i < N; i++) {
      const y = 1 - (i / (N - 1)) * 2, r = Math.sqrt(1 - y * y), th = i * Math.PI * (3 - Math.sqrt(5));
      const shell = R * (0.82 + Math.random() * 0.22);
      core.set([Math.cos(th) * r * shell, y * shell, Math.sin(th) * r * shell, Math.random()], i * 4);
    }
    // sinapses: pontos na tela (0..1), com profundidade para a paralaxe
    syn = Array.from({ length: L.syn }, () => ({
      x: Math.random(), y: Math.random(), z: 0.35 + Math.random() * 0.65,
      vx: (Math.random() - 0.5) * 0.01, vy: (Math.random() - 0.5) * 0.008,
    }));
    // estrelas: direções aleatórias longe do reator
    stars = new Float32Array(L.stars * 3);
    for (let i = 0; i < L.stars; i++) {
      const u = Math.random() * 2 - 1, a = Math.random() * Math.PI * 2, d = 45 + Math.random() * 90, q = Math.sqrt(1 - u * u);
      stars.set([q * Math.cos(a) * d, u * d, q * Math.sin(a) * d], i * 3);
    }
  }

  function resize(w, h) {
    W = w; H = h;
    k = LEVELS[level].scale * Math.min(devicePixelRatio || 1, 1);
    canvas.width = Math.max(1, Math.round(w * k));
    canvas.height = Math.max(1, Math.round(h * k));
  }

  build();

  function render(s) {
    const L = LEVELS[level], w = canvas.width, h = canvas.height, dt = s.dt, t = s.t, energy = s.energy;

    // câmera: mesma órbita do 3D (ângulo θ, elevação, raio) com projeção em perspectiva
    const th = s.cam.th + s.mouse.sx * 0.08, el = s.cam.el - s.mouse.sy * 0.06, R = s.cam.r;
    const ct = Math.cos(th), st = Math.sin(th), ce = Math.cos(el), se = Math.sin(el);
    const f = h / 2 / Math.tan(FOV / 2);
    const cx = w / 2 + s.shift * k, cy = h / 2 - s.lift * k;
    const P = { x: 0, y: 0, d: 0 };
    const project = (x, y, z) => {
      const x1 = x * ct - z * st, z1 = x * st + z * ct;
      const y2 = y * ce - z1 * se, z2 = y * se + z1 * ce;
      const d = R - z2;
      if (d < 0.2) return false;
      P.x = cx + (x1 * f) / d; P.y = cy - (y2 * f) / d; P.d = d;
      return true;
    };

    // fundo
    ctx.globalCompositeOperation = "source-over";
    ctx.globalAlpha = 1;
    ctx.fillStyle = "#04080c";
    ctx.fillRect(0, 0, w, h);
    const halo = ctx.createRadialGradient(cx, cy, 0, cx, cy, Math.max(w, h) * 0.65);
    halo.addColorStop(0, rgb(s.colA, 0.10 + energy * 0.06));
    halo.addColorStop(0.45, rgb(s.colB, 0.03));
    halo.addColorStop(1, "rgba(4,8,12,0)");
    ctx.fillStyle = halo;
    ctx.fillRect(0, 0, w, h);

    ctx.globalCompositeOperation = "lighter";

    // estrelas: esticam na direção oposta ao centro conforme a velocidade da rolagem
    const stretch = 0.004 + Math.min(s.vel * 0.0035, 0.32);
    ctx.strokeStyle = "rgba(184,235,255,0.55)";
    ctx.fillStyle = "rgba(184,235,255,0.55)";
    ctx.lineWidth = Math.max(1, k);
    ctx.beginPath();
    for (let i = 0; i < stars.length; i += 3) {
      if (!project(stars[i], stars[i + 1], stars[i + 2])) continue;
      const x0 = P.x, y0 = P.y;
      if (x0 < -20 || y0 < -20 || x0 > w + 20 || y0 > h + 20) continue;
      if (stretch < 0.02) { ctx.rect(x0, y0, 1.3 * k, 1.3 * k); continue; }
      const m = 1 + stretch;
      if (!project(stars[i] * m, stars[i + 1] * m, stars[i + 2] * m)) continue;
      ctx.moveTo(x0, y0); ctx.lineTo(P.x, P.y);
    }
    if (stretch < 0.02) ctx.fill(); else ctx.stroke();

    // sinapses: rede ao fundo que gira mais devagar que a câmera (profundidade)
    const pan = th * 0.25;
    const nodes = syn.map((n) => {
      n.x += n.vx * dt; n.y += n.vy * dt;
      if (n.x < 0 || n.x > 1) n.vx *= -1;
      if (n.y < 0 || n.y > 1) n.vy *= -1;
      let x = (n.x - pan * 0.35 * n.z) % 1; if (x < 0) x += 1;
      return [x * w, n.y * h, n.z];
    });
    const link = Math.max(w, h) * 0.12, link2 = link * link;
    const buckets = [new Path2D(), new Path2D(), new Path2D()];
    for (let i = 0; i < nodes.length; i++)
      for (let j = i + 1; j < nodes.length; j++) {
        const dx = nodes[i][0] - nodes[j][0], dy = nodes[i][1] - nodes[j][1], d2 = dx * dx + dy * dy;
        if (d2 > link2) continue;
        const b = Math.min(2, Math.floor((Math.sqrt(d2) / link) * 3));
        buckets[b].moveTo(nodes[i][0], nodes[i][1]);
        buckets[b].lineTo(nodes[j][0], nodes[j][1]);
      }
    ctx.lineWidth = Math.max(1, k * 0.9);
    [0.32, 0.18, 0.08].forEach((a, b) => { ctx.strokeStyle = rgb(s.colA, a * (0.7 + energy * 0.6)); ctx.stroke(buckets[b]); });
    ctx.fillStyle = rgb(s.colA, 0.55);
    for (const [x, y, z] of nodes) ctx.fillRect(x - z * k, y - z * k, 2 * z * k, 2 * z * k);

    // brilho interno do reator
    if (project(0, 0, 0)) {
      const gr = (((4.2 + energy * 1.6 + Math.sin(t * 1.3) * 0.15) / 2) * f) / P.d;
      const g = ctx.createRadialGradient(P.x, P.y, 0, P.x, P.y, gr);
      g.addColorStop(0, "rgba(160,245,255,0.55)");
      g.addColorStop(0.25, rgb(s.colA, 0.22));
      g.addColorStop(1, rgb(s.colA, 0));
      ctx.fillStyle = g;
      ctx.fillRect(P.x - gr, P.y - gr, gr * 2, gr * 2);
    }

    // anéis giroscópicos + pacotes de dados
    const spin = 1 + energy * 2.5 + Math.min(s.vel * 0.04, 4);
    rotYAcc += dt * 0.05 * spin;
    const ry = rotY(rotYAcc);
    ctx.lineCap = "round";
    rings.forEach((rg, i) => {
      rg.spin += rg.speed * spin * dt;
      const M = mul(ry, mul(rg.tiltM, axisAngle(rg.axis, rg.spin)));
      const col = i % 2 ? s.colB : s.colA, alpha = rg.op * (0.8 + energy * 0.6);
      const path = new Path2D();
      let started = false;
      for (let j = 0; j <= L.seg; j++) {
        const u = (j / L.seg) * rg.arc, lx = Math.cos(u) * rg.r, ly = Math.sin(u) * rg.r;
        if (!project(M[0] * lx + M[1] * ly, M[3] * lx + M[4] * ly, M[6] * lx + M[7] * ly)) { started = false; continue; }
        if (started) path.lineTo(P.x, P.y); else { path.moveTo(P.x, P.y); started = true; }
      }
      ctx.strokeStyle = rgb(col, alpha * 0.25); ctx.lineWidth = 4 * k; ctx.stroke(path);   // halo
      ctx.strokeStyle = rgb(col, alpha); ctx.lineWidth = 1.2 * k; ctx.stroke(path);         // fio
      const T = mul(ry, rg.tiltM);
      const a = rg.phase + t * (0.6 + i * 0.25) * Math.sign(rg.speed) * spin * 0.5;
      const px = Math.cos(a) * rg.r, py = Math.sin(a) * rg.r;
      if (project(T[0] * px + T[1] * py, T[3] * px + T[4] * py, T[6] * px + T[7] * py)) {
        const sz = Math.max(2.5 * k, (0.11 * f) / P.d);   // pacote pequeno, como a esfera de 0,035 do 3D (com brilho)
        ctx.globalAlpha = 0.9;
        ctx.drawImage(dotA, P.x - sz, P.y - sz, sz * 2, sz * 2);
        ctx.globalAlpha = 1;
      }
    });

    // núcleo de partículas: respira, ondula e gira (mesmas fórmulas do shader do 3D)
    const kA = s.colA.map((v) => Math.round(v * 40)).join(), kB = s.colB.map((v) => Math.round(v * 40)).join();
    if (kA !== keyA) { paintDot(dotA, s.colA); keyA = kA; }
    if (kB !== keyB) { paintDot(dotB, s.colB); keyB = kB; }
    const breathe = 0.045 * Math.sin(t * (1.1 + energy * 2.4));
    const amp = 0.09 + 0.22 * energy, uVel = Math.min(s.vel * 0.05, 3);
    const cr = Math.cos(rotYAcc), sr = Math.sin(rotYAcc);
    const glowK = 0.5 + 0.5 * energy, sizeK = (1 + energy * 0.7) * 2.2;
    for (let i = 0; i < core.length; i += 4) {
      let x = core[i], y = core[i + 1], z = core[i + 2];
      const seed = core[i + 3];
      const n = Math.sin(x * 2.1 + t * 0.9 + seed * 6.2831) * Math.sin(y * 2.3 - t * 0.7) * Math.sin(z * 1.9 + t * 0.8);
      const m = 1 + breathe + n * amp;
      x *= m; y *= m; z *= m;
      const ang = uVel * 0.5 * (seed - 0.5) + t * (0.04 + 0.3 * energy) * (seed - 0.3);
      const c = Math.cos(ang), sn = Math.sin(ang);
      const xr = c * x - sn * z, zr = sn * x + c * z;
      const xw = xr * cr + zr * sr, zw = -xr * sr + zr * cr;   // giro lento do reator inteiro
      if (!project(xw, y, zw)) continue;
      const sz = Math.min((1.1 + seed * 2.3) * (10 / P.d) * sizeK, 26) * k;
      ctx.globalAlpha = Math.min(1, (0.35 + 0.65 * (n * 0.5 + 0.5)) * glowK * 0.9);
      ctx.drawImage(seed < 0.55 ? dotA : dotB, P.x - sz / 2, P.y - sz / 2, sz, sz);
    }
    ctx.globalAlpha = 1;
    ctx.globalCompositeOperation = "source-over";
  }

  return {
    kind: "2d",
    failed: false,
    render,
    resize,
    // Baixa um nível de qualidade (o studio-fx chama se os quadros por segundo caírem). false = já está no mínimo.
    degrade() {
      if (level >= LEVELS.length - 1) return false;
      level++;
      build();
      resize(W, H);
      return true;
    },
    dispose() { canvas.width = canvas.height = 1; },
  };
}
