using System.Numerics;
using System.Runtime.InteropServices;
using BdvEngine.Rhi;

namespace BdvEngine;

// [bounce] The world around the camera as voxels that hold the light each surface sends out, and a grid of probes that
// gather it (docs/native/postfx2.md §9). Every frame, after the opaque world is drawn:
//   1. see     a subset of the screen's pixels adds its colour to the voxel its surface is in;
//   2. keep    each voxel takes the mean of what was seen; one not seen fades slowly, one the camera looks through is
//              emptied;
//   3. gather  a quarter of the probes march rays through the voxels and blend what they hit into their stored light.
// The next frame's surfaces read the probes. They are lit by bounced light themselves when they are seen again, so
// light travels on, bounce after bounce.
// Voxels live at (world voxel mod grid size) and carry the voxel they belong to: moving the camera copies nothing.

/// <summary>[bounce] Runs <see cref="BouncedLightSettings"/> for one pipeline (WebGPU compute).</summary>
internal sealed class BounceVolume : IDisposable
{
    private const int VoxelsPerProbe = 2;
    private const int WordsPerSample = 8;
    private const int SeenPixels = 60_000;

    [StructLayout(LayoutKind.Sequential)]
    private struct Params
    {
        /// <summary>The camera the depth was drawn with, and its inverse.</summary>
        public Matrix4x4 InverseViewProjection;
        public Matrix4x4 ViewProjection;
        /// <summary>Projection terms that turn a depth value into a view distance.</summary>
        public Vector4 DepthTerms;
        /// <summary>Voxel size, voxels across, voxels high, memory lost this frame.</summary>
        public Vector4 Grid;
        /// <summary>First voxel of the area (world voxel numbers), pixel step.</summary>
        public Int4 First;
        /// <summary>First probe of the area (world probe numbers), rays per probe.</summary>
        public Int4 FirstProbe;
        /// <summary>First probe minus last time's, 1 while the stored probes are valid.</summary>
        public Int4 Moved;
        /// <summary>Whose turn it is, turns, pixel offset x, y.</summary>
        public Int4 Turn;
        /// <summary>Screen size, brightest radiance, weight of a new measurement.</summary>
        public Vector4 Screen;
        /// <summary>Shift of the ray pattern (two numbers); the rest unused.</summary>
        public Vector4 Pattern;
    }

    private readonly record struct Int4(int X, int Y, int Z, int W);

    private readonly ComputeUniforms<Params> _uniforms = new("bounce.params");
    private readonly BindGroupEntry[] _seeEntries = new BindGroupEntry[5];
    private readonly BindGroupEntry[] _keepEntries = new BindGroupEntry[5];
    private readonly BindGroupEntry[] _gatherEntries = new BindGroupEntry[5];
    private ComputeProgram? _see;
    private ComputeProgram? _keep;
    private ComputeProgram? _gather;
    private GpuBuffer? _voxels;
    private GpuBuffer? _samples;
    private Texture? _probesA;
    private Texture? _probesB;
    private bool _flip;
    private bool _probesValid;
    private Int4 _lastFirstProbe;
    private float _voxelSize;
    private int _across;
    private int _frame;

    private int High => _across / 2;
    private int ProbesAcross => _across / VoxelsPerProbe;
    private int ProbesHigh => High / VoxelsPerProbe;
    private Texture Probes => _flip ? _probesB! : _probesA!;
    private Texture LastProbes => _flip ? _probesA! : _probesB!;

    internal static bool Supported => ComputeProgram.Supported;

    /// <summary>After the opaque world: <see cref="SceneTextures"/> holds its colour and depth. The result is what the
    /// next frame's surfaces read.</summary>
    internal bool Run(BouncedLightSettings settings, Camera camera, in Matrix4x4 viewProjection, int width, int height,
        float seconds)
    {
        int across = settings.Resolution >= 96 ? 128 : settings.Resolution >= 48 ? 64 : 32;
        float voxelSize = MathF.Max(settings.Range, 1f) / across;
        if (!Matrix4x4.Invert(viewProjection, out var inverse) || !Prepare(across, voxelSize))
            return false;
        settings.Bytes = (long)_across * High * _across * (16 + WordsPerSample * 4)
            + 2L * ProbesAcross * ProbesHigh * 4 * ProbesAcross * 8;

        float spacing = voxelSize * VoxelsPerProbe;
        var centre = (settings.Center ?? camera.Position) / spacing;
        var firstProbe = new Int4(
            (int)MathF.Floor(centre.X) - ProbesAcross / 2,
            (int)MathF.Floor(centre.Y) - ProbesHigh / 2,
            (int)MathF.Floor(centre.Z) - ProbesAcross / 2,
            Math.Clamp(settings.Rays, 8, 128));
        int turns = Math.Clamp(settings.Turns, 1, 8);
        int step = Math.Max(1, (int)MathF.Ceiling(MathF.Sqrt(width * (float)height / SeenPixels)));
        int round = _frame / turns;
        _flip = !_flip;
        var parameters = new Params
        {
            InverseViewProjection = inverse,
            ViewProjection = viewProjection,
            DepthTerms = SceneTextures.DepthProj,
            Grid = new Vector4(voxelSize, _across, High, seconds / MathF.Max(settings.Memory, 0.1f)),
            First = new Int4(firstProbe.X * VoxelsPerProbe, firstProbe.Y * VoxelsPerProbe,
                firstProbe.Z * VoxelsPerProbe, step),
            FirstProbe = firstProbe,
            Moved = new Int4(firstProbe.X - _lastFirstProbe.X, firstProbe.Y - _lastFirstProbe.Y,
                firstProbe.Z - _lastFirstProbe.Z, _probesValid ? 1 : 0),
            Turn = new Int4(_frame % turns, turns, (int)(Fraction(_frame * 0.7549) * step),
                (int)(Fraction(_frame * 0.5698) * step)),
            Screen = new Vector4(width, height, settings.MaxRadiance, settings.Response),
            Pattern = new Vector4((float)Fraction(round * 0.7549), (float)Fraction(round * 0.5698), 0, 0),
        };
        _uniforms.Upload(parameters);
        if (!Dispatch(width, height, step))
            return false;
        _lastFirstProbe = firstProbe;
        _probesValid = true;
        _frame++;

        // a probe stands in the middle of the first voxel of its block
        var origin = (new Vector3(firstProbe.X, firstProbe.Y, firstProbe.Z) * VoxelsPerProbe
            + new Vector3(0.5f)) * voxelSize;
        BouncedLight.Use(Probes,
            new Vector4(1, settings.Intensity, spacing * 0.6f, settings.AmbientFromSky),
            new Vector4(origin, 1f / spacing),
            new Vector4(ProbesAcross, ProbesHigh, ProbesAcross, 0));
        return true;
    }

    private static double Fraction(double value) => value - Math.Floor(value);

    private bool Prepare(int across, float voxelSize)
    {
        if (!Supported)
            return false;
        _see ??= new ComputeProgram("bounce.see", Head + SeeGlsl,
            PostTex.Ubo(0), PostTex.Ssbo(1, readOnly: false),
            PostTex.Tex2D(2, TextureSampleType.UnfilterableFloat),
                PostTex.Tex2D(3, TextureSampleType.UnfilterableFloat),
            PostTex.Samp(4, filtering: false));
        _keep ??= new ComputeProgram("bounce.keep", Head + KeepGlsl,
            PostTex.Ubo(0), PostTex.Ssbo(1, readOnly: false), PostTex.Ssbo(2, readOnly: false),
            PostTex.Tex2D(3, TextureSampleType.UnfilterableFloat), PostTex.Samp(4, filtering: false));
        _gather ??= new ComputeProgram("bounce.gather", Head + GatherGlsl,
            PostTex.Ubo(0), PostTex.Ssbo(1, readOnly: true),
            PostTex.Tex3D(2, TextureSampleType.UnfilterableFloat), PostTex.Samp(3, filtering: false),
            PostTex.Image(4, GpuFormat.Rgba16Float, TextureDimension.D3));
        if (!_see.Ok || !_keep.Ok || !_gather.Ok)
            return false;
        if (_voxels != null && _across == across && _voxelSize == voxelSize)
            return true;
        Release();
        _across = across;
        _voxelSize = voxelSize;
        ulong count = (ulong)(_across * High * _across);
        var device = Gfx.Rhi!.Device;
        _voxels = device.CreateBuffer(new BufferDesc(count * 16, BufferUsage.Storage | BufferUsage.CopyDst,
            "bounce.voxels"));
        _samples = device.CreateBuffer(new BufferDesc(count * WordsPerSample * 4,
            BufferUsage.Storage | BufferUsage.CopyDst,
            "bounce.samples"));
        _probesA = PostTex.Volume("bounce.probes.a", ProbesAcross, ProbesHigh * 4, ProbesAcross);
        _probesB = PostTex.Volume("bounce.probes.b", ProbesAcross, ProbesHigh * 4, ProbesAcross);
        _probesValid = false;
        return true;
    }

    private bool Dispatch(int width, int height, int step)
    {
        var rhi = Gfx.Rhi!;
        var color = rhi.TextureOf(SceneTextures.ColorName);
        var depth = rhi.TextureOf(SceneTextures.DepthName);
        var probes = rhi.TextureOf(Probes.GlHandle);
        var lastProbes = rhi.TextureOf(LastProbes.GlHandle);
        if (color == null || depth == null || probes == null || lastProbes == null)
            return false;
        _seeEntries[0] = BindGroupEntry.Buf(0, _uniforms.Buffer);
        _seeEntries[1] = BindGroupEntry.Buf(1, _samples!);
        _seeEntries[2] = BindGroupEntry.Tex(2, color.View);
        _seeEntries[3] = BindGroupEntry.Tex(3, depth.View);
        _seeEntries[4] = BindGroupEntry.Samp(4, PostTex.PointClamp);
        _keepEntries[0] = BindGroupEntry.Buf(0, _uniforms.Buffer);
        _keepEntries[1] = BindGroupEntry.Buf(1, _voxels!);
        _keepEntries[2] = BindGroupEntry.Buf(2, _samples!);
        _keepEntries[3] = BindGroupEntry.Tex(3, depth.View);
        _keepEntries[4] = BindGroupEntry.Samp(4, PostTex.PointClamp);
        _gatherEntries[0] = BindGroupEntry.Buf(0, _uniforms.Buffer);
        _gatherEntries[1] = BindGroupEntry.Buf(1, _voxels!);
        _gatherEntries[2] = BindGroupEntry.Tex(2, lastProbes.View);
        _gatherEntries[3] = BindGroupEntry.Samp(3, PostTex.PointClamp);
        _gatherEntries[4] = BindGroupEntry.Tex(4, probes.View);
        var see = _see!.Group(_seeEntries);
        var keep = _keep!.Group(_keepEntries);
        var gather = _gather!.Group(_gatherEntries);
        rhi.MarkTextureUsed(SceneTextures.ColorName);
        rhi.MarkTextureUsed(SceneTextures.DepthName);
        rhi.MarkTextureUsed(Probes.GlHandle);
        rhi.MarkTextureUsed(LastProbes.GlHandle);

        var pass = rhi.BeginComputePass("bounced light");
        pass.SetPipeline(_see.Pipeline);
        pass.SetBindGroup(0, see);
        pass.Dispatch((width / step + 8) / 8, (height / step + 8) / 8);
        pass.SetPipeline(_keep.Pipeline);
        pass.SetBindGroup(0, keep);
        pass.Dispatch(_across / 4, High / 4, _across / 4);
        pass.SetPipeline(_gather.Pipeline);
        pass.SetBindGroup(0, gather);
        pass.Dispatch(ProbesAcross / 4, ProbesHigh / 4, ProbesAcross / 4);
        pass.End();
        return true;
    }

    /// <summary>The probes start over (a level was loaded, the camera was moved elsewhere).</summary>
    internal void Reset() => _probesValid = false;

    private void Release()
    {
        _see?.ForgetGroups();
        _keep?.ForgetGroups();
        _gather?.ForgetGroups();
        if (Gfx.Rhi is { } rhi)
        {
            if (_voxels != null)
                rhi.Bury(_voxels);
            if (_samples != null)
                rhi.Bury(_samples);
        }
        _voxels = null;
        _samples = null;
        _probesA?.Dispose();
        _probesB?.Dispose();
        _probesA = null;
        _probesB = null;
    }

    public void Dispose()
    {
        Release();
        _see?.Dispose();
        _keep?.Dispose();
        _gather?.Dispose();
        _uniforms.Dispose();
        _see = null;
        _keep = null;
        _gather = null;
    }

    // ── GLSL ──
    // A voxel is four words: radiance r and g, radiance b and memory (half floats; memory 0 = empty), the normal of its
    // surface, and which world voxel it is. A sample is eight: r, g, b, count, the normal's sum (three signed), unused.

    private const string Head = @"#version 450
layout(std140, set = 0, binding = 0) uniform BounceParams {
    mat4 inverseVP;
    mat4 viewProj;
    vec4 depthTerms;
    vec4 grid;
    ivec4 first;
    ivec4 firstProbe;
    ivec4 moved;
    ivec4 turn;
    vec4 screen;
    vec4 pattern;
};
int slotOf(ivec3 voxel) {
    ivec3 size = ivec3(int(grid.y), int(grid.z), int(grid.y));
    ivec3 at = voxel & (size - 1);
    return at.x + size.x * (at.y + size.y * at.z);
}
bool inArea(ivec3 voxel) {
    ivec3 at = voxel - first.xyz;
    return all(greaterThanEqual(at, ivec3(0))) && all(lessThan(at, ivec3(int(grid.y), int(grid.z), int(grid.y))));
}
uint nameOf(ivec3 voxel) {
    uvec3 low = uvec3(voxel & ivec3(1023));
    return low.x | (low.y << 10) | (low.z << 20) | 0x40000000u;
}
float viewDistance(float depth) {
    float n = depth * 2.0 - 1.0;
    return -(depthTerms.y - n * depthTerms.w) / (n * depthTerms.z - depthTerms.x);
}
";

    private const string SeeGlsl = @"
layout(local_size_x = 8, local_size_y = 8) in;
layout(std430, set = 0, binding = 1) buffer Samples { uint samples[]; };
layout(set = 0, binding = 2) uniform texture2D colorTex;
layout(set = 0, binding = 3) uniform texture2D depthTex;
layout(set = 0, binding = 4) uniform sampler pointClamp;
float depthAt(ivec2 pixel) { return texelFetch(sampler2D(depthTex, pointClamp),
    clamp(pixel, ivec2(0), ivec2(screen.xy) - 1), 0).r; }
vec3 placeOf(ivec2 pixel, float depth) {
    vec4 p = inverseVP * vec4((vec2(pixel) + 0.5) / screen.xy * 2.0 - 1.0, depth * 2.0 - 1.0, 1.0);
    return p.xyz / p.w;
}
void main() {
    ivec2 pixel = ivec2(gl_GlobalInvocationID.xy) * first.w + turn.zw;
    if (any(greaterThanEqual(pixel, ivec2(screen.xy)))) return;
    float depth = depthAt(pixel);
    if (depth >= 1.0) return;
    vec3 place = placeOf(pixel, depth);
    // the surface's direction, from the nearer neighbour on each side
    float left = depthAt(pixel - ivec2(1, 0)), right = depthAt(pixel + ivec2(1, 0));
    float down = depthAt(pixel - ivec2(0, 1)), up = depthAt(pixel + ivec2(0, 1));
    vec3 alongX = abs(right - depth) < abs(left - depth) ? placeOf(pixel + ivec2(1, 0), right) - place
        : place - placeOf(pixel - ivec2(1, 0), left);
    vec3 alongY = abs(up - depth) < abs(down - depth) ? placeOf(pixel + ivec2(0, 1), up) - place
        : place - placeOf(pixel - ivec2(0, 1), down);
    vec3 normal = cross(alongX, alongY);
    float size = length(normal);
    if (!(size > 0.0)) return;
    normal /= size;
    if (dot(normal, placeOf(pixel, 0.0) - place) < 0.0) normal = -normal;
    // a wall that lies on the border of two voxels always belongs to the one behind its surface
    ivec3 voxel = ivec3(floor(place / grid.x - normal * 0.25));
    if (!inArea(voxel)) return;
    vec3 light = clamp(texelFetch(sampler2D(colorTex, pointClamp), pixel, 0).rgb, vec3(0.0), vec3(screen.z));
    int at = slotOf(voxel) * 8;
    atomicAdd(samples[at], uint(light.r * 256.0 + 0.5));
    atomicAdd(samples[at + 1], uint(light.g * 256.0 + 0.5));
    atomicAdd(samples[at + 2], uint(light.b * 256.0 + 0.5));
    atomicAdd(samples[at + 3], 1u);
    atomicAdd(samples[at + 4], uint(int(normal.x * 127.0)));
    atomicAdd(samples[at + 5], uint(int(normal.y * 127.0)));
    atomicAdd(samples[at + 6], uint(int(normal.z * 127.0)));
}";

    private const string KeepGlsl = @"
layout(local_size_x = 4, local_size_y = 4, local_size_z = 4) in;
layout(std430, set = 0, binding = 1) buffer Voxels { uvec4 voxels[]; };
layout(std430, set = 0, binding = 2) buffer Samples { uint samples[]; };
layout(set = 0, binding = 3) uniform texture2D depthTex;
layout(set = 0, binding = 4) uniform sampler pointClamp;
void main() {
    ivec3 voxel = first.xyz + ivec3(gl_GlobalInvocationID);
    int slot = slotOf(voxel);
    int at = slot * 8;
    uint name = nameOf(voxel);
    uvec4 old = voxels[slot];
    vec3 light = vec3(0.0), normal = vec3(0.0);
    float memory = 0.0;
    if (old.w == name) {
        vec2 packed = unpackHalf2x16(old.y);
        light = vec3(unpackHalf2x16(old.x), packed.x);
        memory = packed.y;
        normal = unpackSnorm4x8(old.z).xyz;
    }
    uint count = samples[at + 3];
    if (count > 0u) {
        float share = 1.0 / float(count);
        vec3 seen = vec3(samples[at], samples[at + 1], samples[at + 2]) * (share / 256.0);
        vec3 facing = vec3(int(samples[at + 4]), int(samples[at + 5]), int(samples[at + 6])) * (share / 127.0);
        float weight = memory > 0.0 ? 0.3 : 1.0;
        light = mix(light, seen, weight);
        normal = mix(normal, facing, weight);
        memory = 1.0;
        for (int i = 0; i < 8; i++) samples[at + i] = 0u;
    } else if (memory > 0.0) {
        memory -= grid.w;
        // the camera looks through it: what stood here has left
        vec4 clip = viewProj * vec4((vec3(voxel) + 0.5) * grid.x, 1.0);
        if (clip.w > 0.0 && all(lessThan(abs(clip.xy), vec2(clip.w)))) {
            ivec2 pixel = ivec2((clip.xy / clip.w * 0.5 + 0.5) * screen.xy);
            float scene = viewDistance(texelFetch(sampler2D(depthTex, pointClamp), pixel, 0).r);
            if (scene > clip.w + grid.x * 1.5) memory -= 0.2;
        }
    }
    if (memory <= 0.0) voxels[slot] = uvec4(0u);
    else voxels[slot] = uvec4(packHalf2x16(light.rg), packHalf2x16(vec2(light.b, memory)),
        packSnorm4x8(vec4(normal, 0.0)), name);
}";

    private const string GatherGlsl = @"
layout(local_size_x = 4, local_size_y = 4, local_size_z = 4) in;
layout(std430, set = 0, binding = 1) readonly buffer Voxels { uvec4 voxels[]; };
layout(set = 0, binding = 2) uniform texture3D lastTex;
layout(set = 0, binding = 3) uniform sampler pointClamp;
layout(set = 0, binding = 4, rgba16f) uniform writeonly image3D outTex;
vec4 lastOf(ivec3 probe) { return texelFetch(sampler3D(lastTex, pointClamp), probe, 0); }
bool filled(ivec3 voxel, out uvec4 found) {
    found = voxels[slotOf(voxel)];
    return found.w == nameOf(voxel);
}
// what a ray meets: its light, and 1 = a surface's front, 2 = its back, 0 = nothing up to the area's edge
vec4 march(vec3 from, vec3 direction) {
    ivec3 voxel = ivec3(floor(from));
    ivec3 way = ivec3(sign(direction));
    vec3 perVoxel = 1.0 / max(abs(direction), vec3(1e-5));
    vec3 next = (vec3(way) * (floor(from) - from + 0.5) + 0.5) * perVoxel;
    for (int i = 0; i < 160; i++) {
        bvec3 nearest = lessThanEqual(next, min(next.yzx, next.zxy));
        if (nearest.x) { voxel.x += way.x; next.x += perVoxel.x; }
        else if (nearest.y) { voxel.y += way.y; next.y += perVoxel.y; }
        else { voxel.z += way.z; next.z += perVoxel.z; }
        if (!inArea(voxel)) break;
        uvec4 found;
        if (!filled(voxel, found)) continue;
        vec2 packed = unpackHalf2x16(found.y);
        vec3 normal = unpackSnorm4x8(found.z).xyz;
        // the normals of a corner or a bush cancel out: such a voxel shines both ways
        float facing = dot(normal, direction);
        if (facing > 0.25) return vec4(0.0, 0.0, 0.0, 2.0);
        return vec4(vec3(unpackHalf2x16(found.x), packed.x) * smoothstep(0.0, 0.5, packed.y), 1.0);
    }
    return vec4(0.0);
}
void main() {
    ivec3 count = ivec3(int(grid.y), int(grid.z), int(grid.y)) / 2;
    ivec3 at = ivec3(gl_GlobalInvocationID);
    ivec3 probe = firstProbe.xyz + at;
    ivec3 before = at + moved.xyz;
    bool known = moved.w == 1 && all(greaterThanEqual(before, ivec3(0))) && all(lessThan(before, count));
    ivec3 layer = ivec3(0, count.y, 0);
    vec4 mean = vec4(0.0), alongX = vec4(0.0), alongY = vec4(0.0), alongZ = vec4(0.0);
    if (known) {
        mean = lastOf(before);
        alongX = lastOf(before + layer);
        alongY = lastOf(before + layer * 2);
        alongZ = lastOf(before + layer * 3);
    }
    int mine = (probe.x + probe.y * 3 + probe.z * 5) % turn.y;
    if (mine < 0) mine += turn.y;
    if (!known || mine == turn.x) {
        vec3 from = vec3(probe * 2) + 0.5;
        uvec4 own;
        vec4 newMean = vec4(0.0), newX = vec4(0.0), newY = vec4(0.0), newZ = vec4(0.0);
        if (!filled(probe * 2, own)) {
            int rays = firstProbe.w;
            float share = 1.0 / float(rays), backs = 0.0;
            for (int i = 0; i < rays; i++) {
                float z = 1.0 - 2.0 * (float(i) + pattern.x) * share;
                float angle = 6.2831853 * fract(float(i) * 0.61803399 + pattern.y);
                vec3 direction = vec3(vec2(cos(angle), sin(angle)) * sqrt(max(1.0 - z * z, 0.0)), z);
                vec4 met = march(from, direction);
                backs += met.a > 1.5 ? 1.0 : 0.0;
                newMean.rgb += met.rgb;
                newX.rgb += met.rgb * direction.x;
                newY.rgb += met.rgb * direction.y;
                newZ.rgb += met.rgb * direction.z;
                newX.a += met.a < 0.5 ? 1.0 : 0.0;
            }
            // the mean and twice the slope: the light on a surface facing n, divided by pi, is mean + slope . n
            newMean.rgb *= share;
            newX *= vec4(vec3(2.0 * share), share);
            newY.rgb *= 2.0 * share;
            newZ.rgb *= 2.0 * share;
            newMean.a = 1.0;
            // it sees the back of many surfaces: it is inside a wall or under the floor
            if (backs * share > 0.35) { newMean = vec4(0.0); newX = newY = newZ = vec4(0.0); }
        }
        if (newMean.a < 0.5) {
            // inside a wall: a faint copy of its open neighbours, for the corners where every probe is inside one
            vec4 sum = vec4(0.0), sumX = vec4(0.0), sumY = vec4(0.0), sumZ = vec4(0.0);
            for (int i = 0; i < 27; i++) {
                ivec3 beside = before + ivec3(i % 3, (i / 3) % 3, i / 9) - 1;
                if (moved.w == 0 || any(lessThan(beside, ivec3(0))) || any(greaterThanEqual(beside, count))) continue;
                vec4 theirs = lastOf(beside);
                if (theirs.a < 0.5) continue;
                sum += theirs;
                sumX += lastOf(beside + layer);
                sumY += lastOf(beside + layer * 2);
                sumZ += lastOf(beside + layer * 3);
            }
            float share = sum.a > 0.0 ? 0.03 / sum.a : 0.0;
            newMean = sum * share;
            newX = sumX * share;
            newY = sumY * share;
            newZ = sumZ * share;
        }
        float weight = 1.0;
        if (mean.a > 0.5 && newMean.a > 0.5) {
            // measurements scatter around the truth; several in a row on the same side of it mean that
            // the light changed
            float was = dot(mean.rgb, vec3(0.333)), now = dot(newMean.rgb, vec3(0.333));
            float trend = mix(alongY.a, (now - was) / max(max(now, was), 1e-5), 0.3);
            weight = mix(screen.w, max(screen.w, 0.6), smoothstep(0.12, 0.6, abs(trend)));
            alongY.a = newY.a = trend;
        }
        mean = mix(mean, newMean, weight);
        alongX = mix(alongX, newX, weight);
        alongY = mix(alongY, newY, weight);
        alongZ = mix(alongZ, newZ, weight);
    }
    imageStore(outTex, at, mean);
    imageStore(outTex, at + layer, alongX);
    imageStore(outTex, at + layer * 2, alongY);
    imageStore(outTex, at + layer * 3, alongZ);
}";
}
