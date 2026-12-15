# MALLEUS — the demon intelligence (map, findings, design)

REQUESTS #221 (user 2026-11-15): "Review and improve the entire daemon intelligence … behaviors contradict each other and
overlap each other … fix those contradictions, but also improve it significantly." Agent `demons`, workspace
`~/dev/bdv-mal/demons`. This file has three parts: **1. the map as it was** (phase 1, before any change), **2. the
findings** (contradictions and overlaps, with evidence), **3. the design** that replaces it (phase 2) and what was built.

A note on the run's shape (checked in code, 2026-11-15): the C# session is the **run** of 1, 2 or 3 demons at once by the
path (Pilgrim / Exorcist / Penitent, Custom, `--demons`), `Session/Run.cs` `RunDemons()` / `SetupRun()` — the user's
2026-11-02 redesign. The earlier "long vigil" of one demon per chapter (2026-10-27) is not in the code; "chapter" survives
only as `SkyHorrors.Director.Chapter()` (risen witches beyond the first + fallen ones). Nothing below changes the run's shape.

---

## 1. The map (as found, 2026-11-15)

### 1.1 Who decides — one picture

```
                          ┌──────────────────────────── EVERY DAWN ─────────────────────────────┐
                          │ Run.DawnOf: the condemned → stake/gallows · each risen coven's TOLL  │
                          │ (deaths by chance 0.5–0.95, 1–5 souls) · Taunts "toll" (50 %, any    │
                          │ risen demon) · Sky "morning" line · DemonsA stalkers sink · Wrath.cs │
                          │ "written" deaths · demons-b tableaux · Beasts dooms strike           │
                          └──────────────────────────────────────────────────────────────────────┘
 ┌────────────── EVERY GAME HOUR / FEW HOURS ──────────────┐   ┌──────────── EVERY NIGHT (once) ───────────────┐
 │ Witches.Director: case stage 1→2→3 by its own clock,    │   │ Witches.Deeds: her deed (plan per night)        │
 │   malefice events every 3–11 h (possession at stage 3) │   │ Coven: a woman marked → Sabbath fire next night │
 │ Coven.Mark (8–17 h, every G0–G1 h under the cap)       │   │ Sky.Director: ≤ 1 sky horror a night           │
 │ Run.WrathTick (enraged: 0.35–4.8 h gaps)               │   │ demons-b: Beelzebub feast (23–2) · Moloch drums │
 │ Run.HauntTick (church, protection < 60: 1.5–6 h/dreadK)│   │   (22–3) · Belial frame / doubles (case ticks) │
 │ Beelzebub spoils food · Moloch chambers               │   │ Lures (in the church at night, 150–300 s)      │
 └────────────────────────────────────────────────────────┘   │ Peeker (every 240–480 s if a demon haunts)     │
                                                               │ HouseHaunts (his houses, 50–120 s, ≤ 6)        │
                                                               │ FarScream (160–340 s, nearest demon ≤ 700 m)   │
                                                               └─────────────────────────────────────────────────┘
 ┌──────────────────────────────────────── EVERY FRAME (system order) ─────────────────────────────────────────┐
 │ 420 witches.director · 520 demons-b.presence (1 Hz: rise/sink a night stalker per case, PIN the presence)     │
 │ 530/535–537 demons-b phenomena, Beelzebub, Moloch, Belial ticks · 600 demons-a.timers                           │
 │ 620 session (Run: rise, dread floor, 1 Hz WrathTick + HauntTick, deaths seen) · 620 demons-a.possessed         │
 │ 621 session.presence  ← THE INVISIBLE DEMON: wander / stalk / haunt / retreat / errand; Haunt() picks one of  │
 │     steps · stare · beasts · knock · draught · dog · mule · drag · dead · flyover · taunt · entity · manifest ·│
 │     phen (a dread phenomenon "from the visit")                                                                │
 │ 621 session.coven · 622 initiation · 623 session.deeds (the demon's own deeds: hex, carcass, prints …)       │
 │ 624 beasts · 629 wrath (the singing answer) / caught / banish · 630 demons-a.stalkers (1 Hz: rise/sink, PIN)  │
 │ 631 session.taunts (ambient every 20 s, the sky look, events) · 638 demons-a glimpses · 640 scenes · lunges   │
 │ 640 coop.threats · 645 lures · 646 well girl · 647 far scream · 647 house haunts · 645 providence (false angel)│
 │ 667 peeker · 860 dread.main  ← THE DREAD DIRECTOR: menace, budget, sawtooth phases, picks + runs phenomena    │
 │     from the nearest demon (Session.Source) · 940 church (Sanctity hauntings, Unholy one-shots) · 941 sky      │
 └───────────────────────────────────────────────────────────────────────────────────────────────────────────────┘
        every scare ends in the same few executors: Scenes (entity scenes), Dread phenomena + apparitions,
        Demons.Manifest (DemonsA/B wrath scenes, glimpses), Svc.Audio.Speak (the one-unholy-voice gate, 4 s),
        Audio.Play (sounds, stingers), Svc.Demons.Attack → Dread.PossessionAttempt
```

**Seven independent pacers** decide *when* something unholy happens to the priest, and none asks the others:
1. the session **Presence** haunt cadence (per demon: `Cool` = (40 − 28·a)·U(1, 1.4) s between hauntings of a visit, a visit of
   1–4 hauntings, then 150 − 115·a s of rest);
2. the **Dread Director** (menace/budget/sawtooth, its own gap 4–45 s, its own relief phase);
3. the **night stalkers** (demons-a `Stalker`, demons-b `Presence`), each with its own menace, relief, manifest and attack;
4. **Taunts** (ambient roll every 20 s, gap 45–150 s; event taunts with no gap);
5. the **night timers**: Lures, Peeker, HouseHaunts, FarScream, Sky.Director, Witches lair danger;
6. the **church**: `Run.HauntTick`, `Church.Sanctity.HauntOnce`, `Church.Unholy` one-shots;
7. the **slow clocks**: Witches.Director (case stages, malefice), Coven marks, demons-b feast/drums/frame, Run.WrathTick.

### 1.2 Every demon-side decision — inputs, triggers, cooldowns, state

| system (file) | decides | trigger / cadence | randomness | reads | writes / shows |
|---|---|---|---|---|---|
| **Run** (`Session/Run.cs`) | rise of covens; dawn toll (who dies, where); dread floor; end | coven rise at `RiseDay/Hour`; `DawnOf` on EV.Dawn | toll chance 0.5–0.95, count 1–5, victim random in the witch's village (80 %) | witch slots, banished count, difficulty | deaths, dread floor (≤ 80), `Over` |
| **Run.WrathTick** | an enraged demon shows itself | 1 Hz check; gap (1.6 − hrs/72)·nightK·U(0.6, 1.4) game h | spot 33–45° off view, 22–55 m | `Enraged`, presence within 2.5·reach | `Demons.Manifest` (wrath scene), taunt `manifest` (1st = proclamation), witnesses, dread |
| **Run.HauntTick** | church hauntings | every U(1.5, 6)/(0.5 + dread/100) game h | candles / bell / doors / draught | inside church, `!ChurchHolds()`, a presence within 1.5·reach | candles out, bell 1–3, doors, `CloseIn` draught |
| **Presence** (`Session/Presence.cs`) | where each demon is; when it hunts; what haunting | per frame; wander→stalk roll every 6–12 s: p = (0.05 + 0.55·a)·(near 1 / far 0.35) | POIs by NATURE; haunt pick weighted by NATURE.W × situation | **Player.Pos and Player.Fwd from anywhere**, boldness `a`, dread, witch state | position, `EvilSource`, scenes, phenomena, taunts, manifest, drag |
| **Presence boldness** `Aggression(d)` | how bold (0..1) | per frame | — | witch state (0.1 / 0.35+0.05·days / 0.8 enraged / 0.2 burned), dread/200, banished·0.06, unshriven dead, shamed by heaven, night/day, storm | `p.A` |
| **Dread Director** (`Dread/Director.cs`) | menace, budget, phase, which phenomenon | per frame, gap 4–45 s, ≤ 2 running | seeded rng | dread tier, **SessionStage** (its own: risen days/2, enraged 4), evil field, place, demon of `Session.Source(1.3)` | phenomena (tiers 1–5), apparitions, dread spikes, relief |
| **DemonsA Stalkers** (`DemonsA/Sys/Stalker.cs`) | a stalker body for Legion/Malphas/Lilith/Furfur: watch→stalk→manifest→**attack**→retreat | 1 Hz rise/sink: case near (village +260 m, lair 220 m) or enraged at night, **presence within 70 m** | its own targets, calls every 25–60 s | case stage, enraged, dread, light, director relief | body, **pins the presence to itself** (`PlaceDemon` every second), possession attempt (`Harsh`: night, dark, dread ≥ 55, alone, enraged or stage ≥ 3) |
| **DemonsB Presence** (`DemonsB/Presence.cs`) | night stalker for Beelzebub/Moloch/Belial: dormant→watching→stalking→manifest→**attack**→retreat | 1 Hz rise/sink: case ≤ 280 m, hunting hours, presence within 70 m | bearing, timers | **EffStage** (its own: risen 2, enraged 3), menace, senses (sight, noise) | body, **pins the presence**, possession attempt once a night (dread ≥ 50 / 35 at noon) |
| **Taunts** (`Session/Taunts.cs`) | which line, which demon, from where | ambient roll every 20 s (p 0.03–0.37) with a 45–150 s gap; events: bell, Compline, burned, stake, lair, cast, banish, **dawn toll (50 %)**, angels | line pick | `Presence.Source(2.2)`; story beats: **a random risen demon** | voice + subtitle, dread, Faith (angels) |
| **Wrath** (`Session/Wrath.cs`) | its answer to his singing | on chant | pool by level / crowd | — | weather, birds, windows, frost, holdout, the written (deaths at dawn) |
| **Lures** (`Session/Lures.cs`) | church-night lures; hunt on stepping out; well girl; far scream | 1 Hz: inside church at night (vigil day > 1): **boldest** demon sent to the gate (errand 'church', re-sent every second); a lure every 150–300·(1.2 − 0.6a) s | kind ≠ last | presences' boldness | lure scenes, `Presence.Hunt`, `EntityNow` 8–30 s later, `sting_low` |
| **Peeker** (`Session/Peeker.cs`) | send the peeker | every 5 s at night out of doors: a presence within 1.6·reach haunting or hunting → p 0.25/0.45 | form man 60 / horse / dog | presence state | the peeker, its talk in the demon's voice |
| **HouseHaunts** (`Session/HouseHaunts.cs`) | knocks, bangs, chains at his houses | 21–5 h inside his house/haven: first 30–75 s, then 50–120 s, ≤ 6 a night | kind ≠ last | **any demon within 600 m, else a random one** | sounds, door, dread |
| **Deeds** (`Session/Deeds.cs`) | the demon's deeds unseen (hex, carcass, prints…) | per demon, cool 15–480 s·(1.45 − a) | TASTE × COMMON, gaps per kind | presence state (drops it when it hunts) | errand 'deed', hexes/marks (saved) |
| **Beasts** (`Session/Beasts.cs`) | rats leave (doom), goat upright / speaks, scapegoat | dusk windows, nights in a village | — | village, priest place | dooms (a death unless blessed), goat lines |
| **Coven / Initiation** | mark a despairing woman; the Sabbath fire | 8–17 h every G0–G1 h under the cap; the night after next | score (grief, fear, trust, faith) | coven, villagers | marked, initiation, Sabbath lines |
| **Lunges / drag** (`Session/Lunges.cs`, `Scenes.Core.cs`) | an entity lunges / pounces; the drag | per entity scene: p 0.1 + 0.45·a (night, outside); drag a haunt key (a > 0.55) | — | haunt bias (the visiting demon) | blackout to St Hubert's; `Strike` → **possession attempt** |
| **Sky.Director** (`Sky/SkyHorrors.cs`) | a sky horror | every 15 s: dark, clear, outdoors, a demon near or hunting, voice free, ≤ 1 a night: p 1 % + 7 %·a² + 2 %·chapter | tier by what was seen | **Chapter()** (its own: risen − 1 + fallen) | the sky event, its line |
| **Witches.Director** (`Witches/Director.cs`) | case stages, malefice events, possession of villagers | game-hour progress × moon/weather/place modifiers | — | case data | evidence, hexes, possessions (`Demons.Possess`), panic |
| **Witches.Deeds** (`Witches/Deeds.cs`) | her night deed (planned per night) | at the plan's hour; **calls her demon to her house (errand 'deed', every 0.25 s)** | per-case rng | demon at her home | the deed, witnesses, traces |
| **Witches.Sandbox.LairDanger** | the demon at her lair | at night within 45 m of the lair: every 18–48 s, closer each time; attack after 3 | — | **nothing about the presence** | `Demons.Manifest` (wrath scene), `Demons.Attack` once a day |
| **demons-b Beelzebub / Moloch / Belial** | feast (stage 3, 23–2 h), drums lure a child (stage 3, 22–3 h), frame an innocent, doubles, spoil food | case stage + hours + player distance | — | case stage, **not the presence** | a child killed, a mob, rot |
| **DemonsA Possession** | possessed people's episodes, Gerasene run | near the priest; episodes every 4–14 min | — | case stage | episodes, backwards Pater |
| **Church.Sanctity** (`Church/Sanctity.cs`) | church-ground hauntings | inside the precinct: holiness < 35 at night or < 15: every 70–150 s (+ holiness) | girl / candles / steps / knock / bell / voice | a demon within 45 m | well girl, candles, bell, taunt `church` |
| **Church.Unholy** (`Church/Unholy.cs`) | the failing church's own sounds; the lamp / blue-candle lines | by holiness level K: 12–85 s | tiered pool | holiness | sounds, taunts `lampOut` / `blueCandles` |
| **Providence** | the false angel instead of heaven | at a moment of need, 16 %·dire, ≥ 36 h apart | — | any active demon | the false angel scene, a possession attempt |
| **CoopThreats** (`Net/CoopThreats.cs`) | whose game steps a demon; the victim | at the wander→stalk roll (host) | weighted by distance, company, dread, holy ground | priests' positions | owner hand-over |

### 1.3 Order in time

- **Each frame:** the stalker managers pin the presence (1 Hz), then the presence moves and maybe haunts (621), the taunts roll
  (20 s), scenes and lures and the peeker step, then the dread director may start a phenomenon (860), then the church (940).
  No step reads what another decided this frame, except through shared state (scene list, `DemonWait()`, presence fields).
- **Each hour:** case stages creep (witches), WrathTick/HauntTick come due, Coven marks (day), Beelzebub spoils food.
- **Each night:** lures, house haunts, the peeker, the far scream, the sky, witch deeds, the toll errand (3:00–5:30), feasts,
  drums, the Sabbath.
- **Each dawn:** stake, tolls, taunts, sky morning line; stalkers sink.

### 1.4 The stingers (as found)

| moment | where | sound |
|---|---|---|
| a lunge reaches him (pounce) | `Lunges.cs:132` | `scare_sting` (recorded) |
| the drag begins | `Lunges.cs:208` | `scare_sting` |
| a lunge strikes (no pounce) | `Scenes.Core.cs:289` | `scare_sting` |
| the risen dead rises | `Scenes.Dead.cs:38` | `scare_sting` |
| the figure at the foot of the bed | `Church/Play.cs:525` | `scare_sting` |
| the well girl ×2 | `Lures.cs:432, 473` | `scare_sting` |
| the witch's reveal / the pin | `Witches/Boss.cs:448, 637` | `scare_sting` |
| the mirror | `Witches/Unmask.cs:75` | `scare_sting` |
| the village turns on him | `Villagers/Turn.cs:120` | `scare_sting` |
| the nightmare's hit | `Dread/Dreams/Stage.cs:371`, `Visions.cs:302` | `scare_sting` |
| the proclamation (its first manifestation) | `Taunts.cs:137` | `sting_low` — **a synthesizer recipe** (`Sound/Recipes/Dread.cs:241`, no recording in `assets/vo/sfx/manifest.json`) |
| lured out of the church → it hunts him | `Lures.cs:313` | `sting_low` (synth) |
| a sky horror's climax | `Sky/SkyHorrors.cs:291` | `sting_low` (synth) |
| a coven falls (its scream far off) / the seal | `Coven.cs:49, 332` | `sting_low` (synth) |
| the Sabbath's initiation | `Initiation.cs:280` | `sting_low` (synth) |

No shared cooldown: any two can stack (a strike stinger and a possession attempt's onset, a well-girl stinger and a lure).
None plays when the eye simply falls on a demon.

---

## 2. The findings (code + a played run)

The run: `--playtest demonwatch` on the original code (`.basebuild`, Legion + Belial, 25.5 min played as a player). Image:
`~/dev/bdv-mal/shots-demons/findings_table.jpg`; timeline: `shots-demons/tests_base/demonwatch_base.csv`.

| # | problem | where | evidence | how bad | fix |
|---|---|---|---|---|---|
| 1 | Two brains per demon: a stalker body (demons-a / demons-b) pins the session presence to itself every second (PlaceDemon, pin 1.2 s) — the presence cannot retreat or wander while a body is out; the body has its own menace, showing, calls and attack | DemonsA/Sys/Stalker.cs:412 · DemonsB/Presence.cs:230 · Session/Presence.cs:377, 485 | code: Tick → PlaceDemon each 1 s, pin 1.2 s > 1 s · run (base, 25.5 min): 45 'presence jumped 35–40 m in a frame' (pinned to the body, then moving on, every second); the enraged Legion's body rose → manifest → sank every 4 s at 68–70 m (32 body flips) | high: a 'retreat' that does not happen; the same demon decides twice | the body rises only when the mind comes (DemonAI.Near) and leaves with it; show/attack are the arbiter's shared acts |
| 2 | No shared pacing: seven pacers (presence haunts, dread director, two stalker brains, taunts, night timers, church, slow clocks); the director's relief stops only its own phenomena | see map 1.1 | code · run: 48 onsets of two systems within 8 s (35 of the same demon); ≥ 3 threats at once for 83 s (5 at most); quiet stretches of 219 s, 161 s, 146 s | high: scares stack, then long dead stretches | one arbiter: channels, 7 s onset gap, night caps, the director's phase as the one rhythm (big acts feed it) |
| 3 | The same scare from two places: church candles / bell / doors from Run.HauntTick AND Church.Sanctity.HauntOnce; an enraged demon's showing from Run.WrathTick, Presence 'manifest', the lair danger and the stalker manifest | Session/Run.cs:341, 370 · Church/Sanctity.cs:225 · Session/Presence.cs:250 · Witches/Sandbox.cs:92 | code (two independent clocks, overlapping holiness bands 0–35) | medium | one church haunting (Sanctity's, with Run's pool); one 'show' act shared by all four |
| 4 | A demon acting where it is not: house haunts take any demon within 600 m or one at random; the lair's demon shows itself wherever its presence is; Beelzebub's feast and Moloch's drums play wherever the demon is; story taunts (stake, toll, bell) from a random risen demon | Session/HouseHaunts.cs:111 · Witches/Sandbox.cs:92 · DemonsB/Beelzebub.cs:320, Moloch.cs:284 · Session/Taunts.cs:199 | code · run: 'someone screams where it is (9 m off)', '(12 m off)' — the far scream from a demon standing beside him | medium: breaks 'one demon, one place' (user 2026-10-29) | it is called there first (errand) and acts once it has come; the nearest demon speaks |
| 5 | Errand tug-of-war: the church lure re-sends the boldest demon every second, her deed calls it every 0.25 s, the demon's own deed releases any 'deed' errand, the toll errand — last writer wins | Session/Lures.cs:337 · Witches/Deeds.cs:618 · Session/Deeds.cs:276 · Session/Presence.cs:307 | code (not met in this run: 0 flips — it needs her deed night with him in the church) | medium: the demon is sent back and forth between two masters | errand priorities (rite > lair > deed = gate > house > toll > stroll); a lesser one is refused; one gate demon a night |
| 6 | The demon always knows where he is: the presence stalks Player.Pos and his facing from anywhere in the valley | Session/Presence.cs:153, 333 | code | medium: no stealth, no search, darkness and light mean nothing to it | a blackboard of beliefs fed by its senses (sight by his light, hearing, its own sense, its witch, the bell); it searches where it last knew him and loses him |
| 7 | Five escalation measures disagree (presence boldness, the director's SessionStage, demons-b EffStage, demons-a case stage, the sky's chapter) | Session/Presence.cs:89 · Dread/Director.cs:38 · DemonsB/Presence.cs EffStage · Sky/SkyHorrors.cs:532 | code | medium: one system thinks it is early, another late | one measure, DemonAI.Stage / Progress, read by all |
| 8 | Possession attempts from five sources with no shared cap (demons-a stalker, demons-b presence, the lair, a lunge's strike, the false angel) | Stalker.cs:299 · DemonsB/Presence.cs:151 · Sandbox.cs:112 · Scenes.Core.cs:292 · Providence/FalseAngel.cs:201 | code · run: during a possession attempt the same demon kept haunting (beasts, a hiss, a scream, knocking — 5 acts in 16 s) | high: several 'it has him' moments in one night | the arbiter's 'attack': one a night, whoever makes it |
| 9 | Stingers: the demons' own moments use the synthesized sting_low (proclamation, lured out, the sky's lurch, a coven's fall, the Sabbath's rising, 'worse'); the recorded stings have no shared pacing; none on the first look at an entity | Taunts.cs:137 · Lures.cs:313 · SkyHorrors.cs:291 · Coven.cs:49 · Initiation.cs:280 · Resist.cs:110 | code: sting_low is a recipe (Sound/Recipes/Dread.cs:241), not in the vo/sfx manifest · run: 3 stings, all the synthesized sting_low, two at the same instant (after the failed possession) | medium: synth sound (recordings-only rule); stacking | paced recorded stings for the demons' acts, the moments and every first sighting |
| 10 | Characters flattened: lures, house knocks, church hauntings, the peeker's form, the sky, the singing answer pick at random whatever the demon | Lures.cs:340 · HouseHaunts.cs:51 · Sanctity.cs:240 · Peeker.cs:274 · SkyHorrors.cs:551 · Wrath.cs:117 | code | medium: Moloch and Lilith haunt the same way | Persona: each demon's own taste in every shared instrument |
| 11 | No planning, no memory of the priest: every system is a random timer; nothing he does changes what a demon means | — | code · run: the demons' acts by day: 0 in the village (two segments), 59 in the last wood segment | the core of the user's ask | intents by utility over days (hunt, harvest, recruit, shield, defile, avenge, recoil, watch) with a target and a sign ahead; it learns his habits and what drives it off |
| 12 | A stalker body leaving the stage pops out in his sight (GoBack returns it to the pool) | DemonsA/Sys/Stalker.cs:71 | code | medium: the user's no-vanish rule | Depart.Go when seen (crows / ashes / tatters) |
| 13 | The dawn's 'toll' taunt is said (50 %) even when no soul was taken | Session/Taunts.cs:321 | code | low | only from a demon that took a soul this dawn |
| 14 | Co-op: a demon hunting one priest still haunts the bystander fully in his game (director phenomena, taunts, peeker from the mirrored presence) | Dread/Director.cs (Session.Source), Taunts.AmbientCheck, Peeker.Update | code | medium: 'each demon hunts one priest' | the arbiter's bystander rule: only tier-1 things from a demon that is not stepped in this game |
| 15 | An execution can tell which demon: 9 s after a witch burns her own demon taunts in its own voice (Lilith always whispers), and its name shows once named | Session/Taunts.cs:300 (VillagersEvents.Burned → Soon(witchBurned, w.Demon)) · Sound/SoundModule.cs style pick | code | medium: against the user's 2026-11-12 rule | at the stake and after a burning: one of the three voices at random, no name |
| 16 | Co-op differs from solo for no reason: a joiner keeping St Hubert's at night gets no lures — only the host's own priest sends a demon to the gate, and errands are refused in a joiner's game | Session/Lures.cs:333–339 · Session/Presence.cs Errand (joiner: return false) | code | medium (co-op) | the host sends the gate demon for any priest inside; the lure plays in that priest's game |
| 17 | The proclamation breaks 'one unholy voice at a time': its lines are scheduled by an estimate of their length and chained past the gate, so a long clip overlaps the next | Session/Taunts.cs:137–144 | run (base): '2 unholy voices at once' twice during the enraged Legion's proclamation (1354 s, 1365 s) | medium: a hard rule broken | each line waits for the last one's voice to end |
| 18 | A demon that has turned to come for him (stalk) is sent off on a deed by Session.Deeds (only 'haunt' and a hunt count as busy): the chase dissolves into a hex laid elsewhere | Session/Deeds.cs:306 | run (demonmind, first build): Belial set stalking 420 m off went 50 m the other way in 6 s on a deed errand | medium: intent that does not hold | a stalking demon takes no deed |

---

## 3. The design: one mind, one arbiter, seven characters

### 3.1 Structure

```
                     ┌──────────────── Persona (Session/Mind/Persona.cs) ───────────────┐
                     │ who it is: what it wants (intent weights), patience, talk, senses,│
                     │ its leaving, and its taste in every shared instrument             │
                     └──────────────────────────────┬───────────────────────────────────┘
 senses (2 Hz) ──► Blackboard per demon ──► Intent (utility, at dusk / dawn / on events) ──► target
 sight by his light,   "where is he, how sure",   hunt · harvest · recruit · shield ·         (a village,
 hearing, its own      his habits, its grudge,     defile · watch · avenge · recoil · lurk      his church)
 sense, its witch,     what drives it off               │                                         │
 the bell he rings                                      ▼                                         ▼
                                         the instruments READ the mind:  wander goal, the hunt's will, haunting tastes,
                                         the toll's village, her deed tonight, the gate's demon, his house's demon,
                                         the sky's will, lures / house / church / sky / peeker / singing by its taste,
                                         crows over the village it means to take (a sign ahead)
                                                        │
                    every act ASKS ─────────► ARBITER (Session/Mind/Acts.cs, engine BdvEngine.AI.Arbiter) ◄── the dread
                    (DemonAI.Begin)            channels · onset gap 7 s · night caps · tier ceiling ◄────── director's phase
                                               · bystander rule (co-op) · the mind's veto (where it is,   (one sawtooth;
                                                 driven off)                                               big acts feed it)
                                                        │ granted
                                                        ▼
                              executors as before: scenes, phenomena, manifest, attack, lures, peeker, house,
                              church, sky … + STINGERS (paced) + VOICE FX (while an unholy line is heard)
```

- **`DemonAI`** (`Contracts/DemonAI.cs`) is the one door every module uses: `Begin / May / Mark / End` (the arbiter),
  `Choose(role)`, `Stage(d)`, `Progress()`, `Sting(why)`, `Note(d, evt)`, `Taste(d, table, options)`, `Near(d)`. Without a
  session every call answers as before, so a module alone, a view or a module test is unchanged.
- **One escalation measure**: `DemonAI.Stage(d)` (0 dormant, 1 risen, +1 per two days and for a grown coven up to 3, 4 enraged);
  the dread director's session stage, demons-b's EffStage and the sky's chapter read it.
- **One rhythm**: the tier ceiling of every act follows the dread director's phase (relief ≤ 2, quiet ≤ 3, build ≤ 4, peak 5);
  every big act granted (tier ≥ 3) feeds the director's menace and cycle, so a lunge or a lure ends a peak as its own
  phenomena do.
- **One brain per demon**: a stalker body (demons-a, demons-b) rises only when the mind comes for him (`DemonAI.Near`) and goes
  when it withdraws; its showing and its attack are the arbiter's acts `show` and `attack`, shared with the wrath, the
  presence's own showing and the lair.

### 3.2 The acts (one table, `Acts.cs`)

| act | channels | tier | rules |
|---|---|---|---|
| haunt.small | ambient | 1 | steps, stares, beasts, knocks, the breath |
| haunt.figure | scene | 3 | cooldown 12 s — the dog, the mule, the road dead, the flyers, an entity |
| phen.1 … phen.5 | ambient / scene / big | 1–5 | the director's and the presence's phenomena; tier 5 once a night |
| show | scene | 3 | a demon shows itself (wrath, presence, stalker, demons-b, lair): 90 s per demon; only from near him |
| attack | big + scene | 5 | a possession attempt on him: **one a night**, whoever makes it |
| lunge / drag | big | 5 | two lunges, one drag a night |
| taunt / call | voice / ambient | 1 | (the sound module keeps one unholy voice at a time) |
| lure | lure + scene | 3 | the church gate |
| peeker | scene | 3 | |
| house | house | 2 | six a night, by the demon at his door |
| church | church | 2 | the one church haunting |
| sky | sky + scene | 4 | one a night |
| scream, deed, witchdeed | — | 1–3 | |

7 s at least between the onsets of any two acts of tier ≥ 2. In co-op a demon that hunts another priest may do only tier-1
things in this game. A demon driven off keeps to its voice and small things. Refusals of big acts are logged (`denied`).

### 3.3 The minds

- **Senses** (2 Hz, only in the game that steps the demon): sight 150 m by day, by night its own dark / lit range (his light
  betrays him), ×0.65 crouched, ×0.4 indoors; his running (60 m) and steps (16 m); its witch in her village; its own sense —
  Malphas's crows near him, Lilith's sleepers and the man awake alone, Furfur's storm, Moloch's flame, Belial's gossip,
  Legion's herds, Beelzebub's flies on the dead; the bell he rings (1.4 km), his singing (600 m); the old wood (a dormant
  demon). Holy ground: it cannot see in, but knows he has gone to ground there.
- **Belief**: where he was last perceived, fading with a 75 s half-life, its doubt growing with time. The presence stalks the
  belief, searches round it when he is not there, and after two minutes of nothing gives up ("it has lost him"). The wander's
  turn to the hunt needs a belief (sure > 0.12) and the intent's will.
- **Intent** (utility, temperature 0.3, commitment 0.15): lurk (dormant), watch (the first days), hunt (his weakness, its grudge,
  his nights out), harvest (its coven's strength, unthreatened), recruit (room in the coven, no woman marked), shield (a
  warrant on one of its coven, its lair found, its witch seen, him in her village), defile (his church standing, he hides in
  it), avenge (enraged), recoil (driven off by a holy act: 1.5–4 game hours; shamed by heaven: 6). Its effects: where it
  wanders, its will to hunt, its hauntings' tastes, where the toll falls, whether its witch goes out tonight, who comes to
  the church gate and to his house, its will for the sky; and a sign ahead: crows gather over the village it means to take
  (or St Hubert's).

### 3.4 The stingers (`Stingers.cs`)

| moment | before | after |
|---|---|---|
| the 12 approved jump-scares (lunges, strike, risen, bed's foot, well girl ×2, witch reveal + pin, mirror, the village turns, the nightmare) | recorded, no shared pacing | recorded, through `Audio.ScareGate`: not within 5 s of another sting |
| its first showing (the proclamation) | synthesized `sting_low` | recorded, paced (10 s) |
| lured out of the church: it hunts him | synthesized `sting_low` | recorded, paced |
| the sky's lurch | synthesized `sting_low` | recorded, paced |
| a coven falls (its scream) | synthesized `sting_low` | recorded, paced |
| the Sabbath: they rise | synthesized `sting_low` (even out of sight) | recorded, paced, only within 160 m |
| it laughs at his holy act ("worse") | synthesized `sting_low` | recorded, paced |
| a possession takes hold before his eyes | — | recorded, paced (new) |
| its last witch gone: it rages | — | recorded, paced (new) |
| **his view locks onto an entity** | — | recorded, once per sighting, 10 s from any sting and 20 s from the last sighting's (new; first 20 / 40 s — loosened after a played night gave one sting) |

Sightings covered: dread figures (their own gaze test: vanish-on-look ones on the very look), demons-a glimpses and wrath
scenes (drawn as dread figures), the entity scenes, the lures at the gate, the well girl, the peeker (man, horse, dog), the
stalkers' bodies, demons-b shapes (manifest), the unmasked witch, a sky horror looked up into. Under a demon's line a sting
plays at 0.6. Co-op: each game its own.

Volume (the coordinator, 2026-11-15: "loud enough to notice"): the demons' acts and the sightings play at full scare volume,
`Stingers.FULL` = 1.2 (the strike's level; the approved moments keep their own 1.0–1.3); ×0.6 only under a demon's line.
The pace is named in `Stingers`: `GAP_MOMENT` 5 s, `GAP_ACT` 10 s, `GAP_SIGHT_ANY` (a sighting after any sting) and `GAP_SIGHT`
(after the last sighting's).

**The watchable demo** — `--quick church --playtest stingers --demons legion,belial` (run it with sound, visible): he walks
the night as a player — the churchyard, then open ground — and each kind comes to be seen: the lure at the lych gate, a dread
figure, one that goes when looked at, an entity scene, the peeker, a demon's showing, Legion's stalker body, Belial's shape, a
sky horror. He notices it on his screen (or hears it and turns its way), turns his head to it, the look locks: one sting, a
shot `stingdemo_NN_<kind>.jpg`, none more while he looks on. Nothing resets the pace: between kinds he walks on until it
allows the next. Not in the demo (covered in code only): the well girl and the unmasked witch (each needs its own setting).

A demo run found one sighting that could never sting: the peeker peeking round a trunk stands with its body behind the bark,
and its sighting point was over its feet — behind the trunk; `Peeker.Sighted()` now gives its face at the bark's edge.

And a second: a demons-b showing (Belial, Beelzebub, Moloch: `DbWrath`) had its own look test and raised no sighting, so no
look at one ever stung; it now raises one the first moment his eye rests on it.

**How many a night**: `--playtest demonwatch --watchlook` plays the night with a player who turns to look at what comes into
his view (walking in legs of 1.5 s; between them and at every stop he looks at what he has noticed) and counts the stings he
hears per night; every sting asked is in the CSV, and `demons/.runlogs/sting_replay.py` replays them under other paces.

### 3.5 The voice's hallucination (`VoiceFx.cs`)

`SoundModule.UnholyHeard` fires when an unholy line really begins (every gate passed, heard where it is said) with the level at
his ear; whispers and Legion's chorus fire `UnholySfx`. One layer `demon.voice` follows the voice's own envelope
(`IVoiceHandle.Level`, the lips' one) and its nearness: warp 0.65·k (breathing), aberration 0.009·k, desat 0.34·k, tunnel
0.24·k, vignette 0.24·k, grain 0.07·k, each scaled by the headroom the dread curves leave; attack 6/s, release 1.6/s.

### 3.6 What the played runs changed in the design

The first build (v1) was played with `demonwatch` like the original. It showed three things the code review had missed:
- the stalker body still rose and sank at dusk: the mind came for him, the director's relief sent the body back, it sank, rose
  again. A body now comes on stage only when the rhythm allows a figure (`Acts.FiguresAllowed`), and a body slipping away
  backstage no longer drags the demon's presence with it (the pin holds only while it is on stage);
- in St Hubert's the director holds (holy ground) and its phase freezes — often in relief — so the lures waited 400 s. On holy
  ground the ceiling is 4: the church's own acts go by their own pace there;
- a story taunt slipped in a breath before a proclamation's first line (the first line waited 400 ms). The proclamation now takes
  the voice at once, waits for each line's end, and gives up if its first line is refused.
A last review of the two body managers (22:40) found two edges of the same gate: demons-b removed a body it no longer wanted on
the spot (its `Clear` disposes the models with no departure), and the director's relief after a peak could end a body's attack
halfway. A demons-b body now leaves through its own retreat first (flies, ash, walking off) and is removed 2.5 s later; a body in
its attack stays for it (demons-a and demons-b). Checked in `demonmind` (4b).
The night played with a player who looks (look1, 2026-11-16) showed one more: while Legion's stalker body stood 20–40 m off,
its unseen "steps" haunting placed the demon beside him at every footstep, and the body pinned it back each second — 30 jumps
of 20–25 m in the enraged night (the v2 run had met the body on stage only once). The arbiter's veto now holds a demon's
unseen haunts (`haunt.small`, `haunt.figure`) while its body is on stage for him (`Acts.BodyOnStage`): the body is its
haunting then; its voice and the body's own acts go on.
And one rule of the game the knowledge model had to honour: the darkness module says "The dark presses close about thee. Thou
art seen." — a man without light in the dark is known to every demon (`the dark has him`), whatever its senses.

### 3.7 Proof (2026-11-15)

- `demonwatch` before / after (image `shots-demons/before_after_demonwatch.jpg`): big scares 21.6 → 5.6 per 10 min, two big ones
  within 8 s 35 → 2 (one a double count), ≥ 3 threats at once 83 s → 8 s, presence jumps 45 → 6, body flips 32 → 1, two unholy
  voices 2 → 0, synthesized stings 3 → 0, acts by day in the villages 0 → 9; FAIL 6/7 → PASS 7/7.
- `demonmind,stingers,voicefx` on the final build: PASS 35/35 (final1), PASS 35/35 (final3); the other runs' misses were the
  tests (an angel by him, an entity with nowhere to stand) and are handled.
- `coophunt` host / joiner: base 13/13 · 10/10, mine 13/13 · 10/10.
- Demon-side CPU per frame (SYSPROF, interleaved A/B): 0.024–0.027 → 0.030–0.035 ms (median); 0 B per frame in the new paths.
- Engine gate `tools/check_ai.cs`: AI PASS 38/38.

### 3.8 The first night (REQUESTS #234, 2026-11-16)

The user: "the first night, especially because we only have like one witch for each demon, should be a very peaceful night. If
you catch the witch in the first night, that's tough. It should be possible, but very hard. And the demon being aggressive in
the first night removes a lot of tension." Through the one door (`Minds.Lull()`, `DemonAI.FirstNight()`), from his arrival
until the dawn of the vigil's second day, on every path and in co-op:

| what | the first night | from day 2 |
|---|---|---|
| the stage (`DemonAI.Stage`) | held at 1 | climbs again, at the path's pace: a stage every 3 days (Pilgrim), 2 (Exorcist), 1.5 (Penitent) |
| the arbiter's ceiling | tier 2 at most: no lunge, strike, drag, possession attempt, showing / wrath, figure, entity, lure, peeker, sky horror, big phenomenon | the director's rhythm (quiet 3, build 4–5, peak 5, relief 2) |
| vetoed outright | his house's knocks, the church's hauntings, the demon's own deeds (no dooms, no carcass), a second far scream | — |
| bodies on stage | none (`Near` needs a figure) | as before |
| its unseen haunts | only the faint ones (beasts, the animals' stare, a phenomenon of tier ≤ 2; no steps at his back, no knock, no breath); one sign a visit; it keeps its distance (wary) and seldom comes (hunt will ×0.35) | its whole repertoire |
| a glimpse | one: a thing flying over (`glimpse`, tier 2, one a night) | the flyover is a figure again |
| taunts | one at most (any kind) | as before |
| stings | one at most (the approved moments keep theirs; none of them can happen) | as before |
| the false angel | does not come | as before |
| the figure at the bed's foot | does not stand there | as before |
| its dreams (the sleep mare, the nightmare) | none sent (`Church.Play.DemonDreams`); Providence's holy dream still comes | as before |
| the witch | out less often (×0.45), never to kill nor to her lair, her act half as long — catching her possible, very hard | as before |

Tests: the playtest harness holds the first night off (`Minds.ForceLull = false`) for the suites — they call up what they check on
day 1 — but for `demonwatch` and `--lull on`; `demonmind` step 0 checks the first night through the one door.
`demonwatch --watchn2` plays the second day and night as they come (no dev burning) and prints each night: scare onsets by kind,
attacks (possession attempts, demons-a attacks, jump-scare moments), stings, bodies, figures, the arbiter's grants, the witch's
outings and deeds.

Proof (2026-11-16, `demonwatch --watchn2 --watchlook hear`, Legion + Belial, with sound): night 1 before → after — scare onsets
111 → 76 (beasts' voices and faint phenomena only), taunts 8 → 1, figures 3 → 0, tier-3/4 phenomena 6 → 0, peeker 1 → 0, stings
2 → 0, the witch's deeds 2 → 0, attacks 0 → 0, the glimpse 1; night 2 after: the peeker, a tier-3 phenomenon, taunts and a sting
again. `demonmind` step 0: 10/10.
