// Node (V8) run of candidate A's self-test. Usage: node bench-node.mjs  (expects web/ populated)
import { readFile } from "node:fs/promises";
import { selfTest } from "./web/host.mjs";

const dir = new URL("./web/", import.meta.url);
const report = await selfTest(
  async (n) => new Uint8Array(await readFile(new URL(n, dir))),
  async (n) => readFile(new URL(n, dir), "utf8"),
);
console.log(JSON.stringify(report, null, 2));
