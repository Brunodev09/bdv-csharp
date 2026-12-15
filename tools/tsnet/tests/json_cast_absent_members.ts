// JSON data cast to an interface keeps members the JSON lacks absent: JSON.stringify, Object.keys, `in`, Object.assign
// and spreads over defaults behave like JS (a save file from an older version loaded over the current defaults)
interface S3 { a: number; b: boolean; v: string; n: number; tags: string[] }
interface D3 { version: 1; s: S3; count: number }
const raw = JSON.parse('{"version":1,"s":{"a":5,"tags":["x"]},"count":2}');
let d: D3 | null = null;
if (raw && raw.version === 1) d = raw as D3;
const ds: Partial<S3> = d!.s ?? {};
const defaults = (): S3 => ({ a: 1, b: true, v: 'x', n: 12, tags: [] });
const out = Object.assign(defaults(), ds);
console.log(JSON.stringify(d), JSON.stringify(out));
console.log(Object.keys(d!.s).join(), 'b' in d!.s, 'a' in d!.s, Number.isNaN(d!.s.n + 1), d!.s.v === undefined);
const merged: S3 = { ...defaults(), ...d!.s };
console.log(JSON.stringify(merged));
const top: D3 = { version: 1, s: defaults(), count: 0 };
const loaded = { ...top, ...d!, s: { ...top.s, ...d!.s } };
console.log(JSON.stringify(loaded));
// writing an absent member makes it present
d!.s.b = true;
d!.s.n = 3;
console.log(JSON.stringify(d!.s), Object.keys(d!.s).join());
// a cast of an object that has every member is unaffected
const full = JSON.parse('{"a":2,"b":false,"v":"","n":0,"tags":[]}') as S3;
console.log(JSON.stringify({ ...defaults(), ...full }), Object.keys(full).length);
