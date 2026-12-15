// classes as values: registries of constructors, constructor parameters (`new (n: string) => T`), class identity
// (`x.constructor === C`), instanceof through a constructor value, `C.name`, statics read through a class value
abstract class Screen {
  static count = 0;
  readonly name: string;
  constructor(name: string) { this.name = name; Screen.count++; }
  abstract draw(): string;
}
class MapScreen extends Screen { static title = 'MAP'; draw() { return 'map:' + this.name; } }
class PlayScreen extends Screen { static title = 'PLAY'; draw() { return 'play:' + this.name; } }
type Ctor = new (name: string) => Screen;
const SCREENS: Record<string, Ctor> = { map: MapScreen, play: PlayScreen };
const s = new SCREENS['play']('p1');
console.log(s.draw(), s instanceof PlayScreen, s instanceof MapScreen, s.constructor === PlayScreen, s.constructor === MapScreen);
function make<T extends Screen>(C: new (n: string) => T, n: string): T { return new C(n); }
const m = make(MapScreen, 'm');
console.log(m.draw(), m.name, Screen.count);
const list: Ctor[] = [MapScreen, PlayScreen];
console.log(list.map(C => new C('x').draw()).join(), list.map(C => C.name).join(), list.indexOf(PlayScreen), list.includes(MapScreen));
const byCtor = new Map<Ctor, string>([[MapScreen, 'the map'], [PlayScreen, 'the game']]);
console.log(byCtor.get(s.constructor as Ctor), byCtor.get(MapScreen));
function isA(x: unknown, C: Ctor): boolean { return x instanceof C; }
console.log(isA(s, PlayScreen), isA(s, MapScreen), isA(42, MapScreen));
class Point { constructor(public x = 0, public y = 0) {} len() { return Math.hypot(this.x, this.y); } }
const P: typeof Point = Point;
const p = new P(3, 4);
console.log(p.len(), new P().len(), P.name, p.constructor.name);
const factories = { point: Point } as const;
console.log(new factories.point(6, 8).len());
console.log(Point.name, MapScreen.name, (PlayScreen as Ctor) === SCREENS.play, typeof PlayScreen);
