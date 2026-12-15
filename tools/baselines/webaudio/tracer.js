// WebAudio call tracer for headless Chrome (installed with page.addInitScript before any audio code runs).
// Records every OfflineAudioContext / node / AudioParam / AudioBuffer call as ops with object ids, snapshots
// buffer contents (float32) when a buffer is handed to a node, and tags the calls made inside onended
// handlers so a replay can run them at the same point. tools/check_webaudio.cs (WebAudioTrace) replays the
// ops against BdvEngine.WebAudio and compares the rendered output with Chrome's.
(() => {
  if (window.__waTrace) return;
  const T = { ops: [], blobs: [], blobLen: 0, ids: new WeakMap(), next: 1, ended: null, recording: true };
  window.__waTrace = T;
  const id = (o) => { if (o == null) return 0; let i = T.ids.get(o); if (!i) { i = T.next++; T.ids.set(o, i); } return i; };
  const has = (o) => o != null && T.ids.has(o);
  const op = (...a) => { if (T.recording) T.ops.push(a); };
  const blob = (f32) => { const off = T.blobLen; T.blobs.push(new Float32Array(f32)); T.blobLen += f32.length; return off; };
  const snapped = new WeakSet();
  const snapBuffer = (b) => {
    if (!b || snapped.has(b)) return;
    snapped.add(b);
    for (let c = 0; c < b.numberOfChannels; c++) op('bufdata', id(b), c, blob(b.getChannelData(c)), b.length);
  };
  const newBuffer = (b) => { op('buffer', id(b), b.numberOfChannels, b.length, b.sampleRate); return b; };

  // ── contexts ──
  const OAC = window.OfflineAudioContext;
  window.OfflineAudioContext = class extends OAC {
    constructor(a, b, c) {
      super(a, b, c);
      const o = typeof a === 'object' ? a : { numberOfChannels: a, length: b, sampleRate: c };
      op('ctx', id(this), o.numberOfChannels ?? 1, o.length, o.sampleRate, id(this.destination), id(this.listener));
      registerParams(this.listener, 'listener');
    }
    startRendering() {
      op('render', id(this));
      return super.startRendering();
    }
  };
  const AB = window.AudioBuffer;
  window.AudioBuffer = class extends AB {
    constructor(o) { super(o); newBuffer(this); }
  };

  const PARAMS = {
    Gain: ['gain'], Oscillator: ['frequency', 'detune'], BufferSource: ['playbackRate', 'detune'],
    BiquadFilter: ['frequency', 'detune', 'Q', 'gain'], StereoPanner: ['pan'], Convolver: [], Analyser: [],
    DynamicsCompressor: ['threshold', 'knee', 'ratio', 'attack', 'release'], ConstantSource: ['offset'],
    Delay: ['delayTime'], ChannelSplitter: [], ChannelMerger: [], WaveShaper: [],
    Panner: ['positionX', 'positionY', 'positionZ', 'orientationX', 'orientationY', 'orientationZ'],
    listener: ['positionX', 'positionY', 'positionZ', 'forwardX', 'forwardY', 'forwardZ', 'upX', 'upY', 'upZ'],
  };
  function registerParams(node, kind) {
    for (const p of PARAMS[kind] || []) { const ap = node[p]; if (ap) op('param', id(ap), id(node), p); }
  }
  const BAC = window.BaseAudioContext.prototype;
  const factories = {
    createGain: 'Gain', createOscillator: 'Oscillator', createBufferSource: 'BufferSource', createBiquadFilter: 'BiquadFilter',
    createStereoPanner: 'StereoPanner', createConvolver: 'Convolver', createDynamicsCompressor: 'DynamicsCompressor',
    createAnalyser: 'Analyser', createConstantSource: 'ConstantSource', createDelay: 'Delay', createChannelSplitter: 'ChannelSplitter',
    createChannelMerger: 'ChannelMerger', createWaveShaper: 'WaveShaper', createPanner: 'Panner', createIIRFilter: 'IIRFilter',
  };
  for (const [fn, kind] of Object.entries(factories)) {
    const orig = BAC[fn];
    BAC[fn] = function (...args) {
      const n = orig.apply(this, args);
      op('node', id(n), kind, id(this), args.length ? JSON.stringify(args) : null);
      registerParams(n, kind);
      return n;
    };
  }
  const origCreateBuffer = BAC.createBuffer;
  BAC.createBuffer = function (...a) { return newBuffer(origCreateBuffer.apply(this, a)); };
  const origWave = BAC.createPeriodicWave;
  BAC.createPeriodicWave = function (real, imag, constraints) {
    const w = origWave.call(this, real, imag, constraints);
    op('wave', id(w), id(this), blob(real), blob(imag), real.length, !!(constraints && constraints.disableNormalization));
    return w;
  };

  // ── buffers ──
  const ABP = AB.prototype;
  const origCopyTo = ABP.copyToChannel;
  ABP.copyToChannel = function (src, ch, off = 0) { return origCopyTo.call(this, src, ch, off); };

  // ── wiring ──
  const AN = window.AudioNode.prototype;
  const origConnect = AN.connect;
  AN.connect = function (dest, output = 0, input = 0) {
    if (dest instanceof AudioParam) op('connectp', id(this), id(dest), output);
    else op('connect', id(this), id(dest), output, input);
    return origConnect.apply(this, arguments);
  };
  const origDisconnect = AN.disconnect;
  AN.disconnect = function (...a) {
    const enc = a.map(x => (x instanceof AudioParam ? { p: id(x) } : x instanceof AudioNode ? { n: id(x) } : x));
    try {
      const r = origDisconnect.apply(this, a);
      op('disconnect', id(this), JSON.stringify(enc));
      return r;
    } catch (e) { op('disconnect_throw', id(this), JSON.stringify(enc)); throw e; }
  };
  for (const prop of ['channelCount', 'channelCountMode', 'channelInterpretation']) {
    const d = Object.getOwnPropertyDescriptor(AN, prop);
    Object.defineProperty(AN, prop, { get: d.get, set(v) { op('set', id(this), prop, v); d.set.call(this, v); }, configurable: true });
  }

  // ── node properties ──
  const wrapSetter = (proto, prop, enc) => {
    const d = Object.getOwnPropertyDescriptor(proto, prop);
    if (!d || !d.set) return;
    Object.defineProperty(proto, prop, {
      get: d.get, configurable: true,
      set(v) { op('set', id(this), prop, enc ? enc(v) : v); d.set.call(this, v); },
    });
  };
  const bufEnc = (v) => { if (v) { snapBuffer(v); return { __buf: id(v) }; } return null; };
  wrapSetter(AudioBufferSourceNode.prototype, 'buffer', bufEnc);
  wrapSetter(AudioBufferSourceNode.prototype, 'loop');
  wrapSetter(AudioBufferSourceNode.prototype, 'loopStart');
  wrapSetter(AudioBufferSourceNode.prototype, 'loopEnd');
  wrapSetter(ConvolverNode.prototype, 'buffer', bufEnc);
  wrapSetter(ConvolverNode.prototype, 'normalize');
  wrapSetter(OscillatorNode.prototype, 'type');
  wrapSetter(BiquadFilterNode.prototype, 'type');
  wrapSetter(AnalyserNode.prototype, 'fftSize');
  wrapSetter(AnalyserNode.prototype, 'smoothingTimeConstant');
  wrapSetter(AnalyserNode.prototype, 'minDecibels');
  wrapSetter(AnalyserNode.prototype, 'maxDecibels');
  wrapSetter(WaveShaperNode.prototype, 'curve', (v) => (v ? { __f32: blob(v), n: v.length } : null));
  wrapSetter(WaveShaperNode.prototype, 'oversample');
  for (const P of [PannerNode.prototype]) for (const k of ['panningModel', 'distanceModel', 'refDistance', 'maxDistance', 'rolloffFactor', 'coneInnerAngle', 'coneOuterAngle', 'coneOuterGain']) wrapSetter(P, k);
  const origSetWave = OscillatorNode.prototype.setPeriodicWave;
  OscillatorNode.prototype.setPeriodicWave = function (w) { op('setwave', id(this), id(w)); return origSetWave.call(this, w); };

  // ── scheduling ──
  const ASN = AudioScheduledSourceNode.prototype;
  const origStart = ASN.start, origStop = ASN.stop;
  const origABSStart = AudioBufferSourceNode.prototype.start;   // own or inherited, captured before wrapping
  ASN.start = function (...a) { op('start', id(this), ...a); return origStart.apply(this, a); };
  AudioBufferSourceNode.prototype.start = function (...a) { op('start', id(this), ...a); return origABSStart.apply(this, a); };
  ASN.stop = function (...a) { op('stop', id(this), ...a); return origStop.apply(this, a); };
  const dOnEnded = Object.getOwnPropertyDescriptor(ASN, 'onended');
  Object.defineProperty(ASN, 'onended', {
    get: dOnEnded.get, configurable: true,
    set(fn) {
      const self = this, sid = id(this);
      op('onended', sid);
      dOnEnded.set.call(this, fn ? function (ev) {
        const prev = T.ended; T.ended = sid;
        op('ended_begin', sid);
        try { return fn.call(self, ev); } finally { op('ended_end', sid); T.ended = prev; }
      } : null);
    },
  });

  // ── AudioParam ──
  const APP = AudioParam.prototype;
  const dValue = Object.getOwnPropertyDescriptor(APP, 'value');
  Object.defineProperty(APP, 'value', {
    get: dValue.get, configurable: true,
    set(v) { op('pv', id(this), v); dValue.set.call(this, v); },
  });
  for (const m of ['setValueAtTime', 'linearRampToValueAtTime', 'exponentialRampToValueAtTime', 'setTargetAtTime', 'cancelScheduledValues', 'cancelAndHoldAtTime']) {
    const orig = APP[m];
    APP[m] = function (...a) { op('auto', id(this), m, ...a); return orig.apply(this, a); };
  }
  const origCurve = APP.setValueCurveAtTime;
  APP.setValueCurveAtTime = function (curve, t, d) { op('curve', id(this), blob(curve), curve.length, t, d); return origCurve.call(this, curve, t, d); };
  const dRate = Object.getOwnPropertyDescriptor(APP, 'automationRate');
  Object.defineProperty(APP, 'automationRate', { get: dRate.get, configurable: true, set(v) { op('set', id(this), 'automationRate', v); dRate.set.call(this, v); } });

  // ── constructors (new GainNode(ctx, opts) …) — wrapped last: later code patches the original prototypes ──
  const ctors = { GainNode: 'Gain', OscillatorNode: 'Oscillator', AudioBufferSourceNode: 'BufferSource', BiquadFilterNode: 'BiquadFilter',
    StereoPannerNode: 'StereoPanner', ConvolverNode: 'Convolver', DynamicsCompressorNode: 'DynamicsCompressor', AnalyserNode: 'Analyser',
    ConstantSourceNode: 'ConstantSource', DelayNode: 'Delay', WaveShaperNode: 'WaveShaper', PannerNode: 'Panner', IIRFilterNode: 'IIRFilter' };
  for (const [name, kind] of Object.entries(ctors)) {
    const C = window[name];
    window[name] = class extends C {
      constructor(ctx, opts) {
        const was = T.recording; T.recording = false;           // the base constructor may call setters
        super(ctx, opts);
        T.recording = was;
        const o = opts ? Object.assign({}, opts) : null;
        if (o && o.buffer) { snapBuffer(o.buffer); o.buffer = { __buf: id(o.buffer) }; }
        op('node', id(this), kind, id(ctx), o ? JSON.stringify([o]) : null, 'ctor');
        registerParams(this, kind);
      }
    };
  }

  // AudioWorkletNode(ctx, name, opts): its params come from the processor's parameterDescriptors
  {
    const C = window.AudioWorkletNode;
    window.AudioWorkletNode = class extends C {
      constructor(ctx, name, opts) {
        const was = T.recording; T.recording = false;
        super(ctx, name, opts);
        T.recording = was;
        op('node', id(this), 'AudioWorklet', id(ctx), JSON.stringify([name, opts || {}]), 'ctor');
        for (const [k, p] of this.parameters) op('param', id(p), id(this), k);
      }
    };
  }

  // ── output ──
  T.dump = async (buffer) => {
    const chans = [];
    for (let c = 0; c < buffer.numberOfChannels; c++) chans.push(buffer.getChannelData(c));
    const total = T.blobLen;
    const inBytes = new Uint8Array(total * 4);
    let o = 0;
    for (const b of T.blobs) { inBytes.set(new Uint8Array(b.buffer, b.byteOffset, b.byteLength), o); o += b.byteLength; }
    const outBytes = new Uint8Array(buffer.length * buffer.numberOfChannels * 4);
    o = 0;
    for (const ch of chans) { outBytes.set(new Uint8Array(ch.buffer, ch.byteOffset, ch.byteLength), o); o += ch.byteLength; }
    const b64 = (u8) => { let s = ''; for (let i = 0; i < u8.length; i += 0x8000) s += String.fromCharCode.apply(null, u8.subarray(i, i + 0x8000)); return btoa(s); };
    return { ops: T.ops, input: b64(inBytes), output: b64(outBytes), channels: buffer.numberOfChannels, length: buffer.length, sampleRate: buffer.sampleRate };
  };
  T.reset = () => { T.ops = []; T.blobs = []; T.blobLen = 0; };
})();
