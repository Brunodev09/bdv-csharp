// tsnet web fixture — graceful engine gaps (docs/TSNET.md §12). The page uses web APIs and built-ins the engine / runtime
// lacks; tsnet compiles each to a dynamic path with JS semantics (warnings, not errors), and the run-time console logs every
// site once, with its hit count. tools/check_tsnet_web.cs part 9 checks the compile report, this log and the run-time report;
// the editor gate opens it with --editor (Console → Gaps).
declare global {
  interface String { shout(): string }   // a method no runtime has (a built-in gap: TypeError when called, like Node / Chrome)
}

const app = document.getElementById('app')!;
const line = (s: string) => { console.log(s); const d = document.createElement('div'); d.textContent = s; app.appendChild(d); };
const msg = (e: unknown) => `${e instanceof TypeError ? 'TypeError' : 'other'}: ${(e as Error).message}`;

// 1. a DOM method the engine lacks: the call throws JS's TypeError only when it runs
try { navigator.vibrate(30); line('vibrate called'); } catch (e) { line(`vibrate ${msg(e)}`); }
// feature detection reads undefined (no throw)
line(`detect ${typeof navigator.vibrate}`);
// 2. a DOM property the engine lacks: undefined
line(`webdriver ${navigator.webdriver}`);
// 3. a member of window the engine lacks
line(`speech ${typeof window.speechSynthesis}`);
// 4. a conversion tsnet cannot make statically: a number where the canvas takes a colour (WebIDL makes it the string
// "3359829", an invalid colour, which the canvas ignores)
const ctx = document.createElement('canvas').getContext('2d')!;
// @ts-expect-error — what a game with type errors does (Vite never type-checks)
ctx.fillStyle = 0x334455;
line(`fillStyle ${ctx.fillStyle}`);
// 5. a built-in method the runtime lacks
const s = 'abc';
try { line(`shout ${s.shout()}`); } catch (e) { line(`shout ${msg(e)}`); }
// 6. the same site many times: logged once, its hits counted
let n = 0;
for (let i = 0; i < 5; i++) { try { navigator.vibrate(i); } catch { n++; } }
line(`loop ${n}`);
// 7. uncaught errors and console.error / warn go to the same run-time console
console.warn('fixture warning');
console.error('fixture error');
setTimeout(() => { navigator.vibrate(1); }, 0);   // uncaught in a task: reported, the page keeps running
setTimeout(() => line('after uncaught'), 0);

export {};
