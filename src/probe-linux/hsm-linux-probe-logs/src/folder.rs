//! A folder the deletion rule works in, opened so that no link and no swapped folder can send a
//! rename or an unlink elsewhere.
//!
//! The deletion root is opened with `openat2(RESOLVE_NO_SYMLINKS)`, the folder below it with
//! `openat2(RESOLVE_BENEATH | RESOLVE_NO_SYMLINKS)` relative to the root's descriptor, and the
//! kernel's own name for the opened folder (`/proc/self/fd/<n>`) must be the folder asked for.
//! Every later step — `fstatat`, `renameat2`, `unlinkat` — names a file relative to that
//! descriptor: replacing the folder, or any folder above it, by a link after it was opened changes
//! nothing about which folder the helper works in.

use std::ffi::{CString, OsStr};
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
        let root_fd = openat2(
            libc::AT_FDCWD,
            root,
            libc::RESOLVE_NO_SYMLINKS | libc::RESOLVE_NO_MAGICLINKS,
        )?;
        let fd = if below.as_os_str().is_empty() {
            root_fd
        } else {
            openat2(
                root_fd.as_raw_fd(),
                below,
                libc::RESOLVE_BENEATH | libc::RESOLVE_NO_SYMLINKS | libc::RESOLVE_NO_MAGICLINKS,
            )?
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
}
