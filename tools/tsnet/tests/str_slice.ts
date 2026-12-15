// slice / substring / substr with negatives and out-of-range
const s = 'Hello, World!';
const args: [number, number | undefined][] = [[0, undefined], [3, undefined], [-3, undefined], [0, 5], [5, 0], [-5, -1], [-1, -5], [2, -2], [-100, 100], [100, 200], [NaN, 4], [4, NaN], [1.7, 4.2], [-0, 3], [13, undefined], [12, 13]];
for (const [a, b] of args) {
  console.log(a, b, JSON.stringify(s.slice(a, b)), JSON.stringify(s.substring(a, b)), JSON.stringify(s.substr(a, b)));
}
console.log(s.slice(), s.substring(0), s.substr(-6), s.substr(-6, 2), s.substr(2, -1) === '', s.substring(-5), s.substring(5, -5));
console.log(''.slice(1), ''.substring(0, 10), 'abc'.slice(3), 'abc'.slice(2, 1) === '', 'abc'.substring(2, 1));
console.log(s.at(0), s.at(-1), s.at(100), s.at(-100), s.at(1.9), s.charAt(1), s.charAt(-1) === '', s.charAt(99) === '', s[4], s[99]);
console.log(s.charCodeAt(0), s.charCodeAt(99), s.charCodeAt(-1), s.codePointAt(1), s.codePointAt(99));
