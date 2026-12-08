// HSM Agent — SHA-256 through Windows BCrypt (CNG) (#2026, #2117).

#ifndef _CRT_SECURE_NO_WARNINGS
#define _CRT_SECURE_NO_WARNINGS
#endif

#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#ifndef NOMINMAX
#define NOMINMAX // windows.h would otherwise make std::min a macro
#endif
#include <windows.h>

#include "agent/sha256.hpp"

#include <algorithm>
#include <bcrypt.h>
#include <cstdio>
#include <string>

namespace
{
    // Windows takes a ULONG at a time; nothing is fed in larger parts than this.
    constexpr std::size_t kPartSize = 1UL << 30;
} // namespace

namespace hsm::agent
{
    namespace
    {
        // The hash object of the SHA-256 algorithm. When the system gives none, `algorithm` is
        // closed again, so that the destructor has nothing left to do.
        BCRYPT_HASH_HANDLE OpenSha256(BCRYPT_ALG_HANDLE& algorithm)
        {
            if (BCryptOpenAlgorithmProvider(&algorithm, BCRYPT_SHA256_ALGORITHM, nullptr, 0) != 0)
                return nullptr;

            BCRYPT_HASH_HANDLE hash = nullptr;
            if (BCryptCreateHash(algorithm, &hash, nullptr, 0, nullptr, 0, 0) != 0)
            {
                BCryptCloseAlgorithmProvider(algorithm, 0);
                algorithm = nullptr;
                return nullptr;
            }
            return hash;
        }
    } // namespace

    std::string HexOfBytes(const BYTE* bytes, std::size_t size)
    {
        std::string hex;
        hex.reserve(size * 2);
        for (std::size_t i = 0; i < size; ++i)
        {
            char digits[3];
            std::snprintf(digits, sizeof(digits), "%02x", bytes[i]);
            hex += digits;
        }
        return hex;
    }

    Sha256::Sha256() : hash_(OpenSha256(algorithm_))
    {
    }

    Sha256::~Sha256()
    {
        if (hash_ != nullptr)
            BCryptDestroyHash(hash_);
        if (algorithm_ != nullptr)
            BCryptCloseAlgorithmProvider(algorithm_, 0);
    }

    bool Sha256::Update(const void* data, std::size_t size)
    {
        if (hash_ == nullptr)
            return false;

        const auto* bytes = static_cast<const BYTE*>(data);
        while (size > 0)
        {
            const auto part = static_cast<ULONG>(std::min(size, kPartSize));
            if (BCryptHashData(hash_, const_cast<PUCHAR>(bytes), part, 0) != 0)
                return false;
            bytes += part;
            size -= part;
        }
        return true;
    }

    bool Sha256::Finish(BYTE digest[32])
    {
        if (hash_ == nullptr)
            return false;

        // BCrypt writes as many bytes as asked for: a SHA-256 digest is 32.
        return BCryptFinishHash(hash_, digest, 32, 0) == 0;
    }
} // namespace hsm::agent
