## Animation: mixer, layers, IK (three.js AnimationMixer parity)

The `Animator` is a **mixer**: any number of clips play at once, on layers, with weights, fades,
masks and additive blending; pose modifiers (IK, look-at, foot planting, your lambdas) run on the
result. It works the same on a loaded glTF skeleton and on a creature built in code from plain
`SimObject`s. The one-clip API from "Skinned animation" above is unchanged and plays on the base layer.

```csharp
var anim = hero.Object.GetComponent<Animator>()!;          // glb with clips — or new Animator() on any root
anim.Play("Walk");                                          // base layer, as before
var upper = anim.AddLayer("upper", JointMask.Subtree("spine"));       // upper body only
var hits  = anim.AddLayer("hits", blend: LayerBlend.Additive);        // deltas on top of anything

upper.Play("Attack", fade: 0.08f, timing: (windup: 0.30f, active: 0.12f, recovery: 0.40f), fadeOut: 0.15f)
     .Once("windupEnd", a => hitbox.Enabled = true)       // fires at exactly 0.30 s
     .Once("activeEnd", a => hitbox.Enabled = false)      // 0.42 s
     .Then(a => state = State.Idle);                       // 0.82 s
hits.Play("Flinch");                                       // legs keep walking, arms keep swinging
```

**No rig handy?** `Humanoid.Spawn(w, pos, Materials.Standard(color))` builds a 19-joint 1.8 m
skeleton in code (joints `hips spine chest neck head upperarm_l forearm_l hand_l thigh_l shin_l
foot_l toe_l` + `_r`; faces +Z; left = +X; arms hang down at rest), dresses it with primitive parts
and registers `Idle`, `Walk`, `Run`, `Swing` (markers `windupEnd`/`activeEnd`), `Flinch` (for an
additive layer), `Wave`, `WaveLeft`. `Humanoid.UpperBody` / `LowerBody` are ready-made masks.

### Layers and actions

```csharp
anim.Base                                  // layer 0: full body, override, weight 1
var l = anim.AddLayer(name, mask, LayerBlend.Override | Additive, weight);
l.Weight = 0.5f;  l.FadeTo(0f, 0.3f);      // layer weight (x mask x action weight)
l.Play(clip, fade, loop, timing, duration, fadeOut, speed)  // returns the AnimationAction
l.CrossFade("Run", 0.2f);                  // no-op if already playing: safe every frame
l.Stop(fadeOut: 0.2f);
l.AdditiveReference = AdditiveReference.FirstFrame;   // or RestPose

var a = anim.Action("Walk", layer);        // cached per (clip, layer), like three's clipAction
a.Play(); a.Stop(); a.Reset(); a.Paused = true;
a.Weight = 0.7f; a.TimeScale = 1.4f;       // x anim.Speed (global; 0 = hit-stop, fades freeze too)
a.FadeIn(0.2f); a.FadeOut(0.2f); walk.CrossFadeTo(run, 0.3f, syncDurations: true);
run.SyncPhaseWith(walk);                   // same normalized phase: feet stay in step
a.SetLoop(LoopMode.PingPong, repetitions: 4); a.ClampWhenFinished = true;
a.Finished += ...; a.Looped += ...;        // persistent;  a.Then(cb) = this play only
anim.ActionFinished / ActionLooped / MarkerReached += ...   // every action, subscribe once
```

- **Exclusive vs stacking.** `Play` on an *override* layer fades out (or cuts) that layer's other
  actions; on an *additive* layer it stacks. Several actions on one layer mix as a weighted average
  (weights normalise above 1; below 1 the remainder comes from the rest pose — three's rule).
- **Defaults for one-shots.** `loop:` defaults to `Once` when `timing`/`duration` is given, else
  `Repeat`. A `Once` on an override layer **holds its last frame** unless you pass `fadeOut:` (then it
  fades to zero over its last `fadeOut` seconds and hands back to the layer below — the usual choice
  for attacks). Additive one-shots end and drop out by themselves.
- **Masks** are built from names and resolved per rig: `JointMask.Subtree("spine")`,
  `JointMask.Joints("head","neck")`, `JointMask.All().Except("spine")`, `.Set("spine", 0.3f)` for a
  soft edge. Masked-out joints are bit-for-bit what the layers below produced.
- **Additive** clips add their motion relative to their first frame, so a clip that starts and ends
  at its first pose adds nothing at either end. Layer weight 0 is exactly the base.

### Timing gameplay to animation

```csharp
clip.Mark("windupEnd", 0.40f).Mark("activeEnd", 0.55f);       // glb clips: add markers after load
upper.Play("Swing", timing: (0.30f, 0.12f, 0.40f));            // phases pinned to these durations
anim.Play("Swing", timing: (0.3f, 0.12f, 0.4f), layer: "upper");   // same, from the animator
anim.PlayFor("Roll", 0.6f);                                     // whole clip in exactly 0.6 s
a.SetTiming(("plant", 0.2f), ("end", 0.9f));                   // any markers -> any times
a.TimeOfMarker("windupEnd");                                    // when it will land, in action seconds
a.OnTime(0.25f, cb, once: true);                                // timed event in action time
```

Time warp is piecewise-linear: each phase plays at whatever constant rate makes it fit, so markers
land exactly where gameplay says (`Recovery < 0` keeps the authored recovery speed). Events fire on
the frame the playhead crosses them and are dispatched after every action has advanced, before the
mix — a callback that starts a follow-up shows it the same frame. Use `Once(...)` for per-play
callbacks; `On(...)` is persistent and accumulates if registered per play.

### Clips in code

```csharp
var swing = new ClipBuilder("Swing", duration: 1f)             // rest-relative, Euler DEGREES
    .Rot("upperarm_r", 0.00f, x: -12)
    .Rot("upperarm_r", 0.40f, x: -165, z: -22)
    .RotQ("hand_r", 0.40f, someQuaternion)
    .Pos("hips", 0.25f, 0, -0.03f, 0)                           // offset from rest
    .Scale("chest", 0.3f, 1.05f)
    .Mark("windupEnd", 0.40f).Mark("activeEnd", 0.55f)
    .Interp(Interpolation.Cubic)                                // Linear | Step | Cubic
    .Build();
var b = new ClipBuilder("Walk", 1f);  b.Track("thigh_l").Euler(0, x: -22).Euler(0.5f, x: 19).Euler(1, x: -22);

AnimationClip.Procedural("Wag", 1f, (t, p) => p.Rotate("tail1", y: 20 * MathF.Sin(MathF.Tau * t)));
AnimationClip.FromFunction("Lean", anim.Rig, 2f, t => pose.SetToRest().Rotate("spine", x: 10 * t));
swing.Mirror("SwingLeft");            // _l/_r, .L/.R, Left/Right, l_/r_ swapped; local-space mirror
swing.Mirror(anim.Rig, "SwingLeft");  // model-space mirror: any symmetric rig (glTF bone axes)
```

**Rest-relative** keys rotate a joint *from its bind pose in its own frame*, so `x: 40` on an elbow
means "bend 40°" on any skeleton. Euler order is X, then Y, then Z about the parent's axes (the
same as `Transform.Rotation`). Clips bind by joint **name**, so a clip built once — or loaded with
one character — plays on every skeleton with those names (exact, then case-insensitive, then
ignoring an exporter prefix like `mixamorig:`). Missing joints are reported once and skipped.

### Poses, procedural tweaks, IK

```csharp
var pose = anim.CapturePose();  Pose.Blend(a, b, 0.3f, into);  pose.Apply(0.5f, mask);
pose.Rotate("spine", x: 20);  anim.SetLocalRotation("head", q);  anim.Joint("hand_r");
pose.ToClip("Guard");                               // a one-key clip the mixer can fade into

anim.AddModifier((a, dt) => a.RotateJoint("head", y: aimYaw));     // runs AFTER the mix, every frame

var reach = anim.AddTwoBoneIK("upperarm_r", "forearm_r", "hand_r");
reach.Target = cupPos;  reach.PoleLocal = new(-0.6f, 1f, -0.6f);  reach.Weight = 1;   // or TargetObject / PoleObject / Pole
var look = anim.AddLookAt(("neck", 0.35f), ("head", 1f));  look.TargetObject = player; look.MaxAngle = 70;
var feet = anim.AddFootPlanting("hips");
feet.AddLeg("thigh_l", "shin_l", "foot_l");  feet.AddLeg("thigh_r", "shin_r", "foot_r");

// no Animator at all — a creature made of SimObjects:
IK.TwoBone(hip, knee, foot, targetWorld, poleWorld);               // returns remaining distance
IK.LookAt(head, target, localAxis: Vector3.UnitZ, maxAngleDeg: 60);
```

- **Order**: mix → modifiers in the order added. Joints the mixer drives are rewritten every update,
  so tweak them in a modifier, not before. Joints *no* action drives are never written (procedural
  code owns them); a joint that stops being driven (its one-shot ended) goes back to rest once.
  `anim.Stop()` is the exception: it freezes the pose where it is, as it always did.
- IK and look-at read world transforms **fresh from the local transforms**, so they're right
  wherever they run (modifier, game update, standalone). Two-bone IK keeps the end's animated world
  rotation by default (`IKEndRotation.KeepWorld`); `Target` sets it, `Inherit` lets it ride.
- **Pole**: a world point the knee/elbow bends toward; `PoleLocal` is in the character's space and
  turns with it. No pole keeps the animated bend plane.
- **Foot planting** probes **colliders** (`PhysicsWorld.GroundHeight`) under each animated foot, adds
  the ground height there (keeping the clip's own foot lift), drops the hips for the lowest foot and
  tilts feet to the normal. Keep the character root on the **higher** ground. Supply `Ground =
  (from, depth) => (hit, y, normal)` for terrain without colliders.
- `LookAtIK.Forward` is the joint-local axis that should aim (+Z on the Humanoid; check your glTF).

### Sharing a skeleton

```csharp
anim.Attach(sword, "hand_r", new Vector3(0, -0.07f, 0), Rig.Euler(30, 0, 0));   // rigid, follows the joint
var armor = w.Load("assets/armor.glb");                     // exported against the SAME joint names
anim.AttachSkinned(armor.Object);                           // deforms with the character's skeleton
var (mesh, skin) = SkinBuilder.Build(staticMesh, node, joints);   // skin code-made geometry to code joints
```

`AttachSkinned` matches joints by name. If the armor's joint list and inverse binds equal the
body's, it **shares the body's `Skin`** (one palette per frame for both); otherwise it gets a
remapped skin over the body's joints. The armor is re-parented under the character (culling follows
it), its duplicate joints are detached (rigid pieces on them move to the body's joints) and its own
Animator is removed. Unmatched joint names are reported. Export armor in the same bind pose as the
body.

### Measured (tools/check_animation.cs, M4, in-process)

- 50 humanoids × (walk + masked swing + additive flinch + 2-leg foot planting + 2-joint look-at):
  **0.84 ms/frame (17 µs each)**; mixer alone 0.48 ms. **0 bytes allocated per frame** after the
  first play of each action.
- Two-bone IK: end effector **0.001 mm** from 200 random reachable targets, knee within 0.03° of the
  pole plane. Phase timing: markers land on the requested times within the 1 ms test step; the
  warp mapping itself is exact (1e-5 s).

**Gotchas**

- Animated joints switch to quaternions (`UseOrientation = true`); editing `.Rotation` (Euler) on a
  joint afterwards does nothing.
- An action is cached per (clip, layer): re-playing a clip restarts it, it doesn't stack a copy. For
  two overlapping copies of one clip, put the second on another layer.
- glTF has no animation events: add markers with `clip.Mark(...)` after loading (`anim.Get("Attack")`).
- The rest pose is captured the first time the animator runs. Build or load the character at rest.
- Layer masks resolve by name; a typo prints `[anim] mask: no joint ...` once and the rule is ignored.

**Not covered**: blend trees / 2D blend spaces (crossfade + `SyncPhaseWith` cover walk↔run),
root-motion extraction, full-body / FABRIK IK for chains longer than two bones, retargeting
between skeletons with different proportions or bone axes (name binding only), dual-quaternion
skinning, more than 64 joints per skin. (Morph targets: see "Crowd skinning" below.)

### Crowd skinning: pose buffers, sparse morphs, index-view LODs [malleus-people]

For many procedural characters (MALLEUS: 60-bone bodies posed by code, 41 face morphs, three LODs) the node skeleton is
overhead: 60 `SimObject`s per body, a world-matrix walk and a palette recompute per frame. The features below keep the
skeleton as arrays the game evaluates however it likes (worker threads, SIMD) and hand the GPU only what it draws.

```csharp
var skin = new Skin(60);                                  // POSE-BUFFER skin: no joint nodes, palette = identity
// after each animation tick, mesh space: palette[i] = inverseBind[i] × jointInMesh[i]
skin.JointMatrices[i] = m; skin.PoseVersion++;           // the renderer uploads it as is (UpdatePalette is a no-op)
var body = new SkinnedMeshComponent(mesh, mat.Name, skin); // head, body, clothes, attachments can share one skin
skin.WorldPalette(i, meshWorld); skin.SkinVertexMesh(p, js, ws);   // CPU skinning (picking, effects on the skin)

var lod1 = new Mesh(mesh, lod1Indices);                   // INDEX VIEW: own index buffer over mesh's vertices + attributes
body.SetMesh(far ? lod1 : mesh);                          // swap at runtime (no re-registration)
body.CastPointShadows = false;                            // sun shadows only (a first-person body, a shadow-only twin)

var b = new SparseMorphs.Builder(vertexCount, morphCount); b.Add(v, m, dPos, dNormal);   // any thread
var sm = b.Build(); mesh.SetAttribute(SparseMorphs.Attribute, sm.Ranges, 2);            // per vertex (first, count)
hook: Attributes = SparseMorphs.AttributeDecl, Uniforms = SparseMorphs.Uniforms(n),
      VertexHelpers = SparseMorphs.VertexHelpers, Vertex = SparseMorphs.VertexCall      // any lane, shadows too
material.Set(SparseMorphs.TextureUniform, sm.CreateTexture("face"))
        .Set(SparseMorphs.WeightsUniform, weights, SparseMorphs.WeightVec4s(n));     // Vector4[] by reference
weights[m >> 2][m & 3] = influence;                       // per frame, no allocation, no Set
```

- **Pose buffers** draw exactly what a node skin draws in the same pose (gate: 0 px differ). `SkinVertex` on a pose-buffer
  skin returns mesh space (there are no joint nodes); `Raycaster`, editor picking and overlays use `WorldPalette`.
- **Sparse morphs** store only the deltas that exist: per vertex a run of (Δposition, morph) + (Δnormal) entries in one
  RGBA16F data texture (2 texels per entry), read with `texelFetch` in the vertex stage (a 2D texture: WebGPU/naga rejects
  array-texture fetches there). A MALLEUS head (17.4k vertices × 41 morphs, ~230k deltas) is 3.6 MB here vs 22.8 MB as
  three.js's dense morph texture (+ 17 MB of dense morph arrays in the JS heap), and the shader loops over a vertex's own
  entries (~14 on average over the skin, none on eyes and teeth) instead of all 41 morphs. Meshes without the
  attribute read (0, 0): no cost. LODs compacted from the full mesh keep their vertices' runs (`RangesFor`).
- **Index views** (`new Mesh(source, indices)`) cost one index buffer: the vertex buffer and custom attributes stay the
  source's (a view of a view resolves to the source). `UpdateVertexData` on a view throws; edit the source. Dispose a view
  freely; it never deletes the shared vertices.
- **vec4 array uniforms** (`Material.Set(name, Vector4[], count)`, `uniform vec4 name[N]` in a hook) are kept by reference
  and uploaded at draw: per-person palettes and parameters without a Set per frame (GL `glUniform4fv`, WebGPU std140).

Gate: `dotnet run tools/check_skinning.cs` (17 checks on GL; `BDV_GATE_BACKEND=webgpu` for WebGPU): palette maths, sparse
vs dense morph sums (exact), pose-buffer == node skin, GPU morph == CPU-displaced mesh, in-place array uniforms, index
views == source, half view, `SetMesh`, `CastPointShadows`.

Gate: `dotnet run tools/check_animation.cs` (41 checks, ~8 s; `-- --no-sketches` for the
in-process half). Demos: `sketches/anim_layers_demo.cs`, `sketches/ik_demo.cs`.
