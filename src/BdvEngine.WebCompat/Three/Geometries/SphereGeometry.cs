namespace BdvEngine.Three;

/// <summary>three.js <c>SphereGeometry(radius, widthSegments, heightSegments, phiStart, phiLength, thetaStart, thetaLength)</c>.</summary>
public class SphereGeometry : BufferGeometry
{
    public readonly (double radius, double widthSegments, double heightSegments, double phiStart, double phiLength, double thetaStart, double thetaLength) parameters;
    /// <summary>three's <c>clone()</c>: same class (and type/parameters), attributes copied from this geometry.</summary>
    public override SphereGeometry clone()
    {
        var p = parameters;
        return (SphereGeometry)new SphereGeometry(p.radius, p.widthSegments, p.heightSegments, p.phiStart, p.phiLength, p.thetaStart, p.thetaLength).copy(this);
    }

    public SphereGeometry(double radius = 1, double widthSegments = 32, double heightSegments = 16, double phiStart = 0, double phiLength = Math.PI * 2, double thetaStart = 0, double thetaLength = Math.PI)
    {
        type = "SphereGeometry";
        parameters = (radius, widthSegments, heightSegments, phiStart, phiLength, thetaStart, thetaLength);
        int ws = (int)Math.Max(3, Math.Floor(widthSegments));
        int hs = (int)Math.Max(2, Math.Floor(heightSegments));
        double thetaEnd = Math.Min(thetaStart + thetaLength, Math.PI);
        int index = 0;
        var grid = new List<int[]>();
        var vertex = new Vector3();
        var normal = new Vector3();
        var indices = new List<int>();
        var vertices = new List<double>();
        var normals = new List<double>();
        var uvs = new List<double>();
        for (int iy = 0; iy <= hs; iy++)
        {
            var verticesRow = new int[ws + 1];
            double v = (double)iy / hs;
            double theta = thetaStart + v * thetaLength;
            double y = radius * Math.Cos(theta);
            double ringRadius = Math.Sqrt(radius * radius - y * y);
            double uOffset = 0;
            if (iy == 0 && thetaStart == 0)
                uOffset = 0.5 / ws;
            else if (iy == hs && thetaEnd == Math.PI)
                uOffset = -0.5 / ws;
            for (int ix = 0; ix <= ws; ix++)
            {
                double u = (double)ix / ws;
                double phi = phiStart + u * phiLength;
                vertex.x = -ringRadius * Math.Cos(phi);
                vertex.y = y;
                vertex.z = ringRadius * Math.Sin(phi);
                vertices.Add(vertex.x);
                vertices.Add(vertex.y);
                vertices.Add(vertex.z);
                normal.copy(vertex).normalize();
                normals.Add(normal.x);
                normals.Add(normal.y);
                normals.Add(normal.z);
                uvs.Add(u + uOffset);
                uvs.Add(1 - v);
                verticesRow[ix] = index++;
            }
            grid.Add(verticesRow);
        }
        for (int iy = 0; iy < hs; iy++)
            for (int ix = 0; ix < ws; ix++)
            {
                int a = grid[iy][ix + 1];
                int b = grid[iy][ix];
                int c = grid[iy + 1][ix];
                int d = grid[iy + 1][ix + 1];
                if (iy != 0 || thetaStart > 0)
                {
                    indices.Add(a);
                    indices.Add(b);
                    indices.Add(d);
                }
                if (iy != hs - 1 || thetaEnd < Math.PI)
                {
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
