namespace BdvEngine.Three;

/// <summary>three.js <c>ShapeGeometry(shapes, curveSegments)</c>: triangulated flat shape(s) in the XY plane, world UVs.
/// A list of shapes gets one group per shape (material index = shape index); a single shape gets no groups.</summary>
public class ShapeGeometry : BufferGeometry
{
    /// <summary><c>shapes</c> is the <see cref="Shape"/> or the list of shapes passed in.</summary>
    public readonly (object shapes, double curveSegments) parameters;
    /// <summary>three's <c>clone()</c>: same class (and type/parameters), attributes copied from this geometry.</summary>
    public override ShapeGeometry clone() => (ShapeGeometry)(parameters.shapes is IList<Shape> l ? new ShapeGeometry(l, parameters.curveSegments) : new ShapeGeometry((Shape)parameters.shapes, parameters.curveSegments)).copy(this);

    public ShapeGeometry(Shape? shapes = null, double curveSegments = 12)
        : this((object)(shapes ?? new Shape(new List<Vector2> { new(0, 0.5), new(-0.5, -0.5), new(0.5, -0.5) })), curveSegments, false) { }

    public ShapeGeometry(IList<Shape> shapes, double curveSegments = 12) : this((object)shapes, curveSegments, true) { }

    private ShapeGeometry(object shapes, double curveSegments, bool isArray)
    {
        type = "ShapeGeometry";
        parameters = (shapes, curveSegments);
        var indices = new List<int>();
        var vertices = new List<double>();
        var normals = new List<double>();
        var uvs = new List<double>();
        int groupStart = 0;
        int groupCount = 0;
        if (!isArray)
            AddShape((Shape)shapes);
        else
        {
            var list = (IList<Shape>)shapes;
            for (int i = 0; i < list.Count; i++)
            {
                AddShape(list[i]);
                addGroup(groupStart, groupCount, i);
                groupStart += groupCount;
                groupCount = 0;
            }
        }
        setIndex(indices);
        setAttribute("position", new Float32BufferAttribute(vertices, 3));
        setAttribute("normal", new Float32BufferAttribute(normals, 3));
        setAttribute("uv", new Float32BufferAttribute(uvs, 2));

        void AddShape(Shape shape)
        {
            int indexOffset = vertices.Count / 3;
            var points = shape.extractPoints(curveSegments);
            var shapeVertices = points.shape;
            var shapeHoles = points.holes;
            if (!ShapeUtils.isClockWise(shapeVertices))
                shapeVertices.Reverse();
            for (int i = 0, l = shapeHoles.Count; i < l; i++)
            {
                var shapeHole = shapeHoles[i];
                if (ShapeUtils.isClockWise(shapeHole))
                    shapeHole.Reverse();
            }
            var faces = ShapeUtils.triangulateShape(shapeVertices, shapeHoles);
            var allVertices = new List<Vector2>(shapeVertices);
            for (int i = 0, l = shapeHoles.Count; i < l; i++)
                allVertices.AddRange(shapeHoles[i]);
            for (int i = 0, l = allVertices.Count; i < l; i++)
            {
                var vertex = allVertices[i];
                vertices.Add(vertex.x);
                vertices.Add(vertex.y);
                vertices.Add(0);
                normals.Add(0);
                normals.Add(0);
                normals.Add(1);
                uvs.Add(vertex.x);
                uvs.Add(vertex.y);   // world uvs
            }
            for (int i = 0, l = faces.Count; i < l; i++)
            {
                var face = faces[i];
                indices.Add(face[0] + indexOffset);
                indices.Add(face[1] + indexOffset);
                indices.Add(face[2] + indexOffset);
                groupCount += 3;
            }
        }
    }
}
