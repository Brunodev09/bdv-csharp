namespace BdvEngine.Rhi;

/// <summary>
/// Depth framebuffer blits (glBlitFramebuffer with GL_DEPTH_BUFFER_BIT) on WebGPU: a multisampled depth attachment resolved
/// into a single-sampled one — sample 0, what WebGL's depth resolve keeps (a blit; Chrome on Metal) — or a single-sampled
/// depth copied. A full-screen triangle writes <c>frag_depth</c> from <c>textureLoad</c> of the source (depth formats
/// may differ). three resolves a multisampled target's depth texture this way at the end of every render; before, the
/// renderer drew such a target's scene a second time, single-sampled, only to fill its depth texture (MALLEUS's world
/// pass: half its GPU time). Whole-surface blits of depth-only formats; others are reported and ignored.
/// </summary>
public sealed partial class RhiGl
{
    /// <summary>Depth blits are supported (the renderer resolves multisampled depth with them).</summary>
    public bool SupportsDepthBlit => true;

    private const string DepthBlitVs = @"
@vertex fn vs(@builtin(vertex_index) i: u32) -> @builtin(position) vec4f {
  let p = vec2f(f32((i << 1u) & 2u), f32(i & 2u));
  return vec4f(p * 2.0 - 1.0, 0.0, 1.0);
}";
    private const string DepthBlitFsMs = @"
@group(0) @binding(0) var src: texture_depth_multisampled_2d;
@fragment fn fs(@builtin(position) p: vec4f) -> @builtin(frag_depth) f32 { return textureLoad(src, vec2i(p.xy), 0); }";
    private const string DepthBlitFs = @"
@group(0) @binding(0) var src: texture_depth_2d;
@fragment fn fs(@builtin(position) p: vec4f) -> @builtin(frag_depth) f32 { return textureLoad(src, vec2i(p.xy), 0); }";

    private GpuShaderModule? _dbVs;
    private RenderPassDesc? _dbDesc;
    private readonly Dictionary<bool, (GpuShaderModule fs, GpuBindGroupLayout bgl, GpuPipelineLayout layout)> _dbStage = new();
    private readonly Dictionary<(GpuFormat, bool), GpuRenderPipeline> _dbPipes = new();
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<GpuTextureView, GpuBindGroup> _dbGroups = new();

    private (GpuRenderPipeline pipe, GpuBindGroupLayout bgl) DepthBlitPipeline(GpuFormat dst, bool ms)
    {
        _dbVs ??= Device.CreateShaderModule(new ShaderModuleDesc { Stage = ShaderStage.Vertex, Wgsl = DepthBlitVs, EntryPoint = "vs", Label = "depth-blit.vs" });
        if (!_dbStage.TryGetValue(ms, out var st))
        {
            var fs = Device.CreateShaderModule(new ShaderModuleDesc { Stage = ShaderStage.Fragment, Wgsl = ms ? DepthBlitFsMs : DepthBlitFs, EntryPoint = "fs", Label = "depth-blit.fs" });
            var bgl = Device.CreateBindGroupLayout(new BindGroupLayoutDesc
            {
                Entries = new[] { new BindGroupLayoutEntry { Binding = 0, Visibility = ShaderStage.Fragment, Kind = BindingKind.Texture, SampleType = TextureSampleType.Depth, ViewDimension = TextureDimension.D2, Multisampled = ms } },
                Label = "depth-blit",
            });
            _dbStage[ms] = st = (fs, bgl, Device.CreatePipelineLayout(bgl));
        }
        if (!_dbPipes.TryGetValue((dst, ms), out var pipe))
            _dbPipes[(dst, ms)] = pipe = Device.CreateRenderPipeline(new RenderPipelineDesc
            {
                Layout = st.layout,
                Vertex = _dbVs,
                Fragment = st.fs,
                Cull = CullMode.None,
                Topology = PrimitiveTopology.TriangleList,
                DepthStencil = new DepthStencilState(dst, write: true, cmp: CompareFunction.Always),
                Label = "depth-blit",
            });
        return (pipe, st.bgl);
    }

    /// <summary>The depth part of <see cref="BlitFramebuffer"/>.</summary>
    private void BlitDepth(Target src, Target dst, (int x0, int y0, int x1, int y1) s, (int x0, int y0, int x1, int y1) d)
    {
        var sv = src.Depth;
        var dv = dst.Depth;
        if (sv == null || dv == null)
            return;
        bool whole = s.x0 == 0 && s.y0 == 0 && d.x0 == 0 && d.y0 == 0 && s.x1 == d.x1 && s.y1 == d.y1
                     && s.x1 == sv.Width && s.y1 == sv.Height && dv.Width == sv.Width && dv.Height == sv.Height;
        if (!whole || dv.Texture.SampleCount > 1 || FormatHasStencil(sv.Texture.Format) || FormatHasStencil(dv.Texture.Format))
        {
            WarnOnce("blit-depth", "depth blits other than whole-surface resolves / copies of depth-only formats are not supported on WebGPU: ignored");
            return;
        }
        BreakPass();
        _freshDepth.Remove(dv.Texture);
        dv.Texture.DepthWrites++;   // [wyrdmark-perf-render]
        if (sv.Texture.SampleCount == 1 && sv.Texture.Format == dv.Texture.Format)
            EncoderForPass().CopyTextureToTexture(sv.Texture, dv.Texture, sv.Width, sv.Height, sv.BaseMip, dv.BaseMip, sv.BaseLayer, dv.BaseLayer);
        else
        {
            bool ms = sv.Texture.SampleCount > 1;
            var (pipe, bgl) = DepthBlitPipeline(dv.Texture.Format, ms);
            if (!_dbGroups.TryGetValue(sv, out var bg))
            {
                bg = Device.CreateBindGroup(new BindGroupDesc { Layout = bgl, Entries = new[] { BindGroupEntry.Tex(0, sv) }, Label = "depth-blit" });
                _dbGroups.AddOrUpdate(sv, bg);
            }
            var rpd = Device.Backend == GraphicsBackend.WebGpu ? (_dbDesc ??= new RenderPassDesc { Label = "depth-blit" }) : new RenderPassDesc { Label = "depth-blit" };   // [pipeline] reused
            rpd.Depth = new DepthAttachment(dv, LoadAction.Clear, 1f);
            var pass = EncoderForPass().BeginRenderPass(rpd);
            pass.SetPipeline(pipe);
            pass.SetBindGroup(0, bg, ReadOnlySpan<uint>.Empty);
            pass.Draw(3);
            pass.End();
        }
        foreach (var t in dst.Textures)
        if (t != null)
            t.UsedSerial = Serial;
        foreach (var t in src.Textures)
        if (t != null)
            t.UsedSerial = Serial;
    }

    private static bool FormatHasStencil(GpuFormat f) => f is GpuFormat.Depth24PlusStencil8;
}
