namespace BdvEngine.Three;

/// <summary>three.js <c>EdgesGeometry(geometry, thresholdAngle)</c>: line-segment pairs for the edges whose adjacent face
/// normals differ by at least <c>thresholdAngle</c> degrees (plus all boundary edges).</summary>
public class EdgesGeometry : BufferGeometry
{
    public readonly (BufferGeometry? geometry, double thresholdAngle) parameters;
    /// <summary>three's <c>clone()</c>: same class (and type/parameters), attributes copied from this geometry.</summary>
    public override EdgesGeometry clone()
    {
        var p = parameters;
        return (EdgesGeometry)new EdgesGeometry(p.geometry, p.thresholdAngle).copy(this);
    }

    private sealed class EdgeData
    {
        public int index0, index1; public Vector3 normal = null!;
    }

    public EdgesGeometry(BufferGeometry? geometry = null, double thresholdAngle = 1)
    {
        type = "EdgesGeometry";
        parameters = (geometry, thresholdAngle);
        if (geometry == null)
            return;
        const int precisionPoints = 4;
        double precision = Math.Pow(10, precisionPoints);
        double thresholdDot = Math.Cos(MathUtils.DEG2RAD * thresholdAngle);
        var indexAttr = geometry.getIndex();
        var positionAttr = geometry.getAttribute("position")!;
        int indexCount = indexAttr != null ? indexAttr.count : positionAttr.count;
        var indexArr = new int[3];
        var hashes = new string[3];
        // JS object semantics: string keys keep insertion order; a resolved edge is set to null (key kept).
        var edgeData = new Dictionary<string, EdgeData?>();
        var edgeKeys = new List<string>();
        var vertices = new List<double>();
        var tri = new Triangle();
        var tv = new[] { tri.a, tri.b, tri.c };
        var _normal = new Vector3();
        for (int i = 0; i < indexCount; i += 3)
        {
            if (indexAttr != null)
            {
                indexArr[0] = (int)indexAttr.getX(i);
                indexArr[1] = (int)indexAttr.getX(i + 1);
                indexArr[2] = (int)indexAttr.getX(i + 2);
            }
            else
            {
                indexArr[0] = i;
                indexArr[1] = i + 1;
                indexArr[2] = i + 2;
            }
            var a = tri.a;
            var b = tri.b;
            var c = tri.c;
            a.fromBufferAttribute(positionAttr, indexArr[0]);
            b.fromBufferAttribute(positionAttr, indexArr[1]);
            c.fromBufferAttribute(positionAttr, indexArr[2]);
            tri.getNormal(_normal);
            hashes[0] = Hash(a, precision);
            hashes[1] = Hash(b, precision);
            hashes[2] = Hash(c, precision);
            if (hashes[0] == hashes[1] || hashes[1] == hashes[2] || hashes[2] == hashes[0])
                continue;
            for (int j = 0; j < 3; j++)
            {
                int jNext = (j + 1) % 3;
                string vecHash0 = hashes[j], vecHash1 = hashes[jNext];
                var v0 = tv[j];
                var v1 = tv[jNext];
                string hash = vecHash0 + "_" + vecHash1;
                string reverseHash = vecHash1 + "_" + vecHash0;
                if (edgeData.TryGetValue(reverseHash, out var rev) && rev != null)
                {
                    if (_normal.dot(rev.normal) <= thresholdDot)
                    {
                        vertices.Add(v0.x);
                        vertices.Add(v0.y);
                        vertices.Add(v0.z);
                        vertices.Add(v1.x);
                        vertices.Add(v1.y);
                        vertices.Add(v1.z);
                    }
                    edgeData[reverseHash] = null;
                }
                else if (!edgeData.ContainsKey(hash))
                {
                    edgeData[hash] = new EdgeData { index0 = indexArr[j], index1 = indexArr[jNext], normal = _normal.clone() };
                    edgeKeys.Add(hash);
                }
            }
        }
        var _v0 = new Vector3();
        var _v1 = new Vector3();
        foreach (var key in edgeKeys)
        {
            var e = edgeData[key];
            if (e == null)
                continue;
            _v0.fromBufferAttribute(positionAttr, e.index0);
            _v1.fromBufferAttribute(positionAttr, e.index1);
            vertices.Add(_v0.x);
            vertices.Add(_v0.y);
            vertices.Add(_v0.z);
            vertices.Add(_v1.x);
            vertices.Add(_v1.y);
            vertices.Add(_v1.z);
        }
        setAttribute("position", new Float32BufferAttribute(vertices, 3));
    }

    /// <summary>JS <c>`${Math.round(x * precision)},...`</c> (integers print without "-0").</summary>
    private static string Hash(Vector3 v, double precision) =>
        Int(JsMath.round(v.x * precision)) + "," + Int(JsMath.round(v.y * precision)) + "," + Int(JsMath.round(v.z * precision));

    internal static string Int(double d) =>
        d == 0 ? "0" : Math.Abs(d) < 9e15 ? ((long)d).ToString(System.Globalization.CultureInfo.InvariantCulture) : JsMath.NumberToString(d);
}

/// <summary>three.js <c>WireframeGeometry(geometry)</c>: every unique triangle edge as a line-segment pair.</summary>
public class WireframeGeometry : BufferGeometry
{
    public readonly record struct Parameters(BufferGeometry? geometry);
    public readonly Parameters parameters;
    /// <summary>three's <c>clone()</c>: same class (and type/parameters), attributes copied from this geometry.</summary>
    public override WireframeGeometry clone()
    {
        var p = parameters;
        return (WireframeGeometry)new WireframeGeometry(p.geometry).copy(this);
    }

    public WireframeGeometry(BufferGeometry? geometry = null)
    {
        type = "WireframeGeometry";
        parameters = new Parameters(geometry);
        if (geometry == null)
            return;
        var vertices = new List<double>();
        var edges = new HashSet<string>();
        var start = new Vector3();
        var end = new Vector3();
        if (geometry.index != null)
        {
            var position = geometry.attributes.position;
            var indices = geometry.index;
            var groups = geometry.groups;
            if (groups.Count == 0)
                groups = new List<GeometryGroup> { new() { start = 0, count = indices.count, materialIndex = 0 } };
            for (int o = 0, ol = groups.Count; o < ol; ++o)
            {
                var group = groups[o];
                int groupStart = group.start;
                double groupCount = group.count;
                for (int i = groupStart; i < groupStart + groupCount; i += 3)
                    for (int j = 0; j < 3; j++)
                    {
                        int index1 = (int)indices.getX(i + j);
                        int index2 = (int)indices.getX(i + (j + 1) % 3);
                        start.fromBufferAttribute(position, index1);
                        end.fromBufferAttribute(position, index2);
                        if (IsUniqueEdge(start, end, edges))
                        {
                            vertices.Add(start.x);
                            vertices.Add(start.y);
                            vertices.Add(start.z);
                            vertices.Add(end.x);
                            vertices.Add(end.y);
                            vertices.Add(end.z);
                        }
                    }
            }
        }
        else
        {
            var position = geometry.attributes.position;
            double l = position.count / 3.0;
            for (int i = 0; i < l; i++)
                for (int j = 0; j < 3; j++)
                {
                    int index1 = 3 * i + j;
                    int index2 = 3 * i + ((j + 1) % 3);
                    start.fromBufferAttribute(position, index1);
                    end.fromBufferAttribute(position, index2);
                    if (IsUniqueEdge(start, end, edges))
                    {
                        vertices.Add(start.x);
                        vertices.Add(start.y);
                        vertices.Add(start.z);
                        vertices.Add(end.x);
                        vertices.Add(end.y);
                        vertices.Add(end.z);
                    }
                }
        }
        setAttribute("position", new Float32BufferAttribute(vertices, 3));
    }

    private static string N(double d) => d == 0 ? "0" : JsMath.NumberToString(d);   // JS prints -0 as "0"

    private static bool IsUniqueEdge(Vector3 start, Vector3 end, HashSet<string> edges)
    {
        string hash1 = N(start.x) + "," + N(start.y) + "," + N(start.z) + "-" + N(end.x) + "," + N(end.y) + "," + N(end.z);
        string hash2 = N(end.x) + "," + N(end.y) + "," + N(end.z) + "-" + N(start.x) + "," + N(start.y) + "," + N(start.z);
        if (edges.Contains(hash1) || edges.Contains(hash2))
            return false;
        edges.Add(hash1);
        edges.Add(hash2);
        return true;
    }
}
