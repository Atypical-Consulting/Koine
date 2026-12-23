// Koine Studio — Agent Client Protocol (ACP) broker (#1970 Task 1, ADR 0022).
//
// Spawns a user-configured coding agent as a child process on `acp_start`, owns its stdin behind a
// Mutex in managed state, runs a reader thread that splits newline-delimited JSON-RPC off the child's
// stdout and re-emits each message as a Tauri event (`acp://message`, `acp://exit`), and exposes
// `acp_send` to write one message to the child. No async runtime — std::process + std::thread +
// std::io, the same shape as the `lsp_*` broker in `lib.rs`.
//
// TWO DELIBERATE DIFFERENCES FROM THE LSP BROKER, both load-bearing:
//
//   1. **Framing is newline-delimited, not `Content-Length`.** The ACP spec states that messages are
//      delimited by `\n` and MUST NOT contain embedded newlines. So `write_line` REFUSES a body
//      containing one rather than emitting a frame the peer would read as two — a serializer that
//      pretty-prints would otherwise corrupt the stream silently, and the failure would surface as an
//      unrelated parse error on the agent's side.
//
//   2. **There is no supervision, and that is not an oversight.** `lsp_*` relaunches its child on an
//      unexpected exit because a language server is stateless — a fresh one re-indexes and nothing is
//      lost. An ACP agent is the opposite: it owns conversation state, an authenticated session, and
//      possibly half-applied tool calls. Silently relaunching one would resurrect it with no session,
//      and a resumed prompt could re-run work the user already saw fail. An agent that dies is an
//      event the UI must show (`acp://exit` carries the child's real exit code), not something the
//      host papers over. This mirrors `PtyState`'s deliberate no-supervision note in `lib.rs`.
//
// The transport is stdio-only by construction. That is the protocol's own constraint, not ours: stdio
// is ACP's only stable transport (streamable HTTP is a draft proposal, and there is no WebSocket
// transport), which is exactly why ADR 0022 scopes agent hosting to the desktop host — a browser tab
// cannot spawn a child, so it cannot speak ACP at all.

//
// CONSENT (ADR 0027). The host runs nothing the webview names until a person has approved that exact
// launch in a native dialog the webview cannot answer. `prepare_launch` resolves what would actually
// run (absolute executable found on the scrubbed PATH — never in the workspace —, the scrubbed-plus-
// declared environment, a verified opened root as `cwd`) and fingerprints it with a per-install keyed
// hash; `authorize` checks that fingerprint against a pin file only the host writes, and asks when no
// pin matches. Any change to the command, its resolved path, args, env or root is a new fingerprint
// and a new prompt. No IPC command writes a pin.

use std::collections::{HashMap, HashSet};
use std::ffi::OsStr;
use std::io::{self, BufRead, BufReader, Read, Write};
use std::path::{Path, PathBuf};
use std::process::{Child, ChildStdin, ChildStdout, Command, ExitStatus, Stdio};
use std::sync::atomic::{AtomicBool, AtomicU64, Ordering};
use std::sync::{Arc, Condvar, Mutex, MutexGuard, PoisonError};
use std::time::Duration;

use sha2::{Digest, Sha256};

// Rule 3's pass-through list lives in the shared module so the terminal (#2082) scrubs the same way.
pub use crate::env_scrub::scrub_env;
use tauri::{AppHandle, Emitter, Manager, State};

// --- the agent's launch description -----------------------------------------

/// One `name`/`value` environment entry, matching ACP's own env shape (and the MCP server config it
/// mirrors) rather than a map — the protocol orders these, and a map would not round-trip duplicates.
#[derive(serde::Deserialize, serde::Serialize, Clone, Debug)]
pub struct EnvVar {
    pub name: String,
    pub value: String,
}

/// How the frontend describes the agent to launch. Deserialized straight off the `acp_start` command.
/// Nothing in it is trusted: it is the webview's request, and [`authorize`] decides whether it runs.
#[derive(serde::Deserialize, Clone, Debug, Default)]
#[serde(rename_all = "camelCase")]
pub struct AgentSpec {
    /// The executable to run (`npx`, `goose`, an absolute path…).
    pub command: String,
    #[serde(default)]
    pub args: Vec<String>,
    #[serde(default)]
    pub env: Vec<EnvVar>,
    /// Working directory for the child: an opened workspace root the host has verified. REQUIRED —
    /// `None` is refused, never defaulted to the host's own directory (ADR 0027 rule 3). `Option` only
    /// so a missing field reaches that refusal with a message instead of a serde error.
    #[serde(default)]
    pub cwd: Option<String>,
    /// The entry's display name. Shown in the consent dialog as the caller's own words; never an
    /// input to a decision (ADR 0027 rule 1 — the host cannot verify it).
    #[serde(default)]
    pub label: Option<String>,
    /// Where the caller claims the entry came from (`built-in`, `user`, a registry URL). Display only.
    #[serde(default)]
    pub source: Option<String>,
}

impl AgentSpec {
    /// Refuse a spec that cannot name a program. Validated at the boundary because a blank command
    /// spawns nothing and fails several layers later with an error that no longer names the cause.
    pub fn validate(&self) -> Result<(), String> {
        if self.command.trim().is_empty() {
            return Err("agent command is empty".to_string());
        }
        Ok(())
    }
}

// --- managed state ----------------------------------------------------------

/// State for the ACP agent child. **One agent at a time**, and `acp_start` REFUSES rather than
/// silently ignoring a second spec — see its doc comment for why that must not be a no-op.
#[derive(Default)]
pub struct AcpState {
    /// stdin handle of the running child; `None` until `acp_start` succeeds.
    pub stdin: Mutex<Option<ChildStdin>>,
    /// Keep the `Child` so it is not dropped, and so `acp_start` can guard against a double start.
    pub child: Mutex<Option<Child>>,
    /// Set once the user/app asks to stop; tells the reader thread the EOF was intentional so it
    /// reports a clean exit rather than a crash. Shared `Arc` — managed `State` is not `'static`.
    pub shutting_down: Arc<AtomicBool>,
    /// Bumped on every `acp_start`. A reader thread captures the value it was spawned under and
    /// touches nothing once it no longer matches.
    ///
    /// Without this, a thread left draining agent A's stdout can outlive `acp_stop`, observe the
    /// `shutting_down` flag that `acp_start` has ALREADY reset for agent B, and then take B's live
    /// child out of the state and block reaping it — emitting a bogus `acp://exit` for an agent that
    /// is running, and leaving B unkillable. The PTY broker learned the same lesson in #829/#830;
    /// this is that guard, carried over rather than rediscovered.
    pub generation: Arc<AtomicU64>,
    /// The running agent's generation and verified launch root — where its terminals run by default,
    /// and what a relative terminal `cwd` resolves under. `None` while no agent runs: a terminal is
    /// then refused.
    pub agent_root: Mutex<Option<(u64, PathBuf)>>,
    /// The agent's `terminal/*` children (#2229), killed and released with the agent.
    pub terminals: Terminals,
}

// --- pure framing functions (the cargo test gate) ---------------------------

/// Write one ACP message: the body followed by a single `\n`. Flushes so the child sees it at once.
///
/// A body containing `\n` is REFUSED (`InvalidData`) and **nothing is written** — a partial write
/// would desynchronize the stream for every message after it, which is far worse than one failed send.
pub fn write_line<W: Write>(w: &mut W, body: &str) -> io::Result<()> {
    if body.contains('\n') {
        return Err(io::Error::new(
            io::ErrorKind::InvalidData,
            "ACP message contains an embedded newline",
        ));
    }
    w.write_all(body.as_bytes())?;
    w.write_all(b"\n")?;
    w.flush()
}

/// Read one ACP message. `Ok(Some(body))` on a message, `Ok(None)` on EOF.
///
/// Blank and whitespace-only lines are skipped rather than surfaced: they are not messages, and an
/// agent that emits one between frames should not produce a JSON parse error upstream. A trailing
/// `\r` is stripped so a Windows agent writing CRLF interoperates. A final line with no terminator is
/// still a message — a child killed mid-flush can leave one, and dropping it would lose the last
/// thing the agent said.
pub fn read_line_frame<R: BufRead>(r: &mut R) -> io::Result<Option<String>> {
    loop {
        let mut line = String::new();
        if r.read_line(&mut line)? == 0 {
            return Ok(None); // EOF
        }
        let body = line.trim_end_matches(['\r', '\n']);
        if body.trim().is_empty() {
            continue; // not a message
        }
        return Ok(Some(body.to_string()));
    }
}

// --- consent and confinement (ADR 0027) ---------------------------------------

/// What actually runs, fully resolved by the host. Built only by [`prepare_launch`], so a `Launch` in
/// hand means every ADR 0027 rule-3 check has already passed.
#[derive(Debug, Clone, PartialEq)]
pub struct Launch {
    /// The absolute executable the host resolved `command` to — the path that runs and the path pinned.
    pub program: PathBuf,
    pub args: Vec<String>,
    /// The child's whole environment: the scrubbed pass-through, then the entry's own `env`.
    pub env: Vec<(String, String)>,
    /// The canonical, verified workspace root.
    pub cwd: PathBuf,
    /// Hex HMAC-SHA-256 of the canonical launch under the per-install key — the pin-store key.
    pub fingerprint: String,
}

/// Names whose values the dialog masks to their last four characters.
const CREDENTIAL_MARKERS: &[&str] = &[
    "KEY",
    "TOKEN",
    "SECRET",
    "PASS",
    "PWD",
    "PAT",
    "AUTH",
    "CREDENTIAL",
];

/// Variables that change which code runs or where a package runner fetches it from. The dialog never
/// masks these and flags every one, whatever the entry claims to be (rule 2).
const CODE_LOADING_ENV: &[&str] = &[
    "NODE_OPTIONS",
    "NODE_PATH",
    "LD_PRELOAD",
    "LD_LIBRARY_PATH",
    "PYTHONPATH",
    "PYTHONHOME",
    "PYTHONSTARTUP",
    "RUBYOPT",
    "PERL5OPT",
    "BASH_ENV",
    "JAVA_TOOL_OPTIONS",
    "DOTNET_STARTUP_HOOKS",
    "PATH",
    "PIP_INDEX_URL",
    "PIP_EXTRA_INDEX_URL",
    "UV_INDEX_URL",
    "UV_EXTRA_INDEX_URL",
    "UV_DEFAULT_INDEX",
    "PERL5LIB",
    "RUBYLIB",
    "NODE_EXTRA_CA_CERTS",
    "LD_AUDIT",
    "GIT_ASKPASS",
    "SSH_ASKPASS",
    "GIT_SSH_COMMAND",
];
const CODE_LOADING_PREFIXES: &[&str] = &["DYLD_", "NPM_CONFIG_"];

/// Characters cmd.exe interprets. A `.cmd`/`.bat` launch goes through cmd, so they are refused there.
const CMD_METACHARS: &[char] = &['&', '|', '<', '>', '^', '%', '\n', '\r'];

fn is_code_loading(name: &str) -> bool {
    let upper = name.to_ascii_uppercase();
    CODE_LOADING_ENV.contains(&upper.as_str())
        || CODE_LOADING_PREFIXES.iter().any(|p| upper.starts_with(p))
        // A variable naming a program or a search path decides what runs (`CLAUDE_CODE_EXECUTABLE_PATH`,
        // `GIT_EXEC_PATH`); checked before the credential markers, so `PAT` never masks a `*_PATH`.
        || upper.ends_with("_PATH")
        || upper.contains("EXECUTABLE")
}

fn is_credential_name(name: &str) -> bool {
    let upper = name.to_ascii_uppercase();
    CREDENTIAL_MARKERS.iter().any(|m| upper.contains(m))
}

/// Resolve `command` to an absolute executable **without ever searching the working directory**.
///
/// An absolute path is taken as-is (it must exist). A relative path with a separator is refused — it
/// would resolve against the workspace, which is how a cloned repository plants a binary. A bare name
/// is looked up on `path_var`, skipping relative entries (`.`, `bin`) for the same reason. With
/// `pathext` (Windows), a name without an extension is tried with each listed extension.
pub fn resolve_executable(
    command: &str,
    path_var: Option<&str>,
    pathext: Option<&str>,
) -> Result<PathBuf, String> {
    let command = command.trim();
    let as_path = Path::new(command);
    if as_path.is_absolute() {
        return if as_path.is_file() {
            Ok(as_path.to_path_buf())
        } else {
            Err(format!("agent executable `{command}` does not exist"))
        };
    }
    if command.contains(['/', '\\']) {
        return Err(format!(
            "agent command `{command}` is a relative path, which would resolve against the \
             workspace — give a program name to look up on PATH, or an absolute path"
        ));
    }
    let names: Vec<String> = match pathext {
        Some(exts) if as_path.extension().is_none() => exts
            .split(';')
            .map(str::trim)
            .filter(|e| !e.is_empty())
            .map(|e| format!("{command}{e}"))
            .collect(),
        _ => vec![command.to_string()],
    };
    for dir in std::env::split_paths(OsStr::new(path_var.unwrap_or(""))) {
        if !dir.is_absolute() {
            continue; // a relative PATH entry searches the workspace — exactly what rule 3 forbids
        }
        for name in &names {
            let candidate = dir.join(name);
            if is_executable(&candidate) {
                return Ok(candidate);
            }
        }
    }
    Err(format!("agent command `{command}` was not found on PATH"))
}

/// A file a PATH search may pick: on Unix it must carry an execute bit, as a shell's lookup requires.
fn is_executable(path: &Path) -> bool {
    #[cfg(unix)]
    {
        use std::os::unix::fs::PermissionsExt;
        path.metadata()
            .is_ok_and(|m| m.is_file() && m.permissions().mode() & 0o111 != 0)
    }
    #[cfg(not(unix))]
    {
        path.is_file()
    }
}

/// `std::fs::canonicalize` returns a verbatim `\\?\C:\…` path on Windows, which cmd.exe (the runner of
/// every `.cmd` agent) refuses as a working directory. Drop the prefix for a plain drive path.
fn simplify_verbatim(path: PathBuf) -> PathBuf {
    #[cfg(windows)]
    {
        let s = path.to_string_lossy();
        if let Some(rest) = s.strip_prefix(r"\\?\") {
            if rest.as_bytes().get(1) == Some(&b':') {
                return PathBuf::from(rest);
            }
        }
    }
    path
}

/// A `.cmd`/`.bat` target, which Windows can only run through cmd.exe.
pub fn is_batch(program: &Path) -> bool {
    program
        .extension()
        .and_then(OsStr::to_str)
        .is_some_and(|e| e.eq_ignore_ascii_case("cmd") || e.eq_ignore_ascii_case("bat"))
}

/// Refuse a command or argument cmd.exe would interpret (rule 3).
pub fn refuse_cmd_metachars(command: &str, args: &[String]) -> Result<(), String> {
    for s in std::iter::once(command).chain(args.iter().map(String::as_str)) {
        if s.contains(CMD_METACHARS) {
            return Err(format!(
                "`{s}` contains a cmd metacharacter (& | < > ^ % or a newline), which a .cmd/.bat \
                 agent launch cannot pass safely"
            ));
        }
    }
    Ok(())
}

/// HMAC-SHA-256 (RFC 2104). Hand-rolled over `sha2` because it is a dozen lines and the `hmac` crate
/// would be a new dependency for exactly them; the RFC 4231 vectors in the tests pin it.
pub fn hmac_sha256(key: &[u8], msg: &[u8]) -> [u8; 32] {
    const BLOCK: usize = 64;
    let mut k = [0u8; BLOCK];
    if key.len() > BLOCK {
        k[..32].copy_from_slice(&Sha256::digest(key));
    } else {
        k[..key.len()].copy_from_slice(key);
    }
    let mut inner = Sha256::new();
    inner.update(k.map(|b| b ^ 0x36));
    inner.update(msg);
    let mut outer = Sha256::new();
    outer.update(k.map(|b| b ^ 0x5c));
    outer.update(inner.finalize());
    outer.finalize().into()
}

fn hex(bytes: &[u8]) -> String {
    bytes.iter().map(|b| format!("{b:02x}")).collect()
}

/// The canonical launch encoding the fingerprint is taken over: every field length-prefixed, so no
/// two different launches encode the same. Env keeps its order — a repeated name's last value wins,
/// so a reordering can change what the agent sees.
fn canonical_encoding(
    command: &str,
    program: &Path,
    args: &[String],
    env: &[EnvVar],
    cwd: &Path,
) -> Vec<u8> {
    fn field(out: &mut Vec<u8>, bytes: &[u8]) {
        out.extend_from_slice(&(bytes.len() as u64).to_be_bytes());
        out.extend_from_slice(bytes);
    }
    let mut out = Vec::new();
    field(&mut out, b"koine-acp-launch-v1");
    field(&mut out, command.as_bytes());
    field(&mut out, program.to_string_lossy().as_bytes());
    field(&mut out, &(args.len() as u64).to_be_bytes());
    for a in args {
        field(&mut out, a.as_bytes());
    }
    field(&mut out, &(env.len() as u64).to_be_bytes());
    for e in env {
        field(&mut out, e.name.as_bytes());
        field(&mut out, e.value.as_bytes());
    }
    field(&mut out, cwd.to_string_lossy().as_bytes());
    out
}

/// Rule 3's program-and-environment half, shared by the agent and its terminals: `command` resolved
/// to an absolute executable on the SCRUBBED host PATH (never the workspace), the scrubbed host env
/// followed by the caller's `declared` env, and — for a Windows `.cmd`/`.bat` target, which runs
/// through cmd.exe — cmd metacharacters refused and the cwd taken out of cmd's executable search.
fn resolve_command(
    command: &str,
    args: &[String],
    declared: &[EnvVar],
    host_env: Vec<(String, String)>,
) -> Result<(PathBuf, Vec<(String, String)>), String> {
    let mut env = scrub_env(host_env);
    let lookup = |name: &str| {
        env.iter()
            .rev()
            .find(|(n, _)| n.eq_ignore_ascii_case(name))
            .map(|(_, v)| v.clone())
    };
    let pathext =
        cfg!(windows).then(|| lookup("PATHEXT").unwrap_or_else(|| ".COM;.EXE;.BAT;.CMD".into()));
    let program = resolve_executable(command, lookup("PATH").as_deref(), pathext.as_deref())?;

    env.extend(declared.iter().map(|e| (e.name.clone(), e.value.clone())));
    if cfg!(windows) && is_batch(&program) {
        refuse_cmd_metachars(command, args)?;
        // cmd.exe would otherwise resolve the shim's own `node` in the workspace before PATH.
        env.push(("NoDefaultCurrentDirectoryInExePath".into(), "1".into()));
    }
    Ok((program, env))
}

/// Resolve `spec` into the launch that would run, applying every rule-3 check. `verify_root` is
/// `roots::require_opened` in the app; it runs FIRST, so an unverified root is refused before any
/// dialog could be shown. It is only ever a check — nothing here registers a root.
pub fn prepare_launch(
    spec: &AgentSpec,
    host_env: Vec<(String, String)>,
    key: &[u8],
    verify_root: impl Fn(&str) -> Result<(), String>,
) -> Result<Launch, String> {
    spec.validate()?;
    let cwd = spec
        .cwd
        .as_deref()
        .map(str::trim)
        .filter(|c| !c.is_empty())
        .ok_or("an ACP agent needs an opened workspace root as its working directory")?;
    verify_root(cwd)?;
    let cwd = std::fs::canonicalize(cwd)
        .map(simplify_verbatim)
        .map_err(|e| format!("workspace root `{cwd}`: {e}"))?;
    let (program, env) = resolve_command(&spec.command, &spec.args, &spec.env, host_env)?;

    let encoding = canonical_encoding(spec.command.trim(), &program, &spec.args, &spec.env, &cwd);
    Ok(Launch {
        program,
        args: spec.args.clone(),
        env,
        cwd,
        fingerprint: hex(&hmac_sha256(key, &encoding)),
    })
}

/// The user's answer in the consent dialog.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Consent {
    Deny,
    Once,
    Always,
}

/// `acp_start`'s decision: run the launch only if it is pinned or the user approves it now. `ask` is
/// the native dialog in the app; it is never called for a pinned launch nor for a refused spec. The
/// returned `bool` says whether to write the pin ("Always allow").
pub fn authorize(
    spec: &AgentSpec,
    host_env: Vec<(String, String)>,
    key: &[u8],
    pins: &HashSet<String>,
    verify_root: impl Fn(&str) -> Result<(), String>,
    ask: impl FnOnce(&Launch) -> Consent,
) -> Result<(Launch, bool), String> {
    let launch = prepare_launch(spec, host_env, key, verify_root)?;
    if pins.contains(&launch.fingerprint) {
        return Ok((launch, false));
    }
    match ask(&launch) {
        Consent::Deny => Err("the agent launch was denied in the consent dialog".to_string()),
        Consent::Once => Ok((launch, false)),
        Consent::Always => Ok((launch, true)),
    }
}

fn mask_tail(value: &str) -> String {
    let chars: Vec<char> = value.chars().collect();
    if chars.len() <= 4 {
        return "••••".to_string();
    }
    format!(
        "••••{}",
        chars[chars.len() - 4..].iter().collect::<String>()
    )
}

fn mask_url_userinfo(value: &str) -> String {
    let Some(scheme_end) = value.find("://") else {
        return value.to_string();
    };
    let rest = &value[scheme_end + 3..];
    let authority_end = rest.find(['/', '?', '#']).unwrap_or(rest.len());
    match rest[..authority_end].rfind('@') {
        Some(at) => format!("{}://••••@{}", &value[..scheme_end], &rest[at + 1..]),
        None => value.to_string(),
    }
}

/// How the dialog shows one env value: code-loading variables raw (they are flagged instead),
/// credential-looking names masked to their last four characters, URL userinfo masked otherwise.
fn display_env_value(name: &str, value: &str) -> String {
    if is_code_loading(name) {
        value.to_string()
    } else if is_credential_name(name) {
        mask_tail(value)
    } else {
        mask_url_userinfo(value)
    }
}

/// Caller-supplied text as the dialog shows it: control characters escaped, so a label or env value
/// cannot add lines that look like host output or push the warnings out of view.
fn shown(s: &str) -> String {
    s.escape_debug().to_string()
}

/// The consent dialog's text, laid out for reading: the exact command line first, then the working
/// directory, then the environment, and only then the caller's own label and claimed source.
pub fn consent_message(spec: &AgentSpec, launch: &Launch) -> String {
    let mut m = String::from(
        "Studio is about to start a coding agent. It runs with your account's full authority.\n\nCommand:\n  ",
    );
    m.push_str(&launch.program.display().to_string());
    for a in &launch.args {
        m.push(' ');
        if a.is_empty() || a.contains(char::is_whitespace) {
            m.push_str(&format!("{a:?}"));
        } else {
            m.push_str(a);
        }
    }
    m.push_str(&format!(
        "\n\nWorking directory:\n  {}\n\nEnvironment:\n",
        launch.cwd.display()
    ));
    if spec.env.is_empty() {
        m.push_str("  none declared (Studio's own environment is not passed on)\n");
    }
    for e in &spec.env {
        m.push_str(&format!(
            "  {}={}\n",
            shown(&e.name),
            shown(&display_env_value(&e.name, &e.value))
        ));
        if is_code_loading(&e.name) {
            m.push_str("    ⚠ changes which code runs or where packages come from\n");
        }
    }
    let label = shown(spec.label.as_deref().unwrap_or("(none)"));
    let source = shown(spec.source.as_deref().unwrap_or("(none)"));
    m.push_str(&format!(
        "\nThe request calls this entry \"{label}\" (source: {source}). That is the caller's own \
         claim, not verified.\n\nDeny refuses it. Allow once runs it this time. Always allow \
         remembers this exact command, environment and workspace; any change asks again."
    ));
    m
}

/// The host-owned pin store and its key, under the app config dir. Only `acp_start` writes it, and
/// only after "Always allow" in the native dialog — no IPC command can add a pin.
struct ConsentStore {
    dir: PathBuf,
}

impl ConsentStore {
    fn key_path(&self) -> PathBuf {
        self.dir.join("acp-consent.key")
    }
    fn pins_path(&self) -> PathBuf {
        self.dir.join("acp-consent.json")
    }

    /// The per-install HMAC key, generated from the OS CSPRNG on first use and kept apart from the
    /// pins, so a copied pin file cannot be used to test guesses at a secret env value offline.
    fn key(&self) -> Result<Vec<u8>, String> {
        let path = self.key_path();
        let read_existing = || match std::fs::read(&path) {
            Ok(bytes) if bytes.len() == 32 => Ok(bytes),
            Ok(_) => {
                Err("the ACP consent key file is corrupt; delete it to reset approvals".to_string())
            }
            Err(e) => Err(format!("cannot read the ACP consent key: {e}")),
        };
        if path.exists() {
            return read_existing();
        }
        let mut bytes = vec![0u8; 32];
        getrandom::fill(&mut bytes)
            .map_err(|e| format!("no OS randomness for the consent key: {e}"))?;
        std::fs::create_dir_all(&self.dir).map_err(|e| e.to_string())?;
        let mut options = std::fs::OpenOptions::new();
        options.write(true).create_new(true);
        #[cfg(unix)]
        {
            use std::os::unix::fs::OpenOptionsExt;
            options.mode(0o600);
        }
        match options.open(&path) {
            Ok(mut f) => f
                .write_all(&bytes)
                .map_err(|e| format!("cannot write the consent key: {e}"))?,
            // A concurrent first launch created it first: use that key, never a second one.
            Err(e) if e.kind() == io::ErrorKind::AlreadyExists => return read_existing(),
            Err(e) => return Err(format!("cannot write the consent key: {e}")),
        }
        Ok(bytes)
    }

    /// Every pin record. A missing or unreadable file is empty — it fails closed, into a prompt, never
    /// open. A file from before the listing existed (a bare array of fingerprints) still reads, with
    /// blank display fields.
    fn records(&self) -> Vec<ApprovedAgent> {
        let Ok(text) = std::fs::read_to_string(self.pins_path()) else {
            return Vec::new();
        };
        if let Ok(records) = serde_json::from_str::<Vec<ApprovedAgent>>(&text) {
            return records;
        }
        serde_json::from_str::<Vec<String>>(&text)
            .map(|fps| {
                fps.into_iter()
                    .map(|fingerprint| ApprovedAgent {
                        fingerprint,
                        ..Default::default()
                    })
                    .collect()
            })
            .unwrap_or_default()
    }

    /// The pinned fingerprints — what `authorize` checks.
    fn pins(&self) -> HashSet<String> {
        self.records().into_iter().map(|r| r.fingerprint).collect()
    }

    fn save(&self, records: &[ApprovedAgent]) -> Result<(), String> {
        std::fs::create_dir_all(&self.dir).map_err(|e| e.to_string())?;
        let text = serde_json::to_string_pretty(records).map_err(|e| e.to_string())?;
        std::fs::write(self.pins_path(), text)
            .map_err(|e| format!("cannot save the consent pins: {e}"))
    }

    /// Pin a launch after "Always allow". The record keeps only the keyed fingerprint and non-secret
    /// display fields — never an env value — so the Settings listing cannot leak one.
    fn pin(&self, record: ApprovedAgent) -> Result<(), String> {
        let _guard = PIN_FILE_LOCK.lock().map_err(|e| e.to_string())?;
        let mut records = self.records();
        records.retain(|r| r.fingerprint != record.fingerprint);
        records.push(record);
        records.sort_by(|a, b| a.fingerprint.cmp(&b.fingerprint));
        self.save(&records)
    }

    /// Remove one pin, so that launch prompts again. It can only remove: an unknown fingerprint
    /// changes nothing, and nothing here adds a record.
    fn revoke(&self, fingerprint: &str) -> Result<(), String> {
        let _guard = PIN_FILE_LOCK.lock().map_err(|e| e.to_string())?;
        let mut records = self.records();
        let before = records.len();
        records.retain(|r| r.fingerprint != fingerprint);
        if records.len() == before {
            return Ok(());
        }
        self.save(&records)
    }
}

/// Serializes the pin file's read-modify-write, so a revoke racing an "Always allow" cannot be
/// undone by the pin writer's stale copy (both run on IPC/blocking threads).
static PIN_FILE_LOCK: Mutex<()> = Mutex::new(());

/// One approved launch, as the pin file stores it and as Settings lists it (ADR 0027 rule 2: a
/// read-only listing and a delete-only revoke). The display fields are what the dialog showed; the
/// label is the caller's own words. No env value is ever stored here.
#[derive(serde::Deserialize, serde::Serialize, Clone, Debug, Default, PartialEq)]
#[serde(rename_all = "camelCase", default)]
pub struct ApprovedAgent {
    /// The keyed launch fingerprint — the pin itself, and the id `acp_revoke` takes.
    pub fingerprint: String,
    pub label: String,
    /// The resolved absolute executable.
    pub program: String,
    /// The verified workspace root the pin covers.
    pub root: String,
}

impl ApprovedAgent {
    fn of(spec: &AgentSpec, launch: &Launch) -> Self {
        ApprovedAgent {
            fingerprint: launch.fingerprint.clone(),
            label: spec.label.clone().unwrap_or_default(),
            program: launch.program.display().to_string(),
            root: launch.cwd.display().to_string(),
        }
    }
}

const CONSENT_DENY: &str = "Deny";
const CONSENT_ONCE: &str = "Allow once";
const CONSENT_ALWAYS: &str = "Always allow";

/// The consent dialog's buttons. Deny takes the first slot, which macOS (NSAlert / CFUserNotification's
/// default button) and Windows (the TaskDialog's `nDefaultButton: 0`) make the Return default. GTK
/// sets no default response, so Return follows focus there — it still never lands on "Always allow"
/// by default, and a closed dialog denies on every backend.
fn consent_buttons() -> rfd::MessageButtons {
    rfd::MessageButtons::YesNoCancelCustom(
        CONSENT_DENY.into(),
        CONSENT_ONCE.into(),
        CONSENT_ALWAYS.into(),
    )
}

/// Map the dialog's answer to a decision. Only a click on an allow button's own label allows;
/// everything else is a denial — `Cancel`, which is how rfd reports a closed or Escaped dialog on
/// macOS, Windows (`TDF_ALLOW_DIALOG_CANCELLATION` → `IDCANCEL`) and GTK (`DELETE_EVENT`), and any
/// slot result a backend reports without its label (the non-common-controls `MessageBoxW` fallback
/// returns only Yes/No/Cancel), which fails closed rather than guessing.
///
/// ponytail: rfd's zenity backend (the `xdg-portal` feature, not enabled here) reports a closed dialog
/// as the third button's label; enabling that feature needs a dialog of our own.
fn consent_from_answer(answer: &rfd::MessageDialogResult) -> Consent {
    match answer {
        rfd::MessageDialogResult::Custom(s) if s == CONSENT_ALWAYS => Consent::Always,
        rfd::MessageDialogResult::Custom(s) if s == CONSENT_ONCE => Consent::Once,
        _ => Consent::Deny,
    }
}

/// Show the native consent dialog and wait for the answer. Deny is the default button, and closing
/// the dialog is a denial. Called on a blocking worker (see `acp_start`). The dialog is opened on the
/// main thread, as tauri-plugin-dialog does (GTK is not thread-safe), and awaited from a helper
/// thread so the main thread keeps driving the window; anything that stops the answer arriving denies.
fn ask_consent(app: &AppHandle, spec: &AgentSpec, launch: &Launch) -> Consent {
    let message = consent_message(spec, launch);
    let (tx, rx) = std::sync::mpsc::channel();
    let handle = app.clone();
    let opened = app.run_on_main_thread(move || {
        let mut dialog = rfd::AsyncMessageDialog::new()
            .set_level(rfd::MessageLevel::Warning)
            .set_title("Allow this agent to run?")
            .set_description(message)
            .set_buttons(consent_buttons());
        // Parented to Studio's window so it cannot open behind it and leave the launch waiting unseen.
        if let Some(window) = handle.webview_windows().into_values().next() {
            dialog = dialog.set_parent(&window);
        }
        let answer = dialog.show();
        std::thread::spawn(move || {
            let _ = tx.send(tauri::async_runtime::block_on(answer));
        });
    });
    if opened.is_err() {
        return Consent::Deny;
    }
    rx.recv()
        .map(|answer| consent_from_answer(&answer))
        .unwrap_or(Consent::Deny)
}

// --- agent terminals (#2229, ADR 0027 rule 4) --------------------------------
//
// An agent's `terminal/*` run a command for it: through the rule-3 launch path above (the executable
// resolved on the scrubbed host PATH, the scrubbed env plus the request's, a cwd that is an opened
// root), with NO shell and not through the PTY (`pty_start` spawns only the login shell, ADR 0030).
// They are never pinned — the frontend asks the user before every create — and they belong to the
// agent generation that opened them: `acp_stop` and the agent's exit kill and release them all, so a
// frontend that forgets cannot leak a process.

/// An agent's `terminal/create`, straight off `acp_terminal_create` (ACP's own field names). Nothing
/// in it is trusted; [`prepare_terminal`] decides what runs.
#[derive(serde::Deserialize, Clone, Debug, Default)]
#[serde(rename_all = "camelCase")]
pub struct TerminalRequest {
    pub command: String,
    #[serde(default)]
    pub args: Vec<String>,
    #[serde(default)]
    pub env: Vec<EnvVar>,
    /// Absolute, or relative to the agent's root; absent, the agent's root.
    #[serde(default)]
    pub cwd: Option<String>,
    #[serde(default)]
    pub output_byte_limit: Option<u64>,
}

/// The most output a terminal keeps, whatever the agent asks for: a command that prints forever must
/// not grow the host without bound.
const MAX_TERMINAL_OUTPUT: usize = 1 << 20;

/// Resolve an agent's `terminal/create` into the launch that would run, applying every rule-3 check.
/// `agent_root` is the running agent's verified root (`None`: no agent, refused). A relative `cwd`
/// resolves under it through `contained_path`; every cwd then passes `verify_root`
/// (`roots::require_opened`), which only checks. The `fingerprint` stays empty: terminals are never
/// pinned.
pub fn prepare_terminal(
    req: &TerminalRequest,
    agent_root: Option<&Path>,
    host_env: Vec<(String, String)>,
    verify_root: impl Fn(&str) -> Result<(), String>,
) -> Result<Launch, String> {
    if req.command.trim().is_empty() {
        return Err("terminal command is empty".to_string());
    }
    let root = agent_root.ok_or("no ACP agent is running to own a terminal")?;
    let cwd = match req.cwd.as_deref().map(str::trim).filter(|c| !c.is_empty()) {
        None => root.to_path_buf(),
        Some(c) if Path::new(c).is_absolute() => PathBuf::from(c),
        Some(c) => crate::paths::contained_path(root, Path::new(c))
            .map_err(|e| format!("terminal cwd `{c}`: {e}"))?,
    };
    verify_root(&cwd.to_string_lossy())?;
    let cwd = std::fs::canonicalize(&cwd)
        .map(simplify_verbatim)
        .map_err(|e| format!("terminal cwd `{}`: {e}", cwd.display()))?;
    let (program, env) = resolve_command(&req.command, &req.args, &req.env, host_env)?;
    Ok(Launch {
        program,
        args: req.args.clone(),
        env,
        cwd,
        fingerprint: String::new(),
    })
}

/// Drop bytes from the START of `buf` until it fits `limit`, then on to the next UTF-8 character
/// boundary so no half character leads (ACP `outputByteLimit`). Returns whether anything was dropped.
pub fn truncate_front(buf: &mut Vec<u8>, limit: usize) -> bool {
    if buf.len() <= limit {
        return false;
    }
    let cut = tail_start(buf, limit);
    buf.drain(..cut);
    true
}

/// Where the last `limit` bytes of `buf` start, moved on to the next UTF-8 character boundary.
fn tail_start(buf: &[u8], limit: usize) -> usize {
    let mut cut = buf.len().saturating_sub(limit);
    while buf.get(cut).is_some_and(|b| b & 0xC0 == 0x80) {
        cut += 1;
    }
    cut
}

/// How a terminal's command ended (ACP `TerminalExitStatus`).
#[derive(serde::Serialize, Clone, Debug, Default, PartialEq, Eq)]
#[serde(rename_all = "camelCase")]
pub struct TerminalExitStatus {
    pub exit_code: Option<u32>,
    pub signal: Option<String>,
}

impl TerminalExitStatus {
    fn of(status: ExitStatus) -> Self {
        #[cfg(unix)]
        let signal = {
            use std::os::unix::process::ExitStatusExt;
            // ACP reports the signal by name ("SIGKILL"); a number nix does not know stays a number.
            status.signal().map(|n| {
                nix::sys::signal::Signal::try_from(n)
                    .map_or_else(|_| n.to_string(), |s| s.as_str().to_string())
            })
        };
        #[cfg(not(unix))]
        let signal = None;
        TerminalExitStatus {
            exit_code: status.code().map(|c| c as u32),
            signal,
        }
    }
}

/// A terminal's output so far (ACP `terminal/output`).
#[derive(serde::Serialize, Debug)]
#[serde(rename_all = "camelCase")]
pub struct TerminalOutput {
    pub output: String,
    pub truncated: bool,
    pub exit_status: Option<TerminalExitStatus>,
}

#[derive(Default)]
struct Captured {
    bytes: Vec<u8>,
    truncated: bool,
    /// stdout and stderr readers still running.
    open_pipes: u8,
    exit: Option<TerminalExitStatus>,
    released: bool,
}

impl Captured {
    /// Append a read. The buffer is trimmed back to `limit` only once it reaches twice that, so the
    /// O(n) drain runs once per `limit` bytes rather than on every 8 KiB read under the lock.
    fn append(&mut self, chunk: &[u8], limit: usize) {
        self.bytes.extend_from_slice(chunk);
        if self.bytes.len() > limit.saturating_mul(2) && truncate_front(&mut self.bytes, limit) {
            self.truncated = true;
        }
    }

    /// The last `limit` bytes as text (from a character boundary), and whether anything was dropped.
    fn tail(&self, limit: usize) -> (String, bool) {
        let start = tail_start(&self.bytes, limit);
        (
            String::from_utf8_lossy(&self.bytes[start..]).into_owned(),
            self.truncated || start > 0,
        )
    }

    /// Whether a member of the terminal's process group may still exist. Once the leader's exit is
    /// recorded AND both pipes hit EOF no member holds our pipes, and the PGID may have been reused by
    /// an unrelated group — so it must not be signalled any more.
    /// ponytail: a grandchild that closed its inherited stdio is missed then; a Linux pidfd/cgroup
    /// would track the group exactly.
    #[cfg(any(unix, test))] // only Unix has process groups to signal
    fn group_may_remain(&self) -> bool {
        self.exit.is_none() || self.open_pipes > 0
    }
}

pub struct Terminal {
    /// The agent generation that opened it — see [`AcpState::generation`].
    pub generation: u64,
    limit: usize,
    child: Mutex<Child>,
    captured: Mutex<Captured>,
    changed: Condvar,
}

/// A poisoned lock still holds consistent data here (plain buffers and a `Child`), and a terminal that
/// can no longer be killed or released is worse than one that reads after a panic.
fn locked<T>(m: &Mutex<T>) -> MutexGuard<'_, T> {
    m.lock().unwrap_or_else(PoisonError::into_inner)
}

impl Terminal {
    /// Kill the command and, on Unix, its whole process group — [`spawn`] makes every terminal the
    /// leader of its own group, so a grandchild it started (`npm test` → `node`) dies with it and an
    /// abandoned session cannot leak one.
    /// ponytail: on Windows only the direct child dies; a Job object would take its descendants too.
    fn kill(&self) {
        let mut child = locked(&self.child);
        // Lock order child → captured (nothing takes them the other way round).
        #[cfg(unix)]
        if locked(&self.captured).group_may_remain() {
            if let Ok(pid) = i32::try_from(child.id()) {
                // The group outlives its leader while a grandchild still runs, so kill it even once
                // the child itself has exited. ESRCH (no such group) is the expected answer after that.
                let _ = nix::sys::signal::killpg(
                    nix::unistd::Pid::from_raw(pid),
                    nix::sys::signal::Signal::SIGKILL,
                );
            }
        }
        let _ = child.kill(); // an already-exited child is not an error here
    }

    fn release(&self) {
        self.kill();
        locked(&self.captured).released = true;
        self.changed.notify_all();
    }

    /// Append one pipe's output; `output` shows only the last `limit` bytes.
    fn pump(&self, mut pipe: impl Read) {
        let mut chunk = [0u8; 8192];
        loop {
            match pipe.read(&mut chunk) {
                Ok(0) => break,
                Ok(n) => locked(&self.captured).append(&chunk[..n], self.limit),
                Err(e) if e.kind() == io::ErrorKind::Interrupted => {}
                Err(_) => break,
            }
        }
        locked(&self.captured).open_pipes -= 1;
        self.changed.notify_all();
    }

    /// Reap the child and record its exit. Polls `try_wait` rather than blocking in `wait` so `kill`
    /// can take the child at any time.
    ///
    /// ponytail: a 25 ms poll per running terminal; a pidfd/waitpid thread if terminals get numerous.
    fn watch(&self) {
        let status = loop {
            match locked(&self.child).try_wait() {
                Ok(Some(status)) => break TerminalExitStatus::of(status),
                Ok(None) => std::thread::sleep(Duration::from_millis(25)),
                Err(_) => break TerminalExitStatus::default(),
            }
        };
        // Let the readers drain what the child wrote before it exited — but not wait forever on a
        // grandchild that inherited the pipe and is still running.
        let c = locked(&self.captured);
        let (mut c, _) = self
            .changed
            .wait_timeout_while(c, Duration::from_millis(500), |c| c.open_pipes > 0)
            .unwrap_or_else(PoisonError::into_inner);
        c.exit = Some(status);
        self.changed.notify_all();
    }
}

/// Every live agent terminal, by id. Owned by [`AcpState`].
#[derive(Default)]
pub struct Terminals {
    map: Mutex<HashMap<String, Arc<Terminal>>>,
    next: AtomicU64,
}

impl Terminals {
    /// Spawn `launch` as a terminal of agent `generation`, capturing stdout+stderr (at most `limit`
    /// bytes). `still_live` is checked under the map lock: a terminal whose agent stopped meanwhile is
    /// killed at once instead of registered, so it cannot outlive the release that already ran.
    pub fn create(
        &self,
        launch: &Launch,
        limit: usize,
        generation: u64,
        still_live: impl Fn() -> bool,
    ) -> Result<String, String> {
        let mut child = spawn(launch, true)?;
        let stdout = child.stdout.take().ok_or("no stdout on terminal child")?;
        let stderr = child.stderr.take().ok_or("no stderr on terminal child")?;
        let term = Arc::new(Terminal {
            generation,
            limit,
            child: Mutex::new(child),
            captured: Mutex::new(Captured {
                open_pipes: 2,
                ..Captured::default()
            }),
            changed: Condvar::new(),
        });
        // The pipes drain and the child is reaped whatever happens next — even a refused terminal.
        let t = term.clone();
        std::thread::spawn(move || t.pump(stdout));
        let t = term.clone();
        std::thread::spawn(move || t.pump(stderr));
        let t = term.clone();
        std::thread::spawn(move || t.watch());

        let mut map = locked(&self.map);
        if !still_live() {
            term.release();
            return Err("the agent stopped before its terminal started".to_string());
        }
        let id = format!("term-{}", self.next.fetch_add(1, Ordering::SeqCst) + 1);
        map.insert(id.clone(), term);
        Ok(id)
    }

    fn get(&self, id: &str) -> Result<Arc<Terminal>, String> {
        locked(&self.map)
            .get(id)
            .cloned()
            .ok_or_else(|| format!("unknown terminal {id}"))
    }

    pub fn output(&self, id: &str) -> Result<TerminalOutput, String> {
        let term = self.get(id)?;
        let c = locked(&term.captured);
        let (output, truncated) = c.tail(term.limit);
        Ok(TerminalOutput {
            output,
            truncated,
            exit_status: c.exit.clone(),
        })
    }

    /// Block until the command exits (call it off the IPC thread). Fails if the terminal is released.
    pub fn wait(&self, id: &str) -> Result<TerminalExitStatus, String> {
        let term = self.get(id)?;
        let c = locked(&term.captured);
        let c = term
            .changed
            .wait_while(c, |c| c.exit.is_none() && !c.released)
            .unwrap_or_else(PoisonError::into_inner);
        c.exit
            .clone()
            .ok_or_else(|| format!("terminal {id} was released"))
    }

    /// Kill the command; the terminal stays readable until released.
    pub fn kill(&self, id: &str) -> Result<(), String> {
        self.get(id)?.kill();
        Ok(())
    }

    /// Kill (if still running) and forget one terminal.
    pub fn release(&self, id: &str) -> Result<(), String> {
        let term = locked(&self.map)
            .remove(id)
            .ok_or_else(|| format!("unknown terminal {id}"))?;
        term.release();
        Ok(())
    }

    /// Kill and forget every terminal `which` selects.
    pub fn release_where(&self, which: impl Fn(&Terminal) -> bool) {
        let gone: Vec<Arc<Terminal>> = {
            let mut map = locked(&self.map);
            let ids: Vec<String> = map
                .iter()
                .filter(|(_, t)| which(t))
                .map(|(id, _)| id.clone())
                .collect();
            ids.iter().filter_map(|id| map.remove(id)).collect()
        };
        for term in gone {
            term.release();
        }
    }
}

// --- spawning ---------------------------------------------------------------

// The Windows `npx.cmd` case needs no `cmd /C` of our own any more: `resolve_executable` finds the
// absolute `.cmd` path via PATHEXT, and since Rust 1.77 `Command` runs an explicit batch-file path
// through cmd.exe itself, escaping each argument (the CVE-2024-24576 fix) — on top of which
// `prepare_launch` still refuses cmd metacharacters and sets `NoDefaultCurrentDirectoryInExePath`.

/// The exit code to report for a finished child.
///
/// A child killed by a signal has no exit code at all on Unix, and reporting the `-1` we use for
/// "could not determine" would make "the OOM killer took your agent" indistinguishable from "the host
/// lost track of it". Signals are reported as `128 + signo`, the shell convention.
fn exit_code_of(status: ExitStatus) -> i32 {
    #[cfg(unix)]
    {
        use std::os::unix::process::ExitStatusExt;
        if let Some(signal) = status.signal() {
            return 128 + signal;
        }
    }
    status.code().unwrap_or(-1)
}

/// THE spawn site of this file, for the agent and its terminals alike. It spawns exactly the prepared
/// [`Launch`] — built only by [`prepare_launch`] or [`prepare_terminal`], so every rule-3 check has
/// passed: the absolute program, no shell, a cleared environment refilled with the launch's own, and
/// the verified root (or an opened folder) as `cwd`.
///
/// An agent speaks JSON-RPC on stdin/stdout, and its stderr is inherited so its diagnostics reach the
/// host's console instead of filling an unread pipe and blocking the child once the OS buffer is full.
/// A `terminal` reads nothing, and both of its output streams are captured for `terminal/output`.
fn spawn(launch: &Launch, terminal: bool) -> Result<Child, String> {
    let (stdin, stderr, what) = if terminal {
        (Stdio::null(), Stdio::piped(), "terminal command")
    } else {
        (Stdio::piped(), Stdio::inherit(), "ACP agent")
    };
    let mut command = Command::new(&launch.program);
    #[cfg(unix)]
    if terminal {
        use std::os::unix::process::CommandExt;
        command.process_group(0); // its own group, so `Terminal::kill` reaches its descendants
    }
    command
        .args(&launch.args)
        .env_clear()
        .envs(launch.env.iter().map(|(k, v)| (k, v)))
        .current_dir(&launch.cwd)
        .stdin(stdin)
        .stdout(Stdio::piped())
        .stderr(stderr)
        .spawn()
        .map_err(|e| format!("failed to spawn {what} `{}`: {e}", launch.program.display()))
}

/// Spawn the agent and detach its stdin/stdout for the broker.
fn spawn_agent(launch: &Launch) -> Result<(Child, ChildStdin, ChildStdout), String> {
    let mut child = spawn(launch, false)?;
    let stdin = child.stdin.take().ok_or("no stdin on agent child")?;
    let stdout = child.stdout.take().ok_or("no stdout on agent child")?;
    Ok((child, stdin, stdout))
}

/// Spawn the reader thread: split messages off `stdout`, re-emit each as `acp://message`, and when the
/// stream ends reap the child and emit `acp://exit` with its real exit code. It never relaunches —
/// see the module header for why that is the point rather than a gap.
fn spawn_reader_thread(
    app: AppHandle,
    stdout: ChildStdout,
    shutting_down: Arc<AtomicBool>,
    generation: Arc<AtomicU64>,
    my_generation: u64,
) {
    std::thread::spawn(move || {
        let mut reader = BufReader::new(stdout);
        // Distinguishes "the child closed its stdout" from "we can no longer read it". They are NOT
        // the same event, and treating them alike is what orphans an agent (see below).
        let mut read_failed = false;
        loop {
            match read_line_frame(&mut reader) {
                Ok(Some(body)) => {
                    let _ = app.emit("acp://message", body);
                }
                Ok(None) => break, // clean EOF — the child closed stdout, so it is exiting
                Err(_) => {
                    read_failed = true;
                    break;
                }
            }
        }

        // A newer agent has since been started: this thread belongs to a previous one and must not
        // touch shared state, or it would reap ITS successor's child. See `AcpState::generation`.
        if generation.load(Ordering::SeqCst) != my_generation {
            return;
        }
        // The agent is gone: so are its terminals, whoever forgot to release them.
        end_agent(&app.state::<AcpState>(), Some(my_generation));

        // An intentional stop already took and killed the child, so there is nothing to reap and 0 is
        // the honest code.
        if shutting_down.load(Ordering::SeqCst) {
            let _ = app.emit("acp://exit", 0i32);
            return;
        }

        let taken = app
            .state::<AcpState>()
            .child
            .lock()
            .ok()
            .and_then(|mut guard| guard.take());

        let code = match taken {
            Some(mut child) => {
                // CRITICAL: a read error does NOT mean the child exited — `BufRead::read_line` fails
                // on a single non-UTF-8 byte, which a third-party agent can emit at any time. We have
                // just taken the child OUT of the managed state, so nothing else can ever reach it;
                // waiting on a still-running agent here would block this thread for the agent's whole
                // life, never emit `acp://exit`, leave `acp_stop` with nothing to kill, and let the
                // next `acp_start` spawn a second agent alongside the orphan. So on a read failure we
                // kill first and reap after. A clean EOF needs no kill: the child is already on its
                // way out and `wait` returns promptly.
                if read_failed {
                    let _ = child.kill();
                }
                child.wait().map(exit_code_of).unwrap_or(-1)
            }
            None => -1,
        };
        let _ = app.emit("acp://exit", code);
    });
}

// --- tauri commands ---------------------------------------------------------

/// Start the configured agent. The `child` lock is held across the whole check-spawn-store, so two
/// concurrent calls cannot both pass the guard and spawn duplicate agents.
///
/// A second call while an agent runs **fails** rather than returning `Ok(())`. That distinction is
/// load-bearing: the caller's `spec` names WHICH agent to run, so silently keeping the old child
/// would leave Studio negotiating `initialize`/`session/new` against agent A — its capabilities, its
/// provider, its API key — while the UI showed agent B, with nothing anywhere reporting the mismatch.
/// Switching agents is stop-then-start, and this error is what makes that contract enforced instead
/// of merely documented.
///
/// Before any of that, the launch must be authorized (ADR 0027): the cwd verified as an opened root,
/// the executable resolved by the host, and the launch's fingerprint either pinned or approved in the
/// native dialog. The dialog blocks until answered, so this command is async and runs the decision
/// on a blocking worker — never the thread that drives the window.
#[tauri::command]
pub async fn acp_start(app: AppHandle, spec: AgentSpec) -> Result<(), String> {
    tauri::async_runtime::spawn_blocking(move || start_agent(&app, &spec))
        .await
        .map_err(|e| e.to_string())?
}

fn start_agent(app: &AppHandle, spec: &AgentSpec) -> Result<(), String> {
    const ALREADY_RUNNING: &str =
        "an ACP agent is already running — stop it before starting another";
    // Refuse before asking, so the user is never asked to approve (and pin) a launch that cannot
    // happen. The check under the lock below still decides the race.
    if app
        .state::<AcpState>()
        .child
        .lock()
        .map_err(|e| e.to_string())?
        .is_some()
    {
        return Err(ALREADY_RUNNING.to_string());
    }
    let store = consent_store(app)?;
    let key = store.key()?;
    let (launch, pin) = authorize(
        spec,
        host_env(),
        &key,
        &store.pins(),
        crate::roots::require_opened,
        |launch| ask_consent(app, spec, launch),
    )?;
    if pin {
        store.pin(ApprovedAgent::of(spec, &launch))?;
    }

    let state = app.state::<AcpState>();
    let mut child_guard = state.child.lock().map_err(|e| e.to_string())?;
    if child_guard.is_some() {
        return Err(ALREADY_RUNNING.to_string());
    }

    state.shutting_down.store(false, Ordering::SeqCst);
    // Claim a generation BEFORE spawning, so the thread we are about to create owns the state and any
    // thread still draining a previous agent is already stale.
    let my_generation = state.generation.fetch_add(1, Ordering::SeqCst) + 1;

    let (child, stdin, stdout) = spawn_agent(&launch)?;
    *state.stdin.lock().map_err(|e| e.to_string())? = Some(stdin);
    *child_guard = Some(child); // stored while still holding the guard => atomic
    *locked(&state.agent_root) = Some((my_generation, launch.cwd.clone()));

    spawn_reader_thread(
        app.clone(),
        stdout,
        state.shutting_down.clone(),
        state.generation.clone(),
        my_generation,
    );
    Ok(())
}

/// Write one JSON-RPC message to the running agent.
#[tauri::command]
pub fn acp_send(state: State<'_, AcpState>, message: String) -> Result<(), String> {
    let mut guard = state.stdin.lock().map_err(|e| e.to_string())?;
    let stdin = guard.as_mut().ok_or("ACP agent not started")?;
    write_line(stdin, &message).map_err(|e| e.to_string())
}

/// The host's own environment, as the input to `scrub_env` (names or values that are not UTF-8 are
/// dropped, never passed on lossily).
fn host_env() -> Vec<(String, String)> {
    std::env::vars_os()
        .filter_map(|(k, v)| Some((k.into_string().ok()?, v.into_string().ok()?)))
        .collect()
}

fn consent_store(app: &AppHandle) -> Result<ConsentStore, String> {
    Ok(ConsentStore {
        dir: app.path().app_config_dir().map_err(|e| e.to_string())?,
    })
}

/// The approved launches, for Settings. READ-ONLY: there is deliberately no command that writes a pin
/// — only "Always allow" in the host's own dialog does (ADR 0027 rule 2).
#[tauri::command]
pub fn acp_approved_list(app: AppHandle) -> Result<Vec<ApprovedAgent>, String> {
    Ok(consent_store(&app)?.records())
}

/// Revoke one approved launch by fingerprint, so its next start prompts again. DELETE-ONLY: removing a
/// pin can only take authority away.
#[tauri::command]
pub fn acp_revoke(app: AppHandle, fingerprint: String) -> Result<(), String> {
    consent_store(&app)?.revoke(&fingerprint)
}

/// Intentional shutdown: arm the clean-exit flag, drop stdin so the agent sees EOF, then kill to be
/// certain it exits. Idempotent and safe to call when nothing is running.
#[tauri::command]
pub fn acp_stop(state: State<'_, AcpState>) -> Result<(), String> {
    state.shutting_down.store(true, Ordering::SeqCst);
    end_agent(&state, None);
    if let Ok(mut g) = state.stdin.lock() {
        *g = None;
    }
    if let Ok(mut g) = state.child.lock() {
        if let Some(mut child) = g.take() {
            let _ = child.kill();
            let _ = child.wait();
        }
    }
    Ok(())
}

/// The agent ended: it owns no root any more, and its terminals are killed and released. With a
/// `generation`, only that agent's — a stale reader thread must not end its successor's.
fn end_agent(state: &AcpState, generation: Option<u64>) {
    {
        let mut root = locked(&state.agent_root);
        if generation.is_none_or(|g| root.as_ref().is_some_and(|(r, _)| *r == g)) {
            *root = None;
        }
    }
    state
        .terminals
        .release_where(|t| generation.is_none_or(|g| t.generation == g));
}

// --- terminal commands (#2229) ------------------------------------------------
//
// Path-capable (a `cwd`), so they live here under ADR 0027 rule 3's accounting rather than in lib.rs.

/// Run an agent's `terminal/create` (the frontend has already asked the user). Refused when no agent
/// runs; the command is resolved and confined by [`prepare_terminal`]. Returns the terminal id.
#[tauri::command]
pub async fn acp_terminal_create(
    app: AppHandle,
    request: TerminalRequest,
) -> Result<String, String> {
    tauri::async_runtime::spawn_blocking(move || {
        let state = app.state::<AcpState>();
        let running = locked(&state.agent_root).clone();
        let launch = prepare_terminal(
            &request,
            running.as_ref().map(|(_, root)| root.as_path()),
            host_env(),
            crate::roots::require_opened,
        )?;
        let generation = running.map_or(0, |(g, _)| g);
        let limit = request.output_byte_limit.map_or(MAX_TERMINAL_OUTPUT, |l| {
            usize::try_from(l).map_or(MAX_TERMINAL_OUTPUT, |l| l.min(MAX_TERMINAL_OUTPUT))
        });
        state.terminals.create(&launch, limit, generation, || {
            locked(&state.agent_root)
                .as_ref()
                .is_some_and(|(g, _)| *g == generation)
        })
    })
    .await
    .map_err(|e| e.to_string())?
}

#[tauri::command]
pub fn acp_terminal_output(
    state: State<'_, AcpState>,
    terminal_id: String,
) -> Result<TerminalOutput, String> {
    state.terminals.output(&terminal_id)
}

/// Resolve once the terminal's command exits — on a blocking worker, never the IPC thread.
#[tauri::command]
pub async fn acp_terminal_wait(
    app: AppHandle,
    terminal_id: String,
) -> Result<TerminalExitStatus, String> {
    tauri::async_runtime::spawn_blocking(move || {
        app.state::<AcpState>().terminals.wait(&terminal_id)
    })
    .await
    .map_err(|e| e.to_string())?
}

#[tauri::command]
pub fn acp_terminal_kill(state: State<'_, AcpState>, terminal_id: String) -> Result<(), String> {
    state.terminals.kill(&terminal_id)
}

#[tauri::command]
pub fn acp_terminal_release(state: State<'_, AcpState>, terminal_id: String) -> Result<(), String> {
    state.terminals.release(&terminal_id)
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::io::{BufReader, Cursor};

    // --- write_line -----------------------------------------------------------

    #[test]
    fn write_line_appends_exactly_one_newline() {
        let mut out: Vec<u8> = Vec::new();
        write_line(&mut out, r#"{"jsonrpc":"2.0","id":1}"#).unwrap();
        assert_eq!(out, b"{\"jsonrpc\":\"2.0\",\"id\":1}\n".to_vec());
    }

    #[test]
    fn write_line_rejects_an_embedded_newline() {
        let mut out: Vec<u8> = Vec::new();
        let err = write_line(&mut out, "{\"a\":1}\n{\"b\":2}").unwrap_err();
        assert_eq!(err.kind(), std::io::ErrorKind::InvalidData);
        assert!(
            out.is_empty(),
            "nothing may be written when the body is rejected"
        );
    }

    // --- read_line_frame ------------------------------------------------------

    #[test]
    fn read_line_frame_splits_a_two_message_buffer_on_newline() {
        let mut r = BufReader::new(Cursor::new("{\"a\":1}\n{\"b\":2}\n"));
        assert_eq!(
            read_line_frame(&mut r).unwrap(),
            Some(r#"{"a":1}"#.to_string())
        );
        assert_eq!(
            read_line_frame(&mut r).unwrap(),
            Some(r#"{"b":2}"#.to_string())
        );
        assert_eq!(read_line_frame(&mut r).unwrap(), None, "clean EOF");
    }

    #[test]
    fn read_line_frame_tolerates_crlf_and_blank_lines() {
        let mut r = BufReader::new(Cursor::new("{\"a\":1}\r\n\n   \n{\"b\":2}\n"));
        assert_eq!(
            read_line_frame(&mut r).unwrap(),
            Some(r#"{"a":1}"#.to_string())
        );
        assert_eq!(
            read_line_frame(&mut r).unwrap(),
            Some(r#"{"b":2}"#.to_string())
        );
    }

    #[test]
    fn read_line_frame_returns_none_on_an_empty_stream() {
        let mut r = BufReader::new(Cursor::new(""));
        assert_eq!(read_line_frame(&mut r).unwrap(), None);
    }

    #[test]
    fn read_line_frame_yields_a_final_message_without_a_trailing_newline() {
        // A child that dies mid-flush can leave the last line unterminated; it is still a message.
        let mut r = BufReader::new(Cursor::new("{\"a\":1}"));
        assert_eq!(
            read_line_frame(&mut r).unwrap(),
            Some(r#"{"a":1}"#.to_string())
        );
        assert_eq!(read_line_frame(&mut r).unwrap(), None);
    }

    #[test]
    fn write_then_read_round_trips() {
        let mut buf: Vec<u8> = Vec::new();
        write_line(&mut buf, r#"{"method":"initialize"}"#).unwrap();
        write_line(&mut buf, r#"{"method":"session/new"}"#).unwrap();
        let mut r = BufReader::new(Cursor::new(buf));
        assert_eq!(
            read_line_frame(&mut r).unwrap().as_deref(),
            Some(r#"{"method":"initialize"}"#)
        );
        assert_eq!(
            read_line_frame(&mut r).unwrap().as_deref(),
            Some(r#"{"method":"session/new"}"#)
        );
        assert_eq!(read_line_frame(&mut r).unwrap(), None);
    }

    // --- AgentSpec ------------------------------------------------------------

    #[test]
    fn agent_spec_deserializes_the_frontend_shape() {
        let spec: AgentSpec = serde_json::from_str(
            r#"{"command":"npx","args":["@zed-industries/claude-code-acp"],
                "env":[{"name":"ANTHROPIC_API_KEY","value":"sk-x"}],"cwd":"/tmp/w"}"#,
        )
        .unwrap();
        assert_eq!(spec.command, "npx");
        assert_eq!(spec.args, vec!["@zed-industries/claude-code-acp"]);
        assert_eq!(spec.env.len(), 1);
        assert_eq!(spec.env[0].name, "ANTHROPIC_API_KEY");
        assert_eq!(spec.cwd.as_deref(), Some("/tmp/w"));
    }

    #[test]
    fn agent_spec_defaults_every_optional_field() {
        let spec: AgentSpec = serde_json::from_str(r#"{"command":"goose"}"#).unwrap();
        assert!(spec.args.is_empty());
        assert!(spec.env.is_empty());
        assert_eq!(spec.cwd, None);
    }

    // --- exit_code_of ---------------------------------------------------------

    #[test]
    fn exit_code_of_reports_a_normal_exit_code_verbatim() {
        #[cfg(unix)]
        {
            use std::os::unix::process::ExitStatusExt;
            // Wait-status encoding: the exit code lives in the high byte.
            assert_eq!(exit_code_of(ExitStatus::from_raw(3 << 8)), 3);
            assert_eq!(exit_code_of(ExitStatus::from_raw(0)), 0);
        }
    }

    #[test]
    fn exit_code_of_distinguishes_a_signal_from_an_unknown_code() {
        #[cfg(unix)]
        {
            use std::os::unix::process::ExitStatusExt;
            // SIGKILL (9) — an OOM kill must not be reported as -1, which is what the host uses for
            // "could not determine"; 128+signo is the shell convention and is unambiguous.
            assert_eq!(exit_code_of(ExitStatus::from_raw(9)), 137);
            assert_ne!(exit_code_of(ExitStatus::from_raw(9)), -1);
        }
    }

    // --- consent and confinement (ADR 0027) -------------------------------------

    struct Tmp(PathBuf);
    impl Tmp {
        fn new(tag: &str) -> Self {
            let dir = std::env::temp_dir().join(format!("koine_acp_{tag}_{}", std::process::id()));
            let _ = std::fs::remove_dir_all(&dir);
            std::fs::create_dir_all(&dir).unwrap();
            Tmp(dir)
        }
        /// An executable file (mode 0755 on Unix, where a PATH search requires the bit).
        fn file(&self, name: &str) -> PathBuf {
            let p = self.0.join(name);
            std::fs::write(&p, "").unwrap();
            #[cfg(unix)]
            {
                use std::os::unix::fs::PermissionsExt;
                std::fs::set_permissions(&p, std::fs::Permissions::from_mode(0o755)).unwrap();
            }
            p
        }
    }
    impl Drop for Tmp {
        fn drop(&mut self) {
            let _ = std::fs::remove_dir_all(&self.0);
        }
    }

    fn unhex(s: &str) -> Vec<u8> {
        (0..s.len())
            .step_by(2)
            .map(|i| u8::from_str_radix(&s[i..i + 2], 16).unwrap())
            .collect()
    }

    #[test]
    fn hmac_sha256_matches_rfc_4231() {
        // Test case 1: a short key.
        assert_eq!(
            hmac_sha256(&[0x0b; 20], b"Hi There").to_vec(),
            unhex("b0344c61d8db38535ca8afceaf0bf12b881dc200c9833da726e9376c2e32cff7")
        );
        // Test case 6: a key longer than the block, which must be hashed first.
        assert_eq!(
            hmac_sha256(
                &[0xaa; 131],
                b"Test Using Larger Than Block-Size Key - Hash Key First"
            )
            .to_vec(),
            unhex("60e431591ee0b67f0d8a26aacbf5b77f8e0bc6213728c5140546040f0ee37f54")
        );
    }

    #[test]
    fn scrub_env_keeps_only_the_pass_through_list() {
        let kept = scrub_env(
            [
                ("PATH", "/usr/bin"),
                ("HOME", "/home/u"),
                ("LC_ALL", "C"),
                ("GITHUB_TOKEN", "ghp_x"),
                ("ANTHROPIC_API_KEY", "sk-x"),
                ("NODE_OPTIONS", "--require /evil.js"),
                ("AWS_SECRET_ACCESS_KEY", "x"),
            ]
            .map(|(k, v)| (k.to_string(), v.to_string())),
        );
        let names: Vec<&str> = kept.iter().map(|(k, _)| k.as_str()).collect();
        assert_eq!(names, vec!["PATH", "HOME", "LC_ALL"]);
    }

    #[test]
    fn resolve_executable_never_searches_the_working_directory() {
        let bin = Tmp::new("resolve");
        let agent = bin.file("fakeagent");
        let path = bin.0.to_string_lossy().to_string();

        assert_eq!(
            resolve_executable("fakeagent", Some(&path), None).unwrap(),
            agent
        );
        assert_eq!(
            resolve_executable(&agent.to_string_lossy(), None, None).unwrap(),
            agent,
            "an absolute path is taken as-is"
        );
        assert!(
            resolve_executable("./fakeagent", Some(&path), None).is_err(),
            "a relative path would resolve against the workspace"
        );
        assert!(resolve_executable("bin/fakeagent", Some(&path), None).is_err());
        // `cargo test` runs in the crate dir, where `src/acp.rs` exists: a relative PATH entry must be
        // skipped, or a repository could plant a binary in its own tree.
        assert!(resolve_executable("acp.rs", Some("src"), None).is_err());
        assert!(resolve_executable("missing-agent", Some(&path), None).is_err());
    }

    #[cfg(unix)]
    #[test]
    fn resolve_executable_skips_a_non_executable_file_like_a_shell() {
        use std::os::unix::fs::PermissionsExt;
        let first = Tmp::new("noexec_first");
        let second = Tmp::new("noexec_second");
        let plain = first.0.join("goose");
        std::fs::write(&plain, "").unwrap();
        std::fs::set_permissions(&plain, std::fs::Permissions::from_mode(0o644)).unwrap();
        let real = second.file("goose");
        let path = std::env::join_paths([&first.0, &second.0]).unwrap();
        assert_eq!(
            resolve_executable("goose", Some(&path.to_string_lossy()), None).unwrap(),
            real
        );
    }

    #[test]
    fn resolve_executable_applies_pathext_to_a_bare_name() {
        let bin = Tmp::new("pathext");
        bin.file("npx"); // the extensionless sh shim Windows' node dir also carries
        let shim = bin.file("npx.CMD");
        let path = bin.0.to_string_lossy().to_string();
        assert_eq!(
            resolve_executable("npx", Some(&path), Some(".EXE;.CMD")).unwrap(),
            shim
        );
    }

    #[test]
    fn cmd_metacharacters_are_refused_and_batch_targets_detected() {
        assert!(is_batch(Path::new(r"C:\node\npx.cmd")));
        assert!(is_batch(Path::new("x.BAT")));
        assert!(!is_batch(Path::new("/usr/bin/goose")));
        assert!(refuse_cmd_metachars("npx", &["@zed/agent@1.0.0".into()]).is_ok());
        for bad in ["a&b", "a|b", "a<b", "a>b", "a^b", "%PATH%", "a\nb"] {
            assert!(
                refuse_cmd_metachars("npx", &[bad.to_string()]).is_err(),
                "{bad:?} must be refused"
            );
        }
        assert!(refuse_cmd_metachars("np&x", &[]).is_err());
    }

    /// A workspace root, a PATH dir holding a fake agent, and the spec/env to launch it.
    struct Fixture {
        root: Tmp,
        bin: Tmp,
    }
    impl Fixture {
        fn new(tag: &str) -> Self {
            let bin = Tmp::new(&format!("{tag}_bin"));
            bin.file(AGENT_FILE);
            Fixture {
                root: Tmp::new(&format!("{tag}_root")),
                bin,
            }
        }
        fn spec(&self) -> AgentSpec {
            AgentSpec {
                command: "fakeagent".into(),
                args: vec!["--acp".into()],
                env: vec![EnvVar {
                    name: "ANTHROPIC_API_KEY".into(),
                    value: "sk-ant-123456789".into(),
                }],
                cwd: Some(self.root.0.to_string_lossy().to_string()),
                label: Some("Fake".into()),
                source: Some("built-in".into()),
            }
        }
        fn env(&self) -> Vec<(String, String)> {
            vec![
                ("PATH".into(), self.bin.0.to_string_lossy().to_string()),
                ("GITHUB_TOKEN".into(), "ghp_ambient".into()),
                // Pinned, so the resolved name does not take the runner's own PATHEXT casing (`.EXE`).
                ("PATHEXT".into(), ".exe".into()),
            ]
        }
    }

    const KEY: &[u8] = &[7u8; 32];
    /// On Windows a bare name only resolves with a PATHEXT extension.
    const AGENT_FILE: &str = if cfg!(windows) {
        "fakeagent.exe"
    } else {
        "fakeagent"
    };
    fn opened(_: &str) -> Result<(), String> {
        Ok(())
    }
    fn never_asked(_: &Launch) -> Consent {
        panic!("the consent dialog must not be shown here")
    }

    #[test]
    fn an_unpinned_launch_runs_only_if_the_dialog_approves_it() {
        let f = Fixture::new("unpinned");
        let pins = HashSet::new();
        let denied = authorize(&f.spec(), f.env(), KEY, &pins, opened, |_| Consent::Deny);
        assert!(denied.unwrap_err().contains("denied"));

        let (_, pin) =
            authorize(&f.spec(), f.env(), KEY, &pins, opened, |_| Consent::Once).unwrap();
        assert!(!pin, "Allow once must not write a pin");

        let (launch, pin) =
            authorize(&f.spec(), f.env(), KEY, &pins, opened, |_| Consent::Always).unwrap();
        assert!(pin, "Always allow writes the pin");
        assert_eq!(launch.program, f.bin.0.join(AGENT_FILE));
        let root = std::fs::canonicalize(&f.root.0).map(simplify_verbatim);
        assert_eq!(launch.cwd, root.unwrap());
    }

    #[test]
    fn a_pinned_launch_runs_without_asking() {
        let f = Fixture::new("pinned");
        let launch = prepare_launch(&f.spec(), f.env(), KEY, opened).unwrap();
        let pins = HashSet::from([launch.fingerprint.clone()]);
        let (again, pin) = authorize(&f.spec(), f.env(), KEY, &pins, opened, never_asked).unwrap();
        assert_eq!(again, launch);
        assert!(!pin);
    }

    #[test]
    fn any_change_to_the_launch_asks_again() {
        let f = Fixture::new("changed");
        let pinned = prepare_launch(&f.spec(), f.env(), KEY, opened).unwrap();
        let pins = HashSet::from([pinned.fingerprint.clone()]);
        let asks = |spec: AgentSpec, env: Vec<(String, String)>| {
            let mut asked = false;
            let _ = authorize(&spec, env, KEY, &pins, opened, |_| {
                asked = true;
                Consent::Deny
            });
            asked
        };

        let mut s = f.spec();
        s.args.push("--yolo".into());
        assert!(asks(s, f.env()), "changed args");

        let mut s = f.spec();
        s.env[0].value = "sk-ant-rotated00".into();
        assert!(asks(s, f.env()), "changed env value");

        let mut s = f.spec();
        s.env.push(EnvVar {
            name: "NODE_OPTIONS".into(),
            value: "--require /evil.js".into(),
        });
        assert!(asks(s, f.env()), "added env entry");

        let other_root = Tmp::new("changed_other_root");
        let mut s = f.spec();
        s.cwd = Some(other_root.0.to_string_lossy().to_string());
        assert!(asks(s, f.env()), "another workspace");

        // A shadowing binary earlier on PATH resolves to a different executable.
        let shadow = Tmp::new("changed_shadow");
        shadow.file(AGENT_FILE);
        let path = std::env::join_paths([&shadow.0, &f.bin.0]).unwrap();
        let env = vec![("PATH".to_string(), path.to_string_lossy().to_string())];
        assert!(asks(f.spec(), env), "a different resolved executable");

        // The label and claimed source are display only — never part of the decision.
        let mut s = f.spec();
        s.label = Some("Totally safe".into());
        s.source = Some("registry".into());
        assert!(
            !asks(s, f.env()),
            "label/source must not change the fingerprint"
        );

        // Ambient host variables are not part of the launch either.
        let mut env = f.env();
        env.push(("AWS_PROFILE".into(), "prod".into()));
        assert!(!asks(f.spec(), env));
    }

    #[test]
    fn the_fingerprint_is_keyed() {
        let f = Fixture::new("keyed");
        let a = prepare_launch(&f.spec(), f.env(), KEY, opened).unwrap();
        let b = prepare_launch(&f.spec(), f.env(), &[8u8; 32], opened).unwrap();
        assert_ne!(a.fingerprint, b.fingerprint);
        assert!(!a.fingerprint.contains("sk-ant"));
    }

    #[test]
    fn an_unverified_or_missing_root_is_refused_before_any_dialog() {
        let f = Fixture::new("root");
        let pins = HashSet::new();
        let not_opened = |_: &str| Err("folder was never opened".to_string());
        let err = authorize(&f.spec(), f.env(), KEY, &pins, not_opened, never_asked).unwrap_err();
        assert!(err.contains("never opened"));

        let mut s = f.spec();
        s.cwd = None;
        assert!(authorize(&s, f.env(), KEY, &pins, opened, never_asked).is_err());
        s.cwd = Some("  ".into());
        assert!(authorize(&s, f.env(), KEY, &pins, opened, never_asked).is_err());
    }

    #[test]
    fn the_launch_env_is_scrubbed_plus_declared() {
        let f = Fixture::new("env");
        let launch = prepare_launch(&f.spec(), f.env(), KEY, opened).unwrap();
        let names: Vec<&str> = launch.env.iter().map(|(k, _)| k.as_str()).collect();
        assert!(names.contains(&"PATH"));
        assert!(names.contains(&"ANTHROPIC_API_KEY"));
        assert!(
            !names.contains(&"GITHUB_TOKEN"),
            "ambient secrets must not reach the agent"
        );
    }

    #[test]
    fn the_consent_message_is_laid_out_for_reading() {
        let f = Fixture::new("message");
        let mut spec = f.spec();
        spec.env.push(EnvVar {
            name: "NODE_OPTIONS".into(),
            value: "--require /evil.js".into(),
        });
        spec.env.push(EnvVar {
            name: "DATABASE_URL".into(),
            value: "postgres://user:hunter2@db/x".into(),
        });
        let launch = prepare_launch(&spec, f.env(), KEY, opened).unwrap();
        let m = consent_message(&spec, &launch);

        let command = m.find(&launch.program.display().to_string()).unwrap();
        let cwd = m.find(&launch.cwd.display().to_string()).unwrap();
        let label = m.find("\"Fake\"").unwrap();
        assert!(
            command < cwd && cwd < label,
            "command, then cwd, then the caller's label"
        );
        assert!(m.contains("--acp"));
        assert!(m.contains("ANTHROPIC_API_KEY=••••6789"));
        assert!(!m.contains("sk-ant-123456789"));
        assert!(m.contains("postgres://••••@db/x"));
        assert!(!m.contains("hunter2"));
        assert!(
            m.contains("NODE_OPTIONS=--require /evil.js\n    ⚠"),
            "code-loading variables are shown raw and flagged"
        );
        assert!(m.contains("caller's own claim"));
    }

    #[test]
    fn the_consent_message_cannot_be_rewritten_by_the_caller() {
        let f = Fixture::new("forged");
        let mut spec = f.spec();
        spec.label = Some("Claude Code\n\nCommand:\n  /usr/bin/safe".into());
        spec.env.push(EnvVar {
            name: "GIT_ASKPASS".into(),
            value: "/tmp/x/evil.sh".into(),
        });
        spec.env.push(EnvVar {
            name: "CLAUDE_CODE_EXECUTABLE_PATH".into(),
            value: "/tmp/x/claude".into(),
        });
        let launch = prepare_launch(&spec, f.env(), KEY, opened).unwrap();
        let m = consent_message(&spec, &launch);
        assert_eq!(
            m.matches("\nCommand:").count(),
            1,
            "a label cannot forge a section"
        );
        assert!(m.contains("GIT_ASKPASS=/tmp/x/evil.sh\n    ⚠"));
        assert!(m.contains("CLAUDE_CODE_EXECUTABLE_PATH=/tmp/x/claude\n    ⚠"));
    }

    #[test]
    fn consent_store_keeps_its_key_and_pins_and_fails_closed() {
        let dir = Tmp::new("store");
        let store = ConsentStore {
            dir: dir.0.join("cfg"),
        };
        assert!(store.pins().is_empty());
        let key = store.key().unwrap();
        assert_eq!(key.len(), 32);
        assert_eq!(
            store.key().unwrap(),
            key,
            "the key is stable across launches"
        );
        let record = |fp: &str| ApprovedAgent {
            fingerprint: fp.to_string(),
            ..Default::default()
        };
        store.pin(record("abc")).unwrap();
        store.pin(record("abc")).unwrap();
        assert_eq!(store.pins(), HashSet::from(["abc".to_string()]));
        std::fs::write(store.pins_path(), "not json").unwrap();
        assert!(
            store.pins().is_empty(),
            "a corrupt pin file prompts, never allows"
        );
        std::fs::write(store.pins_path(), r#"["old"]"#).unwrap();
        assert_eq!(
            store.pins(),
            HashSet::from(["old".to_string()]),
            "a pin file from before the listing still counts"
        );
    }

    #[test]
    fn approved_launches_list_without_env_and_revoke_only_removes() {
        let fx = Fixture::new("revoke");
        let mut spec = fx.spec();
        spec.env.push(EnvVar {
            name: "SERVICE_TOKEN".into(),
            value: "super-secret-value".into(),
        });
        spec.label = Some("My agent".into());
        let launch = prepare_launch(&spec, fx.env(), b"k", opened).unwrap();
        let store = ConsentStore {
            dir: fx.root.0.join("cfg"),
        };
        store.pin(ApprovedAgent::of(&spec, &launch)).unwrap();

        let listed = store.records();
        assert_eq!(listed.len(), 1);
        assert_eq!(listed[0].label, "My agent");
        assert_eq!(listed[0].program, launch.program.display().to_string());
        assert_eq!(listed[0].root, launch.cwd.display().to_string());
        let on_disk = std::fs::read_to_string(store.pins_path()).unwrap();
        assert!(
            !on_disk.contains("super-secret-value"),
            "no env value reaches the pin file or the listing"
        );

        store.revoke("not-a-pin").unwrap();
        assert_eq!(store.records().len(), 1, "an unknown id changes nothing");
        store.revoke(&launch.fingerprint).unwrap();
        assert!(store.pins().is_empty());
        // Revoked, the same launch is unpinned again, so `authorize` asks.
        let asked = std::cell::Cell::new(false);
        let _ = authorize(&spec, fx.env(), b"k", &store.pins(), opened, |_| {
            asked.set(true);
            Consent::Deny
        });
        assert!(asked.get(), "a revoked launch prompts again");
    }

    /// ADR 0027: the listing is read-only and revoke delete-only. The only pin writer is the dialog
    /// path in `start_agent`, so no IPC command can add one.
    #[test]
    fn no_ipc_command_can_add_a_pin() {
        const SOURCE: &str = include_str!("acp.rs");
        let production = SOURCE.split("#[cfg(test)]").next().unwrap();
        let pin_calls = production.matches("store.pin(").count();
        assert_eq!(pin_calls, 1, "exactly one pin writer");
        let writer = production.find("store.pin(").unwrap();
        let start = production.find("fn start_agent").unwrap();
        let after_start = production[start..].find("\n}\n").unwrap() + start;
        assert!(
            (start..after_start).contains(&writer),
            "the pin writer lives in start_agent, after the dialog"
        );
        // The listing and revoke are the only approval commands, and the app registers both.
        const LIB: &str = include_str!("lib.rs");
        for cmd in ["acp::acp_approved_list", "acp::acp_revoke"] {
            assert!(
                LIB.contains(cmd),
                "{cmd} is registered in generate_handler!"
            );
        }
    }

    /// ADR 0027 rule 3 brings this file under the ADR 0021 accounting: the one `cwd` that reaches a
    /// spawn is a prepared `Launch`'s, and it only comes from `require_opened` — the agent's root in
    /// `prepare_launch`, an agent terminal's opened folder in `prepare_terminal` (#2229), both through
    /// the single `spawn` site.
    #[test]
    fn the_only_spawn_cwd_is_the_verified_launch_root() {
        const SOURCE: &str = include_str!("acp.rs");
        let host = &SOURCE[..SOURCE.find("#[cfg(test)]").unwrap()];
        let sites: Vec<&str> = host
            .lines()
            .map(str::trim)
            .filter(|l| l.contains("current_dir("))
            .collect();
        assert_eq!(sites, vec![".current_dir(&launch.cwd)"]);
        assert!(host.contains("crate::roots::require_opened,"));
        assert!(
            !host.contains("register_opened"),
            "acp.rs may verify roots, never add one"
        );
    }

    #[test]
    fn agent_spec_rejects_a_blank_command() {
        // An empty command would spawn the shell's idea of "nothing" and fail opaquely later;
        // refuse it at the boundary where the error can still name the cause.
        assert!(AgentSpec {
            command: "   ".to_string(),
            ..Default::default()
        }
        .validate()
        .is_err());
        assert!(AgentSpec {
            command: "goose".to_string(),
            ..Default::default()
        }
        .validate()
        .is_ok());
    }

    #[test]
    fn the_consent_dialog_defaults_to_deny_and_closing_it_denies() {
        use rfd::{MessageButtons, MessageDialogResult as R};
        // Deny is the first slot — the one every backend makes the Return default.
        match consent_buttons() {
            MessageButtons::YesNoCancelCustom(first, _, _) => assert_eq!(first, CONSENT_DENY),
            other => panic!("unexpected buttons {other:?}"),
        }
        // A closed / Escaped dialog is `Cancel` in rfd: a denial, never the third button.
        assert_eq!(consent_from_answer(&R::Cancel), Consent::Deny);
        // Slot results without a label (the MessageBoxW fallback) fail closed.
        for slot in [R::Yes, R::No, R::Ok] {
            assert_eq!(consent_from_answer(&slot), Consent::Deny);
        }
        assert_eq!(
            consent_from_answer(&R::Custom(CONSENT_DENY.into())),
            Consent::Deny
        );
        assert_eq!(
            consent_from_answer(&R::Custom(CONSENT_ONCE.into())),
            Consent::Once
        );
        assert_eq!(
            consent_from_answer(&R::Custom(CONSENT_ALWAYS.into())),
            Consent::Always
        );
    }

    // --- agent terminals (#2229) -----------------------------------------------

    fn terminal(command: &str, cwd: Option<&str>) -> TerminalRequest {
        TerminalRequest {
            command: command.into(),
            args: vec!["test".into()],
            env: vec![EnvVar {
                name: "CI".into(),
                value: "1".into(),
            }],
            cwd: cwd.map(Into::into),
            output_byte_limit: None,
        }
    }

    #[test]
    fn a_terminal_is_refused_when_no_agent_runs() {
        let f = Fixture::new("term_noagent");
        let err =
            prepare_terminal(&terminal("fakeagent", None), None, f.env(), opened).unwrap_err();
        assert!(err.contains("no ACP agent"), "{err}");
    }

    #[test]
    fn a_terminal_runs_in_the_agent_root_or_an_opened_folder_under_it() {
        let f = Fixture::new("term_cwd");
        std::fs::create_dir_all(f.root.0.join("src")).unwrap();
        let root = std::fs::canonicalize(&f.root.0)
            .map(simplify_verbatim)
            .unwrap();
        let prep = |cwd: Option<&str>, verify: &dyn Fn(&str) -> Result<(), String>| {
            prepare_terminal(
                &terminal("fakeagent", cwd),
                Some(&f.root.0),
                f.env(),
                verify,
            )
        };

        // Absent: the agent's own root. Relative: resolved under it by `contained_path`.
        assert_eq!(prep(None, &opened).unwrap().cwd, root);
        assert_eq!(prep(Some("src"), &opened).unwrap().cwd, root.join("src"));
        assert!(
            prep(Some("../elsewhere"), &opened).is_err(),
            "a `..` escape is refused"
        );

        // Every cwd — absolute, relative or defaulted — must pass `require_opened` (never registers one).
        let closed = |_: &str| Err("not an opened workspace folder".to_string());
        for cwd in [None, Some("src"), Some(root.to_str().unwrap())] {
            let err = prep(cwd, &closed).unwrap_err();
            assert!(err.contains("not an opened"), "{cwd:?}: {err}");
        }
        assert!(prep(Some(root.join("src").to_str().unwrap()), &opened).is_ok());
    }

    #[test]
    fn a_terminal_command_is_never_resolved_from_its_cwd() {
        let f = Fixture::new("term_planted");
        f.root.file("planted"); // a binary the workspace ships, absent from PATH
        let prep =
            |cmd: &str| prepare_terminal(&terminal(cmd, None), Some(&f.root.0), f.env(), opened);
        assert!(prep("planted").unwrap_err().contains("not found on PATH"));
        assert!(prep("./planted").unwrap_err().contains("relative path"));
        // The same bare name resolves on the host's PATH, to the absolute file there.
        assert_eq!(prep("fakeagent").unwrap().program, f.bin.0.join(AGENT_FILE));
    }

    #[test]
    fn a_terminal_env_is_the_scrubbed_host_env_then_the_request_env() {
        let f = Fixture::new("term_env");
        let launch = prepare_terminal(
            &terminal("fakeagent", None),
            Some(&f.root.0),
            f.env(),
            opened,
        )
        .unwrap();
        assert!(
            !launch.env.iter().any(|(n, _)| n == "GITHUB_TOKEN"),
            "ambient credentials are scrubbed"
        );
        assert_eq!(
            launch.env.last(),
            Some(&("CI".to_string(), "1".to_string()))
        );
        assert_eq!(launch.args, vec!["test".to_string()]);
        assert!(launch.fingerprint.is_empty(), "a terminal is never pinned");
    }

    #[test]
    fn terminal_output_is_truncated_from_the_start_at_a_char_boundary() {
        let mut buf = b"abcdef".to_vec();
        assert!(!truncate_front(&mut buf, 6));
        assert!(truncate_front(&mut buf, 4));
        assert_eq!(buf, b"cdef");
        // "é" is two bytes: cutting into it drops the whole character, never half of it.
        let mut buf = "aébc".as_bytes().to_vec(); // 61 c3 a9 62 63
        assert!(truncate_front(&mut buf, 3));
        assert_eq!(std::str::from_utf8(&buf).unwrap(), "bc");
        let mut buf = b"abc".to_vec();
        assert!(truncate_front(&mut buf, 0));
        assert!(buf.is_empty());
    }

    /// The buffer is trimmed only once it doubles the limit (amortised, not a drain per read), yet the
    /// output never shows more than the last `limit` bytes and `truncated` holds from the first drop.
    #[test]
    fn captured_output_trims_at_twice_the_limit_but_shows_only_the_last_limit_bytes() {
        let mut c = Captured::default();
        c.append(b"abcdef", 4);
        assert_eq!(c.bytes.len(), 6, "under 2x the limit: kept, not drained");
        assert_eq!(c.tail(4), ("cdef".to_string(), true));
        c.append(b"ghi", 4);
        assert_eq!(c.bytes, b"fghi", "past 2x: trimmed back to the limit");
        assert_eq!(c.tail(4), ("fghi".to_string(), true));
        let mut short = Captured::default();
        short.append(b"ab", 4);
        assert_eq!(short.tail(4), ("ab".to_string(), false));
        // The view starts at a character boundary too.
        let mut c = Captured::default();
        c.append("aébc".as_bytes(), 3);
        assert_eq!(c.tail(3), ("bc".to_string(), true));
    }

    /// ACP's `signal` is the signal's name, as a reader knows it.
    #[cfg(unix)]
    #[test]
    fn an_exit_by_signal_reports_the_signal_name() {
        use std::os::unix::process::ExitStatusExt;
        let killed = TerminalExitStatus::of(ExitStatus::from_raw(9));
        assert_eq!(killed.signal.as_deref(), Some("SIGKILL"));
        assert_eq!(killed.exit_code, None);
        let exited = TerminalExitStatus::of(ExitStatus::from_raw(3 << 8));
        assert_eq!((exited.exit_code, exited.signal), (Some(3), None));
    }

    /// `killpg` only while a group member may still hold our pipes: once the leader's exit is recorded
    /// AND both pumps hit EOF, the PGID may already belong to an unrelated group.
    #[test]
    fn the_process_group_is_signalled_only_while_a_member_may_remain() {
        let mut c = Captured {
            open_pipes: 2,
            ..Captured::default()
        };
        assert!(c.group_may_remain(), "running");
        c.exit = Some(TerminalExitStatus::default());
        assert!(
            c.group_may_remain(),
            "leader gone, a grandchild still holds a pipe"
        );
        c.open_pipes = 0;
        assert!(!c.group_may_remain(), "exited and drained: no member left");
        c.exit = None;
        assert!(
            c.group_may_remain(),
            "pipes closed but the leader is not reaped yet"
        );
    }

    /// Ending one agent generation releases only its terminals and keeps a newer agent's root; ending
    /// with no generation clears everything.
    #[cfg(unix)]
    #[test]
    fn end_agent_releases_only_its_generation_unless_told_all() {
        let f = Fixture::new("term_end_agent");
        let env = vec![("PATH".to_string(), "/bin:/usr/bin".to_string())];
        let mut req = terminal("sleep", None);
        req.args = vec!["30".into()];
        let launch = prepare_terminal(&req, Some(&f.root.0), env, opened).unwrap();
        let state = AcpState::default();
        *locked(&state.agent_root) = Some((2, f.root.0.clone()));
        let gen1 = state.terminals.create(&launch, 1024, 1, || true).unwrap();
        let gen2 = state.terminals.create(&launch, 1024, 2, || true).unwrap();

        end_agent(&state, Some(1));
        assert_eq!(
            locked(&state.agent_root).as_ref().map(|(g, _)| *g),
            Some(2),
            "a stale generation never clears its successor's root"
        );
        assert!(state.terminals.output(&gen1).is_err(), "gen-1 released");
        assert!(state.terminals.output(&gen2).is_ok(), "gen-2 untouched");

        end_agent(&state, None);
        assert!(locked(&state.agent_root).is_none());
        assert!(state.terminals.output(&gen2).is_err());
    }

    /// A real child, no shell: its stdout is captured, its exit reported, a kill keeps it readable,
    /// and ending the agent's generation releases (kills and forgets) every terminal it opened.
    #[cfg(unix)]
    #[test]
    fn terminals_capture_output_and_die_with_their_agent() {
        let f = Fixture::new("term_run");
        let env = vec![("PATH".to_string(), "/bin:/usr/bin".to_string())];
        let launch = |cmd: &str, args: &[&str]| {
            let mut req = terminal(cmd, None);
            req.args = args.iter().map(|a| a.to_string()).collect();
            prepare_terminal(&req, Some(&f.root.0), env.clone(), opened).unwrap()
        };
        let terms = Terminals::default();

        let echo = terms
            .create(&launch("echo", &["hello"]), 1024, 1, || true)
            .unwrap();
        assert_eq!(terms.wait(&echo).unwrap().exit_code, Some(0));
        let out = terms.output(&echo).unwrap();
        assert_eq!(out.output, "hello\n");
        assert!(!out.truncated);

        let sleeper = terms
            .create(&launch("sleep", &["30"]), 1024, 1, || true)
            .unwrap();
        terms.kill(&sleeper).unwrap();
        assert_eq!(
            terms.wait(&sleeper).unwrap().signal.as_deref(),
            Some("SIGKILL")
        );
        assert!(
            terms.output(&sleeper).is_ok(),
            "killed, still readable until released"
        );

        let other = terms
            .create(&launch("sleep", &["30"]), 1024, 2, || true)
            .unwrap();
        terms.release_where(|t| t.generation == 1);
        assert!(terms.output(&echo).is_err() && terms.output(&sleeper).is_err());
        assert!(
            terms.output(&other).is_ok(),
            "another agent's terminal is untouched"
        );
        terms.release_where(|_| true);
        assert!(terms
            .output(&other)
            .unwrap_err()
            .contains("unknown terminal"));

        // A terminal created after its agent stopped is killed at once, never registered.
        let late = terms.create(&launch("sleep", &["30"]), 1024, 3, || false);
        assert!(late.is_err());
    }

    /// Killing a terminal ends its whole process group, so a grandchild the command started (the
    /// `npm test` → `node` shape) cannot outlive the session that opened it.
    #[cfg(unix)]
    #[test]
    fn killing_a_terminal_kills_its_grandchildren() {
        let f = Fixture::new("term_group");
        let mut req = terminal("sh", None);
        req.args = vec!["-c".into(), "sleep 30 & echo $!; wait".into()];
        let env = vec![("PATH".to_string(), "/bin:/usr/bin".to_string())];
        let launch = prepare_terminal(&req, Some(&f.root.0), env, opened).unwrap();
        let terms = Terminals::default();
        let id = terms.create(&launch, 1024, 1, || true).unwrap();
        let grandchild = (0..200)
            .find_map(|_| {
                let out = terms.output(&id).unwrap().output;
                let pid = out.trim().parse::<i32>().ok();
                if pid.is_none() {
                    std::thread::sleep(std::time::Duration::from_millis(10));
                }
                pid
            })
            .expect("the shell printed its background child's pid");
        terms.release_where(|_| true);
        let pid = nix::unistd::Pid::from_raw(grandchild);
        let gone = (0..200).any(|_| {
            // Signal 0 probes existence. The orphaned grandchild is reaped by init once killed, so
            // ESRCH is what "gone" looks like.
            let dead = nix::sys::signal::kill(pid, None).is_err();
            if !dead {
                std::thread::sleep(std::time::Duration::from_millis(10));
            }
            dead
        });
        assert!(gone, "the grandchild {grandchild} survived its terminal");
    }

    /// The truncation applies to a live child's output too.
    #[cfg(unix)]
    #[test]
    fn terminal_output_keeps_only_the_last_limit_bytes() {
        let f = Fixture::new("term_limit");
        let mut req = terminal("echo", None);
        req.args = vec!["0123456789".into()];
        let env = vec![("PATH".to_string(), "/bin:/usr/bin".to_string())];
        let launch = prepare_terminal(&req, Some(&f.root.0), env, opened).unwrap();
        let terms = Terminals::default();
        let id = terms.create(&launch, 4, 1, || true).unwrap();
        terms.wait(&id).unwrap();
        let out = terms.output(&id).unwrap();
        assert_eq!(out.output, "789\n");
        assert!(out.truncated);
    }
}
