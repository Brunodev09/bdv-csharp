namespace BdvEngine.Three;

/// <summary>
/// three r186's <c>OutlinePass(resolution, scene, camera, selectedObjects)</c> (examples/jsm/postprocessing/OutlinePass.js),
/// verbatim, run by hand: the non-selected objects' depth (a DoubleSide <see cref="MeshDepthMaterial"/> with RGBA packing
/// as the scene override), the selected meshes' mask (visible / hidden behind other objects) against it, a half-size
/// downsample, edge detection, a separable blur at half and quarter size, and the edges added over <c>readBuffer</c>
/// (AdditiveBlending). Points and lines are hidden while the masks render; only meshes and sprites take part.
/// <see cref="selectedObjects"/> takes a JS array as is (an <c>IList</c>: later pushes are seen, like three).
/// </summary>
public class OutlinePass : Pass
{
    public Object3D renderScene;
    public Camera renderCamera;
    public IList<Object3D> selectedObjects;
    public Color visibleEdgeColor = new(1, 1, 1);
    public Color hiddenEdgeColor = new(0.1, 0.04, 0.02);
    public double edgeGlow = 0.0;
    public bool usePatternTexture;
    public Texture? patternTexture;
    public double edgeThickness = 1.0;
    public double edgeStrength = 3.0;
    public double downSampleRatio = 2;
    public double pulsePeriod = 0;
    public Vector2 resolution;
    public WebGLRenderTarget renderTargetMaskBuffer, renderTargetDepthBuffer, renderTargetMaskDownSampleBuffer,
                             renderTargetBlurBuffer1, renderTargetBlurBuffer2, renderTargetEdgeBuffer1, renderTargetEdgeBuffer2;
    public MeshDepthMaterial depthMaterial;
    public ShaderMaterial prepareMaskMaterial, edgeDetectionMaterial, separableBlurMaterial1, separableBlurMaterial2, overlayMaterial, materialCopy;
    public Uniforms copyUniforms;
    public double oldClearAlpha = 1;
    public Color tempPulseColor1 = new(), tempPulseColor2 = new();
    public Matrix4 textureMatrix = new();
    public static readonly Vector2 BlurDirectionX = new(1.0, 0.0);
    public static readonly Vector2 BlurDirectionY = new(0.0, 1.0);

    private readonly Dictionary<Object3D, bool> _visibilityCache = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<Object3D> _selectionCache = new(ReferenceEqualityComparer.Instance);
    private readonly List<Object3D> _selectionOrder = new();
    private readonly Color _oldClearColor = new();
    private readonly FullScreenQuad _fsQuad;

    public OutlinePass(Vector2? resolution, Object3D scene, Camera camera, IList<Object3D>? selectedObjects = null)
    {
        renderScene = scene;
        renderCamera = camera;
        this.selectedObjects = selectedObjects ?? new List<Object3D>();

        this.resolution = resolution != null ? new Vector2(resolution.x, resolution.y) : new Vector2(256, 256);

        double resx = JsMath.round(this.resolution.x / downSampleRatio);
        double resy = JsMath.round(this.resolution.y / downSampleRatio);

        renderTargetMaskBuffer = new WebGLRenderTarget(this.resolution.x, this.resolution.y);
        renderTargetMaskBuffer.texture.name = "OutlinePass.mask";
        renderTargetMaskBuffer.texture.generateMipmaps = false;

        depthMaterial = new MeshDepthMaterial();
        depthMaterial.side = THREE.DoubleSide;
        depthMaterial.depthPacking = THREE.RGBADepthPacking;
        depthMaterial.blending = THREE.NoBlending;

        prepareMaskMaterial = _getPrepareMaskMaterial();
        prepareMaskMaterial.side = THREE.DoubleSide;
        prepareMaskMaterial.fragmentShader = replaceDepthToViewZ(prepareMaskMaterial.fragmentShader, renderCamera);

        renderTargetDepthBuffer = new WebGLRenderTarget(this.resolution.x, this.resolution.y, new
        {
            type = THREE.HalfFloatType
        });
        renderTargetDepthBuffer.texture.name = "OutlinePass.depth";
        renderTargetDepthBuffer.texture.generateMipmaps = false;

        renderTargetMaskDownSampleBuffer = new WebGLRenderTarget(resx, resy, new
        {
            type = THREE.HalfFloatType,
            depthBuffer = false
        });
        renderTargetMaskDownSampleBuffer.texture.name = "OutlinePass.depthDownSample";
        renderTargetMaskDownSampleBuffer.texture.generateMipmaps = false;

        renderTargetBlurBuffer1 = new WebGLRenderTarget(resx, resy, new
        {
            type = THREE.HalfFloatType,
            depthBuffer = false
        });
        renderTargetBlurBuffer1.texture.name = "OutlinePass.blur1";
        renderTargetBlurBuffer1.texture.generateMipmaps = false;
        renderTargetBlurBuffer2 = new WebGLRenderTarget(JsMath.round(resx / 2), JsMath.round(resy / 2), new
        {
            type = THREE.HalfFloatType,
            depthBuffer = false
        });
        renderTargetBlurBuffer2.texture.name = "OutlinePass.blur2";
        renderTargetBlurBuffer2.texture.generateMipmaps = false;

        edgeDetectionMaterial = _getEdgeDetectionMaterial();
        renderTargetEdgeBuffer1 = new WebGLRenderTarget(resx, resy, new
        {
            type = THREE.HalfFloatType,
            depthBuffer = false
        });
        renderTargetEdgeBuffer1.texture.name = "OutlinePass.edge1";
        renderTargetEdgeBuffer1.texture.generateMipmaps = false;
        renderTargetEdgeBuffer2 = new WebGLRenderTarget(JsMath.round(resx / 2), JsMath.round(resy / 2), new
        {
            type = THREE.HalfFloatType,
            depthBuffer = false
        });
        renderTargetEdgeBuffer2.texture.name = "OutlinePass.edge2";
        renderTargetEdgeBuffer2.texture.generateMipmaps = false;

        const int MAX_EDGE_THICKNESS = 4;
        const int MAX_EDGE_GLOW = 4;

        separableBlurMaterial1 = _getSeparableBlurMaterial(MAX_EDGE_THICKNESS);
        ((Vector2)separableBlurMaterial1.UniformsObject["texSize"].value!).set(resx, resy);
        separableBlurMaterial1.UniformsObject["kernelRadius"].value = 1.0;
        separableBlurMaterial2 = _getSeparableBlurMaterial(MAX_EDGE_GLOW);
        ((Vector2)separableBlurMaterial2.UniformsObject["texSize"].value!).set(JsMath.round(resx / 2), JsMath.round(resy / 2));
        separableBlurMaterial2.UniformsObject["kernelRadius"].value = (double)MAX_EDGE_GLOW;

        // Overlay material
        overlayMaterial = _getOverlayMaterial();

        // copy material
        copyUniforms = UniformsUtils.clone(CopyShader.uniforms);
        materialCopy = new ShaderMaterial
        {
            uniforms = copyUniforms,
            vertexShader = CopyShader.vertexShader,
            fragmentShader = CopyShader.fragmentShader,
            blending = THREE.NoBlending,
            depthTest = false,
            depthWrite = false,
        };

        enabled = true;
        needsSwap = false;

        _fsQuad = new FullScreenQuad(null);

        static string replaceDepthToViewZ(string s, Camera camera)
        {
            string type = camera.isPerspectiveCamera ? "perspective" : "orthographic";
            return s.Replace("DEPTH_TO_VIEW_Z", type + "DepthToViewZ");
        }
    }

    public override void dispose()
    {
        renderTargetMaskBuffer.dispose();
        renderTargetDepthBuffer.dispose();
        renderTargetMaskDownSampleBuffer.dispose();
        renderTargetBlurBuffer1.dispose();
        renderTargetBlurBuffer2.dispose();
        renderTargetEdgeBuffer1.dispose();
        renderTargetEdgeBuffer2.dispose();
        depthMaterial.dispose();
        prepareMaskMaterial.dispose();
        edgeDetectionMaterial.dispose();
        separableBlurMaterial1.dispose();
        separableBlurMaterial2.dispose();
        overlayMaterial.dispose();
        materialCopy.dispose();
        _fsQuad.dispose();
    }

    public override void setSize(double width, double height)
    {
        renderTargetMaskBuffer.setSize(width, height);
        renderTargetDepthBuffer.setSize(width, height);

        double resx = JsMath.round(width / downSampleRatio);
        double resy = JsMath.round(height / downSampleRatio);
        renderTargetMaskDownSampleBuffer.setSize(resx, resy);
        renderTargetBlurBuffer1.setSize(resx, resy);
        renderTargetEdgeBuffer1.setSize(resx, resy);
        ((Vector2)separableBlurMaterial1.UniformsObject["texSize"].value!).set(resx, resy);

        resx = JsMath.round(resx / 2);
        resy = JsMath.round(resy / 2);

        renderTargetBlurBuffer2.setSize(resx, resy);
        renderTargetEdgeBuffer2.setSize(resx, resy);

        ((Vector2)separableBlurMaterial2.UniformsObject["texSize"].value!).set(resx, resy);
    }

    public override void render(WebGLRenderer renderer, WebGLRenderTarget? writeBuffer, WebGLRenderTarget? readBuffer, double deltaTime = 0, bool maskActive = false)
    {
        var scene = renderScene as Scene;
        if (selectedObjects.Count > 0)
        {
            renderer.getClearColor(_oldClearColor);
            oldClearAlpha = renderer.getClearAlpha();
            bool oldAutoClear = renderer.autoClear;

            renderer.autoClear = false;

            // (maskActive: the engine has no MaskPass, so the stencil test is never on here)

            renderer.setClearColor(0xffffff, 1);

            _updateSelectionCache();

            // Make selected objects invisible
            _changeVisibilityOfSelectedObjects(false);

            var currentBackground = scene?.background;
            var currentOverrideMaterial = scene?.overrideMaterial;
            if (scene != null)
                scene.background = null;

            // 1. Draw Non Selected objects in the depth buffer
            if (scene != null)
                scene.overrideMaterial = depthMaterial;
            renderer.setRenderTarget(renderTargetDepthBuffer);
            renderer.clear();
            renderer.render(renderScene, renderCamera);

            // Make selected objects visible
            _changeVisibilityOfSelectedObjects(true);
            _visibilityCache.Clear();

            // Update Texture Matrix for Depth compare
            _updateTextureMatrix();

            // Make non selected objects invisible, and draw only the selected objects, by comparing the depth buffer of non selected objects
            _changeVisibilityOfNonSelectedObjects(false);
            if (scene != null)
                scene.overrideMaterial = prepareMaskMaterial;
            var pmu = prepareMaskMaterial.UniformsObject;
            ((Vector2)pmu["cameraNearFar"].value!).set(renderCamera.near, renderCamera.far);
            pmu["depthTexture"].value = renderTargetDepthBuffer.texture;
            pmu["textureMatrix"].value = textureMatrix;
            renderer.setRenderTarget(renderTargetMaskBuffer);
            renderer.clear();
            renderer.render(renderScene, renderCamera);
            _changeVisibilityOfNonSelectedObjects(true);
            _visibilityCache.Clear();
            _selectionCache.Clear();
            _selectionOrder.Clear();

            if (scene != null)
            {
                scene.background = currentBackground;
                scene.overrideMaterial = currentOverrideMaterial;
            }

            // 2. Downsample to Half resolution
            _fsQuad.material = materialCopy;
            copyUniforms["tDiffuse"].value = renderTargetMaskBuffer.texture;
            renderer.setRenderTarget(renderTargetMaskDownSampleBuffer);
            renderer.clear();
            _fsQuad.render(renderer);

            tempPulseColor1.copy(visibleEdgeColor);
            tempPulseColor2.copy(hiddenEdgeColor);

            if (pulsePeriod > 0)
            {
                double scalar = (1 + 0.25) / 2 + JsMath.cos(THREE.performance.now() * 0.01 / pulsePeriod) * (1.0 - 0.25) / 2;
                tempPulseColor1.multiplyScalar(scalar);
                tempPulseColor2.multiplyScalar(scalar);
            }

            // 3. Apply Edge Detection Pass
            _fsQuad.material = edgeDetectionMaterial;
            var eu = edgeDetectionMaterial.UniformsObject;
            eu["maskTexture"].value = renderTargetMaskDownSampleBuffer.texture;
            ((Vector2)eu["texSize"].value!).set(renderTargetMaskDownSampleBuffer.width, renderTargetMaskDownSampleBuffer.height);
            eu["visibleEdgeColor"].value = tempPulseColor1;
            eu["hiddenEdgeColor"].value = tempPulseColor2;
            renderer.setRenderTarget(renderTargetEdgeBuffer1);
            renderer.clear();
            _fsQuad.render(renderer);

            // 4. Apply Blur on Half res
            _fsQuad.material = separableBlurMaterial1;
            var b1 = separableBlurMaterial1.UniformsObject;
            b1["colorTexture"].value = renderTargetEdgeBuffer1.texture;
            b1["direction"].value = BlurDirectionX;
            b1["kernelRadius"].number = edgeThickness;
            renderer.setRenderTarget(renderTargetBlurBuffer1);
            renderer.clear();
            _fsQuad.render(renderer);
            b1["colorTexture"].value = renderTargetBlurBuffer1.texture;
            b1["direction"].value = BlurDirectionY;
            renderer.setRenderTarget(renderTargetEdgeBuffer1);
            renderer.clear();
            _fsQuad.render(renderer);

            // Apply Blur on quarter res
            _fsQuad.material = separableBlurMaterial2;
            var b2 = separableBlurMaterial2.UniformsObject;
            b2["colorTexture"].value = renderTargetEdgeBuffer1.texture;
            b2["direction"].value = BlurDirectionX;
            renderer.setRenderTarget(renderTargetBlurBuffer2);
            renderer.clear();
            _fsQuad.render(renderer);
            b2["colorTexture"].value = renderTargetBlurBuffer2.texture;
            b2["direction"].value = BlurDirectionY;
            renderer.setRenderTarget(renderTargetEdgeBuffer2);
            renderer.clear();
            _fsQuad.render(renderer);

            // Blend it additively over the input texture
            _fsQuad.material = overlayMaterial;
            var ou = overlayMaterial.UniformsObject;
            ou["maskTexture"].value = renderTargetMaskBuffer.texture;
            ou["edgeTexture1"].value = renderTargetEdgeBuffer1.texture;
            ou["edgeTexture2"].value = renderTargetEdgeBuffer2.texture;
            ou["patternTexture"].value = patternTexture;
            ou["edgeStrength"].number = edgeStrength;
            ou["edgeGlow"].number = edgeGlow;
            ou["usePatternTexture"].value = usePatternTexture;

            renderer.setRenderTarget(readBuffer);
            _fsQuad.render(renderer);

            renderer.setClearColor(_oldClearColor, oldClearAlpha);
            renderer.autoClear = oldAutoClear;
        }

        if (renderToScreen)
        {
            _fsQuad.material = materialCopy;
            copyUniforms["tDiffuse"].value = readBuffer?.texture;
            renderer.setRenderTarget(null);
            _fsQuad.render(renderer);
        }
    }

    // internals

    private void _updateSelectionCache()
    {
        var cache = _selectionCache;
        var order = _selectionOrder;
        void gatherSelectedMeshesCallBack(Object3D o)
        {
            if (o.isMesh && cache.Add(o))
                order.Add(o);
        }
        cache.Clear();
        order.Clear();
        for (int i = 0; i < selectedObjects.Count; i++)
        {
            var selectedObject = selectedObjects[i];
            selectedObject?.traverse(gatherSelectedMeshesCallBack);
        }
    }

    private void _changeVisibilityOfSelectedObjects(bool bVisible)
    {
        var cache = _visibilityCache;
        foreach (var mesh in _selectionOrder)
        {
            if (bVisible)
            {
                // (three: cache.get(mesh), undefined → falsy)
                mesh.visible = cache.TryGetValue(mesh, out var v) && v;
            }
            else
            {
                cache[mesh] = mesh.visible;
                mesh.visible = bVisible;
            }
        }
    }

    private void _changeVisibilityOfNonSelectedObjects(bool bVisible)
    {
        var visibilityCache = _visibilityCache;
        var selectionCache = _selectionCache;
        void VisibilityChangeCallBack(Object3D o)
        {
            if (o.isPoints || o.isLine)
            {
                // the visibility of points and lines is always set to false in order to
                // not affect the outline computation
                if (bVisible)
                {
                    o.visible = visibilityCache.TryGetValue(o, out var v) && v; // restore
                }
                else
                {
                    visibilityCache[o] = o.visible;
                    o.visible = bVisible;
                }
            }
            else if (o.isMesh || o.isSprite)
            {
                // only meshes and sprites are supported by OutlinePass
                if (!selectionCache.Contains(o))
                {
                    bool visibility = o.visible;
                    if (!bVisible || (visibilityCache.TryGetValue(o, out var v) && v))
                    {
                        o.visible = bVisible;
                    }
                    visibilityCache[o] = visibility;
                }
            }
        }
        renderScene.traverse(VisibilityChangeCallBack);
    }

    private void _updateTextureMatrix()
    {
        textureMatrix.set(0.5, 0.0, 0.0, 0.5,
            0.0, 0.5, 0.0, 0.5,
            0.0, 0.0, 0.5, 0.5,
            0.0, 0.0, 0.0, 1.0);
        textureMatrix.multiply(renderCamera.projectionMatrix);
        textureMatrix.multiply(renderCamera.matrixWorldInverse);
    }

    private static ShaderMaterial _getPrepareMaskMaterial() => new()
    {
        uniforms = new
        {
            depthTexture = new
            {
                value = (Texture?)null
            },
            cameraNearFar = new
            {
                value = new Vector2(0.5, 0.5)
            },
            textureMatrix = new
            {
                value = (Matrix4?)null
            },
        },
        vertexShader =
            @"#include <batching_pars_vertex>
				#include <morphtarget_pars_vertex>
				#include <skinning_pars_vertex>

				varying vec4 projTexCoord;
				varying vec4 vPosition;
				uniform mat4 textureMatrix;

				void main() {

					#include <batching_vertex>
					#include <skinbase_vertex>
					#include <begin_vertex>
					#include <morphtarget_vertex>
					#include <skinning_vertex>
					#include <project_vertex>

					vPosition = mvPosition;

					vec4 worldPosition = vec4( transformed, 1.0 );

					#ifdef USE_INSTANCING

						worldPosition = instanceMatrix * worldPosition;

					#endif

					worldPosition = modelMatrix * worldPosition;

					projTexCoord = textureMatrix * worldPosition;

				}",
        fragmentShader =
            @"#include <packing>
				varying vec4 vPosition;
				varying vec4 projTexCoord;
				uniform sampler2D depthTexture;
				uniform vec2 cameraNearFar;

				void main() {

					float depth = unpackRGBAToDepth(texture2DProj( depthTexture, projTexCoord ));
					float viewZ = - DEPTH_TO_VIEW_Z( depth, cameraNearFar.x, cameraNearFar.y );
					float depthTest = (-vPosition.z > viewZ) ? 1.0 : 0.0;
					gl_FragColor = vec4(0.0, depthTest, 1.0, 1.0);

				}",
    };

    private static ShaderMaterial _getEdgeDetectionMaterial() => new()
    {
        uniforms = new
        {
            maskTexture = new
            {
                value = (Texture?)null
            },
            texSize = new
            {
                value = new Vector2(0.5, 0.5)
            },
            visibleEdgeColor = new
            {
                value = (object)new Vector3(1.0, 1.0, 1.0)
            },
            hiddenEdgeColor = new
            {
                value = (object)new Vector3(1.0, 1.0, 1.0)
            },
        },
        vertexShader =
            @"varying vec2 vUv;

				void main() {
					vUv = uv;
					gl_Position = projectionMatrix * modelViewMatrix * vec4( position, 1.0 );
				}",
        fragmentShader =
            @"varying vec2 vUv;

				uniform sampler2D maskTexture;
				uniform vec2 texSize;
				uniform vec3 visibleEdgeColor;
				uniform vec3 hiddenEdgeColor;

				void main() {
					vec2 invSize = 1.0 / texSize;
					vec4 uvOffset = vec4(1.0, 0.0, 0.0, 1.0) * vec4(invSize, invSize);
					vec4 c1 = texture2D( maskTexture, vUv + uvOffset.xy);
					vec4 c2 = texture2D( maskTexture, vUv - uvOffset.xy);
					vec4 c3 = texture2D( maskTexture, vUv + uvOffset.yw);
					vec4 c4 = texture2D( maskTexture, vUv - uvOffset.yw);
					float diff1 = (c1.r - c2.r)*0.5;
					float diff2 = (c3.r - c4.r)*0.5;
					float d = length( vec2(diff1, diff2) );
					float a1 = min(c1.g, c2.g);
					float a2 = min(c3.g, c4.g);
					float visibilityFactor = min(a1, a2);
					vec3 edgeColor = 1.0 - visibilityFactor > 0.001 ? visibleEdgeColor : hiddenEdgeColor;
					gl_FragColor = vec4(edgeColor, 1.0) * vec4(d);
				}",
    };

    private static ShaderMaterial _getSeparableBlurMaterial(int maxRadius)
    {
        var m = new ShaderMaterial
        {
            uniforms = new
            {
                colorTexture = new
                {
                    value = (Texture?)null
                },
                texSize = new
                {
                    value = new Vector2(0.5, 0.5)
                },
                direction = new
                {
                    value = new Vector2(0.5, 0.5)
                },
                kernelRadius = new
                {
                    value = 1.0
                },
            },
            vertexShader =
                @"varying vec2 vUv;

				void main() {
					vUv = uv;
					gl_Position = projectionMatrix * modelViewMatrix * vec4( position, 1.0 );
				}",
            fragmentShader =
                @"#include <common>
				varying vec2 vUv;
				uniform sampler2D colorTexture;
				uniform vec2 texSize;
				uniform vec2 direction;
				uniform float kernelRadius;

				float gaussianPdf(in float x, in float sigma) {
					return 0.39894 * exp( -0.5 * x * x/( sigma * sigma))/sigma;
				}

				void main() {
					vec2 invSize = 1.0 / texSize;
					float sigma = kernelRadius/2.0;
					float weightSum = gaussianPdf(0.0, sigma);
					vec4 diffuseSum = texture2D( colorTexture, vUv) * weightSum;
					vec2 delta = direction * invSize * kernelRadius/float(MAX_RADIUS);
					vec2 uvOffset = delta;
					for( int i = 1; i <= MAX_RADIUS; i ++ ) {
						float x = kernelRadius * float(i) / float(MAX_RADIUS);
						float w = gaussianPdf(x, sigma);
						vec4 sample1 = texture2D( colorTexture, vUv + uvOffset);
						vec4 sample2 = texture2D( colorTexture, vUv - uvOffset);
						diffuseSum += ((sample1 + sample2) * w);
						weightSum += (2.0 * w);
						uvOffset += delta;
					}
					gl_FragColor = diffuseSum/weightSum;
				}",
        };
        m.defines!["MAX_RADIUS"] = maxRadius;
        return m;
    }

    private static ShaderMaterial _getOverlayMaterial() => new()
    {
        uniforms = new
        {
            maskTexture = new
            {
                value = (Texture?)null
            },
            edgeTexture1 = new
            {
                value = (Texture?)null
            },
            edgeTexture2 = new
            {
                value = (Texture?)null
            },
            patternTexture = new
            {
                value = (Texture?)null
            },
            edgeStrength = new
            {
                value = 1.0
            },
            edgeGlow = new
            {
                value = 1.0
            },
            usePatternTexture = new
            {
                value = (object)0.0
            },
        },
        vertexShader =
            @"varying vec2 vUv;

				void main() {
					vUv = uv;
					gl_Position = projectionMatrix * modelViewMatrix * vec4( position, 1.0 );
				}",
        fragmentShader =
            @"varying vec2 vUv;

				uniform sampler2D maskTexture;
				uniform sampler2D edgeTexture1;
				uniform sampler2D edgeTexture2;
				uniform sampler2D patternTexture;
				uniform float edgeStrength;
				uniform float edgeGlow;
				uniform bool usePatternTexture;

				void main() {
					vec4 edgeValue1 = texture2D(edgeTexture1, vUv);
					vec4 edgeValue2 = texture2D(edgeTexture2, vUv);
					vec4 maskColor = texture2D(maskTexture, vUv);
					vec4 patternColor = texture2D(patternTexture, 6.0 * vUv);
					float visibilityFactor = 1.0 - maskColor.g > 0.0 ? 1.0 : 0.5;
					vec4 edgeValue = edgeValue1 + edgeValue2 * edgeGlow;
					vec4 finalColor = edgeStrength * maskColor.r * edgeValue;
					if(usePatternTexture)
						finalColor += + visibilityFactor * (1.0 - maskColor.r) * (1.0 - patternColor.r);
					gl_FragColor = finalColor;
				}",
        blending = THREE.AdditiveBlending,
        depthTest = false,
        depthWrite = false,
        transparent = true,
    };
}
