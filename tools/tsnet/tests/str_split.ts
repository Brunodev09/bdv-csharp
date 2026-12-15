// split with separators, limits, edge cases, join
const show = (a: string[]) => JSON.stringify(a);
console.log(show('a,b,c'.split(',')), show('a,b,c'.split(',', 2)), show('a,b,c'.split(',', 0)), show('a,b,c'.split(',', -1)), show('a,b,c'.split(',', 10)));
console.log(show(''.split(',')), show(''.split('')), show('abc'.split('')), show('abc'.split('', 2)), show('a,,b,'.split(',')));
console.log(show(',a,'.split(',')), show('aXbXXc'.split('X')), show('aXbXXc'.split('XX')), show('abc'.split('abc')), show('abc'.split('abcd')));
console.log(show('a1b22c333d'.split(/\d+/)), show('a1b2c3'.split(/(\d)/)), show(' a  b   c '.split(/\s+/)), show('a, b ,c'.split(/\s*,\s*/)));
console.log(show('line1\nline2\r\nline3\n'.split(/\r?\n/)), JSON.stringify('k=v;x=y'.split(';').map(p => p.split('='))));
console.log(show('😀a😀'.split('')), show('😀a😀'.split('a')), '😀a😀'.split('').length);
const csv = 'name,age,city\nAnn,30,Paris\nBob,25,Rome\nCid,,Oslo';
const rows = csv.split('\n').map(r => r.split(','));
for (const r of rows) console.log(r.length, r.join('|'), r.map(c => c.length).join(''));
console.log(['a', 'b'].join(), ['a', 'b'].join(''), ['a', 'b'].join(' - '), [].join(), [1, [2, [3, 4]], 5].join(';'), [null, undefined, 1].join('-'));
