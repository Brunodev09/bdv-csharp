# Standard project model — API for the editor

For the editor (`src/BdvEngine/Editor/**`, `tools/Live`, `tools/bdv-editor`). Everything below is public engine
API in namespace `BdvEngine`. It works the same for standard projects (`project.json`) and for code-first games.
Nothing here needs per-game hooks. User-facing docs: AGENTS.md "Making a game", `docs/PROJECTS.md`.

## The tree

| Need | Call |
|---|---|
| The running tree | `world.Scene.Tree` (a `SceneTree`); `SceneTree.Current` when you have no world |
| Current scene root | `tree.CurrentScene` (null in code-first games, which use `world.LoadedSceneRoot` or nothing) |
| Stable node address | `node.GetPath()` → `/root/Grove/Enemies/Slime2`. Segments are names; duplicate sibling names get `name[i]` (code-first trees) |
| Resolve an address | `tree.FindByPath("/root/Grove/Player")`, `node.GetNodeOrNull("../Hud")`, `%Unique` |
| Walk | `node.Children`, `node.Descendants()`, `node.ChildCount`, `node.GetIndex()`, `node.MoveChild(c, i)`, `node.AddChildAt(c, i)` |
| Text dump | `tree.DumpTree(node?)` (name, scripts, instance file, groups, world position) |
| Lifecycle flags | `IsInsideTree`, `IsReady`, `IsQueuedForDeletion`, `IsFreed`, `ProcessMode`, `EffectiveProcessMode`, `CanProcess` |
| Delete | `node.QueueFree()` (end of frame, safe in callbacks) or `node.Free()` (now) |
| Pause | `tree.Paused`; `tree.PausedChanged` |

Code-first nodes are ordinary nodes. They have paths, can carry scripts, and show up in all of the above. They just
have no `Owner`, so a standard save leaves them out (see Saving).

## Edit mode

`tree.ScriptsActive = false` turns script callbacks off: no EnterTree, Ready, Process, PhysicsProcess, input or hud.
Only scripts marked `[Tool]` keep running. Godot's editor works the same way.

- Edit the scene in its saved state, then save. Runtime changes such as enemies that moved or Ready-time tweaks don't leak into the file.
- `tree.ScriptsActive = true` plays from the current state: scripts that never ran get EnterTree, then Ready, in tree order.
- `tree.ReloadCurrentScene()` plays from the file instead.
- Components (animators, particles) still update. Combine with `tree.Paused = true` to freeze them too.

## Scripts and exports (inspector)

| Need | Call |
|---|---|
| Scripts on a node | `node.Scripts` (usually 1), `node.Script`, `node.GetScript<T>()` |
| Attach / detach | `node.AddScript(ClassDB.CreateScript("Player"))`, `node.RemoveScript(s)` |
| Script types for an "attach" menu | `ClassDB.ScriptTypes`. Name stored in files: `ClassDB.NameOf(type)`. By name: `ClassDB.FindType(name, typeof(NodeScript))` |
| Rows | `ClassDB.ExportsOf(script.GetType())` → `ExportInfo[]` in declaration order (base class first) |

`ExportInfo` fields:

- **Identity:** `Name` (C#), `Key` (file key), `Type`.
- **Kind and widget hints:**
  - `Kind`: Bool, Int, Float, Double, String, Enum, Vector2/3/4, Quaternion, Color, Node, Resource, Array.
  - `ElementType` for arrays.
  - `Min`/`Max`/`Step` (a slider when both are set), `Group` (section), `Tooltip`.
  - `EnumNames` and `IsFlags` for enums.
  - `Attribute.Hint`: `"multiline"`, `"file:*.png"`, `"color"`.
- **State:** `Default` (the value on a fresh instance; a save omits values equal to it), `ReadOnly`.
- **Values:**
  - `GetValue(obj)`, `IsDefault(obj)`.
  - `SetValue(obj, v)` coerces loose types: double→float, string→enum, List→array.
  - `GetJson(obj, fromNode)` / `SetJson(obj, json, fromNode)` take the file form: numbers, `"Big"`, `"#FF8800"`, `{x,y,z}`, `"res://…"`, node paths.
  - `Reset(obj)`.
- **Node exports** (`Kind == Node`): the value is a `SimObject` or a script. Pick a node, then `SetValue(script, node)` or `SetJson(script, "../Player", script.Node)`.
- **Resource exports** (`Kind == Resource`): `Resources.Load(path, e.Type)`. Show the current one with `Resources.PathOf(value)`.

After an edit, call `SceneFiles.MarkDirty(node)`.

## Signals and connections

| Need | Call |
|---|---|
| Signals of a node | `Signals.On(node)` → `(owner, SignalInfo)`: script signals first, then built-ins (`TreeEntered`, `TreeExiting`, `TreeExited`, `ReadySignal`, `ChildEnteredTree`, `ChildExitingTree`) |
| Declared on a type | `ClassDB.SignalsOf(type)`: `Name`, `Kind` ("field" = `Signal<T>`, "event" = `[Signal] event`), `ParameterTypes` |
| Current connections | `Signals.ConnectionsFrom(node)` → `(signalName, SignalConnection)`. A connection has `TargetNode`, `MethodName`, `Target`, `Flags` (Deferred/OneShot/Persist), `OwnerScene` (the scene file it is saved in; null = made in code), `Binds` |
| Method picker | `Signals.CompatibleMethods(targetNode, signalInfo)` |
| Connect (saved with a scene) | `SceneFiles.Connect(from, "Collected", to, "Open", sceneRoot, flags)` |
| Disconnect | `Signals.Disconnect(from, signal, to, method)` |
| Emit (an editor "emit" button) | `signalInfo.Emit(owner, args...)` |
| As the file will store them | `SceneFiles.ConnectionRecords(sceneRoot)` |

## Groups

`node.Groups`, `node.PersistentGroups` (the ones saved), `node.AddToGroup(g, persistent: true)` (use `persistent: true`
from the editor), `node.RemoveFromGroup(g)`, `tree.GroupNames`, `tree.GetNodesInGroup(g)`.

## Scene files, instances, overrides

| Need | Call |
|---|---|
| Which file a node is saved in | `SceneFiles.SceneRootOf(node)`, then `.SceneFilePath`. `node.Owner` is the scene root it belongs to |
| Instance roots | `SceneFiles.IsInstanceRoot(n)`, `n.SceneFilePath` (source), `SceneFiles.InstanceRootOf(n)` (innermost instance containing n) |
| Is a node part of a file | `SceneFiles.IsOwnedBy(node, sceneRoot)` |
| Overrides view | `SceneFiles.GetInstanceJson(inst)`: exactly what a save writes for it (changed root keys, `overrides` by relative path, added `children`); `SceneFiles.HasOverrides(inst)` |
| Add an instance | `SceneFiles.AddInstance(parent, "res://scenes/enemy.scene.json")` (rejects cycles) |
| Revert / make local | `SceneFiles.RevertOverrides(inst, keepTransform: true)` / `SceneFiles.Unpack(inst)` |
| Source edited | `SceneFiles.RefreshInstances(packedScene, reload: true)`. Runs automatically when the file changes on disk. Rebuilds every live instance and keeps its overrides, added children, outer connections and node-reference exports pointing into it. `SceneFiles.InstanceReplaced(old, new)` fires per instance, so re-select `new` |
| Open a scene file | `PackedScene.Load(path)`; `tree.ChangeSceneNow(ps)` or `ps.Instantiate(world)` |

`SimObject.SceneInfo` (`SceneFileInfo`) carries `Path`, `IsInstance`, `ExplicitName`, `EnvironmentPath`,
`InlineEnvironment`, `LoadedInstanceJson` and `Dirty`.

## Adding nodes, saving

| Need | Call |
|---|---|
| Add a node that saves | `SceneFiles.AddNode(parent, node)`: sets `Owner` on the node and its subtree (stops at instance internals) and marks the scene dirty. A node added with plain `AddChild` has no owner and is not saved; that's what keeps runtime spawns out of files |
| Duplicate | `SceneSerializer.NodeToJson(n)` / `NodeFromJson(json, world.NextId)`. Instance nodes duplicate as instances. Then `SceneFiles.AddNode(parent, copy)` |
| Dirty tracking | `SceneFiles.MarkDirty(node)`, `IsDirty(root)`, `DirtyScenes(tree)`, `DirtyChanged` signal |
| Save | `SceneFiles.Save(sceneRoot)` (or `(root, newPath)` for "save as") |
| Preview the save text | `SceneFiles.ToJson(sceneRoot)` |

What a save writes:

- Owned nodes only. Instances become `scene` plus overrides; persistent connections are included; materials not
  already in resources are declared inline.
- Compact layout (`JsonFormat`).
- The write is atomic and stamped, so the file watcher doesn't reload it.
- Other live instances of that file refresh.

The legacy classic saves still work: `World.SaveScene` / `HotReloadableScene.Save` write the whole subtree, scripts included.

## Resources

| Need | Call |
|---|---|
| List loaded | `Resources.CachedPaths`, `Resources.GetCached(path)`; types: `ClassDB.ResourceTypes` |
| Edit a data resource | Its `ClassDB.ExportsOf(res.GetType())` rows, then `Resources.Save(res)` (non-default values only) |
| Material | `Resources.LoadMaterial(pathOrName)`, `Resources.SaveMaterial(m, path)`. Materials loaded from files are named by their `res://` path |
| Look | `world.Environment` (edit live; it is plain settings objects). Save with `preset.CaptureFrom(world.Environment); Resources.Save(preset, path)` |
| Hot reload | `Resources.WatchForChanges` (on in standard projects). `Resources.Reloaded` fires with each path. Call `Resources.Stamp(path)` after your own writes |

## Project

`Project.Root`, `Project.Settings`, which holds:

- `MainScene`, `Autoloads`, `Layers`, `Input`, `Environment`
- `Raw` (the whole `project.json`)

Also:

- `tree.Autoloads`.
- `Input.Actions` and `Input.BindingsOf(action)`. Edit with `Input.AddAction(name, bindings...)`; persist by
  rewriting the `"input"` object in `project.json`.
- Validation: `ProjectValidator.Run(world)`, or run the game with `--validate`.

## Plain C# objects (code-first games)

| Need | Call |
|---|---|
| Objects linked to a selected node | `Inspectables.LinkedTo(node)` (the `"entity"` meta first) |
| Rows to draw | `Inspectables.MembersOf(obj.GetType())`: same `ExportInfo` rows (`ReadOnly` set for get-only members) |
| Section title | `Inspectables.TitleOf(obj)` |
| Jump from an object to its node | `Inspectables.FindNode(obj)` |

A game opts in with `[Inspectable]` on the class and `node.SetMeta("entity", obj)` where it creates the visual.

## Live host (requests to the tools/Live owner)

- On a reload the program restarts in a fresh load context. Scripts are found again by type name (`ClassDB` searches
  the engine's load context), and scenes and resources by path. Nothing extra is needed.
- **Request:** for project targets that contain a `project.json`, add `*.json` under the project, excluding `bin/` and
  `obj/`, to `Target.WatchFiles()`.
  - Today an edited `.scene.json` doesn't restart the run.
  - The windowed run reloads it in place through `Resources.WatchForChanges`.
  - But `bdv-shot` reuses a run that already stepped N frames, so its PNG can be stale until a `.cs` changes.
- `--dump-tree [N]` prints `tree.DumpTree()` after N frames. `--validate` loads everything and exits 0/1.
