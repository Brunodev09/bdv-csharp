// tsnet phase 2 (Darker Below's AO baking): a for loop whose incrementor is a comma list runs it on `continue` too
function march(tmax: number, step: number): string {
  let fx = 0, hits = 0, skipped = 0;
  const out: number[] = [];
  for (let t = 0; t < tmax; t += step, fx += 2) {
    if (fx % 3 === 0) { skipped++; continue; }
    if (t > 7) { out.push(t); hits++; }
  }
  return `${hits} ${skipped} ${out.join(',')} fx=${fx}`;
}
console.log(march(10, 1));
console.log(march(5, 0.5));
// labelled continue of an outer loop with a comma incrementor
let s = '';
outer: for (let i = 0, j = 10; i < 4; i++, j--) {
  for (let k = 0; k < 3; k++) {
    if (k === 1 && i % 2 === 0) continue outer;
    s += `${i}${j}${k} `;
  }
}
console.log(s);
