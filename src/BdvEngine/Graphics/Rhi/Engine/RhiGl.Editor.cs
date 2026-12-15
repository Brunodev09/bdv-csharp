using Silk.NET.OpenGL;

namespace BdvEngine.Rhi;

// [wave 3 editor] What the editor's ImGui renderer (RhiImGui) needs from the GL emulation: ImGui image IDs are GL texture
// names (Texture.GlHandle, the editor's raw thumbnail / viewport textures), drawn with the texture's own sampling state —
// as Silk's GL controller binds a texture with its own parameters (glBindSampler(0, 0)).
public sealed partial class RhiGl
{
    /// <summary>The view + sampler ImGui draws texture <paramref name="name"/> with: a 2D, single-sample, float-sampleable
    /// texture that has storage (false for unknown / deleted names, arrays, cubes, depth, integer formats, shadow
    /// samplers). The view changes when the texture is re-created, the sampler when its parameters change.</summary>
    public bool ImGuiTexture(uint name, out GpuTextureView? view, out GpuSampler? sampler)
    {
        view = null;
        sampler = null;
        var t = Tex(name);
        if (t?.Gpu is not { } g || g.Dimension != TextureDimension.D2 || g.SampleCount != 1)
            return false;
        if (t.Target is not (0 or TextureTarget.Texture2D))
            return false;
        if (FormatInfo.IsDepth(g.Format) || g.Format is GpuFormat.R32Uint or GpuFormat.R32Sint or GpuFormat.Rgba32Uint)
            return false;
        if (!Device.Caps.Float32Filterable && g.Format is GpuFormat.R32Float or GpuFormat.RG32Float or GpuFormat.Rgba32Float)
            return false;
        var s = SamplerFor(t);
        if (s.Desc.Compare != null)
            return false;
        view = g.View;
        sampler = s;
        t.UsedSerial = Serial;   // read by the open encoder (a later TexSubImage in it submits first, as for draws)
        return true;
    }

    /// <summary><see cref="RhiImGui.TextureResolver"/> over this context's texture names.</summary>
    public bool ResolveImGuiTexture(IntPtr id, out GpuTextureView? view, out GpuSampler? sampler)
    {
        long n = (long)id;
        if (n <= 0 || n > uint.MaxValue)
        {
            view = null;
            sampler = null;
            return false;
        }
        return ImGuiTexture((uint)n, out view, out sampler);
    }
}
