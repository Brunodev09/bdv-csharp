// Test vectors for tools/check_audio_codecs.cs: MP3 files covering every MPEG-1/2/2.5 Layer III mode the decoder
// handles, encoded with lamejs (LGPL, used only to make test files — never shipped), plus crafted variants.
//
//   node tools/baselines/codecs/make_vectors.mjs [lamejs.js]
//
// lamejs is read from MALLEUS's tools/tts node_modules by default. Its Mp3Encoder hard-codes plain stereo and no bit
// reservoir, so this script loads a patched copy (written to the OS temp dir) that exposes mode / reservoir / VBR /
// Xing+LAME tag settings. Output: tools/baselines/codecs/files/*.mp3 (deterministic: same lamejs → same bytes).
import fs from 'fs';
import os from 'os';
import path from 'path';
import { fileURLToPath, pathToFileURL } from 'url';

const here = path.dirname(fileURLToPath(import.meta.url));
const lamePath = process.argv[2] || '/Users/brunogiannotti/Desktop/Work/bdv-architect/malleus/tools/tts/node_modules/@breezystack/lamejs/dist/lamejs.js';
const patched = path.join(os.tmpdir(), `lame_vectors_${process.pid}.mjs`);
fs.writeFileSync(patched, 'function linear_int(a, b, m) { return a + m * (b - a); }\n' + fs.readFileSync(lamePath, 'utf8').replace(/new int\[(\d+)\]\(\)/g, 'new Int32Array($1)') + `
export function makeEncoder(channels, sampleRate, kbps, o = {}) {
  var z = new ar(), u0 = new ur(), W = new tr(), Q = new vr(), D = new rr(), g = new sr(), f0 = new ir(), A = new hr(), m = new or(), O = new br(), s0 = new _r(), K = new nr(), t0 = new fr(), U = new mr();
  z.setModules(W, Q, D, g, f0, A, m, O, U), Q.setModules(W, U, m, A), O.setModules(Q, m), D.setModules(z), f0.setModules(Q, s0, g, K), g.setModules(K, s0, z.enc.psy), s0.setModules(Q), K.setModules(g), A.setModules(z, Q, m), u0.setModules(t0, U), t0.setModules(m, O, D);
  var R = z.lame_init();
  R.num_channels = channels; R.in_samplerate = sampleRate; R.out_samplerate = sampleRate; R.brate = kbps;
  R.mode = o.mode === 'joint' ? lr.JOINT_STEREO : o.mode === 'mono' ? lr.MONO : lr.STEREO;
  R.quality = o.quality ?? 3; R.bWriteVbrTag = !!o.tag; R.disable_reservoir = !o.reservoir; R.write_id3tag_automatic = false;
  if (o.vbr) { R.VBR = u1[o.vbr]; R.VBR_q = o.vbrq ?? 4; if (o.vbr === 'vbr_abr') R.VBR_mean_bitrate_kbps = kbps; }
  z.lame_init_params(R);
  var cap = 0 | 1.25 * 1152 * 64 + 7200, d = ua(cap);
  const bytes = (n) => new Uint8Array(new Int8Array(d.subarray(0, n)).buffer.slice(0));
  return {
    gfp: R,
    encode(l, r) { if (channels == 1) r = l; return bytes(z.lame_encode_buffer(R, l, r, l.length, d, 0, cap)); },
    flush() { return bytes(z.lame_encode_flush(R, d, 0, cap)); },
    tagFrame() { var buf = ua(4096); var n = A.getLameTagFrame(R, buf); return n > 0 ? new Uint8Array(new Int8Array(buf.subarray(0, n)).buffer.slice(0)) : null; },
  };
}
`);
const { makeEncoder } = await import(pathToFileURL(patched).href);
fs.unlinkSync(patched);

// deterministic test signal: silence → tones → castanet clicks (short blocks) → loud noise (linbits) → stereo motion
function signal(sr, seconds, stereo, seed = 1) {
  const n = Math.round(sr * seconds), L = new Float64Array(n), R = new Float64Array(n);
  let s = seed >>> 0; const rnd = () => ((s = (Math.imul(s, 1664525) + 1013904223) >>> 0) / 4294967296);
  for (let i = 0; i < n; i++) {
    const t = i / sr; let l = 0, r = 0;
    if (t > 0.1) { const f = 220 + 180 * Math.sin(t * 1.3); l += 0.25 * Math.sin(2 * Math.PI * f * t) + 0.12 * Math.sin(2 * Math.PI * 3.01 * f * t); r += 0.22 * Math.sin(2 * Math.PI * f * 1.5 * t + 0.4); }
    const ph = t % 0.25; if (t > 0.5 && ph < 0.012) { const e = Math.exp(-ph * 600); const c = (rnd() * 2 - 1) * e * 0.9; l += c; r += c * 0.7; }
    if (t > 1.2 && t < 1.45) { const nz = (rnd() * 2 - 1) * 0.95; l += nz; r += nz * (rnd() < 0.5 ? 1 : -0.8); }
    if (t > 1.5) { const pan = 0.5 + 0.5 * Math.sin(t * 9); const v = 0.4 * Math.sin(2 * Math.PI * 660 * t) * (0.6 + 0.4 * Math.sin(t * 31)); l += v * (1 - pan); r += v * pan; }
    L[i] = l; R[i] = stereo ? r : l;
  }
  const q = (a) => Int16Array.from(a, v => Math.max(-32768, Math.min(32767, Math.round(v * 32767))));
  return [q(L), q(R)];
}

function encodeRaw(sr, ch, kbps, o) {
  const [l, r] = signal(sr, o.seconds ?? 2.0, ch === 2, o.seed ?? 7);
  const e = makeEncoder(ch, sr, kbps, { ...o, tag: false });
  const parts = []; const step = 1152 * 4;
  for (let i = 0; i < l.length; i += step) parts.push(e.encode(l.subarray(i, i + step), r.subarray(i, i + step)));
  parts.push(e.flush());
  return { mp3: Buffer.concat(parts.map(p => Buffer.from(p))), delay: e.gfp.encoder_delay, padding: e.gfp.encoder_padding };
}
function encode(name, sr, ch, kbps, o = {}) {
  let { mp3, delay, padding } = encodeRaw(sr, ch, kbps, o);
  if (o.vbrMix) {
    // lamejs has no VBR loop: build a real VBR stream from frame-aligned CBR encodes (no reservoir, so every frame is
    // self-contained) — frame i comes from one of the bitrates, chosen by a fixed pattern
    const encs = o.vbrMix.map(k => encodeRaw(sr, ch, k, { ...o, reservoir: false }).mp3);
    const fr = encs.map(b => { const a = []; headers(b, (p, h, size) => a.push(b.subarray(p, p + size))); return a; });
    const n = Math.min(...fr.map(a => a.length)), pick = [];
    for (let i = 0; i < n; i++) pick.push(fr[(i * 7 + (i >> 3)) % fr.length][i]);
    mp3 = Buffer.concat(pick);
  }
  if (o.tag) mp3 = Buffer.concat([xingFrame(mp3, o.vbrMix ? 'Xing' : 'Info', delay, padding, o.vbrMix ? 4 : 1), mp3]);
  return mp3;
}

// A Xing/Info frame with a LAME extension (what LAME writes at the start of a file): frame count, byte count, TOC,
// encoder delay and padding — the gapless information decoders use to trim the stream.
function xingFrame(mp3, tagName, delay, padding, vbrMethod) {
  const frames = []; headers(mp3, (p, h, size) => frames.push([p, size]));
  const h0 = mp3.readUInt32BE(frames[0][0]);
  const ver = (h0 >>> 19) & 3, sri = (h0 >>> 10) & 3, mono = ((h0 >>> 6) & 3) === 3;
  const SR = { 3: [44100, 48000, 32000], 2: [22050, 24000, 16000], 0: [11025, 12000, 8000] }[ver][sri];
  const BRS = ver === 3 ? [0, 32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320] : [0, 8, 16, 24, 32, 40, 48, 56, 64, 80, 96, 112, 128, 144, 160];
  const side = ver === 3 ? (mono ? 17 : 32) : (mono ? 9 : 17);
  let bri = 1, size = 0;
  for (; bri < 15; bri++) { size = Math.floor((ver === 3 ? 144 : 72) * BRS[bri] * 1000 / SR); if (size >= 4 + side + 120 + 36) break; }
  const f = Buffer.alloc(size);
  f.writeUInt32BE(((((h0 & ~(0xf << 12)) | (bri << 12)) & ~(1 << 9)) | (1 << 16)) >>> 0, 0);   // no padding, no CRC
  let q = 4 + side;
  f.write(tagName, q); q += 4; f.writeUInt32BE(0x0f, q); q += 4;
  f.writeUInt32BE(frames.length, q); q += 4;
  const total = mp3.length + size; f.writeUInt32BE(total, q); q += 4;
  for (let i = 0; i < 100; i++) { const fi = Math.min(frames.length - 1, Math.floor(i / 100 * frames.length)); f[q + i] = Math.min(255, Math.floor(256 * (frames[fi][0] + size) / total)); } q += 100;
  f.writeUInt32BE(100 - 4 * 10, q); q += 4;
  f.write('LAME3.100', q); q += 9;
  f[q++] = (0 << 4) | vbrMethod; f[q++] = 0; q += 4 /* peak */ + 2 + 2; f[q++] = 0; f[q++] = 0;
  f[q++] = (delay >> 4) & 255; f[q++] = ((delay & 15) << 4) | ((padding >> 8) & 15); f[q++] = padding & 255;
  return f;
}
const out = path.join(here, 'files');
fs.mkdirSync(out, { recursive: true });
const put = (name, b) => { fs.writeFileSync(path.join(out, name + '.mp3'), b); console.log(name.padEnd(26), b.length, 'bytes'); };
const V = [
  ['m1_44k_joint_res', 44100, 2, 128, { mode: 'joint', reservoir: true }],
  ['m1_48k_stereo_res', 48000, 2, 192, { mode: 'stereo', reservoir: true }],
  ['m1_32k_mono', 32000, 1, 64, { mode: 'mono' }],
  ['m1_44k_mono_320', 44100, 1, 320, { mode: 'mono', reservoir: true }],
  ['m2_24k_mono_res', 24000, 1, 48, { mode: 'mono', reservoir: true }],
  ['m2_22k_joint_res', 22050, 2, 64, { mode: 'joint', reservoir: true }],
  ['m2_16k_mono', 16000, 1, 32, { mode: 'mono', reservoir: true }],
  ['m25_8k_mono', 8000, 1, 16, { mode: 'mono', reservoir: true }],
  ['m25_11k_joint', 11025, 2, 32, { mode: 'joint', reservoir: true }],
  ['m25_12k_mono', 12000, 1, 24, { mode: 'mono' }],
  ['vbr_44k_joint_tag', 44100, 2, 128, { mode: 'joint', vbrMix: [96, 128, 192, 64], tag: true }],
  ['vbr_24k_mono_tag', 24000, 1, 40, { mode: 'mono', vbrMix: [32, 40, 64], tag: true }],
  ['vbr_44k_joint_notag', 44100, 2, 128, { mode: 'joint', vbrMix: [128, 160, 112] }],
  ['cbr_48k_info_tag', 48000, 2, 128, { mode: 'joint', reservoir: true, tag: true }],
];
for (const [name, sr, ch, kbps, o] of V) put(name, encode(name, sr, ch, kbps, o));

// ID3v2 (with an unsynchronised-looking payload and padding) + ID3v1 around a CBR stream
{
  const core = encode('id3', 44100, 2, 128, { mode: 'joint', reservoir: true, seconds: 1.0 });
  const frame = Buffer.concat([Buffer.from('TIT2'), Buffer.from([0, 0, 0, 12, 0, 0, 0]), Buffer.from('test vector')]);
  const body = Buffer.concat([frame, Buffer.alloc(300)]);
  const sz = body.length, syn = Buffer.from([(sz >> 21) & 127, (sz >> 14) & 127, (sz >> 7) & 127, sz & 127]);
  const id3v2 = Buffer.concat([Buffer.from('ID3'), Buffer.from([3, 0, 0]), syn, body]);
  const id3v1 = Buffer.alloc(128); id3v1.write('TAG'); id3v1.write('vector', 3);
  put('id3_44k_joint', Buffer.concat([id3v2, core, id3v1]));
}

// crafted: intensity stereo (MPEG-1) — every joint-stereo frame of a joint file gets mode_extension |= 1 (MS + IS).
// Still a valid stream (scalefactor parsing doesn't depend on the IS bit in MPEG-1); decodes to different audio.
function headers(b, fn) {
  let p = 0;
  while (p + 4 <= b.length) {
    const h = b.readUInt32BE(p);
    if ((h >>> 21) !== 0x7ff) { p++; continue; }
    const ver = (h >>> 19) & 3, layer = (h >>> 17) & 3, bri = (h >>> 12) & 15, sri = (h >>> 10) & 3, pad = (h >>> 9) & 1;
    if (layer !== 1 || bri === 0 || bri === 15 || sri === 3 || ver === 1) { p++; continue; }
    const SR = { 3: [44100, 48000, 32000], 2: [22050, 24000, 16000], 0: [11025, 12000, 8000] }[ver][sri];
    const BR = (ver === 3 ? [0, 32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320] : [0, 8, 16, 24, 32, 40, 48, 56, 64, 80, 96, 112, 128, 144, 160])[bri] * 1000;
    const size = Math.floor((ver === 3 ? 144 : 72) * BR / SR) + pad;
    fn(p, h, size); p += size;
  }
}
{
  const b = Buffer.from(fs.readFileSync(path.join(out, 'm1_44k_joint_res.mp3')));
  headers(b, (p, h) => { if (((h >>> 6) & 3) === 1) b[p + 3] |= 0x10; });
  put('crafted_m1_is', b);
  const c = Buffer.from(fs.readFileSync(path.join(out, 'm2_22k_joint_res.mp3')));
  headers(c, (p, h) => { if (((h >>> 6) & 3) === 1) c[p + 3] |= 0x10; });
  put('crafted_m2_is', c);
}
