/**
 * Headless stand-in for the 'three' module in Netherreign's simulation build: the few math pieces the simulation side
 * really executes (Color HSL jitter in models/characters/palette.ts, MathUtils.clamp), ported line by line from
 * three.js r186 (src/math/Color.js, ColorManagement.js, MathUtils.js) so values match the real library, plus type-only
 * stand-ins for the scene-graph types the shared contracts (types.ts) mention. Rendering is phase 2 (BdvEngine.Three).
 */
function SRGBToLinear(c: number): number { return (c < 0.04045) ? c * 0.0773993808 : Math.pow(c * 0.9478672986 + 0.0521327014, 2.4); }
function LinearToSRGB(c: number): number { return (c < 0.0031308) ? c * 12.92 : 1.055 * (Math.pow(c, 0.41666)) - 0.055; }
function clamp(value: number, min: number, max: number): number { return Math.max(min, Math.min(max, value)); }
function euclideanModulo(n: number, m: number): number { return ((n % m) + m) % m; }
function hue2rgb(p: number, q: number, t: number): number {
  if (t < 0) t += 1;
  if (t > 1) t -= 1;
  if (t < 1 / 6) return p + (q - p) * 6 * t;
  if (t < 1 / 2) return q;
  if (t < 2 / 3) return p + (q - p) * 6 * (2 / 3 - t);
  return p;
}

export const MathUtils = { clamp, euclideanModulo };

/** RGB in the linear working space (inputs as hex are sRGB, like three.js with ColorManagement enabled). */
export class Color {
  r = 1; g = 1; b = 1;
  constructor(hex?: number) { if (hex !== undefined) this.setHex(hex); }
  setHex(hex: number): this {
    hex = Math.floor(hex);
    this.r = (hex >> 16 & 255) / 255;
    this.g = (hex >> 8 & 255) / 255;
    this.b = (hex & 255) / 255;
    this.r = SRGBToLinear(this.r); this.g = SRGBToLinear(this.g); this.b = SRGBToLinear(this.b);
    return this;
  }
  setRGB(r: number, g: number, b: number): this { this.r = r; this.g = g; this.b = b; return this; }
  setHSL(h: number, s: number, l: number): this {
    h = euclideanModulo(h, 1);
    s = clamp(s, 0, 1);
    l = clamp(l, 0, 1);
    if (s === 0) {
      this.r = this.g = this.b = l;
    } else {
      const p = l <= 0.5 ? l * (1 + s) : l + s - (l * s);
      const q = (2 * l) - p;
      this.r = hue2rgb(q, p, h + 1 / 3);
      this.g = hue2rgb(q, p, h);
      this.b = hue2rgb(q, p, h - 1 / 3);
    }
    return this;
  }
  getHSL(target: { h: number; s: number; l: number }): { h: number; s: number; l: number } {
    const r = this.r, g = this.g, b = this.b;
    const max = Math.max(r, g, b);
    const min = Math.min(r, g, b);
    let hue = 0, saturation = 0;
    const lightness = (min + max) / 2.0;
    if (min === max) {
      hue = 0;
      saturation = 0;
    } else {
      const delta = max - min;
      saturation = lightness <= 0.5 ? delta / (max + min) : delta / (2 - max - min);
      switch (max) {
        case r: hue = (g - b) / delta + (g < b ? 6 : 0); break;
        case g: hue = (b - r) / delta + 2; break;
        case b: hue = (r - g) / delta + 4; break;
      }
      hue /= 6;
    }
    target.h = hue;
    target.s = saturation;
    target.l = lightness;
    return target;
  }
  getHex(): number {
    const r = LinearToSRGB(this.r), g = LinearToSRGB(this.g), b = LinearToSRGB(this.b);
    return Math.round(clamp(r * 255, 0, 255)) * 65536 + Math.round(clamp(g * 255, 0, 255)) * 256 + Math.round(clamp(b * 255, 0, 255));
  }
}

// ── type-only stand-ins (the simulation never creates scene objects) ────────────────────────────────
export interface Object3D { name: string }
export interface Group extends Object3D { }
export interface Mesh extends Object3D { }
export interface Texture { }
export interface Material { }
export interface BufferGeometry { }
export interface Vector3 { x: number; y: number; z: number }
export interface Vector4 { x: number; y: number; z: number; w: number }
export interface Scene extends Object3D { }
export interface Camera extends Object3D { }
export interface WebGLRenderer { }
export interface CanvasTexture extends Texture { }
export interface InstancedMesh extends Mesh { }
export interface Points extends Object3D { }
export interface Sprite extends Object3D { }
export interface Light extends Object3D { }
export interface Color3 { r: number; g: number; b: number }
