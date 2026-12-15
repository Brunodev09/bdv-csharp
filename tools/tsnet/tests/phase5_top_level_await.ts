// top-level await: a module that awaits at top level (and the modules importing it) finish evaluating later; modules
// that do not depend on it run in the meantime, like ES module evaluation
import { config, loadedAt } from './phase5_top_level_await/config';
import { counter } from './phase5_top_level_await/plain';
console.log('main runs after config', config.name, loadedAt, counter);
const extra = await Promise.resolve(7);
console.log('main resumed', extra);
for await (const v of [Promise.resolve('a'), 'b']) console.log('for await at top level', v);
const mod = await import('./phase5_top_level_await/lazy');
console.log('dynamic import of a module with top-level await', mod.lazyValue);
setTimeout(() => console.log('timer after everything'), 0);
