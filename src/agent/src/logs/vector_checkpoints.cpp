#include "agent/vector_checkpoints.hpp"

#include "agent/vector_fingerprint.hpp"

#include <nlohmann/json.hpp>

#include <algorithm>
#include <system_error>

#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#ifndef NOMINMAX
#define NOMINMAX
#endif
#include <windows.h>

namespace hsm::agent::logs
{
    namespace
    {
        using json = nlohmann::json;

        std::string FormatError(const std::filesystem::path& path, const std::string& message)
        {
            return path.u8string() + " is not a Vector checkpoint file of version 1: " + message;
        }

        // An exact unsigned 64-bit integer: nlohmann keeps a non-negative integer literal that fits in
        // 64 bits as number_unsigned; a negative one, a fraction or anything larger is refused.
        bool ReadU64(const json& value, std::uint64_t& out)
        {
            if (!value.is_number_unsigned())
                return false;
            out = value.get<std::uint64_t>();
            return true;
        }

        bool ReadFingerprint(const json& value, StoredFingerprint& out, std::string& message)
        {
            // An externally tagged enum, as serde writes it: an object with exactly one key.
            if (!value.is_object() || value.size() != 1)
            {
                message = "a fingerprint must be an object with one key";
                return false;
            }
            const auto entry = value.begin();
            const std::string& kind = entry.key();
            if (kind == "first_lines_checksum" || kind == "first_line_checksum")
            {
                out.kind = StoredFingerprintKind::FirstLinesChecksum;
                out.second = 0;
                if (!ReadU64(entry.value(), out.first))
                {
                    message = "the checksum of a fingerprint is not an unsigned 64-bit integer";
                    return false;
                }
                return true;
            }
            if (kind == "dev_inode")
            {
                const json& pair = entry.value();
                out.kind = StoredFingerprintKind::DevInode;
                if (!pair.is_array() || pair.size() != 2 || !ReadU64(pair[0], out.first) || !ReadU64(pair[1], out.second))
                {
                    message = "dev_inode must be two unsigned 64-bit integers";
                    return false;
                }
                return true;
            }
            message = "unknown fingerprint kind '" + kind + "'";
            return false;
        }
    } // namespace

    bool ParseCheckpoints(std::string_view text, const std::filesystem::path& path,
                          std::vector<Checkpoint>& out, std::string& error)
    {
        out.clear();
        const json root = json::parse(text.begin(), text.end(), /*cb=*/nullptr, /*allow_exceptions=*/false);
        if (root.is_discarded())
        {
            error = FormatError(path, "not valid JSON");
            return false;
        }
        if (!root.is_object())
        {
            error = FormatError(path, "the top level is not an object");
            return false;
        }
        const auto version = root.find("version");
        if (version == root.end() || !version->is_string() || version->get<std::string>() != "1")
        {
            error = FormatError(path, version == root.end() ? "no version" : "version " + version->dump());
            return false;
        }
        const auto list = root.find("checkpoints");
        if (list == root.end() || !list->is_array())
        {
            error = FormatError(path, "no checkpoints array");
            return false;
        }

        std::vector<Checkpoint> parsed;
        parsed.reserve(list->size());
        for (const json& item : *list)
        {
            if (!item.is_object())
            {
                error = FormatError(path, "a checkpoint is not an object");
                return false;
            }
            Checkpoint checkpoint;
            const auto fingerprint = item.find("fingerprint");
            std::string message;
            if (fingerprint == item.end())
            {
                error = FormatError(path, "a checkpoint has no fingerprint");
                return false;
            }
            if (!ReadFingerprint(*fingerprint, checkpoint.fingerprint, message))
            {
                error = FormatError(path, message);
                return false;
            }
            const auto position = item.find("position");
            if (position == item.end() || !ReadU64(*position, checkpoint.position))
            {
                error = FormatError(path, "a checkpoint has no unsigned 64-bit position");
                return false;
            }
            parsed.push_back(checkpoint);
        }
        out = std::move(parsed);
        return true;
    }

    bool ReadSourceCheckpoints(const std::filesystem::path& source_dir, std::vector<Checkpoint>& out,
                               std::string& error)
    {
        out.clear();
        const std::filesystem::path path = source_dir / kCheckpointFileName;
        std::error_code ec;
        if (!std::filesystem::exists(path, ec))
        {
            if (ec)
            {
                error = "cannot read " + path.u8string() + ": " + ec.message();
                return false;
            }
            return true; // nothing read by this source yet
        }
        // Shared read, write and delete: Vector renames checkpoints.new.json over this file about once
        // a second, and an agent handle without FILE_SHARE_DELETE would make that rename fail.
        SharedReadFile file;
        std::string content;
        if (!file.Open(path, error) || !file.ReadAll(content, error))
            return false;
        return ParseCheckpoints(content, path, out, error);
    }

    bool CheckpointIndex::Read(const std::filesystem::path& data_dir, CheckpointIndex& out, std::string& error)
    {
        CheckpointIndex index;
        std::error_code ec;
        if (!std::filesystem::exists(data_dir, ec))
        {
            if (ec)
            {
                error = "cannot read " + data_dir.u8string() + ": " + ec.message();
                return false;
            }
            out = std::move(index);
            return true;
        }

        std::vector<std::filesystem::path> dirs;
        std::filesystem::directory_iterator it(data_dir, ec);
        if (ec)
        {
            error = "cannot read " + data_dir.u8string() + ": " + ec.message();
            return false;
        }
        for (const std::filesystem::directory_iterator end; it != end; it.increment(ec))
        {
            if (ec)
                break;
            // The entry itself, not what a junction or symlink points at (Rust's DirEntry::file_type).
            // MSVC reports a junction as file_type::junction, not directory; the attribute check
            // also catches any other reparse point.
            const auto status = it->symlink_status(ec);
            if (ec)
                break;
            const DWORD attributes = GetFileAttributesW(it->path().c_str());
            const bool reparse = attributes != INVALID_FILE_ATTRIBUTES && (attributes & FILE_ATTRIBUTE_REPARSE_POINT) != 0;
            if (status.type() == std::filesystem::file_type::directory && !reparse)
                dirs.push_back(it->path());
        }
        if (ec)
        {
            error = "cannot read " + data_dir.u8string() + ": " + ec.message();
            return false;
        }
        std::sort(dirs.begin(), dirs.end(), [](const auto& a, const auto& b) { return a.filename() < b.filename(); });

        for (const auto& dir : dirs)
        {
            const bool has_file = std::filesystem::exists(dir / kCheckpointFileName, ec);
            if (ec)
            {
                error = "cannot read " + (dir / kCheckpointFileName).u8string() + ": " + ec.message();
                return false;
            }
            if (!has_file)
                continue;
            std::vector<Checkpoint> checkpoints;
            if (!ReadSourceCheckpoints(dir, checkpoints, error))
                return false;
            index.Add(dir.filename().u8string(), checkpoints);
        }
        out = std::move(index);
        return true;
    }

    void CheckpointIndex::Add(const std::string& source, const std::vector<Checkpoint>& checkpoints)
    {
        sources_.push_back(source);
        for (const auto& checkpoint : checkpoints)
        {
            if (checkpoint.fingerprint.kind == StoredFingerprintKind::FirstLinesChecksum)
                by_checksum_[checkpoint.fingerprint.first].push_back({ source, checkpoint.position });
        }
    }

    const std::vector<SourcePosition>& CheckpointIndex::Positions(std::uint64_t checksum) const
    {
        static const std::vector<SourcePosition> none;
        const auto found = by_checksum_.find(checksum);
        return found == by_checksum_.end() ? none : found->second;
    }

    std::size_t CheckpointIndex::CountFor(const std::string& source) const
    {
        std::size_t count = 0;
        for (const auto& entry : by_checksum_)
            count += static_cast<std::size_t>(std::count_if(entry.second.begin(), entry.second.end(),
                [&](const SourcePosition& p) { return p.source == source; }));
        return count;
    }
} // namespace hsm::agent::logs
