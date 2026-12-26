namespace BdvEngine;

/// <summary>
/// A mesh deformed by a <see cref="Skin"/> — the component the renderer routes to the skinning
/// shaders. Same shape as <see cref="MeshComponent"/>, plus the skeleton binding.
/// </summary>
public sealed class SkinnedMeshComponent : BaseComponent
{
    public Mesh Mesh
    {
        get; private set;
    }

    /// <summary>[malleus-people] Skinned LODs: draw <paramref name="mesh"/> from now on (another detail level of the same
    /// skinned surface — an index view of it (<see cref="Mesh(Mesh, uint[])"/>) or any mesh with the same joint layout). No
    /// component churn: the renderer reads the mesh at draw time.</summary>
    public void SetMesh(Mesh mesh)
    {
        if (!mesh.IsSkinned)
            throw new ArgumentException("SkinnedMeshComponent.SetMesh needs a skinned mesh (joints + weights).", nameof(mesh));
        Mesh = mesh;
    }
    public Material Material
    {
        get;
    }

    /// <summary>Per-object shadow casting (three.js <c>mesh.castShadow</c>); null = the material's.</summary>
    public bool? CastShadows
    {
        get; set;
    }

    /// <summary>[malleus-people] Cast into point-light shadow cubes too (default). False = sun / spot shadows only — a
    /// first-person body casts its shadow on the ground but never blocks the light held in its own hand (three.js: a
    /// discarding <c>customDistanceMaterial</c>).</summary>
    public bool CastPointShadows { get; set; } = true;

    /// <summary>Per-object shadow receiving (three.js <c>mesh.receiveShadow</c>); null = the material's.</summary>
    public bool? ReceiveShadows
    {
        get; set;
    }
    /// <summary>[three] Object sort key of <see cref="TransparencySettings.ThreeOrder"/> (three.js <c>object.id</c>); 0 by default.</summary>
    public int SortId
    {
        get; set;
    }
    /// <summary>Owner data for renderers layered on the engine (BdvEngine.Three: the three.js object drawn). Not used by the engine.</summary>
    public object? Tag
    {
        get; set;
    }

    /// <summary>The skeleton this mesh deforms with. Swappable (<see cref="SetSkin"/>) — that is how
    /// armor is moved onto a character's skeleton.</summary>
    public Skin Skin
    {
        get; private set;
    }
    /// <summary>[materials] First joint of this mesh's palette in the renderer's joint buffer (the frame it was written).</summary>
    internal int PaletteBase = -1, PaletteFrame = -1;
    // [upscale] transform and pose in the renderer frame it was last seen (MeshRenderer.Motion.cs)
    internal System.Numerics.Matrix4x4 MotionWorld;
    internal System.Numerics.Matrix4x4[]? MotionPose;
    internal int MotionFrame = int.MinValue;

    private bool _holds;   // see MeshComponent: taken at construction, given back by Unload (once), taken again by Load

    public SkinnedMeshComponent(Mesh mesh, string materialName, Skin skin)
        : base(new SkinnedMeshData { MaterialName = materialName })
    {
        if (!mesh.IsSkinned)
            throw new ArgumentException(
                "SkinnedMeshComponent needs a mesh built with the skinned vertex layout " +
                "(joints + weights). Use MeshComponent for a static mesh.", nameof(mesh));
        Mesh = mesh;
        Skin = skin;
        Material = MaterialManager.Get(materialName);
        _holds = true;
    }

    /// <summary>Deform with a different skin. It must have the same joint count — the mesh's joint
    /// indices refer to palette slots, and a shorter palette would read garbage.</summary>
    public void SetSkin(Skin skin)
    {
        if (skin.JointCount != Skin.JointCount)
            throw new ArgumentException(
                $"SetSkin: new skin has {skin.JointCount} joints, the mesh was bound with {Skin.JointCount}.", nameof(skin));
        Skin = skin;
    }

    public override void Load()
    {
        if (_holds)
            return;
        MaterialManager.Acquire(Material);
        _holds = true;
    }

    public override void Unload()
    {
        if (!_holds)
            return;
        _holds = false;
        MaterialManager.Release(Material);
    }

    private sealed class SkinnedMeshData : IComponentData
    {
        public string Name { get; set; } = "skinnedMesh";
        public string MaterialName = "";
        public void SetFromJson(System.Text.Json.JsonElement json)
        {
        }
    }
}
