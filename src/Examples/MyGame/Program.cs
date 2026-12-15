using BdvEngine;
using MyGameApp;

BdvGame.Run(new GameConfig
{
    Title = "BdvEngine — MyGame",
    ShowStats = true,
    StartScene = typeof(ShowcaseScene),
});
