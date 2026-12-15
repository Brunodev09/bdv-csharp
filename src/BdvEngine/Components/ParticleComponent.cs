namespace BdvEngine;

/// <summary>
/// A 2D <see cref="ParticleEmitter"/> as a component: it emits from its object's world position, ticks with the
/// object and draws in the 2D (orthographic) pass. What <c>Add.Particles(config)</c> makes.
/// <code>
/// var fire = Add.Particles(new ParticleConfig { SpawnRate = 80, Shape = ParticleShape.Circle }).At(400, 500);
/// fire.GetComponent&lt;ParticleComponent&gt;()!.Emitter.Burst(40);
/// </code>
/// </summary>
public sealed class ParticleComponent : BaseComponent
{
    public ParticleComponent(ParticleConfig config, string? name = null)
        : base(name ?? "particles")
        => Emitter = new ParticleEmitter(0, 0, config);

    /// <summary>The emitter: start or stop it, burst, change its config.</summary>
    public ParticleEmitter Emitter
    {
        get;
    }

    public override void Update(double deltaTime)
    {
        var position = Owner.WorldMatrix.Translation;
        Emitter.X = position.X;
        Emitter.Y = position.Y;
        Emitter.Update(deltaTime);
        base.Update(deltaTime);
    }

    public override void Render(Shader shader)
    {
        Emitter.Render();
        base.Render(shader);
    }
}
