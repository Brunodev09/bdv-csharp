// Chrome half of the disabled form control case: the UA colours of disabled controls (and a fieldset-disabled button).
export default async function (page) {
  const r = await page.evaluate(() => ['b1', 'b2', 'i1', 'i5', 'i2', 't1', 's1', 'i3', 'i4', 'r1', 'b3', 'b4'].map(id => {
    const cs = getComputedStyle(document.getElementById(id));
    return `DIS ${id} color=${cs.color} bg=${cs.backgroundColor} border=${cs.borderTopColor} opacity=${cs.opacity}`;
  }));
  for (const l of r) console.log(l);
}
