// Output helper of the phase-5 tests: every line is prefixed with the test's name, so the gate can compare each test's
// lines with the expected block at the end of its file.
export function out(test: string, ...parts: unknown[]): void {
  console.log(`[${test}] ` + parts.map(p => typeof p === 'number' ? fmt(p) : String(p)).join(' '));
}
/** Numbers rounded to 4 decimals (float precision differs from double). */
export function fmt(n: number): string { return String(Math.round(n * 10000) / 10000); }
