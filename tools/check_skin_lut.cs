#:project GateKit/GateKit.csproj
#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// [malleus-faces] Gate for SkinLut: pre-integrated skin subsurface scattering (Penner) on d'Eon & Luebke's six-Gaussian skin
// diffusion profile — the table MALLEUS's people light their skin with.
//
//   dotnet run tools/check_skin_lut.cs
//
// In process (exact maths, no window):
//   - the profile: each channel's weights sum to 1 (energy), the transmittance through 0 mm is 1 and falls with thickness,
//     red reaching furthest;
//   - flat skin (v → 0) is Lambert: D(θ) = max(cos θ, 0) within 0.01;
//   - energy: ∫ D(θ) dθ over the circle = ∫ max(cos θ, 0) dθ = 2 for every curvature and channel (within 1.5 %);
//   - curved skin (v = 1, a 2 mm radius) wraps light past the terminator, red furthest, blue least, and dims the lit side;
//   - D is monotonic in N·L on every row and channel;
//   - the GLSL transmittance constants are the profile's (2·variance).
using System.Numerics;
using BdvEngine;
using GateKit;

var P = SkinLut.Profile;
{
    var w = Vector3.Zero; foreach (var (_, wt) in P) w += wt;
    Gate.Check("profile weights sum to 1 per channel", MathF.Abs(w.X - 1) < 0.002f && MathF.Abs(w.Y - 1) < 0.002f && MathF.Abs(w.Z - 1) < 0.002f, $"sum {w}");
    var t0 = SkinLut.Transmit(0); var t2 = SkinLut.Transmit(2); var t6 = SkinLut.Transmit(6);
    Gate.Check("transmittance: 1 at 0 mm, falls with thickness, red furthest", MathF.Abs(t0.X - 1) < 0.002f && t2.X < t0.X && t6.X < t2.X && t2.X > t2.Y && t2.Y >= t2.Z - 1e-4f,
               $"0 mm {t0}, 2 mm {t2}, 6 mm {t6}");
}
var lut = SkinLut.Compute();
int W = SkinLut.Width, H = SkinLut.Height;
Vector3 D(int row, int col) { int o = (row * W + col) * 4; return new Vector3(lut[o], lut[o + 1], lut[o + 2]); }
float NoL(int col) => (col + 0.5f) / W * 2 - 1;
{
    // the flattest row is Lambert
    float worst = 0;
    for (int i = 0; i < W; i++) { var d = D(0, i); float l = MathF.Max(NoL(i), 0); worst = MathF.Max(worst, MathF.Max(MathF.Abs(d.X - l), MathF.Max(MathF.Abs(d.Y - l), MathF.Abs(d.Z - l)))); }
    Gate.Check("flat skin is Lambert (row 0)", worst < 0.012f, $"worst |D − max(N·L, 0)| = {worst:F4} (radius {SkinLut.RadiusMm(0.5f / H):F0} mm)");
}
{
    // energy over the circle: ∫ D dθ with θ = acos(N·L) on both sides = 2 ∫_0^π D(θ) dθ
    float worst = 0; string where = "";
    for (int j = 0; j < H; j++)
    {
        var acc = Vector3.Zero; const int S = 2000;
        for (int s = 0; s < S; s++)
        {
            float th = (s + 0.5f) / S * MathF.PI, nol = MathF.Cos(th), u = (nol * 0.5f + 0.5f) * W - 0.5f;
            int c0 = Math.Clamp((int)MathF.Floor(u), 0, W - 1), c1 = Math.Min(W - 1, c0 + 1); float f = Math.Clamp(u - c0, 0, 1);
            acc += Vector3.Lerp(D(j, c0), D(j, c1), f) * (MathF.PI / S);
        }
        acc *= 2;
        float e = MathF.Max(MathF.Abs(acc.X - 2), MathF.Max(MathF.Abs(acc.Y - 2), MathF.Abs(acc.Z - 2))) / 2;
        if (e > worst) { worst = e; where = $"row {j} (r {SkinLut.RadiusMm((j + 0.5f) / H):F1} mm): {acc}"; }
    }
    Gate.Check("energy kept on every curvature (∫ D dθ = 2)", worst < 0.015f, $"worst {worst * 100:F2} % at {where}");
}
{
    int row = H - 1, cB = (int)((-0.2f * 0.5f + 0.5f) * W), cL = (int)((0.9f * 0.5f + 0.5f) * W);
    var back = D(row, cB); var lit = D(row, cL);
    Gate.Check("curved skin wraps light past the terminator, red furthest", back.X > 0.01f && back.X > back.Y * 4 && back.Y >= back.Z, $"N·L −0.2 at 2 mm: {back}");
    Gate.Check("curved skin dims its lit side (light went round)", lit.Y < 0.9f && lit.Y > 0.5f, $"N·L 0.9 at 2 mm: {lit}");
}
{
    bool mono = true; string bad = "";
    for (int j = 0; j < H && mono; j++) for (int i = 1; i < W; i++) { var a = D(j, i - 1); var b = D(j, i); if (b.X < a.X - 1e-4f || b.Y < a.Y - 1e-4f || b.Z < a.Z - 1e-4f) { mono = false; bad = $"row {j} col {i}: {a} → {b}"; break; } }
    Gate.Check("D rises with N·L on every row and channel", mono, bad);
}
{
    bool ok = true; foreach (var (v, _) in P) ok &= SkinLut.Glsl.Contains((2 * v).ToString("0.0###", System.Globalization.CultureInfo.InvariantCulture));
    Gate.Check("GLSL transmittance constants = the profile's 2·variance", ok, "");
}
return Gate.Report("SKIN LUT PASS — profile, Lambert limit, energy, wrap, monotonic, GLSL", "SKIN LUT FAIL");
