import data from './data.json';
export function lazyValue() { return `${data.items[0].name}+${data.items.length}`; }
