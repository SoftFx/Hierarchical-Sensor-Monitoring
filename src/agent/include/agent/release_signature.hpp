#pragma once

/// @file
/// @brief The release signature (#2117, ADR-0028): what tells a release from any other bytes a server
/// could serve.
///
/// A released `hsm-agent.exe` comes with a detached signature, `hsm-agent.exe.sig`: RSA PKCS#1 v1.5
/// over SHA-256 of the exe's own bytes, what `openssl dgst -sha256 -sign` writes, made with a private
/// key that is never on an HSM server. This agent carries the public half, built in by CMake from one
/// PEM (`HSM_AGENT_RELEASE_PUBLIC_KEY`, keys/README.md), and `--update` installs nothing that does not
/// carry that signature: whoever takes over the server can serve any bytes, but cannot sign them.
/// WIN32 only: the verification is Windows CNG.

#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#include <windows.h>

#include <string>
#include <vector>

namespace hsm::agent
{
    /// The outcome of checking a release signature.
    enum class SignatureVerdict
    {
        Trusted,    ///< made with a key this agent trusts, over exactly these bytes
        NotTrusted, ///< another key, other bytes, or something that is not a signature
        CannotCheck ///< the key could not be loaded: nothing can be said of the signature
    };

    /// Decode base64. Whitespace is skipped (line ends, should the text be a PEM's body). False when
    /// what is left is not base64, or is nothing.
    bool DecodeBase64(const std::string& text, std::vector<BYTE>& out);

    /// The release keys this agent trusts, each a DER SubjectPublicKeyInfo: the ones it was built
    /// with. Empty only when none of them could be read.
    const std::vector<std::vector<BYTE>>& ReleaseKeysDer();

    /// The fingerprint of the release key this agent trusts (the first one, should it ever trust
    /// two): the SHA-256 of its DER, lower-case hex. What `--version` prints, so that a release lane
    /// can tell it built the agent it meant to, and an operator can tell a machine's key from the
    /// repository's. "none" when the agent was built with no key that could be read.
    std::string ReleaseKeyFingerprint();

    /// Whether `signature` is a release signature made with `key_der` (a DER SubjectPublicKeyInfo) of
    /// a file whose SHA-256 is `sha256`.
    SignatureVerdict VerifyReleaseSignature(const BYTE sha256[32], const std::vector<BYTE>& signature, const std::vector<BYTE>& key_der);
} // namespace hsm::agent
