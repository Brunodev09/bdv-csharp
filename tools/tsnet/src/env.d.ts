// Minimal Node typings for type-checking the compiler (no @types/node is vendored).
declare var process: { argv: string[]; exit(code?: number): never; cwd(): string; env: Record<string, string | undefined>; stdout: { write(s: string): void }; hrtime: { bigint(): bigint } };
declare var console: { log(...a: any[]): void; error(...a: any[]): void; warn(...a: any[]): void };
declare module 'node:fs' { const fs: any; export default fs; }
declare module 'node:path' { const path: any; export default path; }
declare module 'node:url' { export function fileURLToPath(u: string | URL): string; export function pathToFileURL(p: string): URL; }
declare module 'node:child_process' { const cp: any; export default cp; export function spawnSync(...a: any[]): any; export function execFileSync(...a: any[]): any; }
declare class URL { constructor(u: string, base?: string); href: string; }
