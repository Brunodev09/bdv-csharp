using System.Diagnostics;
using System.Numerics;
using System.Text.Json;
using System.Text.Json.Nodes;
using ImGuiNET;

namespace BdvEngine.Editor;

/// <summary>Facts about a model file (preview pane and <c>/editor/assets/info</c>).</summary>
internal sealed class ModelFacts
{
    public int Nodes, Meshes, Skinned, Vertices, Triangles, Joints, Lights;
    public Vector3 Min, Max;
    public readonly List<(string Name, Vector4 Color, string? Map)> Materials = new();

    public static ModelFacts Of(SimObject root)
    {
        var f = new ModelFacts { Min = new Vector3(float.MaxValue), Max = new Vector3(float.MinValue) };
        var mats = new HashSet<string>();
        void Walk(SimObject n, Matrix4x4 parent)
        {
            f.Nodes++;
            var world = n.Transform.GetMatrix() * parent;
            foreach (var c in n.Components)
            {
                Mesh? m = null;
                Material? mat = null;
                switch (c)
                {
                    case MeshComponent mc:
                        m = mc.Mesh;
                        mat = mc.Material;
                        f.Meshes++;
                        break;
                    case SkinnedMeshComponent sk:
                        m = sk.Mesh;
                        mat = sk.Material;
                        f.Meshes++;
                        f.Skinned++;
                        f.Joints = Math.Max(f.Joints, sk.Skin.JointCount);
                        break;
                    case LightComponent:
                        f.Lights++;
                        break;
                }
                if (m == null)
                    continue;
                f.Vertices += m.VertexCount;
                f.Triangles += (m.IndexCount > 0 ? m.IndexCount : m.VertexCount) / 3;
                var b = Frustum.TransformBounds(new Bounds(m.BoundsMin, m.BoundsMax), world);
                f.Min = Vector3.Min(f.Min, b.Min);
                f.Max = Vector3.Max(f.Max, b.Max);
                if (mat != null && mats.Add(mat.Name))
                    f.Materials.Add((mat.Name, mat.Color.ToVector4(), mat.DiffuseTexture?.Name));
            }
            foreach (var ch in n.Children)
                Walk(ch, world);
        }
        Walk(root, Matrix4x4.Identity);
        if (f.Min.X > f.Max.X)
        {
            f.Min = f.Max = Vector3.Zero;
        }
        return f;
    }

    public JsonObject ToJson() => new()
    {
        ["nodes"] = Nodes,
        ["meshes"] = Meshes,
        ["skinned"] = Skinned,
        ["vertices"] = Vertices,
        ["triangles"] = Triangles,
        ["joints"] = Joints,
        ["lights"] = Lights,
        ["size"] = new JsonArray(Math.Round(Max.X - Min.X, 3), Math.Round(Max.Y - Min.Y, 3), Math.Round(Max.Z - Min.Z, 3)),
        ["materials"] = new JsonArray(Materials.Select(m => (JsonNode)new JsonObject { ["name"] = m.Name, ["color"] = $"#{(int)(Math.Clamp(m.Color.X, 0, 1) * 255):X2}{(int)(Math.Clamp(m.Color.Y, 0, 1) * 255):X2}{(int)(Math.Clamp(m.Color.Z, 0, 1) * 255):X2}", ["map"] = m.Map }).ToArray()),
    };
}

/// <summary>
/// The asset browser's preview pane: an orbitable render of a model (or a material on a sphere) with its node tree,
/// materials and triangle count; textures with per-channel views; audio play/stop with the waveform; JSON pretty
/// view. Everything is built once per selection; renders happen only when the view changes.
/// </summary>
internal sealed class AssetPreview : IDisposable
{
    private readonly EditorShell _s;
    private readonly GameConventions _game;
    private AssetEntry? _entry;
    private string? _error;

    // 3D stage (model / material)
    private Scene? _scene;
    private SimObject? _subject;
    private ModelFacts? _facts;
    private readonly Camera _cam = new();
    private WorldEnvironment? _env;
    private Texture? _view;
    private float _yaw = 0.6f, _pitch = 0.35f, _zoom = 1f;
    private bool _dirty, _dragging, _hq;
    private Vector3 _center; private float _radius = 1;
    private int _ids = -1_500_000_000;
    private bool _ownsMeshes;
    public double LastRenderMs;

    // texture
    private byte[]? _pixels; private int _tw, _th;
    private Texture? _tex; private int _channel = -1, _texChannel = -2;
    private Task<StbImageSharp.ImageResult>? _decode;

    // audio
    private Wav? _wav; private Texture? _wave; private AudioHandle? _playing; private string? _clip; private Stopwatch? _playClock;

    // text
    private string[]? _lines; private List<Tok>[]? _toks; private string? _jsonSummary;

    public AssetPreview(EditorShell s, GameConventions game)
    {
        _s = s;
        _game = game;
    }

    public AssetEntry? Entry => _entry;
    public ModelFacts? Facts => _facts;

    public void Show(AssetEntry? e)
    {
        if (ReferenceEquals(e, _entry))
            return;
        Reset();
        _entry = e;
        if (e == null)
            return;
        try
        {
            switch (e.Kind)
            {
                case "model":
                    LoadModel(e);
                    break;
                case "material":
                    LoadMaterial(e);
                    break;
                case "texture":
                    _decode = Task.Run(() => StbImageSharp.ImageResult.FromMemory(File.ReadAllBytes(e.Path), StbImageSharp.ColorComponents.RedGreenBlueAlpha));
                    break;
                case "audio":
                    LoadAudio(e);
                    break;
                case "font":
                    break;
                default:
                    LoadText(e);
                    break;
            }
        }
        catch (Exception ex) { _error = (ex.InnerException ?? ex).Message; }
    }

    private void Reset()
    {
        StopAudio();
        if (_subject != null && _ownsMeshes)
            DisposeMeshes(_subject);
        _scene = null;
        _subject = null;
        _facts = null;
        _env = null;
        _view?.Dispose();
        _view = null;
        _tex?.Dispose();
        _tex = null;
        _pixels = null;
        _decode = null;
        _texChannel = -2;
        _wave?.Dispose();
        _wave = null;
        _wav = null;
        _lines = null;
        _toks = null;
        _jsonSummary = null;
        _error = null;
        _yaw = 0.6f;
        _pitch = 0.35f;
        _zoom = 1f;
    }

    public void Dispose() => Reset();

    private static void DisposeMeshes(SimObject n)
    {
        foreach (var c in n.Components)
        {
            if (c is MeshComponent mc)
                mc.Mesh.Dispose();
            else if (c is SkinnedMeshComponent sk)
                sk.Mesh.Dispose();
        }
        foreach (var ch in n.Children)
            DisposeMeshes(ch);
    }

    // ═════════════════════════════════════════════════════════════════════
    //  loading
    // ═════════════════════════════════════════════════════════════════════

    private void LoadModel(AssetEntry e)
    {
        var sw = Stopwatch.StartNew();
        var node = GlbLoader.Parse(File.ReadAllBytes(e.Path), e.Name, () => _ids--, _game.GltfMaterialResolver);
        _ownsMeshes = true;
        Stage(node);
        _facts = ModelFacts.Of(node);
        LastRenderMs = sw.Elapsed.TotalMilliseconds;
    }

    private Mesh? _sphere;
    private void LoadMaterial(AssetEntry e)
    {
        var mat = _game.MaterialFor(e) ?? throw new InvalidDataException("could not build this material");
        _sphere ??= Mesh.Sphere(64, 48);
        var ball = new SimObject(_ids--, "sphere");
        ball.AddComponent(new MeshComponent(_sphere, mat));
        _ownsMeshes = false;
        Stage(ball);
        _pitch = 0.25f;
        LoadText(e);
    }

    private void Stage(SimObject subject)
    {
        _scene = new Scene();
        _subject = subject;
        _scene.AddObject(subject);
        _scene.RebakeMatrices();
        var f = ModelFacts.Of(subject);
        _center = (f.Min + f.Max) * 0.5f;
        _radius = MathF.Max((f.Max - f.Min).Length() * 0.5f, 1e-3f);
        _env = new WorldEnvironment
        {
            Ambient = new Vector3(0.35f, 0.36f, 0.42f),
            AmbientGround = new Vector3(0.12f, 0.1f, 0.08f),
            Sky = new Vector3(0.11f, 0.12f, 0.14f),
            Sun = new DirectionalLight(Vector3.Normalize(new Vector3(0.5f, -0.8f, -0.6f)), new Vector3(2.4f, 2.2f, 1.95f)),
        };
        _env.Shadows.Enabled = false;
        _env.Reflections.Intensity = 0.8f;
        _env.Reflections.Sky = new Vector3(0.9f, 0.88f, 0.85f);
        _env.Reflections.Ground = new Vector3(0.12f, 0.1f, 0.09f);
        var rim = new SimObject(_ids--, "__rim");
        rim.AddComponent(new LightComponent { Type = LightType.Directional, Direction = Vector3.Normalize(new Vector3(-0.6f, -0.3f, 0.8f)), Color = new Vector3(0.75f, 0.85f, 1.1f), Intensity = 1.4f });
        _scene.AddObject(rim);
        var fill = new SimObject(_ids--, "__fill");
        fill.AddComponent(new LightComponent { Type = LightType.Directional, Direction = Vector3.Normalize(new Vector3(0.7f, 0.1f, -0.5f)), Color = new Vector3(1f, 0.75f, 0.55f), Intensity = 0.5f });
        _scene.AddObject(fill);
        _dirty = true;
    }

    private void LoadAudio(AssetEntry e)
    {
        _wav = Wav.Read(e.Path);
        if (_wav == null)
        {
            _error = "Not a PCM / float WAV file";
            return;
        }
        var (px, w, h) = _wav.Waveform(560, 120);
        _wave = Texture.Create("__preview_wave", w, h, px, new TextureOptions { Srgb = false, Wrap = TextureWrap.Clamp, Mipmaps = false, Smooth = true }, register: false);
    }

    private void LoadText(AssetEntry e)
    {
        string text = File.ReadAllText(e.Path);
        if (e.Ext.EndsWith(".json", StringComparison.Ordinal))
        {
            try
            {
                var node = JsonNode.Parse(text, documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
                _jsonSummary = node switch
                {
                    JsonObject o => $"object · {o.Count} keys: {string.Join(", ", o.Select(kv => kv.Key).Take(8))}{(o.Count > 8 ? ", …" : "")}",
                    JsonArray a => $"array · {a.Count} items",
                    _ => "value",
                };
                // minified files are shown pretty-printed
                if (text.Length > 400 && text.Count(c => c == '\n') < 3)
                    text = node!.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
            }
            catch (Exception ex) { _jsonSummary = $"invalid JSON: {ex.Message}"; }
        }
        _lines = text.Replace("\r\n", "\n").Split('\n');
        if (_lines.Length > 20000)
            _lines = _lines.Take(20000).Append("… (truncated)").ToArray();
        _toks = CSharpHighlighter.Tokenize(_lines, json: true);
    }

    // ═════════════════════════════════════════════════════════════════════
    //  drawing
    // ═════════════════════════════════════════════════════════════════════

    public void Draw(float width)
    {
        var e = _entry;
        if (e == null)
        {
            EditorTheme.Hint("Select an asset to preview it.");
            return;
        }
        if (_error != null)
            EditorTheme.Colored(EditorTheme.Err, $"{Icons.Error} {_error}");
        switch (e.Kind)
        {
            case "model":
                DrawStage(width);
                DrawModelFacts();
                break;
            case "material":
                DrawStage(width);
                DrawText();
                break;
            case "texture":
                DrawTexture(width);
                break;
            case "audio":
                DrawAudio(width);
                break;
            case "font":
                EditorTheme.Hint("Font file — no preview.");
                break;
            default:
                DrawText();
                break;
        }
    }

    private void DrawStage(float width)
    {
        if (_scene == null || _subject == null || _env == null)
            return;
        int w = Math.Max(64, (int)width), h = Math.Max(64, (int)(width * 0.75f));
        // orbit camera
        float dist = _radius / MathF.Sin(18f * MathF.PI / 360f) * 1.1f * _zoom;
        var dir = new Vector3(MathF.Sin(_yaw) * MathF.Cos(_pitch), MathF.Sin(_pitch), MathF.Cos(_yaw) * MathF.Cos(_pitch));
        _cam.Perspective(18f);
        _cam.Position = _center + dir * dist;
        _cam.Target = _center;
        _cam.Up = Vector3.UnitY;
        _cam.Near = MathF.Max(0.005f, dist - _radius * 3f);
        _cam.Far = dist + _radius * 4f;
        bool sizeChanged = _view == null || _view.Width != w || _view.Height != h;
        if (_dirty || sizeChanged || (!_dragging && !_hq))
        {
            var sw = Stopwatch.StartNew();
            _hq = !_dragging;
            var opts = new SnapshotOptions { Tonemap = TonemapMode.Neutral, Supersample = _dragging ? 1 : 2, TransparentBackground = false };
            try
            {
                _view = Snapshot.RenderTexture("__asset_preview", _scene, _cam, _env, w, h, opts, reuse: sizeChanged ? null : _view, srgb: false);
            }
            catch (Exception ex) { _error = ex.Message; }
            LastRenderMs = sw.Elapsed.TotalMilliseconds;
            _dirty = false;
        }
        if (_view == null)
            return;
        var p = ImGui.GetCursorScreenPos();
        ImGui.Image((IntPtr)_view.GlHandle, new Vector2(w, h));
        ImGui.SetCursorScreenPos(p);
        ImGui.InvisibleButton("##orbit", new Vector2(w, h), ImGuiButtonFlags.MouseButtonLeft | ImGuiButtonFlags.MouseButtonRight);
        var io = ImGui.GetIO();
        if (ImGui.IsItemActive() && (io.MouseDelta.X != 0 || io.MouseDelta.Y != 0))
        {
            _yaw -= io.MouseDelta.X * 0.01f;
            _pitch = Math.Clamp(_pitch + io.MouseDelta.Y * 0.01f, -1.45f, 1.45f);
            _dragging = true;
            _dirty = true;
        }
        else if (_dragging && !ImGui.IsItemActive())
        {
            _dragging = false;
            _hq = false;
        }
        if (ImGui.IsItemHovered() && io.MouseWheel != 0)
        {
            _zoom = Math.Clamp(_zoom * MathF.Pow(0.88f, io.MouseWheel), 0.15f, 6f);
            _dirty = true;
        }
        if (ImGui.IsItemHovered() && ImGui.IsMouseDoubleClicked(ImGuiMouseButton.Left))
        {
            _yaw = 0.6f;
            _pitch = 0.35f;
            _zoom = 1;
            _dirty = true;
        }
        if (ImGui.IsItemHovered())
            EditorTheme.Tooltip("Drag to orbit · wheel to zoom · double-click to reset");
        var dl = ImGui.GetWindowDrawList();
        dl.AddText(p + new Vector2(6, h - ImGui.GetTextLineHeight() - 4), EditorTheme.U32(EditorTheme.WithAlpha(EditorTheme.TextDim, 0.8f)), $"{LastRenderMs:0.0} ms");
    }

    private void DrawModelFacts()
    {
        var f = _facts;
        if (f == null)
            return;
        if (ObjectInspector.BeginProps("mfacts"))
        {
            ObjectInspector.InfoRow("Triangles", $"{f.Triangles:N0}  ({f.Vertices:N0} vertices)");
            ObjectInspector.InfoRow("Meshes", $"{f.Meshes}{(f.Skinned > 0 ? $" ({f.Skinned} skinned, {f.Joints} joints)" : "")} · {f.Nodes} nodes{(f.Lights > 0 ? $" · {f.Lights} lights" : "")}");
            var sz = f.Max - f.Min;
            ObjectInspector.InfoRow("Size", $"{sz.X:0.###} × {sz.Y:0.###} × {sz.Z:0.###} m");
            ObjectInspector.EndProps();
        }
        if (f.Materials.Count > 0 && ImGui.TreeNodeEx($"Materials ({f.Materials.Count})##pm", ImGuiTreeNodeFlags.DefaultOpen))
        {
            foreach (var (name, col, map) in f.Materials)
            {
                var c = col;
                ImGui.ColorButton($"##{name}", new Vector4(Lin2Srgb(c.X), Lin2Srgb(c.Y), Lin2Srgb(c.Z), 1), ImGuiColorEditFlags.NoTooltip | ImGuiColorEditFlags.NoAlpha, new Vector2(14, 14));
                ImGui.SameLine();
                ImGui.TextUnformatted(name);
                if (map != null)
                {
                    ImGui.SameLine();
                    EditorTheme.Dim(map);
                }
            }
            ImGui.TreePop();
        }
        if (_subject != null && ImGui.TreeNodeEx("Nodes##pn", ImGuiTreeNodeFlags.None))
        {
            NodeTree(_subject, 0);
            ImGui.TreePop();
        }
    }

    private static float Lin2Srgb(float c) => c <= 0.0031308f ? c * 12.92f : 1.055f * MathF.Pow(Math.Clamp(c, 0, 1), 1f / 2.4f) - 0.055f;

    private int _treeBudget;
    private void NodeTree(SimObject n, int depth)
    {
        if (depth == 0)
            _treeBudget = 400;
        foreach (var c in n.Children)
        {
            if (_treeBudget-- <= 0)
            {
                EditorTheme.Dim("…");
                return;
            }
            int tris = 0;
            bool skinned = false;
            foreach (var comp in c.Components)
            {
                if (comp is MeshComponent mc)
                    tris += (mc.Mesh.IndexCount > 0 ? mc.Mesh.IndexCount : mc.Mesh.VertexCount) / 3;
                else if (comp is SkinnedMeshComponent sk)
                {
                    tris += (sk.Mesh.IndexCount > 0 ? sk.Mesh.IndexCount : sk.Mesh.VertexCount) / 3;
                    skinned = true;
                }
            }
            var label = c.Name + (tris > 0 ? $"  ·  {tris:N0} tris{(skinned ? " (skinned)" : "")}" : "") + (c.Visible ? "" : "  (hidden)");
            var flags = c.Children.Count == 0 ? ImGuiTreeNodeFlags.Leaf | ImGuiTreeNodeFlags.NoTreePushOnOpen : ImGuiTreeNodeFlags.None;
            bool open = ImGui.TreeNodeEx($"{label}##{c.Id}", flags | ImGuiTreeNodeFlags.SpanFullWidth);
            if (open && c.Children.Count > 0)
            {
                NodeTree(c, depth + 1);
                ImGui.TreePop();
            }
        }
    }

    private static readonly string[] ChannelNames = { "RGBA", "R", "G", "B", "A" };

    private void DrawTexture(float width)
    {
        if (_decode is { IsCompleted: true } d)
        {
            _decode = null;
            if (d.IsFaulted)
                _error = d.Exception?.InnerException?.Message;
            else
            {
                _pixels = d.Result.Data;
                _tw = d.Result.Width;
                _th = d.Result.Height;
            }
        }
        if (_pixels == null)
        {
            if (_decode != null)
                EditorTheme.Dim($"{FeatureUi.Spinner} decoding…");
            return;
        }
        for (int i = 0; i < ChannelNames.Length; i++)
        {
            if (i > 0)
                ImGui.SameLine(0, 2);
            if (EditorTheme.Toggle(ChannelNames[i], _channel == i - 1, i == 0 ? "All channels (alpha over a checkerboard)" : $"{ChannelNames[i]} channel as grey"))
                _channel = i - 1;
        }
        ImGui.SameLine();
        EditorTheme.Dim($"{_tw}×{_th}");
        if (_tex == null || _texChannel != _channel)
        {
            _tex?.Dispose();
            var (px, w, h) = ThumbCache.Downscale(_pixels, _tw, _th, 1024);
            if (_channel >= 0)
            {
                var c = new byte[px.Length];
                for (int i = 0; i < px.Length; i += 4)
                {
                    byte v = px[i + _channel];
                    c[i] = c[i + 1] = c[i + 2] = v;
                    c[i + 3] = 255;
                }
                px = c;
            }
            _tex = Texture.Create("__preview_tex", w, h, px, new TextureOptions { Srgb = false, Wrap = TextureWrap.Clamp, Mipmaps = true, Smooth = true }, register: false);
            _texChannel = _channel;
        }
        float aspect = _tw / (float)Math.Max(1, _th);
        float dw = MathF.Min(width, _tw * 2f), dh = dw / aspect;
        if (dh > width * 1.2f)
        {
            dh = width * 1.2f;
            dw = dh * aspect;
        }
        var p = ImGui.GetCursorScreenPos();
        Checker(ImGui.GetWindowDrawList(), p, new Vector2(dw, dh));
        ImGui.Image((IntPtr)_tex.GlHandle, new Vector2(dw, dh));
        if (ImGui.IsItemHovered())
        {
            var m = ImGui.GetIO().MousePos - p;
            int x = Math.Clamp((int)(m.X / dw * _tw), 0, _tw - 1), y = Math.Clamp((int)(m.Y / dh * _th), 0, _th - 1);
            int o = (y * _tw + x) * 4;
            EditorTheme.TipNow($"({x}, {y})  rgba {_pixels[o]}, {_pixels[o + 1]}, {_pixels[o + 2]}, {_pixels[o + 3]}  #{_pixels[o]:X2}{_pixels[o + 1]:X2}{_pixels[o + 2]:X2}{_pixels[o + 3]:X2}");
        }
        bool alpha = false;
        for (int i = 3; i < _pixels.Length; i += 64)
        if (_pixels[i] < 255)
        {
            alpha = true;
            break;
        }
        EditorTheme.Dim(alpha ? "has transparency" : "opaque");
    }

    public static void Checker(ImDrawListPtr dl, Vector2 p, Vector2 size, float cell = 8)
    {
        uint a = EditorTheme.U32(new Vector4(0.20f, 0.21f, 0.23f, 1)), b = EditorTheme.U32(new Vector4(0.26f, 0.27f, 0.30f, 1));
        dl.AddRectFilled(p, p + size, a);
        for (float y = 0; y < size.Y; y += cell)
            for (float x = ((int)(y / cell) % 2) * cell; x < size.X; x += cell * 2)
                dl.AddRectFilled(p + new Vector2(x, y), p + new Vector2(MathF.Min(x + cell, size.X), MathF.Min(y + cell, size.Y)), b);
    }

    private void DrawAudio(float width)
    {
        if (_wav == null)
            return;
        bool playing = _playing != null && _playing.IsPlaying();
        if (!playing && _playing != null)
        {
            _playing = null;
            _playClock = null;
        }
        if (EditorTheme.Toggle(playing ? $"{Icons.Stop} Stop" : $"{Icons.Play} Play", playing, "Play the sound through the engine's AudioManager (Space)", new Vector2(80, 0)))
        {
            if (playing)
                StopAudio();
            else
                PlayAudio();
        }
        ImGui.SameLine();
        EditorTheme.Dim(_wav.Describe());
        if (_wave != null)
        {
            float w = width, h = MathF.Min(120, width * 0.25f);
            var p = ImGui.GetCursorScreenPos();
            var dl = ImGui.GetWindowDrawList();
            dl.AddRectFilled(p, p + new Vector2(w, h), EditorTheme.U32(new Vector4(0.09f, 0.10f, 0.12f, 1)), 3);
            ImGui.Image((IntPtr)_wave.GlHandle, new Vector2(w, h));
            if (playing && _playClock != null && _wav.Seconds > 0)
            {
                float t = (float)Math.Clamp(_playClock.Elapsed.TotalSeconds / _wav.Seconds, 0, 1);
                dl.AddLine(p + new Vector2(w * t, 0), p + new Vector2(w * t, h), EditorTheme.U32(EditorTheme.Selection), 2);
            }
        }
        if (!AudioManager.HasDevice)
            EditorTheme.Dim("No audio device (headless editors are muted).");
    }

    public void ToggleAudio()
    {
        if (_wav == null)
            return;
        if (_playing != null && _playing.IsPlaying())
            StopAudio();
        else
            PlayAudio();
    }

    private void PlayAudio()
    {
        if (_entry == null)
            return;
        try
        {
            _clip ??= "__editor_preview";
            AudioManager.Unload(_clip);
            AudioManager.Load(_clip, _entry.Path);
            _playing = AudioManager.Play(_clip, new PlayOptions { Channel = AudioChannel.Ui });
            _playClock = Stopwatch.StartNew();
        }
        catch (Exception ex) { _s.Notify($"Can't play {_entry.FileName}: {ex.Message}", EditorTheme.Err); }
    }

    private void StopAudio()
    {
        try
        {
            _playing?.Stop();
        }
        catch { }
        _playing = null;
        _playClock = null;
    }

    private void DrawText()
    {
        if (_lines == null || _toks == null)
            return;
        if (_jsonSummary != null)
            EditorTheme.Dim(_jsonSummary);
        ImGui.BeginChild("##json", new Vector2(0, MathF.Max(160, ImGui.GetContentRegionAvail().Y)), ImGuiChildFlags.Borders, ImGuiWindowFlags.HorizontalScrollbar);
        ImGui.PushFont(EditorTheme.Or(EditorTheme.MonoFont));
        float lh = ImGui.GetTextLineHeightWithSpacing();
        int digits = _lines.Length.ToString().Length;
        FeatureUi.Clipped(_lines.Length, lh, i =>
        {
            EditorTheme.Colored(EditorTheme.WithAlpha(EditorTheme.TextDim, 0.6f), (i + 1).ToString().PadLeft(digits));
            ImGui.SameLine(0, 10);
            var tl = _toks[i];
            if (tl.Count == 0)
                ImGui.TextUnformatted("");
            for (int k = 0; k < tl.Count; k++)
            {
                if (k > 0)
                    ImGui.SameLine(0, 0);
                EditorTheme.Colored(tl[k].Color, tl[k].Text);
            }
        });
        ImGui.PopFont();
        ImGui.EndChild();
    }
}
