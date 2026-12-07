// Hand-assembled core wasm modules standing in for hostile or broken guests (#2047). Built byte by
// byte so a test never depends on a toolchain, and so each module asks for exactly one thing.

const MAGIC = [0x00, 0x61, 0x73, 0x6d, 0x01, 0x00, 0x00, 0x00];

function uleb(n: number): number[] {
  const out: number[] = [];
  do {
    let byte = n & 0x7f;
    n >>>= 7;
    if (n) byte |= 0x80;
    out.push(byte);
  } while (n);
  return out;
}

const name = (s: string): number[] => {
  const bytes = [...new TextEncoder().encode(s)];
  return [...uleb(bytes.length), ...bytes];
};
const vec = (items: number[][]): number[] => [...uleb(items.length), ...items.flat()];
const section = (id: number, body: number[]): number[] => [id, ...uleb(body.length), ...body];

export type FixtureImport =
  | { module: string; name: string; kind: 'function' }
  | { module: string; name: string; kind: 'memory' };

/** A module whose only content is the given imports (functions are `() -> ()`). */
export function moduleImporting(imports: FixtureImport[]): Uint8Array<ArrayBuffer> {
  const types = section(1, vec([[0x60, 0x00, 0x00]]));
  const entries = imports.map((i) =>
    i.kind === 'function'
      ? [...name(i.module), ...name(i.name), 0x00, 0x00]
      : [...name(i.module), ...name(i.name), 0x02, 0x00, 0x01]
  );
  return new Uint8Array([...MAGIC, ...types, ...section(2, vec(entries))]);
}

/**
 * A guest that satisfies the ABI's export shape but whose `analyze` never returns: `loop br 0 end`.
 * It is what a buggy or hostile analyzer looks like to the host, and the Worker deadline must kill it.
 */
export function loopForeverGuest(): Uint8Array<ArrayBuffer> {
  const i32 = 0x7f;
  const types = section(1, vec([[0x60, 0x01, i32, 0x01, i32], [0x60, 0x00, 0x01, i32]]));
  const funcs = section(3, vec([[0x00], [0x00], [0x01]]));
  const memory = section(5, vec([[0x00, 0x01]]));
  const exports = section(7, vec([
    [...name('memory'), 0x02, 0x00],
    [...name('input'), 0x00, 0x00],
    [...name('analyze'), 0x00, 0x01],
    [...name('output'), 0x00, 0x02]
  ]));
  const returnZero = [0x00, 0x41, 0x00, 0x0b];
  const spin = [0x00, 0x03, 0x40, 0x0c, 0x00, 0x0b, 0x41, 0x00, 0x0b];
  const code = section(10, vec([returnZero, spin, returnZero].map((b) => [...uleb(b.length), ...b])));
  return new Uint8Array([...MAGIC, ...types, ...funcs, ...memory, ...exports, ...code]);
}
