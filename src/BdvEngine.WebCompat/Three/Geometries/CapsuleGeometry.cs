namespace BdvEngine.Three;

/// <summary>three.js <c>CapsuleGeometry(radius, height, capSegments, radialSegments, heightSegments)</c> (r186 layout:
/// one lathe-like grid from the bottom pole to the top pole, arc-length v).</summary>
public class CapsuleGeometry : BufferGeometry
{
    public readonly (double radius, double height, double capSegments, double radialSegments, double heightSegments) parameters;
    /// <summary>three's <c>clone()</c>: same class (and type/parameters), attributes copied from this geometry.</summary>
    public override CapsuleGeometry clone()
    {
        var p = parameters;
        return (CapsuleGeometry)new CapsuleGeometry(p.radius, p.height, p.capSegments, p.radialSegments, p.heightSegments).copy(this);
    }

    public CapsuleGeometry(double radius = 1, double height = 1, double capSegments = 4, double radialSegments = 8, double heightSegments = 1)
    {
        type = "CapsuleGeometry";
        parameters = (radius, height, capSegments, radialSegments, heightSegments);
        height = Math.Max(0, height);
        int cs = (int)Math.Max(1, Math.Floor(capSegments));
        int rs = (int)Math.Max(3, Math.Floor(radialSegments));
        int hs = (int)Math.Max(1, Math.Floor(heightSegments));
        var indices = new List<int>();
        var vertices = new List<double>();
        var normals = new List<double>();
        var uvs = new List<double>();
        double halfHeight = height / 2;
        double capArcLength = (Math.PI / 2) * radius;
        double cylinderPartLength = height;
        double totalArcLength = 2 * capArcLength + cylinderPartLength;
        int numVerticalSegments = cs * 2 + hs;
        int verticesPerRow = rs + 1;
        var normal = new Vector3();
        var vertex = new Vector3();
        for (int iy = 0; iy <= numVerticalSegments; iy++)
        {
            double currentArcLength, profileY, profileRadius, normalYComponent;
            if (iy <= cs)
            {
                double segmentProgress = (double)iy / cs;
                double angle = (segmentProgress * Math.PI) / 2;
                profileY = -halfHeight - radius * Math.Cos(angle);
                profileRadius = radius * Math.Sin(angle);
                normalYComponent = -radius * Math.Cos(angle);
                currentArcLength = segmentProgress * capArcLength;
            }
            else if (iy <= cs + hs)
            {
                double segmentProgress = (double)(iy - cs) / hs;
                profileY = -halfHeight + segmentProgress * height;
                profileRadius = radius;
                normalYComponent = 0;
                currentArcLength = capArcLength + segmentProgress * cylinderPartLength;
            }
            else
            {
                double segmentProgress = (double)(iy - cs - hs) / cs;
                double angle = (segmentProgress * Math.PI) / 2;
                profileY = halfHeight + radius * Math.Sin(angle);
                profileRadius = radius * Math.Cos(angle);
                normalYComponent = radius * Math.Sin(angle);
                currentArcLength = capArcLength + cylinderPartLength + segmentProgress * capArcLength;
            }
            double v = Math.Max(0, Math.Min(1, currentArcLength / totalArcLength));
            double uOffset = 0;
            if (iy == 0)
                uOffset = 0.5 / rs;
            else if (iy == numVerticalSegments)
                uOffset = -0.5 / rs;
            for (int ix = 0; ix <= rs; ix++)
            {
                double u = (double)ix / rs;
                double theta = u * Math.PI * 2;
                double sinTheta = Math.Sin(theta), cosTheta = Math.Cos(theta);
                vertex.x = -profileRadius * cosTheta;
                vertex.y = profileY;
                vertex.z = profileRadius * sinTheta;
                vertices.Add(vertex.x);
                vertices.Add(vertex.y);
                vertices.Add(vertex.z);
                normal.set(-profileRadius * cosTheta, normalYComponent, profileRadius * sinTheta);
                normal.normalize();
                normals.Add(normal.x);
                normals.Add(normal.y);
                normals.Add(normal.z);
                uvs.Add(u + uOffset);
                uvs.Add(v);
            }
            if (iy > 0)
            {
                int prevIndexRow = (iy - 1) * verticesPerRow;
                for (int ix = 0; ix < rs; ix++)
                {
                    int i1 = prevIndexRow + ix;
                    int i2 = prevIndexRow + ix + 1;
                    int i3 = iy * verticesPerRow + ix;
                    int i4 = iy * verticesPerRow + ix + 1;
                    indices.Add(i1);
                    indices.Add(i2);
                    indices.Add(i3);
                    indices.Add(i2);
                    indices.Add(i4);
                    indices.Add(i3);
                }
            }
        }
        setIndex(indices);
        setAttribute("position", new Float32BufferAttribute(vertices, 3));
        setAttribute("normal", new Float32BufferAttribute(normals, 3));
        setAttribute("uv", new Float32BufferAttribute(uvs, 2));
    }
}
