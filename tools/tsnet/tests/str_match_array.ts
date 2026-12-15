// RegExp match results used as arrays (join/map/slice/length/spread)
const s = 'The Quick Brown Fox 12 jumps 345';
const caps = s.match(/[A-Z]/g);
console.log(caps?.join(''), caps?.length, caps?.map(c => c.toLowerCase()).join('-'), caps?.slice(1).join(''));
const nums: string[] = s.match(/\d+/g) ?? [];
console.log(nums.map(Number).reduce((a, b) => a + b, 0), [...nums].reverse().join(), nums.includes('12'), nums.indexOf('345'));
const one = s.match(/(\w+) (\w+)/);
if (one) { const [all, w1, w2] = one; console.log(all, w1, w2, one.index, one.slice(1).join('+')); }
const all = [...s.matchAll(/o(\w)/g)].map(m => m[1] + '@' + m.index);
console.log(all.join(' '));
const none = 'abc'.match(/\d/g);
console.log(none, none?.length ?? 0, (none ?? []).join('|') === '');
