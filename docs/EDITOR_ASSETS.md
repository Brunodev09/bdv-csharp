# BdvEditor — assets, dev views, data tables, code

Four panels for continuing a game inside the editor (`tools/bdv-editor <project>`): an **asset browser**, a
**dev-view browser**, a **data-table editor** and **code navigation**. They work on any project, code-first
(Netherreign, NovaRoma, DarkerBelow) or standard (`project.json`, like Starter), with no per-game code. Each one is
in the **View** menu. **Assets** and **Dev Views** are open from the start, as tabs next to Files at the bottom
left; **Data Tables** and **Code** open from View (or from an asset's **Edit**, the Inspector's **Uses**, a
Ctrl+click in Source) as tabs next to Console. Drag them anywhere; which ones are open is remembered per project.
The editor itself is described in `docs/EDITOR.md`.

```bash
tools/bdv-editor src/Examples/Netherreign -- --quick --seed 7
```

## Assets

Every model, texture, material, sound, scene, prefab, resource and data file in the project folder. This includes
an `assets/` folder that is a symlink, and the `res://` folders of a standard project. Netherreign's 3 467 files
scan in about 40 ms.

- **Find things**
  - The search box matches names and paths: `bear`, `models/bst_`.
  - `t:model`, `t:texture`, `t:audio`… filter by kind. The chips do the same; Ctrl+click a chip to combine kinds.
  - The folder tree on the left narrows the view to a folder.
  - **Grid** shows thumbnails (the slider sets their size); **List** shows name, kind, size, folder and date.
    Sort by kind (the default: scenes, prefabs and models first), name, size or date.
- **Keyboard**: arrows move, Enter opens, Space plays a sound, Ctrl+C copies the `res://` path, Ctrl+F searches.
- **Thumbnails**
  - Models are framed by their bounds under a studio light rig, with the game's own materials (the code-first games'
    `ResolveGltfMaterial`). Materials are shown on a sphere, textures are scaled down, and sounds show their
    waveform.
  - A standard project's scenes and prefabs are pictured like models: the scene is instanced with its scripts
    removed (no game code runs). A scene with nothing to draw (a HUD) keeps its plain icon.
  - They are made in the background and cached in `~/.bdv-editor/thumbs/<hash>.png`, keyed by the file's content.
    The second time, a thumbnail comes straight from the cache.
  - Making a model thumbnail takes about 3 ms of a frame on average, split over two frames. The first model of a
    new material type costs one shader compile.
  - Right-click → **Regenerate thumbnail** remakes one.
- **Preview** (the right pane; the eye button toggles it)
  - **Models**: drag to orbit, use the wheel to zoom, and double-click to reset. You also get triangles, meshes,
    skinning, size, the materials with their colours, and the node tree.
  - **Textures**: RGBA, R, G, B or A views, the size, transparency, and the pixel under the cursor.
  - **Sounds**: Play / Stop through the engine's `AudioManager`, with the waveform, duration and format.
  - **JSON, scenes and resources**: a highlighted, line-numbered view. Minified files are pretty-printed.
- **Use an asset**
  - **Drag** a model, scene or prefab into the Viewport to instance it where you drop it. Double-click or Enter
    instances it at the viewport's centre. Either way it is one undo step (Ctrl+Z).
  - **Copy res:// path**, and **Copy C# snippet** written in the project's style:
    - `Assets.Model("bst_bear_v0", Ids.Gen)` for the code-first games;
    - `PackedScene.Load("res://scenes/enemy.scene.json").Instantiate()` and
      `Resources.Load<EnemyStats>("res://resources/brute.res.json")` for standard projects.
  - **Find usages** searches the project's C# and JSON for the file's `res://` path, its relative path, its file
    name and its quoted name. It also finds, marked as weaker, its stem without a variant suffix (`bst_bear_v0` →
    `bst_bear`), for names the game builds at runtime. Click a result to show it in Source.
  - **Context** (or Ctrl+Shift+C while the panel has focus) copies a markdown description for Claude: path, kind,
    size, the snippet, model facts, usages and the thumbnail's path.
  - **Edit** opens a data or resource file in Data Tables.

## Dev views

A *dev view* is a class marked `[DevView("name", "what it shows")]` and run with `--view <name>`. Model galleries,
stress scenes and self-tests are dev views. Netherreign has 48, NovaRoma 96 and DarkerBelow 38. The panel lists them
by module (the source folder they live in), with search and thumbnails.

- **Run** (double-click / Enter) restarts the game in the editor with `--view <name>`. The editor, its layout and
  its camera stay.
- **Presets**: when a view's description lists choices (`--screen menu|newgame|…`, `--mode lm|decor|art`,
  `--anims 1`), selecting the view shows them as chips you can run. Netherreign's 48 views have 55 presets.
  Right-click → **Run with these args** takes any flags.
- **Back to game** restarts with the arguments the editor was opened with.
- **Self-tests** (marked *self-test*) print PASS/FAIL to the Console. Some stay on their last picture, some end
  the run and leave the editor on its idle screen; either way **Back to game** returns.
- **Capture…** runs every view in turn (self-tests excluded) and keeps a frame of each as its thumbnail. The game
  restarts once per view, about 2 s each, and the batch survives the restarts. **Cancel** stops it. Thumbnails are
  cached by the view's arguments and the content of its source file, so editing a view invalidates its thumbnail.
- Right-click also has **Show source**, **Copy shot command** (`tools/bdv-shot … -- --view nature`) and context for
  Claude.

## Data tables

A grid and form editor for a project's JSON data. Examples: Netherreign's `assets/data/*.json` (powers, actors,
traits, world, archetypes, names), the data folders of NovaRoma and DarkerBelow, and a standard project's
`*.res.json` resources.

- **Columns are typed by the C# the game reads the file into.**
  - The editor finds the game class whose JSON names cover the file's keys (`powers.json` → `GameData.PowersFile`)
    and follows it member by member (`POWER_LIST` → `List<PowerDef>` → `levels` → `PowerLevelStats.Mana: float`).
    It honours `[JsonPropertyName]` and camelCase.
  - A resource uses its `Resource` class's `[Export]`s, with their ranges, enums and tooltips.
  - Keys that no class declares, and files no class reads, are typed from the JSON itself, with the range of the
    values found.
  - The tag next to the file name says which case applies. Hover a column header for its type, its C# member, its
    range and its choices.
- **Cells**
  - Numbers drag. Ctrl+click or double-click a number to type it, and declared ranges clamp.
  - Booleans are checkboxes.
  - Strings with a known vocabulary are dropdowns. A vocabulary is an enum, the ids of another table in the same
    folder (`archetype` → `ARCHETYPE_LIST` ids), or the values the column repeats. Right-click a dropdown to type
    any value.
  - Nested objects and lists open one level deeper. The breadcrumb, Backspace or ← go back up.
  - A missing field shows `—`. Right-click it to add the field.
- **Rows**: **+ Row** / **Duplicate** (Ctrl+D) copies a row with a fresh id, and **Delete** (Del) removes it.
  Right-click a row to move it up or down, rename a key, copy the row's JSON or path, or show it in Source. The
  selected row also appears as a form below the table (**Details**).
- **Validation**
  - Errors (red): wrong types, values out of range, unknown enum names.
  - Warnings (yellow): an id that no sibling table defines, duplicate ids.
  - The chip in the toolbar lists every problem, and clicking one jumps to it.
- **Undo**: every edit is one step on the editor's undo stack (Ctrl+Z / History). Undo restores the file and the
  game.
- **Saving**
  - With **auto-save** on (the default), every edit is written at once. Only the characters of the edited value
    change: key order, spacing, comments and trailing commas stay as they were.
  - With auto-save off, edits stay in memory (`● modified`) until **Save**. **Revert** returns to the file on disk.
- **Hot-apply: the running game sees the edit immediately.**
  - Resource: the loaded instance is updated in place.
  - Code-first game data: the value is written into the live object the game loaded it into. For example, a
    power's mana cost lands in the `PowerLevelStats` object that `GameData.PowerList` and `GameData.Powers` share.
  - Added or removed rows: the game's loader runs again (its `*loaded*` flag is reset, then `Load()`; or a static
    `Reload()` if the game has one).
  - The status line says which of these happened.

### Round trip and reference diff ([wyrdmark-editor])

- **round trip** (toolbar chip): the file is read into its C# type with the game's JSON options and written back; a
  difference means a key no C# member keeps or a value its type changes. Click for the list.
- **≠ reference: N**: the file against a reference copy (the game's `IDataTableSource.ReferenceFile`, e.g. WYRDMARK's TS
  export, or a folder set with `/editor/data/reference?dir=`): rows matched by `id`, then field by field. **take** puts the
  reference's value into the file (one undo step, applied to the game). **Refresh reference** asks the game's source to
  export again. A game's `IDataTableSource` also says which C# type reads a file and which live object an edit goes into.
  See `docs/native/editor_world.md`.

## Code

Code navigation runs on Roslyn, the same compiler the editor host builds the game with. It covers the project and
the engine's sources (when the project sits in the engine repository). Indexing runs in the background in about
1 s, and the index follows your saves.

- **Search**
  - Types and members by name. CamelCase initials work (`CM` → `CharacterModels`).
  - Results come from the project first, then the engine.
  - Enter shows a result in Source. Ctrl+Enter or right-click finds its references.
- **References**: every use, grouped by file, with the line and the containing member. Click to show it in Source,
  or double-click to open it in your code editor. Tick **engine too** to search the engine as well. The copy
  button copies the list as markdown.
- **Outline**: the types and members of the file in Source, following its current line.
- **Line**: what each name on Source's current line is: kind, signature, documentation summary and declaration,
  with **References**.
- **In Source itself**: hover a name for the same information as a tooltip, and **Ctrl/Cmd+click** it to go to its
  definition (in the project or the engine).
- **What uses this?** (the **Uses** button in the Inspector): for the selected node, its components' and scripts'
  types, its linked objects and the methods that built it (from its creation site), each with a usage count.
  Click one to list its references.

## Driving it over HTTP

All of the above is available to an agent. The requests run between frames and answer in JSON, like the rest of
`/editor/*` (AGENTS.md, *Editor*).

```bash
E=localhost:5330/editor
curl "$E/assets/list?filter=bear&kind=model&limit=20"        # counts per kind + items (path, rel, res, kind, size)
curl "$E/assets/thumb?path=assets/models/bst_bear_v0.glb"    # renders/caches: thumb png path, hash, cached, σ, coverage (&regen=1: render again)
curl "$E/assets/info?path=…"   "$E/assets/usages?path=…"   "$E/assets/snippet?path=…"   "$E/assets/context?path=…"
curl "$E/assets/instance?path=…&x=400&y=300"                # instance at a viewport pixel (undoable)
curl "$E/devviews"                                          # views, presets, modules, current view, game args
curl "$E/devviews/run?name=nature&preset=forms%3D1&shot=/abs/nature.png"   # restarts; poll status until shot.done
curl "$E/devviews/status";  curl "$E/devviews/back";  curl "$E/devviews/capture?names=nature,vfx"
curl "$E/data/get?file=assets/data/powers.json&path=POWER_LIST[meteor].levels[0].mana"   # value, schema, live, onDisk
curl "$E/data/set?file=…&path=…&value=120"                  # saved + applied; /editor/undo reverts both
curl "$E/data/duplicate?file=…&path=POWER_LIST[meteor]"   "$E/data/delete?…"   "$E/data/validate?file=…"
curl "$E/code/def?symbol=CharacterModels"                   # file:line (&show=1 opens Source)
curl "$E/code/refs?symbol=GameData.Load"   "$E/code/symbols?q=Villager"   "$E/code/outline?file=…"
curl "$E/code/hover?file=…&line=19&word=Load"   "$E/code/uses?path=views/chars/villager%230"
curl "localhost:5330/editor/source?file=…&line=19&col=12"          # Source's hover text for the word at col (&show=1 shows the file)
curl "localhost:5330/editor/source?file=…&line=19&col=12&def=1"    # Source's Ctrl+click: opens the definition
```

Data paths are written `KEY[index].key`. `[meteor]` picks an array item by its `id`, and `["a.b"]` quotes a key.
`value=` takes JSON (`151`, `"text"`, `true`, `{…}`); anything that isn't JSON is taken as text.

## Notes

- The Netherreign, NovaRoma and DarkerBelow `assets/` folders are links to shared originals. Saving a data table
  there changes the original, which is what you want when you develop the game.
- The thumbnail cache lives in `~/.bdv-editor/thumbs` (`BDV_EDITOR_HOME` moves it). Deleting the folder is always
  safe.
- The gate is `dotnet run tools/check_editor_assets.cs`. It is headless and takes about 30 s.
