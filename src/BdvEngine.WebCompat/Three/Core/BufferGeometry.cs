using System.Dynamic;

namespace BdvEngine.Three;

/// <summary>A draw group of a geometry (three's <c>{ start, count, materialIndex }</c>).</summary>
public class GeometryGroup
{
    public int start;
    public double count;
    public int materialIndex;
}

/// <summary>three's <c>drawRange</c> (<c>{ start, count }</c>, count defaults to Infinity).</summary>
public class DrawRange
{
    public int start; public double count = double.PositiveInfinity;
}

/// <summary>A geometry's attributes by name. The well-known ones are properties, so
/// <c>geometry.attributes.position.count</c> ports verbatim; custom ones by index: <c>attributes["aOffset"]</c>.</summary>
public class BufferAttributes : Dictionary<string, BufferAttribute>
{
    internal BufferGeometry? owner;
    private BufferAttribute? Get(string n) => TryGetValue(n, out var a) ? a : null;
    private void Put(string n, BufferAttribute? a)
    {
        if (a == null)
            Remove(n);
        else
            this[n] = a;
        if (owner != null)
            owner._structVersion++;
    }
    public BufferAttribute position
    {
        get => Get("position")!; set => Put("position", value);
    }
    public BufferAttribute? normal
    {
        get => Get("normal"); set => Put("normal", value);
    }
    public BufferAttribute? uv
    {
        get => Get("uv"); set => Put("uv", value);
    }
    public BufferAttribute? uv1
    {
        get => Get("uv1"); set => Put("uv1", value);
    }
    public BufferAttribute? color
    {
        get => Get("color"); set => Put("color", value);
    }
    public BufferAttribute? tangent
    {
        get => Get("tangent"); set => Put("tangent", value);
    }
    public BufferAttribute? skinIndex
    {
        get => Get("skinIndex"); set => Put("skinIndex", value);
    }
    public BufferAttribute? skinWeight
    {
        get => Get("skinWeight"); set => Put("skinWeight", value);
    }
}

/// <summary>
/// three.js <c>BufferGeometry</c>. Attributes, index, groups and draw range behave like three; the renderer
/// converts it to an engine mesh on first use and again whenever an attribute's <c>version</c>
/// (<c>needsUpdate = true</c>), the index or the attribute set changes.
/// </summary>
public class BufferGeometry : EventDispatcher
{
    private static int _idCount;
    public readonly int id = _idCount++;
    public string uuid = MathUtils.generateUUID();
    public string name = "";
    public string type = "BufferGeometry";
    private BufferAttribute? _index;
    public BufferAttributes attributes;
    public Dictionary<string, List<BufferAttribute>> morphAttributes = new();
    public bool morphTargetsRelative;
    public List<GeometryGroup> groups = new();
    public Box3? boundingBox;
    public Sphere? boundingSphere;
    public readonly DrawRange drawRange = new();
    public dynamic userData = new ExpandoObject();
    internal bool _transformed;
    internal int _structVersion;
    /// <summary>[perf] The renderer's bridge of this geometry (GeometryBridge.For without a dictionary lookup).</summary>
    internal object? _engineBridge;
    public virtual bool isBufferGeometry => true;

    public BufferGeometry()
    {
        attributes = new BufferAttributes { owner = this };
        CoreHooks.TrackObject?.Invoke(this);
    }

    public BufferAttribute? index
    {
        get => _index; set
        {
            _index = value;
            _structVersion++;
        }
    }
    public BufferAttribute? getIndex() => _index;
    public BufferGeometry setIndex(BufferAttribute? index)
    {
        this.index = index;
        return this;
    }
    public BufferGeometry setIndex(IList<int> index)
    {
        bool need32 = false;
        foreach (var i in index)
        if (i >= 65535)
        {
            need32 = true;
            break;
        }
        this.index = need32 ? new Uint32BufferAttribute(index, 1) : new Uint16BufferAttribute(index, 1);
        return this;
    }
    public BufferGeometry setIndex(IList<double> index)
    {
        bool need32 = false;
        foreach (var i in index)
        if (i >= 65535)
        {
            need32 = true;
            break;
        }
        this.index = need32 ? new Uint32BufferAttribute(index, 1) : new Uint16BufferAttribute(index, 1);
        return this;
    }
    public BufferAttribute? getAttribute(string name) => attributes.TryGetValue(name, out var a) ? a : null;
    public BufferGeometry setAttribute(string name, BufferAttribute attribute)
    {
        attributes[name] = attribute;
        _structVersion++;
        return this;
    }
    public BufferGeometry deleteAttribute(string name)
    {
        attributes.Remove(name);
        _structVersion++;
        return this;
    }
    public bool hasAttribute(string name) => attributes.ContainsKey(name);
    public void addGroup(int start, double count, int materialIndex = 0)
    {
        groups.Add(new GeometryGroup { start = start, count = count, materialIndex = materialIndex });
        _structVersion++;
    }
    public void clearGroups()
    {
        groups = new();
        _structVersion++;
    }
    public void setDrawRange(int start, double count)
    {
        drawRange.start = start;
        drawRange.count = count;
    }

    public BufferGeometry applyMatrix4(Matrix4 matrix)
    {
        var position = getAttribute("position");
        if (position != null)
        {
            position.applyMatrix4(matrix);
            position.needsUpdate = true;
        }
        var normal = getAttribute("normal");
        if (normal != null)
        {
            normal.applyNormalMatrix(new Matrix3().getNormalMatrix(matrix));
            normal.needsUpdate = true;
        }
        var tangent = getAttribute("tangent");
        if (tangent != null)
        {
            tangent.transformDirection(matrix);
            tangent.needsUpdate = true;
        }
        if (boundingBox != null)
            computeBoundingBox();
        if (boundingSphere != null)
            computeBoundingSphere();
        _transformed = true;
        return this;
    }
    public BufferGeometry applyQuaternion(Quaternion q)
    {
        _m1.makeRotationFromQuaternion(q);
        return applyMatrix4(_m1);
    }
    public BufferGeometry rotateX(double angle)
    {
        _m1.makeRotationX(angle);
        return applyMatrix4(_m1);
    }
    public BufferGeometry rotateY(double angle)
    {
        _m1.makeRotationY(angle);
        return applyMatrix4(_m1);
    }
    public BufferGeometry rotateZ(double angle)
    {
        _m1.makeRotationZ(angle);
        return applyMatrix4(_m1);
    }
    public BufferGeometry translate(double x, double y, double z)
    {
        _m1.makeTranslation(x, y, z);
        return applyMatrix4(_m1);
    }
    public BufferGeometry scale(double x, double y, double z)
    {
        _m1.makeScale(x, y, z);
        return applyMatrix4(_m1);
    }
    public BufferGeometry lookAt(Vector3 v)
    {
        _obj.lookAt(v);
        _obj.updateMatrix();
        return applyMatrix4(_obj.matrix);
    }
    public BufferGeometry center()
    {
        computeBoundingBox();
        boundingBox!.getCenter(_offset).negate();
        return translate(_offset.x, _offset.y, _offset.z);
    }
    public BufferGeometry setFromPoints(IList<Vector3> points)
    {
        var pos = getAttribute("position");
        if (pos == null)
        {
            var arr = new List<double>(points.Count * 3);
            foreach (var p in points)
            {
                arr.Add(p.x);
                arr.Add(p.y);
                arr.Add(p.z);
            }
            setAttribute("position", new Float32BufferAttribute(arr, 3));
        }
        else
        {
            int l = System.Math.Min(points.Count, pos.count);
            for (int i = 0; i < l; i++)
                pos.setXYZ(i, points[i].x, points[i].y, points[i].z);
            pos.needsUpdate = true;
        }
        return this;
    }
    public BufferGeometry setFromPoints(IList<Vector2> points)
    {
        var pos = getAttribute("position");
        if (pos == null)
        {
            var arr = new List<double>(points.Count * 3);
            foreach (var p in points)
            {
                arr.Add(p.x);
                arr.Add(p.y);
                arr.Add(0);
            }
            setAttribute("position", new Float32BufferAttribute(arr, 3));
        }
        else
        {
            int l = System.Math.Min(points.Count, pos.count);
            for (int i = 0; i < l; i++)
                pos.setXYZ(i, points[i].x, points[i].y, 0);
            pos.needsUpdate = true;
        }
        return this;
    }

    public void computeBoundingBox()
    {
        boundingBox ??= new Box3();
        var position = getAttribute("position");
        morphAttributes.TryGetValue("position", out var morphPos);
        if (position != null)
        {
            boundingBox.setFromBufferAttribute(position);
            if (morphPos != null)
                foreach (var m in morphPos)
                {
                    _box.setFromBufferAttribute(m);
                    if (morphTargetsRelative)
                    {
                        _vector.addVectors(boundingBox.min, _box.min);
                        boundingBox.expandByPoint(_vector);
                        _vector.addVectors(boundingBox.max, _box.max);
                        boundingBox.expandByPoint(_vector);
                    }
                    else
                    {
                        boundingBox.expandByPoint(_box.min);
                        boundingBox.expandByPoint(_box.max);
                    }
                }
        }
        else
            boundingBox.makeEmpty();
    }

    public void computeBoundingSphere()
    {
        boundingSphere ??= new Sphere();
        var position = getAttribute("position");
        morphAttributes.TryGetValue("position", out var morphPos);
        if (position == null)
            return;
        var center = boundingSphere.center;
        _box.setFromBufferAttribute(position);
        if (morphPos != null)
            foreach (var m in morphPos)
            {
                _boxMorph.setFromBufferAttribute(m);
                if (morphTargetsRelative)
                {
                    _vector.addVectors(_box.min, _boxMorph.min);
                    _box.expandByPoint(_vector);
                    _vector.addVectors(_box.max, _boxMorph.max);
                    _box.expandByPoint(_vector);
                }
                else
                {
                    _box.expandByPoint(_boxMorph.min);
                    _box.expandByPoint(_boxMorph.max);
                }
            }
        _box.getCenter(center);
        double maxSq = 0;
        for (int i = 0, il = position.count; i < il; i++)
        {
            _vector.fromBufferAttribute(position, i);
            maxSq = System.Math.Max(maxSq, center.distanceToSquared(_vector));
        }
        if (morphPos != null)
            foreach (var m in morphPos)
                for (int j = 0; j < m.count; j++)
                {
                    _vector.fromBufferAttribute(m, j);
                    if (morphTargetsRelative)
                    {
                        _offset.fromBufferAttribute(position, j);
                        _vector.add(_offset);
                    }
                    maxSq = System.Math.Max(maxSq, center.distanceToSquared(_vector));
                }
        boundingSphere.radius = System.Math.Sqrt(maxSq);
    }

    public void computeTangents()
    {
        var index = _index;
        var positionAttribute = getAttribute("position");
        var normalAttribute = getAttribute("normal");
        var uvAttribute = getAttribute("uv");
        if (index == null || positionAttribute == null || normalAttribute == null || uvAttribute == null)
        {
            System.Console.Error.WriteLine("THREE.BufferGeometry: .computeTangents() failed. Missing required attributes (index, position, normal or uv)");
            return;
        }
        var tangentAttribute = getAttribute("tangent");
        if (tangentAttribute == null || tangentAttribute.count != positionAttribute.count)
        {
            tangentAttribute = new BufferAttribute(new Float32Array(4 * positionAttribute.count), 4);
            setAttribute("tangent", tangentAttribute);
        }
        int n = positionAttribute.count;
        var tan1 = new Vector3[n];
        var tan2 = new Vector3[n];
        for (int i = 0; i < n; i++)
        {
            tan1[i] = new Vector3();
            tan2[i] = new Vector3();
        }
        Vector3 vA = new(), vB = new(), vC = new(), sdir = new(), tdir = new();
        Vector2 uvA = new(), uvB = new(), uvC = new();
        void HandleTriangle(int a, int b, int c)
        {
            vA.fromBufferAttribute(positionAttribute, a);
            vB.fromBufferAttribute(positionAttribute, b);
            vC.fromBufferAttribute(positionAttribute, c);
            uvA.fromBufferAttribute(uvAttribute, a);
            uvB.fromBufferAttribute(uvAttribute, b);
            uvC.fromBufferAttribute(uvAttribute, c);
            vB.sub(vA);
            vC.sub(vA);
            uvB.sub(uvA);
            uvC.sub(uvA);
            double r = 1.0 / (uvB.x * uvC.y - uvC.x * uvB.y);
            if (!double.IsFinite(r))
                return;
            sdir.copy(vB).multiplyScalar(uvC.y).addScaledVector(vC, -uvB.y).multiplyScalar(r);
            tdir.copy(vC).multiplyScalar(uvB.x).addScaledVector(vB, -uvC.x).multiplyScalar(r);
            tan1[a].add(sdir);
            tan1[b].add(sdir);
            tan1[c].add(sdir);
            tan2[a].add(tdir);
            tan2[b].add(tdir);
            tan2[c].add(tdir);
        }
        var gs = groups.Count > 0 ? groups : new List<GeometryGroup> { new() { start = 0, count = index.count } };
        foreach (var g in gs)
            for (int j = g.start, jl = g.start + (int)g.count; j < jl; j += 3)
                HandleTriangle((int)index.getX(j), (int)index.getX(j + 1), (int)index.getX(j + 2));
        Vector3 tmp = new(), tmp2 = new(), nn = new(), n2 = new();
        void HandleVertex(int v)
        {
            nn.fromBufferAttribute(normalAttribute, v);
            n2.copy(nn);
            var t = tan1[v];
            tmp.copy(t);
            tmp.sub(nn.multiplyScalar(nn.dot(t))).normalize();
            tmp2.crossVectors(n2, t);
            double w = tmp2.dot(tan2[v]) < 0.0 ? -1.0 : 1.0;
            tangentAttribute.setXYZW(v, tmp.x, tmp.y, tmp.z, w);
        }
        foreach (var g in gs)
            for (int j = g.start, jl = g.start + (int)g.count; j < jl; j += 3)
            {
                HandleVertex((int)index.getX(j));
                HandleVertex((int)index.getX(j + 1));
                HandleVertex((int)index.getX(j + 2));
            }
        _transformed = true;
    }

    public void computeVertexNormals()
    {
        var index = _index;
        var positionAttribute = getAttribute("position");
        if (positionAttribute == null)
            return;
        var normalAttribute = getAttribute("normal");
        if (normalAttribute == null || normalAttribute.count != positionAttribute.count)
        {
            normalAttribute = new BufferAttribute(new Float32Array(positionAttribute.count * 3), 3);
            setAttribute("normal", normalAttribute);
        }
        else
        for (int i = 0; i < normalAttribute.count; i++)
            normalAttribute.setXYZ(i, 0, 0, 0);
        Vector3 pA = new(), pB = new(), pC = new(), nA = new(), nB = new(), nC = new(), cb = new(), ab = new();
        if (index != null)
        {
            for (int i = 0, il = index.count; i < il; i += 3)
            {
                int vA = (int)index.getX(i), vB = (int)index.getX(i + 1), vC = (int)index.getX(i + 2);
                pA.fromBufferAttribute(positionAttribute, vA);
                pB.fromBufferAttribute(positionAttribute, vB);
                pC.fromBufferAttribute(positionAttribute, vC);
                cb.subVectors(pC, pB);
                ab.subVectors(pA, pB);
                cb.cross(ab);
                nA.fromBufferAttribute(normalAttribute, vA);
                nB.fromBufferAttribute(normalAttribute, vB);
                nC.fromBufferAttribute(normalAttribute, vC);
                nA.add(cb);
                nB.add(cb);
                nC.add(cb);
                normalAttribute.setXYZ(vA, nA.x, nA.y, nA.z);
                normalAttribute.setXYZ(vB, nB.x, nB.y, nB.z);
                normalAttribute.setXYZ(vC, nC.x, nC.y, nC.z);
            }
        }
        else
        {
            for (int i = 0, il = positionAttribute.count; i < il; i += 3)
            {
                pA.fromBufferAttribute(positionAttribute, i);
                pB.fromBufferAttribute(positionAttribute, i + 1);
                pC.fromBufferAttribute(positionAttribute, i + 2);
                cb.subVectors(pC, pB);
                ab.subVectors(pA, pB);
                cb.cross(ab);
                normalAttribute.setXYZ(i, cb.x, cb.y, cb.z);
                normalAttribute.setXYZ(i + 1, cb.x, cb.y, cb.z);
                normalAttribute.setXYZ(i + 2, cb.x, cb.y, cb.z);
            }
        }
        normalizeNormals();
        normalAttribute.needsUpdate = true;
    }

    public void normalizeNormals()
    {
        var normals = getAttribute("normal");
        if (normals == null)
            return;
        for (int i = 0; i < normals.count; i++)
        {
            _vector.fromBufferAttribute(normals, i).normalize();
            normals.setXYZ(i, _vector.x, _vector.y, _vector.z);
        }
    }

    public BufferGeometry toNonIndexed()
    {
        static BufferAttribute Convert(BufferAttribute attribute, TypedArray indices)
        {
            var array = attribute.array;
            int itemSize = attribute.itemSize;
            var array2 = array.CloneEmpty(indices.length * itemSize);
            int index2 = 0;
            for (int i = 0; i < indices.length; i++)
            {
                int index = (int)indices[i] * itemSize;
                for (int j = 0; j < itemSize; j++)
                    array2[index2++] = array[index++];
            }
            return new BufferAttribute(array2, itemSize, attribute.normalized);
        }
        if (_index == null)
        {
            System.Console.WriteLine("THREE.BufferGeometry.toNonIndexed(): BufferGeometry is already non-indexed.");
            return this;
        }
        var g2 = new BufferGeometry();
        var indices = _index.array;
        foreach (var (name, attr) in attributes)
            g2.setAttribute(name, Convert(attr, indices));
        foreach (var (name, list) in morphAttributes)
            g2.morphAttributes[name] = list.Select(a => Convert(a, indices)).ToList();
        g2.morphTargetsRelative = morphTargetsRelative;
        foreach (var g in groups)
            g2.addGroup(g.start, g.count, g.materialIndex);
        return g2;
    }

    public virtual BufferGeometry clone() => new BufferGeometry().copy(this);
    public virtual BufferGeometry copy(BufferGeometry source)
    {
        _index = null;
        attributes = new BufferAttributes { owner = this };
        morphAttributes = new();
        groups = new();
        boundingBox = null;
        boundingSphere = null;
        name = source.name;
        if (source._index != null)
            setIndex(source._index.clone());
        foreach (var (n, a) in source.attributes)
            setAttribute(n, a.clone());
        foreach (var (n, list) in source.morphAttributes)
            morphAttributes[n] = list.Select(a => a.clone()).ToList();
        morphTargetsRelative = source.morphTargetsRelative;
        foreach (var g in source.groups)
            addGroup(g.start, g.count, g.materialIndex);
        if (source.boundingBox != null)
            boundingBox = source.boundingBox.clone();
        if (source.boundingSphere != null)
            boundingSphere = source.boundingSphere.clone();
        drawRange.start = source.drawRange.start;
        drawRange.count = source.drawRange.count;
        userData = source.userData;
        _transformed = source._transformed;
        _structVersion++;
        return this;
    }

    public void dispose()
    {
        dispatchEvent(new Event("dispose"));
        Renderers.GeometryBridge.Dispose(this);
    }

    /// <summary>A cheap change stamp: structure version + every attribute / index version (the renderer
    /// re-uploads when it moves).</summary>
    internal long ChangeStamp()
    {
        long s = _structVersion * 1_000_003L;
        if (_index != null)
            s += _index.version * 7919L + _index.id;
        foreach (var a in attributes.Values)
            s += a.version * 31L + a.id * 131L;
        return s;
    }

    private static readonly Matrix4 _m1 = new();
    private static readonly Object3D _obj = new();
    private static readonly Vector3 _offset = new(), _vector = new();
    private static readonly Box3 _box = new(), _boxMorph = new();
}
