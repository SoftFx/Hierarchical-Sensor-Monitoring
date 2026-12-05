//! Product logs on the host (epic #2034, step 5 #2040): the parts of the bundled Vector the agent
//! depends on.
//!
//! Vector reads and ships the log files; the agent deletes a file only once Vector's read position
//! for it equals its size, and only after the period the server keeps it (ADR-0026, points 11 and
//! 12). Vector keeps those positions in an internal file and keys them by a fingerprint of the
//! file's first line, so the agent recomputes the fingerprint and reads that file itself. Both are
//! Vector internals: the version is pinned (`src/vector/vector.pin`), and the test
//! `tests/bundled_vector.rs`, which `packaging/build-deb.sh` runs against the binary it packages,
//! checks this crate against what that Vector writes (point 11).
//!
//! * [`fingerprint`] — Vector's `first_lines_checksum` of a file (CRC-64/ECMA-182);
//! * [`checkpoints`] — `<data_dir>/<source id>/checkpoints.json`, read and indexed by fingerprint.
//!
//! The deletion rule and the root helper that applies it are later parts of #2040.

pub mod checkpoints;
pub mod fingerprint;
