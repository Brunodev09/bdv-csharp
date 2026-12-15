namespace BdvEngine.Three;

/// <summary>three.js <c>Sprite</c>: a camera-facing quad (<see cref="SpriteMaterial"/>; <see cref="center"/> is the
/// anchor, the sprite's world scale is its size).</summary>
public class Sprite : Object3D
{
    private static BufferGeometry? _geometry;
    public BufferGeometry geometry;
    public SpriteMaterial material;
    public Vector2 center = new(0.5, 0.5);
    public int count = 1;
    public override bool isSprite => true;
    public override BufferGeometry? GeometryOrNull => geometry;

    public Sprite() : this(new SpriteMaterial()) { }
    public Sprite(SpriteMaterial? material)
    {
        type = "Sprite";
        if (_geometry == null)
        {
            _geometry = new BufferGeometry();
            _geometry.setIndex(new[] { 0, 1, 2, 0, 2, 3 });
            _geometry.setAttribute("position", new Float32BufferAttribute(new double[] { -0.5, -0.5, 0, 0.5, -0.5, 0, 0.5, 0.5, 0, -0.5, 0.5, 0 }, 3));
            _geometry.setAttribute("uv", new Float32BufferAttribute(new double[] { 0, 0, 1, 0, 1, 1, 0, 1 }, 2));
            _geometry.setAttribute("normal", new Float32BufferAttribute(new double[] { 0, 0, 1, 0, 0, 1, 0, 0, 1, 0, 0, 1 }, 3));
        }
        geometry = _geometry;
        this.material = material ?? new SpriteMaterial();
    }

    public override void raycast(Raycaster raycaster, List<Intersection> intersects)
    {
        if (raycaster.camera == null)
        {
            System.Console.Error.WriteLine("THREE.Sprite: \"Raycaster.camera\" needs to be set in order to raycast against sprites.");
            return;
        }
        _worldScale.setFromMatrixScale(matrixWorld);
        _viewWorldMatrix.copy(raycaster.camera.matrixWorld);
        modelViewMatrix.multiplyMatrices(raycaster.camera.matrixWorldInverse, matrixWorld);
        _mvPosition.setFromMatrixPosition(modelViewMatrix);
        if (raycaster.camera is PerspectiveCamera && !material.sizeAttenuation)
            _worldScale.multiplyScalar(-_mvPosition.z);
        double rotation = material.rotation;
        double? sin = null, cos = null;
        if (rotation != 0)
        {
            cos = System.Math.Cos(rotation);
            sin = System.Math.Sin(rotation);
        }
        TransformVertex(_vA.set(-0.5, -0.5, 0), sin, cos);
        TransformVertex(_vB.set(0.5, -0.5, 0), sin, cos);
        TransformVertex(_vC.set(0.5, 0.5, 0), sin, cos);
        _uvA.set(0, 0);
        _uvB.set(1, 0);
        _uvC.set(1, 1);
        var hit = raycaster.ray.intersectTriangle(_vA, _vB, _vC, false, _intersectPoint);
        if (hit == null)
        {
            TransformVertex(_vB.set(-0.5, 0.5, 0), sin, cos);
            _uvB.set(0, 1);
            hit = raycaster.ray.intersectTriangle(_vA, _vC, _vB, false, _intersectPoint);
            if (hit == null)
                return;
        }
        double distance = raycaster.ray.origin.distanceTo(_intersectPoint);
        if (distance < raycaster.near || distance > raycaster.far)
            return;
        intersects.Add(new Intersection
        {
            distance = distance,
            point = _intersectPoint.clone(),
            uv = Triangle.getInterpolation(_intersectPoint, _vA, _vB, _vC, _uvA, _uvB, _uvC, new Vector2()),
            @object = this,
        });
    }
    private void TransformVertex(Vector3 v, double? sin, double? cos)
    {
        _aligned.set(v.x - center.x + 0.5, v.y - center.y + 0.5).multiply(_scale2.set(_worldScale.x, _worldScale.y));
        if (sin.HasValue)
        {
            _rotated.x = cos!.Value * _aligned.x - sin.Value * _aligned.y;
            _rotated.y = sin.Value * _aligned.x + cos.Value * _aligned.y;
        }
        else
            _rotated.copy(_aligned);
        v.copy(_mvPosition);
        v.x += _rotated.x;
        v.y += _rotated.y;
        v.applyMatrix4(_viewWorldMatrix);
    }
    public override Object3D copy(Object3D source, bool recursive = true)
    {
        base.copy(source, recursive);
        if (source is Sprite s)
        {
            center.copy(s.center);
            material = s.material;
        }
        return this;
    }
    public override Object3D clone(bool recursive = true) => new Sprite(material).copy(this, recursive);

    private static readonly Vector3 _intersectPoint = new(), _worldScale = new(), _mvPosition = new(), _vA = new(), _vB = new(), _vC = new();
    private static readonly Vector2 _aligned = new(), _rotated = new(), _uvA = new(), _uvB = new(), _uvC = new(), _scale2 = new();
    private static readonly Matrix4 _viewWorldMatrix = new();
}

/// <summary>three.js <c>Bone</c>.</summary>
public class Bone : Object3D
{
    public Bone()
    {
        type = "Bone";
    }
    public override bool isBone => true;
    public override Object3D clone(bool recursive = true) => new Bone().copy(this, recursive);
}

/// <summary>three.js <c>Skeleton</c> (bones + inverse bind matrices). The engine skins with up to 64 joints.</summary>
public class Skeleton
{
    public string uuid = MathUtils.generateUUID();
    public List<Bone> bones;
    public List<Matrix4> boneInverses;
    public Float32Array boneMatrices;

    public Skeleton(IEnumerable<Bone>? bones = null, IEnumerable<Matrix4>? boneInverses = null)
    {
        this.bones = bones?.ToList() ?? new();
        this.boneInverses = boneInverses?.ToList() ?? new();
        boneMatrices = new Float32Array(this.bones.Count * 16);
        if (this.boneInverses.Count == 0)
            calculateInverses();
        else if (this.bones.Count != this.boneInverses.Count)
        {
            System.Console.WriteLine("THREE.Skeleton: Number of inverse bone matrices does not match amount of bones.");
            this.boneInverses = this.bones.Select(_ => new Matrix4()).ToList();
        }
    }
    public void calculateInverses()
    {
        boneInverses.Clear();
        foreach (var b in bones)
            boneInverses.Add(new Matrix4().copy(b.matrixWorld).invert());
    }
    public void pose()
    {
        for (int i = 0; i < bones.Count; i++)
            bones[i].matrixWorld.copy(boneInverses[i]).invert();
        foreach (var bone in bones)
        {
            if (bone.parent is Bone pb)
            {
                bone.matrix.copy(pb.matrixWorld).invert();
                bone.matrix.multiply(bone.matrixWorld);
            }
            else
                bone.matrix.copy(bone.matrixWorld);
            bone.matrix.decompose(bone.position, bone.quaternion, bone.scale);
        }
    }
    public void update()
    {
        for (int i = 0; i < bones.Count; i++)
        {
            _offset.multiplyMatrices(bones[i].matrixWorld, boneInverses[i]);
            _offset.toArray(boneMatrices, i * 16);
        }
    }
    public Skeleton clone() => new(bones, boneInverses);
    public Bone? getBoneByName(string name) => bones.FirstOrDefault(b => b.name == name);
    public void dispose()
    {
    }
    private static readonly Matrix4 _offset = new();
}

/// <summary>three.js <c>SkinnedMesh</c>: rendered through the engine's skinned lane (joint palette per draw).</summary>
public class SkinnedMesh : Mesh
{
    public string bindMode = THREE.AttachedBindMode;
    public Matrix4 bindMatrix = new(), bindMatrixInverse = new();
    public Skeleton? skeleton;
    public Box3? boundingBox;
    public Sphere? boundingSphere;
    public override bool isSkinnedMesh => true;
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

    public SkinnedMesh(BufferGeometry? geometry, Material? material = null) : base(geometry, material) { type = "SkinnedMesh"; }
    /// <summary>Multi-material skinned mesh (three's <c>new SkinnedMesh(geometry, [m0, m1])</c>, one material per geometry group).</summary>
    public SkinnedMesh(BufferGeometry? geometry, IList<Material> materials) : base(geometry, materials) { type = "SkinnedMesh"; }

    public void computeBoundingBox()
    {
        boundingBox ??= new Box3();
        boundingBox.makeEmpty();
        var pos = geometry.attributes.position;
        for (int i = 0; i < pos.count; i++)
            boundingBox.expandByPoint(getVertexPosition(i, _vertex));
    }
    public void computeBoundingSphere()
    {
        boundingSphere ??= new Sphere();
        boundingSphere.makeEmpty();
        var pos = geometry.attributes.position;
        for (int i = 0; i < pos.count; i++)
            boundingSphere.expandByPoint(getVertexPosition(i, _vertex));
    }
    public override Object3D copy(Object3D source, bool recursive = true)
    {
        base.copy(source, recursive);
        if (source is SkinnedMesh s)
        {
            bindMode = s.bindMode;
            bindMatrix.copy(s.bindMatrix);
            bindMatrixInverse.copy(s.bindMatrixInverse);
            skeleton = s.skeleton;
            boundingBox = s.boundingBox?.clone();
            boundingSphere = s.boundingSphere?.clone();
        }
        return this;
    }
    public override Object3D clone(bool recursive = true) => new SkinnedMesh(geometry, material).copy(this, recursive);
    public override void raycast(Raycaster raycaster, List<Intersection> intersects)
    {
        if (boundingSphere == null)
            computeBoundingSphere();
        _sphere.copy(boundingSphere!).applyMatrix4(matrixWorld);
        if (!raycaster.ray.intersectsSphere(_sphere))
            return;
        _inverseMatrix.copy(matrixWorld).invert();
        _ray.copy(raycaster.ray).applyMatrix4(_inverseMatrix);
        if (boundingBox != null && !_ray.intersectsBox(boundingBox))
            return;
        ComputeIntersections(raycaster, intersects, _ray, matrixWorld);
    }
    public override Vector3 getVertexPosition(int index, Vector3 target)
    {
        base.getVertexPosition(index, target);
        return applyBoneTransform(index, target);
    }
    public void bind(Skeleton skeleton, Matrix4? bindMatrix = null)
    {
        this.skeleton = skeleton;
        if (bindMatrix == null)
        {
            updateMatrixWorld(true);
            skeleton.calculateInverses();
            bindMatrix = matrixWorld;
        }
        this.bindMatrix.copy(bindMatrix);
        bindMatrixInverse.copy(bindMatrix).invert();
    }
    public void pose() => skeleton?.pose();
    public void normalizeSkinWeights()
    {
        var v = new Vector4();
        var sw = geometry.attributes.skinWeight!;
        for (int i = 0; i < sw.count; i++)
        {
            v.fromBufferAttribute(sw, i);
            double s = 1.0 / v.manhattanLength();
            if (!double.IsInfinity(s))
                v.multiplyScalar(s);
            else
                v.set(1, 0, 0, 0);
            sw.setXYZW(i, v.x, v.y, v.z, v.w);
        }
    }
    public override void updateMatrixWorld(bool force = false)
    {
        base.updateMatrixWorld(force);
        if (bindMode == THREE.AttachedBindMode)
            bindMatrixInverse.copy(matrixWorld).invert();
        else
            bindMatrixInverse.copy(bindMatrix).invert();
    }
    public Vector3 applyBoneTransform(int index, Vector3 target)
    {
        if (skeleton == null || geometry.attributes.skinIndex == null || geometry.attributes.skinWeight == null)
            return target;
        _skinIndex.fromBufferAttribute(geometry.attributes.skinIndex, index);
        _skinWeight.fromBufferAttribute(geometry.attributes.skinWeight, index);
        _baseVector.set(target.x, target.y, target.z, 1);
        target.set(0, 0, 0);
        _baseVector.applyMatrix4(bindMatrix);
        for (int i = 0; i < 4; i++)
        {
            double weight = _skinWeight.getComponent(i);
            if (weight == 0)
                continue;
            int boneIndex = (int)_skinIndex.getComponent(i);
            _matrix4.multiplyMatrices(skeleton.bones[boneIndex].matrixWorld, skeleton.boneInverses[boneIndex]);
            _vector4.copy(_baseVector).applyMatrix4(_matrix4);
            target.x += _vector4.x * weight;
            target.y += _vector4.y * weight;
            target.z += _vector4.z * weight;
        }
        return target.applyMatrix4(bindMatrixInverse);
    }

    private static readonly Vector4 _baseVector = new(), _skinIndex = new(), _skinWeight = new(), _vector4 = new();
    private static readonly Matrix4 _matrix4 = new(), _inverseMatrix = new();
    private static readonly Vector3 _vertex = new();
    private static readonly Sphere _sphere = new();
    private static readonly Ray _ray = new();
}

/// <summary>three.js <c>LOD</c>: shows one child level by camera distance (updated by the renderer, as three's
/// <c>autoUpdate</c>).</summary>
public class LOD : Object3D
{
    public class Level
    {
        public Object3D @object = null!; public double distance, hysteresis;
    }
    public readonly List<Level> levels = new();
    public bool autoUpdate = true;
    private int _currentLevel;
    public LOD()
    {
        type = "LOD";
    }
    public LOD addLevel(Object3D obj, double distance = 0, double hysteresis = 0)
    {
        distance = System.Math.Abs(distance);
        int l;
        for (l = 0; l < levels.Count; l++)
        if (distance < levels[l].distance)
            break;
        levels.Insert(l, new Level { @object = obj, distance = distance, hysteresis = hysteresis });
        add(obj);
        return this;
    }
    public int getCurrentLevel() => _currentLevel;
    public Object3D? getObjectForDistance(double distance)
    {
        if (levels.Count == 0)
            return null;
        int i;
        for (i = 1; i < levels.Count; i++)
        {
            double ld = levels[i].distance;
            if (levels[i].@object.visible)
                ld -= ld * levels[i].hysteresis;
            if (distance < ld)
                break;
        }
        return levels[i - 1].@object;
    }
    public void update(Camera camera)
    {
        if (levels.Count <= 1)
            return;
        _v1.setFromMatrixPosition(camera.matrixWorld);
        _v2.setFromMatrixPosition(matrixWorld);
        double distance = _v1.distanceTo(_v2) / camera.zoom;
        levels[0].@object.visible = true;
        int i;
        for (i = 1; i < levels.Count; i++)
        {
            double ld = levels[i].distance;
            if (levels[i].@object.visible)
                ld -= ld * levels[i].hysteresis;
            if (distance >= ld)
            {
                levels[i - 1].@object.visible = false;
                levels[i].@object.visible = true;
            }
            else
                break;
        }
        _currentLevel = i - 1;
        for (; i < levels.Count; i++)
            levels[i].@object.visible = false;
    }
    private static readonly Vector3 _v1 = new(), _v2 = new();
}
