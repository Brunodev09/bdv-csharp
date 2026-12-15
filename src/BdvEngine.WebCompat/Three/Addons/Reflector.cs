using System.Runtime.CompilerServices;

namespace BdvEngine.Three;

/// <summary>three.js addon <c>Reflector.ReflectorShader</c> (and the shape of <c>options.shader</c>).</summary>
public sealed class ReflectorShaderSource
{
    public string name = "ReflectorShader";
    public Uniforms uniforms = Uniforms.From(new { color = new { value = (object?)null }, tDiffuse = new { value = (object?)null }, textureMatrix = new { value = (object?)null } });
    public string vertexShader = @"
		uniform mat4 textureMatrix;
		varying vec4 vUv;

		#include <common>
		#include <logdepthbuf_pars_vertex>

		void main() {

			vUv = textureMatrix * vec4( position, 1.0 );

			gl_Position = projectionMatrix * modelViewMatrix * vec4( position, 1.0 );

			#include <logdepthbuf_vertex>

		}";
    public string fragmentShader = @"
		uniform vec3 color;
		uniform sampler2D tDiffuse;
		varying vec4 vUv;

		#include <logdepthbuf_pars_fragment>

		float blendOverlay( float base, float blend ) {

			return( base < 0.5 ? ( 2.0 * base * blend ) : ( 1.0 - 2.0 * ( 1.0 - base ) * ( 1.0 - blend ) ) );

		}

		vec3 blendOverlay( vec3 base, vec3 blend ) {

			return vec3( blendOverlay( base.r, blend.r ), blendOverlay( base.g, blend.g ), blendOverlay( base.b, blend.b ) );

		}

		void main() {

			#include <logdepthbuf_fragment>

			vec4 base = texture2DProj( tDiffuse, vUv );
			gl_FragColor = vec4( blendOverlay( base.rgb, color ), 1.0 );

			#include <tonemapping_fragment>
			#include <colorspace_fragment>

		}";
}

/// <summary>
/// three.js addon <c>Reflector(geometry, { color, textureWidth, textureHeight, clipBias, shader, multisample })</c>
/// (examples/jsm/objects/Reflector.js, r186 verbatim): a planar mirror. Its <c>onBeforeRender</c> renders the scene from the
/// camera mirrored in its plane (an oblique near plane clipping what lies behind the mirror) into a HalfFloat target
/// (<c>multisample</c> 4 by default), which its material projects (<c>texture2DProj</c>) and overlays with <c>color</c>.
/// Shadow maps are not re-rendered for the reflection (<c>shadowMap.autoUpdate</c> is off during it).
/// </summary>
public class Reflector : Mesh
{
    public bool isReflector => true;
    public bool forceUpdate;
    public static readonly ReflectorShaderSource ReflectorShader = new();
    private readonly ConditionalWeakTable<Camera, Camera> _reflectionCameras = new();
    private readonly WebGLRenderTarget _renderTarget;
    /// <summary>[engine] Targets of reflections rendered inside other renders (another reflector's): three draws a reflector
    /// right after its onBeforeRender, so a later re-render of its texture (from another reflector's camera) never reaches
    /// the outer picture; the engine draws a render after all its hooks ran, so nested reflections get their own target and
    /// the outer render's texture / matrix are given back when the nested render has drawn.</summary>
    private readonly List<WebGLRenderTarget> _nestedTargets = new();

    public Reflector(BufferGeometry geometry, object? options = null) : base(geometry)
    {
        type = "Reflector";
        var scope = this;
        var o = OptionBag.Get(options, "color");
        var color = o != null ? ColorOf(o) : new Color(0x7F7F7F);
        double textureWidth = Num(OptionBag.Get(options, "textureWidth"), 512);
        double textureHeight = Num(OptionBag.Get(options, "textureHeight"), 512);
        double clipBias = Num(OptionBag.Get(options, "clipBias"), 0);
        var shaderOpt = OptionBag.Get(options, "shader");
        double multisample = OptionBag.TryGet(options, "multisample", out var ms) && ms != null ? TypedArray.ToNumber(ms) : 4;

        var reflectorPlane = new Plane();
        var normal = new Vector3();
        var reflectorWorldPosition = new Vector3();
        var cameraWorldPosition = new Vector3();
        var rotationMatrix = new Matrix4();
        var lookAtPosition = new Vector3(0, 0, -1);
        var clipPlane = new Vector4();
        var view = new Vector3();
        var target = new Vector3();
        var q = new Vector4();
        var textureMatrix = new Matrix4();
        var renderTarget = _renderTarget = new WebGLRenderTarget(textureWidth, textureHeight, new
        {
            samples = (int)multisample,
            type = THREE.HalfFloatType
        });

        string shName, vs, fs;
        Uniforms shUniforms;
        if (shaderOpt is ReflectorShaderSource rs)
        {
            shName = rs.name;
            vs = rs.vertexShader;
            fs = rs.fragmentShader;
            shUniforms = rs.uniforms;
        }
        else if (shaderOpt != null)
        {
            shName = OptionBag.Get(shaderOpt, "name") as string ?? "unspecified";
            vs = OptionBag.Get(shaderOpt, "vertexShader") as string ?? ShaderMaterial.DefaultVertex;
            fs = OptionBag.Get(shaderOpt, "fragmentShader") as string ?? ShaderMaterial.DefaultFragment;
            shUniforms = Uniforms.From(OptionBag.Get(shaderOpt, "uniforms"));
        }
        else
        {
            var d = ReflectorShader;
            shName = d.name;
            vs = d.vertexShader;
            fs = d.fragmentShader;
            shUniforms = d.uniforms;
        }
        var material = new ShaderMaterial { name = shName, vertexShader = vs, fragmentShader = fs };
        material.uniforms = UniformsUtils.clone(shUniforms);
        var u = (Uniforms)material.uniforms;
        u["tDiffuse"].value = renderTarget.texture;
        u["color"].value = color;
        u["textureMatrix"].value = textureMatrix;
        this.material = material;

        onBeforeRender = (renderer, scene, camera, _, _, _) =>
        {
            // the render this hook belongs to: 0 = the outermost (its texture is getRenderTarget()), deeper = nested ones
            int level = Math.Max(0, renderer.ImmediateDepth - 1);
            var rtNow = level == 0 ? _renderTarget : NestedTarget(level, textureWidth, textureHeight, multisample);
            if (level > 0)
            {
                var keepTex = u["tDiffuse"].value;
                var keepMatrix = textureMatrix.clone();
                renderer.AfterCurrentRender(() => { u["tDiffuse"].value = keepTex; textureMatrix.copy(keepMatrix); });
            }
            u["tDiffuse"].value = rtNow.texture;
            var reflectionCamera = getReflectionCamera(camera);
            reflectorWorldPosition.setFromMatrixPosition(scope.matrixWorld);
            cameraWorldPosition.setFromMatrixPosition(camera.matrixWorld);
            rotationMatrix.extractRotation(scope.matrixWorld);
            normal.set(0, 0, 1);
            normal.applyMatrix4(rotationMatrix);
            view.subVectors(reflectorWorldPosition, cameraWorldPosition);
            // avoid rendering when the reflector is facing away unless forcing an update
            bool isFacingAway = view.dot(normal) > 0;
            if (isFacingAway && !forceUpdate)
                return;
            view.reflect(normal).negate();
            view.add(reflectorWorldPosition);
            rotationMatrix.extractRotation(camera.matrixWorld);
            lookAtPosition.set(0, 0, -1);
            lookAtPosition.applyMatrix4(rotationMatrix);
            lookAtPosition.add(cameraWorldPosition);
            target.subVectors(reflectorWorldPosition, lookAtPosition);
            target.reflect(normal).negate();
            target.add(reflectorWorldPosition);
            reflectionCamera.position.copy(view);
            reflectionCamera.up.set(0, 1, 0);
            reflectionCamera.up.applyMatrix4(rotationMatrix);
            reflectionCamera.up.reflect(normal);
            reflectionCamera.lookAt(target);
            reflectionCamera.far = camera.far;   // used in WebGLBackground
            reflectionCamera.updateMatrixWorld();
            reflectionCamera.projectionMatrix.copy(camera.projectionMatrix);
            // update the texture matrix
            textureMatrix.set(0.5, 0.0, 0.0, 0.5, 0.0, 0.5, 0.0, 0.5, 0.0, 0.0, 0.5, 0.5, 0.0, 0.0, 0.0, 1.0);
            textureMatrix.multiply(reflectionCamera.projectionMatrix);
            textureMatrix.multiply(reflectionCamera.matrixWorldInverse);
            textureMatrix.multiply(scope.matrixWorld);
            // Now update the projection matrix with the new clip plane, implementing code from
            // http://www.terathon.com/code/oblique.html — paper explaining this technique:
            // http://www.terathon.com/lengyel/Lengyel-Oblique.pdf
            reflectorPlane.setFromNormalAndCoplanarPoint(normal, reflectorWorldPosition);
            reflectorPlane.applyMatrix4(reflectionCamera.matrixWorldInverse);
            clipPlane.set(reflectorPlane.normal.x, reflectorPlane.normal.y, reflectorPlane.normal.z, reflectorPlane.constant);
            var projectionMatrix = reflectionCamera.projectionMatrix;
            var pe = projectionMatrix.elements;
            if (reflectionCamera.isOrthographicCamera)
            {
                q.x = (Math.Sign(clipPlane.x) + pe[8]) / pe[0];
                q.y = (Math.Sign(clipPlane.y) + pe[9]) / pe[5];
                q.z = -camera.far;   // actual view-space z at the far plane, no normalization needed
                q.w = 1.0;           // w_clip = 1 in orthographic (no perspective division)
            }
            else
            {
                q.x = (Math.Sign(clipPlane.x) + pe[8]) / pe[0];
                q.y = (Math.Sign(clipPlane.y) + pe[9]) / pe[5];
                q.z = -1.0;
                q.w = (1.0 + pe[10]) / pe[14];
            }
            // calculate the scaled plane vector
            clipPlane.multiplyScalar(2.0 / clipPlane.dot(q));
            // replacing the third row of the projection matrix
            pe[2] = clipPlane.x;
            pe[6] = clipPlane.y;
            if (reflectionCamera.isOrthographicCamera)
            {
                pe[10] = clipPlane.z - clipBias;
                pe[14] = clipPlane.w - 1.0;
            }
            else
            {
                pe[10] = clipPlane.z + 1.0 - clipBias;
                pe[14] = clipPlane.w;
            }
            // render
            scope.visible = false;
            var currentRenderTarget = renderer.getRenderTarget();
            int currentFace = renderer.getActiveCubeFace();
            bool currentShadowAutoUpdate = renderer.shadowMap.autoUpdate;
            renderer.shadowMap.autoUpdate = false;   // avoid re-computing shadows
            renderer.setRenderTarget(rtNow);
            if (!renderer.autoClear)
                renderer.clear();
            renderer.render(scene, reflectionCamera);
            renderer.shadowMap.autoUpdate = currentShadowAutoUpdate;
            renderer.setRenderTarget(currentRenderTarget, currentFace);
            scope.visible = true;
            forceUpdate = false;
        };
    }

    public WebGLRenderTarget getRenderTarget() => _renderTarget;

    private WebGLRenderTarget NestedTarget(int level, double w, double h, double samples)
    {
        while (_nestedTargets.Count < level)
            _nestedTargets.Add(new WebGLRenderTarget(w, h, new
            {
                samples = (int)samples,
                type = THREE.HalfFloatType
            }));
        return _nestedTargets[level - 1];
    }

    public override void dispose()
    {
        _renderTarget.dispose();
        foreach (var t in _nestedTargets)
            t.dispose();
        material.dispose();
    }

    public Camera getReflectionCamera(Camera camera)
    {
        if (!_reflectionCameras.TryGetValue(camera, out var reflectionCamera))
        {
            reflectionCamera = (Camera)camera.clone();
            _reflectionCameras.Add(camera, reflectionCamera);
        }
        return reflectionCamera;
    }

    private static double Num(object? v, double dflt)
    {
        if (v == null)
            return dflt;
        double d = TypedArray.ToNumber(v);
        return d == 0 || double.IsNaN(d) ? dflt : d;
    }
    private static Color ColorOf(object v) => v switch { Color c => new Color(c), string s => new Color(s), _ => new Color((int)TypedArray.ToNumber(v)) };
}
