//! The deletion rule's conditions that read only the survey (ADR-0026 points 11 and 12), the same
//! on every host (#2040, part W2): what is decided before a file is opened for its delete. The
//! delete itself is the host's: `crate::deletion` on Linux (rename, re-check, unlink, with a
//! journal), `crate::win::deletion` on Windows (one handle, re-check, POSIX delete).

use std::path::PathBuf;
use std::time::{Duration, SystemTime};

use serde::{Deserialize, Serialize};

use crate::files::{Survey, SurveyedFile};
use crate::fingerprint::Fingerprint;
use crate::host_config::SourcePolicy;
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
    /// Condition 3.
    NotOlderThanRetention,
    /// Condition 6.
    LineTooLong,
    /// Condition 4.
    OpenForWriting,
    /// Every hidden name the agent tried matches some source's patterns.
    NoSafeHiddenName,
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

/// The outcome of one pass.
#[derive(Clone, Debug, Default)]
pub struct PassReport {
    pub deleted: Vec<(String, PathBuf)>,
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

/// Every condition of the rule that the survey answers, in the order the Linux agent always
/// checked them: the source's blockers, the line limit, hard links, the deletion roots
/// (`may_delete`, the host's textual check), the fingerprint, conditions 2, 1 and 3 (the age
/// never less than `min_retention_secs`, the policy's). Condition 4 (no writer) and 6 (no line
/// too long) need the file open and are the host's.
pub fn check_survey(
    file: &SurveyedFile,
    source: &FileSource,
    policy: &SourcePolicy,
    survey: &Survey,
    now: SystemTime,
    min_retention_secs: u64,
    may_delete: bool,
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
    if file.links != 1 {
        return Err(Kept::HardLinked);
    }
    if !may_delete {
        return Err(Kept::OutsideRoot);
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
    // Condition 3, on the modification time (mtime: a rename or chmod bumps ctime). One in the
    // future is not old. Never less than the policy's minimum, whatever the source says.
    let retention = Duration::from_secs(policy.retention_secs.max(min_retention_secs));
    match now.duration_since(file.modified) {
        Ok(age) if age > retention => {}
        _ => return Err(Kept::NotOlderThanRetention),
    }
    Ok(())
}
