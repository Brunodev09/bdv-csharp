// common regex-backed string ops (match, matchAll, test, exec) used in game/tool code
const s = 'hp=10, mp=25, xp=1300; gold=7';
const m = s.match(/(\w+)=(\d+)/);
console.log(m?.[0], m?.[1], m?.[2], m?.index, m?.length);
console.log(JSON.stringify(s.match(/\d+/g)), s.match(/zzz/), JSON.stringify(s.match(/z*/g)?.length));
for (const mm of s.matchAll(/(\w+)=(\d+)/g)) console.log(mm[1], Number(mm[2]) * 2, mm.index);
const re = /(\d+)/g;
let r: RegExpExecArray | null;
const found: string[] = [];
while ((r = re.exec(s)) !== null) found.push(`${r[1]}@${r.index}/${re.lastIndex}`);
console.log(found.join(' '));
console.log(/^\d+$/.test('123'), /^\d+$/.test('12a'), /colou?r/i.test('COLOR'), /^$/.test(''), /a.c/s.test('a\nc'), /a.c/.test('a\nc'));
const named = /(?<key>\w+):(?<val>\w+)/.exec('size:large');
console.log(named?.groups?.key, named?.groups?.val);
console.log('2026-10-05'.replace(/(\d+)-(\d+)-(\d+)/, '$3/$2/$1'), 'a1b2c3'.replace(/\d/g, d => String(Number(d) * 2)));
console.log('Hello World Foo'.split(/(?=[A-Z])/).join('|'), 'x'.match(/(a)?x/)?.[1], JSON.stringify('x'.match(/(a)?x/)));
