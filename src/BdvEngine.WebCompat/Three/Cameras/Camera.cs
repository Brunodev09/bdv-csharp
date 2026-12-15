namespace BdvEngine.Three;

/// <summary>three.js <c>Camera</c> base: <see cref="matrixWorldInverse"/> (view) and <see cref="projectionMatrix"/>. Concrete like
/// three's: <c>new Camera()</c> has the identity projection (full-screen passes render with it: clip space = view space).</summary>
public class Camera : Object3D
{
    public Matrix4 matrixWorldInverse = new(), projectionMatrix = new(), projectionMatrixInverse = new();
    public int coordinateSystem = THREE.WebGLCoordinateSystem;
    public bool reversedDepth => false;
    public double zoom = 1;
    public double near, far;
    public override bool isCamera => true;
    public virtual bool isPerspectiveCamera => false;
    public virtual bool isOrthographicCamera => false;
    public Camera()
    {
        type = "Camera";
    }

    /// <summary>three's base Camera has no projection to update (subclasses rebuild <see cref="projectionMatrix"/>).</summary>
    public virtual void updateProjectionMatrix()
    {
    }
    public override Object3D clone(bool recursive = true) => new Camera().copy(this, recursive);

    public override Object3D copy(Object3D source, bool recursive = true)
    {
        base.copy(source, recursive);
        if (source is Camera c)
        {
            matrixWorldInverse.copy(c.matrixWorldInverse);
            projectionMatrix.copy(c.projectionMatrix);
            projectionMatrixInverse.copy(c.projectionMatrixInverse);
            coordinateSystem = c.coordinateSystem;
        }
        return this;
    }
    public override Vector3 getWorldDirection(Vector3 target) => base.getWorldDirection(target).negate();
    public override void updateMatrixWorld(bool force = false)
    {
        base.updateMatrixWorld(force);
        UpdateInverse();
    }
    public override void updateWorldMatrix(bool updateParents, bool updateChildren, bool force = false)
    {
        base.updateWorldMatrix(updateParents, updateChildren, force);
        UpdateInverse();
    }
    private void UpdateInverse()
    {
        matrixWorld.decompose(_position, _quaternion, _scale);
        if (_scale.x == 1 && _scale.y == 1 && _scale.z == 1)
            matrixWorldInverse.copy(matrixWorld).invert();
        else
            matrixWorldInverse.compose(_position, _quaternion, _scale.set(1, 1, 1)).invert();
    }
    private static readonly Vector3 _position = new(), _scale = new();
    private static readonly Quaternion _quaternion = new();
}

/// <summary>Sub-view of a larger render (three's <c>camera.view</c>, see <see cref="PerspectiveCamera.setViewOffset"/>).</summary>
public class CameraView
{
    public bool enabled = true; public double fullWidth = 1, fullHeight = 1, offsetX, offsetY, width = 1, height = 1;
}

/// <summary>three.js <c>PerspectiveCamera(fov°, aspect, near, far)</c>. Call <see cref="updateProjectionMatrix"/> after
/// changing fov/aspect/near/far/zoom.</summary>
public class PerspectiveCamera : Camera
{
    public double fov, focus = 10, aspect, filmGauge = 35, filmOffset;
    public CameraView? view;
    public override bool isPerspectiveCamera => true;

    public PerspectiveCamera(double fov = 50, double aspect = 1, double near = 0.1, double far = 2000)
    {
        type = "PerspectiveCamera";
        this.fov = fov;
        this.near = near;
        this.far = far;
        this.aspect = aspect;
        updateProjectionMatrix();
    }
    public override Object3D copy(Object3D source, bool recursive = true)
    {
        base.copy(source, recursive);
        if (source is PerspectiveCamera c)
        {
            fov = c.fov;
            zoom = c.zoom;
            near = c.near;
            far = c.far;
            focus = c.focus;
            aspect = c.aspect;
            view = c.view == null ? null : new CameraView { enabled = c.view.enabled, fullWidth = c.view.fullWidth, fullHeight = c.view.fullHeight, offsetX = c.view.offsetX, offsetY = c.view.offsetY, width = c.view.width, height = c.view.height };
            filmGauge = c.filmGauge;
            filmOffset = c.filmOffset;
        }
        return this;
    }
    public override Object3D clone(bool recursive = true) => new PerspectiveCamera().copy(this, recursive);
    public void setFocalLength(double focalLength)
    {
        fov = MathUtils.RAD2DEG * 2 * System.Math.Atan(0.5 * getFilmHeight() / focalLength);
        updateProjectionMatrix();
    }
    public double getFocalLength() => 0.5 * getFilmHeight() / System.Math.Tan(MathUtils.DEG2RAD * 0.5 * fov);
    public double getEffectiveFOV() => MathUtils.RAD2DEG * 2 * System.Math.Atan(System.Math.Tan(MathUtils.DEG2RAD * 0.5 * fov) / zoom);
    public double getFilmWidth() => filmGauge * System.Math.Min(aspect, 1);
    public double getFilmHeight() => filmGauge / System.Math.Max(aspect, 1);
    public void getViewBounds(double distance, Vector2 minTarget, Vector2 maxTarget)
    {
        _v3.set(-1, -1, 0.5).applyMatrix4(projectionMatrixInverse);
        minTarget.set(_v3.x, _v3.y).multiplyScalar(-distance / _v3.z);
        _v3.set(1, 1, 0.5).applyMatrix4(projectionMatrixInverse);
        maxTarget.set(_v3.x, _v3.y).multiplyScalar(-distance / _v3.z);
    }
    public Vector2 getViewSize(double distance, Vector2 target)
    {
        getViewBounds(distance, _minT, _maxT);
        return target.subVectors(_maxT, _minT);
    }
    public void setViewOffset(double fullWidth, double fullHeight, double x, double y, double width, double height)
    {
        aspect = fullWidth / fullHeight;
        view ??= new CameraView();
        view.enabled = true;
        view.fullWidth = fullWidth;
        view.fullHeight = fullHeight;
        view.offsetX = x;
        view.offsetY = y;
        view.width = width;
        view.height = height;
        updateProjectionMatrix();
    }
    public void clearViewOffset()
    {
        if (view != null)
            view.enabled = false;
        updateProjectionMatrix();
    }
    public override void updateProjectionMatrix()
    {
        double top = near * System.Math.Tan(MathUtils.DEG2RAD * 0.5 * fov) / zoom, height = 2 * top, width = aspect * height, left = -0.5 * width;
        if (view != null && view.enabled)
        {
            left += view.offsetX * width / view.fullWidth;
            top -= view.offsetY * height / view.fullHeight;
            width *= view.width / view.fullWidth;
            height *= view.height / view.fullHeight;
        }
        if (filmOffset != 0)
            left += near * filmOffset / getFilmWidth();
        projectionMatrix.makePerspective(left, left + width, top, top - height, near, far, coordinateSystem);
        projectionMatrixInverse.copy(projectionMatrix).invert();
    }
    private static readonly Vector3 _v3 = new();
    private static readonly Vector2 _minT = new(), _maxT = new();
}

/// <summary>three.js <c>OrthographicCamera(left, right, top, bottom, near, far)</c>.</summary>
public class OrthographicCamera : Camera
{
    public double left, right, top, bottom;
    public CameraView? view;
    public override bool isOrthographicCamera => true;

    public OrthographicCamera(double left = -1, double right = 1, double top = 1, double bottom = -1, double near = 0.1, double far = 2000)
    {
        type = "OrthographicCamera";
        this.left = left;
        this.right = right;
        this.top = top;
        this.bottom = bottom;
        this.near = near;
        this.far = far;
        updateProjectionMatrix();
    }
    public override Object3D copy(Object3D source, bool recursive = true)
    {
        base.copy(source, recursive);
        if (source is OrthographicCamera c)
        {
            left = c.left;
            right = c.right;
            top = c.top;
            bottom = c.bottom;
            near = c.near;
            far = c.far;
            zoom = c.zoom;
        }
        return this;
    }
    public override Object3D clone(bool recursive = true) => new OrthographicCamera().copy(this, recursive);
    public void setViewOffset(double fullWidth, double fullHeight, double x, double y, double width, double height)
    {
        view ??= new CameraView();
        view.enabled = true;
        view.fullWidth = fullWidth;
        view.fullHeight = fullHeight;
        view.offsetX = x;
        view.offsetY = y;
        view.width = width;
        view.height = height;
        updateProjectionMatrix();
    }
    public void clearViewOffset()
    {
        if (view != null)
            view.enabled = false;
        updateProjectionMatrix();
    }
    public override void updateProjectionMatrix()
    {
        double dx = (right - left) / (2 * zoom), dy = (top - bottom) / (2 * zoom), cx = (right + left) / 2, cy = (top + bottom) / 2;
        double l = cx - dx, r = cx + dx, t = cy + dy, b = cy - dy;
        if (view != null && view.enabled)
        {
            double scaleW = (right - left) / view.fullWidth / zoom, scaleH = (top - bottom) / view.fullHeight / zoom;
            l += scaleW * view.offsetX;
            r = l + scaleW * view.width;
            t -= scaleH * view.offsetY;
            b = t - scaleH * view.height;
        }
        projectionMatrix.makeOrthographic(l, r, t, b, near, far, coordinateSystem);
        projectionMatrixInverse.copy(projectionMatrix).invert();
    }
}
