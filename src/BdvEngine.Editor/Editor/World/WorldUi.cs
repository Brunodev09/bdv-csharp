// [wyrdmark-editor] Small widgets and colours the world panels share (graphs with a budget line, stacked bars, the chunk-phase
// palette, number formatting).
using System.Numerics;
using BdvEngine.Streaming;
using ImGuiNET;

namespace BdvEngine.Editor;

/// <summary>A ring of recent samples (frame ms, counts) for a graph.</summary>
internal sealed class SampleRing
{
    public readonly float[] V;
    public int Head;
    public SampleRing(int n = 240)
    {
        V = new float[n];
    }
    public void Add(float v)
    {
        V[Head] = v;
        Head = (Head + 1) % V.Length;
    }
    public float Max()
    {
        float m = 0;
        foreach (var x in V)
        if (x > m)
            m = x;
        return m;
    }
    public float Mean()
    {
        float s = 0;
        foreach (var x in V)
            s += x;
        return s / V.Length;
    }
    public float Percentile(float p)
    {
        var c = (float[])V.Clone();
        Array.Sort(c);
        return c[Math.Clamp((int)(p * (c.Length - 1)), 0, c.Length - 1)];
    }
}

internal static class WorldUi
{
    // chunk phases (StreamLayer slots): queued → preparing → prepared → building → uploading → ready → releasing
    public static readonly Vector4 Queued = new(0.55f, 0.58f, 0.66f, 0.85f);
    public static readonly Vector4 Preparing = new(0.98f, 0.78f, 0.30f, 0.95f);
    public static readonly Vector4 Prepared = new(0.95f, 0.55f, 0.25f, 0.95f);
    public static readonly Vector4 Building = new(1.00f, 0.38f, 0.32f, 1f);
    public static readonly Vector4 Uploading = new(0.85f, 0.45f, 0.98f, 1f);
    public static readonly Vector4 Ready = new(0.40f, 0.85f, 0.50f, 0.9f);
    public static readonly Vector4 Releasing = new(0.45f, 0.45f, 0.50f, 0.8f);
    public static readonly Vector4 Faulted = new(1f, 0.15f, 0.15f, 1f);

    internal static Vector4 PhaseColor(ChunkPhase p, bool faulted = false) => faulted ? Faulted : p switch
    {
        ChunkPhase.Queued => Queued,
        ChunkPhase.Preparing => Preparing,
        ChunkPhase.Prepared => Prepared,
        ChunkPhase.Building => Building,
        ChunkPhase.Uploading => Uploading,
        ChunkPhase.Ready => Ready,
        ChunkPhase.Releasing => Releasing,
        _ => Queued,
    };

    internal static string PhaseName(ChunkPhase p) => p switch
    {
        ChunkPhase.Queued => "queued",
        ChunkPhase.Preparing => "preparing (worker)",
        ChunkPhase.Prepared => "prepared, waiting to build",
        ChunkPhase.Building => "building (main)",
        ChunkPhase.Uploading => "uploading (GPU fences)",
        ChunkPhase.Ready => "ready",
        ChunkPhase.Releasing => "releasing",
        _ => "free",
    };

    /// <summary>A line per LOD for layers with LODs (hue shift).</summary>
    public static Vector4 LodTint(Vector4 c, int lod) => lod <= 0 ? c : new Vector4(c.X * (1f - 0.18f * lod), c.Y * (1f - 0.1f * lod), MathF.Min(1, c.Z + 0.12f * lod), c.W);

    // categories (physics groups, prototypes, levels): a stable palette
    private static readonly Vector4[] Palette =
    {
        new(0.36f, 0.62f, 0.98f, 1), new(0.98f, 0.62f, 0.25f, 1), new(0.45f, 0.85f, 0.45f, 1), new(0.92f, 0.38f, 0.55f, 1),
        new(0.70f, 0.55f, 0.98f, 1), new(0.35f, 0.85f, 0.85f, 1), new(0.95f, 0.85f, 0.35f, 1), new(0.75f, 0.75f, 0.78f, 1),
    };
    public static Vector4 Cat(int i) => Palette[((i % Palette.Length) + Palette.Length) % Palette.Length];

    /// <summary>A line graph of <paramref name="ring"/> with a dashed budget line.</summary>
    public static void Graph(string id, SampleRing ring, float budget, string overlay, float height = 46, float? max = null)
    {
        float top = max ?? MathF.Max(budget * 1.6f, MathF.Max(ring.Max() * 1.1f, 0.05f));
        var p0 = ImGui.GetCursorScreenPos();
        float w = MathF.Max(60, ImGui.GetContentRegionAvail().X);
        ImGui.PlotLines($"##{id}", ref ring.V[0], ring.V.Length, ring.Head, overlay, 0, top, new Vector2(w, height));
        if (budget > 0 && budget < top)
        {
            var dl = ImGui.GetWindowDrawList();
            float y = p0.Y + height - budget / top * height;
            for (float x = p0.X; x < p0.X + w; x += 8)
                dl.AddLine(new Vector2(x, y), new Vector2(MathF.Min(x + 4, p0.X + w), y), EditorTheme.U32(EditorTheme.WithAlpha(EditorTheme.Warn, 0.8f)), 1f);
        }
    }

    /// <summary>A stacked horizontal bar: each part's count in its colour, with a tooltip.</summary>
    public static void Stacked(string id, ReadOnlySpan<(int Count, Vector4 Color, string Name)> parts, float width = -1, float height = 9)
    {
        int total = 0;
        foreach (var p in parts)
            total += p.Count;
        var p0 = ImGui.GetCursorScreenPos();
        if (width < 0)
            width = MathF.Max(40, ImGui.GetContentRegionAvail().X);
        ImGui.InvisibleButton(id, new Vector2(width, height));
        var dl = ImGui.GetWindowDrawList();
        dl.AddRectFilled(p0, p0 + new Vector2(width, height), EditorTheme.U32(new Vector4(0.2f, 0.22f, 0.26f, 1)), 2);
        if (total > 0)
        {
            float x = p0.X;
            foreach (var p in parts)
            {
                if (p.Count == 0)
                    continue;
                float wpart = p.Count / (float)total * width;
                dl.AddRectFilled(new Vector2(x, p0.Y), new Vector2(x + wpart, p0.Y + height), EditorTheme.U32(p.Color));
                x += wpart;
            }
        }
        if (ImGui.IsItemHovered())
        {
            ImGui.BeginTooltip();
            foreach (var p in parts)
            {
                ImGui.ColorButton($"##{p.Name}", p.Color, ImGuiColorEditFlags.NoTooltip, new Vector2(10, 10));
                ImGui.SameLine();
                ImGui.TextUnformatted($"{p.Name}: {p.Count:N0}");
            }
            ImGui.EndTooltip();
        }
    }

    public static string Bytes(long b) => b >= 1L << 30 ? $"{b / (double)(1L << 30):0.00} GB" : b >= 1 << 20 ? $"{b / (double)(1 << 20):0.0} MB" : b >= 1024 ? $"{b / 1024.0:0.0} KB" : $"{b} B";

    /// <summary>A coloured swatch + text (legends).</summary>
    public static void Legend(Vector4 c, string text)
    {
        ImGui.ColorButton($"##lg{text}", c, ImGuiColorEditFlags.NoTooltip | ImGuiColorEditFlags.NoDragDrop, new Vector2(10, 10));
        ImGui.SameLine(0, 4);
        EditorTheme.Dim(text);
    }

    /// <summary>The panel's "Overlay" toggle (shared with the viewport's Debug menu).</summary>
    public static void OverlayToggle(EditorShell s, WorldOverlay? o, string label = "Overlay")
    {
        if (o == null)
            return;
        if (EditorTheme.Toggle($"{Icons.Grid} {label}", o.On, o.Tip ?? "Draw this in the viewport (also in the viewport's Debug menu)"))
        {
            o.On = !o.On;
            s.SaveStateSoon();
        }
        if (o.On)
        {
            ImGui.SameLine();
            EditorTheme.Dim($"{o.LastLines:N0} lines");
        }
    }

    /// <summary>The "stream from the editor camera" toggle.</summary>
    public static void StreamToggle(EditorShell s)
    {
        var w = s.WorldTools;
        if (EditorTheme.Toggle($"{Icons.Camera} Stream from editor camera", w.StreamFromEditorCamera,
                "While the editor camera is the view it is a focus of every WorldStreamer and the LOD camera of every terrain: fly it (or teleport from the World Map) and the world loads around it"))
            w.StreamFromEditorCamera = !w.StreamFromEditorCamera;
    }
}
