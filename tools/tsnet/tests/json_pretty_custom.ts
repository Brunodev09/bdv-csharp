// custom pretty printer vs JSON.stringify(indent): compact arrays of numbers, sorted keys, width-limited lines
type J = null | boolean | number | string | J[] | { [k: string]: J };
function pretty(v: J, ind = ''): string {
  if (Array.isArray(v)) { if (v.every(x => typeof x === 'number')) return '[' + v.join(', ') + ']'; if (!v.length) return '[]'; return '[\n' + v.map(x => ind + '  ' + pretty(x, ind + '  ')).join(',\n') + '\n' + ind + ']'; }
  if (v !== null && typeof v === 'object') { const ks = Object.keys(v).sort(); if (!ks.length) return '{}'; return '{\n' + ks.map(k => `${ind}  ${JSON.stringify(k)}: ${pretty(v[k], ind + '  ')}`).join(',\n') + '\n' + ind + '}'; }
  return JSON.stringify(v);
}
const data: J = { name: 'level-1', size: [64, 32], spawn: { y: 3, x: 1.5 }, tiles: [[1, 0, 1], [0, 0]], props: [], meta: {}, ents: [{ t: 'orc', hp: 5 }, { t: 'key', hp: null }], ok: true };
console.log(pretty(data));
const std = JSON.stringify(data, null, 2);
console.log(std.split('\n').length, pretty(data).split('\n').length, JSON.stringify(JSON.parse(std)) === JSON.stringify(data));
