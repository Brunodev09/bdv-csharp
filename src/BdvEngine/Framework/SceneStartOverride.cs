using System.Reflection;
using BdvEngine.Dev;

namespace BdvEngine;

/// <summary>
/// Which scene a run starts with instead of <see cref="GameConfig.StartScene"/>, to work on one screen without playing
/// up to it: <c>--start-scene CombatScene</c> on the command line, or the environment variable <c>BDV_START_SCENE</c>
/// (what the editor's "start here" sets, so every reload comes back to that scene). The scene is named by its class; it
/// gets no start data.
/// </summary>
internal static class SceneStartOverride
{
    public const string Variable = "BDV_START_SCENE";
    private const string Flag = "--start-scene";

    /// <summary>The scene class to start with, or null to start as the game says. A name that is no scene of
    /// <paramref name="game"/> is reported and ignored.</summary>
    public static Type? Find(Assembly? game)
    {
        string? name = Requested(LiveHosting.CommandLineArgs());
        if (string.IsNullOrEmpty(name) || game == null)
            return null;
        var scene = SceneTypes(game).FirstOrDefault(type => type.Name == name || type.FullName == name);
        if (scene == null)
        {
            string where = game.GetName().Name ?? "the game";
            Console.Error.WriteLine($"[scenes] no scene class named {name} in {where}: starting as usual");
        }
        return scene;
    }

    /// <summary>The scene classes of <paramref name="game"/> that can be started: not abstract, with a constructor
    /// without arguments.</summary>
    public static IEnumerable<Type> SceneTypes(Assembly game)
    {
        Type?[] types;
        try
        {
            types = game.GetTypes();
        }
        catch (ReflectionTypeLoadException partial)
        {
            types = partial.Types;
        }
        return types.OfType<Type>().Where(CanStart);
    }

    private static bool CanStart(Type type)
        => typeof(GameScene).IsAssignableFrom(type)
            && !type.IsAbstract
            && type.GetConstructor(Type.EmptyTypes) != null;

    private static string? Requested(string[] args)
    {
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == Flag && i + 1 < args.Length)
                return args[i + 1];
            if (args[i].StartsWith(Flag + "=", StringComparison.Ordinal))
                return args[i][(Flag.Length + 1)..];
        }
        return Environment.GetEnvironmentVariable(Variable);
    }
}
