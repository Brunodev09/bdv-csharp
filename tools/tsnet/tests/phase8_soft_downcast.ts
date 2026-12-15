// tsnet phase 8 (Nova Roma's raid): `(a as Citizen).st` on an Actor that is a Creature — a type assertion JS never checks,
// used as a duck test. A sibling class's member reads undefined; nothing throws.
abstract class Actor { hp = 10; abstract kind(): string; }
class CitizenState { id = 'c1'; }
class Citizen extends Actor { st = new CitizenState(); kind() { return 'citizen'; } }
class Creature extends Actor { def = { name: 'wolf' }; kind() { return 'creature'; } }
const player = new Citizen();
function colorOf(a: Actor, crit: boolean): string {
  const col = a === player ? '#ff5a4a' : (a as Citizen).st ? '#ffb070' : crit ? '#ffd040' : '#ffffff';
  return col;
}
const cz = new Citizen(), cr = new Creature();
console.log(colorOf(player, false), colorOf(cz, false), colorOf(cr, false), colorOf(cr, true));
function stId(a: Actor): string { return (a as Citizen).st?.id ?? 'none'; }
console.log(stId(cz), stId(cr));
console.log((cr as unknown as Citizen).st === undefined, (cz as Actor as Citizen).st.id, ((cr as Actor) as Citizen).hp);
// a local holding the assertion: its members read through the same type test
function describe(a: Actor): string { const ci = a as Citizen; return `${a.kind()} ${ci.st ? ci.st.id : '-'} ${ci.hp}`; }
console.log(describe(cz), describe(cr));
