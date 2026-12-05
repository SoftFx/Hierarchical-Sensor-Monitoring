//! Private files written atomically: the log store's write logins for Vector's `file` secret
//! backend (ADR-0026 point 16), and the configuration files Vector reads.
//!
//! A file is created next to its final name with mode 0600 from the first byte (`O_EXCL`, never a
//! wider mode in between), written, flushed to disk and renamed over the old one; the folder is
//! flushed after the rename. A reader sees the old file or the new one, never a part.

use std::fs::{self, File, OpenOptions};
use std::io::{self, Write};
use std::os::unix::fs::OpenOptionsExt;
use std::path::{Path, PathBuf};

use crate::host_config::Secrets;

/// Write `bytes` to `path` atomically with mode 0600.
pub fn write_private(path: &Path, bytes: &[u8]) -> io::Result<()> {
    write_for(path, bytes, None)
}

/// Write `bytes` to `path` atomically: mode 0600, or 0640 with group `group` (Vector's, which
/// reads the file but may not change it).
pub fn write_for(path: &Path, bytes: &[u8], group: Option<u32>) -> io::Result<()> {
    use std::os::fd::AsRawFd;
    let temp = temp_name(path)?;
    let _ = fs::remove_file(&temp);
    let written = (|| {
        let mut file = OpenOptions::new()
            .write(true)
            .create_new(true)
            .mode(if group.is_some() { 0o640 } else { 0o600 })
            .custom_flags(libc::O_NOFOLLOW)
            .open(&temp)?;
        if let Some(group) = group {
            // SAFETY: fchown on a descriptor this function owns; -1 keeps the owner.
            if unsafe { libc::fchown(file.as_raw_fd(), u32::MAX, group) } != 0 {
                return Err(io::Error::last_os_error());
            }
        }
        file.write_all(bytes)?;
        file.sync_all()?;
        fs::rename(&temp, path)?;
        if let Some(folder) = path.parent() {
            File::open(folder)?.sync_all()?;
        }
        Ok(())
    })();
    if written.is_err() {
        let _ = fs::remove_file(&temp);
    }
    written
}

fn temp_name(path: &Path) -> io::Result<PathBuf> {
    let name = path
        .file_name()
        .ok_or_else(|| io::Error::new(io::ErrorKind::InvalidInput, "no file name"))?;
    let mut temp = std::ffi::OsString::from(".");
    temp.push(name);
    temp.push(".tmp");
    Ok(path.with_file_name(temp))
}

/// The secret backend's file: a JSON object of key -> value, what Vector's `file` backend reads.
pub fn render(secrets: &Secrets) -> Vec<u8> {
    serde_json::to_vec_pretty(&secrets.0).unwrap_or_else(|_| b"{}".to_vec())
}

/// Write the logins to `path` (0600, or 0640 for Vector's group; atomically).
pub fn write(path: &Path, secrets: &Secrets, group: Option<u32>) -> io::Result<()> {
    write_for(path, &render(secrets), group)
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::collections::BTreeMap;
    use std::os::unix::fs::PermissionsExt;

    #[test]
    fn logins_are_written_private_and_replace_the_old_ones() {
        let dir = std::env::temp_dir().join(format!("hsm-secrets-{}", std::process::id()));
        fs::create_dir_all(&dir).unwrap();
        let path = dir.join("secrets.json");
        fs::write(&path, b"old").unwrap();
        fs::set_permissions(&path, fs::Permissions::from_mode(0o644)).unwrap();
        let secrets = Secrets(BTreeMap::from([
            ("short_user".to_string(), "writer".to_string()),
            ("short_password".to_string(), "p\"w".to_string()),
        ]));
        write(&path, &secrets, None).unwrap();
        let mode = fs::metadata(&path).unwrap().permissions().mode() & 0o777;
        assert_eq!(mode, 0o600);
        // For Vector's group (here: our own primary group, which we may chown to).
        use std::os::unix::fs::MetadataExt;
        let gid = fs::metadata(&dir).unwrap().gid();
        write(&path, &secrets, Some(gid)).unwrap();
        let metadata = fs::metadata(&path).unwrap();
        assert_eq!(
            (metadata.permissions().mode() & 0o777, metadata.gid()),
            (0o640, gid)
        );
        let back: BTreeMap<String, String> =
            serde_json::from_slice(&fs::read(&path).unwrap()).unwrap();
        assert_eq!(back, secrets.0);
        let left: Vec<_> = fs::read_dir(&dir)
            .unwrap()
            .map(|entry| entry.unwrap().file_name())
            .collect();
        assert_eq!(left, vec![std::ffi::OsString::from("secrets.json")]);
        fs::remove_dir_all(&dir).unwrap();
    }
}
