namespace BdvEngine.Dev;

/// <summary>Screenshots of the frame being rendered, for <see cref="EvalApi.Shot"/> and <c>/eval?shot=</c>: a request made
/// during a frame is filled at the end of that frame's render (both backends; the window, an offscreen target, a hidden or a
/// hosted run alike — what the run renders, which under the editor is the whole editor). Reading the pixels happens on the main
/// thread; flipping, resizing and PNG encoding on a worker. Idle cost: one integer read per frame.</summary>
public static class FrameCapture
{
    /// <summary>A saved screenshot: where, its size, and the size of the frame it came from.</summary>
    public readonly record struct Result(string Path, int Width, int Height, int FrameWidth, int FrameHeight, int Frame);

    internal static int Pending;
    private static readonly List<(string Path, int W, int H, TaskCompletionSource<Result> Tcs)> s_requests = new();

    /// <summary>Save the frame rendered next as a PNG at <paramref name="path"/>. <paramref name="width"/> / <paramref name="height"/>:
    /// the PNG's size (0 = the frame's; one of them 0 = keep the aspect ratio).</summary>
    /// <para>[malleus-treebug] The task completes ON THE MAIN THREAD (the PNG is encoded on a worker, its completion posted back),
    /// so code awaiting it resumes on the main thread even without a synchronization context. It used to complete on the
    /// encoding worker: MALLEUS's play test then drove the game from a thread-pool thread after each screenshot, and the
    /// church's sigil textures it created there took a texture name the main thread had just handed out — the leaf atlas.</para>
    public static Task<Result> Request(string path, int width = 0, int height = 0)
    {
        var tcs = new TaskCompletionSource<Result>();   // completed on the main thread (EvalService.Post): continuations inline there
        lock (s_requests)
        {
            s_requests.Add((path, Math.Max(0, width), Math.Max(0, height), tcs));
            Pending = s_requests.Count;
        }
        return tcs.Task;
    }

    private static readonly List<TaskCompletionSource<(byte[] Rgba, int W, int H)>> s_raw = new();
    /// <summary>[malleus-gfx] The next rendered frame's pixels, raw (bottom-up RGBA, row 0 = the bottom row) — for measuring frames in
    /// code (flicker, levels) without writing a PNG. Completes on the main thread at the end of that frame.</summary>
    public static Task<(byte[] Rgba, int W, int H)> RequestPixels()
    {
        var tcs = new TaskCompletionSource<(byte[] Rgba, int W, int H)>();
        lock (s_requests)
        {
            s_raw.Add(tcs);
            Pending = s_requests.Count + s_raw.Count;
        }
        return tcs.Task;
    }
    /// <summary>Write bottom-up (or top-down) RGBA as a PNG — for pictures made in code (heat maps).</summary>
    public static void WritePng(string path, byte[] rgba, int w, int h, bool bottomUp) => SavePng(path, rgba, w, h, bottomUp);

    /// <summary>The engine, at the end of a frame's render: <paramref name="read"/> returns the frame as bottom-up RGBA (row 0 =
    /// the bottom row, as glReadPixels / the WebGPU back buffer hold it).</summary>
    internal static void EndOfFrame(Func<(byte[] Rgba, int W, int H)> read)
    {
        if (Volatile.Read(ref Pending) == 0)
            return;
        (string Path, int W, int H, TaskCompletionSource<Result> Tcs)[] reqs;
        TaskCompletionSource<(byte[] Rgba, int W, int H)>[] raws;
        lock (s_requests)
        {
            reqs = s_requests.ToArray();
            s_requests.Clear();
            raws = s_raw.ToArray();
            s_raw.Clear();
            Pending = 0;
        }
        byte[] rgba;
        int fw, fh;
        try
        {
            (rgba, fw, fh) = read();
        }
        catch (Exception e) { foreach (var r in reqs) r.Tcs.TrySetException(e); foreach (var r in raws) r.TrySetException(e); return; }
        foreach (var r in raws)
            r.TrySetResult(((byte[])rgba.Clone(), fw, fh));   // (on the main thread, at the end of this frame)
        if (reqs.Length == 0)
            return;
        int frame = Engine.FramesRendered;
        if (fw <= 0 || fh <= 0)
        {
            foreach (var r in reqs)
                r.Tcs.TrySetException(new InvalidOperationException("nothing rendered yet"));
            return;
        }
        Task.Run(() =>
        {
            byte[]? top = null;
            foreach (var (path, w0, h0, tcs) in reqs)
            {
                try
                {
                    int w = w0, h = h0;
                    if (w == 0 && h == 0)
                    {
                        w = fw;
                        h = fh;
                    }
                    else if (w == 0)
                        w = Math.Max(1, (int)Math.Round(h * (double)fw / fh));
                    else if (h == 0)
                        h = Math.Max(1, (int)Math.Round(w * (double)fh / fw));
                    if (w == fw && h == fh)
                        SavePng(path, rgba, w, h, bottomUp: true);
                    else
                        SavePng(path, Resample(top ??= FlipRows(rgba, fw, fh), fw, fh, w, h), w, h, bottomUp: false);
                    var res = new Result(path, w, h, fw, fh, frame);
                    EvalService.Post(null, _ => tcs.TrySetResult(res), null);   // [malleus-treebug] back on the main thread
                }
                catch (Exception e) { EvalService.Post(null, _ => tcs.TrySetException(e), null); }
            }
        });
    }

    /// <summary>A fast PNG (Sub filter, the platform's zlib at its fastest level: ~10× a managed encoder on a 1600×900 frame),
    /// alpha forced opaque (a frame's cleared alpha must not punch holes in the picture).</summary>
    internal static void SavePng(string path, byte[] rgba, int w, int h, bool bottomUp)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        int stride = w * 4;
        var raw = new byte[(stride + 1) * h];
        for (int y = 0; y < h; y++)
        {
            int src = (bottomUp ? h - 1 - y : y) * stride, dst = y * (stride + 1);
            raw[dst] = 1;   // Sub
            var sp = rgba.AsSpan(src, stride);
            var d = raw.AsSpan(dst + 1, stride);
            d[0] = sp[0];
            d[1] = sp[1];
            d[2] = sp[2];
            d[3] = 255;
            for (int i = 4; i < stride; i++)
                d[i] = (byte)((i & 3) == 3 ? 0 : sp[i] - sp[i - 4]);
        }
        using var idat = new MemoryStream(raw.Length / 3);
        using (var z = new System.IO.Compression.ZLibStream(idat, System.IO.Compression.CompressionLevel.Fastest, leaveOpen: true))
            z.Write(raw);
        using var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read, 1 << 16);
        fs.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        Span<byte> ihdr = stackalloc byte[13];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(ihdr, w);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(ihdr[4..], h);
        ihdr[8] = 8;
        ihdr[9] = 6;   // 8-bit RGBA
        Chunk(fs, "IHDR", ihdr);
        Chunk(fs, "IDAT", idat.GetBuffer().AsSpan(0, (int)idat.Length));
        Chunk(fs, "IEND", ReadOnlySpan<byte>.Empty);
    }

    private static void Chunk(Stream s, string type, ReadOnlySpan<byte> data)
    {
        Span<byte> hdr = stackalloc byte[8];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(hdr, data.Length);
        for (int i = 0; i < 4; i++)
            hdr[4 + i] = (byte)type[i];
        s.Write(hdr);
        s.Write(data);
        uint crc = Crc(0xFFFFFFFFu, hdr[4..]);
        crc = Crc(crc, data) ^ 0xFFFFFFFFu;
        Span<byte> c = stackalloc byte[4];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(c, crc);
        s.Write(c);
    }

    private static readonly uint[] CrcTable = MakeCrcTable();
    private static uint[] MakeCrcTable()
    {
        var t = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            uint c = n;
            for (int k = 0; k < 8; k++)
                c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            t[n] = c;
        }
        return t;
    }
    private static uint Crc(uint crc, ReadOnlySpan<byte> data)
    {
        foreach (var b in data)
            crc = CrcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
        return crc;
    }

    private static byte[] FlipRows(byte[] src, int w, int h)
    {
        int stride = w * 4;
        var dst = new byte[stride * h];
        for (int y = 0; y < h; y++)
            Buffer.BlockCopy(src, (h - 1 - y) * stride, dst, y * stride, stride);
        return dst;
    }

    /// <summary>Area-average downscale (each output pixel = the mean of the source pixels it covers, fractional edges weighted),
    /// bilinear upscale.</summary>
    internal static byte[] Resample(byte[] src, int sw, int sh, int dw, int dh)
    {
        var dst = new byte[dw * dh * 4];
        double sx = sw / (double)dw, sy = sh / (double)dh;
        if (sx >= 1 && sy >= 1)
        {
            Parallel.For(0, dh, y =>
            {
                double y0 = y * sy, y1 = y0 + sy;
                for (int x = 0; x < dw; x++)
                {
                    double x0 = x * sx, x1 = x0 + sx;
                    double r = 0, g = 0, b = 0, a = 0, wsum = 0;
                    for (int yy = (int)y0; yy < Math.Min(sh, (int)Math.Ceiling(y1)); yy++)
                    {
                        double wy = Math.Min(y1, yy + 1) - Math.Max(y0, yy);
                        for (int xx = (int)x0; xx < Math.Min(sw, (int)Math.Ceiling(x1)); xx++)
                        {
                            double wgt = wy * (Math.Min(x1, xx + 1) - Math.Max(x0, xx));
                            int i = (yy * sw + xx) * 4;
                            r += src[i] * wgt;
                            g += src[i + 1] * wgt;
                            b += src[i + 2] * wgt;
                            a += src[i + 3] * wgt;
                            wsum += wgt;
                        }
                    }
                    int o = (y * dw + x) * 4;
                    dst[o] = (byte)Math.Round(r / wsum);
                    dst[o + 1] = (byte)Math.Round(g / wsum);
                    dst[o + 2] = (byte)Math.Round(b / wsum);
                    dst[o + 3] = (byte)Math.Round(a / wsum);
                }
            });
            return dst;
        }
        Parallel.For(0, dh, y =>
        {
            double fy = Math.Clamp((y + 0.5) * sy - 0.5, 0, sh - 1);
            int y0 = (int)fy, y1 = Math.Min(sh - 1, y0 + 1);
            double ty = fy - y0;
            for (int x = 0; x < dw; x++)
            {
                double fx = Math.Clamp((x + 0.5) * sx - 0.5, 0, sw - 1);
                int x0 = (int)fx, x1 = Math.Min(sw - 1, x0 + 1);
                double tx = fx - x0;
                for (int c = 0; c < 4; c++)
                {
                    double top = src[(y0 * sw + x0) * 4 + c] * (1 - tx) + src[(y0 * sw + x1) * 4 + c] * tx;
                    double bot = src[(y1 * sw + x0) * 4 + c] * (1 - tx) + src[(y1 * sw + x1) * 4 + c] * tx;
                    dst[(y * dw + x) * 4 + c] = (byte)Math.Round(top * (1 - ty) + bot * ty);
                }
            }
        });
        return dst;
    }
}
