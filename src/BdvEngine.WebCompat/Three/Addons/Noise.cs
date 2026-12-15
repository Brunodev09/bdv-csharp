using System.Reflection;

namespace BdvEngine.Three;

/// <summary>three.js addon <c>SimplexNoise</c> (Stefan Gustavson's simplex noise: <c>noise(x, y)</c>, <c>noise3d</c>,
/// <c>noise4d</c>). The permutation table is drawn from a random source: <c>Math.random</c> (here <see cref="JsMath.random"/>)
/// by default, or a <c>Func&lt;double&gt;</c>, or any object with a public <c>random()</c> method (three's <c>r</c> argument).</summary>
public class SimplexNoise
{
    public readonly int[][] grad3 =
    {
        new[] { 1, 1, 0 }, new[] { -1, 1, 0 }, new[] { 1, -1, 0 }, new[] { -1, -1, 0 },
        new[] { 1, 0, 1 }, new[] { -1, 0, 1 }, new[] { 1, 0, -1 }, new[] { -1, 0, -1 },
        new[] { 0, 1, 1 }, new[] { 0, -1, 1 }, new[] { 0, 1, -1 }, new[] { 0, -1, -1 },
    };
    public readonly int[][] grad4 =
    {
        new[] { 0, 1, 1, 1 }, new[] { 0, 1, 1, -1 }, new[] { 0, 1, -1, 1 }, new[] { 0, 1, -1, -1 },
        new[] { 0, -1, 1, 1 }, new[] { 0, -1, 1, -1 }, new[] { 0, -1, -1, 1 }, new[] { 0, -1, -1, -1 },
        new[] { 1, 0, 1, 1 }, new[] { 1, 0, 1, -1 }, new[] { 1, 0, -1, 1 }, new[] { 1, 0, -1, -1 },
        new[] { -1, 0, 1, 1 }, new[] { -1, 0, 1, -1 }, new[] { -1, 0, -1, 1 }, new[] { -1, 0, -1, -1 },
        new[] { 1, 1, 0, 1 }, new[] { 1, 1, 0, -1 }, new[] { 1, -1, 0, 1 }, new[] { 1, -1, 0, -1 },
        new[] { -1, 1, 0, 1 }, new[] { -1, 1, 0, -1 }, new[] { -1, -1, 0, 1 }, new[] { -1, -1, 0, -1 },
        new[] { 1, 1, 1, 0 }, new[] { 1, 1, -1, 0 }, new[] { 1, -1, 1, 0 }, new[] { 1, -1, -1, 0 },
        new[] { -1, 1, 1, 0 }, new[] { -1, 1, -1, 0 }, new[] { -1, -1, 1, 0 }, new[] { -1, -1, -1, 0 },
    };
    public readonly int[] p = new int[256];
    public readonly int[] perm = new int[512];
    public readonly int[][] simplex =
    {
        new[] { 0, 1, 2, 3 }, new[] { 0, 1, 3, 2 }, new[] { 0, 0, 0, 0 }, new[] { 0, 2, 3, 1 }, new[] { 0, 0, 0, 0 }, new[] { 0, 0, 0, 0 }, new[] { 0, 0, 0, 0 }, new[] { 1, 2, 3, 0 },
        new[] { 0, 2, 1, 3 }, new[] { 0, 0, 0, 0 }, new[] { 0, 3, 1, 2 }, new[] { 0, 3, 2, 1 }, new[] { 0, 0, 0, 0 }, new[] { 0, 0, 0, 0 }, new[] { 0, 0, 0, 0 }, new[] { 1, 3, 2, 0 },
        new[] { 0, 0, 0, 0 }, new[] { 0, 0, 0, 0 }, new[] { 0, 0, 0, 0 }, new[] { 0, 0, 0, 0 }, new[] { 0, 0, 0, 0 }, new[] { 0, 0, 0, 0 }, new[] { 0, 0, 0, 0 }, new[] { 0, 0, 0, 0 },
        new[] { 1, 2, 0, 3 }, new[] { 0, 0, 0, 0 }, new[] { 1, 3, 0, 2 }, new[] { 0, 0, 0, 0 }, new[] { 0, 0, 0, 0 }, new[] { 0, 0, 0, 0 }, new[] { 2, 3, 0, 1 }, new[] { 2, 3, 1, 0 },
        new[] { 1, 0, 2, 3 }, new[] { 1, 0, 3, 2 }, new[] { 0, 0, 0, 0 }, new[] { 0, 0, 0, 0 }, new[] { 0, 0, 0, 0 }, new[] { 2, 0, 3, 1 }, new[] { 0, 0, 0, 0 }, new[] { 2, 1, 3, 0 },
        new[] { 0, 0, 0, 0 }, new[] { 0, 0, 0, 0 }, new[] { 0, 0, 0, 0 }, new[] { 0, 0, 0, 0 }, new[] { 0, 0, 0, 0 }, new[] { 0, 0, 0, 0 }, new[] { 0, 0, 0, 0 }, new[] { 0, 0, 0, 0 },
        new[] { 2, 0, 1, 3 }, new[] { 0, 0, 0, 0 }, new[] { 0, 0, 0, 0 }, new[] { 0, 0, 0, 0 }, new[] { 3, 0, 1, 2 }, new[] { 3, 0, 2, 1 }, new[] { 0, 0, 0, 0 }, new[] { 3, 1, 2, 0 },
        new[] { 2, 1, 0, 3 }, new[] { 0, 0, 0, 0 }, new[] { 0, 0, 0, 0 }, new[] { 0, 0, 0, 0 }, new[] { 3, 1, 0, 2 }, new[] { 0, 0, 0, 0 }, new[] { 3, 2, 0, 1 }, new[] { 3, 2, 1, 0 },
    };

    /// <summary><paramref name="random"/>: a uniform [0, 1) source (default <see cref="JsMath.random"/>).</summary>
    public SimplexNoise(Func<double>? random = null)
    {
        random ??= JsMath.random;
        for (int i = 0; i < 256; i++)
            p[i] = (int)Math.Floor(random() * 256);
        for (int i = 0; i < 512; i++)
            perm[i] = p[i & 255];
    }

    /// <summary>three's form: any object with a public parameterless <c>random()</c> method returning a number.</summary>
    public SimplexNoise(object r) : this(RandomOf(r)) { }

    private static Func<double> RandomOf(object r)
    {
        if (r is Func<double> f)
            return f;
        // a JS object literal `{ random: rng }` (tsnet object, its function-valued `random` member)
        if (r is BdvEngine.Js.IJsObject jo0 && jo0.__tryGet("random", out var fv0) && fv0 is Func<double> fd)
            return fd;
        if (r is BdvEngine.Js.IJsObject jo && jo.__tryGet("random", out var fv) && fv is Delegate d)
            return () => TypedArray.ToNumber(d.DynamicInvoke());
        var m = r.GetType().GetMethod("random", BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static, Type.EmptyTypes)
            ?? throw new ArgumentException("SimplexNoise: the random source has no random() method");
        return () => TypedArray.ToNumber(m.Invoke(m.IsStatic ? null : r, null));
    }

    private static int I32(double d) => double.IsNaN(d) || double.IsInfinity(d) ? 0 : unchecked((int)(long)d);

    public double noise(double xin, double yin)
    {
        double n0, n1, n2;
        double F2 = 0.5 * (Math.Sqrt(3.0) - 1.0);
        double s = (xin + yin) * F2;
        double i = Math.Floor(xin + s);
        double j = Math.Floor(yin + s);
        double G2 = (3.0 - Math.Sqrt(3.0)) / 6.0;
        double t = (i + j) * G2;
        double X0 = i - t, Y0 = j - t;
        double x0 = xin - X0, y0 = yin - Y0;
        int i1, j1;
        if (x0 > y0)
        {
            i1 = 1;
            j1 = 0;
        }
        else
        {
            i1 = 0;
            j1 = 1;
        }
        double x1 = x0 - i1 + G2, y1 = y0 - j1 + G2;
        double x2 = x0 - 1.0 + 2.0 * G2, y2 = y0 - 1.0 + 2.0 * G2;
        int ii = I32(i) & 255, jj = I32(j) & 255;
        int gi0 = perm[ii + perm[jj]] % 12;
        int gi1 = perm[ii + i1 + perm[jj + j1]] % 12;
        int gi2 = perm[ii + 1 + perm[jj + 1]] % 12;
        double t0 = 0.5 - x0 * x0 - y0 * y0;
        if (t0 < 0)
            n0 = 0.0;
        else
        {
            t0 *= t0;
            n0 = t0 * t0 * _dot(grad3[gi0], x0, y0);
        }
        double t1 = 0.5 - x1 * x1 - y1 * y1;
        if (t1 < 0)
            n1 = 0.0;
        else
        {
            t1 *= t1;
            n1 = t1 * t1 * _dot(grad3[gi1], x1, y1);
        }
        double t2 = 0.5 - x2 * x2 - y2 * y2;
        if (t2 < 0)
            n2 = 0.0;
        else
        {
            t2 *= t2;
            n2 = t2 * t2 * _dot(grad3[gi2], x2, y2);
        }
        return 70.0 * (n0 + n1 + n2);
    }

    public double noise3d(double xin, double yin, double zin)
    {
        double n0, n1, n2, n3;
        const double F3 = 1.0 / 3.0;
        double s = (xin + yin + zin) * F3;
        double i = Math.Floor(xin + s), j = Math.Floor(yin + s), k = Math.Floor(zin + s);
        const double G3 = 1.0 / 6.0;
        double t = (i + j + k) * G3;
        double X0 = i - t, Y0 = j - t, Z0 = k - t;
        double x0 = xin - X0, y0 = yin - Y0, z0 = zin - Z0;
        int i1, j1, k1, i2, j2, k2;
        if (x0 >= y0)
        {
            if (y0 >= z0)
            {
                i1 = 1;
                j1 = 0;
                k1 = 0;
                i2 = 1;
                j2 = 1;
                k2 = 0;
            }
            else if (x0 >= z0)
            {
                i1 = 1;
                j1 = 0;
                k1 = 0;
                i2 = 1;
                j2 = 0;
                k2 = 1;
            }
            else
            {
                i1 = 0;
                j1 = 0;
                k1 = 1;
                i2 = 1;
                j2 = 0;
                k2 = 1;
            }
        }
        else
        {
            if (y0 < z0)
            {
                i1 = 0;
                j1 = 0;
                k1 = 1;
                i2 = 0;
                j2 = 1;
                k2 = 1;
            }
            else if (x0 < z0)
            {
                i1 = 0;
                j1 = 1;
                k1 = 0;
                i2 = 0;
                j2 = 1;
                k2 = 1;
            }
            else
            {
                i1 = 0;
                j1 = 1;
                k1 = 0;
                i2 = 1;
                j2 = 1;
                k2 = 0;
            }
        }
        double x1 = x0 - i1 + G3, y1 = y0 - j1 + G3, z1 = z0 - k1 + G3;
        double x2 = x0 - i2 + 2.0 * G3, y2 = y0 - j2 + 2.0 * G3, z2 = z0 - k2 + 2.0 * G3;
        double x3 = x0 - 1.0 + 3.0 * G3, y3 = y0 - 1.0 + 3.0 * G3, z3 = z0 - 1.0 + 3.0 * G3;
        int ii = I32(i) & 255, jj = I32(j) & 255, kk = I32(k) & 255;
        int gi0 = perm[ii + perm[jj + perm[kk]]] % 12;
        int gi1 = perm[ii + i1 + perm[jj + j1 + perm[kk + k1]]] % 12;
        int gi2 = perm[ii + i2 + perm[jj + j2 + perm[kk + k2]]] % 12;
        int gi3 = perm[ii + 1 + perm[jj + 1 + perm[kk + 1]]] % 12;
        double t0 = 0.6 - x0 * x0 - y0 * y0 - z0 * z0;
        if (t0 < 0)
            n0 = 0.0;
        else
        {
            t0 *= t0;
            n0 = t0 * t0 * _dot3(grad3[gi0], x0, y0, z0);
        }
        double t1 = 0.6 - x1 * x1 - y1 * y1 - z1 * z1;
        if (t1 < 0)
            n1 = 0.0;
        else
        {
            t1 *= t1;
            n1 = t1 * t1 * _dot3(grad3[gi1], x1, y1, z1);
        }
        double t2 = 0.6 - x2 * x2 - y2 * y2 - z2 * z2;
        if (t2 < 0)
            n2 = 0.0;
        else
        {
            t2 *= t2;
            n2 = t2 * t2 * _dot3(grad3[gi2], x2, y2, z2);
        }
        double t3 = 0.6 - x3 * x3 - y3 * y3 - z3 * z3;
        if (t3 < 0)
            n3 = 0.0;
        else
        {
            t3 *= t3;
            n3 = t3 * t3 * _dot3(grad3[gi3], x3, y3, z3);
        }
        return 32.0 * (n0 + n1 + n2 + n3);
    }

    public double noise4d(double x, double y, double z, double w)
    {
        double F4 = (Math.Sqrt(5.0) - 1.0) / 4.0;
        double G4 = (5.0 - Math.Sqrt(5.0)) / 20.0;
        double n0, n1, n2, n3, n4;
        double s = (x + y + z + w) * F4;
        double i = Math.Floor(x + s), j = Math.Floor(y + s), k = Math.Floor(z + s), l = Math.Floor(w + s);
        double t = (i + j + k + l) * G4;
        double X0 = i - t, Y0 = j - t, Z0 = k - t, W0 = l - t;
        double x0 = x - X0, y0 = y - Y0, z0 = z - Z0, w0 = w - W0;
        int c1 = (x0 > y0) ? 32 : 0;
        int c2 = (x0 > z0) ? 16 : 0;
        int c3 = (y0 > z0) ? 8 : 0;
        int c4 = (x0 > w0) ? 4 : 0;
        int c5 = (y0 > w0) ? 2 : 0;
        int c6 = (z0 > w0) ? 1 : 0;
        int c = c1 + c2 + c3 + c4 + c5 + c6;
        var sc = simplex[c];
        int i1 = sc[0] >= 3 ? 1 : 0, j1 = sc[1] >= 3 ? 1 : 0, k1 = sc[2] >= 3 ? 1 : 0, l1 = sc[3] >= 3 ? 1 : 0;
        int i2 = sc[0] >= 2 ? 1 : 0, j2 = sc[1] >= 2 ? 1 : 0, k2 = sc[2] >= 2 ? 1 : 0, l2 = sc[3] >= 2 ? 1 : 0;
        int i3 = sc[0] >= 1 ? 1 : 0, j3 = sc[1] >= 1 ? 1 : 0, k3 = sc[2] >= 1 ? 1 : 0, l3 = sc[3] >= 1 ? 1 : 0;
        double x1 = x0 - i1 + G4, y1 = y0 - j1 + G4, z1 = z0 - k1 + G4, w1 = w0 - l1 + G4;
        double x2 = x0 - i2 + 2.0 * G4, y2 = y0 - j2 + 2.0 * G4, z2 = z0 - k2 + 2.0 * G4, w2 = w0 - l2 + 2.0 * G4;
        double x3 = x0 - i3 + 3.0 * G4, y3 = y0 - j3 + 3.0 * G4, z3 = z0 - k3 + 3.0 * G4, w3 = w0 - l3 + 3.0 * G4;
        double x4 = x0 - 1.0 + 4.0 * G4, y4 = y0 - 1.0 + 4.0 * G4, z4 = z0 - 1.0 + 4.0 * G4, w4 = w0 - 1.0 + 4.0 * G4;
        int ii = I32(i) & 255, jj = I32(j) & 255, kk = I32(k) & 255, ll = I32(l) & 255;
        int gi0 = perm[ii + perm[jj + perm[kk + perm[ll]]]] % 32;
        int gi1 = perm[ii + i1 + perm[jj + j1 + perm[kk + k1 + perm[ll + l1]]]] % 32;
        int gi2 = perm[ii + i2 + perm[jj + j2 + perm[kk + k2 + perm[ll + l2]]]] % 32;
        int gi3 = perm[ii + i3 + perm[jj + j3 + perm[kk + k3 + perm[ll + l3]]]] % 32;
        int gi4 = perm[ii + 1 + perm[jj + 1 + perm[kk + 1 + perm[ll + 1]]]] % 32;
        double t0 = 0.6 - x0 * x0 - y0 * y0 - z0 * z0 - w0 * w0;
        if (t0 < 0)
            n0 = 0.0;
        else
        {
            t0 *= t0;
            n0 = t0 * t0 * _dot4(grad4[gi0], x0, y0, z0, w0);
        }
        double t1 = 0.6 - x1 * x1 - y1 * y1 - z1 * z1 - w1 * w1;
        if (t1 < 0)
            n1 = 0.0;
        else
        {
            t1 *= t1;
            n1 = t1 * t1 * _dot4(grad4[gi1], x1, y1, z1, w1);
        }
        double t2 = 0.6 - x2 * x2 - y2 * y2 - z2 * z2 - w2 * w2;
        if (t2 < 0)
            n2 = 0.0;
        else
        {
            t2 *= t2;
            n2 = t2 * t2 * _dot4(grad4[gi2], x2, y2, z2, w2);
        }
        double t3 = 0.6 - x3 * x3 - y3 * y3 - z3 * z3 - w3 * w3;
        if (t3 < 0)
            n3 = 0.0;
        else
        {
            t3 *= t3;
            n3 = t3 * t3 * _dot4(grad4[gi3], x3, y3, z3, w3);
        }
        double t4 = 0.6 - x4 * x4 - y4 * y4 - z4 * z4 - w4 * w4;
        if (t4 < 0)
            n4 = 0.0;
        else
        {
            t4 *= t4;
            n4 = t4 * t4 * _dot4(grad4[gi4], x4, y4, z4, w4);
        }
        return 27.0 * (n0 + n1 + n2 + n3 + n4);
    }

    private static double _dot(int[] g, double x, double y) => g[0] * x + g[1] * y;
    private static double _dot3(int[] g, double x, double y, double z) => g[0] * x + g[1] * y + g[2] * z;
    private static double _dot4(int[] g, double x, double y, double z, double w) => g[0] * x + g[1] * y + g[2] * z + g[3] * w;
}

/// <summary>three.js addon <c>ImprovedNoise</c> (Ken Perlin's improved noise, fixed permutation): <c>noise(x, y, z)</c>.</summary>
public class ImprovedNoise
{
    private static readonly int[] _p = Build();

    private static int[] Build()
    {
        int[] p0 =
        {
            151, 160, 137, 91, 90, 15, 131, 13, 201, 95, 96, 53, 194, 233, 7, 225, 140, 36, 103, 30, 69, 142, 8, 99, 37, 240, 21, 10,
            23, 190, 6, 148, 247, 120, 234, 75, 0, 26, 197, 62, 94, 252, 219, 203, 117, 35, 11, 32, 57, 177, 33, 88, 237, 149, 56, 87,
            174, 20, 125, 136, 171, 168, 68, 175, 74, 165, 71, 134, 139, 48, 27, 166, 77, 146, 158, 231, 83, 111, 229, 122, 60, 211,
            133, 230, 220, 105, 92, 41, 55, 46, 245, 40, 244, 102, 143, 54, 65, 25, 63, 161, 1, 216, 80, 73, 209, 76, 132, 187, 208,
            89, 18, 169, 200, 196, 135, 130, 116, 188, 159, 86, 164, 100, 109, 198, 173, 186, 3, 64, 52, 217, 226, 250, 124, 123, 5,
            202, 38, 147, 118, 126, 255, 82, 85, 212, 207, 206, 59, 227, 47, 16, 58, 17, 182, 189, 28, 42, 223, 183, 170, 213, 119,
            248, 152, 2, 44, 154, 163, 70, 221, 153, 101, 155, 167, 43, 172, 9, 129, 22, 39, 253, 19, 98, 108, 110, 79, 113, 224, 232,
            178, 185, 112, 104, 218, 246, 97, 228, 251, 34, 242, 193, 238, 210, 144, 12, 191, 179, 162, 241, 81, 51, 145, 235, 249,
            14, 239, 107, 49, 192, 214, 31, 181, 199, 106, 157, 184, 84, 204, 176, 115, 121, 50, 45, 127, 4, 150, 254, 138, 236, 205,
            93, 222, 114, 67, 29, 24, 72, 243, 141, 128, 195, 78, 66, 215, 61, 156, 180,
        };
        var p = new int[512];
        for (int i = 0; i < 256; i++)
        {
            p[i] = p0[i];
            p[256 + i] = p0[i];
        }
        return p;
    }

    private static double Fade(double t) => t * t * t * (t * (t * 6 - 15) + 10);

    private static double Grad(int hash, double x, double y, double z)
    {
        int h = hash & 15;
        double u = h < 8 ? x : y, v = h < 4 ? y : h == 12 || h == 14 ? x : z;
        return ((h & 1) == 0 ? u : -u) + ((h & 2) == 0 ? v : -v);
    }

    private static int I32(double d) => double.IsNaN(d) || double.IsInfinity(d) ? 0 : unchecked((int)(long)d);

    public double noise(double x, double y, double z)
    {
        double floorX = Math.Floor(x), floorY = Math.Floor(y), floorZ = Math.Floor(z);
        int X = I32(floorX) & 255, Y = I32(floorY) & 255, Z = I32(floorZ) & 255;
        x -= floorX;
        y -= floorY;
        z -= floorZ;
        double xMinus1 = x - 1, yMinus1 = y - 1, zMinus1 = z - 1;
        double u = Fade(x), v = Fade(y), w = Fade(z);
        int A = _p[X] + Y, AA = _p[A] + Z, AB = _p[A + 1] + Z, B = _p[X + 1] + Y, BA = _p[B] + Z, BB = _p[B + 1] + Z;
        return MathUtils.lerp(
            MathUtils.lerp(
                MathUtils.lerp(Grad(_p[AA], x, y, z), Grad(_p[BA], xMinus1, y, z), u),
                MathUtils.lerp(Grad(_p[AB], x, yMinus1, z), Grad(_p[BB], xMinus1, yMinus1, z), u),
                v),
            MathUtils.lerp(
                MathUtils.lerp(Grad(_p[AA + 1], x, y, zMinus1), Grad(_p[BA + 1], xMinus1, y, zMinus1), u),
                MathUtils.lerp(Grad(_p[AB + 1], x, yMinus1, zMinus1), Grad(_p[BB + 1], xMinus1, yMinus1, zMinus1), u),
                v),
            w);
    }
}
