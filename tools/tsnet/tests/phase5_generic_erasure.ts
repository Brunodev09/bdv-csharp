// tsnet phase 5 (Fold of the Lamb's menus): a generic class named with `any` type arguments somewhere
// (`journalSwitch(from: MenuScreen)` with `MenuScreen<Args = any, Res = any>`) — every instantiation is the same class
// over object; subclasses override with the base's signature (`build(a: { tab?: string })`); an async override of a
// void method; a defaulted parameter before a required one; an override with fewer parameters called through an interface.
abstract class MenuScreen<Args = any, Res = any> {
  args!: Args;
  result: Res | undefined;
  log: string[] = [];
  constructor(readonly id: string) {}
  open(args?: Args): Res | undefined { this.args = (args ?? {}) as Args; this.build(this.args); return this.result; }
  protected abstract build(args: Args): void;
  alt() { this.log.push('alt-base'); }
}
class BuildScreen extends MenuScreen<{ tab?: string }, string> {
  protected build(a: { tab?: string }) { this.result = 'tab=' + (a.tab ?? 'none'); this.log.push('build ' + this.args.tab); }
  async alt() { await Promise.resolve(); this.log.push('alt-async'); console.log('alt done', this.id); }
}
class CountScreen extends MenuScreen<number[], number> {
  protected build(a: number[]) { this.result = a.reduce((s, x) => s + x, 0); }
}
function switchTo(from: MenuScreen, to: MenuScreen) { from.alt(); return to.id + '<-' + from.id; }
const bs = new BuildScreen('build'), cs = new CountScreen('count');
console.log(bs.open({ tab: 'farm' }), cs.open([1, 2, 3]), bs.open(), switchTo(bs, cs), switchTo(cs, bs));
setTimeout(() => console.log(bs.log.join(','), cs.log.join(',')), 0);
function makeClips(mm: { speed?: number } = {}, has: { legs: boolean }) { return (mm.speed ?? 1) * (has.legs ? 2 : 1); }
console.log(makeClips(undefined, { legs: true }), makeClips({ speed: 3 }, { legs: false }));
interface Hittable { hit(info: { amount: number }): number }
class Base implements Hittable { hit(info: { amount: number }) { return info.amount; } }
class Dummy extends Base { hit() { return -1; } }
const hs: Hittable[] = [new Base(), new Dummy()];
console.log(hs.map(h => h.hit({ amount: 5 })).join(','));
