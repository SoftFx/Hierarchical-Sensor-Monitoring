//! The `local` folder (#2118 part 8, ADR-0026 point 15 as amended): a second `--config-dir` of
//! Vector beside the one HSM writes, for a Vector configuration the host's administrator makes by
//! hand. The agent never writes or deletes in it; it only reads it, to tell how many files it holds,
//! whether anybody but the administrators could have written them, and whether they changed since
//! it last judged them. What it lists is what Vector 0.63 loads of a configuration folder (checked
//! against the bundled binary): the files named `*.toml`, `*.yaml`, `*.yml` and `*.json` in it and
//! in its component folders (`sources`, `transforms`, `sinks`, `enrichment_tables`, `tests`).
//! Anything else there Vector ignores, and so does this.
//!
//! **Trust.** Vector runs what the folder holds with the store's write logins in reach, so the
//! folder, its component folders and each of its files must be writable by the administrators
//! only: not a link and no file with a second name (a hard link), owned by root and not writable
//! by group or others on Linux; not a reparse point and no file with a second name, owned by
//! SYSTEM, the Administrators group or a member of it (on a Windows client edition an
//! administrator's new file is owned by his own account), with no allow ACE that gives anyone else
//! a write, delete or security right on Windows. The agent's own account counts as an
//! administrator (in production it is root and LocalSystem; the tests run as a user). A folder
//! that fails is reported as not trusted and holds HSM's changes like a file that does not
//! validate. This check is the only judge of the folder's content: the Windows agent's hardening
//! of its state folder secures `local` itself and never walks into it.

use std::fs;
use std::io::Read;
use std::path::{Path, PathBuf};
use std::time::SystemTime;

use crc::{Crc, CRC_64_ECMA_182};

/// The folder's name, beside `config` in the state folder.
pub const DIR: &str = "local";

/// The extensions Vector reads a configuration file by.
const EXTENSIONS: [&str; 4] = ["toml", "yaml", "yml", "json"];

/// The subfolders whose files Vector loads as one component each.
const COMPONENT_FOLDERS: [&str; 5] = [
    "sources",
    "transforms",
    "sinks",
    "enrichment_tables",
    "tests",
];

/// The content fingerprint of a file: an edit that keeps the size and puts the time back still
/// changes it.
const CONTENT_CRC: Crc<u64> = Crc::<u64>::new(&CRC_64_ECMA_182);

/// One configuration file of the folder: its path, size, last change and content checksum. Two
/// listings that differ mean the folder changed (a file added, removed, replaced or edited).
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct Entry {
    pub path: PathBuf,
    pub len: u64,
    pub modified: Option<SystemTime>,
    pub crc: u64,
}

/// What an apply judged the folder by: its files and, when it is not trusted, why. Two snapshots
/// that differ mean the folder must be judged again (a permission fixed is a change too).
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct Snapshot {
    pub entries: Vec<Entry>,
    pub untrusted: Option<String>,
}

/// The configuration files Vector loads from `dir`, sorted by path, and whether the folder is
/// trusted (see the module). Each folder is judged before it is listed and each file before it is
/// opened, and only a regular file is opened, never through a link: as root the agent must not
/// read past `local` (a component folder that links elsewhere) or block on a FIFO or a device.
/// The first thing that is not trusted ends the walk, and a folder that is not trusted lists no
/// file. A folder that is missing or cannot be judged is not trusted (Vector does not start
/// without it); one that cannot be listed or read is an error.
pub fn snapshot(dir: &Path) -> Result<Snapshot, String> {
    let mut entries = Vec::new();
    let untrusted = walk(dir, &mut entries)?;
    if untrusted.is_some() {
        entries.clear();
    }
    entries.sort_by(|a, b| a.path.cmp(&b.path));
    Ok(Snapshot { entries, untrusted })
}

/// Lists `dir` and its component folders into `entries`, judging each before it is read; why it
/// is not trusted, at the first thing that is not.
fn walk(dir: &Path, entries: &mut Vec<Entry>) -> Result<Option<String>, String> {
    if let Some(why) = untrusted(dir) {
        return Ok(Some(why));
    }
    if let Some(why) = add_files(dir, entries)? {
        return Ok(Some(why));
    }
    for folder in COMPONENT_FOLDERS {
        let sub = dir.join(folder);
        if fs::symlink_metadata(&sub)
            .is_err_and(|error| error.kind() == std::io::ErrorKind::NotFound)
        {
            continue;
        }
        if let Some(why) = untrusted(&sub) {
            return Ok(Some(why));
        }
        // Judged above, so not a link: a file of that name is no component folder.
        if !fs::symlink_metadata(&sub).is_ok_and(|meta| meta.is_dir()) {
            continue;
        }
        if let Some(why) = add_files(&sub, entries)? {
            return Ok(Some(why));
        }
    }
    Ok(None)
}

/// Why `path` could have been written by someone other than the administrators, if it could.
#[cfg(unix)]
fn untrusted(path: &Path) -> Option<String> {
    use std::os::unix::fs::MetadataExt;
    let meta = match fs::symlink_metadata(path) {
        Ok(meta) => meta,
        Err(error) => return Some(format!("{} cannot be read: {error}", path.display())),
    };
    // SAFETY: geteuid has no preconditions.
    let own = unsafe { libc::geteuid() };
    if meta.file_type().is_symlink() {
        Some(format!("{} is a link", path.display()))
    } else if meta.uid() != 0 && meta.uid() != own {
        Some(format!(
            "{} is not root's (uid {})",
            path.display(),
            meta.uid()
        ))
    } else if meta.mode() & 0o022 != 0 {
        Some(format!(
            "{} is writable by group or others (mode {:o})",
            path.display(),
            meta.mode() & 0o7777
        ))
    } else if !meta.is_dir() && meta.nlink() > 1 {
        // Its other names may be in a folder anyone writes, as on Windows.
        Some(format!(
            "{} has {} names (a hard link)",
            path.display(),
            meta.nlink()
        ))
    } else {
        None
    }
}

/// Why `path` could have been written by someone other than the administrators, if it could.
#[cfg(windows)]
fn untrusted(path: &Path) -> Option<String> {
    crate::win::policy_file::check_entry(path)
        .err()
        .map(|why| format!("{}: {why}", path.display()))
}

/// Adds the configuration files of `dir` (one folder, already judged) to `entries`; why one is not
/// trusted, at the first that is not.
fn add_files(dir: &Path, entries: &mut Vec<Entry>) -> Result<Option<String>, String> {
    let list = fs::read_dir(dir).map_err(|error| super::io_error("list", dir, error))?;
    for entry in list {
        let entry = entry.map_err(|error| super::io_error("list", dir, error))?;
        let path = entry.path();
        let config = path
            .extension()
            .and_then(|extension| extension.to_str())
            .is_some_and(|extension| EXTENSIONS.contains(&extension.to_ascii_lowercase().as_str()));
        if !config {
            continue;
        }
        // The entry itself, not what a link leads to.
        let Ok(meta) = fs::symlink_metadata(&path) else {
            continue;
        };
        if meta.is_dir() {
            continue;
        }
        if let Some(why) = untrusted(&path) {
            return Ok(Some(why));
        }
        if !meta.is_file() {
            // A FIFO, a device or a socket: Vector would block on it or read garbage.
            return Ok(Some(format!("{} is not a regular file", path.display())));
        }
        let (meta, crc) = read(&path).map_err(|error| super::io_error("read", &path, error))?;
        entries.push(Entry {
            path,
            len: meta.len(),
            modified: meta.modified().ok(),
            crc,
        });
    }
    Ok(None)
}

/// Opens `path` without following a link and without blocking, so a file swapped for a link or a
/// FIFO after it was judged is refused rather than read.
#[cfg(unix)]
fn open_entry(path: &Path) -> std::io::Result<fs::File> {
    use std::os::unix::fs::OpenOptionsExt;
    fs::OpenOptions::new()
        .read(true)
        .custom_flags(libc::O_NOFOLLOW | libc::O_NONBLOCK)
        .open(path)
}

/// Opens `path` itself rather than what a reparse point leads to.
#[cfg(windows)]
fn open_entry(path: &Path) -> std::io::Result<fs::File> {
    use std::os::windows::fs::OpenOptionsExt;
    fs::OpenOptions::new()
        .read(true)
        .custom_flags(windows_sys::Win32::Storage::FileSystem::FILE_FLAG_OPEN_REPARSE_POINT)
        .open(path)
}

/// The metadata and the CRC-64 of a regular file's content (Vector's configuration files are
/// small), both from the one handle.
fn read(path: &Path) -> std::io::Result<(fs::Metadata, u64)> {
    let mut file = open_entry(path)?;
    let meta = file.metadata()?;
    if !meta.is_file() {
        return Err(std::io::Error::new(
            std::io::ErrorKind::InvalidInput,
            "not a regular file",
        ));
    }
    Ok((meta, checksum(&mut file)?))
}

/// The CRC-64 of what `file` holds.
fn checksum(file: &mut fs::File) -> std::io::Result<u64> {
    let mut digest = CONTENT_CRC.digest();
    let mut buffer = [0u8; 8192];
    loop {
        let read = file.read(&mut buffer)?;
        if read == 0 {
            return Ok(digest.finalize());
        }
        digest.update(&buffer[..read]);
    }
}

/// The first error line of what [`super::summary`] made of `vector validate`'s answer: the first of
/// its lines, without the exit code.
pub fn first_error(summary: &str) -> String {
    let message = summary
        .split_once(": ")
        .filter(|(head, _)| head.starts_with("vector validate"))
        .map_or(summary, |(_, rest)| rest);
    message.split("; ").next().unwrap_or(message).to_string()
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn the_listing_has_what_vector_loads_and_nothing_else() {
        let dir = scratch("listing");
        fs::create_dir_all(dir.join("sinks")).unwrap();
        fs::create_dir_all(dir.join("other")).unwrap();
        for name in [
            "a.toml",
            "b.YAML",
            "c.json",
            "readme.txt",
            "sinks/s.yml",
            "other/o.toml",
        ] {
            fs::write(dir.join(name), "x").unwrap();
        }
        let snap = snapshot(&dir).unwrap();
        assert_eq!(snap.untrusted, None);
        let names: Vec<String> = snap
            .entries
            .iter()
            .map(|entry| {
                entry
                    .path
                    .strip_prefix(&dir)
                    .unwrap()
                    .to_string_lossy()
                    .replace('\\', "/")
            })
            .collect();
        assert_eq!(names, ["a.toml", "b.YAML", "c.json", "sinks/s.yml"]);
        fs::remove_dir_all(&dir).unwrap();
        let why = snapshot(&dir).unwrap().untrusted.unwrap();
        assert!(
            why.contains("cannot be read"),
            "a missing folder is not trusted: {why}"
        );
    }

    #[test]
    fn the_first_error_line_drops_the_exit_code_and_the_rest() {
        assert_eq!(
            first_error("vector validate exited 78: duplicate sink id found: out; second line"),
            "duplicate sink id found: out"
        );
        assert_eq!(first_error("cannot list /x: gone"), "cannot list /x: gone");
    }

    fn scratch(name: &str) -> PathBuf {
        let dir = std::env::temp_dir().join(format!("hsm-local-{name}-{}", std::process::id()));
        let _ = fs::remove_dir_all(&dir);
        fs::create_dir_all(&dir).unwrap();
        #[cfg(windows)]
        protect(&dir);
        dir
    }
    /// Only SYSTEM, the Administrators and this account on `dir` and below, as on the agent's state
    /// directory: a %TEMP% may grant others more (here a sandbox's users), which the trust check of
    /// the `local` folder (#2118 part 8) refuses.
    #[cfg(windows)]
    fn protect(dir: &Path) {
        let user = format!(
            "{}\\{}:(OI)(CI)F",
            std::env::var("USERDOMAIN").unwrap(),
            std::env::var("USERNAME").unwrap()
        );
        let status = std::process::Command::new("icacls")
            .arg(dir)
            .args([
                "/inheritance:r",
                "/grant:r",
                "*S-1-5-18:(OI)(CI)F",
                "*S-1-5-32-544:(OI)(CI)F",
                &user,
            ])
            .stdout(std::process::Stdio::null())
            .status()
            .unwrap();
        assert!(status.success(), "icacls {}", dir.display());
    }

    /// An edit that keeps the size and puts the last-change time back is still a change.
    #[test]
    fn an_edit_of_the_same_size_with_its_time_put_back_changes_the_snapshot() {
        let dir = scratch("crc");
        let file = dir.join("a.toml");
        fs::write(&file, "x = 1\n").unwrap();
        let modified = fs::metadata(&file).unwrap().modified().unwrap();
        let before = snapshot(&dir).unwrap().entries;
        fs::write(&file, "x = 2\n").unwrap();
        fs::File::options()
            .write(true)
            .open(&file)
            .unwrap()
            .set_modified(modified)
            .unwrap();
        let after = snapshot(&dir).unwrap().entries;
        assert_eq!(
            (after[0].len, after[0].modified),
            (before[0].len, before[0].modified),
            "the same size and time"
        );
        assert_ne!(after, before, "the content checksum tells them apart");
        fs::remove_dir_all(&dir).unwrap();
    }

    /// A folder of this account's that only it writes is trusted; one that others may write, a
    /// file that others may write and a link are not, each named with why. Runs as any user: its
    /// own account stands for root (see the module).
    #[cfg(unix)]
    #[test]
    fn a_local_folder_others_could_write_is_not_trusted() {
        use std::os::unix::fs::PermissionsExt;
        let dir = scratch("trust");
        let local = dir.join("local");
        fs::create_dir(&local).unwrap();
        fs::set_permissions(&local, fs::Permissions::from_mode(0o750)).unwrap();
        fs::write(local.join("a.toml"), "x = 1\n").unwrap();
        fs::set_permissions(local.join("a.toml"), fs::Permissions::from_mode(0o644)).unwrap();
        assert_eq!(snapshot(&local).unwrap().untrusted, None);

        fs::set_permissions(&local, fs::Permissions::from_mode(0o777)).unwrap();
        let why = snapshot(&local).unwrap().untrusted.unwrap();
        assert!(
            why.contains("writable by group or others (mode 777)"),
            "{why}"
        );
        fs::set_permissions(&local, fs::Permissions::from_mode(0o750)).unwrap();

        fs::set_permissions(local.join("a.toml"), fs::Permissions::from_mode(0o666)).unwrap();
        let why = snapshot(&local).unwrap().untrusted.unwrap();
        assert!(
            why.contains("a.toml is writable by group or others"),
            "{why}"
        );
        fs::set_permissions(local.join("a.toml"), fs::Permissions::from_mode(0o644)).unwrap();

        let target = dir.join("elsewhere.toml");
        fs::write(&target, "y = 1\n").unwrap();
        std::os::unix::fs::symlink(&target, local.join("b.toml")).unwrap();
        let why = snapshot(&local).unwrap().untrusted.unwrap();
        assert!(why.contains("b.toml is a link"), "{why}");
        fs::remove_file(local.join("b.toml")).unwrap();

        let second = dir.join("second-name.toml");
        fs::hard_link(local.join("a.toml"), &second).unwrap();
        let why = snapshot(&local).unwrap().untrusted.unwrap();
        assert!(why.contains("a.toml has 2 names (a hard link)"), "{why}");
        fs::remove_file(&second).unwrap();
        assert_eq!(snapshot(&local).unwrap().untrusted, None);

        let linked = dir.join("linked");
        std::os::unix::fs::symlink(&local, &linked).unwrap();
        let snap = snapshot(&linked).unwrap();
        assert!(snap.entries.is_empty(), "nothing below a link is read");
        assert!(snap.untrusted.unwrap().contains("is a link"));

        // SAFETY: geteuid has no preconditions.
        if unsafe { libc::geteuid() } == 0 {
            // As root (the Docker run): a folder of another user is not trusted.
            std::os::unix::fs::chown(&local, Some(1000), None).unwrap();
            let why = snapshot(&local).unwrap().untrusted.unwrap();
            assert!(why.contains("is not root's (uid 1000)"), "{why}");
        }
        fs::remove_dir_all(&dir).unwrap();
    }

    /// Unelevated: a folder in this account's temp folder (SYSTEM, the Administrators and this
    /// account) is trusted; a write ACE for the Users group makes it not, and so does one on a
    /// file in it. A link (a junction without the privilege of a symbolic link) is refused.
    #[cfg(windows)]
    #[test]
    fn a_local_folder_others_could_write_is_not_trusted() {
        let dir = scratch("trust");
        let local = dir.join("local");
        fs::create_dir(&local).unwrap();
        fs::write(local.join("a.toml"), "x = 1\n").unwrap();
        assert_eq!(snapshot(&local).unwrap().untrusted, None);
        let icacls = |path: &Path, args: &[&str]| {
            let status = std::process::Command::new("icacls")
                .arg(path)
                .args(args)
                .stdout(std::process::Stdio::null())
                .status()
                .unwrap();
            assert!(status.success(), "icacls {args:?}");
        };
        // BUILTIN\Users may write the folder.
        icacls(&local, &["/grant", "*S-1-5-32-545:(W)"]);
        let why = snapshot(&local).unwrap().untrusted.unwrap();
        assert!(why.contains("DACL lets someone other"), "{why}");
        icacls(&local, &["/remove:g", "*S-1-5-32-545"]);
        assert_eq!(snapshot(&local).unwrap().untrusted, None);
        icacls(&local.join("a.toml"), &["/grant", "*S-1-5-32-545:(M)"]);
        let why = snapshot(&local).unwrap().untrusted.unwrap();
        assert!(why.contains("a.toml: its DACL"), "{why}");
        icacls(&local.join("a.toml"), &["/remove:g", "*S-1-5-32-545"]);
        let second = dir.join("second-name.toml");
        fs::hard_link(local.join("a.toml"), &second).unwrap();
        let why = snapshot(&local).unwrap().untrusted.unwrap();
        assert!(
            why.contains("a.toml: it has 2 names (a hard link)"),
            "{why}"
        );
        fs::remove_file(&second).unwrap();
        assert_eq!(snapshot(&local).unwrap().untrusted, None);
        let linked = dir.join("linked");
        link_dir(&local, &linked);
        let why = snapshot(&linked).unwrap().untrusted.unwrap();
        assert!(why.contains("is a link"), "{why}");
        fs::remove_dir(&linked).unwrap();
        fs::remove_dir_all(&dir).unwrap();
    }

    /// A link from `link` to the folder `target`: a symbolic link where this account may make
    /// one, a junction (a reparse point too, which needs no privilege) otherwise.
    #[cfg(windows)]
    fn link_dir(target: &Path, link: &Path) {
        if std::os::windows::fs::symlink_dir(target, link).is_ok() {
            return;
        }
        let status = std::process::Command::new("cmd")
            .args(["/C", "mklink", "/J"])
            .arg(link)
            .arg(target)
            .stdout(std::process::Stdio::null())
            .status()
            .unwrap();
        assert!(status.success(), "mklink /J {}", link.display());
    }

    /// [`walk`] on another thread, failed after 10 s: an open of a FIFO for reading would block
    /// it. What it listed is returned as it stands, before [`snapshot`] would clear it.
    fn walk_within_a_timeout(dir: &Path) -> (Vec<Entry>, String) {
        let dir = dir.to_path_buf();
        let (send, receive) = std::sync::mpsc::channel();
        std::thread::spawn(move || {
            let mut entries = Vec::new();
            let why = walk(&dir, &mut entries);
            let _ = send.send((entries, why));
        });
        let (entries, why) = receive
            .recv_timeout(std::time::Duration::from_secs(10))
            .expect("the walk returns within 10 s");
        (entries, why.unwrap().expect("not trusted"))
    }

    #[cfg(unix)]
    fn mkfifo(path: &Path) {
        use std::os::unix::ffi::OsStrExt;
        let name = std::ffi::CString::new(path.as_os_str().as_bytes()).unwrap();
        // SAFETY: `name` is a NUL-terminated path that outlives the call.
        let result = unsafe { libc::mkfifo(name.as_ptr(), 0o644) };
        assert_eq!(result, 0, "mkfifo {}", path.display());
    }

    /// A component folder that is a link, or that others may write, is judged before it is
    /// listed: nothing in it or behind it is opened. A FIFO and a link to a device are refused
    /// without being opened. The walk is bounded, so a read that blocks fails the test.
    #[cfg(unix)]
    #[test]
    fn a_component_folder_that_leads_elsewhere_or_a_fifo_is_not_read() {
        use std::os::unix::fs::PermissionsExt;
        let dir = scratch("reach");
        let local = dir.join("local");
        fs::create_dir(&local).unwrap();
        fs::set_permissions(&local, fs::Permissions::from_mode(0o750)).unwrap();
        // Where a link would lead: a file and a FIFO, both named as Vector loads them.
        let elsewhere = dir.join("elsewhere");
        fs::create_dir(&elsewhere).unwrap();
        fs::write(elsewhere.join("secret.toml"), "x = 1\n").unwrap();
        mkfifo(&elsewhere.join("pipe.toml"));

        std::os::unix::fs::symlink(&elsewhere, local.join("sources")).unwrap();
        let (entries, why) = walk_within_a_timeout(&local);
        assert!(
            entries.is_empty(),
            "nothing behind the link is read: {entries:?}"
        );
        assert!(why.contains("sources is a link"), "{why}");
        fs::remove_file(local.join("sources")).unwrap();

        let sinks = local.join("sinks");
        fs::create_dir(&sinks).unwrap();
        fs::write(sinks.join("s.toml"), "x = 1\n").unwrap();
        fs::set_permissions(sinks.join("s.toml"), fs::Permissions::from_mode(0o644)).unwrap();
        fs::set_permissions(&sinks, fs::Permissions::from_mode(0o777)).unwrap();
        let (entries, why) = walk_within_a_timeout(&local);
        assert!(entries.is_empty(), "nothing in it is read: {entries:?}");
        assert!(
            why.contains("sinks is writable by group or others"),
            "{why}"
        );
        fs::set_permissions(&sinks, fs::Permissions::from_mode(0o750)).unwrap();

        mkfifo(&local.join("pipe.toml"));
        let (_, why) = walk_within_a_timeout(&local);
        assert!(why.contains("pipe.toml is not a regular file"), "{why}");
        fs::remove_file(local.join("pipe.toml")).unwrap();

        std::os::unix::fs::symlink("/dev/zero", local.join("zero.toml")).unwrap();
        let (_, why) = walk_within_a_timeout(&local);
        assert!(why.contains("zero.toml is a link"), "{why}");
        fs::remove_file(local.join("zero.toml")).unwrap();

        let snap = snapshot(&local).unwrap();
        assert_eq!(snap.untrusted, None, "trusted once each is gone");
        assert_eq!(snap.entries.len(), 1, "{:?}", snap.entries);
        fs::remove_dir_all(&dir).unwrap();
    }

    /// Unelevated: a component folder that is a link (a junction without the privilege of a
    /// symbolic link), or that a write ACE for the Users group opens to others, is judged before
    /// it is listed, so nothing in it or behind it is opened.
    #[cfg(windows)]
    #[test]
    fn a_component_folder_that_leads_elsewhere_or_a_fifo_is_not_read() {
        let dir = scratch("reach");
        let local = dir.join("local");
        fs::create_dir(&local).unwrap();
        let elsewhere = dir.join("elsewhere");
        fs::create_dir(&elsewhere).unwrap();
        fs::write(elsewhere.join("secret.toml"), "x = 1\n").unwrap();
        link_dir(&elsewhere, &local.join("sources"));
        let (entries, why) = walk_within_a_timeout(&local);
        assert!(
            entries.is_empty(),
            "nothing behind the link is read: {entries:?}"
        );
        assert!(why.contains("sources: it is a link"), "{why}");
        fs::remove_dir(local.join("sources")).unwrap();

        let sinks = local.join("sinks");
        fs::create_dir(&sinks).unwrap();
        fs::write(sinks.join("s.toml"), "x = 1\n").unwrap();
        let icacls = |args: &[&str]| {
            let status = std::process::Command::new("icacls")
                .arg(&sinks)
                .args(args)
                .stdout(std::process::Stdio::null())
                .status()
                .unwrap();
            assert!(status.success(), "icacls {args:?}");
        };
        icacls(&["/grant", "*S-1-5-32-545:(W)"]);
        let (entries, why) = walk_within_a_timeout(&local);
        assert!(entries.is_empty(), "nothing in it is read: {entries:?}");
        assert!(why.contains("sinks: its DACL"), "{why}");
        icacls(&["/remove:g", "*S-1-5-32-545"]);

        let snap = snapshot(&local).unwrap();
        assert_eq!(snap.untrusted, None, "trusted once each is gone");
        assert_eq!(snap.entries.len(), 1, "{:?}", snap.entries);
        fs::remove_dir_all(&dir).unwrap();
    }
}
