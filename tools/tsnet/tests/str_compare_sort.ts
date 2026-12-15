// string ordering (UTF-16 code unit order), sort of strings, equality
const words = ['delta', 'Alpha', 'charlie', 'Bravo', 'alpha', 'échelle', 'zulu', 'Zulu', '10', '9', '_x', 'a b', 'ab', 'a', '', '😀', 'ﬀ'];
console.log(words.slice().sort().join('|'));
console.log(words.slice().sort((a, b) => (a < b ? -1 : a > b ? 1 : 0)).join('|'));
console.log(words.slice().sort((a, b) => a.length - b.length || (a < b ? -1 : 1)).join('|'));
console.log(words.slice().sort((a, b) => a.toLowerCase() < b.toLowerCase() ? -1 : a.toLowerCase() > b.toLowerCase() ? 1 : 0).join('|'));
const a: string = 'hello', b: string = 'hel' + 'lo', c: string = ['h', 'e', 'l', 'l', 'o'].join('');
console.log(a === b, a === c, a == c, a !== 'Hello', a < 'help', a > 'hell', 'a' < 'b', 'B' < 'a', '' < 'a');
console.log(['b', 'a', 'c'].sort().reverse().join(), ['10', '1', '2', '100'].sort().join(), [10, 1, 2, 100].sort().join());
const asc = ['ab', 'aa', 'b', 'a'].map(s => [s, s.localeCompare('ab') < 0 ? -1 : s.localeCompare('ab') > 0 ? 1 : 0]);
console.log(JSON.stringify(asc));
console.log('abc'.localeCompare('ABC') !== 0, ['b', 'a', 'C'].sort((x, y) => x.localeCompare(y)).join());
