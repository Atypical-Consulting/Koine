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
//     session restore working across restarts.
//
// Every fs/git command then calls `require_opened(dir)`, which accepts the folder only when it IS an
// opened root or resolves under one (a cloned repo inside a picked parent, a materialized workspace
// under `<documentDir>/Koine`). The "under" test goes through the containment primitive, so a symlink
// inside an opened root that leads elsewhere does not turn "elsewhere" into a workspace.
//
// LIMIT. `read_text_file`/`write_text_file`/`write_bytes` still take a bare absolute path (they serve the
// save dialog as well as open tabs), so this registry bounds the workspace commands, not those sinks.

use crate::paths::{contained_path_under, CanonicalRoot};
use std::path::{Path, PathBuf};
use std::sync::{Mutex, MutexGuard, OnceLock};

/// How many picked folders are remembered across sessions; the oldest pick falls off first. Recents
/// in the frontend are capped well below this, so a folder still in Recents is still here.
const MAX_REMEMBERED: usize = 200;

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
        if self.roots.len() > MAX_REMEMBERED {
            let excess = self.roots.len() - MAX_REMEMBERED;
            self.roots.drain(..excess);
        }
        Ok(())
    }

    /// Accept `dir` when it is an opened root or resolves under one; refuse it otherwise.
    pub(crate) fn verify(&self, dir: &str) -> Result<(), String> {
        let dir_path = Path::new(dir);
        let opened = self.roots.iter().any(|r| {
            // Re-express `dir` relative to the root, in either spelling it may arrive in, then let
            // the primitive decide: it refuses a `..` that climbs out and a symlink that leads out,
            // and it accepts a not-yet-created child (a workspace about to be materialized).
            [r.spelling.as_path(), r.canonical.as_path()]
                .iter()
                .filter_map(|prefix| dir_path.strip_prefix(prefix).ok())
                .any(|rel| contained_path_under(&r.canonical, rel).is_ok())
        });
        if opened {
            Ok(())
        } else {
            Err(format!(
                "not an opened workspace folder: {dir} (open it with Open Folder first)"
            ))
        }
    }

    fn persist(&self) {
        let Some(store) = &self.store else { return };
        let body: String = self
            .roots
            .iter()
            .map(|r| format!("{}\n", r.spelling.to_string_lossy()))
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
    if let Ok(text) = std::fs::read_to_string(&store) {
        for line in text.lines().filter(|l| !l.is_empty()) {
            // A remembered folder that has since been deleted simply drops out.
            let _ = r.register(Path::new(line));
        }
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
        for line in std::fs::read_to_string(&store).unwrap().lines() {
            second.register(Path::new(line)).unwrap();
        }
        assert!(second.verify(&t.s("ws")).is_ok());
    }
}
