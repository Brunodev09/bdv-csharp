using BdvEngine;

namespace HexStrategyGameApp;

/// <summary>
/// Self-contained animator for animated mob sprites (assets/mobs): a per-race
/// kit for Hero entities (Human / Elf / Dwarf / Orc — Corrupted-X maps to its
/// base race) and a donkey kit for Caravan / TradeCaravan. Owns every sheet
/// material, the per-entity animation state machine, and a death queue so a
/// hero plays its death animation at its last hex even after the sim removes
/// it. Races without art (Goblin / Demon) are left to the static fallback.
///
/// Sheet convention (assets/mobs/.../_AnimationInfo.txt): 32×32 frames; rows =
/// facing, columns = frames. Idle 16f/200ms · Walk 4f/200ms · Attack 4f/100ms
/// · ChargedAttack 6×3/100ms · Dmg 4f/100ms · Jump 4f/100ms · Die ~12f/100ms
/// (single row). Donkey: Idle 12f, Walk 4f (no combat sheets).
///
/// State machine (priority): Die (death queue) ▸ Attack/Charged (a battle
/// resolved on this hex this turn) ▸ Walk (entity changed hex recently — mobs
/// teleport ~1 hex/turn) ▸ Jump (idle fidget) ▸ Idle. Missing sheets fall back
/// to Walk/Idle. Attack/Jump are one-shot; Idle/Walk loop.
///
/// Decoupled: orchestrator calls <see cref="Load"/> once, <see cref="Sync"/>
/// once per frame with the live entities (drives death detection across both
/// layers), <see cref="Draw"/> per visible mob, <see cref="RenderDeaths"/>
/// after the entity pass, and <see cref="Reset"/> on world regen.
/// </summary>
public sealed class MobAnimator
{
    private enum Anim { Idle, Walk, Attack, Charged, Dmg, Jump, Die }

    private const float WALK_HOLD  = 0.6f;     // seconds of Walk after a move
    private const float FIDGET_MIN = 5f;       // idle Jump fidget window
    private const float FIDGET_MAX = 10f;
    private const float DEATH_HOLD = 1.4f;     // seconds a death animation plays

    private sealed class Sheet
    {
        public Material Mat = null!;
        public int Cols, Rows;
        public float Dur;
        public bool Loop;
        public float Length => Cols * Dur;
    }

    private sealed class Kit
    {
        public readonly Dictionary<Anim, Sheet> Anims = new();
        public bool Has(Anim a) => Anims.ContainsKey(a);
        public Sheet? Get(Anim a) => Anims.TryGetValue(a, out var s) ? s : null;
    }
    /// <summary>Race name (or "Donkey") → kit.</summary>
    private readonly Dictionary<string, Kit> _kits = new();

    private sealed class State
    {
        public int Col, Row;
        public float MovedAt;
        public Anim Cur = Anim.Idle;
        public float CurStart;
        public float NextFidget;
        public bool Alive;
        public WorldLayer Layer;
        public Kit Kit = null!;
        public int Variant;
    }
    private readonly Dictionary<Entity, State> _state = new();

    private sealed class Dying
    {
        public int Col, Row;
        public WorldLayer Layer;
        public float Start;
        public float Hold;        // total seconds this death plays (sheet length)
        public Sheet Sheet = null!;
    }

    /// <summary>Palette shipped for the army sprite sheets.</summary>
    private static readonly string[] COLORS =
        { "blue", "brown", "green", "purple", "red", "turquoise", "yellow" };
    private readonly List<Dying> _dying = new();
    private readonly Random _rng = new();

    private Sheet MakeSheet(string name, string file, int cols, int rows, float dur, bool loop)
    {
        var m = new Material(name, file, Color.White);
        MaterialManager.Register(m);
        return new Sheet { Mat = m, Cols = cols, Rows = rows, Dur = dur, Loop = loop };
    }

    /// <summary>Build one humanoid race kit. <paramref name="dir"/> is the
    /// assets-relative folder, <paramref name="prefix"/> the file prefix
    /// (e.g. "Human"), <paramref name="attackFile"/>/<paramref name="dieFile"/>
    /// the (sometimes irregular) attack/die file names, <paramref
    /// name="dieCols"/> the death sheet's frame count.</summary>
    private void AddRaceKit(string race, string dir, string prefix,
        string attackFile, string dieFile, int dieCols)
    {
        string P(string f) => $"mobs/{dir}/{f}";
        string N(string a) => $"{race.ToLowerInvariant()}_{a}";
        var k = new Kit();
        k.Anims[Anim.Idle]    = MakeSheet(N("idle"),    P($"{prefix}Idle.png"),  16, 4, 0.20f, true);
        k.Anims[Anim.Walk]    = MakeSheet(N("walk"),    P($"{prefix}Walk.png"),   4, 4, 0.20f, true);
        k.Anims[Anim.Attack]  = MakeSheet(N("attack"),  P(attackFile),            4, 4, 0.10f, false);
        k.Anims[Anim.Charged] = MakeSheet(N("charged"), P($"{prefix}ChargedAttack.png"), 6, 3, 0.10f, false);
        k.Anims[Anim.Dmg]     = MakeSheet(N("dmg"),     P($"{prefix}Dmg.png"),    4, 4, 0.10f, false);
        k.Anims[Anim.Jump]    = MakeSheet(N("jump"),    P($"{prefix}Jump.png"),   4, 4, 0.10f, false);
        k.Anims[Anim.Die]     = MakeSheet(N("die"),     P(dieFile),          dieCols, 1, 0.10f, false);
        _kits[race] = k;
    }

    /// <summary>Goblin hero kit — single "green" colour, 6-frame attack,
    /// 19-frame death, no Charged/Jump.</summary>
    private void AddGoblinKit()
    {
        string P(string f) => $"mobs/goblins/{f}";
        var k = new Kit();
        k.Anims[Anim.Idle]   = MakeSheet("goblin_idle",   P("Idle_green.png"),   16, 4, 0.20f, true);
        k.Anims[Anim.Walk]   = MakeSheet("goblin_walk",   P("Walk_green.png"),    4, 4, 0.20f, true);
        k.Anims[Anim.Attack] = MakeSheet("goblin_attack", P("Attack_green.png"),  6, 4, 0.10f, false);
        k.Anims[Anim.Dmg]    = MakeSheet("goblin_dmg",    P("Dmg_green.png"),     4, 4, 0.10f, false);
        k.Anims[Anim.Die]    = MakeSheet("goblin_die",    P("Die_green.png"),    19, 1, 0.10f, false);
        _kits["Goblin"] = k;
    }

    /// <summary>Build the 7 colour variants of an army kit (Idle/Walk/Attack/
    /// Dmg, plus Die for the orc army). Keyed "&lt;baseKey&gt;_&lt;colour&gt;".</summary>
    private void AddArmyKits(string baseKey, string dir, bool withDie, int dieCols)
    {
        foreach (var c in COLORS)
        {
            string P(string f) => $"mobs/{dir}/{f}_{c}.png";
            string N(string a) => $"{baseKey}_{c}_{a}";
            var k = new Kit();
            k.Anims[Anim.Idle]   = MakeSheet(N("idle"),   P("Idle"),   16, 4, 0.20f, true);
            k.Anims[Anim.Walk]   = MakeSheet(N("walk"),   P("Walk"),    4, 4, 0.20f, true);
            k.Anims[Anim.Attack] = MakeSheet(N("attack"), P("Attack"),  6, 4, 0.10f, false);
            k.Anims[Anim.Dmg]    = MakeSheet(N("dmg"),    P("Dmg"),     4, 4, 0.10f, false);
            if (withDie)
                k.Anims[Anim.Die] = MakeSheet(N("die"), P("Die"), dieCols, 1, 0.10f, false);
            _kits[$"{baseKey}_{c}"] = k;
        }
    }

    /// <summary>Create + register every mob sheet. Call once at startup.</summary>
    public void Load()
    {
        AddRaceKit("Human", "humans/base", "Human", "HumanAttack.png",     "HumanSpinDie.png", 12);
        AddRaceKit("Elf",   "elves",       "Elf",   "ElfAttack.png",       "ElfSpinDie.png",   12);
        AddRaceKit("Dwarf", "dwarves",     "Dwarf", "DwarfAttack.png",     "DwarfSpinDie.png", 11);
        AddRaceKit("Orc",   "orcs",        "Orc",   "OrcBaseAttack.png",   "OrcDie.png",       12);
        AddGoblinKit();

        // Army kits. general_army for every non-evil humanoid realm (a
        // distinct colour per civ), orc_army for the Shadow / evil realms
        // (a random colour per army). general has no death sheet.
        AddArmyKits("genarmy", "general_army", withDie: false, dieCols: 0);
        AddArmyKits("orcarmy", "orc_army",     withDie: true,  dieCols: 19);

        // Caravan donkey — Idle/Walk only (no combat/death sheets).
        var d = new Kit();
        d.Anims[Anim.Idle] = MakeSheet("donkey_idle",
            "mobs/caravan/Minifantasy_FarmDonkeyIdle.png", 12, 4, 0.20f, true);
        d.Anims[Anim.Walk] = MakeSheet("donkey_walk",
            "mobs/caravan/Minifantasy_FarmDonkeyWalk.png", 4, 4, 0.20f, true);
        _kits["Donkey"] = d;
    }

    /// <summary>The kit for an entity, or null if it has no animated art
    /// (Demon heroes, vampire hordes → static fallback).</summary>
    private Kit? KitFor(Entity e)
    {
        if (e.Type == EntityType.Caravan || e.Type == EntityType.TradeCaravan)
            return _kits["Donkey"];
        if (e.Type == EntityType.Army)
        {
            var owner = e.Owner;
            if (owner == null) return null;
            if (owner.IsEvil)
            {
                // Shadow / corrupted realms: orc army, random colour per army.
                string c = COLORS[StableHash(e.FirstName + e.Surname) % COLORS.Length];
                return _kits.TryGetValue($"orcarmy_{c}", out var ok) ? ok : null;
            }
            // Every non-evil humanoid realm: general army, one distinct
            // colour per civilization.
            string gc = COLORS[Math.Abs(owner.Index) % COLORS.Length];
            return _kits.TryGetValue($"genarmy_{gc}", out var gk) ? gk : null;
        }
        if (e.Type != EntityType.Hero) return null;
        string r = e.Race?.Name ?? "";
        if (r.StartsWith("Corrupted", StringComparison.OrdinalIgnoreCase))
            r = r.Substring("Corrupted".Length);
        return _kits.TryGetValue(r, out var k) ? k : null;
    }

    /// <summary>True if this entity should be drawn by this animator.</summary>
    public bool Handles(Entity e) => KitFor(e) != null;

    /// <summary>Once per frame: reconcile tracked mobs with the live entity
    /// list. New ones start Idle; ones that vanished are queued for a death
    /// animation at their last hex (only if their kit has a Die sheet).</summary>
    public void Sync(IEnumerable<Entity> entities)
    {
        float now = Time.TotalF;
        foreach (var s in _state.Values) s.Alive = false;

        foreach (var e in entities)
        {
            var kit = KitFor(e);
            if (kit == null) continue;
            if (!_state.TryGetValue(e, out var st))
            {
                st = new State
                {
                    Col = e.Col, Row = e.Row, MovedAt = now,
                    NextFidget = now + Lerp(FIDGET_MIN, FIDGET_MAX, (float)_rng.NextDouble()),
                    Layer = e.Layer, Kit = kit,
                    Variant = StableHash(e.FirstName + e.Surname),
                };
                _state[e] = st;
            }
            if (st.Col != e.Col || st.Row != e.Row)
            {
                st.Col = e.Col; st.Row = e.Row; st.MovedAt = now;
            }
            st.Layer = e.Layer;
            st.Kit = kit;
            st.Alive = true;
        }

        List<Entity>? gone = null;
        foreach (var kv in _state)
        {
            if (kv.Value.Alive) continue;
            (gone ??= new()).Add(kv.Key);
            var st = kv.Value;
            var die = st.Kit.Get(Anim.Die);
            if (die != null)
                _dying.Add(new Dying
                {
                    Col = st.Col, Row = st.Row, Layer = st.Layer, Start = now,
                    Sheet = die, Hold = MathF.Max(DEATH_HOLD, die.Length),
                });
        }
        if (gone != null) foreach (var e in gone) _state.Remove(e);

        for (int i = _dying.Count - 1; i >= 0; i--)
            if (now - _dying[i].Start >= _dying[i].Hold) _dying.RemoveAt(i);
    }

    /// <summary>Draw a live mob animated over its hex. <paramref
    /// name="battledHere"/> = a battle resolved on this hex this turn.</summary>
    public void Draw(Entity e, bool selected, bool hovered, bool isActive, bool battledHere)
    {
        if (!_state.TryGetValue(e, out var st)) return; // Sync owns lifetimes
        float now = Time.TotalF;
        var kit = st.Kit;

        Sheet curSh = kit.Get(st.Cur) ?? kit.Get(Anim.Idle)!;
        bool curOneShot = st.Cur is Anim.Attack or Anim.Charged or Anim.Jump;
        bool curDone = now - st.CurStart >= curSh.Length;

        if (!(curOneShot && !curDone))
        {
            if (battledHere && (kit.Has(Anim.Attack) || kit.Has(Anim.Charged)))
            {
                st.Cur = (st.Variant & 2) == 0 && kit.Has(Anim.Attack) ? Anim.Attack
                       : kit.Has(Anim.Charged) ? Anim.Charged : Anim.Attack;
                st.CurStart = now;
            }
            else if (now - st.MovedAt < WALK_HOLD && kit.Has(Anim.Walk))
            {
                st.Cur = Anim.Walk;
            }
            else if (now >= st.NextFidget && kit.Has(Anim.Jump))
            {
                st.Cur = Anim.Jump;
                st.CurStart = now;
                st.NextFidget = now + Lerp(FIDGET_MIN, FIDGET_MAX, (float)_rng.NextDouble());
            }
            else
            {
                st.Cur = Anim.Idle;
            }
        }

        var sh = kit.Get(st.Cur) ?? kit.Get(Anim.Idle)!;
        int frame = sh.Loop
            ? (int)(now / sh.Dur) % Math.Max(1, sh.Cols)
            : Math.Min(sh.Cols - 1, (int)((now - st.CurStart) / sh.Dur));
        const int rowDir = 0; // front-facing — reads correctly top-down

        float scale = isActive ? BdvEngine.Anim.Pulse(1.0f, 1.16f, period: 0.55f)
                    : (selected || hovered) ? 1.12f : 1.0f;
        DrawSheet(sh, frame, rowDir, e.Col, e.Row, scale, 255);
    }

    /// <summary>Render in-progress deaths on the visible layer. Call once after
    /// the live-entity pass.</summary>
    public void RenderDeaths(WorldLayer viewLayer)
    {
        if (_dying.Count == 0) return;
        float now = Time.TotalF;
        foreach (var d in _dying)
        {
            if (d.Layer != viewLayer) continue;
            int frame = Math.Min(d.Sheet.Cols - 1, (int)((now - d.Start) / d.Sheet.Dur));
            float t = (now - d.Start) / d.Hold;
            byte a = (byte)Math.Clamp(255f * (t < 0.66f ? 1f : 1f - (t - 0.66f) / 0.34f), 0f, 255f);
            DrawSheet(d.Sheet, frame, 0, d.Col, d.Row, 1f, a);
        }
    }

    /// <summary>Forget all state — call on world regen so a rebuild isn't read
    /// as a mass death.</summary>
    public void Reset()
    {
        _state.Clear();
        _dying.Clear();
    }

    private void DrawSheet(Sheet sh, int frame, int rowDir, int col, int row, float scale, byte alpha)
    {
        float w = HexLayout.TILE_W * scale, h = HexLayout.TILE_H * scale;
        HexLayout.GetCellRect(col, row, out float x, out float y);
        x += (HexLayout.TILE_W - w) * 0.5f;
        y += (HexLayout.TILE_H - h) * 0.5f;
        SpriteBatcher.DrawTexture(sh.Mat, frame, rowDir, sh.Cols, sh.Rows,
            x, y, w, h, new Color(255, 255, 255, alpha), SpriteLayer.Ground);
    }

    private static float Lerp(float a, float b, float t) => a + (b - a) * t;

    private static int StableHash(string s)
    {
        int h = 17;
        foreach (char c in s) h = unchecked(h * 31 + c);
        return h & 0x7fffffff;
    }
}
