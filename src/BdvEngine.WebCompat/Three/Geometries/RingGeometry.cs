namespace BdvEngine.Three;

/// <summary>three.js <c>RingGeometry(innerRadius, outerRadius, thetaSegments, phiSegments, thetaStart, thetaLength)</c> —
/// an annulus in the XY plane facing +Z.</summary>
public class RingGeometry : BufferGeometry
{
    public readonly (double innerRadius, double outerRadius, double thetaSegments, double phiSegments, double thetaStart, double thetaLength) parameters;
    /// <summary>three's <c>clone()</c>: same class (and type/parameters), attributes copied from this geometry.</summary>
    public override RingGeometry clone()
    {
        var p = parameters;
        return (RingGeometry)new RingGeometry(p.innerRadius, p.outerRadius, p.thetaSegments, p.phiSegments, p.thetaStart, p.thetaLength).copy(this);
    }

    public RingGeometry(double innerRadius = 0.5, double outerRadius = 1, double thetaSegments = 32, double phiSegments = 1, double thetaStart = 0, double thetaLength = Math.PI * 2)
    {
        type = "RingGeometry";
        parameters = (innerRadius, outerRadius, thetaSegments, phiSegments, thetaStart, thetaLength);
        thetaSegments = Math.Max(3, thetaSegments);
        phiSegments = Math.Max(1, phiSegments);
        var indices = new List<int>();
        var vertices = new List<double>();
        var normals = new List<double>();
        var uvs = new List<double>();
        double radius = innerRadius;
        double radiusStep = (outerRadius - innerRadius) / phiSegments;
        var vertex = new Vector3();
        var uv = new Vector2();
        for (int j = 0; j <= phiSegments; j++)
        {
            for (int i = 0; i <= thetaSegments; i++)
            {
                double segment = thetaStart + i / thetaSegments * thetaLength;
                vertex.x = radius * Math.Cos(segment);
                vertex.y = radius * Math.Sin(segment);
                vertices.Add(vertex.x);
                vertices.Add(vertex.y);
                vertices.Add(vertex.z);
                normals.Add(0);
                normals.Add(0);
                normals.Add(1);
                uv.x = (vertex.x / outerRadius + 1) / 2;
                uv.y = (vertex.y / outerRadius + 1) / 2;
                uvs.Add(uv.x);
                uvs.Add(uv.y);
            }
            radius += radiusStep;
        }
        for (int j = 0; j < phiSegments; j++)
        {
            double thetaSegmentLevel = j * (thetaSegments + 1);
            for (int i = 0; i < thetaSegments; i++)
            {
                // JS numbers: fractional segment counts give fractional indices, truncated when stored in the Uint16Array
                double segment = i + thetaSegmentLevel;
                int a = (int)segment;
                int b = (int)(segment + thetaSegments + 1);
                int c = (int)(segment + thetaSegments + 2);
                int d = (int)(segment + 1);
                indices.Add(a);
                indices.Add(b);
                indices.Add(d);
                indices.Add(b);
                indices.Add(c);
                indices.Add(d);
            }
        }
        setIndex(indices);
        setAttribute("position", new Float32BufferAttribute(vertices, 3));
        setAttribute("normal", new Float32BufferAttribute(normals, 3));
        setAttribute("uv", new Float32BufferAttribute(uvs, 2));
    }
}
