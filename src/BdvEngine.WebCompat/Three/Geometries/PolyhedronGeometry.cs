namespace BdvEngine.Three;

/// <summary>three.js <c>PolyhedronGeometry(vertices, indices, radius, detail)</c>: a non-indexed polyhedron projected onto a
/// sphere, each face subdivided <c>detail</c> times (detail 0 → flat normals, else smooth).</summary>
public class PolyhedronGeometry : BufferGeometry
{
    public readonly (IList<double> vertices, IList<int> indices, double radius, double detail) parameters;
    /// <summary>three's <c>clone()</c>: same class (and type/parameters), attributes copied from this geometry.</summary>
    public override PolyhedronGeometry clone()
    {
        var p = parameters;
        return (PolyhedronGeometry)new PolyhedronGeometry(p.vertices, p.indices, p.radius, p.detail).copy(this);
    }

    public PolyhedronGeometry(IList<double>? vertices = null, IList<int>? indices = null, double radius = 1, double detail = 0)
    {
        type = "PolyhedronGeometry";
        vertices ??= Array.Empty<double>();
        indices ??= Array.Empty<int>();
        parameters = (vertices, indices, radius, detail);
        var vertexBuffer = new List<double>();
        var uvBuffer = new List<double>();

        Subdivide(detail);
        ApplyRadius(radius);
        GenerateUVs();

        setAttribute("position", new Float32BufferAttribute(vertexBuffer, 3));
        setAttribute("normal", new Float32BufferAttribute(vertexBuffer.ToArray(), 3));
        setAttribute("uv", new Float32BufferAttribute(uvBuffer, 2));
        if (detail == 0)
            computeVertexNormals();   // flat normals
        else
            normalizeNormals();                   // smooth normals

        void Subdivide(double det)
        {
            var a = new Vector3();
            var b = new Vector3();
            var c = new Vector3();
            for (int i = 0; i < indices.Count; i += 3)
            {
                GetVertexByIndex(indices[i + 0], a);
                GetVertexByIndex(indices[i + 1], b);
                GetVertexByIndex(indices[i + 2], c);
                SubdivideFace(a, b, c, det);
            }
        }

        void SubdivideFace(Vector3 a, Vector3 b, Vector3 c, double det)
        {
            double cols = det + 1;
            var v = new List<List<Vector3>>();
            for (int i = 0; i <= cols; i++)
            {
                var row = new List<Vector3>();
                v.Add(row);
                var aj = a.clone().lerp(c, i / cols);
                var bj = b.clone().lerp(c, i / cols);
                double rows = cols - i;
                for (int j = 0; j <= rows; j++)
                {
                    if (j == 0 && i == cols)
                        row.Add(aj);
                    else
                        row.Add(aj.clone().lerp(bj, j / rows));
                }
            }
            for (int i = 0; i < cols; i++)
                for (int j = 0; j < 2 * (cols - i) - 1; j++)
                {
                    int k = (int)Math.Floor(j / 2.0);
                    if (j % 2 == 0)
                    {
                        PushVertex(v[i][k + 1]);
                        PushVertex(v[i + 1][k]);
                        PushVertex(v[i][k]);
                    }
                    else
                    {
                        PushVertex(v[i][k + 1]);
                        PushVertex(v[i + 1][k + 1]);
                        PushVertex(v[i + 1][k]);
                    }
                }
        }

        void ApplyRadius(double r)
        {
            var vertex = new Vector3();
            for (int i = 0; i < vertexBuffer.Count; i += 3)
            {
                vertex.x = vertexBuffer[i + 0];
                vertex.y = vertexBuffer[i + 1];
                vertex.z = vertexBuffer[i + 2];
                vertex.normalize().multiplyScalar(r);
                vertexBuffer[i + 0] = vertex.x;
                vertexBuffer[i + 1] = vertex.y;
                vertexBuffer[i + 2] = vertex.z;
            }
        }

        void GenerateUVs()
        {
            var vertex = new Vector3();
            for (int i = 0; i < vertexBuffer.Count; i += 3)
            {
                vertex.x = vertexBuffer[i + 0];
                vertex.y = vertexBuffer[i + 1];
                vertex.z = vertexBuffer[i + 2];
                double u = Azimuth(vertex) / 2 / Math.PI + 0.5;
                double v = Inclination(vertex) / Math.PI + 0.5;
                uvBuffer.Add(u);
                uvBuffer.Add(1 - v);
            }
            CorrectUVs();
            CorrectSeam();
        }

        void CorrectSeam()
        {
            for (int i = 0; i < uvBuffer.Count; i += 6)
            {
                double x0 = uvBuffer[i + 0], x1 = uvBuffer[i + 2], x2 = uvBuffer[i + 4];
                double max = JsMath.max(x0, x1, x2), min = JsMath.min(x0, x1, x2);
                if (max > 0.9 && min < 0.1)
                {
                    if (x0 < 0.2)
                        uvBuffer[i + 0] += 1;
                    if (x1 < 0.2)
                        uvBuffer[i + 2] += 1;
                    if (x2 < 0.2)
                        uvBuffer[i + 4] += 1;
                }
            }
        }

        void PushVertex(Vector3 vertex)
        {
            vertexBuffer.Add(vertex.x);
            vertexBuffer.Add(vertex.y);
            vertexBuffer.Add(vertex.z);
        }

        void GetVertexByIndex(int index, Vector3 vertex)
        {
            int stride = index * 3;
            vertex.x = vertices[stride + 0];
            vertex.y = vertices[stride + 1];
            vertex.z = vertices[stride + 2];
        }

        void CorrectUVs()
        {
            Vector3 a = new(), b = new(), c = new(), centroid = new();
            Vector2 uvA = new(), uvB = new(), uvC = new();
            for (int i = 0, j = 0; i < vertexBuffer.Count; i += 9, j += 6)
            {
                a.set(vertexBuffer[i + 0], vertexBuffer[i + 1], vertexBuffer[i + 2]);
                b.set(vertexBuffer[i + 3], vertexBuffer[i + 4], vertexBuffer[i + 5]);
                c.set(vertexBuffer[i + 6], vertexBuffer[i + 7], vertexBuffer[i + 8]);
                uvA.set(uvBuffer[j + 0], uvBuffer[j + 1]);
                uvB.set(uvBuffer[j + 2], uvBuffer[j + 3]);
                uvC.set(uvBuffer[j + 4], uvBuffer[j + 5]);
                centroid.copy(a).add(b).add(c).divideScalar(3);
                double azi = Azimuth(centroid);
                CorrectUV(uvA, j + 0, a, azi);
                CorrectUV(uvB, j + 2, b, azi);
                CorrectUV(uvC, j + 4, c, azi);
            }
        }

        void CorrectUV(Vector2 uv, int stride, Vector3 vector, double azimuth)
        {
            if ((azimuth < 0) && (uv.x == 1))
                uvBuffer[stride] = uv.x - 1;
            if ((vector.x == 0) && (vector.z == 0))
                uvBuffer[stride] = azimuth / 2 / Math.PI + 0.5;
        }

        static double Azimuth(Vector3 vector) => Math.Atan2(vector.z, -vector.x);
        static double Inclination(Vector3 vector) => Math.Atan2(-vector.y, Math.Sqrt((vector.x * vector.x) + (vector.z * vector.z)));
    }
}

/// <summary>three.js <c>IcosahedronGeometry(radius, detail)</c>.</summary>
public class IcosahedronGeometry : PolyhedronGeometry
{
    public new readonly (double radius, double detail) parameters;
    /// <summary>three's <c>clone()</c>: same class (and type/parameters), attributes copied from this geometry.</summary>
    public override IcosahedronGeometry clone()
    {
        var p = parameters;
        return (IcosahedronGeometry)new IcosahedronGeometry(p.radius, p.detail).copy(this);
    }
    private static readonly double t = (1 + Math.Sqrt(5)) / 2;
    private static readonly double[] _vertices =
    {
        -1, t, 0, 1, t, 0, -1, -t, 0, 1, -t, 0,
        0, -1, t, 0, 1, t, 0, -1, -t, 0, 1, -t,
        t, 0, -1, t, 0, 1, -t, 0, -1, -t, 0, 1,
    };
    private static readonly int[] _indices =
    {
        0, 11, 5, 0, 5, 1, 0, 1, 7, 0, 7, 10, 0, 10, 11,
        1, 5, 9, 5, 11, 4, 11, 10, 2, 10, 7, 6, 7, 1, 8,
        3, 9, 4, 3, 4, 2, 3, 2, 6, 3, 6, 8, 3, 8, 9,
        4, 9, 5, 2, 4, 11, 6, 2, 10, 8, 6, 7, 9, 8, 1,
    };

    public IcosahedronGeometry(double radius = 1, double detail = 0) : base(_vertices, _indices, radius, detail)
    {
        type = "IcosahedronGeometry";
        parameters = (radius, detail);
    }
}

/// <summary>three.js <c>OctahedronGeometry(radius, detail)</c>.</summary>
public class OctahedronGeometry : PolyhedronGeometry
{
    public new readonly (double radius, double detail) parameters;
    /// <summary>three's <c>clone()</c>: same class (and type/parameters), attributes copied from this geometry.</summary>
    public override OctahedronGeometry clone()
    {
        var p = parameters;
        return (OctahedronGeometry)new OctahedronGeometry(p.radius, p.detail).copy(this);
    }
    private static readonly double[] _vertices = { 1, 0, 0, -1, 0, 0, 0, 1, 0, 0, -1, 0, 0, 0, 1, 0, 0, -1 };
    private static readonly int[] _indices = { 0, 2, 4, 0, 4, 3, 0, 3, 5, 0, 5, 2, 1, 2, 5, 1, 5, 3, 1, 3, 4, 1, 4, 2 };

    public OctahedronGeometry(double radius = 1, double detail = 0) : base(_vertices, _indices, radius, detail)
    {
        type = "OctahedronGeometry";
        parameters = (radius, detail);
    }
}

/// <summary>three.js <c>TetrahedronGeometry(radius, detail)</c>.</summary>
public class TetrahedronGeometry : PolyhedronGeometry
{
    public new readonly (double radius, double detail) parameters;
    /// <summary>three's <c>clone()</c>: same class (and type/parameters), attributes copied from this geometry.</summary>
    public override TetrahedronGeometry clone()
    {
        var p = parameters;
        return (TetrahedronGeometry)new TetrahedronGeometry(p.radius, p.detail).copy(this);
    }
    private static readonly double[] _vertices = { 1, 1, 1, -1, -1, 1, -1, 1, -1, 1, -1, -1 };
    private static readonly int[] _indices = { 2, 1, 0, 0, 3, 2, 1, 3, 0, 2, 3, 1 };

    public TetrahedronGeometry(double radius = 1, double detail = 0) : base(_vertices, _indices, radius, detail)
    {
        type = "TetrahedronGeometry";
        parameters = (radius, detail);
    }
}

/// <summary>three.js <c>DodecahedronGeometry(radius, detail)</c>.</summary>
public class DodecahedronGeometry : PolyhedronGeometry
{
    public new readonly (double radius, double detail) parameters;
    /// <summary>three's <c>clone()</c>: same class (and type/parameters), attributes copied from this geometry.</summary>
    public override DodecahedronGeometry clone()
    {
        var p = parameters;
        return (DodecahedronGeometry)new DodecahedronGeometry(p.radius, p.detail).copy(this);
    }
    private static readonly double t = (1 + Math.Sqrt(5)) / 2;
    private static readonly double r = 1 / t;
    private static readonly double[] _vertices =
    {
        -1, -1, -1, -1, -1, 1,
        -1, 1, -1, -1, 1, 1,
        1, -1, -1, 1, -1, 1,
        1, 1, -1, 1, 1, 1,
        0, -r, -t, 0, -r, t,
        0, r, -t, 0, r, t,
        -r, -t, 0, -r, t, 0,
        r, -t, 0, r, t, 0,
        -t, 0, -r, t, 0, -r,
        -t, 0, r, t, 0, r,
    };
    private static readonly int[] _indices =
    {
        3, 11, 7, 3, 7, 15, 3, 15, 13,
        7, 19, 17, 7, 17, 6, 7, 6, 15,
        17, 4, 8, 17, 8, 10, 17, 10, 6,
        8, 0, 16, 8, 16, 2, 8, 2, 10,
        0, 12, 1, 0, 1, 18, 0, 18, 16,
        6, 10, 2, 6, 2, 13, 6, 13, 15,
        2, 16, 18, 2, 18, 3, 2, 3, 13,
        18, 1, 9, 18, 9, 11, 18, 11, 3,
        4, 14, 12, 4, 12, 0, 4, 0, 8,
        11, 9, 5, 11, 5, 19, 11, 19, 7,
        19, 5, 14, 19, 14, 4, 19, 4, 17,
        1, 12, 14, 1, 14, 5, 1, 5, 9,
    };

    public DodecahedronGeometry(double radius = 1, double detail = 0) : base(_vertices, _indices, radius, detail)
    {
        type = "DodecahedronGeometry";
        parameters = (radius, detail);
    }
}
