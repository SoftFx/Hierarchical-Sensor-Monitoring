//! The deletion rule's conditions that read only the survey (ADR-0026 points 11 and 12, amended
//! 2026-12-07), the same on every host (#2040, part W2): what is decided before a file is opened
//! for its delete. The delete itself is the host's: `crate::deletion` on Linux (rename, re-check,
//! unlink, with a journal), `crate::win::deletion` on Windows (one handle, re-check, POSIX delete).
//!
//! The rule is the **delivery-bound retention** (`aicontext/glossary.md`): a log file on a host
//! exists only to be delivered.
//!
//! 1. Delivered in full ([`Verdict::Delivered`]): deleted once it has not changed for the quiet
//!    period, the policy's `minRetentionSecs`, so a program that opens, appends and closes per
//!    write does not lose its current file between two writes.
//! 2. Not delivered: kept for the retention the server sends with the source (the retention of
//!    the log's storage class, never less than the quiet period).
//! 3. Not delivered and unchanged for longer than that retention ([`Verdict::Expired`]): deleted
//!    too, with why it was not delivered, which the host logs and posts
//!    (`Product logs/Undelivered files deleted`). The policy's `deleteUndelivered: false` keeps
//!    such files instead.
//!
//! Case 3 relaxes only "delivered": a file held for writing, a hard-linked file, a file outside
//! the deletion roots and any doubt of the survey still keep the file, and the delete is the same
//! safe delete as case 1.

use std::path::{Path, PathBuf};
use std::time::{Duration, SystemTime};

use serde::{Deserialize, Serialize};

use crate::files::{Survey, SurveyedFile};
use crate::fingerprint::Fingerprint;
use crate::host_config::SourcePolicy;
use crate::policy::Policy;
use crate::topology::FileSource;

/// Why a file was kept.
#[derive(Clone, Debug, PartialEq, Eq, Serialize, Deserialize)]
#[serde(tag = "reason", rename_all = "snake_case")]
pub enum Kept {
    /// The survey could not see everything (its doubts are in the report).
    SurveyIncomplete,
    /// The server sent no policy for the source.
    NoPolicy,
    /// The configuration makes the read position mean something else (condition 5 and the
    /// source's own settings).
    DeletionBlocked {
        why: String,
    },
    /// The policy's `max_line_bytes` differs from the configuration's.
    LineLimitMismatch,
    HardLinked,
    OutsideRoot,
    /// Shorter than its fingerprint (Vector has not read it either).
    NoFingerprint,
    Compressed,
    /// Condition 2.
    RepeatedFirstLine,
    /// Condition 1: no position yet.
    NoReadPosition,
    /// Condition 1: positions in more than one source, or in another source.
    ReadInSeveralSources,
    /// Condition 1: not read to its end.
    NotFullyRead {
        position: u64,
        size: u64,
    },
    /// Delivered, but changed within the quiet period (the policy's `minRetentionSecs`).
    ChangedRecently,
    /// Condition 6.
    LineTooLong,
    /// Condition 4.
    OpenForWriting,
    /// Linux: `source` would read every free hidden name the delete could give the file and does
    /// not read the file itself (an include matches the hidden name as Vector walks a glob, one
    /// component per `*`, and its exclude does not).
    /// Vector keeps read positions per source, so should the hidden file stay (a crash between
    /// the rename and the unlink), that source would ship it as a new file. Its source shows
    /// `deletion off` (ADR-0026 point 12, amendment 2026-12-07).
    HiddenNameReadByOtherSource {
        source: String,
    },
    /// The file changed between the checks and the delete; it was put back.
    ChangedDuringDelete,
    /// Windows: the file is read-only (an administrator's or an application's choice).
    ReadOnly,
    /// Windows: the system or its file system has no POSIX delete (before Windows 10 1709 and
    /// Server 2019, or not NTFS), the only delete safe against a writer reopening the file.
    DeletionUnsupported {
        why: String,
    },
    /// Windows: the open file's final path is outside its deletion root (moved, or reached
    /// through a link).
    FinalPathOutsideRoot {
        path: String,
    },
    Error {
        message: String,
    },
}

/// What to do about [`Kept::HiddenNameReadByOtherSource`] for a file in `folder`, in the form an
/// operator enters in HSM. First: add to the other source's exclude a mask ending in
/// `*.hsm-deleting*` that points at `folder`. HSM masks are relative to the source's folder
/// (`ProductLogsValidator.CheckMasks` refuses an absolute one; the composer joins folder and mask
/// without escaping), and the helper does not know that folder: it names the file's folder, and
/// under the conventional root it gives the mask relative to it as an example. The mask's last
/// part starts with `*`, not `.`: HSM refuses a part that starts with `.` and has a wildcard (the
/// glob would match `..` with it), while a leading `*` matches the dot all the same, in Vector's
/// exclude as in the helper's. Otherwise: narrow that source's include, which also drops whatever
/// else the narrowed include no longer matches.
pub fn hidden_name_remedy(source: &str, folder: &Path) -> String {
    let root = crate::policy::CONVENTIONAL_ROOT;
    let example = match folder.strip_prefix(root) {
        Ok(relative) if relative.as_os_str().is_empty() => {
            ", for example '*.hsm-deleting*' when it is the conventional root".to_string()
        }
        Ok(relative) => format!(
            ", for example '{}/*.hsm-deleting*' when it is the conventional root",
            relative.display()
        ),
        Err(_) => String::new(),
    };
    format!(
        "add to the exclude of source '{source}' a mask that ends in *.hsm-deleting* and points \
         at the file's folder '{}', written relative to that source's own folder (the \
         conventional root's folder is {root}){example}; the exclude only drops the hidden names. \
         Or narrow its include so it no longer matches .<name>.hsm-deleting*, and it then stops \
         reading whatever the narrowed include drops",
        folder.display()
    )
}

/// The outcome of one pass.
#[derive(Clone, Debug, Default)]
pub struct PassReport {
    /// Delivered files deleted (case 1).
    pub deleted: Vec<(String, PathBuf)>,
    /// Undelivered files deleted after their retention (case 3).
    pub expired: Vec<ExpiredFile>,
    /// (source, path, why)
    pub kept: Vec<(String, PathBuf, Kept)>,
    /// Why nothing was deleted at all, when that is the case for a reason of the whole pass.
    pub doubts: Vec<String>,
    /// Files the journal still names that could not be put back: each is a problem of the
    /// status until it is (the file's source also shows it as an error).
    pub hidden: Vec<String>,
    /// What the pass put back from the journal, or under another name, for the log.
    pub notes: Vec<String>,
}

/// An undelivered file deleted after its retention (case 3), for the log, the status and the
/// `Undelivered files deleted` sensor.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct ExpiredFile {
    pub source: String,
    pub path: PathBuf,
    pub size: u64,
    /// How long it had not changed (since its modification time), in seconds.
    pub age_secs: u64,
    /// The retention it outlived (the source's, never less than the quiet period), in seconds.
    pub retention_secs: u64,
    /// Why it was not delivered, as far as the agent can tell.
    pub why: String,
}

impl ExpiredFile {
    /// One line for the log and the sensor's comment.
    pub fn describe(&self) -> String {
        format!(
            "deleted undelivered {} of source '{}' ({} bytes, unchanged for {} s, retention {} s): {}",
            self.path.display(),
            self.source,
            self.size,
            self.age_secs,
            self.retention_secs,
            self.why
        )
    }
}

/// What the rule lets the host delete, decided on the survey; the host still checks the rest
/// (no writer, the same file, the line limit of a delivered one) before it deletes.
#[derive(Clone, Debug, PartialEq, Eq)]
pub enum Verdict {
    /// Case 1: delivered in full and unchanged for longer than `quiet`.
    Delivered { quiet: Duration },
    /// Case 3: not delivered (`why`) and unchanged for longer than `retention`.
    Expired { why: String, retention: Duration },
}

impl Verdict {
    /// The age (since the modification time) the file must still exceed when it is deleted.
    pub fn min_age(&self) -> Duration {
        match self {
            Verdict::Delivered { quiet } => *quiet,
            Verdict::Expired { retention, .. } => *retention,
        }
    }

    /// The report entry of a file deleted under this verdict: `None` for a delivered one (it goes
    /// to [`PassReport::deleted`]).
    pub fn expired(&self, file: &SurveyedFile, now: SystemTime) -> Option<ExpiredFile> {
        match self {
            Verdict::Delivered { .. } => None,
            Verdict::Expired { why, retention } => Some(ExpiredFile {
                source: file.source.clone(),
                path: file.path.clone(),
                size: file.size,
                age_secs: now
                    .duration_since(file.modified)
                    .map_or(0, |age| age.as_secs()),
                retention_secs: retention.as_secs(),
                why: why.clone(),
            }),
        }
    }
}

/// Why a file kept for `kept` is not delivered, when that is why it is kept: such a file goes
/// once it outlives its retention (case 3). `None` for every reason that keeps a file whatever
/// its age.
pub fn undelivered_reason(kept: &Kept) -> Option<String> {
    Some(match kept {
        Kept::NoReadPosition => {
            "Vector has no read position for it: the log store acknowledged none of it".into()
        }
        Kept::NotFullyRead { position, size } => format!(
            "{} of its {size} bytes not acknowledged by the log store (store down or refusing, \
             or Vector behind)",
            size.saturating_sub(*position)
        ),
        Kept::ReadInSeveralSources => {
            "its fingerprint has read positions in more than one source: its delivery cannot be \
             told"
                .into()
        }
        Kept::RepeatedFirstLine => {
            "another file has the same fingerprint (repeated first line): Vector reads only one \
             of them"
                .into()
        }
        Kept::NoFingerprint => "shorter than its fingerprint: Vector never read it".into(),
        Kept::Compressed => "compressed: its delivery cannot be checked".into(),
        Kept::LineTooLong => "a line at least max_line_bytes long, which Vector discards".into(),
        Kept::LineLimitMismatch => {
            "the server's maxLineBytes differs from the configuration's: its delivery cannot be \
             checked"
                .into()
        }
        Kept::DeletionBlocked { why } => {
            format!("its source's settings do not let the agent check delivery: {why}")
        }
        _ => return None,
    })
}

/// Case 3 for a file kept for `why`: [`Verdict::Expired`] when `why` means "not delivered", the
/// policy allows it (`deleteUndelivered`) and the file has not changed for longer than the
/// source's retention (never less than the quiet period); else `why` stands.
pub fn expire(
    why: Kept,
    file: &SurveyedFile,
    policy: &SourcePolicy,
    now: SystemTime,
    host: &Policy,
) -> Result<Verdict, Kept> {
    let Some(reason) = undelivered_reason(&why) else {
        return Err(why);
    };
    if !host.delete_undelivered {
        return Err(why);
    }
    let retention = Duration::from_secs(policy.retention_secs.max(host.min_retention_secs));
    match now.duration_since(file.modified) {
        Ok(age) if age > retention => Ok(Verdict::Expired {
            why: reason,
            retention,
        }),
        // One in the future is not old.
        _ => Err(why),
    }
}

/// Every condition of the rule that the survey answers. First what keeps a file whatever its
/// age: a hard link, a file outside the deletion roots (`may_delete`, the host's textual check),
/// a fingerprint that could not be read. Then whether it is delivered: the source's blockers,
/// the line limit, the fingerprint, conditions 2 and 1. Delivered: case 1 once the file has not
/// changed for the quiet period (`host.min_retention_secs`), on the modification time (mtime: a
/// rename or chmod bumps ctime; one in the future is not old). Not delivered: case 3
/// ([`expire`]). Condition 4 (no writer) and 6 (no line too long) need the file open and are the
/// host's.
pub fn check_survey(
    file: &SurveyedFile,
    source: &FileSource,
    policy: &SourcePolicy,
    survey: &Survey,
    now: SystemTime,
    host: &Policy,
    may_delete: bool,
) -> Result<Verdict, Kept> {
    if file.links != 1 {
        return Err(Kept::HardLinked);
    }
    if !may_delete {
        return Err(Kept::OutsideRoot);
    }
    if let Err(message) = &file.fingerprint {
        return Err(Kept::Error {
            message: message.clone(),
        });
    }
    match delivered(file, source, policy, survey) {
        Ok(()) => {
            let quiet = Duration::from_secs(host.min_retention_secs);
            match now.duration_since(file.modified) {
                Ok(age) if age > quiet => Ok(Verdict::Delivered { quiet }),
                _ => Err(Kept::ChangedRecently),
            }
        }
        Err(why) => expire(why, file, policy, now, host),
    }
}

/// Is all of the file delivered, as far as the survey tells: `Err` says why not.
fn delivered(
    file: &SurveyedFile,
    source: &FileSource,
    policy: &SourcePolicy,
    survey: &Survey,
) -> Result<(), Kept> {
    if let Some(why) = source.deletion_blockers.first() {
        return Err(Kept::DeletionBlocked { why: why.clone() });
    }
    // A link under a read root (Windows: the survey follows none): Vector follows it, so what
    // the agent sees of this source is not all Vector reads.
    if let Some(why) = survey.deletion_off.get(&source.id) {
        return Err(Kept::DeletionBlocked { why: why.clone() });
    }
    if u64::try_from(source.max_line_bytes()).ok() != Some(policy.max_line_bytes) {
        return Err(Kept::LineLimitMismatch);
    }
    let checksum = match &file.fingerprint {
        Ok(Fingerprint::Checksum(checksum)) => *checksum,
        Ok(Fingerprint::TooShort) => return Err(Kept::NoFingerprint),
        Ok(Fingerprint::Compressed) => return Err(Kept::Compressed),
        Err(message) => {
            return Err(Kept::Error {
                message: message.clone(),
            })
        }
    };
    // Condition 2.
    if survey.checksum_files.get(&checksum).copied().unwrap_or(0) != 1 {
        return Err(Kept::RepeatedFirstLine);
    }
    // Condition 1.
    let position = match survey.index.positions(checksum) {
        [] => return Err(Kept::NoReadPosition),
        [only] if only.source == file.source => only.position,
        _ => return Err(Kept::ReadInSeveralSources),
    };
    if position != file.size {
        return Err(Kept::NotFullyRead {
            position,
            size: file.size,
        });
    }
    Ok(())
}
