#pragma once

/// @file
/// @brief SHA-256 through Windows BCrypt (CNG), fed in parts, and a digest named in hex (#2026, #2117).
///
/// What `--update` hashes with: the staged download, read from the disk chunk by chunk, and the
/// release key, for its fingerprint. A class of its own so that neither keeps a copy of the
/// provider / hash object handling. WIN32 only.

#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#include <windows.h>

#include <bcrypt.h>
#include <cstddef>
#include <string>

namespace hsm::agent
{
    /// The bytes as lower-case hex, two digits each: how a SHA-256 is named — by a refusal of
    /// `--update`, and as the fingerprint of a release key.
    std::string HexOfBytes(const BYTE* bytes, std::size_t size);

    class Sha256 final
    {
    public:
        Sha256();
        ~Sha256();

        Sha256(const Sha256&) = delete;
        Sha256& operator=(const Sha256&) = delete;

        /// Whether the system gave a SHA-256 hash object. Without one nothing can be hashed.
        bool Valid() const { return hash_ != nullptr; }

        /// Feed bytes. False when the system refuses them.
        bool Update(const void* data, std::size_t size);

        /// Write the digest of everything fed so far. False when the system gives none.
        bool Finish(BYTE digest[32]);

    private:
        BCRYPT_ALG_HANDLE algorithm_ = nullptr;
        BCRYPT_HASH_HANDLE hash_ = nullptr;
    };
} // namespace hsm::agent
