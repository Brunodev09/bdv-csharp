namespace BdvEngine;

/// <summary>A compressed audio format the engine decodes natively.</summary>
public enum AudioFormat
{
    Unknown, Wav, Mp3, Vorbis
}

/// <summary>
/// A streaming audio decoder: open it on bytes or a stream, pull PCM out of it a block at a time, seek. Decoding is
/// allocation-free after construction (every buffer is sized when the decoder opens), so a decoder can feed a voice
/// on the mixer thread. <see cref="AudioCodecs"/> opens the right one for a file and decodes whole clips (in parallel
/// for long ones).
///
/// <para>Output is float, nominally [-1, 1] and not clipped (lossy decoders overshoot a little on loud material; Web
/// Audio's <c>decodeAudioData</c> clips, the engine keeps the headroom). <see cref="Length"/> is exact when the file
/// says it (MP3 Xing/LAME gapless info, Vorbis granule positions, WAV); otherwise it is -1 until the decoder has seen
/// the end.</para>
/// </summary>
public abstract class AudioDecoder : IDisposable
{
    /// <summary>Samples per second of the decoded audio.</summary>
    public int SampleRate
    {
        get; protected set;
    }
    /// <summary>Channel count (MP3: 1 or 2; Vorbis: up to 8).</summary>
    public int Channels
    {
        get; protected set;
    }
    /// <summary>Total frames (samples per channel) after gapless trimming; -1 when unknown.</summary>
    public long Length { get; protected set; } = -1;
    /// <summary>The frame the next read returns.</summary>
    public long Position
    {
        get; protected set;
    }
    /// <summary>Which format this decoder reads.</summary>
    public abstract AudioFormat Format
    {
        get;
    }

    /// <summary>The block the format decoded last (channel-planar), and the part of it not read yet.</summary>
    protected float[][] Block = Array.Empty<float[]>();
    protected int BlockOffset, BlockCount;

    /// <summary>Decode the next block into <see cref="Block"/> and set <see cref="BlockOffset"/> /
    /// <see cref="BlockCount"/> (gapless trimming applied). Returns false at the end of the stream.</summary>
    protected abstract bool DecodeBlock();

    /// <summary>Move to <paramref name="frame"/> (clamped to the stream). Sample-exact.</summary>
    public abstract void Seek(long frame);

    private bool Fill()
    {
        while (BlockOffset >= BlockCount)
            if (!DecodeBlock())
                return false;
        return true;
    }

    /// <summary>Decode up to <c>left.Length</c> frames, channel-planar. Mono decoders write only
    /// <paramref name="left"/>; for stereo <paramref name="right"/> must be as long as <paramref name="left"/>. More
    /// channels: <see cref="ReadPlanar(float[][], int, int)"/>. Returns frames written; 0 = end of stream.</summary>
    public int ReadPlanar(Span<float> left, Span<float> right)
    {
        int done = 0, want = left.Length;
        while (done < want && Fill())
        {
            int n = Math.Min(want - done, BlockCount - BlockOffset);
            Block[0].AsSpan(BlockOffset, n).CopyTo(left.Slice(done));
            if (Channels > 1 && right.Length > 0)
                Block[1].AsSpan(BlockOffset, n).CopyTo(right.Slice(done));
            BlockOffset += n;
            done += n;
            Position += n;
        }
        return done;
    }

    /// <summary>Planar read for any channel count: <paramref name="count"/> frames into each
    /// <c>channels[c][offset..]</c>. Returns frames written; 0 = end.</summary>
    public int ReadPlanar(float[][] channels, int offset, int count)
    {
        int done = 0;
        while (done < count && Fill())
        {
            int n = Math.Min(count - done, BlockCount - BlockOffset);
            for (int c = 0; c < Channels && c < channels.Length; c++)
                Array.Copy(Block[c], BlockOffset, channels[c], offset + done, n);
            BlockOffset += n;
            done += n;
            Position += n;
        }
        return done;
    }

    /// <summary>Decode up to <c>interleaved.Length / Channels</c> frames, interleaved. Returns frames written; 0 = end.</summary>
    public int Read(Span<float> interleaved)
    {
        int ch = Channels, want = interleaved.Length / ch, done = 0;
        while (done < want && Fill())
        {
            int n = Math.Min(want - done, BlockCount - BlockOffset);
            if (ch == 1)
                Block[0].AsSpan(BlockOffset, n).CopyTo(interleaved.Slice(done));
            else
            {
                var dst = interleaved.Slice(done * ch, n * ch);
                for (int c = 0; c < ch; c++)
                {
                    var src = Block[c].AsSpan(BlockOffset, n);
                    for (int i = 0, j = c; i < n; i++, j += ch)
                        dst[j] = src[i];
                }
            }
            BlockOffset += n;
            done += n;
            Position += n;
        }
        return done;
    }

    /// <summary>Skip <paramref name="frames"/> frames by decoding them (used after a coarse seek).</summary>
    protected void Discard(long frames)
    {
        while (frames > 0 && Fill())
        {
            int n = (int)Math.Min(frames, BlockCount - BlockOffset);
            BlockOffset += n;
            frames -= n;
            Position += n;
        }
    }

    public virtual void Dispose()
    {
    }
}

/// <summary>Bytes of an encoded file, either whole in memory or read from a stream in a sliding window — so a long
/// file streams with a buffer of a few tens of KB.</summary>
internal sealed class ByteSource : IDisposable
{
    private readonly Stream? _stream;
    private readonly bool _own;
    /// <summary>The window: <c>Buf[0 .. Count)</c> holds file bytes <c>[Base, Base + Count)</c>.</summary>
    public byte[] Buf;
    public long Base;
    public int Count;
    /// <summary>Total length of the file (stream length or array length).</summary>
    public readonly long Length;

    public ByteSource(byte[] data)
    {
        Buf = data;
        Count = data.Length;
        Length = data.Length;
    }

    public ByteSource(Stream s, bool own, int window = 1 << 16)
    {
        _stream = s;
        _own = own;
        Buf = new byte[window];
        Length = s.CanSeek ? s.Length : long.MaxValue;
        Base = s.CanSeek ? s.Position : 0;
        if (s.CanSeek && Base != 0)
        {
            s.Position = 0;
            Base = 0;
        }
        Count = 0;
    }

    public bool InMemory => _stream == null;

    /// <summary>Make file bytes [pos, pos + need) available in <see cref="Buf"/>; returns the index of <paramref name="pos"/>
    /// in Buf and the number of bytes available from there (may be less than need at the end of the file).</summary>
    public int Ensure(long pos, int need, out int avail)
    {
        if (_stream == null)
        {
            avail = (int)Math.Max(0, Math.Min(need, Length - pos));
            return (int)pos;
        }
        if (pos < Base || pos + need > Base + Count)
        {
            if (need > Buf.Length)
                Array.Resize(ref Buf, need);
            if (pos >= Base && pos < Base + Count)
            {
                // slide: keep the tail, refill after it
                int keep = (int)(Base + Count - pos);
                Buffer.BlockCopy(Buf, (int)(pos - Base), Buf, 0, keep);
                Base = pos;
                Count = keep;
            }
            else
            {
                if (!_stream.CanSeek && pos != Base + Count)
                    throw new NotSupportedException("seek on a non-seekable stream");
                if (_stream.CanSeek)
                    _stream.Position = pos;
                Base = pos;
                Count = 0;
            }
            while (Count < Buf.Length)
            {
                int r = _stream.Read(Buf, Count, Buf.Length - Count);
                if (r <= 0)
                    break;
                Count += r;
            }
        }
        avail = (int)Math.Max(0, Math.Min(need, Base + Count - pos));
        return (int)(pos - Base);
    }

    public void Dispose()
    {
        if (_own)
            _stream?.Dispose();
    }
}
