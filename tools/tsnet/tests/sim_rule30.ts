// 1D cellular automata (rules 30, 90, 110) with wraparound, printing rows and center column bits
function run(rule: number, width: number, steps: number) {
  let cells = new Array<number>(width).fill(0);
  cells[width >> 1] = 1;
  const rows: string[] = [];
  let center = '';
  for (let s = 0; s < steps; s++) {
    rows.push(cells.map(c => (c ? '█' : ' ')).join('').replace(/ +$/, ''));
    center += cells[width >> 1];
    cells = cells.map((_, i) => (rule >> ((cells[(i - 1 + width) % width] << 2) | (cells[i] << 1) | cells[(i + 1) % width])) & 1);
  }
  return { rows, center, ones: cells.reduce((a, b) => a + b, 0) };
}
for (const rule of [30, 90, 110]) {
  const r = run(rule, 31, 16);
  console.log(`rule ${rule}: center=${r.center} ones=${r.ones} centerInt=${parseInt(r.center, 2)}`);
  console.log(r.rows.join('\n'));
}
