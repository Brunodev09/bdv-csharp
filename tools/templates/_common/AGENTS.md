# __NAME__ — agent notes

This is a **standard BdvEngine project**. Before changing anything, read the engine's `AGENTS.md`, section
**"Making a game (the standard project model)"** (engine at `__ENGINE_DIR__`). Follow it; don't invent a parallel
structure.

## Layout

| Path | What lives there |
|---|---|
| `project.json` | name, main scene, window, look preset, physics layers, **autoloads**, **input map** |
| `scenes/*.scene.json` | node trees: placed, named, tuned content; instances of other scenes with overrides; signal connections |
| `scripts/*.cs` | one `NodeScript` per behaviour (`[Export]` fields = tunables, `Signal<T>` = events); `Resource` classes for data |
| `resources/` | shared data: `*.res.json` (typed data), `materials/*.material.json`, `*.env.json` (look) |
| `assets/` | models, textures, sounds (referenced as `res://assets/...`) |

## Rules

- Content that is placed or tuned goes in **scene/resource files**, behaviour goes in **scripts**. Don't hard-code
  positions or numbers a designer would tune — make them `[Export]`.
- One script per node. Reach other nodes with `GetNode<T>("path")` in `Ready()`, or `[Export] SimObject? Target` set in
  the scene file. Global state lives in an **autoload** (`Tree.Autoload<T>()`).
- "Something happened" = a `Signal<T>` on the script; wire it in the scene's `"connections"` or with `.Connect(...)`.
- Keys and buttons only through the input map: `Input.IsActionPressed("jump")` — add actions to `project.json`.
- Paths in files are `res://...` (project root). Write saves under `user://`.

## Loop

```bash
__BDV__ validate .            # load every scene/resource, report problems (exit 0/1)
__BDV__ shot . out.png        # screenshot (live host; --frames N, --size WxH, -- app args)
__BDV__ run .                 # play (live window with hot reload)
__BDV__ new-script . Name     # scripts/Name.cs from the template;  new-scene / new-resource likewise
```
