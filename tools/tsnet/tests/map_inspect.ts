// console.log formatting of Maps/Sets with nested contents, object keys, long contents
console.log(new Map([[1, { a: 1 }], [2, { b: [1, 2] }]]));
console.log(new Set([[1, 2], { x: 1 }, 'str', 3]));
console.log(new Map([[{ k: 1 }, 'objkey'], [[1], 'arrkey']]));
console.log({ m: new Map([['nested', new Set([1])]]) });
console.log(new Map(Array.from({ length: 12 }, (_, i) => [i, 'v' + i] as [number, string])));
console.log(new Set(Array.from({ length: 30 }, (_, i) => i * i)));
console.log([new Map(), new Set(), new Map([[null, undefined]])]);
