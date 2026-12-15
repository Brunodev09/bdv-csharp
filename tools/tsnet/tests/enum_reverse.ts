// reverse-mapping corner cases: duplicate values, negative/fractional values, keys that look numeric
enum Dup { A = 1, B = 1, C = 2 }
enum Frac { Half = 0.5, Third = 1 / 3, Neg = -1.5 }
enum Big { Max = 2147483647, Over = 2147483648, Huge = 1e21 }
console.log(Dup.A, Dup.B, Dup[1], Dup[2], Object.keys(Dup).join());
console.log(Frac.Half, Frac[0.5], Frac.Third, Frac[1 / 3], Frac[-1.5], Object.keys(Frac).join());
console.log(Big.Max, Big.Over, Big.Huge, Big[2147483648], Big[1e21], Object.keys(Big).join());
