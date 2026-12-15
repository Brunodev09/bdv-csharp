using System.Numerics;

namespace BdvEngine;

/// <summary>
/// A scene's <c>Sound</c>: plays sounds loaded with <c>Load.Audio</c> through the engine's <see cref="AudioManager"/>.
/// The looping sounds a scene started stop when it stops; one-shots finish; music (one track for the whole game) plays
/// on until <see cref="StopMusic"/>.
/// <code>
/// Sound.Play("smash");
/// var wind = Sound.Play("wind", volume: 0.4f, loop: true);
/// Sound.PlayAt("hoof", coach.WorldMatrix.Translation);
/// Sound.PlayMusic("road_theme", fade: 2f);
/// </code>
/// </summary>
public sealed class SceneSound
{
    private const int PruneAbove = 64;
    private readonly List<AudioHandle> _started = new();

    /// <summary>Play <paramref name="key"/> (null when it could not start: no device, all voices busy).</summary>
    public AudioHandle? Play(string key, float volume = 1f, bool loop = false)
        => Track(AudioManager.Play(key, new PlayOptions { Volume = volume, Loop = loop }));

    /// <summary>Play <paramref name="key"/> with the full options (channel, pitch, fades, filters).</summary>
    public AudioHandle? Play(string key, PlayOptions options) => Track(AudioManager.Play(key, options));

    /// <summary>Play <paramref name="key"/> from a point in the world (panned and attenuated from the listener, who
    /// follows the camera).</summary>
    public AudioHandle? PlayAt(string key, Vector3 position, float volume = 1f, bool loop = false)
        => Track(AudioManager.PlayAt(key, position, new Play3DOptions { Volume = volume, Loop = loop }));

    /// <summary>Play <paramref name="key"/> as the game's music, crossfading over <paramref name="fade"/>
    /// seconds.</summary>
    public AudioHandle? PlayMusic(string key, float volume = 1f, float fade = 0f)
        => AudioManager.PlayMusic(key, volume, fade);

    /// <summary>Stop the game's music.</summary>
    public void StopMusic(float fade = 0f) => AudioManager.StopMusic(fade);

    /// <summary>Stop every sound this scene started (music excepted).</summary>
    public void StopAll()
    {
        foreach (var handle in _started)
        {
            if (!handle.Stopped)
                handle.Stop();
        }
        _started.Clear();
    }

    /// <summary>The scene stopped: its looping sounds stop (one-shots finish on their own).</summary>
    internal void StopLooping()
    {
        foreach (var handle in _started)
        {
            if (handle.Loop && !handle.Stopped)
                handle.Stop();
        }
        _started.Clear();
    }

    private AudioHandle? Track(AudioHandle? handle)
    {
        if (handle == null)
            return null;
        if (_started.Count > PruneAbove)
            _started.RemoveAll(started => started.Stopped);
        _started.Add(handle);
        return handle;
    }
}
