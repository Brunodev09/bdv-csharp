using System.Numerics;
using BdvEngine.Rhi;
using ImGuiNET;

namespace BdvEngine.Dev;

/// <summary>
/// [rewind] The paused frame held on screen (2026-12-11). A game with no hook of its own is paused through the engine's game
/// clock; a three.js / web game draws inside its game tick, so while paused its window would go black under the pins (the
/// Netherreign test). At the pause the back buffer is copied to a texture, and while paused the overlay draws it full-window
/// behind everything else (ImGui's background list), then the banner and the pins on top. Games with a hook (MALLEUS) keep
/// rendering their frozen world themselves.
/// </summary>
public static partial class Rewind
{
    /// <summary>The frozen frame's ImGui texture ID: above every GL texture name (32-bit) and the font atlas's (2^40).</summary>
    internal static readonly IntPtr FrozenId = (IntPtr)(1L << 41);
    private static GpuTexture? _frozenTex;
    private static GpuSampler? _frozenSampler;
    private static bool _freezeWant, _frozenShown;

    /// <summary>End of frame, after a generic pause: copy the frame (the one the pause happened on) into the frozen texture.</summary>
    private static void FreezeFrameTick(RhiGl rhi, GpuTexture bb)
    {
        if (!_freezeWant)
            return;
        _freezeWant = false;
        try
        {
            if (_frozenTex == null || _frozenTex.Width != bb.Width || _frozenTex.Height != bb.Height || _frozenTex.Format != bb.Format)
            {
                _frozenTex?.Dispose();
                _frozenTex = rhi.Device.CreateTexture(TextureDesc.D2(bb.Width, bb.Height, bb.Format, TextureUsage.Sampled | TextureUsage.CopyDst, 1, "rewind frozen frame"));
            }
            _frozenSampler ??= rhi.Device.CreateSampler(SamplerDesc.Linear(AddressMode.ClampToEdge, mips: false));
            rhi.ComputeEncoder().CopyTextureToTexture(bb, _frozenTex, bb.Width, bb.Height);
            _frozenShown = true;
        }
        catch (Exception ex) { Console.WriteLine($"[rewind] could not hold the paused frame: {ex.Message}"); }
    }

    /// <summary>Overlay, while paused with the frame held: the frame, full-window, behind every other ImGui draw. (The back
    /// buffer's rows are stored bottom-up, as the GL-style renderer draws them: the image is sampled flipped.)</summary>
    private static void DrawFrozen(int width, int height)
    {
        if (_frozenShown && _frozenTex != null)
            ImGui.GetBackgroundDrawList().AddImage(FrozenId, Vector2.Zero, new Vector2(width, height), new Vector2(0, 1), new Vector2(1, 0));
    }

    /// <summary>The engine's ImGui texture lookup, before the GL texture names: the frozen frame.</summary>
    internal static bool ResolveImGuiTexture(IntPtr id, out GpuTextureView? view, out GpuSampler? sampler)
    {
        if (id == FrozenId && _frozenTex != null && _frozenSampler != null)
        {
            view = _frozenTex.View;
            sampler = _frozenSampler;
            return true;
        }
        view = null;
        sampler = null;
        return false;
    }
}
