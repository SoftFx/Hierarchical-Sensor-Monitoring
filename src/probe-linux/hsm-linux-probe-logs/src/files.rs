//! The log files on the host, as the file sources of the configuration in effect see them: one
//! survey per pass, shared by the deletion rule ([`crate::deletion`]) and the lag sensors.
//!
//! Files are found the way Vector finds them (`glob::glob_with` over each `include` with the
//! default match options, then `exclude` with `Pattern::matches`), fingerprinted with the
//! source's own settings ([`crate::fingerprint`]) and matched with Vector's read positions
//! ([`crate::checkpoints`]).
//!
//! The helper runs as root, and the matched names are in folders other users write. A file is
//! surveyed only where Vector's unit sees it too: under a read root of the policy, reached without
//! any link, as Vector's view binds only those folders and follows no link in them
//! (`crate::view`). Its folder is opened beneath the root with `openat2(RESOLVE_BENEATH |
//! RESOLVE_NO_SYMLINKS)`, or the equivalent walk where `openat2` is blocked ([`Folder`]), the
//! file in it without following a link and without
//! blocking (a FIFO swapped in is not waited on); the open file must be a regular file with the
//! device and inode the name had, and its fingerprint and unread complete lines are read from that
//! open file only.
//!
//! The survey itself is the same on Windows (#2040, part W2): only how one matched name is opened
//! differs, there `crate::win::files` (relative opens that follow no reparse point). A name
//! reached through a link there is not surveyed, and turns deletion off for its source
//! ([`Survey::deletion_off`]); on Linux such a name is simply not surveyed (Vector's view does not
//! follow it either), so that map stays empty.

use std::collections::{BTreeMap, BTreeSet, HashMap, HashSet};
use std::fs::File;
#[cfg(target_os = "linux")]
use std::fs::Metadata;
use std::io::{self, Read, Seek, SeekFrom};
#[cfg(target_os = "linux")]
use std::os::unix::fs::MetadataExt;
#[cfg(target_os = "linux")]
use std::path::Path;
use std::path::PathBuf;
use std::time::SystemTime;

use glob::{MatchOptions, Pattern};

use crate::checkpoints::CheckpointIndex;
#[cfg(target_os = "linux")]
use crate::fingerprint::fingerprint_reader;
use crate::fingerprint::Fingerprint;
#[cfg(target_os = "linux")]
use crate::folder::Folder;
use crate::topology::FileSource;

/// A file's identity: (device, inode) on Linux; on Windows (volume serial number, the 128-bit
/// file id folded to 64 bits) for the survey's bookkeeping — the delete itself compares the whole
/// `FILE_ID_INFO` through its handle.
#[cfg(target_os = "linux")]
pub use crate::writers::FileId;
#[cfg(not(target_os = "linux"))]
pub type FileId = (u64, u64);

/// What looking at one matched name came to.
#[derive(Debug)]
pub(crate) enum Found {
    File(SurveyedFile),
    /// Not a regular file, gone, or outside the roots: not this survey's business.
    Skipped,
    /// Reached through a link (Windows): not surveyed, and its source deletes nothing.
    #[cfg_attr(not(windows), allow(dead_code))]
    Linked(String),
}

/// One file a source follows.
#[derive(Clone, Debug)]
pub struct SurveyedFile {
    pub path: PathBuf,
    /// The source whose patterns found it.
    pub source: String,
    pub id: FileId,
    pub size: u64,
    pub modified: SystemTime,
    /// The inode's change time (ctime: seconds, nanoseconds). Not an age — `modified` is — but
    /// the one time a writer cannot set back: a rewrite in place to the same length with the
    /// modification time restored still moves it.
    pub changed: (i64, i64),
    pub links: u64,
    /// The fingerprint with the source's settings, or why it could not be computed.
    pub fingerprint: Result<Fingerprint, String>,
    /// The end of the last complete line past Vector's read position in this source (the read
    /// position itself when no newline follows it), read from the same open file as the
    /// fingerprint; `None` when the file has no fingerprint, Vector has read all of it, or it
    /// could not be read (then it counts whole).
    pub complete_end: Option<u64>,
}

/// What a pass found.
#[derive(Clone, Debug, Default)]
pub struct Survey {
    pub files: Vec<SurveyedFile>,
    /// Vector's read positions of every source.
    pub index: CheckpointIndex,
    /// How many distinct files (by inode) have each checksum.
    pub checksum_files: HashMap<u64, usize>,
    /// What the survey could not see. Any doubt turns deletion off for the whole pass: a file the
    /// survey missed might share a fingerprint.
    pub doubts: Vec<String>,
    /// Sources whose patterns reach a name through a link (a junction, a symbolic link, any
    /// reparse point; Windows only), with the first such name: they delete nothing.
    pub deletion_off: BTreeMap<String, String>,
}

impl Survey {
    /// Survey every file source, seeing only files whose real path is under `read_roots` (the
    /// policy's: all Vector's unit sees).
    pub fn take(sources: &[FileSource], read_roots: &[PathBuf]) -> Survey {
        let mut survey = Survey::default();
        let mut data_dirs: BTreeSet<PathBuf> = BTreeSet::new();
        for source in sources {
            match &source.data_dir {
                Some(dir) => {
                    data_dirs.insert(dir.clone());
                }
                None => survey
                    .doubts
                    .push(format!("source '{}' has no data_dir", source.id)),
            }
        }
        // Every source's checkpoint folder, including ones of sources no longer configured: a
        // stale position of a removed source still makes a fingerprint "read in several sources".
        for dir in &data_dirs {
            match CheckpointIndex::read(dir) {
                Ok(index) => survey.index.merge(index),
                Err(error) => survey.doubts.push(error.to_string()),
            }
        }
        for source in sources {
            survey.add_source(source, read_roots);
        }
        let mut seen: HashSet<(FileId, u64)> = HashSet::new();
        for file in &survey.files {
            if let Ok(Fingerprint::Checksum(checksum)) = file.fingerprint {
                if seen.insert((file.id, checksum)) {
                    *survey.checksum_files.entry(checksum).or_default() += 1;
                }
            }
        }
        survey
    }

    fn add_source(&mut self, source: &FileSource, roots: &[PathBuf]) {
        let options = MatchOptions::default();
        let excludes: Vec<Pattern> = match source
            .exclude
            .iter()
            .map(|pattern| Pattern::new(pattern))
            .collect::<Result<_, _>>()
        {
            Ok(patterns) => patterns,
            Err(error) => {
                self.doubts.push(format!(
                    "source '{}': bad exclude pattern: {error}",
                    source.id
                ));
                return;
            }
        };
        for include in &source.include {
            let paths = match glob::glob_with(include, options) {
                Ok(paths) => paths,
                Err(error) => {
                    self.doubts.push(format!(
                        "source '{}': bad include pattern '{include}': {error}",
                        source.id
                    ));
                    continue;
                }
            };
            for path in paths {
                let path = match path {
                    Ok(path) => path,
                    Err(error) => {
                        self.doubts.push(format!("source '{}': {error}", source.id));
                        continue;
                    }
                };
                let text = path.to_string_lossy();
                if excludes.iter().any(|pattern| pattern.matches(&text)) {
                    continue;
                }
                #[cfg(target_os = "linux")]
                let found = survey_file(&path, source, roots, &self.index)
                    .map(|file| file.map_or(Found::Skipped, Found::File));
                #[cfg(windows)]
                let found = crate::win::files::survey_file(&path, source, roots, &self.index);
                match found {
                    Ok(Found::File(file)) => self.files.push(file),
                    Ok(Found::Skipped) => {}
                    Ok(Found::Linked(why)) => {
                        self.deletion_off.entry(source.id.clone()).or_insert(why);
                    }
                    Err(error) => self.doubts.push(error),
                }
            }
        }
    }

    /// The read position of this file in its own source, when Vector keeps exactly one position
    /// for its fingerprint across every source.
    pub fn sole_position(&self, file: &SurveyedFile) -> Option<u64> {
        let Ok(Fingerprint::Checksum(checksum)) = file.fingerprint else {
            return None;
        };
        match self.index.positions(checksum) {
            [only] if only.source == file.source => Some(only.position),
            _ => None,
        }
    }

    /// The bytes of complete lines Vector has not read yet, per file: the end of the last complete
    /// line minus the read position (the position in this file's source; none read yet is 0). A
    /// last line without its newline is not counted: Vector waits for it. Files without a
    /// fingerprint (too short, compressed) count nothing.
    pub fn undelivered(&self) -> Vec<Undelivered> {
        let mut out = Vec::new();
        for file in &self.files {
            let Ok(Fingerprint::Checksum(checksum)) = file.fingerprint else {
                continue;
            };
            let position = read_position(&self.index, checksum, &file.source);
            if position >= file.size {
                continue;
            }
            // Unreadable at the survey: counted whole, so a stuck file is never hidden.
            let end = file.complete_end.unwrap_or(file.size);
            if end > position {
                out.push(Undelivered {
                    id: file.id,
                    source: file.source.clone(),
                    position,
                    end,
                });
            }
        }
        out
    }
}

/// Complete lines of a file that Vector has not read yet: `[position, end)`.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct Undelivered {
    pub id: FileId,
    pub source: String,
    pub position: u64,
    pub end: u64,
}

/// Vector's read position of a fingerprint in one source (none yet is 0).
pub(crate) fn read_position(index: &CheckpointIndex, checksum: u64, source: &str) -> u64 {
    index
        .positions(checksum)
        .iter()
        .filter(|entry| entry.source == source)
        .map(|entry| entry.position)
        .max()
        .unwrap_or(0)
}

/// Gone between the listing and the look (rotated away): not this pass's business.
#[cfg(target_os = "linux")]
fn gone(error: &io::Error) -> bool {
    error.kind() == io::ErrorKind::NotFound
}

/// A link met on the way (`ELOOP`, or `ENOTDIR` for a link where a folder was expected): Vector's
/// view does not follow it either.
#[cfg(target_os = "linux")]
fn linked(error: &io::Error) -> bool {
    matches!(
        error.raw_os_error(),
        Some(libc::ELOOP | libc::ENOTDIR | libc::EXDEV)
    )
}

/// Open the regular file `path` names, as described in the module: `Ok(None)` when it is not a
/// regular file, is gone, is outside `roots`, or is reached through a link (Vector cannot see it
/// either); an error when the name changed between the look and the open.
#[cfg(target_os = "linux")]
pub fn open_surveyed(path: &Path, roots: &[PathBuf]) -> Result<Option<(File, Metadata)>, String> {
    let (Some(folder), Some(name)) = (path.parent(), path.file_name()) else {
        return Ok(None);
    };
    let Some(root) = roots.iter().find(|root| folder.starts_with(root)) else {
        return Ok(None);
    };
    // The root without a link in its path, the folder beneath it without one either.
    let folder = match Folder::try_open_beneath(root, folder) {
        Ok(folder) => folder,
        Err(error) if gone(&error) || linked(&error) => return Ok(None),
        Err(error) => return Err(format!("cannot open {}: {error}", folder.display())),
    };
    let looked = match folder.stat(name) {
        Ok(stat) => stat,
        Err(error) if gone(&error) => return Ok(None),
        Err(error) => return Err(format!("cannot stat {}: {error}", path.display())),
    };
    if looked.st_mode & libc::S_IFMT != libc::S_IFREG {
        return Ok(None);
    }
    let file = match folder.open_read(name) {
        Ok(file) => file,
        Err(error) if gone(&error) || linked(&error) => return Ok(None),
        Err(error) => return Err(format!("cannot open {}: {error}", path.display())),
    };
    let metadata = file
        .metadata()
        .map_err(|error| format!("cannot stat {}: {error}", path.display()))?;
    if !metadata.is_file() || (metadata.dev(), metadata.ino()) != (looked.st_dev, looked.st_ino) {
        return Err(format!("{} changed while it was opened", path.display()));
    }
    Ok(Some((file, metadata)))
}

#[cfg(target_os = "linux")]
fn survey_file(
    path: &Path,
    source: &FileSource,
    roots: &[PathBuf],
    index: &CheckpointIndex,
) -> Result<Option<SurveyedFile>, String> {
    let Some((file, metadata)) = open_surveyed(path, roots)? else {
        return Ok(None);
    };
    let size = metadata.size();
    let fingerprint = fingerprint_reader(&file, &source.fingerprint)
        .map_err(|error| format!("cannot fingerprint {}: {error}", path.display()));
    let complete_end = match fingerprint {
        Ok(Fingerprint::Checksum(checksum)) => {
            let position = read_position(index, checksum, &source.id);
            (position < size)
                .then(|| complete_lines_end(&file, position, size).ok())
                .flatten()
        }
        _ => None,
    };
    Ok(Some(SurveyedFile {
        path: path.to_path_buf(),
        source: source.id.clone(),
        id: (metadata.dev(), metadata.ino()),
        size,
        modified: metadata
            .modified()
            .map_err(|error| format!("{}: no modification time: {error}", path.display()))?,
        changed: (metadata.ctime(), metadata.ctime_nsec()),
        links: metadata.nlink(),
        fingerprint,
        complete_end,
    }))
}

/// The offset just past the last `\n` in `[from, size)` of an open file, or `from` when there is
/// none.
pub fn complete_lines_end(file: &File, from: u64, size: u64) -> io::Result<u64> {
    const CHUNK: u64 = 64 * 1024;
    let mut file = file;
    let mut end = size;
    let mut buffer = vec![0u8; CHUNK as usize];
    while end > from {
        let start = end.saturating_sub(CHUNK).max(from);
        let length = usize::try_from(end - start).unwrap_or(usize::MAX);
        file.seek(SeekFrom::Start(start))?;
        file.read_exact(&mut buffer[..length])?;
        if let Some(at) = buffer[..length].iter().rposition(|&byte| byte == b'\n') {
            return Ok(start + at as u64 + 1);
        }
        end = start;
    }
    Ok(from)
}

/// `true` when some line of the first `size` bytes is at least `limit` bytes long, the newline
/// not counted (ADR-0026 point 12.6). Vector discards a line longer than its `max_line_bytes`;
/// a line of exactly the limit counts as too long here too, so an off-by-one can only keep a file.
pub fn has_line_of_at_least<R: Read>(reader: R, size: u64, limit: u64) -> io::Result<bool> {
    let mut reader = reader.take(size);
    let mut buffer = vec![0u8; 64 * 1024];
    let mut current = 0u64;
    loop {
        let read = match reader.read(&mut buffer) {
            Ok(0) => return Ok(current >= limit),
            Ok(read) => read,
            Err(error) if error.kind() == io::ErrorKind::Interrupted => continue,
            Err(error) => return Err(error),
        };
        for &byte in &buffer[..read] {
            if byte == b'\n' {
                if current >= limit {
                    return Ok(true);
                }
                current = 0;
            } else {
                current += 1;
            }
        }
        if current >= limit {
            return Ok(true);
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::fs;

    #[test]
    fn a_line_at_the_limit_counts_as_too_long() {
        let text = b"short\n12345\nend\n";
        assert!(has_line_of_at_least(&text[..], 16, 5).unwrap());
        assert!(!has_line_of_at_least(&text[..], 16, 6).unwrap());
        // Only the first `size` bytes are looked at.
        assert!(!has_line_of_at_least(&b"ok\nlong line here\n"[..], 3, 4).unwrap());
        // A last line without its newline counts as well.
        assert!(has_line_of_at_least(&b"ok\nabcdef"[..], 9, 6).unwrap());
        // Across the 64 KiB reads.
        let mut big = vec![b'x'; 200_000];
        big.push(b'\n');
        assert!(has_line_of_at_least(&big[..], big.len() as u64, 199_999).unwrap());
        assert!(!has_line_of_at_least(&big[..], big.len() as u64, 200_001).unwrap());
    }

    #[test]
    fn complete_lines_end_finds_the_last_newline() {
        let dir = std::env::temp_dir().join(format!("hsm-complete-{}", std::process::id()));
        fs::create_dir_all(&dir).unwrap();
        let path = dir.join("f.log");
        fs::write(&path, b"one\ntwo\npartial").unwrap();
        let file = File::open(&path).unwrap();
        assert_eq!(complete_lines_end(&file, 0, 15).unwrap(), 8);
        assert_eq!(complete_lines_end(&file, 8, 15).unwrap(), 8);
        assert_eq!(complete_lines_end(&file, 0, 4).unwrap(), 4);
        let mut long = vec![b'y'; 150_000];
        long.push(b'\n');
        long.extend_from_slice(&[b'z'; 100_000]);
        fs::write(&path, &long).unwrap();
        let file = File::open(&path).unwrap();
        assert_eq!(
            complete_lines_end(&file, 0, long.len() as u64).unwrap(),
            150_001
        );
        assert_eq!(
            complete_lines_end(&file, 150_001, long.len() as u64).unwrap(),
            150_001
        );
        fs::remove_dir_all(&dir).unwrap();
    }

    #[cfg(target_os = "linux")]
    fn scratch(name: &str) -> PathBuf {
        let dir = std::env::temp_dir().join(format!("hsm-files-{name}-{}", std::process::id()));
        let _ = fs::remove_dir_all(&dir);
        fs::create_dir_all(&dir).unwrap();
        dir
    }

    #[cfg(target_os = "linux")]
    fn source(include: &Path) -> FileSource {
        FileSource {
            id: "app".into(),
            include: vec![include.to_string_lossy().into_owned()],
            exclude: Vec::new(),
            fingerprint: crate::fingerprint::FingerprintSettings::default(),
            data_dir: None,
            deletion_blockers: Vec::new(),
        }
    }

    #[cfg(target_os = "linux")]
    fn mkfifo(path: &Path) {
        let name = std::ffi::CString::new(path.to_str().unwrap()).unwrap();
        // SAFETY: mkfifo reads a NUL-terminated path.
        assert_eq!(unsafe { libc::mkfifo(name.as_ptr(), 0o644) }, 0);
    }

    /// Third review: Vector's view follows no link under a read root, so the survey follows none
    /// either: not a file link, not a folder link anywhere in the path (even one that stays inside
    /// the roots), not a root that is itself a link.
    #[cfg(target_os = "linux")]
    #[test]
    fn only_files_reached_without_a_link_under_a_read_root_are_surveyed() {
        let dir = scratch("roots");
        let root = dir.join("logs");
        let app = root.join("app");
        let outside = dir.join("outside");
        fs::create_dir_all(&app).unwrap();
        fs::create_dir_all(&outside).unwrap();
        fs::write(outside.join("secret.txt"), b"root only\n").unwrap();
        fs::write(app.join("plain.log"), b"plain line\n").unwrap();
        fs::write(root.join("inside.txt"), b"inside line\n").unwrap();
        std::os::unix::fs::symlink(outside.join("secret.txt"), app.join("evil.log")).unwrap();
        std::os::unix::fs::symlink(root.join("inside.txt"), app.join("near.log")).unwrap();
        std::os::unix::fs::symlink(&outside, root.join("linked")).unwrap();
        fs::write(outside.join("deep.log"), b"via a linked folder\n").unwrap();

        let names = |survey: &Survey| {
            let mut names: Vec<String> = survey
                .files
                .iter()
                .map(|file| {
                    file.path
                        .file_name()
                        .unwrap()
                        .to_string_lossy()
                        .into_owned()
                })
                .collect();
            names.sort();
            names
        };
        // A folder link in the middle of the path that stays inside the root.
        std::os::unix::fs::symlink(&app, root.join("alias")).unwrap();
        let sources = [source(&app.join("*.log")), source(&root.join("*/*.log"))];
        let survey = Survey::take(&sources, std::slice::from_ref(&root));
        assert_eq!(names(&survey), vec!["plain.log", "plain.log"]);
        // No doubt but the fixture's missing data_dir: a link is passed over, not an error.
        assert!(
            survey
                .doubts
                .iter()
                .all(|doubt| doubt.ends_with("has no data_dir")),
            "{:?}",
            survey.doubts
        );
        let roots = vec![root.clone()];
        assert!(open_surveyed(&root.join("alias/plain.log"), &roots)
            .unwrap()
            .is_none());
        assert!(open_surveyed(&app.join("plain.log"), &roots)
            .unwrap()
            .is_some());

        // The root named through a link of its own.
        let root_link = dir.join("logs-link");
        std::os::unix::fs::symlink(&root, &root_link).unwrap();
        let survey = Survey::take(&[source(&root_link.join("app/*.log"))], &[root_link]);
        assert!(names(&survey).is_empty());
        fs::remove_dir_all(&dir).unwrap();
    }

    /// Re-review: a FIFO under a matched name, even one swapped in for a regular file between
    /// the look and the open, never blocks the survey and is never read.
    #[cfg(target_os = "linux")]
    #[test]
    fn a_fifo_under_a_matched_name_is_never_waited_on() {
        let dir = scratch("fifo");
        let regular = dir.join("r.tmp");
        let fifo = dir.join("f.tmp");
        fs::write(&regular, b"regular line one that is long enough\n").unwrap();
        mkfifo(&fifo);
        fs::copy(&regular, dir.join("plain.log")).unwrap();
        let fifo_name = dir.join("still.log");
        mkfifo(&fifo_name);
        let roots = vec![dir.clone()];
        assert!(open_surveyed(&fifo_name, &roots).unwrap().is_none());

        // The swap of the review (fifo.sh), raced against the survey.
        let race = dir.join("race.log");
        let stop = std::sync::Arc::new(std::sync::atomic::AtomicBool::new(false));
        let swapper = {
            let (dir, stop) = (dir.clone(), std::sync::Arc::clone(&stop));
            std::thread::spawn(move || {
                let swap = dir.join("swap.tmp");
                while !stop.load(std::sync::atomic::Ordering::SeqCst) {
                    for from in ["r.tmp", "f.tmp"] {
                        let _ = fs::remove_file(&swap);
                        let _ = fs::hard_link(dir.join(from), &swap);
                        let _ = fs::rename(&swap, dir.join("race.log"));
                    }
                }
            })
        };
        let (done, finished) = std::sync::mpsc::channel();
        let surveyor = {
            let (race, roots) = (race.clone(), roots.clone());
            std::thread::spawn(move || {
                let started = std::time::Instant::now();
                let mut opened = 0;
                while started.elapsed() < std::time::Duration::from_secs(2) {
                    if let Ok(Some((_, metadata))) = open_surveyed(&race, &roots) {
                        assert!(metadata.is_file());
                        opened += 1;
                    }
                }
                let survey = Survey::take(&[source(&dir.join("*.log"))], &roots);
                done.send((opened, survey.files.len())).unwrap();
            })
        };
        let result = finished.recv_timeout(std::time::Duration::from_secs(30));
        stop.store(true, std::sync::atomic::Ordering::SeqCst);
        swapper.join().unwrap();
        let (opened, _) = result.expect("the survey blocked on a FIFO");
        surveyor.join().unwrap();
        assert!(opened > 0);
        let _ = fs::remove_dir_all(race.parent().unwrap());
    }

    /// Only a regular file is opened; a folder or a device under a matched name is not.
    #[cfg(target_os = "linux")]
    #[test]
    fn only_a_regular_file_under_the_roots_is_opened() {
        let dir = scratch("changed");
        let path = dir.join("a.log");
        fs::write(&path, b"line\n").unwrap();
        let roots = vec![dir.clone()];
        let (file, metadata) = open_surveyed(&path, &roots).unwrap().unwrap();
        assert!(metadata.is_file());
        drop(file);
        // A directory and a device under a matched name are not files to survey.
        fs::create_dir(dir.join("d.log")).unwrap();
        assert!(open_surveyed(&dir.join("d.log"), &roots).unwrap().is_none());
        std::os::unix::fs::symlink("/dev/null", dir.join("null.log")).unwrap();
        assert!(open_surveyed(&dir.join("null.log"), &roots)
            .unwrap()
            .is_none());
        assert!(open_surveyed(&dir.join("gone.log"), &roots)
            .unwrap()
            .is_none());
        fs::remove_dir_all(&dir).unwrap();
    }
}
