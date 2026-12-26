# BdvEditor — the game editor

New here? `docs/START_HERE.md` gets you going in five minutes.

BdvEditor is a Godot-style editor built into the engine. It shows one tree of nodes, inspects their scripts and
components, and runs the game in the same process. It works two ways:

- **Standard projects** (a `project.json`, scenes as `.scene.json`, scripts as `NodeScript`s, like
  `src/Examples/Starter`) are fully editor-native. You edit the scene with scripts off, save it, and **Play** a
  copy of it; **Stop** brings the scene back exactly as you left it. Exports, signals, groups, scene instances
  and their overrides, the input map and the look are all edited in place.
- **Code-first games** (`src/Examples/Netherreign`, `NovaRoma`, `DarkerBelow`, `Malleus`) build their world in C#. The editor
  shows that world while it runs: click anything, find the line of C# that built it, see the game object behind
  it, tweak values, and drive the game through its own commands in the **Game** panel. **Ctrl+S saves your tweaks**:
  into the code when one literal sets the value (the line is rewritten; you see the diff first), else as an override in
  `editor/overrides.json` that the engine applies every time the game builds that object, in the editor and in a plain
  `dotnet run`. See *Saving inspector edits*.
- **Web games** (TypeScript + three.js + HTML/CSS, a Vite project) imported as engine projects (`tools/bdv import`,
  or **Import web game…** in the Project Manager). The game's own folder stays the source of truth. The Scene panel lists
  the page's three.js scenes, the Inspector edits three objects, the **Elements** view shows its HTML/CSS, and saving a
  `.ts` reloads the page. See *Web games* below.

Saving a `.cs` file (or a TypeScript script's `.ts`) hot-reloads the game, whether you save it in the editor's own code
editor (**Source**: completion, live errors, go to definition; see *The code editor*) or in VS Code. The editor keeps your
selection, camera, panels, open code tabs (with their unsaved text and undo history), unsaved inspector edits, and the
unsaved edits of the scene you were editing.

```bash
tools/bdv-editor                                                    # no project: the Project Manager (below)
tools/bdv editor src/Examples/Starter                               # a standard project (= tools/bdv-editor <dir>)
tools/bdv-editor src/Examples/Netherreign -- --quick --seed 7       # code-first games: args after --
tools/bdv-editor src/Examples/NovaRoma -- --quick --seed 1234
tools/bdv-editor src/Examples/DarkerBelow -- --quick crypts --seed 3
tools/bdv-editor sketches/hello3d.cs                                # sketches work too
```

The first launch compiles the project (about 15 s for Netherreign on an idle machine, under a second for
Starter). After that, a save rebuilds and restarts in a few seconds.

Other ways to start it:

- **Inside any running game:** press **F1** in a plain `dotnet run`. The game must have `EngineConfig.Editor` on
  (the default for sketches and standard projects; the example games turn it on with `--editor`). No hot reload
  in this mode.
- **Open at startup:** `dotnet run … -- --editor`. A standard project opens in edit mode; add `--play` to start
  playing instead.
- **Options:** `--size 1600x1000`, `--port 5331` (HTTP; default 5330 or the next free one), `--offscreen`
  (headless, for scripts), `--dpr 1` (render at 1× on a retina screen). `tools/bdv-editor stop` closes it.
- **Backend:** WebGPU is the default (wave 4; OpenGL automatically, with one `[webgpu] unavailable (…)` line, where
  WebGPU can't start). For OpenGL add `--gl` to the game's arguments (`tools/bdv-editor src/Examples/Starter -- --gl`,
  `dotnet run … -- --gl --editor`) or set `BDV_BACKEND=gl`; `--webgpu` / `BDV_BACKEND=webgpu` insist on WebGPU (an error
  instead of the fallback). The editor, its panels, the viewport, gizmos, thumbnails, the Sound Hall and the Project
  Manager look the same on both. Under the editor host both present through the host's shared IOSurface: a GL run
  renders into it; a WebGPU run's frame is copied into it on the GPU (a pass + a Metal blit, ≈0.1 ms of main thread
  at 4800×3040; the window shows the newest frame the GPU has finished, one or two frames behind). The host's
  `/status` shows `presentPath` (`surface` | `readback`), `frameCpuMs` / `presentCpuMs` and `run.backend`.

## The Project Manager

`tools/bdv-editor` (or `tools/bdv editor`) without a project opens the Project Manager, Godot's start screen:

```
┌ BdvEditor  Project Manager   Project  Help                              engine ~/dev/bdv-csharp ┐
│ [Filter projects      ] [Last opened ▾]        [+ New Project] [Open…] [Scan Folders…] [↻]      │
├──────────────────────────────────────────────────────────────┬──────────────────────────────────┤
│ Recent                                                       │  (picture of the selected one)   │
│ [pic] Netherreign  Code-first                                │  Netherreign ★                   │
│       ~/dev/bdv-csharp/src/Examples/Netherreign              │  folder · Show in Finder · Code  │
│       A Ruinarch-style villain sandbox…                      │  Arguments [--quick --seed 7]    │
│       opened 2 h ago · --quick --seed 7                      │  [ ▶ Open Netherreign ]          │
│ In your folders                                              │                                  │
│ [CG]  CollisionGame  Code-first  …                           │                                  │
└──────────────────────────────────────────────────────────────┴──────────────────────────────────┘
```

- **The list** has the projects you opened before (Recent; ★ Favourites stay on top), plus every project found in
  the scan folders: the engine's `src/Examples`, `~/BdvProjects` (where New Project puts projects), and any folder
  you add with **Scan Folders…**. A folder is a project when it has a `.csproj` that references BdvEngine and
  builds an executable; with a `project.json` it is a **Standard** project, with a `project.json` of `"kind": "web"`
  a **Web game** (made by **Import web game…**), otherwise **Code-first**. A code-first game split into a simulation
  library and its views (`Malleus` → `Malleus.Sim`, `Wyrdmark` → `Wyrdmark.Sim`) opens as is: each referenced sibling
  *library* project compiles into its own in-memory assembly (its own items, usings, `InternalsVisibleTo`), the game
  against it, and saving a library file rebuilds the library then the game; executable references (a dedicated server)
  are left out (`[wyrdmark-kernel]`, gate `tools/check_live_libs.cs`). **Open…**
  takes any project folder, `.csproj` or sketch `.cs` that is not in the list (a folder of projects becomes a scan
  folder). Right-click a row to favourite it, show it in Finder, open it in your code editor or remove it from
  the list (its files stay).
- **Open** with a double-click, Enter, or the big button. The **Game arguments** box holds what the game is
  started with (`--quick --seed 7`); it is saved per project. A project can suggest its own in its csproj:
  `<BdvEditorArgs>--quick --seed 7</BdvEditorArgs>` (and a one-line `<Description>`).
- **Pictures** are taken from the Viewport about 10 s after a project opens, every 5 minutes, and when you switch
  away from it (`~/.bdv-editor/projects/<name>-<hash>.png`). Until then the row shows the project's initials.
- **While a project opens** the window says so (the first build takes 5–15 s). If it doesn't compile, the errors
  are listed (click one to open that line in your code editor); fix them and save, and the project opens by itself.
- **New Project** makes a standard project from a template (`topdown`, `3d`, `2d`) with `tools/bdv new` and opens it.
- **Import web game…** (Ctrl+I) makes a project for a web game folder (`index.html` + TypeScript) with `tools/bdv
  import` and opens it: pick the game's folder, a name, and how — *point at the game's folder* (the default: a small
  project folder in `~/BdvProjects` or where you choose; nothing is written into the game), *copy the game into the
  project*, or *inside the game's folder* (`project.json` and a `.csproj` next to its `index.html`). **Starts with** holds
  the page's URL parameters as arguments (`--quick dive` → `?quick=dive`); it becomes the project's Game arguments.
  The list shows the game's folder under the project's.
- **Inside a project**: **File ▸ Open Project…** (Ctrl+Shift+O) shows the same list over the editor,
  **File ▸ Recent Projects** switches straight to one, **File ▸ Close Project** goes back to the start screen.
  Opening another project with unsaved scene edits asks first (Save and Open / Discard and Open).

The list is kept in `~/.bdv-editor/projects.json`; nothing is written into the projects. Over HTTP:
`/editor/projects` (list), `projects/state`, `projects/open?path=&args=`, `projects/close`,
`projects/new?name=&template=&dir=`, `projects/import?game=&name=&dir=&mode=link|copy|in-place&args=&open=0`,
`projects/scan?add=`, `projects/show?dialog=new|open|scan|import`.

## The window

```
┌ File Edit View Help     ▶ ■ ⇥ ↻ ×1.00  res://scenes/main.scene.json ●              ✓ build 3  60 fps ┐
├──────────────┬──────────────────────────────────────────────────────┬────────────────────────────────┤
│ Scene · Game │ Viewport                                             │ Inspector · Signals & Groups · │
│ Scenes       │ [camera] [Top] [Q W E R] [World] [Snap] [Surface]    │ Project · History              │
│              │ [Grid] [HUD] [Outline] [Lit ▾] [Game input]          │                                │
├──────────────┴─────────────────────────┬────────────────────────────┴────────────────────────────────┤
│ Assets · Dev Views · Files             │ Console · Source · Objects · Game · Stats                   │
│                                        │ (+ Data Tables · Code when opened from View)                │
└────────────────────────────────────────┴─────────────────────────────────────────────────────────────┘
```

Drag a panel's tab to re-dock it. **View > Reset Layout** restores the default. The layout is saved in
`~/.bdv-editor/layout.ini`, each project's view state (which panels are open, selection, camera) in
`~/.bdv-editor/projects/`. The editor writes into your project only when you save something. **Help** opens
`docs/START_HERE.md`, this guide, `docs/EDITOR_ASSETS.md`, `docs/PROJECTS.md` and the open game's
`docs/games/<Game>.md` in Source.

- **Top bar**
  - Standard project: **▶** plays the edited scene (**F5** / **Ctrl+P**), **■** stops (**F8** / **Ctrl+P**), **‖**
    pauses while playing (**F7**). Code-first game: **▶/‖** plays and pauses (**Ctrl+P**).
  - `⇥` steps one frame while paused (**F10**). `↻` recompiles and restarts (**Ctrl+R**). `◀` plays it in Rewind (Mac). `×1.00` is the time
    scale (drag; right-click resets).
  - The edited scene's file, with **●** when it has unsaved edits (orange). While playing: *▶ playing …*.
  - Right: the build. Click it to see compile errors in the Console.
- **Scene** — the live node tree (virtualised: 50 000 nodes are fine).
  - Search: names, `t:Mesh` (component or script type), `site:VillagerView` (creation site), `#123` (id).
  - Click selects; **Ctrl/Cmd+click** adds to or removes from the selection; **Shift+click** selects the range;
    double-click frames. The eye toggles visibility; **F2** renames; drag a row onto another to reparent
    (the whole selection moves); drop a scene/model file from **Files** on a row to instance it there.
  - Badges: `≡` has scripts, `⧉` is a scene instance (dimmed rows are inside an instance). In edit mode a node
    in orange is not part of the scene file (built by a `[Tool]` script) and won't be saved.
  - Right-click: duplicate, delete, add child, instance a scene here, attach script, copy/paste, open an
    instance's scene, revert it, make it local, show the code that built it, copy the path or the context.
  - *World* above the tree inspects the environment, post-processing, both cameras and the tunables.
- **Viewport** — the game renders here at the panel's exact size, so its HUD and UI work.
  - In edit mode it looks through the editor camera and the game gets no input. While playing (or in a
    code-first game) the game gets the mouse while you hover and the keyboard after you click into it (blue
    frame). **Alt+click** picks anyway; the **Select** toggle turns game input off; **F1** frees a captured mouse.
  - **Shading** (toolbar, View > Shading, **F4** cycles): *Lit* as the game draws it; *Unlit* = full ambient,
    no fog, shadows or post-processing (dark dungeons become readable); *Wireframe*. Editor-only: the game's
    environment is restored right after the draw.
- **Inspector** — the selected node: name, path (click to copy), visibility, where it is defined (*Defined in
  `scenes/main.scene.json:470`*) or created (*Created at `Characters/VillagerView.cs:216`*), the instance badge,
  groups, Transform, one section per script/component, linked game objects. Edits apply live and are undoable.
  ◀ ▶ go back and forward (**Alt+←/→**). **Context** copies the selection for Claude; **Uses** lists the code that
  uses its scripts, components, linked objects and creation site (in the Code panel). With several nodes selected
  a banner offers duplicate / delete / drop to ground / copy for all of them.
- **Game Scenes** — the scenes of a game built from `GameScene`: start, pause, look inside, add to (see *Game scenes*).
- **Signals & Groups** — Godot's *Node* dock for the selection. See *Connect a signal* below.
- **Project** — `project.json` as forms (see *Project settings*), "New …" templates and the resources by kind.
- **Game** — the game's editor extension: its status line, commands and domain lists (see *Game extensions*).
- **Source** — the code editor: every file you open is an editable tab (C#, TypeScript, JSON, Markdown, CSS, shaders) with
  highlighting; C# also gets completion, signature help, hover, go to definition, find references and live error squiggles
  with a Problems list. **Ctrl+S** writes the file and the game reloads. See *The code editor*.
- **Saved Edits** — what Ctrl+S will save in a code-first game (each inspector edit and where it goes: a line of code with
  its diff, or an override) and the overrides already saved, with Revert. See *Saving inspector edits*.
- **Assets** (thumbnails of every model, texture, material, sound and scene; drag into the viewport), **Dev
  Views** (the game's galleries and test scenes), **Data Tables** and **Code** (search, references, outline):
  see `docs/EDITOR_ASSETS.md`.
- **World Map**, **Streaming**, **Physics 3D**, **Navigation**, **Instancing**, **Gallery** (View menu; `[wyrdmark-editor]`)
  — the open-world tools: the whole world as a map with pins, overlays and click-to-teleport; the engine's world systems'
  numbers, live tweaks and viewport overlays (the viewport toolbar's **Debug** menu; *stream from the editor camera*); the
  game's content as cards; Data Tables' C# round trip and reference diff. Generic, with providers a game adds in
  `EditorExt/`: see `docs/native/editor_world.md`.
- **Console** (everything printed; build errors pinned on top; file locations are links; the graceful engine gaps of
  compiled TypeScript, category **Gaps**: see *The Console* below), **Files** (the project
  folder; double-click a scene to edit it; drag scenes and models into the viewport), **Objects** (the live C#
  objects: the Game instance, every static of the project, pinned objects), **History** (the undo stack),
  **Stats** (frame graph, update/render/UI ms, draw calls, nodes).

## The Console

```
┌ Console ───────────────────────────────────────────────────────────────────────────────────────────────────┐
│ [Clear] [✓ Auto-scroll] [✓ Info] [✓ Warn 1] [✓ Err 2] [✓ Gaps 8] [⌕ filter                          ] [Co… │
│ [gap] src/main.ts:14:7: member: Navigator.vibrate is missing  ×1  → TypeError: navigator.vibrate is not a… │
│ vibrate TypeError: navigator.vibrate is not a function                                                     │
│ [gap] src/main.ts:32:37: member: Navigator.vibrate is missing  ×5  → TypeError: navigator.vibrate is not … │
│ fixture error                                                                                              │
│ Uncaught TypeError: navigator.vibrate is not a function                                                    │
│    at gaps.main.__Module.<>c.<__init>b__7_0() in tools/tsnet/tests/web/gaps/src/main.ts:line 37            │
└────────────────────────────────────────────────────────────────────────────────────────────────────────────┘
```

Everything the program and the host print, in order, with four categories you toggle (each with its count), a text
filter, **Copy** (the lines shown) and **Clear**. Compile errors (`file.cs(12,5): error CS…`, `scripts/Door.ts(12,5):
error TS2322: …`), stack frames and gap sites are links: **click** shows the line in **Source**, **double-click** opens it
in your code editor.

- **Info** / **Warn** / **Err**: printed lines. In a compiled TypeScript program, uncaught errors, unhandled rejections
  and `console.error` count as **Err** and `console.warn` as **Warn** (their stacks point at the `.ts` lines).
- **Gaps** (lavender): the **graceful engine gaps** of compiled TypeScript (`docs/TSNET.md` §12 *Graceful gaps*): places
  where the code uses a three.js / DOM member, an overload, a conversion or a built-in the engine lacks. tsnet compiles
  each one to a dynamic path with JavaScript semantics instead of failing the build: a missing property reads
  `undefined`, a missing method throws `TypeError: x.f is not a function` only when the call runs, a conversion is
  tried at run time. Each gap **site** is listed once, where it first ran:
  `[gap] src/gapseed.ts:42:34: member: Object3D.toJSON is missing  ×33  → TypeError: scene.toJSON is not a function`
  - `src/gapseed.ts:42:34` is the site (relative to the page's folder or the project) — a link like the others;
    hovering it also shows the gap's kind and member, its hits and the frame it first ran.
  - `×33` is its live hit count (it keeps counting while the game runs).
  - `→ …` is what happened at run time when worth saying: the `TypeError` a call threw, a write the engine ignored.
    No arrow: the read gave `undefined`, or the conversion worked.
- **Clear** empties the Console *and* the run-time console behind its Gaps (the F12 overlay's and the web host's
  `/status`); a gap site is listed again the next time it runs.

You see gaps with `tools/tsnet/tsnet run <web game> --editor` and with a TypeScript-scripts project in the editor
(`tools/bdv editor <project>`). Over HTTP, `/editor/console?gaps=1` returns the Gaps category as the panel shows it
(`gapCount`, `gaps: [{site, file, relative, resolved, line, col, kind, member, count, message, note, firstFrame,
firstMs, text}]`); `show=gaps,errors,warnings` (or `all`, `info`) sets which categories the panel shows, `filter=` its
text, `clear=1` clears. A web page run with `--editor --status-port P` serves the editor's API at
`http://127.0.0.1:P/editor/…` (`tools/check_editor.cs -- --console-only` drives it on the fixture
`tools/tsnet/tests/web/gaps`).

### Without the editor: the F12 overlay console

A run without the editor (`tools/tsnet/tsnet run <game>`, a TypeScript-scripts game) has the same run-time console as
a DevTools-style drawer along the bottom of the window. **F12** toggles it, and the backquote key (`` ` ``) too unless
the page's own code uses that key.

- **All / Gaps / Errors / Warnings** with their counts, a **Filter** field, **Copy** (the entries shown, as text, to
  the clipboard), **Clear**, and on the right the gap hits, how many of the program's gap sites ran, and **×** (close).
- One row per entry: its level, the message (a gap's outcome after it, in red for a `TypeError`), the count bubble
  (`×12`), the location (relative to the page's folder). **Click** a row to expand it: the whole message, the outcome or
  where an error was caught, the gap's kind and member, the absolute location, when it first happened, the stack as
  TypeScript frames (`at step (src/main.ts:14)`). **Double-click** (or right-click ▸ *Open in code editor*) opens the
  location in your code editor (Edit ▸ Preferences / `BDV_EDITOR_OPEN`); right-click also copies the entry or location.
  Drag the drawer's top edge to resize it.
- Hidden, it draws nothing and takes nothing but its toggle key. Shown, it takes the mouse only over itself (a button
  pressed there keeps its release; releasing a button pressed in the game still reaches the game) and the keyboard
  only while its filter field has focus. Opening it releases pointer lock (the page gets `pointerlockchange`, as when
  DevTools opens).
- Open from the command line (screenshots, tests): `BDV_CONSOLE=1` (or `gaps`, `errors`, `warnings`, plus `,expand`
  to expand every entry: `BDV_CONSOLE=gaps,expand`), `--console`, or scripted input `--input "30:key F12"`.
- While the docked editor is open the drawer is off: the editor's Console has the same entries.

## Sound Hall

**View ▸ Sound Hall** opens every sound of the project on one board, as a tab next to the Viewport:

- **Cards**, one per sound, grouped: the sound's name, description, waveform, length, loudness and peak (a red
  **CLIP** when it hits full scale). Click a card to hear it; right-click to play a particular take, play it at
  the pad spot, or copy its id or the C# line that plays it.
- **Music, ambience and loops** are toggle buttons above the board.
- **Mix**: the bus volumes (the game's own buses when it has them).
- **Detail**: every take of the selected sound (its waveform; ▶ plays that take), its levels and a spectrogram.
  For music and ambience, **Analyse 20 s offline** renders a stretch of it and shows the same.
- **Live output**: the spectrum and waveform of the final mix (when the game mixes through the engine's master bus,
  `AudioManager.MasterBus = true`) and the voices playing right now.
- **Listener pad**: you are the dot in the middle; click anywhere to hear the selected sound there. When the source
  knows its spatial model, the pad is a heat map of that sound's gain, with the gain, pan and air low-pass of the spot.
  Tick *cards play at the spot* to make the whole board positional.
- **Audit**: renders every take (music and ambience: 12 s) and lists NaN samples, clipping, silence and odd
  lengths; click a problem to select it.

Where the sounds come from (the combo at the top left):

- **The game's own list**, when the game has one: Netherreign, Nova Roma, Darker Below and Delvehold list every sound id with
  its takes, groups and descriptions, render takes offline (no audio device needed) and have a spatial model.
- **Loaded clips**: whatever is loaded into `AudioManager` right now, in any project, with no code.
- **Audio files in the project**: every `.wav` under the project folder; long ones are loop toggles.

To give your game a full Sound Hall, add a class implementing `BdvEngine.Editor.ISoundHallSource` (parameterless
constructor; put it next to your editor extension, e.g. `EditorExt/MyGameSoundHall.cs`). The required members are
`Title`, `Entries()` (a `SoundHallEntry` per sound: id, group, description, kind, takes, bus, positional, details,
snippet), `Play` (take −1 = pick one the way the game does), `StopAll` and `Render` (a take's samples as a `Sound`).
Optional members: `Toggle` / `IsPlaying` (loops, music, ambience; `Toggle(e, at)` places a loop on the pad),
`Spatial` and `PadRange` (the pad), `Buses`, `Status`, `Prepare`, and `ReadOutput` (the game's own final mix for the
Live output, when it doesn't mix through `AudioManager`). A source that is also `IDisposable` is disposed when the run
ends (close live audio contexts there). Over HTTP:
`/editor/sound/list`, `sources`, `source?name=`, `play?id=&variant=&x=&y=`, `stop`, `detail?id=`, `audit`,
`render?id=&out=x.wav`, `bus?name=&value=`, `pad?id=&x=&y=`, `view?section=pad` (bring a section into view).

## Shortcuts

| Keys | Action |
|---|---|
| **W / E / R / Q** | move / rotate / scale gizmo / select only |
| **X** | gizmo in local or world space |
| **Ctrl** while dragging | invert grid snapping (**Snap** sets the default; steps in Edit > Preferences) |
| **Shift** while moving | invert snap-to-surface (**Surface** sets the default) |
| **End** | drop the selection to the ground |
| **F** | frame the selection (switches to the editor camera) |
| **C** / **T** / **G** / **F4** | game ⇄ editor camera / top-down ortho / grid / shading |
| RMB drag · Alt+LMB drag | orbit |
| MMB drag · Shift+RMB drag | pan |
| Wheel | zoom (while flying: fly speed) |
| RMB + W A S D Q E | fly (Shift = faster) |
| Click / click again / Ctrl+click | select the entity / one level deeper / the exact mesh |
| **Shift+click** / LMB drag on empty space | add to the selection / box select |
| **Ctrl+Z / Ctrl+Y** (or Ctrl+Shift+Z) | undo / redo |
| **Ctrl+S** | standard project: save the scene and every edited material / data resource; code-first game: save the inspector edits (into the code or `editor/overrides.json`); playing: keep the play edits in the scene; in the code editor: save the file |
| **Ctrl+O** | open another scene (standard projects) |
| **Ctrl+C / Ctrl+X / Ctrl+V** | copy / cut / paste nodes (works across scenes and reloads) |
| **Ctrl+D**, **Del**, **Ctrl+N** | duplicate, delete, add child |
| **Ctrl+I** | instance a scene / prefab / model |
| **F5 / F8 / F7** | play / stop / pause (standard projects) |
| **Ctrl+P**, **F10**, **Ctrl+R** | play ⇄ stop (standard) or play ⇄ pause (code-first), step, recompile |
| **Ctrl+F** | search the scene |
| **Ctrl+Shift+C** | copy context for Claude |
| **Esc** | select the parent |
| **F1** | hide the editor (game full window) / free a captured mouse |

On macOS, Cmd works wherever Ctrl is listed.

## Standard projects (the Godot workflow)

`tools/bdv editor <project>` opens the project's main scene in **edit mode**: `SceneTree.ScriptsActive` is off,
so no script runs except those marked `[Tool]`. What you see is the scene file plus your unsaved edits.

### Edit, save, play, stop

1. Click an enemy in the viewport (or the tree). Its `Enemy` section lists the script's `[Export]`s with their
   ranges (sliders), groups (*Loot*), tooltips, enums (combos), node references (a picker over the scene, or
   drag a node from the tree) and resource references (`res://` picker, or drag a file from Files).
2. Change *Aggro Range*. The value turns **orange**: the enemy is an instance of `enemy.scene.json`, and the
   value now differs from that scene — an override. The title shows **●**.
3. **Ctrl+S** writes `scenes/main.scene.json`. Only what changed is written (here one `"script": {"aggroRange": 12}`
   line in the instance's entry); edited materials and data resources are saved too.
4. Right-click the orange label > **Revert to scene value** (or the instance badge's **Revert all**). Undo works
   on all of this; undoing back to the saved state makes the scene clean again.
5. **▶ Play** (F5). The editor builds a fresh copy of the scene from its text (unsaved edits included), creates
   the autoloads, and turns scripts on. Play with it; inspect and tweak the running copy freely.
6. **■ Stop** (F8). Everything the run created is freed, timers and deferred calls are dropped, and the edited
   scene, its autoloads, the environment, the game camera and your undo history come back exactly as before.
   Nothing the run did is saved.

The one thing a run can leak is **static state in game code** (a static list, a singleton): it lives in the
process, which Godot would restart. Keep game state on nodes and autoloads.

### Scripts

- **Attach Script…** (Inspector, tree context menu, Edit menu) lists the project's `NodeScript`s; **New Script…**
  there (or File > New > Script) writes `scripts/<Name>.cs` from `tools/templates/files/script.cs` (or `.ts`, see
  *TypeScript scripts*), the host compiles it and the editor attaches it once the reload is up.
- A script section's **×** (or right-click > Remove script) detaches it. Both are undoable and saved.
- **Data resources** (`Resource` classes such as `EnemyStats`): click the resource link of an export to inspect
  the shared `.res.json`; edits mark it dirty and **Ctrl+S** writes it.

### TypeScript scripts

A script can be a TypeScript class in `scripts/*.ts` (`docs/PROJECTS.md` *Scripts in TypeScript*; the sample is
`src/Examples/TsGame`). It compiles to a real C# class of the project, so the editor treats it like a C# script.

- **New Script…** has a *Language* switch: C# or TypeScript. It starts on TypeScript when the project already has
  `.ts` scripts. **File > New** also lists *Script (NodeScript, TypeScript)* and *Resource type (data class,
  TypeScript)*. The first TypeScript script also writes `tsconfig.json` and adds the TypeScript build step to the
  `.csproj`, as `tools/bdv new-script --ts` does. A class name that another script or resource uses is refused.
- **Attach Script…** lists TypeScript classes next to C# ones, with their file (`scripts/Door.ts`).
- **Inspector**: `@Export` fields show exactly like `[Export]` ones: ranges as sliders, groups, tooltips, enums as
  combos, node and `res://` pickers (also when typed with a TS script or resource class), and `string[]` lists with
  **+** and **−**. The section says *script (TypeScript)* and links to the class's line in its `.ts`.
- **Source** shows `.ts` files with highlighting. Hover a name to see its declaration; **Ctrl/Cmd+click** goes to it:
  in the same file, in an imported module (`./lib/ease`), or a class of the project or the engine. In C# code,
  Ctrl+click on a TypeScript class opens its `.ts` too. **Code > Outline**
  lists the file's classes and members. *Find source*, the Inspector link and **Open in editor** open the `.ts`, never
  the generated C# in `obj/tsnet/`.
- **Console**: TypeScript errors (`scripts/Door.ts(12,5): error TS2322: …`) are pinned like C# ones and link to their
  line. Stack traces of a TS script point at its `.ts` lines and link there too. Code that uses something the engine
  lacks compiles anyway (a graceful gap) and shows up in the Console's **Gaps** when it runs (*The Console* above).
- `@Tool` scripts run in edit mode like `[Tool]` ones. The nodes they build (the sample's fence posts) are orange in
  the tree and are never saved.

Over HTTP: `/editor/exports?path=` (a node's scripts and their exports: type, kind, range, group, tooltip, enum names,
widget, value; `?res=res://…` for a resource), `/editor/build` (the build's errors with their files and lines),
`/editor/scriptsource?type=Door` (where a class is declared), `/editor/console?links=1` (`&gaps=1`: the Gaps) and
`/editor/new?kind=script-ts|resource-type-ts&name=&attach=`.

### Scene instances

- **File > Instance Scene** (Ctrl+I), a tree row's *Instance scene here*, or **drag a `.scene.json`/`.glb` from
  Files into the viewport**: it lands at the ground point under the mouse, owned by the edited scene.
- The badge *⧉ instance of res://scenes/enemy.scene.json* offers **Revert all** (drop every override, keep where
  you placed it), **Open scene** (edit the source; on save every instance updates) and **Make local** (unpack:
  the nodes become ordinary nodes of this scene).
- Overridden values are orange: script exports and Transform rows (right-click the label > Revert to scene value);
  the badge says how many keys this node overrides (hover for the list).

### Connect a signal

**Signals & Groups** lists the node's signals — the built-in ones (`TreeEntered`, `ReadySignal`, …) and each
script's `Signal<T>` fields — with their connections, *saved in res://…* or *made in code*.

1. **Connect…** opens the dialog: pick the receiving node (the scene and the autoloads), then a method from
   the compatible ones (or type a name you'll write next), Deferred / One shot.
2. **Connect** adds it to the scene's `"connections"` (`{ "from": "Pickups/Coin1", "signal": "Collected", "to":
   "Treasury/Gate", "method": "Open" }`). **×** on a connection removes it. Both are undoable.

Groups: **+** in the Inspector or **Add to group** in the panel (persistent: saved as `"groups"`); runtime groups
are shown dimmed. *N node(s)* selects every node of the group.

### Project settings

**Project** edits `project.json` as forms and writes back only what changed (the file keeps its layout):

- **General**: name, main scene (combo + *Edit*), window title and size.
- **Look**: the `render.environment` preset (combo, *Apply now*), and **Capture look** — tune the environment in
  Inspector > World, then write it into a `.env.json`. Over an existing preset only the values that changed are
  rewritten (the rest keeps its spelling, e.g. `"#8FB1D3"`).
- **Autoloads**: rename, reorder, remove, add a script or a scene (applies on the next start).
- **Input map**: each action's bindings as chips; click one and press a key, mouse button or wheel to rebind,
  **+** adds one, right-click removes it; *Add action*. Saving applies the map to the running game at once
  (a green dot shows an action is pressed). Gamepad bindings (`Pad:A`, `Pad:LeftX-`) are typed in *Raw*.

### More

- **File > Open Scene** (Ctrl+O, or double-click a scene in Files) edits another scene; unsaved edits ask first.
- **File > New > Scene / Script / Resource type** use the same templates as `tools/bdv new-*`.
- A hot reload (saving any `.cs`) keeps the scene you were editing and its unsaved edits — still dirty.
- `[Tool]` scripts run in edit mode (Godot's `@tool`): use them for previews that must show while editing.

## Scene authoring

- **Multi-select**: Ctrl/Cmd+click and Shift+click in the tree, Shift+click in the viewport, or **drag a box** on
  empty viewport space (Shift/Ctrl adds). The gizmo moves, rotates (about the primary node) and scales the whole
  selection as one undo step; delete, duplicate, copy, drop to ground and reparent act on all of it.
- **Snapping**: grid steps (move / rotate / scale) with **Snap** or Ctrl; **Surface** (or Shift) makes the centre
  and plane handles land the node on whatever is under the mouse, ignoring the selection itself. **End** drops the
  selection straight down onto the surface below.
- **Copy / paste across scenes**: Ctrl+C copies the selection as scene JSON (also to the system clipboard), Ctrl+V
  pastes under the selection (or the scene root) of whatever scene is open — instances stay instances.
- **Drag and drop**: a scene, prefab or `.glb` from Files into the viewport instances it at the ground point;
  onto a tree row instances it under that node; onto a resource field assigns it.
- **Shading**: Lit / Unlit / Wireframe (F4).

## Game scenes (games built from `GameScene`)

A game started with `BdvGame.Run` is a set of `GameScene` classes: `Preload`, `Create`, `Update`, and `Scenes.Start(…)` to go
from one to the next, as in Phaser. The **Game Scenes** panel (left, next to *Scene*) shows them and works on them while the
game runs.

**The list** has the running scenes on top, in drawing order, then the ones at rest. Start, launch, pause, restart or stop
any of them from its row; right-click for *switch to*, *sleep*, *wake*, and **Start here after every reload**: while you work
on the boss room, every save brings you back to the boss room. (The same without the editor: `--start-scene BossScene`.)

**Click a scene** to see what it holds and what its code does:

| Section | Shows |
|---|---|
| Where it leads | the scenes its code starts, and the scenes that start it; a click opens the line |
| Fields | its own fields, live and editable, private ones too |
| Timers | what waits and when it is due; fire it now, or cancel it |
| Events | what it listens to and what it sends; send one yourself, with data |
| Assets | what `Load` brought in |
| Objects | what it made; a click selects it |

**Add to scene** writes a new object into the scene's `Create()`: a shape, a light, a model, a sprite, an empty group. You see
the line before it is written. A model or picture gets its `Load` line in `Preload()` too. The game reloads, the new object is
there and selected, and Ctrl+Z takes the line out again.

**Move something, then Ctrl+S.** An object made by the scene's helpers keeps its place in the same line of code:

```csharp
Add.Box(1, 1, 1, crate, "crate").At(3, 0.5f, 2);      // dragged, scaled, saved:
Add.Box(1, 1, 1, crate, "crate").At(4.2f, 0.5f, 2).Scale(1.5f);
```

`.At`, `.Scale` and `.Rotate` are changed or added, and a light's color, strength and range go into the call that made it. The
way the code is written stays: a number that had an `f` keeps it. An object made in a loop or from a variable has no line
of its own, so its edit becomes an override instead (*Saving inspector edits*).

**New scene…** makes a class next to the others. If a scene throws, its row says so and the others go on.

Over HTTP: `/editor/scenes` (`/editor/scenes/code` for what every scene's code does; `/editor/help` lists the rest).
Gate: `tools/check_editor_scenes.cs`.

## Play in Rewind (Mac)

**◀** in the top bar (also **File > Play in Rewind**, and the right-click menu of a project in the Project Manager) hands the
project to **Rewind**, the Mac app that plays a game, keeps its last 30 seconds and lets you pin comments to the world when
you pause. The game in the editor pauses. Rewind builds from the files on disk, so save first; the editor warns when
something is unsaved.

Rewind plays a project it knows at once. A project it has never seen is added to its list and waits for you to press Play,
because playing it runs its code. The button is there when the app is in `~/Applications` or `/Applications`
(`BDV_REWIND_APP` names another place).

## Code-first games

### Find the code that builds this thing

1. Click it in the viewport. The first click selects the entity (a villager); clicking again goes one level
   deeper; **Ctrl+click** goes straight to the exact mesh.
2. The Inspector says **Created at `Characters/VillagerView.cs:216`** and lists the call chain under it.
3. Click the location to show the line in **Source**, or **open ↗** to open it in VS Code (Edit > Preferences, or
   `BDV_EDITOR_OPEN="cursor -g {file}:{line}"`). Right-click the node > **Find all built here** filters the tree to
   every node made at that call site.

Creation sites are recorded only while the editor runs (about 10–15 µs per node, budgeted during spawn bursts).

### See the game object behind a node

The three example games mark their domain classes `[Inspectable]` and link each view to its entity
(`Inspectables.Link(view.Root, character)`), so selecting a villager, monster or building shows a **Linked
objects** entry: the `Character` with its needs, statuses, relations and task. For games that don't, **Find
owners** walks the object graph and finds who references the node (and the entity stored under the same key in
other maps, ★).

### Tweak a value, then save it

Drag any value and watch the game update; Ctrl+Z undoes. **Ctrl+S saves the tweaks**: each goes into the line of code that
sets it (you see the diff first), or into `editor/overrides.json` when no single line does. The title shows ● while
something is unsaved. Everything is in *Saving inspector edits* below. The **⎘** button on a section header still copies
its values as C# (`lightComponent.Intensity = 8f; …`); materials and Transform have **Copy as code** too.

### Game extensions

A game teaches the editor its domain in one class — no editor changes. The **Game** panel shows it:

```csharp
// <Game>/EditorExt/MyGameEditor.cs — found by reflection in the game's assembly
public sealed class MyGameEditor : IEditorExtension
{
    public string Name => "My Game";
    public string? Status() => $"Day {World.Day} · {World.Villagers.Count} villagers";
    public IEnumerable<EditorList> Lists()
    {
        yield return new EditorList("Villagers", () => World.Villagers, o => ((Villager)o).Name);
    }
    public IEnumerable<EditorCommand> Commands()
    {
        yield return new EditorCommand("Step hours", ctx => { World.Step(ctx.Get("hours", 6)); return "done"; },
            "Fast-forward", new EditorParam("hours", 6));
        yield return new EditorCommand("Spawn wolf here", ctx => { World.Spawn("wolf", ctx.Point!.Value); return null; });
    }
    public bool Focus(object target) { if (target is Villager v) { Camera.Jump(v.X, v.Z); return true; } return false; }
}
```

- **Lists** are evaluated when drawn: click an item to inspect it, double-click to focus it.
- **Commands** get typed parameters (int, float, bool, string; `Choices` → a combo) and a context: the inspected
  object, the selected node, and `Point` — the last ground point you clicked in the viewport.
- **Focus** moves the game's *own* camera (a strategy map camera would undo the editor camera). Return false to
  let the editor camera frame the object instead.

Shipped: `Netherreign/EditorExt/NetherreignEditor.cs` (villagers, creatures, settlements, structures, powers; step
hours, speed, grant/cast powers, spawn creatures; focus moves the map camera), `NovaRoma/EditorExt/NovaRomaEditor.cs`
(creatures, citizens, buildings, POIs, drops, game state; give items, spawn, build, recruit, time of day, simulate,
teleport) and `DarkerBelow/EditorExt/DarkerBelowEditor.cs` (monsters, rivals, interactables, raid; spawn monsters,
give items, kill all, teleport, heal).

### Hot-reload a change

Edit any `.cs` file and save. The top bar shows *compiling…*, then the game restarts; selection (by path), editor
camera, panels and layout are restored. A broken build keeps the old one running and pins the errors in the
Console, each linking to its line. **↻** / **Ctrl+R** recompiles on demand.

## The code editor

**Source** is a code editor. Open a file from a creation site, a Console error, **Files**, the Code panel or Help, and it
becomes a tab; edit it right there.

```
┌ Source ────────────────────────────────────────────────────────────────────────────────────────────────┐
│ ◀  Glass.cs (2) ●   Flames.cs   Precinct.cs                                                         ▾  │
│ Church/Glass.cs :219:29  Save  ⌘ Open in editor  Copy ±20  ⌕ Find  ⤢  ✕ 2 ⚠ 0 Problems   C# ✓          │
│ 216   S.MatOut = Materials.New("church.glass_out").WithPhysical(0, 0.18f).WithColor(Kit.Linear(0x6a6a6a)); │
│●218   float glow = S.MatOut.EnvIntensity * undefinedScale;                                              │
│                                          ~~~~~~~~~~~~~~                                                  │
│●219   S.MatOut.Rou▏                                                                                      │
│              ┌ ◆ Roughness      float Material.Roughness ┐                                              │
│              │ ◆ RoughnessMap                            │                                              │
└──────────────┴───────────────────────────────────────────┴──────────────────────────────────────────────┘
```

- **Tabs**: one per file; **●** marks unsaved edits, `(2)` the errors in it. Ctrl+W (or ×) closes a tab; a dirty one asks
  *Save / Don't save / Cancel*. Right-click a tab: save, close others, revert to the file, copy the path, open in your code
  editor. **⤢** moves the editor next to the Viewport when you need room (drag the tab back to dock it anywhere).
- **Editing**: typing, selection with the mouse (drag, double-click a word, triple-click a line, click the line numbers)
  and the keyboard (Shift + arrows, Home/End, Ctrl/Alt+←/→ by word, Page Up/Down), clipboard (with nothing selected, Ctrl+C
  / Ctrl+X take the whole line), **undo / redo** (Ctrl+Z / Ctrl+Y or Ctrl+Shift+Z; typing merges into one step), **Enter**
  keeps the indentation and indents after `{`, a `}` on an empty line goes back one level, **Tab / Shift+Tab** indent and
  outdent the selection, **Ctrl+/** comments or uncomments the selected lines, **Ctrl+D** duplicates and **Ctrl+Shift+K**
  deletes lines, **Alt+↑/↓** moves them. **Ctrl+F** find (match case, whole word, regex; Enter / F3 next, Shift+F3
  previous), **Ctrl+H** replace (one, all), **Ctrl+G** go to line.
- **C# intelligence** (Roslyn, on the project's own compilation: the live host gives the editor its exact files, usings,
  nullable setting, warnings and defines): **completion** after `.`, while typing a name and with Ctrl+Space (↑/↓, Enter or
  Tab accepts, Esc closes); **signature help** after `(` and `,` (the current parameter is highlighted; Ctrl+Shift+Space);
  **hover** a name for its kind, signature, type, documentation and declaration; **go to definition** with F12 or
  Ctrl/Cmd+click (into the engine's sources too); **find references** with Shift+F12 (listed in the Code panel); **live
  errors and warnings** 0.35 s after you stop typing — squiggles, gutter dots, the message on hover, and **Problems**
  (the button in the header) listing every open file's problems and the last build's errors, click to go. Only the open
  file is checked as you type, against the unsaved text of every open file, so it stays fast on large projects (MALLEUS:
  678 files + the engine's 769, indexed in about 1.5 s once per editor session — the index survives hot reloads).
- **TypeScript, JSON, Markdown, CSS, shaders** are highlighted and edited the same way; a TypeScript script's names
  hover and go to their declaration as before.
- **Ctrl+S** writes the file (keeping its encoding, line endings and final newline; Ctrl+Shift+S saves every open file).
  A source of the project hot-reloads the game: the tabs come back after the reload with their caret, scroll, unsaved
  text and undo history, so Ctrl+Z after a save still works.
- **Changed on disk** (git, VS Code, an agent): a clean tab takes the new text at once (one undo step); a tab with unsaved
  edits shows *changed on disk* with **Take the file** / **Keep mine** and is never overwritten silently.
- **Open in editor ↗** still hands the file to VS Code / Cursor (Edit ▸ Preferences or `BDV_EDITOR_OPEN`).

Over HTTP (`/editor/buffer/…`, positions 1-based):

```bash
E=localhost:5330/editor/buffer
curl "$E/open?file=Church/Glass.cs&line=216"            curl "$E/tabs"      curl "$E/text?file=…"
curl "$E/caret?file=…&line=12&col=5&endLine=12&endCol=9"   # select
curl "$E/type?file=…&text=var%20x%20%3D%20red."          # types (auto-indent, completion and signature help as in the UI)
curl "$E/complete?file=…&accept=WithColor"   curl "$E/key?file=…&key=enter|tab|ctrl+z|ctrl+/|ctrl+space|…"
curl "$E/diagnostics?file=…"   curl "$E/problems"   curl "$E/hover?file=…&line=&col="   curl "$E/def?file=…&line=&col="
curl "$E/replace?file=…&find=a&with=b&all=1"   curl "$E/save?file=…"   curl "$E/saveall"   curl "$E/close?file=…&force=1"
```

## Saving inspector edits

Every value the Inspector edits in a code-first game — a transform, a material, a light, a component's or a script's field —
can be kept with **Ctrl+S**, including edits made while the game runs. **Saved Edits** (next to the Inspector) lists what
is waiting and where each one goes; the Ctrl+S dialog shows the same list with the diffs. Tick **Always apply without
asking** to save straight away from then on (Edit ▸ Preferences keeps it).

### Into the code

The editor knows the call stack that made each node, material and component. From it, it traces the edited value to the
literal that sets it, in this order:

1. the expression that made the object, on its creation line: a constructor argument named like the member
   (`new SimObject(id, "lamp")` → Name), an object initializer (`new LightComponent { Intensity = 4f }`), or a fluent call on
   it (`Materials.New("glass").WithPhysical(0, 0.18f).WithColor(Kit.Linear(0x6a6a6a))` → Roughness, Color);
2. a later statement on the variable, field or property the object went into (`box.Transform.Position = new Vector3(0, 1, 0)`,
   `S.MatOut.EnvIntensity = 1.4f`);
3. through what that expression reads: a local with one assignment, a constant or a static field
   (`const float LampI = 4f`; the dialog says how many places read it), a parameter — then the argument at the caller's line
   (`Mats.Std("church.x", 0x8a7a6a)`; an argument left at its default is added: `…, color: 0x8a4a3a)`), up the recorded stack;
4. a script's field with no assignment: the declaration's initializer (`[Export] public float Speed = 6f;` — every instance
   starts with it, so this one defaults to an override);
5. a **static** member edited in **Objects** (a game's tunables, `public static float Near = 30;`): its declaration's
   initializer — one value, so it goes into the code by default.

A write inside an `if`, a loop or a lambda that doesn't also hold the object's creation is ambiguous (which value the game
uses depends on the run): no trace. The literal must give the game's value before your edit — a float to 1e-4, a colour
within 2/255 — otherwise something between it and the member changes it (`* 0.5f`, a tint) and it is not traced either.
When it traces, Ctrl+S rewrites just that literal with Roslyn, in the notation it had: `3.2f` → `5.5f`, `0x6a6a6a` → `0x8a4a3a`
(the colour space of `Kit.Linear(hex)`, `new Color(r, g, b)` bytes or floats, `new Vector3(…)` linear floats, `"#RRGGBB"`),
the components of a `new Vector3(…)` you changed, `Vector3.One` → `new Vector3(…)`, an enum member, a string, a bool. A colour
is followed through a conversion call with one colour argument (`Hex.LinearColor(hex, opacity)` → the caller's `0xd070ff`);
an alpha that isn't part of the literal stays as the code sets it (the dialog says so).
Formatting and comments stay. Then the game hot-reloads, and the editor **checks** that the rebuilt game gives the edited
value (the Console says *Checked after the reload …*; if something else sets it too, it says so and you can save an override
instead). The diff for MALLEUS's church glass:

```
--- Church/Glass.cs:216
- S.MatOut = Materials.New("church.glass_out").WithPhysical(0, 0.18f).WithColor(Kit.Linear(0x6a6a6a));
+ S.MatOut = Materials.New("church.glass_out").WithPhysical(0, 0.18f).WithColor(Kit.Linear(0x8a4a3a));
```

**Auto** (the default) writes to code when the value traces and the line made only this object. When one line makes many
(a loop that builds 178 terrain chunks, 12 posts), writing there changes all of them: auto keeps it as an override, and
**code** is still offered per edit (*changes all N made there*). A file open in the code editor is edited there (its unsaved
edits are saved with it).

### As an override

What doesn't trace — one object of many, a value computed at run time, data from generation, a struct a literal can't hold —
is saved in **`<project>/editor/overrides.json`** (a sketch: `<sketch folder>/editor/<sketch>.overrides.json`). Commit it
with the project. It is small, sorted, one value per line:

```json
{
  "version": 1,
  "overrides": [
    {
      "node": "static/terrain/terrain_16_17",
      "site": "Gfx/Terrain.cs:243",
      "values": {
        "Transform.Position": [0,2.5,0]
      }
    }
  ]
}
```

- **Which node.** `node` is the path from the scene root by names. When siblings share a name the segment gets `#k`: the
  node is the *k*-th sibling of that name **made at the same line of code** (the compiler records every `new SimObject(…)`'s
  file and line — `SimObject.CreationFile/CreationLine` — at no cost at run time, identical in the editor and a plain run).
  Unrelated nodes never shift it: another name, or the same name made by another line, anywhere. `site` is checked too (the
  file; the line may move as you edit code above it).
- **Values** are member paths as `/editor/set` takes them (`Transform.Position`, `MeshComponent.Material.ColorLinear`,
  `LightComponent.Intensity`, `Enemy.Speed`): numbers, bools, strings, enums, vectors, quaternions, colours. A static
  member's entry is `"node": "static:Namespace.Type"` with the member names as keys, set once the game has started.
- **When.** The engine (`BdvEngine.AuthoringOverrides`) loads the file before the game starts and queues every node that
  enters the scene tree; at the end of the game tick that built it (and once more a tick later) it sets the saved values. A
  component added later (a terrain chunk swapping its LOD mesh) gets them again. So "saved" holds in the editor, after a
  reload, and in a normal `dotnet run` (it prints `[overrides] <node>: <values>` the first time each one applies;
  `BDV_OVERRIDES=verbose` every time, `BDV_OVERRIDES=0` turns them off for a run). Without the file nothing runs.
- **In the editor** overridden values are **orange** (Transform rows, components, materials) with *Revert to the game's
  value* on right-click; the node's badge says how many and has **Revert all**. **Saved Edits** lists every override — its
  node (click to select), the game's own value, errors, and a ⚠ when the game sets the value again every frame (an override
  can't hold that: write it into the code) — and the **orphans**, whose node no longer exists, with **Remove**. Reverts and
  removals are undoable and written by the next Ctrl+S.
- **Determinism.** Overrides only set members of nodes after the game built them; they never feed back into generated data.
  A game's determinism self-tests are unaffected (MALLEUS's `--selftest determinism`, 1,097,842 checks, passes with
  overrides present). Overrides are visual and authoring edits, not game state.

### Undo, reloads, Play

- A save is one undo step: **Ctrl+Z** puts the files back (the code and `overrides.json`) — also after the hot reload a
  code change causes — and Ctrl+Y saves again.
- Unsaved inspector edits survive a hot reload (they come back on the rebuilt nodes, still unsaved).
- **Standard projects** save scenes as before. While **playing**, Ctrl+S keeps the play edits in the edited scene (the same
  node paths in the scene you play from) and saves it; edits you don't keep are thrown away by Stop as before.
- **Web games** (three.js objects, the Elements view's HTML/CSS) keep their edits live only (**Copy as code**, **Copy CSS**);
  their sources are edited in the code editor.

Over HTTP:

```bash
E=localhost:5330/editor
curl "$E/setstatic?type=TreeLod&member=Near&value=40"   # a static member, as the Objects panel edits it
curl "$E/edits/list"                       # pending edits: node, member, game value → value, where it goes, the trace, the diff
curl "$E/edits/choose?i=0&to=code|override|skip"   curl "$E/edits/save"   # mode=auto|code|override, only=0,2
curl "$E/edits/verify"                     # after a save to code: what the reloaded game gave
curl "$E/overrides/list"   curl "$E/overrides?path=<node>"   curl "$E/overrides/revert?path=<node>&member=Transform.Position"
curl "$E/overrides/remove?node=<saved path>"   curl "$E/overrides/removeorphans"   curl "$E/overrides/reload"
```

## Web games (TypeScript + three.js)

A web game is a Vite project — `index.html`, TypeScript, three.js, a DOM/CSS HUD — that the engine compiles to C# with
tsnet (`docs/TSNET.md`). Imported as an engine project, it opens in the editor like a code-first game: the game runs, you
click anything, see the `.ts` line that built it, tweak it live, and saving a file reloads the page. The TypeScript stays the
source of truth: the editor writes the game's files only when you save one in the code editor, and the same folder keeps
running in Chrome (`npm run dev`).

```bash
tools/bdv import ~/Desktop/Work/bdv-architect/dive-or-die --args "--quick dive"   # → ~/BdvProjects/dive-or-die
tools/bdv editor ~/BdvProjects/dive-or-die                                       # or double-click it in the Project Manager
```

`docs/PROJECTS.md` *Web games* describes the project folder (`project.json` `"kind": "web"`).

### What the panels show

- **Scene** lists every three.js `Scene` the page renders this frame (and the post-processing passes, from the ☰ menu),
  with the camera each is rendered through and where it draws (`screen`, `RT 1600×1000`). Under each, its live `Object3D`
  tree: name (or type), the eye (`visible`, undoable), child counts. Rows are virtualised and expand lazily, so a scene of
  100 000 objects stays fast. Search: a name, `t:Mesh` (type), `site:player.ts` or `site:src/gfx/rig.ts:108` (where it was
  created), `#123` (id). Right-click a row: *Find all built here*, *Show the code that built it*, *Copy path*, *Copy as code*.
- **Viewport**: the page as it renders. A click picks through the page's own render camera (three's raycaster against
  meshes, instanced meshes — the instance is picked —, skinned meshes in their current pose, sprites, points and lines;
  hidden objects and the camera's layers are respected). The first click selects the nearest named group above the hit
  (a character, a building); clicking again goes one level deeper; **Ctrl/Cmd+click** selects the exact mesh. The game has
  the mouse while it plays: **Alt+click** picks anyway, or turn on **Select** in the toolbar, or pause. The selection is
  outlined (a group: everything under it) and labelled; hovering a Scene row draws its box.
- **Gizmos** (W / E / R, local / world with X, snapping with Ctrl) move, rotate and scale the selected `Object3D` — or the
  picked instance of an `InstancedMesh` — seen through the page's camera. One undo step per drag.
- **Inspector** for a three object:
  - its path in the page's scene (click to copy), type, id, children, parent link, *hidden by …*;
  - **Created at `src/gfx/rig.ts:108`** with the call chain (`new Rig ← rig.buildDiverRig ← new Diver ← …`): click shows the
    line in **Source**, **open ↗** opens your code editor, **Find all built here** filters the Scene panel to everything made
    at that line. Materials and geometries have their own *made at* links;
  - **Object3D**: position, rotation (degrees, in the object's Euler order), scale, castShadow / receiveShadow,
    frustumCulled, renderOrder, layers (the mask), userData (read-only JSON);
  - **Geometry**: type, vertices, triangles, attributes, groups, draw range, size;
  - **Material** (one section per material): colour, emissive, roughness, metalness, opacity, transparent, side, blending,
    wireframe, depth flags, alphaTest…, the map slots with thumbnails (hover for a large one, click to inspect the texture),
    and a ShaderMaterial's uniforms (numbers, colours, vectors; textures as thumbnails);
  - **Light** (colour, intensity, distance, decay, angle, penumbra, shadow bias / radius), **Camera** (fov, zoom, near, far;
    ortho bounds), **Instances** (count, the picked instance's position / rotation / scale / colour), **Skin** (bones).
- Edits apply at once and are undoable (**Ctrl+Z**). An edited value has an orange ● (hover: the value the game set).
  **Reset** puts back the game's values of the object and its materials. **Copy as code** gives the TypeScript for your
  edits (`obj.position.set(1, 2, 3);`, `(mesh.material as THREE.MeshStandardMaterial).color.set('#ff8800');`): edits are live
  only, paste them into the game to keep them. A paused game keeps showing its last frame (a page draws only in its own
  frames) and shows edits on its next one (**F10** steps one); the outline and the gizmo follow at once.
- **Ctrl+Shift+C** (Context) copies the object for Claude: its path, the `.ts` lines around where it was created, its values
  and your edits.

### The Elements view (the page's HTML and CSS)

The **Elements** panel (right column, next to Inspector) is DevTools for a web page's DOM. On other projects it shows one
line and does no work.

- **Tree.** The page's `document`: tag, `#id`, `.classes`, a text preview. Click a row to select it, the arrow or a
  double-click to expand (Alt: the whole subtree), arrow keys to move. Hovering a row draws its box model over the game:
  content (blue), padding (green), border (yellow), margin (orange), with `tag#id.class  W × H`. Dimmed rows are not
  rendered (`display: none`); an orange dot marks an edited element.
- **Search** (Ctrl+F): a CSS selector (`#hud .bar`, `[data-id]`) or text in tags, ids, classes, attributes and texts.
  Enter goes to the next match, Shift+Enter to the previous one.
- **Pick** (⌖): hover the viewport to see boxes, click to select. HUD elements with `pointer-events: none` are found too.
  Ctrl+click picks the element below; Shift+click keeps picking; Esc stops.
- **Styles**: the inline style (`element.style`). Edit a value and press Enter, untick a property to switch it off, ✕ to
  remove it, type `name: value;` to add some. Below: the CSS rules that match, overridden declarations struck out.
- **Computed**: the box model with its numbers, then the computed style. With *Show all* off it lists what some rule sets;
  hover a property to see which rules set it.
- **Attributes**: edit, add (`name="value"`) and remove attributes, `class` and `id` included. A text-only element also gets
  a text field.

Edits are live only and never touch the game's files. Each one is an undo step (Ctrl+Z). **Reset** puts back the page's
values of what you changed. **Copy CSS** gives `selector { prop: value; }` and **Copy TS**
`document.querySelector<HTMLElement>('…')!.style.color = 'red';`: paste them into the game to keep a change. The
selection and expanded rows come back after a hot reload; if the game rebuilds an element, the view follows its selector.

```bash
E=localhost:5330/editor/elements
curl "$E/select?selector=.hud-depth"   curl "$E/select?x=555&y=14"   curl "$E/inspect?props=color&rules=1"
curl "$E/style?name=color&value=red"   curl "$E/attr?name=class&value=a%20b"   curl "$E/text?value=Hi"
curl "$E/copy?as=ts"   curl "$E/reset"   curl "$E/highlight?selector=.hud-tank"   curl "$E/pick?on=1"
curl "$E/tree?depth=4"   curl "$E/search?q=.hud"   curl "$E/hits?x=100&y=600"     # undo: /editor/undo
```

### Hot reload

Saving a `.ts`, `.css`, `.html`, `.json` or shader file of the game recompiles it (tsnet reuses its TypeScript program;
Roslyn re-parses only the C# files that changed) and reloads the page — a full page reload, as Vite does without HMR. The
editor keeps its panels, layout, the selection (by path) and the Scene panel's expanded rows. Compile errors show in the
Console and the top bar while the last good build keeps running; TypeScript type errors don't stop the build (Vite never
type-checks) and are listed once as warnings, as are graceful engine gaps (*The Console*). `/status` has `reloads`: the
time from the save to the new page's first frame, split into tsnet, Roslyn and load. A big game takes a while: see
`docs/TSNET.md` §13.

### Over HTTP

`/editor/three/*` drives the bridge (x, y are viewport pixels — the page's CSS pixels):

```bash
E=localhost:5330/editor
curl "$E/three/scenes"                                   # scenes, cameras, targets, canvas rectangles
curl "$E/three/tree?depth=2&filter=diver"                # objects: path, type, children, visible, site
curl "$E/three/pick?x=480&y=300"                         # what is under a point (no selection change)
curl "$E/three/select?x=480&y=300&exact=1"               # or ?path=Scene%231/Group%234/diver, ?clear=1
curl "$E/three/inspect"                                  # transform, flags, userData, site + chain, geometry, materials, light, camera…
curl "$E/three/set?member=position.y&value=1.5"          # members: position, rotation (deg), scale, visible, layers, material.color,
curl "$E/three/set?member=material.uniforms.uTime&value=2"   # material[1].roughness, intensity, shadow.bias, fov, instance[3].position…
curl "$E/undo"; curl "$E/three/reset"; curl "$E/three/code"   # undo / back to the game's values / the TypeScript of the edits
curl "$E/three/gizmo?mode=translate&handle=x&dx=80&dy=0" # a scripted drag through the page's camera (one undo step)
curl "$E/three/built"                                    # every object created at the selection's line
```

## Ask Claude about the selection

Press **Ctrl+Shift+C** (or **Context** in the Inspector) and paste into your chat: the node path, transform, every
component's values, the creation site's call chain with ±20 lines of code, and (after **Find owners**) the game
objects that reference it. Claude can also drive the editor itself over HTTP — every action above has an
endpoint (`curl localhost:5330/editor/help`); see AGENTS.md "Editor".

## The game's view of input

While the editor shows the game, the game sees input only through the viewport, in viewport coordinates.

- Playing with the game camera (the default for a code-first game, and after **▶** in a standard project), the
  game owns input whenever you are in the viewport.
- In edit mode, with the editor camera, or while paused, the editor owns the viewport: clicks pick, drags orbit
  or box-select, the gizmos work.
- A game that captures the mouse (DarkerBelow's first-person look) is released with **F1**.

## When something looks wrong

- **The viewport is black and the Console shows `the game threw during render`.** The editor catches the game's
  exceptions: one in update pauses the game, one in render is reported every frame. Fix the code and save.
- **"Play failed".** The scene's scripts threw while starting; the editor stopped and restored the scene. The
  Console has the stack.
- **A node shows "hidden by …".** Some games hide what their own camera can't see (Netherreign culls characters).
- **The dungeon is black away from the player.** View > Shading > Unlit (F4).
- **A value I changed while playing is gone after Stop.** That is Play/Stop: the run is a copy. Press **Ctrl+S** before
  Stop to keep play edits in the scene. Data resources (`.res.json`) and materials are shared, so their edits stay.
- **Ctrl+S saved my edit as an override, not into the code.** Saved Edits says why (hover the row): one line makes many of
  these objects, the value is computed or set under a condition, or the line's literal isn't the game's value. Choose
  **code** for that edit to write it anyway (when it traces), or change the code in Source.
- **A saved override does nothing.** Saved Edits shows ⚠ when the game sets the value again every frame, and lists orphans
  (the node path no longer exists, e.g. after renaming nodes in code): write such values into the code.
- **A TypeScript game runs but something silently does nothing.** Look at the Console's **Gaps** (or press **F12** in a
  run without the editor): every place the code uses something the engine lacks is listed once with its hit count and
  what happened.
- **The window is slow on a busy machine.** Stats shows where the time goes; `--dpr 1` halves the pixel count.
