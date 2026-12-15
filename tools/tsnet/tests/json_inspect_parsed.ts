// console.log of JSON.parse results (inspect formatting of plain data: depth, long arrays, quotes)
const a = JSON.parse('[1,2,3,4,5,6,7,8,9,10,11,12,13,14,15,16,17,18,19,20,21,22,23,24,25,26,27]');
console.log(a);
const b = JSON.parse('{"name":"it\'s","q":"say \\"hi\\"","both":"it\'s \\"x\\"","nl":"a\\nb","k-ebab":1,"_ok":2,"9lives":3}');
console.log(b);
const c = JSON.parse('{"l1":{"l2":{"l3":{"l4":{"l5":1}}},"arr":[[1,[2,[3,[4]]]]]}}');
console.log(c);
const d = JSON.parse('[{"id":1,"tags":["a","b"]},{"id":2,"tags":[]},{"id":3,"tags":["c"]}]');
console.log(d);
const e = JSON.parse('{"matrix":[[1,0,0],[0,1,0],[0,0,1]],"empty":{},"nil":null,"f":1.5e-10}');
console.log(e);
const f = JSON.parse('["aaaaaaaaaaaaaaaaaaaa","bbbbbbbbbbbbbbbbbbbb","cccccccccccccccccccc","dddddddddddddddddddd"]');
console.log(f);
const g = JSON.parse('{"text":"' + 'x'.repeat(100) + '"}');
console.log(g);
