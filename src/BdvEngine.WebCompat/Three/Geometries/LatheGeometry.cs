namespace BdvEngine.Three;

/// <summary>three.js <c>LatheGeometry(points, segments, phiStart, phiLength)</c> — revolves a 2D profile (x = radius,
/// y = height) around the Y axis.</summary>
public class LatheGeometry : BufferGeometry
{
    public readonly (List<Vector2> points, double segments, double phiStart, double phiLength) parameters;
    /// <summary>three's <c>clone()</c>: same class (and type/parameters), attributes copied from this geometry.</summary>
    public override LatheGeometry clone()
    {
        var p = parameters;
        return (LatheGeometry)new LatheGeometry(p.points, p.segments, p.phiStart, p.phiLength).copy(this);
    }

    public LatheGeometry(IList<Vector2>? points = null, double segments = 12, double phiStart = 0, double phiLength = Math.PI * 2)
    {
        type = "LatheGeometry";
        var pts = points as List<Vector2> ?? (points != null ? new List<Vector2>(points) : new List<Vector2> { new(0, -0.5), new(0.5, 0), new(0, 0.5) });
        parameters = (pts, segments, phiStart, phiLength);
        int segs = (int)Math.Floor(segments);
        phiLength = MathUtils.clamp(phiLength, 0, Math.PI * 2);
        var indices = new List<int>();
        var vertices = new List<double>();
        var uvs = new List<double>();
        var initNormals = new List<double>();
        var normals = new List<double>();
        double inverseSegments = 1.0 / segs;
        var vertex = new Vector3();
        var uv = new Vector2();
        var normal = new Vector3();
        var curNormal = new Vector3();
        var prevNormal = new Vector3();
        double dx, dy;
        int n = pts.Count;
        for (int j = 0; j <= (n - 1); j++)
        {
            if (j == 0)
            {
                dx = pts[j + 1].x - pts[j].x;
                dy = pts[j + 1].y - pts[j].y;
                normal.x = dy * 1.0;
                normal.y = -dx;
                normal.z = dy * 0.0;
                prevNormal.copy(normal);
                normal.normalize();
                initNormals.Add(normal.x);
                initNormals.Add(normal.y);
                initNormals.Add(normal.z);
            }
            else if (j == n - 1)
            {
                initNormals.Add(prevNormal.x);
                initNormals.Add(prevNormal.y);
                initNormals.Add(prevNormal.z);
            }
            else
            {
                dx = pts[j + 1].x - pts[j].x;
                dy = pts[j + 1].y - pts[j].y;
                normal.x = dy * 1.0;
                normal.y = -dx;
                normal.z = dy * 0.0;
                curNormal.copy(normal);
                normal.x += prevNormal.x;
                normal.y += prevNormal.y;
                normal.z += prevNormal.z;
                normal.normalize();
                initNormals.Add(normal.x);
                initNormals.Add(normal.y);
                initNormals.Add(normal.z);
                prevNormal.copy(curNormal);
            }
        }
        for (int i = 0; i <= segs; i++)
        {
            double phi = phiStart + i * inverseSegments * phiLength;
            double sin = Math.Sin(phi), cos = Math.Cos(phi);
            for (int j = 0; j <= (n - 1); j++)
            {
                vertex.x = pts[j].x * sin;
                vertex.y = pts[j].y;
                vertex.z = pts[j].x * cos;
                vertices.Add(vertex.x);
                vertices.Add(vertex.y);
                vertices.Add(vertex.z);
                uv.x = (double)i / segs;
                uv.y = (double)j / (n - 1);
                uvs.Add(uv.x);
                uvs.Add(uv.y);
                double x = initNormals[3 * j + 0] * sin;
                double y = initNormals[3 * j + 1];
                double z = initNormals[3 * j + 0] * cos;
                normals.Add(x);
                normals.Add(y);
                normals.Add(z);
            }
        }
        for (int i = 0; i < segs; i++)
            for (int j = 0; j < (n - 1); j++)
            {
                int @base = j + i * n;
                int a = @base, b = @base + n, c = @base + n + 1, d = @base + 1;
                indices.Add(a);
                indices.Add(b);
                indices.Add(d);
                indices.Add(c);
                indices.Add(d);
                indices.Add(b);
            }
        setIndex(indices);
        setAttribute("position", new Float32BufferAttribute(vertices, 3));
        setAttribute("uv", new Float32BufferAttribute(uvs, 2));
        setAttribute("normal", new Float32BufferAttribute(normals, 3));
    }
}
