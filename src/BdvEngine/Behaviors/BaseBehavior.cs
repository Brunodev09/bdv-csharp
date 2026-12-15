using System.Text.Json;

namespace BdvEngine;

/// <summary>
/// Base class for behaviours (what an object <i>does</i> each tick: move, spin, think).
/// <para>Two ways to make one: from a data bag (<see cref="BaseBehavior(IBehaviorData)"/>, what JSON scenes and builders
/// use), or in code with just a name (<see cref="BaseBehavior(string?)"/>): <c>public Patrol() : base() { }</c>.
/// Override the <c>On*</c> hooks for the common cases; the <see cref="IBehavior"/> members stay overridable.</para>
/// </summary>
public abstract class BaseBehavior : IBehavior, IRenderComponent
{
    protected readonly IBehaviorData _data;
    protected SimObject _owner = null!;

    public string Name
    {
        get;
    }

    /// <summary>The construction-parameter bag — see <see cref="BaseComponent.Data"/>.</summary>
    public IBehaviorData Data => _data;

    protected BaseBehavior(IBehaviorData data)
    {
        _data = data;
        Name = data.Name;
    }

    /// <summary>A behaviour made in code, with no data bag. <paramref name="name"/> defaults to the class name.</summary>
    protected BaseBehavior(string? name = null)
    {
        Name = name ?? GetType().Name;
        _data = new NameOnlyBehaviorData { Name = Name };
    }

    /// <summary>The object this behaviour drives. Valid from <see cref="OnAttach"/> on.</summary>
    protected SimObject Owner => _owner;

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

    /// <summary>Called every tick; the default calls <see cref="OnUpdate"/> with the step as a float.</summary>
    public virtual void Update(double deltaTime) => OnUpdate((float)deltaTime);

    public virtual void Render(Shader shader)
    {
    }

    public virtual void Apply(object? userData)
    {
    }

    /// <summary>The behaviour was added to an object (<see cref="Owner"/> and <see cref="Transform"/> are set).</summary>
    protected virtual void OnAttach()
    {
    }

    /// <summary>One game tick of <paramref name="dt"/> seconds (the float form of <see cref="Update"/>).</summary>
    protected virtual void OnUpdate(float dt)
    {
    }

    /// <summary>The behaviour was removed from its object, or the object unloaded (a level swap, <c>Free</c>): release
    /// what <see cref="OnAttach"/> took.</summary>
    protected virtual void OnDestroy()
    {
    }

    /// <summary>Raised by the scene graph (<see cref="CoreHooks"/>: BdvEngine.Core's behaviour-detached hook).</summary>
    internal void NotifyDetached() => OnDestroy();
}

/// <summary>The data bag of a behaviour made in code (<see cref="BaseBehavior(string?)"/>): only its name.</summary>
internal sealed class NameOnlyBehaviorData : IBehaviorData
{
    public string Name { get; set; } = "";

    public void SetFromJson(JsonElement json)
    {
    }
}
