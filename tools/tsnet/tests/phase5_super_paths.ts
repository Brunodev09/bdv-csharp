// tsnet phase 5 (Fold of the Lamb's CardMaterial): a constructor with an early super path — `if (!o) { super(); return; }`
// before the main `super({ … })` (clone() calls `new this.constructor()`), locals computed before the main super used
// after it, field initialisers running on both paths.
class Material {
  name = 'mat';
  params: string;
  constructor(p?: { uniforms?: Record<string, number>; transparent?: boolean }) { this.params = JSON.stringify(p ?? null); }
  clone(): Material { return new (this.constructor as any)(); }
}
class CardMat extends Material {
  tag = 'card';
  k = 0;
  constructor(o?: { k?: number; alpha?: number }) {
    if (!o) { super(); return; }
    const k = o.k ?? 2;
    const a = (o.alpha ?? 1) * 0.5;
    super({ uniforms: { k, a }, transparent: a < 1 });
    this.k = k;
    this.name = 'card' + k;
  }
}
const m = new CardMat({ k: 3 }), m0 = new CardMat(), c = m.clone() as CardMat;
console.log(m.name, m.tag, m.k, m.params);
console.log(m0.name, m0.tag, m0.k, m0.params);
console.log(c instanceof CardMat, c.tag, c.params);
class Two extends Material {
  constructor(n: number) {
    if (n < 0) { super(); this.name = 'neg'; return; }
    const sq = n * n;
    super({ uniforms: { sq } });
    this.name = 'sq' + sq;
  }
}
console.log(new Two(-1).name, new Two(4).name, new Two(4).params);
