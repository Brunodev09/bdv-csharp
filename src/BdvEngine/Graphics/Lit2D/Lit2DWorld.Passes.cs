// [rr-lit2d] Lit2D render passes.
using System.Numerics;
using Silk.NET.OpenGL;

namespace BdvEngine.Lit2D;

public sealed partial class Lit2DWorld
{
    private Vector4 FrameRect => _frame;

    private static void Fullscreen()
    {
        Gfx.Ctx.DrawArrays(PrimitiveType.Triangles, 0, 3);
    }

    private unsafe void DrawIndexed(int first, int count)
    {
        if (count <= 0)
            return;
        var gl = Gfx.Ctx;
        gl.BindVertexArray(_idxVao);
        gl.BindBuffer(BufferTargetARB.ArrayBuffer, _idxBuf);
        gl.VertexAttribPointer(0, 1, VertexAttribPointerType.Float, false, 4, (void*)(first * 4));
        gl.DrawArraysInstanced(PrimitiveType.Triangles, 0, 6, (uint)count);
    }

    /// <summary>Projection, terrain and time uniforms every world-space program shares.</summary>
    private void SetCommon(Lit2DProgram p)
    {
        p.Set("uCam", Camera.Center);
        p.Set("uZoom", Camera.Zoom);
        p.Set("uView", new Vector2(_viewW, _viewH));
        p.Set("uDepthRange", new Vector2(_depthY0, _depthScale));
        p.Set("uGrid", new Vector2(Terrain.TilesW, Terrain.TilesH));
        p.Set("uTile", Terrain.Tile);
        p.Set("uWaterLevel", Terrain.WaterLevel);
        p.Set("uTime", Env.Time);
        p.Set("uWind", new Vector4(Env.Wind, Env.Gust, Env.WindDir.X, Env.WindDir.Y));
        p.Tex("uHeight", 0, Terrain.HeightTex);
    }

    /// <summary>Lighting inputs: light map, sun mask + field, clouds, fog, weather.</summary>
    private void SetLighting(Lit2DProgram p)
    {
        var f = FrameRect;
        p.Set("uLightFrame", new Vector4(f.X, f.Y, 1f / f.Z, 1f / f.W));
        p.Set("uAmbient", Env.Ambient);
        p.Set("uSunColor", Env.SunColor);
        p.Set("uToSun", Env.ToSun);
        p.Set("uSunShadow", Env.SunShadow);
        p.Set("uCloud", new Vector4(Env.CloudCover, 0.35f, Env.CloudOffset.X, Env.CloudOffset.Y));
        p.Set("uFog", new Vector4(Env.Fog, 26f, 4f, 0.7f));
        p.Set("uFogColor", Env.FogColor);
        p.Set("uWeather", new Vector4(Env.Weather.SnowCover, Env.Weather.Wet, Env.Weather.Rain, Env.WindowGlow));
        p.Set("uSunDir3", Env.SunDir3);
        p.Tex("uLightTex", 1, _light!.Color);
        p.Tex("uShadowTex", 2, _shadow!.Color);
        p.Tex("uNoise", 3, _noiseTex);
        p.Tex("uSunField", 9, _sunField?.Color ?? _shadow.Color);
        p.Set("uIndoor", Env.IndoorLight); // [rr-lit2d]
        p.Tex("uIndoorMap", 10, Terrain.IndoorTex);
    }

    /// <summary>Static occluder heights + this frame's discs into the light frame (R = height px,
    /// MAX-blended).</summary>
    private void PassOccluders(int discCount)
    {
        var gl = Gfx.Ctx;
        var f = FrameRect;
        _occ!.Bind();
        gl.ClearColor(0f, 0f, 0f, 0f);
        gl.Clear(ClearBufferMask.ColorBufferBit);
        gl.Disable(EnableCap.Blend);
        gl.BindVertexArray(_emptyVao);
        _progOccStatic.Use();
        _progOccStatic.Set("uFrame", f);
        _progOccStatic.Set("uMapSize", new Vector2(Terrain.TilesW * Terrain.Tile, Terrain.TilesH * Terrain.Tile));
        _progOccStatic.Tex("uOccMap", 0, Occluders.Tex);
        Fullscreen();
        if (discCount > 0)
        {
            gl.Enable(EnableCap.Blend);
            gl.BlendEquation(BlendEquationModeEXT.Max);
            gl.BlendFunc(BlendingFactor.One, BlendingFactor.One);
            _progOccDisc.Use();
            _progOccDisc.Set("uFrame", f);
            gl.BindVertexArray(_discVao);
            gl.DrawArraysInstanced(PrimitiveType.Triangles, 0, 6, (uint)discCount);
            gl.BlendEquation(BlendEquationModeEXT.FuncAdd);
            gl.Disable(EnableCap.Blend);
        }
    }

    /// <summary>Polar shadow maps (one row per light), then one additive quad per light into the floor light
    /// map.</summary>
    private void PassLights(int lightCount)
    {
        var gl = Gfx.Ctx;
        var f = FrameRect;
        _light!.Bind();
        gl.ClearColor(0f, 0f, 0f, 0f);
        gl.Clear(ClearBufferMask.ColorBufferBit);
        if (lightCount == 0)
            return;
        // 1. shadow intervals per (light, angle): only the rows in use
        if (PointLightShadows)
            PassPolar(lightCount);
        // 2. lights, additive
        _light.Bind();
        gl.Enable(EnableCap.Blend);
        gl.BlendEquation(BlendEquationModeEXT.FuncAdd);
        gl.BlendFunc(BlendingFactor.One, BlendingFactor.One);
        _progLight.Use();
        _progLight.Set("uFrame", f);
        _progLight.Set("uAngles", (float)PolarAngles);
        _progLight.Set("uTexel", _texel);
        _progLight.Set("uShadowOn", PointLightShadows ? 1f : 0f);
        _progLight.Tex("uLights", 0, _lightTex, TextureTarget.TextureBuffer);
        _progLight.Tex("uPolar", 1, _polar!.Color);
        _progLight.Tex("uOcc", 2, _occ!.Color);
        gl.BindVertexArray(_emptyVao);
        gl.DrawArraysInstanced(PrimitiveType.Triangles, 0, 6, (uint)lightCount);
        gl.Disable(EnableCap.Blend);
    }

    /// <summary>One row per light: the shadow intervals along each of <see cref="PolarAngles"/> rays.</summary>
    private void PassPolar(int lightCount)
    {
        var gl = Gfx.Ctx;
        var f = FrameRect;
        gl.BindFramebuffer(FramebufferTarget.Framebuffer, _polar!.Fbo);
        gl.Viewport(0, 0, PolarAngles, (uint)lightCount);
        gl.BindVertexArray(_emptyVao);
        _progPolar.Use();
        _progPolar.Set("uFrame", f);
        _progPolar.Set("uTexel", _texel);
        _progPolar.Set("uRows", (float)lightCount);
        _progPolar.Tex("uOcc", 0, _occ!.Color);
        _progPolar.Tex("uLights", 1, _lightTex, TextureTarget.TextureBuffer);
        Fullscreen();
    }

    /// <summary>Sun silhouettes of every caster sheared along the sun into the floor mask, then a light blur.</summary>
    private void PassSunShadows()
    {
        var gl = Gfx.Ctx;
        var f = FrameRect;
        _shadow!.Bind();
        gl.ClearColor(0f, 0f, 0f, 0f);
        gl.Clear(ClearBufferMask.ColorBufferBit);
        if (Env.SunShadow <= 0.001f || _casterCount == 0)
            return;
        _progCaster.Use();
        SetCommon(_progCaster);
        _progCaster.Set("uFrame", f);
        _progCaster.Set("uShadowVec", -Env.ToSun * Env.ShadowLen);
        _progCaster.Tex("uInst", 4, _instTex, TextureTarget.TextureBuffer);
        _progCaster.Tex("uAtlas", 5, Atlas.Color!.GlHandle, TextureTarget.Texture2DArray);
        gl.Enable(EnableCap.Blend);
        gl.BlendEquation(BlendEquationModeEXT.Max);
        gl.BlendFunc(BlendingFactor.One, BlendingFactor.One);
        DrawIndexed(_groundCount + _visibleCount, _casterCount);
        gl.BlendEquation(BlendEquationModeEXT.FuncAdd);
        gl.Disable(EnableCap.Blend);
        gl.BindVertexArray(_emptyVao);
        _progBlur.Use();
        _shadowTmp!.Bind();
        _progBlur.Tex("uSrc", 0, _shadow.Color);
        _progBlur.Set("uDir", new Vector2(1f, 0f));
        Fullscreen();
        _shadow.Bind();
        _progBlur.Tex("uSrc", 0, _shadowTmp.Color);
        _progBlur.Set("uDir", new Vector2(0f, 1f));
        Fullscreen();
    }

    /// <summary>Static volumes' sun shadows (world space); recomputed only when the sun moves noticeably.</summary>
    private void PassSunField()
    {
        if (Env.SunShadow <= 0.001f)
            return;
        int toX = (int)MathF.Round(Env.ToSun.X * 500f);
        int toY = (int)MathF.Round(Env.ToSun.Y * 500f);
        int len = (int)MathF.Round(Env.ShadowLen * 200f);
        if (_sunField != null && _sunFieldValid && _sunKeyX == toX && _sunKeyY == toY && _sunKeyLen == len)
            return;
        _sunKeyX = toX;
        _sunKeyY = toY;
        _sunKeyLen = len;
        _sunFieldValid = true;
        // [rr-lit2d] R the floor's shadow, G how high it stands (raised pixels test their rise against it)
        _sunField ??= new Lit2DTarget(Occluders.Width, Occluders.Height, Lit2DFormat.Rgba8);
        var gl = Gfx.Ctx;
        _sunField.Bind();
        gl.BindVertexArray(_emptyVao);
        _progSunField.Use();
        _progSunField.Tex("uOccMap", 0, Occluders.Tex);
        _progSunField.Set("uMapSize", new Vector2(Terrain.TilesW * Terrain.Tile, Terrain.TilesH * Terrain.Tile));
        _progSunField.Set("uToSun", Env.ToSun);
        _progSunField.Set("uTanE", 1f / Env.ShadowLen);
        Fullscreen();
    }

    private bool _sunFieldValid;
    private int _sunKeyX;
    private int _sunKeyY;
    private int _sunKeyLen;

    /// <summary>The lit scene into the HDR target: terrain (writes depth), flat sprites, y-sorted sprites,
    /// particles.</summary>
    private unsafe void PassScene(int particleCount)
    {
        var gl = Gfx.Ctx;
        _scene!.Bind();
        gl.ClearColor(0.02f, 0.025f, 0.03f, 1f);
        gl.ClearDepth(1.0);
        gl.DepthMask(true);
        gl.Clear(ClearBufferMask.ColorBufferBit | ClearBufferMask.DepthBufferBit);
        gl.Enable(EnableCap.DepthTest);
        gl.DepthFunc(DepthFunction.Less);
        _progTerrain.Use();
        SetCommon(_progTerrain);
        SetLighting(_progTerrain);
        // [rr-lit2d] painted mode samples the painter's chunks; the material array may not exist then
        bool painted = Terrain.Painted && Terrain.PaintedArray != null;
        uint mats = Terrain.MaterialArray?.GlHandle ?? Terrain.PaintedArray?.GlHandle ?? 0;
        _progTerrain.Tex("uMats", 4, mats, TextureTarget.Texture2DArray);
        _progTerrain.Tex("uMatW0", 5, Terrain.MatWeights0);
        _progTerrain.Tex("uMatW1", 6, Terrain.MatWeights1);
        _progTerrain.Tex("uWear", 7, Terrain.WearTex);
        _progTerrain.Tex("uPaint", 8, painted ? Terrain.PaintedArray!.GlHandle : mats, TextureTarget.Texture2DArray);
        float laysSnow = Terrain.PaintedSnow ? 1f : 0f;
        float calm = Terrain.CalmWater ? 2f : 0f;
        _progTerrain.Set("uPaintGrid", painted
            ? new Vector4(Terrain.PaintChunkPx, Terrain.PaintChunksX, Terrain.PaintChunksY, laysSnow)
            : new Vector4(0f, 0f, 0f, calm));
        gl.BindVertexArray(Terrain.MeshVao);
        // [rr-lit2d] only the mesh rows that can reach the view (the mesh is row-major): a big map no longer runs its
        // whole terrain through the vertex shader every frame
        var (firstIndex, indexCount) = Terrain.RowRange(ViewRect.Y + MathF.Min(Terrain.MinHeight, Terrain.WaterLevel),
            ViewRect.W + Terrain.MaxHeight);
        if (indexCount > 0)
            gl.DrawElements(PrimitiveType.Triangles, (uint)indexCount, DrawElementsType.UnsignedInt,
                (void*)(firstIndex * 4L));
        // sprites: ground layer, then the painter-sorted objects (depth-tested against the hills, no depth writes)
        gl.DepthMask(false);
        gl.DepthFunc(DepthFunction.Lequal);
        gl.Enable(EnableCap.Blend);
        gl.BlendEquation(BlendEquationModeEXT.FuncAdd);
        gl.BlendFunc(BlendingFactor.One, BlendingFactor.OneMinusSrcAlpha);
        _progSprite.Use();
        SetCommon(_progSprite);
        SetLighting(_progSprite);
        _progSprite.Tex("uInst", 4, _instTex, TextureTarget.TextureBuffer);
        _progSprite.Tex("uAtlas", 5, Atlas.Color!.GlHandle, TextureTarget.Texture2DArray);
        _progSprite.Tex("uAux", 6, Atlas.Aux!.GlHandle, TextureTarget.Texture2DArray);
        // [rr-lit2d] moonlit standing sprites' least light ([rr-atmos] × the look's moon tint)
        _progSprite.Set("uMoon", Env.Moonlight * Env.MoonTint * Env.Night);
        DrawIndexed(0, _groundCount);
        DrawIndexed(_groundCount, _visibleCount);
        if (particleCount > 0)
        {
            _progParticle.Use();
            SetCommon(_progParticle);
            SetLighting(_progParticle);
            _progParticle.Tex("uAtlas", 5, Atlas.Color.GlHandle, TextureTarget.Texture2DArray);
            gl.BindVertexArray(_partVao);
            gl.DrawArraysInstanced(PrimitiveType.Triangles, 0, 6, (uint)particleCount);
        }
        gl.Disable(EnableCap.Blend);
        gl.Disable(EnableCap.DepthTest);
        gl.DepthMask(true);
    }

    /// <summary>Grade (filmic, contrast, saturation, tint, vignette, weather veils) then FXAA into the caller's
    /// target.</summary>
    private void PassPost(int outFbo, ReadOnlySpan<int> viewport)
    {
        var gl = Gfx.Ctx;
        gl.BindVertexArray(_emptyVao);
        _ldr!.Bind();
        _progGrade.Use();
        _progGrade.Tex("uScene", 0, _scene!.Color);
        _progGrade.Tex("uNoise", 1, _noiseTex);
        _progGrade.Set("uGrade", Env.Grade);
        _progGrade.Set("uTint", Env.Tint);
        _progGrade.Set("uLift", Env.Lift);
        _progGrade.Set("uVeil", new Vector4(Env.Weather.Blizzard, Env.Weather.Dust, Env.Weather.Rain, Env.Time));
        _progGrade.Set("uVeilShape", new Vector2(Env.VeilScale, Env.VeilEdge)); // [rr-atmos]
        Fullscreen();
        gl.BindFramebuffer(FramebufferTarget.Framebuffer, (uint)outFbo);
        gl.Viewport(viewport[0], viewport[1], (uint)viewport[2], (uint)viewport[3]);
        var p = Fxaa ? _progFxaa : _progCopy;
        p.Use();
        p.Tex("uSrc", 0, _ldr.Color);
        Fullscreen();
    }
}
