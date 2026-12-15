// arrays as stacks/queues/deques: push/pop/shift/unshift heavy use, circular buffer, undo/redo stacks
const undo: string[] = [], redo: string[] = [];
let doc = '';
const apply = (op: string) => { undo.push(doc); redo.length = 0; doc += op; };
const doUndo = () => { if (undo.length) { redo.push(doc); doc = undo.pop()!; } };
const doRedo = () => { if (redo.length) { undo.push(doc); doc = redo.pop()!; } };
apply('a'); apply('b'); apply('c'); doUndo(); doUndo(); doRedo(); apply('d'); doRedo(); doUndo();
console.log(doc, undo.length, redo.length, JSON.stringify(undo));
const dq: number[] = [];
for (let i = 0; i < 6; i++) { if (i % 2) dq.push(i); else dq.unshift(i); }
console.log(dq.join(), dq.shift(), dq.pop(), dq.join());
const tokens = '3 4 2 * 1 5 - 2 3 ^ ^ / +'.split(' ');
const prec: Record<string, number> = { '+': 1, '-': 1, '*': 2, '/': 2, '^': 3 };
const out: string[] = [], ops: string[] = [];
for (const t of '3 + 4 * 2 / ( 1 - 5 ) ^ 2 ^ 3'.split(' ')) {
  if (/\d/.test(t)) out.push(t);
  else if (t === '(') ops.push(t);
  else if (t === ')') { while (ops.length && ops[ops.length - 1] !== '(') out.push(ops.pop()!); ops.pop(); }
  else { while (ops.length && ops[ops.length - 1] !== '(' && (prec[ops[ops.length - 1]] > prec[t] || (prec[ops[ops.length - 1]] === prec[t] && t !== '^'))) out.push(ops.pop()!); ops.push(t); }
}
while (ops.length) out.push(ops.pop()!);
console.log(out.join(' '), out.join(' ') === tokens.join(' '));
const st: number[] = [];
for (const t of out) { if (/\d/.test(t)) st.push(+t); else { const b = st.pop()!, a = st.pop()!; st.push(t === '+' ? a + b : t === '-' ? a - b : t === '*' ? a * b : t === '/' ? a / b : a ** b); } }
console.log(st[0], st.length);
const ring = new Array<number>(4).fill(-1);
let head = 0, size = 0;
for (let i = 1; i <= 10; i++) { ring[(head + size) % 4] = i; if (size < 4) size++; else head = (head + 1) % 4; }
console.log(Array.from({ length: size }, (_, i) => ring[(head + i) % 4]).join(), ring.join());
