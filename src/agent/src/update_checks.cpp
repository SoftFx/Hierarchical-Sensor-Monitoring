// HSM Agent — the checks on what --update installs (#2026).
//
// --update (update_command.cpp) downloads the binary the agent's own server offers over a connection
// whose certificate it verified, unless the administrator accepted otherwise for this one update
// (UntrustedCertificate). What then stands between the server and a binary that runs as SYSTEM is
// here, and each of it is driven by a test:
//   1. The version manifest carries a version and a SHA-256: both there and both said. The binary
//      is checked against the manifest's hash, never against a hash read off the response that
//      carries the binary itself, which would prove nothing about it.
//   2. The download is written to hsm-agent.new.exe, held open without sharing, and hashed from the
//      file. Another hash, and the file is removed: nothing is left to swap in.
// SHA-256: Windows BCrypt (CNG).

#ifndef _CRT_SECURE_NO_WARNINGS
#define _CRT_SECURE_NO_WARNINGS
#endif

#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#include <windows.h>

#include "agent/update_checks.hpp"

#include <array>
#include <bcrypt.h>
#include <cstdio>
#include <sstream>

namespace
{
    // Pull a single string field from a flat JSON object. The version manifest is simple:
    // { "version": "1.2.3", "sha256": "..." }.
    bool ExtractJsonString(const std::string& json, const std::string& key, std::string& out)
    {
        // Find "key": then the next quoted string.
        std::string needle = "\"" + key + "\"";
        auto pos = json.find(needle);
        if (pos == std::string::npos)
            return false;
        pos += needle.size();
        while (pos < json.size() && (json[pos] == ' ' || json[pos] == '\t' || json[pos] == ':'))
            ++pos;
        if (pos >= json.size() || json[pos] != '"')
            return false;
        ++pos;
        out.clear();
        while (pos < json.size() && json[pos] != '"')
            out += json[pos++];
        return true;
    }

    // The SHA-256 of what is left to read of the open file, as lower-case hex; empty on failure.
    std::string Sha256OfOpenFile(HANDLE file)
    {
        BCRYPT_ALG_HANDLE alg = nullptr;
        BCRYPT_HASH_HANDLE hash = nullptr;
        if (BCryptOpenAlgorithmProvider(&alg, BCRYPT_SHA256_ALGORITHM, nullptr, 0) != 0)
            return {};

        std::string result;
        do
        {
            DWORD hash_len = 0, cb_data = 0;
            if (BCryptGetProperty(alg, BCRYPT_HASH_LENGTH, reinterpret_cast<PUCHAR>(&hash_len), sizeof(DWORD), &cb_data, 0) != 0)
                break;

            if (BCryptCreateHash(alg, &hash, nullptr, 0, nullptr, 0, 0) != 0)
                break;

            // Read in chunks and feed to the hash.
            bool file_ok = true;
            std::array<BYTE, 65536> buf;
            DWORD read = 0;
            while (ReadFile(file, buf.data(), static_cast<DWORD>(buf.size()), &read, nullptr) && read > 0)
            {
                if (BCryptHashData(hash, buf.data(), read, 0) != 0)
                {
                    file_ok = false;
                    break;
                }
            }
            if (!file_ok)
                break;

            std::vector<BYTE> digest(hash_len);
            if (BCryptFinishHash(hash, digest.data(), hash_len, 0) != 0)
                break;

            std::ostringstream ss;
            for (BYTE b : digest)
            {
                char hex[3];
                std::snprintf(hex, sizeof(hex), "%02x", b);
                ss << hex;
            }
            result = ss.str();
        } while (false);

        if (hash)
            BCryptDestroyHash(hash);
        BCryptCloseAlgorithmProvider(alg, 0);
        return result;
    }
} // namespace

namespace hsm::agent
{
    bool ParseVersionManifest(const std::string& manifest, Offered& offered)
    {
        // Both there and both said: a SHA-256 that is not in the manifest is not one.
        return ExtractJsonString(manifest, "version", offered.version) && ExtractJsonString(manifest, "sha256", offered.sha256) &&
               !offered.version.empty() && !offered.sha256.empty();
    }

    bool SkipsCertificateChecks(const AgentConfig& config, UntrustedCertificate policy)
    {
        return policy == UntrustedCertificate::AsTheConfigSays && config.allow_untrusted_certificate;
    }

    bool StageDownloaded(const std::vector<char>& download, const std::string& expected_sha256, const std::wstring& new_exe,
                         StagedFile& staged, std::string& error)
    {
        // Held open without sharing from here on: see StagedFile.
        staged.handle = CreateFileW(new_exe.c_str(), GENERIC_READ | GENERIC_WRITE, 0, nullptr, CREATE_ALWAYS, FILE_ATTRIBUTE_NORMAL, nullptr);
        if (staged.handle == INVALID_HANDLE_VALUE)
        {
            error = "cannot write hsm-agent.new.exe (error " + std::to_string(GetLastError()) + ")";
            return false;
        }

        // Nothing is left behind by a failure: the file is let go of first, held as it is.
        const auto failed = [&](const std::string& why) {
            staged.Reset();
            DeleteFileW(new_exe.c_str());
            error = why;
            return false;
        };

        // A binary that is nothing is not installed, whatever the manifest says.
        if (download.empty())
            return failed("the downloaded binary is empty");

        DWORD written = 0;
        const BOOL written_ok = WriteFile(staged.handle, download.data(), static_cast<DWORD>(download.size()), &written, nullptr);
        if (!written_ok || written != static_cast<DWORD>(download.size()))
            return failed("hsm-agent.new.exe could not be written in full");

        LARGE_INTEGER beginning = {};
        if (!SetFilePointerEx(staged.handle, beginning, nullptr, FILE_BEGIN))
            return failed("cannot read hsm-agent.new.exe back to check it");

        const std::string actual_sha256 = Sha256OfOpenFile(staged.handle);
        if (actual_sha256.empty())
            return failed("cannot compute the SHA-256 of the downloaded binary");

        // Against the manifest's SHA-256 only (GET /api/agent/version): a hash read off the
        // response that carries the binary would prove nothing about it.
        if (actual_sha256 != expected_sha256)
            return failed("SHA-256 mismatch: the manifest announces " + expected_sha256 + ", the download is " + actual_sha256);

        return true;
    }
} // namespace hsm::agent
