namespace BdvEngine.Three;

/// <summary>three.js <c>TorusGeometry(radius, tube, radialSegments, tubularSegments, arc, thetaStart, thetaLength)</c>.</summary>
public class TorusGeometry : BufferGeometry
{
    public readonly (double radius, double tube, double radialSegments, double tubularSegments, double arc, double thetaStart, double thetaLength) parameters;
    /// <summary>three's <c>clone()</c>: same class (and type/parameters), attributes copied from this geometry.</summary>
    public override TorusGeometry clone()
    {
        var p = parameters;
        return (TorusGeometry)new TorusGeometry(p.radius, p.tube, p.radialSegments, p.tubularSegments, p.arc, p.thetaStart, p.thetaLength).copy(this);
    }

    public TorusGeometry(double radius = 1, double tube = 0.4, double radialSegments = 12, double tubularSegments = 48, double arc = Math.PI * 2, double thetaStart = 0, double thetaLength = Math.PI * 2)
    {
        type = "TorusGeometry";
        parameters = (radius, tube, radialSegments, tubularSegments, arc, thetaStart, thetaLength);
        int rs = (int)Math.Floor(radialSegments);
        int ts = (int)Math.Floor(tubularSegments);
        var indices = new List<int>();
        var vertices = new List<double>();
        var normals = new List<double>();
        var uvs = new List<double>();
        var center = new Vector3();
        var vertex = new Vector3();
        var normal = new Vector3();
        for (int j = 0; j <= rs; j++)
        {
            double v = thetaStart + ((double)j / rs) * thetaLength;
            for (int i = 0; i <= ts; i++)
            {
                double u = (double)i / ts * arc;
                vertex.x = (radius + tube * Math.Cos(v)) * Math.Cos(u);
                vertex.y = (radius + tube * Math.Cos(v)) * Math.Sin(u);
                vertex.z = tube * Math.Sin(v);
                vertices.Add(vertex.x);
                vertices.Add(vertex.y);
                vertices.Add(vertex.z);
                center.x = radius * Math.Cos(u);
                center.y = radius * Math.Sin(u);
                normal.subVectors(vertex, center).normalize();
                normals.Add(normal.x);
                normals.Add(normal.y);
                normals.Add(normal.z);
                uvs.Add((double)i / ts);
                uvs.Add((double)j / rs);
            }
        }
        for (int j = 1; j <= rs; j++)
            for (int i = 1; i <= ts; i++)
            {
                int a = (ts + 1) * j + i - 1;
                int b = (ts + 1) * (j - 1) + i - 1;
                int c = (ts + 1) * (j - 1) + i;
                int d = (ts + 1) * j + i;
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
