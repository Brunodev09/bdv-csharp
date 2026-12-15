// Web-platform scenarios run in Chrome by chrome_ref.mjs (→ chrome.json). tools/check_webapi.cs runs the same scenarios,
// written line for line in C#, against BdvEngine and compares the logs. Keep both in sync.

function desc(v, seen = new Set()) {
  if (v === undefined) return 'undefined';
  if (v === null) return 'null';
  if (typeof v === 'number') return Object.is(v, -0) ? '-0' : String(v);
  if (typeof v === 'string') return JSON.stringify(v);
  if (typeof v === 'boolean') return String(v);
  if (typeof v === 'function') return 'function';
  if (seen.has(v)) return '<cycle>';
  seen.add(v);
  try {
    if (Array.isArray(v)) return '[' + v.map(x => desc(x, seen)).join(',') + ']';
    if (v instanceof Date) return 'Date(' + v.getTime() + ')';
    if (v instanceof Map) return 'Map{' + [...v].map(([k, x]) => desc(k, seen) + '=>' + desc(x, seen)).join(',') + '}';
    if (v instanceof Set) return 'Set{' + [...v].map(x => desc(x, seen)).join(',') + '}';
    if (v instanceof ArrayBuffer) return 'ArrayBuffer(' + [...new Uint8Array(v)].join(',') + ')';
    if (ArrayBuffer.isView(v)) return v.constructor.name + '(' + [...v].join(',') + ')';
    if (v instanceof RegExp) return String(v);
    if (v instanceof Error) return v.name + '(' + v.message + ')';
    return '{' + Object.keys(v).map(k => k + ':' + desc(v[k], seen)).join(',') + '}';
  } finally { seen.delete(v); }
}

const req = r => new Promise((res, rej) => { r.onsuccess = () => res(r.result); r.onerror = () => rej(r.error); });
const delDb = name => new Promise(res => { const r = indexedDB.deleteDatabase(name); r.onsuccess = () => res(); r.onerror = () => res(); });
function open(name, version, upgrade) {
  return new Promise((res, rej) => {
    const r = indexedDB.open(name, version);
    r.onupgradeneeded = e => upgrade && upgrade(r.result, r.transaction, e);
    r.onsuccess = () => res(r.result);
    r.onerror = () => rej(r.error);
  });
}
const done = tx => new Promise(res => { tx.addEventListener('complete', () => res('complete')); tx.addEventListener('abort', () => res('abort')); });

const idb = {
  // Netherreign's and Nova Roma's save code, verbatim patterns
  async basic(L) {
    await delDb('t-basic');
    const db = await new Promise(res => {
      const r = indexedDB.open('t-basic', 1);
      r.onupgradeneeded = e => { L.push(`upgradeneeded ${e.oldVersion}->${e.newVersion} mode=${r.transaction.mode}`); r.result.createObjectStore('saves'); };
      r.onsuccess = () => { L.push('open success v' + r.result.version + ' stores=' + [...r.result.objectStoreNames].join(',')); res(r.result); };
      r.onerror = () => res(null);
    });
    await new Promise((res, rej) => {
      const tx = db.transaction('saves', 'readwrite');
      tx.objectStore('saves').put({ version: 1, name: 'slot', tiles: { t: [1, 2, 3] }, nested: { a: { b: 'c' } }, flag: true, nul: null, neg: -0, big: 1e21, frac: 0.1 }, 'slot1');
      tx.oncomplete = () => { L.push('put complete'); res(); };
      tx.onerror = () => rej(tx.error);
    });
    const v = await new Promise(res => { const tx = db.transaction('saves', 'readonly'); const rq = tx.objectStore('saves').get('slot1'); rq.onsuccess = () => res(rq.result ?? null); rq.onerror = () => res(null); });
    L.push('get ' + desc(v));
    const miss = await new Promise(res => { const tx = db.transaction('saves'); const rq = tx.objectStore('saves').get('nope'); rq.onsuccess = () => res(rq.result); });
    L.push('missing ' + desc(miss));
    await new Promise(res => { const tx = db.transaction('saves', 'readwrite'); tx.objectStore('saves').put(JSON.stringify({ a: [1, 2] }), 'slot0'); tx.oncomplete = () => res(); tx.onerror = () => res(); });
    await new Promise(res => { const tx = db.transaction('saves', 'readwrite'); tx.objectStore('saves').delete('slot1'); tx.oncomplete = () => { L.push('deleted'); res(); }; tx.onerror = () => res(); });
    L.push('keys ' + desc(await req(db.transaction('saves').objectStore('saves').getAllKeys())));
    L.push('count ' + await req(db.transaction('saves').objectStore('saves').count()));
    L.push('slot0 ' + desc(await req(db.transaction('saves').objectStore('saves').get('slot0'))));
    db.close();
  },

  // event / microtask / transaction-lifetime order
  async order(L) {
    await delDb('t-order');
    const db = await open('t-order', 1, d => d.createObjectStore('s'));
    const tx = db.transaction('s', 'readwrite');
    const st = tx.objectStore('s');
    const r1 = st.put('a', 1), r2 = st.put('b', 2);
    r1.onsuccess = () => {
      L.push('r1 success ' + r1.result);
      Promise.resolve().then(() => { L.push('r1 micro'); const r3 = st.put('c', 3); r3.onsuccess = () => L.push('r3 success'); });
    };
    r2.onsuccess = () => L.push('r2 success');
    tx.oncomplete = () => L.push('complete');
    Promise.resolve().then(() => L.push('sync micro'));
    L.push('sync end');
    await done(tx);
    L.push('after complete');
    const tx2 = db.transaction('s');
    const all = tx2.objectStore('s').getAll();
    all.onsuccess = () => L.push('getAll ' + desc(all.result));
    await done(tx2);
    const tx3 = db.transaction('s');
    const g = tx3.objectStore('s').get(1);
    L.push('readyState ' + g.readyState);
    try { g.result; L.push('result readable'); } catch (e) { L.push('result throws ' + e.name); }
    await req(g);
    L.push('readyState ' + g.readyState + ' ' + g.result);
    const tx4 = db.transaction('s', 'readwrite');
    await Promise.resolve();
    try { tx4.objectStore('s').put('x', 9); L.push('put in microtask ok'); } catch (e) { L.push('put in microtask ' + e.name); }
    await done(tx4);
    try { tx4.objectStore('s'); L.push('objectStore after finish ok'); } catch (e) { L.push('objectStore after finish ' + e.name); }
    // two transactions: readwrite then readonly on the same store run in order
    const ta = db.transaction('s', 'readwrite'), tb = db.transaction('s', 'readonly');
    ta.objectStore('s').put('A', 1).onsuccess = () => L.push('ta put');
    tb.objectStore('s').get(1).onsuccess = e => L.push('tb get ' + e.target.result);
    ta.oncomplete = () => L.push('ta complete');
    tb.oncomplete = () => L.push('tb complete');
    await done(tb);
    // explicit commit()
    const tc = db.transaction('s', 'readwrite');
    tc.objectStore('s').put('C', 7).onsuccess = () => L.push('tc put');
    tc.commit();
    try { tc.objectStore('s').put('D', 8); L.push('put after commit ok'); } catch (e) { L.push('put after commit ' + e.name); }
    L.push('tc ' + await done(tc));
    db.close();
  },

  async errors(L) {
    await delDb('t-err');
    const db = await open('t-err', 1, d => d.createObjectStore('s'));
    await new Promise(res => {
      const tx = db.transaction('s', 'readwrite'); const s = tx.objectStore('s');
      s.put('v1', 'a');
      s.add('v2', 'b').onsuccess = () => L.push('add b ok');
      const bad = s.add('v3', 'a');
      const after = s.put('v4', 'c');
      after.onerror = () => L.push('after error ' + after.error.name);
      bad.onerror = e => L.push(`req error ${bad.error.name} phase=${e.eventPhase} bubbles=${e.bubbles} cancelable=${e.cancelable}`);
      tx.onerror = e => L.push(`tx error fromBad=${e.target === bad} tx.error=${tx.error}`);
      db.onerror = e => L.push('db error ' + e.target.error.name);
      tx.onabort = () => { L.push('abort ' + tx.error.name); res(); };
      tx.oncomplete = () => { L.push('complete?!'); res(); };
    });
    db.onerror = null;
    L.push('after abort count ' + await req(db.transaction('s').objectStore('s').count()));
    await new Promise(res => {
      const tx = db.transaction('s', 'readwrite'); const s = tx.objectStore('s');
      s.put('v1', 'a');
      const bad = s.add('x', 'a');
      bad.onerror = e => { e.preventDefault(); L.push('prevented ' + bad.error.name); };
      s.put('v5', 'e');
      tx.oncomplete = () => { L.push('complete'); res(); };
      tx.onabort = () => { L.push('abort'); res(); };
    });
    L.push('keys ' + desc(await req(db.transaction('s').objectStore('s').getAllKeys())));
    await new Promise(res => {
      const tx = db.transaction('s', 'readwrite');
      const p = tx.objectStore('s').put('zzz', 'z');
      p.onerror = () => L.push('pending put ' + p.error.name);
      tx.abort();
      tx.onabort = () => { L.push('aborted explicitly error=' + tx.error); res(); };
    });
    L.push('has z ' + desc(await req(db.transaction('s').objectStore('s').get('z'))));
    // a throwing success handler aborts the transaction
    await new Promise(res => {
      const tx = db.transaction('s', 'readwrite');
      tx.objectStore('s').put('t', 't').onsuccess = () => { throw new Error('boom'); };
      tx.onabort = () => { L.push('handler threw → abort ' + tx.error.name); res(); };
      tx.oncomplete = () => { L.push('complete?!'); res(); };
    });
    const sync = (label, f) => { try { f(); L.push(label + ' ok'); } catch (e) { L.push(label + ' ' + e.name); } };
    sync('no key', () => db.transaction('s', 'readwrite').objectStore('s').put('x'));
    sync('unknown store', () => db.transaction('nope'));
    sync('readonly put', () => db.transaction('s').objectStore('s').put('x', 1));
    sync('function value', () => db.transaction('s', 'readwrite').objectStore('s').put(() => 1, 1));
    sync('NaN key', () => db.transaction('s', 'readwrite').objectStore('s').put('x', NaN));
    sync('object key', () => db.transaction('s', 'readwrite').objectStore('s').put('x', {}));
    sync('bad mode', () => db.transaction('s', 'readwritex'));
    sync('createObjectStore outside upgrade', () => db.createObjectStore('q'));
    sync('cmp NaN', () => indexedDB.cmp(NaN, 1));
    sync('open version 0', () => indexedDB.open('t-err', 0));
    db.close();
    sync('transaction on closed', () => db.transaction('s'));
  },

  async keys(L) {
    await delDb('t-auto');
    const db = await open('t-auto', 1, d => {
      d.createObjectStore('a', { keyPath: 'id', autoIncrement: true });
      d.createObjectStore('b', { autoIncrement: true });
      d.createObjectStore('c', { keyPath: 'p.q' });
      d.createObjectStore('d', { keyPath: ['x', 'y'] });
      d.createObjectStore('e');
    });
    const tx = db.transaction(['a', 'b', 'c', 'd', 'e'], 'readwrite');
    const a = tx.objectStore('a'), b = tx.objectStore('b'), c = tx.objectStore('c'), d = tx.objectStore('d'), e = tx.objectStore('e');
    L.push(`a keyPath=${desc(a.keyPath)} auto=${a.autoIncrement} d keyPath=${desc(d.keyPath)} b keyPath=${desc(b.keyPath)}`);
    const results = [];
    const r = (label, rq) => rq.onsuccess = () => results.push(label + '=' + desc(rq.result));
    r('a1', a.add({ name: 'x' })); r('a2', a.add({ id: 10, name: 'y' })); r('a3', a.add({ name: 'z' })); r('a4', a.put({ id: 2.5 })); r('a5', a.add({ name: 'w' }));
    r('b1', b.add('one')); r('b2', b.add('two', 5)); r('b3', b.add('three')); r('b4', b.add('neg', -3)); r('b5', b.add('four')); r('b6', b.add('str', 'k')); r('b7', b.add('five'));
    r('c1', c.put({ p: { q: 'k1' }, v: 1 }));
    r('d1', d.put({ x: 1, y: 'a' }));
    try { c.put({ v: 2 }); } catch (err) { L.push('c no key ' + err.name); }
    const ks = [3, 'a', new Date(5), [1], 1, 'B', -Infinity, [1, 'a'], 'aa', new Uint8Array([1, 2]), [], '', Infinity, new Date(-1), new Uint8Array([1]), [[2]], 0.5];
    ks.forEach((k, i) => e.put(i, k));
    await done(tx);
    L.push(results.join(' '));
    L.push('a ' + desc(await req(db.transaction('a').objectStore('a').getAll())));
    L.push('b keys ' + desc(await req(db.transaction('b').objectStore('b').getAllKeys())));
    L.push('c ' + desc(await req(db.transaction('c').objectStore('c').getAll())));
    L.push('d keys ' + desc(await req(db.transaction('d').objectStore('d').getAllKeys())));
    L.push('e keys ' + desc(await req(db.transaction('e').objectStore('e').getAllKeys())));
    L.push('e values ' + desc(await req(db.transaction('e').objectStore('e').getAll())));
    L.push('cmp ' + [indexedDB.cmp(1, 2), indexedDB.cmp('a', 'a'), indexedDB.cmp([1], [1, 0]), indexedDB.cmp('a', 1), indexedDB.cmp(new Date(0), 'z'), indexedDB.cmp([], 'z')].join(','));
    const kr = IDBKeyRange.bound(1, 5, true, false);
    L.push(`range lower=${kr.lower} upper=${kr.upper} lo=${kr.lowerOpen} uo=${kr.upperOpen} inc1=${kr.includes(1)} inc5=${kr.includes(5)} inc3=${kr.includes(3)}`);
    try { IDBKeyRange.bound(5, 1); } catch (err) { L.push('bad range ' + err.name); }
    db.close();
  },

  async cursors(L) {
    await delDb('t-cur');
    const db = await open('t-cur', 1, d => d.createObjectStore('n'));
    {
      const tx = db.transaction('n', 'readwrite'); const s = tx.objectStore('n');
      for (const k of [3, 1, 6, 2, 5, 4]) s.put('v' + k, k);
      await done(tx);
    }
    const walk = (label, store, query, dir, step) => new Promise(res => {
      const out = [];
      const rq = store.openCursor(query, dir);
      rq.onsuccess = () => {
        const cur = rq.result;
        if (!cur) { L.push(label + ' ' + out.join(' ')); res(); return; }
        out.push(cur.key + ':' + cur.value);
        step ? step(cur, out) : cur.continue();
      };
    });
    const ro = () => db.transaction('n').objectStore('n');
    await walk('all', ro());
    await walk('prev', ro(), null, 'prev');
    await walk('bound(2,5,open)', ro(), IDBKeyRange.bound(2, 5, true, false));
    await walk('continue(5)', ro(), null, 'next', (cur, out) => cur.key === 1 ? cur.continue(5) : cur.continue());
    await walk('advance(2)', ro(), null, 'next', cur => cur.advance(2));
    await walk('only(4)', ro(), 4);
    {
      const tx = db.transaction('n', 'readwrite');
      await walk('update/delete', tx.objectStore('n'), null, 'next', cur => { if (cur.key === 2) cur.delete(); else if (cur.key % 2 === 1) cur.update(cur.value + '!'); cur.continue(); });
      await done(tx);
    }
    await walk('after', ro());
    await new Promise(res => {
      const out = []; const rq = ro().openKeyCursor(IDBKeyRange.upperBound(4), 'prev');
      rq.onsuccess = () => { const c = rq.result; if (!c) { L.push('keyCursor ' + out.join(',') + ' value? ' + ('value' in rq)); res(); return; } out.push(c.key + '/' + c.primaryKey); c.continue(); };
    });
    L.push('getAll lowerBound(4) ' + desc(await req(ro().getAll(IDBKeyRange.lowerBound(4)))));
    L.push('getAll(null,2) ' + desc(await req(ro().getAll(null, 2))));
    L.push('getAllKeys upperBound(3,open) ' + desc(await req(ro().getAllKeys(IDBKeyRange.upperBound(3, true)))));
    L.push('count only(3) ' + await req(ro().count(IDBKeyRange.only(3))));
    L.push('getKey bound ' + await req(ro().getKey(IDBKeyRange.bound(3.5, 9))));
    {
      const tx = db.transaction('n', 'readwrite');
      tx.objectStore('n').delete(IDBKeyRange.bound(1, 3));
      await done(tx);
    }
    L.push('after range delete ' + desc(await req(ro().getAllKeys())));
    {
      const tx = db.transaction('n', 'readwrite');
      tx.objectStore('n').clear();
      await done(tx);
    }
    L.push('after clear ' + await req(ro().count()));
    db.close();
  },

  async indexes(L) {
    await delDb('t-idx');
    const db = await open('t-idx', 1, d => {
      const s = d.createObjectStore('people', { keyPath: 'id' });
      s.createIndex('byAge', 'age');
      s.createIndex('byTag', 'tags', { multiEntry: true });
      s.createIndex('byEmail', 'email', { unique: true });
      L.push('indexNames ' + [...s.indexNames].join(','));
    });
    {
      const tx = db.transaction('people', 'readwrite'); const s = tx.objectStore('people');
      s.put({ id: 1, age: 30, tags: ['a', 'b'], email: 'x' });
      s.put({ id: 2, age: 25, tags: ['b'], email: 'y' });
      s.put({ id: 3, age: 30, tags: [], email: 'z' });
      s.put({ id: 4, tags: ['c', 'c'], email: 'w' });
      await done(tx);
    }
    const ix = n => db.transaction('people').objectStore('people').index(n);
    L.push('byAge getAll(30) ' + desc((await req(ix('byAge').getAll(30))).map(p => p.id)));
    L.push('byAge getAllKeys ' + desc(await req(ix('byAge').getAllKeys())));
    L.push('byAge count ' + await req(ix('byAge').count()));
    L.push('byAge get(25) ' + desc((await req(ix('byAge').get(25))).id));
    L.push('byAge getKey(30) ' + await req(ix('byAge').getKey(30)));
    L.push('byTag getAllKeys(b) ' + desc(await req(ix('byTag').getAllKeys('b'))));
    L.push('byTag count ' + await req(ix('byTag').count()));
    await new Promise(res => {
      const out = []; const rq = ix('byAge').openCursor(null, 'nextunique');
      rq.onsuccess = () => { const c = rq.result; if (!c) { L.push('nextunique ' + out.join(' ')); res(); return; } out.push(c.key + '/' + c.primaryKey + '/' + c.value.email); c.continue(); };
    });
    await new Promise(res => {
      const out = []; const rq = ix('byAge').openCursor(null, 'prev');
      rq.onsuccess = () => { const c = rq.result; if (!c) { L.push('prev ' + out.join(' ')); res(); return; } out.push(c.key + '/' + c.primaryKey); c.continue(); };
    });
    await new Promise(res => {
      const tx = db.transaction('people', 'readwrite');
      const r = tx.objectStore('people').add({ id: 5, email: 'x' });
      r.onerror = e => { L.push('unique ' + r.error.name); e.preventDefault(); };
      tx.oncomplete = () => res();
    });
    L.push('count after ' + await req(db.transaction('people').objectStore('people').count()));
    const ixo = ix('byTag');
    L.push(`index props name=${ixo.name} keyPath=${desc(ixo.keyPath)} multiEntry=${ixo.multiEntry} unique=${ixo.unique}`);
    db.close();
  },

  async versions(L) {
    await delDb('t-vc');
    const db1 = await open('t-vc', 1, d => d.createObjectStore('s'));
    db1.onversionchange = e => { L.push(`db1 versionchange ${e.oldVersion}->${e.newVersion}`); db1.close(); };
    const db2 = await open('t-vc', 2, (d, tx, e) => { L.push(`upgrade ${e.oldVersion}->${e.newVersion} stores=${[...d.objectStoreNames]}`); d.createObjectStore('t'); d.deleteObjectStore('s'); });
    L.push('v' + db2.version + ' stores ' + [...db2.objectStoreNames].join(','));
    try { await open('t-vc', 1); L.push('older ok?!'); } catch (e) { L.push('older ' + e.name); }
    await new Promise(res => {
      const r = indexedDB.open('t-vc', 3);
      r.onblocked = e => { L.push(`blocked ${e.oldVersion}->${e.newVersion}`); db2.close(); };
      r.onupgradeneeded = e => L.push(`upgrade ${e.oldVersion}->${e.newVersion}`);
      r.onsuccess = () => { L.push('v3 open'); r.result.close(); res(); };
      r.onerror = () => { L.push('v3 error ' + r.error.name); res(); };
    });
    await new Promise(res => {
      const r = indexedDB.open('t-vc', 4);
      r.onupgradeneeded = () => { r.result.createObjectStore('u'); r.transaction.abort(); };
      r.onsuccess = () => { L.push('v4 success?!'); res(); };
      r.onerror = () => { L.push('v4 ' + r.error.name); res(); };
    });
    const db3 = await open('t-vc');
    L.push('after abort v' + db3.version + ' stores ' + [...db3.objectStoreNames].join(','));
    db3.close();
    const del = await new Promise(res => { const r = indexedDB.deleteDatabase('t-vc'); r.onsuccess = e => res(`deleted ${e.oldVersion}->${e.newVersion} result=${r.result}`); });
    L.push(del);
    const db4 = await open('t-vc', undefined, (d, tx, e) => L.push(`fresh upgrade ${e.oldVersion}->${e.newVersion}`));
    L.push('fresh v' + db4.version + ' stores=' + db4.objectStoreNames.length);
    db4.close();
  },

  async clone(L) {
    await delDb('t-clone');
    const db = await open('t-clone', 1, d => d.createObjectStore('v'));
    const shared = { s: 1 };
    const cyc = { name: 'c' }; cyc.self = cyc;
    const err = new Error('boom'); err.name = 'TypeError';
    const vals = [new Date(86400000), new Map([[1, 'a'], ['k', { x: 1 }]]), new Set([1, 'two', 3]), new Float32Array([1.5, 2.25]), new Uint8Array([1, 2, 255]),
      new Int16Array([-1, 300]), { a: shared, b: shared }, cyc, [NaN, -0, Infinity, -Infinity, null], { u: undefined, n: null }, 'str', 12.5, true,
      new Float64Array([Math.PI]), /ab+c/gi, err, [[1, [2, [3]]]], { 'weird key': 1, 2: 'two', 1: 'one', z: 0 }, '', 0, false, null, new Uint8Array([7, 8]).buffer];
    {
      const tx = db.transaction('v', 'readwrite'); const s = tx.objectStore('v');
      vals.forEach((v, i) => s.put(v, i));
      // the clone is taken at put(): later changes don't reach the store
      const live = { n: 1 }; s.put(live, 'live'); live.n = 2;
      await done(tx);
    }
    const got = await req(db.transaction('v').objectStore('v').getAll());
    got.forEach((v, i) => L.push(i + ' ' + desc(v)));
    const sh = await req(db.transaction('v').objectStore('v').get(6));
    L.push('shared identity ' + (sh.a === sh.b));
    const c = await req(db.transaction('v').objectStore('v').get(7));
    L.push('cycle identity ' + (c.self === c));
    L.push('live ' + desc(await req(db.transaction('v').objectStore('v').get('live'))));
    const g1 = await req(db.transaction('v').objectStore('v').get(6)), g2 = await req(db.transaction('v').objectStore('v').get(6));
    L.push('fresh objects ' + (g1 !== g2));
    db.close();
  },

  async persist(L) {
    await delDb('t-persist');
    const db = await open('t-persist', 1, d => d.createObjectStore('s', { autoIncrement: true }));
    {
      const tx = db.transaction('s', 'readwrite');
      tx.objectStore('s').add({ big: 'x'.repeat(1000) });
      tx.objectStore('s').add({ n: [1, 2, 3] });
      await done(tx);
    }
    db.close();
    // (the C# side forgets its in-memory state here, so the reopen reads the files back)
    globalThis.__reload?.();
    const db2 = await open('t-persist');
    L.push('reopened v' + db2.version + ' ' + desc((await req(db2.transaction('s').objectStore('s').getAll())).map(v => v.n ?? v.big.length)));
    {
      const tx = db2.transaction('s', 'readwrite');
      L.push('next key ' + await req(tx.objectStore('s').add('after')));
      await done(tx);
    }
    L.push('databases ' + (await indexedDB.databases()).filter(d => d.name === 't-persist').map(d => d.name + '@' + d.version).join(','));
    db2.close();
  },
};

const urls = [
  ['https://user:pw@Example.COM:443/a/./b/../c?x=1 2#frag ment'], ['http://example.com:8080/%7Efoo/'], ['HTTP://example.com/a\\b'],
  ['../x?y#z', 'http://h/a/b/c'], ['//other/p', 'https://h/a'], ['?q=1', 'http://h/a/b?old#f'], ['#f2', 'http://h/a?q'], ['', 'http://h/a?q#f'],
  ['http://192.168.0.1:80/'], ['http://0x7f.1/'], ['http://[::1]:8080/x'], ['http://[2001:db8:0:0:1:0:0:1]/'], ['file:///Users/me/a%20b.txt'],
  ['./sfxWorker.ts', 'file:///src/audio/bank.ts'], ['mailto:someone@example.com'], ['data:text/plain,hello world'], ['not a url'], ['http://'],
  ['http://exa mple.com/'], ['https://h/p?a=%zz&b=é'], ['ws://h:80/'], ['http://h:99999/'], ['blob:https://h/uuid'], ['http://h/a/%2e%2E/b'],
  ['http://h/?q=\'x\''], ['custom://Host/Path?Q#F'], ['http://h/π?π#π'],
];

function urlCases(L) {
  for (const [u, b] of urls) {
    try {
      const x = b === undefined ? new URL(u) : new URL(u, b);
      L.push(`${u} | ${b ?? ''} → ${x.href} | ${x.protocol} ${x.username} ${x.password} ${x.host} ${x.hostname} ${x.port} ${x.pathname} ${x.search} ${x.hash} ${x.origin}`);
    } catch (e) { L.push(`${u} | ${b ?? ''} → ${e.name}`); }
  }
  const u = new URL('https://h/p?a=1&b=2');
  u.searchParams.append('c', 'x y');
  u.searchParams.set('a', '9');
  L.push('live ' + u.href + ' ' + u.search);
  u.search = '?z=1&z=2';
  L.push('search set ' + u.searchParams.getAll('z').join(',') + ' ' + u.href);
  u.hash = 'h h'; u.pathname = '/new path/x'; u.port = '8443'; u.hostname = 'Other.com';
  L.push('setters ' + u.href);
  u.protocol = 'http'; L.push('protocol ' + u.href);
  u.href = 'http://a.b/c'; L.push('href set ' + u.href + ' ' + u.searchParams.toString());
  L.push('canParse ' + URL.canParse('x:y') + ' ' + URL.canParse('nope') + ' ' + URL.canParse('/p', 'http://h') + ' parse ' + URL.parse('nope'));
  L.push('toString ' + String(new URL('http://h/a')) + ' json ' + JSON.stringify({ u: new URL('http://h/a') }));
}

function searchParamsCases(L) {
  const p = new URLSearchParams('?a=1&b=2&a=3&c=%20x+y&d=&e&=f&g=%E2%82%AC&h=a=b');
  L.push('get ' + [p.get('a'), p.get('b'), p.get('c'), p.get('d'), p.get('e'), p.get(''), p.get('g'), p.get('h'), p.get('zz')].map(desc).join(','));
  L.push('getAll ' + desc(p.getAll('a')) + ' has ' + p.has('a') + p.has('zz') + p.has('a', '3') + p.has('a', '4') + ' size ' + p.size);
  p.append('n', 'v w&x'); p.set('a', 'one'); p.delete('b'); p.delete('h', 'nope');
  L.push('mutated ' + p.toString());
  p.sort(); L.push('sorted ' + p.toString());
  L.push('entries ' + [...p].map(([k, v]) => k + '=' + v).join('|'));
  L.push('keys ' + [...p.keys()].join(',') + ' values ' + [...p.values()].join(','));
  const fe = []; p.forEach((v, k) => fe.push(k + ':' + v)); L.push('forEach ' + fe.join(','));
  L.push('from record ' + new URLSearchParams({ x: '1', y: 'two words' }).toString());
  L.push('from pairs ' + new URLSearchParams([['a', '1'], ['a', '2'], ['ü', '€']]).toString());
  L.push('from params ' + new URLSearchParams(new URLSearchParams('q=1')).toString());
  L.push('special chars ' + new URLSearchParams({ s: "*-._~!'()@#$%^&+=/?:;,[]{}|\\\"<> é😀" }).toString());
  L.push('empty ' + JSON.stringify(new URLSearchParams('').toString()) + ' ' + new URLSearchParams('?').size + ' ' + new URLSearchParams('&&a&&').toString());
}

function encodingCases(L) {
  const b = ['', 'f', 'fo', 'foo', 'foob', 'fooba', 'foobar', 'ÿþ\u0000', 'héllo'];
  L.push('btoa ' + b.map(s => btoa(s)).join(','));
  try { btoa('€'); } catch (e) { L.push('btoa € ' + e.name); }
  const a = ['', 'Zg==', 'Zg', 'Zm8=', 'Zm9v', ' Zm 9v\n', 'Zm9vYg', 'Zg===', 'Z', '!!!!', 'YQ', 'YR', 'aGk=aGk='];
  for (const s of a) { try { L.push(`atob ${JSON.stringify(s)} → ${JSON.stringify(atob(s))}`); } catch (e) { L.push(`atob ${JSON.stringify(s)} → ${e.name}`); } }
  const enc = new TextEncoder();
  L.push('encode ' + [...enc.encode('aé€😀\ud800')].join(','));
  const dec = new TextDecoder();
  L.push('decode ' + JSON.stringify(dec.decode(new Uint8Array([0xef, 0xbb, 0xbf, 0x61, 0xc3, 0xa9, 0xff]))));
  const st = new TextDecoder();
  L.push('stream ' + JSON.stringify(st.decode(new Uint8Array([0xe2, 0x82]), { stream: true }) + '|' + st.decode(new Uint8Array([0xac, 0x21]))));
  try { new TextDecoder('utf-8', { fatal: true }).decode(new Uint8Array([0xff])); } catch (e) { L.push('fatal ' + e.name); }
  L.push('utf-16le ' + JSON.stringify(new TextDecoder('utf-16le').decode(new Uint8Array([0x68, 0, 0x69, 0]))) + ' latin1 ' + JSON.stringify(new TextDecoder('latin1').decode(new Uint8Array([0xe9, 0x80]))));
  const into = new Uint8Array(5); const r = enc.encodeInto('a€😀', into);
  L.push(`encodeInto read=${r.read} written=${r.written} ${[...into].join(',')}`);
  L.push('structuredClone ' + desc(structuredClone({ d: new Date(3), m: new Map([[1, [2]]]), t: new Uint16Array([9]) })));
}

window.__scenarios = { idb, urlCases, searchParamsCases, encodingCases, desc };
