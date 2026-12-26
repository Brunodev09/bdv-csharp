namespace BdvEngine;

/// <summary>Unity-style convenience for the 3D path. The mesh shaders always multiply the sampled
/// texel by <c>u_color</c>, so every material needs a texture even for a plain colour. This
/// provides a shared 1×1 white texture and a one-liner for flat-shaded coloured materials — the
/// equivalent of Unity's default material.</summary>
public static class Materials3D
{
    public const string WhiteTexture = "__white3d";
    private static bool _whiteReady;

    /// <summary>Create + register the shared white texture once. Safe to call
    /// repeatedly. Must run after the GL context exists (i.e. from Init onward).</summary>
    /// <summary>The shared 1×1 white texture (created on first use) — the neutral value for any
    /// optional map a shader samples.</summary>
    public static Texture White
    {
        get
        {
            EnsureWhiteTexture();
            return _white!;
        }
    }
    private static Texture? _white;

    public static void EnsureWhiteTexture()
    {
        if (_whiteReady)
            return;
        _whiteReady = true;
        var tex = Texture.CreateBlank(WhiteTexture, 2, 2);
        Span<byte> px = stackalloc byte[2 * 2 * 4];
        px.Fill(255);
        tex.UploadRgba(2, 2, px);
        TextureManager.Register(WhiteTexture, tex);
        TextureManager.Pin(WhiteTexture);   // shared by every untextured material: never released
        _white = tex;
    }

    /// <summary>Register (once) and return the name of a flat-shaded material of
    /// the given colour. Idempotent for a given name, so it is safe to call from
    /// loops that spawn many objects sharing a palette. A material released with its
    /// last user (see <see cref="MaterialManager"/>) is registered again by the next call.</summary>
    public static string Solid(string name, Color color)
    {
        EnsureWhiteTexture();
        if (!MaterialManager.TryPeek(name, out _))
            MaterialManager.Register(new Material(name, WhiteTexture, color));
        MaterialManager.HandOut(name);
        return name;
    }
}
