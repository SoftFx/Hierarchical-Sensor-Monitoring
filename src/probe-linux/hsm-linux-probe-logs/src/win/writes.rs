//! Atomic writes and the agent's Vector state on Windows (#2040, part W2): the Windows
//! [`StateFs`].
//!
//! A file is written to a temp file in its own folder, flushed (`FlushFileBuffers`) and moved over
//! the old one: a reader sees the old file or the new one. The move is a POSIX rename through the
//! temp file's own handle (`FileRenameInfoEx`, `REPLACE_IF_EXISTS | POSIX_SEMANTICS`), which
//! replaces the old file even while a reader holds it open sharing delete (Vector reading its
//! configuration); where the system has no POSIX rename (before Windows 10 1809, or not NTFS) it
//! is `MoveFileExW(REPLACE_EXISTING | WRITE_THROUGH)`, which fails while such a reader is there and
//! is retried by the next pass. A new file inherits its folder's ACL, which the agent sets (step 4:
//! config, incoming and shared readable by Vector, data and metrics its own, staging and
//! `applied.json` not at all). NTFS keeps a moved file's security descriptor, so a file is moved
//! only between folders with the same ACL: Vector's configuration is written in `incoming\` and
//! moved into `config\` (#2113, [`StateFs::move_into`]), never written in staging and moved,
//! which would keep staging's ACL (no access for Vector) in Vector's folder.
//!
//! The layout below `%ProgramData%\HSM\vector` is the portable one (`config\`, `incoming\`,
//! `staging\`, `shared\`, `data\`, `applied.json`) plus `metrics\`, where Vector's `file` sink
//! writes its internal metrics hourly (`metrics-%Y%m%d%H.json`, read by [`crate::win::metrics`]).

use std::fs::{File, OpenOptions};
use std::io::{self, Write};
use std::mem::{offset_of, size_of};
use std::os::windows::fs::OpenOptionsExt;
use std::os::windows::io::AsRawHandle;
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicU64, Ordering};

use serde_json::json;
use windows_sys::Win32::Foundation::{
    ERROR_INVALID_FUNCTION, ERROR_INVALID_PARAMETER, ERROR_NOT_SUPPORTED, GENERIC_WRITE, HANDLE,
};
use windows_sys::Win32::Storage::FileSystem::{
    FileRenameInfoEx, MoveFileExW, SetFileInformationByHandle, DELETE,
    FILE_ATTRIBUTE_REPARSE_POINT, FILE_FLAG_OPEN_REPARSE_POINT, FILE_RENAME_INFO,
    MOVEFILE_REPLACE_EXISTING, MOVEFILE_WRITE_THROUGH,
};

use crate::apply::{base_file_with, StateFs};
use crate::host_config::Secrets;
use crate::win::handles::wide;

/// The metrics file's name template (UTC hours: Vector's `file` sink formats with `strftime`).
pub const METRICS_FILE_TEMPLATE: &str = "metrics-%Y%m%d%H.json";

static TEMP_COUNTER: AtomicU64 = AtomicU64::new(0);

/// Replace `path` with `bytes` atomically (see the module).
pub fn write_atomic(path: &Path, bytes: &[u8]) -> io::Result<()> {
    let folder = path
        .parent()
        .ok_or_else(|| io::Error::new(io::ErrorKind::InvalidInput, "no folder"))?;
    let name = path
        .file_name()
        .ok_or_else(|| io::Error::new(io::ErrorKind::InvalidInput, "no file name"))?;
    let mut temp_name = std::ffi::OsString::from(".");
    temp_name.push(name);
    temp_name.push(format!(
        ".{}-{}.tmp",
        std::process::id(),
        TEMP_COUNTER.fetch_add(1, Ordering::Relaxed)
    ));
    let temp = folder.join(temp_name);
    let written = (|| {
        let mut file = OpenOptions::new()
            .write(true)
            .access_mode(GENERIC_WRITE | DELETE)
            .create_new(true)
            // A link put in the temp file's place is never written through.
            .custom_flags(FILE_FLAG_OPEN_REPARSE_POINT)
            .open(&temp)?;
        file.write_all(bytes)?;
        // FlushFileBuffers.
        file.sync_all()?;
        replace(file, &temp, path)
    })();
    if written.is_err() {
        let _ = std::fs::remove_file(&temp);
    }
    written
}

/// Move the written file `from` over `to` (see the module): the move of a file already flushed.
pub fn move_over(from: &Path, to: &Path) -> io::Result<()> {
    let file = OpenOptions::new()
        .access_mode(DELETE)
        // A link put in the file's place is moved itself, never followed.
        .custom_flags(FILE_FLAG_OPEN_REPARSE_POINT)
        .open(from)?;
    replace(file, from, to)
}

/// Move `file`, open at `from` with `DELETE` access, over `to`: the POSIX rename through its
/// handle, else `MoveFileExW`.
fn replace(file: File, from: &Path, to: &Path) -> io::Result<()> {
    if posix_rename(&file, to)? {
        return Ok(());
    }
    drop(file);
    let from = wide(from.as_os_str());
    let to = wide(to.as_os_str());
    // SAFETY: two NUL-terminated wide strings that live across the call.
    let ok = unsafe {
        MoveFileExW(
            from.as_ptr(),
            to.as_ptr(),
            MOVEFILE_REPLACE_EXISTING | MOVEFILE_WRITE_THROUGH,
        )
    };
    if ok == 0 {
        return Err(io::Error::last_os_error());
    }
    Ok(())
}

/// `FILE_RENAME_FLAG_REPLACE_IF_EXISTS` and `FILE_RENAME_FLAG_POSIX_SEMANTICS`.
const RENAME_REPLACE_IF_EXISTS: u32 = 0x1;
const RENAME_POSIX_SEMANTICS: u32 = 0x2;

/// Rename the open `file` to `to`, replacing it, with POSIX semantics. `Ok(false)`: this system or
/// volume has no POSIX rename.
fn posix_rename(file: &File, to: &Path) -> io::Result<bool> {
    use std::os::windows::ffi::OsStrExt;
    let name: Vec<u16> = to.as_os_str().encode_wide().collect();
    let name_bytes = name.len() * size_of::<u16>();
    let size = offset_of!(FILE_RENAME_INFO, FileName) + name_bytes + size_of::<u16>();
    // u64 words: aligned for the HANDLE inside.
    let mut buffer = vec![0u64; size.div_ceil(size_of::<u64>())];
    let info = buffer.as_mut_ptr().cast::<FILE_RENAME_INFO>();
    // SAFETY: the buffer holds the header and the name with its NUL; it lives across the call.
    let ok = unsafe {
        (*info).Anonymous.Flags = RENAME_REPLACE_IF_EXISTS | RENAME_POSIX_SEMANTICS;
        (*info).RootDirectory = std::ptr::null_mut();
        (*info).FileNameLength = name_bytes as u32;
        std::ptr::copy_nonoverlapping(
            name.as_ptr(),
            std::ptr::addr_of_mut!((*info).FileName).cast::<u16>(),
            name.len(),
        );
        SetFileInformationByHandle(
            file.as_raw_handle() as HANDLE,
            FileRenameInfoEx,
            info.cast(),
            size as u32,
        )
    };
    if ok != 0 {
        return Ok(true);
    }
    let error = io::Error::last_os_error();
    match error.raw_os_error().map(|code| code as u32) {
        Some(ERROR_INVALID_PARAMETER | ERROR_NOT_SUPPORTED | ERROR_INVALID_FUNCTION) => Ok(false),
        _ => Err(error),
    }
}

/// The agent's Vector state (`%ProgramData%\HSM\vector`).
#[derive(Clone, Debug)]
pub struct WinState {
    pub state_dir: PathBuf,
}

impl WinState {
    /// Where Vector's `file` sink writes its internal metrics.
    pub fn metrics_dir(&self) -> PathBuf {
        self.state_dir.join("metrics")
    }

    /// The `file` sink of the base file.
    pub fn metrics_sink(&self) -> serde_json::Value {
        json!({
            "type": "file",
            "inputs": [crate::metrics::METRIC_FILTER_ID],
            "path": self.metrics_dir().join(METRICS_FILE_TEMPLATE),
            "encoding": {"codec": "json"},
            "framing": {"method": "newline_delimited"},
            "buffer": {"type": "memory", "max_events": 1000, "when_full": "drop_newest"}
        })
    }
}

/// A folder that is there and is not a reparse point (a link put there would make the agent
/// write elsewhere).
fn plain_dir(path: &Path) -> Result<(), String> {
    match std::fs::symlink_metadata(path) {
        Ok(metadata) => {
            use std::os::windows::fs::MetadataExt;
            if metadata.file_attributes() & FILE_ATTRIBUTE_REPARSE_POINT != 0 {
                Err(format!("{} is a link: not used", path.display()))
            } else if !metadata.is_dir() {
                Err(format!("{} is not a folder", path.display()))
            } else {
                Ok(())
            }
        }
        Err(error) if error.kind() == io::ErrorKind::NotFound => std::fs::create_dir_all(path)
            .map_err(|error| format!("cannot create {}: {error}", path.display())),
        Err(error) => Err(format!("cannot stat {}: {error}", path.display())),
    }
}

impl StateFs for WinState {
    fn state_dir(&self) -> &Path {
        &self.state_dir
    }

    fn base_file(&self, secrets_file: &Path) -> String {
        base_file_with(&self.data_dir(), secrets_file, self.metrics_sink())
    }

    fn own_dir(&self, path: &Path) -> Result<(), String> {
        plain_dir(path)?;
        // The metrics folder beside the others, before Vector writes there.
        if path == self.state_dir {
            plain_dir(&self.metrics_dir())?;
        }
        Ok(())
    }

    fn prepare_data_dir(&self, path: &Path) -> Result<(), String> {
        plain_dir(path)
    }

    /// The agent's `PrepareVectorState` makes it before every pass, with Vector's read grant; here
    /// it is only made when missing (as in the tests) and a link there is refused.
    fn prepare_local_dir(&self, path: &Path) -> Result<(), String> {
        plain_dir(path)
    }

    fn write_shared(&self, path: &Path, bytes: &[u8]) -> io::Result<()> {
        write_atomic(path, bytes)
    }

    fn write_secrets(&self, path: &Path, secrets: &Secrets) -> io::Result<()> {
        let text = serde_json::to_vec_pretty(&secrets.0).unwrap_or_else(|_| b"{}".to_vec());
        write_atomic(path, &text)
    }

    fn write_private(&self, path: &Path, bytes: &[u8]) -> io::Result<()> {
        write_atomic(path, bytes)
    }

    /// `incoming\` and `config\` have the same ACL (the agent's `PrepareVectorState`, before
    /// every pass), so the moved file reads as one written in `config\`.
    fn move_into(&self, from: &Path, to: &Path) -> io::Result<()> {
        move_over(from, to)
    }

    /// Nothing: Windows has no flush of a folder's entries. A move is as durable as NTFS's
    /// journal makes it, as every write here was before #2113; the fallback move writes through.
    fn sync_dir(&self, _dir: &Path) -> io::Result<()> {
        Ok(())
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::win::handles::tests::scratch;
    use std::fs;

    #[test]
    fn a_write_replaces_the_file_whole_and_leaves_no_temp_file() {
        let dir = scratch("writes");
        let path = dir.join("a.json");
        write_atomic(&path, b"one").unwrap();
        // A reader holding the old file open (sharing delete, as std does) does not stop it.
        let reader = fs::File::open(&path).unwrap();
        write_atomic(&path, b"two").unwrap();
        drop(reader);
        assert_eq!(fs::read(&path).unwrap(), b"two");
        let names: Vec<_> = fs::read_dir(&dir)
            .unwrap()
            .map(|entry| entry.unwrap().file_name())
            .collect();
        assert_eq!(names, vec![std::ffi::OsString::from("a.json")]);
        let state = WinState {
            state_dir: dir.join("vector"),
        };
        state.own_dir(&state.state_dir).unwrap();
        assert!(state.metrics_dir().is_dir());
        let base = state.base_file(&state.secrets_file());
        let value: serde_json::Value = serde_json::from_str(&base).unwrap();
        assert_eq!(value["sinks"]["hsm_metrics"]["type"], "file");
        assert!(value["sinks"]["hsm_metrics"]["path"]
            .as_str()
            .unwrap()
            .ends_with(r"metrics\metrics-%Y%m%d%H.json"));
        // A link in the state folder's place is never written through.
        crate::win::handles::tests::junction(&dir.join("linked"), &dir);
        assert!(state.own_dir(&dir.join("linked")).is_err());
        fs::remove_dir_all(&dir).unwrap();
    }

    /// Vector's configuration is written in `incoming\` and moved into `config\` (#2113): the
    /// move replaces the file Vector holds open and leaves nothing behind.
    #[test]
    fn a_file_written_in_incoming_moves_over_the_one_in_config() {
        let dir = scratch("moves");
        let state = WinState {
            state_dir: dir.join("vector"),
        };
        for folder in [state.config_dir(), state.incoming_dir()] {
            state.own_dir(&folder).unwrap();
        }
        let target = state.config_dir().join("app.json");
        state.write_shared(&target, b"old").unwrap();
        let written = state.incoming_dir().join("app.json");
        state.write_shared(&written, b"new").unwrap();
        let reader = fs::File::open(&target).unwrap();
        state.move_into(&written, &target).unwrap();
        state.sync_dir(&state.config_dir()).unwrap();
        drop(reader);
        assert_eq!(fs::read(&target).unwrap(), b"new");
        assert_eq!(fs::read_dir(state.incoming_dir()).unwrap().count(), 0);
        assert_eq!(fs::read_dir(state.config_dir()).unwrap().count(), 1);
        fs::remove_dir_all(&dir).unwrap();
    }
}
