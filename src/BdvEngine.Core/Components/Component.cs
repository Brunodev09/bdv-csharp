using System.Text.Json;

namespace BdvEngine;

// 2026-11-17 (BdvEngine.Core): the component contract, with nothing drawn in it. A component that draws itself in the legacy
// 2D path implements BdvEngine's IRenderComponent too (BaseComponent does); a dedicated server never sees one.

public interface IComponentData
{
    string Name
    {
        get; set;
    }
    void SetFromJson(JsonElement json);
}

public interface IComponent
{
    string Name
    {
        get;
    }
    SimObject Owner
    {
        get;
    }
    void SetOwner(SimObject owner);
    void Load();
    void Unload();
    void Update(double deltaTime);
}

public interface IComponentBuilder
{
    string Type
    {
        get;
    }
    IComponent BuildFromJson(JsonElement json);

    System.Type? ComponentType => null;
}

public static class ComponentManager
{
    private static readonly Dictionary<string, IComponentBuilder> _builders = new();
    private static readonly Dictionary<System.Type, string> _typeNames = new();

    public static void RegisterBuilder(IComponentBuilder builder)
    {
        _builders[builder.Type] = builder;
        if (builder.ComponentType != null)
            _typeNames[builder.ComponentType] = builder.Type;
    }

    /// <summary>Reverse of <see cref="ExtractComponent"/>'s <c>"type"</c> lookup: given a live
    /// component, the discriminator to write it back out under. False for components with no
    /// registered builder (e.g. MeshComponent, which the scene serialiser handles natively).</summary>
    public static bool TryGetTypeName(IComponent component, out string type)
        => _typeNames.TryGetValue(component.GetType(), out type!);

    public static IComponent ExtractComponent(JsonElement json)
    {
        if (!json.TryGetProperty("type", out var typeProp))
            throw new InvalidOperationException("ComponentManager: component is missing 'type'.");
        string type = typeProp.GetString()!;
        if (!_builders.TryGetValue(type, out var builder))
            throw new InvalidOperationException($"ComponentManager: no builder registered for type '{type}'.");
        return builder.BuildFromJson(json);
    }
}
