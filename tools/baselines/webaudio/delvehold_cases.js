// Real Delvehold renders (its dev server on :5205 serves the TS modules): offline music / ambience exactly as
// src/audio/index.ts renders them, and a mix of real sfx through the game's live bus graph (DelveAudio.build +
// startVoice, rebuilt here on an OfflineAudioContext with the random jitter fixed).
window.__waDelveInit = async () => {
  const A = await import('/src/audio/index.ts');
  const R = await import('/src/audio/reverb.ts');
  const Assets = await import('/src/audio/assets.ts');
  window.__waDelve = {
    dh_music_title: () => A.renderMusicOffline('title', 3, 22050, 7),
    dh_music_combat: () => A.renderMusicOffline('combat', 3, 22050, 7),
    dh_music_cave: () => A.renderMusicOffline('dungeon_cave', 3, 22050, 7),
    dh_amb_settlement: () => A.renderAmbienceOffline('settlement', 3, 22050, 7),
    dh_amb_cave: () => A.renderAmbienceOffline('cave_drip', 3, 22050, 7),
    dh_sfx_bus: async () => {
      const sr = 48000, oc = new OfflineAudioContext(2, sr * 2.5, sr);
      // DelveAudio.build()
      const comp = oc.createDynamicsCompressor();
      comp.threshold.value = -6; comp.knee.value = 5; comp.ratio.value = 12; comp.attack.value = 0.003; comp.release.value = 0.22;
      const an = oc.createAnalyser(); an.fftSize = 2048; an.smoothingTimeConstant = 0.75;
      comp.connect(an); an.connect(oc.destination);
      const master = oc.createGain(); master.connect(comp);
      const sfxBus = oc.createGain(); sfxBus.connect(master);
      const uiBus = oc.createGain(); uiBus.connect(master);
      const verbIn = oc.createGain();
      // setEnvironment('cave', 0)
      const inp = oc.createGain(); inp.gain.setValueAtTime(1, 0);
      const conv = oc.createConvolver(); conv.buffer = R.makeIRBuffer(oc, 'cave');
      const ret = oc.createGain(); ret.gain.value = 0.8 * 1.15;
      verbIn.connect(inp); inp.connect(conv); conv.connect(ret); ret.connect(sfxBus);
      // applyVolumes(0)
      master.gain.value = 0.9 ** 2; sfxBus.gain.value = 0.9 ** 2; uiBus.gain.value = 0.85 ** 2;
      const audio = A.audioEngine();
      const plays = [
        ['swing', 0, 0.05, 3, 1, 1.03, 1.0], ['hit_flesh', 1, 0.31, -5, 2, 0.97, 1.05], ['ui_click', 0, 0.62, null, null, 1.01, 0.95],
        ['hit_armor', 2, 0.9, 10, -4, 1.0, 1.0], ['explosion', 0, 1.25, -14, 9, 0.98, 1.02], ['rat_squeak', 3, 1.9, 2, -2, 1.05, 0.93],
        ['fire_cast', 1, 2.2, 6, 6, 0.99, 1.0],
      ];
      for (const [id, v, t, x, z, rate, volJit] of plays) {
        const rec = A.RECIPES[id];
        const r = A.renderSfx(id, v);
        const b = Assets.makeBuffer(r.data, r.sr, oc);
        const bus = rec.bus ?? 'sfx', ui = bus !== 'sfx';
        const sp = !ui && x !== null ? audio.spatial(x, z, rec.size ?? 'small') : null;
        const att = sp ? sp.gain : 1;
        const vol = (rec.gain ?? 0.7) * volJit;
        const src = oc.createBufferSource(); src.buffer = b;
        src.playbackRate.value = Math.max(0.25, Math.min(4, rate));
        const gain = oc.createGain(); gain.gain.value = vol * att;
        src.connect(gain);
        const nodes = [];
        if (ui) gain.connect(uiBus);
        else {
          let out = gain;
          if (sp) {
            const f = oc.createBiquadFilter(); f.type = 'lowpass'; f.frequency.value = Math.min(oc.sampleRate * 0.45, sp.cut); f.Q.value = 0.5;
            const p = oc.createStereoPanner(); p.pan.value = sp.pan;
            gain.connect(f); f.connect(p); out = p; nodes.push(f, p);
          }
          out.connect(sfxBus);
          const s = oc.createGain(); s.gain.value = (rec.send ?? 1) * 0.16 * (sp ? sp.wet : 0.8);
          out.connect(s); s.connect(verbIn); nodes.push(s);
        }
        src.onended = () => { try { src.disconnect(); gain.disconnect(); for (const n of nodes) n.disconnect(); } catch { /* */ } };
        src.start(t);
      }
      return oc.startRendering();
    },
  };
};
