using System.Dynamic;

namespace BdvEngine.Three;

/// <summary>
/// three.js <c>Object3D</c>: the scene-graph node. <see cref="position"/>, <see cref="rotation"/> (Euler, XYZ) and
/// <see cref="quaternion"/> are linked exactly like three. The renderer mirrors every rendered node onto an engine
/// <c>SimObject</c> lazily (structure changes are tracked, transforms are copied each frame without allocating).
/// </summary>
public class Object3D : EventDispatcher
{
    public static Vector3 DEFAULT_UP = new(0, 1, 0);
    public static bool DEFAULT_MATRIX_AUTO_UPDATE = true;
    public static bool DEFAULT_MATRIX_WORLD_AUTO_UPDATE = true;
    private static int _object3DId;

    public readonly int id = _object3DId++;
    public string uuid = MathUtils.generateUUID();
    public string name = "";
    public string type = "Object3D";
    public Object3D? parent;
    public readonly List<Object3D> children = new();
    public Vector3 up = DEFAULT_UP.clone();

    private readonly Vector3 _position = new();
    private readonly Euler _rotation = new();
    private readonly Quaternion _quaternion = new();
    private readonly Vector3 _scale = new(1, 1, 1);
    /// <summary>Local position (assigning copies into the same object, like three's read-only property).</summary>
    public Vector3 position
    {
        get => _position; set => _position.copy(value);
    }
    public Euler rotation
    {
        get => _rotation; set => _rotation.copy(value);
    }
    public Quaternion quaternion
    {
        get => _quaternion; set => _quaternion.copy(value);
    }
    public Vector3 scale
    {
        get => _scale; set => _scale.copy(value);
    }
    public readonly Matrix4 modelViewMatrix = new();
    public readonly Matrix3 normalMatrix = new();

    public Matrix4 matrix = new();
    public Matrix4 matrixWorld = new();
    public bool matrixAutoUpdate = DEFAULT_MATRIX_AUTO_UPDATE;
    public bool matrixWorldAutoUpdate = DEFAULT_MATRIX_WORLD_AUTO_UPDATE;
    public bool matrixWorldNeedsUpdate;
    public Layers layers = new();
    public bool visible = true;
    public bool castShadow;
    public bool receiveShadow;
    public bool frustumCulled = true;
    public int renderOrder;
    public List<AnimationClip> animations = new();
    public Material? customDepthMaterial, customDistanceMaterial;
    public bool @static;
    /// <summary>Free-form data, dynamic like JS: <c>mesh.userData.speed = 2</c>.</summary>
    public dynamic userData = new ExpandoObject();
    public Vector3? pivot;

    /// <summary>Called by the renderer right before this object's frame is submitted (three's onBeforeRender).</summary>
    public Action<WebGLRenderer, Scene, Camera, BufferGeometry?, Material?, GeometryGroup?>? onBeforeRender;
    public Action<WebGLRenderer, Scene, Camera, BufferGeometry?, Material?, GeometryGroup?>? onAfterRender;
    /// <summary>three's shadow-pass hooks <c>(renderer, object, camera, shadowCamera, geometry, depthMaterial, group)</c>.
    /// Accepted for ported code; the engine renders the sun's shadow map itself and does not call them.</summary>
    public Action<WebGLRenderer, Object3D, Camera, Camera, BufferGeometry?, Material?, GeometryGroup?>? onBeforeShadow, onAfterShadow;

    public virtual bool isObject3D => true;
    public virtual bool isMesh => false;
    public virtual bool isLight => false;
    public virtual bool isCamera => false;
    public virtual bool isGroup => false;
    public virtual bool isScene => false;
    public virtual bool isPoints => false;
    public virtual bool isLine => false;
    public virtual bool isSprite => false;
    public virtual bool isBone => false;
    public virtual bool isInstancedMesh => false;
    public virtual bool isSkinnedMesh => false;
    public virtual bool isDirectionalLight => false;
    public virtual bool isHemisphereLight => false;
    public virtual bool isAmbientLight => false;
    public virtual bool isPointLight => false;
    public virtual bool isSpotLight => false;

    // ── engine bridge (renderer-owned) ──
    internal NodeBridge? _bridge;
    /// <summary>The engine mirror shadow-map renders draw (a separate SimObject tree: depth-material components never churn
    /// the colour tree's).</summary>
    internal NodeBridge? _shadowBridge;
    internal int _structVersion;
    /// <summary>The geometry of drawable objects (Mesh, Points, Line, Sprite), else null.</summary>
    public virtual BufferGeometry? GeometryOrNull => null;
    /// <summary>Object-level bounds (InstancedMesh, SkinnedMesh) used instead of the geometry's.</summary>
    public virtual Box3? ObjectBoundingBox => null;
    public virtual Sphere? ObjectBoundingSphere => null;

    public Object3D()
    {
        _rotation._onChange(() => _quaternion.setFromEuler(_rotation, false));
        _quaternion._onChange(() => _rotation.setFromQuaternion(_quaternion, null, false));
        CoreHooks.TrackObject?.Invoke(this);   // [editor] "Created at src/….ts:line" (off: a folded static test)
    }

    public void applyMatrix4(Matrix4 m)
    {
        if (matrixAutoUpdate)
            updateMatrix();
        matrix.premultiply(m);
        matrix.decompose(_position, _quaternion, _scale);
    }
    public Object3D applyQuaternion(Quaternion q)
    {
        _quaternion.premultiply(q);
        return this;
    }
    public void setRotationFromAxisAngle(Vector3 axis, double angle) => _quaternion.setFromAxisAngle(axis, angle);
    public void setRotationFromEuler(Euler e) => _quaternion.setFromEuler(e, true);
    public void setRotationFromMatrix(Matrix4 m) => _quaternion.setFromRotationMatrix(m);
    public void setRotationFromQuaternion(Quaternion q) => _quaternion.copy(q);
    public Object3D rotateOnAxis(Vector3 axis, double angle)
    {
        _q1.setFromAxisAngle(axis, angle);
        _quaternion.multiply(_q1);
        return this;
    }
    public Object3D rotateOnWorldAxis(Vector3 axis, double angle)
    {
        _q1.setFromAxisAngle(axis, angle);
        _quaternion.premultiply(_q1);
        return this;
    }
    public Object3D rotateX(double angle) => rotateOnAxis(_xAxis, angle);
    public Object3D rotateY(double angle) => rotateOnAxis(_yAxis, angle);
    public Object3D rotateZ(double angle) => rotateOnAxis(_zAxis, angle);
    public Object3D translateOnAxis(Vector3 axis, double distance)
    {
        _v1.copy(axis).applyQuaternion(_quaternion);
        _position.add(_v1.multiplyScalar(distance));
        return this;
    }
    public Object3D translateX(double d) => translateOnAxis(_xAxis, d);
    public Object3D translateY(double d) => translateOnAxis(_yAxis, d);
    public Object3D translateZ(double d) => translateOnAxis(_zAxis, d);
    public Vector3 localToWorld(Vector3 v)
    {
        updateWorldMatrix(true, false);
        return v.applyMatrix4(matrixWorld);
    }
    public Vector3 worldToLocal(Vector3 v)
    {
        updateWorldMatrix(true, false);
        return v.applyMatrix4(_m1.copy(matrixWorld).invert());
    }

    public void lookAt(Vector3 v) => lookAt(v.x, v.y, v.z);
    public virtual void lookAt(double x, double y, double z)
    {
        _target.set(x, y, z);
        var p = parent;
        updateWorldMatrix(true, false);
        _position0.setFromMatrixPosition(matrixWorld);
        if (isCamera || isLight)
            _m1.lookAt(_position0, _target, up);
        else
            _m1.lookAt(_target, _position0, up);
        _quaternion.setFromRotationMatrix(_m1);
        if (p != null)
        {
            _m1.extractRotation(p.matrixWorld);
            _q1.setFromRotationMatrix(_m1);
            _quaternion.premultiply(_q1.invert());
        }
    }

    public Object3D add(params Object3D[] objects)
    {
        foreach (var obj in objects)
        {
            if (obj == this)
            {
                System.Console.Error.WriteLine("THREE.Object3D.add: object can't be added as a child of itself.");
                continue;
            }
            obj.removeFromParent();
            obj.parent = this;
            children.Add(obj);
            _structVersion++;
            obj.dispatchEvent(new Event("added"));
            dispatchEvent(new Event("childadded") { child = obj });
        }
        return this;
    }
    public Object3D remove(params Object3D[] objects)
    {
        foreach (var obj in objects)
        {
            int index = children.IndexOf(obj);
            if (index == -1)
                continue;
            obj.parent = null;
            children.RemoveAt(index);
            _structVersion++;
            obj.dispatchEvent(new Event("removed"));
            dispatchEvent(new Event("childremoved") { child = obj });
        }
        return this;
    }
    public Object3D removeFromParent()
    {
        parent?.remove(this);
        return this;
    }
    public Object3D clear() => remove(children.ToArray());
    public Object3D attach(Object3D obj)
    {
        updateWorldMatrix(true, false);
        _m1.copy(matrixWorld).invert();
        if (obj.parent != null)
        {
            obj.parent.updateWorldMatrix(true, false);
            _m1.multiply(obj.parent.matrixWorld);
        }
        obj.applyMatrix4(_m1);
        obj.removeFromParent();
        obj.parent = this;
        children.Add(obj);
        _structVersion++;
        obj.updateWorldMatrix(false, true);
        obj.dispatchEvent(new Event("added"));
        dispatchEvent(new Event("childadded") { child = obj });
        return this;
    }

    public Object3D? getObjectById(int id) => getObjectByProperty("id", id);
    public Object3D? getObjectByName(string name) => getObjectByProperty("name", name);
    public Object3D? getObjectByProperty(string name, object? value)
    {
        if (Equals(PropertyValue(name), value))
            return this;
        foreach (var c in children)
        {
            var o = c.getObjectByProperty(name, value);
            if (o != null)
                return o;
        }
        return null;
    }
    public List<Object3D> getObjectsByProperty(string name, object? value, List<Object3D>? result = null)
    {
        result ??= new();
        if (Equals(PropertyValue(name), value))
            result.Add(this);
        foreach (var c in children)
            c.getObjectsByProperty(name, value, result);
        return result;
    }
    private object? PropertyValue(string name) => name switch
    {
        "id" => id,
        "name" => this.name,
        "uuid" => uuid,
        "type" => type,
        _ => GetType().GetField(name)?.GetValue(this) ?? GetType().GetProperty(name)?.GetValue(this),
    };

    public Vector3 getWorldPosition(Vector3 target)
    {
        updateWorldMatrix(true, false);
        return target.setFromMatrixPosition(matrixWorld);
    }
    public Quaternion getWorldQuaternion(Quaternion target)
    {
        updateWorldMatrix(true, false);
        matrixWorld.decompose(_position0, target, _scale0);
        return target;
    }
    public Vector3 getWorldScale(Vector3 target)
    {
        updateWorldMatrix(true, false);
        matrixWorld.decompose(_position0, _quaternion0, target);
        return target;
    }
    public virtual Vector3 getWorldDirection(Vector3 target)
    {
        updateWorldMatrix(true, false);
        var e = matrixWorld.elements;
        return target.set(e[8], e[9], e[10]).normalize();
    }

    public virtual void raycast(Raycaster raycaster, List<Intersection> intersects)
    {
    }
    /// <summary>JS code replacing this object's <c>raycast</c> (<c>o.raycast = () => {}</c> makes it un-pickable): an own
    /// function shadowing the method; the <see cref="Raycaster"/> calls it instead (tsnet compiles the assignment to it).</summary>
    public Action<Raycaster, List<Intersection>>? raycastOverride;

    public void traverse(Action<Object3D> callback)
    {
        callback(this);
        // index loop: a callback may add children (three iterates the live array too)
        for (int i = 0; i < children.Count; i++)
            children[i].traverse(callback);
    }
    public void traverseVisible(Action<Object3D> callback)
    {
        if (!visible)
            return;
        callback(this);
        for (int i = 0; i < children.Count; i++)
            children[i].traverseVisible(callback);
    }
    public void traverseAncestors(Action<Object3D> callback)
    {
        if (parent == null)
            return;
        callback(parent);
        parent.traverseAncestors(callback);
    }

    public void updateMatrix()
    {
        matrix.compose(_position, _quaternion, _scale);
        if (pivot != null)
        {
            double px = pivot.x, py = pivot.y, pz = pivot.z;
            var te = matrix.elements;
            te[12] += px - te[0] * px - te[4] * py - te[8] * pz;
            te[13] += py - te[1] * px - te[5] * py - te[9] * pz;
            te[14] += pz - te[2] * px - te[6] * py - te[10] * pz;
        }
        matrixWorldNeedsUpdate = true;
    }
    public virtual void updateMatrixWorld(bool force = false)
    {
        if (matrixAutoUpdate)
            updateMatrix();
        if (matrixWorldNeedsUpdate || force)
        {
            if (matrixWorldAutoUpdate)
            {
                if (parent == null)
                    matrixWorld.copy(matrix);
                else
                    matrixWorld.multiplyMatrices(parent.matrixWorld, matrix);
            }
            matrixWorldNeedsUpdate = false;
            force = true;
        }
        for (int i = 0; i < children.Count; i++)
            children[i].updateMatrixWorld(force);
    }
    public virtual void updateWorldMatrix(bool updateParents, bool updateChildren, bool force = false)
    {
        if (updateParents && parent != null)
            parent.updateWorldMatrix(true, false);
        if (matrixAutoUpdate)
            updateMatrix();
        if (matrixWorldNeedsUpdate || force)
        {
            if (matrixWorldAutoUpdate)
            {
                if (parent == null)
                    matrixWorld.copy(matrix);
                else
                    matrixWorld.multiplyMatrices(parent.matrixWorld, matrix);
            }
            matrixWorldNeedsUpdate = false;
            force = true;
        }
        if (updateChildren)
        for (int i = 0; i < children.Count; i++)
            children[i].updateWorldMatrix(false, true, force);
    }

    public virtual Object3D clone(bool recursive = true) => new Object3D().copy(this, recursive);
    public virtual Object3D copy(Object3D source, bool recursive = true)
    {
        name = source.name;
        up.copy(source.up);
        _position.copy(source._position);
        _rotation.order = source._rotation.order;
        _quaternion.copy(source._quaternion);
        _scale.copy(source._scale);
        pivot = source.pivot?.clone();
        matrix.copy(source.matrix);
        matrixWorld.copy(source.matrixWorld);
        matrixAutoUpdate = source.matrixAutoUpdate;
        matrixWorldAutoUpdate = source.matrixWorldAutoUpdate;
        matrixWorldNeedsUpdate = source.matrixWorldNeedsUpdate;
        layers.mask = source.layers.mask;
        visible = source.visible;
        castShadow = source.castShadow;
        receiveShadow = source.receiveShadow;
        frustumCulled = source.frustumCulled;
        renderOrder = source.renderOrder;
        @static = source.@static;
        animations = new List<AnimationClip>(source.animations);
        userData = UserData.Clone((object?)source.userData);
        onBeforeRender = source.onBeforeRender;
        onAfterRender = source.onAfterRender;
        if (recursive)
        foreach (var c in source.children)
            add(c.clone());
        return this;
    }
    public virtual void dispose() => dispatchEvent(new Event("dispose"));
    public override string ToString() => $"{type}('{name}')";

    private static readonly Vector3 _v1 = new(), _target = new(), _position0 = new(), _scale0 = new();
    private static readonly Quaternion _q1 = new(), _quaternion0 = new();
    private static readonly Matrix4 _m1 = new();
    private static readonly Vector3 _xAxis = new(1, 0, 0), _yAxis = new(0, 1, 0), _zAxis = new(0, 0, 1);
}

/// <summary>three.js <c>Group</c>: an empty Object3D for organising the graph.</summary>
public class Group : Object3D
{
    public Group()
    {
        type = "Group";
    }
    public override bool isGroup => true;
    public override Object3D clone(bool recursive = true) => new Group().copy(this, recursive);
}
