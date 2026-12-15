namespace BdvEngine.Three;

/// <summary>three.js <c>PlaneGeometry(width, height, widthSegments, heightSegments)</c> — an XY plane facing +Z.</summary>
public class PlaneGeometry : BufferGeometry
{
    public readonly (double width, double height, double widthSegments, double heightSegments) parameters;
    /// <summary>three's <c>clone()</c>: same class (and type/parameters), attributes copied from this geometry.</summary>
    public override PlaneGeometry clone()
    {
        var p = parameters;
        return (PlaneGeometry)new PlaneGeometry(p.width, p.height, p.widthSegments, p.heightSegments).copy(this);
    }

    public PlaneGeometry(double width = 1, double height = 1, double widthSegments = 1, double heightSegments = 1)
    {
        type = "PlaneGeometry";
        parameters = (width, height, widthSegments, heightSegments);
        double width_half = width / 2, height_half = height / 2;
        int gridX = (int)Math.Floor(widthSegments), gridY = (int)Math.Floor(heightSegments);
        int gridX1 = gridX + 1, gridY1 = gridY + 1;
        double segment_width = width / gridX, segment_height = height / gridY;
        var indices = new List<int>();
        var vertices = new List<double>();
        var normals = new List<double>();
        var uvs = new List<double>();
        for (int iy = 0; iy < gridY1; iy++)
        {
            double y = iy * segment_height - height_half;
            for (int ix = 0; ix < gridX1; ix++)
            {
                double x = ix * segment_width - width_half;
                vertices.Add(x);
                vertices.Add(-y);
                vertices.Add(0);
                normals.Add(0);
                normals.Add(0);
                normals.Add(1);
                uvs.Add((double)ix / gridX);
                uvs.Add(1 - ((double)iy / gridY));
            }
        }
        for (int iy = 0; iy < gridY; iy++)
            for (int ix = 0; ix < gridX; ix++)
            {
                int a = ix + gridX1 * iy;
                int b = ix + gridX1 * (iy + 1);
                int c = (ix + 1) + gridX1 * (iy + 1);
                int d = (ix + 1) + gridX1 * iy;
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
