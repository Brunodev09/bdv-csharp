// Synthetic WebAudio cases rendered in headless Chrome (OfflineAudioContext) by capture.mjs; each returns the
// rendered AudioBuffer. The tracer records every call, so the same graph replays in C# (WebAudioTrace).
// Post-render reads (analyser data) are recorded with T.read(node, method, Float32Array|Uint8Array).
window.__waCases = (() => {
  const T = window.__waTrace;
  // deterministic noise (no Math.random): an LCG in [-1, 1)
  const noise = (n, seed = 1) => { const a = new Float32Array(n); let s = seed >>> 0; for (let i = 0; i < n; i++) { s = (Math.imul(s, 1664525) + 1013904223) >>> 0; a[i] = s / 2147483648 - 1; } return a; };
  const buf = (ctx, chans, sr) => { const b = ctx.createBuffer(chans.length, chans[0].length, sr); chans.forEach((c, i) => b.copyToChannel(c, i)); return b; };
  const tone = (n, sr, f, amp = 0.5) => { const a = new Float32Array(n); for (let i = 0; i < n; i++) a[i] = amp * Math.sin(2 * Math.PI * f * i / sr); return a; };
  T.read = (node, method, arr) => {
    node[method](arr);
    const f = arr instanceof Float32Array ? arr : Float32Array.from(arr);
    T.ops.push(['read', T.ids.get(node), method, T.blobLen, arr.length, arr instanceof Uint8Array ? 'u8' : 'f32']);
    T.blobs.push(new Float32Array(f)); T.blobLen += f.length;
  };
  // getFrequencyResponse of a BiquadFilterNode / IIRFilterNode: the frequencies and Chrome's magnitude / phase
  T.fresp = (node, hz) => {
    const mag = new Float32Array(hz.length), ph = new Float32Array(hz.length);
    node.getFrequencyResponse(hz, mag, ph);
    T.ops.push(['fresp', T.ids.get(node), T.blobLen, hz.length]);
    for (const b of [hz, mag, ph]) { T.blobs.push(new Float32Array(b)); T.blobLen += b.length; }
  };
  const SR = 48000;
  const C = {};

  // ── oscillators ──
  for (const type of ['sine', 'square', 'sawtooth', 'triangle']) {
    C['osc_' + type] = async () => {
      const oc = new OfflineAudioContext(1, 12000, SR);
      const o = oc.createOscillator(); o.type = type; o.frequency.value = type === 'sine' ? 440 : 233.3;
      o.connect(oc.destination); o.start(0);
      return oc.startRendering();
    };
  }
  C.osc_sr22050 = async () => {
    const oc = new OfflineAudioContext(1, 8000, 22050);
    const o = oc.createOscillator(); o.type = 'sawtooth'; o.frequency.value = 73.42; o.detune.value = -5;
    o.connect(oc.destination); o.start(0);
    return oc.startRendering();
  };
  C.osc_lfo_slow = async () => {   // Lagrange interpolation paths (tiny phase increments)
    const oc = new OfflineAudioContext(2, 24000, SR);
    const a = oc.createOscillator(); a.frequency.value = 0.05;
    const b = oc.createOscillator(); b.frequency.value = 1.9;
    const m = oc.createChannelMerger(2);
    a.connect(m, 0, 0); b.connect(m, 0, 1); m.connect(oc.destination);
    a.start(0); b.start(0);
    return oc.startRendering();
  };
  C.osc_custom = async () => {
    const oc = new OfflineAudioContext(1, 9600, SR);
    const w = oc.createPeriodicWave(new Float32Array([0, 0.2, 0, 0.1]), new Float32Array([0, 1, 0.5, 0.25]));
    const o = oc.createOscillator(); o.setPeriodicWave(w); o.frequency.value = 311;
    o.connect(oc.destination); o.start(0.0011); o.stop(0.15);
    return oc.startRendering();
  };
  C.osc_freq_ramp = async () => {   // a-rate frequency (sample-accurate phase increments)
    const oc = new OfflineAudioContext(1, 24000, SR);
    const o = oc.createOscillator(); o.type = 'triangle';
    o.frequency.setValueAtTime(110, 0); o.frequency.exponentialRampToValueAtTime(1760, 0.4);
    o.connect(oc.destination); o.start(0);
    return oc.startRendering();
  };
  C.osc_fm = async () => {   // audio-rate modulation of frequency and detune
    const oc = new OfflineAudioContext(1, 12000, SR);
    const car = oc.createOscillator(); car.frequency.value = 330;
    const mod = oc.createOscillator(); mod.frequency.value = 55;
    const mg = oc.createGain(); mg.gain.value = 80;
    mod.connect(mg).connect(car.frequency);
    const dm = oc.createOscillator(); dm.frequency.value = 3;
    const dg = oc.createGain(); dg.gain.value = 30;
    dm.connect(dg).connect(car.detune);
    car.connect(oc.destination); car.start(0); mod.start(0); dm.start(0);
    return oc.startRendering();
  };

  // ── AudioParam automation (ConstantSource → destination shows the curve itself) ──
  const autoCase = (fn, len = 9600, rate = SR) => async () => {
    const oc = new OfflineAudioContext(1, len, rate);
    const c = oc.createConstantSource();
    const g = oc.createGain();
    c.connect(g).connect(oc.destination);
    fn(g.gain, oc);
    c.start(0);
    return oc.startRendering();
  };
  C.auto_linear = autoCase(p => { p.setValueAtTime(0.1, 0.01); p.linearRampToValueAtTime(0.9, 0.0731); p.linearRampToValueAtTime(-0.3, 0.15); });
  C.auto_linear_first = autoCase(p => { p.linearRampToValueAtTime(0.25, 0.05); });
  C.auto_exp = autoCase(p => { p.setValueAtTime(0.001, 0.003); p.exponentialRampToValueAtTime(0.8, 0.0621); p.exponentialRampToValueAtTime(0.02, 0.17); });
  C.auto_target = autoCase(p => { p.setValueAtTime(0.9, 0); p.setTargetAtTime(0.1, 0.0213, 0.015); p.setTargetAtTime(0.7, 0.12, 0.004); });
  C.auto_target_ramp = autoCase(p => { p.setTargetAtTime(0.3, 0.01, 0.02); p.linearRampToValueAtTime(1, 0.1); p.setTargetAtTime(0, 0.13, 0.01); p.exponentialRampToValueAtTime(0.5, 0.18); });
  C.auto_curve = autoCase(p => { p.setValueCurveAtTime(new Float32Array([0, 1, 0.25, 0.75, -0.5]), 0.0102, 0.0931); p.linearRampToValueAtTime(0.1, 0.19); });
  C.auto_cancel_hold = autoCase(p => { p.setValueAtTime(0, 0); p.linearRampToValueAtTime(1, 0.1); p.cancelAndHoldAtTime(0.0517); p.setTargetAtTime(0.2, 0.08, 0.01); p.exponentialRampToValueAtTime(0.9, 0.15); p.cancelAndHoldAtTime(0.123); });
  C.auto_cancel_sched = autoCase(p => { p.setValueAtTime(0.5, 0); p.linearRampToValueAtTime(1, 0.1); p.linearRampToValueAtTime(0, 0.15); p.cancelScheduledValues(0.12); });
  C.auto_value_setter = autoCase(p => { p.value = 0.4; p.setValueAtTime(0.4, 0.02); p.linearRampToValueAtTime(0, 0.05); });
  C.auto_delvehold_fade = autoCase((p, oc) => { // Bed.begin / release / play(dur, rel) patterns
    p.setValueAtTime(0, 0); p.linearRampToValueAtTime(1.6, 0 + Math.max(0.05, 0.5));
    p.setValueAtTime(0.3, 0.12 + 0.05); p.linearRampToValueAtTime(0, 0.12 + 0.05 + 0.02);
  }, 48000, 22050);
  C.auto_krate_playbackrate = async () => {  // k-rate params: AudioBufferSource.playbackRate ramp
    const oc = new OfflineAudioContext(1, 12000, SR);
    const s = oc.createBufferSource(); s.buffer = buf(oc, [tone(24000, SR, 500)], SR);
    s.playbackRate.setValueAtTime(1, 0); s.playbackRate.linearRampToValueAtTime(1.7, 0.2);
    s.connect(oc.destination); s.start(0);
    return oc.startRendering();
  };

  // ── buffer sources ──
  C.bufsrc_fast = async () => {
    const oc = new OfflineAudioContext(1, 4000, SR);
    const s = oc.createBufferSource(); s.buffer = buf(oc, [noise(3000, 3)], SR);
    s.connect(oc.destination); s.start(256 / SR);
    return oc.startRendering();
  };
  C.bufsrc_resample = async () => {   // 32 kHz buffer into a 22.05 kHz context (Delvehold's notes)
    const oc = new OfflineAudioContext(1, 6000, 22050);
    const s = oc.createBufferSource(); s.buffer = buf(oc, [noise(6000, 5)], 32000);
    s.connect(oc.destination); s.start(0.01234);
    return oc.startRendering();
  };
  C.bufsrc_rate_detune = async () => {
    const oc = new OfflineAudioContext(1, 8000, SR);
    const s = oc.createBufferSource(); s.buffer = buf(oc, [noise(9000, 7)], 44100);
    s.playbackRate.value = 0.731; s.detune.value = 37;
    s.connect(oc.destination); s.start(0);
    return oc.startRendering();
  };
  C.bufsrc_loop = async () => {
    const oc = new OfflineAudioContext(2, 20000, SR);
    const b = buf(oc, [noise(4000, 9), noise(4000, 11)], SR);
    const s = oc.createBufferSource(); s.buffer = b; s.loop = true; s.loopStart = 0.01013; s.loopEnd = 0.05502;
    s.connect(oc.destination); s.start(0.001, 0.02);
    const s2 = oc.createBufferSource(); s2.buffer = b; s2.loop = true; s2.playbackRate.value = 1.37;
    s2.connect(oc.destination); s2.start(0.1, 0.3 * b.duration);
    return oc.startRendering();
  };
  C.bufsrc_grain = async () => {
    const oc = new OfflineAudioContext(1, 12000, SR);
    const b = buf(oc, [noise(20000, 13)], SR);
    const s = oc.createBufferSource(); s.buffer = b; s.start(0.0123, 0.05, 0.1); s.connect(oc.destination);
    const s2 = oc.createBufferSource(); s2.buffer = b; s2.loop = true; s2.start(0.01, 0.2, 0.15); s2.connect(oc.destination);
    const s3 = oc.createBufferSource(); s3.buffer = b; s3.start(0); s3.stop(0.0777); s3.connect(oc.destination);
    return oc.startRendering();
  };

  // ── biquads ──
  for (const [type, f, q, g] of [['lowpass', 1200, 0.6, 0], ['highpass', 300, 4, 0], ['bandpass', 900, 3, 0], ['lowshelf', 300, 1, -9],
    ['highshelf', 3000, 1, 6], ['peaking', 2500, 1.5, 9], ['notch', 1000, 4, 0], ['allpass', 1000, 1, 0]]) {
    C['biquad_' + type] = async () => {
      const oc = new OfflineAudioContext(1, 9600, SR);
      const s = oc.createBufferSource(); s.buffer = buf(oc, [noise(9600, 17)], SR);
      const fl = oc.createBiquadFilter(); fl.type = type; fl.frequency.value = f; fl.Q.value = q; fl.gain.value = g;
      s.connect(fl).connect(oc.destination); s.start(0);
      return oc.startRendering();
    };
  }
  C.biquad_sweep = async () => {   // sample-accurate coefficients
    const oc = new OfflineAudioContext(1, 19200, SR);
    const s = oc.createBufferSource(); s.buffer = buf(oc, [noise(19200, 19)], SR);
    const fl = oc.createBiquadFilter(); fl.frequency.setValueAtTime(200, 0); fl.frequency.exponentialRampToValueAtTime(6000, 0.35);
    fl.Q.setTargetAtTime(8, 0.1, 0.05);
    s.connect(fl).connect(oc.destination); s.start(0);
    return oc.startRendering();
  };
  C.biquad_lfo_drone = async () => {   // Delvehold drone(): saw → lowpass(lfo on frequency) → gain(lfo on gain)
    const oc = new OfflineAudioContext(2, 44100, 22050);
    const o = oc.createOscillator(); o.type = 'sawtooth'; o.frequency.value = 73.42; o.detune.value = -5;
    const f = oc.createBiquadFilter(); f.type = 'lowpass'; f.frequency.value = 240; f.Q.value = 0.9;
    const l = oc.createOscillator(); l.frequency.value = 0.05; const lg = oc.createGain(); lg.gain.value = 50;
    l.connect(lg); lg.connect(f.frequency); l.start(0);
    const g = oc.createGain(); g.gain.value = 0.3;
    const al = oc.createOscillator(); al.frequency.value = 0.07; const ag = oc.createGain(); ag.gain.value = 0.3 * 0.35;
    al.connect(ag); ag.connect(g.gain); al.start(0);
    o.connect(f); f.connect(g); g.connect(oc.destination); o.start(0);
    return oc.startRendering();
  };
  C.biquad_stereo = async () => {
    const oc = new OfflineAudioContext(2, 9600, 44100);
    const s = oc.createBufferSource(); s.buffer = buf(oc, [noise(9600, 21), noise(9600, 23)], 44100);
    const f = oc.createBiquadFilter(); f.type = 'peaking'; f.frequency.value = 700; f.gain.value = -6; f.detune.value = 120;
    s.connect(f).connect(oc.destination); s.start(0);
    return oc.startRendering();
  };

  // ── panning and mixing ──
  C.panner_mono = async () => {
    const oc = new OfflineAudioContext(2, 9600, SR);
    const s = oc.createBufferSource(); s.buffer = buf(oc, [noise(9600, 25)], SR);
    const p = oc.createStereoPanner(); p.pan.value = -0.37;
    s.connect(p).connect(oc.destination); s.start(0);
    const s2 = oc.createBufferSource(); s2.buffer = buf(oc, [tone(9600, SR, 330)], SR);
    const p2 = oc.createStereoPanner(); p2.pan.setValueAtTime(-1, 0); p2.pan.linearRampToValueAtTime(1, 0.2);
    s2.connect(p2).connect(oc.destination); s2.start(0);
    return oc.startRendering();
  };
  C.panner_stereo = async () => {
    const oc = new OfflineAudioContext(2, 9600, SR);
    const s = oc.createBufferSource(); s.buffer = buf(oc, [noise(9600, 27), noise(9600, 29)], SR);
    const p = oc.createStereoPanner(); p.pan.value = 0.45;
    s.connect(p).connect(oc.destination); s.start(0);
    const s2 = oc.createBufferSource(); s2.buffer = buf(oc, [noise(9600, 31), noise(9600, 33)], SR);
    const p2 = oc.createStereoPanner(); p2.pan.value = -0.8;
    s2.connect(p2).connect(oc.destination); s2.start(0);
    return oc.startRendering();
  };
  C.mix_updown = async () => {   // fan-in, mono→stereo up-mix, stereo→mono down-mix, gains
    const oc = new OfflineAudioContext(2, 9600, SR);
    const mono = oc.createBufferSource(); mono.buffer = buf(oc, [noise(9600, 35)], SR);
    const st = oc.createBufferSource(); st.buffer = buf(oc, [noise(9600, 37), noise(9600, 39)], SR);
    const g = oc.createGain(); g.gain.value = 0.5;
    mono.connect(g); st.connect(g); g.connect(oc.destination);
    const down = oc.createGain(); down.channelCount = 1; down.channelCountMode = 'explicit'; down.gain.value = 0.7;
    st.connect(down); down.connect(oc.destination);
    const m2 = oc.createGain(); m2.gain.value = 0;
    mono.connect(m2); m2.connect(oc.destination);
    mono.start(0); st.start(0.0005);
    return oc.startRendering();
  };

  // ── convolver ──
  const irDecay = (n, seed, t60, sr) => { const a = noise(n, seed); for (let i = 0; i < n; i++) a[i] *= Math.exp(-6.91 * i / sr / t60); return a; };
  C.conv_short_mono = async () => {
    const oc = new OfflineAudioContext(1, 4800, SR);
    const s = oc.createBufferSource(); s.buffer = buf(oc, [noise(2000, 41)], SR);
    const c = oc.createConvolver(); c.buffer = buf(oc, [irDecay(100, 43, 0.01, SR)], SR);
    s.connect(c).connect(oc.destination); s.start(0);
    return oc.startRendering();
  };
  C.conv_long_stereo = async () => {   // multiple FFT stages, normalize on
    const oc = new OfflineAudioContext(2, 72000, SR);
    const s = oc.createBufferSource(); s.buffer = buf(oc, [noise(4800, 45)], SR);
    const c = oc.createConvolver(); c.buffer = buf(oc, [irDecay(48000, 47, 0.8, SR), irDecay(48000, 49, 0.8, SR)], SR);
    s.connect(c).connect(oc.destination); s.start(0.01);
    return oc.startRendering();
  };
  C.conv_nonorm_stereo_in = async () => {
    const oc = new OfflineAudioContext(2, 30000, 22050);
    const s = oc.createBufferSource(); s.buffer = buf(oc, [noise(3000, 51), noise(3000, 53)], 22050);
    const c = oc.createConvolver(); c.normalize = false; c.buffer = buf(oc, [irDecay(12000, 55, 0.3, 22050), irDecay(12000, 57, 0.3, 22050)], 22050);
    s.connect(c).connect(oc.destination); s.start(0);
    return oc.startRendering();
  };

  // ── compressor ──
  C.comp_delvehold = async () => {
    const oc = new OfflineAudioContext(2, 48000, SR);
    const s = oc.createBufferSource();
    const n = 48000, L = new Float32Array(n), R = new Float32Array(n);
    for (let i = 0; i < n; i++) { const t = i / SR, a = t > 0.2 && t < 0.6 ? 1.2 : 0.05; L[i] = a * Math.sin(2 * Math.PI * 220 * t); R[i] = a * Math.sin(2 * Math.PI * 331 * t + 1); }
    s.buffer = buf(oc, [L, R], SR);
    const comp = oc.createDynamicsCompressor();
    comp.threshold.value = -6; comp.knee.value = 5; comp.ratio.value = 12; comp.attack.value = 0.003; comp.release.value = 0.22;
    s.connect(comp).connect(oc.destination); s.start(0);
    return oc.startRendering();
  };
  C.comp_default_mono = async () => {
    const oc = new OfflineAudioContext(2, 24000, 22050);
    const s = oc.createBufferSource(); s.buffer = buf(oc, [noise(24000, 59)], 22050);
    const comp = oc.createDynamicsCompressor();
    s.connect(comp).connect(oc.destination); s.start(0);
    return oc.startRendering();
  };

  // ── analyser (pass-through + reads after the render) ──
  C.analyser = async () => {
    const oc = new OfflineAudioContext(2, 9600, SR);
    const s = oc.createBufferSource(); s.buffer = buf(oc, [tone(9600, SR, 1000, 0.6), noise(9600, 61)], SR);
    const an = oc.createAnalyser(); an.fftSize = 2048; an.smoothingTimeConstant = 0.75;
    s.connect(an).connect(oc.destination); s.start(0);
    const r = await oc.startRendering();
    T.read(an, 'getFloatFrequencyData', new Float32Array(1024));
    T.read(an, 'getByteFrequencyData', new Uint8Array(1024));
    T.read(an, 'getFloatTimeDomainData', new Float32Array(2048));
    T.read(an, 'getByteTimeDomainData', new Uint8Array(2048));
    return r;
  };

  // ── scheduling / onended / disconnect during the render ──
  C.sched_onended = async () => {
    const oc = new OfflineAudioContext(2, 24000, SR);
    const bus = oc.createGain(); bus.connect(oc.destination);
    for (let k = 0; k < 12; k++) {
      const s = oc.createBufferSource(); s.buffer = buf(oc, [tone(2000 + 300 * k, SR, 200 + 50 * k, 0.3)], SR);
      const f = oc.createBiquadFilter(); f.type = 'lowpass'; f.frequency.value = 1500; f.Q.value = 0.6;
      const g = oc.createGain(); g.gain.value = 0.4;
      const p = oc.createStereoPanner(); p.pan.value = -0.6 + 0.1 * k;
      s.connect(f); f.connect(g); g.connect(p); p.connect(bus);
      s.onended = () => { try { s.disconnect(); f.disconnect(); g.disconnect(); p.disconnect(); } catch { /* */ } };
      const t = 0.013 * k + 0.0007;
      s.start(t);
      g.gain.setValueAtTime(0.4, t + 0.02); g.gain.linearRampToValueAtTime(0, t + 0.05); s.stop(t + 0.07);
    }
    return oc.startRendering();
  };

  // ── other nodes ──
  C.delay_krate_arate = async () => {
    const oc = new OfflineAudioContext(2, 9600, SR);
    const s = oc.createBufferSource(); s.buffer = buf(oc, [noise(4000, 63)], SR);
    const d = oc.createDelay(0.1); d.delayTime.value = 0.01234;
    const d2 = oc.createDelay(0.2); d2.delayTime.setValueAtTime(0.002, 0); d2.delayTime.linearRampToValueAtTime(0.03, 0.15);
    const m = oc.createChannelMerger(2);
    s.connect(d).connect(m, 0, 0); s.connect(d2).connect(m, 0, 1); m.connect(oc.destination); s.start(0);
    return oc.startRendering();
  };
  C.waveshaper = async () => {
    const oc = new OfflineAudioContext(1, 4800, SR);
    const s = oc.createBufferSource(); s.buffer = buf(oc, [tone(4800, SR, 220, 0.9)], SR);
    const w = oc.createWaveShaper(); const c = new Float32Array(257); for (let i = 0; i < 257; i++) { const x = i / 128 - 1; c[i] = Math.tanh(3 * x); } w.curve = c;
    s.connect(w).connect(oc.destination); s.start(0);
    return oc.startRendering();
  };
  for (const os of ['2x', '4x']) {
    C['waveshaper_' + os] = async () => {   // oversampled: Chrome's up/down-samplers (4x: a second, FFT-convolved stage)
      const oc = new OfflineAudioContext(2, 9600, SR);
      const s = oc.createBufferSource(); s.buffer = buf(oc, [tone(4800, SR, 1830, 0.95), noise(4800, 79)], SR);
      const w = oc.createWaveShaper(); const c = new Float32Array(1001);
      for (let i = 0; i < 1001; i++) { const x = i / 500 - 1; c[i] = os === '2x' ? Math.tanh(5 * x) : 0.6 * Math.tanh(4 * x) + 0.2; }   // 4x: curve(0) ≠ 0 → the tail never ends
      w.curve = c; w.oversample = os;
      s.connect(w).connect(oc.destination); s.start(0);
      return oc.startRendering();
    };
  }
  C.iir_lowpass = async () => {   // RBJ low-pass as raw IIR coefficients (a0 ≠ 1: the node normalises), stereo, tail after stop
    const oc = new OfflineAudioContext(2, 9600, SR);
    const s = oc.createBufferSource(); s.buffer = buf(oc, [noise(9600, 71), noise(9600, 73)], SR);
    const w0 = 2 * Math.PI * 1200 / SR, al = Math.sin(w0) / (2 * 0.9), cw = Math.cos(w0);
    const f = oc.createIIRFilter([(1 - cw) / 2, 1 - cw, (1 - cw) / 2], [1 + al, -2 * cw, 1 - al]);
    s.connect(f).connect(oc.destination); s.start(0); s.stop(0.1);
    const hz = new Float32Array(64); for (let i = 0; i < 64; i++) hz[i] = i * 400 - 100;   // includes < 0 and > Nyquist (NaN)
    T.fresp(f, hz);
    return oc.startRendering();
  };
  C.iir_order3_ctor = async () => {   // constructor form; feedforward longer than feedback; a ringing tail
    const oc = new OfflineAudioContext(1, 9600, SR);
    const o = oc.createOscillator(); o.type = 'sawtooth'; o.frequency.value = 110;
    const f = new IIRFilterNode(oc, { feedforward: [0.05, 0.1, 0.05, -0.02, 0.01], feedback: [2, -4.2, 3.16, -0.9] });
    o.connect(f).connect(oc.destination); o.start(0); o.stop(0.05);
    const hz = new Float32Array(48); for (let i = 0; i < 48; i++) hz[i] = 10 * Math.pow(1.17, i);
    T.fresp(f, hz);
    return oc.startRendering();
  };
  C.biquad_fresp = async () => {   // getFrequencyResponse for each biquad type
    const oc = new OfflineAudioContext(1, 128, SR);
    const hz = new Float32Array(40); for (let i = 0; i < 40; i++) hz[i] = 20 * Math.pow(1.19, i);
    for (const type of ['lowpass', 'highpass', 'bandpass', 'lowshelf', 'highshelf', 'peaking', 'notch', 'allpass']) {
      const b = oc.createBiquadFilter(); b.type = type; b.frequency.value = 900; b.Q.value = 3.5; b.gain.value = -7; b.detune.value = 30;
      b.connect(oc.destination);
      T.fresp(b, hz);
    }
    return oc.startRendering();
  };
  C.worklet_gain = async () => {   // AudioWorklet: param arrays (1 value when constant, 128 when automated), k-rate, keep-alive
    const oc = new OfflineAudioContext(2, 9600, SR);
    const code = `registerProcessor('wa-gain', class extends AudioWorkletProcessor {
      static get parameterDescriptors() { return [{ name: 'gain', defaultValue: 1, minValue: 0, maxValue: 2 }, { name: 'k', defaultValue: 0.25, automationRate: 'k-rate' }]; }
      process(inputs, outputs, p) {
        const g = p.gain, k = p.k, inp = inputs[0], out = outputs[0];
        for (let c = 0; c < out.length; c++) {
          const o = out[c], x = inp.length ? inp[Math.min(c, inp.length - 1)] : null;
          for (let i = 0; i < o.length; i++) o[i] = (x ? x[i] : 0) * (g.length > 1 ? g[i] : g[0]) + k[0] * (g.length > 1 ? 1 : 0) + (inp.length ? 0 : 0.125);
        }
        return currentFrame < 7000;
      } });`;
    await oc.audioWorklet.addModule(URL.createObjectURL(new Blob([code], { type: 'application/javascript' })));
    const s = oc.createBufferSource(); s.buffer = buf(oc, [noise(4800, 83), noise(4800, 89)], SR);
    const n = new AudioWorkletNode(oc, 'wa-gain', { outputChannelCount: [2], parameterData: { gain: 0.8 } });
    n.parameters.get('gain').setValueAtTime(0.8, 0.02); n.parameters.get('gain').linearRampToValueAtTime(0.1, 0.07);
    s.connect(n).connect(oc.destination); s.start(0); s.stop(0.08);
    return oc.startRendering();
  };
  C.splitter_merger = async () => {
    const oc = new OfflineAudioContext(2, 4800, SR);
    const s = oc.createBufferSource(); s.buffer = buf(oc, [noise(4800, 65), noise(4800, 67)], SR);
    const sp = oc.createChannelSplitter(2), m = oc.createChannelMerger(2);
    const g = oc.createGain(); g.gain.value = 0.5;
    s.connect(sp); sp.connect(g, 1); g.connect(m, 0, 0); sp.connect(m, 0, 1); m.connect(oc.destination); s.start(0);
    return oc.startRendering();
  };
  C.panner_equalpower = async () => {
    const oc = new OfflineAudioContext(2, 4800, SR);
    const s = oc.createBufferSource(); s.buffer = buf(oc, [noise(4800, 69)], SR);
    const p = oc.createPanner(); p.panningModel = 'equalpower'; p.distanceModel = 'inverse'; p.refDistance = 2;
    p.positionX.value = 3; p.positionY.value = 0.5; p.positionZ.value = -4;
    s.connect(p).connect(oc.destination); s.start(0);
    return oc.startRendering();
  };
  C.constant_offset = async () => {
    const oc = new OfflineAudioContext(1, 4800, SR);
    const c = oc.createConstantSource(); c.offset.setValueAtTime(0.2, 0); c.offset.exponentialRampToValueAtTime(0.9, 0.08);
    c.connect(oc.destination); c.start(0.0103); c.stop(0.09);
    return oc.startRendering();
  };
  // ── PannerNode HRTF (Chrome's IRCAM composite database, HRTFPanner crossfades and ITD delay lines) ──
  // one impulse per direction, 0.1 s apart (each HRIR + the convolver latency fits): static, so no crossfade
  const hrtfImpulses = (sr, dirs) => async () => {
    const step = Math.round(0.1 * sr);
    const oc = new OfflineAudioContext(2, step * dirs.length + step, sr);
    const imp = new Float32Array(8); imp[0] = 1;
    dirs.forEach(([az, el, d], k) => {
      const s = oc.createBufferSource(); s.buffer = buf(oc, [imp], sr);
      const p = oc.createPanner(); p.panningModel = 'HRTF'; p.distanceModel = 'inverse'; p.refDistance = 1;
      const a = az * Math.PI / 180, e = el * Math.PI / 180;
      p.positionX.value = d * Math.sin(a) * Math.cos(e); p.positionY.value = d * Math.sin(e); p.positionZ.value = -d * Math.cos(a) * Math.cos(e);
      s.connect(p).connect(oc.destination); s.start(k * step / sr);
    });
    return oc.startRendering();
  };
  // directions off the kernel-index boundaries (every 1.875° of azimuth, 15° of elevation): a direction exactly on one
  // picks either neighbour depending on float rounding, in Chrome and here alike
  const ring = []; for (let az = -180; az < 180; az += 7.5) ring.push([az + 1.1, 0, 1]);
  const ringOff = []; for (let az = -170; az < 180; az += 23.3) ringOff.push([az, 0, 1]);
  const elev = []; for (const el of [-44, -31.3, -16, 14.2, 29.5, 44.7, 59.1, 74.4, 89.5, 90, -40, 7, 22.5, 52, 81]) for (const az of [0.3, 37, 90.5, 145, -120.4]) elev.push([az, el, 1]);
  C.hrtf_ring_48k = hrtfImpulses(48000, ring);
  C.hrtf_ring_off_48k = hrtfImpulses(48000, ringOff);
  C.hrtf_elev_48k = hrtfImpulses(48000, elev);
  C.hrtf_ring_44k = hrtfImpulses(44100, ringOff.concat([[0.4, 0, 1], [90.9, 0, 1], [-89.2, 0, 1], [179.1, 0, 1]]));
  C.hrtf_elev_44k = hrtfImpulses(44100, elev.slice(0, 30));
  C.hrtf_moving_48k = async () => {   // a source circling the head: kernel changes cross-fade, delays interpolate
    const sr = 48000, n = sr * 2;
    const oc = new OfflineAudioContext(2, n, sr);
    const s = oc.createBufferSource(); s.buffer = buf(oc, [noise(n, 77).map(v => v * 0.3)], sr);
    const p = oc.createPanner(); p.panningModel = 'HRTF'; p.refDistance = 1;
    for (let q = 0; q < n / 128; q++) {
      const t = q * 128 / sr, a = t * Math.PI * 1.3, e = 0.4 * Math.sin(t * 3);
      p.positionX.setValueAtTime(2 * Math.sin(a) * Math.cos(e), t); p.positionY.setValueAtTime(2 * Math.sin(e), t); p.positionZ.setValueAtTime(-2 * Math.cos(a) * Math.cos(e), t);
    }
    s.connect(p).connect(oc.destination); s.start(0);
    return oc.startRendering();
  };
  C.hrtf_stereo_cone = async () => {   // stereo input, listener turned, distance + cone gains
    const sr = 48000, n = 24000;
    const oc = new OfflineAudioContext(2, n, sr);
    const s = oc.createBufferSource(); s.buffer = buf(oc, [tone(n, sr, 330, 0.4), noise(n, 5).map(v => v * 0.2)], sr);
    const p = oc.createPanner(); p.panningModel = 'HRTF'; p.distanceModel = 'exponential'; p.refDistance = 1.5; p.rolloffFactor = 1.3;
    p.coneInnerAngle = 60; p.coneOuterAngle = 200; p.coneOuterGain = 0.2;
    p.positionX.value = -3; p.positionY.value = 1; p.positionZ.value = -2;
    p.orientationX.value = 1; p.orientationY.value = 0; p.orientationZ.value = 0.3;
    oc.listener.forwardX.value = 0.3; oc.listener.forwardZ.value = -1;
    s.connect(p).connect(oc.destination); s.start(0);
    return oc.startRendering();
  };
  return C;
})();
