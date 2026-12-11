//! The deletion rule on Linux (ADR-0026 points 11 and 12, amended 2026-12-07): the agent deletes
//! a log file, Vector never does, by the delivery-bound retention ([`crate::rule`]). A delivered
//! file goes when every condition holds:
//!
//! 1. Vector's read position for the file's fingerprint exists in exactly one source, the file's
//!    own, and equals the file's size;
//! 2. no other file the sources follow has the same fingerprint;
//! 3. the file was last modified (mtime, not ctime) longer ago than the quiet period (the
//!    policy's `minRetentionSecs`);
//! 4. no process holds the file open for writing ([`crate::writers`]);
//! 5. every sink the source reaches is the files sink of point 7, written by the agent
//!    ([`crate::topology`]);
//! 6. no line of the file is as long as the source's `max_line_bytes`.
//!
//! A file that is not delivered (1, 2, 5 or 6 fails) goes once it has not changed for longer than
//! its source's retention, unless the policy says `deleteUndelivered: false`; it is reported in
//! [`PassReport::expired`] with why it was not delivered. Condition 4 and everything below hold
//! for both.
//!
//! Only under a deletion root of the host's policy (`crate::policy`, default `/var/log/hsm`), and
//! outside `/var/log/hsm` only when the source also says `deleteOutsideRoot`.
//!
//! The delete itself is made safe against a writer that opens the file meanwhile and against a
//! folder swapped for a link: the folder is opened beneath its deletion root without following
//! any link (`crate::folder`), and every step names the file relative to that descriptor. The file
//! is renamed to a hidden name in the same folder (a writer opening the old path afterwards
//! creates a new file): one no source's patterns match when there is a free one, otherwise the
//! first free one that only the file's own sources find (a pattern whose last part is a bare `*`
//! matches them all; Vector knows a file by its fingerprint, not its name, so it does not read
//! the renamed file again; but it keeps read positions per source, so a name another source finds
//! is never used: ADR-0026 point 12, owner decision 2026-12-07). The writers are then scanned
//! again and the
//! device, inode, size and change time compared, and only then is it unlinked — or renamed back.
//! Each hidden name is written to a journal in the state folder before the rename and taken out
//! after the unlink or the rename back. The deleter loads the journal when it is made, and every
//! pass first puts back what the journal still names (a helper killed in between, a rename back
//! that failed), before it deletes anything; an entry leaves the journal only once its file is
//! back, gone, or no longer the file that was hidden. A file whose name was taken meanwhile goes
//! back under a free name its sources read (`<stem>.restored-<n><ext>`), so Vector ships what it
//! had not read; without such a name it stays hidden and journaled, reported against its source
//! every pass. A journal that cannot be read is never written over: nothing is deleted until it
//! can be.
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
use crate::folder::Folder;
use crate::policy::Policy;
use crate::topology::FileSource;
use crate::writers::{self, FileId};

pub use crate::host_config::SourcePolicy;
pub use crate::policy::CONVENTIONAL_ROOT;

/// The journal of hidden names, in the helper's state folder.
pub const JOURNAL_FILE: &str = "deleting.json";

pub use crate::rule::{ExpiredFile, Kept, PassReport, Verdict};

/// How many free names [`readable_names`] offers for a file whose name is taken.
const PUT_BACK_NAMES: u32 = 99;

/// A test seam: called after the candidates were renamed to their hidden names and before the
/// second writer scan (original path, hidden path).
pub type AfterRename<'a> = &'a mut dyn FnMut(&Path, &Path);

/// What a pass would decide now, from [`Deleter::explain`].
#[derive(Debug)]
pub struct Explanation<'s> {
    /// Every surveyed file, in the survey's order: `Ok` when a pass would delete it (and why),
    /// `Err` why it would keep it. When [`Explanation::restores`] is above 0 the next pass
    /// deletes none of them: these are what the pass after it would decide on this survey.
    pub files: Vec<(&'s SurveyedFile, Result<Verdict, Kept>)>,
    /// What keeps every file of the pass, or every file the rule let go (the writer scan).
    pub doubts: Vec<String>,
    /// What the journal names, and what the next pass would do with each: it first puts them
    /// back, and one that moved any deletes nothing.
    pub journal: Vec<(JournalEntry, String)>,
    /// How many journaled files the next pass would move out of their hidden names: above 0,
    /// that pass deletes nothing (its survey did not see them).
    pub restores: usize,
    /// Why the journal cannot be read (nothing is deleted meanwhile).
    pub journal_problem: Option<String>,
    /// The files a pass would delete under a hidden name some pattern matches (no free hidden name
    /// avoids every pattern): the file, that hidden name and the pattern.
    pub matched_hidden_names: Vec<(&'s SurveyedFile, String, String)>,
}

/// One hidden name between the rename and the unlink or the rename back.
#[derive(Clone, Debug, PartialEq, Eq, Serialize, Deserialize)]
pub struct JournalEntry {
    pub folder: PathBuf,
    pub hidden: String,
    pub original: String,
    pub dev: u64,
    pub ino: u64,
    /// The source the file was deleted for (absent in journals written before it was kept).
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub source: Option<String>,
}

/// The journal file, rewritten (atomically, flushed) on every change. Loaded when the deleter is
/// made, so a change never writes over entries of an earlier run.
#[derive(Debug)]
struct Journal {
    path: PathBuf,
    entries: Vec<JournalEntry>,
    /// Why the file could not be loaded: while set, nothing is hidden (it would be written over).
    unreadable: Option<String>,
}

impl Journal {
    fn load(path: PathBuf) -> Self {
        let mut journal = Journal {
            path,
            entries: Vec::new(),
            unreadable: Some(String::new()),
        };
        journal.reload_if_unreadable();
        journal
    }

    /// Load the file again if it could not be loaded before; the entries in memory are the
    /// journal once it was. Returns why it still cannot be.
    fn reload_if_unreadable(&mut self) -> Option<&str> {
        if self.unreadable.is_some() {
            self.unreadable = match fs::read(&self.path) {
                Ok(bytes) => match serde_json::from_slice(&bytes) {
                    Ok(entries) => {
                        self.entries = entries;
                        None
                    }
                    Err(error) => Some(format!("{} does not parse: {error}", self.path.display())),
                },
                Err(error) if error.kind() == io::ErrorKind::NotFound => {
                    self.entries.clear();
                    None
                }
                Err(error) => Some(format!("cannot read {}: {error}", self.path.display())),
            };
        }
        self.unreadable.as_deref()
    }

    /// Durable before it returns: the file and its folder are synced (`write_private`), and so is
    /// the folder after the file is removed.
    fn save(&self) -> io::Result<()> {
        if self.entries.is_empty() {
            match fs::remove_file(&self.path) {
                Err(error) if error.kind() == io::ErrorKind::NotFound => return Ok(()),
                Err(error) => return Err(error),
                Ok(()) => {}
            }
            return match self.path.parent() {
                Some(folder) => fs::File::open(folder)?.sync_all(),
                None => Ok(()),
            };
        }
        let text = serde_json::to_vec_pretty(&self.entries).map_err(io::Error::other)?;
        crate::secrets::write_private(&self.path, &text)
    }

    fn add(&mut self, entry: JournalEntry) -> io::Result<()> {
        if let Some(why) = &self.unreadable {
            return Err(io::Error::other(why.clone()));
        }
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
    /// The host's policy: deletion roots, the quiet period and `deleteUndelivered`. The helper
    /// replaces it every pass.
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
    /// Why each file the journal names could not be put back the last time it was tried, by
    /// (folder, hidden name).
    why_hidden: HashMap<(PathBuf, String), String>,
    /// What this pass put back, for [`PassReport::notes`].
    notes: Vec<String>,
    /// Syncs a log folder after a rename or an unlink in it, before the journal forgets the file:
    /// [`Folder::sync`]; tests make it fail.
    sync: fn(&Folder) -> io::Result<()>,
    /// Line scans already done: (file, size, modification time, ctime, limit) -> has a too long
    /// line.
    scans: HashMap<ScanKey, bool>,
}

/// What putting a hidden file back came to.
enum Back {
    /// Under this name in its folder.
    To(String),
    /// Its hidden name is gone (unlinked before the journal was rewritten, or by someone else).
    Missing,
    /// Its hidden name is another file now; that one is left alone.
    NotTheFile,
    /// It stays hidden, for this reason.
    Failed(String),
    /// Renamed out of its hidden name, but the folder could not be synced, so a power loss could
    /// undo the rename: it stays journaled, for this reason, like [`Back::Failed`].
    Unsynced(String),
}

impl Back {
    /// Moved out of its hidden name, durably or not: the pass's survey did not see it, so the
    /// pass deletes nothing.
    fn moved(&self) -> bool {
        matches!(self, Back::To(_) | Back::Unsynced(_))
    }

    /// What a pass would do with the entry, for `--explain`.
    fn describe(&self, entry: &JournalEntry) -> String {
        match self {
            Back::To(name) if *name == entry.original => format!("puts it back as {name}"),
            Back::To(name) => format!("puts it back as {name} (a new file has its name)"),
            Back::Unsynced(why) => format!("puts it back, but {why}"),
            Back::Missing => "its hidden name is gone: it leaves the journal".into(),
            Back::NotTheFile => {
                "its hidden name is another file now: left alone, it leaves the journal".into()
            }
            Back::Failed(why) => format!("cannot put it back ({why}): it stays hidden"),
        }
    }
}

/// A `renameat2(RENAME_NOREPLACE)` in a folder: [`Folder::rename_noreplace`], or [`dry_rename`].
type Rename = fn(&Folder, &OsStr, &OsStr) -> io::Result<()>;

/// What [`Folder::rename_noreplace`] would answer, without renaming: `AlreadyExists` when the
/// target name exists.
fn dry_rename(folder: &Folder, _from: &OsStr, to: &OsStr) -> io::Result<()> {
    match folder.stat(to) {
        Ok(_) => Err(io::Error::from(io::ErrorKind::AlreadyExists)),
        Err(error) if error.kind() == io::ErrorKind::NotFound => Ok(()),
        Err(error) => Err(error),
    }
}

/// No folder sync, for [`dry_rename`].
fn no_sync(_: &Folder) -> io::Result<()> {
    Ok(())
}

type ScanKey = (FileId, u64, SystemTime, (i64, i64), u64);

struct Candidate<'s> {
    file: &'s SurveyedFile,
    /// Why it may go: delivered, or undelivered past its retention.
    verdict: Verdict,
    folder: Folder,
    name: String,
    hidden: String,
    /// The ctime the rename itself left (a rename moves ctime on Linux): the re-check before the
    /// unlink must find it unchanged.
    renamed_changed: (i64, i64),
}

impl Candidate<'_> {
    fn entry(&self) -> JournalEntry {
        JournalEntry {
            folder: self.folder.path.clone(),
            hidden: self.hidden.clone(),
            original: self.name.clone(),
            dev: self.file.id.0,
            ino: self.file.id.1,
            source: Some(self.file.source.clone()),
        }
    }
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
    /// `journal` is the journal file (`/var/lib/hsm-vector/deleting.json`), loaded now: what it
    /// names is put back by the first [`Deleter::run`], whatever the policy is meanwhile.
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
            journal: Journal::load(journal.into()),
            why_hidden: HashMap::new(),
            notes: Vec::new(),
            sync: Folder::sync,
            scans: HashMap::new(),
        }
    }

    /// Why the journal cannot be loaded (nothing is deleted meanwhile), if it cannot.
    pub fn journal_problem(&self) -> Option<&str> {
        self.journal.unreadable.as_deref()
    }

    /// How many files the journal names: hidden by a delete that did not finish.
    pub fn hidden_files(&self) -> usize {
        self.journal.entries.len()
    }

    /// May a file at `path` be deleted, for a source that does or does not allow deleting
    /// outside the conventional root?
    fn may_delete(&self, path: &Path, delete_outside_root: bool) -> bool {
        self.policy
            .may_delete(path, delete_outside_root, &self.conventional_root)
    }

    /// Put back what the journal names, then, when nothing was put back (the survey did not see
    /// it), apply the rule to every surveyed file and delete those that pass.
    pub fn run(
        &mut self,
        sources: &[FileSource],
        policies: &[SourcePolicy],
        survey: &Survey,
        now: SystemTime,
        after_rename: Option<AfterRename<'_>>,
    ) -> PassReport {
        let mut report = PassReport::default();
        if self.journal_unreadable(&mut report, survey) {
            return report;
        }
        let restored = self.recover(sources);
        if restored == 0 {
            self.delete(&mut report, sources, policies, survey, now, after_rename);
        } else {
            report.doubts.push(format!(
                "put back {restored} file(s) a delete had hidden; the next pass decides on them"
            ));
        }
        self.report_hidden(&mut report, sources);
        report.notes.append(&mut self.notes);
        report
    }

    /// What [`Deleter::run`] would decide for every surveyed file now, changing nothing: the same
    /// decisions as a pass ([`Deleter::decide`] and [`Deleter::prepare`]: the rule, the line
    /// check, the writer scan, the folder opened beneath its deletion root, the file compared with
    /// the survey, a free hidden name, [`chosen_hidden_name`]), stopping where a pass would write the
    /// journal and rename. The journal is read, never put back or written (`hsm-linux-probe-logs
    /// --explain`): what [`Deleter::recover`] would do with each entry comes from the same
    /// [`put_back`] with renames that only look ([`dry_rename`]), and when it would move any, the
    /// next pass deletes nothing ([`Explanation::restores`]), as [`Deleter::run`] does.
    pub fn explain<'s>(
        &mut self,
        sources: &[FileSource],
        policies: &[SourcePolicy],
        survey: &'s Survey,
        now: SystemTime,
    ) -> Explanation<'s> {
        let mut report = PassReport::default();
        let mut deletable = Vec::new();
        let mut journal = Vec::new();
        let mut restores = 0;
        let mut matched_hidden_names = Vec::new();
        if !self.journal_unreadable(&mut report, survey) {
            // What `recover` would do, with renames that only look.
            for entry in &self.journal.entries {
                let back = self.put_back_entry(entry, sources, dry_rename, no_sync);
                if back.moved() {
                    restores += 1;
                }
                journal.push((entry.clone(), back.describe(entry)));
            }
            let guards = hidden_name_guards(sources);
            for (file, verdict) in self.decide(&mut report, sources, policies, survey, now) {
                let chosen =
                    self.prepare(file).and_then(|(folder, name)| {
                        match chosen_hidden_name(&folder, &name, &guards) {
                            Ok(Some(chosen)) => Ok(chosen),
                            Ok(None) => Err(no_hidden_name(&folder, &name, file, &guards)),
                            Err(error) => Err(cannot_rename(file, &error)),
                        }
                    });
                match chosen {
                    Ok((hidden, pattern)) => {
                        if let Some(pattern) = pattern {
                            matched_hidden_names.push((file, hidden, pattern));
                        }
                        deletable.push((file, verdict));
                    }
                    Err(kept) => report
                        .kept
                        .push((file.source.clone(), file.path.clone(), kept)),
                }
            }
        }
        let mut files = Vec::with_capacity(survey.files.len());
        for file in &survey.files {
            let outcome = match deletable
                .iter()
                .find(|(ready, _)| std::ptr::eq(*ready, file))
            {
                Some((_, verdict)) => Ok(verdict.clone()),
                None => Err(report
                    .kept
                    .iter()
                    .find(|(source, path, _)| source == &file.source && path == &file.path)
                    .map_or(
                        Kept::Error {
                            message: "no decision (a bug of --explain)".into(),
                        },
                        |(_, _, kept)| kept.clone(),
                    )),
            };
            files.push((file, outcome));
        }
        Explanation {
            files,
            doubts: report.doubts,
            journal,
            restores,
            journal_problem: self.journal.unreadable.clone(),
            matched_hidden_names,
        }
    }

    /// A journal that cannot be read keeps every file (it is never written over): `true` when
    /// that is so, with the reason in `report`.
    fn journal_unreadable(&mut self, report: &mut PassReport, survey: &Survey) -> bool {
        let Some(problem) = self.journal.reload_if_unreadable() else {
            return false;
        };
        let message = format!(
            "{problem}; nothing is deleted until it can be read (it is never written over)"
        );
        report.doubts.push(message.clone());
        for file in &survey.files {
            report.kept.push((
                file.source.clone(),
                file.path.clone(),
                Kept::Error {
                    message: message.clone(),
                },
            ));
        }
        true
    }

    /// Try to put back every file the journal names, under its folder's deletion root of the
    /// current policy. Returns how many went back.
    fn recover(&mut self, sources: &[FileSource]) -> usize {
        let mut restored = 0;
        for entry in self.journal.entries.clone() {
            let back = self.put_back_entry(&entry, sources, Folder::rename_noreplace, self.sync);
            if back.moved() {
                restored += 1;
            }
            // A failure stays in the journal and in `why_hidden`, for the report.
            let _ = self.settle(&entry, back, true);
        }
        restored
    }

    /// Put back the file `entry` names, in its folder opened beneath its deletion root of the
    /// current policy ([`put_back`] with `rename` and `sync`). [`Deleter::recover`] renames;
    /// [`Deleter::explain`] passes [`dry_rename`] and [`no_sync`] to learn what it would do.
    fn put_back_entry(
        &self,
        entry: &JournalEntry,
        sources: &[FileSource],
        rename: Rename,
        sync: fn(&Folder) -> io::Result<()>,
    ) -> Back {
        match self.policy.deletion_root_of(&entry.folder) {
            None => Back::Failed("its folder is outside the policy's deletion roots".into()),
            Some(root) => match Folder::open_beneath(root, &entry.folder) {
                Ok(folder) => put_back(&folder, entry, sources, rename, sync),
                Err(error) => Back::Failed(error),
            },
        }
    }

    /// Record what putting `entry` back came to: the entry leaves the journal unless it failed.
    /// `Err` says why the file is still hidden, or that the journal could not be rewritten.
    fn settle(
        &mut self,
        entry: &JournalEntry,
        back: Back,
        interrupted: bool,
    ) -> Result<(), String> {
        let key = (entry.folder.clone(), entry.hidden.clone());
        let hidden = entry.folder.join(&entry.hidden);
        let note = match back {
            Back::Failed(why) | Back::Unsynced(why) => {
                self.why_hidden.insert(key, why.clone());
                return Err(why);
            }
            Back::To(name) if name == entry.original => interrupted.then(|| {
                format!(
                    "put back {} from a delete that did not finish",
                    entry.folder.join(&name).display()
                )
            }),
            Back::To(name) => Some(format!(
                "put back {} as {name}: a new file has its name",
                entry.folder.join(&entry.original).display()
            )),
            Back::Missing => Some(format!(
                "{} is gone; it leaves the journal",
                hidden.display()
            )),
            Back::NotTheFile => Some(format!(
                "{} is not the file the delete hid; left alone, it leaves the journal",
                hidden.display()
            )),
        };
        self.why_hidden.remove(&key);
        self.notes.extend(note);
        self.journal
            .remove(&entry.folder, &entry.hidden)
            .map_err(|error| format!("cannot update {}: {error}", self.journal.path.display()))
    }

    /// Every file the journal still names is a problem of the pass and an error of its source
    /// (the one it was deleted for, or those that read its name), until it goes back.
    fn report_hidden(&mut self, report: &mut PassReport, sources: &[FileSource]) {
        let entries = &self.journal.entries;
        self.why_hidden.retain(|(folder, hidden), _| {
            entries
                .iter()
                .any(|entry| &entry.folder == folder && &entry.hidden == hidden)
        });
        for entry in entries {
            let original = entry.folder.join(&entry.original);
            let why = self
                .why_hidden
                .get(&(entry.folder.clone(), entry.hidden.clone()))
                .map_or("not tried yet", String::as_str);
            let message = format!(
                "{} is kept as {} by a delete that could not put it back ({why}); tried again every pass",
                original.display(),
                entry.folder.join(&entry.hidden).display()
            );
            report.hidden.push(message.clone());
            let ids: Vec<String> = match &entry.source {
                Some(id) => vec![id.clone()],
                None => reading_sources(&original, sources)
                    .into_iter()
                    .map(String::from)
                    .collect(),
            };
            for id in ids {
                let already = report.kept.iter().any(|(kept_id, path, kept)| {
                    kept_id == &id && path == &original && matches!(kept, Kept::Error { .. })
                });
                if !already {
                    report.kept.push((
                        id,
                        original.clone(),
                        Kept::Error {
                            message: message.clone(),
                        },
                    ));
                }
            }
        }
    }

    /// Apply the rule to every surveyed file and delete those that pass.
    fn delete(
        &mut self,
        report: &mut PassReport,
        sources: &[FileSource],
        policies: &[SourcePolicy],
        survey: &Survey,
        now: SystemTime,
        after_rename: Option<AfterRename<'_>>,
    ) {
        let guards = hidden_name_guards(sources);
        let mut renamed: Vec<Candidate<'_>> = Vec::new();
        for (file, verdict) in self.decide(report, sources, policies, survey, now) {
            match self.hide_checked(file, verdict, &guards, sources) {
                Ok(candidate) => renamed.push(candidate),
                Err(kept) => report
                    .kept
                    .push((file.source.clone(), file.path.clone(), kept)),
            }
        }
        if renamed.is_empty() {
            return;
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
        self.unlink_or_restore(report, renamed, second, sources, now);
    }

    /// Every decision of the rule that changes nothing, the same for a pass and for
    /// [`Deleter::explain`]: a survey doubt keeps every file; then conditions 1, 2, 3, 5 and 6
    /// (or the retention of an undelivered file), the link and root rules and the line check,
    /// file by file; then condition 4, one writer scan for all. Returns the files that may go and
    /// why; every other file is in `report.kept` with its reason.
    fn decide<'s>(
        &mut self,
        report: &mut PassReport,
        sources: &[FileSource],
        policies: &[SourcePolicy],
        survey: &'s Survey,
        now: SystemTime,
    ) -> Vec<(&'s SurveyedFile, Verdict)> {
        if !survey.doubts.is_empty() {
            report.doubts.clone_from(&survey.doubts);
            for file in &survey.files {
                report.kept.push((
                    file.source.clone(),
                    file.path.clone(),
                    Kept::SurveyIncomplete,
                ));
            }
            return Vec::new();
        }
        let by_id: HashMap<&str, &FileSource> = sources
            .iter()
            .map(|source| (source.id.as_str(), source))
            .collect();
        let policy_of: HashMap<&str, &SourcePolicy> = policies
            .iter()
            .map(|policy| (policy.id.as_str(), policy))
            .collect();

        let mut checked: Vec<(&SurveyedFile, Verdict)> = Vec::new();
        for file in &survey.files {
            let verdict = match (
                by_id.get(file.source.as_str()),
                policy_of.get(file.source.as_str()),
            ) {
                (Some(source), Some(policy)) => self.check(file, source, policy, survey, now),
                _ => Err(Kept::NoPolicy),
            };
            match verdict {
                Ok(verdict) => checked.push((file, verdict)),
                Err(kept) => report
                    .kept
                    .push((file.source.clone(), file.path.clone(), kept)),
            }
        }
        if checked.is_empty() {
            return checked;
        }

        // Condition 4.
        let first =
            match writers::scan_bounded(&self.proc_root, self.scan_timeout, &self.scan_running) {
                Ok(scan) => scan,
                Err(error) => {
                    report.doubts.push(format!("writer scan: {error}"));
                    let files: Vec<&SurveyedFile> = checked.iter().map(|(file, _)| *file).collect();
                    keep_all(report, &files, Kept::Error { message: error });
                    return Vec::new();
                }
            };
        checked.retain(|(file, _)| {
            let held = first.holds(file.id);
            if held {
                report
                    .kept
                    .push((file.source.clone(), file.path.clone(), Kept::OpenForWriting));
            }
            !held
        });
        checked
    }

    /// After the rename: the second writer scan and the re-check, then the unlink, or the rename
    /// back.
    fn unlink_or_restore(
        &mut self,
        report: &mut PassReport,
        renamed: Vec<Candidate<'_>>,
        second: Result<writers::Writers, String>,
        sources: &[FileSource],
        now: SystemTime,
    ) {
        for candidate in renamed {
            let file = candidate.file;
            let unchanged = match &second {
                Ok(scan) => same_file(&candidate).map(|same| same && !scan.holds(file.id)),
                Err(error) => Err(error.clone()),
            };
            match unchanged {
                Ok(true) => match self.unlink_hidden(&candidate.folder, &candidate.entry()) {
                    Ok(forgot) => {
                        match candidate.verdict.expired(file, now) {
                            Some(expired) => report.expired.push(expired),
                            None => report
                                .deleted
                                .push((file.source.clone(), file.path.clone())),
                        }
                        if let Err(message) = forgot {
                            report.doubts.push(message);
                        }
                    }
                    Err(error) => {
                        let back = self.restore(&candidate, sources);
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
                    let back = self.restore(&candidate, sources);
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
    }

    /// The last decisions before a rename, which change nothing: the file's folder opened beneath
    /// its deletion root without following a link, and the file still the surveyed one (ctime
    /// included: the conditions were decided on what the survey saw). Returns the folder and the
    /// file's name in it.
    fn prepare(&self, file: &SurveyedFile) -> Result<(Folder, String), Kept> {
        let error = |message: String| Kept::Error { message };
        let root = self
            .policy
            .deletion_root_of(&file.path)
            .ok_or(Kept::OutsideRoot)?;
        let (Some(parent), Some(name)) = (
            file.path.parent(),
            file.path.file_name().and_then(OsStr::to_str),
        ) else {
            return Err(error(format!(
                "{} has no UTF-8 file name",
                file.path.display()
            )));
        };
        let folder = Folder::open_beneath(root, parent).map_err(error)?;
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
        Ok((folder, name.to_string()))
    }

    /// [`Deleter::prepare`], then rename the file to a hidden name, journaled.
    fn hide_checked<'s>(
        &mut self,
        file: &'s SurveyedFile,
        verdict: Verdict,
        guards: &[Guard],
        sources: &[FileSource],
    ) -> Result<Candidate<'s>, Kept> {
        let error = |message: String| Kept::Error { message };
        let (folder, name) = self.prepare(file)?;
        let hidden = match self.hide(&folder, &name, file.id, &file.source, guards) {
            Ok(Some(hidden)) => hidden,
            Ok(None) => return Err(no_hidden_name(&folder, &name, file, guards)),
            Err(e) => return Err(cannot_rename(file, &e)),
        };
        let mut candidate = Candidate {
            file,
            verdict,
            folder,
            name,
            hidden,
            renamed_changed: (0, 0),
        };
        match candidate.folder.stat(OsStr::new(&candidate.hidden)) {
            Ok(stat) if file_id(&stat) == file.id => {
                candidate.renamed_changed = ctime(&stat);
                Ok(candidate)
            }
            Ok(_) => {
                let back = self.restore(&candidate, sources);
                Err(error(format!(
                    "{} is not the file that was checked{back}",
                    candidate.hidden
                )))
            }
            Err(e) => {
                let back = self.restore(&candidate, sources);
                Err(error(format!(
                    "cannot stat {}: {e}{back}",
                    candidate.hidden
                )))
            }
        }
    }

    /// Rename `name` (the file `id`, deleted for `source`) to a usable hidden name in `folder` that
    /// does not exist, one no source finds first ([`hidden_names_for`]); the name goes into the
    /// journal first. `Ok(None)` when no usable hidden name is free ([`no_hidden_name`] says why).
    fn hide(
        &mut self,
        folder: &Folder,
        name: &str,
        id: FileId,
        source: &str,
        guards: &[Guard],
    ) -> io::Result<Option<String>> {
        for (hidden, _) in hidden_names_for(&folder.path, name, guards).usable {
            if !hidden_name_free(folder, &hidden)? {
                continue;
            }
            self.journal.add(JournalEntry {
                folder: folder.path.clone(),
                hidden: hidden.clone(),
                original: name.to_string(),
                dev: id.0,
                ino: id.1,
                source: Some(source.to_string()),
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

    /// Put a hidden file back, under its name or, when a new file has taken it, under a free name
    /// its sources read ([`put_back`]). Returns "" when it is back, or what went wrong, for the
    /// report: the file then stays under its hidden name and in the journal, and every later pass
    /// tries again.
    fn restore(&mut self, candidate: &Candidate<'_>, sources: &[FileSource]) -> String {
        let entry = candidate.entry();
        let back = put_back(
            &candidate.folder,
            &entry,
            sources,
            Folder::rename_noreplace,
            self.sync,
        );
        let failed = matches!(back, Back::Failed(_) | Back::Unsynced(_));
        match self.settle(&entry, back, false) {
            Ok(()) => String::new(),
            Err(why) if failed => format!(
                "; it is kept as {} ({why}) and tried again every pass",
                candidate.folder.path.join(&candidate.hidden).display()
            ),
            Err(message) => format!("; {message}"),
        }
    }

    /// Unlink the hidden file of `entry`, then sync its folder, and only then take the entry out
    /// of the journal: an unlink lost to a power loss leaves the file hidden, and the journal must
    /// still name it. `Err` when the unlink failed (the file is still hidden); `Ok(Err)` when it
    /// is unlinked but the folder could not be synced (the entry stays; a later pass finds the
    /// name gone and drops it once the folder syncs) or the journal not rewritten.
    fn unlink_hidden(
        &mut self,
        folder: &Folder,
        entry: &JournalEntry,
    ) -> io::Result<Result<(), String>> {
        folder.unlink(OsStr::new(&entry.hidden))?;
        if let Err(error) = (self.sync)(folder) {
            let why = format!(
                "unlinked, but {} could not be synced: {error}",
                folder.path.display()
            );
            self.why_hidden
                .insert((entry.folder.clone(), entry.hidden.clone()), why.clone());
            return Ok(Err(format!(
                "{}: {why}; the journal keeps it",
                entry.folder.join(&entry.hidden).display()
            )));
        }
        Ok(self
            .journal
            .remove(&entry.folder, &entry.hidden)
            .map_err(|error| format!("cannot update {}: {error}", self.journal.path.display())))
    }

    fn check(
        &mut self,
        file: &SurveyedFile,
        source: &FileSource,
        policy: &SourcePolicy,
        survey: &Survey,
        now: SystemTime,
    ) -> Result<Verdict, Kept> {
        let may_delete = self.may_delete(&file.path, policy.delete_outside_root);
        let verdict =
            crate::rule::check_survey(file, source, policy, survey, now, &self.policy, may_delete)?;
        // Condition 6, for a file the survey takes as delivered: a line that long was discarded,
        // so the file is not delivered after all.
        if matches!(verdict, Verdict::Delivered { .. })
            && self.has_long_line(file, policy.max_line_bytes)?
        {
            return crate::rule::expire(Kept::LineTooLong, file, policy, now, &self.policy);
        }
        Ok(verdict)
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

/// One source's patterns, compiled once per pass.
struct Guard {
    source: String,
    include: Vec<Pattern>,
    exclude: Vec<Pattern>,
}

/// A glob walk: one path component per `*`.
const WALK: MatchOptions = MatchOptions {
    case_sensitive: true,
    require_literal_separator: true,
    require_literal_leading_dot: false,
};

impl Guard {
    fn of(source: &FileSource) -> Guard {
        let compile = |patterns: &[String]| {
            patterns
                .iter()
                .filter_map(|pattern| Pattern::new(pattern).ok())
                .collect()
        };
        Guard {
            source: source.id.clone(),
            include: compile(&source.include),
            exclude: compile(&source.exclude),
        }
    }

    fn excludes(&self, path: &Path) -> bool {
        let text = path.to_string_lossy();
        self.exclude.iter().any(|pattern| pattern.matches(&text))
    }

    /// The source reads `path` the way the survey finds it (`crate::files`): an include pattern
    /// matches it as a glob walk does, and no exclude pattern does.
    fn reads(&self, path: &Path) -> bool {
        self.include
            .iter()
            .any(|pattern| pattern.matches_path_with(path, WALK))
            && !self.excludes(path)
    }

    /// The include pattern by which the source could find `path`, matched with and without a
    /// literal separator (a glob walk or a whole path), when no exclude pattern matches it. Wider
    /// than [`Guard::reads`] on purpose, and used only to prefer a hidden name no pattern matches
    /// at all; whether another source would read a hidden name is [`Guard::reads`].
    fn finds(&self, path: &Path) -> Option<&str> {
        let found = self.include.iter().find(|pattern| {
            pattern.matches_path_with(path, MatchOptions::default())
                || pattern.matches_path_with(path, WALK)
        })?;
        (!self.excludes(path)).then(|| found.as_str())
    }
}

/// Every source's patterns, for the choice of a hidden name ([`hidden_names_for`]).
fn hidden_name_guards(sources: &[FileSource]) -> Vec<Guard> {
    sources.iter().map(Guard::of).collect()
}

/// The first source that could find `path` and the pattern by which it would, as text.
#[cfg(test)]
fn matched_by_any(path: &Path, guards: &[Guard]) -> Option<String> {
    guards
        .iter()
        .find_map(|guard| guard.finds(path))
        .map(str::to_string)
}

/// The hidden names a delete tries for `name`, in order.
fn hidden_names(name: &str) -> impl Iterator<Item = String> + '_ {
    (0..8u32).map(move |attempt| match attempt {
        0 => format!(".{name}.hsm-deleting"),
        n => format!(".{name}.hsm-deleting-{n}"),
    })
}

/// The hidden names of a delete of `name` in `folder`.
struct HiddenNames {
    /// The names a delete may use, in the order it tries them, each with the pattern that matches
    /// it, if one does: those no pattern matches first, then the others no other source reads.
    usable: Vec<(String, Option<String>)>,
    /// The names a source would read that does not read the file, with that source.
    refused: Vec<(String, String)>,
}

/// The hidden names for `name` in `folder` (ADR-0026 point 12, owner decision 2026-12-07). One
/// that some source's pattern finds (a last part that is a bare `*` finds them all) is used when
/// none is free of every pattern: Vector keeps a file's read position by its fingerprint, not its
/// name, so a source that reads the file does not read it again under its hidden name
/// (`tests/vector_host.rs` pins that on the bundled Vector). But it keeps positions per source: a
/// source that would read the hidden name ([`Guard::reads`], the glob walk Vector does) and does
/// not read the file would ship it as a new file, should it stay hidden (a crash between the
/// rename and the unlink). Such a name is refused.
fn hidden_names_for(folder: &Path, name: &str, guards: &[Guard]) -> HiddenNames {
    let original = folder.join(name);
    let readers: Vec<&str> = guards
        .iter()
        .filter(|guard| guard.reads(&original))
        .map(|guard| guard.source.as_str())
        .collect();
    let (mut free, mut own, mut refused) = (Vec::new(), Vec::new(), Vec::new());
    for hidden in hidden_names(name) {
        let path = folder.join(&hidden);
        // Refused only by a source that would read the hidden name as Vector walks a glob, one
        // component per `*` ([`Guard::reads`]); a looser match (`*` across `/`) only orders the
        // preference for a name no pattern matches at all.
        let other = guards
            .iter()
            .find(|guard| !readers.contains(&guard.source.as_str()) && guard.reads(&path));
        if let Some(other) = other {
            refused.push((hidden, other.source.clone()));
            continue;
        }
        match guards.iter().find_map(|guard| guard.finds(&path)) {
            None => free.push((hidden, None)),
            Some(pattern) => own.push((hidden, Some(pattern.to_string()))),
        }
    }
    free.extend(own);
    HiddenNames {
        usable: free,
        refused,
    }
}

/// Why a delete of `file` (`name` in `folder`) found no hidden name: a source that does not read
/// the file would read a free one ([`Kept::HiddenNameReadByOtherSource`]), or every name is taken.
fn no_hidden_name(folder: &Folder, name: &str, file: &SurveyedFile, guards: &[Guard]) -> Kept {
    for (hidden, other) in hidden_names_for(&folder.path, name, guards).refused {
        if matches!(hidden_name_free(folder, &hidden), Ok(true)) {
            return Kept::HiddenNameReadByOtherSource { source: other };
        }
    }
    every_hidden_name_taken(file)
}

/// Nothing in `folder` has the name `hidden`.
fn hidden_name_free(folder: &Folder, hidden: &str) -> io::Result<bool> {
    match folder.stat(OsStr::new(hidden)) {
        Ok(_) => Ok(false),
        Err(error) if error.kind() == io::ErrorKind::NotFound => Ok(true),
        Err(error) => Err(error),
    }
}

/// The hidden name a delete of `name` would use now and the pattern that finds it, if one does;
/// `None` when no usable hidden name is free ([`Deleter::explain`]: [`Deleter::hide`] without
/// the rename).
fn chosen_hidden_name(
    folder: &Folder,
    name: &str,
    guards: &[Guard],
) -> io::Result<Option<(String, Option<String>)>> {
    for (hidden, pattern) in hidden_names_for(&folder.path, name, guards).usable {
        if hidden_name_free(folder, &hidden)? {
            return Ok(Some((hidden, pattern)));
        }
    }
    Ok(None)
}

fn every_hidden_name_taken(file: &SurveyedFile) -> Kept {
    Kept::Error {
        message: format!("every hidden name for {} is taken", file.path.display()),
    }
}

fn cannot_rename(file: &SurveyedFile, error: &io::Error) -> Kept {
    Kept::Error {
        message: format!("cannot rename {}: {error}", file.path.display()),
    }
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

/// Put the file `entry` hid back in `folder` (opened beneath its deletion root): under its own name
/// if that is free, else under the first free name of [`readable_names`]. Nothing is replaced, and
/// a hidden name that is no longer the hidden file is left alone. After a rename, and before a
/// name found gone is given up, the folder is synced (`sync`): the journal forgets the file only
/// once where it is cannot be undone by a power loss; a sync that fails keeps it journaled.
fn put_back(
    folder: &Folder,
    entry: &JournalEntry,
    sources: &[FileSource],
    rename: Rename,
    sync: fn(&Folder) -> io::Result<()>,
) -> Back {
    let synced = |back: Back| match sync(folder) {
        Ok(()) => back,
        Err(error) => match back {
            Back::To(name) => Back::Unsynced(format!(
                "put back as {name}, but the folder could not be synced: {error}"
            )),
            _ => Back::Failed(format!(
                "its hidden name is gone, but the folder could not be synced: {error}"
            )),
        },
    };
    let hidden = OsStr::new(&entry.hidden);
    match folder.stat(hidden) {
        Err(error) if error.kind() == io::ErrorKind::NotFound => return synced(Back::Missing),
        Err(error) => return Back::Failed(format!("cannot stat it: {error}")),
        Ok(stat) if !is_regular(&stat) || file_id(&stat) != (entry.dev, entry.ino) => {
            return Back::NotTheFile
        }
        Ok(_) => {}
    }
    match rename(folder, hidden, OsStr::new(&entry.original)) {
        Ok(()) => return synced(Back::To(entry.original.clone())),
        Err(error) if error.kind() == io::ErrorKind::AlreadyExists => {}
        Err(error) => {
            return Back::Failed(format!(
                "cannot rename it back to {}: {error}",
                entry.original
            ))
        }
    }
    let names = readable_names(&folder.path, &entry.original, sources);
    for name in &names {
        match rename(folder, hidden, OsStr::new(name)) {
            Ok(()) => return synced(Back::To(name.clone())),
            Err(error) if error.kind() == io::ErrorKind::AlreadyExists => continue,
            Err(error) => return Back::Failed(format!("cannot rename it to {name}: {error}")),
        }
    }
    Back::Failed(if names.is_empty() {
        format!(
            "a new file has its name {}, and no other name in its folder is read by the same sources",
            entry.original
        )
    } else {
        format!(
            "a new file has its name {}, and so have the {} other names its sources read there",
            entry.original,
            names.len()
        )
    })
}

/// The names in `folder` a file can go back under when a new file has taken its name `original`:
/// `<stem>.restored-<n><ext>`, then `<original>.restored-<n>`, for n from 1, each only when
/// exactly the sources that read `original` read it (none when no source does). A word of its
/// own, not a bare number, so a rotation that numbers its files never renames over it.
fn readable_names(folder: &Path, original: &str, sources: &[FileSource]) -> Vec<String> {
    let readers = reading_sources(&folder.join(original), sources);
    if readers.is_empty() {
        return Vec::new();
    }
    let (stem, extension) = match original.rfind('.') {
        Some(dot) if dot > 0 => original.split_at(dot),
        _ => (original, ""),
    };
    let mut names: Vec<String> = Vec::new();
    for n in 1..=PUT_BACK_NAMES {
        for name in [
            format!("{stem}.restored-{n}{extension}"),
            format!("{original}.restored-{n}"),
        ] {
            if !names.contains(&name) && reading_sources(&folder.join(&name), sources) == readers {
                names.push(name);
            }
        }
    }
    names
}

/// The sources that find `path` the way the survey does (`crate::files`): an `include` pattern
/// matches it, one path component per `*`, as a glob walk does, and no `exclude` pattern does.
fn reading_sources<'s>(path: &Path, sources: &'s [FileSource]) -> Vec<&'s str> {
    sources
        .iter()
        .filter(|source| Guard::of(source).reads(path))
        .map(|source| source.id.as_str())
        .collect()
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

    /// Guards of sources given as (id, include, exclude).
    fn guards(sources: &[(&str, &[String], &[String])]) -> Vec<Guard> {
        sources
            .iter()
            .map(|(id, include, exclude)| {
                Guard::of(&FileSource {
                    id: id.to_string(),
                    include: include.to_vec(),
                    exclude: exclude.to_vec(),
                    fingerprint: Default::default(),
                    data_dir: None,
                    deletion_blockers: Vec::new(),
                })
            })
            .collect()
    }

    #[test]
    fn hidden_names_prefer_no_pattern_and_never_replace_a_file() {
        let dir = scratch("hide");
        let mut deleter = deleter(&dir);
        let file = dir.join("app.log");
        fs::write(&file, b"x\n").unwrap();
        let id = {
            let metadata = fs::metadata(&file).unwrap();
            (metadata.dev(), metadata.ino())
        };
        let folder = Folder::open_beneath(&dir, &dir).unwrap();
        let at = |pattern: &str| format!("{}/{pattern}", dir.display());
        let star_log = guards(&[("app", &[at("*.log")], &[])]);
        let hidden = deleter
            .hide(&folder, "app.log", id, "app", &star_log)
            .unwrap()
            .expect("a hidden name");
        assert_eq!(hidden, ".app.log.hsm-deleting");
        assert!(!file.exists());
        assert_eq!(matched_by_any(&dir.join(&hidden), &star_log), None);
        // Journaled before the rename.
        let journal: Vec<JournalEntry> =
            serde_json::from_slice(&fs::read(dir.join(JOURNAL_FILE)).unwrap()).unwrap();
        assert_eq!(journal.len(), 1);
        assert_eq!((journal[0].dev, journal[0].ino), id);
        assert_eq!(journal[0].source.as_deref(), Some("app"));
        folder
            .rename_noreplace(OsStr::new(&hidden), OsStr::new("app.log"))
            .unwrap();
        deleter.journal.remove(&dir, &hidden).unwrap();
        assert!(!dir.join(JOURNAL_FILE).exists());
        let put_back = |deleter: &mut Deleter, hidden: &str| {
            folder
                .rename_noreplace(OsStr::new(hidden), OsStr::new("app.log"))
                .unwrap();
            deleter.journal.remove(&dir, hidden).unwrap();
        };
        // A name no pattern matches is preferred to one a pattern matches, even a later one.
        let first = guards(&[("app", &[at("*.log"), at(".app.log.hsm-deleting")], &[])]);
        let hidden = deleter
            .hide(&folder, "app.log", id, "app", &first)
            .unwrap()
            .expect("a hidden name");
        assert_eq!(hidden, ".app.log.hsm-deleting-1");
        put_back(&mut deleter, &hidden);
        // A pattern that matches every name (owner decision 2026-12-07): the first free hidden
        // name all the same, journaled like any other.
        let everything = guards(&[("app", &[at("*")], &[])]);
        let hidden = deleter
            .hide(&folder, "app.log", id, "app", &everything)
            .unwrap()
            .expect("a hidden name");
        assert_eq!(hidden, ".app.log.hsm-deleting");
        assert!(!file.exists());
        assert_eq!(on_disk(&dir.join(JOURNAL_FILE)).len(), 1);
        put_back(&mut deleter, &hidden);
        // The names no pattern matches all taken: a free one a pattern matches.
        let later = guards(&[(
            "app",
            &[at("*.log"), at(".app.log.hsm-deleting-[1-7]")],
            &[],
        )]);
        fs::write(dir.join(".app.log.hsm-deleting"), b"other\n").unwrap();
        let hidden = deleter
            .hide(&folder, "app.log", id, "app", &later)
            .unwrap()
            .expect("a hidden name");
        assert_eq!(hidden, ".app.log.hsm-deleting-1");
        put_back(&mut deleter, &hidden);
        // A source that finds the hidden names but does not read the file: never one of its
        // names; a name no source finds still goes, and with none the file stays.
        let other = guards(&[
            ("app", &[at("*.log")], &[]),
            ("b", &[at(".app.log.hsm-deleting*")], &[]),
        ]);
        let names = hidden_names_for(&dir, "app.log", &other);
        assert!(names.usable.is_empty(), "{:?}", names.usable);
        assert_eq!(names.refused.len(), 8);
        assert!(names.refused.iter().all(|(_, source)| source == "b"));
        assert_eq!(
            deleter.hide(&folder, "app.log", id, "app", &other).unwrap(),
            None
        );
        assert!(file.exists());
        // Excluded from that source, the hidden names are the file's own again.
        let excluded = guards(&[
            ("app", &[at("*")], &[]),
            ("b", &[at("*")], &[at("app.log"), at(".*.hsm-deleting*")]),
        ]);
        let names = hidden_names_for(&dir, "app.log", &excluded);
        assert!(names.refused.is_empty(), "{:?}", names.refused);
        assert_eq!(
            names.usable[1],
            (".app.log.hsm-deleting-1".to_string(), Some(at("*")))
        );
        // `<dir>/*` matches `<dir>/app/x/.a.log.hsm-deleting` only if `*` crossed `/`, which
        // Vector's glob walk never does: next to the conventional `<dir>/*/*/*` it refuses nothing.
        let conventional = guards(&[("app", &[at("*/*/*")], &[]), ("b", &[at("*")], &[])]);
        let nested = dir.join("app").join("x");
        let names = hidden_names_for(&nested, "a.log", &conventional);
        assert!(names.refused.is_empty(), "{:?}", names.refused);
        assert_eq!(
            names.usable[0],
            (".a.log.hsm-deleting".to_string(), Some(at("*/*/*")))
        );
        // All eight taken: nothing is renamed and nothing replaced.
        for n in 1..8 {
            fs::write(dir.join(format!(".app.log.hsm-deleting-{n}")), b"other\n").unwrap();
        }
        assert_eq!(
            deleter
                .hide(&folder, "app.log", id, "app", &everything)
                .unwrap(),
            None
        );
        assert!(file.exists());
        assert!(!dir.join(JOURNAL_FILE).exists());
        for n in 1..8 {
            fs::remove_file(dir.join(format!(".app.log.hsm-deleting-{n}"))).unwrap();
        }
        fs::remove_file(dir.join(".app.log.hsm-deleting")).unwrap();
        // An existing hidden name is never replaced.
        fs::write(dir.join(".app.log.hsm-deleting"), b"other\n").unwrap();
        let hidden = deleter
            .hide(&folder, "app.log", id, "app", &star_log)
            .unwrap()
            .expect("a hidden name");
        assert_eq!(hidden, ".app.log.hsm-deleting-1");
        assert_eq!(
            fs::read(dir.join(".app.log.hsm-deleting")).unwrap(),
            b"other\n"
        );
        fs::remove_dir_all(&dir).unwrap();
    }

    /// The journal of the files in it, as it is on disk.
    fn on_disk(journal: &Path) -> Vec<JournalEntry> {
        match fs::read(journal) {
            Ok(bytes) => serde_json::from_slice(&bytes).unwrap(),
            Err(error) if error.kind() == io::ErrorKind::NotFound => Vec::new(),
            Err(error) => panic!("{error}"),
        }
    }

    #[test]
    fn the_journal_puts_back_what_an_interrupted_delete_hid_and_nothing_else() {
        let dir = scratch("journal");
        let app = dir.join("app");
        fs::create_dir_all(&app).unwrap();
        let entry = |hidden: &str, original: &str, path: &Path| {
            let metadata = fs::symlink_metadata(path).unwrap();
            JournalEntry {
                folder: app.clone(),
                hidden: hidden.into(),
                original: original.into(),
                dev: metadata.dev(),
                ino: metadata.ino(),
                source: None,
            }
        };
        // Hidden and journaled: goes back.
        fs::write(app.join(".a.log.hsm-deleting"), b"a\n").unwrap();
        let a = entry(
            ".a.log.hsm-deleting",
            "a.log",
            &app.join(".a.log.hsm-deleting"),
        );
        // Journaled, but another file has the hidden name now: left alone, and it leaves the
        // journal.
        fs::write(app.join(".b.log.hsm-deleting"), b"b\n").unwrap();
        let mut b = entry(
            ".b.log.hsm-deleting",
            "b.log",
            &app.join(".b.log.hsm-deleting"),
        );
        b.ino += 1_000_000;
        // A name a source matches but no journal mentions: not touched.
        fs::write(app.join(".c.log.hsm-deleting"), b"c\n").unwrap();
        // Journaled in a folder outside the deletion roots: not touched, and it stays journaled.
        let outside = JournalEntry {
            folder: PathBuf::from("/etc"),
            ..a.clone()
        };
        // Journaled in a folder swapped for a link since: not touched, stays journaled.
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
        let journal = dir.join(JOURNAL_FILE);
        fs::write(
            &journal,
            serde_json::to_vec(&vec![a, b, outside.clone(), d.clone()]).unwrap(),
        )
        .unwrap();
        let mut recovering = deleter(&dir);
        assert_eq!(recovering.hidden_files(), 4);
        assert_eq!(recovering.recover(&[]), 1);
        assert!(app.join("a.log").exists(), "{:?}", recovering.notes);
        assert!(app.join(".b.log.hsm-deleting").exists());
        assert!(!app.join("b.log").exists());
        assert!(app.join(".c.log.hsm-deleting").exists());
        assert!(!elsewhere.join("d.log").exists());
        assert_eq!(recovering.notes.len(), 2, "{:?}", recovering.notes);
        // What could not be handled is still journaled, on disk too, and reported.
        assert_eq!(on_disk(&journal), vec![outside, d]);
        let mut report = PassReport::default();
        recovering.report_hidden(&mut report, &[]);
        assert_eq!(report.hidden.len(), 2, "{report:?}");
        assert!(report.hidden[0].contains("outside the policy's deletion roots"));
        // A journal that does not parse is not loaded, never written over, and stops hiding.
        fs::write(&journal, b"[").unwrap();
        let mut broken = deleter(&dir);
        assert!(broken.journal_problem().is_some());
        let folder = Folder::open_beneath(&dir, &app).unwrap();
        assert!(broken.hide(&folder, "a.log", (0, 0), "app", &[]).is_err());
        assert!(app.join("a.log").exists());
        assert_eq!(fs::read(&journal).unwrap(), b"[");
        fs::remove_dir_all(&dir).unwrap();
    }

    fn no_sync(_: &Folder) -> io::Result<()> {
        Err(io::Error::other("sync refused by the test"))
    }

    /// A rename back or an unlink is followed by a sync of its folder before the journal forgets
    /// the file: when the sync fails the entry stays, and a later pass that finds the hidden name
    /// gone drops it only once the folder syncs.
    #[test]
    fn the_journal_forgets_a_file_only_after_its_folder_synced() {
        let dir = scratch("sync");
        let app = dir.join("app");
        fs::create_dir_all(&app).unwrap();
        let hidden_file = |hidden: &str, original: &str| {
            let path = app.join(hidden);
            fs::write(&path, b"x\n").unwrap();
            let metadata = fs::metadata(&path).unwrap();
            JournalEntry {
                folder: app.clone(),
                hidden: hidden.into(),
                original: original.into(),
                dev: metadata.dev(),
                ino: metadata.ino(),
                source: Some("app".into()),
            }
        };
        let journal = dir.join(JOURNAL_FILE);
        // Put back, folder not synced: the entry stays, and the pass counts it as put back.
        let a = hidden_file(".a.log.hsm-deleting", "a.log");
        fs::write(&journal, serde_json::to_vec(&vec![a.clone()]).unwrap()).unwrap();
        let mut recovering = deleter(&dir);
        recovering.sync = no_sync;
        assert_eq!(recovering.recover(&[]), 1);
        assert!(app.join("a.log").exists());
        assert_eq!(on_disk(&journal), vec![a.clone()]);
        let mut report = PassReport::default();
        recovering.report_hidden(&mut report, &[]);
        assert!(
            report.hidden[0].contains("could not be synced"),
            "{report:?}"
        );
        // Unlinked, folder not synced: the entry stays too.
        let folder = Folder::open_beneath(&dir, &app).unwrap();
        let b = hidden_file(".b.log.hsm-deleting", "b.log");
        recovering.journal.add(b.clone()).unwrap();
        let unlinked = recovering.unlink_hidden(&folder, &b).unwrap();
        assert!(unlinked.is_err());
        assert!(!app.join(".b.log.hsm-deleting").exists());
        assert_eq!(on_disk(&journal), vec![a.clone(), b.clone()]);
        // Both names gone, still no sync: kept.
        assert_eq!(recovering.recover(&[]), 0);
        assert_eq!(on_disk(&journal), vec![a, b]);
        // Once the folder syncs, both leave the journal.
        recovering.sync = Folder::sync;
        assert_eq!(recovering.recover(&[]), 0);
        assert!(!journal.exists(), "{:?}", recovering.notes);
        assert!(app.join("a.log").exists());
        fs::remove_dir_all(&dir).unwrap();
    }

    #[test]
    fn a_taken_name_is_replaced_by_one_the_same_sources_read() {
        let source = |id: &str, include: &[&str], exclude: &[&str]| FileSource {
            id: id.into(),
            include: include.iter().map(|pattern| pattern.to_string()).collect(),
            exclude: exclude.iter().map(|pattern| pattern.to_string()).collect(),
            fingerprint: Default::default(),
            data_dir: None,
            deletion_blockers: Vec::new(),
        };
        let folder = Path::new("/var/log/app");
        let star_log = [source("app", &["/var/log/app/*.log"], &[])];
        assert_eq!(
            readable_names(folder, "app.log", &star_log)[..2],
            ["app.restored-1.log", "app.restored-2.log"]
        );
        // `app.log*`: the extension form is not read, the suffix form is.
        let prefix = [source("app", &["/var/log/app/app.log*"], &[])];
        assert_eq!(
            readable_names(folder, "app.log", &prefix)[0],
            "app.log.restored-1"
        );
        // One file named, or a name its source excludes: no name.
        let named = [source("app", &["/var/log/app/app.log"], &[])];
        assert!(readable_names(folder, "app.log", &named).is_empty());
        let excluded = [source(
            "app",
            &["/var/log/app/*"],
            &["/var/log/app/*.restored-*"],
        )];
        assert!(readable_names(folder, "app.log", &excluded).is_empty());
        // Never a name another source reads too, nor one in another folder level.
        let two = [
            source("app", &["/var/log/app/*.log"], &[]),
            source("restored", &["/var/log/app/*.restored-*"], &[]),
        ];
        assert!(readable_names(folder, "app.log", &two).is_empty());
        let deep = [source(
            "app",
            &["/var/log/*/app.log", "/var/log/*.log"],
            &[],
        )];
        assert!(readable_names(folder, "app.log", &deep).is_empty());
        // A name no source reads goes back only under its own name.
        assert!(readable_names(folder, "other.txt", &star_log).is_empty());
    }
}
