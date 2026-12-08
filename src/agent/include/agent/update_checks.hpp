#pragma once

/// @file
/// @brief The checks on what --update installs (#2026, #2117): the version manifest must carry a
/// version and a SHA-256, the server's certificate is verified unless the administrator accepted
/// otherwise for one update, and the downloaded binary must have the manifest's SHA-256 **and a
/// release signature made with a key this agent trusts**. A library of its own so that the tests
/// drive the real checks: the commands that use them (`update_command.cpp`) need the HTTP client
/// and the Event Log and live in the exe.

#include "agent/config.hpp"
#include "agent/release_signature.hpp"

#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#include <windows.h>

#include <string>
#include <vector>

namespace hsm::agent
{
    /// What `GET /api/agent/version` says about the binary the server serves.
    struct Offered
    {
        std::string version;
        std::string sha256;
        std::string signature; ///< base64 of the detached release signature (#2117); empty when the manifest carries none
    };

    /// The version manifest, `{ "version": "1.2.3", "sha256": "...", "signature": "..." }`: the
    /// version and the SHA-256 both there and both said. A SHA-256 that is not in the manifest is
    /// not one. The signature is read when it is there; a manifest without one is still a manifest —
    /// of a server that offers no signed release — and `StageDownloaded` installs nothing of it.
    bool ParseVersionManifest(const std::string& manifest, Offered& offered);

    /// What a command makes of a server certificate that is not trusted. --check-update changes
    /// nothing and takes the config's setting, as the sensor data does. --update refuses one unless
    /// --allow-untrusted is on the command line: the binary it installs runs as SYSTEM, and its
    /// SHA-256 comes over the same connection, so an unverified connection would prove nothing
    /// about the binary.
    enum class UntrustedCertificate
    {
        Refused,        ///< --update without --allow-untrusted
        AsTheConfigSays ///< --update --allow-untrusted, and --check-update
    };

    /// Whether a connection to the server skips the checks of its certificate.
    bool SkipsCertificateChecks(const AgentConfig& config, UntrustedCertificate policy);

    /// The staged binary, held open without sharing from its creation until the service is stopped
    /// for the swap: the service's start-up cleanup, should the service be started again meanwhile,
    /// cannot delete it, and no rename can touch it either.
    class StagedFile
    {
    public:
        StagedFile() = default;
        StagedFile(const StagedFile&) = delete;
        StagedFile& operator=(const StagedFile&) = delete;
        ~StagedFile() { Reset(); }

        /// Lets the file go. The swap calls it before the rename, which needs the file closed.
        void Reset()
        {
            if (handle != INVALID_HANDLE_VALUE)
            {
                CloseHandle(handle);
                handle = INVALID_HANDLE_VALUE;
            }
        }

        HANDLE handle = INVALID_HANDLE_VALUE; ///< the staged file, while it is held
    };

    /// Whether `signature` (base64, as the manifest carries it) is a release signature, made with one
    /// of `trusted_keys` (DER SubjectPublicKeyInfo), of a file whose SHA-256 is `sha256` (#2117).
    /// `StageDownloaded` trusts the keys this agent was built with (`ReleaseKeysDer`); the tests
    /// sign with the test key whatever key the build was given. When it is not, `why` says which of
    /// two things it is: a server that offers no signature at all, or bytes that no trusted key signed.
    bool SignatureIsTrustedBy(const std::vector<std::vector<BYTE>>& trusted_keys, const BYTE sha256[32], const std::string& signature,
                              std::string& why);

    /// Write the downloaded binary to `new_exe` — held open in `staged` from its creation — and
    /// check it against the manifest: its SHA-256, then its release signature (#2117), both computed
    /// from the file as it lies on the disk. False when the download is empty, when the file cannot
    /// be written in full, read back or hashed, when the hash differs, or when the signature is
    /// missing or is not a release key's: nothing is left behind then (the handle is closed and the
    /// file removed), and `error` says which.
    bool StageDownloaded(const std::vector<char>& download, const std::string& expected_sha256, const std::string& signature,
                         const std::wstring& new_exe, StagedFile& staged, std::string& error);

    /// The same with the keys to trust given, as `SignatureIsTrustedBy` is to the keys of the build.
    bool StageDownloadedTrusting(const std::vector<std::vector<BYTE>>& trusted_keys, const std::vector<char>& download,
                                 const std::string& expected_sha256, const std::string& signature, const std::wstring& new_exe,
                                 StagedFile& staged, std::string& error);
} // namespace hsm::agent
