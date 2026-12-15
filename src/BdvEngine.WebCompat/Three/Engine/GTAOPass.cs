namespace BdvEngine.Three;

// three r186's GTAOPass (examples/jsm/postprocessing/GTAOPass.js) with its shaders (shaders/GTAOShader.js,
// shaders/PoissonDenoiseShader.js, shaders/CopyShader.js), ported verbatim and run by hand like the other passes here:
// a normal + depth G-buffer of the scene (MeshNormalMaterial override, points and lines hidden), the GTAO term in a
// HalfFloat target, a Poisson denoise, then the AO multiplied over the read buffer (CustomBlending DstColor × Zero).

/// <summary>three's <c>CopyShader</c> (shaders/CopyShader.js): <c>opacity * texture2D( tDiffuse, vUv )</c>.</summary>
public static class CopyShader
{
    public const string name = "CopyShader";
    public static readonly Uniforms uniforms = Uniforms.From(new { tDiffuse = new { value = (Texture?)null }, opacity = new { value = 1.0 } });
    public const string vertexShader = UnrealBloomPass.CopyVertex;
    public const string fragmentShader = UnrealBloomPass.CopyFragment;
}

/// <summary>three r186's <c>GTAOShader</c> (+ <see cref="generateMagicSquareNoise"/>).</summary>
public static class GTAOShader
{
    public const string name = "GTAOShader";
    public static readonly Dictionary<string, object?> defines = new()
    {
        ["PERSPECTIVE_CAMERA"] = 1,
        ["SAMPLES"] = 16,
        ["NORMAL_VECTOR_TYPE"] = 1,
        ["DEPTH_SWIZZLING"] = "x",
        ["SCREEN_SPACE_RADIUS"] = 0,
        ["SCREEN_SPACE_RADIUS_SCALE"] = 100.0,
        ["SCENE_CLIP_BOX"] = 0,
    };
    public static readonly Uniforms uniforms = Uniforms.From(new
    {
        tNormal = new
        {
            value = (Texture?)null
        },
        tDepth = new
        {
            value = (Texture?)null
        },
        tNoise = new
        {
            value = (Texture?)null
        },
        resolution = new
        {
            value = new Vector2()
        },
        cameraNear = new
        {
            value = (object?)null
        },
        cameraFar = new
        {
            value = (object?)null
        },
        cameraProjectionMatrix = new
        {
            value = new Matrix4()
        },
        cameraProjectionMatrixInverse = new
        {
            value = new Matrix4()
        },
        cameraWorldMatrix = new
        {
            value = new Matrix4()
        },
        radius = new
        {
            value = 0.25
        },
        distanceExponent = new
        {
            value = 1.0
        },
        thickness = new
        {
            value = 1.0
        },
        distanceFallOff = new
        {
            value = 1.0
        },
        scale = new
        {
            value = 1.0
        },
        sceneBoxMin = new
        {
            value = new Vector3(-1, -1, -1)
        },
        sceneBoxMax = new
        {
            value = new Vector3(1, 1, 1)
        },
    });

    public const string vertexShader = @"

		varying vec2 vUv;

		void main() {
			vUv = uv;
			gl_Position = projectionMatrix * modelViewMatrix * vec4( position, 1.0 );
		}";

    public const string fragmentShader = @"
		varying vec2 vUv;
		uniform highp sampler2D tNormal;
		uniform highp sampler2D tDepth;
		uniform sampler2D tNoise;
		uniform vec2 resolution;
		uniform float cameraNear;
		uniform float cameraFar;
		uniform mat4 cameraProjectionMatrix;
		uniform mat4 cameraProjectionMatrixInverse;
		uniform mat4 cameraWorldMatrix;
		uniform float radius;
		uniform float distanceExponent;
		uniform float thickness;
		uniform float distanceFallOff;
		uniform float scale;
		#if SCENE_CLIP_BOX == 1
			uniform vec3 sceneBoxMin;
			uniform vec3 sceneBoxMax;
		#endif

		#include <common>
		#include <packing>

		#ifndef FRAGMENT_OUTPUT
		#define FRAGMENT_OUTPUT vec4(vec3(ao), 1.)
		#endif

		vec3 getViewPosition( const in vec2 screenPosition, const in float depth ) {
			#ifdef USE_REVERSED_DEPTH_BUFFER
				vec4 clipSpacePosition = vec4( vec2( screenPosition ) * 2.0 - 1.0, depth, 1.0 );
			#else
				vec4 clipSpacePosition = vec4( vec3( screenPosition, depth ) * 2.0 - 1.0, 1.0 );
			#endif
			vec4 viewSpacePosition = cameraProjectionMatrixInverse * clipSpacePosition;
			return viewSpacePosition.xyz / viewSpacePosition.w;
		}

		float getDepth(const vec2 uv) {
			return textureLod(tDepth, uv.xy, 0.0).DEPTH_SWIZZLING;
		}

		float fetchDepth(const ivec2 uv) {
			return texelFetch(tDepth, uv.xy, 0).DEPTH_SWIZZLING;
		}

		float getViewZ(const in float depth) {
			#if PERSPECTIVE_CAMERA == 1
				return perspectiveDepthToViewZ(depth, cameraNear, cameraFar);
			#else
				return orthographicDepthToViewZ(depth, cameraNear, cameraFar);
			#endif
		}

		vec3 computeNormalFromDepth(const vec2 uv) {
			vec2 size = vec2(textureSize(tDepth, 0));
			ivec2 p = ivec2(uv * size);
			float c0 = fetchDepth(p);
			float l2 = fetchDepth(p - ivec2(2, 0));
			float l1 = fetchDepth(p - ivec2(1, 0));
			float r1 = fetchDepth(p + ivec2(1, 0));
			float r2 = fetchDepth(p + ivec2(2, 0));
			float b2 = fetchDepth(p - ivec2(0, 2));
			float b1 = fetchDepth(p - ivec2(0, 1));
			float t1 = fetchDepth(p + ivec2(0, 1));
			float t2 = fetchDepth(p + ivec2(0, 2));
			float dl = abs((2.0 * l1 - l2) - c0);
			float dr = abs((2.0 * r1 - r2) - c0);
			float db = abs((2.0 * b1 - b2) - c0);
			float dt = abs((2.0 * t1 - t2) - c0);
			vec3 ce = getViewPosition(uv, c0).xyz;
			vec3 dpdx = (dl < dr) ? ce - getViewPosition((uv - vec2(1.0 / size.x, 0.0)), l1).xyz : -ce + getViewPosition((uv + vec2(1.0 / size.x, 0.0)), r1).xyz;
			vec3 dpdy = (db < dt) ? ce - getViewPosition((uv - vec2(0.0, 1.0 / size.y)), b1).xyz : -ce + getViewPosition((uv + vec2(0.0, 1.0 / size.y)), t1).xyz;
			return normalize(cross(dpdx, dpdy));
		}

		vec3 getViewNormal(const vec2 uv) {
			#if NORMAL_VECTOR_TYPE == 2
				return normalize(textureLod(tNormal, uv, 0.).rgb);
			#elif NORMAL_VECTOR_TYPE == 1
				return unpackRGBToNormal(textureLod(tNormal, uv, 0.).rgb);
			#else
				return computeNormalFromDepth(uv);
			#endif
		}

		vec3 getSceneUvAndDepth(vec3 sampleViewPos) {
			vec4 sampleClipPos = cameraProjectionMatrix * vec4(sampleViewPos, 1.);
			vec2 sampleUv = sampleClipPos.xy / sampleClipPos.w * 0.5 + 0.5;
			float sampleSceneDepth = getDepth(sampleUv);
			return vec3(sampleUv, sampleSceneDepth);
		}

		void main() {
			float depth = getDepth(vUv.xy);

			#ifdef USE_REVERSED_DEPTH_BUFFER
				if (depth <= 0.0) {
					discard;
					return;
				}
			#else
				if (depth >= 1.0) {
					discard;
					return;
				}
			#endif

			vec3 viewPos = getViewPosition(vUv, depth);
			vec3 viewNormal = getViewNormal(vUv);

			float radiusToUse = radius;
			float distanceFalloffToUse = thickness;
			#if SCREEN_SPACE_RADIUS == 1
				float radiusScale = getViewPosition(vec2(0.5 + float(SCREEN_SPACE_RADIUS_SCALE) / resolution.x, 0.0), depth).x;
				radiusToUse *= radiusScale;
				distanceFalloffToUse *= radiusScale;
			#endif

			#if SCENE_CLIP_BOX == 1
				vec3 worldPos = (cameraWorldMatrix * vec4(viewPos, 1.0)).xyz;
				float boxDistance = length(max(vec3(0.0), max(sceneBoxMin - worldPos, worldPos - sceneBoxMax)));
				if (boxDistance > radiusToUse) {
					discard;
					return;
				}
			#endif

			vec2 noiseResolution = vec2(textureSize(tNoise, 0));
			vec2 noiseUv = vUv * resolution / noiseResolution;
			vec4 noiseTexel = textureLod(tNoise, noiseUv, 0.0);
			vec3 randomVec = noiseTexel.xyz * 2.0 - 1.0;
			vec3 tangent = normalize(vec3(randomVec.xy, 0.));
			vec3 bitangent = vec3(-tangent.y, tangent.x, 0.);
			mat3 kernelMatrix = mat3(tangent, bitangent, vec3(0., 0., 1.));

			const int DIRECTIONS = SAMPLES < 30 ? 3 : 5;
			const int STEPS = (SAMPLES + DIRECTIONS - 1) / DIRECTIONS;
			float ao = 0.0;
			for (int i = 0; i < DIRECTIONS; ++i) {

				float angle = float(i) / float(DIRECTIONS) * PI;
				vec4 sampleDir = vec4(cos(angle), sin(angle), 0., 0.5 + 0.5 * noiseTexel.w);
				sampleDir.xyz = normalize(kernelMatrix * sampleDir.xyz);

				vec3 viewDir = normalize(-viewPos.xyz);
				vec3 sliceBitangent = normalize(cross(sampleDir.xyz, viewDir));
				vec3 sliceTangent = cross(sliceBitangent, viewDir);
				vec3 normalInSlice = normalize(viewNormal - sliceBitangent * dot(viewNormal, sliceBitangent));

				vec3 tangentToNormalInSlice = cross(normalInSlice, sliceBitangent);
				vec2 cosHorizons = vec2(dot(viewDir, tangentToNormalInSlice), dot(viewDir, -tangentToNormalInSlice));

				for (int j = 0; j < STEPS; ++j) {
					vec3 sampleViewOffset = sampleDir.xyz * radiusToUse * sampleDir.w * pow(float(j + 1) / float(STEPS), distanceExponent);

					vec3 sampleSceneUvDepth = getSceneUvAndDepth(viewPos + sampleViewOffset);
					vec3 sampleSceneViewPos = getViewPosition(sampleSceneUvDepth.xy, sampleSceneUvDepth.z);
					vec3 viewDelta = sampleSceneViewPos - viewPos;
					if (abs(viewDelta.z) < thickness) {
						float sampleCosHorizon = dot(viewDir, normalize(viewDelta));
						cosHorizons.x += max(0., (sampleCosHorizon - cosHorizons.x) * mix(1., 2. / float(j + 2), distanceFallOff));
					}

					sampleSceneUvDepth = getSceneUvAndDepth(viewPos - sampleViewOffset);
					sampleSceneViewPos = getViewPosition(sampleSceneUvDepth.xy, sampleSceneUvDepth.z);
					viewDelta = sampleSceneViewPos - viewPos;
					if (abs(viewDelta.z) < thickness) {
						float sampleCosHorizon = dot(viewDir, normalize(viewDelta));
						cosHorizons.y += max(0., (sampleCosHorizon - cosHorizons.y) * mix(1., 2. / float(j + 2), distanceFallOff));
					}
				}

				vec2 sinHorizons = sqrt(1. - cosHorizons * cosHorizons);
				float nx = dot(normalInSlice, sliceTangent);
				float ny = dot(normalInSlice, viewDir);
				float nxb = 1. / 2. * (acos(cosHorizons.y) - acos(cosHorizons.x) + sinHorizons.x * cosHorizons.x - sinHorizons.y * cosHorizons.y);
				float nyb = 1. / 2. * (2. - cosHorizons.x * cosHorizons.x - cosHorizons.y * cosHorizons.y);
				float occlusion = nx * nxb + ny * nyb;
				ao += occlusion;
			}

			ao = clamp(ao / float(DIRECTIONS), 0., 1.);
		#if SCENE_CLIP_BOX == 1
			ao = mix(ao, 1., smoothstep(0., radiusToUse, boxDistance));
		#endif
			ao = pow(ao, scale);

			gl_FragColor = FRAGMENT_OUTPUT;
		}";

    /// <summary>three's <c>generateMagicSquareNoise(size = 5)</c>: a size² RGBA DataTexture of magic-square rotation vectors
    /// (RepeatWrapping).</summary>
    public static DataTexture generateMagicSquareNoise(double size = 5)
    {
        int noiseSize = (int)JsMath.floor(size) % 2 == 0 ? (int)JsMath.floor(size) + 1 : (int)JsMath.floor(size);
        var magicSquare = generateMagicSquare(noiseSize);
        int noiseSquareSize = magicSquare.Length;
        var data = new Uint8Array(noiseSquareSize * 4);
        for (int inx = 0; inx < noiseSquareSize; ++inx)
        {
            int iAng = magicSquare[inx];
            double angle = (2 * JsMath.PI * iAng) / noiseSquareSize;
            var randomVec = new Vector3(JsMath.cos(angle), JsMath.sin(angle), 0).normalize();
            data[(double)(inx * 4)] = (randomVec.x * 0.5 + 0.5) * 255;
            data[(double)(inx * 4 + 1)] = (randomVec.y * 0.5 + 0.5) * 255;
            data[(double)(inx * 4 + 2)] = 127;
            data[(double)(inx * 4 + 3)] = 255;
        }
        var noiseTexture = new DataTexture(data, noiseSize, noiseSize);
        noiseTexture.wrapS = THREE.RepeatWrapping;
        noiseTexture.wrapT = THREE.RepeatWrapping;
        noiseTexture.needsUpdate = true;
        return noiseTexture;
    }

    private static int[] generateMagicSquare(int size)
    {
        int noiseSize = size % 2 == 0 ? size + 1 : size;
        int noiseSquareSize = noiseSize * noiseSize;
        var magicSquare = new int[noiseSquareSize];
        int i = noiseSize / 2;
        int j = noiseSize - 1;
        for (int num = 1; num <= noiseSquareSize;)
        {
            if (i == -1 && j == noiseSize)
            {
                j = noiseSize - 2;
                i = 0;
            }
            else
            {
                if (j == noiseSize)
                    j = 0;
                if (i < 0)
                    i = noiseSize - 1;
            }
            if (magicSquare[i * noiseSize + j] != 0)
            {
                j -= 2;
                i++;
                continue;
            }
            else
                magicSquare[i * noiseSize + j] = num++;
            j++;
            i--;
        }
        return magicSquare;
    }
}

/// <summary>three r186's <c>GTAODepthShader</c>.</summary>
public static class GTAODepthShader
{
    public const string name = "GTAODepthShader";
    public static readonly Dictionary<string, object?> defines = new() { ["PERSPECTIVE_CAMERA"] = 1 };
    public static readonly Uniforms uniforms = Uniforms.From(new
    {
        tDepth = new
        {
            value = (Texture?)null
        },
        cameraNear = new
        {
            value = (object?)null
        },
        cameraFar = new
        {
            value = (object?)null
        },
    });
    public const string vertexShader = @"
		varying vec2 vUv;

		void main() {
			vUv = uv;
			gl_Position = projectionMatrix * modelViewMatrix * vec4( position, 1.0 );
		}";
    public const string fragmentShader = @"
		uniform sampler2D tDepth;
		uniform float cameraNear;
		uniform float cameraFar;
		varying vec2 vUv;

		#include <packing>

		float getLinearDepth( const in vec2 screenPosition ) {
			#if PERSPECTIVE_CAMERA == 1
				float fragCoordZ = texture2D( tDepth, screenPosition ).x;
				float viewZ = perspectiveDepthToViewZ( fragCoordZ, cameraNear, cameraFar );
				return viewZToOrthographicDepth( viewZ, cameraNear, cameraFar );
			#else
				return texture2D( tDepth, screenPosition ).x;
			#endif
		}

		void main() {
			float depth = getLinearDepth( vUv );
			gl_FragColor = vec4( vec3( 1.0 - depth ), 1.0 );

		}";
}

/// <summary>three r186's <c>GTAOBlendShader</c>.</summary>
public static class GTAOBlendShader
{
    public const string name = "GTAOBlendShader";
    public static readonly Uniforms uniforms = Uniforms.From(new { tDiffuse = new { value = (Texture?)null }, intensity = new { value = 1.0 } });
    public const string vertexShader = @"
		varying vec2 vUv;

		void main() {
			vUv = uv;
			gl_Position = projectionMatrix * modelViewMatrix * vec4( position, 1.0 );
		}";
    public const string fragmentShader = @"
		uniform float intensity;
		uniform sampler2D tDiffuse;
		varying vec2 vUv;

		void main() {
			vec4 texel = texture2D( tDiffuse, vUv );
			gl_FragColor = vec4(mix(vec3(1.), texel.rgb, intensity), texel.a);
		}";
}

/// <summary>three r186's <c>PoissonDenoiseShader</c> (+ <see cref="generatePdSamplePointInitializer"/>).</summary>
public static class PoissonDenoiseShader
{
    public const string name = "PoissonDenoiseShader";
    public static readonly Dictionary<string, object?> defines = new()
    {
        ["SAMPLES"] = 16,
        ["SAMPLE_VECTORS"] = generatePdSamplePointInitializer(16, 2, 1),
        ["NORMAL_VECTOR_TYPE"] = 1,
        ["DEPTH_VALUE_SOURCE"] = 0,
    };
    public static readonly Uniforms uniforms = Uniforms.From(new
    {
        tDiffuse = new
        {
            value = (Texture?)null
        },
        tNormal = new
        {
            value = (Texture?)null
        },
        tDepth = new
        {
            value = (Texture?)null
        },
        tNoise = new
        {
            value = (Texture?)null
        },
        resolution = new
        {
            value = new Vector2()
        },
        cameraProjectionMatrixInverse = new
        {
            value = new Matrix4()
        },
        lumaPhi = new
        {
            value = 5.0
        },
        depthPhi = new
        {
            value = 5.0
        },
        normalPhi = new
        {
            value = 5.0
        },
        radius = new
        {
            value = 4.0
        },
        index = new
        {
            value = 0.0
        },
    });
    public const string vertexShader = @"

		varying vec2 vUv;

		void main() {
			vUv = uv;
			gl_Position = projectionMatrix * modelViewMatrix * vec4( position, 1.0 );
		}";
    public const string fragmentShader = @"

		varying vec2 vUv;

		uniform sampler2D tDiffuse;
		uniform sampler2D tNormal;
		uniform sampler2D tDepth;
		uniform sampler2D tNoise;
		uniform vec2 resolution;
		uniform mat4 cameraProjectionMatrixInverse;
		uniform float lumaPhi;
		uniform float depthPhi;
		uniform float normalPhi;
		uniform float radius;
		uniform int index;

		#include <common>
		#include <packing>

		#ifndef SAMPLE_LUMINANCE
		#define SAMPLE_LUMINANCE dot(vec3(0.2125, 0.7154, 0.0721), a)
		#endif

		#ifndef FRAGMENT_OUTPUT
		#define FRAGMENT_OUTPUT vec4(denoised, 1.)
		#endif

		float getLuminance(const in vec3 a) {
			return SAMPLE_LUMINANCE;
		}

		const vec3 poissonDisk[SAMPLES] = SAMPLE_VECTORS;

		vec3 getViewPosition( const in vec2 screenPosition, const in float depth ) {
			#ifdef USE_REVERSED_DEPTH_BUFFER
				vec4 clipSpacePosition = vec4( vec2( screenPosition ) * 2.0 - 1.0, depth, 1.0 );
			#else
				vec4 clipSpacePosition = vec4( vec3( screenPosition, depth ) * 2.0 - 1.0, 1.0 );
			#endif
			vec4 viewSpacePosition = cameraProjectionMatrixInverse * clipSpacePosition;
			return viewSpacePosition.xyz / viewSpacePosition.w;
		}

		float getDepth(const vec2 uv) {
		#if DEPTH_VALUE_SOURCE == 1
			return textureLod(tDepth, uv.xy, 0.0).a;
		#else
			return textureLod(tDepth, uv.xy, 0.0).r;
		#endif
		}

		float fetchDepth(const ivec2 uv) {
			#if DEPTH_VALUE_SOURCE == 1
				return texelFetch(tDepth, uv.xy, 0).a;
			#else
				return texelFetch(tDepth, uv.xy, 0).r;
			#endif
		}

		vec3 computeNormalFromDepth(const vec2 uv) {
			vec2 size = vec2(textureSize(tDepth, 0));
			ivec2 p = ivec2(uv * size);
			float c0 = fetchDepth(p);
			float l2 = fetchDepth(p - ivec2(2, 0));
			float l1 = fetchDepth(p - ivec2(1, 0));
			float r1 = fetchDepth(p + ivec2(1, 0));
			float r2 = fetchDepth(p + ivec2(2, 0));
			float b2 = fetchDepth(p - ivec2(0, 2));
			float b1 = fetchDepth(p - ivec2(0, 1));
			float t1 = fetchDepth(p + ivec2(0, 1));
			float t2 = fetchDepth(p + ivec2(0, 2));
			float dl = abs((2.0 * l1 - l2) - c0);
			float dr = abs((2.0 * r1 - r2) - c0);
			float db = abs((2.0 * b1 - b2) - c0);
			float dt = abs((2.0 * t1 - t2) - c0);
			vec3 ce = getViewPosition(uv, c0).xyz;
			vec3 dpdx = (dl < dr) ?  ce - getViewPosition((uv - vec2(1.0 / size.x, 0.0)), l1).xyz
									: -ce + getViewPosition((uv + vec2(1.0 / size.x, 0.0)), r1).xyz;
			vec3 dpdy = (db < dt) ?  ce - getViewPosition((uv - vec2(0.0, 1.0 / size.y)), b1).xyz
									: -ce + getViewPosition((uv + vec2(0.0, 1.0 / size.y)), t1).xyz;
			return normalize(cross(dpdx, dpdy));
		}

		vec3 getViewNormal(const vec2 uv) {
		#if NORMAL_VECTOR_TYPE == 2
			return normalize(textureLod(tNormal, uv, 0.).rgb);
		#elif NORMAL_VECTOR_TYPE == 1
			return unpackRGBToNormal(textureLod(tNormal, uv, 0.).rgb);
		#else
			return computeNormalFromDepth(uv);
		#endif
		}

		void denoiseSample(in vec3 center, in vec3 viewNormal, in vec3 viewPos, in vec2 sampleUv, inout vec3 denoised, inout float totalWeight) {
			vec4 sampleTexel = textureLod(tDiffuse, sampleUv, 0.0);
			float sampleDepth = getDepth(sampleUv);
			vec3 sampleNormal = getViewNormal(sampleUv);
			vec3 neighborColor = sampleTexel.rgb;
			vec3 viewPosSample = getViewPosition(sampleUv, sampleDepth);

			float normalDiff = dot(viewNormal, sampleNormal);
			float normalSimilarity = pow(max(normalDiff, 0.), normalPhi);
			float lumaDiff = abs(getLuminance(neighborColor) - getLuminance(center));
			float lumaSimilarity = max(1.0 - lumaDiff / lumaPhi, 0.0);
			float depthDiff = abs(dot(viewPos - viewPosSample, viewNormal));
			float depthSimilarity = max(1. - depthDiff / depthPhi, 0.);
			float w = lumaSimilarity * depthSimilarity * normalSimilarity;

			denoised += w * neighborColor;
			totalWeight += w;
		}

		void main() {
			float depth = getDepth(vUv.xy);
			vec3 viewNormal = getViewNormal(vUv);
			if (depth == 1. || dot(viewNormal, viewNormal) == 0.) {
				discard;
				return;
			}
			vec4 texel = textureLod(tDiffuse, vUv, 0.0);
			vec3 center = texel.rgb;
			vec3 viewPos = getViewPosition(vUv, depth);

			vec2 noiseResolution = vec2(textureSize(tNoise, 0));
			vec2 noiseUv = vUv * resolution / noiseResolution;
			vec4 noiseTexel = textureLod(tNoise, noiseUv, 0.0);
      		vec2 noiseVec = vec2(sin(noiseTexel[index % 4] * 2. * PI), cos(noiseTexel[index % 4] * 2. * PI));
    		mat2 rotationMatrix = mat2(noiseVec.x, -noiseVec.y, noiseVec.x, noiseVec.y);

			float totalWeight = 1.0;
			vec3 denoised = texel.rgb;
			for (int i = 0; i < SAMPLES; i++) {
				vec3 sampleDir = poissonDisk[i];
				vec2 offset = rotationMatrix * (sampleDir.xy * (1. + sampleDir.z * (radius - 1.)) / resolution);
				vec2 sampleUv = vUv + offset;
				denoiseSample(center, viewNormal, viewPos, sampleUv, denoised, totalWeight);
			}

			if (totalWeight > 0.) {
				denoised /= totalWeight;
			}
			gl_FragColor = FRAGMENT_OUTPUT;
		}";

    /// <summary>three's <c>generatePdSamplePointInitializer(samples, rings, radiusExponent)</c>: the GLSL
    /// <c>vec3[SAMPLES](…)</c> initializer of the Poisson disk (numbers printed like JS).</summary>
    public static string generatePdSamplePointInitializer(double samples, double rings, double radiusExponent)
    {
        var poissonDisk = generateDenoiseSamples(samples, rings, radiusExponent);
        var glslCode = new System.Text.StringBuilder("vec3[SAMPLES](");
        for (int i = 0; i < samples; i++)
        {
            var sample = poissonDisk[i];
            glslCode.Append("vec3(").Append(JsMath.NumberToString(sample.x)).Append(", ").Append(JsMath.NumberToString(sample.y)).Append(", ")
                    .Append(JsMath.NumberToString(sample.z)).Append(')').Append(i < samples - 1 ? "," : ")");
        }
        return glslCode.ToString();
    }

    private static List<Vector3> generateDenoiseSamples(double numSamples, double numRings, double radiusExponent)
    {
        var samples = new List<Vector3>();
        for (int i = 0; i < numSamples; i++)
        {
            double angle = 2 * JsMath.PI * numRings * i / numSamples;
            double radius = JsMath.pow(i / (numSamples - 1), radiusExponent);
            samples.Add(new Vector3(JsMath.cos(angle), JsMath.sin(angle), radius));
        }
        return samples;
    }
}

/// <summary>
/// three r186's <c>GTAOPass(scene, camera, width, height, parameters, aoParameters, pdParameters)</c>, verbatim: renders a
/// normal + depth G-buffer of <see cref="scene"/> (a <see cref="MeshNormalMaterial"/> override with points and lines
/// hidden, into a HalfFloat target with a DepthStencil depth texture), the GTAO term into <see cref="gtaoRenderTarget"/>,
/// a Poisson denoise into <see cref="pdRenderTarget"/> (<see cref="gtaoMap"/>), then per <see cref="output"/>: the read
/// buffer copied to the write buffer with the denoised AO multiplied over it (<see cref="OUTPUT.Default"/>), or one of the
/// intermediate buffers. Options: <see cref="updateGtaoMaterial"/> (<c>radius, distanceExponent, thickness,
/// distanceFallOff, scale, samples, screenSpaceRadius</c>), <see cref="updatePdMaterial"/> (<c>lumaPhi, depthPhi,
/// normalPhi, radius, radiusExponent, rings, samples</c>), <see cref="setSceneClipBox"/>, <see cref="setGBuffer"/>.
/// </summary>
public class GTAOPass : Pass
{
    /// <summary>three's <c>GTAOPass.OUTPUT</c>.</summary>
    public static class OUTPUT
    {
        public const int Off = -1, Default = 0, Diffuse = 1, Depth = 2, Normal = 3, AO = 4, Denoise = 5;
    }

    public double width, height;
    public Camera camera;
    public Object3D scene;
    public int output;
    public double blendIntensity = 1.0;
    public double pdRings = 2.0, pdRadiusExponent = 2.0, pdSamples = 16;
    public DataTexture gtaoNoiseTexture, pdNoiseTexture;
    public WebGLRenderTarget gtaoRenderTarget, pdRenderTarget;
    public WebGLRenderTarget? normalRenderTarget;
    public ShaderMaterial gtaoMaterial, pdMaterial, depthRenderMaterial, copyMaterial, blendMaterial;
    public MeshNormalMaterial normalMaterial;
    public Texture? depthTexture, normalTexture;
    private bool _renderGBuffer = true;
    private readonly List<Object3D> _visibilityCache = new();
    private readonly FullScreenQuad _fsQuad;
    private readonly Color _originalClearColor = new();

    public GTAOPass(Object3D scene, Camera camera, double width = 512, double height = 512, object? parameters = null, object? aoParameters = null, object? pdParameters = null)
    {
        this.width = width;
        this.height = height;
        clear = true;
        this.camera = camera;
        this.scene = scene;
        output = 0;

        gtaoNoiseTexture = GTAOShader.generateMagicSquareNoise();
        pdNoiseTexture = _generateNoise();

        gtaoRenderTarget = new WebGLRenderTarget(this.width, this.height, new
        {
            type = THREE.HalfFloatType,
            depthBuffer = false
        });
        pdRenderTarget = gtaoRenderTarget.clone();

        gtaoMaterial = new ShaderMaterial
        {
            defines = new Dictionary<string, object?>(GTAOShader.defines),
            uniforms = UniformsUtils.clone(GTAOShader.uniforms),
            vertexShader = GTAOShader.vertexShader,
            fragmentShader = GTAOShader.fragmentShader,
            blending = THREE.NoBlending,
            depthTest = false,
            depthWrite = false,
        };
        gtaoMaterial.defines!["PERSPECTIVE_CAMERA"] = this.camera.isPerspectiveCamera ? 1 : 0;
        var gu = gtaoMaterial.UniformsObject;
        gu["tNoise"].value = gtaoNoiseTexture;
        ((Vector2)gu["resolution"].value!).set(this.width, this.height);
        gu["cameraNear"].value = this.camera.near;
        gu["cameraFar"].value = this.camera.far;

        normalMaterial = new MeshNormalMaterial();
        normalMaterial.blending = THREE.NoBlending;

        pdMaterial = new ShaderMaterial
        {
            defines = new Dictionary<string, object?>(PoissonDenoiseShader.defines),
            uniforms = UniformsUtils.clone(PoissonDenoiseShader.uniforms),
            vertexShader = PoissonDenoiseShader.vertexShader,
            fragmentShader = PoissonDenoiseShader.fragmentShader,
            depthTest = false,
            depthWrite = false,
        };
        var pu = pdMaterial.UniformsObject;
        pu["tDiffuse"].value = gtaoRenderTarget.texture;
        pu["tNoise"].value = pdNoiseTexture;
        ((Vector2)pu["resolution"].value!).set(this.width, this.height);
        pu["lumaPhi"].value = 10.0;
        pu["depthPhi"].value = 2.0;
        pu["normalPhi"].value = 3.0;
        pu["radius"].value = 8.0;

        depthRenderMaterial = new ShaderMaterial
        {
            defines = new Dictionary<string, object?>(GTAODepthShader.defines),
            uniforms = UniformsUtils.clone(GTAODepthShader.uniforms),
            vertexShader = GTAODepthShader.vertexShader,
            fragmentShader = GTAODepthShader.fragmentShader,
            blending = THREE.NoBlending,
        };
        depthRenderMaterial.UniformsObject["cameraNear"].value = this.camera.near;
        depthRenderMaterial.UniformsObject["cameraFar"].value = this.camera.far;

        copyMaterial = new ShaderMaterial
        {
            uniforms = UniformsUtils.clone(CopyShader.uniforms),
            vertexShader = CopyShader.vertexShader,
            fragmentShader = CopyShader.fragmentShader,
            transparent = true,
            depthTest = false,
            depthWrite = false,
            blendSrc = THREE.DstColorFactor,
            blendDst = THREE.ZeroFactor,
            blendEquation = THREE.AddEquation,
            blendSrcAlpha = THREE.DstAlphaFactor,
            blendDstAlpha = THREE.ZeroFactor,
            blendEquationAlpha = THREE.AddEquation,
        };

        blendMaterial = new ShaderMaterial
        {
            uniforms = UniformsUtils.clone(GTAOBlendShader.uniforms),
            vertexShader = GTAOBlendShader.vertexShader,
            fragmentShader = GTAOBlendShader.fragmentShader,
            transparent = true,
            depthTest = false,
            depthWrite = false,
            blending = THREE.CustomBlending,
            blendSrc = THREE.DstColorFactor,
            blendDst = THREE.ZeroFactor,
            blendEquation = THREE.AddEquation,
            blendSrcAlpha = THREE.DstAlphaFactor,
            blendDstAlpha = THREE.ZeroFactor,
            blendEquationAlpha = THREE.AddEquation,
        };

        _fsQuad = new FullScreenQuad(null);

        setGBuffer(parameters != null ? OptionBag.Get(parameters, "depthTexture") as Texture : null,
                   parameters != null ? OptionBag.Get(parameters, "normalTexture") as Texture : null);

        if (aoParameters != null)
            updateGtaoMaterial(aoParameters);
        if (pdParameters != null)
            updatePdMaterial(pdParameters);
    }

    public override void setSize(double width, double height)
    {
        this.width = width;
        this.height = height;

        gtaoRenderTarget.setSize(width, height);
        normalRenderTarget?.setSize(width, height);
        pdRenderTarget.setSize(width, height);

        var gu = gtaoMaterial.UniformsObject;
        ((Vector2)gu["resolution"].value!).set(width, height);
        ((Matrix4)gu["cameraProjectionMatrix"].value!).copy(camera.projectionMatrix);
        ((Matrix4)gu["cameraProjectionMatrixInverse"].value!).copy(camera.projectionMatrixInverse);

        var pu = pdMaterial.UniformsObject;
        ((Vector2)pu["resolution"].value!).set(width, height);
        ((Matrix4)pu["cameraProjectionMatrixInverse"].value!).copy(camera.projectionMatrixInverse);
    }

    public override void dispose()
    {
        gtaoNoiseTexture.dispose();
        pdNoiseTexture.dispose();
        normalRenderTarget?.dispose();
        gtaoRenderTarget.dispose();
        pdRenderTarget.dispose();
        normalMaterial.dispose();
        pdMaterial.dispose();
        copyMaterial.dispose();
        depthRenderMaterial.dispose();
        _fsQuad.dispose();
    }

    /// <summary>The texture holding the computed (denoised) AO.</summary>
    public Texture gtaoMap => pdRenderTarget.texture;

    /// <summary>three's <c>setGBuffer(depthTexture, normalTexture)</c>: an external G-buffer, or (no arguments) the pass's own
    /// normal target with a DepthStencil depth texture.</summary>
    public void setGBuffer(Texture? depthTexture = null, Texture? normalTexture = null)
    {
        if (depthTexture != null)
        {
            this.depthTexture = depthTexture;
            this.normalTexture = normalTexture;
            _renderGBuffer = false;
        }
        else
        {
            var dt = new DepthTexture();
            dt.format = THREE.DepthStencilFormat;
            dt.type = THREE.UnsignedInt248Type;
            this.depthTexture = dt;
            normalRenderTarget = new WebGLRenderTarget(width, height, new
            {
                minFilter = THREE.NearestFilter,
                magFilter = THREE.NearestFilter,
                type = THREE.HalfFloatType,
                depthTexture = dt,
            });
            this.normalTexture = normalRenderTarget.texture;
            _renderGBuffer = true;
        }

        int normalVectorType = this.normalTexture != null ? 1 : 0;
        string depthValueSource = ReferenceEquals(this.depthTexture, this.normalTexture) ? "w" : "x";

        gtaoMaterial.defines!["NORMAL_VECTOR_TYPE"] = normalVectorType;
        gtaoMaterial.defines["DEPTH_SWIZZLING"] = depthValueSource;
        gtaoMaterial.UniformsObject["tNormal"].value = this.normalTexture;
        gtaoMaterial.UniformsObject["tDepth"].value = this.depthTexture;

        pdMaterial.defines!["NORMAL_VECTOR_TYPE"] = normalVectorType;
        pdMaterial.defines["DEPTH_SWIZZLING"] = depthValueSource;
        pdMaterial.UniformsObject["tNormal"].value = this.normalTexture;
        pdMaterial.UniformsObject["tDepth"].value = this.depthTexture;

        depthRenderMaterial.UniformsObject["tDepth"].value = normalRenderTarget?.depthTexture;
    }

    /// <summary>three's <c>setSceneClipBox(box)</c>: AO only within <paramref name="box"/> (null: everywhere).</summary>
    public void setSceneClipBox(Box3? box)
    {
        if (box != null)
        {
            gtaoMaterial.needsUpdate = !DefineIs(gtaoMaterial, "SCENE_CLIP_BOX", 1);
            gtaoMaterial.defines!["SCENE_CLIP_BOX"] = 1;
            ((Vector3)gtaoMaterial.UniformsObject["sceneBoxMin"].value!).copy(box.min);
            ((Vector3)gtaoMaterial.UniformsObject["sceneBoxMax"].value!).copy(box.max);
        }
        else
        {
            gtaoMaterial.needsUpdate = DefineIs(gtaoMaterial, "SCENE_CLIP_BOX", 0);
            gtaoMaterial.defines!["SCENE_CLIP_BOX"] = 0;
        }
    }

    private static bool DefineIs(Material m, string name, double v)
        => m.defines != null && m.defines.TryGetValue(name, out var d) && d is not (null or string or bool) && Convert.ToDouble(d, System.Globalization.CultureInfo.InvariantCulture) == v;

    private static bool Has(object bag, string name, out object? v) => OptionBag.TryGet(bag, name, out v) && v != null;
    private static double Num(object? v) => v is bool b ? (b ? 1 : 0) : TypedArray.ToNumber(v);
    private static bool Truthy(object? v) => v switch { null => false, bool b => b, string s => s.Length > 0, double d => d != 0 && !double.IsNaN(d), int i => i != 0, _ => true };

    /// <summary>three's <c>updateGtaoMaterial(parameters)</c>.</summary>
    public void updateGtaoMaterial(object parameters)
    {
        var u = gtaoMaterial.UniformsObject;
        if (Has(parameters, "radius", out var v))
            u["radius"].value = Num(v);
        if (Has(parameters, "distanceExponent", out v))
            u["distanceExponent"].value = Num(v);
        if (Has(parameters, "thickness", out v))
            u["thickness"].value = Num(v);
        if (Has(parameters, "distanceFallOff", out v))
        {
            u["distanceFallOff"].value = Num(v);
            gtaoMaterial.needsUpdate = true;
        }
        if (Has(parameters, "scale", out v))
            u["scale"].value = Num(v);
        if (Has(parameters, "samples", out v) && !DefineIs(gtaoMaterial, "SAMPLES", Num(v)))
        {
            gtaoMaterial.defines!["SAMPLES"] = Num(v);
            gtaoMaterial.needsUpdate = true;
        }
        if (Has(parameters, "screenSpaceRadius", out v) && !DefineIs(gtaoMaterial, "SCREEN_SPACE_RADIUS", Truthy(v) ? 1 : 0))
        {
            gtaoMaterial.defines!["SCREEN_SPACE_RADIUS"] = Truthy(v) ? 1 : 0;
            gtaoMaterial.needsUpdate = true;
        }
    }

    /// <summary>three's <c>updatePdMaterial(parameters)</c>.</summary>
    public void updatePdMaterial(object parameters)
    {
        bool updateShader = false;
        var u = pdMaterial.UniformsObject;
        if (Has(parameters, "lumaPhi", out var v))
            u["lumaPhi"].value = Num(v);
        if (Has(parameters, "depthPhi", out v))
            u["depthPhi"].value = Num(v);
        if (Has(parameters, "normalPhi", out v))
            u["normalPhi"].value = Num(v);
        // (three compares with this.radius, which is never set: always applied)
        if (Has(parameters, "radius", out v))
            u["radius"].value = Num(v);
        if (Has(parameters, "radiusExponent", out v) && Num(v) != pdRadiusExponent)
        {
            pdRadiusExponent = Num(v);
            updateShader = true;
        }
        if (Has(parameters, "rings", out v) && Num(v) != pdRings)
        {
            pdRings = Num(v);
            updateShader = true;
        }
        if (Has(parameters, "samples", out v) && Num(v) != pdSamples)
        {
            pdSamples = Num(v);
            updateShader = true;
        }
        if (updateShader)
        {
            pdMaterial.defines!["SAMPLES"] = pdSamples;
            pdMaterial.defines["SAMPLE_VECTORS"] = PoissonDenoiseShader.generatePdSamplePointInitializer(pdSamples, pdRings, pdRadiusExponent);
            pdMaterial.needsUpdate = true;
        }
    }

    public override void render(WebGLRenderer renderer, WebGLRenderTarget? writeBuffer, WebGLRenderTarget? readBuffer, double deltaTime = 0, bool maskActive = false)
    {
        // render normals and depth (honor only meshes, points and lines do not contribute to AO)
        if (_renderGBuffer)
        {
            _overrideVisibility();
            _renderOverride(renderer, normalMaterial, normalRenderTarget, 0x7777ff, 1.0);
            _restoreVisibility();
        }

        // render AO
        var gu = gtaoMaterial.UniformsObject;
        gu["cameraNear"].number = camera.near;
        gu["cameraFar"].number = camera.far;
        ((Matrix4)gu["cameraProjectionMatrix"].value!).copy(camera.projectionMatrix);
        ((Matrix4)gu["cameraProjectionMatrixInverse"].value!).copy(camera.projectionMatrixInverse);
        ((Matrix4)gu["cameraWorldMatrix"].value!).copy(camera.matrixWorld);
        _renderPass(renderer, gtaoMaterial, gtaoRenderTarget, 0xffffff, 1.0);

        // render poisson denoise
        ((Matrix4)pdMaterial.UniformsObject["cameraProjectionMatrixInverse"].value!).copy(camera.projectionMatrixInverse);
        _renderPass(renderer, pdMaterial, pdRenderTarget, 0xffffff, 1.0);

        // output result to screen
        var cu = copyMaterial.UniformsObject;
        var target = renderToScreen ? null : writeBuffer;
        switch (output)
        {
            case OUTPUT.Off:
                break;
            case OUTPUT.Diffuse:
                cu["tDiffuse"].value = readBuffer?.texture;
                copyMaterial.blending = THREE.NoBlending;
                _renderPass(renderer, copyMaterial, target);
                break;
            case OUTPUT.AO:
                cu["tDiffuse"].value = gtaoRenderTarget.texture;
                copyMaterial.blending = THREE.NoBlending;
                _renderPass(renderer, copyMaterial, target);
                break;
            case OUTPUT.Denoise:
                cu["tDiffuse"].value = pdRenderTarget.texture;
                copyMaterial.blending = THREE.NoBlending;
                _renderPass(renderer, copyMaterial, target);
                break;
            case OUTPUT.Depth:
                depthRenderMaterial.UniformsObject["cameraNear"].number = camera.near;
                depthRenderMaterial.UniformsObject["cameraFar"].number = camera.far;
                _renderPass(renderer, depthRenderMaterial, target);
                break;
            case OUTPUT.Normal:
                cu["tDiffuse"].value = normalRenderTarget?.texture;
                copyMaterial.blending = THREE.NoBlending;
                _renderPass(renderer, copyMaterial, target);
                break;
            case OUTPUT.Default:
                cu["tDiffuse"].value = readBuffer?.texture;
                copyMaterial.blending = THREE.NoBlending;
                _renderPass(renderer, copyMaterial, target);
                blendMaterial.UniformsObject["intensity"].number = blendIntensity;
                blendMaterial.UniformsObject["tDiffuse"].value = pdRenderTarget.texture;
                _renderPass(renderer, blendMaterial, target);
                break;
            default:
                System.Console.WriteLine("THREE.GTAOPass: Unknown output type.");
                break;
        }
    }

    // internals

    private void _renderPass(WebGLRenderer renderer, Material passMaterial, WebGLRenderTarget? renderTarget, int? clearColor = null, double clearAlpha = 0)
    {
        // save original state
        renderer.getClearColor(_originalClearColor);
        double originalClearAlpha = renderer.getClearAlpha();
        bool originalAutoClear = renderer.autoClear;

        renderer.setRenderTarget(renderTarget);

        // setup pass state
        renderer.autoClear = false;
        if (clearColor != null)
        {
            renderer.setClearColor(clearColor.Value);
            renderer.setClearAlpha(clearAlpha);
            renderer.clear();
        }

        _fsQuad.material = passMaterial;
        _fsQuad.render(renderer);

        // restore original state
        renderer.autoClear = originalAutoClear;
        renderer.setClearColor(_originalClearColor);
        renderer.setClearAlpha(originalClearAlpha);
    }

    private void _renderOverride(WebGLRenderer renderer, Material overrideMaterial, WebGLRenderTarget? renderTarget, int clearColor, double clearAlpha)
    {
        renderer.getClearColor(_originalClearColor);
        double originalClearAlpha = renderer.getClearAlpha();
        bool originalAutoClear = renderer.autoClear;

        renderer.setRenderTarget(renderTarget);
        renderer.autoClear = false;

        // (overrideMaterial.clearColor / clearAlpha: a MeshNormalMaterial has neither)
        renderer.setClearColor(clearColor);
        renderer.setClearAlpha(clearAlpha);
        renderer.clear();

        if (scene is Scene sc)
        {
            sc.overrideMaterial = overrideMaterial;
            renderer.render(scene, camera);
            sc.overrideMaterial = null;
        }
        else
            renderer.render(scene, camera);

        renderer.autoClear = originalAutoClear;
        renderer.setClearColor(_originalClearColor);
        renderer.setClearAlpha(originalClearAlpha);
    }

    private void _overrideVisibility()
    {
        var cache = _visibilityCache;
        scene.traverse(o =>
        {
            if ((o.isPoints || o.isLine) && o.visible)
            {
                o.visible = false;
                cache.Add(o);
            }
        });
    }

    private void _restoreVisibility()
    {
        foreach (var o in _visibilityCache)
            o.visible = true;
        _visibilityCache.Clear();
    }

    private static DataTexture _generateNoise(int size = 64)
    {
        var simplex = new SimplexNoise();
        int arraySize = size * size * 4;
        var data = new Uint8Array(arraySize);
        for (int i = 0; i < size; i++)
        {
            for (int j = 0; j < size; j++)
            {
                double x = i, y = j;
                data[(double)((i * size + j) * 4)] = (simplex.noise(x, y) * 0.5 + 0.5) * 255;
                data[(double)((i * size + j) * 4 + 1)] = (simplex.noise(x + size, y) * 0.5 + 0.5) * 255;
                data[(double)((i * size + j) * 4 + 2)] = (simplex.noise(x, y + size) * 0.5 + 0.5) * 255;
                data[(double)((i * size + j) * 4 + 3)] = (simplex.noise(x + size, y + size) * 0.5 + 0.5) * 255;
            }
        }
        var noiseTexture = new DataTexture(data, size, size, THREE.RGBAFormat, THREE.UnsignedByteType);
        noiseTexture.wrapS = THREE.RepeatWrapping;
        noiseTexture.wrapT = THREE.RepeatWrapping;
        noiseTexture.needsUpdate = true;
        return noiseTexture;
    }
}
