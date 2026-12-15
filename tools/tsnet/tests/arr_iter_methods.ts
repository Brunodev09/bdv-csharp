// map/filter/forEach/some/every/find/findIndex/findLast/findLastIndex with index and array args
const a = [5, 12, 8, 130, 44, 3];
console.log(a.map((x, i) => x * i).join(), a.map((x, i, arr) => arr.length - i + x).join());
console.log(a.filter((x, i) => i % 2 === 0 || x > 100).join(), a.filter(() => false).length);
const seen: string[] = [];
a.forEach((x, i, arr) => seen.push(`${i}:${x}/${arr.length}`));
console.log(seen.join(' '));
console.log(a.some(x => x > 100), a.some(x => x > 1000), [].some(() => true), a.every(x => x > 2), a.every(x => x > 3), [].every(() => false));
console.log(a.find(x => x > 10), a.find(x => x > 1000), a.findIndex(x => x > 10), a.findIndex(x => x > 1000), a.findLast(x => x > 10), a.findLastIndex(x => x > 10), a.findLastIndex(x => x < 0));
let calls = 0;
a.find(x => { calls++; return x === 8; });
a.some(x => { calls++; return x === 130; });
a.every(x => { calls++; return x < 100; });
console.log('calls', calls);
console.log(a.indexOf(8), a.indexOf(8, 3), a.indexOf(8, -4), a.lastIndexOf(3), a.lastIndexOf(5, -7), a.includes(44), a.includes(44, 5), a.includes(5, -6));
console.log([NaN].indexOf(NaN), [NaN].includes(NaN), [NaN].findIndex(Number.isNaN), [-0].includes(0), [0].indexOf(-0), [1, 2, 3].at(-1), [1, 2, 3].at(5));
const words = ['apple', 'kiwi', 'banana', 'fig'];
console.log(words.map(w => w.length).join(), words.filter((w, i, arr) => arr.indexOf(w) === i).length, words.map((w, i) => `${i}${w[0]}`).join(''));
console.log(['1', '2', '3'].map(Number).join(), ['1', '2', '3'].map(s => parseInt(s)).join(), [1.5, 2.5].map(Math.round).join(), ['a', 'b'].map(String).join());
