#include "agent/vector_fingerprint.hpp"

#include <algorithm>
#include <array>
#include <limits>
#include <vector>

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
        constexpr std::uint64_t kPolynomial = 0x42F0E1EBA9EA3693ULL;

        // MSB-first table: CRC-64/ECMA-182 is not reflected.
        std::array<std::uint64_t, 256> BuildTable()
        {
            std::array<std::uint64_t, 256> table{};
            for (std::uint64_t byte = 0; byte < 256; ++byte)
            {
                std::uint64_t crc = byte << 56;
                for (int bit = 0; bit < 8; ++bit)
                    crc = (crc & 0x8000000000000000ULL) != 0 ? (crc << 1) ^ kPolynomial : crc << 1;
                table[static_cast<std::size_t>(byte)] = crc;
            }
            return table;
        }

        const std::array<std::uint64_t, 256>& Table()
        {
            static const std::array<std::uint64_t, 256> table = BuildTable();
            return table;
        }

        // The gzip magic Vector looks for in the first two bytes.
        constexpr unsigned char kGzipMagic0 = 0x1f;
        constexpr unsigned char kGzipMagic1 = 0x8b;
        constexpr std::size_t kGzipMagicSize = 2;
    } // namespace

    std::size_t FingerprintSettings::BytesNeeded() const
    {
        const std::size_t max = (std::numeric_limits<std::size_t>::max)();
        return ignored_header_bytes > max - max_line_bytes ? max : ignored_header_bytes + max_line_bytes;
    }

    std::uint64_t Crc64Ecma182(const void* data, std::size_t size)
    {
        const auto* bytes = static_cast<const unsigned char*>(data);
        const auto& table = Table();
        std::uint64_t crc = 0;
        for (std::size_t i = 0; i < size; ++i)
            crc = table[static_cast<std::size_t>(((crc >> 56) ^ bytes[i]) & 0xFF)] ^ (crc << 8);
        return crc;
    }

    Fingerprint FingerprintBytes(const void* prefix, std::size_t size, const FingerprintSettings& settings)
    {
        const auto* bytes = static_cast<const unsigned char*>(prefix);

        // Vector reads two bytes for the gzip check first; a shorter file has no fingerprint.
        if (size < kGzipMagicSize)
            return Fingerprint::TooShort();
        if (bytes[0] == kGzipMagic0 && bytes[1] == kGzipMagic1)
            return Fingerprint::Compressed();

        // The header must be there in full.
        if (settings.ignored_header_bytes > size)
            return Fingerprint::TooShort();
        const unsigned char* content = bytes + settings.ignored_header_bytes;
        const std::size_t content_size = size - settings.ignored_header_bytes;
        const std::size_t window = content_size < settings.max_line_bytes ? content_size : settings.max_line_bytes;

        std::size_t remaining = settings.lines == 0 ? 1 : settings.lines;
        for (std::size_t pos = 0; pos < window; ++pos)
        {
            if (content[pos] == '\n')
            {
                if (remaining <= 1)
                    return Fingerprint::Checksum(Crc64Ecma182(content, pos + 1));
                --remaining;
            }
        }

        // Too few newlines: Vector checksums a full window, and waits for more data otherwise.
        if (window == settings.max_line_bytes)
            return Fingerprint::Checksum(Crc64Ecma182(content, window));
        return Fingerprint::TooShort();
    }

    namespace
    {
        constexpr std::size_t kChunk = 8 * 1024;
    } // namespace

    bool FingerprintStream(const ReadAt& read, const FingerprintSettings& settings, Fingerprint& out,
                           std::string& error)
    {
        const std::size_t needed = settings.BytesNeeded();
        const std::size_t lines = settings.lines == 0 ? 1 : settings.lines;
        // The window is [ignored_header_bytes, BytesNeeded()); only newlines in it count.
        std::vector<unsigned char> prefix;
        std::size_t scanned = settings.ignored_header_bytes;
        std::size_t newlines = 0;
        while (prefix.size() < needed)
        {
            const std::size_t want = (std::min)(kChunk, needed - prefix.size());
            const std::size_t old_size = prefix.size();
            prefix.resize(old_size + want);
            std::size_t got = 0;
            if (!read(old_size, prefix.data() + old_size, want, got, error))
                return false;
            prefix.resize(old_size + got);
            if (got == 0)
                break; // end of file

            // Decided by the gzip magic.
            if (prefix.size() >= 2 && prefix[0] == 0x1f && prefix[1] == 0x8b)
                break;
            // Decided by the lines-th newline inside the window.
            const std::size_t scan_to = (std::min)(prefix.size(), needed);
            bool decided = false;
            for (; scanned < scan_to; ++scanned)
            {
                if (prefix[scanned] == '\n' && ++newlines >= lines)
                {
                    decided = true;
                    break;
                }
            }
            if (decided)
                break;
        }

        out = FingerprintBytes(prefix.data(), prefix.size(), settings);
        return true;
    }

    SharedReadFile::~SharedReadFile()
    {
        if (handle_ != nullptr)
            CloseHandle(static_cast<HANDLE>(handle_));
    }

    bool SharedReadFile::Open(const std::filesystem::path& path, std::string& error)
    {
        if (handle_ != nullptr)
        {
            CloseHandle(static_cast<HANDLE>(handle_));
            handle_ = nullptr;
        }
        name_ = path.u8string();
        const HANDLE handle = CreateFileW(path.c_str(), GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
                                          nullptr, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, nullptr);
        if (handle == INVALID_HANDLE_VALUE)
        {
            error = "cannot open " + name_ + " (error " + std::to_string(GetLastError()) + ")";
            return false;
        }
        handle_ = handle;
        return true;
    }

    namespace
    {
        bool ReadHandleAt(void* handle, const std::string& name, std::uint64_t offset, void* buffer, std::size_t size,
                          std::size_t& got, std::string& error)
        {
            got = 0;
            auto* bytes = static_cast<unsigned char*>(buffer);
            while (got < size)
            {
                OVERLAPPED at{};
                const std::uint64_t position = offset + got;
                at.Offset = static_cast<DWORD>(position & 0xFFFFFFFFu);
                at.OffsetHigh = static_cast<DWORD>(position >> 32);
                const DWORD want = static_cast<DWORD>((std::min)(size - got, static_cast<std::size_t>(1u << 30)));
                DWORD read = 0;
                if (!ReadFile(static_cast<HANDLE>(handle), bytes + got, want, &read, &at))
                {
                    const DWORD code = GetLastError();
                    if (code == ERROR_HANDLE_EOF)
                        return true;
                    error = "cannot read " + name + " (error " + std::to_string(code) + ")";
                    return false;
                }
                if (read == 0)
                    return true;
                got += read;
            }
            return true;
        }
    } // namespace

    bool SharedReadFile::ReadAll(std::string& out, std::string& error)
    {
        out.clear();
        std::array<char, 64 * 1024> chunk{};
        for (;;)
        {
            std::size_t got = 0;
            if (!ReadHandleAt(handle_, name_, out.size(), chunk.data(), chunk.size(), got, error))
                return false;
            out.append(chunk.data(), got);
            if (got < chunk.size())
                return true;
        }
    }

    bool FingerprintHandle(void* handle, const FingerprintSettings& settings, Fingerprint& out, std::string& error)
    {
        const ReadAt read = [handle](std::uint64_t offset, void* buffer, std::size_t size, std::size_t& got, std::string& e) {
            return ReadHandleAt(handle, "the file", offset, buffer, size, got, e);
        };
        return FingerprintStream(read, settings, out, error);
    }

    bool FingerprintFile(const std::filesystem::path& path, const FingerprintSettings& settings,
                         Fingerprint& out, std::string& error)
    {
        SharedReadFile file;
        if (!file.Open(path, error))
            return false;
        const std::string name = path.u8string();
        const ReadAt read = [&file, &name](std::uint64_t offset, void* buffer, std::size_t size, std::size_t& got,
                                           std::string& e) {
            return ReadHandleAt(file.Handle(), name, offset, buffer, size, got, e);
        };
        return FingerprintStream(read, settings, out, error);
    }
} // namespace hsm::agent::logs
