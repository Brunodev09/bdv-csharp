// replace / replaceAll with special $ patterns and functions
const s = 'the cat and the hat';
console.log(s.replace('the', 'a'), '|', s.replaceAll('the', 'a'), '|', s.replace('xyz', 'q'), '|', s.replace('', '_'), '|', 'abc'.replaceAll('', '_'));
console.log(s.replace('cat', '[$&]'), '|', s.replace('cat', '$$'), '|', s.replace('cat', '$`'), '|', s.replace('cat', "$'"), '|', s.replace('cat', '$1'), '|', s.replace('cat', '$'));
console.log(s.replaceAll('at', '<$&>'), '|', s.replaceAll('t', '$$t'), '|', s.replace(/(\w+) (\w+)/, '$2 $1'), '|', s.replace(/(?<first>\w+)/, '[$<first>]'));
console.log(s.replace('the', (m) => m.toUpperCase()), '|', s.replaceAll('the', (m, off) => `${m}@${off}`), '|', s.replace(/a(t)/g, (m, g1, off) => `${g1}${off}`));
console.log(s.replace(/the/g, 'THE'), '|', s.replace(/T/i, 'X'), '|', 'aaa'.replace(/a/g, '$&$&'), '|', 'x.y.z'.replaceAll('.', '/'), '|', 'x.y.z'.replace(/./g, '-'));
console.log('a-b-c'.replace('-', '+'), 'a-b-c'.replaceAll('-', ''), '$100'.replace('$', 'USD '), 'cost: 5'.replace('5', '$$5'), 'aXa'.replace('X', '$`$\''));
const tpl = 'Hello {name}, you are {age} years old. {name}!';
const data: Record<string, string> = { name: 'Ann', age: '30' };
console.log(tpl.replace(/\{(\w+)\}/g, (_, k: string) => data[k] ?? '?'));
console.log('camelCaseString'.replace(/([A-Z])/g, '_$1').toLowerCase(), 'snake_case_here'.replace(/_(\w)/g, (_, c: string) => c.toUpperCase()));
