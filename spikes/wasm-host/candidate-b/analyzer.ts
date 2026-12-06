// Port of SemanticValidator.ValidateUniqueTypeNames (KOI0908 / KOI0102), authored in TypeScript and
// run inside QuickJS compiled to wasm. The only thing it can reach is `koine.log`, which the host passes in.
declare const koine: { log(message: string): void };

const RESERVED: ReadonlySet<string> = new Set(["List", "Set", "Map", "Range", "String", "Int", "Decimal", "Bool", "Instant"]);

function analyze(view: string): string {
  let out = "";
  let count = 0;
  let seen = new Set<string>();
  for (const line of view.split("\n")) {
    if (line === "") continue;
    const f: string[] = line.split("\t");
    if (f[0] === "C") {
      seen = new Set<string>();
    } else if (f[0] === "T") {
      if (RESERVED.has(f[1])) { out += `KOI0908\t${f[3]}\t${f[4]}\t'${f[1]}' is a reserved built-in type name and cannot name a type\n`; count++; }
      if (f[2] !== "Aggregate") {
        if (seen.has(f[1])) { out += `KOI0102\t${f[3]}\t${f[4]}\tduplicate type '${f[1]}'\n`; count++; } else seen.add(f[1]);
      }
    } else if (f[0] === "S") {
      if (seen.has(f[1])) { out += `KOI0102\t${f[2]}\t${f[3]}\tservice '${f[1]}' collides with a type or service of the same name\n`; count++; } else seen.add(f[1]);
    }
  }
  koine.log(`unique-type-names: ${count} diagnostic(s)`);
  return out;
}

(globalThis as unknown as { analyze: typeof analyze }).analyze = analyze;
