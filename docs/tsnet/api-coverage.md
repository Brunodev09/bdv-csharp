# tsnet API coverage: what the TypeScript games call vs. what BdvEngine implements

Generated 2026-10-05 by `node tools/tsnet-survey/survey.mjs` (TypeScript 5.9.3 compiler API + type checker; the C# side is a token-level index of `src/BdvEngine/**/*.cs`, no build). Machine-readable data: [api-usage.json](api-usage.json).

## Scope

| game | TS files | lines | game / dev / viewer lines | type errors | untyped (`any`) property accesses |
|---|---:|---:|---|---:|---:|
| netherreign | 365 | 101801 | 91895 / 696 / 9210 | 20 | 1284 |
| nova-roma | 314 | 95017 | 87257 / 0 / 7760 | 6 | 346 |
| darker-below | 270 | 82998 | 77333 / 0 / 5665 | 3 | 484 |
| delvehold | 286 | 71736 | 66503 / 298 / 4935 | 8 | 328 |

Every property access, call, `new`, identifier, qualified type name and object-literal key in `src/**/*.ts` is resolved to its declaring symbol; uses declared in `@types/three` (three core / `examples/jsm`), `lib.dom.d.ts`, `vite` or npm packages are counted. ES built-ins (`Math`, `Array`, `Map`, typed arrays…) are counted separately as language-core work. **Role**: `viewer` = `src/viewer/**`, `dev` = `src/ui/dev/**`, `debug.ts`, `devscene.ts`; everything else is `game`. **Weight**: heavy ≥ 20 uses, moderate 5–19, rare ≤ 4.

**Keys.** `Owner.member` is the declaring type: three classes as in three (`Object3D.position`), lib.dom mixins folded into their host (`CanvasRect.fillRect` → `CanvasRenderingContext2D.fillRect`, `ElementCSSInlineStyle.style` → `HTMLElement.style`), members re-declared on many element types folded into the top declarer (`addEventListener` → `EventTarget`). `(global).x` is a bare global (`document`, `requestAnimationFrame`). `X.constructor` is `new X(…)`. `kind=option` is a key of an object literal typed by the API (`new MeshStandardMaterial({ roughness })` → `MeshStandardMaterialParameters.roughness`). `kind=override` is a method of a game class that overrides a member of an API base class (`class Foo extends Pass { render() }`).

**Engine status.** *present*: a public C# member of that name exists on the mapped type (or its C# base chain / extension methods) and every arity the games use fits an overload. *present-but-incompatible*: the name exists, but an arity is not accepted, the TS code assigns a read-only member, the member is not public, it is a method in one language and a property in the other, or a TS subclass overrides a non-virtual member. *missing*: no such member/type in the area's folders (three → `Three/`, DOM/CSS → `Dom/` (+`Three/`, `Graphics/Canvas/`), Canvas2D → `Graphics/Canvas/`, WebAudio → `WebAudio/`). TS→C# type mapping: `CanvasRenderingContext2D` → `Canvas2D`; `(global)` → `DOM`, `THREE`, `Window`; `XxxParameters` → `Xxx`. Semantics are only checked where visible from the source: empty C# bodies, `NotImplemented/NotSupported` throws, constant-returning getters, and doc comments that say "ignored", "approximate", "stub" etc. — listed in the notes.

## Headlines

- 1363 distinct engine-relevant API members, 90886 uses. **91.0% of members and 98.0% of uses resolve to a same-named C# member with a compatible arity** (99.5% of game-code uses).
- 118 members missing, 5 present-but-incompatible. Per area (uses): three core 99.8%, three addons 90.5%, DOM 98.0%, CSS 99.7%, Canvas2D 99.6%, WebAudio 100.0%, browser globals 61.5%.
- 13 type/ctor entries need a tsnet type-name map (see *Type renames*); 19 present members carry a visible semantic caveat (no-op body, constant result, "accepted and ignored" doc).
- ES built-ins (language core, not counted): 280 members, 92102 uses. Untyped (`any`) property accesses the checker cannot attribute: 1284 / 346 / 484 / 328.

**Caveats.** The C# side is a token-level index (no Roslyn, no build): arity is compared by count, not by parameter types; a member is found on the mapped C# type, its C# base chain or a C# extension method, or (only when the TS type itself has a C# counterpart or the receiver does) on a TS ancestor's C# type. Semantics are only flagged where the source shows them. CSS support is "the name appears in `Dom/Css`". The engine tree was being edited by other sessions while this ran; numbers are a snapshot.

## Coverage summary

Distinct = API members; uses = syntactic occurrences across the four games. "uses, game-only" counts only occurrences in game code (excluding `src/viewer/**` and dev code).

| area | distinct | present | incompat. | missing | **coverage (distinct)** | uses | **coverage (uses)** | coverage (uses, game-only) | present-or-incompat. (uses) |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| three core | 804 | 760 | 1 | 43 | **94.5%** | 71082 | **99.8%** | 99.8% | 99.8% |
| three addons (examples/jsm) | 57 | 48 | 0 | 9 | **84.2%** | 402 | **90.5%** | 96.6% | 90.5% |
| DOM (+ events) | 198 | 171 | 1 | 26 | **86.4%** | 6538 | **98.0%** | 98.0% | 98.0% |
| CSS (CSSStyleDeclaration & co.) | 42 | 41 | 0 | 1 | **97.6%** | 661 | **99.7%** | 99.6% | 99.7% |
| Canvas2D | 76 | 74 | 0 | 2 | **97.4%** | 6220 | **99.6%** | 99.7% | 99.6% |
| WebAudio | 98 | 98 | 0 | 0 | **100.0%** | 2063 | **100.0%** | 100.0% | 100.0% |
| browser globals | 88 | 48 | 3 | 37 | **54.5%** | 3920 | **61.5%** | 91.6% | 61.8% |
| **all engine areas** | 1363 | 1240 | 5 | 118 | **91.0%** | 90886 | **98.0%** | 99.5% | 98.0% |

Coverage by kind (all areas):

| kind | distinct | present | incompat. | missing | coverage (uses) |
|---|---:|---:|---:|---:|---:|
| property | 505 | 473 | 0 | 32 | 99.7% |
| type | 170 | 148 | 2 | 20 | 99.4% |
| ctor | 109 | 95 | 2 | 12 | 99.3% |
| method | 429 | 393 | 0 | 36 | 95.4% |
| global | 12 | 11 | 0 | 1 | 99.9% |
| option | 86 | 71 | 0 | 15 | 95.1% |
| index | 4 | 4 | 0 | 0 | 100.0% |
| const | 32 | 32 | 0 | 0 | 100.0% |
| global-fn | 10 | 8 | 0 | 2 | 92.3% |
| function | 3 | 3 | 0 | 0 | 100.0% |
| ctor-value | 1 | 0 | 1 | 0 | 0.0% |
| subclass | 1 | 1 | 0 | 0 | 100.0% |
| override | 1 | 1 | 0 | 0 | 100.0% |

CSS properties (from `.css` files, inline `<style>`, CSS text in string/template literals and `el.style.x`): 127 distinct, 119 known to the engine's style system (93.7% distinct, 99.8% of 13844 uses). CSS features: 37/38 found in the engine's CSS code.

## Gaps grouped by feature

| feature | game uses | all uses | entries | games | examples |
|---|---:|---:|---:|---|---|
| Web Animations API | 94 | 94 | 10 | darker-below | `Element.animate`, `EffectTiming.duration`, `EffectTiming.easing`, `Keyframe.offset` |
| IndexedDB (saves) | 47 | 47 | 16 | netherreign, nova-roma | `IDBRequest.result`, `IDBDatabase.transaction`, `IDBTransaction.objectStore`, `IDBRequest.onsuccess` |
| URLSearchParams / URL | 42 | 1399 | 7 | netherreign, nova-roma, darker-below, delvehold | `URLSearchParams.get`, `URLSearchParams`, `URLSearchParams.constructor`, `URL.constructor` |
| three shader internals (UniformsLib, ShaderChunk) | 40 | 40 | 6 | nova-roma, darker-below, delvehold | `UniformsLib.fog`, `UniformsLib`, `ShaderChunk`, `ShaderChunk.map_fragment` |
| WebGLRenderer options & GL access | 30 | 35 | 6 | netherreign, nova-roma, darker-below, delvehold | `WebGLRendererParameters.preserveDrawingBuffer`, `WebGLRendererParameters.powerPreference`, `WebGLRenderingContext.readPixels`, `WebGLRenderingContext.RGBA` |
| PMREMGenerator / RoomEnvironment (env maps) | 27 | 42 | 6 | netherreign, nova-roma, darker-below | `PMREMGenerator.constructor`, `PMREMGenerator`, `PMREMGenerator.fromScene`, `RoomEnvironment.constructor` |
| BatchedMesh | 18 | 18 | 15 | netherreign | `BatchedMesh`, `BatchedMesh.setGeometryIdAt`, `BatchedMesh.instanceCount`, `BatchedMesh.constructor` |
| Canvas2D (Path2D, willReadFrequently, ImageBitmap) | 15 | 24 | 2 | netherreign, nova-roma, darker-below, delvehold | `CanvasRenderingContext2DSettings.willReadFrequently`, `ImageBitmap` |
| Render targets / data textures | 10 | 14 | 10 | netherreign, nova-roma | `DataArrayTexture`, `Texture.addUpdateRange`, `DataArrayTexture.constructor`, `DataArrayTexture.magFilter` |
| ResizeObserver | 6 | 6 | 4 | netherreign | `ResizeObserver`, `ResizeObserver.disconnect`, `ResizeObserver.constructor`, `ResizeObserver.observe` |
| SVG element types | 5 | 5 | 4 | darker-below | `SVGCircleElement`, `SVGGElement`, `SVGRectElement`, `SVGPathElement` |
| atob / btoa | 4 | 19 | 2 | netherreign, nova-roma, darker-below, delvehold | `(global).atob`, `(global).btoa` |
| Web Worker (module URL) | 4 | 4 | 2 | netherreign, delvehold | `Worker.constructor`, `WorkerOptions.type` |
| Pointer lock | 3 | 3 | 2 | darker-below | `Document.pointerLockElement`, `Document.exitPointerLock` |
| Streams / Response / TextEncoder (viewer export) | 0 | 37 | 10 | netherreign, nova-roma, darker-below | `ReadableStream.pipeThrough`, `Blob.stream`, `CompressionStream.constructor`, `CompressionStream` |
| GLTFExporter (viewer export) | 0 | 24 | 7 | netherreign, nova-roma, darker-below | `GLTFExporter.constructor`, `GLTFExporter`, `GLTFExporter.parseAsync`, `GLTFExporterOptions.binary` |
| other | 17 | 34 | 14 | netherreign, nova-roma, darker-below, delvehold | `(global).AudioContext`, `MeshBasicMaterial.isMeshBasicMaterial`, `HTMLTemplateElement.content`, `CSSStyleDeclaration.strokeDashoffset` |

## Top 50 missing or incompatible members (by uses)

Ranked by uses in **game code** (what a compiled game needs to run), then by total. "game uses" excludes `src/viewer/**` and dev code; the per-game split is netherreign / nova-roma / darker-below / delvehold over all code. A bare type is omitted when its constructor or members are already listed.

| # | member | area | kind | game uses | all uses (N/NR/DB/DH) | status | why | suggested fix | example |
|---:|---|---|---|---:|---|---|---|---|---|
| 1 | `URLSearchParams.get` | globals | method | 24 | 1321 (409 / 407 / 275 / 230) | missing | no C# type URLSearchParams | add URLSearchParams (parse location.search / command-line args) | netherreign/src/main.ts:55 |
| 2 | `Element.animate` | dom | method | 22 | 22 (0 / 0 / 22 / 0) | missing | BdvEngine.Dom.Element has no member 'animate' | add Web Animations (Element.animate → Animation with cancel/finished/onfinish) on top of the CSS animation engine | darker-below/src/ui/hud/vitals.ts:69 |
| 3 | `EffectTiming.duration` | dom | option | 22 | 22 (0 / 0 / 22 / 0) | missing | no C# type EffectTiming | add Web Animations (Element.animate → Animation with cancel/finished/onfinish) on top of the CSS animation engine | darker-below/src/ui/hud/vitals.ts:69 |
| 4 | `EffectTiming.easing` | dom | option | 16 | 16 (0 / 0 / 16 / 0) | missing | no C# type EffectTiming | add Web Animations (Element.animate → Animation with cancel/finished/onfinish) on top of the CSS animation engine | darker-below/src/ui/hud/vitals.ts:69 |
| 5 | `CanvasRenderingContext2DSettings.willReadFrequently` | canvas2d | option | 15 | 21 (6 / 9 / 4 / 2) | missing | no C# type CanvasRenderingContext2DSettings | add CanvasRenderingContext2DSettings (canvas types live in Graphics/Canvas) | netherreign/src/vfx/atlas.ts:705 |
| 6 | `UniformsLib.fog` | three-core | property | 15 | 15 (0 / 1 / 14 / 0) | missing | no C# type UniformsLib | add type UniformsLib | nova-roma/src/vfx/shared.ts:30 |
| 7 | `WebGLRendererParameters.preserveDrawingBuffer` | three-core | option | 12 | 16 (6 / 3 / 3 / 4) | missing | WebGLRenderer takes an options object but never reads 'preserveDrawingBuffer' (silently ignored) | read 'preserveDrawingBuffer' in the C# options parser, or document it as a no-op | netherreign/src/gfx/render.ts:66 |
| 8 | `WebGLRendererParameters.powerPreference` | three-core | option | 10 | 11 (4 / 2 / 2 / 3) | missing | WebGLRenderer takes an options object but never reads 'powerPreference' (silently ignored) | read 'powerPreference' in the C# options parser, or document it as a no-op | netherreign/src/gfx/render.ts:66 |
| 9 | `Keyframe.offset` | dom | option | 10 | 10 (0 / 0 / 10 / 0) | missing | BdvEngine.Dom.Css.Keyframe has no member 'offset' | add Web Animations (Element.animate → Animation with cancel/finished/onfinish) on top of the CSS animation engine | darker-below/src/ui/hud/vitals.ts:77 |
| 10 | `URLSearchParams.constructor` | globals | ctor | 7 | 16 (2 / 5 / 4 / 5) | missing | no C# type URLSearchParams | add URLSearchParams (parse location.search / command-line args) | netherreign/src/main.ts:54 |
| 11 | `Animation.cancel` | dom | method | 7 | 7 (0 / 0 / 7 / 0) | missing | no C# type Animation (nor on EventTarget) | add Web Animations (Element.animate → Animation with cancel/finished/onfinish) on top of the CSS animation engine | darker-below/src/ui/hud/center.ts:87 |
| 12 | `EffectTiming.fill` | dom | option | 7 | 7 (0 / 0 / 7 / 0) | missing | no C# type EffectTiming | add Web Animations (Element.animate → Animation with cancel/finished/onfinish) on top of the CSS animation engine | darker-below/src/ui/hud/center.ts:97 |
| 13 | `IDBRequest.result` | globals | property | 6 | 6 (3 / 3 / 0 / 0) | missing | no C# type IDBRequest (nor on EventTarget) | add an IndexedDB shim over Storage (one object store, put/get/delete, async callbacks) | netherreign/src/game/save.ts:19 |
| 14 | `PMREMGenerator.constructor` | three-core | ctor | 5 | 8 (1 / 4 / 3 / 0) | missing | no C# type PMREMGenerator | add type PMREMGenerator | netherreign/src/ui/menus/overlord.ts:41 |
| 15 | `PMREMGenerator.fromScene` | three-core | method | 5 | 8 (1 / 4 / 3 / 0) | missing | no C# type PMREMGenerator | add type PMREMGenerator | netherreign/src/ui/menus/overlord.ts:42 |
| 16 | `IDBDatabase.transaction` | globals | method | 5 | 5 (2 / 3 / 0 / 0) | missing | no C# type IDBDatabase (nor on EventTarget) | add an IndexedDB shim over Storage (one object store, put/get/delete, async callbacks) | netherreign/src/game/save.ts:28 |
| 17 | `IDBTransaction.objectStore` | globals | method | 5 | 5 (2 / 3 / 0 / 0) | missing | no C# type IDBTransaction (nor on EventTarget) | add an IndexedDB shim over Storage (one object store, put/get/delete, async callbacks) | netherreign/src/game/save.ts:28 |
| 18 | `RoomEnvironment.constructor` | three-addons | ctor | 4 | 7 (0 / 4 / 3 / 0) | missing | no C# type RoomEnvironment | port RoomEnvironment from three/examples/jsm (or map to an existing engine feature) | nova-roma/src/models/items/icons.ts:74 |
| 19 | `(global).AudioContext` | globals | ctor-value | 4 | 4 (1 / 1 / 1 / 1) | incompat. | constructor read as a value (window.AudioContext); C# types are not first-class: tsnet must lower `new AC()` to `new AudioContext()` or pass | tsnet: lower `const AC = window.AudioContext ?? …; new AC()` to `new AudioContext()` | netherreign/src/audio/index.ts:146 |
| 20 | `PMREMGenerator.dispose` | three-core | method | 4 | 4 (1 / 1 / 2 / 0) | missing | no C# type PMREMGenerator | add type PMREMGenerator | netherreign/src/ui/menus/overlord.ts:43 |
| 21 | `IDBRequest.onsuccess` | globals | property | 4 | 4 (2 / 2 / 0 / 0) | missing | no C# type IDBRequest (nor on EventTarget) | add an IndexedDB shim over Storage (one object store, put/get/delete, async callbacks) | netherreign/src/game/save.ts:20 |
| 22 | `IDBRequest.onerror` | globals | property | 4 | 4 (2 / 2 / 0 / 0) | missing | no C# type IDBRequest (nor on EventTarget) | add an IndexedDB shim over Storage (one object store, put/get/delete, async callbacks) | netherreign/src/game/save.ts:21 |
| 23 | `MeshBasicMaterial.isMeshBasicMaterial` | three-core | property | 3 | 6 (3 / 1 / 2 / 0) | missing | BdvEngine.Three.MeshBasicMaterial has no member 'isMeshBasicMaterial' | add isMeshBasicMaterial to BdvEngine.Three.MeshBasicMaterial | netherreign/src/models/landmarks/view.ts:98 |
| 24 | `HTMLTemplateElement.content` | dom | property | 3 | 3 (1 / 1 / 1 / 0) | missing | no C# type HTMLTemplateElement (nor on HTMLElement, Element, Node) | add type HTMLTemplateElement | netherreign/src/ui/dom.ts:21 |
| 25 | `IDBTransaction.oncomplete` | globals | property | 3 | 3 (1 / 2 / 0 / 0) | missing | no C# type IDBTransaction (nor on EventTarget) | add an IndexedDB shim over Storage (one object store, put/get/delete, async callbacks) | netherreign/src/game/save.ts:28 |
| 26 | `IDBTransaction.onerror` | globals | property | 3 | 3 (1 / 2 / 0 / 0) | missing | no C# type IDBTransaction (nor on EventTarget) | add an IndexedDB shim over Storage (one object store, put/get/delete, async callbacks) | netherreign/src/game/save.ts:28 |
| 27 | `Animation.onfinish` | dom | property | 3 | 3 (0 / 0 / 3 / 0) | missing | no C# type Animation (nor on EventTarget) | add Web Animations (Element.animate → Animation with cancel/finished/onfinish) on top of the CSS animation engine | darker-below/src/ui/hud/center.ts:135 |
| 28 | `(global).atob` | globals | global-fn | 2 | 10 (3 / 3 / 3 / 1) | missing | BdvEngine.Dom.DOM has no member 'atob' | add atob to BdvEngine.Dom.DOM | nova-roma/src/game/game.ts:478 |
| 29 | `(global).btoa` | globals | global-fn | 2 | 9 (2 / 2 / 3 / 2) | missing | BdvEngine.Dom.DOM has no member 'btoa' | add btoa to BdvEngine.Dom.DOM | nova-roma/src/game/game.ts:525 |
| 30 | `Worker.constructor` | globals | ctor | 2 | 2 (1 / 0 / 0 / 1) | incompat. | C# name differs: Worker → JsWorker; C# JsWorker(Action<JsWorkerScope> main, name): the worker body is a C# delegate, not a module URL; tsnet | tsnet: compile the worker module to a C# entry and emit `new JsWorker(Entry)` | netherreign/src/audio/bank.ts:67 |
| 31 | `URL.constructor` | globals | ctor | 2 | 2 (1 / 0 / 0 / 1) | missing | no C# type URL | add type URL | netherreign/src/audio/bank.ts:67 |
| 32 | `WorkerOptions.type` | globals | option | 2 | 2 (1 / 0 / 0 / 1) | missing | no C# type WorkerOptions | accept WorkerOptions as an options object/class | netherreign/src/audio/bank.ts:67 |
| 33 | `ResizeObserver.disconnect` | globals | method | 2 | 2 (2 / 0 / 0 / 0) | missing | no C# type ResizeObserver | add type ResizeObserver | netherreign/src/ui/menus/overlord.ts:75 |
| 34 | `BatchedMesh.setGeometryIdAt` | three-core | method | 2 | 2 (2 / 0 / 0 / 0) | missing | no C# type BatchedMesh (nor on Mesh, Object3D, EventDispatcher) | add type BatchedMesh | netherreign/src/models/nature/layer.ts:213 |
| 35 | `BatchedMesh.instanceCount` | three-core | property | 2 | 2 (2 / 0 / 0 / 0) | missing | no C# type BatchedMesh (nor on Mesh, Object3D, EventDispatcher) | add type BatchedMesh | netherreign/src/models/nature/layer.ts:223 |
| 36 | `Texture.addUpdateRange` | three-core | method | 2 | 2 (1 / 1 / 0 / 0) | missing | BdvEngine.Three.Texture has no member 'addUpdateRange' | add addUpdateRange to BdvEngine.Three.Texture | netherreign/src/models/nature/layer.ts:310 |
| 37 | `IDBFactory.open` | globals | method | 2 | 2 (1 / 1 / 0 / 0) | missing | no C# type IDBFactory | add an IndexedDB shim over Storage (one object store, put/get/delete, async callbacks) | netherreign/src/game/save.ts:18 |
| 38 | `(global).indexedDB` | globals | global | 2 | 2 (1 / 1 / 0 / 0) | missing | BdvEngine.Dom.DOM has no member 'indexedDB' | add an IndexedDB shim over Storage (one object store, put/get/delete, async callbacks) | netherreign/src/game/save.ts:18 |
| 39 | `IDBOpenDBRequest.onupgradeneeded` | globals | property | 2 | 2 (1 / 1 / 0 / 0) | missing | no C# type IDBOpenDBRequest (nor on EventTarget) | add an IndexedDB shim over Storage (one object store, put/get/delete, async callbacks) | netherreign/src/game/save.ts:19 |
| 40 | `IDBDatabase.createObjectStore` | globals | method | 2 | 2 (1 / 1 / 0 / 0) | missing | no C# type IDBDatabase (nor on EventTarget) | add an IndexedDB shim over Storage (one object store, put/get/delete, async callbacks) | netherreign/src/game/save.ts:19 |
| 41 | `IDBObjectStore.put` | globals | method | 2 | 2 (1 / 1 / 0 / 0) | missing | no C# type IDBObjectStore | add an IndexedDB shim over Storage (one object store, put/get/delete, async callbacks) | netherreign/src/game/save.ts:28 |
| 42 | `IDBTransaction.error` | globals | property | 2 | 2 (1 / 1 / 0 / 0) | missing | no C# type IDBTransaction (nor on EventTarget) | add an IndexedDB shim over Storage (one object store, put/get/delete, async callbacks) | netherreign/src/game/save.ts:28 |
| 43 | `IDBObjectStore.get` | globals | method | 2 | 2 (1 / 1 / 0 / 0) | missing | no C# type IDBObjectStore | add an IndexedDB shim over Storage (one object store, put/get/delete, async callbacks) | netherreign/src/game/save.ts:33 |
| 44 | `ShaderChunk.map_fragment` | three-core | property | 2 | 2 (0 / 1 / 1 / 0) | missing | BdvEngine.Three.Renderers.ShaderChunkSource has no member 'map_fragment' | add map_fragment to BdvEngine.Three.Renderers.ShaderChunkSource | nova-roma/src/gfx/materials.ts:334 |
| 45 | `ShaderChunk.roughnessmap_fragment` | three-core | property | 2 | 2 (0 / 1 / 1 / 0) | missing | BdvEngine.Three.Renderers.ShaderChunkSource has no member 'roughnessmap_fragment' | add roughnessmap_fragment to BdvEngine.Three.Renderers.ShaderChunkSource | nova-roma/src/gfx/materials.ts:335 |
| 46 | `ShaderChunk.normal_fragment_maps` | three-core | property | 2 | 2 (0 / 1 / 1 / 0) | missing | BdvEngine.Three.Renderers.ShaderChunkSource has no member 'normal_fragment_maps' | add normal_fragment_maps to BdvEngine.Three.Renderers.ShaderChunkSource | nova-roma/src/gfx/materials.ts:336 |
| 47 | `WebGLRenderingContext.readPixels` | dom | method | 2 | 2 (0 / 2 / 0 / 0) | missing | no C# type WebGLRenderingContext | add type WebGLRenderingContext | nova-roma/src/models/items/icons.ts:202 |
| 48 | `WebGLRenderingContext.RGBA` | dom | property | 2 | 2 (0 / 2 / 0 / 0) | missing | no C# type WebGLRenderingContext | add type WebGLRenderingContext | nova-roma/src/models/items/icons.ts:202 |
| 49 | `WebGLRenderingContext.UNSIGNED_BYTE` | dom | property | 2 | 2 (0 / 2 / 0 / 0) | missing | no C# type WebGLRenderingContext | add type WebGLRenderingContext | nova-roma/src/models/items/icons.ts:202 |
| 50 | `WebGLRenderer.forceContextLoss` | three-core | method | 2 | 2 (0 / 1 / 1 / 0) | missing | BdvEngine.Three.WebGLRenderer has no member 'forceContextLoss' | add forceContextLoss to BdvEngine.Three.WebGLRenderer | nova-roma/src/models/items/icons.ts:388 |

Gaps used **only** by viewer/dev code: 24 members, 100 uses. Top 15: `URLSearchParams.has` 36 · `GLTFExporter.constructor` 4 · `GLTFExporter.parseAsync` 4 · `GLTFExporterOptions.binary` 4 · `GLTFExporterOptions.onlyVisible` 4 · `ReadableStream.pipeThrough` 4 · `Blob.stream` 4 · `CompressionStream.constructor` 4 · `Response.arrayBuffer` 4 · `Response.constructor` 4 · `TextEncoder.encode` 3 · `TextEncoder.constructor` 3 · `ImageBitmap` 3 · `GLTFExporterOptions.animations` 3 · `MouseEventInit.clientX` 3

## Missing types

Types with no C# counterpart in the area (all their members count as missing above).

| type | area | uses (all members + refs) | entries | used by game code | example |
|---|---|---:|---:|---|---|
| `URLSearchParams` | globals | 1395 | 5 | yes | netherreign/src/main.ts:55 |
| `EffectTiming` | dom | 45 | 3 | yes | darker-below/src/ui/hud/vitals.ts:69 |
| `UniformsLib` | three-core | 30 | 2 | yes | nova-roma/src/vfx/shared.ts:30 |
| `PMREMGenerator` | three-core | 28 | 4 | yes | netherreign/src/ui/menus/overlord.ts:41 |
| `CanvasRenderingContext2DSettings` | canvas2d | 21 | 1 | yes | netherreign/src/vfx/atlas.ts:705 |
| `BatchedMesh` | three-core | 18 | 15 | yes | netherreign/src/models/nature/layer.ts:43 |
| `RoomEnvironment` | three-addons | 14 | 2 | yes | nova-roma/src/models/items/icons.ts:74 |
| `Animation` | dom | 14 | 3 | yes | darker-below/src/ui/hud/center.ts:87 |
| `IDBRequest` | globals | 14 | 3 | yes | netherreign/src/game/save.ts:19 |
| `IDBTransaction` | globals | 13 | 4 | yes | netherreign/src/game/save.ts:28 |
| `GLTFExporter` | three-addons | 12 | 3 | no | netherreign/src/viewer/port/pipeline.ts:288 |
| `GLTFExporterOptions` | three-addons | 12 | 4 | no | netherreign/src/viewer/port/pipeline.ts:346 |
| `Response` | globals | 12 | 3 | no | netherreign/src/viewer/views/port_nature.ts:57 |
| `IDBDatabase` | globals | 9 | 3 | yes | netherreign/src/game/save.ts:28 |
| `TextEncoder` | globals | 9 | 3 | no | netherreign/src/viewer/port/pipeline.ts:93 |
| `CompressionStream` | dom | 8 | 2 | no | netherreign/src/viewer/views/port_nature.ts:56 |
| `DataArrayTexture` | three-core | 7 | 5 | yes | netherreign/src/world/view/textures.ts:17 |
| `MouseEventInit` | dom | 6 | 2 | no | netherreign/src/viewer/views/ui.ts:129 |
| `ResizeObserver` | globals | 6 | 4 | yes | netherreign/src/ui/menus/overlord.ts:24 |
| `WebGLRenderingContext` | dom | 6 | 3 | yes | nova-roma/src/models/items/icons.ts:202 |
| `IDBObjectStore` | globals | 5 | 3 | yes | netherreign/src/game/save.ts:28 |
| `ReadableStream` | dom | 4 | 1 | no | netherreign/src/viewer/views/port_nature.ts:56 |
| `URL` | globals | 4 | 2 | yes | netherreign/src/audio/bank.ts:67 |
| `DataTextureImageData` | three-core | 4 | 3 | no | netherreign/src/viewer/views/port_nature.ts:145 |
| `HTMLTemplateElement` | dom | 3 | 1 | yes | netherreign/src/ui/dom.ts:21 |
| `ImageBitmap` | canvas2d | 3 | 1 | no | netherreign/src/viewer/port/pipeline.ts:127 |
| `WorkerOptions` | globals | 2 | 1 | yes | netherreign/src/audio/bank.ts:67 |
| `IDBFactory` | globals | 2 | 1 | yes | netherreign/src/game/save.ts:18 |
| `IDBOpenDBRequest` | globals | 2 | 1 | yes | netherreign/src/game/save.ts:19 |
| `SVGCircleElement` | dom | 2 | 1 | yes | darker-below/src/ui/hud/center.ts:12 |
| `EventListenerOptions` | dom | 2 | 1 | yes | darker-below/src/game/game.ts:45 |
| `AxesHelper` | three-core | 2 | 2 | no | darker-below/src/viewer/views/weapons.ts:159 |
| `SVGGElement` | dom | 1 | 1 | yes | darker-below/src/ui/hud/center.ts:11 |
| `SVGRectElement` | dom | 1 | 1 | yes | darker-below/src/ui/hud/center.ts:173 |
| `SVGPathElement` | dom | 1 | 1 | yes | darker-below/src/ui/hud/center.ts:248 |

## three core

804 distinct members, 71082 uses. Present 760 (99.8% of uses), incompatible 1 (0.0%), missing 43 (0.2%).

### Gaps (44)

| member | kind | uses (N/NR/DB/DH) | weight | role | status | notes | example |
|---|---|---|---|---|---|---|---|
| `WebGLRendererParameters.preserveDrawingBuffer` | option | 16 (6 / 3 / 3 / 4) | moderate | game | missing | WebGLRenderer takes an options object but never reads 'preserveDrawingBuffer' (silently ignored) | netherreign/src/gfx/render.ts:66 |
| `UniformsLib.fog` | property | 15 (0 / 1 / 14 / 0) | moderate | game | missing | no C# type UniformsLib | nova-roma/src/vfx/shared.ts:30 |
| `UniformsLib` | type | 15 (0 / 1 / 14 / 0) | moderate | game | missing |  | nova-roma/src/vfx/shared.ts:30 |
| `WebGLRendererParameters.powerPreference` | option | 11 (4 / 2 / 2 / 3) | moderate | game | missing | WebGLRenderer takes an options object but never reads 'powerPreference' (silently ignored) | netherreign/src/gfx/render.ts:66 |
| `PMREMGenerator.constructor` | ctor | 8 (1 / 4 / 3 / 0) | moderate | game | missing | no C# type PMREMGenerator | netherreign/src/ui/menus/overlord.ts:41 |
| `PMREMGenerator` | type | 8 (1 / 4 / 3 / 0) | moderate | game | missing |  | netherreign/src/ui/menus/overlord.ts:41 |
| `PMREMGenerator.fromScene` | method | 8 (1 / 4 / 3 / 0) | moderate | game | missing | no C# type PMREMGenerator | netherreign/src/ui/menus/overlord.ts:42 |
| `MeshBasicMaterial.isMeshBasicMaterial` | property | 6 (3 / 1 / 2 / 0) | moderate | game | missing | BdvEngine.Three.MeshBasicMaterial has no member 'isMeshBasicMaterial' | netherreign/src/models/landmarks/view.ts:98 |
| `PMREMGenerator.dispose` | method | 4 (1 / 1 / 2 / 0) | rare | game | missing | no C# type PMREMGenerator | netherreign/src/ui/menus/overlord.ts:43 |
| `ShaderChunk` | type | 4 (0 / 2 / 1 / 1) | rare | game | incompat. | C# type is not public; C# name differs: ShaderChunk → ShaderChunkSource (tsnet type map); C# ShaderChunkSource is internal; three code reads ShaderChunk.x to sp | nova-roma/src/gfx/toon.ts:32 |
| `DataArrayTexture` | type | 3 (3 / 0 / 0 / 0) | rare | game | missing |  | netherreign/src/world/view/textures.ts:17 |
| `BatchedMesh` | type | 2 (2 / 0 / 0 / 0) | rare | game | missing |  | netherreign/src/models/nature/layer.ts:43 |
| `BatchedMesh.setGeometryIdAt` | method | 2 (2 / 0 / 0 / 0) | rare | game | missing | no C# type BatchedMesh (nor on Mesh, Object3D, EventDispatcher) | netherreign/src/models/nature/layer.ts:213 |
| `BatchedMesh.instanceCount` | property | 2 (2 / 0 / 0 / 0) | rare | game | missing | no C# type BatchedMesh (nor on Mesh, Object3D, EventDispatcher) | netherreign/src/models/nature/layer.ts:223 |
| `Texture.addUpdateRange` | method | 2 (1 / 1 / 0 / 0) | rare | game | missing | BdvEngine.Three.Texture has no member 'addUpdateRange' | netherreign/src/models/nature/layer.ts:310 |
| `DataTextureImageData.data` | property | 2 (2 / 0 / 0 / 0) | rare | dev/viewer | missing | no C# type DataTextureImageData | netherreign/src/viewer/views/port_nature.ts:145 |
| `ShaderChunk.map_fragment` | property | 2 (0 / 1 / 1 / 0) | rare | game | missing | BdvEngine.Three.Renderers.ShaderChunkSource has no member 'map_fragment' | nova-roma/src/gfx/materials.ts:334 |
| `ShaderChunk.roughnessmap_fragment` | property | 2 (0 / 1 / 1 / 0) | rare | game | missing | BdvEngine.Three.Renderers.ShaderChunkSource has no member 'roughnessmap_fragment' | nova-roma/src/gfx/materials.ts:335 |
| `ShaderChunk.normal_fragment_maps` | property | 2 (0 / 1 / 1 / 0) | rare | game | missing | BdvEngine.Three.Renderers.ShaderChunkSource has no member 'normal_fragment_maps' | nova-roma/src/gfx/materials.ts:336 |
| `WebGLRenderer.forceContextLoss` | method | 2 (0 / 1 / 1 / 0) | rare | game | missing | BdvEngine.Three.WebGLRenderer has no member 'forceContextLoss' | nova-roma/src/models/items/icons.ts:388 |
| `DataArrayTexture.constructor` | ctor | 1 (1 / 0 / 0 / 0) | rare | game | missing | no C# type DataArrayTexture | netherreign/src/world/view/textures.ts:65 |
| `DataArrayTexture.magFilter` | property | 1 (1 / 0 / 0 / 0) | rare | game | missing | no C# type DataArrayTexture (nor on Texture, EventDispatcher) | netherreign/src/world/view/textures.ts:70 |
| `DataArrayTexture.minFilter` | property | 1 (1 / 0 / 0 / 0) | rare | game | missing | no C# type DataArrayTexture (nor on Texture, EventDispatcher) | netherreign/src/world/view/textures.ts:71 |
| `DataArrayTexture.generateMipmaps` | property | 1 (1 / 0 / 0 / 0) | rare | game | missing | no C# type DataArrayTexture (nor on Texture, EventDispatcher) | netherreign/src/world/view/textures.ts:72 |
| `BatchedMesh.constructor` | ctor | 1 (1 / 0 / 0 / 0) | rare | game | missing | no C# type BatchedMesh | netherreign/src/models/nature/layer.ts:76 |
| `BatchedMesh.perObjectFrustumCulled` | property | 1 (1 / 0 / 0 / 0) | rare | game | missing | no C# type BatchedMesh (nor on Mesh, Object3D, EventDispatcher) | netherreign/src/models/nature/layer.ts:81 |
| `BatchedMesh.sortObjects` | property | 1 (1 / 0 / 0 / 0) | rare | game | missing | no C# type BatchedMesh (nor on Mesh, Object3D, EventDispatcher) | netherreign/src/models/nature/layer.ts:82 |
| `BatchedMesh.unusedVertexCount` | property | 1 (1 / 0 / 0 / 0) | rare | game | missing | no C# type BatchedMesh (nor on Mesh, Object3D, EventDispatcher) | netherreign/src/models/nature/layer.ts:121 |
| `BatchedMesh.unusedIndexCount` | property | 1 (1 / 0 / 0 / 0) | rare | game | missing | no C# type BatchedMesh (nor on Mesh, Object3D, EventDispatcher) | netherreign/src/models/nature/layer.ts:121 |
| `BatchedMesh.setGeometrySize` | method | 1 (1 / 0 / 0 / 0) | rare | game | missing | no C# type BatchedMesh (nor on Mesh, Object3D, EventDispatcher) | netherreign/src/models/nature/layer.ts:125 |
| `BatchedMesh.addGeometry` | method | 1 (1 / 0 / 0 / 0) | rare | game | missing | no C# type BatchedMesh (nor on Mesh, Object3D, EventDispatcher) | netherreign/src/models/nature/layer.ts:127 |
| `BatchedMesh.setInstanceCount` | method | 1 (1 / 0 / 0 / 0) | rare | game | missing | no C# type BatchedMesh (nor on Mesh, Object3D, EventDispatcher) | netherreign/src/models/nature/layer.ts:135 |
| `BatchedMesh.setMatrixAt` | method | 1 (1 / 0 / 0 / 0) | rare | game | missing | no C# type BatchedMesh (nor on Mesh, Object3D, EventDispatcher) | netherreign/src/models/nature/layer.ts:162 |
| `BatchedMesh.addInstance` | method | 1 (1 / 0 / 0 / 0) | rare | game | missing | no C# type BatchedMesh (nor on Mesh, Object3D, EventDispatcher) | netherreign/src/models/nature/layer.ts:234 |
| `BatchedMesh.deleteInstance` | method | 1 (1 / 0 / 0 / 0) | rare | game | missing | no C# type BatchedMesh (nor on Mesh, Object3D, EventDispatcher) | netherreign/src/models/nature/layer.ts:247 |
| `Texture.clearUpdateRanges` | method | 1 (1 / 0 / 0 / 0) | rare | game | missing | BdvEngine.Three.Texture has no member 'clearUpdateRanges' | netherreign/src/models/nature/layer.ts:308 |
| `BatchedMesh.dispose` | method | 1 (1 / 0 / 0 / 0) | rare | game | missing | no C# type BatchedMesh (nor on Mesh, Object3D, EventDispatcher) | netherreign/src/models/nature/layer.ts:341 |
| `Object3D.onAfterShadow` | method | 1 (1 / 0 / 0 / 0) | rare | dev/viewer | missing | BdvEngine.Three.Object3D has no member 'onAfterShadow' | netherreign/src/viewer/views/nature.ts:195 |
| `DataTextureImageData.width` | property | 1 (1 / 0 / 0 / 0) | rare | dev/viewer | missing | no C# type DataTextureImageData | netherreign/src/viewer/views/port_nature.ts:147 |
| `DataTextureImageData.height` | property | 1 (1 / 0 / 0 / 0) | rare | dev/viewer | missing | no C# type DataTextureImageData | netherreign/src/viewer/views/port_nature.ts:147 |
| `LightShadow.map` | property | 1 (0 / 1 / 0 / 0) | rare | game | missing | BdvEngine.Three.LightShadow has no member 'map' | nova-roma/src/world/env.ts:190 |
| `WebGLInfo.programs` | property | 1 (0 / 0 / 1 / 0) | rare | game | missing | BdvEngine.Three.RendererInfo has no member 'programs' | darker-below/src/game/game.ts:143 |
| `AxesHelper.constructor` | ctor | 1 (0 / 0 / 1 / 0) | rare | dev/viewer | missing | type AxesHelper only exists outside the area (Core/Helpers.cs) | darker-below/src/viewer/views/weapons.ts:159 |
| `AxesHelper` | type | 1 (0 / 0 / 1 / 0) | rare | dev/viewer | missing | a C# type with this name exists outside the area: BdvEngine.AxesHelper (Core/Helpers.cs), different API | darker-below/src/viewer/views/weapons.ts:159 |

### Present, with visible semantic notes (20)

| member | kind | uses | role | C# | notes |
|---|---|---:|---|---|---|
| `ShaderMaterial.uniforms[key]` | index | 129 | game | BdvEngine.Three.ShaderMaterial.uniforms | C# uniforms: dynamic |
| `WebGLProgramParametersWithUniforms.uniforms[key]` | index | 50 | game | BdvEngine.Three.ShaderObject.uniforms | C# uniforms: dynamic |
| `WebGLRendererParameters.alpha` | option | 11 | game | BdvEngine.Three.WebGLRenderer | read by name from the options object |
| `Skeleton.dispose` | method | 11 | game | BdvEngine.Three.Skeleton.dispose | C# method body is empty (no-op) |
| `IUniform` | type | 8 | game | BdvEngine.Three.Uniform | C# name differs: IUniform → Uniform (tsnet type map) |
| `WebGLRendererParameters.canvas` | option | 7 | game | BdvEngine.Three.WebGLRenderer | read by name from the options object |
| `WebGLInfo.render.calls` | property | 7 | game | BdvEngine.Three.RendererInfo.render.calls | C# calls: int |
| `WebGLInfo.render.triangles` | property | 7 | game | BdvEngine.Three.RendererInfo.render.triangles | C# triangles: int |
| `WebGLRendererParameters.premultipliedAlpha` | option | 2 | game | BdvEngine.Three.WebGLRenderer | read by name from the options object |
| `BufferGeometry.drawRange.count` | property | 2 | game | BdvEngine.Three.BufferGeometry.drawRange.count | C# count: double |
| `Curve.computeFrenetFrames().normals` | property | 2 | game | BdvEngine.Three.Curve.computeFrenetFrames.normals | C# normals: List<Vector3> |
| `Curve.computeFrenetFrames().binormals` | property | 2 | game | BdvEngine.Three.Curve.computeFrenetFrames.binormals | C# binormals: List<Vector3> |
| `RenderTargetOptions` | type | 1 | game | BdvEngine.Three.WebGLRenderTarget | C# name differs: RenderTargetOptions → WebGLRenderTarget (tsnet type map) |
| `WebGLProgramParametersWithUniforms` | type | 1 | game | BdvEngine.Three.ShaderObject | C# name differs: WebGLProgramParametersWithUniforms → ShaderObject (tsnet type map) |
| `PlaneGeometry.parameters.width` | property | 1 | dev/viewer | BdvEngine.Three.PlaneGeometry.parameters.width | C# tuple (doublewidth,doubleheight,doublewidthSegments,doubleheightSegments) |
| `WebGLRenderer.getContext` | method | 1 | game | BdvEngine.Three.WebGLRenderer.getContext | C# returns constant null |
| `WebGLRendererParameters.stencil` | option | 1 | game | BdvEngine.Three.WebGLRenderer | read by name from the options object |
| `BufferGeometry.drawRange.start` | property | 1 | game | BdvEngine.Three.BufferGeometry.drawRange.start | C# start: int |
| `WebGLInfo.memory.geometries` | property | 1 | game | BdvEngine.Three.RendererInfo.memory.geometries | C# geometries: int |
| `WebGLInfo.memory.textures` | property | 1 | game | BdvEngine.Three.RendererInfo.memory.textures | C# textures: int |

### String values the games pass that never appear as a string literal in the engine source

Heuristic (enum-like literals only: event names, `getContext` ids, blend modes, oscillator types…). A miss means the engine may not recognise the value.

| member | values not found in engine strings |
|---|---|
| `WebGLRendererParameters.powerPreference` | `high-performance`, `low-power` |

### Most-used present members

`Vector3.y` 4643 · `Vector3.z` 4203 · `Vector3.x` 3771 · `Vector3` 3181 · `BufferGeometry` 2438 · `Vector3.constructor` 2111 · `Vector3.clone` 1896 · `Vector3.set` 1703 · `Object3D.add` 1273 · `Object3D.position` 1104 · `Vector3.add` 968 · `Vector3.addScaledVector` 926 · `BufferAttribute` 867 · `Color` 856 · `Mesh` 841 · `Vector3.normalize` 812 · `BufferGeometry.translate` 786 · `Vector3.copy` 786 · `Color.constructor` 710 · `BufferAttribute.count` 679 · `Matrix4` 606 · `MeshStandardMaterial` 587 · `Object3D` 572 · `BufferGeometry.setAttribute` 569 · `BufferGeometry.getAttribute` 534

## three addons (examples/jsm)

57 distinct members, 402 uses. Present 48 (90.5% of uses), incompatible 0 (0.0%), missing 9 (9.5%).

### Gaps (9)

| member | kind | uses (N/NR/DB/DH) | weight | role | status | notes | example |
|---|---|---|---|---|---|---|---|
| `RoomEnvironment.constructor` | ctor | 7 (0 / 4 / 3 / 0) | moderate | game | missing | no C# type RoomEnvironment | nova-roma/src/models/items/icons.ts:74 |
| `RoomEnvironment` | type | 7 (0 / 4 / 3 / 0) | moderate | game | missing |  | nova-roma/src/models/items/icons.ts:74 |
| `GLTFExporter.constructor` | ctor | 4 (1 / 1 / 2 / 0) | rare | dev/viewer | missing | no C# type GLTFExporter | netherreign/src/viewer/port/pipeline.ts:288 |
| `GLTFExporter` | type | 4 (1 / 1 / 2 / 0) | rare | dev/viewer | missing |  | netherreign/src/viewer/port/pipeline.ts:288 |
| `GLTFExporter.parseAsync` | method | 4 (1 / 1 / 2 / 0) | rare | dev/viewer | missing | no C# type GLTFExporter | netherreign/src/viewer/port/pipeline.ts:346 |
| `GLTFExporterOptions.binary` | option | 4 (1 / 1 / 2 / 0) | rare | dev/viewer | missing | no C# type GLTFExporterOptions / GLTFExporter | netherreign/src/viewer/port/pipeline.ts:346 |
| `GLTFExporterOptions.onlyVisible` | option | 4 (1 / 1 / 2 / 0) | rare | dev/viewer | missing | no C# type GLTFExporterOptions / GLTFExporter | netherreign/src/viewer/port/pipeline.ts:346 |
| `GLTFExporterOptions.animations` | option | 3 (1 / 1 / 1 / 0) | rare | dev/viewer | missing | no C# type GLTFExporterOptions / GLTFExporter | netherreign/src/viewer/port/pipeline.ts:346 |
| `GLTFExporterOptions.includeCustomExtensions` | option | 1 (0 / 0 / 1 / 0) | rare | dev/viewer | missing | no C# type GLTFExporterOptions / GLTFExporter | darker-below/src/viewer/views/export.ts:82 |

### Present, with visible semantic notes (4)

| member | kind | uses | role | C# | notes |
|---|---|---:|---|---|---|
| `ShaderPass.uniforms[key].value` | property | 12 | game | BdvEngine.Three.ShaderPass.uniforms | via C# dynamic (dynamic) |
| `ShaderPass.uniforms[key]` | index | 12 | game | BdvEngine.Three.ShaderPass.uniforms | C# uniforms: dynamic |
| `OrbitControls.update` | method | 8 | dev/viewer | BdvEngine.Three.OrbitControls.update | C# returns constant false |
| `EffectComposer.setPixelRatio` | method | 1 | game | BdvEngine.Three.EffectComposer.setPixelRatio | C# method body is empty (no-op) |

### Most-used present members

`BufferGeometryUtils.mergeGeometries` 72 · `RoundedBoxGeometry.constructor` 38 · `RoundedBoxGeometry` 38 · `OrbitControls.target` 37 · `EffectComposer.addPass` 16 · `ShaderPass.uniforms[key].value` 12 · `ShaderPass.uniforms[key]` 12 · `UnrealBloomPass` 11 · `BufferGeometryUtils.mergeVertices` 8 · `OrbitControls.update` 8 · `UnrealBloomPass.constructor` 7 · `OrbitControls` 7 · `RenderPass` 7 · `ShaderPass.uniforms` 7 · `OutputPass` 6 · `RenderPass.constructor` 6 · `OutputPass.constructor` 5 · `EffectComposer` 5 · `Pass.render` 4 · `OrbitControls.constructor` 4 · `BufferGeometryUtils.toCreasedNormals` 4 · `EffectComposer.constructor` 4 · `EffectComposer.render` 4 · `EffectComposer.setSize` 4 · `Pass.setSize` 3

## DOM (+ events)

198 distinct members, 6538 uses. Present 171 (98.0% of uses), incompatible 1 (0.0%), missing 26 (2.0%).

### Gaps (27)

| member | kind | uses (N/NR/DB/DH) | weight | role | status | notes | example |
|---|---|---|---|---|---|---|---|
| `Element.animate` | method | 22 (0 / 0 / 22 / 0) | heavy | game | missing | BdvEngine.Dom.Element has no member 'animate' | darker-below/src/ui/hud/vitals.ts:69 |
| `EffectTiming.duration` | option | 22 (0 / 0 / 22 / 0) | heavy | game | missing | no C# type EffectTiming | darker-below/src/ui/hud/vitals.ts:69 |
| `EffectTiming.easing` | option | 16 (0 / 0 / 16 / 0) | moderate | game | missing | no C# type EffectTiming | darker-below/src/ui/hud/vitals.ts:69 |
| `Keyframe.offset` | option | 10 (0 / 0 / 10 / 0) | moderate | game | missing | BdvEngine.Dom.Css.Keyframe has no member 'offset' | darker-below/src/ui/hud/vitals.ts:77 |
| `Animation.cancel` | method | 7 (0 / 0 / 7 / 0) | moderate | game | missing | no C# type Animation (nor on EventTarget) | darker-below/src/ui/hud/center.ts:87 |
| `EffectTiming.fill` | option | 7 (0 / 0 / 7 / 0) | moderate | game | missing | no C# type EffectTiming | darker-below/src/ui/hud/center.ts:97 |
| `ReadableStream.pipeThrough` | method | 4 (2 / 1 / 1 / 0) | rare | dev/viewer | missing | no C# type ReadableStream | netherreign/src/viewer/views/port_nature.ts:56 |
| `CompressionStream.constructor` | ctor | 4 (2 / 1 / 1 / 0) | rare | dev/viewer | missing | no C# type CompressionStream | netherreign/src/viewer/views/port_nature.ts:56 |
| `CompressionStream` | type | 4 (2 / 1 / 1 / 0) | rare | dev/viewer | missing |  | netherreign/src/viewer/views/port_nature.ts:56 |
| `Animation` | type | 4 (0 / 0 / 4 / 0) | rare | game | missing |  | darker-below/src/ui/hud/center.ts:20 |
| `HTMLTemplateElement.content` | property | 3 (1 / 1 / 1 / 0) | rare | game | missing | no C# type HTMLTemplateElement (nor on HTMLElement, Element, Node) | netherreign/src/ui/dom.ts:21 |
| `MouseEventInit.clientX` | option | 3 (2 / 1 / 0 / 0) | rare | dev/viewer | missing | no C# type MouseEventInit (nor on EventInit) | netherreign/src/viewer/views/ui.ts:129 |
| `MouseEventInit.clientY` | option | 3 (2 / 1 / 0 / 0) | rare | dev/viewer | missing | no C# type MouseEventInit (nor on EventInit) | netherreign/src/viewer/views/ui.ts:129 |
| `Animation.onfinish` | property | 3 (0 / 0 / 3 / 0) | rare | game | missing | no C# type Animation (nor on EventTarget) | darker-below/src/ui/hud/center.ts:135 |
| `WebGLRenderingContext.readPixels` | method | 2 (0 / 2 / 0 / 0) | rare | game | missing | no C# type WebGLRenderingContext | nova-roma/src/models/items/icons.ts:202 |
| `WebGLRenderingContext.RGBA` | property | 2 (0 / 2 / 0 / 0) | rare | game | missing | no C# type WebGLRenderingContext | nova-roma/src/models/items/icons.ts:202 |
| `WebGLRenderingContext.UNSIGNED_BYTE` | property | 2 (0 / 2 / 0 / 0) | rare | game | missing | no C# type WebGLRenderingContext | nova-roma/src/models/items/icons.ts:202 |
| `Document.pointerLockElement` | property | 2 (0 / 0 / 2 / 0) | rare | game | missing | BdvEngine.Dom.Document has no member 'pointerLockElement' | darker-below/src/core/input.ts:70 |
| `SVGCircleElement` | type | 2 (0 / 0 / 2 / 0) | rare | game | missing |  | darker-below/src/ui/hud/center.ts:12 |
| `Element.getAnimations` | method | 2 (0 / 0 / 2 / 0) | rare | game | missing | BdvEngine.Dom.Element has no member 'getAnimations' | darker-below/src/ui/hud/center.ts:155 |
| `EventListenerOptions.capture` | option | 2 (0 / 0 / 1 / 1) | rare | game | missing | no C# type EventListenerOptions | darker-below/src/game/game.ts:45 |
| `HTMLLinkElement.sheet` | property | 1 (1 / 0 / 0 / 0) | rare | dev/viewer | missing | BdvEngine.Dom.HTMLLinkElement has no member 'sheet' | netherreign/src/viewer/views/port_ui.ts:71 |
| `Document.exitPointerLock` | method | 1 (0 / 0 / 1 / 0) | rare | game | missing | BdvEngine.Dom.Document has no member 'exitPointerLock' | darker-below/src/core/input.ts:109 |
| `SVGGElement` | type | 1 (0 / 0 / 1 / 0) | rare | game | missing |  | darker-below/src/ui/hud/center.ts:11 |
| `SVGRectElement` | type | 1 (0 / 0 / 1 / 0) | rare | game | missing |  | darker-below/src/ui/hud/center.ts:173 |
| `SVGPathElement` | type | 1 (0 / 0 / 1 / 0) | rare | game | missing |  | darker-below/src/ui/hud/center.ts:248 |
| `Keyframe` | type | 1 (0 / 0 / 1 / 0) | rare | game | incompat. | C# type is not public; C# Dom.Css.Keyframe is the internal @keyframes rule class, unrelated to the Web Animations Keyframe dictionary | darker-below/src/ui/hud/top.ts:155 |

### Present, with visible semantic notes (2)

| member | kind | uses | role | C# | notes |
|---|---|---:|---|---|---|
| `Node.appendChild` | method | 1430 | game | BdvEngine.Dom.Node.appendChild | doc: Anything that is not a node (document.body.appendChild(renderer.domElement) — the renderer draws to the screen itself) is accepted and ignored; a Canvas2D becom |
| `HTMLImageElement.complete` | property | 1 | game | BdvEngine.Dom.HTMLImageElement.complete | C# always returns true |

### String values the games pass that never appear as a string literal in the engine source

Heuristic (enum-like literals only: event names, `getContext` ids, blend modes, oscillator types…). A miss means the engine may not recognise the value.

| member | values not found in engine strings |
|---|---|
| `EventTarget.addEventListener` | `animationend`, `pointerlockchange`, `pointerlockerror` |

### Most-used present members

`Node.appendChild` 1430 · `HTMLElement.style` 652 · `HTMLElement` 467 · `EventTarget.addEventListener` 288 · `HTMLDivElement` 229 · `Element.append` 227 · `Element.classList` 221 · `Document.createElement` 209 · `Element.textContent` 181 · `Event.stopPropagation` 116 · `DOMTokenList.add` 96 · `MouseEvent.clientX` 84 · `MouseEvent.clientY` 82 · `HTMLElement.dataset` 76 · `DOMStringMap[key]` 73 · `HTMLInputElement.value` 68 · `Element.innerHTML` 67 · `DOMTokenList.toggle` 64 · `HTMLElement.onclick` 59 · `Event.preventDefault` 58 · `HTMLElement.hidden` 58 · `Document.body` 57 · `Element.remove` 53 · `KeyboardEvent.code` 52 · `DOMTokenList.remove` 50

## CSS (CSSStyleDeclaration & co.)

42 distinct members, 661 uses. Present 41 (99.7% of uses), incompatible 0 (0.0%), missing 1 (0.3%).

### Gaps (1)

| member | kind | uses (N/NR/DB/DH) | weight | role | status | notes | example |
|---|---|---|---|---|---|---|---|
| `CSSStyleDeclaration.strokeDashoffset` | property | 2 (0 / 0 / 2 / 0) | rare | game | missing | BdvEngine.Dom.Css.CSSStyleDeclaration has no member 'strokeDashoffset' | darker-below/src/ui/hud/center.ts:69 |

### Most-used present members

`CSSStyleDeclaration.display` 144 · `CSSStyleDeclaration.cssText` 111 · `CSSStyleDeclaration.setProperty` 60 · `CSSStyleDeclaration.width` 50 · `CSSStyleDeclaration.transform` 42 · `CSSStyleDeclaration.height` 32 · `CSSStyleDeclaration.top` 31 · `CSSStyleDeclaration.left` 27 · `CSSStyleDeclaration.color` 20 · `CSSStyleDeclaration.background` 18 · `CSSStyleDeclaration.opacity` 15 · `CSSStyleDeclaration.flex` 10 · `CSSStyleDeclaration.marginTop` 9 · `CSSStyleDeclaration.maxHeight` 8 · `CSSStyleDeclaration.gap` 8 · `CSSStyleDeclaration.fontSize` 8 · `CSSStyleDeclaration.cursor` 7 · `CSSStyleDeclaration.pointerEvents` 7 · `CSSStyleDeclaration.visibility` 7 · `CSSStyleDeclaration.zIndex` 5 · `CSSStyleDeclaration.right` 4 · `CSSStyleDeclaration.padding` 4 · `CSSStyleDeclaration.transition` 3 · `CSSStyleDeclaration.animationDelay` 3 · `CSSStyleDeclaration.flexDirection` 3

## Canvas2D

76 distinct members, 6220 uses. Present 74 (99.6% of uses), incompatible 0 (0.0%), missing 2 (0.4%).

### Gaps (2)

| member | kind | uses (N/NR/DB/DH) | weight | role | status | notes | example |
|---|---|---|---|---|---|---|---|
| `CanvasRenderingContext2DSettings.willReadFrequently` | option | 21 (6 / 9 / 4 / 2) | heavy | game | missing | no C# type CanvasRenderingContext2DSettings | netherreign/src/vfx/atlas.ts:705 |
| `ImageBitmap` | type | 3 (1 / 1 / 1 / 0) | rare | dev/viewer | missing |  | netherreign/src/viewer/port/pipeline.ts:127 |

### Present, with visible semantic notes (4)

| member | kind | uses | role | C# | notes |
|---|---|---:|---|---|---|
| `CanvasRenderingContext2D` | type | 57 | game | BdvEngine.Canvas2D | C# name differs: CanvasRenderingContext2D → Canvas2D (tsnet type map) |
| `Path2D` | type | 14 | game | BdvEngine.CanvasPath | C# name differs: Path2D → CanvasPath (tsnet type map) |
| `Path2D.constructor` | ctor | 6 | game | BdvEngine.CanvasPath.CanvasPath | C# name differs: Path2D → CanvasPath |
| `OffscreenCanvas` | type | 6 | dev/viewer | BdvEngine.Canvas2D | C# name differs: OffscreenCanvas → Canvas2D (tsnet type map) |

### Most-used present members

`CanvasRenderingContext2D.beginPath` 554 · `CanvasRenderingContext2D.fillStyle` 542 · `CanvasRenderingContext2D.lineTo` 451 · `CanvasRenderingContext2D.moveTo` 366 · `CanvasRenderingContext2D.lineWidth` 342 · `CanvasRenderingContext2D.stroke` 334 · `CanvasRenderingContext2D.strokeStyle` 308 · `CanvasRenderingContext2D.fillRect` 306 · `CanvasRenderingContext2D.fill` 282 · `CanvasGradient.addColorStop` 270 · `CanvasRenderingContext2D.arc` 205 · `HTMLCanvasElement` 203 · `HTMLCanvasElement.width` 188 · `HTMLCanvasElement.height` 176 · `ImageData.data` 118 · `HTMLCanvasElement.getContext` 110 · `CanvasRenderingContext2D.save` 85 · `CanvasRenderingContext2D.restore` 85 · `CanvasRenderingContext2D.globalAlpha` 76 · `CanvasRenderingContext2D.closePath` 68 · `CanvasRenderingContext2D.lineCap` 67 · `CanvasRenderingContext2D.quadraticCurveTo` 67 · `CanvasRenderingContext2D.ellipse` 66 · `CanvasRenderingContext2D.createRadialGradient` 61 · `CanvasRenderingContext2D` 57

## WebAudio

98 distinct members, 2063 uses. Present 98 (100.0% of uses), incompatible 0 (0.0%), missing 0 (0.0%).

### String values the games pass that never appear as a string literal in the engine source

Heuristic (enum-like literals only: event names, `getContext` ids, blend modes, oscillator types…). A miss means the engine may not recognise the value.

| member | values not found in engine strings |
|---|---|
| `PannerNode.panningModel` | `HRTF` |

### Most-used present members

`AudioNode.connect` 258 · `AudioParam.value` 257 · `GainNode.gain` 194 · `BaseAudioContext.createGain` 129 · `GainNode` 73 · `AudioNode` 71 · `AudioBuffer` 70 · `AudioNode.disconnect` 68 · `BaseAudioContext.currentTime` 54 · `BiquadFilterNode.frequency` 40 · `AudioParam.setValueAtTime` 35 · `AudioParam.linearRampToValueAtTime` 33 · `BaseAudioContext` 30 · `BaseAudioContext.state` 30 · `BaseAudioContext.createBiquadFilter` 29 · `BiquadFilterNode.type` 29 · `AudioBuffer.sampleRate` 28 · `AudioBuffer.getChannelData` 26 · `AudioParam.setTargetAtTime` 25 · `AudioBufferSourceNode.start` 23 · `AudioBufferSourceNode.buffer` 22 · `StereoPannerNode.pan` 22 · `BiquadFilterNode.Q` 21 · `BaseAudioContext.createStereoPanner` 21 · `BaseAudioContext.createBufferSource` 20

## browser globals

88 distinct members, 3920 uses. Present 48 (61.5% of uses), incompatible 3 (0.3%), missing 37 (38.2%).

### Gaps (40)

| member | kind | uses (N/NR/DB/DH) | weight | role | status | notes | example |
|---|---|---|---|---|---|---|---|
| `URLSearchParams.get` | method | 1321 (409 / 407 / 275 / 230) | heavy | game | missing | no C# type URLSearchParams | netherreign/src/main.ts:55 |
| `URLSearchParams.has` | method | 36 (11 / 16 / 9 / 0) | heavy | dev/viewer | missing | no C# type URLSearchParams | netherreign/src/viewer/views/demonic_overlord.ts:47 |
| `URLSearchParams` | type | 20 (3 / 6 / 5 / 6) | heavy | game | missing |  | netherreign/src/main.ts:54 |
| `URLSearchParams.constructor` | ctor | 16 (2 / 5 / 4 / 5) | moderate | game | missing | no C# type URLSearchParams | netherreign/src/main.ts:54 |
| `(global).atob` | global-fn | 10 (3 / 3 / 3 / 1) | moderate | game | missing | BdvEngine.Dom.DOM has no member 'atob' | nova-roma/src/game/game.ts:478 |
| `(global).btoa` | global-fn | 9 (2 / 2 / 3 / 2) | moderate | game | missing | BdvEngine.Dom.DOM has no member 'btoa' | nova-roma/src/game/game.ts:525 |
| `IDBRequest.result` | property | 6 (3 / 3 / 0 / 0) | moderate | game | missing | no C# type IDBRequest (nor on EventTarget) | netherreign/src/game/save.ts:19 |
| `IDBDatabase.transaction` | method | 5 (2 / 3 / 0 / 0) | moderate | game | missing | no C# type IDBDatabase (nor on EventTarget) | netherreign/src/game/save.ts:28 |
| `IDBTransaction.objectStore` | method | 5 (2 / 3 / 0 / 0) | moderate | game | missing | no C# type IDBTransaction (nor on EventTarget) | netherreign/src/game/save.ts:28 |
| `Image.constructor` | ctor | 5 (1 / 2 / 2 / 0) | moderate | game | incompat. | C# member is not public; C# name differs: Image → HTMLImageElement | nova-roma/src/ui/pixel.ts:217 |
| `(global).AudioContext` | ctor-value | 4 (1 / 1 / 1 / 1) | rare | game | incompat. | constructor read as a value (window.AudioContext); C# types are not first-class: tsnet must lower `new AC()` to `new AudioContext()` or pass a factory | netherreign/src/audio/index.ts:146 |
| `IDBRequest.onsuccess` | property | 4 (2 / 2 / 0 / 0) | rare | game | missing | no C# type IDBRequest (nor on EventTarget) | netherreign/src/game/save.ts:20 |
| `IDBRequest.onerror` | property | 4 (2 / 2 / 0 / 0) | rare | game | missing | no C# type IDBRequest (nor on EventTarget) | netherreign/src/game/save.ts:21 |
| `Blob.stream` | method | 4 (2 / 1 / 1 / 0) | rare | dev/viewer | missing | BdvEngine.Dom.Blob has no member 'stream' | netherreign/src/viewer/views/port_nature.ts:56 |
| `Response.arrayBuffer` | method | 4 (2 / 1 / 1 / 0) | rare | dev/viewer | missing | no C# type Response | netherreign/src/viewer/views/port_nature.ts:57 |
| `Response.constructor` | ctor | 4 (2 / 1 / 1 / 0) | rare | dev/viewer | missing | no C# type Response | netherreign/src/viewer/views/port_nature.ts:57 |
| `Response` | type | 4 (2 / 1 / 1 / 0) | rare | dev/viewer | missing |  | netherreign/src/viewer/views/port_nature.ts:57 |
| `IDBTransaction.oncomplete` | property | 3 (1 / 2 / 0 / 0) | rare | game | missing | no C# type IDBTransaction (nor on EventTarget) | netherreign/src/game/save.ts:28 |
| `IDBTransaction.onerror` | property | 3 (1 / 2 / 0 / 0) | rare | game | missing | no C# type IDBTransaction (nor on EventTarget) | netherreign/src/game/save.ts:28 |
| `TextEncoder.encode` | method | 3 (1 / 1 / 1 / 0) | rare | dev/viewer | missing | no C# type TextEncoder | netherreign/src/viewer/port/pipeline.ts:93 |
| `TextEncoder.constructor` | ctor | 3 (1 / 1 / 1 / 0) | rare | dev/viewer | missing | no C# type TextEncoder | netherreign/src/viewer/port/pipeline.ts:93 |
| `TextEncoder` | type | 3 (1 / 1 / 1 / 0) | rare | dev/viewer | missing |  | netherreign/src/viewer/port/pipeline.ts:93 |
| `Worker.constructor` | ctor | 2 (1 / 0 / 0 / 1) | rare | game | incompat. | C# name differs: Worker → JsWorker; C# JsWorker(Action<JsWorkerScope> main, name): the worker body is a C# delegate, not a module URL; tsnet must compile the wo | netherreign/src/audio/bank.ts:67 |
| `URL.constructor` | ctor | 2 (1 / 0 / 0 / 1) | rare | game | missing | no C# type URL | netherreign/src/audio/bank.ts:67 |
| `URL` | type | 2 (1 / 0 / 0 / 1) | rare | game | missing |  | netherreign/src/audio/bank.ts:67 |
| `WorkerOptions.type` | option | 2 (1 / 0 / 0 / 1) | rare | game | missing | no C# type WorkerOptions | netherreign/src/audio/bank.ts:67 |
| `ResizeObserver` | type | 2 (2 / 0 / 0 / 0) | rare | game | missing |  | netherreign/src/ui/menus/overlord.ts:24 |
| `ResizeObserver.disconnect` | method | 2 (2 / 0 / 0 / 0) | rare | game | missing | no C# type ResizeObserver | netherreign/src/ui/menus/overlord.ts:75 |
| `IDBDatabase` | type | 2 (1 / 1 / 0 / 0) | rare | game | missing |  | netherreign/src/game/save.ts:15 |
| `IDBFactory.open` | method | 2 (1 / 1 / 0 / 0) | rare | game | missing | no C# type IDBFactory | netherreign/src/game/save.ts:18 |
| `(global).indexedDB` | global | 2 (1 / 1 / 0 / 0) | rare | game | missing | BdvEngine.Dom.DOM has no member 'indexedDB' | netherreign/src/game/save.ts:18 |
| `IDBOpenDBRequest.onupgradeneeded` | property | 2 (1 / 1 / 0 / 0) | rare | game | missing | no C# type IDBOpenDBRequest (nor on EventTarget) | netherreign/src/game/save.ts:19 |
| `IDBDatabase.createObjectStore` | method | 2 (1 / 1 / 0 / 0) | rare | game | missing | no C# type IDBDatabase (nor on EventTarget) | netherreign/src/game/save.ts:19 |
| `IDBObjectStore.put` | method | 2 (1 / 1 / 0 / 0) | rare | game | missing | no C# type IDBObjectStore | netherreign/src/game/save.ts:28 |
| `IDBTransaction.error` | property | 2 (1 / 1 / 0 / 0) | rare | game | missing | no C# type IDBTransaction (nor on EventTarget) | netherreign/src/game/save.ts:28 |
| `IDBObjectStore.get` | method | 2 (1 / 1 / 0 / 0) | rare | game | missing | no C# type IDBObjectStore | netherreign/src/game/save.ts:33 |
| `URLSearchParams.set` | method | 2 (2 / 0 / 0 / 0) | rare | dev/viewer | missing | no C# type URLSearchParams | netherreign/src/viewer/views/demonic_overlord.ts:70 |
| `ResizeObserver.constructor` | ctor | 1 (1 / 0 / 0 / 0) | rare | game | missing | no C# type ResizeObserver | netherreign/src/ui/menus/overlord.ts:76 |
| `ResizeObserver.observe` | method | 1 (1 / 0 / 0 / 0) | rare | game | missing | no C# type ResizeObserver | netherreign/src/ui/menus/overlord.ts:77 |
| `IDBObjectStore.delete` | method | 1 (0 / 1 / 0 / 0) | rare | game | missing | no C# type IDBObjectStore | nova-roma/src/core/save.ts:47 |

### Present, with visible semantic notes (5)

| member | kind | uses | role | C# | notes |
|---|---|---:|---|---|---|
| `Worker` | type | 6 | game | BdvEngine.WebAudio.JsWorker | C# name differs: Worker → JsWorker (tsnet type map); C# name is JsWorker (WebAudio/JsWorker.cs) |
| `Image` | type | 5 | game | BdvEngine.Dom.HTMLImageElement | C# name differs: Image → HTMLImageElement (tsnet type map) |
| `FontFaceSet.check` | method | 5 | game | BdvEngine.Dom.FontFaceSet.check | C# returns constant true |
| `MessageEvent` | type | 4 | game | BdvEngine.WebAudio.JsMessageEvent | C# name differs: MessageEvent → JsMessageEvent (tsnet type map); C# name is JsMessageEvent (data only) |
| `Navigator.userAgent` | property | 1 | dev/viewer | BdvEngine.Dom.Navigator.userAgent | C# always returns "Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) AppleWebKit/537.36 (KHTML, like Gecko) BdvEngine Chrome/140.0 Safari/537.36" |

### Most-used present members

`(global).performance` 408 · `Performance.now` 407 · `(global).document` 403 · `(global).console` 222 · `(global).window` 188 · `Console.error` 112 · `Console.warn` 91 · `(global).innerHeight` 87 · `(global).setTimeout` 86 · `(global).innerWidth` 84 · `(global).addEventListener` 81 · `(global).localStorage` 19 · `Console.log` 18 · `(global).location` 16 · `(global).clearTimeout` 15 · `Location.search` 15 · `WindowOrWorkerGlobalScope.setTimeout` 14 · `(global).setInterval` 13 · `(global).requestAnimationFrame` 13 · `FontFaceSet.load` 13 · `(global).devicePixelRatio` 10 · `Storage.getItem` 10 · `(global).clearInterval` 9 · `Storage.setItem` 8 · `Worker` 6

## Type renames tsnet must map

Types the games name (annotations, `new`, `instanceof`) whose C# class has a different name. Their members keep the JS names, so only the type name needs a tsnet map (or a C# alias). Counted as present.

| TS type | C# type | area | uses (type refs + ctor) |
|---|---|---|---:|
| `CanvasRenderingContext2D` | `Canvas2D` | canvas2d | 57 |
| `Path2D` | `CanvasPath` | canvas2d | 20 |
| `Image` | `HTMLImageElement` | globals | 10 |
| `IUniform` | `Uniform` | three-core | 8 |
| `Worker` | `JsWorker` | globals | 8 |
| `OffscreenCanvas` | `Canvas2D` | canvas2d | 6 |
| `MessageEvent` | `JsMessageEvent` | globals | 4 |
| `ShaderChunk` | `ShaderChunkSource` | three-core | 4 |
| `RenderTargetOptions` | `WebGLRenderTarget` | three-core | 1 |
| `WebGLProgramParametersWithUniforms` | `ShaderObject` | three-core | 1 |

## Type-level names (type aliases)

TS type aliases have no runtime existence; tsnet must map them to C# types (string-literal unions → string, numeric unions → int, `ColorRepresentation` → Color/string/number overloads). Not counted in the coverage numbers.

| alias | area | uses | C# type of that name |
|---|---|---:|---|
| `HTMLElementTagNameMap` | dom | 21 | — |
| `Side` | three-core | 9 | — |
| `EulerOrder` | three-core | 9 | — |
| `OscillatorType` | dom | 4 | — |
| `CanvasTextBaseline` | canvas2d | 4 | — |
| `BlobPart` | dom | 3 | — |
| `ColorRepresentation` | three-core | 3 | — |
| `Transferable` | dom | 2 | — |
| `SVGElementTagNameMap` | dom | 2 | — |
| `CanvasFillRule` | canvas2d | 1 | — |
| `CanvasLineCap` | canvas2d | 1 | — |

## CSS properties and features (text)

Engine support = the property name appears as a string literal in `Dom/Css/*.cs` (the property table / shorthand expanders). Counts merge CSS text and `el.style.x` accesses.

| property | uses (N/NR/DB/DH) | css text / style obj | role | engine | example |
|---|---|---|---|---|---|
| `color` | 994 (186 / 190 / 364 / 254) | 974 / 20 | game | present | netherreign/src/ui/theme.ts:107 |
| `display` | 973 (190 / 192 / 274 / 317) | 829 / 144 | game | present | netherreign/src/ui/theme.ts:107 |
| `width` | 813 (166 / 127 / 198 / 322) | 763 / 50 | game | present | netherreign/src/ui/theme.ts:107 |
| `background` | 729 (135 / 74 / 245 / 275) | 711 / 18 | game | present | netherreign/src/ui/theme.ts:107 |
| `height` | 716 (126 / 100 / 190 / 300) | 684 / 32 | game | present | netherreign/src/ui/theme.ts:107 |
| `position` | 715 (91 / 138 / 259 / 227) | 715 / 0 | game | present | netherreign/src/ui/theme.ts:107 |
| `font-size` | 615 (88 / 144 / 220 / 163) | 607 / 8 | game | present | netherreign/src/ui/theme.ts:107 |
| `gap` | 554 (107 / 132 / 141 / 174) | 546 / 8 | game | present | netherreign/src/ui/theme.ts:107 |
| `align-items` | 440 (72 / 114 / 125 / 129) | 438 / 2 | game | present | netherreign/src/ui/theme.ts:107 |
| `padding` | 411 (80 / 69 / 113 / 149) | 407 / 4 | game | present | netherreign/src/ui/theme.ts:107 |
| `left` | 305 (39 / 71 / 79 / 116) | 278 / 27 | game | present | netherreign/src/ui/theme.ts:107 |
| `top` | 289 (38 / 65 / 74 / 112) | 258 / 31 | game | present | netherreign/src/ui/theme.ts:107 |
| `border` | 284 (72 / 9 / 84 / 119) | 284 / 0 | game | present | netherreign/src/ui/theme.ts:107 |
| `box-shadow` | 257 (50 / 5 / 111 / 91) | 257 / 0 | game | present | netherreign/src/ui/theme.ts:107 |
| `flex` | 235 (30 / 86 / 61 / 58) | 225 / 10 | game | present | netherreign/src/ui/theme.ts:107 |
| `transform` | 218 (25 / 53 / 103 / 37) | 176 / 42 | game | present | netherreign/src/ui/theme.ts:107 |
| `pointer-events` | 216 (25 / 56 / 85 / 50) | 209 / 7 | game | present | netherreign/src/ui/theme.ts:107 |
| `opacity` | 208 (24 / 37 / 121 / 26) | 193 / 15 | game | present | netherreign/src/ui/theme.ts:107 |
| `font-family` | 207 (14 / 54 / 126 / 13) | 207 / 0 | game | present | netherreign/src/ui/theme.ts:107 |
| `flex-direction` | 205 (32 / 52 / 59 / 62) | 202 / 3 | game | present | netherreign/src/ui/theme.ts:107 |
| `letter-spacing` | 202 (32 / 50 / 108 / 12) | 202 / 0 | game | present | netherreign/src/ui/theme.ts:107 |
| `font-weight` | 187 (21 / 71 / 70 / 25) | 184 / 3 | game | present | netherreign/src/ui/theme.ts:107 |
| `justify-content` | 183 (26 / 38 / 54 / 65) | 182 / 1 | game | present | netherreign/src/ui/theme.ts:107 |
| `margin-top` | 183 (34 / 39 / 56 / 54) | 174 / 9 | game | present | netherreign/src/ui/theme.ts:107 |
| `inset` | 175 (28 / 28 / 82 / 37) | 175 / 0 | game | present | netherreign/src/ui/theme.ts:107 |
| `cursor` | 173 (40 / 26 / 38 / 69) | 166 / 7 | game | present | netherreign/src/ui/theme.ts:107 |
| `border-color` | 161 (27 / 1 / 69 / 64) | 160 / 1 | game | present | netherreign/src/ui/theme.ts:107 |
| `z-index` | 159 (27 / 32 / 84 / 16) | 154 / 5 | game | present | netherreign/src/ui/theme.ts:107 |
| `--* (custom property)` | 156 (28 / 6 / 86 / 36) | 156 / 0 | game | present | netherreign/src/ui/theme.ts:107 |
| `text-align` | 151 (36 / 26 / 39 / 50) | 151 / 0 | game | present | netherreign/src/ui/theme.ts:107 |
| `font` | 145 (68 / 11 / 13 / 53) | 144 / 1 | game | present | netherreign/src/ui/theme.ts:107 |
| `bottom` | 141 (15 / 29 / 39 / 58) | 139 / 2 | game | present | netherreign/src/ui/theme.ts:107 |
| `right` | 138 (21 / 26 / 36 / 55) | 134 / 4 | game | present | netherreign/src/ui/theme.ts:107 |
| `text-shadow` | 123 (23 / 11 / 57 / 32) | 123 / 0 | game | present | netherreign/src/ui/theme.ts:107 |
| `margin` | 119 (27 / 25 / 34 / 33) | 119 / 0 | game | present | netherreign/src/ui/theme.ts:107 |
| `overflow` | 116 (20 / 22 / 47 / 27) | 116 / 0 | game | present | netherreign/src/ui/theme.ts:107 |
| `border-radius` | 114 (48 / 7 / 50 / 9) | 114 / 0 | game | present | netherreign/src/ui/theme.ts:107 |
| `min-height` | 113 (24 / 42 / 31 / 16) | 111 / 2 | game | present | netherreign/src/ui/theme.ts:107 |
| `line-height` | 98 (17 / 19 / 32 / 30) | 98 / 0 | game | present | netherreign/src/ui/theme.ts:107 |
| `text-transform` | 95 (6 / 25 / 62 / 2) | 95 / 0 | game | present | netherreign/src/ui/theme.ts:107 |
| `font-style` | 94 (10 / 37 / 34 / 13) | 94 / 0 | game | present | netherreign/src/ui/theme.ts:107 |
| `white-space` | 87 (19 / 23 / 22 / 23) | 86 / 1 | game | present | netherreign/src/ui/theme.ts:107 |
| `content` | 86 (15 / 4 / 40 / 27) | 86 / 0 | game | present | netherreign/src/ui/theme.ts:107 |
| `filter` | 84 (12 / 8 / 50 / 14) | 83 / 1 | game | present | netherreign/src/ui/theme.ts:107 |
| `transition` | 78 (12 / 5 / 55 / 6) | 75 / 3 | game | present | netherreign/src/ui/theme.ts:107 |
| `min-width` | 76 (11 / 24 / 27 / 14) | 76 / 0 | game | present | netherreign/src/ui/theme.ts:107 |
| `animation` | 76 (6 / 16 / 48 / 6) | 76 / 0 | game | present | netherreign/src/ui/theme.ts:107 |
| `grid-template-columns` | 70 (23 / 8 / 25 / 14) | 68 / 2 | game | present | netherreign/src/ui/theme.ts:107 |
| `margin-bottom` | 67 (19 / 23 / 17 / 8) | 67 / 0 | game | present | netherreign/src/ui/theme.ts:107 |
| `margin-left` | 56 (11 / 10 / 6 / 29) | 55 / 1 | game | present | netherreign/src/ui/theme.ts:107 |
| `border-bottom` | 51 (17 / 2 / 18 / 14) | 51 / 0 | game | present | netherreign/src/ui/theme.ts:107 |
| `max-width` | 42 (12 / 10 / 14 / 6) | 41 / 1 | game | present | netherreign/src/ui/theme.ts:107 |
| `flex-wrap` | 40 (15 / 8 / 10 / 7) | 40 / 0 | game | present | netherreign/src/ui/theme.ts:107 |
| `max-height` | 27 (12 / 5 / 5 / 5) | 19 / 8 | game | present | netherreign/src/ui/theme.ts:107 |
| `text-overflow` | 26 (6 / 5 / 5 / 10) | 26 / 0 | game | present | netherreign/src/ui/theme.ts:107 |
| `stroke` | 25 (0 / 0 / 25 / 0) | 25 / 0 | game | present | darker-below/src/ui/hud/hud.css |
| `fill` | 24 (1 / 0 / 23 / 0) | 24 / 0 | game | present | netherreign/src/ui/theme.ts:107 |
| `border-top` | 24 (0 / 1 / 10 / 13) | 24 / 0 | game | present | nova-roma/src/ui/styles.ts:22 |
| `background-image` | 23 (0 / 4 / 4 / 15) | 21 / 2 | game | present | nova-roma/src/ui/pixel.ts:620 |
| `font-variant-numeric` | 23 (0 / 2 / 1 / 20) | 23 / 0 | game | present | nova-roma/src/ui/styles.ts:22 |
| `padding-left` | 21 (2 / 2 / 2 / 15) | 21 / 0 | game | present | netherreign/src/ui/theme.ts:107 |
| `transform-origin` | 20 (1 / 9 / 7 / 3) | 20 / 0 | game | present | netherreign/src/ui/theme.ts:107 |
| `stroke-width` | 20 (0 / 0 / 20 / 0) | 20 / 0 | game | present | darker-below/src/ui/hud/hud.css |
| `padding-top` | 19 (2 / 4 / 3 / 10) | 19 / 0 | game | present | netherreign/src/ui/theme.ts:107 |
| `image-rendering` | 19 (2 / 8 / 2 / 7) | 18 / 1 | game | present | netherreign/src/ui/theme.ts:107 |
| `border-right` | 17 (4 / 0 / 7 / 6) | 17 / 0 | game | present | netherreign/src/ui/theme.ts:107 |
| `vertical-align` | 16 (8 / 3 / 2 / 3) | 16 / 0 | game | present | netherreign/src/ui/theme.ts:107 |
| `padding-right` | 15 (7 / 1 / 1 / 6) | 15 / 0 | game | present | netherreign/src/ui/theme.ts:107 |
| `align-self` | 14 (2 / 4 / 5 / 3) | 14 / 0 | game | present | netherreign/src/ui/theme.ts:107 |
| `margin-right` | 14 (3 / 3 / 1 / 7) | 14 / 0 | game | present | netherreign/src/ui/theme.ts:107 |
| `padding-bottom` | 14 (2 / 2 / 9 / 1) | 14 / 0 | game | present | nova-roma/src/ui/styles.ts:22 |
| `box-sizing` | 13 (2 / 1 / 6 / 4) | 13 / 0 | game | present | netherreign/src/ui/theme.ts:107 |
| `background-size` | 13 (0 / 4 / 4 / 5) | 13 / 0 | game | present | nova-roma/src/ui/pixel.ts:620 |
| `animation-delay` | 13 (0 / 3 / 8 / 2) | 10 / 3 | game | present | darker-below/src/ui/styles/base.ts:5 |
| `overflow-y` | 12 (7 / 2 / 3 / 0) | 12 / 0 | game | present | netherreign/src/ui/theme.ts:107 |
| `border-left` | 12 (1 / 0 / 7 / 4) | 12 / 0 | game | present | netherreign/src/ui/theme.ts:107 |
| `background-clip` | 11 (1 / 3 / 7 / 0) | 11 / 0 | game | present | netherreign/src/ui/theme.ts:598 |
| `object-fit` | 11 (1 / 1 / 5 / 4) | 10 / 1 | game | present | netherreign/src/ui/theme.ts:598 |
| `align-content` | 11 (1 / 3 / 0 / 7) | 11 / 0 | game | present | nova-roma/src/ui/styles.ts:22 |
| `visibility` | 11 (0 / 0 / 4 / 7) | 4 / 7 | game | present | darker-below/src/ui/styles/base.ts:5 |
| `background-color` | 10 (0 / 4 / 1 / 5) | 10 / 0 | game | present | nova-roma/src/ui/styles.ts:22 |
| `user-select` | 9 (2 / 1 / 5 / 1) | 9 / 0 | game | present | netherreign/src/ui/theme.ts:107 |
| `background-position` | 9 (0 / 2 / 5 / 2) | 9 / 0 | game | present | nova-roma/src/ui/styles.ts:22 |
| `border-image` | 8 (5 / 2 / 1 / 0) | 8 / 0 | game | missing | netherreign/src/ui/theme.ts:107 |
| `outline` | 8 (1 / 2 / 1 / 4) | 8 / 0 | game | present | netherreign/src/ui/theme.ts:107 |
| `will-change` | 8 (4 / 2 / 0 / 2) | 8 / 0 | game | present | netherreign/src/ui/theme.ts:107 |
| `border-style` | 6 (1 / 1 / 3 / 1) | 6 / 0 | game | present | netherreign/src/ui/theme.ts:107 |
| `mix-blend-mode` | 6 (2 / 0 / 4 / 0) | 6 / 0 | game | present | netherreign/src/ui/theme.ts:107 |
| `background-repeat` | 6 (0 / 3 / 1 / 2) | 6 / 0 | game | present | nova-roma/src/ui/styles.ts:22 |
| `grid-column` | 6 (0 / 0 / 5 / 1) | 6 / 0 | game | present | darker-below/src/ui/styles/inv.ts:5 |
| `appearance` | 5 (1 / 0 / 1 / 3) | 5 / 0 | game | present | netherreign/src/ui/theme.ts:107 |
| `text-decoration` | 4 (3 / 0 / 0 / 1) | 4 / 0 | game | present | netherreign/src/ui/theme.ts:107 |
| `overflow-x` | 4 (2 / 1 / 1 / 0) | 4 / 0 | game | present | netherreign/src/ui/theme.ts:107 |
| `border-left-color` | 4 (2 / 0 / 2 / 0) | 4 / 0 | game | present | netherreign/src/ui/theme.ts:107 |
| `grid-row` | 4 (0 / 0 / 4 / 0) | 4 / 0 | game | present | darker-below/src/ui/styles/inv.ts:5 |
| `stroke-dashoffset` | 4 (0 / 0 / 4 / 0) | 2 / 2 | game | missing | darker-below/src/ui/hud/hud.css |
| `scrollbar-width` | 3 (1 / 1 / 0 / 1) | 3 / 0 | game | present | netherreign/src/ui/theme.ts:107 |
| `backdrop-filter` | 3 (0 / 0 / 3 / 0) | 3 / 0 | game | present | darker-below/src/ui/styles/base.ts:5 |
| `stroke-linecap` | 3 (0 / 0 / 3 / 0) | 3 / 0 | game | missing | darker-below/src/ui/hud/hud.css |
| `stroke-dasharray` | 3 (0 / 0 / 3 / 0) | 3 / 0 | game | missing | darker-below/src/ui/hud/hud.css |
| `border-top-color` | 3 (0 / 0 / 0 / 3) | 3 / 0 | game | present | delvehold/src/ui/windows/research.ts:9 |
| `border-bottom-width` | 2 (1 / 0 / 1 / 0) | 2 / 0 | game | present | netherreign/src/ui/theme.ts:107 |
| `paint-order` | 2 (2 / 0 / 0 / 0) | 2 / 0 | game | present | netherreign/src/ui/theme.ts:107 |
| `aspect-ratio` | 2 (2 / 0 / 0 / 0) | 2 / 0 | game | present | netherreign/src/ui/theme.ts:598 |
| `accent-color` | 2 (1 / 0 / 0 / 1) | 2 / 0 | dev/viewer | present | netherreign/src/viewer/views/audio.ts:135 |
| `zoom` | 2 (1 / 0 / 0 / 1) | 2 / 0 | dev/viewer | missing | netherreign/src/viewer/views/audio.ts:394 |
| `border-width` | 2 (0 / 1 / 1 / 0) | 2 / 0 | game | present | nova-roma/src/ui/pixel.ts:600 |
| `scrollbar-color` | 2 (0 / 1 / 0 / 1) | 2 / 0 | game | present | nova-roma/src/ui/styles.ts:22 |
| `clip-path` | 2 (0 / 1 / 0 / 1) | 2 / 0 | game | present | nova-roma/src/ui/styles.ts:22 |
| `object-position` | 2 (0 / 1 / 0 / 1) | 2 / 0 | game | present | delvehold/src/ui/windows/expedition.ts:14 |
| `stroke-linejoin` | 2 (0 / 0 / 2 / 0) | 2 / 0 | game | missing | darker-below/src/ui/hud/hud.css |
| `grid-auto-rows` | 2 (0 / 0 / 0 / 2) | 2 / 0 | game | present | delvehold/src/ui/build.ts:9 |
| `justify-self` | 1 (1 / 0 / 0 / 0) | 1 / 0 | game | present | netherreign/src/ui/theme.ts:107 |
| `border-bottom-right-radius` | 1 (1 / 0 / 0 / 0) | 1 / 0 | game | present | netherreign/src/ui/theme.ts:107 |
| `word-break` | 1 (1 / 0 / 0 / 0) | 1 / 0 | dev/viewer | present | netherreign/src/viewer/views/icons.ts:25 |
| `container` | 1 (0 / 1 / 0 / 0) | 1 / 0 | game | present | nova-roma/src/ui/slots.ts:23 |
| `caret-color` | 1 (0 / 1 / 0 / 0) | 1 / 0 | game | present | nova-roma/src/ui/styles.ts:22 |
| `grid-template-rows` | 1 (0 / 0 / 1 / 0) | 1 / 0 | game | present | darker-below/src/ui/styles/inv.ts:5 |
| `column-gap` | 1 (0 / 0 / 1 / 0) | 1 / 0 | game | present | darker-below/src/ui/styles/inv.ts:5 |
| `row-gap` | 1 (0 / 0 / 1 / 0) | 1 / 0 | game | present | darker-below/src/ui/styles/inv.ts:5 |
| `animation-duration` | 1 (0 / 0 / 1 / 0) | 1 / 0 | game | present | darker-below/src/ui/styles/screens.ts:3 |
| `animation-direction` | 1 (0 / 0 / 1 / 0) | 1 / 0 | game | present | darker-below/src/ui/styles/screens.ts:3 |
| `border-left-style` | 1 (0 / 0 / 1 / 0) | 1 / 0 | game | present | darker-below/src/ui/styles/lobby.ts:3 |
| `border-collapse` | 1 (0 / 0 / 1 / 0) | 1 / 0 | game | present | darker-below/src/ui/styles/lobby.ts:3 |
| `contain` | 1 (0 / 0 / 1 / 0) | 1 / 0 | game | accepted-but-ignored | darker-below/src/ui/hud/hud.css |
| `mask-image` | 1 (0 / 0 / 1 / 0) | 1 / 0 | game | present | darker-below/src/ui/hud/hud.css |
| `transform-box` | 1 (0 / 0 / 1 / 0) | 1 / 0 | game | missing | darker-below/src/ui/hud/hud.css |

| CSS feature | uses (N/NR/DB/DH) | role | engine (string probe) | example |
|---|---|---|---|---|
| `var()` | 1272 (180 / 98 / 827 / 167) | game | present | netherreign/src/ui/theme.ts:107 |
| `rgb()/rgba()` | 727 (99 / 18 / 526 / 84) | game | present | netherreign/src/ui/theme.ts:107 |
| `calc()` | 261 (9 / 24 / 216 / 12) | game | present | netherreign/src/ui/theme.ts:107 |
| `linear-gradient()` | 199 (31 / 1 / 120 / 47) | game | present | netherreign/src/ui/theme.ts:107 |
| `:hover` | 134 (32 / 28 / 39 / 35) | game | present | netherreign/src/ui/theme.ts:107 |
| `translate*()` | 109 (13 / 34 / 57 / 5) | game | present | netherreign/src/ui/theme.ts:107 |
| `radial-gradient()` | 73 (11 / 0 / 59 / 3) | game | present | netherreign/src/ui/theme.ts:107 |
| `child combinator >` | 72 (25 / 5 / 5 / 37) | game | unchecked | netherreign/src/ui/theme.ts:107 |
| `::after` | 63 (11 / 4 / 30 / 18) | game | present | netherreign/src/ui/theme.ts:107 |
| `!important` | 61 (2 / 25 / 9 / 25) | game | present | netherreign/src/ui/theme.ts:107 |
| `::before` | 61 (8 / 3 / 24 / 26) | game | present | netherreign/src/ui/theme.ts:107 |
| `@keyframes` | 50 (6 / 8 / 32 / 4) | game | present | netherreign/src/ui/theme.ts:107 |
| `drop-shadow()` | 50 (6 / 6 / 37 / 1) | game | present | netherreign/src/ui/theme.ts:107 |
| `color-mix()` | 49 (0 / 0 / 49 / 0) | game | present | darker-below/src/ui/styles/base.ts:5 |
| `rotate*()` | 43 (3 / 2 / 25 / 13) | game | present | netherreign/src/ui/theme.ts:107 |
| `scale*()` | 42 (3 / 2 / 25 / 12) | game | present | netherreign/src/ui/theme.ts:107 |
| `repeat() (grid)` | 28 (7 / 3 / 7 / 11) | game | present | netherreign/src/ui/theme.ts:107 |
| `attribute selector [x]` | 27 (4 / 1 / 20 / 2) | game | unchecked | netherreign/src/ui/theme.ts:107 |
| `min()/max()/clamp()` | 23 (6 / 3 / 14 / 0) | game | present | netherreign/src/ui/theme.ts:107 |
| `:disabled` | 23 (8 / 6 / 8 / 1) | game | present | netherreign/src/ui/theme.ts:107 |
| `steps()` | 20 (0 / 19 / 1 / 0) | game | present | nova-roma/src/ui/styles.ts:22 |
| `:not()` | 19 (6 / 5 / 6 / 2) | game | present | netherreign/src/ui/theme.ts:107 |
| `::-webkit-scrollbar` | 18 (4 / 4 / 7 / 3) | game | missing | netherreign/src/ui/theme.ts:107 |
| `repeating-*-gradient()` | 18 (0 / 0 / 3 / 15) | game | present | darker-below/src/viewer/views/icons.ts:95 |
| `:first-child` | 8 (1 / 4 / 3 / 0) | game | present | netherreign/src/ui/theme.ts:107 |
| `:nth-child()` | 8 (3 / 0 / 0 / 5) | game | present | netherreign/src/ui/theme.ts:107 |
| `conic-gradient()` | 6 (1 / 0 / 3 / 2) | game | present | netherreign/src/ui/theme.ts:107 |
| `:active` | 6 (1 / 2 / 2 / 1) | game | present | netherreign/src/ui/theme.ts:107 |
| `sibling combinators + ~` | 6 (2 / 2 / 2 / 0) | game | unchecked | netherreign/src/ui/theme.ts:107 |
| `@font-face` | 6 (0 / 0 / 0 / 6) | dev/viewer | present | delvehold/src/viewer/views/port_ui.ts:15 |
| `url()` | 5 (0 / 5 / 0 / 0) | game | present | nova-roma/src/ui/pixel.ts:600 |
| `blur()` | 5 (0 / 0 / 5 / 0) | game | present | darker-below/src/ui/styles/base.ts:5 |
| `cubic-bezier()` | 4 (1 / 0 / 3 / 0) | game | present | netherreign/src/ui/theme.ts:107 |
| `:focus` | 4 (1 / 1 / 1 / 1) | game | present | netherreign/src/ui/theme.ts:107 |
| `:last-child` | 4 (2 / 0 / 2 / 0) | game | present | netherreign/src/ui/theme.ts:107 |
| `minmax()` | 4 (1 / 0 / 1 / 2) | dev/viewer | present | netherreign/src/viewer/views/audio.ts:135 |
| `:empty` | 4 (0 / 0 / 3 / 1) | game | present | darker-below/src/ui/hud/hud.css |
| `:where()` | 2 (0 / 2 / 0 / 0) | game | present | nova-roma/src/ui/styles.ts:22 |
| `:checked` | 2 (0 / 0 / 2 / 0) | game | present | darker-below/src/ui/styles/base.ts:5 |
| `::placeholder` | 1 (0 / 0 / 1 / 0) | game | present | darker-below/src/ui/styles/base.ts:5 |
| `:root` | 1 (0 / 0 / 1 / 0) | game | present | darker-below/src/ui/theme.css |

## three shader chunks referenced from strings (`#include <…>` in onBeforeCompile / ShaderMaterial code)

| chunk | uses (N/NR/DB/DH) | engine (ShaderChunks.g.cs) |
|---|---|---|
| `common` | 102 (35 / 33 / 20 / 14) | present |
| `emissivemap_fragment` | 62 (16 / 28 / 14 / 4) | present |
| `begin_vertex` | 53 (15 / 24 / 8 / 6) | present |
| `color_fragment` | 22 (9 / 11 / 2 / 0) | present |
| `map_fragment` | 16 (5 / 5 / 3 / 3) | present |
| `project_vertex` | 9 (6 / 1 / 0 / 2) | present |
| `roughnessmap_fragment` | 8 (2 / 3 / 3 / 0) | present |
| `normal_fragment_maps` | 8 (0 / 5 / 3 / 0) | present |
| `uv_vertex` | 8 (0 / 4 / 2 / 2) | present |
| `alphatest_fragment` | 8 (0 / 0 / 6 / 2) | present |
| `tonemapping_fragment` | 7 (1 / 3 / 1 / 2) | present |
| `colorspace_fragment` | 7 (1 / 3 / 1 / 2) | present |
| `worldpos_vertex` | 6 (0 / 6 / 0 / 0) | present |
| `lights_fragment_begin` | 4 (2 / 0 / 0 / 2) | present |
| `skinning_pars_vertex` | 2 (1 / 1 / 0 / 0) | present |
| `skinbase_vertex` | 2 (1 / 1 / 0 / 0) | present |
| `beginnormal_vertex` | 2 (1 / 1 / 0 / 0) | present |
| `skinning_vertex` | 2 (1 / 1 / 0 / 0) | present |
| `metalnessmap_fragment` | 2 (2 / 0 / 0 / 0) | present |
| `normal_fragment_begin` | 2 (0 / 2 / 0 / 0) | present |
| `opaque_fragment` | 2 (0 / 0 / 2 / 0) | present |
| `skinnormal_vertex` | 1 (1 / 0 / 0 / 0) | present |
| `defaultnormal_vertex` | 1 (1 / 0 / 0 / 0) | present |

## Build-tool features, npm packages, Node-only code

| feature | occurrences | games | roles | details (count) |
|---|---:|---|---|---|
| three addon import | 109 | netherreign, nova-roma, darker-below, delvehold | game, viewer | three/examples/jsm/utils/BufferGeometryUtils.js ×46; three/examples/jsm/geometries/RoundedBoxGeometry.js ×22; three/examples/jsm/postprocessing/UnrealBloomPass.js ×7; three/examples/jsm/environments/RoomEnvironment.js ×7; three/examples/jsm/postprocessing/OutputPass.js ×5; three/examples/jsm/controls/OrbitControls.js ×4; three/examples/jsm/exporters/GLTFExporter.js ×4; three/examples/jsm/postprocessing/EffectComposer.js ×4; three/examples/jsm/postprocessing/RenderPass.js ×4; three/examples/jsm/postprocessing/Pass.js ×2; three/examples/jsm/geometries/ConvexGeometry.js ×2; three/examples/jsm/math/SimplexNoise.js; three/examples/jsm/postprocessing/ShaderPass.js |
| HTML <link> to external resource | 15 | netherreign, nova-roma, darker-below, delvehold | game, dev | index.html: https://fonts.googleapis.com/css2 ×4; viewer.html: https://fonts.googleapis.com/css2 ×3; index.html: https://fonts.googleapis.com ×3; index.html: https://fonts.gstatic.com ×3; viewer.html: https://fonts.googleapis.com; viewer.html: https://fonts.gstatic.com |
| dynamic import() | 11 | netherreign, darker-below, delvehold | viewer, game | ./demonic_overlord; ../../models/demonic/skull; ../../models/demonic/mats; ../../models/nature; ../models/items/index; ../models/creatures; ../../models/props; ../../models/items/index; ../../vfx/atlas; ../colony/index; ./vfx |
| HTML inline <style> | 11 | netherreign, nova-roma, darker-below, delvehold | dev, game | dev.html (1863 chars) ×4; index.html (66 chars) ×2; index.html (226 chars); viewer.html (652 chars); viewer.html (538 chars); viewer.html (520 chars); viewer.html (550 chars) |
| HTML entry script | 8 | netherreign, nova-roma, darker-below, delvehold | game, dev | index.html: /src/main.ts ×4; viewer.html: /src/viewer/main.ts ×4 |
| import.meta.glob | 5 | netherreign, nova-roma, darker-below, delvehold | viewer, game |  ×5 |
| CSS import | 5 | darker-below | game, viewer | ./hud.css; ./theme.css; ./ui/theme.css; ./main.css; ../../ui/theme.css |
| CSS file | 3 | darker-below | game | src/main.css; src/ui/hud/hud.css; src/ui/theme.css |
| import.meta.url | 2 | netherreign, delvehold | game |  ×2 |
| Node-only script in src/ | 2 | netherreign, nova-roma | viewer | src/viewer/views/port_ui_fonts.mjs (imports: playwright-core, fs, path) ×2 |
| import.meta.env | 1 | darker-below | game |  |

**`scripts/` (excluded from the survey; Node-only tooling):**

| game | files | non-relative imports |
|---|---:|---|
| netherreign | 49 | /src/game/combat.ts, /src/game/spawn.ts, /src/game/status.ts, /src/sim/social/index.ts, fs, path, playwright-core |
| nova-roma | 9 | /src/data/creatures.ts, fs, path, playwright-core |
| darker-below | 8 | /src/game/combat.ts, fs, path, playwright-core, vite |
| delvehold | 38 | /src/audio/index.ts, /src/data/buildables.ts, /src/data/events.ts, /src/data/monsters.ts, /src/data/nature.ts, /src/data/regions.ts, /src/data/skills.ts, /src/game/combat.ts, /src/game/spawn.ts, /src/game/status.ts, /src/sim/combat/ctx.ts, /src/sim/expedition/dungeon.ts, /src/vfx/index.ts, /src/world/chunk.ts, child_process, fs, path, playwright-core, zlib |

Typed build/npm/Node members:

- `ImportMeta.url` (build, property) 2 uses — netherreign/src/audio/bank.ts:67

## ES built-ins (language core, not engine; FYI)

280 distinct ES library members, 92102 uses. Top 60:

`Math` 28528 · `Array.push` 5449 · `Math.sin` 5070 · `Math.PI` 3996 · `Math.max` 3950 · `Array.length` 3742 · `Math.cos` 2908 · `Math.min` 2660 · `Math.floor` 2468 · `Float32Array` 2187 · `Math.abs` 1742 · `Array.map` 1733 · `Record` 1588 · `Math.round` 1552 · `Map.get` 1388 · `Math.hypot` 989 · `Array.filter` 900 · `Map.set` 827 · `Math.pow` 798 · `Float32Array.constructor` 764 · `Map` 727 · `Map.constructor` 674 · `Number.toFixed` 635 · `Object` 624 · `Array.forEach` 615 · `Array.includes` 530 · `Set.has` 504 · `Map.values` 463 · `Math.exp` 452 · `Uint8Array` 437 · `Math.random` 437 · `Set` 430 · `Math.sqrt` 419 · `Array.find` 408 · `Set.constructor` 397 · `Float32Array.length` 388 · `Math.atan2` 387 · `Math.ceil` 321 · `String` 321 · `String.replace` 317 · `Set.add` 313 · `Array.some` 313 · `Array.join` 304 · `(global).Infinity` 292 · `Partial` 290 · `Array` 288 · `Array.slice` 269 · `ObjectConstructor.keys` 261 · `Uint8Array.constructor` 259 · `Array.sort` 248 · `String.startsWith` 215 · `String.split` 190 · `ObjectConstructor.entries` 181 · `String.slice` 160 · `Promise` 156 · `ArrayConstructor.from` 156 · `RegExp.test` 152 · `Map.has` 133 · `Int32Array` 132 · `Array.indexOf` 129
