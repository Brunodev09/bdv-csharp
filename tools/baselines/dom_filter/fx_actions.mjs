// Chrome actions of the dom-filter gate: MOTHLIGHT's fx at fixed parameters on the desktop snapshot (env FX = crt | desk | both),
// the same changes sketches/dom_filter.cs --fx makes. Desk distortion = fx/svg.ts drive() at: warp 22 (the warp fx at half
// power), tile scroll (137.4, 59.2), tear 60 with tear map 5 (ml_tear5.txt), chromatic split 3 px (R right, B left).
import fs from 'fs';
import path from 'path';
export default async function (page) {
  const fx = process.env.FX || 'both';
  const tear = fs.readFileSync(path.resolve(path.dirname(new URL(import.meta.url).pathname), '../../../sketches/assets/dom/filter/ml_tear5.txt'), 'utf8').trim();
  await page.evaluate(({ fx, tear }) => {
    if (fx === 'crt' || fx === 'both') document.getElementById('ml-root').classList.add('crt');
    if (fx === 'desk' || fx === 'both') {
      const k = [...document.getElementById('mlfx-desk').children];
      k[0].setAttribute('x', '-374.60'); k[0].setAttribute('y', '-452.80');
      k[2].setAttribute('scale', '22.00');
      k[3].setAttribute('href', tear);
      k[4].setAttribute('scale', '60.00');
      k[6].setAttribute('dx', '3.00'); k[6].setAttribute('dy', '0.00');
      k[9].setAttribute('dx', '-3.00'); k[9].setAttribute('dy', '0.00');
      document.querySelector('#ml-screen .ml-os-desk').style.filter = 'url(#mlfx-desk)';
    }
  }, { fx, tear });
  // (the new tear map decodes asynchronously in Chrome)
  await page.waitForTimeout(400);
}
