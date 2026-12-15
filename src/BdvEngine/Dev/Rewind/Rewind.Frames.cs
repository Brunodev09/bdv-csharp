using BdvEngine.Rhi;
using BdvEngine.Rhi.WebGpu;
using BdvEngine.Rhi.WebGpu.Native;

namespace BdvEngine.Dev;

/// <summary>[rewind] The picture of the last seconds: the back buffer copied into a ring of readbacks in the frame's own encoder
/// (as <see cref="FrameRec"/>: never waited for), shrunk to <see cref="Rewind.Width"/> px while copied out, JPEG-encoded on the
/// thread pool, kept in memory (~30 MB for 30 s at 15 fps). At a pause one frame is taken at full size: pause.jpg.</summary>
public static unsafe partial class Rewind
{
    private const int Slots = 6;
    private enum St { Free, Recorded, Mapping }
    private sealed class Slot
    {
        public GpuReadback? Rb; public St State; public long SubmitAt; public int Frame; public double T;
        public int W, H, Padded; public string? FullTo, FullEv;
    }
    private static readonly Slot[] _slots = new Slot[Slots];
    internal readonly record struct Pic(int Frame, double T, byte[] Jpeg);
    private static readonly List<Pic> _pics = new();
    private static readonly object _picLock = new();
    private static double _lastPic = -1e9;
    /// <summary>One frame at full size to this file (pause.jpg at a pause; a "shot" asked by the app or a tool), then the event.</summary>
    private static string? _wantFull, _wantFullEv = "pauseShot";
    private static string? _shotTo;
    private static int _shotIn;
    private static int _encoding;

    private static void FramesTick(RhiGl rhi, GpuTexture bb)
    {
        // what arrived, oldest first
        while (true)
        {
            Slot? next = null;
            foreach (var s in _slots)
                if (s != null && s.State is St.Recorded or St.Mapping && (next == null || s.Frame < next.Frame))
                    next = s;
            if (next == null)
                break;
            if (next.State == St.Recorded)
            {
                if (rhi.SubmitCount <= next.SubmitAt)
                    break;
                rhi.FinishPending();
                next.Rb!.BeginMap((ulong)(next.Padded * next.H));
                next.State = St.Mapping;
            }
            if (!next.Rb!.Poll())
                break;
            Arrived(next);
            next.State = St.Free;
        }
        double now = Now;
        if (_shotTo != null && --_shotIn <= 0 && _wantFull == null)
        {
            _wantFull = _shotTo;   // (a frame later than asked: the overlay — banner, pins — is in it)
            _wantFullEv = "shot";
            _shotTo = null;
        }
        bool full = _wantFull != null;
        bool due = !Paused && now - _lastPic >= 1.0 / Fps - 0.002;
        if (!full && !due)
            return;
        if (!full && Volatile.Read(ref _encoding) > 8)
            return;   // (the encoder is behind: skip a picture rather than queue up)
        Slot? free = null;
        for (int i = 0; i < Slots; i++)
        {
            _slots[i] ??= new Slot();
            if (_slots[i].State == St.Free) { free = _slots[i]; break; }
        }
        if (free == null)
            return;
        int w = bb.Width, h = bb.Height, padded = (w * 4 + 255) & ~255;
        ulong need = (ulong)(padded * h);
        if (free.Rb == null || free.Rb.Capacity < need)
        {
            free.Rb?.Dispose();
            free.Rb = rhi.Device.CreateReadback(need, "rewind");
            if (free.Rb == null)
                return;
        }
        var enc = (WgpuCommandEncoder)rhi.ComputeEncoder();
        var src = new WGPUTexelCopyTextureInfo { Texture = ((WgpuTexture)bb).Handle, MipLevel = 0, Aspect = WGPUTextureAspect.All };
        var dst = new WGPUTexelCopyBufferInfo { Buffer = ((WgpuBuffer)free.Rb.Staging).Handle, Layout = new WGPUTexelCopyBufferLayout { Offset = 0, BytesPerRow = (uint)padded, RowsPerImage = (uint)h } };
        var ext = new WGPUExtent3D { Width = (uint)w, Height = (uint)h, DepthOrArrayLayers = 1 };
        Wgpu.CommandEncoderCopyTextureToBuffer(enc.Handle, &src, &dst, &ext);
        free.State = St.Recorded;
        free.SubmitAt = rhi.SubmitCount;
        free.Frame = _frame;
        free.T = now;
        free.W = w;
        free.H = h;
        free.Padded = padded;
        free.FullTo = full ? _wantFull : null;
        free.FullEv = full ? _wantFullEv : null;
        if (full)
            _wantFull = null;
        else
            _lastPic = now - _lastPic > 2.0 / Fps ? now : _lastPic + 1.0 / Fps;   // (on average Fps, whatever the frame rate)
    }

    /// <summary>A frame's pixels arrived (mapped): copy them out, shrunk (rows bottom-up, as the back buffer), and encode on a worker.</summary>
    private static int[] _cols = Array.Empty<int>();
    private static int _colsW;

    private static void Arrived(Slot s)
    {
        var d = s.Rb!.Data;
        int ow = s.FullTo != null ? s.W : Math.Min(Width, s.W);
        int oh = Math.Max(1, (int)((long)s.H * ow / s.W));
        // (2026-12-11: a column table instead of a division per pixel, and a pooled buffer instead of a 1.5 MB array per picture)
        if (_cols.Length != ow || _colsW != s.W)
        {
            _cols = new int[ow];
            _colsW = s.W;
            for (int x = 0; x < ow; x++)
                _cols[x] = (int)((long)x * s.W / ow) * 4;
        }
        var cols = _cols;
        var rgb = System.Buffers.ArrayPool<byte>.Shared.Rent(ow * oh * 3);
        for (int y = 0; y < oh; y++)
        {
            int sy = s.H - 1 - (int)((long)y * s.H / oh);
            var src = d.Slice(sy * s.Padded, s.W * 4);
            int o = y * ow * 3;
            for (int x = 0; x < ow; x++)
            {
                int p = cols[x];
                rgb[o] = src[p];
                rgb[o + 1] = src[p + 1];
                rgb[o + 2] = src[p + 2];
                o += 3;
            }
        }
        int frame = s.Frame;
        double t = s.T;
        string? fullTo = s.FullTo, fullEv = s.FullEv;
        Interlocked.Increment(ref _encoding);
        Task.Run(() =>
        {
            try
            {
                using var ms = new MemoryStream(ow * oh / 4);
                new StbImageWriteSharp.ImageWriter().WriteJpg(rgb, ow, oh, StbImageWriteSharp.ColorComponents.RedGreenBlue, ms, fullTo != null ? 90 : Quality);
                System.Buffers.ArrayPool<byte>.Shared.Return(rgb);
                var jpg = ms.ToArray();
                if (fullTo != null)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(fullTo)!);
                    File.WriteAllBytes(fullTo, jpg);
                    Send(new System.Text.Json.Nodes.JsonObject { ["ev"] = fullEv ?? "shot", ["capture"] = CaptureId, ["path"] = fullTo, ["w"] = ow, ["h"] = oh });
                    return;
                }
                lock (_picLock)
                {
                    // in order (encodes can finish out of order)
                    int at = _pics.Count;
                    while (at > 0 && _pics[at - 1].Frame > frame)
                        at--;
                    _pics.Insert(at, new Pic(frame, t, jpg));
                    double keepFrom = t - Secs - 1;
                    int drop = 0;
                    while (drop < _pics.Count && _pics[drop].T < keepFrom)
                        drop++;
                    if (drop > 0)
                        _pics.RemoveRange(0, drop);
                }
            }
            catch (Exception ex) { Console.WriteLine($"[rewind] encode failed: {ex.Message}"); }
            finally { Interlocked.Decrement(ref _encoding); }
        });
    }

    /// <summary>The pictures from <paramref name="fromT"/> on (a copy: the ring keeps going after a resume).</summary>
    private static List<Pic> FramesCopy(double fromT)
    {
        lock (_picLock)
            return _pics.Where(p => p.T >= fromT).ToList();
    }
}
