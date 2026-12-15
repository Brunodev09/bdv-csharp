// tsnet phase 8 (Fold of the Lamb's per-module save data): `moduleData<T>(key, init)` returns `(state.modules[key] ??= init())
// as T` — after a load the record holds the parsed JSON object, and the module's writes through the returned T must reach
// that object (they are saved next time), as JS returns the object itself.
interface Weather { day: number; kind: 'clear' | 'rain'; level: number }
interface GroundsData { v: number; gen: boolean; nodes: { k: string; x: number }[]; weather: Weather; lastRegrowDay: number; chest: Record<string, number> }
interface CultData { faith: number; seen: string[] }
const state: { day: number; modules: Record<string, any> } = { day: 1, modules: {} };
function moduleData<T extends object>(agent: string, init: () => T): T {
  return (state.modules[agent] ??= init()) as T;
}
const gdata = () => moduleData<GroundsData>('grounds', () => ({ v: 1, gen: false, nodes: [], weather: { day: 0, kind: 'clear', level: 0 }, lastRegrowDay: 0, chest: {} }));
const cdata = () => moduleData<CultData>('cult', () => ({ faith: 60, seen: [] }));
function rollWeather(day: number) { const d = gdata(); if (d.weather.day === day) return d.weather; d.weather = { day, kind: day % 2 ? 'clear' : 'rain', level: 1 }; return d.weather; }
function regrow(day: number) { const d = gdata(); if (d.lastRegrowDay >= day) return; d.lastRegrowDay = day; d.nodes.push({ k: 'tree', x: day }); d.chest['wood'] = (d.chest['wood'] ?? 0) + 2; }
gdata().gen = true; rollWeather(1); regrow(1); cdata().faith += 5; cdata().seen.push('a');
const save = JSON.stringify(state);
console.log('saved', save);
// load: the modules are parsed objects now
const loaded = JSON.parse(save) as typeof state;
state.day = 2; state.modules = loaded.modules;
rollWeather(2); regrow(2); cdata().faith -= 1; cdata().seen.push('b');
console.log('after', JSON.stringify(state), gdata().weather.kind, gdata().nodes.length, cdata().seen.join(''));
