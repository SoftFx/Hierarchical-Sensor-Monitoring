// Product logs (#2040, part W1): the agent's Vector. Name-dispatched like hsm_agent_tests:
// `hsm_agent_vector_tests <test_name>` exits 0 on pass, 77 on skip, any other non-zero on failure.
//
//   vector_fingerprint_*   Vector's file fingerprint (mirrors hsm-linux-probe-logs/src/fingerprint.rs)
//   vector_checkpoints_*   checkpoints.json and the index (mirrors .../src/checkpoints.rs)
//   vector_service_*       install / update / uninstall against a fake SCM (no service is touched)
//   vector_bundled_*       the reader against the real pinned vector.exe named by HSM_VECTOR_BIN
//                          (mirrors .../tests/bundled_vector.rs); skipped without it unless
//                          HSM_VECTOR_REQUIRED=1, which the release and CI lanes set

#ifndef _CRT_SECURE_NO_WARNINGS
#define _CRT_SECURE_NO_WARNINGS // std::getenv
#endif

#include "agent/vector_checkpoints.hpp"
#include "agent/vector_fingerprint.hpp"
#include "agent/vector_service.hpp"
#include "agent/vector_state_acl.hpp"

#include <nlohmann/json.hpp>

#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#ifndef NOMINMAX
#define NOMINMAX
#endif
#include <windows.h>

#include <aclapi.h>
#include <sddl.h>

#include <algorithm>
#include <chrono>
#include <cstdlib>
#include <cstring>
#include <filesystem>
#include <fstream>
#include <functional>
#include <iomanip>
#include <iostream>
#include <map>
#include <sstream>
#include <string>
#include <thread>
#include <vector>

namespace
{
    namespace fs = std::filesystem;
    using namespace hsm::agent::logs;

    int g_failures = 0;
    bool g_skipped = false;

    void Check(bool condition, const std::string& message)
    {
        if (!condition)
        {
            std::cerr << "  FAIL: " << message << '\n';
            ++g_failures;
        }
    }

    std::string Hex(std::uint64_t value)
    {
        std::ostringstream out;
        out << "0x" << std::hex << std::setw(16) << std::setfill('0') << value;
        return out.str();
    }

    std::string Describe(const Fingerprint& f)
    {
        switch (f.kind)
        {
        case FingerprintKind::Checksum: return "Checksum(" + Hex(f.checksum) + ")";
        case FingerprintKind::TooShort: return "TooShort";
        case FingerprintKind::Compressed: return "Compressed";
        }
        return "?";
    }

    void CheckFp(const Fingerprint& actual, const Fingerprint& expected, const std::string& message)
    {
        if (actual != expected)
        {
            std::cerr << "  FAIL: " << message << " (got " << Describe(actual) << ", expected " << Describe(expected) << ")\n";
            ++g_failures;
        }
    }

    std::uint64_t Crc(const std::string& bytes) { return Crc64Ecma182(bytes.data(), bytes.size()); }

    Fingerprint Fp(const std::string& bytes, const FingerprintSettings& settings = {})
    {
        return FingerprintBytes(bytes.data(), bytes.size(), settings);
    }

    FingerprintSettings Settings(std::size_t lines, std::size_t header, std::size_t max_line_bytes)
    {
        FingerprintSettings s;
        s.lines = lines;
        s.ignored_header_bytes = header;
        s.max_line_bytes = max_line_bytes;
        return s;
    }

    fs::path ScratchDir(const std::string& tag)
    {
        const auto nanos = std::chrono::steady_clock::now().time_since_epoch().count();
        fs::path dir = fs::temp_directory_path() /
                       ("hsm-vector-" + tag + "-" + std::to_string(GetCurrentProcessId()) + "-" + std::to_string(nanos));
        fs::create_directories(dir);
        return dir;
    }

    void WriteFile(const fs::path& path, const std::string& content)
    {
        fs::create_directories(path.parent_path());
        std::ofstream out(path, std::ios::binary);
        out.write(content.data(), static_cast<std::streamsize>(content.size()));
    }

    std::string ReadFile(const fs::path& path)
    {
        std::ifstream in(path, std::ios::binary);
        std::ostringstream out;
        out << in.rdbuf();
        return out.str();
    }

    // --- Fingerprint ----------------------------------------------------------------------------

    void ChecksumIsCrc64Ecma182()
    {
        // The catalogue's check value of CRC-64/ECMA-182.
        Check(Crc("123456789") == 0x6C40DF5F0B497347ULL, "check value of CRC-64/ECMA-182");
        Check(Crc("") == 0, "empty input");
    }

    void DefaultIsFirstLineWithNewline()
    {
        CheckFp(Fp("first line\nsecond\n"), Fingerprint::Checksum(Crc("first line\n")), "first line with newline");
        CheckFp(Fp("first line\nsomething else\nmore"), Fp("first line\nsecond\n"), "the rest does not matter");
    }

    void CrlfKeepsCarriageReturn()
    {
        CheckFp(Fp("first\r\nsecond\r\n"), Fingerprint::Checksum(Crc("first\r\n")), "CRLF line keeps CR");
        Check(Fp("first\r\n") != Fp("first\n"), "CRLF and LF first lines differ");
    }

    void IncompleteFirstLineHasNone()
    {
        CheckFp(Fp("no newline yet"), Fingerprint::TooShort(), "no newline yet");
        CheckFp(Fp(""), Fingerprint::TooShort(), "empty file");
    }

    void ShorterThanTwoBytesHasNone()
    {
        CheckFp(Fp("\n"), Fingerprint::TooShort(), "one newline byte");
        CheckFp(Fp("x\n"), Fingerprint::Checksum(Crc("x\n")), "two bytes");
    }

    void SeveralLinesChecksummedTogether()
    {
        const auto two = Settings(2, 0, kDefaultMaxLineBytes);
        CheckFp(Fp("one\ntwo\nthree\n", two), Fingerprint::Checksum(Crc("one\ntwo\n")), "lines: 2");
        CheckFp(Fp("one\ntwo", two), Fingerprint::TooShort(), "lines: 2, second incomplete");
        CheckFp(Fp("one\ntwo\n", Settings(0, 0, kDefaultMaxLineBytes)), Fingerprint::Checksum(Crc("one\n")), "lines: 0 is 1");
    }

    void IgnoredHeaderSkippedAndComplete()
    {
        const auto header = Settings(1, 6, kDefaultMaxLineBytes);
        CheckFp(Fp("HEADERfirst\nsecond\n", header), Fingerprint::Checksum(Crc("first\n")), "header skipped");
        CheckFp(Fp("HEAD-1first\n", header), Fp("HEAD-2first\n", header), "different headers, same fingerprint");
        CheckFp(Fp("HEAD", header), Fingerprint::TooShort(), "incomplete header");
        CheckFp(Fp("a\nb\nc\nfirst\n", header), Fingerprint::Checksum(Crc("first\n")), "newlines in the header do not count");
    }

    void LongFirstLineCutAtMaxLineBytes()
    {
        const auto shrt = Settings(1, 0, 8);
        CheckFp(Fp("0123456789abcdef\nnext\n", shrt), Fingerprint::Checksum(Crc("01234567")), "cut at max_line_bytes");
        CheckFp(Fp("01234567", shrt), Fingerprint::Checksum(Crc("01234567")), "exactly a full window");
        CheckFp(Fp("0123456", shrt), Fingerprint::TooShort(), "one byte less");
        CheckFp(Fp("01234567\n", shrt), Fingerprint::Checksum(Crc("01234567")), "newline just past the window");
        CheckFp(Fp("HH0123456789", Settings(1, 2, 8)), Fingerprint::Checksum(Crc("01234567")), "window after header");
    }

    void GzipIsCompressed()
    {
        CheckFp(Fp(std::string("\x1f\x8b\x08\x00\n", 5)), Fingerprint::Compressed(), "gzip magic");
    }

    // A reader over `content` that records how many bytes were asked for.
    struct CountingReader
    {
        std::string content;
        std::size_t requested = 0;

        ReadAt Fn()
        {
            return [this](std::uint64_t offset, void* buffer, std::size_t size, std::size_t& got, std::string&) {
                requested += size;
                const std::size_t start = offset < content.size() ? static_cast<std::size_t>(offset) : content.size();
                got = (std::min)(size, content.size() - start);
                std::memcpy(buffer, content.data() + start, got);
                return true;
            };
        }
    };

    void StreamStopsOnceDecided()
    {
        FingerprintSettings big;
        big.max_line_bytes = 4 * 1024 * 1024;
        std::string tail(8 * 1024 * 1024, 'y');

        CountingReader first{ "first line\n" + tail };
        Fingerprint fp;
        std::string error;
        Check(FingerprintStream(first.Fn(), big, fp, error), error);
        CheckFp(fp, Fingerprint::Checksum(Crc("first line\n")), "first line found");
        Check(first.requested <= 64 * 1024, "stops at the first newline, read " + std::to_string(first.requested) + " bytes");

        FingerprintSettings two = big;
        two.lines = 2;
        CountingReader second{ "one\n" + std::string(100 * 1024, 'z') + "\n" + tail };
        Check(FingerprintStream(second.Fn(), two, fp, error), error);
        CheckFp(fp, Fingerprint::Checksum(Crc("one\n" + std::string(100 * 1024, 'z') + "\n")), "lines: 2 across chunks");
        Check(second.requested <= 200 * 1024, "stops at the second newline, read " + std::to_string(second.requested) + " bytes");

        CountingReader gzip{ std::string("\x1f\x8b", 2) + tail };
        Check(FingerprintStream(gzip.Fn(), big, fp, error), error);
        CheckFp(fp, Fingerprint::Compressed(), "gzip");
        Check(gzip.requested <= 64 * 1024, "gzip decided on the first chunk");

        // No newline: the whole window is read, never more.
        CountingReader none{ std::string(9 * 1024 * 1024, 'n') };
        Check(FingerprintStream(none.Fn(), big, fp, error), error);
        CheckFp(fp, Fingerprint::Checksum(Crc(std::string(4 * 1024 * 1024, 'n'))), "full window");
        Check(none.requested == big.BytesNeeded(), "read exactly the window: " + std::to_string(none.requested));

        // The same answers as FingerprintBytes over every fingerprint case, read in small chunks.
        for (const std::string& content : { std::string("x"), std::string("ab"), std::string("HEADERfirst\nsecond\n"),
                                            std::string("a\r\nb\r\n"), std::string("no newline") })
        {
            for (const auto& settings : { Settings(1, 0, kDefaultMaxLineBytes), Settings(2, 0, 8), Settings(1, 6, 4) })
            {
                CountingReader reader{ content };
                Check(FingerprintStream(reader.Fn(), settings, fp, error), error);
                CheckFp(fp, Fp(content, settings), "stream = bytes for '" + content + "'");
            }
        }
    }

    // Rust's std::fs::rename on Windows, which Vector's checkpointer uses: FileRenameInfoEx with
    // POSIX semantics, replacing the target. It replaces a file that others hold open only when every
    // such handle shares delete. Returns the Win32 error, ERROR_SUCCESS on success.
    DWORD PosixRenameReplacing(const fs::path& from, const fs::path& to)
    {
        const HANDLE file = CreateFileW(from.c_str(), DELETE | SYNCHRONIZE, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
                                        nullptr, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, nullptr);
        if (file == INVALID_HANDLE_VALUE)
            return GetLastError();
        const std::wstring target = to.wstring();
        std::vector<BYTE> buffer(sizeof(FILE_RENAME_INFO) + target.size() * sizeof(wchar_t));
        auto* info = reinterpret_cast<FILE_RENAME_INFO*>(buffer.data());
        info->Flags = 0x1 /*FILE_RENAME_FLAG_REPLACE_IF_EXISTS*/ | 0x2 /*FILE_RENAME_FLAG_POSIX_SEMANTICS*/;
        info->RootDirectory = nullptr;
        info->FileNameLength = static_cast<DWORD>(target.size() * sizeof(wchar_t));
        std::memcpy(info->FileName, target.c_str(), target.size() * sizeof(wchar_t));
        const BOOL ok = SetFileInformationByHandle(file, static_cast<FILE_INFO_BY_HANDLE_CLASS>(22) /*FileRenameInfoEx*/,
                                                   info, static_cast<DWORD>(buffer.size()));
        const DWORD code = ok ? ERROR_SUCCESS : GetLastError();
        CloseHandle(file);
        return code;
    }

    void OpenFileDoesNotBlockRenameOrDelete()
    {
        const fs::path dir = ScratchDir("share");
        WriteFile(dir / "app.log", "first line\nsecond\n");
        {
            SharedReadFile file;
            std::string error;
            Check(file.Open(dir / "app.log", error), "open: " + error);
            // What a logger does at rotation and what Vector does with checkpoints.new.json.
            const BOOL moved = MoveFileExW((dir / "app.log").c_str(), (dir / "app.1.log").c_str(), 0);
            const DWORD move_error = moved ? 0 : GetLastError();
            Check(moved != FALSE, "a rename succeeds while the agent reads the file (error " + std::to_string(move_error) + ")");
            Fingerprint fp;
            Check(FingerprintHandle(file.Handle(), {}, fp, error), "fingerprint through the handle: " + error);
            CheckFp(fp, Fingerprint::Checksum(Crc("first line\n")), "the handle still reads the original file");
            const BOOL deleted = DeleteFileW((dir / (moved ? "app.1.log" : "app.log")).c_str());
            const DWORD delete_error = deleted ? 0 : GetLastError();
            Check(deleted != FALSE, "a delete succeeds while the agent reads the file (error " + std::to_string(delete_error) + ")");
        }
        // Vector's own pattern on the checkpoint file: write a new copy, rename it over the old one.
        WriteFile(dir / "checkpoints.json", "old");
        {
            SharedReadFile file;
            std::string error;
            Check(file.Open(dir / "checkpoints.json", error), "open checkpoints: " + error);
            WriteFile(dir / "checkpoints.new.json", "new");
            const DWORD renamed = PosixRenameReplacing(dir / "checkpoints.new.json", dir / "checkpoints.json");
            Check(renamed == ERROR_SUCCESS,
                  "Vector's rename over checkpoints.json succeeds while the agent reads it (error " + std::to_string(renamed) + ")");
            std::string content;
            Check(file.ReadAll(content, error) && content == "old", "the open handle reads the copy it opened");
        }
        std::error_code ec;
        fs::remove_all(dir, ec);
    }

    void FileReadsNoMoreThanNeeded()
    {
        const auto shrt = Settings(1, 2, 8);
        Check(shrt.BytesNeeded() == 10, "bytes needed = header + max_line_bytes");
        Check(Settings(1, static_cast<std::size_t>(-1), 8).BytesNeeded() == static_cast<std::size_t>(-1), "saturating");

        const fs::path dir = ScratchDir("fp");
        WriteFile(dir / "a.log", "first line\nsecond\n");
        WriteFile(dir / "long.log", std::string(1 << 20, 'x'));
        Fingerprint plain;
        Fingerprint lng;
        std::string error;
        Check(FingerprintFile(dir / "a.log", {}, plain, error), "fingerprint a.log: " + error);
        Check(FingerprintFile(dir / "long.log", shrt, lng, error), "fingerprint long.log: " + error);
        Fingerprint missing;
        Check(!FingerprintFile(dir / "missing.log", {}, missing, error), "a missing file is an error");
        std::error_code ec;
        fs::remove_all(dir, ec);
        CheckFp(plain, Fingerprint::Checksum(Crc("first line\n")), "file on disk = its bytes");
        CheckFp(lng, Fingerprint::Checksum(Crc("xxxxxxxx")), "a long file without a newline: the window");
    }

    // --- Checkpoints ----------------------------------------------------------------------------

    bool Parse(const std::string& json, std::vector<Checkpoint>& out, std::string& error)
    {
        return ParseCheckpoints(json, "checkpoints.json", out, error);
    }

    void VectorOwnSampleParses()
    {
        // test_checkpointer_deserialization in Vector's checkpointer.rs.
        std::vector<Checkpoint> parsed;
        std::string error;
        Check(Parse(R"({
              "version": "1",
              "checkpoints": [
                { "fingerprint": { "dev_inode": [ 1, 2 ] }, "position": 1234,
                  "modified": "2021-07-12T18:19:11.769003Z" },
                { "fingerprint": { "first_line_checksum": 1234 }, "position": 1234,
                  "modified": "2021-07-12T18:19:11.769003Z" },
                { "fingerprint": { "first_lines_checksum": 78910 }, "position": 1234,
                  "modified": "2021-07-12T18:19:11.769003Z" }
              ]
            })", parsed, error), "Vector's sample parses: " + error);
        const std::vector<Checkpoint> expected = {
            { { StoredFingerprintKind::DevInode, 1, 2 }, 1234 },
            { { StoredFingerprintKind::FirstLinesChecksum, 1234, 0 }, 1234 },
            { { StoredFingerprintKind::FirstLinesChecksum, 78910, 0 }, 1234 },
        };
        Check(parsed == expected, "the three checkpoints as Vector wrote them");
    }

    void ChecksumAboveTwoTo53IsExact()
    {
        std::vector<Checkpoint> parsed;
        std::string error;
        Check(Parse(R"({"version":"1","checkpoints":[{"fingerprint":{"first_lines_checksum":18446744073709551557},"position":9007199254740993}]})",
                  parsed, error), "large values parse: " + error);
        Check(parsed.size() == 1 && parsed[0].fingerprint.first == 18446744073709551557ULL, "checksum exact");
        Check(parsed.size() == 1 && parsed[0].position == 9007199254740993ULL, "position exact");
    }

    void AnotherVersionIsRefused()
    {
        std::vector<Checkpoint> parsed;
        std::string error;
        Check(!Parse(R"({"version":"2","checkpoints":[]})", parsed, error), "version 2 refused");
        Check(error.find("version 1") != std::string::npos, "the error names the expected format: " + error);
        Check(!Parse(R"({"checkpoints":[]})", parsed, error), "no version refused");
        Check(!Parse(R"({"version":1,"checkpoints":[]})", parsed, error), "numeric version refused");
        Check(!Parse(R"({"version":"1"})", parsed, error), "no checkpoints refused");
    }

    void UnknownKindOrBrokenFileIsRefused()
    {
        std::vector<Checkpoint> parsed;
        std::string error;
        Check(!Parse(R"({"version":"1","checkpoints":[{"fingerprint":{"something_new":1},"position":1}]})", parsed, error), "unknown kind");
        Check(!Parse(R"({"version":"1","checkpoints":[{"fingerprint":{"first_lines_checksum":-1},"position":1}]})", parsed, error), "negative checksum");
        Check(!Parse(R"({"version":"1","checkpoints":[{"fingerprint":{"first_lines_checksum":1.5},"position":1}]})", parsed, error), "fractional checksum");
        Check(!Parse(R"({"version":"1","checkpoints":[{"fingerprint":{"first_lines_checksum":18446744073709551616},"position":1}]})", parsed, error), "checksum above u64");
        Check(!Parse(R"({"version":"1","checkpoints":[{"fingerprint":{"first_lines_checksum":"7"},"position":1}]})", parsed, error), "string checksum");
        Check(!Parse(R"({"version":"1","checkpoints":[{"fingerprint":{"first_lines_checksum":7,"dev_inode":[1,2]},"position":1}]})", parsed, error), "two kinds");
        Check(!Parse(R"({"version":"1","checkpoints":[{"fingerprint":{"dev_inode":[1]},"position":1}]})", parsed, error), "short dev_inode");
        Check(!Parse(R"({"version":"1","checkpoints":[{"fingerprint":{"first_lines_checksum":7}}]})", parsed, error), "no position");
        Check(!Parse(R"({"version":"1","checkpoints":[{"fingerprint":{"first_lines_checksum":7},"position":-1}]})", parsed, error), "negative position");
        Check(!Parse(R"({"version":"1","checkpoints":[{"position":1}]})", parsed, error), "no fingerprint");
        Check(!Parse(R"({"version":"1","checkpoints":[{"#)", parsed, error), "truncated");
        Check(!Parse("", parsed, error), "empty");
        Check(parsed.empty(), "nothing is returned with an error");
    }

    void IndexReadsEverySourceAndSkipsTheRest()
    {
        const fs::path data = ScratchDir("ckpt");
        for (const char* dir : { "files_a", "files_b", "buffer", "files_empty" })
            fs::create_directories(data / dir);
        WriteFile(data / "files_a" / kCheckpointFileName,
                  R"({"version":"1","checkpoints":[{"fingerprint":{"first_lines_checksum":7},"position":70},{"fingerprint":{"first_lines_checksum":8},"position":80}]})");
        WriteFile(data / "files_b" / kCheckpointFileName,
                  R"({"version":"1","checkpoints":[{"fingerprint":{"first_lines_checksum":7},"position":71},{"fingerprint":{"dev_inode":[1,2]},"position":5}]})");
        WriteFile(data / "buffer" / "buffer.db", "not ours");
        WriteFile(data / "top-level-file", "ignored");

        CheckpointIndex index;
        std::string error;
        const bool ok = CheckpointIndex::Read(data, index, error);
        std::error_code ec;
        fs::remove_all(data, ec);

        Check(ok, "the index reads: " + error);
        Check(index.Sources() == std::vector<std::string>{ "files_a", "files_b" }, "sources with a checkpoint file, sorted");
        Check(index.Positions(7) == std::vector<SourcePosition>{ { "files_a", 70 }, { "files_b", 71 } }, "checksum 7 in both sources");
        Check(index.Positions(8).size() == 1, "checksum 8 once");
        Check(index.Positions(9).empty(), "checksum 9 nowhere");
        Check(index.CountFor("files_a") == 2, "files_a holds 2");
        Check(index.CountFor("files_b") == 1, "files_b holds 1 (dev_inode not indexed)");
    }

    void BrokenSourceFailsTheIndex()
    {
        const fs::path data = ScratchDir("ckpt-bad");
        WriteFile(data / "files_a" / kCheckpointFileName, "{");
        CheckpointIndex index;
        std::string error;
        const bool ok = CheckpointIndex::Read(data, index, error);
        std::error_code ec;
        fs::remove_all(data, ec);
        Check(!ok, "a broken checkpoint file fails the whole index");
        Check(!error.empty(), "with a reason");
    }

    // A directory junction needs no privilege (unlike a symlink), so this runs unelevated.
    bool MakeJunction(const fs::path& link, const fs::path& target)
    {
        const std::wstring command = L"mklink /J \"" + link.wstring() + L"\" \"" + target.wstring() + L"\" >nul";
        const DWORD attributes = _wsystem(command.c_str()) == 0 ? GetFileAttributesW(link.c_str()) : INVALID_FILE_ATTRIBUTES;
        return attributes != INVALID_FILE_ATTRIBUTES && (attributes & FILE_ATTRIBUTE_REPARSE_POINT) != 0;
    }

    void IndexSkipsJunctions()
    {
        const fs::path root = ScratchDir("ckpt-junction");
        const fs::path data = root / "data";
        const fs::path elsewhere = root / "elsewhere";
        WriteFile(data / "files_a" / kCheckpointFileName,
                  R"({"version":"1","checkpoints":[{"fingerprint":{"first_lines_checksum":7},"position":70}]})");
        WriteFile(elsewhere / kCheckpointFileName,
                  R"({"version":"1","checkpoints":[{"fingerprint":{"first_lines_checksum":9},"position":90}]})");
        Check(MakeJunction(data / "files_linked", elsewhere), "setup: a junction in the data dir");

        CheckpointIndex index;
        std::string error;
        const bool ok = CheckpointIndex::Read(data, index, error);
        RemoveDirectoryW((data / "files_linked").c_str());
        std::error_code ec;
        fs::remove_all(root, ec);
        Check(ok, "read: " + error);
        Check(index.Sources() == std::vector<std::string>{ "files_a" }, "the junction is not a source");
        Check(index.Positions(9).empty(), "nothing is read through the junction");
    }

    void MissingDirectoryOrFileIsEmpty()
    {
        const fs::path missing = fs::temp_directory_path() / "hsm-vector-ckpt-does-not-exist";
        CheckpointIndex index;
        std::string error;
        Check(CheckpointIndex::Read(missing, index, error) && index.Sources().empty(), "missing data dir is empty");
        std::vector<Checkpoint> checkpoints;
        Check(ReadSourceCheckpoints(missing, checkpoints, error) && checkpoints.empty(), "missing checkpoint file is empty");
    }

    // --- Service lifecycle (fake SCM) -----------------------------------------------------------

    namespace vec = hsm::agent::vector;

    class FakeScm final : public vec::ServiceManager
    {
    public:
        bool exists = false;
        bool running = false;
        vec::StartType start_type = vec::StartType::Manual;
        bool failure_actions = false; // restart actions set
        vec::ServiceSpec spec;
        std::vector<std::string> calls;
        std::string fail_on; // a call name that fails
        std::function<void()> on_stop; // runs inside Stop, e.g. to check the binary is not yet replaced

        // What Windows documents each call to need on the service handle; a missing right fails the
        // call with ERROR_ACCESS_DENIED, as the real SCM does.
        bool Query(const std::wstring&, vec::ServiceState& state, std::string& error) override
        {
            calls.push_back("query");
            if (!Granted(vec::operation_access::kQuery, vec::access::kQueryStatus | vec::access::kQueryConfig, error))
                return false;
            if (fail_on == "query") { error = "query failed"; return false; }
            state = {};
            state.exists = exists;
            state.running = exists && running;
            state.start_type = start_type;
            state.command_line = exists ? spec.command_line : L"";
            return true;
        }
        bool Create(const vec::ServiceSpec& s, std::string& error) override
        {
            calls.push_back("create");
            if (fail_on == "create") { error = "create failed"; return false; }
            exists = true;
            spec = s;
            start_type = s.start_type;
            failure_actions = !s.restart_delays.empty();
            return true;
        }
        bool Reconfigure(const vec::ServiceSpec& s, std::string& error) override
        {
            calls.push_back("reconfigure");
            // ChangeServiceConfigW needs SERVICE_CHANGE_CONFIG; failure actions with SC_ACTION_RESTART
            // need SERVICE_START as well.
            const std::uint32_t needed = vec::access::kChangeConfig | (s.restart_delays.empty() ? 0u : vec::access::kStart);
            if (!Granted(vec::operation_access::kReconfigure, needed, error))
                return false;
            if (fail_on == "reconfigure") { error = "reconfigure failed"; return false; }
            spec = s; // the start type stays: Reconfigure keeps it
            failure_actions = !s.restart_delays.empty();
            return true;
        }
        bool SetStartType(const std::wstring&, vec::StartType type, std::string& error) override
        {
            calls.push_back(std::string("start-type=") + Name(type));
            if (!Granted(vec::operation_access::kSetStartType, vec::access::kChangeConfig, error))
                return false;
            if (fail_on == "start-type") { error = "start-type failed"; return false; }
            start_type = type;
            return true;
        }
        bool ClearFailureActions(const std::wstring&, std::string& error) override
        {
            calls.push_back("clear-actions");
            if (!Granted(vec::operation_access::kClearFailureActions, vec::access::kChangeConfig, error))
                return false;
            if (fail_on == "clear-actions") { error = "clear-actions failed"; return false; }
            failure_actions = false;
            return true;
        }
        bool Stop(const std::wstring&, std::chrono::milliseconds, std::string& error) override
        {
            calls.push_back("stop");
            if (!Granted(vec::operation_access::kStop, vec::access::kStop | vec::access::kQueryStatus, error))
                return false;
            if (on_stop) on_stop();
            if (fail_on == "stop") { error = "stop failed"; return false; }
            running = false;
            return true;
        }
        bool Start(const std::wstring&, std::string& error) override
        {
            calls.push_back("start");
            if (!Granted(vec::operation_access::kStart, vec::access::kStart, error))
                return false;
            if (fail_on == "start") { error = "start failed"; return false; }
            if (start_type == vec::StartType::Disabled) { error = "the service is disabled (1058)"; return false; }
            running = true;
            return true;
        }
        bool Delete(const std::wstring&, std::string& error) override
        {
            calls.push_back("delete");
            if (!Granted(vec::operation_access::kDelete, vec::access::kDelete, error))
                return false;
            if (fail_on == "delete") { error = "delete failed"; return false; }
            exists = false;
            running = false;
            return true;
        }

        static const char* Name(vec::StartType type)
        {
            switch (type)
            {
            case vec::StartType::Automatic: return "automatic";
            case vec::StartType::Disabled: return "disabled";
            default: return "manual";
            }
        }

    private:
        static bool Granted(std::uint32_t opened_with, std::uint32_t needed, std::string& error)
        {
            if ((opened_with & needed) == needed)
                return true;
            error = "access denied (5)";
            return false;
        }
    };

    struct Rig
    {
        fs::path root = ScratchDir("svc");
        vec::VectorLayout layout;
        fs::path bundle;
        FakeScm scm;
        std::vector<fs::path> protected_dirs;
        std::unique_ptr<vec::VectorHost> host;
        std::vector<std::string> log;

        Rig()
        {
            layout.install_dir = root / "Program Files" / "HSM Agent" / "vector";
            layout.state_dir = root / "ProgramData" / "HSM" / "vector";
            bundle = root / "bundle" / "vector";
            WriteFile(bundle / "bin" / "vector.exe", "new vector");
            WriteFile(bundle / "LICENSE.txt", "MPL-2.0");
            WriteFile(bundle / "licenses" / "Apache-2.0", "Apache");
            host = std::make_unique<vec::VectorHost>(vec::VectorHost{ scm, [this](const fs::path& p, std::string&) {
                protected_dirs.push_back(p);
                return true;
            } });
        }
        ~Rig()
        {
            std::error_code ec;
            fs::remove_all(root, ec);
        }
        // An HsmVector registered for the installed folder, as an earlier install left it.
        void Registered(bool is_running, vec::StartType type)
        {
            scm.exists = true;
            scm.running = is_running;
            scm.start_type = type;
            scm.spec = vec::MakeVectorServiceSpec(layout);
            scm.failure_actions = true;
        }
        bool Install(const fs::path* source, std::string& error)
        {
            log.clear();
            return vec::InstallVector(*host, layout, source, log, error);
        }
        bool Uninstall(std::string& error)
        {
            log.clear();
            return vec::UninstallVector(*host, layout, log, error);
        }
    };

    std::string Joined(const std::vector<std::string>& calls)
    {
        std::string out;
        for (const auto& c : calls)
            out += (out.empty() ? "" : ",") + c;
        return out;
    }

    bool StartsWith(const std::string& text, const std::string& prefix)
    {
        return text.compare(0, prefix.size(), prefix) == 0;
    }

    void ServiceSpecIsTheAgentsOwn()
    {
        vec::VectorLayout layout;
        layout.install_dir = L"C:\\Program Files\\HSM Agent\\vector";
        layout.state_dir = L"C:\\ProgramData\\HSM\\vector";
        const vec::ServiceSpec spec = vec::MakeVectorServiceSpec(layout);
        Check(spec.name == L"HsmVector", "service name HsmVector, not Vector's own 'vector'");
        Check(spec.command_line ==
                  L"\"C:\\Program Files\\HSM Agent\\vector\\bin\\vector.exe\" --config-dir \"C:\\ProgramData\\HSM\\vector\\config\" --watch-config --threads 2",
              "command line");
        Check(spec.command_line.find(L"interpolation") == std::wstring::npos, "no env interpolation flag");
        Check(spec.start_type == vec::StartType::Manual, "registered with manual start: not started until configured");
        Check(spec.restart_delays.size() == 3 && spec.restart_delays[0].count() == 5000 && spec.restart_delays[2].count() == 60000,
              "restart on failure: 5 s, 5 s, 60 s");
        Check(spec.reset_period == std::chrono::hours(24), "failure count resets after a day");
        Check(layout.DataDir() == fs::path(L"C:\\ProgramData\\HSM\\vector\\data"), "data dir");
        const vec::VectorLayout real = vec::DefaultVectorLayout(L"C:\\Program Files\\HSM Agent\\hsm-agent.exe");
        Check(real.install_dir == fs::path(L"C:\\Program Files\\HSM Agent\\vector"), "install dir beside the agent exe");
        Check(real.state_dir.filename() == L"vector" && real.state_dir.parent_path().filename() == L"HSM", "state dir under %ProgramData%\\HSM");
    }

    // ChangeServiceConfig2W with SC_ACTION_RESTART needs SERVICE_START on the handle: a Reconfigure
    // opened with SERVICE_CHANGE_CONFIG alone fails every update with ERROR_ACCESS_DENIED.
    void ReconfigureOpensWithTheRightsItsFailureActionsNeed()
    {
        Check((vec::operation_access::kReconfigure & vec::access::kStart) != 0, "Reconfigure opens with SERVICE_START");
        Check((vec::operation_access::kReconfigure & vec::access::kChangeConfig) != 0, "Reconfigure opens with SERVICE_CHANGE_CONFIG");
        Check((vec::operation_access::kQuery & vec::access::kQueryConfig) != 0, "Query reads the configuration");

        Rig rig;
        WriteFile(rig.layout.Executable(), "installed vector");
        rig.Registered(false, vec::StartType::Manual);
        rig.scm.failure_actions = false;
        std::string error;
        Check(rig.Install(nullptr, error), "re-register: " + error);
        Check(rig.scm.failure_actions, "the restart actions are set");
    }

    void FreshInstallRegistersWithoutStarting()
    {
        Rig rig;
        std::string error;
        Check(rig.Install(&rig.bundle, error), "install: " + error);
        Check(Joined(rig.scm.calls) == "query,create", "query, create; no start: " + Joined(rig.scm.calls));
        Check(!rig.scm.running, "not started");
        Check(ReadFile(rig.layout.Executable()) == "new vector", "binary copied unmodified");
        Check(fs::exists(rig.layout.install_dir / "licenses" / "Apache-2.0"), "licences copied");
        Check(fs::is_directory(rig.layout.ConfigDir()) && fs::is_directory(rig.layout.DataDir()), "config and data dirs created");
        Check(rig.protected_dirs == std::vector<fs::path>{ rig.layout.state_dir }, "state dir protected");
        Check(!fs::exists(fs::path(rig.layout.install_dir) += L".new") && !fs::exists(fs::path(rig.layout.install_dir) += L".old"),
              "no staging folder left");
    }

    void UpdateStopsReplacesAndRestarts()
    {
        Rig rig;
        WriteFile(rig.layout.Executable(), "old vector");
        WriteFile(rig.layout.install_dir / "stale.txt", "from the old release");
        WriteFile(rig.layout.DataDir() / "files" / "checkpoints.json", "positions");
        WriteFile(rig.layout.ConfigDir() / "00-base.json", "{}");
        rig.Registered(true, vec::StartType::Automatic); // a later part enabled it
        bool replaced_before_stop = false;
        bool restartable_during_stop = true;
        rig.scm.on_stop = [&] {
            replaced_before_stop = ReadFile(rig.layout.Executable()) != "old vector";
            restartable_during_stop = rig.scm.start_type != vec::StartType::Disabled || rig.scm.failure_actions;
        };

        std::string error;
        Check(rig.Install(&rig.bundle, error), "update: " + error);
        Check(Joined(rig.scm.calls) ==
                  "query,start-type=disabled,clear-actions,stop,reconfigure,start-type=automatic,start",
              "disable, stop, swap, reconfigure, restore, start: " + Joined(rig.scm.calls));
        Check(!replaced_before_stop, "the binary is replaced only after the stop");
        Check(!restartable_during_stop, "during the stop and swap the SCM can start nothing: disabled, no failure actions");
        Check(ReadFile(rig.layout.Executable()) == "new vector", "binary replaced");
        Check(!fs::exists(rig.layout.install_dir / "stale.txt"), "files of the old release are gone");
        Check(ReadFile(rig.layout.DataDir() / "files" / "checkpoints.json") == "positions", "data dir kept");
        Check(ReadFile(rig.layout.ConfigDir() / "00-base.json") == "{}", "configuration kept");
        Check(rig.scm.running, "running again");
        Check(rig.scm.start_type == vec::StartType::Automatic, "start type kept");
        Check(rig.scm.failure_actions, "failure actions back");
    }

    void UpdateOfAStoppedServiceDoesNotStartIt()
    {
        Rig rig;
        WriteFile(rig.layout.Executable(), "old vector");
        rig.Registered(false, vec::StartType::Manual);
        std::string error;
        Check(rig.Install(&rig.bundle, error), "update: " + error);
        Check(Joined(rig.scm.calls) == "query,start-type=disabled,clear-actions,reconfigure,start-type=manual",
              "no stop, no start: " + Joined(rig.scm.calls));
        Check(!rig.scm.running, "still stopped");
        Check(rig.scm.start_type == vec::StartType::Manual && rig.scm.failure_actions, "settings restored");
    }

    void FailedStopReplacesNothing()
    {
        Rig rig;
        WriteFile(rig.layout.Executable(), "old vector");
        rig.Registered(true, vec::StartType::Automatic);
        rig.scm.fail_on = "stop";
        std::string error;
        Check(!rig.Install(&rig.bundle, error), "a failed stop fails the install");
        Check(error == "stop failed", "with the SCM's reason: " + error);
        Check(ReadFile(rig.layout.Executable()) == "old vector", "the running binary is untouched");
        Check(Joined(rig.scm.calls) ==
                  "query,start-type=disabled,clear-actions,stop,reconfigure,start-type=automatic,start",
              "settings restored before the start: " + Joined(rig.scm.calls));
        Check(rig.scm.start_type == vec::StartType::Automatic && rig.scm.failure_actions && rig.scm.running,
              "start type, failure actions and the running state restored");
    }

    void FailedUpdateStartsVectorAgain()
    {
        Rig rig;
        WriteFile(rig.layout.Executable(), "old vector");
        rig.Registered(true, vec::StartType::Automatic);
        rig.scm.fail_on = "reconfigure";
        std::string error;
        Check(!rig.Install(&rig.bundle, error), "a failed reconfigure fails the update");
        Check(StartsWith(error, "reconfigure failed; restoring the HsmVector settings failed too: reconfigure failed"),
              "with the SCM's reason and the failed restore: " + error);
        Check(Joined(rig.scm.calls) ==
                  "query,start-type=disabled,clear-actions,stop,reconfigure,reconfigure,start-type=automatic,start",
              "Vector is enabled and started again: " + Joined(rig.scm.calls));
        Check(rig.scm.running, "shipping goes on");
        Check(rig.scm.start_type == vec::StartType::Automatic, "not left disabled");
    }

    // A swap interrupted after the installed folder was moved aside leaves `vector.old` as the only
    // copy; the next install must not delete it, and a failed copy must leave it back in place.
    void InterruptedSwapKeepsThePreviousVector()
    {
        Rig rig;
        fs::path previous = rig.layout.install_dir;
        previous += L".old";
        WriteFile(previous / "bin" / "vector.exe", "old vector");
        // The copy fails: a bundle file is open without sharing.
        const HANDLE locked = CreateFileW((rig.bundle / "LICENSE.txt").c_str(), GENERIC_READ, 0, nullptr, OPEN_EXISTING,
                                          FILE_ATTRIBUTE_NORMAL, nullptr);
        Check(locked != INVALID_HANDLE_VALUE, "lock a bundle file");
        std::string error;
        const bool ok = rig.Install(&rig.bundle, error);
        if (locked != INVALID_HANDLE_VALUE)
            CloseHandle(locked);
        Check(!ok, "the copy fails");
        Check(ReadFile(rig.layout.Executable()) == "old vector", "the previous Vector is back in place: " + error);
        Check(rig.scm.calls == std::vector<std::string>{ "query" }, "no service registered for a failed copy: " + Joined(rig.scm.calls));

        Check(rig.Install(&rig.bundle, error), "the next install: " + error);
        Check(ReadFile(rig.layout.Executable()) == "new vector", "then replaced");
        Check(!fs::exists(previous), "and only then the .old folder goes");
    }

    void BundleWithoutVectorIsANoOpOrAnError()
    {
        Rig rig;
        std::string error;
        Check(rig.Install(nullptr, error), "no source, nothing installed: " + error);
        Check(rig.scm.calls.empty(), "the SCM is not touched: " + Joined(rig.scm.calls));

        const fs::path empty = rig.root / "empty";
        fs::create_directories(empty);
        Check(!rig.Install(&empty, error), "a source without bin\\vector.exe is refused");
        Check(error.find("vector.exe") != std::string::npos, "the error names the missing binary: " + error);
    }

    void ReinstallWithoutSourceRegistersTheInstalledVector()
    {
        Rig rig;
        WriteFile(rig.layout.Executable(), "installed vector");
        std::string error;
        Check(rig.Install(nullptr, error), "register: " + error);
        Check(Joined(rig.scm.calls) == "query,create", "query, create: " + Joined(rig.scm.calls));
        // The source may be the installed folder itself: nothing is copied over itself.
        rig.scm.calls.clear();
        Check(rig.Install(&rig.layout.install_dir, error), "source = installed: " + error);
        Check(Joined(rig.scm.calls) == "query,reconfigure", "reconfigure only: " + Joined(rig.scm.calls));
        Check(ReadFile(rig.layout.Executable()) == "installed vector", "unchanged");
    }

    void UninstallRemovesAllButData()
    {
        Rig rig;
        std::string error;
        Check(rig.Install(&rig.bundle, error), "install: " + error);
        WriteFile(rig.layout.ConfigDir() / "00-base.json", "{}");
        WriteFile(rig.layout.DataDir() / "files" / "checkpoints.json", "positions");
        rig.scm.running = true;
        rig.scm.calls.clear();

        Check(rig.Uninstall(error), "uninstall: " + error);
        Check(Joined(rig.scm.calls) == "query,stop,delete", "stop then delete: " + Joined(rig.scm.calls));
        Check(!rig.scm.exists, "service gone");
        Check(!fs::exists(rig.layout.install_dir), "binary and licences gone");
        Check(!fs::exists(rig.layout.ConfigDir()), "configuration gone");
        Check(ReadFile(rig.layout.DataDir() / "files" / "checkpoints.json") == "positions", "data kept");

        rig.scm.calls.clear();
        Check(rig.Uninstall(error), "a second uninstall is fine: " + error);
        Check(Joined(rig.scm.calls) == "query", "nothing to delete: " + Joined(rig.scm.calls));
    }

    // `--uninstall` run from an agent bundle has the bundle's own vector folder beside its exe: the
    // folder deleted is the one the service ran from, never that copy.
    void UninstallDeletesTheFolderTheServiceRanFrom()
    {
        Rig rig;
        std::string error;
        Check(rig.Install(&rig.bundle, error), "install: " + error);

        vec::VectorLayout from_bundle = rig.layout;
        from_bundle.install_dir = rig.bundle;
        std::vector<std::string> log;
        Check(vec::UninstallVector(*rig.host, from_bundle, log, error), "uninstall from the bundle: " + error);
        Check(!fs::exists(rig.layout.install_dir), "the installed Vector is gone");
        Check(ReadFile(rig.bundle / "bin" / "vector.exe") == "new vector", "the bundle's copy is kept");

        // With no service registered nothing tells which folder is installed: none is deleted.
        log.clear();
        Check(vec::UninstallVector(*rig.host, from_bundle, log, error), "again: " + error);
        Check(fs::exists(rig.bundle / "bin" / "vector.exe"), "still kept");
    }

    void VectorFolderComesFromTheServiceCommandLine()
    {
        const auto folder = vec::VectorFolderFromCommandLine(
            L"\"C:\\Program Files\\HSM Agent\\vector\\bin\\vector.exe\" --config-dir \"C:\\ProgramData\\HSM\\vector\\config\"");
        Check(folder && *folder == fs::path(L"C:\\Program Files\\HSM Agent\\vector"), "the folder of the quoted exe");
        Check(vec::VectorFolderFromCommandLine(L"\"C:\\Program Files\\HSM Agent\\VECTOR\\Bin\\Vector.EXE\"").has_value(),
              "case does not matter");
        Check(!vec::VectorFolderFromCommandLine(L"C:\\vector\\bin\\vector.exe --x").has_value(), "unquoted: refused");
        Check(!vec::VectorFolderFromCommandLine(L"\"C:\\Program Files\\Vector\\bin\\other.exe\"").has_value(), "another exe: refused");
        Check(!vec::VectorFolderFromCommandLine(L"\"C:\\Windows\\bin\\vector.exe\"").has_value(), "not in a vector folder: refused");
        Check(!vec::VectorFolderFromCommandLine(L"\"vector\\bin\\vector.exe\"").has_value(), "relative: refused");
        Check(!vec::VectorFolderFromCommandLine(L"").has_value(), "empty: refused");
    }

    // --- The protected state directory -----------------------------------------------------------

    bool IsElevated()
    {
        HANDLE token = nullptr;
        if (!OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, &token))
            return false;
        TOKEN_ELEVATION elevation{};
        DWORD size = 0;
        const bool ok = GetTokenInformation(token, TokenElevation, &elevation, sizeof(elevation), &size) != 0;
        CloseHandle(token);
        return ok && elevation.TokenIsElevated != 0;
    }

    std::vector<BYTE> CurrentUserSid()
    {
        HANDLE token = nullptr;
        std::vector<BYTE> sid;
        if (!OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, &token))
            return sid;
        DWORD size = 0;
        GetTokenInformation(token, TokenUser, nullptr, 0, &size);
        std::vector<BYTE> buffer(size);
        if (GetTokenInformation(token, TokenUser, buffer.data(), size, &size))
        {
            const PSID user = reinterpret_cast<TOKEN_USER*>(buffer.data())->User.Sid;
            sid.resize(GetLengthSid(user));
            CopySid(static_cast<DWORD>(sid.size()), sid.data(), user);
        }
        CloseHandle(token);
        return sid;
    }

    // Owner and DACL of `path` (the entry itself) as SDDL, e.g. "O:BAD:P(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)".
    std::string Sddl(const fs::path& path)
    {
        const HANDLE handle = CreateFileW(path.c_str(), READ_CONTROL, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
                                          nullptr, OPEN_EXISTING, FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT, nullptr);
        if (handle == INVALID_HANDLE_VALUE)
            return "cannot open (" + std::to_string(GetLastError()) + ")";
        PSECURITY_DESCRIPTOR sd = nullptr;
        const DWORD got = GetSecurityInfo(handle, SE_FILE_OBJECT, OWNER_SECURITY_INFORMATION | DACL_SECURITY_INFORMATION,
                                          nullptr, nullptr, nullptr, nullptr, &sd);
        CloseHandle(handle);
        if (got != ERROR_SUCCESS)
            return "cannot read (" + std::to_string(got) + ")";
        LPWSTR text = nullptr;
        std::string out = "?";
        if (ConvertSecurityDescriptorToStringSecurityDescriptorW(sd, SDDL_REVISION_1,
                OWNER_SECURITY_INFORMATION | DACL_SECURITY_INFORMATION, &text, nullptr))
        {
            out = fs::path(text).u8string();
            LocalFree(text);
        }
        LocalFree(sd);
        return out;
    }

    bool Contains(const std::string& text, const std::string& part) { return text.find(part) != std::string::npos; }

    // Checks only, every owner trusted: the reparse checks run unelevated.
    vec::StateHardening ChecksOnly()
    {
        vec::StateHardening how;
        how.apply = false;
        how.trusted_owner = [](const fs::path&, void*) { return true; };
        return how;
    }

    // %ProgramData%\HSM created by a user before the install: that user could have planted the
    // configuration Vector runs as LocalSystem. Refused, and nothing is created inside it.
    void StateRefusesARootOwnedByAnotherAccount()
    {
        const fs::path base = ScratchDir("state-owner");
        const fs::path root = base / "HSM";
        fs::create_directories(root);
        // Unelevated the owner is this user already; elevated it is Administrators, so hand it over.
        std::vector<BYTE> user = CurrentUserSid();
        Check(!user.empty(), "setup: the user's SID");
        if (IsElevated() && !user.empty())
            Check(SetNamedSecurityInfoW(const_cast<LPWSTR>(root.c_str()), SE_FILE_OBJECT, OWNER_SECURITY_INFORMATION,
                      user.data(), nullptr, nullptr, nullptr) == ERROR_SUCCESS,
                  "setup: the user owns the root");

        std::string error;
        const bool ok = vec::HardenVectorState(root / "vector", error);
        Check(!ok, "a root owned by a user is refused");
        Check(Contains(error, root.u8string()) && Contains(error, "owned by"), "the error names it and its owner: " + error);
        Check(!fs::exists(root / "vector"), "nothing is created inside it");
        std::error_code ec;
        fs::remove_all(base, ec);
    }

    void StateRefusesReparsePointsAtEveryLevel()
    {
        const fs::path base = ScratchDir("state-reparse");
        const fs::path elsewhere = base / "elsewhere";
        WriteFile(elsewhere / "keep.txt", "not ours");
        const vec::StateHardening how = ChecksOnly();

        struct Case
        {
            std::string name;
            fs::path link; // relative to <case>\HSM
        };
        const std::vector<Case> cases = {
            { "root", "" },
            { "state", "vector" },
            { "config", "vector/config" },
            { "deep", "vector/data/files_a/nested" },
        };
        for (const auto& c : cases)
        {
            const fs::path root = base / c.name / "HSM";
            const fs::path link = fs::path(c.link.empty() ? root : root / c.link).make_preferred();
            fs::create_directories(link.parent_path());
            if (c.link != "vector" && !c.link.empty())
                fs::create_directories(root / "vector" / "data");
            Check(MakeJunction(link, elsewhere), "setup: a junction at " + c.name);
            std::string error;
            Check(!vec::HardenVectorState(root / "vector", how, error), "a junction at " + c.name + " is refused");
            Check(Contains(error, link.u8string()) && Contains(error, "junction"), "the error names it: " + error);
            Check(ReadFile(elsewhere / "keep.txt") == "not ours", "the target is untouched");
            Check(fs::directory_iterator(elsewhere) != fs::directory_iterator() &&
                      std::distance(fs::directory_iterator(elsewhere), fs::directory_iterator()) == 1,
                  "nothing is created in the target (" + c.name + ")");
            RemoveDirectoryW(link.c_str()); // the junction itself, not its target
        }
        std::error_code ec;
        fs::remove_all(base, ec);
    }

    void StateRefusesAnEntryOwnedByAnotherAccount()
    {
        const fs::path base = ScratchDir("state-planted");
        const fs::path state = base / "HSM" / "vector";
        const fs::path planted = state / "config" / "10-planted.json";
        WriteFile(state / "config" / "00-base.json", "{}");
        WriteFile(planted, R"({"sources":{"x":{"type":"exec"}}})");
        WriteFile(state / "data" / "files_a" / "checkpoints.json", "{}");

        vec::StateHardening how = ChecksOnly();
        std::vector<fs::path> seen;
        how.trusted_owner = [&](const fs::path& path, void*) {
            seen.push_back(path);
            return path != planted;
        };
        std::string error;
        Check(!vec::HardenVectorState(state, how, error), "an entry owned by another account is refused");
        Check(Contains(error, planted.u8string()) && Contains(error, "owned by"), "the error names it: " + error);
        Check(std::find(seen.begin(), seen.end(), state.parent_path()) != seen.end() &&
                  std::find(seen.begin(), seen.end(), state) != seen.end(),
              "the root and the state directory are checked too");

        // The same tree with every owner trusted passes, every entry checked.
        seen.clear();
        how.trusted_owner = [&](const fs::path& path, void*) {
            seen.push_back(path);
            return true;
        };
        Check(vec::HardenVectorState(state, how, error), "trusted content passes: " + error);
        Check(std::find(seen.begin(), seen.end(), state / "data" / "files_a" / "checkpoints.json") != seen.end(),
              "entries deep inside are checked");
        std::error_code ec;
        fs::remove_all(base, ec);
    }

    // Elevated only (the CI runner): owner Administrators and the protected DACL on HSM and vector,
    // inherited SYSTEM + Administrators only on everything inside, explicit ACEs gone.
    void StateIsHardened()
    {
        if (!IsElevated())
        {
            std::cout << "  needs an elevated process: skipped\n";
            g_skipped = true;
            return;
        }
        const fs::path base = ScratchDir("state-harden");
        // A missing root and state directory are created with their final security.
        const fs::path fresh = base / "fresh" / "HSM" / "vector";
        fs::create_directories(fresh.parent_path().parent_path());
        std::string error;
        Check(vec::HardenVectorState(fresh, error), "fresh: " + error);
        const std::string top = "O:BAD:P(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)";
        Check(Sddl(fresh.parent_path()) == top, "HSM: " + Sddl(fresh.parent_path()));
        Check(Sddl(fresh) == top, "vector: " + Sddl(fresh));

        // A pre-existing state directory an administrator wrote into, with an explicit Everyone ACE.
        const fs::path state = base / "existing" / "HSM" / "vector";
        WriteFile(state / "config" / "00-base.json", "{}");
        WriteFile(state / "data" / "files_a" / "checkpoints.json", "{}");
        const fs::path opened = state / "data" / "files_a" / "checkpoints.json";
        Check(_wsystem((L"icacls \"" + opened.wstring() + L"\" /grant *S-1-1-0:F >nul").c_str()) == 0,
              "setup: an explicit Everyone ACE");
        Check(Contains(Sddl(opened), ";;;WD)"), "setup: the ACE is there: " + Sddl(opened));
        Check(vec::HardenVectorState(state, error), "existing: " + error);
        Check(Sddl(state.parent_path()) == top, "HSM: " + Sddl(state.parent_path()));
        Check(Sddl(state) == top, "vector: " + Sddl(state));
        const std::string dir = "O:BAD:(A;OICIID;FA;;;SY)(A;OICIID;FA;;;BA)";
        const std::string file = "O:BAD:(A;ID;FA;;;SY)(A;ID;FA;;;BA)";
        Check(Sddl(state / "config") == dir, "config: " + Sddl(state / "config"));
        Check(Sddl(state / "data" / "files_a") == dir, "data\\files_a: " + Sddl(state / "data" / "files_a"));
        Check(Sddl(state / "config" / "00-base.json") == file, "00-base.json: " + Sddl(state / "config" / "00-base.json"));
        Check(Sddl(opened) == file, "the explicit ACE is gone: " + Sddl(opened));
        Check(ReadFile(state / "config" / "00-base.json") == "{}", "content an administrator wrote is kept");
        std::error_code ec;
        fs::remove_all(base, ec);
    }

    // --- The real pinned Vector -------------------------------------------------------------------

    struct Source
    {
        std::string id;
        std::string folder;
        FingerprintSettings settings;
        std::vector<std::pair<std::string, std::string>> files; // (file name, content)
    };

    std::vector<Source> BundledSources()
    {
        std::string long_first_line(200, 'x');
        long_first_line += "\nsecond line\n";
        FingerprintSettings two;
        two.lines = 2;
        FingerprintSettings header;
        header.ignored_header_bytes = 16;
        FingerprintSettings lng;
        lng.max_line_bytes = 64;
        return {
            { "files_default", "default", {}, {
                { "plain.log", "plain first line\nsecond\nthird\n" },
                { "crlf.log", "crlf first line\r\nsecond\r\n" },
                // The same first line: Vector reads one of them and keeps one position.
                { "dup_a.log", "same banner\nA1\n" },
                { "dup_b.log", "same banner\nB1\nB2\n" },
                // No fingerprint yet: Vector keeps no position.
                { "partial.log", "no newline yet" },
                { "tiny.log", "x" },
            } },
            { "files_two_lines", "two", two, {
                { "two.log", "line one\nline two\nline three\n" },
                // Same first line as two.log, different second line: distinct with lines: 2.
                { "two_b.log", "line one\nanother two\n" },
                { "one_line.log", "only one line\n" },
            } },
            { "files_header", "header", header, {
                // Different 16-byte headers, the same first line after them: one fingerprint.
                { "hdr_a.log", "HEADER-AAAAAAAA\nreal first\nmore\n" },
                { "hdr_b.log", "HEADER-BBBBBBBB\nreal first\nother\n" },
                { "hdr_c.log", "HEADER-CCCCCCCC\nanother first\n" },
            } },
            { "files_long", "long", lng, {
                { "long.log", long_first_line },
                { "normal.log", "short first\nsecond\n" },
            } },
        };
    }

    // source id -> checksum -> sizes of the files that have it
    using Predictions = std::map<std::string, std::map<std::uint64_t, std::vector<std::uint64_t>>>;

    std::vector<std::string> Mismatches(const CheckpointIndex& index, const Predictions& predicted)
    {
        std::vector<std::string> problems;
        for (const auto& [source, by_checksum] : predicted)
        {
            for (const auto& [checksum, sizes] : by_checksum)
            {
                std::vector<SourcePosition> positions;
                for (const auto& p : index.Positions(checksum))
                    if (p.source == source)
                        positions.push_back(p);
                if (positions.size() == 1)
                {
                    if (std::find(sizes.begin(), sizes.end(), positions[0].position) == sizes.end())
                        problems.push_back(source + ": checksum " + Hex(checksum) + " at " + std::to_string(positions[0].position) +
                                           ", not at the size of a file that has it");
                }
                else if (positions.empty())
                    problems.push_back(source + ": no position for checksum " + Hex(checksum));
                else
                    problems.push_back(source + ": " + std::to_string(positions.size()) + " positions for " + Hex(checksum));
            }
            const std::size_t held = index.CountFor(source);
            if (held != by_checksum.size())
                problems.push_back(source + ": Vector holds " + std::to_string(held) + " positions, the agent predicts " +
                                   std::to_string(by_checksum.size()));
        }
        return problems;
    }

    std::wstring Widen(const std::string& utf8)
    {
        return fs::u8path(utf8).wstring();
    }

    void AgentReadsTheCheckpointsOfTheBundledVector()
    {
        const char* bin = std::getenv("HSM_VECTOR_BIN");
        const char* required = std::getenv("HSM_VECTOR_REQUIRED");
        const bool must_run = required != nullptr && std::strcmp(required, "1") == 0;
        if (bin == nullptr || bin[0] == '\0')
        {
            if (must_run)
                Check(false, "HSM_VECTOR_REQUIRED=1 but HSM_VECTOR_BIN does not name the pinned vector.exe");
            else
            {
                std::cout << "  HSM_VECTOR_BIN is not set: the test against the real Vector is skipped\n";
                g_skipped = true;
            }
            return;
        }
        const fs::path vector = fs::u8path(bin);
        if (!fs::is_regular_file(vector))
        {
            Check(false, "HSM_VECTOR_BIN=" + std::string(bin) + " is not a file");
            return;
        }

        const fs::path root = ScratchDir("bundled");
        const std::vector<Source> sources = BundledSources();
        for (const auto& source : sources)
            for (const auto& [name, content] : source.files)
                WriteFile(root / "logs" / source.folder / name, content);
        fs::create_directories(root / "data");

        nlohmann::json source_map = nlohmann::json::object();
        for (const auto& source : sources)
        {
            nlohmann::json spec = {
                { "type", "file" },
                { "include", { (root / "logs" / source.folder / "*.log").u8string() } },
                { "read_from", "beginning" },
                { "fingerprint", { { "strategy", "checksum" }, { "lines", source.settings.lines },
                                   { "ignored_header_bytes", source.settings.ignored_header_bytes } } },
            };
            if (source.settings.max_line_bytes != kDefaultMaxLineBytes)
                spec["max_line_bytes"] = source.settings.max_line_bytes;
            source_map[source.id] = spec;
        }
        const nlohmann::json config = {
            { "data_dir", (root / "data").u8string() },
            { "sources", source_map },
            // Acknowledged, as the files sink of the standard host configuration is (ADR-0026 point 7).
            { "sinks", { { "out", { { "type", "blackhole" }, { "inputs", { "files_*" } },
                                     { "acknowledgements", { { "enabled", true } } } } } } },
        };
        const fs::path config_path = root / "vector.json";
        WriteFile(config_path, config.dump(2));

        // What the agent predicts.
        Predictions predicted;
        for (const auto& source : sources)
        {
            auto& by_checksum = predicted[source.id];
            for (const auto& [name, content] : source.files)
            {
                Fingerprint fp;
                std::string error;
                Check(FingerprintFile(root / "logs" / source.folder / name, source.settings, fp, error), error);
                Check(fp.kind != FingerprintKind::Compressed, name + " is not compressed");
                if (fp.kind == FingerprintKind::Checksum)
                    by_checksum[fp.checksum].push_back(content.size());
            }
        }
        // Both sides of every rule are exercised.
        Check(predicted["files_default"].size() == 3, "plain, crlf and one for the duplicates");
        Check(predicted["files_two_lines"].size() == 2, "two.log and two_b.log differ in line two");
        Check(predicted["files_header"].size() == 2, "hdr_a and hdr_b share a fingerprint");
        Check(predicted["files_long"].size() == 2, "long and normal");

        // Run Vector with an environment of its own: only what Windows itself needs.
        const fs::path log_path = root / "vector.log";
        SECURITY_ATTRIBUTES inherit{ sizeof(SECURITY_ATTRIBUTES), nullptr, TRUE };
        HANDLE log = CreateFileW(log_path.c_str(), GENERIC_WRITE, FILE_SHARE_READ, &inherit, CREATE_ALWAYS,
                                 FILE_ATTRIBUTE_NORMAL, nullptr);
        Check(log != INVALID_HANDLE_VALUE, "create vector.log");
        std::wstring environment;
        for (const wchar_t* name : { L"SystemRoot", L"SystemDrive", L"TEMP", L"TMP" })
        {
            wchar_t value[MAX_PATH] = {};
            if (GetEnvironmentVariableW(name, value, MAX_PATH) > 0)
                environment += std::wstring(name) + L"=" + value + L'\0';
        }
        environment += L'\0';
        std::wstring command = L"\"" + vector.wstring() + L"\" --config \"" + config_path.wstring() + L"\"";
        STARTUPINFOW startup{};
        startup.cb = sizeof(startup);
        startup.dwFlags = STARTF_USESTDHANDLES;
        startup.hStdInput = nullptr;
        startup.hStdOutput = log;
        startup.hStdError = log;
        PROCESS_INFORMATION process{};
        // A job that kills Vector with the test, whatever way the test ends.
        HANDLE job = CreateJobObjectW(nullptr, nullptr);
        JOBOBJECT_EXTENDED_LIMIT_INFORMATION limits{};
        limits.BasicLimitInformation.LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;
        SetInformationJobObject(job, JobObjectExtendedLimitInformation, &limits, sizeof(limits));
        const BOOL started = CreateProcessW(nullptr, command.data(), nullptr, nullptr, TRUE,
                                            CREATE_UNICODE_ENVIRONMENT | CREATE_NO_WINDOW | CREATE_SUSPENDED,
                                            environment.data(), root.c_str(), &startup, &process);
        if (log != INVALID_HANDLE_VALUE)
            CloseHandle(log);
        if (!started)
        {
            Check(false, "start Vector (error " + std::to_string(GetLastError()) + ")");
            CloseHandle(job);
            return;
        }
        AssignProcessToJobObject(job, process.hProcess);
        ResumeThread(process.hThread);

        const auto deadline = std::chrono::steady_clock::now() + std::chrono::seconds(60);
        const auto begin = std::chrono::steady_clock::now();
        std::vector<std::string> problems;
        for (;;)
        {
            CheckpointIndex index;
            std::string error;
            problems = CheckpointIndex::Read(root / "data", index, error) ? Mismatches(index, predicted)
                                                                          : std::vector<std::string>{ error };
            if (problems.empty() || std::chrono::steady_clock::now() > deadline)
                break;
            if (WaitForSingleObject(process.hProcess, 0) == WAIT_OBJECT_0)
            {
                problems.push_back("Vector exited early");
                break;
            }
            std::this_thread::sleep_for(std::chrono::milliseconds(250));
        }
        const auto elapsed = std::chrono::duration_cast<std::chrono::milliseconds>(std::chrono::steady_clock::now() - begin);

        TerminateProcess(process.hProcess, 0);
        WaitForSingleObject(process.hProcess, 10000);
        CloseHandle(process.hThread);
        CloseHandle(process.hProcess);
        CloseHandle(job);

        if (!problems.empty())
        {
            std::cerr << "  the agent and the bundled Vector disagree after " << elapsed.count() << " ms:\n";
            for (const auto& p : problems)
                std::cerr << "    " << p << '\n';
            for (const auto& source : sources)
                std::cerr << "  " << source.id << "/checkpoints.json: " << ReadFile(root / "data" / source.id / kCheckpointFileName) << '\n';
            std::cerr << "  Vector's log:\n" << ReadFile(log_path) << '\n';
            Check(false, std::to_string(problems.size()) + " mismatch(es) between the agent and the bundled Vector");
            return; // keep the scratch folder for inspection
        }
        std::cout << "  every checkpoint of the bundled Vector is one the agent predicts (" << elapsed.count() << " ms)\n";
        std::error_code ec;
        fs::remove_all(root, ec);
    }

    const std::map<std::string, std::function<void()>>& Tests()
    {
        static const std::map<std::string, std::function<void()>> tests = {
            { "vector_fingerprint_checksum_is_crc64_ecma182", ChecksumIsCrc64Ecma182 },
            { "vector_fingerprint_default_is_first_line_with_newline", DefaultIsFirstLineWithNewline },
            { "vector_fingerprint_crlf_keeps_carriage_return", CrlfKeepsCarriageReturn },
            { "vector_fingerprint_incomplete_first_line_has_none", IncompleteFirstLineHasNone },
            { "vector_fingerprint_shorter_than_two_bytes_has_none", ShorterThanTwoBytesHasNone },
            { "vector_fingerprint_several_lines_checksummed_together", SeveralLinesChecksummedTogether },
            { "vector_fingerprint_ignored_header_skipped_and_complete", IgnoredHeaderSkippedAndComplete },
            { "vector_fingerprint_long_first_line_cut_at_max_line_bytes", LongFirstLineCutAtMaxLineBytes },
            { "vector_fingerprint_gzip_is_compressed", GzipIsCompressed },
            { "vector_fingerprint_file_reads_no_more_than_needed", FileReadsNoMoreThanNeeded },
            { "vector_fingerprint_stream_stops_once_decided", StreamStopsOnceDecided },
            { "vector_fingerprint_open_file_does_not_block_rename_or_delete", OpenFileDoesNotBlockRenameOrDelete },
            { "vector_checkpoints_index_skips_junctions", IndexSkipsJunctions },
            { "vector_checkpoints_vector_own_sample_parses", VectorOwnSampleParses },
            { "vector_checkpoints_checksum_above_2_53_is_exact", ChecksumAboveTwoTo53IsExact },
            { "vector_checkpoints_another_version_is_refused", AnotherVersionIsRefused },
            { "vector_checkpoints_unknown_kind_or_broken_file_is_refused", UnknownKindOrBrokenFileIsRefused },
            { "vector_checkpoints_index_reads_every_source", IndexReadsEverySourceAndSkipsTheRest },
            { "vector_checkpoints_broken_source_fails_the_index", BrokenSourceFailsTheIndex },
            { "vector_checkpoints_missing_dir_or_file_is_empty", MissingDirectoryOrFileIsEmpty },
            { "vector_service_spec_is_the_agents_own", ServiceSpecIsTheAgentsOwn },
            { "vector_service_fresh_install_registers_without_starting", FreshInstallRegistersWithoutStarting },
            { "vector_service_update_stops_replaces_and_restarts", UpdateStopsReplacesAndRestarts },
            { "vector_service_update_of_stopped_service_does_not_start_it", UpdateOfAStoppedServiceDoesNotStartIt },
            { "vector_service_failed_stop_replaces_nothing", FailedStopReplacesNothing },
            { "vector_service_failed_update_starts_vector_again", FailedUpdateStartsVectorAgain },
            { "vector_service_bundle_without_vector", BundleWithoutVectorIsANoOpOrAnError },
            { "vector_service_reinstall_registers_installed_vector", ReinstallWithoutSourceRegistersTheInstalledVector },
            { "vector_service_uninstall_removes_all_but_data", UninstallRemovesAllButData },
            { "vector_service_reconfigure_opens_with_the_rights_it_needs", ReconfigureOpensWithTheRightsItsFailureActionsNeed },
            { "vector_service_interrupted_swap_keeps_the_previous_vector", InterruptedSwapKeepsThePreviousVector },
            { "vector_service_uninstall_deletes_the_folder_the_service_ran_from", UninstallDeletesTheFolderTheServiceRanFrom },
            { "vector_service_folder_comes_from_the_service_command_line", VectorFolderComesFromTheServiceCommandLine },
            { "vector_state_refuses_a_root_owned_by_another_account", StateRefusesARootOwnedByAnotherAccount },
            { "vector_state_refuses_reparse_points_at_every_level", StateRefusesReparsePointsAtEveryLevel },
            { "vector_state_refuses_an_entry_owned_by_another_account", StateRefusesAnEntryOwnedByAnotherAccount },
            { "vector_state_is_hardened", StateIsHardened },
            { "vector_bundled_checkpoints_match_the_agent", AgentReadsTheCheckpointsOfTheBundledVector },
        };
        return tests;
    }
} // namespace

int main(int argc, char** argv)
{
    if (argc < 2)
    {
        std::cerr << "usage: hsm_agent_vector_tests <test_name>\n";
        for (const auto& test : Tests())
            std::cerr << "  " << test.first << '\n';
        return 2;
    }
    const std::string name = argv[1];
    const auto it = Tests().find(name);
    if (it == Tests().end())
    {
        std::cerr << "unknown test: " << name << '\n';
        return 2;
    }
    it->second();
    if (g_failures != 0)
    {
        std::cerr << name << ": " << g_failures << " check(s) failed\n";
        return 1;
    }
    if (g_skipped)
    {
        std::cout << name << ": skipped\n";
        return 77;
    }
    std::cout << name << ": ok\n";
    return 0;
}
