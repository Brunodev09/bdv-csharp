using System.Reflection;
using System.Reflection.Emit;

namespace BdvEngine.Wasm;

/// <summary>A module's compiled code: one static .NET method per function (imports included, as stubs calling the
/// import's delegate), each taking the <see cref="WasmInstance"/> first; function pointers for <c>call_indirect</c>.</summary>
internal sealed class WasmCompiled
{
    public MethodInfo[] Funcs = Array.Empty<MethodInfo>();
    public IntPtr[] FuncPtrs = Array.Empty<IntPtr>();
    /// <summary>Canonical (structural) type id of every function (call_indirect's signature check).</summary>
    public int[] FuncTypeIds = Array.Empty<int>();
    public int[] TypeIds = Array.Empty<int>();
}

/// <summary>
/// Compiles WebAssembly function bodies to .NET IL (a collectible dynamic assembly, one static method per function): the
/// operands of straight-line code stay on the IL evaluation stack (or are not emitted until used: local.get, constants),
/// and control flow carries them in typed IL locals (one per stack depth and type), so the IL evaluation stack is empty at
/// every label — compact IL that stays under the JIT's MinOpts thresholds for large functions. Integer / float semantics follow the specification through
/// <see cref="WasmOps"/> where IL differs (division traps, shifts masked, NaN-propagating min / max, nearest, copysign,
/// trapping and saturating truncations, correctly rounded unsigned conversions); memory accesses are bounds-checked.
/// Supported: the MVP, sign extension, non-trapping float-to-int, bulk memory, multi-value blocks, mutable globals,
/// reference-type tables (funcref), extended constant expressions. Not supported: SIMD (v128), threads, exceptions, tail
/// calls (a <see cref="WasmCompileError"/>).
/// </summary>
internal static class WasmCompiler
{
    private static int _seq;

    internal static Type Clr(WasmType t) => t switch
    {
        WasmType.I32 => typeof(int),
        WasmType.I64 => typeof(long),
        WasmType.F32 => typeof(float),
        WasmType.F64 => typeof(double),
        WasmType.FuncRef => typeof(int),
        WasmType.ExternRef => typeof(object),
        _ => throw new WasmCompileError("unsupported value type " + t),
    };

    public static WasmCompiled Compile(WasmModule m)
    {
        var c = new WasmCompiled();
        // canonical type ids
        var keys = new Dictionary<string, int>();
        c.TypeIds = m.Types.Select(t => keys.TryGetValue(t.Key, out var id) ? id : keys[t.Key] = keys.Count).ToArray();
        int nf = m.FuncTypes.Count;
        c.FuncTypeIds = m.FuncTypes.Select(t => c.TypeIds[t]).ToArray();

        var ab = AssemblyBuilder.DefineDynamicAssembly(new AssemblyName("BdvWasm" + Interlocked.Increment(ref _seq)), AssemblyBuilderAccess.RunAndCollect);
        var mod = ab.DefineDynamicModule("wasm");
        var tb = mod.DefineType("WasmCode", TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed | TypeAttributes.Class);
        var methods = new MethodBuilder[nf];
        for (int f = 0; f < nf; f++)
        {
            var ft = m.Types[m.FuncTypes[f]];
            if (ft.Results.Length > 1)
                throw new WasmCompileError($"function {f}: multiple results are not supported");
            var ps = new Type[ft.Params.Length + 1];
            ps[0] = typeof(WasmInstance);
            for (int i = 0; i < ft.Params.Length; i++)
                ps[i + 1] = Clr(ft.Params[i]);
            methods[f] = tb.DefineMethod("f" + f, MethodAttributes.Public | MethodAttributes.Static, ft.Results.Length == 1 ? Clr(ft.Results[0]) : typeof(void), ps);
            // fully optimised at first call (no tier-0 code for hot loops that run once)
            methods[f].SetImplementationFlags(MethodImplAttributes.AggressiveOptimization);
        }
        for (int f = 0; f < nf; f++)
        {
            var il = methods[f].GetILGenerator();
            if (f < m.ImportedFuncs)
                EmitImportStub(m, f, il);
            else
            {
                try
                {
                    new FuncEmitter(m, c, f, methods, il).Emit();
                }
                catch (WasmCompileError) { throw; }
                catch (Exception e) { throw new WasmCompileError($"function {f}: {e.Message}"); }
            }
        }
        var type = tb.CreateType()!;
        c.Funcs = new MethodInfo[nf];
        c.FuncPtrs = new IntPtr[nf];
        for (int f = 0; f < nf; f++)
        {
            c.Funcs[f] = type.GetMethod("f" + f)!;
            c.FuncPtrs[f] = c.Funcs[f].MethodHandle.GetFunctionPointer();
        }
        if (FuncEmitter.Debug)
            for (int f = m.ImportedFuncs; f < nf; f++)
                if (c.Funcs[f].GetMethodBody() is { } body && body.GetILAsByteArray() is { Length: > 4000 } ilb)
                {
                    var (instrs, lvRefs, branches) = IlStats(ilb);
                    if (_hist != null)
                    {
                        Console.WriteLine(string.Join(" ", _hist.OrderByDescending(kv => kv.Value).Take(30).Select(kv => kv.Key + ":" + kv.Value)));
                        _hist = null;
                    }
                    Console.WriteLine($"[wasm] f{f}: IL {ilb.Length} bytes, {instrs} instructions, {lvRefs} local references, {branches} branches, {body.LocalVariables.Count} locals (JIT MinOpts above 60000 / 20000 / 8000 / ~2000 blocks / 2000)");
                }
        return c;
    }

    private static Dictionary<short, OpCode>? _opTable;
    internal static Dictionary<string, int>? _hist;
    /// <summary>[debug] IL instruction / local-reference / branch counts (the JIT's MinOpts switch thresholds).</summary>
    private static (int instrs, int lvRefs, int branches) IlStats(byte[] il)
    {
        _opTable ??= typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static).Select(f => (OpCode)f.GetValue(null)!).ToDictionary(o => o.Value);
        int i = 0, n = 0, lv = 0, br = 0;
        while (i < il.Length)
        {
            short v = il[i] == 0xFE ? (short)(0xFE00 | il[i + 1]) : il[i];
            i += il[i] == 0xFE ? 2 : 1;
            var op = _opTable[v];
            n++;
            string nm = op.Name ?? "";
            if (Environment.GetEnvironmentVariable("BDV_WASM_HIST") == "1")
            {
                _hist ??= new();
                _hist[nm] = _hist.GetValueOrDefault(nm) + 1;
            }
            if (nm.StartsWith("ldloc") || nm.StartsWith("stloc") || nm.StartsWith("ldarg") || nm.StartsWith("starg"))
                lv++;
            if (op.FlowControl is FlowControl.Branch or FlowControl.Cond_Branch)
                br++;
            i += op.OperandType switch
            {
                OperandType.InlineNone => 0,
                OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar => 1,
                OperandType.InlineVar => 2,
                OperandType.InlineI8 or OperandType.InlineR => 8,
                OperandType.InlineSwitch => 4 + 4 * BitConverter.ToInt32(il, i),
                _ => 4,
            };
        }
        return (n, lv, br);
    }

    private static void EmitImportStub(WasmModule m, int f, ILGenerator il)
    {
        var ft = m.Types[m.FuncTypes[f]];
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldc_I4, f);
        il.Emit(OpCodes.Ldc_I4, ft.Params.Length);
        il.Emit(OpCodes.Newarr, typeof(object));
        for (int i = 0; i < ft.Params.Length; i++)
        {
            il.Emit(OpCodes.Dup);
            il.Emit(OpCodes.Ldc_I4, i);
            il.Emit(OpCodes.Ldarg, i + 1);
            var t = Clr(ft.Params[i]);
            if (t.IsValueType)
                il.Emit(OpCodes.Box, t);
            il.Emit(OpCodes.Stelem_Ref);
        }
        il.Emit(OpCodes.Call, typeof(WasmInstance).GetMethod(nameof(WasmInstance.CallImport))!);
        if (ft.Results.Length == 0)
            il.Emit(OpCodes.Pop);
        else
        {
            var t = Clr(ft.Results[0]);
            // a JS-style host returns a number (double) or the exact type
            il.Emit(OpCodes.Ldtoken, t);
            il.Emit(OpCodes.Call, typeof(Type).GetMethod(nameof(Type.GetTypeFromHandle))!);
            il.Emit(OpCodes.Call, typeof(WasmCompiler).GetMethod(nameof(ConvertResult), BindingFlags.Public | BindingFlags.Static)!);
            if (t.IsValueType)
                il.Emit(OpCodes.Unbox_Any, t);
        }
        il.Emit(OpCodes.Ret);
    }

    /// <summary>An import's return value as the declared type (JS numbers arrive as double).</summary>
    public static object? ConvertResult(object? v, Type t)
    {
        if (v == null)
            return t.IsValueType ? Activator.CreateInstance(t) : null;
        if (v.GetType() == t)
            return v;
        if (t == typeof(int))
            return v is double d ? BdvEngine.Three.JsMath.toInt32(d) : Convert.ToInt32(v);
        if (t == typeof(float))
            return (float)Convert.ToDouble(v);
        return Convert.ChangeType(v, t);
    }
}

/// <summary>Emits one function body.</summary>
internal sealed class FuncEmitter
{
    private readonly WasmModule _m;
    private readonly WasmCompiled _c;
    private readonly int _f;
    private readonly MethodBuilder[] _methods;
    private readonly ILGenerator _il;
    private readonly WasmFuncType _type;
    private readonly WasmBody _body;
    private WasmReader _r;
    private readonly List<WasmType> _stack = new();
    private readonly Dictionary<(int, WasmType), LocalBuilder> _slots = new();
    private readonly LocalBuilder[] _locals;
    private readonly LocalBuilder _mem;
    private readonly List<Frame> _frames = new();
    internal static readonly bool Debug = Environment.GetEnvironmentVariable("BDV_WASM_DEBUG") == "1";

    private enum Kind
    {
        Func, Block, Loop, If
    }
    private sealed class Frame
    {
        public Kind Kind;
        public Label End;
        public Label Start;
        public Label Else;
        public bool HasElse;
        public int Height;
        public WasmType[] Params = Array.Empty<WasmType>();
        public WasmType[] Results = Array.Empty<WasmType>();
        public bool Unreachable;
        public bool Dead;   // Dead: opened inside unreachable code (never emitted)
        public WasmType[] LabelTypes => Kind == Kind.Loop ? Params : Results;
    }

    public FuncEmitter(WasmModule m, WasmCompiled c, int f, MethodBuilder[] methods, ILGenerator il)
    {
        _m = m;
        _c = c;
        _f = f;
        _methods = methods;
        _il = il;
        _type = m.Types[m.FuncTypes[f]];
        _body = m.Bodies[f - m.ImportedFuncs];
        _r = new WasmReader(m.Bytes, _body.CodeStart, _body.CodeEnd);
        _locals = new LocalBuilder[_body.Locals.Length];
        for (int i = 0; i < _locals.Length; i++)
            _locals[i] = il.DeclareLocal(WasmCompiler.Clr(_body.Locals[i]));
        _mem = il.DeclareLocal(typeof(byte[]));
    }

    // ── stack slots ──
    private LocalBuilder Slot(int depth, WasmType t)
    {
        if (!_slots.TryGetValue((depth, t), out var l))
            _slots[(depth, t)] = l = _il.DeclareLocal(WasmCompiler.Clr(t));
        return l;
    }
    private LocalBuilder Push(WasmType t)
    {
        var l = Slot(_stack.Count, t);
        _stack.Add(t);
        _operands.Add(default);
        return l;
    }

    // ── operands kept off the locals ──
    // Each operand is in its depth's local (Slot), on the IL evaluation stack (IL), or not emitted yet (Local: a
    // `local.get`; Const: a constant) — straight-line code then compiles to plain IL (`local.get a; i32.const 4; i32.add;
    // i32.load` → ldloc mem, ldarg a, ldc 4, add, … ldind) instead of a store / load per operand. That keeps the IL of a
    // large function a fraction of the size, under the JIT's MinOpts thresholds (60 000 IL bytes, 20 000 instructions,
    // 8 000 local references — BDV_WASM_DEBUG=1 prints them), so it is fully optimised. Invariants: the IL operands are
    // one contiguous run, and only deferred operands lie above it; control flow, calls and the rarer instructions put
    // everything in the locals first (SpillAll), so every label sees an empty IL stack; a `local.set` / `local.tee`
    // first materialises the deferred reads of that local.
    private enum OperandKind : byte
    {
        Slot,
        IL,
        Local,
        Const,
    }

    private struct OperandEntry
    {
        public OperandKind K;
        public int Local;
        public long Bits;
    }

    private readonly List<OperandEntry> _operands = new();
    private int _ilStackCount;   // operands currently on the IL evaluation stack
    private int IlStart()
    {
        for (int d = _operands.Count - 1; d >= 0; d--)
        if (_operands[d].K == OperandKind.IL)
        {
            int a = d;
            while (a > 0 && _operands[a - 1].K == OperandKind.IL)
                a--;
            return a;
        }
        return _operands.Count;
    }
    private void AddEnt(WasmType t, OperandEntry e)
    {
        _stack.Add(t);
        _operands.Add(e);
    }
    private void Truncate(int height)
    {
        _stack.RemoveRange(height, _stack.Count - height);
        _operands.RemoveRange(height, _operands.Count - height);
        _ilStackCount = 0;
        foreach (var e in _operands)
        if (e.K == OperandKind.IL)
            _ilStackCount++;
    }
    /// <summary>Emit a deferred operand's value onto the IL stack.</summary>
    private void Materialize(int d)
    {
        var e = _operands[d];
        if (e.K == OperandKind.Local)
        {
            LdLocal(e.Local);
            return;
        }
        switch (_stack[d])
        {
            case WasmType.I32:
                _il.Emit(OpCodes.Ldc_I4, (int)e.Bits);
                break;
            case WasmType.I64:
                _il.Emit(OpCodes.Ldc_I8, e.Bits);
                break;
            case WasmType.F32:
                _il.Emit(OpCodes.Ldc_R4, BitConverter.Int32BitsToSingle((int)e.Bits));
                break;
            case WasmType.F64:
                _il.Emit(OpCodes.Ldc_R8, BitConverter.Int64BitsToDouble(e.Bits));
                break;
            default:
                throw new WasmCompileError($"function {_f}: constant of type {_stack[d]}");
        }
    }
    private bool Deferred(int d) => _operands[d].K is OperandKind.Local or OperandKind.Const;
    /// <summary>Emit operand <paramref name="d"/> (a local or deferred one) onto the IL stack.</summary>
    private void Load(int d)
    {
        if (Deferred(d))
            Materialize(d);
        else
            Ld(Slot(d, _stack[d]));
    }
    private void SpillIL()
    {
        if (_ilStackCount == 0)
            return;
        int a = IlStart();
        for (int d = a + _ilStackCount - 1; d >= a; d--)
        {
            St(Slot(d, _stack[d]));
            _operands[d] = default;
        }
        _ilStackCount = 0;
    }
    /// <summary>Every operand into its local (before control flow, calls and the rarer instructions).</summary>
    private void SpillAll()
    {
        SpillIL();
        for (int d = 0; d < _operands.Count; d++)
        if (Deferred(d))
        {
            Materialize(d);
            St(Slot(d, _stack[d]));
            _operands[d] = default;
        }
    }
    /// <summary>A `local.set` / `local.tee` of local <paramref name="i"/>: its deferred reads take the current value first.</summary>
    private void InvalidateLocal(int i)
    {
        for (int d = 0; d < _operands.Count; d++)
            if (_operands[d].K == OperandKind.Local && _operands[d].Local == i)
            {
                if (_ilStackCount > 0 && d > IlStart())
                    SpillIL();   // (only deferred operands may lie above the IL run)
                Materialize(d);
                St(Slot(d, _stack[d]));
                _operands[d] = default;
            }
    }
    /// <summary>The top <paramref name="n"/> operands on the IL stack, in order.</summary>
    private void Need(int n)
    {
        int w = _stack.Count - n;
        if (w < Cur.Height)
            throw new WasmCompileError($"function {_f}: operand stack underflow");
        // an IL run starting inside the window has operands of the window below it: through the locals
        if (_ilStackCount > 0 && IlStart() > w)
            SpillIL();
        // otherwise everything above the run is deferred: emit it in order (the run then ends at the top)
        int from = _ilStackCount > 0 ? IlStart() + _ilStackCount : w;
        for (int d = from; d < _stack.Count; d++)
        {
            Load(d);
            _operands[d] = new OperandEntry { K = OperandKind.IL };
            _ilStackCount++;
        }
    }
    /// <summary>Deferred operands above the IL run, except the top <paramref name="keep"/>, onto the IL stack (so that
    /// what an instruction pushes after consuming the top <paramref name="keep"/> continues the run).</summary>
    private void FlushDeferred(int keep)
    {
        if (_ilStackCount == 0)
            return;
        for (int d = IlStart() + _ilStackCount; d < _stack.Count - keep; d++)
        {
            Load(d);
            _operands[d] = new OperandEntry { K = OperandKind.IL };
            _ilStackCount++;
        }
    }
    /// <summary>`if` / `br_if`: every operand below the condition into its local, the condition alone on the IL stack
    /// (consumed by the branch that follows).</summary>
    private void CondOnIL()
    {
        int dc = _stack.Count - 1;
        if (dc < Cur.Height)
            throw new WasmCompileError($"function {_f}: operand stack underflow");
        if (_ilStackCount > 1 || (_ilStackCount == 1 && _operands[dc].K != OperandKind.IL))
        {
            SpillAll();
            Ld(Slot(dc, _stack[dc]));
        }
        else
        {
            // (the condition is the only IL operand, or deferred / in its local with none on the IL stack)
            for (int d = 0; d < dc; d++)
            if (Deferred(d))
            {
                Materialize(d);
                St(Slot(d, _stack[d]));
                _operands[d] = default;
            }
            if (_operands[dc].K != OperandKind.IL)
                Load(dc);
        }
        _stack.RemoveAt(dc);
        _operands.RemoveAt(dc);
        _ilStackCount = 0;
    }
    /// <summary>The top <paramref name="n"/> operands were consumed from the IL stack.</summary>
    private void Consume(int n)
    {
        _stack.RemoveRange(_stack.Count - n, n);
        _operands.RemoveRange(_operands.Count - n, n);
        _ilStackCount -= n;
    }
    private void PushIL(WasmType t)
    {
        AddEnt(t, new OperandEntry { K = OperandKind.IL });
        _ilStackCount++;
    }
    private void PushDeferred(WasmType t, OperandEntry e) => AddEnt(t, e);
    private static bool LazyOp(byte op) => op is 0x04 or 0x0D or 0x1A or 0x20 or 0x21 or 0x22 or 0x23 or (>= 0x28 and <= 0x3E) or (>= 0x41 and <= 0x44) or 0xFC
        || op >= 0x45 && op <= 0xC4 && op is not (>= 0x6D and <= 0x70) and not (>= 0x7F and <= 0x82);
    private LocalBuilder Pop()
    {
        int d = _stack.Count - 1;
        if (d < Cur.Height)
            throw new WasmCompileError($"function {_f}: operand stack underflow");
        var t = _stack[d];
        _stack.RemoveAt(d);
        _operands.RemoveAt(d);
        return Slot(d, t);
    }
    private WasmType TopType => _stack[^1];
    private void Ld(LocalBuilder l) => _il.Emit(OpCodes.Ldloc, l);
    private void St(LocalBuilder l) => _il.Emit(OpCodes.Stloc, l);
    private Frame Cur => _frames[^1];
    private void ReloadMem()
    {
        _il.Emit(OpCodes.Ldarg_0);
        _il.Emit(OpCodes.Call, Op(nameof(WasmOps.MemBuf)));
        St(_mem);
    }
    private static MethodInfo Op(string name) => typeof(WasmOps).GetMethod(name, BindingFlags.Public | BindingFlags.Static) ?? throw new MissingMethodException(name);

    private (WasmType[] ps, WasmType[] rs) BlockType(long bt)
    {
        if (bt == -1)
            return (Array.Empty<WasmType>(), Array.Empty<WasmType>());
        if (bt <= -0x100)
            return (Array.Empty<WasmType>(), new[] { (WasmType)(-(bt + 0x100)) });
        var t = _m.Types[(int)bt];
        return (t.Params, t.Results);
    }

    // ── locals (params are arguments 1..n) ──
    private WasmType LocalType(int i) => i < _type.Params.Length ? _type.Params[i] : _body.Locals[i - _type.Params.Length];
    private void LdLocal(int i)
    {
        if (i < _type.Params.Length)
            _il.Emit(OpCodes.Ldarg, i + 1);
        else
            Ld(_locals[i - _type.Params.Length]);
    }
    private void StLocal(int i)
    {
        if (i < _type.Params.Length)
            _il.Emit(OpCodes.Starg, i + 1);
        else
            St(_locals[i - _type.Params.Length]);
    }

    /// <summary>Copy the top <paramref name="types"/>.Length operands into the slots a branch to a frame of height
    /// <paramref name="height"/> expects.</summary>
    private void CarryTo(int height, WasmType[] types)
    {
        int n = types.Length, src = _stack.Count - n;
        if (src == height)
            return;
        for (int k = 0; k < n; k++)
        {
            Ld(Slot(src + k, types[k]));
            St(Slot(height + k, types[k]));
        }
    }

    private void BranchTo(int depth)
    {
        var fr = _frames[_frames.Count - 1 - depth];
        CarryTo(fr.Height, fr.LabelTypes);
        _il.Emit(OpCodes.Br, fr.Kind == Kind.Loop ? fr.Start : fr.End);
    }

    private void SetUnreachable()
    {
        Cur.Unreachable = true;
        Truncate(Cur.Height);
    }

    public void Emit()
    {
        ReloadMem();
        var func = new Frame { Kind = Kind.Func, End = _il.DefineLabel(), Height = 0, Results = _type.Results };
        _frames.Add(func);
        while (_frames.Count > 0)
        {
            byte op = _r.Byte();
            if (Cur.Unreachable || Cur.Dead)
            {
                SkipOrControl(op);
                continue;
            }
            Instr(op);
        }
        if (!_r.End)
            throw new WasmCompileError($"function {_f}: code after the final end");
        EmitTrapBlocks();
        if (Debug)
            Console.WriteLine($"[wasm] f{_f}: {_body.CodeEnd - _body.CodeStart} bytes, {_locals.Length} locals, {_slots.Count} stack slots, IL {_il.ILOffset} bytes");
    }

    private readonly Dictionary<string, Label> _traps = new();
    private Label TrapLabel(string what)
    {
        if (!_traps.TryGetValue(what, out var l))
            _traps[what] = l = _il.DefineLabel();
        return l;
    }
    /// <summary>The shared trap blocks (after the function's last ret): throw, never fall through.</summary>
    private void EmitTrapBlocks()
    {
        foreach (var (what, l) in _traps)
        {
            _il.MarkLabel(l);
            _il.Emit(OpCodes.Ldstr, what);
            _il.Emit(OpCodes.Call, Op(nameof(WasmOps.Trap)));
            _il.Emit(OpCodes.Ldnull);
            _il.Emit(OpCodes.Throw);
        }
    }

    /// <summary>Unreachable code: parse it (nested blocks tracked) without emitting.</summary>
    private void SkipOrControl(byte op)
    {
        switch (op)
        {
            case 0x02:
            case 0x03:
            case 0x04:
                _r.BlockType();
                _frames.Add(new Frame { Kind = op == 0x03 ? Kind.Loop : op == 0x04 ? Kind.If : Kind.Block, Dead = true, Height = _stack.Count });
                return;
            case 0x05:
                if (Cur.Dead)
                    return;
                Else();
                return;
            case 0x0B:
                if (Cur.Dead)
                {
                    _frames.RemoveAt(_frames.Count - 1);
                    return;
                }
                End();
                return;
        }
        SkipImmediates(op);
    }

    private void Else()
    {
        var fr = Cur;
        if (fr.Kind != Kind.If)
            throw new WasmCompileError($"function {_f}: else outside if");
        if (!fr.Unreachable)
            _il.Emit(OpCodes.Br, fr.End);
        _il.MarkLabel(fr.Else);
        fr.HasElse = true;
        fr.Unreachable = false;
        Truncate(fr.Height);
        foreach (var t in fr.Params)
            AddEnt(t, default);
    }

    private void End()
    {
        var fr = Cur;
        _frames.RemoveAt(_frames.Count - 1);
        if (fr.Kind == Kind.If && !fr.HasElse)
            _il.MarkLabel(fr.Else);
        if (fr.Kind != Kind.Loop)
            _il.MarkLabel(fr.End);
        Truncate(fr.Height);
        foreach (var t in fr.Results)
            AddEnt(t, default);
        if (fr.Kind == Kind.Func)
        {
            if (_type.Results.Length == 1)
                Ld(Slot(0, _type.Results[0]));
            _il.Emit(OpCodes.Ret);
        }
    }

    private void Instr(byte op)
    {
        var il = _il;
        if (!LazyOp(op))
            SpillAll();
        switch (op)
        {
            case 0x00:
                il.Emit(OpCodes.Ldstr, "unreachable");
                il.Emit(OpCodes.Call, Op(nameof(WasmOps.Trap)));
                SetUnreachable();
                return;
            case 0x01:
                return;
            case 0x02:
            case 0x03:
                {
                    var (ps, rs) = BlockType(_r.BlockType());
                    var fr = new Frame { Kind = op == 0x03 ? Kind.Loop : Kind.Block, End = il.DefineLabel(), Params = ps, Results = rs, Height = _stack.Count - ps.Length };
                    if (op == 0x03)
                    {
                        fr.Start = il.DefineLabel();
                        il.MarkLabel(fr.Start);
                    }
                    _frames.Add(fr);
                    return;
                }
            case 0x04:
                {
                    var (ps, rs) = BlockType(_r.BlockType());
                    CondOnIL();
                    var fr = new Frame { Kind = Kind.If, End = il.DefineLabel(), Else = il.DefineLabel(), Params = ps, Results = rs, Height = _stack.Count - ps.Length };
                    il.Emit(OpCodes.Brfalse, fr.Else);
                    _frames.Add(fr);
                    return;
                }
            case 0x05:
                Else();
                return;
            case 0x0B:
                End();
                return;
            case 0x0C:
                BranchTo((int)_r.U32());
                SetUnreachable();
                return;
            case 0x0D:
                {
                    int depth = (int)_r.U32();
                    CondOnIL();
                    var skip = il.DefineLabel();
                    il.Emit(OpCodes.Brfalse, skip);
                    BranchTo(depth);
                    il.MarkLabel(skip);
                    return;
                }
            case 0x0E:
                {
                    uint n = _r.U32();
                    var targets = new int[n];
                    for (int i = 0; i < n; i++)
                        targets[i] = (int)_r.U32();
                    int def = (int)_r.U32();
                    var idx = Pop();
                    var tramps = new Label[n];
                    for (int i = 0; i < n; i++)
                        tramps[i] = il.DefineLabel();
                    Ld(idx);
                    il.Emit(OpCodes.Switch, tramps);
                    BranchTo(def);
                    for (int i = 0; i < n; i++)
                    {
                        il.MarkLabel(tramps[i]);
                        BranchTo(targets[i]);
                    }
                    SetUnreachable();
                    return;
                }
            case 0x0F:
                BranchTo(_frames.Count - 1);
                SetUnreachable();
                return;
            case 0x10:
                Call((int)_r.U32());
                return;
            case 0x11:
                {
                    int ti = (int)_r.U32();
                    int table = (int)_r.U32();
                    var ft = _m.Types[ti];
                    var idx = Pop();
                    int baseDepth = _stack.Count - ft.Params.Length;
                    il.Emit(OpCodes.Ldarg_0);
                    for (int k = 0; k < ft.Params.Length; k++)
                        Ld(Slot(baseDepth + k, ft.Params[k]));
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldc_I4, table);
                    Ld(idx);
                    il.Emit(OpCodes.Ldc_I4, _c.TypeIds[ti]);
                    il.Emit(OpCodes.Call, Op(nameof(WasmOps.IndirectPtr)));
                    var ps = new Type[ft.Params.Length + 1];
                    ps[0] = typeof(WasmInstance);
                    for (int k = 0; k < ft.Params.Length; k++)
                        ps[k + 1] = WasmCompiler.Clr(ft.Params[k]);
                    if (ft.Results.Length > 1)
                        throw new WasmCompileError("multiple results");
                    il.EmitCalli(OpCodes.Calli, System.Reflection.CallingConventions.Standard, ft.Results.Length == 1 ? WasmCompiler.Clr(ft.Results[0]) : typeof(void), ps, null);
                    for (int k = 0; k < ft.Params.Length; k++)
                        Pop();
                    if (ft.Results.Length == 1)
                        St(Push(ft.Results[0]));
                    ReloadMem();
                    return;
                }
            case 0x1A:
                if (Deferred(_stack.Count - 1))
                {
                    _stack.RemoveAt(_stack.Count - 1);
                    _operands.RemoveAt(_operands.Count - 1);
                }
                else if (_operands[^1].K == OperandKind.IL)
                {
                    il.Emit(OpCodes.Pop);
                    Consume(1);
                }
                else
                    Pop();
                return;
            case 0x1B:
            case 0x1C:
                {
                    if (op == 0x1C)
                    {
                        uint n = _r.U32();
                        for (int i = 0; i < n; i++)
                            _r.ValType();
                    }
                    var cond = Pop();
                    var b = Pop();
                    var t = TopType;
                    var a = Slot(_stack.Count - 1, t);
                    var skip = il.DefineLabel();
                    Ld(cond);
                    il.Emit(OpCodes.Brtrue, skip);
                    Ld(b);
                    St(a);
                    il.MarkLabel(skip);
                    return;
                }
            case 0x20:
                {
                    int i = (int)_r.U32();
                    PushDeferred(LocalType(i), new OperandEntry { K = OperandKind.Local, Local = i });
                    return;
                }
            case 0x21:
                {
                    int i = (int)_r.U32();
                    InvalidateLocal(i);
                    Need(1);
                    StLocal(i);
                    Consume(1);
                    return;
                }
            case 0x22:
                {
                    int i = (int)_r.U32();
                    InvalidateLocal(i);
                    Need(1);
                    il.Emit(OpCodes.Dup);
                    StLocal(i);
                    return;
                }
            case 0x23:
                {
                    int g = (int)_r.U32();
                    var t = GlobalType(g);
                    FlushDeferred(0);
                    LdGlobalCell(g);
                    il.Emit(OpCodes.Ldfld, GlobalField(t));
                    PushIL(t);
                    return;
                }
            case 0x24:
                {
                    int g = (int)_r.U32();
                    var t = GlobalType(g);
                    var v = Pop();
                    LdGlobalCell(g);
                    Ld(v);
                    il.Emit(OpCodes.Stfld, GlobalField(t));
                    return;
                }
            case 0x25:
                {
                    int t = (int)_r.U32();
                    var i = Pop();
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldc_I4, t);
                    Ld(i);
                    il.Emit(OpCodes.Call, Op(nameof(WasmOps.TableGet)));
                    St(Push(WasmType.FuncRef));
                    return;
                }
            case 0x26:
                {
                    int t = (int)_r.U32();
                    var v = Pop();
                    var i = Pop();
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldc_I4, t);
                    Ld(i);
                    Ld(v);
                    il.Emit(OpCodes.Call, Op(nameof(WasmOps.TableSet)));
                    return;
                }
            case >= 0x28 and <= 0x3E:
                MemOp(op);
                return;
            case 0x3F:
                _r.Byte();
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Call, Op(nameof(WasmOps.MemSize)));
                St(Push(WasmType.I32));
                return;
            case 0x40:
                {
                    _r.Byte();
                    var d = Pop();
                    il.Emit(OpCodes.Ldarg_0);
                    Ld(d);
                    il.Emit(OpCodes.Call, Op(nameof(WasmOps.MemGrow)));
                    St(Push(WasmType.I32));
                    ReloadMem();
                    return;
                }
            case 0x41:
                PushDeferred(WasmType.I32, new OperandEntry { K = OperandKind.Const, Bits = _r.S32() });
                return;
            case 0x42:
                PushDeferred(WasmType.I64, new OperandEntry { K = OperandKind.Const, Bits = _r.S64() });
                return;
            case 0x43:
                PushDeferred(WasmType.F32, new OperandEntry { K = OperandKind.Const, Bits = (int)_r.U32Fixed() });
                return;
            case 0x44:
                PushDeferred(WasmType.F64, new OperandEntry { K = OperandKind.Const, Bits = (long)_r.U64Fixed() });
                return;
            case 0xD0:
                {
                    var t = _r.ValType();
                    if (t == WasmType.FuncRef)
                        il.Emit(OpCodes.Ldc_I4_M1);
                    else
                        il.Emit(OpCodes.Ldnull);
                    St(Push(t));
                    return;
                }
            case 0xD1:
                {
                    var t = TopType;
                    var v = Pop();
                    Ld(v);
                    if (t == WasmType.FuncRef)
                    {
                        il.Emit(OpCodes.Ldc_I4_M1);
                        il.Emit(OpCodes.Ceq);
                    }
                    else
                    {
                        il.Emit(OpCodes.Ldnull);
                        il.Emit(OpCodes.Ceq);
                    }
                    St(Push(WasmType.I32));
                    return;
                }
            case 0xD2:
                il.Emit(OpCodes.Ldc_I4, (int)_r.U32());
                St(Push(WasmType.FuncRef));
                return;
            case 0xFC:
                Misc(_r.U32());
                return;
            case 0xFD:
                throw new WasmCompileError($"function {_f}: SIMD (0xFD) is not supported");
            default:
                if (op >= 0x45 && op <= 0xC4)
                {
                    Numeric(op);
                    return;
                }
                throw new WasmCompileError($"function {_f}: unsupported opcode 0x{op:x2}");
        }
    }

    private WasmType GlobalType(int g)
    {
        if (g < _m.ImportedGlobals)
            return _m.Imports.Where(x => x.Kind == 3).ElementAt(g).GlobalType;
        return _m.Globals[g - _m.ImportedGlobals].Type;
    }
    private void LdGlobalCell(int g)
    {
        _il.Emit(OpCodes.Ldarg_0);
        _il.Emit(OpCodes.Ldfld, typeof(WasmInstance).GetField(nameof(WasmInstance.Globals))!);
        _il.Emit(OpCodes.Ldc_I4, g);
        _il.Emit(OpCodes.Ldelem_Ref);
    }
    private static FieldInfo GlobalField(WasmType t) => typeof(WasmGlobal).GetField(t switch
    {
        WasmType.I32 or WasmType.FuncRef => nameof(WasmGlobal.I32),
        WasmType.I64 => nameof(WasmGlobal.I64),
        WasmType.F32 => nameof(WasmGlobal.F32),
        WasmType.F64 => nameof(WasmGlobal.F64),
        _ => nameof(WasmGlobal.Ref),
    })!;

    private void Call(int f)
    {
        var ft = _m.Types[_m.FuncTypes[f]];
        int baseDepth = _stack.Count - ft.Params.Length;
        _il.Emit(OpCodes.Ldarg_0);
        for (int k = 0; k < ft.Params.Length; k++)
            Ld(Slot(baseDepth + k, ft.Params[k]));
        _il.Emit(OpCodes.Call, _methods[f]);
        for (int k = 0; k < ft.Params.Length; k++)
            Pop();
        if (ft.Results.Length == 1)
            St(Push(ft.Results[0]));
        ReloadMem();
    }

    // ── memory access, operands on the IL stack, no helper call (in a huge function the JIT stops inlining, and a call
    //    per access costs more than the access): the bounds check is the array access of the LAST byte —
    //    `ldelema mem[ea + size − 1]` (an IndexOutOfRangeException, reported as the trap by WasmInstance.Invoke) — and the
    //    unaligned load / store goes through that reference moved back to the first byte ──
    private LocalBuilder? _tA;
    private readonly Dictionary<WasmType, LocalBuilder> _tV = new();
    private LocalBuilder TempA => _tA ??= _il.DeclareLocal(typeof(int));
    private LocalBuilder TempV(WasmType t)
    {
        if (!_tV.TryGetValue(t, out var l))
            _tV[t] = l = _il.DeclareLocal(WasmCompiler.Clr(t));
        return l;
    }
    /// <summary>Remove the top <paramref name="n"/> operands (whatever their state) from the bookkeeping.</summary>
    private void DropTop(int n)
    {
        for (int d = _stack.Count - n; d < _stack.Count; d++)
        if (_operands[d].K == OperandKind.IL)
            _ilStackCount--;
        _stack.RemoveRange(_stack.Count - n, n);
        _operands.RemoveRange(_operands.Count - n, n);
    }
    /// <summary>[mem, address operand d] onto the IL stack (d is the IL top, in its local, or deferred).</summary>
    private void MemAndAddr(int d)
    {
        if (_operands[d].K == OperandKind.IL)
        {
            St(TempA);
            Ld(_mem);
            Ld(TempA);
        }
        else
        {
            Ld(_mem);
            Load(d);
        }
    }
    /// <summary>[mem, addr] → a reference to byte addr + offset of the memory, bounds-checked for <paramref name="size"/> bytes.</summary>
    private void ElementRef(uint offset, int size)
    {
        var il = _il;
        il.Emit(OpCodes.Conv_U);   // (u32) address as a native unsigned int
        ulong k = (ulong)offset + (ulong)(size - 1);
        if (k != 0)
        {
            if (k <= int.MaxValue)
                il.Emit(OpCodes.Ldc_I4, (int)k);
            else
            {
                il.Emit(OpCodes.Ldc_I8, (long)k);
                il.Emit(OpCodes.Conv_U);
            }
            il.Emit(OpCodes.Add);
        }
        il.Emit(OpCodes.Ldelema, typeof(byte));
        if (size > 1)
        {
            il.Emit(OpCodes.Ldc_I4, size - 1);
            il.Emit(OpCodes.Sub);
        }
    }

    private void MemOp(byte op)
    {
        _r.U32();   // alignment hint
        uint offset = _r.U32();
        var il = _il;
        if (op <= 0x35)
        {
            (int size, OpCode ld, WasmType rt) = op switch
            {
                0x28 => (4, OpCodes.Ldind_I4, WasmType.I32),
                0x29 => (8, OpCodes.Ldind_I8, WasmType.I64),
                0x2A => (4, OpCodes.Ldind_R4, WasmType.F32),
                0x2B => (8, OpCodes.Ldind_R8, WasmType.F64),
                0x2C => (1, OpCodes.Ldind_I1, WasmType.I32),
                0x2D => (1, OpCodes.Ldind_U1, WasmType.I32),
                0x2E => (2, OpCodes.Ldind_I2, WasmType.I32),
                0x2F => (2, OpCodes.Ldind_U2, WasmType.I32),
                0x30 => (1, OpCodes.Ldind_I1, WasmType.I64),
                0x31 => (1, OpCodes.Ldind_U1, WasmType.I64),
                0x32 => (2, OpCodes.Ldind_I2, WasmType.I64),
                0x33 => (2, OpCodes.Ldind_U2, WasmType.I64),
                0x34 => (4, OpCodes.Ldind_I4, WasmType.I64),
                _ => (4, OpCodes.Ldind_U4, WasmType.I64),
            };
            if (_stack.Count - 1 < Cur.Height)
                throw new WasmCompileError($"function {_f}: operand stack underflow");
            FlushDeferred(1);
            MemAndAddr(_stack.Count - 1);
            DropTop(1);
            ElementRef(offset, size);
            if (size > 1)
                il.Emit(OpCodes.Unaligned, (byte)1);
            il.Emit(ld);
            if (rt == WasmType.I64 && op >= 0x30)
                il.Emit(op is 0x31 or 0x33 or 0x35 ? OpCodes.Conv_U8 : OpCodes.Conv_I8);
            PushIL(rt);
            return;
        }
        (int sz, OpCode st, WasmType vt) = op switch
        {
            0x36 => (4, OpCodes.Stind_I4, WasmType.I32),
            0x37 => (8, OpCodes.Stind_I8, WasmType.I64),
            0x38 => (4, OpCodes.Stind_R4, WasmType.F32),
            0x39 => (8, OpCodes.Stind_R8, WasmType.F64),
            0x3A => (1, OpCodes.Stind_I1, WasmType.I32),
            0x3B => (2, OpCodes.Stind_I2, WasmType.I32),
            0x3C => (1, OpCodes.Stind_I1, WasmType.I64),
            0x3D => (2, OpCodes.Stind_I2, WasmType.I64),
            _ => (4, OpCodes.Stind_I4, WasmType.I64),
        };
        if (_stack.Count - 2 < Cur.Height)
            throw new WasmCompileError($"function {_f}: operand stack underflow");
        FlushDeferred(2);
        int da = _stack.Count - 2, dv = _stack.Count - 1;
        LocalBuilder? tv = null;
        if (_operands[dv].K == OperandKind.IL)
        {
            tv = TempV(vt);
            St(tv);
        }
        MemAndAddr(da);
        ElementRef(offset, sz);
        if (tv != null)
            Ld(tv);
        else
            Load(dv);
        DropTop(2);
        if (op is 0x3C or 0x3D or 0x3E)
            il.Emit(OpCodes.Conv_I4);
        if (sz > 1)
            il.Emit(OpCodes.Unaligned, (byte)1);
        il.Emit(st);
    }

    private void Misc(uint sub)
    {
        var il = _il;
        if (sub <= 7)
        {
            Need(1);
            Consume(1);
            string fn = sub switch
            {
                0 => nameof(WasmOps.SatF32S32),
                1 => nameof(WasmOps.SatF32U32),
                2 => nameof(WasmOps.SatF64S32),
                3 => nameof(WasmOps.SatF64U32),
                4 => nameof(WasmOps.SatF32S64),
                5 => nameof(WasmOps.SatF32U64),
                6 => nameof(WasmOps.SatF64S64),
                _ => nameof(WasmOps.SatF64U64)
            };
            il.Emit(OpCodes.Call, Op(fn));
            PushIL(sub <= 3 ? WasmType.I32 : WasmType.I64);
            return;
        }
        SpillAll();
        switch (sub)
        {
            case 8:
                {
                    int seg = (int)_r.U32();
                    _r.Byte();
                    var n = Pop();
                    var s = Pop();
                    var d = Pop();
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldc_I4, seg);
                    Ld(d);
                    Ld(s);
                    Ld(n);
                    il.Emit(OpCodes.Call, Op(nameof(WasmOps.MemInit)));
                    return;
                }
            case 9:
                {
                    int seg = (int)_r.U32();
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldc_I4, seg);
                    il.Emit(OpCodes.Call, Op(nameof(WasmOps.DataDrop)));
                    return;
                }
            case 10:
                {
                    _r.Byte();
                    _r.Byte();
                    var n = Pop();
                    var s = Pop();
                    var d = Pop();
                    il.Emit(OpCodes.Ldarg_0);
                    Ld(d);
                    Ld(s);
                    Ld(n);
                    il.Emit(OpCodes.Call, Op(nameof(WasmOps.MemCopy)));
                    return;
                }
            case 11:
                {
                    _r.Byte();
                    var n = Pop();
                    var v = Pop();
                    var d = Pop();
                    il.Emit(OpCodes.Ldarg_0);
                    Ld(d);
                    Ld(v);
                    Ld(n);
                    il.Emit(OpCodes.Call, Op(nameof(WasmOps.MemFill)));
                    return;
                }
            case 12:
                {
                    int seg = (int)_r.U32();
                    int t = (int)_r.U32();
                    var n = Pop();
                    var s = Pop();
                    var d = Pop();
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldc_I4, t);
                    il.Emit(OpCodes.Ldc_I4, seg);
                    Ld(d);
                    Ld(s);
                    Ld(n);
                    il.Emit(OpCodes.Call, Op(nameof(WasmOps.TableInit)));
                    return;
                }
            case 13:
                {
                    int seg = (int)_r.U32();
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldc_I4, seg);
                    il.Emit(OpCodes.Call, Op(nameof(WasmOps.ElemDrop)));
                    return;
                }
            case 14:
                {
                    int td = (int)_r.U32();
                    int ts = (int)_r.U32();
                    var n = Pop();
                    var s = Pop();
                    var d = Pop();
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldc_I4, td);
                    il.Emit(OpCodes.Ldc_I4, ts);
                    Ld(d);
                    Ld(s);
                    Ld(n);
                    il.Emit(OpCodes.Call, Op(nameof(WasmOps.TableCopy)));
                    return;
                }
            case 15:
                {
                    int t = (int)_r.U32();
                    var n = Pop();
                    var init = Pop();
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldc_I4, t);
                    Ld(init);
                    Ld(n);
                    il.Emit(OpCodes.Call, Op(nameof(WasmOps.TableGrow)));
                    St(Push(WasmType.I32));
                    return;
                }
            case 16:
                {
                    int t = (int)_r.U32();
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldc_I4, t);
                    il.Emit(OpCodes.Call, Op(nameof(WasmOps.TableSize)));
                    St(Push(WasmType.I32));
                    return;
                }
            case 17:
                {
                    int t = (int)_r.U32();
                    var n = Pop();
                    var v = Pop();
                    var d = Pop();
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldc_I4, t);
                    Ld(d);
                    Ld(v);
                    Ld(n);
                    il.Emit(OpCodes.Call, Op(nameof(WasmOps.TableFill)));
                    return;
                }
            default:
                throw new WasmCompileError($"function {_f}: unsupported 0xFC {sub}");
        }
    }

    // ── numeric ──
    private void Unary(WasmType outT, Action emit)
    {
        Need(1);
        Consume(1);
        emit();
        PushIL(outT);
    }
    private void Binary(WasmType outT, Action emit)
    {
        Need(2);
        Consume(2);
        emit();
        PushIL(outT);
    }
    private void Call1(WasmType outT, string fn) => Unary(outT, () => _il.Emit(OpCodes.Call, Op(fn)));
    private void Call2(WasmType outT, string fn) => Binary(outT, () => _il.Emit(OpCodes.Call, Op(fn)));
    private void E(OpCode o) => _il.Emit(o);
    /// <summary>Call a BCL method (JIT intrinsics: lzcnt / fmin / frintn / fsqrt … are expanded inline).</summary>
    private void Bcl(Type t, string name, params Type[] args) => _il.Emit(OpCodes.Call, t.GetMethod(name, BindingFlags.Public | BindingFlags.Static, args) ?? throw new MissingMethodException(t.Name + "." + name));

    /// <summary>Integer division / remainder inline, trapping like wasm (divisor 0; signed MIN / −1 overflows for div and
    /// gives 0 for rem).</summary>
    private void DivRem(WasmType t, bool signed, bool div)
    {
        var il = _il;
        var b = Pop();
        var a = Pop();
        bool i64 = t == WasmType.I64;
        Ld(b);
        if (i64)
        {
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Conv_I8);
            il.Emit(OpCodes.Beq, TrapLabel(div ? "divide by zero" : "remainder by zero"));
        }
        else
            il.Emit(OpCodes.Brfalse, TrapLabel(div ? "divide by zero" : "remainder by zero"));
        var res = Slot(_stack.Count, t);
        if (signed)
        {
            var normal = il.DefineLabel();
            var done = il.DefineLabel();
            Ld(b);
            if (i64)
                il.Emit(OpCodes.Ldc_I8, -1L);
            else
                il.Emit(OpCodes.Ldc_I4_M1);
            il.Emit(OpCodes.Bne_Un, normal);
            // b == −1: div → −a (MIN overflows: trap), rem → 0
            if (div)
            {
                Ld(a);
                if (i64)
                    il.Emit(OpCodes.Ldc_I8, long.MinValue);
                else
                    il.Emit(OpCodes.Ldc_I4, int.MinValue);
                il.Emit(OpCodes.Beq, TrapLabel("divide result unrepresentable"));
                Ld(a);
                il.Emit(OpCodes.Neg);
                St(res);
            }
            else
            {
                if (i64)
                {
                    il.Emit(OpCodes.Ldc_I4_0);
                    il.Emit(OpCodes.Conv_I8);
                }
                else
                    il.Emit(OpCodes.Ldc_I4_0);
                St(res);
            }
            il.Emit(OpCodes.Br, done);
            il.MarkLabel(normal);
            Ld(a);
            Ld(b);
            il.Emit(div ? OpCodes.Div : OpCodes.Rem);
            St(res);
            il.MarkLabel(done);
        }
        else
        {
            Ld(a);
            Ld(b);
            il.Emit(div ? OpCodes.Div_Un : OpCodes.Rem_Un);
            St(res);
        }
        Push(t);
    }
    private void Not()
    {
        _il.Emit(OpCodes.Ldc_I4_0);
        _il.Emit(OpCodes.Ceq);
    }

    private void Numeric(byte op)
    {
        const WasmType I = WasmType.I32, L = WasmType.I64, F = WasmType.F32, D = WasmType.F64;
        var il = _il;
        switch (op)
        {
            // i32 / i64 comparisons
            case 0x45:
                Unary(I, () => { E(OpCodes.Ldc_I4_0); E(OpCodes.Ceq); });
                break;
            case 0x50:
                Unary(I, () => { E(OpCodes.Ldc_I4_0); E(OpCodes.Conv_I8); E(OpCodes.Ceq); });
                break;
            case 0x46:
            case 0x51:
                Binary(I, () => E(OpCodes.Ceq));
                break;
            case 0x47:
            case 0x52:
                Binary(I, () => { E(OpCodes.Ceq); Not(); });
                break;
            case 0x48:
            case 0x53:
                Binary(I, () => E(OpCodes.Clt));
                break;
            case 0x49:
            case 0x54:
                Binary(I, () => E(OpCodes.Clt_Un));
                break;
            case 0x4A:
            case 0x55:
                Binary(I, () => E(OpCodes.Cgt));
                break;
            case 0x4B:
            case 0x56:
                Binary(I, () => E(OpCodes.Cgt_Un));
                break;
            case 0x4C:
            case 0x57:
                Binary(I, () => { E(OpCodes.Cgt); Not(); });
                break;
            case 0x4D:
            case 0x58:
                Binary(I, () => { E(OpCodes.Cgt_Un); Not(); });
                break;
            case 0x4E:
            case 0x59:
                Binary(I, () => { E(OpCodes.Clt); Not(); });
                break;
            case 0x4F:
            case 0x5A:
                Binary(I, () => { E(OpCodes.Clt_Un); Not(); });
                break;
            // float comparisons (unordered → false, except ne)
            case 0x5B:
            case 0x61:
                Binary(I, () => E(OpCodes.Ceq));
                break;
            case 0x5C:
            case 0x62:
                Binary(I, () => { E(OpCodes.Ceq); Not(); });
                break;
            case 0x5D:
            case 0x63:
                Binary(I, () => E(OpCodes.Clt));
                break;
            case 0x5E:
            case 0x64:
                Binary(I, () => E(OpCodes.Cgt));
                break;
            case 0x5F:
            case 0x65:
                Binary(I, () => { E(OpCodes.Cgt_Un); Not(); });
                break;
            case 0x60:
            case 0x66:
                Binary(I, () => { E(OpCodes.Clt_Un); Not(); });
                break;
            // i32 arithmetic
            case 0x67:
                Unary(I, () => Bcl(typeof(System.Numerics.BitOperations), "LeadingZeroCount", typeof(uint)));
                break;
            case 0x68:
                Unary(I, () => Bcl(typeof(System.Numerics.BitOperations), "TrailingZeroCount", typeof(uint)));
                break;
            case 0x69:
                Unary(I, () => Bcl(typeof(System.Numerics.BitOperations), "PopCount", typeof(uint)));
                break;
            case 0x6A:
                Binary(I, () => E(OpCodes.Add));
                break;
            case 0x6B:
                Binary(I, () => E(OpCodes.Sub));
                break;
            case 0x6C:
                Binary(I, () => E(OpCodes.Mul));
                break;
            case 0x6D:
                DivRem(I, true, true);
                break;
            case 0x6E:
                DivRem(I, false, true);
                break;
            case 0x6F:
                DivRem(I, true, false);
                break;
            case 0x70:
                DivRem(I, false, false);
                break;
            case 0x71:
                Binary(I, () => E(OpCodes.And));
                break;
            case 0x72:
                Binary(I, () => E(OpCodes.Or));
                break;
            case 0x73:
                Binary(I, () => E(OpCodes.Xor));
                break;
            case 0x74:
                Binary(I, () => { il.Emit(OpCodes.Ldc_I4, 31); E(OpCodes.And); E(OpCodes.Shl); });
                break;
            case 0x75:
                Binary(I, () => { il.Emit(OpCodes.Ldc_I4, 31); E(OpCodes.And); E(OpCodes.Shr); });
                break;
            case 0x76:
                Binary(I, () => { il.Emit(OpCodes.Ldc_I4, 31); E(OpCodes.And); E(OpCodes.Shr_Un); });
                break;
            case 0x77:
                Binary(I, () => Bcl(typeof(System.Numerics.BitOperations), "RotateLeft", typeof(uint), typeof(int)));
                break;
            case 0x78:
                Binary(I, () => Bcl(typeof(System.Numerics.BitOperations), "RotateRight", typeof(uint), typeof(int)));
                break;
            // i64 arithmetic
            case 0x79:
                Unary(L, () => { Bcl(typeof(System.Numerics.BitOperations), "LeadingZeroCount", typeof(ulong)); E(OpCodes.Conv_I8); });
                break;
            case 0x7A:
                Unary(L, () => { Bcl(typeof(System.Numerics.BitOperations), "TrailingZeroCount", typeof(ulong)); E(OpCodes.Conv_I8); });
                break;
            case 0x7B:
                Unary(L, () => { Bcl(typeof(System.Numerics.BitOperations), "PopCount", typeof(ulong)); E(OpCodes.Conv_I8); });
                break;
            case 0x7C:
                Binary(L, () => E(OpCodes.Add));
                break;
            case 0x7D:
                Binary(L, () => E(OpCodes.Sub));
                break;
            case 0x7E:
                Binary(L, () => E(OpCodes.Mul));
                break;
            case 0x7F:
                DivRem(L, true, true);
                break;
            case 0x80:
                DivRem(L, false, true);
                break;
            case 0x81:
                DivRem(L, true, false);
                break;
            case 0x82:
                DivRem(L, false, false);
                break;
            case 0x83:
                Binary(L, () => E(OpCodes.And));
                break;
            case 0x84:
                Binary(L, () => E(OpCodes.Or));
                break;
            case 0x85:
                Binary(L, () => E(OpCodes.Xor));
                break;
            case 0x86:
                Binary(L, () => { E(OpCodes.Conv_I4); il.Emit(OpCodes.Ldc_I4, 63); E(OpCodes.And); E(OpCodes.Shl); });
                break;
            case 0x87:
                Binary(L, () => { E(OpCodes.Conv_I4); il.Emit(OpCodes.Ldc_I4, 63); E(OpCodes.And); E(OpCodes.Shr); });
                break;
            case 0x88:
                Binary(L, () => { E(OpCodes.Conv_I4); il.Emit(OpCodes.Ldc_I4, 63); E(OpCodes.And); E(OpCodes.Shr_Un); });
                break;
            case 0x89:
                Binary(L, () => { E(OpCodes.Conv_I4); Bcl(typeof(System.Numerics.BitOperations), "RotateLeft", typeof(ulong), typeof(int)); });
                break;
            case 0x8A:
                Binary(L, () => { E(OpCodes.Conv_I4); Bcl(typeof(System.Numerics.BitOperations), "RotateRight", typeof(ulong), typeof(int)); });
                break;
            // f32
            case 0x8B:
                Unary(F, () => Bcl(typeof(MathF), "Abs", typeof(float)));
                break;
            case 0x8C:
                Unary(F, () => E(OpCodes.Neg));
                break;
            case 0x8D:
                Unary(F, () => Bcl(typeof(MathF), "Ceiling", typeof(float)));
                break;
            case 0x8E:
                Unary(F, () => Bcl(typeof(MathF), "Floor", typeof(float)));
                break;
            case 0x8F:
                Unary(F, () => Bcl(typeof(MathF), "Truncate", typeof(float)));
                break;
            case 0x90:
                Unary(F, () => Bcl(typeof(MathF), "Round", typeof(float)));
                break;
            case 0x91:
                Unary(F, () => Bcl(typeof(MathF), "Sqrt", typeof(float)));
                break;
            case 0x92:
                Binary(F, () => E(OpCodes.Add));
                break;
            case 0x93:
                Binary(F, () => E(OpCodes.Sub));
                break;
            case 0x94:
                Binary(F, () => E(OpCodes.Mul));
                break;
            case 0x95:
                Binary(F, () => E(OpCodes.Div));
                break;
            case 0x96:
                Binary(F, () => Bcl(typeof(MathF), "Min", typeof(float), typeof(float)));
                break;
            case 0x97:
                Binary(F, () => Bcl(typeof(MathF), "Max", typeof(float), typeof(float)));
                break;
            case 0x98:
                Binary(F, () => Bcl(typeof(MathF), "CopySign", typeof(float), typeof(float)));
                break;
            // f64
            case 0x99:
                Unary(D, () => Bcl(typeof(Math), "Abs", typeof(double)));
                break;
            case 0x9A:
                Unary(D, () => E(OpCodes.Neg));
                break;
            case 0x9B:
                Unary(D, () => Bcl(typeof(Math), "Ceiling", typeof(double)));
                break;
            case 0x9C:
                Unary(D, () => Bcl(typeof(Math), "Floor", typeof(double)));
                break;
            case 0x9D:
                Unary(D, () => Bcl(typeof(Math), "Truncate", typeof(double)));
                break;
            case 0x9E:
                Unary(D, () => Bcl(typeof(Math), "Round", typeof(double)));
                break;
            case 0x9F:
                Unary(D, () => Bcl(typeof(Math), "Sqrt", typeof(double)));
                break;
            case 0xA0:
                Binary(D, () => E(OpCodes.Add));
                break;
            case 0xA1:
                Binary(D, () => E(OpCodes.Sub));
                break;
            case 0xA2:
                Binary(D, () => E(OpCodes.Mul));
                break;
            case 0xA3:
                Binary(D, () => E(OpCodes.Div));
                break;
            case 0xA4:
                Binary(D, () => Bcl(typeof(Math), "Min", typeof(double), typeof(double)));
                break;
            case 0xA5:
                Binary(D, () => Bcl(typeof(Math), "Max", typeof(double), typeof(double)));
                break;
            case 0xA6:
                Binary(D, () => Bcl(typeof(Math), "CopySign", typeof(double), typeof(double)));
                break;
            // conversions
            case 0xA7:
                Unary(I, () => E(OpCodes.Conv_I4));
                break;
            case 0xA8:
                Call1(I, nameof(WasmOps.TruncF32S32));
                break;
            case 0xA9:
                Call1(I, nameof(WasmOps.TruncF32U32));
                break;
            case 0xAA:
                Call1(I, nameof(WasmOps.TruncF64S32));
                break;
            case 0xAB:
                Call1(I, nameof(WasmOps.TruncF64U32));
                break;
            case 0xAC:
                Unary(L, () => E(OpCodes.Conv_I8));
                break;
            case 0xAD:
                Unary(L, () => { E(OpCodes.Conv_U4); E(OpCodes.Conv_U8); });
                break;
            case 0xAE:
                Call1(L, nameof(WasmOps.TruncF32S64));
                break;
            case 0xAF:
                Call1(L, nameof(WasmOps.TruncF32U64));
                break;
            case 0xB0:
                Call1(L, nameof(WasmOps.TruncF64S64));
                break;
            case 0xB1:
                Call1(L, nameof(WasmOps.TruncF64U64));
                break;
            case 0xB2:
                Unary(F, () => E(OpCodes.Conv_R4));
                break;
            case 0xB3:
                Unary(F, () => { E(OpCodes.Conv_U4); E(OpCodes.Conv_U8); E(OpCodes.Conv_R4); });
                break;
            case 0xB4:
                Unary(F, () => E(OpCodes.Conv_R4));
                break;
            case 0xB5:
                Call1(F, nameof(WasmOps.U64ToF32));
                break;
            case 0xB6:
                Unary(F, () => E(OpCodes.Conv_R4));
                break;
            case 0xB7:
                Unary(D, () => E(OpCodes.Conv_R8));
                break;
            case 0xB8:
                Unary(D, () => { E(OpCodes.Conv_R_Un); E(OpCodes.Conv_R8); });
                break;
            case 0xB9:
                Unary(D, () => E(OpCodes.Conv_R8));
                break;
            case 0xBA:
                Call1(D, nameof(WasmOps.U64ToF64));
                break;
            case 0xBB:
                Unary(D, () => E(OpCodes.Conv_R8));
                break;
            case 0xBC:
                Unary(I, () => Bcl(typeof(BitConverter), nameof(BitConverter.SingleToInt32Bits), typeof(float)));
                break;
            case 0xBD:
                Unary(L, () => il.Emit(OpCodes.Call, typeof(BitConverter).GetMethod(nameof(BitConverter.DoubleToInt64Bits))!));
                break;
            case 0xBE:
                Unary(F, () => il.Emit(OpCodes.Call, typeof(BitConverter).GetMethod(nameof(BitConverter.Int32BitsToSingle))!));
                break;
            case 0xBF:
                Unary(D, () => il.Emit(OpCodes.Call, typeof(BitConverter).GetMethod(nameof(BitConverter.Int64BitsToDouble))!));
                break;
            case 0xC0:
                Unary(I, () => { E(OpCodes.Conv_I1); E(OpCodes.Conv_I4); });
                break;
            case 0xC1:
                Unary(I, () => { E(OpCodes.Conv_I2); E(OpCodes.Conv_I4); });
                break;
            case 0xC2:
                Unary(L, () => { E(OpCodes.Conv_I1); E(OpCodes.Conv_I8); });
                break;
            case 0xC3:
                Unary(L, () => { E(OpCodes.Conv_I2); E(OpCodes.Conv_I8); });
                break;
            case 0xC4:
                Unary(L, () => { E(OpCodes.Conv_I4); E(OpCodes.Conv_I8); });
                break;
            default:
                throw new WasmCompileError($"function {_f}: unsupported opcode 0x{op:x2}");
        }
    }

    /// <summary>Read past an instruction's immediates (unreachable code).</summary>
    private void SkipImmediates(byte op)
    {
        switch (op)
        {
            case 0x0C:
            case 0x0D:
            case 0x10:
            case 0x20:
            case 0x21:
            case 0x22:
            case 0x23:
            case 0x24:
            case 0x25:
            case 0x26:
            case 0xD2:
                _r.U32();
                break;
            case 0x0E:
                {
                    uint n = _r.U32();
                    for (uint i = 0; i <= n; i++)
                        _r.U32();
                    break;
                }
            case 0x11:
                _r.U32();
                _r.U32();
                break;
            case 0x1C:
                {
                    uint n = _r.U32();
                    for (int i = 0; i < n; i++)
                        _r.ValType();
                    break;
                }
            case >= 0x28 and <= 0x3E:
                _r.U32();
                _r.U32();
                break;
            case 0x3F:
            case 0x40:
                _r.Byte();
                break;
            case 0x41:
                _r.S32();
                break;
            case 0x42:
                _r.S64();
                break;
            case 0x43:
                _r.Pos += 4;
                break;
            case 0x44:
                _r.Pos += 8;
                break;
            case 0xD0:
                _r.Byte();
                break;
            case 0xFC:
                {
                    uint sub = _r.U32();
                    switch (sub)
                    {
                        case 8:
                            _r.U32();
                            _r.Byte();
                            break;
                        case 9:
                        case 13:
                        case 15:
                        case 16:
                        case 17:
                            _r.U32();
                            break;
                        case 10:
                            _r.Byte();
                            _r.Byte();
                            break;
                        case 11:
                            _r.Byte();
                            break;
                        case 12:
                        case 14:
                            _r.U32();
                            _r.U32();
                            break;
                    }
                    break;
                }
            case 0xFD:
                throw new WasmCompileError($"function {_f}: SIMD (0xFD) is not supported");
        }
    }
}
