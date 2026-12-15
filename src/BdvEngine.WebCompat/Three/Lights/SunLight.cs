namespace BdvEngine.Three;

/// <summary>
/// three.js addon <c>SunLight(color, intensity)</c> (examples/jsm/lights/SunLight.js, r186): parallel rays shining from its
/// position toward the origin (no target; straight down by default), shadowed by <see cref="SunLightShadow"/> — two cascaded
/// shadow maps fitted to the view camera's frustum. The renderer shades it with three's NUM_SUN_LIGHTS / sunShadowMap chunks.
/// </summary>
public class SunLight : Light
{
    public bool isSunLight => true;
    public SunLightShadow shadow;
    public SunLight(Color? color = null, double intensity = 1) : base(color, intensity)
    {
        type = "SunLight";
        position.copy(DEFAULT_UP);
        updateMatrix();
        shadow = new SunLightShadow();
    }
    public override void dispose()
    {
        base.dispose();
        shadow.dispose();
    }
    public override Object3D copy(Object3D source, bool recursive = true)
    {
        base.copy(source, recursive);
        if (source is SunLight s)
            shadow = s.shadow.cloneSun();
        return this;
    }
    public override Object3D clone(bool recursive = true) => new SunLight().copy(this, recursive);
}

/// <summary>
/// three.js addon <c>SunLightShadow</c> (examples/jsm/lights/SunLightShadow.js, r186 verbatim): two cascades side by side in
/// a 2×1 atlas (<c>mapSize</c> per cascade), split by the practical scheme (mean of uniform and logarithmic) over the view
/// camera's near … min(<c>camera.far</c>, view far), each cascade a rotation-stable bounding sphere snapped to its texel grid,
/// its near plane at a caster ceiling one shadow range toward the light; adjacent cascades blend over 10 % of a cascade's
/// depth (<c>_cascadeData</c>: begin, end, fade start). <c>camera.left/right/top/bottom</c> are ignored.
/// </summary>
public class SunLightShadow : LightShadow
{
    public bool isSunLightShadow => true;
    private const int _cascadeCount = 2;
    private const double _cascadeFade = 0.1;
    private static readonly Matrix4 _lightOrientationMatrix = new(), _viewToLightMatrix = new();
    private static readonly Vector3 _lightDirection = new(), _up = new(), _center = new();
    private static readonly Vector3[] _nearCorners = { new(), new(), new(), new() }, _farCorners = { new(), new(), new(), new() };
    private static readonly Vector3[] _cascadeCorners = { new(), new(), new(), new(), new(), new(), new(), new() };

    public readonly List<OrthographicCamera> _cameras = new();
    public readonly List<Matrix4> _matrices = new();
    public readonly List<Frustum> _frustums = new();
    public readonly double[] _cascadeSplits = new double[_cascadeCount + 1];
    /// <summary>Per cascade (begin, end, fade start, 0) view depths, consumed by the renderer.</summary>
    public readonly List<Vector4> _cascadeData = new();

    /// <summary>The shadow camera (three types it OrthographicCamera; its <c>near</c> / <c>far</c> are used).</summary>
    public new OrthographicCamera camera => (OrthographicCamera)base.camera;

    public SunLightShadow() : base(new OrthographicCamera(-5, 5, 5, -5, 0.5, 500))
    {
        mapSize.set(1024, 1024);
        _viewportCount = _cascadeCount;
        _frameExtents.set(2, 1);
        for (int i = 0; i < _cascadeCount; i++)
        {
            _cameras.Add(new OrthographicCamera());
            _matrices.Add(new Matrix4());
            _frustums.Add(new Frustum());
            _cascadeData.Add(new Vector4());
        }
        while (_viewports.Count < _cascadeCount)
            _viewports.Add(new Vector4());
    }

    internal SunLightShadow cloneSun()
    {
        var c = new SunLightShadow();
        c.base_camera_copy(this);
        c.intensity = intensity;
        c.bias = bias;
        c.normalBias = normalBias;
        c.radius = radius;
        c.mapSize.copy(mapSize);
        c.autoUpdate = autoUpdate;
        c.needsUpdate = needsUpdate;
        c.blurSamples = blurSamples;
        return c;
    }
    private void base_camera_copy(SunLightShadow s) => base.camera = (Camera)s.camera.clone();
    public override LightShadow clone() => cloneSun();

    public override Camera getCamera(int cascadeIndex = 0) => _cameras[cascadeIndex];
    public Matrix4 getMatrix(int cascadeIndex = 0) => _matrices[cascadeIndex];
    public override Frustum getFrustum(int cascadeIndex = 0) => _frustums[cascadeIndex];

    /// <summary>Update the cascade cameras and shadow matrices for <paramref name="viewCamera"/> (used by the renderer).</summary>
    public override void updateMatrices(Light light, Camera? viewCamera = null)
    {
        if (viewCamera == null)
            return;
        // inset the cascade viewports so shadow filtering cannot read across atlas tiles
        double insetX = Math.Min(0.25, (Math.Ceiling(radius) + 1) / mapSize.x);
        double insetY = Math.Min(0.25, (Math.Ceiling(radius) + 1) / mapSize.y);
        for (int i = 0; i < _cascadeCount; i++)
            _viewports[i].set(i + insetX, insetY, 1 - 2 * insetX, 1 - 2 * insetY);
        double resolutionX = mapSize.x * (1 - 2 * insetX);
        double resolutionY = mapSize.y * (1 - 2 * insetY);
        double resolution = Math.Min(resolutionX, resolutionY);

        var cam = base.camera;
        double cameraNear = viewCamera.near;
        double cameraFar = Math.Max(cameraNear + 1e-6, Math.Min(cam.far, viewCamera.far));

        // practical split scheme: the average of uniform and logarithmic splits
        var splits = _cascadeSplits;
        splits[0] = cameraNear;
        for (int i = 1; i < _cascadeCount; i++)
        {
            double amount = (double)i / _cascadeCount;
            double uniform = cameraNear + (cameraFar - cameraNear) * amount;
            double logarithmic = cameraNear > 0 ? cameraNear * Math.Pow(cameraFar / cameraNear, amount) : uniform;
            splits[i] = (uniform + logarithmic) * 0.5;
        }
        splits[_cascadeCount] = cameraFar;

        _lightDirection.setFromMatrixPosition(light.matrixWorld).negate().normalize();
        _up.set(0, 1, 0);
        if (Math.Abs(_up.dot(_lightDirection)) > 0.99)
            _up.set(0, 0, 1);
        _lightOrientationMatrix.lookAt(_center.set(0, 0, 0), _lightDirection, _up);
        _viewToLightMatrix.copy(_lightOrientationMatrix).transpose().multiply(viewCamera.matrixWorld);

        // view frustum corners in light space; the rotation preserves distances, so the cascades can be fitted and
        // snapped directly in this space
        double zNear = viewCamera.reversedDepth ? 1 : viewCamera.coordinateSystem == THREE.WebGPUCoordinateSystem ? 0 : -1;
        var inverseProjectionMatrix = viewCamera.projectionMatrixInverse;
        double globalMaxZ = double.NegativeInfinity;
        for (int i = 0; i < 4; i++)
        {
            double x = i == 0 || i == 1 ? 1 : -1;
            double y = i == 0 || i == 3 ? 1 : -1;
            var nearCorner = _nearCorners[i].set(x, y, zNear).applyMatrix4(inverseProjectionMatrix);
            var farCorner = _farCorners[i];
            if (viewCamera.isPerspectiveCamera)
                farCorner.copy(nearCorner).multiplyScalar(cameraFar / cameraNear);
            else
                farCorner.set(nearCorner.x, nearCorner.y, -cameraFar);
            nearCorner.applyMatrix4(_viewToLightMatrix);
            farCorner.applyMatrix4(_viewToLightMatrix);
            globalMaxZ = Math.Max(globalMaxZ, Math.Max(nearCorner.z, farCorner.z));
        }
        // raise the ceiling one shadow range towards the light so casters outside the view frustum still cast into it
        globalMaxZ += cameraFar;
        double shadowNear = cam.near;

        for (int i = 0; i < _cascadeCount; i++)
        {
            // each cascade covers the fade band of the previous one so both can be sampled while blending
            double cascadeNear = i == 0 ? splits[0] : _cascadeData[i - 1].z;
            double cascadeFar = splits[i + 1];
            double fadeStart = cascadeFar - _cascadeFade * (cascadeFar - splits[i]);
            _cascadeData[i].set(i == 0 ? -1e10 : cascadeNear, cascadeFar, fadeStart, 0);

            // bounding sphere of the cascade slice for a rotation-stable projection
            double nearAlpha = (cascadeNear - cameraNear) / (cameraFar - cameraNear);
            double farAlpha = (cascadeFar - cameraNear) / (cameraFar - cameraNear);
            _center.set(0, 0, 0);
            for (int j = 0; j < 4; j++)
            {
                _cascadeCorners[j * 2].lerpVectors(_nearCorners[j], _farCorners[j], nearAlpha);
                _cascadeCorners[j * 2 + 1].lerpVectors(_nearCorners[j], _farCorners[j], farAlpha);
                _center.add(_cascadeCorners[j * 2]).add(_cascadeCorners[j * 2 + 1]);
            }
            _center.multiplyScalar(1.0 / 8);
            double radiusSq = 0, minZ = double.PositiveInfinity;
            for (int j = 0; j < 8; j++)
            {
                radiusSq = Math.Max(radiusSq, _cascadeCorners[j].distanceToSquared(_center));
                minZ = Math.Min(minZ, _cascadeCorners[j].z);
            }
            double r = Math.Sqrt(radiusSq);

            // snap to the texel grid to avoid shimmering when the view camera moves
            if (resolution > 1)
            {
                // pad by half a texel so snapping cannot clip a frustum corner
                r /= 1 - 1 / resolution;
                double texelSizeX = 2 * r / resolutionX;
                double texelSizeY = 2 * r / resolutionY;
                _center.x = JsMath.round(_center.x / texelSizeX) * texelSizeX;
                _center.y = JsMath.round(_center.y / texelSizeY) * texelSizeY;
            }

            // place the near plane at the caster ceiling
            _center.z = globalMaxZ + shadowNear;
            _center.applyMatrix4(_lightOrientationMatrix);

            var cascadeCamera = _cameras[i];
            cascadeCamera.position.copy(_center);
            cascadeCamera.quaternion.setFromRotationMatrix(_lightOrientationMatrix);
            cascadeCamera.left = -r;
            cascadeCamera.right = r;
            cascadeCamera.top = r;
            cascadeCamera.bottom = -r;
            cascadeCamera.near = shadowNear;
            cascadeCamera.far = globalMaxZ - minZ + 2 * shadowNear;
            cascadeCamera.coordinateSystem = cam.coordinateSystem;
            cascadeCamera.updateProjectionMatrix();
            cascadeCamera.updateMatrixWorld();

            _updateMatrix(cascadeCamera, _matrices[i], _frustums[i], _viewports[i]);
        }
    }
}
