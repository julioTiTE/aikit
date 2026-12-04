# Bibliotecas de terceiros embutidas no AiKit.Studio

O Studio leva estas bibliotecas dentro do pacote (`Assets/lib-*.js`) para funcionar em redes corporativas
e sem internet. Nada é baixado de CDN.

| Arquivo | Biblioteca | Versão | Licença |
|---|---|---|---|
| `lib-three.js` | [three.js](https://threejs.org) (`build/three.module.min.js`) | 0.160.0 | MIT, Copyright 2010-2023 Three.js Authors |
| `lib-gsap.js` | [GSAP](https://gsap.com) + ScrollTrigger (empacotados em um ESM com esbuild) | 3.15.1 | [Licença padrão GSAP](https://gsap.com/standard-license) (uso sem custo, inclusive comercial) |
| `lib-lenis.js` | [Lenis](https://github.com/darkroomengineering/lenis) (empacotado em um ESM com esbuild) | 1.3.30 | MIT, Copyright darkroom.engineering |

## Como atualizar
```bash
npm i gsap lenis three@0.160.0 esbuild
printf 'export { gsap, gsap as default } from "gsap";\nexport { ScrollTrigger } from "gsap/ScrollTrigger";\n' > gsap-entry.js
printf 'export { default } from "lenis";\n' > lenis-entry.js
npx esbuild gsap-entry.js --bundle --format=esm --minify --legal-comments=inline --outfile=Assets/lib-gsap.js
npx esbuild lenis-entry.js --bundle --format=esm --minify --legal-comments=inline --outfile=Assets/lib-lenis.js
cp node_modules/three/build/three.module.min.js Assets/lib-three.js
```
Depois, atualize as versões nesta tabela e no topo do `Assets/studio-fx.js` e do `Assets/studio-3d.js`, e suba a `<Version>` do kit.
