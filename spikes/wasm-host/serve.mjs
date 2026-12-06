// Dependency-free static server for the browser leg: no bundler, correct wasm MIME, optional CSP.
// Prints the first POST /report body and exits.  Usage: node serve.mjs <root> <port> [csp]
import { createServer } from "node:http";
import { readFile } from "node:fs/promises";
import { extname, join, normalize } from "node:path";

const [root, port = "8137", csp] = process.argv.slice(2);
const types = { ".html": "text/html", ".js": "text/javascript", ".mjs": "text/javascript", ".wasm": "application/wasm", ".json": "application/json", ".txt": "text/plain" };
createServer(async (req, res) => {
  if (req.method === "POST" && req.url === "/report") {
    let body = "";
    for await (const chunk of req) body += chunk;
    console.log("REPORT " + body);
    res.end();
    setTimeout(() => process.exit(0), 50);
    return;
  }
  const path = normalize(join(root, decodeURIComponent(new URL(req.url, "http://x").pathname)));
  if (!path.startsWith(normalize(root))) { res.writeHead(403).end(); return; }
  try {
    const data = await readFile(path.endsWith("/") ? join(path, "index.html") : path);
    const headers = { "content-type": types[extname(path)] ?? "application/octet-stream" };
    if (csp) headers["content-security-policy"] = csp;
    res.writeHead(200, headers).end(data);
  } catch { res.writeHead(404).end(); }
}).listen(Number(port), "127.0.0.1");
