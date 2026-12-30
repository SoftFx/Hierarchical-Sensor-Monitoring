//! The deletion rule's delete on Windows (#2040, part W2; ADR-0026 points 11 and 12).
//!
//! The conditions the survey answers are the portable ones ([`crate::rule::check_survey`]); the
//! rest is decided through one handle, which then deletes the file:
//!
//! 1. the file is opened beneath its deletion root without following a link
//!    ([`crate::win::handles`]), with `DELETE | FILE_READ_DATA | FILE_READ_ATTRIBUTES |
//!    SYNCHRONIZE` and a share mode of read only. A process that holds it open for writing or
//!    with `DELETE` (or without sharing read) makes the open fail with a sharing violation: the
//!    file is kept (condition 4). While the handle is open nobody can open the file for writing,
//!    nor with `DELETE`, which a rename needs: the file cannot be moved out of the root between
//!    the checks and the delete. NTFS refuses to rename a folder with an open file below it, so
//!    its folders cannot be moved either (both checked by the tests). Vector's own handle only
//!    reads, and shares read, write and delete, so it never stands in the way;
//! 2. through that handle: the same file (`FILE_ID_INFO`), one link, the size the survey saw and
//!    so Vector's read position, the same modification time and still older than the age the
//!    verdict needs (the quiet period for a delivered file, the retention for an undelivered one:
//!    the delivery-bound retention, [`crate::rule`]), the same fingerprint, for a delivered file
//!    no line at least `max_line_bytes` long (condition 6; such a line makes it undelivered), not
//!    read-only, and a final path (`GetFinalPathNameByHandleW`) under the deletion root's own
//!    final path;
//! 3. `FileDispositionInfoEx` with `DELETE | POSIX_SEMANTICS`: the name goes when the handle
//!    closes, even while Vector still holds its own handle. A system without POSIX delete (before
//!    Windows 10 1709 and Server 2019, or a volume that is not NTFS) keeps the file and reports
//!    "deletion unsupported" (owner decision 6: no rename-and-journal fallback).
//!
//! Nothing is renamed, so no journal is needed: a crash deletes nothing.

use std::collections::HashMap;
use std::io::{Seek, SeekFrom};
use std::mem::size_of;
use std::os::windows::io::AsRawHandle;
use std::path::{Path, PathBuf};
use std::time::SystemTime;

use windows_sys::Win32::Foundation::{
    ERROR_ACCESS_DENIED, ERROR_INVALID_FUNCTION, ERROR_INVALID_PARAMETER, ERROR_NOT_SUPPORTED,
    HANDLE,
};
use windows_sys::Win32::Storage::FileSystem::{
    FileDispositionInfoEx, SetFileInformationByHandle, DELETE, FILE_DISPOSITION_FLAG_DELETE,
    FILE_DISPOSITION_FLAG_POSIX_SEMANTICS, FILE_DISPOSITION_INFO_EX, FILE_READ_DATA,
    FILE_SHARE_READ,
};

use crate::files::{has_line_of_at_least, FileId, Survey, SurveyedFile};
use crate::fingerprint::fingerprint_reader;
use crate::host_config::SourcePolicy;
use crate::platform::{self, PathFlavor};
use crate::policy::Policy;
use crate::rule::{check_survey, expire, Kept, PassReport, Verdict};
use crate::topology::FileSource;
use crate::win::handles::{final_path, open_file_beneath, open_root, Facts, OpenError};

/// Where a [`Hook`] is called.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Stage {
    /// The file is open; nothing is checked through the handle yet.
    Opened,
    /// Every check passed; the delete is next.
    Checked,
}

/// A test seam: called with the open file's path at each [`Stage`].
pub type Hook<'a> = &'a mut dyn FnMut(Stage, &Path);

type ScanKey = (FileId, u64, SystemTime, (i64, i64), u64);

/// What the deletion rule keeps between passes on Windows: only the line scans already done.
pub struct WinDeleter {
    /// The host's policy: deletion roots, the quiet period and `deleteUndelivered`, replaced
    /// every pass.
    pub policy: Policy,
    /// `%ProgramData%\HSM\logs`, outside which a source deletes only with `deleteOutsideRoot`.
    pub conventional_root: PathBuf,
    scans: HashMap<ScanKey, bool>,
}

impl WinDeleter {
    pub fn new(policy: Policy) -> Self {
        let conventional_root = policy.platform.conventional_root.clone();
        Self {
            policy,
            conventional_root,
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
        mut hook: Option<Hook<'_>>,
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
        // The final path of each deletion root, once a pass.
        let mut roots: HashMap<PathBuf, Result<String, String>> = HashMap::new();
        for file in &survey.files {
            let (Some(source), Some(policy)) = (
                by_id.get(file.source.as_str()),
                policy_of.get(file.source.as_str()),
            ) else {
                report
                    .kept
                    .push((file.source.clone(), file.path.clone(), Kept::NoPolicy));
                continue;
            };
            let may_delete = self.policy.may_delete(
                &file.path,
                policy.delete_outside_root,
                &self.conventional_root,
            );
            let verdict = check_survey(file, source, policy, survey, now, &self.policy, may_delete)
                .and_then(|verdict| {
                    let root = self
                        .policy
                        .deletion_root_of(&file.path)
                        .ok_or(Kept::OutsideRoot)?
                        .to_path_buf();
                    let real_root = roots
                        .entry(root.clone())
                        .or_insert_with(|| {
                            open_root(&root)
                                .map_err(|error| format!("{}: {error}", root.display()))
                                .and_then(|handle| {
                                    final_path(&handle)
                                        .map_err(|error| format!("{}: {error}", root.display()))
                                })
                        })
                        .clone()
                        .map_err(|message| Kept::Error { message })?;
                    self.delete(
                        file, source, policy, verdict, &root, &real_root, now, &mut hook,
                    )
                });
            match verdict {
                Ok(verdict) => match verdict.expired(file, now) {
                    Some(expired) => report.expired.push(expired),
                    None => report
                        .deleted
                        .push((file.source.clone(), file.path.clone())),
                },
                Err(kept) => report
                    .kept
                    .push((file.source.clone(), file.path.clone(), kept)),
            }
        }
        if self.scans.len() > 100_000 {
            self.scans.clear();
        }
        report
    }

    /// Open, re-check through the handle and delete (see the module). Returns the verdict the
    /// file went under: a delivered file with a line too long goes only as an undelivered one.
    #[allow(clippy::too_many_arguments)]
    fn delete(
        &mut self,
        file: &SurveyedFile,
        source: &FileSource,
        policy: &SourcePolicy,
        mut verdict: Verdict,
        root: &Path,
        real_root: &str,
        now: SystemTime,
        hook: &mut Option<Hook<'_>>,
    ) -> Result<Verdict, Kept> {
        let error = |what: &str, error: &dyn std::fmt::Display| Kept::Error {
            message: format!("{what} {}: {error}", file.path.display()),
        };
        let mut handle =
            match open_file_beneath(root, &file.path, DELETE | FILE_READ_DATA, FILE_SHARE_READ) {
                Ok(handle) => handle,
                Err(OpenError::Sharing) => return Err(Kept::OpenForWriting),
                Err(OpenError::NotFound) => return Err(Kept::ChangedDuringDelete),
                Err(OpenError::Link(link)) => {
                    return Err(Kept::DeletionBlocked {
                        why: format!("{} is a link", link.display()),
                    })
                }
                Err(other) => return Err(error("cannot open", &other)),
            };
        if let Some(hook) = hook.as_mut() {
            hook(Stage::Opened, &file.path);
        }
        let facts = Facts::of(&handle).map_err(|e| error("cannot stat", &e))?;
        if facts.directory || facts.id() != file.id {
            return Err(Kept::ChangedDuringDelete);
        }
        if facts.links != 1 {
            return Err(Kept::HardLinked);
        }
        if facts.size != file.size || facts.modified() != file.modified {
            return Err(Kept::ChangedDuringDelete);
        }
        match now.duration_since(facts.modified()) {
            Ok(age) if age > verdict.min_age() => {}
            _ => return Err(Kept::ChangedDuringDelete),
        }
        let Ok(surveyed) = &file.fingerprint else {
            return Err(Kept::NoFingerprint);
        };
        handle
            .seek(SeekFrom::Start(0))
            .map_err(|e| error("cannot read", &e))?;
        let now_fingerprint = fingerprint_reader(&handle, &source.fingerprint)
            .map_err(|e| error("cannot fingerprint", &e))?;
        if now_fingerprint != *surveyed {
            return Err(Kept::ChangedDuringDelete);
        }
        let key = (
            file.id,
            file.size,
            file.modified,
            file.changed,
            policy.max_line_bytes,
        );
        let delivered = matches!(verdict, Verdict::Delivered { .. });
        let long = match self.scans.get(&key) {
            // An undelivered file goes whatever its lines are.
            _ if !delivered => false,
            Some(found) => *found,
            None => {
                handle
                    .seek(SeekFrom::Start(0))
                    .map_err(|e| error("cannot read", &e))?;
                let found = has_line_of_at_least(&handle, file.size, policy.max_line_bytes)
                    .map_err(|e| error("cannot read", &e))?;
                self.scans.insert(key, found);
                found
            }
        };
        if long {
            verdict = expire(Kept::LineTooLong, file, policy, now, &self.policy)?;
        }
        if facts.read_only() {
            return Err(Kept::ReadOnly);
        }
        let real = final_path(&handle).map_err(|e| error("no final path for", &e))?;
        if !platform::is_under(Path::new(&real), Path::new(real_root), PathFlavor::Windows) {
            return Err(Kept::FinalPathOutsideRoot { path: real });
        }
        if let Some(hook) = hook.as_mut() {
            hook(Stage::Checked, &file.path);
        }
        posix_delete(&handle).map(|()| verdict)
    }
}

/// Mark the open file for a POSIX delete: its name goes when this handle closes.
fn posix_delete(handle: &impl AsRawHandle) -> Result<(), Kept> {
    let disposition = FILE_DISPOSITION_INFO_EX {
        Flags: FILE_DISPOSITION_FLAG_DELETE | FILE_DISPOSITION_FLAG_POSIX_SEMANTICS,
    };
    // SAFETY: a FILE_DISPOSITION_INFO_EX of its own size, for the class that takes it.
    let ok = unsafe {
        SetFileInformationByHandle(
            handle.as_raw_handle() as HANDLE,
            FileDispositionInfoEx,
            (&disposition as *const FILE_DISPOSITION_INFO_EX).cast(),
            size_of::<FILE_DISPOSITION_INFO_EX>() as u32,
        )
    };
    if ok != 0 {
        return Ok(());
    }
    let error = std::io::Error::last_os_error();
    match error.raw_os_error().map(|code| code as u32) {
        Some(ERROR_INVALID_PARAMETER | ERROR_NOT_SUPPORTED | ERROR_INVALID_FUNCTION) => {
            Err(Kept::DeletionUnsupported {
                why: format!(
                    "deletion unsupported: this system or volume has no POSIX delete (Windows 10 \
                     1709 / Server 2019 and NTFS needed): {error}"
                ),
            })
        }
        Some(ERROR_ACCESS_DENIED) => Err(Kept::Error {
            message: format!("the system refused the delete: {error}"),
        }),
        _ => Err(Kept::Error {
            message: format!("cannot delete: {error}"),
        }),
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::fingerprint::{Fingerprint, FingerprintSettings};
    use crate::platform::Platform;
    use crate::win::handles::tests::scratch;
    use serde_json::json;
    use std::fs::{self, File, OpenOptions};
    use std::os::windows::fs::OpenOptionsExt;
    use std::time::Duration;
    use windows_sys::Win32::Storage::FileSystem::{FILE_SHARE_DELETE, FILE_SHARE_WRITE};

    const DAY: Duration = Duration::from_secs(86_400);

    /// A deletion root with one source, `app`, whose files Vector has read to the end.
    struct Host {
        dir: PathBuf,
        app: PathBuf,
        data: PathBuf,
        deletion_root: PathBuf,
        /// The source's retention: 30 days, so the two-day-old files of most tests are kept
        /// when not delivered.
        retention_secs: u64,
        delete_undelivered: bool,
    }

    impl Host {
        fn new(name: &str) -> Host {
            Host::at(name, &["app"])
        }

        /// The source's folder at `logs\<folders>`.
        fn at(name: &str, folders: &[&str]) -> Host {
            let dir = scratch(name);
            let app = folders
                .iter()
                .fold(dir.join("logs"), |path, name| path.join(name));
            fs::create_dir_all(&app).unwrap();
            Host {
                data: dir.join("data"),
                deletion_root: dir.join("logs"),
                app,
                dir,
                retention_secs: 30 * DAY.as_secs(),
                delete_undelivered: true,
            }
        }

        /// A file two days old.
        fn file(&self, name: &str, bytes: &[u8]) -> PathBuf {
            self.aged(name, bytes, 2 * DAY)
        }

        /// A file last changed `age` ago.
        fn aged(&self, name: &str, bytes: &[u8], age: Duration) -> PathBuf {
            let path = self.app.join(name);
            fs::write(&path, bytes).unwrap();
            let file = OpenOptions::new().write(true).open(&path).unwrap();
            file.set_modified(SystemTime::now() - age).unwrap();
            path
        }

        fn source(&self) -> FileSource {
            FileSource {
                id: "app".into(),
                include: vec![format!(r"{}\*.log", self.app.display())],
                exclude: Vec::new(),
                fingerprint: FingerprintSettings::default(),
                data_dir: Some(self.data.clone()),
                deletion_blockers: Vec::new(),
            }
        }

        /// Vector's checkpoints: every file read to its end.
        fn delivered(&self, files: &[&Path]) {
            let checkpoints: Vec<_> = files
                .iter()
                .map(|path| {
                    let fingerprint = fingerprint_reader(
                        File::open(path).unwrap(),
                        &FingerprintSettings::default(),
                    )
                    .unwrap();
                    let Fingerprint::Checksum(checksum) = fingerprint else {
                        panic!("{fingerprint:?}")
                    };
                    json!({"fingerprint": {"first_lines_checksum": checksum},
                           "position": fs::metadata(path).unwrap().len(),
                           "modified": "2026-12-05T00:00:00Z"})
                })
                .collect();
            let dir = self.data.join("app");
            fs::create_dir_all(&dir).unwrap();
            fs::write(
                dir.join("checkpoints.json"),
                json!({"version": "1", "checkpoints": checkpoints}).to_string(),
            )
            .unwrap();
        }

        fn run(&self, hook: Option<Hook<'_>>) -> PassReport {
            let sources = [self.source()];
            let survey = Survey::take(&sources, std::slice::from_ref(&self.dir));
            assert!(survey.doubts.is_empty(), "{:?}", survey.doubts);
            let policy = Policy {
                read_roots: vec![self.dir.clone()],
                deletion_roots: vec![self.deletion_root.clone()],
                min_retention_secs: 3600,
                delete_undelivered: self.delete_undelivered,
                ..Policy::defaults_for(Platform::windows(r"C:\ProgramData").unwrap())
            };
            let policies = [SourcePolicy {
                id: "app".into(),
                retention_secs: self.retention_secs,
                max_line_bytes: FingerprintSettings::default().max_line_bytes as u64,
                delete_outside_root: true,
            }];
            WinDeleter::new(policy).run(&sources, &policies, &survey, SystemTime::now(), hook)
        }
    }

    fn kept(report: &PassReport, path: &Path) -> Option<Kept> {
        report
            .kept
            .iter()
            .find(|(_, kept, _)| kept == path)
            .map(|(_, _, why)| why.clone())
    }

    /// POSIX delete: the name goes while Vector's handle (read, sharing everything) is still
    /// open, and a new file can take the name at once.
    #[test]
    fn a_delivered_file_is_deleted_while_vector_still_holds_it() {
        let host = Host::new("delete");
        let file = host.file("done.log", b"first line\nsecond line\n");
        host.delivered(&[&file]);
        let vector = OpenOptions::new()
            .read(true)
            .share_mode(FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE)
            .open(&file)
            .unwrap();
        let report = host.run(None);
        assert_eq!(
            report.deleted,
            vec![("app".to_string(), file.clone())],
            "{report:?}"
        );
        assert!(
            !file.exists(),
            "the name is gone while Vector's handle is open"
        );
        fs::write(&file, b"a new file under the old name\n").unwrap();
        drop(vector);
        fs::remove_dir_all(&host.dir).unwrap();
    }

    /// A process that writes the file (sharing read and write, or everything, as `std` does)
    /// makes the open a sharing violation: the file is kept.
    #[test]
    fn a_file_open_for_writing_is_kept() {
        let host = Host::new("writer");
        let file = host.file("busy.log", b"first line\n");
        host.delivered(&[&file]);
        for share in [
            FILE_SHARE_READ | FILE_SHARE_WRITE,
            FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
        ] {
            let writer = OpenOptions::new()
                .append(true)
                .share_mode(share)
                .open(&file)
                .unwrap();
            let report = host.run(None);
            assert_eq!(
                kept(&report, &file),
                Some(Kept::OpenForWriting),
                "{report:?}"
            );
            assert!(file.exists());
            drop(writer);
        }
        // Without the writer it goes.
        assert_eq!(host.run(None).deleted.len(), 1);
        fs::remove_dir_all(&host.dir).unwrap();
    }

    /// The delivery-bound retention on Windows: a delivered file goes after the quiet period
    /// (one hour here), not after the retention; an undelivered one stays for the retention and
    /// goes after it, reported with why; the policy's switch keeps it; a writer keeps it.
    #[test]
    fn delivered_files_go_after_the_quiet_period_and_undelivered_after_the_retention() {
        let mut host = Host::new("principle");
        let hour = Duration::from_secs(3600);
        let quiet = host.aged("quiet.log", b"delivered, quiet\n", 2 * hour);
        let recent = host.aged("recent.log", b"delivered, recent\n", hour / 2);
        let young = host.aged("young.log", b"not delivered, young\n", 2 * DAY);
        let old = host.aged("old.log", b"not delivered, old\n", 40 * DAY);
        let mut long = b"short first line\n".to_vec();
        long.extend(vec![b'x'; FingerprintSettings::default().max_line_bytes]);
        long.push(b'\n');
        let long_young = host.aged("long-young.log", &long, 2 * DAY);
        long[0] = b'S';
        let long_old = host.aged("long-old.log", &long, 40 * DAY);
        host.delivered(&[&quiet, &recent, &long_young, &long_old]);
        let report = host.run(None);
        assert_eq!(
            report.deleted,
            vec![("app".to_string(), quiet.clone())],
            "{report:?}"
        );
        assert_eq!(kept(&report, &recent), Some(Kept::ChangedRecently));
        assert_eq!(kept(&report, &young), Some(Kept::NoReadPosition));
        assert_eq!(kept(&report, &long_young), Some(Kept::LineTooLong));
        let mut expired: Vec<_> = report.expired.iter().map(|e| e.path.clone()).collect();
        expired.sort();
        let mut want = vec![old.clone(), long_old.clone()];
        want.sort();
        assert_eq!(expired, want, "{report:?}");
        let old_entry = report.expired.iter().find(|e| e.path == old).unwrap();
        assert_eq!(old_entry.size, b"not delivered, old\n".len() as u64);
        assert!(old_entry.age_secs >= 40 * DAY.as_secs() - 60);
        assert_eq!(old_entry.retention_secs, 30 * DAY.as_secs());
        assert!(old_entry.why.contains("no read position"), "{old_entry:?}");
        assert!(old_entry.describe().contains("old.log"));
        let long_entry = report.expired.iter().find(|e| e.path == long_old).unwrap();
        assert!(long_entry.why.contains("max_line_bytes"), "{long_entry:?}");
        assert!(!quiet.exists() && !old.exists() && !long_old.exists());
        assert!(recent.exists() && young.exists() && long_young.exists());

        // The switch off: an undelivered file past its retention stays.
        let kept_old = host.aged("kept-old.log", b"not delivered, kept\n", 40 * DAY);
        host.delete_undelivered = false;
        let report = host.run(None);
        assert!(report.expired.is_empty(), "{report:?}");
        assert_eq!(kept(&report, &kept_old), Some(Kept::NoReadPosition));

        // A writer keeps it too.
        host.delete_undelivered = true;
        let writer = OpenOptions::new()
            .append(true)
            .share_mode(FILE_SHARE_READ | FILE_SHARE_WRITE)
            .open(&kept_old)
            .unwrap();
        let report = host.run(None);
        assert_eq!(kept(&report, &kept_old), Some(Kept::OpenForWriting));
        drop(writer);
        // A retention below the quiet period is raised to it.
        host.retention_secs = 60;
        let half = host.aged("half-hour.log", b"not delivered, half an hour\n", hour / 2);
        let report = host.run(None);
        assert_eq!(kept(&report, &half), Some(Kept::NoReadPosition));
        assert!(
            report.expired.iter().any(|e| e.path == kept_old),
            "{report:?}"
        );
        fs::remove_dir_all(&host.dir).unwrap();
    }

    #[test]
    fn a_read_only_file_is_kept() {
        let host = Host::new("readonly");
        let file = host.file("locked.log", b"first line\n");
        host.delivered(&[&file]);
        let mut permissions = fs::metadata(&file).unwrap().permissions();
        permissions.set_readonly(true);
        fs::set_permissions(&file, permissions.clone()).unwrap();
        let report = host.run(None);
        assert_eq!(kept(&report, &file), Some(Kept::ReadOnly), "{report:?}");
        assert!(file.exists());
        #[allow(clippy::permissions_set_readonly_false)]
        permissions.set_readonly(false);
        fs::set_permissions(&file, permissions).unwrap();
        fs::remove_dir_all(&host.dir).unwrap();
    }

    /// Try to move `from` to `to` at both stages of a delete, by both kinds of rename (POSIX
    /// semantics first, as `std` does, and `MoveFileExW`): the moves that succeeded.
    fn moves_while_held(host: &Host, from: &Path, to: &Path) -> (PassReport, Vec<String>) {
        use windows_sys::Win32::Storage::FileSystem::MoveFileExW;
        let mut moved = Vec::new();
        let mut hook = |stage: Stage, _: &Path| {
            if fs::rename(from, to).is_ok() {
                moved.push(format!("{stage:?}: std rename"));
                fs::rename(to, from).unwrap();
            }
            let (a, b) = (
                crate::win::handles::wide(from.as_os_str()),
                crate::win::handles::wide(to.as_os_str()),
            );
            // SAFETY: two NUL-terminated wide strings that live across the call.
            if unsafe { MoveFileExW(a.as_ptr(), b.as_ptr(), 0) } != 0 {
                moved.push(format!("{stage:?}: MoveFileExW"));
                fs::rename(to, from).unwrap();
            }
            // The last chance: leave it moved after the checks, as an attacker would.
            if stage == Stage::Checked {
                let _ = fs::rename(from, to);
            }
        };
        let report = host.run(Some(&mut hook));
        (report, moved)
    }

    /// While the delete holds the file, nobody can rename it out of the deletion root (the
    /// handle does not share delete, and a rename needs it): the file goes from its own place.
    #[test]
    fn the_held_file_cannot_be_renamed_out_of_the_root() {
        let host = Host::new("moved");
        let file = host.file("moved.log", b"first line\n");
        host.delivered(&[&file]);
        let elsewhere = host.dir.join("elsewhere");
        fs::create_dir_all(&elsewhere).unwrap();
        let moved = elsewhere.join("moved.log");
        let (report, moves) = moves_while_held(&host, &file, &moved);
        assert!(moves.is_empty(), "renamed while held: {moves:?} {report:?}");
        assert_eq!(
            report.deleted,
            vec![("app".to_string(), file.clone())],
            "{report:?}"
        );
        assert!(!file.exists() && !moved.exists());
        fs::remove_dir_all(&host.dir).unwrap();
    }

    /// Nor can a folder above it be renamed out of the root while the file is held: NTFS refuses
    /// to rename a folder with an open file below it (checked here for the parent and the
    /// grandparent, by both kinds of rename).
    #[test]
    fn the_held_files_folders_cannot_be_renamed_out_of_the_root() {
        for (name, moving) in [("parent", 2), ("grandparent", 1)] {
            let host = Host::at(&format!("moved-{name}"), &["app", "deep"]);
            let file = host.file("inner.log", b"first line\n");
            host.delivered(&[&file]);
            let elsewhere = host.dir.join("elsewhere");
            fs::create_dir_all(&elsewhere).unwrap();
            let folder = host.app.ancestors().nth(2 - moving).unwrap().to_path_buf();
            let target = elsewhere.join(folder.file_name().unwrap());
            let (report, moves) = moves_while_held(&host, &folder, &target);
            assert!(
                moves.is_empty(),
                "{name} renamed while held: {moves:?} {report:?}"
            );
            assert_eq!(
                report.deleted,
                vec![("app".to_string(), file.clone())],
                "{report:?}"
            );
            assert!(!file.exists() && !target.exists());
            fs::remove_dir_all(&host.dir).unwrap();
        }
    }

    /// A second name, made before the survey or between the open and the delete: kept.
    #[test]
    fn a_hard_linked_file_is_kept() {
        let host = Host::new("linked");
        let file = host.file("twice.log", b"first line\n");
        let other = host.dir.join("other-name.log");
        fs::hard_link(&file, &other).unwrap();
        host.delivered(&[&file]);
        let report = host.run(None);
        assert_eq!(kept(&report, &file), Some(Kept::HardLinked), "{report:?}");
        fs::remove_file(&other).unwrap();

        let mut hook = |stage: Stage, path: &Path| {
            if stage == Stage::Opened {
                fs::hard_link(path, &other).unwrap()
            }
        };
        let report = host.run(Some(&mut hook));
        assert_eq!(kept(&report, &file), Some(Kept::HardLinked), "{report:?}");
        assert!(file.exists() && other.exists());
        fs::remove_dir_all(&host.dir).unwrap();
    }
}
