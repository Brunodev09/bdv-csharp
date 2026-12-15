// tsnet phase 2 web fixture: Vite's non-script imports. tools/check_tsnet_web.cs compiles this page and checks the log.
import './style.css';
import { mountWidget } from './widget.ts';
import './extra.css';
import data from './data.json';
import { title } from './data.json';
import note from './note.txt?raw';
import noteUrl from './note.txt?url';
import logo from './logo.svg';
import icon from '/icon.png';
import extraCss from './extra.css?raw';

const app = document.getElementById('app')!;
const box = document.createElement('div');
box.className = 'box';
box.textContent = title;
app.appendChild(box);
mountWidget(app);

const cs = getComputedStyle(box);
// stylesheets in ES-module order: style.css, widget.css (imported by widget.ts), extra.css
console.log(`css width=${cs.width} height=${cs.height} color=${cs.color} bg=${cs.backgroundImage.includes('/src/logo.svg')}`);
console.log(`json items=${data.items.length} second=${data.items[1].name} sum=${data.items.reduce((s, i) => s + i.n, 0)} title=${title} nested=${data.nested.deep.ok}`);
console.log(`raw ${JSON.stringify(note.trim())} lines=${note.trim().split('\n').length}`);
console.log(`url logo=${logo} note=${noteUrl} icon=${icon}`);
console.log(`rawcss ${extraCss.includes('color: rgb(0, 128, 0)')}`);
console.log(`env mode=${import.meta.env.MODE} prod=${import.meta.env.PROD} base=${import.meta.env.BASE_URL}`);
// a JSON module is one object: a change through one binding shows through the other import
data.items.push({ name: 'late', n: 100 });
import('./lazy.ts').then(m => console.log(`lazy ${m.lazyValue()} items=${data.items.length}`));
const styles = document.querySelectorAll('style');
console.log(`styles ${styles.length}`);
// an SVG element typed as HTMLElement (a type assertion is no runtime check): it stays an SVG element
const tpl = document.createElement('template');
tpl.innerHTML = '<svg viewBox="0 0 10 10"><circle cx="5" cy="5" r="4"/></svg>';
const svg = tpl.content.firstElementChild as HTMLElement;
svg.style.width = '12px';
app.appendChild(svg);
console.log(`svg html=${svg instanceof HTMLElement} svgEl=${svg instanceof SVGElement} el=${svg instanceof Element} div=${box instanceof HTMLElement} width=${getComputedStyle(svg).width}`);
// a worker's uncaught error reaches worker.onerror as an ErrorEvent (cancelable: preventDefault keeps it off the console)
const worker = new Worker(new URL('./boom.ts', import.meta.url), { type: 'module' });
worker.onmessage = (e: MessageEvent<number>) => { console.log(`worker reply ${e.data}`); worker.postMessage(-1); };
worker.onerror = ev => {
  ev.preventDefault?.();
  console.log(`worker onerror ${ev instanceof ErrorEvent} ${ev.message} prevented=${ev.defaultPrevented}`);
  worker.terminate();
};
worker.postMessage(21);
// the global object: properties added through window / globalThis casts are one store
(window as any).fixtureGame = { name: 'fx' };
(globalThis as unknown as Record<string, unknown>).fixtureDbg = 7;
console.log(`global ${(globalThis as { fixtureGame?: { name: string } }).fixtureGame?.name} ${(window as unknown as Record<string, unknown>).fixtureDbg}`);
// web API constructors are properties of the global object (feature detection), the prefixed ones Chrome dropped are not
const W = window as unknown as { AudioContext?: typeof AudioContext; webkitAudioContext?: typeof AudioContext; ResizeObserver?: unknown };
const AC = W.AudioContext ?? W.webkitAudioContext;
console.log(`ctors ${typeof AC} ${!!W.ResizeObserver} ${W.webkitAudioContext === undefined} ${'AudioContext' in window} ${'fixtureGame' in window} ${'nope' in window}`);
// requestIdleCallback: after the frame's timers and animation frames; one posted during an idle period runs in the next
const order: string[] = [];
requestIdleCallback(d => {
  order.push(`idle1 ${d.timeRemaining() >= 0} ${d.didTimeout}`);
  requestIdleCallback(() => { order.push('idle2'); console.log(`idle ${order.join(',')}`); });
  setTimeout(() => order.push('timer2'), 0);
});
setTimeout(() => order.push('timer1'), 0);
requestAnimationFrame(() => order.push('raf'));
// a typed element builder: Partial<HTMLElementTagNameMap[K]> is a structural copy of an element type, whose
// `childNodes: NodeListOf<ChildNode>` names DOM mixin interfaces (ChildNode / ParentNode are Nodes)
const make = <K extends keyof HTMLElementTagNameMap>(tag: K, parent: HTMLElement, props: Partial<HTMLElementTagNameMap[K]> = {}, text?: string) => {
  const e = document.createElement(tag);
  Object.assign(e, props);
  if (text) e.textContent = text;
  parent.appendChild(e);
  return e;
};
const list = make('ul', app, { className: 'mixins' });
make('li', list, { title: 'one' }, 'a');
make('li', list, {}, 'b').append(' + ', document.createElement('b'));
const kids: NodeListOf<ChildNode> = list.childNodes;
const first: ChildNode | null = list.firstChild, host: ParentNode | null = first?.parentNode ?? null;
console.log(`mixins ${kids.length} ${list.className} ${(first as HTMLElement).title} ${list.lastChild?.childNodes.length} ${host === list} ${list.childElementCount}`);
// window.setTimeout & co and the global ones are one queue with one id space (window.setTimeout === setTimeout): a timer
// set one way is cleared the other way, and timers set either way fire in due order (Dive or Die's day report set its
// auto-advance with window.setTimeout and cleared it with clearTimeout — it fired anyway and skipped a page)
const torder: string[] = [];
const wt = window.setTimeout(() => torder.push('WRONG window timer'), 5);
clearTimeout(wt);
const gt = setTimeout(() => torder.push('WRONG global timer'), 5);
window.clearTimeout(gt);
const wi = window.setInterval(() => { torder.push('wi'); if (torder.filter(x => x === 'wi').length === 2) clearInterval(wi); }, 7);
setTimeout(() => torder.push('g10'), 10);
window.setTimeout(() => torder.push('w4'), 4);
window.setTimeout(() => console.log(`timers ${torder.join(',')}`), 40);
// innerText is the HTML standard's rendered text (Chrome's): no lines from whitespace between blocks, 2 line breaks
// around a <p>, 1 around other blocks (flex items, absolutely positioned boxes), tabs between table cells, nothing from
// display:none / visibility:hidden, a <pre>'s spaces kept
const it = document.createElement('div');
it.style.width = '300px';
it.innerHTML = `
  <h1>Title</h1>
  <h2></h2><div class="rule"></div>
  <p>The days ran   out
     before.</p>
  <div style="display:flex"><div><b style="display:block">1</b>Days</div><div><b style="display:block">2</b>Idols</div></div>
  <p class="note">Note <span>inline</span> text<br>second line</p>
  <span style="display:none">hidden</span><span style="visibility:hidden">invisible</span>
  <table><tr><td>a</td><td>b</td></tr><tr><td>c</td><td>d</td></tr></table>
  <span style="position:absolute">abs</span> tail <b>bold</b>
  <pre>  pre  text </pre>
`;
document.body.appendChild(it);
console.log(`innerText ${JSON.stringify(it.innerText)}`);
it.remove();
