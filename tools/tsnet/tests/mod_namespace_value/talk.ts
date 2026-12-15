export function greet(name: string) { return `hello ${name}`; }
export function shout(name: string, times = 2) { return `${name.toUpperCase()}${'!'.repeat(times)}`; }
export const VERSION = 3;
