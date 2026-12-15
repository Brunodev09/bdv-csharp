# The C# console: evaluate C# inside a running game

A live command channel into a running BdvEngine game: send C# statements and expressions, get the last expression back as
JSON. It is the native counterpart of evaluating JavaScript in a browser page, built the way a native engine should do it:

- **C# script syntax with REPL state.** Variables, properties, methods, types and `using`s carry over from one eval to the
  next, and memory stays flat over thousands of evals.
- **Statically typed.** `dbg.lunges.Drag(8)` is checked by the compiler against the real types, a typo is a compile error
  with line and column, and `/complete` lists what is in scope.
- **Full access.** The game's and the engine's internal and private members are reachable.
- **On the main thread, between frames.** Every `await` comes back to the main thread. `await Frames(30)` and
  `await Seconds(2)` count game frames and game time.
- **Input like a player.** Hold W for two seconds, turn 30° through mouse look, walk to a point; colliders apply.
- **Fast.** A small eval answers in 6–8 ms over HTTP (30–80 ms when other agents saturate the machine), and in 32–45 ms
  through `tools/bdv eval`.

Gate: `dotnet run tools/check_console.cs` (both backends, a headless host, a hidden-window host and the editor host).
Test scene: `sketches/console_test.cs`.

## Where it works

| Host | How to reach it |
|---|---|
| live host: `tools/bdv-live <target>`, `tools/bdv run`, `bdv-shot --start` | `POST /eval` on its port, `tools/bdv eval`, F12 in its window |
| editor host: `tools/bdv-editor` | `POST /eval` on its port (5330+), `tools/bdv eval` |
| a web page under `tsnet run … --status-port N` | `POST /eval` on N (C# over the page's compiled modules and the engine) |
| from code | `await EvalService.EvaluateAsync("dbg.player.Pos")` (reply JSON) |

Compiling needs Roslyn, which the engine does not reference. The hosts that have it (tools/Live, tools/tsnet/runner)
register a compiler; a plain `dotnet run` game has none, and its evals answer `"error": "unavailable"`.

## Quick start

```bash
tools/bdv-live sketches/console_test.cs --offscreen --port 5341 -- --nostats      # leave it running
tools/bdv eval --port 5341 'dbg.help()' -v                                       # what the game exposed
tools/bdv eval --port 5341 'dbg.player.Pos'                                      # one JSON line back
tools/bdv eval --port 5341 -v 'var p0 = dbg.player.Pos; await Hold(Key.W, 2); dbg.player.Pos - p0'
tools/bdv eval --port 5341 --shot /abs/after.png 'dbg.dawn()'                    # a screenshot after the eval
echo 'await Turn(30); CameraYaw' | tools/bdv eval --port 5341 -v                  # code from stdin (or --file f.csx)
tools/bdv input --port 5341 'hold W 2s; turn 30; press Space'                    # the input script
tools/bdv time --port 5341 --pause        # --resume, --scale 0.5, --step 3
curl -s -X POST 'localhost:5341/eval?timeout=5' --data-binary 'await Seconds(2); Time.Total'
```

Without `--port`, `tools/bdv eval` uses the only running host (`~/.bdv-live`), or the only one whose target is under the
current folder. With several agents on one machine, always pass `--port` (or set `BDV_EVAL_PORT`).

## In a snippet

C# script syntax. The last expression without a semicolon is the result. Statements without a final expression return no
value (`"ok": true` and no `"value"`). Top-level `await` works.

Every snippet sees these usings:

- `System`, `System.Linq`, `System.Numerics`, `System.Collections.Generic`, `System.Threading.Tasks`;
- `BdvEngine`, `BdvEngine.Dev`;
- the game's root namespaces (where its `Game` subclass and its entry point live);
- every member of `EvalApi` (imported with `using static`).

Add your own with `EvalService.Usings` or a `using X;` in a snippet, which also stays for the evals after it.

### The game

| | |
|---|---|
| `world`, `scene`, `camera`, `game`, `engine` | the running `World`, its `Scene`, `Camera`, the `Game`, the `Engine` (`Engine.Current`) |
| `dbg` | what the game exposed through `Dbg` (below); `dbg.help()` lists it |
| `Find("level/door_3")`, `Find("door_3")` | a node by editor path, else the first node with that name |
| `Find<T>()`, `FindAll(n => …)` | the first component or behaviour of a type; every matching node |
| `Log(x)` | a line in the reply's `"log"` (objects as JSON), also printed |
| `Json(x, depth, items, privates)`, `Inspect(x)`, `Members(x)` | JSON text; JSON with private members; a type's member signatures |
| `ct` | the eval's cancellation token, cancelled when it times out |

The game's own types are in scope too. `Lunges.Hidden` reads an internal static, and `dbg.lunges._secret` reads a private
field. Types, methods and fields of the game and the engine count as public for the compiler, and the runtime is told to
skip its access checks for the snippet.

### Waiting (game frames, game time)

| | |
|---|---|
| `await Frames(n)` | after `n` more frames have rendered |
| `await Seconds(s)` | after `s` seconds of **game time** (`Time.Total`). A paused game never gets there; a time scale stretches it |
| `await Until(() => cond, timeoutS, "what")` | when the condition is true, checked at the start of every frame. Throws `TimeoutException` after `timeoutS` real seconds |
| `await UntilGameTime(() => cond, gameS)` | the same with a game-time limit |

Any other `await` also comes back to the main thread: `Task.Delay`, I/O, your own tasks.

### Time

| | |
|---|---|
| `Pause()`, `Resume()` | `Time.Paused`: frames still render, the game does not tick |
| `await Step(n)` | `Time.Step(n)`: run `n` ticks of the fixed step (also while paused); the task completes once they ran |
| `TimeScale = 0.5f` | `Time.Scale`: every tick's delta × 0.5 |
| `TimeState()` | paused, scale, total, delta, frame, ticks |

`Time.Paused`, `Time.Scale` and `Time.Step` are engine API, usable from any code. Under the docked editor they combine with
the editor's own play, pause and time scale.

### Input, the way a player gives it

`VirtualInput` injects input through `InputManager`'s injection path. The game sees exactly what a real device produces:
`IsKeyDown`, `WasKeyPressed`, `MouseDelta`, buttons, wheel, typed text, and the DOM's and the input map's ordered events.
ImGui fields get the keys and characters too, so the F12 prompt and editor fields take injected typing. Under the docked
editor, injected input reaches the game whatever has the focus.

| | |
|---|---|
| `KeyDown(Key.W)`, `KeyUp(Key.W)` | held until released (across evals) |
| `await Press(Key.Space, frames: 1)` | down, the given frames, up |
| `await Hold(Key.W, 2)`, `await Hold(new[] { Key.W, Key.ShiftLeft }, 1)`, `await HoldFrames(Key.D, 30)` | hold for game seconds or frames |
| `Look(dx, dy)` | relative mouse motion in pixels (mouse look; `MouseDelta`) |
| `await Turn(30)`, `await Turn(0, -10)` | turn the camera by degrees (+ = right / up) through mouse look, ±0.25° |
| `await WalkTo(new Vector3(4, 0, -12), within: 0.5f)` | hold W and steer with the mouse until there; `Blocked` when a collider stops the player for 1 s |
| `CameraYaw`, `CameraPitch` | the camera's heading and pitch in degrees |
| `MouseMove(x, y)`, `await Click(x, y)`, `await Click(RightButton)`, `MouseDown()`, `MouseUp()` | the pointer, in viewport pixels |
| `Wheel(-1)`, `TypeText("hello")` | wheel notches; characters |
| `await Act("hold W 2s; turn 30; press Space")` | the input script (below) |

`Turn` and `WalkTo` close the loop on the camera. They measure how far the game turns per pixel of mouse motion, then move
a few degrees per frame until the camera points where asked. This works with any sensitivity or smoothing the game has.
`WalkTo` takes `position:` (a `Func<Vector3>`) for games whose player is not the camera.

Keys are `BdvEngine.Key` values. The input script also accepts DOM codes (`KeyW`, `Digit1`, `ArrowLeft`) and short names
(`shift`, `ctrl`, `esc`).

**The input script** (`POST /input`, `tools/bdv input`, `Act`): statements separated by `;` or new lines, run in order over
frames.

```
down W | up W | press Space [frames] | hold W,ShiftLeft 2s (or 90f, 300ms) | look 120 -40 | turn 30 [pitch]
walkto 4 -12 [within] | move 640 360 | click [x y] [left|right|middle] | mousedown [b] | mouseup [b]
wheel -2 | type some text | wait 1s (or 30f) | release
```

### Screenshots

`await Shot("/abs/path.png")` saves the next rendered frame. `Shot(path, 800)` gives a PNG 800 wide (aspect kept), and
`Shot(path, 1280, 720)` gives exactly that size. Downscaling is area-averaged, upscaling bilinear. It works on both
backends, in a window, offscreen, hidden or hosted. It captures what the run renders: under the editor, the whole editor.
The result holds the path, the size, the frame's size and the frame number. Reading the pixels happens on the main thread;
encoding runs on a worker (zlib, fastest level).

`POST /eval?shot=/abs.png&shotSize=WxH` takes one after the eval and adds `"shot"` to the reply.

## The game's debug surface: `Dbg`

```csharp
Dbg.Expose("lunges", lungeDebug, "lunge tuning: Drag(frames), Reach");   // an object: dbg.lunges.Drag(8)
Dbg.Expose("dawn", () => session.Dawn(), "skip to dawn");                // a function: dbg.dawn()
Dbg.Expose("castWords", (int n) => sacraments.CastWords(n));             // dbg.castWords(3)
Dbg.Live("player", () => world.Player);                                  // read on every access: dbg.player.Pos
Dbg.Remove("lunges"); Dbg.Clear(); Dbg.Names; Dbg.Help();
```

`dbg` is **typed**. When the registry changes, the next eval compiles a view class with one property per name, typed as
the exposed object's own class, or as the delegate for a function. That gives:

- compile-time checking;
- completions;
- internal and private members of exposed objects;
- `dbg.help()`: every name with its type, its note and its members' signatures.

A value whose type C# cannot name (a closure, an anonymous type) comes back as `dynamic`, through `EvalDynamic`. That
proxy binds members by reflection, private ones included, and names what exists when a member is missing.

`Dbg` is per run (an engine static): a reload starts empty, and the game exposes again in its setup. It is thread-safe.

## Replies

```json
{"ok":true,"value":{"x":0,"y":0.02,"z":-4.07},"type":"Vector3","text":"<0, 0.02, -4.07>","id":12,
 "ms":{"queue":0.04,"compile":5.1,"roslyn":4.4,"run":259,"total":266},"frames":61,"gameTime":1.016667,
 "log":["…"],"console":["…stdout lines printed meanwhile…"],"run":1,"build":1,"backend":"webgpu","roundTripMs":266.4}
```

| Field | Meaning |
|---|---|
| `value` | the last expression as JSON |
| `type` | its runtime type (C# display name) |
| `text` | its `ToString()`, only when the type has its own |
| `frames`, `gameTime` | how much the game advanced while the eval ran |
| `ms` | where the time went: `compile` = the queue wait + Roslyn, `run` = start to result |
| `console` | stdout lines printed while the eval ran (live and editor hosts) |
| `warnings` | compiler warnings, when there are any |

Errors have `"ok": false` and an `"error"` kind:

| `error` | Contents |
|---|---|
| `compile` | `message` (the first error as `<eval>(line,col): error CSxxxx: …`), `diagnostics` (each with `line`, `col`, `endLine`, `endCol`, `id`), and a `hint` for common mistakes (a `dbg` name that does not exist lists the names) |
| `exception` | `exception` with `type`, `message`, `stack`, `inner`. The stack keeps the frames that matter: `at the snippet in <eval>:line 2`, `at Lunges.Boom() in …/console_test.cs:line 106` |
| `timeout` | the eval passed its timeout; the message says what it waited for (`waiting for Seconds(10) — game time 3.2 → 13.2 (now 5.1)`), or that the loop guard stopped a loop |
| `runaway` | no reply a while after the timeout: the main thread is stuck in code that does not return. The host stays up |
| `run-ended` | the program restarted (a save, a crash) before the eval finished |
| `unavailable` | the process has no compiler |
| `build` / `no-program` | nothing is running to evaluate in |

### How values become JSON

`EvalJson`, also usable from code: `EvalJson.Serialize(x, depth, items, privates)`.

- Numbers, strings, bools. Enums by name. NaN and ±Infinity as strings. Dates, times and GUIDs as strings.
- `Vector2/3/4`, `Quaternion` → `{"x":…}`. `Matrix4x4` → four rows. `Color` → `{"r","g","b","a"}`.
- Scene nodes → `$node` (path), name, id, visible, position, rotation or orientation, scale, worldPosition, components,
  children.
- A component → its fields, with its owner as a path.
- Lists, arrays, sets → arrays: the first `items` (default 100), then `{"$more": n}`. Dictionaries → objects.
- Other objects → `{"$type": "Player", …}` with public fields and properties (`privates=1` adds the private ones).
- An object already on the path → `{"$cycle": "$.a.b"}`. Past `depth` (default 4) → `{"$type", "$depth": true}`.
- A getter that throws → `"[threw X]"`. A `Task` → awaited (it is the result).
- A game registers its own view with `EvalJson.View<Inventory>(inv => inv.Items.Select(i => i.Name))`.

## HTTP

On the live and editor hosts, and on `tsnet run --status-port`. Code goes in the POST body (or `?code=`); options go in
the query.

| Endpoint | |
|---|---|
| `POST /eval` | `timeout=S` (default 30), `depth=N` (4), `items=N` (100), `privates=1`, `shot=/abs.png`, `shotSize=WxH` |
| `POST /input` | the input script; the reply has `steps` and what `turn` / `walkto` did |
| `GET /time` | `pause=1\|0`, `scale=0.5`, `step=N`; the reply is `TimeState()` |
| `POST /complete?pos=N` | completions at character N of the body. `items` (`label`, `kind`, `detail`), `prefix`, `replaceStart`, `container` |
| `GET /dbg` | `dbg.help()` and the snippet API |
| `GET /eval/reset` | forget the REPL state (earlier evals' declarations and their objects) |

The live host waits for a running program, building and starting it if needed, up to 120 s. A headless host
(`--offscreen`) renders no frames between requests. While an eval waits for frames or game time, the host steps them at
the fixed 1/60 s as fast as the game renders (`await Seconds(10)` ≈ 600 frames, a second or two). While an eval runs and
waits on something else (`Task.Delay`), it steps them in real time. A host with a window, or a hidden one (`BDV_HIDDEN=1`),
runs frames in real time anyway.

[malleus-sweep] Each run lives in its own collectible load context, unloaded when the run ends (`/status`
`contextsAwaitingUnload`, `/roots` names what still holds a finished run). Engine and game code must not leave a finished
run reachable from process-wide state: no `System.Threading.Timer` that outlives the program (stop it in
`LiveHosting.AtExit`), no handlers left on Silk's input devices (`InputManager.Shutdown` takes them off), no
`AppDomain.ProcessExit` handlers (use `LiveHosting.AtExit`). A leaked run keeps its whole world (MALLEUS: 1.5–2 GB) and the
next runs pile on top — MALLEUS REQUESTS #101: by the 3rd game the host passed 8–10 GB and the machine ran out of swap
(NullReferenceExceptions at static lookups, an AccessViolation, then a Bus error). `tools/check_live_multirun.cs` plays three
MALLEUS games in one host and fails if a run stays loaded or the footprint grows.

## F12: the overlay console's C# prompt

In a live host's window (`tools/bdv-live`, `tools/bdv run`), **F12** opens the overlay console. A native game under a host
gets it, but only F12 toggles it there: the backquote stays a game key. A game that uses F12 sets `DevConsole.PageUsesF12`,
and Shift+F12 toggles instead.

- The prompt along the bottom takes the keyboard when the console opens.
- **Enter** evaluates, in the same REPL session as `/eval`.
- **↑ / ↓** walk the history.
- **Tab** completes: one candidate is typed in, several show above the prompt.
- The **C#** tab shows the transcript: the code, then the value as indented JSON, or the error with its diagnostics or
  stack.

Under the docked editor the overlay is not drawn. The editor's **Console** panel has a C# prompt of its own along its
bottom: the same session, **Enter** and **↑ / ↓** as above. The code and its reply land in the Console's stream; stack
frames in game files are links. `/eval` and `tools/bdv eval` work against the editor host's port as well.

## Timeouts and runaway code

- Each eval has a timeout: `?timeout=`, `--timeout`, default `EvalService.DefaultTimeoutSeconds` = 30.
- **Async waits** past the timeout: the reply says what the eval waited for. The eval's waits are cancelled, keys it held
  are released, and its `ct` is cancelled.
- **Loops in the snippet** (`while`, `do`, `for`, `foreach`) have a guard at the top of their body (`EvalGuard.Tick()`,
  one timestamp compare). `while (true) { }` throws `EvalTimeoutException` once the timeout passes, the game goes on, and
  the REPL keeps its state.
- **Code that does not return** (an endless loop in game code the snippet called, a deadlock): .NET cannot interrupt a
  thread. The host answers `runaway` 10 s after the timeout and stays up (`/status` works). The program needs a restart
  (save a file, or `/run`).
- Infinite recursion is a stack overflow, which ends the process (as in any .NET program).

## Inside

- **The compiler** (`tools/Live/EvalCompiler.cs`, linked into `tools/tsnet/runner`). One snippet becomes one independent
  `CSharpCompilation.CreateScriptCompilation`, with its own script class (`__Eval<id>`). Usings come from the compilation
  options; a type name there is a static import.
  - **REPL state without a submission chain.** Roslyn's chained submissions (`previousScriptCompilation`, what C#
    Interactive uses) retain O(n) per submission. Measured here: 1.1–2 MB per eval, quadratic in total, about 1 GB after
    500 evals. So each eval stands alone. What earlier evals declared reaches it through forwarding members generated into
    its prelude:
    - variables become `ref` properties (assignable, `++`, `out`);
    - properties become get/set;
    - methods become calls, generic and `ref` ones included;
    - types become `using P = global::__Eval7.P;` aliases;
    - earlier `using`s are replayed.
  - Forwards read the archived submission objects (`EvalService.Instance(id)`) through the earlier submissions'
    (publicized) metadata. A redeclared name, or a forward that no longer compiles, is dropped by diagnostics (`CS0102`…),
    and the compile retries. The latest declaration wins, as in C# scripting.
  - Submissions nothing points at any more are forgotten, and their objects freed.
  - The generated prelude goes after the user's `using`s: replayed usings and aliases, the access marker, the `dbg` view,
    then one forward per line. `#line` maps the rest back to the user's lines and columns.
  - The framework comes from the SDK's reference pack.
  - The game's and the engine's metadata are referenced *publicized*: a pinned copy of their metadata tables, with every
    type, method and field made public. Explicit interface implementations and field-like events' backing fields are left
    alone. The copies are cached by MVID, so Roslyn's symbols survive reloads of the same build.
  - Scripts cannot declare assembly attributes. So `[IgnoresAccessChecksTo("Game")]` is declared on a marker class, and
    after emit its CustomAttribute row's parent is set to the assembly and the table re-sorted (ECMA-335 II.22). That makes
    the runtime skip access checks for the submission.
  - Diagnostics come from the user's tree. The emitted tree gets the loop guards.
- **The engine** (`src/BdvEngine/Dev/Eval/`):
  - `EvalService` runs the queue, the main-thread pump and the sync context, and keeps the REPL state (the compiler's
    session object and the archived submission objects) per run, as statics.
  - `EvalWaits` holds the frame and time waits. `EvalApi` is what snippets see.
  - `Dbg` keeps the registry and the typed view. `EvalJson` and `EvalReply` build the replies.
  - `EvalReferences` collects what a snippet compiles against. `EvalDynamic` is the `dynamic` fallback.
  - `VirtualInput` and `InputScript` inject input. `FrameCapture` takes screenshots.
  - Hooks: `Engine.OnUpdate` calls `EvalService.Pump()` first. `FinishFrame` (GL) and the WebGPU frame end call
    `FrameCapture.EndOfFrame`. Hosted runs publish `eval`, `evalState` and `evalPump` in their ops (Dev/LiveHosting.cs).
  - `Time` has `Paused`, `Scale`, `Step` and `Ticks`. `InputManager.InjectLook` and `VirtualActive` serve the editor's
    routing.
- **Submissions** load into the engine's own load context, so a reload unloads them with the run. Each one is a small
  assembly, about 3–5 KB.
- **No eval pending:**
  - `Pump()` is three integer reads.
  - `FrameCapture` costs one read per frame.
  - The live host's loop reads `evalState()` per iteration.
  - The gate measures 0 bytes allocated over 100 000 idle pumps.

## Measured

On the shared M4. Several agents were building at the same time (load average 20 or more on 10 cores), so the ranges are
wide. `tools/check_console.cs` prints these every run, and `?timings=1` adds the compiler's own split (`refs`, `diag`,
`emit`) to any reply.

| | |
|---|---|
| first eval of a fresh host (Roslyn warm-up in the background) | ~80 ms round trip; up to 500 ms on a saturated machine |
| a small eval, warm (`x * 2`), over HTTP | median 6–8 ms, max 13–18 ms (gate, WebGPU and GL); 30–80 ms median when the machine is saturated. The compile is most of it, the run < 1 ms |
| the same through `tools/bdv eval` (bash + curl) | 32–45 ms wall |
| memory | managed heap +8.5 MB over 300 evals and +10 MB over 500 (56 → 66 MB). A Roslyn submission chain on the same run: +960 MB over 500 |
| `await Seconds(1)` in a headless host | 61 frames in 60–140 ms |
| `await Turn(30)` | 6 frames, ±0.25° |
| idle pump | 0 bytes per 100 000 calls |
