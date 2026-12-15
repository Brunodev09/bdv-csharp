using System.Numerics;
using System.Text;
using System.Text.Json.Nodes;
using ImGuiNET;
using T3 = BdvEngine.Three;

namespace BdvEngine.Editor;

/// <summary>
/// The Inspector for three.js objects of a web page (the three bridge): an <c>Object3D</c> (transform, flags, layers, userData),
/// its geometry and materials (colours, maps with thumbnails, ShaderMaterial uniforms), lights, cameras, an InstancedMesh's picked
/// instance — and a material, texture or geometry inspected on its own. Every edit is live and undoable; Reset puts back the
/// page's values; Copy as code gives the TypeScript for the change (nothing is written to the game's files).
/// </summary>
internal sealed class ThreeInspector
{
    private readonly EditorShell S;
    private readonly ThreeBridge B;
    public readonly ThreeEdits Edits;

    public ThreeInspector(EditorShell s, ThreeBridge b)
    {
        S = s;
        B = b;
        Edits = new ThreeEdits(b);
    }

    public static bool Handles(object? o) => o is T3.Object3D or T3.Material or T3.Texture or T3.BufferGeometry;

    public void Draw(object o)
    {
        try
        {
            switch (o)
            {
                case T3.Object3D x:
                    DrawObject(x);
                    break;
                case T3.Material m:
                    DrawMaterialAlone(m);
                    break;
                case T3.Texture t:
                    DrawTexture(t);
                    break;
                case T3.BufferGeometry g:
                    DrawGeometry(g, true);
                    break;
            }
        }
        catch (Exception e) { EditorTheme.Colored(EditorTheme.Err, $"{e.GetType().Name}: {e.Message}"); }
    }

    // ═════════════════════════════════════════════════════════════════════
    //  value widgets bound to (root, path): live while dragging, one undo step per drag
    // ═════════════════════════════════════════════════════════════════════

    private object? _before;
    private string? _beforeKey;

    private void Track(object root, string path, object? pre)
    {
        if (ImGui.IsItemActivated())
        {
            _before = pre;
            _beforeKey = path;
        }
        if (ImGui.IsItemDeactivatedAfterEdit() && _beforeKey == path)
        {
            Edits.Record(S, root, path, _before);
            _beforeKey = null;
        }
        if (Edits.Originals(root).ContainsKey(path))
        {
            ImGui.SameLine();
            EditorTheme.Colored(EditorTheme.Warn, "●");
            EditorTheme.Tooltip(OrigTip(root, path));
        }
    }

    private string OrigTip(object root, string path)
        => Edits.Originals(root).TryGetValue(path, out var o) ? $"Edited here (the game set {ThreeEdits.ToJson(o)?.ToJsonString() ?? "null"}). Reset puts it back." : "";

    private static void Label(string text)
    {
        ImGui.AlignTextToFramePadding();
        EditorTheme.Dim(text);
        ImGui.SameLine(ImGui.GetFontSize() * 7.5f);
        ImGui.SetNextItemWidth(-28);
    }

    private object? Get(object root, string path)
    {
        try
        {
            return ThreeEdits.Get(root, path);
        }
        catch { return null; }
    }

    private void Num(string label, object root, string path, float speed = 0.01f, float min = float.MinValue, float max = float.MaxValue, string fmt = "%.3f")
    {
        if (Get(root, path) is not double v)
            return;
        Label(label);
        float f = (float)v;
        if (ImGui.DragFloat($"##{path}", ref f, speed, min, max, fmt))
            Edits.Apply(root, path, (double)f);
        Track(root, path, v);
    }

    private void IntField(string label, object root, string path, int min = int.MinValue, int max = int.MaxValue)
    {
        if (Get(root, path) is not double v)
            return;
        Label(label);
        int i = (int)v;
        if (ImGui.DragInt($"##{path}", ref i, 0.1f, min, max))
            Edits.Apply(root, path, (double)Math.Clamp(i, min, max));
        Track(root, path, v);
    }

    private void Check(string label, object root, string path, string? tip = null)
    {
        if (Get(root, path) is not bool v)
            return;
        Label(label);
        bool b = v;
        if (ImGui.Checkbox($"##{path}", ref b))
            Edits.Set(S, root, path, b);
        if (tip != null)
            EditorTheme.Tooltip(tip);
        if (Edits.Originals(root).ContainsKey(path))
        {
            ImGui.SameLine();
            EditorTheme.Colored(EditorTheme.Warn, "●");
            EditorTheme.Tooltip(OrigTip(root, path));
        }
    }

    private void Vec(string label, object root, string path, float speed = 0.01f, string fmt = "%.3f")
    {
        if (Get(root, path) is not double[] a)
            return;
        Label(label);
        bool changed = false;
        var id = $"##{path}";
        switch (a.Length)
        {
            case 2:
                {
                    var v = new Vector2((float)a[0], (float)a[1]);
                    changed = ImGui.DragFloat2(id, ref v, speed, 0, 0, fmt);
                    if (changed)
                        Edits.Apply(root, path, new double[] { v.X, v.Y });
                    break;
                }
            case 3:
                {
                    var v = new Vector3((float)a[0], (float)a[1], (float)a[2]);
                    changed = ImGui.DragFloat3(id, ref v, speed, 0, 0, fmt);
                    if (changed)
                        Edits.Apply(root, path, new double[] { v.X, v.Y, v.Z });
                    break;
                }
            case 4:
                {
                    var v = new Vector4((float)a[0], (float)a[1], (float)a[2], (float)a[3]);
                    changed = ImGui.DragFloat4(id, ref v, speed, 0, 0, fmt);
                    if (changed)
                        Edits.Apply(root, path, new double[] { v.X, v.Y, v.Z, v.W });
                    break;
                }
            default:
                EditorTheme.Dim(string.Join(", ", a.Select(x => x.ToString("0.###"))));
                return;
        }
        Track(root, path, a);
    }

    private void ColorField(string label, object root, string path)
    {
        if (Get(root, path) is not ThreeColor c)
            return;
        Label(label);
        // edited as display (sRGB) values, stored in three's working (linear) space
        var col = new T3.Color();
        c.ApplyTo(col);
        var srgb = new T3.Color();
        col.getRGB(srgb, T3.THREE.SRGBColorSpace);
        var v = new Vector3((float)srgb.r, (float)srgb.g, (float)srgb.b);
        if (ImGui.ColorEdit3($"##{path}", ref v, ImGuiColorEditFlags.Float | ImGuiColorEditFlags.DisplayHex))
        {
            var lin = new T3.Color();
            lin.setRGB(v.X, v.Y, v.Z, T3.THREE.SRGBColorSpace);
            Edits.Apply(root, path, ThreeColor.Of(lin));
        }
        Track(root, path, c);
    }

    private void Combo(string label, object root, string path, (string Name, int Value)[] options)
    {
        if (Get(root, path) is not double v)
            return;
        Label(label);
        int cur = (int)v;
        var curName = options.FirstOrDefault(o => o.Value == cur).Name ?? cur.ToString();
        if (ImGui.BeginCombo($"##{path}", curName))
        {
            foreach (var (n, val) in options)
            if (ImGui.Selectable(n, val == cur))
                Edits.Set(S, root, path, (double)val);
            ImGui.EndCombo();
        }
        if (Edits.Originals(root).ContainsKey(path))
        {
            ImGui.SameLine();
            EditorTheme.Colored(EditorTheme.Warn, "●");
            EditorTheme.Tooltip(OrigTip(root, path));
        }
    }

    private static void ReadOnly(string label, string value)
    {
        ImGui.AlignTextToFramePadding();
        EditorTheme.Dim(label);
        ImGui.SameLine(ImGui.GetFontSize() * 7.5f);
        ImGui.TextUnformatted(value);
    }

    private static readonly (string, int)[] Sides = { ("Front", T3.THREE.FrontSide), ("Back", T3.THREE.BackSide), ("Double", T3.THREE.DoubleSide) };
    private static readonly (string, int)[] Blendings =
        { ("None", T3.THREE.NoBlending), ("Normal", T3.THREE.NormalBlending), ("Additive", T3.THREE.AdditiveBlending), ("Subtractive", T3.THREE.SubtractiveBlending), ("Multiply", T3.THREE.MultiplyBlending), ("Custom", T3.THREE.CustomBlending) };

    // ═════════════════════════════════════════════════════════════════════
    //  Object3D
    // ═════════════════════════════════════════════════════════════════════

    private void DrawObject(T3.Object3D o)
    {
        ImGui.PushID(o.id);
        // ── header ──
        ImGui.PushFont(EditorTheme.Or(EditorTheme.HeadFont));
        EditorTheme.Colored(EditorTheme.Accent, IconOf(o));
        ImGui.PopFont();
        ImGui.SameLine();
        string name = o.name ?? "";
        ImGui.SetNextItemWidth(-60);
        if (ImGui.InputTextWithHint("##name", $"({o.type})", ref name, 256, ImGuiInputTextFlags.EnterReturnsTrue))
            Edits.Set(S, o, "name", name);
        EditorTheme.Tooltip("name (Enter to apply; undoable — it is also what scene.getObjectByName finds)");
        ImGui.SameLine();
        bool vis = o.visible;
        if (ImGui.Checkbox("##vis", ref vis))
            Edits.Set(S, o, "visible", vis);
        EditorTheme.Tooltip("visible");
        var path = B.PathOf(o);
        ImGui.PushStyleColor(ImGuiCol.Text, EditorTheme.TextDim);
        ImGui.PushTextWrapPos(0);
        ImGui.TextUnformatted(path);
        ImGui.PopTextWrapPos();
        ImGui.PopStyleColor();
        if (ImGui.IsItemClicked())
        {
            ImGui.SetClipboardText(path);
            S.Notify("Path copied");
        }
        EditorTheme.Tooltip("Path in the page's scene (click to copy). /editor/three/select?path=…");
        var meta = new StringBuilder($"{o.type} · id {o.id}");
        if (o.children.Count > 0)
            meta.Append($" · {o.children.Count} children");
        if (o is T3.InstancedMesh im0)
            meta.Append($" · {im0.count} instances" + (B.Instance >= 0 ? $" · instance {B.Instance}" : ""));
        EditorTheme.Dim(meta.ToString());
        if (o.parent is { } parent)
        {
            ImGui.SameLine();
            if (EditorTheme.LinkText($"{Icons.Back} {ThreeEdits.Describe(parent)}", "Select the parent (Esc)"))
                B.Select(parent);
        }
        if (!ThreeBridge.IsShown(o))
        {
            var hider = o;
            for (var a = o; a != null; a = a.parent)
            if (!a.visible)
            {
                hider = a;
                break;
            }
            EditorTheme.Colored(EditorTheme.Warn, ReferenceEquals(hider, o) ? $"{Icons.EyeOff} hidden (visible = false)" : $"{Icons.EyeOff} hidden by {ThreeEdits.Describe(hider)}");
        }
        if (B.SceneOf(o) == null)
            EditorTheme.Colored(EditorTheme.Warn, $"{Icons.Warning} not in a scene the page renders right now");
        CreatedAt(o);
        EditButtons(o);
        ImGui.Spacing();

        // ── Object3D ──
        if (ImGui.CollapsingHeader("Object3D", ImGuiTreeNodeFlags.DefaultOpen))
        {
            if (o is T3.InstancedMesh im && B.Instance >= 0)
                EditorTheme.Dim($"(the whole mesh — instance {B.Instance} is below)");
            Vec("position", o, "position", 0.01f);
            Vec("rotation °", o, "rotation", 0.5f, "%.2f");
            EditorTheme.Tooltip($"Euler angles in degrees, order {o.rotation.order} (three keeps radians: Copy as code converts)");
            Vec("scale", o, "scale", 0.01f);
            Check("castShadow", o, "castShadow");
            ImGui.SameLine(ImGui.GetFontSize() * 11);
            bool rs = o.receiveShadow;
            if (ImGui.Checkbox("receiveShadow", ref rs))
                Edits.Set(S, o, "receiveShadow", rs);
            Check("frustumCulled", o, "frustumCulled");
            IntField("renderOrder", o, "renderOrder");
            LayersField(o);
            ReadOnly("matrixAuto", $"{(o.matrixAutoUpdate ? "on" : "off (the page sets matrix itself)")}");
            if (o.userData is IDictionary<string, object?> ud && ud.Count > 0 && ImGui.TreeNode($"userData ({ud.Count})"))
            {
                var json = UserDataJson(o.userData);
                ImGui.PushTextWrapPos(0);
                ImGui.TextUnformatted(json);
                ImGui.PopTextWrapPos();
                if (ImGui.SmallButton("Copy##ud"))
                    ImGui.SetClipboardText(json);
                ImGui.TreePop();
            }
        }
        switch (o)
        {
            case T3.InstancedMesh im:
                DrawInstances(im);
                DrawMeshParts(o, im.geometry);
                break;
            case T3.SkinnedMesh sk:
                DrawSkinned(sk);
                DrawMeshParts(o, sk.geometry);
                break;
            case T3.Mesh me:
                DrawMeshParts(o, me.geometry);
                break;
            case T3.Points pt:
                DrawMeshParts(o, pt.geometry);
                break;
            case T3.Line ln:
                DrawMeshParts(o, ln.geometry);
                break;
            case T3.Sprite sp:
                DrawMeshParts(o, null);
                break;
            case T3.Light l:
                DrawLight(l);
                break;
            case T3.Camera c:
                DrawCamera(c);
                break;
        }
        if (o.children.Count > 0 && ImGui.CollapsingHeader($"Children ({o.children.Count})"))
        {
            int k = 0;
            foreach (var ch in o.children)
            {
                if (k++ >= 200)
                {
                    EditorTheme.Dim($"… {o.children.Count - 200} more (Scene panel)");
                    break;
                }
                if (EditorTheme.LinkText($"{IconOf(ch)} {ThreeEdits.Describe(ch)}##c{ch.id}", "Select"))
                    B.Select(ch);
            }
        }
        ImGui.PopID();
    }

    internal static string IconOf(T3.Object3D o) => o switch
    {
        T3.Scene => Icons.World,
        T3.Light => Icons.Light,
        T3.Camera => Icons.Camera,
        T3.Mesh => Icons.Mesh,
        T3.Sprite => Icons.Box,
        T3.Points or T3.Line => Icons.Mesh,
        _ => Icons.Node,
    };

    private void LayersField(T3.Object3D o)
    {
        Label("layers");
        int mask = unchecked((int)o.layers.mask);
        var pre = (double)o.layers.mask;
        if (ImGui.InputInt("##layers", ref mask, 0, 0))
            Edits.Apply(o, "layers", (double)unchecked((uint)mask));
        Track(o, "layers", pre);
        var on = Enumerable.Range(0, 32).Where(i => (o.layers.mask & (1u << i)) != 0).ToList();
        EditorTheme.Tooltip($"The layer mask (three: object.layers.mask). Enabled: {(on.Count == 0 ? "none" : string.Join(", ", on))}. A camera sees the objects sharing one of its layers; the bridge picks through the camera's layers too.");
    }

    private void CreatedAt(object o)
    {
        var site = CreationSites.OfObject(o);
        if (site?.Top is not { } top)
        {
            EditorTheme.Hint(!CreationSites.Enabled ? "Creation site not recorded (open the game in the editor: tools/bdv editor <project>)."
                : CreationSites.Skipped > 0 ? "Creation site not recorded (created during a spawn burst: sampled)." : "Created by engine code (a loader, a clone of something built elsewhere).");
            return;
        }
        EditorTheme.Dim("Created at");
        ImGui.SameLine();
        if (EditorTheme.LinkText(top.Where(S.ProjectRoot), "Show this line in the Source panel (the game's TypeScript)"))
        {
            if (top.File != null)
            {
                S.Source.Show(top.File, top.Line);
                S.Source.Focus();
            }
        }
        ImGui.SameLine();
        if (ImGui.SmallButton($"open {Icons.Link}##siteopen") && top.File != null)
            S.OpenInEditor(top.File, top.Line, top.Column);
        EditorTheme.Tooltip($"Open in your code editor: {S.Settings.OpenCommand}");
        ImGui.Indent(10);
        for (int k = 0; k < site.Frames.Length; k++)
        {
            var f = site.Frames[k];
            ImGui.PushStyleColor(ImGuiCol.Text, k == 0 ? EditorTheme.Text : EditorTheme.TextDim);
            ImGui.TextUnformatted((k == 0 ? "in " : "← ") + f.Method);
            ImGui.PopStyleColor();
            if (f.File != null)
            {
                if (ImGui.IsItemHovered())
                {
                    EditorTheme.TipNow($"{f.Where(S.ProjectRoot)} — click to show, double-click to open");
                    ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
                }
                if (ImGui.IsItemClicked())
                    S.Source.Show(f.File, f.Line);
                if (ImGui.IsItemHovered() && ImGui.IsMouseDoubleClicked(ImGuiMouseButton.Left))
                    S.OpenInEditor(f.File, f.Line, f.Column);
            }
            if (k >= 4 && site.Frames.Length > 6)
            {
                EditorTheme.Dim($"  … {site.Frames.Length - k - 1} more");
                break;
            }
        }
        ImGui.Unindent(10);
        if (o is T3.Object3D && ImGui.SmallButton($"{Icons.Search} Find all built here"))
        {
            B._panel.FilterBySite(top);
            S.Tree.Focus();
        }
        if (site.Count > 1)
        {
            ImGui.SameLine();
            EditorTheme.Dim($"{site.Count:N0} objects were created at this call stack");
        }
    }

    private void EditButtons(T3.Object3D o)
    {
        int edits = Edits.Originals(o).Count + ThreeBridge.MaterialsOf(o).Sum(m => Edits.Originals(m).Count);
        ImGui.BeginDisabled(edits == 0);
        if (ImGui.SmallButton($"Reset ({edits})"))
        {
            int n = Edits.Reset(S, o);
            foreach (var m in ThreeBridge.MaterialsOf(o))
                n += Edits.Reset(S, m);
            S.Notify($"Put back {n} value(s) the game set");
        }
        ImGui.EndDisabled();
        EditorTheme.Tooltip("Put back the values the game set before your edits (undoable)");
        ImGui.SameLine();
        if (ImGui.SmallButton($"{Icons.Copy} Copy as code"))
        {
            var code = CodeFor(o);
            ImGui.SetClipboardText(code);
            S.Notify($"Copied {code.Split('\n').Length - 1} line(s) of TypeScript — edits here are live only, paste them into the game to keep them");
        }
        EditorTheme.Tooltip("The TypeScript that makes your edits of this object (and its materials) — the editor never writes the game's files");
    }

    internal string CodeFor(T3.Object3D o)
    {
        var sb = new StringBuilder(Edits.Code(o));
        var mats = ThreeBridge.MaterialsOf(o);
        for (int k = 0; k < mats.Count; k++)
            foreach (var (p, _) in Edits.Originals(mats[k]))
            {
                var path = (mats.Count > 1 ? $"material[{k}]." : "material.") + p;
                var v = ThreeEdits.Get(mats[k], p);
                var obj = o is T3.Mesh ? "mesh" : o is T3.Light ? "light" : o is T3.Camera ? "camera" : "obj";
                if (ThreeEdits.CodeLine(o, path, v, obj) is { } line)
                    sb.Append(line).Append('\n');
            }
        return sb.ToString();
    }

    // ═════════════════════════════════════════════════════════════════════
    //  mesh parts: geometry, materials
    // ═════════════════════════════════════════════════════════════════════

    private void DrawMeshParts(T3.Object3D o, T3.BufferGeometry? g)
    {
        if (g != null && ImGui.CollapsingHeader($"Geometry · {g.type}", ImGuiTreeNodeFlags.None))
        {
            ImGui.PushID("geo");
            DrawGeometry(g, false);
            ImGui.PopID();
        }
        var mats = ThreeBridge.MaterialsOf(o);
        for (int k = 0; k < mats.Count; k++)
        {
            var m = mats[k];
            string prefix = mats.Count > 1 || o is T3.Mesh { materials.Length: > 1 } ? $"material[{k}]" : "material";
            ImGui.PushID(prefix);
            if (ImGui.CollapsingHeader($"{(mats.Count > 1 ? $"Material {k}" : "Material")} · {m.type}{(string.IsNullOrWhiteSpace(m.name) ? "" : $" '{m.name}'")}###mat{k}", ImGuiTreeNodeFlags.DefaultOpen))
                DrawMaterial(o, prefix, m);
            ImGui.PopID();
        }
    }

    /// <summary>A material's fields: on the object (<paramref name="root"/> = the mesh, paths <c>material.x</c>) so the edits and
    /// their code belong to it, or on its own (<paramref name="prefix"/> "").</summary>
    private void DrawMaterial(object root, string prefix, T3.Material m)
    {
        string P(string f) => prefix.Length > 0 ? prefix + "." + f : f;
        EditorTheme.Dim($"id {m.id}{(m.version > 0 ? $" · version {m.version}" : "")}");
        ImGui.SameLine();
        if (EditorTheme.LinkText("inspect", "Inspect the material on its own (shared by other meshes: an edit changes them all)"))
            S.InspectObject(m);
        var site = CreationSites.OfObject(m)?.Top;
        if (site is { } st)
        {
            ImGui.SameLine();
            if (EditorTheme.LinkText($"made at {st.Where(S.ProjectRoot)}", "Show where the material was created"))
            {
                if (st.File != null)
                    S.Source.Show(st.File, st.Line);
            }
        }
        bool hasColor = m is not (T3.ShaderMaterial or T3.MeshNormalMaterial or T3.MeshDepthMaterial);
        bool lit = m is T3.MeshStandardMaterial or T3.MeshLambertMaterial or T3.MeshPhongMaterial or T3.MeshToonMaterial;
        if (hasColor)
            ColorField("color", root, P("color"));
        if (lit)
        {
            ColorField("emissive", root, P("emissive"));
            Num("emissiveInt.", root, P("emissiveIntensity"), 0.01f, 0, 100);
        }
        if (m is T3.MeshStandardMaterial)
        {
            Num("roughness", root, P("roughness"), 0.005f, 0, 1);
            Num("metalness", root, P("metalness"), 0.005f, 0, 1);
            Num("envMapInt.", root, P("envMapIntensity"), 0.01f, 0, 10);
        }
        if (m is T3.MeshPhongMaterial)
        {
            ColorField("specular", root, P("specular"));
            Num("shininess", root, P("shininess"), 0.5f, 0, 1000);
        }
        if (m is T3.PointsMaterial)
        {
            Num("size", root, P("size"), 0.01f, 0, 1000);
            Check("sizeAttenuation", root, P("sizeAttenuation"));
        }
        if (m is T3.LineBasicMaterial)
            Num("linewidth", root, P("linewidth"), 0.05f, 0, 100);
        if (m is T3.SpriteMaterial)
        {
            Num("rotation", root, P("rotation"), 0.01f);
            Check("sizeAttenuation", root, P("sizeAttenuation"));
        }
        Num("opacity", root, P("opacity"), 0.005f, 0, 1);
        Check("transparent", root, P("transparent"));
        ImGui.SameLine(ImGui.GetFontSize() * 11);
        bool wf = m.wireframe;
        if (ImGui.Checkbox("wireframe", ref wf))
            Edits.Set(S, root, P("wireframe"), wf);
        Combo("side", root, P("side"), Sides);
        Combo("blending", root, P("blending"), Blendings);
        Num("alphaTest", root, P("alphaTest"), 0.005f, 0, 1);
        Check("depthTest", root, P("depthTest"));
        ImGui.SameLine(ImGui.GetFontSize() * 11);
        bool dw = m.depthWrite;
        if (ImGui.Checkbox("depthWrite", ref dw))
            Edits.Set(S, root, P("depthWrite"), dw);
        Check("visible", root, P("visible"));
        ImGui.SameLine(ImGui.GetFontSize() * 11);
        bool tm = m.toneMapped;
        if (ImGui.Checkbox("toneMapped", ref tm))
            Edits.Set(S, root, P("toneMapped"), tm);
        if (lit || m is T3.MeshBasicMaterial)
        {
            Check("vertexColors", root, P("vertexColors"));
            if (lit)
            {
                ImGui.SameLine(ImGui.GetFontSize() * 11);
                bool fs = m.flatShading;
                if (ImGui.Checkbox("flatShading", ref fs))
                    Edits.Set(S, root, P("flatShading"), fs);
            }
        }
        // maps
        var maps = new (string Slot, T3.Texture? Tex)[]
        {
            ("map", m.map), ("normalMap", m.normalMap), ("roughnessMap", m.roughnessMap), ("metalnessMap", m.metalnessMap),
            ("emissiveMap", m.emissiveMap), ("aoMap", m.aoMap), ("alphaMap", m.alphaMap), ("bumpMap", m.bumpMap), ("displacementMap", m.displacementMap),
            ("envMap", m.envMap), ("lightMap", m.lightMap), ("specularMap", m.specularMap), ("gradientMap", m.gradientMap), ("matcap", m.matcap),
        };
        foreach (var (slot, tex) in maps)
        {
            if (tex == null)
                continue;
            Label(slot);
            Thumb(tex, 28);
            ImGui.SameLine();
            if (EditorTheme.LinkText($"{TexLabel(tex)}##{slot}", "Inspect the texture"))
                S.InspectObject(tex);
        }
        if (m is T3.ShaderMaterial sm)
            DrawUniforms(root, P("uniforms"), sm);
    }

    private void DrawUniforms(object root, string prefix, T3.ShaderMaterial sm)
    {
        var u = sm.UniformsObject;
        if (u == null || u.Count == 0)
        {
            EditorTheme.Dim("no uniforms");
            return;
        }
        if (!ImGui.TreeNodeEx($"uniforms ({u.Count})", ImGuiTreeNodeFlags.DefaultOpen))
            return;
        foreach (var name in u.Keys.OrderBy(k => k, StringComparer.Ordinal).ToList())
        {
            var path = prefix + "." + name;
            object? v = u.TryGetValue(name, out var un) ? un.value : null;
            switch (v)
            {
                case double or int or float:
                    Num(name, root, path, 0.01f);
                    break;
                case bool:
                    Check(name, root, path);
                    break;
                case T3.Color:
                    ColorField(name, root, path);
                    break;
                case T3.Vector2 or T3.Vector3 or T3.Vector4:
                    Vec(name, root, path, 0.01f);
                    break;
                case T3.Texture t:
                    Label(name);
                    Thumb(t, 28);
                    ImGui.SameLine();
                    if (EditorTheme.LinkText($"{TexLabel(t)}##u{name}", "Inspect the texture"))
                        S.InspectObject(t);
                    break;
                case null:
                    ReadOnly(name, "null");
                    break;
                default:
                    ReadOnly(name, v.GetType().Name);
                    break;
            }
        }
        ImGui.TreePop();
    }

    private void DrawMaterialAlone(T3.Material m)
    {
        ImGui.PushID("mat" + m.id);
        ImGui.PushFont(EditorTheme.Or(EditorTheme.HeadFont));
        EditorTheme.Colored(EditorTheme.Accent, Icons.Box);
        ImGui.PopFont();
        ImGui.SameLine();
        ImGui.TextUnformatted($"{m.type}{(string.IsNullOrWhiteSpace(m.name) ? "" : $" '{m.name}'")}");
        EditorTheme.Hint("A material is shared by every mesh using it: an edit here changes all of them.");
        CreatedAt(m);
        int edits = Edits.Originals(m).Count;
        ImGui.BeginDisabled(edits == 0);
        if (ImGui.SmallButton($"Reset ({edits})"))
            S.Notify($"Put back {Edits.Reset(S, m)} value(s) the game set");
        ImGui.EndDisabled();
        ImGui.Separator();
        DrawMaterial(m, "", m);
        ImGui.PopID();
    }

    // ── textures ──

    private static string TexLabel(T3.Texture t)
    {
        var (w, h) = TexSize(t);
        return $"{(string.IsNullOrWhiteSpace(t.name) ? t.GetType().Name : t.name)} {(w > 0 ? $"{w}×{h}" : "")}";
    }

    private static (int W, int H) TexSize(T3.Texture t)
    {
        try
        {
            return (t.width, t.height);
        }
        catch { return (0, 0); }
    }

    private static void Thumb(T3.Texture t, float size)
    {
        Texture? et = null;
        try
        {
            et = T3.Renderers.TextureBridge.Get(t);
        }
        catch { }
        if (et == null || et.GlHandle == 0)
        {
            ImGui.Dummy(new Vector2(size, size));
            return;
        }
        float aspect = et.Height > 0 ? et.Width / (float)et.Height : 1;
        var sz = aspect >= 1 ? new Vector2(size, size / aspect) : new Vector2(size * aspect, size);
        ImGui.Image((IntPtr)et.GlHandle, sz);
        if (ImGui.IsItemHovered())
        {
            ImGui.BeginTooltip();
            float big = 256;
            ImGui.Image((IntPtr)et.GlHandle, aspect >= 1 ? new Vector2(big, big / aspect) : new Vector2(big * aspect, big));
            ImGui.EndTooltip();
        }
    }

    private void DrawTexture(T3.Texture t)
    {
        ImGui.PushID("tex" + t.id);
        ImGui.TextUnformatted($"{t.GetType().Name}{(string.IsNullOrWhiteSpace(t.name) ? "" : $" '{t.name}'")}  #{t.id}");
        var (w, h) = TexSize(t);
        EditorTheme.Dim(w > 0 ? $"{w}×{h}" : "(no image yet)");
        Thumb(t, Math.Min(ImGui.GetContentRegionAvail().X - 8, 320));
        ReadOnly("colorSpace", t.colorSpace ?? "");
        ReadOnly("wrap", $"{t.wrapS} / {t.wrapT}");
        ReadOnly("filters", $"mag {t.magFilter} · min {t.minFilter}");
        Check("flipY", t, "flipY");
        Vec("repeat", t, "repeat", 0.01f);
        Vec("offset", t, "offset", 0.005f);
        Num("rotation", t, "rotation", 0.01f);
        if (ImGui.SmallButton("needsUpdate"))
        {
            t.needsUpdate = true;
            B.RedrawIfPaused();
        }
        EditorTheme.Tooltip("Re-upload the texture (after the page changed its image)");
        ImGui.PopID();
    }

    // ── geometry ──

    private void DrawGeometry(T3.BufferGeometry g, bool alone)
    {
        if (alone)
        {
            ImGui.TextUnformatted($"{g.type}{(string.IsNullOrWhiteSpace(g.name) ? "" : $" '{g.name}'")}  #{g.id}");
            CreatedAt(g);
        }
        var pos = g.getAttribute("position");
        ReadOnly("vertices", $"{pos?.count ?? 0:N0}");
        if (g.index is { } idx)
            ReadOnly("indices", $"{idx.count:N0} ({idx.count / 3:N0} triangles)");
        else if (pos != null)
            ReadOnly("triangles", $"{pos.count / 3:N0} (non-indexed)");
        if (double.IsFinite(g.drawRange.count) || g.drawRange.start != 0)
            ReadOnly("drawRange", $"{g.drawRange.start} + {g.drawRange.count}");
        if (g.groups.Count > 0)
            ReadOnly("groups", string.Join(", ", g.groups.Take(8).Select(gr => $"[{gr.start}+{gr.count} → mat {gr.materialIndex}]")) + (g.groups.Count > 8 ? " …" : ""));
        ReadOnly("attributes", string.Join(", ", g.attributes.Select(kv => $"{kv.Key}({kv.Value.itemSize})")));
        if (g.morphAttributes.Count > 0)
            ReadOnly("morphs", string.Join(", ", g.morphAttributes.Select(kv => $"{kv.Key}×{kv.Value.Count}")));
        try
        {
            if (g.boundingBox == null)
                g.computeBoundingBox();
            if (g.boundingBox is { } bb && !bb.isEmpty())
            {
                var sz = bb.getSize(new T3.Vector3());
                ReadOnly("size", $"{sz.x:0.###} × {sz.y:0.###} × {sz.z:0.###}");
            }
        }
        catch { }
        if (!alone && EditorTheme.LinkText("inspect geometry", "The geometry on its own (shared by other meshes)"))
            S.InspectObject(g);
        var site = CreationSites.OfObject(g)?.Top;
        if (!alone && site is { } st)
        {
            ImGui.SameLine();
            if (EditorTheme.LinkText($"made at {st.Where(S.ProjectRoot)}", "Show where the geometry was created"))
            {
                if (st.File != null)
                    S.Source.Show(st.File, st.Line);
            }
        }
    }

    // ═════════════════════════════════════════════════════════════════════
    //  instanced / skinned / lights / cameras
    // ═════════════════════════════════════════════════════════════════════

    private void DrawInstances(T3.InstancedMesh im)
    {
        if (!ImGui.CollapsingHeader($"Instances · {im.count}", ImGuiTreeNodeFlags.DefaultOpen))
            return;
        IntField("count", im, "count", 0, im.instanceMatrix.count);
        EditorTheme.Tooltip($"How many instances draw (at most {im.instanceMatrix.count}, the buffer's size)");
        Label("instance");
        int i = B.Instance;
        if (ImGui.InputInt("##inst", ref i))
        {
            B.Instance = Math.Clamp(i, -1, im.count - 1);
            B.SaveState();
        }
        EditorTheme.Tooltip("The picked instance (clicking an instance in the viewport picks it; −1 = the whole mesh). The gizmo moves it.");
        if (B.Instance < 0 || B.Instance >= im.count)
            return;
        var p = $"instance[{B.Instance}]";
        Vec("position", im, p + ".position", 0.01f);
        Vec("rotation °", im, p + ".rotation", 0.5f, "%.2f");
        Vec("scale", im, p + ".scale", 0.01f);
        if (im.instanceColor != null)
            ColorField("color", im, p + ".color");
    }

    private void DrawSkinned(T3.SkinnedMesh sk)
    {
        if (!ImGui.CollapsingHeader("Skin"))
            return;
        var bones = sk.skeleton?.bones;
        ReadOnly("bones", $"{bones?.Count ?? 0}");
        if (bones != null)
            foreach (var b in bones.Take(64))
                if (EditorTheme.LinkText($"{Icons.Node} {ThreeEdits.Describe(b)}##b{b.id}", "Select the bone"))
                    B.Select(b);
    }

    private void DrawLight(T3.Light l)
    {
        if (!ImGui.CollapsingHeader($"Light · {l.type}", ImGuiTreeNodeFlags.DefaultOpen))
            return;
        ColorField("color", l, "color");
        Num("intensity", l, "intensity", 0.01f, 0, 100000);
        if (l is T3.HemisphereLight)
            ColorField("groundColor", l, "groundColor");
        if (l is T3.PointLight or T3.SpotLight)
        {
            Num("distance", l, "distance", 0.05f, 0, 100000);
            Num("decay", l, "decay", 0.01f, 0, 10);
        }
        if (l is T3.SpotLight)
        {
            Num("angle", l, "angle", 0.005f, 0, (float)(Math.PI / 2));
            EditorTheme.Tooltip("radians");
            Num("penumbra", l, "penumbra", 0.005f, 0, 1);
        }
        if (l is T3.DirectionalLight or T3.PointLight or T3.SpotLight)
        {
            if (ThreeBridge.MemberValue(l, "shadow") is T3.LightShadow sh)
            {
                ImGui.Spacing();
                EditorTheme.Dim($"shadow (castShadow {(l.castShadow ? "on" : "off")}) · map {sh.mapSize.x}×{sh.mapSize.y}");
                Num("bias", l, "shadow.bias", 0.00001f, -0.1f, 0.1f, "%.5f");
                Num("normalBias", l, "shadow.normalBias", 0.001f, -1, 1);
                Num("radius", l, "shadow.radius", 0.05f, 0, 50);
            }
            if (ThreeBridge.MemberValue(l, "target") is T3.Object3D tg && EditorTheme.LinkText($"target: {ThreeEdits.Describe(tg)}", "Select the light's target"))
                B.Select(tg);
        }
    }

    private void DrawCamera(T3.Camera c)
    {
        if (!ImGui.CollapsingHeader($"Camera · {c.type}", ImGuiTreeNodeFlags.DefaultOpen))
            return;
        bool used = B.Scenes().Any(e => e.Cameras.Contains(c));
        EditorTheme.Dim(used ? "the page renders through this camera" : "not used for a render this frame");
        if (c is T3.PerspectiveCamera pc)
        {
            Num("fov °", c, "fov", 0.1f, 1, 179);
            ReadOnly("aspect", pc.aspect.ToString("0.###"));
        }
        if (c is T3.OrthographicCamera)
        {
            Num("left", c, "left", 0.05f);
            Num("right", c, "right", 0.05f);
            Num("top", c, "top", 0.05f);
            Num("bottom", c, "bottom", 0.05f);
        }
        Num("zoom", c, "zoom", 0.01f, 0.001f, 1000);
        Num("near", c, "near", 0.01f, 0.0001f, 100000);
        Num("far", c, "far", 1f, 0.001f, 1e7f);
    }

    // ── userData: read-only JSON (depth-limited: objects of the engine show as their type) ──

    internal static string UserDataJson(object? ud)
    {
        var node = Plain(ud, 0);
        return node?.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }) ?? "null";
    }

    private static JsonNode? Plain(object? v, int depth)
    {
        switch (v)
        {
            case null:
                return null;
            case string s:
                return JsonValue.Create(s.Length > 200 ? s[..200] + "…" : s);
            case bool b:
                return JsonValue.Create(b);
            case double d:
                return double.IsFinite(d) ? JsonValue.Create(d) : JsonValue.Create(d.ToString(System.Globalization.CultureInfo.InvariantCulture));
            case int or long or float or uint:
                return JsonValue.Create(System.Convert.ToDouble(v));
            case T3.Object3D o:
                return JsonValue.Create($"<{o.type} '{o.name}' #{o.id}>");
            case T3.Vector3 v3:
                return new JsonArray(v3.x, v3.y, v3.z);
            case T3.Color c:
                return JsonValue.Create(ThreeColor.Of(c).Hex);
        }
        if (depth >= 3)
            return JsonValue.Create($"<{v.GetType().Name}>");
        if (v is IDictionary<string, object?> dict)
        {
            var o = new JsonObject();
            foreach (var (k, x) in dict.Take(60))
                o[k] = Plain(x, depth + 1);
            return o;
        }
        if (v is System.Collections.IDictionary nd)
        {
            var o = new JsonObject();
            int n = 0;
            foreach (System.Collections.DictionaryEntry e in nd)
            {
                if (n++ > 60)
                    break;
                o[e.Key?.ToString() ?? "null"] = Plain(e.Value, depth + 1);
            }
            return o;
        }
        if (v is System.Collections.IEnumerable en)
        {
            var a = new JsonArray();
            foreach (var x in en)
            {
                if (a.Count >= 60)
                {
                    a.Add("…");
                    break;
                }
                a.Add(Plain(x, depth + 1));
            }
            return a;
        }
        // a compiled TypeScript object (tsnet's JS objects): its JSON through the runtime when it has one
        try
        {
            if (BdvEngine.Js.JsJson.stringify(v) is string js && js.Length < 4000)
                return JsonNode.Parse(js);
        }
        catch { }
        return JsonValue.Create($"<{v.GetType().Name}>");
    }
}
