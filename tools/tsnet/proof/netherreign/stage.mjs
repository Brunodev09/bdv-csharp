#!/usr/bin/env node
// Stage Netherreign's simulation for a headless build: copy the simulation sources (types, data, core, game kernel,
// sim/{life,social,powers,beasts}, world generation, village planner) unchanged, and replace the rendering modules
// they reach with headless versions built from the SAME source declarations (footprint tables, randomAppearance,
// beastVariantFor, …) extracted from the original files. `three` becomes ./shims/three.ts (Color math only).
//   node stage.mjs [netherreign/src] [outDir]
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { createRequire } from 'node:module';
const here = path.dirname(fileURLToPath(import.meta.url));
const ts = createRequire(import.meta.url)('../../node_modules/typescript');
const SRC = path.resolve(process.argv[2] ?? process.env.NETHERREIGN_SRC ?? path.join(process.env.HOME, 'Desktop/Work/bdv-architect/netherreign/src'));
const OUT = path.resolve(process.argv[3] ?? path.join(here, '../../.cache/netherreign'));
const dst = path.join(OUT, 'src');
fs.rmSync(OUT, { recursive: true, force: true });
fs.mkdirSync(dst, { recursive: true });

// modules replaced by headless versions (relative to src, without .ts)
const REPLACED = new Set(['models/village/index', 'models/village/furniture', 'models/landmarks/index', 'models/demonic/index', 'models/characters/index', 'models/beasts/index', 'world/index']);
const ENTRIES = ['game/gen.ts', 'game/sim.ts', 'game/corepowers.ts', 'game/fire.ts', 'game/entities.ts', 'game/world.ts', 'sim/life/index.ts', 'sim/social/index.ts', 'sim/powers/index.ts', 'sim/beasts/index.ts', 'types.ts'];

const copied = new Set();
function resolveRel(from, spec) {
  let p = path.resolve(path.dirname(from), spec);
  if (fs.existsSync(p + '.ts')) return p + '.ts';
  if (fs.existsSync(path.join(p, 'index.ts'))) return path.join(p, 'index.ts');
  return null;
}
function rel(f) { return path.relative(SRC, f).replace(/\\/g, '/'); }
function copy(f) {
  const r = rel(f).replace(/\.ts$/, '');
  if (copied.has(r)) return;
  copied.add(r);
  if (REPLACED.has(r)) return;
  let text = fs.readFileSync(f, 'utf8');
  // runtime (non type-only) imports to follow
  const js = ts.transpileModule(text, { compilerOptions: { target: 99, module: 99 }, fileName: f }).outputText;
  for (const m of js.matchAll(/^(?:import|export)[^'"\n]*from\s+['"]([^'"]+)['"]|^import\s+['"]([^'"]+)['"]/gm)) {
    const spec = m[1] ?? m[2];
    if (!spec.startsWith('.')) { if (spec !== 'three') throw new Error(`${r}: unexpected runtime import '${spec}'`); continue; }
    const t = resolveRel(f, spec);
    if (t) copy(t);
  }
  text = rewriteThree(text, r);
  write(r + '.ts', text);
}
function rewriteThree(text, r) {
  const depth = r.split('/').length - 1;
  const shim = (depth ? '../'.repeat(depth) : './') + 'shims/three';
  return text.replace(/from\s+['"]three['"]/g, `from '${shim}'`);
}
function write(relPath, text) {
  const p = path.join(dst, relPath);
  fs.mkdirSync(path.dirname(p), { recursive: true });
  fs.writeFileSync(p, text);
}

/** Text of the named top-level declarations of a source file (with their leading comments). */
function extract(relFile, names) {
  const f = path.join(SRC, relFile);
  const text = fs.readFileSync(f, 'utf8');
  const sf = ts.createSourceFile(f, text, ts.ScriptTarget.ES2022, true);
  const out = [];
  const want = new Set(names);
  for (const st of sf.statements) {
    let n = [];
    if (ts.isVariableStatement(st)) n = st.declarationList.declarations.map(d => d.name.getText(sf));
    else if ((ts.isFunctionDeclaration(st) || ts.isClassDeclaration(st) || ts.isInterfaceDeclaration(st) || ts.isTypeAliasDeclaration(st) || ts.isEnumDeclaration(st)) && st.name) n = [st.name.text];
    if (n.some(x => want.has(x))) { out.push(st.getFullText(sf).replace(/^\n+/, '')); n.forEach(x => want.delete(x)); }
  }
  if (want.size) throw new Error(`${relFile}: declarations not found: ${[...want].join(', ')}`);
  return out.join('\n');
}
/** The file's import declarations of types (rewritten for the headless tree). */
function typeImports(relFile) {
  const f = path.join(SRC, relFile);
  const text = fs.readFileSync(f, 'utf8');
  const sf = ts.createSourceFile(f, text, ts.ScriptTarget.ES2022, true);
  return sf.statements.filter(s => ts.isImportDeclaration(s) && s.importClause?.isTypeOnly && /\/types['"]$/.test(s.moduleSpecifier.getText(sf))).map(s => s.getText(sf)).join('\n');
}

for (const e of ENTRIES) copy(path.join(SRC, e));

const banner = (from) => `// HEADLESS (tsnet proof): built by tools/tsnet/proof/netherreign/stage.mjs from ${from}.\n// Only the simulation-side pure functions/tables are kept, extracted verbatim; rendering lives in phase 2.\n`;

write('models/village/furniture.ts', banner('models/village/furniture.ts') + typeImports('models/village/furniture.ts') + '\n' +
  extract('models/village/furniture.ts', ['FURN_SIZE', 'furnitureSize']) + '\n');
write('models/village/index.ts', banner('models/village/index.ts') + `import type { Race, VillageStructureKind, BiomeId } from '../../types';
import { planBuilding as planB, footprint as fpB } from './blueprints';
import { planVillage as planV } from './planner';
import { furnitureSize } from './furniture';

export const village = {
  planBuilding: (kind: VillageStructureKind, race: Race, w: number, h: number, doorSide: 0 | 1 | 2 | 3, seed: number, biome?: BiomeId) => planB(kind, race, w, h, doorSide, seed, biome),
  footprint: (kind: VillageStructureKind, race: Race) => fpB(kind, race),
  planVillage: planV,
  furnitureSize,
};
`);
write('models/landmarks/index.ts', banner('models/landmarks/index.ts') + typeImports('models/landmarks/index.ts') + '\n' +
  extract('models/landmarks/index.ts', ['LANDMARK_FOOTPRINT', 'caveFacing']) + `
export const landmarks = {
  footprint(kind: LandmarkKind) { const [w, h] = LANDMARK_FOOTPRINT[kind] ?? [4, 4]; return { w, h }; },
};
`);
write('models/demonic/index.ts', banner('models/demonic/index.ts + models/demonic/structures/index.ts') + typeImports('models/demonic/index.ts') + '\n' +
  extract('models/demonic/structures/index.ts', ['FOOTPRINT']) + `
export const demonic = {
  footprint(kind: DemonStructureKind) { const [w, h] = FOOTPRINT[kind]; return { w, h }; },
};
`);
write('models/characters/palette.ts', banner('models/characters/palette.ts') + `import * as THREE from '../../shims/three';\n` + typeImports('models/characters/palette.ts') + '\n' +
  extract('models/characters/palette.ts', ['SKIN', 'HAIR', 'EYES', 'CLOTH', 'LEATHER', 'PANTS', 'weighted', 'jitter', 'randomAppearance']) + '\n');
write('models/characters/index.ts', banner('models/characters/index.ts') + `import type { Race, Gender, ClassId, Appearance } from '../../types';
import { randomAppearance } from './palette';

export const characters = {
  randomAppearance(rng: () => number, race: Race, gender: Gender, classId: ClassId, age?: number): Appearance {
    return randomAppearance(rng, race, gender, classId, age);
  },
};
`);
write('models/beasts/index.ts', banner('models/beasts/index.ts') + typeImports('models/beasts/index.ts') + '\n' +
  extract('models/beasts/index.ts', ['BIOME_VARIANTS', 'beastVariantFor']) + '\n');
write('world/index.ts', banner('world/index.ts') + `import { generateWorld } from './gen/generate';\n\nexport const terrain = { generate: generateWorld };\nexport { generateWorld };\n`);
// copy the rest of the replaced modules' runtime deps (blueprints, planner, world/gen …)
for (const f of ['models/village/blueprints.ts', 'models/village/planner.ts', 'world/gen/generate.ts']) copy(path.join(SRC, f));

fs.mkdirSync(path.join(dst, 'shims'), { recursive: true });
fs.copyFileSync(path.join(here, 'three.ts'), path.join(dst, 'shims/three.ts'));
fs.copyFileSync(path.join(here, 'driver.ts'), path.join(dst, 'driver.ts'));
fs.writeFileSync(path.join(OUT, 'tsconfig.json'), JSON.stringify({
  compilerOptions: { target: 'ES2022', module: 'ESNext', moduleResolution: 'bundler', lib: ['ES2023', 'DOM'], strict: true, noEmit: true, skipLibCheck: true, isolatedModules: true, moduleDetection: 'force', types: [] },
  include: ['src'],
}, null, 2));
const n = fs.readdirSync(dst, { recursive: true }).filter(f => String(f).endsWith('.ts')).length;
console.log(`staged ${n} files (${copied.size} reached) → ${dst}`);
