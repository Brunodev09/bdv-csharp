// integer overflow and precision around 2^53, large ints
const big = 2 ** 53;
console.log(big, big + 1, big + 2, big + 3, big - 1, big + 1 === big, Number.isSafeInteger(big - 1), Number.isSafeInteger(big));
console.log(9007199254740993, 9007199254740995, 18014398509481985, 2 ** 64, 2 ** 64 + 1, 2 ** 70, 2 ** 1023 * 2, 2 ** 1024);
let f = 1;
for (let i = 1; i <= 25; i++) { f *= i; if (i % 5 === 0 || i > 17) console.log(i, f, String(f), f.toFixed(0)); }
let fib = [0, 1];
for (let i = 2; i < 90; i++) fib.push(fib[i - 1] + fib[i - 2]);
console.log(fib[70], fib[78], fib[79], fib[80], fib[85], fib[89]);
console.log(0x7fffffff + 1, 0xffffffff + 1, -0x80000000 - 1, 2147483647 * 2, 4294967295 * 4294967295);
console.log(123456789 * 987654321, 1e16 + 1, 1e16 + 2, 12345678901234567890, 0.1 + 0.7, 1.1 + 2.2, 3 * 0.1);
let sum = 0;
for (let i = 0; i < 1000; i++) sum += 0.001;
console.log(sum, sum.toFixed(10), Math.round(sum));
console.log(Number.MAX_VALUE + 1e292, Number.MAX_VALUE * 1.0000000000000002, Number.MIN_VALUE / 2, -Number.MIN_VALUE / 2);
let i32 = 2147483647; i32++; console.log(i32); let u = 0; u--; console.log(u, u >>> 0);
