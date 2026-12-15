// tsnet phase 2 (Darker Below): spreading an optional member (`...o.paint`, possibly undefined) adds nothing when absent
interface Paint { tint?: number; ao?: number; seed?: number; name: string }
interface Opts { paint?: Partial<Paint>; seed?: number; base?: Paint | null }
function make(o: Opts): Paint {
  const p: Paint = { tint: 1, ao: 0.8, name: 'p', seed: o.seed ?? 3, ...o.paint };
  return p;
}
function make2(o: Opts): Paint { return { name: 'q', ao: 0.5, ...o.base }; }
const show = (p: Paint) => `${p.name} tint=${p.tint} ao=${p.ao} seed=${p.seed}`;
console.log(show(make({})));
console.log(show(make({ paint: { ao: 0.25 } })));
console.log(show(make({ seed: 9, paint: { tint: 7, name: 'r' } })));
console.log(show(make2({})), show(make2({ base: null })), show(make2({ base: { name: 'b', tint: 2 } })));
