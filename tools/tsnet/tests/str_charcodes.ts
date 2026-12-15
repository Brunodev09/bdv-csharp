// charCodeAt / fromCharCode / codePointAt based processing
const s = 'Az09 ~é中😀';
const codes: number[] = [];
for (let i = 0; i < s.length; i++) codes.push(s.charCodeAt(i));
console.log(codes.join(','));
console.log(String.fromCharCode(...codes) === s, String.fromCharCode(65.9, 66 + 65536, -1 >>> 16).length, String.fromCharCode(0x41, 0x10041).charCodeAt(1));
const isDigit = (c: string) => c >= '0' && c <= '9';
const isAlpha = (c: string) => (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z');
const tokens: string[] = [];
const src = 'x1 = 42 + foo*(bar - 7)/3.5;';
let i = 0;
while (i < src.length) {
  const c = src[i];
  if (c === ' ') { i++; continue; }
  if (isDigit(c)) { let j = i; while (j < src.length && (isDigit(src[j]) || src[j] === '.')) j++; tokens.push('N:' + src.slice(i, j)); i = j; continue; }
  if (isAlpha(c)) { let j = i; while (j < src.length && (isAlpha(src[j]) || isDigit(src[j]))) j++; tokens.push('I:' + src.slice(i, j)); i = j; continue; }
  tokens.push('P:' + c); i++;
}
console.log(tokens.join(' '));
let sum = 0;
for (const ch of 'checksum me 😀') sum = (sum * 31 + ch.codePointAt(0)!) % 1000000007;
console.log(sum);
console.log('a'.charCodeAt(0) - 'A'.charCodeAt(0), 'z'.charCodeAt(0), '0'.charCodeAt(0) + 9, String.fromCharCode('a'.charCodeAt(0) + 25));
const rot13 = (t: string) => t.replace(/[a-zA-Z]/g, ch => String.fromCharCode((ch <= 'Z' ? 90 : 122) >= (ch.charCodeAt(0) + 13) ? ch.charCodeAt(0) + 13 : ch.charCodeAt(0) - 13));
console.log(rot13('Hello, World!'), rot13(rot13('Hello, World!')));
