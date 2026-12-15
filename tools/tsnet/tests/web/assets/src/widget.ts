import './widget.css';
export function mountWidget(parent: HTMLElement) {
  const w = document.createElement('span');
  w.className = 'widget';
  w.textContent = 'widget';
  parent.appendChild(w);
}
