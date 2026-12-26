# Start here

BdvEngine is a C# game engine with a built-in Godot-style editor (BdvEditor). This page gets you from nothing to
editing a game, then points you at the doc for each next step. Run every command from the engine repository's
root folder (the one with `AGENTS.md`). You need macOS and the .NET 10 SDK (`dotnet --version` prints `10.…`).

## The editor in 5 minutes

Start the editor on its own:

```bash
tools/bdv-editor
```

It opens the **Project Manager** (like Godot's): every project in `src/Examples` (and in any folder you add), each
with a picture from its last session. Double-click one to open it, or press **+ New Project** to make one from a
template. Inside a project, **File ▸ Open Project…** (Ctrl+Shift+O) brings the list back, **File ▸ Recent Projects**
switches straight to another one, and **File ▸ Close Project** returns to it. The four games below already know
their game arguments, so double-clicking them is the same as typing these commands:

```bash
tools/bdv editor src/Examples/Starter                               # standard project: edit scenes, Play / Stop
tools/bdv-editor src/Examples/Netherreign -- --quick --seed 7       # code-first: the game runs, you inspect it
tools/bdv-editor src/Examples/NovaRoma -- --quick --seed 1234
tools/bdv-editor src/Examples/DarkerBelow -- --quick crypts --seed 3
```

The first launch compiles the game, which takes 5 to 15 seconds. Everything after `--` goes to the game: here,
`--quick` skips the menus. In the Project Manager the same arguments are in the **Game arguments** box of the
selected project; edit them there and they are kept for next time. The window opens at 1600×1000, or smaller if your screen is smaller.

```
┌ File Edit View Help     ▶ ■ ⇥ ↻ ×1.00   res://scenes/main.scene.json      ✓ build 1  120 fps ┐
├──────────────┬──────────────────────────────────────────────┬────────────────────────────────┤
│ Scene        │ Viewport                                     │ Inspector · Signals & Groups · │
│ (node tree)  │                                              │ Project · History              │
│              │                                              │                                │
├──────────────┴──────────────────┬───────────────────────────┴────────────────────────────────┤
│ Assets · Dev Views · Files      │ Console · Source · Objects · Game · Stats                  │
│                                 │ (Data Tables and Code open here too)                       │
└─────────────────────────────────┴────────────────────────────────────────────────────────────┘
```

Try these five things:

1. **Click something in the Viewport**, such as a villager, a slime or a tree. The Inspector shows its components
   and values. Drag a value and the game changes; **Ctrl+Z** undoes it; **Ctrl+S** keeps it. In a code-first game the
   editor writes it into the line of code that sets it (it shows you the diff first) or, when no single line does
   (one of 178 terrain chunks, a value computed at run time), into `editor/overrides.json`, which the engine applies
   every time the game builds that thing, in the editor and in a normal run. Overridden values are orange.
2. **Find its code.** In a code-first game the Inspector says *Created at `Characters/VillagerView.cs:216`*.
   Click it and the line opens in **Source**, the editor's code editor. Hover a name to see what it is; **Ctrl+click**
   (Cmd on a Mac) or F12 goes to its definition, Shift+F12 lists its references. The **Uses** button in the Inspector
   lists the code that uses the selection.
3. **Browse the content.** **Assets** has every model, texture, sound, scene and data file with thumbnails: drag
   one into the Viewport to place it. **Dev Views** runs the game's model galleries and test scenes.
4. **Drive the game.** The **Game** panel (code-first games) lists the game's villagers, creatures and buildings,
   and has commands such as *Spawn creature* or *Step hours*. In Starter, **▶** (F5) plays the scene and **■**
   (F8) brings it back exactly as it was.
5. **Change the code.** Edit it right there in **Source**: completion, signature help and live error squiggles as you
   type (C#, on the game's own compilation), find/replace, undo. **Ctrl+S** saves the file; the editor recompiles and
   restarts the game in a few seconds, and keeps your selection, camera, layout and open files. Prefer VS Code? **Open in
   editor** hands it the file, and saving there reloads the game the same way.

**Help** in the editor's menu bar opens this page, the editor guide and the open game's guide inside the editor.
`tools/bdv-editor stop` closes the editor from a terminal.

## Open a web game (TypeScript + three.js)

A game written for the browser (a Vite project: `index.html`, TypeScript, three.js, an HTML/CSS HUD) opens in the editor
too. Import it once, then open it like any project:

```bash
tools/bdv import ~/Desktop/Work/bdv-architect/dive-or-die --args "--quick dive"   # makes ~/BdvProjects/dive-or-die
tools/bdv editor ~/BdvProjects/dive-or-die
```

Or press **Import web game…** in the Project Manager. The game's folder is not changed: the project points at it, and it
still runs in Chrome. In the editor, **Scene** lists the page's three.js scenes; click anything in the viewport (Alt+click
while the game has the mouse) to see where it was created in the `.ts` and to tweak it; **Elements** shows the page's
HTML and CSS. Saving a `.ts` file reloads the game (a big game takes about 20 seconds). `docs/EDITOR.md` *Web games* has
the rest.

## Make a new game

```bash
tools/bdv new mygame --template topdown      # templates: topdown, 3d, 2d; --dir <folder> puts it elsewhere
tools/bdv editor mygame                      # open it in the editor
```

`tools/bdv new` creates `mygame/` with a playable sample (a player, coins, rocks, a HUD) in the **standard project
model**, the Godot way of organising a game:

- `project.json`: name, main scene, window, input map, autoloads.
- `scenes/*.scene.json`: the scenes, which you edit in the editor and save with **Ctrl+S**.
- `scripts/*.cs`: one C# `NodeScript` per behaviour. Their `[Export]` fields appear in the Inspector. Scripts can
  also be TypeScript (`scripts/*.ts`, `@Export` fields): see *Scripts in TypeScript* in `docs/PROJECTS.md` and the
  sample `src/Examples/TsGame`.
- `resources/`: shared data and the look of the game.

In the editor, **File > New** creates scripts, scenes and resource types. These commands do the same from a terminal:

```bash
tools/bdv run mygame                         # play it in its own window, with hot reload
tools/bdv validate mygame                    # load every scene and resource, report problems
tools/bdv new-script mygame Spinner          # scripts/Spinner.cs   (--ts: scripts/Spinner.ts, TypeScript)
tools/bdv new-scene mygame level2            # scenes/level2.scene.json
```

New games should use this model. The editor, the `tools/bdv` commands and Claude all understand it with no extra
code.

## Where each doc lives

| Doc | Read it for |
|---|---|
| `docs/START_HERE.md` | this page |
| `docs/EDITOR.md` | the editor: every panel, shortcut, Play / Stop, scene editing, game extensions, the code editor, saving inspector edits (code write-back, overrides) |
| `docs/EDITOR_ASSETS.md` | the Assets, Dev Views, Data Tables and Code panels |
| `docs/SECURITY.md` | what the engine and editor expose to web pages and the network, and how to report a problem |
| `docs/PROJECTS.md` | the standard project model: scenes, scripts (C# or TypeScript), signals, resources, autoloads |
| `docs/TSNET.md` | tsnet, the TypeScript compiler: web games (§10), TypeScript scripts in projects (§11), web projects and their hot reload (§13) |
| `docs/games/Starter.md`, `Netherreign.md`, `NovaRoma.md`, `DarkerBelow.md` | one game each: how to open it, its module map, where to change what |
| `AGENTS.md` | the engine reference that Claude reads, including the editor's HTTP API and the gates (regression tests) |
| `src/Examples/Starter/AGENTS.md`, `mygame/AGENTS.md` | a standard project's own rules (every new game gets one) |

## Working with Claude

- **Copy context.** Select something and press **Ctrl+Shift+C** (or **Context** in the Inspector or in Assets),
  then paste it into your chat. The paste includes the node's path, its values, the code that created it, and
  the objects that reference it. Ask "why does this villager never eat?" with that context and Claude starts at
  the right file.
- **Claude can use the editor too.** Every editor action has an HTTP endpoint. Claude can drive the editor you
  have open, or start its own copy without a window:
  `tools/bdv-editor src/Examples/Netherreign --offscreen -- --quick --seed 7`. Run `curl localhost:5330/editor/help`
  to list the endpoints. The *Editor* section of `AGENTS.md` describes them. A useful request: "open Netherreign
  in the editor, select a villager, screenshot the editor and tell me what the Inspector shows".
- **Point Claude at the game's doc.** "Read `docs/games/NovaRoma.md`, then add a new creature" works better than
  starting cold, because the module map says where everything is.
- **Ask for the standard model.** For a new game or a new feature, ask Claude to keep it editable in the editor:
  scenes in `.scene.json`, behaviour in `NodeScript`s, tunables as `[Export]`s.
- **Ask for the gates.** After a change, ask Claude to run the gates listed in `AGENTS.md` (for example
  `dotnet run tools/check_editor.cs`) and the game's self-tests.

## Troubleshooting

| What you see | What to do |
|---|---|
| `bdv: … no project.json (not a standard project)` | `tools/bdv editor` is for standard projects. Use `tools/bdv-editor <folder> -- <game args>` for Netherreign, NovaRoma and DarkerBelow. For a web game folder, `tools/bdv import <folder>` first. |
| A web game's picture doesn't change while I drag a value | The game is paused: it shows edits on its next frame (**F10** steps one). The outline follows at once. |
| Is an editor already running, and on which port? | `tools/bdv-editor status` lists them. `tools/bdv-editor stop` closes them. A second editor takes the next free port (5331, …). |
| A red ✗ build at the top right | The code doesn't compile. The errors are pinned in the Console, each linking to its line. The last good build keeps running until you fix them. |
| The Viewport is black, or the Console says `the game threw during render` | Fix the error the Console shows and save. For a dark dungeon, press **F4** (Unlit shading). |
| The mouse is stuck in the game (DarkerBelow) | **F1** frees it. |
| Panels are in a mess | **View > Reset Layout**. |
| A value changed during Play is gone after Stop | That is what Play / Stop does: the run is a copy. Press **Ctrl+S** before Stop to keep the play edits in the scene. |
| Ctrl+S saved my tweak as an override, not into the code | **Saved Edits** (next to the Inspector) says why: one line of code makes many of these, or the value is computed. Pick **code** for that edit to write it anyway, or change the code in Source. `editor/overrides.json` is part of your project: commit it. |
| A thumbnail looks wrong | Right-click it in Assets > **Regenerate thumbnail**. Deleting `~/.bdv-editor/thumbs` is always safe. |
| The editor is slow on a busy machine | `--dpr 1` renders at 1× instead of 2× on a retina screen: `tools/bdv editor src/Examples/Starter --dpr 1`. **Stats** shows where the time goes. |
| `tools/bdv new`: `… already exists` | Pick another name, or `--dir` another folder. |
| Which renderer am I on? / I want OpenGL | WebGPU is the default (since wave 4); the engine falls back to OpenGL by itself, with one `[webgpu] unavailable (…)` line, where WebGPU can't start. For OpenGL add `--gl` after `--`: `tools/bdv-editor src/Examples/Starter -- --gl` (or `BDV_BACKEND=gl tools/bdv-editor …`). The editor works the same on both. |

Editor settings live in `~/.bdv-editor`: the layout, preferences, per-project state and thumbnails. The editor
writes into your project only when you save something: a scene, a file in Source, or your inspector edits (into the
code, or `editor/overrides.json`).
