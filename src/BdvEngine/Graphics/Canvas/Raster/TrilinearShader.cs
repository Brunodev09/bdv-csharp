namespace BdvEngine.CanvasRaster;

/// <summary>
/// Skia's <c>SkSamplingOptions(kLinear, SkMipmapMode::kLinear)</c> — what Chrome's software canvas uses for a SHRINKING
/// <c>drawImage</c> with <c>imageSmoothingQuality</c> medium / high: bilinear on mip level floor(L) and floor(L)+1, lerped by
/// fract(L) (<c>mipmap_linear_finish</c>, fma), where L = max(0, log2(1/scale) − 0.5). Per-level sampling is the float
/// <c>bilerp_clamp_8888</c> of <see cref="ImageShader"/>. (Reference: Delvehold art's ChromeSampling — bit-exact vs Chrome 154.)
/// </summary>
internal sealed class TrilinearShader : PaintShader
{
    private readonly PaintShader _upper, _lower;
    private readonly float _w;
    private float[] _tmp = new float[256];

    public TrilinearShader(PaintShader upper, PaintShader lower, float lowerWeight)
    {
        _upper = upper;
        _lower = lower;
        _w = lowerWeight;
    }

    public override void Shade(int x, int y, int count, Span<float> rgba)
    {
        _upper.Shade(x, y, count, rgba);
        if (_tmp.Length < count * 4)
            _tmp = new float[count * 4];
        var lo = _tmp.AsSpan(0, count * 4);
        _lower.Shade(x, y, count, lo);
        float w = _w;
        for (int i = 0; i < count * 4; i++)
            rgba[i] = MathF.FusedMultiplyAdd(lo[i] - rgba[i], w, rgba[i]);
    }
}
