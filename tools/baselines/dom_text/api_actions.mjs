// Chrome half of the Selection / Range API checks (sketches/dom_text.cs --scenario api does the same calls in C#).
export default async function (page) {
  const out = await page.evaluate(() => {
    const d = n => !n ? 'null' : n.nodeType === 1 ? (n.id ? '#' + n.id : n.tagName.toLowerCase()) : d(n.parentNode) + '/' + (n.nodeType === 3 ? 'text' : 'node') + [...n.parentNode.childNodes].indexOf(n);
    const R = r => [r.x, r.y, r.width, r.height].map(v => Math.round(v * 100) / 100).join(',');
    const o = [];
    const $ = id => document.getElementById(id);
    const r = document.createRange();
    r.selectNodeContents($('a'));
    o.push('rects ' + [...r.getClientRects()].map(R).join(' | '));
    o.push('bbox ' + R(r.getBoundingClientRect()));
    r.setStart($('ab').firstChild, 2); r.setEnd($('h1').firstChild, 5);
    o.push('str ' + JSON.stringify(r.toString()) + ' common ' + d(r.commonAncestorContainer) + ' collapsed ' + r.collapsed);
    o.push('intersects h1 ' + r.intersectsNode($('h1')) + ' b ' + r.intersectsNode($('b')) + ' ab ' + r.intersectsNode($('ab')));
    o.push('comparePoint b0 ' + r.comparePoint($('b'), 0) + ' a0 ' + r.comparePoint($('a'), 0) + ' ab.t3 ' + r.comparePoint($('ab').firstChild, 3));
    o.push('isPointInRange ab.t1 ' + r.isPointInRange($('ab').firstChild, 1) + ' h1.t5 ' + r.isPointInRange($('h1').firstChild, 5));
    const f = r.cloneContents();
    o.push('clone ' + JSON.stringify(f.textContent) + ' kids ' + f.childNodes.length + ' first ' + f.firstChild.nodeName);
    o.push('rects2 ' + [...r.getClientRects()].map(R).join(' | '));
    const r3 = r.cloneRange(); r3.collapse(true); o.push('collapsed clone ' + d(r3.startContainer) + ':' + r3.startOffset + ' ' + r3.collapsed);
    o.push('compareBoundaryPoints ' + [0, 1, 2, 3].map(h => r.compareBoundaryPoints(h, r3)).join(','));
    const s = getSelection();
    s.removeAllRanges(); s.addRange(r);
    o.push('sel ' + s.type + ' ' + JSON.stringify(s.toString()) + ' same ' + (s.getRangeAt(0) === r) + ' dir ' + s.direction);
    o.push('containsNode ab ' + s.containsNode($('ab')) + '/' + s.containsNode($('ab'), true) + ' h1 ' + s.containsNode($('h1')) + '/' + s.containsNode($('h1'), true) + ' c ' + s.containsNode($('c'), true));
    s.collapse($('a').firstChild, 2);
    o.push('collapse ' + s.type + ' ' + d(s.anchorNode) + ':' + s.anchorOffset);
    s.extend($('c').firstChild, 4);
    o.push('extend ' + d(s.anchorNode) + ':' + s.anchorOffset + ' -> ' + d(s.focusNode) + ':' + s.focusOffset + ' ' + s.direction + ' ' + JSON.stringify(s.toString()));
    s.extend($('a').firstChild, 0);
    o.push('extend back ' + d(s.anchorNode) + ':' + s.anchorOffset + ' -> ' + d(s.focusNode) + ':' + s.focusOffset + ' ' + s.direction + ' range ' + d(s.getRangeAt(0).startContainer) + ':' + s.getRangeAt(0).startOffset);
    s.collapseToEnd(); o.push('collapseToEnd ' + d(s.anchorNode) + ':' + s.anchorOffset);
    s.selectAllChildren($('b')); o.push('selectAllChildren ' + s.type + ' ' + d(s.anchorNode) + ':' + s.anchorOffset + ' ' + d(s.focusNode) + ':' + s.focusOffset + ' ' + JSON.stringify(s.toString()));
    s.setBaseAndExtent($('c').firstChild, 5, $('a').firstChild, 1); o.push('setBaseAndExtent ' + s.direction + ' ' + JSON.stringify(s.toString().slice(0, 40)));
    s.removeAllRanges(); o.push('removeAll ' + s.type + ' ' + s.rangeCount + ' ' + d(s.anchorNode));
    // live ranges
    const t = $('c').firstChild; const lr = document.createRange(); lr.setStart(t, 5); lr.setEnd(t, 9);
    t.insertData(0, 'XX'); o.push('live insertData ' + lr.startOffset + ',' + lr.endOffset);
    t.deleteData(0, 3); o.push('live deleteData ' + lr.startOffset + ',' + lr.endOffset);
    const rest = t.splitText(6); o.push('live splitText ' + d(lr.startContainer) + ':' + lr.startOffset + ' ' + d(lr.endContainer) + ':' + lr.endOffset);
    t.parentNode.normalize(); o.push('after normalize ' + d(lr.startContainer) + ':' + lr.startOffset + ' ' + d(lr.endContainer) + ':' + lr.endOffset);
    const er = document.createRange(); er.setStart($('b'), 2); er.setEnd($('b'), 4);
    $('b').removeChild($('bi')); o.push('live remove ' + er.startOffset + ',' + er.endOffset);
    $('b').insertBefore(document.createElement('u'), $('b').firstChild); o.push('live insert ' + er.startOffset + ',' + er.endOffset);
    const inner = document.createRange(); inner.selectNodeContents($('rd')); $('rd').remove(); o.push('live removed subtree ' + d(inner.startContainer) + ':' + inner.startOffset + ' ' + inner.collapsed);
    t.data = 'replaced text'; o.push('live data= ' + lr.startOffset + ',' + lr.endOffset);
    const cr = document.caretRangeFromPoint(100, 23); o.push('caretRangeFromPoint ' + d(cr.startContainer) + ':' + cr.startOffset);
    const cr2 = document.caretRangeFromPoint(600, 47); o.push('caretRangeFromPoint end ' + d(cr2.startContainer) + ':' + cr2.startOffset);
    const cr3 = document.caretRangeFromPoint(5, 400); o.push('caretRangeFromPoint below ' + d(cr3.startContainer) + ':' + cr3.startOffset);
    let copied = null; document.addEventListener('copy', e => { copied = e.target.nodeName + ' ' + e.isTrusted; });
    s.selectAllChildren($('dark')); const ok = document.execCommand('copy'); o.push('execCommand copy ' + ok + ' event ' + copied);
    return o;
  });
  for (const l of out) console.log('API ' + l);
}
