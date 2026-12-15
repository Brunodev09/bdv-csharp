// [editor-save] Saving inspector edits of code-first games (and of a standard project's Play): docs/EDITOR.md "Saving inspector edits".
using System.Numerics;
using System.Text.Json.Nodes;

namespace BdvEngine.Editor;

/// <summary>Where Ctrl+S puts an edit.</summary>
public enum SaveTarget
{
    Auto, Code, Override, Skip
}

/// <summary>
/// The edits Ctrl+S has to save when the game is built in code. Every inspector edit (transform, material, light, component,
/// script field; while the game runs, too) is recorded with the game's value from before it. On save each one goes either
/// <b>into the code</b> — traced through its creation site to the one literal or constant that sets it, rewritten in place
/// (Roslyn: same notation, formatting and comments), shown as a diff first; the hot reload then proves it — or <b>into an
/// override</b> (<c>editor/overrides.json</c>, <see cref="AuthoringOverrides"/>) that the engine applies every time the game builds
/// that node, in the editor and in a plain run. The save is one undo step: Ctrl+Z restores the files (and survives the reload).
/// In a standard project's Play, Ctrl+S keeps the play edits in the edited scene instead.
/// </summary>
public sealed class EditLedger
{
    private readonly EditorShell S;
    internal EditLedger(EditorShell s) => S = s;

    public sealed class Pending
    {
        /// <summary>The node (null for a static member: <see cref="StaticType"/>).</summary>
        public SimObject? Node
        {
            get; init;
        }
        /// <summary>A static member of this type (the Objects panel's tunables).</summary>
        public Type? StaticType
        {
            get; init;
        }
        /// <summary>Member path relative to the node (<c>MeshComponent.Material.ColorLinear</c>).</summary>
        public string Member { get; init; } = "";
        internal MemberPath.Accessor Acc = null!;
        /// <summary>The value before the first edit this session.</summary>
        public object? Original
        {
            get; internal set;
        }
        internal object? Owner;
        internal string OwnerMember = "";
        internal long Seq;
        public SaveTarget Choice { get; set; } = SaveTarget.Auto;
        internal Task<JsonObject>? TraceTask;
        internal int TracedFor;
        public JsonObject? Trace
        {
            get; internal set;
        }
        /// <summary>How many objects the owner's line of code made (more than one: the code is shared by all of them).</summary>
        public int SiteCount { get; internal set; } = 1;
        public string? Why
        {
            get; internal set;
        }

        public object? Current
        {
            get
            {
                try
                {
                    return Acc.Get();
                }
                catch { return null; }
            }
        }
        /// <summary>The game's own value: from before an override, or before the first edit.</summary>
        public object? GameValue => StaticType != null ? (AuthoringOverrides.TryGetStaticOriginal(StaticType, Member, out var sg) ? sg : Original)
                                    : AuthoringOverrides.TryGetOriginal(Node!, Member, out var g) ? g : Original;
        public bool Traced => Trace?["found"]?.GetValue<bool>() == true;
        public bool CanOverride => AuthoringOverrides.Supports(Acc.Type) && Member != "Name";
        /// <summary>What Ctrl+S does with it: the chosen target, or the default (code when it traces to one line used once).</summary>
        public SaveTarget Effective => Choice != SaveTarget.Auto ? Choice
            : Traced && SiteCount <= 1 && (StaticType != null || !(Trace?["how"]?.ToString()?.Contains("declared default") ?? false)) ? SaveTarget.Code
            : CanOverride ? SaveTarget.Override : Traced ? SaveTarget.Code : SaveTarget.Skip;
        public string Label => Node != null ? $"{NodePaths.PathOf(Node)} · {Member}" : $"static {StaticType?.Name}.{Member}";
        /// <summary>Where it is saved as an override: the node's path, or <c>static:Type</c>.</summary>
        public string? Identity => Node != null ? AuthoringOverrides.IdentityPath(Node) : StaticType != null ? AuthoringOverrides.StaticPrefix + StaticType.FullName : null;
    }

    private readonly List<Pending> _pending = new();
    private long _seq;
    public IReadOnlyList<Pending> Items => _pending;
    public event Action? Changed;

    /// <summary>Recording is on: a code-first game or sketch (always running), or a standard project's Play.</summary>
    public bool Enabled => !S.NoProject && S.Three is not { Active: true } && (!S.Model.IsStandard || S.PlayState == EditorPlayState.Play);

    private string? _savedOverrides;
    /// <summary>The overrides in memory differ from the file (a revert or a removal waiting for Ctrl+S).</summary>
    public bool OverridesDirty => AuthoringOverrides.FilePath != null && AuthoringOverrides.Format(AuthoringOverrides.Entries) != (_savedOverrides ??= AuthoringOverrides.Format(AuthoringOverrides.Entries));
    public bool Dirty => _pending.Count > 0 || OverridesDirty;

    internal void MarkOverridesSaved() => _savedOverrides = AuthoringOverrides.Format(AuthoringOverrides.Entries);

    // ═════════════════════════════════════════════════════════════════════
    //  recording
    // ═════════════════════════════════════════════════════════════════════

    internal void OnChanged(IEditorCommand cmd, string kind)
    {
        if (!Enabled || cmd is not IValueEdit ve || cmd is SavedEditsCommand)
            return;
        bool any = false;
        foreach (var ch in ve.Changes)
        {
            // a static member (Objects panel): Key = (Type, member)
            if (ch.Node == null && ch.Target is Type st && ch.Member.Length > 0 && MemberCache.Statics(st).FirstOrDefault(m => m.Name == ch.Member) is { } sm)
            {
                var sp = _pending.FirstOrDefault(x => x.StaticType == st && x.Member == ch.Member);
                if (sp == null)
                {
                    sp = new Pending { StaticType = st, Member = ch.Member, Original = kind == "undo" ? ch.After : ch.Before, Seq = ++_seq };
                    sp.Acc = new MemberPath.Accessor { Get = () => sm.Get(null), Set = sm.CanWrite ? v => sm.Set(null, v) : null, Type = sm.Type, Label = $"{st.Name}.{sm.Name}" };
                    sp.Owner = st;
                    sp.OwnerMember = ch.Member;
                    _pending.Add(sp);
                }
                if (AuthoringOverrides.SameValue(sp.Current, sp.Original))
                    _pending.Remove(sp);
                else
                {
                    sp.Trace = null;
                    sp.TraceTask = null;
                }
                any = true;
                continue;
            }
            if (ch.Node is not { } node || node.IsFreed)
                continue;
            var canon = EditPaths.Canonical(S, node, ch.Target, ch.Member, ch.Path);
            if (canon is not { } c)
                continue;
            var p = _pending.FirstOrDefault(x => ReferenceEquals(x.Node, node) && x.Member == c.Path);
            if (p == null)
            {
                object? before = kind == "undo" ? ch.After : ch.Before;
                // a struct member typed by path (Transform.Position.Y): the whole struct as it was
                if (ch.Path != null && ch.Path != c.Path)
                    before = WithMember(c.Accessor.Get(), ch.Path[(c.Path.Length + 1)..], before);
                p = new Pending { Node = node, Member = c.Path, Acc = c.Accessor, Original = before, Seq = ++_seq };
                FindOwner(p);
                _pending.Add(p);
            }
            if (AuthoringOverrides.SameValue(p.Current, p.Original))
                _pending.Remove(p);
            else
            {
                p.Trace = null;
                p.TraceTask = null;
            }
            any = true;
        }
        if (any)
            Changed?.Invoke();
    }

    private static object? WithMember(object? whole, string member, object? value)
    {
        if (whole == null || member.Contains('.'))
            return whole;
        var box = whole;
        var m = MemberCache.For(box.GetType()).FirstOrDefault(x => string.Equals(x.Name, member, StringComparison.OrdinalIgnoreCase));
        if (m == null || !m.CanWrite)
            return whole;
        try
        {
            m.Set(box, value);
        }
        catch { return whole; }
        return box;
    }

    /// <summary>The object that holds the member, for tracing: the node itself for its transform, else the component, material
    /// or script the path walks to.</summary>
    private void FindOwner(Pending p)
    {
        if (p.Node == null)
            return;
        var segs = p.Member.Split('.');
        if (segs[0] == "Transform" || segs.Length == 1)
        {
            p.Owner = p.Node;
            p.OwnerMember = p.Member;
            return;
        }
        for (int cut = segs.Length - 1; cut >= 1; cut--)
        {
            object? o = null;
            try
            {
                o = MemberPath.Resolve(S, p.Node, string.Join('.', segs.Take(cut))).Get();
            }
            catch { }
            if (o != null && !o.GetType().IsValueType)
            {
                p.Owner = o;
                p.OwnerMember = string.Join('.', segs.Skip(cut));
                return;
            }
        }
        p.Owner = p.Node;
        p.OwnerMember = p.Member;
    }

    /// <summary>Forget everything pending (the run ended, or the user discarded).</summary>
    public void Clear()
    {
        _pending.Clear();
        Changed?.Invoke();
    }

    // ═════════════════════════════════════════════════════════════════════
    //  tracing
    // ═════════════════════════════════════════════════════════════════════

    /// <summary>Start (or refresh) the trace of every pending edit. Returns true when all are done.</summary>
    public bool TraceAll()
    {
        bool done = true;
        foreach (var p in _pending)
        {
            int key = HashCode.Combine(AuthoringOverrides.ToJsonSafe(p.Current)?.ToJsonString(), p.Member);
            if (p.Trace != null && p.TracedFor == key)
                continue;
            if (p.TraceTask == null || p.TracedFor != key)
            {
                p.TracedFor = key;
                p.Trace = null;
                var req = TraceRequest(p);
                if (req == null)
                {
                    p.Trace = new JsonObject { ["found"] = false, ["why"] = p.Why ?? "no creation site is recorded for it" };
                    continue;
                }
                CodeNav.Warm(S);
                p.TraceTask = CodeNav.Async(S, req);
            }
            if (p.TraceTask.IsCompleted)
            {
                p.Trace = p.TraceTask.Result;
                p.TraceTask = null;
                if (p.Trace["ok"]?.GetValue<bool>() == false)
                    p.Trace["found"] = false;
            }
            else
                done = false;
        }
        return done;
    }

    /// <summary>Block until every trace is in (HTTP API, "always apply").</summary>
    public void TraceAllNow(int timeoutMs = 60_000)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (!TraceAll() && sw.ElapsedMilliseconds < timeoutMs)
            foreach (var p in _pending)
                p.TraceTask?.Wait(200);
    }

    private JsonObject? TraceRequest(Pending p)
    {
        if (p.StaticType is { } stype)   // a static member: its declaration's initializer
        {
            var sk = KindOf(Nullable.GetUnderlyingType(p.Acc.Type) ?? p.Acc.Type, p.Member);
            if (sk == null)
            {
                p.Why = $"a {p.Acc.Type.Name} has no literal form to write into code";
                return null;
            }
            p.SiteCount = 1;
            return new JsonObject
            {
                ["cmd"] = "trace",
                ["owner"] = stype.Name,
                ["member"] = p.Member,
                ["kind"] = sk,
                ["frames"] = new JsonArray(),
                ["old"] = TraceValue(p.GameValue, sk, p.Member),
                ["new"] = TraceValue(p.Current, sk, p.Member),
                ["declaringType"] = stype.FullName?.Replace('+', '.'),
                ["field"] = p.Member,
            };
        }
        var owner = p.Owner ?? p.Node!;
        CreationSite? site = owner is SimObject so ? CreationSites.Of(so) : CreationSites.OfObject(owner);
        p.SiteCount = site?.Count ?? 1;
        var type = Nullable.GetUnderlyingType(p.Acc.Type) ?? p.Acc.Type;
        var leaf = p.OwnerMember.Split('.').Last();
        string? kind = KindOf(type, leaf);
        if (kind == null)
        {
            p.Why = $"a {type.Name} has no literal form to write into code";
            return null;
        }
        if (site == null && owner is not (NodeScript or IBehavior))
        {
            p.Why = $"where this {owner.GetType().Name} was made is not recorded";
            return null;
        }
        var req = new JsonObject
        {
            ["cmd"] = "trace",
            ["owner"] = owner.GetType().Name,
            ["member"] = p.OwnerMember,
            ["kind"] = kind,
            ["old"] = TraceValue(p.GameValue, kind, leaf),
            ["new"] = TraceValue(p.Current, kind, leaf),
            ["frames"] = new JsonArray((site?.Frames ?? Array.Empty<SiteFrame>()).Where(f => f.File != null)
                .Select(f => (JsonNode)new JsonObject { ["file"] = f.File, ["line"] = f.Line, ["method"] = f.Method }).ToArray()),
        };
        if (owner is Material && leaf is "Color" or "ColorLinear")
            req["aliases"] = new JsonArray("Color", "ColorLinear", "WithColor");
        // a script / behaviour field: its declaration's initializer is the fallback (every instance starts with it)
        if (owner is NodeScript or IBehavior || owner.GetType().Assembly != typeof(SimObject).Assembly)
        {
            req["declaringType"] = owner.GetType().FullName?.Replace('+', '.');
            req["field"] = leaf;
        }
        return req;
    }

    private static string? KindOf(Type t, string member)
    {
        if (t == typeof(float))
            return "float";
        if (t == typeof(double))
            return "double";
        if (t == typeof(int) || t == typeof(short) || t == typeof(byte))
            return "int";
        if (t == typeof(long))
            return "long";
        if (t == typeof(uint))
            return "uint";
        if (t == typeof(bool))
            return "bool";
        if (t == typeof(string))
            return "string";
        if (t.IsEnum)
            return "enum";
        if (t == typeof(Color))
            return "color";
        bool colorish = member.Contains("Color", StringComparison.OrdinalIgnoreCase) || member is "Emissive" or "Tint" or "SheenColor" or "SpecularColor";
        if ((t == typeof(Vector3) || t == typeof(Vector4)) && colorish)
            return "color";
        if (t == typeof(Vector2))
            return "vector2";
        if (t == typeof(Vector3))
            return "vector3";
        if (t == typeof(Vector4))
            return "vector4";
        return null;
    }

    private static float ToLinear(float c) => c <= 0.04045f ? c / 12.92f : MathF.Pow((c + 0.055f) / 1.055f, 2.4f);
    private static float ToSrgb(float c)
    {
        c = Math.Clamp(c, 0, 1);
        return c <= 0.0031308f ? c * 12.92f : 1.055f * MathF.Pow(c, 1 / 2.4f) - 0.055f;
    }

    private static JsonNode? TraceValue(object? v, string kind, string member)
    {
        if (kind == "color")
        {
            float[] lin, srgb;
            switch (v)
            {
                case Color c:
                    srgb = new[] { c.RFloat, c.GFloat, c.BFloat, c.AFloat };
                    lin = new[] { ToLinear(c.RFloat), ToLinear(c.GFloat), ToLinear(c.BFloat), c.AFloat };
                    break;
                case Vector4 v4:
                    lin = new[] { v4.X, v4.Y, v4.Z, v4.W };
                    srgb = new[] { ToSrgb(v4.X), ToSrgb(v4.Y), ToSrgb(v4.Z), v4.W };
                    break;
                case Vector3 v3:
                    lin = new[] { v3.X, v3.Y, v3.Z, 1f };
                    srgb = new[] { ToSrgb(v3.X), ToSrgb(v3.Y), ToSrgb(v3.Z), 1f };
                    break;
                default:
                    return null;
            }
            return new JsonObject { ["srgb"] = new JsonArray(srgb.Select(x => (JsonNode)Math.Round(x, 6)).ToArray()), ["linear"] = new JsonArray(lin.Select(x => (JsonNode)Math.Round(x, 6)).ToArray()) };
        }
        try
        {
            return AuthoringOverrides.ToJson(v);
        }
        catch { return null; }
    }

    // ═════════════════════════════════════════════════════════════════════
    //  saving
    // ═════════════════════════════════════════════════════════════════════

    /// <summary>The edits of one save, for undo (also across the reload a code change causes).</summary>
    public sealed class Journal
    {
        public List<(string File, string Before, string After)> Files { get; } = new();
        public string? OverridesBefore, OverridesAfter;
        public List<string> Lines { get; } = new();
        public JsonObject ToJson() => new()
        {
            ["files"] = new JsonArray(Files.Select(f => (JsonNode)new JsonObject { ["file"] = f.File, ["before"] = f.Before, ["after"] = f.After }).ToArray()),
            ["ovBefore"] = OverridesBefore,
            ["ovAfter"] = OverridesAfter,
            ["lines"] = new JsonArray(Lines.Select(l => (JsonNode)l).ToArray()),
        };
        public static Journal FromJson(JsonObject j)
        {
            var r = new Journal { OverridesBefore = j["ovBefore"]?.GetValue<string>(), OverridesAfter = j["ovAfter"]?.GetValue<string>() };
            foreach (var f in (j["files"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
                r.Files.Add((f["file"]!.GetValue<string>(), f["before"]!.GetValue<string>(), f["after"]!.GetValue<string>()));
            foreach (var l in (j["lines"] as JsonArray ?? new JsonArray()))
            if (l != null)
                r.Lines.Add(l.GetValue<string>());
            return r;
        }
    }

    /// <summary>The unified diff of what saving <paramref name="p"/> to code changes (empty when it doesn't trace).</summary>
    public string Diff(Pending p)
    {
        if (!p.Traced || p.Trace is not { } t)
            return "";
        var file = t["file"]!.ToString();
        int line = t["line"]?.GetValue<int>() ?? 0;
        var lineText = t["lineText"]?.ToString() ?? "";
        var oldText = t["oldText"]?.ToString() ?? "";
        var newText = t["newText"]?.ToString() ?? "";
        int col = (t["col"]?.GetValue<int>() ?? 1) - 1;
        string after = col >= 0 && col + oldText.Length <= lineText.Length && lineText.Substring(col, oldText.Length) == oldText
            ? lineText[..col] + newText + lineText[(col + oldText.Length)..] : lineText.Replace(oldText, newText);
        return $"--- {CreationSites.Relative(file, S.ProjectRoot)}:{line}\n- {lineText.Trim()}\n+ {after.Trim()}";
    }

    /// <summary>Save the pending edits (each by its <see cref="Pending.Effective"/> target, or <paramref name="force"/>) and the
    /// override changes. Returns a summary; null when there was nothing to save.</summary>
    public JsonObject? Commit(SaveTarget force = SaveTarget.Auto, Func<Pending, bool>? only = null)
    {
        if (S.PlayState == EditorPlayState.Play && S.Model.IsStandard)
            return CommitPlayEdits(only);
        TraceAllNow();
        var journal = new Journal();
        var saved = new List<Pending>();
        var verify = new JsonArray();
        var skipped = new JsonArray();
        var items = _pending.Where(p => only == null || only(p)).ToList();

        // ── into the code ──
        var toCode = items.Where(p => (force == SaveTarget.Auto ? p.Effective : force == SaveTarget.Code && p.Traced ? SaveTarget.Code : force == SaveTarget.Override && p.CanOverride ? SaveTarget.Override : p.Effective) == SaveTarget.Code && p.Traced).ToList();
        foreach (var group in toCode.GroupBy(p => p.Trace!["file"]!.ToString()))
        {
            var file = group.Key;
            var buffer = S.Source.Find(file);
            bool inBuffer = buffer != null && group.Any(p => p.Trace!["overlay"]?.GetValue<bool>() == true);
            string before = inBuffer ? buffer!.Text : File.ReadAllText(file);
            string text = before;
            var edits = group.Select(p => (P: p, Start: p.Trace!["start"]!.GetValue<int>(), Len: p.Trace["length"]!.GetValue<int>(),
                                          Old: p.Trace["oldText"]!.ToString(), New: p.Trace["newText"]!.ToString()))
                             .OrderByDescending(e => e.Start).ToList();
            int lastStart = int.MaxValue;
            foreach (var e in edits)
            {
                if (e.Start + e.Len > lastStart || e.Start + e.Len > text.Length || text.Substring(e.Start, e.Len) != e.Old)
                {
                    skipped.Add($"{e.P.Label}: {CreationSites.Relative(file, S.ProjectRoot)} changed since it was traced");
                    continue;
                }
                text = text[..e.Start] + e.New + text[(e.Start + e.Len)..];
                lastStart = e.Start;
                saved.Add(e.P);
                journal.Lines.Add($"{e.P.Member} → {CreationSites.Relative(file, S.ProjectRoot)}:{e.P.Trace!["line"]}  ({e.P.Trace["how"]})");
                verify.Add(new JsonObject
                {
                    ["node"] = e.P.Identity,
                    ["site"] = e.P.Node != null ? AuthoringOverrides.SiteOf(e.P.Node) : null,
                    ["member"] = e.P.Member,
                    ["expected"] = AuthoringOverrides.ToJsonSafe(e.P.Current),
                    ["file"] = file,
                    ["line"] = e.P.Trace["line"]?.GetValue<int>() ?? 0,
                });
            }
            if (text == before)
                continue;
            if (inBuffer)
            {
                var b = buffer!;
                b.Replace(new TextPos(0, 0), b.EndPos, text, "write-back");
                var disk = File.ReadAllText(file);
                S.Source.SaveBuffer(b);
                journal.Files.Add((file, disk, File.ReadAllText(file)));
            }
            else
            {
                File.WriteAllText(file, text);
                journal.Files.Add((file, before, text));
            }
        }

        // ── overrides ──
        var ovBefore = AuthoringOverrides.FilePath != null && File.Exists(AuthoringOverrides.FilePath) ? File.ReadAllText(AuthoringOverrides.FilePath) : "";
        var entries = AuthoringOverrides.Entries.Select(e => e.Clone()).ToList();
        bool ovChanged = OverridesDirty;
        foreach (var p in saved)
            foreach (var e in entries.Where(e => p.Node != null ? AuthoringOverrides.Matches(p.Node, e) : e.Node == p.Identity))
                if (e.Values.Remove(p.Member))
                    ovChanged = true;   // the code sets it now
        foreach (var p in items.Except(saved))
        {
            var target = force == SaveTarget.Override ? (p.CanOverride ? SaveTarget.Override : SaveTarget.Skip) : force == SaveTarget.Code ? (p.Traced ? SaveTarget.Code : SaveTarget.Skip) : p.Effective;
            if (target == SaveTarget.Code)
            {
                if (!p.Traced)
                    skipped.Add($"{p.Label}: {p.Trace?["why"] ?? "no line of code sets it"}");
                continue;
            }
            if (target != SaveTarget.Override || !p.CanOverride)
            {
                skipped.Add($"{p.Label}: {p.Why ?? p.Trace?["why"]?.ToString() ?? "not saved"}");
                continue;
            }
            var id = p.Identity;
            if (id == null)
            {
                skipped.Add($"{p.Label}: the node is not in the scene");
                continue;
            }
            var entry = entries.FirstOrDefault(e => p.Node != null ? AuthoringOverrides.Matches(p.Node, e) : e.Node == id);
            if (entry == null)
            {
                entry = new AuthoringOverrides.Entry { Node = id, Site = p.Node != null ? AuthoringOverrides.SiteOf(p.Node) : null };
                entries.Add(entry);
            }
            try
            {
                entry.Values[p.Member] = AuthoringOverrides.ToJson(p.Current);
            }
            catch (Exception ex) { skipped.Add($"{p.Label}: {ex.Message}"); continue; }
            if (p.Node != null)
                AuthoringOverrides.RememberOriginal(p.Node, entry, p.Member, p.GameValue);
            else
                AuthoringOverrides.RememberStaticOriginal(p.StaticType!, p.Member, p.GameValue);
            saved.Add(p);
            ovChanged = true;
            journal.Lines.Add($"{p.Label} → override ({CreationSites.Relative(AuthoringOverrides.FilePath ?? "editor/overrides.json", S.ProjectRoot)})");
        }
        if (ovChanged)
        {
            AuthoringOverrides.Replace(entries, rescan: false);
            // the node states keep pointing at the replaced entries: re-bind them to the new ones
            foreach (var p in saved)
            if (p.Node != null && AuthoringOverrides.EntryFor(p.Node) is { } ne && AuthoringOverrides.StateOf(p.Node) is { } st)
                st.Entry = ne;
            var after = AuthoringOverrides.Save() ?? "";
            MarkOverridesSaved();
            journal.OverridesBefore = ovBefore;
            journal.OverridesAfter = after;
        }
        foreach (var p in saved)
            _pending.Remove(p);
        if (journal.Files.Count == 0 && journal.OverridesBefore == null && skipped.Count == 0)
            return null;
        if (journal.Files.Count > 0 || journal.OverridesBefore != null)
        {
            var cmd = new SavedEditsCommand(this, journal);
            S.Undo.Push(cmd, execute: false);
            if (journal.Files.Count > 0 && S.Host?.Store is { } store)
            {
                // the reload this causes: keep the save on the undo stack, and check that the code now gives the edited values
                var list = store.TryGetValue(JournalKey, out var js) ? JsonNode.Parse(js) as JsonArray ?? new JsonArray() : new JsonArray();
                list.Add(journal.ToJson());
                store[JournalKey] = list.ToJsonString();
                store[VerifyKey] = verify.ToJsonString();
            }
        }
        Changed?.Invoke();
        var summary = new JsonObject
        {
            ["code"] = new JsonArray(journal.Files.Select(f => (JsonNode)CreationSites.Relative(f.File, S.ProjectRoot)).ToArray()),
            ["overrides"] = journal.OverridesBefore != null ? CreationSites.Relative(AuthoringOverrides.FilePath!, S.ProjectRoot) : null,
            ["lines"] = new JsonArray(journal.Lines.Select(l => (JsonNode)l).ToArray()),
            ["skipped"] = skipped,
            ["pending"] = _pending.Count,
            ["reload"] = journal.Files.Count > 0,
        };
        int nCode = toCode.Count(saved.Contains), nOv = saved.Count - nCode;
        S.Notify($"Saved {(nCode > 0 ? $"{nCode} edit(s) to code ({string.Join(", ", journal.Files.Select(f => Path.GetFileName(f.File)))}) — reloading to check" : "")}{(nCode > 0 && nOv > 0 ? ", " : "")}{(nOv > 0 ? $"{nOv} as override(s)" : "")}{(nCode + nOv == 0 && journal.OverridesBefore != null ? "the overrides" : "")}{(skipped.Count > 0 ? $"; {skipped.Count} not saved (see Saved Edits)" : "")}",
            skipped.Count > 0 ? EditorTheme.Warn : EditorTheme.Ok);
        LastSave = summary;
        return summary;
    }

    public JsonObject? LastSave
    {
        get; private set;
    }

    /// <summary>Standard project, Play: keep the play edits in the edited scene (same node paths) and save it.</summary>
    private JsonObject? CommitPlayEdits(Func<Pending, bool>? only)
    {
        var play = S._play;
        var tree = S.World.Scene.Tree;
        if (play == null || tree.CurrentScene is not { } running)
            return null;
        var kept = new JsonArray();
        var skipped = new JsonArray();
        var cmds = new List<IEditorCommand>();
        foreach (var p in _pending.Where(p => (only == null || only(p)) && p.Node != null).ToList())
        {
            var rel = RelativePath(running, p.Node!);
            var target = rel == null ? null : rel.Length == 0 ? play.EditScene : FindRelative(play.EditScene, rel);
            if (target == null)
            {
                skipped.Add($"{p.Label}: the node is not in the edited scene (made while playing)");
                continue;
            }
            try
            {
                var acc = MemberPath.Resolve(S, target, p.Member);
                if (acc.Set == null)
                {
                    skipped.Add($"{p.Label}: read-only");
                    continue;
                }
                var old = acc.Get();
                var val = p.Current;
                cmds.Add(new SetValueCommand($"Keep {p.Member}", acc.Set, old, val) { Node = target });
                kept.Add($"{rel}/{p.Member}");
                _pending.Remove(p);
            }
            catch (Exception e) { skipped.Add($"{p.Label}: {e.Message}"); }
        }
        if (cmds.Count > 0)
        {
            var cmd = new CompositeCommand($"Keep {cmds.Count} play edit(s)", cmds);
            cmd.Do();
            play.EditUndo.Push(cmd, execute: false);
            SceneFiles.MarkDirty(play.EditScene);
            try
            {
                SceneFiles.Save(play.EditScene, null);
            }
            catch (Exception e) { skipped.Add($"saving the scene: {e.Message}"); }
        }
        S.Notify($"Kept {kept.Count} play edit(s) in {play.EditScene.SceneFilePath} and saved it{(skipped.Count > 0 ? $"; {skipped.Count} not kept" : "")}", skipped.Count > 0 ? EditorTheme.Warn : EditorTheme.Ok);
        Changed?.Invoke();
        return LastSave = new JsonObject { ["kept"] = kept, ["skipped"] = skipped, ["scene"] = play.EditScene.SceneFilePath };
    }

    private static string? RelativePath(SimObject root, SimObject n)
    {
        var segs = new List<string>();
        for (var c = n; c != null; c = c.Parent)
        {
            if (ReferenceEquals(c, root))
            {
                segs.Reverse();
                return string.Join('/', segs);
            }
            segs.Add(NodePaths.Segment(c));
        }
        return null;
    }

    private static SimObject? FindRelative(SimObject root, string rel)
    {
        var cur = root;
        foreach (var raw in rel.Split('/'))
        {
            int k = 0;
            var name = raw;
            int hash = raw.LastIndexOf('#');
            if (hash > 0 && int.TryParse(raw[(hash + 1)..], out var kk))
            {
                k = kk;
                name = raw[..hash];
            }
            name = name.Replace("%2F", "/").Replace("%23", "#").Replace("%25", "%");
            SimObject? next = null;
            int seen = 0;
            foreach (var c in cur.Children)
            if (c.Name == name && seen++ == k)
            {
                next = c;
                break;
            }
            if (next == null)
                return null;
            cur = next;
        }
        return cur;
    }

    // ═════════════════════════════════════════════════════════════════════
    //  overrides: revert / remove (undoable; Ctrl+S writes the file)
    // ═════════════════════════════════════════════════════════════════════

    public bool IsOverridden(SimObject node, string member) => AuthoringOverrides.EntryFor(node)?.Values.ContainsKey(member) == true;

    /// <summary>Drop a saved value from the overrides (all of the node's with <paramref name="member"/> null): the game's
    /// value comes back now; Ctrl+S writes the file. Undoable.</summary>
    public bool RevertOverride(SimObject node, string? member)
    {
        var entry = AuthoringOverrides.EntryFor(node);
        if (entry == null)
            return false;
        var members = member != null ? (entry.Values.ContainsKey(member) ? new List<string> { member } : new()) : entry.Values.Keys.ToList();
        if (members.Count == 0)
            return false;
        S.Undo.Push(new OverrideEditCommand(this, node, entry.Node, members, remove: true));
        return true;
    }

    /// <summary>Drop a static member's override: the game's value comes back now (when it is known). Undoable.</summary>
    public bool RevertStatic(Type t, string member)
    {
        var path = AuthoringOverrides.StaticPrefix + t.FullName;
        var e = AuthoringOverrides.Entries.FirstOrDefault(x => x.Node == path);
        if (e == null || !e.Values.ContainsKey(member))
            return false;
        S.Undo.Push(new OverrideEditCommand(this, null, path, new List<string> { member }, remove: true) { StaticType = t });
        return true;
    }

    /// <summary>Remove a whole entry by its node path (an orphan whose node no longer exists, or any). Undoable.</summary>
    public bool RemoveEntry(string nodePath)
    {
        var e = AuthoringOverrides.Entries.FirstOrDefault(x => x.Node == nodePath);
        if (e == null)
            return false;
        var node = AuthoringOverrides.Find(S.World, e);
        S.Undo.Push(new OverrideEditCommand(this, node, e.Node, e.Values.Keys.ToList(), remove: true));
        return true;
    }

    internal void NotifyChanged() => Changed?.Invoke();

    // ═════════════════════════════════════════════════════════════════════
    //  across hot reloads
    // ═════════════════════════════════════════════════════════════════════

    private string PendingKey => "edits:" + S.ProjectRoot;
    private string JournalKey => "editjournal:" + S.ProjectRoot;
    private string VerifyKey => "editverify:" + S.ProjectRoot;

    /// <summary>Unsaved inspector edits go into the host before the program restarts (and come back after it).</summary>
    internal void StashForReload()
    {
        if (S.Host?.Store is not { } store || !Enabled)
            return;
        var arr = new JsonArray();
        foreach (var p in _pending)
        {
            var id = p.Identity;
            if (id == null || !AuthoringOverrides.Supports(p.Acc.Type))
                continue;
            try
            {
                arr.Add(new JsonObject { ["node"] = id, ["site"] = p.Node != null ? AuthoringOverrides.SiteOf(p.Node) : null, ["member"] = p.Member, ["original"] = AuthoringOverrides.ToJson(p.Original), ["current"] = AuthoringOverrides.ToJson(p.Current), ["choice"] = p.Choice.ToString() });
            }
            catch { }
        }
        if (arr.Count > 0)
            store[PendingKey] = arr.ToJsonString();
        else
            store.Remove(PendingKey);
    }

    private JsonArray? _restore, _verify;
    private double _restoreUntil;
    private readonly System.Diagnostics.Stopwatch _clock = System.Diagnostics.Stopwatch.StartNew();
    public JsonArray VerifyResults { get; } = new();

    /// <summary>Once per editor frame: bring unsaved edits back after a reload, check that saved-to-code values came out of the
    /// rebuilt game, and put the saves back on the undo stack.</summary>
    internal void Update()
    {
        if (S.Host?.Store is { } store && !_loaded)
        {
            _loaded = true;
            if (store.Remove(PendingKey, out var pj))
                _restore = JsonNode.Parse(pj) as JsonArray;
            if (store.Remove(VerifyKey, out var vj))
                _verify = JsonNode.Parse(vj) as JsonArray;
            if (store.Remove(JournalKey, out var jj) && JsonNode.Parse(jj) is JsonArray journals)
                foreach (var j in journals.OfType<JsonObject>())
                {
                    var cmd = new SavedEditsCommand(this, Journal.FromJson(j));
                    if (j["undone"]?.GetValue<bool>() == true)
                        S.Undo.PushUndone(cmd);   // Ctrl+Y saves it again
                    else
                        S.Undo.Push(cmd, execute: false);
                }
            _restoreUntil = _clock.Elapsed.TotalSeconds + 60;
            MarkOverridesSaved();
        }
        if ((_restore == null || _restore.Count == 0) && (_verify == null || _verify.Count == 0))
            return;
        if (_clock.Elapsed.TotalSeconds > _restoreUntil)
        {
            foreach (var v in _verify ?? new JsonArray())
                if (v is JsonObject vo)
                    VerifyResults.Add(new JsonObject { ["node"] = vo["node"]?.DeepClone(), ["member"] = vo["member"]?.DeepClone(), ["ok"] = false, ["why"] = "the node was not built again after the reload" });
            if (_verify is { Count: > 0 })
                S.Notify($"Couldn't check {_verify.Count} saved value(s): their node did not come back after the reload", EditorTheme.Warn);
            _restore = null;
            _verify = null;
            return;
        }
        if (S.Frame % 10 != 0)
            return;
        for (int i = (_restore?.Count ?? 0) - 1; i >= 0; i--)
        {
            var r = _restore![i]!.AsObject();
            var e = new AuthoringOverrides.Entry { Node = r["node"]!.GetValue<string>(), Site = r["site"]?.GetValue<string>() };
            if (e.IsStatic)
            {
                _restore.RemoveAt(i);
                if (AuthoringOverrides.FindStaticType(e.Node[AuthoringOverrides.StaticPrefix.Length..]) is not { } stt)
                    continue;
                var mem = r["member"]!.GetValue<string>();
                if (MemberCache.Statics(stt).FirstOrDefault(m => m.Name == mem) is not { CanWrite: true } smd)
                    continue;
                try
                {
                    smd.Set(null, AuthoringOverrides.FromJson(r["current"], smd.Type));
                    var sp = new Pending { StaticType = stt, Member = mem, Original = AuthoringOverrides.FromJson(r["original"], smd.Type), Seq = ++_seq };
                    sp.Acc = new MemberPath.Accessor { Get = () => smd.Get(null), Set = v => smd.Set(null, v), Type = smd.Type, Label = $"{stt.Name}.{mem}" };
                    sp.Owner = stt;
                    sp.OwnerMember = mem;
                    if (!AuthoringOverrides.SameValue(sp.Current, sp.Original))
                        _pending.Add(sp);
                }
                catch { }
                if (_restore.Count == 0)
                    Changed?.Invoke();
                continue;
            }
            var node = AuthoringOverrides.Find(S.World, e);
            if (node == null)
                continue;
            _restore.RemoveAt(i);
            try
            {
                var member = r["member"]!.GetValue<string>();
                var acc = MemberPath.Resolve(S, node, member);
                if (acc.Set == null)
                    continue;
                var cur = AuthoringOverrides.FromJson(r["current"], acc.Type);
                acc.Set(cur);
                var p = new Pending { Node = node, Member = member, Acc = acc, Original = AuthoringOverrides.FromJson(r["original"], acc.Type), Seq = ++_seq };
                if (Enum.TryParse<SaveTarget>(r["choice"]?.GetValue<string>(), out var ch))
                    p.Choice = ch;
                FindOwner(p);
                if (!AuthoringOverrides.SameValue(p.Current, p.Original))
                    _pending.Add(p);
            }
            catch { }
            if (_restore.Count == 0)
            {
                S.Notify($"Kept your unsaved inspector edits across the reload ({_pending.Count})", EditorTheme.Accent);
                Changed?.Invoke();
            }
        }
        for (int i = (_verify?.Count ?? 0) - 1; i >= 0; i--)
        {
            var v = _verify![i]!.AsObject();
            var e = new AuthoringOverrides.Entry { Node = v["node"]?.GetValue<string>() ?? "", Site = v["site"]?.GetValue<string>() };
            var member = v["member"]!.GetValue<string>();
            object? got = null;
            string? err = null;
            SimObject? node = null;
            string what;
            if (e.IsStatic)
            {
                var stt = AuthoringOverrides.FindStaticType(e.Node[AuthoringOverrides.StaticPrefix.Length..]);
                _verify.RemoveAt(i);
                try
                {
                    got = stt != null ? MemberCache.Statics(stt).First(m => m.Name == member).Get(null) : throw new TypeLoadException(e.Node);
                }
                catch (Exception ex) { err = ex.Message; }
                what = $"{stt?.Name}.{member}";
            }
            else
            {
                node = AuthoringOverrides.Find(S.World, e);
                if (node == null)
                    continue;
                _verify.RemoveAt(i);
                try
                {
                    got = MemberPath.Resolve(S, node, member).Get();
                }
                catch (Exception ex) { err = ex.Message; }
                what = $"{node.Name}.{member}";
            }
            var gotJson = AuthoringOverrides.ToJsonSafe(got);
            bool ok = err == null && Close(gotJson, v["expected"]);
            VerifyResults.Add(new JsonObject { ["node"] = e.Node, ["member"] = member, ["ok"] = ok, ["expected"] = v["expected"]?.DeepClone(), ["got"] = gotJson, ["file"] = v["file"]?.DeepClone(), ["line"] = v["line"]?.DeepClone() });
            var where = $"{CreationSites.Relative(v["file"]?.GetValue<string>() ?? "", S.ProjectRoot)}:{v["line"]}";
            if (ok)
                S.Notify($"{Icons.Check} Checked after the reload: {where} now gives {what} = {gotJson?.ToJsonString()}", EditorTheme.Ok);
            else
                S.Notify($"{Icons.Warning} After the reload {what} is {gotJson?.ToJsonString() ?? err}, not {v["expected"]?.ToJsonString()}: something else sets it too (save it as an override instead)", EditorTheme.Warn);
        }
    }
    private bool _loaded;

    private static bool Close(JsonNode? a, JsonNode? b)
    {
        if (a == null || b == null)
            return a == null && b == null;
        if (a is JsonArray aa && b is JsonArray ba)
            return aa.Count == ba.Count && aa.Zip(ba).All(p => Close(p.First, p.Second));
        if (a is JsonValue av && b is JsonValue bv && av.TryGetValue<double>(out var x) && bv.TryGetValue<double>(out var y))
            return Math.Abs(x - y) <= 1e-3 * Math.Max(1, Math.Abs(y));
        if (a is JsonValue sa && b is JsonValue sb && sa.ToString().StartsWith('#') && sb.ToString().StartsWith('#'))
        {
            // colours: within 2/255 per channel (sRGB hex rounding)
            var ca = MemberPath.ParseColor(sa.ToString());
            var cb = MemberPath.ParseColor(sb.ToString());
            return Math.Abs(ca.R - cb.R) <= 2 && Math.Abs(ca.G - cb.G) <= 2 && Math.Abs(ca.B - cb.B) <= 2;
        }
        return JsonNode.DeepEquals(a, b);
    }

    // ═════════════════════════════════════════════════════════════════════
    //  the save as an undo step
    // ═════════════════════════════════════════════════════════════════════

    internal void UndoJournal(Journal j, bool undo)
    {
        foreach (var (file, before, after) in j.Files)
        {
            var want = undo ? before : after;
            var expect = undo ? after : before;
            try
            {
                var cur = File.Exists(file) ? File.ReadAllText(file) : "";
                if (cur != expect && cur != want)
                {
                    S.Notify($"{Path.GetFileName(file)} changed since the save: not touched", EditorTheme.Warn);
                    continue;
                }
                if (S.Source.Find(file) is { } b)
                {
                    b.ReloadFromDisk(want);
                    b.Save();
                    S.Source.Intel.DropOverlay(b);
                }
                else
                    File.WriteAllText(file, want);
            }
            catch (Exception e) { S.Notify($"Can't restore {Path.GetFileName(file)}: {e.Message}", EditorTheme.Err); }
        }
        if (j.OverridesBefore != null && AuthoringOverrides.FilePath is { } of)
        {
            var text = undo ? j.OverridesBefore : j.OverridesAfter ?? "";
            try
            {
                if (text.Length == 0)
                {
                    if (File.Exists(of))
                        File.Delete(of);
                }
                else
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(of)!);
                    File.WriteAllText(of, text);
                }
                AuthoringOverrides.Replace(text.Length == 0 ? new List<AuthoringOverrides.Entry>() : AuthoringOverrides.Parse(text), rescan: true);
                AuthoringOverrides.Pump(S.World);
                MarkOverridesSaved();
            }
            catch (Exception e) { S.Notify($"Can't restore the overrides: {e.Message}", EditorTheme.Err); }
        }
        if (j.Files.Count > 0 && S.Host?.Store is { } store)
        {
            // the reload: the step stays on the undo stack (as undone or redone)
            var jo = j.ToJson();
            if (undo)
                jo["undone"] = true;
            store[JournalKey] = new JsonArray(jo).ToJsonString();
        }
        Changed?.Invoke();
    }
}

/// <summary>A Ctrl+S of inspector edits: undo puts the files (code and overrides) back as they were.</summary>
internal sealed class SavedEditsCommand : IEditorCommand, IValueEdit
{
    private readonly EditLedger _ledger;
    private readonly EditLedger.Journal _j;
    public SavedEditsCommand(EditLedger ledger, EditLedger.Journal j)
    {
        _ledger = ledger;
        _j = j;
    }
    public string Label => _j.Files.Count > 0 ? $"Save to code ({string.Join(", ", _j.Files.Select(f => Path.GetFileName(f.File)))})" : "Save overrides";
    public void Do() => _ledger.UndoJournal(_j, undo: false);
    public void Undo() => _ledger.UndoJournal(_j, undo: true);
    public IEnumerable<ValueChange> Changes => Array.Empty<ValueChange>();
}

/// <summary>Removing saved values from the overrides (Revert / Revert all / remove an orphan), or putting them back.</summary>
internal sealed class OverrideEditCommand : IEditorCommand
{
    private readonly EditLedger _ledger;
    private readonly SimObject? _node;
    private readonly string _path;
    private readonly List<string> _members;
    private readonly Dictionary<string, JsonNode?> _values = new();
    private readonly string? _site;
    private readonly Dictionary<string, object?> _game = new();
    public string Label
    {
        get;
    }
    public SimObject? Node => _node;
    /// <summary>A static member's entry: the game's value is put back through the type.</summary>
    public Type? StaticType
    {
        get; init;
    }

    public OverrideEditCommand(EditLedger ledger, SimObject? node, string path, List<string> members, bool remove)
    {
        _ledger = ledger;
        _node = node;
        _path = path;
        _members = members;
        var e = AuthoringOverrides.Entries.First(x => x.Node == path);
        _site = e.Site;
        foreach (var m in members)
            _values[m] = e.Values.TryGetValue(m, out var v) ? v?.DeepClone() : null;
        if (node != null)
        foreach (var m in members)
        if (AuthoringOverrides.TryGetOriginal(node, m, out var g))
            _game[m] = g;
        Label = members.Count == 1 ? $"Revert {members[0]}" : $"Revert {members.Count} overrides of {path}";
    }

    public void Do()
    {
        var entries = AuthoringOverrides.Entries.Select(x => x.Clone()).ToList();
        var e = entries.FirstOrDefault(x => x.Node == _path);
        if (e != null)
        foreach (var m in _members)
            e.Values.Remove(m);
        AuthoringOverrides.Replace(entries, rescan: false);
        if (StaticType is { } st)
            foreach (var m in _members)
                if (AuthoringOverrides.TryGetStaticOriginal(st, m, out var g) && MemberCache.Statics(st).FirstOrDefault(x => x.Name == m) is { CanWrite: true } sd)
                {
                    try
                    {
                        sd.Set(null, g);
                    }
                    catch { }
                    AuthoringOverrides.ForgetStaticOriginal(st, m);
                }
        if (_node != null)
            foreach (var m in _members)
            {
                if (!_game.TryGetValue(m, out var g))
                    continue;
                try
                {
                    MemberPath.Resolve(null, _node, m).Set?.Invoke(g);
                }
                catch { }
                AuthoringOverrides.ForgetOriginal(_node, m);
            }
        _ledger.NotifyChanged();
    }

    public void Undo()
    {
        var entries = AuthoringOverrides.Entries.Select(x => x.Clone()).ToList();
        var e = entries.FirstOrDefault(x => x.Node == _path);
        if (e == null)
        {
            e = new AuthoringOverrides.Entry { Node = _path, Site = _site };
            entries.Add(e);
        }
        foreach (var (m, v) in _values)
            e.Values[m] = v?.DeepClone();
        AuthoringOverrides.Replace(entries, rescan: true);
        if (_node != null)
        foreach (var (m, g) in _game)
            AuthoringOverrides.RememberOriginal(_node, e, m, g);
        _ledger.NotifyChanged();
    }
}
