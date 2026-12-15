// Functions that may recurse (docs/TSNET.md §10.12 "runaway recursion"): JS engines turn a runaway recursion into a
// catchable RangeError("Maximum call stack size exceeded"); .NET's stack overflow kills the process. tsnet makes such
// functions call JsStack.Check() on entry (one compare of the stack pointer with a per-thread limit) — only the functions
// on a cycle of the program's call graph, so leaf helpers and straight-line code pay nothing.
//
// The graph over-approximates JS dispatch:
//   * a call / `new` whose callee resolves to a declaration (functions, methods, constructors, consts holding a function
//     expression, imports through their aliases) is an edge to it;
//   * a call of a member (`o.update()`, `this.cb()`) is also an edge to every function-like member of that name anywhere
//     in the program (methods, object-literal methods and function-valued properties, `x.m = () => …` assignments): an
//     override, an interface implementation or a replaced method may be the one called;
//   * a function that creates a function (closure, object-literal method, nested class) has an edge to it: a callback is
//     usually called while (or after) its creator runs — `walk(n) { n.kids.forEach(k => walk(k)) }` is a cycle through
//     the arrow; `menu() → lazy() → back() → menu()` (closures in one function) too.
// Calls through function values the graph cannot see (stored callbacks, `any`) go through JsDyn.Call when dynamic, which
// checks too; typed calls of a stored delegate whose recursion has no closure / member-name edge are not covered.
import ts from 'typescript';

type Fn = ts.FunctionLikeDeclaration;

function isFn(n: ts.Node): n is Fn {
  return (ts.isFunctionDeclaration(n) || ts.isMethodDeclaration(n) || ts.isConstructorDeclaration(n) || ts.isGetAccessorDeclaration(n)
    || ts.isSetAccessorDeclaration(n) || ts.isArrowFunction(n) || ts.isFunctionExpression(n)) && !!(n as Fn).body;
}

function memberName(n: ts.Node): string | null {
  const nm = (n as any).name as ts.Node | undefined;
  if (!nm) return null;
  if (ts.isIdentifier(nm) || ts.isPrivateIdentifier(nm) || ts.isStringLiteral(nm)) return nm.text;
  return null;
}

export function recursiveFunctions(checker: ts.TypeChecker, files: readonly ts.SourceFile[]): Set<ts.Node> {
  const fns: Fn[] = [];
  const idx = new Map<ts.Node, number>();
  const byName = new Map<string, number[]>();
  const add = (f: Fn) => { if (!idx.has(f)) { idx.set(f, fns.length); fns.push(f); } return idx.get(f)!; };
  const named = (name: string, i: number) => { let l = byName.get(name); if (!l) byName.set(name, l = []); if (!l.includes(i)) l.push(i); };

  // pass 1: function-likes and the member names they are reachable by
  const collect = (n: ts.Node) => {
    if (isFn(n)) {
      const i = add(n);
      if (ts.isMethodDeclaration(n) || ts.isGetAccessorDeclaration(n) || ts.isSetAccessorDeclaration(n)) { const m = memberName(n); if (m) named(m, i); }
      if (ts.isArrowFunction(n) || ts.isFunctionExpression(n)) {
        let p = n.parent;
        while (p && (ts.isParenthesizedExpression(p) || ts.isAsExpression(p) || ts.isSatisfiesExpression(p) || ts.isTypeAssertionExpression(p))) p = p.parent;
        if (p && (ts.isPropertyAssignment(p) || ts.isPropertyDeclaration(p))) { const m = memberName(p); if (m) named(m, i); }
        else if (p && ts.isBinaryExpression(p) && p.operatorToken.kind === ts.SyntaxKind.EqualsToken && ts.isPropertyAccessExpression(p.left)) named(p.left.name.text, i);
      }
    }
    ts.forEachChild(n, collect);
  };
  for (const sf of files) collect(sf);

  const edges: Set<number>[] = fns.map(() => new Set<number>());
  const declTargets = (sym: ts.Symbol | undefined, out: Set<number>) => {
    if (!sym) return;
    if (sym.flags & ts.SymbolFlags.Alias) { try { sym = checker.getAliasedSymbol(sym); } catch { return; } }
    for (const d of sym.declarations ?? []) {
      if (idx.has(d)) { out.add(idx.get(d)!); continue; }
      if (ts.isVariableDeclaration(d) || ts.isPropertyDeclaration(d) || ts.isPropertyAssignment(d)) {
        let init = d.initializer;
        while (init && (ts.isParenthesizedExpression(init) || ts.isAsExpression(init) || ts.isSatisfiesExpression(init))) init = init.expression;
        if (init && idx.has(init)) out.add(idx.get(init)!);
      }
      if (ts.isClassDeclaration(d) || ts.isClassExpression(d)) for (const m of d.members) if (ts.isConstructorDeclaration(m) && idx.has(m)) out.add(idx.get(m)!);
    }
  };

  // pass 2: edges from each function's own body (nested functions are their own nodes, reached by a "creates" edge)
  for (let i = 0; i < fns.length; i++) {
    const out = edges[i];
    const visit = (n: ts.Node) => {
      if (n !== fns[i] && idx.has(n)) { out.add(idx.get(n)!); return; }
      if (ts.isCallExpression(n) || ts.isNewExpression(n)) {
        let callee: ts.Expression = n.expression;
        while (ts.isParenthesizedExpression(callee) || ts.isNonNullExpression(callee)) callee = callee.expression;
        if (callee.kind === ts.SyntaxKind.SuperKeyword) {
          const cls = ts.findAncestor(n, ts.isClassLike);
          const base = cls?.heritageClauses?.find(h => h.token === ts.SyntaxKind.ExtendsKeyword)?.types[0];
          if (base) declTargets(checker.getSymbolAtLocation(base.expression), out);
        } else {
          const at = ts.isPropertyAccessExpression(callee) ? callee.name : ts.isElementAccessExpression(callee) ? callee.argumentExpression : callee;
          let sym: ts.Symbol | undefined;
          try { sym = checker.getSymbolAtLocation(at); } catch { sym = undefined; }
          declTargets(sym, out);
          if (ts.isPropertyAccessExpression(callee)) {
            const nm = callee.name.text;
            // `f.call(…)` / `f.apply(…)` / `f.bind(…)`: the function itself
            if ((nm === 'call' || nm === 'apply' || nm === 'bind') && !byName.has(nm)) {
              try { declTargets(checker.getSymbolAtLocation(ts.isPropertyAccessExpression(callee.expression) ? callee.expression.name : callee.expression), out); } catch { /* */ }
            }
            for (const j of byName.get(nm) ?? []) out.add(j);
          }
        }
      }
      ts.forEachChild(n, visit);
    };
    const f = fns[i];
    for (const p of f.parameters) visit(p);
    if (f.body) visit(f.body);
    // a constructor runs its class's field initializers (which may create closures / call things)
    if (ts.isConstructorDeclaration(f)) for (const m of f.parent.members) if (ts.isPropertyDeclaration(m) && !m.modifiers?.some(x => x.kind === ts.SyntaxKind.StaticKeyword) && m.initializer) visit(m.initializer);
  }

  // Tarjan's strongly connected components (iterative)
  const n = fns.length;
  const index = new Int32Array(n).fill(-1), low = new Int32Array(n), onStack = new Uint8Array(n);
  const stack: number[] = [];
  const result = new Set<ts.Node>();
  let counter = 0;
  const adj = edges.map(s => [...s]);
  for (let s = 0; s < n; s++) {
    if (index[s] >= 0) continue;
    const work: [number, number][] = [[s, 0]];
    index[s] = low[s] = counter++; stack.push(s); onStack[s] = 1;
    while (work.length) {
      const top = work[work.length - 1];
      const [v, ei] = top;
      if (ei < adj[v].length) {
        top[1]++;
        const w = adj[v][ei];
        if (index[w] < 0) { index[w] = low[w] = counter++; stack.push(w); onStack[w] = 1; work.push([w, 0]); }
        else if (onStack[w]) low[v] = Math.min(low[v], index[w]);
        continue;
      }
      work.pop();
      if (work.length) { const u = work[work.length - 1][0]; low[u] = Math.min(low[u], low[v]); }
      if (low[v] === index[v]) {
        const comp: number[] = [];
        let w: number;
        do { w = stack.pop()!; onStack[w] = 0; comp.push(w); } while (w !== v);
        if (comp.length > 1 || edges[v].has(v)) for (const c of comp) result.add(fns[c]);
      }
    }
  }
  return result;
}
