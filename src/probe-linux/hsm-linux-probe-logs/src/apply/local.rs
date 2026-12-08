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
//! only: not a link, owned by root and not writable by group or others on Linux; not a reparse
//! point, owned by SYSTEM or the Administrators group, with no allow ACE that gives anyone else a
//! write, delete or security right on Windows. The agent's own account counts as an administrator
//! (in production it is root and LocalSystem; the tests run as a user). A folder that fails is
//! reported as not trusted and holds HSM's changes like a file that does not validate.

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

/// The folder's files ([`listing`]) and whether it is trusted (see the module). A folder that
/// cannot be listed is an error.
pub fn snapshot(dir: &Path) -> Result<Snapshot, String> {
    if let Some(why) = untrusted(dir) {
        // Nothing below a folder that is not trusted is read: it may lead anywhere.
        return Ok(Snapshot {
            entries: Vec::new(),
            untrusted: Some(why),
        });
    }
    let entries = listing(dir)?;
    let untrusted = COMPONENT_FOLDERS
        .iter()
        .map(|folder| dir.join(folder))
        .filter(|sub| fs::symlink_metadata(sub).is_ok())
        .chain(entries.iter().map(|entry| entry.path.clone()))
        .find_map(|path| untrusted(&path));
    Ok(Snapshot { entries, untrusted })
}

/// The configuration files Vector loads from `dir`, sorted by path. A missing folder is an error:
/// Vector does not start without it.
pub fn listing(dir: &Path) -> Result<Vec<Entry>, String> {
    let mut entries = Vec::new();
    add_files(dir, &mut entries)?;
    for folder in COMPONENT_FOLDERS {
        let sub = dir.join(folder);
        if fs::metadata(&sub).is_ok_and(|meta| meta.is_dir()) {
            add_files(&sub, &mut entries)?;
        }
    }
    entries.sort_by(|a, b| a.path.cmp(&b.path));
    Ok(entries)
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

fn add_files(dir: &Path, entries: &mut Vec<Entry>) -> Result<(), String> {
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
        // What Vector would open: a link is followed, as Vector follows it (and is not trusted).
        let Ok(meta) = fs::metadata(&path) else {
            continue;
        };
        if !meta.is_file() {
            continue;
        }
        let crc = checksum(&path).map_err(|error| super::io_error("read", &path, error))?;
        entries.push(Entry {
            path,
            len: meta.len(),
            modified: meta.modified().ok(),
            crc,
        });
    }
    Ok(())
}

/// The CRC-64 of a regular file's content (Vector's configuration files are small).
fn checksum(path: &Path) -> std::io::Result<u64> {
    let mut file = fs::File::open(path)?;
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
        let dir = std::env::temp_dir().join(format!("hsm-local-listing-{}", std::process::id()));
        let _ = fs::remove_dir_all(&dir);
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
        let names: Vec<String> = listing(&dir)
            .unwrap()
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
        assert!(listing(&dir).is_err(), "a missing folder is an error");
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
        let before = listing(&dir).unwrap();
        fs::write(&file, "x = 2\n").unwrap();
        fs::File::options()
            .write(true)
            .open(&file)
            .unwrap()
            .set_modified(modified)
            .unwrap();
        let after = listing(&dir).unwrap();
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
    /// file in it. A link is refused when this account may make one.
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
        let linked = dir.join("linked");
        if std::os::windows::fs::symlink_dir(&local, &linked).is_ok() {
            let why = snapshot(&linked).unwrap().untrusted.unwrap();
            assert!(why.contains("is a link"), "{why}");
        } else {
            eprintln!("no symbolic link here (no privilege)");
        }
        fs::remove_dir_all(&dir).unwrap();
    }
}
