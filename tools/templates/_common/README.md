# __NAME__

A game made with BdvEngine's standard project model (Godot-style: scenes, scripts, signals, resources,
autoloads, an input map), in C#.

```bash
__BDV__ run .                       # play, with hot reload: edit a .cs, .scene.json or .res.json and watch it change
__BDV__ shot . shot.png             # render a screenshot
__BDV__ validate .                  # check every scene and resource
dotnet run                          # plain run (from this folder)
```

- `project.json` — settings, autoloads, input map.
- `scenes/` — `main.scene.json` is where the game starts.
- `scripts/` — C# behaviour attached to nodes.
- `resources/` — data, materials, the look preset.

See the engine's `docs/PROJECTS.md` for the whole model.
