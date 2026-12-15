using BdvEngine;

namespace HexStrategyGameApp;

/// <summary>
/// Self-contained procedural world generator. Owns the per-tile state arrays
/// (height/moisture/tile/water-mask/lava-mask/civ-map) it produces; the App
/// reads them via the public properties.
///
/// One-shot lifecycle: construct with map dimensions, call <see cref="Generate"/>
/// with a seed (and optional civ-realm count from Sim) to populate everything.
/// Re-runnable for regen on seed change.
///
/// Pipeline:
///   1. Sample noise into per-cell height/moisture/temperature/detail.
///   2. CarveLakes  → moist depressions become inland lakes (water mask).
///   3. CarveRivers → highland sources flow downhill (water mask).
///   4. CarveVolcanoes → hot/dry mountain seeds get lava-mask clusters.
///   5. CarveCivilizations → place N capitals far apart, ring castles/cities/villages.
///   6. ComputeDominance → claim per-tile domination from settlement positions.
///   7. PickBiome per tile → final Tile assignment (water + lava overrides).
/// </summary>
public sealed class WorldGenerator
{
    public int MapW { get; }
    public int MapH { get; }

    public Tile[]   Tiles      { get; }
    public float[]  Height     { get; }
    public float[]  Moist      { get; }
    public bool[]   WaterMask  { get; }
    public bool[]   LavaMask   { get; }
    public byte[]   CivMap     { get; } // 0 = none; otherwise (nation*4 + rank + 1)
    public sbyte[]  DomMap     { get; } // -1 = unowned, else nation index

    // ── Underworld (parallel arrays, same row*MapW+col indexing) ───────────
    // Derived from the overworld via a second noise pass keyed off the same
    // seed, so the cave network is deterministic and "lines up" with the
    // surface: surface rivers/seas become underground rivers/seas, surface
    // mountains become traversal portals to the cave network below.
    public Tile[]   UnderTiles     { get; }
    public float[]  UnderHeight    { get; } // 0..1; <CaveCarveThreshold = open cavern, else solid rock.
    public bool[]   UnderWaterMask { get; } // mirrored from overworld WaterMask.
    public bool[]   UnderLavaMask  { get; } // mirrored from overworld LavaMask.
    public byte[]   UnderCivMap    { get; }
    public sbyte[]  UnderDomMap    { get; }
    /// <summary>Tiles where the player/armies can travel between layers
    /// (i.e., mountain entrances). Same (col,row) index space as the
    /// overworld arrays — a true bit means BOTH the surface tile here AND
    /// the underworld tile here are portal endpoints.</summary>
    public bool[]   PortalMask     { get; }

    /// <summary>Underworld noise threshold — UnderHeight values below this
    /// are walkable cavern; above are solid rock walls.</summary>
    public const float CaveCarveThreshold = 0.55f;
    /// <summary>Overworld height that counts as "mountain" for portal
    /// placement — kept in sync with the biome decision tree (where >=0.72
    /// produces Small/Mountains/Snowy etc.).</summary>
    public const float MountainHeightThreshold = 0.72f;

    /// <summary>How far each settlement projects ownership during the initial
    /// dominance pass, by rank (0 village → 3 fortress). The Sim later replaces
    /// this with its dynamic <see cref="Sim.ComputeDominion"/>; this is just
    /// the bootstrap so the world has a sensible filter on first render.</summary>
    public int[] InfluenceByRank { get; set; } = { 3, 5, 8, 12 };

    public WorldGenerator(int mapW, int mapH)
    {
        MapW = mapW; MapH = mapH;
        int n = mapW * mapH;
        Tiles      = new Tile[n];
        Height     = new float[n];
        Moist      = new float[n];
        WaterMask  = new bool[n];
        LavaMask   = new bool[n];
        CivMap     = new byte[n];
        DomMap     = new sbyte[n];

        UnderTiles     = new Tile[n];
        UnderHeight    = new float[n];
        UnderWaterMask = new bool[n];
        UnderLavaMask  = new bool[n];
        UnderCivMap    = new byte[n];
        UnderDomMap    = new sbyte[n];
        PortalMask     = new bool[n];
    }

    /// <summary>Generate (or re-generate) the world using the given seed. Pass
    /// the actual realm count from Sim so the civ carver places exactly that
    /// many capitals; capped by <paramref name="maxNations"/> for safety.
    /// <paramref name="prefersMountains"/> is called per nation index; returning
    /// true forces that nation's capital and settlements onto highland/mountain
    /// terrain (and grants them an underworld dominion expansion). Other
    /// nations are placed away from mountain peaks.</summary>
    public void Generate(int seed, int realmCount, int maxNations,
        Func<int, string[]?>? strictAffinity = null)
    {
        var elev   = new Noise(seed);
        var moistN = new Noise(seed + 9173);
        var temp   = new Noise(seed + 2741);
        var detail = new Noise(seed + 5519);
        var rng    = new SeededRng(seed);
        Array.Clear(WaterMask);
        Array.Clear(LavaMask);
        Array.Clear(CivMap);
        Array.Fill(DomMap, (sbyte)-1);
        Array.Clear(UnderWaterMask);
        Array.Clear(UnderLavaMask);
        Array.Clear(UnderCivMap);
        Array.Fill(UnderDomMap, (sbyte)-1);
        Array.Clear(PortalMask);

        _tempMap   = new float[MapW * MapH];
        _detailMap = new float[MapW * MapH];
        var tempMap = _tempMap; var detailMap = _detailMap; // local aliases

        // Pass 1 — cave-style elevation noise. Single Fbm sample, threshold-
        // split: noise below LandThreshold becomes ocean (remapped to the
        // 0..0.30 sea-floor band the biome tree expects), noise above becomes
        // land (remapped to 0.30..1.0 so the biome tree's mountain/hill/plains
        // thresholds still apply unchanged). The circular continent falloff
        // is gone — land/sea shape now comes entirely from the noise field,
        // producing organic, branching continents instead of one forced
        // central blob.
        const float LandThreshold = 0.50f;
        for (int row = 0; row < MapH; row++)
        for (int col = 0; col < MapW; col++)
        {
            float wx = col * 0.6f + (row & 1) * 0.3f;
            float wy = row * 0.6f;
            float n = elev.Fbm(wx * 0.040f, wy * 0.040f, 5);

            // Ocean: linear into 0..0.30 (deep → shallow). Land: a
            // bottom-heavy power curve into 0.30..1.0 — linear stretching
            // dumped far too much land into the hill/mountain bands. With the
            // exponent, the bulk of land sits low (plains/grass/forest/desert,
            // chosen by moisture+temperature) and only the rare highest noise
            // reaches hills (>0.58) / mountains (>0.72) / peaks (>0.86). Net:
            // far fewer mountains, much richer lowland biome variety.
            float h;
            if (n < LandThreshold)
            {
                h = (n / LandThreshold) * 0.30f;
            }
            else
            {
                float f = (n - LandThreshold) / (1f - LandThreshold); // 0..1
                const float ELEV_EXP = 1.8f; // >1 = lowland-heavy; 1.8 keeps
                                             // occasional mountain clusters
                                             // (not ranges, not zero)
                h = 0.30f + MathF.Pow(f, ELEV_EXP) * 0.70f;
            }

            float m = moistN.Fbm(wx * 0.045f, wy * 0.045f, 4);

            // Temperature: warm equator, cold poles, elevation cooling.
            // Latitude derived inline since the continent-falloff variable
            // it used to share is gone.
            float lat = MathF.Abs((row / (float)MapH - 0.5f) * 2f);
            float t = (1f - lat) * 0.85f + temp.Fbm(wx * 0.05f, wy * 0.05f, 3) * 0.15f;
            if (h > 0.55f) t -= (h - 0.55f) * 0.6f;
            t = Math.Clamp(t, 0f, 1f);

            int idx = row * MapW + col;
            Height[idx] = h;
            Moist[idx] = m;
            tempMap[idx] = t;
            detailMap[idx] = detail.Fbm(wx * 0.18f, wy * 0.18f, 2);
        }

        // Pass 1b — guarantee a few real mountain massifs. The bottom-heavy
        // elevation curve can leave a seed almost mountain-free, which would
        // strand mountain-locked races (dwarves). Force-raise 3–5 seeded
        // blobs of interior land into the mountain band so there are always
        // "a couple of mountain chains" for dwarves to settle.
        CarveMountainRanges(rng);

        // Pass 2 — water + lava + civ carving.
        CarveLakes(rng);
        CarveRivers(rng);
        CarveVolcanoes(rng);
        CarveCivilizations(rng, realmCount, maxNations, strictAffinity);
        ComputeDominance();

        // Pass 2b — underworld derivation. Same (col,row) index space as the
        // overworld. Cavern carved by a second noise field; water and lava
        // mirrored from the surface so an overworld river has an underground
        // twin; mountain tiles become portal endpoints connecting the two
        // layers.
        CarveUnderworld(seed);
        // Pass 2c — mountain-dweller nations (dwarves) project their dominion
        // down through their surface portals and claim a chunk of the cavern
        // network below. Has to run AFTER CarveUnderworld since it needs the
        // PortalMask and UnderTiles populated to know what's walkable.
        ExpandMountainDwellerUnderworld(strictAffinity);

        // Pass 3 — biome assignment, with water/lava overriding.
        for (int row = 0; row < MapH; row++)
        for (int col = 0; col < MapW; col++)
        {
            int idx = row * MapW + col;
            float h = Height[idx];
            float m = Moist[idx];
            float t = tempMap[idx];
            float v = detailMap[idx];
            float j = (float)rng.Next();

            if (WaterMask[idx])
            {
                int waterN = 0;
                for (int k = 0; k < 6; k++)
                {
                    var (nc, nr) = HexLayout.Neighbor(col, row, k);
                    if ((uint)nc >= MapW || (uint)nr >= MapH) { waterN++; continue; }
                    int ni = nr * MapW + nc;
                    if (WaterMask[ni] || Height[ni] < 0.30f) waterN++;
                }
                Tiles[idx] = waterN >= 5 ? Tile.Water : Tile.ShallowWaters;
                continue;
            }

            if (LavaMask[idx]) { Tiles[idx] = Tile.LavaMountain; continue; }
            Tiles[idx] = PickBiome(h, m, t, v, j);
        }
    }

    public bool IsHabitable(int idx)
    {
        if (WaterMask[idx] || LavaMask[idx]) return false;
        if (CivMap[idx] != 0) return false;
        float h = Height[idx];
        // Sea level is 0.30. Bumped from 0.32 → 0.40 so settlements never land
        // on the coastal-fringe tiles that *just barely* read as land — those
        // were what made cities appear to spawn in the water.
        return h >= 0.40f && h <= 0.78f;
    }

    private float[] _tempMap = Array.Empty<float>();
    private float[] _detailMap = Array.Empty<float>();

    /// <summary>The biome a tile WILL be assigned (PickBiome is a pure
    /// function of height/moist/temp/detail), usable before Pass 3 runs.
    /// j is fixed — it only perturbs rare cosmetic variants, never the
    /// mountain/forest/desert classification we gate on.</summary>
    public Tile BiomeAt(int idx)
        => PickBiome(Height[idx], Moist[idx],
                     idx < _tempMap.Length ? _tempMap[idx] : 0.5f,
                     idx < _detailMap.Length ? _detailMap[idx] : 0.5f, 0.5f);

    /// <summary>Habitability for a race. <paramref name="strictAffinity"/> is
    /// the race's HARD biome whitelist (dwarves → mountains, elves → forests);
    /// null = unrestricted (humans/evil) → the old height band, capped below
    /// the mountain threshold so they don't squat dwarf peaks.</summary>
    public bool IsHabitableFor(int idx, string[]? strictAffinity)
    {
        if (WaterMask[idx] || LavaMask[idx]) return false;
        if (CivMap[idx] != 0) return false;
        if (strictAffinity != null)
        {
            string b = BiomeAt(idx).ToString();
            for (int i = 0; i < strictAffinity.Length; i++)
                if (strictAffinity[i] == b) return true;
            return false;
        }
        float h = Height[idx];
        return h >= 0.40f && h < MountainHeightThreshold;
    }

    /// <summary>True if a strict affinity set is mountain-based (drives the
    /// dwarven underworld expansion). Mountain if every listed biome name
    /// contains "Mountain".</summary>
    private static bool IsMountainAffinity(string[]? aff)
    {
        if (aff == null || aff.Length == 0) return false;
        foreach (var a in aff) if (!a.Contains("Mountain")) return false;
        return true;
    }

    /// <summary>True if this hex is firmly inside a continent — at least
    /// <paramref name="minLandNeighbors"/> of its 6 neighbors are also land.
    /// Used by capital placement so realms don't spawn on a tiny coastal
    /// island or a peninsular tip surrounded by open sea.</summary>
    public bool IsContinentInterior(int col, int row, int minLandNeighbors = 5)
    {
        int landN = 0;
        for (int k = 0; k < 6; k++)
        {
            var (nc, nr) = HexLayout.Neighbor(col, row, k);
            if ((uint)nc >= MapW || (uint)nr >= MapH) continue;
            int ni = nr * MapW + nc;
            if (Height[ni] >= 0.30f && !WaterMask[ni] && !LavaMask[ni]) landN++;
        }
        return landN >= minLandNeighbors;
    }

    private void SetCiv(int idx, int nation, int rank)
        => CivMap[idx] = (byte)(nation * 4 + rank + 1);

    // ── Carve passes ───────────────────────────────────────────────────────

    /// <summary>Force-raise a handful of interior-land blobs into the mountain
    /// band so every world has real mountain chains (dwarven homeland). Center
    /// peaks at ~0.92, tapering to hills at the rim, so it reads as a massif
    /// not a spike. Only raises existing land (Height ≥ sea level) and never
    /// touches water/lava tiles.</summary>
    private void CarveMountainRanges(SeededRng rng)
    {
        int ranges = rng.NextInt(3, 5);
        int margin = Math.Max(6, MapW / 12);
        for (int rIdx = 0, attempts = 0; rIdx < ranges && attempts < 400; attempts++)
        {
            int sc = rng.NextInt(margin, MapW - margin);
            int sr = rng.NextInt(margin, MapH - margin);
            int sIdx = sr * MapW + sc;
            // Seed must be land, not already a peak, away from water.
            if (Height[sIdx] < 0.34f || Height[sIdx] > 0.70f) continue;
            if (WaterMask[sIdx] || LavaMask[sIdx]) continue;
            if (!IsContinentInterior(sc, sr, 5)) continue;

            // Elongated massif: a few overlapping blobs along a random axis.
            int lobes = rng.NextInt(2, 4);
            float ang = (float)rng.Next() * MathF.PI;
            int lx = sc, ly = sr;
            for (int lobe = 0; lobe < lobes; lobe++)
            {
                int radius = rng.NextInt(4, 8);
                for (int dy = -radius; dy <= radius; dy++)
                for (int dx = -radius; dx <= radius; dx++)
                {
                    int cx = lx + dx, cy = ly + dy;
                    if ((uint)cx >= MapW || (uint)cy >= MapH) continue;
                    int ci = cy * MapW + cx;
                    if (WaterMask[ci] || LavaMask[ci]) continue;
                    if (Height[ci] < 0.30f) continue;            // keep sea as sea
                    float dist = MathF.Sqrt(dx * dx + dy * dy);
                    if (dist > radius) continue;
                    float k = 1f - dist / radius;                // 1 center → 0 rim
                    float target = 0.62f + 0.30f * k;            // hills rim → peak core
                    if (Height[ci] < target) Height[ci] = target;
                }
                // March the next lobe along the ridge axis.
                lx += (int)MathF.Round(MathF.Cos(ang) * rng.NextInt(4, 7));
                ly += (int)MathF.Round(MathF.Sin(ang) * rng.NextInt(4, 7));
                if ((uint)lx >= MapW || (uint)ly >= MapH) break;
            }
            rIdx++;
        }
    }

    private void CarveLakes(SeededRng rng)
    {
        int target = rng.NextInt(6, 14);
        int placed = 0, attempts = 0;
        var stack = new Stack<int>();
        var seen = new HashSet<int>();
        var lake = new List<int>();

        while (placed < target && attempts < 800)
        {
            attempts++;
            int sc = rng.NextInt(8, MapW - 8);
            int sr = rng.NextInt(8, MapH - 8);
            int sIdx = sr * MapW + sc;
            float sh = Height[sIdx];
            if (sh < 0.34f || sh > 0.55f) continue;
            if (Moist[sIdx] < 0.42f) continue;
            if (WaterMask[sIdx]) continue;

            // Reject if any ocean is within ~6 hex rings.
            bool nearOcean = false;
            for (int dr = -6; dr <= 6 && !nearOcean; dr++)
            for (int dc = -6; dc <= 6 && !nearOcean; dc++)
            {
                int nc = sc + dc, nr = sr + dr;
                if ((uint)nc >= MapW || (uint)nr >= MapH) continue;
                if (Height[nr * MapW + nc] < 0.30f) nearOcean = true;
            }
            if (nearOcean) continue;

            stack.Clear(); seen.Clear(); lake.Clear();
            stack.Push(sIdx);
            float ceiling = sh + 0.045f;
            int maxSize = rng.NextInt(10, 40);

            while (stack.Count > 0 && lake.Count < maxSize)
            {
                int idx = stack.Pop();
                if (!seen.Add(idx)) continue;
                if (WaterMask[idx]) continue;
                float h = Height[idx];
                if (h < 0.30f || h > ceiling) continue;
                lake.Add(idx);
                int rr = idx / MapW, cc = idx % MapW;
                for (int k = 0; k < 6; k++)
                {
                    var (nc, nr) = HexLayout.Neighbor(cc, rr, k);
                    if ((uint)nc >= MapW || (uint)nr >= MapH) continue;
                    stack.Push(nr * MapW + nc);
                }
            }
            if (lake.Count < 5) continue;
            foreach (var i in lake) WaterMask[i] = true;
            placed++;
        }
    }

    private void CarveCivilizations(SeededRng rng, int realmCount, int maxNations,
        Func<int, string[]?>? strictAffinity)
    {
        int nationsWanted = Math.Min(maxNations, realmCount);
        if (nationsWanted <= 0) nationsWanted = 3; // fallback before races load
        var capitals = new (int c, int r, string[]? aff)[nationsWanted];
        bool[] placed = new bool[nationsWanted];
        // Tighter separation on smaller maps so 9 realms still fit on 80×80.
        // Was 0.16/0.32 → 0.11/0.24 (with the 0.02 per-realm taper).
        float minSep = MathF.Max(MapW * 0.11f, MapW * (0.24f - 0.015f * nationsWanted));
        // Margin from the map edge — wider on bigger maps. 6 hex inset works for 80.
        int margin = Math.Max(4, MapW / 14);

        // Place each nation individually so we can apply the right
        // habitability filter per nation. Dwarven nations need highland
        // tiles; everyone else wants lowland.
        for (int n = 0; n < nationsWanted; n++)
        {
            string[]? aff = strictAffinity?.Invoke(n);
            int attempts = 0;
            while (!placed[n] && attempts < 3000)
            {
                attempts++;
                int c = rng.NextInt(margin, MapW - margin);
                int r = rng.NextInt(margin, MapH - margin);
                int idx = r * MapW + c;
                if (!IsHabitableFor(idx, aff)) continue;
                if (!IsContinentInterior(c, r, 5)) continue;
                bool ok = true;
                for (int j = 0; j < n; j++)
                {
                    if (!placed[j]) continue;
                    if (HexLayout.HexDistance(capitals[j].c, capitals[j].r, c, r) < minSep)
                    { ok = false; break; }
                }
                if (!ok) continue;
                capitals[n] = (c, r, aff);
                placed[n] = true;
            }
            // Relaxed fallback — drop the ≥5-neighbor rule to ≥3 (terrain
            // lock still enforced).
            attempts = 0;
            while (!placed[n] && attempts < 1500)
            {
                attempts++;
                int c = rng.NextInt(margin, MapW - margin);
                int r = rng.NextInt(margin, MapH - margin);
                int idx = r * MapW + c;
                if (!IsHabitableFor(idx, aff)) continue;
                if (!IsContinentInterior(c, r, 3)) continue;
                bool ok = true;
                for (int j = 0; j < n; j++)
                {
                    if (!placed[j]) continue;
                    if (HexLayout.HexDistance(capitals[j].c, capitals[j].r, c, r) < minSep)
                    { ok = false; break; }
                }
                if (!ok) continue;
                capitals[n] = (c, r, aff);
                placed[n] = true;
            }
            // Deterministic FULL-MAP scan for strict races: random sampling
            // misses small mountain/forest pockets, which is why dwarves
            // "didn't spawn". Walk every interior tile of the race's biome
            // and take the first that respects separation. Guarantees a
            // strict race spawns on its terrain whenever ANY exists.
            if (!placed[n] && aff != null)
            {
                for (int r = margin; r < MapH - margin && !placed[n]; r++)
                for (int c = margin; c < MapW - margin && !placed[n]; c++)
                {
                    int idx = r * MapW + c;
                    if (!IsHabitableFor(idx, aff)) continue;
                    if (!IsContinentInterior(c, r, 3)) continue;
                    bool ok = true;
                    for (int j = 0; j < n; j++)
                    {
                        if (!placed[j]) continue;
                        if (HexLayout.HexDistance(capitals[j].c, capitals[j].r, c, r) < minSep)
                        { ok = false; break; }
                    }
                    if (!ok) continue;
                    capitals[n] = (c, r, aff);
                    placed[n] = true;
                }
                // If separation starved it, take ANY affinity interior tile.
                if (!placed[n])
                {
                    for (int r = margin; r < MapH - margin && !placed[n]; r++)
                    for (int c = margin; c < MapW - margin && !placed[n]; c++)
                    {
                        int idx = r * MapW + c;
                        if (!IsHabitableFor(idx, aff)) continue;
                        if (!IsContinentInterior(c, r, 3)) continue;
                        capitals[n] = (c, r, aff);
                        placed[n] = true;
                    }
                }
            }
            // Absolute last resort: the race's biome doesn't exist anywhere
            // on this seed at all → drop the lock so the realm still ships.
            if (!placed[n] && aff != null)
            {
                attempts = 0;
                while (!placed[n] && attempts < 1500)
                {
                    attempts++;
                    int c = rng.NextInt(margin, MapW - margin);
                    int r = rng.NextInt(margin, MapH - margin);
                    int idx = r * MapW + c;
                    if (!IsHabitableFor(idx, null)) continue;
                    if (!IsContinentInterior(c, r, 3)) continue;
                    bool ok = true;
                    for (int j = 0; j < n; j++)
                    {
                        if (!placed[j]) continue;
                        if (HexLayout.HexDistance(capitals[j].c, capitals[j].r, c, r) < minSep)
                        { ok = false; break; }
                    }
                    if (!ok) continue;
                    capitals[n] = (c, r, null);
                    placed[n] = true;
                }
            }
        }

        for (int n = 0; n < nationsWanted; n++)
        {
            if (!placed[n]) continue;
            var (cc, cr, aff) = capitals[n];
            SetCiv(cr * MapW + cc, n, 3); // fortress at capital
            int castles  = rng.NextInt(2, 4);
            int cities   = rng.NextInt(4, 7);
            int villages = rng.NextInt(8, 16);
            PlaceRing(cc, cr, n, 2, 5,  castles,  rng, 2, aff);
            PlaceRing(cc, cr, n, 3, 7,  cities,   rng, 1, aff);
            PlaceRing(cc, cr, n, 4, 11, villages, rng, 0, aff);
        }
    }

    private void ComputeDominance()
    {
        var bestDist = new float[MapW * MapH];
        Array.Fill(bestDist, float.MaxValue);
        for (int row = 0; row < MapH; row++)
        for (int col = 0; col < MapW; col++)
        {
            int idx = row * MapW + col;
            if (CivMap[idx] == 0) continue;
            int packed = CivMap[idx] - 1;
            int nation = packed / 4;
            int rank = packed % 4;
            int radius = InfluenceByRank[rank];

            int rMin = Math.Max(0, row - radius);
            int rMax = Math.Min(MapH - 1, row + radius);
            int cMin = Math.Max(0, col - radius);
            int cMax = Math.Min(MapW - 1, col + radius);
            for (int rr = rMin; rr <= rMax; rr++)
            for (int cc = cMin; cc <= cMax; cc++)
            {
                float d = HexLayout.HexDistance(col, row, cc, rr);
                if (d > radius) continue;
                int ni = rr * MapW + cc;
                if (d < bestDist[ni]) { bestDist[ni] = d; DomMap[ni] = (sbyte)nation; }
            }
        }
    }

    private void PlaceRing(int cc, int cr, int nation, int minR, int maxR, int count,
        SeededRng rng, int rank, string[]? strictAffinity)
    {
        int placed = 0, attempts = 0;
        while (placed < count && attempts < count * 40)
        {
            attempts++;
            int dc = rng.NextInt(-maxR, maxR);
            int dr = rng.NextInt(-maxR, maxR);
            int c = cc + dc, r = cr + dr;
            if ((uint)c >= MapW || (uint)r >= MapH) continue;
            float dist = HexLayout.HexDistance(cc, cr, c, r);
            if (dist < minR || dist > maxR) continue;
            int idx = r * MapW + c;
            if (!IsHabitableFor(idx, strictAffinity)) continue;
            // Settlements (not just capitals) must sit on continent interior —
            // at least 4 of 6 neighbors land. Stops cities from popping up on
            // coastal tips and 1-hex islets.
            if (!IsContinentInterior(c, r, 4)) continue;
            SetCiv(idx, nation, rank);
            placed++;
        }
    }

    private void CarveVolcanoes(SeededRng rng)
    {
        int target = rng.NextInt(4, 11);
        int placed = 0, attempts = 0;
        var frontier = new List<int>();
        while (placed < target && attempts < 600)
        {
            attempts++;
            int c = rng.NextInt(4, MapW - 4);
            int r = rng.NextInt(4, MapH - 4);
            int idx = r * MapW + c;
            if (WaterMask[idx] || LavaMask[idx]) continue;
            if (Height[idx] < 0.62f) continue;
            if (Moist[idx] > 0.55f) continue;

            int size = rng.NextInt(2, 6);
            LavaMask[idx] = true;
            frontier.Clear(); frontier.Add(idx);
            int grown = 1;

            while (grown < size && frontier.Count > 0)
            {
                int pickAt = rng.NextInt(0, frontier.Count - 1);
                int from = frontier[pickAt];
                frontier.RemoveAt(pickAt);
                int fr = from / MapW, fc = from % MapW;
                for (int k = 0; k < 6 && grown < size; k++)
                {
                    var (nc, nr) = HexLayout.Neighbor(fc, fr, k);
                    if ((uint)nc >= MapW || (uint)nr >= MapH) continue;
                    int ni = nr * MapW + nc;
                    if (LavaMask[ni] || WaterMask[ni]) continue;
                    if (Height[ni] < 0.55f) continue;
                    LavaMask[ni] = true;
                    frontier.Add(ni);
                    grown++;
                }
            }
            placed++;
        }
    }

    private void CarveRivers(SeededRng rng)
    {
        int target = rng.NextInt(10, 24);
        int placed = 0, attempts = 0;
        var seen = new HashSet<int>();
        var path = new List<int>();
        while (placed < target && attempts < 800)
        {
            attempts++;
            int c = rng.NextInt(4, MapW - 4);
            int r = rng.NextInt(4, MapH - 4);
            int idx = r * MapW + c;
            float h = Height[idx];
            if (h < 0.62f || h > 0.88f) continue;
            if (Moist[idx] < 0.38f) continue;
            if (WaterMask[idx]) continue;

            seen.Clear(); path.Clear();
            int cc = c, rr = r;
            bool reachedDrain = false;
            for (int step = 0; step < MapW * 2; step++)
            {
                int curIdx = rr * MapW + cc;
                if (!seen.Add(curIdx)) break;
                if (Height[curIdx] < 0.30f) { reachedDrain = true; break; }
                if (WaterMask[curIdx]) { reachedDrain = true; break; }
                path.Add(curIdx);
                float curH = Height[curIdx];
                float bestH = curH;
                int bestC = cc, bestR = rr;
                for (int k = 0; k < 6; k++)
                {
                    var (nc, nr) = HexLayout.Neighbor(cc, rr, k);
                    if ((uint)nc >= MapW || (uint)nr >= MapH) continue;
                    float nh = Height[nr * MapW + nc];
                    if (nh < bestH) { bestH = nh; bestC = nc; bestR = nr; }
                }
                if (bestC == cc && bestR == rr)
                {
                    int dir = rng.NextInt(0, 5);
                    var (nc, nr) = HexLayout.Neighbor(cc, rr, dir);
                    if ((uint)nc >= MapW || (uint)nr >= MapH) break;
                    cc = nc; rr = nr;
                }
                else { cc = bestC; rr = bestR; }
            }
            if (!reachedDrain || path.Count < 6) continue;
            foreach (var i in path) WaterMask[i] = true;
            placed++;
        }
    }

    // ── Biome decision tree ────────────────────────────────────────────────

    private static Tile PickBiome(float h, float m, float t, float v, float j)
    {
        if (h < 0.30f)
        {
            if (h < 0.10f)
            {
                if (j < 0.005f) return Tile.DeepWaterIsland;
                if (j < 0.04f)  return Tile.DeepWatersStones;
                return Tile.DeepWaters;
            }
            if (h < 0.22f) return Tile.Water;
            return Tile.ShallowWaters;
        }
        if (h > 0.86f)
        {
            if (t < 0.22f) return Tile.DenseSnowyMountains;
            if (t > 0.78f && m < 0.32f) return Tile.AridMountains;
            if (t < 0.42f) return Tile.SnowyMountains;
            return Tile.Mountains;
        }
        if (h > 0.72f)
        {
            if (t < 0.30f) return v < 0.45f ? Tile.SnowLargeMountains : Tile.SnowSmallMountains;
            if (t > 0.78f && m < 0.32f) return Tile.AridMountains;
            return v < 0.45f ? Tile.SmallMountains : Tile.Mountains;
        }
        if (h > 0.58f)
        {
            if (t < 0.32f) return v < 0.50f ? Tile.SnowSmallMountains : Tile.SnowLargeMountains;
            if (m > 0.55f) return v < 0.45f ? Tile.Hills : Tile.SparseHills;
            return v < 0.50f ? Tile.PlainsPlateau : Tile.Hills;
        }
        if (t < 0.30f)
        {
            if (m > 0.55f) return v < 0.50f ? Tile.SnowForest : Tile.SparseSnowForest;
            if (m > 0.32f) return v < 0.50f ? Tile.SparseSnowForest : Tile.SnowBushes;
            return v < 0.55f ? Tile.SnowStones : Tile.SnowBushes;
        }
        if (t > 0.62f && m < 0.40f)
        {
            // Warm + dry → desert. Loosened from (t>0.70, m<0.32) so a real
            // desert band actually forms instead of barely triggering. The
            // hottest core becomes hot desert; the rest is regular desert.
            if (t > 0.80f) return Tile.HotDesert;
            if (j < 0.012f) return Tile.DesertOasis;
            if (v < 0.20f) return Tile.DesertRocks;
            if (v < 0.38f) return Tile.DesertDunes;
            if (v < 0.55f) return Tile.DenseCactusDesert;
            if (v < 0.75f) return Tile.CactusDesert;
            return Tile.Desert;
        }
        // Swamp belt: warm, very wet, low-lying land (wetlands hugging the
        // coast/lowlands), checked before the tropical-forest band. The
        // wettest, lowest ground becomes DEEP swamp for variety; the rest
        // is regular swamp.
        if (m > 0.70f && t > 0.50f && h < 0.50f)
            return (m > 0.82f && h < 0.42f) ? Tile.DeepSwamp : Tile.Swamp;
        if (t > 0.68f && m > 0.62f)
        {
            if (v < 0.35f) return Tile.TropicalDenseForest;
            if (v < 0.60f) return Tile.DenseForest;
            return Tile.Forest;
        }
        if (t < 0.42f)
        {
            if (m > 0.55f) return v < 0.50f ? Tile.PineForest : Tile.SparsePine;
            if (m > 0.30f) return v < 0.50f ? Tile.SparsePine : Tile.Plains;
            return Tile.Plains;
        }
        if (m > 0.60f)
        {
            if (v < 0.18f) return Tile.DenseForestClearing;
            if (v < 0.45f) return Tile.DenseForest;
            if (v < 0.70f) return Tile.Forest;
            return Tile.SparseForest;
        }
        if (m > 0.42f)
        {
            // Temperate green band — now forest-dominant (varied: regular /
            // sparse / willow / cherry) so the giant open fields are mostly
            // woodland, with open grass/flowers as the minority clearing.
            if (v < 0.30f) return Tile.Forest;
            if (v < 0.48f) return Tile.SparseForest;
            if (v < 0.60f) return Tile.DenseForest;            // → WILLOW
            if (v < 0.70f) return Tile.DenseForestClearing;    // → CHERRY
            if (v < 0.82f) return Tile.Clearing;
            if (v < 0.92f) return Tile.GrassFlowers;
            return Tile.Grass;
        }
        if (m > 0.28f)
        {
            if (v < 0.08f) return Tile.PlainsValley;
            if (v < 0.16f) return Tile.PlainsCliff;
            if (v < 0.22f) return Tile.PlainsCliff2;
            if (v < 0.28f) return Tile.PlainsCliff3;
            if (v < 0.55f) return Tile.Plains;
            if (v < 0.85f) return Tile.Grass;
            return Tile.GrassFlowers;
        }
        // Driest non-desert land (m <= 0.28): mostly bare dirt with scrubby
        // plains/grass mixed in — gives the "dirt" biome a real footprint in
        // arid-but-not-desert zones instead of it being a rare remap.
        if (v < 0.45f) return Tile.PlainsCliff;   // → "dirt" (TileDb.Family)
        if (v < 0.75f) return Tile.Plains;
        return Tile.Grass;
    }

    // ── Underworld derivation ──────────────────────────────────────────────

    /// <summary>
    /// Derives the underworld layer from the freshly-built overworld arrays.
    /// Three inputs feed the cavern carve:
    ///   1. A second noise field (seed+7741) gives the base solid-rock vs
    ///      open-cavern pattern.
    ///   2. Overworld <see cref="WaterMask"/> is mirrored so any surface
    ///      river or sea has an underground counterpart at the same hex —
    ///      water "leaks through" between layers.
    ///   3. Overworld <see cref="LavaMask"/> is mirrored for the same reason.
    /// Mountain tiles on the surface become <see cref="PortalMask"/> entries;
    /// the underworld tile at the same (col,row) is force-carved into open
    /// cavern so the stairs land in walkable space rather than solid rock.
    /// All keyed off the shared <paramref name="seed"/>, so the underworld
    /// is fully deterministic with the overworld.
    /// </summary>
    private void CarveUnderworld(int seed)
    {
        var caveNoise = new Noise(seed + 7741);
        var detail    = new Noise(seed + 3187);

        // Pass A — sample cave-noise into UnderHeight and seed PortalMask.
        for (int row = 0; row < MapH; row++)
        for (int col = 0; col < MapW; col++)
        {
            int idx = row * MapW + col;
            // Different frequency from the overworld so caves don't mirror
            // surface elevation — we want the cavern network to feel like
            // its own geography. fBm with 5 octaves keeps it organic.
            float wx = col * 0.6f + (row & 1) * 0.3f;
            float wy = row * 0.6f;
            float h = caveNoise.Fbm(wx * 0.055f, wy * 0.055f, 5);
            UnderHeight[idx] = h;

            // Portal endpoints: every overworld mountain tile is a vertical
            // shaft. We check Height (not the Tiles array, which isn't
            // assigned until the biome pass that runs AFTER us) so this is
            // independent of biome-decision-tree tweaks.
            if (Height[idx] >= MountainHeightThreshold && !WaterMask[idx])
                PortalMask[idx] = true;
        }

        // Pass B — mirror water and lava from the overworld. Three sources:
        //   1. Carved rivers + lakes: directly copied from WaterMask.
        //   2. Open sea: any surface tile below sea level (Height < 0.30)
        //      means the rock above is under deep water, so the cavern
        //      below is flooded too. Without this, the underworld beneath
        //      the ocean would be inhabitable cave instead of a vast
        //      underground sea.
        //   3. Lava: copied from LavaMask (volcanoes pierce through).
        Array.Copy(WaterMask, UnderWaterMask, WaterMask.Length);
        Array.Copy(LavaMask,  UnderLavaMask,  LavaMask.Length);
        for (int i = 0; i < Height.Length; i++)
            if (Height[i] < 0.30f) UnderWaterMask[i] = true;

        // Pass C — biome assignment for the underworld.
        for (int row = 0; row < MapH; row++)
        for (int col = 0; col < MapW; col++)
        {
            int idx = row * MapW + col;

            // Portal tile: force the underworld side into open cavern so
            // stairs are walkable. DesertOasis reads as a "lit pool of
            // surface light" — visually distinct from regular cavern floor.
            if (PortalMask[idx])
            {
                UnderTiles[idx] = Tile.DesertOasis;
                continue;
            }

            // Water mirrored from surface. Pick the underground-sea sprite
            // by what's directly above this tile:
            //   - Surface deep ocean (Height < 0.10) → DeepWaters: vast
            //     pitch-black underground sea matching the ocean above.
            //   - Surface mid ocean (Height < 0.22) → Water: standard
            //     submerged cave.
            //   - Anything else flagged in UnderWaterMask (= rivers, lakes,
            //     coastal shallows) → DeepWatersStones: rocky-bottomed
            //     stream / lake feel that reads as cave plumbing rather
            //     than open ocean.
            if (UnderWaterMask[idx])
            {
                float surfH = Height[idx];
                UnderTiles[idx] = surfH < 0.10f ? Tile.DeepWaters
                                : surfH < 0.22f ? Tile.Water
                                                : Tile.DeepWatersStones;
                continue;
            }

            // Lava mirrored from surface — magma flows from above pierce
            // down through the rock.
            if (UnderLavaMask[idx])
            {
                UnderTiles[idx] = Tile.LavaMountain;
                continue;
            }

            float h = UnderHeight[idx];
            float wx = col * 0.6f + (row & 1) * 0.3f;
            float wy = row * 0.6f;
            float v = detail.Fbm(wx * 0.18f, wy * 0.18f, 2);

            if (h >= CaveCarveThreshold)
            {
                // Solid rock — impassable wall. Arid/red rock palette so
                // the underworld reads as warm-toned stone, not snow-capped
                // surface mountains.
                UnderTiles[idx] = h > 0.78f ? Tile.AridMountains
                                : h > 0.68f ? Tile.SmallMountains
                                            : Tile.AridMountains;
            }
            else
            {
                // Open cavern floor. Desert-row sprites — rocky / dunes /
                // sand — give a dry, dusty cave-floor look distinct from
                // the surface plains palette. Detail noise picks variant.
                UnderTiles[idx] = v < 0.30f ? Tile.DesertRocks
                                : v < 0.55f ? Tile.DesertDunes
                                : v < 0.80f ? Tile.Desert
                                            : Tile.DesertRocks;
            }
        }
    }

    /// <summary>
    /// For every nation whose <see cref="prefersMountains"/> callback returns
    /// true, find that nation's surface settlements that sit on a portal
    /// (mountain) tile and flood-fill the underworld cavern network outwards
    /// from each one, claiming <see cref="UnderDomMap"/> for that nation up
    /// to a fixed radius. The result: dwarven realms automatically own a
    /// chunk of the underworld around every mountain hold they control on
    /// the surface, while non-mountain races (humans, elves) have zero
    /// underworld presence at world-gen.
    /// Stops at solid-rock tiles (UnderTiles == Mountains) since those are
    /// walls; treats water and lava as impassable too.
    /// </summary>
    private void ExpandMountainDwellerUnderworld(Func<int, string[]?>? strictAffinity)
    {
        if (strictAffinity == null) return;
        // A nation expands into the underworld iff it's mountain-locked
        // (dwarves) — mountains are the portals down.
        bool IsMountainNation(int n) => IsMountainAffinity(strictAffinity(n));

        // Per-nation radius for underworld dominion. Bigger than surface
        // settlement radii — dwarven holds carve much wider tunnel networks
        // underground than their visible above-ground footprint.
        const int UNDER_RADIUS = 9;
        // We flood through cavern (open) tiles. A tile is open iff its
        // underworld biome isn't solid rock AND isn't water/lava. Mountain
        // sprites of every flavor count as walls — kept exhaustive even
        // though the underworld biome painter only uses a subset, in case
        // future tweaks add more wall variants.
        bool IsCavernFloor(int idx)
        {
            if (UnderWaterMask[idx] || UnderLavaMask[idx]) return false;
            var t = UnderTiles[idx];
            return t != Tile.Mountains
                && t != Tile.SnowyMountains
                && t != Tile.DenseSnowyMountains
                && t != Tile.SmallMountains
                && t != Tile.SnowSmallMountains
                && t != Tile.SnowLargeMountains
                && t != Tile.AridMountains
                && t != Tile.LavaMountain;
        }

        // Track best (nearest) distance from any portal so that overlapping
        // dwarven realms partition the network like a Voronoi diagram —
        // each cavern tile goes to its nearest dwarven mountain.
        var bestDist = new int[MapW * MapH];
        Array.Fill(bestDist, int.MaxValue);

        // BFS frontier — simple queue of (col,row,distance,nation).
        var queue = new Queue<(int col, int row, int dist, sbyte nation)>();

        // Seed the frontier with every dwarven surface settlement that sits
        // on a portal tile (i.e., is a mountain hold).
        for (int row = 0; row < MapH; row++)
        for (int col = 0; col < MapW; col++)
        {
            int idx = row * MapW + col;
            if (CivMap[idx] == 0) continue;
            if (!PortalMask[idx]) continue;
            int packed = CivMap[idx] - 1;
            int nation = packed / 4;
            if (!IsMountainNation(nation)) continue;

            // Stairs land on the underworld portal tile (we force it to
            // PlainsCliff in CarveUnderworld), so the seed itself is
            // walkable. Claim it.
            if (bestDist[idx] > 0)
            {
                bestDist[idx] = 0;
                UnderDomMap[idx] = (sbyte)nation;
                queue.Enqueue((col, row, 0, (sbyte)nation));
            }
        }

        while (queue.Count > 0)
        {
            var (col, row, dist, nation) = queue.Dequeue();
            if (dist >= UNDER_RADIUS) continue;

            for (int k = 0; k < 6; k++)
            {
                var (nc, nr) = HexLayout.Neighbor(col, row, k);
                if ((uint)nc >= MapW || (uint)nr >= MapH) continue;
                int ni = nr * MapW + nc;
                int newDist = dist + 1;
                // Walls and water-filled tunnels block the flood. Caves
                // beyond a wall require a separate portal to colonize.
                if (!IsCavernFloor(ni)) continue;
                if (newDist >= bestDist[ni]) continue;
                bestDist[ni] = newDist;
                UnderDomMap[ni] = nation;
                queue.Enqueue((nc, nr, newDist, nation));
            }
        }

        // Now that the underworld dominion is established, scatter settlements
        // for every mountain-dweller nation across their cavern domain. Group
        // claimed tiles by nation, pick one deep-cavern seat (castle-rank)
        // plus a handful of cities and villages. Same seed-driven RNG used by
        // CarveCivilizations, so the same seed gives the same dwarven
        // underworld map.
        var rng = new SeededRng(GetHashedSeedFromArrays());
        var tilesByNation = new Dictionary<int, List<int>>();
        for (int idx = 0; idx < UnderDomMap.Length; idx++)
        {
            sbyte nation = UnderDomMap[idx];
            if (nation < 0) continue;
            // Skip the portal tile itself — that's the surface-side mountain
            // hold, not a fresh underworld settlement.
            if (PortalMask[idx]) continue;
            if (!IsCavernFloor(idx)) continue;
            if (!tilesByNation.TryGetValue(nation, out var list))
            {
                list = new List<int>();
                tilesByNation[nation] = list;
            }
            list.Add(idx);
        }

        foreach (var (nation, candidates) in tilesByNation)
        {
            if (candidates.Count == 0) continue;
            // Spawn count scales with dominion size — bigger cavern claim,
            // more deep-rock holds. Cap so a huge dominion doesn't get
            // dozens of underworld villages.
            int castles  = Math.Min(2, candidates.Count / 30 + 1);
            int cities   = Math.Min(4, candidates.Count / 12 + 1);
            int villages = Math.Min(8, candidates.Count / 6  + 2);
            PlaceUnderworldSettlements(candidates, nation, 2, castles,  rng);
            PlaceUnderworldSettlements(candidates, nation, 1, cities,   rng);
            PlaceUnderworldSettlements(candidates, nation, 0, villages, rng);
        }
    }

    /// <summary>Random-pick from a nation's underworld dominion to drop a
    /// rank-`rank` settlement, skipping already-claimed tiles. Mirrors the
    /// surface PlaceRing logic but doesn't need a ring constraint — the
    /// dominion shape itself is the constraint.</summary>
    private void PlaceUnderworldSettlements(List<int> candidates, int nation, int rank, int count, SeededRng rng)
    {
        int placed = 0;
        int attempts = 0;
        while (placed < count && attempts < count * 40 && candidates.Count > 0)
        {
            attempts++;
            int pickAt = rng.NextInt(0, candidates.Count - 1);
            int idx = candidates[pickAt];
            if (UnderCivMap[idx] != 0) continue;
            UnderCivMap[idx] = (byte)(nation * 4 + rank + 1);
            // Remove the consumed tile so the same hex can't be re-picked
            // for a different rank.
            candidates[pickAt] = candidates[^1];
            candidates.RemoveAt(candidates.Count - 1);
            placed++;
        }
    }

    /// <summary>Derive a deterministic seed for underworld-settlement RNG from
    /// the already-computed arrays. We can't take the original `seed`
    /// parameter here without threading it through, and using DateTime.Now
    /// would break determinism. Hash a few sample tiles from UnderHeight
    /// for a cheap stable derivation.</summary>
    private int GetHashedSeedFromArrays()
    {
        int h = 17;
        for (int i = 0; i < UnderHeight.Length; i += 137)
            h = h * 31 + UnderHeight[i].GetHashCode();
        return h;
    }
}
