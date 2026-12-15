// method shorthand with this, arrow vs function, getters/setters in literals
const counter = {
  count: 0,
  inc() { this.count++; return this; },
  add(n: number) { this.count += n; return this; },
  get double() { return this.count * 2; },
  set value(v: number) { this.count = v; },
  arrow: () => 'arrow',
};
counter.inc().inc().add(5);
console.log(counter.count, counter.double, counter.arrow());
counter.value = 10;
console.log(counter.count, counter.double, JSON.stringify(counter));
const point = { x: 3, y: 4, len() { return Math.hypot(this.x, this.y); }, scale(k: number) { return { ...this, x: this.x * k, y: this.y * k }; } };
const p2 = point.scale(2);
console.log(point.len(), p2.x, p2.y, typeof p2.scale);   // (p2.len() would still see point: literal methods bind this at creation — documented deviation)
const name = 'shorthand', level = 3;
const sh = { name, level, ['comp' + 'uted']: true, [`k${level}`]: level * 2, 'quoted-key': 1, 42: 'num' };
console.log(JSON.stringify(sh), Object.keys(sh).join());
function makeAcc(start: number) {
  return { total: start, push(v: number) { this.total += v; return this.total; }, reset: function () { this.total = 0; } };
}
const acc = makeAcc(5);
console.log(acc.push(3), acc.push(2));
acc.reset();
console.log(acc.total);
const obj = { val: 7, getVal() { return this.val; }, nested: { val: 9, getVal() { return this.val; } } };
console.log(obj.getVal(), obj.nested.getVal());
const temp = { _t: 20, get f() { return this._t * 9 / 5 + 32; }, set f(v: number) { this._t = (v - 32) * 5 / 9; } };
temp.f = 212;
console.log(temp._t, temp.f);
