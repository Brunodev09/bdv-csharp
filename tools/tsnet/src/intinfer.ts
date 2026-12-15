// Integer inference, whole-program part: module constants with integer literal values and constant integer tables
// (module `const` array literals of integers that nothing mutates), plus the type helpers the per-function flow
// analysis (intflow.ts) uses. Which locals are `int` and which expressions use int arithmetic is decided per function
// by FlowInt.
import ts from 'typescript';
import type { Compiler } from './compiler.ts';

export interface Range { lo: number; hi: number }
export const I32_MIN = -2147483648, I32_MAX = 2147483647;
const MAX_ARR = 0x7FFFFFC7;          // .NET Array.MaxLength: a JsArray / typed array never gets longer
const MAX_STR = 0x3FFFFFDF;          // .NET string max length
const SAFE = 2 ** 53;
const SK = ts.SyntaxKind;


export function fits32(r: Range | null | undefined): r is Range { return !!r && r.lo >= I32_MIN && r.hi <= I32_MAX; }


export interface NumTable { len: number; lo: number; hi: number; vals: number[]; ints: boolean }
const MATH_CONSTS = new Set(['E', 'LN10', 'LN2', 'LOG10E', 'LOG2E', 'PI', 'SQRT1_2', 'SQRT2']);
/** C# double literal with the exact value (JS's shortest round-trip form parses back to the same double). */
export function csDouble(v: number): string {
  if (Number.isNaN(v)) return 'double.NaN';
  if (v === Infinity) return 'double.PositiveInfinity';
  if (v === -Infinity) return 'double.NegativeInfinity';
  if (Object.is(v, -0)) return '-0d';
  const t = String(v);
  return (/[.e]/.test(t) ? t : t) + 'd';
}

const TYPED_ARRAYS = new Set(['Int8Array', 'Uint8Array', 'Uint8ClampedArray', 'Int16Array', 'Uint16Array', 'Int32Array', 'Uint32Array', 'Float32Array', 'Float64Array']);

export class IntInfer {
  private c: Compiler;
  private checker: ts.TypeChecker;
  private constInts = new Map<ts.Symbol, number>();
  private final = false;

  constructor(c: Compiler) { this.c = c; this.checker = c.checker; }

  run(files: readonly ts.SourceFile[]) {
    // module constants with integer literal values, and constant integer tables (module const array literals of
    // integers that are only ever read)
    const tables = new Map<ts.Symbol, NumTable>();
    for (const sf of files) {
      for (const st of sf.statements) {
        if (!ts.isVariableStatement(st) || !(st.declarationList.flags & ts.NodeFlags.Const)) continue;
        for (const d of st.declarationList.declarations) {
          if (!ts.isIdentifier(d.name) || !d.initializer) continue;
          const sym = this.checker.getSymbolAtLocation(d.name);
          if (!sym) continue;
          const v = this.literalInt(d.initializer);
          if (v !== null) { this.constInts.set(sym, v); continue; }
          let init = skip(d.initializer);
          if (ts.isAsExpression(init) && ts.isTypeReferenceNode(init.type) && init.type.typeName.getText() === 'const') init = skip(init.expression);
          if (ts.isArrayLiteralExpression(init) && init.elements.length > 0) {
            const vals = init.elements.map(e => this.literalNum(e));
            if (vals.every(x => x !== null)) {
              const vs = vals as number[];
              const ints = vs.every(v => Number.isInteger(v) && v >= I32_MIN && v <= I32_MAX && !Object.is(v, -0));
              tables.set(sym, { len: vs.length, lo: Math.min(...vs), hi: Math.max(...vs), vals: vs, ints });
            }
          }
        }
      }
    }
    if (tables.size) {
      // a table stays constant when every use only reads it
      const READ = new Set(['length', 'indexOf', 'lastIndexOf', 'includes', 'at', 'join', 'slice', 'some', 'every', 'find', 'findIndex', 'map', 'filter', 'forEach', 'reduce', 'concat']);
      for (const sf of files) {
        const visit = (n: ts.Node) => {
          if (ts.isIdentifier(n)) {
            let s = this.checker.getSymbolAtLocation(n);
            if (s && s.flags & ts.SymbolFlags.Alias) { try { s = this.checker.getAliasedSymbol(s); } catch { } }
            if (s && tables.has(s) && !(ts.isVariableDeclaration(n.parent) && n.parent.name === n) && !ts.isImportSpecifier(n.parent) && !ts.isExportSpecifier(n.parent) && !ts.isImportClause(n.parent)) {
              let e: ts.Node = n;
              while (ts.isParenthesizedExpression(e.parent) || ts.isNonNullExpression(e.parent) || (ts.isAsExpression(e.parent) && e.parent.expression === e)) e = e.parent;
              const p = e.parent;
              let ok = false;
              if (ts.isElementAccessExpression(p) && p.expression === e) {
                // a read, not an assignment target / delete / update
                const gp = p.parent;
                ok = !((ts.isBinaryExpression(gp) && gp.left === p && gp.operatorToken.kind >= SK.FirstAssignment && gp.operatorToken.kind <= SK.LastAssignment)
                  || ts.isDeleteExpression(gp) || ((ts.isPrefixUnaryExpression(gp) || ts.isPostfixUnaryExpression(gp)) && (gp.operator === SK.PlusPlusToken || gp.operator === SK.MinusMinusToken)));
              } else if (ts.isPropertyAccessExpression(p) && p.expression === e) {
                const gp = p.parent;
                ok = READ.has(p.name.text) && !(ts.isBinaryExpression(gp) && gp.left === p);
                // callbacks of map/filter/… receive the array as their third argument
                if (ok && ts.isCallExpression(gp) && gp.expression === p && gp.arguments.length) {
                  const cb = skip(gp.arguments[0]);
                  if (['some', 'every', 'find', 'findIndex', 'map', 'filter', 'forEach', 'reduce'].includes(p.name.text))
                    ok = (ts.isArrowFunction(cb) || ts.isFunctionExpression(cb)) && cb.parameters.length <= (p.name.text === 'reduce' ? 3 : 2);
                }
              } else if (ts.isForOfStatement(p) && p.expression === e) ok = true;
              else if (ts.isSpreadElement(p) && ts.isArrayLiteralExpression(p.parent)) ok = true;
              if (!ok) tables.delete(s);
            }
          }
          ts.forEachChild(n, visit);
        };
        visit(sf);
      }
    }
    this.tables = tables;
    this.final = true;
  }

  private tables = new Map<ts.Symbol, NumTable>();
  /** A constant integer table read as `expr[i]` (module const array literal of integers that nothing mutates). */
  constArray(e: ts.Expression): NumTable | null {
    const t = this.constNumArray(e);
    return t && t.ints ? t : null;
  }
  /** A constant number table (module const array literal of number constants that nothing mutates). */
  constNumArray(e: ts.Expression): NumTable | null {
    const x = skip(e);
    if (!ts.isIdentifier(x)) return null;
    let s = this.checker.getSymbolAtLocation(x);
    if (s && s.flags & ts.SymbolFlags.Alias) { try { s = this.checker.getAliasedSymbol(s); } catch { } }
    return (s && this.tables.get(s)) ?? null;
  }

  /** Is `sym` a module constant with an integer literal value? */
  constInt(sym: ts.Symbol): number | undefined { return this.constInts.get(sym); }

  // ── internals ───────────────────────────────────────────────────────────────────────────────

  private isPlainNumber(t: ts.Type): boolean {
    if (t.flags & ts.TypeFlags.EnumLike) return false;
    if (t.flags & (ts.TypeFlags.Number | ts.TypeFlags.NumberLiteral)) return true;
    return false;
  }

  /** A number constant: a numeric literal, its negation, or a constant of the global Math. */
  private literalNum(e: ts.Expression): number | null {
    const x = skip(e);
    if (ts.isNumericLiteral(x)) return Number(x.getText().replace(/_/g, ''));
    if (ts.isPrefixUnaryExpression(x) && x.operator === SK.MinusToken) { const v = this.literalNum(x.operand); return v === null ? null : -v; }
    if (ts.isPropertyAccessExpression(x) && ts.isIdentifier(x.expression) && x.expression.text === 'Math' && MATH_CONSTS.has(x.name.text)) {
      const s = this.checker.getSymbolAtLocation(x.expression);
      if (s && this.c.types.isLibSymbol(s)) return (Math as any)[x.name.text] as number;
    }
    return null;
  }

  private literalInt(e: ts.Expression): number | null {
    const x = skip(e);
    if (ts.isNumericLiteral(x)) { const v = Number(x.getText().replace(/_/g, '')); return Number.isInteger(v) && v >= I32_MIN && v <= I32_MAX ? v : null; }
    if (ts.isPrefixUnaryExpression(x) && x.operator === SK.MinusToken && ts.isNumericLiteral(x.operand)) {
      const v = -Number(x.operand.getText().replace(/_/g, ''));
      return Number.isInteger(v) && v !== 0 && v >= I32_MIN && v <= I32_MAX ? v : null;
    }
    return null;
  }

  /** 'arr' | 'string' | 'typed' for a statically typed JS array / string / typed array. */
  containerKind(e: ts.Expression): 'arr' | 'string' | 'typed' | null {
    const t = this.checker.getTypeAtLocation(e);
    if (t.flags & ts.TypeFlags.StringLike) return 'string';
    if (t.isUnion() || t.isIntersection()) return null;
    if (this.checker.isArrayType(t) || this.checker.isTupleType(t)) return 'arr';
    const sym = t.getSymbol();
    if (sym && TYPED_ARRAYS.has(sym.name) && this.c.types.isLibSymbol(sym)) return 'typed';
    return null;
  }

  /** Is the callee `Math.<name>` (the global Math)? */
  mathFn(call: ts.CallExpression): string | null {
    const ce = skip(call.expression);
    if (!ts.isPropertyAccessExpression(ce) || !ts.isIdentifier(ce.expression) || ce.expression.text !== 'Math') return null;
    const s = this.checker.getSymbolAtLocation(ce.expression);
    if (!s || !this.c.types.isLibSymbol(s)) return null;
    return ce.name.text;
  }

}

function skip(e: ts.Expression): ts.Expression {
  let x = e;
  for (;;) {
    if (ts.isParenthesizedExpression(x) || ts.isNonNullExpression(x) || ts.isSatisfiesExpression(x)) { x = x.expression; continue; }
    if ((ts.isAsExpression(x) || ts.isTypeAssertionExpression(x)) && (x.type.kind === SK.NumberKeyword)) { x = x.expression; continue; }
    return x;
  }
}
