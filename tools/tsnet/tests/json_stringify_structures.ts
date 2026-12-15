// JSON.stringify of nested objects/arrays/classes/records/Maps/Sets, toJSON, getters, indentation
class P { x = 1; private y = 2; #z = 3; get g() { return this.#z; } m() { return 0; } }
class WithToJSON { constructor(public v: number) {} toJSON() { return { value: this.v, kind: 'custom' }; } }
const data = {
  arr: [1, [2, [3]], {}], obj: { a: { b: { c: null } } }, cls: new P(), map: new Map([['k', 1]]), set: new Set([1, 2]),
  tj: new WithToJSON(5), list: [new WithToJSON(1), null], emptyArr: [], emptyObj: {}, str: 'x', num: 1.25, bool: false,
};
console.log(JSON.stringify(data));
console.log(JSON.stringify(data, null, 2));
console.log(JSON.stringify({ a: [1, { b: 2 }], c: 'd' }, null, '\t'));
console.log(JSON.stringify([1, [2, []], {}], null, 4));
console.log(JSON.stringify({ a: 1 }, null, 20) === JSON.stringify({ a: 1 }, null, 10), JSON.stringify({ a: 1 }, null, 0), JSON.stringify({ a: [] }, null, '--'));
const rec: Record<string, number[]> = { b: [2], a: [1], '1': [0] };
console.log(JSON.stringify(rec), JSON.stringify(Object.entries(rec)));
console.log(JSON.stringify({ date: { toJSON() { return 'DATE'; } }, nested: { toJSON: () => [1, 2] } }));
const order = { z: 1, y: { b: 1, a: 2 }, x: [3, 2, 1] };
console.log(JSON.stringify(order, ['x', 'z']), JSON.stringify(order, (k, v) => (typeof v === 'number' ? v * 10 : v)));
console.log(JSON.stringify(order, (k, v) => (k === 'y' ? undefined : v)), JSON.stringify([1, 2, 3], (k, v) => (k === '1' ? undefined : v)));
