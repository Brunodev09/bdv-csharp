// string concatenation with numbers/booleans/null/undefined and comparisons
const nl: null = null, un: undefined = undefined;
console.log('a' + 1, 1 + 'a', 'a' + 1 + 2, 1 + 2 + 'a', 'a' + (1 + 2), 'x' + true, 'x' + nl, 'x' + un, 'x' + -0, 'x' + 1e21, 'x' + 0.1 * 3);
console.log('' + [1, 2], '' + [], '' + {}, 'n:' + NaN, 1.5 + '' + 2.5, '3' + 4 * 5, ('3' + 4) + 5);
let s = 'start';
s += 1; s += true; s += null; s += undefined; s += [1, 2]; s += 0.5;
console.log(s);
const strs = ['b', 'a', 'B', 'A', 'aa', 'ab', '', ' ', '10', '9', '1', 'Z', 'z', '_', '~'];
for (let i = 0; i < strs.length - 1; i++) {
  const a = strs[i], b = strs[i + 1];
  console.log(JSON.stringify(a), JSON.stringify(b), a < b, a > b, a <= b, a >= b, a === b, a.localeCompare(b) < 0 ? -1 : a.localeCompare(b) > 0 ? 1 : 0);
}
console.log('abc' < 'abd', 'abc' < 'ab', 'Z' < 'a', '10' < '9', '😀' > '\uffff', 'a' < 'á', ''.localeCompare(''), 'a'.localeCompare('a'));
console.log(['banana', 'apple', 'Cherry', 'date'].sort().join(), ['banana', 'apple', 'Cherry', 'date'].sort((a, b) => a.localeCompare(b)).join());
const parts: string[] = [];
for (let i = 0; i < 10; i++) parts.push(i % 3 === 0 ? String(i) : i.toFixed(1));
console.log(parts.join('+'), parts.join('').length);
console.log(String(123), String(true), String(null), String(undefined), String([1, [2]]), String({}), (12).toString() + (3).toString());
console.log('abc'.concat('def', 'g'), 'x'.concat(String(1), String(null)), [..."hi"].concat(['!']).join(''));
