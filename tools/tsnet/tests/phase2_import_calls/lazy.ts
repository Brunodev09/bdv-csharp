import { base } from './dep';
console.log('lazy (calls) evaluated');
export let counter = 1;
export function bump() { counter++; }
export function value() { return base() + counter; }
