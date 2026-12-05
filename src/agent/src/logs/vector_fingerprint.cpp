#include "agent/vector_fingerprint.hpp"

#include <algorithm>
#include <array>
#include <fstream>
#include <limits>
#include <vector>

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

    bool FingerprintFile(const std::filesystem::path& path, const FingerprintSettings& settings,
                         Fingerprint& out, std::string& error)
    {
        std::ifstream file(path, std::ios::binary);
        if (!file)
        {
            error = "cannot open " + path.u8string();
            return false;
        }

        const std::size_t needed = settings.BytesNeeded();
        std::vector<char> prefix;
        std::array<char, 64 * 1024> chunk{};
        while (prefix.size() < needed)
        {
            const std::size_t want = (std::min)(chunk.size(), needed - prefix.size());
            file.read(chunk.data(), static_cast<std::streamsize>(want));
            const std::streamsize got = file.gcount();
            if (got > 0)
                prefix.insert(prefix.end(), chunk.data(), chunk.data() + got);
            if (!file)
            {
                if (file.eof())
                    break;
                error = "cannot read " + path.u8string();
                return false;
            }
        }

        out = FingerprintBytes(prefix.data(), prefix.size(), settings);
        return true;
    }
} // namespace hsm::agent::logs
