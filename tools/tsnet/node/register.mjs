// Run TypeScript in Node exactly as tsnet's differential tests need it: extensionless relative imports resolve to
// .ts / index.ts, and every .ts file is transpiled with the TypeScript compiler (ES2022, ESM, define class fields).
//   node --import ./tools/tsnet/node/register.mjs program.ts
import { registerHooks } from 'node:module';
import fs from 'node:fs';
import { fileURLToPath, pathToFileURL } from 'node:url';
import { createRequire } from 'node:module';
const require = createRequire(import.meta.url);
const ts = require('../node_modules/typescript');

registerHooks({
  resolve(specifier, context, next) {
    if ((specifier.startsWith('./') || specifier.startsWith('../')) && context.parentURL && context.parentURL.startsWith('file:')) {
      if (!/\.(m?js|cjs|json|ts)$/.test(specifier)) {
        const base = new URL(specifier, context.parentURL);
        for (const ext of ['.ts', '/index.ts']) {
          const u = new URL(base.href + ext);
          if (fs.existsSync(fileURLToPath(u))) return { url: u.href, format: 'module', shortCircuit: true };
        }
      }
    }
    return next(specifier, context);
  },
  load(url, context, next) {
    if (url.startsWith('file:') && url.endsWith('.ts')) {
      const file = fileURLToPath(url);
      const src = fs.readFileSync(file, 'utf8');
      const out = ts.transpileModule(src, {
        compilerOptions: { target: ts.ScriptTarget.ES2022, module: ts.ModuleKind.ESNext, useDefineForClassFields: true, sourceMap: false },
        fileName: file,
      });
      return { format: 'module', source: out.outputText, shortCircuit: true };
    }
    return next(url, context);
  },
});
