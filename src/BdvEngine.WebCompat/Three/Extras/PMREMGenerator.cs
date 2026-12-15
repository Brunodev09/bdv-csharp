using BdvEngine.Three.Renderers;

namespace BdvEngine.Three;

/// <summary>
/// three.js r186 <c>PMREMGenerator</c>: prefiltered, mipmapped radiance environment maps in three's CubeUV layout
/// (HalfFloat target 3·max(size,112) × 4·size), rendered through the renderer exactly like three — the scene into six
/// 90° faces, an optional spherical-Gaussian blur, then GGX VNDF importance-sampled roughness levels. The result's
/// <c>.texture</c> works as <c>scene.environment</c> / <c>material.envMap</c> (Standard / Physical / Lambert / Phong
/// image-based lighting, Basic / Lambert / Phong reflections). Equirectangular textures assigned as environments are
/// converted automatically (like three's WebGLEnvironments). Cube textures are not supported (the engine has no
/// <c>CubeTexture</c>): <see cref="fromCubemap"/> converts an equirectangular texture instead.
/// </summary>
public class PMREMGenerator
{
    private const int LOD_MIN = 4;
    private const int EXTRA_LODS = 6;
    private const int BLUR_SAMPLES = 20;
    private const int GGX_SAMPLES = 256;

    private static readonly OrthographicCamera _flatCamera = new();
    private static readonly Color _clearColor = new();
    private static readonly Vector3 _origin = new();
    private static readonly Vector3 _direction = new();
    private WebGLRenderTarget? _oldTarget;
    private int _oldActiveCubeFace, _oldActiveMipmapLevel;

    /// <summary>Depth of PMREM work in progress (its own renders must not start conversions of their own).</summary>
    internal static int Busy;

    private readonly WebGLRenderer _renderer;
    private WebGLRenderTarget? _pingPongRenderTarget;
    private int _lodMax, _cubeSize;
    private List<int> _sizeLods = new();
    private List<Mesh> _lodMeshes = new();
    private Mesh? _backgroundBox;
    private ShaderMaterial? _cubemapMaterial, _equirectMaterial, _blurMaterial, _ggxMaterial;

    public PMREMGenerator(WebGLRenderer renderer)
    {
        _renderer = renderer;
    }

    /// <summary>A PMREM of <paramref name="scene"/> seen from <c>options.position</c> (default origin), blurred by
    /// <paramref name="sigma"/> radians first. <c>options</c>: <c>{ size = 256, position }</c>.</summary>
    public WebGLRenderTarget fromScene(Scene scene, double sigma = 0, double near = 0.1, double far = 100, object? options = null)
    {
        int size = OptionBag.Get(options, "size") is { } sz ? Convert.ToInt32(sz) : 256;
        var position = OptionBag.Get(options, "position") as Vector3 ?? _origin;
        Busy++;
        try
        {
            _oldTarget = _renderer.getRenderTarget();
            _oldActiveCubeFace = _renderer.getActiveCubeFace();
            _oldActiveMipmapLevel = _renderer.getActiveMipmapLevel();
            SetSize(size);
            var cubeUVRenderTarget = AllocateTargets();
            cubeUVRenderTarget.depthBuffer = true;
            SceneToCubeUV(scene, near, far, cubeUVRenderTarget, position);
            if (sigma > 0)
                Blur(cubeUVRenderTarget, 0, 0, sigma);
            ApplyPMREM(cubeUVRenderTarget);
            Cleanup(cubeUVRenderTarget);
            return cubeUVRenderTarget;
        }
        finally { Busy--; }
    }

    /// <summary>A PMREM of an equirectangular texture (LDR or HDR; ideally 1024×512, at least 64×32).</summary>
    public WebGLRenderTarget fromEquirectangular(Texture equirectangular, WebGLRenderTarget? renderTarget = null) => FromTexture(equirectangular, renderTarget);

    /// <summary>three converts a cube texture; the engine has no cube textures, so the texture is read as equirectangular.</summary>
    public WebGLRenderTarget fromCubemap(Texture cubemap, WebGLRenderTarget? renderTarget = null) => FromTexture(cubemap, renderTarget);

    public void compileCubemapShader()
    {
        _cubemapMaterial ??= GetEquirectMaterial();
    }
    public void compileEquirectangularShader()
    {
        _equirectMaterial ??= GetEquirectMaterial();
    }

    public void dispose()
    {
        DisposeTargets();
        _cubemapMaterial?.dispose();
        _equirectMaterial?.dispose();
        if (_backgroundBox != null)
        {
            _backgroundBox.geometry.dispose();
            _backgroundBox.material.dispose();
        }
    }

    // ── private ──

    private void SetSize(double cubeSize)
    {
        _lodMax = (int)Math.Floor(Math.Log2(cubeSize));
        _cubeSize = (int)Math.Pow(2, _lodMax);
    }

    private void DisposeTargets()
    {
        _blurMaterial?.dispose();
        _ggxMaterial?.dispose();
        _pingPongRenderTarget?.dispose();
        foreach (var m in _lodMeshes)
            m.geometry.dispose();
    }

    private void Cleanup(WebGLRenderTarget outputTarget)
    {
        _renderer.setRenderTarget(_oldTarget, _oldActiveCubeFace, _oldActiveMipmapLevel);
        outputTarget.scissorTest = false;
        SetViewport(outputTarget, 0, 0, outputTarget.width, outputTarget.height);
    }

    private WebGLRenderTarget FromTexture(Texture texture, WebGLRenderTarget? renderTarget)
    {
        SetSize(Math.Max(1, texture.width / 4.0));
        Busy++;
        try
        {
            _oldTarget = _renderer.getRenderTarget();
            _oldActiveCubeFace = _renderer.getActiveCubeFace();
            _oldActiveMipmapLevel = _renderer.getActiveMipmapLevel();
            var cubeUVRenderTarget = renderTarget ?? AllocateTargets();
            if (renderTarget != null)
                AllocateTargets(cubeUVOnly: true);
            TextureToCubeUV(texture, cubeUVRenderTarget);
            ApplyPMREM(cubeUVRenderTarget);
            Cleanup(cubeUVRenderTarget);
            return cubeUVRenderTarget;
        }
        finally { Busy--; }
    }

    private WebGLRenderTarget AllocateTargets(bool cubeUVOnly = false)
    {
        int width = 3 * Math.Max(_cubeSize, 16 * 7);
        int height = 4 * _cubeSize;
        WebGLRenderTarget? cubeUVRenderTarget = cubeUVOnly ? null : CreateRenderTarget(width, height);
        if (_pingPongRenderTarget == null || _pingPongRenderTarget.width != width || _pingPongRenderTarget.height != height)
        {
            if (_pingPongRenderTarget != null)
                DisposeTargets();
            _pingPongRenderTarget = CreateRenderTarget(width, height);
            (_lodMeshes, _sizeLods) = CreatePlanes(_lodMax);
            _blurMaterial = GetBlurShader(_lodMax, width, height);
            _ggxMaterial = GetGGXShader(_lodMax, width, height);
        }
        return cubeUVRenderTarget!;
    }

    private void SceneToCubeUV(Scene scene, double near, double far, WebGLRenderTarget cubeUVRenderTarget, Vector3 position)
    {
        var cubeCamera = new PerspectiveCamera(90, 1, near, far);
        int[] upSign = { 1, -1, 1, 1, 1, 1 };
        int[] forwardSign = { 1, 1, 1, -1, -1, -1 };
        var renderer = _renderer;
        bool originalAutoClear = renderer.autoClear;
        int toneMapping = renderer.toneMapping;
        renderer.getClearColor(_clearColor);
        renderer.toneMapping = THREE.NoToneMapping;
        renderer.autoClear = false;

        _backgroundBox ??= new Mesh(new BoxGeometry(), new MeshBasicMaterial { name = "PMREM.Background", side = THREE.BackSide, depthWrite = false, depthTest = false }) { frustumCulled = false };
        var backgroundBox = _backgroundBox;
        var backgroundMaterial = backgroundBox.material;
        bool useSolidColor = false;
        var background = scene.background;
        if (background != null)
        {
            if (background is Color bc)
            {
                backgroundMaterial.color.copy(bc);
                scene.background = null;
                useSolidColor = true;
            }
        }
        else
        {
            backgroundMaterial.color.copy(_clearColor);
            useSolidColor = true;
        }

        try
        {
            for (int i = 0; i < 6; i++)
            {
                int col = i % 3;
                if (col == 0)
                {
                    cubeCamera.up.set(0, upSign[i], 0);
                    cubeCamera.position.set(position.x, position.y, position.z);
                    cubeCamera.lookAt(position.x + forwardSign[i], position.y, position.z);
                }
                else if (col == 1)
                {
                    cubeCamera.up.set(0, 0, upSign[i]);
                    cubeCamera.position.set(position.x, position.y, position.z);
                    cubeCamera.lookAt(position.x, position.y + forwardSign[i], position.z);
                }
                else
                {
                    cubeCamera.up.set(0, upSign[i], 0);
                    cubeCamera.position.set(position.x, position.y, position.z);
                    cubeCamera.lookAt(position.x, position.y, position.z + forwardSign[i]);
                }
                int size = _cubeSize;
                SetViewport(cubeUVRenderTarget, col * size, i > 2 ? size : 0, size, size);
                renderer.setRenderTarget(cubeUVRenderTarget);
                if (useSolidColor)
                    renderer.render(backgroundBox, cubeCamera);
                renderer.render(scene, cubeCamera);
            }
        }
        finally
        {
            renderer.toneMapping = toneMapping;
            renderer.autoClear = originalAutoClear;
            scene.background = background;
        }
    }

    private void TextureToCubeUV(Texture texture, WebGLRenderTarget cubeUVRenderTarget)
    {
        var renderer = _renderer;
        _equirectMaterial ??= GetEquirectMaterial();
        var material = _equirectMaterial;
        var mesh = _lodMeshes[0];
        mesh.material = material;
        material.UniformsObject["envMap"].value = texture;
        int size = _cubeSize;
        SetViewport(cubeUVRenderTarget, 0, 0, 3 * size, 2 * size);
        renderer.setRenderTarget(cubeUVRenderTarget);
        renderer.render(mesh, _flatCamera);
    }

    private void ApplyPMREM(WebGLRenderTarget cubeUVRenderTarget)
    {
        var renderer = _renderer;
        bool autoClear = renderer.autoClear;
        renderer.autoClear = false;
        try
        {
            int n = _lodMeshes.Count;
            for (int i = 1; i < n; i++)
                ApplyGGXFilter(cubeUVRenderTarget, i - 1, i);
        }
        finally { renderer.autoClear = autoClear; }
    }

    private void ApplyGGXFilter(WebGLRenderTarget cubeUVRenderTarget, int lodIn, int lodOut)
    {
        var renderer = _renderer;
        var pingPongRenderTarget = _pingPongRenderTarget!;
        var ggxMaterial = _ggxMaterial!;
        var ggxMesh = _lodMeshes[lodOut];
        ggxMesh.material = ggxMaterial;
        var u = ggxMaterial.UniformsObject;

        double targetRoughness = (double)lodOut / (_lodMeshes.Count - 1);
        double sourceRoughness = (double)lodIn / (_lodMeshes.Count - 1);
        double incrementalRoughness = Math.Sqrt(targetRoughness * targetRoughness - sourceRoughness * sourceRoughness);
        double blurStrength = targetRoughness * 1.25;
        double adjustedRoughness = incrementalRoughness * blurStrength;

        int outputSize = _sizeLods[lodOut];
        int x = 3 * outputSize * (lodOut > _lodMax - LOD_MIN ? lodOut - _lodMax + LOD_MIN : 0);
        int y = 4 * (_cubeSize - outputSize);

        u["envMap"].value = cubeUVRenderTarget.texture;
        u["roughness"].value = adjustedRoughness;
        u["mipInt"].value = (double)(_lodMax - lodIn);
        SetViewport(pingPongRenderTarget, x, y, 3 * outputSize, 2 * outputSize);
        renderer.setRenderTarget(pingPongRenderTarget);
        renderer.render(ggxMesh, _flatCamera);

        u["envMap"].value = pingPongRenderTarget.texture;
        u["roughness"].value = 0.0;
        u["mipInt"].value = (double)(_lodMax - lodOut);
        SetViewport(cubeUVRenderTarget, x, y, 3 * outputSize, 2 * outputSize);
        renderer.setRenderTarget(cubeUVRenderTarget);
        renderer.render(ggxMesh, _flatCamera);
    }

    private void Blur(WebGLRenderTarget cubeUVRenderTarget, int lodIn, int lodOut, double sigma)
    {
        var pingPongRenderTarget = _pingPongRenderTarget!;
        double blurSigma = Math.Min(sigma, Math.PI) / Math.Sqrt(2);
        BlurPass(cubeUVRenderTarget, pingPongRenderTarget, lodIn, lodOut, blurSigma);
        BlurPass(pingPongRenderTarget, cubeUVRenderTarget, lodOut, lodOut, blurSigma);
    }

    private void BlurPass(WebGLRenderTarget targetIn, WebGLRenderTarget targetOut, int lodIn, int lodOut, double sigmaRadians)
    {
        var renderer = _renderer;
        var blurMaterial = _blurMaterial!;
        var blurMesh = _lodMeshes[lodOut];
        blurMesh.material = blurMaterial;
        var u = blurMaterial.UniformsObject;
        u["envMap"].value = targetIn.texture;
        u["sigma"].value = sigmaRadians;
        u["mipInt"].value = (double)(_lodMax - lodIn);
        int outputSize = _sizeLods[lodOut];
        int x = 3 * outputSize * (lodOut > _lodMax - LOD_MIN ? lodOut - _lodMax + LOD_MIN : 0);
        int y = 4 * (_cubeSize - outputSize);
        SetViewport(targetOut, x, y, 3 * outputSize, 2 * outputSize);
        renderer.setRenderTarget(targetOut);
        renderer.render(blurMesh, _flatCamera);
    }

    private static (List<Mesh>, List<int>) CreatePlanes(int lodMax)
    {
        var sizeLods = new List<int>();
        var lodMeshes = new List<Mesh>();
        int lod = lodMax;
        int totalLods = lodMax - LOD_MIN + 1 + EXTRA_LODS;
        for (int i = 0; i < totalLods; i++)
        {
            int sizeLod = (int)Math.Pow(2, lod);
            sizeLods.Add(sizeLod);
            // UVs overshoot the face by one texel to bake the CubeUV border into the directions.
            double texelSize = 1.0 / (sizeLod - 2);
            double min = -texelSize, max = 1 + texelSize;
            double[] uv1 = { min, min, max, min, max, max, min, min, max, max, min, max };
            const int cubeFaces = 6, vertices = 6, positionSize = 3;
            var position = new float[positionSize * vertices * cubeFaces];
            var outputDirection = new float[positionSize * vertices * cubeFaces];
            for (int face = 0; face < cubeFaces; face++)
            {
                double x = (face % 3) * 2.0 / 3 - 1;
                double y = face > 2 ? 0 : -1;
                double[] coordinates = { x, y, 0, x + 2.0 / 3, y, 0, x + 2.0 / 3, y + 1, 0, x, y, 0, x + 2.0 / 3, y + 1, 0, x, y + 1, 0 };
                for (int k = 0; k < coordinates.Length; k++)
                    position[positionSize * vertices * face + k] = (float)coordinates[k];
                for (int vertex = 0; vertex < vertices; vertex++)
                {
                    double u = uv1[vertex * 2] * 2 - 1;
                    double v = uv1[vertex * 2 + 1] * 2 - 1;
                    // RH coordinate system; PMREM face-indexing convention
                    switch (face)
                    {
                        case 0:
                            _direction.set(1, v, u);
                            break;     // pos x
                        case 1:
                            _direction.set(-u, 1, -v);
                            break;   // pos y
                        case 2:
                            _direction.set(-u, v, 1);
                            break;    // pos z
                        case 3:
                            _direction.set(-1, v, -u);
                            break;   // neg x
                        case 4:
                            _direction.set(-u, -1, v);
                            break;   // neg y
                        default:
                            _direction.set(u, v, -1);
                            break;   // neg z
                    }
                    int o = (face * vertices + vertex) * positionSize;
                    outputDirection[o] = (float)_direction.x;
                    outputDirection[o + 1] = (float)_direction.y;
                    outputDirection[o + 2] = (float)_direction.z;
                }
            }
            var planes = new BufferGeometry();
            planes.setAttribute("position", new BufferAttribute(new Float32Array(position), positionSize));
            planes.setAttribute("outputDirection", new BufferAttribute(new Float32Array(outputDirection), positionSize));
            lodMeshes.Add(new Mesh(planes, (Material?)null) { frustumCulled = false, name = "PMREM.lod" + i });
            if (lod > LOD_MIN)
                lod--;
        }
        return (lodMeshes, sizeLods);
    }

    private static WebGLRenderTarget CreateRenderTarget(int width, int height)
    {
        var rt = new WebGLRenderTarget(width, height, new
        {
            magFilter = THREE.LinearFilter,
            minFilter = THREE.LinearFilter,
            generateMipmaps = false,
            type = THREE.HalfFloatType,
            format = THREE.RGBAFormat,
            colorSpace = THREE.LinearSRGBColorSpace,
            depthBuffer = false,
        });
        rt.texture.mapping = THREE.CubeUVReflectionMapping;
        rt.texture.name = "PMREM.cubeUv";
        rt.scissorTest = true;
        return rt;
    }

    private static void SetViewport(WebGLRenderTarget target, double x, double y, double width, double height)
    {
        target.viewport.set(x, y, width, height);
        target.scissor.set(x, y, width, height);
    }

    private static string Num(double v) => JsMath.NumberToString(v);

    private static ShaderMaterial GetGGXShader(int lodMax, int width, int height) => new()
    {
        name = "PMREMGGXConvolution",
        defines = new Dictionary<string, object?> { ["GGX_SAMPLES"] = GGX_SAMPLES, ["CUBEUV_TEXEL_WIDTH"] = Num(1.0 / width), ["CUBEUV_TEXEL_HEIGHT"] = Num(1.0 / height), ["CUBEUV_MAX_MIP"] = lodMax + ".0" },
        uniforms = new
        {
            envMap = new
            {
                value = (Texture?)null
            },
            roughness = new
            {
                value = 0.0
            },
            mipInt = new
            {
                value = 0.0
            }
        },
        vertexShader = CommonVertexShader,
        fragmentShader = @"
			precision highp float;
			precision highp int;
			varying vec3 vOutputDirection;
			uniform sampler2D envMap;
			uniform float roughness;
			uniform float mipInt;
			#define ENVMAP_TYPE_CUBE_UV
			#include <cube_uv_reflection_fragment>
			#define PI 3.14159265359
			float radicalInverse_VdC(uint bits) {
				bits = (bits << 16u) | (bits >> 16u);
				bits = ((bits & 0x55555555u) << 1u) | ((bits & 0xAAAAAAAAu) >> 1u);
				bits = ((bits & 0x33333333u) << 2u) | ((bits & 0xCCCCCCCCu) >> 2u);
				bits = ((bits & 0x0F0F0F0Fu) << 4u) | ((bits & 0xF0F0F0F0u) >> 4u);
				bits = ((bits & 0x00FF00FFu) << 8u) | ((bits & 0xFF00FF00u) >> 8u);
				return float(bits) * 2.3283064365386963e-10;
			}
			vec2 hammersley(uint i, uint N) {
				return vec2(float(i) / float(N), radicalInverse_VdC(i));
			}
			vec3 importanceSampleGGX_VNDF(vec2 Xi, vec3 V, float roughness) {
				float alpha = roughness * roughness;
				vec3 T1 = vec3(1.0, 0.0, 0.0);
				vec3 T2 = cross(V, T1);
				float r = sqrt(Xi.x);
				float phi = 2.0 * PI * Xi.y;
				float t1 = r * cos(phi);
				float t2 = r * sin(phi);
				float s = 0.5 * (1.0 + V.z);
				t2 = (1.0 - s) * sqrt(1.0 - t1 * t1) + s * t2;
				vec3 Nh = t1 * T1 + t2 * T2 + sqrt(max(0.0, 1.0 - t1 * t1 - t2 * t2)) * V;
				return normalize(vec3(alpha * Nh.x, alpha * Nh.y, max(0.0, Nh.z)));
			}
			void main() {
				vec3 N = normalize(vOutputDirection);
				vec3 V = N;
				vec3 prefilteredColor = vec3(0.0);
				float totalWeight = 0.0;
				if (roughness < 0.001) {
					gl_FragColor = vec4(bilinearCubeUV(envMap, N, mipInt), 1.0);
					return;
				}
				vec3 up = abs(N.z) < 0.999 ? vec3(0.0, 0.0, 1.0) : vec3(1.0, 0.0, 0.0);
				vec3 tangent = normalize(cross(up, N));
				vec3 bitangent = cross(N, tangent);
				for(uint i = 0u; i < uint(GGX_SAMPLES); i++) {
					vec2 Xi = hammersley(i, uint(GGX_SAMPLES));
					vec3 H_tangent = importanceSampleGGX_VNDF(Xi, vec3(0.0, 0.0, 1.0), roughness);
					vec3 H = normalize(tangent * H_tangent.x + bitangent * H_tangent.y + N * H_tangent.z);
					vec3 L = normalize(2.0 * dot(V, H) * H - V);
					float NdotL = max(dot(N, L), 0.0);
					if(NdotL > 0.0) {
						vec3 sampleColor = bilinearCubeUV(envMap, L, mipInt);
						prefilteredColor += sampleColor * NdotL;
						totalWeight += NdotL;
					}
				}
				if (totalWeight > 0.0) {
					prefilteredColor = prefilteredColor / totalWeight;
				}
				gl_FragColor = vec4(prefilteredColor, 1.0);
			}
		",
        blending = THREE.NoBlending,
        depthTest = false,
        depthWrite = false,
    };

    private static ShaderMaterial GetBlurShader(int lodMax, int width, int height) => new()
    {
        name = "SphericalGaussianBlur",
        defines = new Dictionary<string, object?> { ["SAMPLES"] = BLUR_SAMPLES, ["CUBEUV_TEXEL_WIDTH"] = Num(1.0 / width), ["CUBEUV_TEXEL_HEIGHT"] = Num(1.0 / height), ["CUBEUV_MAX_MIP"] = lodMax + ".0" },
        uniforms = new
        {
            envMap = new
            {
                value = (Texture?)null
            },
            sigma = new
            {
                value = 0.0
            },
            mipInt = new
            {
                value = 0.0
            }
        },
        vertexShader = CommonVertexShader,
        fragmentShader = @"
			precision highp float;
			precision highp int;
			varying vec3 vOutputDirection;
			uniform sampler2D envMap;
			uniform float sigma;
			uniform float mipInt;
			#define ENVMAP_TYPE_CUBE_UV
			#include <cube_uv_reflection_fragment>
			#define PI 3.14159265359
			#define GOLDEN_ANGLE 2.39996322973
			void main() {
				if ( sigma == 0.0 ) {
					gl_FragColor = vec4( bilinearCubeUV( envMap, vOutputDirection, mipInt ), 1.0 );
					return;
				}
				vec3 outputDirection = normalize( vOutputDirection );
				vec3 up = abs( outputDirection.z ) < 0.999 ? vec3( 0.0, 0.0, 1.0 ) : vec3( 1.0, 0.0, 0.0 );
				vec3 tangent = normalize( cross( up, outputDirection ) );
				vec3 bitangent = cross( outputDirection, tangent );
				float thetaMax = min( 3.0 * sigma, PI );
				float truncation = 1.0 - exp( - 0.5 * thetaMax * thetaMax / ( sigma * sigma ) );
				vec3 accumColor = vec3( 0.0 );
				float accumWeight = 0.0;
				for ( int i = 0; i < SAMPLES; i ++ ) {
					float stratum = ( float( i ) + 0.5 ) / float( SAMPLES );
					float theta = sigma * sqrt( - 2.0 * log( 1.0 - stratum * truncation ) );
					float phi = float( i ) * GOLDEN_ANGLE;
					vec3 offset = cos( phi ) * tangent + sin( phi ) * bitangent;
					vec3 sampleDirection = cos( theta ) * outputDirection + sin( theta ) * offset;
					float weight = sin( theta ) / theta;
					accumColor += weight * bilinearCubeUV( envMap, sampleDirection, mipInt );
					accumWeight += weight;
				}
				gl_FragColor = vec4( accumColor / accumWeight, 1.0 );
			}
		",
        blending = THREE.NoBlending,
        depthTest = false,
        depthWrite = false,
    };

    private static ShaderMaterial GetEquirectMaterial() => new()
    {
        name = "EquirectangularToCubeUV",
        uniforms = new
        {
            envMap = new
            {
                value = (Texture?)null
            }
        },
        vertexShader = CommonVertexShader,
        fragmentShader = @"
			precision mediump float;
			precision mediump int;
			varying vec3 vOutputDirection;
			uniform sampler2D envMap;
			#include <common>
			void main() {
				vec3 outputDirection = normalize( vOutputDirection );
				vec2 uv = equirectUv( outputDirection );
				gl_FragColor = vec4( texture2D ( envMap, uv ).rgb, 1.0 );
			}
		",
        blending = THREE.NoBlending,
        depthTest = false,
        depthWrite = false,
    };

    private const string CommonVertexShader = @"
		precision mediump float;
		precision mediump int;
		attribute vec3 outputDirection;
		varying vec3 vOutputDirection;
		void main() {
			vOutputDirection = outputDirection;
			gl_Position = vec4( position, 1.0 );
		}
	";
}
