// formatting numbers into strings: padding, fixed widths, thousands separators, percentages, ordinal suffixes
const nums = [0, 1, -1, 7.5, 12.345, 100, 999.999, -0.5, 1234567.891, 0.000123];
console.log(nums.map(n => n.toFixed(1).padStart(12, ' ')).join('|'));
console.log(nums.map(n => String(Math.round(n)).padStart(8, '0')).join(' '));
const pct = (x: number) => (x * 100).toFixed(1) + '%';
console.log([0, 0.5, 1, 0.123456, 1 / 3, 2 / 3, 1.005, -0.25].map(pct).join(' '));
const ord = (n: number) => { const s = ['th', 'st', 'nd', 'rd'], v = n % 100; return n + (s[(v - 20) % 10] || s[v] || s[0]); };
console.log([1, 2, 3, 4, 11, 12, 13, 21, 22, 23, 101, 111, 112, 1000].map(ord).join(' '));
const sep = (n: number) => { const [i, f] = Math.abs(n).toFixed(2).split('.'); return (n < 0 ? '-' : '') + i.replace(/\B(?=(\d{3})+$)/g, "'") + '.' + f; };
console.log(nums.map(sep).join(' '));
const dur = (ms: number) => ms < 1000 ? `${ms}ms` : ms < 60000 ? `${(ms / 1000).toFixed(ms % 1000 ? 1 : 0)}s` : `${Math.floor(ms / 60000)}m${String(Math.floor((ms % 60000) / 1000)).padStart(2, '0')}s`;
console.log([0, 999, 1000, 1500, 59999, 60000, 61000, 3599000].map(dur).join(' '));
const bytes = (b: number) => { const u = ['B', 'KB', 'MB', 'GB']; let i = 0; while (b >= 1024 && i < u.length - 1) { b /= 1024; i++; } return `${b.toFixed(i ? 1 : 0)}${u[i]}`; };
console.log([0, 1023, 1024, 1536, 1048576, 5e9, 1e13].map(bytes).join(' '));
console.log((255).toString(16).padStart(2, '0') + (128).toString(16).padStart(2, '0') + (0).toString(16).padStart(2, '0'), (0.5).toString(2), (-7).toString(2));
