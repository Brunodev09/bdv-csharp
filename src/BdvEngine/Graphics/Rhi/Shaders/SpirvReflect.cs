using System.Text;

namespace BdvEngine.Rhi.Shaders;

public enum SpirvResourceKind
{
    UniformBuffer, StorageBuffer, Texture, Sampler, CombinedImageSampler, PushConstant, Other
}

/// <summary>A leaf of a uniform block as glslang laid it out (paths use the same flattening as <see cref="UniformField"/>).</summary>
public sealed class SpirvField
{
    public string Path = "";
    public int Offset, ArrayLength, ArrayStride, MatrixStride, Size;
    /// <summary>A runtime-sized array (<c>T data[]</c>, the last member of a storage block): ArrayLength 0, ArrayStride set.</summary>
    public bool RuntimeArray;
}

public sealed class SpirvResource
{
    public string Name = "";          // variable name (instance name of a block, "" for an anonymous block)
    public string TypeName = "";      // block / struct name, image type description
    public int Set = -1, Binding = -1;
    public SpirvResourceKind Kind;
    public List<SpirvField> Fields = new();
    /// <summary>Block size rounded up to 16 (uniform buffers).</summary>
    public int Size;
    /// <summary>SPIR-V Dim (0 1D, 1 2D, 2 3D, 3 Cube) + Arrayed / Depth (0 no, 1 yes, 2 unknown) for images.</summary>
    public int ImageDim = -1, ImageDepth = -1;
    public bool ImageArrayed;
    public int ArraySize = 1;
    /// <summary>Storage buffers: the variable or every block member is decorated NonWritable (<c>readonly buffer</c>).</summary>
    public bool ReadOnly;
}

public sealed class SpirvInterfaceVar
{
    public string Name = "";
    public int Location = -1, BuiltIn = -1;
    public bool Flat, NoPerspective, Centroid;
}

public sealed class SpirvModuleInfo
{
    public List<string> EntryPoints = new();
    public List<int> Capabilities = new();
    public List<SpirvResource> Resources = new();
    public List<SpirvInterfaceVar> Inputs = new(), Outputs = new();
}

/// <summary>
/// [webgpu] Minimal SPIR-V reflection: names, decorations (Binding / DescriptorSet / Location / Offset / ArrayStride /
/// MatrixStride / BuiltIn / interpolation), types and variables — enough to list descriptor bindings, uniform-block member
/// offsets and the stage interface, to cross-check the translator's C# std140 layout against glslang's.
/// </summary>
public static class SpirvReflect
{
    private sealed class TypeDef
    {
        public int Op; public int[] W = Array.Empty<int>();
    }

    public static SpirvModuleInfo Parse(byte[] spv)
    {
        if (spv.Length < 20 || spv.Length % 4 != 0)
            throw new ArgumentException("not a SPIR-V module");
        var w = new uint[spv.Length / 4];
        Buffer.BlockCopy(spv, 0, w, 0, spv.Length);
        if (w[0] != 0x07230203)
            throw new ArgumentException("bad SPIR-V magic");

        var names = new Dictionary<int, string>();
        var memberNames = new Dictionary<(int, int), string>();
        var deco = new Dictionary<int, Dictionary<int, int>>();
        var memberDeco = new Dictionary<(int, int), Dictionary<int, int>>();
        var types = new Dictionary<int, TypeDef>();
        var consts = new Dictionary<int, long>();
        var vars = new List<(int Id, int PtrType, int Storage)>();
        var info = new SpirvModuleInfo();

        for (int i = 5; i < w.Length;)
        {
            int op = (int)(w[i] & 0xFFFF), wc = (int)(w[i] >> 16);
            if (wc == 0)
                break;
            int a(int k) => (int)w[i + k];
            switch (op)
            {
                case 5:
                    names[a(1)] = Str(w, i + 2, i + wc);
                    break;
                case 6:
                    memberNames[(a(1), a(2))] = Str(w, i + 3, i + wc);
                    break;
                case 15:
                    info.EntryPoints.Add(Str(w, i + 3, i + wc));
                    break;
                case 17:
                    info.Capabilities.Add(a(1));
                    break;
                case 71:
                    if (!deco.TryGetValue(a(1), out var d))
                        deco[a(1)] = d = new();
                    d[a(2)] = wc > 3 ? a(3) : 1;
                    break;
                case 72:
                    if (!memberDeco.TryGetValue((a(1), a(2)), out var md))
                        memberDeco[(a(1), a(2))] = md = new();
                    md[a(3)] = wc > 4 ? a(4) : 1;
                    break;
                case >= 19 and <= 32 when op != 31:
                    {
                        var td = new TypeDef { Op = op, W = new int[wc - 1] };
                        for (int k = 1; k < wc; k++)
                            td.W[k - 1] = a(k);
                        types[a(1)] = td;
                        break;
                    }
                case 43:
                    consts[a(2)] = (long)w[i + 3];
                    break;   // OpConstant (32-bit is enough for lengths)
                case 59:
                    vars.Add((a(2), a(1), a(3)));
                    break;
            }
            i += wc;
        }

        int Deco(int id, int d) => deco.TryGetValue(id, out var m) && m.TryGetValue(d, out var v) ? v : -1;
        int MDeco(int id, int mem, int d) => memberDeco.TryGetValue((id, mem), out var m) && m.TryGetValue(d, out var v) ? v : -1;

        int SizeOf(int type, int matrixStride)
        {
            var t = types[type];
            switch (t.Op)
            {
                case 20:
                case 21:
                case 22:
                    return 4;
                case 23:
                    return t.W[2] * SizeOf(t.W[1], 0);
                case 24:
                    return (t.W[2] - 1) * (matrixStride > 0 ? matrixStride : 16) + SizeOf(t.W[1], 0);
                case 28:
                    return (int)consts.GetValueOrDefault(t.W[2]) * Math.Max(0, Deco(type, 6));
                case 30:
                    {
                        int end = 0;
                        for (int m = 0; m < t.W.Length - 1; m++)
                            end = Math.Max(end, MDeco(type, m, 35) + SizeOf(t.W[m + 1], MDeco(type, m, 7)));
                        return (end + 15) / 16 * 16;
                    }
            }
            return 0;
        }

        void Flatten(int structType, int baseOff, string prefix, List<SpirvField> outp)
        {
            var t = types[structType];
            for (int m = 0; m < t.W.Length - 1; m++)
            {
                string mn = memberNames.GetValueOrDefault((structType, m)) ?? $"_m{m}";
                int off = baseOff + Math.Max(0, MDeco(structType, m, 35));
                int mt = t.W[m + 1];
                var tt = types[mt];
                if (tt.Op == 30)
                {
                    Flatten(mt, off, prefix + mn + ".", outp);
                    continue;
                }
                if (tt.Op == 29)
                {
                    outp.Add(new SpirvField { Path = prefix + mn, Offset = off, ArrayStride = Deco(mt, 6), RuntimeArray = true, MatrixStride = Math.Max(0, MDeco(structType, m, 7)), Size = SizeOf(tt.W[1], MDeco(structType, m, 7)) });
                    continue;
                }
                if (tt.Op == 28)
                {
                    int len = (int)consts.GetValueOrDefault(tt.W[2]);
                    int stride = Deco(mt, 6);
                    var et = types[tt.W[1]];
                    if (et.Op == 30)
                    {
                        for (int k = 0; k < len; k++)
                            Flatten(tt.W[1], off + k * stride, $"{prefix}{mn}[{k}].", outp);
                        continue;
                    }
                    outp.Add(new SpirvField { Path = prefix + mn, Offset = off, ArrayLength = len, ArrayStride = stride, MatrixStride = Math.Max(0, MDeco(structType, m, 7)), Size = SizeOf(tt.W[1], MDeco(structType, m, 7)) });
                    continue;
                }
                outp.Add(new SpirvField { Path = prefix + mn, Offset = off, MatrixStride = Math.Max(0, MDeco(structType, m, 7)), Size = SizeOf(mt, MDeco(structType, m, 7)) });
            }
        }

        foreach (var (id, ptr, storage) in vars)
        {
            if (!types.TryGetValue(ptr, out var pt) || pt.Op != 32)
                continue;
            int ty = pt.W[2];
            if (storage is 1 or 3)
            {
                var iv = new SpirvInterfaceVar { Name = names.GetValueOrDefault(id) ?? "", Location = Deco(id, 30), BuiltIn = Deco(id, 11), Flat = Deco(id, 14) >= 0, NoPerspective = Deco(id, 13) >= 0, Centroid = Deco(id, 16) >= 0 };
                if (types.TryGetValue(ty, out var it) && it.Op == 30 && memberDeco.ContainsKey((ty, 0)) && MDeco(ty, 0, 11) >= 0)
                    iv.BuiltIn = MDeco(ty, 0, 11);   // gl_PerVertex
                (storage == 1 ? info.Inputs : info.Outputs).Add(iv);
                continue;
            }
            if (storage is not (0 or 2 or 9 or 12))
                continue;
            var r = new SpirvResource { Name = names.GetValueOrDefault(id) ?? "", Set = Deco(id, 34), Binding = Deco(id, 33) };
            var t = types[ty];
            if (t.Op == 28)
            {
                r.ArraySize = (int)consts.GetValueOrDefault(t.W[2]);
                ty = t.W[1];
                t = types[ty];
            }
            r.TypeName = names.GetValueOrDefault(ty) ?? "";
            switch (t.Op)
            {
                case 30:
                    r.Kind = storage == 9 ? SpirvResourceKind.PushConstant : storage == 12 || Deco(ty, 3) >= 0 ? SpirvResourceKind.StorageBuffer : SpirvResourceKind.UniformBuffer;
                    Flatten(ty, 0, "", r.Fields);
                    r.Size = SizeOf(ty, 0);
                    r.ReadOnly = Deco(id, 24) >= 0 || (t.W.Length > 1 && Enumerable.Range(0, t.W.Length - 1).All(m => MDeco(ty, m, 24) >= 0));   // NonWritable
                    break;
                case 25:
                    r.Kind = SpirvResourceKind.Texture;
                    r.ImageDim = t.W[2];
                    r.ImageDepth = t.W[3];
                    r.ImageArrayed = t.W[4] != 0;
                    break;
                case 26:
                    r.Kind = SpirvResourceKind.Sampler;
                    break;
                case 27:
                    {
                        r.Kind = SpirvResourceKind.CombinedImageSampler;
                        var im = types[t.W[1]];
                        r.ImageDim = im.W[2];
                        r.ImageDepth = im.W[3];
                        r.ImageArrayed = im.W[4] != 0;
                        break;
                    }
                default:
                    r.Kind = SpirvResourceKind.Other;
                    break;
            }
            info.Resources.Add(r);
        }
        return info;
    }

    private static string Str(uint[] w, int s, int e)
    {
        var bytes = new List<byte>();
        for (int i = s; i < e; i++)
            for (int k = 0; k < 4; k++)
            {
                byte b = (byte)(w[i] >> (8 * k));
                if (b == 0)
                    return Encoding.UTF8.GetString(bytes.ToArray());
                bytes.Add(b);
            }
        return Encoding.UTF8.GetString(bytes.ToArray());
    }
}

/// <summary>[webgpu] Cross-check a <see cref="TranslatedProgram"/>'s <see cref="ProgramLayout"/> against its SPIR-V:
/// block bindings/names, every std140 offset/stride/size, texture/sampler bindings, storage buffers (std430 element
/// stride, read-only) and interface locations.</summary>
public static class ProgramLayoutCheck
{
    public static List<string> Verify(TranslatedProgram p)
    {
        var mm = new List<string>();
        if (p.SpirvVertex != null)
            VerifyStage(p, SpirvReflect.Parse(p.SpirvVertex), ShaderStages.Vertex, mm);
        if (p.SpirvFragment != null)
            VerifyStage(p, SpirvReflect.Parse(p.SpirvFragment), ShaderStages.Fragment, mm);
        return mm;
    }

    private static string Clean(string n) => n.Replace("_bdvR", "").Replace("_bdvB", "");

    private static readonly int[] DimOf = { 1, 1, 2, 3, 3 };   // TextureDim (D2, D2Array, D3, Cube, CubeArray) → SPIR-V Dim (1 = 2D, 2 = 3D, 3 = Cube)

    public static void VerifyStage(TranslatedProgram p, SpirvModuleInfo info, ShaderStages stage, List<string> mm)
    {
        string sl = stage == ShaderStages.Vertex ? "VS" : "FS";
        var L = p.Layout;
        foreach (var r in info.Resources)
        {
            if (r.Kind == SpirvResourceKind.UniformBuffer)
            {
                if (r.Set is not (ProgramLayout.FrameGroup or ProgramLayout.MaterialGroup or ProgramLayout.ObjectGroup))
                {
                    mm.Add($"{sl}: uniform block {r.TypeName} in set {r.Set}");
                    continue;
                }
                var b = L.Blocks.FirstOrDefault(x => x.Group == r.Set && x.Binding == r.Binding);
                if (b == null)
                {
                    mm.Add($"{sl}: uniform block {r.TypeName} at binding {r.Binding} not in the layout");
                    continue;
                }
                if (r.TypeName != "" && b.Name != r.TypeName)
                    mm.Add($"{sl}: set {r.Set} binding {r.Binding} is {r.TypeName} in SPIR-V, {b.Name} in the layout");
                if ((b.Stages & stage) == 0)
                    mm.Add($"{sl}: block {b.Name} used but Stages = {b.Stages}");
                if (r.Size > b.Size)
                    mm.Add($"{sl}: {b.Name} size {b.Size} (C#) < {r.Size} (SPIR-V)");
                // struct tail padding added for naga (_bdvPad*): drop SPIR-V leaves that overlap no C# leaf
                var occupied = new List<(int S, int E)>();
                foreach (var lf in b.Fields)
                    for (int e = 0; e < Math.Max(1, lf.ArrayLength); e++)
                        occupied.Add((lf.Offset + e * lf.ArrayStride, lf.Offset + e * lf.ArrayStride + lf.Size));
                r.Fields.RemoveAll(f => f.Path.Contains("_bdvPad") || (f.ArrayLength == 0 && f.Size <= 4 && !occupied.Any(o => f.Offset < o.E && f.Offset + f.Size > o.S) && !b.Fields.Any(lf => lf.Offset == f.Offset)));
                if (r.Fields.Any(f => f.Path.StartsWith("_m") || f.Path.Contains("._m")))
                {
                    // optimised SPIR-V has no member names: compare leaves positionally (same flattening order)
                    if (r.Fields.Count != b.Fields.Count)
                        mm.Add($"{sl}: {b.Name} has {b.Fields.Count} leaves (C#) vs {r.Fields.Count} (SPIR-V)");
                    for (int k = 0; k < Math.Min(r.Fields.Count, b.Fields.Count); k++)
                    {
                        var f = r.Fields[k];
                        var lf = b.Fields[k];
                        if (lf.Columns > 1 && lf.Components == 2 && lf.ArrayLength == 0 && f.ArrayLength == lf.Columns && f.ArrayStride == 16 && f.Offset == lf.Offset)
                            continue;   // matCx2 → vec4[C]
                        if (lf.Offset != f.Offset || lf.ArrayLength != f.ArrayLength || (f.ArrayLength > 0 && lf.ArrayStride != f.ArrayStride) || (f.MatrixStride > 0 && lf.MatrixStride != f.MatrixStride))
                            mm.Add($"{sl}: {b.Name}.{lf.Name} (leaf {k}) offset/len/stride {lf.Offset}/{lf.ArrayLength}/{lf.ArrayStride} (C#) vs {f.Offset}/{f.ArrayLength}/{f.ArrayStride} (SPIR-V)");
                    }
                    continue;
                }
                var seen = new HashSet<string>();
                foreach (var f in r.Fields)
                {
                    var path = Clean(f.Path);
                    seen.Add(path);
                    var lf = b.Find(path);
                    if (lf == null && path.EndsWith("_bdvM") && b.Find(path[..^5]) is { } m2 && m2.Offset == f.Offset && f.ArrayStride == 16)
                    {
                        seen.Add(m2.Name);
                        continue;
                    }
                    if (lf == null)
                    {
                        mm.Add($"{sl}: {b.Name}.{path} missing from the layout");
                        continue;
                    }
                    if (lf.Offset != f.Offset)
                        mm.Add($"{sl}: {b.Name}.{path} offset {lf.Offset} (C#) vs {f.Offset} (SPIR-V)");
                    if (lf.ArrayLength != f.ArrayLength)
                        mm.Add($"{sl}: {b.Name}.{path} array length {lf.ArrayLength} vs {f.ArrayLength}");
                    if (f.ArrayLength > 0 && lf.ArrayStride != f.ArrayStride)
                        mm.Add($"{sl}: {b.Name}.{path} array stride {lf.ArrayStride} vs {f.ArrayStride}");
                    if (f.MatrixStride > 0 && lf.MatrixStride != f.MatrixStride)
                        mm.Add($"{sl}: {b.Name}.{path} matrix stride {lf.MatrixStride} vs {f.MatrixStride}");
                }
                foreach (var lf in b.Fields)
                if (!seen.Contains(lf.Name))
                    mm.Add($"{sl}: {b.Name}.{lf.Name} not in SPIR-V");
            }
            else if (r.Set == ProgramLayout.TextureGroup)
            {
                if (r.Kind == SpirvResourceKind.Texture)
                {
                    var t = L.Textures.FirstOrDefault(x => x.TextureBinding == r.Binding);
                    if (t == null)
                    {
                        mm.Add($"{sl}: texture {r.Name} at binding {r.Binding} not in the layout");
                        continue;
                    }
                    if ((t.Stages & stage) == 0)
                        mm.Add($"{sl}: texture {t.Name} used but Stages = {t.Stages}");
                    bool arrayed = t.Dim is TextureDim.D2Array or TextureDim.CubeArray;
                    if (DimOf[(int)t.Dim] != r.ImageDim || arrayed != r.ImageArrayed)
                        mm.Add($"{sl}: texture {t.Name} dim {t.Dim} vs SPIR-V Dim {r.ImageDim} arrayed {r.ImageArrayed}");
                }
                else if (r.Kind == SpirvResourceKind.Sampler)
                {
                    var t = L.Textures.FirstOrDefault(x => x.SamplerBinding == r.Binding);
                    if (t == null)
                    {
                        mm.Add($"{sl}: sampler {r.Name} at binding {r.Binding} not in the layout");
                        continue;
                    }
                    if ((t.Stages & stage) == 0)
                        mm.Add($"{sl}: sampler {t.Name} used but Stages = {t.Stages}");
                }
                else
                    mm.Add($"{sl}: set 1 binding {r.Binding} is a {r.Kind}");
            }
            else if (r.Set == ProgramLayout.StorageGroup)
            {
                if (r.Kind != SpirvResourceKind.StorageBuffer)
                {
                    mm.Add($"{sl}: set {ProgramLayout.StorageGroup} binding {r.Binding} is a {r.Kind}");
                    continue;
                }
                var b = L.StorageBuffers.FirstOrDefault(x => x.Binding == r.Binding);
                if (b == null)
                {
                    mm.Add($"{sl}: storage buffer {r.TypeName} at binding {r.Binding} not in the layout");
                    continue;
                }
                if (r.TypeName != "" && r.TypeName != b.BlockName)
                    mm.Add($"{sl}: set {ProgramLayout.StorageGroup} binding {r.Binding} is {r.TypeName} in SPIR-V, {b.BlockName} in the layout");
                if ((b.Stages & stage) == 0)
                    mm.Add($"{sl}: storage buffer {b.Name} used but Stages = {b.Stages}");
                if (!r.ReadOnly)
                    mm.Add($"{sl}: storage buffer {b.Name} is not read-only in SPIR-V");
                // one std430 runtime array of 16-byte texels at offset 0 (member names may be stripped by -O)
                if (r.Fields.Count != 1 || !r.Fields[0].RuntimeArray || r.Fields[0].Offset != 0 || r.Fields[0].ArrayStride != b.ElementStride)
                    mm.Add($"{sl}: storage buffer {b.Name}: SPIR-V has {string.Join(", ", r.Fields.Select(f => $"{f.Path}@{f.Offset}{(f.RuntimeArray ? "[]" : "")} stride {f.ArrayStride}"))}, layout {b.ElementType} {b.ArrayName}[] stride {b.ElementStride}");
            }
            else
                mm.Add($"{sl}: resource {r.Name} in set {r.Set} binding {r.Binding}");
        }
        // split array/matrix varyings arrive as name_bdvV<slot> at location + slot
        InterfaceVar? Varying(List<InterfaceVar> list, SpirvInterfaceVar v, out bool ok)
        {
            var m = System.Text.RegularExpressions.Regex.Match(v.Name, @"^(.*)_bdvV(\d+)$");
            string n = m.Success ? m.Groups[1].Value : Clean(v.Name);
            int slot = m.Success ? int.Parse(m.Groups[1 + 1].Value) : 0;
            var vi = v.Name == "" ? list.FirstOrDefault(x => v.Location >= x.Location && v.Location < x.Location + x.Locations) : list.FirstOrDefault(x => x.Name == n);
            ok = vi != null && (v.Name == "" || vi.Location + slot == v.Location);
            return vi;
        }
        foreach (var v in info.Inputs.Where(v => v.BuiltIn < 0))
        {
            if (stage == ShaderStages.Vertex)
            {
                // a matrix input arrives as one vecN per column (name_bdvC<k> at location + k)
                var m = System.Text.RegularExpressions.Regex.Match(v.Name, @"^(.*)_bdvC(\d)$");
                string n = m.Success ? m.Groups[1].Value : Clean(v.Name);
                int col = m.Success ? int.Parse(m.Groups[2].Value) : 0;
                var vi = v.Name == "" ? L.VertexInputs.FirstOrDefault(x => v.Location >= x.Location && v.Location < x.Location + x.Locations) : L.VertexInputs.FirstOrDefault(x => x.Name == n);
                if (vi == null || (v.Name != "" && vi.Location + col != v.Location))
                    mm.Add($"VS: input {v.Name}@{v.Location} vs layout {(vi == null ? "missing" : vi.Location.ToString())}");
            }
            else
            {
                var vi = Varying(L.Varyings, v, out bool ok);
                if (!ok)
                    mm.Add($"FS: input {v.Name}@{v.Location} vs layout {(vi == null ? "missing" : vi.Location.ToString())}");
            }
        }
        foreach (var v in info.Outputs.Where(v => v.BuiltIn < 0))
        {
            var list = stage == ShaderStages.Vertex ? L.Varyings : L.FragmentOutputs;
            var vi = Varying(list, v, out bool ok);
            if (!ok)
                mm.Add($"{sl}: output {v.Name}@{v.Location} vs layout {(vi == null ? "missing" : vi.Location.ToString())}");
        }
    }
}
