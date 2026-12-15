# BdvEngine Refactor Blueprint — Phaser-Style Architecture & Opt-In Plugin Split

> **Purpose:** Re-align `BdvEngine` with its founding May 2026 architecture (`SimObject` · `IComponent` · `IBehavior` · `Scene` · `MessageBus` · `Gui` · `Engine`), wrap it in a clean, joyful, **Phaser-style Scene-centric API** for both 2D and 3D games, seal all `Silk.NET` leaks, and move the AI-added web/browser/Three.js and editor stacks into **opt-in plugin projects** — **with zero feature loss and zero breaking changes to existing games.**

---

## 1. Guiding Principles & Non-Negotiables

1. **Preserve the founding object model.**
   `SimObject` (parent-child transform tree) + `IComponent` (visual/spatial/physics/audio capabilities) + `IBehavior` (reusable per-tick logic) + `MessageBus` (decoupled messaging) remain the **single canonical native game architecture**.
2. **Phaser-grade ergonomics for 2D *and* 3D.**
   Every game is built from clean, self-contained `GameScene` classes managed by a `SceneManager`, with `Preload()` / `Create()` / `Update(float dt)` / `FixedUpdate(float dt)` / `Shutdown()`, and built-in scene-scoped helpers (`Add`, `Load`, `Cameras`, `Timers`, `Tweens`, `Events`, `Input`, `Sound`, `Ui`, `Scenes`).
3. **Opt-in plugin projects — zero feature deletion.**
   - **`BdvEngine.Three`** (Three.js parity) and **`BdvEngine.Dom`** (HTML/CSS DOM UI), along with `Web`/`WebView`, `Js`, `Wasm`, `Npm`, `WebAudio`, and `Terminal`, stay **100% intact** with the exact same namespaces and APIs inside an opt-in plugin project: **`BdvEngine.WebCompat`**.
   - The in-game scene editor stays **100% intact** inside an opt-in plugin project: **`BdvEngine.Editor`**.
   - Core `BdvEngine.csproj` shrinks by **~53%** (`411K LOC → ~193K LOC`) and drops `Microsoft.Web.WebView2` (eliminating the `MSB3277 WindowsBase` build warnings across the entire workspace).
4. **Zero `Silk.NET.*` outside the engine.**
   Game code must never import `Silk.NET.Input`, `Silk.NET.Maths`, or `Silk.NET.OpenGL`. All input, math, windowing, and GPU types are engine-owned (`BdvEngine.Key`, `BdvEngine.MouseButton`, `BdvEngine.WindowSize`, `System.Numerics.Vector2/Vector3`).
5. **Clean, readable C# everywhere (`CLAUDE.md`).**
   - One statement per line, one field per declaration, lines ≤ 120 chars.
   - Zero cryptic 1–2 letter identifiers (`cs`, `cv`, `pb`, `_k`, etc.).
   - Soft file cap ~600 lines (split large classes into cohesive `partial` files).
   - High-value "why" comments on public APIs and invariants; zero redundant noise.
6. **Zero-downtime backward compatibility.**
   Existing `Engine` + `Game` + `World` + `Scene` entry points keep working untouched while all new games and incrementally ported games adopt `BdvGame` + `GameScene`.

---

## 2. Target Developer Experience (What Writing a Game Looks Like)

### 3D Example — `ValleyRoadScene`

```csharp
using BdvEngine;

public sealed class ValleyRoadScene : GameScene
{
    private SimObject _coach = null!;

    public override void Preload()
    {
        Load.Model("coach", "models/stagecoach.glb");
        Load.Audio("smash", "audio/wood_smash.wav");
    }

    public override void Create()
    {
        Cameras.Main.LookAt(pos: (2, 4, 8), target: (0, 2, -12));

        // Returns your real SimObject — parent/child hierarchy, Components & Behaviors intact!
        _coach = Add.Model("coach")
            .At(0, 0, 0)
            .WithBehavior(new StagecoachDriveBehavior(speed: 12f));

        Add.Light(LightKind.Point, color: Color.Amber, intensity: 4f)
            .AttachTo(_coach)
            .At(0, 2.5f, -1.8f);

        // Per-scene timers, tweens, and auto-cleaned events (no manual bookkeeping!)
        Timers.Every(1.5f, SpawnRoadEmber);
        Events.On<DebrisHit>("debris:hit", hit =>
        {
            Sound.Play("smash");
            Cameras.Main.Shake(duration: 0.25f, intensity: 0.3f);
            Tweens.PunchScale(_coach, scale: 1.08f, duration: 0.15f);
        });

        // Layer a parallel HUD scene cleanly on top
        Scenes.Launch<RoadHudScene>();
    }

    public override void Update(float dt)
    {
        if (Input.WasPressed(Key.M))
            Scenes.Launch<RegionMapScene>();

        if (Input.WasPressed(Key.Space))
            Scenes.Start<CombatScene>(data: new CombatEncounter("valley_brigands"));
    }

    private void SpawnRoadEmber()
    {
        // ...
    }
}
```

### 2D Example — Exact Same API

```csharp
public sealed class DungeonFloorScene : GameScene
{
    private SimObject _hero = null!;

    public override void Preload()
    {
        Load.Image("hero", "sprites/hero.png");
        Load.Audio("step", "audio/step.wav");
    }

    public override void Create()
    {
        Cameras.Main.Use2D(zoom: 2f);

        _hero = Add.Sprite("hero", layer: SpriteLayer.Object)
            .At(400, 300)
            .WithBehavior(new TopDownMoveBehavior(speed: 220f));

        Cameras.Main.Follow(_hero, lerp: 8f);
        Scenes.Launch<HudScene>();
    }
}
```

### Entry Point — `Program.cs` (Zero `Silk.NET`, Zero GPU Boilerplate)

```csharp
using BdvEngine;

BdvGame.Run(new GameConfig
{
    Title = "Ashen Coach",
    Width = 1600,
    Height = 900,
    StartScene = typeof(ValleyRoadScene),
});
```

### Optional Plugin Usage (`BdvEngine.WebCompat` inside a `GameScene`)

Games that reference `BdvEngine.WebCompat` keep full DOM/HTML/CSS and Three.js parity via clean scene extension helpers:

```csharp
public sealed class RoadHudScene : GameScene
{
    public override void Create()
    {
        // Extension method provided by BdvEngine.WebCompat
        var dom = this.UseDom();
        dom.MountHtml("<div class='hud-bar'>THE FLAME 88 / 100</div>");
    }
}
```

---

## 3. Target Layered Solution Architecture (Option 1)

```
src/
├── BdvEngine.Core/           (~44K LOC)  Headless simulation core (dedicated servers link ONLY this)
│   ├── World/                            SimObject, Scene, Transform, Streaming
│   ├── Components/                       IComponent, IComponentData, ComponentManager
│   ├── Behaviors/                        IBehavior, IBehaviorData, BehaviorManager
│   ├── Core/                             World, Camera, Time, Jobs, EngineHooks
│   ├── Physics3D/                        3D collision, queries, character controller
│   ├── Navigation/                       NavMesh, Tiled Nav, ORCA crowd avoidance
│   ├── Net/ & Server/                    Transport, Replication, Zones, Records
│   ├── AI/, Cloth/, Ocean/, Terrain/, Wind/, Utils/
│
├── BdvEngine/                (~193K LOC) Lean, readable native 2D/3D game engine
│   ├── Framework/            [NEW]       Phaser-style layer on top of SimObject/Component/Behavior:
│   │   ├── BdvGame.cs                    One-call bootstrap + GameConfig + Scene registry
│   │   ├── GameScene.cs                  Base scene (Preload/Create/Update/FixedUpdate/Shutdown)
│   │   ├── SceneManager.cs               Start, Switch, Launch, Stop, Pause, Resume, Sleep/Wake
│   │   ├── ObjectFactory.cs              Add.* returning real SimObjects (Mesh/Model/Sprite/Light/Container/Particles)
│   │   ├── SimObjectExtensions.cs        Fluent .At/.Rotate/.Scale/.AttachTo/.WithComponent/.WithBehavior/.Destroy
│   │   ├── AssetLoader.cs                Load.Image / Load.Model / Load.Audio / Load.Font / Load.Json
│   │   ├── CameraController.cs           Cameras.Main: LookAt, Use2D, Follow, Shake, Fade, Flash
│   │   ├── SceneEvents.cs                Typed per-scene EventEmitter + global MessageBus bridge (auto-cleanup)
│   │   ├── SceneTimers.cs                Timers.After / Timers.Every / Timers.CancelAll (pause-aware)
│   │   ├── SceneTweens.cs                Tweens.To / PunchScale / MoveTo / FadeTo (wraps Gui/Tween.cs)
│   │   ├── SceneInput.cs                 Input.* using BdvEngine.Key & BdvEngine.MouseButton (zero Silk.NET)
│   │   ├── SceneSound.cs                 Sound.* wrapping AudioManager (per-scene handle tracking)
│   │   └── SceneUi.cs                    Ui.* ergonomic builder wrapping BdvEngine.Gui.Root
│   ├── Core/                             Engine, Engine.WebGpu, MeshRenderer, Sketch, Materials, CoreHooks
│   ├── Graphics/ & Gl/ & 3d/ & Geometry/ WebGPU/GL RHI, PostFx, Pipeline, Procedural, SpriteBatcher, TileMap
│   ├── Components/ & Behaviors/          BaseComponent, BaseBehavior (zero-boilerplate constructors!)
│   ├── Input/                            InputManager, Key, MouseButton [NEW]
│   ├── Audio/                            OpenAL Soft + HRTF + Synth + Spatial
│   ├── Gui/ & Text/                      Native retained UI + TTF font baking
│   ├── Com/                              Message, MessageBus
│   ├── Animation/, Assets/, Physics/, Prefabs/, Save/, Terrain/, Ocean/, Cloth/, Dev/
│
├── BdvEngine.WebCompat/      (~166K LOC) [NEW OPT-IN PLUGIN] Full Three.js & Web/DOM Parity
│   ├── Dom/                              HTML/CSS layout, painting, events, forms, SVG, Canvas
│   ├── Three/                            Three.js API parity (ThreeApp, Object3D, WebGLRenderer, Shaders)
│   ├── Web/                              WebApp, WebPage, WebView (Microsoft.Web.WebView2 moves HERE)
│   ├── WebAudio/                         W3C Web Audio API graph + AudioWorklet + JsWorker
│   ├── Js/, Wasm/, Npm/, Terminal/       JS interop, WASM runtime, TerminalEmulator
│   └── WebCompatPlugin.cs                [ModuleInitializer] wiring CoreHooks + GameScene.UseDom()/UseThree()
│
├── BdvEngine.Editor/         (~52K LOC)  [NEW OPT-IN PLUGIN] In-Game Scene Editor & Dev Inspectors
│   ├── Editor/                           Scene hierarchy, gizmos, inspector, data tables, live-save
│   └── EditorPlugin.cs                   [ModuleInitializer] wiring CoreHooks (F1 toggle, CreationSites)
│
└── BdvEngine.Steam/                      Existing Steamworks plugin
```

### Exact Existing Games Requiring Plugin References

Based on static analysis of all 28 projects in `src/Examples/`:

| Plugin Project | Existing Games That Add `<ProjectReference>` |
|---|---|
| **`BdvEngine.WebCompat`** | `AshenCoach`, `Delvehold`, `Mothlight` (only 3 projects!) |
| **`BdvEngine.Editor`** | `DarkerBelow`, `Delvehold`, `Malleus`, `Netherreign`, `NovaRoma`, `Wyrdmark` (optional dev-mode ref) |
| **Core `BdvEngine` only** | `ColonySim`, `CollisionGame`, `HexStrategyGame`, `My3DGame`, `MyGame`, `SpritesheetEditor`, `Starter`, `StressGame`, `TerrainGame`, `TsGame`, `UnifiedDemo`, `Valheim`, `WorldSim` |

---

## 4. Detailed Specification of the Phaser-Style `Framework/` Layer

### 4.1 `GameScene` Lifecycle & Ownership

```csharp
public abstract class GameScene
{
    public string Key { get; internal set; } = "";
    public SceneState State { get; internal set; } // Idle, Preloading, Active, Paused, Sleeping, Stopped

    // Direct access to your founding primitives (escape hatch always available!)
    public World World { get; internal set; } = null!;
    public Scene SceneGraph => World.Scene;
    public SimObject Root => World.Scene.Root;

    // Phaser-style scene-scoped systems (all auto-cleaned on Shutdown!)
    public SceneManager Scenes { get; internal set; } = null!;
    public ObjectFactory Add { get; internal set; } = null!;
    public AssetLoader Load { get; internal set; } = null!;
    public CameraController Cameras { get; internal set; } = null!;
    public SceneEvents Events { get; internal set; } = null!;
    public SceneTimers Timers { get; internal set; } = null!;
    public SceneTweens Tweens { get; internal set; } = null!;
    public SceneInput Input { get; internal set; } = null!;
    public SceneSound Sound { get; internal set; } = null!;
    public SceneUi Ui { get; internal set; } = null!;

    // Optional initialization payload passed via Scenes.Start<T>(data) / Scenes.Launch<T>(data)
    public virtual void Init(object? data) { }
    public virtual void Preload() { }
    public virtual void Create() { }
    public virtual void Update(float dt) { }
    public virtual void FixedUpdate(float fixedDt) { }
    public virtual void OnPause() { }
    public virtual void OnResume() { }
    public virtual void Shutdown() { }
}
```

**Automatic Shutdown Hygiene (Zero Leaks by Design):**
When a scene stops (`Scenes.Start<Other>()` or `Scenes.Stop<This>()`), `SceneManager` automatically:
1. Calls `Shutdown()` on the scene.
2. Unsubscribes all `Events` listeners registered by that scene (including global `MessageBus` subscriptions).
3. Cancels all `Timers` and `Tweens` owned by that scene.
4. Stops scene-tagged looping `Sound` handles.
5. Clears `Ui` (`Gui.Root`) and unloads `World.Scene.Root` (`SimObject`s, `IComponent.Unload()`, `IBehavior` cleanup).

### 4.2 `SceneManager` — Multi-Scene Stacking & Transitions

- `Scenes.Register<TScene>(string? key = null)` (also auto-instantiates `new TScene()` if parameterless).
- `Scenes.Start<TScene>(object? data = null)` — shuts down the calling scene (or all active non-persistent scenes) and starts `TScene`.
- `Scenes.Launch<TScene>(object? data = null)` — launches `TScene` **in parallel on top** (e.g., `RoadHudScene`, `PauseMenuScene`, `RegionMapScene`).
- `Scenes.Stop<TScene>()` — cleanly shuts down a running overlay scene.
- `Scenes.Pause<TScene>()` / `Scenes.Resume<TScene>()` — freezes `Update`/`Timers`/`Tweens`/`SimObject` ticks while still rendering (ideal for pause menus or map overlays).
- `Scenes.Switch<TScene>(object? data = null)` — puts the current scene to `Sleeping` (hidden & paused, state preserved) and wakes/starts `TScene` (ideal for instant `RoadScene ↔ CombatScene` transitions!).
- **Deterministic Layer Ordering:** Active scenes render bottom-to-top (e.g., 3D World Scene → 2D Overlay / HUD Scene → Modal Scene), while UI/pointer input dispatches top-to-bottom so modals cleanly swallow clicks before the gameplay scene behind them sees them.

### 4.3 `ObjectFactory` (`Add.*`) + Fluent `SimObject` Chaining

Every `Add.*` method creates a real **`SimObject`**, attaches your real **`IComponent`**(s), adds it to `World.Scene.Root`, and returns `SimObject`:

- `Add.Container(string name = "container")` — empty `SimObject` pivot/group.
- `Add.Mesh(Mesh mesh, Material material, string? name = null)` — `SimObject` + `MeshComponent`.
- `Add.Box(w, h, d, material)` / `Add.Sphere(...)` / `Add.Plane(...)` / `Add.Cylinder(...)` — convenience wrappers around `Geometry.*`.
- `Add.Model(string assetKey, string? name = null)` — instances preloaded `.glb` / `.prefab.json` subtree.
- `Add.Sprite(string assetKey, SpriteLayer layer = SpriteLayer.Object)` — 2D sprite `SimObject` + `SpriteComponent`.
- `Add.AnimatedSprite(string assetKey, ...)` — 2D animated sprite `SimObject` + `AnimatedSpriteComponent`.
- `Add.Light(LightKind kind, Color color, float intensity = 1f, float range = 12f)` — `SimObject` + `LightComponent`.
- `Add.Particles(ParticleConfig config)` — `SimObject` + particle emitter component.

**Fluent `SimObject` Extensions (`SimObjectExtensions.cs`):**
```csharp
obj.At(x, y, z)                    // Sets Transform.Position (Vector3 or 2D (x, y))
   .Rotate(pitch, yaw, roll)       // Sets Transform.Rotation
   .Scale(s) / .Scale(x, y, z)     // Sets Transform.Scale
   .AttachTo(parent)               // parent.AddChild(obj)
   .WithComponent(component)       // obj.AddComponent(component)
   .WithBehavior(behavior)         // obj.AddBehavior(behavior)
   .OnLayer(uint layerMask)        // obj.Layers = layerMask
   .Named("player")                // obj.Name = ...
   .SetVisible(bool visible)       // obj.Visible = visible
   .Destroy();                     // Detaches, unloads components, frees cleanly
```

### 4.4 Zero-Boilerplate `BaseComponent` & `BaseBehavior`

Today, subclassing `BaseComponent` or `BaseBehavior` forces every class to create a dummy `IComponentData` / `IBehaviorData` struct with an empty `SetFromJson` method (seen in 5+ files in `Wyrdmark`).

**Fix (100% backward-compatible):**
- Add clean constructors:
  ```csharp
  protected BaseComponent(string? name = null)
  protected BaseBehavior(string? name = null)
  ```
- Add ergonomic typed helpers right on `BaseComponent` and `BaseBehavior`:
  - `protected SimObject Owner`
  - `protected Transform Transform => Owner.Transform;`
  - `protected T? GetComponent<T>() where T : class, IComponent => Owner.GetComponent<T>();`
  - `protected T? GetBehavior<T>() where T : class, IBehavior => Owner.GetBehavior<T>();`
  - `protected virtual void OnAttach() { }` (called automatically inside `SetOwner`)
  - `protected virtual void OnUpdate(float dt) { }` (float `dt` convenience bridged from `Update(double deltaTime)`)
  - `protected virtual void OnDestroy() { }`
- Keep existing `BaseComponent(IComponentData data)` and `BaseBehavior(IBehaviorData data)` constructors intact so all legacy 2D examples and `SceneSerializer` round-trips stay unbroken.

---

## 5. Step-by-Step Execution Plan

### Phase 1 — Seal `Silk.NET` Leaks & Ergonomic Component/Behavior Base Classes
**Goal:** Restore your founding boundary rule ("No `Silk.NET.*` outside the engine") and make `BaseComponent`/`BaseBehavior` clean to write.

- [ ] Add `src/BdvEngine/Input/MouseButton.cs` (`BdvEngine.MouseButton` enum mirroring Silk's values for identity-cast at the boundary, just like `BdvEngine.Key`).
- [ ] Update `src/BdvEngine/Input/InputManager.cs` to expose `BdvEngine.MouseButton` on `IsMouseDown`, `WasMousePressed`, `WasMouseReleased`, etc. Keep `[Obsolete]` overloads taking `Silk.NET.Input.MouseButton` during migration so zero games break immediately.
- [ ] Add `src/BdvEngine/Core/WindowSize.cs` (`public readonly record struct WindowSize(int Width, int Height)` with implicit conversions from `(int, int)` and `Silk.NET.Maths.Vector2D<int>`), and update `EngineConfig` (`Width`/`Height` or `WindowSize`) while keeping `Size` compatible.
- [ ] Add zero-boilerplate `BaseComponent(string? name = null)` and `BaseBehavior(string? name = null)` constructors + `OnAttach()` / `OnUpdate(float dt)` / `Transform` helpers in `src/BdvEngine/Components/BaseComponent.cs` and `src/BdvEngine/Behaviors/BaseBehavior.cs`.
- [ ] Replace `BdvEngine.Editor.CreationSites.TrackObject(this)` in `BaseComponent.cs:31` with `CoreHooks.TrackObject?.Invoke(this)`.
- [ ] **Gate:** `dotnet build` all solution projects + `Malleus`, `Wyrdmark`, `Netherreign`, `AshenCoach` in `-c Release` with 0 errors.

---

### Phase 2 — Extract `BdvEngine.WebCompat` & `BdvEngine.Editor` Opt-In Plugins
**Goal:** Cut core `BdvEngine.csproj` by **~53%** while keeping **100% Three.js, DOM, WebAudio, and Editor parity** via clean opt-in plugin projects.

#### 2A. Extract `src/BdvEngine.WebCompat/BdvEngine.WebCompat.csproj` (~166K LOC)
- [ ] Add tiny delegate slots to `CoreHooks` (`OnEngineShutdown`, `OnFrameEnd`, `OnResize`, `OnBeforeTweens`) and expose `AudioManager.WebAudioPump` / `WebAudioShutdown` / `WebAudioAL` via `[InternalsVisibleTo("BdvEngine.WebCompat")]` (in `BdvEngine.csproj`).
- [ ] Replace the **2** direct calls to `BdvEngine.WebAudio.JsWorker.TerminateAll()` in `Core/Engine.cs:1236` and `Core/Engine.WebGpu.cs:674` with `CoreHooks.OnEngineShutdown?.Invoke()`.
- [ ] Move folders `Dom/`, `Three/`, `Web/`, `WebAudio/`, `Js/`, `Wasm/`, `Npm/`, `Terminal/` into `src/BdvEngine.WebCompat/` (keeping all existing namespaces identical!).
- [ ] Move `<PackageReference Include="Microsoft.Web.WebView2" />` from `BdvEngine.csproj` → `BdvEngine.WebCompat.csproj`.
- [ ] Create `src/BdvEngine.WebCompat/WebCompatPlugin.cs` with a `[ModuleInitializer]` that registers the `WebAudio`, `Dom`, `Three`, and `Web` hooks into `CoreHooks` & `AudioManager` automatically the moment a game references `BdvEngine.WebCompat`.
- [ ] Add `<ProjectReference Include="..\..\BdvEngine.WebCompat\BdvEngine.WebCompat.csproj" />` to `AshenCoach.csproj`, `Delvehold.csproj`, and `Mothlight.csproj`.
- [ ] **Gate:** Verify `BdvEngine.csproj` compiles with **0 errors and 0 `MSB3277 WindowsBase` warnings**, and `Mothlight`, `Delvehold`, `AshenCoach`, `Malleus`, `Wyrdmark` all build & run cleanly.

#### 2B. Extract `src/BdvEngine.Editor/BdvEngine.Editor.csproj` (~52K LOC)
- [ ] Move `src/BdvEngine/Editor/` into `src/BdvEngine.Editor/` (referencing `BdvEngine`, plus `BdvEngine.WebCompat` for `Editor/Web/*` panels).
- [ ] Wire the 5 inbound editor touchpoints (`Core/Engine.cs`, `Core/CoreHooks.cs`, `Components/BaseComponent.cs`, `Graphics/Material.cs`, `Input/InputManager.cs`) through `CoreHooks` delegates registered by `EditorPlugin.cs` (`[ModuleInitializer]`).
- [ ] Add `<ProjectReference Include="..\..\BdvEngine.Editor\BdvEngine.Editor.csproj" />` to editor-enabled games (`DarkerBelow`, `Delvehold`, `Malleus`, `Netherreign`, `NovaRoma`, `Wyrdmark`).
- [ ] **Gate:** Build all projects in `-c Release` with 0 errors.

---

### Phase 3 — Build the Phaser-Style `BdvEngine.Framework` Layer
**Goal:** Deliver the exact clean, readable `BdvGame` + `GameScene` + `SceneManager` + `Add.*` API on top of `SimObject` / `IComponent` / `IBehavior` / `World` / `Gui` / `AudioManager`.

- [ ] Implement `src/BdvEngine/Framework/` (all files cleanly scoped, ≤ 400 lines each, strict `CLAUDE.md` readability):
  1. `GameConfig.cs` & `BdvGame.cs` — clean entry point wrapping `Engine` + `SceneHostGame : Game` (also supports `--shot`, `--frames`, `--size`, `--fixed-dt`, `--nostats` out of the box!).
  2. `GameScene.cs` — base scene with `Init`, `Preload`, `Create`, `Update`, `FixedUpdate`, `OnPause`, `OnResume`, `Shutdown`.
  3. `SceneManager.cs` — `Start`, `Launch`, `Stop`, `Pause`, `Resume`, `Switch`, layered rendering, top-down UI input priority, and guaranteed resource cleanup on `Shutdown`.
  4. `ObjectFactory.cs` & `SimObjectExtensions.cs` — `Add.Container`, `Add.Mesh`, `Add.Box/Sphere/Plane/Cylinder`, `Add.Model`, `Add.Sprite`, `Add.AnimatedSprite`, `Add.Light`, `Add.Particles`, plus fluent `.At`/`.Rotate`/`.Scale`/`.AttachTo`/`.WithComponent`/`.WithBehavior`/`.Destroy`.
  5. `AssetLoader.cs` — unified `Load.Image`, `Load.Model`, `Load.Audio`, `Load.Font`, `Load.Json` with per-scene cache & key lookup.
  6. `CameraController.cs` — `Cameras.Main` (`LookAt`, `Use2D`, `Follow`, `Shake`, `ZoomTo`, `FadeIn`/`FadeOut`).
  7. `SceneEvents.cs` — strongly-typed `On<T>`, `Once<T>`, `Off<T>`, `Emit<T>` + global `MessageBus` bridge with automatic unsubscribe on scene shutdown.
  8. `SceneTimers.cs` & `SceneTweens.cs` — pause-aware `After`/`Every` timers and `To`/`MoveTo`/`PunchScale`/`FadeTo` tweens backed by `Gui/Tween.cs`.
  9. `SceneInput.cs` & `SceneSound.cs` & `SceneUi.cs` — zero-`Silk.NET` input wrapper, scene-tracked audio wrapper, and `Gui.Root` wrapper.
- [ ] Add `GameSceneWebExtensions.cs` inside `BdvEngine.WebCompat` (`scene.UseDom()`, `scene.UseThree()`) so DOM HUDs and Three.js scenes compose cleanly inside `GameScene` when opted in.
- [ ] Add `--selftest framework` covering `SceneManager` lifecycle (`Start`/`Launch`/`Pause`/`Resume`/`Switch`/`Shutdown`), automatic event/timer/tween cleanup, `Add.*` hierarchy invariants, and `IBehavior` ticking.

---

### Phase 4 — Prove It Live & Port Existing Games (Tiered Strategy)

#### Tier 1 — Immediate Proof-of-Concept Ports (100% End-to-End)
1. **`AshenCoach`** — Port `AshenCoachGame` onto `BdvGame.Run` + `ValleyRoadScene`, `CombatArenaScene`, and `HudOverlayScene` (using `Scenes.Switch` between Road and Combat, `Add.*`, `Timers`, `Events`, `Cameras.Main.Shake`). Keep `AshenCoach.Sim` 100% pure & untouched. Verify `22/22` selftests + live WebGPU window + `--shot`.
2. **2D Showcase (`MyGame` or `HexStrategyGame`)** — Port onto `GameScene` to prove 2D + 3D share the exact same `GameScene` API cleanly.

#### Tier 2 — Native Medium/Large Games (Top-Down Shell Port, Zero Risk)
Port in order, running each game's `--selftest` + `--shot` after each:
1. **`Netherreign`** — Replace `NetherApp` / `w.Bus` / `Silk.NET.Input.MouseButton` with `BattlemapScene` + `HudScene` + `SceneEvents`.
2. **`ColonySim`** — Split the 25-file `partial class ColonySimApp` cleanly into `ColonyWorldScene` + `ColonyHudScene` + `DebugOverlayScene`.
3. **`NovaRoma` & `DarkerBelow`** — Port outer game shell onto `GameScene` + `SceneManager`, remove all `Silk.NET` imports.
4. **`Wyrdmark` & `Malleus`** — Port `App.cs` + `MalleusGame` / `WyrdmarkGame` onto `BootScene` / `TitleScene` / `WorldScene` / `ViewerScene` / `HudScene` while keeping `Malleus.Sim` / `Wyrdmark.Sim`, dedicated servers (`*.Server`), and existing view modules intact. Refactor view modules incrementally only as features are edited.

#### Tier 3 — WebCompat Games (`Mothlight` / Monolith & `Delvehold`)
- Keep both linked to **`BdvEngine.WebCompat`**.
- Optionally wrap their top-level entry point in a `GameScene` calling `this.UseDom()` / `this.UseThree()`. **Do NOT rewrite `Mothlight`'s HTML/CSS desktop OS apps (`Driftnet`, `Hive`, `Facade`, `Terminal`, `PhoneApps`) onto `BdvEngine.Gui`** — `BdvEngine.WebCompat` exists specifically so those stay 100% intact with zero regression risk.

---

### Phase 5 — Lock In Docs, Solution & AI Guardrails

- [ ] Rewrite [NOTES.md](file:///Users/brunogiannotti/dev/bdv-csharp/NOTES.md) to document the real 4-project architecture (`Core` → `BdvEngine` → `WebCompat` / `Editor`) and the Phaser-style `GameScene` framework.
- [ ] Update [CLAUDE.md](file:///Users/brunogiannotti/dev/bdv-csharp/CLAUDE.md) with hard **Architectural Guardrails**:
  1. All new games **must** use `BdvGame.Run` + `GameScene` + `Add.*` + `SimObject` / `IComponent` / `IBehavior`.
  2. Never add a new scene graph, UI framework, audio stack, or runtime to core `BdvEngine.csproj`.
  3. Never import `Silk.NET.*` anywhere under `src/Examples/`.
  4. Keep pure game rules in `*.Sim` libraries (referencing at most `BdvEngine.Core`) for large games; drive visuals through `GameScene` + `SimObject`.
  5. Deprecate/retire old APIs cleanly rather than leaving parallel competing registries.
- [ ] Update [BdvEngine.slnx](file:///Users/brunogiannotti/dev/bdv-csharp/BdvEngine.slnx) to register `BdvEngine.Core`, `BdvEngine`, `BdvEngine.WebCompat`, `BdvEngine.Editor`, and active games cleanly.
- [ ] Mark dead/superseded legacy registries (`ComponentManager`, `BehaviorManager`, legacy `AssetManager` direct calls) as `[Obsolete]` with clear pointers to `GameScene` / `ObjectFactory` / `AssetLoader` (without breaking compilation of old 2D examples).

---

## 6. Verification Checklist (Definition of Done)

- [ ] `BdvEngine.Core`, `BdvEngine`, `BdvEngine.WebCompat`, `BdvEngine.Editor` all build in `-c Release` with **0 errors** and **0 `MSB3277 WindowsBase` warnings** in core.
- [ ] `grep -rn "using Silk\.NET" src/Examples/` returns **0 matches** in ported games.
- [ ] `BdvEngine` core LOC drops from **~411K → ~193K** while **100% of Three.js & DOM parity** remains operational via `BdvEngine.WebCompat`.
- [ ] `--selftest framework` passes 100% (lifecycle, auto-cleanup, multi-scene overlays, fluent `SimObject` hierarchy).
- [ ] `AshenCoach` runs live on `BdvGame` + `GameScene` (`ValleyRoadScene` ↔ `CombatArenaScene` + HUD overlay) with `22/22` sim tests passing and 60+ FPS WebGPU rendering.
- [ ] `Malleus`, `Wyrdmark`, `Mothlight` (Monolith), `Delvehold`, `Netherreign`, `NovaRoma`, `DarkerBelow`, `ColonySim`, and original 2D examples all build cleanly with zero regressions.
