using System.Collections;
using System.Globalization;
using System.Reflection;
using System.Text.RegularExpressions;

namespace BdvEngine.Three;

/// <summary>The parts of a track name (three's <c>PropertyBinding.parseTrackName</c> result). Absent parts are null.</summary>
public class ParsedPath
{
    public string? nodeName, objectName, objectIndex, propertyName, propertyIndex;
    public override string ToString() => $"{{nodeName:{nodeName}, objectName:{objectName}, objectIndex:{objectIndex}, propertyName:{propertyName}, propertyIndex:{propertyIndex}}}";
}

/// <summary>
/// three.js <c>PropertyBinding</c>: resolves a track name (<c>"nodeName.property"</c>, <c>".position"</c>,
/// <c>"bone.quaternion"</c>, <c>"mesh.material.opacity"</c>, <c>"mesh.morphTargetInfluences[smile]"</c>,
/// <c>".position[x]"</c>, <c>"mesh.bones[hand].position"</c>, a node uuid...) against a scene graph and reads / writes
/// the property from / to a flat buffer.
/// <para>three's dynamic <c>targetObject[propertyName]</c> becomes typed fast paths (Vector2/3/4, Quaternion, Euler,
/// Color, Matrix3/4 via from/toArray semantics; <c>visible</c>, <c>morphTargetInfluences</c>, common material
/// scalars) plus a reflection fallback for any other public double / bool / string / vector-like field or property.
/// Unresolvable bindings report once (three's warn / error) and become no-ops.</para>
/// </summary>
public class PropertyBinding
{
    // Characters [].:/ are reserved for track binding syntax.
    private const string _RESERVED_CHARS_RE = @"\[\]\.:\/";
    private static readonly Regex _reservedRe = new("[" + _RESERVED_CHARS_RE + "]", RegexOptions.ECMAScript);
    private const string _wordChar = "[^" + _RESERVED_CHARS_RE + "]";
    private const string _wordCharOrDot = @"[^\[\]:\/]";
    private const string _directoryRe = "((?:" + _wordChar + @"+[\/:])*)";
    private const string _nodeRe = "(" + _wordCharOrDot + "+)?";
    private const string _objectRe = @"(?:\.(" + _wordChar + @"+)(?:\[(.+)\])?)?";
    private const string _propertyRe = @"\.(" + _wordChar + @"+)(?:\[(.+)\])?";
    private static readonly Regex _trackRe = new("^" + _directoryRe + _nodeRe + _objectRe + _propertyRe + "$", RegexOptions.ECMAScript);
    private static readonly string[] _supportedObjectNames = { "material", "materials", "bones", "map" };

    public string path;
    public ParsedPath parsedPath;
    public Object3D? node;
    public Object3D rootNode;
    /// <summary>The object owning the bound property (after bind).</summary>
    public object? targetObject;
    /// <summary>The bound property's value object for array / from-toArray bindings (after bind).</summary>
    public object? resolvedProperty;
    /// <summary>The element index (int, or a component name like "x") of an array-element binding.</summary>
    public object? propertyIndex;
    public string? propertyName;

    /// <summary>Reads the property into <c>buffer[offset..]</c> (binds lazily on first use, like three).</summary>
    public Action<TypedArray, int> getValue;
    /// <summary>Writes the property from <c>buffer[offset..]</c> (binds lazily on first use, like three).</summary>
    public Action<TypedArray, int> setValue;

    public PropertyBinding(Object3D rootNode, string path, ParsedPath? parsedPath = null)
    {
        this.path = path;
        this.parsedPath = parsedPath ?? parseTrackName(path);
        node = findNode(rootNode, this.parsedPath.nodeName);
        this.rootNode = rootNode;
        // initial state of these is "unbound"
        getValue = _getValue_unbound;
        setValue = _setValue_unbound;
    }

    /// <summary>three's <c>PropertyBinding.create(root, path, parsedPath)</c>.</summary>
    public static PropertyBinding create(Object3D root, string path, ParsedPath? parsedPath = null) => new(root, path, parsedPath);

    /// <summary>Replaces spaces with underscores and removes the reserved characters <c>[].:/</c> from a node name.</summary>
    public static string sanitizeNodeName(string name) => _reservedRe.Replace(Regex.Replace(name, @"\s", "_"), "");

    /// <summary>Parses a track name into its parts; throws when it cannot be parsed.</summary>
    public static ParsedPath parseTrackName(string trackName)
    {
        var matches = _trackRe.Match(trackName);
        if (!matches.Success)
            throw new Exception("THREE.PropertyBinding: Cannot parse trackName: " + trackName);

        static string? G(Match m, int i) => m.Groups[i].Success ? m.Groups[i].Value : null;
        var results = new ParsedPath
        {
            // directoryName: G(matches, 1), // (tschw) currently unused
            nodeName = G(matches, 2),
            objectName = G(matches, 3),
            objectIndex = G(matches, 4),
            propertyName = G(matches, 5), // required
            propertyIndex = G(matches, 6),
        };

        int lastDot = results.nodeName != null ? results.nodeName.LastIndexOf('.') : -1;
        if (lastDot != -1)
        {
            string objectName = results.nodeName!.Substring(lastDot + 1);
            // Object names must be checked against an allowlist. Otherwise, there
            // is no way to parse 'foo.bar.baz': 'baz' must be a property, but
            // 'bar' could be the objectName, or part of a nodeName (which can
            // include '.' characters).
            if (Array.IndexOf(_supportedObjectNames, objectName) != -1)
            {
                results.nodeName = results.nodeName.Substring(0, lastDot);
                results.objectName = objectName;
            }
        }

        if (results.propertyName == null || results.propertyName.Length == 0)
            throw new Exception("THREE.PropertyBinding: can not parse propertyName from trackName: " + trackName);

        return results;
    }

    /// <summary>Finds <paramref name="nodeName"/> (a name or uuid) under <paramref name="root"/>: the root itself for
    /// null / "" / ".", then the root's skeleton bones, then a depth-first search of the descendants.</summary>
    public static Object3D? findNode(Object3D root, string? nodeName)
    {
        if (nodeName == null || nodeName == "" || nodeName == "." || nodeName == root.name || nodeName == root.uuid)
            return root;

        // search into skeleton bones.
        if (root is SkinnedMesh sm && sm.skeleton != null)
        {
            var bone = sm.skeleton.getBoneByName(nodeName);
            if (bone != null)
                return bone;
        }

        // search into node subtree.
        static Object3D? SearchNodeSubtree(List<Object3D> children, string nodeName)
        {
            for (int i = 0; i < children.Count; i++)
            {
                var childNode = children[i];
                if (childNode.name == nodeName || childNode.uuid == nodeName)
                    return childNode;
                var result = SearchNodeSubtree(childNode.children, nodeName);
                if (result != null)
                    return result;
            }
            return null;
        }

        return SearchNodeSubtree(root.children, nodeName);
    }

    private static void _getValue_unavailable(TypedArray buffer, int offset)
    {
    }
    private static void _setValue_unavailable(TypedArray buffer, int offset)
    {
    }

    private void _getValue_unbound(TypedArray targetArray, int offset)
    {
        bind();
        getValue(targetArray, offset);
    }

    private void _setValue_unbound(TypedArray sourceArray, int offset)
    {
        bind();
        setValue(sourceArray, offset);
    }

    private const int Versioning_None = 0, Versioning_NeedsUpdate = 1, Versioning_MatrixWorldNeedsUpdate = 2;

    /// <summary>Creates the getter / setter pair for the property.</summary>
    public void bind()
    {
        object? target = node;
        var pp = parsedPath;
        string? objectName = pp.objectName;
        string propertyName = pp.propertyName!;
        object? propIndex = pp.propertyIndex;

        if (target == null)
        {
            target = findNode(rootNode, pp.nodeName);
            node = (Object3D?)target;
        }

        // set fail state so we can just 'return' on error
        getValue = _getValue_unavailable;
        setValue = _setValue_unavailable;

        // ensure there is a value node
        if (target == null)
        {
            AnimArr.Warn("PropertyBinding: No target node found for track: " + path + ".");
            return;
        }

        if (objectName != null)
        {
            object? objectIndex = pp.objectIndex;

            // special cases were we need to reach deeper into the hierarchy to get the face materials....
            switch (objectName)
            {
                case "materials":
                    if (target is not Mesh mm)
                    {
                        AnimArr.Error("PropertyBinding: Can not bind to material as node does not have a material. (" + path + ")");
                        return;
                    }
                    if (mm.materials == null)
                    {
                        AnimArr.Error("PropertyBinding: Can not bind to material.materials as node.material does not have a materials array. (" + path + ")");
                        return;
                    }
                    target = mm.materials;
                    break;

                case "bones":
                    if (target is not SkinnedMesh sk || sk.skeleton == null)
                    {
                        AnimArr.Error("PropertyBinding: Can not bind to bones as node does not have a skeleton. (" + path + ")");
                        return;
                    }
                    var bones = sk.skeleton.bones;
                    target = bones;
                    // potential future optimization: skip this if propertyIndex is already an integer
                    // and convert the integer string to a true integer.
                    for (int i = 0; i < bones.Count; i++)
                    {
                        if (bones[i].name == (string?)pp.objectIndex)
                        {
                            objectIndex = i;
                            break;
                        }
                    }
                    break;

                case "map":
                    var mapMember = FindMember(target.GetType(), "map");
                    if (mapMember != null)
                    {
                        // 'map' in targetObject (e.g. SpotLight.map)
                        target = mapMember.Get(target);
                        break;
                    }
                    var nodeMaterial = GetMember(target, "material") as Material;
                    if (nodeMaterial == null)
                    {
                        AnimArr.Error("PropertyBinding: Can not bind to material as node does not have a material. (" + path + ")");
                        return;
                    }
                    if (nodeMaterial.map == null)
                    {
                        AnimArr.Error("PropertyBinding: Can not bind to material.map as node.material does not have a map. (" + path + ")");
                        return;
                    }
                    target = nodeMaterial.map;
                    break;

                default:
                    object? sub;
                    // three's mesh.material is the material array for multi-material meshes
                    if (objectName == "material" && objectIndex != null && target is Mesh mmi && mmi.materials != null)
                        sub = mmi.materials;
                    else
                        sub = GetMember(target, objectName);
                    if (sub == null)
                    {
                        AnimArr.Error("PropertyBinding: Can not bind to objectName of node undefined. (" + path + ")");
                        return;
                    }
                    target = sub;
                    break;
            }

            if (objectIndex != null)
            {
                var sub = target != null ? GetIndexed(target, objectIndex) : null;
                if (sub == null)
                {
                    AnimArr.Error("PropertyBinding: Trying to bind to objectIndex of objectName, but is undefined. (" + path + ")");
                    return;
                }
                target = sub;
            }
        }

        if (target == null)
        {
            AnimArr.Error("PropertyBinding: Trying to update property for track: " + pp.nodeName + "." + propertyName + " but it wasn't found.");
            return;
        }

        // resolve property
        var member = FindMember(target.GetType(), propertyName);
        object? nodeProperty = member != null ? member.Get(target) : null;

        if (member == null || (nodeProperty == null && !member.IsScalar))
        {
            AnimArr.Error("PropertyBinding: Trying to update property for track: " + pp.nodeName + "." + propertyName + " but it wasn't found.");
            return;
        }

        // determine versioning scheme
        int versioning = Versioning_None;
        targetObject = target;
        if (target is Material)
            versioning = Versioning_NeedsUpdate;
        else if (target is Object3D)
            versioning = Versioning_MatrixWorldNeedsUpdate;

        Action<TypedArray, int>? getter = null, setter = null;

        if (propIndex != null)
        {
            // determine how the property gets bound: access a sub element of the property array (only primitives are
            // supported right now)
            if (propertyName == "morphTargetInfluences")
            {
                // potential optimization, skip this if propertyIndex is already an integer, and convert the integer
                // string to a true integer.
                if (target is not Mesh mesh)
                {
                    AnimArr.Error("PropertyBinding: Can not bind to morphTargetInfluences because node does not have a geometry. (" + path + ")");
                    return;
                }
                if (mesh.morphTargetDictionary != null && mesh.morphTargetDictionary.TryGetValue((string)propIndex, out int mi))
                    propIndex = mi;
            }

            resolvedProperty = nodeProperty;
            propertyIndex = propIndex;
            if (!MakeArrayElementAccessors(nodeProperty!, propIndex, out getter, out setter))
            {
                AnimArr.Error("PropertyBinding: Trying to bind to element [" + propIndex + "] of property " + propertyName + ", but it is not supported. (" + path + ")");
                return;
            }
        }
        else if (MakeFromToArrayAccessors(nodeProperty, out getter, out setter))
        {
            // must use copy for Object3D.Euler/Quaternion
            resolvedProperty = nodeProperty;
        }
        else if (MakeEntireArrayAccessors(nodeProperty, out getter, out setter))
        {
            resolvedProperty = nodeProperty;
        }
        else if (member.IsScalar)
        {
            this.propertyName = propertyName;
            MakeDirectAccessors(target, member, out getter, out setter);
        }
        else
        {
            AnimArr.Error("PropertyBinding: Can not bind to property " + propertyName + " of type " + nodeProperty!.GetType().Name + ". (" + path + ")");
            return;
        }

        // select getter / setter
        getValue = getter!;
        var set = setter!;
        if (versioning == Versioning_NeedsUpdate)
        {
            var mat = (Material)target;
            setValue = (b, o) => { set(b, o); mat.needsUpdate = true; };
        }
        else if (versioning == Versioning_MatrixWorldNeedsUpdate)
        {
            var obj = (Object3D)target;
            setValue = (b, o) => { set(b, o); obj.matrixWorldNeedsUpdate = true; };
        }
        else
            setValue = set;
    }

    /// <summary>Unbinds the property (rebinds lazily on next use).</summary>
    public void unbind()
    {
        node = null;
        // back to the prototype version of getValue / setValue
        // note: avoiding to mutate the shape of 'this' via 'delete'
        getValue = _getValue_unbound;
        setValue = _setValue_unbound;
    }

    // ── accessors ───────────────────────────────────────────────────────────────────────────────────

    // HasFromToArray: Vector2/3/4, Quaternion, Color, Euler, Matrix3/4 (toArray(buffer, offset) / fromArray(buffer, offset)).
    private static bool MakeFromToArrayAccessors(object? p, out Action<TypedArray, int>? get, out Action<TypedArray, int>? set)
    {
        switch (p)
        {
            case Vector3 v:
                get = (b, o) => { b[o] = v.x; b[o + 1] = v.y; b[o + 2] = v.z; };
                set = (b, o) => { v.x = b[o]; v.y = b[o + 1]; v.z = b[o + 2]; };
                return true;
            case Quaternion q:
                get = (b, o) => { b[o] = q.x; b[o + 1] = q.y; b[o + 2] = q.z; b[o + 3] = q.w; };
                set = (b, o) => q.fromArray(b, o);
                return true;
            case Vector2 v2:
                get = (b, o) => { b[o] = v2.x; b[o + 1] = v2.y; };
                set = (b, o) => { v2.x = b[o]; v2.y = b[o + 1]; };
                return true;
            case Vector4 v4:
                get = (b, o) => { b[o] = v4.x; b[o + 1] = v4.y; b[o + 2] = v4.z; b[o + 3] = v4.w; };
                set = (b, o) => { v4.x = b[o]; v4.y = b[o + 1]; v4.z = b[o + 2]; v4.w = b[o + 3]; };
                return true;
            case Color c:
                get = (b, o) => { b[o] = c.r; b[o + 1] = c.g; b[o + 2] = c.b; };
                set = (b, o) => { c.r = b[o]; c.g = b[o + 1]; c.b = b[o + 2]; };
                return true;
            case Euler e:
                // three's Euler.fromArray ignores the offset (and toArray appends the order); here x, y, z live at the
                // offset like every other from/toArray binding, so rotation tracks blend correctly.
                get = (b, o) => { b[o] = e.x; b[o + 1] = e.y; b[o + 2] = e.z; };
                set = (b, o) => e.set(b[o], b[o + 1], b[o + 2]);
                return true;
            case Matrix4 m4:
                get = (b, o) => { var el = m4.elements; for (int i = 0; i < 16; i++) b[o + i] = el[i]; };
                set = (b, o) => { var el = m4.elements; for (int i = 0; i < 16; i++) el[i] = b[o + i]; };
                return true;
            case Matrix3 m3:
                get = (b, o) => { var el = m3.elements; for (int i = 0; i < 9; i++) b[o + i] = el[i]; };
                set = (b, o) => { var el = m3.elements; for (int i = 0; i < 9; i++) el[i] = b[o + i]; };
                return true;
        }
        get = set = null;
        return false;
    }

    // EntireArray: the whole numeric array (e.g. '.morphTargetInfluences').
    private static bool MakeEntireArrayAccessors(object? p, out Action<TypedArray, int>? get, out Action<TypedArray, int>? set)
    {
        switch (p)
        {
            case IList<double> list:
                get = (b, o) => { for (int i = 0, n = list.Count; i != n; ++i) b[o++] = list[i]; };
                set = (b, o) => { for (int i = 0, n = list.Count; i != n; ++i) list[i] = b[o++]; };
                return true;
            case TypedArray ta:
                get = (b, o) => { for (int i = 0, n = ta.length; i != n; ++i) AnimArr.Copy(b, o++, ta, i); };
                set = (b, o) => { for (int i = 0, n = ta.length; i != n; ++i) AnimArr.Copy(ta, i, b, o++); };
                return true;
            case IList<float> fl:
                get = (b, o) => { for (int i = 0, n = fl.Count; i != n; ++i) b[o++] = fl[i]; };
                set = (b, o) => { for (int i = 0, n = fl.Count; i != n; ++i) fl[i] = (float)b[o++]; };
                return true;
        }
        get = set = null;
        return false;
    }

    // ArrayElement: resolvedProperty[propertyIndex] — a list element, or a named component of a vector-like value.
    private static bool MakeArrayElementAccessors(object p, object index, out Action<TypedArray, int>? get, out Action<TypedArray, int>? set)
    {
        int? idx = index is int ii ? ii : int.TryParse(index as string, NumberStyles.Integer, CultureInfo.InvariantCulture, out var pi) && pi >= 0 ? pi : null;
        switch (p)
        {
            case IList<double> list:
                if (idx is not int k)
                {
                    // JS reads undefined and writes an ignored expando property
                    get = (b, o) => b[o] = double.NaN;
                    set = (b, o) => { };
                    return true;
                }
                get = (b, o) => b[o] = k < list.Count ? list[k] : double.NaN;
                set = (b, o) => { if (k < list.Count) list[k] = b[o]; };
                return true;
            case TypedArray ta:
                if (idx is not int kt)
                {
                    get = (b, o) => b[o] = double.NaN;
                    set = (b, o) => { };
                    return true;
                }
                get = (b, o) => { if (kt < ta.length) AnimArr.Copy(b, o, ta, kt); else b[o] = double.NaN; };
                set = (b, o) => { if (kt < ta.length) AnimArr.Copy(ta, kt, b, o); };
                return true;
        }

        string? comp = index as string;
        switch (p)
        {
            case Vector3 v when comp is "x" or "y" or "z":
                if (comp == "x")
                {
                    get = (b, o) => b[o] = v.x;
                    set = (b, o) => v.x = b[o];
                }
                else if (comp == "y")
                {
                    get = (b, o) => b[o] = v.y;
                    set = (b, o) => v.y = b[o];
                }
                else
                {
                    get = (b, o) => b[o] = v.z;
                    set = (b, o) => v.z = b[o];
                }
                return true;
            case Quaternion q when comp is "x" or "y" or "z" or "w":
                if (comp == "x")
                {
                    get = (b, o) => b[o] = q.x;
                    set = (b, o) => q.x = b[o];
                }
                else if (comp == "y")
                {
                    get = (b, o) => b[o] = q.y;
                    set = (b, o) => q.y = b[o];
                }
                else if (comp == "z")
                {
                    get = (b, o) => b[o] = q.z;
                    set = (b, o) => q.z = b[o];
                }
                else
                {
                    get = (b, o) => b[o] = q.w;
                    set = (b, o) => q.w = b[o];
                }
                return true;
            case Euler e when comp is "x" or "y" or "z":
                if (comp == "x")
                {
                    get = (b, o) => b[o] = e.x;
                    set = (b, o) => e.x = b[o];
                }
                else if (comp == "y")
                {
                    get = (b, o) => b[o] = e.y;
                    set = (b, o) => e.y = b[o];
                }
                else
                {
                    get = (b, o) => b[o] = e.z;
                    set = (b, o) => e.z = b[o];
                }
                return true;
            case Color c when comp is "r" or "g" or "b":
                if (comp == "r")
                {
                    get = (b, o) => b[o] = c.r;
                    set = (b, o) => c.r = b[o];
                }
                else if (comp == "g")
                {
                    get = (b, o) => b[o] = c.g;
                    set = (b, o) => c.g = b[o];
                }
                else
                {
                    get = (b, o) => b[o] = c.b;
                    set = (b, o) => c.b = b[o];
                }
                return true;
        }

        // generic: a list element / a named scalar member of the property value
        if (p is IList anyList && idx is int ki && p is not string)
        {
            if (ki >= anyList.Count)
            {
                get = (b, o) => b[o] = double.NaN;
                set = (b, o) => { };
                return true;
            }
            var el = anyList[ki];
            if (el is double or float or int or bool or string || el == null)
            {
                get = (b, o) => AnimArr.Set(b, o, anyList[ki] is float or int ? JsArray.JsNumber(anyList[ki]) : anyList[ki]);
                set = (b, o) => anyList[ki] = ConvertTo(AnimArr.Get(b, o), anyList[ki]?.GetType() ?? typeof(object));
                return true;
            }
        }
        if (comp != null)
        {
            var m = FindMember(p.GetType(), comp);
            if (m != null && m.IsScalar)
            {
                MakeDirectAccessors(p, m, out get, out set);
                return true;
            }
        }
        get = set = null;
        return false;
    }

    // Direct: targetObject[propertyName] = buffer[offset] (numbers, bools, strings).
    private static void MakeDirectAccessors(object target, Member member, out Action<TypedArray, int>? get, out Action<TypedArray, int>? set)
    {
        // typed fast paths for the hot common cases
        switch (target, member.Name)
        {
            case (Object3D o3, "visible"):
                get = (b, o) => AnimArr.SetBool(b, o, o3.visible);
                set = (b, o) => o3.visible = AnimArr.GetBool(b, o);
                return;
            case (Material m, "opacity") when member.DeclaringType == typeof(Material):
                get = (b, o) => b[o] = m.opacity;
                set = (b, o) => m.opacity = b[o];
                return;
            case (Material m, "roughness") when member.DeclaringType == typeof(Material):
                get = (b, o) => b[o] = m.roughness;
                set = (b, o) => m.roughness = b[o];
                return;
            case (Material m, "metalness") when member.DeclaringType == typeof(Material):
                get = (b, o) => b[o] = m.metalness;
                set = (b, o) => m.metalness = b[o];
                return;
            case (Material m, "emissiveIntensity") when member.DeclaringType == typeof(Material):
                get = (b, o) => b[o] = m.emissiveIntensity;
                set = (b, o) => m.emissiveIntensity = b[o];
                return;
            case (Material m, "visible") when member.DeclaringType == typeof(Material):
                get = (b, o) => AnimArr.SetBool(b, o, m.visible);
                set = (b, o) => m.visible = AnimArr.GetBool(b, o);
                return;
        }

        // reflection fallback
        var t = member.ValueType;
        if (t == typeof(bool))
        {
            get = (b, o) => AnimArr.SetBool(b, o, (bool)member.Get(target)!);
            set = (b, o) => member.Set(target, AnimArr.GetBool(b, o));
        }
        else if (t == typeof(string))
        {
            get = (b, o) => AnimArr.Set(b, o, member.Get(target));
            set = (b, o) => member.Set(target, AnimArr.GetString(b, o));
        }
        else if (t == typeof(object))
        {
            get = (b, o) => AnimArr.Set(b, o, member.Get(target));
            set = (b, o) => member.Set(target, AnimArr.Get(b, o));
        }
        else
        {
            get = (b, o) => b[o] = JsArray.JsNumber(member.Get(target));
            set = (b, o) => member.Set(target, ConvertTo(AnimArr.Get(b, o), t));
        }
    }

    private static object? ConvertTo(object? v, Type t)
    {
        t = Nullable.GetUnderlyingType(t) ?? t;
        if (t == typeof(object))
            return v;
        if (t == typeof(bool))
            return JsArray.JsTruthy(v);
        if (t == typeof(string))
            return v switch
            {
                null => null,
                string s => s,
                double d => JsMath.NumberToString(d),
                bool x => x ? "true" : "false",
                _ => v.ToString()
            };
        double d2 = JsArray.JsNumber(v);
        if (t == typeof(double))
            return d2;
        if (t == typeof(float))
            return (float)d2;
        if (double.IsNaN(d2) || double.IsInfinity(d2))
            d2 = 0;
        if (t == typeof(int))
            return unchecked((int)(long)d2);
        if (t == typeof(long))
            return (long)d2;
        if (t == typeof(uint))
            return unchecked((uint)(long)d2);
        if (t == typeof(short))
            return unchecked((short)(long)d2);
        if (t == typeof(byte))
            return unchecked((byte)(long)d2);
        if (t.IsEnum)
            return Enum.ToObject(t, (long)d2);
        return Convert.ChangeType(d2, t, CultureInfo.InvariantCulture);
    }

    // ── reflection member lookup (three's obj[name]) ───────────────────────────────────────────────

    private sealed class Member
    {
        public string Name = "";
        public Type ValueType = typeof(object);
        public Type? DeclaringType;
        public FieldInfo? Field;
        public PropertyInfo? Property;
        public bool IsScalar => ValueType.IsPrimitive || ValueType == typeof(string) || ValueType == typeof(object) || ValueType.IsEnum
            || (Nullable.GetUnderlyingType(ValueType)?.IsPrimitive ?? false);
        public object? Get(object target) => Field != null ? Field.GetValue(target) : Property!.CanRead ? Property.GetValue(target) : null;
        public void Set(object target, object? value)
        {
            if (Field != null)
            {
                if (!Field.IsInitOnly)
                    Field.SetValue(target, value);
            }
            else if (Property!.CanWrite)
                Property.SetValue(target, value);
        }
    }

    private static readonly Dictionary<(Type, string), Member?> _members = new();

    private static Member? FindMember(Type type, string name)
    {
        lock (_members)
        {
            if (_members.TryGetValue((type, name), out var cached))
                return cached;
            Member? found = null;
            // most derived declaration first (a 'new' property hides a base field, e.g. MeshPhysicalMaterial.reflectivity)
            for (var t = type; t != null && found == null; t = t.BaseType)
            {
                const BindingFlags flags = BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly;
                var prop = t.GetProperty(name, flags);
                if (prop != null && prop.GetIndexParameters().Length == 0)
                {
                    found = new Member { Name = name, ValueType = prop.PropertyType, DeclaringType = t, Property = prop };
                    break;
                }
                var field = t.GetField(name, flags);
                if (field != null)
                    found = new Member { Name = name, ValueType = field.FieldType, DeclaringType = t, Field = field };
            }
            _members[(type, name)] = found;
            return found;
        }
    }

    private static object? GetMember(object target, string name) => FindMember(target.GetType(), name)?.Get(target);

    private static object? GetIndexed(object target, object index)
    {
        int? idx = index is int i ? i : int.TryParse(index as string, NumberStyles.Integer, CultureInfo.InvariantCulture, out var pi) ? pi : null;
        if (target is IList list)
        {
            if (idx is int k && k >= 0 && k < list.Count)
                return list[k];
            return null;
        }
        return index is string s ? GetMember(target, s) : null;
    }

    public override string ToString() => $"PropertyBinding('{path}')";
}
