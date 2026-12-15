namespace BdvEngine.Three;

/// <summary>three.js <c>TorusKnotGeometry(radius, tube, tubularSegments, radialSegments, p, q)</c>.</summary>
public class TorusKnotGeometry : BufferGeometry
{
    public readonly (double radius, double tube, double tubularSegments, double radialSegments, double p, double q) parameters;
    /// <summary>three's <c>clone()</c>: same class (and type/parameters), attributes copied from this geometry.</summary>
    public override TorusKnotGeometry clone()
    {
        var p = parameters;
        return (TorusKnotGeometry)new TorusKnotGeometry(p.radius, p.tube, p.tubularSegments, p.radialSegments, p.p, p.q).copy(this);
    }

    public TorusKnotGeometry(double radius = 1, double tube = 0.4, double tubularSegments = 64, double radialSegments = 8, double p = 2, double q = 3)
    {
        type = "TorusKnotGeometry";
        parameters = (radius, tube, tubularSegments, radialSegments, p, q);
        int ts = (int)Math.Floor(tubularSegments);
        int rs = (int)Math.Floor(radialSegments);
        var indices = new List<int>();
        var vertices = new List<double>();
        var normals = new List<double>();
        var uvs = new List<double>();
        var vertex = new Vector3();
        var normal = new Vector3();
        Vector3 P1 = new(), P2 = new(), B = new(), T = new(), N = new();
        for (int i = 0; i <= ts; ++i)
        {
            double u = (double)i / ts * p * Math.PI * 2;
            CalculatePositionOnCurve(u, p, q, radius, P1);
            CalculatePositionOnCurve(u + 0.01, p, q, radius, P2);
            T.subVectors(P2, P1);
            N.addVectors(P2, P1);
            B.crossVectors(T, N);
            N.crossVectors(B, T);
            B.normalize();
            N.normalize();
            for (int j = 0; j <= rs; ++j)
            {
                double v = (double)j / rs * Math.PI * 2;
                double cx = -tube * Math.Cos(v);
                double cy = tube * Math.Sin(v);
                vertex.x = P1.x + (cx * N.x + cy * B.x);
                vertex.y = P1.y + (cx * N.y + cy * B.y);
                vertex.z = P1.z + (cx * N.z + cy * B.z);
                vertices.Add(vertex.x);
                vertices.Add(vertex.y);
                vertices.Add(vertex.z);
                normal.subVectors(vertex, P1).normalize();
                normals.Add(normal.x);
                normals.Add(normal.y);
                normals.Add(normal.z);
                uvs.Add((double)i / ts);
                uvs.Add((double)j / rs);
            }
        }
        for (int j = 1; j <= ts; j++)
            for (int i = 1; i <= rs; i++)
            {
                int a = (rs + 1) * (j - 1) + (i - 1);
                int b = (rs + 1) * j + (i - 1);
                int c = (rs + 1) * j + i;
                int d = (rs + 1) * (j - 1) + i;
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

        static void CalculatePositionOnCurve(double u, double p, double q, double radius, Vector3 position)
        {
            double cu = Math.Cos(u), su = Math.Sin(u);
            double quOverP = q / p * u;
            double cs = Math.Cos(quOverP);
            position.x = radius * (2 + cs) * 0.5 * cu;
            position.y = radius * (2 + cs) * su * 0.5;
            position.z = radius * Math.Sin(quOverP) * 0.5;
        }
    }
}
