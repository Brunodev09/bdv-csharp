// Chrome half of the focus / caret order case: a focus handler that selects the field (Veil's address bar) keeps its
// selection after the click; without one the caret goes where the click was. Prints FOCUS lines (event log + selection).
export default async function (page) {
  await page.evaluate(() => {
    window.__log = [];
    for (const id of ['a', 'b', 'c']) {
      const el = document.getElementById(id);
      for (const t of ['mousedown', 'focus', 'select', 'mouseup', 'click'])
        el.addEventListener(t, () => window.__log.push(`${id}:${t}:${el.selectionStart}-${el.selectionEnd}`));
    }
    document.getElementById('a').addEventListener('focus', e => e.target.select());
    document.getElementById('c').addEventListener('focus', e => e.target.setSelectionRange(2, 5));
  });
  const clicks = [['a', 80, 31], ['b', 60, 71], ['c', 120, 111], ['a', 40, 31]];
  for (const [id, x, y] of clicks) {
    await page.mouse.click(x, y);
    await page.waitForTimeout(50);
    const r = await page.evaluate(id => { const el = document.getElementById(id); const l = window.__log.join(' '); window.__log = []; return `${l} | ${el.selectionStart}-${el.selectionEnd} active=${document.activeElement.id}`; }, id);
    console.log(`FOCUS ${id}@${x},${y} ${r}`);
  }
}
