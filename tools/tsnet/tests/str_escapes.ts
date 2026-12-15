// escape sequences in string literals and their lengths/char codes; console.log vs JSON.stringify
const s = ['\n', '\t', '\r', '\b', '\f', '\v', '\0', '\\', '\'', '"', '\x41', 'B', '\u{1F600}', 'é', 'é', ' '];
console.log(s.map(c => c.length).join(), s.map(c => c.charCodeAt(0)).join());
console.log(JSON.stringify(s));
console.log(['a\tb', 'line1\nline2', 'q"uote', "s'ingle", 'back\\slash'].join(' | '));
console.log(['a\tb', 'q"uote', "s'ingle", 'both\'"', 'nl\n'], { k: 'v\n"' });
const multi = `first
  second\tTabbed
third`;
console.log(multi.split('\n').map(l => l.length).join(), JSON.stringify(multi));
console.log('Hi', '\x48\x69', String.fromCharCode(0x48, 0x69), '\u{48}\u{69}');
console.log('col1\tcol2\tcol3\nv1\tv2\tv3');
