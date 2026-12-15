namespace BdvEngine;

/// <summary>
/// [pipeline] The frame pipeline's hooks into the scene renderer (Graphics/Pipeline, docs/native/pipeline.md). Every
/// default reproduces the classic single render; the pipeline sets them around its passes.
/// <list type="bullet">
/// <item><b>Layers</b>: a render draws components of objects whose <see cref="SimObject.Layers"/> share a bit with
/// <see cref="LayerMaskOverride"/> (else the camera's <see cref="Camera.LayerMask"/>). Lights ignore layers.</item>
/// <item><b>Shared frame</b> (<see cref="SharedFrame"/>): a view pass (FX layer, view model, reflection) uses the lights and
/// shadow maps the world pass of this frame selected and rendered — no light walk, no shadow pass, no GPU-scene churn.
/// <see cref="ImportFrame"/> copies that state: whoever adds frame-wide shadow / light state to MeshRenderer (cascades,
/// point-shadow cubes) adds it there too.</item>
/// <item><b>Subtree pruning</b>: the world walk records each subtree's layer union (<see cref="RecordStamp"/>); view passes
/// of the same frame (<see cref="PruneStamp"/>) skip subtrees that hold none of their layers.</item>
/// </list>
/// </summary>
internal sealed partial class MeshRenderer
{
    /// <summary>Layer mask of the next renders (null = the camera's <see cref="Camera.LayerMask"/>).</summary>
    internal uint? LayerMaskOverride;
    private uint _layerMask = uint.MaxValue;

    /// <summary>Non-null: renders reuse this renderer's lights and shadow maps (it rendered the world earlier this frame).</summary>
    internal MeshRenderer? SharedFrame;

    /// <summary>Called between the opaque lanes and the transparent lane (the pipeline's opaque scene grab).</summary>
    internal Action? AfterOpaque;
    /// <summary>[wyrdmark-post] Run <see cref="AfterOpaque"/> even when no transparent material samples the grab (GTAO reads it).</summary>
    internal bool AfterOpaqueAlways;

    /// <summary>[wyrdmark-ocean] Called between the opaque lanes and the transparent lane, after <see cref="AfterOpaque"/>, every
    /// frame (the pipeline's <c>TransparentAfterResolve</c>: the multisampled opaque world is resolved and the transparent lane
    /// continues single-sampled).</summary>
    internal Action? BeforeTransparent;

    /// <summary>Called after the shadow passes, before anything is drawn (the pipeline's planar reflections render here,
    /// sharing this render's lights and shadow maps). Must leave the bound framebuffer and viewport as it found them.</summary>
    internal Action? BeforeDraw;
    /// <summary>[wyrdmark-perf-render] Inside the world pass, right before its shadow passes (lights selected, cascades fitted): the
    /// frame pipeline starts the froxel fog here when it reads no shadow map, so the GPU overlaps it with the depth passes.</summary>
    internal Action? BeforeShadows;

    /// <summary>Skip the gradient sky (passes drawn over the world).</summary>
    internal bool NoSky;

    // ForceHdr (shaders output linear HDR into the pipeline's scene targets) is declared in MeshRenderer.Materials.cs.

    /// <summary>Keep plain opaque objects on the CPU lanes (view passes: the GPU scene belongs to the world pass).</summary>
    internal bool NoGpuScene;

    /// <summary>Frame stamp the scene walk records subtree layer unions with (0 = don't record).</summary>
    internal int RecordStamp;
    /// <summary>Frame stamp of the unions a walk may prune by (0 = don't prune).</summary>
    internal int PruneStamp;

    /// <summary>Whether this render's sun shadow map was bound (what <see cref="SharedFrame"/> users inherit).</summary>
    private bool _frameShadowsOn, _sharedShadowsOn, _borrowedMaps;

    /// <summary>[wyrdmark-post] The cascade array (GL name), this frame's cascades and the array resolution, for the
    /// volumetric fog's in-scatter (after the shadow passes; (0, null, 0) when the frame has no cascades).</summary>
    internal (uint tex, CascadeFrame? frame, int res) CascadesForFog()
        => _csmCount > 0 && _csm != null && _frameShadowsOnNow ? (_csm.DepthTexture, _csmFrame, _csm.Resolution) : (0u, null, 0);

    /// <summary>[wyrdmark-post] This frame's selected lights (light 0 = the sun) for the volumetric fog.</summary>
    internal (GpuLight[] lights, int count) LightsForFog() => (_lights, _lightCount);

    /// <summary>[wyrdmark-post] Set by the render once it knows whether this frame has sun shadows (before BeforeDraw).</summary>
    internal bool _frameShadowsOnNow;

    /// <summary>Take the world renderer's frame state: its selected lights, spot shadows and shadow maps.</summary>
    private void ImportFrame(MeshRenderer w)
    {
        _lightCount = w._lightCount;
        Array.Copy(w._lights, _lights, w._lightCount);
        _spotCount = w._spotCount;
        for (int k = 0; k < _spotCount; k++)
        {
            _spotInfo[k] = w._spotInfo[k];
            _spotLights[k] = w._spotLights[k];
        }
        _spotMaps = w._spotMaps;   // [integration] one array for every shadowed spot
        _shadowMap = w._shadowMap;
        // [shadows] cascaded sun and point-light cubes
        _csm = w._csm;
        _csmCount = w._csmCount;
        _csmFrame.CopyFrom(w._csmFrame);
        _pointMaps = w._pointMaps;
        _pointCount = w._pointCount;
        _pointParams = w._pointParams;
        for (int k = 0; k < _pointCount; k++)
        {
            _pointInfo[k] = w._pointInfo[k];
            _pointLights[k] = w._pointLights[k];
        }
        _sharedShadowsOn = w._frameShadowsOn && (w._csmCount > 0 ? w._csm != null : w._shadowMap != null);
        _borrowedMaps = true;
    }
}
