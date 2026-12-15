namespace BdvEngine.Three;

/// <summary>three.js <c>TubeGeometry(path, tubularSegments, radius, radialSegments, closed)</c>: a tube along a 3D curve
/// (frames from <c>path.computeFrenetFrames</c>, exposed as <see cref="tangents"/>/<see cref="normals"/>/<see cref="binormals"/>).</summary>
public class TubeGeometry : BufferGeometry
{
    public readonly (Curve<Vector3> path, double tubularSegments, double radius, double radialSegments, bool closed) parameters;
    /// <summary>three's <c>clone()</c>: same class (and type/parameters), attributes copied from this geometry.</summary>
    public override TubeGeometry clone()
    {
        var p = parameters;
        return (TubeGeometry)new TubeGeometry(p.path, p.tubularSegments, p.radius, p.radialSegments, p.closed).copy(this);
    }
    public List<Vector3> tangents, normals, binormals;

    public TubeGeometry(Curve<Vector3>? path = null, double tubularSegments = 64, double radius = 1, double radialSegments = 8, bool closed = false)
    {
        type = "TubeGeometry";
        path ??= new QuadraticBezierCurve3(new Vector3(-1, -1, 0), new Vector3(-1, 1, 0), new Vector3(1, 1, 0));
        parameters = (path, tubularSegments, radius, radialSegments, closed);
        var frames = path.computeFrenetFrames(tubularSegments, closed);
        tangents = frames.tangents;
        normals = frames.normals;
        binormals = frames.binormals;
        var vertex = new Vector3();
        var normal = new Vector3();
        var uv = new Vector2();
        var P = new Vector3();
        var vertices = new List<double>();
        var normalsArr = new List<double>();
        var uvs = new List<double>();
        var indices = new List<int>();

        for (int i = 0; i < tubularSegments; i++)
            GenerateSegment(i);
        GenerateSegment(!closed ? (int)tubularSegments : 0);
        GenerateUVs();
        GenerateIndices();

        setIndex(indices);
        setAttribute("position", new Float32BufferAttribute(vertices, 3));
        setAttribute("normal", new Float32BufferAttribute(normalsArr, 3));
        setAttribute("uv", new Float32BufferAttribute(uvs, 2));

        void GenerateSegment(int i)
        {
            P = path.getPointAt(i / tubularSegments, P);
            var N = frames.normals[i];
            var B = frames.binormals[i];
            for (int j = 0; j <= radialSegments; j++)
            {
                double v = j / radialSegments * Math.PI * 2;
                double sin = Math.Sin(v);
                double cos = -Math.Cos(v);
                normal.x = cos * N.x + sin * B.x;
                normal.y = cos * N.y + sin * B.y;
                normal.z = cos * N.z + sin * B.z;
                normal.normalize();
                normalsArr.Add(normal.x);
                normalsArr.Add(normal.y);
                normalsArr.Add(normal.z);
                vertex.x = P.x + radius * normal.x;
                vertex.y = P.y + radius * normal.y;
                vertex.z = P.z + radius * normal.z;
                vertices.Add(vertex.x);
                vertices.Add(vertex.y);
                vertices.Add(vertex.z);
            }
        }

        void GenerateIndices()
        {
            for (int j = 1; j <= tubularSegments; j++)
                for (int i = 1; i <= radialSegments; i++)
                {
                    int a = (int)((radialSegments + 1) * (j - 1) + (i - 1));
                    int b = (int)((radialSegments + 1) * j + (i - 1));
                    int c = (int)((radialSegments + 1) * j + i);
                    int d = (int)((radialSegments + 1) * (j - 1) + i);
                    indices.Add(a);
                    indices.Add(b);
                    indices.Add(d);
                    indices.Add(b);
                    indices.Add(c);
                    indices.Add(d);
                }
        }

        void GenerateUVs()
        {
            for (int i = 0; i <= tubularSegments; i++)
                for (int j = 0; j <= radialSegments; j++)
                {
                    uv.x = i / tubularSegments;
                    uv.y = j / radialSegments;
                    uvs.Add(uv.x);
                    uvs.Add(uv.y);
                }
        }
    }
}
