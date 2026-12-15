// color math: hex parse/format, lerp with rounding, clamp, HSL->RGB conversion, luminance, blending
const hex = (r: number, g: number, b: number) => '#' + [r, g, b].map(c => Math.max(0, Math.min(255, Math.round(c))).toString(16).padStart(2, '0')).join('');
const parse = (h: string) => { const n = parseInt(h.slice(1), 16); return [(n >> 16) & 255, (n >> 8) & 255, n & 255]; };
const lerp = (a: number[], b: number[], t: number) => a.map((x, i) => x + (b[i] - x) * t);
const red = parse('#ff0000'), blue = parse('#0000ff'), teal = parse('#1fa2b3');
console.log(JSON.stringify([red, blue, teal]), [0, 0.25, 0.5, 0.75, 1].map(t => hex(...(lerp(red, blue, t) as [number, number, number]))).join(' '));
function hsl(h: number, s: number, l: number): [number, number, number] {
  const k = (n: number) => (n + h / 30) % 12, a = s * Math.min(l, 1 - l);
  const f = (n: number) => l - a * Math.max(-1, Math.min(k(n) - 3, Math.min(9 - k(n), 1)));
  return [f(0) * 255, f(8) * 255, f(4) * 255];
}
console.log([0, 60, 120, 180, 240, 300, 359].map(h => hex(...hsl(h, 1, 0.5))).join(' '), hex(...hsl(210, 0.5, 0.25)), hex(...hsl(30, 0.2, 0.9)));
const lum = ([r, g, b]: number[]) => { const c = [r, g, b].map(v => { v /= 255; return v <= 0.03928 ? v / 12.92 : ((v + 0.055) / 1.055) ** 2.4; }); return 0.2126 * c[0] + 0.7152 * c[1] + 0.0722 * c[2]; };
const contrast = (a: number[], b: number[]) => { const [x, y] = [lum(a), lum(b)].sort((p, q) => q - p); return (x + 0.05) / (y + 0.05); };
console.log(lum(teal).toFixed(6), contrast(parse('#ffffff'), parse('#000000')).toFixed(3), contrast(teal, parse('#ffffff')).toFixed(3));
const blend = (fg: number[], bg: number[], alpha: number) => fg.map((c, i) => c * alpha + bg[i] * (1 - alpha));
console.log(hex(...(blend(red, teal, 0.3) as [number, number, number])), blend(red, teal, 0.3).map(v => v.toFixed(2)).join(','), hex(300, -20, 127.5), hex(0.49, 0.5, 254.5));
