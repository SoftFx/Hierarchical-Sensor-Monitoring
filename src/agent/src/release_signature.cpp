// HSM Agent — the release signature (#2117, ADR-0028; release_signature.hpp).
//
// What is here is glue between three things the system provides and one file CMake generated:
//   - CryptStringToBinary decodes the base64 of a PEM's body and of the signature the server's
//     manifest carries;
//   - CryptDecodeObjectEx + CryptImportPublicKeyInfoEx2 turn a DER SubjectPublicKeyInfo into a CNG
//     key handle: no DER is parsed here;
//   - BCryptVerifySignature checks RSA PKCS#1 v1.5 with SHA-256, the format `openssl dgst
//     -sha256 -sign` writes and `openssl dgst -verify` reads.
// No cryptography of our own is in this file, and none of the private key.

#ifndef _CRT_SECURE_NO_WARNINGS
#define _CRT_SECURE_NO_WARNINGS
#endif

#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#include <windows.h>
#include <wincrypt.h>

#include "agent/release_key.hpp"
#include "agent/release_signature.hpp"
#include "agent/sha256.hpp"

#include <array>
#include <bcrypt.h>

namespace
{
    // The signature of the largest key anyone would sign with: an RSA-4096 signature is 512 bytes,
    // so twice that is a bound a key can never reach. Beyond it a "signature" is a file, whatever
    // the key.
    constexpr std::size_t kLongestSignature = 1024;
} // namespace

namespace hsm::agent
{
    bool DecodeBase64(const std::string& text, std::vector<BYTE>& out)
    {
        out.clear();

        // Whitespace is not base64: line ends may be in what was copied out of a PEM.
        std::string compact;
        compact.reserve(text.size());
        for (const char c : text)
        {
            if (c != ' ' && c != '\t' && c != '\r' && c != '\n')
                compact += c;
        }
        if (compact.empty())
            return false;

        // Strict: a character outside the alphabet, or anything after the padding, makes the whole
        // text not base64. What the system is lenient about is the padding itself (a last group
        // without it decodes), which is harmless: fewer bytes are then no signature of any key.
        const DWORD flags = CRYPT_STRING_BASE64 | CRYPT_STRING_STRICT;
        const char* source = compact.c_str();
        const DWORD source_size = static_cast<DWORD>(compact.size());
        DWORD size = 0;
        if (!CryptStringToBinaryA(source, source_size, flags, nullptr, &size, nullptr, nullptr) || size == 0)
            return false;

        std::vector<BYTE> decoded(size);
        if (!CryptStringToBinaryA(source, source_size, flags, decoded.data(), &size, nullptr, nullptr))
            return false;

        decoded.resize(size);
        out = std::move(decoded);
        return true;
    }

    const std::vector<std::vector<BYTE>>& ReleaseKeysDer()
    {
        // Read once: the key does not change while the agent runs. One that cannot be read is left
        // out: an agent trusts a key it can check with.
        static const std::vector<std::vector<BYTE>> keys = [] {
            std::vector<std::vector<BYTE>> loaded;
            for (const char* pem_body : kReleaseKeysBase64)
            {
                std::vector<BYTE> der;
                if (DecodeBase64(pem_body, der))
                    loaded.push_back(std::move(der));
            }
            return loaded;
        }();
        return keys;
    }

    std::string ReleaseKeyFingerprint()
    {
        const auto& keys = ReleaseKeysDer();
        if (keys.empty())
            return "none";

        Sha256 sha256;
        std::array<BYTE, 32> digest = {};
        if (!sha256.Valid() || !sha256.Update(keys.front().data(), keys.front().size()) || !sha256.Finish(digest.data()))
            return "none";

        return HexOfBytes(digest.data(), digest.size());
    }

    SignatureVerdict VerifyReleaseSignature(const BYTE sha256[32], const std::vector<BYTE>& signature, const std::vector<BYTE>& key_der)
    {
        // What is empty, or a file, is not a signature.
        if (signature.empty() || signature.size() > kLongestSignature)
            return SignatureVerdict::NotTrusted;

        // The public key, as CNG holds it. Only a key that cannot be loaded at all is CannotCheck:
        // the key is the agent's own then, and nothing can be trusted from it.
        CERT_PUBLIC_KEY_INFO* info = nullptr;
        DWORD info_size = 0;
        if (!CryptDecodeObjectEx(X509_ASN_ENCODING, X509_PUBLIC_KEY_INFO, key_der.data(), static_cast<DWORD>(key_der.size()),
                                 CRYPT_DECODE_ALLOC_FLAG | CRYPT_DECODE_NOCOPY_FLAG, nullptr, reinterpret_cast<LPVOID*>(&info), &info_size))
            return SignatureVerdict::CannotCheck;

        BCRYPT_KEY_HANDLE key = nullptr;
        const NTSTATUS imported = CryptImportPublicKeyInfoEx2(X509_ASN_ENCODING, info, 0, nullptr, &key);
        LocalFree(info);
        if (!BCRYPT_SUCCESS(imported))
            return SignatureVerdict::CannotCheck;

        BCRYPT_PKCS1_PADDING_INFO padding = {};
        padding.pszAlgId = BCRYPT_SHA256_ALGORITHM;
        const NTSTATUS verified = BCryptVerifySignature(key, &padding, const_cast<PUCHAR>(sha256), 32,
                                                        const_cast<PUCHAR>(signature.data()), static_cast<ULONG>(signature.size()), BCRYPT_PAD_PKCS1);
        BCryptDestroyKey(key);

        // Any other signature — another key, other bytes, a length the key does not have — is
        // refused by the system.
        return BCRYPT_SUCCESS(verified) ? SignatureVerdict::Trusted : SignatureVerdict::NotTrusted;
    }
} // namespace hsm::agent
