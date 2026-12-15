// surrogate pairs: length, for...of, spread, Array.from, codePointAt, fromCodePoint
const strs = ['abc', 'héllo', '日本語', '😀', 'a😀b', '👨‍👩‍👧', '𝄞music', 'x\u0301', '🇫🇷🇩🇪'];
for (const s of strs) {
  const forOf: string[] = [];
  for (const ch of s) forOf.push(ch);
  console.log(JSON.stringify(s), s.length, forOf.length, [...s].length, Array.from(s).length, [...s].map(c => c.codePointAt(0)!.toString(16)).join(' '));
  console.log('  units', Array.from({ length: s.length }, (_, i) => s.charCodeAt(i).toString(16)).join(' '), s.codePointAt(0), s.codePointAt(1));
}
console.log(String.fromCharCode(72, 105), String.fromCharCode(0xd83d, 0xde00), String.fromCodePoint(0x1f600), String.fromCodePoint(65, 0x1d11e, 66).length);
const e = 'a😀b';
console.log(e.slice(1, 2).length, e.slice(1, 3) === '😀', e.charAt(1) === '\ud83d', e.at(-2) === '\ude00', e.split('').length, [...e].reverse().join(''));
console.log('😀'.codePointAt(0), '😀'.codePointAt(1), '😀'.charCodeAt(0), '😀'.charCodeAt(1), '\u{1F600}' === '😀', '\uD83D\uDE00' === '😀');
console.log([...'ab😀cd'].slice(1, 4).join(''), Array.from('😀😁', c => c.codePointAt(0)).join(','), 'ab😀'.padEnd(6, '😀').length);
console.log(JSON.stringify('😀'), JSON.stringify('\ud83d'), JSON.stringify('é'), 'ﬀ'.toUpperCase(), 'ǅ'.toLowerCase(), 'Ω'.toLowerCase());
