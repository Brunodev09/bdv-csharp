namespace BdvEngine.Three;

/// <summary>three.js <c>Scene</c>. <see cref="background"/> may be a <see cref="Color"/> or a <see cref="Texture"/>
/// (drawn full-screen); <see cref="fog"/> a <see cref="Fog"/> or <see cref="FogExp2"/>.</summary>
public class Scene : Object3D
{
    /// <summary>Background: a <see cref="Color"/>, a <see cref="Texture"/>, or null (renderer clear colour).</summary>
    public object? background;
    public Texture? environment;
    public FogBase? fog;
    public double backgroundBlurriness;
    public double backgroundIntensity = 1;
    public Euler backgroundRotation = new();
    public double environmentIntensity = 1;
    public Euler environmentRotation = new();
    public Material? overrideMaterial;
    public override bool isScene => true;
    public Scene()
    {
        type = "Scene";
    }
    public override Object3D copy(Object3D source, bool recursive = true)
    {
        base.copy(source, recursive);
        if (source is Scene s)
        {
            background = s.background is Color c ? c.clone() : s.background;
            environment = s.environment;
            fog = s.fog?.clone();
            backgroundBlurriness = s.backgroundBlurriness;
            backgroundIntensity = s.backgroundIntensity;
            backgroundRotation.copy(s.backgroundRotation);
            environmentIntensity = s.environmentIntensity;
            environmentRotation.copy(s.environmentRotation);
            overrideMaterial = s.overrideMaterial;
            matrixAutoUpdate = s.matrixAutoUpdate;
        }
        return this;
    }
    public override Object3D clone(bool recursive = true) => new Scene().copy(this, recursive);
}

/// <summary>Common base of <see cref="Fog"/> and <see cref="FogExp2"/>.</summary>
public abstract class FogBase
{
    public string name = "";
    public Color color;
    protected FogBase(Color color) => this.color = color;
    public abstract FogBase clone();
    public virtual bool isFog => false;
    public virtual bool isFogExp2 => false;
}

/// <summary>three.js linear <c>Fog(color, near, far)</c> (view-space depth, smoothstep).</summary>
public class Fog : FogBase
{
    public double near, far;
    public override bool isFog => true;
    public Fog(Color color, double near = 1, double far = 1000) : base(new Color(color)) { this.near = near; this.far = far; }
    public Fog(int hex, double near = 1, double far = 1000) : this(new Color(hex), near, far) { }
    public Fog(string style, double near = 1, double far = 1000) : this(new Color(style), near, far) { }
    public override FogBase clone() => new Fog(color, near, far);
}

/// <summary>three.js <c>FogExp2(color, density)</c> (1 − exp(−(density·depth)²)).</summary>
public class FogExp2 : FogBase
{
    public double density;
    public override bool isFogExp2 => true;
    public FogExp2(Color color, double density = 0.00025) : base(new Color(color)) => this.density = density;
    public FogExp2(int hex, double density = 0.00025) : this(new Color(hex), density) { }
    public FogExp2(string style, double density = 0.00025) : this(new Color(style), density) { }
    public override FogBase clone() => new FogExp2(color, density);
}
