// Chrome's AudioBus / BusChannel (platform/audio/audio_bus.cc, audio_channel.cc): per-channel
// float buffers of one render quantum with a "silent" hint (a silent channel holds zeros), and the
// WebAudio up/down-mixing rules ("speakers" and "discrete").
using System.Runtime.CompilerServices;

namespace BdvEngine.WebAudio.Internal;

internal sealed class BusChannel
{
    public readonly float[] Data;
    private bool _silent = true;

    public BusChannel(int length)
    {
        Data = new float[length];
    }

    public bool IsSilent => _silent;
    public int Length => Data.Length;

    /// <summary>The samples for writing: clears the silent hint (Chrome's <c>MutableSpan()</c>).</summary>
    public float[] Mutable
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get
        {
            _silent = false;
            return Data;
        }
    }

    public void ClearSilentFlag() => _silent = false;

    public void Zero()
    {
        if (!_silent)
        {
            Array.Clear(Data);
            _silent = true;
        }
    }

    public void CopyFrom(BusChannel src)
    {
        if (src._silent)
        {
            Zero();
            return;
        }
        Array.Copy(src.Data, Mutable, Data.Length);
    }

    public void SumFrom(BusChannel src)
    {
        if (src._silent)
            return;
        if (_silent)
        {
            CopyFrom(src);
            return;
        }
        var d = Mutable;
        var s = src.Data;
        for (int i = 0; i < d.Length; i++)
            d[i] = d[i] + s[i];
    }

    /// <summary>dest += scale·src (vDSP_vsma / Vsma).</summary>
    public unsafe void SumScaledFrom(BusChannel src, float scale)
    {
        var d = Mutable;
        var s = src.Data;
        if (Accelerate.Use)
        {
            fixed (float* ps = s, pd = d)
                Accelerate.Vsma(ps, scale, pd, d.Length);
            return;
        }
        for (int i = 0; i < d.Length; i++)
            d[i] = s[i] * scale + d[i];
    }
}

internal enum ChannelInterpretation
{
    Speakers, Discrete
}

internal sealed class AudioBus
{
    public const int MaxBusChannels = 32;
    public readonly BusChannel[] Channels;
    public readonly int Length;

    public AudioBus(int numberOfChannels, int length)
    {
        Length = length;
        Channels = new BusChannel[numberOfChannels];
        for (int i = 0; i < numberOfChannels; i++)
            Channels[i] = new BusChannel(length);
    }

    public int NumberOfChannels => Channels.Length;

    public BusChannel Channel(int i) => Channels[i];

    public bool IsSilent
    {
        get
        {
            foreach (var c in Channels)
            if (!c.IsSilent)
                return false;
            return true;
        }
    }

    public void Zero()
    {
        foreach (var c in Channels)
            c.Zero();
    }
    public void ClearSilentFlag()
    {
        foreach (var c in Channels)
            c.ClearSilentFlag();
    }

    /// <summary>Speaker layout lookup (AudioBus::ChannelByType) for 1, 2, 4, 5.1 buses.</summary>
    private BusChannel? ByType(int type)
    {
        // types: 0 L, 1 R, 2 C, 3 LFE, 4 SL, 5 SR
        int n = Channels.Length;
        switch (n)
        {
            case 1:
                return type == 0 ? Channels[0] : null;   // mono: left (and "mono") is channel 0
            case 2:
                return type == 0 ? Channels[0] : type == 1 ? Channels[1] : null;
            case 4:
                return type switch
                {
                    0 => Channels[0],
                    1 => Channels[1],
                    4 => Channels[2],
                    5 => Channels[3],
                    _ => null
                };
            case 5:
                return type switch
                {
                    0 => Channels[0],
                    1 => Channels[1],
                    2 => Channels[2],
                    4 => Channels[3],
                    5 => Channels[4],
                    _ => null
                };
            case 6:
                return type switch
                {
                    0 => Channels[0],
                    1 => Channels[1],
                    2 => Channels[2],
                    3 => Channels[3],
                    4 => Channels[4],
                    5 => Channels[5],
                    _ => null
                };
        }
        return null;
    }

    public void CopyFrom(AudioBus src, ChannelInterpretation interp = ChannelInterpretation.Speakers)
    {
        if (ReferenceEquals(src, this))
            return;
        Zero();
        SumFrom(src, interp);
    }

    public void SumFrom(AudioBus src, ChannelInterpretation interp = ChannelInterpretation.Speakers)
    {
        if (ReferenceEquals(src, this))
            return;
        int ns = src.NumberOfChannels, nd = NumberOfChannels;
        if (ns == nd)
        {
            for (int i = 0; i < ns; i++)
                Channels[i].SumFrom(src.Channels[i]);
            return;
        }
        if (interp == ChannelInterpretation.Speakers)
        {
            if (ns < nd)
                SumFromByUpMixing(src);
            else
                SumFromByDownMixing(src);
        }
        else
            DiscreteSumFrom(src);
    }

    private void DiscreteSumFrom(AudioBus src)
    {
        int count = Math.Min(NumberOfChannels, src.NumberOfChannels);
        for (int i = 0; i < count; i++)
            Channels[i].SumFrom(src.Channels[i]);
    }

    private void SumFromByUpMixing(AudioBus src)
    {
        int ns = src.NumberOfChannels, nd = NumberOfChannels;
        if ((ns == 1 && nd == 2) || (ns == 1 && nd == 4))
        {
            var l = src.ByType(0)!;
            ByType(0)!.SumFrom(l);
            ByType(1)!.SumFrom(l);
        }
        else if (ns == 1 && nd == 6)
        {
            ByType(2)!.SumFrom(src.ByType(0)!);
        }
        else if ((ns == 2 && nd == 4) || (ns == 2 && nd == 6))
        {
            ByType(0)!.SumFrom(src.ByType(0)!);
            ByType(1)!.SumFrom(src.ByType(1)!);
        }
        else if (ns == 4 && nd == 6)
        {
            ByType(0)!.SumFrom(src.ByType(0)!);
            ByType(1)!.SumFrom(src.ByType(1)!);
            ByType(4)!.SumFrom(src.ByType(4)!);
            ByType(5)!.SumFrom(src.ByType(5)!);
        }
        else
            DiscreteSumFrom(src);
    }

    private void SumFromByDownMixing(AudioBus src)
    {
        int ns = src.NumberOfChannels, nd = NumberOfChannels;
        const float half = 0.5f, quarter = 0.25f;
        float sqrtHalf = MathF.Sqrt(0.5f);
        if (ns == 2 && nd == 1)
        {
            var d = ByType(0)!;
            d.SumScaledFrom(src.ByType(0)!, half);
            d.SumScaledFrom(src.ByType(1)!, half);
        }
        else if (ns == 4 && nd == 1)
        {
            var d = ByType(0)!;
            d.SumScaledFrom(src.ByType(0)!, quarter);
            d.SumScaledFrom(src.ByType(1)!, quarter);
            d.SumScaledFrom(src.ByType(4)!, quarter);
            d.SumScaledFrom(src.ByType(5)!, quarter);
        }
        else if (ns == 6 && nd == 1)
        {
            var d = ByType(0)!;
            d.SumScaledFrom(src.ByType(0)!, sqrtHalf);
            d.SumScaledFrom(src.ByType(1)!, sqrtHalf);
            AddInto(d, src.ByType(2)!);
            d.SumScaledFrom(src.ByType(4)!, half);
            d.SumScaledFrom(src.ByType(5)!, half);
        }
        else if (ns == 4 && nd == 2)
        {
            var l = ByType(0)!;
            var r = ByType(1)!;
            l.SumScaledFrom(src.ByType(0)!, half);
            l.SumScaledFrom(src.ByType(4)!, half);
            r.SumScaledFrom(src.ByType(1)!, half);
            r.SumScaledFrom(src.ByType(5)!, half);
        }
        else if (ns == 6 && nd == 2)
        {
            var l = ByType(0)!;
            var r = ByType(1)!;
            AddInto(l, src.ByType(0)!);
            l.SumScaledFrom(src.ByType(2)!, sqrtHalf);
            l.SumScaledFrom(src.ByType(4)!, sqrtHalf);
            AddInto(r, src.ByType(1)!);
            r.SumScaledFrom(src.ByType(2)!, sqrtHalf);
            r.SumScaledFrom(src.ByType(5)!, sqrtHalf);
        }
        else if (ns == 6 && nd == 4)
        {
            var l = ByType(0)!;
            var r = ByType(1)!;
            AddInto(l, src.ByType(0)!);
            l.SumScaledFrom(src.ByType(2)!, sqrtHalf);
            AddInto(r, src.ByType(1)!);
            r.SumScaledFrom(src.ByType(2)!, sqrtHalf);
            Channels[2].SumFrom(src.Channels[4]);
            Channels[3].SumFrom(src.Channels[5]);
        }
        else
            DiscreteSumFrom(src);
    }

    private static void AddInto(BusChannel d, BusChannel s)
    {
        var dd = d.Mutable;
        var ss = s.Data;
        for (int i = 0; i < dd.Length; i++)
            dd[i] = ss[i] + dd[i];
    }

    /// <summary>out = in·gain (AudioBus::CopyWithGainFrom; gain 1 copies, 0 zeros).</summary>
    public void CopyWithGainFrom(AudioBus src, float gain)
    {
        if (src.IsSilent)
        {
            Zero();
            return;
        }
        if (ReferenceEquals(this, src) && gain == 1)
            return;
        int n = NumberOfChannels;
        for (int c = 0; c < n; c++)
        {
            var s = src.Channels[c].Data;
            if (gain == 1)
            {
                Array.Copy(s, Channels[c].Mutable, Length);
                continue;
            }
            var d = Channels[c].Mutable;
            if (gain == 0)
            {
                Array.Clear(d);
                continue;
            }
            for (int i = 0; i < Length; i++)
                d[i] = s[i] * gain;
        }
    }

    /// <summary>out = in·gain[i] (AudioBus::CopyWithSampleAccurateGainValuesFrom; a mono source feeds every channel).</summary>
    public void CopyWithSampleAccurateGainValuesFrom(AudioBus src, float[] gains, int frames)
    {
        if (src.Length == frames && src.Length == Length && src.IsSilent)
        {
            Zero();
            return;
        }
        var source = src.Channels[0].Data;
        int n = NumberOfChannels;
        for (int c = 0; c < n; c++)
        {
            if (src.NumberOfChannels == n)
                source = src.Channels[c].Data;
            var d = Channels[c].Mutable;
            for (int i = 0; i < frames; i++)
                d[i] = source[i] * gains[i];
        }
    }
}

internal static class FloatLimits
{
    /// <summary>std::numeric_limits&lt;float&gt;::min() (smallest normal float).</summary>
    public const float Min = 1.17549435e-38f;
}
