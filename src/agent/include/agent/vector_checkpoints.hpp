#pragma once

/// @file
/// @brief Vector's file checkpoints, read by the agent (product logs, #2040; ADR-0026 point 13).
///
/// Each file source keeps its read positions in `<data_dir>\<source id>\checkpoints.json`
/// (`lib/file-source-common/src/checkpointer.rs` in Vector 0.63):
///
///     {"version":"1","checkpoints":[{"fingerprint":{"first_lines_checksum":78910},"position":1234,
///       "modified":"2021-07-12T18:19:11.769003Z"}]}
///
/// No path is stored: a position belongs to a fingerprint (`vector_fingerprint.hpp`). The checksum
/// is a `u64` and often above 2^53, so it is read as an exact unsigned 64-bit integer, never through
/// a double.
///
/// Vector writes the file whole (`checkpoints.new.json`, then a rename), about once a second. The
/// agent reads only `checkpoints.json`: a copy that is one write behind holds positions that are
/// smaller or equal, which can only keep a file longer. A format other than version "1", an unknown
/// fingerprint kind or a malformed file is an error, never an empty set: the caller must then delete
/// nothing (fail closed).
///
/// The Linux agent has the same reader in Rust (`src/probe-linux/hsm-linux-probe-logs/src/checkpoints.rs`).

#include <cstdint>
#include <filesystem>
#include <map>
#include <string>
#include <string_view>
#include <vector>

namespace hsm::agent::logs
{
    /// The file name of a source's checkpoints in its data subdirectory.
    inline constexpr const char* kCheckpointFileName = "checkpoints.json";

    enum class StoredFingerprintKind
    {
        /// `first_lines_checksum` (written as `first_line_checksum` by older Vector versions).
        FirstLinesChecksum,
        /// `dev_inode`, for a source set to `fingerprint.strategy: device_and_inode`. The agent never
        /// writes such a source.
        DevInode,
    };

    /// A fingerprint as Vector stores it.
    struct StoredFingerprint
    {
        StoredFingerprintKind kind = StoredFingerprintKind::FirstLinesChecksum;
        /// The checksum for `FirstLinesChecksum`; the device for `DevInode`.
        std::uint64_t first = 0;
        /// The inode for `DevInode`; 0 otherwise.
        std::uint64_t second = 0;

        bool operator==(const StoredFingerprint& o) const { return kind == o.kind && first == o.first && second == o.second; }
    };

    /// One read position.
    struct Checkpoint
    {
        StoredFingerprint fingerprint;
        /// Bytes of the file Vector has read and, with acknowledgements, had accepted downstream.
        std::uint64_t position = 0;

        bool operator==(const Checkpoint& o) const { return fingerprint == o.fingerprint && position == o.position; }
    };

    /// Parse the content of one `checkpoints.json`; `path` names it in the error. Returns false and
    /// fills `error` (and leaves `out` empty) for anything but a version "1" file whose every entry
    /// is understood.
    bool ParseCheckpoints(std::string_view json, const std::filesystem::path& path,
                          std::vector<Checkpoint>& out, std::string& error);

    /// The checkpoints of the source whose data subdirectory is `source_dir`. A source that has not
    /// written its file yet has none (true, empty `out`). Returns false on a read or format error.
    bool ReadSourceCheckpoints(const std::filesystem::path& source_dir, std::vector<Checkpoint>& out,
                               std::string& error);

    /// A read position and the source that holds it.
    struct SourcePosition
    {
        /// The source id: the name of its data subdirectory (UTF-8).
        std::string source;
        std::uint64_t position = 0;

        bool operator==(const SourcePosition& o) const { return source == o.source && position == o.position; }
    };

    /// Every file source's positions under one Vector data directory, by fingerprint checksum.
    class CheckpointIndex
    {
    public:
        /// Read every `<data_dir>\<source id>\checkpoints.json`. Subdirectories without one (a disk
        /// buffer, an event log source, a source that has read nothing yet) contribute nothing. A
        /// missing data directory is an empty index. Returns false on any read or format error: the
        /// whole index is then unusable and the caller must delete nothing.
        static bool Read(const std::filesystem::path& data_dir, CheckpointIndex& out, std::string& error);

        /// Add one source's checkpoints.
        void Add(const std::string& source, const std::vector<Checkpoint>& checkpoints);

        /// Every position kept for a file with this checksum, in source order. The deletion rule
        /// needs exactly one.
        const std::vector<SourcePosition>& Positions(std::uint64_t checksum) const;

        /// The sources that had a checkpoint file, sorted.
        const std::vector<std::string>& Sources() const { return sources_; }

        /// The number of checksum positions held for `source`.
        std::size_t CountFor(const std::string& source) const;

    private:
        std::map<std::uint64_t, std::vector<SourcePosition>> by_checksum_;
        std::vector<std::string> sources_;
    };
} // namespace hsm::agent::logs
