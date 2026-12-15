// JSON.stringify of primitives and special numbers / strings with escapes and unicode
const vals: unknown[] = [0, -0, 1.5, -1e-7, 1e21, 1e-7, 123456789012345680000, NaN, Infinity, -Infinity, true, false, null, 'plain', '', 'quote"back\\slash', 'tab\tnl\ncr\rbs\bff\f', '\u0000\u001f\u007f', 'é日本😀', '\ud800', '  ', '</script>'];
for (const v of vals) console.log(JSON.stringify(v));
console.log(JSON.stringify(undefined), JSON.stringify(() => 1));
console.log(JSON.stringify([undefined, () => 1, NaN, -0, null]));
console.log(JSON.stringify({ u: undefined, f: () => 1, n: null, nan: NaN, inf: -Infinity, z: -0 }));
console.log(JSON.stringify('a'.repeat(3)), JSON.stringify(String.fromCharCode(127, 128, 159, 160)), JSON.stringify('\x1b[0m'));
