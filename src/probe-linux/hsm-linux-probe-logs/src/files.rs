//! The log files on the host, as the file sources of the configuration in effect see them: one
//! survey per pass, shared by the deletion rule ([`crate::deletion`]) and the lag sensors.
//!
//! Files are found the way Vector finds them (`glob::glob_with` over each `include` with the
//! default match options, then `exclude` with `Pattern::matches`), fingerprinted with the
//! source's own settings ([`crate::fingerprint`]) and matched with Vector's read positions
//! ([`crate::checkpoints`]).

use std::collections::{BTreeSet, HashMap, HashSet};
use std::fs::{self, File};
use std::io::{self, Read, Seek, SeekFrom};
use std::os::unix::fs::MetadataExt;
use std::path::{Path, PathBuf};
use std::time::SystemTime;

use glob::{MatchOptions, Pattern};

use crate::checkpoints::CheckpointIndex;
use crate::fingerprint::{fingerprint_file, Fingerprint};
use crate::topology::FileSource;
use crate::writers::FileId;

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
    /// The name is a symbolic link (Vector follows it; the agent never deletes through one).
    pub symlink: bool,
    pub links: u64,
    /// The fingerprint with the source's settings, or why it could not be computed.
    pub fingerprint: Result<Fingerprint, String>,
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
}

impl Survey {
    /// Survey every file source.
    pub fn take(sources: &[FileSource]) -> Survey {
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
            survey.add_source(source);
        }
        // Every source's checkpoint folder, including ones of sources no longer configured: a
        // stale position of a removed source still makes a fingerprint "read in several sources".
        for dir in &data_dirs {
            match CheckpointIndex::read(dir) {
                Ok(index) => survey.index.merge(index),
                Err(error) => survey.doubts.push(error.to_string()),
            }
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

    fn add_source(&mut self, source: &FileSource) {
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
                match survey_file(&path, source) {
                    Ok(Some(file)) => self.files.push(file),
                    Ok(None) => {}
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
            let position = self
                .index
                .positions(checksum)
                .iter()
                .filter(|entry| entry.source == file.source)
                .map(|entry| entry.position)
                .max()
                .unwrap_or(0);
            if position >= file.size {
                continue;
            }
            let end = match complete_lines_end(&file.path, position, file.size) {
                Ok(end) => end,
                // Unreadable now: counted whole, so a stuck file is never hidden.
                Err(_) => file.size,
            };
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

fn survey_file(path: &Path, source: &FileSource) -> Result<Option<SurveyedFile>, String> {
    let link = match fs::symlink_metadata(path) {
        Ok(metadata) => metadata,
        // Gone between the listing and the stat (rotated away): not this pass's business.
        Err(error) if error.kind() == io::ErrorKind::NotFound => return Ok(None),
        Err(error) => return Err(format!("cannot stat {}: {error}", path.display())),
    };
    let symlink = link.file_type().is_symlink();
    let metadata = if symlink {
        match fs::metadata(path) {
            Ok(metadata) => metadata,
            Err(error) if error.kind() == io::ErrorKind::NotFound => return Ok(None),
            Err(error) => return Err(format!("cannot stat {}: {error}", path.display())),
        }
    } else {
        link
    };
    if !metadata.is_file() {
        return Ok(None);
    }
    let fingerprint = fingerprint_file(path, &source.fingerprint)
        .map_err(|error| format!("cannot fingerprint {}: {error}", path.display()));
    Ok(Some(SurveyedFile {
        path: path.to_path_buf(),
        source: source.id.clone(),
        id: (metadata.dev(), metadata.ino()),
        size: metadata.size(),
        modified: metadata
            .modified()
            .map_err(|error| format!("{}: no modification time: {error}", path.display()))?,
        changed: (metadata.ctime(), metadata.ctime_nsec()),
        symlink,
        links: metadata.nlink(),
        fingerprint,
    }))
}

/// The offset just past the last `\n` in `[from, size)`, or `from` when there is none.
pub fn complete_lines_end(path: &Path, from: u64, size: u64) -> io::Result<u64> {
    const CHUNK: u64 = 64 * 1024;
    let mut file = File::open(path)?;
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
        assert_eq!(complete_lines_end(&path, 0, 15).unwrap(), 8);
        assert_eq!(complete_lines_end(&path, 8, 15).unwrap(), 8);
        assert_eq!(complete_lines_end(&path, 0, 4).unwrap(), 4);
        let mut long = vec![b'y'; 150_000];
        long.push(b'\n');
        long.extend_from_slice(&[b'z'; 100_000]);
        fs::write(&path, &long).unwrap();
        assert_eq!(
            complete_lines_end(&path, 0, long.len() as u64).unwrap(),
            150_001
        );
        assert_eq!(
            complete_lines_end(&path, 150_001, long.len() as u64).unwrap(),
            150_001
        );
        fs::remove_dir_all(&dir).unwrap();
    }
}
