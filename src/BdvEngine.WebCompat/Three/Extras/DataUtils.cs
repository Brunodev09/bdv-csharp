namespace BdvEngine.Three;

/// <summary>three.js <c>DataUtils</c>: half-float packing for <c>HalfFloatType</c> DataTextures and attributes, with three's
/// own tables (truncating, bit-identical to r186).</summary>
public static class DataUtils
{
    private static readonly uint[] BaseTable = new uint[512], ShiftTable = new uint[512];
    private static readonly uint[] MantissaTable = new uint[2048], ExponentTable = new uint[64], OffsetTable = new uint[64];

    static DataUtils()
    {
        for (int i = 0; i < 256; ++i)
        {
            int e = i - 127;
            if (e < -27)
            {
                BaseTable[i] = 0x0000;
                BaseTable[i | 0x100] = 0x8000;
                ShiftTable[i] = 24;
                ShiftTable[i | 0x100] = 24;
            }
            else if (e < -14)
            {
                BaseTable[i] = (uint)(0x0400 >> (-e - 14));
                BaseTable[i | 0x100] = (uint)((0x0400 >> (-e - 14)) | 0x8000);
                ShiftTable[i] = (uint)(-e - 1);
                ShiftTable[i | 0x100] = (uint)(-e - 1);
            }
            else if (e <= 15)
            {
                BaseTable[i] = (uint)((e + 15) << 10);
                BaseTable[i | 0x100] = (uint)(((e + 15) << 10) | 0x8000);
                ShiftTable[i] = 13;
                ShiftTable[i | 0x100] = 13;
            }
            else if (e < 128)
            {
                BaseTable[i] = 0x7c00;
                BaseTable[i | 0x100] = 0xfc00;
                ShiftTable[i] = 24;
                ShiftTable[i | 0x100] = 24;
            }
            else
            {
                BaseTable[i] = 0x7c00;
                BaseTable[i | 0x100] = 0xfc00;
                ShiftTable[i] = 13;
                ShiftTable[i | 0x100] = 13;
            }
        }
        for (int i = 1; i < 1024; ++i)
        {
            uint m = (uint)i << 13, e = 0;
            while ((m & 0x00800000) == 0)
            {
                m <<= 1;
                e -= 0x00800000;
            }
            m &= ~0x00800000u;
            e += 0x38800000;
            MantissaTable[i] = m | e;
        }
        for (int i = 1024; i < 2048; ++i)
            MantissaTable[i] = 0x38000000 + ((uint)(i - 1024) << 13);
        for (int i = 1; i < 31; ++i)
            ExponentTable[i] = (uint)i << 23;
        ExponentTable[31] = 0x47800000;
        ExponentTable[32] = 0x80000000;
        for (int i = 33; i < 63; ++i)
            ExponentTable[i] = 0x80000000 + ((uint)(i - 32) << 23);
        ExponentTable[63] = 0xc7800000;
        for (int i = 1; i < 64; ++i)
        if (i != 32)
            OffsetTable[i] = 1024;
    }

    /// <summary>A number → half-float bits (three: clamped to ±65504, truncating).</summary>
    public static ushort toHalfFloat(double val)
    {
        if (System.Math.Abs(val) > 65504)
            THREE.console.warn("DataUtils.toHalfFloat(): Value out of range.");
        val = System.Math.Clamp(val, -65504, 65504);
        uint f = BitConverter.SingleToUInt32Bits((float)val);
        uint e = (f >> 23) & 0x1ff;
        return (ushort)(BaseTable[e] + ((f & 0x007fffff) >> (int)ShiftTable[e]));
    }

    /// <summary>Half-float bits → number.</summary>
    public static double fromHalfFloat(double val)
    {
        uint v = (uint)val;
        uint m = v >> 10;
        return BitConverter.UInt32BitsToSingle(MantissaTable[OffsetTable[m] + (v & 0x3ff)] + ExponentTable[m]);
    }
}
