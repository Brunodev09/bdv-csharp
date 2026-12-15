using System;
using System.Numerics;

namespace BdvEngine;

/// <summary>2026-11-17 (BdvEngine.Core split): the renderer's half of <see cref="World"/> — the environment (sun, sky, fog), the
/// fluent mesh / light / billboard helpers, .glb and scene-file loading, picking. They read as members of World as before
/// (<c>World.Add(mesh, mat).At(0, 1, 0)</c>); a world without BdvEngine (a dedicated server) has none of them.</summary>
public static class WorldRendering
{
    extension(World w)
    {
        /// <summary>The scene's sun, sky, fog and exposure.</summary>
        public WorldEnvironment Environment => (WorldEnvironment)(w.EnvironmentSlot ??= new WorldEnvironment());

        /// <summary>Add a primitive/mesh to the world; returns a handle for fluent placement + material.</summary>
        public ObjectHandle Add(MeshSpec spec)
        {
            int id = w.NextId();
            var obj = new SimObject(id, $"obj_{id + 1}");
            w.Scene.AddObject(obj);
            return new ObjectHandle(obj, spec.Mesh);
        }

        /// <summary>Add a mesh with a material object — three.js's <c>scene.add(new Mesh(geometry, material))</c>.
        /// The mesh is shared as-is (reuse one Mesh for many objects and they instance into one draw).</summary>
        public ObjectHandle Add(Mesh mesh, Material material)
        {
            int id = w.NextId();
            var obj = new SimObject(id, $"obj_{id + 1}");
            obj.AddComponent(new MeshComponent(mesh, material));
            w.Scene.AddObject(obj);
            return new ObjectHandle(obj, null);
        }

        /// <summary>Add a mesh to the camera-space overlay layer (first-person weapons and arms):
        /// positions are relative to the camera, which looks down -Z. See <see cref="Scene.Overlay"/>.</summary>
        public ObjectHandle AddOverlay(Mesh mesh, Material material)
        {
            int id = w.NextId();
            var obj = new SimObject(id, $"ovl_{id + 1}");
            obj.AddComponent(new MeshComponent(mesh, material));
            w.Scene.AddOverlay(obj);
            return new ObjectHandle(obj, null);
        }

        /// <summary>Add a pre-built object (already carrying its own components/children).</summary>
        public ObjectHandle Add(SimObject obj)
        {
            w.Scene.AddObject(obj);
            return new ObjectHandle(obj, null);
        }

        /// <summary>Load a <c>.glb</c> model into the world; returns a handle to its root for
        /// fluent placement — <c>World.Load("hero.glb").At(2, 0, 0)</c>.</summary>
        public ObjectHandle Load(string path)
        {
            var root = GlbLoader.Load(path, () => w.NextId());
            root.Source = path;   // so SceneSerializer can write the node back as a model reference
            root.SourceKind = AssetKind.Model;
            w.Scene.AddObject(root);
            return new ObjectHandle(root, null);
        }

        /// <summary>Instance a <c>.prefab.json</c> into this world — compose once, place many:
        /// <code>
        /// for (int i = 0; i &lt; 400; i++)
        ///     World.Instantiate("prefabs/pine.prefab.json").At(x, groundY, z).Scale(0.8f + rng);
        /// </code>
        /// The prefab file is read and its materials registered once; every instance after that is
        /// built from the cached JSON. Because an instance saves back as just its path plus its
        /// transform, editing the prefab file changes all of them. Call <see cref="SimObject.Unpack"/>
        /// on one to sever the link and make it an ordinary node.</summary>
        public ObjectHandle Instantiate(string prefabPath)
        {
            var node = SceneSerializer.Instantiate(prefabPath, w.NextId);
            w.Scene.AddObject(node);
            if (Gfx.Ctx != null)
                node.Load();   // Load is idempotent, so Init-time calls are safe too
            return new ObjectHandle(node, null);
        }

        /// <summary>Write a node out as a reusable <c>.prefab.json</c> — the editor's "Save as prefab".</summary>
        public void SavePrefab(string path, SimObject node) => SceneSerializer.SavePrefab(path, node);

        /// <summary>Load a <c>.scene.json</c> into this world — the authored half of a level as data
        /// (see <see cref="SceneSerializer"/>). The file's nodes land under a single container object
        /// which is returned, so a reload is one child swapped rather than a whole-scene rebuild:
        /// <code>
        /// World.LoadScene("levels/forest.scene.json");   // in Init(), after the GL context exists
        /// </code>
        /// The file's <c>environment</c> and <c>materials</c> blocks are applied to this world.
        /// Call from <see cref="Game.Init"/> or later; the container is loaded immediately so meshes
        /// and textures upload even though the engine's one-shot <c>w.Scene.Load()</c> has passed.</summary>
        public SimObject LoadScene(string path)
        {
            var container = SceneSerializer.Load(w, path, () => w.NextId());
            w.Scene.AddObject(container);
            container.Load();   // Engine calls w.Scene.Load() once, after Init — later subtrees load here.
            // World matrices are normally produced by Update, which means everything derived from a
            // transform — collider bounds above all — reads as identity between here and the first
            // tick. Bake now so the scene this returns is immediately queryable rather than only
            // looking right one frame later.
            container.RebakeMatrices();
            w.LoadedScenePath = path;
            w.LoadedSceneRoot = container;
            return container;
        }

        /// <summary>Replace a previously loaded scene container with a fresh load of the same file —
        /// the hot-reload swap. Returns the new container; the old one is detached.</summary>
        public SimObject ReloadScene(string path, SimObject previous)
        {
            // Load the replacement BEFORE unloading what it replaces: the two scenes share materials,
            // and unloading first would drop the last reference to one the new scene is about to ask
            // for. Unloading at all is what keeps the old level's colliders from staying registered in
            // the PhysicsWorld — detaching a node does not release what its components hold.
            var fresh = SceneSerializer.Load(w, path, () => w.NextId());
            w.Scene.RemoveObject(previous);
            previous.Unload();
            w.Scene.AddObject(fresh);
            fresh.Load();
            fresh.RebakeMatrices();   // same reason as LoadScene
            w.LoadedScenePath = path;
            w.LoadedSceneRoot = fresh;
            return fresh;
        }

        /// <summary>Write this world out as a <c>.scene.json</c>. With no <paramref name="root"/> the
        /// whole world is saved — the "bake" path that turns generated content into an editable file.
        /// Pass the container from <see cref="LoadScene"/> to save just that level back.</summary>
        public void SaveScene(string path, SimObject? root = null) => SceneSerializer.Save(w, path, root);

        /// <summary>Raycast the scene and return the nearest object whose mesh bounds the ray hits
        /// (or null). Build the ray from a mouse pixel via <see cref="Camera.ScreenRay"/>. Pass
        /// <paramref name="ignore"/> to skip an object (e.g. a pick-marker).</summary>
        public SimObject? Pick(Ray ray, SimObject? ignore = null)
        {
            SimObject? best = null;
            float bestT = float.MaxValue;
            PickWalk(w.Scene.Root, ray, ignore, ref best, ref bestT);
            return best;
        }

        /// <summary>[rewind] <see cref="Pick(Ray, SimObject?)"/>, also giving the distance along the ray to where it enters
        /// the object's bounds (0 when nothing is hit).</summary>
        public SimObject? Pick(Ray ray, out float distance, SimObject? ignore = null)
        {
            SimObject? best = null;
            float bestT = float.MaxValue;
            PickWalk(w.Scene.Root, ray, ignore, ref best, ref bestT);
            distance = best == null ? 0f : bestT;
            return best;
        }

        /// <summary>Set the scene's primary sun (light 0). Additional lights are scene nodes — see
        /// <see cref="AddPointLight"/> / <see cref="AddDirectionalLight"/>.</summary>
        public void Add(DirectionalLight light) => w.Environment.Sun = light;

        /// <summary>Add a point light as a scene node; returns a handle so it can be moved/parented.</summary>
        public ObjectHandle AddPointLight(Vector3 position, Color color, float intensity = 1f, float range = 20f)
            => w.AddPointLight(position, color, intensity, range, LightFalloff.Smooth);

        /// <summary>Add a point light with an explicit falloff model — <see cref="LightFalloff.Physical"/>
        /// matches three.js PointLight(color, intensity, distance, decay 2).</summary>
        public ObjectHandle AddPointLight(Vector3 position, Color color, float intensity, float range, LightFalloff falloff, float priority = 0f)
        {
            var obj = new SimObject(w.NextId(), "point_light");
            obj.Transform.Position = position;
            obj.AddComponent(new LightComponent
            {
                Type = LightType.Point,
                Color = new Vector3(color.RFloat, color.GFloat, color.BFloat),
                Intensity = intensity,
                Range = range,
                Falloff = falloff,
                Priority = priority,
            });
            w.Scene.AddObject(obj);
            return new ObjectHandle(obj, null);
        }

        /// <summary>Add a spot light at <paramref name="position"/> shining toward <paramref name="target"/>.
        /// <paramref name="angleDeg"/> is the full cone angle; <paramref name="penumbra"/> the fraction of it
        /// that fades out (three.js SpotLight semantics).</summary>
        public ObjectHandle AddSpotLight(Vector3 position, Vector3 target, Color color, float intensity = 10f, float range = 20f,
                                         float angleDeg = 40f, float penumbra = 0.3f, LightFalloff falloff = LightFalloff.Physical)
        {
            var obj = new SimObject(w.NextId(), "spot_light");
            obj.Transform.Position = position;
            obj.AddComponent(new LightComponent
            {
                Type = LightType.Spot,
                Color = new Vector3(color.RFloat, color.GFloat, color.BFloat),
                Intensity = intensity,
                Range = range,
                Direction = Vector3.Normalize(target - position),
                SpotAngle = angleDeg,
                SpotPenumbra = penumbra,
                Falloff = falloff,
            });
            w.Scene.AddObject(obj);
            return new ObjectHandle(obj, null);
        }

        /// <summary>Add a camera-facing 2D sprite anchored at a 3D world position (Phase 8). Colour
        /// only for now (flat quad); returns a handle so it can be moved/parented. Width/height are in
        /// world units.</summary>
        public ObjectHandle AddBillboard(Vector3 position, Color color, float width, float height)
        {
            var mat = Materials.Unlit(color);   // flat colour via the shared white texture
            var obj = new SimObject(w.NextId(), "billboard");
            obj.Transform.Position = position;
            obj.AddComponent(new BillboardComponent(mat, width, height));
            w.Scene.AddObject(obj);
            return new ObjectHandle(obj, null);
        }

        /// <summary>Add an extra directional light as a scene node (beyond the environment sun).</summary>
        public ObjectHandle AddDirectionalLight(Vector3 direction, Color color, float intensity = 1f)
        {
            var obj = new SimObject(w.NextId(), "dir_light");
            obj.AddComponent(new LightComponent
            {
                Type = LightType.Directional,
                Color = new Vector3(color.RFloat, color.GFloat, color.BFloat),
                Intensity = intensity,
                Direction = direction,
            });
            w.Scene.AddObject(obj);
            return new ObjectHandle(obj, null);
        }
    }

    private static void PickWalk(SimObject o, in Ray ray, SimObject? ignore, ref SimObject? best, ref float bestT)
    {
        if (o != ignore)
        {
            var comps = o.Components;
            for (int i = 0; i < comps.Count; i++)
            {
                // LOD objects pick against level 0: the most detailed level has the largest bounds,
                // so a click can't miss because the object happens to be showing a coarser one.
                Mesh? m = comps[i] switch
                {
                    MeshComponent mc => mc.Mesh,
                    LodComponent { Levels.Count: > 0 } lod => lod.Levels[0].Mesh,
                    _ => null,
                };
                if (m != null && RayHitsMesh(ray, o.WorldMatrix, m, out float t) && t < bestT)
                {
                    bestT = t;
                    best = o;
                }
            }
        }
        var ch = o.Children;
        for (int i = 0; i < ch.Count; i++)
            PickWalk(ch[i], ray, ignore, ref best, ref bestT);
    }

    // Test the ray against the mesh's local AABB transformed into a world-space AABB (loose for
    // rotated meshes, but cheap and good enough for click selection).
    private static bool RayHitsMesh(in Ray ray, in Matrix4x4 world, Mesh mesh, out float t)
    {
        var min = mesh.BoundsMin;
        var max = mesh.BoundsMax;
        var wmin = new Vector3(float.MaxValue);
        var wmax = new Vector3(float.MinValue);
        for (int c = 0; c < 8; c++)
        {
            var corner = new Vector3((c & 1) == 0 ? min.X : max.X,
                                     (c & 2) == 0 ? min.Y : max.Y,
                                     (c & 4) == 0 ? min.Z : max.Z);
            var w = Vector3.Transform(corner, world);
            wmin = Vector3.Min(wmin, w);
            wmax = Vector3.Max(wmax, w);
        }
        return RayAabb(ray, wmin, wmax, out t);
    }

    private static bool RayAabb(in Ray ray, Vector3 min, Vector3 max, out float t)
    {
        t = 0f;
        float tmin = float.NegativeInfinity, tmax = float.PositiveInfinity;
        for (int a = 0; a < 3; a++)
        {
            float o = Axis(ray.Origin, a), d = Axis(ray.Direction, a);
            float mn = Axis(min, a), mx = Axis(max, a);
            if (MathF.Abs(d) < 1e-8f)
            {
                if (o < mn || o > mx)
                    return false;
            }
            else
            {
                float inv = 1f / d;
                float t1 = (mn - o) * inv, t2 = (mx - o) * inv;
                if (t1 > t2)
                    (t1, t2) = (t2, t1);
                tmin = MathF.Max(tmin, t1);
                tmax = MathF.Min(tmax, t2);
                if (tmin > tmax)
                    return false;
            }
        }
        if (tmax < 0f)
            return false;
        t = tmin >= 0f ? tmin : tmax;
        return true;
    }

    private static float Axis(Vector3 v, int a) => a == 0 ? v.X : a == 1 ? v.Y : v.Z;
}

/// <summary>
/// Fluent handle over a freshly-added object. Attaching the mesh is deferred until
/// <see cref="Material"/> is called (a <see cref="MeshComponent"/> needs its material name at
/// construction). Call <see cref="Material"/> to make a primitive render.
/// </summary>
public sealed class ObjectHandle
{
    public SimObject Object
    {
        get;
    }
    private Mesh? _pendingMesh;

    internal ObjectHandle(SimObject obj, Mesh? pendingMesh)
    {
        Object = obj;
        _pendingMesh = pendingMesh;
    }

    public ObjectHandle At(float x, float y, float z)
    {
        Object.Transform.Position = new Vector3(x, y, z);
        return this;
    }

    public ObjectHandle At(Vector3 position)
    {
        Object.Transform.Position = position;
        return this;
    }

    public ObjectHandle Scale(float uniform)
    {
        Object.Transform.Scale = new Vector3(uniform);
        return this;
    }

    public ObjectHandle Scale(float x, float y, float z)
    {
        Object.Transform.Scale = new Vector3(x, y, z);
        return this;
    }

    public ObjectHandle RotateEuler(float x, float y, float z)
    {
        Object.Transform.Rotation = new Vector3(x, y, z);
        return this;
    }

    /// <summary>Attach the pending mesh with a material object (three.js style).</summary>
    public ObjectHandle Material(Material material)
    {
        if (_pendingMesh != null)
        {
            Object.AddComponent(new MeshComponent(_pendingMesh, material));
            _pendingMesh = null;
        }
        return this;
    }

    /// <summary>Rotate to face a world point (three.js Object3D.lookAt); the object's +Z points at it.</summary>
    public ObjectHandle LookAt(Vector3 target)
    {
        var d = target - Object.Transform.Position;
        if (d.LengthSquared() < 1e-10f)
            return this;
        d = Vector3.Normalize(d);
        Object.Transform.Rotation = new Vector3(MathF.Asin(-d.Y), MathF.Atan2(d.X, d.Z), 0f);
        return this;
    }

    /// <summary>Attach the pending mesh with this material. No-op if there is no pending mesh.</summary>
    public ObjectHandle Material(string materialName)
    {
        if (_pendingMesh != null)
        {
            Object.AddComponent(new MeshComponent(_pendingMesh, materialName));
            _pendingMesh = null;
        }
        return this;
    }

    public ObjectHandle Add(IBehavior behavior)
    {
        Object.AddBehavior(behavior);
        return this;
    }

    public ObjectHandle Add(IComponent component)
    {
        Object.AddComponent(component);
        return this;
    }
}
