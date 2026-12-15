# CLAUDE.md — BdvEngine Coding & Readability Standards

When editing or adding C# code anywhere in `src/BdvEngine`, `src/BdvEngine.Core`, `src/BdvEngine/Editor`, or `src/Examples`, follow these **mandatory readability rules** (also enforced by `.editorconfig`):

## 1. No Vertical Compression / Code-Golf
- **One statement per line.** Never pack multiple statements onto a single line (`if (x) { a(); b(); return; }` or single-line `switch` blocks with multiple `case`s).
- **One field per declaration line.** Never write `private int[] _a = new int[16], _b = new int[16]; private int _n;`.
- **Keep lines ≤ 120 characters.** Break long conditions, LINQ chains, and method calls across multiple indented lines.
- **Extract complex conditions into named booleans.** Never write 200+ char `if (...)` expressions mixing `is { }`, null checks, and method calls.

## 2. Clear, Self-Documenting Naming
- **Ban cryptic 1–2 letter identifiers for domain objects, collections, and fields.**
  - Allowed short names: loop indices (`i`, `j`, `k`), math coordinates/scalars (`x`, `y`, `z`, `w`, `u`, `v`, `t`, `dt`), and lambda params in trivial 1-expression selectors (`x => x.Id`).
  - **Not allowed**: `cs`, `cv`, `asg`, `ima`, `rsym`, `bi`, `pb`, `_sb`, `_sap`, `_uf`, `_ib0`, `EK`, `Ent`, `_k`, etc. Spell out `computedStyle`, `tokens`, `assignment`, `invocation`, `solverBodies`, `islandBodyStart`, `OperandKind`, etc.

## 3. File & Method Size
- **Soft file cap: ~600 lines.** When a class grows past ~600 lines, split it into cohesive `partial class` files by responsibility (e.g., `Painter.Opacity.cs`, `DataTablesPanel.Editing.cs`).
- **Keep methods focused.** Prefer small helper methods over 150-line monolithic blocks with 4+ levels of nesting.

## 4. Keep High-Value "Why" Comments
- Keep brief XML summaries on public/internal APIs and concise inline comments explaining *invariants, GPU/platform quirks, and bug-fix rationale* — avoid redundant comments that merely restate the line.

## 5. Architectural Guardrails
The engine is four projects: `BdvEngine.Core` (no graphics: world, components, physics, navigation, server) →
`BdvEngine` (rendering, input, audio, Gui, the `GameScene` framework) → the opt-in plugins `BdvEngine.WebCompat`
(DOM/CSS, three.js, WebAudio, terminal, wasm) and `BdvEngine.Editor`. NOTES.md explains the layout.
1. **New games use `BdvGame.Run` + `GameScene` + `Add.*`** on `SimObject` / `IComponent` / `IBehavior` (examples:
   `src/Examples/HelloScenes`, `src/Examples/MyGame`). A `Game` subclass still runs; when you touch an old game's shell,
   port it the way Netherreign, NovaRoma, DarkerBelow, MALLEUS and WYRDMARK were (`BattlemapScene`, `NovaRomaScene`,
   `DarkerBelowScene`, `MalleusScene`, `WyrdmarkScene`).
2. **Core `BdvEngine` gets no second scene graph, UI framework, audio stack or runtime.** Web-platform features go in
   `BdvEngine.WebCompat`; editor tooling in `BdvEngine.Editor`. A game references a plugin only if it uses it.
3. **No `Silk.NET.*` under `src/Examples/`.** Use the engine's types (`Key`, `MouseButton`, `Draw`, `SpriteBatcher`,
   materials). A game's own GPU batches (VFX, ribbons, weather) draw from a `MeshShader` with `VertexBuffer`,
   `IndexBuffer`, `VertexLayout` and `RenderState` (`src/BdvEngine/Graphics/RawDraw.cs`); data textures are
   `Texture.CreateData` + `Texture.Update`; the master volume is `AudioManager.ListenerGain`. Never `Gfx.Ctx` or OpenAL.
4. **Large games keep their rules in a `*.Sim` library** that references at most `BdvEngine.Core` (pure, testable,
   server-safe); the game project draws it through `GameScene` + `SimObject`.
5. **Retire old APIs cleanly.** Mark a superseded API `[Obsolete]` with a pointer to its replacement and move callers
   over; never leave two competing registries for the same job.

## 6. Before Finishing
- Run `dotnet format whitespace` on any project you modified, build with `-c Release` (0 errors), and run the relevant `--selftest` suite.
- Engine API reference lives in `AGENTS.md`.
