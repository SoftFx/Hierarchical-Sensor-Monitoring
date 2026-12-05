#pragma once

/// @file
/// @brief Vector's file fingerprint, recomputed by the agent (product logs, #2040; ADR-0026 point 13).
///
/// Vector 0.63 identifies a file by `first_lines_checksum`: CRC-64/ECMA-182 over the first `lines`
/// lines of the file, newlines included, after skipping `ignored_header_bytes`, and over at most
/// `max_line_bytes` bytes (`lib/file-source-common/src/fingerprinter.rs`, `Fingerprinter`;
/// `src/sources/file.rs` for the defaults). This module reproduces it byte for byte, including the
/// cases where Vector has no fingerprint yet and so does not read the file at all:
///
/// * a file shorter than two bytes (Vector first reads two bytes to look for the gzip magic);
/// * a file shorter than its ignored header;
/// * a file that ends before the `lines`-th newline while still shorter than `max_line_bytes`.
///
/// When the `max_line_bytes` after the header hold fewer than `lines` newlines, Vector checksums
/// exactly those bytes; so does `FingerprintBytes`. A CRLF line keeps its carriage return.
///
/// A gzip file is fingerprinted by Vector over its decompressed content. The agent does not
/// decompress; it reports `FingerprintKind::Compressed`, and such a file is never deleted.
///
/// The Linux agent has the same code in Rust (`src/probe-linux/hsm-linux-probe-logs/src/fingerprint.rs`);
/// both are checked against the Vector binary pinned in `src/vector/vector.pin`.

#include <cstddef>
#include <cstdint>
#include <filesystem>
#include <functional>
#include <string>

namespace hsm::agent::logs
{
    /// Vector's default `max_line_bytes` of the file source: 100 KiB.
    inline constexpr std::size_t kDefaultMaxLineBytes = 100 * 1024;

    /// The fingerprint options of one Vector file source. The defaults are Vector's: one line, no
    /// ignored header, 100 KiB.
    struct FingerprintSettings
    {
        /// `fingerprint.lines`. Vector treats 0 as 1, and so does this module.
        std::size_t lines = 1;
        /// `fingerprint.ignored_header_bytes`.
        std::size_t ignored_header_bytes = 0;
        /// The source's `max_line_bytes`, which also bounds the fingerprint.
        std::size_t max_line_bytes = kDefaultMaxLineBytes;

        /// How many bytes from the start of a file decide its fingerprint (saturating).
        std::size_t BytesNeeded() const;
    };

    enum class FingerprintKind
    {
        /// Vector's `first_lines_checksum` of the file is `Fingerprint::checksum`.
        Checksum,
        /// The file does not yet hold what the fingerprint needs. Vector has not read it and keeps no
        /// position for it.
        TooShort,
        /// A gzip file: Vector fingerprints its decompressed content, the agent does not.
        Compressed,
    };

    /// What the agent knows about a file's identity in Vector's eyes.
    struct Fingerprint
    {
        FingerprintKind kind = FingerprintKind::TooShort;
        /// Meaningful only for `FingerprintKind::Checksum`; 0 otherwise.
        std::uint64_t checksum = 0;

        static Fingerprint Checksum(std::uint64_t value) { return { FingerprintKind::Checksum, value }; }
        static Fingerprint TooShort() { return { FingerprintKind::TooShort, 0 }; }
        static Fingerprint Compressed() { return { FingerprintKind::Compressed, 0 }; }

        bool operator==(const Fingerprint& other) const { return kind == other.kind && checksum == other.checksum; }
        bool operator!=(const Fingerprint& other) const { return !(*this == other); }
    };

    /// CRC-64/ECMA-182 of `size` bytes at `data` (poly 0x42F0E1EBA9EA3693, init 0, no reflection, no
    /// final xor), as Vector computes it (`crc::CRC_64_ECMA_182`).
    std::uint64_t Crc64Ecma182(const void* data, std::size_t size);

    /// The fingerprint of a file whose first bytes are `prefix` (`size` of them). `prefix` is the
    /// whole file when it is shorter than `FingerprintSettings::BytesNeeded`; bytes past that length
    /// are ignored.
    Fingerprint FingerprintBytes(const void* prefix, std::size_t size, const FingerprintSettings& settings);

    /// A file opened for reading that shares read, write AND delete (Windows): while the agent holds
    /// it, a writer keeps writing, a logger renames or deletes it at rotation, and Vector renames
    /// `checkpoints.new.json` over `checkpoints.json`. `std::ifstream` does not share delete.
    class SharedReadFile
    {
    public:
        SharedReadFile() = default;
        SharedReadFile(const SharedReadFile&) = delete;
        SharedReadFile& operator=(const SharedReadFile&) = delete;
        ~SharedReadFile();

        /// Returns false and fills `error` when the file cannot be opened.
        bool Open(const std::filesystem::path& path, std::string& error);
        /// The Windows `HANDLE`, or null when not open.
        void* Handle() const { return handle_; }
        /// Reads the whole file from offset 0.
        bool ReadAll(std::string& out, std::string& error);

    private:
        void* handle_ = nullptr;
        std::string name_;
    };

    /// Reads up to `size` bytes at `offset` into `buffer`; `got` < `size` only at the end of the file.
    /// Returns false (with `error`) on a read error.
    using ReadAt = std::function<bool(std::uint64_t offset, void* buffer, std::size_t size, std::size_t& got,
                                      std::string& error)>;

    /// The fingerprint of the content `read` yields from the start of a file. It reads in small
    /// chunks and stops as soon as the fingerprint is decided (the `lines`-th newline inside the
    /// window, the gzip magic, the end of the file), never past `BytesNeeded()`: a file is not read
    /// 4 MiB deep on every pass just because `max_line_bytes` is that large.
    bool FingerprintStream(const ReadAt& read, const FingerprintSettings& settings, Fingerprint& out,
                           std::string& error);

    /// The fingerprint of the open file `handle` (a Windows `HANDLE` with read access), read from
    /// offset 0 whatever its file position. The deletion rule (ADR-0026 point 12) fingerprints a file
    /// through the very handle it then deletes it with.
    bool FingerprintHandle(void* handle, const FingerprintSettings& settings, Fingerprint& out, std::string& error);

    /// The fingerprint of the file at `path`. The file is opened sharing read, write AND delete, so
    /// the agent never blocks a writer, a rename-based log rotation or Vector's own rename. Returns
    /// false and fills `error` when the file cannot be opened or read; `out` is then unchanged.
    bool FingerprintFile(const std::filesystem::path& path, const FingerprintSettings& settings,
                         Fingerprint& out, std::string& error);
} // namespace hsm::agent::logs
