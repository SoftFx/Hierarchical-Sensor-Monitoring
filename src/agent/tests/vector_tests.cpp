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

#include "agent/paths.hpp"
#include "agent/vector_checkpoints.hpp"
#include "agent/vector_fingerprint.hpp"
#include "agent/vector_service.hpp"
#include "agent/vector_acl.hpp"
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
#include <knownfolders.h>
#include <sddl.h>
#include <shlobj.h>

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

    // Thrown by the fake SCM to stand for the agent being killed in the middle of an update.
    struct Killed
    {
    };

    class FakeScm final : public vec::ServiceManager
    {
    public:
        bool exists = false;
        bool running = false;
        vec::StartType start_type = vec::StartType::Manual;
        bool failure_actions = false; // restart actions set
        vec::ServiceSpec spec;
        std::optional<vec::Suspension> record; // kept with the service, as the registry value is
        std::vector<std::string> calls;
        std::string fail_on;   // a call name that fails
        std::string killed_on; // a call name at which the agent is killed (throws Killed)
        std::function<void()> on_stop; // runs inside Stop, e.g. to check the binary is not yet replaced

        // What Windows documents each call to need on the service handle; a missing right fails the
        // call with ERROR_ACCESS_DENIED, as the real SCM does.
        bool Query(const std::wstring&, vec::ServiceState& state, std::string& error) override
        {
            if (!Enter("query", error) ||
                !Granted(vec::operation_access::kQuery, vec::access::kQueryStatus | vec::access::kQueryConfig, error))
                return false;
            state = {};
            state.exists = exists;
            state.running = exists && running;
            state.current_state = !exists ? 0u : running ? vec::service_state::kRunning : vec::service_state::kStopped;
            state.start_type = start_type;
            state.command_line = exists ? spec.command_line : L"";
            return true;
        }
        bool Create(const vec::ServiceSpec& s, std::string& error) override
        {
            if (!Enter("create", error))
                return false;
            exists = true;
            spec = s;
            start_type = s.start_type;
            failure_actions = !s.restart_delays.empty();
            return true;
        }
        bool Reconfigure(const vec::ServiceSpec& s, std::string& error) override
        {
            // ChangeServiceConfigW needs SERVICE_CHANGE_CONFIG; failure actions with SC_ACTION_RESTART
            // need SERVICE_START as well.
            const std::uint32_t needed = vec::access::kChangeConfig | (s.restart_delays.empty() ? 0u : vec::access::kStart);
            if (!Enter("reconfigure", error) || !Granted(vec::operation_access::kReconfigure, needed, error))
                return false;
            spec = s; // the start type stays: Reconfigure keeps it
            failure_actions = !s.restart_delays.empty();
            return true;
        }
        bool SetStartType(const std::wstring&, vec::StartType type, std::string& error) override
        {
            if (!Enter(std::string("start-type=") + Name(type), error, "start-type") ||
                !Granted(vec::operation_access::kSetStartType, vec::access::kChangeConfig, error))
                return false;
            start_type = type;
            return true;
        }
        bool ClearFailureActions(const std::wstring&, std::string& error) override
        {
            if (!Enter("clear-actions", error) ||
                !Granted(vec::operation_access::kClearFailureActions, vec::access::kChangeConfig, error))
                return false;
            failure_actions = false;
            return true;
        }
        bool Stop(const std::wstring&, std::chrono::milliseconds, std::string& error) override
        {
            if (!Enter("stop", error, "", /*fail_after_hook=*/true) ||
                !Granted(vec::operation_access::kStop, vec::access::kStop | vec::access::kQueryStatus, error))
                return false;
            running = false;
            return true;
        }
        bool Start(const std::wstring&, std::string& error) override
        {
            if (!Enter("start", error) || !Granted(vec::operation_access::kStart, vec::access::kStart, error))
                return false;
            if (start_type == vec::StartType::Disabled) { error = "the service is disabled (1058)"; return false; }
            running = true;
            return true;
        }
        bool Delete(const std::wstring&, std::string& error) override
        {
            if (!Enter("delete", error) || !Granted(vec::operation_access::kDelete, vec::access::kDelete, error))
                return false;
            exists = false;
            running = false;
            record.reset(); // the registry key goes with the service
            return true;
        }
        bool SaveSuspension(const std::wstring&, const vec::Suspension& s, std::string& error) override
        {
            if (!Enter("save-record", error))
                return false;
            record = s;
            return true;
        }
        bool LoadSuspension(const std::wstring&, std::optional<vec::Suspension>& out, std::string& error) override
        {
            if (!Enter("load-record", error))
                return false;
            out = record;
            return true;
        }
        bool ClearSuspension(const std::wstring&, std::string& error) override
        {
            if (!Enter("clear-record", error))
                return false;
            record.reset();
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
        bool Enter(const std::string& call, std::string& error, const std::string& family = "", bool fail_after_hook = false)
        {
            calls.push_back(call);
            if (killed_on == call)
                throw Killed{};
            if (fail_after_hook && on_stop)
                on_stop();
            if (fail_on == call || (!family.empty() && fail_on == family))
            {
                error = call + " failed";
                return false;
            }
            return true;
        }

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
        std::vector<fs::path> released_dirs;
        std::string refuse_state; // the protect callback refuses the state dir with this reason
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
            host = std::make_unique<vec::VectorHost>(vec::VectorHost{ scm, [this](const fs::path& p, std::string& e) {
                protected_dirs.push_back(p);
                if (refuse_state.empty())
                    return true;
                e = refuse_state;
                return false;
            }, [this](const fs::path& p, std::vector<std::string>& notes, std::string&) {
                released_dirs.push_back(p);
                notes.push_back("released");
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

    bool Contains(const std::string& text, const std::string& part) { return text.find(part) != std::string::npos; }

    // The update of an existing service, from the record to its deletion.
    const std::string kSuspend = "query,load-record,save-record,start-type=disabled,clear-actions";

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
        // Owner decision 2 (2026-12-05), amending ADR-0026 point 18: not LocalSystem.
        Check(spec.account == L"NT SERVICE\\HsmVector", "the virtual account NT SERVICE\\HsmVector");
        Check(spec.required_privileges == std::vector<std::wstring>{ L"SeChangeNotifyPrivilege" },
              "SeChangeNotifyPrivilege is its only privilege");
        Check(spec.sid_type == vec::ServiceSidType::Unrestricted, "an unrestricted service SID");
        vec::VectorLayout smoke = layout;
        smoke.service_name = L"HsmVectorSmoke";
        smoke.sid_type = vec::ServiceSidType::Restricted;
        const vec::ServiceSpec other = vec::MakeVectorServiceSpec(smoke);
        Check(other.name == L"HsmVectorSmoke" && other.account == L"NT SERVICE\\HsmVectorSmoke" &&
                  other.sid_type == vec::ServiceSidType::Restricted,
              "the smoke's service: its own name, account and SID type");
        Check(layout.SharedDir() == fs::path(L"C:\\ProgramData\\HSM\\vector\\shared") &&
                  layout.MetricsDir() == fs::path(L"C:\\ProgramData\\HSM\\vector\\metrics") &&
                  layout.HandoverFile() == fs::path(L"C:\\ProgramData\\HSM\\vector\\handover\\host-configuration.json") &&
                  layout.ProductLogsRoot() == fs::path(L"C:\\ProgramData\\HSM\\logs") &&
                  layout.PolicyFile() == fs::path(L"C:\\ProgramData\\HSM\\logs-policy.json"),
              "the product logs layout");
        Check(layout.DataDir() == fs::path(L"C:\\ProgramData\\HSM\\vector\\data"), "data dir");
        const vec::VectorLayout real = vec::DefaultVectorLayout(L"C:\\Program Files\\HSM Agent\\hsm-agent.exe");
        Check(real.install_dir == fs::path(L"C:\\Program Files\\HSM Agent\\vector"), "install dir beside the agent exe");
        Check(real.state_dir.filename() == L"vector" && real.state_dir.parent_path().filename() == L"HSM", "state dir under %ProgramData%\\HSM");
    }

    // The ProgramData variable comes from the caller's environment, which a user may have redirected;
    // the known folder does not.
    void StateDirComesFromTheKnownFolder()
    {
        PWSTR known = nullptr;
        Check(SUCCEEDED(SHGetKnownFolderPath(FOLDERID_ProgramData, KF_FLAG_DEFAULT, nullptr, &known)) && known != nullptr,
              "setup: the ProgramData known folder");
        const std::wstring expected = known != nullptr ? known : L"";
        CoTaskMemFree(known);
        Check(_wputenv_s(L"ProgramData", L"C:\\redirected-by-a-user") == 0, "setup: redirect the ProgramData variable");
        const vec::VectorLayout layout = vec::DefaultVectorLayout(L"C:\\Program Files\\HSM Agent\\hsm-agent.exe");
        Check(layout.state_dir == fs::path(expected) / L"HSM" / L"vector", "the state dir ignores the variable: " + layout.state_dir.u8string());
        Check(hsm::agent::ProgramDataAgentDir() == expected + L"\\HSM Agent",
              "the agent's data dir ignores it too: " + fs::path(hsm::agent::ProgramDataAgentDir()).u8string());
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
        const bool ok = rig.Install(nullptr, error);
        Check(ok, "re-register: " + error);
        Check(rig.scm.failure_actions, "the restart actions are set");
    }

    void FreshInstallRegistersWithoutStarting()
    {
        Rig rig;
        std::string error;
        const bool ok = rig.Install(&rig.bundle, error);
        Check(ok, "install: " + error);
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
        bool recorded_during_stop = false;
        rig.scm.on_stop = [&] {
            replaced_before_stop = ReadFile(rig.layout.Executable()) != "old vector";
            restartable_during_stop = rig.scm.start_type != vec::StartType::Disabled || rig.scm.failure_actions;
            recorded_during_stop = rig.scm.record && rig.scm.record->start_type == vec::StartType::Automatic && rig.scm.record->running;
        };

        std::string error;
        const bool ok = rig.Install(&rig.bundle, error);
        Check(ok, "update: " + error);
        Check(Joined(rig.scm.calls) == kSuspend + ",stop,reconfigure,start-type=automatic,start,clear-record",
              "record, disable, stop, swap, reconfigure, restore, start, forget: " + Joined(rig.scm.calls));
        Check(!replaced_before_stop, "the binary is replaced only after the stop");
        Check(!restartable_during_stop, "during the stop and swap the SCM can start nothing: disabled, no failure actions");
        Check(recorded_during_stop, "what to restore is saved with the service before it is disabled");
        Check(ReadFile(rig.layout.Executable()) == "new vector", "binary replaced");
        Check(!fs::exists(rig.layout.install_dir / "stale.txt"), "files of the old release are gone");
        Check(ReadFile(rig.layout.DataDir() / "files" / "checkpoints.json") == "positions", "data dir kept");
        Check(ReadFile(rig.layout.ConfigDir() / "00-base.json") == "{}", "configuration kept");
        Check(rig.scm.running, "running again");
        Check(rig.scm.start_type == vec::StartType::Automatic, "start type kept");
        Check(rig.scm.failure_actions, "failure actions back");
        Check(!rig.scm.record, "the record is gone");
    }

    // An HsmVector the W1 agent registered as LocalSystem: the update brings it to the virtual account
    // (Reconfigure) while it is stopped, after the state directory got its grants.
    void UpdateConvertsALocalSystemVector()
    {
        Rig rig;
        WriteFile(rig.layout.Executable(), "old vector");
        rig.Registered(true, vec::StartType::Manual);
        rig.scm.spec.account = L"LocalSystem";
        rig.scm.spec.required_privileges.clear();
        bool granted_before_reconfigure = false;
        std::string error;
        rig.scm.on_stop = [&] { granted_before_reconfigure = !rig.protected_dirs.empty(); };
        const bool ok = rig.Install(&rig.bundle, error);
        Check(ok, "update: " + error);
        Check(Joined(rig.scm.calls) == kSuspend + ",stop,reconfigure,start-type=manual,start,clear-record",
              "suspended, stopped, reconfigured, started again: " + Joined(rig.scm.calls));
        Check(!granted_before_reconfigure, "the state directory is prepared after the stop");
        Check(rig.protected_dirs == std::vector<fs::path>{ rig.layout.state_dir }, "and before the reconfigure");
        Check(rig.scm.spec.account == L"NT SERVICE\\HsmVector", "now the virtual account");
        Check(rig.scm.spec.required_privileges == std::vector<std::wstring>{ L"SeChangeNotifyPrivilege" },
              "with its one privilege");
        Check(rig.scm.running, "running again, as it was");
    }

    void UpdateOfAStoppedServiceDoesNotStartIt()
    {
        Rig rig;
        WriteFile(rig.layout.Executable(), "old vector");
        rig.Registered(false, vec::StartType::Manual);
        std::string error;
        const bool ok = rig.Install(&rig.bundle, error);
        Check(ok, "update: " + error);
        Check(Joined(rig.scm.calls) == kSuspend + ",reconfigure,start-type=manual,clear-record",
              "no stop, no start: " + Joined(rig.scm.calls));
        Check(!rig.scm.running, "still stopped");
        Check(rig.scm.start_type == vec::StartType::Manual && rig.scm.failure_actions, "settings restored");
    }

    // An automatic service found stopped is waiting out a failure-restart delay (or crashed): it is to
    // run, so it is started after the update.
    void StoppedAutomaticServiceIsStartedAfterTheUpdate()
    {
        Rig rig;
        WriteFile(rig.layout.Executable(), "old vector");
        rig.Registered(false, vec::StartType::Automatic);
        std::string error;
        const bool ok = rig.Install(&rig.bundle, error);
        Check(ok, "update: " + error);
        Check(Joined(rig.scm.calls) == kSuspend + ",reconfigure,start-type=automatic,start,clear-record",
              "started after the swap: " + Joined(rig.scm.calls));
        Check(rig.scm.running && rig.scm.start_type == vec::StartType::Automatic, "running, automatic");
    }

    // An administrator disabled a running Vector (it runs until stopped): the update keeps it disabled
    // and does not start it, which the SCM would refuse on every install with the record kept.
    void DisabledRunningServiceIsNotStartedAfterTheUpdate()
    {
        Rig rig;
        WriteFile(rig.layout.Executable(), "old vector");
        rig.Registered(true, vec::StartType::Disabled);
        std::string error;
        const bool ok = rig.Install(&rig.bundle, error);
        Check(ok, "update: " + error);
        Check(Joined(rig.scm.calls) == kSuspend + ",stop,reconfigure,start-type=disabled,clear-record",
              "stopped, swapped, left disabled: " + Joined(rig.scm.calls));
        Check(!rig.scm.running && rig.scm.start_type == vec::StartType::Disabled && !rig.scm.record,
              "stopped, disabled, no record");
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
        Check(Joined(rig.scm.calls) == kSuspend + ",stop,reconfigure,start-type=automatic,start,clear-record",
              "settings restored before the start: " + Joined(rig.scm.calls));
        Check(rig.scm.start_type == vec::StartType::Automatic && rig.scm.failure_actions && rig.scm.running,
              "start type, failure actions and the running state restored");
        Check(!rig.scm.record, "restored: the record is gone");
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
        Check(Joined(rig.scm.calls) == kSuspend + ",stop,reconfigure,reconfigure,start-type=automatic,start",
              "Vector is enabled and started again: " + Joined(rig.scm.calls));
        Check(rig.scm.running, "shipping goes on");
        Check(rig.scm.start_type == vec::StartType::Automatic, "not left disabled");
        Check(rig.scm.record.has_value(), "not all restored: the record stays for the next install");
    }

    // The agent killed after the service was disabled and stopped: nothing in this process restores
    // it, so the next --install must, from the record saved with the service.
    void KilledUpdateIsFinishedByTheNextInstall()
    {
        Rig rig;
        WriteFile(rig.layout.Executable(), "old vector");
        rig.Registered(true, vec::StartType::Automatic);
        rig.scm.killed_on = "reconfigure";
        std::string error;
        bool killed = false;
        try
        {
            rig.Install(&rig.bundle, error);
        }
        catch (const Killed&)
        {
            killed = true;
        }
        Check(killed, "setup: killed in the middle of the update");
        Check(rig.scm.start_type == vec::StartType::Disabled && !rig.scm.running, "setup: left stopped and disabled");

        rig.scm.killed_on.clear();
        rig.scm.calls.clear();
        const bool ok = rig.Install(&rig.bundle, error);
        Check(ok, "the next install: " + error);
        Check(Joined(rig.scm.calls) ==
                  "query,load-record,start-type=disabled,clear-actions,reconfigure,start-type=automatic,start,clear-record",
              "restored from the record, not from the disabled state it finds: " + Joined(rig.scm.calls));
        Check(rig.scm.start_type == vec::StartType::Automatic && rig.scm.running && rig.scm.failure_actions,
              "automatic, running, failure actions back");
        Check(!rig.scm.record, "the record is gone");
    }

    // A state directory declared unsafe is not one to start Vector on.
    void UnsafeStateDirectoryLeavesVectorStoppedAndDisabled()
    {
        Rig rig;
        WriteFile(rig.layout.Executable(), "old vector");
        rig.Registered(true, vec::StartType::Automatic);
        rig.refuse_state = "refusing the state dir";
        std::string error;
        Check(!rig.Install(&rig.bundle, error), "an unsafe state directory fails the install");
        Check(StartsWith(error, "refusing the state dir") && Contains(error, "left stopped and disabled"),
              "the error says what was left: " + error);
        Check(Joined(rig.scm.calls) == kSuspend + ",stop", "stopped, nothing restored: " + Joined(rig.scm.calls));
        Check(!rig.scm.running && rig.scm.start_type == vec::StartType::Disabled, "stopped and disabled");
        Check(ReadFile(rig.layout.Executable()) == "old vector", "the binary is not replaced");
        Check(rig.scm.record.has_value(), "the record stays: the install after the fix restores the service");

        rig.refuse_state.clear();
        const bool ok = rig.Install(&rig.bundle, error);
        Check(ok, "after the fix: " + error);
        Check(rig.scm.running && rig.scm.start_type == vec::StartType::Automatic, "running and automatic again");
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

        const bool next = rig.Install(&rig.bundle, error);
        Check(next, "the next install: " + error);
        Check(ReadFile(rig.layout.Executable()) == "new vector", "then replaced");
        Check(!fs::exists(previous), "and only then the .old folder goes");
    }

    // Without a source, the existence check must see the folder an interrupted swap left in `.old`.
    void InterruptedSwapIsUndoneBeforeLookingForVector()
    {
        Rig rig;
        fs::path previous = rig.layout.install_dir;
        previous += L".old";
        WriteFile(previous / "bin" / "vector.exe", "installed vector");
        std::string error;
        const bool ok = rig.Install(nullptr, error);
        Check(ok, "register: " + error);
        Check(Joined(rig.scm.calls) == "query,create", "registered, not skipped as a bundle without Vector: " + Joined(rig.scm.calls));
        Check(ReadFile(rig.layout.Executable()) == "installed vector" && !fs::exists(previous), "moved back");
    }

    void BundleWithoutVectorIsANoOpOrAnError()
    {
        Rig rig;
        std::string error;
        const bool ok = rig.Install(nullptr, error);
        Check(ok, "no source, nothing installed: " + error);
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
        bool ok = rig.Install(nullptr, error);
        Check(ok, "register: " + error);
        Check(Joined(rig.scm.calls) == "query,create", "query, create: " + Joined(rig.scm.calls));
        // The source may be the installed folder itself: nothing is copied over itself.
        rig.scm.calls.clear();
        ok = rig.Install(&rig.layout.install_dir, error);
        Check(ok, "source = installed: " + error);
        Check(Joined(rig.scm.calls) == kSuspend + ",reconfigure,start-type=manual,clear-record",
              "suspended, reconfigured, restored: " + Joined(rig.scm.calls));
        Check(ReadFile(rig.layout.Executable()) == "installed vector", "unchanged");
    }

    void UninstallRemovesAllButData()
    {
        Rig rig;
        std::string error;
        bool ok = rig.Install(&rig.bundle, error);
        Check(ok, "install: " + error);
        WriteFile(rig.layout.ConfigDir() / "00-base.json", "{}");
        WriteFile(rig.layout.DataDir() / "files" / "checkpoints.json", "positions");
        WriteFile(rig.layout.SharedDir() / "secrets.json", "{\"login\": \"secret\"}");
        WriteFile(rig.layout.StagingDir() / "secrets.json", "{\"login\": \"secret\"}");
        WriteFile(rig.layout.HandoverFile(), "{}");
        WriteFile(rig.layout.MetricsDir() / "metrics-2026120500.json", "{}");
        WriteFile(rig.layout.AppliedFile(), "{}");
        WriteFile(rig.layout.ProductLogsRoot() / "app" / "app.log", "a line");
        WriteFile(rig.layout.PolicyFile(), "{}");
        // What an update killed half-way leaves beside the installed folder.
        const fs::path old_copy = fs::path(rig.layout.install_dir) += L".old";
        const fs::path staging = fs::path(rig.layout.install_dir) += L".new";
        WriteFile(old_copy / "bin" / "vector.exe", "older vector");
        WriteFile(staging / "bin" / "vector.exe", "half copied");
        rig.scm.running = true;
        rig.scm.calls.clear();

        ok = rig.Uninstall(error);
        Check(ok, "uninstall: " + error);
        Check(Joined(rig.scm.calls) == "query,clear-actions,stop,delete",
              "failure actions cleared, stopped, deleted: " + Joined(rig.scm.calls));
        Check(!rig.scm.exists, "service gone");
        Check(!fs::exists(rig.layout.install_dir), "binary and licences gone");
        Check(!fs::exists(old_copy) && !fs::exists(staging), "the .old and .new folders gone");
        Check(!fs::exists(rig.layout.ConfigDir()), "configuration gone");
        Check(!fs::exists(rig.layout.SharedDir()) && !fs::exists(rig.layout.StagingDir()) && !fs::exists(rig.layout.HandoverDir()),
              "the logins and every copy of them gone");
        Check(!fs::exists(rig.layout.MetricsDir()) && !fs::exists(rig.layout.AppliedFile()), "metrics and applied.json gone");
        Check(ReadFile(rig.layout.DataDir() / "files" / "checkpoints.json") == "positions", "data kept");
        Check(ReadFile(rig.layout.ProductLogsRoot() / "app" / "app.log") == "a line" && fs::exists(rig.layout.PolicyFile()),
              "the applications' logs and the policy kept");
        Check(rig.released_dirs == std::vector<fs::path>{ rig.layout.state_dir }, "Vector's grants taken back");
        Check(std::find(rig.log.begin(), rig.log.end(), "released") != rig.log.end(), "what the release says is logged");

        rig.scm.calls.clear();
        ok = rig.Uninstall(error);
        Check(ok, "a second uninstall is fine: " + error);
        Check(Joined(rig.scm.calls) == "query", "nothing to delete: " + Joined(rig.scm.calls));
    }

    // `--uninstall` run from an agent bundle has the bundle's own vector folder beside its exe: the
    // folder deleted is the one the service ran from, never that copy.
    void UninstallDeletesTheFolderTheServiceRanFrom()
    {
        Rig rig;
        std::string error;
        bool ok = rig.Install(&rig.bundle, error);
        Check(ok, "install: " + error);

        vec::VectorLayout from_bundle = rig.layout;
        from_bundle.install_dir = rig.bundle;
        std::vector<std::string> log;
        ok = vec::UninstallVector(*rig.host, from_bundle, log, error);
        Check(ok, "uninstall from the bundle: " + error);
        Check(!fs::exists(rig.layout.install_dir), "the installed Vector is gone");
        Check(ReadFile(rig.bundle / "bin" / "vector.exe") == "new vector", "the bundle's copy is kept");

        // With no service registered nothing tells which folder is installed: none is deleted.
        log.clear();
        ok = vec::UninstallVector(*rig.host, from_bundle, log, error);
        Check(ok, "again: " + error);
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

    // --- Stop (a scripted service) ----------------------------------------------------------------

    class FakeStopPort final : public vec::StopPort
    {
    public:
        struct Status
        {
            std::uint32_t state;
            std::uint32_t pid;
        };
        std::vector<Status> statuses;     // one per query; the last repeats
        std::vector<std::uint32_t> stops; // the result of each stop request (0: accepted); the last repeats
        bool open_ok = true;
        std::uint32_t open_code = 5;      // ERROR_ACCESS_DENIED
        int exists_for = 0;               // ProcessExists answers true this many times; -1: always
        int stop_requests = 0;
        int queries = 0;
        std::chrono::steady_clock::time_point now{};

        bool QueryStatus(std::uint32_t& state, std::uint32_t& pid, std::string&) override
        {
            const Status& s = statuses[(std::min)(static_cast<std::size_t>(queries++), statuses.size() - 1)];
            state = s.state;
            pid = s.pid;
            return true;
        }
        bool SendStop(std::uint32_t& code) override
        {
            code = stops.empty() ? 0 : stops[(std::min)(static_cast<std::size_t>(stop_requests), stops.size() - 1)];
            ++stop_requests;
            return code == 0;
        }
        bool OpenProcess(std::uint32_t, std::uint32_t& code) override
        {
            code = open_ok ? 0 : open_code;
            return open_ok;
        }
        bool WaitProcess(std::chrono::milliseconds) override { return true; }
        bool ProcessExists(std::uint32_t) override { return exists_for < 0 || exists_for-- > 0; }
        std::chrono::steady_clock::time_point Now() override { return now; }
        void Sleep(std::chrono::milliseconds duration) override { now += duration; }
    };

    namespace st = vec::service_state;

    void StopWaitsOutPendingStatesAndCannotAcceptControl()
    {
        FakeStopPort port;
        port.statuses = { { st::kStartPending, 10 }, { st::kRunning, 10 }, { st::kRunning, 10 }, { st::kStopPending, 10 },
                          { st::kStopped, 0 } };
        port.stops = { 1061, 0 }; // ERROR_SERVICE_CANNOT_ACCEPT_CTRL, then accepted
        std::string error;
        const bool ok = vec::StopAndWait(port, std::chrono::seconds(75), error);
        Check(ok, "stopped: " + error);
        Check(port.stop_requests == 2, "no stop request while pending; 1061 retried: " + std::to_string(port.stop_requests));

        FakeStopPort refused;
        refused.statuses = { { st::kRunning, 10 } };
        refused.stops = { 5 };
        Check(!vec::StopAndWait(refused, std::chrono::seconds(75), error) && Contains(error, "error 5"),
              "another error fails the stop: " + error);
    }

    // A process that could not be opened for waiting is not assumed gone: it is polled for, and still
    // being there at the deadline is an error naming why it could not be opened.
    void StopPollsAProcessItCannotOpen()
    {
        FakeStopPort gone;
        gone.statuses = { { st::kRunning, 10 }, { st::kStopped, 0 } };
        gone.open_ok = false;
        gone.exists_for = 3;
        std::string error;
        const bool ok = vec::StopAndWait(gone, std::chrono::seconds(75), error);
        Check(ok, "the process went: " + error);
        Check(gone.now.time_since_epoch() >= std::chrono::milliseconds(750), "it was polled for until it went");

        FakeStopPort stuck;
        stuck.statuses = { { st::kRunning, 10 }, { st::kStopped, 0 } };
        stuck.open_ok = false;
        stuck.exists_for = -1;
        Check(!vec::StopAndWait(stuck, std::chrono::seconds(75), error), "a process that stays fails the stop");
        Check(Contains(error, "process 10") && Contains(error, "could not be opened") && Contains(error, "error 5"),
              "the error names it and why: " + error);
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

    // Owner and DACL of `path` (the entry itself) as SDDL, e.g. "O:BAD:PAI(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)".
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

    // The owner this process gives what it creates: the user unelevated, Administrators elevated (the
    // default for members of Administrators).
    std::vector<BYTE> DefaultOwnerSid()
    {
        HANDLE token = nullptr;
        std::vector<BYTE> sid;
        if (!OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, &token))
            return sid;
        DWORD size = 0;
        GetTokenInformation(token, TokenOwner, nullptr, 0, &size);
        std::vector<BYTE> buffer(size);
        if (GetTokenInformation(token, TokenOwner, buffer.data(), size, &size))
        {
            const PSID owner = reinterpret_cast<TOKEN_OWNER*>(buffer.data())->Owner;
            sid.resize(GetLengthSid(owner));
            CopySid(static_cast<DWORD>(sid.size()), sid.data(), owner);
        }
        CloseHandle(token);
        return sid;
    }

    // Everything done as for real, with the owner this process gives new objects standing in for
    // Administrators: the files a test writes are owned by it, and unelevated the owner can only be set
    // to it. Elevated it is Administrators itself, so the run is the production one.
    struct AsThisUser
    {
        std::vector<BYTE> user = DefaultOwnerSid();
        BYTE system[SECURITY_MAX_SID_SIZE]{};
        vec::StateHardening how;

        AsThisUser()
        {
            DWORD size = sizeof(system);
            CreateWellKnownSid(WinLocalSystemSid, nullptr, system, &size);
            Check(!user.empty(), "setup: the default owner's SID");
            how.owner_sid = user.data();
            how.granted_sids = { system, user.data() };
        }
    };

    ULONGLONG FileId(const fs::path& path)
    {
        const HANDLE handle = CreateFileW(path.c_str(), FILE_READ_ATTRIBUTES, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
                                          nullptr, OPEN_EXISTING, FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT, nullptr);
        if (handle == INVALID_HANDLE_VALUE)
            return 0;
        BY_HANDLE_FILE_INFORMATION info{};
        GetFileInformationByHandle(handle, &info);
        CloseHandle(handle);
        return (static_cast<ULONGLONG>(info.nFileIndexHigh) << 32) | info.nFileIndexLow;
    }

    bool Icacls(const fs::path& path, const std::wstring& grant)
    {
        return _wsystem((L"icacls \"" + path.wstring() + L"\" /grant " + grant + L" >nul").c_str()) == 0;
    }

    // A folder whose DACL lets Users add entries (the default %ProgramData% DACL does): a handle a user
    // opened under it keeps that right after the DACL changes, so the folder is not taken over but
    // rebuilt; the files are moved, not copied, and nothing is lost.
    void StateIsRebuiltWhenOthersCouldAddToIt()
    {
        AsThisUser as;
        const fs::path base = ScratchDir("state-rebuild");
        const fs::path state = base / "HSM" / "vector";
        const fs::path config = state / "config";
        std::string error;
        bool ok = vec::HardenVectorState(state, as.how, error);
        Check(ok, "setup: created: " + error);
        WriteFile(config / "00-base.json", "{}");
        WriteFile(state / "data" / "files_a" / "checkpoints.json", "positions");
        ULONGLONG state_id = FileId(state);
        ULONGLONG config_id = FileId(config);
        const ULONGLONG positions_id = FileId(state / "data" / "files_a" / "checkpoints.json");

        ok = vec::HardenVectorState(state, as.how, error);
        Check(ok, "a safe tree: " + error);
        Check(FileId(state) == state_id && FileId(config) == config_id, "a safe tree is secured in place");

        // Users may add to config. A handle one of them opened in it blocks the rebuild (NTFS does not
        // rename a folder with something open inside): refused, nothing changed.
        Check(Icacls(config, L"*S-1-5-32-545:(AD,WD)"), "setup: Users may add to config");
        HANDLE early = CreateFileW(config.c_str(), FILE_ADD_FILE | FILE_READ_ATTRIBUTES,
                                   FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, nullptr, OPEN_EXISTING,
                                   FILE_FLAG_BACKUP_SEMANTICS, nullptr);
        Check(early != INVALID_HANDLE_VALUE, "setup: a handle in config");
        ok = vec::HardenVectorState(state, as.how, error);
        CloseHandle(early);
        Check(!ok && Contains(error, "cannot be moved aside") && Contains(error, "install again"),
              "a handle inside: refused: " + error);
        Check(FileId(state) == state_id && FileId(config) == config_id, "and nothing changed");

        // A handle on the state folder itself does not block the rename: it stays on the old folder.
        early = CreateFileW(state.c_str(), FILE_ADD_FILE | FILE_READ_ATTRIBUTES,
                            FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, nullptr, OPEN_EXISTING,
                            FILE_FLAG_BACKUP_SEMANTICS, nullptr);
        Check(early != INVALID_HANDLE_VALUE, "setup: a handle on vector");
        ok = vec::HardenVectorState(state, as.how, error);
        BY_HANDLE_FILE_INFORMATION held{};
        if (early != INVALID_HANDLE_VALUE)
        {
            GetFileInformationByHandle(early, &held);
            CloseHandle(early);
        }
        Check(ok, "rebuilt: " + error);
        const ULONGLONG held_id = (static_cast<ULONGLONG>(held.nFileIndexHigh) << 32) | held.nFileIndexLow;
        Check(FileId(state) != state_id && FileId(config) != config_id, "vector and config are new folders");
        Check(held_id == state_id && held_id != FileId(state), "the early handle is on the old folder, not the new one");
        Check(FileId(state / "data" / "files_a" / "checkpoints.json") == positions_id, "files are moved, not copied");
        Check(ReadFile(config / "00-base.json") == "{}" && ReadFile(state / "data" / "files_a" / "checkpoints.json") == "positions",
              "nothing is lost");
        Check(!Contains(Sddl(config), ";;;BU)") && !Contains(Sddl(config), "S-1-5-32-545"),
              "Users have nothing on the new config: " + Sddl(config));
        // The emptied old tree is removed folder by folder; the folder the handle held may stay, empty.
        const fs::path aside = fs::path(state) += L".untrusted";
        std::size_t files_left = 0;
        std::error_code walk;
        if (fs::exists(aside))
            for (fs::recursive_directory_iterator it(aside, walk), end; !walk && it != end; it.increment(walk))
                files_left += it->is_regular_file() ? 1 : 0;
        Check(files_left == 0, "no file is left behind in the old tree");

        // Without any handle: rebuilt, and the old tree is gone.
        state_id = FileId(state);
        Check(Icacls(state / "data", L"*S-1-5-32-545:(AD)"), "setup: Users may add to data");
        ok = vec::HardenVectorState(state, as.how, error);
        Check(ok, "rebuilt again: " + error);
        Check(FileId(state) != state_id, "a new folder again");
        fs::path second = state;
        second += L".untrusted.1";
        Check(!fs::exists(aside) && !fs::exists(second), "the emptied old tree is removed");
        std::error_code ec;
        fs::remove_all(base, ec);
    }

    // What a rebuild could not trust is refused: HSM itself open to others, a folder others may delete
    // or rename in, a file others may write.
    void StateRefusesWhatOthersCouldChange()
    {
        AsThisUser as;
        struct Case
        {
            std::string name;
            fs::path target; // relative to HSM
            std::wstring grant;
        };
        const std::vector<Case> cases = {
            { "root", "", L"*S-1-5-32-545:(AD)" },
            { "delete-child", "vector/config", L"*S-1-5-32-545:(DC)" },
            { "write-dac", "vector/data", L"*S-1-5-32-545:(WDAC)" },
            { "file", "vector/config/00-base.json", L"*S-1-5-32-545:(W)" },
        };
        for (const auto& c : cases)
        {
            const fs::path base = ScratchDir("state-refuse");
            const fs::path root = base / "HSM";
            const fs::path state = root / "vector";
            std::string error;
            bool ok = vec::HardenVectorState(state, as.how, error);
            Check(ok, "setup: " + error);
            WriteFile(state / "config" / "00-base.json", "{}");
            fs::create_directories(state / "data");
            const fs::path target = fs::path(c.target.empty() ? root : root / c.target).make_preferred();
            Check(Icacls(target, c.grant), "setup: " + c.name);
            const ULONGLONG id = FileId(state);
            ok = vec::HardenVectorState(state, as.how, error);
            Check(!ok, c.name + ": refused");
            Check(Contains(error, target.u8string()) && Contains(error, "S-1-5-32-545"), c.name + ": the error names it and who: " + error);
            Check(FileId(state) == id, c.name + ": nothing rebuilt");
            std::error_code ec;
            fs::remove_all(base, ec);
        }
    }

    // Vector deletes and renames files in its data dir while the agent walks it: an entry gone since
    // it was listed, or still being deleted, is skipped; a real denial is not.
    void StateSkipsEntriesThatVanish()
    {
        const fs::path base = ScratchDir("state-vanish");
        const fs::path state = base / "HSM" / "vector";
        const fs::path deleted = state / "data" / "files_a" / "buffer-1.dat";
        const fs::path pending = state / "data" / "files_a" / "checkpoints.new.json";
        WriteFile(deleted, "x");
        WriteFile(pending, "y");
        WriteFile(state / "data" / "files_a" / "checkpoints.json", "{}");

        HANDLE deleting = INVALID_HANDLE_VALUE;
        vec::StateHardening how = ChecksOnly();
        how.before_open = [&](const fs::path& path) {
            if (path == deleted)
                fs::remove(deleted);
            if (path == pending)
            {
                // Delete-on-close with the handle kept open: the entry is listed but delete pending.
                deleting = CreateFileW(pending.c_str(), DELETE, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
                                       nullptr, OPEN_EXISTING, 0, nullptr);
                FILE_DISPOSITION_INFO disposition{ TRUE };
                SetFileInformationByHandle(deleting, FileDispositionInfo, &disposition, sizeof(disposition));
            }
        };
        std::string error;
        const bool ok = vec::HardenVectorState(state, how, error);
        if (deleting != INVALID_HANDLE_VALUE)
            CloseHandle(deleting);
        Check(deleting != INVALID_HANDLE_VALUE, "setup: a delete pending");
        Check(ok, "vanished and delete-pending entries are skipped: " + error);

        // A file this user may not read the security of: a real denial, not a vanished entry.
        const fs::path denied = state / "config" / "00-base.json";
        WriteFile(denied, "{}");
        PSECURITY_DESCRIPTOR sd = nullptr;
        Check(ConvertStringSecurityDescriptorToSecurityDescriptorW(L"D:P(D;;RC;;;OW)", SDDL_REVISION_1, &sd, nullptr) &&
                  SetFileSecurityW(denied.c_str(), DACL_SECURITY_INFORMATION | PROTECTED_DACL_SECURITY_INFORMATION, sd),
              "setup: deny reading its security");
        LocalFree(sd);
        Check(!vec::HardenVectorState(state, ChecksOnly(), error), "a real denial fails");
        Check(Contains(error, denied.u8string()) && Contains(error, "error 5"), "naming it: " + error);
        std::error_code ec;
        fs::remove_all(base, ec);
    }

    // Securing a file with a second name would change the security of whatever else that name is.
    void StateRefusesHardLinks()
    {
        const fs::path base = ScratchDir("state-link");
        const fs::path state = base / "HSM" / "vector";
        const fs::path outside = base / "elsewhere.txt";
        const fs::path link = state / "data" / "files_a" / "checkpoints.json";
        WriteFile(outside, "not ours");
        fs::create_directories(link.parent_path());
        Check(CreateHardLinkW(link.c_str(), outside.c_str(), nullptr) != 0, "setup: a hard link");
        std::string error;
        Check(!vec::HardenVectorState(state, ChecksOnly(), error), "a file with two names is refused");
        Check(Contains(error, link.u8string()) && Contains(error, "hard link"), "naming it: " + error);
        std::error_code ec;
        fs::remove_all(base, ec);
    }

    // Every ACE of the entry's DACL is an inherited one (flag ID), and there is at least one.
    bool OnlyInherited(const std::string& sddl)
    {
        const std::size_t dacl = sddl.find("D:");
        if (dacl == std::string::npos)
            return false;
        std::size_t aces = 0;
        for (std::size_t open = sddl.find('(', dacl); open != std::string::npos; open = sddl.find('(', open + 1))
        {
            const std::size_t close = sddl.find(')', open);
            const std::string ace = sddl.substr(open + 1, close - open - 1);
            const std::size_t first = ace.find(';');
            const std::string flags = ace.substr(first + 1, ace.find(';', first + 1) - first - 1);
            if (flags.find("ID") == std::string::npos)
                return false;
            ++aces;
        }
        return aces > 0;
    }

    // What is created in the state dir after it is secured (config and data by the install, Vector's
    // own files at run time) inherits its ACEs: in a fresh tree, one secured in place and a rebuilt one.
    void StateChildrenInheritItsAces()
    {
        AsThisUser as;
        const fs::path base = ScratchDir("state-inherit");
        const fs::path state = base / "HSM" / "vector";
        std::string error;
        const auto created_later_inherit = [&](const std::string& when, const std::string& name) {
            const fs::path dir = state / name;
            const fs::path file = dir / "sub" / "file.json";
            WriteFile(file, "{}");
            Check(Contains(Sddl(state), "D:PAI("), when + ": vector hands its ACEs down: " + Sddl(state));
            Check(OnlyInherited(Sddl(dir)) && Contains(Sddl(dir), "D:AI("), when + ": " + name + " has inherited ACEs only: " + Sddl(dir));
            Check(OnlyInherited(Sddl(dir / "sub")), when + ": a folder in it too: " + Sddl(dir / "sub"));
            Check(OnlyInherited(Sddl(file)), when + ": a file in it too: " + Sddl(file));
        };

        // The folders Vector has no access to (the ones it has get their own DACLs: vector_acl_tests).
        Check(vec::HardenVectorState(state, as.how, error), "setup: fresh: " + error);
        created_later_inherit("fresh", "staging");

        Check(vec::HardenVectorState(state, as.how, error), "setup: in place: " + error);
        Check(OnlyInherited(Sddl(state / "staging")), "in place: staging keeps inherited ACEs: " + Sddl(state / "staging"));
        Check(Contains(Sddl(state / "staging"), "D:AI(") && Contains(Sddl(state / "staging" / "sub"), "D:AI("),
              "in place: a folder secured inside hands its ACEs down too: " + Sddl(state / "staging" / "sub"));
        Check(Contains(Sddl(state / "staging" / "sub" / "file.json"), "D:AI(") &&
                  OnlyInherited(Sddl(state / "staging" / "sub" / "file.json")),
              "in place: a file secured inside: " + Sddl(state / "staging" / "sub" / "file.json"));
        created_later_inherit("in place", "handover");

        Check(Icacls(state / "handover", L"*S-1-5-32-545:(AD)"), "setup: Users may add to handover");
        Check(vec::HardenVectorState(state, as.how, error), "setup: rebuilt: " + error);
        Check(OnlyInherited(Sddl(state / "handover")), "rebuilt: handover has inherited ACEs only: " + Sddl(state / "handover"));
        created_later_inherit("rebuilt", "later");
        std::error_code ec;
        fs::remove_all(base, ec);
    }

    // SDDL as Windows prints it back (aliases for well-known SIDs and file rights).
    std::string Normalize(const std::string& sddl)
    {
        PSECURITY_DESCRIPTOR sd = nullptr;
        if (!ConvertStringSecurityDescriptorToSecurityDescriptorW(fs::path(sddl).c_str(), SDDL_REVISION_1, &sd, nullptr))
            return "bad SDDL " + sddl;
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

    // Make `sid` the owner of `path` (elevated: SeRestorePrivilege lets an administrator name any owner;
    // icacls refuses a service SID that resolves to no account).
    bool SetOwnerSid(const fs::path& path, const std::string& sid)
    {
        HANDLE token = nullptr;
        if (!OpenProcessToken(GetCurrentProcess(), TOKEN_ADJUST_PRIVILEGES | TOKEN_QUERY, &token))
            return false;
        TOKEN_PRIVILEGES privileges{};
        privileges.PrivilegeCount = 1;
        privileges.Privileges[0].Attributes = SE_PRIVILEGE_ENABLED;
        const bool enabled = LookupPrivilegeValueW(nullptr, L"SeRestorePrivilege", &privileges.Privileges[0].Luid) &&
                             AdjustTokenPrivileges(token, FALSE, &privileges, 0, nullptr, nullptr) &&
                             GetLastError() == ERROR_SUCCESS;
        CloseHandle(token);
        PSID owner = nullptr;
        if (!enabled || !ConvertStringSidToSidW(fs::path(sid).c_str(), &owner))
            return false;
        const bool ok = SetNamedSecurityInfoW(const_cast<LPWSTR>(path.c_str()), SE_FILE_OBJECT, OWNER_SECURITY_INFORMATION, owner,
                            nullptr, nullptr, nullptr) == ERROR_SUCCESS;
        LocalFree(owner);
        return ok;
    }

    // Elevated only (the CI runner): owner Administrators and the protected DACL on HSM and vector,
    // each folder Vector uses with its own grant to NT SERVICE\HsmVector, everything else inherited
    // SYSTEM + Administrators only, explicit ACEs gone; what HsmVector owns is accepted in data only.
    void StateIsHardened()
    {
        if (!IsElevated())
        {
            std::cout << "  needs an elevated process: skipped\n";
            g_skipped = true;
            return;
        }
        vec::AclPrincipals who;
        who.vector = vec::ServiceSidString(vec::kServiceName);
        Check(!who.vector.empty(), "setup: the SID of NT SERVICE\\HsmVector");
        const auto folder = [&](vec::StateZone zone) { return Normalize(vec::ZoneFolderSddl(zone, who)); };
        const auto entry = [&](vec::StateZone zone, bool is_dir) { return Normalize(vec::ZoneEntrySddl(zone, who, is_dir)); };
        const std::string top = "O:BAD:PAI(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)";
        Check(Normalize(vec::StateRootSddl(who)) == top, "the builder's root: " + Normalize(vec::StateRootSddl(who)));
        const std::string vector_dir = Normalize(vec::StateDirSddl(who));
        Check(vector_dir == Normalize(top + "(A;;0x1200a9;;;" + who.vector + ")"), "the builder's HSM\\vector: " + vector_dir);

        const fs::path base = ScratchDir("state-harden");
        // A missing root and state directory are created with their final security, and so is every
        // folder the agent and Vector use.
        const fs::path fresh = base / "fresh" / "HSM" / "vector";
        fs::create_directories(fresh.parent_path().parent_path());
        std::string error;
        Check(vec::HardenVectorState(fresh, error), "fresh: " + error);
        Check(Sddl(fresh.parent_path()) == top, "HSM: " + Sddl(fresh.parent_path()));
        Check(Sddl(fresh) == vector_dir, "vector: " + Sddl(fresh));
        for (const auto& name : vec::StateFolders())
            Check(Sddl(fresh / name) == folder(vec::ZoneOf(name)), "fresh " + fs::path(name).u8string() + ": " + Sddl(fresh / name));

        // A state directory an administrator wrote into, with an explicit Everyone read ACE: secured in
        // place.
        const fs::path state = base / "existing" / "HSM" / "vector";
        fs::create_directories(state.parent_path().parent_path());
        Check(vec::HardenVectorState(state, error), "setup: " + error);
        WriteFile(state / "config" / "00-base.json", "{}");
        WriteFile(state / "data" / "files_a" / "checkpoints.json", "{}");
        WriteFile(state / "applied.json", "{}");
        // What is created after the hardening (the agent's files, Vector's) inherits its folder's ACEs.
        Check(Sddl(state / "config" / "00-base.json") == entry(vec::StateZone::Read, false),
              "a file created in config after it: " + Sddl(state / "config" / "00-base.json"));
        Check(Sddl(state / "data" / "files_a" / "checkpoints.json") == entry(vec::StateZone::Write, false),
              "a file created in data after it: " + Sddl(state / "data" / "files_a" / "checkpoints.json"));
        Check(Sddl(state / "applied.json") == entry(vec::StateZone::Private, false),
              "applied.json: nothing for Vector: " + Sddl(state / "applied.json"));
        const fs::path opened = state / "data" / "files_a" / "checkpoints.json";
        Check(_wsystem((L"icacls \"" + opened.wstring() + L"\" /grant *S-1-1-0:R >nul").c_str()) == 0,
              "setup: an explicit Everyone ACE");
        Check(Contains(Sddl(opened), ";;;WD)"), "setup: the ACE is there: " + Sddl(opened));
        // Vector creates its files in data as NT SERVICE\HsmVector: their owner is accepted there.
        Check(SetOwnerSid(opened, who.vector), "setup: a file HsmVector owns in data");
        Check(vec::HardenVectorState(state, error), "existing: " + error);
        Check(Sddl(state.parent_path()) == top, "HSM: " + Sddl(state.parent_path()));
        Check(Sddl(state) == vector_dir, "vector: " + Sddl(state));
        Check(Sddl(state / "config") == folder(vec::StateZone::Read), "config: " + Sddl(state / "config"));
        Check(Sddl(state / "data") == folder(vec::StateZone::Write), "data: " + Sddl(state / "data"));
        Check(Sddl(state / "data" / "files_a") == entry(vec::StateZone::Write, true), "data\\files_a: " + Sddl(state / "data" / "files_a"));
        Check(Sddl(state / "config" / "00-base.json") == entry(vec::StateZone::Read, false), "00-base.json: " + Sddl(state / "config" / "00-base.json"));
        Check(Sddl(opened) == entry(vec::StateZone::Write, false), "the explicit ACE is gone, the owner is Administrators: " + Sddl(opened));
        Check(ReadFile(state / "config" / "00-base.json") == "{}", "content an administrator wrote is kept");

        // Anywhere else, an entry HsmVector owns was not written by the agent: refused.
        const fs::path planted = state / "staging" / "set.json";
        WriteFile(planted, "{}");
        Check(SetOwnerSid(planted, who.vector), "setup: a file HsmVector owns in staging");
        Check(!vec::HardenVectorState(state, error) && Contains(error, "staging") && Contains(error, "owned by"),
              "HsmVector's file in staging is refused: " + error);
        fs::remove(planted);

        // Users may add to config, as the default %ProgramData% DACL lets them: rebuilt, then secured.
        Check(_wsystem((L"icacls \"" + (state / "config").wstring() + L"\" /grant *S-1-5-32-545:(AD,WD) >nul").c_str()) == 0,
              "setup: Users may add to config");
        Check(vec::HardenVectorState(state, error), "rebuilt: " + error);
        Check(Sddl(state) == vector_dir, "vector after the rebuild: " + Sddl(state));
        Check(Sddl(state / "config") == folder(vec::StateZone::Read), "config after the rebuild: " + Sddl(state / "config"));
        Check(Sddl(state / "config" / "00-base.json") == entry(vec::StateZone::Read, false), "00-base.json after the rebuild");
        Check(ReadFile(state / "config" / "00-base.json") == "{}", "and its content");

        // The uninstall takes the grants back: no ACE for HsmVector is left in what stays.
        std::vector<std::string> notes;
        Check(vec::ReleaseVectorState(state, vec::kServiceName, notes, error), "released: " + error);
        Check(!Contains(Sddl(state), who.vector), "vector without HsmVector: " + Sddl(state));
        Check(!Contains(Sddl(state / "data"), who.vector) && !Contains(Sddl(opened), who.vector),
              "data without HsmVector: " + Sddl(state / "data") + " " + Sddl(opened));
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
            { "vector_service_update_converts_a_localsystem_vector", UpdateConvertsALocalSystemVector },
            { "vector_service_failed_stop_replaces_nothing", FailedStopReplacesNothing },
            { "vector_service_failed_update_starts_vector_again", FailedUpdateStartsVectorAgain },
            { "vector_service_bundle_without_vector", BundleWithoutVectorIsANoOpOrAnError },
            { "vector_service_reinstall_registers_installed_vector", ReinstallWithoutSourceRegistersTheInstalledVector },
            { "vector_service_uninstall_removes_all_but_data", UninstallRemovesAllButData },
            { "vector_service_reconfigure_opens_with_the_rights_it_needs", ReconfigureOpensWithTheRightsItsFailureActionsNeed },
            { "vector_service_interrupted_swap_keeps_the_previous_vector", InterruptedSwapKeepsThePreviousVector },
            { "vector_service_uninstall_deletes_the_folder_the_service_ran_from", UninstallDeletesTheFolderTheServiceRanFrom },
            { "vector_service_folder_comes_from_the_service_command_line", VectorFolderComesFromTheServiceCommandLine },
            { "vector_service_state_dir_comes_from_the_known_folder", StateDirComesFromTheKnownFolder },
            { "vector_service_stopped_automatic_service_is_started_after_the_update", StoppedAutomaticServiceIsStartedAfterTheUpdate },
            { "vector_service_disabled_running_service_is_not_started_after_the_update", DisabledRunningServiceIsNotStartedAfterTheUpdate },
            { "vector_service_killed_update_is_finished_by_the_next_install", KilledUpdateIsFinishedByTheNextInstall },
            { "vector_service_unsafe_state_dir_leaves_vector_stopped_and_disabled", UnsafeStateDirectoryLeavesVectorStoppedAndDisabled },
            { "vector_service_interrupted_swap_is_undone_before_looking_for_vector", InterruptedSwapIsUndoneBeforeLookingForVector },
            { "vector_service_stop_waits_out_pending_states", StopWaitsOutPendingStatesAndCannotAcceptControl },
            { "vector_service_stop_polls_a_process_it_cannot_open", StopPollsAProcessItCannotOpen },
            { "vector_state_refuses_a_root_owned_by_another_account", StateRefusesARootOwnedByAnotherAccount },
            { "vector_state_refuses_reparse_points_at_every_level", StateRefusesReparsePointsAtEveryLevel },
            { "vector_state_refuses_an_entry_owned_by_another_account", StateRefusesAnEntryOwnedByAnotherAccount },
            { "vector_state_is_rebuilt_when_others_could_add_to_it", StateIsRebuiltWhenOthersCouldAddToIt },
            { "vector_state_refuses_what_others_could_change", StateRefusesWhatOthersCouldChange },
            { "vector_state_skips_entries_that_vanish", StateSkipsEntriesThatVanish },
            { "vector_state_refuses_hard_links", StateRefusesHardLinks },
            { "vector_state_children_inherit_its_aces", StateChildrenInheritItsAces },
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
