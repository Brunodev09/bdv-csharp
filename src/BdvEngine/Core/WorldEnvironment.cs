using System.Numerics;

namespace BdvEngine;

/// <summary>
/// A directional light (the sun). For the slice a world has exactly one; Phase 6 promotes lights
/// to scene nodes and allows many. <see cref="Direction"/> is the direction the light TRAVELS
/// (e.g. pointing down and to one side); the engine flips the sign internally when feeding the
/// shader, so games never hit the old <c>-LightDirection</c> footgun.
/// </summary>
public sealed class DirectionalLight
{
    public Vector3 Direction;
    public Vector3 Color;

    public DirectionalLight(Vector3 direction, Vector3? color = null)
    {
        Direction = Vector3.Normalize(direction);
        Color = color ?? new Vector3(0.95f, 0.93f, 0.86f);
    }
}

/// <summary>Gradient environment reflected by PBR materials (see <see cref="WorldEnvironment.Reflections"/>).</summary>
public sealed class ReflectionSettings
{
    public float Intensity;
    /// <summary>Scale of the environment reflection on non-metals (blended to 1 by metalness). 1 = the
    /// classic additive sheen; lower it to mimic three.js, whose energy-conserving IBL trades a rough
    /// dielectric's env specular against its diffuse.</summary>
    public float Dielectric = 1f;
    public Vector3 Sky = new(0.55f, 0.6f, 0.7f);
    public Vector3 Ground = new(0.12f, 0.1f, 0.09f);
}

/// <summary>
/// Scene-wide lighting + sky, owned by <see cref="World"/> — the Unity-scene / Three.js ambient
/// environment. Kept off the node graph so <see cref="Scene"/> stays pure data.
/// </summary>
public sealed class WorldEnvironment
{
    public Vector3 Sky = new(0.10f, 0.12f, 0.18f);
    public Vector3 Ambient = new(0.28f, 0.28f, 0.34f);

    /// <summary>Hemisphere ambient (three.js HemisphereLight): when set, surfaces facing down get this
    /// colour and surfaces facing up get <see cref="Ambient"/>, blended by normal. Null = flat ambient.</summary>
    public Vector3? AmbientGround;
    /// <summary>Optional direction-dependent ambient on top of <see cref="Ambient"/>/<see cref="AmbientGround"/>:
    /// an "ambient cube" (irradiance from +X, −X, +Y, −Y, +Z, −Z, blended by the squared normal). Use it to
    /// mimic an image-based environment whose fill differs by side — e.g. three.js's RoomEnvironment.
    /// Null (default) = off.</summary>
    public AmbientCube? AmbientCube;

    /// <summary>Cel shading: quantize each light's direct N·L into this many bands (0 = off, smooth
    /// lighting). 3 gives the hand-drawn pixel-art look (lit / mid / shade) while keeping colour maps,
    /// vertex colours, emissive, shadows and specular. Pairs with <see cref="PostFxSettings.PixelArt"/>.</summary>
    public int ToonBands;
    /// <summary>Softness of the toon band edges (0 = hard steps). Default 0.04.</summary>
    public float ToonSoftness = 0.04f;

    /// <summary>Cheap environment reflections for glossy/metal PBR surfaces (no cubemap: the
    /// reflection samples a sky→ground gradient). Off by default; 0.5–1 makes metal read as metal.</summary>
    public ReflectionSettings Reflections { get; } = new();

    /// <summary>[materials] Image-based lighting for the physical models (three.js <c>scene.environment</c>): an
    /// <see cref="EnvironmentProbe"/> (a captured, GGX-prefiltered sky or room) and its intensity / rotation.</summary>
    public ImageBasedLighting Ibl { get; } = new();

    /// <summary>[materials] The "sky" axis of the hemisphere ambient for the physical models (three.js
    /// <c>HemisphereLight.position</c>); +Y by default.</summary>
    public Vector3 HemisphereUp = Vector3.UnitY;
    public DirectionalLight Sun = new(new Vector3(-0.5f, -1f, -0.35f));

    /// <summary>Sun shadow settings. On by default — an unshadowed 3D scene reads as floating
    /// geometry, which is the single biggest thing separating "engine demo" from "game".</summary>
    public ShadowSettings Shadows { get; } = new();

    /// <summary>Skip objects outside the camera (and the sun's) frustum. On by default; turn it off
    /// to confirm a disappearing object is a culling bug rather than a scene bug.</summary>
    public bool Culling = true;

    /// <summary>Collapse repeated (mesh, material) pairs into one instanced draw call. On by
    /// default; turn it off to A/B a rendering difference against the plain path.</summary>
    public bool Instancing = true;

    /// <summary>[batching] Automatic batching for programs that support it (the three.js programs; see AGENTS.md
    /// "three.js API → How it maps"): runs of opaque draws that share a program + material state but not a geometry, and
    /// shadow casters that share a depth program, are merged into one draw each (the geometries are copied once into a
    /// shared buffer, per-object / per-instance matrices come from a buffer texture), in the same order and with the same
    /// per-object matrices as the one-by-one draws — the picture is pixel-identical. Off by default for engine scenes; a
    /// three.js <c>WebGLRenderer</c> turns it on (<c>renderer.autoBatch</c>). <c>BDV_AUTOBATCH=0</c> disables it everywhere.</summary>
    public bool AutoBatch;

    /// <summary>[malleus-perf2] Automatic static merging by material, OPT-IN (<see cref="StaticMergeSettings"/>): still plain
    /// meshes sharing a material are merged per world cell into one world-space mesh and one draw. Visually identical (the
    /// merged vertices are transformed on the CPU), not bit-identical — docs/native/perf.md §9.</summary>
    public StaticMergeSettings StaticMerge { get; } = new();

    /// <summary>[malleus-perf2] Draw the alpha-tested (cutout / discarding) opaque draws after every solid one, each group in
    /// its usual lane order. On a tile GPU (Apple, mobile) hidden-surface removal then rejects the cutout fragments that solid
    /// geometry covers, instead of shading them first. The picture changes only where a solid and a cutout surface have
    /// exactly the same depth (measured: pixel-identical in MALLEUS's village and church). On by default;
    /// <c>BDV_CUTOUT_LAST=0|1</c> overrides it.</summary>
    public bool CutoutLast = true;

    /// <summary>[malleus-perf2] The GPU scene (WebGPU: compute culling, indirect draws, per-cascade culling) also takes the
    /// components that override only how they cast (<see cref="MeshComponent.CastShadows"/> set, receive = the material's) —
    /// three.js ports set <c>castShadow</c> on every mesh, which kept all of them on the CPU lanes. Off by default until
    /// proven pixel-identical in a game (the GPU scene draws its buckets before the CPU lanes); <c>BDV_GPUSCENE_OVERRIDES=0|1</c>.</summary>
    public bool GpuSceneShadowOverrides;

    /// <summary>Procedural gradient sky. Off by default — enabling it REPLACES <see cref="Sky"/>
    /// as the background, and a flat clear colour is right for plenty of scenes.</summary>
    public SkySettings SkyGradient { get; } = new();

    /// <summary>Distance fog. Off by default; fog is an art choice, not a fix.</summary>
    public FogSettings Fog { get; } = new();

    /// <summary>HDR post-processing for the 3D path: exposure, bloom, tonemap and grading. Off by
    /// default — turning it on changes how every existing scene looks, which has to be the author's
    /// call rather than something that happens on upgrade.</summary>
    public PostFxSettings PostFx { get; } = new();

    /// <summary>[pipeline] The frame pipeline (frame graph: MSAA scene, camera passes, scene grab, fused post chain, planar
    /// reflections). Off by default — the classic path renders. docs/native/pipeline.md.</summary>
    public RenderPipelineSettings Pipeline { get; } = new();

    /// <summary>three.js parity switches for alpha-blended rendering (all off by default). See
    /// <see cref="TransparencySettings"/>.</summary>
    public TransparencySettings Transparency { get; } = new();

    /// <summary>Objects whose world matrix is mirrored (negative determinant, e.g. <c>scale.x = -1</c>) swap their front
    /// face, like three.js (<c>setFlipSided(matrixWorld.determinant() &lt; 0)</c>): culling, shadows and
    /// <c>gl_FrontFacing</c> then treat the mirrored copy like the original. Mirrored transforms draw on their own (never
    /// in an automatic instance batch). Off by default (the original behaviour: mirrored meshes show their back faces);
    /// three.js scenes turn it on.</summary>
    public bool FlipMirrored;
}

/// <summary>Opt-in three.js behaviours of the transparent pass (on <see cref="WorldEnvironment.Transparency"/>).</summary>
public sealed class TransparencySettings
{
    /// <summary>
    /// Write the alpha channel the way three.js does: alpha-blended materials use
    /// <c>blendFuncSeparate(SRC_ALPHA, ONE_MINUS_SRC_ALPHA, ONE, ONE_MINUS_SRC_ALPHA)</c> (additive:
    /// <c>SRC_ALPHA, ONE, ONE, ONE</c>), opaque and cutout surfaces write alpha 1. Colours are unchanged — only
    /// what lands in an alpha target (snapshots, transparent captures) differs: a 50 % pane over nothing gives
    /// alpha 0.5 instead of 0.25. <see cref="Snapshot"/> with <see cref="SnapshotOptions"/> turns it on for its render.
    /// </summary>
    public bool ThreeAlpha;

    /// <summary>Alpha-blended skinned meshes (ghosts, translucent creatures) join the sorted transparent pass
    /// with the static ones (three.js sorts every transparent object together). Off = the original order:
    /// skinned meshes draw right after the opaque pass, before any static transparent surface, so a ghost
    /// behind water is painted over by the water no matter where it stands.</summary>
    public bool SortSkinned;

    /// <summary>Honour <see cref="Material.RenderOrder"/> for OPAQUE / cutout static meshes too (three.js sorts its opaque
    /// list by renderOrder first): materials with a negative order draw before every other opaque surface (depth-only
    /// occluders, <c>colorWrite = false</c> masks), positive ones after, each group ascending. Off (default) = opaque
    /// order is unspecified and RenderOrder only affects the transparent pass.</summary>
    public bool SortOpaque;

    /// <summary>Draw in three.js's render-list order (three scenes turn it on): every opaque draw sorted like three's
    /// <c>painterSortStable</c> — renderOrder, material id (<see cref="Material.SortId"/>), variant (instanced / skinned),
    /// NDC z of the bounds centre, object id (<c>MeshComponent.SortId</c> …) — then the transparent ones by renderOrder, z
    /// far to near, id. Coplanar surfaces then pick three's winner. Automatic instancing is bypassed for the colour pass
    /// (three draws every object on its own too).</summary>
    public bool ThreeOrder;
}

/// <summary>Six-direction ambient irradiance (linear, added to the surface's ambient term). PosZ = light arriving
/// on faces whose normal is +Z (south-facing in a north-up scene), etc.</summary>
public sealed class AmbientCube
{
    public Vector3 PosX, NegX, PosY, NegY, PosZ, NegZ;
    public AmbientCube()
    {
    }
    public AmbientCube(Vector3 posX, Vector3 negX, Vector3 posY, Vector3 negY, Vector3 posZ, Vector3 negZ)
    {
        PosX = posX;
        NegX = negX;
        PosY = posY;
        NegY = negY;
        PosZ = posZ;
        NegZ = negZ;
    }
    public AmbientCube Scaled(float k) => new(PosX * k, NegX * k, PosY * k, NegY * k, PosZ * k, NegZ * k);
}
