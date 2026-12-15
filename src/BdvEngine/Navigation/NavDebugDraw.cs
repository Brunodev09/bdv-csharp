// [wyrdmark-nav] The navigation debug view: the resident tiles of one agent type drawn over the world — walkable polygons tinted
// by area (each rectangle its own shade, Recast-style), walls / ledges, portals, crossings into the neighbour tile, tile bounds,
// auto and game links as arcs, and a crowd's agents (body circles coloured by state, facing, the path being walked).
// Rebuilds the static part when a tile is installed (NavWorld.TileInstalled), the dynamic part every frame.
using System.Numerics;

namespace BdvEngine.Navigation;

public sealed class NavDebugDraw : IDisposable
{
    public readonly NavWorld Nav;
    public readonly World World;
    public NavCrowd? Crowd;
    /// <summary>Agent type whose tiles are drawn (change it and call <see cref="Invalidate"/>).</summary>
    public int Type;
    public bool Polygons = true, Walls = true, Portals = true, Crossings = true, TileBounds = true, Links = true, Agents = true, Paths = true;
    /// <summary>Height above the floor (m) so the overlay does not z-fight the ground.</summary>
    public float Lift = 0.08f;
    /// <summary>Fill opacity.</summary>
    public float Alpha = 0.32f;

    private SimObject? _fill, _lines, _dyn;
    private LineComponent? _dynLines;
    private float[] _dynPos = new float[6 * 4096], _dynCol = new float[8 * 4096];
    private bool _dirty = true;
    private readonly Action<int, int> _onTile;
    private readonly Material _fillMat, _lineMat, _dynMat;

    public NavDebugDraw(World world, NavWorld nav, int type, NavCrowd? crowd = null)
    {
        World = world;
        Nav = nav;
        Type = type;
        Crowd = crowd;
        _onTile = (_, _) => _dirty = true;
        nav.TileInstalled += _onTile;
        _fillMat = Materials.New(null, Color.White).AsUnlit();
        _fillMat.Blend = BlendMode.Alpha;
        _fillMat.DoubleSided = true;
        _fillMat.DepthWrite = false;
        _fillMat.CastShadows = false;
        _fillMat.ReceiveShadows = false;
        _fillMat.PolygonOffset = new Vector2(-1, -2);
        _lineMat = Materials.New(null, Color.White).AsUnlit();
        _lineMat.Blend = BlendMode.Alpha;
        _lineMat.DepthWrite = false;
        _dynMat = Materials.New(null, Color.White).AsUnlit();
        _dynMat.Blend = BlendMode.Alpha;
        _dynMat.DepthWrite = false;
    }

    public void Invalidate() => _dirty = true;

    /// <summary>Main thread, once per frame.</summary>
    public void Update()
    {
        if (_dirty)
        {
            _dirty = false;
            RebuildStatic();
        }
        UpdateDynamic();
    }

    // ── colours (linear RGBA) ──
    private static Vector4 AreaColor(byte area) => area switch
    {
        NavArea.Ground => new Vector4(0.10f, 0.55f, 0.95f, 1),
        NavArea.Shallow => new Vector4(0.10f, 0.85f, 0.85f, 1),
        NavArea.Water => new Vector4(0.05f, 0.20f, 0.90f, 1),
        NavArea.Door => new Vector4(1.00f, 0.55f, 0.05f, 1),
        NavArea.Road => new Vector4(0.80f, 0.70f, 0.30f, 1),
        NavArea.Hazard => new Vector4(0.95f, 0.10f, 0.10f, 1),
        _ => new Vector4(0.6f, 0.3f, 0.9f, 1),
    };

    private void RebuildStatic()
    {
        if (_fill != null)
        {
            World.Scene.RemoveObject(_fill);
            _fill = null;
        }
        if (_lines != null)
        {
            World.Scene.RemoveObject(_lines);
            _lines = null;
        }
        var verts = new List<float>();
        var idx = new List<uint>();
        var lp = new List<float>();
        var lc = new List<float>();
        void Line(Vector3 a, Vector3 b, Vector4 c)
        {
            lp.Add(a.X);
            lp.Add(a.Y);
            lp.Add(a.Z);
            lp.Add(b.X);
            lp.Add(b.Y);
            lp.Add(b.Z);
            for (int k = 0; k < 2; k++)
            {
                lc.Add(c.X);
                lc.Add(c.Y);
                lc.Add(c.Z);
                lc.Add(c.W);
            }
        }
        var up = new Vector3(0, Lift, 0);
        foreach (var tile in Nav.TilesOf(Type))
        {
            for (int p = 0; p < tile.PolyCount; p++)
            {
                tile.PolyRect(p, out float x0, out float z0, out float x1, out float z1);
                if (Polygons)
                {
                    var col = AreaColor(tile.PolyArea(p));
                    // each rectangle its own shade (a stable hash): the decomposition reads at a glance
                    uint h = (uint)(p * 2654435761u ^ (uint)tile.Tx * 40503u ^ (uint)tile.Tz * 9973u);
                    float shade = 0.65f + 0.35f * ((h >> 8) & 255) / 255f;
                    col = new Vector4(col.X * shade, col.Y * shade, col.Z * shade, Alpha);
                    // subdivide ~1 m so the fill follows the ground
                    int nx = Math.Max(1, (int)MathF.Ceiling((x1 - x0) / 1f)), nz = Math.Max(1, (int)MathF.Ceiling((z1 - z0) / 1f));
                    uint baseV = (uint)(verts.Count / 12);
                    for (int j = 0; j <= nz; j++)
                        for (int i = 0; i <= nx; i++)
                        {
                            float x = x0 + (x1 - x0) * i / nx, z = z0 + (z1 - z0) * j / nz;
                            float y = tile.FloorY(p, Math.Clamp(x, x0 + 0.01f, x1 - 0.01f), Math.Clamp(z, z0 + 0.01f, z1 - 0.01f)) + Lift;
                            verts.Add(x);
                            verts.Add(y);
                            verts.Add(z);
                            verts.Add(0);
                            verts.Add(1);
                            verts.Add(0);
                            verts.Add(0);
                            verts.Add(0);
                            verts.Add(col.X);
                            verts.Add(col.Y);
                            verts.Add(col.Z);
                            verts.Add(col.W);
                        }
                    for (int j = 0; j < nz; j++)
                        for (int i = 0; i < nx; i++)
                        {
                            uint a = baseV + (uint)(j * (nx + 1) + i), b = a + 1, c = a + (uint)(nx + 1), d = c + 1;
                            idx.Add(a);
                            idx.Add(c);
                            idx.Add(b);
                            idx.Add(b);
                            idx.Add(c);
                            idx.Add(d);
                        }
                }
                var (fe, ec) = tile.PolyEdges(p);
                for (int e = fe; e < fe + ec; e++)
                {
                    int kind = tile.EdgeKind(e);
                    tile.EdgeWorld(p, e, out var a, out var b);
                    if (kind == -2 && Walls)
                        Line(a + up * 1.5f, b + up * 1.5f, new Vector4(1f, 0.12f, 0.08f, 0.95f));
                    else if (kind == -1 && Crossings)
                        Line(a + up * 1.5f, b + up * 1.5f, new Vector4(1f, 0.85f, 0.1f, 0.45f));
                    else if (kind >= 0 && Portals)
                        Line(a + up * 1.2f, b + up * 1.2f, new Vector4(1f, 1f, 1f, 0.22f));
                }
            }
            if (Links)
                for (int l = 0; l < tile.LinkCount; l++)
                {
                    var (s, e, ty, _) = tile.LinkInfo(l);
                    var c = ty == NavLinkType.Drop ? new Vector4(1f, 0.5f, 0.05f, 0.95f) : new Vector4(1f, 0.15f, 0.9f, 0.95f);
                    Arc(Line, s + up, e + up, ty == NavLinkType.Jump ? 0.6f : 0.25f, c);
                }
            if (TileBounds)
            {
                float y = tile.PolyCount > 0 ? tile.PolyHeight(0).Max : 0;
                var g = new Vector4(0.9f, 0.9f, 0.9f, 0.35f);
                float ox = tile.OriginX, oz = tile.OriginZ, sz = tile.Size;
                Line(new(ox, y + 0.3f, oz), new(ox + sz, y + 0.3f, oz), g);
                Line(new(ox, y + 0.3f, oz), new(ox, y + 0.3f, oz + sz), g);
            }
        }
        if (Links)
            for (int id = 1; id <= Nav.GameLinkCount + 64; id++)
            {
                if (!Nav.TryGetLink(new NavLinkHandle(id), out var d))
                    continue;
                var c = Nav.IsLinkEnabled(new NavLinkHandle(id)) ? new Vector4(0.1f, 1f, 1f, 0.95f) : new Vector4(0.4f, 0.4f, 0.4f, 0.8f);
                Arc(Line, d.Start + up, d.End + up, 0.4f, c);
            }
        if (verts.Count > 0)
        {
            var mesh = new Mesh(verts.ToArray(), idx.ToArray(), colors: true);
            _fill = new SimObject(World.NextId(), "nav.fill");
            _fill.AddComponent(new MeshComponent(mesh, _fillMat) { CastShadows = false, ReceiveShadows = false });
            World.Scene.AddObject(_fill);
        }
        if (lp.Count > 0)
        {
            _lines = new SimObject(World.NextId(), "nav.lines");
            _lines.AddComponent(new LineComponent(lp.ToArray(), _lineMat, LineMode.Segments, lc.ToArray()) { Width = 2f, Fog = false });
            World.Scene.AddObject(_lines);
        }
    }

    private static void Arc(Action<Vector3, Vector3, Vector4> line, Vector3 a, Vector3 b, float h, Vector4 c)
    {
        var prev = a;
        for (int i = 1; i <= 8; i++)
        {
            float t = i / 8f;
            var p = Vector3.Lerp(a, b, t);
            p.Y += MathF.Sin(t * MathF.PI) * h;
            line(prev, p, c);
            prev = p;
        }
    }

    private void UpdateDynamic()
    {
        int n = 0;
        void Seg(Vector3 a, Vector3 b, Vector4 c)
        {
            if ((n + 1) * 6 > _dynPos.Length)
                return;
            int o = n * 6;
            _dynPos[o] = a.X;
            _dynPos[o + 1] = a.Y;
            _dynPos[o + 2] = a.Z;
            _dynPos[o + 3] = b.X;
            _dynPos[o + 4] = b.Y;
            _dynPos[o + 5] = b.Z;
            int q = n * 8;
            for (int k = 0; k < 2; k++)
            {
                _dynCol[q + k * 4] = c.X;
                _dynCol[q + k * 4 + 1] = c.Y;
                _dynCol[q + k * 4 + 2] = c.Z;
                _dynCol[q + k * 4 + 3] = c.W;
            }
            n++;
        }
        if (Crowd != null && (Agents || Paths))
        {
            var up = new Vector3(0, Lift + 0.05f, 0);
            foreach (var a in Crowd.Agents)
            {
                if (Paths && a.State == NavAgentState.Walking)
                {
                    var prev = a.Position + up;
                    for (int i = a.Corner; i < a.Path.Count; i++)
                    {
                        var p = a.Path[i].Position + up;
                        Seg(prev, p, new Vector4(1f, 1f, 1f, 0.5f));
                        prev = p;
                    }
                }
                if (!Agents)
                    continue;
                var col = a.State switch
                {
                    NavAgentState.OnLink => new Vector4(1f, 0.2f, 0.95f, 1),
                    NavAgentState.Arrived => new Vector4(0.2f, 0.5f, 1f, 1),
                    NavAgentState.Failed => new Vector4(1f, 0.1f, 0.1f, 1),
                    _ => a.ImmobileTime > 0.5f ? new Vector4(1f, 0.3f, 0.1f, 1) : new Vector4(0.2f, 1f, 0.3f, 1),
                };
                float r = a.Params.Radius;
                var c0 = (a.State == NavAgentState.OnLink ? a.LinkPosition : a.Position) + up;
                for (int i = 0; i < 12; i++)
                {
                    float t0 = i * MathF.Tau / 12, t1 = (i + 1) * MathF.Tau / 12;
                    Seg(c0 + new Vector3(MathF.Cos(t0) * r, 0, MathF.Sin(t0) * r), c0 + new Vector3(MathF.Cos(t1) * r, 0, MathF.Sin(t1) * r), col);
                }
                Seg(c0, c0 + new Vector3(MathF.Sin(a.Yaw), 0, MathF.Cos(a.Yaw)) * (r + 0.4f), col);
            }
        }
        if (n == 0)
        {
            if (_dyn != null)
            {
                World.Scene.RemoveObject(_dyn);
                _dyn = null;
                _dynLines = null;
            }
            return;
        }
        if (_dynLines == null)
        {
            _dyn = new SimObject(World.NextId(), "nav.dynamic");
            _dynLines = new LineComponent(_dynPos, _dynMat, LineMode.Segments, _dynCol) { Width = 2f, Fog = false };
            _dyn.AddComponent(_dynLines);
            World.Scene.AddObject(_dyn);
        }
        _dynLines.Count = n * 2;
        _dynLines.MarkDirty();
    }

    public void Dispose()
    {
        Nav.TileInstalled -= _onTile;
        if (_fill != null)
            World.Scene.RemoveObject(_fill);
        if (_lines != null)
            World.Scene.RemoveObject(_lines);
        if (_dyn != null)
            World.Scene.RemoveObject(_dyn);
    }
}
