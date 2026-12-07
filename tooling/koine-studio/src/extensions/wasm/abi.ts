// The `koine:host` ABI for executable extensions shipped as core wasm modules (ADR 0025, #2047).
//
// The capability boundary IS the import object: a core module can only call what the host passes to
// `WebAssembly.instantiate`, and an unsatisfied import fails at link time in every engine. So the
// grant is data, here, and `checkImports` refuses anything outside it BEFORE a module is instantiated.
// Nothing ever auto-stubs an unknown import. Every new host function is an audited, versioned addition
// that bumps ABI_VERSION, never a default.
//
// ABI v1, the whole contract:
//   import  koine:host/log(ptr: i32, len: i32)   the only host function; UTF-8 text in guest memory
//   export  memory                               the guest's linear memory
//   export  input(len: i32) -> ptr               host writes the model view (UTF-8) at ptr
//   export  analyze(len: i32) -> outLen          runs the analyzer over the view
//   export  output() -> ptr                      diagnostics: outLen bytes of UTF-8 at ptr
//
// The model view is a line protocol, one tab-separated record per line:
//   C <context>                      starts a bounded context
//   T <type> <Kind> <line> <col>     a type declaration (Kind is ValueObject, Entity, Aggregate, ...)
//   S <service> <line> <col>         a domain service
// and the diagnostics come back as `code\tline\tcol\tmessage` lines.

export const ABI_VERSION = 1;

/** The host functions a v1 guest may import, by namespace. Default-deny: absent means refused. */
export const ABI_IMPORTS: ReadonlyMap<string, readonly string[]> = new Map([['koine:host', ['log']]]);

/** A module asked for something the ABI does not grant. `importName` is `<module>/<name>`. */
export class ExtensionRefusedError extends Error {
  constructor(readonly importName: string, kind: string) {
    super(`extension refused: it imports ${kind} ${importName}, which the koine:host ABI v${ABI_VERSION} does not grant`);
    this.name = 'ExtensionRefusedError';
  }
}

/**
 * Throws ExtensionRefusedError naming the first import outside ABI v1. Memories, tables and globals
 * are refused even inside `koine:host`: v1 grants functions only.
 */
export function checkImports(module: WebAssembly.Module): void {
  for (const imp of WebAssembly.Module.imports(module)) {
    const granted = ABI_IMPORTS.get(imp.module)?.includes(imp.name) ?? false;
    if (imp.kind !== 'function' || !granted) throw new ExtensionRefusedError(`${imp.module}/${imp.name}`, imp.kind);
  }
}
