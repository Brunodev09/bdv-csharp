namespace BdvEngine;

/// <summary>
/// A <see cref="Canvas2D"/> as an object of a 2D scene (<c>Add.Canvas</c>): what is drawn on the canvas shows at the object's
/// position, with its top-left corner there, moved, scaled and sorted like any sprite. Draw on it whenever something
/// changes; a frame shows what is on it by then.
/// <para>The canvas follows the rule of page canvases: a large one redrawn frame after frame draws on the GPU by itself,
/// and <c>canvas.Accelerated = true</c> (or false) settles it. The canvas stays the caller's: it is not disposed with the
/// object. Show a canvas either here or in a page, not in both.</para>
/// </summary>
public sealed class CanvasComponent : BaseComponent
{
    private static CanvasSpriteShader? _shader;
    private static int _made;

    private readonly string _textureName;
    private readonly bool _pixelated;
    private Material? _material;

    public CanvasComponent(Canvas2D canvas, float width, float height, bool pixelated = true) : base("canvas")
    {
        Canvas = canvas;
        Width = width;
        Height = height;
        _pixelated = pixelated;
        _textureName = "canvas-sprite:" + ++_made;
    }

    public Canvas2D Canvas
    {
        get;
    }

    /// <summary>Size in world units.</summary>
    public float Width
    {
        get; set;
    }

    /// <inheritdoc cref="Width"/>
    public float Height
    {
        get; set;
    }

    public SpriteLayer Layer { get; set; } = SpriteLayer.Object;

    /// <summary>Multiplies the picture; its alpha fades it.</summary>
    public Color Tint { get; set; } = Color.White;

    public override void Render(Shader shader)
    {
        if (Canvas.width <= 0 || Canvas.height <= 0 || Width <= 0 || Height <= 0)
            return;
        var surface = Canvas.FrameSurface(smooth: !_pixelated);
        var texture = surface?.SurfaceTexture(Canvas.width, Canvas.height, out _, out _)
            ?? Canvas.ToTexture(_textureName, _pixelated ? PixelOptions : SmoothOptions);
        _material ??= new Material(_textureName, "", Color.White, _shader ??= new CanvasSpriteShader());
        if (!ReferenceEquals(_material.DiffuseTexture, texture))
            _material.SetDiffuseTexture(texture);
        _material.Color = Tint;
        _material.SetUniform("u_premultiplied", surface != null ? 1f : 0f);
        var world = _owner.WorldMatrix;
        // sorted by its lower edge, as sprites are
        float sortY = Layer == SpriteLayer.Object ? world.M42 + Height * world.M22 : 0f;
        SpriteBatcher.Push(Quad(), _material, world, Layer, sortY);
        base.Render(shader);
    }

    private static readonly TextureOptions PixelOptions = TextureOptions.Pixel;

    private static readonly TextureOptions SmoothOptions = new()
    {
        Srgb = false,
        Mipmaps = false,
        Anisotropy = 1,
        Wrap = TextureWrap.Clamp,
    };

    private readonly Vertex[] _quad = new Vertex[6];

    private Vertex[] Quad()
    {
        _quad[0] = Corner(0, 0);
        _quad[1] = Corner(0, 1);
        _quad[2] = Corner(1, 1);
        _quad[3] = Corner(1, 1);
        _quad[4] = Corner(1, 0);
        _quad[5] = Corner(0, 0);
        return _quad;
    }

    private Vertex Corner(float u, float v) => new(u * Width, v * Height, 0, u, v);
}
