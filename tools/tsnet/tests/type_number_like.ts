// values that look like numbers: numeric strings in comparisons, Number() vs parseInt in narrowing, isFinite checks
const inputs: unknown[] = [42, '42', ' 42 ', '42px', '', '0', 0, -0, NaN, Infinity, '1e3', null, undefined, true, [7], ['8', '9'], {}];
const toNum = (v: unknown): number | null => { if (typeof v === 'number') return Number.isFinite(v) ? v : null; if (typeof v === 'string' && v.trim() !== '') { const n = Number(v); return Number.isFinite(n) ? n : null; } return null; };
console.log(inputs.map(v => { const n = toNum(v); return n === null ? 'x' : String(n); }).join(' '));
console.log(inputs.map(v => (typeof v === 'string' ? parseInt(v, 10) : typeof v === 'number' ? Math.trunc(v) : 'n/a')).join(' '));
console.log(inputs.map(v => Number(v as number)).map(n => (Number.isNaN(n) ? 'NaN' : String(n))).join(' '));
const isNumeric = (s: string) => /^-?\d+(\.\d+)?$/.test(s);
console.log(['1', '-1', '1.5', '1.', '.5', '1e3', 'abc', '', '007'].map(isNumeric).map(Number).join(''));
