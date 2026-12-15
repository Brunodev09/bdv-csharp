namespace BdvEngine.Rhi.Shaders;

/// <summary>A member of a struct or uniform block: <c>Type Name[ArrayLength]</c> (ArrayLength 0 = not an array).</summary>
public sealed record GlslMember(string Type, string Name, int ArrayLength);

/// <summary>A struct type: name + members in declaration order.</summary>
public sealed record GlslStruct(string Name, IReadOnlyList<GlslMember> Members);

/// <summary>
/// [webgpu] std140 layout rules (OpenGL 4.5 spec §7.6.2.2, as glslang implements them): scalars 4, vec2 8, vec3/vec4 16
/// aligned; arrays and matrix columns padded to 16-byte strides; structs aligned to 16 and sized to a multiple of 16.
/// Matrices are column-major (MatrixStride 16). <c>bool</c> occupies a 4-byte uint.
/// </summary>
public static class Std140
{
    private static int RoundUp(int v, int a) => (v + a - 1) / a * a;

    /// <summary>(base alignment, size) of one element of <paramref name="type"/>.</summary>
    public static (int Align, int Size) Measure(string type, IReadOnlyDictionary<string, GlslStruct> structs)
    {
        if (GlslTypes.TryBasic(type, out _, out int rows, out int cols))
        {
            if (cols > 1)
                return (16, cols * 16);                // column-major: array of `cols` vecN, stride 16
            return rows switch
            {
                1 => (4, 4),
                2 => (8, 8),
                3 => (16, 12),
                _ => (16, 16)
            };
        }
        if (structs.TryGetValue(type, out var st))
        {
            int off = 0, align = 16;
            foreach (var m in st.Members)
            {
                var (a, s) = MemberMeasure(m, structs);
                align = Math.Max(align, a);
                off = RoundUp(off, a) + s;
            }
            return (align, RoundUp(off, align));
        }
        throw new InvalidOperationException($"std140: unknown type '{type}'");
    }

    /// <summary>(alignment, total size) of a member, arrays included.</summary>
    public static (int Align, int Size) MemberMeasure(GlslMember m, IReadOnlyDictionary<string, GlslStruct> structs)
    {
        var (a, s) = Measure(m.Type, structs);
        if (m.ArrayLength <= 0)
            return (a, s);
        int ea = RoundUp(a, 16);
        int stride = RoundUp(s, ea);
        return (ea, stride * m.ArrayLength);
    }

    /// <summary>End of the last member of a struct (before the std140 rounding of the struct size to 16).</summary>
    public static int RawEnd(GlslStruct st, IReadOnlyDictionary<string, GlslStruct> structs)
    {
        int off = 0;
        foreach (var m in st.Members)
        {
            var (a, s) = MemberMeasure(m, structs);
            off = RoundUp(off, a) + s;
        }
        return off;
    }

    public static int ArrayStride(string type, IReadOnlyDictionary<string, GlslStruct> structs)
    {
        var (a, s) = Measure(type, structs);
        return RoundUp(s, RoundUp(a, 16));
    }

    /// <summary>Lay out a block: fills <see cref="UniformBlockLayout.Fields"/> (flattened to leaves, see
    /// <see cref="UniformField"/>) and <see cref="UniformBlockLayout.Size"/> (a multiple of 16).</summary>
    public static void Layout(UniformBlockLayout block, IReadOnlyList<GlslMember> members, IReadOnlyDictionary<string, GlslStruct> structs,
                              IReadOnlyDictionary<string, double[]>? defaults = null)
    {
        block.Fields.Clear();
        int end = LayoutMembers(block.Fields, members, structs, 0, "", defaults);
        block.Size = Math.Max(16, RoundUp(end, 16));
    }

    private static int LayoutMembers(List<UniformField> outp, IReadOnlyList<GlslMember> members, IReadOnlyDictionary<string, GlslStruct> structs,
                                     int baseOffset, string prefix, IReadOnlyDictionary<string, double[]>? defaults)
    {
        int off = 0;
        foreach (var m in members)
        {
            var (a, size) = MemberMeasure(m, structs);
            off = RoundUp(off, a);
            int at = baseOffset + off;
            if (structs.TryGetValue(m.Type, out var st))
            {
                if (m.ArrayLength <= 0)
                    LayoutMembers(outp, st.Members, structs, at, prefix + m.Name + ".", null);
                else
                {
                    int stride = ArrayStride(m.Type, structs);
                    for (int i = 0; i < m.ArrayLength; i++)
                        LayoutMembers(outp, st.Members, structs, at + i * stride, $"{prefix}{m.Name}[{i}].", null);
                }
            }
            else
            {
                GlslTypes.TryBasic(m.Type, out var bt, out int rows, out int cols);
                var f = new UniformField
                {
                    Name = prefix + m.Name,
                    Offset = at,
                    GlslType = m.Type,
                    BaseType = bt,
                    Components = rows,
                    Columns = cols,
                    ArrayLength = Math.Max(0, m.ArrayLength),
                    MatrixStride = cols > 1 ? 16 : 0,
                    Size = Measure(m.Type, structs).Size,
                };
                f.ArrayStride = m.ArrayLength > 0 ? ArrayStride(m.Type, structs) : 0;
                if (defaults != null && defaults.TryGetValue(prefix + m.Name, out var d))
                    f.Default = d;
                outp.Add(f);
            }
            off += size;
        }
        // struct-level rounding is applied by the caller through Measure(); the block end is the raw end
        return baseOffset + off;
    }
}
