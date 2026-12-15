// tsnet phase 3: globalThis as the global object — properties added through casts (`as any`, `as Record`, a shape)
// are one store, read back from anywhere; reads of absent ones are undefined
declare global { var phase3Counter: number | undefined; }
(globalThis as any).game = { name: 'g1', level: 3 };
const rec = globalThis as unknown as Record<string, unknown>;
rec.dbg = { hits: 0 };
(rec.dbg as { hits: number }).hits++;
const g = (globalThis as { game?: { name: string; level: number } }).game;
console.log(g?.name, g?.level, (globalThis as any).dbg.hits, 'dbg' in rec, rec.nothing === undefined);
const ric = (globalThis as { requestIdleCallback?: (cb: () => void) => number }).requestIdleCallback;
console.log(typeof ric === 'function' || ric === undefined);
(globalThis as Record<string, unknown>).later = 41;
function readLater(): number { return ((globalThis as Record<string, unknown>).later as number) + 1; }
console.log(readLater(), typeof (globalThis as any).missing);
delete (globalThis as any).later;
console.log((globalThis as any).later);
export {};
