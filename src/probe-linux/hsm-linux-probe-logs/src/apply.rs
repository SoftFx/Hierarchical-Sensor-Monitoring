//! Applying a host configuration to Vector (ADR-0026 points 15 and 16).
//!
//! Vector does not start at all while an invalid file is in its watched folder, so nothing gets
//! there unchecked:
//!
//! 0. every file's spec is checked against the schema and the host's policy and rendered into
//!    Vector's JSON by the helper (`crate::schema`); a spec that breaks a rule is refused before
//!    anything runs, and a file in effect that a narrowed policy no longer allows stops Vector and
//!    is removed;
//! 1. the helper writes its own base file (`00-base.json`: the data directory, the API off,
//!    internal metrics through a `socket` sink to the helper's unix socket, and the `file`
//!    secret backend) and the log store's logins into a staging folder that only root writes;
//! 2. every changed or new file is tried there on top of the set in effect, and every removed file
//!    is tried away, each with `vector validate --no-environment --resolve-secrets` (without
//!    `--resolve-secrets` a reference to a missing secret passes and then stops Vector), run as
//!    its own user (`hsm-vector-validate`, never Vector's: the running Vector must not reach the
//!    validate process through `/proc/<pid>/root`), with a timeout. A file that fails is refused
//!    and the last good one stays; files that need one another are tried again until nothing
//!    changes. What validate printed is
//!    never passed on: only its error lines, with quoted text removed and the logins redacted;
//! 3. the logins, the base file and the accepted files are written into place atomically;
//! 4. Vector's reload is confirmed from its metrics: `vector_reloaded_total` went up. A reload
//!    Vector refused rolls the files back. A reload not confirmed within the timeout — a sink
//!    whose request is in retry never finishes reloading — is followed by a restart. A Vector
//!    that does not come up with the new files is rolled back to the last good ones.
//!
//! Vector runs while the applied set has at least one file; a configuration with none stops and
//! disables it. The data directory (read positions, container buffer) is never touched.

use std::collections::{BTreeMap, BTreeSet};
use std::fs;
use std::io::Read;
use std::os::unix::fs::PermissionsExt;
use std::os::unix::process::CommandExt;
use std::path::{Path, PathBuf};
use std::process::{Command, Stdio};
use std::thread;
use std::time::{Duration, Instant};

use serde::{Deserialize, Serialize};
use serde_json::json;

use crate::host_config::{HostConfiguration, Secrets, BASE_FILE};
use crate::metrics::{MetricsSource, VectorMetrics};
use crate::policy::Policy;
use crate::prune;
use crate::schema;
use crate::secrets;
use crate::service::VectorService;
use crate::topology::Topology;

/// Where everything is.
#[derive(Clone, Debug)]
pub struct Layout {
    /// `/var/lib/hsm-vector` (`data/` is the Vector unit's `StateDirectory=`).
    pub state_dir: PathBuf,
    /// The Vector binary, for `vector validate`.
    pub vector_bin: PathBuf,
    /// Vector's own user (uid, gid), when it is not the helper's: the folders and files the
    /// helper writes are then root's with Vector's group reading them, and the data directory is
    /// Vector's. `None` in the tests, where Vector runs as the test.
    pub vector_user: Option<(u32, u32)>,
}

impl Layout {
    pub fn config_dir(&self) -> PathBuf {
        self.state_dir.join("config")
    }
    pub fn staging_dir(&self) -> PathBuf {
        self.state_dir.join("staging")
    }
    pub fn data_dir(&self) -> PathBuf {
        self.state_dir.join("data")
    }
    /// What Vector's unit sees of the helper's state besides its configuration: the logins and
    /// the metrics socket. The rest of the state folder (staging, `applied.json`, the deletion
    /// journal) is not in its view.
    pub fn shared_dir(&self) -> PathBuf {
        self.state_dir.join("shared")
    }
    pub fn secrets_file(&self) -> PathBuf {
        self.shared_dir().join("secrets.json")
    }
    /// What was applied, with the version of each file.
    pub fn applied_file(&self) -> PathBuf {
        self.state_dir.join("applied.json")
    }
    /// The helper listens here; Vector sends its metrics to it (`crate::metrics`).
    pub fn metrics_socket(&self) -> PathBuf {
        self.shared_dir().join("metrics.sock")
    }
    /// The state folder and the folder shared with Vector, root's with Vector's group reading
    /// them: before the helper listens on the metrics socket.
    pub fn prepare_shared(&self) -> Result<(), String> {
        own_dir(&self.state_dir, self.group())?;
        own_dir(&self.shared_dir(), self.group())
    }
    fn staging_set(&self) -> PathBuf {
        self.staging_dir().join("set")
    }
    fn group(&self) -> Option<u32> {
        self.vector_user.map(|(_, gid)| gid)
    }
}

/// The base file. `secrets_file` differs between the live copy and the staging copy, so the
/// staging check resolves the logins being applied.
pub fn base_file(layout: &Layout, secrets_file: &Path) -> String {
    let base = json!({
        "data_dir": layout.data_dir(),
        "api": {"enabled": false},
        "secret": {
            "store": {"type": "file", "path": secrets_file}
        },
        "sources": {
            "hsm_internal_metrics": {
                "type": "internal_metrics",
                "scrape_interval_secs": crate::metrics::SCRAPE_INTERVAL_SECS
            }
        },
        "transforms": {
            "hsm_metric_series": {
                "type": "filter",
                "inputs": ["hsm_internal_metrics"],
                "condition": format!(
                    "includes({}, .name)",
                    serde_json::to_string(crate::metrics::SENT_SERIES).unwrap_or_default()
                )
            }
        },
        "sinks": {
            // To the helper's socket: no TCP port another user could take first. Dropped, not
            // queued, while the helper does not listen.
            "hsm_metrics": {
                "type": "socket",
                "inputs": ["hsm_metric_series"],
                "mode": "unix",
                "path": layout.metrics_socket(),
                "encoding": {"codec": "json"},
                "framing": {"method": "newline_delimited"},
                "healthcheck": {"enabled": false},
                "buffer": {"type": "memory", "max_events": 1000, "when_full": "drop_newest"}
            }
        }
    });
    let mut text = serde_json::to_string_pretty(&base).unwrap_or_default();
    text.push('\n');
    text
}

/// `vector validate` over a set of files.
pub trait Validator {
    /// `Err(reason)` when Vector refuses the set.
    fn validate(&mut self, files: &[PathBuf]) -> Result<(), String>;
}

/// The bundled Vector's `validate`, with an empty environment (nothing in the helper's
/// environment, `VECTOR_*`, changes what it checks), as the given user (`hsm-vector-validate`,
/// a uid of its own so the running Vector cannot reach it through `/proc/<pid>/root`), and
/// killed with its process group when it does not finish within `timeout`.
pub struct VectorValidate {
    pub binary: PathBuf,
    /// (uid, gid) to run it as.
    pub run_as: Option<(u32, u32)>,
    pub timeout: Duration,
}

impl VectorValidate {
    pub const DEFAULT_TIMEOUT: Duration = Duration::from_secs(60);
}

/// Read a pipe to its end on a thread, keeping the first `limit` bytes (the rest is read and
/// dropped, so the child never blocks on a full pipe).
fn drain<R: Read + Send + 'static>(pipe: Option<R>, limit: u64) -> thread::JoinHandle<Vec<u8>> {
    thread::spawn(move || {
        let mut kept = Vec::new();
        if let Some(mut pipe) = pipe {
            let _ = (&mut pipe).take(limit).read_to_end(&mut kept);
            let _ = std::io::copy(&mut pipe, &mut std::io::sink());
        }
        kept
    })
}

impl Validator for VectorValidate {
    fn validate(&mut self, files: &[PathBuf]) -> Result<(), String> {
        let mut command = Command::new(&self.binary);
        command
            .args(["validate", "--no-environment", "--resolve-secrets"])
            .env_clear()
            .env("PATH", "/usr/sbin:/usr/bin:/sbin:/bin")
            .stdin(Stdio::null())
            .stdout(Stdio::piped())
            .stderr(Stdio::piped())
            // Its own process group, so a kill takes anything it started too.
            .process_group(0);
        if let Some((uid, gid)) = self.run_as {
            // std drops the supplementary groups (setgroups(0)) before it changes the ids.
            command.uid(uid).gid(gid);
        }
        for file in files {
            command.arg("--config-json").arg(file);
        }
        let mut child = command
            .spawn()
            .map_err(|error| format!("cannot run {}: {error}", self.binary.display()))?;
        let stdout = drain(child.stdout.take(), 1 << 20);
        let stderr = drain(child.stderr.take(), 1 << 20);
        let deadline = Instant::now() + self.timeout;
        let kill = |child: &mut std::process::Child| {
            if let Ok(pid) = libc::pid_t::try_from(child.id()) {
                // SAFETY: kill(2) on the process group of our own child.
                unsafe { libc::kill(-pid, libc::SIGKILL) };
            }
            let _ = child.kill();
            let _ = child.wait();
        };
        let status = loop {
            match child.try_wait() {
                Ok(Some(status)) => break Some(status),
                Ok(None) if Instant::now() >= deadline => {
                    kill(&mut child);
                    break None;
                }
                Ok(None) => thread::sleep(Duration::from_millis(20)),
                Err(error) => {
                    kill(&mut child);
                    return Err(format!("cannot wait for vector validate: {error}"));
                }
            }
        };
        let mut text = String::from_utf8_lossy(&stdout.join().unwrap_or_default()).into_owned();
        text.push('\n');
        text.push_str(&String::from_utf8_lossy(&stderr.join().unwrap_or_default()));
        match status {
            None => Err(format!(
                "vector validate did not finish within {} s and was killed",
                self.timeout.as_secs()
            )),
            Some(status) if status.success() => Ok(()),
            Some(status) => Err(summary(&text, status.code())),
        }
    }
}

/// What `vector validate` said, without anything it quoted: only its error lines (`x ...` and
/// `error[E...]: ...`), each quoted text replaced by `…` unless it is a plain lower-case name (a
/// component id, a secret key), at most six distinct lines. Vector echoes the VRL it refuses, and
/// a file it was made to read; none of that reaches the status file or the journal.
pub fn summary(text: &str, code: Option<i32>) -> String {
    let mut kept: Vec<String> = Vec::new();
    for line in text.lines().map(str::trim) {
        let line = if let Some(rest) = line.strip_prefix("x ") {
            rest
        } else if line.starts_with("error[E") {
            line
        } else {
            continue;
        };
        let line = unquote(line);
        let line = line.trim().trim_end_matches(':').trim().to_string();
        if !line.is_empty() && !kept.contains(&line) {
            kept.push(line);
        }
        if kept.len() == 6 {
            break;
        }
    }
    let mut message = if kept.is_empty() {
        "no error line".to_string()
    } else {
        kept.join("; ")
    };
    if message.chars().count() > 600 {
        message = message.chars().take(600).collect::<String>() + "...";
    }
    match code {
        Some(code) => format!("vector validate exited {code}: {message}"),
        None => format!("vector validate was killed: {message}"),
    }
}

/// Replace quoted text (`"..."`, `'...'`, `` `...` ``) by `…`, unless it is 1-64 of `a-z`, `0-9`,
/// `_`, `.` and `-`. An unclosed quote drops the rest of the line.
fn unquote(line: &str) -> String {
    let mut out = String::with_capacity(line.len());
    let mut rest = line;
    while let Some(at) = rest.find(['"', '\'', '`']) {
        out.push_str(&rest[..at]);
        let quote = rest[at..].chars().next().unwrap_or('"');
        let inner = &rest[at + 1..];
        match inner.find(quote) {
            Some(end) => {
                let quoted = &inner[..end];
                let name = (1..=64).contains(&quoted.len())
                    && quoted.bytes().all(|b| {
                        b.is_ascii_lowercase() || b.is_ascii_digit() || b"_.-".contains(&b)
                    });
                out.push(quote);
                out.push_str(if name { quoted } else { "…" });
                out.push(quote);
                rest = &inner[end + 1..];
            }
            None => {
                out.push('…');
                return out;
            }
        }
    }
    out.push_str(rest);
    out
}

/// What became of one file.
#[derive(Clone, Debug, PartialEq, Eq, Serialize, Deserialize)]
#[serde(tag = "state", rename_all = "snake_case")]
pub enum FileOutcome {
    /// In effect, as sent.
    Applied { version: String },
    /// Refused; the last good version (if any) stays in effect.
    Refused {
        version: String,
        reason: String,
        kept: Option<String>,
    },
    /// Removed, as the configuration no longer has it.
    Removed,
    /// Not removed: the set without it does not validate.
    RemovalRefused { version: String, reason: String },
}

/// What happened to Vector.
#[derive(Clone, Debug, PartialEq, Eq, Serialize, Deserialize)]
#[serde(tag = "state", rename_all = "snake_case")]
pub enum VectorOutcome {
    Unchanged,
    Started,
    Reloaded,
    /// The reload was not confirmed within the timeout; Vector was restarted.
    Restarted,
    Stopped,
    /// Vector refused the change or did not come up with it; the last good files are back.
    RolledBack {
        reason: String,
    },
    Failed {
        reason: String,
    },
}

/// The outcome of one apply.
#[derive(Clone, Debug, PartialEq, Eq, Serialize, Deserialize)]
pub struct ApplyReport {
    pub version: String,
    pub files: BTreeMap<String, FileOutcome>,
    /// The logins: `None` unchanged, `Some(Ok)` written, `Some(Err)` refused (the old ones stay).
    pub secrets: Option<Result<(), String>>,
    pub vector: VectorOutcome,
    /// Source id -> the file that defines it, of every file sent.
    pub sources: BTreeMap<String, String>,
    /// File -> the inputs and components taken out of it because what they read is not in
    /// effect (a source refused or never sent). The rest of the file is applied.
    #[serde(default, skip_serializing_if = "BTreeMap::is_empty")]
    pub pruned: BTreeMap<String, Vec<String>>,
}

impl ApplyReport {
    /// Everything sent is in effect.
    pub fn complete(&self) -> bool {
        self.files
            .values()
            .all(|outcome| matches!(outcome, FileOutcome::Applied { .. } | FileOutcome::Removed))
            && !matches!(self.secrets, Some(Err(_)))
            && self.pruned.is_empty()
            && !matches!(
                self.vector,
                VectorOutcome::RolledBack { .. } | VectorOutcome::Failed { .. }
            )
    }
}

/// What `applied.json` keeps: the configuration version and each file's version.
#[derive(Clone, Debug, Default, PartialEq, Eq, Serialize, Deserialize)]
pub struct AppliedState {
    pub version: String,
    pub files: BTreeMap<String, String>,
}

impl AppliedState {
    pub fn read(path: &Path) -> AppliedState {
        fs::read(path)
            .ok()
            .and_then(|bytes| serde_json::from_slice(&bytes).ok())
            .unwrap_or_default()
    }
}

/// Timeouts of the reload check.
#[derive(Clone, Copy, Debug)]
pub struct Timeouts {
    /// A reload must be confirmed within this (else: restart).
    pub reload: Duration,
    /// A started or restarted Vector must serve its metrics within this.
    pub start: Duration,
    pub poll: Duration,
}

impl Default for Timeouts {
    fn default() -> Self {
        Self {
            reload: Duration::from_secs(30),
            start: Duration::from_secs(60),
            poll: Duration::from_millis(500),
        }
    }
}

/// Applies host configurations.
pub struct Applier<V, S, M> {
    pub layout: Layout,
    pub validator: V,
    pub service: S,
    pub metrics: M,
    pub timeouts: Timeouts,
}

fn io_error(what: &str, path: &Path, error: std::io::Error) -> String {
    format!("cannot {what} {}: {error}", path.display())
}

/// A folder only its owner (root) writes: 0700, or 0750 with Vector's group reading it.
fn own_dir(path: &Path, group: Option<u32>) -> Result<(), String> {
    fs::create_dir_all(path).map_err(|error| io_error("create", path, error))?;
    if let Some(group) = group {
        std::os::unix::fs::chown(path, None, Some(group))
            .map_err(|error| io_error("chown", path, error))?;
    }
    let mode = if group.is_some() { 0o750 } else { 0o700 };
    fs::set_permissions(path, fs::Permissions::from_mode(mode))
        .map_err(|error| io_error("chmod", path, error))
}

/// Vector's data directory: Vector's own (its unit's `StateDirectory=` makes it so); created here
/// only when missing, and never changed once there.
fn data_dir(path: &Path, user: Option<(u32, u32)>) -> Result<(), String> {
    let Some((uid, gid)) = user else {
        return own_dir(path, None);
    };
    if fs::symlink_metadata(path).is_ok() {
        return Ok(());
    }
    fs::create_dir(path).map_err(|error| io_error("create", path, error))?;
    std::os::unix::fs::chown(path, Some(uid), Some(gid))
        .map_err(|error| io_error("chown", path, error))?;
    fs::set_permissions(path, fs::Permissions::from_mode(0o700))
        .map_err(|error| io_error("chmod", path, error))
}

/// The `*.json` files of a folder but the base file: name -> text.
fn read_set(dir: &Path) -> Result<BTreeMap<String, String>, String> {
    let mut set = BTreeMap::new();
    let entries = match fs::read_dir(dir) {
        Ok(entries) => entries,
        Err(error) if error.kind() == std::io::ErrorKind::NotFound => return Ok(set),
        Err(error) => return Err(io_error("list", dir, error)),
    };
    for entry in entries {
        let entry = entry.map_err(|error| io_error("list", dir, error))?;
        let name = entry.file_name().to_string_lossy().into_owned();
        if !name.ends_with(".json") || name == BASE_FILE || name.starts_with('.') {
            continue;
        }
        let text = fs::read_to_string(entry.path())
            .map_err(|error| io_error("read", &entry.path(), error))?;
        set.insert(name, text);
    }
    Ok(set)
}

/// Remove every non-empty secret value from a message (`vector validate` resolved them), however
/// short. One pass from left to right, the longest value first at each position, so a value that
/// is part of another never leaves the rest of the longer one behind, and the marker put in is
/// never searched again.
fn redact(message: &str, secrets: &Secrets) -> String {
    let mut values: Vec<&str> = secrets
        .0
        .values()
        .map(String::as_str)
        .filter(|value| !value.is_empty())
        .collect();
    values.sort_by_key(|value| std::cmp::Reverse(value.len()));
    let mut redacted = String::with_capacity(message.len());
    let mut rest = message;
    'next: while let Some(first) = rest.chars().next() {
        for value in &values {
            if let Some(after) = rest.strip_prefix(value) {
                redacted.push_str("***");
                rest = after;
                continue 'next;
            }
        }
        redacted.push(first);
        rest = &rest[first.len_utf8()..];
    }
    redacted
}

impl<V: Validator, S: VectorService, M: MetricsSource> Applier<V, S, M> {
    /// The file sources and sinks in effect now, from the files in the watched folder.
    pub fn topology_in_effect(&self) -> Result<Topology, String> {
        let config = self.layout.config_dir();
        let mut texts = vec![(
            BASE_FILE.to_string(),
            fs::read_to_string(config.join(BASE_FILE))
                .map_err(|error| io_error("read", &config.join(BASE_FILE), error))?,
        )];
        texts.extend(read_set(&config)?);
        Topology::from_files(
            texts
                .iter()
                .map(|(name, text)| (name.as_str(), text.as_str())),
        )
    }

    /// Validate the staging set (staging base + every file in it).
    fn validate_staging(&mut self, secrets: &Secrets) -> Result<(), String> {
        let set = self.layout.staging_set();
        let mut files = vec![self.layout.staging_dir().join(BASE_FILE)];
        let mut names: Vec<_> = read_set(&set)?.into_keys().collect();
        names.sort();
        files.extend(names.into_iter().map(|name| set.join(name)));
        self.validator
            .validate(&files)
            .map_err(|reason| redact(&reason, secrets))
    }

    fn stage(&self, name: &str, text: Option<&str>) -> Result<(), String> {
        let path = self.layout.staging_set().join(name);
        match text {
            Some(text) => secrets::write_for(&path, text.as_bytes(), self.layout.group())
                .map_err(|error| io_error("write", &path, error)),
            None => match fs::remove_file(&path) {
                Ok(()) => Ok(()),
                Err(error) if error.kind() == std::io::ErrorKind::NotFound => Ok(()),
                Err(error) => Err(io_error("remove", &path, error)),
            },
        }
    }

    /// Apply `desired` within `policy`. Never panics on bad input; every refusal is in the report.
    pub fn apply(&mut self, desired: &HostConfiguration, policy: &Policy) -> ApplyReport {
        let mut report = ApplyReport {
            version: desired.version.clone(),
            files: BTreeMap::new(),
            secrets: None,
            vector: VectorOutcome::Unchanged,
            sources: sources_of(desired),
            pruned: BTreeMap::new(),
        };
        if let Err(reason) = desired.check() {
            report.vector = VectorOutcome::Failed { reason };
            return report;
        }
        match self.apply_checked(desired, policy, &mut report) {
            Ok(()) => {}
            Err(reason) => {
                report.vector = VectorOutcome::Failed {
                    reason: redact(&reason, &desired.secrets),
                }
            }
        }
        report
    }

    fn apply_checked(
        &mut self,
        desired: &HostConfiguration,
        policy: &Policy,
        report: &mut ApplyReport,
    ) -> Result<(), String> {
        let layout = self.layout.clone();
        let group = layout.group();
        for dir in [
            layout.state_dir.clone(),
            layout.shared_dir(),
            layout.config_dir(),
            layout.staging_dir(),
            layout.staging_set(),
        ] {
            own_dir(&dir, group)?;
        }
        data_dir(&layout.data_dir(), layout.vector_user)?;
        let applied = AppliedState::read(&layout.applied_file());
        let mut current = read_set(&layout.config_dir())?;
        let current_secrets = fs::read(layout.secrets_file())
            .ok()
            .and_then(|bytes| serde_json::from_slice(&bytes).ok())
            .map(Secrets);
        let live_base = base_file(&layout, &layout.secrets_file());
        let base_changed = fs::read_to_string(layout.config_dir().join(BASE_FILE))
            .ok()
            .as_deref()
            != Some(&live_base);
        let secrets_changed = current_secrets.as_ref() != Some(&desired.secrets);

        // Files in effect that the policy no longer allows (it was narrowed since): Vector stops
        // before anything else, and they go. What the configuration still wants of them is tried
        // again below like a new file.
        let mut disallowed: BTreeMap<String, String> = BTreeMap::new();
        for (name, text) in &current {
            if let Err(reason) = schema::check_rendered(text, policy) {
                disallowed.insert(
                    name.clone(),
                    format!("no longer allowed by the policy: {reason}"),
                );
            }
        }
        let mut stopped_for_policy = false;
        if !disallowed.is_empty() {
            if self.service.is_active()? {
                self.service.disable_and_stop()?;
                stopped_for_policy = true;
            }
            for name in disallowed.keys() {
                let path = layout.config_dir().join(name);
                match fs::remove_file(&path) {
                    Ok(()) => {}
                    Err(error) if error.kind() == std::io::ErrorKind::NotFound => {}
                    Err(error) => return Err(io_error("remove", &path, error)),
                }
                current.remove(name);
            }
        }

        // Staging: the base pointing at the staged logins, the logins, the set in effect.
        let staged_secrets = layout.staging_dir().join("secrets.json");
        secrets::write(&staged_secrets, &desired.secrets, group)
            .map_err(|error| io_error("write", &staged_secrets, error))?;
        secrets::write_for(
            &layout.staging_dir().join(BASE_FILE),
            base_file(&layout, &staged_secrets).as_bytes(),
            group,
        )
        .map_err(|error| io_error("write", &layout.staging_dir().join(BASE_FILE), error))?;
        for name in read_set(&layout.staging_set())?.into_keys() {
            self.stage(&name, None)?;
        }
        for (name, text) in &current {
            self.stage(name, Some(text))?;
        }

        // Each file's spec, checked and rendered: a refusal here never reaches `vector validate`.
        let files_sent: BTreeMap<&str, &crate::host_config::ConfigFile> = desired
            .files
            .iter()
            .map(|file| (file.name.as_str(), file))
            .collect();
        let originals: BTreeMap<String, Result<String, String>> = desired
            .files
            .iter()
            .map(|file| (file.name.clone(), schema::render(&file.spec, policy)))
            .collect();
        // What is tried of each file: its rendering, pruned of inputs nothing in effect offers.
        let mut rendered: BTreeMap<String, Result<String, String>> = originals.clone();
        let mut reasons: BTreeMap<String, String> = originals
            .iter()
            .filter_map(|(name, text)| {
                text.as_ref()
                    .err()
                    .map(|reason| (name.clone(), reason.clone()))
            })
            .collect();
        let removals: Vec<String> = current
            .keys()
            .filter(|name| !originals.contains_key(name.as_str()))
            .cloned()
            .collect();

        // Rounds: prune the set aimed at, try every change on top of the set in effect until
        // nothing more can be taken; a file Vector refused leaves the set aimed at, and the files
        // that read from it are pruned and tried again (one refused source does not stop the
        // shared pipeline).
        let mut candidate = current.clone();
        let mut refused_by_vector: BTreeSet<String> = BTreeSet::new();
        let mut pending: BTreeSet<String> = BTreeSet::new();
        let mut emptied: BTreeMap<String, String> = BTreeMap::new();
        for _round in 0..=originals.len() {
            let mut aim = BTreeMap::new();
            for (name, original) in &originals {
                match original {
                    Ok(text) if !refused_by_vector.contains(name) => {
                        aim.insert(name.clone(), text.clone());
                    }
                    // Refused: what is kept of it in effect, if anything.
                    _ => {
                        if let Some(text) = candidate.get(name) {
                            aim.insert(name.clone(), text.clone());
                        }
                    }
                }
            }
            let pruned = prune::prune(&aim);
            report.pruned.clear();
            emptied.clear();
            for (name, original) in &originals {
                if original.is_err() || refused_by_vector.contains(name) {
                    continue;
                }
                let notes = pruned.notes.get(name);
                let text = if pruned.emptied.contains(name) {
                    // Nothing of it can run: it goes like a file no longer sent.
                    let why = notes.map(|notes| notes.join("; ")).unwrap_or_default();
                    emptied.insert(name.clone(), format!("nothing of it is left to run: {why}"));
                    Err(String::new())
                } else {
                    if let Some(notes) = notes {
                        report.pruned.insert(name.clone(), notes.clone());
                    }
                    Ok(pruned.files[name].clone())
                };
                rendered.insert(name.clone(), text);
            }
            pending = rendered
                .iter()
                .filter(|(name, _)| !refused_by_vector.contains(*name))
                .filter_map(|(name, text)| {
                    let text = text.as_ref().ok()?;
                    (candidate.get(name) != Some(text)).then(|| name.clone())
                })
                .chain(
                    removals
                        .iter()
                        .chain(emptied.keys())
                        .filter(|name| candidate.contains_key(*name))
                        .cloned(),
                )
                .collect();
            loop {
                let mut progress = false;
                for name in pending.clone() {
                    let new = rendered
                        .get(&name)
                        .and_then(|text| text.as_ref().ok())
                        .map(String::as_str);
                    self.stage(&name, new)?;
                    match self.validate_staging(&desired.secrets) {
                        Ok(()) => {
                            match new {
                                Some(text) => candidate.insert(name.clone(), text.to_string()),
                                None => candidate.remove(&name),
                            };
                            reasons.remove(&name);
                            pending.remove(&name);
                            progress = true;
                        }
                        Err(reason) => {
                            self.stage(&name, candidate.get(&name).map(String::as_str))?;
                            reasons.insert(name.clone(), reason);
                        }
                    }
                }
                if !progress || pending.is_empty() {
                    break;
                }
            }
            // The files Vector refused that read from no other refused file are the cause; the
            // ones reading from a refused file are tried again without it.
            let failed: Vec<(&String, &str)> = pending
                .iter()
                .filter_map(|name| {
                    rendered
                        .get(name)
                        .and_then(|text| text.as_ref().ok())
                        .map(|text| (name, text.as_str()))
                })
                .collect();
            let causes: Vec<String> = failed
                .iter()
                .filter(|(name, reader)| {
                    !failed
                        .iter()
                        .any(|(other, writer)| other != name && prune::reads_from(reader, writer))
                })
                .map(|(name, _)| (*name).clone())
                .collect();
            let causes = if causes.is_empty() {
                failed.iter().map(|(name, _)| (*name).clone()).collect()
            } else {
                causes
            };
            let readers_left = failed.len() > causes.len();
            refused_by_vector.extend(causes);
            if !readers_left {
                break;
            }
        }
        // The logins alone may break the set in effect (a key it uses is gone).
        let mut secrets_ok = true;
        if let Err(reason) = self.validate_staging(&desired.secrets) {
            if candidate == current && !secrets_changed {
                return Err(format!(
                    "the configuration in effect does not validate: {reason}"
                ));
            }
            secrets_ok = false;
            report.secrets = Some(Err(reason.clone()));
            for name in pending.iter().chain(
                candidate
                    .iter()
                    .filter(|(name, text)| current.get(*name) != Some(*text))
                    .map(|(name, _)| name),
            ) {
                reasons
                    .entry(name.clone())
                    .or_insert_with(|| format!("refused with the new logins: {reason}"));
            }
            candidate = current.clone();
        }
        let secrets_written = secrets_changed && secrets_ok;
        for (name, why) in emptied {
            let reason = match reasons.remove(&name) {
                Some(stays) if candidate.contains_key(&name) => {
                    format!("{why}; the version in effect stays: {stays}")
                }
                _ => why,
            };
            reasons.insert(name, reason);
        }

        // Outcomes per file.
        let version_of = |name: &str| applied.files.get(name).cloned();
        for (name, file) in &files_sent {
            let text = rendered
                .get(*name)
                .and_then(|text| text.as_ref().ok())
                .map(String::as_str);
            let outcome = match reasons.get(*name) {
                Some(reason)
                    if text.is_none() || candidate.get(*name).map(String::as_str) != text =>
                {
                    FileOutcome::Refused {
                        version: file.version.clone(),
                        reason: redact(reason, &desired.secrets),
                        kept: candidate
                            .get(*name)
                            .map(|_| version_of(name).unwrap_or_default()),
                    }
                }
                _ => FileOutcome::Applied {
                    version: file.version.clone(),
                },
            };
            report.files.insert((*name).to_string(), outcome);
        }
        // What was taken out matters only of a file applied without it.
        report
            .pruned
            .retain(|name, _| matches!(report.files.get(name), Some(FileOutcome::Applied { .. })));
        for name in disallowed.keys() {
            report
                .files
                .entry(name.clone())
                .or_insert(FileOutcome::Removed);
        }
        for name in current
            .keys()
            .filter(|name| !originals.contains_key(name.as_str()))
        {
            let outcome = if candidate.contains_key(name) {
                FileOutcome::RemovalRefused {
                    version: version_of(name).unwrap_or_default(),
                    reason: redact(
                        reasons.get(name).map_or("", String::as_str),
                        &desired.secrets,
                    ),
                }
            } else {
                FileOutcome::Removed
            };
            report.files.insert(name.clone(), outcome);
        }
        if secrets_written {
            report.secrets = Some(Ok(()));
        }

        // Into place.
        let files_changed = candidate != current;
        let before = self.metrics.scrape().ok();
        let was_active = self.service.is_active()?;
        if secrets_written {
            secrets::write(&layout.secrets_file(), &desired.secrets, group)
                .map_err(|error| io_error("write", &layout.secrets_file(), error))?;
        }
        if base_changed {
            let path = layout.config_dir().join(BASE_FILE);
            secrets::write_for(&path, live_base.as_bytes(), group)
                .map_err(|error| io_error("write", &path, error))?;
        }
        self.write_set(&current, &candidate)?;
        let mut state = AppliedState {
            version: desired.version.clone(),
            files: BTreeMap::new(),
        };
        for name in candidate.keys() {
            let version = match report.files.get(name) {
                Some(FileOutcome::Applied { version }) => version.clone(),
                _ => version_of(name).unwrap_or_default(),
            };
            state.files.insert(name.clone(), version);
        }
        let save_state = |state: &AppliedState| {
            secrets::write_private(
                &layout.applied_file(),
                serde_json::to_string_pretty(state)
                    .unwrap_or_default()
                    .as_bytes(),
            )
            .map_err(|error| io_error("write", &layout.applied_file(), error))
        };
        save_state(&state)?;

        // Vector.
        let should_run = !candidate.is_empty();
        report.vector = if !should_run {
            if was_active {
                self.service.disable_and_stop()?;
                VectorOutcome::Stopped
            } else if stopped_for_policy {
                VectorOutcome::Stopped
            } else {
                VectorOutcome::Unchanged
            }
        } else if !was_active {
            self.metrics.forget();
            self.service.enable_and_start()?;
            match self.wait_up() {
                Ok(()) => VectorOutcome::Started,
                Err(reason) => VectorOutcome::Failed { reason },
            }
        } else if files_changed || base_changed || secrets_written {
            if !files_changed && !base_changed {
                // Only the logins: the folder watch does not see them.
                self.service.reload()?;
            }
            // (why it failed, whether Vector is down and needs a restart after the rollback)
            let failure = match self.confirm_reload(before) {
                Reload::Confirmed => None,
                // Vector keeps running what it had: put the files back to match it.
                Reload::Refused(reason) => Some((reason, false)),
                Reload::Unconfirmed(reason) => {
                    self.metrics.forget();
                    self.service.restart()?;
                    match self.wait_up() {
                        Ok(()) => {
                            report.vector = VectorOutcome::Restarted;
                            None
                        }
                        Err(down) => Some((format!("{reason}; restarted: {down}"), true)),
                    }
                }
            };
            match failure {
                None if report.vector == VectorOutcome::Restarted => VectorOutcome::Restarted,
                None => VectorOutcome::Reloaded,
                Some((reason, down)) => {
                    // Back to the last good files and logins.
                    self.write_set(&candidate, &current)?;
                    if secrets_written {
                        if let Some(old) = &current_secrets {
                            secrets::write(&layout.secrets_file(), old, group).map_err(
                                |error| io_error("write", &layout.secrets_file(), error),
                            )?;
                        }
                        report.secrets = Some(Err(reason.clone()));
                    }
                    state.files = current
                        .keys()
                        .map(|name| (name.clone(), version_of(name).unwrap_or_default()))
                        .collect();
                    state.version.clone_from(&applied.version);
                    save_state(&state)?;
                    if down {
                        self.metrics.forget();
                        self.service.restart()?;
                        let _ = self.wait_up();
                    } else if secrets_written {
                        self.service.reload()?;
                    }
                    mark_rolled_back(report, &current, &candidate, &reason);
                    VectorOutcome::RolledBack { reason }
                }
            }
        } else {
            VectorOutcome::Unchanged
        };
        Ok(())
    }

    /// Replace the folder's files `from` with `to`: write the new and changed ones, remove the
    /// gone ones.
    fn write_set(
        &self,
        from: &BTreeMap<String, String>,
        to: &BTreeMap<String, String>,
    ) -> Result<(), String> {
        let config = self.layout.config_dir();
        for (name, text) in to {
            if from.get(name) != Some(text) {
                let path = config.join(name);
                secrets::write_for(&path, text.as_bytes(), self.layout.group())
                    .map_err(|error| io_error("write", &path, error))?;
            }
        }
        for name in from.keys().filter(|name| !to.contains_key(*name)) {
            let path = config.join(name);
            match fs::remove_file(&path) {
                Ok(()) => {}
                Err(error) if error.kind() == std::io::ErrorKind::NotFound => {}
                Err(error) => return Err(io_error("remove", &path, error)),
            }
        }
        Ok(())
    }

    /// Wait until Vector serves its metrics.
    fn wait_up(&mut self) -> Result<(), String> {
        let deadline = Instant::now() + self.timeouts.start;
        let mut last = String::from("no answer yet");
        while Instant::now() < deadline {
            match self.metrics.scrape() {
                Ok(_) => return Ok(()),
                Err(error) => last = error,
            }
            thread::sleep(self.timeouts.poll);
        }
        Err(format!(
            "Vector did not serve its metrics within {} s ({last})",
            self.timeouts.start.as_secs()
        ))
    }

    /// Wait for the reload: `reloaded_total` up (or a Vector that restarted meanwhile) confirms
    /// it, a reload error refuses it, nothing within the timeout leaves it unconfirmed. Without a
    /// reading from before the change there is nothing to compare with: unconfirmed.
    fn confirm_reload(&mut self, before: Option<VectorMetrics>) -> Reload {
        let Some(before) = before else {
            return Reload::Unconfirmed("no metrics before the change".into());
        };
        let deadline = Instant::now() + self.timeouts.reload;
        while Instant::now() < deadline {
            if let Ok(now) = self.metrics.scrape() {
                if now.reload_errors_total > before.reload_errors_total {
                    return Reload::Refused("Vector refused the reload".into());
                }
                if now.reloaded_total > before.reloaded_total {
                    return Reload::Confirmed;
                }
                if let (Some(then), Some(up)) = (before.uptime_seconds, now.uptime_seconds) {
                    if up + 1.0 < then {
                        return Reload::Confirmed;
                    }
                }
            }
            thread::sleep(self.timeouts.poll);
        }
        Reload::Unconfirmed(format!(
            "the reload was not confirmed within {} s",
            self.timeouts.reload.as_secs()
        ))
    }
}

enum Reload {
    Confirmed,
    Refused(String),
    Unconfirmed(String),
}

fn mark_rolled_back(
    report: &mut ApplyReport,
    current: &BTreeMap<String, String>,
    candidate: &BTreeMap<String, String>,
    reason: &str,
) {
    for (name, outcome) in report.files.iter_mut() {
        let changed = current.get(name) != candidate.get(name);
        if !changed {
            continue;
        }
        let rolled_back = match &*outcome {
            FileOutcome::Applied { version } => FileOutcome::Refused {
                version: version.clone(),
                reason: format!("Vector did not run with it: {reason}"),
                kept: current.get(name).map(|_| String::new()),
            },
            FileOutcome::Removed => FileOutcome::RemovalRefused {
                version: String::new(),
                reason: format!("Vector did not run without it: {reason}"),
            },
            other => other.clone(),
        };
        *outcome = rolled_back;
    }
}

/// Source id -> file name, for every source a sent file's spec names (refused or not).
fn sources_of(desired: &HostConfiguration) -> BTreeMap<String, String> {
    let mut out = BTreeMap::new();
    for file in &desired.files {
        if let Some(serde_json::Value::Object(sources)) = file.spec.get("sources") {
            for id in sources.keys() {
                out.insert(id.clone(), file.name.clone());
            }
        }
    }
    out
}

/// What the deletion rule needs of every `file` source of the configuration's specs that parse.
pub fn policies_of(desired: &HostConfiguration) -> Vec<crate::host_config::SourcePolicy> {
    desired
        .files
        .iter()
        .filter_map(|file| schema::FileSpec::parse(&file.spec).ok())
        .flat_map(|spec| spec.policies())
        .collect()
}

#[cfg(test)]
mod tests {
    use super::*;

    /// Real `vector validate` output (0.63) for a remap that read /etc/shadow and for VRL that
    /// quoted a literal: none of the quoted text survives.
    #[test]
    fn the_summary_keeps_error_lines_and_drops_what_vector_quoted() {
        let shadow = "\u{221a} Loaded [\"/x/bad2.json\"]\n\nTransform errors\n----------------\nx Transform \"t\": \nerror[E203]: syntax error\n  \u{250c}\u{2500} :1:5\n  \u{2502}\n1 \u{2502} root:*:20714:0:99999:7:::\n  \u{2502}     ^\n  \u{2502}     unexpected syntax token: \"Colon\"\n  = see language documentation at https://vrl.dev\n\nerror[E203]: syntax error\n2 \u{2502} daemon:*:20714:0:99999:7:::\n";
        assert_eq!(
            summary(shadow, Some(78)),
            "vector validate exited 78: Transform \"t\"; error[E203]: syntax error"
        );
        let literal = "x Transform \"t\": \nerror[E203]: syntax error\n1 \u{2502} .a = \"TOPSECRET-LITERAL\" +++ ((vrl\nx invalid type: string \"TOPSECRET-LITERAL\", expected u64\nx unknown field `rout`, expected one of `route`, `reroute_unmatched`\nx Error while retrieving secret from backend \"store\": secret for key 'nobody' was not retrieved.\nx unclosed \"quote TOPSECRET";
        let short = summary(literal, Some(78));
        assert!(!short.contains("TOPSECRET"), "{short}");
        assert!(
            short.contains("invalid type: string \"…\", expected u64"),
            "{short}"
        );
        assert!(short.contains("unknown field `rout`"), "{short}");
        assert!(short.contains("key 'nobody'"), "{short}");
        assert!(short.ends_with("unclosed …"), "{short}");
        assert_eq!(
            summary("garbage only", None),
            "vector validate was killed: no error line"
        );
    }
}
