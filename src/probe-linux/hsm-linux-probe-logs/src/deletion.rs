//! The deletion rule (ADR-0026 points 11 and 12): the agent deletes a log file, Vector never does,
//! and only when every condition holds:
//!
//! 1. Vector's read position for the file's fingerprint exists in exactly one source, the file's
//!    own, and equals the file's size;
//! 2. no other file the sources follow has the same fingerprint;
//! 3. the file was last changed longer ago than the source's retention;
//! 4. no process holds the file open for writing ([`crate::writers`]);
//! 5. every sink the source reaches is the files sink of point 7, written by the agent
//!    ([`crate::topology`]);
//! 6. no line of the file is as long as the source's `max_line_bytes`.
//!
//! The delete itself is made safe against a writer that opens the file meanwhile: the file is
//! renamed to a hidden name in the same folder that no source's patterns match (a writer opening
//! the old path afterwards creates a new file), the writers are scanned again and the device,
//! inode, size and change time compared, and only then is it unlinked — or renamed back.
//!
//! Fail closed everywhere: a source without a policy, a doubt of the survey (a folder or a
//! checkpoint file that could not be read), a symbolic or hard link, a file outside the
//! conventional root without the source's switch, a failed writer scan — each keeps files, and
//! says why.

use std::collections::HashMap;
use std::ffi::CString;
use std::fs::{self, OpenOptions};
use std::io;
use std::os::unix::ffi::OsStrExt;
use std::os::unix::fs::{MetadataExt, OpenOptionsExt};
use std::path::{Path, PathBuf};
use std::time::{Duration, SystemTime};

use glob::{MatchOptions, Pattern};
use serde::{Deserialize, Serialize};

use crate::files::{has_line_of_at_least, Survey, SurveyedFile};
use crate::fingerprint::Fingerprint;
use crate::topology::FileSource;
use crate::writers::{self, FileId};

/// The conventional root of log files: an application writes its logs under
/// `/var/log/hsm/<application>/`. Outside it the agent deletes nothing unless the source says so.
pub const CONVENTIONAL_ROOT: &str = "/var/log/hsm";

pub use crate::host_config::SourcePolicy;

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

/// The deletion rule over one survey.
pub struct Deleter {
    /// [`CONVENTIONAL_ROOT`]; tests point it elsewhere.
    pub root: PathBuf,
    /// `/proc`.
    pub proc_root: PathBuf,
    /// Line scans already done: (file, size, modification time, ctime, limit) -> has a too long
    /// line.
    scans: HashMap<ScanKey, bool>,
}

type ScanKey = (FileId, u64, SystemTime, (i64, i64), u64);

struct Candidate<'s> {
    file: &'s SurveyedFile,
    hidden: PathBuf,
    /// The ctime the rename itself left (a rename moves ctime on Linux): the re-check before the
    /// unlink must find it unchanged.
    renamed_changed: (i64, i64),
}

impl Deleter {
    pub fn new(root: impl Into<PathBuf>, proc_root: impl Into<PathBuf>) -> Self {
        Self {
            root: root.into(),
            proc_root: proc_root.into(),
            scans: HashMap::new(),
        }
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
        let first = match writers::scan(&self.proc_root) {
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
            // Nothing changed since the survey, ctime included: the conditions above were
            // decided on what the survey saw.
            match unchanged_since_survey(&file.path, file) {
                Ok(true) => {}
                Ok(false) => {
                    report.kept.push((
                        file.source.clone(),
                        file.path.clone(),
                        Kept::ChangedDuringDelete,
                    ));
                    continue;
                }
                Err(message) => {
                    report.kept.push((
                        file.source.clone(),
                        file.path.clone(),
                        Kept::Error { message },
                    ));
                    continue;
                }
            }
            match hide(&file.path, &patterns) {
                Ok(Some(hidden)) => match renamed_ctime(&hidden, file) {
                    Ok(renamed_changed) => renamed.push(Candidate {
                        file,
                        hidden,
                        renamed_changed,
                    }),
                    Err(message) => {
                        let back = restore(&hidden, &file.path);
                        report.kept.push((
                            file.source.clone(),
                            file.path.clone(),
                            Kept::Error {
                                message: format!("{message}{back}"),
                            },
                        ));
                    }
                },
                Ok(None) => report.kept.push((
                    file.source.clone(),
                    file.path.clone(),
                    Kept::NoSafeHiddenName,
                )),
                Err(error) => report.kept.push((
                    file.source.clone(),
                    file.path.clone(),
                    Kept::Error {
                        message: format!("cannot rename {}: {error}", file.path.display()),
                    },
                )),
            }
        }
        if renamed.is_empty() {
            return report;
        }
        if let Some(hook) = after_rename {
            for candidate in &renamed {
                hook(&candidate.file.path, &candidate.hidden);
            }
        }
        let second = writers::scan(&self.proc_root);
        for candidate in renamed {
            let file = candidate.file;
            let unchanged = match &second {
                Ok(scan) => same_file(&candidate.hidden, file, candidate.renamed_changed)
                    .map(|same| same && !scan.holds(file.id)),
                Err(error) => Err(error.clone()),
            };
            match unchanged {
                Ok(true) => match fs::remove_file(&candidate.hidden) {
                    Ok(()) => report
                        .deleted
                        .push((file.source.clone(), file.path.clone())),
                    Err(error) => {
                        let back = restore(&candidate.hidden, &file.path);
                        report.kept.push((
                            file.source.clone(),
                            file.path.clone(),
                            Kept::Error {
                                message: format!(
                                    "cannot unlink {}: {error}{back}",
                                    candidate.hidden.display()
                                ),
                            },
                        ));
                    }
                },
                Ok(false) | Err(_) => {
                    let back = restore(&candidate.hidden, &file.path);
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
        if !policy.delete_outside_root && !under(&file.path, &self.root) {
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
        // Condition 3. A change time in the future is not old.
        let retention = Duration::from_secs(policy.retention_secs);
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
            .custom_flags(libc::O_NOFOLLOW)
            .open(&file.path)
            .map_err(|error| Kept::Error {
                message: format!("cannot open {}: {error}", file.path.display()),
            })?;
        let metadata = handle.metadata().map_err(|error| Kept::Error {
            message: format!("cannot stat {}: {error}", file.path.display()),
        })?;
        if (metadata.dev(), metadata.ino()) != file.id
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

/// `true` when `path`'s folder, with every link resolved, is `root` or under it.
fn under(path: &Path, root: &Path) -> bool {
    let (Some(parent), Ok(root)) = (path.parent(), fs::canonicalize(root)) else {
        return false;
    };
    fs::canonicalize(parent).is_ok_and(|parent| parent.starts_with(&root))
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

/// Rename `path` to a hidden name in its folder that no pattern matches and that does not exist.
/// `Ok(None)` when every name tried matches a pattern.
fn hide(path: &Path, patterns: &[Pattern]) -> io::Result<Option<PathBuf>> {
    let (Some(folder), Some(name)) = (path.parent(), path.file_name()) else {
        return Err(io::Error::new(io::ErrorKind::InvalidInput, "no file name"));
    };
    let name = name.to_string_lossy();
    for attempt in 0..8u32 {
        let hidden = folder.join(match attempt {
            0 => format!(".{name}.hsm-deleting"),
            n => format!(".{name}.hsm-deleting-{n}"),
        });
        if matched_by_any(&hidden, patterns) {
            continue;
        }
        match rename_noreplace(path, &hidden) {
            Ok(()) => return Ok(Some(hidden)),
            Err(error) if error.kind() == io::ErrorKind::AlreadyExists => continue,
            Err(error) => return Err(error),
        }
    }
    Ok(None)
}

/// Put a hidden file back under its name. Returns "" on success, or what went wrong, for the
/// report (the file then stays under its hidden name, kept, not lost).
fn restore(hidden: &Path, original: &Path) -> String {
    match rename_noreplace(hidden, original) {
        Ok(()) => String::new(),
        Err(error) => format!(
            "; could not rename it back ({error}), it is kept as {}",
            hidden.display()
        ),
    }
}

/// Put back files a helper that was killed in the middle of a delete left under a hidden name
/// (between the rename and the unlink or the rename back). Run at start, before any pass. Returns
/// what it did and what it could not, for the log.
pub fn restore_hidden(sources: &[FileSource]) -> Vec<String> {
    let mut messages = Vec::new();
    let mut folders: Vec<String> = sources
        .iter()
        .flat_map(|source| source.include.iter())
        .filter_map(|pattern| {
            pattern
                .rsplit_once('/')
                .map(|(folder, _)| folder.to_string())
        })
        .collect();
    folders.sort();
    folders.dedup();
    for folder in folders {
        let Ok(paths) = glob::glob(&format!("{folder}/.*.hsm-deleting*")) else {
            continue;
        };
        for hidden in paths.flatten() {
            let Some(name) = hidden
                .file_name()
                .map(|name| name.to_string_lossy().into_owned())
            else {
                continue;
            };
            let Some(original) = original_name(&name) else {
                continue;
            };
            let original = hidden.with_file_name(original);
            match rename_noreplace(&hidden, &original) {
                Ok(()) => messages.push(format!(
                    "restored {} from an interrupted delete",
                    original.display()
                )),
                Err(error) => messages.push(format!(
                    "{} is left from an interrupted delete and cannot go back to {} ({error})",
                    hidden.display(),
                    original.display()
                )),
            }
        }
    }
    messages
}

/// `.app.log.hsm-deleting` or `.app.log.hsm-deleting-3` -> `app.log`.
fn original_name(hidden: &str) -> Option<&str> {
    let rest = hidden.strip_prefix('.')?;
    let at = rest.rfind(".hsm-deleting")?;
    let suffix = &rest[at + ".hsm-deleting".len()..];
    let numbered = suffix
        .strip_prefix('-')
        .is_some_and(|n| !n.is_empty() && n.bytes().all(|b| b.is_ascii_digit()));
    (suffix.is_empty() || numbered)
        .then_some(&rest[..at])
        .filter(|name| !name.is_empty())
}

/// The path is still the surveyed file, unchanged: the same device and inode, size,
/// modification time and ctime.
fn unchanged_since_survey(path: &Path, file: &SurveyedFile) -> Result<bool, String> {
    let metadata = fs::symlink_metadata(path)
        .map_err(|error| format!("cannot stat {}: {error}", path.display()))?;
    Ok(metadata.is_file()
        && (metadata.dev(), metadata.ino()) == file.id
        && metadata.size() == file.size
        && metadata.modified().ok() == Some(file.modified)
        && (metadata.ctime(), metadata.ctime_nsec()) == file.changed)
}

/// The ctime of the file under its hidden name, right after the rename (which set it).
fn renamed_ctime(hidden: &Path, file: &SurveyedFile) -> Result<(i64, i64), String> {
    let metadata = fs::symlink_metadata(hidden)
        .map_err(|error| format!("cannot stat {}: {error}", hidden.display()))?;
    if (metadata.dev(), metadata.ino()) != file.id {
        return Err(format!(
            "{} is not the file that was checked",
            hidden.display()
        ));
    }
    Ok((metadata.ctime(), metadata.ctime_nsec()))
}

/// The hidden name is still the surveyed file: the same device and inode, size and modification
/// time, and the ctime the rename left. A change that lands in the same tick of the kernel's
/// timestamp clock as the rename (a few milliseconds on a kernel with coarse timestamps) cannot
/// be told from it by ctime; size, modification time and the writer scan still apply.
fn same_file(
    hidden: &Path,
    file: &SurveyedFile,
    renamed_changed: (i64, i64),
) -> Result<bool, String> {
    let metadata = fs::symlink_metadata(hidden)
        .map_err(|error| format!("cannot stat {}: {error}", hidden.display()))?;
    Ok(metadata.is_file()
        && (metadata.dev(), metadata.ino()) == file.id
        && metadata.size() == file.size
        && metadata.modified().ok() == Some(file.modified)
        && (metadata.ctime(), metadata.ctime_nsec()) == renamed_changed)
}

/// `renameat2(RENAME_NOREPLACE)`: never replaces an existing name.
fn rename_noreplace(from: &Path, to: &Path) -> io::Result<()> {
    let from = CString::new(from.as_os_str().as_bytes())
        .map_err(|_| io::Error::new(io::ErrorKind::InvalidInput, "NUL in path"))?;
    let to = CString::new(to.as_os_str().as_bytes())
        .map_err(|_| io::Error::new(io::ErrorKind::InvalidInput, "NUL in path"))?;
    // SAFETY: both arguments are valid NUL-terminated strings that outlive the call.
    let result = unsafe {
        libc::renameat2(
            libc::AT_FDCWD,
            from.as_ptr(),
            libc::AT_FDCWD,
            to.as_ptr(),
            libc::RENAME_NOREPLACE,
        )
    };
    if result == 0 {
        Ok(())
    } else {
        Err(io::Error::last_os_error())
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn hidden_names_avoid_every_pattern() {
        let dir = std::env::temp_dir().join(format!("hsm-hide-{}", std::process::id()));
        fs::create_dir_all(&dir).unwrap();
        let file = dir.join("app.log");
        fs::write(&file, b"x\n").unwrap();
        let star_log = vec![Pattern::new(&format!("{}/*.log", dir.display())).unwrap()];
        let hidden = hide(&file, &star_log).unwrap().expect("a hidden name");
        assert!(!file.exists());
        assert!(hidden
            .file_name()
            .unwrap()
            .to_string_lossy()
            .starts_with(".app.log.hsm-deleting"));
        assert!(!matched_by_any(&hidden, &star_log));
        assert_eq!(restore(&hidden, &file), "");
        assert!(file.exists());
        // A pattern that matches every name: no hidden name is safe, nothing is renamed.
        let everything = vec![Pattern::new(&format!("{}/*", dir.display())).unwrap()];
        assert_eq!(hide(&file, &everything).unwrap(), None);
        assert!(file.exists());
        // An existing hidden name is never replaced.
        fs::write(dir.join(".app.log.hsm-deleting"), b"other\n").unwrap();
        let hidden = hide(&file, &star_log).unwrap().expect("a hidden name");
        assert_eq!(hidden, dir.join(".app.log.hsm-deleting-1"));
        assert_eq!(
            fs::read(dir.join(".app.log.hsm-deleting")).unwrap(),
            b"other\n"
        );
        fs::remove_dir_all(&dir).unwrap();
    }

    #[test]
    fn hidden_names_map_back_to_their_originals() {
        assert_eq!(original_name(".app.log.hsm-deleting"), Some("app.log"));
        assert_eq!(original_name(".app.log.hsm-deleting-3"), Some("app.log"));
        assert_eq!(original_name(".app.log.hsm-deleting-x"), None);
        assert_eq!(original_name("app.log.hsm-deleting"), None);
        assert_eq!(original_name("..hsm-deleting"), None);
    }

    #[test]
    fn rename_back_never_replaces_a_new_file() {
        let dir = std::env::temp_dir().join(format!("hsm-restore-{}", std::process::id()));
        fs::create_dir_all(&dir).unwrap();
        let (file, hidden) = (dir.join("a.log"), dir.join(".a.log.hsm-deleting"));
        fs::write(&hidden, b"old\n").unwrap();
        fs::write(&file, b"new\n").unwrap();
        let message = restore(&hidden, &file);
        assert!(message.contains("kept as"), "{message}");
        assert_eq!(fs::read(&file).unwrap(), b"new\n");
        assert_eq!(fs::read(&hidden).unwrap(), b"old\n");
        fs::remove_dir_all(&dir).unwrap();
    }
}
