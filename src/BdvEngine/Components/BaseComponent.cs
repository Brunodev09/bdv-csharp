using System.Text.Json;

namespace BdvEngine;

/// <summary>2026-11-17: a component or behaviour drawn by the legacy 2D path (<c>Scene.Render(shader)</c>, sprites). The contracts
/// (<see cref="IComponent"/>, <see cref="IBehavior"/>) live in BdvEngine.Core and draw nothing; this is the renderer's half.</summary>
public interface IRenderComponent
{
    void Render(Shader shader);
}

/// <summary>
/// Base class for components (what an object <i>is</i>: a mesh, a sprite, a collider, a sound source).
/// <para>Two ways to make one: from a data bag (<see cref="BaseComponent(IComponentData)"/>, what JSON scenes and builders
/// use), or in code with just a name (<see cref="BaseComponent(string?)"/>): <c>public Spinner() : base() { }</c>.
/// Override the <c>On*</c> hooks for the common cases; the <see cref="IComponent"/> members stay overridable.</para>
/// </summary>
public abstract class BaseComponent : IComponent, IRenderComponent
{
    protected readonly IComponentData _data;
    protected SimObject _owner = null!;

    public string Name
    {
        get;
    }
    public SimObject Owner => _owner;

    /// <summary>The construction-parameter bag this component was built from. Some components copy
    /// values out of it into live fields (and the inspector edits those); others keep state only
    /// here. <see cref="SceneSerializer"/> writes both, live fields winning, so either style
    /// round-trips. A component made in code (<see cref="BaseComponent(string?)"/>) carries a bag holding only its name.</summary>
    public IComponentData Data => _data;

    protected BaseComponent(IComponentData data)
    {
        _data = data;
        Name = data.Name;
        CoreHooks.TrackObject?.Invoke(this);   // [editor-save] where it was made: the editor traces a value back to its line of code
    }

    /// <summary>A component made in code, with no data bag. <paramref name="name"/> defaults to the class name.</summary>
    protected BaseComponent(string? name = null)
    {
        Name = name ?? GetType().Name;
        _data = new NameOnlyComponentData { Name = Name };
        CoreHooks.TrackObject?.Invoke(this);   // (same call depth as the data-bag constructor: the editor's frame skipping matches)
    }

    /// <summary>The owner's transform (position, rotation, scale). Valid from <see cref="OnAttach"/> on.</summary>
    protected Transform Transform => _owner.Transform;

    /// <summary>The first component of type <typeparamref name="T"/> on the same object, or null.</summary>
    protected T? GetComponent<T>()
        where T : class, IComponent => _owner.GetComponent<T>();

    /// <summary>The first behaviour of type <typeparamref name="T"/> on the same object, or null.</summary>
    protected T? GetBehavior<T>()
        where T : class, IBehavior => _owner.GetBehavior<T>();

    public virtual void SetOwner(SimObject owner)
    {
        _owner = owner;
        OnAttach();
    }

    public virtual void Load()
    {
    }

    /// <summary>Releases what the component holds; the default calls <see cref="OnDestroy"/>.</summary>
    public virtual void Unload() => OnDestroy();

    /// <summary>Called every tick; the default calls <see cref="OnUpdate"/> with the step as a float.</summary>
    public virtual void Update(double deltaTime) => OnUpdate((float)deltaTime);

    public virtual void Render(Shader shader)
    {
    }

    /// <summary>The component was added to an object (<see cref="Owner"/> and <see cref="Transform"/> are set).</summary>
    protected virtual void OnAttach()
    {
    }

    /// <summary>One game tick of <paramref name="dt"/> seconds (the float form of <see cref="Update"/>).</summary>
    protected virtual void OnUpdate(float dt)
    {
    }

    /// <summary>The component was removed, or its object unloaded (a level swap, <c>Free</c>): release what
    /// <see cref="OnAttach"/> took.</summary>
    protected virtual void OnDestroy()
    {
    }
}

/// <summary>The data bag of a component made in code (<see cref="BaseComponent(string?)"/>): only its name.</summary>
internal sealed class NameOnlyComponentData : IComponentData
{
    public string Name { get; set; } = "";

    public void SetFromJson(JsonElement json)
    {
    }
}
