// studio-3d.js — fundo 3D do AiKit Studio (Three.js/WebGL). Só desenha: a rolagem, a câmera em órbita
// e o estado do reator vêm prontos do studio-fx.js, que também decide se o 3D roda ou se entra o modo leve
// (studio-2d.js). Só é usado quando o navegador tem placa de vídeo com aceleração.
//
//   reator central (núcleo de partículas + anéis giroscópicos), sinapses ao fundo e estrelas que esticam
//   com a velocidade da rolagem. Ocioso → respira devagar · processando → acelera e fica violeta · alerta → pulsa.

// Biblioteca embutida no pacote (nada vem de CDN). Versões e licenças: src/AiKit.Studio/THIRD-PARTY-NOTICES.md
import * as THREE from "./lib-three.js";        // three 0.160.0 (MIT)

const COLORS = {
  cyan: new THREE.Color("#3ae6ff"),
  mint: new THREE.Color("#7df5d4"),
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

export function createScene(canvas) {
  const renderer = new THREE.WebGLRenderer({ canvas, antialias: true, powerPreference: "high-performance" });   // lança erro se não houver WebGL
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


  // ─────────────── desenho de um quadro ───────────────
  const colA = new THREE.Color(), colB = new THREE.Color();
  let frames = 0;
  const pixel = new Uint8Array(4);

  function render(s) {
    const dt = s.dt, t = s.t, energy = s.energy, cam = s.cam;
    const th = cam.th + s.mouse.sx * 0.08, el = cam.el - s.mouse.sy * 0.06;
    camera.position.set(Math.sin(th) * Math.cos(el) * cam.r, Math.sin(el) * cam.r, Math.cos(th) * Math.cos(el) * cam.r);
    camera.lookAt(0, 0, 0);
    camera.setViewOffset(W, H, -s.shift, s.lift, W, H);

    colA.setRGB(s.colA[0], s.colA[1], s.colA[2], THREE.SRGBColorSpace);
    colB.setRGB(s.colB[0], s.colB[1], s.colB[2], THREE.SRGBColorSpace);
    coreMat.uniforms.uColorA.value.copy(colA);
    coreMat.uniforms.uColorB.value.copy(colB);
    coreMat.uniforms.uTime.value = t;
    coreMat.uniforms.uEnergy.value = energy;
    coreMat.uniforms.uVel.value = Math.min(s.vel * 0.05, 3);
    glow.material.color.copy(colA);
    glow.scale.setScalar(4.2 + energy * 1.6 + Math.sin(t * 1.3) * 0.15);

    const spin = 1 + energy * 2.5 + Math.min(s.vel * 0.04, 4);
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
      const p = syn[i];
      p.p.addScaledVector(p.v, dt);
      if (Math.abs(p.p.x) > 46) p.v.x *= -1;
      if (Math.abs(p.p.y) > 26) p.v.y *= -1;
      if (p.p.z > -22 || p.p.z < -72) p.v.z *= -1;
      sp[i * 3] = p.p.x; sp[i * 3 + 1] = p.p.y; sp[i * 3 + 2] = p.p.z;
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

    starMat.uniforms.uStretch.value = 0.004 + Math.min(s.vel * 0.0035, 0.32);

    renderer.render(scene, camera);

    // Autoteste: alguns navegadores entregam um WebGL que "funciona" mas não desenha nada.
    // No 12º quadro, o centro do reator tem de estar aceso; se estiver escuro, o studio-fx troca para o modo leve.
    if (++frames === 12 && s.cam.k < 0.2) {
      const gl = renderer.getContext();
      const x = Math.round((W / 2 + s.shift) * px), y = Math.round((H / 2 - s.lift) * px);
      gl.readPixels(x, Math.max(0, gl.drawingBufferHeight - y), 1, 1, gl.RGBA, gl.UNSIGNED_BYTE, pixel);
      if (gl.isContextLost() || pixel[0] + pixel[1] + pixel[2] < 60) api.failed = true;
    }
  }

  let W = 1, H = 1;
  const api = {
    kind: "3d",
    failed: false,
    render,
    resize(w, h) {
      W = w; H = h;
      renderer.setSize(w, h, false);
      camera.aspect = w / h;
      camera.updateProjectionMatrix();
    },
    dispose() {
      scene.traverse((o) => { o.geometry?.dispose(); o.material?.map?.dispose(); o.material?.dispose(); });
      renderer.dispose();
      renderer.forceContextLoss();
    },
  };
  return api;
}
