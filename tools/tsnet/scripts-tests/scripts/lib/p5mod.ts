// Module of phase5_modules.ts: object constants used only as `X.member` (tsnet compiles those to static classes unless
// the module's namespace is a value), functions, a literal type with a method.
export const LOGO = { tagline: 'TESSELLATED PROCESSING SYSTEM', maker: 'CORVANE' };
export const TABLE = { a: 1, b: 2 };
export function describe(): string { return `p5mod ${TABLE.a + TABLE.b}`; }
export interface Def { id: string; order: number; generate(n: number): number[] }
/** `const { damaged, ...rest } = d`: the rest keeps the literal's method (LATTICE-12's net puzzles). */
export function withoutDamage(d: Def & { damaged: number }): Def { const { damaged, ...rest } = d; return rest; }
