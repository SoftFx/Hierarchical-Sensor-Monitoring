//! The deletion rule (ADR-0026 point 12) on real files, real `/proc` and real renames, with the
//! read positions written the way Vector writes them. Each condition is broken alone and must keep
//! the file; with all of them holding the file goes. The real Vector writes the positions in
//! `bundled_vector.rs` (`a_delivered_file_is_deleted_and_nothing_else`).
//!
//! Every test needs root: the writer check reads every process's `/proc/<pid>/fd`, and a process
//! whose descriptors are refused fails the scan, so as another user every file would be kept and a
//! test that expects a file kept would pass for the wrong reason. They are `#[ignore]`d for a plain
//! `cargo test` and run as root by the probe-linux CI job's root step and by `build-deb.sh`
//! (`--include-ignored` in its root container).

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
    restore_from_journal, AfterRename, Deleter, JournalEntry, Kept, PassReport, SourcePolicy,
    JOURNAL_FILE,
};
use hsm_linux_probe_logs::files::Survey;
use hsm_linux_probe_logs::fingerprint::{fingerprint_file, Fingerprint, FingerprintSettings};
use hsm_linux_probe_logs::policy::Policy;
use hsm_linux_probe_logs::topology::Topology;
use serde_json::{json, Value};

const LIMIT: u64 = 1024;
const DAY: Duration = Duration::from_secs(86_400);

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
    /// (source, checksum, position) Vector "wrote".
    positions: Vec<(String, u64, u64)>,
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
                retention_secs: DAY.as_secs(),
                max_line_bytes: LIMIT,
                delete_outside_root: false,
            }],
            positions: Vec::new(),
        }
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
        let text = self.config.to_string();
        let topology = Topology::from_files([("app.json", text.as_str())]).unwrap();
        let sources = topology.file_sources();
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
            ..Policy::default()
        };
        Deleter::new(policy, &self.root, "/proc", self.journal())
    }

    fn journal(&self) -> PathBuf {
        self.dir.join(JOURNAL_FILE)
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
        while fs::metadata(&fd).is_err() {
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

#[test]
#[ignore = "needs root: the writer check scans every process's /proc/<pid>/fd; CI: the probe-linux job's root step"]
fn condition_3_a_file_younger_than_the_retention_stays() {
    let mut host = Host::new();
    let file = host.file(
        &host.app("young.log"),
        b"young\n",
        DAY - Duration::from_secs(60),
    );
    host.delivered(&file);
    let future = host.file(&host.app("future.log"), b"future\n", Duration::ZERO);
    OpenOptions::new()
        .append(true)
        .open(&future)
        .unwrap()
        .set_modified(SystemTime::now() + DAY)
        .unwrap();
    host.delivered(&future);
    let report = host.run();
    assert_eq!(kept(&report, &file), Some(Kept::NotOlderThanRetention));
    assert_eq!(kept(&report, &future), Some(Kept::NotOlderThanRetention));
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

/// Retention below the policy's minimum is raised to it, whatever the source says.
#[test]
#[ignore = "needs root: the writer check scans every process's /proc/<pid>/fd; CI: the probe-linux job's root step"]
fn the_policy_minimum_retention_wins() {
    let mut host = Host::new();
    let file = host.file(
        &host.app("old.log"),
        b"an hour old\n",
        Duration::from_secs(3600),
    );
    host.delivered(&file);
    host.policies[0].retention_secs = 60;
    assert_eq!(kept(&host.run(), &file), Some(Kept::NotOlderThanRetention));
    assert!(file.exists());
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
/// file that was checked: nothing is unlinked.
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
    assert_eq!(fs::read(&file).unwrap(), b"another\n");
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

/// Both at once: the old file is held and its name is taken by a new file. It cannot go back,
/// so it stays under its hidden name and the report says where.
#[test]
#[ignore = "needs root: the writer check scans every process's /proc/<pid>/fd; CI: the probe-linux job's root step"]
fn a_file_that_cannot_go_back_stays_hidden_and_is_reported() {
    let mut host = Host::new();
    let file = host.file(&host.app("both.log"), b"old content\n", 2 * DAY);
    host.delivered(&file);
    let mut holder = None;
    let mut hook = |original: &Path, hidden: &Path| {
        File::create(original)
            .unwrap()
            .write_all(b"new content\n")
            .unwrap();
        holder = Some(Holder::new(hidden, ">>"));
    };
    let report = host.run_with(Some(&mut hook));
    drop(holder);
    match kept(&report, &file) {
        Some(Kept::Error { message }) => assert!(message.contains("kept as"), "{message}"),
        other => panic!("{other:?}"),
    }
    assert_eq!(fs::read(&file).unwrap(), b"new content\n");
    assert_eq!(
        fs::read(host.app(".both.log.hsm-deleting")).unwrap(),
        b"old content\n"
    );
    // The journal still names it; once its name is free, the next start puts it back.
    assert!(host.journal().exists());
    fs::remove_file(&file).unwrap();
    let policy = Policy {
        deletion_roots: host.deletion_roots.clone(),
        ..Policy::default()
    };
    let messages = restore_from_journal(&host.journal(), &policy);
    assert_eq!(fs::read(&file).unwrap(), b"old content\n", "{messages:?}");
    assert!(!host.journal().exists());
}
