// arrays spread into object literals: their indices become keys (`{ ...[a, b] }` is `{ 0: a, 1: b }`)
const arr = [10, 20, 30];
const o = { ...arr };
console.log(o, Object.keys(o).join(), o[1]);
const merged = { ...['a', 'b'], extra: true, ...[undefined, 'z'] };
console.log(merged, Object.keys(merged).length);
const words: string[] = [];
console.log({ ...words }, JSON.stringify({ ...[1, [2, 3]] }));
const tagged = { name: 'n', ...[7] };
console.log(tagged);
