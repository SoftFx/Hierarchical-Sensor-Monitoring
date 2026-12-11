//! A folder the deletion rule works in, opened so that no link and no swapped folder can send a
//! rename or an unlink elsewhere.
//!
//! The deletion root is opened with `openat2(RESOLVE_NO_SYMLINKS)`, the folder below it with
//! `openat2(RESOLVE_BENEATH | RESOLVE_NO_SYMLINKS)` relative to the root's descriptor, and the
//! kernel's own name for the opened folder (`/proc/self/fd/<n>`) must be the folder asked for.
//!
//! Where `openat2` fails with `ENOSYS` the same open is done as a walk, one name at a time
//! (`openat(O_PATH | O_DIRECTORY | O_NOFOLLOW)` relative to the previous folder, `.` and `..`
//! refused): no link is followed on any step, and nothing but plain names can lead out of the
//! root. That is the case in the helper's own unit: systemd implements `RestrictSUIDSGID=yes` with
//! a seccomp filter that cannot read `openat2`'s `struct open_how`, so it fails every `openat2`
//! with `ENOSYS` (found on Debian 13, systemd 257). `ENOSYS` is also what kernels before 5.6 and
//! container runtimes' filters answer; it is the only error that means "no `openat2`" (glibc falls
//! back on it alone), so any other error of `openat2` stays the answer.
//!
//! Every later step — `fstatat`, `renameat2`, `unlinkat` — names a file relative to that
//! descriptor: replacing the folder, or any folder above it, by a link after it was opened changes
//! nothing about which folder the helper works in.

use std::ffi::{CStr, CString, OsStr};
use std::fs;
use std::io;
use std::os::fd::{AsRawFd, FromRawFd, OwnedFd, RawFd};
use std::os::unix::ffi::OsStrExt;
use std::path::{Path, PathBuf};

use crate::policy::is_plain_absolute;

/// An opened folder and the path it was opened as.
#[derive(Debug)]
pub struct Folder {
    fd: OwnedFd,
    pub path: PathBuf,
}

fn c_name(name: &OsStr) -> io::Result<CString> {
    CString::new(name.as_bytes())
        .map_err(|_| io::Error::new(io::ErrorKind::InvalidInput, "NUL in a name"))
}

/// A single file name: not empty, no `/`, not `.` or `..`.
fn check_name(name: &OsStr) -> io::Result<CString> {
    let bytes = name.as_bytes();
    if bytes.is_empty() || bytes.contains(&b'/') || bytes == b"." || bytes == b".." {
        return Err(io::Error::new(
            io::ErrorKind::InvalidInput,
            "not a single file name",
        ));
    }
    c_name(name)
}

/// How a folder is opened: `openat2`, with the walk where `openat2` is not available; or only one
/// of the two (tests).
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
enum Opener {
    Auto,
    #[cfg(test)]
    Openat2,
    #[cfg(test)]
    Walk,
}

/// Open the folder `path` as `O_PATH | O_DIRECTORY` without following any link: an absolute
/// `path` from `AT_FDCWD`, a relative one `beneath` the folder `dirfd`.
fn open_folder(dirfd: RawFd, path: &Path, beneath: bool, opener: Opener) -> io::Result<OwnedFd> {
    let mut resolve = libc::RESOLVE_NO_SYMLINKS | libc::RESOLVE_NO_MAGICLINKS;
    if beneath {
        resolve |= libc::RESOLVE_BENEATH;
    }
    match opener {
        Opener::Auto => match openat2(dirfd, path, resolve) {
            Err(error) if error.raw_os_error() == Some(libc::ENOSYS) => walk(dirfd, path),
            result => result,
        },
        #[cfg(test)]
        Opener::Openat2 => openat2(dirfd, path, resolve),
        #[cfg(test)]
        Opener::Walk => walk(dirfd, path),
    }
}

/// `openat(O_PATH | O_DIRECTORY | O_NOFOLLOW)` of one name in `dirfd`.
fn open_name(dirfd: RawFd, name: &CStr) -> io::Result<OwnedFd> {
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

/// What `openat2(RESOLVE_NO_SYMLINKS | RESOLVE_NO_MAGICLINKS [| RESOLVE_BENEATH])` does, one name
/// at a time: an absolute `path` from `/`, a relative one from `dirfd`. Every name is opened with
/// `O_NOFOLLOW`, so a link (a magic link too) is `ENOTDIR` or `ELOOP`, as `linked` in
/// `crate::files` expects; `.` and `..` are refused, so no `..` can leave `dirfd` (the paths are
/// plain, none is needed). Mount points are crossed, as `openat2` without `RESOLVE_NO_XDEV` does.
fn walk(dirfd: RawFd, path: &Path) -> io::Result<OwnedFd> {
    let bytes = path.as_os_str().as_bytes();
    if bytes.is_empty() {
        return Err(io::Error::from_raw_os_error(libc::ENOENT));
    }
    let (mut current, rest) = match bytes.strip_prefix(b"/") {
        Some(rest) => (open_name(libc::AT_FDCWD, c"/")?, rest),
        None => (open_name(dirfd, c".")?, bytes),
    };
    // Split on the text: `Path::components` would drop an interior `.` silently. An empty name
    // (a doubled or a trailing `/`) is skipped, as the kernel does.
    for name in rest
        .split(|&byte| byte == b'/')
        .filter(|name| !name.is_empty())
    {
        if name == b"." || name == b".." {
            return Err(io::Error::new(
                io::ErrorKind::InvalidInput,
                format!("'{}' in {}", String::from_utf8_lossy(name), path.display()),
            ));
        }
        current = open_name(current.as_raw_fd(), &c_name(OsStr::from_bytes(name))?)?;
    }
    Ok(current)
}

fn openat2(dirfd: RawFd, path: &Path, resolve: u64) -> io::Result<OwnedFd> {
    let path = c_name(path.as_os_str())?;
    // SAFETY: open_how is plain data; every field is set below.
    let mut how: libc::open_how = unsafe { std::mem::zeroed() };
    how.flags = (libc::O_PATH | libc::O_DIRECTORY | libc::O_CLOEXEC) as u64;
    how.resolve = resolve;
    // SAFETY: openat2(2) with a valid descriptor (or AT_FDCWD), a NUL-terminated path and the
    // size of the open_how it reads.
    let fd = unsafe {
        libc::syscall(
            libc::SYS_openat2,
            dirfd,
            path.as_ptr(),
            &how as *const libc::open_how,
            std::mem::size_of::<libc::open_how>(),
        )
    };
    if fd < 0 {
        return Err(io::Error::last_os_error());
    }
    let fd = RawFd::try_from(fd).map_err(|_| io::Error::other("descriptor out of range"))?;
    // SAFETY: the kernel just returned this descriptor; nothing else owns it.
    Ok(unsafe { OwnedFd::from_raw_fd(fd) })
}

fn check(result: libc::c_int) -> io::Result<()> {
    if result == 0 {
        Ok(())
    } else {
        Err(io::Error::last_os_error())
    }
}

impl Folder {
    /// Open `folder`, which must be `root` or below it (both plain absolute paths).
    pub fn open_beneath(root: &Path, folder: &Path) -> Result<Folder, String> {
        Self::try_open_beneath(root, folder).map_err(|error| {
            format!(
                "cannot open {} beneath {} without links: {error}",
                folder.display(),
                root.display()
            )
        })
    }

    /// [`Folder::open_beneath`] with the system's error: `ELOOP` (or `EXDEV`, `ENOTDIR`) for a
    /// link on the way, `ENOENT` for a name that is gone.
    pub fn try_open_beneath(root: &Path, folder: &Path) -> io::Result<Folder> {
        Self::open_with(root, folder, Opener::Auto)
    }

    fn open_with(root: &Path, folder: &Path, opener: Opener) -> io::Result<Folder> {
        let invalid = |what: String| io::Error::new(io::ErrorKind::InvalidInput, what);
        if !is_plain_absolute(root) || !is_plain_absolute(folder) {
            return Err(invalid(format!(
                "{} or {} is not a plain absolute path",
                root.display(),
                folder.display()
            )));
        }
        let Ok(below) = folder.strip_prefix(root) else {
            return Err(invalid(format!(
                "{} is not below {}",
                folder.display(),
                root.display()
            )));
        };
        let root_fd = open_folder(libc::AT_FDCWD, root, false, opener)?;
        let fd = if below.as_os_str().is_empty() {
            root_fd
        } else {
            open_folder(root_fd.as_raw_fd(), below, true, opener)?
        };
        let real = fs::read_link(format!("/proc/self/fd/{}", fd.as_raw_fd()))?;
        if real != folder {
            return Err(io::Error::other(format!(
                "{} opened as {}",
                folder.display(),
                real.display()
            )));
        }
        Ok(Folder {
            fd,
            path: folder.to_path_buf(),
        })
    }

    /// `fstatat(AT_SYMLINK_NOFOLLOW)` of a name in the folder.
    pub fn stat(&self, name: &OsStr) -> io::Result<libc::stat> {
        let name = check_name(name)?;
        // SAFETY: stat is plain data that fstatat fills.
        let mut stat: libc::stat = unsafe { std::mem::zeroed() };
        // SAFETY: a valid descriptor, a NUL-terminated name and a stat to write into.
        check(unsafe {
            libc::fstatat(
                self.fd.as_raw_fd(),
                name.as_ptr(),
                &mut stat,
                libc::AT_SYMLINK_NOFOLLOW,
            )
        })?;
        Ok(stat)
    }

    /// `renameat2(RENAME_NOREPLACE)` within the folder: never replaces an existing name.
    pub fn rename_noreplace(&self, from: &OsStr, to: &OsStr) -> io::Result<()> {
        let (from, to) = (check_name(from)?, check_name(to)?);
        let fd = self.fd.as_raw_fd();
        // SAFETY: valid descriptors and NUL-terminated names that outlive the call.
        check(unsafe {
            libc::renameat2(fd, from.as_ptr(), fd, to.as_ptr(), libc::RENAME_NOREPLACE)
        })
    }

    /// Open a name in the folder for reading, without following a link and without blocking (a
    /// FIFO is not waited on), not as a controlling terminal.
    pub fn open_read(&self, name: &OsStr) -> io::Result<fs::File> {
        let name = check_name(name)?;
        // SAFETY: a valid descriptor and a NUL-terminated name.
        let fd = unsafe {
            libc::openat(
                self.fd.as_raw_fd(),
                name.as_ptr(),
                libc::O_RDONLY
                    | libc::O_NOFOLLOW
                    | libc::O_NONBLOCK
                    | libc::O_NOCTTY
                    | libc::O_CLOEXEC,
            )
        };
        if fd < 0 {
            return Err(io::Error::last_os_error());
        }
        // SAFETY: the kernel just returned this descriptor; nothing else owns it.
        Ok(fs::File::from(unsafe { OwnedFd::from_raw_fd(fd) }))
    }

    /// `unlinkat` of a file in the folder.
    pub fn unlink(&self, name: &OsStr) -> io::Result<()> {
        let name = check_name(name)?;
        // SAFETY: a valid descriptor and a NUL-terminated name.
        check(unsafe { libc::unlinkat(self.fd.as_raw_fd(), name.as_ptr(), 0) })
    }

    /// `fsync` of the folder itself, so a rename or an unlink in it survives a power loss. The
    /// `O_PATH` descriptor cannot be synced: the folder is opened for reading as `.` relative to
    /// it, which is the same folder whatever its path has become.
    pub fn sync(&self) -> io::Result<()> {
        // SAFETY: a valid descriptor and a NUL-terminated name.
        let fd = unsafe {
            libc::openat(
                self.fd.as_raw_fd(),
                c".".as_ptr(),
                libc::O_RDONLY | libc::O_DIRECTORY | libc::O_NOFOLLOW | libc::O_CLOEXEC,
            )
        };
        if fd < 0 {
            return Err(io::Error::last_os_error());
        }
        // SAFETY: the kernel just returned this descriptor; nothing else owns it.
        fs::File::from(unsafe { OwnedFd::from_raw_fd(fd) }).sync_all()
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn scratch(name: &str) -> PathBuf {
        let dir = std::env::temp_dir().join(format!("hsm-folder-{name}-{}", std::process::id()));
        let _ = fs::remove_dir_all(&dir);
        fs::create_dir_all(&dir).unwrap();
        dir
    }

    #[test]
    fn a_link_anywhere_below_the_root_is_refused() {
        let root = scratch("links");
        fs::create_dir_all(root.join("app")).unwrap();
        fs::create_dir_all(root.join("elsewhere")).unwrap();
        std::os::unix::fs::symlink(root.join("elsewhere"), root.join("link")).unwrap();
        assert!(Folder::open_beneath(&root, &root.join("app")).is_ok());
        assert!(Folder::open_beneath(&root, &root).is_ok());
        assert!(Folder::open_beneath(&root, &root.join("link")).is_err());
        // A root that is itself a link.
        let linked_root = scratch("linked-root");
        let _ = fs::remove_dir(&linked_root);
        std::os::unix::fs::symlink(&root, &linked_root).unwrap();
        assert!(Folder::open_beneath(&linked_root, &linked_root.join("app")).is_err());
        assert!(Folder::open_beneath(&root, Path::new("/etc")).is_err());
        assert!(Folder::open_beneath(&root, &root.join("app/../elsewhere")).is_err());
        let _ = fs::remove_file(&linked_root);
        fs::remove_dir_all(&root).unwrap();
    }

    #[test]
    fn a_folder_swapped_after_it_was_opened_changes_nothing() {
        let root = scratch("swap");
        let app = root.join("app");
        fs::create_dir_all(&app).unwrap();
        fs::write(app.join("a.log"), b"a\n").unwrap();
        let folder = Folder::open_beneath(&root, &app).unwrap();
        // The folder moves away and a link to a folder outside takes its place.
        let outside = scratch("swap-outside");
        fs::write(outside.join("a.log"), b"outside\n").unwrap();
        fs::rename(&app, root.join("moved")).unwrap();
        std::os::unix::fs::symlink(&outside, &app).unwrap();
        folder
            .rename_noreplace(OsStr::new("a.log"), OsStr::new(".a.log.hidden"))
            .unwrap();
        folder.unlink(OsStr::new(".a.log.hidden")).unwrap();
        // The opened folder can still be synced (through `.` of its own descriptor).
        folder.sync().unwrap();
        assert_eq!(fs::read(outside.join("a.log")).unwrap(), b"outside\n");
        assert!(!root.join("moved/a.log").exists());
        assert!(folder.unlink(OsStr::new("../x")).is_err());
        fs::remove_dir_all(&root).unwrap();
        fs::remove_dir_all(&outside).unwrap();
    }

    /// The answer as the callers in `crate::files` and `crate::deletion` classify it.
    fn class(result: &io::Result<Folder>) -> String {
        match result {
            Ok(_) => "ok".into(),
            Err(error) if error.kind() == io::ErrorKind::NotFound => "gone".into(),
            Err(error)
                if matches!(
                    error.raw_os_error(),
                    Some(libc::ELOOP | libc::ENOTDIR | libc::EXDEV)
                ) =>
            {
                "linked".into()
            }
            Err(error) => format!("other {:?}", error.kind()),
        }
    }

    /// A tree with a link at every level, and the answer each (root, folder) must get.
    struct Tree {
        root: PathBuf,
        outside: PathBuf,
        linked_root: PathBuf,
        cases: Vec<(PathBuf, PathBuf, &'static str)>,
    }

    impl Tree {
        fn new(name: &str) -> Tree {
            let root = scratch(&format!("{name}-root"));
            let outside = scratch(&format!("{name}-outside"));
            fs::create_dir_all(root.join("a/b/c")).unwrap();
            fs::write(root.join("a/file"), b"x").unwrap();
            let symlink = |target: &Path, link: PathBuf| std::os::unix::fs::symlink(target, link);
            symlink(&root.join("a"), root.join("link")).unwrap();
            symlink(Path::new("b"), root.join("a/link")).unwrap();
            symlink(Path::new("c"), root.join("a/b/link")).unwrap();
            symlink(&outside, root.join("out")).unwrap();
            let linked_root = PathBuf::from(format!("{}-link", root.display()));
            let _ = fs::remove_file(&linked_root);
            symlink(&root, linked_root.clone()).unwrap();
            // `cwd` in /proc is a magic link (to this process's working folder).
            let magic = PathBuf::from(format!("/proc/{}/cwd", std::process::id()));
            let r = |below: &str| {
                if below.is_empty() {
                    root.clone()
                } else {
                    root.join(below)
                }
            };
            let cases = vec![
                (r(""), r(""), "ok"),
                (r(""), r("a"), "ok"),
                (r(""), r("a/b/c"), "ok"),
                // A link at the first, the second and the last level below the root.
                (r(""), r("link/b"), "linked"),
                (r(""), r("a/link/c"), "linked"),
                (r(""), r("a/b/link"), "linked"),
                (r(""), r("out"), "linked"),
                // A link in the root's own path, and a root that is a link.
                (r("link"), r("link/b"), "linked"),
                (linked_root.clone(), linked_root.join("a"), "linked"),
                (magic.clone(), magic.clone(), "linked"),
                (r(""), r("a/missing"), "gone"),
                (r(""), r("a/missing/deeper"), "gone"),
                (r(""), r("a/file"), "linked"),
                (r(""), r("a/file/x"), "linked"),
                // Not plain, or not below the root: refused before any open.
                (r(""), r("a/../a"), "other InvalidInput"),
                (r(""), r("a/./b"), "other InvalidInput"),
                (r(""), PathBuf::from("/etc"), "other InvalidInput"),
            ];
            Tree {
                root,
                outside,
                linked_root,
                cases,
            }
        }
    }

    impl Drop for Tree {
        fn drop(&mut self) {
            let _ = fs::remove_file(&self.linked_root);
            let _ = fs::remove_dir_all(&self.root);
            let _ = fs::remove_dir_all(&self.outside);
        }
    }

    #[test]
    fn the_walk_gives_the_answer_openat2_gives() {
        let tree = Tree::new("same");
        for (root, folder, expected) in &tree.cases {
            let by_openat2 = class(&Folder::open_with(root, folder, Opener::Openat2));
            let by_walk = class(&Folder::open_with(root, folder, Opener::Walk));
            let what = format!("{} beneath {}", folder.display(), root.display());
            assert_eq!(by_openat2, *expected, "openat2: {what}");
            assert_eq!(by_walk, *expected, "walk: {what}");
        }
        // The walk opens the very folder openat2 opens.
        let by_walk =
            Folder::open_with(&tree.root, &tree.root.join("a/b/c"), Opener::Walk).unwrap();
        let real = fs::read_link(format!("/proc/self/fd/{}", by_walk.fd.as_raw_fd())).unwrap();
        assert_eq!(real, tree.root.join("a/b/c"));
    }

    #[test]
    fn the_walk_refuses_dot_and_dot_dot() {
        let tree = Tree::new("dots");
        let root = open_name(libc::AT_FDCWD, &c_name(tree.root.as_os_str()).unwrap()).unwrap();
        let walk = |path: &str| walk(root.as_raw_fd(), Path::new(path));
        for path in ["..", "a/..", "a/../a", "../x", ".", "./a", "a/./b"] {
            let error = walk(path).unwrap_err();
            assert_eq!(error.kind(), io::ErrorKind::InvalidInput, "{path}");
        }
        assert_eq!(walk("").unwrap_err().kind(), io::ErrorKind::NotFound);
        // Empty names are skipped, as the kernel does.
        assert!(walk("a//b/").is_ok());
        assert!(walk("/").is_ok());
    }

    /// Run `work` on a thread under a seccomp filter that fails every `openat2` with `ENOSYS`, as
    /// systemd's `RestrictSUIDSGID=yes` does in the helper's unit. The filter stays with that
    /// thread.
    fn without_openat2<T: Send + 'static>(work: impl FnOnce() -> T + Send + 'static) -> T {
        std::thread::spawn(move || {
            const LOAD_WORD_ABSOLUTE: u16 = 0x20; // BPF_LD | BPF_W | BPF_ABS
            const JUMP_IF_EQUAL: u16 = 0x15; // BPF_JMP | BPF_JEQ | BPF_K
            const RETURN: u16 = 0x06; // BPF_RET | BPF_K
            let op = |code, jt, jf, k| libc::sock_filter { code, jt, jf, k };
            let mut filter = [
                // seccomp_data.nr is at offset 0.
                op(LOAD_WORD_ABSOLUTE, 0, 0, 0),
                op(JUMP_IF_EQUAL, 0, 1, libc::SYS_openat2 as u32),
                op(RETURN, 0, 0, libc::SECCOMP_RET_ERRNO | libc::ENOSYS as u32),
                op(RETURN, 0, 0, libc::SECCOMP_RET_ALLOW),
            ];
            let program = libc::sock_fprog {
                len: filter.len() as u16,
                filter: filter.as_mut_ptr(),
            };
            // SAFETY: prctl with the documented arguments; the program outlives the call.
            unsafe {
                assert_eq!(libc::prctl(libc::PR_SET_NO_NEW_PRIVS, 1, 0, 0, 0), 0);
                let set = libc::prctl(
                    libc::PR_SET_SECCOMP,
                    libc::SECCOMP_MODE_FILTER,
                    &program as *const libc::sock_fprog,
                );
                assert_eq!(set, 0, "seccomp: {}", io::Error::last_os_error());
            }
            work()
        })
        .join()
        .unwrap()
    }

    #[test]
    fn where_openat2_is_blocked_the_walk_gives_the_same_answers() {
        let tree = Tree::new("blocked");
        let cases = tree.cases.clone();
        let root = tree.root.clone();
        let answers = without_openat2(move || {
            // The filter is in place: openat2 itself is ENOSYS.
            let blocked = Folder::open_with(&root, &root, Opener::Openat2).unwrap_err();
            assert_eq!(blocked.raw_os_error(), Some(libc::ENOSYS));
            cases
                .iter()
                .map(|(root, folder, _)| class(&Folder::try_open_beneath(root, folder)))
                .collect::<Vec<_>>()
        });
        for ((root, folder, expected), answer) in tree.cases.iter().zip(answers) {
            let what = format!("{} beneath {}", folder.display(), root.display());
            assert_eq!(answer, *expected, "{what}");
        }
        // Deletion works through the walked folder.
        let app = tree.root.join("a/b/c");
        fs::write(app.join("x.log"), b"x\n").unwrap();
        let (root, folder) = (tree.root.clone(), app.clone());
        without_openat2(move || {
            let folder = Folder::try_open_beneath(&root, &folder).unwrap();
            folder.unlink(OsStr::new("x.log")).unwrap();
        });
        assert!(!app.join("x.log").exists());
    }
}
