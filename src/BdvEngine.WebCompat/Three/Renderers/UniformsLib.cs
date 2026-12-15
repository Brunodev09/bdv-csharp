namespace BdvEngine.Three;

public static partial class THREE
{
    /// <summary>
    /// three r186's <c>UniformsLib</c>: the uniform groups three's own materials are built from, as <see cref="Uniforms"/>
    /// (clone them: <c>UniformsUtils.clone(UniformsLib.fog)</c>, or <c>UniformsUtils.merge(...)</c>). A ShaderMaterial with
    /// <c>fog = true</c> whose uniforms hold <c>fogColor / fogNear / fogFar / fogDensity</c> gets them refreshed from the
    /// scene's fog every draw, like three's <c>refreshFogUniforms</c>.
    /// </summary>
    public static class UniformsLib
    {
        private static Uniforms U(params (string name, object? value)[] items)
        {
            var u = new Uniforms();
            foreach (var (n, v) in items)
                u[n] = new Uniform(v);
            return u;
        }

        public static readonly Uniforms common = U(("diffuse", new Color(0xffffff)), ("opacity", 1.0), ("map", null), ("mapTransform", new Matrix3()),
            ("alphaMap", null), ("alphaMapTransform", new Matrix3()), ("alphaTest", 0.0));
        public static readonly Uniforms specularmap = U(("specularMap", null), ("specularMapTransform", new Matrix3()));
        public static readonly Uniforms envmap = U(("envMap", null), ("envMapRotation", new Matrix3()), ("flipEnvMap", -1.0), ("reflectivity", 1.0),
            ("ior", 1.5), ("refractionRatio", 0.98), ("dfgLUT", null));
        public static readonly Uniforms aomap = U(("aoMap", null), ("aoMapIntensity", 1.0), ("aoMapTransform", new Matrix3()));
        public static readonly Uniforms lightmap = U(("lightMap", null), ("lightMapIntensity", 1.0), ("lightMapTransform", new Matrix3()));
        public static readonly Uniforms bumpmap = U(("bumpMap", null), ("bumpMapTransform", new Matrix3()), ("bumpScale", 1.0));
        public static readonly Uniforms normalmap = U(("normalMap", null), ("normalMapTransform", new Matrix3()), ("normalScale", new Vector2(1, 1)));
        public static readonly Uniforms displacementmap = U(("displacementMap", null), ("displacementMapTransform", new Matrix3()),
            ("displacementScale", 1.0), ("displacementBias", 0.0));
        public static readonly Uniforms emissivemap = U(("emissiveMap", null), ("emissiveMapTransform", new Matrix3()));
        public static readonly Uniforms metalnessmap = U(("metalnessMap", null), ("metalnessMapTransform", new Matrix3()));
        public static readonly Uniforms roughnessmap = U(("roughnessMap", null), ("roughnessMapTransform", new Matrix3()));
        public static readonly Uniforms gradientmap = U(("gradientMap", null));
        public static readonly Uniforms fog = U(("fogDensity", 0.00025), ("fogNear", 1.0), ("fogFar", 2000.0), ("fogColor", new Color(0xffffff)));
        /// <summary>The light uniforms (the renderer fills them for <c>lights = true</c> materials; the arrays start empty).</summary>
        public static readonly Uniforms lights = U(("ambientLightColor", new Color(0, 0, 0)), ("lightProbe", Array.Empty<Vector3>()),
            ("directionalLights", Array.Empty<object>()), ("directionalLightShadows", Array.Empty<object>()), ("directionalShadowMap", Array.Empty<Texture>()),
            ("directionalShadowMatrix", Array.Empty<Matrix4>()), ("spotLights", Array.Empty<object>()), ("spotLightShadows", Array.Empty<object>()),
            ("spotLightMap", Array.Empty<Texture>()), ("spotShadowMap", Array.Empty<Texture>()), ("spotLightMatrix", Array.Empty<Matrix4>()),
            ("pointLights", Array.Empty<object>()), ("pointLightShadows", Array.Empty<object>()), ("pointShadowMap", Array.Empty<Texture>()),
            ("pointShadowMatrix", Array.Empty<Matrix4>()), ("hemisphereLights", Array.Empty<object>()), ("rectAreaLights", Array.Empty<object>()),
            ("ltc_1", null), ("ltc_2", null));
        public static readonly Uniforms points = U(("diffuse", new Color(0xffffff)), ("opacity", 1.0), ("size", 1.0), ("scale", 1.0), ("map", null),
            ("alphaMap", null), ("alphaMapTransform", new Matrix3()), ("alphaTest", 0.0), ("uvTransform", new Matrix3()));
        public static readonly Uniforms sprite = U(("diffuse", new Color(0xffffff)), ("opacity", 1.0), ("center", new Vector2(0.5, 0.5)), ("rotation", 0.0),
            ("map", null), ("mapTransform", new Matrix3()), ("alphaMap", null), ("alphaMapTransform", new Matrix3()), ("alphaTest", 0.0));

        /// <summary><see cref="THREE.ShaderLib"/>, merged from the groups above as they are now (last initialiser: the groups
        /// exist; created before any code can modify them, like r186's module evaluation).</summary>
        internal static readonly ShaderLibrary ShaderLibInstance = ShaderLibrary.Create();
    }
}
