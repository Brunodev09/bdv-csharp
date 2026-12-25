using System.Buffers.Binary;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;

namespace BdvEngine.Rhi.Shaders;

/// <summary>
/// [webgpu] The binary format of one cached <see cref="TranslatedProgram"/> (everything: layout with blocks, fields and
/// defaults, textures, storage buffers, vertex inputs, varyings, outputs; both GLSL flavours; SPIR-V of both stages;
/// issues). Part of the translator fingerprint (<see cref="GlslTranslatorFingerprint"/>), so changing this code
/// invalidates existing entries by itself.
/// <code>
/// "BDVGLSL\0" | u32 version | fingerprint[32] | key[32] | i32 payloadLength | sha256(payload)[32] | payload
/// </code>
/// A file whose header, length or checksum doesn't match is reported corrupt (the caller deletes it).
/// </summary>
internal static class GlslCacheFormat
{
    private static ReadOnlySpan<byte> Magic => "BDVGLSL\0"u8;
    public const uint Version = 2;   // [integration] 2: shared engine samplers (TextureBindingInfo.SharedSampler, ProgramLayout.SharedSamplers)
    public const int HeaderSize = 8 + 4 + 32 + 32 + 4 + 32;

    public static byte[] Write(TranslatedProgram p, ReadOnlySpan<byte> fingerprint, ReadOnlySpan<byte> key)
    {
        var ms = new MemoryStream(64 * 1024);
        ms.Position = HeaderSize;
        var w = new BinaryWriter(ms, Encoding.UTF8);
        w.Write(p.Name);
        w.Write(p.VulkanVertex);
        w.Write(p.VulkanFragment);
        w.Write(p.GlVertex);
        w.Write(p.GlFragment);
        Bytes(w, p.SpirvVertex);
        Bytes(w, p.SpirvFragment);
        var L = p.Layout;
        w.Write(L.Blocks.Count);
        foreach (var b in L.Blocks)
        {
            w.Write(b.Name);
            w.Write(b.Group);
            w.Write(b.Binding);
            w.Write((int)b.Frequency);
            w.Write(b.UserDeclared);
            NStr(w, b.InstanceName);
            w.Write(b.Size);
            w.Write((int)b.Stages);
            w.Write(b.Fields.Count);
            foreach (var f in b.Fields)
            {
                w.Write(f.Name);
                w.Write(f.Offset);
                w.Write(f.GlslType);
                w.Write((int)f.BaseType);
                w.Write(f.Components);
                w.Write(f.Columns);
                w.Write(f.ArrayLength);
                w.Write(f.ArrayStride);
                w.Write(f.MatrixStride);
                w.Write(f.Size);
                if (f.Default == null)
                    w.Write(-1);
                else
                {
                    w.Write(f.Default.Length);
                    foreach (var d in f.Default)
                        w.Write(d);
                }
            }
        }
        w.Write(L.Textures.Count);
        foreach (var t in L.Textures)
        {
            w.Write(t.Name);
            w.Write(t.GlslType);
            w.Write((int)t.Dim);
            w.Write((int)t.SampleKind);
            w.Write(t.Comparison);
            w.Write(t.TextureBinding);
            w.Write(t.SamplerBinding);
            w.Write((int)t.Stages);
            NStr(w, t.SharedSampler);
        }
        w.Write(L.SharedSamplers.Count);
        foreach (var si in L.SharedSamplers)
        {
            w.Write(si.Name);
            w.Write(si.Binding);
            w.Write(si.Filtering);
            w.Write((int)si.Stages);
        }
        w.Write(L.StorageBuffers.Count);
        foreach (var s in L.StorageBuffers)
        {
            w.Write(s.Name);
            w.Write(s.GlslType);
            w.Write(s.ElementType);
            w.Write((int)s.BaseType);
            w.Write(s.ElementStride);
            w.Write(s.Binding);
            w.Write(s.GlTextureUnit);
            w.Write((int)s.Stages);
        }
        w.Write(L.VertexInputs.Count);
        foreach (var v in L.VertexInputs)
        {
            w.Write(v.Name);
            w.Write(v.Location);
            w.Write(v.GlslType);
            w.Write((int)v.BaseType);
            w.Write(v.Components);
            w.Write(v.Locations);
        }
        Vars(w, L.Varyings);
        Vars(w, L.FragmentOutputs);
        w.Write(p.Issues.Count);
        foreach (var i in p.Issues)
        {
            w.Write((int)i.Severity);
            w.Write(i.Code);
            w.Write(i.Message);
        }
        w.Flush();

        var buf = ms.GetBuffer();
        int total = (int)ms.Length, payload = total - HeaderSize;
        var h = buf.AsSpan(0, HeaderSize);
        Magic.CopyTo(h);
        BinaryPrimitives.WriteUInt32LittleEndian(h[8..], Version);
        fingerprint.CopyTo(h[12..44]);
        key.CopyTo(h[44..76]);
        BinaryPrimitives.WriteInt32LittleEndian(h[76..], payload);
        SHA256.HashData(buf.AsSpan(HeaderSize, payload), h[80..112]);
        return buf.AsSpan(0, total).ToArray();
    }

    /// <summary>Parse a file's bytes. Returns null + a reason when it isn't a valid entry for this fingerprint and key.</summary>
    public static TranslatedProgram? Read(byte[] data, ReadOnlySpan<byte> fingerprint, ReadOnlySpan<byte> key, out string? error)
    {
        error = null;
        if (data.Length < HeaderSize)
        {
            error = "short";
            return null;
        }
        var h = data.AsSpan(0, HeaderSize);
        if (!h[..8].SequenceEqual(Magic))
        {
            error = "magic";
            return null;
        }
        if (BinaryPrimitives.ReadUInt32LittleEndian(h[8..]) != Version)
        {
            error = "version";
            return null;
        }
        if (!h[12..44].SequenceEqual(fingerprint))
        {
            error = "fingerprint";
            return null;
        }
        if (!h[44..76].SequenceEqual(key))
        {
            error = "key";
            return null;
        }
        int payload = BinaryPrimitives.ReadInt32LittleEndian(h[76..]);
        if (payload < 0 || HeaderSize + payload != data.Length)
        {
            error = "length";
            return null;
        }
        Span<byte> sum = stackalloc byte[32];
        SHA256.HashData(data.AsSpan(HeaderSize, payload), sum);
        if (!sum.SequenceEqual(h[80..112]))
        {
            error = "checksum";
            return null;
        }
        try
        {
            var r = new BinaryReader(new MemoryStream(data, HeaderSize, payload, writable: false), Encoding.UTF8);
            var p = new TranslatedProgram { Name = r.ReadString() };
            p.VulkanVertex = r.ReadString();
            p.VulkanFragment = r.ReadString();
            p.GlVertex = r.ReadString();
            p.GlFragment = r.ReadString();
            p.SpirvVertex = Bytes(r);
            p.SpirvFragment = Bytes(r);
            var L = p.Layout;
            for (int n = Count(r), i = 0; i < n; i++)
            {
                var b = new UniformBlockLayout
                {
                    Name = r.ReadString(),
                    Group = r.ReadInt32(),
                    Binding = r.ReadInt32(),
                    Frequency = (UniformFrequency)r.ReadInt32(),
                    UserDeclared = r.ReadBoolean(),
                    InstanceName = NStr(r),
                    Size = r.ReadInt32(),
                    Stages = (ShaderStages)r.ReadInt32(),
                };
                for (int m = Count(r), j = 0; j < m; j++)
                {
                    var f = new UniformField
                    {
                        Name = r.ReadString(),
                        Offset = r.ReadInt32(),
                        GlslType = r.ReadString(),
                        BaseType = (GlslBaseType)r.ReadInt32(),
                        Components = r.ReadInt32(),
                        Columns = r.ReadInt32(),
                        ArrayLength = r.ReadInt32(),
                        ArrayStride = r.ReadInt32(),
                        MatrixStride = r.ReadInt32(),
                        Size = r.ReadInt32(),
                    };
                    int dn = r.ReadInt32();
                    if (dn >= 0)
                    {
                        if (dn > payload / 8)
                            throw new InvalidDataException("default length");
                        f.Default = new double[dn];
                        for (int k = 0; k < dn; k++)
                            f.Default[k] = r.ReadDouble();
                    }
                    b.Fields.Add(f);
                }
                L.Blocks.Add(b);
            }
            for (int n = Count(r), i = 0; i < n; i++)
                L.Textures.Add(new TextureBindingInfo
                {
                    Name = r.ReadString(),
                    GlslType = r.ReadString(),
                    Dim = (TextureDim)r.ReadInt32(),
                    SampleKind = (TextureSampleKind)r.ReadInt32(),
                    Comparison = r.ReadBoolean(),
                    TextureBinding = r.ReadInt32(),
                    SamplerBinding = r.ReadInt32(),
                    Stages = (ShaderStages)r.ReadInt32(),
                    SharedSampler = NStr(r),
                });
            for (int n = Count(r), i = 0; i < n; i++)
                L.SharedSamplers.Add(new SharedSamplerInfo { Name = r.ReadString(), Binding = r.ReadInt32(), Filtering = r.ReadBoolean(), Stages = (ShaderStages)r.ReadInt32() });
            for (int n = Count(r), i = 0; i < n; i++)
                L.StorageBuffers.Add(new StorageBufferBindingInfo
                {
                    Name = r.ReadString(),
                    GlslType = r.ReadString(),
                    ElementType = r.ReadString(),
                    BaseType = (GlslBaseType)r.ReadInt32(),
                    ElementStride = r.ReadInt32(),
                    Binding = r.ReadInt32(),
                    GlTextureUnit = r.ReadInt32(),
                    Stages = (ShaderStages)r.ReadInt32(),
                });
            for (int n = Count(r), i = 0; i < n; i++)
                L.VertexInputs.Add(new VertexInputInfo
                {
                    Name = r.ReadString(),
                    Location = r.ReadInt32(),
                    GlslType = r.ReadString(),
                    BaseType = (GlslBaseType)r.ReadInt32(),
                    Components = r.ReadInt32(),
                    Locations = r.ReadInt32(),
                });
            Vars(r, L.Varyings);
            Vars(r, L.FragmentOutputs);
            for (int n = Count(r), i = 0; i < n; i++)
                p.Issues.Add(new TranslationIssue((IssueSeverity)r.ReadInt32(), r.ReadString(), r.ReadString()));
            if (r.BaseStream.Position != r.BaseStream.Length)
            {
                error = "trailing bytes";
                return null;
            }
            return p;
        }
        catch (Exception e) when (e is EndOfStreamException or InvalidDataException or IOException or ArgumentException or OverflowException or FormatException)
        {
            error = "parse: " + e.GetType().Name;
            return null;
        }
    }

    private static void Vars(BinaryWriter w, List<InterfaceVar> l)
    {
        w.Write(l.Count);
        foreach (var v in l)
        {
            w.Write(v.Name);
            w.Write(v.Location);
            w.Write(v.GlslType);
            w.Write(v.Locations);
            w.Write(v.Qualifiers);
        }
    }

    private static void Vars(BinaryReader r, List<InterfaceVar> l)
    {
        for (int n = Count(r), i = 0; i < n; i++)
            l.Add(new InterfaceVar { Name = r.ReadString(), Location = r.ReadInt32(), GlslType = r.ReadString(), Locations = r.ReadInt32(), Qualifiers = r.ReadString() });
    }

    private static void Bytes(BinaryWriter w, byte[]? b)
    {
        if (b == null)
            w.Write(-1);
        else
        {
            w.Write(b.Length);
            w.Write(b);
        }
    }
    private static byte[]? Bytes(BinaryReader r)
    {
        int n = r.ReadInt32();
        if (n < 0)
            return null;
        if (n > r.BaseStream.Length - r.BaseStream.Position)
            throw new InvalidDataException("bytes length");
        return r.ReadBytes(n);
    }
    private static void NStr(BinaryWriter w, string? s)
    {
        w.Write(s != null);
        if (s != null)
            w.Write(s);
    }
    private static string? NStr(BinaryReader r) => r.ReadBoolean() ? r.ReadString() : null;
    private static int Count(BinaryReader r)
    {
        int n = r.ReadInt32();
        if (n < 0 || n > r.BaseStream.Length - r.BaseStream.Position)
            throw new InvalidDataException("count");
        return n;
    }

    /// <summary>Public instance fields / settable properties of the serialized types, as this format knows them. If the
    /// types gain or lose a member, <see cref="SchemaMismatch"/> reports it and the disk cache turns itself off rather than
    /// silently dropping the new member (update Write/Read, then this list).</summary>
    private static readonly string[] KnownSchema =
    {
        "TranslatedProgram: GlFragment GlVertex Layout Name SpirvFragment SpirvVertex VulkanFragment VulkanVertex Issues",
        "ProgramLayout: Blocks FragmentOutputs SharedSamplers StorageBuffers Textures Varyings VertexInputs",
        "UniformBlockLayout: Binding Fields Frequency Group InstanceName Name Size Stages UserDeclared",
        "UniformField: ArrayLength ArrayStride BaseType Columns Components Default GlslType MatrixStride Name Offset Size",
        "TextureBindingInfo: Comparison Dim GlslType Name SampleKind SamplerBinding SharedSampler Stages TextureBinding",
        "SharedSamplerInfo: Binding Filtering Name Stages",
        "StorageBufferBindingInfo: BaseType Binding ElementStride ElementType GlTextureUnit GlslType Name Stages",
        "VertexInputInfo: BaseType Components GlslType Location Locations Name",
        "InterfaceVar: GlslType Location Locations Name Qualifiers",
        "TranslationIssue: Code Message Severity",
    };

    private static readonly Lazy<string?> _schema = new(() =>
    {
        var types = new[] { typeof(TranslatedProgram), typeof(ProgramLayout), typeof(UniformBlockLayout), typeof(UniformField), typeof(TextureBindingInfo), typeof(SharedSamplerInfo),
                            typeof(StorageBufferBindingInfo), typeof(VertexInputInfo), typeof(InterfaceVar), typeof(TranslationIssue) };
        var known = KnownSchema.ToDictionary(s => s[..s.IndexOf(':')], s => new HashSet<string>(s[(s.IndexOf(':') + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries)));
        foreach (var t in types)
        {
            var have = new HashSet<string>();
            foreach (var f in t.GetFields(BindingFlags.Public | BindingFlags.Instance))
                have.Add(f.Name);
            foreach (var p in t.GetProperties(BindingFlags.Public | BindingFlags.Instance))
                if (p.SetMethod != null && p.Name != "EqualityContract")
                    have.Add(p.Name);
            if (!known.TryGetValue(t.Name, out var k) || !k.SetEquals(have))
                return $"{t.Name} has [{string.Join(" ", have.Order())}], the cache format knows [{string.Join(" ", (k ?? new()).Order())}]";
        }
        return null;
    });

    /// <summary>null when the serialized types match this format; else what differs.</summary>
    public static string? SchemaMismatch => _schema.Value;
}

/// <summary>
/// [webgpu] Files of the shader cache: <c>&lt;root&gt;/&lt;fingerprint[0..16]&gt;/&lt;key&gt;.bin</c>, one per program, written atomically
/// (temp file in the same directory + rename), read whole; anything unreadable is deleted and treated as a miss.
/// <para>Root: <c>BDV_SHADER_CACHE=&lt;dir&gt;</c>; <c>BDV_SHADER_CACHE=off</c> (or 0/false/none) disables it; default
/// <c>~/Library/Caches/BdvEngine/shaders</c> (macOS), <c>$XDG_CACHE_HOME/BdvEngine/shaders</c> or <c>~/.cache/BdvEngine/shaders</c>
/// (Linux), <c>%LOCALAPPDATA%\BdvEngine\shaders</c> (Windows).</para>
/// <para>Housekeeping (once per process, on a background thread, after the first disk access): directories of other
/// fingerprints untouched for <see cref="StaleDays"/> days are deleted (another workspace or build that is still in use
/// touches its directory on every launch), orphaned temp files are removed, and the current directory is trimmed to
/// <see cref="MaxEntries"/> files / <see cref="MaxBytes"/> by least recent use (a hit touches its file's mtime).</para>
/// </summary>
internal static class GlslDiskCache
{
    public const int MaxEntries = 4096;
    public const long MaxBytes = 512L << 20;
    public const int StaleDays = 14;

    private static readonly object _gate = new();
    private static bool _resolved;
    private static string? _root;           // null = disabled
    private static string? _disabledReason;
    private static int _housekept, _dirTouched;
    private static long _tempCounter;

    public static string? Root
    {
        get
        {
            Resolve();
            return _root;
        }
    }
    public static string? DisabledReason
    {
        get
        {
            Resolve();
            return _disabledReason;
        }
    }

    /// <summary>Override the location (tests, tools): a directory, or null to disable. <c>reset</c> = back to the environment.</summary>
    public static void Configure(string? dir, bool reset = false)
    {
        lock (_gate)
        {
            _housekept = 0;
            _dirTouched = 0;
            if (reset)
            {
                _resolved = false;
                _root = null;
                _disabledReason = null;
                return;
            }
            _root = dir == null ? null : Path.GetFullPath(dir);
            _disabledReason = dir == null ? "disabled by configuration" : null;
            SchemaGuard();
            _resolved = true;
        }
    }

    private static void Resolve()
    {
        if (_resolved)
            return;
        lock (_gate)
        {
            if (_resolved)
                return;
            var env = Environment.GetEnvironmentVariable("BDV_SHADER_CACHE")?.Trim();
            if (env is { Length: > 0 } && (env.Equals("off", StringComparison.OrdinalIgnoreCase) || env == "0" || env.Equals("false", StringComparison.OrdinalIgnoreCase) || env.Equals("none", StringComparison.OrdinalIgnoreCase)))
            {
                _root = null;
                _disabledReason = "BDV_SHADER_CACHE=" + env;
            }
            else
            {
                string? dir = env is { Length: > 0 } ? ExpandHome(env) : DefaultRoot();
                if (dir == null)
                    _disabledReason = "no cache directory (HOME unset)";
                else
                    _root = Path.GetFullPath(dir);
            }
            SchemaGuard();
            _resolved = true;
        }
    }

    /// <summary>Turn the disk cache off when the serialized types changed shape (a new field would silently be lost).</summary>
    private static void SchemaGuard()
    {
        if (_root == null)
            return;
        string? mm;
        try
        {
            mm = GlslCacheFormat.SchemaMismatch;
        }
        catch (Exception e) { mm = "schema check failed: " + e.Message; }
        if (mm == null)
            return;
        _disabledReason = "TranslatedProgram changed shape, update GlslCacheFormat: " + mm;
        Console.Error.WriteLine("[shadercache] disk cache disabled: " + _disabledReason);
        _root = null;
    }

    private static string ExpandHome(string p) =>
        p == "~" || p.StartsWith("~/", StringComparison.Ordinal) ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), p.Length > 2 ? p[2..] : "") : p;

    private static string? DefaultRoot()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (OperatingSystem.IsWindows())
        {
            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            return local.Length > 0 ? Path.Combine(local, "BdvEngine", "shaders") : null;
        }
        if (OperatingSystem.IsMacOS())
            return home.Length > 0 ? Path.Combine(home, "Library", "Caches", "BdvEngine", "shaders") : null;
        var xdg = Environment.GetEnvironmentVariable("XDG_CACHE_HOME");
        if (!string.IsNullOrEmpty(xdg) && Path.IsPathRooted(xdg))
            return Path.Combine(xdg, "BdvEngine", "shaders");
        return home.Length > 0 ? Path.Combine(home, ".cache", "BdvEngine", "shaders") : null;
    }

    /// <summary>Directory of the current translator fingerprint (computes the fingerprint on first use).</summary>
    public static string? Dir
    {
        get
        {
            var root = Root;
            return root == null ? null : Path.Combine(root, GlslTranslatorFingerprint.Value.Hex[..16]);
        }
    }

    public static string PathOf(string dir, string keyHex) => Path.Combine(dir, keyHex + ".bin");

    /// <summary>[malleus-perf2] Translations shipped with the app (read only): <c>&lt;ShippedRoot&gt;/&lt;fingerprint&gt;/&lt;key&gt;.bin</c>, the
    /// same files as the user cache. A miss in the user cache reads them (a first launch, or the first run after the app was
    /// updated) — set by the app (MALLEUS: <c>assets/shadercache</c>) or <c>BDV_SHADER_SHIPPED</c>; [underhock] otherwise
    /// <c>gpu/shaders</c> beside the program, if it is there. Only the current translator fingerprint's directory is used.</summary>
    public static string? ShippedRoot = Environment.GetEnvironmentVariable("BDV_SHADER_SHIPPED") is { Length: > 0 } sr ? sr : BesideProgram("shaders");

    /// <summary>[underhock] A folder of the set <c>tools/ship_gpu_set.sh</c> put beside a published game; null without one.</summary>
    internal static string? BesideProgram(string name)
        => Path.Combine(AppContext.BaseDirectory, "gpu", name) is var folder && Directory.Exists(folder) ? folder : null;

    public static string? ShippedDir => ShippedRoot is { } r && Directory.Exists(r) ? Path.Combine(r, GlslTranslatorFingerprint.Value.Hex[..16]) : null;

    /// <summary>[malleus-perf2] Read a shipped entry: validated like a user entry, never deleted or touched.</summary>
    public static TranslatedProgram? TryLoadShipped(string dir, byte[] key, string keyHex, out int bytes)
    {
        bytes = 0;
        var path = PathOf(dir, keyHex);
        if (!File.Exists(path))
            return null;
        byte[] data;
        try
        {
            data = File.ReadAllBytes(path);
        }
        catch { return null; }
        bytes = data.Length;
        return GlslCacheFormat.Read(data, GlslTranslatorFingerprint.Value.Bytes, key, out _);
    }

    /// <summary>Read and validate an entry. <paramref name="corrupt"/> = a file existed but was invalid (it is deleted).</summary>
    public static TranslatedProgram? TryLoad(string dir, byte[] key, string keyHex, out int bytes, out bool corrupt)
    {
        bytes = 0;
        corrupt = false;
        var path = PathOf(dir, keyHex);
        byte[] data;
        if (!File.Exists(path))
            return null;   // a miss without the cost of a FileNotFoundException
        try
        {
            data = File.ReadAllBytes(path);
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
        bytes = data.Length;
        var p = GlslCacheFormat.Read(data, GlslTranslatorFingerprint.Value.Bytes, key, out var err);
        if (p == null)
        {
            corrupt = true;
            try
            {
                File.Delete(path);
            }
            catch { }
            return null;
        }
        try
        {
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow);
        }
        catch { }   // LRU
        if (Interlocked.Exchange(ref _dirTouched, 1) == 0)
        {
            try
            {
                Directory.SetLastWriteTimeUtc(dir, DateTime.UtcNow);
            }
            catch { }
        }
        Housekeep(dir);
        return p;
    }

    /// <summary>Write an entry atomically. Returns the bytes written (0 on failure; failures never throw).</summary>
    public static int Store(string dir, byte[] key, string keyHex, TranslatedProgram p)
    {
        string? tmp = null;
        try
        {
            var data = GlslCacheFormat.Write(p, GlslTranslatorFingerprint.Value.Bytes, key);
            Directory.CreateDirectory(dir);
            tmp = Path.Combine(dir, $"{keyHex}.{Environment.ProcessId}.{Interlocked.Increment(ref _tempCounter)}.tmp");
            File.WriteAllBytes(tmp, data);
            File.Move(tmp, PathOf(dir, keyHex), overwrite: true);
            tmp = null;
            Housekeep(dir);
            return data.Length;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            if (tmp != null)
                try
                {
                    File.Delete(tmp);
                }
                catch { }
            return 0;
        }
    }

    private static void Housekeep(string dir)
    {
        if (Interlocked.Exchange(ref _housekept, 1) != 0)
            return;
        ThreadPool.UnsafeQueueUserWorkItem(_ => { try { Prune(dir); } catch { } }, null);
    }

    /// <summary>Remove stale fingerprint directories, orphaned temp files and the least recently used entries over the
    /// caps. Never throws.</summary>
    public static void Prune(string dir)
    {
        var root = Path.GetDirectoryName(dir);
        var now = DateTime.UtcNow;
        if (root != null && Directory.Exists(root))
            foreach (var d in Directory.EnumerateDirectories(root))
            {
                var n = Path.GetFileName(d);
                if (string.Equals(Path.GetFullPath(d), Path.GetFullPath(dir), StringComparison.Ordinal))
                    continue;
                if (n.Length != 16 || !n.All(char.IsAsciiHexDigitLower))
                    continue;   // only our own fingerprint directories
                try
                {
                    if ((now - Directory.GetLastWriteTimeUtc(d)).TotalDays > StaleDays)
                        Directory.Delete(d, true);
                }
                catch { }
            }
        if (!Directory.Exists(dir))
            return;
        var entries = new List<FileInfo>();
        foreach (var f in new DirectoryInfo(dir).EnumerateFiles())
        {
            try
            {
                if (f.Name.EndsWith(".tmp", StringComparison.Ordinal))
                {
                    if ((now - f.LastWriteTimeUtc).TotalHours > 1)
                        f.Delete();
                    continue;
                }
                if (f.Name.EndsWith(".bin", StringComparison.Ordinal))
                    entries.Add(f);
            }
            catch { }
        }
        long bytes = entries.Sum(f => f.Length);
        if (entries.Count <= MaxEntries && bytes <= MaxBytes)
            return;
        entries.Sort((a, b) => a.LastWriteTimeUtc.CompareTo(b.LastWriteTimeUtc));
        int count = entries.Count;
        foreach (var f in entries)
        {
            if (count <= MaxEntries * 3 / 4 && bytes <= MaxBytes * 3 / 4)
                break;
            try
            {
                long len = f.Length;
                f.Delete();
                count--;
                bytes -= len;
            }
            catch { }
        }
    }
}
