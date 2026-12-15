// string enums, mixed usage, enums as keys, iteration over Object.keys/values
enum Color { Red = 'RED', Green = 'GREEN', Blue = 'blue' }
enum Mixed { No = 0, Yes = 'YES' }
console.log(Color.Red, Color.Blue, `${Color.Green}`, Color.Red === 'RED', Object.keys(Color).join(), Object.values(Color).join());
console.log(Mixed.No, Mixed.Yes, Object.keys(Mixed).join(), Object.values(Mixed).join(), JSON.stringify(Mixed));
const price: Record<Color, number> = { [Color.Red]: 1, [Color.Green]: 2, [Color.Blue]: 3 };
console.log(JSON.stringify(price), price[Color.Blue], Object.entries(price).map(([k, v]) => k + v).join());
function parse(s: string): Color | undefined { return (Object.values(Color) as string[]).includes(s) ? (s as Color) : undefined; }
console.log(parse('RED'), parse('red'), parse('blue'), parse('Blue'));
const key = Object.keys(Color).find(k => Color[k as keyof typeof Color] === 'GREEN');
console.log(key, Color[key as keyof typeof Color]);
const palette = [Color.Blue, Color.Red, Color.Green, Color.Red];
console.log(palette.sort().join(), palette.map(c => c.toLowerCase()).join(), new Set(palette).size);
console.log(JSON.stringify({ c: Color.Red, list: [Color.Blue] }), JSON.stringify(Color));
