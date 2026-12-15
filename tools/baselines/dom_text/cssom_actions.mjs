export default async function (page) {
  const cases = [
    ['color', '#FF0000'], ['color', '#f00a'], ['color', 'red'], ['color', 'rgba(0,0,0,.5)'], ['color', 'rgb(10 20 30 / 50%)'], ['color', 'hsl(120, 50%, 50%)'], ['color', 'transparent'], ['color', 'currentColor'],
    ['opacity', '0.080'], ['opacity', '.5'], ['opacity', '1.0'], ['width', '0'], ['width', '85px'], ['width', '.5em'], ['width', '50.0%'], ['width', 'calc(100% - 10px)'],
    ['margin', '0 2px'], ['margin', '0'], ['padding', '1px 0 0 0'], ['inset', '0'], ['top', '-0px'],
    ['transform', 'translate(-50%,-50%) scale(1)'], ['transform', 'rotate(10deg)'], ['transform', 'rotate(0)'], ['transform', 'translateX(0)'], ['transform', 'scale(1.50)'], ['transform', 'translate3d(0,0,0)'],
    ['background', '#123'], ['background', 'linear-gradient(90deg,#f06,#0af)'], ['background-color', 'RGB(1,2,3)'], ['border', '1px solid #fff'], ['box-shadow', '0 0 8px rgba(255,0,0,.4)'],
    ['font', '12px Inter'], ['font-size', '13.50px'], ['line-height', '1.450'], ['z-index', '010'], ['flex', '1'], ['--hp', ' 70% '], ['filter', 'blur(2px) brightness(1.10)'],
    ['animation', 'blink 1s steps(2) infinite'], ['transition', 'opacity .3s'], ['letter-spacing', '.08em'], ['grid-template-columns', 'repeat(3,1fr)'], ['text-shadow', '0 0 6px #0af'],
  ];
  const out = await page.evaluate(cases => cases.map(([p, v]) => { const d = document.createElement('div'); d.style.setProperty(p, v); document.body.appendChild(d); const r = `${p}: ${v} => [${d.style.getPropertyValue(p)}] css=[${d.style.cssText}] cs=[${getComputedStyle(d).getPropertyValue(p)}]`; d.remove(); return r; }), cases);
  for (const l of out) console.log('CSSOM ' + l);
}
