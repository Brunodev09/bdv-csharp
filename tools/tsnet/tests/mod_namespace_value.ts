// a module namespace object used as a value: soft links by name reach re-exported functions too
import * as social from './mod_namespace_value/index';
function fn<T extends (...a: any[]) => any>(...names: string[]): T | null {
  const ns = social as unknown as Record<string, unknown>;
  for (const n of names) { const f = ns[n]; if (typeof f === 'function') return f as T; }
  return null;
}
const g = fn<(n: string) => string>('hello', 'greet');
console.log(g ? g('ann') : 'none', fn('missing') === null, typeof fn('shout'));
const s = fn<(n: string, t?: number) => string>('shout');
console.log(s!('hey', 3), fn<(n: number) => number>('local')!(21));
const ns = social as unknown as Record<string, unknown>;
console.log(Object.keys(social).join(), ns.VERSION, typeof ns.counter);
social.bump(); social.bump();
console.log(social.counter, typeof fn('bump'));   // (a namespace seen as a Record is a snapshot of its variables)
// regex tests on a missing value convert it to 'undefined' (no exception)
const nouns: Record<string, string> = { a: 'Longbow' };
console.log(/bow|staff/i.test(nouns.a), /bow|staff/i.test(nouns.b), /undef/.test(nouns.zz as string), 'x'.search(/q/));
// a plain object seen through a narrower shape keeps its other keys (JSON, Object.keys)
const data: Record<string, any> = JSON.parse('{"gear":{"slot":"weapon","name":"Mace","bonus":0.5,"group":"melee"}}');
const g2 = data.gear as { slot: string; name: string; bonus: number };
console.log(g2.name, JSON.stringify(data.gear), Object.keys(data.gear).join(), data.gear.group);
