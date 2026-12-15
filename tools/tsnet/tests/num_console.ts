// console.log formatting of numbers (Node util.inspect), including -0
console.log(-0);
console.log(0, -0, +0);
console.log([0, -0, 1, -1]);
console.log({ z: -0, n: NaN, i: Infinity, m: -Infinity });
console.log(1e21, 1e-7, 123456789.123, 0.1 + 0.2);
console.log('a', 1, 'b', -0, 'c');
console.log(-0 + 0, 0 * -1, -0 * -0, Math.round(-0.4), Math.ceil(-0.5), Math.trunc(-0.9), -0 / 1);
console.log(1 / -0, 1 / (0 * -1), Object.is(-0, 0), Object.is(-0, -0), -0 === 0);
console.log(Math.min(0, -0), Math.max(-0, 0), Math.sign(-0), Math.abs(-0), Math.floor(-0));
const arr = [-0];
console.log(arr[0], arr.indexOf(0), arr.includes(0), String(arr[0]));
console.log(`${-0}`, -0, [-0].toString());
console.log(5e-324, -5e-324, 1.7976931348623157e308);
console.log([1.5, 2.25, NaN, -Infinity]);
console.log(Number.MAX_SAFE_INTEGER, Number.MIN_SAFE_INTEGER, Number.EPSILON);
