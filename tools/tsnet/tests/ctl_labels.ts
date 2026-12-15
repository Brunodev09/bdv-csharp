// labeled break/continue on nested loops, labeled blocks
const out: string[] = [];
outer: for (let i = 0; i < 4; i++) {
  for (let j = 0; j < 4; j++) {
    if (j === 2) continue outer;
    if (i === 3) break outer;
    out.push(`${i}${j}`);
  }
}
console.log(out.join(' '));
let found = '';
search: for (const row of [[1, 2], [3, 4], [5, 6]]) for (const v of row) if (v * v > 10) { found = `first square>10: ${v}`; break search; }
console.log(found);
let count = 0;
a: while (true) { b: do { count++; if (count % 3 === 0) continue a; if (count > 10) break a; } while (count < 100); }
console.log(count);
block: { console.log('in block'); if (count > 0) break block; console.log('never'); }
const grid = ['..#.', '....', '.#..'];
let free = 0;
rows: for (let y = 0; y < grid.length; y++) {
  cols: for (let x = 0; x < grid[y].length; x++) {
    if (grid[y][x] === '#') { if (y === 2) break rows; continue cols; }
    free++;
  }
}
console.log('free', free);
const pairs: string[] = [];
loop1: for (let i = 1; i <= 3; i++) {
  loop2: for (let j = 1; j <= 3; j++) {
    for (let k = 1; k <= 3; k++) {
      if (k === 2) continue loop2;
      if (j === 3) continue loop1;
      if (i === 3) break loop1;
      pairs.push(`${i}${j}${k}`);
    }
  }
}
console.log(pairs.join(' '));
