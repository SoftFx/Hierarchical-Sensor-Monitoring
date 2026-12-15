//! The helper's report to the probe: one JSON file, replaced atomically after every pass, which the
//! unprivileged probe reads and posts as sensors (`hsm-linux-probe`, `probe_only::product_logs`).
//! It holds no login and no log line: states, counts, versions and the reasons Vector or the
//! helper gave.

use std::collections::{BTreeMap, BTreeSet};
use std::io::{self, Write as _};
use std::path::{Path, PathBuf};

use serde::{Deserialize, Serialize};

pub const FORMAT: &str = "hsm-linux-probe-logs-status";
pub const VERSION: u32 = 1;
/// Where the helper's unit (`RuntimeDirectory=hsm-linux-probe-logs`) keeps it.
pub const DEFAULT_PATH: &str = "/run/hsm-linux-probe-logs/status.json";

/// The state of one log source, as one word for the sensor and a detail for its comment.
#[derive(Clone, Copy, Debug, PartialEq, Eq, Serialize, Deserialize, PartialOrd, Ord)]
#[serde(rename_all = "snake_case")]
pub enum SourceState {
    /// Applied; its files are read and deleted by the rule.
    Ok,
    /// Some of its files start with the same line: Vector reads only one of them.
    RepeatedFirstLine,
    /// Applied, but the agent cannot tell its delivered files (its configuration; on Windows a
    /// name reached through a link), so they go only after their retention as undelivered ones;
    /// or it cannot delete them at all (no retention from the server, no POSIX delete).
    DeletionOff,
    /// A file holds a line longer than `max_line_bytes`: Vector discarded that line, so the file
    /// is not delivered and stays for its retention (then it is deleted undelivered).
    LineTooLong,
    /// The last deletion pass deleted an undelivered file of this source after its retention
    /// (the delivery-bound retention, case 3); the detail says which and why.
    UndeliveredDeleted,
    /// It reads containers another source reads too (#2118, 0.18.18): leaving them out could
    /// lose them ([`crate::claims::Decided::read_twice`]); the detail says which and why.
    ReadTwice,
    /// The server's configuration for it was refused; the last good one (if any) runs.
    NotApplied,
    /// The helper could not look at its files.
    Error,
}

impl SourceState {
    pub fn as_str(self) -> &'static str {
        match self {
            SourceState::Ok => "ok",
            SourceState::RepeatedFirstLine => "repeated first line",
            SourceState::DeletionOff => "deletion off",
            SourceState::LineTooLong => "line too long",
            SourceState::UndeliveredDeleted => "undelivered deleted",
            SourceState::ReadTwice => "read twice",
            SourceState::NotApplied => "not applied",
            SourceState::Error => "error",
        }
    }
}

#[derive(Clone, Debug, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct SourceStatus {
    pub state: Option<SourceState>,
    /// The file name, the reason, the version refused.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub detail: Option<String>,
}

#[derive(Clone, Debug, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct VectorStatus {
    /// `hsm-vector.service` is active and serves its metrics.
    pub running: bool,
    /// The sum of `vector_component_errors_total` since the helper started, carried across
    /// Vector restarts (the counter itself restarts with Vector).
    pub errors_total: u64,
    /// Likewise `vector_component_discarded_events_total`.
    pub discarded_events_total: u64,
}

#[derive(Clone, Debug, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ConfigurationStatus {
    /// The version the server sent last.
    pub version: String,
    /// Everything it sent is in effect.
    pub complete: bool,
    /// What Vector did with it, and why a part was refused.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub problem: Option<String>,
}

/// What became of one additional product's configuration (#2118 part 6c): the one the probe
/// handed over for it, and whether all of it is in effect beside the own product's.
#[derive(Clone, Debug, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct AdditionalStatus {
    /// The product's name, as the key check reported it.
    pub product: String,
    /// The version handed over; `None` when its entry could not be read.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub version: Option<String>,
    /// All of it is in effect.
    pub complete: bool,
    /// Why not, or what Vector did with it.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub problem: Option<String>,
}

impl AdditionalStatus {
    /// `applied <version>`, or `<version> not fully applied: <why>`, as the `Other products`
    /// sensor names it after the product.
    pub fn line(&self) -> String {
        let version = self.version.as_deref().unwrap_or("?");
        match (&self.problem, self.complete) {
            (None, true) => format!("applied {version}"),
            (problem, _) => format!(
                "{version} not fully applied: {}",
                problem.as_deref().unwrap_or("see the helper's journal")
            ),
        }
    }
}

#[derive(Clone, Debug, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct LagStatus {
    /// Bytes of complete lines in the followed files that Vector has not read (not delivered:
    /// the read position moves only on the store's 2xx).
    pub undelivered_bytes: u64,
    /// How long the oldest of them has waited, as far as the helper has seen (0: none).
    pub oldest_undelivered_secs: u64,
    /// The survey could not see every followed file (a folder it could not open, Vector's
    /// checkpoints it could not read): the first thing it could not see, and how many more. The
    /// two numbers above then count only the files it saw, and the agents post them as Error with
    /// this in the comment (rule 8: a pass that could not look never reads as "nothing waits").
    /// `None`: the survey saw everything.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub incomplete: Option<String>,
}

/// Something Vector does not read now (#2101): a source it reported read errors for in the last
/// pass, or a container the agent stopped reading because Docker cannot read its log. The
/// `Not read` sensor counts them and names them in its comment; the source's state is `error`
/// with the same text.
#[derive(Clone, Debug, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct NotRead {
    /// The source (its component id).
    pub source: String,
    /// The container, as `<name> (<id, 12 characters>)` or the id alone; `None` for the source as
    /// a whole.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub container: Option<String>,
    /// What Vector reported and what the agent does about it.
    pub detail: String,
}

impl NotRead {
    /// One line: `<source>: <detail>` (the detail names the container).
    pub fn line(&self) -> String {
        format!("{}: {}", self.source, self.detail)
    }
}

/// The `local` folder beside the one HSM writes (#2118 part 8): a Vector configuration an
/// administrator of the host makes by hand, which Vector reads with HSM's and the agent never
/// writes. Validated with HSM's set; a broken file there stops Vector from starting at all.
#[derive(Clone, Debug, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct LocalStatus {
    /// The configuration files Vector loads from it.
    pub files: u32,
    /// The first error line of `vector validate` over HSM's configuration with it; `None` when
    /// it validates.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub error: Option<String>,
    /// While it is invalid: Vector is not running (a narrowed policy stopped it and it cannot load
    /// the folder, or it was not running), rather than keeping its last good configuration.
    #[serde(default, skip_serializing_if = "std::ops::Not::not")]
    pub vector_stopped: bool,
}

impl LocalStatus {
    /// A folder that validates with HSM's configuration.
    pub fn valid(files: u32) -> LocalStatus {
        LocalStatus {
            files,
            error: None,
            vector_stopped: false,
        }
    }

    /// A folder that does not validate, cannot be listed or is not trusted: `error` says why.
    pub fn invalid(files: u32, error: String) -> LocalStatus {
        LocalStatus {
            files,
            error: Some(error),
            vector_stopped: false,
        }
    }

    /// The one line the server shows per host: the comment of the `Configuration` sensor.
    pub fn line(&self) -> String {
        let files = if self.files == 1 {
            "1 file".to_string()
        } else {
            format!("{} files", self.files)
        };
        let vector = if self.vector_stopped {
            "Vector is stopped"
        } else {
            "Vector keeps its last good configuration"
        };
        match &self.error {
            None => {
                format!("Local Vector config on this host: {files}, valid. Not managed by HSM.")
            }
            Some(error) => format!(
                "Local Vector config on this host: {files}, invalid: {error}. Not managed by HSM. \
                 {vector}; HSM's changes wait until it is fixed."
            ),
        }
    }
}

#[derive(Clone, Debug, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct Status {
    pub format: String,
    pub version: u32,
    /// `CLOCK_MONOTONIC` of the pass, in ns: how old the report is.
    pub mono_ns: u64,
    pub wall_ms: i64,
    pub vector: VectorStatus,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub configuration: Option<ConfigurationStatus>,
    /// The `local` folder, as the last apply judged it; `None` before one.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub local: Option<LocalStatus>,
    pub lag: LagStatus,
    pub sources: BTreeMap<String, SourceStatus>,
    /// Files deleted since the helper started, delivered or not.
    pub deleted_total: u64,
    /// Of them, undelivered files deleted after their retention (the delivery-bound retention,
    /// case 3), since the helper started.
    #[serde(default)]
    pub undelivered_deleted_total: u64,
    /// The last of them ([`crate::rule::ExpiredFile::describe`]): the comment of
    /// `Undelivered files deleted`.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub last_undelivered_deleted: Option<String>,
    /// The undelivered files this pass deleted, one line each, for the agent's log (the Linux
    /// helper also writes them to its journal). Empty in a pass that deleted none.
    #[serde(default, skip_serializing_if = "Vec::is_empty")]
    pub undelivered_deleted: Vec<String>,
    /// What this pass did that the agent's log keeps, one line each: the read positions of a
    /// source that is gone, removed (#2102). The Linux helper writes the same lines to its
    /// journal. Empty in a pass that did none of it.
    #[serde(default, skip_serializing_if = "Vec::is_empty")]
    pub notes: Vec<String>,
    /// Why the host configuration the probe handed over is not taken this pass: it could not be
    /// read or was refused as a whole, or the local policy is not good (then nothing is applied).
    /// `None` when it was read, or there is none yet. The probe shows it in `Configuration`.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub handover: Option<String>,
    /// The additional products the probe handed over (#2118 part 6c), by tag; empty when it
    /// serves none.
    #[serde(default, skip_serializing_if = "BTreeMap::is_empty")]
    pub additional: BTreeMap<String, AdditionalStatus>,
    /// Why the additional products' handover could not be read this pass: what was in effect
    /// for them stays. `None` when it was read, or there is none.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub additional_handover: Option<String>,
    /// What Vector does not read now (#2101), one entry per source or container; empty when it
    /// reads everything it was given.
    #[serde(default, skip_serializing_if = "Vec::is_empty")]
    pub not_read: Vec<NotRead>,
    /// The container sources of the additional products in effect (#2118, 0.18.18), by their
    /// tagged component id: the agent posts their state beside its own sources, so the server can
    /// tell each of those products whether this host reads its containers or another product
    /// does. Their state is in `sources`.
    #[serde(default, skip_serializing_if = "BTreeSet::is_empty")]
    pub additional_containers: BTreeSet<String>,
    /// Why the helper could not do part of its pass.
    #[serde(default)]
    pub problems: Vec<String>,
}

impl Status {
    pub fn new(mono_ns: u64, wall_ms: i64) -> Self {
        Self {
            format: FORMAT.to_string(),
            version: VERSION,
            mono_ns,
            wall_ms,
            ..Self::default()
        }
    }

    pub fn render(&self) -> String {
        let mut text = serde_json::to_string_pretty(self).unwrap_or_default();
        text.push('\n');
        text
    }

    pub fn parse(text: &str) -> Result<Status, String> {
        let status: Status =
            serde_json::from_str(text).map_err(|error| format!("not a status: {error}"))?;
        if status.format != FORMAT || status.version != VERSION {
            return Err(format!(
                "not a {FORMAT} {VERSION} file: {} {}",
                status.format, status.version
            ));
        }
        Ok(status)
    }
}

/// Replace `path` with `text` atomically (a temp file next to it, then a rename).
pub fn write_atomic(path: &Path, text: &str) -> io::Result<()> {
    let mut name = path.file_name().unwrap_or_default().to_os_string();
    name.push(".tmp");
    let temp: PathBuf = path.with_file_name(name);
    let written = std::fs::File::create(&temp)
        .and_then(|mut out| out.write_all(text.as_bytes()))
        .and_then(|()| std::fs::rename(&temp, path));
    written.inspect_err(|_| {
        let _ = std::fs::remove_file(&temp);
    })
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn a_status_round_trips_and_a_foreign_file_is_refused() {
        let mut status = Status::new(5, 6);
        status.vector.running = true;
        status.sources.insert(
            "app".into(),
            SourceStatus {
                state: Some(SourceState::LineTooLong),
                detail: Some("/var/log/hsm/app/x.log".into()),
            },
        );
        let text = status.render();
        assert!(text.contains("\"line_too_long\""), "{text}");
        assert_eq!(Status::parse(&text), Ok(status));
        assert!(Status::parse(&text.replace(FORMAT, "other")).is_err());
        assert!(Status::parse(&text.replace("\"version\": 1", "\"version\": 2")).is_err());
        assert!(Status::parse("{").is_err());
    }
}
