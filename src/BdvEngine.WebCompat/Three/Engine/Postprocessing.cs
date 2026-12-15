namespace BdvEngine.Three;

/// <summary>three.js post-processing <c>Pass</c> base (examples/jsm/postprocessing).</summary>
public abstract class Pass
{
    public bool enabled = true, needsSwap = true, clear, renderToScreen;
    public virtual bool isPass => true;
    public virtual void setSize(double width, double height)
    {
    }
    public virtual void dispose()
    {
    }
    /// <summary>three's <c>pass.render(renderer, writeBuffer, readBuffer, deltaTime, maskActive)</c> — run the pass by hand
    /// outside an EffectComposer (UnrealBloomPass, ShaderPass and RenderPass implement it like three).</summary>
    public virtual void render(WebGLRenderer renderer, WebGLRenderTarget? writeBuffer, WebGLRenderTarget? readBuffer, double deltaTime = 0, bool maskActive = false)
    {
    }
}

/// <summary>three.js <c>FullScreenQuad(material)</c> (postprocessing/Pass.js): one full-screen triangle drawn with
/// <c>renderer.render(mesh, camera)</c> through an <c>OrthographicCamera(-1, 1, 1, -1, 0, 1)</c>.</summary>
public class FullScreenQuad
{
    private static BufferGeometry? _geometry;
    private static readonly OrthographicCamera _camera = new(-1, 1, 1, -1, 0, 1);
    private readonly Mesh _mesh;
    public FullScreenQuad(Material? material = null)
    {
        if (_geometry == null)
        {
            _geometry = new BufferGeometry();
            _geometry.setAttribute("position", new Float32BufferAttribute(new double[] { -1, 3, 0, -1, -1, 0, 3, -1, 0 }, 3));
            _geometry.setAttribute("uv", new Float32BufferAttribute(new double[] { 0, 2, 0, 0, 2, 0 }, 2));
        }
        _mesh = new Mesh(_geometry, material);
    }
    public Material? material
    {
        get => _mesh.material; set => _mesh.material = value!;
    }
    public void render(WebGLRenderer renderer) => renderer.render(_mesh, _camera);
    public void dispose()
    {
    }
}

/// <summary>three.js <c>RenderPass(scene, camera)</c>: renders the scene into the composer's linear HDR target.</summary>
public class RenderPass : Pass
{
    public Object3D scene;
    public Camera camera;
    public Material? overrideMaterial;
    public Color? clearColor;
    public double clearAlpha;
    public bool clearDepth;
    public RenderPass(Object3D scene, Camera camera, Material? overrideMaterial = null, Color? clearColor = null, double clearAlpha = 0)
    {
        this.scene = scene;
        this.camera = camera;
        this.overrideMaterial = overrideMaterial;
        this.clearColor = clearColor;
        this.clearAlpha = clearAlpha;
        clear = true;
        needsSwap = false;
    }

    private readonly Color _oldClearColor = new();
    /// <summary>three's RenderPass.render by hand: the scene into <paramref name="readBuffer"/> (or the screen).</summary>
    public override void render(WebGLRenderer renderer, WebGLRenderTarget? writeBuffer, WebGLRenderTarget? readBuffer, double deltaTime = 0, bool maskActive = false)
    {
        bool oldAutoClear = renderer.autoClear;
        renderer.autoClear = false;
        double oldClearAlpha = renderer.getClearAlpha();
        Material? oldOverrideMaterial = null;
        var sc = scene as Scene;
        if (overrideMaterial != null && sc != null)
        {
            oldOverrideMaterial = sc.overrideMaterial;
            sc.overrideMaterial = overrideMaterial;
        }
        if (clearColor != null)
        {
            renderer.getClearColor(_oldClearColor);
            renderer.setClearColor(clearColor, renderer.getClearAlpha());
        }
        renderer.setClearAlpha(clearAlpha);
        if (clearDepth)
            renderer.clearDepth();
        renderer.setRenderTarget(renderToScreen ? null : readBuffer);
        if (clear)
            renderer.clear(renderer.autoClearColor, renderer.autoClearDepth, renderer.autoClearStencil);
        renderer.render(scene, camera);
        if (clearColor != null)
            renderer.setClearColor(_oldClearColor);
        renderer.setClearAlpha(oldClearAlpha);
        if (overrideMaterial != null && sc != null)
            sc.overrideMaterial = oldOverrideMaterial;
        renderer.autoClear = oldAutoClear;
    }
}

/// <summary>
/// three.js <c>UnrealBloomPass(resolution, strength, radius, threshold)</c>. In an <see cref="EffectComposer"/> it maps onto
/// the engine's Unreal bloom (same maths). Used by hand — <c>bloom.setSize(w, h)</c> + <c>bloom.render(renderer,
/// writeBuffer, readBuffer, dt, false)</c> — it is three r186's pass verbatim: luminosity high pass into a half-size
/// HalfFloat target, 5 mips of separable gaussian blur (kernel 6/10/14/18/22, paired bilinear taps), the weighted mip
/// composite, then additively blended (premultiplied ONE, ONE) over <c>readBuffer</c> (or the screen with
/// <c>renderToScreen</c>). Its targets and materials are created on the first by-hand render.
/// </summary>
public class UnrealBloomPass : Pass
{
    public Vector2 resolution;
    public double strength, radius, threshold;
    public Color clearColor = new(0, 0, 0);
    public int nMips = 5;
    public List<WebGLRenderTarget> renderTargetsHorizontal = new(), renderTargetsVertical = new();
    public WebGLRenderTarget? renderTargetBright;
    public Uniforms? highPassUniforms, copyUniforms;
    public ShaderMaterial? materialHighPassFilter, compositeMaterial, blendMaterial;
    public List<ShaderMaterial> separableBlurMaterials = new();
    public Vector3[] bloomTintColors = { new(1, 1, 1), new(1, 1, 1), new(1, 1, 1), new(1, 1, 1), new(1, 1, 1) };
    public static readonly Vector2 BlurDirectionX = new(1.0, 0.0);
    public static readonly Vector2 BlurDirectionY = new(0.0, 1.0);
    private readonly Color _oldClearColor = new();
    private double _oldClearAlpha = 1;
    private MeshBasicMaterial? _basic;
    private FullScreenQuad? _fsQuad;
    private double _sizeW, _sizeH;

    public UnrealBloomPass(Vector2? resolution = null, double strength = 1, double radius = 0, double threshold = 0)
    {
        this.resolution = resolution != null ? new Vector2(resolution.x, resolution.y) : new Vector2(256, 256);
        this.strength = strength;
        this.radius = radius;
        this.threshold = threshold;
        needsSwap = false;
        _sizeW = this.resolution.x;
        _sizeH = this.resolution.y;
    }

    private bool Built => _fsQuad != null;

    /// <summary>three's constructor body (targets + materials), run on the first by-hand render.</summary>
    private void Build()
    {
        int resx = (int)JsMath.round(resolution.x / 2), resy = (int)JsMath.round(resolution.y / 2);
        renderTargetBright = new WebGLRenderTarget(resx, resy, new
        {
            type = THREE.HalfFloatType,
            depthBuffer = false
        });
        renderTargetBright.texture.name = "UnrealBloomPass.bright";
        renderTargetBright.texture.generateMipmaps = false;
        for (int i = 0; i < nMips; i++)
        {
            var h = new WebGLRenderTarget(resx, resy, new
            {
                type = THREE.HalfFloatType,
                depthBuffer = false
            });
            h.texture.name = "UnrealBloomPass.h" + i;
            h.texture.generateMipmaps = false;
            renderTargetsHorizontal.Add(h);
            var v = new WebGLRenderTarget(resx, resy, new
            {
                type = THREE.HalfFloatType,
                depthBuffer = false
            });
            v.texture.name = "UnrealBloomPass.v" + i;
            v.texture.generateMipmaps = false;
            renderTargetsVertical.Add(v);
            resx = (int)JsMath.round(resx / 2.0);
            resy = (int)JsMath.round(resy / 2.0);
        }
        // luminosity high pass
        highPassUniforms = Uniforms.From(new
        {
            tDiffuse = new
            {
                value = (Texture?)null
            },
            luminosityThreshold = new
            {
                value = 1.0
            },
            smoothWidth = new
            {
                value = 1.0
            },
            defaultColor = new
            {
                value = new Color(0x000000)
            },
            defaultOpacity = new
            {
                value = 0.0
            },
        });
        highPassUniforms["luminosityThreshold"].value = threshold;
        highPassUniforms["smoothWidth"].value = 0.01;
        materialHighPassFilter = new ShaderMaterial { uniforms = highPassUniforms, vertexShader = CopyVertex, fragmentShader = HighPassFragment };
        // gaussian blur materials
        int[] kernelSizeArray = { 6, 10, 14, 18, 22 };
        resx = (int)JsMath.round(resolution.x / 2);
        resy = (int)JsMath.round(resolution.y / 2);
        for (int i = 0; i < nMips; i++)
        {
            separableBlurMaterials.Add(GetSeparableBlurMaterial(kernelSizeArray[i]));
            separableBlurMaterials[i].UniformsObject["invSize"].value = new Vector2(1.0 / resx, 1.0 / resy);
            resx = (int)JsMath.round(resx / 2.0);
            resy = (int)JsMath.round(resy / 2.0);
        }
        // composite
        compositeMaterial = GetCompositeMaterial(nMips);
        var cu = compositeMaterial.UniformsObject;
        for (int i = 0; i < 5; i++)
            cu["blurTexture" + (i + 1)].value = renderTargetsVertical[i].texture;
        cu["bloomStrength"].value = strength;
        cu["bloomRadius"].value = 0.1;
        cu["bloomFactors"].value = new double[] { 1.0, 0.8, 0.6, 0.4, 0.2 };
        cu["bloomTintColors"].value = bloomTintColors;
        // blend
        copyUniforms = Uniforms.From(new
        {
            tDiffuse = new
            {
                value = (Texture?)null
            },
            opacity = new
            {
                value = 1.0
            }
        });
        blendMaterial = new ShaderMaterial
        {
            uniforms = copyUniforms,
            vertexShader = CopyVertex,
            fragmentShader = CopyFragment,
            premultipliedAlpha = true,
            blending = THREE.AdditiveBlending,
            depthTest = false,
            depthWrite = false,
            transparent = true,
        };
        _basic = new MeshBasicMaterial();
        _fsQuad = new FullScreenQuad(null);
        ApplySize(_sizeW, _sizeH);
    }

    public override void setSize(double width, double height)
    {
        _sizeW = width;
        _sizeH = height;
        if (Built)
            ApplySize(width, height);
    }

    private void ApplySize(double width, double height)
    {
        int resx = (int)JsMath.round(width / 2), resy = (int)JsMath.round(height / 2);
        renderTargetBright!.setSize(resx, resy);
        for (int i = 0; i < nMips; i++)
        {
            renderTargetsHorizontal[i].setSize(resx, resy);
            renderTargetsVertical[i].setSize(resx, resy);
            separableBlurMaterials[i].UniformsObject["invSize"].value = new Vector2(1.0 / resx, 1.0 / resy);
            resx = (int)JsMath.round(resx / 2.0);
            resy = (int)JsMath.round(resy / 2.0);
        }
    }

    public override void render(WebGLRenderer renderer, WebGLRenderTarget? writeBuffer, WebGLRenderTarget? readBuffer, double deltaTime = 0, bool maskActive = false)
    {
        if (!Built)
            Build();
        var fs = _fsQuad!;
        renderer.getClearColor(_oldClearColor);
        _oldClearAlpha = renderer.getClearAlpha();
        bool oldAutoClear = renderer.autoClear;
        renderer.autoClear = false;
        renderer.setClearColor(clearColor, 0);
        // Render input to screen
        if (renderToScreen)
        {
            fs.material = _basic;
            _basic!.map = readBuffer?.texture;
            renderer.setRenderTarget(null);
            renderer.clear();
            fs.render(renderer);
        }
        // 1. Extract Bright Areas
        highPassUniforms!["tDiffuse"].value = readBuffer?.texture;
        highPassUniforms["luminosityThreshold"].number = threshold;   // .number: no boxing per frame
        fs.material = materialHighPassFilter;
        renderer.setRenderTarget(renderTargetBright);
        renderer.clear();
        fs.render(renderer);
        // 2. Blur All the mips progressively
        var inputRenderTarget = renderTargetBright!;
        for (int i = 0; i < nMips; i++)
        {
            fs.material = separableBlurMaterials[i];
            var u = separableBlurMaterials[i].UniformsObject;
            u["colorTexture"].value = inputRenderTarget.texture;
            u["direction"].value = BlurDirectionX;
            renderer.setRenderTarget(renderTargetsHorizontal[i]);
            renderer.clear();
            fs.render(renderer);
            u["colorTexture"].value = renderTargetsHorizontal[i].texture;
            u["direction"].value = BlurDirectionY;
            renderer.setRenderTarget(renderTargetsVertical[i]);
            renderer.clear();
            fs.render(renderer);
            inputRenderTarget = renderTargetsVertical[i];
        }
        // Composite All the mips
        fs.material = compositeMaterial;
        var cu = compositeMaterial!.UniformsObject;
        cu["bloomStrength"].number = strength;
        cu["bloomRadius"].number = radius;
        cu["bloomTintColors"].value = bloomTintColors;
        renderer.setRenderTarget(renderTargetsHorizontal[0]);
        renderer.clear();
        fs.render(renderer);
        // Blend it additively over the input texture
        fs.material = blendMaterial;
        copyUniforms!["tDiffuse"].value = renderTargetsHorizontal[0].texture;
        renderer.setRenderTarget(renderToScreen ? null : readBuffer);
        fs.render(renderer);
        // Restore renderer settings
        renderer.setClearColor(_oldClearColor, _oldClearAlpha);
        renderer.autoClear = oldAutoClear;
    }

    public override void dispose()
    {
        foreach (var t in renderTargetsHorizontal)
            t.dispose();
        foreach (var t in renderTargetsVertical)
            t.dispose();
        renderTargetBright?.dispose();
        foreach (var m in separableBlurMaterials)
            m.dispose();
        compositeMaterial?.dispose();
        blendMaterial?.dispose();
        _basic?.dispose();
        _fsQuad?.dispose();
    }

    private static ShaderMaterial GetSeparableBlurMaterial(int kernelRadius)
    {
        var coefficients = new List<double>();
        double sigma = kernelRadius / 3.0;
        for (int i = 0; i < kernelRadius; i++)
            coefficients.Add(0.39894 * Math.Exp(-0.5 * i * i / (sigma * sigma)) / sigma);
        // merge adjacent taps into single bilinear fetches (linear sampling)
        var offsets = new List<double>();
        var weights = new List<double>();
        for (int i = 1; i < kernelRadius; i += 2)
        {
            double wa = coefficients[i];
            double wb = i + 1 < kernelRadius ? coefficients[i + 1] : 0;
            double w = wa + wb;
            offsets.Add((i * wa + (i + 1) * wb) / w);
            weights.Add(w);
        }
        var m = new ShaderMaterial
        {
            uniforms = new
            {
                colorTexture = new
                {
                    value = (Texture?)null
                },
                invSize = new
                {
                    value = new Vector2(0.5, 0.5)
                },
                direction = new
                {
                    value = new Vector2(0.5, 0.5)
                },
                centerWeight = new
                {
                    value = coefficients[0]
                },
                gaussianOffsets = new
                {
                    value = offsets.ToArray()
                },
                gaussianWeights = new
                {
                    value = weights.ToArray()
                },
            },
            vertexShader = CopyVertex,
            fragmentShader = @"
				#include <common>
				varying vec2 vUv;
				uniform sampler2D colorTexture;
				uniform vec2 invSize;
				uniform vec2 direction;
				uniform float centerWeight;
				uniform float gaussianOffsets[KERNEL_PAIRS];
				uniform float gaussianWeights[KERNEL_PAIRS];
				void main() {
					vec3 diffuseSum = texture2D( colorTexture, vUv ).rgb * centerWeight;
					for ( int i = 0; i < KERNEL_PAIRS; i ++ ) {
						vec2 uvOffset = direction * invSize * gaussianOffsets[ i ];
						vec3 sample1 = texture2D( colorTexture, vUv + uvOffset ).rgb;
						vec3 sample2 = texture2D( colorTexture, vUv - uvOffset ).rgb;
						diffuseSum += ( sample1 + sample2 ) * gaussianWeights[ i ];
					}
					gl_FragColor = vec4( diffuseSum, 1.0 );
				}",
        };
        m.defines!["KERNEL_PAIRS"] = offsets.Count;
        return m;
    }

    private static ShaderMaterial GetCompositeMaterial(int nMips)
    {
        var m = new ShaderMaterial
        {
            uniforms = new
            {
                blurTexture1 = new
                {
                    value = (Texture?)null
                },
                blurTexture2 = new
                {
                    value = (Texture?)null
                },
                blurTexture3 = new
                {
                    value = (Texture?)null
                },
                blurTexture4 = new
                {
                    value = (Texture?)null
                },
                blurTexture5 = new
                {
                    value = (Texture?)null
                },
                bloomStrength = new
                {
                    value = 1.0
                },
                bloomFactors = new
                {
                    value = (double[]?)null
                },
                bloomTintColors = new
                {
                    value = (Vector3[]?)null
                },
                bloomRadius = new
                {
                    value = 0.0
                },
            },
            vertexShader = CopyVertex,
            fragmentShader = @"
				varying vec2 vUv;
				uniform sampler2D blurTexture1;
				uniform sampler2D blurTexture2;
				uniform sampler2D blurTexture3;
				uniform sampler2D blurTexture4;
				uniform sampler2D blurTexture5;
				uniform float bloomStrength;
				uniform float bloomRadius;
				uniform float bloomFactors[NUM_MIPS];
				uniform vec3 bloomTintColors[NUM_MIPS];
				float lerpBloomFactor( const in float factor ) {
					float mirrorFactor = 1.2 - factor;
					return mix( factor, mirrorFactor, bloomRadius );
				}
				void main() {
					// 3.0 for backwards compatibility with previous alpha-based intensity
					vec3 bloom = 3.0 * bloomStrength * (
						lerpBloomFactor( bloomFactors[ 0 ] ) * bloomTintColors[ 0 ] * texture2D( blurTexture1, vUv ).rgb +
						lerpBloomFactor( bloomFactors[ 1 ] ) * bloomTintColors[ 1 ] * texture2D( blurTexture2, vUv ).rgb +
						lerpBloomFactor( bloomFactors[ 2 ] ) * bloomTintColors[ 2 ] * texture2D( blurTexture3, vUv ).rgb +
						lerpBloomFactor( bloomFactors[ 3 ] ) * bloomTintColors[ 3 ] * texture2D( blurTexture4, vUv ).rgb +
						lerpBloomFactor( bloomFactors[ 4 ] ) * bloomTintColors[ 4 ] * texture2D( blurTexture5, vUv ).rgb
					);
					float bloomAlpha = max( bloom.r, max( bloom.g, bloom.b ) );
					gl_FragColor = vec4( bloom, bloomAlpha );
				}",
        };
        m.defines!["NUM_MIPS"] = nMips;
        return m;
    }

    // three's CopyShader / LuminosityHighPassShader
    internal const string CopyVertex = @"
		varying vec2 vUv;
		void main() {
			vUv = uv;
			gl_Position = projectionMatrix * modelViewMatrix * vec4( position, 1.0 );
		}";
    internal const string CopyFragment = @"
		uniform float opacity;
		uniform sampler2D tDiffuse;
		varying vec2 vUv;
		void main() {
			vec4 texel = texture2D( tDiffuse, vUv );
			gl_FragColor = opacity * texel;
		}";
    private const string HighPassFragment = @"
		uniform sampler2D tDiffuse;
		uniform vec3 defaultColor;
		uniform float defaultOpacity;
		uniform float luminosityThreshold;
		uniform float smoothWidth;
		varying vec2 vUv;
		void main() {
			vec4 texel = texture2D( tDiffuse, vUv );
			float v = luminance( texel.xyz );
			vec4 outputColor = vec4( defaultColor.rgb, defaultOpacity );
			float alpha = smoothstep( luminosityThreshold, luminosityThreshold + smoothWidth, v );
			gl_FragColor = mix( outputColor, texel, alpha );
		}";
}

/// <summary>three.js <c>OutputPass</c>: tone mapping (<c>renderer.toneMapping</c> + exposure) and the output colour
/// space conversion, done by the engine post stack's resolve.</summary>
public class OutputPass : Pass
{
    public OutputPass()
    {
        needsSwap = true;
    }

    // run by hand (outside an EffectComposer): three r186's OutputPass — tone mapping + output colour space of
    // readBuffer into writeBuffer, or to the screen with renderToScreen
    private RawShaderMaterial? _material;
    private FullScreenQuad? _fsQuad;
    private string? _outputColorSpace;
    private int _toneMapping = -1;
    public bool isOutputPass => true;
    public Uniforms uniforms => (Material.uniforms as Uniforms)!;
    public RawShaderMaterial Material => _material ??= new RawShaderMaterial(new
    {
        name = "OutputShader",
        uniforms = new
        {
            tDiffuse = new
            {
                value = (Texture?)null
            },
            toneMappingExposure = new
            {
                value = 1.0
            }
        },
        vertexShader = OutputVertex,
        fragmentShader = OutputFragment,
    });

    public override void render(WebGLRenderer renderer, WebGLRenderTarget? writeBuffer, WebGLRenderTarget? readBuffer, double deltaTime = 0, bool maskActive = false)
    {
        var mat = Material;
        _fsQuad ??= new FullScreenQuad(mat);
        Uniforms u = mat.uniforms;
        u["tDiffuse"].value = readBuffer?.texture;
        u["toneMappingExposure"].number = renderer.toneMappingExposure;
        if (_outputColorSpace != renderer.outputColorSpace || _toneMapping != renderer.toneMapping)
        {
            _outputColorSpace = renderer.outputColorSpace;
            _toneMapping = renderer.toneMapping;
            mat.defines = new Dictionary<string, object?>();
            if (_outputColorSpace == THREE.SRGBColorSpace)
                mat.defines["SRGB_TRANSFER"] = "";
            var tm = _toneMapping switch
            {
                THREE.LinearToneMapping => "LINEAR_TONE_MAPPING",
                THREE.ReinhardToneMapping => "REINHARD_TONE_MAPPING",
                THREE.CineonToneMapping => "CINEON_TONE_MAPPING",
                THREE.ACESFilmicToneMapping => "ACES_FILMIC_TONE_MAPPING",
                THREE.AgXToneMapping => "AGX_TONE_MAPPING",
                THREE.NeutralToneMapping => "NEUTRAL_TONE_MAPPING",
                THREE.CustomToneMapping => "CUSTOM_TONE_MAPPING",
                _ => null,
            };
            if (tm != null)
                mat.defines[tm] = "";
            mat.needsUpdate = true;
        }
        if (renderToScreen)
        {
            renderer.setRenderTarget(null);
            _fsQuad.render(renderer);
        }
        else
        {
            renderer.setRenderTarget(writeBuffer);
            if (clear)
                renderer.clear(renderer.autoClearColor, renderer.autoClearDepth, renderer.autoClearStencil);
            _fsQuad.render(renderer);
        }
    }

    public override void dispose()
    {
        _material?.dispose();
        _fsQuad?.dispose();
    }

    private const string OutputVertex = @"
		precision highp float;
		uniform mat4 modelViewMatrix;
		uniform mat4 projectionMatrix;
		attribute vec3 position;
		attribute vec2 uv;
		varying vec2 vUv;
		void main() {
			vUv = uv;
			gl_Position = projectionMatrix * modelViewMatrix * vec4( position, 1.0 );
		}";
    private const string OutputFragment = @"
		precision highp float;
		uniform sampler2D tDiffuse;
		#include <tonemapping_pars_fragment>
		#include <colorspace_pars_fragment>
		varying vec2 vUv;
		void main() {
			gl_FragColor = texture2D( tDiffuse, vUv );
			#ifdef LINEAR_TONE_MAPPING
				gl_FragColor.rgb = LinearToneMapping( gl_FragColor.rgb );
			#elif defined( REINHARD_TONE_MAPPING )
				gl_FragColor.rgb = ReinhardToneMapping( gl_FragColor.rgb );
			#elif defined( CINEON_TONE_MAPPING )
				gl_FragColor.rgb = CineonToneMapping( gl_FragColor.rgb );
			#elif defined( ACES_FILMIC_TONE_MAPPING )
				gl_FragColor.rgb = ACESFilmicToneMapping( gl_FragColor.rgb );
			#elif defined( AGX_TONE_MAPPING )
				gl_FragColor.rgb = AgXToneMapping( gl_FragColor.rgb );
			#elif defined( NEUTRAL_TONE_MAPPING )
				gl_FragColor.rgb = NeutralToneMapping( gl_FragColor.rgb );
			#elif defined( CUSTOM_TONE_MAPPING )
				gl_FragColor.rgb = CustomToneMapping( gl_FragColor.rgb );
			#endif
			#ifdef SRGB_TRANSFER
				gl_FragColor = sRGBTransferOETF( gl_FragColor );
			#endif
		}";
}

/// <summary>
/// three.js <c>ShaderPass(shader, textureID = "tDiffuse")</c>: a full-screen ShaderMaterial pass, run by the engine post
/// stack (<see cref="BdvEngine.PostPass"/>). <paramref name="shader"/> is a <see cref="ShaderMaterial"/> or a shader object
/// <c>new { uniforms = new { tDiffuse = new { value = (Texture?)null }, amount = new { value = 0.5 } }, vertexShader = "…",
/// fragmentShader = "…" }</c> (three's <c>CopyShader</c> shape). The vertex stage gets three's <c>position</c> / <c>uv</c>
/// (the full-screen quad) and identity matrices; the fragment stage three's <c>gl_FragColor</c>, <c>texture2D</c> and
/// <c>#include</c> chunks. Placed before the <see cref="OutputPass"/> it works on linear HDR, after it on display values
/// — as in three.
/// </summary>
public class ShaderPass : Pass
{
    public dynamic uniforms;
    public ShaderMaterial material;
    public string textureID;
    internal BdvEngine.PostPass? EnginePass;
    private int _builtStamp = int.MinValue;

    public ShaderPass(object shader, string textureID = "tDiffuse")
    {
        this.textureID = textureID;
        if (shader is ShaderMaterial sm)
        {
            material = sm;
            uniforms = sm.uniforms;
        }
        else
        {
            object? Get(string n) => OptionBag.Get(shader, n);
            var u = Uniforms.From(Get("uniforms")).clone();   // three: UniformsUtils.clone(shader.uniforms)
            material = new ShaderMaterial
            {
                uniforms = u,
                vertexShader = Get("vertexShader") as string ?? ShaderMaterial.DefaultVertex,
                fragmentShader = Get("fragmentShader") as string ?? ShaderMaterial.DefaultFragment,
            };
            if (Get("defines") is { } defs)
            {
                foreach (var (k, v) in OptionBag.Pairs(defs))
                    material.defines![k] = v;
            }
            if (Get("name") is string nm)
                material.name = nm;
            uniforms = u;
        }
    }

    /// <summary>The engine pass (rebuilt when the shader sources change).</summary>
    internal BdvEngine.PostPass Engine(BdvEngine.PostPassStage stage)
    {
        int stamp = HashCode.Combine(material.vertexShader, material.fragmentShader, material.version);
        if (EnginePass == null || stamp != _builtStamp)
        {
            EnginePass?.Shader.Dispose();
            var (vs, fs) = Translate(material.vertexShader, material.fragmentShader, material.defines);
            EnginePass = new BdvEngine.PostPass(new BdvEngine.FullscreenShader("three_shaderpass_" + material.id, fs, vs), stage, textureID)
            {
                OnBind = (sh, w, h) => Bind(sh),
            };
            _builtStamp = stamp;
        }
        EnginePass.Stage = stage;
        EnginePass.InputUniform = textureID;
        EnginePass.Enabled = enabled;
        return EnginePass;
    }

    private void Bind(BdvEngine.Shader sh)
    {
        int unit = 1;
        foreach (var (name, u) in (Uniforms)material.uniforms)
        {
            if (name == textureID)
                continue;   // the stack binds the input on unit 0
            switch (u.value)
            {
                case double d:
                    sh.SetUniform(name, (float)d);
                    break;
                case float f:
                    sh.SetUniform(name, f);
                    break;
                case int i:
                    sh.SetUniform(name, i);
                    break;
                case bool b:
                    sh.SetUniform(name, b ? 1 : 0);
                    break;
                case Vector2 v:
                    sh.SetUniform(name, new System.Numerics.Vector2((float)v.x, (float)v.y));
                    break;
                case Vector3 v:
                    sh.SetUniform(name, new System.Numerics.Vector3((float)v.x, (float)v.y, (float)v.z));
                    break;
                case Vector4 v:
                    sh.SetUniform(name, new System.Numerics.Vector4((float)v.x, (float)v.y, (float)v.z, (float)v.w));
                    break;
                case Color c:
                    sh.SetUniform(name, new System.Numerics.Vector3((float)c.r, (float)c.g, (float)c.b));
                    break;
                case Matrix4 m:
                    sh.SetUniform(name, m.ToNumerics());
                    break;
                case Texture t:
                    {
                        var et = Renderers.TextureBridge.Get(t);
                        if (et == null)
                            break;
                        et.Activate(unit);
                        sh.SetUniform(name, unit++);
                        break;
                    }
            }
        }
        BdvEngine.Gfx.Ctx.ActiveTexture(Silk.NET.OpenGL.TextureUnit.Texture0);
    }

    /// <summary>three ShaderMaterial GLSL (ES 1.0 style) → GLSL 4.1 over the post stack's full-screen triangle.</summary>
    internal static (string vs, string fs) Translate(string vertex, string fragment, Dictionary<string, object?>? defines)
    {
        static string RenameMain(string src) => System.Text.RegularExpressions.Regex.Replace(src, @"\bvoid\s+main\s*\(\s*(void)?\s*\)", "void three_main()");
        var defs = new System.Text.StringBuilder();
        if (defines != null)
        foreach (var (k, v) in defines)
            defs.Append("#define ").Append(k).Append(' ').Append(v is bool b ? (b ? "1" : "0") : Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture)).Append('\n');
        string vs = "#version 410 core\n#define varying out\n#define attribute in\n#define texture2D texture\n" + defs
                  + "const mat4 projectionMatrix = mat4(1.0), modelViewMatrix = mat4(1.0), modelMatrix = mat4(1.0), viewMatrix = mat4(1.0);\n"
                  + "const mat3 normalMatrix = mat3(1.0);\nconst vec3 cameraPosition = vec3(0.0);\n"
                  + "vec3 position; vec2 uv; vec3 normal = vec3(0.0, 0.0, 1.0);\n"
                  + RenameMain(Renderers.ProgramBuilder.ResolveIncludes(vertex))
                  + "\nvoid main() {\n\tuv = vec2((gl_VertexID << 1) & 2, gl_VertexID & 2);\n\tposition = vec3(uv * 2.0 - 1.0, 0.0);\n\tthree_main();\n}\n";
        string fs = "#version 410 core\n#define varying in\nlayout(location = 0) out vec4 pc_fragColor;\n#define gl_FragColor pc_fragColor\n#define texture2D texture\n" + defs
                  + Renderers.ProgramBuilder.ResolveIncludes("#include <colorspace_pars_fragment>\n")
                  + "vec4 linearToOutputTexel( vec4 value ) { return value; }\n"   // a render target: no output conversion
                  + "const vec3 cameraPosition = vec3(0.0);\n"
                  + Renderers.ProgramBuilder.ResolveIncludes(fragment);
        return (vs, fs);
    }

    private FullScreenQuad? _fsQuad;
    /// <summary>three's ShaderPass.render by hand: <c>uniforms[textureID] = readBuffer.texture</c>, the full-screen quad into
    /// <paramref name="writeBuffer"/> (or the screen with <see cref="Pass.renderToScreen"/>).</summary>
    public override void render(WebGLRenderer renderer, WebGLRenderTarget? writeBuffer, WebGLRenderTarget? readBuffer, double deltaTime = 0, bool maskActive = false)
    {
        var u = material.UniformsObject;
        if (u.TryGetValue(textureID, out var tex))
            tex.value = readBuffer?.texture;
        _fsQuad ??= new FullScreenQuad(material);
        _fsQuad.material = material;
        if (renderToScreen)
        {
            renderer.setRenderTarget(null);
            _fsQuad.render(renderer);
        }
        else
        {
            renderer.setRenderTarget(writeBuffer);
            if (clear)
                renderer.clear(renderer.autoClearColor, renderer.autoClearDepth, renderer.autoClearStencil);
            _fsQuad.render(renderer);
        }
    }

    public override void dispose()
    {
        EnginePass?.Shader.Dispose();
        EnginePass = null;
        _fsQuad?.dispose();
    }
}

/// <summary>
/// three.js <c>EffectComposer(renderer)</c>. A renderer that draws immediately (its own canvas, or the window drawing buffer
/// — the default) runs three r186's composer verbatim: two HalfFloat ping-pong targets of the renderer's drawing-buffer
/// size, each enabled pass rendered by hand (<c>pass.render(renderer, writeBuffer, readBuffer, dt, maskActive)</c>, the last
/// one to the screen), buffers swapped after passes with <c>needsSwap</c>. With <see cref="WebGLRenderer.screenThroughEngine"/>
/// it maps onto the engine post stack instead: <c>RenderPass</c> renders linear HDR, <c>UnrealBloomPass</c> blooms,
/// <c>ShaderPass</c>es run before / after the <c>OutputPass</c>, which tone-maps and encodes. Call <see cref="render"/>
/// instead of <c>renderer.render</c>, as in three. (MaskPass is not supported.)
/// </summary>
public class EffectComposer
{
    public readonly WebGLRenderer renderer;
    public readonly List<Pass> passes = new();
    public bool renderToScreen = true;
    public WebGLRenderTarget renderTarget1, renderTarget2, writeBuffer, readBuffer;
    private double _pixelRatio, _width, _height;
    private ShaderPass? _copyPass;
    /// <summary>three's <c>copyPass</c> (CopyShader, NoBlending).</summary>
    public ShaderPass copyPass => _copyPass ??= MakeCopyPass();
    private static ShaderPass MakeCopyPass()
    {
        var p = new ShaderPass(new
        {
            name = "CopyShader",
            uniforms = new
            {
                tDiffuse = new
                {
                    value = (Texture?)null
                },
                opacity = new
                {
                    value = 1.0
                }
            },
            vertexShader = UnrealBloomPass.CopyVertex,
            fragmentShader = UnrealBloomPass.CopyFragment,
        });
        p.material.blending = THREE.NoBlending;
        return p;
    }

    public EffectComposer(WebGLRenderer renderer, WebGLRenderTarget? renderTarget = null)
    {
        this.renderer = renderer;
        _pixelRatio = renderer.getPixelRatio();
        if (renderTarget == null)
        {
            var size = renderer.getSize(new Vector2());
            _width = size.x;
            _height = size.y;
            renderTarget = new WebGLRenderTarget(_width * _pixelRatio, _height * _pixelRatio, new
            {
                type = THREE.HalfFloatType
            });
            renderTarget.texture.name = "EffectComposer.rt1";
        }
        else
        {
            _width = renderTarget.width;
            _height = renderTarget.height;
        }
        renderTarget1 = renderTarget;
        renderTarget2 = renderTarget.clone();
        renderTarget2.texture.name = "EffectComposer.rt2";
        writeBuffer = renderTarget1;
        readBuffer = renderTarget2;
    }
    public void swapBuffers()
    {
        (readBuffer, writeBuffer) = (writeBuffer, readBuffer);
    }
    public void addPass(Pass pass)
    {
        passes.Add(pass);
        pass.setSize(_width * _pixelRatio, _height * _pixelRatio);
    }
    public void insertPass(Pass pass, int index)
    {
        passes.Insert(index, pass);
        pass.setSize(_width * _pixelRatio, _height * _pixelRatio);
    }
    public void removePass(Pass pass)
    {
        passes.Remove(pass);
    }
    public bool isLastEnabledPass(int passIndex)
    {
        for (int i = passIndex + 1; i < passes.Count; i++)
        if (passes[i].enabled)
            return false;
        return true;
    }
    public void reset(WebGLRenderTarget? renderTarget = null)
    {
        if (renderTarget == null)
        {
            var size = renderer.getSize(new Vector2());
            _pixelRatio = renderer.getPixelRatio();
            _width = size.x;
            _height = size.y;
            renderTarget = renderTarget1.clone();
            renderTarget.setSize(_width * _pixelRatio, _height * _pixelRatio);
        }
        renderTarget1.dispose();
        renderTarget2.dispose();
        renderTarget1 = renderTarget;
        renderTarget2 = renderTarget.clone();
        writeBuffer = renderTarget1;
        readBuffer = renderTarget2;
    }
    public void setSize(double width, double height)
    {
        _width = width;
        _height = height;
        double ew = _width * _pixelRatio, eh = _height * _pixelRatio;
        renderTarget1.setSize(ew, eh);
        renderTarget2.setSize(ew, eh);
        foreach (var p in passes)
            p.setSize(ew, eh);
    }
    public void setPixelRatio(double pixelRatio)
    {
        _pixelRatio = pixelRatio;
        setSize(_width, _height);
    }
    public void dispose()
    {
        renderTarget1.dispose();
        renderTarget2.dispose();
        _copyPass?.dispose();
    }

    public void render(double? deltaTime = null)
    {
        if (!renderer.screenThroughEngine)
        {
            // three's EffectComposer.render (the passes draw immediately, like every render of this renderer)
            var currentRenderTarget = renderer.getRenderTarget();
            double dt = deltaTime ?? 0;
            for (int i = 0; i < passes.Count; i++)
            {
                var pass = passes[i];
                if (!pass.enabled)
                    continue;
                pass.renderToScreen = renderToScreen && isLastEnabledPass(i);
                pass.render(renderer, writeBuffer, readBuffer, dt, false);
                if (pass.needsSwap)
                    swapBuffers();
            }
            renderer.setRenderTarget(currentRenderTarget);
            return;
        }
        RenderPass? rp = null;
        var post = new WebGLRenderer.PostSettings { Output = false };
        foreach (var p in passes)
        {
            if (!p.enabled)
                continue;
            switch (p)
            {
                case RenderPass r:
                    rp ??= r;
                    break;
                case UnrealBloomPass b:
                    post.Bloom = true;
                    post.BloomStrength = b.strength;
                    post.BloomRadius = b.radius;
                    post.BloomThreshold = b.threshold;
                    break;
                case OutputPass:
                    post.Output = true;
                    break;
                // before the OutputPass: linear HDR; after it: display values (three's order)
                case ShaderPass sp:
                    post.Passes.Add(sp.Engine(post.Output ? BdvEngine.PostPassStage.Display : BdvEngine.PostPassStage.Hdr));
                    break;
            }
        }
        if (rp == null)
            return;
        var scene = rp.scene as Scene;
        var savedOverride = scene?.overrideMaterial;
        if (scene != null && rp.overrideMaterial != null)
            scene.overrideMaterial = rp.overrideMaterial;
        renderer.Present(rp.scene, rp.camera, toScreen: false, post);
        if (scene != null && rp.overrideMaterial != null)
            scene.overrideMaterial = savedOverride;
    }
}
