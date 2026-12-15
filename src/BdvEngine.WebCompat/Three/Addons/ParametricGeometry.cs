namespace BdvEngine.Three;

/// <summary>three.js addon <c>ParametricGeometry(func, slices, stacks)</c>: a surface from <c>func(u, v, target)</c>,
/// u, v ∈ [0, 1] (normals by finite differences).</summary>
public class ParametricGeometry : BufferGeometry
{
    public readonly (Action<double, double, Vector3> func, double slices, double stacks) parameters;
    /// <summary>three's <c>clone()</c>: same class (and type/parameters), attributes copied from this geometry.</summary>
    public override ParametricGeometry clone()
    {
        var p = parameters;
        return (ParametricGeometry)new ParametricGeometry(p.func, p.slices, p.stacks).copy(this);
    }

    public ParametricGeometry(Action<double, double, Vector3>? func = null, double slices = 8, double stacks = 8)
    {
        type = "ParametricGeometry";
        func ??= (u, v, target) => target.set(u, v, Math.Cos(u) * Math.Sin(v));
        parameters = (func, slices, stacks);
        var indices = new List<int>();
        var vertices = new List<double>();
        var normals = new List<double>();
        var uvs = new List<double>();
        const double EPS = 0.00001;
        var normal = new Vector3();
        Vector3 p0 = new(), p1 = new(), pu = new(), pv = new();
        double sliceCount = slices + 1;
        for (int i = 0; i <= stacks; i++)
        {
            double v = i / stacks;
            for (int j = 0; j <= slices; j++)
            {
                double u = j / slices;
                func(u, v, p0);
                vertices.Add(p0.x);
                vertices.Add(p0.y);
                vertices.Add(p0.z);
                if (u - EPS >= 0)
                {
                    func(u - EPS, v, p1);
                    pu.subVectors(p0, p1);
                }
                else
                {
                    func(u + EPS, v, p1);
                    pu.subVectors(p1, p0);
                }
                if (v - EPS >= 0)
                {
                    func(u, v - EPS, p1);
                    pv.subVectors(p0, p1);
                }
                else
                {
                    func(u, v + EPS, p1);
                    pv.subVectors(p1, p0);
                }
                normal.crossVectors(pu, pv).normalize();
                normals.Add(normal.x);
                normals.Add(normal.y);
                normals.Add(normal.z);
                uvs.Add(u);
                uvs.Add(v);
            }
        }
        for (int i = 0; i < stacks; i++)
            for (int j = 0; j < slices; j++)
            {
                int a = (int)(i * sliceCount + j);
                int b = (int)(i * sliceCount + j + 1);
                int c = (int)((i + 1) * sliceCount + j + 1);
                int d = (int)((i + 1) * sliceCount + j);
                indices.Add(a);
                indices.Add(b);
                indices.Add(d);
                indices.Add(b);
                indices.Add(c);
                indices.Add(d);
            }
        setIndex(indices);
        setAttribute("position", new Float32BufferAttribute(vertices, 3));
        setAttribute("normal", new Float32BufferAttribute(normals, 3));
        setAttribute("uv", new Float32BufferAttribute(uvs, 2));
    }
}

/// <summary>three.js addon <c>ParametricFunctions</c> (klein, plane, mobius, mobius3d) for <see cref="ParametricGeometry"/>.</summary>
public static class ParametricFunctions
{
    public static void klein(double v, double u, Vector3 target)
    {
        u *= Math.PI;
        v *= 2 * Math.PI;
        u = u * 2;
        double x, z;
        if (u < Math.PI)
        {
            x = 3 * Math.Cos(u) * (1 + Math.Sin(u)) + (2 * (1 - Math.Cos(u) / 2)) * Math.Cos(u) * Math.Cos(v);
            z = -8 * Math.Sin(u) - 2 * (1 - Math.Cos(u) / 2) * Math.Sin(u) * Math.Cos(v);
        }
        else
        {
            x = 3 * Math.Cos(u) * (1 + Math.Sin(u)) + (2 * (1 - Math.Cos(u) / 2)) * Math.Cos(v + Math.PI);
            z = -8 * Math.Sin(u);
        }
        double y = -2 * (1 - Math.Cos(u) / 2) * Math.Sin(v);
        target.set(x, y, z);
    }

    public static void plane(double u, double v, Vector3 target) => target.set(u, 0, v);

    public static void mobius(double u, double t, Vector3 target)
    {
        u = u - 0.5;
        double v = 2 * Math.PI * t;
        const double a = 2;
        double x = Math.Cos(v) * (a + u * Math.Cos(v / 2));
        double y = Math.Sin(v) * (a + u * Math.Cos(v / 2));
        double z = u * Math.Sin(v / 2);
        target.set(x, y, z);
    }

    public static void mobius3d(double u, double t, Vector3 target)
    {
        u *= Math.PI;
        t *= 2 * Math.PI;
        u = u * 2;
        double phi = u / 2;
        const double major = 2.25, a = 0.125, b = 0.65;
        double x = a * Math.Cos(t) * Math.Cos(phi) - b * Math.Sin(t) * Math.Sin(phi);
        double z = a * Math.Cos(t) * Math.Sin(phi) + b * Math.Sin(t) * Math.Cos(phi);
        double y = (major + x) * Math.Sin(u);
        x = (major + x) * Math.Cos(u);
        target.set(x, y, z);
    }
}
