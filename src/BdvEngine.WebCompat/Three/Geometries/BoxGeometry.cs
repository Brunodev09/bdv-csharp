namespace BdvEngine.Three;

/// <summary>three.js <c>BoxGeometry(width, height, depth, widthSegments, heightSegments, depthSegments)</c> — same
/// vertex order, UVs and 6 material groups (+x, −x, +y, −y, +z, −z).</summary>
public class BoxGeometry : BufferGeometry
{
    public readonly (double width, double height, double depth, double widthSegments, double heightSegments, double depthSegments) parameters;

    /// <summary>three's <c>clone()</c>: same class (and type/parameters), attributes copied from this geometry.</summary>
    public override BoxGeometry clone()
    {
        var p = parameters;
        return (BoxGeometry)new BoxGeometry(p.width, p.height, p.depth, p.widthSegments, p.heightSegments, p.depthSegments).copy(this);
    }

    public BoxGeometry(double width = 1, double height = 1, double depth = 1, double widthSegments = 1, double heightSegments = 1, double depthSegments = 1)
    {
        type = "BoxGeometry";
        parameters = (width, height, depth, widthSegments, heightSegments, depthSegments);
        int ws = (int)Math.Floor(widthSegments), hs = (int)Math.Floor(heightSegments), ds = (int)Math.Floor(depthSegments);
        var indices = new List<int>();
        var vertices = new List<double>();
        var normals = new List<double>();
        var uvs = new List<double>();
        int numberOfVertices = 0, groupStart = 0;

        BuildPlane(2, 1, 0, -1, -1, depth, height, width, ds, hs, 0);   // px
        BuildPlane(2, 1, 0, 1, -1, depth, height, -width, ds, hs, 1);   // nx
        BuildPlane(0, 2, 1, 1, 1, width, depth, height, ws, ds, 2);     // py
        BuildPlane(0, 2, 1, 1, -1, width, depth, -height, ws, ds, 3);   // ny
        BuildPlane(0, 1, 2, 1, -1, width, height, depth, ws, hs, 4);    // pz
        BuildPlane(0, 1, 2, -1, -1, width, height, -depth, ws, hs, 5);  // nz

        setIndex(indices);
        setAttribute("position", new Float32BufferAttribute(vertices, 3));
        setAttribute("normal", new Float32BufferAttribute(normals, 3));
        setAttribute("uv", new Float32BufferAttribute(uvs, 2));

        void BuildPlane(int u, int v, int w, double udir, double vdir, double pw, double ph, double pd, int gridX, int gridY, int materialIndex)
        {
            double segW = pw / gridX, segH = ph / gridY, wHalf = pw / 2, hHalf = ph / 2, dHalf = pd / 2;
            int gridX1 = gridX + 1, gridY1 = gridY + 1, vertexCounter = 0, groupCount = 0;
            Span<double> vec = stackalloc double[3];
            for (int iy = 0; iy < gridY1; iy++)
            {
                double y = iy * segH - hHalf;
                for (int ix = 0; ix < gridX1; ix++)
                {
                    double x = ix * segW - wHalf;
                    vec[u] = x * udir;
                    vec[v] = y * vdir;
                    vec[w] = dHalf;
                    vertices.Add(vec[0]);
                    vertices.Add(vec[1]);
                    vertices.Add(vec[2]);
                    vec[u] = 0;
                    vec[v] = 0;
                    vec[w] = pd > 0 ? 1 : -1;
                    normals.Add(vec[0]);
                    normals.Add(vec[1]);
                    normals.Add(vec[2]);
                    uvs.Add((double)ix / gridX);
                    uvs.Add(1 - (double)iy / gridY);
                    vertexCounter++;
                }
            }
            for (int iy = 0; iy < gridY; iy++)
                for (int ix = 0; ix < gridX; ix++)
                {
                    int a = numberOfVertices + ix + gridX1 * iy;
                    int b = numberOfVertices + ix + gridX1 * (iy + 1);
                    int c = numberOfVertices + (ix + 1) + gridX1 * (iy + 1);
                    int d = numberOfVertices + (ix + 1) + gridX1 * iy;
                    indices.Add(a);
                    indices.Add(b);
                    indices.Add(d);
                    indices.Add(b);
                    indices.Add(c);
                    indices.Add(d);
                    groupCount += 6;
                }
            addGroup(groupStart, groupCount, materialIndex);
            groupStart += groupCount;
            numberOfVertices += vertexCounter;
        }
    }
}
