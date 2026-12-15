namespace BdvEngine;

/// <summary>2026-11-17 (BdvEngine.Core split): the scene tree's scene changes. A scene file carries meshes and materials, so loading
/// one is the renderer's; they read as SceneTree members as before (<c>Tree.ChangeSceneToFile(path)</c>).</summary>
public static class SceneTreeScenes
{
    extension(SceneTree t)
    {
        /// <summary>Replace <see cref="SceneTree.CurrentScene"/> with a fresh instance of a scene file, at the end of the frame
        /// (Godot <c>change_scene_to_file</c>). The old scene leaves the tree and is freed.</summary>
        public void ChangeSceneToFile(string path) => t.CallDeferred(() => t.ChangeSceneNow(PackedScene.Load(path)));

        public void ChangeSceneToPacked(PackedScene scene) => t.CallDeferred(() => t.ChangeSceneNow(scene));

        /// <summary>Reload the current scene from its file (end of frame).</summary>
        public void ReloadCurrentScene()
        {
            if (t.CurrentScene?.SceneFilePath is { } p)
                t.ChangeSceneToFile(p);
        }

        /// <summary>Swap the current scene immediately (what the deferred calls do). Returns the new scene root.</summary>
        public SimObject ChangeSceneNow(PackedScene scene)
        {
            if (t.CurrentScene != null && !t.CurrentScene.IsFreed)
                t.CurrentScene.Free();
            if (t.World != null)
                scene.ApplyEnvironment(t.World);
            var root = scene.Instantiate(t.World);
            t.CurrentScene = root;
            t.Root.AddChild(root);
            return root;
        }
    }
}
