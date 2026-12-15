using System.Numerics;
using System.Runtime.InteropServices;
using BdvEngine.Rhi;
using BdvEngine.Rhi.Shaders;
using Silk.NET.OpenGL;

namespace BdvEngine;

/// <summary>Texel format of a <see cref="VolumeBake"/>.</summary>
public enum VolumeFormat
{
    Rgba8, Rgba16f, Rgba32f, R32f
}

/// <summary>
/// Bake a function of position into a 3D texture (or a 2D texture array) on the GPU: noise volumes, LUTs, density fields.
/// <code>
/// var noise = new VolumeBake("cloud_shape", 128, 128, 128, "vec4 bake(vec3 p) { return vec4(worleyFbm(p, u_freq), 0.0, 0.0, 1.0); }")
///     .Set("u_freq", 4f);
/// noise.Run();                          // or: if (!noise.Done) noise.Step(16);  (spread over frames)
/// material.Set("u_shape", noise.Texture);   // sampler3D
/// </code>
/// <para><c>bake(p)</c> gets the texel centre in 0..1³ (for an array, z = (layer + 0.5) / layers) and returns the texel.
/// Parameters set with <see cref="Set(string, float)"/> are visible to the GLSL by their names (don't declare them).</para>
/// <para><b>How.</b> On WebGPU it is ONE compute dispatch writing the volume through a storage view (4×4×4 groups) — no
/// per-slice render passes, no copies. On OpenGL each slice is rendered directly (a framebuffer attached to the slice).</para>
/// </summary>
public sealed class VolumeBake : IDisposable
{
    public string Name
    {
        get;
    }
    public int Width
    {
        get;
    }
    public int Height
    {
        get;
    }
    public int Depth
    {
        get;
    }
    public bool IsArray
    {
        get;
    }
    public VolumeFormat Format
    {
        get;
    }
    /// <summary>The baked texture (sampler3D, or sampler2DArray for an array). Linear filtering, clamped (see <see cref="Wrap"/>).</summary>
    public Texture Texture
    {
        get;
    }
    /// <summary>All slices baked.</summary>
    public bool Done => _next >= Depth;
    /// <summary>Fraction of the slices baked.</summary>
    public float Progress => Math.Min(1f, _next / (float)Depth);
    /// <summary>Sampling of <see cref="Texture"/> (applied on change).</summary>
    public TextureWrap Wrap
    {
        get => _wrap; set
        {
            if (_wrap == value)
                return;
            _wrap = value;
            ApplySampling();
        }
    }
    public bool Smooth
    {
        get => _smooth; set
        {
            if (_smooth == value)
                return;
            _smooth = value;
            ApplySampling();
        }
    }
    /// <summary>Compute baked last (false: slice passes).</summary>
    public bool UsedCompute
    {
        get; private set;
    }

    private TextureWrap _wrap = TextureWrap.Clamp;
    private bool _smooth = true;
    private string _glsl;
    private readonly List<(string name, int comps)> _params = new();
    private readonly Vector4[] _values = new Vector4[8];
    private int _next;
    private bool _dirtyProgram = true;
    // compute
    private GpuComputePipeline? _pipe;
    private GpuBindGroup? _group;
    private GpuBuffer? _ubuf;
    private GpuTexture? _groupTex;
    // fragment
    private FullscreenShader? _frag;
    private uint _fbo;

    public VolumeBake(string name, int width, int height, int depth, string glsl, VolumeFormat format = VolumeFormat.Rgba8, bool array = false)
    {
        if (!Gfx.HasGpu)
            throw new InvalidOperationException($"VolumeBake '{name}': no GPU context yet");
        Name = name;
        Width = Math.Max(1, width);
        Height = Math.Max(1, height);
        Depth = Math.Max(1, depth);
        Format = format;
        IsArray = array;
        _glsl = glsl;
        var (tf, tt) = format switch
        {
            VolumeFormat.Rgba16f => (TextureFormat.RGBA, TexelType.HalfFloat),
            VolumeFormat.Rgba32f => (TextureFormat.RGBA, TexelType.Float),
            VolumeFormat.R32f => (TextureFormat.R, TexelType.Float),
            _ => (TextureFormat.RGBA, TexelType.UnsignedByte),
        };
        unsafe
        {
            Texture = array ? CreateArray(name, Width, Height, Depth, format) : Texture.Create3D(name, Width, Height, Depth, tf, tt, null, Options(), register: false);
        }
        if (Gfx.Rhi is { } rhi && rhi.Device.Caps.Compute)
            rhi.AddStorageUsage(Texture.GlHandle);
        ApplySampling();
    }

    private static unsafe Texture CreateArray(string name, int w, int h, int layers, VolumeFormat f)
    {
        var t = Texture.CreateArray(name, w, h, layers, new TextureOptions { Srgb = false, Mipmaps = false, Anisotropy = 1 }, register: false);
        if (f == VolumeFormat.Rgba8)
            return t;
        var (ifmt, pfmt, ptype) = f switch
        {
            VolumeFormat.Rgba16f => (InternalFormat.Rgba16f, PixelFormat.Rgba, PixelType.HalfFloat),
            VolumeFormat.R32f => (InternalFormat.R32f, PixelFormat.Red, PixelType.Float),
            _ => (InternalFormat.Rgba32f, PixelFormat.Rgba, PixelType.Float),
        };
        t.Bind();
        Gfx.Ctx.TexImage3D(TextureTarget.Texture2DArray, 0, ifmt, (uint)w, (uint)h, (uint)layers, 0, pfmt, ptype, null);
        return t;
    }

    /// <summary>The GLSL defining <c>vec4 bake(vec3 p)</c> (rebuilt on next run when changed).</summary>
    public string Source
    {
        get => _glsl; set
        {
            _glsl = value;
            _dirtyProgram = true;
        }
    }

    public VolumeBake Set(string name, float v) => Put(name, 1, new Vector4(v, 0, 0, 0));
    public VolumeBake Set(string name, Vector2 v) => Put(name, 2, new Vector4(v, 0, 0));
    public VolumeBake Set(string name, Vector3 v) => Put(name, 3, new Vector4(v, 0));
    public VolumeBake Set(string name, Vector4 v) => Put(name, 4, v);

    private VolumeBake Put(string name, int comps, Vector4 v)
    {
        int i = _params.FindIndex(p => p.name == name);
        if (i < 0)
        {
            if (_params.Count == _values.Length)
                throw new InvalidOperationException($"VolumeBake '{Name}': at most {_values.Length} parameters");
            _params.Add((name, comps));
            i = _params.Count - 1;
            _dirtyProgram = true;
        }
        _values[i] = v;
        return this;
    }

    /// <summary>Bake every slice now.</summary>
    public void Run()
    {
        _next = 0;
        Step(Depth);
    }

    /// <summary>Bake the next <paramref name="slices"/> slices (spread a big bake over frames); true when everything is baked.</summary>
    public bool Step(int slices)
    {
        if (Done)
            return true;
        int from = _next, to = Math.Min(Depth, _next + Math.Max(1, slices));
        if (Gfx.Rhi is { } rhi && rhi.Device.Caps.Compute && TryCompute(from, to))
        {
            _next = to;
            UsedCompute = true;
            return Done;
        }
        Slices(from, to);
        UsedCompute = false;
        _next = to;
        return Done;
    }

    /// <summary>Start over (the next <see cref="Step"/> bakes from slice 0).</summary>
    public void Reset() => _next = 0;

    private string Defines()
    {
        var sb = new System.Text.StringBuilder();
        for (int i = 0; i < _params.Count; i++)
        {
            var (n, c) = _params[i];
            sb.Append("#define ").Append(n).Append(" bdv_p[").Append(i).Append(']').Append(c switch
            {
                1 => ".x",
                2 => ".xy",
                3 => ".xyz",
                _ => ""
            }).Append('\n');
        }
        return sb.ToString();
    }

    private string ImageFormat => Format switch { VolumeFormat.Rgba16f => "rgba16f", VolumeFormat.Rgba32f => "rgba32f", VolumeFormat.R32f => "r32f", _ => "rgba8" };
    private GpuFormat StorageFormat => Format switch { VolumeFormat.Rgba16f => GpuFormat.Rgba16Float, VolumeFormat.Rgba32f => GpuFormat.Rgba32Float, VolumeFormat.R32f => GpuFormat.R32Float, _ => GpuFormat.Rgba8Unorm };

    [StructLayout(LayoutKind.Sequential)]
    private struct Params
    {
        public int SX, SY, SZ, SW, From, To, R0, R1; public Vector4 P0, P1, P2, P3, P4, P5, P6, P7;
    }

    private bool _computeFailed;

    private unsafe bool TryCompute(int from, int to)
    {
        if (_computeFailed)
            return false;
        var rhi = Gfx.Rhi!;
        var tex = rhi.TextureOf(Texture.GlHandle);
        if (tex == null || (tex.Usage & TextureUsage.Storage) == 0)
            return false;
        var d = rhi.Device;
        try
        {
            if (_pipe == null || _dirtyProgram)
            {
                string img = IsArray ? "image2DArray" : "image3D";
                string src = "#version 450\nlayout(local_size_x = 4, local_size_y = 4, local_size_z = 4) in;\n"
                    + $"layout(set = 0, binding = 0, {ImageFormat}) uniform writeonly {img} bdv_out;\n"
                    + "layout(std140, set = 0, binding = 1) uniform BdvBake { ivec4 bdv_size; ivec4 bdv_range; vec4 bdv_p[8]; };\n"
                    + Defines() + _glsl + @"
void main() {
    ivec3 c = ivec3(gl_GlobalInvocationID);
    c.z += bdv_range.x;
    if (c.x >= bdv_size.x || c.y >= bdv_size.y || c.z >= bdv_range.y) return;
    vec3 p = (vec3(c) + 0.5) / vec3(bdv_size.xyz);
    imageStore(bdv_out, c, bake(p));
}";
                var spv = ShadercCompiler.CompileToSpirv(src, GlslStage.Compute, out var log, optimize: false)
                          ?? throw new InvalidOperationException("compute bake: " + log);
                var bgl = d.CreateBindGroupLayout(new BindGroupLayoutDesc
                {
                    Entries = new[]
                    {
                        new BindGroupLayoutEntry { Binding = 0, Visibility = ShaderStage.Compute, Kind = BindingKind.StorageTexture, StorageFormat = StorageFormat, ViewDimension = IsArray ? TextureDimension.D2Array : TextureDimension.D3 },
                        BindGroupLayoutEntry.Uniform(1, ShaderStage.Compute),
                    },
                    Label = "bake." + Name,
                });
                var m = d.CreateShaderModule(new ShaderModuleDesc { Stage = ShaderStage.Compute, Spirv = spv, EntryPoint = "main", Label = "bake." + Name });
                if (_pipe != null)
                    rhi.Bury(_pipe);
                _pipe = d.CreateComputePipeline(new ComputePipelineDesc { Layout = d.CreatePipelineLayout(bgl), Module = m, Label = "bake." + Name });
                _ubuf ??= d.CreateBuffer(new BufferDesc((ulong)sizeof(Params), BufferUsage.Uniform | BufferUsage.CopyDst, "bake.params"));
                _group = d.CreateBindGroup(new BindGroupDesc { Layout = bgl, Entries = new[] { BindGroupEntry.Tex(0, tex.View), BindGroupEntry.Buf(1, _ubuf) }, Label = "bake." + Name });
                _groupTex = tex;
                _dirtyProgram = false;
            }
            if (!ReferenceEquals(tex, _groupTex))
            {
                _group = d.CreateBindGroup(new BindGroupDesc { Layout = _pipe.Layout.Groups[0], Entries = new[] { BindGroupEntry.Tex(0, tex.View), BindGroupEntry.Buf(1, _ubuf!) }, Label = "bake." + Name });
                _groupTex = tex;
            }
            var pr = new Params
            {
                SX = Width,
                SY = Height,
                SZ = Depth,
                SW = 0,
                From = from,
                To = to,
                P0 = _values[0],
                P1 = _values[1],
                P2 = _values[2],
                P3 = _values[3],
                P4 = _values[4],
                P5 = _values[5],
                P6 = _values[6],
                P7 = _values[7]
            };
            rhi.Upload(_ubuf!, 0, MemoryMarshal.AsBytes(new ReadOnlySpan<Params>(in pr)));
            rhi.MarkTextureUsed(Texture.GlHandle);
            var cp = rhi.BeginComputePass("bake." + Name);
            cp.SetPipeline(_pipe);
            cp.SetBindGroup(0, _group!);
            cp.Dispatch((Width + 3) / 4, (Height + 3) / 4, (to - from + 3) / 4);
            cp.End();
            return true;
        }
        catch (Exception e)
        {
            _computeFailed = true;
            Console.Error.WriteLine($"[pipeline] VolumeBake '{Name}': compute bake unavailable ({e.Message.Split('\n')[0]}), baking slice by slice");
            return false;
        }
    }

    private unsafe void Slices(int from, int to)
    {
        var gl = Gfx.Ctx;
        if (_frag == null || _dirtyProgram)
        {
            _frag?.Dispose();
            _frag = new FullscreenShader("bake_" + Name, "in vec2 v_uv; out vec4 fragColor;\nuniform vec4 bdv_p[8];\nuniform float bdv_z;\n" + Defines() + _glsl
                                         + "\nvoid main() { fragColor = bake(vec3(v_uv, bdv_z)); }");
            _dirtyProgram = false;
        }
        var saved = PassState.Save(gl);
        saved.DisableForPasses(gl);
        if (_fbo == 0)
            _fbo = gl.GenFramebuffer();
        gl.BindFramebuffer(FramebufferTarget.Framebuffer, _fbo);
        gl.Viewport(0, 0, (uint)Width, (uint)Height);
        _frag.Use();
        var lp = _frag.UniformIfPresent("bdv_p[0]");
        if (Shader.IsPresent(lp))
        fixed (Vector4* p = _values)
            _frag.SetUniformFloats(lp, (float*)p, 4, _values.Length);
        var lz = _frag.UniformIfPresent("bdv_z");
        for (int z = from; z < to; z++)
        {
            gl.FramebufferTextureLayer(FramebufferTarget.Framebuffer, FramebufferAttachment.ColorAttachment0, Texture.GlHandle, 0, z);
            if (Shader.IsPresent(lz))
                _frag.SetUniform(lz, (z + 0.5f) / Depth);
            BloomFrag.Draw();
        }
        gl.BindVertexArray(0);
        saved.Restore(gl);
        FullscreenPass.ForgetBindings();
    }

    /// <summary>Read one slice back (blocking; tests and tools): RGBA8 bytes (Rgba8), else RGBA floats as bytes; row 0 = v 0.</summary>
    public unsafe byte[] ReadSlice(int z)
    {
        var gl = Gfx.Ctx;
        if (Gfx.Rhi is { } rhi)
        {
            rhi.Flush();
            var raw = rhi.ReadTextureLevel(Texture.GlHandle, 0, z);
            return raw;
        }
        var saved = PassState.Save(gl);
        if (_fbo == 0)
            _fbo = gl.GenFramebuffer();
        gl.BindFramebuffer(FramebufferTarget.Framebuffer, _fbo);
        gl.FramebufferTextureLayer(FramebufferTarget.Framebuffer, FramebufferAttachment.ColorAttachment0, Texture.GlHandle, 0, z);
        int bpp = Format switch
        {
            VolumeFormat.Rgba8 => 4,
            VolumeFormat.R32f => 4,
            VolumeFormat.Rgba16f => 16,
            _ => 16
        };
        var data = new byte[Width * Height * bpp];
        fixed (byte* p = data)
        {
            if (Format == VolumeFormat.Rgba8)
                gl.ReadPixels(0, 0, (uint)Width, (uint)Height, PixelFormat.Rgba, PixelType.UnsignedByte, p);
            else if (Format == VolumeFormat.R32f)
                gl.ReadPixels(0, 0, (uint)Width, (uint)Height, PixelFormat.Red, PixelType.Float, p);
            else
                gl.ReadPixels(0, 0, (uint)Width, (uint)Height, PixelFormat.Rgba, PixelType.Float, p);
        }
        saved.Restore(gl);
        return data;
    }

    private TextureOptions Options() => new() { Srgb = false, Smooth = _smooth, Mipmaps = false, Anisotropy = 1, Wrap = _wrap, WrapT = _wrap, WrapR = _wrap };
    private void ApplySampling()
    {
        FullscreenPass.ForgetBindings();
        Texture.ApplySampling(Options());
    }

    public void Dispose()
    {
        _frag?.Dispose();
        if (_fbo != 0)
            Gfx.Ctx.DeleteFramebuffer(_fbo);
        if (Gfx.Rhi is { } rhi)
        {
            if (_pipe != null)
                rhi.Bury(_pipe);
            if (_ubuf != null)
                rhi.Bury(_ubuf);
        }
        Texture.Dispose();
    }
}
