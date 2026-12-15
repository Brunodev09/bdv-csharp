// expect-error: (running source text at run time) is not supported
// running JS source text at run time would need a JS interpreter in the game: tsnet compiles
// ahead of time, so code built from strings is refused
const src = '1 + 2';
console.log(eval(src));
