using System.Numerics;

namespace BdvEngine;

/// <summary>
/// Generative ambience: looping drones whose levels drift, plus one-shots scattered at random
/// intervals (and optionally at random positions around the listener). A single loop is
/// recognisable within a minute — the same drip, the same gust, every 20 seconds. A bed built from
/// a couple of drones and a handful of scattered sounds never repeats.
///
/// <code>
/// var cave = new AmbientBed("cave", seed: 3)
///     .Drone("cave_tone", volume: 0.5f, wobble: 0.4f)                 // the room
///     .Drone("wind_low", volume: 0.3f, wobble: 0.7f)
///     .Scatter("drip", minGap: 0.8f, maxGap: 4f, volume: 0.5f, radius: 12f)   // around you
///     .Scatter("distant_growl", minGap: 15f, maxGap: 40f, volume: 0.35f, radius: 30f, minRadius: 18f);
/// cave.Start(fadeIn: 3f);
/// ...
/// cave.Stop(fadeOut: 2f);     // e.g. on leaving the cave, while the next bed fades in
/// </code>
///
/// <para>Plays on <see cref="AudioChannel.Ambience"/> and is ticked by
/// <see cref="AudioManager.Update()"/>. Deterministic for a seed: <see cref="Plan"/> lists
/// exactly when each scattered sound will fire.</para>
/// </summary>
public sealed class AmbientBed
{
    private sealed class DroneLayer
    {
        public string Clip = "";
        public float Volume, Wobble, WobbleSeconds, Pitch;
        public float Gain = 1f, Target = 1f, Timer;
        public AudioHandle? Handle;
    }

    private sealed class ScatterLayer
    {
        public string Clip = "";
        public float MinGap, MaxGap, Volume, VolumeVariation, PitchVariation;
        public float Radius, MinRadius, ReferenceDistance, PanSpread;
        public SynthRng TimeRng = null!;
        public double Next;
    }

    private readonly List<DroneLayer> _drones = new();
    private readonly List<ScatterLayer> _scatter = new();
    private readonly SynthRng _rng;
    private readonly int _seed;
    private double _time;
    private float _vol, _volTarget = 1f, _volRate;
    private bool _stopWhenSilent;

    public string Name
    {
        get;
    }
    public bool Playing
    {
        get; private set;
    }
    public AudioChannel Channel = AudioChannel.Ambience;
    internal bool Finished
    {
        get; private set;
    }

    /// <summary>The bed's own level (0..), on top of the Ambience channel volume.</summary>
    public float Volume => _vol;

    /// <summary>How many scattered one-shots this bed has fired.</summary>
    public int EventsFired
    {
        get; private set;
    }

    public AmbientBed(string name = "ambience", int seed = 0)
    {
        Name = name;
        _seed = seed;
        _rng = new SynthRng(seed * 31 + 7);
    }

    /// <summary>A looping layer whose level drifts at random by up to <paramref name="wobble"/>
    /// (0 = steady, 1 = can fall to silence), re-aiming every ~<paramref name="wobbleSeconds"/>.
    /// Two or three drones drifting independently stop a bed sounding like one loop.</summary>
    public AmbientBed Drone(string clip, float volume = 0.5f, float wobble = 0.3f, float wobbleSeconds = 6f,
                            float pitch = 1f)
    {
        _drones.Add(new DroneLayer
        {
            Clip = clip,
            Volume = volume,
            Wobble = Math.Clamp(wobble, 0f, 1f),
            WobbleSeconds = MathF.Max(0.5f, wobbleSeconds),
            Pitch = pitch,
        });
        return this;
    }

    /// <summary>
    /// One-shots fired every <paramref name="minGap"/>..<paramref name="maxGap"/> seconds. With a
    /// <paramref name="radius"/> they're placed at a random spot that far around the listener
    /// (at least <paramref name="minRadius"/>), positioned in 3D — so the clip must be mono; with
    /// radius 0 they play flat, panned randomly within ±<paramref name="panSpread"/>.
    /// </summary>
    public AmbientBed Scatter(string clip, float minGap, float maxGap, float volume = 0.6f,
                              float volumeVariation = 0.3f, float pitchVariation = 0.08f,
                              float radius = 0f, float minRadius = 0f, float referenceDistance = 3f,
                              float panSpread = 0.7f)
    {
        var layer = new ScatterLayer
        {
            Clip = clip,
            MinGap = MathF.Max(0.01f, minGap),
            MaxGap = MathF.Max(minGap, maxGap),
            Volume = volume,
            VolumeVariation = volumeVariation,
            PitchVariation = pitchVariation,
            Radius = radius,
            MinRadius = minRadius,
            ReferenceDistance = referenceDistance,
            PanSpread = panSpread,
            TimeRng = new SynthRng(_seed * 131 + _scatter.Count * 977 + 1),
        };
        layer.Next = _time + layer.TimeRng.Range(layer.MinGap, layer.MaxGap);
        _scatter.Add(layer);
        return this;
    }

    /// <summary>Start, fading in over <paramref name="fadeIn"/> seconds.</summary>
    public void Start(float fadeIn = 1f, float volume = 1f)
    {
        Finished = false;
        _stopWhenSilent = false;
        if (!Playing)
        {
            Playing = true;
            _vol = fadeIn > 0f ? 0f : volume;
            foreach (var d in _drones)
            {
                d.Handle?.Stop();
                d.Handle = AudioManager.Play(d.Clip, new PlayOptions
                {
                    Loop = true,
                    Volume = d.Volume * _vol,
                    Rate = d.Pitch,
                    Channel = Channel,
                });
            }
            AudioManager.AddBed(this);
        }
        FadeTo(volume, fadeIn);
    }

    /// <summary>Fade out over <paramref name="fadeOut"/> seconds, then stop every layer.</summary>
    public void Stop(float fadeOut = 1f)
    {
        if (!Playing)
            return;
        if (fadeOut <= 0f)
        {
            Halt();
            return;
        }
        FadeTo(0f, fadeOut);
        _stopWhenSilent = true;
    }

    /// <summary>Glide the bed's level — duck it under dialogue, swell it in a big space.</summary>
    public void FadeTo(float volume, float seconds)
    {
        _volTarget = MathF.Max(0f, volume);
        _stopWhenSilent = false;
        if (seconds <= 0f)
        {
            _vol = _volTarget;
            _volRate = 0f;
            return;
        }
        _volRate = MathF.Abs(_volTarget - _vol) / seconds;
    }

    private void Halt()
    {
        foreach (var d in _drones)
        {
            d.Handle?.Stop();
            d.Handle = null;
        }
        Playing = false;
        Finished = true;
    }

    /// <summary>Advance by <paramref name="dt"/> seconds. <see cref="AudioManager.Update()"/> does
    /// this for every started bed; don't call it yourself as well.</summary>
    internal void Tick(float dt)
    {
        if (!Playing)
        {
            Finished = true;
            return;
        }
        _time += dt;

        if (_volRate > 0f)
        {
            float step = _volRate * dt;
            _vol = _vol < _volTarget ? MathF.Min(_volTarget, _vol + step) : MathF.Max(_volTarget, _vol - step);
            if (_vol == _volTarget)
            {
                _volRate = 0f;
                if (_stopWhenSilent)
                {
                    Halt();
                    return;
                }
            }
        }

        foreach (var d in _drones)
        {
            d.Timer -= dt;
            if (d.Timer <= 0f)
            {
                d.Timer = d.WobbleSeconds * _rng.Range(0.6f, 1.4f);
                d.Target = 1f - d.Wobble * _rng.Next();
            }
            // Exponential approach: a drift, never a step.
            d.Gain += (d.Target - d.Gain) * (1f - MathF.Exp(-dt * 2.5f / d.WobbleSeconds));
            d.Handle?.SetVolume(d.Volume * d.Gain * _vol);
        }

        foreach (var s in _scatter)
        {
            while (_time >= s.Next)
            {
                Fire(s);
                s.Next += s.TimeRng.Range(s.MinGap, s.MaxGap);
            }
        }
    }

    private void Fire(ScatterLayer s)
    {
        EventsFired++;
        float vol = s.Volume * _vol;
        if (vol <= 0f)
            return;
        if (s.Radius > 0f)
        {
            float a = _rng.Range(0f, MathF.Tau);
            float r = _rng.Range(MathF.Min(s.MinRadius, s.Radius), s.Radius);
            var p = AudioManager.Listener.Position + new Vector3(MathF.Cos(a) * r, _rng.Range(-1f, 2f), MathF.Sin(a) * r);
            AudioManager.PlayAt(s.Clip, p, new Play3DOptions
            {
                Volume = vol,
                Channel = Channel,
                VolumeVariation = s.VolumeVariation,
                PitchVariation = s.PitchVariation,
                ReferenceDistance = s.ReferenceDistance,
                MaxDistance = MathF.Max(s.Radius * 3f, 50f),
            });
        }
        else
        {
            AudioManager.Play(s.Clip, new PlayOptions
            {
                Volume = vol,
                Channel = Channel,
                VolumeVariation = s.VolumeVariation,
                PitchVariation = s.PitchVariation,
                Pan = _rng.Range(-s.PanSpread, s.PanSpread),
            });
        }
    }

    /// <summary>When each scattered one-shot will fire over the next <paramref name="seconds"/>,
    /// without playing anything — the schedule is driven by its own seeded generator, so this is
    /// exactly what <see cref="Tick"/> will do. For checking that a bed is busy enough, or not too
    /// busy, without listening to it.</summary>
    public List<(double Time, string Clip)> Plan(float seconds)
    {
        var events = new List<(double, string)>();
        foreach (var s in _scatter)
        {
            var rng = s.TimeRng.Clone();
            for (double t = s.Next; t <= _time + seconds; t += rng.Range(s.MinGap, s.MaxGap))
                events.Add((t, s.Clip));
        }
        events.Sort((a, b) => a.Item1.CompareTo(b.Item1));
        return events;
    }
}
