// tagged templates and String.raw
const tag = (strs: TemplateStringsArray, ...vals: unknown[]) => strs.raw.map((s, i) => s + (i < vals.length ? `[${String(vals[i])}]` : '')).join('');
const n = 42;
console.log(tag`a${1}b${'two'}c${null}d`, tag`\n${0}`, tag``, tag`${n}`);
console.log(String.raw`C:\path\${n}\file`, String.raw`\t${1 + 1}\n`.length);
function html(strs: TemplateStringsArray, ...vals: (string | number)[]) {
  let out = strs[0];
  for (let i = 0; i < vals.length; i++) out += String(vals[i]).replace(/</g, '&lt;') + strs[i + 1];
  return out;
}
console.log(html`<b>${'<script>'}</b> x${3}`, html`plain`);
const counts = (strs: TemplateStringsArray, ...vals: number[]) => `${strs.length}/${vals.length}/${vals.reduce((a, b) => a + b, 0)}`;
console.log(counts`${1}${2}${3}`, counts`x`, counts`a${10}b`);
