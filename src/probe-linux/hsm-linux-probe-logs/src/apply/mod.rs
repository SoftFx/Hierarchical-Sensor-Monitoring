//! Applying a host configuration to Vector (ADR-0026 points 15 and 16).
//!
//! Vector does not start at all while an invalid file is in its watched folder, so nothing gets
//! there unchecked:
//!
//! 0. every file's spec is checked against the schema and the host's policy and rendered into
//!    Vector's JSON by the helper (`crate::schema`); a spec that breaks a rule is refused before
//!    anything runs, and a file in effect that a narrowed policy no longer allows stops Vector and
//!    is removed, with the inputs that named it, so what is left is a set Vector takes;
//! 1. the helper writes its own base file (`00-base.json`: the data directory, the API off,
//!    internal metrics through a `socket` sink to the helper's unix socket, and the `file`
//!    secret backend) and the log store's logins into a staging folder that only root writes;
//! 2. all the changes are tried there at once on top of the set in effect, and when that is refused
//!    every changed or new file alone and every removed file away, each with `vector validate
//!    --no-environment --resolve-secrets` (without `--resolve-secrets` a reference to a missing
//!    secret passes and then stops Vector), run as its own user (`hsm-vector-validate`, never
//!    Vector's: the running Vector must not reach the validate process through
//!    `/proc/<pid>/root`), with a timeout. A file that fails is refused and the last good one
//!    stays, with the login it names when that is sent no more; files that need one another are
//!    tried again until nothing changes. What validate printed is never passed on: only its error
//!    lines, with quoted text removed and the logins redacted;
//! 3. the logins, the base file and the accepted files are written into place atomically;
//! 4. Vector's reload is confirmed from its metrics: `vector_reloaded_total` went up. A reload
//!    Vector refused rolls the files back. A reload not confirmed within the timeout — a sink
//!    whose request is in retry never finishes reloading — is followed by a restart. A Vector
//!    that does not come up with the new files is rolled back to the last good ones.
//!
//! The `local` folder beside `config/` ([`local`], #2118 part 8) is Vector's second
//! `--config-dir`: a configuration the host's administrator writes by hand, which the agent never
//! writes or deletes. Every `vector validate` above takes it too (`--config-dir`), as Vector loads
//! both. A broken file there would refuse every change and, after any restart, keep Vector from
//! starting, so the apply first judges the folder on top of the set in effect (a folder someone
//! but the administrators could have written fails without a validate); when it is what
//! fails, nothing is changed this time (no file written, no reload, no restart: Vector keeps
//! running its last good configuration, which a reload it refused leaves in place) and the report
//! says why. Any change in the folder makes the next pass apply again. A configuration with no
//! file is not held: Vector stops, and the folder is read only while it runs.
//!
//! Vector runs while the applied set has at least one file; a configuration with none stops and
//! disables it. Of the data directory only the read positions of a source that is gone are
//! removed (#2102), once Vector runs without it ([`remove_stale_checkpoints`]): gone means neither
//! in the files nor in the server's `knownSources` (a source switched off keeps them), and with no
//! `knownSources` nothing is gone. The container buffer and everything else in it stay.
//!
//! The algorithm is the same on every host (#2040, part W2): [`Applier`] reaches the host only
//! through traits — [`Validator`] (`vector validate`), [`VectorService`] (start, stop, reload),
//! [`MetricsSource`] (the reload check) and [`StateFs`] (where the state is, how it is written and
//! who owns it). The Linux implementations are `unix` ([`Layout`], [`VectorValidate`]) and
//! `crate::service::Systemd`; the Windows ones are step 3's.

use std::collections::{BTreeMap, BTreeSet};
use std::fs;
use std::path::{Path, PathBuf};
use std::thread;
use std::time::{Duration, Instant, SystemTime};

use serde::{Deserialize, Serialize};
use serde_json::{json, Value};

use crate::additional::{self, Served};
use crate::claims::{self, ProductTag};
use crate::host_config::{ConfigFile, HostConfiguration, Secrets, BASE_FILE};
use crate::metrics::{MetricsSource, VectorMetrics};
use crate::platform::PathFlavor;
use crate::policy::{is_system_log_not_allowed, Policy};
use crate::prune::{self, Pruned};
use crate::schema;
use crate::service::VectorService;
use crate::status::LocalStatus;
use crate::topology::{configured_source, container_files_of, Topology};

pub mod local;
#[cfg(target_os = "linux")]
mod unix;
#[cfg(target_os = "linux")]
pub use unix::{base_file, Layout, VectorValidate};

/// The state of the host the helper runs on, when nothing else is named.
#[cfg(target_os = "linux")]
pub type HostState = Layout;
/// No state implementation on this host yet (#2040, part W2 step 3 adds Windows').
#[cfg(not(target_os = "linux"))]
pub type HostState = ();

/// Where the helper keeps Vector's configuration and state, and how it writes there: the host's
/// part of applying. Below [`StateFs::state_dir`]: `config/` (Vector's watched folder),
/// `staging/` (where every change is validated first), `incoming/` (where the files bound for
/// `config/` are written before they are moved there together), `shared/` (what Vector reads
/// besides its configuration: the logins, the metrics endpoint), `data/` (Vector's own) and
/// `applied.json`. Every write is atomic: a reader sees the old file or the new one, never a part.
pub trait StateFs {
    fn state_dir(&self) -> &Path;
    fn config_dir(&self) -> PathBuf {
        self.state_dir().join("config")
    }
    fn staging_dir(&self) -> PathBuf {
        self.state_dir().join("staging")
    }
    /// Where the files bound for `config/` are written before they are moved there together
    /// (#2113). Vector reloads on any change in its folder: it must see neither a temp file nor
    /// the first file of a change while the next one is still being written.
    fn incoming_dir(&self) -> PathBuf {
        self.state_dir().join("incoming")
    }
    /// The set being validated, beside the staging base file and logins.
    fn staging_set(&self) -> PathBuf {
        self.staging_dir().join("set")
    }
    fn data_dir(&self) -> PathBuf {
        self.state_dir().join("data")
    }
    /// The `local` folder ([`local`]): Vector's second configuration folder, never written here.
    fn local_dir(&self) -> PathBuf {
        self.state_dir().join(local::DIR)
    }
    fn shared_dir(&self) -> PathBuf {
        self.state_dir().join("shared")
    }
    fn secrets_file(&self) -> PathBuf {
        self.shared_dir().join("secrets.json")
    }
    fn applied_file(&self) -> PathBuf {
        self.state_dir().join("applied.json")
    }
    /// The base file, its secret backend reading `secrets_file` (the live logins or the staged
    /// ones), its internal metrics going where the host's [`MetricsSource`] reads them.
    fn base_file(&self, secrets_file: &Path) -> String;
    /// A folder only the helper writes, which Vector may read.
    fn own_dir(&self, path: &Path) -> Result<(), String>;
    /// Vector's data directory: created when missing, never changed once there.
    fn prepare_data_dir(&self, path: &Path) -> Result<(), String>;
    /// The `local` folder: created empty when missing (Vector does not start without it), and
    /// nothing done to it or in it once there.
    fn prepare_local_dir(&self, path: &Path) -> Result<(), String> {
        if fs::symlink_metadata(path).is_ok() {
            return Ok(());
        }
        fs::create_dir(path).map_err(|error| io_error("create", path, error))
    }
    /// A file Vector reads (its configuration) and may not change.
    fn write_shared(&self, path: &Path, bytes: &[u8]) -> std::io::Result<()>;
    /// The logins, for Vector's `file` secret backend.
    fn write_secrets(&self, path: &Path, secrets: &Secrets) -> std::io::Result<()>;
    /// A file only the helper reads.
    fn write_private(&self, path: &Path, bytes: &[u8]) -> std::io::Result<()>;
    /// Move the written file `from` over `to` in one step (a rename in the same volume): a
    /// reader of `to` sees the old file or the new one.
    fn move_into(&self, from: &Path, to: &Path) -> std::io::Result<()>;
    /// Make the moves into the folder `dir` durable.
    fn sync_dir(&self, dir: &Path) -> std::io::Result<()>;
}

/// The base file of every host: the data directory, the API off, the `file` secret backend over
/// `secrets_file`, and Vector's internal metrics (the series the helper reads) into
/// `metrics_sink`, the host's way to the helper (its input is the filter
/// [`crate::metrics::METRIC_FILTER_ID`], whose drops are not counted as discarded events).
pub fn base_file_with(data_dir: &Path, secrets_file: &Path, metrics_sink: Value) -> String {
    let mut transforms = serde_json::Map::new();
    transforms.insert(
        crate::metrics::METRIC_FILTER_ID.into(),
        json!({
            "type": "filter",
            "inputs": ["hsm_internal_metrics"],
            "condition": format!(
                "includes({}, .name)",
                serde_json::to_string(crate::metrics::SENT_SERIES).unwrap_or_default()
            )
        }),
    );
    let base = json!({
        "data_dir": data_dir,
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
        "transforms": transforms,
        "sinks": {
            "hsm_metrics": metrics_sink
        }
    });
    let mut text = serde_json::to_string_pretty(&base).unwrap_or_default();
    text.push('\n');
    text
}

/// `vector validate` over a set of files and configuration folders.
pub trait Validator {
    /// `Err(reason)` when Vector refuses the set: `files` (`--config-json` each) and every file
    /// Vector loads from `dirs` (`--config-dir` each: the `local` folder).
    fn validate(&mut self, files: &[PathBuf], dirs: &[PathBuf]) -> Result<(), String>;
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

/// How the refusal of a file pruned of every component starts, before the notes of what it lost.
const LEFT_TO_RUN: &str = "nothing of it is left to run: ";

impl FileOutcome {
    /// Refused only because the computer's own log is not allowed on this host.
    pub fn waits_for_system_log(&self) -> bool {
        matches!(self, FileOutcome::Refused { reason, .. } if is_system_log_not_allowed(reason))
    }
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
    /// The checkpoint folders (`data/src-<id>`) removed after the apply: their sources are gone,
    /// neither sent nor known ([`remove_stale_checkpoints`]).
    #[serde(default, skip_serializing_if = "Vec::is_empty")]
    pub checkpoints_removed: Vec<String>,
    /// What could not be removed of them, and why. Not a failed apply: the folders are tried
    /// again on the next apply.
    #[serde(default, skip_serializing_if = "Vec::is_empty")]
    pub checkpoint_problems: Vec<String>,
    /// The `local` folder as this apply judged it; `None` when the apply did not get that far.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub local: Option<LocalStatus>,
    /// What the folder held when it was judged, and whether it was trusted (or why it could not
    /// be listed): a pass that finds it otherwise applies again.
    #[serde(skip)]
    pub local_listing: Option<Result<local::Snapshot, String>>,
    /// The additional products the apply was made for (#2118 part 6c): what the sweep of every
    /// later pass keeps of their read positions.
    #[serde(skip)]
    pub additional: Served,
    /// The spec of each file in effect after the apply, whatever came of it, with what its
    /// container sources leave out ([`claims::said`]).
    #[serde(skip)]
    pub in_effect: BTreeMap<String, Value>,
}

impl ApplyReport {
    /// Whether the `local` folder `dir` is otherwise than when this apply judged it (a file added,
    /// removed or edited, or its trust changed): the next pass applies again, so the folder's state
    /// and HSM's changes it held follow it. False when the apply did not judge it.
    pub fn local_changed(&self, dir: &Path) -> bool {
        self.local_listing
            .as_ref()
            .is_some_and(|then| *then != local::snapshot(dir))
    }

    /// One log line per checkpoint folder removed (the ones that could not be are problems).
    pub fn checkpoint_notes(&self) -> Vec<String> {
        removal_notes(&self.checkpoints_removed)
    }

    /// Whether the apply is worth trying again after the retry period: not everything sent is
    /// in effect. A checkpoint folder that could not be removed is not a reason: every pass sweeps
    /// again ([`Applier::sweep_checkpoints`]).
    pub fn retry_wanted(&self) -> bool {
        !self.complete()
    }

    /// Why the source file `name` is not in effect in the version sent with the rest of its
    /// product's configuration (its pipeline); `None`: it is.
    pub fn not_in_effect(&self, name: &str) -> Option<String> {
        if let VectorOutcome::Failed { reason } = &self.vector {
            return Some(format!("Vector does not run with it: {reason}"));
        }
        if !self.files.contains_key(name) {
            return Some(format!("{name} was not applied"));
        }
        let tag = additional::tag_of_name(name);
        self.files
            .iter()
            .filter(|(other, _)| {
                *other == name
                    || (additional::tag_of_name(other) == tag
                        && !self.sources.values().any(|file| file == *other))
            })
            .find_map(|(other, outcome)| match outcome {
                FileOutcome::Refused {
                    version, reason, ..
                } => Some(format!("{other} {version}: {reason}")),
                _ => None,
            })
    }

    /// The part of the report about one product (#2118 part 6c): its files, sources and pruning
    /// notes, with what is shared (Vector, the logins, the `local` folder). `tag: None` is the
    /// agent's own product, whose names carry no tag; `Some(tag)` an additional product's.
    pub fn part(&self, tag: Option<&str>) -> ApplyReport {
        let ours = |name: &str| additional::tag_of_name(name) == tag;
        ApplyReport {
            files: self
                .files
                .iter()
                .filter(|(name, _)| ours(name))
                .map(|(name, outcome)| (name.clone(), outcome.clone()))
                .collect(),
            sources: self
                .sources
                .iter()
                .filter(|(_, file)| ours(file))
                .map(|(id, file)| (id.clone(), file.clone()))
                .collect(),
            pruned: self
                .pruned
                .iter()
                .filter(|(name, _)| ours(name))
                .map(|(name, notes)| (name.clone(), notes.clone()))
                .collect(),
            checkpoints_removed: self
                .checkpoints_removed
                .iter()
                .filter(|name| ours(name))
                .cloned()
                .collect(),
            ..self.clone()
        }
    }

    /// Everything sent is in effect, but for the computer's own log while nobody has allowed it on
    /// this host: that is the administrator's choice, not a failed apply, and the next pass after
    /// the policy changes applies it. Its source still says why it is not read.
    pub fn complete(&self) -> bool {
        self.files.values().all(|outcome| {
            matches!(outcome, FileOutcome::Applied { .. } | FileOutcome::Removed)
                || outcome.waits_for_system_log()
        }) && !matches!(self.secrets, Some(Err(_)))
            && self.pruned.is_empty()
            && !matches!(
                self.vector,
                VectorOutcome::RolledBack { .. } | VectorOutcome::Failed { .. }
            )
    }
}

/// What `applied.json` keeps: the configuration version, and each file's version and spec.
#[derive(Clone, Debug, Default, PartialEq, Eq, Serialize, Deserialize)]
pub struct AppliedState {
    pub version: String,
    pub files: BTreeMap<String, String>,
    /// The spec each file was rendered from, with what its container sources leave out; none of a
    /// file an agent before 0.18.18 applied. A file kept while its new version is refused is
    /// rendered from it again ([`claims::as_sent`]).
    #[serde(default)]
    pub specs: BTreeMap<String, Value>,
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
pub struct Applier<V, S, M, L = HostState> {
    pub layout: L,
    pub validator: V,
    pub service: S,
    pub metrics: M,
    pub timeouts: Timeouts,
    pub containers: ContainersNow,
}

/// What the helper knows of the host's containers for an apply (#2208).
#[derive(Debug, Default)]
pub struct ContainersNow {
    /// The specs in effect whose containers changed, with those of now, by file.
    pub refreshed: BTreeMap<String, Value>,
    /// The last of them an apply took: it is not due for the same ones again.
    tried: BTreeMap<String, Value>,
    /// The short ids of the containers there are; `None`: not known.
    pub present: Option<BTreeSet<String>>,
}

impl ContainersNow {
    /// Whether files in effect are to read other containers than at the last apply.
    pub fn due(&self) -> bool {
        !self.refreshed.is_empty() && self.refreshed != self.tried
    }
}

pub(crate) fn io_error(what: &str, path: &Path, error: std::io::Error) -> String {
    format!("cannot {what} {}: {error}", path.display())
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

/// The file sources and sinks in effect: the base file and every file of Vector's watched folder
/// `config` (`<state dir>/config`). Reads only.
pub fn topology_in(config: &Path) -> Result<Topology, String> {
    let mut texts = vec![(
        BASE_FILE.to_string(),
        fs::read_to_string(config.join(BASE_FILE))
            .map_err(|error| io_error("read", &config.join(BASE_FILE), error))?,
    )];
    texts.extend(read_set(config)?);
    Topology::from_files(
        texts
            .iter()
            .map(|(name, text)| (name.as_str(), text.as_str())),
    )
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

impl<V: Validator, S: VectorService, M: MetricsSource, L: StateFs + Clone> Applier<V, S, M, L> {
    /// The file sources and sinks in effect now, from the files in the watched folder.
    pub fn topology_in_effect(&self) -> Result<Topology, String> {
        topology_in(&self.layout.config_dir())
    }

    /// The specs of `applied.json`, as they were rendered.
    pub fn applied_specs(&self) -> BTreeMap<String, Value> {
        AppliedState::read(&self.layout.applied_file()).specs
    }

    /// The spec of each file in effect; of one only its text is known of, what that says.
    fn specs_in_effect(&self, policy: &Policy) -> BTreeMap<String, Value> {
        let mut specs = AppliedState::read(&self.layout.applied_file()).specs;
        read_set(&self.layout.config_dir())
            .unwrap_or_default()
            .into_iter()
            .map(|(name, text)| {
                let spec = specs.remove(&name);
                let spec = spec.filter(|spec| is_spec_of(spec, &text, policy));
                (name, spec.unwrap_or_else(|| claims::of_text(&text)))
            })
            .collect()
    }

    /// What is in effect, by product, with its logins (for a product whose handover is missing when
    /// the agent starts). What was sent last is not known, nor (after an agent before 0.18.18) how
    /// a file was sent, so every file has the spec `null`: an apply leaves it as it is.
    pub fn products_in_effect(&self) -> BTreeMap<ProductTag, HostConfiguration> {
        let applied = AppliedState::read(&self.layout.applied_file());
        let mut products: BTreeMap<ProductTag, HostConfiguration> = BTreeMap::new();
        let of = |name: &str| additional::tag_of_name(name).map(str::to_string);
        for name in read_set(&self.layout.config_dir())
            .unwrap_or_default()
            .into_keys()
        {
            let tag = of(&name);
            let product = products.entry(tag.clone()).or_default();
            if tag.is_none() {
                // Of another product it is not known.
                product.version.clone_from(&applied.version);
            }
            product.files.push(ConfigFile {
                version: applied.files.get(&name).cloned().unwrap_or_default(),
                name,
                spec: Value::Null,
            });
        }
        for (key, value) in self.secrets_in_effect().unwrap_or_default().0 {
            if let Some(product) = products.get_mut(&of(&key)) {
                product.secrets.0.insert(key, value);
            }
        }
        products
    }

    /// The container names each source of the files in effect reads through the Docker socket, as an
    /// agent before 0.19.0 rendered them.
    pub fn read_through_docker(&self) -> BTreeMap<String, Vec<String>> {
        let mut names = BTreeMap::new();
        for text in read_set(&self.layout.config_dir())
            .unwrap_or_default()
            .values()
        {
            let file: Value = serde_json::from_str(text).unwrap_or_default();
            for (id, source) in file["sources"].as_object().into_iter().flatten() {
                if let Ok(read) = serde_json::from_value(source["include_containers"].clone()) {
                    names.insert(id.clone(), read);
                }
            }
        }
        names
    }

    /// The ids of the sources in the files Vector has; `None`: not known.
    pub fn sources_in_effect(&self) -> Option<BTreeSet<String>> {
        let mut ids = BTreeSet::new();
        for text in read_set(&self.layout.config_dir()).ok()?.values() {
            let file: Value = serde_json::from_str(text).ok()?;
            ids.extend(
                file["sources"]
                    .as_object()
                    .into_iter()
                    .flatten()
                    .map(|(id, _)| id.clone()),
            );
        }
        Some(ids)
    }

    /// When the Vector of an agent before 0.19.0 was stopped: what the package's postinst left, as
    /// the new unit may have started and failed since (its old configuration needs the Docker
    /// socket), else what systemd says.
    pub fn stopped_before(&mut self) -> Option<SystemTime> {
        let left = self.layout.state_dir().join("upgraded");
        let upgraded = fs::symlink_metadata(&left).and_then(|m| m.modified()).ok();
        let _ = fs::remove_file(&left);
        upgraded.or_else(|| self.service.last_stop())
    }

    fn save_applied(&self, state: &AppliedState) -> Result<(), String> {
        let path = self.layout.applied_file();
        let text = serde_json::to_string_pretty(state).unwrap_or_default();
        self.layout
            .write_private(&path, text.as_bytes())
            .map_err(|error| io_error("write", &path, error))
    }

    fn secrets_in_effect(&self) -> Option<Secrets> {
        let bytes = fs::read(self.layout.secrets_file()).ok()?;
        serde_json::from_slice(&bytes).ok().map(Secrets)
    }

    /// Validate the staging set (staging base + every file in it) with the folders `dirs` (the
    /// `local` folder, or none).
    fn validate_staging(&mut self, secrets: &Secrets, dirs: &[PathBuf]) -> Result<(), String> {
        self.validate_files(secrets, true, dirs)
    }

    /// Validate the staging base, with the staging set when `set`, and the folders `dirs`.
    fn validate_files(
        &mut self,
        secrets: &Secrets,
        set: bool,
        dirs: &[PathBuf],
    ) -> Result<(), String> {
        let mut files = vec![self.layout.staging_dir().join(BASE_FILE)];
        if set {
            let set = self.layout.staging_set();
            let mut names: Vec<_> = read_set(&set)?.into_keys().collect();
            names.sort();
            files.extend(names.into_iter().map(|name| set.join(name)));
        }
        self.validator
            .validate(&files, dirs)
            .map_err(|reason| redact(&reason, secrets))
    }

    /// The `local` folder's files and whether it is trusted, before any validate: `Ok(files)`, or
    /// `Err(error)` when it cannot be listed (Vector could not load it either) or is not trusted
    /// ([`local`]: someone but the administrators could have written it). Whether it validates
    /// is judged by the apply, against the set it reaches.
    fn local_files(&mut self, report: &mut ApplyReport) -> Result<u32, String> {
        let dir = self.layout.local_dir();
        let snapshot = self
            .layout
            .prepare_local_dir(&dir)
            .and_then(|()| local::snapshot(&dir));
        report.local_listing = Some(snapshot.clone());
        let snapshot = match snapshot {
            Ok(snapshot) => snapshot,
            Err(error) => {
                report.local = Some(LocalStatus::invalid(0, error.clone()));
                return Err(error);
            }
        };
        let files = u32::try_from(snapshot.entries.len()).unwrap_or(u32::MAX);
        if let Some(why) = snapshot.untrusted {
            let error = format!("not trusted: {why}");
            report.local = Some(LocalStatus::invalid(files, error.clone()));
            return Err(error);
        }
        Ok(files)
    }

    /// Make the staging set `set`, file for file.
    fn stage_set(&self, set: &BTreeMap<String, String>) -> Result<(), String> {
        for name in read_set(&self.layout.staging_set())?.into_keys() {
            if !set.contains_key(&name) {
                self.stage(&name, None)?;
            }
        }
        for (name, text) in set {
            self.stage(name, Some(text))?;
        }
        Ok(())
    }

    /// The rounds of an apply (see the module): prune the set aimed at, try every change on top of
    /// the set in effect (staged), all at once and then one by one, with the folders `dirs` until
    /// nothing more can be taken, then what was reached with its logins. Records the pruning in
    /// `report`; an error when the set in effect itself does not validate.
    fn reach(
        &mut self,
        desired: &HostConfiguration,
        originals: &BTreeMap<String, Result<String, String>>,
        current: &BTreeMap<String, String>,
        old_secrets: Option<&Secrets>,
        dirs: &[PathBuf],
        report: &mut ApplyReport,
    ) -> Result<Reached, String> {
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
        // With the logins sent and those that go, so no file in effect is in another's way because
        // its own are gone (two products removed at once). What a file that stays names is kept.
        let mut logins = desired.secrets.clone();
        for (key, value) in old_secrets.iter().flat_map(|old| &old.0) {
            logins.0.entry(key.clone()).or_insert(value.clone());
        }
        if logins != desired.secrets {
            self.stage_secrets(&logins)?;
        }
        let mut refused_by_vector: BTreeSet<String> = BTreeSet::new();
        let mut emptied: BTreeMap<String, String> = BTreeMap::new();
        for _round in 0..=originals.len() {
            let mut aim = BTreeMap::new();
            for (name, original) in originals {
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
            for (name, original) in originals {
                if original.is_err() || refused_by_vector.contains(name) {
                    continue;
                }
                let notes = pruned.notes.get(name);
                let text = if pruned.emptied.contains(name) {
                    // Nothing of it can run: it goes like a file no longer sent.
                    let why = notes.map(|notes| notes.join("; ")).unwrap_or_default();
                    emptied.insert(name.clone(), format!("{LEFT_TO_RUN}{why}"));
                    Err(String::new())
                } else {
                    if let Some(notes) = notes {
                        report.pruned.insert(name.clone(), notes.clone());
                    }
                    Ok(pruned.files[name].clone())
                };
                rendered.insert(name.clone(), text);
            }
            let mut pending: BTreeSet<String> = rendered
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
            // All of it at once first: changes that need one another (a source that goes and the
            // pipelines that read it) pass together. Only when that is refused, one by one.
            let new_text = |name: &String| rendered.get(name).and_then(|text| text.as_deref().ok());
            if pending.len() > 1 {
                for name in &pending {
                    self.stage(name, new_text(name))?;
                }
                let all = self.validate_staging(&logins, dirs).is_ok();
                for name in &pending {
                    if !all {
                        self.stage(name, candidate.get(name).map(String::as_str))?;
                        continue;
                    }
                    reasons.remove(name);
                    match new_text(name) {
                        Some(text) => candidate.insert(name.clone(), text.to_string()),
                        None => candidate.remove(name),
                    };
                }
                if all {
                    pending.clear();
                }
            }
            loop {
                let mut progress = false;
                // The own files first, then each other product's (#2118 part 6c-2): when two
                // claim what Vector lets only one component have (a Windows event log channel),
                // the own configuration keeps it and the other product is refused, never the
                // other way round.
                let mut order: Vec<String> = pending.iter().cloned().collect();
                order.sort_by_key(|name| additional::tag_of_name(name).is_some());
                for name in order {
                    let new = new_text(&name);
                    self.stage(&name, new)?;
                    match self.validate_staging(&logins, dirs) {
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
        let staged = logins.clone();
        logins.0.retain(|key, _| {
            desired.secrets.0.contains_key(key)
                || candidate
                    .values()
                    .any(|text| logins_named(text).any(|named| named == key))
        });
        if logins != staged {
            self.stage_secrets(&logins)?;
        }
        self.validate_staging(&logins, dirs)
            .map_err(|reason| format!("the configuration in effect does not validate: {reason}"))?;
        for (name, why) in emptied {
            let reason = match reasons.remove(&name) {
                Some(stays) if candidate.contains_key(&name) => {
                    format!("{why}; the version in effect stays: {stays}")
                }
                _ => why,
            };
            reasons.insert(name, reason);
        }

        Ok(Reached {
            candidate,
            rendered,
            reasons,
            logins,
        })
    }

    fn staged_secrets(&self) -> PathBuf {
        self.layout.staging_dir().join("secrets.json")
    }

    fn stage_secrets(&self, secrets: &Secrets) -> Result<(), String> {
        let path = self.staged_secrets();
        self.layout
            .write_secrets(&path, secrets)
            .map_err(|error| io_error("write", &path, error))
    }

    fn stage(&self, name: &str, text: Option<&str>) -> Result<(), String> {
        let path = self.layout.staging_set().join(name);
        match text {
            Some(text) => self
                .layout
                .write_shared(&path, text.as_bytes())
                .map_err(|error| io_error("write", &path, error)),
            None => match fs::remove_file(&path) {
                Ok(()) => Ok(()),
                Err(error) if error.kind() == std::io::ErrorKind::NotFound => Ok(()),
                Err(error) => Err(io_error("remove", &path, error)),
            },
        }
    }

    /// Apply `desired` within `policy`. Never panics on bad input; every refusal is in the report.
    /// No additional product is known: the read positions of an additional product's source are
    /// left as they are ([`Applier::apply_with`]).
    pub fn apply(&mut self, desired: &HostConfiguration, policy: &Policy) -> ApplyReport {
        self.apply_with(desired, &Served::default(), policy)
    }

    /// [`Applier::apply`] of `desired`, the own configuration with the additional products'
    /// files and secrets beside it ([`additional::merge`]), for the additional products `served`
    /// (#2118 part 6c): the read positions of a source of a product served no more go too.
    pub fn apply_with(
        &mut self,
        desired: &HostConfiguration,
        served: &Served,
        policy: &Policy,
    ) -> ApplyReport {
        let mut report = ApplyReport {
            version: desired.version.clone(),
            files: BTreeMap::new(),
            secrets: None,
            vector: VectorOutcome::Unchanged,
            sources: sources_of(desired),
            pruned: BTreeMap::new(),
            checkpoints_removed: Vec::new(),
            checkpoint_problems: Vec::new(),
            local: None,
            local_listing: None,
            additional: served.clone(),
            in_effect: BTreeMap::new(),
        };
        let applied = desired
            .check()
            .and_then(|()| self.apply_checked(desired, policy, &mut report));
        report.in_effect = self.specs_in_effect(policy);
        match applied {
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
        for dir in [
            layout.state_dir().to_path_buf(),
            layout.shared_dir(),
            layout.config_dir(),
            layout.incoming_dir(),
            layout.staging_dir(),
            layout.staging_set(),
        ] {
            layout.own_dir(&dir)?;
        }
        layout.prepare_data_dir(&layout.data_dir())?;
        let mut applied = AppliedState::read(&layout.applied_file());
        let mut current = read_set(&layout.config_dir())?;
        let current_secrets = self.secrets_in_effect();
        let live_base = layout.base_file(&layout.secrets_file());
        let base_changed = fs::read_to_string(layout.config_dir().join(BASE_FILE))
            .ok()
            .as_deref()
            != Some(&live_base);
        let old_secrets = current_secrets.as_ref();
        let secrets_changed = old_secrets != Some(&desired.secrets);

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
        // The set in effect with nothing left out for another source: what every change is tried on
        // top of, so a file that stays because its new version is refused leaves nothing out for a
        // source that may be gone (#2118).
        // With the containers of now: one made again goes on to be read (#2208).
        self.containers.tried.clone_from(&self.containers.refreshed);
        let mut kept = applied.specs.clone();
        for (name, spec) in &mut kept {
            if let Some(now) = self.containers.refreshed.get(name) {
                spec.clone_from(now);
            }
        }
        let mut plain = current.clone();
        for (name, text) in &mut plain {
            let Some(spec) = kept.get(name) else {
                continue;
            };
            if claims::reads_containers(spec) {
                if let Ok(rendered) = schema::render(&claims::as_sent(spec), policy) {
                    *text = rendered;
                }
            }
        }
        // Nor does it name an input that is not there (a source the policy took, a set written only
        // in part): several products' pipelines would each keep the others from being mended.
        let Pruned { files, emptied, .. } = prune::prune(&plain);
        plain = files;
        plain.retain(|name, _| !emptied.contains(name));
        if !disallowed.is_empty() {
            // Vector is stopped and some readers are gone: what is left reads all it may.
            self.write_set(&current, &plain, None)?;
            current.clone_from(&plain);
            applied.files.retain(|name, _| plain.contains_key(name));
            kept.retain(|name, _| plain.contains_key(name));
            for spec in kept.values_mut() {
                *spec = claims::as_sent(spec);
            }
            applied.specs.clone_from(&kept);
            self.save_applied(&applied)?;
        }

        // Staging: the base pointing at the staged logins, the logins, the set in effect.
        self.stage_secrets(&desired.secrets)?;
        layout
            .write_shared(
                &layout.staging_dir().join(BASE_FILE),
                layout.base_file(&self.staged_secrets()).as_bytes(),
            )
            .map_err(|error| io_error("write", &layout.staging_dir().join(BASE_FILE), error))?;
        self.stage_set(&plain)?;

        // The `local` folder (see the module). A configuration with no file stops Vector, which then
        // reads the folder no more: it is neither judged nor reported, and never holds the stop.
        // Otherwise it must be trusted, and it is blamed only when the set this apply reaches
        // validates without it and fails with it: a local file may read from a component only the
        // configuration sent has (a fresh host, the first configuration after an empty one, a file
        // a narrowed policy removed), and a failure of HSM's own set is not its.
        let with_local = vec![layout.local_dir()];
        let held = Held {
            applied: &applied,
            current: &current,
            disallowed: &disallowed,
            stopped_for_policy,
            secrets_changed,
        };
        let local_files = if desired.files.is_empty() {
            None
        } else {
            match self.local_files(report) {
                Ok(files) => Some(files),
                Err(error) => return self.hold(desired, &held, false, &error, report),
            }
        };
        // What each container source leaves out, decided as if everything sent were taken; when a
        // product proves not to be (a file of it refused, or not removed), decided again without it
        // and tried from the start, before anything is in place (#2118, [`claims`]). The products
        // left out only grow, so this ends.
        let mut not_clean: BTreeSet<ProductTag> = BTreeSet::new();
        let (reached, sent) = loop {
            let mut sent = desired.files.clone();
            claims::decide(&mut sent, &not_clean);
            // Each file's spec, checked and rendered: a refusal here never reaches `vector validate`.
            let originals: BTreeMap<String, Result<String, String>> = sent
                .iter()
                .map(|file| {
                    let text = match plain.get(&file.name) {
                        // [`Applier::products_in_effect`]
                        Some(text) if file.spec.is_null() => Ok(text.clone()),
                        None if file.spec.is_null() => Err("it is no longer in effect".into()),
                        _ => schema::render(&file.spec, policy).and_then(|text| {
                            let not_sent = logins_named(&text)
                                .find(|key| !desired.secrets.0.contains_key(*key))
                                .map(|key| format!("it names the login '{key}', not sent"));
                            not_sent.map_or(Ok(text), Err)
                        }),
                    };
                    (file.name.clone(), text)
                })
                .collect();
            let reached = match local_files {
                None => self.reach(desired, &originals, &plain, old_secrets, &[], report)?,
                // Valid with the set in effect: every change is tried with it, so a change that
                // clashes with it (a duplicate id) is refused alone.
                Some(files)
                    if files == 0
                        || self.validate_staging(&desired.secrets, &with_local).is_ok() =>
                {
                    report.local = Some(LocalStatus::valid(files));
                    self.reach(
                        desired,
                        &originals,
                        &plain,
                        old_secrets,
                        &with_local,
                        report,
                    )?
                }
                Some(files) => {
                    let without =
                        self.reach(desired, &originals, &plain, old_secrets, &[], report)?;
                    self.stage_set(&without.candidate)?;
                    if let Err(with) = self.validate_staging(&without.logins, &with_local) {
                        let error = local::first_error(&with);
                        report.local = Some(LocalStatus::invalid(files, error.clone()));
                        return self.hold(desired, &held, true, &error, report);
                    }
                    report.local = Some(LocalStatus::valid(files));
                    without
                }
            };
            let refused = reached.not_clean();
            if refused.is_subset(&not_clean) {
                break (reached, sent);
            }
            not_clean.extend(refused);
            self.stage_set(&plain)?;
            self.stage_secrets(&desired.secrets)?;
        };
        let Reached {
            candidate,
            rendered,
            reasons,
            logins,
        } = reached;
        let secrets_written = old_secrets != Some(&logins);

        // Outcomes per file.
        let version_of = |name: &str| applied.files.get(name).cloned();
        for file in &sent {
            let name = &file.name;
            let text = rendered
                .get(name)
                .and_then(|text| text.as_ref().ok())
                .map(String::as_str);
            let outcome = match reasons.get(name) {
                Some(reason)
                    if text.is_none() || candidate.get(name).map(String::as_str) != text =>
                {
                    FileOutcome::Refused {
                        version: file.version.clone(),
                        reason: redact(reason, &desired.secrets),
                        kept: candidate
                            .get(name)
                            .map(|_| version_of(name).unwrap_or_default()),
                    }
                }
                _ => FileOutcome::Applied {
                    version: file.version.clone(),
                },
            };
            report.files.insert(name.clone(), outcome);
        }
        // What was taken out matters only of a file applied without it.
        report
            .pruned
            .retain(|name, _| matches!(report.files.get(name), Some(FileOutcome::Applied { .. })));
        // Nor what reads the computer's own log where that is not allowed: no fault of the pipeline.
        let mut unread = Vec::new();
        let mut waiting_ids = BTreeSet::new();
        let mut waiting = None;
        for file in &desired.files {
            if let Some(outcome) = report
                .files
                .get(&file.name)
                .filter(|outcome| outcome.waits_for_system_log())
            {
                if let FileOutcome::Refused { reason, .. } = outcome {
                    waiting.get_or_insert_with(|| reason.clone());
                }
                for id in file.spec["transforms"].as_object().into_iter().flatten() {
                    unread.push(prune::no_longer_reads(id.0));
                    waiting_ids.insert(id.0.clone());
                }
            }
        }
        for notes in report.pruned.values_mut() {
            notes.retain(|note| !unread.iter().any(|end| note.ends_with(end.as_str())));
        }
        report.pruned.retain(|_, notes| !notes.is_empty());
        // A file left with nothing to run only because the computer's own log waits (what it read
        // from other files was only that) waits with it: the same reason, no failed apply.
        if let Some(waiting) = waiting {
            for file in &desired.files {
                let Some(FileOutcome::Refused { reason, .. }) = report.files.get_mut(&file.name)
                else {
                    continue;
                };
                let Some(why) = reason.strip_prefix(LEFT_TO_RUN) else {
                    continue;
                };
                // Its own components: what it lost of them follows from what it lost outside.
                let own: Vec<&String> = ["sources", "transforms", "sinks"]
                    .iter()
                    .filter_map(|kind| file.spec[*kind].as_object())
                    .flat_map(|components| components.keys())
                    .collect();
                let is_own = |input: &str| {
                    own.iter().any(|id| {
                        input == id.as_str()
                            || input
                                .strip_prefix(id.as_str())
                                .is_some_and(|rest| rest.starts_with('.'))
                    })
                };
                let outside: Vec<&str> = why
                    .split("; ")
                    .filter_map(|note| {
                        note.strip_suffix("' (not in effect)")
                            .and_then(|note| note.split_once("' no longer reads '"))
                            .map(|(_, input)| input)
                    })
                    .filter(|input| !is_own(input))
                    .collect();
                if !outside.is_empty() && outside.iter().all(|input| waiting_ids.contains(*input)) {
                    *reason = waiting.clone();
                }
            }
        }
        for name in disallowed.keys() {
            report
                .files
                .entry(name.clone())
                .or_insert(FileOutcome::Removed);
        }
        for name in current
            .keys()
            .filter(|name| !rendered.contains_key(name.as_str()))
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
            layout
                .write_secrets(&layout.secrets_file(), &logins)
                .map_err(|error| io_error("write", &layout.secrets_file(), error))?;
        }
        self.write_set(
            &current,
            &candidate,
            base_changed.then_some(live_base.as_str()),
        )?;
        let mut state = AppliedState {
            version: desired.version.clone(),
            ..AppliedState::default()
        };
        for name in candidate.keys() {
            let applied_now = matches!(report.files.get(name), Some(FileOutcome::Applied { .. }));
            let (version, spec) = match sent.iter().find(|file| file.name == *name) {
                Some(file) if applied_now && !file.spec.is_null() => {
                    (file.version.clone(), Some(file.spec.clone()))
                }
                _ => (
                    version_of(name).unwrap_or_default(),
                    kept.get(name).map(claims::as_sent),
                ),
            };
            state.files.insert(name.clone(), version);
            if let Some(spec) = spec {
                state.specs.insert(name.clone(), spec);
            }
        }
        self.save_applied(&state)?;

        // Back to the last good files and logins after a failure (`down`: Vector is not up).
        let back = |applier: &mut Self, report: &mut ApplyReport, reason: String, down: bool| {
            applier.write_set(&candidate, &current, None)?;
            if secrets_written {
                if let Some(old) = &current_secrets {
                    layout
                        .write_secrets(&layout.secrets_file(), old)
                        .map_err(|error| io_error("write", &layout.secrets_file(), error))?;
                }
                report.secrets = Some(Err(reason.clone()));
            }
            let state = AppliedState {
                version: applied.version.clone(),
                files: current
                    .keys()
                    .map(|name| (name.clone(), version_of(name).unwrap_or_default()))
                    .collect(),
                specs: applied.specs.clone(),
            };
            applier.save_applied(&state)?;
            mark_rolled_back(report, &current, &candidate, &applied, &reason);
            if current.is_empty() {
                applier.service.disable_and_stop()?;
                return Ok(VectorOutcome::Failed { reason });
            }
            if down {
                applier.metrics.forget();
                applier.service.restart()?;
                if let Err(still) = applier.wait_up() {
                    let reason = format!("{reason}; with what was in effect: {still}");
                    return Ok(VectorOutcome::Failed { reason });
                }
            } else if secrets_written {
                applier.service.reload()?;
            }
            Ok::<_, String>(VectorOutcome::RolledBack { reason })
        };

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
                // Nothing to go back to: one that is still up may only be slow.
                Err(reason)
                    if !files_changed || (current.is_empty() && self.service.is_active()?) =>
                {
                    VectorOutcome::Failed { reason }
                }
                Err(reason) => back(self, report, reason, true)?,
            }
        } else if files_changed || base_changed || secrets_written {
            if !files_changed && !base_changed {
                // Only the logins: the folder watch does not see them.
                self.service.reload()?;
            }
            // (why it failed, whether Vector is down and needs a restart after the rollback)
            let failure = match self.confirm_reload(before, &candidate) {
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
                Some((reason, down)) => back(self, report, reason, down)?,
            }
        } else {
            VectorOutcome::Unchanged
        };

        if sweep_due(desired, report) {
            let (removed, problems) = self.sweep(desired, report, candidate.values());
            report.checkpoints_removed = removed;
            report.checkpoint_problems = problems;
        }
        Ok(())
    }

    /// Change nothing while the `local` folder fails (see the module): Vector keeps what it runs,
    /// every file sent that is not in effect as sent is refused with why, the removals wait, new
    /// logins wait. Files a narrowed policy no longer allows are gone already, and what is in
    /// effect is recorded without them. Vector, stopped for them, starts again with what is left
    /// only when the folder is `trusted` (it fails because a file of it does not validate with the
    /// set the apply reaches) and Vector can load what is left with it: a folder that is not trusted
    /// or cannot be read never gets a Vector started on it, even when it would load, since Vector
    /// would run its content with the store's logins. The folder's line says when Vector is not
    /// running.
    fn hold(
        &mut self,
        desired: &HostConfiguration,
        held: &Held<'_>,
        trusted: bool,
        error: &str,
        report: &mut ApplyReport,
    ) -> Result<(), String> {
        let reason = redact(
            &format!("held: the local Vector configuration is invalid: {error}"),
            &desired.secrets,
        );
        let version_of = |name: &str| held.applied.files.get(name).cloned();
        for file in &desired.files {
            // Of a container source whose spec is not known, the file may leave a container out for a
            // reader that is gone: not as it was sent.
            let known = !claims::reads_containers(&file.spec)
                || held.applied.specs.contains_key(&file.name);
            let in_effect = known
                && held.current.contains_key(&file.name)
                && version_of(&file.name).as_deref() == Some(file.version.as_str());
            let outcome = if in_effect {
                FileOutcome::Applied {
                    version: file.version.clone(),
                }
            } else {
                FileOutcome::Refused {
                    version: file.version.clone(),
                    reason: reason.clone(),
                    kept: held
                        .current
                        .get(&file.name)
                        .map(|_| version_of(&file.name).unwrap_or_default()),
                }
            };
            report.files.insert(file.name.clone(), outcome);
        }
        for name in held.current.keys() {
            report
                .files
                .entry(name.clone())
                .or_insert_with(|| FileOutcome::RemovalRefused {
                    version: version_of(name).unwrap_or_default(),
                    reason: reason.clone(),
                });
        }
        for name in held.disallowed.keys() {
            report
                .files
                .entry(name.clone())
                .or_insert(FileOutcome::Removed);
        }
        // Nothing of the rounds an apply may have run before it judged the folder stands.
        report.pruned.clear();
        report.secrets = held.secrets_changed.then_some(Err(reason));
        report.vector = if trusted && held.stopped_for_policy && !held.current.is_empty() {
            // What Vector would load at a start: the live base, the files left, the folder.
            if self.live_set_loads(held.current) {
                self.metrics.forget();
                self.service.enable_and_start()?;
                match self.wait_up() {
                    Ok(()) => VectorOutcome::Started,
                    Err(reason) => VectorOutcome::Failed { reason },
                }
            } else {
                VectorOutcome::Stopped
            }
        } else if held.stopped_for_policy {
            VectorOutcome::Stopped
        } else {
            VectorOutcome::Unchanged
        };
        let running = self.service.is_active()?;
        if let Some(local) = report.local.as_mut() {
            local.vector_stopped = !running;
        }
        Ok(())
    }

    /// The sweep of every pass after the one that applied `desired` (#2102): a `file` source
    /// Vector drops writes its checkpoints once more on shutdown, on a blocking task that can
    /// finish after the reload is confirmed, so after the apply's own sweep. Removes again what is
    /// gone under the files in effect; a listing of the data directory when nothing is. Returns
    /// one log line per folder removed (none in a steady state) and keeps the report's
    /// `checkpoint_problems` those of this sweep. Nothing when the apply's sweep was not due
    /// ([`sweep_due`]).
    pub fn sweep_checkpoints(
        &self,
        desired: &HostConfiguration,
        report: &mut ApplyReport,
    ) -> Vec<String> {
        if !sweep_due(desired, report) {
            return Vec::new();
        }
        let in_effect = match read_set(&self.layout.config_dir()) {
            Ok(set) => set,
            Err(error) => {
                report.checkpoint_problems = vec![format!("read positions not swept: {error}")];
                return Vec::new();
            }
        };
        let (removed, problems) = self.sweep(desired, report, in_effect.values());
        report.checkpoint_problems = problems;
        removal_notes(&removed)
    }

    /// Remove the read positions of a source neither in `in_effect` (the files Vector runs), nor
    /// sent, nor known to the server: an own source's when the own configuration names its known
    /// sources, an additional product's as [`Served::may_sweep`] says (#2118 part 6c).
    fn sweep<'a>(
        &self,
        desired: &HostConfiguration,
        report: &ApplyReport,
        in_effect: impl IntoIterator<Item = &'a String>,
    ) -> (Vec<String>, Vec<String>) {
        let mut keep: BTreeSet<String> = report.sources.keys().cloned().collect();
        keep.extend(source_ids(in_effect));
        keep.extend(desired.known_sources.iter().flatten().cloned());
        keep.extend(report.additional.known_sources().cloned());
        let own = desired.known_sources.is_some();
        // A container that is deleted takes its read positions with it, its source in effect or not.
        let deleted = |name: &str| {
            let (_, container) = container_files_of(name).unwrap_or_default();
            let present = self.containers.present.as_ref();
            !container.is_empty() && present.is_some_and(|ids| !ids.contains(container))
        };
        remove_checkpoints(
            &self.layout.data_dir(),
            |name| {
                !keep.contains(name)
                    && (!keep.contains(configured_source(name)) || deleted(name))
                    && if additional::tag_of_name(name).is_some() {
                        report.additional.may_sweep(name)
                    } else {
                        own && name.starts_with(SOURCE_PREFIX)
                    }
            },
            |path| fs::remove_dir_all(path),
        )
    }

    /// Replace Vector's files `from` with `to`, and the base file with `base` when given, as one
    /// change (#2113). Vector reloads on any change in its folder, about 200 ms after it: a temp
    /// file there, or the first file in place while the next one was still written (each waits
    /// for its fsync, long on a slow disk), made it reload a set that was not the one applied, and
    /// that reload confirmed the apply. So every new and changed file is written in the incoming
    /// folder first; then all of them are moved into the configuration folder back to back, the
    /// gone ones removed, and the folder synced once.
    fn write_set(
        &self,
        from: &BTreeMap<String, String>,
        to: &BTreeMap<String, String>,
        base: Option<&str>,
    ) -> Result<(), String> {
        let layout = &self.layout;
        let config = layout.config_dir();
        let incoming = layout.incoming_dir();
        // What a pass killed half-way left there; never moved, so only tidied.
        if let Ok(entries) = fs::read_dir(&incoming) {
            for entry in entries.flatten() {
                let _ = fs::remove_file(entry.path());
            }
        }
        let changed: Vec<(&str, &str)> = base
            .map(|text| (BASE_FILE, text))
            .into_iter()
            .chain(
                to.iter()
                    .filter(|(name, text)| from.get(*name) != Some(*text))
                    .map(|(name, text)| (name.as_str(), text.as_str())),
            )
            .collect();
        let gone: Vec<&String> = from.keys().filter(|name| !to.contains_key(*name)).collect();
        if changed.is_empty() && gone.is_empty() {
            return Ok(());
        }
        for (name, text) in &changed {
            let path = incoming.join(name);
            layout
                .write_shared(&path, text.as_bytes())
                .map_err(|error| io_error("write", &path, error))?;
        }
        for (name, _) in &changed {
            let path = config.join(name);
            layout
                .move_into(&incoming.join(name), &path)
                .map_err(|error| io_error("move into place", &path, error))?;
        }
        for name in gone {
            let path = config.join(name);
            match fs::remove_file(&path) {
                Ok(()) => {}
                Err(error) if error.kind() == std::io::ErrorKind::NotFound => {}
                Err(error) => return Err(io_error("remove", &path, error)),
            }
        }
        layout
            .sync_dir(&config)
            .map_err(|error| io_error("sync", &config, error))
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

    /// Wait for the reload of `candidate`, the set now in the configuration folder:
    /// `reloaded_total` up (or a Vector that restarted meanwhile) confirms it, a reload error
    /// refuses it, nothing within the timeout leaves it unconfirmed. Without a reading from before
    /// the change there is nothing to compare with: unconfirmed.
    ///
    /// Vector's own folder watch reloads too, on any change in `config` or `local`, and its count
    /// reaches the helper up to a sample later: a refusal counted after `before` may be of what was
    /// on disk before this change (an administrator's broken file in `local`, fixed since; CI run
    /// 48289393927). So a refusal only of a configuration that did not load, while what is on disk
    /// now loads (`vector validate` of the live files with `local`), is not this change's: the wait
    /// goes on for the reload of the change. A refusal of another kind (a component that did not
    /// build, which validate does not see) or one whose set does not load refuses it.
    fn confirm_reload(
        &mut self,
        before: Option<VectorMetrics>,
        candidate: &BTreeMap<String, String>,
    ) -> Reload {
        let Some(mut before) = before else {
            return Reload::Unconfirmed("no metrics before the change".into());
        };
        let deadline = Instant::now() + self.timeouts.reload;
        while Instant::now() < deadline {
            if let Ok(now) = self.metrics.scrape() {
                if now.reload_errors_total > before.reload_errors_total {
                    let refused = now.reload_errors_total - before.reload_errors_total;
                    let not_loaded = now.config_load_errors_total - before.config_load_errors_total;
                    if refused > not_loaded || !self.live_set_loads(candidate) {
                        return Reload::Refused("Vector refused the reload".into());
                    }
                    before.reload_errors_total = now.reload_errors_total;
                    before.config_load_errors_total = now.config_load_errors_total;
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

    /// Whether what Vector loads now validates: the live base, the files of `set` in the
    /// configuration folder and the `local` folder, with the logins in effect.
    fn live_set_loads(&mut self, set: &BTreeMap<String, String>) -> bool {
        let config = self.layout.config_dir();
        let mut files = vec![config.join(BASE_FILE)];
        files.extend(set.keys().map(|name| config.join(name)));
        self.validator
            .validate(&files, &[self.layout.local_dir()])
            .is_ok()
    }
}

/// What [`Applier::hold`] keeps: the state before this apply.
struct Held<'a> {
    applied: &'a AppliedState,
    current: &'a BTreeMap<String, String>,
    disallowed: &'a BTreeMap<String, String>,
    stopped_for_policy: bool,
    secrets_changed: bool,
}

enum Reload {
    Confirmed,
    Refused(String),
    Unconfirmed(String),
}

/// What the rounds of an apply reached ([`Applier::reach`]).
struct Reached {
    /// The set this apply puts in effect.
    candidate: BTreeMap<String, String>,
    /// What was tried of each file sent: its rendering, pruned; `Err` when refused before validate.
    rendered: BTreeMap<String, Result<String, String>>,
    /// Why each file not in effect as sent (or not removed) was refused.
    reasons: BTreeMap<String, String>,
    /// The logins sent, and of those in effect the ones a file that stays names.
    logins: Secrets,
}

impl Reached {
    /// The products not everything sent of which is in effect: a file refused (kept or not), or one
    /// no longer sent that stays.
    fn not_clean(&self) -> BTreeSet<ProductTag> {
        let gone = self
            .candidate
            .keys()
            .filter(|name| !self.rendered.contains_key(*name));
        self.rendered
            .iter()
            .filter(|(name, text)| {
                self.reasons.contains_key(*name)
                    && (text.is_err() || self.candidate.get(*name) != text.as_ref().ok())
            })
            .map(|(name, _)| name)
            .chain(gone)
            .map(|name| additional::tag_of_name(name).map(str::to_string))
            .collect()
    }
}

/// The outcome of each changed file after a rollback to `current`: a change applied is refused and
/// a removal refused, each naming the version of `applied` (the state before this apply) that is
/// in effect again.
fn mark_rolled_back(
    report: &mut ApplyReport,
    current: &BTreeMap<String, String>,
    candidate: &BTreeMap<String, String>,
    applied: &AppliedState,
    reason: &str,
) {
    let version_of = |name: &str| applied.files.get(name).cloned().unwrap_or_default();
    for (name, outcome) in report.files.iter_mut() {
        let changed = current.get(name) != candidate.get(name);
        if !changed {
            continue;
        }
        let rolled_back = match &*outcome {
            FileOutcome::Applied { version } => FileOutcome::Refused {
                version: version.clone(),
                reason: format!("Vector did not run with it: {reason}"),
                kept: current.get(name).map(|_| version_of(name)),
            },
            FileOutcome::Removed => FileOutcome::RemovalRefused {
                version: version_of(name),
                reason: format!("Vector did not run without it: {reason}"),
            },
            other => other.clone(),
        };
        *outcome = rolled_back;
    }
}

/// Whether the read positions of the sources that are gone may be removed after `report`.
/// Vector runs the set in effect (or nothing): the read positions of a source neither in effect,
/// nor sent, nor known to the server go. A source sent but refused keeps them for when it is
/// taken; one the product switched off or the server skips for now is in `knownSources` and keeps
/// them for when it is back. A server that names no known sources (older than 0.18.3's, or the
/// probe's own `none`) cannot say which are gone: nothing goes. After a rollback or a failure
/// Vector runs the old set: nothing goes either.
///
/// An additional product's read positions (#2118 part 6c) follow [`Served`]: they may go after any
/// such apply while the additional products are known, whatever the own configuration names.
fn sweep_due(desired: &HostConfiguration, report: &ApplyReport) -> bool {
    (desired.known_sources.is_some() || report.additional.tags.is_some())
        && matches!(
            report.vector,
            VectorOutcome::Unchanged
                | VectorOutcome::Started
                | VectorOutcome::Reloaded
                | VectorOutcome::Restarted
                | VectorOutcome::Stopped
        )
}

/// One log line per checkpoint folder removed.
fn removal_notes(names: &[String]) -> Vec<String> {
    names
        .iter()
        .map(|name| {
            let why = match container_files_of(name) {
                Some((_, container)) if !container.is_empty() => "its container is gone",
                _ => "its source is no longer configured",
            };
            format!("removed the read positions {name}: {why}")
        })
        .collect()
}

/// The prefix of the server's source ids (`src-<key>`): the only folders of the data directory
/// [`remove_stale_checkpoints`] considers. An additional product's source is `<tag>-src-<key>`
/// (#2118 part 6c, [`additional::tag_of_source_folder`]).
pub const SOURCE_PREFIX: &str = additional::SOURCE_PREFIX;

/// The cursor a `journald` source keeps in its data subdirectory (Vector 0.63,
/// `src/sources/journald.rs`).
pub const JOURNAL_CURSOR_FILE: &str = "checkpoint.txt";

/// The source ids of rendered Vector files.
fn source_ids<'a>(texts: impl IntoIterator<Item = &'a String>) -> BTreeSet<String> {
    texts
        .into_iter()
        .filter_map(|text| serde_json::from_str::<Value>(text).ok())
        .filter_map(|value| match value.get("sources") {
            Some(Value::Object(sources)) => Some(sources.keys().cloned().collect::<Vec<_>>()),
            _ => None,
        })
        .flatten()
        .collect()
}

/// Remove the read positions of the sources that are gone (#2102): every folder of `data_dir`
/// named `src-<id>` whose id is not in `keep`. A position Vector keeps for a source that is gone
/// counts for the deletion rule as one more source reading the file, so a file read by a source
/// whose id changed would never be deleted. Only real folders (no link, no junction); never one
/// holding a journal cursor ([`JOURNAL_CURSOR_FILE`]: a journald source added back without it
/// reads the whole journal again, and it holds no file position); nothing else of the data
/// directory (`buffer`, the container sinks' disk buffers). `remove` removes one folder (the
/// tests' seam). Returns the names removed and one problem per folder that could not be, sorted;
/// an error never stops the others.
pub fn remove_stale_checkpoints(
    data_dir: &Path,
    keep: &BTreeSet<String>,
    remove: impl FnMut(&Path) -> std::io::Result<()>,
) -> (Vec<String>, Vec<String>) {
    remove_checkpoints(
        data_dir,
        |name| name.starts_with(SOURCE_PREFIX) && !keep.contains(name),
        remove,
    )
}

/// [`remove_stale_checkpoints`] of every folder `may_go` names (own `src-*` folders and an
/// additional product's `<tag>-src-*` ones, #2118 part 6c), with the same safeguards: real
/// folders only, never one holding a journal cursor, nothing else of the data directory.
pub fn remove_checkpoints(
    data_dir: &Path,
    may_go: impl Fn(&str) -> bool,
    mut remove: impl FnMut(&Path) -> std::io::Result<()>,
) -> (Vec<String>, Vec<String>) {
    let mut removed = Vec::new();
    let mut problems = Vec::new();
    let entries = match fs::read_dir(data_dir) {
        Ok(entries) => entries,
        Err(error) if error.kind() == std::io::ErrorKind::NotFound => return (removed, problems),
        Err(error) => {
            problems.push(format!(
                "read positions of removed sources not cleaned: {}",
                io_error("list", data_dir, error)
            ));
            return (removed, problems);
        }
    };
    let mut names = Vec::new();
    for entry in entries {
        match entry {
            Ok(entry) => names.push(entry.file_name()),
            Err(error) => problems.push(format!(
                "read positions of removed sources not cleaned: {}",
                io_error("list", data_dir, error)
            )),
        }
    }
    names.sort();
    for name in names {
        let Some(name) = name.to_str() else { continue };
        let source_folder =
            name.starts_with(SOURCE_PREFIX) || additional::tag_of_source_folder(name).is_some();
        if !source_folder || !may_go(name) {
            continue;
        }
        let path = data_dir.join(name);
        match fs::symlink_metadata(&path) {
            Ok(meta) if meta.file_type().is_dir() && !meta.file_type().is_symlink() => {}
            _ => continue,
        }
        if fs::symlink_metadata(path.join(JOURNAL_CURSOR_FILE)).is_ok() {
            continue;
        }
        match remove(&path) {
            Ok(()) => removed.push(name.to_string()),
            Err(error) if error.kind() == std::io::ErrorKind::NotFound => {}
            Err(error) => problems.push(format!(
                "read positions {name} of a removed source not removed: {}",
                io_error("remove", &path, error)
            )),
        }
    }
    (removed, problems)
}

/// Whether `spec`, of `applied.json`, is the one the file `text` in effect was rendered from: not
/// when the agent stopped after it wrote the files and before it wrote `applied.json`. Judged for
/// container sources only (nothing else is asked of a spec in effect).
fn is_spec_of(spec: &Value, text: &str, policy: &Policy) -> bool {
    !claims::reads_containers(spec) || schema::render(spec, policy).as_deref() == Ok(text)
}

/// The keys of the logins a rendered file names (`SECRET[store.<key>]`).
fn logins_named(text: &str) -> impl Iterator<Item = &str> {
    text.split("SECRET[store.")
        .skip(1)
        .filter_map(|rest| rest.split(']').next())
}

/// Source id -> file name, for every source a sent file's spec names (refused or not).
pub(crate) fn sources_of(desired: &HostConfiguration) -> BTreeMap<String, String> {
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

/// What the deletion rule needs of every `file` source of the configuration's specs that parse
/// (a Linux host's).
pub fn policies_of(desired: &HostConfiguration) -> Vec<crate::host_config::SourcePolicy> {
    policies_for(desired, PathFlavor::Posix)
}

/// [`policies_of`] for a host of `flavor`, which reads the specs its own way.
pub fn policies_for(
    desired: &HostConfiguration,
    flavor: PathFlavor,
) -> Vec<crate::host_config::SourcePolicy> {
    desired
        .files
        .iter()
        .filter_map(|file| schema::FileSpec::parse_for(&file.spec, flavor).ok())
        .flat_map(|spec| spec.policies())
        .collect()
}

#[cfg(test)]
mod tests {
    use super::*;

    fn data_dir(name: &str) -> PathBuf {
        let dir = std::env::temp_dir().join(format!(
            "hsm-stale-checkpoints-{}-{name}",
            std::process::id()
        ));
        let _ = fs::remove_dir_all(&dir);
        fs::create_dir_all(&dir).unwrap();
        dir
    }

    fn folder(dir: &Path, name: &str, file: &str) {
        fs::create_dir_all(dir.join(name)).unwrap();
        fs::write(dir.join(name).join(file), b"x").unwrap();
    }

    fn names(dir: &Path) -> Vec<String> {
        let mut names: Vec<String> = fs::read_dir(dir)
            .unwrap()
            .map(|entry| entry.unwrap().file_name().to_string_lossy().into_owned())
            .collect();
        names.sort();
        names
    }

    /// On every host (the Windows agent runs the same `Applier`): only `src-<id>` folders of
    /// sources not kept, never a journal cursor, a file or another folder.
    #[test]
    fn only_the_folders_of_sources_that_are_gone_are_removed() {
        let dir = data_dir("only");
        folder(&dir, "src-kept", "checkpoints.json");
        folder(&dir, "src-gone", "checkpoints.json");
        fs::create_dir_all(dir.join("src-empty")).unwrap();
        folder(&dir, "src-journal", JOURNAL_CURSOR_FILE);
        folder(&dir, "buffer", "x");
        folder(&dir, "app", "checkpoints.json");
        fs::write(dir.join("src-file"), b"x").unwrap();
        let keep = BTreeSet::from(["src-kept".to_string()]);

        let (removed, problems) =
            remove_stale_checkpoints(&dir, &keep, |path| fs::remove_dir_all(path));

        assert_eq!(removed, vec!["src-empty", "src-gone"]);
        assert!(problems.is_empty(), "{problems:?}");
        assert_eq!(
            names(&dir),
            vec!["app", "buffer", "src-file", "src-journal", "src-kept"]
        );
        let _ = fs::remove_dir_all(&dir);
    }

    /// A folder that cannot be removed is a problem; the others still go, and the apply stands.
    #[test]
    fn a_folder_that_cannot_go_is_a_problem_and_the_others_still_go() {
        let dir = data_dir("problem");
        folder(&dir, "src-a", "checkpoints.json");
        folder(&dir, "src-b", "checkpoints.json");

        let (removed, problems) = remove_stale_checkpoints(&dir, &BTreeSet::new(), |path| {
            if path.ends_with("src-a") {
                Err(std::io::Error::new(
                    std::io::ErrorKind::PermissionDenied,
                    "in use",
                ))
            } else {
                fs::remove_dir_all(path)
            }
        });

        assert_eq!(removed, vec!["src-b"]);
        assert_eq!(problems.len(), 1, "{problems:?}");
        assert!(
            problems[0].contains("src-a") && problems[0].contains("in use"),
            "{problems:?}"
        );
        assert_eq!(names(&dir), vec!["src-a"]);
        let report = ApplyReport {
            version: "v".into(),
            files: BTreeMap::new(),
            secrets: None,
            vector: VectorOutcome::Unchanged,
            sources: BTreeMap::new(),
            pruned: BTreeMap::new(),
            checkpoints_removed: removed,
            checkpoint_problems: problems,
            local: None,
            local_listing: None,
            additional: Served::default(),
            in_effect: BTreeMap::new(),
        };
        assert!(report.complete(), "a cleanup problem is no failed apply");
        assert!(
            !report.retry_wanted(),
            "nor a reason to apply again: every pass sweeps again"
        );
        let notes = report.checkpoint_notes();
        assert_eq!(notes.len(), 1, "{notes:?}");
        assert!(notes[0].contains("src-b"), "{notes:?}");
        let _ = fs::remove_dir_all(&dir);
    }

    #[test]
    fn a_missing_data_directory_is_nothing_to_clean() {
        let dir = std::env::temp_dir().join(format!(
            "hsm-stale-checkpoints-{}-missing",
            std::process::id()
        ));
        let _ = fs::remove_dir_all(&dir);
        assert_eq!(
            remove_stale_checkpoints(&dir, &BTreeSet::new(), |_| unreachable!()),
            (Vec::new(), Vec::new())
        );
    }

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
