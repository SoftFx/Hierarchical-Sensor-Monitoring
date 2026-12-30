//! Vector's file fingerprint, recomputed by the agent.
//!
//! Vector 0.63 identifies a file by `first_lines_checksum`: CRC-64/ECMA-182 over the first `lines`
//! lines of the file, newlines included, after skipping `ignored_header_bytes`, and over at most
//! `max_line_bytes` bytes (`lib/file-source-common/src/fingerprinter.rs`, `Fingerprinter`;
//! `src/sources/file.rs` for the defaults). This module reproduces it byte for byte, including the
//! cases where Vector has no fingerprint yet and so does not read the file at all:
//!
//! * a file shorter than two bytes (Vector first reads two bytes to look for the gzip magic);
//! * a file shorter than its ignored header;
//! * a file that ends before the `lines`-th newline while still shorter than `max_line_bytes`.
//!
//! When the `max_line_bytes` after the header hold fewer than `lines` newlines, Vector checksums
//! exactly those bytes; so does [`fingerprint_bytes`].
//!
//! A gzip file is fingerprinted by Vector over its decompressed content. The agent does not
//! decompress; it reports [`Fingerprint::Compressed`], and such a file is never deleted.

use std::fs::File;
use std::io::{self, Read};
use std::path::Path;

use crc::{Crc, CRC_64_ECMA_182};

/// Vector's checksum: `Crc::<u64>::new(&crc::CRC_64_ECMA_182)`.
const FINGERPRINT_CRC: Crc<u64> = Crc::<u64>::new(&CRC_64_ECMA_182);

/// The gzip magic Vector looks for in the first two bytes.
const GZIP_MAGIC: [u8; 2] = [0x1f, 0x8b];

/// Vector's default `max_line_bytes` of the file source: 100 KiB.
pub const DEFAULT_MAX_LINE_BYTES: usize = 100 * 1024;

/// The fingerprint options of one Vector file source. `Default` is Vector's default: one line, no
/// ignored header, 100 KiB.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct FingerprintSettings {
    /// `fingerprint.lines`. Vector treats 0 as 1, and so does this module.
    pub lines: usize,
    /// `fingerprint.ignored_header_bytes`.
    pub ignored_header_bytes: usize,
    /// The source's `max_line_bytes`, which also bounds the fingerprint.
    pub max_line_bytes: usize,
}

impl Default for FingerprintSettings {
    fn default() -> Self {
        Self {
            lines: 1,
            ignored_header_bytes: 0,
            max_line_bytes: DEFAULT_MAX_LINE_BYTES,
        }
    }
}

impl FingerprintSettings {
    /// How many bytes from the start of a file decide its fingerprint.
    pub fn bytes_needed(&self) -> usize {
        self.ignored_header_bytes
            .saturating_add(self.max_line_bytes)
    }
}

/// What the agent knows about a file's identity in Vector's eyes.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Fingerprint {
    /// Vector's `first_lines_checksum` of the file.
    Checksum(u64),
    /// The file does not yet hold what the fingerprint needs. Vector has not read it and keeps no
    /// position for it.
    TooShort,
    /// A gzip file: Vector fingerprints its decompressed content, the agent does not.
    Compressed,
}

/// The fingerprint of the file at `path`, reading at most [`FingerprintSettings::bytes_needed`]
/// bytes of it.
pub fn fingerprint_file(path: &Path, settings: &FingerprintSettings) -> io::Result<Fingerprint> {
    fingerprint_reader(File::open(path)?, settings)
}

/// The fingerprint of the content `reader` yields from the start of a file.
pub fn fingerprint_reader<R: Read>(
    reader: R,
    settings: &FingerprintSettings,
) -> io::Result<Fingerprint> {
    let needed = settings.bytes_needed();
    let mut prefix = Vec::with_capacity(needed.min(64 * 1024));
    reader
        .take(u64::try_from(needed).unwrap_or(u64::MAX))
        .read_to_end(&mut prefix)?;
    Ok(fingerprint_bytes(&prefix, settings))
}

/// The fingerprint of a file whose first bytes are `prefix`. `prefix` is the whole file when it
/// is shorter than [`FingerprintSettings::bytes_needed`]; bytes past that length are ignored.
pub fn fingerprint_bytes(prefix: &[u8], settings: &FingerprintSettings) -> Fingerprint {
    // Vector reads two bytes for the gzip check first; a shorter file has no fingerprint.
    if prefix.len() < GZIP_MAGIC.len() {
        return Fingerprint::TooShort;
    }
    if prefix[..GZIP_MAGIC.len()] == GZIP_MAGIC {
        return Fingerprint::Compressed;
    }
    // The header must be there in full.
    let Some(content) = prefix.get(settings.ignored_header_bytes..) else {
        return Fingerprint::TooShort;
    };
    let window = &content[..content.len().min(settings.max_line_bytes)];

    let mut remaining = settings.lines.max(1);
    for (pos, &byte) in window.iter().enumerate() {
        if byte == b'\n' {
            if remaining <= 1 {
                return Fingerprint::Checksum(checksum(&window[..=pos]));
            }
            remaining -= 1;
        }
    }

    // Too few newlines: Vector checksums a full window, and waits for more data otherwise.
    if window.len() == settings.max_line_bytes {
        Fingerprint::Checksum(checksum(window))
    } else {
        Fingerprint::TooShort
    }
}

/// CRC-64/ECMA-182 of `bytes`, as Vector computes it.
pub fn checksum(bytes: &[u8]) -> u64 {
    FINGERPRINT_CRC.checksum(bytes)
}

#[cfg(test)]
mod tests {
    use super::*;

    fn settings(
        lines: usize,
        ignored_header_bytes: usize,
        max_line_bytes: usize,
    ) -> FingerprintSettings {
        FingerprintSettings {
            lines,
            ignored_header_bytes,
            max_line_bytes,
        }
    }

    #[test]
    fn the_checksum_is_crc_64_ecma_182() {
        // The catalogue's check value of CRC-64/ECMA-182 (poly 0x42F0E1EBA9EA3693, init 0, no
        // reflection, no final xor).
        assert_eq!(checksum(b"123456789"), 0x6C40_DF5F_0B49_7347);
        assert_eq!(checksum(b""), 0);
    }

    #[test]
    fn the_default_fingerprint_is_the_first_line_with_its_newline() {
        let d = FingerprintSettings::default();
        assert_eq!(
            fingerprint_bytes(b"first line\nsecond\n", &d),
            Fingerprint::Checksum(checksum(b"first line\n"))
        );
        // The rest of the file does not matter.
        assert_eq!(
            fingerprint_bytes(b"first line\nsomething else\nmore", &d),
            fingerprint_bytes(b"first line\nsecond\n", &d)
        );
    }

    #[test]
    fn a_crlf_line_keeps_its_carriage_return() {
        assert_eq!(
            fingerprint_bytes(b"first\r\nsecond\r\n", &FingerprintSettings::default()),
            Fingerprint::Checksum(checksum(b"first\r\n"))
        );
        assert_ne!(
            fingerprint_bytes(b"first\r\n", &FingerprintSettings::default()),
            fingerprint_bytes(b"first\n", &FingerprintSettings::default())
        );
    }

    #[test]
    fn a_file_without_a_complete_first_line_has_no_fingerprint() {
        let d = FingerprintSettings::default();
        assert_eq!(
            fingerprint_bytes(b"no newline yet", &d),
            Fingerprint::TooShort
        );
        assert_eq!(fingerprint_bytes(b"", &d), Fingerprint::TooShort);
    }

    #[test]
    fn a_file_shorter_than_two_bytes_has_no_fingerprint_even_with_a_newline() {
        // Vector's gzip check reads two bytes before anything else.
        assert_eq!(
            fingerprint_bytes(b"\n", &FingerprintSettings::default()),
            Fingerprint::TooShort
        );
        assert_eq!(
            fingerprint_bytes(b"x\n", &FingerprintSettings::default()),
            Fingerprint::Checksum(checksum(b"x\n"))
        );
    }

    #[test]
    fn several_lines_are_checksummed_together() {
        let two = settings(2, 0, DEFAULT_MAX_LINE_BYTES);
        assert_eq!(
            fingerprint_bytes(b"one\ntwo\nthree\n", &two),
            Fingerprint::Checksum(checksum(b"one\ntwo\n"))
        );
        assert_eq!(fingerprint_bytes(b"one\ntwo", &two), Fingerprint::TooShort);
        // Zero lines is one line, as in Vector.
        assert_eq!(
            fingerprint_bytes(b"one\ntwo\n", &settings(0, 0, DEFAULT_MAX_LINE_BYTES)),
            Fingerprint::Checksum(checksum(b"one\n"))
        );
    }

    #[test]
    fn the_ignored_header_is_skipped_and_must_be_complete() {
        let header = settings(1, 6, DEFAULT_MAX_LINE_BYTES);
        assert_eq!(
            fingerprint_bytes(b"HEADERfirst\nsecond\n", &header),
            Fingerprint::Checksum(checksum(b"first\n"))
        );
        // Two files that differ only in the header share a fingerprint.
        assert_eq!(
            fingerprint_bytes(b"HEAD-1first\n", &header),
            fingerprint_bytes(b"HEAD-2first\n", &header)
        );
        assert_eq!(fingerprint_bytes(b"HEAD", &header), Fingerprint::TooShort);
        // The header itself may hold newlines; they do not count as lines.
        assert_eq!(
            fingerprint_bytes(b"a\nb\nc\nfirst\n", &header),
            Fingerprint::Checksum(checksum(b"first\n"))
        );
    }

    #[test]
    fn a_first_line_longer_than_max_line_bytes_is_cut_there() {
        let short = settings(1, 0, 8);
        assert_eq!(
            fingerprint_bytes(b"0123456789abcdef\nnext\n", &short),
            Fingerprint::Checksum(checksum(b"01234567"))
        );
        // Exactly a full window without a newline is a fingerprint, one byte less is not.
        assert_eq!(
            fingerprint_bytes(b"01234567", &short),
            Fingerprint::Checksum(checksum(b"01234567"))
        );
        assert_eq!(fingerprint_bytes(b"0123456", &short), Fingerprint::TooShort);
        // A newline just past the window is not seen.
        assert_eq!(
            fingerprint_bytes(b"01234567\n", &short),
            Fingerprint::Checksum(checksum(b"01234567"))
        );
        // The window counts after the header.
        assert_eq!(
            fingerprint_bytes(b"HH0123456789", &settings(1, 2, 8)),
            Fingerprint::Checksum(checksum(b"01234567"))
        );
    }

    #[test]
    fn a_gzip_file_is_reported_as_compressed() {
        assert_eq!(
            fingerprint_bytes(
                &[0x1f, 0x8b, 0x08, 0x00, b'\n'],
                &FingerprintSettings::default()
            ),
            Fingerprint::Compressed
        );
    }

    #[test]
    fn the_reader_reads_no_more_than_the_fingerprint_needs() {
        let short = settings(1, 2, 8);
        assert_eq!(short.bytes_needed(), 10);
        // A long file with no early newline: the window is full, the rest is never read.
        let long = vec![b'x'; 1 << 20];
        assert_eq!(
            fingerprint_reader(&long[..], &short).unwrap(),
            Fingerprint::Checksum(checksum(b"xxxxxxxx"))
        );
    }

    #[test]
    fn a_file_on_disk_gives_the_same_fingerprint_as_its_bytes() {
        let dir = std::env::temp_dir().join(format!("hsm-logs-fp-{}", std::process::id()));
        std::fs::create_dir_all(&dir).unwrap();
        let path = dir.join("a.log");
        std::fs::write(&path, b"first line\nsecond\n").unwrap();
        let from_file = fingerprint_file(&path, &FingerprintSettings::default()).unwrap();
        std::fs::remove_dir_all(&dir).unwrap();
        assert_eq!(from_file, Fingerprint::Checksum(checksum(b"first line\n")));
    }
}
