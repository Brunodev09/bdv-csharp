// graceful gaps (docs/TSNET.md §12): the TypeError of a missing method names the callee the way V8 prints it
declare global {
  interface Array<T> { nope(): void }
}
class Box {
  items = [1, 2];
  grid = [[1], [2]];
  run() { this.items.nope(); }
  cell() { this.grid[1].nope(); }
}
const make = () => [3, 4];
const b = new Box();
const lists: Record<string, number[]> = { a: [1] };
const cases: [string, () => void][] = [
  ['member of this', () => b.run()],
  ['element', () => b.cell()],
  ['call result', () => make().nope()],
  ['string key', () => lists['a'].nope()],
  ['local', () => { const local = [5]; local.nope(); }],
];
for (const [label, f] of cases) {
  try { f(); console.log(label, 'no error'); } catch (e) { console.log(label, (e as Error).name, (e as Error).message); }
}
export {};
