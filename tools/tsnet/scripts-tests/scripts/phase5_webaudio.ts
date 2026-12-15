import { NodeScript, WebAudio } from 'bdv';
import { out, fmt } from './lib/check';

/** The engine's Web Audio API (BdvEngine.WebAudio, Chrome's WebAudio in C#) from 'bdv': OfflineAudioContext rendering,
 *  oscillators, AudioParam automation, buffers with typed arrays, onended callbacks, the startRendering promise, the
 *  engine's worker (`new WebAudio.JsWorker(scope => …)`). */
export class Phase5WebAudio extends NodeScript {
  override Ready(): void {
    const ctx = new WebAudio.OfflineAudioContext(1, 4410, 44100);
    const osc = ctx.createOscillator();
    osc.type = 'square';
    osc.frequency.setValueAtTime(441, 0);
    const g = ctx.createGain();
    g.gain.setValueAtTime(0, 0);
    g.gain.linearRampToValueAtTime(1, 0.05);
    osc.connect(g).connect(ctx.destination);
    let ended = 'no';
    osc.onended = () => { ended = 'yes'; };
    osc.start(0);
    osc.stop(0.08);
    // a buffer filled from a Float32Array, played after the oscillator
    const buf = ctx.createBuffer(1, 441, 44100);
    const ramp = new Float32Array(441);
    for (let i = 0; i < ramp.length; i++) ramp[i] = i / 441;
    buf.copyToChannel(ramp, 0);
    const src = ctx.createBufferSource();
    src.buffer = buf;
    src.connect(ctx.destination);
    src.start(0.09);
    out('webaudio', ctx.sampleRate, ctx.length, buf.duration, buf.getChannelData(0)[220].toFixed(4), osc.frequency.value, typeof ctx.startRendering);
    // the engine's worker from 'bdv' (a C# function as its main, not lib.dom's `new Worker(url)`)
    const w = new WebAudio.JsWorker(scope => { scope.onmessage = ev => scope.postMessage((ev.data as number) * 2); }, 'job');
    w.onmessage = ev => { out('webaudio', 'worker', ev.data); w.terminate(); };
    w.postMessage(21);
    ctx.startRendering().then(rendered => {
      const d: Float32Array = rendered.getChannelData(0);
      let peak = 0, sum = 0;
      for (let i = 0; i < d.length; i++) { peak = Math.max(peak, Math.abs(d[i])); sum += d[i]; }
      out('webaudio', 'rendered', rendered.length, fmt(peak), fmt(d[1102]), fmt(d[4000]), fmt(d[3970] + d[3971]), 'ended', ended);
    });
  }
}

// the shapes LATTICE-12's audio module uses (compiled, not run: no audio device in the headless test)
import AudioContext = WebAudio.AudioContext;
export type Ctx = WebAudio.BaseAudioContext;
export function liveContext(): AudioContext { return new AudioContext({ latencyHint: 'interactive' }); }
export function isLive(c: Ctx): boolean { return c instanceof WebAudio.AudioContext; }
export async function closeIt(c: AudioContext): Promise<string> { await c.resume(); const st = c.state; await c.close(); return st; }
export function wave(c: Ctx): WebAudio.PeriodicWave { const re = new Float32Array(4), im = new Float32Array(4); im[1] = 1; return c.createPeriodicWave(re, im, { disableNormalization: true }); }

/* expected:
[webaudio] 44100 4410 0.01 0.4989 440 function
[webaudio] rendered 4410 0.9977 0.4207 0.0703 0.0068 ended yes
[webaudio] worker 42
*/
