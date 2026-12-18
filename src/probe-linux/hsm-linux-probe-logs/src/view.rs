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
//! not a recursive one, and private: no later mount reaches it, and taking it away takes none away
//! from the root).
//!
//! Where the policy names containers, the read view also holds Docker's containers folder
//! ([`DOCKER_CONTAINERS`]), checked the same way. Beside each container's log it has the container's
//! configuration with its environment (`config.v2.json`, root's, 0600), which Vector's
//! `CAP_DAC_READ_SEARCH` would read. So this bind is *idmapped* (Linux 5.12; with `nosymfollow`
//! 5.14): in it root's group on disk is Vector's group, and root has no id at all. The kernel does
//! not apply the capability to a file whose owner has no id there, so the plain mode bits decide:
//! Vector opens the logs (0640), not the configuration, and lists no folder (0710). Where the kernel
//! or the file system cannot do that, the folder is bound like any root, and a note says so.

use std::ffi::{CStr, CString};
use std::fs;
use std::io::{self, Read};
use std::os::fd::{AsRawFd, FromRawFd, OwnedFd, RawFd};
use std::os::unix::ffi::OsStrExt;
use std::os::unix::fs::{DirBuilderExt, MetadataExt};
use std::os::unix::net::UnixStream;
use std::path::{Path, PathBuf};

use crate::policy::{is_plain_absolute, Policy, ViewKind, DOCKER_CONTAINERS, VIEW_DIR};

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

/// [`check`] for `libc::syscall`.
fn check_syscall(result: libc::c_long) -> io::Result<libc::c_long> {
    if result < 0 {
        Err(io::Error::last_os_error())
    } else {
        Ok(result)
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
    if let Some(folder) = policy.docker_containers() {
        if let Err(why) = open_root(folder) {
            problems.push(format!(
                "Docker's containers folder '{}': {why}; Vector reads no container log",
                folder.display()
            ));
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
    for flags in [libc::MS_PRIVATE, flags] {
        // SAFETY: as above; each call changes only the bind itself.
        let changed = check(unsafe {
            libc::mount(
                std::ptr::null(),
                target.as_ptr(),
                std::ptr::null(),
                flags,
                std::ptr::null(),
            )
        });
        if let Err(error) = changed {
            // SAFETY: a NUL-terminated path; the bind just made is taken away again.
            unsafe { libc::umount2(target.as_ptr(), libc::MNT_DETACH) };
            return Err(error);
        }
    }
    Ok(())
}

/// A user namespace that says what the owners on disk are in an idmapped bind: root's group is
/// Vector's, root itself is nobody. (Vector's own uid is there only because the kernel refuses an
/// empty map.) A namespace needs a process to be made in: a child that lives until its maps are
/// written and the namespace is open.
fn vectors_ids((uid, gid): (u32, u32)) -> io::Result<fs::File> {
    let (mut ours, theirs) = UnixStream::pair()?;
    // SAFETY: the child makes only async-signal-safe calls, on its own copies, and ends in _exit.
    let child = unsafe { libc::fork() };
    if child < 0 {
        return Err(io::Error::last_os_error());
    }
    if child == 0 {
        // SAFETY: as above.
        unsafe {
            libc::close(ours.as_raw_fd());
            let mut error: libc::c_int = 0;
            if libc::unshare(libc::CLONE_NEWUSER) != 0 {
                error = *libc::__errno_location();
            }
            libc::write(
                theirs.as_raw_fd(),
                (&raw const error).cast(),
                size_of::<libc::c_int>(),
            );
            // Returns when the parent closes its end, or is gone.
            let mut byte = 0u8;
            libc::read(theirs.as_raw_fd(), (&raw mut byte).cast(), 1);
            libc::_exit(0);
        }
    }
    drop(theirs);
    let namespace = (|| {
        let mut error = [0; size_of::<libc::c_int>()];
        ours.read_exact(&mut error)?;
        match libc::c_int::from_ne_bytes(error) {
            0 => {}
            error => return Err(io::Error::from_raw_os_error(error)),
        }
        fs::write(format!("/proc/{child}/uid_map"), format!("{uid} {uid} 1"))?;
        fs::write(format!("/proc/{child}/gid_map"), format!("0 {gid} 1"))?;
        fs::File::open(format!("/proc/{child}/ns/user"))
    })();
    drop(ours);
    // SAFETY: waits for the child forked above; its status does not matter.
    while unsafe { libc::waitpid(child, std::ptr::null_mut(), 0) } < 0
        && io::Error::last_os_error().kind() == io::ErrorKind::Interrupted
    {}
    namespace.map_err(|error| io::Error::new(error.kind(), format!("no user namespace: {error}")))
}

/// [`bind`] for Docker's containers folder: read-only and idmapped, so that Vector reads the logs
/// in it and not the containers' configuration (see the module). Nothing is left at `target` when
/// it fails.
fn bind_idmapped(fd: &OwnedFd, target: &Path, vector_user: Option<(u32, u32)>) -> io::Result<()> {
    let vector_user =
        vector_user.ok_or_else(|| io::Error::other("Vector's user does not exist"))?;
    let namespace = vectors_ids(vector_user)?;
    let target = c_path(target.as_os_str().as_bytes())?;
    let failed =
        |call: &str, error: io::Error| io::Error::new(error.kind(), format!("{call}: {error}"));
    // The bind is made detached: a mount gets its id map before anything can use it.
    // SAFETY: a valid descriptor and an empty NUL-terminated path.
    let tree = check_syscall(unsafe {
        libc::syscall(
            libc::SYS_open_tree,
            fd.as_raw_fd(),
            c"".as_ptr(),
            libc::AT_EMPTY_PATH as libc::c_uint | libc::OPEN_TREE_CLONE | libc::OPEN_TREE_CLOEXEC,
        )
    })
    .map_err(|error| failed("open_tree", error))?;
    // SAFETY: the kernel just returned this descriptor; nothing else owns it.
    let tree = unsafe { OwnedFd::from_raw_fd(tree as RawFd) };
    // SAFETY: mount_attr is plain data.
    let mut attr: libc::mount_attr = unsafe { std::mem::zeroed() };
    attr.attr_set = libc::MOUNT_ATTR_IDMAP
        | libc::MOUNT_ATTR_RDONLY
        | libc::MOUNT_ATTR_NOSUID
        | libc::MOUNT_ATTR_NODEV
        | libc::MOUNT_ATTR_NOEXEC
        | libc::MOUNT_ATTR_NOSYMFOLLOW;
    attr.propagation = libc::MS_PRIVATE as _;
    attr.userns_fd = namespace.as_raw_fd() as _;
    // SAFETY: valid descriptors, and the attributes with their size.
    check_syscall(unsafe {
        libc::syscall(
            libc::SYS_mount_setattr,
            tree.as_raw_fd(),
            c"".as_ptr(),
            libc::AT_EMPTY_PATH,
            &raw const attr,
            size_of::<libc::mount_attr>(),
        )
    })
    .map_err(|error| failed("mount_setattr", error))?;
    // SAFETY: a valid descriptor and NUL-terminated paths.
    check_syscall(unsafe {
        libc::syscall(
            libc::SYS_move_mount,
            tree.as_raw_fd(),
            c"".as_ptr(),
            libc::AT_FDCWD,
            target.as_ptr(),
            libc::MOVE_MOUNT_F_EMPTY_PATH,
        )
    })
    .map_err(|error| failed("move_mount", error))?;
    Ok(())
}

/// Check `root` and bind it at its place below `base` with `bind`; `Err` says why it was left out.
fn bind_root(
    base: &Path,
    root: &Path,
    bind: impl FnOnce(&OwnedFd, &Path) -> io::Result<()>,
) -> Result<(), String> {
    let fd = match open_root(root) {
        Ok(Some(fd)) => fd,
        Ok(None) => return Err(format!("{} does not exist: not bound", root.display())),
        Err(why) => return Err(format!("{} not bound: {why}", root.display())),
    };
    let target = base.join(root.strip_prefix("/").unwrap_or(root));
    fs::DirBuilder::new()
        .recursive(true)
        .mode(0o700)
        .create(&target)
        .map_err(|error| format!("cannot create {}: {error}", target.display()))?;
    bind(&fd, &target).map_err(|error| {
        format!(
            "cannot bind {} at {}: {error}",
            root.display(),
            target.display()
        )
    })
}

/// Prepare a view for its unit (see the module): the old one cleared, each root the policy
/// names for it that qualifies bound under `<view_dir>/<kind>/<root>`, and for the read view
/// Docker's containers folder where the policy names containers. `vector_user` is Vector's uid and
/// gid, `None` when the user does not exist. Returns what was left out or bound with less
/// protection, and why; `Err` when the view's own folder cannot be made (nothing is bound then).
pub fn prepare(
    view_dir: &Path,
    kind: ViewKind,
    policy: &Policy,
    vector_user: Option<(u32, u32)>,
) -> Result<Vec<String>, String> {
    let containers = match kind {
        ViewKind::Read => policy.docker_containers(),
        ViewKind::Delete => None,
    };
    prepare_with(view_dir, kind, policy, containers, vector_user)
}

/// [`prepare`] with the containers folder given: the tests use one of their own.
fn prepare_with(
    view_dir: &Path,
    kind: ViewKind,
    policy: &Policy,
    containers: Option<&Path>,
    vector_user: Option<(u32, u32)>,
) -> Result<Vec<String>, String> {
    let mut notes = clear(view_dir, kind);
    let base = view_dir.join(kind.name());
    private_dir(view_dir)?;
    private_dir(&base)?;
    // Before the roots: one of them may be a folder inside it.
    if let Some(folder) = containers {
        let bound = bind_root(&base, folder, |fd, target| {
            let Err(why) = bind_idmapped(fd, target, vector_user) else {
                return Ok(());
            };
            notes.push(format!(
                "{} cannot be limited to the containers' logs ({why}): bound as a plain folder, \
                 so Vector could read the containers' configuration files too",
                folder.display()
            ));
            bind(fd, target, kind)
        });
        notes.extend(bound.err());
    }
    for root in policy.view_roots(kind) {
        notes.extend(bind_root(&base, root, |fd, target| bind(fd, target, kind)).err());
    }
    Ok(notes)
}

/// Where the read view under `view_dir` holds Docker's containers folder.
pub fn container_view(view_dir: &Path) -> PathBuf {
    let folder = Path::new(DOCKER_CONTAINERS);
    view_dir
        .join(ViewKind::Read.name())
        .join(folder.strip_prefix("/").unwrap_or(folder))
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
        let notes = match prepare(&view_dir, ViewKind::Read, &policy, None) {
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

    #[test]
    fn the_containers_folder_has_its_place_in_the_read_view() {
        assert_eq!(
            container_view(Path::new(VIEW_DIR)),
            ViewKind::Read.path_of(Path::new(DOCKER_CONTAINERS))
        );
    }

    /// Vector's uid and gid in the tests below (no such user is needed).
    const VECTOR: (u32, u32) = (64123, 64124);

    /// Run `command` as Vector's unit runs Vector: its own user with CAP_DAC_READ_SEARCH alone.
    /// What it printed, or its error.
    fn as_vector(command: &[&str]) -> Result<String, String> {
        let output = std::process::Command::new("setpriv")
            .args([
                format!("--reuid={}", VECTOR.0),
                format!("--regid={}", VECTOR.1),
            ])
            .args(["--clear-groups", "--no-new-privs"])
            .args(
                ["inh-caps", "ambient-caps", "bounding-set"]
                    .map(|set| format!("--{set}=-all,+dac_read_search")),
            )
            .args(command)
            .env("LC_ALL", "C")
            .output()
            .expect("setpriv (util-linux)");
        if output.status.success() {
            Ok(String::from_utf8(output.stdout).unwrap())
        } else {
            Err(String::from_utf8(output.stderr).unwrap())
        }
    }

    fn mode(path: &Path, mode: u32) {
        use std::os::unix::fs::PermissionsExt;
        fs::set_permissions(path, fs::Permissions::from_mode(mode)).unwrap();
    }

    /// A container's folder as Docker makes it.
    fn container(containers: &Path, id: &str) {
        let folder = containers.join(id);
        fs::create_dir_all(&folder).unwrap();
        for (name, bits) in [("json.log", 0o640), ("config.v2.json", 0o600)] {
            fs::write(folder.join(name), format!("{name} of {id}\n")).unwrap();
            mode(&folder.join(name), bits);
        }
        mode(&folder, 0o710);
        mode(containers, 0o710);
    }

    /// A read view of `containers` alone. `None`, said on stderr, where nothing can be mounted.
    fn view_of(
        view_dir: &Path,
        containers: &Path,
        vector_user: Option<(u32, u32)>,
    ) -> Option<Vec<String>> {
        let policy = Policy {
            read_roots: Vec::new(),
            ..Policy::default()
        };
        let notes = prepare_with(
            view_dir,
            ViewKind::Read,
            &policy,
            Some(containers),
            vector_user,
        )
        .unwrap_or_else(|error| vec![format!("cannot bind: {error}")]);
        if !notes.iter().any(|note| note.contains("cannot bind")) {
            return Some(notes);
        }
        assert!(!must_run(), "no mount here: {notes:?}");
        eprintln!("SKIPPED: no mount here: {notes:?}");
        clear(view_dir, ViewKind::Read);
        None
    }

    /// Through the idmapped bind Vector reads the containers' logs and nothing else: not their
    /// configuration, no list of folders, no link; and it writes nothing.
    #[test]
    #[ignore = "needs root with CAP_SYS_ADMIN (mount); CI: the probe-linux job's root step"]
    fn vector_reads_the_containers_logs_and_not_their_configuration_as_root() {
        let dir = scratch("containers");
        let containers = dir.join("containers");
        container(&containers, "before");
        std::os::unix::fs::symlink("/etc/passwd", containers.join("before/link.log")).unwrap();
        let view_dir = dir.join("view");
        let Some(notes) = view_of(&view_dir, &containers, Some(VECTOR)) else {
            fs::remove_dir_all(&dir).unwrap();
            return;
        };
        if !notes.is_empty() {
            clear(&view_dir, ViewKind::Read);
            fs::remove_dir_all(&dir).unwrap();
            assert!(
                !must_run(),
                "no idmapped mount here (TMPDIR must be on ext4, xfs or btrfs): {notes:?}"
            );
            eprintln!("SKIPPED: no idmapped mount here: {notes:?}");
            return;
        }
        // A container that starts while the view is there.
        container(&containers, "after");
        let bound = view_dir
            .join("read")
            .join(containers.strip_prefix("/").unwrap());
        let path = |below: &str| bound.join(below).to_str().unwrap().to_owned();
        for id in ["before", "after"] {
            assert_eq!(
                as_vector(&["cat", &path(&format!("{id}/json.log"))]),
                Ok(format!("json.log of {id}\n"))
            );
            let config = format!("{id}/config.v2.json");
            let error = as_vector(&["cat", &path(&config)]).unwrap_err();
            assert!(error.contains("Permission denied"), "{error}");
            // The capability does open it where Docker keeps it: the bind is what refuses.
            assert!(as_vector(&["cat", containers.join(&config).to_str().unwrap()]).is_ok());
            let error = as_vector(&["ls", &path(id)]).unwrap_err();
            assert!(error.contains("Permission denied"), "{error}");
        }
        let error = as_vector(&["ls", &path("")]).unwrap_err();
        assert!(error.contains("Permission denied"), "{error}");
        let error = as_vector(&["cat", &path("before/link.log")]).unwrap_err();
        assert!(error.contains("Too many levels"), "{error}");
        assert!(as_vector(&["sh", "-c", "echo x >>\"$0\"", &path("before/json.log")]).is_err());
        // Not even root writes through it.
        assert!(fs::write(bound.join("before/json.log"), b"x").is_err());
        let mounts = fs::read_to_string("/proc/self/mountinfo").unwrap();
        let mount = mounts
            .lines()
            .find(|line| line.split(' ').nth(4) == bound.to_str())
            .unwrap();
        for flag in ["ro", "nosuid", "nodev", "noexec", "nosymfollow", "idmapped"] {
            assert!(
                mount.split([' ', ',']).any(|word| word == flag),
                "no {flag}: {mount}"
            );
        }

        assert_eq!(clear(&view_dir, ViewKind::Read), Vec::<String>::new());
        assert!(!view_dir.join("read").exists());
        assert!(containers.join("before/json.log").exists());
        fs::remove_dir_all(&dir).unwrap();
    }

    /// Where the bind cannot be idmapped (no user for Vector; a file system that cannot, as sysfs)
    /// the folder is bound like a read root, and the note says what that means.
    #[test]
    #[ignore = "needs root with CAP_SYS_ADMIN (mount); CI: the probe-linux job's root step"]
    fn a_containers_folder_that_cannot_be_idmapped_is_bound_plainly_as_root() {
        let dir = scratch("plain");
        let containers = dir.join("containers");
        container(&containers, "one");
        let view_dir = dir.join("view");
        let Some(notes) = view_of(&view_dir, &containers, None) else {
            fs::remove_dir_all(&dir).unwrap();
            return;
        };
        assert_eq!(notes.len(), 1, "{notes:?}");
        assert!(notes[0].contains("user does not exist"), "{notes:?}");
        assert!(notes[0].contains("configuration files too"), "{notes:?}");
        let bound = view_dir
            .join("read")
            .join(containers.strip_prefix("/").unwrap());
        for name in ["one/json.log", "one/config.v2.json"] {
            assert!(as_vector(&["cat", bound.join(name).to_str().unwrap()]).is_ok());
        }
        let error = fs::write(bound.join("one/json.log"), b"x").unwrap_err();
        assert_eq!(error.raw_os_error(), Some(libc::EROFS), "{error}");

        let notes = view_of(&view_dir, Path::new("/sys/kernel"), Some(VECTOR)).unwrap();
        assert_eq!(notes.len(), 1, "{notes:?}");
        assert!(notes[0].contains("mount_setattr"), "{notes:?}");
        assert!(!bound.exists());
        assert!(view_dir.join("read/sys/kernel").read_dir().unwrap().count() > 0);

        // A link in its path is refused, not followed, whatever it would be bound as.
        let link = dir.join("link");
        std::os::unix::fs::symlink(&containers, &link).unwrap();
        let notes = view_of(&view_dir, &link, Some(VECTOR)).unwrap();
        assert!(notes[0].contains("is a link"), "{notes:?}");
        assert!(!view_dir
            .join("read")
            .join(link.strip_prefix("/").unwrap())
            .exists());
        assert_eq!(clear(&view_dir, ViewKind::Read), Vec::<String>::new());
        fs::remove_dir_all(&dir).unwrap();
    }

    /// Docker mounts some containers' /dev/shm below their folder. On a host whose mounts are
    /// shared (systemd's default) such a mount must not reach the view: clearing the view would
    /// then take it away from the running container.
    #[test]
    #[ignore = "needs root with CAP_SYS_ADMIN (mount); CI: the probe-linux job's root step"]
    fn clearing_the_view_leaves_the_mounts_below_the_folder_as_root() {
        let dir = scratch("shared");
        let containers = dir.join("containers");
        container(&containers, "one");
        fs::create_dir(containers.join("one/shm")).unwrap();
        let mount = |args: &[&str]| {
            std::process::Command::new("mount")
                .args(args)
                .status()
                .is_ok_and(|status| status.success())
        };
        let folder = containers.to_str().unwrap();
        if !mount(&["--bind", folder, folder]) || !mount(&["--make-shared", folder]) {
            assert!(!must_run(), "no mount here");
            eprintln!("SKIPPED: no mount here");
            fs::remove_dir_all(&dir).unwrap();
            return;
        }
        let shm = containers.join("one/shm");
        // Idmapped where TMPDIR allows it, then plain.
        for vector_user in [Some(VECTOR), None] {
            view_of(&dir.join("view"), &containers, vector_user).unwrap();
            assert!(mount(&["-t", "tmpfs", "shm", shm.to_str().unwrap()]));
            assert_eq!(mounts_below(&dir.join("view")).unwrap().len(), 1);
            let notes = clear(&dir.join("view"), ViewKind::Read);
            let kept = mounts_below(&shm).unwrap().len();
            // SAFETY: a NUL-terminated path.
            unsafe { libc::umount2(c_path(shm.as_os_str().as_bytes()).unwrap().as_ptr(), 0) };
            assert_eq!((notes, kept), (Vec::new(), 1));
        }
        // SAFETY: a NUL-terminated path.
        unsafe { libc::umount2(c_path(folder.as_bytes()).unwrap().as_ptr(), 0) };
        fs::remove_dir_all(&dir).unwrap();
    }
}
