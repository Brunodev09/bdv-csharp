using System.Numerics;
using System.Text;

namespace BdvEngine.Editor;

/// <summary>"Copy context for Claude": the selection as markdown — node path and tree position, transform, every
/// component's values, where it was created (with ±20 lines of the code), what references it, and linked objects.</summary>
public static class ContextExport
{
    public static string Build(EditorShell s, SimObject? n, object? obj, int codeRadius = 20)
    {
        if (EditorContextHooks.Build(s, n, obj) is { } custom)
            return custom;   // [hook] assets / data rows / symbols (Editor/Assets/EditorExtensionPoints.cs)
        var sb = new StringBuilder();
        if (obj != null)
        {
            ObjectContext(s, sb, obj!);
            return sb.ToString();
        }
        if (n == null)
            return "(nothing selected)";
        var path = NodePaths.PathOf(n);
        sb.AppendLine($"## Editor selection: `{path}`");
        sb.AppendLine();
        sb.AppendLine($"- Project: `{s.ProjectRoot}` ({s.Host?.TargetKind ?? "plain run"})");
        sb.AppendLine($"- Node: **{n.Name}** (id {n.Id}), {n.Children.Count} children, visible {n.Visible}" + (s.SelectedInstance >= 0 ? $", instance #{s.SelectedInstance}" : ""));
        if (n.Parent is { } p && p.Parent != null)
            sb.AppendLine($"- Parent: `{NodePaths.PathOf(p)}`");
        if (n.Children.Count > 0)
            sb.AppendLine($"- Children: {string.Join(", ", n.Children.Take(12).Select(c => $"`{c.Name}`"))}{(n.Children.Count > 12 ? ", …" : "")}");
        if (s.Model.InstanceOf(n) is { } inst)
            sb.AppendLine($"- Scene instance: {inst.Kind} `{inst.Path}`{(inst.IsRoot ? "" : $" (inside `{inst.Root.Name}`)")}");
        if (s.PlayState != EditorPlayState.Runtime)
            sb.AppendLine($"- Editor mode: {(s.PlayState == EditorPlayState.Play ? "PLAYING a copy of the scene (edits are discarded on Stop)" : "editing (scripts off; what the scene file says + unsaved edits)")}");
        if (s.Model is StandardEditorModel sm && s.Model.IsStandard && sm.OverriddenKeys(n) is { Count: > 0 } ok)
            sb.AppendLine($"- Overrides on this instance: {string.Join(", ", ok.Select(k => $"`{k}`"))}");
        var groups = s.Model.Groups(n);
        if (groups.Count > 0)
            sb.AppendLine($"- Groups: {string.Join(", ", groups.Select(g => $"`{g}`"))}");
        var conns = s.Model.Signals(n).SelectMany(sg => sg.Connections.Select(c => $"`{sg.Name}` → `{c.Target}.{c.Method}`{(c.Persistent ? "" : " (code)")}")).ToList();
        if (conns.Count > 0)
            sb.AppendLine($"- Signal connections: {string.Join("; ", conns.Take(12))}");
        var t = n.Transform;
        var wp = n.WorldMatrix.Translation;
        sb.AppendLine($"- Transform: position {V(t.Position)}, {(t.UseOrientation ? $"orientation (three XYZ°) {V(EulerMath.ToDeg(EulerMath.ThreeXyzNice(t.Orientation)))}" : $"rotation (rad) {V(t.Rotation)}")}, scale {V(t.Scale)}; world position {V(wp)}");
        sb.AppendLine();

        // a scene node: where its scene file defines it (the creation site would only be the project runner)
        if ((n.Owner != null || n.SceneFilePath != null) && InspectorPanel.SceneSource(n) is { } src && SourcePanel.ReadLines(src.File) is { } slines)
        {
            int a = Math.Max(1, src.Line - 3), b = Math.Min(slines.Length, src.Line + codeRadius);
            sb.AppendLine($"### Defined in `{CreationSites.Relative(src.File, s.ProjectRoot)}:{src.Line}`");
            sb.AppendLine();
            sb.AppendLine("```json");
            for (int i = a; i <= b; i++)
                sb.AppendLine((i == src.Line ? "▶ " : "  ") + slines[i - 1]);
            sb.AppendLine("```");
            sb.AppendLine();
        }
        else
            AppendCreationSite(s, sb, n, codeRadius);

        AppendComponents(s, sb, n);
        return AppendLinks(s, sb, n);
    }

    private static void AppendCreationSite(EditorShell s, StringBuilder sb, SimObject n, int codeRadius)
    {
        var site = CreationSites.Of(n);
        SimObject? siteNode = n;
        if (site == null)
            for (var a = n.Parent; a != null; a = a.Parent)
            if (CreationSites.Of(a) is { } ps)
            {
                site = ps;
                siteNode = a;
                break;
            }
        if (site != null && site.Top is { } top)
        {
            sb.AppendLine($"### Created at `{top.Where(s.ProjectRoot)}`{(ReferenceEquals(siteNode, n) ? "" : $" (via ancestor `{siteNode!.Name}`)")}");
            sb.AppendLine();
            sb.AppendLine("Call chain (innermost first):");
            foreach (var f in site.Frames)
                sb.AppendLine($"- `{f.Method}` — {f.Where(s.ProjectRoot)}");
            if (site.Count > 1)
                sb.AppendLine($"\n({site.Count} nodes were created at this exact call stack.)");
            if (top.File != null && SourcePanel.ReadLines(top.File) is { } lines)
            {
                int a = Math.Max(1, top.Line - codeRadius), b = Math.Min(lines.Length, top.Line + codeRadius);
                sb.AppendLine();
                sb.AppendLine($"```csharp");
                sb.AppendLine($"// {top.Where(s.ProjectRoot)} (lines {a}-{b}; ▶ marks line {top.Line})");
                for (int i = a; i <= b; i++)
                    sb.AppendLine((i == top.Line ? "▶ " : "  ") + lines[i - 1]);
                sb.AppendLine("```");
            }
            sb.AppendLine();
        }
        else
            sb.AppendLine(CreationSites.Enabled ? "_No creation site (built by engine code)._\n" : "_Creation sites are off (launch with tools/bdv-editor)._\n");
    }

    private static void AppendComponents(EditorShell s, StringBuilder sb, SimObject n)
    {
        // components
        sb.AppendLine("### Components and scripts");
        sb.AppendLine();
        foreach (var sc in s.Model.Scripts(n))
        {
            sb.AppendLine($"**{sc.Title}** (`{sc.Instance.GetType().FullName}`, {sc.Kind.ToString().ToLowerInvariant()})");
            switch (sc.Instance)
            {
                case MeshComponent mc:
                    MeshLine(sb, mc.Mesh);
                    MaterialLine(sb, mc.Material);
                    break;
                case SkinnedMeshComponent smc:
                    MeshLine(sb, smc.Mesh);
                    MaterialLine(sb, smc.Material);
                    sb.AppendLine($"- skin: {smc.Skin.JointCount} joints ({string.Join(", ", smc.Skin.Joints.Take(8).Select(j => j.Name))}…)");
                    break;
                case InstancedMeshComponent imc:
                    sb.AppendLine($"- instances: {imc.Count} / {imc.Capacity}");
                    MeshLine(sb, imc.Mesh);
                    MaterialLine(sb, imc.Material);
                    break;
                case Animator an:
                    sb.AppendLine($"- current clip: {an.Current?.Name ?? "none"} at {an.Time:0.00}s; clips: {string.Join(", ", an.ClipNames.Take(16))}");
                    break;
                default:
                    Values(s, sb, sc.Instance, 24);
                    break;
            }
            sb.AppendLine();
        }

    }

    private static string AppendLinks(EditorShell s, StringBuilder sb, SimObject n)
    {
        var path = NodePaths.PathOf(n);
        // owners / links (indexing the game's objects once is worth it for a context export)
        if (!s.Refs.Built)
            s.Refs.Build(s);
        var links = s.Model.Links(n).ToList();
        var owners = s.Refs.OwnersOf(n);
        if (links.Count > 0 || owners.Count > 0)
        {
            sb.AppendLine("### Game objects behind this node");
            sb.AppendLine();
            foreach (var kv in links)
            {
                sb.AppendLine($"**{kv.Key}** (`{kv.Value.GetType().FullName}`)");
                Values(s, sb, kv.Value, 30);
                sb.AppendLine();
            }
            foreach (var o in owners.Take(4))
            {
                sb.AppendLine($"**{o.Holder.GetType().Name}** holds it via `{o.Via}`{(ReferenceEquals(o.Target, n) ? "" : $" (→ `{o.Target.Name}`)")}; reachable as `{o.Path}`");
                Values(s, sb, o.Holder, 30);
                sb.AppendLine();
                foreach (var (rpath, value) in s.Refs.RelatedByKey(o.Path, o.Holder).Take(3))
                {
                    sb.AppendLine($"**{value.GetType().Name}** under the same key: `{rpath}`");
                    Values(s, sb, value, 40);
                    sb.AppendLine();
                }
            }
        }

        sb.AppendLine($"_Editor HTTP: `curl \"localhost:PORT/editor/inspect?path={Uri.EscapeDataString(path)}\"`_");
        return sb.ToString();
    }

    private static void ObjectContext(EditorShell s, StringBuilder sb, object o)
    {
        sb.AppendLine($"## Editor inspection: `{o.GetType().FullName}`");
        sb.AppendLine();
        if (s.Refs.Built && s.Refs.PathOf(o) is { } path)
            sb.AppendLine($"Reachable as `{path}`\n");
        var str = ObjectInspector.SafeToString(o);
        if (str != null && str != o.GetType().FullName)
            sb.AppendLine($"ToString: `{ObjectInspector.Trunc(str, 200)}`\n");
        Values(s, sb, o, 60);
        if (SourceIndex.FindType(s, o.GetType().Name) is { } decl)
            sb.AppendLine($"\nDeclared in `{CreationSites.Relative(decl.File, s.ProjectRoot)}:{decl.Line}`");
    }

    private static void MeshLine(StringBuilder sb, Mesh m)
        => sb.AppendLine($"- mesh: {m.VertexCount} verts, {(m.IndexCount > 0 ? m.IndexCount / 3 : m.VertexCount / 3)} tris, source {m.Source ?? "code"}, bounds {V(m.BoundsMin)}..{V(m.BoundsMax)}");

    private static void MaterialLine(StringBuilder sb, Material m)
    {
        var c = m.ColorLinear;
        sb.AppendLine($"- material **{m.Name}**: {m.Shading}, color(linear) ({c.X:0.###}, {c.Y:0.###}, {c.Z:0.###}, {c.W:0.###})" +
                      (m.Shading == MaterialShading.Pbr ? $", metallic {m.Metallic:0.##}, roughness {m.Roughness:0.##}" : "") +
                      $", side {m.Side}, blend {m.Blend}" + (m.Emissive != Vector3.Zero ? $", emissive {V(m.Emissive)}×{m.EmissiveIntensity:0.##}" : "") +
                      (m.DiffuseTexture != null ? $", map `{m.DiffuseTexture.Name}`" : ""));
    }

    private static void Values(EditorShell s, StringBuilder sb, object o, int max)
    {
        int n = 0;
        foreach (var m in s.Model.Members(o.GetType()))
        {
            if (!m.IsPlain)
                continue;
            if (n++ >= max)
            {
                sb.AppendLine("- …");
                break;
            }
            object? v;
            try
            {
                v = m.Get(o);
            }
            catch (Exception e) { v = $"(threw {e.GetType().Name})"; }
            sb.AppendLine($"- {m.Name}: {Fmt(v)}");
        }
    }

    public static string Fmt(object? v) => v switch
    {
        null => "null",
        string str => $"\"{ObjectInspector.Trunc(str, 120)}\"",
        float f => f.ToString("0.####", System.Globalization.CultureInfo.InvariantCulture),
        double d => d.ToString("0.####", System.Globalization.CultureInfo.InvariantCulture),
        Vector2 v2 => $"({v2.X:0.###}, {v2.Y:0.###})",
        Vector3 v3 => V(v3),
        Vector4 v4 => $"({v4.X:0.###}, {v4.Y:0.###}, {v4.Z:0.###}, {v4.W:0.###})",
        Quaternion q => $"three XYZ° {V(EulerMath.ToDeg(EulerMath.ThreeXyzNice(q)))}",
        SimObject so => $"node `{NodePaths.PathOf(so)}`",
        Material mat => $"material `{mat.Name}`",
        Mesh me => $"mesh ({me.VertexCount} verts)",
        System.Collections.ICollection c => $"{ReflectionEditorModel.ShortType(v.GetType())} ({c.Count})",
        not null when ListView.Of(v) is { } gl => $"{ReflectionEditorModel.ShortType(v.GetType())} ({gl.Count})",
        Delegate del => $"delegate → {CreationSites.PrettyMethod(del.Method)}",
        _ => ObjectInspector.Trunc(ObjectInspector.SafeToString(v) ?? "?", 120),
    };

    private static string V(Vector3 v) => $"({v.X:0.###}, {v.Y:0.###}, {v.Z:0.###})";
}
