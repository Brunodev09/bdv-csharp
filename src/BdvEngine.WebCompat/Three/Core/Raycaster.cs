namespace BdvEngine.Three;

/// <summary>Triangle hit by a ray (three's <c>intersection.face</c>).</summary>
public class Face
{
    public int a, b, c; public Vector3 normal = new(); public int materialIndex;
}

/// <summary>One raycast hit (three's intersection object). Sorted by <see cref="distance"/>.</summary>
public class Intersection
{
    public double distance;
    public double? distanceToRay;
    public Vector3 point = new();
    public Object3D @object = null!;
    /// <summary>JS-style alias of <see cref="object"/> (C# keyword) for ported code: <c>hit.obj</c>.</summary>
    public Object3D obj => @object;
    public Face? face;
    public int? faceIndex;
    public int? index;
    public int? instanceId;
    /// <summary>The <see cref="BatchedMesh"/> instance hit.</summary>
    public int? batchId;
    public Vector2? uv, uv1;
    public Vector3? normal;
    public Vector3? barycoord;
    public Vector3? pointOnLine;
}

/// <summary>three.js <c>Raycaster</c>: <c>setFromCamera(ndc, camera)</c> then <c>intersectObject(s)</c>. Triangle-exact
/// for meshes (incl. InstancedMesh with <see cref="Intersection.instanceId"/>), threshold tests for points/lines.</summary>
public class Raycaster
{
    public class RaycasterParams
    {
        public class Threshold
        {
            public double threshold = 1;
        }
        public readonly Threshold Line = new(), Points = new();
    }

    public Ray ray;
    public double near, far;
    public Camera? camera;
    public Layers layers = new();
    public readonly RaycasterParams @params = new();

    public Raycaster(Vector3? origin = null, Vector3? direction = null, double near = 0, double far = double.PositiveInfinity)
    {
        ray = new Ray(origin ?? new Vector3(), direction ?? new Vector3(0, 0, -1));
        this.near = near;
        this.far = far;
    }

    public void set(Vector3 origin, Vector3 direction) => ray.set(origin, direction);

    /// <summary><paramref name="coords"/> in normalised device coordinates (-1..1, y up), like three.</summary>
    public void setFromCamera(Vector2 coords, Camera camera)
    {
        if (camera is PerspectiveCamera)
        {
            ray.origin.setFromMatrixPosition(camera.matrixWorld);
            ray.direction.set(coords.x, coords.y, 0.5).unproject(camera).sub(ray.origin).normalize();
            this.camera = camera;
        }
        else if (camera is OrthographicCamera)
        {
            ray.origin.set(coords.x, coords.y, camera.projectionMatrix.elements[14]).unproject(camera);
            ray.direction.set(0, 0, -1).transformDirection(camera.matrixWorld);
            this.camera = camera;
        }
        else
            System.Console.Error.WriteLine("THREE.Raycaster: Unsupported camera type: " + camera.type);
    }

    public List<Intersection> intersectObject(Object3D obj, bool recursive = true, List<Intersection>? intersects = null)
    {
        intersects ??= new();
        Intersect(obj, intersects, recursive);
        intersects.Sort((a, b) => a.distance.CompareTo(b.distance));
        return intersects;
    }
    public List<Intersection> intersectObjects(IEnumerable<Object3D> objects, bool recursive = true, List<Intersection>? intersects = null)
    {
        intersects ??= new();
        foreach (var o in objects)
            Intersect(o, intersects, recursive);
        intersects.Sort((a, b) => a.distance.CompareTo(b.distance));
        return intersects;
    }
    private void Intersect(Object3D obj, List<Intersection> intersects, bool recursive)
    {
        if (obj.layers.test(layers))
        {
            if (obj.raycastOverride != null)
                obj.raycastOverride(this, intersects);
            else
                obj.raycast(this, intersects);
        }
        if (recursive)
        for (int i = 0; i < obj.children.Count; i++)
            Intersect(obj.children[i], intersects, true);
    }
}

/// <summary>three.js <c>Clock</c> (deprecated upstream in favour of <see cref="Timer"/>, still widely used). Reads the
/// ENGINE clock, so <c>BDV_FIXED_DT</c> captures are deterministic.</summary>
public class Clock
{
    public bool autoStart;
    public double startTime, oldTime, elapsedTime;
    public bool running;
    public Clock(bool autoStart = true) => this.autoStart = autoStart;
    private static double Now() => Time.Total * 1000.0;
    public void start()
    {
        startTime = Now();
        oldTime = startTime;
        elapsedTime = 0;
        running = true;
    }
    public void stop()
    {
        getElapsedTime();
        running = false;
        autoStart = false;
    }
    public double getElapsedTime()
    {
        getDelta();
        return elapsedTime;
    }
    public double getDelta()
    {
        double diff = 0;
        if (autoStart && !running)
        {
            start();
            return 0;
        }
        if (running)
        {
            double t = Now();
            diff = (t - oldTime) / 1000;
            oldTime = t;
            elapsedTime += diff;
        }
        return diff;
    }
}

/// <summary>three.js <c>Timer</c>: call <see cref="update"/> once per frame, then read <see cref="getDelta"/> /
/// <see cref="getElapsed"/> (seconds). Engine clock based.</summary>
public class Timer
{
    private double _previousTime, _currentTime, _startTime = Time.Total * 1000.0, _delta, _elapsed, _timescale = 1;
    public double getDelta() => _delta / 1000;
    public double getElapsed() => _elapsed / 1000;
    public double getTimescale() => _timescale;
    public Timer setTimescale(double t)
    {
        _timescale = t;
        return this;
    }
    public Timer reset()
    {
        _currentTime = Time.Total * 1000.0 - _startTime;
        return this;
    }
    public void connect(object document)
    {
    }
    public void disconnect()
    {
    }
    public void dispose()
    {
    }
    public Timer update(double? timestamp = null)
    {
        _previousTime = _currentTime;
        _currentTime = (timestamp ?? Time.Total * 1000.0) - _startTime;
        _delta = (_currentTime - _previousTime) * _timescale;
        _elapsed += _delta;
        return this;
    }
}
