# BdvEngine.AI — blackboard, utility, arbiter, gaze lock

`src/BdvEngine/AI/` ([malleus-demons], 2026-11-15, REQUESTS #221). The engine's general game-AI core, written for MALLEUS's
demons and knowing nothing of them. Gate: `dotnet run -c Release tools/check_ai.cs` (CPU only, ~1 s; 38 checks, every hot path
measured at 0 B allocated).

| type | what | allocation |
|---|---|---|
| `Blackboard`, `BbKey<T>`, `Fact<T>` | typed facts that age: value, time, confidence, source; `Sure(key, now, halfLife)` halves the confidence every half-life; `Offer` keeps the surer fact (a rumour never overwrites a fresh sighting); `Add` for counts; `Version` counts writes | none after a key's first write on a board (per-type arrays indexed by board and key) |
| `Belief.Radius` | how far a thing may have gone since it was known (speed × age): the doubt of a belief | none |
| `Curve`, `Consideration<T>`, `UtilityOption<T>`, `UtilitySelector<T>` | utility selection: considerations through response curves (linear, rising, falling, logistic, step, bell), multiplied with the compensation factor, × weight; cooldowns, `Can` gates, a repeat penalty, commitment; temperature 0 = the best, above 0 a weighted draw among options within `Band` of the best (seedable `Rand`); `Explain()` for logs | `Choose` none; `Explain` allocates (logs only) |
| `Arbiter`, `ArbiterAct` | one owner of pacing: acts defined once (channels bit mask, tier, cost, cooldown, per-actor cooldown, cap per window, onset); `Begin(act, actor, hold)` asks and, if allowed, holds the act's channels for `hold` s, notes the onset, spends the cost, counts it in the window; `Mark` notes a beat that played without asking; `End` frees early; `TierCap` (the host's rhythm), `OnsetGap` between onsets of tier ≥ `GapTier`, a budget with a fill rate; refusals say why (`ArbiterDeny`) | none |
| `GazeLock` | when the view SETTLES on a thing: near the middle of the view (`MaxDeg` + a share of its angular size), the host's line-of-sight test (called only once the angle passes), held `HoldSecs` with a `Grace` for a flicker away; fires once per target id until it has not been offered for `ForgetSecs` (a new sighting); `Fire(id)` marks a look the host saw elsewhere | none per frame |

## How MALLEUS uses it

- `Session/Mind/Minds.cs`: one `Blackboard` per demon (what it knows of the priest: where he is, how sure, his habits),
  one `UtilitySelector<Mind>` for the demons' intents (hunt, harvest, recruit, shield, defile, watch), weighted per demon.
- `Session/Mind/Acts.cs`: one `Arbiter` per game for every unholy act (channels voice, sting, scene, big, sky, church, ambient,
  lure, house; the tier ceiling from the dread director's phase; caps per night).
- `Session/Mind/Stingers.cs`: a `GazeLock` over every entity the player may look at; one recorded sting per sighting.

## Notes

- Clocks are the host's: pass the same clock to every call (MALLEUS uses `BdvEngine.Time.Total`, the running game's seconds).
- Keys are global per name and type, boards are independent; a board's index is permanent (boards are cheap, make one per
  agent and keep it).
- The arbiter has no notion of "who": actors are small ints the host assigns (MALLEUS: a demon's mind index).
