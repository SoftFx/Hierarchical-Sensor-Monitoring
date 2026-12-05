//! The deletion rule (ADR-0026 points 11 and 12): the agent deletes a log file, Vector never does,
//! and only when every condition holds:
//!
//! 1. Vector's read position for the file's fingerprint exists in exactly one source, the file's
//!    own, and equals the file's size;
//! 2. no other file the sources follow has the same fingerprint;
//! 3. the file was last changed longer ago than the source's retention (and the policy's minimum);
//! 4. no process holds the file open for writing ([`crate::writers`]);
//! 5. every sink the source reaches is the files sink of point 7, written by the agent
//!    ([`crate::topology`]);
//! 6. no line of the file is as long as the source's `max_line_bytes`.
//!
//! Only under a deletion root of the host's policy (`crate::policy`, default `/var/log/hsm`), and
//! outside `/var/log/hsm` only when the source also says `deleteOutsideRoot`.
//!
//! The delete itself is made safe against a writer that opens the file meanwhile and against a
//! folder swapped for a link: the folder is opened beneath its deletion root without following
//! any link (`crate::folder`), and every step names the file relative to that descriptor. The file
//! is renamed to a hidden name in the same folder that no source's patterns match (a writer
//! opening the old path afterwards creates a new file), the writers are scanned again and the
//! device, inode, size and change time compared, and only then is it unlinked — or renamed back.
//! Each hidden name is written to a journal in the state folder before the rename and taken out
//! after the unlink or the rename back, so a helper killed in between puts the file back at its
//! next start ([`restore_from_journal`]).
//!
//! Fail closed everywhere: a source without a policy, a doubt of the survey (a folder or a
//! checkpoint file that could not be read), a symbolic or hard link, a file outside the deletion
//! roots, a failed or hung writer scan, a journal that cannot be written — each keeps files, and
//! says why.

use std::collections::HashMap;
use std::ffi::OsStr;
use std::fs::{self, OpenOptions};
use std::io;
use std::os::unix::fs::{MetadataExt, OpenOptionsExt};
use std::path::{Path, PathBuf};
use std::sync::atomic::AtomicBool;
use std::sync::Arc;
use std::time::{Duration, SystemTime, UNIX_EPOCH};

use glob::{MatchOptions, Pattern};
use serde::{Deserialize, Serialize};

use crate::files::{has_line_of_at_least, Survey, SurveyedFile};
use crate::fingerprint::Fingerprint;
use crate::folder::Folder;
use crate::policy::Policy;
use crate::topology::FileSource;
use crate::writers::{self, FileId};

pub use crate::host_config::SourcePolicy;
pub use crate::policy::CONVENTIONAL_ROOT;

/// The journal of hidden names, in the helper's state folder.
pub const JOURNAL_FILE: &str = "deleting.json";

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
    Symlink,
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
}

/// A test seam: called after the candidates were renamed to their hidden names and before the
/// second writer scan (original path, hidden path).
pub type AfterRename<'a> = &'a mut dyn FnMut(&Path, &Path);

/// One hidden name between the rename and the unlink or the rename back.
#[derive(Clone, Debug, PartialEq, Eq, Serialize, Deserialize)]
pub struct JournalEntry {
    pub folder: PathBuf,
    pub hidden: String,
    pub original: String,
    pub dev: u64,
    pub ino: u64,
}

/// The journal file, rewritten (atomically, flushed) on every change.
#[derive(Debug)]
struct Journal {
    path: PathBuf,
    entries: Vec<JournalEntry>,
}

impl Journal {
    fn save(&self) -> io::Result<()> {
        if self.entries.is_empty() {
            return match fs::remove_file(&self.path) {
                Err(error) if error.kind() != io::ErrorKind::NotFound => Err(error),
                _ => Ok(()),
            };
        }
        let text = serde_json::to_vec_pretty(&self.entries).map_err(io::Error::other)?;
        crate::secrets::write_private(&self.path, &text)
    }

    fn add(&mut self, entry: JournalEntry) -> io::Result<()> {
        self.entries.push(entry);
        let saved = self.save();
        if saved.is_err() {
            self.entries.pop();
        }
        saved
    }

    fn remove(&mut self, folder: &Path, hidden: &str) -> io::Result<()> {
        self.entries
            .retain(|entry| !(entry.folder == folder && entry.hidden == hidden));
        self.save()
    }
}

/// The deletion rule over one survey.
pub struct Deleter {
    /// The host's policy: deletion roots and the minimum retention. The helper replaces it every
    /// pass.
    pub policy: Policy,
    /// [`CONVENTIONAL_ROOT`]; tests point it elsewhere.
    pub conventional_root: PathBuf,
    /// `/proc`.
    pub proc_root: PathBuf,
    /// How long a writer scan may take (a `stat` through `/proc/<pid>/fd` can hang on a stuck
    /// network or FUSE file system).
    pub scan_timeout: Duration,
    /// Set while a writer scan runs (and stays set while one is stuck).
    scan_running: Arc<AtomicBool>,
    journal: Journal,
    /// Line scans already done: (file, size, modification time, ctime, limit) -> has a too long
    /// line.
    scans: HashMap<ScanKey, bool>,
}

type ScanKey = (FileId, u64, SystemTime, (i64, i64), u64);

struct Candidate<'s> {
    file: &'s SurveyedFile,
    folder: Folder,
    name: String,
    hidden: String,
    /// The ctime the rename itself left (a rename moves ctime on Linux): the re-check before the
    /// unlink must find it unchanged.
    renamed_changed: (i64, i64),
}

fn file_id(stat: &libc::stat) -> FileId {
    (stat.st_dev, stat.st_ino)
}

fn ctime(stat: &libc::stat) -> (i64, i64) {
    (stat.st_ctime, stat.st_ctime_nsec)
}

fn mtime(stat: &libc::stat) -> Option<SystemTime> {
    let secs = u64::try_from(stat.st_mtime).ok()?;
    let nanos = u32::try_from(stat.st_mtime_nsec).ok()?;
    UNIX_EPOCH.checked_add(Duration::new(secs, nanos))
}

fn is_regular(stat: &libc::stat) -> bool {
    stat.st_mode & libc::S_IFMT == libc::S_IFREG
}

impl Deleter {
    /// `journal` is the journal file (`/var/lib/hsm-vector/deleting.json`).
    pub fn new(
        policy: Policy,
        conventional_root: impl Into<PathBuf>,
        proc_root: impl Into<PathBuf>,
        journal: impl Into<PathBuf>,
    ) -> Self {
        Self {
            policy,
            conventional_root: conventional_root.into(),
            proc_root: proc_root.into(),
            scan_timeout: Duration::from_secs(60),
            scan_running: Arc::new(AtomicBool::new(false)),
            journal: Journal {
                path: journal.into(),
                entries: Vec::new(),
            },
            scans: HashMap::new(),
        }
    }

    /// May a file at `path` be deleted, for a source that does or does not allow deleting
    /// outside the conventional root?
    fn may_delete(&self, path: &Path, delete_outside_root: bool) -> bool {
        self.policy
            .may_delete(path, delete_outside_root, &self.conventional_root)
    }

    /// Apply the rule to every surveyed file and delete those that pass.
    pub fn run(
        &mut self,
        sources: &[FileSource],
        policies: &[SourcePolicy],
        survey: &Survey,
        now: SystemTime,
        after_rename: Option<AfterRename<'_>>,
    ) -> PassReport {
        let mut report = PassReport::default();
        if !survey.doubts.is_empty() {
            report.doubts.clone_from(&survey.doubts);
            for file in &survey.files {
                report.kept.push((
                    file.source.clone(),
                    file.path.clone(),
                    Kept::SurveyIncomplete,
                ));
            }
            return report;
        }
        let by_id: HashMap<&str, &FileSource> = sources
            .iter()
            .map(|source| (source.id.as_str(), source))
            .collect();
        let policy_of: HashMap<&str, &SourcePolicy> = policies
            .iter()
            .map(|policy| (policy.id.as_str(), policy))
            .collect();
        let patterns = hidden_name_guards(sources);

        // Conditions 1, 2, 3, 5 and 6, and the link and root rules, file by file.
        let mut checked = Vec::new();
        for file in &survey.files {
            let verdict = match (
                by_id.get(file.source.as_str()),
                policy_of.get(file.source.as_str()),
            ) {
                (Some(source), Some(policy)) => self.check(file, source, policy, survey, now),
                _ => Err(Kept::NoPolicy),
            };
            match verdict {
                Ok(()) => checked.push(file),
                Err(kept) => report
                    .kept
                    .push((file.source.clone(), file.path.clone(), kept)),
            }
        }
        if checked.is_empty() {
            return report;
        }

        // Condition 4, then the safe delete.
        let first =
            match writers::scan_bounded(&self.proc_root, self.scan_timeout, &self.scan_running) {
                Ok(scan) => scan,
                Err(error) => {
                    report.doubts.push(format!("writer scan: {error}"));
                    keep_all(&mut report, &checked, Kept::Error { message: error });
                    return report;
                }
            };
        let mut renamed: Vec<Candidate<'_>> = Vec::new();
        for file in checked {
            if first.holds(file.id) {
                report
                    .kept
                    .push((file.source.clone(), file.path.clone(), Kept::OpenForWriting));
                continue;
            }
            match self.hide_checked(file, &patterns) {
                Ok(candidate) => renamed.push(candidate),
                Err(kept) => report
                    .kept
                    .push((file.source.clone(), file.path.clone(), kept)),
            }
        }
        if renamed.is_empty() {
            return report;
        }
        if let Some(hook) = after_rename {
            for candidate in &renamed {
                hook(
                    &candidate.file.path,
                    &candidate.folder.path.join(&candidate.hidden),
                );
            }
        }
        let second = writers::scan_bounded(&self.proc_root, self.scan_timeout, &self.scan_running);
        for candidate in renamed {
            let file = candidate.file;
            let unchanged = match &second {
                Ok(scan) => same_file(&candidate).map(|same| same && !scan.holds(file.id)),
                Err(error) => Err(error.clone()),
            };
            let hidden = OsStr::new(&candidate.hidden);
            match unchanged {
                Ok(true) => match candidate.folder.unlink(hidden) {
                    Ok(()) => {
                        let forgot = self.forget(&candidate);
                        report
                            .deleted
                            .push((file.source.clone(), file.path.clone()));
                        if let Err(message) = forgot {
                            report.doubts.push(message);
                        }
                    }
                    Err(error) => {
                        let back = self.restore(&candidate);
                        report.kept.push((
                            file.source.clone(),
                            file.path.clone(),
                            Kept::Error {
                                message: format!(
                                    "cannot unlink {}: {error}{back}",
                                    candidate.folder.path.join(&candidate.hidden).display()
                                ),
                            },
                        ));
                    }
                },
                Ok(false) | Err(_) => {
                    let back = self.restore(&candidate);
                    let kept = match (&unchanged, back.is_empty()) {
                        (Ok(false), true) => Kept::ChangedDuringDelete,
                        (Ok(false), false) => Kept::Error {
                            message: format!("changed during the delete{back}"),
                        },
                        (Err(error), _) => Kept::Error {
                            message: format!("{error}{back}"),
                        },
                        _ => unreachable!(),
                    };
                    report
                        .kept
                        .push((file.source.clone(), file.path.clone(), kept));
                }
            }
        }
        report
    }

    /// Open the file's folder safely, check the file is still the surveyed one and rename it to a
    /// hidden name, journaled.
    fn hide_checked<'s>(
        &mut self,
        file: &'s SurveyedFile,
        patterns: &[Pattern],
    ) -> Result<Candidate<'s>, Kept> {
        let error = |message: String| Kept::Error { message };
        let root = self
            .policy
            .deletion_root_of(&file.path)
            .ok_or(Kept::OutsideRoot)?
            .to_path_buf();
        let (Some(parent), Some(name)) = (
            file.path.parent(),
            file.path.file_name().and_then(OsStr::to_str),
        ) else {
            return Err(error(format!(
                "{} has no UTF-8 file name",
                file.path.display()
            )));
        };
        let folder = Folder::open_beneath(&root, parent).map_err(error)?;
        // Nothing changed since the survey, ctime included: the conditions above were decided on
        // what the survey saw.
        let stat = folder
            .stat(OsStr::new(name))
            .map_err(|e| error(format!("cannot stat {}: {e}", file.path.display())))?;
        if !is_regular(&stat)
            || file_id(&stat) != file.id
            || u64::try_from(stat.st_size).ok() != Some(file.size)
            || mtime(&stat) != Some(file.modified)
            || ctime(&stat) != file.changed
        {
            return Err(Kept::ChangedDuringDelete);
        }
        let hidden = match self.hide(&folder, name, file.id, patterns) {
            Ok(Some(hidden)) => hidden,
            Ok(None) => return Err(Kept::NoSafeHiddenName),
            Err(e) => return Err(error(format!("cannot rename {}: {e}", file.path.display()))),
        };
        let mut candidate = Candidate {
            file,
            folder,
            name: name.to_string(),
            hidden,
            renamed_changed: (0, 0),
        };
        match candidate.folder.stat(OsStr::new(&candidate.hidden)) {
            Ok(stat) if file_id(&stat) == file.id => {
                candidate.renamed_changed = ctime(&stat);
                Ok(candidate)
            }
            Ok(_) => {
                let back = self.restore(&candidate);
                Err(error(format!(
                    "{} is not the file that was checked{back}",
                    candidate.hidden
                )))
            }
            Err(e) => {
                let back = self.restore(&candidate);
                Err(error(format!(
                    "cannot stat {}: {e}{back}",
                    candidate.hidden
                )))
            }
        }
    }

    /// Rename `name` to a hidden name in `folder` that no pattern matches and that does not
    /// exist; the name goes into the journal first. `Ok(None)` when every name tried matches a
    /// pattern.
    fn hide(
        &mut self,
        folder: &Folder,
        name: &str,
        id: FileId,
        patterns: &[Pattern],
    ) -> io::Result<Option<String>> {
        for attempt in 0..8u32 {
            let hidden = match attempt {
                0 => format!(".{name}.hsm-deleting"),
                n => format!(".{name}.hsm-deleting-{n}"),
            };
            if matched_by_any(&folder.path.join(&hidden), patterns) {
                continue;
            }
            match folder.stat(OsStr::new(&hidden)) {
                Ok(_) => continue,
                Err(error) if error.kind() == io::ErrorKind::NotFound => {}
                Err(error) => return Err(error),
            }
            self.journal.add(JournalEntry {
                folder: folder.path.clone(),
                hidden: hidden.clone(),
                original: name.to_string(),
                dev: id.0,
                ino: id.1,
            })?;
            match folder.rename_noreplace(OsStr::new(name), OsStr::new(&hidden)) {
                Ok(()) => return Ok(Some(hidden)),
                Err(error) => {
                    let _ = self.journal.remove(&folder.path, &hidden);
                    if error.kind() == io::ErrorKind::AlreadyExists {
                        continue;
                    }
                    return Err(error);
                }
            }
        }
        Ok(None)
    }

    /// Put a hidden file back under its name. Returns "" on success, or what went wrong, for the
    /// report (the file then stays under its hidden name, kept, not lost).
    fn restore(&mut self, candidate: &Candidate<'_>) -> String {
        match candidate
            .folder
            .rename_noreplace(OsStr::new(&candidate.hidden), OsStr::new(&candidate.name))
        {
            Ok(()) => match self.forget(candidate) {
                Ok(()) => String::new(),
                Err(message) => format!("; {message}"),
            },
            Err(error) => format!(
                "; could not rename it back ({error}), it is kept as {}",
                candidate.folder.path.join(&candidate.hidden).display()
            ),
        }
    }

    fn forget(&mut self, candidate: &Candidate<'_>) -> Result<(), String> {
        self.journal
            .remove(&candidate.folder.path, &candidate.hidden)
            .map_err(|error| format!("cannot update {}: {error}", self.journal.path.display()))
    }

    fn check(
        &mut self,
        file: &SurveyedFile,
        source: &FileSource,
        policy: &SourcePolicy,
        survey: &Survey,
        now: SystemTime,
    ) -> Result<(), Kept> {
        if let Some(why) = source.deletion_blockers.first() {
            return Err(Kept::DeletionBlocked { why: why.clone() });
        }
        if u64::try_from(source.max_line_bytes()).ok() != Some(policy.max_line_bytes) {
            return Err(Kept::LineLimitMismatch);
        }
        if file.symlink {
            return Err(Kept::Symlink);
        }
        if file.links != 1 {
            return Err(Kept::HardLinked);
        }
        if !self.may_delete(&file.path, policy.delete_outside_root) {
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
        // Condition 3. A change time in the future is not old. Never less than the policy's
        // minimum, whatever the source says.
        let retention =
            Duration::from_secs(policy.retention_secs.max(self.policy.min_retention_secs));
        match now.duration_since(file.modified) {
            Ok(age) if age > retention => {}
            _ => return Err(Kept::NotOlderThanRetention),
        }
        // Condition 6.
        if self.has_long_line(file, policy.max_line_bytes)? {
            return Err(Kept::LineTooLong);
        }
        Ok(())
    }

    /// Scan the file through a descriptor that is checked to be the surveyed file.
    fn has_long_line(&mut self, file: &SurveyedFile, limit: u64) -> Result<bool, Kept> {
        let key = (file.id, file.size, file.modified, file.changed, limit);
        if let Some(found) = self.scans.get(&key) {
            return Ok(*found);
        }
        let handle = OpenOptions::new()
            .read(true)
            .custom_flags(libc::O_NOFOLLOW | libc::O_NONBLOCK)
            .open(&file.path)
            .map_err(|error| Kept::Error {
                message: format!("cannot open {}: {error}", file.path.display()),
            })?;
        let metadata = handle.metadata().map_err(|error| Kept::Error {
            message: format!("cannot stat {}: {error}", file.path.display()),
        })?;
        if !metadata.is_file()
            || (metadata.dev(), metadata.ino()) != file.id
            || metadata.size() != file.size
            || (metadata.ctime(), metadata.ctime_nsec()) != file.changed
        {
            return Err(Kept::ChangedDuringDelete);
        }
        let found =
            has_line_of_at_least(&handle, file.size, limit).map_err(|error| Kept::Error {
                message: format!("cannot read {}: {error}", file.path.display()),
            })?;
        if self.scans.len() > 100_000 {
            self.scans.clear();
        }
        self.scans.insert(key, found);
        Ok(found)
    }
}

fn keep_all(report: &mut PassReport, files: &[&SurveyedFile], kept: Kept) {
    for file in files {
        report
            .kept
            .push((file.source.clone(), file.path.clone(), kept.clone()));
    }
}

/// Every source's include patterns, which a hidden name must not match. Matching is tried with
/// and without a literal separator, so a hidden name is refused when Vector could find it either
/// way.
fn hidden_name_guards(sources: &[FileSource]) -> Vec<Pattern> {
    sources
        .iter()
        .flat_map(|source| source.include.iter())
        .filter_map(|pattern| Pattern::new(pattern).ok())
        .collect()
}

fn matched_by_any(path: &Path, patterns: &[Pattern]) -> bool {
    let strict = MatchOptions {
        require_literal_separator: true,
        ..MatchOptions::default()
    };
    patterns.iter().any(|pattern| {
        pattern.matches_path_with(path, MatchOptions::default())
            || pattern.matches_path_with(path, strict)
    })
}

/// The hidden name is still the surveyed file: the same device and inode, size and modification
/// time, and the ctime the rename left. A change that lands in the same tick of the kernel's
/// timestamp clock as the rename (a few milliseconds on a kernel with coarse timestamps) cannot
/// be told from it by ctime; size, modification time and the writer scan still apply.
fn same_file(candidate: &Candidate<'_>) -> Result<bool, String> {
    let file = candidate.file;
    let stat = candidate
        .folder
        .stat(OsStr::new(&candidate.hidden))
        .map_err(|error| format!("cannot stat {}: {error}", candidate.hidden))?;
    Ok(is_regular(&stat)
        && file_id(&stat) == file.id
        && u64::try_from(stat.st_size).ok() == Some(file.size)
        && mtime(&stat) == Some(file.modified)
        && ctime(&stat) == candidate.renamed_changed)
}

/// Put back the files a helper that was killed in the middle of a delete left under a hidden
/// name (between the rename and the unlink or the rename back), from the journal at `path`. Run
/// at start, before any pass. Each folder is opened beneath its deletion root without following a
/// link; a hidden name that is no longer the journaled file is left alone. Returns what it did and
/// what it could not, for the log; the journal is emptied.
pub fn restore_from_journal(path: &Path, policy: &Policy) -> Vec<String> {
    let mut messages = Vec::new();
    let entries: Vec<JournalEntry> = match fs::read(path) {
        Ok(bytes) => match serde_json::from_slice(&bytes) {
            Ok(entries) => entries,
            Err(error) => {
                messages.push(format!("{} does not parse: {error}", path.display()));
                Vec::new()
            }
        },
        Err(error) if error.kind() == io::ErrorKind::NotFound => return messages,
        Err(error) => {
            messages.push(format!("cannot read {}: {error}", path.display()));
            return messages;
        }
    };
    for entry in &entries {
        let hidden_path = entry.folder.join(&entry.hidden);
        let Some(root) = policy.deletion_root_of(&entry.folder) else {
            messages.push(format!(
                "{} is left from an interrupted delete outside the deletion roots",
                hidden_path.display()
            ));
            continue;
        };
        let folder = match Folder::open_beneath(root, &entry.folder) {
            Ok(folder) => folder,
            Err(error) => {
                messages.push(format!(
                    "{} is left from an interrupted delete: {error}",
                    hidden_path.display()
                ));
                continue;
            }
        };
        match folder.stat(OsStr::new(&entry.hidden)) {
            Err(error) if error.kind() == io::ErrorKind::NotFound => continue,
            Err(error) => messages.push(format!("cannot stat {}: {error}", hidden_path.display())),
            Ok(stat) if !is_regular(&stat) || file_id(&stat) != (entry.dev, entry.ino) => messages
                .push(format!(
                    "{} is not the file the interrupted delete hid; left alone",
                    hidden_path.display()
                )),
            Ok(_) => match folder
                .rename_noreplace(OsStr::new(&entry.hidden), OsStr::new(&entry.original))
            {
                Ok(()) => messages.push(format!(
                    "restored {} from an interrupted delete",
                    entry.folder.join(&entry.original).display()
                )),
                Err(error) => messages.push(format!(
                    "{} is left from an interrupted delete and cannot go back to {} ({error})",
                    hidden_path.display(),
                    entry.original
                )),
            },
        }
    }
    if let Err(error) = fs::remove_file(path) {
        messages.push(format!("cannot remove {}: {error}", path.display()));
    }
    messages
}

#[cfg(test)]
mod tests {
    use super::*;

    fn scratch(name: &str) -> PathBuf {
        let dir = std::env::temp_dir().join(format!("hsm-deletion-{name}-{}", std::process::id()));
        let _ = fs::remove_dir_all(&dir);
        fs::create_dir_all(&dir).unwrap();
        dir
    }

    fn deleter(root: &Path) -> Deleter {
        let policy = Policy {
            deletion_roots: vec![root.to_path_buf()],
            ..Policy::default()
        };
        Deleter::new(policy, root, "/proc", root.join(JOURNAL_FILE))
    }

    #[test]
    fn hidden_names_avoid_every_pattern_and_never_replace_a_file() {
        let dir = scratch("hide");
        let mut deleter = deleter(&dir);
        let file = dir.join("app.log");
        fs::write(&file, b"x\n").unwrap();
        let id = {
            let metadata = fs::metadata(&file).unwrap();
            (metadata.dev(), metadata.ino())
        };
        let folder = Folder::open_beneath(&dir, &dir).unwrap();
        let star_log = vec![Pattern::new(&format!("{}/*.log", dir.display())).unwrap()];
        let hidden = deleter
            .hide(&folder, "app.log", id, &star_log)
            .unwrap()
            .expect("a hidden name");
        assert_eq!(hidden, ".app.log.hsm-deleting");
        assert!(!file.exists());
        assert!(!matched_by_any(&dir.join(&hidden), &star_log));
        // Journaled before the rename.
        let journal: Vec<JournalEntry> =
            serde_json::from_slice(&fs::read(dir.join(JOURNAL_FILE)).unwrap()).unwrap();
        assert_eq!(journal.len(), 1);
        assert_eq!((journal[0].dev, journal[0].ino), id);
        folder
            .rename_noreplace(OsStr::new(&hidden), OsStr::new("app.log"))
            .unwrap();
        deleter.journal.remove(&dir, &hidden).unwrap();
        assert!(!dir.join(JOURNAL_FILE).exists());
        // A pattern that matches every name: no hidden name is safe, nothing is renamed.
        let everything = vec![Pattern::new(&format!("{}/*", dir.display())).unwrap()];
        assert_eq!(
            deleter.hide(&folder, "app.log", id, &everything).unwrap(),
            None
        );
        assert!(file.exists());
        // An existing hidden name is never replaced.
        fs::write(dir.join(".app.log.hsm-deleting"), b"other\n").unwrap();
        let hidden = deleter
            .hide(&folder, "app.log", id, &star_log)
            .unwrap()
            .expect("a hidden name");
        assert_eq!(hidden, ".app.log.hsm-deleting-1");
        assert_eq!(
            fs::read(dir.join(".app.log.hsm-deleting")).unwrap(),
            b"other\n"
        );
        fs::remove_dir_all(&dir).unwrap();
    }

    #[test]
    fn the_journal_puts_back_what_an_interrupted_delete_hid_and_nothing_else() {
        let dir = scratch("journal");
        let app = dir.join("app");
        fs::create_dir_all(&app).unwrap();
        let policy = Policy {
            deletion_roots: vec![dir.clone()],
            ..Policy::default()
        };
        let entry = |hidden: &str, original: &str, path: &Path| {
            let metadata = fs::symlink_metadata(path).unwrap();
            JournalEntry {
                folder: app.clone(),
                hidden: hidden.into(),
                original: original.into(),
                dev: metadata.dev(),
                ino: metadata.ino(),
            }
        };
        // Hidden and journaled: goes back.
        fs::write(app.join(".a.log.hsm-deleting"), b"a\n").unwrap();
        let a = entry(
            ".a.log.hsm-deleting",
            "a.log",
            &app.join(".a.log.hsm-deleting"),
        );
        // Journaled, but another file has the hidden name now: left alone.
        fs::write(app.join(".b.log.hsm-deleting"), b"b\n").unwrap();
        let mut b = entry(
            ".b.log.hsm-deleting",
            "b.log",
            &app.join(".b.log.hsm-deleting"),
        );
        b.ino += 1_000_000;
        // A name a source matches but no journal mentions: not touched.
        fs::write(app.join(".c.log.hsm-deleting"), b"c\n").unwrap();
        // Journaled in a folder outside the deletion roots: not touched.
        let outside = JournalEntry {
            folder: PathBuf::from("/etc"),
            ..a.clone()
        };
        let journal = dir.join(JOURNAL_FILE);
        fs::write(&journal, serde_json::to_vec(&vec![a, b, outside]).unwrap()).unwrap();
        let messages = restore_from_journal(&journal, &policy);
        assert!(app.join("a.log").exists(), "{messages:?}");
        assert!(app.join(".b.log.hsm-deleting").exists());
        assert!(!app.join("b.log").exists());
        assert!(app.join(".c.log.hsm-deleting").exists());
        assert!(!journal.exists());
        assert_eq!(messages.len(), 3, "{messages:?}");
        // A folder swapped for a link since: left alone.
        let elsewhere = dir.join("elsewhere");
        fs::create_dir_all(&elsewhere).unwrap();
        fs::write(elsewhere.join(".d.log.hsm-deleting"), b"d\n").unwrap();
        let d = JournalEntry {
            folder: dir.join("linked"),
            ..entry(
                ".d.log.hsm-deleting",
                "d.log",
                &elsewhere.join(".d.log.hsm-deleting"),
            )
        };
        std::os::unix::fs::symlink(&elsewhere, dir.join("linked")).unwrap();
        fs::write(&journal, serde_json::to_vec(&vec![d]).unwrap()).unwrap();
        let messages = restore_from_journal(&journal, &policy);
        assert!(!elsewhere.join("d.log").exists(), "{messages:?}");
        fs::remove_dir_all(&dir).unwrap();
    }
}
