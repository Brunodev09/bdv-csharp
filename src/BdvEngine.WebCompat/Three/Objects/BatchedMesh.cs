namespace BdvEngine.Three;

/// <summary>
/// three.js r186 <c>BatchedMesh</c>: many geometries × many instances with one material. The bookkeeping is three's
/// (instance / geometry ids, reused free ids, reserved vertex / index ranges, <see cref="unusedVertexCount"/>,
/// <see cref="setGeometrySize"/>, <see cref="setInstanceCount"/>, per-instance matrix / colour / visibility / geometry).
/// <para>Engine drawing: one instanced draw per geometry in use (WebGL draws them in one multi-draw). Shaders see three's
/// batching interface — <c>USE_BATCHING</c>, <c>batchingMatrix</c>, <c>getIndirectIndex( gl_DrawID )</c> (= the instance
/// id, for per-instance data textures) and <c>getBatchingColor</c> — so onBeforeCompile code written for three works.
/// Differences: <see cref="perObjectFrustumCulled"/> and <see cref="sortObjects"/> are accepted (the engine culls the
/// batch as a whole and sorts per draw), <see cref="customSort"/> is ignored.</para>
/// </summary>
public class BatchedMesh : Mesh
{
    public virtual bool isBatchedMesh => true;
    public bool perObjectFrustumCulled = true;
    public bool sortObjects = true;
    public Box3? boundingBox;
    public Sphere? boundingSphere;
    public Action<object, Camera>? customSort;

    private sealed class InstanceInfo
    {
        public bool visible = true, active = true; public int geometryIndex;
    }
    private sealed class GeometryInfo
    {
        public int vertexStart = -1, vertexCount = -1, reservedVertexCount = -1, indexStart = -1, indexCount = -1, reservedIndexCount = -1, start = -1, count = -1;
        public Box3? boundingBox; public Sphere? boundingSphere; public bool active = true;
        public BufferGeometry? Proxy;    // the geometry's own copy (engine draws it instanced)
    }
    private readonly List<InstanceInfo> _instanceInfo = new();
    private readonly List<GeometryInfo> _geometryInfo = new();
    private readonly List<int> _availableInstanceIds = new(), _availableGeometryIds = new();
    private int _nextIndexStart, _nextVertexStart, _geometryCount;
    private int _maxInstanceCount, _maxVertexCount, _maxIndexCount;
    private HashSet<string>? _attributeNames;
    private bool _hasIndex;
    // per-instance matrix (16 floats, three's _matricesTexture data) and colour (RGBA, null until setColorAt)
    private float[] _matrices;
    private float[]? _colors;
    internal int _drawVersion;   // bumped by anything that changes what is drawn

    public BatchedMesh(double maxInstanceCount, double maxVertexCount, double maxIndexCount = -1, Material? material = null)
        : base(new BufferGeometry(), material)
    {
        type = "BatchedMesh";
        _maxInstanceCount = (int)maxInstanceCount;
        _maxVertexCount = (int)maxVertexCount;
        _maxIndexCount = maxIndexCount < 0 ? _maxVertexCount * 2 : (int)maxIndexCount;
        _matrices = new float[_maxInstanceCount * 16];
        // three's per-frame culling / sorting hook; kept callable so `mesh.onBeforeRender.bind(mesh)` wrappers work
        onBeforeRender = (_, _, _, _, _, _) => { };
    }

    public int maxInstanceCount => _maxInstanceCount;
    public int instanceCount => _instanceInfo.Count - _availableInstanceIds.Count;
    public int unusedVertexCount => _maxVertexCount - _nextVertexStart;
    public int unusedIndexCount => _maxIndexCount - _nextIndexStart;

    public void setCustomSort(Action<object, Camera>? func) => customSort = func;

    // ── validation (three's messages) ──

    private void ValidateInstanceId(int instanceId)
    {
        if (instanceId < 0 || instanceId >= _instanceInfo.Count || !_instanceInfo[instanceId].active)
            throw new InvalidOperationException($"THREE.BatchedMesh: Invalid instanceId {instanceId}. Instance is either out of range or has been deleted.");
    }
    private void ValidateGeometryId(int geometryId)
    {
        if (geometryId < 0 || geometryId >= _geometryInfo.Count || !_geometryInfo[geometryId].active)
            throw new InvalidOperationException($"THREE.BatchedMesh: Invalid geometryId {geometryId}. Geometry is either out of range or has been deleted.");
    }
    public void validateInstanceId(int instanceId) => ValidateInstanceId(instanceId);
    public void validateGeometryId(int geometryId) => ValidateGeometryId(geometryId);

    private void InitializeGeometry(BufferGeometry reference)
    {
        if (_attributeNames != null)
            return;
        _attributeNames = new HashSet<string>(reference.attributes.Keys);
        _hasIndex = reference.getIndex() != null;
    }
    private void ValidateGeometry(BufferGeometry geometry)
    {
        if (_hasIndex != (geometry.getIndex() != null))
            throw new InvalidOperationException("THREE.BatchedMesh: All geometries must consistently have \"index\".");
        foreach (var name in _attributeNames!)
            if (geometry.getAttribute(name) == null)
                throw new InvalidOperationException($"THREE.BatchedMesh: Added geometry missing \"{name}\". All geometries must have consistent attributes.");
    }

    // ── geometry ──

    public int addGeometry(BufferGeometry geometry, double reservedVertexCount = -1, double reservedIndexCount = -1)
    {
        InitializeGeometry(geometry);
        ValidateGeometry(geometry);
        var info = new GeometryInfo { vertexStart = _nextVertexStart };
        info.reservedVertexCount = reservedVertexCount < 0 ? geometry.getAttribute("position")!.count : (int)reservedVertexCount;
        var index = geometry.getIndex();
        if (index != null)
        {
            info.indexStart = _nextIndexStart;
            info.reservedIndexCount = reservedIndexCount < 0 ? index.count : (int)reservedIndexCount;
        }
        if ((info.indexStart != -1 && info.indexStart + info.reservedIndexCount > _maxIndexCount) || info.vertexStart + info.reservedVertexCount > _maxVertexCount)
            throw new InvalidOperationException("THREE.BatchedMesh: Reserved space request exceeds the maximum buffer size.");
        int geometryId;
        if (_availableGeometryIds.Count > 0)
        {
            _availableGeometryIds.Sort();
            geometryId = _availableGeometryIds[0];
            _availableGeometryIds.RemoveAt(0);
            _geometryInfo[geometryId] = info;
        }
        else
        {
            geometryId = _geometryCount++;
            _geometryInfo.Add(info);
        }
        setGeometryAt(geometryId, geometry);
        _nextIndexStart = info.indexStart + info.reservedIndexCount;
        _nextVertexStart = info.vertexStart + info.reservedVertexCount;
        return geometryId;
    }

    public int setGeometryAt(int geometryId, BufferGeometry geometry)
    {
        if (geometryId >= _geometryCount)
            throw new InvalidOperationException("THREE.BatchedMesh: Maximum geometry count reached.");
        ValidateGeometry(geometry);
        var info = _geometryInfo[geometryId];
        var srcIndex = geometry.getIndex();
        if ((_hasIndex && srcIndex!.count > info.reservedIndexCount) || geometry.getAttribute("position")!.count > info.reservedVertexCount)
            throw new InvalidOperationException("THREE.BatchedMesh: Reserved space not large enough for provided geometry.");
        info.vertexCount = geometry.getAttribute("position")!.count;
        // the engine keeps each geometry as its own copy (three copies it into the shared buffers)
        var proxy = new BufferGeometry { name = geometry.name };
        foreach (var name in _attributeNames!)
            proxy.setAttribute(name, geometry.getAttribute(name)!.clone());
        if (_hasIndex)
        {
            info.indexCount = srcIndex!.count;
            proxy.setIndex(srcIndex.clone());
        }
        info.Proxy?.dispose();
        info.Proxy = proxy;
        info.start = _hasIndex ? info.indexStart : info.vertexStart;
        info.count = _hasIndex ? info.indexCount : info.vertexCount;
        info.boundingBox = geometry.boundingBox?.clone();
        info.boundingSphere = geometry.boundingSphere?.clone();
        _drawVersion++;
        return geometryId;
    }

    public BatchedMesh deleteGeometry(int geometryId)
    {
        if (geometryId >= _geometryInfo.Count || !_geometryInfo[geometryId].active)
            return this;
        for (int i = 0; i < _instanceInfo.Count; i++)
            if (_instanceInfo[i].active && _instanceInfo[i].geometryIndex == geometryId)
                deleteInstance(i);
        _geometryInfo[geometryId].active = false;
        _geometryInfo[geometryId].Proxy?.dispose();
        _geometryInfo[geometryId].Proxy = null;
        _availableGeometryIds.Add(geometryId);
        _drawVersion++;
        return this;
    }

    /// <summary>three compacts the shared buffers; the engine's geometries are separate, so only the counters compact.</summary>
    public BatchedMesh optimize()
    {
        int vs = 0, ist = 0;
        foreach (var info in _geometryInfo.Where(g => g.active).OrderBy(g => _hasIndex ? g.indexStart : g.vertexStart))
        {
            info.vertexStart = vs;
            vs += info.reservedVertexCount;
            if (_hasIndex)
            {
                info.indexStart = ist;
                ist += info.reservedIndexCount;
            }
            info.start = _hasIndex ? info.indexStart : info.vertexStart;
        }
        _nextVertexStart = vs;
        _nextIndexStart = ist;
        return this;
    }

    public BatchedMesh setGeometrySize(double maxVertexCount, double maxIndexCount)
    {
        int requiredVertex = 0, requiredIndex = 0;
        foreach (var g in _geometryInfo.Where(g => g.active))
        {
            requiredVertex = Math.Max(requiredVertex, g.vertexStart + g.reservedVertexCount);
            if (_hasIndex)
                requiredIndex = Math.Max(requiredIndex, g.indexStart + g.reservedIndexCount);
        }
        // (three's messages, including its use of maxIndexCount in the vertex one)
        if (maxVertexCount < requiredVertex)
            throw new InvalidOperationException($"THREE.BatchedMesh: Geometry vertex values are being used outside the range {JsMath.NumberToString(maxIndexCount)}. Cannot shrink further.");
        if (_hasIndex && maxIndexCount < requiredIndex)
            throw new InvalidOperationException($"THREE.BatchedMesh: Geometry index values are being used outside the range {JsMath.NumberToString(maxIndexCount)}. Cannot shrink further.");
        _maxVertexCount = (int)maxVertexCount;
        _maxIndexCount = (int)maxIndexCount;
        return this;
    }

    public object getGeometryRangeAt(int geometryId, object? target = null)
    {
        ValidateGeometryId(geometryId);
        var g = _geometryInfo[geometryId];
        return new GeometryRange
        {
            vertexStart = g.vertexStart,
            vertexCount = g.vertexCount,
            reservedVertexCount = g.reservedVertexCount,
            indexStart = g.indexStart,
            indexCount = g.indexCount,
            reservedIndexCount = g.reservedIndexCount,
            start = g.start,
            count = g.count,
        };
    }
    /// <summary>The value of <see cref="getGeometryRangeAt"/>.</summary>
    public sealed class GeometryRange
    {
        public int vertexStart, vertexCount, reservedVertexCount, indexStart, indexCount, reservedIndexCount, start, count;
    }

    public Box3? getBoundingBoxAt(int geometryId, Box3 target)
    {
        if (geometryId >= _geometryCount)
            return null;
        var g = _geometryInfo[geometryId];
        if (g.boundingBox == null && g.Proxy != null)
        {
            g.Proxy.computeBoundingBox();
            g.boundingBox = g.Proxy.boundingBox!.clone();
        }
        return g.boundingBox == null ? null : target.copy(g.boundingBox);
    }
    public Sphere? getBoundingSphereAt(int geometryId, Sphere target)
    {
        if (geometryId >= _geometryCount)
            return null;
        var g = _geometryInfo[geometryId];
        if (g.boundingSphere == null && g.Proxy != null)
        {
            g.Proxy.computeBoundingSphere();
            g.boundingSphere = g.Proxy.boundingSphere!.clone();
        }
        return g.boundingSphere == null ? null : target.copy(g.boundingSphere);
    }

    // ── instances ──

    public int addInstance(int geometryId)
    {
        bool atCapacity = _instanceInfo.Count >= _maxInstanceCount;
        if (atCapacity && _availableInstanceIds.Count == 0)
            throw new InvalidOperationException("THREE.BatchedMesh: Maximum item count reached.");
        var info = new InstanceInfo { geometryIndex = geometryId };
        int drawId;
        if (_availableInstanceIds.Count > 0)
        {
            _availableInstanceIds.Sort();
            drawId = _availableInstanceIds[0];
            _availableInstanceIds.RemoveAt(0);
            _instanceInfo[drawId] = info;
        }
        else
        {
            drawId = _instanceInfo.Count;
            _instanceInfo.Add(info);
        }
        WriteIdentity(drawId);
        if (_colors != null)
        {
            int o = drawId * 4;
            _colors[o] = _colors[o + 1] = _colors[o + 2] = _colors[o + 3] = 1;
        }
        _drawVersion++;
        return drawId;
    }

    public BatchedMesh deleteInstance(int instanceId)
    {
        ValidateInstanceId(instanceId);
        _instanceInfo[instanceId].active = false;
        _availableInstanceIds.Add(instanceId);
        _drawVersion++;
        return this;
    }

    public BatchedMesh setInstanceCount(double maxInstanceCount)
    {
        int n = (int)maxInstanceCount;
        var unused = _availableInstanceIds;
        unused.Sort();
        while (unused.Count > 0 && unused[^1] == _instanceInfo.Count - 1)
        {
            _instanceInfo.RemoveAt(_instanceInfo.Count - 1);
            unused.RemoveAt(unused.Count - 1);
        }
        if (n < _instanceInfo.Count)
            throw new InvalidOperationException($"THREE.BatchedMesh: Instance ids outside the range {n} are being used. Cannot shrink instance count.");
        var m = new float[n * 16];
        Array.Copy(_matrices, m, Math.Min(_matrices.Length, m.Length));
        _matrices = m;
        if (_colors != null)
        {
            var c = new float[n * 4];
            Array.Copy(_colors, c, Math.Min(_colors.Length, c.Length));
            _colors = c;
        }
        _maxInstanceCount = n;
        _drawVersion++;
        return this;
    }

    public BatchedMesh setMatrixAt(int instanceId, Matrix4 matrix)
    {
        ValidateInstanceId(instanceId);
        var e = matrix.elements;
        int o = instanceId * 16;
        for (int i = 0; i < 16; i++)
            _matrices[o + i] = (float)e[i];
        _drawVersion++;
        return this;
    }
    public Matrix4 getMatrixAt(int instanceId, Matrix4 matrix)
    {
        ValidateInstanceId(instanceId);
        var e = matrix.elements;
        int o = instanceId * 16;
        for (int i = 0; i < 16; i++)
            e[i] = _matrices[o + i];
        return matrix;
    }
    private void WriteIdentity(int id)
    {
        int o = id * 16;
        Array.Clear(_matrices, o, 16);
        _matrices[o] = _matrices[o + 5] = _matrices[o + 10] = _matrices[o + 15] = 1;
    }

    public BatchedMesh setColorAt(int instanceId, Color color)
    {
        ValidateInstanceId(instanceId);
        if (_colors == null)
        {
            _colors = new float[_maxInstanceCount * 4];
            Array.Fill(_colors, 1f);
        }
        int o = instanceId * 4;
        _colors[o] = (float)color.r;
        _colors[o + 1] = (float)color.g;
        _colors[o + 2] = (float)color.b;
        _colors[o + 3] = 1;
        _drawVersion++;
        return this;
    }
    public BatchedMesh setColorAt(int instanceId, Vector4 color)
    {
        ValidateInstanceId(instanceId);
        if (_colors == null)
        {
            _colors = new float[_maxInstanceCount * 4];
            Array.Fill(_colors, 1f);
        }
        int o = instanceId * 4;
        _colors[o] = (float)color.x;
        _colors[o + 1] = (float)color.y;
        _colors[o + 2] = (float)color.z;
        _colors[o + 3] = (float)color.w;
        _drawVersion++;
        return this;
    }
    public Color getColorAt(int instanceId, Color color)
    {
        ValidateInstanceId(instanceId);
        if (_colors == null)
            return color.setRGB(1, 1, 1);
        int o = instanceId * 4;
        return color.setRGB(_colors[o], _colors[o + 1], _colors[o + 2]);
    }

    public BatchedMesh setVisibleAt(int instanceId, bool visible)
    {
        ValidateInstanceId(instanceId);
        if (_instanceInfo[instanceId].visible == visible)
            return this;
        _instanceInfo[instanceId].visible = visible;
        _drawVersion++;
        return this;
    }
    public bool getVisibleAt(int instanceId)
    {
        ValidateInstanceId(instanceId);
        return _instanceInfo[instanceId].visible;
    }

    public BatchedMesh setGeometryIdAt(int instanceId, int geometryId)
    {
        ValidateInstanceId(instanceId);
        ValidateGeometryId(geometryId);
        _instanceInfo[instanceId].geometryIndex = geometryId;
        _drawVersion++;
        return this;
    }
    public int getGeometryIdAt(int instanceId)
    {
        ValidateInstanceId(instanceId);
        return _instanceInfo[instanceId].geometryIndex;
    }

    // ── bounds / raycast ──

    private static readonly Matrix4 _m = new(), _w = new();
    private static readonly Box3 _box = new();
    private static readonly Sphere _sph = new();

    public void computeBoundingBox()
    {
        boundingBox ??= new Box3();
        boundingBox.makeEmpty();
        for (int i = 0; i < _instanceInfo.Count; i++)
        {
            var ii = _instanceInfo[i];
            if (!ii.active || getBoundingBoxAt(ii.geometryIndex, _box) == null)
                continue;
            getMatrixAt(i, _m);
            boundingBox.union(_box.applyMatrix4(_m));
        }
    }
    public void computeBoundingSphere()
    {
        boundingSphere ??= new Sphere();
        boundingSphere.makeEmpty();
        for (int i = 0; i < _instanceInfo.Count; i++)
        {
            var ii = _instanceInfo[i];
            if (!ii.active || getBoundingSphereAt(ii.geometryIndex, _sph) == null)
                continue;
            getMatrixAt(i, _m);
            boundingSphere.union(_sph.applyMatrix4(_m));
        }
    }

    private static readonly Mesh _rayMesh = new();
    private static readonly List<Intersection> _rayHits = new();
    public override void raycast(Raycaster raycaster, List<Intersection> intersects)
    {
        _rayMesh.material = material;
        for (int i = 0; i < _instanceInfo.Count; i++)
        {
            var ii = _instanceInfo[i];
            if (!ii.active || !ii.visible)
                continue;
            var gInfo = _geometryInfo[ii.geometryIndex];
            var proxy = gInfo.Proxy;
            if (proxy == null)
                continue;
            _rayMesh.geometry = proxy;
            getMatrixAt(i, _m);
            _w.multiplyMatrices(matrixWorld, _m);
            _rayHits.Clear();
            _rayMesh.RaycastWith(raycaster, _rayHits, _w);
            foreach (var hit in _rayHits)
            {
                // three reports faces / vertex indices within its shared buffers
                if (hit.faceIndex != null)
                    hit.faceIndex += gInfo.start / 3;
                if (hit.face != null)
                {
                    hit.face.a += gInfo.vertexStart;
                    hit.face.b += gInfo.vertexStart;
                    hit.face.c += gInfo.vertexStart;
                }
                hit.@object = this;
                hit.batchId = i;
                intersects.Add(hit);
            }
        }
        _rayHits.Clear();
    }

    public override Object3D copy(Object3D source, bool recursive = true)
    {
        base.copy(source, recursive);
        if (source is BatchedMesh s)
        {
            _maxInstanceCount = s._maxInstanceCount;
            _maxVertexCount = s._maxVertexCount;
            _maxIndexCount = s._maxIndexCount;
            _instanceInfo.Clear();
            foreach (var i in s._instanceInfo)
                _instanceInfo.Add(new InstanceInfo { visible = i.visible, active = i.active, geometryIndex = i.geometryIndex });
            _geometryInfo.Clear();
            foreach (var g in s._geometryInfo)
                _geometryInfo.Add(new GeometryInfo
                {
                    vertexStart = g.vertexStart,
                    vertexCount = g.vertexCount,
                    reservedVertexCount = g.reservedVertexCount,
                    indexStart = g.indexStart,
                    indexCount = g.indexCount,
                    reservedIndexCount = g.reservedIndexCount,
                    start = g.start,
                    count = g.count,
                    boundingBox = g.boundingBox?.clone(),
                    boundingSphere = g.boundingSphere?.clone(),
                    active = g.active,
                    Proxy = g.Proxy?.clone(),
                });
            _availableInstanceIds.Clear();
            _availableInstanceIds.AddRange(s._availableInstanceIds);
            _availableGeometryIds.Clear();
            _availableGeometryIds.AddRange(s._availableGeometryIds);
            _nextIndexStart = s._nextIndexStart;
            _nextVertexStart = s._nextVertexStart;
            _geometryCount = s._geometryCount;
            _attributeNames = s._attributeNames == null ? null : new HashSet<string>(s._attributeNames);
            _hasIndex = s._hasIndex;
            _matrices = (float[])s._matrices.Clone();
            _colors = (float[]?)s._colors?.Clone();
            perObjectFrustumCulled = s.perObjectFrustumCulled;
            sortObjects = s.sortObjects;
            boundingBox = s.boundingBox?.clone();
            boundingSphere = s.boundingSphere?.clone();
            _drawVersion++;
        }
        return this;
    }
    public override Object3D clone(bool recursive = true) => new BatchedMesh(_maxInstanceCount, _maxVertexCount, _maxIndexCount, material).copy(this, recursive);

    public override void dispose()
    {
        base.dispose();
        geometry.dispose();
        foreach (var g in _geometryInfo)
        {
            g.Proxy?.dispose();
            g.Proxy = null;
        }
        _drawVersion++;
    }

    // ── engine draw lists (WebGLRenderer) ──

    /// <summary>One geometry's visible instances: matrices (16 floats), colours (4 floats, when coloured), instance ids.</summary>
    internal sealed class DrawGroup
    {
        public BufferGeometry Geometry = null!;
        public float[] Matrices = Array.Empty<float>(), Ids = Array.Empty<float>();
        public float[]? Colors;
        public int Count;
        public int Version;
    }
    private readonly List<DrawGroup> _groups = new();
    private readonly Dictionary<BufferGeometry, DrawGroup> _groupOf = new();
    private int _groupsVersion = -1;
    internal bool HasColors => _colors != null;

    /// <summary>The per-geometry draws of the current state (rebuilt when anything changed).</summary>
    internal List<DrawGroup> DrawGroups()
    {
        if (_groupsVersion == _drawVersion)
            return _groups;
        _groupsVersion = _drawVersion;
        var counts = new int[_geometryInfo.Count];
        foreach (var ii in _instanceInfo)
        if (ii.active && ii.visible && ii.geometryIndex < counts.Length)
            counts[ii.geometryIndex]++;
        _groups.Clear();
        var used = new HashSet<BufferGeometry>();
        var fill = new Dictionary<int, DrawGroup>();
        for (int gi = 0; gi < _geometryInfo.Count; gi++)
        {
            var info = _geometryInfo[gi];
            if (!info.active || info.Proxy == null || counts[gi] == 0)
                continue;
            if (!_groupOf.TryGetValue(info.Proxy, out var g))
                _groupOf[info.Proxy] = g = new DrawGroup { Geometry = info.Proxy };
            int n = counts[gi];
            if (g.Matrices.Length < n * 16)
            {
                g.Matrices = new float[Math.Max(n, g.Matrices.Length / 16 * 2) * 16];
            }
            if (g.Ids.Length < g.Matrices.Length / 16)
                g.Ids = new float[g.Matrices.Length / 16];
            if (_colors != null && (g.Colors == null || g.Colors.Length < g.Matrices.Length / 4))
                g.Colors = new float[g.Matrices.Length / 4];
            if (_colors == null)
                g.Colors = null;
            g.Count = 0;
            g.Version++;
            fill[gi] = g;
            _groups.Add(g);
            used.Add(info.Proxy);
        }
        for (int i = 0; i < _instanceInfo.Count; i++)
        {
            var ii = _instanceInfo[i];
            if (!ii.active || !ii.visible || !fill.TryGetValue(ii.geometryIndex, out var g))
                continue;
            int k = g.Count++;
            Array.Copy(_matrices, i * 16, g.Matrices, k * 16, 16);
            g.Ids[k] = i;
            if (_colors != null)
                Array.Copy(_colors, i * 4, g.Colors!, k * 4, 4);
        }
        // forget groups of geometries that went away
        if (_groupOf.Count > used.Count)
            foreach (var key in _groupOf.Keys.Where(k => !used.Contains(k)).ToList())
                _groupOf.Remove(key);
        return _groups;
    }
}
