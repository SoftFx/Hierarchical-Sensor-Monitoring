// HSM Agent — the checks on what --update installs (#2026, #2117).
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
//   3. The binary carries a release signature made with a key this agent was built with (#2117).
//      The hash and the manifest both come from the server, so they prove that these are the bytes
//      the server meant to serve and nothing about who made them; the signature is the one thing
//      the server cannot make. Without one — none in the manifest, or one of another key — the
//      staged file is removed the same way.
// SHA-256: Windows BCrypt (CNG), from `sha256.hpp`. The signature: `release_signature.hpp`.

#ifndef _CRT_SECURE_NO_WARNINGS
#define _CRT_SECURE_NO_WARNINGS
#endif

#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#include <windows.h>

#include "agent/sha256.hpp"
#include "agent/update_checks.hpp"

#include <array>
#include <cstddef>

namespace
{
    // Pull a single string field from a flat JSON object. The version manifest is simple:
    // { "version": "1.2.3", "sha256": "...", "signature": "..." }.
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

    // The SHA-256 of what is left to read of the open file, read chunk after chunk. False when the
    // file cannot be read or hashed.
    bool Sha256OfOpenFile(HANDLE file, BYTE digest[32])
    {
        hsm::agent::Sha256 sha256;
        if (!sha256.Valid())
            return false;

        std::array<BYTE, 65536> buf = {};
        bool ok = true;
        for (;;)
        {
            DWORD read = 0;
            // ReadFile answers true with nothing read at the end of the file, false on an error.
            if (!ReadFile(file, buf.data(), static_cast<DWORD>(buf.size()), &read, nullptr))
            {
                ok = false;
                break;
            }
            if (read == 0)
                break;
            if (!sha256.Update(buf.data(), read))
            {
                ok = false;
                break;
            }
        }

        return ok && sha256.Finish(digest);
    }
} // namespace

namespace hsm::agent
{
    bool ParseVersionManifest(const std::string& manifest, Offered& offered)
    {
        // Both there and both said: a SHA-256 that is not in the manifest is not one. The signature
        // is read when it is there, and left empty when it is not: the refusal is made where it can
        // be told from a bad one (SignatureIsTrustedBy).
        offered.signature.clear();
        ExtractJsonString(manifest, "signature", offered.signature);
        return ExtractJsonString(manifest, "version", offered.version) && ExtractJsonString(manifest, "sha256", offered.sha256) &&
               !offered.version.empty() && !offered.sha256.empty();
    }

    bool SkipsCertificateChecks(const AgentConfig& config, UntrustedCertificate policy)
    {
        return policy == UntrustedCertificate::AsTheConfigSays && config.allow_untrusted_certificate;
    }

    bool SignatureIsTrustedBy(const std::vector<std::vector<BYTE>>& trusted_keys, const BYTE sha256[32], const std::string& signature,
                              std::string& why)
    {
        // Said apart from a signature that is not valid: the one is a server behind this agent,
        // the other is bytes nobody released.
        if (signature.empty())
        {
            why = "the server's manifest carries no release signature: this server stages none (no hsm-agent.exe.sig"
                  " next to its hsm-agent.exe), and this agent installs nothing unsigned (#2117)";
            return false;
        }

        std::vector<BYTE> decoded;
        if (!DecodeBase64(signature, decoded))
        {
            why = "the release signature in the server's manifest is not base64";
            return false;
        }

        // Trusted when any of the keys made it. One key that cannot be loaded is skipped: another
        // may sign, and a release is never refused for it alone.
        bool could_check = false;
        for (const auto& key : trusted_keys)
        {
            const SignatureVerdict verdict = VerifyReleaseSignature(sha256, decoded, key);
            if (verdict == SignatureVerdict::Trusted)
                return true;
            could_check = could_check || verdict == SignatureVerdict::NotTrusted;
        }

        if (!could_check)
        {
            why = "the release key this agent was built with cannot be loaded, so nothing can be checked against it;"
                  " install this agent again from a release";
            return false;
        }
        why = "the downloaded binary carries no valid release signature: it was not signed with a key this agent trusts,"
              " so it is not a release, or was changed after its release (#2117)";
        return false;
    }

    bool StageDownloadedTrusting(const std::vector<std::vector<BYTE>>& trusted_keys, const std::vector<char>& download,
                                 const std::string& expected_sha256, const std::string& signature, const std::wstring& new_exe,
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

        std::array<BYTE, 32> digest = {};
        if (!Sha256OfOpenFile(staged.handle, digest.data()))
            return failed("cannot compute the SHA-256 of the downloaded binary");

        // Against the manifest's SHA-256 only (GET /api/agent/version): a hash read off the
        // response that carries the binary would prove nothing about it.
        const std::string actual_sha256 = HexOfBytes(digest.data(), digest.size());
        if (actual_sha256 != expected_sha256)
            return failed("SHA-256 mismatch: the manifest announces " + expected_sha256 + ", the download is " + actual_sha256);

        // Then who made it (#2117): the hash and the manifest both come from the server.
        std::string why;
        if (!SignatureIsTrustedBy(trusted_keys, digest.data(), signature, why))
            return failed(why);

        return true;
    }

    bool StageDownloaded(const std::vector<char>& download, const std::string& expected_sha256, const std::string& signature,
                         const std::wstring& new_exe, StagedFile& staged, std::string& error)
    {
        return StageDownloadedTrusting(ReleaseKeysDer(), download, expected_sha256, signature, new_exe, staged, error);
    }
} // namespace hsm::agent
