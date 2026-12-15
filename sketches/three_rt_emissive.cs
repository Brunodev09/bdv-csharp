#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// Lit + emissive under NeutralToneMapping straight to the window, with Delvehold's toon patch (alpha = emissive mask).
// Pairs with threejs-ref/pages/three_rt_emissive.js. --toon 0 skips the patch.
using BdvEngine.Three;
using static BdvEngine.Three.THREE;
using Math = BdvEngine.Three.JsMath;

ThreeApp.Run(app =>
{
    var renderer = app.renderer;
    if (!(app.@params.TryGetValue("toon", out var tv) && tv == "0"))
    {
        var C = ShaderChunk;
        const string line = "float dotNL = saturate( dot( geometryNormal, directLight.direction ) );";
        const string STEP = "float toonStepNL( float x ) { float b = 3.0; float y = x * b; float f = floor( y ); float t = smoothstep( 0.5 - 0.040 * b, 0.5 + 0.040 * b, fract( y ) ); return clamp( ( f + t ) / ( b - 0.6 ), 0.0, 1.0 ); }\n";
        foreach (var k in new[] { "lights_physical_pars_fragment", "lights_lambert_pars_fragment", "lights_phong_pars_fragment" }) C[k] = STEP + C[k].replace(line, "float dotNL = toonStepNL( saturate( dot( geometryNormal, directLight.direction ) ) );");
        C["lights_pars_begin"] = "#define DV_LIT 1\n" + C["lights_pars_begin"];
        C["opaque_fragment"] = C["opaque_fragment"].replace("gl_FragColor = vec4( outgoingLight, diffuseColor.a );", @"
#if defined( OPAQUE ) && defined( DV_LIT )
  float dvEmi = clamp( dot( totalEmissiveRadiance, vec3( 0.3, 0.55, 0.15 ) ) * 1.5, 0.0, 1.0 );
  gl_FragColor = vec4( outgoingLight, 1.0 - 0.5 * dvEmi );
#else
  gl_FragColor = vec4( outgoingLight, diffuseColor.a );
#endif");
    }
    renderer.toneMapping = NeutralToneMapping;
    renderer.shadowMap.enabled = true;
    var scene = new Scene();
    scene.background = new Color(0x1c1b21);
    var cam = new OrthographicCamera(-4, 4, 2.25, -2.25, 0.1, 50);
    cam.position.set(0, 6, 6); cam.lookAt(0, 0, 0);
    scene.add(new HemisphereLight(0xe2e4f0, 0x5e5446, 1.3));
    var sun = new DirectionalLight(0xfff0dc, 1.9); sun.position.set(-3.8, 8.6, 3.4); sun.castShadow = true; scene.add(sun);
    var floor = new Mesh(new PlaneGeometry(10, 10), new MeshStandardMaterial { color = 0x8b8475, roughness = 1 });
    floor.rotation.x = -Math.PI / 2; floor.receiveShadow = true; scene.add(floor);
    var specs = new (int e, double ei)[] { (0xff3020, 1.2), (0x40a0ff, 2.0), (0x000000, 0) };
    for (int i = 0; i < specs.Length; i++)
    {
        var m = new MeshStandardMaterial { color = 0xc08040, roughness = 0.95, emissive = specs[i].e, emissiveIntensity = specs[i].ei };
        var b = new Mesh(new BoxGeometry(1, 1, 1), m); b.position.set(-2.5 + i * 2.5, 0.5, 0); b.castShadow = b.receiveShadow = true; scene.add(b);
    }
    app.onFrame(_ => renderer.render(scene, cam), takesOverRendering: true);
});
