// tsnet phase 2 (Darker Below's records screen): Date.toLocaleDateString(locale, options) — en-US / en-GB date formats
const d = new Date(Date.UTC(2026, 9, 6, 12));
const opts: Intl.DateTimeFormatOptions[] = [
  {}, { day: 'numeric', month: 'short', year: 'numeric' }, { day: 'numeric', month: 'long', year: 'numeric' },
  { day: '2-digit', month: '2-digit', year: 'numeric' }, { day: 'numeric', month: 'numeric', year: '2-digit' },
  { month: 'short', year: 'numeric' }, { month: 'short', day: 'numeric' },
  { weekday: 'short', day: 'numeric', month: 'short', year: 'numeric' }, { weekday: 'long', day: 'numeric', month: 'long' },
  { year: 'numeric' }, { month: 'long' },
];
for (const loc of ['en-US', 'en-GB']) for (const o of opts) console.log(loc, d.toLocaleDateString(loc, o));
console.log(new Date(Date.UTC(2025, 0, 2, 12)).toLocaleDateString('en-GB', { day: 'numeric', month: 'short', year: 'numeric' }));
console.log(d.toLocaleDateString('en-US'));
