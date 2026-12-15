console.log('lazy starts');
await new Promise<void>(r => setTimeout(r, 1));
export const lazyValue = 'lazy-ready';
console.log('lazy done');
