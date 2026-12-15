#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// ShaderMaterial / RawShaderMaterial / onBeforeCompile parity (pairs with threejs-ref/pages/three_shaders.js)
using BdvEngine.Three;
using static BdvEngine.Three.THREE;
using Math = BdvEngine.Three.JsMath;

ThreeApp.Run((scene, camera, renderer) =>
{
    renderer.toneMapping = NeutralToneMapping;
    scene.background = new Color(0x202228);
    camera.position.set(0, 1.6, 6.5); camera.lookAt(0, 0.6, 0);
    scene.add(new HemisphereLight(0xffffff, 0x404040, 1.2));
    var sun = new DirectionalLight(0xffffff, 2); sun.position.set(3, 5, 4); scene.add(sun);
    // 1. ShaderMaterial: uniforms + custom per-vertex attribute + varyings + built-in matrices
    var g1 = new SphereGeometry(0.8, 48, 32);
    var wave = new Float32Array(g1.attributes["position"].count);
    for (int i = 0; i < wave.length; i++) wave[i] = Math.sin(i * 0.37) * 0.5 + 0.5;
    g1.setAttribute("aWave", new BufferAttribute(wave, 1));
    var sm = new ShaderMaterial
    {
        uniforms = new { uTime = new { value = 1.3 }, uColorA = new { value = new Color(0xff3060) }, uColorB = new { value = new Color(0x30a0ff) }, uAmp = new { value = 0.08 } },
        vertexShader = """
            attribute float aWave;
            uniform float uTime; uniform float uAmp;
            varying float vWave; varying vec3 vNormal; varying vec2 vUv;
            void main() {
              vWave = aWave; vUv = uv; vNormal = normalize(normalMatrix * normal);
              vec3 p = position + normal * sin(position.y * 8.0 + uTime) * uAmp;
              gl_Position = projectionMatrix * modelViewMatrix * vec4(p, 1.0);
            }
            """,
        fragmentShader = """
            uniform vec3 uColorA; uniform vec3 uColorB;
            varying float vWave; varying vec3 vNormal; varying vec2 vUv;
            void main() {
              float l = 0.4 + 0.6 * max(dot(normalize(vNormal), normalize(vec3(0.3, 0.8, 0.5))), 0.0);
              vec3 c = mix(uColorA, uColorB, vWave) * l;
              c *= 0.75 + 0.25 * step(0.5, fract(vUv.x * 8.0));
              gl_FragColor = vec4(c, 1.0);
              #include <colorspace_fragment>
            }
            """,
    };
    var m1 = new Mesh(g1, sm); m1.position.set(-2.2, 0.9, 0); scene.add(m1);
    // 2. RawShaderMaterial (GLSL3, own declarations) + vertex colours
    var g2 = new BoxGeometry(1.2, 1.2, 1.2, 4, 4, 4);
    var pos = g2.attributes["position"];
    var cols = new Float32Array(pos.count * 3);
    for (int i = 0; i < pos.count; i++) { cols[i * 3] = pos.getX(i) + 0.5; cols[i * 3 + 1] = pos.getY(i) + 0.5; cols[i * 3 + 2] = pos.getZ(i) + 0.5; }
    g2.setAttribute("color", new BufferAttribute(cols, 3));
    var raw = new RawShaderMaterial
    {
        glslVersion = GLSL3,
        uniforms = new { uTint = new { value = new Vector3(1.0, 0.9, 0.8) } },
        vertexShader = """
            precision highp float;
            uniform mat4 modelViewMatrix; uniform mat4 projectionMatrix;
            in vec3 position; in vec3 color;
            out vec3 vColor;
            void main() { vColor = color; gl_Position = projectionMatrix * modelViewMatrix * vec4(position, 1.0); }
            """,
        fragmentShader = """
            precision highp float;
            uniform vec3 uTint;
            in vec3 vColor;
            out vec4 outColor;
            void main() { outColor = vec4(vColor * uTint, 1.0); }
            """,
    };
    var m2 = new Mesh(g2, raw); m2.position.set(0, 0.9, 0); m2.rotation.set(0.4, 0.7, 0); scene.add(m2);
    // 3. onBeforeCompile: vertex twist + custom uniform + fragment stripes on MeshStandardMaterial
    var std = new MeshStandardMaterial { color = 0x80ff80, roughness = 0.4 };
    std.onBeforeCompile = (shader, _) =>
    {
        shader.uniforms.uTwist = new { value = 1.4 };
        shader.vertexShader = "uniform float uTwist;\nvarying float vY;\n" + shader.vertexShader.replace("#include <begin_vertex>", """
            #include <begin_vertex>
            float a = position.y * uTwist;
            transformed.xz = mat2(cos(a), -sin(a), sin(a), cos(a)) * transformed.xz;
            vY = position.y;
            """);
        shader.fragmentShader = "varying float vY;\n" + shader.fragmentShader.replace("#include <color_fragment>", """
            #include <color_fragment>
            diffuseColor.rgb *= 0.6 + 0.4 * step(0.5, fract(vY * 5.0));
            """);
    };
    var m3 = new Mesh(new BoxGeometry(0.8, 1.6, 0.8, 2, 16, 2), std); m3.position.set(2.2, 0.9, 0); scene.add(m3);
    var floor = new Mesh(new PlaneGeometry(8, 4), new MeshStandardMaterial { color = 0x505055 }); floor.rotation.x = -Math.PI / 2; scene.add(floor);
});
