using System.Numerics;

namespace BdvEngine;

public sealed class MeshComponentData : IComponentData
{
    public string Name { get; set; } = "mesh";
    public string MaterialName = "";
    public Mesh Mesh = null!;

    public void SetFromJson(System.Text.Json.JsonElement json)
    {
        // Mesh components are typically constructed in code, not loaded from JSON.
        if (json.TryGetProperty("name", out var n))
            Name = n.GetString() ?? Name;
        if (json.TryGetProperty("materialName", out var m))
            MaterialName = m.GetString() ?? "";
    }
}

public sealed class MeshComponent : BaseComponent
{
    private readonly Mesh _mesh;
    private readonly Material _material;
    // The reference this component holds on _material: taken at construction, given back by Unload, taken again by Load
    // (an object unloaded and loaded again). Unloading twice gives it back once.
    private bool _holds;

    /// <summary>The mesh drawn by this component (read by the unified renderer's dispatch).</summary>
    public Mesh Mesh => _mesh;

    /// <summary>The material this component draws with (read by the unified renderer's dispatch).</summary>
    public Material Material => _material;

    /// <summary>Per-object shadow casting (three.js <c>mesh.castShadow</c>); null (default) = the material's
    /// <see cref="Material.CastShadows"/>.</summary>
    public bool? CastShadows
    {
        get; set;
    }

    /// <summary>Per-object shadow receiving (three.js <c>mesh.receiveShadow</c>); null (default) = the material's
    /// <see cref="Material.ReceiveShadows"/>. An override that differs from the material draws this object
    /// on its own (it no longer instances with the material's other users).</summary>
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

    // [wave 3 perf] this component's record in a renderer's GPU scene (WebGPU: MeshRenderer.GpuScene / Rhi.RhiGpuScene)
    // [malleus-perf2] the cascades' static-caster cache (MeshRenderer.ShadowCache.cs): this caster's last transform / mesh /
    // material, frames unchanged, change counter, the renderer frame it was last checked in
    internal Matrix4x4 ScWorld; internal Mesh? ScMesh; internal Material? ScMat; internal (int, int, int) ScMeshVersion; internal int ScFaces, ScStill, ScFrame = int.MinValue; internal long ScEpoch;
    // [upscale] this mesh's transform in the renderer frame it was last seen (MeshRenderer.Motion.cs)
    internal Matrix4x4 MotionWorld;
    internal int MotionFrame = int.MinValue;
    internal object? GpuScene;
    internal int GpuSlot = -1;
    /// <summary>[wave 3 perf] This component's (mesh, material) bucket in <see cref="GpuBucketScene"/> (mesh and material never
    /// change on a component).</summary>
    internal object? GpuBucketScene;
    internal int GpuBucket = -1;

    /// <summary>Draw <paramref name="mesh"/> with this material object — this instance, also when another material has
    /// the same name (registered on first use; see <see cref="MaterialManager"/>).</summary>
    public MeshComponent(Mesh mesh, Material material)
        : base(new MeshComponentData { Name = "mesh", MaterialName = material.Name, Mesh = mesh })
    {
        _mesh = mesh;
        _material = MaterialManager.Acquire(material);
        _holds = true;
    }

    /// <summary>Draw <paramref name="mesh"/> with the material registered under <paramref name="materialName"/>.</summary>
    public MeshComponent(Mesh mesh, string materialName)
        : base(new MeshComponentData { Name = "mesh", MaterialName = materialName, Mesh = mesh })
    {
        _mesh = mesh;
        _material = MaterialManager.Get(materialName);
        _holds = true;
    }

    public override void Render(Shader shader)
    {
        shader.SetUniform("u_model", _owner.WorldMatrix);

        // Normal matrix: transpose of inverse of upper-left 3x3 of model matrix.
        // For uniform scale + rotation, model matrix itself is fine.
        if (Matrix4x4.Invert(_owner.WorldMatrix, out var inv))
            shader.SetUniform("u_normalMatrix", Matrix4x4.Transpose(inv));
        else
            shader.SetUniform("u_normalMatrix", _owner.WorldMatrix);

        shader.SetUniform("u_color", _material.Color.ToVector4());

        if (_material.DiffuseTexture != null)
        {
            _material.DiffuseTexture.Activate(0);
            shader.SetUniform("u_diffuse", 0);
        }

        _mesh.Draw();
    }

    public override void Load()
    {
        if (_holds)
            return;
        MaterialManager.Acquire(_material);
        _holds = true;
    }

    public override void Unload()
    {
        if (!_holds)
            return;
        _holds = false;
        MaterialManager.Release(_material);
    }
}
