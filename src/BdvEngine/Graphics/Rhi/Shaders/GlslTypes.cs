namespace BdvEngine.Rhi.Shaders;

/// <summary>A combined GL sampler type and its Vulkan split: the texture type, the sampler type and the constructor
/// that re-combines them (<c>sampler2DShadow(t, s)</c>). Buffer samplers (<c>samplerBuffer</c>, <c>isamplerBuffer</c>,
/// <c>usamplerBuffer</c>) have no split: <see cref="BufferElement"/> is the element type of the read-only storage buffer
/// they become (<c>vec4</c> / <c>ivec4</c> / <c>uvec4</c>) and the texture/sampler fields are unused.</summary>
internal sealed record SamplerTypeInfo(string GlslType, string TextureType, string SamplerType, TextureDim Dim, bool Shadow, TextureSampleKind DefaultKind,
                                       string? BufferElement = null)
{
    /// <summary>A GL buffer texture (<c>samplerBuffer</c> family): a storage buffer in the Vulkan flavour.</summary>
    public bool IsBuffer => BufferElement != null;
}

/// <summary>[webgpu] Facts about GLSL built-in types: scalar/vector/matrix shapes, sampler splits, Vulkan-only keywords.</summary>
internal static class GlslTypes
{
    /// <summary>Shape of a non-opaque built-in type. <paramref name="rows"/> = vector size (rows of a matrix),
    /// <paramref name="cols"/> = matrix columns (1 otherwise). False for structs, samplers, doubles, void.</summary>
    public static bool TryBasic(string t, out GlslBaseType bt, out int rows, out int cols)
    {
        bt = GlslBaseType.Float;
        rows = 1;
        cols = 1;
        switch (t)
        {
            case "float":
                return true;
            case "int":
                bt = GlslBaseType.Int;
                return true;
            case "uint":
                bt = GlslBaseType.UInt;
                return true;
            case "bool":
                bt = GlslBaseType.Bool;
                return true;
        }
        if (t.Length == 4 && t.StartsWith("vec") && t[3] is >= '2' and <= '4')
        {
            rows = t[3] - '0';
            return true;
        }
        if (t.Length == 5 && t[1..4] == "vec" && t[4] is >= '2' and <= '4')
        {
            rows = t[4] - '0';
            switch (t[0])
            {
                case 'i':
                    bt = GlslBaseType.Int;
                    return true;
                case 'u':
                    bt = GlslBaseType.UInt;
                    return true;
                case 'b':
                    bt = GlslBaseType.Bool;
                    return true;
            }
            return false;
        }
        if (t.StartsWith("mat"))
        {
            var s = t[3..];
            if (s.Length == 1 && s[0] is >= '2' and <= '4')
            {
                rows = cols = s[0] - '0';
                return true;
            }
            if (s.Length == 3 && s[1] == 'x' && s[0] is >= '2' and <= '4' && s[2] is >= '2' and <= '4')
            {
                cols = s[0] - '0';
                rows = s[2] - '0';
                return true;
            }
        }
        return false;
    }

    public static bool IsIntegral(string t) => TryBasic(t, out var bt, out _, out _) && (bt == GlslBaseType.Int || bt == GlslBaseType.UInt);

    private static readonly Dictionary<string, SamplerTypeInfo> Samplers = Build();

    private static Dictionary<string, SamplerTypeInfo> Build()
    {
        var d = new Dictionary<string, SamplerTypeInfo>();
        void Add(string g, string tex, TextureDim dim, bool shadow, TextureSampleKind k) =>
            d[g] = new SamplerTypeInfo(g, tex, shadow ? "samplerShadow" : "sampler", dim, shadow, k);
        foreach (var (p, tp, k) in new[] { ("", "", TextureSampleKind.Float), ("i", "i", TextureSampleKind.Sint), ("u", "u", TextureSampleKind.Uint) })
        {
            Add(p + "sampler2D", tp + "texture2D", TextureDim.D2, false, k);
            Add(p + "sampler2DArray", tp + "texture2DArray", TextureDim.D2Array, false, k);
            Add(p + "sampler3D", tp + "texture3D", TextureDim.D3, false, k);
            Add(p + "samplerCube", tp + "textureCube", TextureDim.Cube, false, k);
            Add(p + "samplerCubeArray", tp + "textureCubeArray", TextureDim.CubeArray, false, k);
        }
        Add("sampler2DShadow", "texture2D", TextureDim.D2, true, TextureSampleKind.Depth);
        Add("sampler2DArrayShadow", "texture2DArray", TextureDim.D2Array, true, TextureSampleKind.Depth);
        Add("samplerCubeShadow", "textureCube", TextureDim.Cube, true, TextureSampleKind.Depth);
        Add("samplerCubeArrayShadow", "textureCubeArray", TextureDim.CubeArray, true, TextureSampleKind.Depth);
        // buffer textures → read-only storage buffers of 4-component 32-bit texels (GL_RGBA32F / RGBA32I / RGBA32UI)
        foreach (var (p, e, k) in new[] { ("", "vec4", TextureSampleKind.Float), ("i", "ivec4", TextureSampleKind.Sint), ("u", "uvec4", TextureSampleKind.Uint) })
            d[p + "samplerBuffer"] = new SamplerTypeInfo(p + "samplerBuffer", "", "", TextureDim.D2, false, k, e);
        return d;
    }

    public static SamplerTypeInfo? Sampler(string t) => Samplers.GetValueOrDefault(t);

    /// <summary>Any opaque sampler type, including ones WebGPU cannot express (1D, rect, MS).</summary>
    public static bool IsAnySampler(string t)
    {
        var s = t.TrimStart('i', 'u');
        return s.StartsWith("sampler") && s.Length > 7 && t != "sampler";
    }

    /// <summary>Identifiers that are keywords in Vulkan GLSL (GL_KHR_vulkan_glsl) but legal names in GL GLSL: renamed
    /// in the Vulkan flavour (three's <c>textureBicubic(sampler2D sampler, ...)</c>).</summary>
    public static readonly HashSet<string> VulkanKeywords = BuildKeywords();

    private static HashSet<string> BuildKeywords()
    {
        var h = new HashSet<string> { "sampler", "samplerShadow", "subpassInput", "isubpassInput", "usubpassInput", "subpassInputMS", "isubpassInputMS", "usubpassInputMS" };
        foreach (var p in new[] { "", "i", "u" })
            foreach (var s in new[] { "1D", "1DArray", "2D", "2DArray", "2DMS", "2DMSArray", "2DRect", "3D", "Cube", "CubeArray", "Buffer" })
                h.Add(p + "texture" + s);
        return h;
    }

    public static readonly HashSet<string> Precisions = new() { "highp", "mediump", "lowp" };

    public static readonly HashSet<string> Qualifiers = new()
    {
        "const", "uniform", "in", "out", "inout", "attribute", "varying", "buffer", "shared",
        "flat", "smooth", "noperspective", "centroid", "sample", "patch", "invariant", "precise",
        "coherent", "volatile", "restrict", "readonly", "writeonly",
    };

    public static readonly HashSet<string> InterpQualifiers = new() { "flat", "smooth", "noperspective", "centroid", "sample" };
}
