//! The deletion rule (ADR-0026 point 12, amended 2026-12-07: the delivery-bound retention) on real
//! files, real `/proc` and real renames, with the read positions written the way Vector writes
//! them. Each condition is broken alone and must keep the file while it is younger than its
//! retention; with all of them holding the file goes after the quiet period; an undelivered file
//! goes after its retention, unless a guard keeps it. The real Vector writes the positions in
//! `bundled_vector.rs` (`a_delivered_file_is_deleted_and_nothing_else`).
//!
//! The tests on the real `/proc` need root: the writer check reads every process's
//! `/proc/<pid>/fd`, and a process whose descriptors are refused fails the scan, so as another user
//! every file would be kept and a test that expects a file kept would pass for the wrong reason.
//! They are `#[ignore]`d for a plain `cargo test` and run as root by the probe-linux CI job's root
//! step and by `build-deb.sh` (`--include-ignored` in its root container). The putting-back tests at
//! the end scan a `/proc` of their own process only ([`Host::any_user`]) and run as any user.

#![cfg(all(target_os = "linux", feature = "helper"))]

use std::fs::{self, File, OpenOptions};
use std::io::Write;
use std::os::unix::fs::{symlink, MetadataExt};
use std::path::{Path, PathBuf};
use std::process::{Child, Command};
use std::sync::atomic::{AtomicUsize, Ordering};
use std::thread;
use std::time::{Duration, Instant, SystemTime};

use hsm_linux_probe_logs::deletion::{
    AfterRename, Deleter, ExpiredFile, JournalEntry, Kept, PassReport, SourcePolicy, JOURNAL_FILE,
};
use hsm_linux_probe_logs::files::Survey;
use hsm_linux_probe_logs::fingerprint::{fingerprint_file, Fingerprint, FingerprintSettings};
use hsm_linux_probe_logs::policy::Policy;
use hsm_linux_probe_logs::topology::{FileSource, Topology};
use serde_json::{json, Value};

const LIMIT: u64 = 1024;
const DAY: Duration = Duration::from_secs(86_400);
const HOUR: Duration = Duration::from_secs(3_600);
/// The source's retention in most tests: the two-day-old files they use are kept when not
/// delivered.
const RETENTION: Duration = Duration::from_secs(30 * 86_400);

static NEXT: AtomicUsize = AtomicUsize::new(0);

/// A host in a temp folder: the conventional root, a folder outside it, Vector's data directory.
struct Host {
    dir: PathBuf,
    root: PathBuf,
    outside: PathBuf,
    data: PathBuf,
    config: Value,
    policies: Vec<SourcePolicy>,
    deletion_roots: Vec<PathBuf>,
    /// The policy's `minRetentionSecs` (the quiet period) and `deleteUndelivered`.
    quiet_secs: u64,
    delete_undelivered: bool,
    /// (source, checksum, position) Vector "wrote".
    positions: Vec<(String, u64, u64)>,
    /// Where the writer scan looks: `/proc`, or [`Host::any_user`]'s own.
    proc_root: PathBuf,
}

impl Host {
    fn new() -> Host {
        let dir = std::env::temp_dir().join(format!(
            "hsm-deletion-{}-{}",
            std::process::id(),
            NEXT.fetch_add(1, Ordering::SeqCst)
        ));
        let _ = fs::remove_dir_all(&dir);
        let (root, outside, data) = (dir.join("root"), dir.join("outside"), dir.join("data"));
        for folder in [&root.join("app"), &outside, &data] {
            fs::create_dir_all(folder).unwrap();
        }
        let config = json!({
            "data_dir": data,
            "sources": {
                "app": {
                    "type": "file",
                    "include": [format!("{}/app/*.log", root.display()), format!("{}/*.log", outside.display())],
                    "max_line_bytes": LIMIT
                }
            },
            "transforms": {
                "route_app": {"type": "route", "inputs": ["app"], "reroute_unmatched": false, "route": {"short": "true"}}
            },
            "sinks": {
                "class_short": {
                    "type": "http",
                    "inputs": ["route_app.short"],
                    "uri": "http://127.0.0.1:1/insert/jsonline",
                    "encoding": {"codec": "json"},
                    "acknowledgements": {"enabled": true},
                    "buffer": {"type": "memory", "max_events": 1000, "when_full": "block"},
                    "retry_strategy": {"type": "all"}
                }
            }
        });
        Host {
            deletion_roots: vec![dir.clone()],
            dir,
            root,
            outside,
            data,
            config,
            policies: vec![SourcePolicy {
                id: "app".into(),
                retention_secs: RETENTION.as_secs(),
                max_line_bytes: LIMIT,
                delete_outside_root: false,
            }],
            quiet_secs: HOUR.as_secs(),
            delete_undelivered: true,
            positions: Vec::new(),
            proc_root: PathBuf::from("/proc"),
        }
    }

    /// A host whose writer scan sees this test's own process only (a folder with one link,
    /// `<pid>` to `/proc/<pid>`), so the test runs as any user. Only for tests whose files no
    /// other process holds.
    fn any_user() -> Host {
        let mut host = Host::new();
        let proc_root = host.dir.join("proc");
        fs::create_dir_all(&proc_root).unwrap();
        let pid = std::process::id();
        symlink(format!("/proc/{pid}"), proc_root.join(pid.to_string())).unwrap();
        host.proc_root = proc_root;
        host
    }

    /// A log file, last changed `age` ago.
    fn file(&self, path: &Path, content: &[u8], age: Duration) -> PathBuf {
        fs::write(path, content).unwrap();
        age_file(path, age);
        path.to_path_buf()
    }

    fn app(&self, name: &str) -> PathBuf {
        self.root.join("app").join(name)
    }

    /// Vector has read `path` up to `position` in `source`.
    fn read_to(&mut self, source: &str, path: &Path, position: u64) {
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
        self.positions.push((source.into(), checksum, position));
    }

    /// Vector has read `path` to its end.
    fn delivered(&mut self, path: &Path) {
        let size = fs::metadata(path).unwrap().len();
        self.read_to("app", path, size);
    }

    fn write_checkpoints(&self) {
        let mut by_source: std::collections::BTreeMap<&str, Vec<Value>> = Default::default();
        for (source, checksum, position) in &self.positions {
            by_source.entry(source).or_default().push(json!({
                "fingerprint": {"first_lines_checksum": checksum},
                "position": position,
                "modified": "2026-12-05T00:00:00Z"
            }));
        }
        for (source, checkpoints) in by_source {
            let dir = self.data.join(source);
            fs::create_dir_all(&dir).unwrap();
            fs::write(
                dir.join("checkpoints.json"),
                json!({"version": "1", "checkpoints": checkpoints}).to_string(),
            )
            .unwrap();
        }
    }

    fn run_with(&mut self, hook: Option<AfterRename<'_>>) -> PassReport {
        self.run_full(&mut || {}, hook)
    }

    /// `between` runs after the survey and before the deletion pass.
    fn run_full(&mut self, between: &mut dyn FnMut(), hook: Option<AfterRename<'_>>) -> PassReport {
        self.write_checkpoints();
        let sources = self.sources();
        let survey = Survey::take(&sources, std::slice::from_ref(&self.dir));
        between();
        self.deleter()
            .run(&sources, &self.policies, &survey, SystemTime::now(), hook)
    }

    /// The deleter: `root` is the conventional root, and the policy's deletion roots are
    /// `deletion_roots` (the whole temp folder unless a test narrows it).
    fn deleter(&self) -> Deleter {
        let policy = Policy {
            deletion_roots: self.deletion_roots.clone(),
            min_retention_secs: self.quiet_secs,
            delete_undelivered: self.delete_undelivered,
            ..Policy::default()
        };
        Deleter::new(policy, &self.root, &self.proc_root, self.journal())
    }

    fn journal(&self) -> PathBuf {
        self.dir.join(JOURNAL_FILE)
    }

    fn sources(&self) -> Vec<FileSource> {
        let text = self.config.to_string();
        Topology::from_files([("app.json", text.as_str())])
            .unwrap()
            .file_sources()
    }

    /// The entries of the journal; none when there is no journal.
    fn journal_entries(&self) -> Vec<Value> {
        match fs::read(self.journal()) {
            Ok(bytes) => serde_json::from_slice(&bytes).unwrap(),
            Err(error) if error.kind() == std::io::ErrorKind::NotFound => Vec::new(),
            Err(error) => panic!("{error}"),
        }
    }

    /// A file left under `hidden` in `folder` by a delete that did not finish, and its journal
    /// entry, as a helper killed between the rename and the unlink leaves them.
    fn left_hidden(&self, folder: &Path, hidden: &str, original: &str, content: &[u8]) -> Value {
        let path = self.file(&folder.join(hidden), content, 2 * DAY);
        let metadata = fs::metadata(path).unwrap();
        json!({
            "folder": folder,
            "hidden": hidden,
            "original": original,
            "dev": metadata.dev(),
            "ino": metadata.ino()
        })
    }

    fn write_journal(&self, entries: &[Value]) {
        fs::write(self.journal(), serde_json::to_vec(entries).unwrap()).unwrap();
    }

    fn run(&mut self) -> PassReport {
        self.run_with(None)
    }
}

impl Drop for Host {
    fn drop(&mut self) {
        let _ = fs::remove_dir_all(&self.dir);
    }
}

/// Rewrite `path` in place with `content` of the same length, then put its modification time back
/// with `touch -d`, as a tool that preserves timestamps would: only the inode's change time
/// (ctime) shows the rewrite. Waits first so the change lands on a later tick of the kernel's
/// coarse timestamp clock than the last change.
fn rewrite_keeping_mtime(path: &Path, content: &[u8]) {
    let before = fs::metadata(path).unwrap();
    assert_eq!(before.len(), content.len() as u64, "same length");
    let modified = before
        .modified()
        .unwrap()
        .duration_since(SystemTime::UNIX_EPOCH)
        .unwrap();
    thread::sleep(Duration::from_millis(30));
    OpenOptions::new()
        .write(true)
        .open(path)
        .unwrap()
        .write_all(content)
        .unwrap();
    let stamp = format!("@{}.{:09}", modified.as_secs(), modified.subsec_nanos());
    let touched = Command::new("touch")
        .args(["-d", &stamp])
        .arg(path)
        .status()
        .unwrap();
    assert!(touched.success());
    let after = fs::metadata(path).unwrap();
    assert_eq!(after.modified().unwrap(), before.modified().unwrap());
    assert_eq!(after.len(), before.len());
    assert_ne!(
        (after.ctime(), after.ctime_nsec()),
        (before.ctime(), before.ctime_nsec())
    );
}

fn age_file(path: &Path, age: Duration) {
    let file = OpenOptions::new().append(true).open(path).unwrap();
    file.set_modified(SystemTime::now() - age).unwrap();
}

fn kept(report: &PassReport, path: &Path) -> Option<Kept> {
    report
        .kept
        .iter()
        .find(|(_, kept_path, _)| kept_path == path)
        .map(|(_, _, why)| why.clone())
}

fn deleted(report: &PassReport, path: &Path) -> bool {
    report.deleted.iter().any(|(_, deleted)| deleted == path)
}

/// The report of an undelivered file deleted after its retention.
fn expired<'r>(report: &'r PassReport, path: &Path) -> Option<&'r ExpiredFile> {
    report.expired.iter().find(|expired| expired.path == path)
}

/// A shell holding `path` open on descriptor 3, for writing (`>>`) or reading (`<`).
struct Holder(Child);

impl Holder {
    fn new(path: &Path, redirect: &str) -> Holder {
        let child = Command::new("sh")
            .arg("-c")
            .arg(format!("exec 3{redirect}\"$0\"; exec sleep 60"))
            .arg(path)
            .spawn()
            .unwrap();
        let fd = PathBuf::from(format!("/proc/{}/fd/3", child.id()));
        let deadline = Instant::now() + Duration::from_secs(10);
        // Between fork and exec the child still has the test process's descriptors, so fd 3 can
        // exist before the shell opens the file: wait for it to name the file.
        while fs::read_link(&fd).ok().as_deref() != Some(path) {
            assert!(
                Instant::now() < deadline,
                "the holder did not open the file"
            );
            thread::sleep(Duration::from_millis(10));
        }
        Holder(child)
    }
}

impl Drop for Holder {
    fn drop(&mut self) {
        let _ = self.0.kill();
        let _ = self.0.wait();
    }
}

#[test]
#[ignore = "needs root: the writer check scans every process's /proc/<pid>/fd; CI: the probe-linux job's root step"]
fn a_delivered_old_file_is_deleted() {
    let mut host = Host::new();
    let file = host.file(&host.app("old.log"), b"first\nsecond\n", 2 * DAY);
    host.delivered(&file);
    let report = host.run();
    assert!(deleted(&report, &file), "{report:#?}");
    assert!(!file.exists());
    // Nothing is left behind under a hidden name.
    let left: Vec<_> = fs::read_dir(host.root.join("app")).unwrap().collect();
    assert!(left.is_empty(), "{left:?}");
}

#[test]
#[ignore = "needs root: the writer check scans every process's /proc/<pid>/fd; CI: the probe-linux job's root step"]
fn condition_1_the_read_position_must_be_the_size_in_one_source() {
    let mut host = Host::new();
    let unread = host.file(&host.app("unread.log"), b"never read\n", 2 * DAY);
    let partly = host.file(&host.app("partly.log"), b"partly read\nrest\n", 2 * DAY);
    host.read_to("app", &partly, 12);
    let twice = host.file(&host.app("twice.log"), b"read twice\n", 2 * DAY);
    host.delivered(&twice);
    host.read_to("other", &twice, 11);
    let elsewhere = host.file(&host.app("elsewhere.log"), b"read elsewhere\n", 2 * DAY);
    host.read_to("other", &elsewhere, 15);
    let report = host.run();
    assert_eq!(kept(&report, &unread), Some(Kept::NoReadPosition));
    assert_eq!(
        kept(&report, &partly),
        Some(Kept::NotFullyRead {
            position: 12,
            size: 17
        })
    );
    assert_eq!(kept(&report, &twice), Some(Kept::ReadInSeveralSources));
    assert_eq!(kept(&report, &elsewhere), Some(Kept::ReadInSeveralSources));
    assert!(report.deleted.is_empty());
    for file in [unread, partly, twice, elsewhere] {
        assert!(file.exists());
    }
}

/// Codex: a fingerprint two files share is never taken as delivered, even when the position
/// equals the size of one of them.
#[test]
#[ignore = "needs root: the writer check scans every process's /proc/<pid>/fd; CI: the probe-linux job's root step"]
fn condition_2_a_repeated_fingerprint_is_never_delivered() {
    let mut host = Host::new();
    let a = host.file(&host.app("a.log"), b"same banner\nA\n", 2 * DAY);
    let b = host.file(&host.app("b.log"), b"same banner\nBB\n", 2 * DAY);
    host.delivered(&a);
    let report = host.run();
    assert_eq!(kept(&report, &a), Some(Kept::RepeatedFirstLine));
    assert_eq!(kept(&report, &b), Some(Kept::RepeatedFirstLine));
    assert!(a.exists() && b.exists());
}

/// Condition 3 is the quiet period: a delivered file changed within it stays, one quiet for
/// longer goes long before the retention (30 days here).
#[test]
#[ignore = "needs root: the writer check scans every process's /proc/<pid>/fd; CI: the probe-linux job's root step"]
fn condition_3_a_delivered_file_goes_after_the_quiet_period_not_the_retention() {
    let mut host = Host::new();
    let file = host.file(
        &host.app("young.log"),
        b"young\n",
        HOUR - Duration::from_secs(60),
    );
    host.delivered(&file);
    let quiet = host.file(&host.app("quiet.log"), b"quiet\n", 2 * HOUR);
    host.delivered(&quiet);
    let future = host.file(&host.app("future.log"), b"future\n", Duration::ZERO);
    OpenOptions::new()
        .append(true)
        .open(&future)
        .unwrap()
        .set_modified(SystemTime::now() + DAY)
        .unwrap();
    host.delivered(&future);
    let report = host.run();
    assert_eq!(kept(&report, &file), Some(Kept::ChangedRecently));
    assert_eq!(kept(&report, &future), Some(Kept::ChangedRecently));
    assert!(deleted(&report, &quiet), "{report:#?}");
    assert!(report.expired.is_empty(), "{report:#?}");
}

#[test]
#[ignore = "needs root: the writer check scans every process's /proc/<pid>/fd; CI: the probe-linux job's root step"]
fn condition_4_a_writer_keeps_the_file_and_a_reader_does_not() {
    let mut host = Host::new();
    let written = host.file(&host.app("written.log"), b"held for writing\n", 2 * DAY);
    host.delivered(&written);
    let read = host.file(&host.app("read.log"), b"held for reading\n", 2 * DAY);
    host.delivered(&read);
    let _writer = Holder::new(&written, ">>");
    let _reader = Holder::new(&read, "<");
    age_file(&written, 2 * DAY);
    let report = host.run();
    assert_eq!(kept(&report, &written), Some(Kept::OpenForWriting));
    assert!(written.exists());
    assert!(deleted(&report, &read), "{report:#?}");
}

#[test]
#[ignore = "needs root: the writer check scans every process's /proc/<pid>/fd; CI: the probe-linux job's root step"]
fn condition_5_a_sink_that_acknowledges_early_blocks_deletion() {
    let mut host = Host::new();
    host.config["sinks"]["class_short"]["buffer"] = json!({"type": "disk", "max_size": 268435488});
    let file = host.file(&host.app("old.log"), b"old\n", 2 * DAY);
    host.delivered(&file);
    let report = host.run();
    assert!(
        matches!(kept(&report, &file), Some(Kept::DeletionBlocked { .. })),
        "{report:#?}"
    );
    assert!(file.exists());
}

#[test]
#[ignore = "needs root: the writer check scans every process's /proc/<pid>/fd; CI: the probe-linux job's root step"]
fn condition_6_a_line_as_long_as_the_limit_keeps_the_file() {
    let mut host = Host::new();
    let mut content = b"short first line\n".to_vec();
    content.extend(vec![b'x'; LIMIT as usize]);
    content.push(b'\n');
    let long = host.file(&host.app("long.log"), &content, 2 * DAY);
    host.delivered(&long);
    let mut content = b"short first line too\n".to_vec();
    content.extend(vec![b'x'; LIMIT as usize - 1]);
    content.push(b'\n');
    let fits = host.file(&host.app("fits.log"), &content, 2 * DAY);
    host.delivered(&fits);
    let report = host.run();
    assert_eq!(kept(&report, &long), Some(Kept::LineTooLong));
    assert!(long.exists());
    assert!(deleted(&report, &fits), "{report:#?}");
}

#[test]
#[ignore = "needs root: the writer check scans every process's /proc/<pid>/fd; CI: the probe-linux job's root step"]
fn outside_the_root_only_when_the_source_says_so() {
    let mut host = Host::new();
    let file = host.file(&host.outside.join("app.log"), b"outside\n", 2 * DAY);
    host.delivered(&file);
    assert_eq!(kept(&host.run(), &file), Some(Kept::OutsideRoot));
    assert!(file.exists());
    // The source's consent is not enough outside the policy's deletion roots.
    host.policies[0].delete_outside_root = true;
    host.deletion_roots = vec![host.root.clone()];
    assert_eq!(kept(&host.run(), &file), Some(Kept::OutsideRoot));
    host.deletion_roots = vec![host.root.clone(), host.outside.clone()];
    assert!(deleted(&host.run(), &file));
}

/// The quiet period is the policy's `minRetentionSecs`, whatever the source's retention; a
/// retention below it is raised to it for an undelivered file.
#[test]
#[ignore = "needs root: the writer check scans every process's /proc/<pid>/fd; CI: the probe-linux job's root step"]
fn the_policy_minimum_is_the_quiet_period_and_the_floor_of_the_retention() {
    let mut host = Host::new();
    host.quiet_secs = DAY.as_secs();
    let delivered = host.file(&host.app("delivered.log"), b"twelve hours\n", 12 * HOUR);
    host.delivered(&delivered);
    let undelivered = host.file(&host.app("undelivered.log"), b"never read\n", 12 * HOUR);
    host.policies[0].retention_secs = 60;
    let report = host.run();
    assert_eq!(kept(&report, &delivered), Some(Kept::ChangedRecently));
    assert_eq!(kept(&report, &undelivered), Some(Kept::NoReadPosition));
    assert!(delivered.exists() && undelivered.exists());
    host.quiet_secs = 6 * HOUR.as_secs();
    let report = host.run();
    assert!(deleted(&report, &delivered), "{report:#?}");
    assert!(expired(&report, &undelivered).is_some(), "{report:#?}");
}

/// Case 3 of the delivery-bound retention: every file that is not delivered, for each reason the
/// agent can tell, goes once it has not changed for longer than its retention, and the report
/// says which, how big, how old and why. Younger than the retention it stays.
#[test]
#[ignore = "needs root: the writer check scans every process's /proc/<pid>/fd; CI: the probe-linux job's root step"]
fn an_undelivered_file_goes_after_its_retention_with_why() {
    let mut host = Host::new();
    let old = RETENTION + DAY;
    let unread = host.file(&host.app("unread.log"), b"never read\n", old);
    let partly = host.file(&host.app("partly.log"), b"partly read\nrest\n", old);
    host.read_to("app", &partly, 12);
    let a = host.file(&host.app("a.log"), b"same banner\nA\n", old);
    let b = host.file(&host.app("b.log"), b"same banner\nBB\n", old);
    host.delivered(&a);
    let mut content = b"short first line\n".to_vec();
    content.extend(vec![b'x'; LIMIT as usize]);
    content.push(b'\n');
    let long = host.file(&host.app("long.log"), &content, old);
    host.delivered(&long);
    let young = host.file(&host.app("young.log"), b"never read, young\n", 2 * DAY);
    let report = host.run();
    let why = |path: &Path| {
        expired(&report, path)
            .unwrap_or_else(|| panic!("{} not deleted: {report:#?}", path.display()))
            .why
            .clone()
    };
    assert!(why(&unread).contains("no read position"));
    assert!(why(&partly).contains("5 of its 17 bytes not acknowledged"));
    assert!(why(&a).contains("same fingerprint") && why(&b).contains("same fingerprint"));
    assert!(why(&long).contains("max_line_bytes"));
    let entry = expired(&report, &partly).unwrap();
    assert_eq!(
        (entry.source.as_str(), entry.size, entry.retention_secs),
        ("app", 17, RETENTION.as_secs())
    );
    assert!(entry.age_secs >= old.as_secs() - 60, "{entry:?}");
    assert!(entry.describe().contains("partly.log"));
    assert!(report.deleted.is_empty(), "none of them was delivered");
    for file in [&unread, &partly, &a, &b, &long] {
        assert!(!file.exists(), "{}", file.display());
    }
    assert_eq!(kept(&report, &young), Some(Kept::NoReadPosition));
    assert!(young.exists());
    // Nothing is left under a hidden name, and the journal is empty.
    let left: Vec<_> = fs::read_dir(host.root.join("app"))
        .unwrap()
        .map(|entry| entry.unwrap().file_name())
        .collect();
    assert_eq!(left, vec![std::ffi::OsString::from("young.log")]);
    assert!(!host.journal().exists());
}

/// Case 3 relaxes "delivered" only: a writer, a file outside the deletion roots, a hard link and
/// the policy's switch still keep an undelivered file past its retention.
#[test]
#[ignore = "needs root: the writer check scans every process's /proc/<pid>/fd; CI: the probe-linux job's root step"]
fn an_undelivered_file_keeps_every_other_guard() {
    let mut host = Host::new();
    let old = RETENTION + DAY;
    let written = host.file(&host.app("written.log"), b"held for writing\n", old);
    let _writer = Holder::new(&written, ">>");
    age_file(&written, old);
    let outside = host.file(&host.outside.join("app.log"), b"outside\n", old);
    let hard = host.file(&host.app("hard.log"), b"two names\n", old);
    fs::hard_link(&hard, host.dir.join("second-name")).unwrap();
    let report = host.run();
    assert_eq!(kept(&report, &written), Some(Kept::OpenForWriting));
    assert_eq!(kept(&report, &outside), Some(Kept::OutsideRoot));
    assert_eq!(kept(&report, &hard), Some(Kept::HardLinked));
    assert!(report.expired.is_empty(), "{report:#?}");
    assert!(written.exists() && outside.exists() && hard.exists());
    // The switch off: kept for its reason, whatever its age.
    let unread = host.file(&host.app("unread.log"), b"never read\n", old);
    host.delete_undelivered = false;
    let report = host.run();
    assert_eq!(kept(&report, &unread), Some(Kept::NoReadPosition));
    assert!(report.expired.is_empty(), "{report:#?}");
    assert!(unread.exists());
    host.delete_undelivered = true;
    assert!(expired(&host.run(), &unread).is_some());
}

/// An undelivered file goes by the same safe delete as a delivered one: a line appended between
/// the rename and the unlink puts it back, whole, and the journal forgets it.
#[test]
#[ignore = "needs root: the writer check scans every process's /proc/<pid>/fd; CI: the probe-linux job's root step"]
fn an_undelivered_file_changed_during_the_delete_goes_back() {
    let mut host = Host::new();
    let file = host.file(&host.app("late.log"), b"never read\n", RETENTION + DAY);
    let mut hook = |_: &Path, hidden: &Path| {
        let mut out = OpenOptions::new().append(true).open(hidden).unwrap();
        out.write_all(b"late line\n").unwrap();
    };
    let report = host.run_with(Some(&mut hook));
    assert_eq!(kept(&report, &file), Some(Kept::ChangedDuringDelete));
    assert!(report.expired.is_empty(), "{report:#?}");
    assert_eq!(fs::read(&file).unwrap(), b"never read\nlate line\n");
    assert!(!host.journal().exists());
}

/// The folder is swapped for a link to another folder between the rename and the unlink (F6 of
/// the security review): the helper works in the folder it opened, so a file of the same hidden
/// name in the other folder is never touched, and the journal is empty afterwards.
#[test]
#[ignore = "needs root: the writer check scans every process's /proc/<pid>/fd; CI: the probe-linux job's root step"]
fn a_folder_swapped_for_a_link_during_the_delete_sends_nothing_elsewhere() {
    let mut host = Host::new();
    let file = host.file(&host.app("old.log"), b"first\nsecond\n", 2 * DAY);
    host.delivered(&file);
    let app = host.root.join("app");
    let moved = host.root.join("app-moved");
    let elsewhere = host.dir.join("elsewhere");
    fs::create_dir_all(&elsewhere).unwrap();
    let decoy = elsewhere.join(".old.log.hsm-deleting");
    let mut hook = |_: &Path, hidden: &Path| {
        assert!(hidden.exists());
        fs::rename(&app, &moved).unwrap();
        symlink(&elsewhere, &app).unwrap();
        fs::write(&decoy, b"not a log of the source\n").unwrap();
        // The journal names the hidden file while it is hidden.
        let journal: Vec<JournalEntry> =
            serde_json::from_slice(&fs::read(host_journal(&app)).unwrap()).unwrap();
        assert_eq!(journal.len(), 1);
    };
    let report = host.run_with(Some(&mut hook));
    assert!(deleted(&report, &file), "{report:#?}");
    assert_eq!(fs::read(&decoy).unwrap(), b"not a log of the source\n");
    assert!(!moved.join("old.log").exists() && !moved.join(".old.log.hsm-deleting").exists());
    assert!(!host.journal().exists());
}

/// The journal of a host in the temp folder of `app` (`<dir>/root/app`).
fn host_journal(app: &Path) -> PathBuf {
    app.parent().unwrap().parent().unwrap().join(JOURNAL_FILE)
}

/// A folder that is a link is never surveyed (Vector's view does not follow it) and never
/// deleted in.
#[test]
#[ignore = "needs root: the writer check scans every process's /proc/<pid>/fd; CI: the probe-linux job's root step"]
fn a_folder_that_is_a_link_is_never_deleted_in() {
    let mut host = Host::new();
    let real = host.dir.join("real");
    fs::create_dir_all(&real).unwrap();
    symlink(&real, host.root.join("linked")).unwrap();
    host.config["sources"]["app"]["include"] =
        json!([format!("{}/linked/*.log", host.root.display())]);
    let file = host.file(
        &host.root.join("linked/old.log"),
        b"via a linked folder\n",
        2 * DAY,
    );
    host.delivered(&file);
    let report = host.run();
    assert_eq!(kept(&report, &file), None, "{report:#?}");
    assert!(report.deleted.is_empty(), "{report:#?}");
    assert!(real.join("old.log").exists());
}

#[test]
#[ignore = "needs root: the writer check scans every process's /proc/<pid>/fd; CI: the probe-linux job's root step"]
fn links_are_never_deleted() {
    let mut host = Host::new();
    let target = host.file(&host.dir.join("target.txt"), b"via a link\n", 2 * DAY);
    let link = host.app("link.log");
    symlink(&target, &link).unwrap();
    host.delivered(&link);
    let hard = host.file(&host.app("hard.log"), b"two names\n", 2 * DAY);
    fs::hard_link(&hard, host.dir.join("second-name")).unwrap();
    host.delivered(&hard);
    let report = host.run();
    // A link is not even surveyed: Vector's view does not follow it.
    assert_eq!(kept(&report, &link), None, "{report:#?}");
    assert_eq!(kept(&report, &hard), Some(Kept::HardLinked));
    assert!(target.exists() && hard.exists());
}

/// Field test 2026-12-07 (agent 0.18.0): a source whose last pattern part is a bare `*`
/// (`/var/log/hsm/*/*/*`) matches every name in its folders, the hidden names of the delete too.
/// Owner decision 2026-12-07 (ADR-0026 point 12): the delete then uses `.<name>.hsm-deleting`
/// all the same — Vector knows a file by its fingerprint, so the renamed file is not read again
/// (`tests/vector_host.rs` pins that on the bundled Vector). Only when all eight hidden names are
/// taken is the file kept, as an error.
#[test]
fn a_pattern_that_matches_every_hidden_name_still_deletes_the_file() {
    let mut host = Host::any_user();
    host.config["sources"]["app"]["include"] = json!([format!("{}/*/*", host.root.display())]);
    let file = host.file(&host.app("static.log"), b"static\nlines\n", 2 * DAY);
    host.delivered(&file);
    let report = host.run();
    assert!(deleted(&report, &file), "{report:#?}");
    assert!(!file.exists());
    let left: Vec<_> = fs::read_dir(host.root.join("app")).unwrap().collect();
    assert!(left.is_empty(), "{left:?}");
    assert!(host.journal_entries().is_empty());
    let states = hsm_linux_probe_logs::report::source_states(
        None,
        true,
        &host.sources(),
        &host.policies,
        &Survey::default(),
        Some(&report),
    );
    assert_ne!(
        states["app"].state,
        Some(hsm_linux_probe_logs::status::SourceState::DeletionOff),
        "{:?}",
        states["app"]
    );

    // Every hidden name taken: the file is kept, as an error, and no other file is replaced.
    let full = host.file(&host.app("full.log"), b"full\n", 2 * DAY);
    host.delivered(&full);
    let mut taken = vec![".full.log.hsm-deleting".to_string()];
    taken.extend((1..8).map(|n| format!(".full.log.hsm-deleting-{n}")));
    for name in &taken {
        fs::write(host.app(name), name.as_bytes()).unwrap();
    }
    let report = host.run();
    match kept(&report, &full) {
        Some(Kept::Error { message }) => {
            assert!(message.contains("every hidden name"), "{message}")
        }
        other => panic!("{other:?}: {report:#?}"),
    }
    assert!(full.exists());
    for name in &taken {
        assert_eq!(fs::read(host.app(name)).unwrap(), name.as_bytes());
    }
    assert!(host.journal_entries().is_empty());
}

/// The fingerprint keeps a renamed file from being read again only within a source: Vector keeps
/// read positions per source. Source `app` reads `app/static.log`; source `b` reads every name in
/// `app/` but excludes that file. A hidden name `b` finds would let it ship what its exclude
/// leaves out, should the hidden file stay (a crash between the rename and the unlink): such a
/// name is never used. With no other, the file is kept, and the reason names `b`.
#[test]
fn a_hidden_name_another_source_reads_is_never_used() {
    let mut host = Host::any_user();
    let app = host.root.join("app");
    host.config["sources"]["b"] = json!({
        "type": "file",
        "include": [format!("{}/*", app.display())],
        "exclude": [format!("{}/static.log", app.display())],
        "max_line_bytes": LIMIT
    });
    host.config["transforms"]["route_app"]["inputs"] = json!(["app", "b"]);
    host.policies.push(SourcePolicy {
        id: "b".into(),
        ..host.policies[0].clone()
    });
    let file = host.file(&host.app("static.log"), b"static\nlines\n", 2 * DAY);
    host.delivered(&file);
    let report = host.run();
    let why = format!("{:?}", kept(&report, &file));
    assert!(
        why.contains("HiddenNameReadByOtherSource") && why.contains("\"b\""),
        "{why}: {report:#?}"
    );
    assert!(file.exists() && !deleted(&report, &file));
    let left: Vec<_> = fs::read_dir(&app)
        .unwrap()
        .map(|entry| entry.unwrap().file_name())
        .collect();
    assert_eq!(left, vec![std::ffi::OsString::from("static.log")]);
    assert!(host.journal_entries().is_empty());
    let states = hsm_linux_probe_logs::report::source_states(
        None,
        true,
        &host.sources(),
        &host.policies,
        &Survey::default(),
        Some(&report),
    );
    let state = &states["app"];
    assert_eq!(
        state.state,
        Some(hsm_linux_probe_logs::status::SourceState::DeletionOff),
        "{state:?}"
    );
    let detail = state.detail.as_deref().unwrap_or_default();
    assert!(
        detail.contains(&file.display().to_string()) && detail.contains("'b'"),
        "{detail}"
    );
    // The first remedy is an exclude the operator can enter in HSM: a mask relative to b's own
    // folder (HSM refuses an absolute mask, and a part that starts with '.' and has a wildcard)
    // that ends in `*.hsm-deleting*` and points at the file's folder. The helper does not know
    // b's folder in HSM, so it names the file's folder and not an absolute mask.
    for expected in [
        "add to the exclude of source 'b' a mask that ends in *.hsm-deleting*".to_string(),
        format!("points at the file's folder '{}'", app.display()),
        "relative to that source's own folder".to_string(),
        "the exclude only drops the hidden names".to_string(),
        "narrow its include".to_string(),
    ] {
        assert!(detail.contains(&expected), "no '{expected}' in: {detail}");
    }
    assert!(
        !detail.contains(&format!("'{}/*.hsm-deleting*'", app.display())),
        "{detail}"
    );
    // What HSM composes from b's folder (here `app`) and the mask `*.hsm-deleting*`
    // (`Under(folder, mask)`): the helper's schema takes it.
    let exclude = format!("{}/*.hsm-deleting*", app.display());
    let policy = Policy {
        sink_hosts: vec!["logs.example.com".into()],
        read_roots: vec![host.dir.clone()],
        ..Policy::default()
    };
    let b_spec = |extra: String| {
        json!({
            "sources": {
                "b": {
                    "type": "file",
                    "include": [format!("{}/*", app.display())],
                    "exclude": [format!("{}/static.log", app.display()), extra],
                    "maxLineBytes": LIMIT,
                    "retentionSecs": RETENTION.as_secs()
                }
            },
            "sinks": {
                "s": {
                    "type": "http",
                    "inputs": ["b"],
                    "uri": "https://logs.example.com/insert/jsonline",
                    "auth": {"strategy": "basic", "user": "SECRET[store.u]", "password": "SECRET[store.p]"}
                }
            }
        })
    };
    let refused = format!("{}/.*.hsm-deleting*", app.display());
    let error = hsm_linux_probe_logs::schema::render(&b_spec(refused), &policy).unwrap_err();
    assert!(error.contains("may not have a wildcard"), "{error}");
    hsm_linux_probe_logs::schema::render(&b_spec(exclude.clone()), &policy)
        .unwrap_or_else(|error| panic!("{exclude}: {error}"));
    // With the printed exclude in b's configuration, the file goes.
    host.config["sources"]["b"]["exclude"]
        .as_array_mut()
        .unwrap()
        .push(json!(exclude));
    let report = host.run();
    assert!(deleted(&report, &file), "{report:#?}");
    assert!(!file.exists());
    assert!(host.journal_entries().is_empty());
}

/// A source that would find a hidden name only if `*` crossed `/` does not read it: Vector walks
/// a glob one component at a time. The conventional `<root>/*/*` next to a source of `<root>/*`
/// (files directly in the root) leaves the files below to the first: they are deleted.
#[test]
fn a_source_that_finds_a_hidden_name_only_across_folders_does_not_stop_the_delete() {
    let mut host = Host::any_user();
    host.config["sources"]["app"]["include"] = json!([format!("{}/*/*", host.root.display())]);
    host.config["sources"]["b"] = json!({
        "type": "file",
        "include": [format!("{}/*", host.root.display())],
        "max_line_bytes": LIMIT
    });
    host.config["transforms"]["route_app"]["inputs"] = json!(["app", "b"]);
    host.policies.push(SourcePolicy {
        id: "b".into(),
        ..host.policies[0].clone()
    });
    let file = host.file(&host.app("static.log"), b"static\nlines\n", 2 * DAY);
    host.delivered(&file);
    let report = host.run();
    assert!(deleted(&report, &file), "{report:#?}");
    assert!(!file.exists());
    let left: Vec<_> = fs::read_dir(host.root.join("app")).unwrap().collect();
    assert!(left.is_empty(), "{left:?}");
    assert!(host.journal_entries().is_empty());
}

#[test]
#[ignore = "needs root: the writer check scans every process's /proc/<pid>/fd; CI: the probe-linux job's root step"]
fn without_a_policy_or_with_a_different_line_limit_nothing_goes() {
    let mut host = Host::new();
    let file = host.file(&host.app("old.log"), b"old\n", 2 * DAY);
    host.delivered(&file);
    host.policies[0].max_line_bytes = LIMIT * 2;
    assert_eq!(kept(&host.run(), &file), Some(Kept::LineLimitMismatch));
    host.policies.clear();
    assert_eq!(kept(&host.run(), &file), Some(Kept::NoPolicy));
    assert!(file.exists());
}

#[test]
#[ignore = "needs root: the writer check scans every process's /proc/<pid>/fd; CI: the probe-linux job's root step"]
fn a_doubt_of_the_survey_keeps_everything() {
    let mut host = Host::new();
    let file = host.file(&host.app("old.log"), b"old\n", 2 * DAY);
    host.delivered(&file);
    host.write_checkpoints();
    // A checkpoint file of another source that cannot be read: its positions are unknown.
    let broken = host.data.join("broken");
    fs::create_dir_all(&broken).unwrap();
    fs::write(broken.join("checkpoints.json"), b"{not json").unwrap();
    let text = host.config.to_string();
    let topology = Topology::from_files([("app.json", text.as_str())]).unwrap();
    let sources = topology.file_sources();
    let survey = Survey::take(&sources, std::slice::from_ref(&host.dir));
    let report = host
        .deleter()
        .run(&sources, &host.policies, &survey, SystemTime::now(), None);
    assert_eq!(kept(&report, &file), Some(Kept::SurveyIncomplete));
    assert!(!report.doubts.is_empty());
    assert!(file.exists());
}

/// A writer that opens the file between the first writer scan and the delete: the file is put
/// back under its name, whole.
#[test]
#[ignore = "needs root: the writer check scans every process's /proc/<pid>/fd; CI: the probe-linux job's root step"]
fn a_writer_that_opens_the_file_during_the_check_keeps_it() {
    let mut host = Host::new();
    let file = host.file(&host.app("reopened.log"), b"first\n", 2 * DAY);
    host.delivered(&file);
    let mut holder = None;
    let mut hook = |_: &Path, hidden: &Path| holder = Some(Holder::new(hidden, ">>"));
    let report = host.run_with(Some(&mut hook));
    drop(holder);
    assert_eq!(
        kept(&report, &file),
        Some(Kept::ChangedDuringDelete),
        "{report:#?}"
    );
    assert_eq!(fs::read(&file).unwrap(), b"first\n");
}

/// A writer that appended a line during the check: put back, the line kept.
#[test]
#[ignore = "needs root: the writer check scans every process's /proc/<pid>/fd; CI: the probe-linux job's root step"]
fn a_line_written_during_the_check_keeps_the_file() {
    let mut host = Host::new();
    let file = host.file(&host.app("appended.log"), b"first\n", 2 * DAY);
    host.delivered(&file);
    let mut hook = |_: &Path, hidden: &Path| {
        let mut out = OpenOptions::new().append(true).open(hidden).unwrap();
        out.write_all(b"late line\n").unwrap();
    };
    let report = host.run_with(Some(&mut hook));
    assert_eq!(kept(&report, &file), Some(Kept::ChangedDuringDelete));
    assert_eq!(fs::read(&file).unwrap(), b"first\nlate line\n");
}

/// The re-check after the rename compares size and change time each on its own: a line appended
/// with the change time put back, and a rewrite in place of the same length, both keep the file.
#[test]
#[ignore = "needs root: the writer check scans every process's /proc/<pid>/fd; CI: the probe-linux job's root step"]
fn the_re_check_compares_size_and_change_time_separately() {
    let mut host = Host::new();
    let appended = host.file(&host.app("same-time.log"), b"first\n", 2 * DAY);
    let rewritten = host.file(&host.app("same-size.log"), b"second\n", 2 * DAY);
    host.delivered(&appended);
    host.delivered(&rewritten);
    let mut hook = |original: &Path, hidden: &Path| {
        let modified = fs::metadata(hidden).unwrap().modified().unwrap();
        if original.ends_with("same-time.log") {
            let mut out = OpenOptions::new().append(true).open(hidden).unwrap();
            out.write_all(b"late line\n").unwrap();
            out.set_modified(modified).unwrap();
        } else {
            let out = OpenOptions::new().write(true).open(hidden).unwrap();
            out.set_modified(modified + Duration::from_secs(1)).unwrap();
        }
    };
    let report = host.run_with(Some(&mut hook));
    assert_eq!(
        kept(&report, &appended),
        Some(Kept::ChangedDuringDelete),
        "{report:#?}"
    );
    assert_eq!(
        kept(&report, &rewritten),
        Some(Kept::ChangedDuringDelete),
        "{report:#?}"
    );
    assert!(appended.exists() && rewritten.exists());
}

/// A rewrite in place to the same length with the modification time put back (`touch -d`) shows
/// only in ctime: since the survey (checked before the rename), and after the rename (checked
/// against the ctime the rename itself left). The age is never taken from ctime: both files are
/// as old as their modification time says.
#[test]
#[ignore = "needs root: the writer check scans every process's /proc/<pid>/fd; CI: the probe-linux job's root step"]
fn a_rewrite_in_place_with_the_modification_time_put_back_keeps_the_file() {
    let mut host = Host::new();
    let before = host.file(&host.app("before.log"), b"header\nold body\n", 2 * DAY);
    let during = host.file(&host.app("during.log"), b"banner\nold body\n", 2 * DAY);
    host.delivered(&before);
    host.delivered(&during);
    let before_path = before.clone();
    let mut between = || rewrite_keeping_mtime(&before_path, b"header\nnew body\n");
    let mut hook = |original: &Path, hidden: &Path| {
        if original.ends_with("during.log") {
            rewrite_keeping_mtime(hidden, b"banner\nnew body\n");
        }
    };
    let report = host.run_full(&mut between, Some(&mut hook));
    assert_eq!(
        kept(&report, &before),
        Some(Kept::ChangedDuringDelete),
        "{report:#?}"
    );
    assert_eq!(
        kept(&report, &during),
        Some(Kept::ChangedDuringDelete),
        "{report:#?}"
    );
    assert_eq!(fs::read(&before).unwrap(), b"header\nnew body\n");
    assert_eq!(fs::read(&during).unwrap(), b"banner\nnew body\n");

    // Untouched, the same two files go: a fresh ctime alone (the rename's, a chmod's) does not
    // make a file young.
    let mut host = Host::new();
    let old = host.file(&host.app("old.log"), b"header\nbody\n", 2 * DAY);
    host.delivered(&old);
    let report = host.run();
    assert!(deleted(&report, &old), "{report:#?}");
}

/// Another file put in place of the hidden one, of the same size and change time, is not the
/// file that was checked: nothing is unlinked, and that other file is left where it was put (as
/// at a restart: a hidden name that is no longer the hidden file is not touched).
#[test]
#[ignore = "needs root: the writer check scans every process's /proc/<pid>/fd; CI: the probe-linux job's root step"]
fn the_re_check_compares_the_inode() {
    let mut host = Host::new();
    let file = host.file(&host.app("replaced.log"), b"checked\n", 2 * DAY);
    host.delivered(&file);
    let mut hook = |_: &Path, hidden: &Path| {
        let modified = fs::metadata(hidden).unwrap().modified().unwrap();
        let twin = hidden.with_file_name("twin.tmp");
        fs::write(&twin, b"another\n").unwrap();
        File::options()
            .write(true)
            .open(&twin)
            .unwrap()
            .set_modified(modified)
            .unwrap();
        fs::rename(&twin, hidden).unwrap();
    };
    let report = host.run_with(Some(&mut hook));
    assert_eq!(
        kept(&report, &file),
        Some(Kept::ChangedDuringDelete),
        "{report:#?}"
    );
    assert_eq!(
        fs::read(host.app(".replaced.log.hsm-deleting")).unwrap(),
        b"another\n"
    );
    assert!(!file.exists());
    assert!(
        report
            .notes
            .iter()
            .any(|note| note.contains("not the file")),
        "{report:#?}"
    );
    assert!(host.journal_entries().is_empty());
}

/// A writer that opens the old path after the rename creates a new file: the old one goes, the
/// new one is untouched.
#[test]
#[ignore = "needs root: the writer check scans every process's /proc/<pid>/fd; CI: the probe-linux job's root step"]
fn a_writer_reopening_the_path_after_the_rename_gets_a_new_file() {
    let mut host = Host::new();
    let file = host.file(&host.app("rotated.log"), b"old content\n", 2 * DAY);
    host.delivered(&file);
    let mut hook = |original: &Path, _: &Path| {
        File::create(original)
            .unwrap()
            .write_all(b"new content\n")
            .unwrap();
    };
    let report = host.run_with(Some(&mut hook));
    assert!(deleted(&report, &file), "{report:#?}");
    assert_eq!(fs::read(&file).unwrap(), b"new content\n");
}

/// Both at once: the old file is held and its name is taken by a new file. It cannot go back under
/// its name, so it goes back under a free name its source reads, whole, and the journal is empty.
/// (No such name: `a_file_no_name_of_its_source_can_take_stays_hidden_journaled_and_reported`.)
#[test]
#[ignore = "needs root: the writer check scans every process's /proc/<pid>/fd; CI: the probe-linux job's root step"]
fn a_held_file_whose_name_was_taken_goes_back_under_another_name() {
    let mut host = Host::new();
    let file = host.file(
        &host.app("both.log"),
        b"old content
",
        2 * DAY,
    );
    host.delivered(&file);
    let mut holder = None;
    let mut hook = |original: &Path, hidden: &Path| {
        File::create(original)
            .unwrap()
            .write_all(
                b"new content
",
            )
            .unwrap();
        holder = Some(Holder::new(hidden, ">>"));
    };
    let report = host.run_with(Some(&mut hook));
    drop(holder);
    assert_eq!(
        kept(&report, &file),
        Some(Kept::ChangedDuringDelete),
        "{report:#?}"
    );
    assert_eq!(
        fs::read(&file).unwrap(),
        b"new content
"
    );
    assert_eq!(
        fs::read(host.app("both.restored-1.log")).unwrap(),
        b"old content
"
    );
    assert!(!host.app(".both.log.hsm-deleting").exists());
    assert!(
        report
            .notes
            .iter()
            .any(|note| note.contains("both.restored-1.log")),
        "{report:#?}"
    );
    assert!(host.journal_entries().is_empty());
}

// What a delete that did not finish leaves (a file under a hidden name, named in the journal) is
// put back by the next pass with a good policy, and never forgotten while it is not. These tests
// scan only their own process ([`Host::any_user`]): no other process holds their files.

/// The errors a pass reported for `source`.
fn errors_of(report: &PassReport, source: &str) -> Vec<String> {
    report
        .kept
        .iter()
        .filter(|(id, _, _)| id == source)
        .filter_map(|(_, _, kept)| match kept {
            Kept::Error { message } => Some(message.clone()),
            _ => None,
        })
        .collect()
}

/// A logger that still holds the file appends to it after the rename, then creates its name anew
/// (it reopens on error): the hidden file changed, and its name is taken.
fn append_then_recreate(original: &Path, hidden: &Path) {
    OpenOptions::new()
        .append(true)
        .open(hidden)
        .unwrap()
        .write_all(b"not shipped yet\n")
        .unwrap();
    File::create(original)
        .unwrap()
        .write_all(b"new content\n")
        .unwrap();
}

/// A delete was interrupted while the policy did not parse, so nothing put the file back at start.
/// The deleter loads the journal anyway, and the first pass with a good policy puts the file back
/// before it deletes anything; a later delete never writes over the entry.
#[test]
fn a_journal_left_by_an_interrupted_delete_outlives_the_next_delete() {
    let mut host = Host::any_user();
    let app = host.root.join("app");
    let left = host.left_hidden(&app, ".left.log.hsm-deleting", "left.log", b"left behind\n");
    host.write_journal(&[left]);
    let file = host.file(&host.app("old.log"), b"first\nsecond\n", 2 * DAY);
    host.delivered(&file);
    let first = host.run();
    assert_eq!(
        fs::read(host.app("left.log")).unwrap_or_default(),
        b"left behind\n",
        "{first:#?}"
    );
    assert!(!host.app(".left.log.hsm-deleting").exists());
    assert!(host.journal_entries().is_empty(), "{first:#?}");
    // The pass that put a file back deletes nothing: its survey did not see that file.
    assert!(!deleted(&first, &file) && file.exists(), "{first:#?}");
    let second = host.run();
    assert!(deleted(&second, &file), "{second:#?}");
    assert_eq!(fs::read(host.app("left.log")).unwrap(), b"left behind\n");
}

/// The file cannot go back under its name; it goes back under a free name its source reads, every
/// byte of it, so Vector ships what it had not read.
#[test]
fn a_file_whose_name_was_taken_goes_back_under_a_name_its_source_reads() {
    let mut host = Host::any_user();
    let file = host.file(&host.app("app.log"), b"old content\n", 2 * DAY);
    host.delivered(&file);
    let mut hook = append_then_recreate;
    let report = host.run_with(Some(&mut hook));
    assert!(!deleted(&report, &file), "{report:#?}");
    assert_eq!(fs::read(&file).unwrap(), b"new content\n");
    let back = host.app("app.restored-1.log");
    assert_eq!(
        fs::read(&back).unwrap_or_default(),
        b"old content\nnot shipped yet\n",
        "{report:#?}"
    );
    assert!(!host.app(".app.log.hsm-deleting").exists());
    assert!(host.journal_entries().is_empty());
    // Its source finds it there.
    let survey = Survey::take(&host.sources(), std::slice::from_ref(&host.dir));
    assert!(
        survey
            .files
            .iter()
            .any(|found| found.path == back && found.source == "app"),
        "{:?}",
        survey.files
    );
}

/// The same at the next start: the journal names a hidden file whose name was taken meanwhile.
#[test]
fn an_interrupted_delete_whose_name_was_taken_goes_back_under_another_name() {
    let mut host = Host::any_user();
    let app = host.root.join("app");
    let left = host.left_hidden(&app, ".c.log.hsm-deleting", "c.log", b"hidden bytes\n");
    host.write_journal(&[left]);
    host.file(&host.app("c.log"), b"new\n", Duration::ZERO);
    let report = host.run();
    assert_eq!(
        fs::read(host.app("c.restored-1.log")).unwrap_or_default(),
        b"hidden bytes\n",
        "{report:#?}"
    );
    assert_eq!(fs::read(host.app("c.log")).unwrap(), b"new\n");
    assert!(!host.app(".c.log.hsm-deleting").exists());
    assert!(host.journal_entries().is_empty(), "{report:#?}");
}

/// A journaled file whose folder cannot be opened yet (its root's view not bound, the folder
/// moved) or is outside the deletion roots stays in the journal, is reported against its source
/// every pass, and goes back once it can.
#[test]
fn a_journal_entry_that_cannot_be_handled_yet_is_kept_and_tried_again() {
    let mut host = Host::any_user();
    let app = host.root.join("app");
    let away = host.root.join("app-away");
    let left = host.left_hidden(&app, ".x.log.hsm-deleting", "x.log", b"x\n");
    host.write_journal(&[left]);
    fs::rename(&app, &away).unwrap();
    for _ in 0..2 {
        let report = host.run();
        assert_eq!(host.journal_entries().len(), 1, "{report:#?}");
        assert!(!errors_of(&report, "app").is_empty(), "{report:#?}");
    }
    fs::rename(&away, &app).unwrap();
    // Outside the deletion roots of this pass's policy: kept too.
    host.deletion_roots = vec![host.outside.clone()];
    let report = host.run();
    assert_eq!(host.journal_entries().len(), 1, "{report:#?}");
    assert!(app.join(".x.log.hsm-deleting").exists());
    host.deletion_roots = vec![host.dir.clone()];
    let report = host.run();
    assert_eq!(
        fs::read(app.join("x.log")).unwrap_or_default(),
        b"x\n",
        "{report:#?}"
    );
    assert!(host.journal_entries().is_empty());
}

/// No free name its source reads (the source names the one file): the file stays under its hidden
/// name and in the journal, its source shows the error every pass, and once its name is free the
/// next pass puts it back.
#[test]
fn a_file_no_name_of_its_source_can_take_stays_hidden_journaled_and_reported() {
    let mut host = Host::any_user();
    host.config["sources"]["app"]["include"] =
        json!([format!("{}/app/only.log", host.root.display())]);
    let file = host.file(&host.app("only.log"), b"old content\n", 2 * DAY);
    host.delivered(&file);
    let hidden = host.app(".only.log.hsm-deleting");
    let mut hook = append_then_recreate;
    let report = host.run_with(Some(&mut hook));
    assert!(!errors_of(&report, "app").is_empty(), "{report:#?}");
    assert_eq!(
        fs::read(&hidden).unwrap(),
        b"old content\nnot shipped yet\n"
    );
    assert_eq!(host.journal_entries().len(), 1);
    let report = host.run();
    assert!(!errors_of(&report, "app").is_empty(), "{report:#?}");
    assert_eq!(host.journal_entries().len(), 1);
    fs::remove_file(&file).unwrap();
    let report = host.run();
    assert_eq!(
        fs::read(&file).unwrap_or_default(),
        b"old content\nnot shipped yet\n",
        "{report:#?}"
    );
    assert!(!hidden.exists());
    assert!(host.journal_entries().is_empty());
}

/// A journal that cannot be read is never written over: nothing is deleted until it is fixed.
#[test]
fn a_journal_that_does_not_parse_stops_deletion_and_is_kept() {
    let mut host = Host::any_user();
    fs::write(host.journal(), b"[{not json").unwrap();
    let file = host.file(&host.app("old.log"), b"first\nsecond\n", 2 * DAY);
    host.delivered(&file);
    let report = host.run();
    assert!(!deleted(&report, &file) && file.exists(), "{report:#?}");
    assert!(!report.doubts.is_empty(), "{report:#?}");
    assert_eq!(fs::read(host.journal()).unwrap(), b"[{not json");
}
