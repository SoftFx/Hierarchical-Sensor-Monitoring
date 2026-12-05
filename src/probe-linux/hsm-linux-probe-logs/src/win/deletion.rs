//! The deletion rule's delete on Windows (#2040, part W2; ADR-0026 points 11 and 12).
//!
//! The conditions the survey answers are the portable ones ([`crate::rule::check_survey`]); the
//! rest is decided through one handle, which then deletes the file:
//!
//! 1. the file is opened beneath its deletion root without following a link
//!    ([`crate::win::handles`]), with `DELETE | FILE_READ_DATA | FILE_READ_ATTRIBUTES |
//!    SYNCHRONIZE` and a share mode of read and delete only. A process that holds it open for
//!    writing (or without sharing delete) makes the open fail with a sharing violation: a writer,
//!    the file is kept (condition 4). While the handle is open, nobody can open it for writing;
//!    Vector's own handle reads and shares delete, so it never stands in the way;
//! 2. through that handle: the same file (`FILE_ID_INFO`), one link, the size the survey saw and
//!    so Vector's read position, the same modification time and still older than the retention
//!    (never less than the policy's minimum), the same fingerprint, no line at least
//!    `max_line_bytes` long (condition 6), not read-only, and a final path
//!    (`GetFinalPathNameByHandleW`) under the deletion root's own final path;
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
use std::time::{Duration, SystemTime};

use windows_sys::Win32::Foundation::{
    ERROR_ACCESS_DENIED, ERROR_INVALID_FUNCTION, ERROR_INVALID_PARAMETER, ERROR_NOT_SUPPORTED,
    HANDLE,
};
use windows_sys::Win32::Storage::FileSystem::{
    FileDispositionInfoEx, SetFileInformationByHandle, DELETE, FILE_DISPOSITION_FLAG_DELETE,
    FILE_DISPOSITION_FLAG_POSIX_SEMANTICS, FILE_DISPOSITION_INFO_EX, FILE_READ_DATA,
    FILE_SHARE_DELETE, FILE_SHARE_READ,
};

use crate::files::{has_line_of_at_least, FileId, Survey, SurveyedFile};
use crate::fingerprint::{fingerprint_reader, Fingerprint};
use crate::host_config::SourcePolicy;
use crate::platform::{self, PathFlavor};
use crate::policy::Policy;
use crate::rule::{check_survey, Kept, PassReport};
use crate::topology::FileSource;
use crate::win::handles::{final_path, open_file_beneath, open_root, Facts, OpenError};

/// A test seam: called with the open file's path after the open and before the checks through
/// the handle.
pub type AfterOpen<'a> = &'a mut dyn FnMut(&Path);

type ScanKey = (FileId, u64, SystemTime, (i64, i64), u64);

/// What the deletion rule keeps between passes on Windows: only the line scans already done.
pub struct WinDeleter {
    /// The host's policy: deletion roots and the minimum retention, replaced every pass.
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
        mut after_open: Option<AfterOpen<'_>>,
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
            let verdict = check_survey(
                file,
                source,
                policy,
                survey,
                now,
                self.policy.min_retention_secs,
                may_delete,
            )
            .and_then(|()| {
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
                    file,
                    source,
                    policy,
                    &root,
                    &real_root,
                    now,
                    &mut after_open,
                )
            });
            match verdict {
                Ok(()) => report
                    .deleted
                    .push((file.source.clone(), file.path.clone())),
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

    /// Open, re-check through the handle and delete (see the module).
    #[allow(clippy::too_many_arguments)]
    fn delete(
        &mut self,
        file: &SurveyedFile,
        source: &FileSource,
        policy: &SourcePolicy,
        root: &Path,
        real_root: &str,
        now: SystemTime,
        after_open: &mut Option<AfterOpen<'_>>,
    ) -> Result<(), Kept> {
        let error = |what: &str, error: &dyn std::fmt::Display| Kept::Error {
            message: format!("{what} {}: {error}", file.path.display()),
        };
        let mut handle = match open_file_beneath(
            root,
            &file.path,
            DELETE | FILE_READ_DATA,
            FILE_SHARE_READ | FILE_SHARE_DELETE,
        ) {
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
        if let Some(hook) = after_open.as_mut() {
            hook(&file.path);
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
        let retention =
            Duration::from_secs(policy.retention_secs.max(self.policy.min_retention_secs));
        match now.duration_since(facts.modified()) {
            Ok(age) if age > retention => {}
            _ => return Err(Kept::NotOlderThanRetention),
        }
        let surveyed = match &file.fingerprint {
            Ok(Fingerprint::Checksum(checksum)) => *checksum,
            _ => return Err(Kept::NoFingerprint),
        };
        handle
            .seek(SeekFrom::Start(0))
            .map_err(|e| error("cannot read", &e))?;
        let now_fingerprint = fingerprint_reader(&handle, &source.fingerprint)
            .map_err(|e| error("cannot fingerprint", &e))?;
        if now_fingerprint != Fingerprint::Checksum(surveyed) {
            return Err(Kept::ChangedDuringDelete);
        }
        let key = (
            file.id,
            file.size,
            file.modified,
            file.changed,
            policy.max_line_bytes,
        );
        let long = match self.scans.get(&key) {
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
            return Err(Kept::LineTooLong);
        }
        if facts.read_only() {
            return Err(Kept::ReadOnly);
        }
        let real = final_path(&handle).map_err(|e| error("no final path for", &e))?;
        if !platform::is_under(Path::new(&real), Path::new(real_root), PathFlavor::Windows) {
            return Err(Kept::FinalPathOutsideRoot { path: real });
        }
        posix_delete(&handle)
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
    use crate::fingerprint::FingerprintSettings;
    use crate::platform::Platform;
    use crate::win::handles::tests::scratch;
    use serde_json::json;
    use std::fs::{self, File, OpenOptions};
    use std::os::windows::fs::OpenOptionsExt;
    use windows_sys::Win32::Storage::FileSystem::FILE_SHARE_WRITE;

    const DAY: Duration = Duration::from_secs(86_400);

    /// A deletion root with one source, `app`, whose files Vector has read to the end.
    struct Host {
        dir: PathBuf,
        app: PathBuf,
        data: PathBuf,
        deletion_root: PathBuf,
    }

    impl Host {
        fn new(name: &str) -> Host {
            let dir = scratch(name);
            let app = dir.join("logs").join("app");
            fs::create_dir_all(&app).unwrap();
            Host {
                data: dir.join("data"),
                deletion_root: dir.join("logs"),
                app,
                dir,
            }
        }

        /// A file two days old.
        fn file(&self, name: &str, bytes: &[u8]) -> PathBuf {
            let path = self.app.join(name);
            fs::write(&path, bytes).unwrap();
            let file = OpenOptions::new().write(true).open(&path).unwrap();
            file.set_modified(SystemTime::now() - 2 * DAY).unwrap();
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

        fn run(&self, after_open: Option<AfterOpen<'_>>) -> PassReport {
            let sources = [self.source()];
            let survey = Survey::take(&sources, std::slice::from_ref(&self.dir));
            assert!(survey.doubts.is_empty(), "{:?}", survey.doubts);
            let policy = Policy {
                read_roots: vec![self.dir.clone()],
                deletion_roots: vec![self.deletion_root.clone()],
                min_retention_secs: 3600,
                ..Policy::defaults_for(Platform::windows(r"C:\ProgramData").unwrap())
            };
            let policies = [SourcePolicy {
                id: "app".into(),
                retention_secs: 3600,
                max_line_bytes: FingerprintSettings::default().max_line_bytes as u64,
                delete_outside_root: true,
            }];
            WinDeleter::new(policy).run(&sources, &policies, &survey, SystemTime::now(), after_open)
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

    /// The file moved out of the deletion root after the survey (here: between the open and the
    /// checks): its final path says so, and it is kept.
    #[test]
    fn a_file_whose_final_path_left_the_root_is_kept() {
        let host = Host::new("moved");
        let file = host.file("moved.log", b"first line\n");
        host.delivered(&[&file]);
        let elsewhere = host.dir.join("elsewhere");
        fs::create_dir_all(&elsewhere).unwrap();
        let moved = elsewhere.join("moved.log");
        let mut hook = |path: &Path| fs::rename(path, &moved).unwrap();
        let report = host.run(Some(&mut hook));
        match kept(&report, &file) {
            Some(Kept::FinalPathOutsideRoot { path }) => {
                assert!(
                    path.to_lowercase().ends_with(r"elsewhere\moved.log"),
                    "{path}"
                )
            }
            other => panic!("{other:?} {report:?}"),
        }
        assert!(moved.exists());
        fs::remove_dir_all(&host.dir).unwrap();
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

        let mut hook = |path: &Path| fs::hard_link(path, &other).unwrap();
        let report = host.run(Some(&mut hook));
        assert_eq!(kept(&report, &file), Some(Kept::HardLinked), "{report:?}");
        assert!(file.exists() && other.exists());
        fs::remove_dir_all(&host.dir).unwrap();
    }
}
