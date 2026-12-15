namespace BdvEngine.Three;

/// <summary>three.js addon <c>ConvexHull</c> (Quickhull 3D, examples/jsm/math/ConvexHull.js). Its helper classes are nested
/// (<see cref="Face"/>, <see cref="HalfEdge"/>, <see cref="VertexNode"/>, <see cref="VertexList"/>) because the three layer
/// already has a top-level <c>Face</c>.</summary>
public class ConvexHull
{
    private const int Visible = 0;
    private const int Deleted = 1;
    private const double NumberEPSILON = 2.220446049250313e-16;

    private static readonly Vector3 _v1 = new();
    private static readonly Line3 _line3 = new();
    private static readonly Plane _plane = new();
    private static readonly Vector3 _closestPoint = new();
    private static readonly Triangle _triangle = new();

    public double tolerance = -1;
    /// <summary>The generated faces of the hull.</summary>
    public List<Face> faces = new();
    /// <summary>Faces generated within a single iteration.</summary>
    public List<Face> newFaces = new();
    public VertexList assigned = new();
    public VertexList unassigned = new();
    /// <summary>The hull's vertices (internal representation of the input points).</summary>
    public List<VertexNode> vertices = new();

    /// <summary>Computes the hull of the points (needs at least 4; the points are referenced, not copied).</summary>
    public ConvexHull setFromPoints(IList<Vector3> points)
    {
        if (points.Count >= 4)
        {
            makeEmpty();
            for (int i = 0, l = points.Count; i < l; i++)
                vertices.Add(new VertexNode(points[i]));
            _compute();
        }
        return this;
    }

    /// <summary>Hull of all world-space vertex positions of an object hierarchy.</summary>
    public ConvexHull setFromObject(Object3D obj)
    {
        var points = new List<Vector3>();
        obj.updateMatrixWorld(true);
        obj.traverse(node =>
        {
            var geometry = node.GeometryOrNull;
            if (geometry == null)
                return;
            var attribute = geometry.getAttribute("position");
            if (attribute == null)
                return;
            for (int i = 0, l = attribute.count; i < l; i++)
                points.Add(new Vector3().fromBufferAttribute(attribute, i).applyMatrix4(node.matrixWorld));
        });
        return setFromPoints(points);
    }

    public bool containsPoint(Vector3 point)
    {
        foreach (var face in faces)
        if (face.distanceToPoint(point) > tolerance)
            return false;
        return true;
    }

    public Vector3? intersectRay(Ray ray, Vector3 target)
    {
        double tNear = double.NegativeInfinity, tFar = double.PositiveInfinity;
        for (int i = 0, l = faces.Count; i < l; i++)
        {
            var face = faces[i];
            double vN = face.distanceToPoint(ray.origin);
            double vD = face.normal.dot(ray.direction);
            if (vN > 0 && vD >= 0)
                return null;
            double t = vD != 0 ? (-vN / vD) : 0;
            if (t <= 0)
                continue;
            if (vD > 0)
                tFar = Math.Min(t, tFar);
            else
                tNear = Math.Max(t, tNear);
            if (tNear > tFar)
                return null;
        }
        if (tNear != double.NegativeInfinity)
            ray.at(tNear, target);
        else
            ray.at(tFar, target);
        return target;
    }

    public bool intersectsRay(Ray ray) => intersectRay(ray, _v1) != null;

    public ConvexHull makeEmpty()
    {
        faces = new List<Face>();
        vertices = new List<VertexNode>();
        return this;
    }

    private ConvexHull _addVertexToFace(VertexNode vertex, Face face)
    {
        vertex.face = face;
        if (face.outside == null)
            assigned.append(vertex);
        else
            assigned.insertBefore(face.outside, vertex);
        face.outside = vertex;
        return this;
    }

    private ConvexHull _removeVertexFromFace(VertexNode vertex, Face face)
    {
        if (vertex == face.outside)
        {
            if (vertex.next != null && vertex.next.face == face)
                face.outside = vertex.next;
            else
                face.outside = null;
        }
        assigned.remove(vertex);
        return this;
    }

    private VertexNode? _removeAllVerticesFromFace(Face face)
    {
        if (face.outside != null)
        {
            var start = face.outside;
            var end = face.outside;
            while (end.next != null && end.next.face == face)
                end = end.next;
            assigned.removeSubList(start, end);
            start.prev = end.next = null;
            face.outside = null;
            return start;
        }
        return null;
    }

    private ConvexHull _deleteFaceVertices(Face face, Face? absorbingFace = null)
    {
        var faceVertices = _removeAllVerticesFromFace(face);
        if (faceVertices != null)
        {
            if (absorbingFace == null)
                unassigned.appendChain(faceVertices);
            else
            {
                VertexNode? vertex = faceVertices;
                do
                {
                    var nextVertex = vertex!.next;
                    double distance = absorbingFace.distanceToPoint(vertex.point);
                    if (distance > tolerance)
                        _addVertexToFace(vertex, absorbingFace);
                    else
                        unassigned.append(vertex);
                    vertex = nextVertex;
                } while (vertex != null);
            }
        }
        return this;
    }

    private ConvexHull _resolveUnassignedPoints(List<Face> newFacesList)
    {
        if (!unassigned.isEmpty())
        {
            VertexNode? vertex = unassigned.first();
            do
            {
                var nextVertex = vertex!.next;
                double maxDistance = tolerance;
                Face? maxFace = null;
                for (int i = 0; i < newFacesList.Count; i++)
                {
                    var face = newFacesList[i];
                    if (face.mark == Visible)
                    {
                        double distance = face.distanceToPoint(vertex.point);
                        if (distance > maxDistance)
                        {
                            maxDistance = distance;
                            maxFace = face;
                        }
                        if (maxDistance > 1000 * tolerance)
                            break;
                    }
                }
                if (maxFace != null)
                    _addVertexToFace(vertex, maxFace);
                vertex = nextVertex;
            } while (vertex != null);
        }
        return this;
    }

    private (VertexNode[] min, VertexNode[] max) _computeExtremes()
    {
        var min = new Vector3();
        var max = new Vector3();
        var minVertices = new VertexNode[3];
        var maxVertices = new VertexNode[3];
        for (int i = 0; i < 3; i++)
            minVertices[i] = maxVertices[i] = vertices[0];
        min.copy(vertices[0].point);
        max.copy(vertices[0].point);
        for (int i = 0, l = vertices.Count; i < l; i++)
        {
            var vertex = vertices[i];
            var point = vertex.point;
            for (int j = 0; j < 3; j++)
                if (point.getComponent(j) < min.getComponent(j))
                {
                    min.setComponent(j, point.getComponent(j));
                    minVertices[j] = vertex;
                }
            for (int j = 0; j < 3; j++)
                if (point.getComponent(j) > max.getComponent(j))
                {
                    max.setComponent(j, point.getComponent(j));
                    maxVertices[j] = vertex;
                }
        }
        tolerance = 3 * NumberEPSILON * (
            Math.Max(Math.Abs(min.x), Math.Abs(max.x)) +
            Math.Max(Math.Abs(min.y), Math.Abs(max.y)) +
            Math.Max(Math.Abs(min.z), Math.Abs(max.z)));
        return (minVertices, maxVertices);
    }

    private ConvexHull _computeInitialHull()
    {
        var verts = vertices;
        var extremes = _computeExtremes();
        var min = extremes.min;
        var max = extremes.max;
        double maxDistance = 0;
        int index = 0;
        for (int i = 0; i < 3; i++)
        {
            double distance = max[i].point.getComponent(i) - min[i].point.getComponent(i);
            if (distance > maxDistance)
            {
                maxDistance = distance;
                index = i;
            }
        }
        var v0 = min[index];
        var v1 = max[index];
        VertexNode? v2 = null, v3 = null;
        maxDistance = 0;
        _line3.set(v0.point, v1.point);
        for (int i = 0, l = vertices.Count; i < l; i++)
        {
            var vertex = verts[i];
            if (vertex != v0 && vertex != v1)
            {
                _line3.closestPointToPoint(vertex.point, true, _closestPoint);
                double distance = _closestPoint.distanceToSquared(vertex.point);
                if (distance > maxDistance)
                {
                    maxDistance = distance;
                    v2 = vertex;
                }
            }
        }
        maxDistance = -1;
        _plane.setFromCoplanarPoints(v0.point, v1.point, v2!.point);
        for (int i = 0, l = vertices.Count; i < l; i++)
        {
            var vertex = verts[i];
            if (vertex != v0 && vertex != v1 && vertex != v2)
            {
                double distance = Math.Abs(_plane.distanceToPoint(vertex.point));
                if (distance > maxDistance)
                {
                    maxDistance = distance;
                    v3 = vertex;
                }
            }
        }
        var fs = new List<Face>();
        if (_plane.distanceToPoint(v3!.point) < 0)
        {
            fs.Add(Face.create(v0, v1, v2));
            fs.Add(Face.create(v3, v1, v0));
            fs.Add(Face.create(v3, v2, v1));
            fs.Add(Face.create(v3, v0, v2));
            for (int i = 0; i < 3; i++)
            {
                int j = (i + 1) % 3;
                fs[i + 1].getEdge(2).setTwin(fs[0].getEdge(j));
                fs[i + 1].getEdge(1).setTwin(fs[j + 1].getEdge(0));
            }
        }
        else
        {
            fs.Add(Face.create(v0, v2, v1));
            fs.Add(Face.create(v3, v0, v1));
            fs.Add(Face.create(v3, v1, v2));
            fs.Add(Face.create(v3, v2, v0));
            for (int i = 0; i < 3; i++)
            {
                int j = (i + 1) % 3;
                fs[i + 1].getEdge(2).setTwin(fs[0].getEdge((3 - i) % 3));
                fs[i + 1].getEdge(0).setTwin(fs[j + 1].getEdge(1));
            }
        }
        for (int i = 0; i < 4; i++)
            faces.Add(fs[i]);
        for (int i = 0, l = verts.Count; i < l; i++)
        {
            var vertex = verts[i];
            if (vertex != v0 && vertex != v1 && vertex != v2 && vertex != v3)
            {
                maxDistance = tolerance;
                Face? maxFace = null;
                for (int j = 0; j < 4; j++)
                {
                    double distance = faces[j].distanceToPoint(vertex.point);
                    if (distance > maxDistance)
                    {
                        maxDistance = distance;
                        maxFace = faces[j];
                    }
                }
                if (maxFace != null)
                    _addVertexToFace(vertex, maxFace);
            }
        }
        return this;
    }

    private ConvexHull _reindexFaces()
    {
        var activeFaces = new List<Face>();
        foreach (var face in faces)
        if (face.mark == Visible)
            activeFaces.Add(face);
        faces = activeFaces;
        return this;
    }

    private VertexNode? _nextVertexToAdd()
    {
        if (!assigned.isEmpty())
        {
            VertexNode? eyeVertex = null;
            double maxDistance = 0;
            var eyeFace = assigned.first()!.face!;
            VertexNode? vertex = eyeFace.outside;
            do
            {
                double distance = eyeFace.distanceToPoint(vertex!.point);
                if (distance > maxDistance)
                {
                    maxDistance = distance;
                    eyeVertex = vertex;
                }
                vertex = vertex.next;
            } while (vertex != null && vertex.face == eyeFace);
            return eyeVertex;
        }
        return null;
    }

    private ConvexHull _computeHorizon(Vector3 eyePoint, HalfEdge? crossEdge, Face face, List<HalfEdge> horizon)
    {
        _deleteFaceVertices(face);
        face.mark = Deleted;
        HalfEdge edge;
        if (crossEdge == null)
            edge = crossEdge = face.getEdge(0);
        else
            edge = crossEdge.next!;
        do
        {
            var twinEdge = edge.twin!;
            var oppositeFace = twinEdge.face;
            if (oppositeFace.mark == Visible)
            {
                if (oppositeFace.distanceToPoint(eyePoint) > tolerance)
                    _computeHorizon(eyePoint, twinEdge, oppositeFace, horizon);
                else
                    horizon.Add(edge);
            }
            edge = edge.next!;
        } while (edge != crossEdge);
        return this;
    }

    private HalfEdge _addAdjoiningFace(VertexNode eyeVertex, HalfEdge horizonEdge)
    {
        var face = Face.create(eyeVertex, horizonEdge.tail()!, horizonEdge.head());
        faces.Add(face);
        face.getEdge(-1).setTwin(horizonEdge.twin!);
        return face.getEdge(0);   // the half edge whose vertex is the eyeVertex
    }

    private ConvexHull _addNewFaces(VertexNode eyeVertex, List<HalfEdge> horizon)
    {
        newFaces = new List<Face>();
        HalfEdge? firstSideEdge = null;
        HalfEdge? previousSideEdge = null;
        for (int i = 0; i < horizon.Count; i++)
        {
            var horizonEdge = horizon[i];
            var sideEdge = _addAdjoiningFace(eyeVertex, horizonEdge);
            if (firstSideEdge == null)
                firstSideEdge = sideEdge;
            else
                sideEdge.next!.setTwin(previousSideEdge!);
            newFaces.Add(sideEdge.face);
            previousSideEdge = sideEdge;
        }
        firstSideEdge!.next!.setTwin(previousSideEdge!);
        return this;
    }

    private ConvexHull _addVertexToHull(VertexNode eyeVertex)
    {
        var horizon = new List<HalfEdge>();
        unassigned.clear();
        _removeVertexFromFace(eyeVertex, eyeVertex.face!);
        _computeHorizon(eyeVertex.point, null, eyeVertex.face!, horizon);
        _addNewFaces(eyeVertex, horizon);
        _resolveUnassignedPoints(newFaces);
        return this;
    }

    private ConvexHull _cleanup()
    {
        assigned.clear();
        unassigned.clear();
        newFaces = new List<Face>();
        return this;
    }

    private ConvexHull _compute()
    {
        VertexNode? vertex;
        _computeInitialHull();
        while ((vertex = _nextVertexToAdd()) != null)
            _addVertexToHull(vertex);
        _reindexFaces();
        _cleanup();
        return this;
    }

    /// <summary>A triangular hull face (three's ConvexHull <c>Face</c>).</summary>
    public class Face
    {
        public Vector3 normal = new();
        public Vector3 midpoint = new();
        public double area;
        public double constant;
        /// <summary>A vertex in the vertex list this face can see.</summary>
        public VertexNode? outside;
        public int mark = Visible;
        public HalfEdge edge = null!;

        public static Face create(VertexNode a, VertexNode b, VertexNode c)
        {
            var face = new Face();
            var e0 = new HalfEdge(a, face);
            var e1 = new HalfEdge(b, face);
            var e2 = new HalfEdge(c, face);
            e0.next = e2.prev = e1;
            e1.next = e0.prev = e2;
            e2.next = e1.prev = e0;
            face.edge = e0;
            return face.compute();
        }

        public HalfEdge getEdge(int i)
        {
            var edge = this.edge;
            while (i > 0)
            {
                edge = edge.next!;
                i--;
            }
            while (i < 0)
            {
                edge = edge.prev!;
                i++;
            }
            return edge;
        }

        public Face compute()
        {
            var a = edge.tail()!;
            var b = edge.head();
            var c = edge.next!.head();
            _triangle.set(a.point, b.point, c.point);
            _triangle.getNormal(normal);
            _triangle.getMidpoint(midpoint);
            area = _triangle.getArea();
            constant = normal.dot(midpoint);
            return this;
        }

        public double distanceToPoint(Vector3 point) => normal.dot(point) - constant;
    }

    /// <summary>A half edge of the hull's DCEL (three's ConvexHull <c>HalfEdge</c>).</summary>
    public class HalfEdge
    {
        public VertexNode vertex;
        public HalfEdge? prev, next, twin;
        public Face face;
        public HalfEdge(VertexNode vertex, Face face)
        {
            this.vertex = vertex;
            this.face = face;
        }
        public VertexNode head() => vertex;
        public VertexNode? tail() => prev?.vertex;
        public double length()
        {
            var t = tail();
            return t != null ? t.point.distanceTo(head().point) : -1;
        }
        public double lengthSquared()
        {
            var t = tail();
            return t != null ? t.point.distanceToSquared(head().point) : -1;
        }
        public HalfEdge setTwin(HalfEdge edge)
        {
            twin = edge;
            edge.twin = this;
            return this;
        }
    }

    /// <summary>A vertex of the hull (three's ConvexHull <c>VertexNode</c>).</summary>
    public class VertexNode
    {
        public Vector3 point;
        public VertexNode? prev, next;
        public Face? face;
        public VertexNode(Vector3 point)
        {
            this.point = point;
        }
    }

    /// <summary>Doubly linked vertex list (three's ConvexHull <c>VertexList</c>).</summary>
    public class VertexList
    {
        public VertexNode? head, tail;
        public VertexNode? first() => head;
        public VertexNode? last() => tail;
        public VertexList clear()
        {
            head = tail = null;
            return this;
        }
        public VertexList insertBefore(VertexNode target, VertexNode vertex)
        {
            vertex.prev = target.prev;
            vertex.next = target;
            if (vertex.prev == null)
                head = vertex;
            else
                vertex.prev.next = vertex;
            target.prev = vertex;
            return this;
        }
        public VertexList insertAfter(VertexNode target, VertexNode vertex)
        {
            vertex.prev = target;
            vertex.next = target.next;
            if (vertex.next == null)
                tail = vertex;
            else
                vertex.next.prev = vertex;
            target.next = vertex;
            return this;
        }
        public VertexList append(VertexNode vertex)
        {
            if (head == null)
                head = vertex;
            else
                tail!.next = vertex;
            vertex.prev = tail;
            vertex.next = null;
            tail = vertex;
            return this;
        }
        public VertexList appendChain(VertexNode vertex)
        {
            if (head == null)
                head = vertex;
            else
                tail!.next = vertex;
            vertex.prev = tail;
            while (vertex.next != null)
                vertex = vertex.next;
            tail = vertex;
            return this;
        }
        public VertexList remove(VertexNode vertex)
        {
            if (vertex.prev == null)
                head = vertex.next;
            else
                vertex.prev.next = vertex.next;
            if (vertex.next == null)
                tail = vertex.prev;
            else
                vertex.next.prev = vertex.prev;
            return this;
        }
        public VertexList removeSubList(VertexNode a, VertexNode b)
        {
            if (a.prev == null)
                head = b.next;
            else
                a.prev.next = b.next;
            if (b.next == null)
                tail = a.prev;
            else
                b.next.prev = a.prev;
            return this;
        }
        public bool isEmpty() => head == null;
    }
}

/// <summary>three.js addon <c>ConvexGeometry(points)</c>: the convex hull of the points as a non-indexed mesh with flat
/// normals (three leaves <c>type</c> as "BufferGeometry").</summary>
public class ConvexGeometry : BufferGeometry
{
    public ConvexGeometry(IList<Vector3>? points = null)
    {
        points ??= new List<Vector3>();
        var vertices = new List<double>();
        var normals = new List<double>();
        var convexHull = new ConvexHull().setFromPoints(points);
        var faces = convexHull.faces;
        for (int i = 0; i < faces.Count; i++)
        {
            var face = faces[i];
            var edge = face.edge;
            do
            {
                var point = edge.head().point;
                vertices.Add(point.x);
                vertices.Add(point.y);
                vertices.Add(point.z);
                normals.Add(face.normal.x);
                normals.Add(face.normal.y);
                normals.Add(face.normal.z);
                edge = edge.next!;
            } while (edge != face.edge);
        }
        setAttribute("position", new Float32BufferAttribute(vertices, 3));
        setAttribute("normal", new Float32BufferAttribute(normals, 3));
    }

    /// <summary>three's <c>clone()</c> (<c>new ConvexGeometry().copy( this )</c>).</summary>
    public override ConvexGeometry clone() => (ConvexGeometry)new ConvexGeometry().copy(this);
}
