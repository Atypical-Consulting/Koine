//! The environment pass-through list ADR 0027 rule 3 sets for any process Studio spawns on the
//! webview's behalf: `env_clear()`, then only the variables a program needs to run. Shared by the
//! integrated terminal (`pty_start`, #2082) and ACP agent launches (#1970), so both scrub the same way.
//!
//! Scrubbing stops Studio's *ambient* environment (a `GITHUB_TOKEN` it was launched with, a stray
//! `LD_PRELOAD`/`BASH_ENV`/`NODE_OPTIONS`) reaching the child. It is not a sandbox: a login shell
//! still sources the user's own profile, and any child can still read files from disk.

/// Variables kept verbatim (matched case-insensitively, since Windows names are).
const PASSTHROUGH_ENV: &[&str] = &[
    // All platforms.
    "PATH",
    "HOME",
    "USER",
    "LOGNAME",
    "SHELL",
    "TMPDIR",
    "TEMP",
    "TMP",
    "LANG",
    "TERM",
    // Windows.
    "SystemRoot",
    "SystemDrive",
    "ComSpec",
    "PATHEXT",
    "USERPROFILE",
    "APPDATA",
    "LOCALAPPDATA",
    "ProgramData",
    "WINDIR",
    "NUMBER_OF_PROCESSORS",
    "PROCESSOR_ARCHITECTURE",
];

/// Name prefixes kept (`LC_*` locale variables, Windows' `ProgramFiles*`), matched on the upper-cased name.
const PASSTHROUGH_PREFIXES: &[&str] = &["LC_", "PROGRAMFILES"];

fn passes_through(name: &str) -> bool {
    let upper = name.to_ascii_uppercase();
    PASSTHROUGH_ENV.iter().any(|n| n.eq_ignore_ascii_case(name))
        || PASSTHROUGH_PREFIXES.iter().any(|p| upper.starts_with(p))
}

/// Keep only the pass-through variables of `host` (normally `std::env::vars()`). The caller clears
/// the child's environment first and sets exactly these.
pub fn scrub_env<I: IntoIterator<Item = (String, String)>>(host: I) -> Vec<(String, String)> {
    host.into_iter()
        .filter(|(n, _)| passes_through(n))
        .collect()
}

#[cfg(test)]
mod tests {
    use super::*;

    fn kv(n: &str, v: &str) -> (String, String) {
        (n.to_string(), v.to_string())
    }

    #[test]
    fn scrub_env_keeps_only_the_pass_through_list() {
        let kept = scrub_env(vec![
            kv("PATH", "/usr/bin"),
            kv("HOME", "/home/u"),
            kv("LC_ALL", "en_US.UTF-8"),
            kv("ProgramFiles(x86)", "C:\\PF86"),
            kv("systemroot", "C:\\Windows"),
            kv("GITHUB_TOKEN", "ghp_secret"),
            kv("LD_PRELOAD", "/tmp/evil.so"),
            kv("BASH_ENV", "/tmp/evil.sh"),
            kv("NODE_OPTIONS", "--require /tmp/evil.js"),
        ]);
        let names: Vec<&str> = kept.iter().map(|(n, _)| n.as_str()).collect();
        assert_eq!(
            names,
            ["PATH", "HOME", "LC_ALL", "ProgramFiles(x86)", "systemroot"]
        );
    }
}
