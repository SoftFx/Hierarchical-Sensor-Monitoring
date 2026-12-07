//! Containers whose log Docker cannot read (#2101): found from Vector's metrics, not read until
//! they are recreated or their log changes, and reported.
//!
//! When a container's json-file log is damaged (NUL bytes, say), Docker answers Vector's
//! `GET /containers/{id}/logs` with one error line (`Error grabbing logs: …`, a frame of stream
//! type 3 with no timestamp) and ends the answer. Vector 0.63's `docker_logs` source ships that
//! line, fails to parse its timestamp (`component_errors_total{error_type="parser_failed",
//! container_id=<id>}`), takes the ended answer as the end of the stream and asks again at once,
//! with no backoff and from the same `since` (no line it read had a timestamp). The field host
//! saw 66 a second for 8.5 hours: 1 979 525 copies of one line in the store, and Docker logged the
//! error to its own journal on every request.
//!
//! The guard reads that counter per container every pass ([`crate::report::ReadErrorTracker`]).
//! A container whose `parser_failed` errors grew by [`LOOP_ERRORS`] or more since the last pass is
//! *held*: the helper adds its full id to `exclude_containers` of every `docker_logs` source that
//! reported it ([`ContainerGuard::exclude_in`]), so Vector stops asking Docker for its log (and
//! Docker stops writing the error to its journal); the other containers are read as before. One
//! error line on a log rotation (Docker's read restarts once) stays below it.
//!
//! A hold ends when
//!
//! * the container is gone (its folder under Docker's `containers/` is no longer there): a
//!   recreated container has a new id, which the exclude never matched. Only for a container
//!   whose folder was seen when it was held (its name or log read there), never in the pass that
//!   held it: with Docker's data-root elsewhere an old `containers/` folder holds none of them;
//! * its log file changed: another inode, or shorter than when it was held (truncated, rotated,
//!   replaced);
//! * its time is up: 1 h, doubled at each new hold of the same container up to 24 h, so a host
//!   whose Docker folder the helper cannot see still tries again. A container held again within
//!   24 h of its last hold counts as the same one.
//!
//! The name comes from Docker's own `config.v2.json` of the container (Vector's metric has the id
//! only); without it the 12-character id names it. Holds are kept in
//! `/var/lib/hsm-vector/unread-containers.json`, so a helper restart does not start the loop again.

use std::collections::{BTreeMap, BTreeSet};
use std::os::unix::fs::MetadataExt;
use std::path::PathBuf;

use serde::{Deserialize, Serialize};
use serde_json::Value;

use crate::host_config::HostConfiguration;
use crate::report::{short_id, PassReadErrors};
use crate::status::NotRead;

/// The file under Vector's state folder that keeps the holds.
pub const STATE_FILE: &str = "unread-containers.json";
/// Where Docker keeps its containers by default (`data-root`).
pub const DEFAULT_DOCKER_ROOT: &str = "/var/lib/docker";
/// `parser_failed` errors of one container since the last pass (30 s) that make it held.
pub const LOOP_ERRORS: u64 = 10;
/// What Vector 0.63 calls a timestamp it could not parse.
pub const PARSER_FAILED: &str = "parser_failed";
/// The first hold.
pub const FIRST_HOLD_MS: i64 = 3_600_000;
/// The longest hold.
pub const MAX_HOLD_MS: i64 = 24 * 3_600_000;
/// How long after a hold ended the same container held again counts as held again.
pub const REMEMBER_MS: i64 = 24 * 3_600_000;
/// The most containers held at once; more are reported but not held.
pub const MAX_HELD: usize = 64;

const FORMAT: &str = "hsm-unread-containers";
const VERSION: u32 = 1;
/// The largest `config.v2.json` read for a name.
const MAX_CONFIG_BYTES: u64 = 4 << 20;

/// The log file of a container as it was when it was held.
#[derive(Clone, Copy, Debug, PartialEq, Eq, Serialize, Deserialize)]
pub struct LogFile {
    pub dev: u64,
    pub ino: u64,
    pub len: u64,
}

/// One held (or recently held) container.
#[derive(Clone, Debug, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
pub struct Held {
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub name: Option<String>,
    /// The `docker_logs` sources that reported it.
    pub sources: BTreeSet<String>,
    pub since_ms: i64,
    /// When the hold ends; at or before now it is over (kept to count the next one).
    pub until_ms: i64,
    /// How many times it was held.
    pub holds: u32,
    /// The errors that held it last.
    pub errors: u64,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub log: Option<LogFile>,
}

#[derive(Serialize, Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
struct StateFile {
    format: String,
    version: u32,
    containers: BTreeMap<String, Held>,
}

/// The containers held, and where it keeps them.
#[derive(Debug)]
pub struct ContainerGuard {
    pub path: PathBuf,
    pub docker_root: PathBuf,
    containers: BTreeMap<String, Held>,
    loaded: bool,
    /// Why the holds could not be read or kept.
    problem: Option<String>,
    /// The problem is over (the file was written well since): it goes at the next pass, so it is
    /// shown once.
    problem_over: bool,
}

/// A container id as Docker makes it: 64 lower-case hex digits.
pub fn is_container_id(id: &str) -> bool {
    id.len() == 64 && id.bytes().all(|b| matches!(b, b'0'..=b'9' | b'a'..=b'f'))
}

/// A container name as Docker allows it.
fn is_container_name(name: &str) -> bool {
    let mut bytes = name.bytes();
    bytes.next().is_some_and(|b| b.is_ascii_alphanumeric())
        && name.len() <= 128
        && bytes.all(|b| b.is_ascii_alphanumeric() || matches!(b, b'_' | b'.' | b'-'))
}

/// `YYYY-MM-DD HH:MM UTC` of a Unix time in ms.
pub fn utc_minute(ms: i64) -> String {
    let secs = ms.div_euclid(1000);
    let days = secs.div_euclid(86_400);
    let of_day = secs.rem_euclid(86_400);
    // The civil date of a day number (Howard Hinnant's algorithm).
    let z = days + 719_468;
    let era = z.div_euclid(146_097);
    let doe = z - era * 146_097;
    let yoe = (doe - doe / 1460 + doe / 36_524 - doe / 146_096) / 365;
    let doy = doe - (365 * yoe + yoe / 4 - yoe / 100);
    let mp = (5 * doy + 2) / 153;
    let day = doy - (153 * mp + 2) / 5 + 1;
    let month = if mp < 10 { mp + 3 } else { mp - 9 };
    let year = yoe + era * 400 + i64::from(month <= 2);
    format!(
        "{year:04}-{month:02}-{day:02} {:02}:{:02} UTC",
        of_day / 3600,
        of_day % 3600 / 60
    )
}

impl ContainerGuard {
    /// The guard keeping its holds in `path`, looking at Docker's containers under `docker_root`.
    pub fn new(path: PathBuf, docker_root: PathBuf) -> Self {
        Self {
            path,
            docker_root,
            containers: BTreeMap::new(),
            loaded: false,
            problem: None,
            problem_over: false,
        }
    }

    /// Why the holds could not be read or written, for the status.
    pub fn problem(&self) -> Option<&str> {
        self.problem.as_deref()
    }

    fn load(&mut self) {
        if self.loaded {
            return;
        }
        self.loaded = true;
        match crate::policy::read_regular(&self.path, 1 << 20) {
            Ok((_, text)) => match serde_json::from_str::<StateFile>(&text) {
                Ok(file) if file.format == FORMAT && file.version == VERSION => {
                    self.containers = file
                        .containers
                        .into_iter()
                        .filter(|(id, _)| is_container_id(id))
                        .collect();
                }
                _ => {
                    self.problem = Some(format!(
                        "{} is not a list of held containers: it is written anew",
                        self.path.display()
                    ));
                    self.save();
                }
            },
            Err(error) if error.kind() == std::io::ErrorKind::NotFound => {}
            Err(error) => {
                self.problem = Some(format!(
                    "cannot read {}: {error}; the containers held before are not known",
                    self.path.display()
                ))
            }
        }
    }

    fn save(&mut self) {
        let file = StateFile {
            format: FORMAT.into(),
            version: VERSION,
            containers: self.containers.clone(),
        };
        let mut text = serde_json::to_string_pretty(&file).unwrap_or_default();
        text.push('\n');
        match crate::status::write_atomic(&self.path, &text) {
            // Whatever the file's problem was (not read, not parsed, not written), it is over.
            Ok(()) => self.problem_over = self.problem.is_some(),
            Err(error) => {
                self.problem = Some(format!(
                    "cannot write {}: {error}; a helper restart forgets the held containers",
                    self.path.display()
                ));
                self.problem_over = false;
            }
        }
    }

    fn container_dir(&self, id: &str) -> PathBuf {
        self.docker_root.join("containers").join(id)
    }

    /// The container's folder is gone while Docker's `containers/` folder is there.
    fn gone(&self, id: &str) -> bool {
        let containers = self.docker_root.join("containers");
        std::fs::symlink_metadata(&containers).is_ok_and(|m| m.is_dir())
            && matches!(std::fs::symlink_metadata(self.container_dir(id)),
                        Err(error) if error.kind() == std::io::ErrorKind::NotFound)
    }

    fn log_file(&self, id: &str) -> Option<LogFile> {
        let metadata =
            std::fs::symlink_metadata(self.container_dir(id).join(format!("{id}-json.log")))
                .ok()?;
        metadata.is_file().then(|| LogFile {
            dev: metadata.dev(),
            ino: metadata.ino(),
            len: metadata.len(),
        })
    }

    fn name(&self, id: &str) -> Option<String> {
        let (_, text) = crate::policy::read_regular(
            &self.container_dir(id).join("config.v2.json"),
            MAX_CONFIG_BYTES,
        )
        .ok()?;
        let value: Value = serde_json::from_str(&text).ok()?;
        let name = value.get("Name")?.as_str()?.trim_start_matches('/');
        is_container_name(name).then(|| name.to_string())
    }

    /// How it is named: `<name> (<id, 12 characters>)`, or the id alone.
    fn label(id: &str, held: &Held) -> String {
        match &held.name {
            Some(name) => format!("{name} ({})", short_id(id)),
            None => short_id(id).to_string(),
        }
    }

    /// One pass: hold the containers whose timestamp errors grew by [`LOOP_ERRORS`] or more in
    /// `pass`, end the holds whose container is gone, whose log changed or whose time is up, and
    /// forget old ones. Returns a line for the journal for each change.
    pub fn update(&mut self, pass: &PassReadErrors, now_ms: i64) -> Vec<String> {
        if std::mem::take(&mut self.problem_over) {
            self.problem = None;
        }
        self.load();
        let mut notes = Vec::new();
        let mut changed = false;

        let mut looping: BTreeMap<&str, (u64, BTreeSet<String>)> = BTreeMap::new();
        for (key, &count) in &pass.0 {
            if key.kind != PARSER_FAILED {
                continue;
            }
            let Some(id) = key.container.as_deref().filter(|id| is_container_id(id)) else {
                continue;
            };
            let entry = looping.entry(id).or_default();
            entry.0 += count;
            entry.1.insert(key.source.clone());
        }
        for (id, (errors, sources)) in looping {
            if errors < LOOP_ERRORS {
                continue;
            }
            let held_now = self.held_ids(now_ms).len();
            match self.containers.get_mut(id) {
                // Held already: Vector has not taken the exclude yet.
                Some(held) if held.until_ms > now_ms => {
                    held.errors = errors;
                    held.sources.extend(sources);
                    changed = true;
                    continue;
                }
                _ if held_now >= MAX_HELD => continue,
                _ => {}
            }
            let holds = self.containers.get(id).map_or(0, |held| held.holds) + 1;
            let hold_ms = (FIRST_HOLD_MS << (holds - 1).min(5)).min(MAX_HOLD_MS);
            let held = Held {
                name: self.name(id),
                sources,
                since_ms: now_ms,
                until_ms: now_ms + hold_ms,
                holds,
                errors,
                log: self.log_file(id),
            };
            notes.push(format!(
                "container {} is not read until {}, until it is recreated or its log file \
                 changes: Docker cannot read its log and answers with an error line, which \
                 Vector read {errors} times since the last pass (source {})",
                Self::label(id, &held),
                utc_minute(held.until_ms),
                held.sources.iter().cloned().collect::<Vec<_>>().join(", ")
            ));
            self.containers.insert(id.to_string(), held);
            changed = true;
        }

        let ids: Vec<String> = self.containers.keys().cloned().collect();
        for id in ids {
            let held = &self.containers[&id];
            let label = Self::label(&id, held);
            // Its folder was seen when it was held, and it was not held in this pass.
            let seen = held.name.is_some() || held.log.is_some();
            if seen && held.since_ms < now_ms && self.gone(&id) {
                if held.until_ms > now_ms {
                    notes.push(format!("container {label} is gone: its hold ends"));
                }
                self.containers.remove(&id);
                changed = true;
                continue;
            }
            if held.until_ms > now_ms {
                let log = self.log_file(&id);
                let log_changed = match (held.log, log) {
                    (Some(then), Some(now)) => {
                        (then.dev, then.ino) != (now.dev, now.ino) || now.len < then.len
                    }
                    (Some(_), None) => true,
                    _ => false,
                };
                if log_changed {
                    notes.push(format!(
                        "container {label}: its log file changed, it is read again"
                    ));
                    if let Some(held) = self.containers.get_mut(&id) {
                        held.until_ms = now_ms;
                    }
                    changed = true;
                }
            } else if held.until_ms + REMEMBER_MS <= now_ms {
                self.containers.remove(&id);
                changed = true;
            }
        }
        if changed {
            self.save();
        }
        notes
    }

    /// The ids held now.
    pub fn held_ids(&self, now_ms: i64) -> BTreeSet<String> {
        self.containers
            .iter()
            .filter(|(_, held)| held.until_ms > now_ms)
            .map(|(id, _)| id.clone())
            .collect()
    }

    /// `configuration` with every container held now added to `excludeContainers` of each
    /// `docker_logs` source that reported it. Anything else is left as it is (the schema checks
    /// the result as it checks every file).
    pub fn exclude_in(&self, configuration: &HostConfiguration, now_ms: i64) -> HostConfiguration {
        let mut by_source: BTreeMap<&str, Vec<&str>> = BTreeMap::new();
        for (id, held) in &self.containers {
            if held.until_ms > now_ms {
                for source in &held.sources {
                    by_source
                        .entry(source.as_str())
                        .or_default()
                        .push(id.as_str());
                }
            }
        }
        let mut configuration = configuration.clone();
        if by_source.is_empty() {
            return configuration;
        }
        for file in &mut configuration.files {
            let Some(sources) = file.spec.get_mut("sources").and_then(Value::as_object_mut) else {
                continue;
            };
            for (id, source) in sources.iter_mut() {
                let Some(ids) = by_source.get(id.as_str()) else {
                    continue;
                };
                let Some(table) = source.as_object_mut() else {
                    continue;
                };
                if table.get("type").and_then(Value::as_str) != Some("docker_logs") {
                    continue;
                }
                let excludes = table
                    .entry("excludeContainers")
                    .or_insert_with(|| Value::Array(Vec::new()));
                if let Some(list) = excludes.as_array_mut() {
                    for id in ids {
                        if !list.iter().any(|value| value.as_str() == Some(id)) {
                            list.push(Value::String((*id).to_string()));
                        }
                    }
                }
            }
        }
        configuration
    }

    /// The containers held now, for the status: one entry per source that reported each.
    pub fn not_read(&self, now_ms: i64) -> Vec<NotRead> {
        let mut entries = Vec::new();
        for (id, held) in &self.containers {
            if held.until_ms <= now_ms {
                continue;
            }
            let label = Self::label(id, held);
            for source in &held.sources {
                entries.push(NotRead {
                    source: source.clone(),
                    container: Some(label.clone()),
                    detail: format!(
                        "container {label} is not read: Docker cannot read its log and answers \
                         with an error line ({} times in one pass); not read until it is \
                         recreated, its log file changes, or {}",
                        held.errors,
                        utc_minute(held.until_ms)
                    ),
                });
            }
        }
        entries
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::host_config::{ConfigFile, Secrets};
    use crate::metrics::ReadErrorKey;
    use serde_json::json;
    use std::path::Path;

    const ID: &str = "a864bf6c3b0f21e2d8a0e71bd0a5fd7c0e0d2c6b5a4f3e2d1c0b9a8f7e6d5c4b";
    const OTHER: &str = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
    const HOUR: i64 = 3_600_000;

    fn scratch(name: &str) -> PathBuf {
        let dir = std::env::temp_dir().join(format!(
            "hsm-containers-{name}-{}-{:?}",
            std::process::id(),
            std::thread::current().id()
        ));
        let _ = std::fs::remove_dir_all(&dir);
        std::fs::create_dir_all(&dir).unwrap();
        dir
    }

    /// A Docker root with container `id` named `name` and a log of `log` bytes.
    fn docker(dir: &Path, id: &str, name: &str, log: &[u8]) -> PathBuf {
        let root = dir.join("docker");
        let folder = root.join("containers").join(id);
        std::fs::create_dir_all(&folder).unwrap();
        std::fs::write(
            folder.join("config.v2.json"),
            json!({"ID": id, "Name": format!("/{name}"), "Config": {"Env": ["SECRET=x"]}})
                .to_string(),
        )
        .unwrap();
        std::fs::write(folder.join(format!("{id}-json.log")), log).unwrap();
        root
    }

    fn pass(entries: &[(&str, &str, Option<&str>, u64)]) -> PassReadErrors {
        PassReadErrors(
            entries
                .iter()
                .map(|(source, kind, container, count)| {
                    (
                        ReadErrorKey {
                            source: (*source).into(),
                            kind: (*kind).into(),
                            container: container.map(Into::into),
                        },
                        *count,
                    )
                })
                .collect(),
        )
    }

    fn configuration() -> HostConfiguration {
        HostConfiguration {
            version: "v1".into(),
            files: vec![
                ConfigFile {
                    name: "src-containers.json".into(),
                    version: "v1".into(),
                    spec: json!({"sources": {
                        "src-containers": {"type": "docker_logs", "includeContainers": ["lingua-"]},
                        "src-app": {"type": "file", "include": ["/var/log/hsm/app/*.log"],
                                    "maxLineBytes": 1024, "retentionSecs": 3600}
                    }}),
                },
                ConfigFile {
                    name: "src-other.json".into(),
                    version: "v1".into(),
                    spec: json!({"sources": {
                        "src-other": {"type": "docker_logs", "includeContainers": ["app-"],
                                      "excludeContainers": ["app-old"]}
                    }}),
                },
            ],
            secrets: Secrets::default(),
            known_sources: None,
        }
    }

    /// Field test 2026-12-07: lingua-seq's damaged log made Vector re-read one error line about
    /// 66 times a second. Its timestamp errors held it: excluded from the source that reported
    /// it only, named in the status, kept across a restart of the helper.
    #[test]
    fn a_container_looping_on_an_error_line_is_held_and_excluded_from_its_source() {
        let dir = scratch("held");
        let root = docker(&dir, ID, "lingua-seq", b"{\"log\":\"x\"}\n\0\0\0");
        let mut guard = ContainerGuard::new(dir.join(STATE_FILE), root.clone());
        let now = 1_796_656_593_000;
        // One error line on a rotation and a single connection error: nothing is held.
        let quiet = pass(&[
            ("src-containers", PARSER_FAILED, Some(ID), LOOP_ERRORS - 1),
            ("src-containers", "connection_failed", None, 3),
        ]);
        assert!(guard.update(&quiet, now).is_empty());
        assert!(guard.held_ids(now).is_empty());
        assert_eq!(guard.exclude_in(&configuration(), now), configuration());

        let looping = pass(&[("src-containers", PARSER_FAILED, Some(ID), 1980)]);
        let notes = guard.update(&looping, now);
        assert_eq!(notes.len(), 1, "{notes:?}");
        assert!(
            notes[0].starts_with("container lingua-seq (a864bf6c3b0f) is not read until ")
                && notes[0].contains("1980 times"),
            "{}",
            notes[0]
        );
        assert_eq!(guard.held_ids(now), BTreeSet::from([ID.to_string()]));

        let excluded = guard.exclude_in(&configuration(), now);
        assert_eq!(
            excluded.files[0].spec["sources"]["src-containers"]["excludeContainers"],
            json!([ID])
        );
        // The file source and the other docker source are as they were.
        assert_eq!(
            excluded.files[0].spec["sources"]["src-app"],
            configuration().files[0].spec["sources"]["src-app"]
        );
        assert_eq!(excluded.files[1], configuration().files[1]);
        // What it renders is a file the schema takes.
        let policy = crate::policy::Policy {
            containers: vec!["lingua-".into(), "app-".into()],
            ..crate::policy::Policy::default()
        };
        let rendered: Value =
            serde_json::from_str(&crate::schema::render(&excluded.files[0].spec, &policy).unwrap())
                .unwrap();
        assert_eq!(
            rendered["sources"]["src-containers"]["exclude_containers"],
            json!([ID])
        );

        let not_read = guard.not_read(now);
        assert_eq!(not_read.len(), 1);
        assert_eq!(not_read[0].source, "src-containers");
        assert_eq!(
            not_read[0].container.as_deref(),
            Some("lingua-seq (a864bf6c3b0f)")
        );
        assert_eq!(
            not_read[0].detail,
            format!(
                "container lingua-seq (a864bf6c3b0f) is not read: Docker cannot read its log and \
                 answers with an error line (1980 times in one pass); not read until it is \
                 recreated, its log file changes, or {}",
                utc_minute(now + HOUR)
            )
        );

        // A restarted helper keeps the hold.
        let restarted = {
            let mut guard = ContainerGuard::new(dir.join(STATE_FILE), root);
            guard.update(&PassReadErrors::default(), now + 1000);
            guard
        };
        assert_eq!(
            restarted.held_ids(now + 1000),
            BTreeSet::from([ID.to_string()])
        );
        assert_eq!(restarted.problem(), None);
        std::fs::remove_dir_all(&dir).unwrap();
    }

    /// The hold ends when the container is recreated (its folder goes: the new one has another
    /// id), when its log file changes, or after an hour, doubled on each new hold.
    #[test]
    fn a_hold_ends_with_the_container_its_log_or_its_time() {
        let dir = scratch("ends");
        let root = docker(&dir, ID, "lingua-seq", b"damaged\0");
        let looping = pass(&[("src-containers", PARSER_FAILED, Some(ID), 500)]);
        let now = 1_796_656_593_000;

        // The log file grows: still damaged, still held. Truncated: read again.
        let mut guard = ContainerGuard::new(dir.join(STATE_FILE), root.clone());
        guard.update(&looping, now);
        let log = root
            .join("containers")
            .join(ID)
            .join(format!("{ID}-json.log"));
        std::fs::write(&log, b"damaged\0 and more").unwrap();
        assert!(guard.update(&PassReadErrors::default(), now + 1).is_empty());
        assert_eq!(guard.held_ids(now + 1).len(), 1);
        std::fs::write(&log, b"").unwrap();
        let notes = guard.update(&PassReadErrors::default(), now + 2);
        assert_eq!(
            notes,
            vec!["container lingua-seq (a864bf6c3b0f): its log file changed, it is read again"]
        );
        assert!(guard.held_ids(now + 2).is_empty());
        assert_eq!(guard.exclude_in(&configuration(), now + 2), configuration());

        // It loops again: held for two hours this time; then its time is up.
        guard.update(&looping, now + 3);
        assert_eq!(guard.held_ids(now + 3 + 2 * HOUR - 1).len(), 1);
        guard.update(&PassReadErrors::default(), now + 3 + 2 * HOUR);
        assert!(guard.held_ids(now + 3 + 2 * HOUR).is_empty());

        // Recreated: its folder is gone, so is the hold.
        guard.update(&looping, now + 4 + 2 * HOUR);
        assert_eq!(guard.held_ids(now + 5 + 2 * HOUR).len(), 1);
        std::fs::remove_dir_all(root.join("containers").join(ID)).unwrap();
        let notes = guard.update(&PassReadErrors::default(), now + 5 + 2 * HOUR);
        assert_eq!(
            notes,
            vec!["container lingua-seq (a864bf6c3b0f) is gone: its hold ends"]
        );
        assert!(guard.held_ids(now + 5 + 2 * HOUR).is_empty());
        std::fs::remove_dir_all(&dir).unwrap();
    }

    /// Without Docker's folder (another data-root) the id names the container and only the time
    /// ends the hold; a label that is not a container id (Vector's metrics come from Vector's
    /// user) never reaches the configuration or a path.
    #[test]
    fn without_dockers_folder_the_id_names_it_and_only_time_ends_it() {
        let dir = scratch("nofolder");
        let mut guard = ContainerGuard::new(dir.join(STATE_FILE), dir.join("no-docker"));
        let now = 1_796_656_593_000;
        guard.update(
            &pass(&[
                ("src-containers", PARSER_FAILED, Some(OTHER), 100),
                (
                    "src-containers",
                    PARSER_FAILED,
                    Some("../../etc/shadow"),
                    100,
                ),
                ("src-containers", PARSER_FAILED, Some("a864bf6c"), 100),
            ]),
            now,
        );
        assert_eq!(guard.held_ids(now), BTreeSet::from([OTHER.to_string()]));
        assert_eq!(
            guard.not_read(now)[0].container.as_deref(),
            Some("0123456789ab")
        );
        guard.update(&PassReadErrors::default(), now + HOUR - 1);
        assert_eq!(guard.held_ids(now + HOUR - 1).len(), 1);
        guard.update(&PassReadErrors::default(), now + HOUR);
        assert!(guard.held_ids(now + HOUR).is_empty());
        std::fs::remove_dir_all(&dir).unwrap();
    }

    /// PR #2113 review: Docker's data-root is elsewhere, but an old `containers` folder is still
    /// under `/var/lib/docker`. The container's folder was never seen there, so it is not "gone":
    /// the hold stays until its time is up instead of ending in the pass that made it.
    #[test]
    fn a_container_never_seen_in_dockers_folder_is_not_taken_for_gone() {
        let dir = scratch("elsewhere");
        let root = dir.join("docker");
        std::fs::create_dir_all(root.join("containers")).unwrap();
        let mut guard = ContainerGuard::new(dir.join(STATE_FILE), root);
        let now = 1_796_656_593_000;
        let notes = guard.update(
            &pass(&[("src-containers", PARSER_FAILED, Some(ID), 500)]),
            now,
        );
        assert_eq!(notes.len(), 1, "only the hold: {notes:?}");
        assert_eq!(guard.held_ids(now), BTreeSet::from([ID.to_string()]));
        assert!(guard
            .update(&PassReadErrors::default(), now + 30_000)
            .is_empty());
        assert_eq!(guard.held_ids(now + 30_000).len(), 1);
        guard.update(&PassReadErrors::default(), now + HOUR);
        assert!(guard.held_ids(now + HOUR).is_empty());
        std::fs::remove_dir_all(&dir).unwrap();
    }

    /// Codex re-review: Vector restarted, so its counter for a healthy container is missing from
    /// one reading and back above its old value (100 before, 120 counted since). That is no
    /// growth, and nothing is held.
    #[test]
    fn a_counter_back_after_a_restart_holds_nothing() {
        use crate::metrics::ReadErrors;
        use crate::report::ReadErrorTracker;
        let dir = scratch("restart");
        let root = docker(
            &dir,
            ID,
            "lingua-seq",
            b"{}
",
        );
        let mut guard = ContainerGuard::new(dir.join(STATE_FILE), root);
        let key = ReadErrorKey {
            source: "src-containers".into(),
            kind: PARSER_FAILED.into(),
            container: Some(ID.into()),
        };
        let reading =
            |value: Option<f64>| ReadErrors(value.map(|v| (key.clone(), v)).into_iter().collect());
        let now = 1_796_656_593_000;
        let mut tracker = ReadErrorTracker::default();
        for (i, value) in [Some(100.0), None, Some(120.0)].into_iter().enumerate() {
            let pass = tracker.measure(&reading(value));
            assert!(guard.update(&pass, now + i as i64).is_empty());
        }
        assert!(guard.held_ids(now + 3).is_empty());
        std::fs::remove_dir_all(&dir).unwrap();
    }

    /// PR #2113 review: a holds file that is not one is written anew at once; its problem is
    /// shown in that pass and is over at the next, as is one of a file that could not be written
    /// once a write succeeds.
    #[test]
    fn a_holds_file_that_does_not_parse_is_written_anew_and_its_problem_ends() {
        let dir = scratch("garbage");
        let path = dir.join(STATE_FILE);
        std::fs::write(&path, b"not json").unwrap();
        let mut guard = ContainerGuard::new(path.clone(), dir.join("no-docker"));
        let now = 1_796_656_593_000;
        assert!(guard.update(&PassReadErrors::default(), now).is_empty());
        assert!(
            guard.problem().is_some_and(|p| p.contains("written anew")),
            "{:?}",
            guard.problem()
        );
        let text = std::fs::read_to_string(&path).unwrap();
        assert!(text.contains("hsm-unread-containers"), "{text}");
        guard.update(&PassReadErrors::default(), now + 30_000);
        assert_eq!(guard.problem(), None);
        std::fs::remove_dir_all(&dir).unwrap();
    }

    #[test]
    fn times_read_as_utc_minutes() {
        assert_eq!(utc_minute(0), "1970-01-01 00:00 UTC");
        assert_eq!(utc_minute(1_796_656_593_000), "2026-12-07 15:16 UTC");
        assert_eq!(utc_minute(951_782_400_000), "2000-02-29 00:00 UTC");
        assert!(is_container_id(ID));
        assert!(!is_container_id(&ID.to_uppercase()));
        assert!(is_container_name("lingua-seq"));
        assert!(!is_container_name("../x"));
    }
}
