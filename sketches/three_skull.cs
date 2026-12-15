#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// Real model-builder port: darker-below's SDF "death skull" (src/models/creatures/skull.ts buildAssets + sdf.ts +
// the geo.ts / core/rng.ts helpers it uses + shaders.ts patchMagma), ported line by line from the TypeScript through
// BdvEngine.Three. Pairs with threejs-ref/pages/three_skull.js, which runs the VERBATIM TS sources (three_port/).
// --bloom renders through EffectComposer + UnrealBloomPass + OutputPass like the page's ?bloom=1.
using BdvEngine.Three;
using static BdvEngine.Three.THREE;
using Math = BdvEngine.Three.JsMath;
using V3 = BdvEngine.Three.Vector3;
using static Geo;
using static Sdf;
using static Skull;

ThreeApp.Run(app =>
{
    var (scene, camera, renderer) = (app.scene, app.camera, app.renderer);
    renderer.toneMapping = ACESFilmicToneMapping;
    scene.background = new Color(0x101216);
    camera.fov = 35; camera.near = 0.01; camera.updateProjectionMatrix();
    camera.position.set(0, HOVER + 0.12, 1.25); camera.lookAt(0, HOVER - 0.08, 0);
    scene.add(new HemisphereLight(0xc8d0ff, 0x302820, 1.1));
    var key = new DirectionalLight(0xfff0dd, 2.6); key.position.set(1.5, 3, 2.5); scene.add(key);
    var rim = new PointLight(0x5cff5a, 0.6, 0, 2); rim.position.set(0, HOVER + 0.2, -0.4); scene.add(rim);
    var sw = System.Diagnostics.Stopwatch.StartNew();
    var A = assets();
    System.Console.WriteLine($"[skull] assets built in {sw.Elapsed.TotalMilliseconds:F0} ms: skull {A.skull.attributes.position.count} verts, jaw {A.jaw.attributes.position.count}, {A.frags.Count} fragments");
    const int col = 0x5cff5a;
    var bone = new MeshStandardMaterial { vertexColors = true, roughness = 0.62, metalness = 0, name = "skull_bone" };
    var magma = Shaders.patchMagma(bone, new MagmaOpts { scale = 19, width = 0.05, color = col, glow = 2.4, @char = 0.7, bump = 0.5, fine = 0, sparse = 0.6 });
    magma["uTime"].value = 1.7;
    var teeth = new MeshStandardMaterial { vertexColors = true, roughness = 0.45, name = "skull_teeth" };
    var eyeMat = new MeshBasicMaterial { color = new Color(col).multiplyScalar(4), name = "skull_eye" };
    void skull(double x, double yaw, double jawOpen)
    {
        var holder = new Group(); holder.position.set(x, HOVER, 0); holder.rotation.y = yaw; scene.add(holder);
        holder.add(new Mesh(A.skull, new Material[] { bone, teeth }));
        var jawG = new Group(); jawG.position.copy(JAW_PIVOT).multiplyScalar(SK); jawG.rotation.x = jawOpen; holder.add(jawG);
        jawG.add(new Mesh(A.jaw, new Material[] { bone, teeth }));
        holder.add(new Mesh(A.eyes, eyeMat));
    }
    skull(-0.42, 0.45, 0.32);
    skull(-0.02, -1.2, 0.08);
    // shatter fragments, exploded
    var fragMat = bone.clone(); fragMat.side = DoubleSide;
    foreach (var fr in A.frags)
    {
        var m = new Mesh(fr.geo, fragMat);
        m.position.copy(fr.c).multiplyScalar(1.7).add(new V3(0.44, HOVER - 0.02, 0));
        m.rotation.set(fr.c.y * 9, fr.c.x * 9, 0);
        scene.add(m);
    }
    if (app.@params.ContainsKey("bloom"))
    {
        var composer = new EffectComposer(renderer);
        composer.addPass(new RenderPass(scene, camera));
        composer.addPass(new UnrealBloomPass(new Vector2(window.innerWidth, window.innerHeight), 0.6, 0.4, 0.85));
        composer.addPass(new OutputPass());
        app.onFrame(_ => composer.render(), takesOverRendering: true);
    }
    else app.onFrame(_ => renderer.render(scene, camera), takesOverRendering: true);
});

// ── core/rng.ts (subset) ─────────────────────────────────────────────────────────────────────────
static class Rng
{
    /// <summary>mulberry32 — fast seeded PRNG returning [0,1).</summary>
    public static Func<double> makeRng(double seed)
    {
        int a = unchecked((int)(Math.toUint32(seed) != 0 ? Math.toUint32(seed) : 0x9e3779b9u));
        return () =>
        {
            unchecked
            {
                a = a + 0x6d2b79f5;
                int t = Math.imul(a ^ (int)((uint)a >> 15), 1 | a);
                t = (t + Math.imul(t ^ (int)((uint)t >> 7), 61 | t)) ^ t;
                return (uint)(t ^ (int)((uint)t >> 14)) / 4294967296.0;
            }
        };
    }

    public static double hash3(double x, double y, double z, double seed = 0)
    {
        int h = Math.toInt32(x * 374761393 + y * 668265263 + z * 2246822519 + seed * 3266489917);
        h = Math.imul(h ^ (int)((uint)h >> 13), 1274126177);
        return (uint)(h ^ (int)((uint)h >> 16)) / 4294967296.0;
    }

    static double smooth(double t) => t * t * (3 - 2 * t);
    static double lerp(double a, double b, double t) => a + (b - a) * t;

    /// <summary>3D value noise in [0,1].</summary>
    public static double valueNoise3(double x, double y, double z, double seed = 0)
    {
        double xi = Math.floor(x), yi = Math.floor(y), zi = Math.floor(z);
        double xf = x - xi, yf = y - yi, zf = z - zi;
        double u = smooth(xf), v = smooth(yf), w = smooth(zf);
        double h(double a, double b, double c) => hash3(xi + a, yi + b, zi + c, seed);
        double x00 = lerp(h(0, 0, 0), h(1, 0, 0), u), x10 = lerp(h(0, 1, 0), h(1, 1, 0), u);
        double x01 = lerp(h(0, 0, 1), h(1, 0, 1), u), x11 = lerp(h(0, 1, 1), h(1, 1, 1), u);
        return lerp(lerp(x00, x10, v), lerp(x01, x11, v), w);
    }
}

// ── models/creatures/geo.ts (subset) ─────────────────────────────────────────────────────────────
static class Geo
{
    public static V3 v3(double x = 0, double y = 0, double z = 0) => new(x, y, z);
    public static double clamp01(double x) => x < 0 ? 0 : x > 1 ? 1 : x;
    public static double sstep(double a, double b, double x) { var t = clamp01((x - a) / (b - a)); return t * t * (3 - 2 * t); }
    public static double mix(double a, double b, double t) => a + (b - a) * t;

    static readonly HashSet<string> KEEP = new() { "position", "normal", "uv", "color" };

    /// <summary>Ensure position/normal/uv/color exist (color = white) and drop everything else.</summary>
    public static BufferGeometry prep(BufferGeometry g)
    {
        if (g.attributes.normal == null) g.computeVertexNormals();
        var n = g.attributes.position.count;
        if (g.attributes.uv == null) g.setAttribute("uv", new Float32BufferAttribute(new Float32Array(n * 2), 2));
        if (g.attributes.color == null) g.setAttribute("color", new Float32BufferAttribute(new Float32Array(n * 3).fill(1), 3));
        foreach (var k in g.attributes.Keys.ToList()) if (!KEEP.Contains(k)) g.deleteAttribute(k);
        g.morphAttributes = new();
        return g;
    }

    /// <summary>Merge geometries (all are prepped; mixed indexed/non-indexed handled).</summary>
    public static BufferGeometry merge(IEnumerable<BufferGeometry?> geos)
    {
        var list = geos.Where(g => g != null).Select(g => prep(g!)).ToList();
        var nonIndexed = list.Any(g => g.index == null);
        var @fixed = nonIndexed ? list.Select(g => g.index != null ? g.toNonIndexed() : g).ToList() : list;
        var m = BufferGeometryUtils.mergeGeometries(@fixed, false) ?? throw new Exception("merge failed");
        m.computeBoundingSphere();
        return m;
    }

    /// <summary>Numeric position key (0.1 mm quantisation, ±5 m range).</summary>
    public static double posKey(double x, double y, double z)
        => (Math.round(x * 1e4) + 50000) + (Math.round(y * 1e4) + 50000) * 100001 + (Math.round(z * 1e4) + 50000) * 10000200001;

    /// <summary>Average normals of vertices that share a position (removes UV-seam shading lines).</summary>
    public static BufferGeometry weldNormals(BufferGeometry g)
    {
        var p = g.attributes.position;
        var n = g.attributes.normal!;
        var map = new Dictionary<double, List<int>>();
        var P = p.array;
        for (int i = 0; i < p.count; i++)
        {
            var k = posKey(P[i * 3], P[i * 3 + 1], P[i * 3 + 2]);
            if (!map.TryGetValue(k, out var a)) map[k] = a = new List<int>();
            a.Add(i);
        }
        var t = new V3();
        foreach (var a in map.Values)
        {
            if (a.Count < 2) continue;
            t.set(0, 0, 0);
            foreach (var i in a) { t.x += n.getX(i); t.y += n.getY(i); t.z += n.getZ(i); }
            t.normalize();
            foreach (var i in a) n.setXYZ(i, t.x, t.y, t.z);
        }
        n.needsUpdate = true;
        return g;
    }

    public static BufferGeometry normals(BufferGeometry g) { g.computeVertexNormals(); return weldNormals(g); }

    /// <summary>Sphere whose vertices are remapped: fn(dir, out) writes the final position for unit direction dir.</summary>
    public static BufferGeometry blob(int ws, int hs, Action<V3, V3> fn)
    {
        var g = new SphereGeometry(1, ws, hs);
        var p = g.attributes.position;
        V3 d = v3(), o = v3();
        for (int i = 0; i < p.count; i++)
        {
            d.fromBufferAttribute(p, i).normalize();
            o.copy(d);
            fn(d, o);
            p.setXYZ(i, o.x, o.y, o.z);
        }
        normals(g);
        return prep(g);
    }

    static readonly Matrix4 _m = new();
    static readonly Quaternion _q = new();
    static readonly Euler _e = new();
    static readonly V3 _s = new();

    public static BufferGeometry xform(BufferGeometry g, double[]? pos = null, double[]? rot = null, double scl = 1)
    {
        pos ??= new double[] { 0, 0, 0 }; rot ??= new double[] { 0, 0, 0 };
        var p = v3(pos[0], pos[1], pos[2]);
        _e.set(rot[0], rot[1], rot[2]);
        _q.setFromEuler(_e);
        _s.set(scl, scl, scl);
        _m.compose(p, _q, _s);
        g.applyMatrix4(_m);
        return g;
    }

    /// <summary>Multiply vertex colours by fn(p, n, out) (out starts white).</summary>
    public static BufferGeometry paint(BufferGeometry g, Action<V3, V3, Color> fn)
    {
        prep(g);
        var p = g.attributes.position;
        var nr = g.attributes.normal!;
        var c = g.attributes.color!;
        V3 a = v3(), b = v3(); var col = new Color();
        for (int i = 0; i < p.count; i++)
        {
            a.fromBufferAttribute(p, i);
            b.fromBufferAttribute(nr, i);
            col.setRGB(1, 1, 1);
            fn(a, b, col);
            c.setXYZ(i, c.getX(i) * col.r, c.getY(i) * col.g, c.getZ(i) * col.b);
        }
        c.needsUpdate = true;
        return g;
    }

    /// <summary>Fine noise mottling of vertex colours.</summary>
    public static BufferGeometry mottle(BufferGeometry g, double amount, double freq, double seed = 0)
        => paint(g, (p, _, c) =>
        {
            var v = Rng.valueNoise3(p.x * freq, p.y * freq, p.z * freq, seed);
            c.multiplyScalar(1 - amount + amount * 2 * v);
        });
}

// ── models/creatures/sdf.ts ─────────────────────────────────────────────────────────────────────
static class Sdf
{
    static double len3(double x, double y, double z) => Math.sqrt(x * x + y * y + z * z);

    public static double sdSphere(double x, double y, double z, double cx, double cy, double cz, double r) => len3(x - cx, y - cy, z - cz) - r;

    /// <summary>Approximate ellipsoid distance (good near the surface).</summary>
    public static double sdEllipsoid(double x, double y, double z, double cx, double cy, double cz, double rx, double ry, double rz)
    {
        double px = (x - cx) / rx, py = (y - cy) / ry, pz = (z - cz) / rz;
        var k0 = len3(px, py, pz);
        var k1 = len3(px / rx, py / ry, pz / rz);
        return k1 < 1e-9 ? -Math.min(rx, ry, rz) : (k0 * (k0 - 1)) / k1;
    }

    /// <summary>Capsule between a and b with radius ra at a and rb at b (round cone approx).</summary>
    public static double sdCapsule(double x, double y, double z, double ax, double ay, double az, double bx, double by, double bz, double ra, double? rb = null)
    {
        double rbv = rb ?? ra;
        double pax = x - ax, pay = y - ay, paz = z - az;
        double bax = bx - ax, bay = by - ay, baz = bz - az;
        var h = Math.max(0, Math.min(1, (pax * bax + pay * bay + paz * baz) / (bax * bax + bay * bay + baz * baz)));
        return len3(pax - bax * h, pay - bay * h, paz - baz * h) - (ra + (rbv - ra) * h);
    }

    public static double sdBox(double x, double y, double z, double cx, double cy, double cz, double hx, double hy, double hz, double r = 0)
    {
        double qx = Math.abs(x - cx) - hx + r, qy = Math.abs(y - cy) - hy + r, qz = Math.abs(z - cz) - hz + r;
        return len3(Math.max(qx, 0), Math.max(qy, 0), Math.max(qz, 0)) + Math.min(Math.max(qx, qy, qz), 0) - r;
    }

    /// <summary>Smooth union (polynomial smooth min).</summary>
    public static double smin(double a, double b, double k)
    {
        if (k <= 0) return Math.min(a, b);
        var h = Math.max(k - Math.abs(a - b), 0) / k;
        return Math.min(a, b) - h * h * k * 0.25;
    }
    /// <summary>Smooth subtraction: a minus b.</summary>
    public static double ssub(double a, double b, double k) => -smin(-a, b, k);
    /// <summary>Smooth intersection.</summary>
    public static double sint(double a, double b, double k) => -smin(-a, -b, k);

    /// <summary>Surface Nets: one vertex per surface-crossing cell, quads across sign-changing edges.
    /// Produces a watertight-ish smooth indexed mesh. Inside = negative.</summary>
    public static BufferGeometry meshSDF(Func<double, double, double, double> f, double[] min, double[] max, double cell, bool gradNormals = false, int relax = 0)
    {
        int nx = (int)Math.ceil((max[0] - min[0]) / cell) + 1;
        int ny = (int)Math.ceil((max[1] - min[1]) / cell) + 1;
        int nz = (int)Math.ceil((max[2] - min[2]) / cell) + 1;
        var vals = new float[nx * ny * nz];
        int id(int i, int j, int k) => i + nx * (j + ny * k);
        for (int k = 0; k < nz; k++)
        {
            var z = min[2] + k * cell;
            for (int j = 0; j < ny; j++)
            {
                var y = min[1] + j * cell;
                for (int i = 0; i < nx; i++) vals[id(i, j, k)] = (float)f(min[0] + i * cell, y, z);
            }
        }
        int cx = nx - 1, cy = ny - 1, cz = nz - 1;
        var cellVert = new int[cx * cy * cz]; Array.Fill(cellVert, -1);
        int cid(int i, int j, int k) => i + cx * (j + cy * k);
        var pos = new List<double>();
        // corner offsets
        int[][] co = { [0, 0, 0], [1, 0, 0], [0, 1, 0], [1, 1, 0], [0, 0, 1], [1, 0, 1], [0, 1, 1], [1, 1, 1] };
        int[][] edges = { [0, 1], [2, 3], [4, 5], [6, 7], [0, 2], [1, 3], [4, 6], [5, 7], [0, 4], [1, 5], [2, 6], [3, 7] };
        var cv = new float[8];
        for (int k = 0; k < cz; k++) for (int j = 0; j < cy; j++) for (int i = 0; i < cx; i++)
        {
            int mask = 0;
            for (int c = 0; c < 8; c++)
            {
                var v = vals[id(i + co[c][0], j + co[c][1], k + co[c][2])];
                cv[c] = v;
                if (v < 0) mask |= 1 << c;
            }
            if (mask == 0 || mask == 255) continue;
            double sx = 0, sy = 0, sz = 0; int n = 0;
            foreach (var e in edges)
            {
                int a = e[0], b = e[1];
                double va = cv[a], vb = cv[b];
                if ((va < 0) == (vb < 0)) continue;
                var t = va / (va - vb);
                sx += co[a][0] + (co[b][0] - co[a][0]) * t;
                sy += co[a][1] + (co[b][1] - co[a][1]) * t;
                sz += co[a][2] + (co[b][2] - co[a][2]) * t;
                n++;
            }
            cellVert[cid(i, j, k)] = pos.Count / 3;
            pos.push(min[0] + (i + sx / n) * cell, min[1] + (j + sy / n) * cell, min[2] + (k + sz / n) * cell);
        }
        var idx = new List<int>();
        void quad(int a, int b, int c, int d, bool flip)
        {
            if (a < 0 || b < 0 || c < 0 || d < 0) return;
            if (flip) idx.push(a, c, b, a, d, c);
            else idx.push(a, b, c, a, c, d);
        }
        for (int k = 0; k < nz; k++) for (int j = 0; j < ny; j++) for (int i = 0; i < nx; i++)
        {
            var in0 = vals[id(i, j, k)] < 0;
            if (i < cx && j >= 1 && j < cy && k >= 1 && k < cz && in0 != vals[id(i + 1, j, k)] < 0)
                quad(cellVert[cid(i, j - 1, k - 1)], cellVert[cid(i, j, k - 1)], cellVert[cid(i, j, k)], cellVert[cid(i, j - 1, k)], !in0);
            if (j < cy && i >= 1 && i < cx && k >= 1 && k < cz && in0 != vals[id(i, j + 1, k)] < 0)
                quad(cellVert[cid(i - 1, j, k - 1)], cellVert[cid(i - 1, j, k)], cellVert[cid(i, j, k)], cellVert[cid(i, j, k - 1)], !in0);
            if (k < cz && i >= 1 && i < cx && j >= 1 && j < cy && in0 != vals[id(i, j, k + 1)] < 0)
                quad(cellVert[cid(i - 1, j - 1, k)], cellVert[cid(i, j - 1, k)], cellVert[cid(i, j, k)], cellVert[cid(i - 1, j, k)], !in0);
        }
        var g = new BufferGeometry();
        var P = new float[pos.Count]; for (int q = 0; q < P.Length; q++) P[q] = (float)pos[q];
        // optional relaxation toward neighbour average (projected back with a gradient step)
        if (relax > 0)
        {
            var nb = new List<int>[P.Length / 3];
            for (int q = 0; q < nb.Length; q++) nb[q] = new List<int>();
            for (int t = 0; t < idx.Count; t += 3)
            {
                int a = idx[t], b = idx[t + 1], c = idx[t + 2];
                nb[a].push(b, c); nb[b].push(a, c); nb[c].push(a, b);
            }
            var tmp = new float[P.Length];
            for (int it = 0; it < relax; it++)
            {
                for (int v = 0; v < nb.Length; v++)
                {
                    var L = nb[v];
                    if (L.Count == 0) { tmp[v * 3] = P[v * 3]; tmp[v * 3 + 1] = P[v * 3 + 1]; tmp[v * 3 + 2] = P[v * 3 + 2]; continue; }
                    double ax = 0, ay = 0, az = 0;
                    foreach (var u in L) { ax += P[u * 3]; ay += P[u * 3 + 1]; az += P[u * 3 + 2]; }
                    ax /= L.Count; ay /= L.Count; az /= L.Count;
                    tmp[v * 3] = (float)(P[v * 3] * 0.5 + ax * 0.5);
                    tmp[v * 3 + 1] = (float)(P[v * 3 + 1] * 0.5 + ay * 0.5);
                    tmp[v * 3 + 2] = (float)(P[v * 3 + 2] * 0.5 + az * 0.5);
                }
                // project back onto the surface
                var e = cell * 0.25;
                for (int v = 0; v < nb.Length; v++)
                {
                    double x = tmp[v * 3], y = tmp[v * 3 + 1], z = tmp[v * 3 + 2];
                    var d = f(x, y, z);
                    double gx = f(x + e, y, z) - f(x - e, y, z), gy = f(x, y + e, z) - f(x, y - e, z), gz = f(x, y, z + e) - f(x, y, z - e);
                    var gl = len3(gx, gy, gz); if (gl == 0 || double.IsNaN(gl)) gl = 1;
                    P[v * 3] = (float)(x - (gx / gl) * d); P[v * 3 + 1] = (float)(y - (gy / gl) * d); P[v * 3 + 2] = (float)(z - (gz / gl) * d);
                }
            }
        }
        g.setAttribute("position", new BufferAttribute(new Float32Array(P), 3));
        g.setIndex(idx);
        if (gradNormals)
        {
            var N = new float[P.Length];
            var e = cell * 0.5;
            for (int v = 0; v < P.Length; v += 3)
            {
                double x = P[v], y = P[v + 1], z = P[v + 2];
                double gx = f(x + e, y, z) - f(x - e, y, z), gy = f(x, y + e, z) - f(x, y - e, z), gz = f(x, y, z + e) - f(x, y, z - e);
                var gl = len3(gx, gy, gz); if (gl == 0 || double.IsNaN(gl)) gl = 1;
                N[v] = (float)(gx / gl); N[v + 1] = (float)(gy / gl); N[v + 2] = (float)(gz / gl);
            }
            g.setAttribute("normal", new BufferAttribute(new Float32Array(N), 3));
        }
        else g.computeVertexNormals();
        return prep(g);
    }

    /// <summary>SDF ambient occlusion baked into vertex colours (classic 5-tap along the normal).</summary>
    public static BufferGeometry aoSDF(BufferGeometry g, Func<double, double, double, double> f, double dist, double strength = 1, double floor = 0.25)
    {
        var p = g.attributes.position;
        var n = g.attributes.normal!;
        var c = g.attributes.color!;
        for (int i = 0; i < p.count; i++)
        {
            double x = p.getX(i), y = p.getY(i), z = p.getZ(i);
            double nx = n.getX(i), ny = n.getY(i), nz = n.getZ(i);
            double occ = 0, w = 1;
            for (int s = 1; s <= 5; s++)
            {
                var h = (dist * s) / 5;
                var d = f(x + nx * h, y + ny * h, z + nz * h);
                occ += w * Math.max(0, h - d);
                w *= 0.6;
            }
            var k = Math.max(floor, 1 - (strength * occ) / dist);
            c.setXYZ(i, c.getX(i) * k, c.getY(i) * k, c.getZ(i) * k);
        }
        c.needsUpdate = true;
        return g;
    }
}

// ── models/creatures/shaders.ts (patchMagma) ────────────────────────────────────────────────────
class MagmaOpts { public double scale; public double? width, glow, @char, bump, fine, sparse; public int? color; public bool emissiveOnly; }

static class Shaders
{
    const string NOISE_GLSL = """
        vec3 cr_hash33(vec3 p) {
          p = fract(p * vec3(0.1031, 0.1030, 0.0973));
          p += dot(p, p.yxz + 33.33);
          return fract((p.xxy + p.yxx) * p.zyx);
        }
        float cr_hash13(vec3 p) {
          p = fract(p * 0.1031);
          p += dot(p, p.zyx + 31.32);
          return fract((p.x + p.y) * p.z);
        }
        float cr_hash12(vec2 p) {
          vec3 p3 = fract(vec3(p.xyx) * 0.1031);
          p3 += dot(p3, p3.yzx + 33.33);
          return fract((p3.x + p3.y) * p3.z);
        }
        float cr_vnoise(vec3 x) {
          vec3 i = floor(x); vec3 f = fract(x); f = f * f * (3.0 - 2.0 * f);
          return mix(mix(mix(cr_hash13(i), cr_hash13(i + vec3(1,0,0)), f.x), mix(cr_hash13(i + vec3(0,1,0)), cr_hash13(i + vec3(1,1,0)), f.x), f.y),
                     mix(mix(cr_hash13(i + vec3(0,0,1)), cr_hash13(i + vec3(1,0,1)), f.x), mix(cr_hash13(i + vec3(0,1,1)), cr_hash13(i + vec3(1,1,1)), f.x), f.y), f.z);
        }
        // Worley F1/F2 distances
        vec2 cr_voro(vec3 x) {
          vec3 p = floor(x); vec3 f = fract(x);
          float d1 = 8.0, d2 = 8.0;
          for (int k = -1; k <= 1; k++) for (int j = -1; j <= 1; j++) for (int i = -1; i <= 1; i++) {
            vec3 b = vec3(float(i), float(j), float(k));
            vec3 r = b + cr_hash33(p + b) * 0.85 - f;
            float d = dot(r, r);
            if (d < d1) { d2 = d1; d1 = d; } else if (d < d2) { d2 = d; }
          }
          return vec2(sqrt(d1), sqrt(d2));
        }
        vec3 cr_perturb(vec3 surfPos, vec3 n, float h, float faceDir) {
          vec3 sx = dFdx(surfPos), sy = dFdy(surfPos);
          vec3 r1 = cross(sy, n), r2 = cross(n, sx);
          float det = dot(sx, r1) * faceDir;
          vec2 dh = vec2(dFdx(h), dFdy(h));
          vec3 grad = sign(det) * (dh.x * r1 + dh.y * r2);
          return normalize(abs(det) * n - grad);
        }
        """;

    public static Uniforms patchMagma(MeshStandardMaterial mat, MagmaOpts o)
    {
        var u = new Uniforms
        {
            ["uTime"] = new(0.0),
            ["uGlow"] = new(o.glow ?? 3),
            ["uCrackCol"] = new(new Color(o.color ?? 0xff5010)),
            ["uMScale"] = new(o.scale),
            ["uMWidth"] = new(o.width ?? 0.08),
            ["uMChar"] = new(o.@char ?? 0.7),
            ["uMBump"] = new(o.bump ?? 1),
            ["uMFine"] = new(o.fine ?? 0.5),
            ["uMSparse"] = new(o.sparse ?? 0),
        };
        mat.onBeforeCompile = (sh, _) =>
        {
            sh.uniforms.assign(u);
            sh.vertexShader = sh.vertexShader
                .replace("#include <common>", "#include <common>\nvarying vec3 vMPos;")
                .replace("#include <begin_vertex>", """
                    #include <begin_vertex>
                    vMPos = transformed;
                    #ifdef USE_INSTANCING
                      vMPos += instanceMatrix[3].xyz * 2.31;
                    #endif
                    """);
            sh.fragmentShader = sh.fragmentShader
                .replace("#include <common>", $$"""
                    #include <common>
                    varying vec3 vMPos;
                    uniform float uTime, uGlow, uMScale, uMWidth, uMChar, uMBump, uMFine, uMSparse;
                    uniform vec3 uCrackCol;
                    {{NOISE_GLSL}}
                    """)
                .replace("#include <color_fragment>", """
                    #include <color_fragment>
                    vec3 mp = vMPos * uMScale;
                    vec2 vo = cr_voro(mp + vec3(cr_vnoise(mp * 1.7) * 0.35));
                    float edge = vo.y - vo.x;
                    float wv = uMWidth * (0.55 + 0.9 * cr_vnoise(mp * 0.8 + 7.0));
                    float crack = 1.0 - smoothstep(0.0, wv, edge);
                    float sparseM = uMSparse > 0.0 ? smoothstep(uMSparse, uMSparse + 0.12, cr_vnoise(mp * 0.45 + 17.0) * 0.8 + cr_vnoise(mp * 1.6) * 0.2) : 1.0;
                    crack *= sparseM;
                    float fineC = 0.0;
                    if (uMFine > 0.0) {
                      vec2 vo2 = cr_voro(mp * 2.7 + 13.0);
                      fineC = (1.0 - smoothstep(0.0, uMWidth * 0.55, vo2.y - vo2.x)) * uMFine * smoothstep(0.25, 0.6, cr_vnoise(mp * 1.3 + 3.0)) * sparseM;
                    }
                    float crackAll = max(crack, fineC);
                    float edgeHot = cr_hash13(floor(mp + vec3(cr_vnoise(mp * 1.7) * 0.35)) * 1.0);
                    float charE = (1.0 - smoothstep(0.0, wv * 4.0, edge)) * sparseM;
                    diffuseColor.rgb *= mix(1.0, 1.0 - uMChar, charE);
                    diffuseColor.rgb *= mix(1.0, 0.12, crackAll);
                    float mHeight = (smoothstep(0.0, wv * 2.5, edge) * sparseM - fineC * 0.6) * uMBump * 0.008;
                    """)
                .replace("#include <normal_fragment_maps>", """
                    #include <normal_fragment_maps>
                    normal = cr_perturb(-vViewPosition, normal, mHeight, faceDirection);
                    """)
                .replace("#include <emissivemap_fragment>", $$"""
                    #include <emissivemap_fragment>
                    {{(o.emissiveOnly ? "" : """
                    float flick = 0.55 + 0.45 * cr_vnoise(mp * 0.6 + vec3(0.0, uTime * 0.8, uTime * 0.3));
                    float zn = cr_vnoise(mp * 0.28 + 5.0) * 0.75 + cr_vnoise(mp * 0.9 + 11.0) * 0.25;
                    float zoneG = uMSparse > 0.0 ? 1.0 : smoothstep(0.52, 0.76, zn);
                    float core = smoothstep(0.55, 1.0, crack);
                    float hot = (crack * crack * (0.6 + 0.4 * edgeHot) + fineC * 0.12) * zoneG;
                    vec3 hotCol = mix(uCrackCol, vec3(1.0, 0.78, 0.35), core * 0.6);
                    totalEmissiveRadiance += hotCol * hot * flick * uGlow;
                    """)}}
                    """);
        };
        mat.customProgramCacheKey = () => "cr-magma2" + (o.emissiveOnly ? "-d" : "");
        return u;
    }
}

// ── models/creatures/skull.ts (lines 17-266: SDFs, teeth, fragments, buildAssets) ───────────────
class Frag { public BufferGeometry geo = null!; public V3 c = null!; public double r; }
class SkullAssets
{
    public BufferGeometry skull = null!;   // groups: 0 bone, 1 teeth
    public BufferGeometry jaw = null!;     // jaw-pivot space; groups 0 bone, 1 teeth
    public BufferGeometry eyes = null!;
    public List<Frag> frags = null!;       // fragment geometry centred at c (skull space)
}

static class Skull
{
    public const double SK = 1.45;          // skull scale (human skull × SK)
    public const double HOVER = 1.6;        // centre height
    public static readonly V3 JAW_PIVOT = v3(0, -0.033, -0.006);

    static double skullSDF(double x, double y, double z)
    {
        var ax = Math.abs(x);
        // neurocranium (vault + frontal bone)
        var d = sdEllipsoid(x, y, z, 0, 0.034, -0.008, 0.07, 0.076, 0.09);
        d = smin(d, sdEllipsoid(x, y, z, 0, 0.036, 0.036, 0.063, 0.058, 0.052), 0.025);
        d = sint(d, ax - 0.071, 0.018);
        d = smin(d, sdEllipsoid(x, y, z, 0, 0.01, -0.074, 0.05, 0.045, 0.035), 0.02);
        // cranial base: flat underneath behind the face
        d = sint(d, -(y + 0.036 - Math.max(0, z) * 0.12), 0.01);
        // temporal fossa / infratemporal opening (carved before the arch is added)
        d = ssub(d, sdEllipsoid(ax, y, z, 0.062, -0.014, 0.024, 0.012, 0.019, 0.025), 0.003);
        // supra-orbital ridge
        d = smin(d, sdCapsule(ax, y, z, 0.006, 0.019, 0.086, 0.05, 0.016, 0.078, 0.0075, 0.0065), 0.008);
        // maxilla / face block, narrowing toward the teeth
        var fy = Math.min(1, Math.max(0, (-y - 0.012) / 0.05));
        var fw = 1 + 0.22 * fy;
        d = smin(d, sdBox(x * fw, y, z, 0, -0.035, 0.064, 0.034, 0.025, 0.021, 0.01) / fw, 0.012);
        // alveolar ridge
        d = smin(d, sdEllipsoid(x, y, z, 0, -0.056, 0.06, 0.03, 0.008, 0.031), 0.006);
        // zygomatic bodies and arches
        d = smin(d, sdEllipsoid(ax, y, z, 0.051, -0.017, 0.058, 0.013, 0.015, 0.013), 0.008);
        d = smin(d, sdCapsule(ax, y, z, 0.056, -0.021, 0.05, 0.066, -0.023, 0.0, 0.0058, 0.005), 0.006);
        // mastoid processes
        d = smin(d, sdEllipsoid(ax, y, z, 0.053, -0.037, -0.022, 0.007, 0.011, 0.008), 0.012);
        // nasal bones
        d = smin(d, sdCapsule(x, y, z, 0, 0.01, 0.088, 0, -0.011, 0.095, 0.0055), 0.006);
        // orbits: wide rim opening + deep cone
        d = ssub(d, sdEllipsoid(ax, y, z, 0.032, -0.001, 0.09, 0.0205, 0.0185, 0.018), 0.003);
        d = ssub(d, sdEllipsoid(ax, y, z, 0.029, -0.001, 0.066, 0.016, 0.0148, 0.032), 0.005);
        // nasal aperture (pear-shaped)
        d = ssub(d, sdEllipsoid(x, y, z, 0, -0.028, 0.094, 0.0098, 0.0175, 0.024), 0.003);
        d = ssub(d, sdEllipsoid(x, y, z, 0, -0.041, 0.092, 0.0128, 0.0085, 0.024), 0.003);
        // canine fossae (hollows beside the nose)
        d = ssub(d, sdEllipsoid(ax, y, z, 0.026, -0.035, 0.09, 0.009, 0.01, 0.006), 0.006);
        // foramen magnum hint
        d = ssub(d, sdEllipsoid(x, y, z, 0, -0.04, -0.03, 0.014, 0.012, 0.018), 0.004);
        return d;
    }

    // mandible dental arc (x, z) for the left half
    static readonly double[][] ARC = { [0.046, -0.002], [0.043, 0.022], [0.034, 0.045], [0.019, 0.063], [0.0, 0.071] };

    static double jawSDF(double x, double y, double z)
    {
        var ax = Math.abs(x);
        // distance in XZ to the arc polyline + param along it
        double best = 1e9, tAlong = 0;
        for (int i = 0; i < ARC.Length - 1; i++)
        {
            double x0 = ARC[i][0], z0 = ARC[i][1], x1 = ARC[i + 1][0], z1 = ARC[i + 1][1];
            double dx = x1 - x0, dz = z1 - z0;
            var h = Math.max(0, Math.min(1, ((ax - x0) * dx + (z - z0) * dz) / (dx * dx + dz * dz)));
            double ex = ax - x0 - dx * h, ez = z - z0 - dz * h;
            var dd = ex * ex + ez * ez;
            if (dd < best) { best = dd; tAlong = (i + h) / (ARC.Length - 1); }
        }
        var d2 = Math.sqrt(best);
        // tall thin band: height grows toward the chin, thickness too
        var yc = mix(-0.088, -0.09, tAlong);
        var hh = mix(0.0095, 0.0135, tAlong);
        var th = mix(0.0035, 0.0048, tAlong);
        double qx = d2 - th, qy = Math.abs(y - yc) - hh;
        var d = Math.hypot(Math.max(qx, 0), Math.max(qy, 0)) + Math.min(Math.max(qx, qy), 0) - 0.0032;
        // squared chin with mental protuberance
        d = smin(d, sdEllipsoid(x, y, z, 0, -0.098, 0.071, 0.012, 0.008, 0.006), 0.004);
        // ramus: plate + condyle + coronoid (sigmoid notch between)
        var rx = Math.abs(ax - 0.048) - 0.0034;
        var plate = Math.max(rx, sdBox(0, y, z, 0, -0.072, 0.009, 1, 0.02, 0.013, 0.004));
        d = smin(d, plate - 0.0012, 0.006);
        d = smin(d, sdCapsule(ax, y, z, 0.049, -0.06, -0.003, 0.051, -0.036, -0.006, 0.0045, 0.004), 0.006);
        d = smin(d, sdEllipsoid(ax, y, z, 0.052, -0.033, -0.006, 0.009, 0.0048, 0.0055), 0.003);
        d = smin(d, sdCapsule(ax, y, z, 0.047, -0.06, 0.017, 0.046, -0.044, 0.023, 0.0038, 0.0022), 0.006);
        return d;
    }

    static SkullAssets? ASSETS;

    static readonly Color C_BONE = new(0xcbbd9a);
    static readonly Color C_SOOT = new(0x2a221c);
    static readonly Color C_TOOTH = new(0xb9a77e);

    static BufferGeometry teethGeo(bool upper, Func<double> rng)
    {
        var gs = new List<BufferGeometry>();
        // dental arch: x = ±a sin θ, z = z0 + b cos θ
        double a = upper ? 0.029 : 0.0265, b = upper ? 0.034 : 0.032, z0 = upper ? 0.052 : 0.044;
        var y0 = upper ? -0.0615 : -0.077;
        foreach (var s in new[] { -1, 1 })
        {
            for (int i = 0; i < 8; i++)
            {
                if (rng() < 0.12) continue; // missing tooth
                var th = 0.12 + i * 0.205;
                double x = s * a * Math.sin(th) * (1 + i * 0.03), z = z0 + b * Math.cos(th) - i * 0.0018;
                bool molar = i >= 5, pre = i >= 3 && i < 5, canine = i == 2;
                var w = molar ? 0.0058 : pre ? 0.0045 : canine ? 0.0042 : 0.0038;
                var h = (molar ? 0.0075 : pre ? 0.009 : canine ? 0.012 : 0.01) * (0.85 + rng() * 0.2) * (rng() < 0.08 ? 0.5 : 1);
                var dep = molar ? 0.0058 : pre ? 0.0045 : 0.0028;
                var t = blob(5, 4, (d, o) =>
                {
                    var tip = upper ? Math.max(0, -d.y) : Math.max(0, d.y);
                    var k = 1 - 0.35 * tip * tip * (canine ? 1.6 : 1);
                    o.set(d.x * w * k, d.y * h, d.z * dep * k);
                });
                paint(t, (p, _, c) =>
                {
                    var tip = upper ? sstep(0, -h, p.y) : sstep(0, h, p.y);
                    c.copy(C_TOOTH).multiplyScalar(0.45 + 0.55 * tip);
                });
                // orient to the arch
                xform(t, [x, y0 + (upper ? -h * 0.55 : h * 0.55), z], [0, Math.atan2(x, 0.02) * 0.6 * s * s, 0]);
                gs.push(t);
            }
        }
        return merge(gs);
    }

    static List<Frag> splitFragments(BufferGeometry src, List<V3> seeds)
    {
        var g = src.index != null ? src.toNonIndexed() : src.clone();
        var P = g.attributes.position.array;
        var N = g.attributes.normal!.array;
        var C = g.attributes.color!.array;
        var U = g.attributes.uv!.array;
        var buckets = seeds.Select(_ => new List<int>()).ToList();
        var tri = P.length / 9;
        var c = v3();
        for (int t = 0; t < tri; t++)
        {
            c.set((P[t * 9] + P[t * 9 + 3] + P[t * 9 + 6]) / 3, (P[t * 9 + 1] + P[t * 9 + 4] + P[t * 9 + 7]) / 3, (P[t * 9 + 2] + P[t * 9 + 5] + P[t * 9 + 8]) / 3);
            // jagged boundaries: perturb the lookup point
            c.x += Math.sin(c.y * 300 + c.z * 170) * 0.004;
            c.y += Math.sin(c.z * 260 + c.x * 210) * 0.004;
            int best = 0; double bd = 1e9;
            for (int s = 0; s < seeds.Count; s++)
            {
                var d = c.distanceToSquared(seeds[s]);
                if (d < bd) { bd = d; best = s; }
            }
            buckets[best].push(t);
        }
        var @out = new List<Frag>();
        foreach (var b in buckets)
        {
            if (b.Count == 0) continue;
            Float32Array pos = new(b.Count * 9), nor = new(b.Count * 9), col = new(b.Count * 9), uv = new(b.Count * 6);
            b.forEach((t, i) =>
            {
                pos.set(P.subarray(t * 9, t * 9 + 9), i * 9);
                nor.set(N.subarray(t * 9, t * 9 + 9), i * 9);
                col.set(C.subarray(t * 9, t * 9 + 9), i * 9);
                uv.set(U.subarray(t * 6, t * 6 + 6), i * 6);
            });
            var fg = new BufferGeometry();
            fg.setAttribute("position", new BufferAttribute(pos, 3));
            fg.setAttribute("normal", new BufferAttribute(nor, 3));
            fg.setAttribute("color", new BufferAttribute(col, 3));
            fg.setAttribute("uv", new BufferAttribute(uv, 2));
            fg.computeBoundingBox();
            var cc = fg.boundingBox!.getCenter(v3());
            fg.translate(-cc.x, -cc.y, -cc.z);
            fg.computeBoundingSphere();
            @out.push(new Frag { geo = fg, c = cc, r = fg.boundingSphere!.radius });
        }
        return @out;
    }

    static SkullAssets buildAssets()
    {
        var rng = Rng.makeRng(4242);
        var skull = meshSDF(skullSDF, [-0.085, -0.075, -0.115], [0.085, 0.115, 0.105], 0.0054, gradNormals: true, relax: 1);
        paint(skull, (p, n, c) =>
        {
            // soot on top/back (the fire), aged ivory elsewhere
            var soot = sstep(0.02, 0.1, p.y) * sstep(0.2, 0.9, n.y) * 0.5 + sstep(-0.02, -0.09, p.z) * 0.35;
            c.copy(C_BONE).lerp(C_SOOT, Math.min(0.75, soot));
        });
        mottle(skull, 0.22, 140, 9);
        aoSDF(skull, skullSDF, 0.02, 1.4, 0.12);
        // darken deep inside sockets / nasal cavity hard
        paint(skull, (p, _, c) =>
        {
            var inOrbit = Math.max(0, 1 - Math.hypot((Math.abs(p.x) - 0.03) / 0.024, (p.y + 0.001) / 0.022, (p.z - 0.058) / 0.05));
            c.multiplyScalar(1 - 0.9 * sstep(0.05, 0.45, inOrbit));
            var inNose = Math.max(0, 1 - Math.hypot(p.x / 0.016, (p.y + 0.033) / 0.022, (p.z - 0.07) / 0.03));
            c.multiplyScalar(1 - 0.85 * sstep(0.05, 0.4, inNose));
        });
        var upper = teethGeo(true, rng);
        var skullGeo = merge([skull]);
        var skullAll = mergeGroups([skullGeo, upper]);

        var jaw = meshSDF(jawSDF, [-0.066, -0.118, -0.018], [0.066, -0.022, 0.09], 0.0047, gradNormals: true, relax: 1);
        paint(jaw, (p, n, c) => c.copy(C_BONE).lerp(C_SOOT, 0.15 + 0.2 * sstep(-0.5, -1, n.y)));
        mottle(jaw, 0.2, 140, 10);
        aoSDF(jaw, jawSDF, 0.015, 1.2, 0.2);
        var lower = teethGeo(false, rng);
        var jawAll = mergeGroups([merge([jaw]), lower]);
        jawAll.translate(-JAW_PIVOT.x, -JAW_PIVOT.y, -JAW_PIVOT.z);

        // eye embers (deep in the sockets)
        var eyes = merge(new[] { -1, 1 }.map(s => xform(blob(8, 6, (d, o) => o.set(d.x * 0.0055, d.y * 0.005, d.z * 0.004)), [s * 0.03, -0.003, 0.062])));

        // fragments for the shatter (skull: 9 pieces, jaw: 2, teeth go with the nearest)
        var seeds = new List<V3>();
        for (int i = 0; i < 9; i++)
        {
            double th = rng() * Math.PI * 2, ph = Math.acos(rng() * 2 - 1);
            seeds.push(v3(Math.sin(ph) * Math.cos(th) * 0.065, 0.015 + Math.cos(ph) * 0.06, Math.sin(ph) * Math.sin(th) * 0.085));
        }
        var fragsSkull = splitFragments(merge([skull, upper]), seeds);
        var jawW = merge([jaw, lower]);
        var fragsJaw = splitFragments(jawW, [v3(0.03, -0.08, 0.03), v3(-0.03, -0.08, 0.03)]);
        var frags = fragsSkull.Concat(fragsJaw).map(f =>
        {
            f.geo.scale(SK, SK, SK);
            f.c.multiplyScalar(SK);
            f.r *= SK;
            return f;
        });

        skullAll.scale(SK, SK, SK);
        jawAll.scale(SK, SK, SK);
        eyes.scale(SK, SK, SK);
        skullAll.computeBoundingSphere();
        jawAll.computeBoundingSphere();
        return new SkullAssets { skull = skullAll, jaw = jawAll, eyes = eyes, frags = frags };
    }

    static BufferGeometry mergeGroups(List<BufferGeometry> geos)
    {
        // merge with one group per input (material index = input index)
        var list = geos.map(g => prep(g.index != null ? g.toNonIndexed() : g));
        var m = merge(list);
        int start = 0;
        m.clearGroups();
        list.forEach((g, i) =>
        {
            var c = g.attributes.position.count;
            m.addGroup(start, c, i);
            start += c;
        });
        return m;
    }

    public static SkullAssets assets() => ASSETS ??= buildAssets();
}
