using System.Numerics;
using System.Text.Json;

namespace BdvEngine;

public enum LightType
{
    Directional, Point, Spot
}

/// <summary>How a point/spot light fades with distance.</summary>
public enum LightFalloff
{
    /// <summary>The engine's original look: (1 - d/range)². Intensity ≈ brightness at the centre.</summary>
    Smooth,
    /// <summary>Physical inverse-square with a smooth cutoff at <see cref="LightComponent.Range"/> —
    /// three.js's model (decay 2), so intensities ported from three.js look the same.</summary>
    Physical,
}

/// <summary>A light as a scene node (Phase 6). Attach to a <see cref="SimObject"/> and the
/// unified renderer collects it each frame. A point light takes its world position from the
/// owner's transform; a directional light uses <see cref="Direction"/> (travel direction). Add
/// them via <see cref="World.AddPointLight"/> / <see cref="World.AddDirectionalLight"/>.</summary>
public sealed class LightComponent : BaseComponent
{
    public LightType Type;
    public Vector3 Color = Vector3.One;
    public float Intensity = 1f;
    public Vector3 Direction = new(0, -1, 0);   // directional only (travel direction)
    public float Range = 20f;                   // point/spot (falloff radius, world units)
    public LightFalloff Falloff = LightFalloff.Smooth;
    /// <summary>Spot only: full cone angle in degrees, and the fraction of it that fades (0 = hard edge).</summary>
    public float SpotAngle = 45f;
    public float SpotPenumbra = 0.3f;
    /// <summary>Radius of the light's emitter in world units (a candle flame ~0.01, a torch ~0.05, a lantern ~0.08).
    /// <para>[materials] Falloff of <see cref="LightFalloff.Physical"/> point / spot lights: the inverse-square falloff becomes
    /// 1 / (d² + r²), so a flame carried a hand-span from a surface stays a finite light instead of a 100× spike (the
    /// sphere-light approximation). 0 = a point source (three.js's 1 / max(d², 0.01)).</para>
    /// <para>[shadows] Penumbra size of <see cref="ShadowFilter.Pcss"/> point-light shadows (contact hardening); 0 uses
    /// <see cref="DefaultPcssSourceRadius"/>.</para></summary>
    public float SourceRadius;
    /// <summary>[malleus-kernel] Falloff exponent of <see cref="LightFalloff.Physical"/> point / spot lights (three.js
    /// <c>PointLight.decay</c>): 2 = inverse square (default, physical); 1 = a broad, even pool that carries far with no hot
    /// spot under it (MALLEUS's angel aura). The smooth range cutoff applies either way. Values below 0.51 are clamped.</summary>
    public float Decay = 2f;
    /// <summary>[shadows] PCSS emitter radius used when <see cref="SourceRadius"/> is 0.</summary>
    public const float DefaultPcssSourceRadius = 0.04f;
    /// <summary>Lights compete for the shader's slots when a scene has more than fit; higher
    /// priority wins (e.g. the player's torch over distant sconces).</summary>
    public float Priority;

    // ── spot-light shadows (three.js SpotLight.castShadow + SpotLightShadow) ──
    /// <summary>[shadows] Point lights: render a depth cube (six faces, one layer of the shared cube-map array) and shadow the
    /// light with it — up to <see cref="PointShadowSettings.MaxLights"/> per frame (<c>Environment.Shadows.Point</c>); far =
    /// <see cref="Range"/>, near = <see cref="ShadowNear"/>, filter radius <see cref="ShadowRadius"/>, softness
    /// <see cref="SourceRadius"/>, biases in texels from <see cref="PointShadowSettings"/>.
    /// <para>Spot lights only: render a perspective shadow map from this light every frame and shadow its light
    /// with it (three.js <c>spotLight.castShadow = true</c>). Up to <see cref="MaxSpotShadows"/> shadowed spots are
    /// honoured per frame (the most relevant ones, in light-selection order); the others light unshadowed. The shadow
    /// camera looks along the spot's direction with the cone's angle, from <see cref="ShadowNear"/> to
    /// <see cref="Range"/>. Casters are the same as the sun's (<c>Material.CastShadows</c>, per-object overrides,
    /// <c>ShadowSide</c>, hooked / custom vertex stages). Off by default (no extra pass, no cost).</para></summary>
    public bool CastShadows;
    /// <summary>Shadow map edge in texels (three <c>shadow.mapSize</c>).</summary>
    public int ShadowResolution = 1024;
    /// <summary>Depth bias added to the receiver's light-space depth (three <c>shadow.bias</c>: window-depth units,
    /// negative = toward the light). Small negative values (−0.0002 … −0.001) remove acne on lit faces.</summary>
    public float ShadowBias = -0.0004f;
    /// <summary>World-space offset of the lookup along the surface normal (three <c>shadow.normalBias</c>).</summary>
    public float ShadowNormalBias = 0.006f;
    /// <summary>Filter radius in shadow-map texels (three <c>shadow.radius</c>): 5 Vogel-disk taps of 2×2 bilinear
    /// depth compares, rotated per pixel — three.js r186 PCFShadowMap.</summary>
    public float ShadowRadius = 2f;
    /// <summary>Near plane of the shadow camera (three <c>shadow.camera.near</c>); the far plane is <see cref="Range"/>.</summary>
    public float ShadowNear = 0.05f;
    /// <summary>How much of the light a fully shadowed fragment loses (1 = all, three's behaviour).</summary>
    public float ShadowStrength = 1f;
    /// <summary>[wyrdmark-perf-render] three <c>shadow.autoUpdate</c> (point lights' cube maps): false = the map is rendered only on
    /// frames with <see cref="ShadowNeedsUpdate"/> set (cleared once it was), and between those the light keeps its last cube and
    /// the position / range it was rendered from (three keeps <c>shadow.matrix</c> with the map). A first frame, a new map slot or
    /// a reallocated cube renders anyway. Default true: every frame.</summary>
    public bool ShadowAutoUpdate = true;
    /// <summary>[wyrdmark-perf-render] three <c>shadow.needsUpdate</c>: with <see cref="ShadowAutoUpdate"/> false, render the map this
    /// frame (the renderer clears it).</summary>
    public bool ShadowNeedsUpdate;

    /// <summary>Shadowed spot lights per frame (each one depth pass + one shadow map).</summary>
    public const int MaxSpotShadows = 2;

    public LightComponent() : base(new LightData()) { }

    private sealed class LightData : IComponentData
    {
        public string Name { get; set; } = "light";
        public void SetFromJson(JsonElement json)
        {
        }
    }
}
