namespace BdvEngine.Three;

/// <summary>three.js <c>CircleGeometry(radius, segments, thetaStart, thetaLength)</c> — a disc (or sector) in the XY plane
/// facing +Z (center vertex first, like three; <c>segments</c> is clamped to ≥ 3 but not floored, as in three).</summary>
public class CircleGeometry : BufferGeometry
{
    public readonly (double radius, double segments, double thetaStart, double thetaLength) parameters;
    /// <summary>three's <c>clone()</c>: same class (and type/parameters), attributes copied from this geometry.</summary>
    public override CircleGeometry clone()
    {
        var p = parameters;
        return (CircleGeometry)new CircleGeometry(p.radius, p.segments, p.thetaStart, p.thetaLength).copy(this);
    }

    public CircleGeometry(double radius = 1, double segments = 32, double thetaStart = 0, double thetaLength = Math.PI * 2)
    {
        type = "CircleGeometry";
        parameters = (radius, segments, thetaStart, thetaLength);
        segments = Math.Max(3, segments);
        var indices = new List<int>();
        var vertices = new List<double>();
        var normals = new List<double>();
        var uvs = new List<double>();
        var vertex = new Vector3();
        var uv = new Vector2();
        vertices.Add(0);
        vertices.Add(0);
        vertices.Add(0);
        normals.Add(0);
        normals.Add(0);
        normals.Add(1);
        uvs.Add(0.5);
        uvs.Add(0.5);
        for (int s = 0, i = 3; s <= segments; s++, i += 3)
        {
            double segment = thetaStart + s / segments * thetaLength;
            vertex.x = radius * Math.Cos(segment);
            vertex.y = radius * Math.Sin(segment);
            vertices.Add(vertex.x);
            vertices.Add(vertex.y);
            vertices.Add(vertex.z);
            normals.Add(0);
            normals.Add(0);
            normals.Add(1);
            uv.x = (vertices[i] / radius + 1) / 2;
            uv.y = (vertices[i + 1] / radius + 1) / 2;
            uvs.Add(uv.x);
            uvs.Add(uv.y);
        }
        for (int i = 1; i <= segments; i++)
        {
            indices.Add(i);
            indices.Add(i + 1);
            indices.Add(0);
        }
        setIndex(indices);
        setAttribute("position", new Float32BufferAttribute(vertices, 3));
        setAttribute("normal", new Float32BufferAttribute(normals, 3));
        setAttribute("uv", new Float32BufferAttribute(uvs, 2));
    }
}
