// TS namespaces (`namespace NS { export const a = 1; export function f() {} }`) — docs/TSNET.md §3 "Namespaces".
// A namespace's declarations compile like the module's own top-level ones (static fields / methods / classes of the
// module, named NS__a), its statements run with the module's code at the namespace's position, and `NS.a` reads the
// member directly. A namespace used as a value is an object of its exported members.
import ts from 'typescript';

/** A namespace that exists at run time: `namespace X { … }` / `module X { … }` with a body, not `declare`d. */
export function isRuntimeNamespace(n: ts.Node): n is ts.ModuleDeclaration {
  if (!ts.isModuleDeclaration(n) || !ts.isIdentifier(n.name) || !n.body) return false;
  if (n.getSourceFile().isDeclarationFile) return false;
  for (let p: ts.Node | undefined = n; p && ts.isModuleDeclaration(p); p = p.parent) {
    if (p.modifiers?.some(m => m.kind === ts.SyntaxKind.DeclareKeyword)) return false;
  }
  let p: ts.Node = n.parent;
  while (ts.isModuleDeclaration(p)) p = p.parent;
  return isTopScope(p);
}

/** The top level of a module: the source file, or the body of a runtime namespace in it. */
export function isTopScope(n: ts.Node | undefined): boolean {
  if (!n) return false;
  if (ts.isSourceFile(n)) return true;
  return ts.isModuleBlock(n) && isRuntimeNamespace(n.parent);
}

/** `A__B__` for a declaration inside `namespace A.B { … }` (or nested namespaces A and B), else ''. */
export function nsPrefix(decl: ts.Node): string {
  const names: string[] = [];
  for (let p: ts.Node | undefined = decl.parent; p && !ts.isSourceFile(p); p = p.parent)
    if (ts.isModuleDeclaration(p) && ts.isIdentifier(p.name)) names.unshift(p.name.text);
  return names.length ? names.join('__') + '__' : '';
}

/** Is this declaration a member of a runtime namespace (declared directly in its body)? */
export function inNamespace(decl: ts.Node | undefined): boolean {
  if (!decl) return false;
  let p: ts.Node | undefined = decl.parent;
  if (p && ts.isVariableDeclarationList(p)) p = p.parent?.parent;
  return !!p && ts.isModuleBlock(p) && isRuntimeNamespace(p.parent);
}
