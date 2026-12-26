namespace BdvEngine;

// What a tool needs of a running game (the editor's Game Scenes panel): the list of its scenes, and changes that name
// a scene object. They come from no scene, and follow the same rules as a scene's own Scenes.* calls.
public sealed partial class SceneManager
{
    /// <summary>Every registered scene, running or not.</summary>
    internal IReadOnlyCollection<GameScene> Registered => _byKey.Values;

    /// <summary>Stop every running scene and start <paramref name="scene"/>.</summary>
    internal void StartAlone(GameScene scene, object? data) => StartFrom(null, scene, data);

    /// <summary>Stop <paramref name="scene"/> and start it with the data it was last started with, at the same place in
    /// the stack (a HUD above it stays above it).</summary>
    internal void Restart(GameScene scene)
        => Schedule(() =>
        {
            int place = _running.IndexOf(scene);
            StopNow(scene, immediate: false);
            Boot(scene, scene.StartData);
            if (place < 0 || place >= _running.Count - 1)
                return;
            _running.Remove(scene);
            _running.Insert(place, scene);
        });

    /// <summary>Hide and freeze <paramref name="scene"/> with its state kept.</summary>
    internal void PutToSleep(GameScene scene) => Schedule(() => Sleep(scene));

    /// <summary>Wake <paramref name="scene"/> if it is asleep.</summary>
    internal void WakeUp(GameScene scene)
        => Schedule(() =>
        {
            if (scene.State == SceneState.Sleeping)
                Wake(scene, null);
        });

    /// <summary>Run <paramref name="code"/> as <paramref name="scene"/>'s own: scene changes it asks for come from it
    /// (a timer fired by hand).</summary>
    internal void RunAs(GameScene scene, Action code) => RunCallback(scene, code);
}
