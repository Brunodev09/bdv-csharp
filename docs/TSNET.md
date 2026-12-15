# tsnet — TypeScript games compiled to C# for BdvEngine

tsnet compiles ordinary TypeScript (the kind an LLM writes for three.js / Canvas2D / DOM games) into C# that runs
natively inside BdvEngine — statically typed, no JS VM. The model is Unity's old UnityScript: JS syntax, .NET
semantics where they agree, a small runtime (`BdvEngine.Js`) where they don't.

**Phase 1 (§1–9): the language core, the runtime, and the proof on real game code.**
**Phase 2 (§10): whole web games** — three.js → `BdvEngine.Three`, DOM / CSS / Canvas2D / Web Audio → the engine's web
APIs, Vite asset semantics, workers, dynamic import — run unmodified by `tsnet run` in the engine's web host.
**Phase 3 (§10.4b): Delvehold and Rocket Shop** — code with TypeScript errors, typed-array views across element types,
`Object.defineProperty` accessors, `Proxy`, generic function values, the global object, classes extending engine classes.
**Fold of the Lamb and Dive or Die (§10.11)** — played with scripted keyboard and mouse input against Chrome
(`start=ready`, a virtual AudioContext clock, virtual timers); the game state the input produces is compared.
**Phase 5 (§11): script projects** — TypeScript scripts in engine projects (`scripts/**/*.ts` next to C# scripts) compile
to engine script classes against the native engine API (`bdv.d.ts`), with hot reload, the editor and C# interop.
**Graceful gaps (§12)** — what the engine or the runtime lacks (a member, an overload, a conversion, a built-in) no longer
fails the build: it compiles to a dynamic path with JS semantics, is a warning at compile time and is logged the first
time it runs (the editor's Console → Gaps, the F12 overlay console, `/status`, a summary on exit). `--strict` refuses them.
**Web projects (§13)** — a web game imported as an engine project (`tools/bdv import`, `project.json` `"kind": "web"`):
`dotnet build`, `tools/bdv run` and the editor compile it through tsnet; a save reloads the page (the editor's three.js
bridge and Elements view: docs/EDITOR.md *Web games*).
**MALLEUS (§10.12)** — an open-world three.js game with module Web Workers, IndexedDB in workers, SunLight cascades,
ShaderLib patches, 3D render targets and an npm package's WebAssembly (meshoptimizer, run by the engine's own WASM compiler)
runs unmodified on both backends, played against Chrome (`check_tsnet_web` part 11).
**Failure and transition flows (§14)** — the eight games played natively through death, game over, the end of a day,
the end of a run and save → reload → load, against Chrome (`check_tsnet_web` part 10).

```
tools/tsnet/tsnet build <ts project dir | tsconfig.json | file.ts> --out <dir> [--namespace X] [--entry file.ts] [--no-lines]
node tools/tsnet/test.mjs [filter]                    # differential suite: Node vs compiled C#, byte for byte
node tools/tsnet/proof/netherreign/run.mjs [--days N] [--detail-from H]   # Netherreign: Node vs compiled C# traces
node tools/tsnet/proof/netherreign/bench.mjs [--days N] [--runs R]          # Netherreign benchmark (§9.8)
dotnet run tools/check_tsnet.cs                       # the gate (both of the above) → "TSNET PASS"
tools/tsnet/tsnet run <vite game dir> [--strict] [--gaps-report g.json] [--shot x.png …] [--runtime-report r.json] [--status-port N] [-- app args]   # phase 2 (§10, §12)
dotnet run tools/check_tsnet_web.cs                   # the phase 2 gate → "TSNET WEB PASS"
tools/tsnet/tsnet scripts <engine project> [--namespace X] [--csharp-api auto|file] [--msbuild]   # phase 5: TS scripts → obj/tsnet/*.cs (§11)
tools/tsnet/tsnet dts [--check]                       # regenerate tools/tsnet/lib/bdv.d.ts from the engine (§11.1)
tools/tsnet/tsnet serve                               # script and web project builds over stdin / stdout (the live host)
tools/tsnet/tsnet import <web game dir> [--name N] [--into dir] [--copy | --in-place] [--args "…"]   # a web project (§13)
tools/tsnet/tsnet webproject <engine project dir> [--out dir] [--msbuild] [--strict]   # one web project build (dotnet build)
dotnet run tools/check_webproject.cs [-- --webgpu]    # the web project gate → "WEB PROJECT GATE PASS"
dotnet run tools/check_tsscripts.cs                   # the phase 5 gate → "TSSCRIPTS PASS"
```

## 1. Pipeline

1. **Load + type-check** the project with the TypeScript 5.9 compiler API (vendored in `tools/tsnet/node_modules`,
   strict mode). TS errors stop `tsnet build` (unless `--allow-ts-errors`); `tsnet run` compiles through them like Vite
   (§10, `--strict` refuses). Projects without a tsconfig get ES2023 + `tools/tsnet/lib/env.d.ts`
   (console, timers, performance, structuredClone).
2. **ES-module order.** Every file is transpiled exactly the way Node runs it (`ts.transpileModule`, which also
   decides which imports are type-only and elided); the surviving imports give the dependency graph, and a depth-first
   post-order walk from the entry gives the ESM evaluation order.
3. **Emit one C# file per module** (`game/world.ts` → `game.world.cs`, namespace `<Root>.game.world`):
   * a static class `__Module` with the module's top-level `let/const` as static fields, its functions as static
     methods, and `__init()` holding the top-level statements in source order;
   * the module's classes and enums as C# types in that namespace;
   * `game.world.__types.cs`: the interfaces / literal classes / union interfaces synthesised for the shapes first met
     in that module; `game.world.__exports.cs`: the export table when the module is used as a namespace object.
   Every statement carries `#line N "file.ts"`, so C# compiler errors, exception stack traces and the editor's
   "created at file:line" point at the TypeScript.
4. **Whole-program type decisions** (`finalize.ts`, after all bodies are emitted): which interfaces become C#
   interfaces vs sealed classes, which classes must implement which interfaces (structural typing), the generated
   literal classes, `IJsObject` members. Type references in the emitted text are tokens resolved at the very end.
5. **`__program.cs`**: `__Program.Init()` calls every module's `__init()` in ESM order; `Main()` = `Init()` then
   `JsEventLoop.Run()`; `Entries[file]` evaluates one entry's dependency closure (test runners).
6. **`tsnet-report.json`**: errors, dynamic fallbacks and known deviations, each with `file:line:col`.

The runner (`tools/tsnet/runner`) compiles the generated C# in memory with Roslyn (the SDK's copy) against
BdvEngine and runs it — the same path the engine's live host uses. `--emit out.dll` also saves the assembly,
`--emit-only out.dll` only compiles and saves it, and `TsnetRunner out.dll` runs a saved assembly in a fresh process
(how the Netherreign proof and benchmark run, §9.6).

## 2. Type mapping

| TypeScript | C# |
|---|---|
| `number`, numeric literals / enums | `double` — or `int` where the compiler proves (or guards at run time) that a value is always an int32 integer (§9) |
| `string`, string literal types, template literal types, string enums | `string` |
| `boolean` | `bool` |
| `T \| undefined`, `T \| null`, `x?: T` (T a value type) | `T?` (`Nullable<T>`) |
| `T \| undefined` for an unconstrained type parameter | `object` (boxed: a `T = number` instantiation can still hold undefined) |
| reference types with null / undefined | the same type (C# null) |
| `T[]`, `readonly T[]`, `Array<T>` | `JsArray<T>` |
| tuples `[A, B]` | `JsArray<U>`, U = the common element type (`object` when they differ); literal indices cast back |
| `Map<K,V>` / `Set<T>` | `BdvEngine.Three.JsMap<K,V>` / `JsSet<T>` (insertion order, JS-exact iteration while mutating) |
| `Record<K,V>`, `{ [k: string]: V }`, index-only interfaces, `Partial<Record<…>>` | `JsRecord<V>` (JS key order: integer-like keys ascending, then insertion order) |
| interface / object type alias / anonymous object type | C# interface `IFoo` + literal class `Foo_Lit`, **or** a sealed class `Foo` when nothing else implements it (no interface dispatch) |
| class | class (fields, constructor, methods, get/set properties, statics, abstract, generics) |
| union of classes / interfaces (`A \| B`, discriminated unions) | a generated union interface with the common members; constituents implement it; narrowing (`kind ===`, `instanceof`, `in`) emits casts at the narrowed use sites |
| function types | `Func<…>` / `Action<…>` |
| generics | C# generics; a type parameter constrained to a primitive or an array type is erased to it; one constrained to an object shape gets a `where T : IShape` constraint (and the shape stays an interface) — unless strings/arrays satisfy the constraint (`T extends { length: number }`): then T is unconstrained and its members are read dynamically; `T extends { length: number; [i: number]: number }` → `IJsNumArray`. `implements Cmp<Version>` keeps its type arguments |
| `Promise<T>` | `JsPromise<T>` (async methods via a custom async builder) |
| `Iterator/Iterable/Generator<T>` | `JsIterator<T>`; `IteratorResult<T, R>` → `JsIterResult<T>` (the return value travels boxed) |
| a class with `[Symbol.iterator]()` | the class implements `IEnumerable<T>` (`for…of`, spread, `Array.from`, destructuring) |
| `Error` and subclasses | `JsError`, `JsError.TypeError`, … (a `class E extends Error` derives from `JsError`) |
| `RegExp`, match arrays | `JsRegExp`, `JsRegExpMatch` (a `JsArray<string>` with `index/input/groups`) |
| typed arrays | `BdvEngine.Three.Float32Array` & co. |
| `any`, `unknown`, `object`, unions of unrelated primitives | `object` — **the dynamic fallback** (§5) |

**Structural typing.** Every place a value of one type flows into another (assignment, argument, return, property
initialiser, array element…) goes through the emitter's `conv`. When a class or interface flows into an interface it
does not nominally implement, an edge is recorded; after all modules are emitted the source type gets the interface
added, with explicit implementations that convert member types where they differ. Interfaces with no incoming edge
become sealed classes. Assignment of an object literal to a class type is rejected (use `new`).

**Object literals** are created as the contextual interface's literal class (for a union, the constituent the literal
satisfies). Key order follows the literal (an `__ko` order table when it differs from declaration order); optional
members absent from the literal are skipped by `Object.keys`/JSON/console.log. Members reached through an index
signature (`interface M { a?: number; [k: string]: unknown }`) live in an `__ext` dictionary.

**Literal methods** are own enumerable properties (listed by `Object.keys`, skipped by JSON as functions); a
literal's `toString`/`valueOf`/`toJSON` methods are honoured by string conversion, `ToPrimitive` and `JSON.stringify`.
A materialised copy of a dynamic object (`json as Foo`) keeps the keys Foo does not declare and the source's key order.

**Namespace objects.** A module-level `const X = { f() {…}, g: (…) => …, K: 1 }` that is only ever used as
`X.member` (whole-program check) becomes a nested static class: direct calls, and generic members work.

## 3. Statements and expressions

* **Numbers.** Arithmetic is `double`, except where integer inference (§9) proves int32 values — then it is C# `int`
  arithmetic with identical results. Bitwise operators go through `Js.ToInt32/ToUint32` (`Js.BitOr`, `Js.Ushr`…)
  with exact JS wrapping; `%` is IEEE fmod like JS; `**` is the V8-exact `JsMath.pow`; `Math.*` → `BdvEngine.Three.JsMath`
  (V8-exact transcendentals, `round` = V8's).
* **Strings.** C# strings are UTF-16 like JS: indices, lengths, surrogate pairs and comparisons (`string.CompareOrdinal`)
  match. `+` and template literals format numbers with JS's `Number::toString` (shortest round-trip; exponent form
  outside [1e-7, 1e21)); `${x}` of a `T | null` prints `null`, of `T | undefined` prints `undefined`.
* **Truthiness / `&&` / `||` / `??`** keep JS semantics, including value-returning `a || b` (pattern variables keep
  each operand evaluated once). Optional chains `a?.b.c(d)?.[e]` short-circuit the whole chain.
* **Equality.** `===` by static type: numbers/strings/bools by value, objects by reference; mixed or dynamic operands
  use `Js.StrictEquals` / `Js.LooseEquals`.
* **Closures** capture by reference (C# lambdas). A `for (let …)` whose variable is captured by a closure gets a
  fresh binding per iteration, with JS's copy-then-increment order.
* **switch** with constant cases becomes a C# `switch` (fallthrough via `goto case`); non-constant cases a goto chain.
  Labelled `break/continue` become `goto`.
* **Destructuring** (declarations, parameters, assignments, `for…of`), defaults, rest, spread (arrays, calls,
  objects), `??=`, `||=`, `&&=`, getters/setters, `instanceof`, `in`, `delete`, `typeof`, comma, `void`.
* **Functions.** Optional / default parameters are nullable C# parameters with the default applied on entry
  (`undefined` triggers it, like JS); rest parameters are `JsArray<T>`; overloads emit the implementation. Generic
  calls get explicit C# type arguments from the checker. `const f = <T>(…) => …` inside a function becomes a generic
  local function.
* **Classes.** Field initialisers run after the base constructor, then parameter properties, then the body — JS's
  order. Methods are virtual only when overridden somewhere (whole program); leaf classes are `sealed`. An override
  whose TS signature differs keeps the base's C# signature and converts.
* **Modules.** Imports resolve to `global::<ns>.__Module.member`; live bindings work because module variables are
  static fields. `import * as ns` used as a value becomes a `JsModuleRef` over a generated export table
  (`<module>.__exports.cs`: every exported value by name, re-exports included — `ns[name]` soft links work).
* **Errors.** `throw new Error(m)` throws `JsError`; throwing a non-Error wraps it in `JsThrown`; `catch (e)` binds
  `Js.Caught(ex)` (the thrown JS value; .NET runtime exceptions become `TypeError`/`RangeError`).
* **Async.** `async function` → C# `async JsPromise<T>` using `JsPromiseBuilder<T>`; `await` always yields one microtask
  (V8's await); `return promise` adopts it through a NewPromiseResolveThenableJob like JS. Promise reactions run on
  `JsEventLoop`'s microtask queue; timers (`setTimeout/setInterval/requestAnimationFrame`) on `JsTimers` (virtual time
  in tests; `JsEventLoop.Frame(dtMs)` from the engine loop). TS promise types are covariant, C# ones are not: a
  `JsPromise<A>` seen as `JsPromise<B>` is a view that settles in the same reaction slot (no extra tick).
  `Promise.all/race/allSettled/any` over mixed arrays, `AggregateError` with `errors`.
* **Generators** have JS's full semantics. A generator whose yields are plain `yield x;` statements outside try / catch
  compiles to a C# iterator method wrapped in `JsIterator<T>`. Every other one is a **coroutine** (`JsGenCo<T>`): the body
  is a C# `async` lambda (task-like `JsGenTask`, driven synchronously) and each `yield` awaits the generator object.
  That gives `yield` as a value anywhere in an expression (what `next(v)` sent), `yield*` forwarding next / throw / return
  to the inner iterator and evaluating to its return value, `throw(e)` raised at the suspended yield (catch blocks see it)
  and `return(v)` finishing there (only finally blocks run: `JsGenReturn`, which compiled catch clauses let through;
  without an enclosing finally the body is just abandoned). Re-entering a running generator is a TypeError. `function*`
  expressions and generator methods of object literals are coroutines. `return x` sets the final
  `{ value: x, done: true }`; leaving a `for…of` early closes the generator (its `finally` blocks run), destructuring
  takes only the elements it needs, like JS's IteratorClose.
* **Async generators and `for await`.** `async function*` (functions, methods, object-literal methods, expressions) is a
  `JsAsyncGen<T>`: `next(v)` / `return(v)` / `throw(e)` return promises, queued and settled in order; the body awaits
  promises like any async function and awaits the generator at each `yield`. `for await (x of src)` walks async
  generators, objects with `[Symbol.asyncIterator]()` and sync iterables of promises (`JsAsyncIter.Of`); leaving the
  loop early calls `return()` (the generator's finally blocks run).
* **try / finally.** `return`, `break` and `continue` inside `finally` override how the try completed (the pending
  return value or exception is dropped, like JS); catch bindings can be destructured (`catch ({ message })`).
* **Classes in functions and class expressions.** A class declared in a function body, or a class expression evaluated
  at run time (`return class extends Base { … }` from a factory), is compiled once as a module-level C# class plus a
  class value (`N__Class : JsClassValue`) made at each evaluation: each evaluation is a new class (its own identity,
  `instanceof`, statics), and methods see the locals of the call that made it (captured locals live in an environment
  object per call). A module-level `const X = class { … }` is simply class X. A static method's `this` is the class it
  was called on (`new this()`, `this.name`, statics through `this` in inherited static methods); a static written
  through a subclass (`Sub.count++`) becomes the subclass's own property, the base keeps its value (`JsStatics`).
* **Object literals as class types** (structural typing: `const p: Point = { x: 1, y: 2 }`, `len({ x: 3, y: 4 })`,
  `{ … } as unknown as C`): an instance of the class's `__Duck` subclass over the literal — typed code reads its fields,
  methods call the literal's functions (their `this` is the duck), and it is still a plain object: `instanceof Point`
  is false, `constructor` is `Object`, `Object.keys` / `in` / `console.log` see the literal's keys.
* **Iteration protocols in object literals.** `[Symbol.iterator]()` / `*[Symbol.iterator]()` members (and
  `[Symbol.asyncIterator]`) make a literal iterable for spread, `for…of`, `Array.from`, destructuring; `this` in them is
  the literal.
* **Generic spreads.** `{ ...o }` typed by a type parameter copies the runtime object (same class, every own key),
  extra members included.
* **Callable objects.** Functions with properties (`interface Fn { (x: number): number; calls: number }`,
  `Object.assign(fn, { … })`) are delegates whose properties live in an expando table that follows the function
  through adaptations (`JsExpando.Share`); variadic generic wrappers (`(...a: A) => R`) keep their rest parameters.
* **Built-ins as values.** `Math`, `JSON` and `console` are objects (`JsBuiltinNs`: `[Math, JSON]`, `use(console)`,
  `const m: typeof Math = Math`); `Object`, `Array`, `Map`, `Set`, `Date`, `RegExp`, `Promise` and the Error
  constructors are constructor values (`JsBuiltinCtor`: `x.constructor === Object`, `new (c ? Map : Set)()`,
  `instanceof` through a value); `Object.prototype.toString.call(v)` gives `[object Array]`, `[object Math]` ….
  A function with a rest parameter called through a dynamic value gets its arguments packed (`[JsRest]` on lambdas and
  literal methods).
* **Enums** may have computed members (`X = 'x'.length`, `Y = X + 10`, `Z = f()`): numbers evaluated with the module's
  code at the enum's position, in order; the reverse mapping and the enum object follow. An enum declared in a function
  is a module-level class whose computed members are evaluated where the declaration runs.
* **Symbols.** `Symbol(desc)` / `Symbol.for` / `keyFor` / `description` (`JsSymbol`); a symbol is a property key of its
  own (`JsSymbol.Key`): records, dynamic objects, class instances (`[KEY] = v`, `[KEY]() {}` members) and literals hold
  symbol-keyed properties that Object.keys / for…in / JSON skip and spread / Object.assign / getOwnPropertySymbols /
  Reflect.ownKeys see. Well-known symbols: `[Symbol.toPrimitive](hint)` (number / string / default conversions),
  `[Symbol.toStringTag]` (`Object.prototype.toString`, console), `static [Symbol.hasInstance]` (instanceof),
  `[Symbol.iterator]` / `[Symbol.asyncIterator]`.
* **Top-level await.** A module that awaits at top level — or imports one that does — evaluates asynchronously
  (`__evaluate` → a promise, `JsTla`): it runs once its async dependencies have finished, modules that do not depend on
  it are not held up, `import()` of it resolves after its evaluation, `for await` works at top level.
* **`arguments`** (the arguments as passed, before defaults apply; arrow functions see their function's), and
  `Array.prototype.m.call(arrayLike, …)` / `[].m.call(…)`.
* **`this` in `function`s** that are not bound at compile time: the receiver of the call — `o.f()` on a dynamic object,
  `f.call(x)` / `apply` / `bind`, a thisArg (`xs.forEach(function … , ctx)`), the element of `addEventListener` —
  through `JsThis`; a plain call gets undefined, like strict-mode JS. `new.target` is the class being constructed.
* **Prototypes.** `C.prototype` / `Object.prototype` … are `JsProto` objects (one per class: identity, `constructor`);
  `Object.getPrototypeOf` (class instances, plain objects, arrays, classes — the base class), `Object.create(proto,
  props)` and `Object.setPrototypeOf` (a link: reads the object misses go to the prototype; the custom-error idiom
  `Object.setPrototypeOf(this, E.prototype)` is a no-op).
* **`Reflect.*`** and `Object.getOwnPropertyDescriptor`; property attributes from `Object.defineProperty`
  (`enumerable: false` hides a key, `writable: false` refuses dynamic writes, descriptors report them).
* **Thenables** (objects with a `then` method) are adopted by `await`, `Promise.resolve`, async returns and
  then-callbacks (NewPromiseResolveThenableJob).
* **Namespaces.** `namespace NS { … }` (nested, dotted, merged with functions / classes / enums): the declarations are
  module-level members named `NS__x`, the statements run with the module's code, `NS.x` reads them directly, a namespace
  used as a value is an object of its exported members.
* **Classes** may have index signatures (keys beyond the declared members live beside the instance), may be generic
  when declared in a function (`N<object, …>` instances: the type arguments are erased), and may be **mixins** —
  `function F(Base) { return class extends Base { … } }`: the mixin's body is compiled once per base class the program
  applies it to (`Named(Entity)`, `class Player extends Ticking(Named(Entity))`) as a real subclass `Named_Entity :
  Entity` (virtual dispatch, `super`, instanceof); running F returns the class compiled for its argument (`JsMixins`).
  `constructor(...args) { super(...args); }` takes the base constructor's parameters.
* An array (or string) spread into an object literal spreads its indices.
* **Conversions.** String `+` uses ToPrimitive (`valueOf` first), templates and `String()` use `toString`;
  `Number(x)`/relational operators call `valueOf`. `typeof (x as T)` looks through the assertion.

## 4. Runtime (`src/BdvEngine/Js`)

| File | What |
|---|---|
| `Js.cs` | truthiness, `StrictEquals/LooseEquals/SameValueZero`, `TypeOf`, `ToNumber/ToStr`, `ToInt32/ToUint32`, bit ops, `IJsObject`, `IJsNumArray` |
| `JsArray.cs` | `JsArray<T>`: all Array methods, JS index semantics (reads past the end → `Missing`: default, NaN for double), settable `length`, live iteration; `JsArrayN` (null-aware reads for value types) |
| `JsSort*.cs` | V8's `Array.prototype.sort` call for call: Node 25 / V8 14 (binary insertion < 8 elements, TimSort) — verified against Node with random comparators; also Chrome's newer powersort variant |
| `JsRecord.cs` | `JsRecord<V>` (JS objects as dictionaries, JS key order), `JsObject` (dynamic objects; accessor properties as `JsAccessor` slots) |
| `JsNumber.cs` | `String(x)`, `toFixed/toPrecision/toExponential` (exact, BigInteger), `toString(radix)` (V8's algorithm), `Number()/parseInt/parseFloat` |
| `JsStr.cs` | String.prototype with JS argument semantics |
| `JsConsole.cs` | `console.*` with Node's `util.format` / `util.inspect` (depth 2, breakLength 80, compact 3, array grouping) |
| `JsJson.cs` | `JSON.stringify` (key order, number formatting, indent, replacer) / `JSON.parse` (→ `JsObject`, reviver) |
| `JsPromise.cs` | `JsPromise<T>`, async builder, `JsEventLoop`, `JsTimers` |
| `JsRegExp.cs` | JS regexps on .NET Regex (translation: ASCII `\d \w`, JS `.`/`^`/`$`, positional named groups, lastIndex, @@split/@@replace semantics) |
| `JsIterator.cs` | `JsIterator<T>`, `JsIterResult<T>`, coroutine generators (`JsGenCo<T>`, `JsGenTask` + builder, `IJsGen` delegation steps), `JsMaterialize` (dynamic object → generated class, cached per object; absent members: `IJsAbsent`) |
| `JsCollections.cs` | Map/Set members on BdvEngine.Three's `JsMap/JsSet` (`Three/Core/JsRuntime.cs`: ordered hash table with a direct index for small integer keys, §9.3); per-site pools of temporary collections |
| `JsDyn.cs` | the dynamic fallback (§5) |
| `JsAsyncGen.cs` | async generators (`JsAsyncGen<T>`), async iterators (`IJsAsyncIter<T>`, `JsAsyncIter.Of`: what `for await` walks) |
| `JsClassValue.cs` | classes created at run time (`JsClassValue`, `IJsNestedInstance`); object literals used as class types (`IJsDuck`, `JsDucks`) |
| `JsStatics.cs` | static `this` (`[JsThisClass]` hidden parameter) and statics written through subclasses |
| `JsBuiltinNs.cs`, `JsBuiltinCtor.cs` | `Math` / `JSON` / `console` / `Reflect` as values, `Object.prototype.toString.call` (`JsObjectTag`); built-in constructors as values |
| `JsSymbol.cs` | symbols (`JsSymbol`: keys, registry, well-known symbols), own symbol keys (`JsSymbols`) |
| `JsProto.cs`, `JsReflect.cs` | prototype objects and links (`JsProto`, `JsProtos`); `Reflect`, property descriptors, property attributes (`JsPropAttrs`) |
| `JsThis.cs`, `JsTla.cs`, `JsMixins.cs` | dynamic `this` for `function`s; module evaluation with top-level await; mixin specs picked by base class |
| `JsObj.cs` | `Object.*` (`DefineProperty` / `DefineProperties`, `IJsDefine`), `JsExpando` (properties added to engine objects and class instances), `JsGlobal` (the global object's properties), `JsProxy`, `JsDataView`, `JsModuleRef`, typed-array helpers |
| `JsError.cs`, `JsDate.cs` | errors; Date (UTC) and `performance.now` |

## 5. The dynamic fallback and the subset rule

Whatever cannot be mapped statically compiles through the **dynamic path** — as a counted fallback where the types say
the value is dynamic (`any`, unions), or as a **graceful gap** (§12) where the engine / runtime lacks what the typed code
uses — or fails with a `file:line:col: error: …` naming a construct the compiler cannot express (the list below). Nothing
is silently dropped: fallbacks and gaps are listed in `tsnet-report.json`, gaps also printed as warnings and logged when
they run.

* Dynamic values are boxed `object`s: `double`, `string`, `bool`, C# null (= undefined), `JsNull.Value` (= JS null,
  only inside dynamic data), delegates, and `IJsObject`s (every generated class, `JsObject`, arrays, records).
* `JsDyn` implements property get/set (through `IJsObject.__tryGet/__trySet`, reflection as a last resort), calls,
  `+ - * / %`, comparisons, iteration, `??=`.
* `x as Foo` from a dynamic value: the object itself when it already is a `Foo`, otherwise a materialised `Foo`
  (cached per source object, so repeated casts share one instance). A type assertion around an initialiser types the
  created value: `(o.k ??= {}) as Record<string, number>` stores a real `JsRecord<double>`.
* Every fallback site is listed in `tsnet-report.json` (`fallbacks.byKind`, `fallbacks.sites`).

Not supported — compile errors with the location (pinned by `tools/tsnet/tests/unsupported`, each refused at its
`file:line`): source text run at run time (`eval`, `new Function(…)`, `Function(…)`): tsnet compiles ahead of time, so
these would need a JS interpreter in the game. That is the whole list of refused language features: everything else that
type-checks compiles (§3), with the deviations of §6; what the engine or runtime lacks compiles as a graceful gap (§12,
which also lists the few compiler limits that still stop a build). (Phase 5 closed: class expressions and classes in functions, generic ones too, static `this`
and statics written through subclasses, callable objects, `for await` and async generators, top-level await,
`return` / `break` / `continue` in `finally`, computed enum members and enums in functions, object literals as class
types, generic spreads, array / string spreads into object literals, `[Symbol.iterator]` in object literals, symbols,
index signatures in classes, mixins, `arguments`, `this` in `function`s, `new.target`, prototypes
(`getPrototypeOf` / `create` / `setPrototypeOf`), `Reflect`, thenables, namespaces, `Math` / `JSON` / `console` and the
built-in constructors as values. Dynamic `import()` works since phase 2, in script projects since phase 5; generators
fully since phase 5; classes as values since phase 5 — a class used as a value is its `System.Type`: registries of
constructors, `new C(…)` / `x instanceof C` / `C.name` / statics through a constructor-typed value (`JsDyn.Construct`,
`InstanceOf`, `ClassName`), `Object.keys(C)` = its own static fields; static blocks run interleaved with the static
field initialisers in source order.)
(Since phase 3 these work: typed-array views over another array's buffer, `Object.defineProperty` with accessors,
generic function expressions, `globalThis` — §10.4b.)

## 6. Known deviations (documented, reported where they occur)

* **null vs undefined.** Statically typed code has one C# null for both. The type decides how it prints
  (`T | null` → `null`, otherwise `undefined`); `Map<K, V | null>.get` keeps a stored null apart from a missing key.
  Inside dynamic data, JS null is `JsNull.Value`. Consequences: an optional member explicitly set to `undefined` (or
  a `number | null` member set to null) reads as missing (`'k' in o`, `Object.keys`, spread copies); an explicit
  `null` for a defaulted number parameter takes the default.
* **Missing numbers** read as NaN: a missing `double` array element or variable is NaN, which behaves like undefined
  in arithmetic and comparisons; `x === undefined` on a `double` tests `IsNaN`. Where the code tests for undefined on
  element reads (`arr[i] ?? x`, `rec[k] ?? x`, optional chains) the emitter uses null-aware reads, so those behave
  like JS. Printing such a variable shows `NaN` instead of `undefined`.
* **Fields read before initialisation** (a base constructor calling an override that reads a subclass's number
  field) see 0, not undefined.
* **Array covariance.** Passing a `Dog[]` where an `Animal[]` (of a different C# element type) is expected copies the
  array; JS would alias it. Reported per site (`deviations`). (`(xs as T[]).push(…)` on an `unknown[]` acts on the
  original array.)
* **Object-literal methods bind `this` at creation**: a method copied to another object by spread still sees the
  original.
* **Absent members.** A materialised copy (`JSON.parse(s) as T`) keeps the required members its source lacks absent
  (not own keys; skipped by spreads over defaults, `in`, `Object.keys`, JSON) while they hold the value a missing
  member reads as (NaN, null, false, 0); writing one makes it present. A spread that *starts* from such a copy
  (`{ ...loaded }`) gives the absent members those default values.
* **Generic methods of object literals** (`{ shuffle<T>(a: T[]) {…} }` implementing a generic interface method) are
  erased function values: arrays passed through them are converted (copied). Classes implementing generic interface
  methods are exact (C# generic interface methods).
* A value returned through a `void`-typed function is dropped. A module namespace seen as a `Record` is a snapshot of
  its variables. A string forced into a number-keyed `Map` (`k as unknown as number`) is converted.
* `Object.freeze/seal` are recorded (`isFrozen`/`isSealed` answer like JS) but do not block writes. `Date` is UTC-only.
  `localeCompare`/`toLocaleString` use invariant culture.
* **Phase 5 (language):** a mixin applied twice to the same base class gives the same class (JS makes a new one per
  call: identity and statics are shared); the mixin function's other effects are not re-run for `class X extends F(B)`.
  A generic class declared in a function has its type arguments erased (values in it are converted, not aliased). A
  `function` reading `this` gets the receiver only from the callers that pass one (§3); a function called by the
  engine (other than DOM listeners and thisArg methods) sees undefined. Prototype links (Object.create /
  setPrototypeOf) serve dynamic reads, `in` and method calls, not typed record access. Property attributes are enforced
  for dynamic writes and enumeration only. `arguments` counts trailing optional parameters only when passed a value.
  Objects with a `then` method of a class whose `then` the class does not list are found by reflection.
* **Phase 5:** an object literal used as a class type (§3) is an instance of the class's duck subclass: members the class
  declares and the literal leaves out read their field defaults; when the literal has methods its data properties are
  accessors of the instance's fields (so `this` in its methods and typed code see one object). `Math` / `JSON` /
  `console` passed where a `Record` is expected are a snapshot that lists their (non-enumerable) members. A function
  with a rest parameter called dynamically with one array argument gets it packed (`[[…]]`, like JS), but an adapted
  function type ending in an array passes that array through as the rest array.
* `console.log` of functions prints `[Function (anonymous)]` (inferred names are not tracked); Error objects print
  `Name: message` without the stack; function identity across aliases (`Number.parseInt === parseInt`) is not kept.
* **Phase 3:** a `number` member an object literal leaves out (`({}) as T`, code with type errors) reads NaN, and `??` /
  `??=` on a number *member read* (`o.n ?? 1`, `d.rec ??= 70`) treat NaN as undefined (locals keep JS's `NaN ?? 1` →
  NaN). `ta.buffer` is the typed array that owns the storage (it stands in for the ArrayBuffer: views, `byteOffset`,
  `byteLength`, transfer lists work; `buf instanceof ArrayBuffer` does not). A cross-type view passed to an engine API
  that reads raw storage is copied there. A `Proxy` typed as a Record / array / Map is a snapshot of its target
  (proxies of object types and `any` run their traps live). A generic function value's type parameters are erased
  (to their constraint), so a value through it is converted, not aliased, when its class does not implement the
  constraint's interface. `Map` / `Set` keyed by `string | null` keep null and undefined as one key.

## 7. Tests and the proof

* `tools/tsnet/tests/*.ts` — 346 differential tests (≈ one feature area each; helper modules of multi-file tests
  live in a directory of the same name). `node tools/tsnet/test.mjs [filter] [--keep] [--no-lines]` runs them all in
  Node (expected outputs cached by content hash in `tools/tsnet/.cache/expected`), compiles all of them in one tsnet
  invocation (each test's entry closure is its own type group and namespace) and one in-memory C# compilation, runs
  each entry on its own thread (timeout) with console output captured, and compares byte for byte. The runner is
  rebuilt automatically when runtime sources change. Current result: **334/334 byte-identical** (the `perf_*` tests pin
  the edge cases of every optimisation in §9: overflow, −0, NaN, fractions, huge values, mutation during iteration…).
* `tools/tsnet/tests/unsupported/*.ts` — constructs outside the subset; each starts with
  `// expect-error: <text>` and must be refused with that error at its `file:line` (`2/2`: `eval` and `new Function`;
  phase 5 moved generators, class expressions, callable objects, `for await`, `return` in finally, static `this`,
  computed enum members, object literals as class types, generic spreads and the built-ins as values from this list to
  the differential tests; typed-array buffer views left it in phase 3).
* `tools/tsnet/tests/phase2_*.ts` / `phase3_*.ts` — the language features phases 2 and 3 added for real game code
  (§10.4, §10.4b); engine-bound behaviour is covered by `tools/check_tsnet_web.cs` (§10.7).
* `tools/tsnet/scripts-tests/scripts/phase5_*.ts` — script-project tests (§11.5): an engine project run headless by
  `tools/check_tsscripts.cs`, each test's output compared with the expected block in its file.
* `tools/tsnet/proof/netherreign/` — the real-code proof (§8).
* `tools/check_tsnet.cs` — the gate (both suites + 10 Netherreign days); prints `TSNET PASS`.

Debugging aids: `tsnet build --trace-calls`, `tsnet run --profile` (instrumented build: per-function times printed at
exit), `BDV_WEB_FULLSTACK=1` (the web host prints whole .NET exceptions), (a ring buffer of entered functions, printed by the runner's
`--watchdog N`), `--profile` (per-function inclusive/exclusive times, `TSNET_PROFILE=1`; `--profile-only a,b` limits it
to some functions), `TSNET_DEBUG_CATCH=1` (print the .NET stack of runtime exceptions that TS `catch` blocks swallow),
`TSNET_ERROR_STACKS=1` (record `new Error().stack` with TS file:line frames), `TSNET_FULL_STACK=1` (full stacks of
uncaught test exceptions). For the optimisations of §9: `--no-int`, `--no-version`, `--no-pool` and the variables of
§9.7.

## 8. Netherreign proof

`stage.mjs` copies Netherreign's simulation sources unchanged — `types.ts`, `data/*`, `core/{clock,events,rng}`,
the `game/*` kernel, `sim/{life,social,powers,beasts}`, world generation, the village planner — and replaces the
rendering modules they reach with headless versions built from the *same* declarations extracted from the original
files (footprint tables, `randomAppearance`, `beastVariantFor`, furniture sizes). `three` becomes a small shim with
three.js's Color/HSL math ported line by line (checked against three.js r186 on 200 000 random colours).
`driver.ts` boots seed 7 exactly like the game's `newGame` minus rendering and prints a trace (every log line, and per
game hour a state digest of positions/hp/tasks/needs, object digest, RNG call count, next entity id); `run.mjs`
compares that trace and the program's `console.error` output byte for byte. `--detail-from H` adds per-character
lines and per-step RNG/state digests from game hour H on (divergence hunting).

**Result:** 105 modules compile with 0 errors (1 216 dynamic-fallback sites — mostly `any`-typed `data`/`mem`
bags — and 12 reported deviations), and the traces are **identical for 30 game days** (28 800 steps, 1 652 trace
lines); the gate checks 10 days. Timing on this machine (Apple silicon, Node 25 vs .NET 10; `bench.mjs`
medians, every C# trace verified against Node's; the same numbers come out of `run.mjs`):

| | Node (V8) | compiled C# | |
|---|---|---|---|
| boot (world generation + village planning) | 218 ms | 289 ms | 0.75× |
| simulate 10 days (9 600 steps) | 2 213 ms | 1 438 ms | **1.54×** |
| simulate 30 days (28 800 steps) | 5 823 ms | 3 802 ms | **1.53×** |

(Measured 2026-10-12. Earlier measurements were boot 196 ms and simulate 1 385 / 3 653 ms. Phase 3's runtime adds
typed-array views, accessors and expandos. It costs about 2.5 % against the runtime before phase 3, measured the same day
(simulate 1 401 ms, boot 269 ms).
Before the work of §9: 3 187 ms and 7 698 ms, i.e. 0.69× and 0.75× of Node, boot 443 ms.) The hand-written C# port
(`src/Examples/Netherreign`, its own world settings, so only roughly comparable) simulates 10 days in ≈ 2.0 s with its
best runtime settings — about Node's speed; the compiled code is faster than the hand port mainly through §9.1–9.3.
A build costs tsnet ≈ 3.6 s and Roslyn ≈ 2.2 s (was 2.4 s + 2.3 s: the flow analyses and speculative copies).

Where the time goes now (C#, 10 days): A* pathfinding (find + binary heap) ≈ 25 %, spatial queries
(`SpatialHash.query`, `objectsNear`) ≈ 14 %, Map/Set lookups ≈ 10 %, records / dynamic bags ≈ 3 %, allocation + GC
≈ 7 %. Pathfinding gains least: inside the simulation (most searches end early) the compiled A* is ≈ 1.5× Node's
speed, but on an isolated benchmark (3 000 long searches on a 160×160 grid) a hand-written idiomatic C# A* is only
≈ 9 % faster than V8 (branch mispredictions dominate both) and the compiled one ≈ 15 % slower than V8 — the typed-array
wrappers (an extra load and a NaN branch per access) and the double-typed heap API cost ≈ 25 % against raw arrays.

## 9. Performance design

The compiled program must be fast without changing a single observable result. Everything below is either proved by
the compiler or guarded at run time; whatever cannot be proved keeps the plain code of §2–§3 (`double` numbers,
dynamic values through `JsDyn`). Each item has a differential test (`tools/tsnet/tests/perf_*.ts`).

### 9.1 Integer inference (`intinfer.ts`, `intflow.ts`)

* **Whole program:** module `const`s with integer literal values; **constant number tables** — module `const` array
  literals of number constants (literals, their negation, `Math.PI`/`SQRT2`/… ) that every use only reads (element
  reads, `length`, non-mutating methods whose callback cannot receive the array mutably, `for…of`, spread).
* **Per function:** a flow-sensitive interval analysis over the function's `let/const` number locals (destructured ones
  included). Abstract values are intervals with flags *top*, *maybe undefined* and *real* (may be fractional). Loops
  iterate to a fixpoint (widening after the first precise round, two narrowing rounds, give up to TOP after 12);
  conditions refine both branches (`i < n`, `x >= 0`, `===`, `&&`/`||`); environments are copy-on-write arrays.
  Transfer functions: `+ - *` on exact intervals (`*` is TOP when a −0 can appear); `%` with a non-negative dividend
  and a divisor range without 0; `/` of integers a ≥ 0, b ≥ 1 is a *real* interval whose `| 0`, `Math.floor`,
  `Math.trunc` are exact; `q * d` with `q = (x / d) | 0` (or floor/trunc) is within [0, x] (index → x,y → index);
  bitwise operators are int32 (`>>>` when its range fits); `.length` of arrays, strings and typed arrays;
  `Math.imul/clz32/abs/floor/ceil/round/trunc/min/max`; elements of constant integer tables at in-range indices.
* **Emission:** a local is a C# `int` when every value stored into it is an int32 integer — never −0, NaN,
  undefined or fractional, and not assigned in a closure; expressions whose range is int32 use int arithmetic
  (`intEx`); comparisons and equality compare ints; `arr[i]` indexes with the int, typed arrays with
  `ta[unchecked((uint)i)]` (a negative index becomes out of range, like JS); a constant table read at a proven in-range
  int index becomes a read of the assembly's static data (`((ReadOnlySpan<int|double>)new[] { … })[i]`).
* **Overflow** is never an int: a counter that could pass 2^31 (an unbounded loop, a product of unbounded values) keeps
  its `double` and stays exact. A value that is an int only on some paths stays `double` (the int parts of an
  expression still use int arithmetic and convert losslessly).

### 9.2 Speculative integer versions

Parameters, fields and values read from memory have no static range. Where a **function body** (after its leading
declarations) or a **loop body** (after its leading `const`s) uses such values like integers (indices, multiplied
coordinates, compared counters), the rest of the block is emitted twice:
`if (Js.IsIntIn(x, lo, hi) && …) { int copy } else { original }`. FlowInt re-runs with the guard ranges as facts and
the int copy uses what it then proves. Guard ranges are [0, 2^29] by default, [0, 2^15] for values that are multiplied,
lower bound 1 for divisors; `IsIntIn` rejects −0, NaN and fractions. Both copies compute the same values, so which one
runs is unobservable — fractional coordinates, negative or huge inputs simply take the original.

* **Field pseudo-locals:** in a *leaf* method (no calls into user code, no closures, no other writes of the field name
  through another reference), number fields of `this` used in the region are guarded too, cached in int locals and
  written through (`Js.Store(ref this.f, v)`).
* **Planning:** up to three split points per block are tried (after each leading declaration), with nested loop splits
  probed; a split is kept when its benefit (expressions that become int, weighted ×4 / ×16 by loop depth) is ≥ 16.
  At most two nested levels; never in generators / async functions; nothing declared in the region may be visible
  after it.

### 9.3 Map and Set (`Three/Core/JsRuntime.cs`)

* An ordered hash table like V8's OrderedHashMap: entries (key, value, hash, next) in insertion order in one array,
  power-of-two buckets with Fibonacci hashing; deletions leave holes until a compaction. Strings hash 4 UTF-16 units
  per step; objects by identity; `set` hashes once.
* **Direct index for integer keys:** while every number key is a small non-negative integer (ids, tile indices — at
  most 64 × count + 256, below 2^22), `_dense[key]` holds the entry; `get/has` inline that path at the call site. A
  fraction, negative, NaN or far key switches the map to hashing; growth or compaction switch it back when all keys fit.
* **Iteration without disposal:** compaction may run while iterators exist. It records the removed slots in the current
  *epoch* and links a new one; an iterator that finds its epoch superseded maps its position through the records (V8's
  scheme); `clear()` restarts live iterators at the first entry added afterwards. So `foreach` over `map.Live()` needs
  no try/finally and its enumerator stays in registers — also in shared generic code.
* `if (s.has(x)) continue; s.add(x);` and `if (!s.has(x)) { s.add(x); … }` (s and x plain variables or `this` fields)
  become one `s.addNew(x)`.

### 9.4 Allocation

* **Pools:** `const t = new Set() / new Map() / []` whose value provably never escapes the function (only member calls,
  iteration, reads) is taken from a per-site pool and cleared when the scope ends (`try/finally`).
* `xs.map(f).filter(Boolean)` runs as one pass without the intermediate array (`mapKeep`).
* An arrow callback passed to a built-in that calls and drops it (array methods, Map/Set `forEach`) that reads `this`
  but captures no local is cached in a per-instance field instead of allocating a delegate per call.
* `JsRecord`: storage allocated on the first write; a 64-bit key filter answers most absent-key lookups; up to 8 keys
  a linear scan, then a dictionary; reads of a literal key (`bag.powers`, `o.data.x` on `any`) use a per-site inline
  cache of the slot where the key was found (validated by reference, so it can never answer for another key).
* A generic class with a single class-typed instantiation gets it as its C# constraint (`where T : Character`).

### 9.5 Typed arrays and math

* Int-index typed-array accessors (`this[uint]`); `ta[i] = <int>` → `SetI` (no double round trip, no ToInt32 slow
  path); `a[i] = b[j]` between typed arrays of the same type → `Move` (the element as is; an out-of-range read stores
  what JS stores and the assignment's value is undefined).
* `x ** 2` / `Math.pow(x, 2)` is `x * x` and y = 1, −1, 0.5 (x ≥ +0) follow fdlibm's exact special cases, like V8;
  `Math.min/max` are .NET's IEEE 754-2019 minimum/maximum (NaN and −0 like JS); `ToInt32` of values beyond int32
  truncates through `long` instead of `fmod`.

### 9.6 Runtime configuration (runner)

* Tiered compilation with `CallCountingDelayMs = 0` (hot methods reach tier 1 at once), `QuickJitForLoops = false`
  (methods with loops are compiled optimised at first call), TieredPGO off (no gain at these run lengths).
* **Background pre-JIT:** at start, spare cores compile the program's methods in module evaluation order, and one
  thread the JS runtime (`BdvEngine.Js`, the JS types of `BdvEngine.Three`; generic ones for reference types, `double`
  and `bool`), so the main thread mostly finds its code compiled (`TSNET_PREJIT=0`, `TSNET_PREJIT_RT=0` disable).
* A 64 MB gen-0 budget (`DOTNET_GCgen0size=0x4000000`, an environment-only knob, set by `run.mjs` and `bench.mjs`).
* **Compile and run in two processes** for measurements (`--emit-only`, then the saved assembly): in one process the
  program's tier-up queues behind Roslyn's (≈ 13 % slower simulation). The in-memory path (tests) collects the
  compilation before it runs the program.

### 9.7 When it falls back, and how to bisect

Values outside the guard ranges run the original code; locals that may hold −0, NaN, undefined or fractions, or
leave int32, stay `double`; number maps with other keys hash; collections that may escape are allocated normally;
`any` values go through `JsDyn`. To find which optimisation is responsible for a difference:
`tsnet build --no-int` (no integer inference), `--no-version` (no speculative copies), `--no-pool` (no pools, cached
callbacks, map/filter and has/add fusion, record inline caches); `TSNET_NOINT=file.ts`, a function name or `file.ts:from-to`
(numbers stay `double` in those files / functions / functions starting on those lines); `TSNET_SPLITLOG=1|2` (each split and why), `TSNET_FLOWSTAT=1`
(analysis cost). Runner: `TSNET_JITLOG=1` (+ `TSNET_JITLOG_UNTIL=ms`, `TSNET_JITLOG_MAIN=n`: what the main thread
compiled during the boot), `TSNET_ALLOCLOG=1` (allocated bytes by type).

### 9.8 Measuring

`node tools/tsnet/proof/netherreign/bench.mjs [--days N] [--runs R] [--no-node] [--no-build] [--env K=V]… [--rc Knob=V]…
[--tsnet <flag>]` builds the driver once (`.cache/netherreign-bench/Netherreign.dll`), runs Node and C# alternately,
checks every C# trace against Node's and prints medians (boot, simulate) and the ratio. Profiles: macOS `sample` with
`DOTNET_PerfMapEnabled=1` (the perf map names JIT code) gives reliable leaf samples; EventPipe sampling skews towards
safepoints.

## 10. Phase 2 — web games

The original TypeScript games (Vite projects: `index.html` + `src/`, three.js r186, DOM UI, Web Audio, workers) compile
whole and run inside BdvEngine with no hand porting: `tsnet run` compiles the module closure of the page's
`<script type="module">` and the engine's web host (`BdvEngine.Web.WebApp`, `docs/tsnet/web-host.md`) plays it.

```
tools/tsnet/tsnet run <game dir> [--html index.html] [--entry src/main.ts] [--out dir] [--rebuild] [--strict] [--profile]
                      [host flags] [-- app args]
```

* **Build cache.** `tools/tsnet/.cache/run/<dir name>-<sha8>/` holds the generated C# and `tsnet-report.json`; a stamp
  (newest source of the game, of tsnet, of the engine + the entry) decides when to recompile. The runner
  (`tools/tsnet/runner`, Roslyn in memory + BdvEngine) is rebuilt when the engine sources are newer than its dll.
* **Host flags** (`WebApp.HostFlags`): `--hidden` (no window on screen: automated runs, `BDV_HIDDEN=1`), `--shot png` (headless capture, then exit), `--frames N`, `--size WxH`,
  `--offscreen`, `--nostats`, `--fixed-dt s`, `--exit-after s`, `--dpr`, `--title`, `--input "30:click #start; …"`,
  `--vt cfg` (§10.6), `--bench N` / `--bench-warm ms` (§10.9), `--no-vsync`, `--editor`, `--mute` (no audio device:
  the page's AudioContexts render to a null sink at the wall-clock rate). Every other `--key value`
  after `--` becomes `location.search` (`-- --quick 1 --seed 7` → `?quick=1&seed=7`; `--query "?a=b"` verbatim).
* **From C#**: `WebApp.Run(new WebAppOptions { ProjectDir = dir, Entry = __Program.Init, … })` (what the runner does).
* **TypeScript errors**: Vite never type-checks, so a game can run in Chrome while `tsc` fails (Delvehold has 4 errors:
  object literals missing required members). `tsnet run` compiles through them like Vite: each error is printed and
  counted as a deviation, and the code keeps JS semantics where the types are wrong — a member the literal left out is
  absent (a number reads NaN, `??=` assigns it), dynamic access reaches what is really there. `--strict` refuses the
  build instead (diagnostics); `tsnet build` refuses unless `--allow-ts-errors`.
* `--profile` builds instrumented (JsProf: per-function inclusive / exclusive times, printed when the run exits).

### 10.1 The engine binding (`clr.ts`, `clremit.ts`)

Declarations from `three` (+ `three/examples/jsm`) and lib.dom bind to the engine's C# API, described by
`.cache/engine-api.json` (`TsnetRunner --api-dump`: every public type, member and C# signature; regenerated
automatically when the engine changes). A lib type maps to the engine type of the same name (three → `BdvEngine.Three…`,
lib.dom → `BdvEngine.Dom…`, `BdvEngine.WebAudio…`) after `RENAMES` (`CanvasRenderingContext2D` → `Canvas2D`, `Image` →
`HTMLImageElement`, `Worker` → `JsWorker`, `IUniform` → `Uniform`, `ShaderChunk` → `ShaderChunkLibrary`, `dom:Event` →
`DomEvent`, …); `DYNAMIC_HINTS` says what the engine's `dynamic` members really hold (`material.uniforms` → `Uniforms`,
`el.dataset` → `DOMStringMap`). Calls compile to direct C# calls: overloads are chosen from the argument types (return
type and receiver generic arguments included), numbers convert to `int` / `float` parameters, object literals passed
as option bags stay generated literal classes the engine reads through `OptionBag`, record / map literals convert to
engine dictionaries (`Uniforms.From`), `Material.prototype.x` reads the engine member's initial value. A member the
engine lacks is a **graceful gap** (§12): `tsnet: gap: file:line:col: X.y is missing`, a warning, never a silent fallback
— the build goes on and the site reads / calls the member dynamically at run time (undefined / TypeError, like a browser
without that API), logged when it runs; `--strict` makes it the build error it used to be. The fix is still to add the
member to the engine with the web API's name and shape.

### 10.2 Vite semantics

* `import './x.css'` → a `<style>` in `<head>` at the point Vite injects it (ES-module evaluation order across the
  whole graph), `url()`s rebased; `?raw` → the file text; `?url`, images, fonts, `/public` files → their page URLs;
  `import data from './x.json'` → one shared object (named imports read its members); `import.meta.env` (production:
  `MODE`, `PROD`, `DEV`, `BASE_URL`, `SSR`); `import.meta.glob` (lazy and `eager`; a pattern or an array of patterns,
  `!negated` ones excluded, root-relative `/src/…` patterns, `import: 'name'`; eager matches are static imports placed
  before the module's own, like Vite; keys and order as Vite: sorted by path, the importer itself excluded);
  `new URL('./x', import.meta.url)`.
* `import('./m')` evaluates the module (and its unevaluated dependencies) in a later task, like a browser fetching it,
  and resolves to its namespace object (`JsModuleRef`: live exports). A variable holding a namespace
  (`import('./m').then(m => m.f())`, `const ns = await import(…)`) reads the exports statically.
* `new Worker(new URL('./w.ts', import.meta.url), { type: 'module' })` runs the worker module's closure on a worker
  thread (`JsWorker`, `postMessage` with structured clone). The engine's shutdown terminates every worker (a run in the
  live host then unloads); a job the worker is in the middle of finishes first (.NET cannot stop a thread).

### 10.3 The web host (summary of `docs/tsnet/web-host.md`)

`index.html` becomes the document (inline styles, stylesheet links; Google Fonts links map to bundled / installed fonts,
else to Chrome glyph atlases — §10.8). The browser event loop (tasks, microtasks, timers, rAF, `setAnimationLoop`) runs
on the engine clock; uncaught errors print with TS file:line stacks. The renderer's canvas is a DOM `<canvas>`: three
renders immediately into its drawing buffer (rasterised like Chrome's WebGL, alpha composited over the page), which the
DOM paints in order with the UI. `EffectComposer` runs three r186's pass chain verbatim on that buffer (HalfFloat
ping-pong targets; `RenderPass`, `ShaderPass`, `UnrealBloomPass`, `OutputPass` render by hand); with
`renderer.screenThroughEngine = true` it maps onto the engine's own post stack instead.

### 10.4 Language features added for real game code (each has a `tests/phase2_*.ts`)

* Closures over hoisted locals in loop bodies emitted twice (int fast path + generic path) declare them again;
  a `for` whose incrementor is a comma list runs it on `continue` (was an infinite loop).
* `{ … } as unknown as SomeClass` (an object literal used as a class): a `__Duck` subclass whose methods call the
  literal's function members and whose fields are the literal's data members.
* Type assertions between unrelated classes / interfaces are soft (TS `as` is no runtime check): members are read
  through the source type, arguments convert where they flow into union / interface parameters.
* Optional methods (`m?(): void` assigned at run time) get a slot + dispatcher; `o.m?.()` of a declared method is a
  plain call; an optional call on a computed receiver (`(await import('./x')).f?.()`) evaluates it once.
* Value aliases: `const { sin, cos, PI } = Math` (functions called directly, constants as values),
  `const Ctor = cond ? A : B; new Ctor()`, `x.constructor`, `new (x.constructor as any)(…)`.
* Spreads of possibly-undefined values (`{ a: 1, ...o.paint }`, `...(x ?? {})`) copy nothing when absent.
* `this` passed to `super(…)` arguments (a self box), `f.call/apply/bind`, `fn.toString()` (canonical, equal for the
  same function), tuple spreads into calls, calls with more than 16 parameters, `(f as T)(…)` / `(f)(…)`,
  `encodeURIComponent` & co., `Date#toLocaleDateString(locale, options)` (en-US / en-GB formats as Chrome's ICU),
  `Object.keys/values/entries` of engine bags (`uniforms`, `defines`, `userData`).
* Dynamic calls (`JsDyn.CallMethod`) pack extra arguments into a `params T[]` engine parameter or a compiled TS rest
  parameter (`[JsRest] JsArray<T>`); a rejected promise awaited keeps the stack of its throw.

### 10.4b Language features added in phase 3 (Delvehold, Rocket Shop; each has a `tests/phase3_*.ts`)

* **TypeScript errors compiled through** (`tsnet run`, §10): members a literal leaves out are absent — a `number` member
  is NaN (not C# 0), `??` / `??=` on a number member read assign it (`phase3_misc`).
* **Typed arrays over another array's buffer** (`new Uint32Array(u8.buffer)`, `new Uint8Array(a.buffer, a.byteOffset,
  a.byteLength)`, `new Float32Array(bytes.buffer)`): a view with the same element layout over the whole storage shares
  the .NET array; any other is a *cross-type view* reading / writing the owner's memory (live both ways, JS's
  RangeErrors). `subarray` is a live view of the same type (it used to copy). `.buffer` / `.byteOffset` /
  `buffer.byteLength` follow JS; `new ArrayBuffer(n)` + `DataView` (8–64-bit get/set, endianness) — `phase3_typed_views`,
  `phase3_dataview`.
* **`Object.defineProperty` / `defineProperties`** with `get` / `set` / `value`: a whole-program pre-pass finds the
  members a call may target (literal keys, unions, `K extends keyof T` through its constraint) and compiles them as
  get / set slots + a stored value (`IJsDefine.__define`) — interface / literal types and class fields alike; dynamic
  objects store a `JsAccessor`. Getters and setters in `any`-typed object literals, `this` in their methods
  (`phase3_define_property`).
* **Generic function values** (`addLoop: <T extends Loop>(l: T): T => …` in an object literal, a generic arrow passed
  as an argument): C# lambdas cannot be generic, so the type parameters are erased to their constraint (a shape → its
  interface, else object); generic class methods implementing a non-generic interface member are bound to object
  (`phase3_generic_fn_values`).
* **The global object**: `globalThis`, `window` and `self` share one property store (`JsGlobal.Props`): `(window as
  any).game = g`, `(globalThis as Record<string, unknown>).dbg = …`, `(globalThis as { game?: G }).game` (a live view),
  `delete` (`phase3_global_this`). Properties added to class instances (`(this as any)._x = 1`) live beside them.
* **`new Proxy(target, handler)`** (`get` / `set` / `has` / `deleteProperty` / `ownKeys`): `JsProxy`; seen as the
  target's object type it is a live typed view (the type stays an interface) (`phase3_proxy`).
* **Dynamic objects as unions** (`JSON.parse` / `Omit<…>`-typed values seen as `type FF = { k: 'rect'; … } | …`): the
  constituent the discriminant names is materialized (`phase3_union_dynamic`).
* `export default function (…) {}` (anonymous), `console.error` / `Math.random` as values and assignable (a hook that
  collects errors and forwards them, a seeded generator swapped in and restored), `Record<string, any>` read-modify-write
  (`d.sub++`, `d.n += 2`), `safe<T>(fn: () => T)` with T = void, `Map` / `Set` keys of `string | null`
  (`phase3_default_fn`, `phase3_console_values`, `phase3_misc`).
* **Engine classes as bases**: `class InkRenderPass extends Pass` derives from the engine class; its methods named like
  a virtual engine method override it with the engine's C# signature (extra engine parameters ignored, like JS).
  `obj.raycast = () => {}` (an own function shadowing an engine method) → the engine's `raycastOverride`.
* Smaller: spreads in dynamic calls (`cur.set(...xyz)` on `any`), spreads + further arguments into a `params` engine
  parameter (`el.append(...nodes, last)`), named C# tuples (three's `geometry.parameters.width`), `export { THREE }`
  (the `three` namespace as a value), an async function where a function returning `unknown` is expected, a pooled
  temporary no longer hides hoisted function declarations behind its `try`, overload choice in dynamic calls prefers
  parameters the arguments already fit (`color.set(0xff8800)`), `{ ...SHARED_UNIFORMS }` in a `uniforms` literal keeps
  SHARED's `{ value }` objects as the material's uniforms.

### 10.4c Language features added in phase 4 (Pummel Quest; each has a `tests/phase4_*.ts`)

* **Instances replacing class methods** (`e.draw = function (g) {…}`, `b.update = dt => {…}`, `run.stat = …`, `delete
  e.draw`): every class in the hierarchy of a method that is ever assigned or deleted gets a root slot (`__slot_m`) and a
  dispatcher; the declared bodies become `__orig_m` (virtual, overridden down the hierarchy), `super.m()` reaches
  `__orig_m`, the method read as a value is the current one, and `this` in a function expression assigned to a member is
  the receiver (`phase4_method_patch`). Receivers typed through type parameters, unions, intersections and subclasses
  declaring the method all count.
* **Shapes**: a class intersected with extra members (`Entity & { points?: number }`) keeps the object (extras read /
  written beside it); interface values narrowed to a sub-interface whose extra members are then set (`spawn(o) as VP`);
  excess properties of a literal typed by an index-signature interface are kept; destructuring members only some union
  constituents have; `Object.create(C.prototype)` / `Object.create(null)`; `{} as number`; `typeof (x as T).m` on a
  soft assertion; overloaded interface methods (merged signature); override return types (`phase4_shapes`).
* Smaller (`phase4_misc`): `return cond ? voidA() : voidB()` in a void function, a generic method constrained to a
  leaf class, statements before `super(...)` with a defaulted parameter, `await` of a `void | Promise`, `x: number |
  null = null` parameters, `(x as Name) ?? 'dflt'` on a dynamic value, a dynamic array cast to `Function[]` then
  mutated (the original array, not a copy), truthiness-only primitive-union locals, Date setters, integer
  `toString(radix)`.
* **Vite**: `import.meta.glob` patterns with `**/`, `?`, `[!…]`, `{a,b}` (the glob was translated to a broken regex:
  42 of 220 modules were found).
* **Global constructors on the global object**: `window.AudioContext`, `(window as any).ResizeObserver`, `'X' in window`
  read the lib.dom constructors the engine implements (`__Program.__GlobalCtor`, registered as
  `JsGlobal.CtorResolver`); `window.webkitAudioContext` stays undefined, as in Chrome, and `typeof` of such a value is
  "function". Pummel Quest's audio unlock (`window.AudioContext ?? window.webkitAudioContext`) found neither before.

### 10.5 Engine work phases 2 and 3 needed

The web host (`Web/WebApp`, `WebPage`, `WebFonts`, `WebHarness`); SVG paint servers (linear / radial gradients with
`href` chains, objectBoundingBox, `gradientTransform`), `<use>`, percentage lengths and filter effects
(`Dom/Paint/SvgFilter.cs`: feGaussianBlur, feOffset, feFlood, feComposite, feMerge, feBlend, feColorMatrix,
feComponentTransfer, feDropShadow, feTurbulence per the spec's reference code; linearRGB by default); Chrome glyph atlases for web fonts; array
uniforms in custom shaders (`float a[N]`, `vec3 b[N]`); three's EffectComposer on the drawing buffer; `SVGElement`
derives from `HTMLElement` (TS code routinely types SVG elements as `HTMLElement`; tsnet compiles
`x instanceof HTMLElement` as `is HTMLElement and not SVGElement`, so JS still sees them apart); `InstancedMesh` with
material arrays; `CanvasTexture(HTMLCanvasElement)`; typed-array views over the same element type;
`JsDate#toLocaleDateString(locales, options)`; `--bench`.

Phase 3 (Delvehold, Rocket Shop):

* **three**: `GTAOPass` and `OutlinePass` (r186 verbatim, with `GTAOShader`, `GTAODepthShader`, `GTAOBlendShader`,
  `PoissonDenoiseShader`, `CopyShader`). MSAA render targets (`samples`, ≤ 4) resolve after every render; a depth
  texture is resolved by a depth blit on GL, and re-rendered single-sampled at sample 0's position on WebGPU (which has
  no depth blit). Depth-stencil depth textures are 32-bit float on WebGPU.
  `renderer.renderBufferDirect(…)` is supported. Per-item `object.onBeforeRender(…, geometry, material, group)` runs
  before the draw range is read, then `material.onBeforeRender`, then `onAfterRender`. A negative `drawRange.count`
  draws nothing. `obj.raycast = …` (an own function) → `raycastOverride`.
  Typed-array views across element types (`Three/Core/JsMath.cs`: `TypedArray.FromBuffer` / `BufferOf` / `Sub`;
  `DataView` is `Js/JsObj.cs`'s `JsDataView`) reach the GPU bridges (`Bridges.Floats`, Float32 uniforms) through their
  storage.
* **DOM / SVG / CSS**:
  * SVG text: `<text>`, `<tspan>`, `<textPath>`, `text-anchor`, `dominant-baseline`, `paint-order`, `getBBox`.
  * SMIL `<animateMotion>`, with `SVGSVGElement.pauseAnimations()` / `setCurrentTime()`.
  * SVG presentation attributes take part in the cascade.
  * Group `opacity` is composited as one layer, and `transform-box: fill-box` on groups uses the children's bounds.
  * Inline `<svg overflow: visible>` grows its raster to its content.
  * `DOM.settleAnimations()` gives the capture state (§10.6).
  * `new Blob(parts)` and `blob.slice()`; `DOMParser.parseFromString` (HTML and XML); `ErrorEvent` for a worker's
    `onerror`.
  * `Storage.Persist`: localStorage is not saved under `--vt`.
* **Canvas 2D**:
  * `ctx.font` resolves the page's web fonts and `@font-face` rules.
  * Font-smoothing growth is capped above 64 px, which keeps large glyphs as thin as Chrome's.
  * `filter: blur()` is limited to the drawn region and is an exact 3-box blur with running sums: Rocket Shop's
    cloud painting at boot went from 9 s to 143 ms.

### 10.6 Comparing with Chrome deterministically

Both sides run the same protocol: `tools/tsnet/web/vtime.js` in Chrome (injected by `chrome_shots.mjs` — Netherreign
scenarios — or `chrome_page.mjs` — any page), `--vt "seed=1;uuidSeed=0x5eed;start=…;frames=N"` in the engine
(`WebHarness`). `Math.random` is mulberry32(seed); three's `generateUUID` draws from its own stream (in Chrome the
served Vite dependency is rewritten), so uuids never shift the game's stream; `performance.now` / rAF run on a virtual
60 fps clock that starts when the fonts are loaded (`start=fonts`), the page loads (`load`) or the game reaches
`mode === 'playing'` (`playing`, game clock paused); after `frames` frames rAF callbacks are held and the screenshot is
taken. Finite CSS animations are finished, infinite ones pinned at t = 0. Marks print the Math.random / uuid call
counts (and, for Netherreign, world digests): equal counts mean the same code ran the same number of times.

Scenarios (phase 3): `pre=N;frames=M;eval=<statements>` (engine) ↔ `chrome_page.mjs --pre N --step "<js>" --frames M`
runs N frames, a game action (`dbg.expedition('veil', 3)`, `dbg.machine('refuel_station')`), then M frames;
`end=dbg.state()` ↔ `--eval "JSON.stringify(dbg.state())"` prints a probe at the end. `dateNow=<epoch>` ↔
`--datenow <epoch>` puts `Date.now()` on the virtual clock (opt-in: for games seeding from the wall clock).
Timers (`setTimeout`) stay on real time in Chrome, so flows whose randomness depends on when a timer fires (Rocket
Shop's job offers) are compared by their result, not their counts. With a Vite dependency cache outside the game folder
(`cacheDir`), `chrome_page.mjs` still rewrites three's served module (any `/deps/three*.js`).

Phase 4 additions: `eval` also takes path probes (`__app.scene.world.ents.*.x`, `a.b.0`, `m()`; printed as JSON), JSON
literal arguments, and promises (`__audio.analyze({…})` is printed when it settles: `(resolved) {json}`); input through
the OS-event path, dispatched before the next frame like Playwright's trusted input between Chrome's held frames:
`__key('Escape')`, `__keydown('KeyX')`, `__keyup(…)`, `__click(x, y[, button])`, `__pointer(x, y, 'down'|'up'|'move')`.
`BDV_VT_PROBE_PNG=file` saves a probed canvas. `BDV_FRAMELOG=f.tsv BDV_FRAMELOG_PROBE="a.b|c.d"` logs per frame the
harness frame and the probed values (find the first frame two runs differ).

Phase 5 additions (Fold of the Lamb, Dive or Die — games that boot asynchronously, start their audio on the first
key press and run timers): `start=ready` ↔ `--start ready` counts the frames from the first frame that begins with
`window.__ready` set (Chrome's module loading takes more frames than the engine's boot); `vaudio=1` ↔ `--vaudio 1`
puts `AudioContext.currentTime` on the virtual clock in 128-frame quanta (the engine pumps its null sink every frame,
`LiveOutput.Deterministic`; music humanised by `Math.random` at audio times then draws the same numbers); `--vtimers 1`
puts Chrome's `setTimeout` / `setInterval` on the virtual clock (the engine's page timers follow `--fixed-dt 0.016667`,
which played runs need); `input=30:keydown KeyW,70:keyup KeyW,80:key KeyK,120:click 295 368` ↔ `--input "30:keydown
KeyW; …"` sends trusted input before the given frame (Playwright keyboard / mouse in Chrome, the OS-event path in the
engine); `end=a.b|c.d()` prints several probes; probes are chains with literal arguments
(`document.querySelectorAll('.mn-screen').item(2).className`, `dbg.scene().player.x.toFixed(2)`) or comparisons
(`dbg.scene()==null`); `__hit(x, y)` prints the element chain under a point; `trace=1;traceFile=f.json` ↔ `--trace 1`
(+ `--eval "JSON.stringify(__vt.trace)"`) histograms the `Math.random` call sites on both sides (diff them to find
where two runs part). `BDV_VT_INPUTLOG=1` logs each input with the element under it, `BDV_DOM_CLICKLOG=1` the
dispatcher's pointer events.

The captured frame is put in one state on both sides. The engine calls `DOM.settleAnimations()` (`settle=0` turns
it off): finite CSS animations, transitions and Web Animations are finished; infinite ones are pinned at t = 0;
SVG SMIL is paused at 0 s. `chrome_page.mjs` does the same, including `svg.pauseAnimations(); setCurrentTime(0)`.
localStorage is not saved under `--vt` (`storage=1` keeps it), because Chrome starts every page from a fresh profile
and a native save from an earlier run would change the page (Rocket Shop's CONTINUE button).

Flow additions (§14): `input=400:eval dbg.kill()` runs a game action between inputs (chrome_page.mjs the same; a promise
it returns is not awaited); `vtimers=1` puts the page timers on the virtual clock and runs the input / eval steps, the
spec's eval and the `end=` probes between frames, before the next frame's due timers, as Chrome's `--vtimers 1`;
IndexedDB is per page origin and, like localStorage, fresh under `--vt` unless
`storage=1`; chrome_page.mjs `--ls file` (localStorage in the engine's format) and `--state file` (Playwright storage
state) keep a save between Chrome runs.

### 10.7 Results (`tools/check_tsnet_web.cs`, screenshots in `netherreign/shots/tsnet/` and its `delvehold/`, `rocketshop/`; `punch-quest/shots/tsnet/`, `cult-lamb/shots/tsnet/`, `dive-or-die/shots/tsnet/`)

| game | modules | compile | what was compared | result |
|---|---|---|---|---|
| Netherreign | 319 | 0 errors | menu; `?quick=1&seed=7` start, 600 calm frames, 6 h (day) and 16 h (night) stepped | every Math.random count and sim digest = Chrome (17 342 → 17 367; 17 343 → 17 822, stepHash 2 295 625 732, 91 chars / 2 129 objects; 18 416; 48 585 / 102 259 001; 91 645 / 2 015 501 192). Screenshots, half-res mean abs: menu 0.7, quick start 1.3 (map 0.3) |
| Darker Below | 243 | 0 errors | menu over the 3D lobby (EffectComposer + bloom + grade), `?quick=crypts` raid | menu: 67 / 67 Math.random calls = Chrome, mean abs 1.2; raid: the generated dungeon = Chrome (3 961 calls when the raid starts), same view, HUD, hands and torch light, mean abs 1.4 |
| Nova Roma | 259 | 0 errors | menu, quick start | menu mean abs 0.5; quick start reaches the settlement view |
| Delvehold | 237 | 0 errors (its 4 TS errors compiled through, §10) | menu (pixel-art backdrop + DOM menu); `?quick=1&seed=1234` start + 120 frames; an expedition (`dbg.expedition('veil', 3)`: dungeon generation + 900 frames of play) | every Math.random count = Chrome: menu 1; quick 11 → 247; expedition 129 → 1 072. Mean abs: menu 0.5, quick 0.7, expedition 0.7 |
| Pummel Quest | 220 | 0 errors | Canvas2D-only pixel art (a 640×360 canvas scaled up by CSS), lazy `import.meta.glob` content, Web Audio synthesis. Title; `?quick=1&bot=1&seed=7` (240 and 1 800 frames); a boss (`dbg.queue('boss_cyclops')`, 1 200 frames); death → results (`__run.hero.hp = 1`); shop / customize / quests / stats / options; pause (Escape), keys and pointer halves through the OS input path (`__key` / `__click`); the audio engine's offline analysis (`__audio.analyze`) | Math.random = Chrome everywhere (1 280×720: title 4, quick 2 886 / 17 988, boss 449 → 9 816, death 2 474 → 2 849, pause 1 349 → 1 350, every input test; 1 600×900: quick 2 714, boss 10 874, death 2 469). Full-res mean abs (0–255): boss **0**, death → results **0**, customize / quests / stats / options **0**, quick 0.001, 1 800 frames 0.009, shop 0.005, title 0.04 (§10.10). Audio: all 82 analysed values (peak / RMS / loudness dB, durations, centroids, similarity, chain) = Chrome. The `?egg` event and the director viewer depend on Chrome's nondeterministic module registry order (§10.10) |
| Fold of the Lamb | 488 | 0 errors | played (1 280×720, `start=ready;vaudio=1`, scripted input): title → New Game → slot 1 by mouse clicks (the difficulty screen, backdrop-filter); the new game → intro text → Enter → the execution scene (alpha-to-coverage candles); `?quick=base` walk / Tab / Esc / B (build menu); a Gloomwood combat room (walk, 3-hit combo, roll, walk, attacks, heavy); the door room (walk to the Bogmire door, hold E); Lurgo (34 × Enter through the dialogue, then the fight); `?quick=arena` (walk, attacks, roll, heavy, curse) | probes = Chrome everywhere: the open screens, player (0.82, −21.20), (5.61, −4.79), (−4.53, −1.51), damage taken, enemies alive, Lurgo's hp 118.59 and position. Math.random = Chrome: menus 252, base 157, combat room 1 890, door room 179; intro 705–712 vs 705 and Lurgo 3 830 vs 3 898 (§10.8). Half-res mean abs: new game 1.2, base 0.9, intro 0.5, combat 1.7, door room 2.7, Lurgo 6.7 (VFX) |
| Dive or Die | 313 | 0 errors | played: the camp on day 3 (F / G breakdowns, Esc, O, a click on the Diving Deck); camp → Diving Deck → Dive by clicks → the dive HUD, swim; `?quick=dive` (swim, dash, lantern, next / previous tool, inventory); hold Space at the exit → the diving report; `?quick=tank` (swim, lantern) | probes = Chrome: `building:diving_deck`, `dive-hud` and the diver at (−117.6, −2.2) with 207 entities, (−123, −5) with the inventory open and 208 entities, `dive-result` / `surface`. Math.random within 0.1–0.5 % (camp 4 255 / 4 246, dive 12 668 / 12 670, exit 10 823 / 10 831, camp → dive 14 031 / 13 959; tank 177 / 188 — the audio beat grid and the dive's step phase, §10.8). Half-res mean abs: camp 1.2, camp → dive 3.8, dive 2.9, report 0.4, tank 1.6 |
| Rocket Shop | 268 | 0 errors | title (SVG / CSS logo, SMIL, DOM menu over the skyline); `?quick=1` street, 300 frames (MSAA + depth-texture ink outlines, bloom, grade, HUD); the campervan interior (`dbg.interact('bed')`); the refuel station on the bench (`dbg.machine('refuel_station')`: GTAO + OutlinePass + bloom + DOM panel); a job (clock in, accept an offer, open its module) | Math.random = Chrome: title 4 093 → 4 204, street 3 939 → 4 158, interior 8 024, bench 4 113. Mean abs: title 12.9 (its 8 Google Fonts fall back — the lettering), street 2.5, interior 1.0, bench 1.5. The job flow is checked natively (Chrome's offers depend on real-time timers). `viewer.html` (the device viewer, 279 modules) compiles and runs too |
| MALLEUS | 502 | 0 errors, 0 gaps | played at 1 280 × 720 (`start=ready;vaudio=1`, scripted input; part 11): the briefing closed by its button → walk (W) → the Bible (R); the Ledger (L) → Condemn (a click) → Escape → `dbg.session.dawn()` → the stake on the green (pyre phase, `dbg.timescale`); a stormy night (`--weather storm --hour 22`) with the torch (F); the priest's bed (`dbg.church.sleep`); the forest; the title. Also by hand: prayer (V), dpr 2, audio on | probes = Chrome everywhere (positions 224.17 / 12.81 — exact to 1e-14 —, `Barbara Beckin`, `pyre`, pyre at 197.514, day 2 06:36 after sleeping). Math.random within 0.1–0.4 % (sleeping 9 %, title 21 %: boot-length-dependent ambience, §10.12). Half-res mean |Δ|: village 5.9, pyre 3.1, storm 5.2, sleep 4.5, forest 5.7, title 2.4 |

### 10.8 Known differences and gaps

* **Text**: Google Fonts without a local TTF render from Chrome-exported glyph atlases (Cinzel 600 / 700 / 900); other
  families fall back (Darker Below's Crimson Text → Baskerville, so a few lines wrap differently). Glyphs are
  bilinear-resampled at non-native sizes: slightly softer than Chrome's.
* **Darker Below gameplay randomness** diverges after the raid starts (300 frames: 51 186 Math.random calls vs
  Chrome's 41 660, from 3 961 at the start for both); the picture matches, the cause is not found yet.
* **Rocket Shop's 8 Google Fonts** (Fredoka, Lilita One, Oswald, Special Elite, Permanent Marker, Caveat, VT323,
  Pacifico) are neither installed nor exported as glyph atlases: they fall back (Avenir Next, Impact, DIN Condensed,
  …). They are most of the title's difference (12.9 mean abs). With the same installed fonts on both sides it is 1.2.
* **SVG**: of SMIL only `<animateMotion>` runs (`<animate>` / `<animateTransform>` do not); no SVG `text-decoration`
  or `getComputedTextLength`.
* **A transform-animated DOM layer** (Rocket Shop's title `.beams`) loses its content left of x ≈ 20 for y 150–410 in
  live play (DomGpu's resampled-layer path; not reproduced from the extracted DOM). Settled captures are unaffected.
* **`new Proxy(…)` seen as a `Record<…>`** (not an object type) is a snapshot of the target, not live (a deviation
  is reported at the site).
* With `renderer.screenThroughEngine = true` (the engine post stack) the EffectComposer skips GTAOPass and OutlinePass.
* **WebGPU frame time**: an MSAA target with a depth texture is drawn twice — once multisampled, once single-sampled
  for the depth (Rocket Shop's ink target: 679 draws against GL's 349). A sample-0 depth-resolve pass
  (`texture_depth_multisampled_2d` → `frag_depth`) would remove the second draw. Delvehold's 33 small passes wait
  2.6 ms on the GPU against GL's 0.5 (§10.9).
* **Boot offset (Fold of the Lamb, Dive or Die)**: Chrome's asynchronous boot takes ~13–17 more virtual frames before
  `window.__ready` than the engine's, so absolute times differ by ~0.25 s after it: music placed on a beat grid of
  `AudioContext.currentTime` (a few notes more or less in a window: camp 4 255 vs 4 246 Math.random calls), Dive or
  Die's fixed-step accumulator phase (a swim takes a 1/60 s step more or less: tank x −16.02 vs −16.06), flicker phases
  on `performance.now()`. The gameplay probes after the input are equal; long runs differ by ≤ 1 %.
* **Fold of the Lamb's synth worker** renders SFX on a worker thread (both sides); a sound the worker has not
  delivered yet is rendered on the main thread, which draws `Math.random` — the intro's count is 705–712 in the engine
  (705 in Chrome, which varies too under load). Lurgo's fight differs by 2 % in VFX particles after ~700 frames
  (positions and hp equal).
* **GL frame time in Fold of the Lamb's combat room**: 7.2 ms against Chrome's 5.8 (WebGPU 4.0): GPU-bound on Apple's
  GL — the 4× MSAA half-float composer target (5.8 ms without MSAA) and the card shader's 24-light loop over large
  overdraw (§10.9).
* **DOM** (Fold of the Lamb, Dive or Die): installed fonts under `-webkit-font-smoothing: antialiased` draw ~13 % more
  ink than Chrome; synthesised small caps run ~1 px wide per 280 px; a backdrop-filter clips with the largest corner
  radius and the bounding rect of a rotated box; `mask-mode: luminance`, SVG `<mask>` references and the subtract /
  intersect / exclude composites are drawn as `add`; a mask on an inline box spanning lines uses its border box.
* **A window canvas below the device's pixel ratio** (Dive or Die caps its renderer at 1.5 on a dpr-2 display) is drawn
  at device resolution (2 940 × 1 630), not at its `canvas.width × height` (2 205 × 1 222) scaled up by the compositor as
  in Chrome: the last pass samples its inputs at the higher resolution (a slightly sharper picture; 0.1 ms in Dive or Die).
* **Gamepad**: `navigator.getGamepads()` maps the engine's Silk gamepads to the standard layout; no
  `vibrationActuator`; not tested with a device.
* Not supported in general: object literals whose function members use `this` through a `this:` parameter, class-to-
  class structural use beyond soft assertions.

### 10.9 Frame time

`--bench N [--bench-warm ms]` (engine-wide): hidden window, uncapped, the frame rendered into an offscreen target of
`--size`, a fence ring keeps ≤ 2 frames in flight; once the page is playing and warmed up, N frames are recorded and
one `[bench] {json}` line reports medians / p95 of the frame interval, update (the page's JS: `js` section), render,
fence wait, draw calls, CPU and GC. Chrome is measured with the same pages under `vtime.js` (rAF unthrottled).

`--bench-warm-frames N` warms up by frame count instead; with `--vt` (§10.6) on both sides (`chrome_bench.mjs --vt
--warmframes N`) the engine and Chrome then measure the same stretch of the game. `BDV_DRAWSTATS=1` adds per-section
timings and a per-pass / lane / program draw breakdown (`[drawstats]`); `tools/tsnet/web/chrome_draws.mjs` gives Chrome's
per-`render()` breakdown, `chrome_bench_page.mjs <url>` times any page (`--dpr 2`: a Retina window).

Netherreign `?quick=1&seed=7` under `--vt`, 1 600 × 900, Apple M4 (docs/audits/performance.md, update 2026-10-06):
compiled TS **5.2 ms** median frame against Chrome's **7.0 ms** in interleaved pairs (load 3–7: 0.75× Chrome in both
rounds; 8.6 ms before the draw-path work), **~230 draw calls** against Chrome's 1 463: the three renderer batches automatically (`renderer.autoBatch`,
same pixels) where it used to issue three's per-object draws plus one instanced draw per `BatchedMesh` geometry and pass
(1 769). Of the 5.2 ms: three's scene sync 1.6, draw lists + GL 2.1, game code ~0.8, DOM + present 0.4 — one thread,
where Chrome runs GL in its GPU process. The hand port (`src/Examples/Netherreign`, 470 draws) runs 4.3 ms on a quiet machine.

Darker Below's title menu (3D lobby through the EffectComposer + the DOM title screen): 18–23 ms → **4.4–5.8 ms**
(Chrome 7.3–7.7 ms in the same rounds) — the DOM compositor now blurs large radii at reduced resolution, keeps
filtered layers until their content changes and resamples transform-animated layers like Chrome. Nova Roma: 3.6–5.5 →
**2.4–2.6 ms** (Chrome 3.4–4.2). Darker Below's raid: ~12 → **6.5 ms** (Chrome 8.4); the game's own runtime geometry
generation allocates ~4 MB per frame there, and its GCs set the p95.

`--bench-ready station,bench` names the `window.game.mode` values that count as "playing" for pages that never use
that mode (Rocket Shop). Phase 3, 1 600 × 900, 600 frames, load ~5, Chrome = `chrome_bench_page.mjs`, median of 3 runs:

| page | GL | WebGPU | Chrome |
|---|---|---|---|
| Delvehold `?quick=1&seed=1234` (107 draws) | **1.48 ms** | 3.69 ms (GPU wait 2.57) | 2.6 ms |
| Rocket Shop `?quick=1` street (`--bench-ready station`) | **4.95 ms** (349 draws) | 6.23 ms (679 draws, §10.8) | 5.5 ms |
| Rocket Shop bench with a job's module (`--bench-ready bench --vt "…;eval=dbg.clockIn(); dbg.accept(0); dbg.open(0)"`, Chrome `--step`) | 13.2 ms | **8.6 ms** | 16.2 ms |

On GL the bench view's 13.2 ms is mostly the page's JS section (7.7 ms against 1.5 ms on WebGPU). That is not profiled
yet.

Fold of the Lamb and Dive or Die (1 600 × 900, 600 frames, load 3–4, no input, Chrome = `chrome_bench_page.mjs`, median
of 3 runs):

| page | GL | WebGPU | Chrome |
|---|---|---|---|
| Fold of the Lamb Gloomwood combat room (`--quick dungeon --biome gloomwood --level 1 --room combat`, 72–88 draws) | 7.1–7.3 ms (GPU-bound, §10.8) | **4.0 ms** | 5.8 ms (JS 5.3) |
| Fold of the Lamb base (`--quick base`, 117 draws) | 4.3 ms | **4.0 ms** | 7.6 ms |
| Dive or Die dive (`--quick dive`, 214 draws) | **3.15 ms** | 3.3 ms | 4.8 ms |
| Dive or Die camp (`--quick camp --day 3`, 66 draws) | 2.95 ms | **2.1 ms** | 3.9 ms |

**Retina (devicePixelRatio 2).** Every number above is at dpr 1. `--dpr 2` renders what a Retina window does (the CSS
size stays `--size`, the pixels double each way); `chrome_bench_page.mjs --dpr 2` is Chrome's side. Dive or Die's dive at
1 470 × 815 CSS px took **77 ms** a frame at dpr 2 on WebGPU (87 on GL) against 3.2 at dpr 1 — 4× the pixels, 25× the
time — and two engine bugs were behind it:

* **The DOM glyph atlas thrashed.** It was one 2048² R8 texture, restarted when full. At dpr 2 the dive HUD's text did not
  fit: the zone title ("THE SHALLOWS", 154 device px glyphs blurred for two text-shadows, σ 27 and 7) alone takes 2.6 M
  texels. So it restarted in every frame, and the painter re-walked the tree and rasterised and blurred every glyph again
  (`BDV_DOM_PROF=1 BDV_DOM_SPIKE=40`: `paint.text 76.9 ms×42  glyph.raster 37.8 ms×559  glyph.blur 36.0 ms×338
  glyph.atlasReset ×3` per frame; 28 MB allocated a frame). The atlas now starts at 2048 × the ratio (rounded up to a
  power of two: 4096² at dpr 2, the same room in CSS px²) and doubles instead of restarting when it fills again within 60
  frames of the last restart (up to 8192² or the device limit). `src/BdvEngine/Dom/Paint/Atlases.cs`.
* **The page saw devicePixelRatio 1 at boot.** Its module script runs in the engine's Init, before the first frame sets
  the window sizes, so `window.devicePixelRatio` read 1 and the game sized its renderer and targets for dpr 1 (1 470 × 815
  instead of the 2 205 × 1 223 Chrome uses: the game caps its pixel ratio at 1.5); nothing fires `resize` when only the
  ratio changes. The engine now publishes the first frame's ratio before Init (`Gfx.StartPixelRatio`, from `--dpr` /
  the offscreen target or the window's framebuffer), so pages size themselves as in Chrome. This made every game's dpr-2
  frame pay for its real resolution (it was rendering 1× and magnified before).

Dive or Die dive (`tsnet run … --bench 240 --size 1470x815 --dpr N -- --quick dive`; Chrome `chrome_bench_page.mjs
"…/?quick=dive" --size 1470x815 --dpr N`), median frame interval, min of 3 interleaved rounds, load 3–4:

| | GL | WebGPU | Chrome |
|---|---|---|---|
| dpr 1 | 2.7 ms | 3.2 ms | 3.2 ms |
| dpr 2, before | 87 ms (render CPU 84.5) | 77 ms (render CPU 74.3) | |
| dpr 2 | **7.1 ms** (render CPU 0.13, GPU wait 5.2) | **7.3 ms** (render CPU 0.32, GPU wait 5.1) | 6.0 ms (JS 5.8) |

At dpr 2 both backends wait on the GPU: the game's passes run at 2 205 × 1 223 (2.25× dpr 1's pixels) and the window at
2 940 × 1 630 (4×). The engine draws the window canvas at device resolution where Chrome draws its 2 205 × 1 222 buffer and
scales it; drawing it at the buffer size measured 0.1 ms less, so that is not the difference.

A Retina window (`--present-capture`) shows 60 fps (vsync) on WebGPU, 77 on GL, where it showed 12–13.

Guards: `tools/bench_backends.cs --dprs 1,2` measures every row at both ratios and flags a row whose frame grows more
than its pixels or whose CPU work grows with them (`--rows tsnet --backends webgpu --rounds 1 --frames 240 --size
1470x815` is the quick sweep of the eight tsnet games); `check_tsnet_web` part 8 checks the dive at dpr 2 (the page's
devicePixelRatio, the game's 1.5× targets, render CPU < 8 ms); `check_backends` row `tsnet_diveordie_dive_dpr2` compares
GL and WebGPU there. The sweep (WebGPU, one round each; "before" = the engine before both fixes, whose pages rendered at
dpr 1 inside a dpr-2 window):

| game (`bench_backends` row, WebGPU) | before dpr 1 | before dpr 2 | dpr 1 | dpr 2 | ratio | Chrome dpr 1 / 2 |
|---|---|---|---|---|---|---|
| Netherreign `?quick=1&seed=7` | 12.9 | 16.5 | 13.0 | 26.3 | 2.0 | 6.6–8.8 / 17.9–19.9 |
| Darker Below menu | 3.4 | 5.6 | 3.3 | 9.1 | 2.7 | |
| Nova Roma `?quick=1&seed=7` | 2.9 | 4.3 | 2.9 | 5.1 | 1.8 | |
| Delvehold `?quick=1&seed=1234` | 2.3 | 4.9 | 2.3 | 4.9 | 2.1 | |
| Rocket Shop street | 4.9 | 6.2 | 5.0 | 17.7 | 3.5 | |
| Pummel Quest bot run | 0.96 | 2.2 | 0.95 | 2.2 | 2.3 | |
| Fold of the Lamb base | 3.3 | 4.8 | 3.7 | 11.3 | 3.1 | 5.9 / 23.0 |
| Dive or Die dive | 2.2 | **77.2** | 2.2 | 8.1 | 3.6 | 3.2 / 6.0 |

(ms, median frame interval under `--vt`, 1 470 × 815 CSS px; "ratio" = dpr 2 / dpr 1, 4 = the pixels. The games that
size their renderer by devicePixelRatio cost more at dpr 2 than before because they now render at it. Netherreign and
Rocket Shop are GPU-bound at dpr 2 on GL too: 6.4 → 25.8 and 5.0 → 19.8 ms, 4.0× — their passes cost what their pixels
do, ~30 % more GPU time than Chrome's for Netherreign.)

### 10.10 Phase 4 — Pummel Quest (gaps found → fix)

Pummel Quest (`bdv-architect/punch-quest`, a Punch Quest clone: Canvas2D pixel art on a 640×360 canvas, DOM input,
every SFX and the music synthesized in JS into AudioBuffers, localStorage profile) runs unmodified: 220 modules, 0
errors. What it needed, by area:

**Compiler** (§10.4c): the `import.meta.glob` regex; instance method patching; class/interface downcasts that keep the
object (`softAs`: a downcast to a subclass is checked per access, never an InvalidCastException); `this` bound in
member-assigned function expressions; `{} as number`; void conditional statements; constraint classes never sealed;
helper parameters before `super`; overloaded interface methods; `await` of non-promises; nullable defaults (`rim:
number | null = null` became NaN → a black outline on a boss's shard sprite); `(o.ramp as RampName) ?? 'wood'`
(a stringified array); a dynamic array alias mutated through `Function[]` (hooks pushed onto a converted copy shifted
Math.random from frame 1); excess literal properties kept (coins were born grounded); destructured union payloads
(the HUD coin colour); explicit interface members dispatched by name (`botPress` not a function in the boss fight);
type guards through soft assertions (`dinoHazard`); global constructors on `window`; `clrApi()` failures cached (a broken
engine build made every lib symbol retry `dotnet build`). Repeat `tsnet run`: the compiled assembly is cached next to the
generated C# (`__tsnet_game.dll`): 14.7 s → 3.5 s. Found by the other games while gating this phase: an object literal's
member named `value` written through its own interface (`ctl.time.value = t` on a `{ value }` uniform kept in a field)
assigned C#'s setter parameter to itself (`set => @value = value`) — Netherreign's overlord flames stood still (menu
mean |Δ| 2.9 → 0.7 again); methods overriding an engine virtual (`InkRenderPass.render`, Rocket Shop) and optional
method declarations (`setFill?(…): void`, Nova Roma) are not listed as IJsObject method members; `typeof` of an engine
class held as a value is "function".

**Runtime / DOM / Web**: `Object.create`; `Date` setters (`setFullYear` … `setUTCMilliseconds`); `toString(radix)` integer
fast path; `JsDyn.Delete` of expandos; `Coerce` unwrapping views; fullscreen (`requestFullscreen`, `exitFullscreen`,
`fullscreenElement`, `onfullscreenchange`; `Engine.RequestFullscreen`); `requestIdleCallback` as Chrome schedules it —
once per frame, after the frame's timers and animation frames, in what the frame leaves of the refresh interval
(1–50 ms: the interval minus the frame so far and the last render), callbacks posted during an idle period wait for the
next one, `timeout` honoured (it ran as a chain of 0 ms timers inside one frame: the audio unlock then synthesized the
whole SFX bank, 1.6 s and 770 MB in one frame; now 34 ms, Chrome 191 ms; order checked against Chrome in the web
fixture: `timer1, raf, idle1, timer2, idle2`); `'x' in window`; localStorage
per page origin (`~/Library/Application Support/BdvEngine/web-storage/<project>-<hash>/localStorage.json`, or
`BDV_LOCALSTORAGE`), no longer one file in the working directory shared by every game; `CanvasRenderingContext2DSettings
.willReadFrequently` is tri-state.

**Canvas 2D — Chrome's GPU canvas.** A page's canvas in Chrome (154/155, Metal) is GPU-accelerated unless it asked for
`willReadFrequently: true`; without the attribute it moves to the software path at its second `getImageData`, and drawing
an accelerated canvas into a software one accelerates it again; an OffscreenCanvas stays accelerated (probed with 32×32
value grids, `scratchpad/aprobe`). Its arithmetic differs from Skia's software blitters by ±1 on every translucent draw:
a translucent solid fill is `round_even((s·a + d·(1 − a))·255)` in float (the colour's alpha 8-bit, `globalAlpha` as is),
an image draw scales by `globalAlpha` quantized to 8 bits and samples nearest exactly. `Canvas2D.EmulateChromeGpuCanvas`
(set by the web host; `BDV_CANVAS_GPU=0` → the software model the canvas gate's references use) picks the model per
canvas from `getContext` and tracks the switches. Pummel Quest's results screen went from mean 0.11 to 0, the boss fight
from 0.0019 to 0, the menus to 0. Also: sprite draws (unscaled, whole-pixel offset) take a fast path (opaque runs copied
as words) — `BDV_CANVAS_NO_SPRITE_FAST=1` for A/B; opaque fills write words; `Affine` no longer boxes.

**Web Audio**: `WaveShaperNode.curve` and `PeriodicWaveOptions.real` / `imag` are `Float32Array` (the web shape; a
`float[]` converts implicitly) — the game's limiter chain threw an InvalidCastException; `AudioBuffer.copyToChannel` /
`copyFromChannel` honour views over another buffer. `BDV_AUDIO_CAPTURE=out.wav` (+ `BDV_AUDIO_CAPTURE_SEC`) records what
the live context renders and prints peak / RMS per second / underruns at exit; with `--mute` nothing reaches the
speakers.

**Frame pacing (native runs)**: requestAnimationFrame timestamps are vsync-snapped (`WebClock`: whole refresh intervals,
k = round((wall − last) / interval), phase-locked, on a 1/1024 ms grid; the interval from the monitor or the measured
deltas snapped to 60 / 75 / 90 / 100 / 120 / 144 / 165 / 240 Hz). A 60 Hz fixed-step game takes one step per frame
(99.8–100 % of frames, GL and WebGPU) instead of the 0 / 1 / 2 steps the jittery wall clock produced (Chrome measured
61 % in the same setup). `BDV_WEB_NOSNAP=1` turns it off, `BDV_WEB_PACING=1` prints the distribution. WebGPU's swap-chain
frame latency is 1 and rises to 2 only after ≥ 4 missed vsyncs in 10 s with short frames (boot's first 3 s and frames
whose own work exceeded the interval do not count), back to 1 after 30 s clean (`BDV_WGPU_FRAME_LATENCY` pins it).
`BDV_FRAMELOG=f.tsv` logs every frame's phases (update, render, acquire, present, input events) and the page's rAF
timestamp, callbacks, canvas versions and GC counts.

**Measured** (Apple M4, load 3–4):

* Chrome comparisons: see §10.7 (`punch-quest/shots/tsnet/*_{chrome,engine}.jpg`).
* Audio: `__audio.analyze` of coin / hit_solid / explosion / whoosh_jab / level_up / combo_bust and the ruins / dungeon
  music (4 s): 82 / 82 values = Chrome. Live (27 s bot run, `BDV_AUDIO_CAPTURE` vs a ScriptProcessor tap in muted
  Chrome): peak −1.71 vs −1.79 dBFS, RMS −20.0 vs −19.3 dBFS (different bot actions), no dropouts, no clipping, 0
  underruns.
* Input: Escape (pause), KeyX / ArrowLeft / Space, pointer on the right / left half, right button: the same game state
  and Math.random count as Chrome after 45 frames (pointerdown → `setPointerCapture`, `getBoundingClientRect` →
  logical px, `contextmenu` prevented). Persistence: the profile saved by one run is loaded by the next (`storage=1`).
* Frame time, 1 600 × 900, 600 frames, `?quick=1&bot=1&seed=7`, one simulation step per frame (`--vt` / Chrome
  `chrome_bench_page.mjs --vt`): GL **1.69–1.71 ms**, WebGPU **1.67–1.69 ms** (p95 2.7–3.1), Chrome 1.7–1.8 ms
  (p95 2.8). CPU per frame: engine process 1.8–1.95 ms, Chrome's processes together 3.3–3.4 ms. Uncapped real time
  (mostly frames without a step): engine 1.0–1.27 ms, Chrome 0.3 ms on its main thread (1.1–1.5 ms CPU over all
  processes) — the engine rasterizes the canvas on the CPU in the same thread. Allocation: ~690 KB per stepped frame
  (byte[] of the game's per-frame canvases and Pix buffers), gen-0 GC every ~20 frames.
* Boot: first frame 3.4 → 1.74 s (Chrome ≈ 1.0 s); per-frame update at 60 Hz 11.2 → 4.3 ms p50 during real play.

**Known differences**:

* Nearest-neighbour scaling at exact texel boundaries (the canvas scaled 2.5× by CSS at 1 600×900, the HUD coin's pop
  scale, the shop's item icons): Chrome's GPU sampler rounds some boundary samples the other way — single pixel columns
  (shop: 0.005 mean).
* The title's torch flicker depends on how many frames the boot takes before the title scene starts (real-time loading
  in both browsers): 0.04 mean.
* After ~1 000 frames of bot play some coin pickups happen 1–2 frames apart (the HUD "+N" fade differs; state and
  Math.random counts at the end are equal): 0.009 mean at 1 800 frames. Not found yet.
* `?egg` / the director viewer: Chrome's content registry order depends on which concurrent dynamic import
  evaluates first (it varies run to run in Chrome itself); the engine uses the glob's call order.
* GPU-canvas emulation covers blending and nearest sampling: anti-aliased edges (clips by paths, fractional rects,
  arcs) keep Skia's software coverage (Chrome's GPU differs by up to ~20 on edge pixels); `alpha: false` canvases keep
  an alpha channel (a `clearRect` / `copy` on them is transparent, Chrome's is opaque black).
* `Date` is UTC-only (local-time getters / setters = UTC ones).

### 10.11 Fold of the Lamb and Dive or Die (gaps found → fix)

Fold of the Lamb (`bdv-architect/cult-lamb`, a Cult of the Lamb clone: painted cards in 3D with alpha-to-coverage on an
MSAA composer target, DOM menus, a synth worker; 488 modules) and Dive or Die (`bdv-architect/dive-or-die`, SINK or SWIM:
a 2D side view on three.js, multiple render targets, a DOM camp and HUD with masks and backdrop blur, WebAudio
synthesis; 313 modules) run unmodified: 0 errors. Played against Chrome with scripted input (§10.6, §10.7); gate
`check_tsnet_web` parts 7 and 8, `check_backends` rows `tsnet_cultlamb_*` / `tsnet_diveordie_*`.

**Compiler** (each with a `tests/phase5_*.ts` differential test):

* **An assertion to a type parameter** (`return d as T`, Dive or Die's `bdata<T>()` over saved building data — a diver's
  death stopped at a black screen: `Unable to cast JsRecord to LighthouseData` while passing the day) goes through
  `JsDyn.Coerce<T>` like every other assertion: the value passes as itself when it is one, a plain object becomes a view of
  the shape (the shapes a type parameter that values are asserted to is instantiated with — also through other generics —
  stay interfaces with views, so writes through the result reach the stored object, as in JS), a number converts; a T's
  value asserted to another type likewise. It was a C# cast — `phase7_generic_assert` (interface, class and record T).
  A view's array or record member over a dynamic one (saved data read back by `JSON.parse`: `data.cands` as `string[]`,
  `progress` as `Record<string, number>`) is converted once and the typed copy replaces it in the object
  (`JsMaterialize.Field`), so `push`, `[i] =` and `[k]++` through the view reach the object and the next read; another
  reference to the original dynamic array taken before that does not see them.
* Excess properties of an object literal typed as an interface survive (Rocket Shop's `_dev`): read back dynamically,
  listed by `Object.keys` / JSON / `in`, copied by spreads and `Object.assign` (`JsObj.SpreadExtras`) —
  `phase5_excess_props`.
* Interfaces extending built-ins or engine classes (`interface Thenable extends Promise<T>`, `interface SlashMesh extends
  THREE.Mesh`, arrays / maps / sets with extra members) are the built-in / engine type, extras in expandos —
  `phase5_builtin_iface`.
* Spread arguments of unknown length into fixed parameters, tuples spilling into a rest parameter, spreads into delegate
  calls (packed into one array read per position) — `phase5_spread_args`.
* Code before `super(…)` and `super` on several paths (`if (a) super(x); else super(y)`): one constructor per path,
  selected by an early-path index — `phase5_super_paths`.
* `C.prototype.m = f` (instance methods patched at run time, also methods inherited from engine classes) and
  `C.prototype.m` reads — `phase5_proto_patch`.
* Generic classes instantiated with `any` or a union of classes (`MenuScreen<any, any>`) erase to their constraints;
  generic method bindings too — `phase5_generic_erasure`.
* A fixed-arity function passed where a rest-typed one is expected (`const safe = <A extends any[]>(fn: (...a: A) =>
  void) => (...a: A) => …; events.on(name, safe(cb))`) reads the rest array's elements: every audio hook of Dive or Die
  (`on(EV.sceneEnter, …)`) received the argument array and never started the ambience — `phase5_generic_rest_wrapper`.
* Misc (`phase5_misc`): a never-narrowed variable takes the target type's default; `void` identifiers; optional calls of
  engine methods; `async` overrides of `void` base methods; optional-before-required parameters in overrides; base type
  arguments substituted in override signatures; a `declare` field over an engine member emits no storage (`declare
  uniforms: …` hid `ShaderMaterial.uniforms`); redeclared narrower fields are views of the base field; `{ value }`
  literals in an untyped context are `THREE.Uniform`s (shared uniform objects stay shared); numbers into string-union
  web members (`ctx.fillStyle = 0`); `Number.isFinite` on an expression.

**Engine**:

* Js: `JsDyn` finds expando methods, binds constrained generic methods to the argument types, reads / writes members a
  TS class inherits from an engine class, coerces `{ value }` objects to `Uniform`s and DOM collections to arrays;
  `JsClr.Unview` / `IJsClrView` (a structural view back to its engine object); `Object.defineProperty` and
  `Reflect.getOwnPropertyDescriptor` through views and expando accessors; `Date#toLocaleTimeString(locales,
  options)`, `toDateString()`, `toTimeString()`.
* DOM: the Gamepad API (`navigator.getGamepads()`, standard mapping); `querySelector` / `querySelectorAll` on every
  `Node` (ParentNode); CSS masks (`mask`, `-webkit-mask`, every longhand) as alpha masks with background tiling;
  `backdrop-filter` (blur + colour-matrix functions, read from the target under the box, never cached); `-webkit-text-
  stroke` with `paint-order`; `-webkit-font-smoothing`; synthesised `font-variant: small-caps` / `all-small-caps`;
  inline `<svg>` without width / height sized like Chrome; finished `@keyframes` animations stay finished across
  restyles (a class change replayed the menu items' entry animation and moved them off the cursor: the New Game click
  missed); per-corner radii on overflow clips; a layer's mask upload no longer rebinds the glyph atlas unit; 20 more
  Chrome-exported font atlases (`assets/ui_fonts/`, exporter in `assets/ui_fonts/export/`), merged from every atlas
  folder.
* Canvas2D: `roundRect` with array / `{x, y}` radii; `strokeText` with atlas fonts; `ImageData.data` is iterable
  (`Array.from(imageData.data)`).
* three: multiple render targets (`WebGLRenderTarget({ count })`, `textures[]`, MSAA MRT, `readRenderTargetPixels(…,
  textureIndex)`, WebGL 2's missing-output rule for count > 1); `material.alphaToCoverage` (`Material.AlphaToCoverage`:
  GL `SAMPLE_ALPHA_TO_COVERAGE`, WebGPU `alphaToCoverageEnabled` on multisampled targets — the candles' glow was a
  solid disc); `renderer.capabilities.getMaxAnisotropy()` / `getMaxPrecision()`.
* Web host / harness: `start=ready`, `vaudio`, `input=`, `end=a|b`, chain probes and comparisons, `__hit`, `trace=1`
  (§10.6); `WebAudio.LiveOutput.Deterministic` / `PumpAll`.

### 10.12 MALLEUS (gaps found → fix)

MALLEUS (`bdv-architect/malleus`, an original first-person witch-hunt horror: an open autumn valley streamed in cells, three
r186 with SunLight cascades, ShaderLib / ShaderChunk patches for a shared height fog and wind, volumetric clouds in
WebGL3DRenderTargets, an EffectComposer, 11 kinds of module Web Workers building terrain, trees, villages, the church, the
wildlife and the audio, IndexedDB inside workers, and meshoptimizer's WebAssembly for automatic LODs; 502 modules, ~107 k
lines) runs unmodified: 0 errors, **0 gaps** (first try: 0 TS→C# errors but 67 gaps and 151 C# errors), on WebGPU and GL.

**Compiler** (`tests/phase9_*.ts`, differential):

* **Optional methods implemented by subclasses** (`update?(dt): void;` in `Entity`, a body in `Actor`, `e.update = undefined`
  after an error): the stub root holds the slot, a dispatcher and a virtual `__orig_m` (TypeError: "not a function") that
  subclass bodies override, plus `__pv_m` — the prototype's method as a value — so `e.update && …`, `typeof e.frame`,
  `e.dispose?.()` and `super.update()` see the subclass's method as JS does. Assigning undefined hides it (`JsSlot`: a marker
  delegate; null = no own property). Before, `if (e.update)` was false for every villager and animal (`phase9_method_slots`).
* **Replaced methods across hierarchies**: abstract roots overridden by class expressions (`new (class extends FxBase {
  update() {…} })()`), receivers typed by a type parameter (`withHaze<T extends FireFx>(f: T)`: `f.update = …`), and a class
  method named like a replaced interface method only gets a slot when its class can be that interface (`Gen.pick<T>` beside
  `Rng.pick`: was a duplicate generic member).
* **Generic interface methods assigned functions** (`r.pick = arr => …` on a callable `Rng` with `pick<T>(…)`): T is erased like a
  generic function value's. A dynamic call passing an array of another element type to such a function works on a converted
  copy whose content is written back (in-place shuffles reach the caller's array; `r.shuffle(a) === a`).
* **Erased generic classes keep their constraint** (`Registry<T extends { id: string }>` also named `Registry<any>`): the
  erased argument is the constraint's interface (it satisfies the C# `where`), and every instantiation's type flows into it.
* **`any[]` returned as a typed array is the same array** (`mobs = (): MobRec[] => (ext().mobs ??= [])`): the typed copy mirrors
  pushes / splices / sorts / length changes into the original (`JsArray._mirror`) — the night's mob was pushed into a copy and
  never existed. A value stored through a mistyped container (`geos.set(id, parts as any)` with `Map<string, Geometry[]>`)
  converts back to itself (`phase9_any_array_alias`).
* **Built-ins**: optional calls of library methods (`world.buildings?.values?.()`, `p?.catch?.(…)`); typed-array
  constructors with run-time arguments (any, unions, `new C(n)` with `C = Float32Array` — the constructor as a value is its
  System.Type; `JsTyped.New`), `.keys()` / `.values()` / `.entries()`, a union of typed arrays (`Float32Array | Uint8Array`:
  `.buffer`, `.byteLength`, methods), `ArrayBuffer.slice`, `Promise.allSettled` results, `[0.8, 0.8, 0.8]` for a `C3 | C3[]`
  parameter is the tuple (`phase9_builtins_misc`).
* **Engine bindings**: `ShaderLib` maps to the engine's ShaderLibrary; an engine dictionary asserted to a record of shapes
  (`THREE.ShaderLib as unknown as Record<string, { uniforms: … }>`, `UniformsLib.fog as Record<…>`) stays the dictionary, so
  `Object.assign(lib.uniforms, UNI)` reaches the built-in materials; `Object.assign(el.style, { … } as CSSStyleDeclaration)`;
  engine lists' `length = 0`; one dynamic argument for a `params T[]` parameter (`group.add(p.obj)`); a record into an engine
  `Dictionary<string, object>` (`m.defines = defs`); a field holding an unrelated engine class through an assertion
  (`this.cord = new THREE.Line(…) as unknown as THREE.Mesh`: stored as the common base, Mesh members read softly);
  `DedicatedWorkerGlobalScope` = the worker scope; `HTMLOptionElement(text, value)`, `onpointerenter` & co.
* **npm packages implemented by the engine** (`clr.ts` NPM_MODULES): `import { MeshoptSimplifier } from 'meshoptimizer'` binds to
  `BdvEngine.Npm.Meshoptimizer` (it compiled to `null` silently before; §10.12c).
* **Runaway recursion is a RangeError, as in browsers** (`recursion.ts`, `phase9_stack_overflow`): a .NET stack overflow
  kills the process (MALLEUS's dialogue menu once recursed `menu → lazy → back → menu …`: Chrome threw `RangeError("Maximum
  call stack size exceeded")`, the game's try/catch logged it and play went on; natively the game died). Every compiled
  function on a cycle of the call graph starts with `JsStack.Check()` — one compare of the stack pointer with a per-thread
  limit that keeps an eighth of the stack (256 KB – 2 MB) for the catch — and so does every dynamic call (`JsDyn.Call` /
  `CallMethod`). The graph over-approximates JS dispatch: calls resolved to declarations (imports followed), a member call
  to every function-like member of that name, and an edge from a function to each function it creates (callbacks
  usually run while their creator does: `walk(n) { n.kids.forEach(k => walk(k)) }`, `menu → lazy → back`). MALLEUS: 3 992
  of its functions check, ~16 000 checks per frame in play (≈ 16 µs). Worker threads get 64 MB stacks (the page runs on
  the main thread: 8 MB on macOS). `--no-stack-check` (tsnet build) leaves the checks out.

**Runtime**:

* **Web Workers get their own module instances**: every module a Worker script's static closure reaches keeps its state per
  thread (`[ThreadStatic]` module fields and evaluation flag, `Compiler.workerClosure`), as a browser worker has its own
  module graph — three wildlife build workers sculpting at once shared module scratch vectors before. Each worker thread
  has its own event loop (`JsEventLoop.EnterWorkerThread` / `RunWorkerTurn`: promise reactions, tasks, IndexedDB requests),
  its own `Math.random` (never the page's seeded one under `--vt`), `MessageEvent.target`; pooled temporaries are taken
  atomically. `BDV_WORKER_STATS=1` prints per worker turns / allocation at exit.
* `JsDyn.Coerce`: typed arrays to engine number lists and to other typed-array types, engine string-keyed dictionaries
  (Uniforms) to records, JS arrays to engine `List<T>`; `JsDyn.Get` indexes engine lists / .NET arrays (`for (const [i, j, k]
  of triangulateShape(…))`); an accessor defined with a setter is writable (`gfx.post.vignette = …` through defineProperty);
  `ShapeUtils.triangulateShape` drops the caller's duplicated closing points (three's in-place `removeDupEndPts`).
* DOM/CSS: **`::first-letter`** (the dialogue's blackletter initial `.hud-dlg-page .who::first-letter`, coloured initials of
  notes and cards): the first letter (with the punctuation before it) of a block's first text goes into an inline box
  styled by the pseudo-element; the text box starts after it (`LayoutBox.FirstLetterBox` / `TextSkip`).
* DevConsole: a page whose code uses `'F12'` (MALLEUS's photo key) keeps it — **Shift+F12** toggles the overlay console there.
* Fonts: Chrome glyph atlases for UnifrakturMaguntia and Uncial Antiqua (`assets/ui_fonts`, exporter `FONT_PAGE_ML`).
* Tools: `--bench-ready __ready` (measure once `window.__ready`), `chrome_bench_page.mjs --ready 1`; JsProf profiles the
  page's thread only; `--vt` evals take JS indexes (`dbg.villagers._m.allMobs()[0].lit`, the spelling Chrome's eval needs
  too). `--title` reaches the page as `?title=` (it was a window-title host flag, so MALLEUS's `-- --session new --title 0`
  still showed the title screen; a page's window title is its `document.title`).

### 10.12b Engine (three) additions for MALLEUS

Every three.js feature MALLEUS uses that the engine lacked, added with three r186's names, shapes and behaviour (ported
from its sources, compared with Chrome). The compiler binds them directly (no gaps); `tools/check_three.cs` part 3c renders
each against a Chrome capture of the same scene on WebGPU and GL (`tools/baselines/three/pages/{sun,volume,globals,reflector}.js`
→ `ts_*.png` by `node tools/baselines/three/ref.mjs <page>[?query]`; the sketches are `sketches/three_{sun,volume,globals,reflector}.cs`).

* **Shadow maps the three way** (`Three/Renderers/WebGLRenderer.Shadows.cs`, a port of WebGLShadowMap): `SunLight` and
  `PointLight` shadows are rendered by the renderer itself into `light.shadow.map` (a WebGLRenderTarget with a 24-bit
  DepthTexture), before the scene, with each caster's depth material — `customDepthMaterial` / `customDistanceMaterial`, else
  three's MeshDepthMaterial / MeshDistanceMaterial (unique clones when a map / alphaMap + alphaTest, displacement or clipping
  apply; `shadowSide` / the flipped side), `onBeforeShadow` / `onAfterShadow` instead of `onBeforeRender`, layers tested
  against the view camera, LODs at the view camera's levels. The lit programs sample the maps with three's own chunks; the
  hardware comparisons of PCF (`sampler2DShadow`) are made by hand on the depth texture (`ProgramBuilder.ManualShadowCompare`
  rewrites the current `shadowmap_pars_fragment`: a bilinear 2×2 compare per Vogel tap = hardware PCF with LinearFilter).
  `renderer.shadowMap.autoUpdate` / `needsUpdate` and `shadow.autoUpdate` / `needsUpdate` act as in three (MALLEUS updates
  once per frame and reuses the maps in its viewmodel pass; the live cascade matrices of the last update are used).
  `renderer.compile` / `compileAsync` (a resolved promise: programs compile at first use), `renderer.extensions`
  (`has` / `get`, Chrome's WebGL 2 set), `readRenderTargetPixelsAsync` (a JsPromise of the buffer).
  The first shadow-casting DirectionalLight still uses the engine's sun shadow map (unchanged; no custom depth materials).
  Shadow-map renders sync the scene into a separate engine tree (`Object3D._shadowBridge`: depth-material components never
  churn the colour tree's) and skip the render-list sort (depth does not depend on draw order): 4 000 meshes + 4 000
  instances, 2 cascades of 2048² — ~4 ms CPU per cascade, the colour pass ~7.6 ms.
* **`SunLight` + `SunLightShadow`** (`Three/Lights/SunLight.cs`, verbatim): 2 cascades in a 2×1 atlas fitted to the view
  camera up to `shadow.camera.far` (practical split scheme, rotation-stable spheres snapped to the texel grid, a caster
  ceiling one shadow range toward the light, 10 % fade bands, viewports inset by the filter radius), shaded through
  `NUM_SUN_LIGHTS` / `NUM_SUN_LIGHT_SHADOWS` / `sunShadowMap` / `sunShadowMatrix` / `sunShadowCascade`. `LightShadow` has
  three's `getViewportCount / getCamera / getFrustum / getViewport / getFrameExtents / updateMatrices / _updateMatrix`.
  Test page: mean |Δ| 0.001 (peak 1) on both backends.
* **Point-light shadows**: three's 6 cube cameras render into a 3×2 atlas of faces (the engine has no cube depth textures);
  `getPointShadow` looks the face up by hand (GL's major-axis rule) with the same 2×2 compares, clamped to the face.
  `MeshDistanceMaterial` (+ the `distance` program: `referencePosition` / `nearDistance` / `farDistance` from the light).
  MALLEUS's default quality ('medium', in Chrome too) has no point shadows; 'high' / 'ultra' do (the torch). Mean |Δ| 0.001.
* **`THREE.ShaderLib`** (`Three/Materials/ShaderLib.cs`): r186's entries (merged clones of UniformsLib groups, program
  sources), created with UniformsLib. Built-in materials take their program sources and a clone of their entry's uniforms
  from it (three's `cloneUniforms`: math objects cloned, anything else by reference); uniforms an entry has beyond r186's
  (MALLEUS's `Object.assign(ShaderLib[k].uniforms, UNI)`) are uploaded like a ShaderMaterial's, and `onBeforeCompile`
  receives that clone. Uniform values may be plain JS objects `{ x, y, z, w }` (vec2/3/4 by the GLSL type; compiled literal
  classes read through cached field accessors) and Float32Arrays (mat4 / arrays) — live by reference. ShaderChunk patches
  reach every program (chunks are resolved at compile time). Mean |Δ| 0.005 GL / 0.000 WebGPU.
* **`Data3DTexture` + `WebGL3DRenderTarget` + `sampler3D`** (`Three/Renderers/RenderTargets.cs`, `Bridges.cs`
  `Get3D`, `Graphics/Texture.cs` `Create3D` / `Update3D` / `CopyFromReadFramebuffer`): 8-bit / half / float volumes with
  `wrapR`; `setRenderTarget(rt3d, layer)` renders into a slice-sized attachment copied into the slice afterwards
  (`glCopyTexSubImage3D`; WebGPU: a texture-to-texture copy, `RhiGl.CopyTexSubImage3D`). `precision highp sampler3D;` /
  `texture` / `textureLod` translate on both backends. Mean |Δ| 0.000.
* **`DataTexture.mipmaps`**: `{ data, width, height }` levels uploaded as the mip chain (no generated mipmaps;
  `TextureOptions.ManualMipmaps`, `Texture.UploadLevel`). **`new THREE.Camera()`** is concrete (identity projection).
* **`MeshSurfaceSampler`**, **`DecalGeometry`** (`Three/Addons/`, verbatim; the sampler captures `Math.random` like three and
  keeps its distribution in a Float32Array, so the same faces are drawn).
* **`Reflector`** (`Three/Addons/Reflector.cs`, verbatim: oblique near plane, texture matrix, `clipBias`, MSAA HalfFloat
  target, shadows not re-rendered). Its `onBeforeRender` renders the scene *inside* the render that syncs it: immediate renders
  are re-entrant (per-depth frame state; a render that saw another one start during its sync re-syncs its objects without
  hooks). Since the engine draws a render after all its hooks ran (three draws each object right after its hook), a
  reflection rendered inside another reflector's render goes to its own target and the outer render's texture / matrix are
  restored once that inner render has drawn (`WebGLRenderer.AfterCurrentRender`). Two mirrors reflecting each other: mean
  |Δ| 0.003.
* **Item hooks follow three's render lists**: an object's `onBeforeRender` / `onAfterRender` and its materials'
  `onBeforeRender` run only when three would draw it — `frustumCulled` objects outside the render camera's frustum
  (bounding sphere, sprite quad) get no hook calls.
* **A null ShaderMaterial sampler reads zeros**: three binds its empty texture there (`v || emptyTexture`: (0, 0, 0, 0));
  the engine binds 1×1 zero textures for `sampler2D` / `sampler3D` / `sampler2DArray` uniforms whose value is null, instead
  of leaving the unit's previous texture bound (a 3D texture left there made a `sampler2D` read the RHI's white fallback).
* **[webgpu] Feedback guard**: a multisampled target with a depth texture renders its depth in a second, single-sampled pass
  into its own framebuffer. Materials that sample that target's resolved depth / colour while drawing into it (soft particles,
  MALLEUS's FX pass) would make WebGPU reject the submission (conflicting usages, a wgpu panic). Such a slot now reads its
  fallback in that pass only; the pass only fills the depth texture. `BDV_RHI_FEEDBACK=1` logs the slots. The guard
  is the open pass's and is cleared when it ends — a blit / mip pass afterwards (e.g. the editor's model thumbnails,
  rendered then downscaled) samples what that pass drew, legitimately.
* **Long timers count from the page clock**: a `setTimeout(fn, ms)` with `ms` ≥ 1000 counts from `performance.now()` at the
  call; its base is never more than 100 ms behind it (`JsTimers.Clock`, `LongTimerMs`). The frame-driven timer clock alone
  stayed seconds behind after a long boot inside one frame, and MALLEUS's 25 s load-gate timeout fired after 3 s. Shorter
  timers keep the compressed frame clock: a `setTimeout(next, 1)` after a slow first task (seconds here, milliseconds in
  Chrome) still runs before the next frame, as in Chrome (Darker Below's Math.random count at clock start). `--fixed-dt` and
  `--vt … vtimers=1` keep purely virtual timers.
* **IndexedDB across worker threads**: one database's opens / upgrades / deletes and its transactions run one at a time across
  the page and its workers. Each step runs on the loop of the thread that asked for it (`JsEventLoop.LoopRef`). Before this,
  two workers opening a new database both got `upgradeneeded` (ConstraintError on `createObjectStore`).
* **InstancedMeshes with many custom attributes** (MALLEUS's crows: 3 vertex + 4 instance attributes on a
  MeshPhysicalMaterial; its animals: 7 on a skinned-in-shader MeshStandardMaterial): three's instanced programs read only
  `instanceMatrix` (slots 5–8) and `instanceColor` (13), so slots 9–11 (the engine's instance normal matrix, which three
  does not use) and 12 without vertex colours are free for custom attributes — 7–8 instead of 4
  (`AttributeLayout.PoolInstancedThree`). Before, such programs had no instanced variant and the meshes were **not drawn**
  (every crow and farm animal was missing natively). OpenGL on macOS counts `gl_InstanceID` / `gl_VertexID` as
  attributes: a program using all 16 slots that reads them does not link — it is rebuilt without `instanceColor` (its
  colours are then ignored; WebGPU has no such limit). WebGPU: a draw may use as many vertex buffers as the adapter allows
  (31 on Apple GPUs; `GpuCapabilities.MaxVertexBuffers`), not WebGPU's guaranteed 8 — the animals' 9 buffers were skipped.
* **Multisampled targets with a depth texture on WebGPU** (MALLEUS's composer target: `samples: 2` + a DepthTexture for
  its soft particles, rendered into three times a frame — world, FX layer, view model):
  * Depth is resolved like WebGL's blit — sample 0 of the multisampled depth, written as `frag_depth` by a full-screen
    triangle (`RhiGl.DepthBlit.cs`; whole-surface blits of depth-only formats, also single-sampled copies). Before, the
    renderer drew every render into such a target a second time, single-sampled, only to fill the depth texture: the
    forest's world pass ran twice — about 12 ms of GPU per frame (`BDV_DUAL_DEPTH=1` keeps the old path).
  * `samples: 2` is 2× again (WebGPU core offers 1 and 4; with wgpu's TextureAdapterSpecificFormatFeatures Metal adapters
    offer 2 — `GpuCapabilities.MultisampleCounts`, `BDV_WEBGPU_MSAA2=0` for 4×), as WebGL renders it: half the
    multisampled bandwidth of the forced 4×.
  * `BDV_GPUTIME=1`: GPU time per labelled render (three's renders into targets, shadow maps, MSAA resolves, the engine's
    frame) through timer queries, averaged and printed every `BDV_GPUTIME_FRAMES` frames; `BDV_GPUTIME=2` (GL) times every
    draw, labelled by program — the forest's top costs were the birch leaves (4.6 ms), the terrain's one batched draw
    (4.4 ms) and the shadow casters (~3 ms), the same work Chrome does. (WebGPU's pass timestamps on Apple GPUs overlap
    — compare shares there, or use GL.)
* **GL: texel uploads never make the CPU wait** (`GfxContext.TexSubImage2DStreamed`): Apple's OpenGL makes a
  glTexSubImage2D / glTexImage2D from client memory into a texture that queued or in-flight GPU work samples wait for
  that work. MALLEUS redraws a 512² canvas texture and the HUD candle every frame: 18–30 ms of main-thread waiting per
  frame, CPU and GPU running one after the other (forest 37 → 20 ms on GL). Texture updates (bytes and floats, dirty
  rows of canvases) and glyph-atlas uploads now go through a pixel-unpack buffer orphaned per upload — the copy runs on
  the GPU timeline, as WebGL / ANGLE do. (Re-specifying with glTexImage2D, or rotating textures, still waited.)
  `BDV_GL_SLOWTEX=1` reports client-memory uploads that took over 2 ms, with their callers.
* **Per-frame cost of big three scenes** (MALLEUS: ≈1300 meshes, 223 InstancedMeshes, 66 skinned; the scene rendered by
  two SunLight cascades, the main pass, an FX-layer pass and a view-model-layer pass each frame):
  * `Math.max(a, b, c)` / `Math.min` compile to allocation-free overloads (3 / 4 arguments, `params ReadOnlySpan<double>`).
    The `params double[]` form allocated an array per call; in a worker's inner loop that meant 80 MB per frame and about
    10 garbage collections per frame, which also pause the page.
  * One scene walk per render collects the lights; the shadow casters and the render's PrepareFrame both use it. A
    shadow-map render no longer repeats `scene.updateMatrixWorld()` or the light walk, as in three's WebGLShadowMap.
  * A subtree with nothing drawn in a render (another layer; no casters in a shadow map) is hidden as a whole: no matrix
    rebake, no collection, and its components stay attached (no detach / attach churn between the passes of one frame).
    Hand-set matrices (`matrixAutoUpdate = false`) are decomposed only when they change.
  * `SimObject.RebakeMatrices` uses one lazy-matrix epoch per walk, so matrix reads next to frozen (hidden) subtrees are
    field reads.
  * Village at 1600×900 under `--vt`, before → after: GL 57 → 45 ms per frame, WebGPU 84 → 56 ms (dpr 1). At dpr 2: GL 63 → 45 ms,
    WebGPU 87 → 55 ms. Forest: GL 51 → 30 ms, WebGPU 47 → 42 ms (dpr 1).
  * What is left on WebGPU is mostly wgpu-native's per-command CPU cost on the main thread:
    `RenderPassEncoderSetVertexBuffer` (one call per attribute per draw) and `CommandEncoderFinish`.
    `BDV_WEBGPU_ASYNC=0` measured slightly faster on a busy machine (the submit worker contends for wgpu's locks).

### 10.12c WebAssembly and npm modules

tsnet does not compile npm JavaScript; an npm package a game imports is an engine module with the package's API
(`tools/tsnet/src/clr.ts` NPM_MODULES binds the import). Packages that ship WebAssembly run their own bytes on the
engine's WebAssembly runtime, so their results are a browser's.

* **`BdvEngine.Wasm`** (`src/BdvEngine/Wasm/`): `WasmModule.Compile(bytes)` parses the binary format (all MVP sections,
  data count, passive / declarative segments, multi-value block types) and compiles every function to a static .NET
  method in a collectible dynamic assembly (`WasmCompiler`): operands of straight-line code stay on the IL evaluation
  stack, `local.get` and constants are emitted only where used, and control flow carries operands in typed IL locals
  (one per depth and type), so every label is reached with an empty IL stack; memory accesses are inline IL with no
  helper call — the bounds check is the array access of the last byte (`ldelema mem[ea + size − 1]`, its
  IndexOutOfRangeException reported as the trap) and the unaligned load / store goes through that reference moved back
  to the first byte; integer division / remainder trap inline, bit counts / rotations / float min, max, nearest,
  copysign, sqrt use the BCL's JIT intrinsics, truncations and unsigned conversions follow the specification
  (`WasmOps`). `call_indirect` goes through a table of function pointers (`calli`) after a structural signature check.
  Supported: MVP, sign extension, non-trapping float-to-int, bulk memory, mutable globals, funcref tables, extended
  constant expressions; not SIMD, threads, exceptions, tail calls (a `WasmCompileError`). `WasmInstance(module, imports)`
  holds memory (`WasmMemory.Buffer`, replaced on growth), globals, tables; `Invoke(export, args…)`. Traps are
  `WasmTrap`. It needs dynamic code (Reflection.Emit): the tsnet runner has it; a file-based app needs
  `#:property PublishAot=false`.
* **`meshoptimizer`** (npm 1.1.1): `BdvEngine.Npm.Meshoptimizer.MeshoptSimplifier` (`src/BdvEngine/Npm/Meshoptimizer.cs`)
  — the package's `meshopt_simplifier.js` ported line by line (assertions, `sbrk` allocations, copies, flag bits,
  `[indices, error]` results as 2-element JS arrays) over the WASM it embeds (`MeshoptSimplifierWasm.g.cs`: its packed
  string + decode table, regenerated by `tools/npm/gen_meshopt.mjs`). `ready` is already fulfilled when it can be read
  (the module is compiled and instantiated synchronously on first use: awaiting it continues on the awaiting thread's
  own loop, workers included); one instance per thread, so worker threads simplify concurrently.
* **Gate** `tools/check_wasm.cs` (~20 s): every numeric operator of `tools/baselines/wasm/ops.wasm` on edge-case
  operands plus memory / control-flow / table / global probes — 19 109 results identical to V8 (floats by bit pattern,
  traps where V8 traps; `ops_ref.mjs` builds the module and the reference); every MeshoptSimplifier call on a sphere, a
  20 480-triangle torus and a terrain — indices (sha256), counts and errors identical to Node (`meshopt_ref.mjs`); 4
  threads at once. Speed: the IL has to stay under the JIT's MinOpts thresholds (60 000 IL bytes, 20 000 instructions,
  8 000 local references, ~2 000 blocks — not configurable in release runtimes; `BDV_WASM_DEBUG=1` prints each large
  function's counts): with an IL local per operand the simplifier's main function (17 KB of WASM) was 88 KB of IL and ran
  as MinOpts code — 75–155 ms per 20k-triangle `simplify`, and 2–9 s of worker time per MALLEUS animal; now it is 38 KB /
  ~19 600 instructions, fully optimised: 5.1 ms against Node's 4.9 ms (sphere 1.0 ms vs 1.9, terrain 5.3 vs 7.7), and
  MALLEUS's wildlife models build in 0.2–0.4 s instead of 1–3 s (Chrome 0.3–0.7 s). Calls from wasm code into
  `BdvEngine` helpers are inlined only into functions below those limits, so the memory accesses don't use helpers.
  (f32 arithmetic needs no `conv.r4`: RyuJIT computes float32 operations in single precision.)

## 11. Script projects (phase 5): TypeScript scripts in engine projects

An engine project (`project.json`, scenes, `scripts/*.cs`, docs/PROJECTS.md) can have TypeScript scripts:
`scripts/**/*.ts`. They compile to C# classes **of the project**, in its root namespace, next to its C# scripts, and run
in the native scene tree. The web host and the DOM / three.js emulation are not involved. The user guide is
docs/PROJECTS.md *Scripts in TypeScript*; the sample is `src/Examples/TsGame`; the gate is `tools/check_tsscripts.cs`.

### 11.1 Typings: `bdv.d.ts` and `csharp.d.ts`

* **`tools/tsnet/lib/bdv.d.ts`** (`declare module 'bdv'`) is generated from the engine's API dump (`engine-api.json`,
  `dts.ts`). It covers:
  * namespaces `BdvEngine` (top level), `BdvEngine.Gui` (`Gui.Button`) and `BdvEngine.WebAudio` (`WebAudio.AudioContext`,
    the engine's Web Audio API with the browser's member names); nested C# types become TS namespaces merged
    with their class;
  * the System.Numerics math types (`Vector2/3/4`, `Quaternion`, `Matrix4x4`, `Matrix3x2`, `Plane`) and `System.Random`.

  That is about 600 declarations and 9 000 lines.
* **Regeneration.** Every script build and `tsnet dts` rewrite the file when the engine's API or the generator is
  newer than it, or when it was written by another generator (its second line names the generator's hash: a
  long-lived process running an older tsnet may rewrite it, the current one then writes it again). `tsnet dts --check`
  type-checks it alone, without skipLibCheck (0 diagnostics).
* **Names are the C# names.** C# types map to TS types as follows:

  | C# | TS |
  |---|---|
  | `float`, `int`, `double` | aliases of `number`, so signatures say which C# type they take |
  | `T?`, a nullable reference type | `T \| null` (ApiDump records nullability) |
  | lists, arrays | `readonly T[]` |
  | `Dictionary<string, V>` | `Readonly<Record<string, V>>` |
  | `Action` / `Func` | function types |
  | `Task<T>` | `Promise<T>` |
  | `object` | `unknown` |
  | enums | TS enums |
  | structs | classes (every struct gets `constructor()`) |

* **What is left out.** Members a TS type can't express are left out: spans, pointers, `char`, `System.Type`, events,
  operators, indexers other than one integer parameter.
* **Conversions and indexers.** A settable property or field whose type has `op_Implicit` conversions accepts their
  source types: `get fillStyle(): CanvasStyle; set fillStyle(v: CanvasStyle | string | CssColor | …)`, so
  `ctx.fillStyle = '#fff'` compiles to the C# conversion; parameters accept them too. A C# indexer with one integer
  parameter is a numeric index signature (`img.data[i] = 255` on a `Uint8ClampedArray`, read-only when C# has no
  setter).
* **Engine runtime types that are JS built-ins** are declared with the global: `BdvEngine.Three.Float32Array` & co. as
  `globalThis.Float32Array` (the type tsnet maps the ES typed arrays to), `JsPromise<T>` as `Promise<T>`, `JsArray<T>` as
  `T[]` (`AudioBuffer.getChannelData(): Float32Array`, `startRendering(): Promise<AudioBuffer>`).
* **Other mapping rules.**
  * A class's C# interfaces are merged into its declaration (`interface X extends I {}`), so a class is assignable to
    them even where C# implements them explicitly.
  * A derived class repeats the overloads it inherits.
  * Extension methods appear as instance methods of the type they extend. A fluent generic one
    (`static T Class<T>(this T b, …) where T : Box`) becomes `Class(…): this` on the constraint type.
* **Hand-written additions:**
  * the aliases `float`, `int`, `double`, `long`, `short`, `byte`, `uint`;
  * `Class<T>`;
  * `Signal<A = void, B = void, C = void>`, which stands for C#'s `Signal`, `Signal<T1>`, `Signal<T1, T2>` and
    `Signal<T1, T2, T3>`;
  * one decorator per engine attribute: `ExportAttribute` → `@Export` / `@Export({ Min, Max, … })`, `@Tool`,
    `@Range(min, max)`, `@Tooltip`, `@Header`, `@HideInInspector`, `@Inspectable`, `@Tunable`.
* **Engine additions for TS.** The engine gained `VectorOps` (extension methods: `Add`, `Sub`, `Mul`, `Div`, `Neg`,
  `Dot`, `Cross`, `Normalized`, `WithX/Y/Z`, `MoveToward`, `LimitLength`, `Lerp`, `DistanceTo`, `Rotated`, `Rotate`,
  `TransformPoint`…) and `Out<T>`, the box for `out` / `ref` parameters. Both work from C# too.
* **Class arguments.** A generic method whose type parameter only the result mentions (`T Autoload<T>()`) also gets a
  `(type: Class<T>, …)` overload.
* **`<project>/obj/tsnet/csharp.d.ts`** (`declare module 'bdv:csharp'`) holds the project's own public C# types, for
  the scripts. It is written on every script build.
  * It comes from a Roslyn dump of the project (`runner/ProjectApi.cs`, the same JSON format). The live host takes it
    from the compilation it already holds; `dotnet build` gets it from `TsnetRunner --project-api`.
  * C# members typed with a TS script class refer back to it (`import('../../scripts/Door').Door`).

### 11.2 How a script compiles

`tsnet scripts <project>` (the `Compiler`'s `scripts` option) builds one TypeScript program from:

* `scripts/**/*.ts`;
* the tsconfig.json's own `.ts` files;
* `bdv.d.ts`, `csharp.d.ts` and the host globals (`lib/env.d.ts`).

It uses the tsconfig's compiler options, with standard decorators forced. TypeScript errors fail the build (unlike
`tsnet run`). Then:

* **Engine binding.** Declarations of `bdv.d.ts` and `csharp.d.ts` have origin `bdv` (`clr.ts`). They bind to the C#
  types their module and namespace path name, so every call is a direct C# call through the engine binding of §10.1:
  C# overload resolution, numbers converted to `float` / `int` parameters, lambdas to delegates, engine enums as C#
  enums. Members a script class inherits from its engine base (`this.Position`, `this.AddToGroup(…)`) go through the
  same binding.
* **Script classes.** An exported top-level class becomes `public sealed partial class Door :
  global::BdvEngine.NodeScript` in the project's root namespace, so ClassDB, scene files and C# code find it by name.
  * Module code lives in `<Root>.__ts.<path>`.
  * A static constructor runs `__Program.Init()`, so the modules' top-level code runs when the scripts are first used,
    in ESM order. A module that throws is reported (`[ts] … module initialisation threw`) and the rest still loads.
  * Script and resource classes need a constructor without required parameters.
* **Engine overrides.** A method named like a virtual engine method overrides it with the engine's signature:
  `override Process(dt: float)` → `public override void Process(float dt)`, with `dt` widened to a double local. This
  also works through TS base classes (`Alpha extends Wolf extends Creature extends NodeScript`).
* **Decorators** become C# attributes: `@Export({ Min: 0, Max: 5, Group: 'Motion' })` →
  `[global::BdvEngine.ExportAttribute(Min = 0f, Max = 5f, Group = "Motion")]`. Arguments must be constants:
  literals, `const`s, negations, enum members.
* **Field types.** The TS type maps as everywhere (§2), except:
  * a field (or accessor) with a numeric alias (`Count: int`) has that C# type;
  * an exported `number` is a C# `float`;
  * an exported integer TS enum is its C# enum.

  Reads convert to the TS type, writes convert back: C# conversion semantics, so `int` truncates. Integer inference
  never caches these fields as double slots.
* **Enums and type arguments.** Every exported TS enum whose members are all integers also becomes a C# enum of the
  same name in the root namespace. That is the type exported fields, `Signal<MyEnum>` and C# code see; inside TS code
  the enum stays tsnet's double constants, and `MyEnum[value]` works on both. Type arguments written with aliases or
  exported enums (`new Signal<int, DoorState>()`, `const t = new Out<float>()`) are those C# types.
* **Hidden members.** `private`, `protected` and `#name` members stay public in C#, because generated code reaches
  them, and are marked `[Browsable(false)]`, so the editor hides them like a C# script's privates.

### 11.3 What TypeScript can't say, and what tsnet does

| TS code | C# |
|---|---|
| `a.Add(b).Mul(dt)` (no operator overloading in TS) | `VectorOps.Mul(VectorOps.Add(a, b), (float)dt)` |
| `this.Position.X += 1`, `node.Transform.Rotation.Y = a` (a struct read from a property is a copy in C#, CS1612) | `JsStruct.Set(this, static o => o.Position, static (o, s) => o.Position = s, static (ref Vector3 s, double v) => s.X = (float)(s.X + v), 1d)`: read, change, write back, no allocation |
| `let c = a; c.X = 9` | a copy (value semantics, like Godot's `Vector3`); a struct field of a class instance is changed in place |
| `this.Tree.Autoload<GameManager>()`, `Tree.Autoload(GameManager)`, `GetNode<T>(p)`, `GetScript(Player)`, `Resources.Load(Stats, path)` | the generic method with that type argument (explicit, the class argument, or the type TS gives the call's result) |
| `clip.TryGetMarker('x', box)`, `box: Out<float>` | `clip.TryGetMarker("x", out box.Value)`; an `Out<number>` for an `out float` gets a temporary written back after the call (`JsOut.After`) |
| `sig.Connect(this.OnHit)` … `sig.Disconnect(this.OnHit)` | the same adapter delegate for the same object and method (`JsDelegates.Adapt`), so disconnect finds it |
| `e instanceof Collider`, `body.GetScript(Player)` | C# type tests; a script class converts to its engine base and back freely |
| `setTimeout`, promises, `async` / `await` | the JS event loop, run on every scene tree's frames (`SceneTree.FrameHook` → `JsEventLoop.Frame`, `JsScripts`) |
| `x.toFixed(2)` on an engine `float` | the float as a JS number (engine numbers are widened, never boxed); as a dynamic value (`console.log(f)`) an engine number or enum is a JS number (double) |
| `ProcessMode[ProcessMode.Always]` (an engine enum's reverse mapping) | `Enum.GetName(…)` → `"Always"` |

The engine also accepts what TS handlers look like:

* a scene connection or `Signals.Connect` matches a handler whose number parameters differ from the signal's (C#
  `Signal<int>` → a TS `(n: number)` handler; a TS `Signal<number>` → a C# `int` or `float` handler);
* exports accept `JsArray<T>` (TS arrays).

### 11.4 Builds and hot reload

* **`dotnet build` / `dotnet run` / `tools/bdv validate`.** The project imports `tools/tsnet/BdvTsScripts.targets`
  (`tools/bdv new-script --ts` adds it). The target runs before `CoreCompile`, only when its inputs changed: the `.ts`
  files, the C# files, tsconfig, tsnet itself and the engine dll. It dumps the project's C# API, runs
  `tsnet scripts --msbuild` and adds `obj/tsnet/*.cs` to the compilation. TypeScript and tsnet errors are MSBuild
  errors at `file.ts(line,col)`. The engine API comes from the `BdvEngine.dll` the project references
  (`TSNET_ENGINE_DLL`; `TsnetRunner --api-dump out --engine dll`), so a changed engine never rebuilds the runner.
* **The live host** (`tools/bdv run`, `tools/bdv editor`, `tools/Live/TsScripts.cs`) watches `.ts` and tsconfig.json.
  Each build does three things:
  1. dumps the project's C# API from its kept Roslyn compilation (only when C# changed);
  2. asks a long-lived `tsnet serve` (node, started on first use) for a build — the previous TypeScript program is
     reused, so unchanged files are not parsed again. When tsnet's own sources changed since it started, `tsnet serve`
     exits instead of answering and the host restarts it (the request is sent again), so builds use the current
     compiler;
  3. runs one Roslyn build of the project's C# plus `obj/tsnet/*.cs`. Generated files that didn't change keep their
     time stamps, so only the changed ones are re-parsed.

  Measured on the sample:

  | build | time |
  |---|---|
  | cold first build | ~0.7–1.3 s |
  | a `.ts` save | 0.1–0.15 s build (tsnet ~0.1 s, 1 file parsed), then ~0.3 s to load the run |

  TS errors fail the build with `scripts/X.ts(line,col): error TSnnnn: …`, and the last good build keeps running. C#
  errors in generated code and exception stack traces map to the `.ts` through `#line`.
* **Generated files** (`obj/tsnet/`): one `scripts.X.cs` per module (plus `scripts.X.__types.cs` for the shapes first
  met there and `scripts.X.__exports.cs` for a module used as a namespace object), `__program.cs`, `csharp.d.ts`,
  `project-api.json` and `tsnet-report.json`.

### 11.5 Tests

* `tools/tsnet/scripts-tests/` is an engine project whose `scripts/phase5_*.ts` are the phase-5 tests: exports,
  signals, vectors, generics and `Out<T>`, resources, events, inheritance and `@Tool`, numbers, accessors, and engine
  breadth (a namespace, fluent extension methods, packed scenes, interfaces, engine enums, the input map), and the
  LATTICE-12 additions (§11.7): generators, modules (`import()`, namespaces as values, same-named classes), canvas
  conversions / indexers / input, Web Audio, number overloads. Each test prints lines tagged `[name]`, and its expected
  output sits in a trailing `/* expected: … */` block. Tests whose logic is pure TypeScript keep it in
  `scripts/lib/p5*.ts`; `node --import ../node/register.mjs node-expect.ts` (in `scripts-tests/`) prints their expected
  lines from Node, so the engine run must agree with Node.
* `tools/check_tsscripts.cs` checks:
  * that `bdv.d.ts` type-checks;
  * the phase-5 tests;
  * the sample: validate, then an `--autoplay` run with its state checked;
  * hot reload on a live host: edit → rebuild under 1.5 s → the new code runs; a TS error at its line; recovery;
  * the editor on the sample: the `@Tool` fence in edit mode, the exports listed, a save round trip;
  * `tools/bdv new-script --ts`.

### 11.6 Limits

* **Floats are floats.** An exported `number` is a C# `float`: `this.Speed = 1 / 3` reads back 0.3333333432674408.
  Use `Speed: double` to keep JS precision. `int` fields truncate.
* **Methods keep JS types.** A script method's parameters are `double` in C#. C# callers pass `double`, or by name
  through signals and scene connections, which convert.
* **Vectors** are values (copies). There are no operators: use the methods. `a === b` compares two structs by value.
* **No dynamic access to the engine API.** A member missing from `bdv.d.ts` (spans, pointers, `System.Type`
  parameters, events, indexers) can't be called from TS; wrap it in a small C# helper of the project. The engine
  binding falls back to dynamic calls only at a graceful gap (§12: an overload or conversion tsnet cannot pick
  statically), reported as an MSBuild warning `TSNETGAP` and logged when it runs; `tsnet scripts --strict` refuses it.
* **Lists are copies.** `node.Children.push(x)` is a TS error; `[...node.Children]` is a copy. Use the engine's
  methods (`AddChild`).
* **One namespace.** Script classes live in the project's root namespace: two exported engine-derived classes (scripts,
  resources) can't share a name, and neither can a TS and a C# class. Other exported classes may: when several modules
  export a class of one name, the ones not deriving from an engine class stay in their module's namespace (and out of
  csharp.d.ts).
* **What C# code can't see.** Generic script classes get no static constructor, so their modules initialise when
  another script class is first used. C# code calling a TS module function needs the generated
  `<Root>.__ts.<path>.__Module` class: export a class instead.

### 11.7 Phase 5 additions for LATTICE-12 (a TIS-100 clone written as TS scripts)

`src/Examples/Lattice12` runs the web game's TypeScript (VM, puzzles, every screen) as engine scripts. What it needed,
each with a test (`tests/*.ts` differential, or `scripts-tests/scripts/phase5_*.ts`):

* **Generators, fully** (§3; `iter_gen_two_way`, `iter_gen_coroutines`, `iter_gen_values`, `phase5_generators`): the
  boot screen's `const line = yield* this.type(…)`.
* **`import()` in script mode** (`phase5_modules`): `__Program.Import/ImportNow/Env` in `<Root>.__ts`; import() targets
  get export tables. Script modules form **one program**: synthesized shapes are shared across modules (an
  intersection-typed literal passed to another module's function compiled to two classes before).
* **Namespace objects** (`const LOGO = { … }` compiled to a static class) are not used when the module's namespace is a
  value — import(), `import * as ns` used as a value (found before the decision now), re-exports.
* **Object literals** (`obj_spread_record_keys`, `json_cast_absent_members`): a record / dynamic spread source copies
  every own key at run time (`JsObj.SpreadInto`; undeclared keys go to the extra-key bag) in JS key order; computed keys
  naming declared members keep their first position (`JsKeys.Order`); materialised copies keep missing members absent
  (§6); `const { a, ...rest } = obj` keeps `obj`'s methods (factories fill method slots).
* **Generic interface methods** (`gen_iface_array_identity`): `interface Rng { shuffle<T>(a: T[]): T[] }` is a C#
  generic interface method; implementing classes are called with the same type arguments, so values keep their identity.
* **Engine binding**: `WebAudio` in bdv.d.ts (`phase5_webaudio`), op_Implicit setters and int indexers
  (`phase5_canvas`), number overloads (`phase5_overloads`: a computed number reaches `float` before `int`; an integer
  literal or proven int reaches `int`), `then` / `catch` / `finally` of a promise held in `any`
  (`async_promise_any_value`), same-named exported classes in separate modules (`phase5_modules`).
* **Classes as values** (`phase5_class_values`, `phase5_static_blocks`), `btoa` / `atob` and number `toLocaleString`
  (`phase5_misc_builtins`), **iterator objects written by hand** (`phase5_iter_objects`: `{ next: () => ({ value, done }),
  return() {…} }` as an `Iterator<T>`, from a class's `[Symbol.iterator]()`; `JsIterator.FromNext`, `return()` called
  when a for…of leaves early).
* **The unsupported list, closed** (each a differential test): class expressions and classes in functions
  (`phase5_class_expressions`), static `this` and statics written through subclasses (`phase5_static_this`),
  `[Symbol.iterator]` in object literals (`phase5_iterable_literals`), `return` / `break` / `continue` in `finally`
  (`phase5_finally_exits`), generic spreads (`phase5_generic_spread`), async generators and `for await`
  (`phase5_for_await`), callable objects (`phase5_callable_objects`), `Math` / `JSON` / `console` and built-in
  constructors as values (`phase5_builtin_values`), dynamic calls of rest functions (`phase5_rest_dynamic_calls`),
  computed enum members (`phase5_enum_computed`), object literals as class types (`phase5_literal_as_class`), array
  spreads into literals (`phase5_array_spread_object`), class index signatures (`phase5_class_index_signature`),
  symbols (`phase5_symbols`), top-level await (`phase5_top_level_await`), `arguments` (`phase5_arguments`),
  prototypes (`phase5_prototypes`), Reflect and property attributes (`phase5_reflect`), thenables
  (`phase5_thenables`), namespaces (`phase5_namespaces`), `this` in functions (`phase5_dynamic_this`), `new.target`
  (`phase5_new_target`), enums in functions (`phase5_local_enums`), generic classes in functions
  (`phase5_generic_nested_classes`), mixins (`phase5_mixins`). Only `eval` / `new Function` stay refused (§5).
* **Builds**: `tsnet serve` restarts itself when tsnet changed; script builds dump the engine API per engine dll
  (`.cache/engine-api-<hash>.json`), written atomically (temp file + rename); bdv.d.ts names its generator; generated shape / export
  files are `X.__types.cs` / `X.__exports.cs` (a module `a.ts` next to `a/types.ts` overwrote one before).

## 12. Graceful gaps and the run-time console

A browser runs a page that uses an API it lacks: reading the missing property gives `undefined`, calling a missing method
throws a `TypeError` when that line runs, and the rest of the page works. tsnet does the same: what the engine or the
runtime lacks — a member, an overload, a conversion, a built-in — compiles to a **dynamic path with JS semantics** at that
site instead of failing the build, so a new game compiles and runs on day one and only the feature touching the gap
misbehaves. Each such site is a **graceful gap**: a warning at compile time, and logged the first time it runs (then its
hits counted) in the **run-time console**, which the editor's Console (category Gaps), the in-game overlay console (F12),
`/status` and the summary on exit show. Gaps are still things to close in the engine / compiler (add the member with the
web API's name and shape) — the console says where.

Typed code stays typed: only the gap sites change. A game without gaps compiles to the same C# as before (the eight games
report 0 gaps), so performance and the Chrome matches are unaffected.

### 12.1 What compiles gracefully, by error class

| Kind | Example (the old build error) | The site compiles to | At run time |
|---|---|---|---|
| `member` read / write | `navigator.webdriver`, `e.clipboardData`, `tex.mipmaps` (`X.y is missing`; also members of engine lists and of types without an engine name, statics) | `JsDyn.Get(JsGaps.At(site, o), "y")`, writes `JsDyn.Set(…)` | a member found by reflection, else an expando the code stored, else `undefined`; a write stores an expando |
| `member` called | `navigator.vibrate(30)`, `renderer.compileAsync(s, c)` | `JsGaps.CallMethod(site, o, "y", args…)` (`o.y?.()`: `CallMethodOpt`) | the method found by name (reflection with JS argument conversion, an expando function, a delegate member), else `TypeError: navigator.vibrate is not a function`; `o.y?.()` gives undefined |
| `overload` | `window.open(url, '_blank')` (`no overload of Window.open accepts (string, string)`) | `JsGaps.CallMethod` / `JsGaps.Construct` / `super(…)` arguments converted one by one | the overload found at run time, extra arguments dropped like JS (`open(url)`), else TypeError |
| `new` | `new X()` of an engine type that is missing, abstract or has no constructor for the arguments; `new Worker(url)` not resolvable at compile time | `JsGaps.Construct(site, typeof(X) \| null, args…)` | a constructor found by reflection, else `TypeError: X is not a constructor` |
| `conversion` | `ctx.fillStyle = 0x334455` (`conversion double → CanvasStyle`), a TS object where the engine expects an engine class, an engine object used as a TS class | `JsGaps.Coerce<T>(site, v)` | `JsDyn.Coerce`: implicit operators (WebIDL: a number given as a CSS colour becomes the string, an invalid colour, which the canvas ignores — as Chrome), numbers to any engine number type, views, delegates; TypeError when it really cannot be one |
| `global` | `window.speechSynthesis`, a three export the engine lacks (`RectAreaLightUniformsLib`), a namespace without an engine class | `JsDyn.Get(window, name)` / `JsGaps.Undefined(site)` | undefined (a page's polyfill on `window` is found); its use throws JS's own errors (`Cannot read properties of undefined (reading 'init')`) |
| `readonly` | assigning an engine member that is read-only in the engine | `JsGaps.IgnoredWrite(site, v)` | the value is evaluated and dropped (sloppy-mode JS on a non-writable property); the site's note says so |
| `literal` | `new X({ known: 1, extra: 2 })` where X lacks `extra`; spreads / accessors in such literals | `JsGaps.Put(site, new X { known = 1 }, "extra", 2)`, `JsGaps.Spread` | the extra keys are the created object's own properties (JS keeps them) |
| `value` | an engine class / method used as a value where tsnet cannot type it | a constructor delegate / `JsGaps.Method(site, o, "m")` | calls by name at run time |
| `builtin` | a built-in method or member the runtime lacks (`s.shout()`, `console.table`, `Promise.all(aSet)`, `new WeakRef(x)`, `'Intl'` as a value, a mutating method on a read-only engine list) | `JsGaps.CallMethod` / `JsGaps.Console` / the dynamic Promise combinators / `JsGaps.Construct` | JS's TypeError when it is missing; `console.count / countReset / dir / table / group / time / timeEnd / timeLog / assert` approximated (Node's output for count, dir, assert) |
| `call` | calling a value tsnet cannot call statically | `JsGaps.Call(site, f, args…)` | `TypeError: f is not a function` when it is not one |

TypeErrors name the callee the way V8 prints it (its CallPrinter): `this.items.nope is not a function`,
`make(...).nope is not a function`, `xs[0].f is not a function`, `lists.a.nope is not a function`.

**Implemented outright** while closing these (they were errors): `setTimeout(f, ms, …args)` / `setInterval`,
`a.concat(...xs)`, optional calls of engine methods further down a chain (`el.requestFullscreen?.().catch(…)`, LATTICE-12),
and **library types the program augments** — `declare module 'three' { interface Object3D { seedMark?: number } }`,
`declare global { interface Window { game: Game } }` (types.isLibSymbol): the type stays the engine's (it was mapped as a
TS shape and broke the game around it), and the members the augmentation adds are the objects' own properties (expandos,
counted fallbacks — the program's data, not engine gaps; a missing method declared that way throws V8's TypeError).

**Still build errors** (compiler limits, not engine gaps — closed as games hit them): source text run at run time
(`eval`, `new Function`, §5); `super(…)` forms (statements before `super()` with a parameterless engine base, different
base constructors on different paths, a derived constructor without `super`); a class extending a value only known at run
time; object literals assigned to generic / abstract / function-local class types; `X.prototype.m = f` for a method the
engine class lacks; `import()` / `import.meta.glob` without literal specifiers; rest elements in destructuring assignment
targets; decorators other than the engine's in script projects; `bind` with arguments where the result type is not a
function; internal compiler errors.

### 12.2 Compile time

* Every gap site is a warning on stderr: `tsnet: gap: src/ui/input.ts:80:24: DomEvent.clipboardData is missing`, and the
  summary counts them: `tsnet: 81 modules, 0 errors, 8 gaps (graceful: dynamic at run time, --strict refuses), …`. An
  up-to-date `tsnet run` prints the cached build's gaps again.
* `tsnet-report.json`: `gaps` (by message) and `gapSites` (`where`, file, line, col, kind, member, msg).
  `--gaps-report out.json` (`tsnet run` / `build`) writes `{ "gaps": N, "strict": false, "sites": [ … ] }`.
* `--strict` (`tsnet run`, `tsnet build`, `tsnet scripts`; the live host sends `strict` in its build request): gaps are
  build errors again (`engine gap: …`); `tsnet run --strict` also refuses TypeScript errors (§10).
* Script projects: `file.ts(80,24): warning TSNETGAP: engine gap: …` (MSBuild, `tsnet scripts`); the live host prints them
  once per change of the set.
* Generated: `__gaps.cs` — `internal static class __Gaps` with one `JsGapSite` per site (`g0 …`, absolute .ts path, line,
  column, kind, member, message, V8 text) and `All`; `__Program.Init()` registers them (`JsDiag.Register`). Sites are
  deduplicated by location + message (code emitted twice — int / generic paths — shares its site).

### 12.3 Run time (`src/BdvEngine/Js/JsGaps.cs`)

* **`JsGapSite.Hit()`** — the site's code counts each run (`Interlocked.Increment`); the first run adds it to `JsDiag` and
  prints one terminal line `[gap] src/x.ts:14:20: Navigator.vibrate is missing (…)` (`BDV_GAPS_QUIET=1`: none). The site's
  `Outcome` notes what happened (`TypeError: navigator.vibrate is not a function`, `called … without its extra arguments`,
  `ran on a JS copy of the engine list …`, `write ignored: …`).
* **`JsGaps`** — the helpers the sites call (`At`, `Undefined`, `CallMethod`, `CallMethodOpt`, `Call`, `CallValue`,
  `Construct`, `Coerce`, `Put`, `Spread`, `IgnoredWrite`, `Method`, `Console`, `Throw`).
* **`JsDiag`** — the run-time console: gap sites (once, live hit counts), uncaught errors and unhandled rejections (the web
  host's `ReportError` / `ReportRejection`), and the page's `console.error` / `console.warn` (`JsConsole`: deduplicated by
  message and TS location, repeats counted; at most 2 000 distinct entries, the rest counted in `dropped`). An entry: id,
  level (`gap` / `error` / `warn`), source (`gap`, `uncaught`, `rejection`, `console.error`, `console.warn`), kind, file /
  line / col (the gap site, or the first `.ts` frame of the stack), member, message, note, count, first frame, first ms.
  Thread-safe (workers log too); `Version` bumps on every change; `Snapshot()`, `Counts()`, `ToJson()`, `Summary()`,
  `Clear()`, event `Added`.
* **On exit** the web host prints the summary (stdout), e.g. for the gap-seeded Dive or Die:

  ```
  tsnet: run-time console: 6 gap sites hit (8 hits), 0 errors, 0 warnings; 6 gap sites compiled
    gap   src/gapseed.ts:14:20  Navigator.vibrate is missing  → TypeError: navigator.vibrate is not a function  ×1
    gap   src/gapseed.ts:15:40  Window.speechSynthesis is missing  ×1
    gap   src/gapseed.ts:18:26  Texture.mipmaps is missing  ×1
    gap   src/gapseed.ts:20:19  Mesh.toJSON is missing  → TypeError: m.toJSON is not a function  ×1
    gap   src/gapseed.ts:31:19  conversion double → CanvasStyle  ×1
    gap   src/gapseed.ts:42:34  Object3D.toJSON is missing  → TypeError: scene.toJSON is not a function  ×3
  ```

  and `--runtime-report file.json` (host flag) writes the `/status` JSON.
* **`/status`** — the live host's (`tools/bdv run` / `tools/bdv editor` / `tools/bdv-live`, through the run's `console` op)
  and the web host's (`tsnet run … --status-port N`, or `BDV_STATUS_PORT=N`: `http://127.0.0.1:N/status`) carry:

  ```json
  "console": { "gaps": 6, "gapHits": 8, "errors": 0, "warnings": 0, "compiledGapSites": 6, "dropped": 0,
    "entries": [ { "id": 1, "level": "gap", "source": "gap", "count": 1, "message": "Navigator.vibrate is missing",
      "firstFrame": 63, "firstMs": 3252.7, "kind": "member", "member": "Navigator.vibrate",
      "file": "/…/src/gapseed.ts", "line": 14, "col": 20, "site": "/…/src/gapseed.ts:14:20",
      "note": "TypeError: navigator.vibrate is not a function" } ] }
  ```

  (gaps first, at most 200 entries). The web host's endpoint also serves `/console` (every entry) and, in a run with
  `--editor`, `/editor/*` — the docked editor's HTTP API (the live host's `/editor/*` commands), run on the main thread
  between frames.

### 12.4 The consoles (docs/EDITOR.md *The Console*, *Without the editor: the F12 overlay console*)

* **The editor's Console** (`tools/tsnet/tsnet run <game> --editor`, a TS-scripts project in `tools/bdv editor`): a
  **Gaps** category (lavender) next to Info / Warn / Err with its own toggle and count. Each gap site is one line where it
  first ran — `[gap] src/gapseed.ts:42:34: member: Object3D.toJSON is missing  ×33  → TypeError: scene.toJSON is not a
  function` — with a live hit count; the location is a link (click: Source at that line, double-click: the code editor).
  Uncaught errors and `console.error` / `console.warn` lines count as Err / Warn. `/editor/console?gaps=1` returns the
  category as JSON.
* **The overlay console** (runs without the editor: `tsnet run`, a TS-scripts game): a DevTools-style drawer, **F12**
  (and the backquote key unless the page's code uses it — tsnet sets `DevConsole.PageUsesBackquote` when the sources hold a
  `` '`' `` / `'Backquote'` / `'~'` string literal); All / Gaps / Errors / Warnings with counts, a filter, Copy, Clear;
  rows expand to the outcome, kind, member, location and TS stack. Hidden it draws nothing and takes only its toggle key;
  shown it takes the mouse over itself and the keyboard while its filter has focus (`src/BdvEngine/Dev/DevConsole*.cs`).
  `BDV_CONSOLE=1` / `--console` / `--input "30:key F12"` open it.
* **The terminal**: the `[gap]` line of each site's first run, the summary on exit; for script projects the build's
  `warning TSNETGAP` lines, and the summary on exit of a non-hosted run when anything was logged.

### 12.5 Proof

* **Differential tests** (Node vs C#, byte for byte, TypeError messages included): `phase6_gap_builtin_methods`
  (methods no runtime has on strings, numbers, arrays, maps: TypeError when called, `typeof` / `?.()` undefined, a
  function added at run time found and called with its `this`), `phase6_gap_messages` (V8's callee text:
  `this.items.nope`, `this.grid[1].nope`, `make(...).nope`, `lists.a.nope`), `phase6_gap_members` (members a program adds
  to built-ins: undefined, written, compound-assigned; a Map's property is not an entry; a primitive refuses one with
  V8's message), `phase6_gap_runtime_features` (`setTimeout` extra arguments, `concat(...xs)`, `console.count /
  countReset / dir / assert`).
* **Gate** `check_tsnet_web` part 9: the fixture `tools/tsnet/tests/web/gaps` (DOM-only) compiles with 0 errors and 8
  gap warnings at their file:line:col, runs (`navigator.vibrate()` throws `TypeError: navigator.vibrate is not a function`
  when called, the page goes on after the same TypeError uncaught in a timer; `navigator.webdriver`, `typeof
  navigator.vibrate`, `window.speechSynthesis` read undefined; `ctx.fillStyle = 0x334455` is ignored like Chrome;
  `s.shout()` throws), the summary and `--runtime-report` list 8 sites / 12 hits (the loop's site once, ×5, with its
  outcome), 2 errors (the uncaught TypeError, `console.error`) and 1 warning; `--strict` refuses the 8 gaps; and every
  game run by parts 2–8 shows 0 gaps at compile time and 0 sites hit at run time. `check_editor` (its console section,
  `-- --console-only`) runs the fixture with `--editor --status-port`: the Console's Gaps category lists the 8 sites once
  at their line:col with hit counts and outcomes, Clear empties it and `/status`, and the F12 overlay opened by scripted
  input changes only the bottom of the frame (closed again, the frame is identical to a run that never opened it).
* **A gap-seeded copy of Dive or Die** (a scratch copy with `src/gapseed.ts`: `navigator.vibrate(30)`,
  `window.speechSynthesis`, `tex.mipmaps`, `m.toJSON()`, `ctx.fillStyle = 0x334455`, an augmentation `Object3D.seedMark`
  and `scene.toJSON()` every 60 frames): 0 errors, 6 gaps; the dive plays, each site is listed once in both consoles with
  its hit count (`Object3D.toJSON ×3` after 300 frames) and outcome (summary above).
* **The eight games** (Netherreign, Nova Roma, Darker Below, Delvehold, Rocket Shop, Pummel Quest, Fold of the Lamb, Dive
  or Die) compile to byte-identical C# (compared with the compiler before this change: only `tsnet-report.json` gains
  `gapSites: []`), report 0 gaps and run with 0 gap sites hit.
* **LATTICE-12's web version** (`bdv-architect/lattice-12`, never compiled by tsnet before — "day one"): 81 modules, 0
  errors, 8 gaps (before this the build stopped at 9 errors — 7 engine gaps, `concat` with a spread and a compiler crash
  on `el.requestFullscreen?.().catch(…)`; the last two are fixed, and `Document.execCommand` surfaced behind the crash). It runs: the power-on gate, the boot sequence, the segment map and
  the puzzles' CRT UI work on the first try; the 3D desk around the CRT does not, because `RectAreaLightUniformsLib.init()`
  (a three addon the engine lacks) throws at the top of `createDeskScene` — the game catches it (`[display] desk scene
  failed to load`) and falls back to the flat CRT. Its gaps: `RectAreaLightUniformsLib` (engine: no rect-area-light LTC
  tables / shading), `WebGLRenderer.compileAsync`, `Navigator.webdriver` (headless Chrome: true, so the power-on gate
  shows in the engine and not in Chrome's automation), `DomEvent.clipboardData` ×3 (paste), `Window.open` with a
  target (dropped to `open(url)`), `Document.execCommand` (copy fallback).

## 13. Web projects: imported web games and hot reload

`tools/bdv import <game>` (= `tools/tsnet/tsnet import`, `src/webproject.ts`) makes an engine project for a web game: a
folder with `project.json` (`"kind": "web"`, `"game"`: the game's folder, `"html"`, `"entry"`, `"args"`) and a `.csproj` that
imports `tools/tsnet/BdvWebGame.targets`. The game is the source of truth and is not written to (unless `--in-place`).
docs/PROJECTS.md *Web games* is the user guide; docs/EDITOR.md *Web games* the editor side.

### 13.1 Builds

* **`tsnet webproject <project>`** (what `dotnet build` runs, before CoreCompile): reads project.json and compiles the page's
  module script exactly like `tsnet run` (the game folder is the web root: Vite semantics, `allowTsErrors`, graceful gaps)
  into `<project>/obj/tsnet-web/`, writing **only the files whose text changed** (`keepUnchanged`; stale ones are deleted),
  plus `__webmain.cs`: `BdvWebGame.__WebMain.Main(args)` → `WebApp.Run(new WebAppOptions { ProjectDir = <game>, Entry =
  <root ns>.__Program.Init, Args = args })`. The csproj's `<StartupObject>` is that class (the generated `__Program.Main`
  stays, unused). A stamp (the game's newest source, tsnet's sources, the engine dll) skips an unchanged game. MSBuild
  messages: gaps are warnings, TypeScript errors messages (compiled through), tsnet errors errors at `file.ts(line,col)`.
  The targets set what the generated C# needs: `LangVersion preview`, nullable and implicit usings off, unsafe blocks,
  warning level 0, `Optimize` also in Debug.
* **The live host** (`tools/bdv run`, `tools/bdv editor`; `tools/Live/TsWeb.cs`): the target kind `web`. It watches the game's
  `.ts .tsx .mts .js .mjs .css .json .html .glsl .txt .svg .vert .frag .wgsl` (skipping `node_modules`, `dist`, `shots`, `public`,
  `bin`, `obj`, `ref`, hidden folders) and `project.json`. A change sends `{"kind": "web", "projectDir": …}` to the long-lived
  `tsnet serve`, which keeps the game's TypeScript program between builds (`oldProgram`: unchanged files are not parsed
  again) and writes only changed C# files; then the host's incremental Roslyn build re-parses only those and emits; the run
  restarts in a fresh load context — a full page reload, as Vite does without HMR. TypeScript errors and graceful gaps are
  printed once per change of their set (`file.ts(l,c): warning …`); a tsnet error fails the build at its `.ts` line and the
  last good build keeps running. Runs start with project.json's `"args"` when none are given.
* **`tsnet run <project>`** also accepts a web project's folder (it runs the game with the project's arguments).

### 13.2 Hot reload: where the time goes

`/status` → `reloads` (and the host's `[live] reload:` line) measures each save: the change → the new page's first frame,
split into tsnet (and its phases, `build.web.phases`), Roslyn (parse, emit) and load. `TSNET_PHASES=1` prints tsnet's phases.

| (M4 Air, WebGPU, measured 2026-10-19 with other apps busy) | one-line `.ts` change → first frame | tsnet | Roslyn | load |
|---|---|---|---|---|
| the gate's fixture (`tests/web/hello`, 2 modules) | 1.37–1.40 s | 0.19 s | 0.09 s | 0.33 s |
| Dive or Die (313 modules, 358 k lines of C#) | 18.5–23.4 s (typically ~21 s) | 11.4–14.1 s | 4.0–7.9 s | 0.75–0.86 s |

Opening a project builds it from nothing (every file parsed): Rocket Shop 23.5 s (tsnet 9.8 s, Roslyn 4.7 s), Fold of the
Lamb 35 s (tsnet 17.7 s, Roslyn 10.7 s), Dive or Die 22 s.

tsnet compiles the **whole program** on every build: its type decisions are whole-program (int inference, which shapes
become classes, structural interface implementation, synthesized type ids), so a one-file change re-emits every module
(Dive or Die: load ~0.8 s, the full type check ~2 s, emit ~7.5 s); only the TypeScript parse is reused, and only the
changed C# files are rewritten and re-parsed. Roslyn then re-binds and re-emits the whole assembly (~5 s for 358 k lines,
the PDB included — it carries the `#line` map behind *Created at* and the stack traces). Skipping the full type check is not
an option: the checker's resolution order changes what the emit sees (measured: 7 of Dive or Die's 588 files differ). About
a second for a big game needs per-module incremental emit in tsnet (and a smaller unit of C# compilation), which this
version does not have.

### 13.3 The editor's bridge to the page (`src/BdvEngine/Editor/Web/`)

* **`Three/ThreeEditorHooks`**: while the editor shows a web page, `WebGLRenderer.render` records each call of the frame
  (renderer, scene, camera, target). Off, it is one static bool test per render call.
* **Creation sites**: the constructors of `Object3D`, `Material` and `BufferGeometry` call `CreationSites.TrackObject` — a
  folded `static readonly` test when the editor is off; with the editor, the same recording and budget as nodes (the game's
  frames map to its `.ts` lines through `#line`; `__Module` frames show as the module's file name).
* **Picking** uses the engine's three `Raycaster` through the camera that rendered the scene, mapped through the canvas
  element's page rectangle; **gizmos** drive two detached proxy nodes that carry the object's parent world matrix and local
  transform, through an engine `Camera` whose `ViewOverride` / `ProjectionOverride` are the three camera's matrices; the
  **outline** is the editor's mask outline over position-only engine meshes of the three geometries (skinned meshes skinned
  on the CPU in their current pose, instances by their matrices), projected through the page camera into the canvas rectangle.
* **Edits** (`ThreeEdits`): members by three name and path (`material[1].uniforms.uTime`, `instance[3].position`), plain
  snapshots for undo, the first value kept for Reset, TypeScript lines for Copy as code.


## 14. Failure and transition flows

The earlier play-tests (§10.7) covered the happy paths — start, move, combat, surfacing. A diver's death in Dive or Die
then froze on a black screen (`return d as T` was a C# cast that threw in the pass-day pipeline; §10.11). So each of the
eight games was played natively through what follows a **death**, a **game over**, the **end of a day**, the **end of a
run** and a **save → reload → load**, every flow compared with Chrome on the same seed, input and virtual time. The
flows are gated by `check_tsnet_web` part 10.

### 14.1 How a flow is driven and checked

* **Driving** (`tsnet run <game> --hidden --fixed-dt 0.016667 --vt "start=ready;vtimers=1;vaudio=1;frames=N;input=…;end=…"`): real
  input where it is practical (Enter / E / Space through the reports, clicks on buttons, a held Escape skipping a
  cutscene) and the games' own debug hooks for the trigger: `input=60:eval dbg.kill()` — an **`eval` step** runs a
  statement of the eval runner at a frame between inputs (chrome_page.mjs `--input "60:eval dbg.kill()"`; items are split
  on the commas that start a new `N:`). The runner's assignments take call chains as targets
  (`dbg.state().buildings.lighthouse.tier = 0`).
* **Virtual timers (`vtimers=1` ↔ chrome_page.mjs `--vtimers 1`).** The page's timers run on the virtual clock once it
  runs (a step per frame it advances, none while frames are held; on the frame clock before, while loading), and the
  input / eval steps due at frame N, the spec's `pre`/`eval` and the `end=` probes run between the frames **before** the
  next frame's due timers (`WebHarness.BeforeTimers`, called by the web host ahead of `JsTimers.Advance`), with the timer
  clock still at frame N — as Playwright's input runs between Chrome's held frames. Without it a `setTimeout` started by an
  input fired one frame later than in Chrome (Nova Roma's sleep → new-day callback drew its random numbers after a frame's
  rAF instead of before it); with it Dive or Die's diving report opens at frame 301 on both. Part 10's flows run with it;
  the older parts keep the page timers on the engine's fixed frame clock (their Chrome references: the audio beat grid of
  Dive or Die's camp, §10.8, lands within tolerance there).
* **Checks**: (a) the run-time console's summary on exit — **0 errors, 0 gap sites hit**, no `Uncaught`; (b) the screen
  and the state after the transition (probes, the capture); (c) Chrome's probes and `Math.random` count on the same flow
  (`chrome_page.mjs --start ready --vaudio 1 --vtimers 1 --input … --eval …`; an `eval` input's promise is not awaited —
  `dbg.sleep()` settles only after later frames); (d) for saves: the state loaded from a save is compared with the saved
  JSON and with Chrome loading the **same** save.
* **Storage between runs**: `storage=1` keeps localStorage (and IndexedDB) across processes; `BDV_LOCALSTORAGE=file` puts
  it in a scratch file (IndexedDB beside it in `file.indexeddb/`). `chrome_page.mjs --ls file` loads / writes localStorage
  in the same format — an engine save loads in Chrome and a Chrome save in the engine — and `--state file` keeps Playwright's
  storage state (localStorage + IndexedDB) between Chrome runs.
* **IndexedDB per origin**: the web host keeps a page's IndexedDB next to its localStorage
  (`…/BdvEngine/web-storage/<game>-<hash>/indexeddb/`), not in the runner's shared `~/.bdv-data/TsnetRunner/indexeddb`
  (databases from there are copied over the first time they are opened), and like localStorage it starts empty and is not
  written under `--vt` unless `storage=1` (Chrome's fresh profile).

### 14.2 What the flows found (each fixed generally, with a test)

| bug (where it showed) | cause | fix | test |
|---|---|---|---|
| Dive or Die's Camp Report skipped its Nutrition & Morale page after a death | `window.setTimeout` ran on the DOM's timer queue, the global `setTimeout` / `clearTimeout` of compiled code on `JsTimers`: two id spaces, so `clearTimeout(window.setTimeout(…))` never cancelled (and could cancel an unrelated timer); the page's auto-advance fired | `Window.PageEventLoop` (set by the web host): `window.setTimeout / setInterval / clear* / queueMicrotask / requestAnimationFrame / cancelAnimationFrame` are the page's event loop | `check_tsnet_web` part 1 (`timers w4,wi,g10,wi`) |
| Dive or Die's Continue / `?slot=N` started nothing | `loadGame<T>(): { meta: SaveMeta; data: T } \| null` returning `JSON.parse(s)` threw inside its `try` (`a JsObject value is not a IObj_meta_data<IGameState>`): generic object types registered no factory / view | `JsMaterialize.RegisterGeneric` / `RegisterGenericView` (open generic classes, closed when first needed) | `phase8_generic_shape_json` |
| Dive or Die's Fishing Hut data was never saved | `b.data as FData` (b.data a `Record<string, any>` kept in the state) copied the record into FData's class: the writes went to the copy | a record / dynamic object asserted or converted to a shape is a **live view** (`JsDyn.View<T>`), unless it is fresh (a `JSON.parse` result, a dynamic literal: copied for fast fields); views read members through `ViewField`; a view `===` its object; spreads skip members its object lacks | `phase8_record_view` |
| Fold of the Lamb: every follower became an elder | `g.elderDay ??= null` on a `number \| null` compiled to `g.elderDay ??= double.NaN` | `??=` converts a possibly-null right side to the nullable type | `phase8_subshape_defaults` |
| Fold of the Lamb saves: `diedT: null`, `corpse: false` on living followers, `workBuff` / `sleeping` missing, keys out of order | members of a narrowed-to shape (`f as Fol`, Fol extends FollowerData) were present when non-null, value types always | such members are own keys once written (any value), in write order; read from the source in `__from`; `g.sleeping ??= false` assigns when the member is absent (`JsObj.Gone`) | `phase8_subshape_defaults` |
| Fold of the Lamb: module data written after a load was lost (grounds weather / regrowth, cult faith) | `(state.modules[k] ??= init()) as T` skipped the asserted-type-parameter registration (T's shapes stayed classes) and converted with a copy | the assertion registers T; `obj → T` conversions view | `phase8_module_data` |
| a probe reading `innerText` differed from Chrome | `innerText` emitted lines for whitespace between blocks, one line break around `<p>`, newlines for table cells | the HTML standard's rendered-text steps (2 breaks around `<p>`, tabs between cells, nothing for collapsed whitespace / hidden boxes) | `check_tsnet_web` part 1 (`innerText`) |
| Netherreign's save failed ("Save failed.", caught by the game) and its load threw | a `Map` / `Set` of one instantiation seen as another (`v instanceof Map` on an unknown) threw; map / set mutators on a dynamic receiver acted on a copy; `(obj as Record<string, unknown>)[k] = v` on a T's / dynamic value wrote a copy; `typedArray.set(dynamicArray)` was a hard cast; a union of shapes sharing a class listed one discriminant | `JsDyn.Coerce` converts collections of another instantiation (`CollCast`, `MapAs`, `SetAs`); map / set methods on dynamic receivers go through JsDyn; such element writes act on the object; `JsTyped.SetFrom` (V8's RangeError); union factories collect every discriminant value and fall back to the live view | `phase8_save_load` |
| Nova Roma's night raid threw (InvalidCastException) | `(a as Citizen).st` on a Creature was a hard C# cast | soft assertions through parentheses and to sibling classes | `phase8_soft_downcast` |
| Delvehold's Portal panel was empty after a wipe | a type-guard `filter` hard-cast spread copies (`{ ...s, dead }` → MemberSummary) | `JsArray.filterAs` coerces | `phase8_spread_guard_filter` |
| Delvehold's party AI skipped every auto-skill | `rec[k] === false` on a boolean record read a missing key as false | a nullable read when one side of `===` / `!==` is a boolean literal | `phase8_record_bool_missing` |
| Darker Below's unarmored adventurer rendered black | a missing number key passed where undefined may arrive (`mats.get(k, tints[k])`) became NaN (`Color(NaN)`) | a nullable read for obj / nullable targets | `phase8_record_missing_arg` |
| item icons drawn into one canvas and cached as data URLs came out empty (Darker Below's stash / results, Nova Roma's hotbar; formerly §10.8) | `ImageRegistry` kept only a canvas's latest `toDataURL` snapshot strongly: a GC dropped the older ones | each snapshot lives while its URL string does (a ConditionalWeakTable keyed by the string) | `check_dom` part 1 |
| Darker Below's paper-doll columns were 154 px instead of 65 | an item spanning an `fr` track grew the `auto` tracks | CSS Grid §12.5: only the fr tracks take the max-content shortfall | `check_dom` page `gridspan` |
| Nova Roma's segmented HP bar (hard colour stops) | a stop range collapsed to one point painted the later colour everywhere | the gradient's first texel is the colour before t0 | `check_dom` page `gradstops` |
| Darker Below's viewer.html: CS0723 | `new THREE.AxesHelper()` | `BdvEngine.Three.AxesHelper` | (viewer.html compiles further; see §14.5) |

### 14.3 The flows, game by game (engine = Chrome unless noted; screenshots in each game's `shots/tsnet/flows/`)

| game | flow (trigger) | result |
|---|---|---|
| Dive or Die | diver death (`dbg.kill()` in `?quick=dive`) → Diving Report → Enter → Camp Report (day card, events, ledger) → the next morning | OK: same screens at the same frames (the report opens at frame 301 on both), day 2, the corpse, Math.random ±0.5 % |
| | O2 death (`dbg.o2(0)`: 6 s of suffocation) → report "Drowned at 3 m" | OK |
| | insanity (`dbg.diver.sanity(200)` → insane; more psychic damage drains O2) → drowned, the survivor keeps the `insane` condition | OK |
| | the camp wiped (Lighthouse tier 0: no recruit waits) → game over ("No one came back up") | OK (was: the ledger page skipped — window / global timers) |
| | the Flood (countdown 1, the Pass day button) → the cutscene (held Esc skips) → credits → the ending screen | OK |
| | pass a day from the camp → day report → the next morning | OK |
| | save → reload → load (`?slot=0`): the engine's save in both, Chrome's save in both | OK: the loaded states are identical JSON, Math.random 1 864 = 1 864 (was: Continue started nothing — generic JSON load; Fishing Hut data not saved) |
| Fold of the Lamb | Lamb death in a crusade room → Martyr'd → results → the Fold (Beyond) | OK, Math.random 1 913 / 1 912 |
| | a follower's old age → corpse, faith −20 | OK (was: every follower an elder) |
| | dusk → night → the next dawn (autosave at dawn) | OK |
| | save → reload → load (`?slot=0`) | OK: saves equal but for floats in the last digit and one frame of rest drain (the day's rollover frame); loaded states equal (was: module data written after a load lost) |
| Rocket Shop | explosion (`dbg.kill('explosion')`) → Limbo (dialogue) → KA-BOOM. → a new run | OK, Math.random 865 343 = 865 343 at the death screen |
| | clock in / out, sleep → shift report → day 2 | OK |
| | unpaid R.E.N.T. on day 6 → EVICTED. (day 3's first failure offers Hive Inc.'s rescue) | OK |
| | the last day (11) → the botched-ascension ending → the title | OK |
| | save (day 2 starts) → reload → CONTINUE | OK: the saved runs are identical JSON |
| Pummel Quest | death at 1 hp → results (score, BONKOS, killer) → R → a new run | OK: pixel-identical results screen, Math.random 5 003 = 5 003 |
| | death → results → Shop (↑ ↑ Enter) | OK |
| | the profile saved → reload → the title shows the BONKOS | OK (the saved profile lacks `slots[0].ultraHat: null` — §6's null-member deviation; the load treats both alike) |
| Netherreign (`?quick=1&seed=7`) | the Portal destroyed (a Divine Retribution wave on a 1-hp Portal) → "The Portal Has Fallen" | OK, Math.random 40 786 = 40 786 |
| | a progression win (Portal level 7) → "The Ruinarch Awakens" → Keep Playing (a click) → sandbox play | OK: sim digest = Chrome's (Chrome's Math.random differs after its trusted click starts audio) |
| | save to Slot 1 through the pause menu (IndexedDB) → reload → the title's Continue → +1 h | OK: Math.random 17 660 and digest = Chrome's (was: the save failed, the load threw) |
| Nova Roma | death → "You have fallen" → Rise Again | OK, 8 248 = 8 248 |
| | a night raid → dawn → repelled, day 3 | OK, 122 893 = 122 893 (was: InvalidCastException) |
| | victory → Roma Resurgit | OK |
| | sleep → the next day (autosave) → reload → Continue | OK, Math.random equal |
| Darker Below (its real profile) | death in a raid → results → the tavern (bag and equipment lost, stash kept, saved) | OK: probes and saved profiles equal (but time-based ids) |
| | reload → a raid → extraction → results → the tavern | OK, also with each side's save loaded in the other (Math.random differs: the ambient beds draw on the audio clock, §14.5) |
| Delvehold (`?quick=1&seed=1234`) | an expedition wiped → the Portal panel → the Dungeon Result | OK, 1 453 = 1 453 (was: the panel empty) |
| | the base attacked → near death → permadeath | OK, 19 622 = 19 622 call for call (was: auto-skills skipped) |
| | days pass → Save Game → reload → Continue | OK, also the engine's save loaded in Chrome (Delvehold has no colony game-over state) |

### 14.4 The gate (`check_tsnet_web` part 10, `--parts 10 --flows a,b`)

`Flow(dir, gen, name, vt, store, size, fixedDt, args)` runs a game natively under the protocol above (its parts' cached build);
`FlowRow` passes when the run exits cleanly, the run-time console reports 0 errors and 0 gap sites hit (no `Uncaught`), and
the `end=` probes equal the values Chrome reaches on the same flow. Save → load rows run two processes on one
`Store(name)` file (`storage=1`, `BDV_LOCALSTORAGE`, IndexedDB beside it). Rows: Netherreign (defeat, victory → Keep Playing,
save → Continue with Math.random / digest checks), Nova Roma (death → Rise Again, raid → dawn, victory, sleep → reload),
Darker Below (death → results → tavern, reload → extraction), Delvehold (wipe → Portal → result, base attack → permadeath,
save → Continue), Rocket Shop (explosion → Limbo → new run, unpaid R.E.N.T. → EVICTED, the last day → ending → title,
end of day → CONTINUE), Pummel Quest (death → results → retry, reload, → shop), Fold of the Lamb (crusade death → results →
the Fold, old age, dawn → reload), Dive or Die (death → reports → next day, camp wiped → game over, the Flood, pass day →
reload).

### 14.5 Remaining

* **Darker Below's `viewer.html`** (not its game page) stops at 15 C# errors: modules reached only through `import type` /
  `import('./x').T` are not compiled, and compiling them whole (tried) drags viewer-only code with other gaps into the games'
  builds; it needs declaration-only emission for such modules.
* **An SVG gradient referenced from another `<svg>`** (`fill="url(#dbuCoinG)"` defined in a hidden defs `<svg>`: Darker
  Below's coin glyphs) paints black — ids are looked up per SVG document (`Dom/Paint/SvgRaster.cs`).
* **chrome_page.mjs `--start ready --vtimers 1`** never reaches `__ready` on Darker Below (its boot awaits a timer the virtual
  clock holds): its flows were compared without `--vtimers`.
* **Math.random counts** differ where audio draws numbers on the audio clock (Darker Below's ambient beds; Chrome's
  trusted clicks starting its audio in Netherreign / Delvehold); the flows' probes, digests and saves are equal.
* **An `unknown` narrowed to `any[]`** returns a cached copy (reads after writes through the original are stale); no game
  hit it.
* **null-valued optional members** of typed objects are not own keys (§6): Pummel Quest's saved profile lacks
  `ultraHat: null`; loading treats it alike.
* **`Object3D.toJSON`** is missing (a probe stringifying Fold of the Lamb's state with three objects in it prints `{}`;
  the game's own save drops them with a replacer).

