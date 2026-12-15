// The other module's Img (see p5img_a.ts).
export class Img { readonly h: number; constructor(h = 7) { this.h = h; } describe() { return `b:${this.h}`; } }
export function makeImg(): Img { return new Img(9); }
