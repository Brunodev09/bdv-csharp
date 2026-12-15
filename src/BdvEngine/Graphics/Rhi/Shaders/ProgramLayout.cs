namespace BdvEngine.Rhi.Shaders;

// [webgpu] The contract between the GLSL translator (GlslTranslator) and the backends / the GLSL program bridge
// (GpuGlslProgram). A GL-style program (loose uniforms, combined samplers, implicit locations) is rewritten into
// explicit resources; this file describes where everything went. See docs/WEBGPU.md, "Shaders".
//
// Binding model (both backends) — one bind group per update frequency, so a draw re-binds only what changed
// (phase B; measured on wgpu 0.19 and v29: the frame block alone in group 0 saves ~20 % per draw, and object data that
// does not rebind shared groups is what lets encoding scale across threads):
//   group 0 = FRAME blocks (BdvFrame + user blocks classified Frame): bound once per pass / program.
//   group 1 = MATERIAL blocks (BdvMaterial + user blocks), bindings 0..m-1, then the textures + samplers
//             (TextureBinding / SamplerBinding of each entry in Textures): re-bound when the material or a texture changes.
//   group 2 = OBJECT blocks (BdvObject: u_model, u_normalMatrix, u_joints …): the per-draw group (package 11 turns it
//             into instance-indexed storage). Every uniform block is a dynamic-offset uniform buffer (a window into the
//             uniform ring), so a change costs one ring write + one SetBindGroup offset.
//   group 3 = read-only storage buffers: binding k = StorageBuffers[k] (GL buffer textures, samplerBuffer). Only in the
//             pipeline layout when the program has one. Empty groups below the last used one have empty layouts.
// GL backend: block i → uniform-block binding point i (glUniformBlockBinding), texture entry j → texture unit j,
//             storage buffer k → texture unit Textures.Count + k, read as a buffer texture (the GL flavour keeps the
//             samplerBuffer; GL 4.1 has no storage buffers).

[Flags]
public enum ShaderStages
{
    None = 0, Vertex = 1, Fragment = 2, Compute = 4
}

/// <summary>How often a loose uniform changes. Decides which generated block it lands in, so a draw re-uploads only
/// the small per-object block and the frame block is written once per pass.</summary>
public enum UniformFrequency
{
    Frame = 0, Material = 1, Object = 2
}

public enum GlslBaseType
{
    Float, Int, UInt, Bool, Struct
}

public enum TextureDim
{
    D2, D2Array, D3, Cube, CubeArray
}

/// <summary>What the texture binding accepts (WebGPU sampleType). A GL <c>sampler2D</c> reading a depth texture must be
/// declared <see cref="UnfilterableFloat"/> (+ a non-filtering sampler); a <c>sampler2DShadow</c> is <see cref="Depth"/>
/// with a comparison sampler.</summary>
public enum TextureSampleKind
{
    Float, UnfilterableFloat, Depth, Sint, Uint
}

/// <summary>One uniform as laid out in a std140 block. Arrays of non-struct types are ONE field (<see cref="ArrayLength"/>
/// &gt; 0, element i at <c>Offset + i * ArrayStride</c>); struct members and arrays of structs are flattened into one field
/// per leaf with the GL name: <c>lights[1].color</c>, <c>material.tint</c>.</summary>
public sealed class UniformField
{
    public string Name = "";
    /// <summary>Byte offset of element 0 from the start of the block.</summary>
    public int Offset;
    /// <summary>GLSL type of one element: <c>float</c>, <c>vec3</c>, <c>mat4</c>, <c>ivec2</c>, <c>bool</c> ...</summary>
    public string GlslType = "";
    public GlslBaseType BaseType;
    /// <summary>Vector size (1..4) — rows of a matrix.</summary>
    public int Components = 1;
    /// <summary>Matrix columns (1 for scalars and vectors).</summary>
    public int Columns = 1;
    /// <summary>0 = not an array.</summary>
    public int ArrayLength;
    public int ArrayStride;
    /// <summary>Bytes between matrix columns (16 in std140).</summary>
    public int MatrixStride;
    /// <summary>Bytes one element occupies (without array padding).</summary>
    public int Size;
    /// <summary>Initializer from the source (<c>uniform float k = 0.5;</c>), flattened column-major, or null.</summary>
    public double[]? Default;
}

public sealed class UniformBlockLayout
{
    /// <summary>Generated blocks: <c>BdvFrame</c>, <c>BdvMaterial</c>, <c>BdvObject</c>; else the source's block name.</summary>
    public string Name = "";
    /// <summary>Bind group: <see cref="ProgramLayout.FrameGroup"/>, <see cref="ProgramLayout.MaterialGroup"/> or
    /// <see cref="ProgramLayout.ObjectGroup"/> (from <see cref="Frequency"/>).</summary>
    public int Group;
    /// <summary>Binding within <see cref="Group"/>.</summary>
    public int Binding;
    public UniformFrequency Frequency;
    /// <summary>True for a uniform block written in the source (kept, only given layout qualifiers).</summary>
    public bool UserDeclared;
    /// <summary>Instance name of a user block (<c>uniform B { } inst;</c>), else null.</summary>
    public string? InstanceName;
    /// <summary>std140 size in bytes, a multiple of 16.</summary>
    public int Size;
    public ShaderStages Stages;
    public List<UniformField> Fields = new();

    private Dictionary<string, UniformField>? _byName;
    public UniformField? Find(string name)
    {
        _byName ??= Fields.ToDictionary(f => f.Name);
        return _byName.GetValueOrDefault(name);
    }
}

public sealed class TextureBindingInfo
{
    /// <summary>The GL sampler name; an array <c>uniform sampler2D m[2]</c> becomes two entries <c>m[0]</c>, <c>m[1]</c>.</summary>
    public string Name = "";
    /// <summary>Original GLSL type: <c>sampler2D</c>, <c>sampler2DShadow</c>, <c>samplerCube</c>, <c>isampler2D</c>, ...</summary>
    public string GlslType = "";
    public TextureDim Dim;
    public TextureSampleKind SampleKind;
    /// <summary>Shadow sampler: a comparison sampler + a depth texture.</summary>
    public bool Comparison;
    /// <summary>Binding of the texture in group 1 (after the material blocks).</summary>
    public int TextureBinding;
    /// <summary>Binding of its sampler in group 1 (a shared sampler's binding when <see cref="SharedSampler"/> is set).</summary>
    public int SamplerBinding;
    public ShaderStages Stages;
    /// <summary>[integration] Non-null: the texture is read through this shared engine sampler (<see cref="ProgramLayout.SharedSamplers"/>)
    /// instead of a sampler of its own.</summary>
    public string? SharedSampler;
}

/// <summary>[integration] A sampler shared by several engine textures of a program (static state, bound by the program
/// itself, not from a texture unit): see <see cref="GlslTranslateOptions.SharedEngineSamplers"/>.</summary>
public sealed class SharedSamplerInfo
{
    /// <summary><c>bdv_sampNearest</c> (clamp, nearest: depth maps) or <c>bdv_sampLinear</c> (clamp, trilinear).</summary>
    public string Name = "";
    public int Binding;
    public bool Filtering;
    public ShaderStages Stages;
}

/// <summary>A GL buffer texture (<c>uniform samplerBuffer items;</c>, also <c>isamplerBuffer</c> / <c>usamplerBuffer</c>). The
/// Vulkan flavour declares a read-only storage buffer of 16-byte texels in <see cref="ProgramLayout.StorageGroup"/>:
/// <c>layout(std430, set = 3, binding = k) readonly buffer items_buf { vec4 items_data[]; };</c>, with
/// <c>texelFetch(items, i)</c> → <c>items_data[i]</c> and <c>textureSize(items)</c> → <c>int(items_data.length())</c>. The GL
/// flavour keeps the <c>samplerBuffer</c>, read from texture unit <see cref="GlTextureUnit"/> (an RGBA32F / RGBA32I / RGBA32UI
/// buffer texture). Either way the buffer holds 4-component 32-bit texels, element i at byte 16 * i.</summary>
public sealed class StorageBufferBindingInfo
{
    /// <summary>The GL sampler name (<c>bdvItems</c>).</summary>
    public string Name = "";
    /// <summary>Original GLSL type: <c>samplerBuffer</c>, <c>isamplerBuffer</c> or <c>usamplerBuffer</c>.</summary>
    public string GlslType = "";
    /// <summary>Type of one element (one texel): <c>vec4</c>, <c>ivec4</c> or <c>uvec4</c>.</summary>
    public string ElementType = "vec4";
    public GlslBaseType BaseType;
    /// <summary>Bytes per element (std430 array stride): 16.</summary>
    public int ElementStride = 16;
    /// <summary>Binding in <see cref="ProgramLayout.StorageGroup"/>.</summary>
    public int Binding;
    /// <summary>GL backend: the texture unit the <c>samplerBuffer</c> reads (after the program's textures).</summary>
    public int GlTextureUnit;
    public ShaderStages Stages;
    /// <summary>Names in the Vulkan flavour: the block (<c>items_buf</c>) and its runtime array (<c>items_data</c>).</summary>
    public string BlockName => Name + "_buf";
    public string ArrayName => Name + "_data";
}

public sealed class VertexInputInfo
{
    public string Name = "";
    public int Location;
    /// <summary><c>vec3</c>, <c>mat4</c>, <c>ivec4</c>, ...</summary>
    public string GlslType = "";
    public GlslBaseType BaseType;
    /// <summary>Components per location (vec3 = 3, mat4 = 4).</summary>
    public int Components;
    /// <summary>Locations consumed (mat4 = 4, mat3 = 3, else 1).</summary>
    public int Locations = 1;
}

public sealed class InterfaceVar
{
    public string Name = "";
    public int Location;
    public string GlslType = "";
    public int Locations = 1;
    /// <summary><c>flat</c>, <c>noperspective</c>, <c>centroid</c> ... as written, or "".</summary>
    public string Qualifiers = "";
}

public sealed class ProgramLayout
{
    public const int FrameGroup = 0, MaterialGroup = 1, ObjectGroup = 2, StorageGroup = 3;
    /// <summary>Textures and samplers share the material group.</summary>
    public const int TextureGroup = MaterialGroup;
    /// <summary>Bind group of blocks of frequency <paramref name="f"/>.</summary>
    public static int GroupOf(UniformFrequency f) => f switch { UniformFrequency.Frame => FrameGroup, UniformFrequency.Object => ObjectGroup, _ => MaterialGroup };
    public List<UniformBlockLayout> Blocks = new();
    public List<TextureBindingInfo> Textures = new();
    /// <summary>[integration] Shared samplers (group 1, after the textures): empty unless engine frame textures are present.</summary>
    public List<SharedSamplerInfo> SharedSamplers = new();
    /// <summary>Read-only storage buffers (GL buffer textures), group <see cref="StorageGroup"/>; empty for most programs.</summary>
    public List<StorageBufferBindingInfo> StorageBuffers = new();
    public List<VertexInputInfo> VertexInputs = new();
    public List<InterfaceVar> Varyings = new();
    public List<InterfaceVar> FragmentOutputs = new();

    public UniformBlockLayout? Block(UniformFrequency f) => Blocks.FirstOrDefault(b => !b.UserDeclared && b.Frequency == f);
    public TextureBindingInfo? Texture(string name) => Textures.FirstOrDefault(t => t.Name == name);
    public StorageBufferBindingInfo? StorageBuffer(string name) => StorageBuffers.FirstOrDefault(b => b.Name == name);
}

public enum IssueSeverity
{
    Info, Warning, Error
}

/// <summary>Something the translation changed or could not express. <c>Code</c> is stable (gates and the coverage report
/// count by it): e.g. <c>point-size</c>, <c>sampler-dynamic-index</c>, <c>instance-id-base</c>.</summary>
public sealed record TranslationIssue(IssueSeverity Severity, string Code, string Message);

public sealed class TranslatedProgram
{
    public string Name = "";
    /// <summary>GLSL 450 with Vulkan semantics (explicit set/binding/location, split samplers): shaderc or naga's GLSL
    /// front end compile this.</summary>
    public string VulkanVertex = "", VulkanFragment = "";
    /// <summary>GLSL 410 core with the SAME std140 blocks (combined samplers kept): the GL backend runs this, so one
    /// CPU-side uniform model serves both backends.</summary>
    public string GlVertex = "", GlFragment = "";
    public byte[]? SpirvVertex, SpirvFragment;
    public ProgramLayout Layout = new();
    public List<TranslationIssue> Issues = new();
    public bool Ok => !Issues.Any(i => i.Severity == IssueSeverity.Error);
}
