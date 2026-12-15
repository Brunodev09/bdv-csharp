namespace BdvEngine.Three;

/// <summary>three.js addon <c>RoundedBoxGeometry(width, height, depth, segments, radius)</c>: a non-indexed box with
/// rounded edges/corners (built from a subdivided unit <see cref="BoxGeometry"/>, keeps its 6 groups).</summary>
public class RoundedBoxGeometry : BoxGeometry
{
    public new readonly (double width, double height, double depth, double segments, double radius) parameters;
    /// <summary>three's <c>clone()</c>: same class (and type/parameters), attributes copied from this geometry.</summary>
    public override RoundedBoxGeometry clone()
    {
        var p = parameters;
        return (RoundedBoxGeometry)new RoundedBoxGeometry(p.width, p.height, p.depth, p.segments, p.radius).copy(this);
    }

    public RoundedBoxGeometry(double width = 1, double height = 1, double depth = 1, double segments = 2, double radius = 0.1)
        : base(1, 1, 1, segments * 2 + 1, segments * 2 + 1, segments * 2 + 1)
    {
        double totalSegments = segments * 2 + 1;
        radius = JsMath.min(width / 2, height / 2, depth / 2, radius);
        type = "RoundedBoxGeometry";
        parameters = (width, height, depth, segments, radius);
        if (totalSegments == 1)
            return;
        var geometry2 = toNonIndexed();
        index = null;
        attributes.position = geometry2.attributes.position;
        attributes.normal = geometry2.attributes.normal;
        attributes.uv = geometry2.attributes.uv;
        var position = new Vector3();
        var normal = new Vector3();
        var box = new Vector3(width, height, depth).divideScalar(2).subScalar(radius);
        var positions = attributes.position.array;
        var normals = attributes.normal!.array;
        var uvs = attributes.uv!.array;
        double faceTris = positions.length / 6.0;
        var faceDirVector = new Vector3();
        double halfSegmentSize = 0.5 / totalSegments;
        for (int i = 0, j = 0; i < positions.length; i += 3, j += 2)
        {
            position.fromArray(positions, i);
            normal.copy(position);
            normal.x -= JsMath.sign(normal.x) * halfSegmentSize;
            normal.y -= JsMath.sign(normal.y) * halfSegmentSize;
            normal.z -= JsMath.sign(normal.z) * halfSegmentSize;
            normal.normalize();
            positions[i + 0] = box.x * JsMath.sign(position.x) + normal.x * radius;
            positions[i + 1] = box.y * JsMath.sign(position.y) + normal.y * radius;
            positions[i + 2] = box.z * JsMath.sign(position.z) + normal.z * radius;
            normals[i + 0] = normal.x;
            normals[i + 1] = normal.y;
            normals[i + 2] = normal.z;
            int side = (int)Math.Floor(i / faceTris);
            switch (side)
            {
                case 0: // right
                    faceDirVector.set(1, 0, 0);
                    uvs[j + 0] = GetUv(faceDirVector, normal, 2, 1, radius, depth);
                    uvs[j + 1] = 1.0 - GetUv(faceDirVector, normal, 1, 2, radius, height);
                    break;
                case 1: // left
                    faceDirVector.set(-1, 0, 0);
                    uvs[j + 0] = 1.0 - GetUv(faceDirVector, normal, 2, 1, radius, depth);
                    uvs[j + 1] = 1.0 - GetUv(faceDirVector, normal, 1, 2, radius, height);
                    break;
                case 2: // top
                    faceDirVector.set(0, 1, 0);
                    uvs[j + 0] = 1.0 - GetUv(faceDirVector, normal, 0, 2, radius, width);
                    uvs[j + 1] = GetUv(faceDirVector, normal, 2, 0, radius, depth);
                    break;
                case 3: // bottom
                    faceDirVector.set(0, -1, 0);
                    uvs[j + 0] = 1.0 - GetUv(faceDirVector, normal, 0, 2, radius, width);
                    uvs[j + 1] = 1.0 - GetUv(faceDirVector, normal, 2, 0, radius, depth);
                    break;
                case 4: // front
                    faceDirVector.set(0, 0, 1);
                    uvs[j + 0] = 1.0 - GetUv(faceDirVector, normal, 0, 1, radius, width);
                    uvs[j + 1] = 1.0 - GetUv(faceDirVector, normal, 1, 0, radius, height);
                    break;
                case 5: // back
                    faceDirVector.set(0, 0, -1);
                    uvs[j + 0] = GetUv(faceDirVector, normal, 0, 1, radius, width);
                    uvs[j + 1] = 1.0 - GetUv(faceDirVector, normal, 1, 0, radius, height);
                    break;
            }
        }
    }

    private static readonly Vector3 _tempNormal = new();

    /// <summary>three's <c>getUv( faceDirVector, normal, uvAxis, projectionAxis, radius, sideLength )</c> (axes as 0/1/2).</summary>
    private static double GetUv(Vector3 faceDirVector, Vector3 normal, int uvAxis, int projectionAxis, double radius, double sideLength)
    {
        double totArcLength = 2 * Math.PI * radius / 4;
        double centerLength = Math.Max(sideLength - 2 * radius, 0);
        double halfArc = Math.PI / 4;
        _tempNormal.copy(normal);
        _tempNormal.setComponent(projectionAxis, 0);
        _tempNormal.normalize();
        double arcUvRatio = 0.5 * totArcLength / (totArcLength + centerLength);
        double arcAngleRatio = 1.0 - (_tempNormal.angleTo(faceDirVector) / halfArc);
        if (JsMath.sign(_tempNormal.getComponent(uvAxis)) == 1)
            return arcAngleRatio * arcUvRatio;
        double lenUv = centerLength / (totArcLength + centerLength);
        return lenUv + arcUvRatio + arcUvRatio * (1.0 - arcAngleRatio);
    }
}
