using Silk.NET.Input;

namespace BdvEngine.Three;

/// <summary>three.js <c>Controls</c> base (examples/jsm r186).</summary>
public abstract class Controls : EventDispatcher
{
    public Object3D @object;
    public object? domElement;
    public bool enabled = true;
    public int state = -1;
    protected Controls(Object3D obj, object? domElement)
    {
        @object = obj;
        this.domElement = domElement;
    }
    public virtual void connect(object element)
    {
        domElement = element;
    }
    public virtual void disconnect()
    {
    }
    public virtual void dispose()
    {
        disconnect();
    }
    public virtual bool update(double? deltaTime = null) => false;
}

/// <summary>
/// three.js <c>OrbitControls(camera, renderer.domElement)</c> (examples/jsm r186): left-drag rotates, right-drag (or
/// shift/ctrl + left) pans, wheel / middle-drag dollies; <see cref="enableDamping"/>, <see cref="autoRotate"/>, polar /
/// azimuth / distance limits, <see cref="target"/>. Driven by the engine's input each frame (the handlers run like
/// three's DOM events, calling <see cref="update"/>); call <c>controls.update()</c> in your loop when damping or
/// auto-rotating, exactly as in three.
/// </summary>
public class OrbitControls : Controls
{
    private const int NONE = -1, ROTATE = 0, DOLLY = 1, PAN = 2;
    private const double EPS = 0.000001, TwoPI = 2 * System.Math.PI;
    private static readonly List<WeakReference<OrbitControls>> _live = new();

    public Vector3 target = new(), cursor = new();
    public double minDistance, maxDistance = double.PositiveInfinity, minZoom, maxZoom = double.PositiveInfinity;
    public double minTargetRadius, maxTargetRadius = double.PositiveInfinity;
    public double minPolarAngle, maxPolarAngle = System.Math.PI, minAzimuthAngle = double.NegativeInfinity, maxAzimuthAngle = double.PositiveInfinity;
    public bool enableDamping;
    public double dampingFactor = 0.05;
    public bool enableZoom = true; public double zoomSpeed = 1.0;
    public bool enableRotate = true; public double rotateSpeed = 1.0, keyRotateSpeed = 1.0;
    public bool enablePan = true; public double panSpeed = 1.0; public bool screenSpacePanning = true; public double keyPanSpeed = 7.0;
    public bool zoomToCursor;
    public bool autoRotate; public double autoRotateSpeed = 2.0;
    public Vector3 target0, position0;
    public double zoom0;

    private readonly Spherical _spherical = new(), _sphericalDelta = new(0, 0, 0);
    private double _scale = 1;
    private readonly Vector3 _panOffset = new();
    private readonly Vector2 _rotateStart = new(), _rotateEnd = new(), _rotateDelta = new(), _panStart = new(), _panEnd = new(), _panDelta = new(), _dollyStart = new(), _dollyEnd = new(), _dollyDelta = new();
    private readonly Vector3 _lastPosition = new(), _lastTargetPosition = new();
    private readonly Quaternion _lastQuaternion = new();
    private readonly Quaternion _quat, _quatInverse;
    private static readonly Vector3 _v = new();

    private Camera Cam => (Camera)@object;

    public OrbitControls(Camera camera, object? domElement = null) : base(camera, domElement)
    {
        target0 = target.clone();
        position0 = camera.position.clone();
        zoom0 = camera.zoom;
        _quat = new Quaternion().setFromUnitVectors(camera.up, new Vector3(0, 1, 0));
        _quatInverse = _quat.clone().invert();
        _live.Add(new WeakReference<OrbitControls>(this));
        update();
    }

    public double getPolarAngle() => _spherical.phi;
    public double getAzimuthalAngle() => _spherical.theta;
    public double getDistance() => @object.position.distanceTo(target);
    public void listenToKeyEvents(object element)
    {
    }
    public void stopListenToKeyEvents()
    {
    }
    public void saveState()
    {
        target0.copy(target);
        position0.copy(@object.position);
        zoom0 = Cam.zoom;
    }
    public void reset()
    {
        target.copy(target0);
        @object.position.copy(position0);
        Cam.zoom = zoom0;
        Cam.updateProjectionMatrix();
        dispatchEvent(new Event("change"));
        update();
        state = NONE;
    }
    public void pan(double dx, double dy)
    {
        Pan(dx, dy);
        update();
    }
    public void dollyIn(double s)
    {
        _scale *= s;
        update();
    }
    public void dollyOut(double s)
    {
        _scale /= s;
        update();
    }
    public void rotateLeft(double angle)
    {
        _sphericalDelta.theta -= angle;
        update();
    }
    public void rotateUp(double angle)
    {
        _sphericalDelta.phi -= angle;
        update();
    }

    public override bool update(double? deltaTime = null)
    {
        var position = @object.position;
        _v.copy(position).sub(target).applyQuaternion(_quat);
        _spherical.setFromVector3(_v);
        if (autoRotate && state == NONE)
            _sphericalDelta.theta -= deltaTime.HasValue ? TwoPI / 60 * autoRotateSpeed * deltaTime.Value : TwoPI / 60 / 60 * autoRotateSpeed;
        if (enableDamping)
        {
            _spherical.theta += _sphericalDelta.theta * dampingFactor;
            _spherical.phi += _sphericalDelta.phi * dampingFactor;
        }
        else
        {
            _spherical.theta += _sphericalDelta.theta;
            _spherical.phi += _sphericalDelta.phi;
        }
        double min = minAzimuthAngle, max = maxAzimuthAngle;
        if (double.IsFinite(min) && double.IsFinite(max))
        {
            if (min < -System.Math.PI)
                min += TwoPI;
            else if (min > System.Math.PI)
                min -= TwoPI;
            if (max < -System.Math.PI)
                max += TwoPI;
            else if (max > System.Math.PI)
                max -= TwoPI;
            if (min <= max)
                _spherical.theta = System.Math.Max(min, System.Math.Min(max, _spherical.theta));
            else
                _spherical.theta = _spherical.theta > (min + max) / 2 ? System.Math.Max(min, _spherical.theta) : System.Math.Min(max, _spherical.theta);
        }
        _spherical.phi = System.Math.Max(minPolarAngle, System.Math.Min(maxPolarAngle, _spherical.phi));
        _spherical.makeSafe();
        if (enableDamping)
            target.addScaledVector(_panOffset, dampingFactor);
        else
            target.add(_panOffset);
        target.sub(cursor).clampLength(minTargetRadius, maxTargetRadius).add(cursor);
        bool zoomChanged = false;
        if (@object is OrthographicCamera)
            _spherical.radius = Clamp(_spherical.radius);
        else
        {
            double prev = _spherical.radius;
            _spherical.radius = Clamp(_spherical.radius * _scale);
            zoomChanged = prev != _spherical.radius;
        }
        _v.setFromSpherical(_spherical).applyQuaternion(_quatInverse);
        position.copy(target).add(_v);
        @object.lookAt(target);
        if (enableDamping)
        {
            _sphericalDelta.theta *= 1 - dampingFactor;
            _sphericalDelta.phi *= 1 - dampingFactor;
            _panOffset.multiplyScalar(1 - dampingFactor);
        }
        else
        {
            _sphericalDelta.set(0, 0, 0);
            _panOffset.set(0, 0, 0);
        }
        if (@object is OrthographicCamera oc)
        {
            double prevZoom = oc.zoom;
            oc.zoom = System.Math.Max(minZoom, System.Math.Min(maxZoom, oc.zoom / _scale));
            if (prevZoom != oc.zoom)
            {
                oc.updateProjectionMatrix();
                zoomChanged = true;
            }
        }
        _scale = 1;
        if (zoomChanged || _lastPosition.distanceToSquared(@object.position) > EPS || 8 * (1 - _lastQuaternion.dot(@object.quaternion)) > EPS || _lastTargetPosition.distanceToSquared(target) > EPS)
        {
            dispatchEvent(new Event("change"));
            _lastPosition.copy(@object.position);
            _lastQuaternion.copy(@object.quaternion);
            _lastTargetPosition.copy(target);
            return true;
        }
        return false;
    }

    private double Clamp(double d) => System.Math.Max(minDistance, System.Math.Min(maxDistance, d));
    private static double ZoomScale(double delta, double zoomSpeed) => System.Math.Pow(0.95, zoomSpeed * System.Math.Abs(delta * 0.01));
    private void PanLeft(double distance, Matrix4 m)
    {
        _v.setFromMatrixColumn(m, 0).multiplyScalar(-distance);
        _panOffset.add(_v);
    }
    private void PanUp(double distance, Matrix4 m)
    {
        if (screenSpacePanning)
            _v.setFromMatrixColumn(m, 1);
        else
        {
            _v.setFromMatrixColumn(m, 0);
            _v.crossVectors(@object.up, _v);
        }
        _v.multiplyScalar(distance);
        _panOffset.add(_v);
    }
    private void Pan(double dx, double dy)
    {
        double h = THREE.window.innerHeight, w = THREE.window.innerWidth;
        if (@object is PerspectiveCamera pc)
        {
            _v.copy(@object.position).sub(target);
            double td = _v.length() * System.Math.Tan(pc.fov / 2 * System.Math.PI / 180.0);
            PanLeft(2 * dx * td / h, @object.matrix);
            PanUp(2 * dy * td / h, @object.matrix);
        }
        else if (@object is OrthographicCamera oc)
        {
            PanLeft(dx * (oc.right - oc.left) / oc.zoom / w, @object.matrix);
            PanUp(dy * (oc.top - oc.bottom) / oc.zoom / h, @object.matrix);
        }
    }

    // ── input (the engine's polled state replayed as three's pointer/wheel/key handlers) ──

    private bool _down;
    private void Poll()
    {
        if (!enabled || InputManager.UiWantsMouse)
        {
            if (_down && !(InputManager.IsLeftDown || InputManager.IsRightDown || InputManager.IsMiddleDown))
            {
                _down = false;
                state = NONE;
                dispatchEvent(new Event("end"));
            }
            return;
        }
        var mp = InputManager.GetMousePosition();
        double x = mp.X, y = mp.Y;
        bool anyDown = InputManager.IsLeftDown || InputManager.IsRightDown || InputManager.IsMiddleDown;
        if (!_down && anyDown)
        {
            bool mod = InputManager.IsKeyDown(Key.ShiftLeft) || InputManager.IsKeyDown(Key.ShiftRight) || InputManager.IsKeyDown(Key.ControlLeft) || InputManager.IsKeyDown(Key.SuperLeft);
            int action = InputManager.IsLeftDown ? THREE.MOUSE.ROTATE : InputManager.IsMiddleDown ? THREE.MOUSE.DOLLY : THREE.MOUSE.PAN;
            if (action == THREE.MOUSE.ROTATE && mod)
                action = THREE.MOUSE.PAN;
            else if (action == THREE.MOUSE.PAN && mod)
                action = THREE.MOUSE.ROTATE;
            state = NONE;
            if (action == THREE.MOUSE.DOLLY && enableZoom)
            {
                _dollyStart.set(x, y);
                state = DOLLY;
            }
            else if (action == THREE.MOUSE.ROTATE && enableRotate)
            {
                _rotateStart.set(x, y);
                state = ROTATE;
            }
            else if (action == THREE.MOUSE.PAN && enablePan)
            {
                _panStart.set(x, y);
                state = PAN;
            }
            _down = true;
            if (state != NONE)
                dispatchEvent(new Event("start"));
        }
        else if (_down && anyDown)
        {
            double h = THREE.window.innerHeight;
            switch (state)
            {
                case ROTATE when enableRotate:
                    _rotateEnd.set(x, y);
                    _rotateDelta.subVectors(_rotateEnd, _rotateStart).multiplyScalar(rotateSpeed);
                    if (_rotateDelta.x != 0 || _rotateDelta.y != 0)
                    {
                        _sphericalDelta.theta -= TwoPI * _rotateDelta.x / h;
                        _sphericalDelta.phi -= TwoPI * _rotateDelta.y / h;
                        _rotateStart.copy(_rotateEnd);
                        update();
                    }
                    break;
                case DOLLY when enableZoom:
                    _dollyEnd.set(x, y);
                    _dollyDelta.subVectors(_dollyEnd, _dollyStart);
                    if (_dollyDelta.y > 0)
                        _scale /= ZoomScale(_dollyDelta.y, zoomSpeed);
                    else if (_dollyDelta.y < 0)
                        _scale *= ZoomScale(_dollyDelta.y, zoomSpeed);
                    _dollyStart.copy(_dollyEnd);
                    if (_dollyDelta.y != 0)
                        update();
                    break;
                case PAN when enablePan:
                    _panEnd.set(x, y);
                    _panDelta.subVectors(_panEnd, _panStart).multiplyScalar(panSpeed);
                    if (_panDelta.x != 0 || _panDelta.y != 0)
                    {
                        Pan(_panDelta.x, _panDelta.y);
                        _panStart.copy(_panEnd);
                        update();
                    }
                    break;
            }
        }
        else if (_down && !anyDown)
        {
            _down = false;
            if (state != NONE)
                dispatchEvent(new Event("end"));
            state = NONE;
        }
        float wheel = InputManager.ConsumeWheelDelta();
        if (wheel != 0 && enableZoom && state == NONE)
        {
            double deltaY = -wheel * 100;   // one wheel notch ≈ Chrome's 100 px
            dispatchEvent(new Event("start"));
            if (deltaY < 0)
                _scale *= ZoomScale(deltaY, zoomSpeed);
            else
                _scale /= ZoomScale(deltaY, zoomSpeed);
            update();
            dispatchEvent(new Event("end"));
        }
    }

    /// <summary>Called by <see cref="ThreeApp"/> once per frame before your animate callback.</summary>
    internal static void PollAll()
    {
        for (int i = _live.Count - 1; i >= 0; i--)
        {
            if (!_live[i].TryGetTarget(out var c))
            {
                _live.RemoveAt(i);
                continue;
            }
            c.Poll();
        }
    }
    public override void dispose()
    {
        base.dispose();
        enabled = false;
    }
}
