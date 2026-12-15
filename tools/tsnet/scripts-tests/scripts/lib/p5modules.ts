// Pure part of phase5_modules.ts: dynamic import() of a script module (a promise of its namespace object), a module
// namespace used as a value, re-exported object constants, object rest keeping methods.
import * as mod from './p5mod.ts';
import { withoutDamage } from './p5mod.ts';
import { Img } from './p5img_a.ts';
import { Img as ImgB, makeImg } from './p5img_b.ts';

export async function moduleLines(): Promise<string[]> {
  const out: string[] = [];
  const ns = mod as unknown as Record<string, unknown>;
  out.push('keys ' + Object.keys(ns).join(','), 'LOGO ' + JSON.stringify(ns['LOGO']), mod.LOGO.maker);
  const r = withoutDamage({ id: 'NET.00', order: 2, damaged: 7, generate: n => [n, n * 2] });
  out.push(`rest ${Object.keys(r).join(',')} -> ${r.generate(3).join(',')}`);
  out.push(`classes ${new Img().describe()} ${new ImgB().describe()} ${makeImg().describe()} ${makeImg() instanceof ImgB} ${(new Img(3) as unknown) instanceof ImgB}`);
  const before = 'before import resolves';
  const p = import('./p5mod_index.ts');
  out.push(before);
  const m = await p;
  out.push(`import ${m.LOGO.tagline} | ${m.describe()} | ${m.EXTRA}`);
  const again = await import('./p5mod_index.ts');
  out.push(`same namespace ${again === m}`);
  return out;
}
