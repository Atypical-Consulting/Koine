---
id: 0028
title: Browser collaboration goes through a WebSocket relay hosted by the koine CLI
status: accepted
date: 2026-12-07
tags: [studio, collaboration, security, cli]
links: [{type: relates-to, target: 0013}, {type: relates-to, target: 0016}, {type: relates-to, target: 0017}, {type: relates-to, target: 0018}]
---

# Browser collaboration goes through a WebSocket relay hosted by the koine CLI

## Context and Problem Statement

Koine Studio's real-time co-editing (ADR 0013) is brokered on the desktop by the Rust sidecar over
length-prefixed JSON on Noise-encrypted TCP (ADR 0016, ADR 0017). A sandboxed browser tab cannot open a
TCP socket, so `BrowserPlatform.canCollaborate` was hard-`false` and a web user could not collaborate at
all, even with `collab.relayUrl` configured (issue #1810).

ADR 0016 rejected WebSocket *for the desktop broker* because nothing was at the other end of it: Koine
shipped no relay process (`collab::run_relay` exists only as a test fixture). It anticipated that a
browser path would be "an additive host implementation behind the same `CollabTransport` seam" once a
relay was on the table. Two things are therefore needed: a client the tab can drive (the native
`WebSocket`) and a relay to dial — and the relay is a hosted component plus a different trust anchor
from ADR 0017's pinned key, which is why it is recorded here.

## Considered Options

* **A Rust relay**: a `tungstenite` (sync) WebSocket listener in `collab.rs`, shipped as a second
  binary of the Tauri crate. Reuses the Rust `Broker` verbatim and could mix desktop and browser
  participants in one session.
* **A C# relay in the koine CLI**: `koine collab-relay`, a WebSocket endpoint on the Kestrel host that
  `koine mcp --http` already ships.
* **A documented relay contract only**, no implementation.

## Decision Outcome

Chosen option: **a C# relay in the koine CLI**, because it is the only option that reuses a host Koine
already ships and adds no dependency to either lockfile: the CLI already carries the
`Microsoft.AspNetCore.App` framework reference (through `Koine.Mcp`), so ASP.NET Core WebSockets and
Kestrel TLS cost nothing, and the relay ships wherever the `koine` global tool does. The Rust option
would add a dependency tree on three CI legs, a second `[[bin]]` in the Tauri crate, and TLS
machinery, for a binary nothing distributes today. A contract with no implementation leaves a browser
user with nothing to dial.

We will:

* **Serve one WebSocket endpoint, `/collab`**, from `koine collab-relay [--host] [--port] [--cert]
  [--cert-password]`, announcing `[koine-collab-relay] ws(s)://HOST:PORT/collab` on stderr.
* **Speak `collab.rs`'s frame vocabulary** — the same `type` tags and camelCase fields — one JSON object
  per text message, with one difference: opaque byte payloads (`update`, `frame`) are **base64** strings
  on this dialect. The TCP dialect is unchanged.
* **Carry the broker rules over verbatim** (`CollabRelayBroker` is a port of `collab.rs`'s `Broker`):
  authority bound to the creating connection; a join never the authority; a reused participant id or
  display name refused; identities and colour syntax validated; presence clamped and re-stamped from
  the admitted identity; fan-out never echoes the sender; `restart` fanned out only from the authority;
  the session ends when the authority leaves. The same limits apply (8 MiB message, 16 members, 8
  sessions, plus 128 connections and a 10 s handshake deadline), and each peer has an outbound queue
  bounded by size (4 MiB, a frame always admitted to an empty queue) with a 10 s send deadline that
  disconnects it on overflow or stall (ADR 0018).
* **Be loopback-first and never plaintext on a network.** A loopback bind serves `ws://` (local use, or
  behind a TLS-terminating proxy on the same machine) with a Host guard against DNS rebinding and an
  Origin guard against a drive-by page opening sockets (CORS does not cover WebSockets): only loopback
  hosts and pages pass, plus what `--allowed-host` (a proxy's public name) and `--allowed-origin` (the
  page Studio is served from) add. A non-loopback bind without `--cert` is refused; with one, Kestrel
  serves `wss://`.
* **Use the URL fragment for the secret.** The relay mints a 128-bit CSPRNG secret on `create` and
  returns it only to the creator; the join token is `<relay url>#<secret>`. A fragment is never sent in
  an HTTP request, so the secret appears in no request line, proxy log or `Referer` — it travels only
  inside the socket, in the `join` frame, compared in constant time and never echoed into an error.
* **Re-assert on the client.** `WebSocketCollabTransport` (the browser host) believes `authority` only
  for a connection that asked to create, validates every inbound frame before a handler sees it, dials
  `ws://` only to a loopback host, and reports every known peer gone if the relay drops the socket.
* **Expose it only when configured.** `BrowserPlatform.canCollaborate` is true iff `collab.relayUrl`
  is a valid WebSocket relay URL, and `createCollabTransport` exists iff it is. The desktop keeps its
  TCP+Noise path and its `host:port/<public-key>` relay grammar; one setting carries both grammars.

## Consequences

**Easier.** A browser tab can collaborate with nothing installed but a relay someone runs with one
command. No new NuGet or npm package, no change to the Rust crate, and the relay is exercised end to
end in-process (`TestServer`) by the .NET suite while the client is pinned by vitest.

**Harder, and accepted.**

* **A third implementation of the broker rules** (the TypeScript reference broker, the Rust broker, and
  now C#). The C# port's tests are named after the Rust ones so drift shows up as a missing twin.
* **Desktop and browser participants do not share a session yet.** The desktop dials its own TCP+Noise
  relays; dialling the WebSocket relay from the desktop webview is a follow-up.
* **`create` is unauthenticated**, exactly like the Rust relay role (ADR 0016).

**What this protects against.** With `wss://`: a passive eavesdropper or an active attacker on the path.
A stranger without the secret, who cannot join, and cannot learn the secret from URLs or logs. A hostile
or compromised relay forging document authority or injecting oversized or CSS-escaping identities (the
client re-asserts and validates). A token holder impersonating another participant (duplicate refusal,
re-stamping). Cross-site WebSocket hijacking, because no ambient credential exists — no cookie is ever
consulted; the secret is the only key. DNS rebinding and drive-by pages against a loopback relay (the
Host and Origin guards).

**What this does NOT protect against, stated plainly:**

* **The relay operator.** The relay terminates TLS and reads models, identities and cursors in the
  clear, as ADR 0017 already says of the TCP relay: hop-by-hop confidentiality, not end-to-end.
* **A different trust anchor than ADR 0017.** The relay is identified by the WebPKI certificate of its
  hostname, not by a key pinned in the token, so a mis-issued certificate defeats the identification.
* **Session squatting.** Anyone who can reach the relay can open sessions up to the cap of 8 and hold
  them. Limits, empty-session reclaim and the handshake deadline bound it; real access control for a
  public relay belongs to the operator's proxy or network. A relay "create key" is a follow-up if this
  bites.
* **A malicious legitimate participant**, who can still author bad edits that the CRDT merges.
* **Traffic analysis**, and plaintext `ws://` on loopback is readable by other processes on that machine.
