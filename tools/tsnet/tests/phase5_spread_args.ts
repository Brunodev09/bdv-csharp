// tsnet phase 5: spreads of unknown length into non-rest parameters (`h(sel, ...kids, last)` with `h(sel, props?,
// ...kids)`), spreads into function values (`at(...xyL(px, py), 4)`, `rock(...p)`), missing positions → defaults.
function h(sel: string, props?: { a: number } | string, ...kids: string[]) { return sel + ':' + JSON.stringify(props) + ':' + kids.join(','); }
const arr = ['x', 'y', 'z'];
console.log(h('d', ...arr, 'w'), h('e', ...([] as string[])), h('f', 'p', ...arr.slice(1)));
function three(a: number, b = 10, c?: number) { return a + b + (c ?? 100); }
const nums = [1, 2];
console.log(three(...(nums as [number, number])), three(...([5] as number[]) as [number]), three(...[1, 2, 3] as [number, number, number]));
const xyL = (px: number, py: number): [number, number] => [px * 2, py * 2];
const at = (x: number, y: number, c = 1) => ({ x: x + c, y });
console.log(JSON.stringify(at(...xyL(3, 4))), JSON.stringify(at(...xyL(1, 1), 5)));
const pts: [number, number][] = [[1, 2], [3, 4]];
const rock = (px: number, py: number) => px * 10 + py;
console.log(pts.map(p => rock(...p)).join(','));
const many = (...xs: number[]) => xs.reduce((s, x) => s + x, 0);
const pre = (a: number, ...rest: number[]) => a * 1000 + many(...rest);
console.log(pre(...[1, 2, 3, 4]), many(...new Set([7, 8])));
const fs: ((a: string, b?: string) => string)[] = [(a, b) => a + '/' + b];
console.log(fs[0](...['q'] as [string]), fs[0](...(['m', 'n'] as [string, string])));
