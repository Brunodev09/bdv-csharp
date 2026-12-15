// Two modules exporting a class of the same name (separate ES modules may): each keeps its own (phase5_modules.ts).
export class Img { readonly w: number; constructor(w = 30) { this.w = w; } describe() { return `a:${this.w}`; } }
