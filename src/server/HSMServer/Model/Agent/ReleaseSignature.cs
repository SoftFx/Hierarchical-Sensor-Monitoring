using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace HSMServer.Model.Agent
{
    /// <summary>
    /// The release signature of what this server stages (#2117, ADR-0028). A released agent exe and a
    /// released probe package each come with <c>&lt;artifact&gt;.sig</c>: RSA PKCS#1 v1.5 over SHA-256 of
    /// the artifact's own bytes, made with a private key that is in no HSM server. The server hands
    /// the artifact, its hash and its signature on and decides nothing — a server that was taken over
    /// can serve any bytes and any signature — the machine that would run the code checks: the agent
    /// in <c>--update</c>, the install script of a bundle, and the operator with the repository's
    /// <c>keys/verify-release.*</c>. <see cref="Verify"/> is for the server build, the tests and the
    /// Downloads page, which say what is staged.
    /// The release key is the one of the repository (<c>keys/hsm-release-1.pub.pem</c>), embedded here:
    /// one source with the agent's CMake and the release lanes.
    /// </summary>
    public static class ReleaseSignature
    {
        /// <summary>What is appended to an artifact's file name for its signature.</summary>
        public const string Extension = ".sig";

        /// <summary>The release key's file name: in keys/, and in a bundle next to the verifier that reads it.</summary>
        public const string ReleaseKeyFileName = "hsm-release-1.pub.pem";

        /// <summary>
        /// Longer than any signature: an RSA-4096 one is 512 bytes. A larger <c>.sig</c> is a file that
        /// is not a signature, and is handed on as none.
        /// </summary>
        public const int MaxLength = 1024;

        private const string KeyResourceName = "HSMServer.ReleaseKey.pem";
        private const string VerifyScriptResourceName = "HSMServer.verify-release.ps1";

        private const string PemBegin = "-----BEGIN PUBLIC KEY-----";
        private const string PemEnd = "-----END PUBLIC KEY-----";

        /// <summary>The release key: the PEM of its public half, as keys/ carries it.</summary>
        public static string PublicKeyPem { get; } = ReadEmbeddedText(KeyResourceName);

        /// <summary>
        /// The SHA-256 of the release key's DER, lower-case hex. What <c>hsm-agent.exe --version</c>
        /// reports, so the two can be told to be the same key.
        /// </summary>
        public static string PublicKeyFingerprint { get; } =
            Convert.ToHexString(SHA256.HashData(PemToDer(PublicKeyPem))).ToLowerInvariant();

        /// <summary>
        /// <c>keys/verify-release.ps1</c>, which a Windows bundle carries next to the exe: the check of
        /// the signature its install script makes.
        /// </summary>
        internal static string VerifyScript { get; } = ReadEmbeddedText(VerifyScriptResourceName);

        /// <summary>
        /// The signature staged next to <paramref name="artifactPath"/> (<c>&lt;artifactPath&gt;.sig</c>), or
        /// null when there is none: no file, one that cannot be read, an empty one, or one too long to
        /// be a signature.
        /// </summary>
        public static byte[] ReadSignature(string artifactPath)
        {
            try
            {
                var info = new FileInfo(artifactPath + Extension);
                if (!info.Exists || info.Length == 0 || info.Length > MaxLength)
                    return null;

                return File.ReadAllBytes(info.FullName);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }

        /// <summary>
        /// Whether <paramref name="signature"/> is a release signature of <paramref name="artifact"/>,
        /// made with the private half of <paramref name="publicKeyPem"/>: the release key of the
        /// repository when null.
        /// </summary>
        public static bool Verify(byte[] artifact, byte[] signature, string publicKeyPem = null)
        {
            if (artifact is null || signature is null || signature.Length == 0 || signature.Length > MaxLength)
                return false;

            using var rsa = RSA.Create();
            rsa.ImportSubjectPublicKeyInfo(PemToDer(publicKeyPem ?? PublicKeyPem), out _);
            return rsa.VerifyData(artifact, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        }

        /// <summary>
        /// The bytes of an embedded text file of keys/, with LF line ends whatever the checkout gave:
        /// a Windows checkout and a Linux one embed the same bytes.
        /// </summary>
        private static string ReadEmbeddedText(string name)
        {
            using var stream = typeof(ReleaseSignature).Assembly.GetManifestResourceStream(name)
                ?? throw new InvalidOperationException($"The assembly carries no resource '{name}'.");
            using var reader = new StreamReader(stream, Encoding.UTF8);
            return reader.ReadToEnd().Replace("\r\n", "\n");
        }

        /// <summary>The DER a SubjectPublicKeyInfo PEM carries.</summary>
        private static byte[] PemToDer(string pem)
        {
            var text = pem ?? string.Empty;
            var bodyAt = text.IndexOf(PemBegin, StringComparison.Ordinal);
            var endAt = bodyAt < 0 ? -1 : text.IndexOf(PemEnd, bodyAt + PemBegin.Length, StringComparison.Ordinal);
            if (endAt < 0)
                throw new FormatException("The text carries no PUBLIC KEY block.");

            return Convert.FromBase64String(text.Substring(bodyAt + PemBegin.Length, endAt - bodyAt - PemBegin.Length));
        }
    }
}
