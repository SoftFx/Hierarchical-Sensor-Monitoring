using HSMServer.Model.Agent;
using System.Collections.Generic;
using System.Formats.Tar;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.Json;
using Xunit;

namespace HSMServer.Core.Tests
{
    // Per-product Linux probe bundle (#1424): the .tar.gz layout, the byte-identical .deb, the key kept
    // out of config.json, the config schema and the tar entry modes install.sh relies on.
    public class LinuxProbeInstallerBundleTests
    {
        private const string Folder = "hsm-linux-probe-demo";
        private const string PackageName = "hsm-linux-probe_0.1.0_amd64.deb";
        private const string Key = "11111111-2222-3333-4444-555555555555";
        private const string CaPem = "-----BEGIN CERTIFICATE-----\nTUlJ\n-----END CERTIFICATE-----\n";

        private static readonly LinuxProbeBundleOptions _options = new("https://hsm.example.com", 44330, Key);

        private static readonly byte[] _package = Encoding.ASCII.GetBytes("!<arch>\ndebian-binary\0\x01\x02\xff-fake-deb");


        [Fact]
        public void TarGz_ContainsPackageConfigKeyAndScripts()
        {
            var entries = Read(LinuxProbeInstallerBundle.BuildTarGz(Folder, PackageName, _package, _options));

            Assert.Equal(
                new[] { PackageName, "config.json", "access-key", "install.sh", "uninstall.sh" }.OrderBy(n => n),
                entries.Keys.OrderBy(n => n));
        }

        [Fact]
        public void TarGz_CarriesServerCa_OnlyWhenGiven()
        {
            var without = Read(LinuxProbeInstallerBundle.BuildTarGz(Folder, PackageName, _package, _options));
            var with = Read(LinuxProbeInstallerBundle.BuildTarGz(Folder, PackageName, _package, _options with { ServerCaPem = CaPem }));

            Assert.False(without.ContainsKey(LinuxProbeInstallerBundle.ServerCaName));
            Assert.Equal(CaPem, Encoding.ASCII.GetString(with[LinuxProbeInstallerBundle.ServerCaName].Content));
        }

        [Fact]
        public void TarGz_KeepsPackageByteIdentical()
        {
            var entries = Read(LinuxProbeInstallerBundle.BuildTarGz(Folder, PackageName, _package, _options));

            Assert.Equal(_package, entries[PackageName].Content);
        }

        [Fact]
        public void Key_IsOnlyInAccessKeyFile_NeverInConfigOrScripts()
        {
            var entries = Read(LinuxProbeInstallerBundle.BuildTarGz(Folder, PackageName, _package, _options with { ServerCaPem = CaPem }));

            Assert.Equal(Key, Encoding.ASCII.GetString(entries["access-key"].Content).Trim());

            foreach (var (name, entry) in entries.Where(e => e.Key != "access-key"))
                Assert.DoesNotContain(Key, Encoding.UTF8.GetString(entry.Content));
        }

        [Fact]
        public void ConfigJson_HasTheProbeSchemaFields()
        {
            using var doc = JsonDocument.Parse(LinuxProbeInstallerBundle.BuildConfigJson(_options));
            var hsm = doc.RootElement.GetProperty("hsm");

            Assert.Equal("https://hsm.example.com", hsm.GetProperty("address").GetString());
            Assert.Equal(44330, hsm.GetProperty("port").GetInt32());
            Assert.Equal("/run/credentials/hsm-linux-probe.service/access-key", hsm.GetProperty("accessKeyFile").GetString());
            // One product = one host: no computer node (#1493) and the module node `.probe` (#1496),
            // written out so the layout does not depend on the probe's defaults, which were
            // `LinuxProbe` before 0.6.0 and empty in 0.6.0 (#1495).
            Assert.Equal("", hsm.GetProperty("computerName").GetString());
            Assert.Equal(".probe", hsm.GetProperty("module").GetString());

            Assert.False(hsm.TryGetProperty("accessKey", out _));
            Assert.False(hsm.TryGetProperty("allowUntrustedCertificate", out _));
        }

        [Fact]
        public void ConfigJson_OmitsTopCpu_WhenDisabled()
        {
            using var doc = JsonDocument.Parse(LinuxProbeInstallerBundle.BuildConfigJson(_options)); // EnableTopCpu defaults to false

            Assert.False(doc.RootElement.TryGetProperty("topCpu", out _));
        }

        [Fact]
        public void ConfigJson_CarriesTheAgentsTopCpuBlock_WhenEnabled()
        {
            using var doc = JsonDocument.Parse(LinuxProbeInstallerBundle.BuildConfigJson(_options with { EnableTopCpu = true }));
            var topCpu = doc.RootElement.GetProperty("topCpu");

            // The probe reads the agent's keys and defaults at the same top level (#1479).
            Assert.True(topCpu.GetProperty("enabled").GetBoolean());
            Assert.Equal(60000, topCpu.GetProperty("periodMs").GetInt32());
            Assert.Equal(10, topCpu.GetProperty("count").GetInt32());
            Assert.Equal(1.0, topCpu.GetProperty("minPercent").GetDouble());

            using var agent = JsonDocument.Parse(AgentInstallerBundle.BuildConfigJson(new AgentBundleOptions("https://hsm.example.com", 44330, Key, false, EnableTopCpu: true)));
            Assert.Equal(agent.RootElement.GetProperty("topCpu").GetRawText(), topCpu.GetRawText());

            // The rest of the probe config is unchanged by the switch.
            Assert.Equal("https://hsm.example.com", doc.RootElement.GetProperty("hsm").GetProperty("address").GetString());
            Assert.EndsWith("}\n", LinuxProbeInstallerBundle.BuildConfigJson(_options with { EnableTopCpu = true }));
        }

        /// <summary>
        /// The shell pattern install.sh uses, applied (POSIX classes translated for .NET) to exactly
        /// what the bundle writes, newlines removed as install.sh removes them: a serializer change that
        /// broke the match would otherwise silently drop the drop-in on every install.
        /// </summary>
        [Fact]
        public void TopCpu_InstallScriptPatternMatchesTheGeneratedConfig()
        {
            Assert.DoesNotContain("'", LinuxProbeInstallerBundle.TopCpuEnabledPattern); // embedded in '...'
            var pattern = new System.Text.RegularExpressions.Regex(
                LinuxProbeInstallerBundle.TopCpuEnabledPattern.Replace("[[:space:]]", @"\s"));
            string Flatten(string json) => json.Replace("\r", "").Replace("\n", "");

            Assert.Matches(pattern, Flatten(LinuxProbeInstallerBundle.BuildConfigJson(_options with { EnableTopCpu = true })));
            Assert.DoesNotMatch(pattern, Flatten(LinuxProbeInstallerBundle.BuildConfigJson(_options)));

            // Hand-written shapes the operator may keep: key order, spacing, a disabled block.
            Assert.Matches(pattern, "{\"topCpu\":{\"count\":10, \"enabled\" :\ttrue}}");
            Assert.DoesNotMatch(pattern, "{\"topCpu\": {\"enabled\": false, \"count\": 10}}");
            Assert.DoesNotMatch(pattern, "{\"topCpu\": {\"enabled\": false}, \"x\": {\"enabled\": true}}");

            // Only the TOP-LEVEL block counts (#1507): the probe reads no other, so a block nested one
            // level too deep must not lift ProtectProc for a feature that is not running.
            Assert.DoesNotMatch(pattern, "{\"probe\": {\"topCpu\": {\"enabled\": true}}}");
            Assert.DoesNotMatch(pattern, "{\"hsm\": {\"port\": 1}, \"probe\": { \"docker\": {\"exclude\": []}, \"topCpu\": {\"enabled\": true} }}");
            Assert.DoesNotMatch(pattern, "{\"a\": {\"b\": {\"c\": {\"topCpu\": {\"enabled\": true}}}}}");

            // Braces inside string values are text, not structure (#1515): an exclude pattern before
            // topCpu, at the top level and nested, with escaped quotes and backslashes around them.
            Assert.Matches(pattern, "{\"probe\": {\"docker\": {\"exclude\": [\"web-{1,3}\", \"}\"]}}, \"topCpu\": {\"enabled\": true}}");
            Assert.Matches(pattern, "{\"note\": \"a } b { c\", \"topCpu\": {\"enabled\": true}}");
            Assert.Matches(pattern, "{\"note\": \"say \\\"}\\\" \\\\\", \"topCpu\": {\"enabled\": true}}");
            Assert.DoesNotMatch(pattern, "{\"note\": \"a } b { c\", \"topCpu\": {\"enabled\": false}}");
            // A key spelled inside a string is not a key, and a block nested under a string-bearing
            // sibling is still nested.
            Assert.DoesNotMatch(pattern, "{\"note\": \"\\\"topCpu\\\": {\\\"enabled\\\": true}\"}");
            Assert.DoesNotMatch(pattern, "{\"probe\": {\"name\": \"}\", \"topCpu\": {\"enabled\": true}}}");

            // A top-level block after nested siblings, as in config.example.json (three levels deep).
            Assert.Matches(pattern,
                "  {\"hsm\": {\"port\": 1}, \"probe\": {\"hostSensors\": {\"enabled\": true}, " +
                "\"docker\": {\"exclude\": [], \"enabled\": true}}, \"topCpu\": {\"enabled\": true, \"count\": 10}, " +
                "\"shutdownTimeoutSec\": 10}");
        }

        [Fact]
        public void TopCpu_InstallScriptLiftsProtectProcOnlyWhenEnabled()
        {
            var off = LinuxProbeInstallerBundle.BuildInstallScript();
            var on = LinuxProbeInstallerBundle.BuildInstallScript(enableTopCpu: true);

            // Both scripts decide from the config installed on the host (the bundle's, or the kept one),
            // not from the bundle's switch: a kept config that enables topCpu wins over a bundle without it.
            foreach (var script in new[] { off, on })
            {
                Assert.Contains("TOP_CPU_DROPIN=\"/etc/systemd/system/hsm-linux-probe.service.d/top-cpu.conf\"", script);
                // grep without -q reads all input, so pipefail never sees tr killed by SIGPIPE.
                Assert.Contains("if tr -d '\\r\\n' 2>/dev/null < \"$CONFIG_DIR/config.json\" \\\n" +
                                "  | grep -E '" + LinuxProbeInstallerBundle.TopCpuEnabledPattern + "' >/dev/null; then", script);
                Assert.DoesNotContain("grep -Eq", script);
                Assert.Contains("  cat > \"$TOP_CPU_DROPIN\" <<'EOF'", script);
                Assert.Contains("\n[Service]\nProtectProc=default\nEOF\n", script);
                // Anything else (off, missing, unrecognised) removes the drop-in: the safe side.
                Assert.Contains("    rm -f \"$TOP_CPU_DROPIN\"", script);
                // Decided after the config is placed and before systemd is reloaded and the unit (re)started.
                var check = script.IndexOf("top_cpu_on=0", System.StringComparison.Ordinal);
                Assert.True(script.IndexOf("install -m 0644 -o root -g root config.json", System.StringComparison.Ordinal) < check);
                Assert.True(check < script.IndexOf("\nsystemctl daemon-reload\n", System.StringComparison.Ordinal));
                Assert.DoesNotContain("python", script);
                Assert.DoesNotContain("jq ", script);
            }

            // Only a bundle that enables top CPU warns when the kept config does not.
            Assert.Contains("WARNING: this bundle enables top CPU processes, but the existing $CONFIG_DIR/config.json was kept and does not.", on);
            Assert.Contains("sudo ./install.sh --force-config", on);
            Assert.Contains("RUNBOOK.md, 'Top CPU processes'", on);
            Assert.DoesNotContain("WARNING: this bundle enables top CPU", off);

            // The bundle ships the script matching its config.
            var entries = Read(LinuxProbeInstallerBundle.BuildTarGz(Folder, PackageName, _package, _options with { EnableTopCpu = true }));
            Assert.Equal(on, Encoding.UTF8.GetString(entries["install.sh"].Content));
            Assert.Contains("\"topCpu\"", Encoding.UTF8.GetString(entries["config.json"].Content));

            Assert.Contains("rm -f \"/etc/systemd/system/hsm-linux-probe.service.d/top-cpu.conf\"", LinuxProbeInstallerBundle.BuildUninstallScript());
        }

        /// <summary>
        /// The top disk I/O check (#1547) is the top-CPU one for the "topDiskIo" key: only an enabled
        /// TOP-LEVEL block starts the root helper, the only one the probe and the helper read.
        /// </summary>
        [Fact]
        public void TopDiskIo_InstallScriptPatternMatchesTopLevelBlockOnly()
        {
            Assert.DoesNotContain("'", LinuxProbeInstallerBundle.TopDiskIoEnabledPattern); // embedded in '...'
            var pattern = new System.Text.RegularExpressions.Regex(
                LinuxProbeInstallerBundle.TopDiskIoEnabledPattern.Replace("[[:space:]]", @"\s"));
            string Flatten(string json) => json.Replace("\r", "").Replace("\n", "");

            // The bundle never enables it: there is no server switch, the operator does.
            Assert.DoesNotMatch(pattern, Flatten(LinuxProbeInstallerBundle.BuildConfigJson(_options)));
            Assert.DoesNotMatch(pattern, Flatten(LinuxProbeInstallerBundle.BuildConfigJson(_options with { EnableTopCpu = true })));

            Assert.Matches(pattern, "{\"topDiskIo\":{\"count\":10, \"enabled\" :\ttrue}}");
            Assert.DoesNotMatch(pattern, "{\"topDiskIo\": {\"enabled\": false, \"count\": 10}}");
            Assert.DoesNotMatch(pattern, "{\"topDiskIo\": {\"enabled\": false}, \"x\": {\"enabled\": true}}");
            // topCpu enabled does not switch on top disk I/O, nor the reverse.
            Assert.DoesNotMatch(pattern, "{\"topCpu\": {\"enabled\": true}, \"topDiskIo\": {\"enabled\": false}}");
            Assert.DoesNotMatch(
                new System.Text.RegularExpressions.Regex(LinuxProbeInstallerBundle.TopCpuEnabledPattern.Replace("[[:space:]]", @"\s")),
                "{\"topCpu\": {\"enabled\": false}, \"topDiskIo\": {\"enabled\": true}}");

            // Nested one level too deep, spelled inside a string, or after a brace inside a string.
            Assert.DoesNotMatch(pattern, "{\"probe\": {\"topDiskIo\": {\"enabled\": true}}}");
            Assert.DoesNotMatch(pattern, "{\"note\": \"\\\"topDiskIo\\\": {\\\"enabled\\\": true}\"}");
            Assert.Matches(pattern, "{\"note\": \"a } b { c\", \"topDiskIo\": {\"enabled\": true}}");

            // The shape of config.example.json with both blocks, top disk I/O switched on by hand.
            Assert.Matches(pattern,
                "  {\"hsm\": {\"port\": 1}, \"probe\": {\"hostSensors\": {\"enabled\": true}, " +
                "\"docker\": {\"exclude\": [], \"enabled\": true}}, \"topCpu\": {\"enabled\": false, \"count\": 10}, " +
                "\"topDiskIo\": {\"enabled\": true, \"periodMs\": 60000, \"minBytesPerSec\": 1048576, \"count\": 10}, " +
                "\"shutdownTimeoutSec\": 10}");
        }

        [Fact]
        public void TopDiskIo_InstallScriptRunsTheRootHelperOnlyWhenTheHostConfigEnablesIt()
        {
            // The step does not depend on the bundle's top-CPU switch.
            foreach (var script in new[] { LinuxProbeInstallerBundle.BuildInstallScript(), LinuxProbeInstallerBundle.BuildInstallScript(enableTopCpu: true) })
            {
                // Opt-in and not advertised: one comment line, no output but the old-package WARNING.
                Assert.Contains("# topDiskIo (advanced, opt-in): start/stop the root helper according to the host config.\n" +
                                "IO_UNIT=hsm-linux-probe-io.service\n" +
                                "if tr -d '\\r\\n' 2>/dev/null < \"$CONFIG_DIR/config.json\" \\\n" +
                                "  | grep -E '" + LinuxProbeInstallerBundle.TopDiskIoEnabledPattern + "' >/dev/null; then\n", script);
                // On: enabled and (re)started, so a changed periodMs applies; a missing unit (an old
                // package) is a WARNING, not a failed install.
                Assert.Contains("  if ! { systemctl enable \"$IO_UNIT\" >/dev/null 2>&1 && systemctl restart \"$IO_UNIT\"; }; then\n" +
                                "    echo \"WARNING: topDiskIo is on in $CONFIG_DIR/config.json, but $IO_UNIT could not be enabled", script);
                // Off: a helper that was enabled or running is stopped and disabled with one neutral line
                // (an operator who enabled it by hand must see that a re-run turned it off); a host that
                // never enabled it prints nothing. The preserved snapshot (every process's pid, name and
                // counters) is removed either way.
                Assert.Contains("else\n  if systemctl is-enabled --quiet \"$IO_UNIT\" 2>/dev/null || systemctl is-active --quiet \"$IO_UNIT\" 2>/dev/null; then\n" +
                                "    systemctl disable --now \"$IO_UNIT\" >/dev/null 2>&1 || true\n" +
                                "    echo \"Stopped and disabled $IO_UNIT (not enabled in $CONFIG_DIR/config.json).\"\n" +
                                "  fi\n  rm -rf /run/hsm-linux-probe-io\nfi\n", script);
                Assert.DoesNotContain("Top disk I/O", script);
                Assert.DoesNotContain("top disk I/O", script);
                // One mechanism: the probe gets no drop-in and no capability for it.
                Assert.DoesNotContain("top-disk-io.conf", script);
                Assert.DoesNotContain("CAP_SYS_PTRACE", script);
                Assert.DoesNotContain("CAP_DAC_READ_SEARCH", script);
                // Decided from the config placed above, after systemd learned the package's units and
                // before the probe is (re)started.
                var check = script.IndexOf("IO_UNIT=", System.StringComparison.Ordinal);
                Assert.True(script.IndexOf("install -m 0644 -o root -g root config.json", System.StringComparison.Ordinal) < check);
                Assert.True(script.IndexOf("\nsystemctl daemon-reload\n", System.StringComparison.Ordinal) < check);
                Assert.True(check < script.IndexOf("systemctl enable --now \"$UNIT\"", System.StringComparison.Ordinal));
                Assert.DoesNotContain("grep -Eq", script);
            }

            // No bundle-switch warning: the bundle never asks for it, so a kept config cannot contradict it.
            Assert.DoesNotContain("WARNING: this bundle enables top disk", LinuxProbeInstallerBundle.BuildInstallScript(enableTopCpu: true));

            var uninstall = LinuxProbeInstallerBundle.BuildUninstallScript();
            Assert.Contains("systemctl disable --now hsm-linux-probe-io.service 2>/dev/null || true\nrm -rf /run/hsm-linux-probe-io\n", uninstall);
            Assert.DoesNotContain("top-disk-io.conf", uninstall);
            Assert.Contains("# topDiskIo helper (advanced, opt-in).\nsystemctl disable --now hsm-linux-probe-io.service", uninstall);
            Assert.DoesNotContain("Top disk I/O", uninstall);
            Assert.DoesNotContain("top disk I/O", uninstall);
        }

        [Fact]
        public void TarEntries_HaveExpectedModesAndRootOwnership()
        {
            var entries = Read(LinuxProbeInstallerBundle.BuildTarGz(Folder, PackageName, _package, _options with { ServerCaPem = CaPem }));

            const UnixFileMode rwxr_xr_x = (UnixFileMode)0b111_101_101; // 0755
            const UnixFileMode rw_r__r__ = (UnixFileMode)0b110_100_100; // 0644
            const UnixFileMode rw_______ = (UnixFileMode)0b110_000_000; // 0600

            Assert.Equal(rwxr_xr_x, entries["install.sh"].Mode);
            Assert.Equal(rwxr_xr_x, entries["uninstall.sh"].Mode);
            Assert.Equal(rw_______, entries["access-key"].Mode);
            Assert.Equal(rw_r__r__, entries["config.json"].Mode);
            Assert.Equal(rw_r__r__, entries[PackageName].Mode);
            Assert.Equal(rw_r__r__, entries["server-ca.pem"].Mode);

            Assert.All(entries.Values, e => Assert.Equal(TarEntryType.RegularFile, e.Type));
            Assert.All(entries.Values, e => Assert.Equal(0, e.Uid));
            Assert.All(entries.Values, e => Assert.Equal(0, e.Gid));
        }

        [Fact]
        public void TarGz_KeepsEverythingInOneTopLevelFolder()
        {
            var names = new List<string>();
            using (var gzip = new GZipStream(new MemoryStream(LinuxProbeInstallerBundle.BuildTarGz(Folder, PackageName, _package, _options)), CompressionMode.Decompress))
            using (var reader = new TarReader(gzip))
                while (reader.GetNextEntry() is { } entry)
                    names.Add(entry.Name);

            Assert.Equal(Folder + "/", names[0]);
            Assert.All(names, n => Assert.StartsWith(Folder + "/", n));
            Assert.Equal(Folder, LinuxProbeInstallerBundle.BundleFolderName("demo"));
        }

        [Fact]
        public void Scripts_UseLfLineEndingsAndStrictMode()
        {
            foreach (var script in new[] { LinuxProbeInstallerBundle.BuildInstallScript(), LinuxProbeInstallerBundle.BuildUninstallScript() })
            {
                Assert.DoesNotContain("\r", script);
                Assert.StartsWith("#!/usr/bin/env bash\n", script);
                Assert.Contains("\nset -euo pipefail\n", script);
                Assert.Contains("\"$(id -u)\" -ne 0", script);
            }
        }

        [Fact]
        public void InstallScript_InstallsPackageKeyCaAndEnablesUnit()
        {
            var script = LinuxProbeInstallerBundle.BuildInstallScript();

            Assert.Contains("apt-get install -y", script);
            Assert.Contains("./hsm-linux-probe_*.deb", script);
            Assert.Contains("install -m 0400 -o root -g root access-key \"$CONFIG_DIR/access-key\"", script);
            Assert.Contains("--force-config", script);
            Assert.Contains("/usr/local/share/ca-certificates/hsm-server.crt", script);
            Assert.Contains("update-ca-certificates", script);
            Assert.Contains("systemctl enable --now \"$UNIT\"", script);
            Assert.Contains("systemctl status --no-pager \"$UNIT\"", script);
            Assert.Contains("shred -u access-key", script);
            Assert.Contains("apt-get update", script);
            Assert.Contains("\"${packages[0]}\" ca-certificates", script); // unconditionally: the system store is always the trust source
            Assert.Contains("still contains the access key", script);

            // The extracted key is cleaned up on every exit once it is installed, not only on success.
            // Armed before the key is copied, so even a failing copy cleans up.
            var trap = script.IndexOf("trap '", System.StringComparison.Ordinal);
            Assert.True(trap > 0);
            Assert.True(trap < script.IndexOf("install -m 0400", System.StringComparison.Ordinal));

            // The bundle's config is installed as is: no host name is written into it any more.
            Assert.DoesNotContain("computerName", script);
            Assert.DoesNotContain("hostname", script);
            // The layout has no host node, so the rule that keeps two hosts apart is said out loud.
            Assert.Contains("one product per host", script);
            Assert.Contains("install -m 0644 -o root -g root config.json \"$CONFIG_DIR/config.json\"", script);

            // The key is only moved as a file: never printed or read into a variable.
            Assert.DoesNotContain("cat access-key", script);
            Assert.DoesNotContain("$(< access-key", script);
        }

        // #2117: the release signature travels with the package, under its name with .sig, with the
        // release key install.sh checks it against — and neither is there without a signature.
        [Fact]
        public void TarGz_CarriesSignatureAndKey_OnlyWhenGiven()
        {
            var signature = new byte[384];
            new System.Random(2117).NextBytes(signature);

            var without = Read(LinuxProbeInstallerBundle.BuildTarGz(Folder, PackageName, _package, _options));
            var with = Read(LinuxProbeInstallerBundle.BuildTarGz(Folder, PackageName, _package, _options, signature));

            Assert.False(without.ContainsKey(PackageName + ReleaseSignature.Extension));
            Assert.False(without.ContainsKey(LinuxProbeInstallerBundle.ReleaseKeyFileName));

            Assert.Equal(signature, with[PackageName + ReleaseSignature.Extension].Content);
            Assert.Equal(ReleaseSignature.PublicKeyPem, Encoding.ASCII.GetString(with[LinuxProbeInstallerBundle.ReleaseKeyFileName].Content));
            Assert.All(new[] { PackageName + ReleaseSignature.Extension, LinuxProbeInstallerBundle.ReleaseKeyFileName },
                name => Assert.Equal(LinuxProbeInstallerBundle.DataMode, with[name].Mode));
        }

        // #2117: the signature is checked before anything on the host is changed — before the first
        // directory is made, before the first package is asked for — and every refusal exits with 1.
        [Fact]
        public void InstallScript_ChecksTheSignatureBeforeAnythingIsChanged()
        {
            var script = LinuxProbeInstallerBundle.BuildInstallScript();

            var checkAt = script.IndexOf("openssl dgst -sha256 -verify " + LinuxProbeInstallerBundle.ReleaseKeyFileName + " -signature \"${packages[0]}\".sig \"${packages[0]}\"", System.StringComparison.Ordinal);
            Assert.True(checkAt >= 0, "install.sh must check the package's signature against the key next to it");
            foreach (var firstChange in new[] { "install -d -m 0755 -o root -g root \"$CONFIG_DIR\"", "apt-get update", "apt-get install -y -o Dpkg::Options::=--force-confdef" })
                Assert.True(script.IndexOf(firstChange, System.StringComparison.Ordinal) > checkAt, firstChange + " must come after the check");

            Assert.Contains("if [ \"${" + LinuxProbeInstallerBundle.AllowUnsignedVariable + ":-}\" = \"1\" ]; then", script);
            Assert.Contains("elif ! command -v openssl >/dev/null 2>&1; then", script);

            // Three refusals in the check — no openssl, no signature, a bad one — each an exit, and
            // nothing else in it ends the script.
            var blockAt = script.IndexOf("# The release signature (#2117):", System.StringComparison.Ordinal);
            var block = script.Substring(blockAt, script.IndexOf("install -d -m 0755", blockAt, System.StringComparison.Ordinal) - blockAt);
            Assert.Equal(3, System.Text.RegularExpressions.Regex.Matches(block, @"\bexit 1\b").Count);
        }

        [Fact]
        public void UninstallScript_PurgesPackageAndRemovesKeyConfigAndCa()
        {
            var script = LinuxProbeInstallerBundle.BuildUninstallScript();

            Assert.Contains("systemctl disable --now \"$UNIT\"", script);
            Assert.Contains("apt-get purge -y \"$PACKAGE\"", script);
            Assert.Contains("shred -u \"$CONFIG_DIR/access-key\" 2>/dev/null || rm -f \"$CONFIG_DIR/access-key\"", script);
            Assert.Contains("\"$CONFIG_DIR/config.json\"", script);
            Assert.Contains("rm -f \"$CA_TARGET\"", script);
            Assert.DoesNotContain("--fresh", script); // would wipe unrelated hand-made links in /etc/ssl/certs
            Assert.DoesNotContain("curl", script); // never talks to the HSM server
        }

        [Fact]
        public void BundleFileName_FollowsTheProductName()
        {
            Assert.Equal("hsm-linux-probe-demo.tar.gz", LinuxProbeInstallerBundle.BundleFileName("demo"));
        }

        [Theory]
        [InlineData("Prod (EU);poweroff", "Prod_EU_poweroff")]
        [InlineData("a && rm -rf *", "a_rm_-rf")]
        [InlineData("Demo server", "Demo_server")]
        [InlineData("--help", "help")]
        [InlineData("..", "product")]
        [InlineData("#;&*()", "product")]
        [InlineData("", "product")]
        [InlineData(null, "product")]
        [InlineData("v1.2_rc-3", "v1.2_rc-3")]
        public void BundleFolderName_IsShellSafe(string productName, string expectedSuffix)
        {
            var folder = LinuxProbeInstallerBundle.BundleFolderName(productName);

            Assert.Equal("hsm-linux-probe-" + expectedSuffix, folder);
            Assert.Matches("^[A-Za-z0-9._-]+$", folder);
        }


        private sealed record Entry(byte[] Content, UnixFileMode Mode, TarEntryType Type, int Uid, int Gid);

        private static Dictionary<string, Entry> Read(byte[] tarGz)
        {
            var result = new Dictionary<string, Entry>();

            using var memory = new MemoryStream(tarGz);
            using var gzip = new GZipStream(memory, CompressionMode.Decompress);
            using var reader = new TarReader(gzip);

            while (reader.GetNextEntry(copyData: true) is { } entry)
            {
                // Entries sit under one top-level folder; key them by their name inside it.
                Assert.StartsWith(Folder + "/", entry.Name);
                if (entry.EntryType == TarEntryType.Directory)
                    continue;

                using var content = new MemoryStream();
                entry.DataStream?.CopyTo(content);
                result.Add(entry.Name[(Folder.Length + 1)..], new Entry(content.ToArray(), entry.Mode, entry.EntryType, entry.Uid, entry.Gid));
            }

            return result;
        }
    }
}
