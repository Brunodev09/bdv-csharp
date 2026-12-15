// tsnet phase 8 (Delvehold's party AI: `if (m.autoCast[id] === false) continue;` with autoCast: Record<string, boolean> = {}):
// a missing key of a boolean record / array reads undefined, which is neither true nor false.
const autoCast: Record<string, boolean> = {};
autoCast['b'] = false;
autoCast['c'] = true;
for (const id of ['a', 'b', 'c']) console.log(id, autoCast[id] === false, autoCast[id] !== false, autoCast[id] == false, autoCast[id] === true, autoCast[id] !== true, false === autoCast[id], String(autoCast[id]), !autoCast[id]);
const flags: boolean[] = [true, false];
console.log('array', flags[5] === false, flags[5] !== false, flags[1] === false, flags[0] === true, flags[5] === true);
interface Member { name: string; autoCast: Record<string, boolean>; hotbar: (string | null)[] }
const m: Member = { name: 'Kragas', autoCast: {}, hotbar: ['skull_crack', null, 'sweep'] };
m.autoCast['sweep'] = false;
const used: string[] = [];
for (const id of m.hotbar) {
  if (!id) continue;
  if (m.autoCast[id] === false) continue;
  used.push(id);
}
console.log('used', used.join(','));
// a record read through a property name and a dynamic one
const opts: Record<string, boolean> = { fast: false };
console.log('prop', opts.fast === false, opts.slow === false, opts.slow !== false, (opts as Record<string, boolean>)['fast'] !== false);
const t = (k: string) => opts[k] === false ? 'off' : opts[k] === true ? 'on' : 'unset';
console.log(t('fast'), t('slow'));
opts.slow = true;
console.log(t('slow'));
