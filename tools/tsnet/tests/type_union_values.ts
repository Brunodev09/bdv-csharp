// union-typed fields and arrays (number | string | null), narrowing in loops, mixed arithmetic and sorting
type Cell = number | string | null;
const row: Cell[] = [3, '7', null, 2.5, 'x', 0, '', '10', -1];
let sum = 0, text = '';
for (const c of row) {
  if (c === null) { text += '_'; continue; }
  if (typeof c === 'number') sum += c; else { const n = Number(c); if (c !== '' && !Number.isNaN(n)) sum += n; else text += c || '(empty)'; }
}
console.log(sum, text);
console.log(JSON.stringify(row.filter((c): c is number => typeof c === 'number').sort((a, b) => a - b)), JSON.stringify(row.filter((c): c is string => typeof c === 'string').sort()));
const sorted = row.slice().sort((a, b) => { const ka = a === null ? -Infinity : typeof a === 'number' ? a : Number(a) || 0; const kb = b === null ? -Infinity : typeof b === 'number' ? b : Number(b) || 0; return ka - kb || String(a).localeCompare(String(b)); });
console.log(JSON.stringify(sorted));
interface Field { key: string; value: number | string | boolean | number[] }
const fields: Field[] = [{ key: 'hp', value: 10 }, { key: 'name', value: 'orc' }, { key: 'boss', value: false }, { key: 'loot', value: [1, 2] }];
console.log(fields.map(f => { const v = f.value; return typeof v === 'number' ? `${f.key}#${v * 2}` : typeof v === 'string' ? `${f.key}$${v.toUpperCase()}` : typeof v === 'boolean' ? `${f.key}?${!v}` : `${f.key}[${v.length}]`; }).join(' '));
let id: string | number = 5;
id = `${id}`.padStart(3, '0');
console.log(id, typeof id);
id = Number(id) + 1;
console.log(id, typeof id);
