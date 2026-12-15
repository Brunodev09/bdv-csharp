// worker for the fixture: doubles numbers, throws on negative ones (the page's worker.onerror gets an ErrorEvent)
const scope = self as unknown as { postMessage(m: unknown): void; onmessage: ((e: MessageEvent<number>) => void) | null };
scope.onmessage = e => {
  if (e.data < 0) throw new Error('boom ' + e.data);
  scope.postMessage(e.data * 2);
};
