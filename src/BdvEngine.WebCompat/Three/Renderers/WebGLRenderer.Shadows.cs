using BdvEngine.Three.Renderers;
using GLEnum = Silk.NET.OpenGL.GLEnum;
using EnableCap = Silk.NET.OpenGL.EnableCap;
using ClearBufferMask = Silk.NET.OpenGL.ClearBufferMask;

namespace BdvEngine.Three;

/// <summary>
/// three r186's WebGLShadowMap for <see cref="SunLight"/> and <see cref="PointLight"/> shadows: each shadow-casting light's
/// <c>shadow.map</c> (a WebGLRenderTarget with a 24-bit DepthTexture) is rendered by the renderer itself — the scene's
/// casters drawn with their depth material (<c>customDepthMaterial</c> / <c>customDistanceMaterial</c>, else three's
/// MeshDepthMaterial / MeshDistanceMaterial variants) through the cascade cameras of the sun's 2×1 atlas, or the 6 cube
/// cameras of a point light (a 3×2 atlas of faces here: the engine has no cube depth textures; the programs look the face up
/// by hand) — and the lit programs sample it with three's chunks (PCF compares made by hand on the depth texture).
/// <c>renderer.shadowMap.autoUpdate</c> / <c>needsUpdate</c> and <c>shadow.autoUpdate</c> / <c>needsUpdate</c> behave as
/// in three (MALLEUS updates the maps once per frame, then reuses them for its viewmodel pass).
/// </summary>
public partial class WebGLRenderer
{
    private ShadowPassInfo? _shadowPassReq;
    private int _shadowDepth;
    private readonly List<Light> _shadowCasters = new();
    private static readonly Vector3[] _cubeDirections = { new(1, 0, 0), new(-1, 0, 0), new(0, 1, 0), new(0, -1, 0), new(0, 0, 1), new(0, 0, -1) };
    private static readonly Vector3[] _cubeUps = { new(0, -1, 0), new(0, -1, 0), new(0, 0, 1), new(0, 0, -1), new(0, -1, 0), new(0, -1, 0) };
    private static readonly Vector3 _lightPositionWorld = new(), _lookTarget = new();
    private static readonly Matrix4 _projScreenMatrix = new();
    // three's _depthMaterial / _distanceMaterial: one per (side, wireframe) here (three mutates one shared instance per object;
    // the engine draws after syncing every object, so each state needs its own) — made without drawing uuids
    private readonly Dictionary<(bool distance, int side, bool wireframe), Material> _depthVariants = new();
    private MeshDepthMaterial? _depthMaterialBase;
    private MeshDistanceMaterial? _distanceMaterialBase;
    // three's _materialCache: unique clones per (depth/distance base, source material)
    private readonly Dictionary<(Material baseMat, Material source), Material> _shadowMaterialCache = new();

    /// <summary>The shadow casters of this render (three's shadowsArray: visible lights in the camera's layers with
    /// castShadow), the SunLights and PointLights rendered here.</summary>
    private void RenderShadowMaps(Object3D scene, Camera camera)
    {
        if (!shadowMap.enabled)
            return;
        if (!shadowMap.autoUpdate && !shadowMap.needsUpdate)
            return;
        _shadowCasters.Clear();
        if (ReferenceEquals(_preLightsScene, scene) && ReferenceEquals(_preLightsCamera, camera))
        {
            // render()'s light walk (scene order, visible, in the camera's layers)
            foreach (var l in _lights)
            if (l.castShadow && l is SunLight or PointLight)
                _shadowCasters.Add(l);
        }
        else
            CollectShadowCasters(scene, camera);
        if (_shadowCasters.Count == 0)
            return;   // three returns before clearing needsUpdate
        if (shadowMap.type == THREE.PCFSoftShadowMap)
            shadowMap.type = THREE.PCFShadowMap;   // r186: removed, PCF instead
        // three: scene.updateMatrixWorld() / camera.updateMatrixWorld() happen before the shadow pass
        if (scene.matrixWorldAutoUpdate)
            scene.updateMatrixWorld();
        if (camera.parent == null && camera.matrixWorldAutoUpdate)
            camera.updateMatrixWorld();
        var currentRenderTarget = _renderTarget;
        _shadowDepth++;
        try
        {
            foreach (var light in _shadowCasters)
            {
                switch (light)
                {
                    case SunLight sun:
                        RenderSunShadow(scene, camera, sun);
                        break;
                    case PointLight pl:
                        RenderPointShadow(scene, camera, pl);
                        break;
                }
            }
        }
        finally
        {
            _shadowDepth--;
            _shadowPassReq = null;
            _renderTarget = currentRenderTarget;
        }
        shadowMap.needsUpdate = false;
    }

    private void CollectShadowCasters(Object3D o, Camera camera)
    {
        if (!o.visible)
            return;
        if (o.isLight && o is Light l && l.castShadow && o.layers.test(camera.layers) && l is SunLight or PointLight)
            _shadowCasters.Add(l);
        for (int i = 0; i < o.children.Count; i++)
            CollectShadowCasters(o.children[i], camera);
    }

    /// <summary>three's shadow map target of <paramref name="shadow"/> (re)created when missing.</summary>
    private static WebGLRenderTarget EnsureShadowMap(Light light, LightShadow shadow, int w, int h)
    {
        if (shadow.map == null)
        {
            var map = new WebGLRenderTarget(w, h);
            map.texture.name = light.name + ".shadowMap";
            // DepthFormat, UnsignedIntType (24-bit) as three; nearest filtering: the programs make the PCF comparisons by hand
            // at texel centres (three: compareFunction LessEqual + LinearFilter = the same hardware PCF)
            var dt = new DepthTexture(w, h, THREE.UnsignedIntType) { name = light.name + ".shadowMap", format = THREE.DepthFormat, compareFunction = THREE.LessEqualCompare };
            map.depthTexture = dt;
            shadow.map = map;
            shadow.camera.updateProjectionMatrix();
        }
        if (shadow.map.width != w || shadow.map.height != h)
            shadow.map.setSize(w, h);
        return shadow.map;
    }

    private void RenderSunShadow(Object3D scene, Camera camera, SunLight light)
    {
        var shadow = light.shadow;
        if (!shadow.autoUpdate && !shadow.needsUpdate)
            return;
        var fe = shadow.getFrameExtents();
        double vx = shadow.mapSize.x, vy = shadow.mapSize.y;
        double sx = vx * fe.x, sy = vy * fe.y;
        int maxTex = 16384;
        if (sx > maxTex)
        {
            vx = Math.Floor(maxTex / fe.x);
            sx = vx * fe.x;
            shadow.mapSize.x = vx;
        }
        if (sy > maxTex)
        {
            vy = Math.Floor(maxTex / fe.y);
            sy = vy * fe.y;
            shadow.mapSize.y = vy;
        }
        var map = EnsureShadowMap(light, shadow, (int)sx, (int)sy);
        shadow.updateMatrices(light, camera);
        int faces = shadow.getViewportCount();
        for (int face = 0; face < faces; face++)
        {
            var shadowCamera = shadow.getCamera(face);
            var v = shadow.getViewport(face);
            RenderShadowFace(scene, camera, shadowCamera, light, map, clear: face == 0, vx * v.x, vy * v.y, vx * v.z, vy * v.w, isPoint: false);
        }
        shadow.needsUpdate = false;
    }

    private void RenderPointShadow(Object3D scene, Camera camera, PointLight light)
    {
        var shadow = light.shadow;
        if (!shadow.autoUpdate && !shadow.needsUpdate)
            return;
        // three: a WebGLCubeRenderTarget of mapSize.x faces; here a 3 × 2 atlas of them
        int size = (int)shadow.mapSize.x;
        size = Math.Min(size, 16384 / 3);
        var map = EnsureShadowMap(light, shadow, size * 3, size * 2);
        var cam = shadow.camera;
        for (int face = 0; face < 6; face++)
        {
            var shadowMatrix = shadow.matrix;
            double far = light.distance != 0 ? light.distance : cam.far;
            if (far != cam.far)
            {
                cam.far = far;
                cam.updateProjectionMatrix();
            }
            _lightPositionWorld.setFromMatrixPosition(light.matrixWorld);
            cam.position.copy(_lightPositionWorld);
            _lookTarget.copy(cam.position).add(_cubeDirections[face]);
            cam.up.copy(_cubeUps[face]);
            cam.lookAt(_lookTarget);
            cam.updateMatrixWorld();
            shadowMatrix.makeTranslation(-_lightPositionWorld.x, -_lightPositionWorld.y, -_lightPositionWorld.z);
            _projScreenMatrix.multiplyMatrices(cam.projectionMatrix, cam.matrixWorldInverse);
            shadow._frustum.setFromProjectionMatrix(_projScreenMatrix, cam.coordinateSystem, cam.reversedDepth);
            RenderShadowFace(scene, camera, cam, light, map, clear: face == 0, (face % 3) * size, (face / 3) * size, size, size, isPoint: true);
        }
        shadow.needsUpdate = false;
    }

    /// <summary>One viewport of a shadow map: the scene's casters with their depth materials through
    /// <paramref name="shadowCamera"/> (three's renderObject + renderBufferDirect for every caster).</summary>
    private void RenderShadowFace(Object3D scene, Camera viewCamera, Camera shadowCamera, Light light, WebGLRenderTarget map, bool clear,
                                  double x, double y, double w, double h, bool isPoint)
    {
        if (clear)
        {
            // renderer.setRenderTarget(map); renderer.clear() with the shadow clear colour (1, 1, 1, 1)
            var gpu = RenderTargetBridge.Get(map);
            if (gpu != null)
            {
                var gl = Gfx.Ctx;
                gl.GetInteger(GLEnum.DrawFramebufferBinding, out int prevFbo);
                gl.BindFramebuffer(Silk.NET.OpenGL.FramebufferTarget.Framebuffer, gpu.DrawFbo);
                gl.Disable(EnableCap.ScissorTest);
                gl.Viewport(0, 0, (uint)gpu.Width, (uint)gpu.Height);
                gl.ColorMask(true, true, true, true);
                gl.DepthMask(true);
                gl.StencilMask(0xff);
                gl.ClearColor(1, 1, 1, 1);
                gl.ClearDepth(1.0);
                gl.ClearStencil(0);
                gl.Clear((uint)(ClearBufferMask.ColorBufferBit | ClearBufferMask.DepthBufferBit | ClearBufferMask.StencilBufferBit));
                gl.BindFramebuffer(Silk.NET.OpenGL.FramebufferTarget.Framebuffer, (uint)prevFbo);
            }
        }
        map.viewport.set(x, y, w, h);
        map.scissorTest = false;
        _shadowPassReq = new ShadowPassInfo { Light = light, IsPoint = isPoint, Type = shadowMap.type, ViewCamera = viewCamera, ShadowCamera = shadowCamera };
        _renderTarget = map;
        _rendering++;
        try
        {
            RenderImmediate(scene, shadowCamera, map, screenOutput: false);
        }
        finally { _rendering--; _shadowPassReq = null; }
    }

    /// <summary>three's getDepthMaterial(object, material, light, type).</summary>
    internal Material ShadowDepthMaterial(Object3D o, Material material, ShadowPassInfo sp)
    {
        bool isPoint = sp.IsPoint;
        Material result;
        var custom = isPoint ? o.customDistanceMaterial : o.customDepthMaterial;
        int side = material.shadowSide ?? (sp.Type == THREE.VSMShadowMap ? material.side : material.side switch
        {
            THREE.FrontSide => THREE.BackSide,
            THREE.BackSide => THREE.FrontSide,
            _ => THREE.DoubleSide
        });
        if (custom != null)
            result = custom;
        else
        {
            bool unique = (localClippingEnabled && material.clipShadows && material.clippingPlanes is { Count: > 0 })
                          || (material.displacementMap != null && material.displacementScale != 0)
                          || (material.alphaMap != null && material.alphaTest > 0)
                          || (material.map != null && material.alphaTest > 0)
                          || material.alphaToCoverage;
            if (unique)
            {
                Material baseMat = isPoint ? (_distanceMaterialBase ??= new MeshDistanceMaterial()) : (_depthMaterialBase ??= new MeshDepthMaterial());
                if (!_shadowMaterialCache.TryGetValue((baseMat, material), out result!))
                {
                    result = baseMat.clone();
                    _shadowMaterialCache[(baseMat, material)] = result;
                    material.addEventListener("dispose", OnShadowSourceDispose);
                }
            }
            else
            {
                // the shared default material in the state this object needs (no map / alpha test can apply here)
                if (!_depthVariants.TryGetValue((isPoint, side, material.wireframe), out result!))
                {
                    result = isPoint ? Material.Quiet(() => new MeshDistanceMaterial()) : Material.Quiet<Material>(() => new MeshDepthMaterial());
                    _depthVariants[(isPoint, side, material.wireframe)] = result;
                }
                result.visible = material.visible;
                result.wireframe = material.wireframe;
                result.side = side;
                if (isPoint && result is MeshDistanceMaterial dm0)
                    dm0._light = sp.Light as PointLight;
                return result;
            }
        }
        result.visible = material.visible;
        result.wireframe = material.wireframe;
        result.side = side;
        result.alphaMap = material.alphaMap;
        result.alphaTest = material.alphaToCoverage ? 0.5 : material.alphaTest;   // approximate alphaToCoverage by a fixed alphaTest
        result.map = material.map;
        result.clipShadows = material.clipShadows;
        result.clippingPlanes = material.clippingPlanes;
        result.clipIntersection = material.clipIntersection;
        result.displacementMap = material.displacementMap;
        result.displacementScale = material.displacementScale;
        result.displacementBias = material.displacementBias;
        result.wireframeLinewidth = material.wireframeLinewidth;
        if (isPoint && result is MeshDistanceMaterial dm)
            dm._light = sp.Light as PointLight;
        return result;
    }

    private void OnShadowSourceDispose(Event e)
    {
        if (e.target is not Material material)
            return;
        material.removeEventListener("dispose", OnShadowSourceDispose);
        foreach (var key in _shadowMaterialCache.Keys.Where(k => ReferenceEquals(k.source, material)).ToList())
        {
            _shadowMaterialCache[key].dispose();
            _shadowMaterialCache.Remove(key);
        }
    }

    /// <summary>The program-side state of a shadow-casting SunLight (three's WebGLLights.setup).</summary>
    private static SunShadowInfo SunShadowFor(SunLight sun)
    {
        var sh = sun.shadow;
        var fe = sh.getFrameExtents();
        return new SunShadowInfo
        {
            Intensity = sh.intensity,
            Bias = sh.bias,
            NormalBias = sh.normalBias,
            Radius = sh.radius,
            MapW = sh.mapSize.x * fe.x,
            MapH = sh.mapSize.y * fe.y,
            Map = sh.map?.depthTexture,
            Shadow = sh,
        };
    }

    /// <summary>The program-side state of a shadow-casting PointLight.</summary>
    private static PointShadowInfo PointShadowFor(PointLight p)
    {
        var sh = p.shadow;
        return new PointShadowInfo
        {
            Intensity = sh.intensity,
            Bias = sh.bias,
            NormalBias = sh.normalBias,
            Radius = sh.radius,
            MapW = sh.mapSize.x,
            MapH = sh.mapSize.y,
            Near = sh.camera.near,
            Far = sh.camera.far,
            Map = sh.map?.depthTexture,
            Matrix = sh.matrix,
        };
    }
}
