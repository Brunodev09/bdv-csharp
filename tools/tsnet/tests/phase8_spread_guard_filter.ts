// tsnet phase 8 (Delvehold's expedition result after a wipe): `{ ...s, dead: true }` of an interface value builds an object
// of the same shape (a structural MemberSummary), filtered with a type predicate `(m): m is MemberSummary => !!m` into a
// MemberSummary[] — JS never checks, so every element passes as a MemberSummary (a hard C# cast threw).
interface Appearance { hair: string; skin: number }
interface MemberSummary { id: number; name: string; level: number; appearance: Appearance; dead: boolean; location: string; statuses: string[] }
const summaries: MemberSummary[] = [
  { id: 1, name: 'Lowell', level: 2, appearance: { hair: 'brown', skin: 3 }, dead: false, location: 'base', statuses: [] },
  { id: 2, name: 'Liana', level: 1, appearance: { hair: 'red', skin: 1 }, dead: false, location: 'dungeon', statuses: ['tired'] },
];
const exp = [{ memberId: 1, dead: true, name: 'Lowell' }, { memberId: 2, dead: false, name: 'Liana' }, { memberId: 9, dead: true, name: 'Ghost' }];
const party: MemberSummary[] = exp.map(x => {
  const s = summaries.find(m => m.id === x.memberId);
  return s ? { ...s, dead: x.dead || s.dead } : null;
}).filter((m): m is MemberSummary => !!m);
console.log(party.length, party.map(m => `${m.name}:${m.dead}:${m.level}:${m.appearance.hair}:${m.statuses.length}`).join(' '));
const alive = party.filter(m => !m.dead).length;
console.log('alive', alive, JSON.stringify(party[0]));
// the copy is a new object; the original keeps its own value
console.log('orig', summaries[0].dead, party[0] === summaries[0], party[1].appearance === summaries[1].appearance);
function card(m: MemberSummary): string { return `${m.name}${m.dead ? ' (dead)' : ''} lv${m.level}`; }
console.log(party.map(card).join(', '));
// the same through a function parameter typed as the interface, and an array of the spread type assigned directly
const more: MemberSummary[] = summaries.map(s => ({ ...s, level: s.level + 1 }));
console.log(more.map(card).join(', '));
const one: MemberSummary = { ...summaries[1], location: 'base' };
console.log(card(one), one.location, summaries[1].location);
