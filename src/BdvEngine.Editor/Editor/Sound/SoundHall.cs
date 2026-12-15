using System.Numerics;
using System.Reflection;

namespace BdvEngine.Editor;

/// <summary>What a Sound Hall entry is: a one-shot, a loop, a music track or an ambience bed.</summary>
public enum SoundKind
{
    Sfx, Loop, Music, Ambience
}

/// <summary>One sound the editor's Sound Hall lists.</summary>
public sealed class SoundHallEntry
{
    /// <summary>What the source plays (an SFX id, a clip name, a track id…).</summary>
    public required string Id
    {
        get; init;
    }
    /// <summary>The board heading it sits under ("Combat", "UI", "Creatures"…).</summary>
    public string Group { get; init; } = "Sounds";
    public string? Description
    {
        get; init;
    }
    public SoundKind Kind { get; init; } = SoundKind.Sfx;
    /// <summary>How many takes / variations it has (each one renders separately).</summary>
    public int Variants { get; init; } = 1;
    /// <summary>The mix bus it plays on (shown on its card).</summary>
    public string? Bus
    {
        get; init;
    }
    /// <summary>Can be played at a spot of the listener pad (false for UI / stingers).</summary>
    public bool Positional { get; init; } = true;
    /// <summary>One more line for the detail pane (gain, voice cap, priority, reach…).</summary>
    public string? Details
    {
        get; init;
    }
    /// <summary>The C# line that plays it in the game (copied by the card's menu).</summary>
    public string? Snippet
    {
        get; init;
    }
    /// <summary>The source's own data for this entry.</summary>
    public object? Tag
    {
        get; init;
    }
}

/// <summary>What a sound at a spot of the listener pad gets (for the pad's heat map and readout).</summary>
public readonly record struct SoundHallSpatial(float Gain, float Pan, float LowPassHz = 0, float Reverb = 0, float Distance = 0);

/// <summary>A volume slider of the Sound Hall's mix row.</summary>
public sealed record SoundHallBus(string Name, Func<float> Get, Action<float> Set, float Max = 1.5f);

/// <summary>
/// A project's sounds for the editor's <b>Sound Hall</b> (View ▸ Sound Hall): a card per sound with its waveform and
/// loudness, music / ambience toggles, the mix, a listener pad for positional playback, a live view of the output and
/// an offline audit. Implement it in the game (next to its <see cref="IEditorExtension"/>, with a parameterless
/// constructor; the editor finds it in the game's assembly). Without one the hall lists the clips loaded into
/// <see cref="AudioManager"/> and the project's .wav files. Every member runs on the main thread.
/// </summary>
public interface ISoundHallSource
{
    /// <summary>Shown at the top of the hall ("Netherreign — 142 synthesized sounds").</summary>
    string Title
    {
        get;
    }

    /// <summary>Every sound, in board order (the hall groups them by <see cref="SoundHallEntry.Group"/>).</summary>
    IReadOnlyList<SoundHallEntry> Entries();

    /// <summary>Play one take now. <paramref name="variant"/>: 0…Variants−1, or −1 = pick a take the way the game does
    /// (a card click). <paramref name="at"/>: metres from the listener on the pad (x right, y down = toward the camera /
    /// behind), null = centred. Returns false when it can't (no audio device…).</summary>
    bool Play(SoundHallEntry e, int variant, Vector2? at);

    /// <summary>Loops, music and ambience: start or stop. Returns whether it plays now.</summary>
    bool Toggle(SoundHallEntry e) => false;

    /// <summary>Start / stop a loop at a pad spot (metres, as in <see cref="Play"/>); the default ignores the spot.</summary>
    bool Toggle(SoundHallEntry e, Vector2? at) => Toggle(e);

    bool IsPlaying(SoundHallEntry e) => false;

    void StopAll();

    /// <summary>The samples of one take, rendered offline (no audio device needed) for the waveform, spectrogram,
    /// loudness and the audit. <paramref name="maxSeconds"/> caps music / ambience renders. Null: not available.</summary>
    Sound? Render(SoundHallEntry e, int variant, float maxSeconds);

    /// <summary>Called when the hall opens on this source (wake the audio, put the listener at the pad's centre…).</summary>
    void Prepare()
    {
    }

    /// <summary>What a sound at pad spot (x, y) metres gets; null: the pad shows no heat map.</summary>
    SoundHallSpatial? Spatial(SoundHallEntry e, float x, float y) => null;

    /// <summary>Half the listener pad's width in metres.</summary>
    float PadRange => 40f;

    /// <summary>The mix row's sliders; null: the engine buses (master, sfx, music, ambience, ui).</summary>
    IReadOnlyList<SoundHallBus>? Buses => null;

    /// <summary>One status line under the title (voices, music, ambience, renders pending…).</summary>
    string? Status => null;

    /// <summary>The latest <paramref name="dst"/>.Length samples (mono) of the game's own final mix, for the Live output
    /// spectrum — for games that mix outside <see cref="AudioManager"/> (e.g. a <c>BdvEngine.WebAudio</c> graph). Returns
    /// the sample rate, or 0 to use the engine's tap (<see cref="AudioManager.ReadOutput"/>).</summary>
    int ReadOutput(Span<float> dst) => 0;
}

// A source that also implements IDisposable is disposed when its run ends (a hot reload, a project switch): close
// live audio contexts / worker threads there, or they keep the run's code loaded.

/// <summary>Finding the Sound Hall sources of a run.</summary>
public static class SoundHall
{
    /// <summary>The game's sources (any <see cref="ISoundHallSource"/> in its assemblies), then the built-in ones.</summary>
    internal static List<ISoundHallSource> Discover(EditorShell s)
    {
        var result = new List<ISoundHallSource>();
        var asms = new List<Assembly>();
        void Add(Assembly? a)
        {
            if (a != null && a != typeof(SimObject).Assembly && !asms.Contains(a))
                asms.Add(a);
        }
        Add(s.Game.GameAssembly);
        Add(Assembly.GetEntryAssembly());
        foreach (var t in ClassDB.ScriptTypes)
            Add(t.Assembly);
        foreach (var a in asms)
        {
            Type[] types;
            try
            {
                types = a.GetTypes();
            }
            catch (ReflectionTypeLoadException e) { types = e.Types.Where(t => t != null).ToArray()!; }
            foreach (var t in types.Where(t => !t.IsAbstract && !t.IsInterface && typeof(ISoundHallSource).IsAssignableFrom(t)
                                               && t.GetConstructor(Type.EmptyTypes) != null).OrderBy(t => t.FullName))
            {
                try
                {
                    if (Activator.CreateInstance(t) is ISoundHallSource x)
                        result.Add(x);
                }
                catch (Exception e) { Console.Error.WriteLine($"[editor] sound hall source {t.Name}: {e.InnerException?.Message ?? e.Message}"); }
            }
        }
        result.Add(new LoadedClipsSource());
        result.Add(new AudioFilesSource(s.ProjectRoot));
        return result;
    }

    /// <summary>The engine's buses as mix sliders.</summary>
    public static IReadOnlyList<SoundHallBus> EngineBuses
    {
        get;
    } = new SoundHallBus[]
    {
        new("master", () => AudioManager.MasterVolume, v => AudioManager.MasterVolume = v),
        new("sfx", () => AudioManager.SfxVolume, v => AudioManager.SfxVolume = v),
        new("music", () => AudioManager.MusicVolume, v => AudioManager.MusicVolume = v),
        new("ambience", () => AudioManager.AmbienceVolume, v => AudioManager.AmbienceVolume = v),
        new("ui", () => AudioManager.UiVolume, v => AudioManager.UiVolume = v),
    };

    /// <summary>A pad offset (x right, y toward the camera) as a world position around the engine's listener.</summary>
    public static Vector3 AroundListener(Vector2 at)
    {
        var l = AudioManager.Listener;
        var fwd = l.Forward.LengthSquared() > 1e-6f ? Vector3.Normalize(l.Forward) : -Vector3.UnitZ;
        var up = l.Up.LengthSquared() > 1e-6f ? Vector3.Normalize(l.Up) : Vector3.UnitY;
        var right = Vector3.Cross(fwd, up);
        if (right.LengthSquared() < 1e-6f)
            right = Vector3.UnitX;
        right = Vector3.Normalize(right);
        // a top-down listener looks down: "toward the camera" is -up projected; otherwise behind the listener
        var back = MathF.Abs(Vector3.Dot(fwd, Vector3.UnitY)) > 0.7f ? Vector3.Normalize(Vector3.Cross(right, fwd)) * -1f : -fwd;
        return l.Position + right * at.X + back * at.Y;
    }
}

/// <summary>Every clip loaded into <see cref="AudioManager"/> right now (variation groups as one entry), and the
/// ambient beds — the Sound Hall of any project, no code needed.</summary>
internal sealed class LoadedClipsSource : ISoundHallSource
{
    public string Title => "Loaded clips";

    public IReadOnlyList<SoundHallEntry> Entries()
    {
        var l = new List<SoundHallEntry>();
        foreach (var c in AudioManager.ListClips())
        {
            var group = c.Path != null ? Path.GetFileName(Path.GetDirectoryName(c.Path)) ?? "Files" : Prefix(c.Name);
            l.Add(new SoundHallEntry
            {
                Id = c.Name,
                Group = string.IsNullOrEmpty(group) ? "Clips" : group,
                Variants = c.Variations,
                Description = c.Path != null ? Path.GetFileName(c.Path) : null,
                Kind = c.Seconds > 20 ? SoundKind.Music : SoundKind.Sfx,
                Details = $"{c.SampleRate} Hz · {(c.Channels == 2 ? "stereo" : "mono")}{(c.Variations > 1 ? $" · {c.Variations} variations (played in turn)" : "")}",
                Snippet = $"AudioManager.Play(\"{c.Name}\");",
            });
        }
        foreach (var b in AudioManager.Beds)
            l.Add(new SoundHallEntry { Id = b.Name, Group = "Ambience", Kind = SoundKind.Ambience, Tag = b, Description = $"ambient bed ({b.Channel})", Positional = false });
        return l;
    }

    /// <summary>"ui_click" → "ui", "hit.flesh" → "hit": a reasonable board heading for code-made clips.</summary>
    private static string Prefix(string name)
    {
        int i = name.IndexOfAny(new[] { '_', '.', '/', '-' });
        return i > 0 ? name[..i] : "Clips";
    }

    public bool Play(SoundHallEntry e, int variant, Vector2? at)
    {
        if (e.Kind == SoundKind.Ambience)
            return Toggle(e);
        var id = e.Variants > 1 && variant >= 0 ? $"{e.Id}#{Math.Clamp(variant, 0, e.Variants - 1)}" : e.Id;   // −1: the group picks
        if (!AudioManager.HasClip(id))
            id = e.Id;
        return (at is { } p ? AudioManager.PlayAt(id, SoundHall.AroundListener(p)) : AudioManager.Play(id)) != null;
    }

    public bool Toggle(SoundHallEntry e)
    {
        if (e.Tag is not AmbientBed b)
            return false;
        if (b.Playing)
            b.Stop();
        else
            b.Start();
        return b.Playing;
    }

    public bool IsPlaying(SoundHallEntry e) => e.Tag is AmbientBed b && b.Playing;

    public void StopAll()
    {
        AudioManager.StopAll();
        foreach (var b in AudioManager.Beds)
            b.Stop(0.2f);
    }

    public Sound? Render(SoundHallEntry e, int variant, float maxSeconds) => e.Tag is AmbientBed ? null : AudioManager.ClipSound(e.Id, variant);

    public string? Status
    {
        get
        {
            var st = AudioManager.Stats;
            return $"{AudioManager.Backend} · {st.Voices} voices ({st.Real} real) · {st.Clips} clips · played {st.Played}";
        }
    }
}

/// <summary>The project's .wav files (assets and data folders), loaded as clips on first play.</summary>
internal sealed class AudioFilesSource : ISoundHallSource
{
    private readonly string _root;
    private List<SoundHallEntry>? _entries;

    public AudioFilesSource(string root) => _root = root;

    public string Title => "Audio files in the project";

    public IReadOnlyList<SoundHallEntry> Entries()
    {
        if (_entries != null)
            return _entries;
        _entries = new List<SoundHallEntry>();
        if (string.IsNullOrEmpty(_root) || !Directory.Exists(_root))
            return _entries;
        var stack = new Stack<(string Dir, int Depth)>();
        stack.Push((_root, 0));
        int seen = 0;
        while (stack.Count > 0 && seen < 5000)
        {
            var (d, depth) = stack.Pop();
            string[] files, dirs;
            try
            {
                files = Directory.GetFiles(d, "*.wav");
                dirs = Directory.GetDirectories(d);
            }
            catch { continue; }
            foreach (var f in files.Order(StringComparer.Ordinal))
            {
                seen++;
                var rel = Path.GetRelativePath(_root, f).Replace('\\', '/');
                double secs = WavSeconds(f);
                _entries.Add(new SoundHallEntry
                {
                    Id = rel,
                    Group = Path.GetDirectoryName(rel)?.Replace('\\', '/') is { Length: > 0 } g ? g : "(project root)",
                    // long files are beds / music: a loop toggle, not a card
                    Kind = secs > 12 ? SoundKind.Loop : SoundKind.Sfx,
                    Description = secs > 0 ? $"{secs:0.0} s · {new FileInfo(f).Length / 1024} KB" : $"{new FileInfo(f).Length / 1024} KB",
                    Tag = f,
                    Snippet = $"AudioManager.Load(\"{Path.GetFileNameWithoutExtension(f)}\", \"{rel}\"); AudioManager.Play(\"{Path.GetFileNameWithoutExtension(f)}\");",
                });
            }
            if (depth >= 8)
                continue;
            foreach (var sub in dirs)
            {
                var n = Path.GetFileName(sub);
                if (n.StartsWith('.') || n is "bin" or "obj" or "node_modules")
                    continue;
                stack.Push((sub, depth + 1));
            }
        }
        _entries.Sort((a, b) => string.CompareOrdinal(a.Id, b.Id));
        return _entries;
    }

    private static string ClipName(SoundHallEntry e) => "file:" + e.Id;

    /// <summary>A WAV's length from its header (fmt byte rate, data size) without decoding it; 0 if unreadable.</summary>
    private static double WavSeconds(string path)
    {
        try
        {
            using var fs = File.OpenRead(path);
            using var br = new BinaryReader(fs);
            if (new string(br.ReadChars(4)) != "RIFF")
                return 0;
            br.ReadInt32();
            if (new string(br.ReadChars(4)) != "WAVE")
                return 0;
            int byteRate = 0;
            while (fs.Position + 8 <= fs.Length)
            {
                var id = new string(br.ReadChars(4));
                int size = br.ReadInt32();
                if (id == "fmt ")
                {
                    br.ReadInt16();
                    br.ReadInt16();
                    br.ReadInt32();
                    byteRate = br.ReadInt32();
                    fs.Position += size - 12;
                }
                else if (id == "data")
                    return byteRate > 0 ? size / (double)byteRate : 0;
                else
                    fs.Position += size + (size & 1);
            }
        }
        catch { }
        return 0;
    }

    private readonly Dictionary<string, AudioHandle> _loops = new();

    public bool Toggle(SoundHallEntry e)
    {
        if (_loops.Remove(e.Id, out var h) && !h.Stopped)
        {
            h.Stop(0.3f);
            return false;
        }
        if (e.Tag is not string path)
            return false;
        if (!AudioManager.HasClip(ClipName(e)))
        {
            try
            {
                AudioManager.Load(ClipName(e), path);
            }
            catch { return false; }
        }
        var nh = AudioManager.Play(ClipName(e), new PlayOptions { Loop = true, Channel = AudioChannel.Ambience });
        if (nh == null)
            return false;
        _loops[e.Id] = nh;
        return true;
    }

    public bool IsPlaying(SoundHallEntry e) => _loops.TryGetValue(e.Id, out var h) && !h.Stopped;

    public bool Play(SoundHallEntry e, int variant, Vector2? at)
    {
        if (e.Tag is not string path)
            return false;
        if (!AudioManager.HasClip(ClipName(e)))
        {
            try
            {
                AudioManager.Load(ClipName(e), path);
            }
            catch (Exception ex) { Console.Error.WriteLine($"[sound hall] {e.Id}: {ex.Message}"); return false; }
        }
        return (at is { } p ? AudioManager.PlayAt(ClipName(e), SoundHall.AroundListener(p)) : AudioManager.Play(ClipName(e))) != null;
    }

    public void StopAll()
    {
        AudioManager.StopAll();
        _loops.Clear();
    }

    public Sound? Render(SoundHallEntry e, int variant, float maxSeconds)
    {
        if (e.Tag is not string path)
            return null;
        try
        {
            var s = Sound.FromWav(path);
            int max = (int)(maxSeconds * s.SampleRate) * s.Channels;
            return s.Samples.Length > max && max > 0 ? new Sound(s.Samples[..max], s.SampleRate, s.Channels) : s;
        }
        catch { return null; }
    }
}
