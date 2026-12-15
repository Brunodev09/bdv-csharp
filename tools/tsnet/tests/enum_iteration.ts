// generic helpers over enums: values of numeric vs string enums, next/prev cycling, random-like pick by index
enum Season { Spring, Summer, Autumn, Winter }
enum Biome { Forest = 'forest', Desert = 'desert', Tundra = 'tundra' }
const numericValues = <E extends Record<string, string | number>>(e: E) => Object.values(e).filter((v): v is number => typeof v === 'number');

const seasons = numericValues(Season);
const next = (s: Season) => seasons[(seasons.indexOf(s) + 1) % seasons.length] as Season;
const prev = (s: Season) => seasons[(seasons.indexOf(s) + seasons.length - 1) % seasons.length] as Season;
console.log(seasons.join(), seasons.map(s => Season[s]).join(), Season[next(Season.Winter)], Season[prev(Season.Spring)]);
let cur = Season.Autumn;
const path: string[] = [];
for (let i = 0; i < 6; i++) { path.push(Season[cur]); cur = next(cur); }
console.log(path.join('>'));
const biomes = Object.values(Biome) as Biome[];
console.log(biomes.join(), biomes.map((b, i) => `${i}:${b}`).join(' '), Object.keys(Biome).join());
const table: Record<Biome, number[]> = { [Biome.Forest]: [10, 20, 15, 5], [Biome.Desert]: [30, 45, 30, 20], [Biome.Tundra]: [-10, 5, -5, -30] };
for (const b of biomes) console.log(b, seasons.map(s => table[b][s]).join('/'), Math.max(...seasons.map(s => table[b][s])));
