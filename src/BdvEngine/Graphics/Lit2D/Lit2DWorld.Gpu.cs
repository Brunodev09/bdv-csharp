// [rr-lit2d] Lit2D GPU resources: programs, instance / light buffer textures, vertex streams, render targets, noise.
using Silk.NET.OpenGL;

namespace BdvEngine.Lit2D;

public sealed partial class Lit2DWorld
{
    private bool _gpuReady;
    private Lit2DProgram _progTerrain = null!;
    private Lit2DProgram _progSprite = null!;
    private Lit2DProgram _progCaster = null!;
    private Lit2DProgram _progOccStatic = null!;
    private Lit2DProgram _progOccDisc = null!;
    private Lit2DProgram _progPolar = null!;
    private Lit2DProgram _progLight = null!;
    private Lit2DProgram _progBlur = null!;
    private Lit2DProgram _progSunField = null!;
    private Lit2DProgram _progParticle = null!;
    private Lit2DProgram _progGrade = null!;
    private Lit2DProgram _progFxaa = null!;
    private Lit2DProgram _progCopy = null!;

    private uint _instBuf;
    private uint _instTex;
    private int _instCapFloats;
    private uint _lightBuf;
    private uint _lightTex;
    private uint _idxBuf;
    private uint _idxVao;
    private int _idxCapFloats;
    private uint _discBuf;
    private uint _discVao;
    private int _discCap;
    private uint _partBuf;
    private uint _partVao;
    private uint _emptyVao;
    private uint _noiseTex;
    private Lit2DTarget? _sunField;
    private Lit2DTarget? _polar;
    private int _occVersion = -1;

    // per view size
    private int _viewW;
    private int _viewH;
    private int _frameW;
    private int _frameH;
    private Lit2DTarget? _scene;
    private Lit2DTarget? _ldr;
    private Lit2DTarget? _occ;
    private Lit2DTarget? _light;
    private Lit2DTarget? _shadow;
    private Lit2DTarget? _shadowTmp;

    /// <summary>Light-frame margin (texels) around the view: lights and casters just off screen still reach
    /// in.</summary>
    private const int Margin = 140;

    private unsafe void EnsureGpu()
    {
        if (_gpuReady)
            return;
        var gl = Gfx.Ctx;
        _progTerrain = new Lit2DProgram("terrain", Lit2DShaders.TerrainVs, Lit2DShaders.TerrainFs);
        _progSprite = new Lit2DProgram("sprite", Lit2DShaders.SpriteVs, Lit2DShaders.SpriteFs);
        _progCaster = new Lit2DProgram("caster", Lit2DShaders.CasterVs, Lit2DShaders.CasterFs);
        _progOccStatic = new Lit2DProgram("occStatic", Lit2DShaders.FrameVs, Lit2DShaders.OccStaticFs);
        _progOccDisc = new Lit2DProgram("occDisc", Lit2DShaders.OccDiscVs, Lit2DShaders.OccDiscFs);
        _progPolar = new Lit2DProgram("polar", Lit2DShaders.FrameVs, Lit2DShaders.PolarFs);
        _progLight = new Lit2DProgram("light", Lit2DShaders.LightVs, Lit2DShaders.LightFs);
        _progBlur = new Lit2DProgram("blur", Lit2DShaders.FrameVs, Lit2DShaders.BlurFs);
        _progSunField = new Lit2DProgram("sunField", Lit2DShaders.FrameVs, Lit2DShaders.SunFieldFs);
        _progParticle = new Lit2DProgram("particle", Lit2DShaders.ParticleVs, Lit2DShaders.ParticleFs);
        _progGrade = new Lit2DProgram("grade", Lit2DShaders.FrameVs, Lit2DShaders.GradeFs);
        _progFxaa = new Lit2DProgram("fxaa", Lit2DShaders.FrameVs, Lit2DShaders.FxaaFs);
        _progCopy = new Lit2DProgram("copy", Lit2DShaders.FrameVs, Lit2DShaders.CopyFs);

        _instBuf = gl.GenBuffer();
        _instTex = gl.GenTexture();
        _lightBuf = gl.GenBuffer();
        _lightTex = gl.GenTexture();
        gl.BindBuffer(BufferTargetARB.TextureBuffer, _lightBuf);
        gl.BufferData(BufferTargetARB.TextureBuffer, (nuint)(MaxLights * 8 * 4), null, BufferUsageARB.DynamicDraw);
        gl.BindTexture(TextureTarget.TextureBuffer, _lightTex);
        gl.TexBuffer(TextureTarget.TextureBuffer, SizedInternalFormat.Rgba32f, _lightBuf);
        gl.BindTexture(TextureTarget.TextureBuffer, 0);
        gl.BindBuffer(BufferTargetARB.TextureBuffer, 0);

        _emptyVao = gl.GenVertexArray();
        _idxBuf = gl.GenBuffer();
        _idxVao = gl.GenVertexArray();
        GrowIndex(8192);
        _discBuf = gl.GenBuffer();
        _discVao = gl.GenVertexArray();
        GrowDiscs(2048);
        _partBuf = gl.GenBuffer();
        _partVao = gl.GenVertexArray();
        gl.BindVertexArray(_partVao);
        gl.BindBuffer(BufferTargetARB.ArrayBuffer, _partBuf);
        gl.BufferData(BufferTargetARB.ArrayBuffer, (nuint)(Particles.Capacity * Particles2D.FloatsPer * 4), null,
            BufferUsageARB.DynamicDraw);
        for (uint a = 0; a < 4; a++)
        {
            gl.EnableVertexAttribArray(a);
            uint stride = Particles2D.FloatsPer * 4;
            gl.VertexAttribPointer(a, 4, VertexAttribPointerType.Float, false, stride, (void*)(a * 16));
            gl.VertexAttribDivisor(a, 1);
        }
        gl.BindVertexArray(0);
        gl.BindBuffer(BufferTargetARB.ArrayBuffer, 0);

        _noiseTex = Lit2DGl.CreateTexture(256, 256, InternalFormat.R8, PixelFormat.Red, PixelType.UnsignedByte,
            Noise256(), nearest: false, repeat: true);
        _polar = new Lit2DTarget(PolarAngles, MaxLights, Lit2DFormat.Rgba16f, nearest: true);
        if (Atlas.Color == null)
            Atlas.Upload();
        if (Terrain.HeightTex == 0)
            Terrain.Upload();
        _gpuReady = true;
    }

    private unsafe void GrowIndex(int floats)
    {
        var gl = Gfx.Ctx;
        _idxCapFloats = floats;
        gl.BindVertexArray(_idxVao);
        gl.BindBuffer(BufferTargetARB.ArrayBuffer, _idxBuf);
        gl.BufferData(BufferTargetARB.ArrayBuffer, (nuint)(floats * 4), null, BufferUsageARB.DynamicDraw);
        gl.EnableVertexAttribArray(0);
        gl.VertexAttribPointer(0, 1, VertexAttribPointerType.Float, false, 4, (void*)0);
        gl.VertexAttribDivisor(0, 1);
        gl.BindVertexArray(0);
        gl.BindBuffer(BufferTargetARB.ArrayBuffer, 0);
    }

    private unsafe void GrowDiscs(int discs)
    {
        var gl = Gfx.Ctx;
        _discCap = discs;
        gl.BindVertexArray(_discVao);
        gl.BindBuffer(BufferTargetARB.ArrayBuffer, _discBuf);
        gl.BufferData(BufferTargetARB.ArrayBuffer, (nuint)(discs * 16), null, BufferUsageARB.DynamicDraw);
        gl.EnableVertexAttribArray(0);
        gl.VertexAttribPointer(0, 4, VertexAttribPointerType.Float, false, 16, (void*)0);
        gl.VertexAttribDivisor(0, 1);
        gl.BindVertexArray(0);
        gl.BindBuffer(BufferTargetARB.ArrayBuffer, 0);
    }

    /// <summary>Uploads the instance stream: the static region when it changed, the dynamic region every
    /// frame.</summary>
    private unsafe void UploadInstances(int staticSlots, int totalSlots, bool staticChanged)
    {
        var gl = Gfx.Ctx;
        gl.BindBuffer(BufferTargetARB.TextureBuffer, _instBuf);
        int floats = Math.Max(totalSlots, 1) * InstFloats;
        if (floats > _instCapFloats)
        {
            _instCapFloats = Math.Max(floats, _instCapFloats * 2);
            gl.BufferData(BufferTargetARB.TextureBuffer, (nuint)(_instCapFloats * 4), null, BufferUsageARB.DynamicDraw);
            gl.BindTexture(TextureTarget.TextureBuffer, _instTex);
            gl.TexBuffer(TextureTarget.TextureBuffer, SizedInternalFormat.Rgba32f, _instBuf);
            gl.BindTexture(TextureTarget.TextureBuffer, 0);
            staticChanged = true;
        }
        fixed (float* p = _inst)
        {
            if (staticChanged && staticSlots > 0)
                gl.BufferSubData(BufferTargetARB.TextureBuffer, 0, (nuint)(staticSlots * InstFloats * 4), p);
            int dyn = totalSlots - staticSlots;
            if (dyn > 0)
            {
                int byteOffset = staticSlots * InstFloats * 4;
                gl.BufferSubData(BufferTargetARB.TextureBuffer, byteOffset, (nuint)(dyn * InstFloats * 4),
                    p + staticSlots * InstFloats);
            }
        }
        gl.BindBuffer(BufferTargetARB.TextureBuffer, 0);
    }

    private void EnsureTargets(int viewW, int viewH)
    {
        if (viewW == _viewW && viewH == _viewH && _scene != null)
            return;
        FreeTargets();
        _viewW = viewW;
        _viewH = viewH;
        _scene = new Lit2DTarget(viewW, viewH, Lit2DFormat.Rgba16f, depth: true);
        _ldr = new Lit2DTarget(viewW, viewH, Lit2DFormat.Rgba8);
        _frameW = (viewW + 1) / 2 + Margin * 2;
        _frameH = (viewH + 1) / 2 + Margin * 2 + 200;
        _occ = new Lit2DTarget(_frameW, _frameH, Lit2DFormat.R16f, nearest: true);
        _light = new Lit2DTarget(_frameW, _frameH, Lit2DFormat.Rgba16f);
        // the sun mask is twice as fine as the light frame: its silhouettes are the picture's main depth cue
        // [rr-lit2d] RGBA: R coverage, G the casters' headroom (raised pixels test it), blurred together
        _shadow = new Lit2DTarget(_frameW * 2, _frameH * 2, Lit2DFormat.Rgba8);
        _shadowTmp = new Lit2DTarget(_frameW * 2, _frameH * 2, Lit2DFormat.Rgba8);
    }

    private void FreeTargets()
    {
        _scene?.Dispose();
        _ldr?.Dispose();
        _occ?.Dispose();
        _light?.Dispose();
        _shadow?.Dispose();
        _shadowTmp?.Dispose();
        _scene = null;
        _viewW = 0;
    }

    private long GpuBytes()
    {
        long bytes = Atlas.GpuBytes + Terrain.GpuBytes + Terrain.PaintedBytes
            + (long)Occluders.Width * Occluders.Height * 2;
        bytes += Terrain.MaterialArray != null ? 512L * 512 * 4 * Terrain2D.Materials * 4 / 3 : 0;
        bytes += (_scene?.Bytes ?? 0) + (_ldr?.Bytes ?? 0) + (_occ?.Bytes ?? 0) + (_light?.Bytes ?? 0);
        bytes += (_shadow?.Bytes ?? 0) * 2 + (_polar?.Bytes ?? 0) + (_sunField?.Bytes ?? 0);
        bytes += _instCapFloats * 4L + _idxCapFloats * 4L + _discCap * 16L + MaxLights * 32L + 256 * 256;
        bytes += Particles.Capacity * Particles2D.FloatsPer * 4L;
        return bytes;
    }

    private void FreeGpu()
    {
        if (!_gpuReady || !Gfx.HasGpu)
            return;
        var gl = Gfx.Ctx;
        foreach (var p in new[] { _progTerrain, _progSprite, _progCaster, _progOccStatic, _progOccDisc, _progPolar,
            _progLight, _progBlur, _progSunField, _progParticle, _progGrade, _progFxaa, _progCopy })
            p.Dispose();
        foreach (uint b in new[] { _instBuf, _lightBuf, _idxBuf, _discBuf, _partBuf })
            gl.DeleteBuffer(b);
        foreach (uint t in new[] { _instTex, _lightTex, _noiseTex })
            gl.DeleteTexture(t);
        foreach (uint v in new[] { _idxVao, _discVao, _partVao, _emptyVao })
            gl.DeleteVertexArray(v);
        _sunField?.Dispose();
        _polar?.Dispose();
        _gpuReady = false;
    }

    // ── tileable value noise: the browser reference's tfbm (ref/lit2d/rng.js), bit-for-bit ──
    private static double Hash2(int x, int y, int seed)
    {
        unchecked
        {
            int h = x * 374761393 + y * 668265263 + seed * 1442695041;
            h = (h ^ (int)((uint)h >> 13)) * 1274126177;
            h ^= (int)((uint)h >> 16);
            return (uint)h / 4294967296.0;
        }
    }

    private static double TileNoise(double x, double y, int period, int seed)
    {
        int xi = (int)Math.Floor(x);
        int yi = (int)Math.Floor(y);
        double fx = x - xi;
        double fy = y - yi;
        fx = fx * fx * (3 - 2 * fx);
        fy = fy * fy * (3 - 2 * fy);
        int Wrap(int v) => ((v % period) + period) % period;
        double a = Hash2(Wrap(xi), Wrap(yi), seed);
        double b = Hash2(Wrap(xi + 1), Wrap(yi), seed);
        double c = Hash2(Wrap(xi), Wrap(yi + 1), seed);
        double d = Hash2(Wrap(xi + 1), Wrap(yi + 1), seed);
        return a + (b - a) * fx + (c - a) * fy + (a - b - c + d) * fx * fy;
    }

    private static byte[] Noise256()
    {
        const int size = 256;
        var noise = new byte[size * size];
        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x < size; x++)
            {
                double sum = 0;
                double amp = 0.5;
                double norm = 0;
                int freq = 1;
                for (int i = 0; i < 4; i++)
                {
                    sum += TileNoise(x / 32.0 * freq, y / 32.0 * freq, size / 32 * freq, 99 + i * 17) * amp;
                    norm += amp;
                    amp *= 0.5;
                    freq *= 2;
                }
                noise[y * size + x] = (byte)Math.Floor(sum / norm * 255 + 0.5);
            }
        }
        return noise;
    }
}
