// Chrome microtask ordering (the values check_dom_text.cs part 1 expects): node probe_text.mjs sketches/assets/dom/text/blend.html "" 400x400 tools/baselines/dom_text/micro_actions.mjs
export default async function (page) {
  await page.evaluate(() => {
    document.body.insertAdjacentHTML('beforeend', '<button id="mb" style="position:absolute;left:10px;top:300px;width:80px;height:30px">B</button><span id="ot"></span>');
    window.log = [];
    const b = document.getElementById('mb'), o = document.getElementById('ot');
    b.addEventListener('click', () => { log.push('L1'); queueMicrotask(() => log.push('M1')); Promise.resolve().then(() => log.push('P1')); o.click(); log.push('L1end'); });
    b.addEventListener('click', () => { log.push('L2'); queueMicrotask(() => log.push('M2')); });
    document.addEventListener('click', e => { if (e.target === b) { log.push('D'); queueMicrotask(() => log.push('MD')); } });
    o.addEventListener('click', () => { log.push('O'); queueMicrotask(() => log.push('MO')); });
  });
  await page.mouse.click(30, 315);
  await page.waitForTimeout(50);
  console.log('MICRO trusted ' + await page.evaluate(() => { const l = log.join(','); log = []; return l; }));
  await page.evaluate(() => { document.getElementById('mb').click(); });
  await page.waitForTimeout(50);
  console.log('MICRO script ' + await page.evaluate(() => log.join(',')));
}
