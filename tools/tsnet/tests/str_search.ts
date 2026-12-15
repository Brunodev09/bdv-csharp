// indexOf / lastIndexOf / includes / startsWith / endsWith with positions
const s = 'abcabcabc';
for (const from of [undefined, -5, 0, 1, 3, 4, 8, 9, 100, NaN, 2.5]) {
  console.log(from, s.indexOf('abc', from), s.indexOf('c', from), s.indexOf('', from), s.lastIndexOf('abc', from), s.lastIndexOf('', from), s.includes('ca', from), s.startsWith('bc', from), s.endsWith('ab', from));
}
console.log(s.indexOf('x'), s.indexOf('abcd'), ''.indexOf(''), ''.indexOf('a'), s.lastIndexOf('a'), s.lastIndexOf('a', 0), s.lastIndexOf('c', 1));
console.log(s.startsWith(''), s.endsWith(''), s.startsWith('abc'), s.endsWith('abc'), s.startsWith('abc', 6), s.endsWith('abc', 3), s.endsWith('c', 0), s.startsWith('c', -1));
console.log('aaaa'.split('aa').length, 'aaaa'.indexOf('aa', 1), 'aaaa'.lastIndexOf('aa'), 'Mississippi'.indexOf('ss', 3), 'Mississippi'.lastIndexOf('ss', 4));
let count = 0, pos = -1;
const text = 'the cat sat on the mat with the hat';
while ((pos = text.indexOf('at', pos + 1)) !== -1) count++;
console.log(count, text.search(/[mh]at/), text.match(/at/g)?.length, 'xyz'.search(/a/));
console.log('ABC'.toLowerCase(), 'abc'.toUpperCase(), 'MiXeD 123 !?'.toLowerCase(), 'straße'.toUpperCase(), 'İ'.length);
