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
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::{mpsc, Arc};
use std::thread;
use std::time::Duration;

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
        // The flags first: only a descriptor open for writing is followed to its file, so a
        // reader of a hung file system (whose stat would block) is never touched.
        let info = process.join("fdinfo").join(descriptor.file_name());
        let text = match fs::read_to_string(&info) {
            Ok(text) => text,
            Err(error) if vanished(&error) => continue,
            Err(error) => return Err(format!("cannot read {}: {error}", info.display())),
        };
        let flags = parse_flags(&text)
            .ok_or_else(|| format!("{} has no readable flags", info.display()))?;
        if flags & O_ACCMODE == 0 {
            continue;
        }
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
        if metadata.is_file() {
            writers.open.insert((metadata.dev(), metadata.ino()));
        }
    }
    Ok(())
}

/// [`scan`] on a thread, given up after `timeout`: a `stat` through a descriptor of a hung
/// network or FUSE file system blocks and cannot be interrupted. The stuck thread is left, and
/// `running` stays set until it ends; meanwhile every scan with the same flag fails at once rather
/// than start another.
pub fn scan_bounded(
    proc_root: &Path,
    timeout: Duration,
    running: &Arc<AtomicBool>,
) -> Result<Writers, String> {
    if running.swap(true, Ordering::SeqCst) {
        return Err("an earlier writer scan has not finished (a hung file system?)".into());
    }
    let (sender, receiver) = mpsc::channel();
    let root = proc_root.to_path_buf();
    let flag = Arc::clone(running);
    let spawned = thread::Builder::new()
        .name("writer-scan".into())
        .spawn(move || {
            let result = scan(&root);
            flag.store(false, Ordering::SeqCst);
            let _ = sender.send(result);
        });
    if let Err(error) = spawned {
        running.store(false, Ordering::SeqCst);
        return Err(format!("cannot start the writer scan: {error}"));
    }
    receiver.recv_timeout(timeout).unwrap_or_else(|_| {
        Err(format!(
            "the writer scan did not finish within {} s (a hung file system?)",
            timeout.as_secs()
        ))
    })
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
    use std::path::PathBuf;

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

    /// A `/proc` with this process only (a link to its real entry): any user may scan it. The
    /// whole `/proc` needs root (`CAP_SYS_PTRACE` for other users' descriptors), and a refused
    /// process fails the scan by design.
    fn own_proc(name: &str) -> PathBuf {
        let root = std::env::temp_dir().join(format!("hsm-own-proc-{name}-{}", std::process::id()));
        let _ = fs::remove_dir_all(&root);
        fs::create_dir_all(&root).expect("mkdir");
        let pid = std::process::id().to_string();
        std::os::unix::fs::symlink(Path::new("/proc").join(&pid), root.join(&pid)).expect("link");
        root
    }

    struct Opened {
        dir: PathBuf,
        read: FileId,
        write: FileId,
        both: FileId,
        renamed: FileId,
        _files: Vec<fs::File>,
    }

    /// A read descriptor, a write one, a read-write one, and a write one whose file was renamed
    /// after it was opened.
    fn open_files(name: &str) -> Opened {
        let dir =
            std::env::temp_dir().join(format!("hsm-writers-{name}-files-{}", std::process::id()));
        let _ = fs::remove_dir_all(&dir);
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
        let files = vec![
            fs::File::open(&read).expect("open read"),
            OpenOptions::new()
                .append(true)
                .open(&write)
                .expect("open write"),
            OpenOptions::new()
                .read(true)
                .write(true)
                .open(&both)
                .expect("open rw"),
            OpenOptions::new()
                .append(true)
                .open(&renamed)
                .expect("open renamed"),
        ];
        let renamed_id = id(&renamed);
        fs::rename(&renamed, dir.join(".renamed.hidden")).expect("rename");
        Opened {
            read: id(&read),
            write: id(&write),
            both: id(&both),
            renamed: renamed_id,
            dir,
            _files: files,
        }
    }

    fn assert_found(writers: &Writers, opened: &Opened) {
        assert!(
            !writers.holds(opened.read),
            "a read descriptor is no writer"
        );
        assert!(writers.holds(opened.write));
        assert!(writers.holds(opened.both));
        assert!(
            writers.holds(opened.renamed),
            "the inode is followed through a rename"
        );
        assert!(writers.descriptors > 0);
    }

    /// This process's own descriptors: a read one is no writer, a write or read-write one is, and
    /// a file renamed after it was opened is still found by its inode.
    #[test]
    fn only_descriptors_open_for_writing_count() {
        let opened = open_files("own");
        let proc_root = own_proc("own");
        let writers = scan(&proc_root).expect("scan");
        assert_found(&writers, &opened);
        fs::remove_dir_all(&proc_root).expect("rm");
        fs::remove_dir_all(&opened.dir).expect("rm");
    }

    /// The scan the helper runs: every process of the host, which takes root (`CAP_SYS_PTRACE`
    /// for other users' descriptors; without it the scan fails, so nothing is deleted).
    #[test]
    #[ignore = "needs root (other users' /proc/<pid>/fd); CI: the probe-linux job's root step"]
    fn every_process_is_scanned_as_root() {
        let opened = open_files("all");
        let writers = scan(Path::new("/proc")).expect("scan");
        assert_found(&writers, &opened);
        fs::remove_dir_all(&opened.dir).expect("rm");
    }

    #[test]
    fn an_unreadable_proc_fails_the_scan() {
        assert!(scan(Path::new("/nonexistent-proc-root")).is_err());
    }

    /// A scan that blocks is given up on, and the next one fails at once while it is stuck. A
    /// FIFO in place of an `fdinfo` file stands in for a hung file system: reading it blocks.
    #[test]
    fn a_hung_scan_is_given_up_on() {
        let running = Arc::new(AtomicBool::new(false));
        let dir = std::env::temp_dir().join(format!("hsm-writers-hung-{}", std::process::id()));
        let _ = fs::remove_dir_all(&dir);
        fs::create_dir_all(dir.join("1/fd")).unwrap();
        fs::create_dir_all(dir.join("1/fdinfo")).unwrap();
        let fifo = dir.join("1/fdinfo/3");
        let name = std::ffi::CString::new(fifo.to_string_lossy().as_bytes()).unwrap();
        // SAFETY: mkfifo with a NUL-terminated path.
        assert_eq!(unsafe { libc::mkfifo(name.as_ptr(), 0o600) }, 0);
        std::os::unix::fs::symlink("/dev/null", dir.join("1/fd/3")).unwrap();
        let started = std::time::Instant::now();
        let error = scan_bounded(&dir, Duration::from_millis(300), &running).unwrap_err();
        assert!(error.contains("did not finish"), "{error}");
        assert!(started.elapsed() < Duration::from_secs(5));
        let own = own_proc("hung");
        let error = scan_bounded(&own, Duration::from_secs(30), &running).unwrap_err();
        assert!(error.contains("has not finished"), "{error}");
        // Unblock the stuck reader: open the FIFO for writing and close it.
        drop(fs::OpenOptions::new().write(true).open(&fifo).unwrap());
        let deadline = std::time::Instant::now() + Duration::from_secs(10);
        while running.load(Ordering::SeqCst) && std::time::Instant::now() < deadline {
            thread::sleep(Duration::from_millis(20));
        }
        assert!(scan_bounded(&own, Duration::from_secs(30), &running).is_ok());
        fs::remove_dir_all(&dir).unwrap();
        fs::remove_dir_all(&own).unwrap();
    }
}
