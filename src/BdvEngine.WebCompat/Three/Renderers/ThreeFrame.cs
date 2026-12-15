
namespace BdvEngine.Three.Renderers;

/// <summary>
/// Everything a three program needs beyond the engine's FrameParams, captured by <see cref="WebGLRenderer.render"/>
/// before the engine draws: the scene's lights in three's representation (view-space, physically-based intensities),
/// fog, tone mapping and output encoding. Programs read it in <c>SetFrame</c> (once per program per frame).
/// </summary>
internal sealed class ThreeFrame
{
    /// <summary>The frame state programs read. The screen render's state normally; a render into a target / an own
    /// canvas swaps in its renderer's private state for the duration of that render (WebGLRenderer.RenderImmediate).</summary>
    public static ThreeFrame Current = new();

    public int Frame;

    // lights (three order: shadow casters first)
    // WORLD space; programs convert to view space with their pass's view matrix (so snapshots from other cameras light right)
    public System.Numerics.Vector3 Ambient;                // Σ ambient colour × intensity (linear)
    public readonly List<(System.Numerics.Vector3 dir, System.Numerics.Vector3 color)> Dir = new();     // toward light, colour × intensity
    public readonly List<(System.Numerics.Vector3 pos, System.Numerics.Vector3 color, double distance, double decay)> Point = new();
    public readonly List<(System.Numerics.Vector3 pos, System.Numerics.Vector3 dir, System.Numerics.Vector3 color, double distance, double decay, double coneCos, double penumbraCos)> Spot = new();
    public readonly List<(System.Numerics.Vector3 dir, System.Numerics.Vector3 sky, System.Numerics.Vector3 ground)> Hemi = new();
    public readonly List<(System.Numerics.Vector3 dir, System.Numerics.Vector3 color)> Sun = new();     // SunLight: toward light (its position), colour × intensity
    public int NumDirShadows;                            // 0 or 1 (the engine shadows one directional light)
    /// <summary>Shadow-casting SunLights (the first <c>Sun.Count</c> lights may cast; three orders casters first), with their
    /// shadow uniforms, depth texture (the 2×1 cascade atlas) and the live cascade matrices / data.</summary>
    public readonly List<SunShadowInfo> SunShadows = new();
    /// <summary>Shadow-casting PointLights (the first ones of <see cref="Point"/>): shadow uniforms + depth cube atlas.</summary>
    public readonly List<PointShadowInfo> PointShadows = new();
    /// <summary>Set while this frame renders a shadow map (three's WebGLShadowMap): which light, and the view camera whose
    /// layers decide which objects cast.</summary>
    public ShadowPassInfo? ShadowPass;
    public double ShadowIntensity = 1, ShadowBias, ShadowNormalBias, ShadowRadius = 1;
    public int ShadowMapType = THREE.PCFShadowMap;
    public bool ShadowMapEnabled;

    // fog
    public FogBase? Fog;
    public System.Numerics.Vector3 FogColorUniform;       // already in the output colour space when rendering to screen

    // environment (scene.environment as a CubeUV PMREM texture — null until converted — and its intensity / rotation)
    public Texture? Environment, EnvironmentSource;
    public double EnvironmentIntensity = 1;
    public readonly Euler EnvironmentRotation = new();

    // output
    public bool ToScreen = true;                         // false = composer (linear HDR target, OutputPass encodes)
    public int ToneMapping = THREE.NoToneMapping;
    public double ToneMappingExposure = 1;
    public string OutputColorSpace = THREE.SRGBColorSpace;

    // clipping
    public readonly List<Plane> ClippingPlanes = new();  // renderer.clippingPlanes (global)
    public bool LocalClippingEnabled;

    public double PixelRatio = 1, DrawingBufferHeight = 720;
    /// <summary>[mrt] The draw buffers of the render's framebuffer (bit i = colour attachment i): 1 for the window / a canvas /
    /// a single-attachment target, (1 &lt;&lt; count) − 1 for a target with <c>count</c> textures.</summary>
    public int DrawBufferMask = 1;

    /// <summary>The render's three camera (its double-precision <c>matrixWorldInverse</c> feeds exact per-object matrices).</summary>
    public Camera? Camera;
    /// <summary>three's <c>_frustum</c> of the render (projection × view of <see cref="Camera"/>): objects outside it are not in
    /// three's render lists, so their onBeforeRender / onAfterRender (and material.onBeforeRender) are not called.</summary>
    public readonly Frustum ViewFrustum = new();
    private readonly Matrix4 _projScreen = new();
    internal void UpdateViewFrustum(Camera camera)
    {
        _projScreen.multiplyMatrices(camera.projectionMatrix, camera.matrixWorldInverse);
        ViewFrustum.setFromProjectionMatrix(_projScreen, camera.coordinateSystem, camera.reversedDepth);
    }

    /// <summary>Bumped whenever program-relevant scene state changes (light counts, shadow / fog type, tone mapping,
    /// output space) — part of every material's program stamp, so programs rebuild exactly then.</summary>
    public int ProgramStateVersion;
    private long _lastStateSig = long.MinValue;
    // one id per distinct program-relevant state, shared by every ThreeFrame: a material drawn into a target (linear, no
    // tone mapping, its scene's lights) and onto the screen keeps both programs cached instead of re-deriving every switch
    private static readonly Dictionary<long, int> s_stateIds = new();

    public void UpdateProgramState()
    {
        long sig = Dir.Count;
        sig = sig * 37 + Sun.Count;
        sig = sig * 37 + SunShadows.Count;
        sig = sig * 37 + PointShadows.Count;
        sig = sig * 3 + (ShadowPass != null ? 1 : 0);
        sig = sig * 37 + Point.Count;
        sig = sig * 37 + Spot.Count;
        sig = sig * 37 + Hemi.Count;
        sig = sig * 37 + NumDirShadows;
        sig = sig * 7 + (ShadowMapEnabled ? 1 : 0);
        sig = sig * 7 + ShadowMapType;
        sig = sig * 5 + (Fog == null ? 0 : Fog is FogExp2 ? 2 : 1);
        sig = sig * 3 + (ToScreen ? 1 : 0);
        sig = sig * 11 + ToneMapping;
        sig = sig * 3 + (OutputColorSpace == THREE.SRGBColorSpace ? 1 : 0);
        sig = sig * 67 + ClippingPlanes.Count;
        sig = sig * 8209 + (Environment?.height ?? 0);
        if (sig != _lastStateSig)
        {
            _lastStateSig = sig;
            if (!s_stateIds.TryGetValue(sig, out int id))
                s_stateIds[sig] = id = s_stateIds.Count + 1;
            ProgramStateVersion = id;
        }
    }
}

/// <summary>One shadow-casting SunLight as the programs read it (three's sunLightShadows[i] / sunShadowMap[i] /
/// sunShadowMatrix / sunShadowCascade).</summary>
internal sealed class SunShadowInfo
{
    public double Intensity, Bias, NormalBias, Radius, MapW, MapH;
    public DepthTexture? Map;
    public SunLightShadow Shadow = null!;
}

/// <summary>One shadow-casting PointLight (three's pointLightShadows[i] / pointShadowMap[i] / pointShadowMatrix[i]).</summary>
internal sealed class PointShadowInfo
{
    public double Intensity, Bias, NormalBias, Radius, MapW, MapH, Near, Far;
    public DepthTexture? Map;
    public Matrix4 Matrix = null!;
}

/// <summary>A shadow-map render in progress (three's WebGLShadowMap.renderObject context).</summary>
internal sealed class ShadowPassInfo
{
    public Light Light = null!;
    public bool IsPoint;
    public int Type = THREE.PCFShadowMap;
    public Camera ViewCamera = null!, ShadowCamera = null!;
}
