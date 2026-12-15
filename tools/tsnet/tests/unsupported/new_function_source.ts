// expect-error: built from source text at run time) is not supported
// a function built from source text needs a JS interpreter in the game: tsnet compiles ahead of time
const add = new Function('a', 'b', 'return a + b');
console.log(add(1, 2));
