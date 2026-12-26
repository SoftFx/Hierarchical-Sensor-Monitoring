//! Opening files beneath a root without following any link (#2040, part W2): the Windows twin of
//! `crate::folder`'s `openat2(RESOLVE_BENEATH | RESOLVE_NO_SYMLINKS)`.
//!
//! A path is first checked as text: a plain drive-letter path ([`platform::is_plain_absolute`]: no
//! UNC or `\\?\` path, no alternate data stream, no trailing dot or space, no 8.3 short name, no
//! device name) under the root, compared without case. The root is opened by its path without
//! following a reparse point, and its final path (`GetFinalPathNameByHandleW`) must be the path
//! itself: a junction or symbolic link anywhere above it would show there. Every name below it is
//! then opened relative to the handle of the folder before it (`NtCreateFile` with
//! `RootDirectory` and `FILE_OPEN_REPARSE_POINT`), and a handle whose attributes carry
//! `FILE_ATTRIBUTE_REPARSE_POINT` is a link, whatever its tag: a junction, a symbolic link, a
//! cloud placeholder all count. Nothing is ever resolved through a name twice, so a folder renamed
//! or swapped for a link meanwhile either fails the open or shows up as a reparse point.

use std::ffi::OsStr;
use std::fs::{File, OpenOptions};
use std::io;
use std::mem::{size_of, MaybeUninit};
use std::os::windows::ffi::OsStrExt;
use std::os::windows::fs::OpenOptionsExt;
use std::os::windows::io::{AsRawHandle, FromRawHandle, OwnedHandle, RawHandle};
use std::path::{Path, PathBuf};
use std::time::{Duration, SystemTime, UNIX_EPOCH};

use windows_sys::Wdk::Foundation::OBJECT_ATTRIBUTES;
use windows_sys::Wdk::Storage::FileSystem::{
    NtCreateFile, FILE_DIRECTORY_FILE, FILE_NON_DIRECTORY_FILE, FILE_OPEN, FILE_OPEN_REPARSE_POINT,
    FILE_SYNCHRONOUS_IO_NONALERT,
};
use windows_sys::Win32::Foundation::{
    RtlNtStatusToDosError, ERROR_DIRECTORY, ERROR_FILE_NOT_FOUND, ERROR_PATH_NOT_FOUND,
    ERROR_SHARING_VIOLATION, HANDLE, OBJ_CASE_INSENSITIVE, UNICODE_STRING,
};
use windows_sys::Win32::Storage::FileSystem::{
    FileAttributeTagInfo, FileBasicInfo, FileIdInfo, FileStandardInfo,
    GetFileInformationByHandleEx, GetFinalPathNameByHandleW, FILE_ATTRIBUTE_READONLY,
    FILE_ATTRIBUTE_REPARSE_POINT, FILE_ATTRIBUTE_TAG_INFO, FILE_BASIC_INFO,
    FILE_FLAG_BACKUP_SEMANTICS, FILE_FLAG_OPEN_REPARSE_POINT, FILE_ID_INFO,
    FILE_INFO_BY_HANDLE_CLASS, FILE_LIST_DIRECTORY, FILE_NAME_NORMALIZED, FILE_READ_ATTRIBUTES,
    FILE_SHARE_DELETE, FILE_SHARE_READ, FILE_SHARE_WRITE, FILE_STANDARD_INFO, FILE_TRAVERSE,
    SYNCHRONIZE, VOLUME_NAME_DOS,
};
use windows_sys::Win32::System::IO::IO_STATUS_BLOCK;

use crate::platform::{self, PathFlavor};

/// Why a file was not opened.
#[derive(Debug)]
pub enum OpenError {
    /// The path is not one this layer opens: not plain, not under the root (the text says why).
    Refused(String),
    /// A reparse point on the way or at the end: the path that is one.
    Link(PathBuf),
    /// Gone (or never there).
    NotFound,
    /// Another handle's share mode does not allow the access asked for (a writer, for the delete).
    Sharing,
    Other(io::Error),
}

impl std::fmt::Display for OpenError {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        match self {
            OpenError::Refused(why) => write!(f, "{why}"),
            OpenError::Link(path) => write!(f, "{} is a link (a reparse point)", path.display()),
            OpenError::NotFound => write!(f, "not found"),
            OpenError::Sharing => write!(f, "another process holds it open (sharing violation)"),
            OpenError::Other(error) => write!(f, "{error}"),
        }
    }
}

impl From<io::Error> for OpenError {
    fn from(error: io::Error) -> Self {
        match error.raw_os_error().map(|code| code as u32) {
            Some(ERROR_FILE_NOT_FOUND | ERROR_PATH_NOT_FOUND) => OpenError::NotFound,
            Some(ERROR_SHARING_VIOLATION) => OpenError::Sharing,
            _ => OpenError::Other(error),
        }
    }
}

/// The names below `root` that lead to `path`, after both were checked as text: `path` a plain
/// drive-letter path, `root` too, and `path` under `root` (names compared without case, as NTFS
/// does). Every refusal says why.
pub fn relative_names(path: &Path, root: &Path) -> Result<Vec<String>, String> {
    let flavor = PathFlavor::Windows;
    if !platform::is_plain_absolute(path, flavor) {
        return Err(format!(
            "{} is not a plain drive-letter path (a UNC or \\\\?\\ path, an alternate data stream, a \
             trailing dot or space, an 8.3 short name or a device name)",
            path.display()
        ));
    }
    if !platform::is_plain_absolute(root, flavor) {
        return Err(format!(
            "the root {} is not a plain drive-letter path",
            root.display()
        ));
    }
    if !platform::is_under(path, root, flavor) {
        return Err(format!(
            "{} is not under {}",
            path.display(),
            root.display()
        ));
    }
    let skip = platform::component_count(root, flavor);
    let text = path.to_str().unwrap_or_default();
    Ok(text
        .split(['\\', '/'])
        .filter(|part| !part.is_empty())
        .skip(skip)
        .map(str::to_string)
        .collect())
}

pub(crate) fn wide(text: &OsStr) -> Vec<u16> {
    text.encode_wide().chain(std::iter::once(0)).collect()
}

/// `GetFileInformationByHandleEx` for a fixed-size class.
fn info<T: Copy>(handle: RawHandle, class: FILE_INFO_BY_HANDLE_CLASS) -> io::Result<T> {
    let mut out = MaybeUninit::<T>::zeroed();
    // SAFETY: the buffer is a T of its full size; the class names a T-shaped structure.
    let ok = unsafe {
        GetFileInformationByHandleEx(
            handle as HANDLE,
            class,
            out.as_mut_ptr().cast(),
            size_of::<T>() as u32,
        )
    };
    if ok == 0 {
        return Err(io::Error::last_os_error());
    }
    // SAFETY: the call succeeded and filled it.
    Ok(unsafe { out.assume_init() })
}

/// What a handle says of its file, all read through that handle.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct Facts {
    pub volume: u64,
    pub file_id: [u8; 16],
    pub size: u64,
    pub links: u32,
    pub directory: bool,
    pub attributes: u32,
    /// FILETIME ticks (100 ns since 1601).
    pub last_write: i64,
    pub change: i64,
}

impl Facts {
    pub fn of(handle: &impl AsRawHandle) -> io::Result<Facts> {
        let raw = handle.as_raw_handle();
        let id: FILE_ID_INFO = info(raw, FileIdInfo)?;
        let standard: FILE_STANDARD_INFO = info(raw, FileStandardInfo)?;
        let basic: FILE_BASIC_INFO = info(raw, FileBasicInfo)?;
        Ok(Facts {
            volume: id.VolumeSerialNumber,
            file_id: id.FileId.Identifier,
            size: u64::try_from(standard.EndOfFile).unwrap_or(0),
            links: standard.NumberOfLinks,
            directory: standard.Directory,
            attributes: basic.FileAttributes,
            last_write: basic.LastWriteTime,
            change: basic.ChangeTime,
        })
    }

    /// The survey's 64-bit identity: the volume and the file id folded (NTFS ids fit in the low
    /// half; a ReFS id is folded, and the delete compares the whole id again).
    pub fn id(&self) -> (u64, u64) {
        let low = u64::from_le_bytes(self.file_id[..8].try_into().unwrap_or_default());
        let high = u64::from_le_bytes(self.file_id[8..].try_into().unwrap_or_default());
        (self.volume, low ^ high.rotate_left(32))
    }

    pub fn is_link(&self) -> bool {
        self.attributes & FILE_ATTRIBUTE_REPARSE_POINT != 0
    }

    pub fn read_only(&self) -> bool {
        self.attributes & FILE_ATTRIBUTE_READONLY != 0
    }

    pub fn modified(&self) -> SystemTime {
        filetime(self.last_write)
    }

    /// The change time as (seconds, nanoseconds) since 1970, the survey's `changed`.
    pub fn changed(&self) -> (i64, i64) {
        let unix = self.change - FILETIME_UNIX_EPOCH;
        (
            unix.div_euclid(10_000_000),
            unix.rem_euclid(10_000_000) * 100,
        )
    }
}

/// 1970-01-01 in FILETIME ticks.
const FILETIME_UNIX_EPOCH: i64 = 116_444_736_000_000_000;

/// A FILETIME as a time.
pub fn filetime(ticks: i64) -> SystemTime {
    let unix = ticks - FILETIME_UNIX_EPOCH;
    let duration = Duration::from_nanos(unix.unsigned_abs().saturating_mul(100));
    if unix >= 0 {
        UNIX_EPOCH + duration
    } else {
        UNIX_EPOCH - duration
    }
}

/// The attributes of a handle (the cheap check after every relative open).
fn attributes(handle: &OwnedHandle) -> io::Result<u32> {
    let tag: FILE_ATTRIBUTE_TAG_INFO = info(handle.as_raw_handle(), FileAttributeTagInfo)?;
    Ok(tag.FileAttributes)
}

/// The final path of an open file (`C:\...`), as the system resolves it now.
pub fn final_path(handle: &impl AsRawHandle) -> io::Result<String> {
    let mut buffer = vec![0u16; 512];
    loop {
        // SAFETY: the buffer's length is passed; the call writes at most that many units.
        let length = unsafe {
            GetFinalPathNameByHandleW(
                handle.as_raw_handle() as HANDLE,
                buffer.as_mut_ptr(),
                buffer.len() as u32,
                FILE_NAME_NORMALIZED | VOLUME_NAME_DOS,
            )
        } as usize;
        if length == 0 {
            return Err(io::Error::last_os_error());
        }
        if length < buffer.len() {
            let text = String::from_utf16_lossy(&buffer[..length]);
            // `\\?\C:\...`; a path on a share (`\\?\UNC\...`) stays as it is and is under no
            // drive-letter root.
            return Ok(match text.strip_prefix(r"\\?\") {
                Some(rest) if !rest.starts_with("UNC\\") => rest.to_string(),
                _ => text,
            });
        }
        buffer.resize(length + 1, 0);
    }
}

/// `path` and the final path of its open handle name the same file the same way (the final path
/// may differ only in case).
fn same_text(path: &Path, final_path: &str) -> bool {
    let flavor = PathFlavor::Windows;
    let other = Path::new(final_path);
    platform::is_under(path, other, flavor) && platform::is_under(other, path, flavor)
}

/// Open a root folder by its path, following no reparse point, and check that nothing above it is
/// a link either (its final path is its own path).
pub fn open_root(root: &Path) -> Result<OwnedHandle, OpenError> {
    if !platform::is_plain_absolute(root, PathFlavor::Windows) {
        return Err(OpenError::Refused(format!(
            "the root {} is not a plain drive-letter path",
            root.display()
        )));
    }
    let file = OpenOptions::new()
        .access_mode(FILE_LIST_DIRECTORY | FILE_TRAVERSE | FILE_READ_ATTRIBUTES | SYNCHRONIZE)
        .share_mode(FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE)
        .custom_flags(FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT)
        .open(root)?;
    let handle = OwnedHandle::from(file);
    let attributes = attributes(&handle)?;
    if attributes & FILE_ATTRIBUTE_REPARSE_POINT != 0 {
        return Err(OpenError::Link(root.to_path_buf()));
    }
    let real = final_path(&handle)?;
    if !same_text(root, &real) {
        return Err(OpenError::Link(root.to_path_buf()));
    }
    Ok(handle)
}

/// `NtCreateFile` of one `name` relative to `parent`, never following a reparse point.
fn open_relative(
    parent: &OwnedHandle,
    name: &str,
    access: u32,
    share: u32,
    options: u32,
) -> Result<OwnedHandle, OpenError> {
    let units: Vec<u16> = name.encode_utf16().collect();
    let bytes = u16::try_from(units.len() * 2)
        .map_err(|_| OpenError::Refused(format!("the name '{name}' is too long")))?;
    let object_name = UNICODE_STRING {
        Length: bytes,
        MaximumLength: bytes,
        Buffer: units.as_ptr() as *mut u16,
    };
    let attributes = OBJECT_ATTRIBUTES {
        Length: size_of::<OBJECT_ATTRIBUTES>() as u32,
        RootDirectory: parent.as_raw_handle() as HANDLE,
        ObjectName: &object_name,
        Attributes: OBJ_CASE_INSENSITIVE,
        SecurityDescriptor: std::ptr::null(),
        SecurityQualityOfService: std::ptr::null(),
    };
    let mut status_block = IO_STATUS_BLOCK::default();
    let mut handle: HANDLE = std::ptr::null_mut();
    // SAFETY: every pointer is to a live local; the name buffer outlives the call.
    let status = unsafe {
        NtCreateFile(
            &mut handle,
            access | SYNCHRONIZE,
            &attributes,
            &mut status_block,
            std::ptr::null(),
            0,
            share,
            FILE_OPEN,
            options | FILE_OPEN_REPARSE_POINT | FILE_SYNCHRONOUS_IO_NONALERT,
            std::ptr::null(),
            0,
        )
    };
    if status < 0 {
        // SAFETY: a plain conversion of a status code.
        let code = unsafe { RtlNtStatusToDosError(status) };
        return Err(OpenError::from(io::Error::from_raw_os_error(code as i32)));
    }
    // SAFETY: NtCreateFile succeeded and returned a handle we now own.
    Ok(unsafe { OwnedHandle::from_raw_handle(handle as RawHandle) })
}

/// Open the file `path` names beneath `root` with `access` and `share`, following no link on the
/// way or at the end (see the module). The handle is the file's, never a reparse point's target.
pub fn open_file_beneath(
    root: &Path,
    path: &Path,
    access: u32,
    share: u32,
) -> Result<File, OpenError> {
    let names = relative_names(path, root).map_err(OpenError::Refused)?;
    let Some((last, folders)) = names.split_last() else {
        return Err(OpenError::Refused(format!(
            "{} is the root itself",
            path.display()
        )));
    };
    let mut folder = open_root(root)?;
    let mut walked = root.to_path_buf();
    for name in folders {
        walked.push(name);
        let next = open_relative(
            &folder,
            name,
            FILE_TRAVERSE | FILE_READ_ATTRIBUTES,
            FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
            FILE_DIRECTORY_FILE,
        )
        .map_err(|error| match error {
            // A file where a folder was expected.
            OpenError::Other(error) if error.raw_os_error() == Some(ERROR_DIRECTORY as i32) => {
                OpenError::NotFound
            }
            other => other,
        })?;
        if attributes(&next)? & FILE_ATTRIBUTE_REPARSE_POINT != 0 {
            return Err(OpenError::Link(walked));
        }
        folder = next;
    }
    walked.push(last);
    let file = open_relative(
        &folder,
        last,
        access | FILE_READ_ATTRIBUTES,
        share,
        // A folder (or a junction) where a file was expected fails here (access denied).
        FILE_NON_DIRECTORY_FILE,
    )?;
    if attributes(&file)? & FILE_ATTRIBUTE_REPARSE_POINT != 0 {
        return Err(OpenError::Link(walked));
    }
    Ok(File::from(file))
}

#[cfg(test)]
pub(crate) mod tests {
    use super::*;
    use std::fs;
    use std::process::Command;

    use windows_sys::Win32::Storage::FileSystem::FILE_READ_DATA;

    /// A scratch folder under the temp folder, by its long name (the temp folder of a user is
    /// often reached through an 8.3 name, which the layer refuses).
    pub(crate) fn scratch(name: &str) -> PathBuf {
        let base = std::env::temp_dir();
        fs::create_dir_all(&base).unwrap();
        let file = OpenOptions::new()
            .access_mode(FILE_READ_ATTRIBUTES)
            .custom_flags(FILE_FLAG_BACKUP_SEMANTICS)
            .open(&base)
            .unwrap();
        let base = PathBuf::from(final_path(&file).unwrap());
        let dir = base.join(format!("hsm-win-{name}-{}", std::process::id()));
        let _ = fs::remove_dir_all(&dir);
        fs::create_dir_all(&dir).unwrap();
        dir
    }

    /// A junction `link` -> `target` (`mklink /J` needs no privilege).
    pub(crate) fn junction(link: &Path, target: &Path) {
        let status = Command::new("cmd")
            .args(["/C", "mklink", "/J"])
            .arg(link)
            .arg(target)
            .stdout(std::process::Stdio::null())
            .status()
            .unwrap();
        assert!(status.success(), "mklink /J failed");
    }

    #[test]
    fn paths_that_name_a_file_in_more_than_one_way_are_refused() {
        let root = Path::new(r"C:\Logs\App");
        assert_eq!(
            relative_names(Path::new(r"C:\Logs\App\x\a.log"), root).unwrap(),
            vec!["x", "a.log"]
        );
        // Case: NTFS compares names without case, and so does this layer.
        assert_eq!(
            relative_names(Path::new(r"c:\LOGS\app\A.LOG"), root).unwrap(),
            vec!["A.LOG"]
        );
        assert_eq!(
            relative_names(Path::new("C:/Logs/App/a.log"), root).unwrap(),
            vec!["a.log"]
        );
        for path in [
            r"C:\Logs\App\a.log:secret",      // an alternate data stream
            r"C:\Logs\App\a.log::$DATA",      // the default stream by name
            r"C:\Logs\App\LOGFIL~1.TXT",      // an 8.3 short name
            r"C:\Logs\APP~1\a.log",           // one in a folder
            r"C:\Logs\App\a.log.",            // a trailing dot
            r"C:\Logs\App\a.log ",            // a trailing space
            r"\\server\share\Logs\App\a.log", // UNC
            r"\\?\C:\Logs\App\a.log",         // the \\?\ prefix
            r"\\.\C:\Logs\App\a.log",         // a device path
            r"C:\Logs\App\..\Other\a.log",    // a parent part
            r"C:\Logs\App\CON",               // a device name
            r"C:\Logs\Apples\a.log",          // a prefix of the name, not the folder
            r"D:\Logs\App\a.log",             // another drive
            r"C:Logs\App\a.log",              // drive-relative
        ] {
            assert!(relative_names(Path::new(path), root).is_err(), "{path}");
        }
        assert!(
            relative_names(Path::new(r"C:\Logs\App\a.log"), Path::new(r"C:\PROGRA~1")).is_err()
        );
    }

    #[test]
    fn a_file_is_opened_beneath_its_root_and_never_through_a_link() {
        let dir = scratch("handles");
        let root = dir.join("logs");
        let outside = dir.join("outside");
        fs::create_dir_all(root.join("app")).unwrap();
        fs::create_dir_all(&outside).unwrap();
        fs::write(root.join("app").join("a.log"), b"line\n").unwrap();
        fs::write(outside.join("b.log"), b"outside\n").unwrap();
        junction(&root.join("linked"), &outside);
        let read = FILE_READ_DATA;
        let share = FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE;
        let file = open_file_beneath(&root, &root.join("app").join("a.log"), read, share).unwrap();
        let facts = Facts::of(&file).unwrap();
        assert_eq!((facts.size, facts.links, facts.directory), (5, 1, false));
        assert!(final_path(&file)
            .unwrap()
            .eq_ignore_ascii_case(root.join("app").join("a.log").to_str().unwrap()));
        // The case of the names does not matter.
        let upper = PathBuf::from(root.to_str().unwrap().to_uppercase()).join(r"APP\A.LOG");
        assert!(open_file_beneath(&root, &upper, read, share).is_ok());
        // Through the junction: a link, never the file behind it.
        match open_file_beneath(&root, &root.join("linked").join("b.log"), read, share) {
            Err(OpenError::Link(path)) => assert!(path.ends_with("linked"), "{path:?}"),
            other => panic!("{other:?}"),
        }
        // The junction itself, opened as the last name.
        assert!(matches!(
            open_file_beneath(&root, &root.join("linked"), read, share),
            Err(OpenError::Link(_) | OpenError::Other(_))
        ));
        // A root reached through a junction is a link too.
        let linked_root = dir.join("root-link");
        junction(&linked_root, &root);
        assert!(matches!(
            open_file_beneath(&linked_root, &linked_root.join(r"app\a.log"), read, share),
            Err(OpenError::Link(_))
        ));
        assert!(matches!(
            open_file_beneath(&root, &root.join("app").join("none.log"), read, share),
            Err(OpenError::NotFound)
        ));
        assert!(matches!(
            open_file_beneath(&root, &outside.join("b.log"), read, share),
            Err(OpenError::Refused(_))
        ));
        // A writer that shares nothing: the open fails as a sharing violation.
        drop(file);
        let writer = OpenOptions::new()
            .write(true)
            .share_mode(0)
            .open(root.join("app").join("a.log"))
            .unwrap();
        assert!(matches!(
            open_file_beneath(&root, &root.join("app").join("a.log"), read, share),
            Err(OpenError::Sharing)
        ));
        drop(writer);
        // A symbolic link, where this account may make one (Developer Mode or the privilege).
        let link = root.join("app").join("sym.log");
        if std::os::windows::fs::symlink_file(outside.join("b.log"), &link).is_ok() {
            assert!(matches!(
                open_file_beneath(&root, &link, read, share),
                Err(OpenError::Link(_))
            ));
        } else {
            eprintln!("no symbolic link here (no privilege): the junction cases stand for it");
        }
        fs::remove_dir_all(&dir).unwrap();
    }
}
