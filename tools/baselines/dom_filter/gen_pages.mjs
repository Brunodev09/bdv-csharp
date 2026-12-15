// Generates the static test pages of the dom-filter gate (sketches/assets/dom/filter/*.html): every SVG filter primitive on
// HTML elements (prims.html), filter regions / units / chains (units.html). Run from the repo root:
//   node tools/baselines/dom_filter/gen_pages.mjs
import fs from 'fs';
import zlib from 'zlib';

const out = 'sketches/assets/dom/filter';
fs.mkdirSync(out, { recursive: true });

function crc32(buf) { let c, crc = 0xffffffff; for (let n = 0; n < buf.length; n++) { c = (crc ^ buf[n]) & 0xff; for (let k = 0; k < 8; k++) c = c & 1 ? 0xedb88320 ^ (c >>> 1) : c >>> 1; crc = (crc >>> 8) ^ c; } return (crc ^ 0xffffffff) >>> 0; }
function chunk(t, d) { const l = Buffer.alloc(4); l.writeUInt32BE(d.length); const td = Buffer.concat([Buffer.from(t), d]); const c = Buffer.alloc(4); c.writeUInt32BE(crc32(td)); return Buffer.concat([l, td, c]); }
function png(w, h, px) {
  const raw = Buffer.alloc((w * 4 + 1) * h);
  for (let y = 0; y < h; y++) { raw[y * (w * 4 + 1)] = 0; for (let x = 0; x < w * 4; x++) raw[y * (w * 4 + 1) + 1 + x] = px[y * w * 4 + x]; }
  const ih = Buffer.alloc(13); ih.writeUInt32BE(w, 0); ih.writeUInt32BE(h, 4); ih[8] = 8; ih[9] = 6;
  return 'data:image/png;base64,' + Buffer.concat([Buffer.from([137, 80, 78, 71, 13, 10, 26, 10]), chunk('IHDR', ih), chunk('IDAT', zlib.deflateSync(raw)), chunk('IEND', Buffer.alloc(0))]).toString('base64');
}
// a 16×12 picture: colour bands, a translucent corner, a dark spot
const pic = (() => {
  const w = 16, h = 12, p = [];
  for (let y = 0; y < h; y++) for (let x = 0; x < w; x++) {
    let r = (x * 16) & 255, g = (y * 21) & 255, b = ((x + y) * 9) & 255, a = 255;
    if (x > 11 && y < 3) a = 90;
    if ((x - 5) ** 2 + (y - 6) ** 2 < 5) { r = 20; g = 10; b = 40; }
    p.push(r, g, b, a);
  }
  return png(w, h, p);
})();
// a displacement map (R = x shift, G = y shift): smooth waves, 32×32
const dmap = (() => {
  const w = 32, p = [];
  for (let y = 0; y < w; y++) for (let x = 0; x < w; x++)
    p.push(Math.round(127.5 + 110 * Math.sin(x / w * Math.PI * 2)), Math.round(127.5 + 110 * Math.cos(y / w * Math.PI * 4)), 128, 255);
  return png(w, w, p);
})();
const svgImg = 'data:image/svg+xml,' + encodeURIComponent('<svg xmlns="http://www.w3.org/2000/svg" width="40" height="30" viewBox="0 0 40 30"><circle cx="20" cy="15" r="12" fill="#2a6"/><rect x="4" y="4" width="10" height="8" fill="#c33"/></svg>');

const css = `
  body { margin: 0; background: #f4f1ea; font: 12px Arial, sans-serif; }
  .grid { position: absolute; left: 10px; top: 10px; display: grid; grid-template-columns: repeat(8, 116px); grid-auto-rows: 96px; gap: 6px; }
  .cell { position: relative; }
  .c { position: absolute; left: 8px; top: 6px; width: 100px; height: 72px; border-radius: 10px;
       background: linear-gradient(135deg, #d8343a 0%, #f2c12e 45%, #2f9e72 100%); }
  .c::before { content: ''; position: absolute; left: 14px; top: 14px; width: 30px; height: 30px; border-radius: 50%; background: #1d2b6b; }
  .c::after { content: ''; position: absolute; right: 10px; bottom: 10px; width: 34px; height: 18px; background: rgba(255, 255, 255, .55); border: 2px solid #222; }
  .c b { position: absolute; left: 52px; top: 10px; font: bold 22px Arial, sans-serif; color: #fff; }
  .lbl { position: absolute; left: 4px; bottom: 0; font: 10px Arial, sans-serif; color: #333; white-space: nowrap; }
`;

// [id, label, filter children, filter attributes]
const cases = [
  ['flood', 'feFlood region', `<feFlood flood-color="#3060c0" flood-opacity=".7" x="20" y="10" width="50" height="40"/>`, 'primitiveUnits="userSpaceOnUse"'],
  ['floodc', 'flood + composite', `<feFlood flood-color="rgb(255,0,128)" result="f"/><feComposite in="f" in2="SourceAlpha" operator="in"/>`, ''],
  ['off', 'feOffset 6,4', `<feOffset dx="6" dy="4"/>`, ''],
  ['offf', 'feOffset 2.5,1.5', `<feOffset dx="2.5" dy="1.5"/>`, ''],
  ['blur2', 'blur 2', `<feGaussianBlur stdDeviation="2"/>`, ''],
  ['blur6', 'blur 6 (scaled)', `<feGaussianBlur stdDeviation="6"/>`, ''],
  ['blurxy', 'blur 5 0.5', `<feGaussianBlur stdDeviation="5 0.5"/>`, ''],
  ['blura', 'blur SourceAlpha', `<feGaussianBlur in="SourceAlpha" stdDeviation="3"/>`, ''],
  ['cmm', 'colorMatrix', `<feColorMatrix type="matrix" values="0 1 0 0 0  0 0 1 0 0  1 0 0 0 0  0 0 0 1 0"/>`, ''],
  ['cms', 'saturate .2', `<feColorMatrix type="saturate" values=".2"/>`, ''],
  ['cmh', 'hueRotate 120', `<feColorMatrix type="hueRotate" values="120"/>`, ''],
  ['cml', 'luminanceToAlpha', `<feColorMatrix type="luminanceToAlpha"/>`, ''],
  ['ctt', 'transfer table', `<feComponentTransfer><feFuncR type="table" tableValues="0 .2 1"/><feFuncG type="table" tableValues="1 0"/></feComponentTransfer>`, ''],
  ['ctd', 'transfer discrete', `<feComponentTransfer><feFuncR type="discrete" tableValues="0 .5 1"/><feFuncG type="discrete" tableValues="0 1"/><feFuncB type="discrete" tableValues=".2 .8"/></feComponentTransfer>`, ''],
  ['ctl', 'linear + gamma', `<feComponentTransfer><feFuncR type="linear" slope=".5" intercept=".25"/><feFuncG type="gamma" amplitude="1.2" exponent="2.2" offset=".05"/><feFuncA type="linear" slope=".7"/></feComponentTransfer>`, ''],
  ['coin', 'composite in', `<feFlood flood-color="#08f" x="0" y="0" width="60" height="50" result="f"/><feComposite in="SourceGraphic" in2="f" operator="in"/>`, 'primitiveUnits="userSpaceOnUse"'],
  ['coout', 'composite out', `<feFlood flood-color="#08f" x="0" y="0" width="60" height="50" result="f"/><feComposite in="SourceGraphic" in2="f" operator="out"/>`, 'primitiveUnits="userSpaceOnUse"'],
  ['coatop', 'composite atop', `<feFlood flood-color="#08f" flood-opacity=".6" x="30" y="20" width="70" height="60" result="f"/><feComposite in="f" in2="SourceGraphic" operator="atop"/>`, 'primitiveUnits="userSpaceOnUse"'],
  ['coxor', 'composite xor', `<feFlood flood-color="#08f" x="30" y="20" width="70" height="60" result="f"/><feComposite in="f" in2="SourceGraphic" operator="xor"/>`, 'primitiveUnits="userSpaceOnUse"'],
  ['coar', 'arithmetic', `<feGaussianBlur stdDeviation="3" result="b"/><feComposite in="SourceGraphic" in2="b" operator="arithmetic" k1=".3" k2=".8" k3=".5" k4="-.1"/>`, ''],
  ['bmul', 'blend multiply', `<feFlood flood-color="#7af" result="f"/><feBlend in="SourceGraphic" in2="f" mode="multiply"/>`, ''],
  ['bscr', 'blend screen', `<feFlood flood-color="#536" result="f"/><feBlend in="SourceGraphic" in2="f" mode="screen"/>`, ''],
  ['bov', 'blend overlay', `<feFlood flood-color="#8a4" result="f"/><feBlend in="SourceGraphic" in2="f" mode="overlay"/>`, ''],
  ['bdif', 'blend difference', `<feOffset dx="8" dy="6" result="o"/><feBlend in="SourceGraphic" in2="o" mode="difference"/>`, ''],
  ['bhue', 'blend hue', `<feFlood flood-color="#29c" result="f"/><feBlend in="f" in2="SourceGraphic" mode="hue"/>`, ''],
  ['blum', 'blend luminosity', `<feFlood flood-color="#29c" result="f"/><feBlend in="f" in2="SourceGraphic" mode="luminosity"/>`, ''],
  ['merge', 'merge', `<feOffset dx="-6" dy="-5" result="a"/><feColorMatrix in="SourceGraphic" type="hueRotate" values="200" result="h"/><feMerge><feMergeNode in="h"/><feMergeNode in="a"/></feMerge>`, ''],
  ['dimg', 'displace (image)', `<feImage href="${dmap}" x="0" y="0" width="100" height="72" preserveAspectRatio="none" result="m"/><feDisplacementMap in="SourceGraphic" in2="m" scale="14" xChannelSelector="R" yChannelSelector="G"/>`, 'primitiveUnits="userSpaceOnUse" color-interpolation-filters="sRGB"'],
  ['dturb', 'displace (noise)', `<feTurbulence type="fractalNoise" baseFrequency=".05" numOctaves="2" seed="3" result="n"/><feDisplacementMap in="SourceGraphic" in2="n" scale="12" xChannelSelector="R" yChannelSelector="B"/>`, ''],
  ['turb', 'turbulence', `<feTurbulence type="turbulence" baseFrequency=".04 .08" numOctaves="3" seed="7"/>`, ''],
  ['fnoise', 'fractalNoise', `<feTurbulence type="fractalNoise" baseFrequency=".03" numOctaves="4" seed="2"/><feColorMatrix type="matrix" values="1 0 0 0 0  0 1 0 0 0  0 0 1 0 0  0 0 0 0 1"/>`, ''],
  ['stitch', 'stitchTiles', `<feTurbulence type="fractalNoise" baseFrequency=".07" numOctaves="2" stitchTiles="stitch" x="10" y="10" width="40" height="30" result="t"/><feTile in="t"/><feColorMatrix type="matrix" values="1 0 0 0 0  0 1 0 0 0  0 0 1 0 0  0 0 0 0 1"/>`, 'primitiveUnits="userSpaceOnUse"'],
  ['img', 'feImage meet', `<feImage href="${pic}" x="5" y="5" width="90" height="62"/>`, 'primitiveUnits="userSpaceOnUse"'],
  ['imgs', 'feImage slice', `<feImage href="${pic}" x="5" y="5" width="90" height="40" preserveAspectRatio="xMinYMax slice"/>`, 'primitiveUnits="userSpaceOnUse"'],
  ['imgn', 'feImage none', `<feImage href="${pic}" x="0" y="0" width="100" height="72" preserveAspectRatio="none"/>`, 'primitiveUnits="userSpaceOnUse"'],
  ['imgsvg', 'feImage svg', `<feImage href="${svgImg}" x="10" y="8" width="80" height="60"/>`, 'primitiveUnits="userSpaceOnUse"'],
  ['tile', 'feTile', `<feImage href="${pic}" x="4" y="4" width="24" height="18" preserveAspectRatio="none" result="i"/><feTile in="i"/>`, 'primitiveUnits="userSpaceOnUse"'],
  ['tile2', 'tile of source', `<feOffset dx="0" dy="0" x="10" y="10" width="30" height="25" result="o"/><feTile in="o"/>`, 'primitiveUnits="userSpaceOnUse"'],
  ['ero', 'erode 2', `<feMorphology operator="erode" radius="2"/>`, ''],
  ['dil', 'dilate 3 1', `<feMorphology operator="dilate" radius="3 1"/>`, ''],
  ['conv', 'convolve emboss', `<feConvolveMatrix order="3" kernelMatrix="-2 -1 0  -1 1 1  0 1 2"/>`, ''],
  ['convpa', 'convolve edge pA', `<feConvolveMatrix order="3" kernelMatrix="0 -1 0  -1 4 -1  0 -1 0" preserveAlpha="true"/>`, ''],
  ['convb', 'convolve 5x5 bias', `<feConvolveMatrix order="5 3" kernelMatrix="1 1 1 1 1  1 2 2 2 1  1 1 1 1 1" bias=".1" edgeMode="none"/>`, ''],
  ['diff', 'diffuse distant', `<feGaussianBlur in="SourceAlpha" stdDeviation="2" result="b"/><feDiffuseLighting in="b" surfaceScale="4" diffuseConstant="1.1" lighting-color="#ffe8c0"><feDistantLight azimuth="225" elevation="40"/></feDiffuseLighting>`, ''],
  ['diffp', 'diffuse point', `<feDiffuseLighting in="SourceAlpha" surfaceScale="3" lighting-color="#9cf"><fePointLight x="30" y="20" z="40"/></feDiffuseLighting><feComposite in2="SourceAlpha" operator="in"/>`, 'primitiveUnits="userSpaceOnUse"'],
  ['spec', 'specular spot', `<feGaussianBlur in="SourceAlpha" stdDeviation="3" result="b"/><feSpecularLighting in="b" surfaceScale="5" specularConstant="1" specularExponent="12" lighting-color="#fff" result="s"><feSpotLight x="20" y="10" z="60" pointsAtX="60" pointsAtY="40" pointsAtZ="0" specularExponent="2" limitingConeAngle="35"/></feSpecularLighting><feComposite in="s" in2="SourceGraphic" operator="arithmetic" k2="1" k3="1"/>`, 'primitiveUnits="userSpaceOnUse"'],
  ['drop', 'feDropShadow', `<feDropShadow dx="4" dy="5" stdDeviation="3" flood-color="#203" flood-opacity=".8"/>`, ''],
  ['lin', 'blur linearRGB', `<feGaussianBlur stdDeviation="3"/>`, 'color-interpolation-filters="linearRGB"'],
  ['lincm', 'matrix linearRGB', `<feColorMatrix type="saturate" values=".3"/>`, 'color-interpolation-filters="linearRGB"'],
  ['linflood', 'flood+blend linear', `<feFlood flood-color="#4080ff" flood-opacity=".5" result="f"/><feBlend in="f" in2="SourceGraphic" mode="multiply"/>`, ''],
];

let defs = '', cells = '';
for (const [id, label, body, attrs] of cases) {
  defs += `<filter id="f_${id}" ${attrs}>${body}</filter>\n`;
  cells += `<div class="cell"><div class="c" id="${id}" style="filter:url(#f_${id})"><b>Ag</b></div><span class="lbl">${label}</span></div>\n`;
}
fs.writeFileSync(`${out}/prims.html`, `<!doctype html><html><head><meta charset="utf-8"><style>${css}</style></head><body>
<svg width="0" height="0" style="position:absolute"><defs>
${defs}</defs></svg>
<div class="grid">
${cells}</div>
</body></html>
`);
console.log('prims.html:', cases.length, 'cases');

// ── units, regions, chains ──
const ucss = css + `
  .grid { grid-template-columns: repeat(6, 150px); grid-auto-rows: 120px; gap: 10px; }
  .c { left: 20px; top: 16px; }
  .big .c { left: 10px; top: 8px; width: 120px; height: 90px; }
  .kid { position: absolute; left: 70px; top: 50px; width: 50px; height: 34px; background: #6a2; }
  .scaled { transform: scale(1.25); transform-origin: 0 0; }
  .fade { opacity: .6; }
`;
const ucases = [
  ['def', 'default region', `<feOffset dx="14" dy="10"/>`, ''],
  ['reg', 'region obb', `<feOffset dx="10" dy="8"/>`, 'x="0" y="0" width="1" height="1"'],
  ['regp', 'region %', `<feFlood flood-color="#36c" flood-opacity=".5" result="f"/><feMerge><feMergeNode in="f"/><feMergeNode in="SourceGraphic"/></feMerge>`, 'x="-20%" y="10%" width="80%" height="110%"'],
  ['regu', 'region user', `<feFlood flood-color="#c36" flood-opacity=".6" result="f"/><feMerge><feMergeNode in="f"/><feMergeNode in="SourceGraphic"/></feMerge>`, 'filterUnits="userSpaceOnUse" x="-10" y="20" width="90" height="70"'],
  ['pobb', 'primitiveUnits obb', `<feOffset dx=".1" dy=".05" result="o"/><feFlood flood-color="#0a8" x=".5" y=".25" width=".4" height=".5"/><feMerge><feMergeNode/><feMergeNode in="o"/></feMerge>`, 'primitiveUnits="objectBoundingBox"'],
  ['psub', 'subregion clip', `<feGaussianBlur stdDeviation="3" x="10" y="10" width="60" height="40"/>`, 'primitiveUnits="userSpaceOnUse"'],
  ['psubd', 'default subregion', `<feFlood flood-color="#ec4" x="40" y="5" width="40" height="40" result="a"/><feOffset in="a" dx="10" dy="20" result="b"/><feMerge><feMergeNode in="SourceGraphic"/><feMergeNode in="b"/></feMerge>`, 'primitiveUnits="userSpaceOnUse"'],
  ['empty', 'empty filter', ``, ''],
  ['missing', 'missing url', null, ''],
  ['chain1', 'url() blur(2px)', `<feColorMatrix type="hueRotate" values="90"/>`, ''],
  ['chain2', 'blur(2px) url()', `<feComponentTransfer><feFuncA type="discrete" tableValues="0 1"/></feComponentTransfer>`, ''],
  ['chain3', 'url() grayscale url()', `<feOffset dx="6" dy="4"/>`, ''],
  ['chain4', 'url() drop-shadow()', `<feMorphology operator="dilate" radius="2"/>`, 'x="0" y="0" width="1" height="1"'],
  ['nest', 'nested filters', `<feColorMatrix type="saturate" values="0"/>`, ''],
  ['kids', 'overflowing child', `<feOffset dx="0" dy="0"/>`, ''],
  ['scaled', 'transformed parent', `<feOffset dx="5" dy="5" result="o"/><feGaussianBlur in="o" stdDeviation="2"/>`, ''],
  ['fade', 'opacity parent', `<feColorMatrix type="hueRotate" values="200"/>`, ''],
  ['srcalpha', 'SourceAlpha', `<feFlood flood-color="#08c"/><feComposite in2="SourceAlpha" operator="in" result="s"/><feOffset dx="5" dy="5"/><feMerge><feMergeNode/><feMergeNode in="SourceGraphic"/></feMerge>`, ''],
  ['linblur', 'linear url() blur()', `<feColorMatrix type="matrix" values="1 0 0 0 0  0 1 0 0 0  0 0 1 0 0  0 0 0 1 0"/>`, ''],
  ['lingray', 'linear url() grayscale()', `<feColorMatrix type="matrix" values="1 0 0 0 0  0 1 0 0 0  0 0 1 0 0  0 0 0 1 0"/>`, ''],
  ['clipu', 'clip-path: url()', null, ''],
  ['clipo', 'clip-path obb', null, ''],
  ['masku', 'mask: url()', null, ''],
];
let udefs = '<filter id="u_blur3"><feGaussianBlur stdDeviation="1.5"/></filter>\n'
  + '<clipPath id="u_clip"><circle cx="30" cy="30" r="26"/><rect x="50" y="40" width="46" height="26" rx="6"/></clipPath>\n'
  + '<clipPath id="u_clipo" clipPathUnits="objectBoundingBox"><polygon points="0.5,0 1,0.8 0.2,1 0,0.3"/></clipPath>\n'
  + '<linearGradient id="u_mg" x1="0" x2="1"><stop offset="0" stop-color="#fff"/><stop offset="1" stop-color="#000"/></linearGradient>\n'
  + '<mask id="u_mask"><rect x="0" y="0" width="100" height="72" fill="url(#u_mg)"/><circle cx="70" cy="36" r="14" fill="#fff"/></mask>\n', ucells = '';
for (const [id, label, body, attrs] of ucases) {
  if (body !== null) udefs += `<filter id="u_${id}" ${attrs}>${body}</filter>\n`;
  let f = `url(#u_${id})`;
  if (id === 'missing') f = 'url(#u_nothere) blur(3px)';
  if (id === 'chain1') f = 'url(#u_chain1) blur(2px)';
  if (id === 'chain2') f = 'blur(2px) url(#u_chain2)';
  if (id === 'chain3') f = 'url(#u_chain3) grayscale(1) url(#u_blur3)';
  if (id === 'chain4') f = 'url(#u_chain4) drop-shadow(3px 4px 2px rgba(0,0,80,.7))';
  if (id === 'linblur') f = 'url(#u_linblur) blur(4px)';
  if (id === 'lingray') f = 'url(#u_lingray) grayscale(1)';
  let style = `filter:${f}`;
  if (id === 'clipu') style = 'clip-path:url(#u_clip)';
  if (id === 'clipo') style = "clip-path:url('#u_clipo')";
  if (id === 'masku') style = 'mask:url(#u_mask)';
  let inner = `<b>Ag</b>`;
  if (id === 'kids') inner += `<div class="kid"></div>`;
  if (id === 'nest') inner += `<div class="kid" style="filter:url(#u_blur3)"></div>`;
  let cell = `<div class="c" id="${id}" style="${style}">${inner}</div>`;
  if (id === 'scaled') cell = `<div class="scaled">${cell}</div>`;
  if (id === 'fade') cell = `<div class="fade">${cell}</div>`;
  ucells += `<div class="cell">${cell}<span class="lbl">${label}</span></div>\n`;
}
fs.writeFileSync(`${out}/units.html`, `<!doctype html><html><head><meta charset="utf-8"><style>${ucss}</style></head><body>
<svg width="0" height="0" style="position:absolute"><defs>
${udefs}</defs></svg>
<div class="grid">
${ucells}</div>
</body></html>
`);
console.log('units.html:', ucases.length, 'cases');

// ── filters, masks and clip-paths INSIDE inline SVG (MOTHLIGHT: the apparitions' sigil, the title logo, site icons) ──
// The sigil: unit-space geometry (viewBox −1.6…1.6, y down), SigilSvg.tsx's two filters verbatim.
const sig = (() => {
  const P = [];
  const arc = (cx, cy, r, a0, s) => { const a1 = a0 + s, x0 = cx + r * Math.cos(a0), y0 = cy - r * Math.sin(a0), x1 = cx + r * Math.cos(a1 - 1e-4), y1 = cy - r * Math.sin(a1 - 1e-4);
    P.push(`M${x0.toFixed(4)} ${y0.toFixed(4)}A${r} ${r} 0 ${Math.abs(s) > Math.PI ? 1 : 0} ${s > 0 ? 0 : 1} ${x1.toFixed(4)} ${y1.toFixed(4)}`); };
  const seg = (a, b) => P.push(`M${a[0]} ${-a[1]}L${b[0]} ${-b[1]}`);
  const PI = Math.PI;
  arc(0, 0, 1, PI / 2, 2 * PI); seg([0, 1.24], [0, -1.26]); arc(0, 0, 0.84, -PI / 2, 2 * PI);
  const T = [[-0.727, 0.42], [0.727, 0.42], [0, -0.84]]; seg(T[0], T[1]); seg(T[1], T[2]); seg(T[2], T[0]);
  seg([-0.83, -0.12], [0.83, -0.12]); arc(-0.32, 0.42, 0.25, 0, PI); arc(0.32, 0.42, 0.25, PI, -PI); arc(0, 0.12, 0.13, PI / 2, 2 * PI);
  return P;
})();
const sigil = (id, glow, tone) => {
  const col = tone === 'ember' ? ['#ff5a2a', '#7a0504'] : ['#f6f2ea', '#8a0a08'];
  return `<svg class="sv" viewBox="-1.6 -1.6 3.2 3.2" width="220" height="220" style="overflow:visible;display:block">
  <defs>
    <filter id="${id}r" x="-20%" y="-20%" width="140%" height="140%">
      <feTurbulence type="fractalNoise" baseFrequency="9" numOctaves="2" seed="3" result="n" />
      <feDisplacementMap in="SourceGraphic" in2="n" scale="0.045" xChannelSelector="R" yChannelSelector="G" />
    </filter>
    <filter id="${id}g" x="-50%" y="-50%" width="200%" height="200%">
      <feGaussianBlur stdDeviation="${0.03 + glow * 0.06}" result="b" />
      <feMerge><feMergeNode in="b" /><feMergeNode in="b" /><feMergeNode in="SourceGraphic" /></feMerge>
    </filter>
  </defs>
  <g filter="url(#${id}g)"><g filter="url(#${id}r)" fill="none" stroke-linecap="round" stroke-linejoin="round">
    ${sig.map(d => `<path d="${d}" stroke="${col[1]}" stroke-width="0.085" />`).join('')}
    ${sig.map(d => `<path d="${d}" stroke="${col[0]}" stroke-width="0.042" />`).join('')}
  </g></g></svg>`;
};
// the title logo's mask + bloom (logo.tsx), on a few letters
const logo = `<svg class="sv" viewBox="-1.2 -1.2 22.4 10.4" width="430" height="200">
  <defs>
    <linearGradient id="lgf" x1="0" y1="0" x2="0" y2="1"><stop offset="0" stop-color="#fff7ea"/><stop offset="0.55" stop-color="#f1e6d2"/><stop offset="1" stop-color="#d9c9ae"/></linearGradient>
    <radialGradient id="lge" cx="0.5" cy="0.5" r="0.5"><stop offset="0" stop-color="#ffd2a8"/><stop offset="0.35" stop-color="#ff4a22"/><stop offset="1" stop-color="#5a0404"/></radialGradient>
    <filter id="lgg" x="-10%" y="-40%" width="120%" height="180%"><feGaussianBlur stdDeviation="0.55" /></filter>
    <filter id="lgr" x="-200%" y="-200%" width="500%" height="500%"><feGaussianBlur stdDeviation="0.9" /></filter>
    <mask id="lgm"><rect x="-1.2" y="-1.2" width="22.4" height="10.4" fill="#fff" /><rect x="-1.2" y="6.55" width="22.4" height="0.22" fill="#000" /></mask>
  </defs>
  <path id="lgp" d="M0,8L0,0L2.2,0L4,2.6L5.8,0L8,0L8,8L6,8L6,3.7L4,6.1L2,3.7L2,8ZM10,0L14,0L15,1L15,7L14,8L10,8L9,7L9,1ZM11,2L11,6L13,6L13,2ZM16,0L22,0L22,2L20,2L20,8L18,8L18,2L16,2Z" fill="#e7a24c" opacity="0.32" filter="url(#lgg)" fill-rule="evenodd" />
  <path d="M0,8L0,0L2.2,0L4,2.6L5.8,0L8,0L8,8L6,8L6,3.7L4,6.1L2,3.7L2,8ZM10,0L14,0L15,1L15,7L14,8L10,8L9,7L9,1ZM11,2L11,6L13,6L13,2ZM16,0L22,0L22,2L20,2L20,8L18,8L18,2L16,2Z" fill="#2fd4c4" transform="translate(-0.2,-0.14)" fill-rule="evenodd" />
  <path d="M0,8L0,0L2.2,0L4,2.6L5.8,0L8,0L8,8L6,8L6,3.7L4,6.1L2,3.7L2,8ZM10,0L14,0L15,1L15,7L14,8L10,8L9,7L9,1ZM11,2L11,6L13,6L13,2ZM16,0L22,0L22,2L20,2L20,8L18,8L18,2L16,2Z" fill="#f4a03a" transform="translate(0.2,0.16)" fill-rule="evenodd" />
  <g mask="url(#lgm)">
    <path d="M0,8L0,0L2.2,0L4,2.6L5.8,0L8,0L8,8L6,8L6,3.7L4,6.1L2,3.7L2,8ZM10,0L14,0L15,1L15,7L14,8L10,8L9,7L9,1ZM11,2L11,6L13,6L13,2ZM16,0L22,0L22,2L20,2L20,8L18,8L18,2L16,2Z" fill="url(#lgf)" fill-rule="evenodd" />
    <path d="M0,8L0,0L2.2,0L4,2.6L5.8,0L8,0L8,8L6,8L6,3.7L4,6.1L2,3.7L2,8ZM10,0L14,0L15,1L15,7L14,8L10,8L9,7L9,1ZM11,2L11,6L13,6L13,2ZM16,0L22,0L22,2L20,2L20,8L18,8L18,2L16,2Z" fill="none" stroke="rgba(40,30,20,.35)" stroke-width="0.06" fill-rule="evenodd" />
  </g>
  <g><rect x="11" y="2" width="2" height="4" fill="url(#lge)" /><ellipse cx="12" cy="4" rx="1.3" ry="2.3" fill="#ff3a1a" opacity="0.55" filter="url(#lgr)" /><ellipse cx="12" cy="4" rx="0.16" ry="0.95" fill="#120202" /></g>
</svg>`;
// clip-paths (pillbox / vanta), a luminance mask with a gradient, displacement by an image and other primitives on SVG content
const misc = `<svg class="sv" viewBox="0 0 300 200" width="300" height="200">
  <defs>
    <clipPath id="cpa"><rect x="20" y="20" width="60" height="30" rx="15" /></clipPath>
    <clipPath id="cpc"><circle cx="160" cy="45" r="32" /></clipPath>
    <clipPath id="cpu" clipPathUnits="objectBoundingBox"><polygon points="0.5,0 1,1 0,1" /></clipPath>
    <linearGradient id="mg" x1="0" x2="1"><stop offset="0" stop-color="#fff"/><stop offset="1" stop-color="#000"/></linearGradient>
    <mask id="mgm"><rect x="220" y="10" width="70" height="70" fill="url(#mg)"/></mask>
    <mask id="mbb" maskContentUnits="objectBoundingBox"><circle cx=".5" cy=".5" r=".4" fill="#fff"/></mask>
    <filter id="fdi" x="0" y="0" width="1" height="1" primitiveUnits="userSpaceOnUse"><feImage href="${dmap}" x="20" y="110" width="80" height="70" preserveAspectRatio="none" result="m"/><feDisplacementMap in="SourceGraphic" in2="m" scale="10" xChannelSelector="R" yChannelSelector="G"/></filter>
    <filter id="fmo"><feMorphology operator="dilate" radius="2"/></filter>
    <filter id="fco" x="-10%" y="-10%" width="120%" height="120%"><feFlood flood-color="#36c"/><feComposite in2="SourceAlpha" operator="in"/><feOffset dx="4" dy="4" result="s"/><feMerge><feMergeNode in="s"/><feMergeNode in="SourceGraphic"/></feMerge></filter>
    <filter id="flt" x="-20%" y="-20%" width="140%" height="140%"><feGaussianBlur in="SourceAlpha" stdDeviation="2"/><feSpecularLighting surfaceScale="3" specularConstant="1" specularExponent="15" lighting-color="#fff"><feDistantLight azimuth="225" elevation="45"/></feSpecularLighting><feComposite in2="SourceAlpha" operator="in" result="l"/><feComposite in="SourceGraphic" in2="l" operator="arithmetic" k2="1" k3="1"/></filter>
  </defs>
  <g clip-path="url(#cpa)"><rect x="10" y="10" width="80" height="50" fill="#c33"/><rect x="50" y="10" width="40" height="50" fill="#fd4"/></g>
  <rect x="120" y="10" width="80" height="70" fill="#2a6" clip-path="url(#cpc)"/>
  <rect x="215" y="10" width="0" height="0" fill="#000"/>
  <rect x="220" y="10" width="70" height="70" fill="#25c" mask="url(#mgm)"/>
  <rect x="20" y="110" width="80" height="70" fill="url(#mg)" stroke="#333" stroke-width="6" filter="url(#fdi)"/>
  <path d="M130 120h40v40h-40z" fill="#9c3" filter="url(#fmo)"/>
  <circle cx="230" cy="140" r="24" fill="#e83" filter="url(#fco)"/>
  <rect x="120" y="170" width="50" height="24" fill="#a3c" clip-path="url(#cpu)"/>
  <rect x="190" y="170" width="40" height="26" fill="#333" mask="url(#mbb)"/>
  <circle cx="270" cy="182" r="14" fill="#6af" filter="url(#flt)"/>
</svg>`;
fs.writeFileSync(`${out}/svgfx.html`, `<!doctype html><html><head><meta charset="utf-8"><style>
  body { margin: 0; background: #1a1614; }
  .row { display: flex; gap: 16px; padding: 12px; align-items: center; }
  .sv { background: #2a201c; }
</style></head><body>
<div class="row"><div id="s1">${sigil('sa', 0.5, 'paint')}</div><div id="s2">${sigil('sb', 1, 'ember')}</div><div id="s3">${logo}</div></div>
<div class="row"><div id="s4">${misc}</div></div>
</body></html>
`);
console.log('svgfx.html');
