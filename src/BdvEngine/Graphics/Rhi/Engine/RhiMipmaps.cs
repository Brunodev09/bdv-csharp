using System.Numerics;
using BdvEngine.Rhi.Shaders;

namespace BdvEngine.Rhi;

/// <summary>[webgpu] Texture blits on the RHI interface alone (no backend code): mip chains by a blit chain (WebGPU has no
/// glGenerateMipmap), scaled framebuffer blits, and scissored clears. Its shaders are GL-style GLSL run through
/// <see cref="GpuGlslProgram"/>, so the same code works on every RHI backend.</summary>
internal sealed class RhiMipmaps : IDisposable
{
    private readonly RhiGl _gl;
    private GpuGlslProgram? _blit, _clear, _clearColor;
    private GpuSampler? _linear, _nearest;

    private const string FullscreenVs = @"#version 410 core
uniform vec4 u_src;
out vec2 v_uv;
void main() {
    vec2 p = vec2(float((gl_VertexID << 1) & 2), float(gl_VertexID & 2));
    v_uv = mix(u_src.xy, u_src.zw, p);
    gl_Position = vec4(p * 2.0 - 1.0, 0.0, 1.0);
}";
    private const string BlitFs = @"#version 410 core
uniform sampler2D u_tex;
in vec2 v_uv;
out vec4 o;
void main() { o = texture(u_tex, v_uv); }";
    private const string ClearFs = @"#version 410 core
uniform vec4 u_color;
uniform float u_depth;
in vec2 v_uv;
out vec4 o;
void main() { o = u_color; gl_FragDepth = u_depth; }";
    // [webgpu] wave 2 three: a target without a depth attachment needs a clear shader that doesn't write depth (WebGPU rejects
    // a pipeline whose fragment stage writes depth when there is no depth attachment)
    private const string ClearColorFs = @"#version 410 core
uniform vec4 u_color;
in vec2 v_uv;
out vec4 o;
void main() { o = u_color; }";

    public RhiMipmaps(RhiGl gl)
    {
        _gl = gl;
    }

    private GpuGlslProgram Blit() => _blit ??= GpuGlslProgram.Create(_gl.Device, "bdv_blit", FullscreenVs, BlitFs);
    private GpuGlslProgram ClearProg() => _clear ??= GpuGlslProgram.Create(_gl.Device, "bdv_clear", FullscreenVs, ClearFs);
    private GpuGlslProgram ClearColorProg() => _clearColor ??= GpuGlslProgram.Create(_gl.Device, "bdv_clear_color", FullscreenVs, ClearColorFs);
    /// <summary>[mrt] Clear programs writing <c>u_color</c> to every one of n colour attachments (WebGPU: a target without a
    /// fragment output takes no writes), with / without depth.</summary>
    private readonly GpuGlslProgram?[] _clearMrt = new GpuGlslProgram?[18];
    private GpuGlslProgram ClearProg(int colors, bool depth)
    {
        if (colors <= 1)
            return depth ? ClearProg() : ClearColorProg();
        colors = Math.Min(colors, 8);
        ref var p = ref _clearMrt[colors * 2 + (depth ? 1 : 0)];
        if (p != null)
            return p;
        var fs = new System.Text.StringBuilder("#version 410 core\nuniform vec4 u_color;\n");
        if (depth)
            fs.Append("uniform float u_depth;\n");
        fs.Append("in vec2 v_uv;\n");
        for (int i = 0; i < colors; i++)
            fs.Append("layout(location = ").Append(i).Append(") out vec4 o").Append(i).Append(";\n");
        fs.Append("void main() {");
        for (int i = 0; i < colors; i++)
            fs.Append(" o").Append(i).Append(" = u_color;");
        if (depth)
            fs.Append(" gl_FragDepth = u_depth;");
        fs.Append(" }");
        return p = GpuGlslProgram.Create(_gl.Device, $"bdv_clear_mrt{colors}{(depth ? "_d" : "")}", FullscreenVs, fs.ToString());
    }
    private GpuSampler Linear => _linear ??= _gl.Device.CreateSampler(SamplerDesc.Linear(AddressMode.ClampToEdge, mips: false));
    private GpuSampler Nearest => _nearest ??= _gl.Device.CreateSampler(SamplerDesc.Nearest(AddressMode.ClampToEdge));

    private readonly Dictionary<(GpuTexture, int, int), GpuTextureView> _views = new();

    private GpuTextureView View(GpuTexture t, int mip, int layer)
    {
        if (_views.TryGetValue((t, mip, layer), out var v) && !v.IsDisposed && !t.IsDisposed)
            return v;
        if (_views.Count > 4096)
        {
            foreach (var o in _views.Values)
                _gl.Bury(o);
            _views.Clear();
        }
        v = t.CreateView(TextureDimension.D2, mip, 1, layer, 1);
        _views[(t, mip, layer)] = v;
        return v;
    }

    /// <summary>Fill mips 1..<paramref name="levels"/>-1 of every layer from mip 0 (a 2×2 box filter: one bilinear tap at
    /// the destination texel's centre). Recorded outside any render pass (submitted in chunks: see RhiGl.EncoderForPass).</summary>
    public void Generate(GpuTexture tex, int levels)
    {
        if (tex.Dimension == TextureDimension.D3)
        {
            _gl.WarnOnce("mip3d", "mipmaps of 3D textures are not generated on WebGPU");
            return;
        }
        if (tex.Dimension == TextureDimension.D2Array && tex.DepthOrLayers > 1 && (tex.Usage & TextureUsage.Storage) != 0 && _gl.Device.Caps.Compute
            && GenerateArray(tex, levels))
            return;   // [malleus-perf2]
        bool float32 = tex.Format is GpuFormat.R32Float or GpuFormat.RG32Float or GpuFormat.Rgba32Float;
        var p = Blit();
        var sampler = float32 && !_gl.Float32Filterable ? Nearest : Linear;
        p.SetUniform("u_src", new Vector4(0, 0, 1, 1));
        int layers = tex.Dimension == TextureDimension.D2 ? 1 : tex.DepthOrLayers;
        for (int layer = 0; layer < layers; layer++)
            for (int m = 1; m < levels; m++)
            {
                var src = View(tex, m - 1, layer);
                var dst = View(tex, m, layer);
                var pass = _gl.EncoderForPass().BeginRenderPass(new RenderPassDesc { Color = new[] { new ColorAttachment(dst, LoadAction.Clear) }, Label = "mip" });
                Draw(pass, p, src, sampler, tex.Format, GpuFormat.Undefined);
                pass.End();
            }
    }

    // ── [malleus-perf2] array mips in compute ──
    // A 2D array's mip chain used to be a render pass per layer and level, each with its own two views and bind group: MALLEUS's
    // tree impostors (two 256-layer arrays) made 3 584 passes and ~4 000 views in one frame, and the GPU memory behind them —
    // 3 GB more IOAccelerator memory than the textures themselves for a second or two — was the loading's footprint peak (8.5 GB).
    // Now one dispatch per level covers every layer (z = layer): two views and one bind group per level. Same filter: the
    // render path's bilinear tap at the destination texel's centre is the mean of the 2×2 source texels (the clamp keeps the
    // odd edge of a non-power-of-two level on its last texel, as the clamped sampler did).
    private const string ArrayMipWgsl = @"
@group(0) @binding(0) var src: texture_2d_array<f32>;
@group(0) @binding(1) var dst: texture_storage_2d_array<FORMAT, write>;
@compute @workgroup_size(8, 8, 1)
fn main(@builtin(global_invocation_id) id: vec3<u32>) {
    let d = textureDimensions(dst);
    if (id.x >= d.x || id.y >= d.y) { return; }
    let l = i32(id.z);
    let sz = vec2<i32>(textureDimensions(src, 0)) - vec2<i32>(1, 1);
    let p = vec2<i32>(id.xy) * 2;
    let c = textureLoad(src, min(p, sz), l, 0) + textureLoad(src, min(p + vec2<i32>(1, 0), sz), l, 0)
          + textureLoad(src, min(p + vec2<i32>(0, 1), sz), l, 0) + textureLoad(src, min(p + vec2<i32>(1, 1), sz), l, 0);
    textureStore(dst, vec2<i32>(id.xy), l, c * 0.25);
}";
    // [wyrdmark-assets] sRGB texels in an rgba8unorm scratch (bytes copied raw from the -srgb texture): decoded, averaged in
    // linear space (WebGL's generateMipmap on SRGB8_ALPHA8), encoded back; alpha stays linear
    private const string ArrayMipSrgbWgsl = @"
@group(0) @binding(0) var src: texture_2d_array<f32>;
@group(0) @binding(1) var dst: texture_storage_2d_array<rgba8unorm, write>;
fn lin(c: vec4<f32>) -> vec4<f32> { return vec4<f32>(select(pow((c.rgb + vec3<f32>(0.055)) / 1.055, vec3<f32>(2.4)), c.rgb / 12.92, c.rgb <= vec3<f32>(0.04045)), c.a); }
fn enc(c: vec3<f32>) -> vec3<f32> { return select(1.055 * pow(c, vec3<f32>(1.0 / 2.4)) - vec3<f32>(0.055), c * 12.92, c <= vec3<f32>(0.0031308)); }
@compute @workgroup_size(8, 8, 1)
fn main(@builtin(global_invocation_id) id: vec3<u32>) {
    let d = textureDimensions(dst);
    if (id.x >= d.x || id.y >= d.y) { return; }
    let l = i32(id.z);
    let sz = vec2<i32>(textureDimensions(src, 0)) - vec2<i32>(1, 1);
    let p = vec2<i32>(id.xy) * 2;
    let c = lin(textureLoad(src, min(p, sz), l, 0)) + lin(textureLoad(src, min(p + vec2<i32>(1, 0), sz), l, 0))
          + lin(textureLoad(src, min(p + vec2<i32>(0, 1), sz), l, 0)) + lin(textureLoad(src, min(p + vec2<i32>(1, 1), sz), l, 0));
    let m = c * 0.25;
    textureStore(dst, vec2<i32>(id.xy), l, vec4<f32>(enc(clamp(m.rgb, vec3<f32>(0.0), vec3<f32>(1.0))), m.a));
}";
    private (GpuComputePipeline Pipe, GpuBindGroupLayout Bgl)? _arrayMipSrgb;
    private readonly Dictionary<GpuFormat, (GpuComputePipeline Pipe, GpuBindGroupLayout Bgl)> _arrayMip = new();

    private static string? WgslFormat(GpuFormat f) => f switch
    {
        GpuFormat.Rgba8Unorm => "rgba8unorm",
        GpuFormat.Rgba16Float => "rgba16float",
        GpuFormat.Rgba32Float => "rgba32float",
        GpuFormat.R32Float => "r32float",
        _ => null,
    };

    /// <summary>[malleus-perf2] (the default; <c>BDV_ARRAY_MIPS=storage</c> skips it) The compute mips of a 2D array without giving
    /// it the storage usage (a shader-writable texture loses Apple GPUs' lossless compression: slower to sample):
    /// level 0 is copied into a scratch storage array, the chain is computed there and levels 1… are copied back (one copy per
    /// level for every layer). The scratch goes once this submission is done.</summary>
    public void GenerateArrayViaScratch(GpuTexture tex, int levels)
    {
        var d = _gl.Device;
        bool srgb = tex.Format == GpuFormat.Rgba8UnormSrgb;   // [wyrdmark-assets] (copy-compatible: formats that differ only in -srgb)
        var scratch = d.CreateTexture(new TextureDesc
        {
            Width = tex.Width,
            Height = tex.Height,
            DepthOrLayers = tex.DepthOrLayers,
            MipLevels = levels,
            Format = srgb ? GpuFormat.Rgba8Unorm : tex.Format,
            Dimension = TextureDimension.D2Array,
            SampleCount = 1,
            Usage = TextureUsage.Sampled | TextureUsage.Storage | TextureUsage.CopySrc | TextureUsage.CopyDst,
            Label = "mip-array-scratch",
        });
        var enc = _gl.EncoderForPass();
        enc.CopyTextureLayers(tex, scratch, tex.Width, tex.Height, 0, 0, tex.DepthOrLayers);
        if (!GenerateArray(scratch, levels, srgb))
        {
            scratch.Dispose();
            Generate(tex, levels);
            return;
        }
        enc = _gl.EncoderForPass();
        for (int lv = 1; lv < levels; lv++)
            enc.CopyTextureLayers(scratch, tex, Math.Max(1, tex.Width >> lv), Math.Max(1, tex.Height >> lv), lv, lv, tex.DepthOrLayers);
        _gl.Bury(scratch);
    }

    private bool GenerateArray(GpuTexture tex, int levels, bool srgb = false)
    {
        var fmt = WgslFormat(tex.Format);
        if (fmt == null || (tex.Format is GpuFormat.Rgba32Float or GpuFormat.R32Float))
            return false;   // (float32 has no filtered tap in the render path either: keep its exact path)
        if (srgb && tex.Format != GpuFormat.Rgba8Unorm)
            return false;
        var d = _gl.Device;
        (GpuComputePipeline Pipe, GpuBindGroupLayout Bgl) k;
        if (srgb ? !_arrayMipSrgb.HasValue : !_arrayMip.ContainsKey(tex.Format))
        {
            var bgl = d.CreateBindGroupLayout(new BindGroupLayoutDesc
            {
                Entries = new[]
                {
                    new BindGroupLayoutEntry { Binding = 0, Visibility = ShaderStage.Compute, Kind = BindingKind.Texture, SampleType = TextureSampleType.Float, ViewDimension = TextureDimension.D2Array },
                    new BindGroupLayoutEntry { Binding = 1, Visibility = ShaderStage.Compute, Kind = BindingKind.StorageTexture, StorageFormat = tex.Format, ViewDimension = TextureDimension.D2Array },
                },
                Label = "mip-array",
            });
            var m = d.CreateShaderModule(new ShaderModuleDesc { Stage = ShaderStage.Compute, Wgsl = srgb ? ArrayMipSrgbWgsl : ArrayMipWgsl.Replace("FORMAT", fmt), EntryPoint = "main", Label = srgb ? "mip-array-srgb" : "mip-array" });
            var pipe = d.CreateComputePipeline(new ComputePipelineDesc { Layout = d.CreatePipelineLayout(bgl), Module = m, Label = "mip-array" });
            if (srgb)
                _arrayMipSrgb = (pipe, bgl);
            else
                _arrayMip[tex.Format] = (pipe, bgl);
        }
        k = srgb ? _arrayMipSrgb!.Value : _arrayMip[tex.Format];
        int layers = tex.DepthOrLayers;
        var enc = _gl.EncoderForPass();
        var pass = enc.BeginComputePass("mip-array");
        pass.SetPipeline(k.Pipe);
        for (int lv = 1; lv < levels; lv++)
        {
            var srcV = tex.CreateView(TextureDimension.D2Array, lv - 1, 1, 0, layers);
            var dstV = tex.CreateView(TextureDimension.D2Array, lv, 1, 0, layers);
            var g = d.CreateBindGroup(new BindGroupDesc { Layout = k.Bgl, Entries = new[] { BindGroupEntry.Tex(0, srcV), BindGroupEntry.Tex(1, dstV) }, Label = "mip-array" });
            pass.SetBindGroup(0, g);
            int w = Math.Max(1, tex.Width >> lv), h = Math.Max(1, tex.Height >> lv);
            pass.Dispatch((w + 7) / 8, (h + 7) / 8, layers);
            _gl.Bury(g);
            _gl.Bury(srcV);
            _gl.Bury(dstV);   // (freed once this submission is done)
        }
        pass.End();
        return true;
    }

    private void Draw(GpuRenderPass pass, GpuGlslProgram p, GpuTextureView src, GpuSampler sampler, GpuFormat color, GpuFormat depth, int writeMask = 0, bool depthWrite = false)
    {
        p.SetTexture("u_tex", src, sampler);
        var pipe = p.Pipeline(new GpuGlslProgram.PipelineState
        {
            Buffers = Array.Empty<VertexBufferLayout>(),
            BuffersKey = "",
            ColorFormats = color == GpuFormat.Undefined ? Array.Empty<GpuFormat>() : new[] { color },
            DepthFormat = depth,
            Cull = CullMode.None,
            DepthWrite = depthWrite,
            DepthCompare = CompareFunction.Always,
            Topology = PrimitiveTopology.TriangleList,
            WriteMask = writeMask,
        });
        pass.SetPipeline(pipe);
        p.Bind(pass, pipe, _gl.Ring, null, 0, _gl.RingFrame);
        pass.Draw(3);
    }

    /// <summary>A scaled colour blit (glBlitFramebuffer): rectangles in pixels, GL convention (y from the bottom).</summary>
    public void Blit(GpuCommandEncoder enc, GpuTextureView src, GpuTextureView dst, (int x0, int y0, int x1, int y1) s, (int x0, int y0, int x1, int y1) d, bool linear)
    {
        var p = Blit();
        float sw = src.Width, sh = src.Height;
        p.SetUniform("u_src", new Vector4(s.x0 / sw, s.y0 / sh, s.x1 / sw, s.y1 / sh));
        var pass = enc.BeginRenderPass(new RenderPassDesc { Color = new[] { new ColorAttachment(dst, LoadAction.Load) }, Label = "blit" });
        int dx = Math.Min(d.x0, d.x1), dy = Math.Min(d.y0, d.y1);
        int dw = Math.Abs(d.x1 - d.x0), dh = Math.Abs(d.y1 - d.y0);
        if (d.x1 < d.x0 || d.y1 < d.y0)
            p.SetUniform("u_src", new Vector4((d.x1 < d.x0 ? s.x1 : s.x0) / sw, (d.y1 < d.y0 ? s.y1 : s.y0) / sh, (d.x1 < d.x0 ? s.x0 : s.x1) / sw, (d.y1 < d.y0 ? s.y0 : s.y1) / sh));
        int x0 = Math.Clamp(dx, 0, dst.Width), y0 = Math.Clamp(dy, 0, dst.Height);
        int x1 = Math.Clamp(dx + dw, 0, dst.Width), y1 = Math.Clamp(dy + dh, 0, dst.Height);
        if (x1 > x0 && y1 > y0)
        {
            pass.SetViewport(dx, dy, dw, dh);
            pass.SetScissor(x0, y0, x1 - x0, y1 - y0);
            Draw(pass, p, src, linear ? Linear : Nearest, dst.Texture.Format, GpuFormat.Undefined);
        }
        pass.End();
    }

    /// <summary>Clear the open pass's scissor rectangle (already set on the pass) to a colour and/or depth.</summary>
    public void ClearQuad(GpuRenderPass pass, RhiGl.Target t, Vector4? color, float? depth, int colorMask)
    {
        var p = ClearProg(t.ColorCount, t.Depth != null);   // [mrt] one output per colour attachment
        p.SetUniform("u_src", new Vector4(0, 0, 1, 1));
        if (color is { } c)
            p.SetUniform("u_color", c);
        if (t.Depth != null)
            p.SetUniform("u_depth", depth ?? 1f);
        pass.SetViewport(0, 0, t.Width, t.Height);
        var pipe = p.Pipeline(new GpuGlslProgram.PipelineState
        {
            Buffers = Array.Empty<VertexBufferLayout>(),
            BuffersKey = "",
            ColorFormats = t.ColorFormats,
            DepthFormat = t.Depth != null ? t.DepthFormat : GpuFormat.Undefined,
            Cull = CullMode.None,
            DepthWrite = depth != null && t.Depth != null,
            DepthCompare = CompareFunction.Always,
            Topology = PrimitiveTopology.TriangleList,
            WriteMask = color != null ? (colorMask == 0 ? 0x10 : colorMask) : 0x10,
            SampleCount = t.SampleCount,   // [wave 3] MSAA targets
        });
        pass.SetPipeline(pipe);
        p.Bind(pass, pipe, _gl.Ring, null, 0, _gl.RingFrame);
        pass.Draw(3);
    }

    public void Dispose()
    {
        _blit?.Dispose();
        _clear?.Dispose();
        _clearColor?.Dispose();
        foreach (var c in _clearMrt)
            c?.Dispose();
        _linear?.Dispose();
        _nearest?.Dispose();
        foreach (var v in _views.Values)
            v.Dispose();
        _views.Clear();
    }
}
