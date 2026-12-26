//! `hsm-linux-probe-logs --explain` over a host in a temp folder: it says what the next deletion
//! pass would do with each file, and it changes nothing — no file renamed or deleted, the journal
//! neither put back nor written, no status file, nothing in Vector's state folder.
//!
//! The library test scans a `/proc` of this process only, so it runs as any user. The binary test
//! needs a root-owned policy, as the service does, and runs as root (`--include-ignored`).

#![cfg(all(target_os = "linux", feature = "helper"))]

use std::collections::BTreeMap;
use std::fs::{self, OpenOptions};
use std::os::unix::fs::{symlink, MetadataExt, PermissionsExt};
use std::path::{Path, PathBuf};
use std::process::Command;
use std::sync::atomic::{AtomicUsize, Ordering};
use std::time::{Duration, SystemTime};

use hsm_linux_probe_logs::apply::{policies_of, topology_in};
use hsm_linux_probe_logs::deletion::{Deleter, PassReport, JOURNAL_FILE};
use hsm_linux_probe_logs::explain::{explain_with, Inputs};
use hsm_linux_probe_logs::files::Survey;
use hsm_linux_probe_logs::fingerprint::{fingerprint_file, Fingerprint, FingerprintSettings};
use hsm_linux_probe_logs::host_config::HostConfiguration;
use hsm_linux_probe_logs::policy::Policy;
use serde_json::json;

const LIMIT: u64 = 1024;
const DAY: Duration = Duration::from_secs(86_400);

static NEXT: AtomicUsize = AtomicUsize::new(0);

/// A host: log files under `root` (the read, deletion and conventional root), Vector's state
/// folder with the configuration in effect and a journal naming one hidden file, Vector's read
/// positions, the host configuration, and a `/proc` with this process only.
struct Host {
    dir: PathBuf,
    root: PathBuf,
    state: PathBuf,
    proc_root: PathBuf,
}

impl Host {
    fn new() -> Host {
        let dir = std::env::temp_dir().join(format!(
            "hsm-explain-{}-{}",
            std::process::id(),
            NEXT.fetch_add(1, Ordering::SeqCst)
        ));
        let _ = fs::remove_dir_all(&dir);
        let (root, state, data) = (dir.join("root"), dir.join("state"), dir.join("data"));
        for folder in [
            root.join("app"),
            root.join("all/x"),
            state.join("config"),
            data.clone(),
        ] {
            fs::create_dir_all(folder).unwrap();
        }
        let proc_root = dir.join("proc");
        fs::create_dir_all(&proc_root).unwrap();
        let pid = std::process::id();
        symlink(format!("/proc/{pid}"), proc_root.join(pid.to_string())).unwrap();

        // The configuration in effect, as the helper renders it.
        fs::write(
            state.join("config/00-base.json"),
            json!({"data_dir": data}).to_string(),
        )
        .unwrap();
        let app = format!("{}/app/*.log", root.display());
        let all = format!("{}/all/*/*", root.display());
        fs::write(
            state.join("config/app.json"),
            json!({
                "sources": {
                    "app": {"type": "file", "include": [app], "max_line_bytes": LIMIT, "read_from": "beginning"},
                    "all": {"type": "file", "include": [all], "max_line_bytes": LIMIT, "read_from": "beginning"}
                },
                "sinks": {
                    "class_short": {
                        "type": "http",
                        "inputs": ["app", "all"],
                        "uri": "https://logs.example.com/insert/jsonline",
                        "encoding": {"codec": "json"},
                        "acknowledgements": {"enabled": true},
                        "buffer": {"type": "memory", "max_events": 1000, "when_full": "block"},
                        "retry_strategy": {"type": "all"}
                    }
                }
            })
            .to_string(),
        )
        .unwrap();

        // The host configuration it came from: the sources' retention and line limit.
        let source = |include: &str| json!({"type": "file", "include": [include], "maxLineBytes": LIMIT, "retentionSecs": 30 * 86_400});
        let configuration = json!({
            "version": "7",
            "files": [{
                "name": "app.json",
                "version": "7",
                "spec": {
                    "sources": {"app": source(&app), "all": source(&all)},
                    "sinks": {"class_short": {
                        "type": "http",
                        "inputs": ["app", "all"],
                        "uri": "https://logs.example.com/insert/jsonline",
                        "auth": {"strategy": "bearer", "token": "SECRET[store.token]"}
                    }}
                }
            }],
            "secrets": {"token": "not-a-real-token"}
        });
        let host = Host {
            dir,
            root,
            state,
            proc_root,
        };
        let path = host.host_configuration();
        fs::write(&path, configuration.to_string()).unwrap();
        fs::set_permissions(&path, fs::Permissions::from_mode(0o600)).unwrap();
        host
    }

    fn host_configuration(&self) -> PathBuf {
        self.dir.join("host-configuration.json")
    }

    fn policy(&self) -> Policy {
        Policy {
            read_roots: vec![self.root.clone()],
            deletion_roots: vec![self.root.clone()],
            min_retention_secs: 3600,
            delete_undelivered: true,
            ..Policy::default()
        }
    }

    fn inputs(&self) -> Inputs {
        Inputs {
            policy: self.dir.join("logs-policy.json"),
            host_configuration: self.host_configuration(),
            state_dir: self.state.clone(),
            owners: vec![fs::metadata(self.host_configuration()).unwrap().uid()],
            proc_root: self.proc_root.clone(),
            conventional_root: self.root.clone(),
        }
    }

    fn file(&self, path: &Path, content: &[u8], age: Duration) -> PathBuf {
        fs::write(path, content).unwrap();
        OpenOptions::new()
            .append(true)
            .open(path)
            .unwrap()
            .set_modified(SystemTime::now() - age)
            .unwrap();
        path.to_path_buf()
    }

    /// Vector's read positions: (source, file, position).
    fn checkpoints(&self, read: &[(&str, &Path, u64)]) {
        let mut by_source: BTreeMap<&str, Vec<serde_json::Value>> = BTreeMap::new();
        for (source, path, position) in read {
            let Fingerprint::Checksum(checksum) = fingerprint_file(
                path,
                &FingerprintSettings {
                    max_line_bytes: LIMIT as usize,
                    ..FingerprintSettings::default()
                },
            )
            .unwrap() else {
                panic!("{} has no fingerprint", path.display());
            };
            by_source.entry(source).or_default().push(json!({
                "fingerprint": {"first_lines_checksum": checksum},
                "position": position,
                "modified": "2026-12-06T00:00:00Z"
            }));
        }
        for (source, checkpoints) in by_source {
            let folder = self.dir.join("data").join(source);
            fs::create_dir_all(&folder).unwrap();
            fs::write(
                folder.join("checkpoints.json"),
                json!({"version": "1", "checkpoints": checkpoints}).to_string(),
            )
            .unwrap();
        }
    }

    /// A file a delete hid and did not finish with, and its journal entry.
    fn left_hidden(&self) -> PathBuf {
        let folder = self.root.join("app");
        let hidden = self.file(&folder.join(".gone.log.hsm-deleting"), b"hidden\n", 2 * DAY);
        let metadata = fs::metadata(&hidden).unwrap();
        fs::write(
            self.state.join(JOURNAL_FILE),
            json!([{
                "folder": folder,
                "hidden": ".gone.log.hsm-deleting",
                "original": "gone.log",
                "dev": metadata.dev(),
                "ino": metadata.ino(),
                "source": "app"
            }])
            .to_string(),
        )
        .unwrap();
        hidden
    }

    /// Everything under the host's folder, without following links: what each entry is, its
    /// inode, size, mode, modification and change times, and a file's bytes or a link's target.
    fn snapshot(&self) -> BTreeMap<PathBuf, String> {
        let mut out = BTreeMap::new();
        let mut folders = vec![self.dir.clone()];
        while let Some(folder) = folders.pop() {
            for entry in fs::read_dir(&folder).unwrap() {
                let path = entry.unwrap().path();
                let metadata = fs::symlink_metadata(&path).unwrap();
                let what = if metadata.is_dir() {
                    folders.push(path.clone());
                    "folder".to_string()
                } else if metadata.is_symlink() {
                    format!("link to {}", fs::read_link(&path).unwrap().display())
                } else {
                    format!("file {:?}", fs::read(&path).unwrap())
                };
                out.insert(
                    path,
                    format!(
                        "{what} ino {} size {} mode {:o} mtime {}.{} ctime {}.{}",
                        metadata.ino(),
                        metadata.size(),
                        metadata.mode(),
                        metadata.mtime(),
                        metadata.mtime_nsec(),
                        metadata.ctime(),
                        metadata.ctime_nsec()
                    ),
                );
            }
        }
        out
    }
}

impl Drop for Host {
    fn drop(&mut self) {
        let _ = fs::remove_dir_all(&self.dir);
    }
}

/// One file per verdict, the field case among them: every line names its verdict, and the host
/// is byte for byte, inode for inode and time for time what it was — the delivered file is not
/// deleted, the hidden file not put back, the journal not rewritten.
#[test]
fn explain_tells_each_verdict_and_changes_nothing() {
    let host = Host::new();
    let delivered = host.file(&host.root.join("app/old.log"), b"old\nlines\n", 2 * DAY);
    let young = host.file(
        &host.root.join("app/young.log"),
        b"young\n",
        Duration::from_secs(600),
    );
    let unread = host.file(&host.root.join("app/unread.log"), b"unread\n", 2 * DAY);
    let catch_all = host.file(&host.root.join("all/x/static.log"), b"static\n", 2 * DAY);
    host.checkpoints(&[
        ("app", &delivered, 10),
        ("app", &young, 6),
        ("all", &catch_all, 7),
    ]);
    let hidden = host.left_hidden();
    let before = host.snapshot();

    let text = explain_with(Ok(host.policy()), &host.inputs(), SystemTime::now());

    assert_eq!(host.snapshot(), before, "{text}");
    assert!(hidden.exists() && delivered.exists());
    let line = |path: &Path| {
        text.lines()
            .find(|line| line.contains(&format!(" {}: size", path.display())))
            .unwrap_or_else(|| panic!("no line for {}:\n{text}", path.display()))
            .to_string()
    };
    // The journal names a file the next pass puts back: that pass deletes nothing, so every file
    // is kept in it, and the line says what the pass after it would do.
    assert!(
        line(&delivered).contains(
            "read position app at 10: KEEP in the next pass, which puts back 1 journaled file(s) \
             and deletes nothing; the pass after it: DELETE: delivered"
        ),
        "{text}"
    );
    assert!(
        line(&young).contains("KEEP ChangedRecently: delivered, but changed 6")
            && line(&young).contains("within the quiet period of 3600 s"),
        "{text}"
    );
    assert!(
        line(&unread).contains("no read position: KEEP in the next pass")
            && line(&unread).contains("the pass after it: KEEP NoReadPosition: not delivered"),
        "{text}"
    );
    // The field case (a pattern that matches every hidden name) goes like any other file: its
    // hidden name matches the pattern, and the line says so.
    assert!(
        line(&catch_all).contains("the pass after it: DELETE: delivered")
            && line(&catch_all).contains(&format!(
                "its hidden name .static.log.hsm-deleting matches the pattern '{}/all/*/*'",
                host.root.display()
            )),
        "{text}"
    );
    for expected in [
        "minRetentionSecs 3600",
        "deleteUndelivered true",
        "host configuration",
        "version 7, files [app.json 7]",
        "2 file source(s)",
        "1 hidden file(s); the next pass puts back 1 of them and deletes nothing",
        "(was gone.log, source app): the next pass puts it back as gone.log",
        "survey: 4 file(s); checkpoints of source(s) [all, app]",
        "summary: 4 file(s): 0 would be deleted as delivered, 0 as undelivered, 4 kept in the \
         next pass, which puts back 1 journaled file(s) and deletes nothing; the pass after it, \
         on this survey: 2 as delivered, 0 as undelivered, 2 kept",
    ] {
        assert!(text.contains(expected), "no '{expected}' in:\n{text}");
    }
    assert!(!text.contains("not-a-real-token"), "{text}");

    // And the pass does what it said: it puts the hidden file back and deletes nothing.
    let report = run_pass(&host);
    assert!(
        report.deleted.is_empty() && report.expired.is_empty(),
        "{report:#?}"
    );
    assert!(delivered.exists() && !hidden.exists());
    assert!(host.root.join("app/gone.log").exists());
    // The pass after it deletes both delivered files, as the explanation said.
    let text = explain_with(Ok(host.policy()), &host.inputs(), SystemTime::now());
    assert!(
        text.contains("journal ") && text.contains("deleting.json: empty"),
        "{text}"
    );
    assert!(
        line_of(&text, &delivered).contains("read position app at 10: DELETE: delivered"),
        "{text}"
    );
    let report = run_pass(&host);
    let mut deleted: Vec<&Path> = report
        .deleted
        .iter()
        .map(|(_, path)| path.as_path())
        .collect();
    deleted.sort();
    let mut expected = vec![delivered.as_path(), catch_all.as_path()];
    expected.sort();
    assert_eq!(deleted, expected, "{report:#?}");
    assert!(!host.root.join("all/x/.static.log.hsm-deleting").exists());
    assert!(!host.state.join(JOURNAL_FILE).exists(), "{report:#?}");
}

/// The line of `--explain`'s output for `path`.
fn line_of(text: &str, path: &Path) -> String {
    text.lines()
        .find(|line| line.contains(&format!(" {}: size", path.display())))
        .unwrap_or_else(|| panic!("no line for {}:\n{text}", path.display()))
        .to_string()
}

/// One real deletion pass over the host, as the helper runs it.
fn run_pass(host: &Host) -> PassReport {
    let configuration =
        HostConfiguration::read_from(&host.host_configuration(), &host.inputs().owners).unwrap();
    let sources = topology_in(&host.state.join("config"))
        .unwrap()
        .file_sources();
    let survey = Survey::take(&sources, &host.policy().read_roots);
    Deleter::new(
        host.policy(),
        &host.root,
        &host.proc_root,
        host.state.join(JOURNAL_FILE),
    )
    .run(
        &sources,
        &policies_of(&configuration),
        &survey,
        SystemTime::now(),
        None,
    )
}

/// The explanation is the pass's own decision: a pass over the same host deletes exactly the
/// files the explanation says it would, and keeps the others for the same reasons.
#[test]
fn a_pass_does_what_explain_said() {
    let host = Host::new();
    let delivered = host.file(&host.root.join("app/old.log"), b"old\nlines\n", 2 * DAY);
    let young = host.file(
        &host.root.join("app/young.log"),
        b"young\n",
        Duration::from_secs(600),
    );
    let unread = host.file(&host.root.join("app/unread.log"), b"unread\n", 2 * DAY);
    let catch_all = host.file(&host.root.join("all/x/static.log"), b"static\n", 2 * DAY);
    host.checkpoints(&[
        ("app", &delivered, 10),
        ("app", &young, 6),
        ("all", &catch_all, 7),
    ]);
    let configuration =
        HostConfiguration::read_from(&host.host_configuration(), &host.inputs().owners).unwrap();
    let policies = policies_of(&configuration);
    let sources = topology_in(&host.state.join("config"))
        .unwrap()
        .file_sources();
    let survey = Survey::take(&sources, &host.policy().read_roots);
    let deleter = || {
        Deleter::new(
            host.policy(),
            &host.root,
            &host.proc_root,
            host.state.join(JOURNAL_FILE),
        )
    };
    let now = SystemTime::now();
    let explanation = deleter().explain(&sources, &policies, &survey, now);
    let report = deleter().run(&sources, &policies, &survey, now, None);

    let mut said_deleted: Vec<&Path> = Vec::new();
    for (file, outcome) in &explanation.files {
        match outcome {
            Ok(_) => said_deleted.push(&file.path),
            Err(kept) => assert!(
                report
                    .kept
                    .iter()
                    .any(|(_, path, why)| path == &file.path && why == kept),
                "{} kept as {kept:?} by explain, not by the pass: {report:#?}",
                file.path.display()
            ),
        }
    }
    let mut deleted: Vec<&Path> = report
        .deleted
        .iter()
        .map(|(_, path)| path.as_path())
        .collect();
    deleted.extend(report.expired.iter().map(|file| file.path.as_path()));
    said_deleted.sort();
    deleted.sort();
    assert_eq!(said_deleted, deleted);
    let mut expected = vec![delivered.as_path(), catch_all.as_path()];
    expected.sort();
    assert_eq!(deleted, expected);
    assert!(!delivered.exists() && young.exists() && unread.exists() && !catch_all.exists());
}

/// `--explain` with a mode that changes the host is refused before anything runs (exit 2): the
/// other modes are dispatched first, so `--explain --clear-view read` would clear the view.
#[test]
fn explain_with_another_mode_is_refused() {
    for other in [
        &["--write-unit-drop-ins"][..],
        &["--prepare-view", "read"],
        &["--clear-view", "read"],
    ] {
        let output = Command::new(env!("CARGO_BIN_EXE_hsm-linux-probe-logs"))
            .arg("--explain")
            .args(other)
            .arg("--policy")
            .arg("/nonexistent/logs-policy.json")
            .arg("--unit-folder")
            .arg("/nonexistent/units")
            .output()
            .unwrap();
        let stderr = String::from_utf8_lossy(&output.stderr);
        assert_eq!(output.status.code(), Some(2), "{other:?}: {output:?}");
        assert!(
            stderr.contains(&format!(
                "--explain only reads and cannot be combined with {}",
                other[0]
            )),
            "{stderr}"
        );
        assert!(output.stdout.is_empty(), "{output:?}");
    }
}

/// Without a good policy a pass does nothing; neither does --explain, which says so.
#[test]
fn explain_without_a_good_policy_says_nothing_is_deleted() {
    let host = Host::new();
    let file = host.file(&host.root.join("app/old.log"), b"old\n", 2 * DAY);
    let before = host.snapshot();
    let text = explain_with(
        Err("/etc/hsm-linux-probe/logs-policy.json does not parse".into()),
        &host.inputs(),
        SystemTime::now(),
    );
    assert!(
        text.contains("does not parse: a pass applies and deletes nothing"),
        "{text}"
    );
    assert!(!text.contains(&file.display().to_string()), "{text}");
    assert_eq!(host.snapshot(), before);
}

/// The binary, with the service's options: exit 0, the report on stdout, nothing changed. Root
/// only: the policy must be root's (as the service requires), and the writer scan reads every
/// process's descriptors.
#[test]
#[ignore = "needs root: a root-owned policy and the whole /proc; run with --include-ignored as root"]
fn the_binary_explains_on_stdout_and_changes_nothing() {
    if cfg!(feature = "insecure-test-sinks") {
        // That build refuses to run at all.
        return;
    }
    let host = Host::new();
    let delivered = host.file(&host.root.join("app/old.log"), b"old\nlines\n", 2 * DAY);
    host.checkpoints(&[("app", &delivered, 10)]);
    let policy = host.dir.join("logs-policy.json");
    fs::write(
        &policy,
        json!({
            "readRoots": [host.root],
            "deletionRoots": [host.root],
            "minRetentionSecs": 3600,
            "deleteUndelivered": true
        })
        .to_string(),
    )
    .unwrap();
    fs::set_permissions(&policy, fs::Permissions::from_mode(0o644)).unwrap();
    let before = host.snapshot();
    let output = Command::new(env!("CARGO_BIN_EXE_hsm-linux-probe-logs"))
        .arg("--policy")
        .arg(&policy)
        .arg("--host-configuration")
        .arg(host.host_configuration())
        .arg("--state-dir")
        .arg(&host.state)
        .arg("--vector")
        .arg("/nonexistent/vector")
        .arg("--explain")
        .output()
        .unwrap();
    let text = String::from_utf8_lossy(&output.stdout);
    assert!(output.status.success(), "{output:?}");
    // The real /var/log/hsm is the conventional root of the binary: outside it nothing goes.
    assert!(
        text.contains(&format!("app {}: size 10", delivered.display()))
            && text.contains("KEEP OutsideRoot"),
        "{text}"
    );
    assert_eq!(host.snapshot(), before, "{text}");
}
