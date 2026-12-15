# Making games with BdvEngine: the standard project model

BdvEngine games can be organised the way Godot organises them. A project is a folder of small text files: scenes,
resources and a project settings file. Behaviour lives in C# scripts attached to nodes. The engine's editor,
command-line tools and AI agents all understand this layout, so a new game needs no special integration code.

This guide covers the model. The reference sample is `src/Examples/Starter`, a complete top-down action game.
The API cheatsheet for agents is the *Making a game* section of `AGENTS.md`. The editor-side API is in
`src/BdvEngine/Project/EDITOR_API.md`.

## Quick start

```bash
tools/bdv new MyGame --template topdown     # templates: topdown, 3d, 2d
cd MyGame
../tools/bdv run .                          # play in a window with hot reload
../tools/bdv shot . shot.png --start        # render a screenshot without a window
../tools/bdv validate .                     # check every scene and resource
dotnet run                                  # or plain dotnet
```

Adjust the path to `tools/bdv` for where you are. `tools/bdv new` writes a project that references the engine by
path: relative inside the engine repository, absolute outside it.

## The pieces

| Piece | File | What it is |
|---|---|---|
| Project settings | `project.json` | Name, main scene, window, look, physics layers, autoloads, input map |
| Node | (in scenes) | Something in the world: a transform, children, optional mesh/light/collider, optional script |
| Scene | `scenes/*.scene.json` | A tree of nodes, saved as data; it can instance other scenes and connect signals |
| Script | `scripts/*.cs`, `scripts/*.ts` | A C# or TypeScript class (`NodeScript`) that gives a node behaviour |
| Resource | `resources/*.res.json` | Shared data described by a C# class (`Resource`), e.g. an enemy's stats |
| Material | `resources/materials/*.material.json` | A surface: colour, shading, metal/roughness, glow |
| Look preset | `resources/*.env.json` | Sky, sun, ambient, shadows, fog, post-processing |
| Autoload | `project.json` | A node created before the main scene that lives for the whole game (managers) |
| Input map | `project.json` | Named actions bound to keys, mouse buttons and gamepad |

Paths starting with `res://` are relative to the project folder. `user://` is a writable per-user folder for saves.

## Scripts

```csharp
public sealed class Door : NodeScript
{
    [Export(Min = 0, Max = 5)] public float OpenTime = 1f;   // editable in the scene file and the editor
    public readonly Signal Opened = new();                   // an event other nodes can connect to

    public override void Ready() { /* find nodes, read data */ }
    public override void Process(float dt) { /* every frame */ }
    public void Open() { /* … */ Opened.Emit(); }
}
```

**Lifecycle.**

- `EnterTree` runs when the node joins the game, parents first.
- `Ready` runs once, after all of the node's children are ready.
- `Process(dt)` runs every frame. `PhysicsProcess(dt)` runs at a fixed rate.
- `OnInput(e)` and `OnUnhandledInput(e)` receive input events. `OnHud()` draws on screen.
- `ExitTree` runs when the node leaves.

**Pausing.** Set `Tree.Paused = true` to pause the game. Nodes keep running only if their `processMode` is
`Always` (menus, the HUD) or `WhenPaused` (a pause screen).

**Exported values.** Mark a field `[Export]` and it becomes part of the scene file and the inspector. Only values
that differ from the C# default are written. Supported:

- numbers, booleans, text, enums
- vectors and colours
- references to other nodes
- resources and scenes
- lists of any of these

**Signals.** A signal tells the rest of the game that something happened, without knowing who listens:

- From code: `door.Opened.Connect(OnDoorOpened)`.
- In the scene file: `"connections": [{ "from": "Door", "signal": "Opened", "to": "Music", "method": "PlayFanfare" }]`.

## Scripts in TypeScript

A script can also be written in TypeScript. `scripts/Door.ts` next to `scripts/Hud.cs` works the same way: the engine
compiles it to a C# class of the project (tsnet, the engine's TypeScript compiler), so scene files, the editor, signals,
resources and C# code see no difference. The sample is `src/Examples/TsGame`.

```ts
import { NodeScript, Signal, Export, SimObject, Collider, float, int } from 'bdv';
import { Hud } from 'bdv:csharp';                    // a C# class of the same project
import { smoothstep } from './lib/ease';             // any TS module

export enum DoorState { Closed, Opening, Open }

export class Door extends NodeScript {
  @Export({ Min: 0.1, Max: 5, Group: 'Motion' }) OpenTime = 1.2;   // [Export(Min = 0.1f, Max = 5f, …)] public float
  @Export Uses: int = 3;                                           // public int
  @Export State = DoorState.Closed;                                // a C# enum DoorState: a dropdown in the inspector
  @Export Panel: SimObject | null = null;                          // a node path in the scene file
  readonly Opened = new Signal();                                  // public readonly Signal Opened
  readonly StateChanged = new Signal<DoorState>();                 // Signal<DoorState>
  private t = 0;

  override Ready(): void { this.Panel ??= this.GetNode('Panel'); }

  Open(): void {
    if (this.State !== DoorState.Closed) return;
    this.State = DoorState.Opening;
    this.StateChanged.Emit(this.State);
  }

  override Process(dt: float): void {
    if (this.State !== DoorState.Opening || !this.Panel) return;
    this.t = Math.min(this.OpenTime, this.t + dt);
    this.Panel.Transform.Position = this.Panel.Transform.Position.WithY(2.6 * smoothstep(this.t / this.OpenTime));
    if (this.t < this.OpenTime) return;
    for (const c of this.Panel.Components) if (c instanceof Collider) c.Enabled = false;
    this.State = DoorState.Open;
    this.Opened.Emit();
    this.Tree.GetFirstNodeInGroup('hud')?.GetScript(Hud)?.Flash('The gate is open');
  }
}
```

**Setting up.**

- `tools/bdv new-script . Door --ts` writes `scripts/Door.ts`. The first time, it also adds `tsconfig.json` and one
  line to the `.csproj`: `<Import Project="…/tools/tsnet/BdvTsScripts.targets" />`.
- `--resource --ts` writes a resource class instead. `tools/bdv new-resource . LootTable common --ts` does both.
- You need Node 22.18 or newer on the `PATH`.
- `tsconfig.json` lets VS Code check your scripts. It points at the engine's `tools/tsnet/lib/bdv.d.ts` and at
  `obj/tsnet/csharp.d.ts`, which holds the project's own C# classes.

**The rules.**

- **Names are the engine's.** They are the C# names: `Ready()`, `Process(dt)`, `Position`, `AddToGroup`,
  `Input.GetVector(…)`, `Tree.Autoload(…)`. Everything a C# script can call is in `bdv.d.ts`, with the C# types in the
  signatures.
- **A script is an exported class.** `export class X extends NodeScript` (or `extends Resource`, or another script
  class). It needs a constructor without required parameters, because the scene loader creates it by name. Two
  script or resource classes can't share a name, because scripts share the project's namespace. Other exported classes
  can: when two modules export a helper class of the same name, each keeps its own.
- **Overrides.** Override the lifecycle methods with `override`: `EnterTree`, `Ready`, `Process(dt)`,
  `PhysicsProcess(dt)`, `OnInput(e)`, `OnUnhandledInput(e)`, `OnHud`, `ExitTree`.
- **Exports.**
  - Mark a field `@Export`, or `@Export({ Min, Max, Step, Group, Tooltip, Hint })`. The other engine attributes are
    decorators too: `@Tool` on a class, `@Range(0, 1)`, `@Tooltip('…')`, `@Header('…')`.
  - An exported `number` is a C# `float`. Write `Count: int`, `Ratio: double` or `Big: long` to choose the type; the
    names come from `bdv`.
  - These types also export: `boolean`, `string`, vectors, `Color`, engine enums, your exported TS enums (as C#
    enums), node references (`SimObject | null`, or a script class), resources (a TS or C# resource class,
    `PackedScene`) and arrays (`string[]`).
  - `private`, `protected` and `#name` members don't appear in the inspector.
- **Signals.** `readonly Hit = new Signal<int, Vector3>()` takes up to three arguments. Use `Emit(…)`,
  `Connect(handler)` and `Disconnect(handler)`. `this.Hit.Connect(this.OnHit)` followed by
  `this.Hit.Disconnect(this.OnHit)` disconnects the same handler. Scene-file connections can call TS methods. A TS
  `number` parameter accepts a C# `int` or `float` argument, and the other way round.
- **Vectors are values.** `Vector3`, `Quaternion` and `Matrix4x4` are C# structs, so assigning one copies it, as in
  Godot. TypeScript has no operators for them; use methods instead: `a.Add(b)`, `v.Mul(speed * dt)`,
  `d.Normalized()`, `p.WithY(0)`, `a.DistanceTo(b)`, `q.Rotate(v)`, and the statics (`Vector3.Lerp`, `Vector3.UnitY`).
  `this.Position.X += 1` writes the new position back.
- **Generic methods.** Write `this.GetNode<Player>('P')` or `this.GetNode(Player, 'P')`, and
  `this.Tree.Autoload(GameManager)`. Write `Resources.Load(LootTable, 'res://…')` for a resource.
- **`out` parameters.** Pass an `Out<T>` box: `const t = new Out<float>(); if (clip.TryGetMarker('hit', t)) …t.Value`.
- **C# lists.** Engine lists and arrays read as read-only TS arrays, and you get a copy. Change engine collections
  through their methods.
- **Numbers and overloads.** An engine method with both an `int` and a `float` overload (`Material.Set`,
  `Shader.SetUniform`) gets the `float` one for a computed number and the `int` one for an integer literal (`2`) or a
  value known to be an integer (`x | 0`), as in C#.
- **Web Audio.** `import { WebAudio } from 'bdv'` is the engine's Web Audio API with the browser's names:
  `new WebAudio.AudioContext()`, `new WebAudio.OfflineAudioContext(1, n, 44100)`, `createOscillator()`,
  `param.setValueAtTime(…)`, `onended`, `startRendering()` (a promise), `getChannelData()` (a `Float32Array`).
- **The JS runtime is there.** `console.log`, `Math`, `JSON`, `Map` and `Set` all work. Promises, `async` / `await`,
  `setTimeout`, `setInterval` and `requestAnimationFrame` run on the game's frames. Generators work fully (`yield` as a
  value, `yield*` with its result, `next(v)`, `throw`, `return`). `import('./x.ts')` gives a promise of the module's
  namespace (every script module is already loaded; the promise settles on a later frame, as in a browser).
- **Mixing languages.**
  - TS scripts import the project's C# classes from `'bdv:csharp'`.
  - C# code uses TS classes by name (`Tree.Autoload<GameManager>()`, `door.Opened.Connect(…)`), because they are C#
    classes of the same project.
  - Scenes reference both kinds of script.

**Workflow.**

- `tools/bdv run .` and `tools/bdv editor .` watch `.ts` files too. Saving one recompiles it in about 0.1–0.3 s and
  hot-reloads like a `.cs` save.
- A TypeScript error appears as `scripts/Door.ts(12,5): error TS2322: …`, in the terminal and in the editor's console,
  and the last good build keeps running.
- C# errors in the generated code point at the `.ts` line, and so do exception stack traces.
- `dotnet build`, `dotnet run` and `tools/bdv validate .` compile the scripts first. The generated C# lands in
  `obj/tsnet/`; don't edit it.
- `docs/TSNET.md` *Script projects* describes the mapping in detail.

## Scenes and instances

A scene file is a node tree. Any scene can be placed inside another as an **instance**, and each instance can
change things:

```jsonc
{ "name": "Brute", "scene": "res://scenes/enemy.scene.json", "position": { "x": 4, "y": 0, "z": -2 },
  "script": { "stats": "res://resources/brute.res.json" },     // different exported values
  "overrides": { "Body": { "material": "red" } },               // changes to nodes inside the instance
  "children": [ { "name": "Crown", "mesh": { "primitive": "cone" } } ] }   // extra nodes added to it
```

**Saving.** A scene saves only the differences from the original scene. So editing `enemy.scene.json` changes
every enemy in every level, and each instance keeps its own changes. This also works while the game is running.

**Spawning from code.** Load the scene with `PackedScene.Load("res://scenes/bullet.scene.json")`, call
`.Instantiate()`, and add the result to the tree. Nodes spawned while the game runs are not written into the level
when it is saved.

## Resources

Resources are shared data. Define the type once in C#:

```csharp
public sealed class EnemyStats : Resource
{
    [Export] public int Health = 3;
    [Export] public float Speed = 2.5f;
}
```

Then write one small file per variant: `{ "type": "EnemyStats", "health": 9, "speed": 1.9 }`.

- Load it with `Resources.Load<EnemyStats>("res://resources/brute.res.json")`. The same path always gives the same
  shared object.
- Edit the file while the game runs and every user of it updates.

## project.json

```jsonc
{
  "name": "Starter",
  "mainScene": "res://scenes/main.scene.json",
  "window": { "title": "Starter", "width": 1600, "height": 900 },
  "render": { "environment": "res://resources/look.env.json" },
  "physics": { "tickRate": 60, "layers": ["world", "player", "enemies", "pickups"] },
  "autoload": [ { "name": "Game", "script": "GameManager" } ],
  "input": { "jump": ["Space", "Pad:A"], "move_left": ["A", "Left", "Pad:LeftX-"] }
}
```

- **Input:** read actions by name with `Input.IsActionPressed("jump")` and `Input.GetVector(...)`. Code never needs
  to name a key.
- **Autoloads:** reachable from any script with `Tree.Autoload<GameManager>()`.

## Workflow

- **Fast iteration.** `tools/bdv run .` keeps the game running.
  - Saving a `.cs` or `.ts` file recompiles and restarts it in about a second.
  - Saving a `.json` file updates scenes, resources, materials and the look in place.
- **Checking.** `tools/bdv validate .` loads everything and lists problems: unknown script types, misspelled
  exported values, broken connections, missing files. It also checks that every scene saves back unchanged.
  - `tools/bdv fmt .` rewrites hand-edited scene files in the canonical saved form.
  - `dotnet run -- --dump-tree` prints the running node tree.
- **Screenshots.** `tools/bdv shot . out.png --start -- --scene res://scenes/test.scene.json`.
  - `tools/bdv shot . later.png --keep --frames 60` continues that same running program for 60 more frames (leave the
    app args out; a running program can't take new ones). If it can't continue, it starts fresh and says why
    (`"kept": false`, `keepNote`). Details: AGENTS.md "Screenshots: `tools/bdv-shot`".
- **New files.**
  - `tools/bdv new-script . Name` (add `--resource` for a data type, `--ts` for TypeScript)
  - `tools/bdv new-scene . name --script Name`
  - `tools/bdv new-resource . Type name`
- **The editor.** `tools/bdv editor .`

## Web games

A web game — a Vite project: `index.html`, TypeScript, three.js, a DOM/CSS HUD, like the ones in
`~/Desktop/Work/bdv-architect` — becomes an engine project without changing a line of it. The TypeScript stays the source
of truth: the engine compiles it with tsnet (`docs/TSNET.md`) on every build, and the same folder keeps running in Chrome
with `npm run dev`.

```bash
tools/bdv import ~/Desktop/Work/bdv-architect/dive-or-die --args "--quick dive"
#   → ~/BdvProjects/dive-or-die/{project.json, DiveOrDie.csproj, .gitignore}, pointing at the game's folder
tools/bdv editor ~/BdvProjects/dive-or-die      # the editor (docs/EDITOR.md "Web games"); saving a .ts reloads the page
tools/bdv run ~/BdvProjects/dive-or-die         # a window with hot reload
cd ~/BdvProjects/dive-or-die && dotnet run      # or plain dotnet (dotnet build compiles the game first)
```

The Project Manager's **Import web game…** does the same and opens the project.

**Options of `tools/bdv import <game folder>`.**

- `--into <folder>`: where the project folder is made (default `~/BdvProjects`); `--name N`: its name (default: the game
  folder's).
- How the project holds the game:
  - by default it **points at the game's folder** (`"game": "/abs/path"`). Nothing is written into the game.
  - `--copy` copies the game into `<project>/game/` (its `node_modules` is linked, not copied);
  - `--in-place` writes `project.json` and the `.csproj` into the game's folder itself (the only option that touches it).
- `--args "--quick dive"`: the arguments the project starts with. Like `tsnet run`'s, `--key value` arguments become the
  page's URL parameters (`?quick=dive`). They are the project's *Game arguments* in the Project Manager, where you can change
  them; `tools/bdv run <project>` without `--` arguments uses them.
- A folder is a web game when it has `index.html` with a `<script type="module" src="….ts">`. Anything else is refused.

**The project folder.**

```jsonc
// project.json
{ "kind": "web", "name": "SINK or SWIM",
  "game": "/Users/you/Desktop/Work/bdv-architect/dive-or-die",   // absolute, or relative to the project ("game", ".")
  "html": "index.html", "entry": "src/main.ts",                    // the page and its module script
  "args": "--quick dive",                                          // what it starts with
  "description": "A complete single-player web clone of …" }       // shown in the Project Manager
```

The `.csproj` references the engine, names its arguments (`<BdvEditorArgs>`) and imports
`tools/tsnet/BdvWebGame.targets`. Before C# compiles, that step runs `tsnet webproject`: the game's module closure becomes
`obj/tsnet-web/*.cs` (only changed files are rewritten; an unchanged game is not compiled again) plus `__webmain.cs`, whose
`BdvWebGame.__WebMain` runs the page in the engine's web host. The live host (`tools/bdv run`, `tools/bdv editor`) does the
same in memory and watches the game's sources (`.ts`, `.css`, `.html`, `.json`, shaders; not `public/`). Node 22.18 or newer
must be on the `PATH`.

A web project has no scenes or resources of its own: `tools/bdv validate` builds it, and `tools/bdv fmt` does not apply.

## Existing code-first games

Games written entirely in C# keep working unchanged and can adopt pieces one at a time:

- attach scripts to the nodes they build;
- tag their simulation classes `[Inspectable]` and link them with `node.SetMeta("entity", obj)`, so the editor shows
  them;
- define input actions;
- boot a standard scene tree inside their own `Game` with `ProjectGame.Boot(World, settings)`.

See *Code-first games* in `AGENTS.md`.
