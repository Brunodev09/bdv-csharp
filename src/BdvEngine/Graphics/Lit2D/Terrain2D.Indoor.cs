// [rr-lit2d] Indoor light: tiles of open (cutaway) interiors that Lit2DEnv.IndoorLight lights.
using Silk.NET.OpenGL;

namespace BdvEngine.Lit2D;

public sealed partial class Terrain2D
{
    private byte[]? _indoor;
    private bool _indoorDirty = true;
    internal uint IndoorTex;

    /// <summary>
    /// [rr-lit2d] How much of <see cref="Lit2DEnv.IndoorLight"/> each tile gets (0 none … 255 all), one byte per tile,
    /// row by row: a game marks the rooms of a house whose roof is off, so sleepers and furniture in a room without a
    /// lamp of its own still read at night, as candlelight would show them. Sampled nearest, so it stops at the tile
    /// edges where the walls stand. Call <see cref="UpdateIndoor"/> after writing.
    /// </summary>
    public byte[] Indoor => _indoor ??= new byte[TilesW * TilesH];

    private byte[]? _covered;
    private byte[]? _indoorPixels;

    /// <summary>
    /// [hallowdeep] How much rock or roof stands over each tile (0 open sky … 255 none of it gets in), one byte per
    /// tile: takes the sun and the sky's ambient away there, so a hall dug into a mountain is dark at noon and lit
    /// only by <see cref="Lit2DEnv.IndoorLight"/> (via <see cref="Indoor"/>) and by lamps. Unused (all zero) unless a
    /// game writes it. Call <see cref="UpdateIndoor"/> after writing.
    /// </summary>
    public byte[] Covered => _covered ??= new byte[TilesW * TilesH];

    /// <summary><see cref="Covered"/> if the game ever wrote it.</summary>
    internal byte[]? CoveredOrNone => _covered;

    /// <summary>[hallowdeep] Blends <see cref="Indoor"/> and <see cref="Covered"/> from tile to tile, so daylight fades into a
    /// roofed place without square edges (default: hard, a room's light stops at its walls). Set before the first frame.</summary>
    public bool SoftIndoor
    {
        get; set;
    }

    /// <summary>The mask's pixels: R = <see cref="Indoor"/>, G = <see cref="Covered"/>.</summary>
    private byte[] IndoorPixels()
    {
        var pixels = _indoorPixels ??= new byte[TilesW * TilesH * 2];
        var indoor = Indoor;
        for (int i = 0; i < indoor.Length; i++)
        {
            pixels[i * 2] = indoor[i];
            pixels[i * 2 + 1] = _covered == null ? (byte)0 : _covered[i];
        }
        return pixels;
    }

    /// <summary>[rr-lit2d] Re-sends <see cref="Indoor"/> before the next frame (25 KB for 160 × 160 tiles).</summary>
    public void UpdateIndoor() => _indoorDirty = true;

    /// <summary>Creates the mask texture on first use (all zero: no interior lit) and re-sends it when it
    /// changed.</summary>
    internal void SyncIndoor()
    {
        if (IndoorTex != 0 && !_indoorDirty)
            return;
        _indoorDirty = false;
        if (IndoorTex == 0)
        {
            IndoorTex = Lit2DGl.CreateTexture(TilesW, TilesH, InternalFormat.RG8, PixelFormat.RG,
                PixelType.UnsignedByte, IndoorPixels(), nearest: !SoftIndoor, repeat: false);
            return;
        }
        Lit2DGl.Update(IndoorTex, TilesW, TilesH, PixelFormat.RG, PixelType.UnsignedByte, IndoorPixels());
    }

    private void FreeIndoor(GfxContext gl)
    {
        if (IndoorTex != 0)
            gl.DeleteTexture(IndoorTex);
        IndoorTex = 0;
        _indoorDirty = true;
    }
}
