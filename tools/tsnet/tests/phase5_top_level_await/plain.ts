console.log('plain module evaluates without waiting');
export let counter = 1;
queueMicrotask(() => { counter++; console.log('plain microtask', counter); });
