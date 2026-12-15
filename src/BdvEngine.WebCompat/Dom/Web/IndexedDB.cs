using System.Collections;
using BdvEngine.Js;
using Event = BdvEngine.Three.Event;

namespace BdvEngine.Dom;

// IndexedDB (W3C Indexed Database API 3.0) on the engine's event loop.
//
// Requests, transactions and connections behave like the browser's: every request's success / error event is a task
// (BdvEngine.Js.JsEventLoop.QueueTask — run by the DOM tick inside an engine app and by JsEventLoop.Run / Frame in
// tests), a transaction is active while it is being created and during its request callbacks (+ their microtasks, so
// promise wrappers work), it commits automatically once its last request's callbacks ran and nothing new was queued, and
// `complete` fires after the data is on disk. Errors bubble request → transaction → database and abort the
// transaction unless a listener calls preventDefault(); an aborted transaction rolls everything back.
//
// Values are structured clones (BdvEngine.Dom.StructuredClone), taken when put() is called. Each database lives in
// IDBFactory.directory/<name>-<hash>/ (meta.json + one JSON file per record), default ~/.bdv-data/<project>/indexeddb.

/// <summary><c>indexedDB</c> (the <c>IDBFactory</c>): <c>open</c>, <c>deleteDatabase</c>, <c>databases</c>, <c>cmp</c>.</summary>
public sealed class IDBFactory
{
    internal IDBFactory()
    {
    }
    /// <summary>The <c>indexedDB</c> global.</summary>
    public static readonly IDBFactory Instance = new();

    /// <summary>Folder that holds the databases (one sub-folder each). Null = <c>$BDV_INDEXEDDB_DIR</c>, else
    /// <c>~/.bdv-data/&lt;project&gt;/indexeddb</c> (project = the loaded project's name, else the entry assembly's).
    /// Set it before the first <c>open</c>.</summary>
    public static string? directory;
    /// <summary>False keeps every database in memory only (nothing is read or written; tests, private sessions).</summary>
    public static bool persistent = true;
    /// <summary>The folder databases are kept in now.</summary>
    public static string resolvedDirectory => IdbStorage.Root;
    /// <summary>Forget the in-memory state of every database (the next <c>open</c> re-reads disk). Open connections keep
    /// working on their old state; use between independent test runs.</summary>
    public static void resetForTests() => IdbStorage.Reset();

    /// <summary><c>indexedDB.open(name, version?)</c>: <c>upgradeneeded</c> (with the version-change transaction) when the
    /// database is new or older, then <c>success</c> with the connection in <c>result</c>; <c>error</c> (VersionError) when
    /// asking for an older version; <c>blocked</c> while other connections stay open during an upgrade.</summary>
    public IDBOpenDBRequest open(string name, double? version = null)
    {
        if (version is double v && (double.IsNaN(v) || v < 1 || v > 9007199254740991))
            throw new JsError.TypeError($"Failed to execute 'open' on 'IDBFactory': The version provided must not be 0 or negative.");
        DOM.EnsureHooked();
        var req = new IDBOpenDBRequest();
        double? ver = version is double vv ? Math.Floor(vv) : null;
        Enqueue(name, done => OpenSteps(req, name, ver, done));
        return req;
    }

    /// <summary><c>indexedDB.deleteDatabase(name)</c>: <c>success</c> (an <see cref="IDBVersionChangeEvent"/>, newVersion null)
    /// once every connection closed and the data is gone.</summary>
    public IDBOpenDBRequest deleteDatabase(string name)
    {
        DOM.EnsureHooked();
        var req = new IDBOpenDBRequest();
        Enqueue(name, done => DeleteSteps(req, name, done));
        return req;
    }

    /// <summary><c>indexedDB.databases()</c>: name + version of every existing database.</summary>
    public Task<List<IDBDatabaseInfo>> databases() => Task.FromResult(IdbStorage.List().Select(x => new IDBDatabaseInfo(x.name, x.version)).ToList());

    /// <summary><c>indexedDB.cmp(a, b)</c>: −1, 0 or 1 in key order.</summary>
    public double cmp(object? first, object? second) => IdbKey.From(first).CompareTo(IdbKey.From(second));

    // ── open / delete steps (one at a time per database name) ─────────────────────────────────

    // (the page and its workers share a database: each step runs on the loop of the thread that asked for it, and the
    // next one starts when it is done — a worker's open waits for another worker's upgrade, as in the browser)
    private static void Enqueue(string name, Action<Action> op)
    {
        var db = IdbStorage.Get(name);
        var home = JsEventLoop.Current;
        bool kick;
        lock (db)
        {
            db.Ops.Enqueue(() => home.RunOrQueue(() => op(() => { lock (db) db.OpRunning = false; Next(db); })));
            kick = !db.OpRunning;
        }
        if (kick)
            JsEventLoop.QueueTask(() => Next(db));
    }
    private static void Next(IdbDatabaseData db)
    {
        Action step;
        lock (db)
        {
            if (db.OpRunning || db.Ops.Count == 0)
                return;
            db.OpRunning = true;
            step = db.Ops.Dequeue();
        }
        step();
    }

    /// <summary>Fire versionchange at the other open connections; when some stay open, fire <c>blocked</c> and continue
    /// once they close.</summary>
    private static void WaitForOthers(IdbDatabaseData db, IDBDatabase? self, IDBOpenDBRequest req, double oldVersion, double? newVersion, Action go)
    {
        List<IDBDatabase> others;
        lock (db.Connections)
            others = db.Connections.Where(c => c != self && !c._closed).ToList();
        foreach (var c in others)
        if (!c._closed)
            c.dispatchEvent(new IDBVersionChangeEvent("versionchange", oldVersion, newVersion));
        bool waiting;
        lock (db.Connections)
            waiting = db.Connections.Any(c => c != self && !c._closed);
        if (waiting)
        {
            bool started = false;
            db.WaitingForClose = () =>
            {
                if (started)
                    return;
                lock (db.Connections)
                if (db.Connections.Any(c => c != self && !c._closed))
                    return;
                started = true;
                db.WaitingForClose = null;
                JsEventLoop.QueueTask(go);
            };
            req.dispatchEvent(new IDBVersionChangeEvent("blocked", oldVersion, newVersion));
            return;
        }
        go();
    }

    private static void OpenSteps(IDBOpenDBRequest req, string name, double? version, Action done)
    {
        var db = IdbStorage.Get(name);
        double target = version ?? (db.Exists ? db.Version : 1);
        if (db.Exists && db.Version > target)
        {
            req.Fail(new DOMException($"The requested version ({target}) is less than the existing version ({db.Version}).", "VersionError"));
            done();
            return;
        }
        var conn = new IDBDatabase(db);
        if (db.Exists && db.Version == target)
        {
            lock (db.Connections)
                db.Connections.Add(conn);
            req.Succeed(conn);
            done();
            return;
        }
        double oldVersion = db.Exists ? db.Version : 0;
        WaitForOthers(db, null, req, oldVersion, target, () =>
        {
            lock (db.Connections)
                db.Connections.Add(conn);
            bool oldExists = db.Exists;
            db.Version = target;
            db.Exists = true;
            db.Dirty = true;
            conn._version = target;
            var tx = new IDBTransaction(conn, db.Stores.Where(s => !s.Deleted).Select(s => s.Name).ToArray(), "versionchange", upgrade: true);
            tx._openRequest = req;
            tx._undo.Add(() => { db.Version = oldVersion; db.Exists = oldExists; conn._version = oldVersion; });
            req._result = conn;
            req._done = true;
            req.transaction = tx;
            tx._onFinished = committed =>
            {
                req.transaction = null;
                if (committed && !conn._closed)
                    req.Succeed(conn);
                else
                {
                    conn.CloseNow();
                    req._result = null;
                    req.Fail(new DOMException("Version change transaction was aborted in upgradeneeded event handler.", "AbortError"));
                }
                done();
            };
            tx.RunCallback(() => req.dispatchEvent(new IDBVersionChangeEvent("upgradeneeded", oldVersion, target)));
        });
    }

    private static void DeleteSteps(IDBOpenDBRequest req, string name, Action done)
    {
        var db = IdbStorage.Get(name);
        double oldVersion = db.Exists ? db.Version : 0;
        WaitForOthers(db, null, req, oldVersion, null, () =>
        {
            IdbStorage.DeleteFromDisk(db);
            db.Stores.Clear();
            db.Version = 0;
            db.Exists = false;
            db.Dirty = false;
            db.Orphans.Clear();
            req._result = null;
            req._done = true;
            req.dispatchEvent(new IDBVersionChangeEvent("success", oldVersion, null));
            done();
        });
    }
}

/// <summary>An entry of <c>indexedDB.databases()</c>.</summary>
public sealed class IDBDatabaseInfo
{
    public string name
    {
        get;
    }
    public double version
    {
        get;
    }
    public IDBDatabaseInfo(string name, double version)
    {
        this.name = name;
        this.version = version;
    }
}

/// <summary><c>IDBVersionChangeEvent</c>: <c>upgradeneeded</c>, <c>versionchange</c>, <c>blocked</c>, and deleteDatabase's
/// <c>success</c>.</summary>
public sealed class IDBVersionChangeEvent : DomEvent
{
    public double oldVersion
    {
        get;
    }
    public double? newVersion
    {
        get;
    }
    public IDBVersionChangeEvent(string type, double oldVersion, double? newVersion) : base(type) { this.oldVersion = oldVersion; this.newVersion = newVersion; }
}

/// <summary>A sorted list of names (<c>db.objectStoreNames</c>, <c>store.indexNames</c>).</summary>
public sealed class DOMStringList : IReadOnlyList<string>
{
    private readonly List<string> _names;
    internal DOMStringList(IEnumerable<string> names)
    {
        _names = names.ToList();
        _names.Sort(string.CompareOrdinal);
    }
    public int length => _names.Count;
    public int Count => _names.Count;
    public string this[int i] => _names[i];
    public string? item(int index) => index >= 0 && index < _names.Count ? _names[index] : null;
    public bool contains(string name) => _names.Contains(name);
    public IEnumerator<string> GetEnumerator() => _names.GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    public override string ToString() => string.Join(",", _names);
}

/// <summary><c>IDBRequest</c>: <c>result</c> / <c>error</c> once <c>readyState</c> is "done"; <c>success</c> and <c>error</c>
/// events (error bubbles to the transaction and the database).</summary>
public class IDBRequest : EventTarget
{
    internal object? _result;
    internal DOMException? _error;
    internal bool _done;
    internal IDBRequest()
    {
    }

    /// <summary>The operation's result (throws InvalidStateError while pending, like the browser).</summary>
    public object? result => _done ? _result : throw new DOMException("The request has not finished.", "InvalidStateError");
    public DOMException? error => _done ? _error : throw new DOMException("The request has not finished.", "InvalidStateError");
    public string readyState => _done ? "done" : "pending";
    /// <summary>The object store, index or cursor the request was made on (null for open requests).</summary>
    public object? source
    {
        get; internal set;
    }
    public IDBTransaction? transaction
    {
        get; internal set;
    }

    public Delegate? onsuccess
    {
        get => GetHandler("success"); set => SetHandler("success", value);
    }
    public Delegate? onerror
    {
        get => GetHandler("error"); set => SetHandler("error", value);
    }

    internal override EventTarget? GetParentForEvent(Event e) => transaction;

    internal void Succeed(object? result)
    {
        _result = result;
        _error = null;
        _done = true;
        dispatchEvent(new DomEvent("success"));
    }
    /// <summary>Set the error and fire a bubbling, cancelable <c>error</c> event; true when a listener prevented the default.</summary>
    internal bool Fail(DOMException err)
    {
        _result = null;
        _error = err;
        _done = true;
        return !dispatchEvent(new DomEvent("error", new EventInit { bubbles = true, cancelable = true }));
    }
}

/// <summary>A request whose <c>result</c> has a known type (<c>count()</c> → <c>double</c>, <c>getAll()</c> → an array …).</summary>
public sealed class IDBRequest<T> : IDBRequest
{
    internal IDBRequest()
    {
    }
    public new T result => _done ? (T)_result! : throw new DOMException("The request has not finished.", "InvalidStateError");
}

/// <summary><c>indexedDB.open</c> / <c>deleteDatabase</c>'s request: <c>result</c> is the <see cref="IDBDatabase"/>;
/// <c>onupgradeneeded</c>, <c>onblocked</c>.</summary>
public sealed class IDBOpenDBRequest : IDBRequest
{
    internal IDBOpenDBRequest()
    {
    }
    public new IDBDatabase result => _done ? (IDBDatabase)_result! : throw new DOMException("The request has not finished.", "InvalidStateError");
    public Delegate? onupgradeneeded
    {
        get => GetHandler("upgradeneeded"); set => SetHandler("upgradeneeded", value);
    }
    public Delegate? onblocked
    {
        get => GetHandler("blocked"); set => SetHandler("blocked", value);
    }
}

/// <summary>Options of <c>createObjectStore</c> (anonymous objects work too).</summary>
public sealed class IDBObjectStoreParameters
{
    /// <summary>A string, an array of strings, or null (out-of-line keys).</summary>
    public object? keyPath;
    public bool autoIncrement;
}

/// <summary>Options of <c>createIndex</c>.</summary>
public sealed class IDBIndexParameters
{
    public bool unique, multiEntry;
}

/// <summary>A connection to a database (<c>IDBDatabase</c>).</summary>
public sealed class IDBDatabase : EventTarget
{
    internal readonly IdbDatabaseData _db;
    internal double _version;
    internal bool _closed, _closePending;
    internal IDBTransaction? _upgradeTx;
    internal IDBDatabase(IdbDatabaseData db)
    {
        _db = db;
        _version = db.Version;
    }

    public string name => _db.Name;
    public double version => _version;
    public DOMStringList objectStoreNames => new(_db.Stores.Where(s => !s.Deleted).Select(s => s.Name));

    public Delegate? onabort
    {
        get => GetHandler("abort"); set => SetHandler("abort", value);
    }
    public Delegate? onclose
    {
        get => GetHandler("close"); set => SetHandler("close", value);
    }
    public Delegate? onerror
    {
        get => GetHandler("error"); set => SetHandler("error", value);
    }
    public Delegate? onversionchange
    {
        get => GetHandler("versionchange"); set => SetHandler("versionchange", value);
    }

    private IDBTransaction UpgradeTx(string method)
    {
        var tx = _upgradeTx;
        if (tx == null || tx._finished)
            throw new DOMException($"Failed to execute '{method}' on 'IDBDatabase': The database is not running a version change transaction.", "InvalidStateError");
        if (!tx._active)
            throw new DOMException($"Failed to execute '{method}' on 'IDBDatabase': The transaction is not active.", "TransactionInactiveError");
        return tx;
    }

    /// <summary><c>db.createObjectStore(name, { keyPath, autoIncrement })</c> (only inside <c>upgradeneeded</c>).</summary>
    public IDBObjectStore createObjectStore(string name, object? options = null)
    {
        var tx = UpgradeTx("createObjectStore");
        object? keyPath = null;
        bool autoIncrement = false;
        if (options is IDBObjectStoreParameters p)
        {
            keyPath = p.keyPath;
            autoIncrement = p.autoIncrement;
        }
        else if (options != null)
        {
            keyPath = EventInitReader.Get(options, "keyPath");
            autoIncrement = Js.Js.Truthy(EventInitReader.Get(options, "autoIncrement"));
        }
        keyPath = IdbStorage.NormalizeKeyPath(keyPath);
        if (keyPath != null && !IdbStorage.ValidKeyPath(keyPath))
            throw new DOMException("The keyPath option is not a valid key path.", "SyntaxError");
        if (_db.Store(name) != null)
            throw new DOMException($"An object store with the specified name ('{name}') already exists.", "ConstraintError");
        if (autoIncrement && (keyPath is string[] || keyPath is ""))
            throw new DOMException("The autoIncrement option was set but the keyPath option was empty or an array.", "InvalidAccessError");
        var s = new IdbStoreData { Name = name, KeyPath = keyPath, AutoIncrement = autoIncrement };
        _db.Stores.Add(s);
        _db.Dirty = true;
        tx._undo.Add(() => _db.Stores.Remove(s));
        tx._scope.Add(name);
        return tx.objectStore(name);
    }

    public void deleteObjectStore(string name)
    {
        var tx = UpgradeTx("deleteObjectStore");
        var s = _db.Store(name) ?? throw new DOMException($"The object store '{name}' was not found.", "NotFoundError");
        int at = _db.Stores.IndexOf(s);
        _db.Stores.RemoveAt(at);
        s.Deleted = true;
        _db.Dirty = true;
        foreach (var r in s.Records)
        if (r.File != null)
            tx._orphans.Add(r.File);
        tx._undo.Add(() => { s.Deleted = false; _db.Stores.Insert(Math.Min(at, _db.Stores.Count), s); });
        tx._scope.Remove(name);
    }

    /// <summary><c>db.transaction(storeNames, mode = "readonly")</c>; mode "readonly" or "readwrite".</summary>
    public IDBTransaction transaction(string storeNames, string mode = "readonly", object? options = null) => transaction(new[] { storeNames }, mode, options);
    public IDBTransaction transaction(IEnumerable<string> storeNames, string mode = "readonly", object? options = null)
    {
        if (_closed || _closePending)
            throw new DOMException("Failed to execute 'transaction' on 'IDBDatabase': The database connection is closing.", "InvalidStateError");
        if (_upgradeTx != null && !_upgradeTx._finished)
            throw new DOMException("Failed to execute 'transaction' on 'IDBDatabase': A version change transaction is running.", "InvalidStateError");
        var names = storeNames.Distinct().ToArray();
        if (names.Length == 0)
            throw new DOMException("The storeNames parameter was empty.", "InvalidAccessError");
        foreach (var n in names)
        if (_db.Store(n) == null)
            throw new DOMException($"One of the specified object stores ('{n}') was not found.", "NotFoundError");
        if (mode is not ("readonly" or "readwrite"))
            throw new JsError.TypeError($"The provided value '{mode}' is not a valid enum value of type IDBTransactionMode.");
        var tx = new IDBTransaction(this, names, mode, upgrade: false);
        if (options != null && EventInitReader.Get(options, "durability") is string d)
            tx.durability = d;
        return tx;
    }

    /// <summary>Close the connection once its transactions finish.</summary>
    public void close()
    {
        _closePending = true;
        bool idle;
        lock (_db.Transactions)
            idle = !_db.Transactions.Any(t => t._db == this);
        if (idle)
            CloseNow();
    }

    internal void CloseNow()
    {
        if (_closed)
            return;
        _closed = true;
        _closePending = true;
        lock (_db.Connections)
            _db.Connections.Remove(this);
        _db.WaitingForClose?.Invoke();
    }
}

/// <summary><c>IDBTransaction</c>: <c>objectStore(name)</c>, <c>oncomplete</c> / <c>onerror</c> / <c>onabort</c>, <c>abort()</c>,
/// <c>commit()</c>, <c>error</c>.</summary>
public sealed class IDBTransaction : EventTarget
{
    internal readonly IDBDatabase _db;
    internal readonly IdbDatabaseData _data;
    internal readonly List<string> _scope;
    internal readonly bool _upgrade;
    internal bool _active = true, _started, _finished, _commitRequested, _executing;
    internal readonly Queue<(IDBRequest req, Func<object?> op)> _pending = new();
    internal readonly List<Action> _undo = new();
    internal readonly List<string> _orphans = new();
    internal IDBOpenDBRequest? _openRequest;
    internal Action<bool>? _onFinished;
    private readonly Dictionary<string, IDBObjectStore> _stores = new();
    private DOMException? _error;

    internal IDBTransaction(IDBDatabase db, string[] scope, string mode, bool upgrade)
    {
        _db = db;
        _data = db._db;
        _scope = scope.ToList();
        this.mode = mode;
        _upgrade = upgrade;
        if (upgrade)
            db._upgradeTx = this;
        lock (_data.Transactions)
            _data.Transactions.Add(this);
        // the creating task ends → inactive; then run (or wait for earlier transactions)
        JsEventLoop.QueueTask(() => { if (!_executing) _active = false; Advance(); });
    }

    public string mode
    {
        get;
    }
    public string durability { get; internal set; } = "default";
    public IDBDatabase db => _db;
    public DOMException? error => _error;
    public DOMStringList objectStoreNames => new(_scope);

    public Delegate? oncomplete
    {
        get => GetHandler("complete"); set => SetHandler("complete", value);
    }
    public Delegate? onerror
    {
        get => GetHandler("error"); set => SetHandler("error", value);
    }
    public Delegate? onabort
    {
        get => GetHandler("abort"); set => SetHandler("abort", value);
    }

    internal override EventTarget? GetParentForEvent(Event e) => _db;

    public IDBObjectStore objectStore(string name)
    {
        if (_finished || _commitRequested)
            throw new DOMException("Failed to execute 'objectStore' on 'IDBTransaction': The transaction has finished.", "InvalidStateError");
        if (!_scope.Contains(name))
            throw new DOMException($"Failed to execute 'objectStore' on 'IDBTransaction': The specified object store ('{name}') was not found.", "NotFoundError");
        if (_stores.TryGetValue(name, out var s) && !s._data.Deleted)
            return s;
        var data = _data.Store(name) ?? throw new DOMException($"The object store '{name}' was not found.", "NotFoundError");
        return _stores[name] = new IDBObjectStore(this, data);
    }

    /// <summary>Abort: undo every change, fail the pending requests with AbortError, fire <c>abort</c>.</summary>
    public void abort()
    {
        if (_finished)
            throw new DOMException("Failed to execute 'abort' on 'IDBTransaction': The transaction has already finished.", "InvalidStateError");
        Abort(null, explicitAbort: true);
    }

    /// <summary>Commit as soon as the requests already placed are done (no new requests are accepted).</summary>
    public void commit()
    {
        if (_finished)
            throw new DOMException("Failed to execute 'commit' on 'IDBTransaction': The transaction has finished.", "InvalidStateError");
        if (!_active)
            throw new DOMException("Failed to execute 'commit' on 'IDBTransaction': The transaction is not active.", "InvalidStateError");
        _commitRequested = true;
        _active = false;
        JsEventLoop.QueueTask(Advance);
    }

    // ── request plumbing ──────────────────────────────────────────────────────────────────────

    internal void CheckActive(string method, string iface = "IDBObjectStore")
    {
        if (_finished || !_active || _commitRequested)
            throw new DOMException($"Failed to execute '{method}' on '{iface}': The transaction is not active.", "TransactionInactiveError");
    }
    internal void CheckWritable(string method, string iface = "IDBObjectStore")
    {
        if (mode == "readonly")
            throw new DOMException($"Failed to execute '{method}' on '{iface}': The transaction is read-only.", "ReadOnlyError");
    }

    internal R Add<R>(R req, object source, Func<object?> op) where R : IDBRequest
    {
        req.source = source;
        req.transaction = this;
        _pending.Enqueue((req, op));
        return req;
    }
    /// <summary>Re-queue a cursor's request (continue / advance).</summary>
    internal void Requeue(IDBRequest req, Func<object?> op)
    {
        req._done = false;
        _pending.Enqueue((req, op));
        if (_started && !_executing)
            JsEventLoop.QueueTask(Advance);
    }

    /// <summary>Run <paramref name="dispatch"/> with this transaction active, then drain microtasks (still active: promise
    /// continuations in callbacks may place requests), then deactivate. True when a listener threw.</summary>
    internal bool RunCallback(Action dispatch)
    {
        bool wasActive = _active;
        _active = !_finished;
        _executing = true;
        bool threw = false;
        try
        {
            ListenerErrors.Begin();
            dispatch();
            JsEventLoop.RunMicrotasks();
            DOM.Timers.RunQueued();
            threw = ListenerErrors.End();
        }
        finally { _executing = false; _active = false; }
        if (threw && !_finished)
            Abort(new DOMException("A request's event handler threw an exception.", "AbortError"));
        else if (!_finished)
            JsEventLoop.QueueTask(Advance);
        return threw;
    }

    /// <summary>Run the next request, or commit when none is left and the transaction can no longer get new ones.</summary>
    internal void Advance()
    {
        if (_finished || _executing)
            return;
        if (!_started)
        {
            // transactions run one at a time per database, in creation order
            lock (_data.Transactions)
            foreach (var t in _data.Transactions)
            {
                if (t == this)
                    break;
                if (!t._finished)
                    return;
            }
            _started = true;
        }
        if (_pending.Count > 0)
        {
            if (_active && !_executing)
            {
                JsEventLoop.QueueTask(Advance);
                return;
            }
            var (req, op) = _pending.Dequeue();
            object? result = null;
            DOMException? err = null;
            try
            {
                result = op();
            }
            catch (DOMException de) { err = de; }
            catch (JsError je) { err = new DOMException(je.message, je.name); }
            if (err == null)
            {
                req._result = result;
                req._error = null;
                req._done = true;
                RunCallback(() => req.dispatchEvent(new DomEvent("success")));
            }
            else
            {
                bool prevented = false;
                bool threw = RunCallback(() => prevented = req.Fail(err));
                if (!prevented && !threw && !_finished)
                    Abort(err);
            }
            return;
        }
        if (_active)
            return;   // still in the creating task: more requests may come
        Commit();
    }

    private void Commit()
    {
        if (_finished)
            return;
        _finished = true;
        try
        {
            if (mode != "readonly")
            {
                _data.Orphans.AddRange(_orphans);
                IdbStorage.Save(_data);
            }
        }
        catch (Exception e)
        {
            System.Console.Error.WriteLine($"[indexeddb] could not write '{_data.Name}': {e.Message}");
        }
        Finish();
        dispatchEvent(new DomEvent("complete"));
        JsEventLoop.RunMicrotasks();
        _onFinished?.Invoke(true);
        StartNext();
    }

    internal void Abort(DOMException? err, bool explicitAbort = false)
    {
        if (_finished)
            return;
        _finished = true;
        // abort() leaves error null; failures carry the request's error (or AbortError)
        _error = explicitAbort ? null : err ?? new DOMException("The transaction was aborted.", "AbortError");
        for (int i = _undo.Count - 1; i >= 0; i--)
            _undo[i]();
        _undo.Clear();
        _orphans.Clear();
        // records written by this transaction that were never saved: drop their bytes (they're gone with the undo)
        var failed = _pending.ToList();
        _pending.Clear();
        Finish();
        JsEventLoop.QueueTask(() =>
        {
            foreach (var (req, _) in failed)
            {
                req._result = null;
                req._error = new DOMException("The transaction was aborted, so the request cannot be fulfilled.", "AbortError");
                req._done = true;
                req.dispatchEvent(new DomEvent("error", new EventInit { bubbles = true, cancelable = true }));
            }
            dispatchEvent(new DomEvent("abort", new EventInit { bubbles = true }));
            JsEventLoop.RunMicrotasks();
            _onFinished?.Invoke(false);
            StartNext();
        });
    }

    private void Finish()
    {
        _active = false;
        bool close;
        lock (_data.Transactions)
        {
            _data.Transactions.Remove(this);
            close = _db._closePending && !_data.Transactions.Any(t => t._db == _db);
        }
        if (close)
            _db.CloseNow();
    }

    private void StartNext()
    {
        IDBTransaction[] list;
        lock (_data.Transactions)
            list = _data.Transactions.ToArray();
        // (a transaction of another thread — a worker's — runs on its own loop)
        foreach (var t in list)
        if (!t._finished)
        {
            t._home.QueueTask(t.Advance);
            break;
        }
    }
    /// <summary>The loop of the thread that created this transaction (its events fire there).</summary>
    internal readonly JsEventLoop.LoopRef _home = JsEventLoop.Current;

    /// <summary>Mark a change (undo on abort, persist on commit).</summary>
    internal void Changed(Action undo)
    {
        _undo.Add(undo);
        _data.Dirty = true;
    }
}

/// <summary>Tracks listener exceptions during a dispatch (a throwing success handler aborts its transaction).</summary>
internal static class ListenerErrors
{
    [ThreadStatic] private static int _depth;
    [ThreadStatic] private static bool _threw;
    public static void Begin()
    {
        _depth++;
        if (_depth == 1)
            _threw = false;
    }
    public static bool End()
    {
        _depth--;
        bool t = _threw;
        if (_depth == 0)
            _threw = false;
        return t;
    }
    internal static void Note()
    {
        if (_depth > 0)
            _threw = true;
    }
}

/// <summary><c>IDBObjectStore</c>: put / add / get / getAll / getAllKeys / getKey / count / delete / clear, cursors,
/// indexes.</summary>
public sealed class IDBObjectStore
{
    internal readonly IDBTransaction _tx;
    internal readonly IdbStoreData _data;
    private readonly Dictionary<string, IDBIndex> _indexes = new();
    internal IDBObjectStore(IDBTransaction tx, IdbStoreData data)
    {
        _tx = tx;
        _data = data;
    }

    public string name => _data.Name;
    /// <summary>null (out-of-line keys), a string, or an array of strings.</summary>
    public object? keyPath => _data.KeyPath is string[] a ? new JsArray<string>(a) : _data.KeyPath;
    public bool autoIncrement => _data.AutoIncrement;
    public IDBTransaction transaction => _tx;
    public DOMStringList indexNames => new(_data.Indexes.Where(i => !i.Deleted).Select(i => i.Name));

    private void Check(string method, bool write)
    {
        if (_data.Deleted)
            throw new DOMException($"Failed to execute '{method}' on 'IDBObjectStore': The object store has been deleted.", "InvalidStateError");
        _tx.CheckActive(method);
        if (write)
            _tx.CheckWritable(method);
    }

    /// <summary><c>store.put(value, key?)</c>: insert or replace; <c>result</c> is the key.</summary>
    public IDBRequest<object?> put(object? value, object? key = null) => Store("put", value, key, noOverwrite: false);
    /// <summary><c>store.add(value, key?)</c>: insert (ConstraintError when the key exists); <c>result</c> is the key.</summary>
    public IDBRequest<object?> add(object? value, object? key = null) => Store("add", value, key, noOverwrite: true);

    private IDBRequest<object?> Store(string method, object? value, object? key, bool noOverwrite)
    {
        Check(method, write: true);
        if (key is JsNull)
            key = null;
        if (_data.KeyPath != null && key != null)
            throw new DOMException($"Failed to execute '{method}' on 'IDBObjectStore': The object store uses in-line keys and the key parameter was provided.", "DataError");
        if (_data.KeyPath == null && !_data.AutoIncrement && key == null)
            throw new DOMException($"Failed to execute '{method}' on 'IDBObjectStore': The object store uses out-of-line keys and has no key generator and the key parameter was not provided.", "DataError");
        IdbKey? k = key != null ? IdbKey.From(key) : null;
        var tree = StructuredClone.ToTree(value);
        if (_data.KeyPath != null)
        {
            var kv = IdbStorage.Evaluate(tree, _data.KeyPath, out bool found);
            if (found)
                k = IdbKey.TryFrom(kv) ?? throw new DOMException($"Failed to execute '{method}' on 'IDBObjectStore': Evaluating the object store's key path yielded a value that is not a valid key.", "DataError");
            else if (!_data.AutoIncrement)
                throw new DOMException($"Failed to execute '{method}' on 'IDBObjectStore': Evaluating the object store's key path did not yield a value.", "DataError");
            else if (_data.KeyPath is not string kp || !IdbStorage.CanInject(tree, kp))
                throw new DOMException($"Failed to execute '{method}' on 'IDBObjectStore': A generated key could not be inserted into the value.", "DataError");
        }
        var req = new IDBRequest<object?>();
        return _tx.Add(req, this, () => StoreRecord(tree, k, noOverwrite).ToJs());
    }

    /// <summary>"store a record into an object store".</summary>
    internal IdbKey StoreRecord(object? tree, IdbKey? key, bool noOverwrite)
    {
        var s = _data;
        double oldGen = s.KeyGen;
        if (s.AutoIncrement)
        {
            if (key == null)
            {
                if (s.KeyGen > 9007199254740992)
                    throw new DOMException("The key generator has run out of keys.", "ConstraintError");
                key = IdbKey.Number(s.KeyGen);
                s.KeyGen += 1;
                if (s.KeyPath is string kp)
                    IdbStorage.Inject(tree, kp, key.ToTree());
            }
            else if (key.Type == IdbKey.Kind.Number && key.Num >= s.KeyGen)
                s.KeyGen = Math.Min(Math.Floor(key.Num) + 1, 9007199254740993);
        }
        int at = s.Find(key);
        if (at >= 0 && noOverwrite)
        {
            s.KeyGen = oldGen;
            throw new DOMException("Key already exists in the object store.", "ConstraintError");
        }
        // index keys + unique constraints (before changing anything)
        var ixKeys = new List<(IdbIndexData ix, List<IdbKey> keys)>();
        foreach (var ix in s.Indexes)
        {
            if (ix.Deleted)
                continue;
            var keys = IdbStorage.IndexKeys(ix, tree);
            if (ix.Unique)
                foreach (var ik in keys)
                {
                    int i = ix.FirstAtOrAfter(ik);
                    for (; i < ix.Entries.Count && ix.Entries[i].ik.Equals(ik); i++)
                        if (!ix.Entries[i].pk.Equals(key))
                        {
                            s.KeyGen = oldGen;
                            throw new DOMException("Unable to add key to index '" + ix.Name + "': at least one key does not satisfy the uniqueness requirements.", "ConstraintError");
                        }
                }
            ixKeys.Add((ix, keys));
        }
        var rec = new IdbRecord { Key = key, Bytes = StructuredClone.Write(tree) };
        IdbRecord? old = at >= 0 ? s.Records[at] : null;
        List<(IdbIndexData, IdbKey)>? oldEntries = null;
        if (old != null)
        {
            oldEntries = RemoveIndexEntries(s, key);
            s.Records[at] = rec;
            if (old.File != null)
                _tx._orphans.Add(old.File);
        }
        else
            s.Records.Insert(~at, rec);
        foreach (var (ix, keys) in ixKeys)
        foreach (var ik in keys)
            ix.Add(ik, key);
        var k2 = key;
        _tx.Changed(() =>
        {
            foreach (var (ix, keys) in ixKeys)
            foreach (var ik in keys)
                ix.Remove(ik, k2);
            int i = s.Find(k2);
            if (old != null)
            {
                if (i >= 0)
                    s.Records[i] = old;
                if (old.File != null)
                    _tx._orphans.Remove(old.File);
                if (oldEntries != null)
                foreach (var (ix, ik) in oldEntries)
                    ix.Add(ik, k2);
            }
            else if (i >= 0)
                s.Records.RemoveAt(i);
            s.KeyGen = oldGen;
        });
        return key;
    }

    private static List<(IdbIndexData, IdbKey)> RemoveIndexEntries(IdbStoreData s, IdbKey pk)
    {
        var removed = new List<(IdbIndexData, IdbKey)>();
        foreach (var ix in s.Indexes)
            for (int i = ix.Entries.Count - 1; i >= 0; i--)
                if (ix.Entries[i].pk.Equals(pk))
                {
                    removed.Add((ix, ix.Entries[i].ik));
                    ix.Entries.RemoveAt(i);
                }
        return removed;
    }

    /// <summary><c>store.get(key | range)</c>: the first matching value (undefined → null when none).</summary>
    public IDBRequest<object?> get(object? query)
    {
        Check("get", write: false);
        var range = IDBKeyRange.FromQuery(query, nullAllowed: false)!;
        return _tx.Add(new IDBRequest<object?>(), this, () =>
        {
            foreach (var r in Range(range, "next"))
                return StructuredClone.Read(IdbStorage.ValueBytes(_tx._data, r));
            return null;
        });
    }

    public IDBRequest<object?> getKey(object? query)
    {
        Check("getKey", write: false);
        var range = IDBKeyRange.FromQuery(query, nullAllowed: false)!;
        return _tx.Add(new IDBRequest<object?>(), this, () => { foreach (var r in Range(range, "next")) return r.Key.ToJs(); return null; });
    }

    /// <summary><c>store.getAll(query?, count?)</c>: matching values in key order.</summary>
    public IDBRequest<JsArray<object?>> getAll(object? query = null, double? count = null)
    {
        Check("getAll", write: false);
        var range = IDBKeyRange.FromQuery(query);
        int max = Count(count);
        return _tx.Add(new IDBRequest<JsArray<object?>>(), this, () =>
        {
            var a = new JsArray<object?>();
            foreach (var r in Range(range, "next"))
            {
                if (a.Count >= max)
                    break;
                a.push(StructuredClone.Read(IdbStorage.ValueBytes(_tx._data, r)));
            }
            return a;
        });
    }

    public IDBRequest<JsArray<object?>> getAllKeys(object? query = null, double? count = null)
    {
        Check("getAllKeys", write: false);
        var range = IDBKeyRange.FromQuery(query);
        int max = Count(count);
        return _tx.Add(new IDBRequest<JsArray<object?>>(), this, () =>
        {
            var a = new JsArray<object?>();
            foreach (var r in Range(range, "next"))
            {
                if (a.Count >= max)
                    break;
                a.push(r.Key.ToJs());
            }
            return a;
        });
    }

    internal static int Count(double? count)
    {
        if (count is not double c || c == 0)
            return int.MaxValue;
        if (double.IsNaN(c) || c < 0 || c > 4294967295)
            throw new JsError.TypeError("The count parameter is out of range.");
        return (int)Math.Min(int.MaxValue, Math.Floor(c));
    }

    public IDBRequest<double> count(object? query = null)
    {
        Check("count", write: false);
        var range = IDBKeyRange.FromQuery(query);
        return _tx.Add(new IDBRequest<double>(), this, () => (double)Range(range, "next").Count());
    }

    /// <summary><c>store.delete(key | range)</c>.</summary>
    public IDBRequest<object?> delete(object? query)
    {
        Check("delete", write: true);
        var range = IDBKeyRange.FromQuery(query, nullAllowed: false)!;
        return _tx.Add(new IDBRequest<object?>(), this, () => { DeleteRange(range); return null; });
    }

    internal void DeleteRange(IDBKeyRange? range)
    {
        var s = _data;
        var gone = Range(range, "next").ToList();
        foreach (var r in gone)
        {
            int i = s.Find(r.Key);
            s.Records.RemoveAt(i);
            var entries = RemoveIndexEntries(s, r.Key);
            if (r.File != null)
                _tx._orphans.Add(r.File);
            _tx.Changed(() =>
            {
                int j = s.Find(r.Key);
                if (j < 0)
                    s.Records.Insert(~j, r);
                foreach (var (ix, ik) in entries)
                    ix.Add(ik, r.Key);
                if (r.File != null)
                    _tx._orphans.Remove(r.File);
            });
        }
    }

    public IDBRequest<object?> clear()
    {
        Check("clear", write: true);
        return _tx.Add(new IDBRequest<object?>(), this, () => { DeleteRange(null); return null; });
    }

    /// <summary><c>store.openCursor(query?, direction?)</c>: <c>result</c> is the cursor on each <c>success</c>, null at the
    /// end; <c>cursor.continue()</c> fires <c>success</c> again.</summary>
    public IDBRequest<IDBCursorWithValue?> openCursor(object? query = null, string direction = "next")
    {
        Check("openCursor", write: false);
        var range = IDBKeyRange.FromQuery(query);
        IDBCursor.CheckDirection(direction);
        var req = new IDBRequest<IDBCursorWithValue?>();
        var cur = new IDBCursorWithValue(this, null, range, direction, req);
        return _tx.Add(req, this, cur.Step);
    }

    public IDBRequest<IDBCursor?> openKeyCursor(object? query = null, string direction = "next")
    {
        Check("openKeyCursor", write: false);
        var range = IDBKeyRange.FromQuery(query);
        IDBCursor.CheckDirection(direction);
        var req = new IDBRequest<IDBCursor?>();
        var cur = new IDBCursor(this, null, range, direction, req);
        return _tx.Add(req, this, cur.Step);
    }

    /// <summary>Records of <paramref name="range"/> in key order (reverse for prev directions).</summary>
    internal IEnumerable<IdbRecord> Range(IDBKeyRange? range, string direction)
    {
        var recs = _data.Records;
        bool prev = direction.StartsWith("prev");
        if (!prev)
        {
            int i = range?.Lower is { } lo ? StartIndex(lo, range.lowerOpen) : 0;
            for (; i < recs.Count; i++)
            {
                var r = recs[i];
                if (range != null && !range.Contains(r.Key))
                {
                    if (range.Upper != null && r.Key > range.Upper)
                        yield break;
                    continue;
                }
                yield return r;
            }
        }
        else
        {
            for (int i = recs.Count - 1; i >= 0; i--)
            {
                var r = recs[i];
                if (range != null && !range.Contains(r.Key))
                {
                    if (range.Lower != null && r.Key < range.Lower)
                        yield break;
                    continue;
                }
                yield return r;
            }
        }
    }
    private int StartIndex(IdbKey lo, bool open)
    {
        int i = _data.Find(lo);
        if (i >= 0)
            return open ? i + 1 : i;
        return ~i;
    }

    // ── indexes ───────────────────────────────────────────────────────────────────────────────

    /// <summary><c>store.createIndex(name, keyPath, { unique, multiEntry })</c> (only inside <c>upgradeneeded</c>).</summary>
    public IDBIndex createIndex(string name, object keyPath, object? options = null)
    {
        if (_tx.mode != "versionchange")
            throw new DOMException("Failed to execute 'createIndex' on 'IDBObjectStore': The database is not running a version change transaction.", "InvalidStateError");
        Check("createIndex", write: true);
        var kp = IdbStorage.NormalizeKeyPath(keyPath) ?? throw new DOMException("The keyPath argument contains an invalid key path.", "SyntaxError");
        if (!IdbStorage.ValidKeyPath(kp))
            throw new DOMException("The keyPath argument contains an invalid key path.", "SyntaxError");
        if (_data.Index(name) is { Deleted: false })
            throw new DOMException($"An index with the specified name ('{name}') already exists.", "ConstraintError");
        bool unique = false, multi = false;
        if (options is IDBIndexParameters p)
        {
            unique = p.unique;
            multi = p.multiEntry;
        }
        else if (options != null)
        {
            unique = Js.Js.Truthy(EventInitReader.Get(options, "unique"));
            multi = Js.Js.Truthy(EventInitReader.Get(options, "multiEntry"));
        }
        if (multi && kp is string[])
            throw new DOMException("The keyPath argument was an array and the multiEntry option is true.", "InvalidAccessError");
        var ix = new IdbIndexData { Name = name, KeyPath = kp, Unique = unique, MultiEntry = multi };
        _data.Indexes.Add(ix);
        _tx.Changed(() => _data.Indexes.Remove(ix));
        // populate from the existing records (a unique violation aborts the upgrade, like the browser)
        DOMException? violation = null;
        foreach (var r in _data.Records)
        {
            var v = StructuredClone.Read(IdbStorage.ValueBytes(_tx._data, r));
            foreach (var ik in IdbStorage.IndexKeys(ix, v))
            {
                if (unique && ix.HasKey(ik))
                    violation ??= new DOMException("Unable to add key to index '" + name + "': at least one key does not satisfy the uniqueness requirements.", "ConstraintError");
                ix.Add(ik, r.Key);
            }
        }
        if (violation != null)
            JsEventLoop.QueueTask(() => _tx.Abort(violation));
        return index(name);
    }

    public void deleteIndex(string name)
    {
        if (_tx.mode != "versionchange")
            throw new DOMException("Failed to execute 'deleteIndex' on 'IDBObjectStore': The database is not running a version change transaction.", "InvalidStateError");
        Check("deleteIndex", write: true);
        var ix = _data.Index(name) ?? throw new DOMException($"The specified index ('{name}') was not found.", "NotFoundError");
        int at = _data.Indexes.IndexOf(ix);
        _data.Indexes.RemoveAt(at);
        ix.Deleted = true;
        _indexes.Remove(name);
        _tx.Changed(() => { ix.Deleted = false; _data.Indexes.Insert(Math.Min(at, _data.Indexes.Count), ix); });
    }

    public IDBIndex index(string name)
    {
        if (_data.Deleted || _tx._finished)
            throw new DOMException("Failed to execute 'index' on 'IDBObjectStore': The object store has been deleted or the transaction has finished.", "InvalidStateError");
        if (_indexes.TryGetValue(name, out var i) && !i._data.Deleted)
            return i;
        var data = _data.Index(name);
        if (data == null || data.Deleted)
            throw new DOMException($"The specified index ('{name}') was not found.", "NotFoundError");
        return _indexes[name] = new IDBIndex(this, data);
    }
}

/// <summary><c>IDBIndex</c>: lookups by a secondary key path.</summary>
public sealed class IDBIndex
{
    internal readonly IDBObjectStore _store;
    internal readonly IdbIndexData _data;
    internal IDBIndex(IDBObjectStore store, IdbIndexData data)
    {
        _store = store;
        _data = data;
    }

    public string name => _data.Name;
    public IDBObjectStore objectStore => _store;
    public object keyPath => _data.KeyPath is string[] a ? new JsArray<string>(a) : _data.KeyPath;
    public bool unique => _data.Unique;
    public bool multiEntry => _data.MultiEntry;

    private void Check(string method)
    {
        if (_data.Deleted || _store._data.Deleted)
            throw new DOMException($"Failed to execute '{method}' on 'IDBIndex': The index or its object store has been deleted.", "InvalidStateError");
        _store._tx.CheckActive(method, "IDBIndex");
    }

    internal IEnumerable<(IdbKey ik, IdbKey pk)> Range(IDBKeyRange? range, string direction)
    {
        var es = _data.Entries;
        if (!direction.StartsWith("prev"))
        {
            int i = range?.Lower is { } lo ? _data.FirstAtOrAfter(lo) : 0;
            for (; i < es.Count; i++)
            {
                var e = es[i];
                if (range != null && !range.Contains(e.ik))
                {
                    if (range.Upper != null && e.ik > range.Upper)
                        yield break;
                    continue;
                }
                yield return e;
            }
        }
        else
            for (int i = es.Count - 1; i >= 0; i--)
            {
                var e = es[i];
                if (range != null && !range.Contains(e.ik))
                {
                    if (range.Lower != null && e.ik < range.Lower)
                        yield break;
                    continue;
                }
                yield return e;
            }
    }

    internal object? Value(IdbKey pk)
    {
        var s = _store._data;
        int i = s.Find(pk);
        return i < 0 ? null : StructuredClone.Read(IdbStorage.ValueBytes(_store._tx._data, s.Records[i]));
    }

    public IDBRequest<object?> get(object? query)
    {
        Check("get");
        var range = IDBKeyRange.FromQuery(query, nullAllowed: false);
        return _store._tx.Add(new IDBRequest<object?>(), this, () => { foreach (var e in Range(range, "next")) return Value(e.pk); return null; });
    }
    public IDBRequest<object?> getKey(object? query)
    {
        Check("getKey");
        var range = IDBKeyRange.FromQuery(query, nullAllowed: false);
        return _store._tx.Add(new IDBRequest<object?>(), this, () => { foreach (var e in Range(range, "next")) return e.pk.ToJs(); return null; });
    }
    public IDBRequest<JsArray<object?>> getAll(object? query = null, double? count = null)
    {
        Check("getAll");
        var range = IDBKeyRange.FromQuery(query);
        int max = IDBObjectStore.Count(count);
        return _store._tx.Add(new IDBRequest<JsArray<object?>>(), this, () =>
        {
            var a = new JsArray<object?>();
            foreach (var e in Range(range, "next"))
            {
                if (a.Count >= max)
                    break;
                a.push(Value(e.pk));
            }
            return a;
        });
    }
    public IDBRequest<JsArray<object?>> getAllKeys(object? query = null, double? count = null)
    {
        Check("getAllKeys");
        var range = IDBKeyRange.FromQuery(query);
        int max = IDBObjectStore.Count(count);
        return _store._tx.Add(new IDBRequest<JsArray<object?>>(), this, () =>
        {
            var a = new JsArray<object?>();
            foreach (var e in Range(range, "next"))
            {
                if (a.Count >= max)
                    break;
                a.push(e.pk.ToJs());
            }
            return a;
        });
    }
    public IDBRequest<double> count(object? query = null)
    {
        Check("count");
        var range = IDBKeyRange.FromQuery(query);
        return _store._tx.Add(new IDBRequest<double>(), this, () => (double)Range(range, "next").Count());
    }
    public IDBRequest<IDBCursorWithValue?> openCursor(object? query = null, string direction = "next")
    {
        Check("openCursor");
        var range = IDBKeyRange.FromQuery(query);
        IDBCursor.CheckDirection(direction);
        var req = new IDBRequest<IDBCursorWithValue?>();
        var cur = new IDBCursorWithValue(_store, this, range, direction, req);
        return _store._tx.Add(req, this, cur.Step);
    }
    public IDBRequest<IDBCursor?> openKeyCursor(object? query = null, string direction = "next")
    {
        Check("openKeyCursor");
        var range = IDBKeyRange.FromQuery(query);
        IDBCursor.CheckDirection(direction);
        var req = new IDBRequest<IDBCursor?>();
        var cur = new IDBCursor(_store, this, range, direction, req);
        return _store._tx.Add(req, this, cur.Step);
    }
}

/// <summary><c>IDBCursor</c> (key cursors) — <see cref="IDBCursorWithValue"/> adds <c>value</c>.</summary>
public class IDBCursor
{
    internal readonly IDBObjectStore _store;
    internal readonly IDBIndex? _index;
    internal readonly IDBKeyRange? _range;
    internal readonly IDBRequest _req;
    internal IdbKey? _key, _pk;        // current position
    internal IdbKey? _target, _targetPk;
    internal int _skip;
    internal bool _gotValue;
    private bool _started;

    internal IDBCursor(IDBObjectStore store, IDBIndex? index, IDBKeyRange? range, string direction, IDBRequest req)
    {
        _store = store;
        _index = index;
        _range = range;
        this.direction = direction;
        _req = req;
    }

    internal static void CheckDirection(string d)
    {
        if (d is not ("next" or "nextunique" or "prev" or "prevunique"))
            throw new JsError.TypeError($"The provided value '{d}' is not a valid enum value of type IDBCursorDirection.");
    }

    public string direction
    {
        get;
    }
    public object source => (object?)_index ?? _store;
    public IDBRequest request => _req;
    public object? key => _key?.ToJs();
    public object? primaryKey => _pk?.ToJs();

    /// <summary>Advance to the next record (or to the first one ≥ <paramref name="key"/>).</summary>
    public void @continue(object? key = null)
    {
        CheckIterable("continue");
        if (key != null && key is not JsNull)
        {
            var k = IdbKey.From(key);
            bool fwd = !direction.StartsWith("prev");
            if (_key != null && (fwd ? k <= _key : k >= _key))
                throw new DOMException("The parameter is less than or equal to this cursor's position.", "DataError");
            _target = k;
        }
        Again();
    }
    public void continuePrimaryKey(object? key, object? primaryKey)
    {
        CheckIterable("continuePrimaryKey");
        if (_index == null || direction.EndsWith("unique"))
            throw new DOMException("continuePrimaryKey needs an index cursor with a non-unique direction.", "InvalidAccessError");
        _target = IdbKey.From(key);
        _targetPk = IdbKey.From(primaryKey);
        Again();
    }
    public void advance(double count)
    {
        if (count < 1 || double.IsNaN(count))
            throw new JsError.TypeError("The count parameter must be greater than 0.");
        CheckIterable("advance");
        _skip = (int)Math.Min(int.MaxValue, count) - 1;
        Again();
    }

    private void CheckIterable(string m)
    {
        _store._tx.CheckActive(m, "IDBCursor");
        if (!_gotValue)
            throw new DOMException($"Failed to execute '{m}' on 'IDBCursor': The cursor is being iterated or has iterated past its end.", "InvalidStateError");
    }
    private void Again()
    {
        _gotValue = false;
        _store._tx.Requeue(_req, Step);
    }

    /// <summary>Update the record at the cursor (a put of <paramref name="value"/> at its primary key).</summary>
    public IDBRequest<object?> update(object? value)
    {
        _store._tx.CheckActive("update", "IDBCursor");
        _store._tx.CheckWritable("update", "IDBCursor");
        if (!_gotValue || this is not IDBCursorWithValue)
            throw new DOMException("The cursor is not positioned on a record.", "InvalidStateError");
        var tree = StructuredClone.ToTree(value);
        if (_store._data.KeyPath != null)
        {
            var kv = IdbStorage.Evaluate(tree, _store._data.KeyPath, out bool found);
            if (!found || IdbKey.TryFrom(kv) is not { } k || !k.Equals(_pk))
                throw new DOMException("The effective object store of this cursor uses in-line keys and evaluating the key path of the value parameter results in a different value than the cursor's effective key.", "DataError");
        }
        var pk = _pk!;
        return _store._tx.Add(new IDBRequest<object?>(), this, () => _store.StoreRecord(tree, pk, noOverwrite: false).ToJs());
    }

    /// <summary>Delete the record at the cursor.</summary>
    public IDBRequest<object?> delete()
    {
        _store._tx.CheckActive("delete", "IDBCursor");
        _store._tx.CheckWritable("delete", "IDBCursor");
        if (!_gotValue || this is not IDBCursorWithValue)
            throw new DOMException("The cursor is not positioned on a record.", "InvalidStateError");
        var pk = _pk!;
        return _store._tx.Add(new IDBRequest<object?>(), this, () => { _store.DeleteRange(new IDBKeyRange(pk, pk, false, false)); return null; });
    }

    /// <summary>"iterate a cursor": move to the next matching position; the cursor (or null at the end) is the result.</summary>
    internal object? Step()
    {
        bool fwd = !direction.StartsWith("prev"), unique = direction.EndsWith("unique");
        IEnumerable<(IdbKey k, IdbKey pk)> seq = _index != null ? _index.Range(_range, direction) : _store.Range(_range, direction).Select(r => (r.Key, r.Key));
        foreach (var (k, pk) in seq)
        {
            if (_started && _key != null)
            {
                int c = k.CompareTo(_key);
                if (fwd ? c < 0 : c > 0)
                    continue;
                if (c == 0)
                {
                    if (unique || _index == null)
                        continue;
                    int cp = pk.CompareTo(_pk!);
                    if (fwd ? cp <= 0 : cp >= 0)
                        continue;
                }
            }
            if (_target != null)
            {
                int c = k.CompareTo(_target);
                if (fwd ? c < 0 : c > 0)
                    continue;
                if (c == 0 && _targetPk != null)
                {
                    int cp = pk.CompareTo(_targetPk);
                    if (fwd ? cp < 0 : cp > 0)
                        continue;
                }
            }
            if (unique && _started && _key != null && k.Equals(_key))
                continue;
            if (_skip > 0)
            {
                _skip--;
                _key = k;
                _pk = pk;
                _started = true;
                continue;
            }
            var at = pk;
            // prevunique: the first (lowest primary key) record of this index key
            if (unique && !fwd && _index != null)
            {
                foreach (var e in _index.Range(new IDBKeyRange(k, k, false, false), "next"))
                {
                    at = e.pk;
                    break;
                }
            }
            _key = k;
            _pk = at;
            _started = true;
            _target = null;
            _targetPk = null;
            _gotValue = true;
            Load();
            return this;
        }
        _key = null;
        _pk = null;
        _gotValue = false;
        return null;
    }

    internal virtual void Load()
    {
    }
}

/// <summary><c>IDBCursorWithValue</c>: a cursor with the record's <c>value</c>.</summary>
public sealed class IDBCursorWithValue : IDBCursor
{
    internal IDBCursorWithValue(IDBObjectStore store, IDBIndex? index, IDBKeyRange? range, string direction, IDBRequest req) : base(store, index, range, direction, req) { }
    private object? _value;
    public object? value => _value;
    internal override void Load()
    {
        var s = _store._data;
        int i = s.Find(_pk!);
        _value = i < 0 ? null : StructuredClone.Read(IdbStorage.ValueBytes(_store._tx._data, s.Records[i]));
    }
}
