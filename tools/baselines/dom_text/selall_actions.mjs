// selstyle.html: select from #p1 to the end of #p5 (sketches/dom_text.cs --scenario selall does the same)
export default async function (page) {
  await page.evaluate(() => { const r = document.createRange(); r.setStart(document.getElementById('p1'), 0); r.setEnd(document.getElementById('p5'), 1); const s = getSelection(); s.removeAllRanges(); s.addRange(r); });
  await page.waitForTimeout(100);
}
