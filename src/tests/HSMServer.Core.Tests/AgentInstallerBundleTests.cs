using HSMServer.Model.Agent;
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.Json;
using Xunit;

namespace HSMServer.Core.Tests
{
    public class AgentInstallerBundleTests
    {
        private static readonly AgentBundleOptions _options =
            new("https://hsm.example.com", 44330, "11111111-2222-3333-4444-555555555555", AllowUntrustedCertificate: false);

        [Fact]
        public void ConfigJson_CarriesServerAddressPortAndKey()
        {
            var json = AgentInstallerBundle.BuildConfigJson(_options);

            using var doc = JsonDocument.Parse(json);
            var server = doc.RootElement.GetProperty("server");

            Assert.Equal("https://hsm.example.com", server.GetProperty("address").GetString());
            Assert.Equal(44330, server.GetProperty("port").GetInt32());
            Assert.Equal(_options.AccessKey, server.GetProperty("accessKey").GetString());
            Assert.False(server.GetProperty("allowUntrustedCertificate").GetBoolean());
            Assert.Equal("auto", doc.RootElement.GetProperty("identity").GetProperty("computerName").GetString());
        }

        [Fact]
        public void ConfigJson_OmitsTopCpu_WhenDisabled()
        {
            var json = AgentInstallerBundle.BuildConfigJson(_options); // EnableTopCpu defaults to false

            using var doc = JsonDocument.Parse(json);
            Assert.False(doc.RootElement.TryGetProperty("topCpu", out _));
        }

        [Fact]
        public void ConfigJson_CarriesTopCpu_WhenEnabled()
        {
            var options = _options with { EnableTopCpu = true };

            var json = AgentInstallerBundle.BuildConfigJson(options);

            using var doc = JsonDocument.Parse(json);
            var topCpu = doc.RootElement.GetProperty("topCpu");
            Assert.True(topCpu.GetProperty("enabled").GetBoolean());
            Assert.Equal(60000, topCpu.GetProperty("periodMs").GetInt32());
            Assert.Equal(10, topCpu.GetProperty("count").GetInt32());
            Assert.Equal(1.0, topCpu.GetProperty("minPercent").GetDouble());
        }

        [Fact]
        public void Zip_ContainsExeConfigAndScripts()
        {
            var exeBytes = Encoding.ASCII.GetBytes("MZ-fake-signed-agent-binary");

            var zipBytes = AgentInstallerBundle.BuildZip(exeBytes, _options);

            using var memory = new MemoryStream(zipBytes);
            using var archive = new ZipArchive(memory, ZipArchiveMode.Read);

            var names = archive.Entries.Select(e => e.FullName).ToList();
            Assert.Contains(AgentInstallerBundle.ExeName, names);
            Assert.Contains(AgentInstallerBundle.ConfigName, names);
            Assert.Contains(AgentInstallerBundle.InstallScript, names);
            Assert.Contains(AgentInstallerBundle.UninstallScript, names);
            Assert.Contains(AgentInstallerBundle.ReadmeName, names);
        }

        // #1559: the bundle explains itself — a double-clicked exe only shows a hint, so the README is
        // where an operator finds install/uninstall, config/log locations, update and the Downloads page.
        [Fact]
        public void Zip_ReadmeExplainsInstallLocationsAndUpdates()
        {
            const string downloadsUrl = "https://hsm.example.com:44333/Downloads?productId=42";
            var zipBytes = AgentInstallerBundle.BuildZip(new byte[] { 0x4D, 0x5A }, _options with { DownloadsPageUrl = downloadsUrl });

            using var memory = new MemoryStream(zipBytes);
            using var archive = new ZipArchive(memory, ZipArchiveMode.Read);
            using var entryStream = archive.GetEntry(AgentInstallerBundle.ReadmeName).Open();
            using var copy = new MemoryStream();
            entryStream.CopyTo(copy);
            var bytes = copy.ToArray();
            var readme = Encoding.ASCII.GetString(bytes);

            Assert.All(bytes, b => Assert.True(b < 0x80, $"README.txt must be plain ASCII (byte 0x{b:X2})"));
            Assert.DoesNotMatch("(?<!\r)\n", readme); // CRLF only, so Notepad shows the line breaks
            Assert.EndsWith("\r\n", readme);

            Assert.Contains("Right-click " + AgentInstallerBundle.InstallScript + " and choose \"Run as administrator\".", readme);
            Assert.Contains("Right-click " + AgentInstallerBundle.UninstallScript + " and choose \"Run as administrator\".", readme);
            Assert.Contains("Service name:  HSMAgent", readme);
            Assert.Contains("Config:        %ProgramData%\\HSM Agent\\" + AgentInstallerBundle.ConfigName, readme);
            Assert.Contains("Logs:          %ProgramData%\\HSM Agent\\logs\\hsm-agent.log", readme);
            Assert.Contains("restricted to SYSTEM and Administrators", readme);
            Assert.Contains("--console --config", readme);
            Assert.Contains("download a fresh archive and run " + AgentInstallerBundle.InstallScript + " as Administrator", readme);
            // #2026: from the server it is the command; the agent no longer updates itself.
            Assert.Contains("\"%ProgramFiles%\\HSM Agent\\hsm-agent.exe\" --update", readme);
            Assert.Contains("--check-update", readme);
            // #2033: --update refuses every exe but the installed one, so the README says which
            // that is and where to find it, and not the default path alone.
            Assert.Contains("run the installed " + AgentInstallerBundle.ExeName, readme);
            Assert.Contains("(sc qc HSMAgent prints it)", readme);
            Assert.Contains("anywhere else exits with 1 and names the installed exe", readme);
            Assert.Contains(AgentInstallerBundle.ExeName + " is identical in every download, for every product; only " + AgentInstallerBundle.ConfigName + " differs.", readme);
            Assert.Contains("Downloads page of the HSM server", readme);
            Assert.Contains(downloadsUrl, readme);

            // Every file the zip carries is described.
            foreach (var entry in archive.Entries)
                Assert.Contains(entry.FullName, readme);
        }

        [Fact]
        public void Readme_WithoutDownloadsUrl_KeepsTheMenuHint()
        {
            var readme = AgentInstallerBundle.BuildReadme();

            Assert.Contains("main menu > Downloads", readme);
            Assert.DoesNotContain("http", readme);
        }

        // #2026: update-hsmagent-service.cmd is gone. It copied the install script's swap without
        // the hash check, the health gate and the rollback; what remains is --update (from the
        // server) and the install script run again (from an archive), and no text the bundle
        // carries may point at the deleted script.
        [Fact]
        public void Update_NamesTheCommandAndTheInstallScript_NotTheDeletedScript()
        {
            Assert.DoesNotContain("update-hsmagent-service.cmd", AgentInstallerBundle.BuildReadme());
            Assert.DoesNotContain("update-hsmagent-service.cmd", AgentInstallerBundle.BuildInstallScript());
        }

        // #2033: --update verifies the server's certificate, whatever the config of the bundle
        // carries. A server with a self-signed certificate is reached for one update only with
        // --allow-untrusted, and the README says both.
        [Fact]
        public void Update_ReadmeSaysTheCertificateIsVerifiedAndNamesTheFlag()
        {
            var readme = AgentInstallerBundle.BuildReadme();

            Assert.Contains("--allow-untrusted", readme);
            Assert.Contains("verifies this server's certificate", readme);
        }

        [Fact]
        public void Zip_KeepsExeByteIdentical()
        {
            var exeBytes = Encoding.ASCII.GetBytes("MZ-fake-signed-agent-binary-\0\x01\x02");

            var zipBytes = AgentInstallerBundle.BuildZip(exeBytes, _options);

            using var memory = new MemoryStream(zipBytes);
            using var archive = new ZipArchive(memory, ZipArchiveMode.Read);

            using var entryStream = archive.GetEntry(AgentInstallerBundle.ExeName).Open();
            using var copy = new MemoryStream();
            entryStream.CopyTo(copy);

            Assert.Equal(exeBytes, copy.ToArray());
        }

        [Fact]
        public void Zip_ConfigEntryCarriesAddressAndKey()
        {
            var zipBytes = AgentInstallerBundle.BuildZip(new byte[] { 0x4D, 0x5A }, _options);

            using var memory = new MemoryStream(zipBytes);
            using var archive = new ZipArchive(memory, ZipArchiveMode.Read);
            using var reader = new StreamReader(archive.GetEntry(AgentInstallerBundle.ConfigName).Open());

            var json = reader.ReadToEnd();
            Assert.Contains(_options.AccessKey, json);
            Assert.Contains("https://hsm.example.com", json);
        }

        [Fact]
        public void InstallScript_RegistersAndStartsTheService()
        {
            var zipBytes = AgentInstallerBundle.BuildZip(new byte[] { 0x4D, 0x5A }, _options);

            using var memory = new MemoryStream(zipBytes);
            using var archive = new ZipArchive(memory, ZipArchiveMode.Read);
            using var reader = new StreamReader(archive.GetEntry(AgentInstallerBundle.InstallScript).Open());

            var script = reader.ReadToEnd();
            Assert.Contains("--install", script);
            Assert.Contains("HSMAgent", script);
        }

        // #1279: the config carries the access key, so the data dir must be admin-only (by SID, not a
        // localized name, inheritance from %ProgramData% removed) before the config is copied into it.
        [Fact]
        public void InstallScript_RestrictsDataDirBeforeCopyingConfig()
        {
            var script = AgentInstallerBundle.BuildInstallScript();

            const string reparseCheck = "if not \"%DATA_DIR_ATTR:l=%\"==\"%DATA_DIR_ATTR%\" (";
            const string setOwner = "icacls \"%DATA_DIR%\" /setowner *S-1-5-32-544";
            var mkdirAt = script.IndexOf("mkdir \"%DATA_DIR%\"", StringComparison.Ordinal);
            var reparseCheckAt = script.IndexOf(reparseCheck, StringComparison.Ordinal);
            const string harden = "icacls \"%DATA_DIR%\" /inheritance:r /grant *S-1-5-18:(OI)(CI)F /grant *S-1-5-32-544:(OI)(CI)F";
            var setOwnerAt = script.IndexOf(setOwner, StringComparison.Ordinal);
            var hardenAt = script.IndexOf(harden, StringComparison.Ordinal);
            var copyConfigAt = script.IndexOf("copy /Y \"%~dp0" + AgentInstallerBundle.ConfigName + "\"", StringComparison.Ordinal);

            Assert.True(reparseCheckAt >= 0, "install script must refuse a data dir that is a junction / symlink");
            Assert.True(mkdirAt >= 0 && mkdirAt < reparseCheckAt, "the reparse-point check runs on the dir the script just ensured");
            Assert.True(reparseCheckAt < setOwnerAt, "a junction / symlink is refused BEFORE icacls touches it");
            Assert.True(setOwnerAt >= 0, "install script must make Administrators the data dir's owner");
            Assert.True(hardenAt >= 0, "install script must restrict the data dir with icacls");
            Assert.True(copyConfigAt >= 0, "install script must copy config.json");
            Assert.True(setOwnerAt < hardenAt, "the owner is taken before the DACL is rewritten");
            Assert.True(hardenAt < copyConfigAt, "the data dir must be restricted BEFORE config.json is copied in");
        }

        // The static packaging scripts (src/agent/packaging/*.cmd, used for the manual-artifact install)
        // must stay identical to what the server generates for the download, so they can't drift.
        // Compared with line endings normalized (the static files' CRLF is an eol-policy concern).
        [Fact]
        public void StaticInstallScript_MatchesGenerated()
        {
            Assert.Equal(
                Normalize(AgentInstallerBundle.BuildInstallScript()),
                Normalize(File.ReadAllText(RepoFile("src/agent/packaging/install-hsmagent-service.cmd"))));
        }

        [Fact]
        public void StaticUninstallScript_MatchesGenerated()
        {
            Assert.Equal(
                Normalize(AgentInstallerBundle.BuildUninstallScript()),
                Normalize(File.ReadAllText(RepoFile("src/agent/packaging/uninstall-hsmagent-service.cmd"))));
        }

        // #2117: the release signature travels with the exe, together with what the install script
        // checks it with — the repository's verifier and the release key, as the server carries them.
        [Fact]
        public void Zip_WithSignature_CarriesItWithTheVerifierAndTheKey()
        {
            var signature = new byte[384];
            new Random(2117).NextBytes(signature);

            var entries = Entries(AgentInstallerBundle.BuildZip(new byte[] { 0x4D, 0x5A }, _options, signature));

            Assert.Equal(signature, entries[AgentInstallerBundle.SignatureName]);
            Assert.Equal(ReleaseSignature.VerifyScript.Replace("\n", "\r\n"), Encoding.ASCII.GetString(entries[AgentInstallerBundle.VerifyScriptName]));
            Assert.Equal(ReleaseSignature.PublicKeyPem, Encoding.ASCII.GetString(entries[AgentInstallerBundle.ReleaseKeyFileName]));
        }

        // #2117: a server that stages no .sig builds the archive all the same, without the three, and
        // the README says why its install script installs nothing from it.
        [Fact]
        public void Zip_WithoutSignature_CarriesNeither_AndTheReadmeSaysWhy()
        {
            var entries = Entries(AgentInstallerBundle.BuildZip(new byte[] { 0x4D, 0x5A }, _options));

            Assert.DoesNotContain(AgentInstallerBundle.SignatureName, entries.Keys);
            Assert.DoesNotContain(AgentInstallerBundle.VerifyScriptName, entries.Keys);
            Assert.DoesNotContain(AgentInstallerBundle.ReleaseKeyFileName, entries.Keys);

            var readme = Encoding.ASCII.GetString(entries[AgentInstallerBundle.ReadmeName]);
            Assert.Contains("This archive carries no release signature", readme);
            Assert.Contains(AgentInstallerBundle.AllowUnsignedVariable + "=1", readme);
        }

        // #2117: the README of a signed archive says what is checked, and that the copy to trust the
        // check against is the repository's, which this server did not write.
        [Fact]
        public void Zip_WithSignature_ReadmeNamesTheCheckAndTheRepositoryCopy()
        {
            var entries = Entries(AgentInstallerBundle.BuildZip(new byte[] { 0x4D, 0x5A }, _options, new byte[384]));

            // The bytes of the entry, not the decoded text: decoding as ASCII writes '?' over what is not.
            Assert.All(entries[AgentInstallerBundle.ReadmeName], b => Assert.True(b < 0x80, "README.txt must be plain ASCII"));
            var readme = Encoding.ASCII.GetString(entries[AgentInstallerBundle.ReadmeName]);

            foreach (var entry in entries.Keys)
                Assert.Contains(entry, readme);

            Assert.Contains("Release signature", readme);
            Assert.Contains("keys/verify-release.ps1", readme);
            Assert.Contains("keys/" + AgentInstallerBundle.ReleaseKeyFileName, readme);
            Assert.Contains("github.com/SoftFx/Hierarchical-Sensor-Monitoring", readme);
            Assert.Contains("Exit code 0: it is a release. Anything else: install nothing from this folder.", readme);
        }

        // #2117: the exe is run for the first time, and anything is installed, only after its signature
        // was checked. A refusal goes through a label to an `exit /b 1` of its own, which is what hands
        // its code to whoever ran the script, and the good end does not fall through into one.
        [Fact]
        public void InstallScript_ChecksTheSignatureBeforeTheExeRuns()
        {
            var script = AgentInstallerBundle.BuildInstallScript();

            var checkAt = script.IndexOf("powershell.exe -NoProfile -ExecutionPolicy Bypass -File \"%~dp0" + AgentInstallerBundle.VerifyScriptName + "\"", StringComparison.Ordinal);
            Assert.True(checkAt >= 0, "install script must check the release signature with the verifier next to it");
            Assert.True(script.IndexOf("\"%~dp0" + AgentInstallerBundle.ExeName + "\" --version", StringComparison.Ordinal) > checkAt, "the exe is run only after the check");
            Assert.True(script.IndexOf("icacls \"%DATA_DIR%\"", StringComparison.Ordinal) > checkAt, "no permissions are changed before the check");
            Assert.True(script.IndexOf("mkdir \"%INSTALL_DIR%\"", StringComparison.Ordinal) > checkAt, "nothing is installed before the check");

            Assert.Contains("if not exist \"%~dp0" + AgentInstallerBundle.SignatureName + "\" goto no_signature", script);
            // Any code but 0 refuses: a verifier that crashed ends with a negative one, which "if errorlevel 1" lets through.
            Assert.Contains("if not \"%errorlevel%\"==\"0\" goto bad_signature", script);
            Assert.DoesNotContain("if errorlevel 1 goto bad_signature", script);
            Assert.Contains("if \"%" + AgentInstallerBundle.AllowUnsignedVariable + "%\"==\"1\" (", script);

            var endAt = script.IndexOf("exit /b 0", StringComparison.Ordinal);
            Assert.True(endAt >= 0, "the script's good end must be an explicit exit /b 0: the refusals follow it");
            foreach (var (label, said) in new[] { ("no_signature", "is missing next to this script"), ("bad_signature", "carries no valid release signature") })
            {
                var at = script.IndexOf(":" + label, endAt, StringComparison.Ordinal);
                Assert.True(at >= 0, $":{label} must follow the good end of the script");
                Assert.Contains(said, script.Substring(at));
                Assert.Contains("exit /b 1", script.Substring(at));
            }
        }

        private static string Normalize(string text) => text.Replace("\r\n", "\n").Replace("\r", "\n");

        private static Dictionary<string, byte[]> Entries(byte[] zipBytes)
        {
            using var archive = new ZipArchive(new MemoryStream(zipBytes), ZipArchiveMode.Read);
            return archive.Entries.ToDictionary(e => e.FullName, e =>
            {
                using var copy = new MemoryStream();
                e.Open().CopyTo(copy);
                return copy.ToArray();
            });
        }

        private static string RepoFile(string relative) => RepositoryFile.Find(relative);
    }
}
