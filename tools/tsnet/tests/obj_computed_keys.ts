// computed property names, dynamic keys from variables/enums/numbers, key collisions and coercion
const prefix = 'stat_';
const n = 3;
const o = { [prefix + 'hp']: 10, [`${prefix}mp`]: 5, [n]: 'three', [n * 2]: 'six', [String(true)]: 'yes', ['a' + 1]: 'a1', [1.5]: 'frac', [-1]: 'neg' };
console.log(JSON.stringify(o), Object.keys(o).join());
const key = 'dyn';
const counter: Record<string, number> = {};
for (const k of ['x', 'y', 'x', key, 'x']) counter[k] = (counter[k] ?? 0) + 1;
console.log(JSON.stringify(counter));
const numKeys: Record<number, string> = { 1: 'a', 2: 'b' };
numKeys[1.0] = 'A'; numKeys[0.1 + 0.2] = 'float';
console.log(JSON.stringify(numKeys), Object.keys(numKeys).join('|'));
enum K { A = 'alpha', B = 'beta' }
const byEnum = { [K.A]: 1, [K.B]: 2 };
console.log(JSON.stringify(byEnum), byEnum[K.A] + byEnum.beta);
const make = (k: string, v: number) => ({ [k]: v, [k + '_double']: v * 2 });
console.log(JSON.stringify(make('speed', 4)), JSON.stringify({ ...make('a', 1), ...make('a', 5) }));
const coerce: Record<string, string> = {};
coerce[String(null)] = 'n'; coerce[String(undefined)] = 'u'; coerce[String([1, 2])] = 'arr'; coerce[String({})] = 'obj';
console.log(Object.keys(coerce).join('|'));
