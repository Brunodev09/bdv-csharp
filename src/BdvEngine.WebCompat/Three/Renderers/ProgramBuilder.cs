using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace BdvEngine.Three.Renderers;

/// <summary>What is being drawn (selects the ShaderLib program and a few parameters).</summary>
internal enum DrawKind
{
    Mesh, Points, Line, Sprite, Batched
}

/// <summary>
/// Port of three's <c>WebGLPrograms.getParameters</c> + <c>WebGLProgram</c> prefix generation, retargeted to the
/// engine's GLSL 4.1 pipeline: attributes get the engine's fixed locations (position 0, normal 1, uv 2, colour 12,
/// skinIndex/skinWeight 3/4, instanceMatrix 5–8, instanceColor 13) and custom attributes engine-assigned ones; lights,
/// fog, tone mapping and output encoding are three's own chunks fed with three-style uniforms; shadows sample the
/// engine's sun shadow map; skinning uses the engine joint palette.
/// </summary>
internal sealed class ProgramParams
{
    public string? ShaderID;                // ShaderLib name, null for ShaderMaterial
    public bool IsRaw, IsShaderMaterial, Lights, Fog, FogExp2;
    public bool Map, Matcap, AoMap, LightMap, BumpMap, NormalMap, NormalMapObjectSpace, NormalMapTangentSpace, DisplacementMap, EmissiveMap;
    public bool MetalnessMap, RoughnessMap, AlphaMap, AlphaTest, AlphaHash, SpecularMap, GradientMap;
    public bool Clearcoat, ClearcoatMap, ClearcoatRoughnessMap, ClearcoatNormalMap, Iridescence, IridescenceMap, IridescenceThicknessMap;
    public bool Sheen, SheenColorMap, SheenRoughnessMap, SpecularColorMap, SpecularIntensityMap;
    public string MapUv = "uv", AoMapUv = "uv", LightMapUv = "uv", BumpMapUv = "uv", NormalMapUv = "uv", DisplacementMapUv = "uv", EmissiveMapUv = "uv",
        MetalnessMapUv = "uv", RoughnessMapUv = "uv", AlphaMapUv = "uv", SpecularMapUv = "uv", ClearcoatMapUv = "uv", ClearcoatNormalMapUv = "uv",
        ClearcoatRoughnessMapUv = "uv", IridescenceMapUv = "uv", IridescenceThicknessMapUv = "uv", SheenColorMapUv = "uv", SheenRoughnessMapUv = "uv",
        SpecularColorMapUv = "uv", SpecularIntensityMapUv = "uv";
    public bool VertexTangents, VertexNormals = true, VertexColors, VertexAlphas, VertexUv1s, PointsUvs, FlatShading, SizeAttenuation;
    public bool Dithering, PremultipliedAlpha, DoubleSided, FlipSided, Opaque;
    public int DepthPacking = -1;
    public int ToneMapping;
    public string OutputColorSpace = THREE.SRGBColorSpace;
    public int NumDir, NumPoint, NumSpot, NumHemi, NumDirShadows, NumClippingPlanes, NumClipIntersection;
    public int NumSun, NumSunShadows, NumPointShadows;
    public bool ShadowMapEnabled;
    public int ShadowMapType;
    // environment map (always a CubeUV PMREM here; EnvMapViaCubeUV = three would sample a cube map: Basic / Lambert / Phong
    // with their own envMap, read from the PMREM's sharpest level instead)
    public bool EnvMap, EnvMapViaCubeUV;
    // BatchedMesh (the instanced lane draws it with USE_BATCHING instead of USE_INSTANCING)
    public bool Batching, BatchingColor;
    public int EnvMapMode = THREE.CubeUVReflectionMapping, EnvMapCubeUVHeight, Combine = -1;
    public Dictionary<string, object?>? Defines;
    public string CustomKey = "";
    public string Key = "";

    private static string F(bool b) => b ? "1" : "0";

    public string ComputeKey(string? customVertex, string? customFragment)
    {
        var sb = new StringBuilder(256);
        if (ShaderID != null)
            sb.Append(ShaderID);
        else
        {
            sb.Append(customVertex?.GetHashCode()).Append('|').Append(customFragment?.GetHashCode());
        }
        if (Defines != null)
        foreach (var (k, v) in Defines)
            sb.Append('|').Append(k).Append('=').Append(v);
        if (!IsRaw)
        {
            sb.Append('|').Append(OutputColorSpace).Append(MapUv).Append(AlphaMapUv).Append(LightMapUv).Append(AoMapUv).Append(BumpMapUv).Append(NormalMapUv)
              .Append(DisplacementMapUv).Append(EmissiveMapUv).Append(MetalnessMapUv).Append(RoughnessMapUv).Append(SpecularMapUv)
              .Append('|').Append(FogExp2 ? 1 : 0).Append(SizeAttenuation ? 1 : 0)
              .Append('|').Append(NumDir).Append(',').Append(NumPoint).Append(',').Append(NumSpot).Append(',').Append(NumHemi).Append(',').Append(NumDirShadows).Append(',').Append(NumSun).Append(',').Append(NumSunShadows).Append(',').Append(NumPointShadows)
              .Append('|').Append(ShadowMapType).Append(ToneMapping).Append(',').Append(NumClippingPlanes).Append(',').Append(NumClipIntersection).Append(',').Append(DepthPacking)
              .Append('|').Append(F(Map)).Append(F(Matcap)).Append(F(AoMap)).Append(F(LightMap)).Append(F(BumpMap)).Append(F(NormalMap)).Append(F(NormalMapObjectSpace))
              .Append(F(NormalMapTangentSpace)).Append(F(DisplacementMap)).Append(F(EmissiveMap)).Append(F(MetalnessMap)).Append(F(RoughnessMap)).Append(F(AlphaMap))
              .Append(F(AlphaTest)).Append(F(AlphaHash)).Append(F(SpecularMap)).Append(F(GradientMap)).Append(F(Clearcoat)).Append(F(ClearcoatMap)).Append(F(ClearcoatRoughnessMap))
              .Append(F(ClearcoatNormalMap)).Append(F(Iridescence)).Append(F(IridescenceMap)).Append(F(IridescenceThicknessMap)).Append(F(Sheen)).Append(F(SheenColorMap))
              .Append(F(SheenRoughnessMap)).Append(F(SpecularColorMap)).Append(F(SpecularIntensityMap)).Append(F(VertexTangents)).Append(F(VertexNormals)).Append(F(VertexColors))
              .Append(F(VertexAlphas)).Append(F(VertexUv1s)).Append(F(PointsUvs)).Append(F(FlatShading)).Append(F(Dithering)).Append(F(PremultipliedAlpha))
              .Append(F(DoubleSided)).Append(F(FlipSided)).Append(F(Opaque)).Append(F(ShadowMapEnabled)).Append(F(Fog)).Append(F(Lights))
              .Append('|').Append(F(Batching)).Append(F(BatchingColor)).Append(F(EnvMap)).Append(F(EnvMapViaCubeUV)).Append(EnvMapMode).Append(',').Append(EnvMapCubeUVHeight).Append(',').Append(Combine);
        }
        sb.Append('|').Append(CustomKey);
        return Key = sb.ToString();
    }
}

internal static class ProgramBuilder
{
    public static string? ShaderIdFor(Material m) => m switch
    {
        ShaderMaterial => null,
        MeshPhysicalMaterial or MeshStandardMaterial => "meshphysical",
        MeshBasicMaterial => "meshbasic",
        MeshLambertMaterial => "meshlambert",
        MeshPhongMaterial => "meshphong",
        MeshToonMaterial => "meshtoon",
        MeshNormalMaterial => "meshnormal",
        MeshMatcapMaterial => "meshmatcap",
        MeshDepthMaterial => "depth",
        MeshDistanceMaterial => "distance",
        LineDashedMaterial => "linedashed",
        LineBasicMaterial => "meshbasic",
        PointsMaterial => "points",
        SpriteMaterial => "sprite",
        ShadowMaterial => "shadow",
        _ => "meshbasic",
    };

    private static string Channel(Texture t, ProgramParams p)
    {
        if (t.channel == 1)
        {
            p.VertexUv1s = true;
            return "uv1";
        }
        return "uv";
    }

    /// <summary>three's getParameters for one material on one kind of object.</summary>
    public static ProgramParams GetParameters(Material m, DrawKind kind, GeometryInfo g, ThreeFrame f)
    {
        var p = new ProgramParams { ShaderID = ShaderIdFor(m) };
        var sm = m as ShaderMaterial;
        p.IsShaderMaterial = sm != null;
        p.IsRaw = m is RawShaderMaterial;
        p.Defines = m.defines;
        p.Lights = sm != null ? sm.lights : m is not (MeshBasicMaterial or MeshNormalMaterial or MeshMatcapMaterial or MeshDepthMaterial or MeshDistanceMaterial or LineBasicMaterial or PointsMaterial or SpriteMaterial);
        bool isStd = m is MeshStandardMaterial;
        var phys = m as MeshPhysicalMaterial;

        p.Map = m.map != null;
        if (p.Map)
            p.MapUv = Channel(m.map!, p);
        p.Matcap = m.matcap != null;
        p.AoMap = m.aoMap != null;
        if (p.AoMap)
            p.AoMapUv = Channel(m.aoMap!, p);
        p.LightMap = m.lightMap != null;
        if (p.LightMap)
            p.LightMapUv = Channel(m.lightMap!, p);
        p.BumpMap = m.bumpMap != null && !m.wireframe;
        if (p.BumpMap)
            p.BumpMapUv = Channel(m.bumpMap!, p);
        p.NormalMap = m.normalMap != null;
        if (p.NormalMap)
            p.NormalMapUv = Channel(m.normalMap!, p);
        p.NormalMapObjectSpace = p.NormalMap && m.normalMapType == THREE.ObjectSpaceNormalMap;
        p.NormalMapTangentSpace = p.NormalMap && m.normalMapType == THREE.TangentSpaceNormalMap;
        p.DisplacementMap = m.displacementMap != null;
        if (p.DisplacementMap)
            p.DisplacementMapUv = Channel(m.displacementMap!, p);
        p.EmissiveMap = m.emissiveMap != null;
        if (p.EmissiveMap)
            p.EmissiveMapUv = Channel(m.emissiveMap!, p);
        p.MetalnessMap = isStd && m.metalnessMap != null;
        if (p.MetalnessMap)
            p.MetalnessMapUv = Channel(m.metalnessMap!, p);
        p.RoughnessMap = isStd && m.roughnessMap != null;
        if (p.RoughnessMap)
            p.RoughnessMapUv = Channel(m.roughnessMap!, p);
        p.AlphaMap = m.alphaMap != null;
        if (p.AlphaMap)
            p.AlphaMapUv = Channel(m.alphaMap!, p);
        p.SpecularMap = m.specularMap != null && m is (MeshBasicMaterial or MeshLambertMaterial or MeshPhongMaterial);
        if (p.SpecularMap)
            p.SpecularMapUv = Channel(m.specularMap!, p);
        p.GradientMap = m.gradientMap != null && m is MeshToonMaterial;
        p.AlphaTest = m.alphaTest > 0;
        p.AlphaHash = m.alphaHash;
        if (phys != null)
        {
            p.Clearcoat = phys.clearcoat > 0;
            p.ClearcoatMap = p.Clearcoat && phys.clearcoatMap != null;
            if (p.ClearcoatMap)
                p.ClearcoatMapUv = Channel(phys.clearcoatMap!, p);
            p.ClearcoatRoughnessMap = p.Clearcoat && phys.clearcoatRoughnessMap != null;
            if (p.ClearcoatRoughnessMap)
                p.ClearcoatRoughnessMapUv = Channel(phys.clearcoatRoughnessMap!, p);
            p.ClearcoatNormalMap = p.Clearcoat && phys.clearcoatNormalMap != null;
            if (p.ClearcoatNormalMap)
                p.ClearcoatNormalMapUv = Channel(phys.clearcoatNormalMap!, p);
            p.Iridescence = phys.iridescence > 0;
            p.IridescenceMap = p.Iridescence && phys.iridescenceMap != null;
            if (p.IridescenceMap)
                p.IridescenceMapUv = Channel(phys.iridescenceMap!, p);
            p.IridescenceThicknessMap = p.Iridescence && phys.iridescenceThicknessMap != null;
            if (p.IridescenceThicknessMap)
                p.IridescenceThicknessMapUv = Channel(phys.iridescenceThicknessMap!, p);
            p.Sheen = phys.sheen > 0;
            p.SheenColorMap = p.Sheen && phys.sheenColorMap != null;
            if (p.SheenColorMap)
                p.SheenColorMapUv = Channel(phys.sheenColorMap!, p);
            p.SheenRoughnessMap = p.Sheen && phys.sheenRoughnessMap != null;
            if (p.SheenRoughnessMap)
                p.SheenRoughnessMapUv = Channel(phys.sheenRoughnessMap!, p);
            p.SpecularColorMap = phys.specularColorMap != null;
            if (p.SpecularColorMap)
                p.SpecularColorMapUv = Channel(phys.specularColorMap!, p);
            p.SpecularIntensityMap = phys.specularIntensityMap != null;
            if (p.SpecularIntensityMap)
                p.SpecularIntensityMapUv = Channel(phys.specularIntensityMap!, p);
        }
        p.VertexTangents = g.HasTangents && p.NormalMap;
        p.VertexNormals = g.HasNormals;
        p.VertexColors = m.vertexColors;
        p.VertexAlphas = m.vertexColors && g.ColorItemSize == 4;
        p.Batching = kind == DrawKind.Batched;
        p.BatchingColor = p.Batching && g.BatchingColor;
        p.PointsUvs = kind == DrawKind.Points && g.HasUvs && (p.Map || p.AlphaMap);
        p.Fog = f.Fog != null && m.fog;
        p.FogExp2 = p.Fog && f.Fog is FogExp2;
        p.FlatShading = !m.wireframe && (m.flatShading || (!g.HasNormals && !p.NormalMap && m is (MeshLambertMaterial or MeshPhongMaterial or MeshStandardMaterial)));
        p.SizeAttenuation = m switch
        {
            PointsMaterial pm => pm.sizeAttenuation,
            SpriteMaterial spm => spm.sizeAttenuation,
            _ => false
        };
        p.Dithering = m.dithering;
        p.PremultipliedAlpha = m.premultipliedAlpha;
        p.DoubleSided = m.side == THREE.DoubleSide;
        p.FlipSided = m.side == THREE.BackSide;
        p.Opaque = !m.transparent && m.blending == THREE.NormalBlending && !m.alphaToCoverage;
        p.DepthPacking = m is MeshDepthMaterial md ? md.depthPacking : -1;
        p.ToneMapping = m.toneMapped && f.ToScreen ? f.ToneMapping : THREE.NoToneMapping;
        p.OutputColorSpace = f.ToScreen ? f.OutputColorSpace : THREE.LinearSRGBColorSpace;
        if (p.Lights)
        {
            p.NumDir = f.Dir.Count;
            p.NumPoint = f.Point.Count;
            p.NumSpot = f.Spot.Count;
            p.NumHemi = f.Hemi.Count;
            p.NumDirShadows = f.ShadowMapEnabled ? f.NumDirShadows : 0;
            p.NumSun = f.Sun.Count;
            p.NumSunShadows = f.ShadowMapEnabled ? f.SunShadows.Count : 0;
            p.NumPointShadows = f.ShadowMapEnabled ? f.PointShadows.Count : 0;
            p.ShadowMapEnabled = f.ShadowMapEnabled && p.NumDirShadows + p.NumSunShadows + p.NumPointShadows > 0;
            p.ShadowMapType = f.ShadowMapType;
        }
        // environment (three's getParameters: scene.environment for Standard / Lambert / Phong, PMREM unless Lambert / Phong
        // bring their own envMap)
        if (sm == null && m is MeshBasicMaterial or MeshLambertMaterial or MeshPhongMaterial or MeshStandardMaterial)
        {
            bool envUser = m is MeshStandardMaterial or MeshLambertMaterial or MeshPhongMaterial;
            bool usePMREM = m is MeshStandardMaterial || m.envMap == null;
            var src = m.envMap ?? (envUser ? f.EnvironmentSource : null);
            var env = m.envMap != null ? EnvMaps.Get(m.envMap) : envUser ? f.Environment : null;
            if (env != null && src != null)
            {
                p.EnvMap = true;
                p.EnvMapCubeUVHeight = env.height;
                bool srcCubeUV = src.mapping == THREE.CubeUVReflectionMapping;
                p.EnvMapViaCubeUV = !usePMREM && !srcCubeUV;
                p.EnvMapMode = p.EnvMapViaCubeUV && src.mapping is THREE.EquirectangularRefractionMapping or THREE.CubeRefractionMapping ? THREE.CubeRefractionMapping : THREE.CubeReflectionMapping;
                p.Combine = m is MeshBasicMaterial or MeshLambertMaterial or MeshPhongMaterial ? m.combine : -1;
            }
        }
        int clip = (sm == null || sm.clipping) ? (m.clippingPlanes?.Count ?? 0) + f.ClippingPlanes.Count : 0;
        p.NumClippingPlanes = clip;
        p.NumClipIntersection = m.clipIntersection ? (m.clippingPlanes?.Count ?? 0) : 0;
        p.CustomKey = m.customProgramCacheKey != null ? m.customProgramCacheKey() : (m.onBeforeCompile != null ? "obc" + m.onBeforeCompile.Method.MetadataToken + ":" + m.onBeforeCompile.Method.Module.Name : "");
        return p;
    }

    // ── engine overrides of three chunks ────────────────────────────────────────────────────────────

    private static readonly Dictionary<string, string> EngineChunks = new()
    {
        // Engine joint palette: palette[i] = (inverse mesh world) · boneWorld · boneInverse · bindMatrix (attached mode),
        // so bindMatrix / bindMatrixInverse are identity here.
        ["skinning_pars_vertex"] = @"
#ifdef USE_SKINNING
	#define bindMatrix mat4( 1.0 )
	#define bindMatrixInverse mat4( 1.0 )
	uniform mat4 u_joints[ 64 ];
	mat4 getBoneMatrix( const in float i ) { return u_joints[ int( clamp( i, 0.0, 63.0 ) ) ]; }
#endif
",
        // BatchedMesh: engine instanced draws per geometry — the batching matrix is the instance's world matrix (the
        // instanced lane's modelMatrix is identity), getIndirectIndex(gl_DrawID) is the instance id
        ["batching_pars_vertex"] = @"
#ifdef USE_BATCHING
	#define engine_DrawID 0
	mat4 getBatchingMatrix( const in float i ) { return engineBatchingMatrix; }
	float getIndirectIndex( const in int i ) { return batchId; }
#endif
#ifdef USE_BATCHING_COLOR
	vec4 getBatchingColor( const in float i ) { return engineBatchingColor; }
#endif
",
    };

    // Basic / Lambert / Phong with their own envMap: three samples a cube map (equirect → WebGLCubeRenderTarget); the engine
    // has no cube textures and samples the PMREM's sharpest level (CubeUV) in the same place instead.
    private const string EnvViaCubeUVPars = @"
#if defined( USE_ENVMAP ) && defined( ENGINE_ENVMAP_CUBE_VIA_UV ) && ! defined( ENVMAP_TYPE_CUBE_UV )
	#define ENVMAP_TYPE_CUBE_UV
	#include <cube_uv_reflection_fragment>
	#undef ENVMAP_TYPE_CUBE_UV
#endif
";
    private static string EnvViaCubeUVFragment(string chunk)
    {
        const string cube = "#ifdef ENVMAP_TYPE_CUBE\n\n\t\tvec4 envColor = textureCube( envMap, envMapRotation * reflectVec );";
        if (!chunk.Contains(cube))
            throw new InvalidOperationException("envmap_fragment: unexpected chunk text");
        return chunk.Replace(cube, "#if defined( ENVMAP_TYPE_CUBE ) || defined( ENGINE_ENVMAP_CUBE_VIA_UV )\n\n\t\t#ifdef ENGINE_ENVMAP_CUBE_VIA_UV\n\t\t\tvec4 envColor = textureCubeUV( envMap, envMapRotation * reflectVec, 0.0 );\n\t\t#else\n\t\t\tvec4 envColor = textureCube( envMap, envMapRotation * reflectVec );\n\t\t#endif");
    }

    private static readonly Regex IncludePattern = new(@"^[ \t]*#include +<([\w\d./]+)>", RegexOptions.Multiline | RegexOptions.Compiled);
    private static readonly Regex UnrollPattern = new(@"#pragma unroll_loop_start\s+for\s*\(\s*int\s+i\s*=\s*(\d+)\s*;\s*i\s*<\s*(\d+)\s*;\s*i\s*\+\+\s*\)\s*{([\s\S]+?)}\s+#pragma unroll_loop_end", RegexOptions.Compiled);
    private static readonly Regex IndexI = new(@"\[\s*i\s*\]", RegexOptions.Compiled);

    public static string ResolveIncludes(string s) => IncludePattern.Replace(s, m =>
    {
        string name = m.Groups[1].Value;
        if (EngineChunks.TryGetValue(name, out var eng))
            return ResolveIncludes(eng);
        if (name == "shadowmap_pars_fragment")
            return ResolveIncludes(ManualShadowCompare(ShaderChunkSource.Chunks[name]));
        if (name == "lights_physical_pars_fragment")
            return ResolveIncludes(DfgPatch(ShaderChunkSource.Chunks[name]));
        if (name == "packing" && Gfx.IsRhi)
            return ResolveIncludes(ModfFree(ShaderChunkSource.Chunks[name]));
        if (name == "envmap_common_pars_fragment")
            return ResolveIncludes(ShaderChunkSource.Chunks[name] + EnvViaCubeUVPars);
        if (name == "envmap_fragment")
            return ResolveIncludes(EnvViaCubeUVFragment(ShaderChunkSource.Chunks[name]));
        if (ShaderChunkSource.Chunks.TryGetValue(name, out var c))
            return ResolveIncludes(c);
        throw new InvalidOperationException("THREE.WebGLProgram: Can not resolve #include <" + name + ">");
    });

    // Shadow maps are plain depth textures sampled without a compare mode (the engine's sun shadow map; three-style
    // SunLight / PointLight maps — a depth texture is a sampler2D here on both backends): three r186's chunk with its hardware
    // comparisons made by hand — sampler2DShadow → sampler2D and each PCF tap `texture( map, vec3( uv, z ) )` a bilinear
    // 2x2 compare (= hardware PCF with LinearFilter: 5 Vogel taps rotated by interleaved gradient noise); the point light's
    // samplerCubeShadow is the 6-face depth atlas the renderer draws (3 x 2 tiles, cube face lookup by hand).
    private static readonly Regex ShadowTap2D = new(@"texture\( shadowMap, vec3\( (.+?), shadowCoord\.z \) \)", RegexOptions.Compiled);
    private static readonly Regex ShadowTapCube = new(@"texture\( shadowMap, vec4\( (.+?), dp \) \)", RegexOptions.Compiled);
    private const string ShadowCompareGlsl = @"
	float engineShadowCompare( sampler2D shadowMap, vec2 shadowMapSize, vec2 uv, float compare ) {
		vec2 p = uv * shadowMapSize - 0.5;
		vec2 f = fract( p );
		vec2 c = ( floor( p ) + 0.5 ) / shadowMapSize;
		vec2 t = 1.0 / shadowMapSize;
		float a = step( compare, texture( shadowMap, c ).r );
		float b = step( compare, texture( shadowMap, c + vec2( t.x, 0.0 ) ).r );
		float d = step( compare, texture( shadowMap, c + vec2( 0.0, t.y ) ).r );
		float e = step( compare, texture( shadowMap, c + t ).r );
		return mix( mix( a, b, f.x ), mix( d, e, f.x ), f.y );
	}
	// a direction's cube face (GL's major-axis rule) and its face uv, as a tile of the 3 x 2 point shadow atlas
	// (faces +X -X +Y / -Y +Z -Z, each tile one face of three's cube camera); the 2x2 compare stays inside the tile
	float engineCubeShadowCompare( sampler2D shadowMap, vec2 faceSize, vec3 dir, float compare ) {
		vec3 a = abs( dir );
		float ma; vec2 uv; float face;
		if ( a.x >= a.y && a.x >= a.z ) { ma = a.x; face = dir.x > 0.0 ? 0.0 : 1.0; uv = vec2( dir.x > 0.0 ? - dir.z : dir.z, - dir.y ); }
		else if ( a.y >= a.z ) { ma = a.y; face = dir.y > 0.0 ? 2.0 : 3.0; uv = vec2( dir.x, dir.y > 0.0 ? dir.z : - dir.z ); }
		else { ma = a.z; face = dir.z > 0.0 ? 4.0 : 5.0; uv = vec2( dir.z > 0.0 ? dir.x : - dir.x, - dir.y ); }
		uv = uv / ( 2.0 * ma ) + 0.5;   // GL's (s, t): t = 0 is the face's first row = its render's bottom row
		vec2 tile = vec2( mod( face, 3.0 ), floor( face / 3.0 ) );
		vec2 p = clamp( uv * faceSize - 0.5, vec2( 0.0 ), faceSize - 1.0 );
		vec2 f = fract( p );
		vec2 i0 = floor( p );
		vec2 i1 = min( i0 + 1.0, faceSize - 1.0 );
		vec2 atlas = faceSize * vec2( 3.0, 2.0 );
		vec2 o = tile * faceSize + 0.5;
		float s00 = step( compare, texture( shadowMap, ( o + i0 ) / atlas ).r );
		float s10 = step( compare, texture( shadowMap, ( o + vec2( i1.x, i0.y ) ) / atlas ).r );
		float s01 = step( compare, texture( shadowMap, ( o + vec2( i0.x, i1.y ) ) / atlas ).r );
		float s11 = step( compare, texture( shadowMap, ( o + i1 ) / atlas ).r );
		return mix( mix( s00, s10, f.x ), mix( s01, s11, f.x ), f.y );
	}
";
    internal static string ManualShadowCompare(string chunk)
    {
        string s = chunk.Replace("sampler2DShadow", "sampler2D").Replace("samplerCubeShadow", "sampler2D");
        s = ShadowTap2D.Replace(s, m => "engineShadowCompare( shadowMap, shadowMapSize, " + m.Groups[1].Value + ", shadowCoord.z )");
        s = ShadowTapCube.Replace(s, m => "engineCubeShadowCompare( shadowMap, shadowMapSize, " + m.Groups[1].Value + ", dp )");
        // the helpers right inside #ifdef USE_SHADOWMAP (before any getShadow)
        int at = s.IndexOf("#ifdef USE_SHADOWMAP", StringComparison.Ordinal);
        if (at < 0)
            return s;
        at = s.IndexOf('\n', at) + 1;
        return s[..at] + ShadowCompareGlsl + s[at..];
    }

    // [webgpu] modf( x, i ) (packDepthToRGBA / RGB / RG) does not translate there: the same values from trunc — the integer
    // part trunc( x ), the fraction x - trunc( x ) (exact in floating point, as modf's)
    private static readonly Regex ModfPattern = new(@"float (\w+) = modf\( (.+?), (\w+) \);", RegexOptions.Compiled);
    private static string ModfFree(string chunk) => ModfPattern.Replace(chunk, m =>
        $"float {m.Groups[1].Value}; {{ float bdvModfX = {m.Groups[2].Value}; {m.Groups[3].Value} = trunc( bdvModfX ); {m.Groups[1].Value} = bdvModfX - {m.Groups[3].Value}; }}");

    private static string UnrollLoops(string s) => UnrollPattern.Replace(s, m =>
    {
        int start = int.Parse(m.Groups[1].Value), end = int.Parse(m.Groups[2].Value);
        var sb = new StringBuilder();
        for (int i = start; i < end; i++)
            sb.Append(IndexI.Replace(m.Groups[3].Value, "[ " + i + " ]").Replace("UNROLLED_LOOP_INDEX", i.ToString(CultureInfo.InvariantCulture)));
        return sb.ToString();
    });

    private static string ReplaceLightNums(string s, ProgramParams p) => s
        .Replace("NUM_SUN_LIGHT_SHADOWS", p.NumSunShadows.ToString()).Replace("NUM_SUN_LIGHTS", p.NumSun.ToString())
        .Replace("NUM_DIR_LIGHT_SHADOWS", p.NumDirShadows.ToString()).Replace("NUM_DIR_LIGHTS", p.NumDir.ToString())
        .Replace("NUM_SPOT_LIGHT_SHADOWS_WITH_MAPS", "0").Replace("NUM_SPOT_LIGHT_SHADOWS", "0").Replace("NUM_SPOT_LIGHT_MAPS", "0").Replace("NUM_SPOT_LIGHT_COORDS", "0")
        .Replace("NUM_SPOT_LIGHTS", p.NumSpot.ToString())
        .Replace("NUM_RECT_AREA_LIGHTS", "0")
        .Replace("NUM_POINT_LIGHT_SHADOWS", p.NumPointShadows.ToString()).Replace("NUM_POINT_LIGHTS", p.NumPoint.ToString())
        .Replace("NUM_HEMI_LIGHTS", p.NumHemi.ToString())
        .Replace("UNION_CLIPPING_PLANES", (p.NumClippingPlanes - p.NumClipIntersection).ToString())
        .Replace("NUM_CLIPPING_PLANES", p.NumClippingPlanes.ToString());

    // ── DFG LUT (three r186 DFGLUTData, 16x16 RG16F) as a constant array with manual bilinear filtering ──

    private static string? _dfgGlsl;
    private static string DfgPatch(string chunk)
    {
        chunk = chunk.Replace("uniform sampler2D dfgLUT;", DfgGlsl());
        return Regex.Replace(chunk, @"texture2D\(\s*dfgLUT\s*,", "sampleDFG(");
    }
    /// <summary>The DFG LUT reads of the whole program, and its declaration when user code inlined the chunk's text (an
    /// onBeforeCompile replacing <c>#include &lt;lights_physical_pars_fragment&gt;</c> with
    /// <c>ShaderChunk.lights_physical_pars_fragment</c> + edits).</summary>
    internal static string PatchDfgCalls(string src)
    {
        if (src.Contains("uniform sampler2D dfgLUT;", StringComparison.Ordinal))
            src = src.Replace("uniform sampler2D dfgLUT;", DfgGlsl());
        return Regex.Replace(src, @"texture2D\(\s*dfgLUT\s*,", "sampleDFG(");
    }
    /// <summary>[webgpu] The LUT as RGBA float texels (16 × 16, row-major like <c>DFG_LUT</c>) for <see cref="DfgTextureName"/>.</summary>
    internal static float[] DfgTexels()
    {
        var f = new float[256 * 4];
        for (int i = 0; i < 256; i++)
        {
            f[i * 4] = (float)BitConverter.UInt16BitsToHalf(DfgData[i * 2]);
            f[i * 4 + 1] = (float)BitConverter.UInt16BitsToHalf(DfgData[i * 2 + 1]);
            f[i * 4 + 3] = 1f;
        }
        return f;
    }
    /// <summary>[webgpu] The DFG LUT sampler on the RHI backend (bound by <see cref="ProgramBinder"/>).</summary>
    internal const string DfgTextureName = "bdvDfgLut";

    private static string DfgGlsl()
    {
        if (_dfgGlsl != null)
            return _dfgGlsl;
        if (Gfx.IsRhi)
        {
            // [webgpu] a dynamically indexed constant array becomes a per-invocation copy of all 256 entries in SPIR-V / Metal
            // (glslang copies it into a function variable to index it): ~10x the fragment cost of the whole material. The same
            // entries as a 16 × 16 texture read with texelFetch give the same values and the same filtering maths.
            return _dfgGlsl = "uniform sampler2D " + DfgTextureName + @";
vec4 sampleDFG( vec2 uv ) {
	vec2 p = clamp( uv * 16.0 - 0.5, 0.0, 15.0 );
	vec2 i0 = floor( p ); vec2 f = p - i0;
	int ax = int( i0.x ), ay = int( i0.y ), bx = min( ax + 1, 15 ), by = min( ay + 1, 15 );
	vec2 v = mix( mix( texelFetch( " + DfgTextureName + @", ivec2( ax, ay ), 0 ).xy, texelFetch( " + DfgTextureName + @", ivec2( bx, ay ), 0 ).xy, f.x ),
	              mix( texelFetch( " + DfgTextureName + @", ivec2( ax, by ), 0 ).xy, texelFetch( " + DfgTextureName + @", ivec2( bx, by ), 0 ).xy, f.x ), f.y );
	return vec4( v, 0.0, 1.0 );
}
";
        }
        var sb = new StringBuilder("const vec2 DFG_LUT[ 256 ] = vec2[ 256 ](\n");
        for (int i = 0; i < 256; i++)
        {
            float x = (float)BitConverter.UInt16BitsToHalf(DfgData[i * 2]), y = (float)BitConverter.UInt16BitsToHalf(DfgData[i * 2 + 1]);
            sb.Append("vec2(").Append(x.ToString("R", CultureInfo.InvariantCulture)).Append(", ").Append(y.ToString("R", CultureInfo.InvariantCulture)).Append(i < 255 ? "),\n" : ")\n");
        }
        sb.Append(@");
vec4 sampleDFG( vec2 uv ) {
	vec2 p = clamp( uv * 16.0 - 0.5, 0.0, 15.0 );
	vec2 i0 = floor( p ); vec2 f = p - i0;
	int ax = int( i0.x ), ay = int( i0.y ), bx = min( ax + 1, 15 ), by = min( ay + 1, 15 );
	vec2 v = mix( mix( DFG_LUT[ ay * 16 + ax ], DFG_LUT[ ay * 16 + bx ], f.x ), mix( DFG_LUT[ by * 16 + ax ], DFG_LUT[ by * 16 + bx ], f.x ), f.y );
	return vec4( v, 0.0, 1.0 );
}
");
        return _dfgGlsl = sb.ToString();
    }

    // three r186 src/renderers/shaders/DFGLUTData.js (half floats: scale, bias)
    private static readonly ushort[] DfgData = {
        0x30b5, 0x3ad1, 0x314c, 0x3a4d, 0x33d2, 0x391c, 0x35ef, 0x3828, 0x37f3, 0x36a6, 0x38d1, 0x3539, 0x3979, 0x3410, 0x39f8, 0x3252, 0x3a53, 0x30f0, 0x3a94, 0x2fc9, 0x3abf, 0x2e35, 0x3ada, 0x2d05, 0x3ae8, 0x2c1f, 0x3aed, 0x2ae0, 0x3aea, 0x29d1, 0x3ae1, 0x28ff,
        0x3638, 0x38e4, 0x364a, 0x38ce, 0x3699, 0x385e, 0x374e, 0x372c, 0x3839, 0x35a4, 0x38dc, 0x3462, 0x396e, 0x32c4, 0x39de, 0x3134, 0x3a2b, 0x3003, 0x3a59, 0x2e3a, 0x3a6d, 0x2ce1, 0x3a6e, 0x2bba, 0x3a5f, 0x2a33, 0x3a49, 0x290a, 0x3a2d, 0x2826, 0x3a0a, 0x26e8,
        0x3894, 0x36d7, 0x3897, 0x36c9, 0x38a3, 0x3675, 0x38bc, 0x35ac, 0x38ee, 0x349c, 0x393e, 0x3332, 0x3997, 0x3186, 0x39e2, 0x3038, 0x3a13, 0x2e75, 0x3a29, 0x2cf5, 0x3a2d, 0x2bac, 0x3a21, 0x29ff, 0x3a04, 0x28bc, 0x39dc, 0x2790, 0x39ad, 0x261a, 0x3978, 0x24fa,
        0x39ac, 0x34a8, 0x39ac, 0x34a3, 0x39ae, 0x3480, 0x39ae, 0x3423, 0x39b1, 0x330e, 0x39c2, 0x31a9, 0x39e0, 0x3063, 0x39fc, 0x2eb5, 0x3a0c, 0x2d1d, 0x3a14, 0x2bcf, 0x3a07, 0x29ff, 0x39e9, 0x28a3, 0x39be, 0x273c, 0x3989, 0x25b3, 0x394a, 0x2488, 0x3907, 0x2345,
        0x3a77, 0x3223, 0x3a76, 0x321f, 0x3a73, 0x3204, 0x3a6a, 0x31b3, 0x3a58, 0x3114, 0x3a45, 0x303b, 0x3a34, 0x2eb6, 0x3a26, 0x2d31, 0x3a1e, 0x2bef, 0x3a0b, 0x2a0d, 0x39ec, 0x28a1, 0x39c0, 0x271b, 0x3987, 0x2580, 0x3944, 0x2449, 0x38fa, 0x22bd, 0x38ac, 0x2155,
        0x3b07, 0x2fca, 0x3b06, 0x2fca, 0x3b00, 0x2fb8, 0x3af4, 0x2f7c, 0x3adb, 0x2eea, 0x3ab4, 0x2e00, 0x3a85, 0x2cec, 0x3a5e, 0x2bc5, 0x3a36, 0x2a00, 0x3a0d, 0x2899, 0x39dc, 0x2707, 0x39a0, 0x2562, 0x395a, 0x2424, 0x390b, 0x2268, 0x38b7, 0x20fd, 0x385f, 0x1fd1,
        0x3b69, 0x2cb9, 0x3b68, 0x2cbb, 0x3b62, 0x2cbb, 0x3b56, 0x2cae, 0x3b3b, 0x2c78, 0x3b0d, 0x2c0a, 0x3acf, 0x2ae3, 0x3a92, 0x2998, 0x3a54, 0x2867, 0x3a17, 0x26d0, 0x39d3, 0x253c, 0x3989, 0x2402, 0x3935, 0x2226, 0x38dc, 0x20bd, 0x387d, 0x1f54, 0x381d, 0x1db3,
        0x3ba9, 0x296b, 0x3ba8, 0x296f, 0x3ba3, 0x297b, 0x3b98, 0x2987, 0x3b7f, 0x2976, 0x3b4e, 0x2927, 0x3b0e, 0x2895, 0x3ac2, 0x27b7, 0x3a73, 0x263b, 0x3a23, 0x24e7, 0x39d0, 0x239b, 0x3976, 0x21d9, 0x3917, 0x207e, 0x38b2, 0x1ee7, 0x384b, 0x1d53, 0x37c7, 0x1c1e,
        0x3bd2, 0x25cb, 0x3bd1, 0x25d3, 0x3bcd, 0x25f0, 0x3bc2, 0x261f, 0x3bad, 0x2645, 0x3b7d, 0x262d, 0x3b3e, 0x25c4, 0x3aec, 0x250f, 0x3a93, 0x243a, 0x3a32, 0x22ce, 0x39d0, 0x215b, 0x3969, 0x202a, 0x38fe, 0x1e6e, 0x388f, 0x1cf1, 0x381f, 0x1b9b, 0x3762, 0x19dd,
        0x3be9, 0x21ab, 0x3be9, 0x21b7, 0x3be5, 0x21e5, 0x3bdd, 0x2241, 0x3bc9, 0x22a7, 0x3ba0, 0x22ec, 0x3b62, 0x22cd, 0x3b0f, 0x2247, 0x3aae, 0x2175, 0x3a44, 0x2088, 0x39d4, 0x1f49, 0x3960, 0x1dbe, 0x38e9, 0x1c77, 0x3870, 0x1ae8, 0x37f1, 0x1953, 0x3708, 0x181b,
        0x3bf6, 0x1cea, 0x3bf6, 0x1cfb, 0x3bf3, 0x1d38, 0x3bec, 0x1dbd, 0x3bda, 0x1e7c, 0x3bb7, 0x1f25, 0x3b7d, 0x1f79, 0x3b2c, 0x1f4c, 0x3ac6, 0x1ea6, 0x3a55, 0x1dbb, 0x39da, 0x1ca0, 0x395b, 0x1b0a, 0x38dc, 0x1957, 0x385d, 0x17d6, 0x37c3, 0x1648, 0x36d0, 0x14d1,
        0x3bfc, 0x179e, 0x3bfb, 0x17b9, 0x3bf9, 0x1840, 0x3bf4, 0x1913, 0x3be4, 0x1a35, 0x3bc5, 0x1b33, 0x3b90, 0x1bc6, 0x3b44, 0x1bcb, 0x3ae1, 0x1b45, 0x3a6e, 0x1a52, 0x39ee, 0x191a, 0x3969, 0x17ab, 0x38e3, 0x15f4, 0x3860, 0x1468, 0x37bc, 0x1302, 0x36bc, 0x11c5,
        0x3bfe, 0x1371, 0x3bfe, 0x139c, 0x3bfc, 0x146f, 0x3bf7, 0x1597, 0x3be8, 0x16fa, 0x3bcb, 0x1823, 0x3b98, 0x18b8, 0x3b4d, 0x18e2, 0x3aec, 0x189e, 0x3a77, 0x17fd, 0x39f3, 0x16b5, 0x396b, 0x1541, 0x38e4, 0x13ac, 0x385d, 0x1213, 0x37b6, 0x10b2, 0x36ad, 0x0f2c,
        0x3bff, 0x101b, 0x3bff, 0x1039, 0x3bfc, 0x10c8, 0x3bf9, 0x1226, 0x3bea, 0x1428, 0x3bcf, 0x1584, 0x3b9f, 0x16c5, 0x3b54, 0x179a, 0x3af0, 0x17ce, 0x3a76, 0x1771, 0x39ea, 0x16a4, 0x3956, 0x15a7, 0x38bf, 0x14a7, 0x3829, 0x1379, 0x3735, 0x11ea, 0x362d, 0x10a1,
        0x3c00, 0x061b, 0x3c00, 0x066a, 0x3bfe, 0x081c, 0x3bfa, 0x0a4c, 0x3bed, 0x0d16, 0x3bd5, 0x0fb3, 0x3ba9, 0x114d, 0x3b63, 0x127c, 0x3b01, 0x132f, 0x3a85, 0x1344, 0x39f4, 0x12d2, 0x3957, 0x120d, 0x38b5, 0x1122, 0x3817, 0x103c, 0x3703, 0x0ed3, 0x35f0, 0x0d6d,
        0x3c00, 0x007a, 0x3c00, 0x0089, 0x3bfe, 0x011d, 0x3bfb, 0x027c, 0x3bf0, 0x04fa, 0x3bda, 0x0881, 0x3bb1, 0x0acd, 0x3b6f, 0x0c97, 0x3b10, 0x0d7b, 0x3a93, 0x0df1, 0x39fe, 0x0def, 0x3959, 0x0d8a, 0x38af, 0x0ce9, 0x3808, 0x0c31, 0x36d5, 0x0af0, 0x35b9, 0x09a3,
        0x3c00, 0x0000, 0x3c00, 0x0001, 0x3bff, 0x0015, 0x3bfb, 0x0059, 0x3bf2, 0x00fd, 0x3bdd, 0x01df, 0x3bb7, 0x031c, 0x3b79, 0x047c, 0x3b1d, 0x05d4, 0x3aa0, 0x06d5, 0x3a08, 0x075a, 0x395d, 0x075e, 0x38aa, 0x06f7, 0x37f4, 0x0648, 0x36ac, 0x0576, 0x3586, 0x049f,
    };

    // ── source generation ───────────────────────────────────────────────────────────────────────────

    private static readonly string[] VertexBuiltins = { "position", "normal", "uv", "color", "skinIndex", "skinWeight", "instanceMatrix", "instanceColor" };
    private static readonly HashSet<string> VertexBuiltinSet = new(VertexBuiltins);

    private static void D(StringBuilder sb, bool on, string define)
    {
        if (on)
            sb.Append("#define ").Append(define).Append('\n');
    }
    private static string Defines(Dictionary<string, object?>? defines)
    {
        if (defines == null || defines.Count == 0)
            return "";
        var sb = new StringBuilder();
        foreach (var (k, v) in defines)
        {
            if (v is bool b && !b)
                continue;
            string val = v switch
            {
                null => "",
                bool => "",
                double d => JsMath.NumberToString(d),
                float f2 => JsMath.NumberToString(f2),
                _ => Convert.ToString(v, CultureInfo.InvariantCulture) ?? ""
            };
            sb.Append("#define ").Append(k).Append(' ').Append(val).Append('\n');
        }
        return sb.ToString();
    }

    /// <summary>Complete GLSL 4.1 sources for one lane (0 static, 1 instanced, 2 skinned) plus the custom-attribute
    /// layout. <paramref name="vertexShader"/>/<paramref name="fragmentShader"/> are the (possibly onBeforeCompile-edited)
    /// unresolved sources.</summary>
    public static (string vs, string fs, AttributeLayout? layout) Build(ProgramParams p, string vertexShader, string fragmentShader, int lane, string shaderName, bool wideStatic = false, bool noInstanceColor = false)
    {
        // [batching] lanes 3 (objects) and 4 (InstancedMesh instances): the static / instanced program with its per-object
        // matrices (lane 3: modelMatrix, modelViewMatrix, normalMatrix) or per-instance data (lane 4: instanceMatrix,
        // instanceColor) read from the item buffer texture by each vertex's item index instead of uniforms / attributes
        bool batched = lane >= 3, batchedObjects = lane == 3, batchedBatching = lane == 5;
        if (batched)
            CheckBatchable(p, vertexShader, fragmentShader, lane);
        bool batching = (lane == 1 || lane == 5) && p.Batching && !p.IsRaw;
        bool instancing = (lane == 1 && !batching) || lane == 4, skinning = lane == 2;
        string vBody = UnrollLoops(ReplaceLightNums(ResolveIncludes(vertexShader), p));
        // BatchedMesh: the instance id is a per-instance attribute (the engine draws one instanced draw per geometry)
        if (p.Batching && !p.IsRaw)
            vBody = (batchedBatching ? "" : "attribute float engineBatchIdIn;\n") + vBody.Replace("gl_DrawID", "engine_DrawID");
        string fBody = UnrollLoops(ReplaceLightNums(ResolveIncludes(fragmentShader), p));
        fBody = PatchDfgCalls(fBody);

        var pv = new StringBuilder(4096);
        var pf = new StringBuilder(4096);
        string defs = Defines(p.Defines);
        List<(string Type, string Name)> customDecls;

        if (p.IsRaw)
        {
            // Raw: no three prefix; translate GLSL ES 1.0 / 3.0 to 4.1 and give three's attribute names their engine slots.
            bool glsl3 = Regex.IsMatch(vertexShader, @"^\s*#version\s+300\s+es", RegexOptions.Multiline) || p.Defines?.ContainsKey("__GLSL3") == true;
            vBody = StripVersionAndPrecision(vBody);
            fBody = StripVersionAndPrecision(fBody);
            (vBody, customDecls) = AttributeLayout.Extract(vBody, VertexBuiltinSet);
            vBody = BindBuiltinAttributeDecls(vBody);
            pv.Append("#version 410 core\n#define SHADER_NAME ").Append(shaderName).Append('\n').Append(defs);
            if (instancing)
                pv.Append(noInstanceColor ? "#define USE_INSTANCING\n" : "#define USE_INSTANCING\n#define USE_INSTANCING_COLOR\n");
            if (skinning)
                pv.Append("#define USE_SKINNING\n");
            if (!glsl3)
                pv.Append("#define attribute in\n#define varying out\n#define texture2D texture\n");
            pf.Append("#version 410 core\n#define SHADER_NAME ").Append(shaderName).Append('\n').Append(defs);
            if (!glsl3)
                pf.Append("#define varying in\nlayout(location = 0) out vec4 pc_fragColor;\n#define gl_FragColor pc_fragColor\n#define texture2D texture\n#define textureCube texture\n");
            if (instancing)
                pf.Append("#define USE_INSTANCING\n");
        }
        else
        {
            (vBody, customDecls) = AttributeLayout.Extract(vBody, VertexBuiltinSet);
            if (p.VertexUv1s && !customDecls.Exists(d => d.Name == "uv1"))
                customDecls.Insert(0, ("vec2", "uv1"));
            bool tangents = p.VertexTangents && !p.FlatShading;
            if (tangents && !customDecls.Exists(d => d.Name == "tangent"))
                customDecls.Insert(0, ("vec4", "tangent"));

            // ── vertex prefix ──
            pv.Append("#version 410 core\n#define attribute in\n#define varying out\n#define texture2D texture\n");
            pv.Append("precision highp float;\nprecision highp int;\n#define HIGH_PRECISION\n");
            pv.Append("#define SHADER_TYPE ").Append(p.ShaderID ?? "ShaderMaterial").Append("\n#define SHADER_NAME ").Append(shaderName).Append('\n');
            pv.Append(defs);
            D(pv, instancing, "USE_INSTANCING");
            D(pv, instancing && !noInstanceColor, "USE_INSTANCING_COLOR");
            D(pv, batching, "USE_BATCHING");
            D(pv, batching && p.BatchingColor, "USE_BATCHING_COLOR");
            D(pv, p.Fog, "USE_FOG");
            D(pv, p.FogExp2, "FOG_EXP2");
            D(pv, p.Map, "USE_MAP");
            D(pv, p.LightMap, "USE_LIGHTMAP");
            D(pv, p.AoMap, "USE_AOMAP");
            D(pv, p.BumpMap, "USE_BUMPMAP");
            D(pv, p.NormalMap, "USE_NORMALMAP");
            D(pv, p.NormalMapObjectSpace, "USE_NORMALMAP_OBJECTSPACE");
            D(pv, p.NormalMapTangentSpace, "USE_NORMALMAP_TANGENTSPACE");
            D(pv, p.DisplacementMap, "USE_DISPLACEMENTMAP");
            D(pv, p.EmissiveMap, "USE_EMISSIVEMAP");
            D(pv, p.ClearcoatMap, "USE_CLEARCOATMAP");
            D(pv, p.ClearcoatRoughnessMap, "USE_CLEARCOAT_ROUGHNESSMAP");
            D(pv, p.ClearcoatNormalMap, "USE_CLEARCOAT_NORMALMAP");
            D(pv, p.IridescenceMap, "USE_IRIDESCENCEMAP");
            D(pv, p.IridescenceThicknessMap, "USE_IRIDESCENCE_THICKNESSMAP");
            D(pv, p.SpecularMap, "USE_SPECULARMAP");
            D(pv, p.SpecularColorMap, "USE_SPECULAR_COLORMAP");
            D(pv, p.SpecularIntensityMap, "USE_SPECULAR_INTENSITYMAP");
            D(pv, p.RoughnessMap, "USE_ROUGHNESSMAP");
            D(pv, p.MetalnessMap, "USE_METALNESSMAP");
            D(pv, p.AlphaMap, "USE_ALPHAMAP");
            D(pv, p.AlphaHash, "USE_ALPHAHASH");
            D(pv, p.SheenColorMap, "USE_SHEEN_COLORMAP");
            D(pv, p.SheenRoughnessMap, "USE_SHEEN_ROUGHNESSMAP");
            if (p.Map)
                pv.Append("#define MAP_UV ").Append(p.MapUv).Append('\n');
            if (p.AlphaMap)
                pv.Append("#define ALPHAMAP_UV ").Append(p.AlphaMapUv).Append('\n');
            if (p.LightMap)
                pv.Append("#define LIGHTMAP_UV ").Append(p.LightMapUv).Append('\n');
            if (p.AoMap)
                pv.Append("#define AOMAP_UV ").Append(p.AoMapUv).Append('\n');
            if (p.EmissiveMap)
                pv.Append("#define EMISSIVEMAP_UV ").Append(p.EmissiveMapUv).Append('\n');
            if (p.BumpMap)
                pv.Append("#define BUMPMAP_UV ").Append(p.BumpMapUv).Append('\n');
            if (p.NormalMap)
                pv.Append("#define NORMALMAP_UV ").Append(p.NormalMapUv).Append('\n');
            if (p.DisplacementMap)
                pv.Append("#define DISPLACEMENTMAP_UV ").Append(p.DisplacementMapUv).Append('\n');
            if (p.MetalnessMap)
                pv.Append("#define METALNESSMAP_UV ").Append(p.MetalnessMapUv).Append('\n');
            if (p.RoughnessMap)
                pv.Append("#define ROUGHNESSMAP_UV ").Append(p.RoughnessMapUv).Append('\n');
            if (p.ClearcoatMap)
                pv.Append("#define CLEARCOATMAP_UV ").Append(p.ClearcoatMapUv).Append('\n');
            if (p.ClearcoatNormalMap)
                pv.Append("#define CLEARCOAT_NORMALMAP_UV ").Append(p.ClearcoatNormalMapUv).Append('\n');
            if (p.ClearcoatRoughnessMap)
                pv.Append("#define CLEARCOAT_ROUGHNESSMAP_UV ").Append(p.ClearcoatRoughnessMapUv).Append('\n');
            if (p.IridescenceMap)
                pv.Append("#define IRIDESCENCEMAP_UV ").Append(p.IridescenceMapUv).Append('\n');
            if (p.IridescenceThicknessMap)
                pv.Append("#define IRIDESCENCE_THICKNESSMAP_UV ").Append(p.IridescenceThicknessMapUv).Append('\n');
            if (p.SheenColorMap)
                pv.Append("#define SHEEN_COLORMAP_UV ").Append(p.SheenColorMapUv).Append('\n');
            if (p.SheenRoughnessMap)
                pv.Append("#define SHEEN_ROUGHNESSMAP_UV ").Append(p.SheenRoughnessMapUv).Append('\n');
            if (p.SpecularMap)
                pv.Append("#define SPECULARMAP_UV ").Append(p.SpecularMapUv).Append('\n');
            if (p.SpecularColorMap)
                pv.Append("#define SPECULAR_COLORMAP_UV ").Append(p.SpecularColorMapUv).Append('\n');
            if (p.SpecularIntensityMap)
                pv.Append("#define SPECULAR_INTENSITYMAP_UV ").Append(p.SpecularIntensityMapUv).Append('\n');
            D(pv, tangents, "USE_TANGENT");
            D(pv, p.VertexNormals, "HAS_NORMAL");
            D(pv, p.VertexColors, "USE_COLOR");
            D(pv, p.VertexAlphas, "USE_COLOR_ALPHA");
            D(pv, p.VertexUv1s, "USE_UV1");
            D(pv, p.PointsUvs, "USE_POINTS_UV");
            D(pv, p.FlatShading, "FLAT_SHADED");
            D(pv, skinning, "USE_SKINNING");
            D(pv, p.DoubleSided, "DOUBLE_SIDED");
            D(pv, p.FlipSided, "FLIP_SIDED");
            D(pv, p.ShadowMapEnabled, "USE_SHADOWMAP");
            if (p.ShadowMapEnabled)
                pv.Append("#define ").Append(ShadowTypeDefine(p.ShadowMapType)).Append('\n');
            D(pv, p.SizeAttenuation, "USE_SIZEATTENUATION");
            if (p.EnvMap)
                pv.Append("#define USE_ENVMAP\n#define ").Append(EnvModeDefine(p)).Append('\n');
            pv.Append(@"uniform mat4 modelMatrix;
uniform mat4 modelViewMatrix;
uniform mat4 projectionMatrix;
uniform mat4 viewMatrix;
uniform mat3 normalMatrix;
uniform vec3 cameraPosition;
uniform bool isOrthographic;
#ifdef USE_INSTANCING
	layout(location = 5) in mat4 instanceMatrix;
#else
	#define instanceMatrix mat4( 1.0 )
#endif
#ifdef USE_INSTANCING_COLOR
	layout(location = 13) in vec3 instanceColor;
#else
	#define instanceColor vec3( 1.0 )
#endif
#ifdef USE_BATCHING
	layout(location = 5) in mat4 engineBatchingMatrix;
	#ifdef USE_BATCHING_COLOR
		layout(location = 13) in vec4 engineBatchingColor;
	#endif
#endif
layout(location = 0) in vec3 position;
layout(location = 1) in vec3 normal;
layout(location = 2) in vec2 uv;
#if defined( USE_COLOR_ALPHA )
	layout(location = 12) in vec4 color;
#elif defined( USE_COLOR )
	layout(location = 12) in vec3 color;
#endif
#ifdef USE_SKINNING
	layout(location = 3) in vec4 skinIndex;
	layout(location = 4) in vec4 skinWeight;
#endif
");

            // ── fragment prefix ──
            pf.Append("#version 410 core\n#define varying in\nlayout(location = 0) out highp vec4 pc_fragColor;\n#define gl_FragColor pc_fragColor\n#define gl_FragDepthEXT gl_FragDepth\n");
            pf.Append("#define texture2D texture\n#define textureCube texture\n#define texture2DProj textureProj\n#define texture2DLodEXT textureLod\n#define texture2DProjLodEXT textureProjLod\n#define textureCubeLodEXT textureLod\n#define texture2DGradEXT textureGrad\n#define texture2DProjGradEXT textureProjGrad\n#define textureCubeGradEXT textureGrad\n");
            pf.Append("precision highp float;\nprecision highp int;\n#define HIGH_PRECISION\n");
            pf.Append("#define SHADER_TYPE ").Append(p.ShaderID ?? "ShaderMaterial").Append("\n#define SHADER_NAME ").Append(shaderName).Append('\n');
            pf.Append(defs);
            D(pf, instancing, "USE_INSTANCING");
            D(pf, p.Fog, "USE_FOG");
            D(pf, p.FogExp2, "FOG_EXP2");
            D(pf, p.Map, "USE_MAP");
            D(pf, p.Matcap, "USE_MATCAP");
            D(pf, p.LightMap, "USE_LIGHTMAP");
            D(pf, p.AoMap, "USE_AOMAP");
            D(pf, p.BumpMap, "USE_BUMPMAP");
            D(pf, p.NormalMap, "USE_NORMALMAP");
            D(pf, p.NormalMapObjectSpace, "USE_NORMALMAP_OBJECTSPACE");
            D(pf, p.NormalMapTangentSpace, "USE_NORMALMAP_TANGENTSPACE");
            D(pf, p.EmissiveMap, "USE_EMISSIVEMAP");
            D(pf, p.Clearcoat, "USE_CLEARCOAT");
            D(pf, p.ClearcoatMap, "USE_CLEARCOATMAP");
            D(pf, p.ClearcoatRoughnessMap, "USE_CLEARCOAT_ROUGHNESSMAP");
            D(pf, p.ClearcoatNormalMap, "USE_CLEARCOAT_NORMALMAP");
            D(pf, p.Iridescence, "USE_IRIDESCENCE");
            D(pf, p.IridescenceMap, "USE_IRIDESCENCEMAP");
            D(pf, p.IridescenceThicknessMap, "USE_IRIDESCENCE_THICKNESSMAP");
            D(pf, p.SpecularMap, "USE_SPECULARMAP");
            D(pf, p.SpecularColorMap, "USE_SPECULAR_COLORMAP");
            D(pf, p.SpecularIntensityMap, "USE_SPECULAR_INTENSITYMAP");
            D(pf, p.RoughnessMap, "USE_ROUGHNESSMAP");
            D(pf, p.MetalnessMap, "USE_METALNESSMAP");
            D(pf, p.AlphaMap, "USE_ALPHAMAP");
            D(pf, p.AlphaTest, "USE_ALPHATEST");
            D(pf, p.AlphaHash, "USE_ALPHAHASH");
            D(pf, p.Sheen, "USE_SHEEN");
            D(pf, p.SheenColorMap, "USE_SHEEN_COLORMAP");
            D(pf, p.SheenRoughnessMap, "USE_SHEEN_ROUGHNESSMAP");
            D(pf, tangents, "USE_TANGENT");
            D(pf, p.VertexColors || instancing && !noInstanceColor, "USE_COLOR");
            D(pf, p.VertexAlphas || (batching && p.BatchingColor), "USE_COLOR_ALPHA");
            D(pf, p.VertexUv1s, "USE_UV1");
            D(pf, p.PointsUvs, "USE_POINTS_UV");
            D(pf, p.GradientMap, "USE_GRADIENTMAP");
            D(pf, p.FlatShading, "FLAT_SHADED");
            D(pf, p.DoubleSided, "DOUBLE_SIDED");
            D(pf, p.FlipSided, "FLIP_SIDED");
            D(pf, p.ShadowMapEnabled, "USE_SHADOWMAP");
            if (p.ShadowMapEnabled)
                pf.Append("#define ").Append(ShadowTypeDefine(p.ShadowMapType)).Append('\n');
            D(pf, p.PremultipliedAlpha, "PREMULTIPLIED_ALPHA");
            if (p.EnvMap)
            {
                pf.Append("#define USE_ENVMAP\n#define ").Append(p.EnvMapViaCubeUV ? "ENGINE_ENVMAP_CUBE_VIA_UV" : "ENVMAP_TYPE_CUBE_UV").Append('\n');
                pf.Append("#define ").Append(EnvModeDefine(p)).Append('\n');
                pf.Append("#define ").Append(p.Combine switch
                {
                    THREE.MultiplyOperation => "ENVMAP_BLENDING_MULTIPLY",
                    THREE.MixOperation => "ENVMAP_BLENDING_MIX",
                    THREE.AddOperation => "ENVMAP_BLENDING_ADD",
                    _ => "ENVMAP_BLENDING_NONE"
                }).Append('\n');
                if (p.EnvMapCubeUVHeight > 0)
                {
                    // three's generateCubeUVSize
                    double maxMip = Math.Log2(p.EnvMapCubeUVHeight) - 2;
                    double texelHeight = 1.0 / p.EnvMapCubeUVHeight;
                    double texelWidth = 1.0 / (3 * Math.Max(Math.Pow(2, maxMip), 7 * 16));
                    pf.Append("#define CUBEUV_TEXEL_WIDTH ").Append(JsMath.NumberToString(texelWidth)).Append('\n');
                    pf.Append("#define CUBEUV_TEXEL_HEIGHT ").Append(JsMath.NumberToString(texelHeight)).Append('\n');
                    pf.Append("#define CUBEUV_MAX_MIP ").Append(JsMath.NumberToString(maxMip)).Append(".0\n");
                }
            }
            pf.Append("uniform mat4 viewMatrix;\nuniform vec3 cameraPosition;\nuniform bool isOrthographic;\n");
            if (p.ToneMapping != THREE.NoToneMapping)
            {
                pf.Append("#define TONE_MAPPING\n").Append(ShaderChunkSource.Chunks["tonemapping_pars_fragment"]).Append('\n');
                pf.Append("vec3 toneMapping( vec3 color ) { return ").Append(ToneMappingName(p.ToneMapping)).Append("ToneMapping( color ); }\n");
            }
            D(pf, p.Dithering, "DITHERING");
            D(pf, p.Opaque, "OPAQUE");
            pf.Append(ShaderChunkSource.Chunks["colorspace_pars_fragment"]).Append('\n');
            pf.Append(p.OutputColorSpace == THREE.SRGBColorSpace
                ? "vec4 linearToOutputTexel( vec4 value ) {\n\treturn sRGBTransferOETF( vec4( value.rgb * mat3( 1.0000, 0.0000, 0.0000, 0.0000, 1.0000, 0.0000, 0.0000, 0.0000, 1.0000 ), value.a ) );\n}\n"
                : "vec4 linearToOutputTexel( vec4 value ) {\n\treturn LinearTransferOETF( vec4( value.rgb * mat3( 1.0000, 0.0000, 0.0000, 0.0000, 1.0000, 0.0000, 0.0000, 0.0000, 1.0000 ), value.a ) );\n}\n");
            pf.Append("float luminance( const in vec3 rgb ) {\n\tconst vec3 weights = vec3( 0.2126, 0.7152, 0.0722 );\n\treturn dot( weights, rgb );\n}\n");
            if (p.DepthPacking >= 0)
                pf.Append("#define DEPTH_PACKING ").Append(p.DepthPacking).Append('\n');
        }

        // FLIP_SIDED: the engine material's Side = Back culls front faces (no discard needed).

        if (batched)
        {
            string head = pv.ToString();
            if (batchedBatching)
            {
                head = head.Replace("layout(location = 5) in mat4 engineBatchingMatrix;", "mat4 engineBatchingMatrix;")
                           .Replace("layout(location = 13) in vec4 engineBatchingColor;", "vec4 engineBatchingColor;");
                if (head.Contains("in mat4 engineBatchingMatrix;"))
                    throw new NotSupportedException("prefix");
                head += BatchedBatchingLoader;
            }
            else if (batchedObjects)
            {
                head = head.Replace("uniform mat4 modelMatrix;\nuniform mat4 modelViewMatrix;\n", "mat4 modelMatrix;\nmat4 modelViewMatrix;\n")
                           .Replace("uniform mat3 normalMatrix;\n", "mat3 normalMatrix;\n");
                if (head.Contains("uniform mat4 modelMatrix;") || head.Contains("uniform mat3 normalMatrix;"))
                    throw new NotSupportedException("prefix");
                head += BatchedObjectLoader;
            }
            else
            {
                head = head.Replace("layout(location = 5) in mat4 instanceMatrix;", "mat4 instanceMatrix;")
                           .Replace("layout(location = 13) in vec3 instanceColor;", "vec3 instanceColor;");
                if (head.Contains("in mat4 instanceMatrix;"))
                    throw new NotSupportedException("prefix");
                head += BatchedInstanceLoader;
            }
            pv.Clear().Append(head);
            vBody = InjectAtMainStart(vBody, "\tbdvLoadItem();");
            if (!vBody.Contains("bdvLoadItem();"))
                throw new NotSupportedException("no main()");
        }

        if (batching && lane == 1)
        {
            // BatchedMesh one-by-one: the per-instance inputs are copied into globals at the start of main(), the same code
            // shape as the automatic-batch variant (lane 5), which loads the same globals from the item buffer — so both
            // compile to the same arithmetic and draw identical pixels
            string head = pv.ToString()
                .Replace("layout(location = 5) in mat4 engineBatchingMatrix;", "layout(location = 5) in mat4 engineBatchingMatrixIn;\n\tmat4 engineBatchingMatrix;")
                .Replace("layout(location = 13) in vec4 engineBatchingColor;", "layout(location = 13) in vec4 engineBatchingColorIn;\n\t\tvec4 engineBatchingColor;");
            head += "float batchId;\n";
            pv.Clear().Append(head);
            // (after the custom attribute declarations, which follow the prefix)
            vBody = "void bdvLoadItem() {\n\tengineBatchingMatrix = engineBatchingMatrixIn;\n\tbatchId = engineBatchIdIn;\n#ifdef USE_BATCHING_COLOR\n\tengineBatchingColor = engineBatchingColorIn;\n#endif\n}\n"
                    + InjectAtMainStart(vBody, "\tbdvLoadItem();");
        }

        // three's instanced lane reads only instanceMatrix (5–8) and instanceColor (13): the engine's instance normal-matrix
        // slots 9–11 are free for custom attributes (and 12 without vertex colours), as in WebGL where three's InstancedMesh
        // takes 4 slots — e.g. a rig with 3 vertex + 4 instance attributes on a MeshPhysicalMaterial
        var layout = batched ? AttributeLayout.AssignPool(customDecls, AttributeLayout.PoolBatched)
                   : lane == 1 ? AttributeLayout.AssignPool(customDecls, InstancedPool(!p.IsRaw && !(p.VertexColors || p.VertexAlphas), noInstanceColor))
                   : AttributeLayout.Assign(customDecls, lane, wideStatic);
        string vs = pv.ToString() + (layout?.Declarations() ?? "") + vBody;
        string fs = pf.ToString() + AliasFragOutput(pf, fBody);
        return (vs, fs, layout);
    }

    private static int[] InstancedPool(bool noVertexColor, bool noInstanceColor)
    {
        if (!noInstanceColor)
            return noVertexColor ? AttributeLayout.PoolInstancedThreeNoColor : AttributeLayout.PoolInstancedThree;
        var l = new List<int>(AttributeLayout.PoolInstancedThree);
        if (noVertexColor)
            l.Add(12);
        l.Add(13);
        return l.ToArray();
    }

    // ── [mrt] WebGL 2's draw-buffer rule ──
    private static readonly Regex AnyOutDecl = new(@"(?<![\w.])(?:layout\s*\(\s*location\s*=\s*(\d+)\s*\)\s*)?out\s+(?:(?:highp|mediump|lowp)\s+)?(?:[iu]?vec[234]|float|int|uint)\s+(\w+)\s*(?:\[\s*(\d+)\s*\])?\s*;", RegexOptions.Compiled);
    private static readonly Regex Comments = new(@"/\*.*?\*/|//[^\n]*", RegexOptions.Compiled | RegexOptions.Singleline);

    /// <summary>[mrt] The colour locations a three program's fragment stage statically writes (bit i = location i), as WebGL 2
    /// (ANGLE) counts them for its draw-buffer rule: a draw into a framebuffer with an enabled draw buffer the program has no
    /// active output for is rejected (GL_INVALID_OPERATION "Active draw buffers with missing fragment shader outputs") and
    /// draws nothing. Built-in materials write location 0; a ShaderMaterial writes 0 when it uses gl_FragColor (or an
    /// <c>#include</c>, whose chunks do), and location i when its <c>layout(location = i) out</c> output is used. Conservative:
    /// anything it cannot read counts as written (0xFF).</summary>
    internal static int ActiveOutputMask(ProgramParams p, string? fragmentShader)
    {
        if (p.ShaderID != null || !p.IsShaderMaterial && !p.IsRaw)
            return 1;
        if (string.IsNullOrEmpty(fragmentShader))
            return 0xFF;
        string src = Comments.Replace(fragmentShader, " ");
        if (src.Contains("gl_FragData", StringComparison.Ordinal))
            return 0xFF;
        int mask = 0;
        var decls = AnyOutDecl.Matches(src);
        bool glsl3 = Regex.IsMatch(src, @"^\s*#version\s+300\s+es", RegexOptions.Multiline) || p.Defines?.ContainsKey("__GLSL3") == true;
        // the prefix's pc_fragColor (every non-raw program; raw GLSL 1 programs): location 0 when gl_FragColor is written
        bool prefixOut = !p.IsRaw || !glsl3;
        // (macros may hide the write: #define / material defines count as writing it)
        if (prefixOut && (Regex.IsMatch(src, @"\b(gl_FragColor|pc_fragColor)\b") || src.Contains("#include", StringComparison.Ordinal)
                          || src.Contains("#define", StringComparison.Ordinal) || p.Defines is { Count: > 0 }))
            mask |= 1;
        string rest = AnyOutDecl.Replace(src, " ");
        int unlocated = 0;
        foreach (Match d in decls)
        if (!d.Groups[1].Success)
            unlocated++;
        foreach (Match d in decls)
        {
            string name = d.Groups[2].Value;
            int loc = d.Groups[1].Success ? int.Parse(d.Groups[1].Value, CultureInfo.InvariantCulture) : unlocated == 1 ? 0 : -1;
            int n = d.Groups[3].Success ? Math.Max(1, int.Parse(d.Groups[3].Value, CultureInfo.InvariantCulture)) : 1;
            if (loc < 0)
                return 0xFF;   // several outputs without locations: GL assigns them; not modelled
            if (!Regex.IsMatch(rest, @"\b" + Regex.Escape(name) + @"\b"))
                continue;   // declared, never used: inactive
            for (int k = 0; k < n && loc + k < 8; k++)
                mask |= 1 << (loc + k);
        }
        return mask;
    }

    private static readonly Regex FragOutDecl = new(@"(?<![\w.])(?:layout\s*\([^)]*\)\s*)?out\s+(?:(?:highp|mediump|lowp)\s+)?vec4\s+(\w+)\s*;", RegexOptions.Compiled);
    /// <summary>[webgpu] A GLSL 3 fragment shader (three's GLSL3 ShaderMaterial / RawShaderMaterial without a #version line)
    /// declaring its own colour output next to the prefix's <c>pc_fragColor</c>: GL links the one that is written to location
    /// 0, the WebGPU translator gives each output its own location (the user's lands on 1, which has no attachment). The
    /// user's output becomes an alias of <c>pc_fragColor</c> — the same pixels on GL, location 0 on WebGPU.
    /// [mrt] With several outputs (three's multiple render targets: <c>layout(location = 0) out vec4 gColor;
    /// layout(location = 1) out vec4 gNormal;</c>) the one at location 0 becomes the alias (two declarations at location 0
    /// would not link) and the others keep their locations; GLSL1-style shaders that write <c>gl_FragColor</c> and declare only
    /// <c>layout(location = 1..)</c> outputs (the game pattern) are unchanged.</summary>
    private static string AliasFragOutput(StringBuilder prefix, string fBody)
    {
        if (!fBody.Contains("out", StringComparison.Ordinal) || prefix.ToString().IndexOf("vec4 pc_fragColor;", StringComparison.Ordinal) < 0)
            return fBody;
        var ms = FragOutDecl.Matches(fBody);
        Match? m = null;
        if (ms.Count == 1)
        {
            if (ms[0].Groups[1].Value == "pc_fragColor")
                return fBody;
            m = ms[0];
            if (Regex.IsMatch(m.Value, @"location\s*=\s*[1-9]"))
                return fBody;   // an explicit other attachment: not the colour output
        }
        else
            foreach (Match c in ms)
                if (c.Groups[1].Value != "pc_fragColor" && Regex.IsMatch(c.Value, @"location\s*=\s*0\s*\)"))
                {
                    m = c;
                    break;
                }
        if (m == null)
            return fBody;
        return fBody[..m.Index] + "\n#define " + m.Groups[1].Value + " pc_fragColor\n" + fBody[(m.Index + m.Length)..];
    }

    /// <summary>[batching] Lane 3's item: modelMatrix (texels 0–3), modelViewMatrix (4–7), normalMatrix columns (8–10).</summary>
    private const string BatchedObjectLoader = @"layout(location = 14) in float bdvItem;
uniform highp samplerBuffer bdvItems;
void bdvLoadItem() {
	int b = int( bdvItem ) * 11;
	modelMatrix = mat4( texelFetch( bdvItems, b ), texelFetch( bdvItems, b + 1 ), texelFetch( bdvItems, b + 2 ), texelFetch( bdvItems, b + 3 ) );
	modelViewMatrix = mat4( texelFetch( bdvItems, b + 4 ), texelFetch( bdvItems, b + 5 ), texelFetch( bdvItems, b + 6 ), texelFetch( bdvItems, b + 7 ) );
	normalMatrix = mat3( texelFetch( bdvItems, b + 8 ).xyz, texelFetch( bdvItems, b + 9 ).xyz, texelFetch( bdvItems, b + 10 ).xyz );
}
";
    /// <summary>[batching] Lane 4's item: instanceMatrix (texels 0–3), instanceColor (4).</summary>
    private const string BatchedInstanceLoader = @"layout(location = 14) in float bdvItem;
uniform highp samplerBuffer bdvItems;
void bdvLoadItem() {
	int b = int( bdvItem ) * 5;
	instanceMatrix = mat4( texelFetch( bdvItems, b ), texelFetch( bdvItems, b + 1 ), texelFetch( bdvItems, b + 2 ), texelFetch( bdvItems, b + 3 ) );
	instanceColor = texelFetch( bdvItems, b + 4 ).xyz;
}
";
    /// <summary>[batching] Lane 5's item (BatchedMesh instances): batchingMatrix (texels 0–3), batchId (4.x), colour (5).</summary>
    private const string BatchedBatchingLoader = @"layout(location = 14) in float bdvItem;
uniform highp samplerBuffer bdvItems;
float batchId;
#ifndef USE_BATCHING_COLOR
	vec4 engineBatchingColor;
#endif
void bdvLoadItem() {
	int b = int( bdvItem ) * 6;
	engineBatchingMatrix = mat4( texelFetch( bdvItems, b ), texelFetch( bdvItems, b + 1 ), texelFetch( bdvItems, b + 2 ), texelFetch( bdvItems, b + 3 ) );
	batchId = texelFetch( bdvItems, b + 4 ).x;
	engineBatchingColor = texelFetch( bdvItems, b + 5 );
}
";
    private static readonly Regex DerivativeUse = new(@"\b(dFdx|dFdy|fwidth|texture|texture2D|textureCube|textureProj|texture2DProj|gl_PrimitiveID)\s*\(|\bgl_PrimitiveID\b", RegexOptions.Compiled);

    /// <summary>[batching] True when the program's fragment stage provably reads no screen-space derivatives (no implicit-LOD
    /// texture sampling, no dFdx / fwidth, no gl_PrimitiveID): only such programs may draw several objects as ONE draw call.
    /// Apple GPUs can pack fragments of different triangles of one draw call into the same 2×2 quad, so derivatives along
    /// the shared edges of two objects differ from drawing them in two calls; programs that use derivatives keep one
    /// sub-draw per object (a multi-draw), which draws exactly like the one-by-one calls.</summary>
    internal static DerivativeUse_ DerivativeFree(ProgramParams p, string fragmentShader)
    {
        if (p.IsRaw || p.Map || p.Matcap || p.AoMap || p.LightMap || p.BumpMap || p.NormalMap || p.EmissiveMap || p.MetalnessMap || p.RoughnessMap
            || p.AlphaMap || p.AlphaHash || p.SpecularMap || p.GradientMap || p.ClearcoatMap || p.ClearcoatRoughnessMap || p.ClearcoatNormalMap
            || p.IridescenceMap || p.IridescenceThicknessMap || p.SheenColorMap || p.SheenRoughnessMap || p.SpecularColorMap || p.SpecularIntensityMap
            || p.EnvMap || p.FlatShading || p.Clearcoat)
            return DerivativeUse_.Uses;
        // user GLSL (ShaderMaterial / onBeforeCompile additions; three's own chunks are still #include lines here)
        if (DerivativeUse.IsMatch(fragmentShader))
            return DerivativeUse_.Uses;
        // three's physical lighting adds the normal's screen-space derivative to the roughness (specular anti-aliasing),
        // then clamps to 1: no effect only when the material's roughness is already 1
        if (p.ShaderID is "standard" or "physical" || fragmentShader.Contains("lights_physical_fragment"))
            return DerivativeUse_.UnlessRough;
        return DerivativeUse_.None;
    }
    internal enum DerivativeUse_
    {
        None, UnlessRough, Uses
    }

    private static readonly Regex BatchUnsafeVertex = new(@"\bgl_(VertexID|InstanceID)\b", RegexOptions.Compiled);
    private static readonly Regex BatchUnsafeFragment = new(@"\b(gl_VertexID|gl_InstanceID|modelMatrix|modelViewMatrix|normalMatrix|instanceMatrix|instanceColor)\b", RegexOptions.Compiled);

    /// <summary>[batching] Programs a batch can't reproduce exactly: raw shaders (own declarations), BatchedMesh, vertex
    /// displacement maps (vertices leave their bounds), object-space normal maps (normalMatrix in the fragment stage), and
    /// user GLSL (ShaderMaterial / onBeforeCompile code — the unresolved sources, so three's own chunks don't count) that
    /// reads gl_VertexID / gl_InstanceID, or per-object matrices in the fragment stage.</summary>
    private static void CheckBatchable(ProgramParams p, string vertexShader, string fragmentShader, int lane)
    {
        if (p.IsRaw)
            throw new NotSupportedException("raw shader");
        if (p.Batching != (lane == 5))
            throw new NotSupportedException(p.Batching ? "BatchedMesh (lane 5 only)" : "lane 5 is BatchedMesh only");
        if (p.DisplacementMap)
            throw new NotSupportedException("displacement map");
        if (p.NormalMapObjectSpace)
            throw new NotSupportedException("object-space normal map");
        if (BatchUnsafeVertex.IsMatch(vertexShader))
            throw new NotSupportedException("gl_VertexID / gl_InstanceID");
        if (BatchUnsafeFragment.IsMatch(fragmentShader))
            throw new NotSupportedException("per-object matrices in the fragment stage");
    }

    private static string EnvModeDefine(ProgramParams p) => p.EnvMapMode == THREE.CubeRefractionMapping ? "ENVMAP_MODE_REFRACTION" : "ENVMAP_MODE_REFLECTION";
    private static string ShadowTypeDefine(int t) => t == THREE.BasicShadowMap ? "SHADOWMAP_TYPE_BASIC" : t == THREE.VSMShadowMap ? "SHADOWMAP_TYPE_VSM" : "SHADOWMAP_TYPE_PCF";
    private static string ToneMappingName(int t) => t switch
    {
        THREE.LinearToneMapping => "Linear",
        THREE.ReinhardToneMapping => "Reinhard",
        THREE.CineonToneMapping => "Cineon",
        THREE.ACESFilmicToneMapping => "ACESFilmic",
        THREE.AgXToneMapping => "AgX",
        THREE.NeutralToneMapping => "Neutral",
        THREE.CustomToneMapping => "Custom",
        _ => "Linear",
    };

    private static string InjectAtMainStart(string src, string code)
    {
        var m = Regex.Match(src, @"void\s+main\s*\(\s*(void)?\s*\)\s*\{");
        return m.Success ? src.Insert(m.Index + m.Length, "\n" + code) : src;
    }

    private static string StripVersionAndPrecision(string s)
        => Regex.Replace(Regex.Replace(s, @"^\s*#version[^\n]*$", "", RegexOptions.Multiline), @"^\s*precision\s+\w+\s+\w+\s*;\s*$", "", RegexOptions.Multiline);

    private static readonly Dictionary<string, int> BuiltinLocations = new() { ["position"] = 0, ["normal"] = 1, ["uv"] = 2, ["skinIndex"] = 3, ["skinWeight"] = 4, ["instanceMatrix"] = 5, ["color"] = 12, ["instanceColor"] = 13 };
    private static readonly Regex BuiltinDecl = new(@"(?<=^|[;{}])[ \t]*(?:attribute|in)[ \t]+(?:(?:highp|mediump|lowp)[ \t]+)?(float|vec2|vec3|vec4|mat4)[ \t]+(position|normal|uv|skinIndex|skinWeight|instanceMatrix|color|instanceColor)[ \t]*;", RegexOptions.Multiline | RegexOptions.Compiled);
    private static string BindBuiltinAttributeDecls(string src)
        => BuiltinDecl.Replace(src, m => $" layout(location = {BuiltinLocations[m.Groups[2].Value]}) in {m.Groups[1].Value} {m.Groups[2].Value};");
}

/// <summary>What the program builder needs to know about a geometry.</summary>
internal readonly struct GeometryInfo
{
    public readonly bool HasNormals, HasUvs, HasTangents, BatchingColor;
    public readonly int ColorItemSize;
    public GeometryInfo(bool n, bool uv, bool t, int c, bool batchingColor = false)
    {
        HasNormals = n;
        HasUvs = uv;
        HasTangents = t;
        ColorItemSize = c;
        BatchingColor = batchingColor;
    }
    public GeometryInfo WithBatchingColor(bool on) => new(HasNormals, HasUvs, HasTangents, ColorItemSize, on);
    public static GeometryInfo Of(BufferGeometry g) => new(g.getAttribute("normal") != null, g.getAttribute("uv") != null, g.getAttribute("tangent") != null, g.getAttribute("color")?.itemSize ?? 0);
}
