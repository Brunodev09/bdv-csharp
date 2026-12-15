using System.Numerics;
using System.Text.Json;
using Silk.NET.OpenGL;

namespace BdvEngine;

/// <summary>
/// [materials] Base of the non-mesh 3D primitives — <see cref="PointsComponent"/>, <see cref="LineComponent"/>,
/// <see cref="Sprite3DComponent"/>. They take a <see cref="Material"/> for colour (<c>ColorLinear</c> × vertex colours), the
/// map (<c>DiffuseTexture</c>), <c>AlphaMap</c>, <c>Blend</c> / <c>CustomBlend</c>, depth test / write, <c>AlphaCutoff</c>
/// (cutout), <c>RenderOrder</c>; they are fogged like meshes and drawn in the mesh passes: opaque / cutout ones with the
/// opaque meshes, blended ones sorted with the transparent meshes (by the object's position, as three.js sorts Points,
/// Lines and Sprites). No shadow casting. All are GPU-expanded quads (instanced): no point-size limits, wide lines
/// with round caps, everything identical on WebGPU and GL.
/// </summary>
public abstract class PrimitiveComponent : BaseComponent
{
    /// <summary>Colour, map, alpha map, blending and depth state (see the class summary). Unlit.</summary>
    public Material Material;
    /// <summary>Fog applies (three.js <c>material.fog</c>).</summary>
    public bool Fog = true;
    /// <summary>Optional shader extension (see each primitive for its variables): <c>Uniforms</c>, <c>Varyings</c>,
    /// <c>Attributes</c> (per point / per vertex, set with <c>SetAttribute</c>), <c>VertexHelpers</c>, <c>Vertex</c>,
    /// <c>FragmentHelpers</c>, <c>Fragment</c>. Material uniforms (<c>Material.Set</c>) and <see cref="ShaderGlobals"/> reach it.</summary>
    public SurfaceHook? Hook;

    protected PrimitiveComponent(Material material) : base(new PrimData()) => Material = material;

    /// <summary>Object-space centre used to sort blended primitives.</summary>
    internal abstract Vector3 SortCenter
    {
        get;
    }
    internal abstract bool HasContent
    {
        get;
    }
    internal abstract int Kind
    {
        get;
    }   // 0 points, 1 thin lines, 2 wide lines, 3 sprite
    internal int UploadedVersion = -1;
    internal uint Vao, Vbo;
    internal int GpuCapacity;
    internal readonly Dictionary<string, MeshAttribute> CustomAttributes = new();
    internal AttributeLayout? BoundLayout;

    /// <summary>A custom per-point (points) / per-vertex (thin lines) attribute read by the <see cref="Hook"/>
    /// (<c>Attributes = "float aPhase;"</c>). Edit its <c>Data</c> and call <c>MarkDirty</c> on the attribute to re-upload.</summary>
    public MeshAttribute SetAttribute(string name, float[] data, int itemSize)
    {
        var a = new MeshAttribute(name, data, itemSize, perInstance: Kind == 0);
        CustomAttributes[name] = a;
        BoundLayout = null;
        return a;
    }

    internal void ReleaseGpu(GfxContext gl)
    {
        if (Vbo != 0)
            gl.DeleteBuffer(Vbo);
        if (Vao != 0)
            gl.DeleteVertexArray(Vao);
        foreach (var a in CustomAttributes.Values)
            a.Delete(gl);
        Vbo = Vao = 0;
        UploadedVersion = -1;
        GpuCapacity = 0;
        BoundLayout = null;
    }

    public override void Unload()
    {
        if (Gfx.HasGpu)
            ReleaseGpu(Gfx.Ctx);
        base.Unload();
    }

    private sealed class PrimData : IComponentData
    {
        public string Name { get; set; } = "primitive";
        public void SetFromJson(JsonElement json)
        {
        }
    }
}

/// <summary>
/// [materials] A point cloud (three.js <c>Points</c> + <c>PointsMaterial</c>): <see cref="Count"/> points at
/// <see cref="Positions"/> (xyz, object space), optional per-point <see cref="Colors"/> (linear RGBA, × the material colour)
/// and <see cref="Sizes"/> (× <see cref="Size"/>). The material's map is mapped over each point (top row at the top).
///
/// <para><see cref="SizeAttenuation"/> on: the diameter in pixels is <c>Size × viewportHeight / 2 / viewDepth</c> (three.js's
/// formula); off: <see cref="Size"/> pixels. Points are camera-facing quads, so any size works.</para>
///
/// <para><b>Hook</b> variables — Vertex: <c>vec3 center</c> (object space), <c>float size</c>, <c>vec4 vcolor</c>; read
/// <c>u_model u_view u_proj u_time u_cameraPos</c>, attributes. Fragment: <c>vec4 color</c>, <c>vec2 pointCoord</c>
/// (0,0 = top-left), <c>discard</c>; read varyings, <c>v_worldPos</c>.</para>
/// </summary>
public sealed class PointsComponent : PrimitiveComponent
{
    public float[] Positions;
    public float[]? Colors;
    public float[]? Sizes;
    public int Count;
    public float Size = 1f;
    public bool SizeAttenuation = true;
    private int _version;

    public PointsComponent(float[] positions, Material material, float[]? colors = null) : base(material)
    {
        Positions = positions;
        Colors = colors;
        Count = positions.Length / 3;
    }

    /// <summary>Positions / colours / sizes changed: re-upload before the next draw.</summary>
    public void MarkDirty() => _version++;
    internal int Version => _version;

    internal override Vector3 SortCenter
    {
        get
        {
            if (Count == 0)
                return Vector3.Zero;
            Vector3 lo = new(float.MaxValue), hi = new(float.MinValue);
            for (int i = 0; i < Count; i++)
            {
                var p = new Vector3(Positions[i * 3], Positions[i * 3 + 1], Positions[i * 3 + 2]);
                lo = Vector3.Min(lo, p);
                hi = Vector3.Max(hi, p);
            }
            return (lo + hi) * 0.5f;
        }
    }
    internal override bool HasContent => Count > 0;
    internal override int Kind => 0;
}

/// <summary>How a <see cref="LineComponent"/> joins its vertices (three.js LineSegments / Line / LineLoop).</summary>
public enum LineMode
{
    Segments, Strip, Loop
}

/// <summary>
/// [materials] Lines (three.js <c>Line</c> / <c>LineSegments</c> / <c>LineLoop</c> with <c>LineBasicMaterial</c> /
/// <c>LineDashedMaterial</c>, and fat lines <c>Line2</c> / <c>LineMaterial</c>). <see cref="Width"/> ≤ 1 and not
/// <see cref="WorldUnits"/>: hardware 1-pixel lines; wider: screen-space quads per segment with round caps (width in
/// pixels, or in world units with <see cref="WorldUnits"/>). <see cref="Dashed"/>: <see cref="DashSize"/> on,
/// <see cref="GapSize"/> off, measured along the line (× <see cref="DashScale"/>), like <c>computeLineDistances</c>.
/// <para><b>Hook</b> (thin lines) — Vertex: <c>vec3 pos</c>, <c>vec4 vcolor</c>, <c>float lineDist</c>; Fragment:
/// <c>vec4 color</c>, <c>float lineDist</c>.</para>
/// </summary>
public sealed class LineComponent : PrimitiveComponent
{
    /// <summary>xyz per vertex (object space).</summary>
    public float[] Positions;
    /// <summary>Optional linear RGBA per vertex.</summary>
    public float[]? Colors;
    public int Count;
    public LineMode Mode;
    public float Width = 1f;
    public bool WorldUnits;
    public bool Dashed;
    public float DashSize = 3f, GapSize = 1f, DashScale = 1f;
    private int _version;
    internal float[]? Distances;

    public LineComponent(float[] positions, Material material, LineMode mode = LineMode.Segments, float[]? colors = null) : base(material)
    {
        Positions = positions;
        Colors = colors;
        Mode = mode;
        Count = positions.Length / 3;
    }

    public void MarkDirty() => _version++;
    internal int Version => _version;
    internal override Vector3 SortCenter
    {
        get
        {
            if (Count == 0)
                return Vector3.Zero;
            Vector3 s = Vector3.Zero;
            for (int i = 0; i < Count; i++)
                s += new Vector3(Positions[i * 3], Positions[i * 3 + 1], Positions[i * 3 + 2]);
            return s / Count;
        }
    }
    internal override bool HasContent => Count >= 2;
    internal override int Kind => Width > 1f || WorldUnits ? 2 : 1;

    /// <summary>Cumulative distance along the line at each vertex (segments restart at each pair), as three.js's
    /// <c>computeLineDistances</c>.</summary>
    internal float[] LineDistances()
    {
        int n = Count;
        if (Distances == null || Distances.Length < n + 1)
            Distances = new float[n + 1];
        var d = Distances;
        d[0] = 0;
        for (int i = 1; i <= n; i++)
        {
            if (i == n && Mode != LineMode.Loop)
                break;
            int a = i - 1, b = i % n;
            float len = Vector3.Distance(new Vector3(Positions[a * 3], Positions[a * 3 + 1], Positions[a * 3 + 2]),
                                         new Vector3(Positions[b * 3], Positions[b * 3 + 1], Positions[b * 3 + 2]));
            d[i] = Mode == LineMode.Segments ? (i % 2 == 1 ? len : 0f) : d[i - 1] + len;
        }
        return d;
    }
}

/// <summary>
/// [materials] A camera-facing sprite (three.js <c>Sprite</c> + <c>SpriteMaterial</c>): a quad of the object's X / Y scale
/// (× <see cref="Size"/>) around its origin, turned by <see cref="Rotation"/> (radians, screen plane), anchored at
/// <see cref="Center"/> (0.5, 0.5 = middle; 0.5, 0 = bottom edge on the position). <see cref="SizeAttenuation"/> off keeps
/// the same size on screen at any distance. The material's map covers the quad (top row at the top). Blended sprites
/// sort with the transparent meshes. Hook — Vertex: <c>vec2 corner</c> (quad-local, after anchoring), <c>vec4 vcolor</c>;
/// Fragment: <c>vec4 color</c>, <c>vec2 spriteUv</c>.
/// </summary>
public sealed class Sprite3DComponent : PrimitiveComponent
{
    public Vector2 Size = Vector2.One;
    public Vector2 Center = new(0.5f, 0.5f);
    public float Rotation;
    public bool SizeAttenuation = true;

    public Sprite3DComponent(Material material) : base(material) { }
    internal override Vector3 SortCenter => Vector3.Zero;
    internal override bool HasContent => true;
    internal override int Kind => 3;
}
