// world model for sim_modules: entities, spatial hash, exported enum + class + functions
import { Rng, fnv } from './rng';
export enum Kind { Sheep = 'sheep', Wolf = 'wolf', Grass = 'grass' }
export interface Ent { id: number; kind: Kind; x: number; y: number; energy: number }
export const SIZE = 12;
export class World {
  ents: Ent[] = [];
  private nextId = 1;
  tick = 0;
  constructor(readonly rng: Rng) {}
  spawn(kind: Kind, x: number, y: number, energy = 10): Ent { const e = { id: this.nextId++, kind, x, y, energy }; this.ents.push(e); return e; }
  at(x: number, y: number, kind?: Kind): Ent[] { return this.ents.filter(e => e.x === x && e.y === y && (kind === undefined || e.kind === kind)); }
  count(kind: Kind): number { return this.ents.reduce((n, e) => n + (e.kind === kind ? 1 : 0), 0); }
  hash(): string { return fnv(this.ents.map(e => `${e.id}${e.kind[0]}${e.x},${e.y},${e.energy}`).join(';')); }
}
export function wrap(v: number): number { return ((v % SIZE) + SIZE) % SIZE; }
