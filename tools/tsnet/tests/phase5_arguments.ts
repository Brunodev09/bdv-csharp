// `arguments`: the arguments a function was called with (before defaults apply), seen by arrow functions inside it
function count(a: number, b?: number, c = 5) {
  const viaArrow = () => arguments.length;
  return [arguments.length, viaArrow(), arguments[0], arguments[1], arguments[2], c].join(' ');
}
console.log(count(1), '|', count(1, 2), '|', count(1, 2, 3), '|', count(1, undefined, 9));
function sum(...xs: number[]) { let s = 0; for (let i = 0; i < arguments.length; i++) s += arguments[i]; return s + ':' + arguments.length; }
console.log(sum(), sum(1, 2, 3));
function first(label: string, ...rest: number[]) { return label + [...arguments].slice(1).join('+') + ' ' + Array.from(arguments).length; }
console.log(first('x'), first('y', 4, 5));
const fe = function (x: string, y?: string) { return arguments.length + ' ' + typeof arguments + ' ' + Array.prototype.slice.call(arguments).join('/'); };
console.log(fe('p'), fe('p', 'q'));
class K {
  m(a: number, b?: number) { return arguments.length; }
  constructor(public n?: number) { console.log('ctor args', arguments.length); }
}
console.log(new K().m(1), new K(3).m(1, 2));
const o = { f(a?: string) { return arguments.length; } };
console.log(o.f(), o.f('z'));
function outer(a: number) { function inner(b: number, c: number) { return arguments.length; } return [arguments.length, inner(1, 2)].join(); }
console.log(outer(9));
