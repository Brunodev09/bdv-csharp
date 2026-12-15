// Web Animations scenarios (Element.animate) run in Chrome by chrome_ref.mjs; tools/check_webapi.cs part 3 runs the same in
// BdvEngine.Dom. Values are read through getComputedStyle at fixed currentTime (paused animations), so they don't depend
// on frame timing; the state scenario logs play states, events and promise order around explicit finish()/cancel()/frames.

const WA_PROPS = ['opacity', 'transform', 'color', 'filter', 'boxShadow', 'backgroundColor', 'width', 'left'];
const T = (sx, sy, dx, dy, sc) => `translate3d(${(sx + dx).toFixed(1)}px,${(sy + dy).toFixed(1)}px,0) translate(-50%,-50%) scale(${sc})`;
const WA_CASES = [
  // Darker Below HUD (src/ui/hud/*.ts), verbatim keyframes / options
  ['hit flash', [{ opacity: 0.85 }, { opacity: 0 }], { duration: 380, easing: 'ease-out' }, [0, 50, 190, 300, 379, 380, 400]],
  ['heal sweep', [{ opacity: 0, transform: 'translateX(-60%)' }, { opacity: 1, offset: 0.3 }, { opacity: 0, transform: 'translateX(60%)' }], { duration: 750, easing: 'ease-out' }, [0, 100, 225, 400, 700]],
  ['damage number', [
    { transform: T(300, 200, 0, 0, 0.4), opacity: 0 },
    { transform: T(300, 200, 3, -9, 1.3), opacity: 1, offset: 0.1 },
    { transform: T(300, 200, 9, -25, 1), opacity: 1, offset: 0.45 },
    { transform: T(300, 200, 20, -50, 0.92), opacity: 0 },
  ], { duration: 950, easing: 'cubic-bezier(.15,.7,.3,1)', fill: 'forwards' }, [0, 40, 95, 300, 600, 949, 950, 2000]],
  ['crosshair pop', [{ transform: 'scale(1.25)' }, { transform: 'scale(1)' }], { duration: 220, easing: 'ease-out' }, [0, 60, 110, 219]],
  ['hit marker', [
    { transform: 'scale(2.295)', opacity: 0 },
    { transform: 'scale(1.35)', opacity: 1, offset: 0.18 },
    { transform: 'scale(1.35)', opacity: 1, offset: 0.55 },
    { transform: 'scale(1.458)', opacity: 0 },
  ], { duration: 420, easing: 'ease-out', fill: 'forwards' }, [0, 30, 100, 300, 419, 420, 1000]],
  ['cooldown glow', [{ boxShadow: '0 0 0 1px rgba(236,202,127,.9), 0 0 18px rgba(236,202,127,.7)' }, { boxShadow: '0 0 0 1px rgba(236,202,127,0), 0 0 0 rgba(236,202,127,0)' }], { duration: 600, easing: 'ease-out' }, [0, 150, 300, 599]],
  ['count bump', [{ transform: 'scale(1.5)', color: '#fff' }, { transform: 'scale(1)' }], { duration: 250 }, [0, 62.5, 125, 249]],
  ['spent', [{ filter: 'brightness(2)' }, { filter: 'brightness(1)' }], { duration: 300 }, [0, 75, 150, 299]],
  ['ammo', [{ transform: 'translateY(-20%)', opacity: 0.4 }, { transform: 'none', opacity: 1 }], { duration: 200 }, [0, 50, 100, 199]],
  ['damage direction', [
    { transform: 'rotate(1.234rad) scale(0.94)', opacity: 0 },
    { transform: 'rotate(1.234rad) scale(1)', opacity: 1, offset: 0.08 },
    { transform: 'rotate(1.234rad) scale(1)', opacity: 0.85, offset: 0.4 },
    { transform: 'rotate(1.234rad) scale(1.03)', opacity: 0 },
  ], { duration: 1500, easing: 'ease-out', fill: 'forwards' }, [0, 60, 120, 600, 1200, 1500]],
  ['boss bar', [{ opacity: 0, transform: 'scaleX(.8)' }, { opacity: 1, transform: 'scaleX(1)' }], { duration: 700, easing: 'cubic-bezier(.2,.8,.2,1)' }, [0, 100, 350, 699]],
  ['banner title', [
    { transform: 'scale(1.12)', filter: 'blur(6px)' },
    { transform: 'scale(1)', filter: 'blur(0px)', offset: 0.2 },
    { transform: 'scale(.97)', filter: 'blur(0px)' },
  ], { duration: 5000, easing: 'cubic-bezier(.2,.8,.2,1)', fill: 'forwards' }, [0, 200, 1000, 3000, 5000]],
  ['banner fade', [{ opacity: 0 }, { opacity: 1, offset: 0.14 }, { opacity: 1, offset: 0.78 }, { opacity: 0 }], { duration: 5000, easing: 'linear', fill: 'forwards' }, [0, 350, 700, 2000, 4500, 5000]],
  ['feed line', [{ opacity: 0, transform: 'translateX(14px)' }, { opacity: 1, transform: 'none' }], { duration: 260, easing: 'cubic-bezier(.2,.8,.2,1)' }, [0, 26, 130, 259]],
  ['fade out forwards', [{ opacity: 1 }, { opacity: 0 }], { duration: 600, fill: 'forwards' }, [0, 300, 600, 900]],
  ['prompt', [{ opacity: 0, transform: 'translate(-50%, 6px)' }, { opacity: 1, transform: 'translate(-50%, 0)' }], { duration: 160, easing: 'ease-out' }, [0, 40, 80, 159]],
  // the timing model
  ['timing', [{ opacity: 0 }, { opacity: 1 }], { duration: 200, iterations: 2.5, direction: 'alternate', delay: 100, endDelay: 50, fill: 'both', easing: 'steps(4, end)', iterationStart: 0.25 }, [0, 99, 100, 150, 250, 349, 350, 500, 599, 600, 700]],
  ['reverse + backwards', [{ opacity: 0.2 }, { opacity: 0.8 }], { duration: 100, direction: 'reverse', delay: 50, fill: 'backwards' }, [0, 49, 50, 75, 149, 150]],
  ['alternate-reverse inf', [{ left: '0px' }, { left: '100px' }], { duration: 100, iterations: Infinity, direction: 'alternate-reverse' }, [0, 25, 100, 125, 250, 1000]],
  ['number duration', [{ width: '10px' }, { width: '50%' }], 400, [0, 100, 200, 399]],
  ['colors', [{ backgroundColor: 'red', color: 'rgba(0,0,255,.5)' }, { backgroundColor: '#00ff0080', color: 'black' }], { duration: 100, easing: 'linear' }, [0, 30, 50, 99]],
  ['keyframe easing', [{ left: '0px', easing: 'ease-in' }, { left: '100px', easing: 'steps(2)' }, { left: '200px' }], { duration: 200 }, [0, 25, 50, 100, 125, 175]],
  ['property-indexed', { opacity: [0, 1, 0.5], transform: ['scale(0)', 'scale(2)'] }, { duration: 100 }, [0, 25, 50, 75, 99]],
  ['single keyframe', [{ opacity: 0 }], { duration: 100 }, [0, 50, 99]],
  ['zero duration', [{ opacity: 0 }, { opacity: 1 }], { duration: 0, fill: 'forwards' }, [0, 10]],
  ['negative delay', [{ opacity: 0 }, { opacity: 1 }], { duration: 100, delay: -50 }, [0, 25, 49, 50]],
];

async function waSamples(L) {
  document.body.innerHTML = '<div id="wa" style="position:absolute;left:20px;top:20px;width:100px;height:50px;opacity:.5;color:rgb(10,20,30);background-color:rgb(1,2,3)">x</div>';
  const el = document.getElementById('wa');
  for (const [name, kf, opt, times] of WA_CASES) {
    const a = el.animate(kf, opt);
    a.pause();
    const out = [];
    for (const t of times) {
      a.currentTime = t;
      const cs = getComputedStyle(el);
      const vals = WA_PROPS.map(p => cs[p]);
      out.push(`${t}: ${vals.join(' | ')}`);
    }
    L.push(name + ' → ' + out.join(' ; '));
    a.cancel();
  }
}

// composite order, replace, getAnimations, timing objects, keyframe objects
async function waApi(L) {
  document.body.innerHTML = '<div id="w2" style="position:absolute;width:10px;height:10px;opacity:.5"></div>';
  const el = document.getElementById('w2');
  const a1 = el.animate([{ opacity: 0.1 }, { opacity: 0.2 }], { duration: 1000, fill: 'forwards' });
  const a2 = el.animate([{ opacity: 0.7 }, { opacity: 0.8 }], { duration: 1000 });
  a1.pause(); a2.pause(); a1.currentTime = 500; a2.currentTime = 500;
  L.push('stack ' + getComputedStyle(el).opacity + ' anims ' + el.getAnimations().length);
  a2.cancel();
  L.push('after cancel ' + getComputedStyle(el).opacity + ' anims ' + el.getAnimations().length + ' a2 ' + a2.playState + ' ' + a2.currentTime);
  a1.finish();
  L.push('finished fill ' + getComputedStyle(el).opacity + ' ' + a1.playState + ' ' + a1.currentTime + ' anims ' + el.getAnimations().length);
  const t = a1.effect.getTiming();
  L.push(`timing delay=${t.delay} endDelay=${t.endDelay} fill=${t.fill} iterationStart=${t.iterationStart} iterations=${t.iterations} duration=${t.duration} direction=${t.direction} easing=${t.easing}`);
  const ct = a1.effect.getComputedTiming();
  L.push(`computed activeDuration=${ct.activeDuration} endTime=${ct.endTime} localTime=${ct.localTime} progress=${ct.progress} currentIteration=${ct.currentIteration} fill=${ct.fill}`);
  a1.cancel();
  const a3 = el.animate([{ opacity: 0 }, { opacity: 1, offset: 0.25, easing: 'ease-in' }, { opacity: 0.5 }, { opacity: 0.2 }], { duration: 400, delay: 10, iterations: 3, easing: 'ease' });
  L.push('keyframes ' + JSON.stringify(a3.effect.getKeyframes()));
  a3.effect.updateTiming({ duration: 100, iterations: 2 });
  const ct3 = a3.effect.getComputedTiming();
  L.push(`updated activeDuration=${ct3.activeDuration} endTime=${ct3.endTime} id=${JSON.stringify(a3.id)} rate=${a3.playbackRate} target=${a3.effect.target === el}`);
  a3.cancel();
  try { el.animate([{ opacity: 0, offset: 0.6 }, { opacity: 1, offset: 0.2 }], 100); L.push('unsorted ok?!'); } catch (e) { L.push('unsorted offsets ' + e.name); }
  try { el.animate([{ opacity: 0 }], { duration: -1 }); L.push('negative duration ok?!'); } catch (e) { L.push('negative duration ' + e.name); }
  try { el.animate([{ opacity: 0 }], { easing: 'bogus' }); L.push('bad easing ok?!'); } catch (e) { L.push('bad easing ' + e.name); }
  const a4 = el.animate(null, 100); L.push('null keyframes ' + a4.effect.getKeyframes().length + ' ' + a4.playState); a4.cancel();
}

// play states, events, promises, frames
async function waStates(L) {
  document.body.innerHTML = '<div id="w3" style="position:absolute;width:10px;height:10px"></div>';
  const el = document.getElementById('w3');
  const frame = () => new Promise(r => requestAnimationFrame(r));
  const a = el.animate([{ opacity: 0 }, { opacity: 1 }], 100000);
  a.onfinish = e => L.push(`finish event currentTime=${e.currentTime} state=${a.playState} type=${e.type}`);
  a.oncancel = e => L.push(`cancel event currentTime=${e.currentTime} state=${a.playState}`);
  a.finished.then(x => L.push('finished resolved same=' + (x === a)), e => L.push('finished rejected ' + e.name));
  L.push(`new ${a.playState} pending=${a.pending} startTime=${a.startTime === null ? 'null' : 'set'}`);
  await frame(); await frame();
  L.push(`after frames ${a.playState} pending=${a.pending} startTime=${a.startTime === null ? 'null' : 'set'}`);
  a.pause();
  L.push(`paused ${a.playState} pending=${a.pending}`);
  a.currentTime = 500;
  L.push('seek ' + a.currentTime);
  a.play();
  L.push(`play ${a.playState}`);
  a.finish();
  L.push(`finish() ${a.playState} currentTime=${a.currentTime}`);
  await Promise.resolve(); await Promise.resolve();
  L.push('after microtasks');
  await frame(); await frame();
  L.push('after frames 2');
  const oldFinished = a.finished;
  a.cancel();
  L.push(`cancel() ${a.playState} currentTime=${a.currentTime} startTime=${a.startTime} newPromise=${a.finished !== oldFinished}`);
  await frame(); await frame();
  a.play();
  L.push(`replay ${a.playState} currentTime=${a.currentTime}`);
  a.reverse();
  L.push(`reverse rate=${a.playbackRate} ${a.playState}`);
  a.cancel();
  await frame();
  // a short animation finishing on its own: onfinish → cancel (Darker Below's boss bar fade)
  const b = el.animate([{ opacity: 1 }, { opacity: 0 }], { duration: 30, fill: 'forwards' });
  b.onfinish = () => { L.push('b finished, fill holds ' + getComputedStyle(el).opacity + ' anims ' + el.getAnimations().length); b.cancel(); L.push('b cancelled ' + getComputedStyle(el).opacity + ' anims ' + el.getAnimations().length); };
  await b.finished.catch(() => {});
  await frame(); await frame();
  L.push('b ' + b.playState);
  // a fill:none animation that finished is no longer returned by getAnimations()
  const c = el.animate([{ opacity: 1 }, { opacity: 0 }], 20);
  await c.finished;
  L.push('c ' + c.playState + ' anims ' + el.getAnimations().length + ' doc ' + document.getAnimations().length);
  // replaced animations are removed automatically
  const r1 = el.animate([{ opacity: 0.3 }, { opacity: 0.3 }], { duration: 10, fill: 'forwards' });
  const r2 = el.animate([{ opacity: 0.6 }, { opacity: 0.6 }], { duration: 10, fill: 'forwards' });
  r1.onremove = () => L.push('r1 removed');
  await r2.finished;
  await frame(); await frame();
  L.push(`replace r1=${r1.replaceState} r2=${r2.replaceState} opacity=${getComputedStyle(el).opacity} anims=${el.getAnimations().length}`);
  r2.cancel();
}

window.__waapi = { samples: waSamples, api: waApi, states: waStates };
