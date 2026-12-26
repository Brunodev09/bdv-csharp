using BdvEngine;
using EditorSceneRig;

// The game tools/check_editor_scenes.cs opens in the editor (a copy of it, so the check can write into the code).
BdvGame.Run(new GameConfig
{
    Title = "Editor scene rig",
    Width = 1280,
    Height = 720,
    StartScene = typeof(YardScene),
});
