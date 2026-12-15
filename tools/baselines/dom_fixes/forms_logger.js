// the event logger + API steps of the forms gate (Chrome side; tools/check_dom_fixes.cs has the same code in C#)
window.__log = [];
(() => {
const L = s => window.__log.push(s);
const id = n => !n ? 'null' : n === window ? 'window' : n === document ? 'document' : n.id ? '#' + n.id : n.nodeName.toLowerCase();
const types = ['pointerdown', 'mousedown', 'pointerup', 'mouseup', 'click', 'keydown', 'keypress', 'keyup', 'focus', 'blur', 'beforeinput', 'input', 'change', 'submit', 'reset', 'formdata', 'invalid'];
const fd = f => JSON.stringify([...f].map(([k, v]) => k + '=' + (typeof v === 'string' ? v : '[file]')));
let prevent = {}, allowSubmit = false;
for (const t of types) document.addEventListener(t, e => {
  let x = '';
  if (t === 'submit') x = ' submitter=' + id(e.submitter) + ' ' + e.constructor.name;
  if (t === 'click') x = ' detail=' + e.detail + ' ' + e.constructor.name;
  if (t.startsWith('key')) x = ' key=' + JSON.stringify(e.key) + (t === 'keypress' ? ' charCode=' + e.charCode : '');
  if (t === 'beforeinput') x = ' ' + e.inputType + ' data=' + JSON.stringify(e.data);
  if (t === 'input' || t === 'change') x = ' value=' + JSON.stringify(e.target.value ?? null) + (e.target.type === 'checkbox' || e.target.type === 'radio' ? ' checked=' + e.target.checked : '');
  if (t === 'formdata') x = ' ' + fd(e.formData) + ' ' + e.constructor.name;
  L(t + ' ' + id(e.target) + x + (e.isTrusted ? '' : ' untrusted') + (e.bubbles ? '' : ' nobubble') + (e.cancelable ? '' : ' nocancel'));
  if (prevent[t]) { prevent[t] = false; e.preventDefault(); L('  (prevented ' + t + ')'); }
}, true);
document.addEventListener('submit', e => { if (allowSubmit) { allowSubmit = false; L('  (submit default not prevented)'); return; } e.preventDefault(); });
const $ = s => document.querySelector(s);
const st = f => [...f.elements].filter(e => e.name).map(e => e.name + '=' + (e.type === 'checkbox' || e.type === 'radio' ? e.checked : JSON.stringify(e.value))).join(' ');
window.__api = (op, a, b) => {
  try {
    switch (op) {
      case 'selectValue': $(a).value = b; break;
      case 'reset': $(a).reset(); break;
      case 'submit': $(a).submit(); L('submit() returned'); break;
      case 'requestSubmit': b ? $(a).requestSubmit($(b)) : $(a).requestSubmit(); L('requestSubmit(' + (b ?? '') + ') returned'); break;
      case 'disabled': L('disabled ' + a + ' ' + $(a).matches(':disabled') + ' willValidate=' + $(a).willValidate); break;
      case 'preventNext': prevent[a] = true; break;
      case 'allowNextSubmitDefault': allowSubmit = true; break;
      case 'formOf': L('form of ' + a + ' = ' + id($(a).form)); break;
      case 'elements': {
        const f = $(a), els = f.elements;
        L('elements ' + a + ' length=' + els.length + ' form.length=' + f.length + ' ' + els.constructor.name + ' [' + [...els].map(id).join(' ') + ']');
        for (const nm of ['k', 'q', 'dis', 'j1', 'outside', 'ob', 'fs', 'missing']) { const it = els.namedItem(nm); if (it) L('  namedItem(' + nm + ') = ' + (it instanceof RadioNodeList ? 'RadioNodeList[' + [...it].map(id).join(' ') + '] value=' + JSON.stringify(it.value) : id(it))); else L('  namedItem(' + nm + ') = null'); }
        L('  item(0)=' + id(els.item(0)) + ' [1]=' + id(els[1]) + ' item(99)=' + id(els.item(99)));
        break;
      }
      case 'formdata': { const d = new FormData($(a)); L('FormData ' + a + ' ' + fd(d) + ' get(k)=' + JSON.stringify(d.get('k')) + ' getAll(k)=' + JSON.stringify(d.getAll('k')) + ' has(dis)=' + d.has('dis')); break; }
    }
  } catch (e) { L(op + ' threw ' + e.name + ': ' + e.message); }
};
window.__state = s => L('state ' + s + ' ' + st($(s)));
})();
