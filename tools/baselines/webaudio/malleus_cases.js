// Real MALLEUS audio through MALLEUS's own Web Audio graphs (its dev server on :5240 serves the TS modules): recipe
// sounds rendered by the game's DSP (src/audio/render.ts), its procedural zone impulse responses (src/audio/reverb.ts
// makeIR, the ZoneReverb A/B convolver pair and its crossfades), and the voice graph of src/audio/voices.ts rebuilt on
// an OfflineAudioContext — gain → air low-pass → PannerNode ('HRTF' near / 'equalpower' far, inverse distance) →
// distance/occlusion fade → bus, send → zone reverb → sfx bus — into the kernel's master (src/game/audio.ts:
// master → muffle low-pass → compressor(−10 dB, 3:1) → destination). Random jitter is fixed so Chrome and the replay
// see the same calls. Captured by capture.mjs --malleus; replayed by tools/check_webaudio.cs.
window.__waMalleusInit = async () => {
  const Rv = await import('/src/audio/reverb.ts');
  const Rr = await import('/src/audio/render.ts');
  const Rc = await import('/src/audio/recipes/index.ts');
  const recipeBuf = (oc, id, v) => {
    const rec = Rc.RECIPE.get(id);
    if (!rec) throw new Error('no recipe ' + id);
    const r = Rr.renderRecipe(rec, v);
    const b = oc.createBuffer(r.chans.length, r.chans[0].length, r.sr);
    r.chans.forEach((c, i) => b.copyToChannel(c, i));
    return b;
  };
  // the kernel (src/game/audio.ts start())
  const kernel = (oc) => {
    const master = oc.createGain(); master.gain.value = 0.85;
    const lp = oc.createBiquadFilter(); lp.type = 'lowpass'; lp.frequency.value = 20000;
    const comp = oc.createDynamicsCompressor(); comp.threshold.value = -10; comp.ratio.value = 3;
    master.connect(lp); lp.connect(comp); comp.connect(oc.destination);
    const buses = {};
    for (const b of ['sfx', 'ambience', 'music', 'voice', 'ui']) { const g = oc.createGain(); g.gain.value = b === 'music' ? 0.6 : 1; g.connect(master); buses[b] = g; }
    return { master, lp, comp, buses };
  };
  const farFade = (d, max) => { const s = max * 0.7; if (d <= s) return 1; if (d >= max) return 0; const u = (d - s) / (max - s); return 1 - u * u * (3 - 2 * u); };
  const airCut = (d) => Math.max(900, Math.min(20000, 20000 * Math.exp(-d / 350)));
  // one voices.ts voice (static or moving position), started at t
  const voice = (oc, K, reverb, buf, t, o) => {
    const g = oc.createGain(); g.gain.value = o.vol ?? 1;
    let node = g;
    const fade = oc.createGain();
    if (o.pos) {
      const d = Math.hypot(o.pos.x, o.pos.y, o.pos.z);
      const air = oc.createBiquadFilter(); air.type = 'lowpass'; air.Q.value = 0.5; air.frequency.value = airCut(d) * (o.occl ? 0.06 : 1);
      node.connect(air); node = air;
      const pn = oc.createPanner();
      pn.panningModel = d < 60 ? 'HRTF' : 'equalpower'; pn.distanceModel = 'inverse'; pn.refDistance = o.ref ?? 3; pn.rolloffFactor = 1; pn.maxDistance = 1e6;
      pn.positionX.value = o.pos.x; pn.positionY.value = o.pos.y; pn.positionZ.value = o.pos.z;
      if (o.move) for (let q = 1; q * 128 / oc.sampleRate < o.move.dur; q++) {
        const tt = t + q * 128 / oc.sampleRate, p = o.move.at(q * 128 / oc.sampleRate);
        pn.positionX.setValueAtTime(p.x, tt); pn.positionY.setValueAtTime(p.y, tt); pn.positionZ.setValueAtTime(p.z, tt);
      }
      node.connect(pn); node = pn;
      fade.gain.value = farFade(d, o.max ?? 120) * (o.occl ?? 1);
      if (o.occlAt) { fade.gain.setTargetAtTime(o.occlAt[1], o.occlAt[0], 0.08); air.frequency.setTargetAtTime(500, o.occlAt[0], 0.08); }
    } else if (o.pan) { const sp = oc.createStereoPanner(); sp.pan.value = o.pan; node.connect(sp); node = sp; }
    node.connect(fade); fade.connect(K.buses[o.bus ?? 'sfx']);
    if (o.send) { const sg = oc.createGain(); sg.gain.value = o.send; g.connect(sg); sg.connect(reverb.input); }
    const src = oc.createBufferSource(); src.buffer = buf; src.loop = !!o.loop; src.playbackRate.value = o.rate ?? 1;
    src.connect(g); src.start(t, o.offset ?? 0); if (o.stop) src.stop(o.stop);
    if (o.stopFade) { fade.gain.cancelScheduledValues(o.stopFade[0]); fade.gain.setValueAtTime(fade.gain.value, o.stopFade[0]); fade.gain.linearRampToValueAtTime(0, o.stopFade[0] + o.stopFade[1]); }
    return src;
  };
  window.__waMalleus = {
    // footsteps, a door, crows and a bell around the listener in the village zone, then into the church
    ml_village_voices: async () => {
      const sr = 48000, oc = new OfflineAudioContext(2, sr * 3, sr);
      const K = kernel(oc);
      const reverb = new Rv.ZoneReverb(oc); reverb.output.connect(K.buses.sfx); reverb.set('village', 0);
      const plays = [
        ['fs_dirt', 2, 0.0, { pos: { x: 0.3, y: -1.5, z: -0.2 }, vol: 0.7, send: 0.1 }],
        ['fs_dirt', 11, 0.35, { pos: { x: -0.3, y: -1.5, z: -0.2 }, vol: 0.7, send: 0.1 }],
        ['door_open', 0, 0.5, { pos: { x: 4, y: 0, z: -3 }, send: 0.3 }],
        ['crow_caw', 1, 0.9, { pos: { x: -25, y: 12, z: -40 }, send: 0.4, max: 150 }],
        ['dog_bark', 0, 1.3, { pos: { x: 70, y: 0, z: 10 }, send: 0.25 }],
        ['ui_open', 0, 1.6, { bus: 'ui', vol: 0.8 }],
        ['bell_church', 0, 1.9, { pos: { x: 10, y: 25, z: -60 }, send: 0.5, max: 400, ref: 20 }],
      ];
      for (const [id, v, t, o] of plays) { try { voice(oc, K, reverb, recipeBuf(oc, id, v), t, o); } catch (e) { console.warn(String(e)); } }
      reverb.set('church', 1.2);   // (scheduled at currentTime 0: the A/B crossfade runs with the render)
      return oc.startRendering();
    },
    // a moving HRTF source (a horse passing) with occlusion closing in, and a stop fade
    ml_moving_occluded: async () => {
      const sr = 48000, oc = new OfflineAudioContext(2, sr * 2.5, sr);
      const K = kernel(oc);
      const reverb = new Rv.ZoneReverb(oc); reverb.output.connect(K.buses.sfx); reverb.set('forest', 0);
      const at = (t) => ({ x: -12 + 10 * t, y: 0, z: -4 });
      try { voice(oc, K, reverb, recipeBuf(oc, 'fs_hoof', 1), 0, { pos: at(0), move: { dur: 2.4, at }, loop: true, send: 0.3, occlAt: [1.2, 0.4], stopFade: [2.0, 0.3] }); } catch (e) { console.warn(String(e)); }
      try { voice(oc, K, reverb, recipeBuf(oc, 'whisper', 0), 0.2, { pos: { x: 1, y: 0.3, z: 0.5 }, vol: 1.5, send: 0.25, bus: 'voice', ref: 9 }); } catch (e) { console.warn(String(e)); }
      return oc.startRendering();
    },
    // MALLEUS's zone impulse responses (makeIR) through convolvers with normalize = false, crossfaded the way
    // ZoneReverb.set() does (setTargetAtTime to the zone's wet level, tc = fade / 3) at 1.2 s and 2.4 s
    // (the tracer can't follow calls made inside suspend() handlers, so the three zones get a convolver each)
    ml_zone_reverbs: async () => {
      const sr = 48000, oc = new OfflineAudioContext(2, sr * 4, sr);
      const K = kernel(oc);
      const input = oc.createGain(), output = oc.createGain(); output.connect(K.buses.sfx);
      const zone = (z) => {
        const [l, r] = Rv.makeIR(z, sr); const b = oc.createBuffer(2, l.length, sr); b.copyToChannel(l, 0); b.copyToChannel(r, 1);
        const conv = oc.createConvolver(); conv.normalize = false; conv.buffer = b; const g = oc.createGain(); g.gain.value = 0;
        input.connect(conv); conv.connect(g); g.connect(output); return g;
      };
      const gi = zone('interior'), gc = zone('cave'), gch = zone('church');
      gi.gain.setTargetAtTime(Rv.ZONES.interior.wet, 0, 0.02);
      gc.gain.setTargetAtTime(Rv.ZONES.cave.wet, 1.2, 1.0 / 3); gi.gain.setTargetAtTime(0, 1.2, 1.0 / 3);
      gch.gain.setTargetAtTime(Rv.ZONES.church.wet, 2.4, 0.6 / 3); gc.gain.setTargetAtTime(0, 2.4, 0.6 / 3);
      const imp = oc.createBuffer(1, 64, sr); imp.getChannelData(0)[0] = 1;
      for (let k = 0; k < 6; k++) { const s = oc.createBufferSource(); s.buffer = imp; s.connect(input); s.start(k * 0.6); }
      try { voice(oc, K, { input }, recipeBuf(oc, 'door_close', 1), 1.0, { pos: { x: 2, y: 0, z: -2 }, send: 0.6 }); } catch (e) { console.warn(String(e)); }
      return oc.startRendering();
    },
    // an ambience bed (looping, low-passed, gain glides) and a wind layer, as ambience.ts builds them
    ml_ambience_beds: async () => {
      const sr = 48000, oc = new OfflineAudioContext(2, sr * 3, sr);
      const K = kernel(oc);
      const out = K.buses.ambience;
      const mkBed = (id, base, positional) => {
        const gain = oc.createGain(); gain.gain.value = 0; const lp = oc.createBiquadFilter(); lp.type = 'lowpass'; lp.frequency.value = 20000; lp.Q.value = 0.5;
        gain.connect(lp);
        let p = null;
        if (positional) { p = oc.createPanner(); p.panningModel = 'equalpower'; p.distanceModel = 'inverse'; p.refDistance = 12; p.rolloffFactor = 1; p.maxDistance = 1e5; lp.connect(p); p.connect(out); p.positionX.value = 20; p.positionZ.value = -15; }
        else lp.connect(out);
        const b = recipeBuf(oc, id, 0);
        const s = oc.createBufferSource(); s.buffer = b; s.loop = true; s.connect(gain); s.start(0, 0.37 * b.duration);
        gain.gain.setTargetAtTime(0.8 * base, 0, 1.2);
        lp.frequency.setTargetAtTime(1800, 1.5, 0.4);
        return gain;
      };
      for (const [id, base, pos] of [['bed_forest', 0.6, false], ['bed_river', 0.5, true]]) { try { mkBed(id, base, pos); } catch (e) { console.warn(String(e)); } }
      // wind: noise → bandpass → lowpass → gain
      const n = sr * 2, nb = oc.createBuffer(1, n, sr); const d = nb.getChannelData(0); let s = 12345;
      for (let i = 0; i < n; i++) { s = (Math.imul(s, 1664525) + 1013904223) >>> 0; d[i] = s / 2147483648 - 1; }
      const src = oc.createBufferSource(); src.buffer = nb; src.loop = true;
      const bp = oc.createBiquadFilter(); bp.type = 'bandpass'; bp.frequency.value = 420; bp.Q.value = 0.8;
      const lp = oc.createBiquadFilter(); lp.type = 'lowpass'; lp.frequency.value = 4000;
      const g = oc.createGain(); g.gain.value = 0;
      src.connect(bp); bp.connect(lp); lp.connect(g); g.connect(out); src.start(0, 0.5);
      g.gain.setTargetAtTime(0.3, 0, 0.8); bp.frequency.setTargetAtTime(650, 1, 0.6);
      return oc.startRendering();
    },
  };
};
