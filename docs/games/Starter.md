# Starter (Ember Grove) — how to keep developing it

The reference game for the engine's **standard project model**: a small top-down action game (a wizard in a
forest clearing, waves of slimes, coins, a key coin that opens the treasury, four waves). Unlike the three ported
games it is made the Godot way — `project.json`, scenes as `.scene.json`, one `NodeScript` per behaviour, data
resources — so it is **fully editor-native**: you edit its scenes in the editor and save them.

Paths are relative to `src/Examples/Starter/`. The project's own rules are in its `AGENTS.md`; the model is in the
engine's `AGENTS.md` ("Making a game") and `docs/PROJECTS.md`.

## Open it in the editor

```bash
tools/bdv editor src/Examples/Starter        # = tools/bdv-editor src/Examples/Starter
```

It opens `scenes/main.scene.json` (`project.json` `mainScene`) in **edit mode**: scripts are off, so the slimes
don't move and the HUD isn't built; you see the scene exactly as the file says. **▶** (F5) plays a copy with scripts
on; **■** (F8) brings the edited scene back. The whole loop — change an enemy's export, save, revert an override,
edit an input action, add a pickup, play and stop — is in `docs/EDITOR.md` "Standard projects", and
`tools/check_editor.cs` runs it over HTTP on this project.

## What is where

| Path | What | Edit it in the editor |
|---|---|---|
| `project.json` | name, main scene, window, look preset (`:6`), physics layers, the `Game` autoload (`:8`), the input map (`:11`) | **Project** panel |
| `scenes/main.scene.json` | the level: ground, shrine, torches, trees, rocks, treasury, pickups, enemies, player, camera, spawner, HUD; its `"connections"` (`:557`) | open it (it's the main scene) |
| `scenes/enemy.scene.json` | one slime: `Enemy` script with its exports (`:5`), collider, body | instanced four times in main; **Open scene** on an instance |
| `scenes/player.scene.json`, `coin`, `heart`, `bolt`, `gate`, `torch`, `tree`, `rock`, `hud` | the other scenes, each instanced where used | Files → double-click |
| `scripts/*.cs` | one `NodeScript` per behaviour; `[Export]` fields are the tunables, `Signal<T>` fields the events | your code editor (hot reload on save) |
| `scripts/EnemyStats.cs` + `resources/slime.res.json`, `brute.res.json` | a data resource: one small file per enemy kind | click the *Stats* link of an enemy |
| `resources/look.env.json` | the look (sky, sun, fog, shadows, post) | Inspector > World, then Project > **Capture look** |
| `resources/materials/*.material.json` | shared materials | select a mesh → its Material section |

The scripts, briefly:

- `Player.cs` — movement and aiming from the input map (`Input.GetVector("move_left", …)`, `:49`; dash, `:52`),
  `HealthChanged` (`:21`) and `Died` signals.
- `Enemy.cs` — chase, hurt on touch, drop loot; exports `Stats`, *Loot* group, `AggroRange` (`:15`); `Died`
  (`:18`); reads its numbers in `Ready` (`:30`).
- `Spawner.cs` — waves (`Waves = 4`, `:13`); `WaveStarted` (`:21`) and `AllWavesCleared` signals, connected to the
  `Game` autoload in main's `"connections"`.
- `GameManager.cs` — the `Game` autoload (`:10`): score, coins, pause, victory (`OnVictory`, `:129`).
- `Pickup.cs` (`Collected`, `:19`), `Gate.cs` (`Open`, `:25`), `Hud.cs` (`OnHealthChanged`, `:98`), `Bolt.cs`,
  `Torch.cs`, `Autopilot.cs` (`--autoplay`: plays 30 s through the input map and prints `STARTER PASS`).

## How to tweak it

- **One enemy:** click it, change an export (*Aggro Range*). It turns orange — an override of `enemy.scene.json`
  for this instance only. **Ctrl+S** writes one line into its entry in `main.scene.json`.
- **Every slime:** click the *Stats* link → `resources/slime.res.json` opens in the Inspector; change *Speed*;
  **Ctrl+S** saves the resource (only the changed value). The running game picks resource files up live.
- **The enemy itself:** **Open scene** on an instance's badge (or double-click `scenes/enemy.scene.json`), edit,
  save — every instance updates.
- **Controls:** Project > Input map, click a binding and press the new key. Saved and applied at once.
- **Waves:** select `Spawner`, change `Waves` / `BaseCount` / `PerWave`.

## How to add…

### An enemy kind

1. `resources/goblin.res.json`: `{ "type": "EnemyStats", "health": 5, "speed": 3.4 }` (File > New > **EnemyStats
   resource**, or `tools/bdv new-resource . EnemyStats goblin`), then right-click it in Files > **Inspect** and set its values (Ctrl+S saves it).
2. Drag `scenes/enemy.scene.json` from Files into the viewport (it lands where you drop it), set its *Stats* to
   the new file. Or give the spawner a new export and make `Spawner.cs` pick it.

### A pickup or a prop

Duplicate `coin.scene.json` (File > New > Scene, or copy the file), change its mesh/material and the `Pickup` exports,
then drag it into the level. Its `Area3D → Pickup` connection is in the scene (`scenes/coin.scene.json:31`).

### A behaviour

1. Select the node → **Attach Script…** → **New Script…**: `scripts/<Name>.cs` from the template, compiled and
   attached by the editor.
2. Add `[Export]` fields for anything a designer would tune and a `Signal` for anything others react to.
3. Wire signals in **Signals & Groups** → **Connect…** (saved in the scene's `"connections"`).

### A whole level

File > New > Scene, build it (instance scenes, add nodes, attach scripts), save; make it the main scene in
Project > General, or switch to it from a script with `Tree.ChangeSceneToFile("res://scenes/level2.scene.json")`.

## How to test it

```bash
cd src/Examples/Starter
../../../tools/bdv validate .                          # load every scene and resource; exit 0/1
dotnet run -- --autoplay --shot /tmp/s.png --frames 1870 --fixed-dt 0.0166667   # the autopilot plays 30 s → STARTER PASS
../../../tools/bdv shot . /tmp/out.png                 # a screenshot through the live host (fresh after JSON edits too)
dotnet run tools/check_standard.cs                     # (from the repo root) the standard-model gate, incl. Starter
dotnet run tools/check_editor.cs                       # the editor gate: edits, saves, reverts and plays Starter
```

`tools/check_standard.cs` expects `STARTER PASS` (`tools/check_standard.cs:118`): re-run it after balance changes.

## Asking Claude effectively

- Point at the file: "in `scenes/main.scene.json`, the Brute (`:483`) should …". Scene files are the source of truth;
  Claude edits them as text and the editor (or the game) reloads them.
- For behaviour, name the script and the export; ask for new tunables as `[Export]`s, never hard-coded numbers.
- Ctrl+Shift+C on a node gives its path, scene file and line, values and scripts.
- Claude can drive the editor exactly like you (`tools/bdv editor src/Examples/Starter --offscreen`):

```bash
E=localhost:5330/editor
curl "$E/set?path=Grove/Enemies/Slime1&member=Enemy.AggroRange&value=12"; curl "$E/save"
curl "$E/revert?path=Grove/Enemies/Slime1&member=script.aggroRange"
curl "$E/connect?path=Grove/Pickups/Coin1&signal=Collected&to=Grove/Treasury/Gate&method=Open"
curl "$E/project/input?action=dash&bindings=ShiftLeft,E"
curl "$E/instance?scene=res://scenes/coin.scene.json&parent=Grove/Pickups&at=3,0,4"
curl "$E/play"; curl "$E/frames?n=120"; curl "$E/screenshot?what=viewport&out=/tmp/p.png"; curl "$E/stop"
```
