// case mapping and ASCII-only comparisons used in identifiers, title case, slugify, toggling case
const words = ['hello world', 'HELLO WORLD', 'hELLO wORLD', 'snake_case_name', 'kebab-case-name', 'PascalCaseName', 'already Title Case', '  extra   spaces  '];
const title = (s: string) => s.trim().split(/\s+/).map(w => w[0].toUpperCase() + w.slice(1).toLowerCase()).join(' ');
const slug = (s: string) => s.trim().toLowerCase().replace(/[^a-z0-9]+/g, '-').replace(/^-|-$/g, '');
const toggle = (s: string) => [...s].map(c => (c === c.toUpperCase() ? c.toLowerCase() : c.toUpperCase())).join('');
const camel = (s: string) => s.replace(/[-_\s]+(.)?/g, (_, c?: string) => (c ? c.toUpperCase() : '')).replace(/^./, c => c.toLowerCase());
for (const w of words) console.log(JSON.stringify(w), '|', title(w), '|', slug(w), '|', toggle(w), '|', camel(w));
console.log('ABC'.toLowerCase() === 'abc', 'a'.toUpperCase().charCodeAt(0), 'Z'.toLowerCase().charCodeAt(0));
console.log(['b', 'A', 'a', 'B', 'c'].sort().join(), ['b', 'A', 'a', 'B', 'c'].sort((x, y) => x.toLowerCase() < y.toLowerCase() ? -1 : x.toLowerCase() > y.toLowerCase() ? 1 : 0).join());
