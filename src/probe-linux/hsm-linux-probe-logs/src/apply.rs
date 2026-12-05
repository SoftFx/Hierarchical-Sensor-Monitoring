//! Applying a host configuration to Vector (ADR-0026 points 15 and 16).
//!
//! Vector does not start at all while an invalid file is in its watched folder, so nothing gets
//! there unchecked:
//!
//! 1. the helper writes its own base file (`00-base.json`: the data directory, the API off,
//!    internal metrics on a loopback `prometheus_exporter` on a non-default port, and the `file`
//!    secret backend) and the log store's logins into a private staging folder;
//! 2. every changed or new file is tried there on top of the set in effect, and every removed file
//!    is tried away, each with `vector validate --no-environment --resolve-secrets` (without
//!    `--resolve-secrets` a reference to a missing secret passes and then stops Vector). A file
//!    that fails is refused and the last good one stays; files that need one another are tried
//!    again until nothing changes;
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
use std::os::unix::fs::PermissionsExt;
use std::path::{Path, PathBuf};
use std::process::{Command, Stdio};
use std::thread;
use std::time::{Duration, Instant};

use serde::{Deserialize, Serialize};
use serde_json::json;

use crate::host_config::{HostConfiguration, Secrets, BASE_FILE};
use crate::metrics::{MetricsSource, VectorMetrics};
use crate::secrets;
use crate::service::VectorService;
use crate::topology::Topology;

/// Where everything is.
#[derive(Clone, Debug)]
pub struct Layout {
    /// `/var/lib/hsm-vector`: the unit's `StateDirectory=`.
    pub state_dir: PathBuf,
    /// The Vector binary, for `vector validate`.
    pub vector_bin: PathBuf,
    /// `127.0.0.1:<port>` of the metrics exporter.
    pub metrics_address: String,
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
    pub fn secrets_file(&self) -> PathBuf {
        self.state_dir.join("secrets.json")
    }
    /// What was applied, with the version of each file.
    pub fn applied_file(&self) -> PathBuf {
        self.state_dir.join("applied.json")
    }
    fn staging_set(&self) -> PathBuf {
        self.staging_dir().join("set")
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
            "hsm_internal_metrics": {"type": "internal_metrics"}
        },
        "sinks": {
            "hsm_metrics": {
                "type": "prometheus_exporter",
                "inputs": ["hsm_internal_metrics"],
                "address": layout.metrics_address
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

/// The bundled Vector's `validate`, with an empty environment: nothing in the helper's
/// environment (`VECTOR_*`) changes what it checks.
pub struct VectorValidate {
    pub binary: PathBuf,
}

impl Validator for VectorValidate {
    fn validate(&mut self, files: &[PathBuf]) -> Result<(), String> {
        let mut command = Command::new(&self.binary);
        command
            .args(["validate", "--no-environment", "--resolve-secrets"])
            .env_clear()
            .env("PATH", "/usr/sbin:/usr/bin:/sbin:/bin")
            .stdin(Stdio::null());
        for file in files {
            command.arg("--config-json").arg(file);
        }
        let output = command
            .output()
            .map_err(|error| format!("cannot run {}: {error}", self.binary.display()))?;
        if output.status.success() {
            return Ok(());
        }
        let mut text = String::from_utf8_lossy(&output.stdout).into_owned();
        text.push_str(&String::from_utf8_lossy(&output.stderr));
        Err(summary(&text, output.status.code()))
    }
}

/// The lines of `vector validate` that say what is wrong, short enough for a sensor.
fn summary(text: &str, code: Option<i32>) -> String {
    let lines: Vec<&str> = text
        .lines()
        .map(str::trim)
        .filter(|line| !line.is_empty() && !line.starts_with('√') && !line.starts_with('~'))
        .collect();
    let mut message = lines.join("; ");
    if message.chars().count() > 600 {
        message = message.chars().take(600).collect::<String>() + "...";
    }
    match code {
        Some(code) => format!("vector validate exited {code}: {message}"),
        None => format!("vector validate was killed: {message}"),
    }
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
}

impl ApplyReport {
    /// Everything sent is in effect.
    pub fn complete(&self) -> bool {
        self.files
            .values()
            .all(|outcome| matches!(outcome, FileOutcome::Applied { .. } | FileOutcome::Removed))
            && !matches!(self.secrets, Some(Err(_)))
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

fn private_dir(path: &Path) -> Result<(), String> {
    fs::create_dir_all(path).map_err(|error| io_error("create", path, error))?;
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
            Some(text) => secrets::write_private(&path, text.as_bytes())
                .map_err(|error| io_error("write", &path, error)),
            None => match fs::remove_file(&path) {
                Ok(()) => Ok(()),
                Err(error) if error.kind() == std::io::ErrorKind::NotFound => Ok(()),
                Err(error) => Err(io_error("remove", &path, error)),
            },
        }
    }

    /// Apply `desired`. Never panics on bad input; every refusal is in the report.
    pub fn apply(&mut self, desired: &HostConfiguration) -> ApplyReport {
        let mut report = ApplyReport {
            version: desired.version.clone(),
            files: BTreeMap::new(),
            secrets: None,
            vector: VectorOutcome::Unchanged,
            sources: sources_of(desired),
        };
        if let Err(reason) = desired.check() {
            report.vector = VectorOutcome::Failed { reason };
            return report;
        }
        match self.apply_checked(desired, &mut report) {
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
        report: &mut ApplyReport,
    ) -> Result<(), String> {
        let layout = self.layout.clone();
        for dir in [
            layout.state_dir.clone(),
            layout.config_dir(),
            layout.staging_dir(),
            layout.staging_set(),
            layout.data_dir(),
        ] {
            private_dir(&dir)?;
        }
        let applied = AppliedState::read(&layout.applied_file());
        let current = read_set(&layout.config_dir())?;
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

        // Staging: the base pointing at the staged logins, the logins, the set in effect.
        let staged_secrets = layout.staging_dir().join("secrets.json");
        secrets::write(&staged_secrets, &desired.secrets)
            .map_err(|error| io_error("write", &staged_secrets, error))?;
        secrets::write_private(
            &layout.staging_dir().join(BASE_FILE),
            base_file(&layout, &staged_secrets).as_bytes(),
        )
        .map_err(|error| io_error("write", &layout.staging_dir().join(BASE_FILE), error))?;
        for name in read_set(&layout.staging_set())?.into_keys() {
            self.stage(&name, None)?;
        }
        for (name, text) in &current {
            self.stage(name, Some(text))?;
        }

        // Try every change on top of the set, until nothing more can be taken.
        let wanted: BTreeMap<&str, &crate::host_config::ConfigFile> = desired
            .files
            .iter()
            .map(|file| (file.name.as_str(), file))
            .collect();
        let mut candidate = current.clone();
        let mut pending: BTreeSet<String> = wanted
            .iter()
            .filter(|(name, file)| current.get(**name) != Some(&file.content))
            .map(|(name, _)| (*name).to_string())
            .chain(
                current
                    .keys()
                    .filter(|name| !wanted.contains_key(name.as_str()))
                    .cloned(),
            )
            .collect();
        let mut reasons: BTreeMap<String, String> = BTreeMap::new();
        loop {
            let mut progress = false;
            for name in pending.clone() {
                let new = wanted.get(name.as_str()).map(|file| file.content.as_str());
                if let Some(text) = new {
                    if let Err(error) = serde_json::from_str::<serde_json::Value>(text)
                        .map_err(|error| error.to_string())
                        .and_then(|value| {
                            value
                                .is_object()
                                .then_some(())
                                .ok_or_else(|| "not a JSON object".to_string())
                        })
                    {
                        reasons.insert(name.clone(), format!("not a JSON object: {error}"));
                        pending.remove(&name);
                        continue;
                    }
                }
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

        // Outcomes per file.
        let version_of = |name: &str| applied.files.get(name).cloned();
        for (name, file) in &wanted {
            let outcome = match reasons.get(*name) {
                Some(reason) if candidate.get(*name) != Some(&file.content) => {
                    FileOutcome::Refused {
                        version: file.version.clone(),
                        reason: redact(reason, &desired.secrets),
                        kept: current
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
        for name in current
            .keys()
            .filter(|name| !wanted.contains_key(name.as_str()))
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
            secrets::write(&layout.secrets_file(), &desired.secrets)
                .map_err(|error| io_error("write", &layout.secrets_file(), error))?;
        }
        if base_changed {
            let path = layout.config_dir().join(BASE_FILE);
            secrets::write_private(&path, live_base.as_bytes())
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
            } else {
                VectorOutcome::Unchanged
            }
        } else if !was_active {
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
                            secrets::write(&layout.secrets_file(), old).map_err(|error| {
                                io_error("write", &layout.secrets_file(), error)
                            })?;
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
                secrets::write_private(&path, text.as_bytes())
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

/// Source id -> file name, for every `file`, `docker_logs` or other source a sent file defines.
fn sources_of(desired: &HostConfiguration) -> BTreeMap<String, String> {
    let mut out = BTreeMap::new();
    for file in &desired.files {
        if let Ok(serde_json::Value::Object(object)) =
            serde_json::from_str::<serde_json::Value>(&file.content)
        {
            if let Some(serde_json::Value::Object(sources)) = object.get("sources") {
                for id in sources.keys() {
                    out.insert(id.clone(), file.name.clone());
                }
            }
        }
    }
    out
}
