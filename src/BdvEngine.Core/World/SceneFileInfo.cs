using System.Text.Json.Nodes;

namespace BdvEngine;

/// <summary>Scene-file bookkeeping on a scene root or an instance root (<see cref="SimObject.SceneInfo"/>).</summary>
public sealed class SceneFileInfo
{
    /// <summary>The <c>res://</c> (or relative) path of the scene file.</summary>
    public string? Path
    {
        get; internal set;
    }
    /// <summary>True for a scene instanced inside another scene (a <c>"scene"</c> node); false for a scene loaded on its own.</summary>
    public bool IsInstance
    {
        get; internal set;
    }
    /// <summary>The file named its root (<c>"name"</c>); otherwise the root is the classic <c>scene:&lt;file&gt;</c> container.</summary>
    public bool ExplicitName
    {
        get; internal set;
    }
    /// <summary>The file's <c>"environment"</c> was a preset path (written back as that path).</summary>
    public string? EnvironmentPath
    {
        get; internal set;
    }
    /// <summary>The file had an inline <c>"environment"</c> object.</summary>
    public bool InlineEnvironment
    {
        get; internal set;
    }
    /// <summary>For an instance: the instance node as it was read (its overrides) — informational; a save recomputes overrides by diff.</summary>
    public JsonObject? LoadedInstanceJson
    {
        get; internal set;
    }
    /// <summary>Unsaved edits (set by <see cref="SceneFiles.MarkDirty"/>; cleared by <see cref="SceneFiles.Save"/>).</summary>
    public bool Dirty
    {
        get; internal set;
    }
    /// <summary>File connections waiting for the scene to enter the tree (absolute paths); saved as they are.</summary>
    public List<ConnectionRecord> PendingConnections { get; } = new();
}

/// <summary>One persistent connection as a scene file stores it (paths relative to the scene root).</summary>
public sealed class ConnectionRecord
{
    public required string From
    {
        get; init;
    }
    public required string Signal
    {
        get; init;
    }
    public required string To
    {
        get; init;
    }
    public required string Method
    {
        get; init;
    }
    public ConnectFlags Flags
    {
        get; init;
    }
    public JsonArray? Binds
    {
        get; init;
    }

    public override string ToString() => $"{From}.{Signal} → {To}::{Method}";

    public JsonObject ToJson()
    {
        var o = new JsonObject { ["from"] = From, ["signal"] = Signal, ["to"] = To, ["method"] = Method };
        var flags = new JsonArray();
        if ((Flags & ConnectFlags.Deferred) != 0)
            flags.Add("deferred");
        if ((Flags & ConnectFlags.OneShot) != 0)
            flags.Add("oneShot");
        if (flags.Count > 0)
            o["flags"] = flags;
        if (Binds is { Count: > 0 })
            o["binds"] = Binds.DeepClone();
        return o;
    }

    public static ConnectionRecord? FromJson(JsonObject o)
    {
        string? from = JsonNum.Str(o["from"]), sig = JsonNum.Str(o["signal"]), to = JsonNum.Str(o["to"]), method = JsonNum.Str(o["method"]);
        if (from == null || sig == null || to == null || method == null)
            return null;
        var flags = ConnectFlags.None;
        if (o["flags"] is JsonArray fa)
            foreach (var f in fa)
                switch (JsonNum.Str(f)?.ToLowerInvariant())
                {
                    case "deferred":
                        flags |= ConnectFlags.Deferred;
                        break;
                    case "oneshot":
                    case "one_shot":
                        flags |= ConnectFlags.OneShot;
                        break;
                }
        return new ConnectionRecord { From = from, Signal = sig, To = to, Method = method, Flags = flags, Binds = o["binds"] as JsonArray };
    }

    /// <summary>Connect it in the tree under <paramref name="root"/> (persistent, owned by that scene).</summary>
    public SignalConnection? Wire(SimObject root)
    {
        var from = root.GetNodeOrNull(From);
        var to = root.GetNodeOrNull(To);
        if (from == null || to == null)
        {
            Console.Error.WriteLine($"[scene] {root.Name}: connection {this}: node '{(from == null ? From : To)}' not found.");
            return null;
        }
        try
        {
            object?[]? binds = Binds?.Select(b => b == null ? null : (object?)(b is JsonValue v && v.TryGetValue<string>(out var s) ? s : JsonNum.D(b))).ToArray();
            var c = Signals.Connect(from, Signal, to, Method, Flags | ConnectFlags.Persist, binds);
            c.OwnerScene = root;
            return c;
        }
        catch (Exception e)
        {
            Console.Error.WriteLine($"[scene] {root.Name}: connection {this}: {e.Message}");
            return null;
        }
    }
}
