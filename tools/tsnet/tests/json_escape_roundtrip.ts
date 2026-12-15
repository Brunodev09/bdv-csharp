// every char code 0..300 through JSON.stringify/parse; which ones are escaped and how
const escaped: string[] = [];
let ok = 0;
for (let c = 0; c <= 300; c++) {
  const s = String.fromCharCode(c);
  const j = JSON.stringify(s);
  if (j.length !== 3) escaped.push(`${c}:${j}`);
  if (JSON.parse(j) === s) ok++;
}
console.log(ok, escaped.length);
console.log(escaped.join(' '));
const surrogates = ['\ud800', '\udfff', '😀', '\ude00\ud83d', 'a\ud800b'];
console.log(surrogates.map(s => JSON.stringify(s)).join(' '), surrogates.every(s => JSON.parse(JSON.stringify(s)) === s));
const keyEsc = JSON.stringify({ 'quote"key': 1, 'nl\nkey': 2, '\u0001': 3, 'üñí': 4 });
console.log(keyEsc, Object.keys(JSON.parse(keyEsc)).map(k => k.length).join());
