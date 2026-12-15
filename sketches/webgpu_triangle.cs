#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// RHI smoke test: the same triangle + uniform-ring quad through either backend.
//   dotnet run sketches/webgpu_triangle.cs -- --backend webgpu --headless --shot /tmp/tri_wgpu.png
//   dotnet run sketches/webgpu_triangle.cs -- --backend gl --headless --shot /tmp/tri_gl.png
// The red triangle sits in the TOP half (GL clip space y > 0) and must come out on top on both backends.
using System.Numerics;
using System.Runtime.InteropServices;
using BdvEngine;
using BdvEngine.Rhi;

var o = RhiHostOptions.FromArgs(args);
o.Width = 320; o.Height = 200;
RhiHost.Run(o, new Tri());

sealed class Tri : IRhiApp
{
    GpuRenderPipeline _pipe = null!;
    GpuBuffer _vb = null!;
    GpuBindGroup[] _groups = null!;
    GpuBindGroupLayout _bgl = null!;
    UniformRing _ring = null!;

    const string Wgsl = BdvEngine.Rhi.WebGpu.WgpuDevice.WgslClip + @"
struct U { tint: vec4<f32>, offset: vec4<f32> };
@group(0) @binding(0) var<uniform> u: U;
struct VO { @builtin(position) pos: vec4<f32>, @location(0) col: vec4<f32> };
@vertex fn vs(@location(0) p: vec2<f32>, @location(1) c: vec4<f32>) -> VO {
    var o: VO; o.pos = bdv_clip(vec4<f32>(p + u.offset.xy, u.offset.z, 1.0)); o.col = c * u.tint; return o;
}
@fragment fn fs(v: VO) -> @location(0) vec4<f32> { return v.col; }";

    const string GlslV = @"#version 410 core
layout(location = 0) in vec2 p; layout(location = 1) in vec4 c;
layout(std140) uniform U { vec4 tint; vec4 offset; };
out vec4 col;
void main() { gl_Position = vec4(p + offset.xy, offset.z, 1.0); col = c * tint; }";
    const string GlslF = @"#version 410 core
in vec4 col; out vec4 fragColor;
void main() { fragColor = col; }";

    public void Init(RhiFrame f)
    {
        var d = f.Device;
        bool gl = d.Backend == GraphicsBackend.Gl;
        var vs = d.CreateShaderModule(new ShaderModuleDesc { Stage = ShaderStage.Vertex, Wgsl = gl ? null : Wgsl, Glsl = GlslV, EntryPoint = "vs", Label = "tri.vs" });
        var fs = d.CreateShaderModule(new ShaderModuleDesc { Stage = ShaderStage.Fragment, Wgsl = gl ? null : Wgsl, Glsl = GlslF, EntryPoint = "fs", Label = "tri.fs" });
        _bgl = d.CreateBindGroupLayout(new BindGroupLayoutDesc { Entries = new[] { BindGroupLayoutEntry.Uniform(0, ShaderStage.Vertex, dynamic: true, minSize: 32, glName: "U") } });
        _pipe = d.CreateRenderPipeline(new RenderPipelineDesc
        {
            Layout = d.CreatePipelineLayout(_bgl), Vertex = vs, Fragment = fs,
            VertexBuffers = new[] { new VertexBufferLayout { Stride = 24, Attributes = new[] { new VertexAttribute(0, VertexFormat.Float32x2, 0), new VertexAttribute(1, VertexFormat.Float32x4, 8) } } },
            ColorTargets = new[] { new ColorTargetState(f.ColorFormat) },
            DepthStencil = new DepthStencilState(f.DepthFormat, true, CompareFunction.Less),
            Cull = CullMode.Back, Label = "tri",
        });
        // CCW triangle in the top half + a CCW quad (two triangles) across the bottom-left.
        float[] v =
        {
            -0.5f, 0.1f, 1, 0, 0, 1,   0.5f, 0.1f, 1, 0, 0, 1,   0f, 0.9f, 1, 0, 0, 1,
            -0.9f, -0.9f, 0, 1, 0, 1,  -0.1f, -0.9f, 0, 1, 0, 1,  -0.1f, -0.1f, 0, 1, 0, 1,
            -0.9f, -0.9f, 0, 1, 0, 1,  -0.1f, -0.1f, 0, 1, 0, 1,  -0.9f, -0.1f, 0, 1, 0, 1,
        };
        _vb = d.CreateBuffer(new BufferDesc((ulong)(v.Length * 4), BufferUsage.Vertex | BufferUsage.CopyDst, "tri.vb"));
        d.WriteBuffer<float>(_vb, 0, v);
        _ring = new UniformRing(d, 1 << 16);
        _groups = _ring.Buffers.Select(b => d.CreateBindGroup(new BindGroupDesc { Layout = _bgl, Entries = new[] { BindGroupEntry.Buf(0, b, 0, 32) } })).ToArray();
    }

    public void Frame(RhiFrame f)
    {
        var d = f.Device;
        uint a = _ring.Push(new Block { Tint = Vector4.One, Offset = new Vector4(0, 0, 0.5f, 0) });
        uint b = _ring.Push(new Block { Tint = new Vector4(0.2f, 0.4f, 1, 1), Offset = new Vector4(1.0f, 0, 0.25f, 0) });   // the quad again, bluish, shifted right, nearer
        var enc = d.CreateCommandEncoder();
        var pass = enc.BeginRenderPass(new RenderPassDesc
        {
            Color = new[] { new ColorAttachment(f.Color.View, LoadAction.Clear, new Vector4(0.1f, 0.1f, 0.12f, 1)) },
            Depth = new DepthAttachment(f.Depth.View),
        });
        pass.SetPipeline(_pipe);
        pass.SetVertexBuffer(0, _vb);
        pass.SetBindGroup(0, _groups[_ring.FrameSlot], a);
        pass.Draw(9);
        pass.SetBindGroup(0, _groups[_ring.FrameSlot], b);
        pass.Draw(6, 1, 3);
        pass.End();
        _ring.Flush();
        d.Submit(enc.Finish());
        if (f.Index == 0)
        {
            var px = d.ReadTexture(f.Color);
            int W = f.Width, H = f.Height;
            Vector4 At(float fx, float fy) { int x = (int)(fx * W), y = (int)(fy * H); int i = (y * W + x) * 4; return new(px[i], px[i + 1], px[i + 2], px[i + 3]); }   // GL rows: fy from the bottom
            Console.WriteLine($"PIXELS top={At(0.5f, 0.75f)} bottomLeft={At(0.25f, 0.25f)} bottomRight={At(0.75f, 0.25f)} clear={At(0.95f, 0.95f)}");
            Console.WriteLine($"ERRORS {d.ErrorCount} {d.LastError}");
        }
        _ring.NextFrame();
    }

    [StructLayout(LayoutKind.Sequential)] struct Block { public Vector4 Tint, Offset; }
}
