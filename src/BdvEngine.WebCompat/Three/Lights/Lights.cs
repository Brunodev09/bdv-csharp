namespace BdvEngine.Three;

/// <summary>three.js <c>Light</c> base (physically based intensities, r155+).</summary>
public abstract class Light : Object3D
{
    public Color color;
    public double intensity;
    public override bool isLight => true;
    protected Light(Color? color, double intensity)
    {
        type = "Light";
        this.color = color != null ? new Color(color) : new Color();
        this.intensity = intensity;
    }
    public override Object3D copy(Object3D source, bool recursive = true)
    {
        base.copy(source, recursive);
        if (source is Light l)
        {
            color.copy(l.color);
            intensity = l.intensity;
        }
        return this;
    }
}

/// <summary>three.js <c>AmbientLight</c>: irradiance colour × intensity on every surface.</summary>
public class AmbientLight : Light
{
    public override bool isAmbientLight => true;
    public AmbientLight(Color? color = null, double intensity = 1) : base(color, intensity) { type = "AmbientLight"; }
    public override Object3D clone(bool recursive = true) => new AmbientLight().copy(this, recursive);
}

/// <summary>three.js <c>HemisphereLight(sky, ground, intensity)</c>: sky colour from the light's direction (its
/// position, default +Y), ground colour from the opposite side.</summary>
public class HemisphereLight : Light
{
    public override bool isHemisphereLight => true;
    public Color groundColor;
    public HemisphereLight(Color? skyColor = null, Color? groundColor = null, double intensity = 1) : base(skyColor, intensity)
    {
        type = "HemisphereLight";
        position.copy(DEFAULT_UP);
        updateMatrix();
        this.groundColor = groundColor != null ? new Color(groundColor) : new Color();
    }
    public override Object3D copy(Object3D source, bool recursive = true)
    {
        base.copy(source, recursive);
        if (source is HemisphereLight h)
            groundColor.copy(h.groundColor);
        return this;
    }
    public override Object3D clone(bool recursive = true) => new HemisphereLight().copy(this, recursive);
}

/// <summary>three.js light shadow settings (r186 LightShadow). <see cref="SunLight"/> and <see cref="PointLight"/> shadows are
/// rendered like three's WebGLShadowMap into <see cref="map"/> (a WebGLRenderTarget with a depth texture the programs sample);
/// the first shadow-casting <see cref="DirectionalLight"/> uses the engine's sun shadow map (its camera box sizes it).</summary>
public class LightShadow
{
    public Camera camera;
    public double intensity = 1, bias, normalBias, radius = 1;
    public int blurSamples = 8;
    public Vector2 mapSize = new(512, 512);
    public int mapType = THREE.UnsignedByteType;
    public Matrix4 matrix = new();
    public bool autoUpdate = true, needsUpdate;
    /// <summary>three's shadow map target: created by the renderer's shadow pass (null until then). Dispose it and set it to
    /// null to re-allocate it (three's way after a mapSize change).</summary>
    public WebGLRenderTarget? map, mapPass;
    public Frustum _frustum = new();
    public Vector2 _frameExtents = new(1, 1);
    public int _viewportCount = 1;
    public List<Vector4> _viewports = new() { new Vector4(0, 0, 1, 1) };
    public LightShadow(Camera camera) => this.camera = camera;
    public virtual LightShadow clone() => new LightShadow((Camera)camera.clone()).copyFrom(this);
    protected LightShadow copyFrom(LightShadow s)
    {
        intensity = s.intensity;
        bias = s.bias;
        normalBias = s.normalBias;
        radius = s.radius;
        mapSize.copy(s.mapSize);
        autoUpdate = s.autoUpdate;
        return this;
    }
    public int getViewportCount() => _viewportCount;
    public virtual Camera getCamera(int viewportIndex = 0) => camera;
    public virtual Frustum getFrustum(int viewportIndex = 0) => _frustum;
    public Vector4 getViewport(int viewportIndex) => _viewports[viewportIndex];
    public Vector2 getFrameExtents() => _frameExtents;

    private static readonly Matrix4 _projScreenMatrix = new();
    private static readonly Vector3 _lightPositionWorld = new(), _lookTarget = new();
    /// <summary>three's <c>updateMatrices(light)</c>: the shadow camera at the light looking at its target, then the shadow matrix.</summary>
    public virtual void updateMatrices(Light light, Camera? viewCamera = null)
    {
        var shadowCamera = camera;
        _lightPositionWorld.setFromMatrixPosition(light.matrixWorld);
        shadowCamera.position.copy(_lightPositionWorld);
        var target = light switch
        {
            DirectionalLight d => d.target,
            SpotLight s => s.target,
            _ => null
        };
        if (target != null)
        {
            _lookTarget.setFromMatrixPosition(target.matrixWorld);
            shadowCamera.lookAt(_lookTarget);
        }
        shadowCamera.updateMatrixWorld();
        _updateMatrix(shadowCamera, matrix, _frustum);
    }
    /// <summary>three's <c>_updateMatrix(shadowCamera, shadowMatrix, frustum, viewport)</c>: frustum + bias · projection · view, with
    /// a viewport of the frame extents (atlas tiles).</summary>
    public void _updateMatrix(Camera shadowCamera, Matrix4 shadowMatrix, Frustum frustum, Vector4? viewport = null)
    {
        _projScreenMatrix.multiplyMatrices(shadowCamera.projectionMatrix, shadowCamera.matrixWorldInverse);
        frustum.setFromProjectionMatrix(_projScreenMatrix, shadowCamera.coordinateSystem, shadowCamera.reversedDepth);
        var frameExtents = _frameExtents;
        double scaleX = viewport != null ? viewport.z / frameExtents.x : 1;
        double scaleY = viewport != null ? viewport.w / frameExtents.y : 1;
        double offsetX = viewport != null ? viewport.x / frameExtents.x : 0;
        double offsetY = viewport != null ? viewport.y / frameExtents.y : 0;
        if (shadowCamera.coordinateSystem == THREE.WebGPUCoordinateSystem || shadowCamera.reversedDepth)
            shadowMatrix.set(0.5 * scaleX, 0, 0, 0.5 * scaleX + offsetX, 0, 0.5 * scaleY, 0, 0.5 * scaleY + offsetY, 0, 0, 1, 0, 0, 0, 0, 1);
        else
            shadowMatrix.set(0.5 * scaleX, 0, 0, 0.5 * scaleX + offsetX, 0, 0.5 * scaleY, 0, 0.5 * scaleY + offsetY, 0, 0, 0.5, 0.5, 0, 0, 0, 1);
        shadowMatrix.multiply(_projScreenMatrix);
    }
    public void dispose()
    {
        map?.dispose();
        mapPass?.dispose();
    }
}

public class DirectionalLightShadow : LightShadow
{
    public DirectionalLightShadow() : base(new OrthographicCamera(-5, 5, 5, -5, 0.5, 500)) { }
    /// <summary>The shadow camera (three types it OrthographicCamera: <c>sun.shadow.camera.left = -10</c>).</summary>
    public new OrthographicCamera camera => (OrthographicCamera)base.camera;
    public OrthographicCamera ortho => (OrthographicCamera)base.camera;
}
public class SpotLightShadow : LightShadow
{
    public double focus = 1, aspect = 1;
    public SpotLightShadow() : base(new PerspectiveCamera(50, 1, 0.5, 500)) { }
    public new PerspectiveCamera camera => (PerspectiveCamera)base.camera;
}
public class PointLightShadow : LightShadow
{
    public PointLightShadow() : base(new PerspectiveCamera(90, 1, 0.5, 500)) { }
    public new PerspectiveCamera camera => (PerspectiveCamera)base.camera;
}

/// <summary>three.js <c>DirectionalLight(color, intensity)</c>: shines from <see cref="Object3D.position"/> toward
/// <see cref="target"/> (add the target to the scene, or move it, to aim).</summary>
public class DirectionalLight : Light
{
    public override bool isDirectionalLight => true;
    public Object3D target = new();
    public DirectionalLightShadow shadow = new();
    public DirectionalLight(Color? color = null, double intensity = 1) : base(color, intensity)
    {
        type = "DirectionalLight";
        position.copy(DEFAULT_UP);
        updateMatrix();
    }
    public override Object3D copy(Object3D source, bool recursive = true)
    {
        base.copy(source, recursive);
        if (source is DirectionalLight d)
        {
            target = d.target.clone();
            shadow = (DirectionalLightShadow)new DirectionalLightShadow().CopyShadow(d.shadow);
        }
        return this;
    }
    public override Object3D clone(bool recursive = true) => new DirectionalLight().copy(this, recursive);
    public override void dispose()
    {
        base.dispose();
        shadow.dispose();
    }
}

/// <summary>three.js <c>PointLight(color, intensity, distance = 0 (infinite), decay = 2)</c>.</summary>
public class PointLight : Light
{
    public override bool isPointLight => true;
    public double distance, decay;
    public PointLightShadow shadow = new();
    public PointLight(Color? color = null, double intensity = 1, double distance = 0, double decay = 2) : base(color, intensity)
    {
        type = "PointLight";
        this.distance = distance;
        this.decay = decay;
    }
    public double power
    {
        get => intensity * 4 * System.Math.PI; set => intensity = value / (4 * System.Math.PI);
    }
    public override Object3D copy(Object3D source, bool recursive = true)
    {
        base.copy(source, recursive);
        if (source is PointLight p)
        {
            distance = p.distance;
            decay = p.decay;
        }
        return this;
    }
    public override Object3D clone(bool recursive = true) => new PointLight().copy(this, recursive);
}

/// <summary>three.js <c>SpotLight(color, intensity, distance, angle (half, radians), penumbra, decay)</c>.</summary>
public class SpotLight : Light
{
    public override bool isSpotLight => true;
    public Object3D target = new();
    public double distance, angle, penumbra, decay;
    public Texture? map;
    public SpotLightShadow shadow = new();
    public SpotLight(Color? color = null, double intensity = 1, double distance = 0, double angle = System.Math.PI / 3, double penumbra = 0, double decay = 2) : base(color, intensity)
    {
        type = "SpotLight";
        position.copy(DEFAULT_UP);
        updateMatrix();
        this.distance = distance;
        this.angle = angle;
        this.penumbra = penumbra;
        this.decay = decay;
    }
    public double power
    {
        get => intensity * System.Math.PI; set => intensity = value / System.Math.PI;
    }
    public override Object3D copy(Object3D source, bool recursive = true)
    {
        base.copy(source, recursive);
        if (source is SpotLight s)
        {
            distance = s.distance;
            angle = s.angle;
            penumbra = s.penumbra;
            decay = s.decay;
            target = s.target.clone();
            map = s.map;
        }
        return this;
    }
    public override Object3D clone(bool recursive = true) => new SpotLight().copy(this, recursive);
}

/// <summary>three.js <c>RectAreaLight</c> — not rendered by the engine (accepted so ported scenes build; approximated by
/// nothing). Use a SpotLight/PointLight instead.</summary>
public class RectAreaLight : Light
{
    public double width, height;
    public RectAreaLight(Color? color = null, double intensity = 1, double width = 10, double height = 10) : base(color, intensity) { type = "RectAreaLight"; this.width = width; this.height = height; }
}

internal static class LightShadowExt
{
    public static LightShadow CopyShadow(this LightShadow dst, LightShadow src)
    {
        dst.intensity = src.intensity;
        dst.bias = src.bias;
        dst.normalBias = src.normalBias;
        dst.radius = src.radius;
        dst.mapSize.copy(src.mapSize);
        dst.autoUpdate = src.autoUpdate;
        ((LightShadow)dst).camera.copy(((LightShadow)src).camera);
        return dst;
    }
}
