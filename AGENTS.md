# BdvEngine — AI Prototyping Cheatsheet

Everything you need to prototype a 2D or 3D scene in **BdvEngine** (C# / .NET 10 / OpenGL). This
engine is *not* in your training data — this file **is** the API. Read it, then write a sketch.

**Making a game, not a one-file prototype?** Use the standard project model — Godot's (scenes, scripts on nodes,
signals, packed scenes, resources, autoloads, input map): section *Making a game (the standard project model)*,
example `src/Examples/Starter`, `tools/bdv new MyGame`.

**Code readability standard (mandatory for all edits to `src/`):** Follow `.editorconfig` and `CLAUDE.md` — max 120 chars/line, one statement per line (no single-line multi-statement blocks or inline `switch` cases), descriptive variable/field names (no 1–2 char non-math abbreviations), and split files >600 lines via `partial class`.

## The loop (this is how you "see" your result)

A whole prototype is **one `.cs` file**. No project, no boilerplate. Iterate like Vite + a headless
screenshot script: a **live host** keeps your sketch compiled and running, and every edit → PNG takes
under a second for a sketch and 2–5 s for an example-project dev view, instead of a `dotnet run` build
(several seconds, tens of seconds on a loaded machine).

```bash
# 1. once: start a live host on the file (leave it running — run_in_background / a second shell)
tools/bdv-live sketches/mything.cs --offscreen          # headless; without --offscreen you get a live window
# 2. after every edit: screenshot it, then LOOK at the PNG
tools/bdv-shot sketches/mything.cs out.png              # prints one JSON line: ok, path, timings, errors
tools/bdv-shot sketches/mything.cs out.png --frames 60 --size 1600x900 -- --nostats --night   # app args after --
tools/bdv-shot sketches/mything.cs out.png --start      # no host yet? starts one in the background, then shoots
```

`out.png` is your browser preview: edit → `bdv-shot` → open the PNG → fix → repeat. A compile error comes
back in the JSON as `file(line,col): error CS…` (the last good build keeps serving, with the errors drawn on
it); a crash comes back as the exception with file:line, and the host stays up. Example projects work the
same way, host started on the project folder — `tools/bdv-shot src/Examples/Netherreign out.png --start -- --view nature`.
Everything else: *Live reload*.

The plain one-shot run still works (`bdv-shot` falls back to it when no host serves the target):

```bash
dotnet run sketches/mything.cs                          # interactive window (drag to orbit / arrows / wheel)
dotnet run sketches/mything.cs -- --shot out.png        # render, save frame 30 as a PNG, exit
#   -- --frames 60       capture at frame 60 (default 30; lets animation/settling happen)
#   -- --size 1600x900   window size (bigger than the screen → rendered offscreen at exactly that size)
#   -- --nostats         hide the FPS box (clean shots of your own UI)
#   -- --hidden          (or BDV_HIDDEN=1) never show a window: it is created invisible, frames render offscreen at the
#                        window's pixel ratio, paced at the display rate; shots, /status, /editor/* work the same. Use it for
#                        every automated run (agents, gates — GateKit sets it); tools/bdv-live / bdv-editor take --hidden too
#   -- --exit-after 120  run 120 frames and exit cleanly, no PNG (self-checking sketches)
#   -- --fixed-dt 0.016667  every frame advances exactly this much (same picture every run)
dotnet run -c Release sketches/mything.cs -- --shot out.png   # heavy procedural setup: optimised, 3-5x faster CPU
```

(The live host always compiles optimised.)

## Sketch skeleton (copy this)

```csharp
#:project ../src/BdvEngine/BdvEngine.csproj      // path from sketches/ to the engine project
// the editor (F1) and the web layer (DOM, three.js, Web Audio); a native-only sketch can leave it out:
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
using BdvEngine;
using System.Numerics;

Sketch.Run(
    setup: w =>
    {
        // build the scene ONCE: camera, lights, objects
    },
    update: (w, dt) =>
    {
        // per-frame logic (dt = seconds). optional.
    },
    draw: w =>
    {
        // immediate-mode 2D drawing (Draw.* / SpriteBatcher.*). optional; used for 2D sketches.
    }
);
```

`w` is a **World** (the whole scene). `Sketch.Run` also accepts `title:`, `width:`, `height:`.

## Making a game (the standard project model)

**Building a game rather than a one-file prototype? Use this.** It is Godot's model in C#: a project folder with
scenes (node trees as data), scripts attached to nodes, signals, packed scenes instanced with overrides, resources,
autoloads and an input map. The editor and other agents understand any game built this way without per-game code.
Sketches (above) stay the tool for one-file experiments. The complete example is `src/Examples/Starter`, a top-down
action game built only this way. Read it.

```bash
tools/bdv new MyGame --template topdown      # or 3d | 2d; --dir <parent>  → a buildable, runnable project
cd MyGame
tools/bdv validate .                          # loads every scene/resource; prints problems; exit 0/1  (path to tools/bdv from your cwd)
tools/bdv shot . out.png --start              # screenshot through the live host (-- app args after --)
tools/bdv run .                               # play in a live window: .cs edits recompile, .json edits reload in place
tools/bdv new-script . Turret                 # scripts/Turret.cs;  new-scene . turret --script Turret;  new-resource . TurretStats heavy
tools/bdv fmt .                               # rewrite scene files in the canonical saved form (after hand edits)
dotnet run -- --dump-tree                     # print the node tree (names, scripts, instances, groups, positions)
```

### Layout

```
MyGame/
  project.json              name, main scene, window, look, physics layers, autoloads, input map
  Program.cs                BdvEngine.ProjectRunner.Run(args);   ← the whole entry point
  MyGame.csproj             references the engine
  scenes/main.scene.json    node trees; instances of other scenes; signal connections
  scripts/*.cs              NodeScript subclasses (behaviour) and Resource subclasses (data types)
  resources/                *.res.json (typed data), materials/*.material.json, *.env.json (look preset)
  assets/                   models, textures, sounds
```

`res://path` means the project folder. `user://path` is a per-user writable folder for saves. Every file is small
JSON with comments and trailing commas allowed. Saves write only non-default values, in a fixed key order, with
small objects on one line, so a diff shows exactly what changed.

### Godot → BdvEngine

| Godot | BdvEngine |
|---|---|
| `Node`, `Node3D` | `SimObject` (a node; `Transform`, children, components) |
| `extends Node3D` script | `class Player : NodeScript` attached to a node (`"script": {"type": "Player"}`) |
| `_enter_tree` / `_ready` / `_exit_tree` | `EnterTree()` / `Ready()` / `ExitTree()` |
| `_process(delta)` / `_physics_process(delta)` | `Process(float dt)` / `PhysicsProcess(float dt)` (fixed step, `physics.tickRate`) |
| `_input` / `_unhandled_input` | `OnInput(InputEvent e)` / `OnUnhandledInput(InputEvent e)`; `SetInputAsHandled()` |
| `@export var speed := 6.0` | `[Export] public float Speed = 6f;` (`Min`, `Max`, `Step`, `Group`, `Tooltip`, `Hint`) |
| `signal hit(dmg)` / `emit_signal` | `public readonly Signal<int> Hit = new();` / `Hit.Emit(3)` (or `[Signal] public event Action<int>? Hit;`) |
| `connect("hit", f)` | `Hit.Connect(OnHit)`; in a scene file `"connections": [...]` |
| `get_node("A/B")`, `$A/B`, `%Name` | `GetNode("A/B")`, `GetNode<Enemy>("A/B")`, `GetNode("%Name")` |
| `get_tree()` | `Tree` (pause, groups, timers, deferred calls, scene changes) |
| `add_to_group` / `get_nodes_in_group` / `call_group` | `AddToGroup("enemies")` / `Tree.GetNodesInGroup<Enemy>("enemies")` / `Tree.CallGroup<Enemy>("enemies", e => …)` |
| `queue_free()` / `call_deferred` | `QueueFree()` / `CallDeferred(() => …)` |
| `PackedScene`, `instantiate()` | `PackedScene.Load("res://…")`, `.Instantiate()` / `.Instantiate<Enemy>()`; `[Export] public PackedScene? Bullet;` |
| instanced child scene + editable overrides | `{ "name": "Grunt2", "scene": "res://scenes/enemy.scene.json", "script": {…}, "overrides": {…} }` |
| `Resource` + `.tres` | `class EnemyStats : Resource` + `{ "type": "EnemyStats", … }` in `*.res.json`; `Resources.Load<EnemyStats>(…)` |
| `Environment` resource | `*.env.json` look preset (`EnvironmentPreset`) |
| Autoload (singleton) | `"autoload": [{ "name": "Game", "script": "GameManager" }]` → `/root/Game`, `Tree.Autoload<GameManager>()` |
| InputMap / `Input.is_action_pressed` | `"input": { "jump": ["Space", "Pad:A"] }` / `Input.IsActionPressed("jump")`, `Input.GetVector(…)` |
| `process_mode` (pausable / always / when paused) | `node.ProcessMode = ProcessMode.Always` / `"processMode": "Always"`; `Tree.Paused` |
| `Camera3D`, `Area3D`, `Timer` | built-in scripts `Camera3D` (follow + smoothing, ortho), `Area3D` (`BodyEntered`/`BodyExited`), `TimerNode` |
| `@tool` | `[Tool]` (runs while the editor has scripts off: `Tree.ScriptsActive = false`) |
| `res://`, `user://` | the same |

### A script

```csharp
using System.Numerics;
using BdvEngine;
namespace MyGame;

public sealed class Enemy : NodeScript
{
    [Export] public EnemyStats? Stats;                               // a data resource, set in the scene file
    [Export(Min = 0, Max = 1, Group = "Loot")] public float DropChance = 0.5f;
    [Export(Group = "Loot")] public PackedScene? Drop;                // "res://scenes/coin.scene.json"
    public readonly Signal<Enemy> Died = new();

    int _hp;
    public override void Ready() { _hp = Stats?.Health ?? 3; AddToGroup("enemies"); }

    public override void Process(float dt)
    {
        var player = Tree.Autoload<GameManager>().Player;           // global state lives in an autoload
        if (player == null) return;
        var to = player.Position - Position; to.Y = 0;
        if (to.LengthSquared() > 0.01f) Position += Vector3.Normalize(to) * (Stats?.Speed ?? 2f) * dt;
    }

    public void TakeDamage(int n)
    {
        if ((_hp -= n) > 0) return;
        if (Drop != null && Random.Shared.NextSingle() < DropChance)
        {
            var coin = Drop.Instantiate();
            coin.Transform.Position = Position;
            Tree.CurrentScene!.AddChild(coin);                      // enters the tree: its scripts start
        }
        Died.Emit(this);
        QueueFree();                                                 // leaves at the end of the frame
    }
}
```

Rules:

- **Public parameterless constructor.** Do setup in `Ready()`, not the constructor. The loader creates scripts by
  type name and reads defaults from a fresh instance.
- **Exports are config, private fields are state.** An `[Export]` field the game changes at runtime gets saved as
  an override when the scene is saved mid-play.
- **`dt` is a float in seconds,** clamped to `Tree.MaxProcessDelta` (0.1 s).

**Order.** `EnterTree` runs parents first. `Ready` runs children first, once per node. Each frame runs input
events (deepest/last node first), then the physics ticks, then `Process` (tree order), then timers, deferred calls
and queued frees. `ExitTree` runs children first. While `Tree.Paused`, only nodes whose `ProcessMode` is `Always`
or `WhenPaused` run. That covers their scripts, components and behaviors; animators and particles freeze too.

### A scene file

```jsonc
{
  "version": 1,
  "name": "Grove",                                   // the root node (it can carry a script, groups, a mesh…)
  "environment": "res://resources/look.env.json",    // optional: applied when this is the main scene
  "nodes": [
    { "name": "Ground", "mesh": { "primitive": "plane", "size": 90 }, "material": "res://resources/materials/grass.material.json",
      "collider": { "shape": "box", "size": { "x": 90, "y": 1, "z": 90 }, "center": { "x": 0, "y": -0.5, "z": 0 } } },
    { "name": "Player", "scene": "res://scenes/player.scene.json", "position": { "x": 0, "y": 0, "z": 6 } },
    { "name": "Brute", "scene": "res://scenes/enemy.scene.json", "position": { "x": -3, "y": 0, "z": -10 },
      "script": { "stats": "res://resources/brute.res.json" },            // override the instance root's exports
      "overrides": { "Body": { "material": "red" }, "Body/EyeL": { "visible": false } },   // inner nodes, by path
      "children": [ { "name": "Crown", "mesh": { "primitive": "cone" }, "material": "gold" } ] },  // added nodes
    { "name": "Camera", "script": { "type": "Camera3D", "follow": "../Player", "offset": { "x": 0, "y": 17, "z": 12 }, "smoothing": 5 } },
    { "name": "Spawner", "groups": ["spawners"], "script": { "type": "Spawner", "enemy": "res://scenes/enemy.scene.json" } },
    { "name": "Hud", "scene": "res://scenes/hud.scene.json", "processMode": "Always" }
  ],
  "connections": [
    { "from": "Player", "signal": "HealthChanged", "to": "Hud", "method": "OnHealthChanged" },
    { "from": "Spawner", "signal": "WaveStarted", "to": "/root/Game", "method": "OnWaveStarted", "flags": ["deferred"] }
  ]
}
```

Every key of "Scenes as data" still applies: `mesh`, `material`, `light`, `collider(s)`, `components`, `model`, `lod`,
`billboard`. On top of them:

**Node keys:**

| Key | What it does |
|---|---|
| `script` | A type name or `{ "type": …, …exports }`; `scripts` for several |
| `groups` | Groups the node is in |
| `visible` | Show/hide the node |
| `processMode` | Pause behaviour |
| `unique` | Reachable as `%Name` |
| `scene` | Makes the node an instance of that scene file |
| `overrides`, `children` | On an instance: changed keys of inner nodes, and nodes added under it |
| `collider.dynamic` | The collider moves every frame |

**Mesh primitives:** `cube`, `sphere`, `plane`, `roundedBox`, `cylinder`, `cone`, `capsule`, `torus`, `icosphere`.
Parameters are named, e.g. `{ "primitive": "cylinder", "radiusTop": 0.2, "height": 2 }`.

**Material keys:** `emissive` (`"#hex"` or HDR `{x,y,z}`), `emissiveIntensity`, `blend`, `castShadows`,
`receiveShadows`, `flatShading`, `uvScale`.

**Where things go:**

- Material: a file `res://….material.json` (shared, editable, hot-reloaded), or a name declared in `materials`.
- Node reference export: a path relative to the scripted node (`"../Player"`, `"/root/Game"`, `"%Hud"`).
- Resource export: a `res://` path, or an inline `{ "type": … }` object.
- Connection: paths relative to the scene root (`"."` is the root). Absolute `/root/…` paths are wired when the scene
  enters the tree. Optional keys: `flags` (`deferred`, `oneShot`) and `binds` (extra arguments). The method may take
  all of the signal's arguments, a prefix of them, or none.
- Instance: saving writes only what differs from its source scene. Editing the source updates every instance live,
  and the instances keep their overrides. A scene instancing itself, directly or not, is reported as an error.

`.prefab.json` files work as `scene` too, and gain overrides. The old `"prefab"` key keeps its old meaning (name +
transform only).

### Resources, project.json, input, autoloads

```jsonc
// resources/brute.res.json — a Resource subclass, only values that differ from the C# defaults
{ "type": "EnemyStats", "health": 9, "speed": 1.9, "size": 1.6, "body": "res://resources/materials/slime_brute.material.json" }
```

- **Loading:** `Resources.Load<T>("res://…")` is cached; the same path gives the same shared instance, and
  `res.Duplicate<T>()` makes a private copy.
- **Hot reload:** an edited file updates the instance in place and emits `res.Changed`. This works for data,
  materials, look presets and scenes.
- **Saving:** `Resources.Save(res, path)`.

`project.json` (every key but `mainScene` optional):

```jsonc
{ "name": "Starter", "mainScene": "res://scenes/main.scene.json",
  "window": { "title": "Starter", "width": 1600, "height": 900 },
  "render": { "environment": "res://resources/look.env.json" },        // + any look key to override it
  "physics": { "tickRate": 60, "layers": ["world", "player", "enemies", "pickups"] },   // layer i = collider bit 1<<i
  "autoload": [ { "name": "Game", "script": "GameManager" }, { "name": "Music", "scene": "res://scenes/music.scene.json" } ],
  "input": { "move_left": ["A", "Left", "Pad:LeftX-"], "fire": ["Space", "Mouse:Left", "Pad:RightTrigger"],
             "pause": { "deadzone": 0.5, "bindings": ["Escape", "Pad:Start"] } } }
```

**Autoloads:**

- Created in order before the main scene, each ready before the next.
- Each one is a node at `/root/<Name>` that survives scene changes. It's the home of game kernels and managers.
- Reach one with `Tree.Autoload<GameManager>()`.

**Bindings** (the map may also live in its own file: `"input": "res://input.json"`, same object):

- Keys are `Key` enum names: `"A"`, `"Space"`, `"Left"`, `"ShiftLeft"`, `"Number1"`.
- `"Mouse:Left|Right|Middle|WheelUp|WheelDown"`.
- `"Pad:A|B|X|Y|Start|Back|LeftBumper|DPadUp…"`, and pad axes `"Pad:LeftX-"`, `"Pad:RightY+"`, `"Pad:LeftTrigger"`.

**Reading input:**

- `Input.IsActionPressed`, `IsActionJustPressed`, `IsActionJustReleased`, `GetActionStrength`, `GetAxis`,
  `GetVector`. Keyboard actions read as released while a UI text field has focus.
- `Input.ActionPress("fire")` / `ActionRelease` drive the game from code; scripted play and tests use them.
- Physics layer bits by name: `Project.Layer("enemies")` and `Project.LayerMask("world", "enemies")`.
- Game flags: `Project.Args.Has("autoplay")`, `Project.Args.Int("seed", 1)`.

### Code-first games

A game built in C# (like the three example ports) uses this incrementally. Nothing changes until it opts in.

```csharp
// 1. scripts on code-built nodes — they get Ready/Process/signals/groups exactly like scene-built ones:
var turret = new SimObject(World.NextId(), "Turret");
turret.AddScript(new Turret { Range = 12 });
World.Scene.Root.AddChild(turret);                 // EnterTree + Ready now; Process every frame
// 2. make a plain sim object inspectable and link it to its visual node (no adapter code):
[Inspectable] public sealed class Character { public string Name; public float Hunger; … }
view.Root.SetMeta("entity", character);            // the editor's inspector shows the character's fields
// 3. input map without project.json:
Input.AddAction("pause", "Escape", "Pad:Start");
// 4. a standard tree inside your own Game (autoloads + main scene from a project.json):
ProjectGame.Boot(World, Project.Load("data/project"));   // call World.Scene.Tree.DrawHud() from OnHud for script HUDs
```

Code-built nodes are normal nodes: they have paths (`/root/…`; duplicate names get `name[i]`), show in the editor and
`--dump-tree`, and can join groups. They have no `Owner`, so a standard scene save leaves them out. Runtime-spawned
nodes stay out of level files for the same reason. Use `SceneFiles.AddNode` to make one part of a file.

**Gate:** `dotnet run tools/check_standard.cs` (see *Gates*). The editor-facing API is in
`src/BdvEngine/Project/EDITOR_API.md`; the human guide is `docs/PROJECTS.md`.

### Scripts in TypeScript

A script can be TypeScript: `scripts/Door.ts` next to `scripts/Hud.cs`. `tools/bdv new-script . Door --ts` also adds
tsconfig.json and the csproj line (`<Import Project="…/tools/tsnet/BdvTsScripts.targets" />`). tsnet compiles it to a
C# class of the project, so scenes, the editor, signals and C# code see no difference. Hot reload, `bdv validate` and
`dotnet build` all handle it. Sample: `src/Examples/TsGame`. Rules and the mapping: docs/PROJECTS.md *Scripts in
TypeScript*, docs/TSNET.md §11. The typings are `tools/tsnet/lib/bdv.d.ts`, generated from the engine.

```ts
import { NodeScript, Signal, Export, Input, Vector3, float, int } from 'bdv';   // the engine, C# names
import { Hud } from 'bdv:csharp';                                               // the project's C# classes
export class Player extends NodeScript {
  @Export({ Min: 1, Max: 20 }) Speed = 6;          // [Export(Min = 1, Max = 20)] public float Speed
  @Export Lives: int = 3;                          // public int Lives
  readonly Hit = new Signal<int>();                // Signal<int>
  override Process(dt: float): void {             // public override void Process(float dt)
    const v = Input.GetVector('move_left', 'move_right', 'move_up', 'move_down');
    this.Position = this.Position.Add(new Vector3(v.X, 0, v.Y).Mul(this.Speed * dt));   // no operators: methods
    this.Tree.GetFirstNodeInGroup('hud')?.GetScript(Hud)?.Flash('moving');
  }
}
```

Vectors are values, as in Godot. `this.Position.X = 1` writes the vector back. Generic methods are called
`GetNode<T>(p)` or `GetNode(T, p)`. `out` parameters take an `Out<T>`. Promises and `setTimeout` run on the game's
frames. TS errors show as `scripts/X.ts(line,col)`. Gate: `dotnet run tools/check_tsscripts.cs`.

---

## Live reload (`tools/Live`): edit → PNG in under a second

One long-running process per target. It compiles the sketch — or a whole example project — **in memory
with Roslyn** against the prebuilt engine, runs it in the same process, watches the files, and on save
re-parses only the changed files, re-emits, and restarts the program. Every restart is a clean start (a
fresh copy of the engine with fresh statics, a fresh GL context that takes all GPU objects with it), so a
reload behaves exactly like a new `dotnet run` — minus MSBuild and process start-up.

Measured on the shared 10-core M4 (edit a file, then shoot at once; wall time of the command):

| | `dotnet run … --shot` | live host (`bdv-shot`) |
|---|---|---|
| sketch `battlemap_test` (1600×900, 30 frames), edit → PNG | 1.8–4 s at load 20–35; 18–20 s at load 100 | **0.4–0.9 s** |
| Netherreign `--view smoke` (134 files, 35k lines), edit → PNG | 5–6 s at load 20; 17–51 s at load 40–100 | **2.1–2.4 s** |
| Netherreign `--view nature`, edit → PNG | 5–11 s; 13–38 s at load 40–100 | **3.6–4.7 s** |
| same shot again, nothing changed | 2–10 s | 0.1–0.5 s |
| another view / other args, no edit | 3–10 s | 1–1.7 s |
| no host yet → first PNG (`--start`) | — | sketch 1.5 s, Netherreign 7–10 s |

For a project, most of it is Roslyn re-emitting every file (1.4–3.5 s for Netherreign; there is no partial
emit); loading the view, stepping 30 frames and writing the PNG take ~0.5–1 s. The host compiles an edit
the moment it lands on disk, so when you shoot a few seconds after saving, part of that is already done.

```bash
tools/bdv-live <sketch.cs | project dir> [--offscreen] [--port 5320] [--dpr 2] [--sound] [-- app args]
tools/bdv-live src/Examples/Netherreign --offscreen -- --view nature    # a project dev view
tools/bdv-live status          # running hosts (port, pid, target, state)
tools/bdv-live stop [target | --port P]
```

- **Sketches**: top-level statements + `Sketch.Run`, unchanged. `#:project …/BdvEngine.csproj` is understood
  (the prebuilt engine is used), `#:property X=Y` is applied; `#:package` / other `#:project`s are not available.
- **Projects** (`src/Examples/*`): every `.cs` under the folder except `bin/ obj/` and `<Compile Remove>`;
  `LangVersion`, `Nullable`, `ImplicitUsings`, `AllowUnsafeBlocks`, `NoWarn`, `DefineConstants` and `<Using>` items
  (`Include` / `Static` / `Alias` / `Remove`, as MSBuild's GlobalUsings.g.cs) from the csproj and
  `Directory.Build.props`; source generators (`[GeneratedRegex]`, `[JsonSerializable]`, `[LibraryImport]`) run. The
  program's own `Program.cs` / `--view` dispatch runs unchanged, with the project folder as the working directory
  (assets resolve as with `cd <project> && dotnet run`).
- **`--offscreen`**: headless — no window, no Dock icon, muted (`--sound` to hear it). Without it a window shows the
  running program (scaled to fit, never cropped), takes keyboard and mouse, and reloads in place on save; the window
  title shows the build state.
- **Pixel ratio** ([fontsharp]): a windowed host renders the program at the ratio its window shows it at — the window's
  backing scale (Retina: 2) when the window has the program's size, less when the OS clamped it (a 1600×900 game in a
  1470×810-point window: ×1.8) — so the window shows the frame 1:1 (it used to render at ×1 and stretch it: blurred text).
  The program's CSS / window size stays its own; a resized window or another screen re-sizes the frame. `--dpr R` forces
  a ratio (`--dpr 1`: cheaper on a busy machine); `--offscreen` hosts render at ×1 unless given `--dpr`.
- **Several agents**: one host per agent/target. Default port 5320; if it is taken the next free one is used. Hosts
  register in `~/.bdv-live/`, which is how `bdv-shot` finds the one serving a target.
- **Engine edits**: `tools/bdv-live` / `bdv-shot` rebuild the host binary when engine sources are newer; running hosts
  then recompile against the new `BdvEngine.dll` on their own. A host that grows past `--max-mem` (6 GB) exits with
  code 75 and the wrapper restarts it.

### Screenshots: `tools/bdv-shot`

```bash
tools/bdv-shot <target> <out.png> [--frames N] [--size WxH] [--dt S] [--keep] [--start] [--port P] -- <app args>
```

- Same meaning as `dotnet run <target> -- <app args> --shot out.png --frames N --size WxH`: the program sees `--shot`
  (games switch to headless mode), the PNG is frame N after start. Each frame advances exactly `--dt` seconds
  (default 1/60; `--dt 0` = real time), so **the same code + args give the same picture every time**.
- Fast because the host restarted the program right after your save and only frames are left to step; the
  running program is reused when it already matches the build and args (and is not past frame N).
- **`--keep`** continues the running program — the one the last shot showed (or `/run` started) — for N more frames
  (`--frames`, default 30; `0` = the current frame): no restart, no build wait. Watch an animation progress, or look
  again at state a first shot's script (`--dbg …`) built.
  - App args: leave them out (no `--`) and the program keeps its own; the same ones also continue (`--frames`,
    `--size`, `--shot` don't count). A running program can't take *new* args (it read them at its start): a second
    `--dbg …` does not run inside it — put the whole script in the first shot (`wait N` between steps), or drop `--keep`.
  - When it can't continue (nothing running: none yet, it ended or crashed; other app args; another `--size`; no live
    host → the `dotnet run` fallback) the shot starts the program fresh, like one without `--keep`, **and says so**:
    `"kept": false`, `"keepNote": "not continued: <why>"`, a `[bdv-shot] --keep: …` line on stderr. Continued:
    `"kept": true`, `frame` = the program's frame count, `stepped` = N.
  - A headless host (`--start`) does not restart a program `--keep` shots drive when the code or the engine is rebuilt
    (by you or another agent): the next `--keep` shot continues it and its `keepNote` says newer code exists; the next
    shot without `--keep` (or `/run`) restarts on the new build and never reuses a kept program. Give the first shot of a
    sequence `--keep` too, so the program is held from its start (it starts fresh then, and says so). A visible host
    (`tools/bdv-live` window) still reloads on save; a `--keep` shot after that says `not continued: run X … was restarted`.
- No host for the target → plain `dotnet run … --shot` (prints a hint); `--start` launches a headless host in the
  background first, so the next shots are fast.
- Output: one JSON line on stdout, a summary on stderr, exit code 0 when ok. Fields: `ok`, `path`, `width`, `height`,
  `frame`, `stepped`, `run`, `restarted`, `kept` + `keepNote` (`--keep`), `compileMs`, `loadMs`, `stepMs`, `frameMs`,
  `captureMs`, `totalMs`, `drawCalls`, `console` (the run's output),
  `errors` + `stale: true` (compile failed — the PNG is the last good build, with the errors drawn on it), `crash`
  (exception text with file:line). Read the PNG, not just `ok`.

### HTTP API (localhost; what `bdv-shot` uses)

```bash
curl "localhost:5320/shot?out=/abs/x.png&frames=30&size=1600x900&dt=0.016667&args=--view%20nature%20--night%200.9"
curl "localhost:5320/run?args=--selftest%20kernel&wait=exit"    # run until the program exits → exitCode + console
curl "localhost:5320/run?target=sketches/other.cs"               # switch the host to another target
curl localhost:5320/status     # target, args, build (ok/errors/ms), run (frames, loadMs), memory, unload check
curl localhost:5320/errors     # last build's diagnostics
curl "localhost:5320/log?n=200"
curl "localhost:5320/window?out=/abs/w.png"   # what the visible window shows (letterboxing check)
curl localhost:5320/roots      # diagnostics: statics that still hold a finished run (→ /log)
curl localhost:5320/stop
```

`args=` is split like a shell line; repeat `arg=` instead for values with spaces. `args=` (empty) means no app args;
leaving it out keeps the host's current ones (with `keep=1`: the running program's — what `bdv-shot --keep` without
`--` sends). `keep=1` is `--keep` above.

### C# console: evaluate C# in the running game (`POST /eval`, `tools/bdv eval`, F12) — **docs/native/console.md**

The live and editor hosts (and `tsnet run --status-port`) evaluate C# inside the running program, on its main thread,
between frames. REPL state carries over between evals. The last expression comes back as JSON. The game's internal and
private members are reachable. `await Frames(30)` / `await Seconds(2)` count game frames and game time. Input drives the
game like a player: `await Hold(Key.W, 2)`, `await Turn(30)`, `await WalkTo(p)`; colliders apply. A small eval takes 6–8 ms.

```bash
tools/bdv eval --port 5341 'dbg.player.Pos'                    # one JSON line: ok, value, type, ms, frames, console
tools/bdv eval --port 5341 -v 'await Hold(Key.W, 2); dbg.player.Pos' --shot /abs/after.png
tools/bdv input --port 5341 'hold W 2s; turn 30; press Space'  # the input script; tools/bdv time --pause | --step 3
curl -X POST 'localhost:5341/eval?timeout=5' --data-binary 'dbg.help()'   # also /input /complete?pos=N /time /dbg
```

Games expose a typed debug surface with `Dbg.Expose("lunges", obj)`, `Dbg.Expose("dawn", () => …)` and
`Dbg.Live("player", () => p)`; evals then write `dbg.lunges.Drag(8)`. Engine time control: `Time.Paused`, `Time.Scale`,
`Time.Step(n)`. Gate: `dotnet run tools/check_console.cs`.

### Programs under the host

- Nothing to change. `Environment.Exit(n)` ends the run (the host reports the code and stays up);
  `Environment.GetCommandLineArgs()` returns the run's arguments; `BdvEngine.Dev.LiveHosting.IsHosted` says you are
  live. A crash in setup or in a frame is caught, printed with file:line, and the host waits for the next save.
- What persists across reloads: only what lives outside the program — files you write, the window (and, in the
  editor host, the editor's selection / camera / layout — see *Editor*).
- **`--editor`** (what `tools/bdv-editor` passes) turns the host into the docked editor: a resizable window showing the
  whole editor, frames that keep running headless too, and `/editor/*` endpoints. See *Editor (BdvEditor)*.
- Diagnostics: `tools/bdv-live bench <target>` (cold + warm compile times), `tools/bdv-live leaktest <target> -- <args>`
  (does a finished run unload? names the static that holds it if not; waits up to 10 s for a run whose thread is finishing).
- [malleus-glue] **Never subscribe to process-wide events** (`AppDomain.CurrentDomain.ProcessExit`, `UnhandledException`,
  `AssemblyLoadContext.Default.*`, static events of framework types) from engine or game code: the process outlives the run,
  so the handler pins the run's whole load context (engine copy, game, world, GPU wrappers) after every reload — MALLEUS
  hosts grew to 5–8.5 GB this way. For "when the program ends" use `BdvEngine.Dev.LiveHosting.AtExit(action)`: a
  ProcessExit handler in a normal process, the run's own teardown under the host. Background threads a run starts must end
  in its teardown (the pipeline precache does: `PipelinePrecache.Stop()`). Gate: `dotnet run tools/check_live_reload.cs`
  (frames step across reloads and eval timeouts, finished runs unload, host memory flat).

---

## Camera

`w.Camera` is one camera; ortho vs perspective is a mode.

```csharp
// 3D:
w.Camera.Perspective(fovDegrees: 60);          // (optional near:, far:)
w.Camera.Position = new Vector3(4, 4, 7);
w.Camera.LookAt(Vector3.Zero);
w.Camera.AddControls(new OrbitControls(target: Vector3.Zero, distance: 8, yaw: 0.7f, pitch: 0.5f));
w.Camera.AddControls(new PointerLockControls(eye: new Vector3(0, 1.7f, 5)));   // first person — see Input

// 2D:
w.Camera.Orthographic();
w.Camera.X = 640; w.Camera.Y = 360; w.Camera.Zoom = 1f;   // pan + zoom

// Handy (vw/vh = viewport size; in a Sketch update use w-agnostic values or a full Game for
// ViewportWidth/Height — sketches most often just use OrbitControls and skip manual rays):
Ray r      = w.Camera.ScreenRay(px, py, vw, vh);                        // screen pixel → 3D pick ray
Vector2 s  = w.Camera.WorldToScreen(worldVec3, vw, vh, out bool front); // anchor 2D UI to a 3D point
Vector2 wp = w.Camera.ScreenToWorld(px, py, vw, vh);                    // 2D screen → world
```

## Building a 3D scene

```csharp
// Lights (Environment.Sun is light 0; add point/dir lights as scene nodes):
w.Add(new DirectionalLight(new Vector3(-0.5f, -1f, -0.35f)));      // the sun
w.AddPointLight(new Vector3(3, 4, 2), Color.White, intensity: 8, range: 14);
w.Environment.Sky = new Vector3(0.45f, 0.55f, 0.70f);              // background
w.Environment.Ambient = new Vector3(0.3f, 0.3f, 0.35f);

// Objects — fluent: Add(primitive) → place → material. Returns an ObjectHandle.
w.Add(Primitives.Cube()).At(0, 0.5f, 0).Material(Materials.Standard(Color.Orange));
w.Add(Primitives.Sphere()).At(2, 0.6f, 0).Scale(1.2f)
   .Material(Materials.Pbr(Color.Yellow, metallic: 1f, roughness: 0.25f));
w.Add(Primitives.Plane(20)).Material(Materials.Standard(Color.Green));   // ground

// Helpers:
w.Add(GridHelper.Create(size: 20, divisions: 20));   // ground grid
w.Add(AxesHelper.Create(length: 2));                 // X=red Y=green Z=blue

// Load a real model (.glb):
w.Load("assets/hero.glb").At(0, 0, 0);

// Camera-facing sprite anchored at a 3D point (health bars, markers):
w.AddBillboard(new Vector3(0, 2, 0), Color.Red, width: 0.6f, height: 0.1f);

// Click-picking:
SimObject? hit = w.Pick(w.Camera.ScreenRay(px, py, vw, vh));
```

**Primitives:** `Primitives.Cube()`, `Primitives.Sphere(segments, rings)`, `Primitives.Plane(size)`.
**Materials:** `Materials.Standard(color)` (lit), `Materials.Unlit(color)` (flat), `Materials.Pbr(color, metallic, roughness)`.

**ObjectHandle** (returned by `Add`): `.At(x,y,z)` / `.At(Vector3)` / `.Scale(f)` / `.Scale(x,y,z)` /
`.RotateEuler(x,y,z)` / `.LookAt(Vector3)` / `.Material(name)` / `.Material(Material)` / `.Add(behavior)` /
`.Object` (the underlying `SimObject`).

Animate by keeping the handle and editing its transform in `update`:
```csharp
ObjectHandle cube = null!;
Sketch.Run(w => cube = w.Add(Primitives.Cube()).Material(Materials.Standard(Color.Red)),
           (w, dt) => cube.Object.Transform.Rotation += new Vector3(0, (float)dt, 0));
```

## Materials, lights and shaders (the three.js vocabulary)

**The physical model and the rest of the native material stack** — `MaterialShading.Physical` / `Lambert` / `Normal`
(clearcoat, sheen, iridescence, transmission + volume, specular / IOR, alpha hash, dithering), `EnvironmentProbe`
image-based light (`w.Environment.Ibl`), `LightComponent.SourceRadius`, `FogMode.Exp2`, `SurfaceHook.Light` / `Fog` / `Clip`,
`Material.Define`, `ShaderGlobals` (scene-wide uniforms, helpers, hook, fog), `PointsComponent` / `LineComponent` /
`Sprite3DComponent`, cube / typed-array / 3D textures, the frame-wide skinning joint buffer: **docs/native/materials.md**
(gate `dotnet run tools/check_materials2.cs`, both backends against three.js r186).

**GPU-driven instancing for effects** — `ComputeKernel` (GLSL compute over vertex / instance buffers, WebGPU), GPU-written
`MeshAttributeBuffer`s, > 5 custom attribute lanes and `ShaderGlobals` in `Materials.Shader` programs: **docs/native/vfx.md**
(gate `dotnet run tools/check_compute.cs`, both backends). <!-- [malleus-vfx] -->

If you know three.js, this is the mapping. `MeshStandardMaterial` → `Materials.New()`;
`ShaderMaterial` → `Materials.Shader()`; `PointLight`/`SpotLight` with `decay: 2` →
`AddPointLight`/`AddSpotLight` with `LightFalloff.Physical`; `WebGLRenderTarget` → `Snapshot`.
Intensities and colours carry over 1:1 when post-processing is on (linear HDR output).
`side`, `shadowSide`, `alphaMap`, `receiveShadow`/`castShadow`, float `color` → *Materials* below;
`DataTexture` / partial uploads → *Textures from pixels*; `setDrawRange` → *Mesh draw range*;
`PCFShadowMap` + `bias`/`normalBias`/`radius` → *Shadows*; `toneMapping` without a composer → `PostFx.InShader`.

### Materials — create one object, configure it fluently

```csharp
// MeshStandardMaterial: PBR, metal 0 / roughness 0.6, registered under a generated name.
var stone = Materials.New("stone", new Color(120, 112, 104))
    .WithPbr(metallic: 0f, roughness: 0.85f)
    .WithMaps(map: albedoTex, normal: normalTex, orm: ormTex, emissive: null, normalScale: 1f)
    .WithUv(new Vector2(4, 4));                         // texture repeat (+ optional offset)
w.Add(Primitives.Plane(12).Mesh, stone);                // Add(Mesh, Material) — no names needed

var crystal = Materials.New(color: new Color(30, 40, 60)).WithEmissive(new Vector3(0.3f, 0.7f, 1.6f), intensity: 2.5f);
var glass   = Materials.New(color: new Color(180, 220, 255, 90)).WithBlend(BlendMode.Alpha);
var spark   = Materials.New(color: Color.Orange).AsUnlit().WithBlend(BlendMode.Additive);
var gem     = Materials.New(color: Color.Red).WithPbr(0f, 0.3f).Flat();   // faceted look
var banner  = Materials.New(color: Color.White).WithMaps(map: clothTex).TwoSided();
```

Other knobs on `Material`: `AoStrength`, `NormalScale`, `EnvIntensity` (per-material reflection
strength), `DepthWrite` / `DepthTest`, `RenderOrder` (transparent sort), `AlphaCutoff`, `CastShadows`,
`SurfaceHook` (inject GLSL into the built-in shader — *Surface hooks* below) and `ShadowUsesShader`.
The old string-name API (`Materials.Pbr(...)`, `.Material("name")`) still works — `New` is just the
object-first route.

**Sharing and removing materials is safe — the lifetime rule.** `MaterialManager` reference-counts each material
*instance*. `MeshComponent`, `InstancedMeshComponent` and `SkinnedMeshComponent` take a reference when constructed,
give it back in `Unload` (once, however often it runs: `RemoveComponent`, `SimObject.Unload`) and take it again in
`Load`; switching `InstancedMeshComponent.Material` moves it. So:

- Removing one user (`RemoveComponent`, unloading its node, replacing parts with a merged mesh) never touches the
  material's other users — no hiding nodes "to keep the material alive".
- When the last user goes, the material is unregistered and gives back the textures it took **by name**
  (`new Material(name, "tex.png", …)`, `SetDiffuseTexture("name")`). Maps set as objects (`WithMaps`,
  `SetDiffuseTexture(Texture)`, ORM, emissive, `AlphaMap`) are never touched. A `Material` object your code still holds
  stays valid: using it again re-registers it and re-acquires its named maps. `Persistent = true` keeps it registered.
- Two distinct materials with the same (or empty) name never alias: `new MeshComponent(mesh, material)` draws that
  instance. Names are only for the by-name calls (`.Material("name")`, `MaterialManager.Get/TryPeek/Flush`, scene
  files), which resolve to the first material registered under the name (until it is released). Scene files save
  materials by name, so give materials you save distinct names.
- Hold the `Material` object (`Materials.New`) rather than a name when users come and go: a name from
  `Materials.Standard(color)` stops resolving once its last user is gone (`Materials.Standard("name", c)` registers it
  again). Your own components: `MaterialManager.Acquire(m)` / `Release(m)` per instance, idempotent in `Unload`.
  Gate: `dotnet run tools/check_materials.cs`.

**three.js material properties that map 1:1** (all opt-in; defaults keep the old behaviour):

```csharp
var ghost = Materials.New("ghost").WithPbr(0, 1)
    .WithColor(new Vector3(0.6f, 0.9f, 1.4f), opacity: 0.5f)   // color + opacity as linear FLOATS (may exceed 1)
    .WithBlend(BlendMode.Alpha)
    .WithSide(MaterialSide.Double)                              // material.side: Front | Back | Double
    .WithReceiveShadows(false);                                 // receiveShadow = false (per material)
ghost.DepthWrite = true;                                        // three's default for transparent materials
ghost.ForceSinglePass = false;                                  // material.forceSinglePass (default false)
ghost.ShadowSide = MaterialSide.Double;                         // material.shadowSide (null = three's rule)
ghost.AlphaMap = maskTex;                                       // material.alphaMap (GREEN channel × alpha)
var h = w.Add(Primitives.Sphere().Mesh, ghost);
h.Object.GetComponent<MeshComponent>()!.CastShadows = false;    // mesh.castShadow / receiveShadow (per object)
```

| three.js | BdvEngine |
|---|---|
| `color` (+ `opacity`) above 1, glows, additive decals | `m.ColorLinear = new Vector4(r, g, b, a)` / `WithColor(Vector3, opacity)` — linear, unclamped, unquantised. Assigning the byte `Color` drops it. Set `Blend` yourself for a < 1. |
| `side = FrontSide / BackSide / DoubleSide` | `m.Side = MaterialSide.Front / Back / Double`. Back culls front faces and lights with the flipped normal. |
| transparent `DoubleSide` (two passes: back faces, then front) | automatic with `Side = Double` (`ForceSinglePass = true` to opt out). `DoubleSided = true` stays the old single pass. |
| `shadowSide` | `m.ShadowSide` (null = Front casts back faces, Back casts front faces, Double both; `ShadowDoubleSided` = Double) |
| `mesh.receiveShadow` / `mesh.castShadow` | `m.ReceiveShadows` / `m.CastShadows` per material, `MeshComponent`/`SkinnedMeshComponent` `.ReceiveShadows` / `.CastShadows` (bool?, null = material's) per object. A per-object receive override draws that object un-instanced. |
| `alphaMap` | `m.AlphaMap` (green channel, before `AlphaCutoff`; the shadow pass cuts by the base map only) |
| `depthWrite: true` on a transparent material | `m.DepthWrite = true` (honoured in every pass). The engine default for transparent materials is `false` (= three's GLTFLoader for BLEND). |
| `blending = SubtractiveBlending / MultiplyBlending / CustomBlending` (+ `blendSrc/Dst/Equation[Alpha]`) | `m.CustomBlend = new BlendState(BlendFactor.Zero, BlendFactor.OneMinusSrcColor, BlendFactor.Zero, BlendFactor.One)` on an Alpha/Additive material (equations: `BlendEquation.Add/Subtract/ReverseSubtract/Min/Max`) |
| `polygonOffset` + `polygonOffsetFactor/Units` | `m.PolygonOffset = new Vector2(factor, units)` (decals on coplanar faces) |
| `colorWrite = false` | `m.ColorWrite = false` (depth-only occluder) |
| `depthFunc` | `m.DepthFunc = DepthCompare.Always / Greater / …` (default `LessEqual`) |
| opaque `renderOrder` | `w.Environment.Transparency.SortOpaque = true`: opaque materials with `RenderOrder` < 0 draw before every other opaque surface, > 0 after |

- **ORM map** is glTF's packing: R = ambient occlusion, G = roughness, B = metalness (multiplied by
  the material's factors).
- **Normal maps need no tangents** — the tangent frame comes from screen-space derivatives, so
  any mesh with UVs works, procedural or imported. Convention is glTF/OpenGL: **green points up
  the image** (`sketches/normalmap_convention_test.cs` guards it); for DirectX-style maps, flip G
  or set `NormalScale` negative on Y via `NormalMapGenerator(..., invertG: true)`.
- **Emissive** is linear and unclamped: `intensity` above 1 is what makes bloom pick it up.

### Textures from pixels

```csharp
var tex = Texture.Create("rock_albedo", w, h, rgbaBytes, TextureOptions.Color);   // sRGB, repeat, mipmaps, aniso 8
var nrm = Texture.Create("rock_normal", w, h, rgbaBytes, TextureOptions.Data);    // linear — normal/ORM/masks
var px  = Texture.Create("sprite", w, h, rgbaBytes, TextureOptions.Pixel);        // nearest, no mipmaps
// Custom: new TextureOptions { Srgb, Wrap = TextureWrap.Repeat|Clamp|Mirror, Smooth, Mipmaps, Anisotropy }
```

**Colour textures must be sRGB, data textures must not** — getting this wrong is the classic
washed-out (or crushed) look. `TextureOptions.Color` vs `.Data` encodes exactly that choice.

**Updating, data textures, arrays** (three.js `needsUpdate`, `DataTexture`, `DataArrayTexture`) — none of these
recreate the GL texture, so every material holding it keeps working; no raw `Gfx.Gl` needed:

```csharp
tex.Update(rgba);                                   // repainted every texel: texture.needsUpdate = true
tex.Update(x, y, w, h, regionRgba);                 // tightly packed sub-rectangle (row 0 = top)
tex.UpdateFrom(x, y, w, h, fullImage, imageWidth);  // dirty rect read straight out of a full-size CPU image
// mipmaps rebuild automatically when the texture has them (regenerateMipmaps: false + tex.GenerateMipmaps() to batch)

var heights = Texture.CreateData("heights", 256, 256, floats, TextureFormat.R);              // R32F, nearest, clamp
var flow    = Texture.CreateData("flow", 64, 64, floats, TextureFormat.RG, halfFloat: true);  // RG16F
var mask    = Texture.CreateData("mask", 64, 64, bytes, TextureFormat.R);                     // R8
heights.Update(0, row, 256, 1, newRow);             // float sub-update
var layers = Texture.CreateArray("splat", 512, 512, 4, TextureOptions.Color);                 // sampler2DArray
layers.SetLayer(2, rgba);                           // GLSL: texture(u_layers, vec3(uv, 2.0))
m.Set("u_heights", heights).Set("u_layers", layers);  // bind to a hook / custom shader like any texture
new TextureOptions { MaxLevel = 5, MinLod = 0, MaxLod = 4, LodBias = -0.5f };   // mip clamp (atlas cells), LOD bias
new TextureOptions { Wrap = TextureWrap.Repeat, WrapT = TextureWrap.Clamp,        // three's wrapS ≠ wrapT
                     MinFilter = TextureFilter.NearestMipmapLinear, MagFilter = TextureFilter.Nearest };   // min/mag filters
tex.ApplySampling(options);                         // change wrap / filters later without re-uploading
// baked PNGs: decode a whole set on worker threads (one Task / one TS Promise), then upload with full options
RgbaImage?[] imgs = await RgbaImage.LoadAllAsync(paths);   // null for a missing file; RgbaImage.LoadAsync(path) for one
Texture t = imgs[0]!.ToTexture("wood", TextureOptions.Color);
```

| three.js | BdvEngine |
|---|---|
| `new DataTexture(data, w, h, RedFormat \| RGFormat \| RGBAFormat, FloatType \| HalfFloatType)` | `Texture.CreateData(name, w, h, float[], TextureFormat.R/RG/RGB/RGBA, halfFloat)` (defaults = three's: nearest, clamp, no mips) |
| `DataTexture` with `UnsignedByteType` | `Texture.CreateData(name, w, h, byte[], format)` |
| `texture.needsUpdate = true` after editing `image.data` | `tex.Update(data)` / `tex.Update(x, y, w, h, region)` |
| `renderer.copyTextureToTexture` / partial upload | `tex.UpdateFrom(x, y, w, h, image, imageWidth)` |
| `DataArrayTexture` + `sampler2DArray` | `Texture.CreateArray(name, w, h, layers)` + `SetLayer` / `UpdateLayer` |
| `texture.flipY` | engine textures put row 0 at v = 0 (the TOP, like glTF); a three `DataTexture` row 0 is the bottom — flip rows when porting data |

`tex.GlHandle`, `Format`, `Type`, `Layers`, `IsArray` are exposed for interop.

### Vertex colours

Append RGBA after the UVs (12 floats per vertex: pos3 normal3 uv2 color4) and pass `colors: true`:
```csharp
var mesh = new Mesh(verts, indices, colors: true);   // multiplies the material colour, every shader family
```
Use it for baked AO, per-vertex tint and colour-by-height terrain. Meshes without colours read white.

### Lights — 32 per frame, physical falloff, spots

```csharp
// three.js PointLight(color, intensity, distance, decay = 2):
w.AddPointLight(pos, new Color(255, 150, 70), intensity: 14f, range: 9f, LightFalloff.Physical);
// three.js SpotLight — position, target, cone angle (degrees, half-angle) and penumbra (0..1):
w.AddSpotLight(new Vector3(3, 4, 2), target: Vector3.Zero, new Color(160, 190, 255), intensity: 40f,
               range: 12f, angleDeg: 35f, penumbra: 0.4f);
```

- **Up to 32 lights** reach the shader each frame. When a scene has more, the renderer keeps the
  ones nearest the camera relative to their `range` (directional lights always win), so a dungeon
  with 200 torches just works. `priority` subtracts from that score: `priority: 10` effectively pins
  a light, e.g. the player's own torch.
- **`LightFalloff.Physical`** = inverse-square with a smooth cutoff at `range` (three.js `decay: 2`;
  intensities port 1:1). The default `Smooth` keeps the old windowed falloff for existing scenes.
- Flicker a torch by keeping the handle:
  `h.Object.GetComponent<LightComponent>()!.Intensity = 14f * flicker;`.

### Ambient and reflections

```csharp
var env = w.Environment;
env.Ambient       = new Vector3(0.05f, 0.055f, 0.075f);   // sky-facing ambient
env.AmbientGround = new Vector3(0.012f, 0.01f, 0.008f);   // HemisphereLight: ground-facing ambient
env.Reflections.Intensity = 0.6f;                          // fake environment reflection (default 0 = off)
env.Reflections.Sky    = new Vector3(0.5f, 0.45f, 0.4f);
env.Reflections.Ground = new Vector3(0.06f, 0.05f, 0.04f);
```

Reflections stand in for an environment map. Glossy and metal surfaces reflect a studio-style
gradient: ground, a bright horizon band and an overhead softbox, all blurred by roughness. **Turn it
on whenever the scene has metal**; without it, PBR metals only show light highlights and read as
dark (true in three.js without an `envMap` too).

### Shader materials (three.js `ShaderMaterial`)

Write only the idea. The engine supplies `#version`, attributes, matrices, varyings, time, camera,
fog, the scene's lights and HDR-correct output.

```csharp
var flame = Materials.Shader("flame", vertex: @"
    void main() {
        standardVertex();                                         // fills every varying
        vec3 center = (u_model * vec4(0.0, 0.0, 0.0, 1.0)).xyz;
        emitWorld(billboard(center, (a_uv - vec2(0.5, 0.0)) * vec2(0.28, 0.5)));   // camera-facing quad
    }", fragment: @"
    uniform vec3 u_tint;
    void main() {
        float n = fbm(vec2(v_uv.x * 4.0, v_uv.y * 3.0 - u_time * 3.0));
        float a = smoothstep(0.3, 0.8, n) * (1.0 - v_uv.y);
        fragColor = finalColor(u_tint * 4.0 * a, a);              // fog + HDR/display encoding
    }", blend: BlendMode.Additive, doubleSided: true)
    .Set("u_tint", new Vector3(1f, 0.42f, 0.1f));
w.Add(Primitives.Plane(1).Mesh, flame).At(0, 1.2f, 0);
```

- **Vertex stage** (optional): attributes `a_pos a_normal a_uv a_color`; uniforms `u_model u_view
  u_proj u_cameraRight u_cameraUp u_time`; helpers `standardVertex()`, `billboard(center, corner)`,
  `emitWorld(worldPos)`.
- **Fragment stage:** varyings `v_uv v_normal v_worldPos v_color v_viewDepth`; uniforms `u_time
  u_cameraPos u_resolution u_color u_diffuse`; helpers `hash hash3 noise noise3d fbm`,
  `lightAt(i, pos, out L)` with `u_lightCount`, `attenuation(dist, range, decay)` and
  `finalColor(color, alpha)`. Write to `fragColor`.
- `.Set(name, float|int|Vector2|Vector3|Vector4|Texture)` sets your own uniforms, and works per
  frame for animation (stored unboxed: no allocation). `GlslMeshShader.Time` is the `u_time` clock on
  the C# side; `GlslMeshShader.TimeOverride = t` pins it (deterministic captures and gates).
- **GLSL name traps:** `noise1`–`noise4` and `output` are reserved in GLSL 4.1, which is why the
  helpers are called `noise3d` and `finalColor`.

**Every lane works** — the engine compiles a variant of your GLSL on first use:

- **Instanced.** Opaque/cutout materials shared by 4+ objects on one mesh collapse into one draw, like
  built-in materials (40 copies: 80 → 2 calls). In the instanced variant `u_model` / `u_normalMatrix`
  are the per-instance matrices, so vertex code that reads them needs no change; `#ifdef INSTANCED`
  if it must know. (This supersedes "materials with a `CustomShader`" in *Culling and instancing*: only
  `MeshShader` subclasses without an `InstancedVariant` still draw one call per object.)
- **Skinned.** Put a `Materials.Shader` material on a `SkinnedMeshComponent` and it is used:
  `standardVertex()` applies the joint palette (`a_joints`/`a_weights` are supplied). Hand-written
  transforms use `skinMatrix()` under `#ifdef SKINNED`:
  ```glsl
  void main() {
      standardVertex();                                  // every varying (skinned in the skinned variant)
      vec4 p = vec4(a_pos + a_normal * 0.02, 1.0);       // e.g. an inflated shell
  #ifdef SKINNED
      p = skinMatrix() * p;
  #endif
      emitWorld((u_model * p).xyz);
  }
  ```
- **Shadows.** A material WITH a vertex stage casts through it (displaced or billboarded geometry casts
  its real shape; `#ifdef SHADOW_PASS` there, where `u_proj` is the sun's view-projection and `u_view`
  identity). Without one, the plain depth pass is exact and used. Opt out per material:
  `m.ShadowUsesShader = false` (or `.WithShaderShadows(false)`).
- Your own `MeshShader` subclass can join in by overriding `InstancedVariant` / `SkinnedVariant`
  (return an `InstancedMeshShader` / `SkinnedMeshShader`); without them it keeps one draw per object
  and the built-in skinned shader, as before.

### Surface hooks (three.js `onBeforeCompile`)

When you want the engine's lighting and only need to change *values* — sway vertices, tint, add a
rim, cut fragments — don't write a whole shader: hook the standard surface. A hooked material keeps
its `Shading` model (Unlit / Lit / PBR) and everything the built-in shader does: toon bands, sun
shadows, fog, hemisphere + ambient cube, env reflections, HDR output, pixel-art outlines.

```csharp
var lava = Materials.New("lava", new Color(60, 20, 10)).WithPbr(0, 0.9f)
    .WithSurfaceHook(new SurfaceHook("lava") {
        Uniforms = "uniform float u_heat;",                          // both stages: uniforms, consts, pure helpers
        Vertex   = "pos.y += sin(u_time + pos.x) * 0.1;",              // object space, before skin/model/instance
        Fragment = "emissive += albedo * u_heat * v_color.r;",         // surface inputs before lighting; may discard
        Final    = "color = mix(color, vec3(1.0, 0.0, 0.0), 0.1);",    // lit HDR colour before fog / output
    })
    .Set("u_heat", 1.5f);
w.Add(Primitives.Sphere(24, 16).Mesh, lava);    // static, instanced (4+ copies) and SkinnedMeshComponent alike
```

- **Uniform names:** a hook may redeclare a uniform the engine shader already has with the *same type* (e.g.
  `uniform float u_time;`). The engine drops the duplicate declaration, so engine features that add uniforms
  later can't break your hook. A *different* type is still a compile error. Prefix your own uniforms
  (`u_vilAlphaMap`, not `u_alphaMap`) so they never shadow an engine feature.

| hook point | runs | read-write | also readable |
|---|---|---|---|
| `Vertex` | object space, bind pose, before skinning / model / instance matrix | `vec3 pos`, `vec3 normal`, `vec2 uv`, `vec4 vcolor`, your `Varyings` | `a_pos a_normal a_uv a_color`, `u_model` (per instance when instanced), `u_time`, `u_cameraPos` |
| `WorldVertex` | after the transform | `vec4 world` (w = 1), `vec3 worldNormal` | as above |
| `Fragment` | after every map is sampled, before lighting | `albedo`, `alpha`, `emissive`, `N` (world, normal-mapped, facing the viewer), `rough`, `metal`, `ao`; `discard` | `V` (to camera), `uv` (transformed), `base` (tex × colour × vertex colour), `v_worldPos` (= `v_fragPos`), `v_objPos` (object-space bind-pose position), `v_normal v_uv v_color`, `u_time u_cameraPos u_view`, `u_emissive` and every material uniform, `gl_FrontFacing` |
| `Final` | after lighting, before fog / encoding | `color` (linear HDR, emissive included), `alpha` | PBR: `Lo` (direct light); Lit: `lit` (ambient + diffuse irradiance), `specAcc`; everything `Fragment` sees |

- **Declarations:** `Uniforms` (both stages), `Varyings` (`"float v_glow; vec3 v_seed;"` — written in
  `Vertex`, read in `Fragment`), `VertexHelpers` (vertex-only functions; may read `u_model`),
  `FragmentHelpers` (fragment-only; may call the engine's `lightAt`, `attenuation`, `ambientAt`,
  `sunVisibility`, `toonNL`, `applyFog` — Lit/PBR only). The material's `AlphaCutoff` (cutout) is
  applied to `alpha` after `Fragment`.
- **Uniforms:** `m.Set(...)` reaches every variant and the shadow pass. `hook.Set(name, value)` is a
  value shared by every material carrying that hook object (three's shared uniform objects: one wind
  clock for 50 materials); a material's own `Set` wins. **Set every uniform a hook declares on every
  material that uses it** (or once on the hook): programs are shared, and GL keeps the last value.
- **Shadows:** the shadow pass runs `Vertex`/`WorldVertex`, and `Fragment` when it can cut (it contains
  `discard`, or `alpha` on a cutout material) — swaying foliage casts a swaying shadow, a cut-away wall
  a cut shadow. `m.ShadowUsesShader = false` casts the plain mesh (three.js without a
  `customDepthMaterial`). In that pass `u_view` is identity.
- **Programs** are cached by `Key` + source: equal hooks share one program per (shading, static /
  instanced / skinned), which is also what lets hooked materials instance by (mesh, material).
  Assigning any source property recompiles on next use. A material with a `CustomShader` ignores its hook.
- **Chaining:** `SurfaceHook.Compose("a+b", a, b)` runs both, in order, each in its own scope (three's
  onBeforeCompile calling the previous one).
- **Cost:** hookless materials use exactly the programs they always did — `tools/check_shaderhooks.cs`
  diffs a hookless scene against frames captured before hooks existed (0 px differ).
- Compile errors name the hook and print the generated lines around the error.

Recipes (all real, from the Nova Roma port):
```csharp
// emissive × vertex colour (gradient glows in one draw)
new SurfaceHook("glowvc") { Fragment = "emissive *= v_color.rgb;" };
// fresnel rim / highlight
new SurfaceHook("rim") { Uniforms = "uniform vec3 u_rim;",
    Fragment = "float f = 1.0 - abs(dot(N, V)); emissive += u_rim * f * f;" };
// wall cut-away around a focus point (cuts depth → outlines follow; keep the shadow whole)
new SurfaceHook("cutaway") { Uniforms = "uniform vec3 u_focus;",
    Fragment = "if (v_worldPos.y > 0.55 && distance(v_worldPos.xz, u_focus.xz) < 6.0) discard;\n" +
               "if (!gl_FrontFacing) albedo = vec3(0.1);" };   // + m.ShadowUsesShader = false
// world-space UVs (roads, terrain decals)
new SurfaceHook("worlduv") { Uniforms = "uniform float u_period;",
    Vertex = "uv = (u_model * vec4(a_pos, 1.0)).xz / u_period;" };
// wind sway with a shared clock
var wind = new SurfaceHook("wind") { Uniforms = "uniform float u_windT;",
    Vertex = "float h = max(pos.y, 0.0); pos.x += sin(u_windT * 1.6 + u_model[3].x) * 0.05 * h * h;" };
wind.Set("u_windT", t);   // once per frame, every material with this hook
```

**Texture budget (frame variants).** A surface program declares only the frame textures its frame uses — sun shadow (none /
box / cascades), shadowed spots (one array), point-shadow cubes, the IBL probe — compiled per configuration a scene renders
with (`SurfaceFrame`; docs/native/materials.md §11). GL 4.1 allows 16 fragment samplers: the worst frame takes 3 (6 for a
transmissive physical material: + probe, BRDF table, scene colour), a material the rest (5 base maps + physical maps +
custom textures). WebGPU allows 128 textures (the frame's share two samplers). A program over the limit never crashes: one
`[gl] texture budget: …` / `[webgpu] texture budget: …` line names it, its count, the material's and the frame's samplers,
and its draws are skipped. Custom material textures take units 5–8, then 24–29 (30 is the volumetric fog's, `[wyrdmark-post]`). `BDV_SAMPLER_REPORT=1` prints every
program's sampler count; every `--shot` prints `[shaders] … surface programs=N over_budget=N keys=…`. Gate: `check_samplers`.

### First-person overlay (viewmodel layer)

```csharp
// Camera space: x right, y up, looking down -Z. Drawn after the world with its own depth and FOV,
// so the held weapon never clips into walls. Lit by the scene's lights.
w.AddOverlay(swordMesh, steel).At(0.32f, -0.22f, -0.7f).RotateEuler(0.35f, 0f, -0.45f);
w.Camera.OverlayFov = 65f;   // independent of the world FOV, like most shooters
```

### Snapshot — render to an image or texture

```csharp
// Inventory icon: auto-framed, studio-lit, transparent background.
Texture icon = Snapshot.IconTexture("icon_sword", swordObject, 128, 384);
Snapshot.SavePng("shots/sword.png", Snapshot.Icon(swordObject, 256, 256), 256, 256);
// Any scene through any camera (minimaps, portraits, headless checks):
byte[] rgba = Snapshot.Render(scene, camera, env, 512, 512, transparentBackground: false);
```

Call it from `setup`/`update` (it needs the GL context). Rows start at the top. `Icon` borrows the
object for the shot and puts it back where it was.

**Portraits that match three.js** — pass `SnapshotOptions` (the original overloads keep their legacy output):

```csharp
var opts = new SnapshotOptions { Tonemap = TonemapMode.Neutral, Supersample = 2 };   // Output = Display by default
byte[] rgba = Snapshot.Render(scene, cam, env, 256, 256, opts);   // straight RGBA, like getImageData of a three canvas
_portrait = Snapshot.RenderTexture("portrait", scene, cam, env, 256, 256, opts, reuse: _portrait);   // same size → updated in place
Snapshot.IconTexture("icon_sword", sword, 128, 384, options: opts);
```

| `SnapshotOptions` | meaning (three.js) |
|---|---|
| `Output = Display` (default) | `WebGLRenderer` drawing to a canvas: every material — Unlit, Lit, PBR, hooked, `Materials.Shader` — tonemaps (`Tonemap` × `Exposure`) and sRGB-encodes in its own shader, so translucent surfaces blend in display space. `Tonemap` null = `env.PostFx.Tonemap` if post-fx is on, else none (three's default). `SrgbOutput = false` → `env.PostFx.Gamma`. |
| `Output = PostFx` | the environment's post stack (bloom, grade, tonemap, output) into a transparent target, alpha kept — `EffectComposer` + `OutputPass` (premultiplied colour tonemapped as-is, like three). |
| `Output = Legacy` | the old path: PBR Reinhard + gamma 2.2 in-shader, Lit/Unlit unencoded. |
| `ThreeAlpha = true` (default) | `blendFuncSeparate(SRC_ALPHA, ONE_MINUS_SRC_ALPHA, ONE, ONE_MINUS_SRC_ALPHA)`: a 50 % pane over nothing has alpha 0.5 (legacy: 0.25 = a²); opaque surfaces alpha 1; clear (0, 0, 0, 0); premultiplied-correct box downsample (straight = ΣC / ΣA). |
| `Premultiplied = true` | return premultiplied RGBA (what the WebGL canvas holds) instead of straight |
| `TransparentBackground`, `Supersample` | as before; an opaque background is the sky colour converted to the output space (three: `scene.background`) |

Measured against a three.js portrait renderer (alpha canvas, Neutral + sRGB, rendered at 2× and `drawImage`'d down):
**mean |Δ| 0.05, max 9** (legacy path: mean 13.4, max 176). No more rendering twice over black and white, no
Neutral tonemap faked in surface hooks. (Particles, billboards and custom `MeshShader` subclasses don't take part in
the in-shader output. The first snapshot of a run creates its private renderer and compiles shaders, ~0.5–1 s.)

### Render textures and full-screen passes (offscreen 2D effects, from C# or TypeScript)

`RenderTexture` (an offscreen colour target with an engine `Texture` over it) + `FullscreenPass` (a GLSL fragment over one
screen-covering triangle) = three.js's `WebGLRenderTarget` + `ShaderPass` / `FullScreenQuad`, without three: feedback
buffers (ping-pong), blur / bloom pyramids, CRT and other screen effects, drawn into textures (sample them in the next
pass, map them on a material, show them in a `Gui.Image`) or straight into the window from the HUD pass. Both backends
(WebGPU, `--gl`) give the same pixels; plain engine API, so TS scripts use it too (`import { RenderTexture, FullscreenPass } from 'bdv'`).

```csharp
var glow = new RenderTexture("glow", 683, 384);                       // Rgba16f (values > 1 kept), linear, clamped, cleared
var blur = new FullscreenPass("blur", @"
    uniform sampler2D tSrc; uniform vec2 uDir; uniform vec2 u_resolution; in vec2 v_uv; out vec4 fragColor;
    void main() { vec2 t = uDir / u_resolution; fragColor = (texture(tSrc, v_uv - t) + texture(tSrc, v_uv) + texture(tSrc, v_uv + t)) / 3.0; }");
// Process / update: render now
FullscreenPass.BeginChain();                                          // optional: save/restore GL state once for the run
blur.SetTexture("tSrc", canvasTexture).Set("uDir", 1, 0).Draw(glow);
FullscreenPass.EndChain();
// OnHud / hud: straight into the frame (after what the HUD queued so far, before what follows)
final.SetTexture("tSrc", glow).Set("uTime", t).DrawToScreen();        // whole window;  DrawToScreen(x, y, w, h) = a HUD rect
```

| API | |
|---|---|
| `new RenderTexture(name, w, h, format = Rgba16f, smooth = true)` | `Rgba8` / `Rgba16f` / `Rgba32f`; `.Texture` (same object across `Resize`), `Smooth` (linear / nearest), `Repeat`, `Resize`, `Clear(r,g,b,a)`, `ReadPixels()` (floats), `SavePng(path, srgbEncode)` |
| `new FullscreenPass(name, fragment, vertex?)` | GLSL 410 (`#version` added): `in vec2 v_uv`, `out vec4 fragColor`; built-ins `u_resolution` (drawn area, px) and `u_offset` (its origin in the target, y up) |
| `Set(name, x[, y[, z[, w]]])`, `Set(name, Vector2/3/4)`, `SetInt` | kept on the pass; only changed values are uploaded; undeclared names are ignored |
| `SetTexture(name, Texture \| RenderTexture)` | units in call order; sampled with the texture's own filter / wrap |
| `Draw(rt)` | the whole target, now; an opaque pass starts from a clear (load-op clear on WebGPU: no read of the old texels) |
| `DrawToScreen()`, `DrawToScreen(x, y, w, h)` | from the HUD pass: flushes the queued sprites / UI / `Draw` shapes first, then draws into the frame's framebuffer (window, offscreen capture target or editor viewport) |
| `Blend` | `PassBlend.None` (replace, default), `Alpha` (premultiplied over), `Add` |
| `FullscreenPass.BeginChain()` / `EndChain()` | a run of passes saves / restores the framebuffer, viewport and depth / cull / scissor / blend state once (they nest) |
| `new GpuTimer()` `.Begin()` / `.End()` / `.Ms` | GPU time of a stretch of rendering (GL timer queries; render-pass timestamps on WebGPU), read a few frames later; `MinMs` (least-disturbed sample), `BusyMs` (WebGPU: the passes' own durations without the gaps between them); `GpuTimer.FrameTiming` / `FrameMs` = the whole frame's GPU time on WebGPU. Apple GPUs clock down under light load and share time with other processes: compare `MinMs`, or measure under load |

To show a render texture in an HTML UI, make it the drawing buffer of a GPU canvas (`canvas.getGpuContext().target`, or
`setTexture(rt)`: *HTML DOM → GPU canvas*): no readback. `rt.ContentVersion` counts the changes made through this API
(`Draw`, `Clear`, `Resize`); `rt.MarkChanged()` after draws into `rt.Fbo` by other means.

[dom-gpu] **Passes into one target batch like GL's.** On WebGPU a render pass stays open across framebuffer binds (the save /
restore around every `Draw`) and a whole-target colour clear after draws becomes a clear inside the pass, as GL drivers and
ANGLE do: N back-to-back passes into ONE target are one render pass (a tile GPU then shades only the last opaque draw), passes
into different targets are a pass each as before. Measured (M4, `sketches/gpu_pass_latency.cs`, 960×540, 22 simplex-noise
octaves, R passes then a 1-pixel blocking readback, wall / R): 12 passes into one target 1.00–1.24 → 0.16–0.22 ms per pass (GL
0.17, Chrome 0.10); the GPU's own span for those 12 (Metal command buffers) 14.9 → 4.2 ms, 30 → 5 command buffers; into 48
different targets 0.93 ms (GL 0.95, Chrome 0.91 — the true cost of the pass, the same everywhere); a 1-pixel blocking
`ReadPixels` 1.45 → 0.53–0.64 ms (GL 0.58, Chrome 0.40: wgpu's blocking Metal wait sleeps in 1 ms steps; the readback now polls).
MOTHLIGHT's fx bench (its harness, 12 renders + readback): fx layer 0.97 → 0.39 ms per render (GL 0.38). `BDV_WEBGPU_PASSMERGE=0` = a pass per bind (A/B); counters `Gfx.Rhi.MergedClears` / `ResumedPasses`. The "~0.8 ms
extra per stand-alone pass on WebGPU" seen by benches that render one target R times was this merge, not a per-pass submit
(passes were always one submission per frame).

Conventions: row 0 of a render texture is v = 0, like every engine texture — a pass sampling `tSrc` at `v_uv` keeps the
source's orientation, so canvas / image textures (row 0 = top) stay upright through any chain. The window is not sRGB:
a pass drawing to the screen encodes linear colour itself (`pow(c, 1/2.4)`…). Values written to the window are exact
(an 8-bit texture blitted 1:1 with nearest sampling reproduces its bytes). Gate: `dotnet run tools/check_rendertexture.cs`
(both backends: values > 1, exact round trips, ping-pong, a downsample chain, > 16 uniforms, HUD order, blending, GL ==
WebGPU pixel for pixel). Used by LATTICE-12's CRT (`src/Examples/Lattice12/scripts/gfx/crt`).

[perf-gpu] Profiling a chain: with `BDV_GPU_PASSES=1` every `Draw` is its own row `pass: <name> <w>x<h>` in the bench's
`gpuPasses` / `[gpu-timeline]` (and other render passes are named by target and size, `fbo13 2048x2048`, `default 3200x1800`),
so an update-time chain no longer hides under "frame start". Costs to know (M4, WebGPU): a tiny pass (a 29×16 bloom level)
still costs 0.05–0.35 ms of GPU timeline — wgpu gives every pass its own Metal command buffer and a dependent pass waits for
the previous one to drain — so skip passes whose result is not used (MOTHLIGHT's smoke rig: no bloom → no bright pass and no
10-level chain, render 1.13 → 0.45 ms). A pass drawn R times back to back into ONE target merges into one render pass (see
above), so benchmark a shader by alternating two targets, or it times one render in R.

### glTF fidelity

`w.Load("x.glb")` / `GlbLoader` imports what three.js's `GLTFExporter` writes:

- base colour, normal (with scale), metallic-roughness and occlusion maps (as ORM);
- emissive (with `KHR_materials_emissive_strength`) and `KHR_texture_transform` (UV repeat/offset);
- alpha modes `OPAQUE`/`MASK`/`BLEND`, double-sided, vertex colours (`COLOR_0`);
- correct sRGB-vs-linear handling per map.

Exporting a three.js project's models to `.glb` and loading them here keeps their look.

[wyrdmark-assets] Also: every custom vertex attribute (`_AMAT` → a `MeshAttribute` a surface hook reads by name; rename with
`GlbOptions.AttributeNames`), any accessor component type / stride / sparse, morph targets + `weights` clips
(`MorphTargets.Weights`), EXT_mesh_gpu_instancing, repeated clip markers. Whole packs of models: `AssetPack`
(docs/native/assets.md).

`BLEND` materials load with depth writes off (three's GLTFLoader does the same). Models exported from three.js
*code* had `depthWrite = true` (three's default for `transparent: true`), which glTF cannot carry: set
`GlbLoader.BlendDepthWrite = true` before loading them, or set `m.DepthWrite = true` on the material yourself.

## Procedural geometry (`Geometry`)

Every model can be built in code, the way three.js does it with `BufferGeometry`. `Geometry` is a
mutable CPU mesh — positions, normals, uvs, optional colours, indices — with three.js-parity
generators, curves, shapes, extrusion, normals tools, AO bakes and UV projection. It converts to a
renderable mesh on `w.Add`.

```csharp
w.Add(Geometry.Box(1, 1, 1).Translate(0, 0.5f, 0)).At(2, 0, 0).Material(mat);   // implicit → MeshSpec
var cup = Geometry.Lathe(profilePoints, 48).ComputeNormals(60);                  // crisp rim, smooth body
var mesh = Geometry.Sphere(0.5f).ToMesh();      // a Mesh; w.Add(mesh) works too
```

**Entry points.** Generators (three.js names, parameters and defaults):

| three.js | BdvEngine |
|---|---|
| `BoxGeometry(w,h,d,ws,hs,ds)` | `Geometry.Box(w, h, d, ws, hs, ds)` |
| `RoundedBoxGeometry` (addon) | `Geometry.RoundedBox(w, h, d, radius, segments)` |
| `PlaneGeometry(w,h,ws,hs)` | `Geometry.Plane(...)` (XY, faces +Z) · `Geometry.Ground(w, d, ...)` (XZ, faces +Y) |
| `CircleGeometry` / `RingGeometry` | `Geometry.Circle(r, seg, θ0, θlen)` / `Geometry.Ring(rIn, rOut, θseg, φseg, ...)` |
| `SphereGeometry(r, ws, hs, φ0, φlen, θ0, θlen)` | `Geometry.Sphere(...)` |
| `Icosahedron/Octahedron/Tetrahedron/DodecahedronGeometry(r, detail)` | same names; `Geometry.Polyhedron(verts, idx, r, detail)` |
| `CylinderGeometry` / `ConeGeometry` / `CapsuleGeometry` | `Geometry.Cylinder(rTop, rBot, h, rs, hs, open, θ0, θlen)` / `Cone(...)` / `Capsule(r, length, capSeg, radialSeg)` |
| `TorusGeometry` / `TorusKnotGeometry` | `Geometry.Torus(r, tube, rs, ts, arc)` / `TorusKnot(r, tube, ts, rs, p, q)` |
| `LatheGeometry(points, seg, φ0, φlen)` | `Geometry.Lathe(points, seg, φ0, φlen)` |
| `ShapeGeometry(shape, curveSegments)` | `Geometry.ShapeFill(shape, curveSegments)` |
| `ExtrudeGeometry(shape, {...})` | `Geometry.Extrude(shape, depth, steps, bevelEnabled, bevelThickness, bevelSize, bevelOffset, bevelSegments, curveSegments, extrudePath, smoothAngle)` |
| `TubeGeometry(path, ts, radius, rs, closed)` | `Geometry.Tube(curve, ts, radius \| u => radius, rs, closed, capped)` |

Unit-sized, engine-oriented, **shared** shortcuts (one GPU buffer per spec, so loops instance):
`Primitives.RoundedBox / Cylinder / Cone / Capsule / Torus (lies flat) / Icosphere`, and
`Primitives.Custom("rock:3", () => MakeRock(3))` for your own geometry.

**Editing** (all chain and return the geometry):

```csharp
g.Translate(x, y, z).RotateX(a).RotateY(a).RotateZ(a).Rotate(quat).Scale(s).Apply(matrix);
g.Center(); g.PlaceOnGround(); g.GetBounds(); g.Clone(); g.Append(other); Geometry.Merge(a, b, c);
g.AddVertex(p, n, uv[, rgba]); g.AddTriangle(a, b, c); g.AddQuad(a, b, c, d);   // hand-built meshes
g.FlipFaces(); g.MakeDoubleSided();                     // inside-out sky dome / two-sided leaf card
```

**Normals.** `ComputeNormals()` is three.js's (area-weighted, per shared index).
`ComputeNormals(creaseDegrees)` welds by POSITION: faces closer than the angle are smoothed, sharper
edges stay hard and vertices split — `ComputeNormals(180)` is fully smooth across UV seams,
`ComputeNormals(30)` keeps a box crisp. `FlatNormals()` for the faceted low-poly look.
`MergeVertices()` dedupes identical vertices; `Weld()` merges by position only (closes seams).

**Displacement / organic shapes.**

```csharp
var n = new Noise(7);
var rock = Geometry.Icosahedron(0.75f, 5)
    .Displace((p, nrm) => 0.22f * n.Fbm(p * 1.7f))     // along the normal, seam-safe, re-smooths
    .Scale(1.25f, 0.8f, 1.05f).PlaceOnGround()
    .BoxUV(0.9f)                                       // world-scale tri-planar UVs
    .BakeAO(samples: 32, ground: true).BakeCavity(0.6f);
// also: g.Warp(p => ...) (bend/twist/taper), g.Jitter(0.02f) (hand-made wobble)
```

**Vertex colours** (multiplied into the material colour by the shaders): `SetColor`, `ColorBy((p, n)
=> rgba)`, `TintBy` (multiplies), `GradientY(bottom, top)`. `BakeAO` ray-casts self-occlusion
(BVH, parallel) with `ground: true` treating the floor as an occluder; `BakeCavity` is an instant
curvature darkening. Both MULTIPLY into existing colours and give co-located vertices the same value.

**UVs.** Generators produce three.js layouts. `BoxUV(repeatsPerMetre)` / `WorldUV(metresPerRepeat)`
(tri-planar per triangle, upright on walls), `PlanarUV(normal, scale)`, `CylindricalUV`, `SphericalUV`
(seams split), `ScaleUV`, `OffsetUV`.

**Gotchas:**

- **three.js defaults, three.js sizes.** `Sphere()` has radius 1 (2 m across), `Plane` stands in XY
  facing +Z (use `Ground` or `.RotateX(-MathF.PI / 2)` for a floor), `Torus` stands in XY. The
  `Primitives.*` shortcuts are the unit-sized, Y-up-friendly ones.
- **V is flipped relative to three.js.** The engine (like glTF) samples image row 0 at v = 0, so
  every generator stores `v = 1 − v_three` — textures appear upright exactly as in three.js. Porting
  hand-written three.js UV code? Flip v too.
- **Counter-clockwise = front**, back faces culled. Every generator is verified outward-facing by
  signed volume and by a rendered normal probe; hand-built triangles must wind CCW seen from outside.
- **`ToMesh()` is cached by content**: the same Mesh comes back until you edit the geometry, so
  `w.Add(geo)` in a loop instances into one draw call. `BuildMesh()` forces a private copy. Indices
  are 16-bit up to 65 535 vertices, 32-bit beyond; colours add 4 floats per vertex.
- Polyhedra are **non-indexed** (three.js parity, 3 vertices per triangle). `Displace`/`ComputeNormals(angle)`
  handle that; call `MergeVertices()` if you want it compact.
- A geometry built in code is not serialised into `.scene.json` (like `HeightmapTerrain`) — keep it in code.

### Curves and shapes

```csharp
var path = new CatmullRomCurve3(points, closed: false);          // centripetal by default
var rope = Geometry.Tube(path, 400, 0.04f, 8, capped: true);
var horn = Geometry.Tube(path, 200, u => 0.3f * (1 - u) + 0.02f, 12);   // tapering radius
path.GetPointAt(0.5f); path.GetTangentAt(0.5f); path.GetSpacedPoints(50); path.ComputeFrenetFrames(100);

var blade = new Shape().MoveTo(-0.02f, 0).LineTo(0.02f, 0).LineTo(0, 1).ClosePath();
var g = Geometry.Extrude(blade, depth: 0.004f, bevelThickness: 0.01f, bevelSize: 0.03f, bevelSegments: 2);
var plate = Geometry.Extrude(Shape.RoundedRect(1, 0.6f, 0.1f).AddHole(Shape.Circle(0.15f)), depth: 0.05f);
```

Curves: `LineCurve3`, `QuadraticBezierCurve3`, `CubicBezierCurve3`, `CatmullRomCurve3`
(`Centripetal | Chordal | CatmullRom` + tension, closed), `FuncCurve3(t => ...)` for anything
analytic (helices), `CurvePath3` to chain. 2D: `Path2D` (named so it never clashes with
`System.IO.Path`) and `Shape` with the canvas pen — `MoveTo / LineTo / QuadraticCurveTo /
BezierCurveTo / Arc / AbsArc / Ellipse / AbsEllipse / SplineThru / ClosePath` — plus `Holes`,
`Shape.Rect / RoundedRect / Circle / Polygon / RegularPolygon / Star`. Triangulation is a port of
mapbox earcut (holes, concave, collinear and duplicate points): `ShapeUtils.TriangulateShape`,
`Earcut.Triangulate`.

- **Lathe profiles run bottom → top** (radius, height) for outward faces; a cup's inner wall coming
  back down faces inward, which is right. Follow with `ComputeNormals(60)` for crisp rims.
- **Extrude bevels grow OUTWARD** by `bevelSize` and add `bevelThickness` before and after the body,
  as in three.js — the solid spans `−bevelThickness .. depth + bevelThickness`. Unlike three.js,
  side walls are smooth-shaded below `smoothAngle` (default 40°; caps always flat); pass 0 for
  three's all-faceted look. `bevelSize` defaults to `bevelThickness − 0.1` like three.js but never
  below half the thickness (three's goes negative on thin bevels).
- **Earcut's triangle count is ≤ points + 2·holes − 2**: it drops collinear points, notably where a
  hole bridge runs along an edge. The covered area is exact.

## Procedural textures

Canvas-style painting, tileable noise, ready-made PBR surfaces — CPU images uploaded as textures.
Everything is **tileable by construction** (integer frequencies, wrap-around drawing), row 0 = top.

```csharp
// Ready-made surfaces: albedo + height→normal + roughness + AO, one call to a material.
string wall  = Patterns.Bricks(512, rows: 8, columns: 4, seed: 2).CreateMaterial("bricks");
string crate = Patterns.Planks(512, planks: 5, maxJoints: 0).CreateMaterial("crate");
w.Add(Geometry.RoundedBox(1, 1, 1, 0.06f, 3)).Material(crate);       // each face gets the full tile
w.Add(Geometry.Box(6, 3, 0.3f).WorldUV(1.5f)).Material(wall);        // one repeat per 1.5 m

// Canvas painter (straight-alpha Vector4 RGBA, antialiased, wraps across edges):
var p = new TexturePainter(256).Clear(Rgba.Hex("#22313f"));
p.FillCircle(128, 128, 60, Rgba.Hex("#e8c070")).Line(0, 0, 256, 256, 6, Rgba.Gray(0.1f));
p.Blend = PaintBlend.Multiply; p.LinearGradient(Gradient.Of(Rgba.Gray(1), Rgba.Gray(0.5f)), new(0, 0), new(0, 256));
p.ToTexture("sign");  p.SavePng("shots/sign.png");

// Noise → maps:
var h = FloatMap.Noise(512, NoiseKind.Fbm, frequency: 4, octaves: 6, seed: 3);   // 0..1, tileable
h.Colorize(new Gradient((0f, Rgba.Hex("#3b3530")), (1f, Rgba.Hex("#a39d92")))).ToTexture("rock");
h.ToNormalMap(depth: 0.03f).ToTexture("rock_n");
TextureMaps.PackOrm(ao, roughness, metalness).ToTexture("rock_orm");
```

- **Patterns**: `Bricks`, `Ashlar` (irregular stone courses), `Planks` (grain, rings, knots, butt
  joints — `maxJoints: 0` for continuous boards), `Cobbles` (Voronoi), `Tiles`, `Ground`
  (two-colour organic mix), `Metal` (brushed, metalness 1). Each returns `SurfaceMaps`: edit
  `Albedo / Height / Roughness / Metalness / Occlusion` freely, then `CreateMaterial(name)`,
  `ToTextures(name)` (`name`, `name_n`, `name_orm`) or `SavePngs(prefix)`.
- **Painter**: `FillRect / FillRoundRect / StrokeRect / FillCircle / FillEllipse / StrokeCircle /
  Line / Polyline / FillPolygon / LinearGradient / RadialGradient / DrawImage / Generate(UV) /
  Composite / Apply / Blur / Levels / Desaturate / AddNoise`, blend modes `Normal, Replace, Add,
  Subtract, Multiply, Screen, Overlay, Darken, Lighten, Erase`, `Opacity`, `TexturePainter.Load(png)`.
- **Noise** (`new Noise(seed)`, every method pure → parallel-safe). Textures: `TileValue /
  TilePerlin / TileFbm / TileRidged / TileTurbulence / TileVoronoi(u, v, frequency)` — u,v in
  [0,1), seamless for any octave count; `TileVoronoi` returns F1, F2, exact border distance `Edge`,
  a per-cell `Id`. Geometry: `Perlin(x,y[,z])`, `Simplex(x,y[,z])`, `Fbm(Vector3)`,
  `Ridged(Vector3)`, `Worley(Vector3)`. `Random01(x, y)` for stable per-cell randomness.
- **Colour space**: painters are sRGB colour by default (`IsColor`); `ToTexture` then uploads with
  `TextureOptions.Color`. Normal, ORM, height and mask maps are created as data and upload linear.
- **Normal maps are OpenGL/glTF convention**: green = UP the image (toward v = 0), like glTF assets.
  `depth` is the relief depth as a fraction of the texture width (0.01–0.05), so a map looks the
  same at any resolution. `invertGreen: true` for DirectX-style.
- **ORM**: R = occlusion, G = roughness, B = metalness. The material's roughness/metallic factors
  multiply the map (glTF), so `CreateMaterial` / `ToMaterial` set them to 1. `bricks.ToMaterial("bricks")`
  returns the `Material` for the object-first API (`w.Add(mesh, mat)`).
- **Re-uploading under the same name updates the same `Texture` in place** — materials pick up the
  new pixels; regenerate freely while tuning.
- `Generate(f, parallel: true)` only for pure functions — `Noise` methods are; a shared `Random` isn't.
- Want it upright on a wall? A texture's top row is v = 0, which the generators map to the top of
  each face.

**Measured** (Apple M4, 10 cores, 512²): in **Release** every pattern generates in **8–37 ms**
cold, fBm noise 6–9 ms, a normal map 2–3 ms, the whole bricks set (albedo + normal + ORM + RGBA8
bytes) ~22 ms, 40 antialiased circles + blur on a painter ~4 ms. The default `dotnet run file.cs` is a **Debug** build,
about 3–5× slower (20–150 ms) — fine for setup, but generate once, not per frame. Geometry:
Release `Extrude` with bevel and hole (3.3k tris) 15 ms, 600-segment tube 2–4 ms, 32-sample
`BakeAO` on a 2k-vertex rock 4–13 ms, `ComputeNormals(180)` on 8k vertices ~25 ms. The demo scene
(goblet, sword, rope, crate, rock, knot, 5 polyhedra, 3 textures) builds in 220–440 ms Debug.

**Not covered**: CSG/booleans on meshes (SDFs do it: docs/native/geometry.md), `EdgesGeometry`/wireframes, text geometry,
`ParametricGeometry` (use `FuncCurve3` + `Tube`, or `AddVertex`), GPU texture generation, and
mipmaps for painted textures beyond what the upload generates. Simplex noise is not tileable — use
the `Tile*` functions for textures.

Demos: `dotnet run sketches/geometry_demo.cs -- --shot shots/geometry_demo.png --size 1600x900`
(`--probe normals|colors` renders view-space normals / vertex colours) and
`dotnet run sketches/proctex_demo.cs -- --shot shots/proctex_demo.png --size 1600x900 --save shots/proctex`.

Gate: `dotnet run tools/check_geometry.cs`

**More in `docs/native/geometry.md`:**

- **SDF sculpting:** `Sdf` primitives, smooth unions and subtractions, noise and transforms, and `SdfMesher.Build` /
  `BuildAsync`, which meshes with block culling, exact per-block pruning, SIMD and threads. MALLEUS's 105k-triangle
  Crouching Shadow builds in about 0.1 s against 5–17 s for the TS kit. `SdfWrap` covers wrap, refine and conform;
  `Geometry.Sweep` is the kit tube.
- **three.js r186 parity:** generator groups and `SplitByGroups`, `MergeVertices` / `ComputeTangents` /
  `WriteInterleaved`, `SurfaceSampler`, `Decal.Project`, `Raycaster` (all hits, instanced and skinned), and the
  `BoundsMath` / `BoundingSphere` / `RayMath` / `FrustumMath` maths.

Gate for the SDF kit: `dotnet run tools/check_sdf.cs`.

---

## Canvas 2D (`Canvas2D`, `CanvasTexture`)

The HTML Canvas 2D API on the CPU, faithful to Chrome's software canvas (Skia) closely enough that painting code from the
TS games ports **verbatim** and produces the same pixels: Netherreign's `paint.ts` grass / dirt / flagstone textures come
out within **mean |Δ| 0.004–0.014, max 4–8** (of 255) of Chrome — Chrome's own GPU and CPU canvases differ more than that
(mean 0.15–1.0, max ~50). Members are spelled exactly like JS (camelCase), so porting is mostly search-and-replace.

```csharp
var canvas = new Canvas2D(512, 512);                 // JS: createElement('canvas') + width/height
var ctx = canvas.getContext("2d");                   // the same object (ctx.canvas == canvas)
ctx.fillStyle = "#5f9a2c"; ctx.fillRect(0, 0, 512, 512);
var g = ctx.createRadialGradient(256, 256, 0, 256, 256, 200);
g.addColorStop(0, "rgba(255,226,122,0.9)"); g.addColorStop(1, "rgba(0,0,0,0)");
ctx.fillStyle = g; ctx.beginPath(); ctx.arc(256, 256, 200, 0, Math.PI * 2); ctx.fill();
ctx.lineCap = "round"; ctx.lineWidth = 2.5; ctx.strokeStyle = "#3f7420"; ctx.globalAlpha = 0.7;
ctx.beginPath(); ctx.moveTo(40, 300); ctx.quadraticCurveTo(60, 270, 70, 240); ctx.stroke();
ctx.globalAlpha = 1;
ctx.font = "bold 24px Georgia"; ctx.textAlign = "center"; ctx.fillStyle = "#222"; ctx.fillText("Grass", 256, 480);

var img = ctx.getImageData(0, 0, 64, 64); img.data[0] = 255; ctx.putImageData(img, 0, 0);   // straight alpha
Texture tex = canvas.ToTexture("grass");             // sRGB, repeat, mipmaps (srgb:false for data maps)
ctx.fillRect(0, 0, 10, 10); canvas.Update();         // re-uploads into the SAME Texture (materials keep it) — only the
                                                     // rows drawn since the last upload (Texture.UpdateFrom)
canvas.SavePng("shots/grass.png");  RgbaImage rgba = canvas.ToRgbaImage();  byte[] px = canvas.GetPixels();
```

**What's there:** `fillStyle`/`strokeStyle` (any CSS colour: hex, `rgb()/rgba()` incl. `/ alpha` syntax, `hsl()`, `hwb()`,
148 names; `CanvasGradient` linear/radial (two-point conical)/conic; `CanvasPattern` repeat/repeat-x/repeat-y/no-repeat +
`setTransform`), `lineWidth/lineCap/lineJoin/miterLimit`, `setLineDash/getLineDash/lineDashOffset`, `globalAlpha`,
`globalCompositeOperation` (all 26 modes incl. hue/saturation/color/luminosity; source-in/out, destination-in/atop and copy
clear outside the shape like Chrome), `shadowBlur/shadowColor/shadowOffsetX/Y`, `filter` (`blur()`, `brightness()`,
`contrast()`, `grayscale()`, `sepia()`, `saturate()`, `hue-rotate()`, `invert()`, `opacity()`, `drop-shadow()`),
`imageSmoothingEnabled/Quality`; paths `beginPath/moveTo/lineTo/quadraticCurveTo/bezierCurveTo/arc/arcTo/ellipse/rect/
roundRect/closePath`, `fill(rule)/stroke()/clip(rule)` (also with a path), `isPointInPath/isPointInStroke`,
`fillRect/strokeRect/clearRect`; `save/restore/translate/rotate/scale/transform/setTransform/resetTransform/getTransform`
(`DOMMatrix`); `font` (CSS shorthand) `textAlign/textBaseline/direction/letterSpacing/wordSpacing/fontKerning`,
`fillText/strokeText/measureText` (`TextMetrics` incl. bounding boxes); `drawImage` (3 overloads; sources `Canvas2D`,
`RgbaImage`, `ImageData`, `CanvasTexture`), `createImageData/getImageData/putImageData` (dirty rects); `reset()`.
Threads: a canvas belongs to one thread at a time, but different canvases may be painted on different threads at
once — text included (`fillText/strokeText/measureText` serialise on `Canvas2D.TextSync`, the process-wide font caches'
lock; gate `tools/check_canvas.cs` section 7). Upload (`ToTexture`) on the main thread.

**JS → C# porting table**

| JS / TS | C# |
|---|---|
| `const c = document.createElement('canvas'); c.width = w; c.height = h` | `var c = new Canvas2D(w, h)` (setting `width`/`height` later clears it, like JS) |
| `c.getContext('2d', { willReadFrequently })` | `c.getContext("2d")` — options ignored, returns `c` |
| `'#4f8a26'`, `` `rgba(${r},${g},${b},${a})` `` | `"#4f8a26"`, `$"rgba({r},{g},{b},{a})"` (doubles print invariant) |
| `ctx.fillStyle = gradient / pattern` | same — `CanvasStyle` converts from string, gradient, pattern |
| `new Path2D()` / `new Path2D('M0 0 h10…')` | `new CanvasPath()` / `new CanvasPath("M0 0 h10…")` (`Path2D` is the three.js curve path) |
| `ctx.setLineDash([4, 2])` | `ctx.setLineDash(4, 2)` (or `new double[] { 4, 2 }`) |
| `ctx.roundRect(x, y, w, h, [r1, r2])` | `ctx.roundRect(x, y, w, h, r1, r2)` |
| `img.data[i] = lo + (hi - lo) * n` (Uint8ClampedArray) | same — the indexer clamps and rounds half-to-even like JS; `img.data.Bytes` is the raw `byte[]` |
| `Math.PI`, `Math.cos`, `Math.floor` | `Math.PI`, `Math.Cos`, `Math.Floor` |
| `Math.round(x)` | `Math.Floor(x + 0.5)` — **not** `Math.Round` (banker's rounding) |
| `x \| 0`, `Math.imul`, `>>> 0` | `(int)x`, unchecked `int` multiply, `(uint)` casts |
| `opts.alpha ?? 1`, object literals | nullable fields / small option classes / named args |
| `new Image(); img.src = 'a.png'` | `RgbaImage.Load("a.png")` or `Canvas2D.Load("a.png")` |
| `canvas.toDataURL()` | `canvas.SavePng(path)` / `canvas.GetPixels()`; `canvas.toDataURL('image/jpeg', q)` shows Chrome's JPEG (exact) |
| `new THREE.CanvasTexture(canvas); t.needsUpdate = true` | `new CanvasTexture(canvas)` (`BdvEngine.Three`, a three `Texture`): on three.js materials `t.needsUpdate = true` is all; for an engine material `t.ToTexture()` once + `t.Update()` after painting. Or plain `canvas.ToTexture(name)` + `canvas.Update()` |
| `t.colorSpace = THREE.SRGBColorSpace; t.wrapS = THREE.RepeatWrapping` | `t.colorSpace = CanvasTexture.SRGBColorSpace; t.wrapS = CanvasTexture.RepeatWrapping` (three.js values) |

In an engine-first file import the class alone — `using CanvasTexture = BdvEngine.Three.CanvasTexture;` — since
`using BdvEngine.Three;` next to `using BdvEngine;` makes `Texture`, `Vector3`, `Path` ambiguous (see *three.js API*).
Uploads after a repaint send only the changed rows: the rasteriser records the rows it writes (shadows, filters and
composite modes that touch the whole canvas, `Invalidate()` and resizes count as everything).

**Fidelity model** (why it matches): premultiplied 8-bit storage, sRGB-space blending; Skia's analytic AA rasteriser
(AAA: ¼-px y snapping, its trapezoid maths, conic→quad and quad/cubic forward differencing, edge clipping); the legacy
32-bit blitters for solid colours (`SkPMSrcOver` rounding), the float pipeline for gradients (unpremultiplied stop
interpolation + Skia's 8×8 ordered dither); `SkStroke` outlines (quad-approximated offsets, joins, caps), dashes via
`SkContourMeasure`, AA hairlines for widths ≤ 1 px (alpha × width); `fillRect`/`strokeRect` via antifillrect /
AntiFrameRect; drawImage (smoothing "low") and repeat patterns through the legacy bitmap sampler (4-bit bilinear weights),
non-repeating patterns padded with a transparent pixel and sampled in float like Blink's ImagePattern; Blink's float
SkCanvas matrix next to its double state transform; `getImageData` unpremultiplies with round-half-even. Shadows/blur
use Skia's 3-box Gaussian (σ = shadowBlur/2).

**Text:** glyph outlines (TTF/OTF/TTC via the engine's font lookup, exact CSS family names — `"Helvetica"` is not
`"Helvetica Neue"`), generic families map to Chrome-on-macOS defaults (`sans-serif` → Helvetica, `serif` → Times,
`monospace` → Courier; edit `Canvas2D.GenericFamilies`), `kern`-table + GPOS kerning, ¼-px glyph positioning;
`measureText` widths and bounding boxes match Chrome exactly. Chrome renders glyphs with CoreText (font smoothing thickens
stems ≈0.5 % of the size per side): emulated by `Canvas2D.TextDilation` (set 0 for exact outlines / non-Mac Chrome).
Atlas fonts (`Fonts.LoadAtlas`) draw from their bitmaps / distance fields.

**Threads & speed:** a canvas is single-threaded; different canvases can be painted on different threads. Large
`putImageData`/`getImageData`/blurs parallelise; so do the rows of any large anti-aliased shape (≥ 64k px: a rotated
`drawImage`, a big path) and large gradient / image rects, and source-over / lighter pixels blend as 4-lane vectors — the
same bytes as the scalar serial code (`tools/check_canvas_fast.cs`). Colour / style strings go through lock-free caches; a
plain `drawImage` allocates nothing. The raster's loops (scan converters, AAA, blitters, shaders) and the GPU recorder are
`AggressiveOptimization`: fully optimised on first use, never left at tier 0 while a game keeps JIT-compiling new code. Release, Apple M4 under load: 5000 `paint.ts` brush strokes on 512² in
**~55–100 ms**, the full grass texture (incl. per-pixel noise) ~150–350 ms. The first paint in a process also pays
~0.1–0.4 s of one-time JIT warm-up (later canvases don't).

**GPU raster (Chrome's accelerated canvas)** [perf-canvas]: a canvas the DOM shows (`HTMLCanvasElement`) that is at least
`Canvas2D.GpuMinArea` (256²) and redrawn in 3+ DOM frames in a row moves to the GPU by itself (`canvas.Accelerated`: null =
that rule, true = whenever the DOM shows it, false = never; `willReadFrequently: true` keeps it on the CPU; env
`BDV_CANVAS_GPURASTER=0` = all CPU, `BDV_CANVAS_GPU_LOG=1` = switches + per-120-frame counters). Its drawing calls are then
recorded as instanced quads and rendered into an RGBA8 render texture the DOM samples in paint order — no CPU raster, no
upload: `drawImage` (Canvas2D / image / CanvasTexture sources uploaded once per change, low-quality bilinear or
nearest, AA edges for transformed draws), `fillRect` / `clearRect` with colours and linear / radial / conic gradients (16
stops, evaluated per pixel, undithered like Chrome's GPU canvas), and `fill` / `stroke` / `fillText` / `strokeText` / `strokeRect` with a colour or
gradient (the CPU's exact coverage as an A8 mask, shaded and blended on the GPU); composite modes source-over, lighter,
destination-out / -over, source-atop, xor, and all the mixing modes (multiply, screen, overlay, darken … luminosity:
blended in the shader over a copy of the canvas, so each such draw is a batch of its own; `BDV_CANVAS_GPUBLEND=0` = these on
the CPU); no clip or a whole-pixel rectangle clip; shadows of colour fills / strokes /
text with source-over (the shadow mask blurred on the CPU with the shadow kernel, as Chrome's GPU canvas does for blurred
masks). Everything else (image or gradient shadows, shadows cut by the canvas edge, filters,
patterns, medium / high smoothing, anti-aliased clips, source-in / -out, destination-in / -atop, copy, `getImageData`, `putImageData`, `toDataURL`,
`PremultipliedPixels`) runs on the CPU after a blocking readback (the next GPU draw uploads the canvas again); a canvas that
needs that in 3 frames in a row or 24 of 120 goes back to the CPU for good (Chrome's readback heuristic); one the DOM stops painting for
1.5 s goes back until it is shown again. GPU mode is for canvases drawn on the main thread. Cost: MOTHLIGHT's title key art
(2400×1350, ~3,100 draws a frame) — `KeyArt.Frame` 88 ms → < 1 ms of CPU, its flush 0.05–0.1 ms, the 13 MB per-frame upload
gone. Pixels are Chrome's GPU canvas's (float blending, GPU bilinear): `tools/check_canvas_gpu.cs` compares both rasters
with Chrome's accelerated and software canvases on `tools/baselines/canvas_gpu/scenes.json`
(`mothlight/scripts/port/canvas-gpu-chrome.mjs` makes the Chrome side).

**`DOM.newerBrowserRules`** (off by default, set it before the first style): lay pages out by today's Chrome where the engine
was behind it: balanced text, tabular figures, margins through empty blocks, grid minimum heights, flex items sized from their
content, blocks split between columns, fields and sliders in flex rows and more; the full list is on the field in `Dom/DOM.cs`. For a
new page or one ported from a browser; a page tuned to the engine without it keeps its look. Gate: `tools/check_browser_rules.cs`
(130 places as in Chrome).

**A minimised window is a hidden page**: `document.hidden` / `visibilityState` change and `visibilitychange` fires on the
document, in order with the input. A page that listens for it (to pause, save or silence itself) does so in the engine as in a
browser. Frames go on: a page that wants to stop has to do it itself.

**A canvas in a scene** (`Add.Canvas(canvas, layer, …)`, `CanvasComponent`): the same `Canvas2D` as a scene object, without a
page: a pixel-art stage, a minimap, a sign that changes. `Accelerated = true` draws it on the GPU as above; else its CPU pixels are
uploaded when they changed. `pixelated` (default) keeps hard pixels at any scale. Draw on it in `Update`; the object moves, scales
and fades like a sprite. UNDERHOCK's 960×540 room (about 60 layers, multiply and screen light) records in under 0.1 ms per
frame. Example `sketches/canvas_scene.cs`, gate `tools/check_canvas_scene.cs`.

**`toDataURL('image/jpeg', q)`** [perf-canvas]: the URL shows what Chrome's JPEG of the canvas decodes to — alpha on black,
quality ⌊q·100+½⌋ (92 outside 0..1), 4:2:0 below 100, libjpeg-turbo's colour converter, ISLOW DCT, reciprocal quantiser and
its decoder (ISLOW IDCT, fancy upsampling): **bit-exact** with Chrome on all 198 MOTHLIGHT art JPEGs and the probe images
(`canvas.JpegRoundTrip(q)` gives those pixels as a canvas). `filter: blur(σ)` / `drop-shadow()` follow Skia's blur image
filter on the CPU canvas (three boxes at every σ, none below σ ≈ 0.8; `shadowBlur` keeps the mask filter's Gaussian below
σ 2). Canvas text is shaped word by word like Blink's CachingWordShaper: no kerning / ligature across a space.

**Known differences:** glyph anti-aliasing and `strokeText` (CoreText draws strokes thinner/softer) — the text scene is
mean |Δ| ≈ 1.8; no complex shaping (ligatures, RTL reordering, combining marks); `drawImage` with
`imageSmoothingQuality` medium/high (mip level + bilinear when shrinking, Mitchell bicubic when enlarging at high) is
close but not exact (mean |Δ| ≈ 0.35 enlarging, up to ≈ 2.4 on aliasing stripe tests when shrinking); solid fills with non-source-over
modes blend in float (±1); points exactly on a stroke edge may hit-test differently; shadows of geometry more than 1024 px
off-canvas are dropped; no `createImageBitmap`, `drawFocusIfNeeded`; `toBlob` and `toDataURL('image/webp')` give PNG.

Demo: `sketches/canvas2d_demo.cs` — a static poster and a dial repainted every frame (`canvas.Update()`). With the live
host, edit → PNG in about a second: `tools/bdv-shot sketches/canvas2d_demo.cs out.png --frames 5 --start`.

Gate: `dotnet run tools/check_canvas.cs` — 17 scenes + the paint.ts port diffed against stored Chrome references
(`tools/baselines/canvas/`, made with `threejs-ref/pages/canvas_scenes.js` / `canvas_paint.js` / `canvas_api.js` in
Chrome's software canvas), API values, perf (Release), and an on-screen `CanvasTexture` re-upload.
`tools/check_canvas_fast.cs`: the fast paths (parallel rows, SIMD blending, reused scratch, closure-free drawImage) draw the
same bytes as the general code. `tools/check_canvas_gpu.cs` [perf-canvas]: the GPU raster vs Chrome's accelerated canvas, the
CPU raster vs Chrome's software canvas (5 scenes, WebGPU and GL), and the CPU cost of a title-like animated canvas (GPU raster
0.13–0.18 ms of drawing calls a frame vs 31–35 ms on the CPU raster).

---

## 2D drawing (in the `draw:` lambda, ortho camera)

```csharp
Draw.Rect(x, y, w, h, Color.Blue);           // filled rect (world coords under the camera)
Draw.RectOutline(x, y, w, h, color);
Draw.Circle(cx, cy, radius, color);
Draw.Line(x1, y1, x2, y2, color);
SpriteBatcher.DrawSolid(x, y, w, h, color, SpriteLayer.Ground);   // batched quad
```

### Lit 2D worlds (`BdvEngine.Lit2D`) — **docs/native/lit2d.md** [rr-lit2d]

A painted top-down 3/4 world under a real sky: sprites on a height-mapped floor, long soft sun shadows in one
direction, cloud shadows, river/lake depth, hundreds of point lights with soft shadows (walls, trunks, people), rain /
snow / fog / fire / smoke / blood particles, flat decals, grade + FXAA. WebGPU and `--gl`, same picture.

```csharp
var world = new Lit2DWorld(atlas /* SpriteAtlas2D */, terrain /* Terrain2D */, occluders /* Occluders2D */);
world.AddStatic(Sprite2D.Standing(oak, x, y));            // once: trees, walls, furniture; Sprite2D.Floor for floors/decals
world.AddDisc(x, y, radius: 6f, height: 64f);              // blocks point lights
// draw hook, every frame:
world.Env.DayCycle(hour, weather, time);
world.Camera = new Camera2D(cx, cy, zoom);
world.Draw(Sprite2D.Standing(walkFrame, px, py));          // movers; Sprite2D.Rotated(..) for felled trees / arrows
world.AddLight(new Light2D(x, y, 24f, 180f, warm));
world.Render(dt);                                           // into the bound framebuffer; tags: Lit2DTags in the HUD
```

Board (the reference town, 8 cases): `dotnet run -c Release sketches/lit2d_board.cs -- --case night --shot x.png`.
Gate: `BDV_GATE_BACKEND=webgpu dotnet run tools/check_lit2d.cs`. Per-frame calls allocate nothing; 1600×900 on an
M4: ~1 ms GPU by day, 1.4 ms at night with 57 shadowed lights.

## Input (in `update:`)

```csharp
InputManager.IsKeyDown(Key.W)                  // held (BdvEngine.Key)
InputManager.WasKeyPressed(Key.E)              // this frame only
InputManager.GetMousePosition()                // Vector2 (screen px)
InputManager.MouseDelta                        // Vector2 px moved since last frame — mouse-look input
InputManager.IsLeftDown / IsRightDown / IsMiddleDown
InputManager.WasLeftClicked / WasRightClicked  // this frame only (WasMousePressed/Released(MouseButton) for others)
InputManager.CursorLocked = true;              // pointer lock: hidden, unbounded cursor (false gives it back)
InputManager.ConsumeWheelDelta()               // float
InputManager.CursorShape = "pointer";          // CSS names: default pointer text crosshair ew-resize ns-resize grab none
```

**Ordered events for text editors and UIs** (`NodeScript.OnInput(e)`, Godot's `_input`): key, text, mouse and scroll
events arrive in the order they happened, so typing "ab⌫" in one frame stays "a".

| event | members |
|---|---|
| `InputEventKey` | `Key`, `Pressed`, `Echo` (OS key repeat) + modifiers |
| `InputEventText` | `Text`: the character(s) the layout produced (DOM `keydown.key` for printable keys, Godot `unicode`); shortcuts (Cmd/Ctrl + letter) produce none |
| `InputEventMouseButton` | `Button`, `ButtonIndex` (DOM `button`: 0 left, 1 middle, 2 right), `IsLeft/IsRight/IsMiddle`, `Pressed`, `Position` + modifiers |
| modifiers (`InputEventWithModifiers`) | `Shift`, `Ctrl`, `Alt`, `Meta` (Cmd on macOS), `CommandOrCtrl` (the platform shortcut key) — held when the event happened |

A printable key gives an `InputEventKey` and then an `InputEventText`. The LATTICE-12 sample
(`src/Examples/Lattice12/scripts/ui/input.ts`) turns them into DOM-like `KeyboardEvent`s for its code editor.

### First-person look (three.js `PointerLockControls`)

```csharp
var look = new PointerLockControls(eye: new Vector3(0, 1.7f, 5));
w.Camera.AddControls(look);          // click locks the cursor, mouse looks, Escape releases
// update: walk with the flat basis, collide, then hand the controls the eye position.
var wish = look.FlatForward * (W - S) + look.FlatRight * (D - A);
cc.Move(wish * 4.5f, dt);
look.Position = player.Transform.Position + new Vector3(0, 1.65f, 0);
```

- **Fields and methods:** `Yaw`/`Pitch` (radians; yaw 0 looks down -Z, positive turns left),
  `Forward`, `FlatForward`, `FlatRight`, `Sensitivity`, `Lock()`/`Unlock()`/`IsLocked`, the
  `LockChanged` event (pause menus), and `Enabled` (freeze look during menus).
- **No-collision movement:** `MoveForward`/`MoveRight` move the eye directly, for noclip and fly sketches.
- **Same-frame follow:** camera controls run *after* `update` and the scene's behaviours, so the
  frame shows the eye you set this frame.
- **Fallback when the cursor can't be locked** (remote desktops, embedded views): `DragToLook`
  looks while the right button is held, and the arrow keys turn too.
- **Self-check:** `dotnet run sketches/fps_controls_test.cs -- --shot /tmp/fps.png`.

**[malleus-kernel] Mesh simplification (LODs):** `MeshSimplifier` (`src/BdvEngine/Geometry/MeshSimplifier.cs`) — meshoptimizer's `simplify` / `simplifyWithAttributes` / `simplifyWithUpdate` / `simplifySloppy` contracts natively (quadric error collapse, double-precision quadrics, attribute seams, border lock, parallel ranking); as fast as Chrome's meshopt WASM and 2–2.7× faster than the engine's WASM build (src/Examples/Malleus/Kit/README.md).

**[malleus-crows] Per-frame parallel loops:** `Jobs.For(count, grain, body)` — an allocation-free parallel-for on persistent workers (the caller claims chunks itself and never waits for a worker that has not woken); for per-frame data-parallel work where `Parallel.For` would allocate — **docs/native/jobs.md**, gate `tools/check_jobs.cs`.

**[wyrdmark-netzones] Open-world multiplayer — docs/native/netzones.md** (BdvEngine.Core `Net/`, on top of BdvEngine.Net /
docs/native/net.md): `NetZones` (64 m zones each simulated by the nearest client that has them, else the host; interest =
`zones.CreateInterestLayer(r)` added to the client's WorldStreamer; `zones.IsAuthority(x, z)` gates world timers),
`NetReplication.TransferAuthority` (authority hand-over with no respawn: state + `INetHandoverState` blob + pending inputs,
visual smoothing; kinds with `zoneGoverned: true` follow their zone), `repl.SendInput` (exactly-once inputs to an object's
authority), `NetRecords` (zone record sections — `NetKeyedSection` / `NetBitSection` / `NetTerrainSection` — host-ordered
validated ops, optimistic apply, full / delta zone resyncs, ChunkStore bytes), `SecureTransport` (cookie + ECDH P-256 +
pinnable ECDSA identity + AES-256-GCM), `NetHitHistory` (lag-compensated rays / sweeps / melee arcs). Gate
`dotnet run -c Release tools/check_netzones.cs`.

**[wyrdmark-streaming] Open-world streaming, task graph, saves, budgeted uploads — docs/native/streaming.md:** `WorldStreamer`
(`BdvEngine.Streaming`, in BdvEngine.Core): `StreamLayer<T>` per chunk size (`Prepare` on graph workers, `Build` on the main
thread within `BudgetMs`, `Ready` once the build's GPU fences are done, `Release`; pooled payloads; priority by distance + view +
velocity prefetch; hysteresis; cancellation; LOD swaps and `Invalidate` without holes; several foci; stats), `NodeStreamLayer`
(MALLEUS's StreamLayer contract). **Jobs v2** (`Jobs.Run` / `ScheduleFor` / `Combine` / `ThenOnMain` / `Cancel` / `JobSync`,
docs/native/jobs.md *Task graph*). `ChunkStore` (versioned per-chunk deltas over a regenerated world: region files, atomic
manifest commits on a background job, section migrations, CRC). `GpuUploads` (meshes / textures / array layers / custom GPU
writes uploaded within a per-frame ms + byte budget → `GpuFence`; `Mesh.Upload()`; mesh constructors are worker-safe).
`GlbLoader.Decode` (any thread) / `Instantiate` (main, fenced) + `StreamedAssets` (exported GLBs shared and refcounted).
Gates `tools/check_streaming.cs` (+ `--webgpu`), `tools/check_jobs.cs`; rig sketch `sketches/stream_flight.cs`.

**[wyrdmark-assets] Exported asset packs — docs/native/assets.md:** `AssetCatalog` (BdvEngine.Core: manifests →
`Locate(new AssetKey(kind, id, Variant, Level, Lod, Part))` → file + LOD distance / shadow / bounds / the entry's JSON; no
GPU, the sim and server read it) and `AssetPack` (decode on job workers through a content-addressed bake cache;
`Instantiate` (tree + skinned meshes + Animator with shared clips + `MorphTargets`), `Model` (parts for instancing),
`MergedMesh(key, "aGrp")`, `Clips`, `Material(name)` through the game's `ResolveMaterial` hook, `MaterialParams`,
`Preload`). `GlbLoader` reads **every** vertex attribute (any `_NAME`, any component type → a named float `MeshAttribute`
with its source type: `SourceBytes()` = the file's exact array; `GlbOptions.AttributeNames` renames), sparse accessors,
morph targets (`Mesh.Morphs` + the `weights` path), EXT_mesh_gpu_instancing, repeated clip markers (`AddMarker`).
`TextureArrays.FromRaw / FromStacked / FromLayers` (exact texels, three.js sampler descriptions, `budgeted:` through
GpuUploads), `Texture.SetLayers`, `Texture.ReadLayer`. WebGPU: sRGB array mips in compute, texture staging bounded
(`BDV_TEX_STAGE_MB`). Gate `tools/check_assetpack.cs` (17,048 / 17,048 arrays of the WYRDMARK pack bit-equal).

**[malleus-kernel] Chrome-exact numerics:** `ChromeMath` (sin, cos, exp, log, atan2, pow, hypot, round … exactly as Chrome) and `ChromeSort` (Array.prototype.sort comparator-for-comparator) for deterministic native ports of web code — **docs/native/determinism.md**.

### Game-feel maths (`MathX`, three.js `MathUtils`)

```csharp
camPos = MathX.Damp(camPos, desired, lambda: 8f, dt);   // smoothing that's identical at 60 and 144 Hz
yaw    = MathX.DampAngle(yaw, targetYaw, 12f, dt);      // turns the short way round
speed  = MathX.Approach(speed, max, accel * dt);        // constant-rate ramp (MoveTowards)
float k = MathX.Remap(dist, 2f, 10f, 1f, 0f);           // clamped remap
// also DeltaAngle, Lerp, InverseLerp, SmoothStep, Clamp01, Wrap, Deg/Rad, YawOf(dir)
```
Never write `x = Lerp(x, target, 0.1f)` per frame; it's frame-rate dependent. Use `Damp`.

### Tweens and timers (`setTimeout` / `setInterval` / GSAP-lite)

The engine advances these every frame, so they work in gameplay code with no UI at all
(`using BdvEngine.Gui;`; easing list and UI helpers under *Game UI › Tweens*):
```csharp
Tweens.Value(0f, 1f, 0.4f, v => door.Transform.Rotation = new Vector3(0, v * 1.6f, 0), Ease.OutBack);
Tweens.Delay(2f, () => SpawnWave());               // setTimeout
var regen = Tweens.Every(0.5f, () => hp += 1);     // setInterval — regen.Kill() to stop
```

## Colors

`Color.White/Black/Red/Green/Blue/Yellow/Orange/Cyan/Magenta/Purple/Gray`, `new Color(r,g,b)` /
`new Color(r,g,b,a)` (0–255 bytes), `Color.FromFloats(r,g,b)` (0–1).

---

## Full example — 3D

```csharp
#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
using BdvEngine; using System.Numerics;
ObjectHandle cube = null!;
Sketch.Run(
    w => {
        w.Camera.Perspective(55);
        w.Camera.AddControls(new OrbitControls(new Vector3(0, .6f, 0), distance: 7));
        w.Add(new DirectionalLight(new Vector3(-.5f, -1, -.35f)));
        w.AddPointLight(new Vector3(3, 3, 2), Color.White, 6, 14);
        w.Add(GridHelper.Create(20, 20));
        w.Add(Primitives.Plane(20)).Material(Materials.Standard(Color.Green));
        w.Add(Primitives.Sphere()).At(-1.6f, .6f, 0).Material(Materials.Pbr(Color.Yellow, 1f, .25f));
        cube = w.Add(Primitives.Cube()).At(1.2f, .5f, 0).Material(Materials.Standard(Color.Orange));
    },
    (w, dt) => cube.Object.Transform.Rotation += new Vector3(0, (float)dt, 0)
);
```

## Full example — 2D

```csharp
#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
using BdvEngine; using System; using System.Numerics;
double t = 0;
Sketch.Run(
    setup:  w => { w.Camera.Orthographic(); w.Camera.X = 640; w.Camera.Y = 360; },
    update: (w, dt) => t += dt,
    draw:   w => {
        for (int i = 0; i < 9; i++) {
            float h = 130 + 95 * MathF.Sin((float)t * 1.5f + i);
            Draw.Rect(190 + i * 105, 520 - h, 70, h, Color.Cyan);
        }
    }
);
```

---

## three.js API (`BdvEngine.Three`)

Write three.js — in C#. `BdvEngine.Three` is three.js r186's API (same class names, camelCase members,
constructor arguments, defaults and maths) running on this engine; materials use three's own GLSL
(ShaderChunk/ShaderLib), so a ported scene renders like the original (see *Measured* below). Use it to port
real three.js code almost line by line, or when you think in three.js.

```csharp
#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
using BdvEngine.Three;
using static BdvEngine.Three.THREE;          // constants (DoubleSide, SRGBColorSpace, …), window, console, requestAnimationFrame
using Math = BdvEngine.Three.JsMath;         // JS Math: Math.random(), Math.floor() returning double, Math.imul, …

ThreeApp.Run((scene, camera, renderer) =>
{
    renderer.toneMapping = ACESFilmicToneMapping;
    renderer.shadowMap.enabled = true;
    scene.background = new Color(0x202028);
    scene.add(new HemisphereLight(0xffffff, 0x444444, 1.5));
    var sun = new DirectionalLight(0xffffff, 2); sun.position.set(3, 5, 2); sun.castShadow = true; scene.add(sun);
    var box = new Mesh(new BoxGeometry(1, 1, 1), new MeshStandardMaterial { color = 0xc95a30, roughness = 0.6 });
    box.castShadow = true; scene.add(box);
    var controls = new OrbitControls(camera, renderer.domElement);
}, animate: dt => { /* every frame, like requestAnimationFrame */ });
```

The ready camera matches the reference harness (fov 50, near 0.1, far 500, at (4, 3, 6) looking at (0, 0.5, 0))
and is rendered every frame. For the classic structure (your own `new WebGLRenderer()`, `renderer.setAnimationLoop`,
`requestAnimationFrame(animate)`, `EffectComposer`) use `ThreeApp.Run(app => { … })` and
`app.onFrame(dt => composer.render(), takesOverRendering: true)`; `app.@params` holds `--key value` arguments.
It is a normal sketch: `--shot`, `--frames`, `--size`, `--nostats`, `--offscreen`, `tools/bdv-shot` and the live
host all work. Examples: `sketches/three_*.cs` (each pairs with `threejs-ref/pages/three_*.js`).

**Mixing three.js and engine code in one file: alias, don't import.** `BdvEngine.Three` reuses three's class names,
and the engine has its own `Texture`, `Material`, `Mesh`, `Color`, `Camera`, `Scene`, `Shape`, … while
`System.Numerics` has `Vector2/3/4`, `Quaternion` and `System.IO` has `Path`. A file with `using BdvEngine;` (or
`System.Numerics` / implicit `System.IO`) AND `using BdvEngine.Three;` gets CS0104 "ambiguous reference". Either:
- keep the file pure three (a `ThreeApp` sketch: `using BdvEngine.Three; using static BdvEngine.Three.THREE;`, no
  `using BdvEngine;`), reaching engine types fully qualified (`BdvEngine.Canvas2D`), or
- keep the file engine-first and alias only the three types it uses:
  `using CanvasTexture = BdvEngine.Three.CanvasTexture;` / `using T3 = BdvEngine.Three;` then `new T3.Mesh(...)`.

### Porting cheat sheet

| three.js | C# |
|---|---|
| `new THREE.MeshStandardMaterial({ color: 0xff0000, side: THREE.DoubleSide })` | `new MeshStandardMaterial { color = 0xff0000, side = DoubleSide }` (or `.setValues(new { … })`) |
| `uniforms: { uTime: { value: 0 } }`, `mat.uniforms.uTime.value = t` | `uniforms = new { uTime = new { value = 0.0 } }`, `mat.uniforms.uTime.value = t` (dynamic) |
| `onBeforeCompile = (shader) => { shader.uniforms.uX = { value: 1 }; … }` | `onBeforeCompile = (shader, renderer) => { shader.uniforms.uX = new Uniform(1.0); … }` |
| `Object.assign(shader.uniforms, u)` | `shader.uniforms.assign(u)` (same `Uniform` objects, so later `u["uTime"].value = t` reaches it) |
| `src.replace('#include <begin_vertex>', '…')` | identical — JS string methods (`replace` = first match, `$&`, `replaceAll`, `slice`, `includes`, `padStart`, `split`) |
| `obj.userData.hp = 3` | identical (`dynamic`) |
| `new Float32Array(n)`, `a.subarray(i, j)`, `Uint8Array` wrap-around | identical (`subarray` is a live view) |
| `x \| 0`, `x >>> 0`, `x >>> 15` | `JsMath.toInt32(x)`, `JsMath.toUint32(x)`, `(int)((uint)x >> 15)` / `JsMath.ushr(x, 15)` |
| `[x, y, z]` arguments, `pts.push(v)`, `arr.length`, `arr.map(f)` | `[x, y, z]` / `new[] { … }`; `List.push`, `.length`, `.map`, `.forEach((v, i) => …)` exist |
| `hit.object`, `instanceof Mesh` | `hit.@object` (or `hit.obj`), `hit.@object is Mesh m` |
| `new ExtrudeGeometry(shape, { depth: 1, bevelEnabled: false })` | `new ExtrudeGeometry(shape, new { depth = 1, bevelEnabled = false })` |
| `mesh.material` when it is an array | `mesh.materials` (array; `mesh.material` is the first) |
| `import { OrbitControls } from 'three/addons/…'` | already there: `OrbitControls`, `EffectComposer`, `RenderPass`, `UnrealBloomPass`, `ShaderPass`, `OutputPass`, `GTAOPass`, `OutlinePass`, `CopyShader`, `GTAOShader`, `PoissonDenoiseShader`, `FullScreenQuad`, `Pass` (TS classes may extend it), `BufferGeometryUtils`, `RoundedBoxGeometry`, `ConvexGeometry`, `ParametricGeometry`, `SimplexNoise`, `ImprovedNoise` |
| `new ShaderPass({ uniforms: { tDiffuse: { value: null }, … }, vertexShader, fragmentShader })` | `new ShaderPass(new { uniforms = new { tDiffuse = new { value = (Texture?)null }, … }, vertexShader = …, fragmentShader = … })` (or a `ShaderMaterial`) |
| `new THREE.CanvasTexture(canvas)` (HTML canvas) | `new CanvasTexture(canvas)` over `BdvEngine.Canvas2D` (the HTML canvas 2D API); `tex.needsUpdate = true` re-uploads only the rows painted since |

Traps: **`i / 5` is integer division in C#** (write `i / 5.0`); `Path` clashes with `System.IO.Path`
(`using Path = BdvEngine.Three.Path;`); `char`, `object`, `params`, `base` are keywords (`@char`, `@object`, …);
code in a namespace under `BdvEngine` binds `Shape`, `Earcut`, `CatmullRomCurve3`, … to the engine's own classes
before `using BdvEngine.Three` — keep three code in the global namespace or alias them.

### What is there

- **Math:** Vector2/3/4, Quaternion, Euler (all orders), Matrix3/4, Color (+ ColorManagement, sRGB ↔ linear,
  `setHSL`/`setStyle`/named colours), Box2/3, Sphere, Plane, Ray, Triangle, Line3, Frustum, Spherical, Cylindrical,
  MathUtils (incl. `seededRandom`); numerically identical to three (gate: ≤ 7e-16 relative).
- **Scene graph:** Object3D (layers, lookAt, attach, traverse, getObjectByName, raycast, onBeforeRender), Group,
  Scene (colour/texture background, Fog, FogExp2, overrideMaterial), Mesh (+ material arrays via geometry groups),
  InstancedMesh (`setMatrixAt`/`setColorAt`/`InstancedBufferAttribute`, one draw call), BatchedMesh (three's ids,
  reserved ranges, `addGeometry`/`addInstance`/`setGeometryIdAt`/`setVisibleAt`/`setColorAt`/`setGeometrySize`/
  `setInstanceCount`, raycast `batchId`; drawn as one instanced draw per geometry, and shaders see three's batching
  interface — `USE_BATCHING`, `batchingMatrix`, `getIndirectIndex( gl_DrawID )` = instance id), Points, Line,
  LineSegments, LineLoop, Sprite, LOD, SkinnedMesh/Skeleton/Bone, cameras (Perspective incl. zoom/filmOffset,
  Orthographic).
- **Geometry:** every core geometry with three's exact vertices, UVs, index order and groups (gate: attributes
  bit-identical) — Box, Sphere, Cylinder, Cone, Torus, TorusKnot, Capsule, Plane, Circle, Ring, Lathe, Tube, Shape,
  Extrude (bevels, holes, extrudePath), the polyhedra, Edges, Wireframe; curves, Path, Shape, ShapePath,
  ShapeUtils, Earcut; BufferGeometry ops (`computeVertexNormals`, `toNonIndexed`, `center`, `applyMatrix4`,
  `setFromPoints`, `setDrawRange`, groups) and the addons above.
- **Materials:** Basic, Lambert, Phong, Standard, Physical (clearcoat, sheen, iridescence, specular), Toon
  (+`gradientMap`), Normal, Depth, Matcap, Points, LineBasic, LineDashed, Sprite, ShaderMaterial, RawShaderMaterial
  (GLSL1 and `glslVersion = GLSL3`). All maps (map, alpha, ao, light, bump, normal, displacement, emissive,
  roughness, metalness, specular), vertexColors, flatShading, wireframe, transparent/opacity/alphaTest,
  depthWrite/depthTest/depthFunc, colorWrite, polygonOffset, side + shadowSide (transparent DoubleSide renders back
  faces first, like three), every blending mode (Normal, Additive, Subtractive, Multiply, Custom with
  blendSrc/Dst/Equation and their alpha variants, premultipliedAlpha), opaque `renderOrder`, local + global clipping
  planes, `onBeforeCompile` on the real chunk markers (`#include <…>` are resolved after your callback, so every
  three.js recipe works), `customProgramCacheKey`, three's `is*Material` flags. `THREE.ShaderChunk` (`ShaderChunk.fog_fragment`,
  `ShaderChunk["common"]`, the `<lib>_vert/_frag` sources) and `THREE.UniformsLib` (`fog`, `lights`, `common`, … — clone with
  `UniformsUtils.clone`; a ShaderMaterial with `fog = true` gets its fog uniforms refreshed from the scene like three).
- **Environment maps:** `PMREMGenerator` (three r186's algorithm: `fromScene(scene, sigma, near, far, { size, position })`,
  `fromEquirectangular`, `dispose`; CubeUV HalfFloat targets, GGX-filtered levels) and `RoomEnvironment`. `scene.environment`
  (+ `environmentIntensity`, `environmentRotation`) lights Standard / Physical / Lambert / Phong; `material.envMap` (+
  `envMapIntensity`, `envMapRotation`, `combine` / `reflectivity` / `refractionRatio` on Basic / Lambert / Phong). Equirect
  textures used as environments convert to a PMREM at the start of the next `render` (once, cached per texture). No
  `CubeTexture`: own cube-map envMaps of Basic / Lambert / Phong are read from the PMREM's sharpest level instead.
- **Lights:** Ambient, Hemisphere, Directional (PCFShadowMap shadow: the exact `shadow.camera` box incl. off-centre /
  non-square, `bias`, `normalBias`, `radius`, `intensity`, `mapSize`), Point and Spot (distance, decay, penumbra)
  with three's physically based intensities.
- **Textures:** Texture, DataTexture (RGBA/RGB/RG/Red/Alpha; UnsignedByte, Float, HalfFloat via `DataUtils.toHalfFloat`),
  DataArrayTexture (`sampler2DArray`; RGBA8 layers, float data clamped; `addLayerUpdate` re-uploads only those layers),
  CanvasTexture (over `Canvas2D`), TextureLoader (PNG/JPG/BMP/TGA from disk, synchronous), wrapS / wrapT,
  repeat/offset/center/rotation, min / mag filters, mipmaps, anisotropy, flipY, colorSpace. `needsUpdate` re-uploads in
  place (`texture.addUpdateRange(start, count)` uploads only the rows those ranges touch); a sampling-only change
  re-applies the sampler without uploading. Any `ITextureImage` (RGBA8 + size) is a
  texture image (`IPartialTextureImage` adds changed-row uploads); `IEngineTextureSource` hands over an engine texture.
- **Renderer:** `render`, `toneMapping` (None, Linear, Reinhard, Cineon, ACESFilmic, AgX, Neutral) +
  `toneMappingExposure`, `outputColorSpace`, `shadowMap`, `setSize`/`setPixelRatio`/`setClearColor`, `info`,
  `setAnimationLoop`, `localClippingEnabled`, `clippingPlanes`, `info.programs`, `getContextAttributes()`, `getContext()`
  (a WebGL2-style context: `readPixels` from the current target or the drawing buffer, `drawingBufferWidth/Height`,
  `getExtension`, `getParameter`, `gl.RGBA` & co). Constructor options are read from anonymous objects, dictionaries or
  JS object literals (`canvas` = `Canvas2D` or DOM `HTMLCanvasElement`, `alpha`, `premultipliedAlpha`, `depth`, `stencil`,
  `preserveDrawingBuffer` — false: the window buffer starts each frame cleared, which shows when `autoClear` is off —
  `powerPreference`, `precision`; reported, not acted on). A second renderer made **without a canvas but with
  `alpha: true`** while another window renderer exists (portraits, previews) gets its own offscreen canvas
  (`domElement` is a DOM canvas element) instead of taking over the window (`WebGLRenderer.OffscreenAlphaRenderers`). Rendering straight to the screen does tone mapping,
  sRGB encoding and fog in the materials exactly as three does (the engine's `PostFx.InShader` path);
  `EffectComposer` renders linear HDR through the engine post stack: Unreal bloom (three's UnrealBloomPass maths),
  `ShaderPass`es (before OutputPass on linear HDR, after it on display values — engine `PostFx.Passes`), then
  OutputPass tone mapping (every mode, AgX and Cineon included) + sRGB.
- **Interaction & animation:** Raycaster (triangle-exact, `instanceId`, uv, normal, points/lines thresholds,
  `setFromCamera`), OrbitControls (rotate/pan/dolly with mouse + wheel, damping, autoRotate, limits), Clock/Timer, AnimationMixer, AnimationAction
  (fades, warps, loops, blend modes, events), AnimationClip, every KeyframeTrack + interpolants, PropertyBinding
  (gate: every value within 1e-6 of r186 over 13 scenarios).

**Not yet:** point/spot light shadows (only the first shadow-casting DirectionalLight casts), morph targets,
cube textures / `CubeCamera` / `WebGLCubeRenderTarget`, `Data3DTexture`, transmission/refraction,
MRT (`count`), cube / 3D / array render targets, `setViewOffset`,
BatchedMesh per-instance culling / `sortObjects` (the batch is culled as a whole), the shadow-pass hooks
(`onBeforeShadow` / `onAfterShadow` are accepted, never called),
CSS renderers, loaders other than TextureLoader (use the
engine's `w.Load("x.glb")` for models), AnimationObjectGroup, more than 64 bones per SkinnedMesh,
`DetachedBindMode`, `alphaMap` cut-outs in the shadow map (the engine's depth pass alpha-tests the base map only).

### Render targets, multi-pass pipelines and offscreen renderers

three's render-to-texture works as in WebGL: every `renderer.render(scene, camera)` into a target, into a renderer's own
canvas, **or to the window** is drawn **right now**, synchronously, so a frame can chain any number of passes — scenes,
light maps, full-screen ShaderMaterial quads sampling earlier targets' colour and depth — and several window renders
composite like a canvas (`autoClear = false` + `clearDepth()` HUD overlays, `setViewport`/`setScissor` minimaps). The window
renders go to an offscreen drawing buffer the size of the framebuffer (rasterised like Chrome's WebGL canvas — ANGLE on
Metal resolves pixel-centre ties the same way), copied 1:1 to the window at the end of the frame; the engine HUD/Gui draw
on top as before. (`renderer.screenThroughEngine = true` restores the old path — the scene mirrored into the engine World
and drawn by the engine, last render wins — for three scenes mixed with engine-native objects in one World.)

```csharp
var rt = new WebGLRenderTarget(w, h, new { type = HalfFloatType, minFilter = NearestFilter, magFilter = NearestFilter });
rt.depthTexture = new DepthTexture(w, h); rt.depthTexture.type = UnsignedIntType;   // sample .x = window depth 0..1
var comp = new ShaderMaterial(new { uniforms = new { tColor = new { value = (Texture)rt.texture }, tDepth = new { value = (Texture?)rt.depthTexture } },
    vertexShader = "varying vec2 vUv; void main() { vUv = uv; gl_Position = vec4(position.xy, 0.0, 1.0); }",
    fragmentShader = "… gl_FragColor = vec4(c, 1.0);\n#include <tonemapping_fragment>\n#include <colorspace_fragment>\n}" });
var quadScene = new Scene(); var quadCam = new OrthographicCamera(-1, 1, 1, -1, 0, 1);
var quad = new Mesh(new PlaneGeometry(2, 2), comp) { frustumCulled = false }; quadScene.add(quad);
var bloom = new UnrealBloomPass(new Vector2(2, 2), 0.45, 0.35, 1.1); bloom.setSize(w, h);
app.onFrame(dt =>
{
    renderer.setRenderTarget(rt);  renderer.render(scene, camera);          // scene → HDR target (+ shadows, + depth)
    renderer.setRenderTarget(outRT); renderer.render(quadScene, quadCam);    // composite pass
    bloom.render(renderer, rt, outRT, dt, false);                           // three's UnrealBloomPass by hand
    renderer.setRenderTarget(null); renderer.render(quadScene2, quadCam);   // to the screen: tone mapping + sRGB here only
}, takesOverRendering: true);
```

| three.js | here |
|---|---|
| `new WebGLRenderTarget(w, h, { type, format, minFilter, magFilter, depthBuffer, stencilBuffer, generateMipmaps, colorSpace })` | same (`new { … }`); UnsignedByte → RGBA8 (SRGB8_ALPHA8 with `colorSpace = SRGBColorSpace`), HalfFloat → RGBA16F (values > 1 kept), Float → RGBA32F, Red/RG formats; `setSize`, `dispose`, `viewport` |
| `rt.texture` in a uniform or as a `map` | same — sampled with the texture's filters / wrap; mipmaps rebuilt after each render when `generateMipmaps` + a mip `minFilter` |
| `rt.depthTexture = new DepthTexture(w, h)` (`type` UnsignedInt / Float / UnsignedShort, DepthStencilFormat) | same; window depth like WebGL (the target renders with three's own projection matrix) |
| `renderer.setRenderTarget(rt \| null)`, `getRenderTarget()` | same |
| `renderer.render(scene, camera)` into a target | drawn now: background colour / `setClearColor` + `autoClear` (`autoClearColor/Depth/Stencil`), shadow map, opaque + sorted transparent lists, **linear output** (no tone mapping, no sRGB — three's rule for targets) |
| `renderer.clear(color, depth, stencil)`, `clearColor()`, `clearDepth()`, `setClearColor(c, a)`, `setClearAlpha` | same, on the current target or the window (the clear colour is converted when set, like three's `state.setClear`) |
| `renderer.setViewport` / `setScissor` / `setScissorTest` / `getViewport` / `getCurrentViewport`; `rt.viewport` / `rt.scissor` / `rt.scissorTest` | same (window and own-canvas renders use the renderer's, × pixel ratio; targets their own); `setSize` resets them like three |
| a WebGL canvas over the page | Chrome composites the canvas with its drawing buffer's alpha (premultiplied) over the page **even with `alpha: false`**: a shader writing alpha < 1 (Delvehold's toon emissive mask) shows `rgb + page × (1 − a)`. Set `renderer.pageBackground = new Color(0x111111)` (the page's CSS background; default black = no effect) |
| `renderer.readRenderTargetPixels(rt, x, y, w, h, buf)` | same: rows bottom-up; Uint8Array (UnsignedByte), Uint16Array of half floats (HalfFloat, as three requires), Float32Array (any float target) |
| `renderer.render(mesh, camera)` (a bare Object3D, e.g. `FullScreenQuad`) | same — the root's own transform and draw count |
| `pass.render(renderer, write, read, dt, mask)` by hand | `UnrealBloomPass` (three r186's pass verbatim: high pass, 5 blur mips, composite, additive blend into `read`), `GTAOPass` / `OutlinePass` (r186 verbatim: G-buffer with MeshNormalMaterial / RGBA-packed MeshDepthMaterial overrides, Poisson denoise; selection masks, edge blur, overlay), `ShaderPass`, `RenderPass`, `FullScreenQuad`. In an `EffectComposer` they still map onto the engine post stack (GTAO / Outline only run in the by-hand chain). |
| MSAA render targets (`samples: 4`) | multisampled renderbuffers resolved after every render (three's behaviour); a `depthTexture` is resolved too (a depth blit on GL; on WebGPU the scene is drawn a second time single-sampled for it — double draw cost for such targets). `DepthStencilFormat` depth textures are 32-bit float without stencil on WebGPU. |
| `renderer.renderBufferDirect(cam, scene, geo, mat, obj, group)`, `onBeforeRender` / `onAfterRender` | per draw in three's order: `object.onBeforeRender` gets the effective (override) material, then the draw range is read (a negative `count` draws nothing), `material.onBeforeRender`, the draw, `object.onAfterRender`; `renderBufferDirect` from an `onBeforeRender` adds a draw of that object to the render in progress. `o.raycast = () => {}` from TS → `raycastOverride`. |
| `new WebGLRenderer({ canvas, alpha: true, preserveDrawingBuffer: true })` | `new WebGLRenderer(new { canvas, alpha = true, … })` with a `Canvas2D` canvas (or a DOM `HTMLCanvasElement`, which then is `domElement`; or no canvas + `alpha: true` next to an existing window renderer): renders offscreen, synchronously, **screen semantics** (tone mapping + output encoding), into the canvas after every `render` / `clear` — `renderer.domElement` is that canvas, so `ctx.drawImage(renderer.domElement, 0, 0)` / `getImageData` read it (premultiplied like a WebGL canvas; `alpha = false` → opaque). `setSize` / `setPixelRatio` resize the canvas. It does not replace the window renderer. |
| `InstancedBufferGeometry` + `instanceCount` | same: one instanced draw (`min(instanceCount, what the instanced attributes hold)`; 0 draws nothing) |
| `InterleavedBuffer` / `InstancedInterleavedBuffer(array, stride, meshPerAttribute)` + `InterleavedBufferAttribute(buf, itemSize, offset)` | same: ONE GPU buffer per interleaved buffer (a Float32Array is uploaded in place, no copy), `setUsage(DynamicDrawUsage)`, `needsUpdate`, `addUpdateRange`/`clearUpdateRanges` upload only those floats; built-in names (`position`, `uv`, …) may be interleaved too |
| `InstancedBufferAttribute(array, size, normalized, meshPerAttribute)` | same (divisor = `meshPerAttribute`) |
| ShaderMaterial custom attributes | up to 12 per ShaderMaterial / onBeforeCompile program on a plain Mesh (9 vec4 particle lanes fit), 4 on `InstancedMesh` |
| `new DataTexture(imageData.data, w, h)`, `imageData.data.set(rgba)`, `new ImageData(rgba, w, h)` | same: the canvas `Uint8ClampedArray` and three's convert implicitly (live views over the same bytes) |
| `uniforms.uTime.value = t` every frame | same — a C# `object` field, so the double is boxed at the call site (24 bytes); the renderer reads numbers without boxing. `u["uTime"].number = t` is the allocation-free spelling (same slot). Array uniforms (`double[]`, `Vector3[]`, …) upload through a reused buffer |

**three.js draw-order and depth parity** (on for three scenes, engine opt-ins otherwise):
- *Render lists*: opaque draws are sorted like three's `painterSortStable` — renderOrder, `material.id`, variant
  (instanced/skinned), NDC z of the bounds centre, `object.id` — transparent ones by renderOrder, z far to near, id
  (`WorldEnvironment.Transparency.ThreeOrder`; engine `Material.SortId` / `MeshComponent.SortId`). Coplanar surfaces pick
  three's winner (the later material wins `LessEqual`). Per-object `modelViewMatrix`/`normalMatrix` are three's own
  double-precision products (`camera.matrixWorldInverse × matrixWorld`).
- *Mirrored transforms*: a world matrix with a negative determinant (`scale.x = -1`) swaps the front face like three's
  `setFlipSided` — culling, shadows, `gl_FrontFacing` (`WorldEnvironment.FlipMirrored`; mirrored copies never join an
  automatic instance batch).
- *Shadows*: the sun's shadow map uses a GL-style light projection (window depth 0..1 over near..far, like three), so
  `shadow.bias` keeps three's units — with System.Numerics' 0..1 clip z the same bias covered twice the distance and
  contact / close-occluder shadows went missing. `shadowSide` / the opposite-of-`side` rule as in r186.
- Draws inside targets use three's projection and view matrices exactly (depth textures and `gl_FragCoord.z` hold WebGL's
  values).

Measured against three.js r186 in Chrome (`tools/check_three_rt.cs`, 800x450, mean |Δ|): render targets + depth texture
+ shadows into a target + clears + a RedFormat DataTexture **0.000**, bloom by hand 0.002, instanced + interleaved geometry
0.000, own-canvas renderer (thumbnail pattern) 0.001, several window renders (HUD, viewport/scissor minimap, bloom to
screen) 0.003, mirrored meshes + render-list order 0.07 (coplanar z-fight pixels), Delvehold's sun shadows (contact,
close occluders, inside-out, Double/BackSide) 0.02, lit + emissive + toon mask to the window 0.000;
`readRenderTargetPixels` equal. Delvehold vs the TS viewer (1600x900, frame 30, label row cropped — what remains is mostly
the DOM label text): `style` zoom 3 0.07, zoom 5 0.03, night 0.07, auto zoom 2.5 0.07; `port_terrain` 0.006–0.017 (max ≤ 11);
`buildings` 0.016; `port_characters_skin` close occluders / plain emissive 0.000; `port_dungeon` crypt 0.29 (labels).
Pairs: `sketches/three_rt_*.cs` ↔ `threejs-ref/pages/three_rt_*.js`.

**JS Math is Chrome's.** `JsMath` (what `using Math = BdvEngine.Three.JsMath;` ports `Math.*` to) returns Chrome 154's
exact bits: `sin cos tan asin acos atan2 exp expm1 log log1p log2 log10 cbrt` are correctly rounded in Chrome and are
correctly rounded here (bit-identical on every gate input and on 400 000 further Chrome samples): a table-driven fast
path (≈ 2^-70, tables in `JsMath.Tables.cs`) with Ziv's rounding test, falling back to double-double series for the
≈ 0.05 % of inputs whose rounding is ambiguous; `round` is V8's Float64Round (−0.5 → −0, 0.49999999999999994 → 0),
`hypot` V8's max-scaled Kahan sum; `atan` (correctly rounded; Chrome's differs on ≈ 1 % of |x| > 1) and `pow` (libm;
≈ 0.1 % differ) are the closest available; the hyperbolics are .NET's. Cost a call: Release sin/cos/exp/log 7–9 ns,
atan2/asin/acos/tan 17–23 ns (libm 3–6 ns); Debug builds (unoptimised JIT) 35–60 ns for sin/cos/exp, 70–150 ns for
the others; the ambiguous inputs 1–5 µs. `JsMath.chromeExact = false` (or `BDV_JSMATH_FAST=1`) switches to libm for
hot loops that don't need Chrome's bits; `expm1` has no fast path yet (double-double series, 1–5 µs a call).

### How it maps, and what it costs

Each Object3D is one engine node, synced lazily every frame (no allocations for unchanged objects); a geometry
uploads once and re-uploads in place when an attribute's `needsUpdate` bumps its version, and `setDrawRange` only
moves the engine mesh's draw range (`Mesh.SetDrawRange`, no new buffers — animate it freely); a material compiles one
three.js program per variant (static / automatically instanced / skinned), shared between materials with the
same parameters, and maps its render state onto the engine material (`Side`, `ShadowSide`, `CustomBlend`,
`PolygonOffset`, `ColorWrite`, `DepthFunc`, `ReceiveShadows`, `ColorLinear`, `AlphaMap`). A three scene turns on the
engine's three-parity switches: `ShadowFilter.Three` with three's shadow box, `PostFx.InShader` without a composer,
`Transparency.ThreeAlpha` / `SortSkinned` / `SortOpaque`. Plain meshes repeated 4+ times with the same geometry and material are instanced by the engine;
`InstancedMesh` is always one draw call: 10 000 instances re-posed every frame cost ~0.4–0.8 ms CPU in Release
(`compose` + `setMatrixAt` + sync) against 5.8 ms (and 15 ms frames) for the same 10 000 boxes as separate `Mesh`
objects. Material `needsUpdate = true` every frame is allowed (animated materials) and
re-derives the program key like three, without recompiling.

**Draw calls: automatic batching.** `renderer.autoBatch` (on by default; `WebGLRenderer.DefaultAutoBatch = false` for
new renderers, `BDV_AUTOBATCH=0` everywhere) merges what three draws one by one into a few draw calls, transparently:
in the opaque pass, plain meshes, `InstancedMesh` instances and `BatchedMesh` geometries that share a program and
render state; in the shadow pass, the casters of a material. Each batch copies its members' geometry once into one
buffer; per render only the per-item matrices (the very values three uploads as uniforms / instance attributes) go
into a buffer texture, and the visible members draw as index ranges **in three's order** (renderOrder, groups and the
painter sort hold): one range where the shader reads no screen-space derivatives, a multi-draw otherwise (Apple GPUs
shade 2×2 quads across the triangles of one draw, so merging would move `dFdx` / texture LOD). A member whose geometry,
draw range or instance count changes draws one by one at its place until the set is stable again, then the batch is
rebuilt (bounded per frame). Not batched: transparent objects, skinned meshes, `ShaderMaterial`s without a batched
variant, per-instance custom attributes, `InstancedBufferGeometry`, mirrored objects. `onBeforeRender` hooks still run
per object. Netherreign: 1 769 → ~230 draws per frame (Chrome draws 1 463: it multi-draws `BatchedMesh` but not the rest).
The decisions (grouping keys, member validation, rebuild policy, merged geometry, per-item data, index ranges) are
backend-neutral in `Core/AutoBatchPlanner.cs`; `Core/MeshRenderer.Batching.cs` is the OpenGL submission.
Debugging: `BDV_BATCH_DEBUG=1` logs every (re)build, `BDV_BATCH_NOMERGE=1` keeps one sub-draw per member,
`BDV_AUTOBATCH_KINDS=<bits>` bisects (1 objects, 2 InstancedMesh, 4 BatchedMesh, 8 shadow casters),
`BDV_THREE_INSTANCING=0` also turns off the engine's older repeated-mesh instancing (three's exact one-by-one path).
Gate: `dotnet run tools/check_autobatch.cs` (pixels identical on vs off on static / changing / render-target scenes,
draws ≤ ⅓; Netherreign identical + ≤ 600 draws).

**Cheaper draws.** Program binds are skipped when the program is already bound (`Shader.Use`), uniform values are
cached per program (only changed values reach GL), geometry updates honour three's `updateRanges` (attributes and
indices upload only the changed span), and the per-frame sync allocates nothing for unchanged objects.

**Measuring.** `BDV_DRAWSTATS=1` (or `--draw-stats`) with `--bench N` prints `[drawstats] {json}`: draws, programs,
VAO / texture binds, uniforms and uploads per frame, broken down by pass (each `renderer.render` target), lane
(shadow / opaque / autobatch / transparent …) and program with the CPU time spent inside each program's draw calls,
plus per-section timings in the `[bench]` line (`three.sync`, `three.draw`, `mr.*`, `js`, `allocKB.*`).
`BDV_ALLOC_TRACE=1` adds allocation by type. `--bench-warm-frames N` warms by frame count (deterministic with `--vt`).
Chrome's side: `tools/tsnet/web/chrome_draws.mjs` (per-`render()` draw breakdown + scene census) and
`chrome_bench.mjs --vt --warmframes N` (the same deterministic run). Interleave engine and Chrome runs and record the
load: on a shared, fanless M4 a sustained load slows both sides alike (the same deterministic frame took ~2.3× longer on
both for an hour at load 8–12; `threadCpuMsPerFrame` in the bench line shows it), so only paired runs compare.

**Measured** against three.js r186 in Chrome (`aa=0`), 1600×900, mean |Δ| per channel (0–255): lit box 0.00,
lights + PCF shadows 0.00 (max 152, shadow-edge texels), every light type alone ≤ 0.01, transparency / side / alphaTest
0.00, textures (wrapS ≠ wrapT / repeat / offset / rotation / filters) 0.00 (max 1), render state (Subtractive /
Multiply / Custom blending, polygonOffset, colorWrite, depthFunc, float + half DataTextures, drawRange) 0.00, fog and
every tone mapping 0.00, PMREM environments (RoomEnvironment + blurred custom scene + equirect envMap) 0.03,
BatchedMesh (ids, re-pointed / hidden instances, data texture via `getIndirectIndex`, shadows) 0.02, DataArrayTexture
+ update ranges 0.00, composer + UnrealBloom 0.78 (max 6), composer + ShaderPass before/after OutputPass with AgX /
Cineon / ACES 0.12–0.14, CanvasTexture 0.06 (canvas AA edges), InstancedMesh 10k + colours 0.01, ShaderMaterial / Raw
/ onBeforeCompile 0.00, geometry gallery 0.00, material grid 0.02, points / lines / sprites 0.17, skinning + mixer
0.00, raycast picking 0.00, clipping / LOD / background 0.00, and a real model builder ported verbatim (darker-below's
SDF skull with its magma `onBeforeCompile`) 0.00.
Pairs: `threejs-ref/pages/three_*.js` ↔ `sketches/three_*.cs`.

Gate: `dotnet run tools/check_three.cs`.

---

## HTML DOM (`BdvEngine.Dom`)

Write a web UI — in C#. `BdvEngine.Dom` is the browser's DOM + CSS (document, elements, selectors, the cascade, block /
inline / flex / grid / positioned layout, text, events, timers, storage) drawn by the engine over your game, so a TS/JS
DOM UI ports line by line and renders like Chrome (pixel-compared against Chrome). Use it when the original is HTML, or
when you think in HTML/CSS; for UI built in code from scratch, *Game UI* (`Box`) below is lighter.

```csharp
#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
using BdvEngine;                             // Sketch
using BdvEngine.Dom;
using static BdvEngine.Dom.DOM;              // document, window, setTimeout, requestAnimationFrame, getComputedStyle, localStorage
using Event = BdvEngine.Three.Event;         // the DOM event base class (MouseEvent, KeyboardEvent, DragEvent … derive from it)

Sketch.Run(setup: w =>
{
    var css = document.createElement("style");
    css.textContent = """
        .panel { position: fixed; left: 16px; top: 16px; width: 220px; padding: 10px; font: 15px Georgia; color: #e6dcc8;
                 background: linear-gradient(#2b2a30, #252429); border: 1px solid #9a6440; box-shadow: 0 6px 20px rgba(0,0,0,.5) }
        .panel button { font: inherit; padding: 2px 10px }
        .panel button:hover { background: #6e1414; color: #fff }
        .bar { height: 6px; background: #3a3840 } .bar > i { display: block; height: 100%; width: var(--hp); background: #c84a3a }
        """;
    document.head.appendChild(css);
    document.body.innerHTML = """
        <div class="panel"><b id="name">Bruna</b> <span class="lvl">Lv 3</span>
          <div class="bar"><i style="--hp: 70%"></i></div><button id="heal">Heal</button></div>
        """;
    document.getElementById("heal")!.addEventListener("click", (Event e) =>
    {
        var bar = (HTMLElement)document.querySelector(".bar > i")!;
        bar.style.setProperty("--hp", "100%");
        ((HTMLElement)e.currentTarget!).classList.add("used");
    });
}, hud: w => document.render());             // plain sketch / Game: draw it in the HUD pass (OnHud)
```

In a `ThreeApp` it draws itself every frame after the 3D (no `render()` call) and `THREE.document` *is* this document
(see `sketches/dom_three.cs`); input, timers and animations tick on their own either way. While the pointer is over a UI element (or a drag / capture runs) `DOM.wantsPointer` is true
and `InputManager.UiWantsMouse` follows it, so camera controls and game clicks stand down; `DOM.wantsKeyboard` is true
while a text field has focus. The page background is painted only when there is no 3D scene (`DOM.paintCanvasBackground`
overrides). `DOM.autoRender = false` + `document.render()` renders it yourself.

### Porting cheat sheet

| JS / TS | C# |
|---|---|
| `document.createElement('div')`, `el.className = 'a b'`, `el.append(a, 'text')` | same (`document.createElement("div")` returns `HTMLElement`; cast for `HTMLInputElement` etc.) |
| `el.style.width = '10px'`, `el.style.cssText = '…'`, `el.style.setProperty('--x', '1')` | same (every CSS property is a camelCase string property) |
| `el.dataset.id = '7'`, `el.classList.toggle('on', x)` | `el.dataset.id = "7"` (dynamic), same |
| `el.addEventListener('click', e => …)` | `el.addEventListener("click", (Event e) => …)` or `(MouseEvent e) => …`; `() => …` when unused |
| `e.target as HTMLElement`, `e.clientX`, `e.preventDefault()` | `(HTMLElement)e.target!`, same, same |
| `setTimeout(fn, 100)`, `requestAnimationFrame(t => …)` | same (on the DOM clock, driven by the engine frame) |
| `getComputedStyle(el).width`, `el.getBoundingClientRect()`, `el.offsetWidth` | same (a geometry query flushes style + layout, like the browser) |
| `canvas.getContext('2d')` | returns the engine's `Canvas2D` (same API, Chrome-exact; see *Canvas 2D*); `img.src = canvas.toDataURL()` works — the URL holds a lossless packed copy (18–36 % of the raw pixels, packed on a background thread: what a PNG data URL's bytes are to Chrome); the decoded pixels and their GPU texture live only while shown or for 3 s after a lookup, and decode again bit-exactly (`ImageRegistry`, `BDV_IMG_PACK=0` off, [perf-mem]); an image's mip chain is made the first time it is drawn minified |
| `ev.dataTransfer.setData('text/x', s)` in `dragstart` | same: HTML5 drag & drop with drag image, `dragover` / `drop` / `dragend` |
| `localStorage.setItem(k, v)` | same (persisted per app) |
| `document.createElementNS(SVG_NS, 'path')`, inline `<svg>` in innerHTML | same: rasterised as a replaced image; `getBBox()` / `getBoundingClientRect()` on its shapes |

Tests and scripted demos drive it with real input: `SimulatedInput.mouseMove(x, y)`, `.click(el)`, `.mouseDown()`,
`.wheel(1)`, `.press(Key.Tab)`, `.type("text")` (see `tools/check_dom.cs`).

### What is there

- **CSS**: selectors through level 4 (`:is/:where/:not/:has`, `:nth-*(… of S)`, attribute operators, `:hover/:active/
  :focus(-visible/-within)/:checked/:disabled/:placeholder-shown/:empty`, `::before/::after/::placeholder/::-webkit-scrollbar*`),
  the cascade with `!important` and origins, custom properties + `var()` + `calc()/min()/max()/clamp()`, `@font-face`
  (`local()`, and `url()` web fonts: WOFF2 / WOFF / TTF / OTF decoded in memory, `format()` hints, `unicode-range` segmented
  faces, CSS Fonts 4 weight / style matching — relative URLs resolve against the sheet: load it with `<link rel="stylesheet"
  href="assets/fonts/fonts.css">`), `@keyframes` animations and transitions, `@media` (width / height / resolution).
- **Layout** like Blink LayoutNG (LayoutUnit rounding): block + margin collapsing, inline formatting (bidi-free) with
  `white-space`, `text-overflow`, `vertical-align`; flex (wrap, grow / shrink with Blink's distribution, auto min sizes,
  baseline); grid (tracks, `repeat/minmax/fr/fit-content`, line placement + spans, auto placement); `position: relative /
  absolute / fixed` (fixed inside positioned ancestors uses the viewport unless a transform / filter makes a containing
  block); `overflow` scrolling with styled scrollbars; `transform`, `aspect-ratio`, `object-fit`, `box-sizing`.
- **Text**: web fonts shaped like Chrome's HarfBuzz (GPOS kerning, GSUB ligatures / contextual alternates; text widths = Chrome
  within 0.03 px), the font-family list as a per-character fallback chain (Blink's FontFallbackList), list markers (`::marker`,
  disc / circle / square / decimal / alpha / roman, `ol start / reversed`), `text-decoration-style` (dotted / dashed / double /
  wavy), `text-underline-offset`, `-webkit-text-fill-color`, `-webkit-text-stroke` (stroked outlines),
  system fonts (Georgia, SF via variable-font instancing, Copperplate …), Chrome's macOS fallback fonts for
  symbols (✓ ✕ ✚ ▶ ◂ ⌄ ★ → …, incl. their line-height effect), kerning, letter / word spacing, Chrome's text contrast /
  gamma, `text-shadow`, decorations. [dom-text] The macOS fallback asks CoreText like Blink (`CTFontCreateForString` on the
  primary font, P/Invoke, `Graphics/Canvas/CoreTextFallback.cs`; `BDV_CT_FALLBACK=0` = the old measured tables). Colour emoji
  (Apple Color Emoji `sbix` bitmaps, `Dom/Typography/ColorGlyphs.cs`) in DOM text and canvas `fillText`: emoji presentation
  (or VS16) first, Chrome's sizes (1.25× up to 16 px), advances, line metrics and whole-pixel placement; skin tones, flags,
  keycaps and ZWJ sequences that are single glyphs of the font (by glyph name; layered `morx` families are not).
- **Paint**: backgrounds (colours, gradients incl. repeating / conic, images, SVG, multiple layers), borders (all styles,
  radii), box shadows (inset / outer), `opacity`, `filter` (colour matrices, `blur()`, `drop-shadow()`), `clip-path`,
  `image-rendering: pixelated`, form controls (button, input text / range / checkbox / radio / color, select, textarea).
- **Selection** ([dom-text]): `document.getSelection()` / `Selection` / live `Range` (the whole API incl. `getClientRects`,
  `cloneContents`, `intersectsNode`), `selectionchange` (coalesced like Chrome), mouse selection (drag, double click = word,
  triple click = paragraph, shift-click, word-granularity drags, macOS right-click word, click in empty space = caret),
  `user-select` (inherited as in Blink; `none` / `text` / `all`), `::selection` painting with highlight inheritance and Chrome's
  default colour (also over `color: transparent` text), `selectstart`, copy (Cmd+C, `execCommand('copy')`, `copy` / `cut`
  events with `clipboardData`), `caretRangeFromPoint`, field `select` events. `Selection.toString()` is Chrome's TextIterator text.
  Gate: `dotnet run tools/check_dom_text.cs` (13 real-input scenarios + 4 on a real MOTHLIGHT page identical to Chrome).
- **Forms** ([dom-fixes], `Dom/Core/FormSubmission.cs`): submission like Chrome — a submit button's click (`<button>`,
  `<input type=submit|image>`, also `el.click()` / Enter / Space on it), Enter in a field (implicit submission: the default
  button is clicked; no submit button → a form with exactly one text-like field submits; a disabled default button blocks
  it; Enter on a checkbox / radio / select clicks the default button), `form.requestSubmit(submitter?)`, `form.submit()`
  (no event); a cancelable `SubmitEvent` (`submitter`), then `formdata`; reset buttons + `form.reset()` (cancelable
  `reset`, controls back to their defaults); `form="id"` association, `input.form`, `form.elements`
  (`HTMLFormControlsCollection`, `namedItem` → element / `RadioNodeList`), `form[name]`, `FormData` (+ `new
  FormData(form, submitter)`), `<fieldset disabled>` (first legend excepted, `:disabled` too), constraint validation
  (`required`, `pattern`, `min` / `max` / `step`, `minlength` / `maxlength` after user edits, email / url, `setCustomValidity`,
  `validity`, `validationMessage` with Chrome's texts, `checkValidity` / `reportValidity`, `invalid` events, `novalidate` /
  `formnovalidate`); `keypress` events (Enter, typed characters). The engine has no page navigation: a submission nobody
  cancelled ends in `HTMLFormElement.onnavigate(form, submitter, formData)`. Text fields and textareas honour `text-align`
  (value, placeholder, caret); a textarea's wrapped lines (dom-text) scroll, and Up / Down move the caret between them.
  `getAnimations()` lists CSS transitions / animations as `CSSTransition` / `CSSAnimation` objects (pause / play /
  currentTime / finish / cancel drive the CSS animation). Gate: `dotnet run tools/check_dom_fixes.cs` (35 real-input form
  scenarios with event logs identical to Chrome's, DOM details, layout + paint pages vs Chrome).
- **Blending**: `mix-blend-mode` (all 16 modes, `plus-lighter`) against the backdrop of its isolated group (every stacking context
  with a blending child is isolated, like Blink).
- **GPU canvas** ([dom-gpu]): `canvas.getGpuContext()` — a `<canvas>` whose drawing buffer is an engine `RenderTexture` (or any
  `Texture`), composited by the DOM's GPU painter in paint order with no CPU copy (WebGL canvases in the browser). Below.
- **SVG filters on HTML** ([dom-filter]): `filter: url(#id)` — alone or in a list with CSS functions (`url(#warp) blur(2px)`), on
  any element, nested in other filter layers — runs the referenced `<filter>` of the document on the GPU over the element's
  composited layer: all 17 primitives (`feTurbulence`, `feDisplacementMap`, `feImage` (data / file / canvas URLs, `#id` of SVG
  content, `preserveAspectRatio`), `feTile`, `feOffset`, `feColorMatrix`, `feComponentTransfer`, `feComposite` (incl. arithmetic),
  `feBlend` (16 modes), `feGaussianBlur`, `feMerge`, `feFlood`, `feDropShadow`, `feMorphology`, `feConvolveMatrix`,
  `feDiffuse/SpecularLighting` with distant / point / spot lights), `in` / `in2` / `result` wiring, `SourceGraphic` / `SourceAlpha`,
  `filterUnits` / `primitiveUnits`, filter region + primitive subregions (Blink's defaults; results cropped to subregion ∩ region),
  `color-interpolation-filters` (linearRGB default; CSS functions after a url() stage work in its space, like Chrome), `edgeMode`.
  Chrome's sampling is reproduced: displacement reads nearest, fractional offsets nearest with anti-aliased edges, feImage
  Mitchell-cubic when magnified, component transfer through 8-bit tables, lighting depth scaled with the zoom, the reference box is
  the element's visual overflow (not outlines). A url() naming no `<filter>` (or an empty one) is skipped, the rest of the list applies.
  Attributes may change every frame (MOTHLIGHT's fx): see costs below. `clip-path: url(#clipPath)` and `mask: url(#mask)` on HTML
  elements render the SVG clipPath / mask (luminance) over the border box.
- **SVG content**: filters on SVG elements (`<g filter="url(#f)">`) run on the CPU with the same primitives and semantics (the
  `<svg>` image is rasterised on the CPU); `clip-path="url(#)"` (clipPathUnits, clip-rule) and `mask="url(#)"` (maskUnits,
  maskContentUnits, luminance / alpha) on SVG elements. Gate: `dotnet run tools/check_dom_filter.cs` (every primitive at dpr 1 and 2,
  units / chains / references, SVG-internal filters / masks / clips, the real MOTHLIGHT desktop with its CRT + distortion vs Chrome,
  per-frame cost).
- **CSSOM**: `el.style.x = …` / `setProperty` are reflected by the `style` attribute (serialised lazily on read, like Blink).
  Values are serialised like Chrome (`Css/CssSerialize.cs`): colours → `rgb()` / `rgba()`, shortest numbers (`0.080` → `0.08`),
  `0` → `0px`, `rotate(0)` → `rotate(0deg)`, `", "` commas, shadow colour first, 4-side shorthands shortened, `flex` / `animation`
  expanded. `innerText` follows the spec (clipped and ellipsised text included, `<select>` options, fields / hidden text keep
  words apart). `cursor: auto` is the I-beam over selectable text and fields (`DOM.cursor`), `url()` cursors (PNG / SVG, hotspot).
  A mouse focus runs the focus handlers before the caret is placed: a handler's `select()` survives the click (event order =
  Chrome). Disabled controls use Chrome's UA colours. `<textarea>` soft-wraps like Chrome (pre-wrap + break-word) with its caret
  and selection on the wrapped lines.
- **Event loop**: after each listener of an event the browser dispatches (input, `selectionchange`, `toggle` …; `isTrusted`), when
  no other script is running, a microtask checkpoint runs (`queueMicrotask` + promise reactions — HTML "clean up after running
  script"): two click listeners see each other's microtasks in between; `el.click()` / `dispatchEvent` from code run their
  listeners back to back. `<details>` / `<summary>` toggle (+ `toggle` event); text fields fire `select`.
- **SVG + CSS**: `fill` / `stroke` / `stroke-width` / `stroke-dasharray` / `stroke-dashoffset` / `stroke-linecap` /
  `stroke-linejoin` / `opacity` / `transform` (+ `transform-box`) from CSS override presentation attributes (HUD rings),
  `pathLength`, `getTotalLength()`, typed SVG elements (`SVGCircleElement`, `SVGPathElement`, `SVGGElement`, …).
  `border-image` (9-slice from url / SVG / gradients, stretch / repeat / round), `background-clip: text` (gradient
  glyphs), `::-webkit-scrollbar` / `-thumb` / `-track` / `-corner` (width / height, colours, radius; the gutter comes out
  of the content box like Chrome), `border-radius` clipping on `<img>` for every `object-fit`.
- **Layout for MOTHLIGHT** (`Dom/Layout/**`, gate `tools/check_dom_layout.cs`, survey `docs/native/dom-coverage.md`): CSS
  tables as Blink's LayoutNG lays them out (anonymous boxes, auto / fixed columns, colspan / rowspan, row baselines,
  captions, `border-collapse` with collapsed-border painting, `border-spacing`, `<col>`, table HTML attributes); floats with
  line wrapping, `clear`, BFC roots beside floats, drop caps; `position: sticky` (incl. sticky `th`); `@container` size
  queries + `container-type`; multi-column (`columns`, `column-span: all`, `break-inside`, Blink's balancer);
  `-webkit-line-clamp`; `overflow-wrap: anywhere / break-word`; [dom-fixes] form controls stretch in grid / flex like Blink's
  (non-replaced for alignment), `<img width height>` are CSS size hints, replaced boxes with a % width / max-width are
  compressible (min-content contribution 0), % padding on shrink-to-fit boxes, an overflowing centred line starts at the
  start edge, `text-align: justify` (Blink's expansion opportunities), text-control widths per font (`size`, `cols`, number
  min / max digits; Blink's average-character rules measured on macOS Chrome); `::marker` (shape / text markers, inside / outside, ol
  `start` / `reversed`, `details` triangles) + CSS counters; `writing-mode: vertical-rl / vertical-lr` on orthogonal flow
  roots; `box-decoration-break: clone`; block-in-inline; abs-pos static position in flex containers; column flex
  containers flexing into their `min-height`; grid `align-items: baseline`; `ch` / `ex` from the element's font; an outer
  `<svg>`'s `width` / `height` attributes as CSS sizes; [scroll] `contain` (`layout` / `paint` / `size` / `inline-size` /
  `style`, `strict`, `content`: layout or paint containment makes the containing block of fixed boxes, a stacking context and
  a BFC; paint containment clips) — a fixed or absolute box takes the scroll offsets of the scrollers on its
  containing-block chain only (paint, `getBoundingClientRect`, hit tests, sticky, wheel chaining, `scrollIntoView`): a
  fixed box below a scrolled scroller stays on its containing block, as in Chrome (`tools/baselines/dom_fixes/fixedscroll`).
- **Not there**: `grid-template-areas`, closed `<details>` content laid out (Chrome: `content-visibility: hidden`), vertical flex / grid / table containers and upright CJK in vertical text,
  splitting a block between columns (multicol breaks between blocks / lines only), the validation bubble of an invalid
  form (the control is focused, the bubble is not drawn), file inputs (no picker: no File entries), `:invalid` / `:valid`,
  date / time inputs (text fields), `<iframe>` / `<video>`, right-to-left text shaping, `background-blend-mode`, custom `url()` cursors. Coverage surveys of a whole game (MOTHLIGHT): `docs/native/dom-coverage.md`
  (layout) and `docs/native/dom-coverage-paint.md` (paint / text / events).
- **Real web pages: `<webview>` [web-view]** (**docs/native/webview.md**, `BdvEngine.Web.WebView`): the platform's browser
  (macOS WKWebView, Windows WebView2) as a native view on the element's box, placed after every paint; later-painted game
  boxes stay on top (mask + click-through), faded / filtered / rotated frames show the page's snapshot. Navigation, title,
  loading, popups (`NewWindow`), JS dialogs (`Dialog`), `ExecuteJavaScript`, persistent cookies (`WebView.Settings.DataDirectory`),
  game shortcuts out of a focused page (`Settings.GameKeys`). No visible window (headless / hidden / selftests) = no page
  ever loads. Sketch `sketches/webview_demo.cs`; MOTHLIGHT's Veil uses it for the real web in free roam.

### Web platform coverage (what compiled TS finds)

The browser globals a TS game uses exist under their web names (`DOM.*` / `window.*`, and on `THREE` for three sketches);
`docs/tsnet/api-coverage.md` is the per-member survey of the four games. Beyond document / CSS / events / timers /
storage / Canvas2D / WebAudio:

| API | here |
|---|---|
| `indexedDB` (`IDBFactory/Database/Transaction/ObjectStore/Index/Cursor/Request/KeyRange`) | versions + `onupgradeneeded` / `onblocked` / `versionchange`, keyPath / autoIncrement / indexes (unique, multiEntry), get / getAll / getAllKeys / put / add / delete / clear / count / cursors, transactions with auto-commit, abort + rollback, structured clone of values (Map / Set / Date / typed arrays / cycles). Requests resolve in the DOM tick (tasks + microtasks in Chrome's order; gate: event logs identical to Chrome). Persisted to `~/.bdv-data/<project>/indexeddb/<db>/` (one file per record; `IDBFactory.directory` or `BDV_INDEXEDDB_DIR` override, `IDBFactory.persistent = false` keeps it in memory); a web page (tsnet web host) keeps it per origin next to its localStorage (`…/web-storage/<game>-<hash>/indexeddb/`, or `<file>.indexeddb/` beside a `BDV_LOCALSTORAGE` file), in memory under `--vt` unless `storage=1`. |
| `el.animate(keyframes, options)`, `Animation`, `document.timeline`, `el.getAnimations()` | Web Animations: keyframe arrays / property-indexed, offsets, per-keyframe easing, `duration / delay / endDelay / iterations / iterationStart / direction / fill / easing` (cubic-bezier, steps, linear), `play / pause / reverse / finish / cancel / commitStyles / persist / updatePlaybackRate`, `currentTime / startTime / playState / pending`, `finished` / `ready` promises, `onfinish / oncancel / onremove`, replace + auto-removal. Values within 1e-3 of Chrome. `getAnimations()` lists CSS transitions, then CSS animations (`CSSTransition` / `CSSAnimation`: `transitionProperty` / `animationName`, effect target + timing, pause / play / currentTime / finish / cancel drive the CSS animation; their effects have no keyframes list), then WAAPI ones; `composite: add` acts as replace. |
| `URL`, `URLSearchParams`, `location` | WHATWG parsing (special schemes, IPv4 / IPv6, percent-encoding, setters, live `searchParams`; no IDNA). `location.search` comes from the command line (`--key value` → `?key=value`, bare `--flag` → `flag=1`; `--query "a=1&b=2"` / `BDV_QUERY` verbatim). |
| `atob` / `btoa`, `TextEncoder` / `TextDecoder`, `structuredClone` | browser-exact (forgiving base64, UTF-8 / UTF-16 / windows-1252, `fatal`, `stream`). |
| `ResizeObserver` | content / border / device-pixel boxes, delivered after layout each DOM frame (depth loop simplified). |
| `el.requestPointerLock()`, `document.pointerLockElement`, `exitPointerLock()`, `pointerlockchange` | the engine's cursor lock: `movementX/Y` on the lock element, Escape releases (and is swallowed); no user-activation rule. |
| `new Image()`, `<template>` `.content`, `getContext('2d', { willReadFrequently })`, `matchMedia`, `EventListenerOptions` | as in the browser (`alpha: false` canvases keep their alpha channel). |
| `new Worker(url, { type: 'module' })` | `new JsWorker(Main, options)` — the module compiled to a C# entry (`BdvEngine.WebAudio`). |
| a whole page: `index.html` + its compiled module script | `BdvEngine.Web.WebApp.Run(new WebAppOptions { ProjectDir = dir, Entry = __Program.Init })`, or `TsnetRunner <gen> --web <dir> -- --shot x.png`: index.html → the document (styles, stylesheet links, Google Fonts mapped + reported), the browser's event loop on the engine clock (timers → rAF → `setAnimationLoop`, deterministic under `--fixed-dt`, uncaught errors printed with TS lines), the app's `new WebGLRenderer()` canvas as a real DOM `<canvas>` (CSS-sized, gets pointer / wheel / key events, painted in DOM order), `location.search` from the app's args minus engine flags, Vite URL rules (`WebApp.ResolveUrl`), `--input "30:click #start"` scripted input. `docs/tsnet/web-host.md`; gate `tools/check_webapp.cs`. |

### How it maps, and what it costs

Style, layout and paint are incremental: a text or custom-property change restyles only that element (a matched-properties
cache shares computed styles between siblings — up to 4,096 entries, the least recently used half dropped when full, so closed
pages' styles go [perf-mem]; class / id changes restyle only the descendants a selector can reach,
like Blink's invalidation sets), relayouts only up to the nearest out-of-flow root, and repaints only the paint units
that changed into a retained display list drawn with one instanced shader (GPU upload of the changed span only).
Composited layers (`opacity` groups, `filter: blur / drop-shadow`, `clip-path`) render offscreen and are **cached
until their content changes**; text in a `will-change: transform` layer whose scale animates rasterises at a coarse
scale instead of new glyphs every frame.

Composited like Chrome: a large blur (`filter: blur` / `drop-shadow`, σ > 4) runs at reduced resolution like Skia's; a
layer whose transform animates (CSS animation / transition, `will-change: transform`; ≥ 256² px, a leaf without
filters) is rastered once in its own space at a power-of-two scale and resampled through the moving transform every
frame; a root-level run of instances above a WebGL canvas that is expensive to draw (≥ 2.5× its bounds and ≥ 2 Mpx
saved, e.g. stacked full-screen gradients) is rastered once into an 8-bit layer and copied 1:1 while unchanged.
Decisions depend only on the display list, so incremental and full repaints draw the same pixels; cached rasters round
like Chrome's tiles (±1–2 levels against drawing directly). Quads are cut to their clip rect, square fills on whole
pixels skip coverage maths, alpha-0 instances are dropped, and anything under an opaque full-screen fill is skipped;
when the page's own background covers the window, the three.js window renderer skips its window copy (the DOM draws
the canvas). `BDV_DOM_EXACT=1` draws everything directly (A/B); `BDV_DOM_GPUTIME=1` prints the DOM pass's GPU time and
`BDV_DOM_LAYERLOG=1` the layer / raster reuse. Darker Below's title menu: the DOM pass went from ~10 ms of GPU (full-
resolution blurs of every filtered layer, every frame) to ~0.8–1.0 ms.

**Damage rects and the retained root raster [perf-dom]** (**docs/native/dom-damage.md**). Like Chrome (raster invalidation + damage-limited redraw), the DOM
redraws only what changed. Every display-list instance carries a content hash and the device rect it can write; a list built
from the previous one is compared gap by gap between its copied paint units (common prefix / suffix, then index by index),
and what changes without a new list is checked at submit: texture upload stamps (canvases, GPU canvases; an unstamped
texture every frame), mask rasters and SVG filter parameters of layers, static-run raster structure, leaf layers moved in the
layer atlas, and backdrop-filters, whose whole read area joins the damage it touches. A change inside a layer that spreads
pixels (blur / drop-shadow, SVG filter graphs, resampled transform layers) damages that layer's rect. When the page paints an
opaque full-target fill at root level (its own background — MOTHLIGHT's desktop), its image is kept in an RGBA8 root raster:
each frame only the ≤ 8 disjoint damage rects are redrawn into it (every root-level draw / composite under a scissor per rect,
draws touching no rect skipped; a static-run raster changed inside the damage is patched in place) and the raster is copied
1:1 onto the target. Pixels are exactly those of drawing everything (`check_dom` part 3 compares incremental with full
repaints, `sketches/dom_damage.cs`: every kind of change); damage over half the target, no opaque cover, or a viewport that is
not the whole target draws directly as before. Animated values that equal the shown ones (a hold between equal keyframes,
`steps()` between steps) change nothing (no restyle, repaint or SVG raster), and an opacity-only change of a composited
layer patches its composite alpha into a copy of the list (Chrome's compositor animation: no repaint of it or its parents).
Inline SVG: snapshots reuse unchanged elements' nodes, so a CSS-animated element re-rasters only its old + new paint bounds
of the `<svg>` canvas (clipped, the rest culled), and SVG-content filter results are kept while their element, filter,
transform and inherited paint are unchanged. `BDV_DOM_NORETAIN=1` (no root raster), `BDV_DOM_SVGFULL=1` (whole SVG
re-raster), `BDV_DOM_SVGFILTER_NOCACHE=1` for A/B; `BDV_DOM_DAMAGELOG=1` prints the damage every 120 frames; with
`BDV_GPU_PASSES=1` the DOM's passes are labelled (`dom: root`, `dom: group raster`, `dom: layer`, `dom: root copy` …).
Measured (MOTHLIGHT, dpr 2, 3200×1800, uncapped `--bench`, GPU median ms / render-thread CPU ms per frame, before → after;
2026-12-02): 8 windows 24.7 → 2.3 GPU (p95 51.6 → 24.1), 8.7 → 2.8 CPU, paced 43.3 → 58.6 fps (Chrome 60); Hive 10.9 → 0.2
GPU; Hearthsearch home 8.0 → 0.9 GPU, 7.2 → 1.9 CPU; Veil page 2.8 → 0.5 GPU; title DOM render 59 → 5.4 ms (logo SVG filter
kept), 53 → 1.8 MB allocated a frame. Costs: the root raster (23 MB at 3200×1800) and its 1:1 copy (~0.45 ms GPU) on frames
where nothing changed. [perf-pace] Full-screen overlays at the end of the list that keep changing (film grain, vignette) are
drawn over a copy of the raster of everything under them (the overlay cut, docs/native/dom-damage.md): a moving grain no
longer redraws the whole page in a burst every few frames (paced Veil: 137 → 2 frames over 20 ms per 10 s).
[lx-damage] A stacking context isolated only for its `mix-blend-mode` children ends its offscreen group after the last
blending child; what paints after it is drawn over the composited group (same picture, ±1 rounding). Cost to know: an
isolated group is re-rendered whole when anything inside it changes — keep blending elements low in their stacking
context, and a GPU canvas that shows a still picture should not present every frame (it is new content each time).

**Composited scrolling [scroll]** (**docs/native/dom-damage.md**, `Painter.Nodes.cs`, `DomGpu.Tiles.cs`). Like Chrome's
property trees and scrolling-contents layers:
- **Nodes.** A scroller that can scroll (under a unit-scale axis-aligned layer) and a sticky box each own a translation
  node. Their content is painted in node space, and a scroll or sticky move only changes the node's offset: no repaint.
  The moved instances get their device form again, and the node's clip is the damage.
- **Tiles.** DomGpu rasters the node's root-level runs into 1024×512 device-px tiles in node space and composites the
  visible tiles 1:1 at the offset. Exposed tiles are rastered within 256 px of view; tiles past 512 px are freed. Changed
  instances are patched in place under a scissor.
- **Drawn directly.** Animating instances and unstamped textures are drawn directly, clipped to the node. A scroller's
  styled scrollbars are re-emitted in place when only the offset changed.
- **Lifting.** Content between direct draws joins the node's latest run when it touches nothing drawn after that run
  (Chrome's squashing overlap test). A split stays for 600 submits, so phase-dependent overlaps don't re-raster tile sets.
- **Exact.** A node box clipped from outside its node makes the node bad (rebuilt without it). Layer / backdrop rects of
  node boxes stay device-space and repaint when the node moves. Hit tests add the offset.
- **Input.** Every scroll enters through `Geometry.SetScroll`: wheel, `scrollTop` / `scrollTo` / `scrollBy` /
  `scrollIntoView`, and app key handlers. The engine has no default keyboard scrolling and no scrollbar drag yet.
- **Animated-transform text.** Text under an animating transform rasters at quarter-octave scale with scaled quads, as
  under `will-change: transform`. Before, exact-size glyphs filled the glyph atlas about once a second on Glimmer's lobby
  (every tile and glyph re-rastered: 30–100 ms hitches).
- **Switches.** `BDV_DOM_NOSCROLLCOMP=1` turns it all off (`Painter.NoScrollComp` at run time). Also `BDV_DOM_NOLIFT=1`,
  `BDV_DOM_TILEFRESH=1`, `BDV_DOM_ANIMTEXTEXACT=1`, and the debug `BDV_DOM_NODELOG` / `RUNLOG` / `OPSDUMP=frame` /
  `GLYPHMISSLOG`.
- **Gate.** `check_dom` part 3 renders `sketches/dom_scroll.cs` mid-scroll at frames 37 / 75 / 145, dpr 2. The page has
  a sticky header and panel, animating badges, a nested scroller, a backdrop bar and styled scrollbars, and is resized
  mid-scroll. Incremental must equal `FULLPAINT` exactly, and be within ≤ 2 levels of `NOSCROLLCOMP` (the tiles are RGBA8
  intermediates).
- **Measured** (MOTHLIGHT live host, dpr 2, 120 Hz, 12 px a frame, before = same build with `NOSCROLLCOMP`, frame p50 /
  p90 / GPU p50 ms): Glimmer lobby 15.7 / 17.6 / 15.8 → 9.6 / 12.6 / 2.7; Pinebank checking 14.3 / 16.1 / 13.0 →
  9.2 / 12.2 / 2.5; slot game p90 20.2 → 12.7. Cost to know: on idle frames the runs' tiles are composited under the
  damage of animating items (the lobby: 10 runs, about +0.9 ms GPU, frame times unchanged).

SVG filter graphs (`filter: url(#f)`, [dom-filter], **docs/native/dom-svg-filters.md**) run as generated GPU passes: one fused
fragment shader per materialised node (MOTHLIGHT's desk distortion = 2 passes, its CRT = displacement + blur + 1), parameters
in uniforms (an attribute change never compiles), feImage rasters / noise / LUTs cached; the layer keeps its unfiltered source,
so an attribute animation re-runs only the graph. A filter-graph layer whose content changes re-renders it with its static runs
as retained rasters (one copy each). MOTHLIGHT's CRT + desk distortion animated every frame at 1600×900: 2.1–2.3 ms a frame
at dpr 1, 7.6–8.9 ms at dpr 2 (Chrome on the same machine: 11.7–12.8 ms per drawn frame), no garbage, no new programs. SVG content's own
filters run on the CPU while the `<svg>` rasterises (cached as a texture until it changes; [perf-dom] filter, clip-path and
mask results kept per element, and a change re-rasters only the changed part of the `<svg>` — see Damage rects above).

A 2D `<canvas>` is a CPU raster uploaded when it changes (only the rows drawn since the last upload) — until it is at least
256² and redrawn frame after frame: then it switches to the **GPU raster** [perf-canvas] (*Canvas 2D → GPU raster*, Chrome's
accelerated canvas): its drawing calls render on the GPU into a render texture the DOM samples like a GPU canvas (no CPU
raster, no upload). MOTHLIGHT's 2400×1350 title key art: 88 ms → 0.4–0.5 ms of CPU a frame (recording + flush), 13 MB less
upload a frame. `canvas.Accelerated` / `BDV_CANVAS_GPURASTER=0` / `BDV_CANVAS_GPU_LOG=1` control and show it.

Measured (Release, M4, a busy shared machine — take the medians): `sketches/dom_perf.cs` 2.4k elements with 40 text /
CSS-var changes and layer toggles a frame: median 1.1–1.5 ms per frame for style + layout + paint + GPU submit. The real
Delvehold UI port (`src/Examples/Delvehold`, `--view port_ui --perf 600 --live 1`): HUD 760 elements 0.35–0.6 ms avg,
HUD + a 1.2k-element window 0.56 ms avg (p95 1.2 ms). A window opening 300 new elements costs one frame of ~5 ms
layout + paint plus its first glyph rasters. `BDV_DOM_PROF=1` prints per-section timings (`DOM.ProfReport(frames)`);
add `BDV_DOM_SPIKE=4` to print the sections of every frame slower than 4 ms. `DOM.debugLayout(el)` dumps a box subtree.

Glyphs ([perf-text], `Dom/Paint/GlyphJobs.cs`, `Graphics/Canvas/Canvas2D.GlyphMask.cs`) rasterise off the main thread and are
never a frame late: a new glyph's atlas slot is reserved during the paint walk (its box from the glyph header, cached per glyph),
its outline is read and filled on `bdv-glyph-*` worker threads (half the cores, 1–6) while painting goes on, and the DOM's GPU
pass — the first thing that samples the atlas — runs the glyphs still queued itself, waits for the ones being filled (a glyph a
worker has held for 0.25 ms — its thread preempted — is filled again here, first result wins) and uploads the new glyphs with
one texture update per atlas shelf. The fill writes coverage straight into an A8 mask with the engine's own copy of the text
scan converter (`GlyphScan`: `Scan.FillPathText` operation for operation — no RGBA scratch canvas, no lock, no per-glyph
garbage); masks are byte-identical to the old main-thread path (85 120 glyph / size / style / quarter-pixel cases,
`Canvas2D.GlyphMaskSelfTest`; MOTHLIGHT shots and a 112-size stress page identical at dpr 1 and 2); the engine UI's
`GlyphCache` (MALLEUS / `Gui` text) fills through the same converter. **Tiered JIT**: rare but hot
code (glyph raster, the stroker, OpenType shaping) stayed unoptimised tier-0 code for many seconds of a game's life — .NET
postpones tier-up while new methods keep being compiled, and a glyph routine called a few times a second never qualifies — so a
23 px glyph cost 5–15 ms of CPU in MOTHLIGHT instead of ~60 µs (`DOTNET_TieredCompilation=0` made them vanish; no GC, no page
faults). Those paths carry `[MethodImpl(AggressiveOptimization)]` (optimised from the first call); use it for any rarely-called
heavy routine. MOTHLIGHT, paced 60 Hz, main-thread glyph time per frame (10 s windows): before, a frame of 23–36 ms of glyph
raster every window (idle, Murmur, Veil); now worst 0.3–2.8 ms, none over 4 ms (8 windows: 7.8 → 0.8 ms). Opt-in prewarm
(`BDV_GLYPH_PREWARM=1`): a face / size / style that keeps needing new glyphs (3 frames) queues its printable-ASCII glyphs at all
four quarter-pixel positions for the workers' idle time (≤ 64 device px, ≤ 8 MB) — off by default: it measured no gain once
glyphs fill on workers. A/B switches: `BDV_GLYPH_LEGACY=1` (the old path: rasterised and uploaded per glyph on the main thread),
`BDV_GLYPH_ASYNC=0` (filled on the main thread); `BDV_GLYPH_STATS=1` (or `BDV_DOM_PROF=1`) prints at exit
the main-thread glyph time per frame over the last 10 s and the counters; `BDV_DOM_SPIKE` logs fills over 1 ms with the filling
thread's CPU / system time. Web fonts decode on the first use of a face (a 25 KB WOFF2: ~1 ms; MOTHLIGHT's 55 @fontsource rules
load only the 10–20 faces its text needs). A selection change re-walks the selected range once (the text nodes it covers) and repaints only the text boxes whose
highlight changed; a blend layer costs one copy of the target under it per frame (it is never cached as a resampled raster).
`sketches/dom_text.cs -- --page x.html [--rects] [--scenario selection|api]` + `tools/baselines/dom_text/probe_text.mjs` (serves
the repo root to Chrome, so `<link>`ed fonts load the same files) is the parity loop for text pages.

Parity loop: `sketches/dom_page.cs -- --page some.html --rects` renders a static page (its `<style>` + `<body>`) and
prints `getBoundingClientRect` of every `id`; `tools/baselines/dom/probe.mjs` does the same in Chrome — diff the two.

Gate: `dotnet run tools/check_dom.cs` (web API values, 8 pages + the Delvehold UI vs Chrome, incremental = full repaint,
per-frame cost).

### GPU canvas — a `<canvas>` that shows a GPU texture (`canvas.getGpuContext()`) [dom-gpu]

What a WebGL canvas is in the browser: render into the canvas' drawing buffer with the engine's GPU API (`FullscreenPass`,
`RenderTexture` chains, `Gfx.Ctx` draws) and the DOM paints that texture itself — no readback, no upload — wherever the canvas
sits in paint order, with everything CSS does to a canvas: size, `object-fit` / `object-position`, `border-radius`, `opacity`,
transforms, `filter`, `mix-blend-mode`, z-index, cached layers.

```csharp
var el = (HTMLCanvasElement)document.createElement("canvas");
el.width = 960; el.height = 540;                 // the drawing buffer (attributes); CSS sizes the element
var gpu = el.getGpuContext();                    // ≈ getContext('webgl', { alpha: true, premultipliedAlpha: true })
fx.Set("uTime", t).Draw(gpu.target);             // every frame: shows this frame, nothing else to call
// components: Canvas(new() { Ref = r, Width = 960, Height = 540 }) + UseLayoutEffect(() => g = r.Current!.getGpuContext(), [])
```

| API | |
|---|---|
| `canvas.getGpuContext(GpuCanvasOptions? o)` | the context (created once; later calls return it). `o.format` = drawing-buffer storage (`Rgba8` default, `Rgba16f` / `Rgba32f`), `o.alpha` (false = opaque), `o.premultipliedAlpha` (false = straight colour, premultiplied on the GPU when it changes) |
| `gpu.target` | the drawing buffer: a `RenderTexture` of `canvas.width × canvas.height`, row 0 = the bottom (`gl_FragCoord`, like WebGL), premultiplied. Created on first use; setting `width` / `height` (property or attribute) reallocates it, cleared. `FullscreenPass.Draw` / `Clear` into it mark it changed by themselves (`RenderTexture.ContentVersion`); after other draws into `target.Fbo` call `gpu.present()` |
| `gpu.setTexture(RenderTexture)` / `setTexture(Texture, TextureRows)` | show another texture, no copy (the canvas takes its size). A render texture's changes are tracked; a plain `Texture` is drawn live every frame and never kept in a cached layer. `TextureRows.TopDown` for image / canvas textures. A float texture through an `Rgba8` canvas is converted on the GPU (clamped, rounded: what an RGBA8 drawing buffer holds) when it changes |
| `gpu.snapshot()`, `canvas.toDataURL()`, `ctx2d.drawImage(gpuCanvas, …)` | read back now (blocking): screenshots, thumbnails — not per frame |
| `gpu.Dispose()`, `canvas.gpuContext`, `drawingBufferWidth/Height` | release the GPU memory; the context or null; the buffer size |

How it maps: the canvas paints one image instance whose texture is the drawing buffer (1:1 on whole device pixels → exact
texel copies, scaled → bilinear like Chrome's canvas scaling, `image-rendering: pixelated` → nearest; `alpha: false` = the
texture over black). The texture's content stamp follows `ContentVersion`, so a cached layer holding the canvas (an opacity
group, a filter) is redrawn only when the content changed. `canvas.width = …` reflects to the `width` attribute (outerHTML,
`canvas[width]`), like Chrome. A canvas with a GPU context is an ordinary element for input (`isWebGLSurface` stays false).

Costs (M4, `sketches/dom_gpu_canvas.cs --mode perf`, six animated 960×540 canvases stacked at 1600×900): no readback and no upload per frame;
CPU of the canvases' content passes + the DOM per frame 0.08 ms (WebGPU) / 0.34 ms (GL), GPU from the first content pass to
the end of the DOM pass 0.24 ms (min) / 2.6 ms — the readback path it replaces (read each drawing buffer back into a 2D canvas, the
DOM uploads it again) paid 6 readbacks a frame, 69–94 ms of CPU and 69–86 ms of GPU span (Release).
Memory: the drawing buffer only (Chrome: a double-buffered drawing buffer per WebGL canvas); a conversion copy only for straight
alpha or a float texture shown through an 8-bit canvas. Gate: `dotnet run tools/check_dom_gpu_canvas.cs` (16 cases — every GPU
canvas cell equal to the same page with 2D canvases holding the same pixels, pixel for pixel; orientation; 0 readbacks per
frame; drawImage / toDataURL; WebGPU == GL; the full-screen-pass latency of *Render textures and full-screen passes*). The
same 16 cells drawn by real WebGL canvases in Chrome (`mothlight/scripts/port/dom-gpu/chrome_canvas.mjs`): mean |Δ| 0.23.
MOTHLIGHT's fx layer and apparitions shown through GPU canvases instead of the readback copy: the same pixels (fx-lab, the fx
view, the apparition gallery and the demon face vs Chrome give exactly the readback path's numbers; demon face GPU canvas ==
readback, max |Δ| 0). docs/native/gpucanvas.md has the design and the latency investigation.

### Components (Preact in C#) — **docs/native/components.md**

`BdvEngine.Dom.Components` is Preact for C#: function components with hooks, class components with lifecycle and error
boundaries, keyed lists, context, memo, portals, rendered onto this DOM. The reconciler is a line-by-line port of Preact
10.29 (matching, moves, unmount order, effect timing), so a TSX file ports to a C# file of the same shape and behaves the
same — the gate replays Preact scenarios in Chrome and compares every render / effect / cleanup line.

```csharp
using BdvEngine.Dom.Components;
using static BdvEngine.Dom.Components.Html;     // Div, Span, A, Input, SvgPath …, C, Frag, Portal, Memo, Render, Flush
using static BdvEngine.Dom.Components.Hooks;    // UseState, UseEffect, UseLayoutEffect, UseRef, UseMemo, UseContext, UseStore …

static VNode Counter(CounterProps p)
{
    var (n, setN) = UseState(0);
    UseEffect(() => { var id = setInterval(() => setN.Update(x => x + 1), 1000); return () => clearInterval(id); }, []);
    return Div(new() { Class = "counter" + (n > 9 ? " big" : ""), Style = new() { Width = 120 }, OnClick = _ => setN(0) },
        B(p.Label), " ", n,
        n > 9 ? Span(new() { Class = "hint" }, "click to reset") : null,
        Ul(p.Items.Select(it => Li(new() { Key = it.Id }, it.Name))));
}
Render(C(Counter, new CounterProps { Label = "Ticks", Items = items }), document.getElementById("root")!);
```

| Preact / JSX | C# |
|---|---|
| `<div class="a" onClick={() => …}>…</div>` | `Div(new() { Class = "a", OnClick = _ => … }, …)` (every HTML tag; SVG as `Svg`, `SvgPath`, `SvgCircle` …; `El("tag", …)`) |
| `style={{ width: 80, '--x': v }}` / `style="…"` | `Style = new() { Width = 80, ["--x"] = v }` (numbers → px like Preact) / `Style = "…"` |
| `data-hid={id}`, `aria-label`, `stroke-width` | `["data-hid"] = id`, `["aria-label"] = "…"`, `StrokeWidth = 1.8` |
| `<Comp a={1}>kids</Comp>`, `key={id}` | `C(Comp, new CompProps { A = 1 }, kids)` (props `: IChildren`), `.WithKey(id)`; elements `Key = id` |
| `useState` / `setN(n => n + 1)` / `useRef` / `useEffect(fn, [a])` | `var (n, setN) = UseState(0)` / `setN.Update(n => n + 1)` / `UseRef<HTMLDivElement>()` / `UseEffect(fn, [a])` |
| `{cond && <X/>}` / `{list.map(…)}` / `<>…</>` | `cond ? X(…) : null` / `list.Select(…)` / `Frag(…)` |
| `class X extends Component` / `componentDidCatch` | `class X : Component<TProps, TState>` / `override ComponentDidCatch` (error boundary); `C<X>(props, kids)` |
| `createContext` / `memo` / `createPortal` / `render` | `CreateContext(v)` + `ctx.Provider(v, …)` + `UseContext(ctx)` / `Memo<P>(Comp)` / `Portal(el, …)` / `Render(vnode, el)` |

Timing is Preact's: state changes re-render in a microtask (the DOM's microtask checkpoint after each listener of an input
event, so before the next listener; at the latest just before the DOM paints), layout effects in the commit, effects after the next frame; `Flush()` runs it
all synchronously (tests). Errors go to the nearest error boundary, else they are logged with the component stack
(`Html.OnError`) and rendering carries on. `Html.DevTools` maps elements back to their component and props.

Costs (Release, M4, same trees as Preact 10.29 in Chrome; `sketches/dom_components_perf.cs` vs
`mothlight/scripts/port/dom-ui/perf.js`; median per update, best of 3 runs on both sides), render alone / with style + layout:

| | C# components | Preact in Chrome |
|---|---|---|
| 2,000-row keyed list, every row's text changes | 0.38 / 2.3–2.4 ms | 0.76 / 5.3 ms |
| same list, one row changes | 0.35 / 0.37–0.40 ms | 0.58 / 0.56 ms |
| 100 keyed component rows reversed / shuffled | 0.14–0.15 / 0.19–0.20 ms | 0.09–0.10 / 0.48–0.50 ms |
| 434-element window, 100 components, one clock changes (10 Hz) | 0.060 / 0.066 ms | 0.09 / 0.10 ms |
| mount 2,000 rows (create / destroy loop, GC included) | 1.57–1.74 / 8.2–9.8 ms | 1.97 / 6.9 ms |

The reconciler allocates nothing on a re-render (0 KB for 434 unchanged elements); the garbage is the VNodes the render
returns (~1 KB per row-sized component), as in Preact. Mounting is within ~0.1–0.2 ms of hand-written DOM code for the
same 2,000 rows (1.45–1.52 ms): text children are kept as their DOM nodes (no fiber each), diff scratch is pooled, and an
element subtree without components or refs unmounts in one step; the style + layout of 2,000 new elements is the engine's. `Memo`, `ShouldComponentUpdate`, the hooks' equal-state bail-out
and returning the same VNode object skip whole subtrees.

Worked examples (`sketches/dom_components.cs`, TS and C# side by side): `src/kernel/ui.tsx`, `src/content/sites-c/
lastseen.tsx` (the whole site), `src/content/tumbler/` (Tumbler + Relay) — with the game's CSS unchanged, the DOM they
produce is identical to Preact's in all five scenes (1,641 canonical lines); pixels vs Chrome (the game's web fonts on
both sides): Tumbler + Relay 0.99 mean |Δ|, LAST SEEN /found 1.37, LAST SEEN banner + nav 1.61, `ui.tsx` widgets 0.66.
Still waiting on layout: LAST SEEN's tear-off tabs (`writing-mode: vertical-rl`) and `ui.tsx`'s Table (tables).

Gate: `dotnet run tools/check_dom_components.cs` (semantics vs Preact in Chrome, the examples' DOM and pixels, perf).

---

## Terminal — PTY, xterm emulator, `TerminalView` (`BdvEngine.Terminal`) — **docs/native/terminal.md** [lx-term]

Run a real program on a pseudo-terminal and show it in the DOM like a real terminal: Claude Code, vim, less, htop, zsh
render and take input exactly as in iTerm / xfce4-terminal. Or drive the same screen model with a game's own fake shell.

```csharp
using BdvEngine.Terminal;
var term = new TerminalEmulator(80, 24, scrollback: 5000);
var pty = Pty.Spawn(new PtyOptions { File = "zsh", Args = ["-f"], Cwd = dir, Cols = term.Cols, Rows = term.Rows });
pty.Data += b => term.Feed(b);                  // output → screen (main thread, one batch per frame)
term.Data += b => pty.Write(b);                 // keys / paste / mouse / query replies → program
term.Resized += (c, r) => pty.Resize(c, r);     // the view fits cols × rows to its CSS box → SIGWINCH
pty.Exited += code => pty.Dispose();            // after all output; Dispose = SIGHUP group, SIGKILL after 1 s, reaped
Render(C(TerminalView, new TerminalViewProps { Terminal = term, Class = "term", FontSize = 13, AutoFocus = true }), host);
```

- **Pty** (macOS / Linux; Windows ConPTY untested): `posix_spawn` + `POSIX_SPAWN_SETSID`, the slave as fd 0/1/2 and the
  controlling tty (job control, Ctrl+C, SIGWINCH work; on macOS through a `/bin/sh` trampoline, as node-pty's spawn-helper),
  all signals back to default, `TERM=xterm-256color COLORTERM=truecolor`, other terminals' identity variables removed.
  Reader / writer / waiter threads; `Write` never blocks; exit code (128 + signal); no zombies or fd leaks.
  `Pty.FindOnPath(name, path, extraDirs)`.
- **TerminalEmulator**: VT500 parser over UTF-8; SGR (bold, dim, italic, 5 underline styles + colour, blink, inverse,
  invisible, strike, overline, 16 / 256 / truecolor); cursor + save/restore; ED / EL / ECH / ICH / DCH / IL / DL / SU / SD / REP;
  scroll regions, origin mode, autowrap with pending wrap, tabs; alt screen 47 / 1047 / 1049; DECCKM / DECKPAM; bracketed paste;
  focus; mouse 9 / 1000 / 1002 / 1003 + 1005 / 1006 / 1015 / 1016; DECSCUSR; **synchronized output 2026**; OSC 0/1/2/4/7/8/9/
  10/11/12/52/104/110–112/777; DA1 / DA2 / DA3 / DSR / CPR / DECRQM / DECRQSS / XTVERSION / XTGETTCAP / XTWINOPS replies (kitty
  keyboard query: no answer = not supported); wide characters, emoji, ZWJ / VS16 / skin tone / flag clusters; scrollback ring
  (no allocation per line); reflow on resize. Key / paste / mouse / focus encoding (`EncodeKey`, `Paste`, `MouseReport`).
  ~170 MB/s of coloured output.
- **TerminalView** (component): GPU-drawn (`TerminalRenderer`: cell texture + glyph atlas + one full-screen pass; only
  changed rows upload; idle = nothing drawn), sharp at any CSS transform / dpr, box drawing and block elements drawn to fill
  the cell, colour emoji, cursor shapes + blink, selection (word / line / block) + copy / paste, scrollback wheel, mouse
  reports; focused, it makes `DOM.wantsKeyboard` true (game hotkeys stand down) and the keys it takes don't bubble.
  Props: `Terminal`, `Class`, `Style`, `Theme` (`TerminalTheme`), `FontFamily`, `FontSize`, `LineHeight`, `Padding`,
  `CursorShape`, `CursorBlink`, `AutoFocus`, `CopyOnSelect`, `OnResize`, `OnKey`, `OnLinkClick`, `Handle`.

Dev sketch: `dotnet run sketches/terminal.cs [-- --cmd "vim -u NONE" --keys "60:ihello<Esc>" --shot out.png]`.
Gate: `dotnet run tools/check_terminal.cs`.

---

## Game UI (styled boxes, game widgets, drag & drop)

**[malleus-hud] Browser-parity CSS** (calc / vw, per-side cascade, the font shorthand, inline boxes, normal flow for mixed
content, floats, replaced elements, gradients, pseudo-elements, transforms / filters / masks in nesting offscreen layers,
stacking contexts, dashed borders, `visibility`, keyframes / transitions, pointer-down & wheel bubbling): **docs/native/hud.md**
(gate `dotnet run tools/check_css_hud.cs`).
**[wyrdmark-ui]** CSS `border-image` (+ longhands, `fill`), `background-clip`, the `background-size` longhand on url() layers,
`@font-face unicode-range` (Gui + Canvas2D text) and the `Engine.Hud` screen-space pass for module UIs: docs/native/hud.md "The
WYRDMARK skin" (gate `dotnet run tools/check_css_wm.cs`).

Build a game UI the way you'd build it in HTML/CSS: **`Box` is a `<div>`** with CSS-like style
(gradients, borders, radii, shadows, glows, nine-slice images, padding, flex/grid layout, text
styling) and DOM-like events. On top sit ready game widgets: inventory grid, equipment slots, bars
with lagging damage, cooldown wedges, compass, damage numbers, toasts, kill feed, modals, tabs.
Everything draws through one SDF shader in strict painter's order — a full HUD + inventory is
**~8 draw calls and < 0.5 ms CPU**, crisp at any DPI.

```csharp
#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
using BdvEngine; using BdvEngine.Gui;
var ui = new Root();
Sketch.Run(
    setup: w =>
    {
        ui.ScaleMode = CanvasScaleMode.ScaleWithScreenSize;   // design at 1600×900, scale to the window
        Fonts.Load("display", "Luminari");  Fonts.Load("body", "Avenir Next");  Fonts.Load("body", "Avenir Next", 700);
        UiTheme.DisplayFont = "display"; UiTheme.BodyFont = "body";
        ui.Styles.AddCss(UiTheme.DarkFantasyCss);              // .panel .title .btn .primary .divider ...
        var panel = ui.Add(new Box().Class("panel").At(Anchor.TopRight, -20, 20).W(320));
        panel.Add(new Box("Inventory").Class("title"));
        panel.Add(new UiButton("Close").OnClick(() => panel.Visible = false));
    },
    update: (w, dt) => ui.Update(w, dt),    // live input, screen space
    hud:    w => ui.Render(w));             // the HUD pass: never tonemapped, always on top
```

`ui.Update(w, dt)` / `ui.Render(w)` work for 2D and 3D games alike (window pixels, whatever the
camera does). Classic 2D games that render UI from `Render(shader)` keep using
`Update(camera, vw, vh)` / `Render(camera, vw, vh)`.

### Box: style in code or CSS

```csharp
var card = new Box()
    .Css("layout: column; gap: 8px; padding: 14px; border-radius: 6px;" +
         "background: linear-gradient(180deg, #241b14, #0f0b08); border: 1px solid #6b5230;" +
         "box-shadow: 0 12px 32px rgba(0,0,0,.6), inset 0 0 18px rgba(201,161,74,.18)")
    .Hover("border-color: #e0c070; box-shadow: 0 0 14px rgba(224,192,112,.4)")
    .Transition(0.12f);
// same thing, fluent:
new Box().Column(8).Pad(14).Radius(6).Gradient(180, a, b).Border(1, c).Shadow(0, 12, 32, black).InnerGlow(gold, 18);
```

**Layout:** `.Row(gap)`, `.Column(gap)`, `.Grid(cols, gap)` (or `grid-template-columns: 64px 1fr 2fr`),
`.Stack()` (children layered), default *absolute* (children use X/Y/anchors as before).
`.Justify(...)`, `.Align(...)`, `.AlignSelf(...)`, `.Grow(n)` (CSS `flex: n`), `.WrapItems()`,
`.Pad(...)`, `.Margin(...)`, `.Size(w, h)`, `.W(...)`, `.H(...)` (px, `Sizing.Percent`, `Sizing.Flex`,
`Sizing.Auto`), `.MinSize/.MaxSize`, `.Absolute()` (out of flow), `.Scroll()` / `.Clip()`.
A box with no size **sizes to its content** (text + padding, or its children).

**Visuals:** `background` (colour, `linear-gradient(angle|to side, …)`, `radial-gradient([circle] [at x% y%], …)`,
up to 3 stops), `border`, `border-radius` (4 corners), `box-shadow` (lists, `inset`), `glow` /
`inner-glow` shorthands, `outline` + `outline-offset`, `opacity` (cascades), `transform: scale() translate() rotate()`
(scale applies to the whole subtree), `filter: grayscale(1)`, `transition: .15s`.
Images: `.Image(tex, ImageFit.Contain|Cover|Stretch|Center)`, `.NineSlice(tex, insets, scale)`, `.Uv(...)`.

**Text** (inherits like CSS): `font-family`, `font-size`, `font-weight` (synthetic bold when the face
has no bold cut), `color`, `letter-spacing`, `line-height`, `text-transform`, `text-align`,
`vertical-align`, `white-space: nowrap`, `text-overflow: ellipsis`, `-webkit-line-clamp`,
`text-shadow` (a second 0-offset shadow becomes a glow), `-webkit-text-stroke` (outline), `rich: true`:
`"Deal <c=#ff8800>fire</c> damage <b>now</b>"` (`<color=…>`, `<b>`, `<font=name>`).

**Also:** `display: inline / inline-block / inline-flex / none / flow-root`, `margin: auto`, `z-index`,
`isolation`, `position: absolute|relative` + `left/top/right/bottom/inset`, `font-style`, scrollbar styling —
see *Layout* and *Scrollbars* below.

**States:** `:hover :active :focus :disabled :selected :drop-ok :drop-bad` — in CSS rules, or
`.Hover(css)`, `.Pressed(css)`, `.WhenSelected(css)`, `.WhenDisabled(css)`… `:hover` applies to every
ancestor of the hovered element, as in CSS. `box.Enabled = false` → `:disabled`, clicks swallowed.

### Stylesheets

```csharp
ui.Styles.AddCss(@"
  .slot { border: 1px solid #4a3c2a }  .slot:hover { border-color: #d6b26a }
  .panel .title { color: #e7c886 }                 /* descendant */
  .list > .row:nth-child(odd) { background: #ffffff08 }
  .tab + .tab { margin-left: 2px }  .row ~ .end { opacity: .6 }
  Box.btn.primary:hover:not(:disabled) { glow: 14px #f0905a80 }
  .row:hover .icon { color: #fff }                 /* pseudo-class on ANY compound */
  .danger { color: #ff5040 !important }
  .kid { border-color: inherit; color: initial }");
ui.Styles.LoadCss("ui/theme.css", watch: true);       // edit + save → applies live
ui.Styles.Standard = true;                             // CSS cascade + flex-shrink defaults (opt-in)
box.ClassList.Add("on"); box.ClassList.Toggle("open", isOpen);   // restyles dependents next frame
box.TagName = "button";                                // match HTML-like type selectors instead of the C# type
```

**Selectors:** type (`Box`, `UiButton`… or `TagName`), `.class`, `#name` (`Element.Name`), `*`, compounds
(`Box.panel.big`), combinators ` ` `>` `+` `~`, pseudo-classes `:hover :active :focus :disabled :enabled
:selected :drop-ok :drop-bad :first-child :last-child :only-child :empty :nth-child(an+b|odd|even)
:nth-last-child() :not(list)` on any compound; comma lists. Pseudo-elements and attribute selectors are
reported once and skipped. `Selector.Parse(".a > .b:hover", out _)` is the parser/matcher for your own CSS
engines (`sel.Matches(element)`, `sel.Specificity`, `sel.IndexKey`).

**Cascade:** `!important` declarations win (author, then inline `!important`). For the rest, two orders:
- default (*legacy*, so existing UIs look the same): widget default < rules by specificity without
  pseudo-classes (type < class — in the element's class order — < `#name`) < inline `Style`, then the same
  layers' state rules (so `:hover` beats inline);
- `Styles.CssCascade = true` / `Standard = true` / `@ui standard;` in a sheet: the CSS cascade — widget
  defaults are the user-agent origin, author rules sort by full specificity (pseudo-classes count) then
  source order, inline style beats them.

**Inheritance:** color, font-family/size/weight/style, letter-spacing, line-height, text-transform,
text-align, white-space, text-shadow, -webkit-text-stroke and rich inherit; every property accepts
`inherit`, `initial`, `unset` (`border-color: inherit`, `color: initial`).

**Cost:** rules are indexed by the rightmost compound and matches are cached per element; a box re-matches
only when the sheet, its classes / name / tag, its ancestors' classes (descendant rules), its position
(structural rules) or an earlier sibling's classes (`+ ~`) change. Hover / press / focus re-check only the
cached candidates. 1,000 boxes × 128 rules: no re-matching while static, one row's class change re-matches
66 boxes, ~1.2× the frame cost of plain class rules (`tools/check_css.cs`). `box.MatchedRules` lists the rules
that apply (inspectors).

### Layout: flow, auto margins, z-index, positioning

```csharp
// inline formatting context: inline-blocks + inline text runs fill lines that wrap
var tags = ui.Add(new Box().Css("width: 300px; line-height: 1.4"));
tags.Add(new Box("Loot: ").Css("display: inline"));
tags.Add(new Box().Css("display: inline-block; width: 24px; height: 24px; vertical-align: middle").Image(icon));
tags.Add(new Box("a long run of text that wraps with its neighbours").Css("display: inline; color: #ffcf60"));
// auto margins take free space before justify-content does
row.Add(new Box("Close").Css("margin-left: auto"));      column.Add(card.Css("margin: 0 auto"));
// z-index: paint AND hit order; a z-indexed box is lifted to the nearest stacking context
tab.Css("z-index: 1; margin-right: -4px");   panel.Css("isolation: isolate");   // (keep it inside)
// CSS insets for positioned boxes (against the parent's padding box)
badge.Css("position: absolute; right: 4px; top: -6px");  nudge.Css("position: relative; left: 2px");
box.Css("display: none");                     // not laid out, drawn or hit (Visible stays true)
ui.Layout();                                  // style + layout NOW: rects valid right after building
```

- **Flow** (`UiLayout.Flow`): chosen automatically for a block (`display: block` / column) or default
  (absolute-layout) box whose in-flow children are all `display: inline / inline-block / inline-flex`;
  force it with `layout: flow` / `display: flow-root` for mixed block + inline content (blocks break lines
  and stretch). Inline-blocks wrap as units; `vertical-align: baseline` (default — a text-less box sits on
  its bottom edge) / `middle` / `top` / `bottom` / `text-top` / `text-bottom`; `text-align` aligns each
  line; line boxes include the container's font strut, as in CSS. Inline text runs (`display: inline` with
  text) start where the line is, break across lines and paint their background per line fragment; nested
  inline boxes flatten into the line; a flow box's own text is its first run.
- **Auto margins** (`margin: auto`, `margin-left: auto`…): flex main axis (shared free space), flex cross
  axis (no stretch; centre / push), stack, and blocks in flow (centring).
- **z-index**: among siblings and lifted to the nearest stacking context (a box with a z-index, an
  `isolation: isolate` box, or its `UiLayer`): negative z under the context's normal content, then the tree,
  then z ≥ 0 by z and tree order — hit-testing walks the exact reverse. Ancestors' clip and scale still
  apply to a lifted box (widgets with their own transforms override `PushDescendantState`). Trees without a
  z-index take the original code path. Unlike CSS it applies to any box, positioned or not.
- **CSS flex defaults** (`Styles.CssFlexDefaults` / `Standard`): every flex item gets `flex-shrink: 1`
  (the toolkit default keeps fixed / percent sizes and classic widgets at 0).
- Children's styles are resolved before their parent lays them out, so `position: absolute` and `display`
  are right on the first frame. `Root.Layout()` / `Layout(w, h)` runs style + layout without input, ticks
  or events — query `AbsoluteRect()` / `Computed` right after building.

### Scrollbars

```css
.list   { overflow-y: auto; scrollbar-width: thin; scrollbar-color: #c9a14a #ffffff14; }
.feed   { overflow-y: auto; -ui-scrollbar: overlay; -ui-scrollbar-fade: 1.2s; scrollbar-width: 2px; }
.custom { -ui-scrollbar-inset: 0.5px 0; -ui-scrollbar-min-thumb: 6px; }   /* right gap, top/bottom gap */
```

`-ui-scrollbar: auto` (default: shown while the content overflows) `| overlay` (appears when scrolled, stays
while pointed at or dragged, fades over the last 0.4 s of `-ui-scrollbar-fade`) `| always | none`;
`scrollbar-width: auto | thin | none | Npx`; `scrollbar-color: thumb [track]`. The thumb lights up under the
pointer and drags; a press on the track pages; neither reaches the content underneath (grab zone: the track
± 2 px; an overlay bar only while it shows, so content next to a faded bar stays clickable). The defaults draw
exactly the old 3 px bar. `box.ScrollbarOpacity` / `ScrollbarThumbHot` report state; subclasses that
override `Render` call `DrawScrollbar(ctx, rect, alpha)` and `RenderChildren(ctx)`.

### Input plumbing for embedded UIs

```csharp
if (InputManager.WasKeyPressedForGame(Key.I)) ToggleInventory();   // not consumed by UI, no field focused
InputManager.ClaimKeyboard();          // every frame your own text field is focused (covers the next frame too)
InputManager.KeyboardClaimed = true;   // sticky alternative; clear it on blur
InputManager.ConsumeKey(Key.Escape);   // "the UI handled this": IsKeyConsumed(key) for the rest of the frame
box.CapturesKeyboard = true;           // a focusable Box that takes typing: Root.WantsKeyboard while focused
ui.HoverOverride = gamepadTarget;      // replaces the hit test (it and its ancestors get :hover)
el.MarkHovered(); bool h = el.IsUnderPointer;   // stamp / query hover on the root's current frame
```

`InputManager.UiWantsKeyboard` = ImGui wants it, or a `Root` whose focused box `CapturesKeyboard`, or a
claim. `Root` consumes the keys it acts on (Escape handled, Tab / arrows moving focus, Enter / Space
clicking) and lists them in `ui.ConsumedKeys`. Update the UI before gameplay so consumption is known.

### Screenshots bigger than the display

`--size 1920x1080 --shot x.png` on a smaller display renders **offscreen at exactly that size** (pixel ratio
1 → a 1920×1080 PNG); `Gfx.WindowWidth/Height`, `Gfx.FramebufferWidth/Height`, the viewport and
`Game.ViewportWidth/Height` all report it (`Gfx.IsOffscreen`). Force it with `--offscreen` /
`EngineConfig.Offscreen` / `BDV_OFFSCREEN=1`; `--dpr 2` / `BDV_DPR` for a 2× image. Windowed runs and
captures that fit are unchanged. `BDV_FIXED_DT=0.016667` (or `EngineConfig.FixedDelta`) advances every
frame by a fixed step, so frame N shows the same animation state on every run (before/after diffs).

### Full screen and the pixel ratio ([fontsharp])

A window renders at its backing scale (Retina: `Gfx.PixelRatio` 2, the DOM's `devicePixelRatio`) and is presented 1:1.
`Engine.RequestFullscreen(true)` on macOS is the system's full screen (the window's own Space, like Chrome's Enter Full
Screen): the display keeps its mode, the window keeps ×2 (MacBook Air: 1470×923 pt below the notch = 2940×1846 px), and
leaving it with the green button / Ctrl+Cmd+F updates `Engine.IsFullscreen`. GLFW's monitor full screen (Silk
`WindowState.Fullscreen`, still used on Windows / Linux) switched that display to a 1920×1200 non-Retina mode: a ×1 frame
the panel scaled up, blurred text everywhere. The log line `[engine] fullscreen on: window … pt, framebuffer … px (x2)`
shows what a switch gave.

### Fonts

```csharp
Fonts.Load("display", "Luminari");                    // system family
Fonts.Load("body", "Avenir Next", weight: 700);        // same name, another weight (TTC faces searched)
Fonts.LoadFile("runes", "assets/fonts/Runic.ttf");     // a TTF you dropped into assets/fonts/
```

No font files ship with the engine. Families resolve from `assets/fonts/` then the OS font folders;
a missing family warns once and uses `Fonts.Default` (Avenir Next → Helvetica Neue → Segoe UI →
Arial → DejaVu Sans). Glyphs are baked on first use into a **signed-distance-field atlas** — one
atlas serves every size (crisp 9 px → 100 px+, any DPI) and gives outlines/glows for free. Missing
symbols fall back to a system symbol font. Measure without drawing: `TextLayout.Measure(text, style)`.
CSS `font-style: italic` picks the italic face of a family when one is registered.

### Font atlases (pre-rendered fonts)

When there is no TTF (a web font, a bought bitmap font, a font from another machine), load its glyph atlas
as a font. An `AtlasFontFace` works everywhere a `FontFace` does: CSS `font-family` / weight / style, `TextStyle.Font`,
rich text `<font=…>`, fallbacks, and the classic `Label` / `TextRenderer` through `Font.FromFace`.

```csharp
Fonts.LoadAtlas("ui", "assets/fonts/ui_16.png", "assets/fonts/ui_16.fnt");   // AngelCode BMFont (text, XML, JSON)
Fonts.LoadAtlas("ui", "assets/fonts/ui_32.png", "assets/fonts/ui_32.fnt");   // same name + style = another SIZE
Fonts.LoadAtlas("title", "assets/fonts/cinzel-msdf.json");                   // msdf-atlas-gen: msdf / mtsdf / sdf / psdf / softmask
Fonts.LoadAtlas("Cormorant", "ui_fonts/b7i.json");                           // multi-size coverage JSON (Chrome export)
Fonts.LoadAtlas("tiny", "assets/fonts/tiny.fnt", new AtlasLoadOptions { Pixel = true, SystemFallbacks = false });
box.Css("font-family: Cormorant; font-weight: 700; font-style: italic");     // weight / italic pick the registered cut
var label = new Label(20, 40, "Classic").WithFont(Font.FromFace(Fonts.Get("ui"), 16));
```

- **Metrics:** advances, kerning pairs and ascent / descent / line height are kept in em and shared by all
  sizes, so text measures the same at any DPI; drawing picks the page rendered closest to the *device* pixel
  size (bitmaps: the smallest size ≥ target − ⅓ px, never blown up; distance fields: the largest) and snaps
  bitmap glyphs to device pixels. `face.AdvanceEm(cp)`, `KerningEm(a, b)`, `AscentEm`, `SizeFor(devicePx)`,
  `Sizes[i].TryGetGlyph(cp, out rect)` + `Pages[i].Rgba` (CPU rasterisers).
- **Encodings:** `Coverage` (alpha = ink; grey PNGs are converted), `Sdf`, `Msdf` (median of RGB) — all in the
  same single UI shader and batch. Distance-field atlases get outlines / glows / soft shadows from their
  `distanceRange`; coverage atlases stamp outlines (8 copies) and draw shadows unblurred.
- **Pixel fonts** (`Pixel = true`): nearest filtering, glyph origins on whole device pixels, bitmaps scaled by
  a whole number of device pixels per atlas pixel (use sizes that are multiples of the native size).
  `FontAtlasBaker.FromBitmaps("tiny", 5, glyphs)` builds one from `#`/`.` rows (bottom-aligned cells, unknown
  chars advance a space, lower case falls back to upper case).
- **Fallbacks:** missing codepoints go to `Fallback` / `Fonts.Fallbacks` unless `SystemFallbacks = false`;
  `MissingAdvanceEm` makes them blank instead of '?'.
- **Baking / writing:** atlases from installed fonts, and conversion of any atlas face to standard files:

```csharp
var face = FontAtlasBaker.Bake("ui", Fonts.Get("Avenir Next", 600), new[] { 12f, 16f, 24f });       // coverage
FontAtlasBaker.Save(face, "assets/fonts", "font_ui");            // font_ui_12.fnt/.png … (BMFont text)
var sdf = FontAtlasBaker.Bake("title", Fonts.Get("Georgia"), new[] { 48f }, encoding: GlyphEncoding.Sdf);
FontAtlasBaker.Save(sdf, "assets/fonts", "font_title", AtlasFileFormat.MsdfAtlasGenJson);
FontAtlasBaker.Save((AtlasFontFace)Fonts.Get("Cormorant"), dir, "font_b6");   // multi-size JSON → 19 .fnt files
```

- **Custom text layout** (CSS engines, typewriters): `UiText.DrawGlyph(face, cp, penX, baselineY, size, color)`
  draws one glyph with the engine's page selection and snapping.

Gates: `dotnet run tools/check_fonts.cs` (loaders, metrics, kerning, sizes, pixel fonts, baking, CSS resolution,
pixels) and `dotnet run tools/check_css.cs` (selectors, cascade, inheritance, auto margins, z-index, flow,
scrollbars, input plumbing, offscreen capture, matching cost). Demos: `sketches/font_atlas_demo.cs`,
`sketches/css_features_demo.cs`.

### Events, focus, pointer

```csharp
box.OnClick(() => ...);  box.OnRightClick(e => ...);  box.OnHover(enter, exit);  box.Tooltip("rich <c=#f2d58e>text</c>");
box.Focusable();         // Tab / Shift-Tab, arrow keys (spatial), Enter/Space click
if (!ui.WantsPointer) HandleWorldClick();   // pointer is over UI or a drag is in flight
```

Clicks **bubble** from the deepest box to the nearest handler. An invisible layout box is
click-through; a box takes the pointer when it paints something or has a handler
(`.NoPointer()` / `.BlockPointer()` override). Escape runs the topmost `ui.PushEscape` handler
(modals use it).

### Drag & drop

```csharp
icon.Draggable(s => new DragPayload { Data = skillId, Ghost = new ItemIcon(tex), GhostWidth = 48, GhostHeight = 48 });
slot.DropTarget(accepts: p => p.Data is string, onDrop: p => Bind(slot, (string)p.Data!));   // :drop-ok / :drop-bad
```

Starts after 5 px of movement, ghost follows the cursor above everything, **Escape or right-click
cancels** (`payload.OnCancel`), `payload.StartShift/Shift/Ctrl/Alt` carry modifiers. Custom
widgets implement `IDragSource` / `IDropTarget`. `ui.Drag.Begin(payload)` starts a click-to-carry drag.

### Game widgets

```csharp
var bag = new InventoryGrid(10, 6, cellSize: 48);              // w×h footprints, stacks, rarity tints
bag.TryAdd(new InventoryItem("Ashbringer", PlaceholderIcons.Get(IconKind.Sword)) { W = 1, H = 3, Rarity = ItemRarity.Legendary, Kind = "weapon" });
bag.ItemTooltip = item => MyTooltip(item);                       // any element; TooltipPanel = the standard frame
bag.ItemRightClicked = (item, e) => stash.TryAdd(bag.Remove(item));
var weapon = new EquipmentSlot("weapon", 72, 144) { Placeholder = "Weapon" };
```

Drag an item: green footprint = place / merge / swap, red = blocked. Dropping on exactly one item
merges matching stacks (overflow goes home) or **swaps** (the other item goes where the dragged one
came from — only offered when it fits there). **Shift-drag splits** a stack in half. Items move
between any grids and slots (`IItemContainer`).

| widget | one-liner |
|---|---|
| `ResourceBar(w, h) { Max, Value }` | `Value -= 40` → snaps, leaves a lagging ghost, flashes; heals preview then ease. `ResourceBar.Cast("Fireball", 1.5f)` = channel bar |
| `SkillSlot(tex, "1")` | `Trigger(6)` → radial cooldown wedge + countdown + ready flash; `Unusable`, `Charges`, `Highlight`; `{ Small = true, Debuff = true }` = status icon |
| `CompassStrip(w, h)` | follows the world camera (north = −Z); `AddMarker("Crypt", worldPos, color)` |
| `FloatingNumbers()` | `Damage(worldPos, 120, crit: true)`, `Heal`, `Spawn` — anchored through `Camera.WorldToScreen` |
| `ToastQueue()` | `Show(title, msg, ToastKind.Loot, icon)` — slide in, queue, fade + collapse |
| `KillFeed()` | `Add("Aldric", "Bone Archer", weaponTex)` |
| `Modal.Show(ui, title, body, new ModalButton("OK", Do, primary: true), "Cancel")` | dim + pop-in, Escape/backdrop close, focus trapped |
| `BigMessage.Show(ui, "Zone Cleared", "Area cleared")` | cinematic title, ornament lines, auto-removes |
| `ScreenFade` (put on `UiLayer.Tooltips`) | `fade.Through(0.4f, LoadLevel)`, `Out()`, `In()` |
| `TabView` / `TabBar` | `AddPage("Stash", page)`; sliding gold underline; `Changed` event |
| `UiButton(label, primary)` / `ItemIcon(item or tex, count)` / `TooltipPanel` | themed building blocks |

No art? `PlaceholderIcons.Get(IconKind.PotionRed)` (30 items/skills/status icons, drawn in code) or
draw your own with `IconCanvas` (anti-aliased circles/polygons/gradients → `Texture`).

### Tweens and timers (engine-wide, not UI-only)

```csharp
Tweens.FadeIn(panel, 0.2f);   Tweens.SlideIn(toast, fromX: 50, fromY: 0);   Tweens.PopIn(modalPanel, 0.9f);
Tweens.To(box, TweenProp.Scale, 1.1f, 0.15f, Ease.OutBack).Then(() => ...);
Tweens.Value(0, 1, 0.5f, v => glow = v);        // any float — gameplay too
Tweens.Delay(2f, SpawnWave);                     // setTimeout
var t = Tweens.Every(0.5f, () => regen++);       // setInterval → t.Kill()
```

`Tweens.Value` / `Delay` / `Every` are general-purpose: use them from gameplay code with no UI at all.
Tweens advance once per frame (several Roots never double-advance).

### JSON UIs

```jsonc
{ "type": "Box", "class": "panel", "anchor": "MiddleCenter", "w": "380px", "children": [
  { "type": "Text", "text": "Merchant", "class": "title" },
  { "type": "Box", "layout": "row", "gap": 10, "align": "center", "children": [
    { "type": "ItemIcon", "image": "icon:PotionRed", "value": 5, "size": "48px" },
    { "type": "Text", "text": "Healing Draught <c=#9a8a70>x5</c>", "rich": true, "flex": 1 },
    { "type": "UiButton", "text": "Buy", "class": "btn primary", "onClick": "buy", "tooltip": "40 gold" } ] },
  { "type": "Bar", "text": "Stock", "max": 20, "value": 13, "h": "16px" } ] }
```

Styled node types: `Box`, `Text`, `Image`/`Img`, `UiButton`, `Bar`/`ResourceBar`, `SkillSlot`,
`ItemIcon`, `InventoryGrid` (`columns`, `rows`, `cellSize`), `EquipmentSlot` (`kind`), `Compass`.
Keys mirror CSS (`background`, `radius`, `shadow`, `glow`, `font`, `fontSize`, `fontWeight`,
`letterSpacing`, `textTransform`, `hover`, `pressed`, `transition`, `tooltip`, `onRightClick` …) and
`"css": "…"` takes anything else. `"image": "icon:Sword"` uses a placeholder icon. Load with
`new HotReloadableUi(path, null, events, styles)` (live reload) or `UiLoader.FromJson(json, events)`.
Classic types (`Panel`, `Row`, `Label`, `Button`, …) are unchanged.

### Custom drawing

```csharp
UiDraw.Rect(x, y, w, h, color, radius: 6);
UiDraw.Box(rect, Paint.Radial(inner, outer), radii: 8, borderWidth: 1, border: gold);
UiDraw.Shadow(rect, 6, 0, 8, 24, 0, new Color(0, 0, 0, 160));
UiDraw.Image(tex, rect, UvRect.Full, tint);  UiDraw.NineSlice(tex, rect, 12, Color.White, 2f);
UiDraw.Sector(rect, 6, startDeg: 0, sweepDeg: 270, color);   UiDraw.Line(...); UiDraw.Diamond(...);
UiText.Draw("12", x, y, style);  UiText.DrawNumber(hp, 0, x, y, style);   // no allocation
```

Subclass `Box` and override `DrawContent` / `DrawOverlay` (both get the rect and alpha), `OnUpdate`,
`MeasureContent`, `DefaultStyle`. Coordinates are logical UI pixels.

### Numbers

Measured on the demo screen (3D scene + HUD + inventory + tooltip + toasts + kill feed + damage
numbers, 119 elements, ~1,400 shape instances): **8 UI draw calls, 0.21 ms update + 0.26 ms render
CPU, 0 bytes allocated per frame**. The gate's headless HUD + inventory: 0.2 ms/frame. A batch only
breaks after 8 distinct textures, or where a classic SpriteBatcher widget sits between styled ones.

### Gotchas

- **Design at a reference size**: `ScaleMode = ScaleWithScreenSize` (1600×900) — the OS may shrink a
  window that doesn't fit the screen, and fixed-pixel layouts then overflow.
- **Percent heights inside auto-height boxes resolve as auto** (as in CSS) — stretch with
  `AlignSelf(Stretch)` instead.
- **Opacity < 1 leaks bright text** through dark panels: 97% opaque over a white label shows it.
  Use fully opaque backgrounds for tooltips/panels over text.
- **Text-shadow blur / glow reach** is bounded by the SDF range (~3 px at 16 px text, ~6 px at 36 px).
- Clipping (`overflow: hidden/scroll`) clips styled content only; classic widgets inside a clipped
  box draw unclipped. Classic and styled widgets otherwise interleave correctly in one tree.
- A drag never starts from a `Box` without `OnDragStart`; nothing to configure for drop targets
  beyond `AcceptsDrop`/`OnDrop` (or `.DropTarget(...)`).
- Rich text tags parse only with `rich: true` / `.Rich()`.
- Absolute-layout children ignore the parent's padding (they position from its border box); use a flex /
  flow layout or CSS insets (`position: absolute; left: …`, measured from the padding box) instead.
- A frame-1 hit test can't find boxes that have never been laid out — call `ui.Layout()` after building
  when the first frame's input matters.

Gates: `dotnet run tools/check_css.cs`, `dotnet run tools/check_fonts.cs` (see above) and
`dotnet run tools/check_ui.cs` — drag & drop (move, swap, merge, overflow, split, invalid,
cancel, slots), layout, text, tooltips, focus, JSON, tweens, pixels and per-frame cost.
Demo: `dotnet run sketches/ui_game_demo.cs -- --shot shots/ui_game_demo.png --size 1600x900`
(`--state tooltip|modal|drag-ok|drag-bad|drag-swap|message|gate`; interactive keys I/M/F/T/H/K/1-6).

---

## Scenes as data (`.scene.json`)

A level can live in a **file** instead of in C#, so it can be tuned without recompiling and edited
directly by you. Procedural content (terrain, scatter) stays in code; what goes in the file is the
**placed, named, tuned** content.

```csharp
w.LoadScene("levels/forest.scene.json");     // in setup / Init — returns the container SimObject
w.SaveScene("levels/forest.scene.json");     // bake the whole world out to a file
w.SaveScene(path, container);                 // save just one loaded level back

var level = new HotReloadableScene(w, path); // + file watcher: edits to the file reload it live
level.Tick();                                 // call from update; level.Root is the container
level.Save();                                 // write the live scene back
```

The format — every field optional, sensible defaults:

```jsonc
{
  "version": 1,
  "environment": { "sky": "#7089B5", "ambient": "#4C4C5B",
                   "sun": { "direction": {"x":-0.5,"y":-1,"z":-0.35}, "color": "#F2EDDB" } },
  "materials": [
    { "name": "bark", "shading": "Lit", "color": "#4A3524" },          // Lit | Unlit | Pbr
    { "name": "gold", "shading": "Pbr", "color": "#DCBE5A", "metallic": 1, "roughness": 0.25 },
    { "name": "leaf", "shading": "Lit", "color": "#2F5A32", "texture": "assets/leaf.png",
      "doubleSided": true }
  ],
  "nodes": [
    { "name": "ground", "mesh": { "primitive": "plane", "size": 20 }, "material": "bark" },

    { "name": "pine", "position": {"x":12,"y":0,"z":-8}, "scale": {"x":1,"y":1.4,"z":1},
      "mesh": { "primitive": "cube" }, "material": "bark",
      "behaviors": [ { "type": "rotation", "name": "spin", "rotation": {"x":0,"y":0.8,"z":0} } ],
      "children": [
        { "name": "canopy", "position": {"x":0,"y":3,"z":0},
          "mesh": { "primitive": "sphere", "segments": 16, "rings": 12 }, "material": "leaf" }
      ] },

    { "name": "hero", "model": "assets/hero.glb", "position": {"x":0,"y":2,"z":0} },

    { "name": "lamp", "position": {"x":3,"y":4,"z":2},
      "light": { "type": "Point", "color": "#FFFFFF", "intensity": 8, "range": 14 } },

    { "name": "hp", "position": {"x":0,"y":2.2,"z":0},
      "billboard": { "material": "leaf", "width": 0.9, "height": 0.14 } },

    { "name": "crate", "position": {"x":-3,"y":1,"z":0}, "scale": {"x":2,"y":2,"z":2},
      "mesh": { "primitive": "cube" }, "material": "bark",
      "collider": { "shape": "box", "size": {"x":1,"y":1,"z":1} } },

    { "name": "pickup", "position": {"x":0,"y":1,"z":0},
      "collider": { "shape": "sphere", "radius": 0.6, "isTrigger": true } },

    { "name": "table", "position": {"x":0,"y":0,"z":-3.5},
      "colliders": [
        { "shape": "box", "size": {"x":2,"y":0.1,"z":1}, "center": {"x":0,"y":1,"z":0} },
        { "shape": "box", "size": {"x":0.1,"y":1,"z":0.1}, "center": {"x":-0.9,"y":0.5,"z":0.4} }
      ] }
  ]
}
```

**Rules that matter when you write one by hand:**

- **Vectors** are `{"x":..,"y":..,"z":..}` (arrays `[x,y,z]` are also accepted on read).
  **Colours** are `"#RRGGBB"` / `"#RRGGBBAA"`. Rotation is Euler radians; use `"quaternion"`
  (`{x,y,z,w}`) instead for gimbal-free orientation.
- **Every material a node references must be declared** in the `materials` block, or the node
  loads without its mesh (and says so).
- `"mesh"` primitives: `cube`, `sphere` (`segments`, `rings`), `plane` (`size`). Use `"model"`
  for a `.glb` instead — its children are re-imported on load, not stored in the file.
- `components` / `behaviors` go through the same builder registry as everything else, so `"type"`
  is the registered name (`collider`, `sprite`, `rotation`, `rigidBody`, `keyboardMovement`, ...).
- **Colliders**: `"collider"` for one shape, `"colliders"` for several on one node. `shape` is
  `box` (`size`), `sphere` (`radius`) or `capsule` (`radius`, `height`); all take `center`,
  `layer`, `isTrigger` and `enabled`, each omitted at its default. **Sizes are LOCAL and get
  multiplied by the node's scale** — a unit cube scaled 40x wants `size` 1, not 40.
- **Comments and trailing commas are allowed.** Unknown keys are ignored.
- A malformed file **keeps the last-good scene** and prints the error — it never blanks the level.

**What can't round-trip** (all reported loudly, never silently wrong): a mesh assembled by hand
from vertices rather than via `Mesh.Cube/Sphere/Plane` (e.g. `HeightmapTerrain`), a texture
generated at runtime rather than loaded from a file, and `TerrainCollider` — which wraps generated
terrain, so re-attach it in code after loading. All three are procedural — keep them in code and
let the file hold what you place around them. Box colliders are also **axis-aligned**: they ignore
the node's rotation, so a tilted ramp needs a capsule or sphere.

---

## 3D collision and the character controller

**[wyrdmark-physics] Full 3D physics: `BdvEngine.Physics3D` (Jolt, in BdvEngine.Core) — docs/native/physics3d.md.**
Rigid bodies (static / kinematic / dynamic, CCD, sleeping), every shape (rotated boxes, hulls, meshes, compounds, mutable
compounds), editable heightfield chunks for streamed terrain, joints with motors / limits / break forces, contact and sensor
events, buoyancy from a water callback, thread-safe ray / sweep / overlap queries (+ job batches), Jolt CharacterVirtual
characters (slopes, steps, snapping, moving and heaving platforms, swimming, flying, crouch, pushing, never standing on
heads), deterministic option, components (`RigidBody`, `BoxCollider3D` …, `CharacterBody`, `HeightfieldCollider`).
```csharp
using BdvEngine.Physics3D;
var world = new PhysicsWorld3D();                                    // world.Advance(dt) / world.AttachTo(scene.Tree)
var crate = world.CreateBody(RigidBodyDesc.Dynamic(PhysicsShape.Box(new(0.5f)), new(0, 5, 0), mass: 40));
var hero = world.CreateCharacter(new CharacterDesc(), feet);  hero.Move(wish, jumpSpeed);
world.Raycast(eye, dir, 50, out PhysicsHit hit, QueryFilter.Only(CollisionGroups.Terrain | CollisionGroups.Static));
```
Gate: `dotnet run -c Release tools/check_physics3d.cs`. The older `PhysicsWorld` below (static AABB colliders, simple
controller) and `BdvEngine.Dynamics` (ragdolls) are unchanged.

Colliders join the physics world automatically. Distinct from the 2D `ColliderComponent`, which is
unchanged.

```csharp
obj.AddComponent(new BoxCollider(Vector3.One));           // size is LOCAL: the transform scales it
obj.AddComponent(new SphereCollider(radius: 0.5f));
obj.AddComponent(new CapsuleCollider(0.35f, 1.8f, new Vector3(0, 0.9f, 0)));  // Y-aligned
terrainObj.AddComponent(new TerrainCollider(heightmapTerrain));
// every collider: .IsTrigger, .Layer, .Enabled, .Center
```

Box/sphere/capsule colliders also **live in the scene file** — see the `"collider"` block above, so
placed collision is authored and tuned alongside the geometry rather than only in code. They show
up in the F1 inspector under their shape name and are editable there.

**Swapping levels:** call `SimObject.Unload()` on a scene you're discarding (or
`PhysicsWorld.Clear()`), or its colliders stay registered and the old level keeps colliding with
the new one. `World.ReloadScene` does this for you; detaching a node on its own does not, because
reparenting must not release resources.

A capsule + `CharacterController` walks, slides, climbs and falls:

```csharp
var capsule = new CapsuleCollider(0.35f, 1.8f, new Vector3(0, 0.9f, 0));
player.AddComponent(capsule);
var cc = new CharacterController(capsule);
player.AddComponent(cc);

// each frame — feet sit at the object's origin:
cc.Move(new Vector3(inputX, 0, inputZ) * 5f, dt);
if (cc.IsGrounded && jump) cc.Jump(6f);
// cc.IsGrounded / .GroundNormal / .VerticalVelocity / .HitWall
// tune: Gravity, SlopeLimitDegrees, StepOffset, SkinWidth, CollisionMask
```

Queries:

```csharp
PhysicsWorld.Raycast(origin, dir, maxDist, out RayHit hit, layerMask, ignore);
PhysicsWorld.OverlapSphere(center, radius);
PhysicsWorld.OverlapCapsule(a, b, radius);
PhysicsWorld.GroundHeight(from, searchDown, out float y, out Vector3 normal);
PhysicsWorld.Clear();        // on a level swap, or the old level keeps colliding
```

**Collider size is LOCAL and multiplied by the object's scale**, exactly like Unity. A unit cube
scaled 40× wants `new BoxCollider(Vector3.One)`, not `Vector3(40,1,40)` — writing the size twice
gives you a collider 40× too big.

**Boxes are world-axis-aligned**: a collider follows position and scale but *ignores rotation*.
Fine for walls, crates and props; a tilted ramp needs a sphere/capsule approximation. Oriented
boxes aren't in v1.

**Detaching a `SimObject` does not unregister its colliders** — nothing calls `Unload` on removal.
Call `PhysicsWorld.Unregister(collider)`, or `Clear()` between levels.

### At scale — the broadphase

Static colliders live in a **spatial hash grid**, so a ray, an overlap, `GroundHeight` or a
`CharacterController.Move` only looks at the handful of colliders near it. A 5,000-box dungeon
costs about what a 50-box room does. **Results are identical to the old linear scan** — same
collider, same distance and normal bit for bit, same overlap order — and the gate proves it on
thousands of random queries and controller moves.

```csharp
// Nothing to opt into: build the level the normal way, one collider per wall.
foreach (var wall in walls)
    w.Add(Primitives.Cube()).At(wall.Center).Scale(wall.Size.X, wall.Size.Y, wall.Size.Z)
     .Object.AddComponent(new BoxCollider(Vector3.One));        // size 1 LOCAL: the scale carries it

// Or collision-only boxes in bulk, without a scene node each (world space with the default owner):
var set = PhysicsWorld.AddStaticBoxes(wallBounds, layer: 1);
set.Remove();                                       // stream them out again

PhysicsWorld.Register(colliders);  PhysicsWorld.Unregister(colliders);   // bulk, O(1) each
PhysicsWorld.OverlapCapsule(a, b, r, results);      // allocation-free overloads fill your list
PhysicsWorld.Stats;                                 // grid / live / pending counts, cell size, sync cost
```

Measured on the gate's maze (6,012 colliders: 5,462 walls/pillars/floor tiles + barrels, columns,
triggers), Apple M4:

| | linear scan | grid | |
|---|---|---|---|
| raycasts | ~2 / ms | ~600–900 / ms | **~450×** |
| overlaps (sphere/capsule) | ~2–5 / ms | ~270–440 / ms | **~60–200×** |
| `CharacterController.Move` | ~0.4–0.7 / ms | ~30–37 / ms | **~50–80×** |
| navmesh bake (72×72 cells) | 4.5–7.3 s | 6–8 ms | **~700×** |

Registering 6,012 colliders: ~6 ms to create and register, ~5 ms `RebakeMatrices`, ~20 ms for the
first query to build the grid. Unregistering 1,200 at once: ~1 ms. In the running demo at 10,843
colliders, a controller move costs ~10–20 µs against ~1.6 ms for the linear scan, and the per-frame
sync (below) ~0.4 ms — roughly 40 ns per static collider, most of it touching each owner's matrix.

**Characters are tested live, levels are cached.** `Collider.Dynamic = true` keeps a collider out of
the grid: it is tested with its current bounds by every query, so other characters always see where
it actually is. `CharacterController` sets it on its capsule for you. Set it yourself on anything
you know moves every frame — projectiles, lifts, a swinging trap.

**Things that move anyway are handled.** Collider bounds come from baked transforms, so the grid
re-checks every static collider's bounds on the **first query of each frame** (cheap: a matrix
compare per collider). A static seen moving is promoted to live testing and returns to the grid
after resting ~60 frames — a door that slides open is at most one frame stale on the frame it
starts, and exact after that. **`Enabled`, `Layer` and `IsTrigger` take effect immediately** — a door
that opens by disabling its collider needs nothing else.

**Building and querying in the same frame works.** A collider whose node has transform changes
that haven't been baked yet (`RebakeMatrices()` not called since you set `Position`) is held
*pending* and tested live until it settles, then joins the grid — so "build level, rebake, bake
navmesh" in one `setup` is fast, and querying before the rebake is no worse than it used to be.

**Teleporting level geometry mid-frame?** Call `PhysicsWorld.SyncTransforms()` after moving it (and
rebaking) if a query in the *same* frame must see it. `PhysicsWorld.AutoSyncTransforms = true` does
that before every query — exact, but O(colliders) per query: a debugging switch.

Knobs, rarely needed: `PhysicsWorld.CellSize` (default: auto, 2× the median collider's mean edge —
2.8 m on the maze), `MaxCellsPerCollider` (bigger colliders — terrain, a giant floor — go in a short
list tested every query), `SyncStaticsEveryFrame = false` for huge static worlds (then sync
yourself), `PhysicsWorld.Broadphase = BroadphaseMode.Linear` for the original scan (A/B timing,
suspected-broadphase bugs). `PhysicsWorld.CountStale()` reports grid entries whose collider moved
since the last sync.

**Navmesh baking point-samples the world.** A wall thinner than `NavBakeSettings.CellSize` can fall
between two sample rays and be invisible to the bake (a 0.3 m wall at `CellSize` 0.4 m produced a
single maze-sized polygon). Keep `CellSize` below your thinnest wall — `NavMeshBuilder.Build` now
prints a `[navmesh] warning` naming the thinnest wall when it's under `CellSize`.

**Not covered**: oriented boxes (still axis-aligned), continuous (swept) collision for fast
projectiles, a dynamic-object tree (dynamic colliders are a linear list — fine for dozens of
characters, not for thousands of bullets), multithreaded queries.

Gate: `dotnet run tools/check_physics_scale.cs` — identity with the linear scan (rays, overlaps,
ground heights, 1,920 controller moves, a moved door, a disabled door, bulk remove/re-add, a navmesh
bake) and ≥ 10× speedups. Demo: `dotnet run sketches/physics_scale_demo.cs -- --shot out.png`
(42×42 maze, 5,370 colliders, 40 walkers on a baked navmesh; `--maze 60` for ~11k).

---

## Transparency

Three modes. A material is alpha-blended when its colour has `A < 255` — **inferred automatically
at construction**, so translucent things sort correctly without anyone remembering to say so.
**Cutout** has to be set explicitly, because its transparency lives in the texture and an opaque
tint colour can't reveal it.

| mode | for | behaviour |
|---|---|---|
| `Opaque` | most things | depth-written, instanced, unsorted |
| `Cutout` | foliage, fences, grass | as Opaque, but texels below `AlphaCutoff` are `discard`ed — **including in the shadow pass**, so a leaf card casts a leaf-shaped shadow |
| `Alpha` | glass, water | sorted far-to-near, no depth write, no shadow by default |

```csharp
// Foliage: binary transparency, still fully opaque machinery.
var leaf = new Material("leaf", "leafTex", Color.White)
{
    Blend = BlendMode.Cutout,
    AlphaCutoff = 0.5f,
    DoubleSided = true,     // a flat card seen from both sides
};
```

**Use `Cutout`, not `Alpha`, for foliage.** Sorting a thousand grass quads every frame to achieve a
hard edge would be absurd — and `Alpha` doesn't cast shadows, so the grass would be unlit-looking
and shadowless. Cutout keeps instancing and depth writes and gets the right shadow.

A trap worth knowing: GL blending is enabled globally, so an alpha-0 texel blends away in the
colour pass **whether or not** the material is a cutout. A leaf card therefore *looks* right
without `Cutout` — and casts a rectangular shadow. The card is not the tell; the shadow is.

```csharp
// Inferred: alpha 224 -> BlendMode.Alpha
Materials3D.Solid("water", new Color(34, 84, 132, 224));

// Transparency that lives in the TEXTURE (foliage cards, glass with an opaque tint) can't be
// inferred from the colour — say it explicitly:
MaterialManager.TryPeek("foliage", out var m);
m.Blend = BlendMode.Alpha;
m.CastShadows = false;
```

Alpha-blended geometry is drawn **after everything opaque, sorted far-to-near, with depth writes
off**. All three are needed: without the sort two panes composite differently depending on which
was added to the scene first; with depth writes on, the nearest transparent surface rejects
everything behind it — the bug where water hides the sea floor.

**Transparent materials don't cast shadows by default** (`CastShadows`). The depth pass has no
alpha testing, so a translucent surface would cast the solid silhouette of its geometry — water
throwing a hard black rectangle across the sea bed.

**Transparent geometry isn't instanced.** A batch draws in one call and therefore in one order,
which is the opposite of what sorting needs.

**Sorting is per object, by distance to its origin**, not per triangle. Right for water planes,
glass and foliage cards; two large interpenetrating transparent meshes will still show artefacts.

One trap worth knowing: modelling a "pane" as a thin **box** and setting `DoubleSided` draws its
front *and* back face, so every pane blends twice. Leave culling on for closed shapes — a box
always has a face pointing at you from either side.

### three.js transparency parity (opt-in)

```csharp
var t = w.Environment.Transparency;
t.SortSkinned = true;    // translucent SKINNED meshes (ghosts) sort with the static transparent pass
t.ThreeAlpha  = true;    // alpha channel written like three (only matters for alpha targets / snapshots)
glass.Side = MaterialSide.Double;   // three's two-pass: back faces, then front faces (see Materials)
glass.DepthWrite = true;            // three's default for transparent materials
```

- **`SortSkinned`**: by default skinned meshes draw right after the opaque pass, so a translucent ghost is
  painted over by any static transparent surface (water) whatever its depth. With it on, skinned entries join the
  far-to-near sort (by object origin, `RenderOrder` first) and are drawn with their joint palette in place — the
  three.js behaviour. (Transparent meshes never instance, so there is nothing to do for instanced ones.)
- **`ThreeAlpha`**: alpha-blended materials use `blendFuncSeparate(SRC_ALPHA, ONE_MINUS_SRC_ALPHA, ONE,
  ONE_MINUS_SRC_ALPHA)` (additive: `SRC_ALPHA, ONE, ONE, ONE`), opaque/cutout surfaces write alpha 1. Colours are
  bit-identical either way; `SnapshotOptions` turns it on for its own render.
- **Two-pass `Side = Double`**: a closed translucent shape (a torus knot, a bubble) shows its far side through its
  near side in the right order. Measured vs three r186 on three glass torus knots: mean |Δ| 0.29, max 20 (single
  pass: max 43).
- **Display-space blending**: three.js without a composer blends translucent colours AFTER tonemap + sRGB. The
  engine's post stack blends in linear light, which makes glass/ghosts read lighter; `env.PostFx.InShader = true`
  renders the three way (see Post-processing).

---

## 3D particles

Camera-facing quads, simulated on the CPU, drawn in **one instanced call per system** however many
particles are alive. Attach a `ParticleSystem3D` to any `SimObject`.

```csharp
var fire = new SimObject(w.NextId(), "campfire");
fire.Transform.Position = new Vector3(0, 0.25f, 0);
fire.AddComponent(new ParticleSystem3D
{
    Shape        = EmitterShape.Cone, ConeAngle = 16f, Radius = 0.22f,
    EmissionRate = 90f, MaxParticles = 300,
    SpeedMin     = 0.7f, SpeedMax = 1.5f,
    LifetimeMin  = 0.5f, LifetimeMax = 0.9f,
    SizeStart    = 0.34f, SizeEnd = 0.06f,
    ColorStart   = new Color(255, 198, 92), ColorEnd = new Color(190, 40, 10, 0),
    Gravity      = new Vector3(0, 0.9f, 0),      // fire RISES: buoyancy is negative gravity
    Blend        = ParticleBlend.Additive,
});
w.Add(fire);

ps.Burst(80);       // explosions, impacts, pickups — ignores EmissionRate
ps.Emitting = false; // turn the tap off; live particles still finish their lives
ps.Restart();        // fresh RNG, so a replayed effect matches the first run exactly
ps.LiveCount;        // what a stats overlay or a test asserts on
```

**Shapes**: `Point`, `Sphere` (`Radius`), `Cone` (`Radius`, `ConeAngle`, `Direction`), `Box`
(`BoxSize`). Cone is the default because most effects are cones.

**Blend**: `Alpha` for anything that blocks light (smoke, dust, debris); `Additive` for anything
that emits it (fire, sparks, magic). Additive overlaps brighten into a hot core, and black is
invisible — that difference is most of what makes fire read as fire.

**The knobs that matter most:**

- `Gravity` is world-space acceleration — **negative Y falls, positive Y rises.** Smoke and fire
  are positive.
- `SizeStart` → `SizeEnd` and `ColorStart` → `ColorEnd` interpolate over each particle's life. Put
  alpha 0 in `ColorEnd` or the effect pops out of existence instead of fading.
- `Drag` bleeds off velocity; ~0.7 reads as air for smoke.
- `WorldSpace = true` (default) leaves a trail behind a moving emitter. `false` makes particles ride
  along with it — a shield shimmer, not exhaust.
- `Texture = ""` uses a soft round dot generated in code, so a system works with **no art at all**.
- `Seed` makes a system deterministic.

**Cost.** One draw call per system, one 10-float record per live particle, and no per-particle mesh
(the quad comes from `gl_VertexID`). The gate renders 265 particles across 4 systems in 8 draw
calls total. Systems outside the camera frustum are culled but keep simulating, so they're in place
when they come back into view.

**Ordering.** Systems draw after all opaque and transparent geometry, depth-tested but not
depth-writing, and sorted far-to-near against each other. Within a system, `Alpha` sorts its own
particles back-to-front each frame; `Additive` skips it, because addition is commutative.

**Not covered**: particle collision, sub-emitters, GPU simulation, and soft (depth-faded)
particles — a quad intersecting the ground shows a hard edge. Trails want a ribbon primitive, not
this.

Particle systems **serialise into `.scene.json`** through the generic `components` array
(`"type": "particles3d"`), so an effect tuned in the F1 inspector saves out and comes back as tuned.

Gate: `dotnet run tools/check_particles.cs`

---

## Open-world terrain (GPU, 10 km+) — **docs/native/terrain.md**

`[wyrdmark-terrain]` CDLOD over a quadtree, ONE shared grid mesh displaced from height tiles in texture arrays, seamless
morphing, 1 draw for the camera + 1 per shadow view that can see the casters (they carry their bounds:
`InstancedMeshComponent.CullBounds`, culled per cascade / spot / point face), tiles generated on worker threads, edits
patched in place at every LOD. The CPU side (`TerrainData`: generator, 1 m edit tiles, exact thread-safe queries, physics chunks, saves) is in
BdvEngine.Core, so a server / Sim project uses it without a GPU.

```csharp
var data = new TerrainData(myGen);                       // ITerrainProvider: Sample(grid, heights, masks) + Height(x, z), thread-safe
var terrain = new TerrainComponent(data) { Ground = TerrainShading.Standard(layers, look, rules) };   // or your own SurfaceHook
TerrainShading.Bind(terrain.Material, layers, look);
var node = new SimObject(w.NextId(), "terrain"); node.AddComponent(terrain); w.Add(node);
terrain.Warm(w.Camera);                                  // load what the view needs now
data.HeightAt(x, z); data.NormalAt(x, z); data.Chunk(cx, cz).H;                     // queries (any thread), 33×33 physics chunks
data.Edit(new TerrainEdit(x, z, 2, TerrainEditMode.Lower)); data.Edit(TerrainEdit.Paint(x, z, 1.5, 2));  // dig / paint
```
Ground hooks read `trN` (normal), `trM0..trM3` (provider masks), `trPaint` (1 m paint), `trSlope`, `trDist`; helpers in
`TerrainGlsl.Library` (= WYRDMARK's ground GLSL: `grBlend` = `hm`, `grTri` = `tTri`, `grNoise` = `vn`…). Debug views:
`terrain.DebugView` 1 LOD · 2 morph · 3 normal · 4 masks · 5 paint. Stats: `terrain.Stats`. Gate:
`dotnet run tools/check_terrain.cs`; sketch `sketches/terrain_world.cs` (a 10 km test island).

---

## Sky and fog

Both **off by default** — turning the sky on replaces `Environment.Sky` as the background, and fog
is an art choice, not a fix. With them off, rendering is exactly what it was.

```csharp
var sky = w.Environment.SkyGradient;
sky.Enabled = true;
sky.Horizon = new Vector3(0.92f, 0.52f, 0.30f);   // colour at the horizon
sky.Zenith  = new Vector3(0.10f, 0.16f, 0.38f);   // straight up
sky.Ground  = new Vector3(0.14f, 0.12f, 0.13f);   // below the horizon
sky.SunGlow = 1.4f;                                // 0 disables the glow

var fog = w.Environment.Fog;
fog.Enabled = true;
fog.Density = 0.0075f;      // visibility ends around 2.5 / Density world units
fog.UseSkyColor = true;     // blend toward the sky in the view direction
fog.Color = new Vector3(0.6f, 0.7f, 0.85f);   // used when UseSkyColor is off, or the sky is
```

The sun glow tracks `Environment.Sun` automatically, so a day/night cycle that moves the sun moves
the glow with it — drive `Horizon`/`Zenith` from the same clock and you get a sunset.

**Fog blends toward the sky in the direction you're looking**, not toward a flat colour, so distant
geometry dissolves into the actual horizon instead of into a grey that only matches from one angle.
That needs the sky enabled; with it off, fog falls back to `fog.Color`.

`Density` is exponential-squared: doubling it roughly halves visibility. A linear ramp was rejected
because it has a visible edge where it starts, which reads as a wall of haze rather than distance.

**Fog does not apply to `Materials.Unlit`.** Unlit means "raw colour, no scene lighting" — it's for
debug helpers and UI-ish 3D, which shouldn't dissolve into the distance.

---

## Ocean (FFT sea to the horizon, foam, wakes, under water, CPU wave queries) — **docs/native/ocean.md**

[wyrdmark-ocean] `OceanComponent`: a Tessendorf FFT ocean (JONSWAP, 3 cascades 487/113/27 m, WebGPU compute; GL: the CPU
field uploaded) drawn by ONE instanced CDLOD draw to the horizon, shaded as a `SurfaceHook` on the physical model
(refraction + depth absorption, SSR → on-screen sky → probe / sky colours, crest light, foam lace, shore lines, Snell's
window), iWave wakes (`Wake`, `Splash`, `Ripple`), an under-water post effect. The CPU twin `OceanWaves` lives in
**BdvEngine.Core** (dedicated servers too): thread-safe lock-free `HeightAt` / `NormalAt` / `VelocityAt` / `Sample` /
`SampleMany` within millimetres of the drawn surface.

```csharp
var ocean = new OceanComponent(seed: 7);                        // node at the origin
ocean.Sea.CopyFrom(OceanSeaState.FromSeaState(0.3f, windAngle)); // 0.1 calm … 0.75 storm … 1 sea storm (edit live)
node.AddComponent(ocean);
w.Environment.Pipeline.Enabled = true; w.Environment.Pipeline.OpaqueGrab = true;
float h = ocean.HeightAt(x, z); ocean.Sample(x, z, out var s);   // s.Height, Normal, Velocity, Displacement, Jacobian
ocean.Wake(bow, heading, speed, beam);                           // every frame for a moving hull
ocean.Shore = shoreMap;                                          // OceanShoreMap: depth + openness (swell dies on the shelf)
ocean.RegionMap = regions; ocean.Regions[0] = OceanRegionLook.Rotfen;   // per-pixel region looks (Cinderwaste, Frostmark, River, Lake)
w.Environment.Pipeline.TransparentAfterResolve = true;           // with MSAA: the sea single-sampled after the resolve (~40 % cheaper)
physics.Water = new OceanWater(ocean.Waves);                     // Physics3D water: height, normal, orbital velocity, acceleration
physics.SetBuoyancy(ship, OpenHull.FromMesh(hullPositions, opts).ShapeBuoyancy());   // the hull's real shape in the waves
```

Gate: `dotnet run -c Release tools/check_ocean.cs` (`--cpu-only`: the Core half + the karve's sea-keeping on Physics3D;
`--only cpu,seakeep,verify,look,karve,gl,tar,wm,cost`). Sketch: `sketches/ocean_test.cs --scene noon|golden|night|storm|shallows|
boat|wake|under|far [--ship karve] [--region fen|cinder|frost|river|lake]`. Engine pieces the ocean added for everyone:
`Material.FastShadowFilter`, `RenderPipelineSettings.TransparentAfterResolve`, `Texture.UpdateLayer(…, streamed: true)` (GL
pixel-unpack uploads), `RigidBodyDesc.Inertia`, `CharacterDesc.StickToPlatforms`.

---

## Cloth and wind (capes, sails, banners; the engine wind field) — **docs/native/cloth.md**

[wyrdmark-cloth] `ClothComponent`: XPBD cloth with small steps (stable 30–240 Hz), pins on joints / any node, tethers,
aerodynamics in the RELATIVE wind (a running wearer streams the cape back, a ship's sail fills with the apparent wind;
`Stats.AeroForce` is its pull), tapered-capsule / sphere / box / plane proxies with friction (or `AddPhysicsColliders`
from `Collider3D`s), distance LOD + off-screen freeze + sleeping, stepped by `ClothSystem` on the job workers after the
animators (no per-frame code), or batched on the GPU (WebGPU compute: one dispatch + one draw per material). The solver
(`ClothAsset`, `ClothSim`) and `WindField` live in **BdvEngine.Core** (servers sample the same wind).

```csharp
var asset = ClothAsset.Grid("cape", 7, 10, layout);   // or FromMesh(positions, tris, pin) / FromConstraints(exported data)
var cape = new ClothComponent(asset, material, new ClothParams { Weight = 1.1f }, template: exportedMesh);
cape.Anchors[0] = anim.Joint("chest"); cape.BindRest(heroRoot);          // rest pose → anchor space (skin bind pose)
cape.AddCapsuleRest(anim.Joint("spine")!, heroRoot, a, b, 0.145f); cape.AddGround(anim.Joint("root")!, 0.03f);
node.AddComponent(cape); heroRoot.AddChild(node);                         // ClothSystem does the rest
WindField.Default.Strength = 0.55f; WindField.Default.SpawnGust(0.9f, player, 2);   // gust fronts, turbulence, zones
WindShader.Install();                                                     // GLSL: vec4 bdvWind(vec3 worldPos)
```

Gate: `dotnet run -c Release tools/check_cloth.cs` (`--cpu-only`: the in-process half in seconds). Sketch:
`sketches/cloth_test.cs --scene capes|run|clip|sail|banners|rig` (WYRDMARK's exported hero, capes, karve and banners).

---

## Navmesh and agents

Pathfinding over a walkable surface **baked from the collision world**, not authored. Place
geometry, re-bake, and navigation matches what a character can actually walk on — there is no
second representation of the level to keep in sync.

```csharp
// after the world is built and its colliders are registered
w.Scene.RebakeMatrices();
var nav = NavMeshBuilder.Build(new NavBakeSettings
{
    Bounds = new Bounds(new Vector3(-40, -5, -40), new Vector3(40, 20, 40)),
    CellSize = 0.4f, AgentRadius = 0.35f, AgentHeight = 1.8f,
    SlopeLimitDegrees = 50f, StepHeight = 0.45f,
});

var path = new List<Vector3>();
if (nav.FindPath(from, to, path)) { }        // world waypoints, already funnelled straight
nav.NearestPoint(clicked, out var onMesh);   // snap a click onto the mesh
nav.IsWalkable(p);                           // can something stand here
```

An agent walks it, steering a `CharacterController` when there is one so gravity, slopes and steps
stay the controller's job:

```csharp
var agent = new NavAgent(nav) { Speed = 3.5f };
npc.AddComponent(agent);
agent.SetDestination(target);

if (agent.Arrived) { }
if (agent.PathFailed) { }   // asked and impossible — NOT the same as Arrived
```

**Match the bake to the controller.** `SlopeLimitDegrees` and `StepHeight` should mirror the
`CharacterController`'s, or the mesh promises routes the controller then refuses to walk, and
agents stall against a step the path says is fine.

**The bake reads the physics world.** A purely visual mesh with no collider is invisible to it —
usually what you want, occasionally a surprise. Bake *after* `RebakeMatrices()`, since collider
bounds come from baked transforms.

**How it works, and the two settings that decide everything:**

1. A ray down per cell finds the floor, its height and its slope.
2. A ray up rejects cells without `AgentHeight` of headroom.
3. The walkable set is **eroded by `AgentRadius`**, treating a drop taller than `StepHeight` as an
   edge — that is what keeps paths a body's width from walls and off ledges.
4. Cells merge into maximal rectangles: convex polys, far fewer nodes. On the gate scene, 10,868
   walkable cells become **28 polygons** — a 388x smaller graph than A* on the grid.
5. Rectangles sharing an edge within `StepHeight` are linked as portals.

Paths are then A* over polygons plus a funnel over the portals, so waypoints land on corners rather
than one per polygon — the gate's cross-scene route is 4 waypoints, not 28.

**Polygons are axis-aligned rectangles.** The honest limitation: a diagonal wall becomes a staircase
of rectangles rather than one angled polygon, so the mesh carries more polys than a Recast-style
build would. Paths are still straight, because the funnel works on portal segments, not polygon
shapes.

### Off-mesh links — jumps, drops, ladders, doors

A navmesh without them is only as connected as the walkable surface, so an obvious hop down is a
dead end and two rooftops a metre apart are separate worlds.

```csharp
// generated from geometry: probes outward from every open edge
NavMeshBuilder.GenerateLinks(nav, new NavLinkSettings
{
    MaxJumpDistance = 3f, MaxDropHeight = 4f, MaxJumpUp = 0.8f,
});

// or placed by hand, for a door, a ladder, a teleporter
nav.AddLink(bottomOfLadder, topOfLadder, NavLinkKind.Climb, bidirectional: true);
```

Ask for the richer path when you need to know *which* transitions are links:

```csharp
var path = new NavPath();
nav.FindPath(from, to, path);
if (path.UsesLinks) { }
foreach (var wp in path.Waypoints)
    if (wp.IsLinkStart) { /* wp.Link.Kind: Jump | Drop | Climb | Custom */ }
```

`NavAgent` traverses them automatically — arcing over a `Jump`, moving straight along a `Drop` —
and exposes `TraversingLink` so you can drive an animation. It bypasses the `CharacterController`
mid-link deliberately: the controller exists to keep a body grounded and out of walls, and a jump
is exactly when both are wrong.

**Costs discourage, they don't forbid.** `CostMultiplier` above 1 makes the pathfinder walk around
when walking around is reasonable; an agent that leaps at every opportunity looks broken. Drops
default cheaper than jumps, because dropping off a ledge is usually the natural move.

**Drops are one-way.** Falling is not reversible, so a generated `Drop` links downward only.

**Generation is conservative on purpose.** A ray at chest height must be clear between the two ends
before a link is added — two polygons either side of a wall are near each other and unconnected,
which is precisely the shape the generator hunts for, so without that check it links straight
through walls. At most one link is kept per polygon pair, or a long ledge facing another produces
one per sample.

### Local avoidance — crowds that don't walk through each other

On by default for every `NavAgent`. Each agent solves its path in isolation, so without this a
crowd interpenetrates freely.

```csharp
agent.Avoidance = true;      // default
agent.Radius = 0.35f;        // match the character's collider
agent.YieldsToOthers = true; // false for a player or scripted mover: others take the full dodge

AvoidanceWorld.NeighbourDistance = 6f;   // how far to look
AvoidanceWorld.MaxNeighbours = 8;        // nearest N dominate; the rest are cost without effect
AvoidanceWorld.TimeHorizon = 2f;         // seconds of lookahead
```

It's **ORCA** (reciprocal velocity obstacles), not repulsion forces. A repulsion force is three
lines and fails exactly where avoidance matters: two agents head-on push straight back along the
line joining them, so they slow, stop and jitter instead of stepping aside. ORCA is reciprocal —
each agent assumes the other takes half the correction — so they pick opposite sides and pass
smoothly with no communication.

Avoidance adjusts the *velocity*, then the `CharacterController` resolves walls and slopes as
usual. Agents mid-link drop out of it: they're airborne on a fixed trajectory, and steering them
would break the jump.

**`AvoidanceWorld.SymmetryBreaking` exists for a real reason.** ORCA is deterministic and
reciprocal, so perfectly symmetric situations produce perfectly symmetric answers — twelve agents
ringed around a point, all crossing the middle, each compute the mirror of their neighbour's
solution and the crowd locks solid, correctly avoiding each other forever without progress. That
exact case deadlocked at 0 of 12 arrived, none overlapping. A tiny per-agent nudge, derived from
registry slot so it stays reproducible, breaks the tie. Set it to 0 only if you want exact
symmetry.

Measured on the gate's 12-agent ring crossing: closest approach **0.00m → 0.70m** (bodies are
0.70m combined), overlapping steps **61 → 0**, and the crowd clears in **1.29x** the time of
walking straight through.

**Not covered**: avoidance of static obstacles (the navmesh and the controller handle those),
crowd density fields, formation movement.

**Not covered**: dynamic obstacle carving, area costs, and partial paths toward an unreachable goal — `FindPath` fails outright rather than returning its best effort,
which is deliberate: a pathfinder that quietly approximates sends agents walking confidently into
walls.

The mesh is baked, not authored, so it is **not** part of `.scene.json` — bake it after loading.

Gate: `dotnet run tools/check_navmesh.cs`

### [wyrdmark-nav] Streamed navigation for open worlds — **docs/native/nav.md**

For a streamed world (WYRDMARK's 10 km disc, MALLEUS's valley later) use `BdvEngine.Navigation` (BdvEngine.Core: servers
plan and steer too) instead of one baked `NavMesh`: `NavWorld` builds a tile per stream chunk per agent type on the job
graph from `TerrainData` heights + Physics3D static colliders (`PhysicsShape.Geometry`) + game sources, rebuilds only the
touched tiles when the ground is dug or a piece is built / demolished (`TerrainData.Edited`, `PhysicsWorld3D.StaticChanged`),
and answers thread-safe path queries (hierarchical across tiles, partial towards unreachable goals, auto jump / drop links,
game door / ladder links, water and shore areas). `NavCrowd` steers creatures (ORCA + the mesh's walls, WYRDMARK's turn-then-
move gait and stuck rule; 0 B per update). `NavDebugDraw` (BdvEngine) draws it. `Orca` now lives in BdvEngine.Core (same
namespace) with an allocation-free span solver.

```csharp
var nav = new NavWorld(new NavWorldSettings { TileSize = 32, SeaLevel = 0 }) { Terrain = terrain, Physics = physics };
int type = nav.AddType(new NavAgentType { Name = "medium", Radius = 0.45f, Height = 2.3f, CellSize = 0.25f }).Index;
streamer.Add(nav.StreamLayer("nav", radius: 160));   nav.Update();   // every tick
nav.FindPath(type, from, to, path);                                  // any thread
```

Gate: `dotnet run -c Release tools/check_nav.cs` (`-- --only visual` for the debug view on the gate's backend).

---

## Spatialised audio

Sounds placed in the world, attenuated and panned by where they are relative to the listener. The
listener follows the camera automatically.

```csharp
AudioManager.Load("water", "assets/water.wav");        // WAV, mono for 3D (see below)

// one-off at a world position
AudioManager.PlayAt("thud", hitPoint);

// or attached to an object, so it follows the object around
var falls = new SimObject(w.NextId(), "waterfall");
falls.Transform.Position = new Vector3(14, 2, -30);
falls.AddComponent(new AudioSourceComponent
{
    Clip = "water", Loop = true, PlayOnLoad = true,
    ReferenceDistance = 6f, MaxDistance = 60f,
});
w.Add(falls);
```

**Mono clips only, for anything spatial.** OpenAL will not position a stereo buffer — it plays it
flat, at full volume, ignoring the listener entirely. A "why is my 3D sound not 3D" bug is almost
always a stereo WAV.

**`ReferenceDistance` is the knob that matters.** It is the distance at which the sound is at full
volume, and everything scales from it: a footstep wants ~1, a waterfall ~15. Reaching for `Rolloff`
first is the usual mistake.

```csharp
falls.Falloff = AudioFalloff.Inverse;   // physical, clamped — the default
                 AudioFalloff.Linear;   // exactly silent at MaxDistance, if a designer needs that
                 AudioFalloff.None;     // full volume everywhere
```

**Voices are managed for you.** Inaudible one-shots and anything beyond its `MaxDistance` are
skipped, loops go virtual instead of dying, and when all `MaxVoices` are busy the lowest priority /
quietest gives way (see *Voice management* below). `Spatial.GainAt(distance)` / `src.AudibleGain`
still predict exactly what OpenAL will play, for your own decisions.

**Doppler is free but off-ish by default.** `AudioSourceComponent` derives velocity from how far its
owner moved since the last frame, so anything that moves gets Doppler without reporting a speed.
Tune with `AudioManager.DopplerFactor` (0 disables) and `SpeedOfSound`.

**The listener** is the camera unless you say otherwise:

```csharp
AudioManager.AutoListenerFromCamera = false;
AudioManager.SetListener(player.Position, player.Forward, Vector3.UnitY, player.Velocity);
```

Orientation matters as much as position — a stale forward vector puts sounds on the wrong side of
your head even when the position is right.

Audio sources **serialise into `.scene.json`** (`"type": "audio"`), so placed ambience is authored
content like everything else. With no audio device every call is a graceful no-op; audio never
takes a game down.

**Not covered**: per-source occlusion *raycasts* (the per-source filter is there —
`handle.SetLowPass(hz)`, see *WebAudio-style audio* — you decide when a wall is in the way) and reverb
*zones* (there is a global `Muffle` and `SetReverb` preset — swap them as the player changes rooms),
streaming long music files through `Play` (use `AudioManager.PlayStream`, below). MP3 and Ogg Vorbis load like WAV (`Load`,
`LoadAsync`); for HRTF, cones, air absorption, occlusion raycasts and reverb zones see `SpatialAudio` — `docs/native/audio.md`.

Gate: `dotnet run tools/check_audio3d.cs` — makes noise while it runs.

## Procedural audio — sounds from code

You can make a game's whole soundscape with no audio files: write a **recipe** (a lambda that
builds a signal from oscillators, noise, envelopes, filters, resonators and effects), render it
offline into a `Sound`, load it as a clip. Rendering is fast (the demo's 23 sounds, 48 s of audio, render in ~0.7 s) and
**deterministic**: same recipe + seed = same samples, bit for bit.

```csharp
// render → load → play. Reads like a WebAudio patch.
var whoosh = Synth.Render(0.45f, s =>
    s.Noise().BandPass(s.Ramp((0, 500), (0.17f, 2800), (0.42f, 600)), q: 2.2f)   // sweeping band of air
             .Gain(s.Ramp((0, 0), (0.16f, 1), (0.42f, 0))));
AudioManager.Load("whoosh", whoosh.Normalize());
AudioManager.Play("whoosh");

var clang = Synth.Render(1.6f, s =>
    s.Strike(380, Modes.Plate, decay: 1.4f, hardness: 0.9f)        // the ring
  + s.Noise().HighPass(4000).Env(0.0005f, 0.03f) * 0.3f);          // the tick of contact
AudioManager.Load("clang", clang.Normalize());
AudioManager.PlayAt("clang", hitPoint, new() { PitchVariation = 0.06f });
```

**You can't hear it — measure it.** `sound.Describe()` prints duration, peak, RMS, DC, spectral
centroid, dominant frequency and how long it actually rings. `AudioAnalysis.SaveSheet(path, ...)`
writes a PNG with a waveform and spectrogram per sound — look at it like a screenshot.
`sound.SaveWav(path)` for a human to listen to.

```
metal_clang  1.60s mono peak=0.90 rms=0.043 dc=+0.0001 centroid=787Hz dominant=380Hz rings=0.83s
```

**Balance a mix by loudness, not by peak or RMS** (ITU-R BS.1770-4 / EBU R128, K-weighted — the same numbers a
console or streaming loudness spec checks): `AudioAnalysis.Loudness(s)` = integrated LUFS (gated),
`LoudnessCurve(s, window, hop)` (0.4 s momentary, 3 s short-term, 0.05 s for clicks), `MomentaryMax(s)` /
`ShortTermMax(s)`, `TruePeakDb(s)` (4× oversampled dBTP). Put music beds at one integrated level, place every one-shot
on a ladder relative to it (loudest 50 ms for clicks, loudest 400 ms for cues), keep true peaks under −1 dBTP.
RMS overweights bass a listener hardly hears; peak says nothing about how loud a 5 ms click lands.
`AudioAnalysis.SaveSheet(path, labels, sounds)` is the sheet with parallel lists (callable from TS scripts).
Gate: the loudness checks in `tools/check_synth.cs` (997 Hz calibration −3.01 LUFS, gating, true peak).

**Measure a whole game session**: run the game with `BDV_AUDIO_CAPTURE=/abs/session.wav` (records what the live Web
Audio context renders; standard projects take `--mute` to play it silently) and
`dotnet run sketches/audio_report.cs -- /abs/session.wav --seg 10 --sheet /abs/sheet.png --marks "0:boot,12:map"` —
integrated / short-term / momentary loudness, true peak and band balance per segment, plus a spectrogram sheet.

### The recipe toolkit (`s` is the `SynthContext`, every result is a `Sig`)

| | |
|---|---|
| oscillators | `s.Sine(f)`, `s.Saw(f)`, `s.Square(f)`, `s.Pulse(f, width)`, `s.Triangle(f)` — saw/square/pulse are band-limited (polyBLEP) |
| FM | `s.Fm(f, ratio, index)`; or any phase modulation: `s.Sine(220, pm: s.Sine(440) * 3)` |
| noise | `s.Noise()` white, `s.Pink()`, `s.Brown()`, `s.Dust(perSecond)` random clicks, `s.Impulse(at)` |
| envelopes (0..1) | `s.Env(attack, decay, hold)` (exponential, −60 dB at `decay`), `s.Adsr(a, d, s, r, gate)`, `s.Line(a, b, t)`, `s.Exp(a, b, t)` (for pitch/cutoff sweeps), `s.Ramp((t, v), ...)` |
| instruments | `s.Pluck(f, decay, brightness, pick)` (Karplus–Strong, tuned to < 1 cent), `s.Strike(f, Modes.X, decay, hardness)`, `s.Modal(exciter, f, Modes.X, decay)`, `s.Bell(f)`, `s.Voice(pitch, Vowel.A, Vowel.O, morph)` (formants) |
| filters (`Sig.`) | `.LowPass(f, q)`, `.HighPass`, `.BandPass`, `.Notch`, `.Peak(f, dB, q)`, `.LowShelf(f, dB)`, `.HighShelf`, `.LowPass24`, `.OnePole(f)`, `.Formant(vowel)` |
| shaping | `.Drive(amount)` (tanh), `.Fold`, `.Clip`, `.Crush(bits, downsample)`, `.Map(x => ...)` |
| time / space | `.At(seconds)` (place an event), `.Delay(time, feedback, wet, damp)`, `.Reverb(decay, wet, damp, predelay)`, `.ReverbStereo(...)`, `.Convolve(s.Room(decay))`, `.Pan(p)` |
| mixing | `a + b`, `a * b` (ring mod / VCA), `a * 0.5f`, `.Gain(sig)`, `.Db(-6)`, `s.Mix(list)`, `list.Sum()` |
| per-take randomness | `s.Rand(lo, hi)`, `s.RandInt`, `s.Pick(...)`, `s.Chance(p)` |
| music helpers | `Synth.Note("C#4")`, `Synth.Midi(69)` |

Mode sets for `Strike`/`Modal`: `Modes.Plate` (swords, armour, pans), `Modes.Bar` (anvil, chain),
`Modes.Bell` (Risset's bell), `Modes.Wood` (knocks, doors), `Modes.Glass`. Vowels: `Vowel.A/E/I/O/U`,
`.Scale(1.35f)` for a small throat (goblin), `.Scale(0.8f)` for a big one (ogre).

**Every parameter is a number OR a signal.** `s.Sine(220)` and `s.Sine(220 + 8 * s.Sine(5))`
(vibrato) are the same call; `.LowPass(s.Exp(4000, 120, 0.9f))` is a closing filter. That's how
sweeps, whooshes, growls and zaps are built.

**Place events in time with `.At(t)`.** Every generator starts at 0 and lasts the whole render:

```csharp
var lute = Synth.Render(3f, s => s.Mix(
    new[] { "D4", "F4", "A4", "D5" }.Select((n, i) => s.Pluck(Synth.Note(n), decay: 1.6f).At(i * 0.3f))));
```

`Sound` post-processing (each returns a new Sound): `.Normalize(0.9f)`, `.Gain`, `.FadeIn/FadeOut`,
`.Trim()` (silence), `.RemoveDc()`, `.Reverb(decay, wet)` (bakes a tail, extending the clip),
`.Apply(sig => sig.LowPass(800), tail)` (any Sig chain over an existing clip), `.Concat`,
`.ToMono()`, `Sound.FromWav(path)`, `.SaveWav(path)` (16-bit or `bits: 32` float).
`Synth.RenderStereo(sec, s => (left, right))` for music and beds.

### Variations — so it never sounds like one sample on repeat

```csharp
AudioManager.Load("step", Synth.Variations(6, 0.28f, s =>
    s.Noise().LowPass(s.Rand(500, 800)).Env(0.001f, 0.07f)                       // heel
  + s.Noise().BandPass(s.Rand(1800, 3200)).Env(0.004f, 0.08f).At(s.Rand(0.03f, 0.06f)) * 0.12f));
AudioManager.Play("step");      // a random take each time, never the same one twice running
```

Anything drawn from `s.Rand` (and all noise) differs per take. Combine with
`PitchVariation`/`VolumeVariation` on the play for even more spread.

### Playing: options, handles, buses

```csharp
var h = AudioManager.PlayAt("torch", pos, new() {
    Loop = true, Volume = 0.6f, ReferenceDistance = 2, MaxDistance = 25,
    PitchVariation = 0.05f, VolumeVariation = 0.2f, Priority = 1, FadeIn = 0.5f, ReverbSend = 0.6f });
h.SetPosition(p); h.SetVolume(0.3f); h.SetPitch(1.2f); h.FadeTo(0f, 2f);
h.Stop(fadeSeconds: 0.5f);                          // ends a loop without a click

AudioManager.Play("click", new() { Channel = AudioChannel.Ui, Pan = -0.5f });
AudioManager.PlayMusic("theme", volume: 0.7f, fade: 2f);   // crossfades from the current track

AudioManager.MasterVolume / SfxVolume / MusicVolume / AmbienceVolume / UiVolume = 0.8f;
AudioManager.LoadPcm("blip", floats, 44100);        // raw samples; REPLACES (stops users first)
```

Option structs have sensible defaults — write only what you change: `new() { Loop = true }`.

### Voice management (on by default)

- At most `AudioManager.MaxVoices` (32) sounds hold a real voice. When full, the lowest
  `Priority` gives way, then the quietest (`StealPolicy = VoiceSteal.Oldest` to prefer age); if the
  newcomer is the weakest, it's the one dropped.
- **Inaudible sounds aren't started**: below `MinAudibleGain` (1%) at the listener, or **beyond
  their `MaxDistance`** (`CullBeyondMaxDistance`, on by default — OpenAL's clamped curve never drops
  below 1% at the defaults, so without this every far torch would hold a voice forever).
- **Loops go virtual instead of dying**: out of earshot or outranked, a loop releases its voice but
  keeps its clock, and comes back (at the right point in the loop) when the listener walks up.
  `handle.IsVirtual` tells you; everything else on the handle works the same.
- Per clip: `AudioManager.ConfigureClip("hit", maxInstances: 3, minInterval: 0.03f)` — the oldest
  copy gives way, and ten hits in one frame become one.
- `AudioManager.Stats` (real / virtual / stolen / skipped / throttled) for an overlay.

### Muffle and reverb on the mix

```csharp
AudioManager.Muffle = 0.8f;                         // underwater, stunned, behind a door: glides there
AudioManager.SetReverb(ReverbPreset.Cave, mix: 0.4f);   // Room, Hallway, StoneCorridor, Cave, Arena, Forest, Underwater
AudioManager.EffectsBackend;                        // which one you got — see below
```

The muffle applies to Sfx and Ambience (and Music if `MuffleMusic`), never Ui. Reverb send is per
play (`ReverbSend`, default 1 for Sfx/Ambience, 0 for Music/Ui).

**Backends — know which one you're on.** `AudioManager.EffectsBackend` says:

| backend | when | muffle | reverb |
|---|---|---|---|
| `EFX (OpenAL Soft)` | the default everywhere, Apple Silicon included (the engine ships `Silk.NET.OpenAL.Soft.Native` 1.23.1, which has an osx-arm64 build) | real low-pass on every source | aux-slot reverb with the EFX presets |
| `ASA (Apple OpenAL)` | macOS when OpenAL Soft can't load, or with `PreferOpenALSoft = false` | per-source occlusion (a low-pass, −40 dB at 1) | Apple's room reverb, picked by the preset's decay |
| `none` | anything else | volume duck (−6 dB at 1) | **no-op** — bake it: `sound.Reverb(...)` |

Baking is also right for a sound that should always be "in a cave" regardless of the mix.

### Ambient beds — ambience that never loops audibly

```csharp
var cave = new AmbientBed("cave", seed: 3)
    .Drone("cave_tone", volume: 0.5f, wobble: 0.4f)          // loops whose levels drift independently
    .Drone("wind", volume: 0.3f, wobble: 0.7f)
    .Scatter("drip", minGap: 0.8f, maxGap: 4f, radius: 12f)  // one-shots at random times, placed around you
    .Scatter("growl", 15f, 40f, volume: 0.35f, radius: 30f, minRadius: 18f);
cave.Start(fadeIn: 3f);
cave.Stop(fadeOut: 2f);              // crossfade beds when the player changes area
cave.Plan(60f);                      // exactly when each scattered sound will fire — check without listening
```

Scattered sounds with a `radius` are positioned in 3D, so those clips must be **mono**.

### Testing audio without ears

`AudioManager.InitLoopback()` (OpenAL Soft only) opens a device that renders into a buffer instead
of the speakers; `AudioManager.RenderMix(seconds)` returns the stereo mix, advancing fades and beds
in step. That's how the gate *measures* the muffle (−50 dB above 4 kHz), the reverb tail and the
panning, silently. `AudioManager.Disabled = true` forces the no-device path (servers, CI).

**Rules that matter:**

- **Mono for anything positioned** (`PlayAt`, `AudioSourceComponent`, `Scatter` with a radius).
  `Synth.Render` is mono; `RenderStereo` is for music and beds.
- **Normalize.** Recipes sum freely; end with `.Normalize()` (0.9 peak). Values beyond ±1 clip when
  loaded.
- **Give tails room.** `.Reverb`/`.Delay` on a `Sig` can't outlast the render — render longer, or
  bake with `Sound.Reverb`, which extends the clip.
- **`ReferenceDistance` and `MaxDistance` per play** decide audibility as well as loudness; with
  culling on, a sound past `MaxDistance` is not started.

**Not covered**: real-time synthesis (everything renders offline into clips — fine for SFX,
beds and stingers; no live parameter modulation of a playing synth — but a playing clip's *filter*
can be changed and glided live, see *WebAudio-style audio*). Streaming, MP3/Ogg and HRTF: `docs/native/audio.md`.

Gates: `dotnet run tools/check_synth.cs` (silent: loopback + muted device);
`dotnet run sketches/synth_demo.cs` renders 23 sounds to `shots/synth/` (+ `sheet.png`) and checks each.

## WebAudio-style audio — offsets, scheduling, filters, gains, pan law, compressor

Everything a WebAudio graph does in a TS prototype, on a handle, opt-in (defaults unchanged), and
measured against Chrome's own WebAudio by `tools/check_audiofx.cs`. **Porting a TS game's actual
WebAudio code** (nodes, AudioParam automation, OfflineAudioContext)? Use the Web Audio API itself —
next section, `BdvEngine.WebAudio`.

```csharp
// src.start(ctx.currentTime + 0.5, 1.25): scheduled start + offset into the clip
double t = AudioManager.Time;                                       // ctx.currentTime (device sample clock)
AudioManager.Play("drums", new() { Loop = true, StartAt = t + 0.5 });
AudioManager.Play("bass",  new() { Loop = true, StartAt = t + 0.5 });          // same sample as the drums
AudioManager.Play("pad",   new() { Loop = true, RandomOffset = true });         // a loop at a random phase
AudioManager.Play("intro", new() { StartAt = t + 0.1, Channel = AudioChannel.Music });
AudioManager.Play("theme", new() { StartAt = t + 0.1 + AudioManager.ClipSeconds("intro"), Loop = true,
                                   Channel = AudioChannel.Music });             // intro -> loop, sample-exact
using (AudioManager.StartTogether()) { AudioManager.Play("a"); AudioManager.Play("b"); }   // same sample, now

// BiquadFilterNode: per-source filter, live, glidable
var h = AudioManager.PlayAt("torch", pos, new() { Loop = true, Filter = AudioFilter.LowPass(900) });
h.SetLowPass(4000, glideSeconds: 0.3f);                     // walk round the corner: it opens up
h.SetFilter(AudioFilter.HighPass(300).Then(AudioFilter.LowPass(3000, q: 6)));   // a.connect(b)
h.ClearFilter(glideSeconds: 0.2f);
h.FilterBackend;                                            // "exact" | "efx-shelf" | "asa-occlusion" | ...

// gains above 1, per bus, after everything
AudioManager.MaxSourceGain = 4;                             // lift OpenAL's per-source clamp (+12 dB)
AudioManager.MasterVolume = 1.5f; AudioManager.SetBusVolume(AudioChannel.Music, 2f);
AudioManager.ListenerGain = 2f;                             // whole mix, never clamped

// StereoPannerNode / PannerNode('equalpower') levels, no correction tables
AudioManager.PanLaw = AudioPanLaw.WebAudio;

// DynamicsCompressorNode on the final mix (Chrome's kernel: same curve, makeup, attack/release)
AudioManager.MasterBus = true;                              // before audio starts: first line of the program
AudioManager.Compressor = new AudioCompressor();            // WebAudio defaults; or { Threshold = -5, Knee = 4, Ratio = 14, ... }
float gr = AudioManager.Compressor.Reduction;               // node.reduction
Console.WriteLine(AudioManager.Describe());                 // what this device can do, one line
```

| WebAudio | BdvEngine |
|---|---|
| `ctx.currentTime`, `ctx.sampleRate` | `AudioManager.Time`, `AudioManager.SampleRate` |
| `ctx.decodeAudioData` / `createBuffer` | `AudioManager.Load(name, "x.wav")`, `Load(name, Synth.Render(...))`, `LoadPcm(name, floats, rate)` |
| `src = createBufferSource(); src.loop = true` | `new PlayOptions { Loop = true }` (handle = the source) |
| `src.playbackRate.value = r` | `Rate = r` / `h.SetPitch(r)` |
| `src.start(when, offset)` | `StartAt = when, Offset = offset` (`RandomOffset = true` for a random phase) |
| `a.start(t); b.start(t)` | same `StartAt` → same sample; or `using (AudioManager.StartTogether()) {...}` |
| `src.stop()` / `onended` | `h.Stop()`, `h.Stop(fadeSeconds)` / poll `h.IsPlaying()` |
| `gain.gain.value = v` | `Volume = v` / `h.SetVolume(v)` |
| `gain.gain.linearRampToValueAtTime(v, t)` | `h.FadeTo(v, seconds)` |
| `createBiquadFilter()` type / frequency / Q / gain / detune | `AudioFilter.LowPass(f, q)` … (`Type`, `Frequency`, `Q`, `Gain`, `Detune`) — Q in dB for low/high-pass, like WebAudio |
| `filter.frequency.setTargetAtTime(f, …)` | `h.SetFilter(AudioFilter.LowPass(f), glideSeconds)` |
| `filter.getFrequencyResponse` | `filter.ResponseDb(hz, sampleRate)` (and `FallbackResponseDb` for the EFX fallback) |
| `createStereoPanner(); pan.value = p` | `Pan = p` / `h.SetPan(p)` with `AudioManager.PanLaw = AudioPanLaw.WebAudio` |
| `createPanner()` (equalpower, inverse distance) | `PlayAt(name, pos, new() { ReferenceDistance, MaxDistance })` + the WebAudio pan law; listener = `AudioManager.SetListener` (auto from the camera) |
| bus = a `GainNode` per group | `AudioChannel` buses: `SetBusVolume(AudioChannel.Music, v)`, `MusicVolume`, … |
| master `GainNode` above 1 | `MasterVolume` / buses above 1 need `MaxSourceGain`; `ListenerGain` is unclamped |
| `createDynamicsCompressor()` before `destination` | `AudioManager.Compressor = new AudioCompressor { ... }` (+ `MasterBus = true` for live output) |
| `createConvolver()` / reverb send | `AudioManager.SetReverb(ReverbPreset.Cave, mix)`, `ReverbSend` per play; or bake `sound.Reverb(...)` |
| `OfflineAudioContext` | `AudioManager.InitLoopback()` + `RenderMix(seconds)` (the real mixer, into a buffer) |

**Scheduling.** On OpenAL Soft `StartAt` is sample-accurate (AL_SOFT_source_start_delay on the
device clock; `AudioManager.SampleAccurateStart`). The start is the output frame nearest `StartAt`;
sounds with the same `StartAt` share a sample, and `StartAt + n / SampleRate` lands exactly `n`
samples later — chain clips with `AudioManager.ClipSeconds(name)` (double; `ClipDuration` is a float). OpenAL Soft starts delayed voices on a 4-frame grid — the engine keeps the clip's
timeline exact anyway: a voice whose samples are in memory is padded with 1–3 frames of silence, any
other skips its first 1–3 samples (and OpenAL fades it in over 64 samples, as it does for every start
with an `Offset` — WebAudio starts hard). Without the extension (Apple's OpenAL) starts snap to the next
update and the offset is advanced by the lateness, so layered loops stay in phase.
`h.IsScheduled`, `h.StartTime`.

**Filters.** `AudioFilter` is WebAudio's `BiquadFilterNode`: all eight types, Chrome's coefficient
formulas — the gate matches Chrome's `getFrequencyResponse` to 0.0000 dB and the impulse response
of a filtered voice *rendered by the mixer* to 2e-7. That exact path runs the clip through the
engine's biquads in an OpenAL Soft callback buffer (a "software voice"); OpenAL then pans,
attenuates, reverberates and resamples as usual (a sound at pitch r is filtered at f/r in its own
time base so it lands on f). It needs the clip's samples: `Load(name, Sound)` keeps them, WAV clips
are re-read on first use (`AudioManager.PrepareFilters("name")` at load avoids the hitch), raw
`LoadPcm` clips only with `AudioManager.RetainPcm = true`. Otherwise — or with
`AudioManager.ExactFilters = false`, or on OpenAL Soft builds without callback buffers — the filter
becomes OpenAL Soft's EFX direct filter, which is *not* a cutoff filter but two fixed shelves
(5 kHz high shelf, 250 Hz low shelf): the engine fits them to the WebAudio curve. Good for "muffled
/ thin", ~4 dB off a 1 kHz low-pass's slope; shelves/peaking/notch/all-pass need the exact path.
Apple's OpenAL turns a low-pass into occlusion; no backend → no filter. `h.FilterBackend` says which.
Giving a playing plain voice a filter switches it to a software voice at the same sample (seamless).

**Gains above 1.** OpenAL clamps every source's final gain (instance × bus × master) at AL_MAX_GAIN
= 1 — why `MasterVolume = 2` did nothing — and that stays the default. `MaxSourceGain = 4` lifts the
ceiling to +12 dB (OpenAL Soft: AL_MAX_GAIN per source; elsewhere sources are scaled down and the
listener gain up). `ListenerGain` multiplies the whole mix after the clamp; the engine never writes
it until you set it (code that set OpenAL's listener gain itself keeps working).

**Pan law.** OpenAL Soft pans its own way: a centred mono sound plays at 0.596 per channel, a flat
`Pan` is a point on an arc with front angles scaled ×1.5 (fully one-sided past ±0.87). WebAudio is
equal-power (0.707 at centre, cos/sin) and up-mixes an unpanned mono sound at 1.0 on both channels.
`AudioManager.PanLaw = AudioPanLaw.WebAudio` reproduces WebAudio exactly (gate: 1e-7 per channel vs
Chrome's StereoPanner and PannerNode-equalpower, incl. distance): flat pans, unpanned mono, positioned
sounds (azimuth from the listener frame, folded to the front, placed head-relative at the true
distance so attenuation and Doppler are kept) and stereo clips (straight to L/R; a panned one gets
StereoPanner's stereo-input formula in a software voice). Exact on OpenAL Soft's basic stereo output —
the default; `AudioManager.PanLawExact` is false under HRTF/UHJ.

**Compressor.** `AudioCompressor` is a port of Chrome's `DynamicsCompressorKernel`: static curve,
knee, automatic makeup gain (+3.66 dB for the defaults), 6 ms look-ahead, adaptive release,
metering. Gate vs Chrome: static curve 0.001 dB, step response 0.0007 dB, a sine burst 4e-5 — offline
and through the live mix. OpenAL can't process its own output, so live compression runs on the
**master bus**: with `AudioManager.MasterBus = true` (before audio starts; or assign `Compressor`
before loading any clip and the engine reopens the device that way) the game's sources live on an
OpenAL Soft loopback device that the real output device pulls through a callback — every OpenAL
feature (EFX reverb, filters, panning) stays, the compressor sees the whole mix, latency is only its
6 ms look-ahead. On the loopback test device `RenderMix` applies it directly. Also usable offline:
`new AudioCompressor().Process(samples, channels, sampleRate)`.

**Not covered**: sample-accurate *stop* times and AudioParam automation curves (fades and glides run
per update), filters on the reverb return, a compressor on Apple's OpenAL (no loopback device there).

Gate: `dotnet run tools/check_audiofx.cs` (silent: loopback device; the live master-bus check opens the
real output at listener gain 0). Reference numbers: `tools/baselines/audiofx_chrome_ref.json`, captured
from headless Chrome by `tools/baselines/audiofx_chrome_ref.mjs`.

---

## Web Audio API (`BdvEngine.WebAudio`)

The Web Audio API, spelled like the web API, so a TS game's audio engine ports **line by line** and
sounds like Chrome. The DSP is a port of Chrome 154's Blink WebAudio (`AudioParamHandler`, `OscillatorHandler`
+ `PeriodicWave`, `AudioBufferSourceHandler`, `Biquad`, `StereoPanner`, `Reverb`, `DynamicsCompressor`,
`RealtimeAnalyser`, `IIRFilter`, `WaveShaperHandler` + up/down-samplers, `AudioWorkletHandler`), rendered in
Chrome's 128-frame quanta with Chrome's pull model (silence propagation, tail times, finished chains disabled).
Measured against Chrome's own `OfflineAudioContext`: most nodes **bit-exact**; real Delvehold music / ambience /
sfx-bus renders within **4e-7** of Chrome (relative).

```csharp
using BdvEngine.WebAudio;            // next to BdvEngine.Three — no name clashes (Float32Array/Uint8Array are three's)

// offline (exact, synchronous: the Task is already completed when startRendering returns)
var oc = new OfflineAudioContext(2, Math.ceil(seconds * sr), sr);
var bus = oc.createGain();
bus.gain.value = 0.6 * 0.6 * 1.6;
bus.connect(oc.destination);
var src = oc.createBufferSource();
src.buffer = buf; src.playbackRate.value = 1.02;
var f = oc.createBiquadFilter(); f.type = "lowpass"; f.frequency.value = 2200; f.Q.value = 0.6;
var g = oc.createGain();
g.gain.setValueAtTime(0.3, t + dur); g.gain.linearRampToValueAtTime(0, t + dur + rel);
src.connect(f).connect(g).connect(bus);                 // connect() returns the destination, as in JS
src.onended = () => { src.disconnect(); f.disconnect(); g.disconnect(); };
src.start(t); src.stop(t + dur + rel + 0.02);
AudioBuffer outBuf = await oc.startRendering();
float[] L = outBuf.getChannelData(0).array;            // Float32Array view; .array = the raw float[]

// live: plays through the engine's OpenAL device, next to AudioManager sounds; no user gesture needed
var ctx = new AudioContext(new AudioContextOptions { latencyHint = "interactive" });   // or new AudioContext(new { latencyHint = "interactive" })
var osc = ctx.createOscillator(); osc.type = "sawtooth"; osc.frequency.value = 73.42;
var lfo = ctx.createOscillator(); lfo.frequency.value = 0.05;
var depth = ctx.createGain(); depth.gain.value = 50;
lfo.connect(depth); depth.connect(f.frequency);        // audio-rate modulation of an AudioParam
```

| JS / TS | C# |
|---|---|
| `new AudioContext({ latencyHint })` | `new AudioContext(new AudioContextOptions { latencyHint = "interactive" })` (or an anonymous object) — starts `"running"` |
| `new OfflineAudioContext(ch, len, sr)` | same (JS numbers: `Math.ceil(...)` passes straight in) |
| `ctx.currentTime / sampleRate / state / destination / listener` | same (`double`, `string`) |
| `ctx.resume() / suspend() / close()` → `Promise` | → `Task`, already completed: `ctx.resume(); onState();` or `await ctx.resume();` |
| `oc.startRendering()` → `Promise<AudioBuffer>` | → `Task<AudioBuffer>` (completed; `startRenderingAsync()` renders on a worker thread) |
| `ctx.addEventListener('statechange', fn)` / `ctx.onstatechange` | same (`Action`) |
| `ctx.createGain()` … `createBuffer(ch, len, sr)` / `createPeriodicWave(re, im)` | same; also `new GainNode(ctx, new GainOptions { gain = 0.5 })` etc. |
| `new AudioBuffer({ length, sampleRate, numberOfChannels })` | `new AudioBuffer(new AudioBufferOptions { length = …, sampleRate = …, numberOfChannels = 1 })` or `new AudioBuffer(new { length = n, sampleRate = sr, numberOfChannels = 1 })` |
| `buf.getChannelData(c)` | `Float32Array` LIVE view (writes reach the buffer); `.array` is the `float[]` |
| `buf.copyToChannel(f32, c, off)` / `copyFromChannel` | same; `Float32Array`, `float[]` or `double[]` |
| `node.connect(other)` / `node.connect(param)` | same; `connect(node)` returns the node so calls chain |
| `node.disconnect()`, `(node)`, `(node, out)`, `(node, out, in)`, `(param)`, `(out)` | same; not connected → `AudioException` (`e.name == "InvalidAccessError"`) |
| `osc.type = 'square'`, `filter.type = 'lowpass'` | same strings |
| `param.value = x` | same (= `setValueAtTime(x, currentTime)`, clamped to min/max like Chrome) |
| `setValueAtTime / linearRampToValueAtTime / exponentialRampToValueAtTime / setTargetAtTime / setValueCurveAtTime / cancelScheduledValues / cancelAndHoldAtTime` | same, returning the param |
| `src.onended = () => …` | same (`Action`); `addEventListener("ended", fn)` too |
| `analyser.getByteFrequencyData(new Uint8Array(n))` | same with three's `Uint8Array` / `Float32Array` (or `byte[]` / `float[]`) |
| `try { … } catch { }` around WebAudio calls | same: errors are `AudioException` with a JS `name` |
| `new Worker(url)` + `postMessage` / `onmessage` | `new JsWorker(Main)` where `static void Main(JsWorkerScope self) { self.onmessage = e => … self.postMessage(r); }`; replies via `worker.onmessage` (or just `Task.Run`) |
| `ctx.resume().then(() => …).catch(e => …)` | `ctx.resume().then(() => …).@catch(e => …)` (`using BdvEngine.Three;` — the shared JS Promise helpers on `Task`) |
| `ctx.createIIRFilter(ff, fb)`, `iir.getFrequencyResponse(hz, mag, ph)` | same (`double[]` coefficients; `float[]` or `Float32Array` arrays) |
| `shaper.oversample = '4x'` | same (`"none"`, `"2x"`, `"4x"`) |
| `await ctx.audioWorklet.addModule('fx.js')` + `new AudioWorkletNode(ctx, 'fx', opts)` | the module's `registerProcessor('fx', class …)` becomes `ctx.audioWorklet.registerProcessor<Fx>("fx")` with `class Fx : AudioWorkletProcessor { public static AudioParamDescriptor[] parameterDescriptors => …; public override bool process(float[][][] inputs, float[][][] outputs, IReadOnlyDictionary<string, float[]> parameters) }`; then `addModule` / `new AudioWorkletNode(ctx, "fx", new AudioWorkletNodeOptions { … })` / `node.parameters.get("gain")` / `node.port.postMessage` port as is |
| `Math.sin(x)`, `Math.pow(a, b)`, `a ** b`, `Math.round(v)` in DSP code | `using Math = BdvEngine.WebAudio.V8Math;` — V8's own results (fdlibm; pow/round/hypot with V8's rules), not the platform libm's |

**What is there.** `AudioContext`, `OfflineAudioContext` (`suspend(t)` too), `AudioBuffer`, `AudioParam`
(a-rate/k-rate, audio-rate inputs), `GainNode`, `OscillatorNode` + `PeriodicWave` (band-limited tables, also
for "sine"; 3/5-point Lagrange for slow LFOs), `AudioBufferSourceNode` (loops, `start(when, offset,
duration)`, rate/detune, Chrome's interpolation for other sample rates), `BiquadFilterNode` (8 types,
per-sample coefficients when automated/modulated, `getFrequencyResponse`), `StereoPannerNode`,
`ConvolverNode` (Chrome's staged FFT reverb and `normalize` scale), `DynamicsCompressorNode` (+ `reduction`),
`AnalyserNode`, `ConstantSourceNode`, `DelayNode`, `ChannelSplitterNode` / `ChannelMergerNode`,
`WaveShaperNode` (with `"2x"`/`"4x"` oversampling: Chrome's 128/256-tap half-band up/down-samplers, their
latency, the ∞ tail when curve(0) ≠ 0), `IIRFilterNode` (≤ 20 + 20 coefficients, Chrome's double-precision
Direct Form I, tail time from the impulse response, `getFrequencyResponse`), `AudioWorklet` /
`AudioWorkletNode` / `AudioWorkletProcessor` / `AudioParamMap` / `MessagePort` (processors are C# classes;
`process` runs on the render thread; params arrive as 128 values or 1 when constant, inputs with nothing
connected have no channels, returning false lets the node go quiet once its inputs are silent; an exception
silences it and fires `onprocessorerror`), `PannerNode` (equal-power and Chrome's HRTF — the HRTF database is built on a
background thread when an `AudioContext` is created, like Chrome's HRTFDatabaseLoader; a realtime HRTF panner is silent until
it is ready, an offline one waits), `AudioListener`, `decodeAudioData`
(WAV, MP3, Ogg Vorbis — clamped and resampled as Chrome does), `JsWorker`, and **`Fdlibm` / `V8Math`** (below).

**Node lifetime (as Chrome's, [perf-mem]).** The graph keeps a node alive only from upstream: a playing source is held
by the context until it finishes, and every node it feeds by its connections; a downstream input does **not** keep a
finished (disabled) upstream node alive. Once the game drops such a node the GC collects it and — Chrome's
`AudioHandler::Dispose` — its connections are removed at the next quantum of a realtime context, so the nodes after it
lose a connection and disable in turn. Fire-and-forget one-shot chains (`src → filter → panner → bus`, never
disconnected) therefore cost nothing once they end; before this, every finished chain stayed reachable from the
destination (MOTHLIGHT: ~400 MB after a winning session). Offline contexts keep their whole graph until they die.

**Threads and events.** Offline: `startRendering()` renders on the calling thread; `onended` /
`statechange` handlers run when the render completes — what Chrome does in practice (its offline render
outruns the main thread), so an `onended` that disconnects a filter never cuts its tail
(`oc.dispatchEventsDuringRender = true` runs them right after their quantum instead). Live: a render
thread fills a ring buffer quantum by quantum (target `baseLatency`: 2 OpenAL updates ≈ 40 ms at
48 kHz for "interactive", more for "balanced"/"playback"); an OpenAL Soft callback source plays it.
Built for a busy machine: the render thread runs in macOS's real-time band (a Mach time-constraint policy,
like audio threads; highest priority elsewhere), the device starts pulling only once the ring is full (and
the node code is JIT-compiled up front), a device callback that finds the ring dry takes the render thread's
next quantum or renders one itself instead of fighting it for the lock, and the ring **adapts**: a short
callback grows the target by 2 quanta, an underrun by half (once per stall), up to ×4 (≥ 170 ms); after 8 s
without trouble it gives a quantum back every 0.5 s (`ctx.BufferTargetFrames`). An underrun only happens when
the graph lock is held longer than the ring lasts — typically a game thread descheduled inside a graph change
on a saturated machine. `suspend()` fades the buffered audio out over ~5 ms and drops the rest (the clock
holds); the first quantum after `resume()` fades in; `close()` fades out first (≤ 50 ms).
Event handlers run on the main thread from `AudioManager.Update()` (every engine frame) — or call
`ctx.dispatchEvents()` in a program without the engine loop. API calls are thread-safe (one graph lock;
the renderer holds it for a single quantum). `ctx.Describe()` prints the sink, the target (base / peak / max),
the lowest ring level seen, callbacks and short ones, quanta rendered by the thread / inline, underruns.
Without a device (or `AudioManager.Disabled`) the live context renders into a null sink at wall-clock
pace, so `currentTime` and schedulers still run. `AudioManager.Shutdown()` (engine exit, live-reload
unload) closes every live context.

**Parity (`tools/check_webaudio.cs`, 57 synthetic + 6 Delvehold renders vs Chrome 154 on this Mac; 40
synthetic renders bit-exact).** Bit-exact: every AudioParam automation curve (incl. setTarget→ramp, curves,
cancelAndHold, events clamped to the moment a param is first evaluated), all biquad types incl.
sample-accurate sweeps, biquad and IIR `getFrequencyResponse`, IIRFilterNode, buffer sources (resampling,
loops, grains, rate/detune), stereo panner (mono/stereo, automated), mixing / up- and down-mixing, compressor,
delay (k- and a-rate), splitter/merger, constant source, WaveShaper (1× and 2×), an AudioWorklet processor
(its JS original in Chrome vs the C# port: param arrays, k-rate, keep-alive), analyser time-domain and
byte-frequency data. WaveShaper 4× 4.2e-7 (its second stage convolves by FFT), PannerNode (equal-power) 1.7e-7, PannerNode
('HRTF') ≤ 8.6e-4 and MALLEUS's own graphs ≤ 4e-4 (`docs/native/audio.md`). Oscillators: ≤ 3.6e-7 (Chrome builds the wavetables with RustFFT in float; here a
double-precision FFT) — up to 2.9e-6 when an LFO drives a resonant filter. Convolver: ≤ 3e-7 (direct stage
bit-exact via vDSP_conv; FFT stages differ by FFT rounding). Delvehold `renderMusicOffline` /
`renderAmbienceOffline` / sfx through the game's bus graph (convolver, compressor, analyser): ≤ 3.5e-7.
Chrome's own nondeterminism: inputs fanning in ≥ 3 connections sum in hash order (≤ 1 ulp).

**`Fdlibm` and `V8Math` — JavaScript's `Math`, bit for bit.** A TS game's DSP (`Math.sin` per sample in a
synth, noise, envelopes) computes different last bits with `System.Math` (the platform libm: ~2–40% of
arguments differ by 1 ulp, `expm1`/`log1p`/`hypot` far more). `Fdlibm.sin/cos/tan/asin/acos/atan/atan2/sinh/
cosh/tanh/asinh/acosh/atanh/exp/expm1/log/log1p/log2/log10/cbrt/pow` (+ Blink's float helpers `sinf/expf/powf/
asinf/log10f`) is V8's `src/base/ieee754.cc` ported line by line, **verified identical to that C++ compiled by
clang with `-ffp-contract=off`** on 21 × 50 000 arguments (incl. huge-argument trig reduction, subnormals) —
the fdlibm Chrome builds (Blink's audio code uses it; V8 ≤ 14.9 / Chrome ≤ 149 run `Math.*` on it; node on
x86-64 too). `V8Math` is the drop-in `Math` (`using Math = BdvEngine.WebAudio.V8Math;`): fdlibm for those
functions, plus V8's own `pow`/`**` (NaN and ±1**∞ rules, `x**2` = x·x, `x**0.5` = √(x+0), else the platform
`std::pow` = `System.Math.Pow`), `hypot` (Kahan-compensated, scaled), `round` (Float64Round: −0 kept,
0.49999999999999994 → 0), `tanh` (`std::tanh`, as V8 15) and the exact ops — those match node and Chrome bit for
bit. Two caveats, measured: **node on arm64** (Apple Silicon) was compiled with FMA contraction, so its fdlibm
differs from strict fdlibm by 1 ulp on 0.1–0.6% of arguments (reproduced exactly by building ieee754.cc with
`-ffp-contract=on`); **Chrome ≥ 150 (V8 15)** moved sin/cos/tan/asin/acos/atan/atan2/exp/expm1/log*/cbrt to
LLVM libc's correctly-rounded functions, which differ from fdlibm by 1 ulp on ~1–2% of arguments (≤ 2.2e-16
relative — gone once a sample is stored as float32). `sketches/fdlibm_vs_v8.cs [--chrome] [--cref dir]` shows
all of it.

**Performance.** Silent sub-graphs sleep: a node whose inputs are dormant and whose params have nothing due
until frame F isn't visited until F (any graph or automation change wakes everything; disabling never needs
to), so 1000 voices scheduled for later cost ~25 ns per node per quantum in Debug. The convolver skips the FFT
work of a stage whose input block was all zero (exact: 0 + overlap = overlap), and adds with vDSP. Release
(CPU time): the six Delvehold renders, 17.5 s of audio, take ~0.7 s; 1000 scheduled notes (4 nodes each, 4 s)
~70 ms; 3 stereo reverbs (10 s of impulse response) ~25% of a core at 48 kHz — Chrome's partitioned
convolution (128 → 8192-point FFT stages) costs the same there. Debug builds (what `dotnet run` gives) run the
DSP ~1.3–2× slower (Fdlibm ~4×) since the JIT doesn't optimise a Debug assembly; `sketches/webaudio_bench.cs
[-- --profile]` measures.

**Platform notes.** On macOS the FFT, direct convolution and a few vector ops call Apple's Accelerate
(vDSP) — Chrome's own Mac routines — which is also ~10× faster than the managed FFT; elsewhere managed
code runs (same results to ~1e-7). `WebAudioDsp.UseAccelerate = false` forces the managed paths.

**Porting checklist (TS → C#):** `Promise` → `Task` (all already completed except `startRenderingAsync`);
JS numbers stay `double` (`param.value`, times, `sampleRate`); `AudioNode`/`AudioScheduledSourceNode`/
`BaseAudioContext` are the same type names for fields and sets; `window.AudioContext ?? webkitAudioContext`
→ `new AudioContext(...)`; gesture unlocking is unnecessary (keep the code, it is harmless).

**From TypeScript scripts** (engine projects, tsnet script mode): `import { WebAudio } from 'bdv'` —
`new WebAudio.AudioContext({ latencyHint: 'interactive' })`, `new WebAudio.OfflineAudioContext(2, n, 48000)`, then
the web API as written (`ctx.createGain()`, AudioParam automation, `onended`, `startRendering().then(…)`). Option
objects can be TS object literals (the `(object options)` constructors read anonymous objects, dictionaries and
tsnet's `JsObject`). LATTICE-12's audio (`src/Examples/Lattice12/scripts/audio/`) is the worked example: live
generative music, sfx and ambience, plus offline measurement with `AudioAnalysis` loudness.

**Not covered yet**: ScriptProcessor, MediaElement/MediaStream nodes, `decodeAudioData` for Opus / FLAC / AAC, cycles through a
DelayNode (no one-quantum clamp), `setSinkId`; AudioWorklet processors written in JS (port them to C#).

Tools: `tools/baselines/webaudio/capture.mjs` captures any JS graph in headless Chrome (a tracer records
every WebAudio call and buffer); `WebAudioTrace.Load(dir, name).Replay()` replays it against this API
and compares with Chrome — handy for checking a port against the TS original
(`dotnet run sketches/webaudio_replay.cs`, `sketches/webaudio_sheets.cs` for waveform/spectrogram sheets).

Gate: `dotnet run tools/check_webaudio.cs [-- --skip-traces]` (silent: offline renders vs Chrome, API
semantics, the live context on the loopback device — pull-only, then timed at the device's pace through the
render thread and ring with graph-lock stalls and suspend/resume edges — the real device at listener gain 0
with a gain-0 graph (lenient: no underrun storm), and Fdlibm / V8Math against stored V8 results).
`sketches/webaudio_live_stress.cs` loads the real device (silently) the way a game does for N seconds.

## Native audio — MP3 / Ogg, HRTF, spatial mixer

`docs/native/audio.md`: `AudioCodecs` / `Mp3Decoder` / `VorbisDecoder` (streaming, seekable, multi-threaded, matched to
Chrome's `decodeAudioData` on every MALLEUS file), `decodeAudioData` for MP3/Ogg, `PannerNode('HRTF')` with Chrome's
HRTF, `SpatialAudio` (the native 3D mixer: interpolated minimum-phase HRTF, distance models + far fade, cones with
low-pass, ISO 9613-1 air absorption, `IAudioOcclusion` raycast hook, `ReverbZone` FDN reverbs, own thread),
`AudioManager.PlaySpatial` / `AudioSourceComponent.NativeSpatial` (engine sounds through that mixer),
`AudioManager.LoadAsync` / `PlayStream`, `Fetch`. Gates: `tools/check_audio_codecs.cs`, `tools/check_audio_spatial.cs`.

---

## Post-processing (HDR, bloom, tonemap, grading)

Off by default. Turning it on renders the 3D scene into an HDR buffer, then blooms, tonemaps and
grades it on the way to the screen. **This is the single biggest visual upgrade per line of code in
the engine** — it's most of the difference between "rendered" and "shot".

```csharp
var fx = w.Environment.PostFx;
fx.Enabled    = true;
fx.Exposure   = 1.15f;              // reach for this first
fx.Tonemap    = TonemapMode.Aces;   // None | Reinhard | Aces | AcesFilmic | Neutral | AgX | Cineon (the last four = three.js)
fx.Vignette   = 0.3f;
fx.Saturation = 0.9f;
fx.Tint       = new Vector3(1.05f, 1f, 0.94f);   // warm

fx.Bloom.Threshold = 1.0f;   // luminance a pixel must exceed to glow
fx.Bloom.Intensity = 0.9f;
fx.Bloom.Iterations = 3;     // each pair roughly doubles the halo width
fx.Bloom.Downsample = 2;     // 4 is softer and a quarter of the cost
```

**Why HDR is the whole point.** An 8-bit buffer clamps every pixel at 1 before anything can look at
it, so a blazing highlight and a merely-white surface become the same number. The information
bloom and tonemapping need is gone before they run. A half-float target keeps values above 1 — which
is why a `Threshold` above 1 is meaningful at all, and why the tonemap has something to roll off.

Measured on the gate scene: **10.1% of the frame was pure clipped white without a tonemap, 0.00%
with ACES.** That region is the pool of light on the ground — a flat blob with every bit of shape
inside it lost, made readable again.

**Ordering.** Only the 3D scene pass goes through the stack. The immediate-mode pass and the HUD
draw afterwards in display space, so **UI is never tonemapped or graded along with the world** —
which is what you want, and what would otherwise make white text glow.

**Knobs, roughly in the order they earn their keep:** `Exposure`, `Tonemap`, `Bloom.Intensity`,
`Vignette`, `Saturation`, `Contrast`, `Tint`, `Gamma`.

**Game-feel knobs** (all default off, all animatable per frame):
```csharp
fx.Grain = 0.05f;                         // film grain
fx.ChromaticAberration = 0.004f;          // RGB fringing toward the edges
fx.VignetteColor = new Vector3(0.3f, 0, 0);
fx.FlashAmount = hitFlash;                // damage flash: tints the screen edges (FlashEdge 0 = whole screen)
fx.FlashColor = new Vector3(0.6f, 0f, 0f);
fx.Fade = deathFade;                      // fade to FadeColor (scene transitions, death)
```
Decay `FlashAmount` in `update` (`hitFlash = MathF.Max(0, hitFlash - dt * 3)`) and set it to 1 on hit.

**Not covered here** (the classic `PostFx` stack): depth of field, SSAO, auto-exposure, volumetric fog — they live in the
frame pipeline: see *Volumetric fog, GTAO, DOF, TAA, auto-exposure, LUT grading* below. Motion blur: not yet.

**three.js without a composer** (`renderer.toneMapping` + `outputColorSpace`, no `EffectComposer`):

```csharp
fx.Enabled = true;
fx.InShader = true;                  // no HDR target, no resolve: every material tonemaps + encodes itself
fx.Tonemap = TonemapMode.Neutral;    // renderer.toneMapping
fx.Exposure = 1f;                    // toneMappingExposure
fx.SrgbOutput = true;                // outputColorSpace = SRGBColorSpace (false = Gamma power curve)
```

The difference only shows on translucent surfaces: three blends them after the tonemap + sRGB encode (display
space), the post stack blends them in linear light. With `InShader` the engine matches three's canvas exactly — the
gate's scenes land at mean |Δ| 0.04–0.7 against three r186. Bloom, grading, vignette, pixel art and battlemap need
the post stack and are skipped; particles and billboards are not tonemapped in this mode. The clear colour (`Sky`) is
encoded like three's `scene.background`.

**Custom full-screen passes** (three.js `ShaderPass`) — your fragment shader on the HDR scene (bloom added, before
exposure/tonemap) or on the final display image:

```csharp
var scan = new PostPass(new FullscreenShader("scanlines", @"
    uniform sampler2D u_input; uniform float u_strength;
    in vec2 v_uv; out vec4 fragColor;
    void main() { vec4 c = texture(u_input, v_uv);
                  fragColor = vec4(c.rgb * (1.0 - u_strength * step(0.5, fract(gl_FragCoord.y * 0.5))), c.a); }"),
    PostPassStage.Display) { OnBind = (sh, w, h) => sh.SetUniform("u_strength", 0.25f) };
fx.Passes.Add(scan);           // PostPassStage.Hdr = linear HDR before the tonemap; Display = after encoding
fx.AddPass(scan); fx.RemovePass(scan);   // the same for TypeScript scripts (they see engine lists as copies)
pass.DepthUniform = "u_depth";  // + the scene's depth texture (window depth, unit PostPass.DepthTextureUnit): DOF, fog …
```

Passes run in list order within their stage, each reading the previous one's output (`InputUniform`, unit 0; units 1+
are yours in `OnBind`). Targets are created on first use; no passes = no cost. `BdvEngine.Three`'s `ShaderPass` is
built on this (before `OutputPass` → `Hdr`, after → `Display`).

Distinct from the 2D `Bloom` class, which stays as it is — that one glows content the game draws
explicitly into an emissive buffer; this one finds bright pixels in the rendered scene by luminance.

Gate: `dotnet run tools/check_postfx.cs`

---

## Frame pipeline (frame graph, MSAA, camera passes, scene grab, fused post, reflections, render targets)

`w.Environment.Pipeline` (off by default): a frame graph of declared passes over transient, lifetime-aliased targets —
the world pass on an MSAA HDR target (`Msaa` 2/4/8, rounded to the device), camera passes by layer (`SimObject.Layers`,
`Camera.LayerMask`, `CameraPass`: an FX layer reading the scene, a view model with its own FOV and a depth clear;
sharing the world pass's lights and shadow maps), `SceneTextures.Color / Depth` for refraction, soft particles and
transmission, a post chain whose effects fuse (`EffectStage.Color / Distort / Gather`: the dread stack, grade and tonemap
are one pass; `BloomEffect` on compute shaders on WebGPU), `PlanarReflection` (oblique clip, fitted to the mirror's
footprint), `RenderTarget` (2D / 2D array / 3D, MSAA, depth), `VolumeBake` (one compute dispatch), async readback.
Full API: **docs/native/pipeline.md**. Gate: `dotnet run tools/check_pipeline.cs`.

```csharp
var rp = w.Environment.Pipeline; rp.Enabled = true; rp.Msaa = 4;
rp.AddPass(new CameraPass("viewmodel", 1u << 1) { FieldOfView = 58, Near = 0.01f, Far = 8, ClearDepth = true });
rp.Post.Add(new BloomEffect { Strength = 0.4f }); rp.Post.Add(new ToneMapEffect { Curve = TonemapMode.AgX });
```

### Volumetric fog, GTAO, DOF, TAA, auto-exposure, LUT grading, sun shafts — **docs/native/postfx2.md** `[wyrdmark-post]`

Froxel volumetric fog in compute (height fog + noise wisps, mist slab, haze, exp² distance, add / clear fog volumes, the
sun / moon through the cascaded shadow maps = god rays through canopies, point / spot lights, temporal reprojection),
applied by EVERY surface shader through the engine fog (`applyFog` → `bdvVolumetricFog`; sky shaders `bdvVolumetricFogSky`),
so transparents and FX fog exactly like opaque geometry; GTAO between the opaque and transparent lanes (fog-aware;
`BeforeTransparents = false` puts it in the fused post pass instead — no world-pass split, ≈ 0.8 ms cheaper); bokeh
DOF near / far (transparents stay sharp); TAA with an auto-reactive mask; histogram auto-exposure with per-biome limits;
the HDR → display grade baked into one 32³ LUT with LUT blending (.cube); screen-space sun shafts. All compute on WebGPU,
fragment fallbacks on GL, fused into the post chain's passes.

**Temporal upscaling** (§6b): draw fewer pixels, show a full-resolution picture. **Bounced light** (§9, WebGPU): lit surfaces
light the ones around them. Both are off until a game asks; `BDV_UPSCALE=1`, `BDV_BOUNCE=1` try them on any game.

```csharp
var fog = rp.VolumetricFog; fog.Enabled = true; fog.HeightDensity = 0.02f; fog.AirDensity = 0.011f;   // shafts
rp.Post.Add(new GtaoEffect()); rp.Post.Add(new DepthOfFieldEffect { FarStart = 55, FarEnd = 260 });
rp.Post.Add(new BloomEffect()); rp.Post.Add(new AutoExposureEffect { Key = 0.16f, Strength = 0.3f });
rp.Post.Add(new ColorGradingLut { Curve = TonemapMode.AcesFilmic, Toe = 0.28f, HuePreserve = 0.42f });
rp.RenderScale = 0.67f; rp.Post.Insert(0, new TaaEffect { Upscale = true });   // 45 % of the pixels, rebuilt over time
rp.BouncedLight.Enabled = true; rp.BouncedLight.AmbientFromSky = 0.8f;         // light from lit surfaces
```
Gates: `dotnet run tools/check_postfx2.cs` (`-- --webgpu`), `check_upscale.cs`, `check_bounce.cs`.

---

## Pixel art from 3D (oblique ortho camera, outlines, cel shading)

"2D pixel art built on 3D scenes" (Romestead / t3ssel8r style). Three pieces, all off by default:

```csharp
var env = w.Environment;
env.ToonBands = 3;                          // cel-shaded direct light: lit / mid / shade bands
env.PostFx.Enabled = true;
env.PostFx.Tonemap = TonemapMode.Neutral;   // Khronos PBR Neutral: keeps palette hue/saturation
var px = env.PostFx.PixelArt;
px.Enabled = true;                          // scene → ~360-row art target, depth outlines, nearest upscale
px.ArtHeight = 360;                         // or px.PixelSize = 3 (screen px per art px)

// every frame (after moving the focus): oblique north-up ortho camera, snapped to the art grid
px.FrameCamera(w.Camera, focus, metersPerPixel: 0.055f, pitch: MathF.PI / 4,
               Gfx.FramebufferWidth, Gfx.FramebufferHeight);
Vector2 screen = px.WorldToScreen(w.Camera, worldPos, fbW, fbH);   // labels (framebuffer px)
Ray ray = px.ScreenRay(w.Camera, mouseFbX, mouseFbY, fbW, fbH);     // mouse picking
```

- **`Camera.OrthoView(halfW, halfH, near, far)`** / `ProjectionMode.OrthographicView`: a 3D orthographic
  camera (Position → Target like perspective, explicit off-centre box). `FrameCamera` scales the vertical
  extent by sin(pitch) so 1 m of ground AND 1 m of south-facing wall are both 1/mpp art pixels: square
  ground tiles and full-height facades, the classic 3/4 pixel-art projection.
- **Outlines** come from depth discontinuities in the art-resolution depth texture: the NEAR side of every
  jump > `OutlineDepthMin..Max` metres is multiplied by `OutlineShade` (a darker shade of its own colour),
  and convex creases get a `Highlight`. Give parts real depth (a belt over a tunic, eaves over a wall) and
  the outline separates them for free. Particles/glows that shouldn't be outlined must not write depth.
- **Snapping**: `FrameCamera` rounds the camera to the art grid and stores the remainder in
  `PixelArt.SubPixel`; the resolve shifts the upscaled image by it, so the art never shimmers yet
  scrolling stays smooth. Use `WorldToScreen`/`ScreenRay` (not the camera's own) for UI anchoring/picking.
- **Toon bands** quantize each light's N·L in the PBR/Phong loop (`ToonSoftness` softens the steps);
  colour maps, vertex colours, emissive, shadows and specular glints are untouched. Works without pixel art.
- Bloom runs at art resolution; the HUD/UI still renders at full resolution afterwards.
- Engine colours are LINEAR — convert sRGB palette hexes before using them as material colours.
- **three.js parity knobs** (all default off/neutral):
  - `PixelArt.PreSaturation` / `PreVignette` grade the art image before the tonemap, like a three.js
    pixel pass's output shader.
  - `env.AmbientCube` is a six-direction ambient added to the hemisphere; use it for an image-based fill
    that differs by side, such as three's RoomEnvironment.
  - `Reflections.Dielectric` scales env reflections on non-metals, because three's IBL is energy-conserving.
  - `Shadows.Strength = 1` matches three, whose shadows remove direct light entirely.
  - `Material.ShadowDoubleSided` is three's `shadowSide = DoubleSide`: thin single-sided sheets otherwise
    cast nothing, because the shadow pass culls front faces.
  - Nova Roma's calibrated rig is `Look.Viewer` in `src/Examples/NovaRoma/Core/DevView.cs`. It matches the
    TS viewer within ~2/255.

Sketch: `dotnet run sketches/pixelart_test.cs -- --shot /tmp/px.png --size 1920x1080` (`--off`, `--notoon`,
`--pan`, `--outlinedebug`).

---

## Battlemap (straight top-down maps: ink outlines, top-down AO, 2D night lights)

A hand-painted tabletop-battlemap look (Ruinarch / Dungeondraft style) from real 3D models: a pure overhead
orthographic camera, ink lines on every height step, ground darkening next to tall things, and a night overlay
lit by thousands of cheap 2D light circles. Off by default; ignored while `PixelArt` is on.

```csharp
var fx = w.Environment.PostFx;
fx.Enabled = true; fx.Tonemap = TonemapMode.Neutral;
var bm = fx.Battlemap;
bm.Enabled = true;
w.Environment.Fog.Enabled = false;            // straight down: distance fog would become a screen gradient
// every frame: north (−Z) up, 1 world unit = 1 tile, pxPerUnit = CSS px per tile × DPR (snapped to fb pixels)
bm.FrameCamera(w.Camera, focusX, focusZ, pxPerUnit: 56 * dpr, Gfx.FramebufferWidth, Gfx.FramebufferHeight);
Vector2 s = bm.WorldToScreen(x, z, fbW, fbH);   Vector2 g = bm.ScreenToWorld(mx, my, fbW, fbH);
Vector4 view = bm.ViewRect(fbW, fbH);           // x0, z0, x1, z1 (cull, VFX, light culling)
// night: colour × mix(1, NightAmbient + lightMap, Darkness)
bm.Darkness = 0.9f;
var torch = bm.Lights.Add(x, z, radius: 3.5f, color: linearRgb, intensity: 1f, flicker: 0.3f);
torch.X = newX; torch.On = false; bm.Lights.Remove(torch);
```

- **Ink outlines** (`Outline` 0..1, `Ink` colour) come from view-space height steps in the depth buffer (the
  lower side of each step gets the line) plus faint crease lines; thickness scales a little with `PxPerUnit`.
  Separate parts by ≥ 0.04 units of height to get a crisp line. Things that must not be outlined (glows,
  particles) must not write depth.
- **Top-down AO** (`Ao` 0..1): the ground darkens next to taller neighbours, a soft halo around walls/trees.
- **`LightPool2D`** (`bm.Lights`): instanced additive radial quads rendered into a quarter-res light map only
  while `Darkness > 0`; no shader recompiles, thousands are fine. Handles are mutable classes (move them every
  frame); `Flicker` animates fires. They have no effect by day — models expose light anchors and the game
  feeds the pool.
- Grade: `Saturation` 1.08, `Vignette` 0.28, `Tint` (dusk warmth), `Clamp` 8 (HDR sanitize: NaN/Inf → warm
  white, colours clamped before bloom so bright VFX can't smear Inf over the screen).
- Orthographic cameras use a constant view direction in the lighting (three.js parity); without it specular
  shading drifts across the screen in a top-down view. Use roughness ≈ 1 materials for the painted look.
- three.js parity: `HemisphereLight(sky, ground, I)` → `env.Ambient = Lin(sky)·I/π`, `AmbientGround = Lin(ground)·I/π`;
  `DirectionalLight(c, I)` → `Lin(c)·I`; `Shadows.Strength = 1`.
- Netherreign's calibrated rig is `Look.Battlemap` / `Look.FrameCamera` in `src/Examples/Netherreign/Core/DevView.cs`.

Sketch: `dotnet run sketches/battlemap_test.cs -- --shot /tmp/bm.png --size 1600x900` (`--night`, `--off`,
`--zoom 110`, `--selftest`).

---

## LOD

Swap a mesh for a cheaper one with distance, and drop it entirely past a cull range. Use in place
of `MeshComponent` on anything you place a lot of.

```csharp
var lod = new LodComponent { CullDistance = 200f };
lod.Add(Primitives.Sphere(24, 16).Mesh, "leaf", within: 25f);   // near, 425 verts
lod.Add(Primitives.Sphere(10,  7).Mesh, "leaf", within: 60f);   // mid,   88
lod.Add(Primitives.Sphere( 5,  4).Mesh, "leaf", within: 150f);  // far,   30
canopy.AddComponent(lod);

lod.CurrentLevel;   // which level it picked last frame, -1 = culled
```

**Thresholds are PER UNIT OF SCALE.** Every distance is multiplied by the object's world scale, so
`within: 25` means 25 units for a scale-1 object and 65 for one scaled 2.6×. That is what lets one
setting serve a forest of varied sizes, but the numbers depend on how your meshes are scaled — in a
scene where everything is scale 1 they're plain distances. Getting this wrong is the most likely
reason a LOD setup does nothing.

The level is resolved during the scene walk and pushed into the ordinary draw queue, so **frustum
culling, instancing, transparency and shadows all work on the result** — and every object that
picked the same level batches into one call.

Switching pops; the mitigation is `Hysteresis` (default 0.1), which stretches a level's range once
it's active so an object on a boundary doesn't strobe. There's no cross-fade.

Measured on a 180-canopy corridor: **496k → 104k vertices (79% fewer)**, with 0.18% of the frame
changing and **nothing at all changing in the near half**.

LOD is part of the scene format, so it works in `.scene.json` and in prefabs:

```jsonc
{ "name": "canopy", "scale": {"x":2.4,"y":2.2,"z":2.4},
  "lod": {
    "cullDistance": 100, "hysteresis": 0.1,
    "levels": [
      { "mesh": {"primitive":"sphere","segments":16,"rings":12}, "material":"leaf", "within":12 },
      { "mesh": {"primitive":"sphere","segments":8, "rings":6},  "material":"leaf", "within":34 },
      { "mesh": {"primitive":"sphere","segments":5, "rings":4},  "material":"leaf", "within":75 }
    ] } }
```

Each level carries its **own material**, so a far level can be a different look entirely (a flat
impostor), not just a coarser mesh. Every level's material is declared in the file automatically.

**`SimObject.Visible = false`** skips an object and its children entirely — the cheap way to hide a
subtree (a closed door, an unused variant) without detaching it. Updates still run; hiding is not
pausing — unless you ask:

```csharp
chunk.Visible = false;
chunk.UpdateWhenHidden = false;   // while hidden: no components, behaviors, animators or matrix work at all
```

What a hidden subtree still costs:

| | `UpdateWhenHidden = true` (default) | `UpdateWhenHidden = false` |
|---|---|---|
| render collection | skipped (one test) | skipped |
| render-time matrix rebake | **skipped** (new); `WorldMatrix` / `LocalMatrix` reads inside it are recomputed on demand, so values stay exact | skipped |
| `Scene.Update`: components, behaviors, animators, matrices | run, every node, as before | skipped (one test) — the subtree is paused, like a detached one |

20 201 nodes under one parent (update + rebake per frame): visible 8.8 ms, hidden 5.0 ms (−43 %), hidden + paused
0.001 ms — the cost of detaching it, without losing its place.
Showing it again (or reading a matrix inside it) picks up every transform changed meanwhile.

Gate: `dotnet run tools/check_lod.cs`

---

## Mesh draw range (three.js `geometry.setDrawRange`)

```csharp
var trail = Geometry.TorusKnot(0.7f, 0.22f, 128, 16).BuildMesh();   // a private mesh (ToMesh() is shared by content)
trail.SetDrawRange(0, trail.IndexCount / 2);   // first half of the indices; (start, -1) = to the end
trail.IndexCount; trail.VertexCount; trail.DrawStart; trail.DrawCount;
```

Counts are indices for an indexed mesh, vertices otherwise — three's rule. Every draw of the mesh honours it
(instanced, shadow pass, overlay); bounds and culling keep using the whole mesh. Matches three r186 at mean |Δ| 0.04.

## Culling and instancing

Both on by default; both change cost, never the picture.

```csharp
w.Environment.Culling = true;     // skip what the camera (and the sun) can't see
w.Environment.Instancing = true;  // collapse repeated (mesh, material) into one draw call
```

**Instancing needs a SHARED mesh.** Batching is by `(Mesh, Material)`, so two objects only merge
if they hold the *same* `Mesh` instance. `Primitives.Cube()` and friends return a **shared** mesh
per spec for exactly this reason — a loop calling them gets one GPU buffer and one draw call, not
841 of each. `Mesh.Cube()` / `Mesh.Sphere()` / `Mesh.Plane()` still return a fresh, privately
owned mesh when you want one (and `Primitives.ClearShared()` drops the cache).

Prefabs and `.scene.json` share meshes automatically, so instanced content is the default there.

Measured on the Valheim island (97 trees, 90 rocks, terrain, water, player): **770 -> 16 draw
calls**. On a 202-pine prefab forest: **607 -> 8**.

**What doesn't instance**, and falls back to one draw each: skinned meshes (each needs its own
joint palette), batches under 4 copies (below that, filling the buffer costs more than it
saves), and objects whose `MeshComponent.ReceiveShadows` overrides their material's. Custom-shader materials (`Materials.Shader`) and surface-hooked materials DO instance, since
their programs have instanced variants (see "Surface hooks"). Your own `MeshShader` subclasses
instance only if they override `InstancedVariant`.

The camera and the sun cull with **separate frustums**. Culling the shadow pass with the camera's
would delete shadows cast by objects behind you — which is most of them with a low sun.

Skinned meshes are culled with padded bounds, because a mesh's stored bounds are its *bind* pose
and a raised arm reaches past them.

Gate: `dotnet run tools/check_culling.cs`

### GPU-driven instance pools (vegetation-scale sets) — **docs/native/gpuinst.md**

[wyrdmark-gpuinst] For tens of thousands of trees, bushes and rocks, use `InstancePool` instead of one
`InstancedMeshComponent` per (species, LOD) refilled on the CPU.

- It keeps a persistent, chunk-addressable instance set: streamed zones are added and removed without re-uploading the
  world, and a hide bit (a felled tree) needs no rebuild.
- Per frame, a compute pass culls every instance for every view (camera, each sun cascade, spots, every point-light face),
  picks LOD levels with crossfade bands, applies per-cascade caster rules, and writes indirect arguments.
- Each material group is then ONE `MultiDrawIndexedIndirect` per pass.
- On GL 4.1 the same selection runs on the CPU (`Jobs`), with the same shaders.
- Surface hooks (wind, translucency, billboards) and alpha-to-coverage cut-outs work unchanged. Hooks read the pool's data
  attributes by name, `i_lod` / `bdvLodKeep(key)` for custom fades, and `i_proto`.

```csharp
var pool = new InstancePool("forest", data: ("aTree", 4));
int oak = pool.AddPrototype(new InstancePrototype("oak") { Band = 3 }
    .Lod(30, (bark0, barkMat), (leaf0, leafMat)).Lod(120, (bark1, barkMat), (leaf1, leafMat)).Lod(1300, (card, impMat)));
var zone = pool.AddChunk(matrices, protos, data);   // RemoveChunk(zone) when it streams out
pool.SetHidden(zone, 17, true);
pool.CascadeRules[2] = new InstanceShadowRule(minLod: 2, minSize: 1.5f, minDistance: 130);
node.AddComponent(pool);
```

Gate: `dotnet run tools/check_gpuinst.cs` (GPU visible sets == CPU reference in every pass; GPU path == CPU path pictures).

---

## Custom vertex attributes and explicit instancing (three.js `BufferAttribute` / `InstancedMesh`)

Any mesh can carry extra named float attributes (1–4 floats per vertex, or per instance) for a surface
hook or a custom shader to read — three.js's `geometry.setAttribute('aHeat', ...)`:

```csharp
var mesh = Mesh.Sphere(24, 16);                                // a private mesh (Primitives.* meshes are shared)
mesh.SetAttribute("aHeat", heat, itemSize: 1);                 // float[] with VertexCount * itemSize values
var mat = Materials.New("heat").WithSurfaceHook(new SurfaceHook("heat") {
    Attributes = "float aHeat;",                               // declare what the hook reads (vertex stage)
    Varyings   = "float v_heat;",
    Vertex     = "v_heat = aHeat;",
    Fragment   = "emissive += vec3(1.0, 0.3, 0.0) * v_heat;" });
w.Add(mesh, mat);
// Materials.Shader: declare it in your vertex stage — `in float aHeat;` — and use it.

// one mesh drawn 10 000 times in ONE draw call, per-instance matrix + colour + data (three's InstancedMesh)
var trees = new InstancedMeshComponent(treeMesh, treeMat, capacity: 10000);
trees.SetMatrixAt(i, Matrix4x4.CreateTranslation(x, 0, z));   // local to the owner node
trees.SetColorAt(i, new Vector3(1, 0.8f, 0.6f));              // multiplies v_color; hooks read i_color
var phase = trees.SetInstanceAttribute("aPhase", 1);           // per-instance: hook `Attributes = "float aPhase;"`
phase.Data[i] = 0.3f; phase.MarkDirty();
var node = new SimObject(w.NextId(), "forest"); node.AddComponent(trees); w.Add(node);
```

- **Lanes:** custom attributes work on static draws, the engine's automatic instancing (4+ copies of one
  `(Mesh, Material)`), `InstancedMeshComponent` and skinned meshes. Up to 5 custom attributes on static
  meshes, 4 on instanced ones (GL 4.1 has 16 slots; pack data into `vec4`s beyond that).
- **Missing attribute = 0:** a material that declares `aHeat` on a mesh without it reads `0` (vec4 `(0,0,0,1)`),
  never another mesh's data.
- **Updates:** edit `attr.Data` then `attr.MarkDirty()` (re-uploads in place); `Mesh.UpdateVertexData(span)` replaces
  the interleaved vertex buffer (same layout, no new GPU objects); `mesh.SetBounds(min, max)` after moving
  vertices far; `mesh.FrustumCulled = false` for shader-displaced meshes.
- **InstancedMeshComponent:** `Count` draws the first N instances; matrices/colours upload only after a change
  (`SetMatrixAt`/`SetColorAt` mark, or `MarkMatricesDirty()`/`MarkColorsDirty()` after editing `MatrixData` /
  `ColorData` directly — 16 floats per instance in System.Numerics order = three's `instanceMatrix.array`).
  Casts shadows (instanced depth pass; `ShadowCount` [malleus-flora] = a separate shadow range: shadow passes draw
  `[0, ShadowCount)`, colour passes `[0, Count)` — 0 = casts nothing although the material does, `Count = 0` with
  `ShadowCount = n` = a shadow-only caster; such components never auto-batch; gate `tools/check_shadowcount.cs`),
  culled by the union of instance bounds (`FrustumCulled = false` to skip), a transparent material draws as one entry of the sorted transparent pass (by the centre of its instances'
  bounds, interleaved with the other transparent objects; `Side = Double` = three's two passes). Built-in, hooked and `Materials.Shader` materials all
  work; a custom `MeshShader` joins in by implementing `IExplicitInstancing` (how `BdvEngine.Three`'s ShaderMaterial
  programs, which never auto-instance, draw an `InstancedMesh`).
- **In hooks:** `i_color` (vec4, the instance colour; white without one) is readable in `Vertex`; the default
  `vcolor` already includes it. Every declared `Attributes` name is a plain vertex input.
- Gate: `dotnet run tools/check_three.cs` ("engine custom + per-instance vertex attributes").

---

## Shadows

The sun casts shadows by default — static meshes, skinned characters, and prefab instances alike.
Nothing to opt into; anything that draws also casts.

```csharp
var sh = w.Environment.Shadows;
sh.Enabled  = true;     // off costs nothing: no depth pass, no extra samplers
sh.Distance = 45f;      // half-extent of the shadowed area around the camera's target
sh.Resolution = 2048;   // shadow map edge; 4096 for sharper edges over a big Distance
sh.Bias = 0.0016f;      // raise to kill acne (stripes), lower if shadows detach from feet
sh.Strength = 0.75f;    // 1 = pitch black in shadow, 0 = no shadow at all
sh.SoftnessTexels = 1.2f;
```

**`Distance` is the dial that matters.** It trades coverage for sharpness: 2048 over `Distance: 40`
gives ~2cm texels; stretching to 400 for a whole island makes them 20cm and edges go chunky.
Shadows simply stop beyond it. Size it to what the camera actually sees, not to the world.

**The sun, up to two spot lights and up to eight point lights cast.** For a first-person or open-world view use
**cascaded sun shadows** (`sh.Cascades = 1..4`, `sh.MaxDistance`; a depth texture array fitted to the view, stable under
camera motion, compute-culled per cascade on WebGPU); point lights cast with `LightComponent.CastShadows` (one cube-map
array, seamless, `Shadows.Point`); `sh.Filter = ShadowFilter.Pcss` gives contact-hardening soft shadows (`LightAngle`,
`SourceRadius`). **Read `docs/native/shadows.md`** (API, three.js porting table, measurements); gate
`dotnet run tools/check_shadows.cs`.

### Spot-light shadows (three.js `spotLight.castShadow`)

```csharp
var lamp = w.AddSpotLight(bulb, target, new Color(255, 180, 110), intensity: 4.5f, range: 8, angleDeg: 100, penumbra: 0.7f);
var lc = lamp.Object.GetComponent<LightComponent>()!;
lc.CastShadows = true;          // spotLight.castShadow
lc.ShadowResolution = 2048;     // shadow.mapSize
lc.ShadowBias = -0.0003f;       // shadow.bias (window-depth units, negative = toward the light)
lc.ShadowNormalBias = 0.003f;   // shadow.normalBias (world units)
lc.ShadowRadius = 2.5f;         // shadow.radius (texels; three r186 PCFShadowMap: 5 Vogel taps × 2×2 bilinear compares)
lc.ShadowNear = 0.03f;          // shadow.camera.near (far = Range)
```

- **Per frame**: up to `LightComponent.MaxSpotShadows` (2) shadowed spots, the first ones the light selection keeps;
  each costs one perspective depth pass (fov = the cone + 2°, square) and a layer of one depth array (unit 12). Others light
  unshadowed. Independent of `Environment.Shadows` (the sun's switch); `ShadowStrength` 1 = three.js.
- **Casters** are the sun's: `Material.CastShadows`, per-object `MeshComponent.CastShadows`, `ShadowSide`, cutouts,
  hooked / custom vertex stages (a bent card casts its bent shape), skinned and instanced components. On WebGPU the
  GPU-scene objects join through their CPU records, culled against the spot's frustum.
- **A light inside a shade** (desk lamp): the shade's own geometry fills the map — set `CastShadows = false` on it and
  let `SpotAngle` be the opening.
- Shaders: `lightVisibility(i, p, N, L)` (surface hooks may call it) is the shadow factor of light `i` — the sun or a
  shadowed spot, else 1. Scenes without shadowed spots render exactly as before.
- Scene files: `"light": { "type": "Spot", …, "castShadows": true }`.

Gate: `dotnet run tools/check_spotshadows.cs` (box + hooked card under two shadowed spots: occluded floor darker, lit
floor bit-identical, GL == WebGPU). Sample: `sketches/spotshadow_test.cs`. Used by LATTICE-12's desk scene (lamp +
CRT glow).

**Two symptoms and their fixes:** stripey self-shadowing (*acne*) means `Bias` is too low; a shadow
detached from its object's feet (*peter-panning*) means it's too high.

### Porting a three.js sun 1:1 (`Filter = ShadowFilter.Three`)

```csharp
// three: renderer.shadowMap.type = PCFShadowMap; sun.shadow.mapSize 4096; bias -0.0006; normalBias 0.02; radius 3;
//        shadow.camera ±ext, near 1, far 140; sun.position = target + dir * 60
var sh = w.Environment.Shadows;
sh.Filter = ShadowFilter.Three;   // r186 PCFShadowMap: 5 Vogel taps × 2×2 bilinear compare, IGN-rotated, constant bias
sh.Resolution = 4096;
sh.Bias = -0.0006f;               // three's sign and units (shadow-camera depth; negative = toward the light)
sh.NormalBias = 0.02f;            // world units along the vertex normal
sh.SoftnessTexels = 3f;           // = shadow.radius (Vogel disk radius in texels)
sh.Distance = ext;                // shadow.camera left/right/top/bottom = ±Distance
sh.Near = 1f; sh.Far = 140f;      // shadow.camera.near / far (the bias is in units of far − near)
sh.LightDistance = 60f;           // |light.position − light.target|
sh.Focus = target;                // light.target.position (null = the camera's target)
sh.SnapToTexels = false;          // three places its box exactly (snapping keeps camera-following boxes from crawling)
sh.DistanceY = extY;              // non-square shadow.camera (top/bottom ≠ left/right); null = square
sh.Strength = 1f;                 // shadow.intensity
```

| three.js | `Filter = Legacy` (default) | `Filter = Three` |
|---|---|---|
| `shadow.bias` | `Bias` > 0 pushes toward the light, **slope-scaled** `max(Bias·(1−N·L), 0.15·Bias)`, in units of the default box depth (4 × `Distance`) | `Bias` = three's value exactly (constant; `Near`/`Far` define the unit) |
| `shadow.normalBias` | `NormalBias` (works here too) | `NormalBias` |
| `shadow.radius` (PCFShadowMap) | `SoftnessTexels` = spacing of a 3×3 grid of NEAREST taps (reach ≈ 1.4 × it) | `SoftnessTexels` = Vogel radius, bilinear-compared taps |
| `shadow.camera` box / `light.target` | `Distance` (half extent), box depth 0.05 … 4·`Distance`, light 2·`Distance` back, centred on the camera target | same, plus `Near`, `Far`, `LightDistance`, `Focus` |
| `shadow.intensity` | `Strength` (1 = three) | `Strength` |
| `shadowSide` / `castShadow` / `receiveShadow` | `Material.ShadowSide` / `CastShadows` / `ReceiveShadows`, per object on `MeshComponent` | same |

**Why ported characters had darker hat brims and hoods.** Thin closed shells (brims, hoods, capes — 2–3 cm
thick) self-shadow unless the shadow lookup is offset by more than the shell's thickness. three's usual settings
do that: `bias -0.0006` over a 139 m shadow camera is 8 cm toward the light, plus a 2 cm normal offset. The legacy
filter's slope-scaled bias is ~1–4 cm with no normal offset, so the brim falls in its own shadow (moiré, ~17 %
darker in the gate scene; the Netherreign port reported ~10 % on its villagers). Measured on the gate's
sloped-surface scene against three r186: the thin brim keeps **100 %** of its light with `Filter = Three` (legacy:
82.9 %); pixels three leaves lit but the engine darkens by more than 5 %: **0.00 %** (legacy 1.35 %); whole frame
mean |Δ| 0.71 (lighting alone 0.65). Quick fix for an existing legacy setup: `sh.NormalBias = 0.02f` (darkened
pixels 1.35 % → 0.34 %).

---

## Skinned animation (rigged `.glb`)

Model → rig → animate in Blender → export `.glb` → it loads, deforms and plays. The loader reads
`skins` (JOINTS_0 / WEIGHTS_0 / inverse bind matrices) and `animations`, builds the skeleton out of
ordinary scene nodes, and attaches an `Animator` to the model root.

```csharp
var hero = w.Load("assets/hero.glb").At(0, 0, 0);
var anim = hero.Object.GetComponent<Animator>()!;   // present when the .glb has clips

anim.Play("Idle");                    // cut
anim.CrossFade("Walk", 0.2f);         // blend over 0.2s — safe to call every frame
anim.Play("Attack", loop: false);     // one-shot; anim.Finished goes true at the end
anim.Speed = 1.5f;                    // negative plays backwards
anim.Seek(0.5f);                      // pose a frame (scrubbing, headless captures)
foreach (var name in anim.ClipNames) { }
```

Because joints are just `SimObject`s, everything else already works on them: parent a sword to a
hand node, read a bone's world matrix for an IK target, or move a joint by hand.

**Making a rig that works:**

- **glTF only, never FBX.** Y-up, metres, apply transforms before export, one `.glb` per asset,
  textures embedded.
- **Max 64 joints per skin** (`Skin.MaxJoints`, matched by the shaders' `MAX_JOINTS`). Over that
  the loader throws with a clear message rather than rendering garbage — split the mesh or raise
  both together.
- **Max 4 influences per vertex.** glTF's JOINTS_0/WEIGHTS_0 hold four; set your exporter's limit
  to 4 or the extra ones are dropped silently by the exporter, not by us.
- Weights need not sum to exactly 1 — the shader normalises. A vertex with *no* weights falls back
  to identity rather than collapsing to the origin.

**Not supported yet** (each fails loudly or degrades predictably, never silently): morph targets;
animation of anything but node translation/rotation/scale. CUBICSPLINE clips are evaluated as true
Hermite with their tangents, and `animations[i].extras.markers` (`{"hit": 0.42}`) become clip marks. Skinned meshes *do* cast shadows — they go through the depth pass with
the same joint palette as the colour pass.

To generate a rigged test asset without Blender:
`python3 tools/make_test_rig.py sketches/assets/bendy.glb`

**A downloaded model almost certainly has no rig.** Most marketplace and AI-generated assets are
static sculpts: `skins: 0`, `animations: 0`, and no JOINTS_0/WEIGHTS_0 attributes. Nothing in the
engine can animate those, because there is nothing to animate — check before assuming a bug:

```bash
python3 -c "import json,struct,sys; d=open(sys.argv[1],'rb').read(); \
  n=struct.unpack('<I', d[12:16])[0]; j=json.loads(d[20:20+n]); \
  print('skins', len(j.get('skins',[])), 'anims', len(j.get('animations',[])))" model.glb
```

`sketches/autorig.cs` builds a throwaway spine up such a model and weights it by height, purely so
you can see the skinning path run on real content. It is a **test rig, not animation** — it has no
anatomy, no joints where limbs actually bend, and it visibly smears an outstretched arm, which is
the honest consequence of weighting by height alone. Real animation needs the model rigged in
Blender, or an already-rigged character.

---

## Animation: mixer, layers, IK (three.js AnimationMixer parity)

The `Animator` is a **mixer**: any number of clips play at once, on layers, with weights, fades,
masks and additive blending; pose modifiers (IK, look-at, foot planting, your lambdas) run on the
result. It works the same on a loaded glTF skeleton and on a creature built in code from plain
`SimObject`s. The one-clip API from "Skinned animation" above is unchanged and plays on the base layer.

```csharp
var anim = hero.Object.GetComponent<Animator>()!;          // glb with clips — or new Animator() on any root
anim.Play("Walk");                                          // base layer, as before
var upper = anim.AddLayer("upper", JointMask.Subtree("spine"));       // upper body only
var hits  = anim.AddLayer("hits", blend: LayerBlend.Additive);        // deltas on top of anything

upper.Play("Attack", fade: 0.08f, timing: (windup: 0.30f, active: 0.12f, recovery: 0.40f), fadeOut: 0.15f)
     .Once("windupEnd", a => hitbox.Enabled = true)       // fires at exactly 0.30 s
     .Once("activeEnd", a => hitbox.Enabled = false)      // 0.42 s
     .Then(a => state = State.Idle);                       // 0.82 s
hits.Play("Flinch");                                       // legs keep walking, arms keep swinging
```

**No rig handy?** `Humanoid.Spawn(w, pos, Materials.Standard(color))` builds a 19-joint 1.8 m
skeleton in code (joints `hips spine chest neck head upperarm_l forearm_l hand_l thigh_l shin_l
foot_l toe_l` + `_r`; faces +Z; left = +X; arms hang down at rest), dresses it with primitive parts
and registers `Idle`, `Walk`, `Run`, `Swing` (markers `windupEnd`/`activeEnd`), `Flinch` (for an
additive layer), `Wave`, `WaveLeft`. `Humanoid.UpperBody` / `LowerBody` are ready-made masks.

### Layers and actions

```csharp
anim.Base                                  // layer 0: full body, override, weight 1
var l = anim.AddLayer(name, mask, LayerBlend.Override | Additive, weight);
l.Weight = 0.5f;  l.FadeTo(0f, 0.3f);      // layer weight (x mask x action weight)
l.Play(clip, fade, loop, timing, duration, fadeOut, speed)  // returns the AnimationAction
l.CrossFade("Run", 0.2f);                  // no-op if already playing: safe every frame
l.Stop(fadeOut: 0.2f);
l.AdditiveReference = AdditiveReference.FirstFrame;   // or RestPose

var a = anim.Action("Walk", layer);        // cached per (clip, layer), like three's clipAction
a.Play(); a.Stop(); a.Reset(); a.Paused = true;
a.Weight = 0.7f; a.TimeScale = 1.4f;       // x anim.Speed (global; 0 = hit-stop, fades freeze too)
a.FadeIn(0.2f); a.FadeOut(0.2f); walk.CrossFadeTo(run, 0.3f, syncDurations: true);
run.SyncPhaseWith(walk);                   // same normalized phase: feet stay in step
a.SetLoop(LoopMode.PingPong, repetitions: 4); a.ClampWhenFinished = true;
a.Finished += ...; a.Looped += ...;        // persistent;  a.Then(cb) = this play only
anim.ActionFinished / ActionLooped / MarkerReached += ...   // every action, subscribe once
```

- **Exclusive vs stacking.** `Play` on an *override* layer fades out (or cuts) that layer's other
  actions; on an *additive* layer it stacks. Several actions on one layer mix as a weighted average
  (weights normalise above 1; below 1 the remainder comes from the rest pose — three's rule).
- **Defaults for one-shots.** `loop:` defaults to `Once` when `timing`/`duration` is given, else
  `Repeat`. A `Once` on an override layer **holds its last frame** unless you pass `fadeOut:` (then it
  fades to zero over its last `fadeOut` seconds and hands back to the layer below — the usual choice
  for attacks). Additive one-shots end and drop out by themselves.
- **Masks** are built from names and resolved per rig: `JointMask.Subtree("spine")`,
  `JointMask.Joints("head","neck")`, `JointMask.All().Except("spine")`, `.Set("spine", 0.3f)` for a
  soft edge. Masked-out joints are bit-for-bit what the layers below produced.
- **Additive** clips add their motion relative to their first frame, so a clip that starts and ends
  at its first pose adds nothing at either end. Layer weight 0 is exactly the base.

### Timing gameplay to animation

```csharp
clip.Mark("windupEnd", 0.40f).Mark("activeEnd", 0.55f);       // glb clips: add markers after load
upper.Play("Swing", timing: (0.30f, 0.12f, 0.40f));            // phases pinned to these durations
anim.Play("Swing", timing: (0.3f, 0.12f, 0.4f), layer: "upper");   // same, from the animator
anim.PlayFor("Roll", 0.6f);                                     // whole clip in exactly 0.6 s
a.SetTiming(("plant", 0.2f), ("end", 0.9f));                   // any markers -> any times
a.TimeOfMarker("windupEnd");                                    // when it will land, in action seconds
a.OnTime(0.25f, cb, once: true);                                // timed event in action time
```

Time warp is piecewise-linear: each phase plays at whatever constant rate makes it fit, so markers
land exactly where gameplay says (`Recovery < 0` keeps the authored recovery speed). Events fire on
the frame the playhead crosses them and are dispatched after every action has advanced, before the
mix — a callback that starts a follow-up shows it the same frame. Use `Once(...)` for per-play
callbacks; `On(...)` is persistent and accumulates if registered per play.

### Clips in code

```csharp
var swing = new ClipBuilder("Swing", duration: 1f)             // rest-relative, Euler DEGREES
    .Rot("upperarm_r", 0.00f, x: -12)
    .Rot("upperarm_r", 0.40f, x: -165, z: -22)
    .RotQ("hand_r", 0.40f, someQuaternion)
    .Pos("hips", 0.25f, 0, -0.03f, 0)                           // offset from rest
    .Scale("chest", 0.3f, 1.05f)
    .Mark("windupEnd", 0.40f).Mark("activeEnd", 0.55f)
    .Interp(Interpolation.Cubic)                                // Linear | Step | Cubic
    .Build();
var b = new ClipBuilder("Walk", 1f);  b.Track("thigh_l").Euler(0, x: -22).Euler(0.5f, x: 19).Euler(1, x: -22);

AnimationClip.Procedural("Wag", 1f, (t, p) => p.Rotate("tail1", y: 20 * MathF.Sin(MathF.Tau * t)));
AnimationClip.FromFunction("Lean", anim.Rig, 2f, t => pose.SetToRest().Rotate("spine", x: 10 * t));
swing.Mirror("SwingLeft");            // _l/_r, .L/.R, Left/Right, l_/r_ swapped; local-space mirror
swing.Mirror(anim.Rig, "SwingLeft");  // model-space mirror: any symmetric rig (glTF bone axes)
```

**Rest-relative** keys rotate a joint *from its bind pose in its own frame*, so `x: 40` on an elbow
means "bend 40°" on any skeleton. Euler order is X, then Y, then Z about the parent's axes (the
same as `Transform.Rotation`). Clips bind by joint **name**, so a clip built once — or loaded with
one character — plays on every skeleton with those names (exact, then case-insensitive, then
ignoring an exporter prefix like `mixamorig:`). Missing joints are reported once and skipped.

### Poses, procedural tweaks, IK

```csharp
var pose = anim.CapturePose();  Pose.Blend(a, b, 0.3f, into);  pose.Apply(0.5f, mask);
pose.Rotate("spine", x: 20);  anim.SetLocalRotation("head", q);  anim.Joint("hand_r");
pose.ToClip("Guard");                               // a one-key clip the mixer can fade into

anim.AddModifier((a, dt) => a.RotateJoint("head", y: aimYaw));     // runs AFTER the mix, every frame

var reach = anim.AddTwoBoneIK("upperarm_r", "forearm_r", "hand_r");
reach.Target = cupPos;  reach.PoleLocal = new(-0.6f, 1f, -0.6f);  reach.Weight = 1;   // or TargetObject / PoleObject / Pole
var look = anim.AddLookAt(("neck", 0.35f), ("head", 1f));  look.TargetObject = player; look.MaxAngle = 70;
var feet = anim.AddFootPlanting("hips");
feet.AddLeg("thigh_l", "shin_l", "foot_l");  feet.AddLeg("thigh_r", "shin_r", "foot_r");

// no Animator at all — a creature made of SimObjects:
IK.TwoBone(hip, knee, foot, targetWorld, poleWorld);               // returns remaining distance
IK.LookAt(head, target, localAxis: Vector3.UnitZ, maxAngleDeg: 60);
```

- **Order**: mix → modifiers in the order added. Joints the mixer drives are rewritten every update,
  so tweak them in a modifier, not before. Joints *no* action drives are never written (procedural
  code owns them); a joint that stops being driven (its one-shot ended) goes back to rest once.
  `anim.Stop()` is the exception: it freezes the pose where it is, as it always did.
- IK and look-at read world transforms **fresh from the local transforms**, so they're right
  wherever they run (modifier, game update, standalone). Two-bone IK keeps the end's animated world
  rotation by default (`IKEndRotation.KeepWorld`); `Target` sets it, `Inherit` lets it ride.
- **Pole**: a world point the knee/elbow bends toward; `PoleLocal` is in the character's space and
  turns with it. No pole keeps the animated bend plane.
- **Foot planting** probes **colliders** (`PhysicsWorld.GroundHeight`) under each animated foot, adds
  the ground height there (keeping the clip's own foot lift), drops the hips for the lowest foot and
  tilts feet to the normal. Keep the character root on the **higher** ground. Supply `Ground =
  (from, depth) => (hit, y, normal)` for terrain without colliders.
- `LookAtIK.Forward` is the joint-local axis that should aim (+Z on the Humanoid; check your glTF).

### Sharing a skeleton

```csharp
anim.Attach(sword, "hand_r", new Vector3(0, -0.07f, 0), Rig.Euler(30, 0, 0));   // rigid, follows the joint
var armor = w.Load("assets/armor.glb");                     // exported against the SAME joint names
anim.AttachSkinned(armor.Object);                           // deforms with the character's skeleton
var (mesh, skin) = SkinBuilder.Build(staticMesh, node, joints);   // skin code-made geometry to code joints
```

`AttachSkinned` matches joints by name. If the armor's joint list and inverse binds equal the
body's, it **shares the body's `Skin`** (one palette per frame for both); otherwise it gets a
remapped skin over the body's joints. The armor is re-parented under the character (culling follows
it), its duplicate joints are detached (rigid pieces on them move to the body's joints) and its own
Animator is removed. Unmatched joint names are reported. Export armor in the same bind pose as the
body.

### Measured (tools/check_animation.cs, M4, in-process)

- 50 humanoids × (walk + masked swing + additive flinch + 2-leg foot planting + 2-joint look-at):
  **0.84 ms/frame (17 µs each)**; mixer alone 0.48 ms. **0 bytes allocated per frame** after the
  first play of each action.
- Two-bone IK: end effector **0.001 mm** from 200 random reachable targets, knee within 0.03° of the
  pole plane. Phase timing: markers land on the requested times within the 1 ms test step; the
  warp mapping itself is exact (1e-5 s).

**Gotchas**

- Animated joints switch to quaternions (`UseOrientation = true`); editing `.Rotation` (Euler) on a
  joint afterwards does nothing.
- An action is cached per (clip, layer): re-playing a clip restarts it, it doesn't stack a copy. For
  two overlapping copies of one clip, put the second on another layer.
- glTF has no animation events: add markers with `clip.Mark(...)` after loading (`anim.Get("Attack")`).
- The rest pose is captured the first time the animator runs. Build or load the character at rest.
- Layer masks resolve by name; a typo prints `[anim] mask: no joint ...` once and the rule is ignored.

**Not covered**: blend trees / 2D blend spaces (crossfade + `SyncPhaseWith` cover walk↔run),
root-motion extraction, full-body / FABRIK IK for chains longer than two bones, retargeting
between skeletons with different proportions or bone axes (name binding only), dual-quaternion
skinning, more than 64 joints per skin, morph targets.

Gate: `dotnet run tools/check_animation.cs` (41 checks, ~8 s; `-- --no-sketches` for the
in-process half). Demos: `sketches/anim_layers_demo.cs`, `sketches/ik_demo.cs`.

---

## Prefabs (`.prefab.json`) — compose once, instance many

> Standard projects use **scene instances** instead (`"scene": "res://…"` — any scene file, per-instance overrides of
> exports, inner nodes and added children; see *Making a game*). A `.prefab.json` can be instanced that way too.

A prefab is a **single node plus the materials it needs**, in the same schema as a scene node.
There is no new format and no new type. A scene node that carries `"prefab"` expands from that
file at load, and saves back as just the path plus its transform — so **editing the one file
changes every instance**.

```csharp
World.Instantiate("prefabs/pine.prefab.json").At(x, 0, z).Scale(1.2f);  // from code
World.SavePrefab("prefabs/pine.prefab.json", node);                      // node -> reusable asset
```

```jsonc
// prefabs/pine.prefab.json
{
  "version": 1,
  "materials": [ { "name": "bark", "shading": "Lit", "color": "#5C3F28" } ],
  "node": { "name": "pine", "children": [ { "name": "trunk", "mesh": {"primitive":"cube"}, ... } ] }
}
```

```jsonc
// ...instanced from a scene file
{ "name": "pine_7", "prefab": "prefabs/pine.prefab.json", "position": {"x":15,"y":0,"z":-3} }
```

**Keep the prefab root's transform neutral.** An instance's transform *replaces* the root's, so if
the root carries a scale (especially a non-uniform one), every instance that sets its own scale
throws that away and the children — authored against it — come out distorted. Put the geometry in
children and leave the root an unscaled container. This is why Unity prefab roots are empty
GameObjects, and it is the single easiest way to get a prefab wrong.

**Other rules:**

- An instance persists **only its name and transform**. Anything else you change on one is lost on
  the next save. To make an instance genuinely its own thing, `SimObject.Unpack()` (or the
  editor's **Unpack** button) severs the link so it serialises in full.
- A prefab carries **its own materials**, so a scene that instances it doesn't have to declare
  them.
- The file is read and cached once; every instance after that is built from cached JSON, and all
  instances of the same primitive share one GPU buffer. 200 pines cost one file read and 3 meshes.
- Prefabs can nest. A cycle (a prefab instancing itself, directly or transitively) is detected and
  reported rather than blowing the stack.
- `SceneSerializer.ClearPrefabCache()` forces a re-read after you edit a prefab file at runtime.

---

## Material palettes and tunables

Two ways to stop a recompile: a shared `materials.json`, and `[Tunable]` static fields.

```csharp
MaterialLibrary.Load("materials.json");                     // register or RETUNE in place
MaterialLibrary.Save("materials.json", new[]{ "bark", "leaf" });
var live = new HotReloadableMaterials("materials.json");    // + file watcher
live.Tick();                                                 // from Update
```

Scene files already carry the materials they use, which keeps them self-contained. A **library** is
for the other case: a palette shared by several scenes, where retuning `bark` should change it
everywhere. Same JSON shape, so a block moves between the two by copy-paste, and a bare
`[ ... ]` array works too.

Loading **updates in place** rather than replacing, so every mesh already holding a material picks
up the change — that's what makes hot reload work at all.

```csharp
static class Config
{
    [Tunable(0f, 240f, Group = "World")]  public static float DayLength = 120f;
    [Tunable(1f, 30f,  Group = "Player")] public static float WalkSpeed = 8f;
    [Tunable(Group = "Player")]           public static bool  CanSprint = true;
}

Tunables.RegisterAll(typeof(MyGame).Assembly);   // once, at startup
Tunables.Load("tuning.json");                    // apply saved values
// ...they now appear in the editor's Tunables panel, grouped, with sliders.
```

**The field must be `static`, and cannot be `const` or `readonly`.** A const is substituted into
every call site at compile time, so there is no storage left to change; the registry rejects it
with a message rather than appearing to work. `static` is the fix.

Per-object values don't belong here — put them on a component and the inspector picks them up for
free. `[Tunable]` is for the loose constants that aren't attached to anything: day length, sea
level, walk speed, spawn density.

A **partial `tuning.json` is fine** — missing keys keep their code defaults, so adding a new knob
doesn't require updating the file first.

---

## Editor (BdvEditor): edit standard projects, inspect and drive code-first games

A Godot-style editor lives in the engine (`src/BdvEngine/Editor/`): one node tree, scripts and components
inspected and edited, the game running in the same process inside a docked Viewport. User guide: `docs/EDITOR.md`;
per-game guides: `docs/games/{Starter,Netherreign,NovaRoma,DarkerBelow}.md`.

- **Standard projects** (`project.json`, `.scene.json`, `NodeScript`) open in **edit mode** (`SceneTree.ScriptsActive
  = false`: only `[Tool]` scripts run). Exports, scripts, signals and connections, groups, scene instances and their
  overrides, `project.json` (input map, autoloads, look) are edited in place and saved as small diffs. **Play** builds
  a fresh copy of the edited scene (unsaved edits included) with scripts on; **Stop** frees everything the run made
  and restores the edited scene, its autoloads, the environment, the camera and the undo history.
- **Code-first games** run as they are; the editor shows creation sites, the game objects behind nodes
  (`[Inspectable]` + `Inspectables.Link`), and the game's **editor extension** (`IEditorExtension`) in the Game panel.
  [editor-save] **Ctrl+S saves inspector edits** (docs/EDITOR.md *Saving inspector edits*): each edit is traced through
  its creation site to the one literal / constant that sets it and rewritten in place (Roslyn, same notation, a diff
  first; the hot reload then verifies it), or — one object of many, a computed value — saved as an **override** in
  `<project>/editor/overrides.json` (node path with `#k` = k-th same-name sibling made at the same line, `site`, member
  values). `BdvEngine.AuthoringOverrides` applies overrides whenever the game builds the node, in the editor and in a plain
  `dotnet run` (`[overrides] <node>: …` the first time; `BDV_OVERRIDES=0|verbose`). Overrides never touch generated data.
- **Source is a code editor** [editor-save]: tabs, C# completion / signature help / hover / F12 / Shift+F12 / live
  diagnostics + Problems from Roslyn on the host's exact compilation (`host["compileInfo"]`), find/replace, undo, Ctrl+S →
  hot reload; tabs (unsaved text, undo) survive reloads; external changes reload or flag a conflict.
- **Web games** (TypeScript + three.js + HTML/CSS, Vite projects) are engine projects too: `tools/bdv import <game> [--args "--quick 1"]`
  (or the Project Manager's **Import web game…**) makes `~/BdvProjects/<game>/` with `project.json` `"kind": "web"` pointing at
  the game folder (never written to) and a `.csproj` importing `tools/tsnet/BdvWebGame.targets`; `tools/bdv editor|run <project>`
  and `dotnet build|run` compile the game through tsnet, and a save of a `.ts`/`.css`/`.html` reloads the page. In the editor
  the **Scene** panel lists the page's three.js scenes (`Object3D` trees), a click picks through the page's camera, the
  **Inspector** edits three objects / materials / uniforms / lights / cameras / instances live (undoable, Reset, Copy as code)
  with *Created at `src/…ts:line`*, gizmos move them, and **Elements** is a DevTools-style view of the page's DOM/CSS
  (docs/EDITOR.md *Web games*, PROJECTS.md *Web games*, TSNET.md §13). HTTP: `/editor/three/*`, `/editor/elements/*` (below).
- **Console → Gaps**: compiled TypeScript's graceful engine gaps (TSNET.md §12) — each site once, where it first ran, with
  a live hit count and its outcome, linked to the `.ts` line (`/editor/console?gaps=1`); uncaught errors and
  console.error / warn count as Err / Warn. A web game opens in the editor with `tools/tsnet/tsnet run <game> --editor`
  (add `--status-port P` for its `/status` and the editor's `/editor/*` over HTTP). Without the editor, **F12** opens the
  same entries in an overlay console (`BDV_CONSOLE=1` / `--console` at start). docs/EDITOR.md *The Console*.

`tools/bdv-editor` is the live host in editor mode: in-memory compile, hot reload on save, selection / camera /
layout / the edited scene's unsaved edits kept across reloads, and an HTTP API to drive it exactly like the user.

```bash
tools/bdv-editor                                                   # no project: the Project Manager (open/create/recent)
tools/bdv editor src/Examples/Starter                              # a standard project (window)
tools/bdv editor src/Examples/Starter --offscreen                  # headless, for you; port 5330+
tools/bdv-editor src/Examples/Netherreign -- --quick --seed 7      # a code-first game; game args after --
tools/bdv-editor src/Examples/Netherreign --offscreen -- --quick --seed 7
tools/bdv-editor sketches/hello3d.cs                               # sketches too
dotnet run sketches/x.cs -- --editor                               # no host: same editor, no hot reload (F1 toggles)
tools/bdv-editor stop                                              # or: curl localhost:5330/stop
```

Options: `--port P`, `--size 1600x1000`, `--dpr 1`, `--offscreen`; a standard project with `--play` starts playing.
Without a target the host has no project (`/status` kind `none`, `manager` true) and the editor is the **Project
Manager** (docs/EDITOR.md): `curl localhost:5330/editor/projects` lists projects (recent + `src/Examples` + `~/BdvProjects` + scan
folders, with kind and launch args), `projects/open?path=<dir>[&args=]` switches (poll `/status` until
`run.idle` is false; a build failure leaves the manager up with the errors in `projects/state`, and a fixed save
opens it), `projects/close` goes back, `projects/new?name=&template=topdown|3d|2d&dir=` creates and opens one.
`/run?target=` (empty) also closes the project. A project can declare its editor launch arguments in its csproj:
`<BdvEditorArgs>--quick --seed 7</BdvEditorArgs>` (+ `<Description>`).

**Sound Hall** (View ▸ Sound Hall, docs/EDITOR.md): every sound of the project as cards (waveform, loudness, peak),
music / ambience / loop toggles, the mix, takes + spectrogram, a listener pad, the live output, an offline audit.
A game lists its own sounds by implementing `BdvEngine.Editor.ISoundHallSource` (parameterless ctor, e.g.
`EditorExt/<Game>SoundHall.cs`: `Entries()` with groups / takes / descriptions, `Play`, `Render` offline as a `Sound`,
optional `Toggle`, `Spatial`, `Buses`); without one it shows the clips loaded into `AudioManager`
(`AudioManager.ListClips()` / `ClipSound(name, take)`) and the project's .wav files. Drive it with
`curl "localhost:5330/editor/sound/list?analyse=1"`, `sound/detail?id=`, `sound/audit` (NaN / clipping / silence),
`sound/render?id=&out=x.wav`, `sound/pad?id=&x=&y=`; headless hosts are muted, but renders and analysis still work.
`AudioManager.ReadOutput(span)` taps the final mix when the master bus runs.
`BDV_EDITOR_HOME` moves `~/.bdv-editor` (layout, settings, per-project state). The plain live host
(`tools/bdv-live`, `tools/bdv-shot`) restarts a standard project's run when its `*.json` changes, so shots are never
stale after a scene/resource edit; the editor host does not (it saves those files itself and reloads them in-process).

### Drive it over HTTP (`/editor/<cmd>?…`, JSON out, runs between frames)

```bash
E=localhost:5330/editor
curl "$E/help"                                          # every endpoint
curl "$E/state"                                         # mode (edit|play|runtime), scene, dirty, selection, camera, nodes, fps, input owner
curl "$E/tree?filter=villager&limit=20"                 # nodes: path, components, behaviours, creation site
curl "$E/tree?path=views/chars&depth=1"                 # one level of a subtree   (filter: name | t:Type | site:File)
curl "$E/select?path=views/chars/villager%230"          # %23 = '#'  (paths: name, or name#k among same-named siblings)
curl "$E/select?x=480&y=300"                            # pick at a viewport pixel (&exact=1 → the mesh itself)
curl "$E/inspect?path=…"                                # transform, components+values, creation site, instance, groups, links
curl "$E/get?path=…&member=Enemy.AggroRange"
curl "$E/set?path=…&member=Enemy.AggroRange&value=12"  # undoable; marks the scene (or the edited resource) dirty
curl "$E/undo"; curl "$E/redo"
curl "$E/pause"; curl "$E/step?n=5"; curl "$E/timescale?value=0.25"
curl "$E/play"; curl "$E/stop"; curl "$E/mode"          # standard: Play a copy / Stop restores · code-first: play/pause
curl "$E/frames?n=60"                                   # host steps 60 frames now
curl "$E/camera?mode=editor&frame=1"                    # frame the selection (frame=scene: the whole scene); &yaw= &pitch= &distance= &target= &top=1
curl "$E/gizmo?path=…&mode=translate&handle=x&dx=120&dy=0"   # scripted gizmo drag (moves the whole multi-selection)
curl "$E/screenshot?what=editor&out=/abs/e.png"         # whole editor window; what=viewport → the game picture only
curl "$E/source?path=…&radius=20"; curl "$E/context?path=…"; curl "$E/owners?path=…"; curl "$E/follow?path=…&kind=related"
curl "$E/source?file=…&line=19&col=12"                  # Source's hover text for the word at col; &def=1 = Ctrl+click (go to definition)
curl "$E/console?n=100"; curl "$E/stats"; curl "$E/focus?panel=inspector"
curl "localhost:5330/editor/reload"                     # recompile + restart, returns when the new run is up
```

A game built from `GameScene`s (docs/EDITOR.md *Game scenes*):

```bash
curl "$E/scenes"                                        # the running stack and the scenes at rest
curl "$E/scenes/code"                                   # per scene: what its code starts, loads, times, sends and hears, with lines
curl "$E/scenes/detail?scene=YardScene"                 # fields, timers, listeners, assets, objects right now
curl "$E/scenes/act?scene=YardScene&do=restart"         # start launch switch restart pause resume sleep wake stop
curl "$E/scenes/set?scene=YardScene&field=_crates&value=9"
curl "$E/scenes/add?scene=YardScene&kind=box&name=chest&at=3,0.5,2&preview=1"   # the code it would write; without preview: writes it
curl "$E/scenes/startat?scene=BossScene"                # start there after every reload (empty: as the game says)
curl "$E/rewind/play"                                   # play this project in Rewind (Mac)
```

These ports answer programs on this computer and refuse web pages (docs/SECURITY.md): plain `curl` works, a request with a
browser's headers gets 403.

Standard projects, scene authoring and game extensions:

```bash
curl "$E/scene"                                         # edited scene, dirty, dirty scenes + resources (&json=1: the text a save writes)
curl "$E/save"                                          # the scene + every edited material / data resource
curl "$E/open?scene=res://scenes/level2.scene.json"     # edit another scene (&force=1 discards unsaved edits)
curl "$E/scripts?path=…"; curl "$E/script?path=…&add=Enemy"; curl "$E/script?path=…&remove=Enemy"
curl "$E/signals?path=…"                                # signals with connections (target, method, flags, persistent, savedIn)
curl "$E/connect?path=Grove/Pickups/Coin1&signal=Collected&to=Grove/Treasury/Gate&method=Open"   # &deferred=1 &oneshot=1
curl "$E/disconnect?path=…&signal=…&to=…&method=…"
curl "$E/group?path=…&add=enemies"                      # &remove=
curl "$E/instance?scene=res://scenes/coin.scene.json&parent=Grove/Pickups&at=3,0,4"
curl "$E/overrides?path=Grove/Enemies/Slime1"           # overridden keys + the instance's saved form
curl "$E/revert?path=…&member=script.aggroRange"        # | position | rotation | scale | visible | all
```

[editor-save] The code editor and saving inspector edits (code-first games; a standard project's Play):

```bash
curl "$E/buffer/open?file=Gfx/Terrain.cs&line=243"       # a tab; buffer/tabs | text | caret?line=&col=[&endLine=&endCol=]
curl "$E/buffer/type?file=…&text=…"                     # types like a user (auto-indent; completion / signature help pop up)
curl "$E/buffer/complete?file=…&accept=WithColor"       # | key?key=enter|tab|ctrl+z|ctrl+/|ctrl+space | edit?line=&col=&endLine=&endCol=&text=
curl "$E/buffer/diagnostics?file=…"; curl "$E/buffer/problems"; curl "$E/buffer/def?file=…&line=&col="
curl "$E/buffer/save?file=…"                            # → hot reload; buffer/saveall | close?force=1 | replace?find=&with=&all=1
curl "$E/setstatic?type=TreeLod&member=Near&value=40"   # a static tunable (Objects panel): saved into its declaration
curl "$E/edits/list"                                    # pending inspector edits: where each goes (code: file, line, diff | override) and why
curl "$E/edits/save"                                    # Ctrl+S without the dialog (mode=code|override, only=i,j); Ctrl+Z (/undo) restores the files
curl "$E/edits/verify"                                  # after a save to code: the reloaded game's value vs the edit
curl "$E/overrides/list"; curl "$E/overrides?path=<node>"; curl "$E/overrides/revert?path=<node>&member=Transform.Position"
curl "$E/overrides/removeorphans"; curl "$E/reload"     # Ctrl+R
curl "$E/unpack?path=…"                                 # make an instance local
curl "$E/addnode?parent=Grove&name=Marker&script=Torch&position=1,0,2"
curl "$E/multiselect?paths=a;b;c"; curl "$E/box?x0=100&y0=80&x1=700&y1=500"; curl "$E/drop"   # drop the selection to the ground
curl "$E/copy?path=…"; curl "$E/paste?parent=…"         # across scenes
curl "$E/viewmode?shading=unlit"                        # lit | unlit | wireframe
curl "$E/snap?grid=1&surface=1&move=0.5&rotate=15"      # snapping toggles and steps
curl "$E/dialog?name=attach&path=…"                     # show a dialog to the user: attach | open | instance | new&kind= | connect&path=&signal= | close
curl "$E/project"; curl "$E/project/input?action=dash&bindings=ShiftLeft,E"; curl "$E/project/set?key=mainScene&value=res://…"
curl "$E/new?kind=script&name=Spinner&attach=Grove/Shrine"   # kind: script | scene | resource-type | resource | material…
curl "$E/ext"                                           # the game's extensions: lists, commands (+params), status
curl "$E/ext/list?list=Villagers&limit=20&values=1"; curl "$E/ext/inspect?list=Villagers&index=0"; curl "$E/ext/focus?list=…&index=0"
curl "$E/ext/run?cmd=Step%20hours&hours=6"              # a command; params by name, the rest default
```

Web games (a web project open in the editor; x, y = viewport px = the page's CSS px):

```bash
curl "$E/three/scenes"                                  # the scenes the page renders: cameras, targets, canvas rects
curl "$E/three/tree?depth=2&filter=diver"               # Object3D nodes: path (Scene#1/Group#4/diver), type, children, site
curl "$E/three/pick?x=480&y=300"; curl "$E/three/select?x=480&y=300&exact=1"   # or select?path=…, ?clear=1
curl "$E/three/inspect"                                 # transform (rotation in degrees), flags, userData, site + chain, geometry,
                                                        # materials (colours, maps, uniforms), light, camera, instanced
curl "$E/three/set?member=position.y&value=1.5"        # undoable; also material.color=#ff8800, material[1].roughness,
curl "$E/three/reset"; curl "$E/three/code"             # material.uniforms.uTime, intensity, fov, instance[3].position, layers…
curl "$E/three/gizmo?mode=translate&handle=x&dx=80"     # scripted drag through the page's camera; three/built = same creation site
curl "$E/elements/select?selector=%23status"; curl "$E/elements/inspect?props=color"   # the page's DOM (Elements view)
curl "$E/elements/style?name=color&value=red"           # undoable inline-style edit; attr?name=&value=, text?value=, copy?as=css|ts
```

**Member paths** (`set`/`get`) are case-insensitive and resolved against the node:

| Path | What it addresses |
|---|---|
| `Transform.Position`, `Transform.Position.Y`, `Visible`, `Name` | members of the node itself |
| `Enemy.AggroRange`, `LightComponent.Intensity`, `MyBehaviour#1.Speed` | a script, component or behaviour by type name (`#1` = the second of that type) |
| `Enemy.Stats.Speed` | through a reference: here the shared `EnemyStats` resource (saved by `save`) |
| `components[2].Range`, `behaviors[0].Speed` | a component or behaviour by index |
| `material.Roughness` | the first mesh's material |
| `env.Fog.Density`, `env.PostFx.Exposure`, `world.Camera.FieldOfView` | the world's environment / the world (any node path works) |
| `link.Health` / `owner.Name` | the node's linked or owning game object |
| `List[3]`, `Dict["key"]` | an element of a list or dictionary |

**Values** parse from text: numbers, `true`/`false`, enum names; `x,y,z` vectors; `#RRGGBB[AA]` or `r,g,b[,a]` colours;
quaternions as three.js XYZ degrees (`0,90,0`) or `x,y,z,w`; node paths, `res://` paths, material names.

### What the editor knows about a node

- **Creation site.** In editor mode, each `SimObject` records the first stack frames outside the engine that
  map to project source. The inspector shows "Created at `Characters/VillagerView.cs:216` (in
  `new VillagerView ← GameViews.MakeCharView ← GameViews.EnsureChar ← …`)". From there you can show the line
  in the Source panel or open it in VS Code (`BDV_EDITOR_OPEN` or Preferences set the command).
  - API: `CreationSites.Of(node)`.
  - On only with the editor (`BDV_EDITOR_TRACK=1/0` forces it). Off, the cost is one folded `static readonly`
    test.
  - On, it costs about 10–15 µs per node: one `StackTrace` walk; file:line is resolved once per distinct call
    stack.
  - After start-up, runtime spawn bursts are capped at 20 ms per 100 ms. Beyond that cap, 1 node in 16 is
    recorded.
- **Picking.** Exact, not bounding boxes:
  - static meshes go through a cached triangle BVH per mesh;
  - LOD groups test level 0;
  - skinned meshes are CPU-skinned with the current pose;
  - `InstancedMeshComponent` returns the instance index;
  - billboards are supported too.
  
  The first click selects the "entity" (`IEditorModel.PickRoot`: an instance root, a node with scripts or
  links, or an item of a big container such as `views/chars/villager`). Clicking again goes one level deeper;
  Ctrl+click picks the exact mesh.
- **Owners.** **Find owners** (or `/editor/owners`) walks the game's object graph, starting from the `Game`
  instance and every static field of the project. Engine types are not entered, nodes are recorded and never
  walked, and the walk is bounded at 400k objects / 1.5 s. It lists which plain objects hold the node or one
  of its ancestors, with the access path (`Dbg.App.Views._chars[2356].View`).
  - Entries stored under the **same key** in other maps are listed too, so `_chars[2356]` leads to the
    `Character` at `World.Chars[2356]`.
  - Going the other way, an inspected object with an `Id` finds its node: **Select node**.
  - That is how a code-first game that never registered anything still gets you from a mesh to its entity
    and back. Netherreign: villager mesh → `VillagerView` → `Character` "Alys#2356" → back to the node.

### Making your own types editor-friendly

No game-specific adapters: the editor discovers everything by reflection.

```csharp
public sealed class Enemy : NodeScript                    // standard project: [Export]s are the inspector
{
    [Export] public EnemyStats? Stats;                     // resource picker (res://), drag a file onto it
    [Export(Min = 0, Max = 1, Group = "Loot")] public float DropChance = 0.6f;   // slider, grouped
    [Export(Tooltip = "Chase range")] public float AggroRange = 40f;
    [Export] public SimObject? Target;                     // node picker (or drag a node from the tree)
    public readonly Signal<Enemy> Died = new();            // a signal: connect it in Signals & Groups
}

[Inspectable] public sealed class Character { … }         // a code-first domain class: inspectable as is
Inspectables.Link(view.Root, character);                  // where its view is built: node → entity ("Linked objects")
class Villager : IInspectable                             // optional: a title and a way back to the node
{
    public string InspectorTitle => $"{Name} ({Job})";
    public SimObject? InspectorNode => View;
}
EditorLinks.Register(viewRoot, villager);                 // a link without touching the node's metadata
```

- **Game extensions.** `public sealed class MyGameEditor : IEditorExtension` anywhere in the game's assembly
  (convention: `<Game>/EditorExt/`): `Name`, `Status()`, `Lists()` (`EditorList(name, items, label)`), `Commands()`
  (`EditorCommand(name, ctx => message, tooltip, params EditorParam[])`; `ctx.Get<T>(name)`, `ctx.Selected`,
  `ctx.Point` = the last ground click), `Focus(object)` (move the game's own camera; false → editor camera). Keep it
  side-effect free until a command runs — the three ported games' extensions never touch a game RNG, so their
  bit-exact suites stay green. See `src/Examples/*/EditorExt/`.
- **Code-first behaviours** (`BaseBehavior`/components): public fields are rows; `[Range]`, `[Tooltip]`, `[Header]`,
  `[HideInInspector]`, `[Inspect]` (private but shown) are matched by name; public C# events show as signals.
- **Values.** A `Vector3` named like a colour edits as a colour; a `Quaternion` as three.js XYZ degrees;
  `Transform.Rotation` (engine Euler) in degrees. Computed properties sit under a collapsed "Computed" row.
- **The project model** is pluggable (`IEditorModel`, `Editor/EditorModel.cs`): `StandardEditorModel` binds the
  standard project model (`Project/EDITOR_API.md`), `ReflectionEditorModel` is the reflection-only base. A richer
  one marks itself `[EditorModel(priority)]`.

### Inside the engine (when you touch Core/Engine.cs or the host)

- **Render path.** In editor mode `Engine.OnRender` runs `RenderWorld` into the Viewport panel's FBO, at the
  panel's size, through the active camera (game or editor), then draws the ImGui editor on the window target.
  The non-editor path is unchanged.
- **Game ticks.** `TickGame` is one game tick. The shell runs it 0..n times per frame: play, pause, step, time
  scale. In edit mode ticks keep running (with scripts off) so `[Tool]` scripts, animation and matrices update.
- **Edit mode at boot.** `EditorLoad` (before the game's `Init`) calls `EditorShell.EnterEditModeAtBoot`: for a loaded
  `project.json` it sets `ScriptsActive = false`, so `ProjectGame.Boot` builds the autoloads and main scene inert.
  Play/Stop (`Editor/EditorShell.Play.cs`) swaps the scene and autoloads and clears the tree's timers/deferred calls
  through reflection on `SceneTree`'s private fields (`_autoloads`, `_timers`, `_deferred`, `_toFree`) — no engine API change.
- **Viewport shading** wraps `RenderWorld` (`EditorViewport.BeginShading`: env ambient/fog/shadows/post, or
  `glPolygonMode` lines) and hides `Scene.Overlay` through the editor camera; both are restored right after.
- **Input.** `InputManager.Routed` gates what the game sees. Mouse coordinates are relative to the viewport,
  and buttons and keys arrive only while the viewport owns them. `Routed == false` restores the old
  behaviour.
- **Hosted runs.**
  - The host passes `editor`, `editorStore` (survives reloads), `editorSize`, `buildInfo`, `consoleSince`,
    `rebuild`, `target` and, on macOS, `sharedSurface` (see `EditorHostLink`).
  - The run renders the whole editor into an IOSurface shared with the window: zero-copy present, retina
    resolution. Elsewhere it falls back to readback.
  - The run's ops carry `editor`, which handles the `/editor/*` calls.

### Gotchas

- **Play is in-process.** Stop restores the scene, autoloads, timers, deferred calls, environment and camera, but
  not **static fields** in game code (a separate process would). Keep state on nodes and autoloads.
- **Edits while playing are thrown away** on Stop (they apply to the running copy) — except edits to shared
  resources (`.res.json`, materials), which are the same objects in edit and play.
- **Saves are minimal.** Scenes save through `SceneFiles.Save` (owned nodes; instances as reference + overrides);
  `project.json` and data resources are patched value by value (`JsonTextPatch`), so diffs stay one line per change.
- **Untrusted game code.** The editor catches what the game throws: in update it pauses, in render it logs.
- **Text in ImGui.** Plain `ImGui.Text*`/`SetTooltip` treat the string as a printf format: editor code uses
  `EditorTheme.Dim/Colored/TipNow` or `ImGui.TextUnformatted`.
- **Visibility.** Games may hide nodes themselves (Netherreign culls characters): the inspector says "hidden by …".
- **Undo scope.** Per run, plus a separate history while playing. A hot reload clears it; the edited scene's
  unsaved edits are kept (as text) and come back dirty. [editor-save] Kept across a reload too: the code editor's tabs
  (unsaved text, undo history), unsaved inspector edits of a code-first game, and the last save of inspector edits as an
  undo step (Ctrl+Z restores the files even after the reload that save caused).
- **Gate.** `dotnet run tools/check_editor.cs` (headless): Netherreign, NovaRoma, DarkerBelow (+ their extensions),
  then Starter: edit mode, override → save → revert round trip, data resource, signal, input action, instance,
  multi-select gizmo, copy/paste, box select, shading, Play → Stop, a play edit kept with Ctrl+S; then [editor-save] the
  code editor, write-back and overrides on a code-first fixture (`-- --save-only` runs just that part, ~4 min).

### Assets, dev views, data tables, code (feature panels)

Four panels in `Editor/{Assets,DevViews,Data,Code}`, each in the View menu. User guide: `docs/EDITOR_ASSETS.md`.
They need no per-game code: they read the game's own conventions by reflection.

- **Assets.** Every model, texture, material, sound, scene, prefab, resource and data file under the project
  (a symlinked `assets/` too).
  - Thumbnails are made in the background, at about 3 ms per frame for models, and cached in
    `~/.bdv-editor/thumbs/<hash>.png` by content hash. A standard project's scenes/prefabs are instanced with their
    scripts stripped and pictured like models. Framebuffer-rendered thumbnails are bottom-up: draw them with
    `Thumb.Uv0/Uv1`, never fixed UVs.
  - Models render with the game's materials (`ResolveGltfMaterial`).
  - Preview: orbit a model, texture channels, play / stop audio, JSON.
  - Drag into the Viewport to instance (undoable).
  - Copy `res://` / a C# snippet in the game's style (`Assets.Model("bst_bear_v0", Ids.Gen)`, `PackedScene.Load(…)`).
  - Find usages in C# and JSON.
- **Dev views.** Every `[DevView("name","desc")]` class (attribute matched by name), grouped by source folder.
  - Presets come from the description's flag lists (`--screen a|b`).
  - Run restarts the game in the editor host with `--view name` (`EditorHostLink.OpenProject`). **Back to game**
    restores the start args.
  - **Capture…** walks every view and caches a frame of each; the batch state lives in the host store.
- **Data tables.** A grid and form editor for JSON data and `.res.json` resources.
  - Columns are typed from the C# class the game deserialises into: the class whose JSON names cover the file's
    keys, followed member by member. Resources use their `[Export]`s. Anything else is inferred.
  - Edits rewrite only the edited characters (`JsonDoc`), are validated, and are one undo step each.
  - They are hot-applied into the live object: `GameData.PowerList[i].Levels[j].Mana` is set in place. Structural
    edits re-run the loader (static `*loaded*` flag reset → `Load()`, or `Reload()`). Resources go through
    `ResourceJson.ReloadInto`.
- **Code.** Roslyn over the project and the engine's sources.
  - `Microsoft.CodeAnalysis` is the one the live host loaded, or the SDK's. `Editor/Code/CodeServiceSource.cs` is
    compiled at runtime into the run's load context; only JSON strings cross.
  - Features: symbol search, go to definition, find references, outline of the Source file, the symbols of its
    current line, hover tooltips and Ctrl+click go-to-definition in Source (`SourcePanel.HoverInfo` / `CtrlClick`),
    and **What uses this?** for the selected node (the Inspector's **Uses** button).

```bash
E=localhost:5330/editor
curl "$E/routes"                                                   # every feature route + its parameters
curl "$E/assets/list?filter=bear&kind=model"   "$E/assets/thumb?path=assets/models/bst_bear_v0.glb"
curl "$E/assets/info?path=…"   "$E/assets/usages?path=…"   "$E/assets/snippet?path=…"   "$E/assets/instance?path=…&x=&y="
curl "$E/devviews"   "$E/devviews/run?name=smoke&shot=/abs/s.png"   "$E/devviews/status"   "$E/devviews/back"
curl "$E/data/get?file=assets/data/powers.json&path=POWER_LIST[meteor].levels[0].mana"   # value, schema, live, onDisk
curl "$E/data/set?file=…&path=…&value=120"     # saved + applied in the running game; /editor/undo reverts file and game
curl "$E/code/def?symbol=CharacterModels"   "$E/code/refs?symbol=GameData.Load"   "$E/code/symbols?q=Villager"
curl "$E/code/hover?file=…&line=19&word=Load"   "$E/code/uses?path=views/chars/villager%230"
```

- **Extension points**, for any new panel:
  - `[EditorPanel("Menu name", order, openByDefault, Dock = DockArea.Bottom)]` on a `Panel` subclass with an
    `(EditorShell)` constructor: listed in View, docked on first show into its area (`Left`, `LeftBottom`, `Right`,
    `BottomLeft`, `Bottom`, `Center`; `EditorPanelPlugins.cs`), its open state saved with the project's view state,
    focusable by `/editor/focus?panel=<key>`. `EditorShell.Plugin<T>()` finds one.
  - `Panel.Tick()` runs every frame, open or not (background work, pending results). `FeaturePanel`
    (`Editor/Assets/EditorExtensionPoints.cs`) is a `Panel` whose content is `DrawPanel()`.
  - `EditorApiRoutes.Register("prefix", handler, help)` adds `/editor/prefix/*`.
  - `EditorContextHooks.Providers` or `IEditorContextSource` extend "Copy context for Claude".
  - `InspectorActions.Register(new InspectorAction(label, tooltip, shown, run))` adds a button to the Inspector's
    header (next to Context); `SourcePanel.HoverInfo` / `CtrlClick` / `CursorLine` hook the Source panel.
- **Gotchas.**
  - A self-test view prints PASS/FAIL to the Console. One that ends its run leaves the editor (windowed or
    `--offscreen`) on its idle screen; **Back to game** (`/editor/devviews/back`) restarts with the start args.
  - The example games' `assets/` are shared originals: saving a data table writes them.
  - The gate is `dotnet run tools/check_editor_assets.cs` (headless, ~30 s; it edits temp copies).

### Open-world tools: World Map, Streaming, Physics 3D, Navigation, Instancing, Gallery — **docs/native/editor_world.md**

[wyrdmark-editor] Six more panels in `Editor/World/` (View menu) plus Data Tables workflows, generic; a game supplies small
providers (classes with a parameterless constructor in its assemblies, convention `<Game>/EditorExt/`):
`IWorldMapProvider` (raster + pins + height + player teleport), `IAssetGallerySource` (content cards, spawn),
`IDataTableSource` (file types, the live objects edits go into, reload, JSON options for the C# round trip, a reference copy
to diff against), `IWorldDebugSource` (a system's stats + debug lines in a debug panel). Without them: the map is a top-down
capture of the scene, the gallery the project's models. The debug panels read the engine systems directly
(`WorldStreamer.All`, the `PhysicsWorld3D` registry, the scene's `InstancePool` / `TerrainComponent` / `NavAgent`,
`ChunkStore.OpenStores`) and draw viewport overlays (one GPU line pass, depth-tested; the viewport's **Debug** menu). **Stream
from the editor camera** makes the editor camera a streaming focus and the terrains' LOD camera. WYRDMARK's providers:
`src/Examples/Wyrdmark/EditorExt/WyrdmarkEditor.cs`; a rig with every system: `tools/EditorWorldRig`. HTTP: `/editor/world`,
`worldmap/*`, `streaming/*`, `physics3d/*`, `nav/*`, `instancing/*`, `gallery/*`, `data/roundtrip|diff|take|reference`.
Gate: `dotnet run tools/check_editor_world.cs` (WYRDMARK, MALLEUS, the rig on WebGPU and GL; needs a built tools/Live).

---

## TypeScript games (tsnet)

A three.js / DOM / Web Audio game written in TypeScript (a Vite project: `index.html` + `src/`) runs **unmodified**
inside the engine: tsnet compiles its whole module closure to C# (no JS VM), the calls to `three` and the browser bind
to `BdvEngine.Three` / `BdvEngine.Dom` / `Canvas2D` / `BdvEngine.WebAudio`, and the web host
(`BdvEngine.Web.WebApp`) loads `index.html`, runs the browser event loop on the engine clock and composites the WebGL
canvas into the DOM like Chrome. `docs/TSNET.md` (§10 for web games) is the full story.

```bash
tools/tsnet/tsnet run ~/Desktop/Work/bdv-architect/netherreign                       # play it in a window
tools/tsnet/tsnet run <game> --shot out.png --frames 300 --size 1600x900 --offscreen --nostats -- --quick 1 --seed 7
#   everything after -- is the page's location.search (?quick=1&seed=7); host flags before it
tools/tsnet/tsnet run <game> --bench 600 --size 1600x900 -- --quick 1                # uncapped frame-time report
#   (--bench-ready station,bench: measure once window.game.mode is one of these — default 'playing')
tools/tsnet/tsnet run <game> --vt "seed=1;uuidSeed=0x5eed;start=fonts;frames=180" --shot x.png   # Chrome-comparable run
node tools/tsnet/web/chrome_page.mjs http://localhost:5190/ chrome.png --frames 180   # the same protocol in Chrome
#   scenarios: --vt "…;pre=60;frames=900;end=dbg.state();eval=dbg.expedition('veil', 3)"  ↔
#   chrome_page.mjs … --pre 60 --step "dbg.expedition('veil', 3); 1" --frames 900 --eval "JSON.stringify(dbg.state())"
#   played: --vt "seed=1;uuidSeed=0x5eed;start=ready;vaudio=1;frames=300;input=30:keydown KeyW,70:keyup KeyW,80:click 640 360;end=a.b|c.d()"
#   --fixed-dt 0.016667  ↔  chrome_page.mjs … --start ready --vtimers 1 --vaudio 1 --input "30:keydown KeyW; 70:keyup KeyW; 80:click 640 360"
#   (start=ready: frames from window.__ready; vaudio: AudioContext.currentTime on the virtual clock; trace=1 ↔ --trace 1:
#   Math.random call sites)
dotnet run tools/check_tsnet_web.cs [-- --quick] [-- --parts 7,8]                     # the gate
```

- **What runs** (vs Chrome, same seeds): Netherreign (menu, `?quick=1&seed=7`, 16 game hours — every Math.random
  count and sim digest identical), Darker Below (menu over the 3D lobby, `?quick=crypts` raid), Nova Roma (menu, quick
  start), Delvehold (title, `?quick=1&seed=1234`, an expedition into a generated dungeon — counts identical), Rocket
  Shop (title, the street, the campervan interior, machines and job modules on the bench with GTAO + outline + bloom),
  Pummel Quest (Canvas2D), and — played with scripted keys and clicks — Fold of the Lamb (title → New Game by mouse,
  the intro, the base, a combat room, the door room, the Lurgo fight) and Dive or Die (the camp, camp → Dive by clicks,
  a dive, the exit → diving report, the test tank): the game state after the input = Chrome's (TSNET.md §10.11).
- **Compiled in the cache**: `tools/tsnet/.cache/run/<game>-<hash>/` (C# + `tsnet-report.json`); rebuilt when the
  game, tsnet or the engine changes. `--rebuild` forces it. TypeScript errors in the game are compiled through like
  Vite does (printed, reported; JS semantics where the types are wrong); `--strict` refuses them. `--profile` builds an
  instrumented run (per-function times at exit).
- **Errors** print with TS file:line stacks (`TSNET_CONSOLE_STACKS=1` also prints the stack of an Error passed to
  `console.*`).
- **As an engine project** (TSNET.md §13): `tools/bdv import <game> --args "--quick dive"` → a project folder (`project.json`
  `"kind": "web"` + a csproj importing `tools/tsnet/BdvWebGame.targets`) that `dotnet build` / `tools/bdv run` / `tools/bdv editor`
  compile through tsnet (`tsnet webproject`, `tsnet serve` web requests: the TypeScript program is kept, only changed C# is
  rewritten); a save reloads the page. tsnet still compiles the whole program per save, so a big game takes ~20 s
  (`/status` → `reloads`). `tsnet run <project folder>` runs the game it points at.
- **Graceful gaps** (TSNET.md §12): what the engine / runtime lacks (a member, an overload, a conversion, a built-in)
  compiles to a dynamic path with JS semantics — a missing property reads `undefined`, a missing method throws
  `TypeError: x.f is not a function` only when the call runs — so a new game runs on day one. Each site is a compile
  warning (`tsnet: gap: src/x.ts:12:5: Navigator.vibrate is missing`), `--gaps-report g.json` lists them, `--strict`
  makes them (and TS errors) build errors. At run time each site is logged the first time it runs, with hit counts, in
  the run-time console (`JsDiag`, with uncaught errors and console.error / warn): `[gap] …` terminal lines, a summary on
  exit, `--runtime-report r.json`, `--status-port N` → `curl 127.0.0.1:N/status` (`"console"`; also `/console` and, with
  `--editor`, the editor's `/editor/*`), the editor's Console → Gaps, and **F12** (or backquote) in-game overlay console.
  The 8 games report 0 gaps. Still close each gap in the engine (named and shaped like the web API) — never in the game.
- **Fonts**: Google Fonts the page links come from the bundled / installed font, else from Chrome-exported glyph
  atlases (`[web] font …` lines say which); text is close to Chrome's but not shaped from the TTF.

## WebGPU backend (the default since wave 4; `--gl` for OpenGL)

A native WebGPU backend (wgpu-native v29 on Metal, through the engine's own bindings) sits next to OpenGL, behind a thin RHI
(`src/BdvEngine/Graphics/Rhi/`) with a GL backend too. **WebGPU is the default** (wave 4, docs/WEBGPU.md §14): every
sketch, game, `tools/bdv run` / `tools/bdv-editor` / `tools/bdv-live` launch, tsnet run and new project starts on
WebGPU without a flag. `docs/WEBGPU.md` is the full story (design, conventions, measurements, every wave).

```bash
dotnet run sketches/hello3d.cs                                     # WebGPU (the default: GraphicsBackend.Auto)
dotnet run sketches/hello3d.cs -- --gl                             # OpenGL (or BDV_BACKEND=gl, or EngineConfig.GraphicsBackend = Gl)
dotnet run sketches/hello3d.cs -- --webgpu                         # WebGPU or an error: no fallback (or BDV_BACKEND=webgpu)
dotnet run tools/check_backends.cs -- --quick                      # GL vs WebGPU pictures + coverage table (<tmp>/bdv_backends/coverage.md)
BDV_GATE_BACKEND=webgpu dotnet run tools/check_render.cs           # any gate on WebGPU (or -- --webgpu); a plain gate run is pinned to GL
dotnet run tools/check_webgpu.cs                                   # the gate
dotnet run tools/check_fallback.cs                                 # the automatic GL fallback, every failure stage forced
```

- **Which backend runs.** `EngineConfig.GraphicsBackend` in code wins; else `--gl` / `--webgpu` on the command line (a
  hosted run's own arguments); else `BDV_BACKEND=gl|webgpu|auto`; else the default, `GraphicsBackend.Auto`.
  - **Auto** probes WebGPU before any window exists (`Rhi/WebGpu/WebGpuProbe.cs`: library + version, adapter, the limits
    the engine needs, device, and a test surface on a detached CAMetalLayer; ~20–40 ms, and the device is the one the
    game then uses). On failure it prints ONE line, `[webgpu] unavailable (<stage>: <reason>): running on OpenGL`, and
    runs on GL with nothing half-initialised. No wgpu-native binary for the platform (natives/ has macOS arm64 only):
    GL without a word.
  - **Explicit WebGPU** (`--webgpu`, `BDV_BACKEND=webgpu`, `GraphicsBackend.WebGpu`) never falls back: it throws
    `WebGpuUnavailableException` naming the stage. **Explicit GL** never probes.
  - `Engine.Backend` / `EngineConfig.GraphicsBackend` hold the backend actually running once `Run` has started.
  - Test the failure path: `BDV_WEBGPU_FORCE_FAIL=library|adapter|limits|device|surface|window|nobinary`, or
    `BDV_WGPU_LIB=/nonexistent`. A Rust panic inside wgpu-native aborts the process and can't be caught: the probe only
    makes calls whose failures come back as statuses.
- **Gates are pinned to GL** unless asked for WebGPU: GateKit sets `BDV_BACKEND=gl` for everything a plain gate run starts
  (`Gate.Backend` = "gl"), so GL baselines keep comparing GL with GL. `BDV_GATE_BACKEND=webgpu` / `-- --webgpu` run a
  gate on WebGPU; `check_backends` runs every scene and gate on both. Write new gates against `Gate.RunSketch` and they
  follow automatically; a gate that launches the engine itself should not remove `BDV_BACKEND`.
- **No GL context on WebGPU** (wave 4): `Gfx.Gl` is null there. Use `Gfx.Ctx` for GPU work and `Gfx.HasGpu` to ask
  whether a GPU context exists yet (not `Gfx.Gl != null`).

- **What renders on WebGPU (phase B waves 1 + 2): everything a game shows**, through the same code as on GL —
  `MeshRenderer` (static / LOD / instanced / skinned meshes, custom attributes, surface hooks, shader materials,
  transparency, overlay, sky, particles, billboards, sun shadows), `PostProcess`, `Snapshot`, `--shot`; **three.js's
  renderer** (`BdvEngine.Three`: Delvehold, the tsnet-compiled TS games), **the DOM / Canvas painters** (HTML/CSS UIs),
  **the 2D lane and game UI** (`SpriteBatcher`, `Draw`, `TileMap`, 2D lighting / bloom, `UiDraw`, font atlases: every
  `OnHud`), the hand ports' own VFX / terrain passes, and (wave 3) **the editor and the live host**:
  - the editor: F1 / `--editor` / `tools/bdv-editor <t>`;
  - the live host: `tools/bdv-live <t>`; `/status` shows `run.backend`. A visible host shows a WebGPU run's frames
    through its shared IOSurface (wave 4: a GPU pass + a Metal blit, ~0.1 ms of main thread, 1–2 frames of latency) —
    no readback; hot reloads release every GPU object the run made (GPU memory flat over 20 reloads, check_live).

  Every `check_backends` scene matches GL, including Delvehold, the tsnet games, the HUDs, `--dpr 2` text and the
  editor / Project Manager. All gates pass on both backends; `check_parity` keeps one Tracking pixel.
  docs/WEBGPU.md §11–§12; §13 is the default-flip readiness report.
- **Performance architecture (wave 3, package 11; docs/WEBGPU.md §12).** Automatic on WebGPU; GL is unchanged.
  - **The GPU scene:** plain opaque MeshComponents whose (mesh, material) GL would instance keep their transforms in
    persistent GPU buffers, are frustum-culled by a compute pass and are drawn with one indirect draw per (mesh, material).
    A static object costs one matrix compare per frame.
  - **The static shadow cache:** unchanged casters are baked once and dynamic ones drawn on top: the same map, bit for bit.
  - **Async encoding:** finished stretches of the frame, and the frame's last encoder, are finished and submitted on a
    worker thread.
  - **The upload arena:** buffer uploads become one staging write per submit.
  - **Shader codegen:** dynamically indexed global `const` arrays become uniforms, because naga copied them on every
    access (10× the GPU time). Shader modules skip naga's loop bounding (`BDV_WGPU_SHADER_CHECKS`, default `bounds`).

  [dom-gpu] **Merged passes:** a render pass survives framebuffer binds until something else is recorded, and a clear
  after draws into the same target is a clear inside it (`BDV_WEBGPU_PASSMERGE=0`); blocking readbacks wait with
  non-blocking polls instead of wgpu's 1 ms-sleep wait (`BDV_WEBGPU_PRECISE_WAIT=0` also restores that).

  Kill switches for A/B: `BDV_WEBGPU_GPUSCENE=0`, `BDV_WEBGPU_SHADOWCACHE=0`, `BDV_WEBGPU_ASYNC=0`
  (`BDV_WEBGPU_ASYNC_DEPTH=1|2`, `BDV_WEBGPU_ASYNC_FRAMEEND=0`), `BDV_WEBGPU_UPLOADARENA=0`, `BDV_CONST_ARRAYS=keep`,
  `BDV_WGPU_SHADER_CHECKS=full`. `BDV_GPUSCENE_LOG=1` prints the GPU-scene counters.

  Benchmark: `dotnet run tools/bench_backends.cs -- [--rows a,b] [--rounds 3] [--png chart.png] [--out table.md]`. It
  covers the hand ports, Delvehold, the eight tsnet games (`--rows tsnet`) and `sketches/stress_scene.cs` (60k objects),
  runs Release with uncapped `--bench`, interleaves the backends and keeps the min of medians. `--dprs 1,2` also
  measures Retina (devicePixelRatio 2) and flags a row whose cost grows faster than its pixels. The WebGPU main thread is at parity with GL
  in three games and 13–43 % lower in the others, 1.4× lower on the stress scene; tables in §12.
- **Device completeness (wave 3)** through `Gfx.Ctx` on WebGPU:
  - the stencil test, stencil clears and stencil kept across passes;
  - `glPolygonMode(GL_LINE)` wireframe and `RenderbufferStorageMultisample` (4×, resolved by `BlitFramebuffer`);
  - real `GL_TIME_ELAPSED` queries, and the frame's GPU time in the stats box (`BDV_WEBGPU_GPUTIME=1`);
  - base-instance draws (`SupportsBaseInstance`, `DrawArraysInstancedBaseInstance`).

  Checked by the `webgpu_device` row (`sketches/webgpu_device_test.cs`).
- **TS games:** `tools/tsnet/tsnet run <game dir> [host flags] -- <page args>` runs on WebGPU (`--gl` for OpenGL);
  `check_backends` rows `tsnet:<game>` run them on the deterministic `--vt` protocol.
- **How engine code talks to the GPU: `Gfx.Ctx`** (`GfxContext`), a GL-shaped context with Silk's GL signatures: it
  forwards to OpenGL on GL and runs on the RHI on WebGPU (`RhiGl`: GL's textures, buffers, vertex arrays, framebuffers and
  state over render passes and pipelines). **Write new renderer code against `Gfx.Ctx`, not `Gfx.Gl`**, and use
  `Shader` subclasses for programs; porting an old subsystem = change its `GL` field to `GfxContext` (docs/WEBGPU.md §8).
  Hot uniform paths: `var loc = shader.Uniform("u_x"); shader.SetUniform(loc, v)` (no name lookup, both backends);
  arrays / matrices: `SetUniformFloats(loc, p, comps, n)`, `SetUniformInts`, `SetUniformMatrices(loc, p, cols, n)`
  (= `glUniform*v`), `UniformIfPresent`, `ActiveUniforms()` — never raw `glUniform*` / `Gfx.Gl` (invisible on WebGPU).
- **GLSL → WebGPU is automatic** (`GlslTranslator`): loose uniforms → std140 blocks, combined samplers → texture +
  sampler, buffer textures → read-only storage buffers, explicit locations, a clip-space epilogue; shaderc → SPIR-V →
  wgpu. Translations are cached on disk (`~/Library/Caches/BdvEngine/shaders`, `BDV_SHADER_CACHE=<dir>|off`): a warm
  launch translates nothing. Write shaders as before (GLSL 410 + `SetUniform`); `gl_PointSize` works for non-indexed
  `GL_POINTS` (drawn as quads on WebGPU); avoid whole-array uses of small uniform arrays and big dynamically indexed
  `const` arrays (naga copies them per invocation: warned as `const-array`), and name a `sampler2D` that reads a depth
  texture with "depth" or "shadow" in it. SPIR-V is compiled at -O0 (shaderc -O's loop phis are mis-ordered by naga 29:
  `BDV_SHADERC_O=1` only for experiments).
- **WebGPU limits that differ from GL** (reported once as `[webgpu] …`):
  - no sampler LOD bias (the DOM scales its `textureGrad` gradients instead) and no border colours;
  - viewports must lie inside the target;
  - attribute divisors ≤ 1;
  - no 8-bit indices, triangle fans or line loops (three's `LineLoop` is an indexed strip);
  - MSAA is 4× only;
  - only `GL_TIME_ELAPSED` queries;
  - the translated `gl_InstanceID` includes the base instance.
  Rasterisation ties land mirrored (the image is drawn upside-down): 2D shaders nudge exact-tie vertices
  (`Graphics/RasterNudge.cs`). `glMultiDrawElements` = merged ranges + one multi-draw-indirect (`BDV_WEBGPU_MDI=0` loops). `BDV_WEBGPU_RENDERER=phasea`
  runs phase A's standalone `RhiSceneRenderer` instead of the engine path.
- **RHI conventions:** images are GL-oriented (row 0 = bottom) on both backends; hand-written WGSL ends its vertex stage
  with `bdv_clip(...)` (`WgpuDevice.WgslClip`); branch on `device.Caps`, never on the backend.
- `BDV_DUMP_GLSL=<dir>` records every GL program the engine links (the translator's test corpus).
- **See the real window:** `--present-capture out.png [--present-capture-frame N]` saves the exact image the backend hands
  the OS at present time (WebGPU: the swap-chain texture; GL: the window's framebuffer before the swap), from a visible
  window — macOS screen captures hide windows without Screen Recording permission.
- **naga (even v29) still mis-lays out** small-element uniform arrays and non-×16 struct arrays and rejects 2-row
  matrices: the translator's padding stays (`webgpu_test --mode naga` re-measures it; docs/WEBGPU.md §3).
- **wgpu-native** lives in `natives/wgpu-native/<version>/{release,debug}` (not NuGet). The bindings are generated:
  `Graphics/Rhi/WebGpu/Native/WebGpu.g.cs` comes from that release's `webgpu.yml` via `dotnet run tools/wgpu_bindgen.cs`
  (never edit it; `-- --check` verifies it is current, `-- --abi-check` compares every struct with clang); wgpu.h extras
  are hand-written in `Native/Wgpu.Native.cs`. Calls are `Wgpu.DeviceCreateBuffer(device, &desc)` with C names
  (`WGPUBufferDescriptor`, `WGPUStringView`, callback-info structs + `[UnmanagedCallersOnly]` callbacks).
- **The debug wgpu is opt-in**: `BDV_WGPU_DEBUG=1` loads it (validation, readable errors, but unoptimised: ~10–65× the
  per-draw CPU); every build uses the release library otherwise; `BDV_WGPU_LOG=info`
  shows wgpu's log. Upgrade = new folder in `natives/wgpu-native/`, bump `BdvWgpuVersion` in BdvEngine.csproj, rerun
  the generator, fix what no longer compiles, `check_webgpu` (docs/WEBGPU.md §10).

### Performance and memory: measuring vs Chrome, mesh memory, loading under load — **docs/native/perf.md**

[malleus-perf] `--bench` reports GPU busy time (union of the frame's passes; the old span as `gpuSpan`), main-thread `work`,
hitches, `phys_footprint` (+ lifetime peak, Metal's allocated size) and mesh memory; `src/Examples/Malleus/tools/perf/perfab.mjs`
compares a native game with its three.js original in Chrome under the same definitions (interleaved rounds, load average with
every number). `Mesh.DefaultCpuCopy = MeshCpuCopy.Release` drops CPU copies after the upload (read back from the GPU on
demand); `Mesh.DefaultGpuFormat = MeshGpuFormat.Compact` packs vertices (24 B a static vertex instead of 32). `ThreadQos`
(user-interactive main thread, user-initiated loading work), `BDV_PIPESTATS=N` (end-to-end per-pass GPU time),
`BDV_GC_STRESS=N`. Gates: `check_meshmemory`, `check_gcstress`.

[malleus-perf2] Same picture, less GPU work — **on by default**, each with an off switch (docs/native/perf.md §10):
**solid program variants** (a material that never cuts draws / casts with programs compiled without the alpha-cutoff
`discard`, so a tile GPU's hidden-surface removal works: `BDV_SOLID_PROGRAMS=0`), **cutout last** (alpha-tested opaque
draws after the solid ones: `WorldEnvironment.CutoutLast`, `BDV_CUTOUT_LAST`), the **light range cut** (no falloff maths
beyond a light's range: `BDV_LIGHT_RANGE_CUT=0`). Available, off by default: the cascades' **static-caster cache**
(`ShadowSettings.StaticCasterCache`), **static merging** by material (`WorldEnvironment.StaticMerge`, visually identical),
the GPU scene for cast-override components (`WorldEnvironment.GpuSceneShadowOverrides`). One material for many textures:
**`MaterialAtlas`** (packed pages with mip-safe cells, or texture arrays; regions per vertex or per instance). Measuring:
`BDV_GPU_PASSES=1` (GPU ms per labelled pass), `BDV_CENSUS=N` (every draw: hidden? casting into view?), `BDV_OVERDRAW=N`
(fragments per pixel, heat map), `BDV_SKIP_NODES=regex` (marginal cost of a category), `BDV_AB=feature,…` (the in-run
pixel proof: the same frame rendered A, A, B and diffed). Gates: `check_staticmerge`, `check_atlas3d`, `check_solid`.

[wyrdmark-gpuprof] **The GPU timeline — docs/native/gputimeline.md.** `BDV_MTL_TIMELINE=1` (macOS WebGPU) reads Metal's own
command-buffer GPU times (a `commit` swizzle: Instruments' Metal System Trace is blocked on this machine) into the bench's
`gpuTimeline` (GPU frame interval, idle time, every pass incl. unstamped ones, `[gpu-timeline]` table; `BDV_MTL_TIMELINE_DUMP=N`
raw frame). `BDV_GPU_PASSES=1` now partitions one continuous timeline: passes + `(gap before X)` = the GPU frame interval
(`gpuPassesFrame`). Fixed: mid-frame timestamp resolves (compute passes read the previous frame's counters), recycled frame
timers. `RhiGl.SetAutoResolve(msaa, single)`: passes into a multisampled target also resolve, the later blit resolve is skipped
(the pipeline's TransparentAfterResolve world pass uses it; `BDV_AUTO_RESOLVE=0`). Hooked casters that never cut use the solid
depth stage; depth-only pipelines drop a no-effect fragment stage (`BDV_SOLID_SHADOWS=0`, `BDV_DEPTH_NOFRAG=0`).
`BDV_AB=autoresolve,hookedsolid` are their in-frame pixel proofs.

## Gates (the regression suite)

Every feature has one. They are single-file C# programs that run a sketch, measure what came out,
and set an exit code — **not** unit tests: they render real frames and assert on pixels and counts. Gates show no windows:
GateKit sets `BDV_HIDDEN=1` for every process it starts (a gate that injects input into a real window calls
`Gate.ShowWindows()` or passes `Gate.RealWindowEnvironment`; `--present-capture` runs still show theirs, briefly).

```bash
dotnet run tools/check_culling.cs     # draw calls fall, picture holds
dotnet run tools/check_cutout.cs      # a holed card casts a holed shadow
dotnet run tools/check_spotshadows.cs # spot-light shadows: occluders darken, lit floor unchanged, GL == WebGPU
dotnet run tools/check_shadows.cs     # cascades, point cubes, deformed / cut casters vs three.js r186; stability (docs/native/shadows.md)
dotnet run tools/check_lod.cs         # vertices fall, near field untouched
dotnet run tools/check_terrain.cs     # [wyrdmark-terrain] GPU terrain: exact coverage, no cracks (magenta sky), in-place edits == regenerated,
                                      #   queries == drawn surface, thread-safe, physics chunks, saves, 1 + 1/cascade draws, 0 B while streaming,
                                      #   culled shadow casters == unculled (one bounded caster vs 256 m cells; RenderAB same frame)
dotnet run -c Release tools/check_assetpack.cs   # [wyrdmark-assets] exported WYRDMARK pack: every attribute bit-equal, clips, texel-exact arrays, bakes, load time vs Chrome, lineup
dotnet run tools/check_gpuinst.cs     # [wyrdmark-gpuinst] InstancePool: GPU visible sets == CPU reference in every pass, GPU == CPU pictures, MDI per group, GL path
dotnet run tools/check_particles.cs   # cost is per system, off-screen culled
dotnet run tools/check_postfx.cs      # each post-fx knob does its own job
dotnet run tools/check_upscale.cs     # temporal upscaling: closer to full resolution than a plain stretch, no trails, both backends
dotnet run tools/check_bounce.cs      # bounced light: the right amount, the right color, not through walls (WebGPU)
dotnet run tools/check_security.cs    # what a web page or someone on the network can reach (docs/SECURITY.md)
dotnet run tools/check_editor_scenes.cs   # the Game Scenes panel: state, code reading, edits written into the code (-- --window)
dotnet run tools/check_postfx2.cs     # [wyrdmark-post] volumetric fog, GTAO, DOF, TAA, auto-exposure, LUT grade, sun shafts (-- --webgpu)
dotnet run tools/check_rendertexture.cs # RenderTexture + FullscreenPass + GpuTimer on WebGPU and GL: HDR targets, ping-pong, HUD blits, GL == WebGPU
dotnet run tools/check_audio3d.cs     # listener, positions, attenuation (MAKES NOISE)
dotnet run tools/check_navmesh.cs     # bakes from collision, routes around geometry
dotnet run tools/check_avoidance.cs   # a crowd crosses itself without touching
dotnet run tools/check_render.cs      # vertex colours, normal/emissive maps, 32 lights, overlay, shader materials, snapshot
dotnet run tools/check_materials.cs   # shared materials survive removing some users (instanced, merged, unload cycles); same-named materials stay distinct; GL == WebGPU
dotnet run tools/check_materials2.cs  # native physical model + IBL probes, lights, fog, points/lines/sprites, hooks, transmission, volume textures vs three.js r186 (both backends)
dotnet run tools/check_shaderhooks.cs # surface hooks + custom shaders on static/instanced/skinned lanes, shadows follow them
dotnet run tools/check_samplers.cs    # texture budget (both backends): frame variants, a 16-sampler material under every frame feature,
                                      #   a 20-texture one = one budget line + skipped on GL / rendered on WebGPU, one opaque capture
dotnet run tools/check_animation.cs   # layers, masks, additive, timing, loops, clips, IK, skeleton sharing
dotnet run tools/check_geometry.cs    # generator counts, closed solids, earcut, curves, tileable textures, winding
dotnet run tools/check_sdf.cs         # SDF kit: exact pruning, SIMD == scalar, MALLEUS's shadow == the TS kit (counts, vertices, renders vs three.js), < 2 s
dotnet run tools/check_synth.cs       # filters, tuning, envelopes, mixer, muffle/reverb, pan (silent)
dotnet run tools/check_audiofx.cs     # vs Chrome WebAudio: compressor, biquads, offsets/scheduling, gains, pan law (silent)
dotnet run tools/check_webaudio.cs    # BdvEngine.WebAudio vs Chrome's OfflineAudioContext (74 renders incl. HRTF, Delvehold, MALLEUS graphs), API, live context (loopback, timed, real device; silent), Fdlibm/V8Math vs V8
dotnet run tools/check_audio_codecs.cs  # MP3 / Ogg Vorbis decoders + decodeAudioData vs Chrome (every mode, all 4160 MALLEUS files), stream/seek/threads exact, no alloc (silent)
dotnet run tools/check_audio_spatial.cs # native SpatialAudio: HRTF vs Chrome's, smoother when moving, distance/cone/air/occlusion/Doppler, zone RT60, cost (silent)
dotnet run tools/check_physics_scale.cs  # grid == linear scan bit for bit, 50-480x faster, sync model
dotnet run -c Release tools/check_physics3d.cs  # [wyrdmark-physics] BdvEngine.Physics3D (Jolt): bodies, shapes, compounds, queries (+ from 8
                                      #   threads, batches == singles), contacts / sensors, joints, CCD, buoyancy, editable heightfields,
                                      #   characters (slopes, steps, snap, platforms, heaving ship deck, never on heads, push, swim,
                                      #   crouch, fly), components, determinism (×2 and 1 thread), 0 B/step, perf (CPU only, Core only)
dotnet run -c Release tools/check_cloth.cs  # [wyrdmark-cloth] cloth + wind on WYRDMARK's exported cape / karve sail: stability 30–240 Hz ×
                                      #   idle/run/sprint/roll/swim in a storm, no penetration, aero (apparent wind), determinism (jobs =
                                      #   serial), sleep / freeze / teleport / resolution LOD, cost 0 B/frame; sketch on WebGPU + GL (--cpu-only)
dotnet run tools/check_ui.cs          # drag & drop, layout, text, tooltips, focus, JSON, tweens, pixels, cost
dotnet run tools/check_css.cs         # selectors, cascade, inheritance, auto margins, z-index, flow, scrollbars, offscreen capture
dotnet run tools/check_fonts.cs       # font atlases: loaders, metrics, kerning, sizes, pixel fonts, baking
dotnet run -c Release tools/check_jobs.cs  # [malleus-crows] Jobs.For: coverage, == serial, 0 B per call, nested / concurrent callers, exceptions (CPU only)
                                      #   [wyrdmark-streaming] + the task graph: DAG order, priorities, cancel, sync points, helping, 0 B steady state
dotnet run -c Release tools/check_netzones.cs   # [wyrdmark-netzones] dedicated server + 10 SecureTransport UDP clients behind NetSim: zone
                                      #   hand-overs (one simulator, no respawn, exact AI state, exactly-once inputs, no pop), byte-equal records,
                                      #   resyncs, ChunkStore, interest = streamer, budgets, clock, lag compensation, security, 30-min soak
dotnet run -c Release tools/check_streaming.cs  # [wyrdmark-streaming] WorldStreamer determinism / budget / cancellation / 10k-cycle leaks /
                                      #   swaps without holes / foci + fences; ChunkStore round trip, migrations, crash + corruption, concurrent
                                      #   reads; GpuUploads + streamed GLBs == synchronous loads (sketch; -- --webgpu)
dotnet run tools/check_console.cs     # C# console (docs/native/console.md): evals, REPL state, private access, Dbg, errors, async waits,
                                      #   timeouts, walking/turning by injected input, time control, shots, completions, F12 prompt, CLI;
                                      #   headless + hidden-window + editor hosts, WebGPU and --gl
dotnet run tools/check_live.cs        # live host: edit → re-shot in budget, compile error → old build serves, crash → recovers, runs unload, project dev view,
                                      #   GPU memory flat over 20 reloads, visible hosts show the run's frame through the shared IOSurface (opens windows briefly)
dotnet run tools/check_parity.cs      # vs three.js r186: snapshot alpha/output, side + two-pass, receive/cast shadow, float colours,
                                      #   data textures, draw range, PCFShadowMap + normalBias; skinned sort, texture API, hidden cost
dotnet run tools/check_canvas.cs      # Canvas2D vs Chrome: 17 scenes, paint.ts port, API values, perf, CanvasTexture
dotnet run tools/check_dom_gpu_canvas.cs # [dom-gpu] GPU canvases (canvas.getGpuContext) == 2D canvases with the same pixels in 16
                                      #   paint cases, 0 readbacks per frame, WebGPU == GL; full-screen pass latency (merged passes)
dotnet run tools/check_dom.cs         # BdvEngine.Dom: web API values, pages + Delvehold UI vs Chrome (rects, pixels),
                                      #   incremental = full repaint, per-frame cost (webcss page: border-image, SVG stroke,
                                      #   scrollbars, background-clip:text, img radius)
dotnet run tools/check_webapi.cs      # vs Chrome: IndexedDB event logs + persistence, URL / URLSearchParams / base64 /
                                      #   TextEncoder, Web Animations samples + states; ResizeObserver, pointer lock, template,
                                      #   Image, SVG types, willReadFrequently, JsEventLoop tasks
dotnet run tools/check_webapp.cs      # web app host: index.html + compiled page through TsnetRunner --web (event loop, canvas in the
                                      #   DOM = window copy pixel for pixel, input, errors, location.search, URLs, clean exit)
dotnet run tools/check_tsnet.cs       # tsnet: 346 differential tests (Node vs C#, byte for byte), 2 refused constructs,
                                      #   Netherreign simulation traces identical for 10 game days
dotnet run tools/check_tsnet_web.cs   # TS web games through `tsnet run`: Vite imports / worker / globalThis fixture; Netherreign,
                                      #   Darker Below, Delvehold, Rocket Shop, Pummel Quest menus / quick starts / scenarios vs Chrome
                                      #   (Math.random counts, sim digests, screenshots); Fold of the Lamb and Dive or Die played with
                                      #   scripted input (game state, counts, screenshots; `-- --parts 7,8` runs only those);
                                      #   part 9: graceful gaps (tests/web/gaps: warnings, run-time log, --strict) + 0 gaps in every game;
                                      #   part 10: the 8 games' failure / transition flows — death, game over, next day, run end,
                                      #   save → reload → load — 0 run-time errors + the end state Chrome reaches (docs/TSNET.md §14;
                                      #   `-- --parts 10 --flows dive-or-die,cult-lamb` runs only those games)
dotnet run tools/check_three.cs       # three.js API vs three r186: maths/geometry/animation values, render parity (incl. PMREM,
                                      #   BatchedMesh, DataArrayTexture), custom attributes, renderer options / getContext().readPixels
dotnet run tools/check_three_rt.cs    # render targets, depth textures, bloom by hand, instanced/interleaved geometry, own-canvas
                                      #   renderer, window compositing/viewport/scissor, mirrored meshes, render-list order,
                                      #   Delvehold sun shadows vs three r186; Delvehold views vs the TS viewer; JsMath vs Chrome
dotnet run tools/check_autobatch.cs   # three renderer.autoBatch: same pixels on vs off (static, changing, render-target scenes,
                                      #   renderOrder, transparent, hooks), draws cut ≥ 3×; Netherreign identical, ≤ 600 draws
dotnet run tools/check_standard.cs    # standard project model: lifecycle, pause, exports, signals, instances, resources,
                                      #   autoloads, input map, bdv new → build → run, Starter plays 30 s
dotnet run tools/check_tsscripts.cs   # TypeScript scripts: bdv.d.ts type-checks, phase-5 tests (tools/tsnet/scripts-tests),
                                      #   TsGame sample (validate, autoplay state), .ts hot reload < 1.5 s + TS errors at
                                      #   their line, the editor on TS scripts, bdv new-script --ts
dotnet run tools/check_editor.cs      # editor host over HTTP: Netherreign/NovaRoma/DarkerBelow (tree, pick, inspect, creation sites,
                                      #   set+undo, gizmo, step, extensions, hot reload) + Starter (edit/save/revert, signals, input,
                                      #   instances, multi-select, copy/paste, play → stop restores the scene) + editor keyboard input
                                      #   (Ctrl/Cmd shortcuts, typing, F1; opens a window briefly) + the Console's Gaps on the tsnet
                                      #   gaps fixture and the F12 overlay (`-- --console-only`) + [editor-save] the code editor (complete,
                                      #   diagnose, save → reload, tabs across it), write-back (literal → diff → reload verifies → undo) and
                                      #   overrides (save → reload → robust identity → plain dotnet run → revert, orphans) (`-- --save-only`).
                                      #   Editor gates run on WebGPU too.
dotnet run tools/check_editor_assets.cs   # editor feature panels: asset scan/thumbnails/preview/usages/instancing, dev views
dotnet run tools/check_editor_world.cs    # [wyrdmark-editor] open-world panels on WYRDMARK / MALLEUS / tools/EditorWorldRig (WebGPU + GL): map + teleport,
                                          #   live data edit reaches the sim, C# round trip, reference diff, gallery, every overlay, GPU = CPU sets
dotnet run tools/check_project_manager.cs # editor without a project: list, open/close, new from template, build errors, switch
dotnet run tools/check_webproject.cs      # web games as engine projects: bdv import (game untouched), dotnet build + run, Project
                                          # Manager open, three bridge (scene, pick through the page camera, Created at .ts:line,
                                          # transform/gizmo/material edits + undo + Reset + code), Elements, .ts save → page reload
                                          # (selection kept, timing), tsnet error keeps the last build; -- --webgpu
dotnet run tools/check_webgpu.cs          # WebGPU backend: bindings == webgpu.h, device, readback GL == WebGPU, shader corpus,
                                          #   std140 read-back, shader cache, GPU culling + indirect == CPU, present capture, the
                                          #   engine's normal path on WebGPU == GL per scene (resources, render, shadows, skinning,
                                          #   hooks, post-fx, particles, transparency, 2D, game UI, DOM, three.js, point sprites),
                                          #   multi-draw-indirect == separate draws, GPU-scene culling == CPU culling, cached shadows
                                          #   == uncached
dotnet run tools/check_fallback.cs        # backend selection: Auto → WebGPU; every WebGPU start-up failure forced → one line, GL,
                                          #   GL's picture; no binary → GL silently; explicit WebGPU fails loudly; --gl never probes;
                                          #   hosted runs fall back the same way
dotnet run tools/check_backends.cs        # GL vs WebGPU: scene pictures (sketches, games + HUDs, Delvehold, tsnet pages, --dpr 2,
                                          #   editor / Project Manager, device features)
                                          #   + gates on both backends, coverage table
                                          #   (BDV_GATE_BACKEND=webgpu reruns any gate on WebGPU)
dotnet run tools/check_sound_hall.cs      # Sound Hall: sources, take stats, audit, toggles, pad, render; each game's own list
                                          #   (run, presets, capture), data tables (typed edit, save, hot-apply, undo), code (Roslyn)
```

Shared plumbing lives in `tools/GateKit/` — spawning a sketch, pulling numbers out of its output,
decoding and diffing PNGs, tallying ok/FAIL. Write new gates against it rather than re-rolling
process and image handling.

**Two things to know when writing one:**

- **Always pass `--shot`.** The engine exits after capturing; a sketch run without it never
  terminates, and the gate hangs rather than failing.
- **Crop off the top ~10% before comparing frames.** The stats overlay reports FPS, which
  legitimately differs between runs and would swamp any real diff.

Some sketches also self-check and print their own PASS/FAIL (`scene_roundtrip`, `collider_scene`,
`physics_test`, `particles_test`); the gates above wrap or complement those.

---

## Notes / gotchas

- **Working directory:** if your sketch loads files (`w.Load("x.glb")`, textures), paths are relative
  to where you run `dotnet`. Run from the folder that contains those assets.
- **2D needs `w.Camera.Orthographic()`** in setup, or the immediate `draw` renders through a
  perspective projection (garbage). 3D uses `Perspective()` (the default).
- **PBR metals look dark** unless something gives them a world to reflect: set
  `w.Environment.Reflections.Intensity` (see *Ambient and reflections*) and/or put lights near them.
- **One camera, one World** — `ortho` vs `perspective` is just `w.Camera.Mode`, not two systems.
- For a **full game** (not a sketch): use the standard project model (*Making a game*). The lower-level way —
  still fully supported: subclass `BdvEngine.Game`, override `Init` / `Update` /
  `Render(Shader)` (2D immediate) / `OnHud` (screen UI), boot with `new Engine(new MyGame(), cfg).Run()`.
  You get `World`, `Camera`, `ViewportWidth/Height`. `Sketch.Run` is just a thin wrapper over that.
