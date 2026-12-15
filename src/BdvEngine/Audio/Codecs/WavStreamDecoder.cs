namespace BdvEngine;

/// <summary>WAV (PCM 8/16/24/32-bit, IEEE float) as an <see cref="AudioDecoder"/>: the samples are converted once on
/// open and handed out in blocks.</summary>
public sealed class WavStreamDecoder : AudioDecoder
{
    public override AudioFormat Format => AudioFormat.Wav;
    private readonly float[][] _ch;
    private long _at;

    public WavStreamDecoder(byte[] data)
    {
        var (pcm, rate, channels) = WavDecoder.DecodeFloat(data);
        SampleRate = rate;
        Channels = Math.Max(1, channels);
        int frames = pcm.Length / Channels;
        _ch = new float[Channels][];
        for (int c = 0; c < Channels; c++)
        {
            var d = _ch[c] = new float[frames];
            for (int i = 0, j = c; i < frames; i++, j += Channels)
                d[i] = pcm[j];
        }
        Length = frames;
        Block = new float[Channels][];
        for (int c = 0; c < Channels; c++)
            Block[c] = new float[4096];
    }

    protected override bool DecodeBlock()
    {
        if (_at >= Length)
            return false;
        int n = (int)Math.Min(4096, Length - _at);
        for (int c = 0; c < Channels; c++)
            Array.Copy(_ch[c], _at, Block[c], 0, n);
        _at += n;
        BlockOffset = 0;
        BlockCount = n;
        return true;
    }

    public override void Seek(long frame)
    {
        _at = Math.Clamp(frame, 0, Length);
        Position = _at;
        BlockOffset = BlockCount = 0;
    }
}
