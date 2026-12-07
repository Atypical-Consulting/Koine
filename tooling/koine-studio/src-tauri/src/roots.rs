// Koine Studio — the host-side registry of opened workspace roots (#2058).
//
// WHY. PR #2040 contained every explorer token within a root, but the root itself still came from the
// webview: `rename_entry(root, …)`, `create_file(folder, …)`, `git_discard(dir, …)` trusted whatever
// folder string they were sent. A compromised or buggy webview that forges the root as well walks
// straight past every containment check below it (`/` contains everything).
//
// So the host decides which folders are workspaces. A folder becomes one only by a path the webview
// cannot forge:
//
//   * the user picked it in the NATIVE folder dialog, opened by the host (`pick_folder` in `lib.rs`);
//   * it is one of the host's own workspace locations (`<documentDir>/Koine`, and the legacy
//     `<appData>/workspaces` and `<appData>/Untitled` roots the #915 migration reads from);
//   * it was picked in an earlier session — the picks are persisted, which is what keeps Recents and
//     session restore working across restarts;
//   * ONCE, on the first launch after upgrading to a host that keeps this registry (the store file
//     does not exist yet), the folders already in the frontend's Recents are adopted — otherwise every
//     folder a user opened before the upgrade would be refused until re-picked.
//
// Every fs/git command then calls `require_opened(dir)`, which accepts the folder only when it IS an
// opened root or resolves under one (a cloned repo inside a picked parent, a materialized workspace
// under `<documentDir>/Koine`). The "under" test goes through the containment primitive, so a symlink
// inside an opened root that leads elsewhere does not turn "elsewhere" into a workspace.
//
// RAW-PATH SINKS (#2076). `read_text_file`/`write_text_file`/`write_bytes` take a bare absolute path,
// so they go through `resolve_file_arg`: the path must resolve under an opened root, or be the exact
// path the user just picked in the host's NATIVE save dialog (`pick_save_path` in `lib.rs`), which
// records a one-shot grant. Anything else is refused, and so is any file directly inside the host's
// config dir (the store, which would otherwise let a webview register `/` for the next launch) — even
// when an opened root or a grant would cover it.
//
// LIMIT. The gate is check-then-use: the sink opens the resolved path by name after the check, so a
// component another process swaps for a symlink in between is followed. It bounds what the webview
// can ask for, not concurrent changes to the filesystem under it.

use crate::paths::{contained_path_under, CanonicalRoot};
use std::path::{Path, PathBuf};
use std::sync::{Mutex, MutexGuard, OnceLock};

/// Separates entries in the store. NUL is the one byte no path can contain, so a folder name holding a
/// newline round-trips intact.
const STORE_SEPARATOR: char = '\0';

struct Opened {
    /// The folder as it was registered — what the webview sends back as a token prefix.
    spelling: PathBuf,
    canonical: CanonicalRoot,
}

/// The registry. One process-wide instance lives behind [`registry`]; tests build their own.
#[derive(Default)]
pub(crate) struct RootRegistry {
    roots: Vec<Opened>,
    /// Where user picks are persisted; `None` keeps them in memory only (tests, or no config dir).
    store: Option<PathBuf>,
    /// True until the one-time Recents adoption has run — only on a launch that found no store.
    may_adopt: bool,
    /// Paths the user picked in the host's native save dialog, each good for ONE raw-path access.
    grants: Vec<PathBuf>,
}

impl RootRegistry {
    /// Register `dir` as an opened root. Re-registering moves it to the most-recent end. Refuses a
    /// folder that does not exist or cannot be read — a root must be canonicalizable to contain
    /// anything.
    pub(crate) fn register(&mut self, dir: &Path) -> Result<(), String> {
        let canonical = CanonicalRoot::new(dir)
            .map_err(|_| format!("cannot open {}: missing or unreadable", dir.display()))?;
        self.roots
            .retain(|r| r.spelling != dir && r.canonical != canonical);
        self.roots.push(Opened {
            spelling: dir.to_path_buf(),
            canonical,
        });
        Ok(())
    }

    /// Adopt the frontend's existing Recents, once, on the first launch that found no store. Every
    /// later call is a no-op: after that, only the native dialog adds roots.
    pub(crate) fn adopt_once(&mut self, dirs: &[String]) {
        if !std::mem::take(&mut self.may_adopt) {
            return;
        }
        for dir in dirs {
            // A Recents entry whose folder has since been deleted simply drops out.
            let _ = self.register(Path::new(dir));
        }
    }

    /// Refuse `path` when it names a file directly inside the host's config dir (the store's folder):
    /// the store itself, however spelled, and whatever else the host keeps beside it.
    pub(crate) fn refuse_config(&self, path: &str) -> Result<(), String> {
        let Some(config) = self.store.as_deref().and_then(Path::parent) else {
            return Ok(());
        };
        // Compare canonical locations, so `..`, a linked parent spelling, or a symlink FILE pointing
        // into the config folder cannot disguise it. A file that does not exist yet has no link to
        // follow; its canonical parent decides.
        let path_ref = Path::new(path);
        let target_dir = match std::fs::canonicalize(path_ref) {
            Ok(target) => target.parent().map(Path::to_path_buf),
            Err(_) => path_ref
                .parent()
                .and_then(|d| std::fs::canonicalize(d).ok()),
        };
        if target_dir.is_some() && target_dir == std::fs::canonicalize(config).ok() {
            Err(format!(
                "refusing {path}: it is in the host's own config folder"
            ))
        } else {
            Ok(())
        }
    }

    /// `path` resolved under the opened root that contains it, if any — through the containment
    /// primitive, so a `..` or a symlink that leads out of every root resolves to nothing.
    fn contained(&self, path: &str) -> Option<PathBuf> {
        let path = Path::new(path);
        self.roots.iter().find_map(|r| {
            // Re-express `path` relative to the root, in either spelling it may arrive in, then let
            // the primitive decide: it refuses a `..` that climbs out and a symlink that leads out,
            // and it accepts a not-yet-created child (a workspace about to be materialized).
            [r.spelling.as_path(), r.canonical.as_path()]
                .iter()
                .filter_map(|prefix| path.strip_prefix(prefix).ok())
                .find_map(|rel| contained_path_under(&r.canonical, rel).ok())
        })
    }

    /// Accept `dir` when it is an opened root or resolves under one; refuse it otherwise.
    pub(crate) fn verify(&self, dir: &str) -> Result<(), String> {
        match self.contained(dir) {
            Some(_) => Ok(()),
            None => Err(format!(
                "not an opened workspace folder: {dir} (open it with Open Folder first)"
            )),
        }
    }

    /// Record `path` as picked in the host's native save dialog: it may be accessed once.
    pub(crate) fn grant(&mut self, path: PathBuf) {
        self.grants.push(path);
    }

    /// The gate for the raw-path sinks: `path` resolved under an opened root, or — consuming its
    /// grant — the exact path the user picked in the save dialog. Never a file in the config folder.
    pub(crate) fn resolve_file(&mut self, path: &str) -> Result<PathBuf, String> {
        self.refuse_config(path)?;
        // A matching grant is used up even when the path is also under a root, so none lingers.
        let granted = match self.grants.iter().position(|g| g.as_os_str() == path) {
            Some(i) => Some(self.grants.swap_remove(i)),
            None => None,
        };
        if let Some(resolved) = self.contained(path) {
            return Ok(resolved);
        }
        if let Some(granted) = granted {
            return Ok(granted);
        }
        Err(format!(
            "refusing {path}: not under an opened workspace folder, and not a path picked in the save dialog"
        ))
    }

    fn persist(&self) {
        let Some(store) = &self.store else { return };
        let body: String = self
            .roots
            .iter()
            .map(|r| format!("{}{STORE_SEPARATOR}", r.spelling.to_string_lossy()))
            .collect();
        if let Some(parent) = store.parent() {
            let _ = std::fs::create_dir_all(parent);
        }
        // Best effort: a lost write costs a Recents entry its auto-reopen, never a wrong answer.
        let _ = std::fs::write(store, body);
    }
}

static REGISTRY: OnceLock<Mutex<RootRegistry>> = OnceLock::new();

fn registry() -> MutexGuard<'static, RootRegistry> {
    REGISTRY
        .get_or_init(|| {
            #[allow(unused_mut)]
            let mut r = RootRegistry::default();
            // Unit tests drive the commands directly against throwaway dirs under the system temp
            // dir; seed it so they exercise the command, not this gate. The gate itself is tested on
            // its own registry, and with a folder outside the temp dir.
            #[cfg(test)]
            let _ = r.register(&std::env::temp_dir());
            Mutex::new(r)
        })
        .lock()
        .unwrap_or_else(|poisoned| poisoned.into_inner())
}

/// Load the persisted picks from `store` and register the host's own workspace locations (`builtin`,
/// skipped when absent). Called once from the app's `setup`.
pub(crate) fn init(store: PathBuf, builtin: &[PathBuf]) {
    let mut r = registry();
    match std::fs::read_to_string(&store) {
        Ok(text) => {
            for entry in text.split(STORE_SEPARATOR).filter(|e| !e.is_empty()) {
                // A remembered folder that has since been deleted simply drops out.
                let _ = r.register(Path::new(entry));
            }
        }
        // No store yet: the first launch since this registry shipped (or a fresh install, whose
        // Recents are empty). The frontend's Recents may be adopted once.
        Err(_) => r.may_adopt = true,
    }
    for dir in builtin {
        let _ = r.register(dir);
    }
    r.store = Some(store);
}

/// [`init`] from the app's standard directories. `<documentDir>/Koine` is created up front so it can
/// anchor the workspaces materialized under it later; the legacy `<appData>` roots register only when
/// they exist. Without a config dir, picks live in memory for this session only.
pub(crate) fn init_host(docs: Option<PathBuf>, data: Option<PathBuf>, config: Option<PathBuf>) {
    let mut builtin = Vec::new();
    if let Some(docs) = docs {
        let koine = docs.join("Koine");
        let _ = std::fs::create_dir_all(&koine);
        builtin.push(koine);
    }
    if let Some(data) = data {
        builtin.push(data.join("workspaces"));
        builtin.push(data.join("Untitled"));
    }
    match config {
        Some(config) => init(config.join("opened-roots.txt"), &builtin),
        None => {
            let mut r = registry();
            for dir in &builtin {
                let _ = r.register(dir);
            }
        }
    }
}

/// Register a folder the user just picked in the native dialog, and remember it across sessions.
pub(crate) fn register_opened(dir: &Path) -> Result<(), String> {
    let mut r = registry();
    r.register(dir)?;
    r.persist();
    Ok(())
}

/// The one-time Recents adoption (see the header); a no-op on every launch that found a store.
pub(crate) fn adopt_recent(dirs: &[String]) {
    let mut r = registry();
    r.adopt_once(dirs);
    r.persist();
}

/// Record the path the user just picked in the host's native save dialog as a one-shot grant.
pub(crate) fn grant_save_target(path: PathBuf) {
    registry().grant(path);
}

/// The gate `read_text_file`/`write_text_file`/`write_bytes` put their path through; returns the path
/// to actually open.
pub(crate) fn resolve_file_arg(path: &str) -> Result<PathBuf, String> {
    registry().resolve_file(path)
}

/// The gate every workspace command puts its folder argument through.
pub(crate) fn require_opened(dir: &str) -> Result<(), String> {
    registry().verify(dir)
}

#[cfg(test)]
mod tests {
    use super::*;

    struct Tmp(PathBuf);
    impl Tmp {
        fn new(tag: &str) -> Self {
            let dir =
                std::env::temp_dir().join(format!("koine_roots_{tag}_{}", std::process::id()));
            let _ = std::fs::remove_dir_all(&dir);
            std::fs::create_dir_all(&dir).unwrap();
            Tmp(dir)
        }
        fn s(&self, rel: &str) -> String {
            self.0.join(rel).to_string_lossy().into_owned()
        }
    }
    impl Drop for Tmp {
        fn drop(&mut self) {
            let _ = std::fs::remove_dir_all(&self.0);
        }
    }

    #[test]
    fn a_forged_root_is_refused_and_an_opened_one_accepted() {
        let t = Tmp::new("forged");
        std::fs::create_dir_all(t.0.join("ws/sub")).unwrap();
        std::fs::create_dir_all(t.0.join("other")).unwrap();
        let mut r = RootRegistry::default();
        r.register(&t.0.join("ws")).unwrap();

        assert!(r.verify(&t.s("ws")).is_ok(), "the opened root itself");
        assert!(r.verify(&t.s("ws/sub")).is_ok(), "a folder under it");
        assert!(
            r.verify(&t.s("ws/not-yet")).is_ok(),
            "a child about to be created"
        );
        let err = r.verify(&t.s("other")).unwrap_err();
        assert!(err.contains("not an opened workspace folder"), "{err}");
        assert!(r.verify(&t.s("ws/../other")).is_err(), "`..` climbs out");
        assert!(r.verify(&t.s("")).is_err(), "an ancestor of the root");
        assert!(r.verify("/").is_err(), "the filesystem root");
    }

    #[cfg(unix)]
    #[test]
    fn a_symlink_inside_an_opened_root_does_not_open_its_target() {
        let t = Tmp::new("link");
        std::fs::create_dir_all(t.0.join("ws")).unwrap();
        std::fs::create_dir_all(t.0.join("outside")).unwrap();
        std::os::unix::fs::symlink(t.0.join("outside"), t.0.join("ws/link")).unwrap();
        let mut r = RootRegistry::default();
        r.register(&t.0.join("ws")).unwrap();

        assert!(r.verify(&t.s("ws/link")).is_err());
    }

    #[test]
    fn a_missing_folder_cannot_be_registered() {
        let t = Tmp::new("missing");
        let mut r = RootRegistry::default();
        assert!(r.register(&t.0.join("nope")).is_err());
        assert!(r.verify(&t.s("nope")).is_err());
    }

    #[test]
    fn picks_survive_a_restart_through_the_store() {
        let t = Tmp::new("store");
        std::fs::create_dir_all(t.0.join("ws")).unwrap();
        let store = t.0.join("cfg/opened-roots.txt");
        let mut first = RootRegistry {
            store: Some(store.clone()),
            ..Default::default()
        };
        first.register(&t.0.join("ws")).unwrap();
        first.persist();

        let mut second = RootRegistry::default();
        for entry in std::fs::read_to_string(&store)
            .unwrap()
            .split(STORE_SEPARATOR)
            .filter(|e| !e.is_empty())
        {
            second.register(Path::new(entry)).unwrap();
        }
        assert!(second.verify(&t.s("ws")).is_ok());

        // ...and the store itself cannot be overwritten through a raw-path sink, however spelled.
        assert!(first.refuse_config(&store.to_string_lossy()).is_err());
        assert!(first
            .refuse_config(&t.s("cfg/../cfg/opened-roots.txt"))
            .is_err());
        assert!(first.refuse_config(&t.s("cfg/other.txt")).is_err());
        assert!(first.refuse_config(&t.s("ws/a.koi")).is_ok());
    }

    #[test]
    fn a_raw_path_resolves_only_under_an_opened_root_or_through_a_one_shot_grant() {
        let t = Tmp::new("rawpath");
        std::fs::create_dir_all(t.0.join("ws")).unwrap();
        std::fs::create_dir_all(t.0.join("elsewhere")).unwrap();
        let mut r = RootRegistry::default();
        r.register(&t.0.join("ws")).unwrap();

        assert!(
            r.resolve_file(&t.s("ws/a.koi")).is_ok(),
            "under an opened root"
        );
        let err = r.resolve_file(&t.s("elsewhere/out.zip")).unwrap_err();
        assert!(
            err.contains("not under an opened workspace folder"),
            "{err}"
        );
        assert!(r.resolve_file(&t.s("ws/../elsewhere/out.zip")).is_err());

        r.grant(t.0.join("elsewhere/out.zip"));
        assert!(
            r.resolve_file(&t.s("elsewhere/other.zip")).is_err(),
            "a grant covers only the path picked"
        );
        assert_eq!(
            r.resolve_file(&t.s("elsewhere/out.zip")).unwrap(),
            t.0.join("elsewhere/out.zip")
        );
        assert!(
            r.resolve_file(&t.s("elsewhere/out.zip")).is_err(),
            "a grant is good for one access"
        );
    }

    #[cfg(unix)]
    #[test]
    fn a_symlinked_file_inside_an_opened_root_does_not_reach_its_target() {
        let t = Tmp::new("filelink");
        std::fs::create_dir_all(t.0.join("ws")).unwrap();
        std::fs::write(t.0.join("secret.txt"), "x").unwrap();
        std::os::unix::fs::symlink(t.0.join("secret.txt"), t.0.join("ws/link.koi")).unwrap();
        let mut r = RootRegistry::default();
        r.register(&t.0.join("ws")).unwrap();

        assert!(r.resolve_file(&t.s("ws/link.koi")).is_err());
    }

    #[test]
    fn the_config_folder_is_refused_even_under_an_opened_root_or_a_grant() {
        let t = Tmp::new("cfgrefuse");
        std::fs::create_dir_all(t.0.join("cfg")).unwrap();
        let store = t.0.join("cfg/opened-roots.txt");
        let mut r = RootRegistry {
            store: Some(store.clone()),
            ..Default::default()
        };
        r.register(&t.0).unwrap(); // an opened ancestor of the config folder
        r.grant(store.clone());

        let err = r.resolve_file(&store.to_string_lossy()).unwrap_err();
        assert!(err.contains("config folder"), "{err}");
        assert!(r.resolve_file(&t.s("cfg/settings.json")).is_err());
        assert!(r.resolve_file(&t.s("other.koi")).is_ok());
    }

    #[cfg(unix)]
    #[test]
    fn a_symlink_into_the_config_folder_is_refused() {
        let t = Tmp::new("cfglink");
        std::fs::create_dir_all(t.0.join("cfg")).unwrap();
        std::fs::create_dir_all(t.0.join("repo")).unwrap();
        let store = t.0.join("cfg/opened-roots.txt");
        std::fs::write(&store, "").unwrap();
        std::os::unix::fs::symlink(&store, t.0.join("repo/evil.koi")).unwrap();
        let mut r = RootRegistry {
            store: Some(store),
            ..Default::default()
        };
        r.register(&t.0).unwrap(); // an opened ancestor, so `contained` alone would accept the link
        r.grant(t.0.join("repo/evil.koi"));

        let err = r.resolve_file(&t.s("repo/evil.koi")).unwrap_err();
        assert!(err.contains("config folder"), "{err}");
    }

    #[test]
    fn a_grant_for_a_path_under_a_root_is_still_used_up() {
        let t = Tmp::new("grantroot");
        std::fs::create_dir_all(t.0.join("ws")).unwrap();
        let mut r = RootRegistry::default();
        r.register(&t.0.join("ws")).unwrap();
        r.grant(t.0.join("ws/out.svg"));

        assert!(r.resolve_file(&t.s("ws/out.svg")).is_ok());
        assert!(r.grants.is_empty());
    }

    #[test]
    fn recents_are_adopted_once_and_only_when_no_store_existed() {
        let t = Tmp::new("adopt");
        std::fs::create_dir_all(t.0.join("old")).unwrap();
        std::fs::create_dir_all(t.0.join("later")).unwrap();
        let mut r = RootRegistry {
            may_adopt: true,
            ..Default::default()
        };
        r.adopt_once(&[t.s("old")]);
        assert!(r.verify(&t.s("old")).is_ok());
        r.adopt_once(&[t.s("later")]);
        assert!(
            r.verify(&t.s("later")).is_err(),
            "a second adoption must be refused"
        );

        let mut with_store = RootRegistry::default(); // a launch that found a store
        with_store.adopt_once(&[t.s("old")]);
        assert!(with_store.verify(&t.s("old")).is_err());
    }
}
