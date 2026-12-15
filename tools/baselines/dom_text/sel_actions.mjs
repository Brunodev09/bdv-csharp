// Chrome half of the selection scenarios (sel_scenarios.json): real mouse input through Playwright, then the Selection /
// Range API values, the selectionchange count and MOTHLIGHT's hidden-text handler result (kernel/browser.tsx) per scenario.
import fs from 'fs';
import path from 'path';
const here = path.dirname(new URL(import.meta.url).pathname);
export default async function (page) {
  const scen = JSON.parse(fs.readFileSync(path.join(here, process.env.SEL_FILE || 'sel_scenarios.json'), 'utf8'));
  const only = process.env.SEL_ONLY;
  await page.evaluate(() => {
    window.__sc = 0;
    document.addEventListener('selectionchange', () => window.__sc++);
    window.__report = () => {
      const desc = n => {
        if (!n) return 'null';
        if (n.nodeType === 1) return n.id ? '#' + n.id : n.tagName.toLowerCase();
        const p = n.parentNode; return desc(p) + '/' + (n.nodeType === 3 ? 'text' : 'node') + [...p.childNodes].indexOf(n);
      };
      const s = document.getSelection();
      const r = s.rangeCount ? s.getRangeAt(0) : null;
      const found = [];
      if (r && !s.isCollapsed) {
        const root = r.commonAncestorContainer instanceof Element ? r.commonAncestorContainer : r.commonAncestorContainer.parentElement;
        const cands = new Set(); const anc = root?.closest('.ml-hidden'); if (anc) cands.add(anc);
        root?.querySelectorAll?.('.ml-hidden').forEach(e => cands.add(e));
        for (const el of cands) if (r.intersectsNode(el) && r.toString().trim().length >= 2) found.push(el.dataset.hid);
      }
      return { str: s.toString(), type: s.type, collapsed: s.isCollapsed, count: s.rangeCount,
               anchor: desc(s.anchorNode) + ':' + s.anchorOffset, focus: desc(s.focusNode) + ':' + s.focusOffset,
               range: r ? r.toString() : null, start: r ? desc(r.startContainer) + ':' + r.startOffset : null, end: r ? desc(r.endContainer) + ':' + r.endOffset : null,
               common: r ? desc(r.commonAncestorContainer) : null, hidden: found, changes: window.__sc };
    };
  });
  for (const sc of scen) {
    if (only && sc.name !== only) continue;
    await page.evaluate(() => { document.getSelection().removeAllRanges(); });
    await page.mouse.move(5, 400); await page.mouse.down(); await page.mouse.up();   // (a click on nothing: no pending click count)
    await page.waitForTimeout(600);
    await page.evaluate(() => { window.__sc = 0; });
    for (const st of sc.steps) {
      let [op, x, y, n] = st;
      if (op.endsWith('El')) {
        // element-relative: [op, selector, dx, dy, n] from the element's rect origin
        const r = await page.evaluate(sel => { const b = document.querySelector(sel).getBoundingClientRect(); return [b.x, b.y]; }, st[1]);
        [x, y, n] = [r[0] + st[2], r[1] + st[3], st[4]];
        op = op.slice(0, -2);
      }
      if (op === 'move') await page.mouse.move(x, y);
      else if (op === 'moveTo') await page.mouse.move(x, y, { steps: n || 1 });
      else if (op === 'down') await page.mouse.down();
      else if (op === 'up') await page.mouse.up();
      else if (op === 'click') await page.mouse.click(x, y, { clickCount: n || 1 });
      else if (op === 'shift-click') { await page.keyboard.down('Shift'); await page.mouse.click(x, y); await page.keyboard.up('Shift'); }
      await page.waitForTimeout(30);
    }
    await page.waitForTimeout(100);
    const r = await page.evaluate(() => window.__report());
    console.log('SCEN ' + sc.name + ' ' + JSON.stringify(r));
    if (process.env.SEL_SHOT) await page.screenshot({ path: process.env.SEL_SHOT.replace('%s', sc.name) });
  }
}
