//! Vector's file checkpoints, read by the agent.
//!
//! Each file source keeps its read positions in `<data_dir>/<source id>/checkpoints.json`
//! (`lib/file-source-common/src/checkpointer.rs` in Vector 0.63):
//!
//! ```json
//! {"version":"1","checkpoints":[{"fingerprint":{"first_lines_checksum":78910},"position":1234,
//!   "modified":"2021-07-12T18:19:11.769003Z"}]}
//! ```
//!
//! No path is stored: a position belongs to a fingerprint ([`crate::fingerprint`]). The checksum
//! is a `u64` and often above 2^53, so it is parsed as an integer, never through a float.
//!
//! Vector writes the file whole (`checkpoints.new.json`, then a rename), about once a second. The
//! agent reads only `checkpoints.json`: a copy that is one write behind holds positions that are
//! smaller or equal, which can only keep a file longer. A format other than version "1", an
//! unknown fingerprint kind or a malformed file is an error, never an empty set: the caller must
//! then delete nothing.

use std::collections::HashMap;
use std::fmt;
use std::fs;
use std::io;
use std::path::{Path, PathBuf};

use serde::Deserialize;

/// The file name of a source's checkpoints in its data subdirectory.
pub const CHECKPOINT_FILE_NAME: &str = "checkpoints.json";

/// A fingerprint as Vector stores it.
#[derive(Clone, Copy, Debug, PartialEq, Eq, Hash, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum FileFingerprint {
    /// `first_lines_checksum` (written as `first_line_checksum` by older Vector versions).
    #[serde(alias = "first_line_checksum")]
    FirstLinesChecksum(u64),
    /// `dev_inode`, for a source set to `fingerprint.strategy: device_and_inode`. The agent never
    /// writes such a source.
    DevInode(u64, u64),
}

/// One read position.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct Checkpoint {
    pub fingerprint: FileFingerprint,
    /// Bytes of the file Vector has read and, with acknowledgements, had accepted downstream.
    pub position: u64,
}

#[derive(Deserialize)]
#[serde(tag = "version")]
enum State {
    #[serde(rename = "1")]
    V1 { checkpoints: Vec<RawCheckpoint> },
}

#[derive(Deserialize)]
struct RawCheckpoint {
    fingerprint: FileFingerprint,
    position: u64,
}

/// Why checkpoints could not be read. Any of these means: delete nothing.
#[derive(Debug)]
pub enum CheckpointError {
    Io { path: PathBuf, error: io::Error },
    Format { path: PathBuf, message: String },
}

impl fmt::Display for CheckpointError {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        match self {
            Self::Io { path, error } => write!(f, "cannot read {}: {error}", path.display()),
            Self::Format { path, message } => write!(
                f,
                "{} is not a Vector checkpoint file of version 1: {message}",
                path.display()
            ),
        }
    }
}

impl std::error::Error for CheckpointError {}

/// Parse the content of one `checkpoints.json`. `path` names it in the error.
pub fn parse_checkpoints(json: &[u8], path: &Path) -> Result<Vec<Checkpoint>, CheckpointError> {
    let State::V1 { checkpoints } =
        serde_json::from_slice::<State>(json).map_err(|error| CheckpointError::Format {
            path: path.to_path_buf(),
            message: error.to_string(),
        })?;
    Ok(checkpoints
        .into_iter()
        .map(|raw| Checkpoint {
            fingerprint: raw.fingerprint,
            position: raw.position,
        })
        .collect())
}

/// The largest checkpoint file read: about 100 bytes a followed file.
const MAX_CHECKPOINT_BYTES: u64 = 64 << 20;

/// The checkpoints of the source whose data subdirectory is `source_dir`. A source that has not
/// written its file yet has none. Vector owns its data directory and the reader is root, so the
/// file is opened without following a link or blocking, and must be a regular file of a sane size.
pub fn read_source_checkpoints(source_dir: &Path) -> Result<Vec<Checkpoint>, CheckpointError> {
    let path = source_dir.join(CHECKPOINT_FILE_NAME);
    #[cfg(any(unix, windows))]
    let read = crate::policy::read_regular(&path, MAX_CHECKPOINT_BYTES).map(|(_, text)| text);
    #[cfg(not(any(unix, windows)))]
    let read = fs::read_to_string(&path);
    match read {
        Ok(json) => parse_checkpoints(json.as_bytes(), &path),
        Err(error) if error.kind() == io::ErrorKind::NotFound => Ok(Vec::new()),
        Err(error) => Err(CheckpointError::Io { path, error }),
    }
}

/// A read position and the source that holds it.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct SourcePosition {
    /// The source id: the name of its data subdirectory.
    pub source: String,
    pub position: u64,
}

/// Every file source's positions under one Vector data directory, by fingerprint checksum.
#[derive(Clone, Debug, Default)]
pub struct CheckpointIndex {
    by_checksum: HashMap<u64, Vec<SourcePosition>>,
    sources: Vec<String>,
}

impl CheckpointIndex {
    /// Read every `<data_dir>/<source id>/checkpoints.json`. Subdirectories without one (a disk
    /// buffer, an event log source, a source that has read nothing yet) contribute nothing. A
    /// missing data directory is an empty index.
    pub fn read(data_dir: &Path) -> Result<Self, CheckpointError> {
        let mut index = Self::default();
        let entries = match fs::read_dir(data_dir) {
            Ok(entries) => entries,
            Err(error) if error.kind() == io::ErrorKind::NotFound => return Ok(index),
            Err(error) => {
                return Err(CheckpointError::Io {
                    path: data_dir.to_path_buf(),
                    error,
                })
            }
        };
        let io_error = |error| CheckpointError::Io {
            path: data_dir.to_path_buf(),
            error,
        };
        let mut dirs = Vec::new();
        for entry in entries {
            let entry = entry.map_err(io_error)?;
            if entry.file_type().map_err(io_error)?.is_dir() {
                dirs.push(entry);
            }
        }
        dirs.sort_by_key(|entry| entry.file_name());
        for entry in dirs {
            let source = entry.file_name().to_string_lossy().into_owned();
            let dir = entry.path();
            if fs::symlink_metadata(dir.join(CHECKPOINT_FILE_NAME)).is_err() {
                continue;
            }
            index.add(&source, &read_source_checkpoints(&dir)?);
        }
        Ok(index)
    }

    /// Add one source's checkpoints.
    pub fn add(&mut self, source: &str, checkpoints: &[Checkpoint]) {
        self.sources.push(source.to_owned());
        for checkpoint in checkpoints {
            if let FileFingerprint::FirstLinesChecksum(checksum) = checkpoint.fingerprint {
                self.by_checksum
                    .entry(checksum)
                    .or_default()
                    .push(SourcePosition {
                        source: source.to_owned(),
                        position: checkpoint.position,
                    });
            }
        }
    }

    /// Add another data directory's index (a source with a `data_dir` of its own).
    pub fn merge(&mut self, other: CheckpointIndex) {
        for (checksum, positions) in other.by_checksum {
            self.by_checksum
                .entry(checksum)
                .or_default()
                .extend(positions);
        }
        self.sources.extend(other.sources);
    }

    /// Every position kept for a file with this checksum, in source order. The deletion rule
    /// needs exactly one.
    pub fn positions(&self, checksum: u64) -> &[SourcePosition] {
        self.by_checksum
            .get(&checksum)
            .map(Vec::as_slice)
            .unwrap_or(&[])
    }

    /// The sources that had a checkpoint file, sorted.
    pub fn sources(&self) -> &[String] {
        &self.sources
    }

    /// The number of checksum positions held for `source`.
    pub fn count_for(&self, source: &str) -> usize {
        self.by_checksum
            .values()
            .flatten()
            .filter(|position| position.source == source)
            .count()
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn parse(json: &str) -> Result<Vec<Checkpoint>, CheckpointError> {
        parse_checkpoints(json.as_bytes(), Path::new("checkpoints.json"))
    }

    #[test]
    fn vector_own_deserialization_sample_parses() {
        // test_checkpointer_deserialization in Vector's checkpointer.rs.
        let parsed = parse(
            r#"{
              "version": "1",
              "checkpoints": [
                { "fingerprint": { "dev_inode": [ 1, 2 ] }, "position": 1234,
                  "modified": "2021-07-12T18:19:11.769003Z" },
                { "fingerprint": { "first_line_checksum": 1234 }, "position": 1234,
                  "modified": "2021-07-12T18:19:11.769003Z" },
                { "fingerprint": { "first_lines_checksum": 78910 }, "position": 1234,
                  "modified": "2021-07-12T18:19:11.769003Z" }
              ]
            }"#,
        )
        .unwrap();
        assert_eq!(
            parsed,
            vec![
                Checkpoint {
                    fingerprint: FileFingerprint::DevInode(1, 2),
                    position: 1234
                },
                Checkpoint {
                    fingerprint: FileFingerprint::FirstLinesChecksum(1234),
                    position: 1234
                },
                Checkpoint {
                    fingerprint: FileFingerprint::FirstLinesChecksum(78910),
                    position: 1234
                },
            ]
        );
    }

    #[test]
    fn a_checksum_above_two_to_the_53_is_exact() {
        let parsed = parse(
            r#"{"version":"1","checkpoints":[{"fingerprint":{"first_lines_checksum":18446744073709551557},"position":9007199254740993}]}"#,
        )
        .unwrap();
        assert_eq!(
            parsed[0].fingerprint,
            FileFingerprint::FirstLinesChecksum(18_446_744_073_709_551_557)
        );
        assert_eq!(parsed[0].position, 9_007_199_254_740_993);
    }

    #[test]
    fn another_format_version_is_refused() {
        let error = parse(r#"{"version":"2","checkpoints":[]}"#).unwrap_err();
        assert!(matches!(error, CheckpointError::Format { .. }), "{error}");
        assert!(parse(r#"{"checkpoints":[]}"#).is_err());
    }

    #[test]
    fn an_unknown_fingerprint_kind_or_a_broken_file_is_refused() {
        assert!(parse(
            r#"{"version":"1","checkpoints":[{"fingerprint":{"something_new":1},"position":1}]}"#
        )
        .is_err());
        assert!(parse(
            r#"{"version":"1","checkpoints":[{"fingerprint":{"first_lines_checksum":-1},"position":1}]}"#
        )
        .is_err());
        assert!(parse(r#"{"version":"1","checkpoints":[{"#).is_err());
        assert!(parse("").is_err());
    }

    #[test]
    fn the_index_reads_every_source_and_skips_what_is_not_a_file_source() {
        let data = std::env::temp_dir().join(format!("hsm-logs-ckpt-{}", std::process::id()));
        let _ = fs::remove_dir_all(&data);
        for dir in ["files_a", "files_b", "buffer", "files_empty"] {
            fs::create_dir_all(data.join(dir)).unwrap();
        }
        fs::write(
            data.join("files_a").join(CHECKPOINT_FILE_NAME),
            r#"{"version":"1","checkpoints":[{"fingerprint":{"first_lines_checksum":7},"position":70},{"fingerprint":{"first_lines_checksum":8},"position":80}]}"#,
        )
        .unwrap();
        fs::write(
            data.join("files_b").join(CHECKPOINT_FILE_NAME),
            r#"{"version":"1","checkpoints":[{"fingerprint":{"first_lines_checksum":7},"position":71},{"fingerprint":{"dev_inode":[1,2]},"position":5}]}"#,
        )
        .unwrap();
        fs::write(data.join("buffer").join("buffer.db"), b"not ours").unwrap();
        fs::write(data.join("top-level-file"), b"ignored").unwrap();

        let index = CheckpointIndex::read(&data).unwrap();
        fs::remove_dir_all(&data).unwrap();

        assert_eq!(index.sources(), ["files_a", "files_b"]);
        assert_eq!(
            index.positions(7),
            [
                SourcePosition {
                    source: "files_a".into(),
                    position: 70
                },
                SourcePosition {
                    source: "files_b".into(),
                    position: 71
                },
            ]
        );
        assert_eq!(index.positions(8).len(), 1);
        assert!(index.positions(9).is_empty());
        assert_eq!(index.count_for("files_a"), 2);
        assert_eq!(index.count_for("files_b"), 1);
    }

    #[test]
    fn a_broken_source_file_fails_the_whole_index() {
        let data = std::env::temp_dir().join(format!("hsm-logs-ckpt-bad-{}", std::process::id()));
        let _ = fs::remove_dir_all(&data);
        fs::create_dir_all(data.join("files_a")).unwrap();
        fs::write(data.join("files_a").join(CHECKPOINT_FILE_NAME), b"{").unwrap();
        let result = CheckpointIndex::read(&data);
        fs::remove_dir_all(&data).unwrap();
        assert!(result.is_err());
    }

    /// A junction in the data directory is no source: the index reads nothing through it.
    #[cfg(all(windows, feature = "helper"))]
    #[test]
    fn a_junction_in_the_data_directory_is_not_a_source() {
        let root = crate::win::handles::tests::scratch("ckpt-junction");
        let data = root.join("data");
        let elsewhere = root.join("elsewhere");
        fs::create_dir_all(data.join("files_a")).unwrap();
        fs::create_dir_all(&elsewhere).unwrap();
        fs::write(
            data.join("files_a").join(CHECKPOINT_FILE_NAME),
            r#"{"version":"1","checkpoints":[{"fingerprint":{"first_lines_checksum":7},"position":70}]}"#,
        )
        .unwrap();
        fs::write(
            elsewhere.join(CHECKPOINT_FILE_NAME),
            r#"{"version":"1","checkpoints":[{"fingerprint":{"first_lines_checksum":9},"position":90}]}"#,
        )
        .unwrap();
        crate::win::handles::tests::junction(&data.join("files_linked"), &elsewhere);
        let index = CheckpointIndex::read(&data);
        fs::remove_dir(data.join("files_linked")).unwrap();
        fs::remove_dir_all(&root).unwrap();
        let index = index.unwrap();
        assert_eq!(index.sources(), ["files_a"]);
        assert!(index.positions(9).is_empty());
    }

    /// Vector owns its data directory: a checkpoint file that is a link, a FIFO or a device is
    /// refused, never followed or waited on by the root helper.
    #[cfg(unix)]
    #[test]
    fn a_checkpoint_file_that_is_no_regular_file_is_refused() {
        let data = std::env::temp_dir().join(format!("hsm-logs-ckpt-odd-{}", std::process::id()));
        let _ = fs::remove_dir_all(&data);
        let secret = data.join("secret.json");
        fs::create_dir_all(&data).unwrap();
        fs::write(&secret, r#"{"version":"1","checkpoints":[]}"#).unwrap();
        for (dir, make) in [
            (
                "files_link",
                Box::new(|path: &Path| std::os::unix::fs::symlink(&secret, path).unwrap())
                    as Box<dyn Fn(&Path)>,
            ),
            (
                "files_device",
                Box::new(|path: &Path| std::os::unix::fs::symlink("/dev/zero", path).unwrap()),
            ),
            (
                "files_fifo",
                Box::new(|path: &Path| {
                    let name = std::ffi::CString::new(path.as_os_str().as_encoded_bytes()).unwrap();
                    // SAFETY: mkfifo reads a NUL-terminated path.
                    assert_eq!(unsafe { libc::mkfifo(name.as_ptr(), 0o600) }, 0);
                }),
            ),
        ] {
            let source = data.join(dir);
            fs::create_dir_all(&source).unwrap();
            make(&source.join(CHECKPOINT_FILE_NAME));
            let result = read_source_checkpoints(&source);
            assert!(result.is_err(), "{dir}: {result:?}");
            fs::remove_dir_all(&source).unwrap();
        }
        fs::remove_dir_all(&data).unwrap();
    }

    #[test]
    fn a_missing_data_directory_or_checkpoint_file_is_empty() {
        let missing = std::env::temp_dir().join("hsm-logs-ckpt-does-not-exist");
        assert!(CheckpointIndex::read(&missing)
            .unwrap()
            .sources()
            .is_empty());
        assert!(read_source_checkpoints(&missing).unwrap().is_empty());
    }
}
