// keyof typeof iteration, indexed access with computed keys, Partial/Required/Pick/Omit at runtime
const DEFAULTS = { speed: 5, jump: 2, lives: 3, name: 'hero' };
type Opts = typeof DEFAULTS;
function make(overrides: Partial<Opts>): Opts { const r = { ...DEFAULTS }; for (const k of Object.keys(overrides) as (keyof Opts)[]) { const v = overrides[k]; if (v !== undefined) (r as Record<keyof Opts, unknown>)[k] = v; } return r; }
console.log(JSON.stringify(make({})), JSON.stringify(make({ speed: 9, name: 'zed', lives: undefined })));
const keys = Object.keys(DEFAULTS) as (keyof Opts)[];
console.log(keys.map(k => `${k}:${typeof DEFAULTS[k]}`).join(' '));
const stat = 'lives' as keyof Opts;
console.log(DEFAULTS[stat], DEFAULTS['na' + 'me' as keyof Opts]);
type Stats = Record<'hp' | 'mp' | 'sp', number>;
const s: Stats = { hp: 10, mp: 5, sp: 0 };
for (const k of ['hp', 'mp', 'sp'] as const) s[k] += 1;
console.log(JSON.stringify(s));
const getter = <T, K extends keyof T>(k: K) => (o: T) => o[k];
console.log([{ a: 1 }, { a: 2 }].map(getter('a')).join());
