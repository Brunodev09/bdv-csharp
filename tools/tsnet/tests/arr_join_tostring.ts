// join/toString with null/undefined/nested/objects
console.log([1, null, 2, undefined, 3].join(), [null].join(), [undefined].join(), [null, null].join('-'));
console.log([[1, 2], [3, [4, null]]].join(';'), [[]].join(), [[], []].join(), [{}].join(), [true, false].join(''), [NaN, -0, Infinity].join());
console.log(String([1, [2, 3]]), [1, 2] + '', [] + '', `${[1, 2, 3]}`, [1.5, 0.1 + 0.2].toString());
const arr: (string | number | null | undefined)[] = ['a', 1, null, undefined, 'b'];
console.log(arr.join('|'), arr.filter(x => x != null).join('|'), arr.map(x => x ?? '?').join('|'), arr.map(String).join('|'));
console.log(['x'].join(undefined), [1, 2].join('null'), [1, 2, 3].join(''), ['a', 'b'].join('\n').split('\n').length);
class V { constructor(private n: number) {} toString() { return 'V' + this.n; } }
console.log([new V(1), new V(2)].join(), String([new V(3)]), `${[new V(4), null, new V(5)]}`);
