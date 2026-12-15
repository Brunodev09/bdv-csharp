// const enums (inlined), enum members referencing others, enum used as array index & Record key
const enum Tile { Empty, Wall, Water = 5, Lava }
const enum Key { Up = 'ArrowUp', Down = 'ArrowDown' }
const map: Tile[] = [Tile.Empty, Tile.Wall, Tile.Water, Tile.Lava, Tile.Empty];
console.log(map.join(), map.filter(t => t !== Tile.Empty).length, Tile.Lava - Tile.Water, Key.Up, Key.Down.length);
const cost: Record<number, number> = { [Tile.Empty]: 1, [Tile.Wall]: Infinity, [Tile.Water]: 3, [Tile.Lava]: 10 };
console.log(map.map(t => cost[t]).join(), map.reduce((s, t) => s + (Number.isFinite(cost[t]) ? cost[t] : 0), 0));
const glyph = ['.', '#', '?', '?', '?', '~', '^'];
console.log(map.map(t => glyph[t]).join(''));
enum Size { S = 1, M = S * 2, L = M * 2, XL = L + S }
console.log(Size.S, Size.M, Size.L, Size.XL, Size[4], Size[5]);
enum Weekday { Mon = 1, Tue, Wed, Thu, Fri, Sat, Sun }
const isWeekend = (d: Weekday) => d >= Weekday.Sat;
console.log([1, 2, 3, 4, 5, 6, 7].map(d => `${Weekday[d]}:${isWeekend(d) ? 'W' : 'w'}`).join(' '));
console.log(Object.keys(Weekday).filter(k => isNaN(Number(k))).join(), Object.keys(Weekday).filter(k => !isNaN(Number(k))).join());
