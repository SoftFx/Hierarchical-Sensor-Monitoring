using HSMServer.Model.Agent;
using System;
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
        public void InstallScript_HandsTheBundledVectorToInstall()
        {
            // #2040: a bundle with vector\bin\vector.exe installs or updates the agent's Vector through
            // --install --vector-from; a bundle without it runs a plain --install.
            var script = AgentInstallerBundle.BuildInstallScript();
            Assert.Contains("if exist \"%~dp0vector\\bin\\vector.exe\" set VECTOR_FROM=--vector-from \"%~dp0vector\"", script);
            Assert.Contains("\"%INSTALL_DIR%\\hsm-agent.exe\" --install %VECTOR_FROM%", script);
            Assert.True(script.IndexOf("set \"VECTOR_FROM=\"", StringComparison.Ordinal) <
                        script.IndexOf("--install %VECTOR_FROM%", StringComparison.Ordinal));
        }

        [Fact]
        public void InstallScript_StartsTheAgentWhenOnlyTheVectorStepFailed()
        {
            // #2040: --install exits 3 when the agent's service is installed and only the Vector step
            // failed. Metrics must not stop for the log shipper: the script aborts only on another
            // non-zero code, starts HSMAgent, and then reports the Vector failure with exit code 3.
            var script = Normalize(AgentInstallerBundle.BuildInstallScript());
            int At(string text)
            {
                var index = script.IndexOf(text, StringComparison.Ordinal);
                Assert.True(index >= 0, "missing: " + text);
                return index;
            }

            var install = At("--install %VECTOR_FROM%\n");
            var saved = At("set \"INSTALL_RC=%errorlevel%\"\n");
            var abort = At("if %INSTALL_RC% neq 0 if %INSTALL_RC% neq 3 (\n  echo HSM Agent --install failed. & pause & exit /b 1\n)");
            var start = At("sc start HSMAgent\n");
            var report = At("if %INSTALL_RC% equ 3 (\n  echo HSM Agent installed and started, but installing its Vector failed");
            var exit = At("  pause & exit /b 3\n)");
            var done = At("echo HSM Agent installed and started.\n");
            Assert.True(install < saved && saved < abort && abort < start && start < report && report < exit && exit < done);
            Assert.Equal("3", AgentInstallerBundle.VectorStepFailedExitCode);
            Assert.DoesNotContain("--install %VECTOR_FROM%\nif %errorlevel% neq 0", script);
        }

        [Fact]
        public void StaticUninstallScript_MatchesGenerated()
        {
            Assert.Equal(
                Normalize(AgentInstallerBundle.BuildUninstallScript()),
                Normalize(File.ReadAllText(RepoFile("src/agent/packaging/uninstall-hsmagent-service.cmd"))));
        }

        private static string Normalize(string text) => text.Replace("\r\n", "\n").Replace("\r", "\n");

        private static string RepoFile(string relative)
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            var native = relative.Replace('/', Path.DirectorySeparatorChar);
            while (dir is not null)
            {
                var candidate = Path.Combine(dir.FullName, native);
                if (File.Exists(candidate))
                    return candidate;
                dir = dir.Parent;
            }

            throw new FileNotFoundException($"Could not locate '{relative}' above {AppContext.BaseDirectory}");
        }
    }
}
