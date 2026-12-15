// three.js CanvasTexture over the engine's Canvas2D (written by the canvas agent, rebased onto BdvEngine.Three.Texture by
// the three agent). Two consumers, one canvas:
//  - three.js materials (new MeshBasicMaterial { map = tex }) go through the three renderer like any texture: the canvas is
//    the texture's image (an IPartialTextureImage), so `tex.needsUpdate = true` re-uploads only the rows drawn since the
//    last upload, honouring flipY / wrapS / wrapT / filters / colorSpace like three.
//  - engine materials take ToTexture(): the canvas's own engine texture (engine convention, row 0 at the top), updated in
//    place by Update() — also only the changed rows.
using BdvEngine;

namespace BdvEngine.Three;

/// <summary>
/// three.js <c>THREE.CanvasTexture</c> over a <see cref="Canvas2D"/>.
/// <code>
/// // in a three.js scene (BdvEngine.Three)
/// var tex = new CanvasTexture(canvas) { colorSpace = SRGBColorSpace };
/// tex.wrapS = tex.wrapT = RepeatWrapping; tex.repeat.set(4, 4);
/// var mesh = new Mesh(new PlaneGeometry(2, 2), new MeshBasicMaterial { map = tex });
/// // paint more later, then:
/// tex.needsUpdate = true;                 // the renderer re-uploads the rows that changed
///
/// // on an engine material
/// var mat = Materials.New("board").WithMaps(map: tex.ToTexture());
/// tex.Update();                           // after painting: re-uploads into the same engine Texture
/// </code>
/// In files that also use <c>BdvEngine</c> / <c>System.Numerics</c>, import just this class
/// (<c>using CanvasTexture = BdvEngine.Three.CanvasTexture;</c>) — <c>using BdvEngine.Three;</c> there makes
/// <c>Texture</c>, <c>Vector3</c>, <c>Path</c>… ambiguous.
/// </summary>
public class CanvasTexture : Texture, ICanvasImageSource
{
    // drawImage(texture): the canvas it shows
    (int width, int height) ICanvasImageSource.ImageSize => (image.width, image.height);
    Canvas2D? ICanvasImageSource.CurrentPixels() => image;
    Canvas2D? ICanvasImageSource.GpuSource(Canvas2D target) => ReferenceEquals(image, target) ? null : image;

    // three.js constant values (subset), so code written without `using static THREE` can say CanvasTexture.RepeatWrapping
    public const int RepeatWrapping = THREE.RepeatWrapping, ClampToEdgeWrapping = THREE.ClampToEdgeWrapping, MirroredRepeatWrapping = THREE.MirroredRepeatWrapping;
    public const int NearestFilter = THREE.NearestFilter, LinearFilter = THREE.LinearFilter, LinearMipmapLinearFilter = THREE.LinearMipmapLinearFilter;
    public const string SRGBColorSpace = THREE.SRGBColorSpace, LinearSRGBColorSpace = THREE.LinearSRGBColorSpace, NoColorSpace = THREE.NoColorSpace;

    private static int _ids;
    private readonly CanvasImage _img;
    private int _uploadedVersion = -1;

    /// <param name="canvas">The canvas (three.js <c>texture.image</c>).</param>
    /// <param name="name">Registry name of the engine texture <see cref="ToTexture"/> creates (and this texture's <c>name</c>).</param>
    public CanvasTexture(Canvas2D canvas, string? name = null)
        : base(null, null, THREE.ClampToEdgeWrapping, THREE.ClampToEdgeWrapping, THREE.LinearFilter, THREE.LinearMipmapLinearFilter)
    {
        _img = new CanvasImage(canvas);
        base.image = _img;
        this.name = name ?? $"canvas_tex_{Interlocked.Increment(ref _ids)}";
        base.needsUpdate = true;   // three: a new CanvasTexture uploads on first use
    }

    /// <summary>three.js <c>new CanvasTexture(canvasElement)</c>: a DOM <c>&lt;canvas&gt;</c> (its 2D drawing surface).</summary>
    public CanvasTexture(BdvEngine.Dom.HTMLCanvasElement canvas, string? name = null) : this(canvas.canvas, name) { }

    public override bool isCanvasTexture => true;

    /// <summary>The canvas (three.js <c>texture.image</c>). Assigning another canvas re-uploads.</summary>
    public new Canvas2D image
    {
        get => _img.Canvas;
        set
        {
            _img.Canvas = value;
            base.needsUpdate = true;
        }
    }

    /// <summary>three.js <c>texture.needsUpdate = true</c> after painting (the renderer then re-uploads the changed rows);
    /// reads true until the change has been uploaded.</summary>
    public new bool needsUpdate
    {
        get => _uploadedVersion != version;
        set
        {
            if (value)
                base.needsUpdate = true;
        }
    }

    /// <summary>Engine sampling options equivalent to the three.js fields (wrapS/wrapT, filters, mipmaps, colorSpace).</summary>
    public TextureOptions Options => Renderers.TextureBridge.OptionsFor(this);

    /// <summary>The canvas as an engine texture for ENGINE materials (row 0 at the top, the engine's convention): created on
    /// the first call, re-uploaded in place (changed rows only) when the canvas was painted since — the same object every time.</summary>
    public BdvEngine.Texture ToTexture(string? textureName = null)
    {
        if (textureName != null)
            name = textureName;
        var t = _img.Canvas.ToTexture(name, Options);
        _uploadedVersion = version;
        return t;
    }

    /// <summary>Re-upload the engine texture from <see cref="ToTexture"/> if the canvas changed (call once per frame while
    /// animating it). The three.js path needs only <c>needsUpdate = true</c>.</summary>
    public void Update()
    {
        if (_img.Canvas.Texture == null)
            ToTexture();
        else
        {
            _img.Canvas.Update();
            _uploadedVersion = version;
        }
    }

    /// <summary>Free the GPU textures (the three.js one and the engine one).</summary>
    public new void dispose()
    {
        base.dispose();
        _img.Canvas.Texture?.Dispose();
    }

    public override Texture clone()
    {
        var c = new CanvasTexture(_img.Canvas);
        c.copy(this);
        ((Texture)c).image = c._img;   // copy() shares the source's image object; keep an own dirty-row consumer
        return c;
    }

    /// <summary>The canvas as a texture image: straight-alpha RGBA8, and only the rows drawn since the last upload.</summary>
    private sealed class CanvasImage : IPartialTextureImage
    {
        private Canvas2D _canvas;
        private int _consumer;
        public CanvasImage(Canvas2D c)
        {
            _canvas = c;
            _consumer = c.RegisterDirtyConsumer();
        }
        public Canvas2D Canvas
        {
            get => _canvas; set
            {
                _canvas = value;
                _consumer = value.RegisterDirtyConsumer();
            }
        }
        public int width => _canvas.width;
        public int height => _canvas.height;
        public ReadOnlySpan<byte> GetRgba() => _canvas.GetPixels();
        public (int top, int bottom) TakeDirtyRows() => _canvas.TakeDirtyRows(_consumer);
        public void CopyRows(byte[] dst, int top, int bottom, bool flipRows) => _canvas.CopyRowsStraight(dst, top, bottom, flipRows);
    }
}
