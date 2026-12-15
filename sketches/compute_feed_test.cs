#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// [malleus-vfx] Compute-fed instancing, wide custom-attribute lanes, ShaderGlobals in custom shaders.
//
//   dotnet run sketches/compute_feed_test.cs -- --shot /tmp/feed_cpu.png --mode cpu
//   dotnet run sketches/compute_feed_test.cs -- --shot /tmp/feed_gpu.png --mode gpu
//
// 4096 instanced quads whose state lives in a CPU ring of 9 vec4 per instance (MALLEUS's particle layout):
//   cpu: a Materials.Shader vertex stage reads the 9 lanes as per-instance attributes (the wide static pool: > 5 custom
//        attributes) and evaluates each quad;
//   gpu: a ComputeKernel reads the same ring as a storage buffer, evaluates each quad ONCE and writes a 2-vec4 record
//        into a GPU-written MeshAttributeBuffer that the second material draws from (WebGPU; on GL 4.1 the sketch falls
//        back to cpu and prints compute=False).
// Both paths tint by a ShaderGlobals uniform (uGateTint) declared before the materials: custom shaders must see it.
// The two pictures must match. tools/check_compute.cs measures it on both backends.
using BdvEngine;
using System;
using System.Numerics;
using System.Runtime.InteropServices;

var cli = Environment.GetCommandLineArgs();
string mode = Array.IndexOf(cli, "--mode") is var mi and >= 0 && mi + 1 < cli.Length ? cli[mi + 1] : "cpu";
const int N = 4096, S = 36;
ComputeKernel? kernel = null;

const string Eval = @"
// lanes: a0 base.xyz, phase · a1 offset.xyz, size · a2 scale.xyz, _ · a3 c0.rgb, k0 · a4 c1.rgb, k1 · a5 c2.rgb, k2
//        a6 wobble amp.xyz, freq · a7 bias.xyz, _ · a8 extra.xyz, gain
void feedEval(vec4 a0, vec4 a1, vec4 a2, vec4 a3, vec4 a4, vec4 a5, vec4 a6, vec4 a7, vec4 a8, out vec4 r0, out vec4 r1) {
  vec3 p = a0.xyz + a1.xyz * a2.xyz + a6.xyz * sin(a0.w * a6.w) + a7.xyz * 0.5;
  float size = a1.w * (0.8 + 0.2 * a8.w);
  vec3 c = a3.rgb * a3.a + a4.rgb * a4.a + a5.rgb * a5.a + a8.xyz * 0.1;
  r0 = vec4(p, size); r1 = vec4(c, 1.0);
}";

Sketch.Run(setup: w =>
{
    ShaderGlobals.Declare("uGateTint", new Vector4(1.0f, 0.62f, 0.3f, 1));   // before any program is built
    w.Camera.Perspective(fovDegrees: 50, near: 0.1f, far: 200f);
    w.Camera.Position = new Vector3(0, 30, 34);
    w.Camera.Target = new Vector3(0, 0, 0);
    w.Environment.Sky = new Vector3(0.05f, 0.05f, 0.07f);

    var src = new float[N * S];
    var rng = new Random(1234);
    for (int i = 0; i < N; i++)
    {
        int gx = i % 64, gz = i / 64; var d = src.AsSpan(i * S, S);
        float R() => (float)rng.NextDouble();
        d[0] = (gx - 31.5f) * 0.6f; d[1] = 0; d[2] = (gz - 31.5f) * 0.6f; d[3] = R() * 6.28f;
        d[4] = R() - 0.5f; d[5] = R(); d[6] = R() - 0.5f; d[7] = 0.25f + 0.25f * R();
        d[8] = 0.5f; d[9] = 1; d[10] = 0.5f;
        for (int k = 12; k < 24; k += 4) { float g = R(); d[k] = g; d[k + 1] = g * 0.98f; d[k + 2] = g * 0.96f; d[k + 3] = 0.45f * R(); }   // greys: the global tint decides the hue
        d[24] = 0.2f; d[25] = 0.4f; d[26] = 0.2f; d[27] = 1.5f;
        d[28] = 0.1f; d[29] = 0.2f; d[30] = -0.1f;
        float e = R(); d[32] = e; d[33] = e; d[34] = e; d[35] = R();
    }
    var ring = new MeshAttributeBuffer(src, S);

    const string Frag = @"
in vec4 vC;
void main() { vec2 q = v_uv * 2.0 - 1.0; if (dot(q, q) > 1.0) discard; fragColor = vec4(vC.rgb * uGateTint.rgb, 1.0); }";
    // a unit quad in the XZ plane facing up (the shaders read a_pos.xz)
    Mesh Quad() => new(new float[] { -0.5f, 0, -0.5f, 0, 1, 0, 0, 0, 0.5f, 0, -0.5f, 0, 1, 0, 1, 0, 0.5f, 0, 0.5f, 0, 1, 0, 1, 1, -0.5f, 0, 0.5f, 0, 1, 0, 0, 1 },
                       new ushort[] { 0, 2, 1, 0, 3, 2 }) { InstanceCount = N, FrustumCulled = false };

    bool gpu = mode == "gpu" && ComputeKernel.Supported;
    Mesh mesh = Quad();
    Material mat;
    if (!gpu)
    {
        for (int k = 0; k < 9; k++) mesh.SetAttribute(new MeshAttribute("a" + k, ring, 4, k * 4, divisor: 1));
        mat = Materials.Shader("feed_cpu", Frag, doubleSided: true, vertex: @"
in vec4 a0; in vec4 a1; in vec4 a2; in vec4 a3; in vec4 a4; in vec4 a5; in vec4 a6; in vec4 a7; in vec4 a8;
out vec4 vC;
" + Eval + @"
void main() {
  vec4 r0, r1; feedEval(a0, a1, a2, a3, a4, a5, a6, a7, a8, r0, r1);
  v_uv = a_pos.xz + 0.5; vC = r1;
  emitWorld(r0.xyz + vec3(a_pos.x, 0.0, a_pos.z) * r0.w);
}");
    }
    else
    {
        var outBuf = new MeshAttributeBuffer(N * 8, 8, gpuWritten: true);
        mesh.SetAttribute(new MeshAttribute("r0", outBuf, 4, 0, divisor: 1));
        mesh.SetAttribute(new MeshAttribute("r1", outBuf, 4, 4, divisor: 1));
        mat = Materials.Shader("feed_gpu", Frag, doubleSided: true, vertex: @"
in vec4 r0; in vec4 r1;
out vec4 vC;
void main() { v_uv = a_pos.xz + 0.5; vC = r1; emitWorld(r0.xyz + vec3(a_pos.x, 0.0, a_pos.z) * r0.w); }");
        var k = new ComputeKernel("feed", @"
layout(std140, set = 0, binding = 0) uniform P { vec4 uCount; };
layout(std430, set = 0, binding = 1) readonly buffer Src { vec4 src[]; };
layout(std430, set = 0, binding = 2) buffer Dst { vec4 dst[]; };
" + Eval + @"
void main() {
  uint i = gl_GlobalInvocationID.x; if (float(i) >= uCount.x) return;
  uint b = i * 9u; vec4 r0, r1;
  feedEval(src[b], src[b + 1u], src[b + 2u], src[b + 3u], src[b + 4u], src[b + 5u], src[b + 6u], src[b + 7u], src[b + 8u], r0, r1);
  dst[i * 2u] = r0; dst[i * 2u + 1u] = r1;
}", (0, ComputeBinding.Uniform), (1, ComputeBinding.ReadBuffer), (2, ComputeBinding.WriteBuffer));
        k.Bind(1, ring); k.Bind(2, outBuf);
        k.SetUniforms(new Vector4(N, 0, 0, 0));
        kernel = k;
    }
    var node = w.Add(mesh, mat);
    Console.WriteLine($"[feed] mode={mode} compute={gpu} attrs={(gpu ? 2 : 9)} globals={(ShaderGlobals.Active ? "on" : "off")}");
}, update: (w, dt) =>
{
    if (kernel is { } k && !k.Dispatch(N)) Console.WriteLine("[feed] dispatch failed");
});

