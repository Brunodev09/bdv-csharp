# SceneTree.AutoLoad — live adds for code-first games

`[wyrdmark-integ-kernel]` (2026-11-27) · gate `tools/check_autoload.cs` · code `BdvEngine.Core/Project/SceneTree.cs`
(`AutoLoad`), `BdvEngine.Core/World/SimObject.Node.cs` (`OnChildAttached`).

## Why

A `SimObject` does its expensive setup in `Load()` (its components' `Load`: a cloth registers with the solver, a collider
joins physics, a mesh binds its material). The engine loads the scene once, after `Game.Init` (`World.Scene.Load()`).
In the **standard project model** (`SceneTree.StandardMode`, Godot semantics) a node added under a loaded node is loaded at
once. **Code-first games** never got that: a node added after start stays unloaded until the game calls `Load()` itself —
WYRDMARK's hero capes and ship sails (cloth) and their materials never registered because the views that add them
after the world started did not know they had to.

## What

```csharp
World.Scene.Tree.AutoLoad = true;   // in Game.Init: this tree loads live adds
```

- `SimObject.AddChild(child)` under a node that `IsLoaded`, in a tree with `AutoLoad` (or any tree under `StandardMode`),
  calls `child.Load()` — the child's components and its whole subtree, once.
- Explicit `Load()` calls stay valid (idempotent); reparenting a loaded node does not load it again; a detached subtree
  (no scene) stays unloaded until it joins a loaded tree; removing a node does not unload it (call `Unload()` when it is
  really going away, as before) — re-adding an unloaded node loads it again.
- Per tree: another scene (a dev view's, an offscreen capture's) keeps the code-first behaviour unless it opts in.
- Default off: every other code-first game (MALLEUS …) is unchanged.

## Who uses it

WYRDMARK (`Wyrdmark/Game/WyrdmarkScene.cs` Init): every view that adds nodes after start — the presenter's characters,
the hero's wear and cape cloth, sailing's cloth sails, building's dyn parts, places' props — is loaded when it is added.
