using System.Numerics;
using System.Runtime.CompilerServices;
using BdvEngine.Rhi.Shaders;

namespace BdvEngine.Rhi;

/// <summary>[webgpu] Phase-A scene renderer on the RHI: the engine's OWN surface shaders (SurfaceGlsl lit / PBR / unlit and
/// the DepthShader shadow pass), translated by <see cref="GlslTranslator"/>, fed with the same uniforms MeshShader sets,
/// drawn through <see cref="GpuGlslProgram"/> on either backend. Covers static meshes (MeshComponent, LodComponent),
/// lights (sun + 31 point/spot), the sun shadow map (legacy and three.js filters, normal bias), materials (colour,
/// texture, normal/ORM/emissive/alpha maps, UV transform, cutout, transparency, sides), fog. Not yet (phase B):
/// skinned / instanced / custom-shader materials, sky gradient, particles, billboards, overlay layer, post-fx, 2D.</summary>
public sealed class RhiSceneRenderer : IDisposable
{
    private readonly GpuDevice _d;
    private readonly UniformRing _ring;
    private readonly GpuTextureUnits _units = new();
    private readonly RhiTextureBridge _tex;
    private readonly Dictionary<MaterialShading, GpuGlslProgram> _programs = new();
    private GpuGlslProgram? _depth;
    private GpuTexture? _shadow;
    private GpuSampler _shadowSampler = null!;
    private readonly ConditionalWeakTable<Mesh, GpuMesh> _meshes = new();
    private readonly List<(Matrix4x4 world, Mesh mesh, Material mat, bool cast, bool? recv)> _queue = new();
    private readonly List<(Matrix4x4 world, Mesh mesh, Material mat, bool? recv, float depth)> _transparent = new();
    private readonly List<(LightComponent lc, Matrix4x4 world, float score)> _lightCandidates = new();
    private readonly GpuLight[] _lights = new GpuLight[MeshShader.MaxLights];
    private int _lightCount;
    private long _frame;

    /// <summary>Draw calls issued last frame (shadow pass included).</summary>
    public int DrawCalls
    {
        get; private set;
    }
    /// <summary>Objects skipped last frame because their kind is not ported yet (skinned, instanced, custom shaders, ...).</summary>
    public int Unsupported
    {
        get; private set;
    }
    public static bool LogTranslation = true;

    private sealed class GpuMesh
    {
        public GpuBuffer Vb = null!;
        public GpuBuffer? Ib;
        public IndexFormat IndexFormat;
        public VertexBufferLayout[] Layout = null!;
        public string LayoutKey = "";
        public int Count;
        public PrimitiveTopology Topology;
    }

    public RhiSceneRenderer(GpuDevice d)
    {
        _d = d;
        _ring = new UniformRing(d, 8 << 20);
        _tex = new RhiTextureBridge(d);
        _shadowSampler = d.CreateSampler(SamplerDesc.Nearest(AddressMode.ClampToEdge));
    }

    private GpuGlslProgram Program(MaterialShading s)
    {
        if (_programs.TryGetValue(s, out var p))
            return p;
        var t0 = System.Diagnostics.Stopwatch.StartNew();
        // [integration] the frame variant this renderer binds: the sun's box map, no spot / point shadows, no probe
        p = GpuGlslProgram.Create(_d, "mesh_" + s.ToString().ToLowerInvariant(), SurfaceGlsl.StaticVert, SurfaceGlsl.Fragment(s, SurfaceFrame.Make(SurfaceFrame.SunBox, 0, false, false)));
        if (LogTranslation)
            Console.WriteLine($"[webgpu] translated engine shader mesh_{s.ToString().ToLowerInvariant()} in {t0.Elapsed.TotalMilliseconds:F0} ms ({p.Layout.Blocks.Count} blocks, {p.Layout.Textures.Count} textures, {p.Source.Issues.Count} notes)");
        _programs[s] = p;
        return p;
    }

    private GpuGlslProgram DepthProgram() => _depth ??= GpuGlslProgram.Create(_d, "depth_only", DepthShader.Vert, DepthShader.Frag);

    private GpuMesh Upload(Mesh m)
    {
        if (_meshes.TryGetValue(m, out var g))
            return g;
        g = new GpuMesh();
        var v = m.VertexData;
        g.Vb = _d.CreateBuffer(new BufferDesc((ulong)Math.Max(16, v.Length * 4), BufferUsage.Vertex | BufferUsage.CopyDst, "mesh.vb"));
        _d.WriteBuffer(g.Vb, 0, v);
        if (m.Indices16.Length > 0)
        {
            var idx = m.Indices16;
            g.Ib = _d.CreateBuffer(new BufferDesc((ulong)((idx.Length * 2 + 3) & ~3), BufferUsage.Index | BufferUsage.CopyDst, "mesh.ib16"));
            var padded = new ushort[(idx.Length + 1) & ~1];
            idx.CopyTo(padded);
            _d.WriteBuffer<ushort>(g.Ib, 0, padded);
            g.IndexFormat = IndexFormat.Uint16;
        }
        else if (m.Indices32.Length > 0)
        {
            g.Ib = _d.CreateBuffer(new BufferDesc((ulong)(m.Indices32.Length * 4), BufferUsage.Index | BufferUsage.CopyDst, "mesh.ib32"));
            _d.WriteBuffer(g.Ib, 0, m.Indices32);
            g.IndexFormat = IndexFormat.Uint32;
        }
        int stride = m.Stride * 4;
        var attrs = new List<VertexAttribute>
        {
            new(0, VertexFormat.Float32x3, 0), new(1, VertexFormat.Float32x3, 12), new(2, VertexFormat.Float32x2, 24),
        };
        if (m.IsSkinned)
        {
            attrs.Add(new(3, VertexFormat.Float32x4, 32));
            attrs.Add(new(4, VertexFormat.Float32x4, 48));
        }
        if (m.HasColors)
            attrs.Add(new((int)Mesh.ColorAttribLocation, VertexFormat.Float32x4, m.ColorOffset * 4));
        g.Layout = new[] { new VertexBufferLayout { Stride = stride, Attributes = attrs.ToArray() } };
        g.LayoutKey = $"s{stride}{(m.IsSkinned ? "k" : "")}{(m.HasColors ? "c" : "")}";
        g.Count = m.IndexCount > 0 ? m.IndexCount : m.VertexCount;
        g.Topology = m.Primitive switch
        {
            Silk.NET.OpenGL.PrimitiveType.Lines => PrimitiveTopology.LineList,
            Silk.NET.OpenGL.PrimitiveType.LineStrip => PrimitiveTopology.LineStrip,
            Silk.NET.OpenGL.PrimitiveType.Points => PrimitiveTopology.PointList,
            Silk.NET.OpenGL.PrimitiveType.TriangleStrip => PrimitiveTopology.TriangleStrip,
            _ => PrimitiveTopology.TriangleList,
        };
        _meshes.Add(m, g);
        return g;
    }

    // ── collection (MeshRenderer.Collect, static subset) ──

    private int _unsupported;

    private void Collect(SimObject o, Vector3 camPos)
    {
        if (!o.Visible)
            return;
        var comps = o.Components;
        for (int i = 0; i < comps.Count; i++)
        {
            switch (comps[i])
            {
                case MeshComponent mc:
                    if (mc.Material.HasCustomShader)
                    {
                        _unsupported++;
                        break;
                    }
                    _queue.Add((o.BakedWorldMatrix, mc.Mesh, mc.Material, mc.CastShadows ?? mc.Material.CastShadows, mc.ReceiveShadows));
                    break;
                case LodComponent lod:
                    {
                        var world = o.BakedWorldMatrix;
                        float dist = Vector3.Distance(camPos, world.Translation);
                        float scale = MathF.Max(new Vector3(world.M11, world.M12, world.M13).Length(), 1e-4f);
                        if (lod.Select(dist, scale, out var lm, out var lmat) && !lmat.HasCustomShader)
                            _queue.Add((world, lm, lmat, lmat.CastShadows, null));
                        break;
                    }
                case LightComponent lc:
                    _lightCandidates.Add((lc, o.BakedWorldMatrix, 0f));
                    break;
                case SkinnedMeshComponent or InstancedMeshComponent or ParticleSystem3D or BillboardComponent:
                    _unsupported++;
                    break;
            }
        }
        var ch = o.Children;
        for (int i = 0; i < ch.Count; i++)
            Collect(ch[i], camPos);
    }

    private static GpuLight ToGpu(LightComponent lc, in Matrix4x4 world)
    {
        float half = MathF.Max(lc.SpotAngle, 0.1f) * 0.5f * MathF.PI / 180f;
        float inner = half * (1f - Math.Clamp(lc.SpotPenumbra, 0f, 1f));
        var dir = lc.Type == LightType.Spot ? Vector3.Normalize(Vector3.TransformNormal(lc.Direction, world)) : Vector3.Zero;
        return new GpuLight
        {
            Type = lc.Type switch { LightType.Point => 1, LightType.Spot => 2, _ => 0 },
            Vec = lc.Type == LightType.Directional ? Vector3.Normalize(-lc.Direction) : world.Translation,
            Color = lc.Color * lc.Intensity,
            Range = lc.Range,
            Decay = lc.Falloff == LightFalloff.Physical ? MathF.Max(0.51f, lc.Decay) : 0f,   // [malleus-kernel] LightComponent.Decay
            Dir = dir,
            Cone = new Vector2(MathF.Cos(half), MathF.Cos(inner)),
        };
    }

    // ── frame ──

    /// <summary>Render the scene into <paramref name="color"/>/<paramref name="depth"/> (GL-oriented targets).</summary>
    public void Render(GpuCommandEncoder enc, Scene scene, Camera cam, WorldEnvironment env, GpuTexture color, GpuTexture depth, int vw, int vh)
    {
        _frame++;
        _queue.Clear();
        _transparent.Clear();
        _lightCandidates.Clear();
        _unsupported = 0;
        DrawCalls = 0;
        _lightCount = 0;
        _lights[_lightCount++] = new GpuLight { Type = 0, Vec = Vector3.Normalize(-env.Sun.Direction), Color = env.Sun.Color };
        Collect(scene.Root, cam.Position);
        for (int i = 0; i < _lightCandidates.Count; i++)
        {
            var (lc, world, _) = _lightCandidates[i];
            float score = lc.Type == LightType.Directional ? float.MinValue : Vector3.Distance(cam.Position, world.Translation) / MathF.Max(lc.Range, 0.01f) - lc.Priority;
            _lightCandidates[i] = (lc, world, score);
        }
        if (_lightCandidates.Count > MeshShader.MaxLights - 1)
            _lightCandidates.Sort(static (a, b) => a.score.CompareTo(b.score));
        foreach (var (lc, world, _) in _lightCandidates)
        {
            if (_lightCount >= MeshShader.MaxLights)
                break;
            _lights[_lightCount++] = ToGpu(lc, world);
        }
        Unsupported = _unsupported;

        var proj = cam.ProjectionMatrix(vw, vh);
        var view = cam.ViewMatrix;
        var camFrustum = new Frustum(view * proj);

        // ── shadow pass ──
        var sc = env.Shadows;
        bool shadows = sc.Enabled && _queue.Count > 0;
        Matrix4x4 lvp = Matrix4x4.Identity;
        if (shadows)
        {
            lvp = ShadowMap.ComputeLightViewProj(sc.Focus ?? cam.Target, env.Sun.Direction, sc.Distance, sc.Resolution, sc.Near, sc.Far, sc.LightDistance, sc.SnapToTexels, sc.DistanceY);
            if (sc.Filter == ShadowFilter.Three)
                lvp *= new Matrix4x4(1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 2, 0, 0, 0, -1, 1);
            ShadowPass(enc, lvp, sc.Resolution, env);
        }

        // ── main pass ──
        var frame = new FrameParams(proj, view, cam.Position, env.Ambient, _lights, _lightCount,
            shadowsOn: shadows, lightViewProj: lvp, shadowBias: sc.Bias,
            shadowTexel: shadows ? 1f / sc.Resolution : 0f, shadowSoftness: sc.SoftnessTexels, shadowStrength: sc.Strength,
            sky: env.SkyGradient, fog: env.Fog, sunToward: Vector3.Normalize(-env.Sun.Direction), sunTint: env.Sun.Color,
            ambientGround: env.AmbientGround, envSky: env.Reflections.Sky, envGround: env.Reflections.Ground, envSpecular: env.Reflections.Intensity,
            toonBands: env.ToonBands, toonSoft: env.ToonSoftness, envDielectric: env.Reflections.Dielectric, ambientCube: env.AmbientCube, hdrOut: false)
        {
            ShadowNormalBias = sc.NormalBias,
            ShadowFilter = (int)sc.Filter,
            ThreeAlpha = env.Transparency.ThreeAlpha,
        };
        var sky = env.Sky;
        var pass = enc.BeginRenderPass(new RenderPassDesc
        {
            Color = new[] { new ColorAttachment(color.View, LoadAction.Clear, new Vector4(sky, 1f)) },
            Depth = new DepthAttachment(depth.View, LoadAction.Clear, 1f),
            Label = "scene",
        });
        _framed.Clear();
        var colorFmt = new[] { color.Format };
        Material? lastMat = null;
        GpuGlslProgram? lastProg = null;
        foreach (var r in _queue)
        {
            if (env.Culling && r.mesh.FrustumCulled && !camFrustum.Intersects(Frustum.TransformBounds(new Bounds(r.mesh.BoundsMin, r.mesh.BoundsMax), r.world)))
                continue;
            if (r.mat.IsTransparent)
            {
                _transparent.Add((r.world, r.mesh, r.mat, r.recv, Vector3.DistanceSquared(cam.Position, r.world.Translation)));
                continue;
            }
            Draw(pass, r.world, r.mesh, r.mat, r.recv, frame, colorFmt, depth.Format, shadows, ref lastMat, ref lastProg);
        }
        _transparent.Sort(static (a, b) => b.depth.CompareTo(a.depth));
        foreach (var t in _transparent)
            Draw(pass, t.world, t.mesh, t.mat, t.recv, frame, colorFmt, depth.Format, shadows, ref lastMat, ref lastProg);
        pass.End();
        _ring.Flush();
        _ring.NextFrame();
    }

    private readonly HashSet<GpuGlslProgram> _framed = new();

    private void Draw(GpuRenderPass pass, in Matrix4x4 world, Mesh mesh, Material mat, bool? recv, in FrameParams frame, GpuFormat[] colorFmt, GpuFormat depthFmt, bool shadows,
                      ref Material? lastMat, ref GpuGlslProgram? lastProg)
    {
        var p = Program(mat.Shading);
        var gm = Upload(mesh);
        if (_framed.Add(p))
            SetFrame(p, frame);
        var nrm = Matrix4x4.Invert(world, out var inv) ? Matrix4x4.Transpose(inv) : world;
        var hh = H(p);
        p.SetUniform(hh.Model, world);
        p.SetUniform(hh.Normal, nrm);
        if (!ReferenceEquals(mat, lastMat) || !ReferenceEquals(p, lastProg) || recv != null)
        {
            BindMaterial(p, mat, recv);
            lastMat = recv == null ? mat : null;
            lastProg = p;
        }
        if (shadows)
            _units.Set(ShadowMap.ShadowTextureUnit, _shadow!.View, _shadowSampler);
        bool front = mat.CullsFront;
        var state = new GpuGlslProgram.PipelineState
        {
            Buffers = gm.Layout,
            BuffersKey = gm.LayoutKey,
            ColorFormats = colorFmt,
            DepthFormat = depthFmt,
            Blend = mat.Blend switch
            {
                BlendMode.Alpha or BlendMode.Additive when mat.CustomBlend is { } cb => Custom(cb),   // [wyrdmark-fp-look]
                BlendMode.Alpha => GpuBlendState.AlphaBlend,
                BlendMode.Additive => GpuBlendState.Additive,
                _ => null,
            },
            Cull = mat.DoubleSided ? CullMode.None : front ? CullMode.Front : CullMode.Back,
            FrontFace = world.GetDeterminant() < 0 ? FrontFace.Cw : FrontFace.Ccw,
            DepthWrite = mat.WritesDepth,
            DepthCompare = mat.DepthTest ? CompareFunction.LessEqual : CompareFunction.Always,
            Topology = gm.Topology,
        };
        var pipe = p.Pipeline(state);
        pass.SetPipeline(pipe);
        pass.SetVertexBuffer(0, gm.Vb);
        p.Bind(pass, pipe, _ring, _units, 1, _frame);
        IssueDraw(pass, mesh, gm);
    }

    /// <summary>[wyrdmark-fp-look] Material.CustomBlend (three's Subtractive / Multiply / Custom) on this A/B renderer too; MIN / MAX
    /// take One / One (WebGPU's rule; GL ignores their factors).</summary>
    private static GpuBlendState Custom(BlendState cb)
    {
        static GpuBlendFactor F(BlendFactor f) => f switch
        {
            BlendFactor.Zero => GpuBlendFactor.Zero,
            BlendFactor.One => GpuBlendFactor.One,
            BlendFactor.SrcColor => GpuBlendFactor.Src,
            BlendFactor.OneMinusSrcColor => GpuBlendFactor.OneMinusSrc,
            BlendFactor.SrcAlpha => GpuBlendFactor.SrcAlpha,
            BlendFactor.OneMinusSrcAlpha => GpuBlendFactor.OneMinusSrcAlpha,
            BlendFactor.DstAlpha => GpuBlendFactor.DstAlpha,
            BlendFactor.OneMinusDstAlpha => GpuBlendFactor.OneMinusDstAlpha,
            BlendFactor.DstColor => GpuBlendFactor.Dst,
            BlendFactor.OneMinusDstColor => GpuBlendFactor.OneMinusDst,
            BlendFactor.SrcAlphaSaturate => GpuBlendFactor.SrcAlphaSaturated,
            BlendFactor.ConstantColor or BlendFactor.ConstantAlpha => GpuBlendFactor.Constant,
            _ => GpuBlendFactor.OneMinusConstant,
        };
        static BlendOperation O(BlendEquation e) => e switch
        {
            BlendEquation.Subtract => BlendOperation.Subtract,
            BlendEquation.ReverseSubtract => BlendOperation.ReverseSubtract,
            BlendEquation.Min => BlendOperation.Min,
            BlendEquation.Max => BlendOperation.Max,
            _ => BlendOperation.Add,
        };
        static GpuBlendComponent C(BlendFactor s, BlendFactor d, BlendEquation e)
            => e is BlendEquation.Min or BlendEquation.Max ? new(GpuBlendFactor.One, GpuBlendFactor.One, O(e)) : new(F(s), F(d), O(e));
        return new GpuBlendState { Color = C(cb.Src, cb.Dst, cb.Equation), Alpha = C(cb.SrcAlpha, cb.DstAlpha, cb.EquationAlpha) };
    }

    private void IssueDraw(GpuRenderCommands pass, Mesh mesh, GpuMesh gm)
    {
        int first = Math.Min(mesh.DrawStart, gm.Count), n = gm.Count - first;
        if (mesh.DrawCount >= 0 && mesh.DrawCount < n)
            n = mesh.DrawCount;
        if (n <= 0)
            return;
        if (gm.Ib != null)
        {
            pass.SetIndexBuffer(gm.Ib, gm.IndexFormat);
            pass.DrawIndexed(n, 1, first);
        }
        else
            pass.Draw(n, 1, first);
        DrawCalls++;
    }

    private void ShadowPass(GpuCommandEncoder enc, in Matrix4x4 lvp, int res, WorldEnvironment env)
    {
        if (_shadow == null || _shadow.Width != res)
        {
            _shadow?.Dispose();
            _shadow = _d.CreateTexture(TextureDesc.D2(res, res, GpuFormat.Depth32Float, TextureUsage.RenderTarget | TextureUsage.Sampled, label: "sun-shadow"));
        }
        var dp = DepthProgram();
        dp.SetUniform(dp.Handle("u_lightViewProj"), lvp);
        var lightFrustum = new Frustum(lvp);
        var pass = enc.BeginRenderPass(new RenderPassDesc { Depth = new DepthAttachment(_shadow.View, LoadAction.Clear, 1f), Label = "shadow" });
        // GL clamps the shadow map to a border of depth 1 ("lit"); WebGPU has no border colour. Keep the outermost texel
        // ring at the clear value instead, so a clamp-to-edge lookup outside the box reads "lit" too.
        pass.SetScissor(1, 1, res - 2, res - 2);
        foreach (var r in _queue)
        {
            if (!r.cast)
                continue;
            if (env.Culling && r.mesh.FrustumCulled && !lightFrustum.Intersects(Frustum.TransformBounds(new Bounds(r.mesh.BoundsMin, r.mesh.BoundsMax), r.world)))
                continue;
            var gm = Upload(r.mesh);
            if (gm.Topology is not (PrimitiveTopology.TriangleList or PrimitiveTopology.TriangleStrip))
                continue;
            dp.SetUniform(dp.Handle("u_model"), r.world);
            dp.SetUniform(dp.Handle("u_alphaCutoff"), r.mat.EffectiveCutoff);
            if (r.mat.DiffuseTexture is { } dt)
            {
                var (v, s) = _tex.Get(dt);
                _units.Set(0, v, s);
            }
            else
            {
                var (v, s) = _tex.White;
                _units.Set(0, v, s);
            }
            dp.SetUniform("u_diffuse", 0);
            var state = new GpuGlslProgram.PipelineState
            {
                Buffers = gm.Layout,
                BuffersKey = gm.LayoutKey,
                ColorFormats = Array.Empty<GpuFormat>(),
                DepthFormat = _shadow.Format,
                Cull = r.mat.DoubleSided || r.mat.ShadowDoubleSided ? CullMode.None : (r.mat.CullsFront ? CullMode.Back : CullMode.Front),
                FrontFace = r.world.GetDeterminant() < 0 ? FrontFace.Cw : FrontFace.Ccw,
                DepthWrite = true,
                DepthCompare = CompareFunction.LessEqual,
                Topology = gm.Topology,
            };
            var pipe = dp.Pipeline(state);
            pass.SetPipeline(pipe);
            pass.SetVertexBuffer(0, gm.Vb);
            dp.Bind(pass, pipe, _ring, _units, 1, _frame);
            IssueDraw(pass, r.mesh, gm);
        }
        pass.End();
    }

    // ── uniforms: MeshShader.SetSurfaceFrame / SurfaceGlsl.BindMaterial, against the bridge ──

    private static readonly string[] NType = Names("u_lightType"), NVec = Names("u_lightVec"), NColor = Names("u_lightColor"),
        NRange = Names("u_lightRange"), NDecay = Names("u_lightDecay"), NDir = Names("u_lightDir"), NCone = Names("u_lightCone");
    private static string[] Names(string b)
    {
        var a = new string[MeshShader.MaxLights];
        for (int i = 0; i < a.Length; i++)
            a[i] = $"{b}[{i}]";
        return a;
    }

    private static void SetFrame(GpuGlslProgram s, in FrameParams f)
    {
        s.SetUniform("u_proj", f.Proj);
        s.SetUniform("u_view", f.View);
        // SetLights
        s.SetUniform("u_ambientColor", f.Ambient);
        s.SetUniform("u_hemiAmbient", f.AmbientGround.HasValue ? 1 : 0);
        s.SetUniform("u_ambientGround", f.AmbientGround ?? f.Ambient);
        var cube = f.AmbientCube;
        s.SetUniform("u_hasAmbCube", cube != null ? 1 : 0);
        if (cube != null)
        {
            s.SetUniform("u_ambPX", cube.PosX);
            s.SetUniform("u_ambNX", cube.NegX);
            s.SetUniform("u_ambPY", cube.PosY);
            s.SetUniform("u_ambNY", cube.NegY);
            s.SetUniform("u_ambPZ", cube.PosZ);
            s.SetUniform("u_ambNZ", cube.NegZ);
        }
        s.SetUniform("u_envSky", f.EnvSky);
        s.SetUniform("u_envGround", f.EnvGround);
        s.SetUniform("u_envSpecular", f.EnvSpecular);
        s.SetUniform("u_envDielectric", f.EnvDielectric);
        s.SetUniform("u_viewPos", f.ViewPos);
        bool ortho = MathF.Abs(f.Proj.M44 - 1f) < 1e-4f && MathF.Abs(f.Proj.M34) < 1e-4f;
        s.SetUniform("u_orthoViewDir", ortho ? Vector3.Normalize(new Vector3(f.View.M13, f.View.M23, f.View.M33)) : Vector3.Zero);
        s.SetUniform("u_toonBands", (float)f.ToonBands);
        s.SetUniform("u_toonSoft", f.ToonSoft);
        s.SetUniform("u_lightCount", f.LightCount);
        for (int i = 0; i < f.LightCount; i++)
        {
            var l = f.Lights[i];
            s.SetUniform(NType[i], l.Type);
            s.SetUniform(NVec[i], l.Vec);
            s.SetUniform(NColor[i], l.Color);
            s.SetUniform(NRange[i], l.Range);
            s.SetUniform(NDecay[i], l.Decay);
            if (l.Type == 2)
            {
                s.SetUniform(NDir[i], l.Dir);
                s.SetUniform(NCone[i], l.Cone);
            }
        }
        // SetShadow
        s.SetUniform("u_shadowOn", f.ShadowsOn ? 1 : 0);
        if (f.ShadowsOn)
        {
            s.SetUniform("u_lightViewProj", f.LightViewProj);
            s.SetUniform("u_shadowMap", ShadowMap.ShadowTextureUnit);
            s.SetUniform("u_shadowBias", f.ShadowBias);
            s.SetUniform("u_shadowTexel", f.ShadowTexel);
            s.SetUniform("u_shadowSoft", f.ShadowSoftness);
            s.SetUniform("u_shadowStrength", f.ShadowStrength);
            s.SetUniform("u_shadowNormalBias", f.ShadowNormalBias);
            s.SetUniform("u_shadowFilter", f.ShadowFilter);
        }
        // SetSkyFog
        bool fogOn = f.Fog is { Enabled: true };
        s.SetUniform("u_fogOn", fogOn ? 1 : 0);
        if (fogOn)
        {
            var fog = f.Fog!;
            s.SetUniform("u_fogDensity", fog.Density);
            s.SetUniform("u_fogUseSky", fog.UseSkyColor && f.Sky is { Enabled: true } ? 1 : 0);
            s.SetUniform("u_fogColor", fog.Color);
            var sky = f.Sky ?? new SkySettings();
            s.SetUniform("u_skyHorizon", sky.Horizon);
            s.SetUniform("u_skyZenith", sky.Zenith);
            s.SetUniform("u_skyGround", sky.Ground);
            s.SetUniform("u_sunDir", f.SunToward);
            s.SetUniform("u_sunTint", f.SunTint);
            s.SetUniform("u_sunGlow", sky.SunGlow);
        }
        s.SetUniform("u_hdrOut", f.HdrOut ? 1 : 0);
        // SetOutput
        s.SetUniform("u_outMode", f.OutTransform ? 1 : 0);
        s.SetUniform("u_threeAlpha", f.ThreeAlpha ? 1 : 0);
    }

    /// <summary>Resolved uniform handles of one surface program (GL's cached locations): per-draw uniform writes are then
    /// plain stores into the CPU block, no name lookups.</summary>
    private sealed class SurfaceHandles
    {
        public readonly GpuGlslProgram.UniformHandle Model, Normal, Color, Cutoff, Flags, UvT, Metallic, Rough, Flat, EnvI, Emissive,
            Diffuse, HasNormal, NormalMap, NormalScale, HasOrm, OrmMap, Ao, HasEm, EmMap, AlphaMap;
        public SurfaceHandles(GpuGlslProgram p)
        {
            Model = p.Handle("u_model");
            Normal = p.Handle("u_normalMatrix");
            Color = p.Handle("u_color");
            Cutoff = p.Handle("u_alphaCutoff");
            Flags = p.Handle("u_matFlags");
            UvT = p.Handle("u_uvTransform");
            Metallic = p.Handle("u_metallic");
            Rough = p.Handle("u_roughness");
            Flat = p.Handle("u_flatShading");
            EnvI = p.Handle("u_envIntensity");
            Emissive = p.Handle("u_emissive");
            Diffuse = p.Handle("u_diffuse");
            HasNormal = p.Handle("u_hasNormalMap");
            NormalMap = p.Handle("u_normalMap");
            NormalScale = p.Handle("u_normalScale");
            HasOrm = p.Handle("u_hasOrmMap");
            OrmMap = p.Handle("u_ormMap");
            Ao = p.Handle("u_aoStrength");
            HasEm = p.Handle("u_hasEmissiveMap");
            EmMap = p.Handle("u_emissiveMap");
            AlphaMap = p.Handle("u_alphaMap");
        }
    }
    private readonly Dictionary<GpuGlslProgram, SurfaceHandles> _handles = new();
    private SurfaceHandles H(GpuGlslProgram p)
    {
        if (!_handles.TryGetValue(p, out var h))
            _handles[p] = h = new SurfaceHandles(p);
        return h;
    }

    private void BindMaterial(GpuGlslProgram s, Material m, bool? recv)
    {
        var h = H(s);
        s.SetUniform(h.Color, m.ColorLinear);
        s.SetUniform(h.Cutoff, m.EffectiveCutoff);
        s.SetUniform(h.Flags, SurfaceGlsl.MaterialFlags(m, recv));
        s.SetUniform(h.UvT, new Vector4(m.UvScale.X, m.UvScale.Y, m.UvOffset.X, m.UvOffset.Y));
        s.SetUniform(h.Metallic, m.Metallic);
        s.SetUniform(h.Rough, m.Roughness);
        s.SetUniform(h.Flat, m.FlatShading ? 1 : 0);
        s.SetUniform(h.EnvI, m.EnvIntensity);
        s.SetUniform(h.Emissive, m.Emissive * m.EmissiveIntensity);
        Unit(SurfaceGlsl.UnitDiffuse, m.DiffuseTexture);
        s.SetUniform(h.Diffuse, SurfaceGlsl.UnitDiffuse);
        s.SetUniform(h.HasNormal, m.NormalTexture != null ? 1 : 0);
        s.SetUniform(h.NormalMap, SurfaceGlsl.UnitNormal);
        s.SetUniform(h.NormalScale, m.NormalScale);
        Unit(SurfaceGlsl.UnitNormal, m.NormalTexture);
        s.SetUniform(h.HasOrm, m.OrmTexture != null ? 1 : 0);
        s.SetUniform(h.OrmMap, SurfaceGlsl.UnitOrm);
        s.SetUniform(h.Ao, m.AoStrength);
        Unit(SurfaceGlsl.UnitOrm, m.OrmTexture);
        s.SetUniform(h.HasEm, m.EmissiveTexture != null ? 1 : 0);
        s.SetUniform(h.EmMap, SurfaceGlsl.UnitEmissive);
        Unit(SurfaceGlsl.UnitEmissive, m.EmissiveTexture);
        if (m.AlphaMap is { } am)
        {
            s.SetUniform(h.AlphaMap, SurfaceGlsl.UnitAlphaMap);
            Unit(SurfaceGlsl.UnitAlphaMap, am);
        }
    }

    private void Unit(int unit, Texture? t)
    {
        var (v, s) = t != null ? _tex.Get(t) : _tex.White;
        _units.Set(unit, v, s);
    }

    public void Dispose()
    {
        foreach (var p in _programs.Values)
            p.Dispose();
        _depth?.Dispose();
        _shadow?.Dispose();
        _shadowSampler.Dispose();
        _ring.Dispose();
        _tex.Dispose();
    }
}

/// <summary>[webgpu] Phase-A texture interop: engine <see cref="Texture"/>s still live in a (hidden) GL context — every
/// loader, procedural painter and font atlas keeps working unchanged — and are copied to the RHI device on first use
/// (glGetTexImage per mip level). Static textures only: a texture updated after its first use keeps its first image
/// (phase B gives Texture a backend-neutral GpuTexture).</summary>
public sealed unsafe class RhiTextureBridge : IDisposable
{
    private readonly GpuDevice _d;
    private readonly Dictionary<uint, (GpuTexture tex, GpuSampler sampler)> _cache = new();
    private (GpuTexture tex, GpuSampler sampler)? _white;

    public RhiTextureBridge(GpuDevice d)
    {
        _d = d;
    }

    public (GpuTextureView view, GpuSampler sampler) White
    {
        get
        {
            if (_white == null)
            {
                var t = _d.CreateTexture(TextureDesc.D2(2, 2, GpuFormat.Rgba8Unorm, TextureUsage.Sampled | TextureUsage.CopyDst, label: "white"));
                var px = new byte[16];
                Array.Fill(px, (byte)255);
                _d.WriteTexture(t, px);
                _white = (t, _d.CreateSampler(SamplerDesc.Nearest(AddressMode.Repeat)));
            }
            return (_white.Value.tex.View, _white.Value.sampler);
        }
    }

    public (GpuTextureView view, GpuSampler sampler) Get(Texture t)
    {
        // A GL device shares the engine's context: use the texture in place? Its sampling state lives on the GL texture
        // object, but the RHI GL backend binds sampler objects — copy like WebGPU to keep one path.
        if (_cache.TryGetValue(t.GlHandle, out var e))
            return (e.tex.View, e.sampler);
        var gl = Gfx.Gl;
        if (gl == null || t.IsArray || t.Type != TexelType.UnsignedByte)
            return White;
        gl.BindTexture(Silk.NET.OpenGL.TextureTarget.Texture2D, t.GlHandle);
        var levels = new List<(int w, int h, byte[] px)>();
        for (int level = 0; level < 16; level++)
        {
            gl.GetTexLevelParameter(Silk.NET.OpenGL.TextureTarget.Texture2D, level, Silk.NET.OpenGL.GetTextureParameter.TextureWidth, out int w);
            gl.GetTexLevelParameter(Silk.NET.OpenGL.TextureTarget.Texture2D, level, Silk.NET.OpenGL.GetTextureParameter.TextureHeight, out int h);
            if (w <= 0 || h <= 0)
                break;
            var px = new byte[w * h * 4];
            gl.PixelStore(Silk.NET.OpenGL.PixelStoreParameter.PackAlignment, 1);
            fixed (byte* p = px)
                gl.GetTexImage(Silk.NET.OpenGL.TextureTarget.Texture2D, level, Silk.NET.OpenGL.PixelFormat.Rgba, Silk.NET.OpenGL.PixelType.UnsignedByte, p);
            levels.Add((w, h, px));
            if (w == 1 && h == 1)
                break;
            if (t.Options is { Mipmaps: false } || t.Options == null && level == 0 && !IsPow2(w))
                break;
        }
        gl.BindTexture(Silk.NET.OpenGL.TextureTarget.Texture2D, 0);
        if (levels.Count == 0)
            return White;
        var o = t.Options;
        bool mips = levels.Count > 1;
        var tex = _d.CreateTexture(TextureDesc.D2(levels[0].w, levels[0].h, t.IsSrgb ? GpuFormat.Rgba8UnormSrgb : GpuFormat.Rgba8Unorm,
            TextureUsage.Sampled | TextureUsage.CopyDst, levels.Count, label: t.Name));
        for (int i = 0; i < levels.Count; i++)
            _d.WriteTexture(tex, levels[i].px, levels[i].w * 4, 0, 0, levels[i].w, levels[i].h, i);
        static AddressMode A(TextureWrap w) => w switch
        {
            TextureWrap.Clamp => AddressMode.ClampToEdge,
            TextureWrap.Mirror => AddressMode.MirrorRepeat,
            _ => AddressMode.Repeat
        };
        SamplerDesc sd;
        if (o == null)
        {
            // legacy LoadFromAsset / UploadRgba: nearest, repeat when power-of-two (else clamp)
            var a = IsPow2(levels[0].w) && IsPow2(levels[0].h) ? AddressMode.Repeat : AddressMode.ClampToEdge;
            sd = SamplerDesc.Nearest(a);
        }
        else
        {
            var f = o.Smooth ? FilterMode.Linear : FilterMode.Nearest;
            sd = new SamplerDesc
            {
                MinFilter = f,
                MagFilter = f,
                MipFilter = mips && o.Smooth ? FilterMode.Linear : FilterMode.Nearest,
                AddressU = A(o.Wrap),
                AddressV = A(o.WrapT ?? o.Wrap),
                AddressW = A(o.Wrap),
                LodMin = 0,
                LodMax = mips ? levels.Count : 0,
                MaxAnisotropy = (int)MathF.Max(1, o.Anisotropy),
            };
        }
        var smp = _d.CreateSampler(sd);
        _cache[t.GlHandle] = (tex, smp);
        return (tex.View, smp);
    }

    private static bool IsPow2(int v) => v > 0 && (v & (v - 1)) == 0;

    public void Dispose()
    {
        foreach (var (t, s) in _cache.Values)
        {
            t.Dispose();
            s.Dispose();
        }
        if (_white is { } w)
        {
            w.tex.Dispose();
            w.sampler.Dispose();
        }
    }
}
