using System.Buffers.Binary;
using System.IO.Compression;

namespace BdvLive;

/// <summary>Fast PNG writer for captures: bottom-up GL rows in, top-down PNG out (Sub filter + native zlib at
/// its fastest level — ~10x quicker than a managed encoder on a 1600×900 frame).</summary>
static class Png
{
    public static void SaveBottomUpRgba(string path, byte[] rgba, int w, int h)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        int stride = w * 4;
        var raw = new byte[(stride + 1) * h];
        for (int y = 0; y < h; y++)
        {
            int src = (h - 1 - y) * stride, dst = y * (stride + 1);
            raw[dst] = 1;   // Sub
            var s = rgba.AsSpan(src, stride);
            var d = raw.AsSpan(dst + 1, stride);
            s[..4].CopyTo(d);
            for (int i = 4; i < stride; i++) d[i] = (byte)(s[i] - s[i - 4]);
        }
        using var idat = new MemoryStream(raw.Length / 3);
        using (var z = new ZLibStream(idat, CompressionLevel.Fastest, leaveOpen: true)) z.Write(raw);

        using var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read, 1 << 16);
        fs.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        Span<byte> ihdr = stackalloc byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr, w);
        BinaryPrimitives.WriteInt32BigEndian(ihdr[4..], h);
        ihdr[8] = 8; ihdr[9] = 6; ihdr[10] = 0; ihdr[11] = 0; ihdr[12] = 0;   // 8-bit RGBA
        Chunk(fs, "IHDR", ihdr);
        Chunk(fs, "IDAT", idat.GetBuffer().AsSpan(0, (int)idat.Length));
        Chunk(fs, "IEND", ReadOnlySpan<byte>.Empty);
    }

    private static void Chunk(Stream s, string type, ReadOnlySpan<byte> data)
    {
        Span<byte> hdr = stackalloc byte[8];
        BinaryPrimitives.WriteInt32BigEndian(hdr, data.Length);
        for (int i = 0; i < 4; i++) hdr[4 + i] = (byte)type[i];
        s.Write(hdr);
        s.Write(data);
        uint crc = Crc(0xFFFFFFFFu, hdr[4..]);
        crc = Crc(crc, data) ^ 0xFFFFFFFFu;
        Span<byte> c = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(c, crc);
        s.Write(c);
    }

    private static readonly uint[] Table = MakeTable();
    private static uint[] MakeTable()
    {
        var t = new uint[256];
        for (uint n = 0; n < 256; n++) { uint c = n; for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1; t[n] = c; }
        return t;
    }
    private static uint Crc(uint crc, ReadOnlySpan<byte> data)
    {
        foreach (var b in data) crc = Table[(crc ^ b) & 0xFF] ^ (crc >> 8);
        return crc;
    }
}
