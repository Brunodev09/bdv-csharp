namespace BdvEngine.Three;

/// <summary>three.js <c>Mesh</c>. Multi-material: pass a <c>Material[]</c> (stored in <see cref="materials"/>, used with
/// the geometry's groups; <see cref="material"/> is then the first entry).</summary>
public class Mesh : Object3D
{
    public BufferGeometry geometry;
    private Material _material;
    /// <summary>Per-group materials (three's <c>material</c> as an array), or null.</summary>
    public Material[]? materials;
    public List<double>? morphTargetInfluences;
    public Dictionary<string, int>? morphTargetDictionary;
    public int count = 1;
    public override bool isMesh => true;
    public override BufferGeometry? GeometryOrNull => geometry;

    public Mesh() : this(new BufferGeometry(), new MeshBasicMaterial()) { }
    public Mesh(BufferGeometry? geometry, Material? material = null)
    {
        type = "Mesh";
        this.geometry = geometry ?? new BufferGeometry();
        _material = material ?? new MeshBasicMaterial();
        updateMorphTargets();
    }
    public Mesh(BufferGeometry? geometry, Material[] materials) : this(geometry, materials.Length > 0 ? materials[0] : null) => this.materials = materials;
    public Mesh(BufferGeometry? geometry, IList<Material> materials) : this(geometry, materials.ToArray()) { }

    public Material material
    {
        get => _material; set
        {
            _material = value;
            materials = null;
        }
    }

    public override Object3D copy(Object3D source, bool recursive = true)
    {
        base.copy(source, recursive);
        if (source is Mesh m)
        {
            if (m.morphTargetInfluences != null)
                morphTargetInfluences = new List<double>(m.morphTargetInfluences);
            if (m.morphTargetDictionary != null)
                morphTargetDictionary = new Dictionary<string, int>(m.morphTargetDictionary);
            _material = m._material;
            materials = m.materials != null ? (Material[])m.materials.Clone() : null;
            geometry = m.geometry;
        }
        return this;
    }
    public override Object3D clone(bool recursive = true) => new Mesh(geometry, _material).copy(this, recursive);

    public void updateMorphTargets()
    {
        if (geometry.morphAttributes.Count == 0)
            return;
        var morphAttribute = geometry.morphAttributes.Values.First();
        morphTargetInfluences = new List<double>();
        morphTargetDictionary = new Dictionary<string, int>();
        for (int m = 0; m < morphAttribute.Count; m++)
        {
            string name = string.IsNullOrEmpty(morphAttribute[m].name) ? m.ToString() : morphAttribute[m].name;
            morphTargetInfluences.Add(0);
            morphTargetDictionary[name] = m;
        }
    }

    public virtual Vector3 getVertexPosition(int index, Vector3 target)
    {
        var position = geometry.attributes.position;
        geometry.morphAttributes.TryGetValue("position", out var morphPosition);
        target.fromBufferAttribute(position, index);
        var infl = morphTargetInfluences;
        if (morphPosition != null && infl != null)
        {
            _morphA.set(0, 0, 0);
            for (int i = 0; i < morphPosition.Count; i++)
            {
                double influence = i < infl.Count ? infl[i] : 0;
                if (influence == 0)
                    continue;
                _tempA.fromBufferAttribute(morphPosition[i], index);
                if (geometry.morphTargetsRelative)
                    _morphA.addScaledVector(_tempA, influence);
                else
                    _morphA.addScaledVector(_tempA.sub(target), influence);
            }
            target.add(_morphA);
        }
        return target;
    }

    public override void raycast(Raycaster raycaster, List<Intersection> intersects) => RaycastWith(raycaster, intersects, matrixWorld);

    internal void RaycastWith(Raycaster raycaster, List<Intersection> intersects, Matrix4 world)
    {
        if (geometry.boundingSphere == null)
            geometry.computeBoundingSphere();
        _sphere.copy(geometry.boundingSphere!).applyMatrix4(world);
        _ray.copy(raycaster.ray).recast(raycaster.near);
        if (!_sphere.containsPoint(_ray.origin))
        {
            if (_ray.intersectSphere(_sphere, _sphereHitAt) == null)
                return;
            double span = raycaster.far - raycaster.near;
            if (_ray.origin.distanceToSquared(_sphereHitAt) > span * span)
                return;
        }
        _inverseMatrix.copy(world).invert();
        _ray.copy(raycaster.ray).applyMatrix4(_inverseMatrix);
        if (geometry.boundingBox != null && !_ray.intersectsBox(geometry.boundingBox))
            return;
        ComputeIntersections(raycaster, intersects, _ray, world);
    }

    internal void ComputeIntersections(Raycaster raycaster, List<Intersection> intersects, Ray rayLocal, Matrix4 world)
    {
        var index = geometry.index;
        var position = geometry.getAttribute("position");
        var uv = geometry.getAttribute("uv");
        var uv1 = geometry.getAttribute("uv1");
        var normal = geometry.getAttribute("normal");
        var groups = geometry.groups;
        var dr = geometry.drawRange;
        if (position == null)
            return;
        int total = index?.count ?? position.count;
        int Idx(int i) => index != null ? (int)index.getX(i) : i;
        if (materials != null)
        {
            foreach (var group in groups)
            {
                if (group.materialIndex >= materials.Length)
                    continue;
                var gm = materials[group.materialIndex];
                int start = System.Math.Max(group.start, dr.start);
                int end = (int)System.Math.Min(total, System.Math.Min(group.start + group.count, dr.start + dr.count));
                for (int j = start; j < end; j += 3)
                {
                    var hit = CheckGeometryIntersection(gm, raycaster, rayLocal, uv, uv1, normal, Idx(j), Idx(j + 1), Idx(j + 2), world);
                    if (hit != null)
                    {
                        hit.faceIndex = j / 3;
                        hit.face!.materialIndex = group.materialIndex;
                        intersects.Add(hit);
                    }
                }
            }
        }
        else
        {
            int start = System.Math.Max(0, dr.start);
            int end = (int)System.Math.Min(total, dr.start + dr.count);
            for (int i = start; i < end; i += 3)
            {
                var hit = CheckGeometryIntersection(_material, raycaster, rayLocal, uv, uv1, normal, Idx(i), Idx(i + 1), Idx(i + 2), world);
                if (hit != null)
                {
                    hit.faceIndex = i / 3;
                    intersects.Add(hit);
                }
            }
        }
    }

    private Intersection? CheckGeometryIntersection(Material mat, Raycaster raycaster, Ray ray, BufferAttribute? uv, BufferAttribute? uv1, BufferAttribute? normal, int a, int b, int c, Matrix4 world)
    {
        getVertexPosition(a, _vA);
        getVertexPosition(b, _vB);
        getVertexPosition(c, _vC);
        Vector3? hitPoint = mat.side == THREE.BackSide
            ? ray.intersectTriangle(_vC, _vB, _vA, true, _intersectionPoint)
            : ray.intersectTriangle(_vA, _vB, _vC, mat.side == THREE.FrontSide, _intersectionPoint);
        if (hitPoint == null)
            return null;
        _intersectionPointWorld.copy(_intersectionPoint).applyMatrix4(world);
        double distance = raycaster.ray.origin.distanceTo(_intersectionPointWorld);
        if (distance < raycaster.near || distance > raycaster.far)
            return null;
        var hit = new Intersection { distance = distance, point = _intersectionPointWorld.clone(), @object = this };
        var bary = new Vector3();
        Triangle.getBarycoord(_intersectionPoint, _vA, _vB, _vC, bary);
        if (uv != null)
            hit.uv = Triangle.getInterpolatedAttribute(uv, a, b, c, bary, new Vector2());
        if (uv1 != null)
            hit.uv1 = Triangle.getInterpolatedAttribute(uv1, a, b, c, bary, new Vector2());
        if (normal != null)
        {
            hit.normal = Triangle.getInterpolatedAttribute(normal, a, b, c, bary, new Vector3());
            if (hit.normal.dot(ray.direction) > 0)
                hit.normal.multiplyScalar(-1);
        }
        var face = new Face { a = a, b = b, c = c, normal = new Vector3(), materialIndex = 0 };
        Triangle.getNormal(_vA, _vB, _vC, face.normal);
        hit.face = face;
        hit.barycoord = bary;
        return hit;
    }

    private static readonly Matrix4 _inverseMatrix = new();
    private static readonly Ray _ray = new();
    private static readonly Sphere _sphere = new();
    private static readonly Vector3 _sphereHitAt = new(), _vA = new(), _vB = new(), _vC = new(), _tempA = new(), _morphA = new(), _intersectionPoint = new(), _intersectionPointWorld = new();
}

/// <summary>
/// three.js <c>InstancedMesh</c>: one geometry + material drawn <see cref="count"/> times in ONE engine draw call
/// (engine <c>InstancedMeshComponent</c>). <see cref="setMatrixAt"/> / <see cref="setColorAt"/> then set
/// <c>instanceMatrix.needsUpdate = true</c> (and <c>instanceColor.needsUpdate</c>) — exactly as in three. Per-instance
/// custom data: <c>geometry.setAttribute("aPhase", new InstancedBufferAttribute(arr, 1))</c>.
/// </summary>
public class InstancedMesh : Mesh
{
    public InstancedBufferAttribute instanceMatrix;
    public InstancedBufferAttribute? instanceColor;
    public Box3? boundingBox;
    public Sphere? boundingSphere;
    public override bool isInstancedMesh => true;
    public override Box3? ObjectBoundingBox
    {
        get
        {
            if (boundingBox == null)
                computeBoundingBox();
            return boundingBox;
        }
    }
    public override Sphere? ObjectBoundingSphere
    {
        get
        {
            if (boundingSphere == null)
                computeBoundingSphere();
            return boundingSphere;
        }
    }

    public InstancedMesh(BufferGeometry? geometry, Material? material, int count) : base(geometry, material)
    {
        type = "InstancedMesh";
        instanceMatrix = new InstancedBufferAttribute(new Float32Array(count * 16), 16);
        this.count = count;
        for (int i = 0; i < count; i++)
            setMatrixAt(i, _identity);
    }
    public InstancedMesh(BufferGeometry? geometry, Material? material, double count) : this(geometry, material, (int)count) { }
    /// <summary>three's <c>material: Material | Material[]</c> (a material per geometry group).</summary>
    public InstancedMesh(BufferGeometry? geometry, object? material, double count)
        : this(geometry, material as Material ?? (material is IList<Material> l && l.Count > 0 ? l[0] : null), (int)count)
    {
        if (material is IList<Material> ms)
            materials = ms.ToArray();
    }

    public void computeBoundingBox()
    {
        boundingBox ??= new Box3();
        if (geometry.boundingBox == null)
            geometry.computeBoundingBox();
        boundingBox.makeEmpty();
        for (int i = 0; i < count; i++)
        {
            getMatrixAt(i, _instanceLocalMatrix);
            _box3.copy(geometry.boundingBox!).applyMatrix4(_instanceLocalMatrix);
            boundingBox.union(_box3);
        }
    }
    public void computeBoundingSphere()
    {
        boundingSphere ??= new Sphere();
        if (geometry.boundingSphere == null)
            geometry.computeBoundingSphere();
        boundingSphere.makeEmpty();
        for (int i = 0; i < count; i++)
        {
            getMatrixAt(i, _instanceLocalMatrix);
            _sphere.copy(geometry.boundingSphere!).applyMatrix4(_instanceLocalMatrix);
            boundingSphere.union(_sphere);
        }
    }
    public override Object3D copy(Object3D source, bool recursive = true)
    {
        base.copy(source, recursive);
        if (source is InstancedMesh im)
        {
            instanceMatrix.copy(im.instanceMatrix);
            instanceColor = im.instanceColor?.clone() as InstancedBufferAttribute;
            count = im.count;
            boundingBox = im.boundingBox?.clone();
            boundingSphere = im.boundingSphere?.clone();
        }
        return this;
    }
    public override Object3D clone(bool recursive = true) => new InstancedMesh(geometry, material, count).copy(this, recursive);
    public Color getColorAt(int index, Color color) => instanceColor == null ? color.setRGB(1, 1, 1) : color.fromArray(instanceColor.array, index * 3);
    public Matrix4 getMatrixAt(int index, Matrix4 matrix)
    {
        var f = instanceMatrix.FloatArray!;
        var e = matrix.elements;
        int o = index * 16;
        for (int i = 0; i < 16; i++)
            e[i] = f[o + i];
        return matrix;
    }
    public InstancedMesh setColorAt(int index, Color color)
    {
        if (instanceColor == null)
        {
            var arr = new Float32Array(instanceMatrix.count * 3);
            arr.fill(1);
            instanceColor = new InstancedBufferAttribute(arr, 3);
        }
        color.toArray(instanceColor.array, index * 3);
        return this;
    }
    public InstancedMesh setMatrixAt(int index, Matrix4 matrix)
    {
        var f = instanceMatrix.FloatArray!;
        var e = matrix.elements;
        int o = index * 16;
        for (int i = 0; i < 16; i++)
            f[o + i] = (float)e[i];
        return this;
    }
    public override void raycast(Raycaster raycaster, List<Intersection> intersects)
    {
        if (boundingSphere == null)
            computeBoundingSphere();
        _sphere.copy(boundingSphere!).applyMatrix4(matrixWorld);
        if (!raycaster.ray.intersectsSphere(_sphere))
            return;
        for (int instanceId = 0; instanceId < count; instanceId++)
        {
            getMatrixAt(instanceId, _instanceLocalMatrix);
            _instanceWorldMatrix.multiplyMatrices(matrixWorld, _instanceLocalMatrix);
            _instanceIntersects.Clear();
            RaycastWith(raycaster, _instanceIntersects, _instanceWorldMatrix);
            foreach (var hit in _instanceIntersects)
            {
                hit.instanceId = instanceId;
                hit.@object = this;
                intersects.Add(hit);
            }
        }
        _instanceIntersects.Clear();
    }
    public override void dispose()
    {
        base.dispose();
    }

    private static readonly Matrix4 _instanceLocalMatrix = new(), _instanceWorldMatrix = new(), _identity = new();
    private static readonly List<Intersection> _instanceIntersects = new();
    private static readonly Box3 _box3 = new();
    private static readonly Sphere _sphere = new();
}

/// <summary>three.js <c>Points</c> (GL points, <see cref="PointsMaterial"/>).</summary>
public class Points : Object3D
{
    public BufferGeometry geometry;
    public Material material;
    public override bool isPoints => true;
    public override BufferGeometry? GeometryOrNull => geometry;
    public Points() : this(new BufferGeometry(), new PointsMaterial()) { }
    public Points(BufferGeometry? geometry, Material? material = null)
    {
        type = "Points";
        this.geometry = geometry ?? new BufferGeometry();
        this.material = material ?? new PointsMaterial();
    }
    public override Object3D copy(Object3D source, bool recursive = true)
    {
        base.copy(source, recursive);
        if (source is Points p)
        {
            material = p.material;
            geometry = p.geometry;
        }
        return this;
    }
    public override Object3D clone(bool recursive = true) => new Points(geometry, material).copy(this, recursive);
    public override void raycast(Raycaster raycaster, List<Intersection> intersects)
    {
        double threshold = raycaster.@params.Points.threshold;
        var dr = geometry.drawRange;
        if (geometry.boundingSphere == null)
            geometry.computeBoundingSphere();
        _sphere.copy(geometry.boundingSphere!).applyMatrix4(matrixWorld);
        _sphere.radius += threshold;
        if (!raycaster.ray.intersectsSphere(_sphere))
            return;
        _inverseMatrix.copy(matrixWorld).invert();
        _ray.copy(raycaster.ray).applyMatrix4(_inverseMatrix);
        double localThreshold = threshold / ((scale.x + scale.y + scale.z) / 3), lsq = localThreshold * localThreshold;
        var index = geometry.index;
        var pos = geometry.attributes.position;
        int total = index?.count ?? pos.count;
        int start = System.Math.Max(0, dr.start), end = (int)System.Math.Min(total, dr.start + dr.count);
        for (int i = start; i < end; i++)
        {
            int a = index != null ? (int)index.getX(i) : i;
            _position.fromBufferAttribute(pos, a);
            double d2 = _ray.distanceSqToPoint(_position);
            if (d2 >= lsq)
                continue;
            var ip = new Vector3();
            _ray.closestPointToPoint(_position, ip);
            ip.applyMatrix4(matrixWorld);
            double distance = raycaster.ray.origin.distanceTo(ip);
            if (distance < raycaster.near || distance > raycaster.far)
                continue;
            intersects.Add(new Intersection { distance = distance, distanceToRay = System.Math.Sqrt(d2), point = ip, index = a, @object = this });
        }
    }
    private static readonly Matrix4 _inverseMatrix = new();
    private static readonly Ray _ray = new();
    private static readonly Sphere _sphere = new();
    private static readonly Vector3 _position = new();
}

/// <summary>three.js <c>Line</c> (line strip). <see cref="LineSegments"/> = pairs, <see cref="LineLoop"/> = closed.</summary>
public class Line : Object3D
{
    public BufferGeometry geometry;
    public Material material;
    public override bool isLine => true;
    public virtual bool isLineSegments => false;
    public virtual bool isLineLoop => false;
    public override BufferGeometry? GeometryOrNull => geometry;
    public Line() : this(new BufferGeometry(), new LineBasicMaterial()) { }
    public Line(BufferGeometry? geometry, Material? material = null)
    {
        type = "Line";
        this.geometry = geometry ?? new BufferGeometry();
        this.material = material ?? new LineBasicMaterial();
    }
    public override Object3D copy(Object3D source, bool recursive = true)
    {
        base.copy(source, recursive);
        if (source is Line l)
        {
            material = l.material;
            geometry = l.geometry;
        }
        return this;
    }
    public override Object3D clone(bool recursive = true) => new Line(geometry, material).copy(this, recursive);
    public virtual Line computeLineDistances()
    {
        if (geometry.index != null)
        {
            System.Console.WriteLine("THREE.Line.computeLineDistances(): Computation only possible with non-indexed BufferGeometry.");
            return this;
        }
        var pos = geometry.attributes.position;
        var d = new double[pos.count];
        for (int i = 1; i < pos.count; i++)
        {
            _vStart.fromBufferAttribute(pos, i - 1);
            _vEnd.fromBufferAttribute(pos, i);
            d[i] = d[i - 1] + _vStart.distanceTo(_vEnd);
        }
        geometry.setAttribute("lineDistance", new Float32BufferAttribute(d, 1));
        return this;
    }
    public override void raycast(Raycaster raycaster, List<Intersection> intersects)
    {
        double threshold = raycaster.@params.Line.threshold;
        var dr = geometry.drawRange;
        if (geometry.boundingSphere == null)
            geometry.computeBoundingSphere();
        _sphere.copy(geometry.boundingSphere!).applyMatrix4(matrixWorld);
        _sphere.radius += threshold;
        if (!raycaster.ray.intersectsSphere(_sphere))
            return;
        _inverseMatrix.copy(matrixWorld).invert();
        _ray.copy(raycaster.ray).applyMatrix4(_inverseMatrix);
        double localThreshold = threshold / ((scale.x + scale.y + scale.z) / 3), lsq = localThreshold * localThreshold;
        int step = isLineSegments ? 2 : 1;
        var index = geometry.index;
        var pos = geometry.attributes.position;
        int total = index?.count ?? pos.count;
        int start = System.Math.Max(0, dr.start), end = (int)System.Math.Min(total, dr.start + dr.count);
        int Idx(int i) => index != null ? (int)index.getX(i) : i;
        for (int i = start, l = end - 1; i < l; i += step)
        {
            var hit = Check(raycaster, lsq, Idx(i), Idx(i + 1), i);
            if (hit != null)
                intersects.Add(hit);
        }
        if (isLineLoop && end > start)
        {
            var hit = Check(raycaster, lsq, Idx(end - 1), Idx(start), end - 1);
            if (hit != null)
                intersects.Add(hit);
        }
    }
    private Intersection? Check(Raycaster raycaster, double thresholdSq, int a, int b, int i)
    {
        var pos = geometry.attributes.position;
        _vStart.fromBufferAttribute(pos, a);
        _vEnd.fromBufferAttribute(pos, b);
        double distSq = _ray.distanceSqToSegment(_vStart, _vEnd, _onRay, _onSegment);
        if (distSq > thresholdSq)
            return null;
        _onRay.applyMatrix4(matrixWorld);
        double distance = raycaster.ray.origin.distanceTo(_onRay);
        if (distance < raycaster.near || distance > raycaster.far)
            return null;
        return new Intersection { distance = distance, point = _onSegment.clone().applyMatrix4(matrixWorld), index = i, @object = this };
    }
    private static readonly Vector3 _vStart = new(), _vEnd = new(), _onRay = new(), _onSegment = new();
    private static readonly Matrix4 _inverseMatrix = new();
    private static readonly Ray _ray = new();
    private static readonly Sphere _sphere = new();
}

public class LineSegments : Line
{
    public override bool isLineSegments => true;
    public LineSegments() : this(null, null) { }
    public LineSegments(BufferGeometry? geometry, Material? material = null) : base(geometry, material) { type = "LineSegments"; }
    public override Object3D clone(bool recursive = true) => new LineSegments(geometry, material).copy(this, recursive);
    public override Line computeLineDistances()
    {
        if (geometry.index != null)
        {
            System.Console.WriteLine("THREE.LineSegments.computeLineDistances(): Computation only possible with non-indexed BufferGeometry.");
            return this;
        }
        var pos = geometry.attributes.position;
        var d = new double[pos.count];
        var s = new Vector3();
        var e = new Vector3();
        for (int i = 0; i + 1 < pos.count; i += 2)
        {
            s.fromBufferAttribute(pos, i);
            e.fromBufferAttribute(pos, i + 1);
            d[i] = i == 0 ? 0 : d[i - 1];
            d[i + 1] = d[i] + s.distanceTo(e);
        }
        geometry.setAttribute("lineDistance", new Float32BufferAttribute(d, 1));
        return this;
    }
}

public class LineLoop : Line
{
    public override bool isLineLoop => true;
    public LineLoop() : this(null, null) { }
    public LineLoop(BufferGeometry? geometry, Material? material = null) : base(geometry, material) { type = "LineLoop"; }
    public override Object3D clone(bool recursive = true) => new LineLoop(geometry, material).copy(this, recursive);
}
