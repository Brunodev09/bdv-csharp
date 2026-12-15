// split/join edge cases used in parsers: trailing separators, multiple chars, unicode separators, limits
const show = (a: string[]) => JSON.stringify(a);
console.log(show('a||b||'.split('||')), show('||'.split('||')), show('a'.split('a')), show('aaa'.split('a')), show('abc'.split('b', 1)));
console.log(show('1 2  3   4'.split(' ')), show('1 2  3   4'.split(' ').filter(Boolean)), show('  lead'.split(' ')));
console.log(show('a→b→c'.split('→')), show('x😀y😀z'.split('😀')), show('tab\tsep\tvals'.split('\t')));
console.log(show('k1=v1&k2=&=v3&k4'.split('&').map(p => p.split('=')).map(([k, v]) => `${k}:${v ?? 'undef'}`)));
const ini = '[main]\nname = Game\nfps=60\n\n; comment\n[audio]\nvolume = 0.8\nmuted=false\n';
const cfg: Record<string, Record<string, string>> = {};
let sec = '';
for (const raw of ini.split('\n')) {
  const line = raw.trim();
  if (!line || line.startsWith(';')) continue;
  if (line.startsWith('[')) { sec = line.slice(1, -1); cfg[sec] = {}; continue; }
  const eq = line.indexOf('=');
  cfg[sec][line.slice(0, eq).trim()] = line.slice(eq + 1).trim();
}
console.log(JSON.stringify(cfg));
console.log(['a', '', 'b', ''].join(','), [''].join(',') === '', ['', ''].join(','), Array(3).fill('').join('-'));
console.log('a,b,c'.split(',').reverse().join(','), 'path/to/file.ext'.split('/').pop()?.split('.').shift(), 'no-dot'.split('.').length);
