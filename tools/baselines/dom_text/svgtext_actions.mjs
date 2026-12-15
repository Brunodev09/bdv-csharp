// Chrome half of the SVG <text> bbox case: getBBox() of each text (user units).
export default async function (page) {
  const r = await page.evaluate(() => [...document.querySelectorAll('text')].map(t => { const b = t.getBBox(); return `BBOX ${t.id} ${+b.x.toFixed(3)} ${+b.y.toFixed(3)} ${+b.width.toFixed(3)} ${+b.height.toFixed(3)}`; }));
  for (const l of r) console.log(l);
}
