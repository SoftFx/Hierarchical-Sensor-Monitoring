//! The views root prepares for the two units before they start: the policy's roots, bound where
//! the units' drop-ins bind them from (`Policy::vector_drop_in`, `Policy::unit_drop_in`).
//!
//! systemd follows links in the paths it binds, and Vector (with `CAP_DAC_READ_SEARCH`) follows
//! the links in the folders it reads. So a user who can replace a root, or plant a link under it,
//! decides what Vector reads and where the helper may write. `hsm-linux-probe-logs --prepare-view
//! read|delete` (`hsm-vector-view.service` and `hsm-linux-probe-logs-view.service`, units of their
//! own that each unit requires: a unit's own commands, `+` ones included, run inside its sandbox,
//! where `/run` is read-only) therefore binds each root under [`VIEW_DIR`] itself:
//!
//! * only a root no other user can replace ([`open_root`]): opened one folder at a time from `/`
//!   without following a link, every folder above it root's and writable by root only, or sticky
//!   with the next folder root's (a sticky folder keeps others from renaming what they do not
//!   own). The root itself may be anyone's: only its parent decides who can replace it;
//! * from the descriptor that check opened (`/proc/self/fd/<n>`), so what is bound is the folder
//!   that was checked, whatever happens to the path afterwards;
//! * `nosymfollow` (Linux 5.10), `nosuid`, `nodev`, `noexec`, and read-only for the read view: no
//!   link under the root is followed, whoever planted it, an application's own included.
//!
//! The binds live while the unit runs (the view unit is part of it: `--clear-view` when it stops). A root that does not
//! qualify is left out and reported; the unit's bind of it is then skipped (`-`), so Vector does not
//! see it and the helper cannot write there. Mounts below a root are not in its bind (a plain bind,
//! not a recursive one).

use std::ffi::{CStr, CString};
use std::fs;
use std::io;
use std::os::fd::{AsRawFd, FromRawFd, OwnedFd, RawFd};
use std::os::unix::ffi::OsStrExt;
use std::os::unix::fs::{DirBuilderExt, MetadataExt};
use std::path::{Path, PathBuf};

use crate::policy::{is_plain_absolute, Policy, ViewKind, VIEW_DIR};

fn c_path(path: &[u8]) -> io::Result<CString> {
    CString::new(path).map_err(|_| io::Error::new(io::ErrorKind::InvalidInput, "NUL in a path"))
}

fn check(result: libc::c_int) -> io::Result<()> {
    if result == 0 {
        Ok(())
    } else {
        Err(io::Error::last_os_error())
    }
}

fn fstat(fd: RawFd) -> io::Result<libc::stat> {
    // SAFETY: stat is plain data that fstat fills.
    let mut stat: libc::stat = unsafe { std::mem::zeroed() };
    // SAFETY: a valid descriptor and a stat to write into.
    check(unsafe { libc::fstat(fd, &mut stat) })?;
    Ok(stat)
}

/// `openat(O_PATH | O_DIRECTORY | O_NOFOLLOW)`: a link is refused (`ENOTDIR`), not followed.
fn open_folder(dirfd: RawFd, name: &CStr) -> io::Result<OwnedFd> {
    // SAFETY: a valid descriptor (or AT_FDCWD) and a NUL-terminated name.
    let fd = unsafe {
        libc::openat(
            dirfd,
            name.as_ptr(),
            libc::O_PATH | libc::O_DIRECTORY | libc::O_NOFOLLOW | libc::O_CLOEXEC,
        )
    };
    if fd < 0 {
        return Err(io::Error::last_os_error());
    }
    // SAFETY: the kernel just returned this descriptor; nothing else owns it.
    Ok(unsafe { OwnedFd::from_raw_fd(fd) })
}

/// Why a user other than root could replace `child` in `parent`, if one could.
pub fn replaceable(parent: &libc::stat, child: &libc::stat) -> Option<&'static str> {
    replaceable_trusting(parent, child, &[0])
}

/// [`replaceable`] with `trusted` standing for root: the tests add their own uid, so the rule is
/// checked on folders a user other than root can make.
fn replaceable_trusting(
    parent: &libc::stat,
    child: &libc::stat,
    trusted: &[u32],
) -> Option<&'static str> {
    if !trusted.contains(&parent.st_uid) {
        return Some("the folder above it is not root's");
    }
    if parent.st_mode & 0o022 == 0 {
        return None;
    }
    if parent.st_mode & libc::S_ISVTX == 0 {
        return Some("the folder above it is writable by others");
    }
    if !trusted.contains(&child.st_uid) {
        return Some("it is not root's, in a sticky folder others write");
    }
    None
}

/// Open `root` as a folder no user but root can replace (see the module): `Ok(None)` when it does
/// not exist, `Err(why)` when it is not such a folder.
pub fn open_root(root: &Path) -> Result<Option<OwnedFd>, String> {
    open_root_trusting(root, &[0])
}

/// [`open_root`] with `trusted` standing for root (see [`replaceable_trusting`]).
pub fn open_root_trusting(root: &Path, trusted: &[u32]) -> Result<Option<OwnedFd>, String> {
    if !is_plain_absolute(root) || root == Path::new("/") {
        return Err("not a plain absolute folder below /".into());
    }
    let slash = c_path(b"/").map_err(|error| error.to_string())?;
    let mut fd = open_folder(libc::AT_FDCWD, &slash).map_err(|error| format!("/: {error}"))?;
    let mut stat = fstat(fd.as_raw_fd()).map_err(|error| format!("/: {error}"))?;
    let mut walked = PathBuf::from("/");
    for part in root.iter().skip(1) {
        walked.push(part);
        let name = c_path(part.as_bytes()).map_err(|error| error.to_string())?;
        let child = match open_folder(fd.as_raw_fd(), &name) {
            Ok(child) => child,
            Err(error) if error.raw_os_error() == Some(libc::ENOENT) => return Ok(None),
            Err(error) if matches!(error.raw_os_error(), Some(libc::ENOTDIR | libc::ELOOP)) => {
                return Err(format!("{} is a link or not a folder", walked.display()));
            }
            Err(error) => return Err(format!("{}: {error}", walked.display())),
        };
        let child_stat =
            fstat(child.as_raw_fd()).map_err(|error| format!("{}: {error}", walked.display()))?;
        if let Some(why) = replaceable_trusting(&stat, &child_stat, trusted) {
            return Err(format!(
                "another user could replace {}: {why}",
                walked.display()
            ));
        }
        fd = child;
        stat = child_stat;
    }
    Ok(Some(fd))
}

/// Every root of the policy that its view leaves out, as one problem each.
pub fn root_problems(policy: &Policy) -> Vec<String> {
    let mut problems = Vec::new();
    for (kind, what, effect) in [
        (ViewKind::Read, "readRoots", "Vector does not see it"),
        (
            ViewKind::Delete,
            "deletionRoots",
            "nothing is deleted in it",
        ),
    ] {
        for root in policy.view_roots(kind) {
            if let Err(why) = open_root(root) {
                problems.push(format!(
                    "{what} '{}' of {}: {why}; {effect}",
                    root.display(),
                    crate::policy::DEFAULT_PATH
                ));
            }
        }
    }
    problems
}

/// The mount points at or below `base`, deepest first, from `/proc/self/mountinfo`.
fn mounts_below(base: &Path) -> io::Result<Vec<PathBuf>> {
    let text = fs::read_to_string("/proc/self/mountinfo")?;
    let mut points: Vec<PathBuf> = text
        .lines()
        .filter_map(|line| line.split(' ').nth(4))
        .map(|point| PathBuf::from(unescape(point)))
        .filter(|point| point.starts_with(base))
        .collect();
    points.sort_by_key(|point| std::cmp::Reverse(point.as_os_str().len()));
    points.dedup();
    Ok(points)
}

/// `\040`-style escapes of mountinfo.
fn unescape(text: &str) -> String {
    let bytes = text.as_bytes();
    let mut out = Vec::with_capacity(bytes.len());
    let mut at = 0;
    while at < bytes.len() {
        if bytes[at] == b'\\' && at + 4 <= bytes.len() {
            let digits = std::str::from_utf8(&bytes[at + 1..at + 4]).unwrap_or("x");
            if let Ok(value) = u8::from_str_radix(digits, 8) {
                out.push(value);
                at += 4;
                continue;
            }
        }
        out.push(bytes[at]);
        at += 1;
    }
    String::from_utf8_lossy(&out).into_owned()
}

/// Remove the empty folders of `dir` and `dir` itself, never crossing into another file system
/// (a mount still there) and never removing anything but an empty folder.
fn remove_empty_folders(dir: &Path, dev: u64) {
    if let Ok(entries) = fs::read_dir(dir) {
        for entry in entries.flatten() {
            let path = entry.path();
            if let Ok(metadata) = fs::symlink_metadata(&path) {
                if metadata.is_dir() && metadata.dev() == dev {
                    remove_empty_folders(&path, dev);
                }
            }
        }
    }
    let _ = fs::remove_dir(dir);
}

/// Take a view away: unmount every bind under it, then remove its (empty) folders.
pub fn clear(view_dir: &Path, kind: ViewKind) -> Vec<String> {
    let base = view_dir.join(kind.name());
    let mut notes = Vec::new();
    match mounts_below(&base) {
        Ok(points) => {
            for point in points {
                let Ok(name) = c_path(point.as_os_str().as_bytes()) else {
                    continue;
                };
                // SAFETY: a NUL-terminated path.
                if let Err(error) = check(unsafe { libc::umount2(name.as_ptr(), libc::MNT_DETACH) })
                {
                    notes.push(format!("cannot unmount {}: {error}", point.display()));
                }
            }
        }
        Err(error) => notes.push(format!("cannot read /proc/self/mountinfo: {error}")),
    }
    if let Ok(metadata) = fs::symlink_metadata(&base) {
        if metadata.is_dir() {
            remove_empty_folders(&base, metadata.dev());
        }
    }
    notes
}

/// A folder only root uses: created 0700 when missing; an existing one must be a folder of
/// root's, not a link.
fn private_dir(path: &Path) -> Result<(), String> {
    match fs::DirBuilder::new().mode(0o700).create(path) {
        Ok(()) => {}
        Err(error) if error.kind() == io::ErrorKind::AlreadyExists => {}
        Err(error) => return Err(format!("cannot create {}: {error}", path.display())),
    }
    let metadata =
        fs::symlink_metadata(path).map_err(|error| format!("{}: {error}", path.display()))?;
    if !metadata.is_dir() || metadata.uid() != 0 || metadata.mode() & 0o022 != 0 {
        return Err(format!(
            "{} is not a folder only root writes",
            path.display()
        ));
    }
    Ok(())
}

/// Bind the folder `fd` was opened as at `target`, following no link, read-only for the read view.
fn bind(fd: &OwnedFd, target: &Path, kind: ViewKind) -> io::Result<()> {
    let source = c_path(format!("/proc/self/fd/{}", fd.as_raw_fd()).as_bytes())?;
    let target = c_path(target.as_os_str().as_bytes())?;
    // SAFETY: NUL-terminated paths; no file system type or data for a bind.
    check(unsafe {
        libc::mount(
            source.as_ptr(),
            target.as_ptr(),
            std::ptr::null(),
            libc::MS_BIND,
            std::ptr::null(),
        )
    })?;
    let mut flags = libc::MS_REMOUNT
        | libc::MS_BIND
        | libc::MS_NOSYMFOLLOW
        | libc::MS_NOSUID
        | libc::MS_NODEV
        | libc::MS_NOEXEC;
    if kind == ViewKind::Read {
        flags |= libc::MS_RDONLY;
    }
    // SAFETY: as above; the remount changes only the bind's own flags.
    let remount = check(unsafe {
        libc::mount(
            std::ptr::null(),
            target.as_ptr(),
            std::ptr::null(),
            flags,
            std::ptr::null(),
        )
    });
    if let Err(error) = remount {
        // SAFETY: a NUL-terminated path; the bind just made is taken away again.
        unsafe { libc::umount2(target.as_ptr(), libc::MNT_DETACH) };
        return Err(error);
    }
    Ok(())
}

/// Prepare a view for its unit (see the module): the old one cleared, each root the policy
/// names for it that qualifies bound under `<view_dir>/<kind>/<root>`. Returns what was left out
/// and why; `Err` when the view's own folder cannot be made (nothing is bound then).
pub fn prepare(view_dir: &Path, kind: ViewKind, policy: &Policy) -> Result<Vec<String>, String> {
    let mut notes = clear(view_dir, kind);
    let base = view_dir.join(kind.name());
    private_dir(view_dir)?;
    private_dir(&base)?;
    for root in policy.view_roots(kind) {
        let fd = match open_root(root) {
            Ok(Some(fd)) => fd,
            Ok(None) => {
                notes.push(format!("{} does not exist: not bound", root.display()));
                continue;
            }
            Err(why) => {
                notes.push(format!("{} not bound: {why}", root.display()));
                continue;
            }
        };
        let target = base.join(root.strip_prefix("/").unwrap_or(root));
        if let Err(error) = fs::DirBuilder::new()
            .recursive(true)
            .mode(0o700)
            .create(&target)
        {
            notes.push(format!("cannot create {}: {error}", target.display()));
            continue;
        }
        if let Err(error) = bind(&fd, &target, kind) {
            notes.push(format!(
                "cannot bind {} at {}: {error}",
                root.display(),
                target.display()
            ));
        }
    }
    Ok(notes)
}

/// [`prepare`] and [`clear`] under [`VIEW_DIR`], for the units.
pub fn default_dir() -> &'static Path {
    Path::new(VIEW_DIR)
}

#[cfg(test)]
mod tests {
    use super::*;

    fn stat(uid: u32, mode: u32) -> libc::stat {
        // SAFETY: plain data.
        let mut stat: libc::stat = unsafe { std::mem::zeroed() };
        stat.st_uid = uid;
        stat.st_mode = libc::S_IFDIR | mode;
        stat
    }

    /// Who can replace a folder: anyone who writes its parent, unless the parent is sticky and
    /// both are root's.
    #[test]
    fn a_folder_is_safe_only_when_no_other_user_can_replace_it() {
        assert_eq!(replaceable(&stat(0, 0o755), &stat(1000, 0o755)), None);
        assert!(replaceable(&stat(1000, 0o755), &stat(0, 0o755)).is_some());
        assert!(replaceable(&stat(0, 0o775), &stat(0, 0o755)).is_some());
        assert!(replaceable(&stat(0, 0o757), &stat(0, 0o755)).is_some());
        // /tmp: sticky, world-writable; only a folder of root's in it is safe.
        assert_eq!(replaceable(&stat(0, 0o1777), &stat(0, 0o755)), None);
        assert!(replaceable(&stat(0, 0o1777), &stat(1000, 0o755)).is_some());
    }

    fn scratch(name: &str) -> PathBuf {
        let dir = std::env::temp_dir().join(format!("hsm-view-{name}-{}", std::process::id()));
        let _ = fs::remove_dir_all(&dir);
        fs::create_dir_all(&dir).unwrap();
        dir
    }

    /// Third review, finding 3: a root whose path is a link (an app user's `rmdir logs; ln -s
    /// /etc logs`) or that does not exist is never opened, and one in a folder of a user other
    /// than root is refused. Runs as any user: the test's own uid stands for root where the
    /// folders it can make are concerned.
    #[test]
    fn a_root_that_is_a_link_is_refused_and_a_missing_one_skipped() {
        // SAFETY: geteuid has no preconditions.
        let me = unsafe { libc::geteuid() };
        let trusted = [0, me];
        let dir = scratch("roots");
        fs::create_dir_all(dir.join("real")).unwrap();
        std::os::unix::fs::symlink("/etc", dir.join("logs")).unwrap();
        std::os::unix::fs::symlink(dir.join("real"), dir.join("up")).unwrap();
        let error = open_root_trusting(&dir.join("logs"), &trusted).unwrap_err();
        assert!(error.contains("is a link"), "{error}");
        let error = open_root_trusting(&dir.join("up/inner"), &trusted).unwrap_err();
        assert!(error.contains("is a link"), "{error}");
        assert!(open_root_trusting(&dir.join("missing/inner"), &trusted)
            .unwrap()
            .is_none());
        assert!(open_root(Path::new("/var/../etc")).is_err());
        assert!(open_root_trusting(&dir.join("real"), &trusted)
            .unwrap()
            .is_some());
        // The temp folder of a user other than root is someone else's to change.
        if me == 0 {
            std::os::unix::fs::chown(&dir, Some(65534), None).unwrap();
        }
        let error = open_root(&dir.join("real")).unwrap_err();
        assert!(error.contains("another user could replace"), "{error}");
        fs::remove_dir_all(&dir).unwrap();
    }

    #[test]
    fn mountinfo_escapes_are_read() {
        assert_eq!(unescape("/run/a\\040b"), "/run/a b");
        assert_eq!(unescape("/plain"), "/plain");
        assert_eq!(unescape("/x\\"), "/x\\");
    }

    /// `HSM_ROOT_TESTS=1` (the probe-linux CI job's root step): a test that cannot do what it
    /// needs fails instead of saying it skipped.
    fn must_run() -> bool {
        std::env::var_os("HSM_ROOT_TESTS").is_some_and(|value| value == "1")
    }

    /// Where a mount is possible (root with CAP_SYS_ADMIN): the view binds a safe root that follows
    /// no link, leaves an unsafe one out, and is taken away without touching the root.
    #[test]
    #[ignore = "needs root with CAP_SYS_ADMIN (mount); CI: the probe-linux job's root step"]
    fn a_view_binds_safe_roots_without_links_and_goes_away_cleanly_as_root() {
        let dir = scratch("prepare");
        let logs = dir.join("logs");
        fs::create_dir_all(logs.join("app")).unwrap();
        fs::write(logs.join("app/a.log"), b"line\n").unwrap();
        std::os::unix::fs::symlink("/etc/hostname", logs.join("app/link.log")).unwrap();
        std::os::unix::fs::symlink("/etc", dir.join("swapped")).unwrap();
        let view_dir = dir.join("view");
        let policy = Policy {
            read_roots: vec![logs.clone(), dir.join("swapped")],
            ..Policy::default()
        };
        let notes = match prepare(&view_dir, ViewKind::Read, &policy) {
            Ok(notes) => notes,
            Err(error) => {
                assert!(!must_run(), "{error}");
                eprintln!("SKIPPED: {error}");
                fs::remove_dir_all(&dir).unwrap();
                return;
            }
        };
        if notes.iter().any(|note| note.contains("cannot bind")) {
            assert!(!must_run(), "no mount here: {notes:?}");
            eprintln!("SKIPPED: no mount here: {notes:?}");
            clear(&view_dir, ViewKind::Read);
            fs::remove_dir_all(&dir).unwrap();
            return;
        }
        let bound = view_dir.join("read").join(logs.strip_prefix("/").unwrap());
        // Ancestors of a temp folder are root's only when the tests run as root.
        let logs_bound = notes
            .iter()
            .all(|note| !note.contains(logs.to_str().unwrap()));
        assert!(logs_bound || !must_run(), "{notes:?}");
        if logs_bound {
            assert_eq!(fs::read(bound.join("app/a.log")).unwrap(), b"line\n");
            let error = fs::read(bound.join("app/link.log")).unwrap_err();
            assert_eq!(error.raw_os_error(), Some(libc::ELOOP), "{error}");
            assert!(fs::write(bound.join("app/new.log"), b"x").is_err());
        }
        assert!(
            notes.iter().any(|note| note.contains("swapped")),
            "{notes:?}"
        );
        let swapped = dir.join("swapped");
        assert!(!view_dir
            .join("read")
            .join(swapped.strip_prefix("/").unwrap())
            .exists());
        assert!(clear(&view_dir, ViewKind::Read).is_empty());
        assert!(!view_dir.join("read").exists());
        assert_eq!(fs::read(logs.join("app/a.log")).unwrap(), b"line\n");
        fs::remove_dir_all(&dir).unwrap();
    }
}
