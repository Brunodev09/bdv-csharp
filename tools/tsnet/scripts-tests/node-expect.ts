// Expected output of the phase-5 tests whose logic is pure TypeScript (scripts/lib/p5*.ts), computed by Node:
//   node --import ../node/register.mjs node-expect.ts
// Each test's `/* expected: … */` block must equal these lines (the engine run must agree with Node).
import { generatorLines } from './scripts/lib/p5gen.ts';
import { moduleLines } from './scripts/lib/p5modules.ts';
for (const l of generatorLines()) console.log('[generators] ' + l);
for (const l of await moduleLines()) console.log('[modules] ' + l);
