// [wyrdmark-assets] The bake: a decoded GLB written as the engine's own ready-to-use arrays (interleaved vertices, indices,
// typed custom streams, morphs, inverse binds, instancing, clips), so a later load is one file read + block copies — no
// JSON accessor walk, no interleaving, no clip building. Content-addressed by the caller (AssetPack keys it on the source's
// content hash + the load options), versioned; a stale or damaged bake is ignored and rebuilt. Doc: docs/native/assets.md §6.
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using StbImageSharp;

namespace BdvEngine;

public static partial class GlbLoader
{
    private const uint BakeMagic = 0x42564442;   // "BDVB"
    /// <summary>[wyrdmark-assets] Bump when the layout or the decode semantics change: older bakes are rebuilt.</summary>
    public const int BakeVersion = 1;

    /// <summary>[wyrdmark-assets] Write <paramref name="d"/> to <paramref name="path"/> (atomically: a temp file renamed). Any thread.</summary>
    public static void WriteBake(GlbDecoded d, string path)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        string tmp = path + "." + Environment.ProcessId + "." + Environment.CurrentManagedThreadId + ".tmp";
        using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16))
        using (var w = new BinaryWriter(fs, Encoding.UTF8))
        {
            w.Write(BakeMagic);
            w.Write(BakeVersion);
            w.Write(d.Name);
            Bytes(w, d.Json);
            Bytes(w, d.Bin);
            w.Write(d.MeshNode.Count);
            foreach (var (m, n) in d.MeshNode)
            {
                w.Write(m);
                w.Write(n);
            }
            w.Write(d.Meshes.Count);
            foreach (var ((node, prim), mesh) in d.Meshes)
            {
                w.Write(node);
                w.Write(prim);
                WriteMesh(w, mesh);
            }
            w.Write(d.Images.Count);
            foreach (var (k, img) in d.Images)
            {
                w.Write(k);
                w.Write(img.Width);
                w.Write(img.Height);
                w.Write((int)img.Comp);
                Bytes(w, img.Data);
            }
            w.Write(d.InverseBinds?.Length ?? -1);
            if (d.InverseBinds != null)
            foreach (var ib in d.InverseBinds)
                Mats(w, ib);
            w.Write(d.Instancing.Count);
            foreach (var (n, im) in d.Instancing)
            {
                w.Write(n);
                Mats(w, im);
            }
            w.Write(d.Clips?.Length ?? -1);
            if (d.Clips != null)
            foreach (var c in d.Clips)
                WriteClip(w, c);
            w.Write(BakeMagic);
        }
        File.Move(tmp, path, overwrite: true);
    }

    /// <summary>[wyrdmark-assets] Read a bake written by <see cref="WriteBake"/> (any thread); null when it is missing, of another
    /// version or damaged.</summary>
    public static GlbDecoded? ReadBake(string path, GlbOptions? options = null)
    {
        if (!File.Exists(path))
            return null;
        long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.SequentialScan);
            var r = new BakeReader(fs);
            if (r.U32() != BakeMagic || r.I32() != BakeVersion)
                return null;
            string name = r.Str();
            var json = r.Bytes();
            var bin = r.Bytes();
            var d = new GlbDecoded(name, json, bin) { Options = options };
            long bytes = 0;
            int mn = r.I32();
            for (int i = 0; i < mn; i++)
            {
                int m = r.I32(), n = r.I32();
                d.MeshNode[m] = n;
            }
            int nm = r.I32();
            for (int i = 0; i < nm; i++)
            {
                int node = r.I32(), prim = r.I32();
                var mesh = ReadMesh(ref r, options);
                d.Meshes[(node, prim)] = mesh;
                bytes += mesh.UploadBytes;
            }
            int ni = r.I32();
            for (int i = 0; i < ni; i++)
            {
                int k = r.I32(), wd = r.I32(), ht = r.I32(), comp = r.I32();
                var px = r.Bytes();
                d.Images[k] = new ImageResult { Width = wd, Height = ht, Comp = (ColorComponents)comp, SourceComp = (ColorComponents)comp, Data = px };
                bytes += px.Length;
            }
            int nib = r.I32();
            if (nib >= 0)
            {
                d.InverseBinds = new Matrix4x4[nib][];
                for (int i = 0; i < nib; i++)
                    d.InverseBinds[i] = r.Mats();
            }
            int nin = r.I32();
            for (int i = 0; i < nin; i++)
            {
                int n = r.I32();
                d.Instancing[n] = r.Mats();
            }
            int nc = r.I32();
            if (nc >= 0)
            {
                d.Clips = new AnimationClip[nc];
                for (int i = 0; i < nc; i++)
                {
                    d.Clips[i] = ReadClip(ref r);
                    bytes += d.Clips[i].KeyBytes;
                }
            }
            if (r.U32() != BakeMagic)
                return null;
            d.Bytes = bytes + json.Length + bin.Length;
            d.DecodeMs = (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            return d;
        }
        catch (Exception e) when (e is EndOfStreamException or IndexOutOfRangeException or ArgumentException or InvalidDataException or IOException)
        {
            Console.Error.WriteLine($"[glb] bake {path} unreadable ({e.Message}): rebuilt from the source");
            return null;
        }
    }

    private static void WriteMesh(BinaryWriter w, Mesh m)
    {
        byte flags = (byte)((m.IsSkinned ? 1 : 0) | (m.HasColors ? 2 : 0) | (m.Indices32.Length > 0 ? 4 : 0) | (m.Morphs != null ? 8 : 0) | (m.CpuCopy == MeshCpuCopy.Keep ? 16 : 0));
        w.Write(flags);
        w.Write((int)m.Primitive);
        Floats(w, m.VertexData);
        if (m.Indices32.Length > 0)
            Bytes(w, MemoryMarshal.AsBytes(m.Indices32));
        else
            Bytes(w, MemoryMarshal.AsBytes(m.Indices16));
        var attrs = m.CustomAttributes;
        w.Write(attrs.Count);
        foreach (var a in attrs)
        {
            w.Write(a.Name);
            w.Write(a.SourceName ?? "");
            w.Write((byte)a.SourceComponent);
            w.Write(a.SourceNormalized);
            w.Write((byte)a.ItemSize);
            w.Write(a.PerInstance);
            Floats(w, a.Buffer != null ? a.Data : a.Data);
        }
        if (m.Morphs is { } mo)
        {
            w.Write(mo.VertexCount);
            w.Write(mo.Count);
            foreach (var n in mo.Names)
                w.Write(n);
            Floats(w, mo.DefaultWeights);
            for (int k = 0; k < mo.Count; k++)
            {
                Floats(w, mo.Positions[k]);
                Floats(w, mo.Normals[k] ?? Array.Empty<float>());
                Floats(w, mo.Absolute[k] ?? Array.Empty<float>());
            }
        }
    }

    private static Mesh ReadMesh(ref BakeReader r, GlbOptions? options)
    {
        byte flags = r.U8();
        int prim = r.I32();
        var verts = r.Floats();
        var ib = r.Bytes();
        bool skinned = (flags & 1) != 0, colors = (flags & 2) != 0, idx32 = (flags & 4) != 0;
        Mesh mesh = idx32 ? new Mesh(verts, MemoryMarshal.Cast<byte, uint>(ib).ToArray(), skinned, colors)
                          : new Mesh(verts, ib.Length == 0 ? null : MemoryMarshal.Cast<byte, ushort>(ib).ToArray(), skinned, colors);
        mesh.Primitive = (Silk.NET.OpenGL.PrimitiveType)prim;
        if ((flags & 16) != 0 || options?.KeepCpu == true)
            mesh.CpuCopy = MeshCpuCopy.Keep;
        int na = r.I32();
        for (int i = 0; i < na; i++)
        {
            string name = r.Str(), src = r.Str();
            var comp = (AttributeComponent)r.U8();
            bool norm = r.Bool();
            int item = r.U8();
            bool inst = r.Bool();
            var a = mesh.SetAttribute(name, r.Floats(), item, inst);
            a.SourceComponent = comp;
            a.SourceNormalized = norm;
            a.SourceName = src.Length == 0 ? null : src;
        }
        if ((flags & 8) != 0)
        {
            int vc = r.I32(), nt = r.I32();
            var names = new string[nt];
            for (int k = 0; k < nt; k++)
                names[k] = r.Str();
            var w0 = r.Floats();
            var dp = new float[nt][];
            var dn = new float[]?[nt];
            var ab = new float[]?[nt];
            for (int k = 0; k < nt; k++)
            {
                dp[k] = r.Floats();
                var n = r.Floats();
                dn[k] = n.Length == 0 ? null : n;
                var a = r.Floats();
                ab[k] = a.Length == 0 ? null : a;
            }
            mesh.Morphs = new MeshMorphs(vc, names, w0, dp, dn, ab);
        }
        return mesh;
    }

    private static void WriteClip(BinaryWriter w, AnimationClip c)
    {
        w.Write(c.Name);
        w.Write(c.Duration);
        w.Write(c.RestRelative);
        w.Write(c.Channels.Count);
        foreach (var ch in c.Channels)
        {
            w.Write(ch.JointName);
            w.Write((byte)ch.Path);
            Sampler(w, ch.Sampler);
        }
        w.Write(c.MorphChannels.Count);
        foreach (var ch in c.MorphChannels)
        {
            w.Write(ch.NodeName);
            Sampler(w, ch.Sampler);
        }
        var marks = c.MarkerList;
        w.Write(marks.Count);
        foreach (var (n, t) in marks)
        {
            w.Write(n);
            w.Write(t);
        }
    }

    private static AnimationClip ReadClip(ref BakeReader r)
    {
        string name = r.Str();
        float dur = r.F32();
        bool rel = r.Bool();
        int nc = r.I32();
        var chans = new List<AnimationChannel>(nc);
        for (int i = 0; i < nc; i++)
        {
            string j = r.Str();
            var path = (AnimationPath)r.U8();
            chans.Add(new AnimationChannel(j, path, ReadSampler(ref r)));
        }
        int nmc = r.I32();
        var morphs = new List<MorphChannel>(nmc);
        for (int i = 0; i < nmc; i++)
        {
            string n = r.Str();
            morphs.Add(new MorphChannel(null, n, ReadSampler(ref r)));
        }
        var clip = new AnimationClip(name, chans, morphs, dur, rel);
        int nk = r.I32();
        for (int i = 0; i < nk; i++)
        {
            string n = r.Str();
            float t = r.F32();
            clip.AddMarker(n, t);
        }
        return clip;
    }

    private static void Sampler(BinaryWriter w, AnimationSampler s)
    {
        w.Write((byte)s.Mode);
        w.Write((byte)s.Components);
        Floats(w, s.Times);
        Floats(w, s.Values);
    }
    private static AnimationSampler ReadSampler(ref BakeReader r)
    {
        var mode = (Interpolation)r.U8();
        int comps = r.U8();
        var t = r.Floats();
        var v = r.Floats();
        return new AnimationSampler(t, v, comps, mode);
    }

    private static void Bytes(BinaryWriter w, ReadOnlySpan<byte> b)
    {
        w.Write(b.Length);
        w.Write(b);
    }
    private static void Floats(BinaryWriter w, ReadOnlySpan<float> f)
    {
        w.Write(f.Length);
        w.Write(MemoryMarshal.AsBytes(f));
    }
    private static void Mats(BinaryWriter w, Matrix4x4[] m)
    {
        w.Write(m.Length);
        w.Write(MemoryMarshal.AsBytes(m.AsSpan()));
    }

    /// <summary>A reader over a bake file: small fields through a buffered stream, arrays read straight into their final
    /// arrays (one copy from the OS cache, no whole-file buffer).</summary>
    private struct BakeReader
    {
        private readonly BinaryReader _r;
        public BakeReader(Stream s)
        {
            _r = new BinaryReader(s, Encoding.UTF8, leaveOpen: true);
        }
        public uint U32() => _r.ReadUInt32();
        public int I32() => _r.ReadInt32();
        public float F32() => _r.ReadSingle();
        public byte U8() => _r.ReadByte();
        public bool Bool() => _r.ReadBoolean();
        public string Str() => _r.ReadString();
        public byte[] Bytes()
        {
            int n = I32();
            var r = new byte[n];
            _r.BaseStream.ReadExactly(r);
            return r;
        }
        public float[] Floats()
        {
            int n = I32();
            var r = new float[n];
            _r.BaseStream.ReadExactly(MemoryMarshal.AsBytes(r.AsSpan()));
            return r;
        }
        public Matrix4x4[] Mats()
        {
            int n = I32();
            var r = new Matrix4x4[n];
            _r.BaseStream.ReadExactly(MemoryMarshal.AsBytes(r.AsSpan()));
            return r;
        }
    }
}
