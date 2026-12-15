using System.Reflection;

namespace BdvEngine.Three;

/// <summary>UV generator for <see cref="ExtrudeGeometry"/> (three's <c>options.UVGenerator</c> object). <c>vertices</c> is the
/// flat position list built so far; indices are vertex indices into it.</summary>
public interface IUVGenerator
{
    List<Vector2> generateTopUV(BufferGeometry geometry, List<double> vertices, int indexA, int indexB, int indexC);
    List<Vector2> generateSideWallUV(BufferGeometry geometry, List<double> vertices, int indexA, int indexB, int indexC, int indexD);
}

/// <summary>three's default <c>WorldUVGenerator</c> (lid UVs = world XY, side walls = XZ or YZ).</summary>
public sealed class WorldUVGenerator : IUVGenerator
{
    public static readonly WorldUVGenerator instance = new();

    public List<Vector2> generateTopUV(BufferGeometry geometry, List<double> vertices, int indexA, int indexB, int indexC)
    {
        double a_x = vertices[indexA * 3], a_y = vertices[indexA * 3 + 1];
        double b_x = vertices[indexB * 3], b_y = vertices[indexB * 3 + 1];
        double c_x = vertices[indexC * 3], c_y = vertices[indexC * 3 + 1];
        return new List<Vector2> { new(a_x, a_y), new(b_x, b_y), new(c_x, c_y) };
    }

    public List<Vector2> generateSideWallUV(BufferGeometry geometry, List<double> vertices, int indexA, int indexB, int indexC, int indexD)
    {
        double a_x = vertices[indexA * 3], a_y = vertices[indexA * 3 + 1], a_z = vertices[indexA * 3 + 2];
        double b_x = vertices[indexB * 3], b_y = vertices[indexB * 3 + 1], b_z = vertices[indexB * 3 + 2];
        double c_x = vertices[indexC * 3], c_y = vertices[indexC * 3 + 1], c_z = vertices[indexC * 3 + 2];
        double d_x = vertices[indexD * 3], d_y = vertices[indexD * 3 + 1], d_z = vertices[indexD * 3 + 2];
        if (Math.Abs(a_y - b_y) < Math.Abs(a_x - b_x))
            return new List<Vector2> { new(a_x, 1 - a_z), new(b_x, 1 - b_z), new(c_x, 1 - c_z), new(d_x, 1 - d_z) };
        return new List<Vector2> { new(a_y, 1 - a_z), new(b_y, 1 - b_z), new(c_y, 1 - c_z), new(d_y, 1 - d_z) };
    }
}

/// <summary>Options of <see cref="ExtrudeGeometry"/> (three's options object; unset = three's default).</summary>
public class ExtrudeGeometryOptions
{
    /// <summary>Points on the curves (default 12).</summary>
    public double? curveSegments;
    /// <summary>Points along the depth / path (default 1).</summary>
    public double? steps;
    /// <summary>Extrusion depth (default 1).</summary>
    public double? depth;
    /// <summary>Default true (forced false when <see cref="extrudePath"/> is set).</summary>
    public bool? bevelEnabled;
    /// <summary>Default 0.2.</summary>
    public double? bevelThickness;
    /// <summary>Default bevelThickness − 0.1.</summary>
    public double? bevelSize;
    /// <summary>Default 0.</summary>
    public double? bevelOffset;
    /// <summary>Default 3.</summary>
    public double? bevelSegments;
    /// <summary>A 3D path to extrude along.</summary>
    public Curve<Vector3>? extrudePath;
    /// <summary>Default <see cref="WorldUVGenerator"/>.</summary>
    public IUVGenerator? UVGenerator;

    /// <summary>Reads options from an anonymous object (<c>new { depth = 1, bevelEnabled = false }</c>), any object with those
    /// public fields/properties, or an <c>IDictionary&lt;string, object&gt;</c> (e.g. an ExpandoObject).</summary>
    public static ExtrudeGeometryOptions From(object? source)
    {
        if (source is ExtrudeGeometryOptions o)
            return o;
        var r = new ExtrudeGeometryOptions();
        if (source == null)
            return r;
        bool Get(string name, out object? value)
        {
            if (source is IDictionary<string, object?> d)
                return d.TryGetValue(name, out value);
            if (source is System.Collections.IDictionary nd)
            {
                value = nd.Contains(name) ? nd[name] : null;
                return nd.Contains(name);
            }
            var t = source.GetType();
            var p = t.GetProperty(name, BindingFlags.Public | BindingFlags.Instance);
            if (p != null)
            {
                value = p.GetValue(source);
                return true;
            }
            var f = t.GetField(name, BindingFlags.Public | BindingFlags.Instance);
            if (f != null)
            {
                value = f.GetValue(source);
                return true;
            }
            value = null;
            return false;
        }
        double? Num(string name) => Get(name, out var v) && v != null ? TypedArray.ToNumber(v) : null;
        r.curveSegments = Num("curveSegments");
        r.steps = Num("steps");
        r.depth = Num("depth");
        if (Get("bevelEnabled", out var be) && be != null)
            r.bevelEnabled = be is bool b ? b : TypedArray.ToNumber(be) != 0;
        r.bevelThickness = Num("bevelThickness");
        r.bevelSize = Num("bevelSize");
        r.bevelOffset = Num("bevelOffset");
        r.bevelSegments = Num("bevelSegments");
        if (Get("extrudePath", out var ep))
            r.extrudePath = ep as Curve<Vector3>;
        if (Get("UVGenerator", out var uv))
            r.UVGenerator = uv as IUVGenerator;
        return r;
    }
}

/// <summary>three.js <c>ExtrudeGeometry(shapes, options)</c>: extrudes shape(s) along Z (or along
/// <c>options.extrudePath</c>), with optional bevel. Non-indexed; per shape adds group 0 (lids) and group 1 (sides);
/// normals from <c>computeVertexNormals</c>. Options: an <see cref="ExtrudeGeometryOptions"/> or an anonymous object.</summary>
public class ExtrudeGeometry : BufferGeometry
{
    /// <summary><c>shapes</c> is the <see cref="Shape"/> or the list of shapes passed in.</summary>
    public readonly (object shapes, ExtrudeGeometryOptions options) parameters;
    /// <summary>three's <c>clone()</c>: same class (and type/parameters), attributes copied from this geometry.</summary>
    public override ExtrudeGeometry clone() => (ExtrudeGeometry)(parameters.shapes is IList<Shape> l ? new ExtrudeGeometry(l, parameters.options) : new ExtrudeGeometry((Shape)parameters.shapes, parameters.options)).copy(this);

    private static Shape DefaultShape() => new(new List<Vector2> { new(0.5, 0.5), new(-0.5, 0.5), new(-0.5, -0.5), new(0.5, -0.5) });

    public ExtrudeGeometry(Shape? shapes = null, ExtrudeGeometryOptions? options = null) : this(shapes ?? DefaultShape(), null, options ?? new ExtrudeGeometryOptions()) { }
    public ExtrudeGeometry(IList<Shape> shapes, ExtrudeGeometryOptions? options = null) : this(shapes, shapes, options ?? new ExtrudeGeometryOptions()) { }
    /// <summary>Options as an anonymous object, e.g. <c>new ExtrudeGeometry(shape, new { depth = 2, bevelEnabled = false })</c>.</summary>
    public ExtrudeGeometry(Shape shapes, object options) : this(shapes, null, ExtrudeGeometryOptions.From(options)) { }
    public ExtrudeGeometry(IList<Shape> shapes, object options) : this(shapes, shapes, ExtrudeGeometryOptions.From(options)) { }

    private ExtrudeGeometry(object shapesArg, IList<Shape>? list, ExtrudeGeometryOptions options)
    {
        type = "ExtrudeGeometry";
        parameters = (shapesArg, options);
        var shapes = list ?? new List<Shape> { (Shape)shapesArg };
        var verticesArray = new List<double>();
        var uvArray = new List<double>();
        for (int i = 0, l = shapes.Count; i < l; i++)
            AddShape(shapes[i]);
        setAttribute("position", new Float32BufferAttribute(verticesArray, 3));
        setAttribute("uv", new Float32BufferAttribute(uvArray, 2));
        computeVertexNormals();

        void AddShape(Shape shape)
        {
            var placeholder = new List<double>();
            double curveSegments = options.curveSegments ?? 12;
            double steps = options.steps ?? 1;
            double depth = options.depth ?? 1;
            bool bevelEnabled = options.bevelEnabled ?? true;
            double bevelThickness = options.bevelThickness ?? 0.2;
            double bevelSize = options.bevelSize ?? bevelThickness - 0.1;
            double bevelOffset = options.bevelOffset ?? 0;
            double bevelSegments = options.bevelSegments ?? 3;
            var extrudePath = options.extrudePath;
            var uvgen = options.UVGenerator ?? WorldUVGenerator.instance;
            List<Vector3>? extrudePts = null;
            bool extrudeByPath = false;
            FrenetFrames? splineTube = null;
            Vector3 binormal = new(), normal = new(), position2 = new();
            if (extrudePath != null)
            {
                extrudePts = extrudePath.getSpacedPoints(steps);
                extrudeByPath = true;
                bevelEnabled = false;   // bevels not supported for path extrusion
                bool isClosed = extrudePath is CatmullRomCurve3 crc && crc.closed;
                splineTube = extrudePath.computeFrenetFrames(steps, isClosed);
            }
            if (!bevelEnabled)
            {
                bevelSegments = 0;
                bevelThickness = 0;
                bevelSize = 0;
                bevelOffset = 0;
            }
            var shapePoints = shape.extractPoints(curveSegments);
            var vertices = shapePoints.shape;
            var holes = shapePoints.holes;
            bool reverse = !ShapeUtils.isClockWise(vertices);
            if (reverse)
            {
                vertices.Reverse();
                for (int h = 0, hl = holes.Count; h < hl; h++)
                {
                    var ahole = holes[h];
                    if (ShapeUtils.isClockWise(ahole))
                        ahole.Reverse();
                }
            }

            MergeOverlappingPoints(vertices);
            foreach (var h in holes)
                MergeOverlappingPoints(h);
            int numHoles = holes.Count;
            var contour = vertices;   // vertices has all points but contour has only points of circumference
            for (int h = 0; h < numHoles; h++)
            {
                var concat = new List<Vector2>(vertices);
                concat.AddRange(holes[h]);
                vertices = concat;
            }
            int vlen = vertices.Count;

            var contourMovements = new List<Vector2>();
            for (int i = 0, il = contour.Count, j = il - 1, k = i + 1; i < il; i++, j++, k++)
            {
                if (j == il)
                    j = 0;
                if (k == il)
                    k = 0;
                contourMovements.Add(GetBevelVec(contour[i], contour[j], contour[k]));
            }
            var holesMovements = new List<List<Vector2>>();
            List<Vector2> oneHoleMovements;
            var verticesMovements = new List<Vector2>(contourMovements);
            for (int h = 0, hl = numHoles; h < hl; h++)
            {
                var ahole = holes[h];
                oneHoleMovements = new List<Vector2>();
                for (int i = 0, il = ahole.Count, j = il - 1, k = i + 1; i < il; i++, j++, k++)
                {
                    if (j == il)
                        j = 0;
                    if (k == il)
                        k = 0;
                    oneHoleMovements.Add(GetBevelVec(ahole[i], ahole[j], ahole[k]));
                }
                holesMovements.Add(oneHoleMovements);
                verticesMovements.AddRange(oneHoleMovements);
            }

            List<int[]> faces;
            if (bevelSegments == 0)
                faces = ShapeUtils.triangulateShape(contour, holes);
            else
            {
                var contractedContourVertices = new List<Vector2>();
                var expandedHoleVertices = new List<List<Vector2>>();
                for (double b = 0; b < bevelSegments; b++)
                {
                    double t = b / bevelSegments;
                    double z = bevelThickness * Math.Cos(t * Math.PI / 2);
                    double bs1 = bevelSize * Math.Sin(t * Math.PI / 2) + bevelOffset;
                    for (int i = 0, il = contour.Count; i < il; i++)
                    {
                        var vert = ScalePt2(contour[i], contourMovements[i], bs1);
                        V(vert.x, vert.y, -z);
                        if (t == 0)
                            contractedContourVertices.Add(vert);
                    }
                    for (int h = 0, hl = numHoles; h < hl; h++)
                    {
                        var ahole = holes[h];
                        oneHoleMovements = holesMovements[h];
                        var oneHoleVertices = new List<Vector2>();
                        for (int i = 0, il = ahole.Count; i < il; i++)
                        {
                            var vert = ScalePt2(ahole[i], oneHoleMovements[i], bs1);
                            V(vert.x, vert.y, -z);
                            if (t == 0)
                                oneHoleVertices.Add(vert);
                        }
                        if (t == 0)
                            expandedHoleVertices.Add(oneHoleVertices);
                    }
                }
                faces = ShapeUtils.triangulateShape(contractedContourVertices, expandedHoleVertices);
            }
            int flen = faces.Count;
            double bs = bevelSize + bevelOffset;

            for (int i = 0; i < vlen; i++)
            {
                var vert = bevelEnabled ? ScalePt2(vertices[i], verticesMovements[i], bs) : vertices[i];
                if (!extrudeByPath)
                    V(vert.x, vert.y, 0);
                else
                {
                    normal.copy(splineTube!.normals[0]).multiplyScalar(vert.x);
                    binormal.copy(splineTube.binormals[0]).multiplyScalar(vert.y);
                    position2.copy(extrudePts![0]).add(normal).add(binormal);
                    V(position2.x, position2.y, position2.z);
                }
            }
            for (int s = 1; s <= steps; s++)
                for (int i = 0; i < vlen; i++)
                {
                    var vert = bevelEnabled ? ScalePt2(vertices[i], verticesMovements[i], bs) : vertices[i];
                    if (!extrudeByPath)
                        V(vert.x, vert.y, depth / steps * s);
                    else
                    {
                        normal.copy(splineTube!.normals[s]).multiplyScalar(vert.x);
                        binormal.copy(splineTube.binormals[s]).multiplyScalar(vert.y);
                        position2.copy(extrudePts![s]).add(normal).add(binormal);
                        V(position2.x, position2.y, position2.z);
                    }
                }
            for (double b = bevelSegments - 1; b >= 0; b--)
            {
                double t = b / bevelSegments;
                double z = bevelThickness * Math.Cos(t * Math.PI / 2);
                double bs1 = bevelSize * Math.Sin(t * Math.PI / 2) + bevelOffset;
                for (int i = 0, il = contour.Count; i < il; i++)
                {
                    var vert = ScalePt2(contour[i], contourMovements[i], bs1);
                    V(vert.x, vert.y, depth + z);
                }
                for (int h = 0, hl = holes.Count; h < hl; h++)
                {
                    var ahole = holes[h];
                    oneHoleMovements = holesMovements[h];
                    for (int i = 0, il = ahole.Count; i < il; i++)
                    {
                        var vert = ScalePt2(ahole[i], oneHoleMovements[i], bs1);
                        if (!extrudeByPath)
                            V(vert.x, vert.y, depth + z);
                        else
                            V(vert.x, vert.y + extrudePts![(int)steps - 1].y, extrudePts[(int)steps - 1].x + z);
                    }
                }
            }

            BuildLidFaces();
            BuildSideFaces();

            void BuildLidFaces()
            {
                int start = verticesArray.Count / 3;
                if (bevelEnabled)
                {
                    double layer = 0;
                    int offset = (int)(vlen * layer);
                    for (int i = 0; i < flen; i++)
                    {
                        var face = faces[i];
                        F3(face[2] + offset, face[1] + offset, face[0] + offset);
                    }
                    layer = steps + bevelSegments * 2;
                    offset = (int)(vlen * layer);
                    for (int i = 0; i < flen; i++)
                    {
                        var face = faces[i];
                        F3(face[0] + offset, face[1] + offset, face[2] + offset);
                    }
                }
                else
                {
                    for (int i = 0; i < flen; i++)
                    {
                        var face = faces[i];
                        F3(face[2], face[1], face[0]);
                    }
                    int off = (int)(vlen * steps);
                    for (int i = 0; i < flen; i++)
                    {
                        var face = faces[i];
                        F3(face[0] + off, face[1] + off, face[2] + off);
                    }
                }
                addGroup(start, verticesArray.Count / 3 - start, 0);
            }

            void BuildSideFaces()
            {
                int start = verticesArray.Count / 3;
                int layeroffset = 0;
                Sidewalls(contour, layeroffset);
                layeroffset += contour.Count;
                for (int h = 0, hl = holes.Count; h < hl; h++)
                {
                    var ahole = holes[h];
                    Sidewalls(ahole, layeroffset);
                    layeroffset += ahole.Count;
                }
                addGroup(start, verticesArray.Count / 3 - start, 1);
            }

            void Sidewalls(List<Vector2> cont, int layeroffset)
            {
                int i = cont.Count;
                while (--i >= 0)
                {
                    int j = i;
                    int k = i - 1;
                    if (k < 0)
                        k = cont.Count - 1;
                    double sl = steps + bevelSegments * 2;
                    for (int s = 0; s < sl; s++)
                    {
                        int slen1 = vlen * s;
                        int slen2 = vlen * (s + 1);
                        int a = layeroffset + j + slen1, b = layeroffset + k + slen1, c = layeroffset + k + slen2, d = layeroffset + j + slen2;
                        F4(a, b, c, d);
                    }
                }
            }

            void V(double x, double y, double z)
            {
                placeholder.Add(x);
                placeholder.Add(y);
                placeholder.Add(z);
            }

            void F3(int a, int b, int c)
            {
                AddVertex(a);
                AddVertex(b);
                AddVertex(c);
                int nextIndex = verticesArray.Count / 3;
                var uvs = uvgen.generateTopUV(this, verticesArray, nextIndex - 3, nextIndex - 2, nextIndex - 1);
                AddUV(uvs[0]);
                AddUV(uvs[1]);
                AddUV(uvs[2]);
            }

            void F4(int a, int b, int c, int d)
            {
                AddVertex(a);
                AddVertex(b);
                AddVertex(d);
                AddVertex(b);
                AddVertex(c);
                AddVertex(d);
                int nextIndex = verticesArray.Count / 3;
                var uvs = uvgen.generateSideWallUV(this, verticesArray, nextIndex - 6, nextIndex - 3, nextIndex - 2, nextIndex - 1);
                AddUV(uvs[0]);
                AddUV(uvs[1]);
                AddUV(uvs[3]);
                AddUV(uvs[1]);
                AddUV(uvs[2]);
                AddUV(uvs[3]);
            }

            void AddVertex(int index)
            {
                verticesArray.Add(placeholder[index * 3 + 0]);
                verticesArray.Add(placeholder[index * 3 + 1]);
                verticesArray.Add(placeholder[index * 3 + 2]);
            }

            void AddUV(Vector2 vector2)
            {
                uvArray.Add(vector2.x);
                uvArray.Add(vector2.y);
            }
        }
    }

    private static void MergeOverlappingPoints(List<Vector2> points)
    {
        const double THRESHOLD = 1e-10;
        const double THRESHOLD_SQ = THRESHOLD * THRESHOLD;
        var prevPos = points[0];
        for (int i = 1; i <= points.Count; i++)
        {
            int currentIndex = i % points.Count;
            var currentPos = points[currentIndex];
            double dx = currentPos.x - prevPos.x;
            double dy = currentPos.y - prevPos.y;
            double distSq = dx * dx + dy * dy;
            double scalingFactorSqrt = JsMath.max(Math.Abs(currentPos.x), Math.Abs(currentPos.y), Math.Abs(prevPos.x), Math.Abs(prevPos.y));
            double thresholdSqScaled = THRESHOLD_SQ * scalingFactorSqrt * scalingFactorSqrt;
            if (distSq <= thresholdSqScaled)
            {
                points.RemoveAt(currentIndex);
                i--;
                continue;
            }
            prevPos = currentPos;
        }
    }

    private static Vector2 ScalePt2(Vector2 pt, Vector2 vec, double size) => pt.clone().addScaledVector(vec, size);

    private static Vector2 GetBevelVec(Vector2 inPt, Vector2 inPrev, Vector2 inNext)
    {
        const double EPSILON = 2.220446049250313e-16;
        double v_trans_x, v_trans_y, shrink_by;
        double v_prev_x = inPt.x - inPrev.x, v_prev_y = inPt.y - inPrev.y;
        double v_next_x = inNext.x - inPt.x, v_next_y = inNext.y - inPt.y;
        double v_prev_lensq = v_prev_x * v_prev_x + v_prev_y * v_prev_y;
        double collinear0 = v_prev_x * v_next_y - v_prev_y * v_next_x;
        if (Math.Abs(collinear0) > EPSILON)
        {
            double v_prev_len = Math.Sqrt(v_prev_lensq);
            double v_next_len = Math.Sqrt(v_next_x * v_next_x + v_next_y * v_next_y);
            double ptPrevShift_x = inPrev.x - v_prev_y / v_prev_len;
            double ptPrevShift_y = inPrev.y + v_prev_x / v_prev_len;
            double ptNextShift_x = inNext.x - v_next_y / v_next_len;
            double ptNextShift_y = inNext.y + v_next_x / v_next_len;
            double sf = ((ptNextShift_x - ptPrevShift_x) * v_next_y - (ptNextShift_y - ptPrevShift_y) * v_next_x) /
                        (v_prev_x * v_next_y - v_prev_y * v_next_x);
            v_trans_x = ptPrevShift_x + v_prev_x * sf - inPt.x;
            v_trans_y = ptPrevShift_y + v_prev_y * sf - inPt.y;
            double v_trans_lensq = v_trans_x * v_trans_x + v_trans_y * v_trans_y;
            if (v_trans_lensq <= 2)
                return new Vector2(v_trans_x, v_trans_y);
            shrink_by = Math.Sqrt(v_trans_lensq / 2);
        }
        else
        {
            bool direction_eq = false;
            if (v_prev_x > EPSILON)
            {
                if (v_next_x > EPSILON)
                    direction_eq = true;
            }
            else
            {
                if (v_prev_x < -EPSILON)
                {
                    if (v_next_x < -EPSILON)
                        direction_eq = true;
                }
                else
                {
                    if (JsMath.sign(v_prev_y) == JsMath.sign(v_next_y))
                        direction_eq = true;
                }
            }
            if (direction_eq)
            {
                v_trans_x = -v_prev_y;
                v_trans_y = v_prev_x;
                shrink_by = Math.Sqrt(v_prev_lensq);
            }
            else
            {
                v_trans_x = v_prev_x;
                v_trans_y = v_prev_y;
                shrink_by = Math.Sqrt(v_prev_lensq / 2);
            }
        }
        return new Vector2(v_trans_x / shrink_by, v_trans_y / shrink_by);
    }
}
