//! Which files some process holds open for writing (ADR-0026 point 12.4, Linux).
//!
//! A scan of `/proc/<pid>/fd`: every descriptor is matched by the device and inode of the file it
//! points to (a `stat` through the link, which also works for a file renamed or deleted since it
//! was opened), and counted only when `/proc/<pid>/fdinfo/<fd>` says it is open for writing
//! (`O_WRONLY` or `O_RDWR` in its `flags`). Vector keeps a read descriptor on every file it
//! follows, so a plain "is it open" would never let a file go.
//!
//! Fail closed: a process that vanishes or a descriptor closed during the scan is skipped, but any
//! other failure — `/proc` unreadable, a process whose descriptors are refused (the helper lacks
//! `CAP_SYS_PTRACE` or `CAP_DAC_READ_SEARCH`), an `fdinfo` without readable flags — fails the
//! whole scan, and no file is deleted on it.
//!
//! Not covered: a writable shared memory mapping of the file without a descriptor, and a thread
//! created without `CLONE_FILES` (its own descriptor table is only under `/proc/<pid>/task`). Log
//! writers use neither.

use std::collections::HashSet;
use std::fs;
use std::io;
use std::os::unix::fs::MetadataExt;
use std::path::Path;

/// `O_ACCMODE` of `open(2)`: the access mode bits of `fdinfo`'s `flags`.
const O_ACCMODE: u32 = 0o3;

/// A file by (device, inode).
pub type FileId = (u64, u64);

/// The files open for writing at the time of the scan.
#[derive(Clone, Debug, Default)]
pub struct Writers {
    open: HashSet<FileId>,
    /// Descriptors looked at, for the log.
    pub descriptors: usize,
}

impl Writers {
    pub fn holds(&self, file: FileId) -> bool {
        self.open.contains(&file)
    }
}

/// Scan `proc_root` (`/proc`).
pub fn scan(proc_root: &Path) -> Result<Writers, String> {
    let mut writers = Writers::default();
    let entries = fs::read_dir(proc_root)
        .map_err(|error| format!("cannot list {}: {error}", proc_root.display()))?;
    for entry in entries {
        let entry =
            entry.map_err(|error| format!("cannot list {}: {error}", proc_root.display()))?;
        let name = entry.file_name();
        let Some(pid) = name
            .to_str()
            .filter(|n| n.bytes().all(|b| b.is_ascii_digit()))
        else {
            continue;
        };
        scan_process(&proc_root.join(pid), &mut writers)?;
    }
    Ok(writers)
}

/// `true` when the error means the process or descriptor is gone (it exited or closed it).
fn vanished(error: &io::Error) -> bool {
    error.kind() == io::ErrorKind::NotFound || error.raw_os_error() == Some(libc::ESRCH)
}

fn scan_process(process: &Path, writers: &mut Writers) -> Result<(), String> {
    let fd_dir = process.join("fd");
    let descriptors = match fs::read_dir(&fd_dir) {
        Ok(descriptors) => descriptors,
        Err(error) if vanished(&error) => return Ok(()),
        Err(error) => return Err(format!("cannot list {}: {error}", fd_dir.display())),
    };
    for descriptor in descriptors {
        let descriptor = match descriptor {
            Ok(descriptor) => descriptor,
            Err(error) if vanished(&error) => return Ok(()),
            Err(error) => return Err(format!("cannot list {}: {error}", fd_dir.display())),
        };
        writers.descriptors += 1;
        // Through the link: the file itself, wherever it is now.
        let metadata = match fs::metadata(descriptor.path()) {
            Ok(metadata) => metadata,
            Err(error) if vanished(&error) => continue,
            Err(error) => {
                return Err(format!(
                    "cannot stat {}: {error}",
                    descriptor.path().display()
                ))
            }
        };
        if !metadata.is_file() {
            continue;
        }
        let info = process.join("fdinfo").join(descriptor.file_name());
        let text = match fs::read_to_string(&info) {
            Ok(text) => text,
            Err(error) if vanished(&error) => continue,
            Err(error) => return Err(format!("cannot read {}: {error}", info.display())),
        };
        let flags = parse_flags(&text)
            .ok_or_else(|| format!("{} has no readable flags", info.display()))?;
        if flags & O_ACCMODE != 0 {
            writers.open.insert((metadata.dev(), metadata.ino()));
        }
    }
    Ok(())
}

/// The octal `flags:` line of an `fdinfo` file.
pub fn parse_flags(fdinfo: &str) -> Option<u32> {
    fdinfo.lines().find_map(|line| {
        let value = line.strip_prefix("flags:")?;
        u32::from_str_radix(value.trim(), 8).ok()
    })
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::fs::OpenOptions;

    #[test]
    fn flags_are_octal() {
        assert_eq!(
            parse_flags("pos:\t0\nflags:\t0100002\nmnt_id:\t30\n"),
            Some(0o100002)
        );
        assert_eq!(parse_flags("pos:\t0\nflags:\t02100000\n"), Some(0o2100000));
        assert_eq!(parse_flags("pos:\t0\n"), None);
        assert_eq!(parse_flags("flags:\tzz\n"), None);
    }

    fn id(path: &Path) -> FileId {
        let metadata = fs::metadata(path).expect("stat");
        (metadata.dev(), metadata.ino())
    }

    /// This process's own descriptors: a read one is no writer, a write or read-write one is, and
    /// a file renamed after it was opened is still found by its inode.
    #[test]
    fn only_descriptors_open_for_writing_count() {
        let dir = std::env::temp_dir().join(format!("hsm-writers-{}", std::process::id()));
        fs::create_dir_all(&dir).expect("mkdir");
        let (read, write, both, renamed) = (
            dir.join("read.log"),
            dir.join("write.log"),
            dir.join("both.log"),
            dir.join("renamed.log"),
        );
        for path in [&read, &write, &both, &renamed] {
            fs::write(path, b"line\n").expect("write");
        }
        let _reader = fs::File::open(&read).expect("open read");
        let _writer = OpenOptions::new()
            .append(true)
            .open(&write)
            .expect("open write");
        let _both = OpenOptions::new()
            .read(true)
            .write(true)
            .open(&both)
            .expect("open rw");
        let _renamed_writer = OpenOptions::new()
            .append(true)
            .open(&renamed)
            .expect("open renamed");
        let renamed_id = id(&renamed);
        fs::rename(&renamed, dir.join(".renamed.hidden")).expect("rename");

        let writers = scan(Path::new("/proc")).expect("scan");
        assert!(!writers.holds(id(&read)), "a read descriptor is no writer");
        assert!(writers.holds(id(&write)));
        assert!(writers.holds(id(&both)));
        assert!(
            writers.holds(renamed_id),
            "the inode is followed through a rename"
        );
        assert!(writers.descriptors > 0);
        fs::remove_dir_all(&dir).expect("rm");
    }

    #[test]
    fn an_unreadable_proc_fails_the_scan() {
        assert!(scan(Path::new("/nonexistent-proc-root")).is_err());
    }
}
