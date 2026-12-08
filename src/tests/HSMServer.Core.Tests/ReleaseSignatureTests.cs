using HSMServer.Model.Agent;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Formats.Tar;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Xunit;

namespace HSMServer.Core.Tests
{
    /// <summary>A file of the repository, found from the test's output folder upwards.</summary>
    internal static class RepositoryFile
    {
        public static string Find(string relative)
        {
            var native = relative.Replace('/', Path.DirectorySeparatorChar);
            for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            {
                var candidate = Path.Combine(dir.FullName, native);
                if (File.Exists(candidate))
                    return candidate;
            }

            throw new FileNotFoundException($"Could not locate '{relative}' above {AppContext.BaseDirectory}");
        }
    }

    /// <summary>
    /// The test key of keys/test/ (#2117): its private half is published, so a test signs with it and
    /// every verifier — this server's, Windows PowerShell's, openssl's — is run on a signature no
    /// release lane made.
    /// </summary>
    internal static class TestReleaseKey
    {
        public static string PublicPem => File.ReadAllText(RepositoryFile.Find("keys/test/hsm-release-test.pub.pem"));

        public static byte[] Sign(byte[] data)
        {
            using var rsa = RSA.Create();
            rsa.ImportFromPem(File.ReadAllText(RepositoryFile.Find("keys/test/hsm-release-test.pem")));
            return rsa.SignData(data, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        }
    }

    // #2117 (ADR-0028): what the server knows of a release signature, and what it stages.
    public sealed class ReleaseSignatureTests
    {
        [Fact]
        public void Verify_TrustsOnlyTheTestKeysSignatureOfExactlyThoseBytes()
        {
            var artifact = Encoding.ASCII.GetBytes("a released thing, of some bytes\n");
            var signature = TestReleaseKey.Sign(artifact);

            Assert.True(ReleaseSignature.Verify(artifact, signature, TestReleaseKey.PublicPem));
            Assert.False(ReleaseSignature.Verify(artifact.Concat(new byte[] { 1 }).ToArray(), signature, TestReleaseKey.PublicPem), "other bytes");
            Assert.False(ReleaseSignature.Verify(artifact, signature.SkipLast(1).ToArray(), TestReleaseKey.PublicPem), "a shortened signature");

            var changed = (byte[])signature.Clone();
            changed[100] ^= 0x01;
            Assert.False(ReleaseSignature.Verify(artifact, changed, TestReleaseKey.PublicPem), "a changed signature");

            using var another = RSA.Create(3072);
            Assert.False(ReleaseSignature.Verify(artifact, another.SignData(artifact, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1), TestReleaseKey.PublicPem),
                "a signature of another key");
        }

        [Fact]
        public void Verify_RefusesWhatIsNotASignature()
        {
            var artifact = new byte[] { 1, 2, 3 };

            Assert.False(ReleaseSignature.Verify(artifact, null, TestReleaseKey.PublicPem));
            Assert.False(ReleaseSignature.Verify(artifact, Array.Empty<byte>(), TestReleaseKey.PublicPem));
            Assert.False(ReleaseSignature.Verify(artifact, new byte[ReleaseSignature.MaxLength + 1], TestReleaseKey.PublicPem), "a file, not a signature");
            Assert.False(ReleaseSignature.Verify(null, TestReleaseKey.Sign(artifact), TestReleaseKey.PublicPem));
        }

        // With no key given, the release key of the repository is the one. Its private half is in no
        // checkout, so what can be shown is the refusal: a signature no other key's private half made
        // for it is not trusted, whoever signed with it.
        [Fact]
        public void Verify_WithTheKeyOfTheRepository_RefusesWhatAnotherKeySigned()
        {
            var artifact = Encoding.ASCII.GetBytes("signed by a key that is not the release key");

            using var another = RSA.Create(3072);
            var signed = another.SignData(artifact, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);

            Assert.False(ReleaseSignature.Verify(artifact, signed), "signed by a key that is not the release key");

            // The same key given: trusted, written with LF or with CRLF.
            var publicPem = another.ExportSubjectPublicKeyInfoPem();
            Assert.True(ReleaseSignature.Verify(artifact, signed, publicPem));
            Assert.True(ReleaseSignature.Verify(artifact, signed, publicPem.Replace("\n", "\r\n")));
        }

        // One source with the agent and the release lanes: the embedded key is the file of keys/.
        [Fact]
        public void PublicKey_IsTheFileOfKeys_AndItsFingerprintIsTheSha256OfItsDer()
        {
            var file = File.ReadAllText(RepositoryFile.Find("keys/" + ReleaseSignature.ReleaseKeyFileName));

            Assert.Equal(file.Replace("\r\n", "\n"), ReleaseSignature.PublicKeyPem);

            using var sha256 = SHA256.Create();
            Assert.Equal(Convert.ToHexString(sha256.ComputeHash(Convert.FromBase64String(PemBody(ReleaseSignature.PublicKeyPem)))).ToLowerInvariant(),
                ReleaseSignature.PublicKeyFingerprint);
        }

        [Fact]
        public void ReadSignature_IsTheSigNextToTheArtifact_OrNothing()
        {
            using var folder = new TempFolder();
            var artifact = Path.Combine(folder.Path, "hsm-agent.exe");
            File.WriteAllBytes(artifact, new byte[] { 1, 2, 3 });

            Assert.True(ReleaseSignature.ReadSignature(artifact) is null, "nothing staged");
            Assert.True(ReleaseSignature.ReadSignature(Path.Combine(folder.Path, "not-there.exe")) is null, "no artifact either");

            var signature = TestReleaseKey.Sign(new byte[] { 1, 2, 3 });
            File.WriteAllBytes(artifact + ReleaseSignature.Extension, signature);
            Assert.Equal(signature, ReleaseSignature.ReadSignature(artifact));

            File.WriteAllBytes(artifact + ReleaseSignature.Extension, Array.Empty<byte>());
            Assert.True(ReleaseSignature.ReadSignature(artifact) is null, "an empty file is no signature");

            File.WriteAllBytes(artifact + ReleaseSignature.Extension, new byte[ReleaseSignature.MaxLength + 1]);
            Assert.True(ReleaseSignature.ReadSignature(artifact) is null, "too long for any signature");
        }

        private static string PemBody(string pem)
        {
            const string begin = "-----BEGIN PUBLIC KEY-----";
            var bodyAt = pem.IndexOf(begin, StringComparison.Ordinal) + begin.Length;
            return pem.Substring(bodyAt, pem.IndexOf("-----END PUBLIC KEY-----", bodyAt, StringComparison.Ordinal) - bodyAt);
        }
    }

    /// <summary>
    /// A folder under %TEMP% with a space in its name, as %ProgramFiles% and an operator's folders
    /// have, so that quoted paths and %~dp0 are put to the test. An archive's entries can be
    /// extracted into it whole, as an operator extracts a bundle.
    /// </summary>
    internal sealed class TempFolder : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"hsm release check {Guid.NewGuid():N}");

        public TempFolder() => Directory.CreateDirectory(Path);

        public void Extract(byte[] zip)
        {
            using var archive = new ZipArchive(new MemoryStream(zip), ZipArchiveMode.Read);
            archive.ExtractToDirectory(Path, overwriteFiles: true);
        }

        public void ExtractTarGz(byte[] tarGz)
        {
            using var gzip = new GZipStream(new MemoryStream(tarGz), CompressionMode.Decompress);
            using var tar = new TarReader(gzip);
            while (tar.GetNextEntry() is { } entry)
            {
                if (entry.EntryType == TarEntryType.Directory || entry.DataStream is null)
                    continue;

                using var file = File.Create(System.IO.Path.Combine(Path, System.IO.Path.GetFileName(entry.Name)));
                entry.DataStream.CopyTo(file);
            }
        }

        public void Dispose()
        {
            try
            {
                Directory.Delete(Path, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    /// <summary>Runs where cmd.exe and Windows PowerShell 5.1 are: every Windows.</summary>
    public sealed class WindowsShellFactAttribute : FactAttribute
    {
        public WindowsShellFactAttribute()
        {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                Skip = "cmd.exe and Windows PowerShell 5.1 are Windows only";
        }
    }

    /// <summary>Runs where Git for Windows is: its bash and the openssl it ships (the Linux check is run on Windows).</summary>
    public sealed class GitBashFactAttribute : FactAttribute
    {
        public GitBashFactAttribute()
        {
            if (GitBash.Path is null)
                Skip = "Git for Windows is not installed (its bash and openssl run the Linux install script's check)";
        }
    }

    internal static class GitBash
    {
        public static string Path { get; } = Find();

        private static string Find()
        {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                return null; // the server's tests run on Windows

            var candidates = new[]
            {
                System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Git", "bin", "bash.exe"),
                System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Git", "bin", "bash.exe"),
                System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Git", "bin", "bash.exe"),
            };

            return candidates.FirstOrDefault(File.Exists);
        }
    }

    /// <summary>
    /// The classes that start cmd.exe, PowerShell or bash run alone, never beside other tests: on
    /// Windows a child process started with redirected output inherits every inheritable handle of
    /// this process, and a database another class has open opens its files inheritable — the reason
    /// <see cref="SevenZipAloneCollection"/> gives.
    /// </summary>
    [CollectionDefinition(Name, DisableParallelization = true)]
    public sealed class ReleaseSignatureAloneCollection
    {
        public const string Name = "Release signature child process (alone)";
    }

    /// <summary>
    /// The check of the release signature (#2117) as the bundles ship it, run by the interpreter the
    /// machine has: the Windows archive's check by cmd.exe, which calls the archive's own
    /// verify-release.ps1 under Windows PowerShell 5.1; the Linux archive's by bash with openssl. The
    /// signatures are made here with the test key, so .NET's signing meets the other implementations.
    /// What the checks stand before — the administrator check, the root check — and what follows them
    /// — the install itself — are left out: the check is cut out of the shipped script and run alone.
    /// </summary>
    [Collection(ReleaseSignatureAloneCollection.Name)]
    public sealed class ReleaseSignatureBundleCheckTests
    {
        private const string LinuxPackageName = "hsm-linux-probe_0.13.1_amd64.deb";
        private const string Passed = "SIGNATURE_CHECK_PASSED";

        private static readonly AgentBundleOptions _options = new("https://hsm.example.com", 443, "11111111-2222-3333-4444-555555555555", AllowUntrustedCertificate: false);
        private static readonly LinuxProbeBundleOptions _linuxOptions = new("https://hsm.example.com", 443, "11111111-2222-3333-4444-555555555555");

        private static (int ExitCode, string Output) Run(string fileName, string arguments, IDictionary<string, string> environment = null)
        {
            var start = new ProcessStartInfo(fileName, arguments)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = true,
                UseShellExecute = false,
            };
            if (environment is not null)
                foreach (var (name, value) in environment)
                    start.Environment[name] = value;

            using var process = Process.Start(start)!;
            process.StandardInput.Close(); // the pause of a refusal has nothing to wait for
            var output = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(60_000))
            {
                process.Kill(entireProcessTree: true);
                throw new TimeoutException($"{fileName} did not finish in 60 seconds");
            }

            return (process.ExitCode, output.Result + error.Result);
        }

        // The signature check of the install script the archive carried, cut out whole: from its first
        // comment to what follows it, and with the refusals it jumps to, which end the script. What
        // runs in place of the verifier can be given, for a verifier that said nothing.
        private static string WindowsSignatureCheck(string folder, string inPlaceOfTheVerifier = null)
        {
            var script = File.ReadAllText(System.IO.Path.Combine(folder, AgentInstallerBundle.InstallScript));
            const string begin = ":: The release signature (#2117)";
            var blockAt = script.IndexOf(begin, StringComparison.Ordinal);
            var afterAt = script.IndexOf("set \"INSTALL_DIR=", blockAt, StringComparison.Ordinal);
            var refusalsAt = script.IndexOf(":no_signature", afterAt, StringComparison.Ordinal);
            Assert.True(blockAt >= 0 && afterAt > blockAt && refusalsAt > afterAt, "the install script must have the signature check, and its refusals after it");

            var check = script.Substring(blockAt, afterAt - blockAt);
            if (inPlaceOfTheVerifier is not null)
            {
                var verifierAt = check.IndexOf("powershell.exe ", StringComparison.Ordinal);
                Assert.True(verifierAt >= 0, "the signature check must call the verifier next to the script");
                var lineEndAt = check.IndexOfAny(new[] { '\r', '\n' }, verifierAt);
                check = check.Substring(0, verifierAt) + inPlaceOfTheVerifier + check.Substring(lineEndAt);
            }

            var path = System.IO.Path.Combine(folder, "check.cmd");
            File.WriteAllText(path, "@echo off\r\nsetlocal\r\n" + check + $"echo {Passed}\r\nexit /b 0\r\n" + script.Substring(refusalsAt));
            return path;
        }

        private static string LinuxSignatureCheck(string folder, bool withOpensslOnThePath)
        {
            var script = File.ReadAllText(System.IO.Path.Combine(folder, LinuxProbeInstallerBundle.InstallScript));
            const string begin = "# The release signature (#2117):";
            var blockAt = script.IndexOf(begin, StringComparison.Ordinal);
            var afterAt = script.IndexOf("install -d -m 0755 -o root -g root", blockAt, StringComparison.Ordinal);
            Assert.True(blockAt >= 0 && afterAt > blockAt, "install.sh must have the signature check before its first change to the host");

            var check = System.IO.Path.Combine(folder, "check.sh");
            File.WriteAllText(check, "#!/usr/bin/env bash\nset -euo pipefail\n" +
                (withOpensslOnThePath ? "export PATH=\"/usr/bin:/mingw64/bin:$PATH\"\n" : "export PATH=\"/nowhere\"\n") +
                "cd -- \"$(dirname -- \"${BASH_SOURCE[0]}\")\"\npackages=(./" + LinuxPackageName + ")\n" +
                script.Substring(blockAt, afterAt - blockAt) + $"echo {Passed}\n");
            return check;
        }

        private static int RunCmd(string check, bool allowUnsigned) =>
            Run("cmd.exe", $"/d /c \"\"{check}\"\"", allowUnsigned ? new Dictionary<string, string> { [AgentInstallerBundle.AllowUnsignedVariable] = "1" } : null).ExitCode;


        [WindowsShellFact]
        public void WindowsArchive_InstallsOnlyWhatTheKeyOfTheArchiveSigned()
        {
            var exe = Encoding.ASCII.GetBytes("MZ-the agent, more bytes than one read\n" + new string('x', 100_000));
            using var folder = new TempFolder();
            folder.Extract(AgentInstallerBundle.BuildZip(exe, _options, TestReleaseKey.Sign(exe)));

            // The archive carries the release key of the server that built it. This one is not the test
            // key's, so the test key's public half stands in the file, as a server built with it would.
            File.WriteAllText(System.IO.Path.Combine(folder.Path, AgentInstallerBundle.ReleaseKeyFileName), TestReleaseKey.PublicPem);
            var installed = System.IO.Path.Combine(folder.Path, AgentInstallerBundle.ExeName);
            var check = WindowsSignatureCheck(folder.Path);

            var (exitCode, output) = Run("cmd.exe", $"/d /c \"\"{check}\"\"");
            Assert.True(exitCode == 0 && output.Contains(Passed), $"a signature of the key next to the script passes; exit {exitCode}: {output}");
            Assert.Contains("is valid", output);

            File.AppendAllText(installed, "changed after it was signed");
            (exitCode, output) = Run("cmd.exe", $"/d /c \"\"{check}\"\"");
            Assert.True(exitCode == 1 && !output.Contains(Passed), $"a changed exe is refused; exit {exitCode}: {output}");
            Assert.Contains("carries no valid release signature", output);

            File.WriteAllBytes(installed, exe);
            File.WriteAllBytes(installed + ReleaseSignature.Extension, TestReleaseKey.Sign(Encoding.ASCII.GetBytes("something else")));
            (exitCode, output) = Run("cmd.exe", $"/d /c \"\"{check}\"\"");
            Assert.True(exitCode == 1 && !output.Contains(Passed), $"a signature of other bytes is refused; exit {exitCode}: {output}");

            File.Delete(installed + ReleaseSignature.Extension);
            (exitCode, output) = Run("cmd.exe", $"/d /c \"\"{check}\"\"");
            Assert.True(exitCode == 1 && !output.Contains(Passed), $"no signature is refused; exit {exitCode}: {output}");
            Assert.Contains("is missing next to this script", output);

            var allowed = RunCmd(check, allowUnsigned: true);
            Assert.True(allowed == 0, $"{AgentInstallerBundle.AllowUnsignedVariable}=1 lets the unsigned exe through; exit {allowed}");
        }


        [WindowsShellFact]
        public void WindowsArchive_WithoutASignature_IsRefusedByItsOwnScript()
        {
            var exe = Encoding.ASCII.GetBytes("MZ-built from source, by hand");
            using var folder = new TempFolder();
            folder.Extract(AgentInstallerBundle.BuildZip(exe, _options)); // no signature staged: no .sig, no verifier, no key

            var (exitCode, output) = Run("cmd.exe", $"/d /c \"\"{WindowsSignatureCheck(folder.Path)}\"\"");

            Assert.True(exitCode == 1 && !output.Contains(Passed), $"exit {exitCode}: {output}");
            Assert.Contains("is missing next to this script", output);
        }

        // A verifier that crashed has judged nothing, and nothing is installed on its word. A .NET
        // process that dies of an unhandled exception ends with a negative exit code, which
        // `if errorlevel 1` lets through: any code but 0 is a refusal.
        [WindowsShellFact]
        public void WindowsArchive_InstallsNothingWhenTheVerifierCrashed()
        {
            var exe = Encoding.ASCII.GetBytes("MZ-the agent, rightly signed\n");
            using var folder = new TempFolder();
            folder.Extract(AgentInstallerBundle.BuildZip(exe, _options, TestReleaseKey.Sign(exe)));

            // The exit code of powershell.exe killed by an unhandled .NET exception, in place of the verifier.
            var (exitCode, output) = Run("cmd.exe", $"/d /c \"\"{WindowsSignatureCheck(folder.Path, "cmd /c exit -532462766")}\"\"");

            Assert.True(exitCode == 1 && !output.Contains(Passed), $"a crashed verifier is no verdict; exit {exitCode}: {output}");
            Assert.Contains("carries no valid release signature", output);
        }


        [GitBashFact]
        public void LinuxArchive_InstallsOnlyWhatTheKeyOfTheArchiveSigned()
        {
            var package = Encoding.ASCII.GetBytes("!<arch>\ndebian-binary\the package, more bytes than one read\n" + new string('x', 100_000));
            using var folder = new TempFolder();
            folder.ExtractTarGz(LinuxProbeInstallerBundle.BuildTarGz("hsm-linux-probe-demo", LinuxPackageName, package, _linuxOptions, TestReleaseKey.Sign(package)));

            // As the Windows test: the key the archive carries stands in for the test key's.
            File.WriteAllText(System.IO.Path.Combine(folder.Path, LinuxProbeInstallerBundle.ReleaseKeyFileName), TestReleaseKey.PublicPem);
            var installed = System.IO.Path.Combine(folder.Path, LinuxPackageName);
            var check = LinuxSignatureCheck(folder.Path, withOpensslOnThePath: true);

            var (exitCode, output) = Run(GitBash.Path, $"\"{check}\"");
            Assert.True(exitCode == 0 && output.Contains(Passed), $"a signature of the key next to the script passes; exit {exitCode}: {output}");
            Assert.Contains("is valid", output);

            File.AppendAllText(installed, "changed after it was signed");
            (exitCode, output) = Run(GitBash.Path, $"\"{check}\"");
            Assert.True(exitCode == 1 && !output.Contains(Passed), $"a changed package is refused; exit {exitCode}: {output}");
            Assert.Contains("carries no valid release signature", output);

            File.WriteAllBytes(installed, package);
            File.Delete(installed + ReleaseSignature.Extension);
            (exitCode, output) = Run(GitBash.Path, $"\"{check}\"");
            Assert.True(exitCode == 1 && !output.Contains(Passed), $"no signature is refused; exit {exitCode}: {output}");
            Assert.Contains("carries no release signature", output);

            // Built from source: the way in for a package no release lane signed.
            var allowed = Run(GitBash.Path, $"\"{check}\"", new Dictionary<string, string> { [LinuxProbeInstallerBundle.AllowUnsignedVariable] = "1" });
            Assert.True(allowed.ExitCode == 0 && allowed.Output.Contains(Passed) && allowed.Output.Contains("WARNING"), "the way in lets it through and says so");

            // No openssl on the host: nothing can be checked, and nothing is installed — with a warning-free refusal.
            var withoutOpenssl = Run(GitBash.Path, $"\"{LinuxSignatureCheck(folder.Path, withOpensslOnThePath: false)}\"");
            Assert.True(withoutOpenssl.ExitCode == 1 && withoutOpenssl.Output.Contains("openssl is not installed"), $"exit {withoutOpenssl.ExitCode}: {withoutOpenssl.Output}");
        }
    }
}
