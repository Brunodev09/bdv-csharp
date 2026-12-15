using System.Numerics;
using Silk.NET.OpenAL;

namespace BdvEngine;

/// <summary>
/// A playing sound. Keep it to move, fade, retune or stop the sound later; let it go for
/// fire-and-forget one-shots.
///
/// <para><b>Real or virtual.</b> A handle owns an OpenAL source only while it can be heard and a
/// voice is free. A looping sound that drifts out of earshot, or is outranked when voices run out,
/// becomes <see cref="IsVirtual"/>: it keeps its position, volume and playback clock but costs
/// nothing, and gets a voice back (resuming where it would have been) when it becomes audible
/// again. One-shots are simply stopped instead — a footstep that missed its moment shouldn't play
/// late. Everything on this class works the same either way.</para>
/// </summary>
public sealed class AudioHandle
{
    internal uint Source;           // 0 while virtual
    internal AL? Al;
    internal readonly ClipInfo ClipInfo;
    internal readonly long Order;   // start order, for "steal the oldest"

    internal float Vol;             // instance volume, animated by fades
    internal float VolTarget;
    internal float VolRate;         // units per second toward VolTarget; 0 = not fading
    internal bool StopWhenFaded;
    internal float VariationGain = 1f;
    internal float Rate = 1f;
    internal float? Pan;
    internal Vector3 Pos, Vel;
    internal Spatial SpatialSettings = Spatial.Default;
    internal float Send;            // reverb send 0..1
    internal double Elapsed;        // playback clock while virtual
    internal float AppliedGain = -1f;

    // WebAudio-parity state (all inert unless the feature is used).
    internal DspVoice? Dsp;                         // software voice (exact filter)
    internal EfxFit.Shelf Shelf = EfxFit.Shelf.None; // EFX approximation of the filter
    internal AudioFilter? FilterNow;                // the filter applied right now (mid-glide differs from Filter)
    internal AudioFilter? GlideFrom, GlideTo;
    internal float GlideT, GlideDur;
    internal bool GlideClears;
    internal float PanComp = 1f;                    // pan-law gain correction
    internal float AppliedMaxGain = 1f;
    internal bool EqRelative;                       // positioned voice driven head-relative by the WebAudio pan law
    internal int EqVersion;
    internal bool DirectChannels;
    internal bool Pending;                          // realised but waiting (batch / scheduled start)
    internal double StartAt;                        // scheduled start (AudioManager.Time), 0 = started
    internal long StartFrame;                       // clip frame the real voice started from

    public bool Stopped
    {
        get; internal set;
    }
    public AudioChannel Channel
    {
        get; internal set;
    }
    /// <summary>The clip actually playing (for a variation group, the member that was picked).</summary>
    public string Clip => ClipInfo.Name;
    public bool Loop
    {
        get;
    }
    public int Priority
    {
        get;
    }
    /// <summary>True for <see cref="AudioManager.PlayAt"/> sounds, positioned in the world.</summary>
    public bool Spatialised
    {
        get;
    }

    /// <summary><see cref="AudioManager.Time"/> at which the sound starts (or started).</summary>
    public double StartTime
    {
        get; internal set;
    }

    /// <summary>Waiting for its <see cref="PlayOptions.StartAt"/> (or the end of a
    /// <see cref="AudioManager.StartTogether"/> scope).</summary>
    public bool IsScheduled => !Stopped && (Pending || StartAt > AudioManager.Time);

    /// <summary>The filter set on this sound (the target, if it is gliding), or null.</summary>
    public AudioFilter? Filter
    {
        get; internal set;
    }

    /// <summary>How the filter is being run: <c>exact</c> (software WebAudio biquad), <c>efx-shelf</c>
    /// (OpenAL Soft EFX approximation), <c>asa-occlusion</c> (Apple OpenAL, low-pass only),
    /// <c>unsupported</c> (no backend can do this chain), <c>virtual</c>, or <c>none</c>.</summary>
    public string FilterBackend => AudioManager.FilterBackendOf(this);

    internal AudioHandle(ClipInfo clip, AudioChannel ch, bool loop, int priority, bool spatial, long order)
    {
        ClipInfo = clip;
        Channel = ch;
        Loop = loop;
        Priority = priority;
        Spatialised = spatial;
        Order = order;
    }

    /// <summary>Holding no OpenAL voice right now — out of earshot or outranked. Still "playing"
    /// as far as the game is concerned.</summary>
    public bool IsVirtual => !Stopped && Source == 0;

    /// <summary>Instance volume (before channel and master volumes).</summary>
    public float Volume => Vol;

    /// <summary>Predicted loudness at the listener, 0..1, before bus volumes: instance volume ×
    /// distance attenuation — and 0 beyond <see cref="Spatial.MaxDistance"/> while
    /// <see cref="AudioManager.CullBeyondMaxDistance"/> is on. What voice management ranks by.</summary>
    public float AudibleGain
    {
        get
        {
            float v = MathF.Max(Vol, VolTarget) * VariationGain;
            if (!Spatialised)
                return v;
            float d = Vector3.Distance(Pos, AudioManager.Listener.Position);
            var s = SpatialSettings;
            if (AudioManager.CullBeyondMaxDistance && s.Falloff != AudioFalloff.None
                && d > MathF.Max(s.MaxDistance, s.ReferenceDistance))
                return 0f;
            return v * s.GainAt(d);
        }
    }

    /// <summary>Stop now.</summary>
    public void Stop()
    {
        if (Stopped)
            return;
        Stopped = true;
        ReleaseSource();
    }

    /// <summary>Fade out over <paramref name="fadeSeconds"/>, then stop. The way to end a loop
    /// without a click.</summary>
    public void Stop(float fadeSeconds)
    {
        if (Stopped)
            return;
        if (fadeSeconds <= 0f || Source == 0)
        {
            Stop();
            return;
        }
        FadeTo(0f, fadeSeconds);
        StopWhenFaded = true;
    }

    /// <summary>Glide the instance volume to <paramref name="volume"/> over
    /// <paramref name="seconds"/> (driven by <see cref="AudioManager.Update()"/>).</summary>
    public void FadeTo(float volume, float seconds)
    {
        if (Stopped)
            return;
        VolTarget = MathF.Max(0f, volume);
        StopWhenFaded = false;
        if (seconds <= 0f)
        {
            Vol = VolTarget;
            VolRate = 0f;
            AudioManager.ApplyGain(this);
            return;
        }
        VolRate = MathF.Abs(VolTarget - Vol) / seconds;
        if (VolRate <= 0f)
            VolRate = 1e-6f;
    }

    /// <summary>Set the instance volume now. Channel and master volumes still apply on top.</summary>
    public void SetVolume(float v)
    {
        if (Stopped)
            return;
        Vol = VolTarget = MathF.Max(0f, v);
        VolRate = 0f;
        AudioManager.ApplyGain(this);
    }

    public void SetPan(float p)
    {
        if (Stopped)
            return;
        Pan = Math.Clamp(p, -1f, 1f);
        if (Source != 0 && !Spatialised)
            AudioManager.ApplyPanPosition(this);
    }

    /// <summary>
    /// Filter this sound (WebAudio <c>BiquadFilterNode</c> semantics), or null to remove the filter.
    /// With <paramref name="glideSeconds"/> the frequency glides exponentially (Q and gain linearly)
    /// from the current filter — from "open" if there was none. Live: works on a playing, virtual or
    /// scheduled sound. See <see cref="FilterBackend"/> for how it's being run.
    /// </summary>
    public void SetFilter(AudioFilter? filter, float glideSeconds = 0f)
    {
        if (Stopped)
            return;
        Filter = filter;
        if (glideSeconds <= 0f || (FilterNow == null && filter == null))
        {
            GlideDur = 0f;
            GlideFrom = GlideTo = null;
            FilterNow = filter;
            AudioManager.ApplyFilter(this, filter);
            return;
        }
        GlideFrom = FilterNow ?? Open(filter!);
        GlideTo = filter ?? Open(FilterNow!);
        GlideClears = filter == null;
        GlideT = 0f;
        GlideDur = glideSeconds;
    }

    /// <summary>Low-pass at <paramref name="frequency"/> Hz (WebAudio lowpass: <paramref name="q"/> is
    /// the resonance in dB). The per-source muffle: distance, a wall, a closed door.</summary>
    public void SetLowPass(float frequency, float q = 1f, float glideSeconds = 0f)
        => SetFilter(AudioFilter.LowPass(frequency, q), glideSeconds);

    /// <summary>High-pass at <paramref name="frequency"/> Hz (radio, phone, thin walls).</summary>
    public void SetHighPass(float frequency, float q = 1f, float glideSeconds = 0f)
        => SetFilter(AudioFilter.HighPass(frequency, q), glideSeconds);

    /// <summary>Remove the filter (optionally gliding open first).</summary>
    public void ClearFilter(float glideSeconds = 0f) => SetFilter(null, glideSeconds);

    /// <summary>A filter of the same shape that lets everything through (glide start / end point).</summary>
    private static AudioFilter Open(AudioFilter f) => f with
    {
        Frequency = f.Type switch
        {
            AudioFilterType.LowPass => 24000f,
            AudioFilterType.HighPass => 1f,
            _ => f.Frequency,
        },
        Gain = f.Type is AudioFilterType.Peaking or AudioFilterType.LowShelf or AudioFilterType.HighShelf ? 0f : f.Gain,
        Next = f.Next == null ? null : Open(f.Next),
    };

    /// <summary>Pitch multiplier: 2 is an octave up (and twice as fast).</summary>
    public void SetPitch(float pitch) => SetRate(pitch);

    public void SetRate(float r)
    {
        if (Stopped)
            return;
        Rate = MathF.Max(0.01f, r);
        if (Source != 0)
            Al!.SetSourceProperty(Source, SourceFloat.Pitch, Rate);
        // A software voice filters in the clip's time base: its coefficients follow the rate.
        if (Dsp != null)
            AudioManager.ApplyFilter(this, FilterNow);
    }

    /// <summary>Move a world-positioned source. Call every frame for anything that moves, or the
    /// sound stays where it started while its object walks away.</summary>
    public void SetPosition(Vector3 p)
    {
        if (Stopped)
            return;
        Pos = p;
        if (Source == 0 || !Spatialised)
            return;
        if (EqRelative)
            AudioManager.ApplyPlacement(this);
        else
            Al!.SetSourceProperty(Source, SourceVector3.Position, p.X, p.Y, p.Z);
    }

    /// <summary>Metres per second, for Doppler. Only matters when
    /// <see cref="AudioManager.DopplerFactor"/> is above 0.</summary>
    public void SetVelocity(Vector3 v)
    {
        if (Stopped)
            return;
        Vel = v;
        if (Source == 0)
            return;
        if (EqRelative)
            AudioManager.ApplyPlacement(this);
        else
            Al!.SetSourceProperty(Source, SourceVector3.Velocity, v.X, v.Y, v.Z);
    }

    /// <summary>Distance attenuation for this source.</summary>
    public void SetSpatial(Spatial s)
    {
        if (Stopped)
            return;
        SpatialSettings = s;
        if (Source != 0)
            ApplySpatial();
    }

    /// <summary>How much of this sound goes to the reverb (0..1). See <see cref="AudioManager.Reverb"/>.</summary>
    public void SetReverbSend(float send)
    {
        if (Stopped)
            return;
        Send = Math.Clamp(send, 0f, 1f);
        if (Source != 0)
            AudioManager.ApplyFx(this);
    }

    internal void ApplySpatial()
    {
        var s = SpatialSettings;
        Al!.SetSourceProperty(Source, SourceFloat.ReferenceDistance, MathF.Max(s.ReferenceDistance, 1e-4f));
        Al.SetSourceProperty(Source, SourceFloat.MaxDistance, MathF.Max(s.MaxDistance, s.ReferenceDistance));
        // Rolloff 0 is AL's own "no distance attenuation", which is exactly what None means here.
        Al.SetSourceProperty(Source, SourceFloat.RolloffFactor,
                             s.Falloff == AudioFalloff.None ? 0f : MathF.Max(s.Rolloff, 0f));
    }

    /// <summary>Seconds into the clip.</summary>
    public float PlaybackSeconds
    {
        get
        {
            if (Stopped)
                return 0f;
            if (Source == 0)
            {
                double d = ClipInfo.Duration;
                return (float)(Loop && d > 0 ? Elapsed % d : Elapsed);
            }
            if (Pending)
                return (float)Elapsed;
            if (Dsp != null)
            {
                // A callback stream counts frames since it started; map back into the clip.
                Al!.GetSourceProperty(Source, (GetSourceInteger)AlExt.AL_SAMPLE_OFFSET, out int played);
                long f = Dsp.StartFrame + Math.Max(0, played - Dsp.LeadFrames);
                var pcm = Dsp.Pcm;
                if (Loop && pcm.Frames > 0)
                    f %= pcm.Frames;
                return f / (float)pcm.SampleRate;
            }
            Al!.GetSourceProperty(Source, SourceFloat.SecOffset, out float s);
            return s;
        }
    }

    /// <summary>Read the source's world position back. Mostly for tests — game code already knows
    /// where it put the sound.</summary>
    public Vector3 GetPosition()
    {
        if (Stopped)
            return Vector3.Zero;
        if (Source == 0 || EqRelative)
            return Pos;
        Al!.GetSourceProperty(Source, SourceVector3.Position, out Vector3 v);
        return v;
    }

    /// <summary>Read the source's velocity back. Mostly for tests.</summary>
    public Vector3 GetVelocity()
    {
        if (Stopped)
            return Vector3.Zero;
        if (Source == 0 || EqRelative)
            return Vel;
        Al!.GetSourceProperty(Source, SourceVector3.Velocity, out Vector3 v);
        return v;
    }

    /// <summary>True when this source is positioned in the world rather than fixed to the
    /// listener's head.</summary>
    public bool IsSpatial()
    {
        if (Stopped)
            return false;
        if (Source == 0 || EqRelative)
            return Spatialised;
        Al!.GetSourceProperty(Source, SourceBoolean.SourceRelative, out bool relative);
        return !relative;
    }

    /// <summary>Still going: a real voice that hasn't reached its end, or a virtual loop.</summary>
    public bool IsPlaying()
    {
        if (Stopped)
            return false;
        if (Source == 0 || Pending)
            return true;
        Al!.GetSourceProperty(Source, GetSourceInteger.SourceState, out int state);
        return state == (int)SourceState.Playing;
    }

    internal void ReleaseSource()
    {
        if (Source == 0 || Al == null)
            return;
        Al.SourceStop(Source);
        Al.DeleteSource(Source);
        Source = 0;
        AppliedGain = -1f;
        // Deleting the source waited for any mix in progress, so the callback is done with the voice.
        Dsp?.Release(Al);
        Dsp = null;
        Pending = false;
        EqRelative = false;
        DirectChannels = false;
        Shelf = EfxFit.Shelf.None;
    }
}
