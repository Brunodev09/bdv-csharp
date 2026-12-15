namespace BdvEngine.Three;

/// <summary>three.js <c>CylinderGeometry(radiusTop, radiusBottom, height, radialSegments, heightSegments, openEnded,
/// thetaStart, thetaLength)</c> — groups: 0 torso, 1 top cap, 2 bottom cap.</summary>
public class CylinderGeometry : BufferGeometry
{
    public readonly (double radiusTop, double radiusBottom, double height, double radialSegments, double heightSegments, bool openEnded, double thetaStart, double thetaLength) parameters;
    /// <summary>three's <c>clone()</c>: same class (and type/parameters), attributes copied from this geometry.</summary>
    public override CylinderGeometry clone()
    {
        var p = parameters;
        return (CylinderGeometry)new CylinderGeometry(p.radiusTop, p.radiusBottom, p.height, p.radialSegments, p.heightSegments, p.openEnded, p.thetaStart, p.thetaLength).copy(this);
    }

    public CylinderGeometry(double radiusTop = 1, double radiusBottom = 1, double height = 1, double radialSegments = 32, double heightSegments = 1, bool openEnded = false, double thetaStart = 0, double thetaLength = Math.PI * 2)
    {
        type = "CylinderGeometry";
        parameters = (radiusTop, radiusBottom, height, radialSegments, heightSegments, openEnded, thetaStart, thetaLength);
        int rs = (int)Math.Floor(radialSegments);
        int hs = (int)Math.Floor(heightSegments);
        var indices = new List<int>();
        var vertices = new List<double>();
        var normals = new List<double>();
        var uvs = new List<double>();
        int index = 0;
        var indexArray = new List<int[]>();
        double halfHeight = height / 2;
        int groupStart = 0;

        GenerateTorso();
        if (!openEnded)
        {
            if (radiusTop > 0)
                GenerateCap(true);
            if (radiusBottom > 0)
                GenerateCap(false);
        }
        setIndex(indices);
        setAttribute("position", new Float32BufferAttribute(vertices, 3));
        setAttribute("normal", new Float32BufferAttribute(normals, 3));
        setAttribute("uv", new Float32BufferAttribute(uvs, 2));

        void GenerateTorso()
        {
            var normal = new Vector3();
            var vertex = new Vector3();
            int groupCount = 0;
            double slope = (radiusBottom - radiusTop) / height;
            for (int y = 0; y <= hs; y++)
            {
                var indexRow = new int[rs + 1];
                double v = (double)y / hs;
                double radius = v * (radiusBottom - radiusTop) + radiusTop;
                for (int x = 0; x <= rs; x++)
                {
                    double u = (double)x / rs;
                    double theta = u * thetaLength + thetaStart;
                    double sinTheta = Math.Sin(theta), cosTheta = Math.Cos(theta);
                    vertex.x = radius * sinTheta;
                    vertex.y = -v * height + halfHeight;
                    vertex.z = radius * cosTheta;
                    vertices.Add(vertex.x);
                    vertices.Add(vertex.y);
                    vertices.Add(vertex.z);
                    normal.set(sinTheta, slope, cosTheta).normalize();
                    normals.Add(normal.x);
                    normals.Add(normal.y);
                    normals.Add(normal.z);
                    uvs.Add(u);
                    uvs.Add(1 - v);
                    indexRow[x] = index++;
                }
                indexArray.Add(indexRow);
            }
            for (int x = 0; x < rs; x++)
                for (int y = 0; y < hs; y++)
                {
                    int a = indexArray[y][x];
                    int b = indexArray[y + 1][x];
                    int c = indexArray[y + 1][x + 1];
                    int d = indexArray[y][x + 1];
                    if (radiusTop > 0 || y != 0)
                    {
                        indices.Add(a);
                        indices.Add(b);
                        indices.Add(d);
                        groupCount += 3;
                    }
                    if (radiusBottom > 0 || y != hs - 1)
                    {
                        indices.Add(b);
                        indices.Add(c);
                        indices.Add(d);
                        groupCount += 3;
                    }
                }
            addGroup(groupStart, groupCount, 0);
            groupStart += groupCount;
        }

        void GenerateCap(bool top)
        {
            int centerIndexStart = index;
            var uv = new Vector2();
            var vertex = new Vector3();
            int groupCount = 0;
            double radius = top ? radiusTop : radiusBottom;
            double sign = top ? 1 : -1;
            for (int x = 1; x <= rs; x++)
            {
                vertices.Add(0);
                vertices.Add(halfHeight * sign);
                vertices.Add(0);
                normals.Add(0);
                normals.Add(sign);
                normals.Add(0);
                uvs.Add(0.5);
                uvs.Add(0.5);
                index++;
            }
            int centerIndexEnd = index;
            for (int x = 0; x <= rs; x++)
            {
                double u = (double)x / rs;
                double theta = u * thetaLength + thetaStart;
                double cosTheta = Math.Cos(theta), sinTheta = Math.Sin(theta);
                vertex.x = radius * sinTheta;
                vertex.y = halfHeight * sign;
                vertex.z = radius * cosTheta;
                vertices.Add(vertex.x);
                vertices.Add(vertex.y);
                vertices.Add(vertex.z);
                normals.Add(0);
                normals.Add(sign);
                normals.Add(0);
                uv.x = (cosTheta * 0.5) + 0.5;
                uv.y = (sinTheta * 0.5 * sign) + 0.5;
                uvs.Add(uv.x);
                uvs.Add(uv.y);
                index++;
            }
            for (int x = 0; x < rs; x++)
            {
                int c = centerIndexStart + x;
                int i = centerIndexEnd + x;
                if (top)
                {
                    indices.Add(i);
                    indices.Add(i + 1);
                    indices.Add(c);
                }
                else
                {
                    indices.Add(i + 1);
                    indices.Add(i);
                    indices.Add(c);
                }
                groupCount += 3;
            }
            addGroup(groupStart, groupCount, top ? 1 : 2);
            groupStart += groupCount;
        }
    }
}

/// <summary>three.js <c>ConeGeometry(radius, height, radialSegments, heightSegments, openEnded, thetaStart, thetaLength)</c> —
/// a <see cref="CylinderGeometry"/> with radiusTop 0.</summary>
public class ConeGeometry : CylinderGeometry
{
    public new readonly (double radius, double height, double radialSegments, double heightSegments, bool openEnded, double thetaStart, double thetaLength) parameters;
    /// <summary>three's <c>clone()</c>: same class (and type/parameters), attributes copied from this geometry.</summary>
    public override ConeGeometry clone()
    {
        var p = parameters;
        return (ConeGeometry)new ConeGeometry(p.radius, p.height, p.radialSegments, p.heightSegments, p.openEnded, p.thetaStart, p.thetaLength).copy(this);
    }

    public ConeGeometry(double radius = 1, double height = 1, double radialSegments = 32, double heightSegments = 1, bool openEnded = false, double thetaStart = 0, double thetaLength = Math.PI * 2)
        : base(0, radius, height, radialSegments, heightSegments, openEnded, thetaStart, thetaLength)
    {
        type = "ConeGeometry";
        parameters = (radius, height, radialSegments, heightSegments, openEnded, thetaStart, thetaLength);
    }
}
