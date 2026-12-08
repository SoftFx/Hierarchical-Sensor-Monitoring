using System;
using System.Collections.Generic;
using System.Formats.Tar;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace HSMServer.Model.Agent
{
    /// <summary>
    /// Parameters baked into one per-product Linux probe bundle. <see cref="AccessKey"/> goes into its
    /// own <c>access-key</c> file, never into config.json. <see cref="ServerCaPem"/> is the server's
    /// public certificate, or null to leave <c>server-ca.pem</c> out of the bundle. <see cref="EnableTopCpu"/>
    /// adds the agent's <c>topCpu</c> block, as <see cref="AgentBundleOptions.EnableTopCpu"/> does (#1479).
    /// </summary>
    public sealed record LinuxProbeBundleOptions(string ServerAddress, int Port, string AccessKey, string ServerCaPem = null, bool EnableTopCpu = false);

    /// <summary>
    /// Builds the downloadable HSM Linux probe bundle (#1424, initiative linux-docker-probe §4.6): a
    /// .tar.gz of the byte-identical released .deb + a generated config.json (server address, no key) +
    /// the product key in its own file + optionally the server's public leaf certificate + install/uninstall
    /// scripts. The Linux sibling of <see cref="AgentInstallerBundle"/>; pure and side-effect-free so it
    /// is unit-tested without a web host.
    /// The release signature (#2117, ADR-0028) travels with the package: <c>&lt;package&gt;.deb.sig</c> as it
    /// is staged, the release key, and an install.sh that changes nothing on the host before it checked
    /// the signature. The script and the key come from the server like the rest of the archive, so they
    /// stand between a replaced package and an untouched server; against a server taken over stands the
    /// operator's check with the repository's <c>keys/verify-release.sh</c>.
    /// </summary>
    public static class LinuxProbeInstallerBundle
    {
        public const string PackagePrefix = "hsm-linux-probe_";
        public const string PackageExtension = ".deb";

        /// <summary>
        /// The release key of keys/, carried next to the package for install.sh to check its
        /// signature against (#2117).
        /// </summary>
        public const string ReleaseKeyFileName = ReleaseSignature.ReleaseKeyFileName;

        /// <summary>
        /// Set to 1, install.sh installs without checking the signature: for a package built from
        /// source, which no release lane signed. The script says that it skips the check.
        /// </summary>
        public const string AllowUnsignedVariable = "HSM_PROBE_ALLOW_UNSIGNED";

        public const string ConfigName = "config.json";
        public const string KeyName = "access-key";
        public const string ServerCaName = "server-ca.pem";
        public const string InstallScript = "install.sh";
        public const string UninstallScript = "uninstall.sh";

        /// <summary>Directory under wwwroot the server build stages the pinned probe .deb into.</summary>
        public const string StagingFolder = "probe";

        /// <summary>The unit's drop-in directory, and the drop-in the top-CPU switch writes there (#1479).</summary>
        public const string DropInDirectory = "/etc/systemd/system/hsm-linux-probe.service.d";
        public const string TopCpuDropIn = DropInDirectory + "/top-cpu.conf";

        /// <summary>
        /// The root helper of top disk I/O (#1547), shipped disabled in the package: install.sh enables it
        /// when the host config enables <c>topDiskIo</c> and disables it otherwise.
        /// </summary>
        public const string TopDiskIoUnit = "hsm-linux-probe-io.service";

        /// <summary>
        /// The helper's runtime directory: kept across its stops (<c>RuntimeDirectoryPreserve=yes</c>) and
        /// holding every process's pid, name and I/O counters, so install.sh ("off") and uninstall.sh remove it.
        /// </summary>
        public const string TopDiskIoRuntimeDirectory = "/run/hsm-linux-probe-io";

        // A JSON string with any characters, escaped quotes included (#1515): a brace inside one
        // (an exclude pattern, say) is text, not structure. Inside a POSIX bracket expression the
        // backslash is literal, so [^"\\] is "neither a quote nor a backslash", as in .NET.
        private const string StringPattern = "\"([^\"\\\\]|\\\\.)*\"";

        // One token of an object's own text: a string, or any character but a brace or a quote.
        private const string TextPattern = "[^{}\"]|" + StringPattern;

        // A balanced JSON object up to three levels deep (POSIX ERE has no recursion): the values
        // that may precede a TOP-LEVEL "topCpu" key. The probe config nests three levels at most
        // (probe -> docker -> ...); a deeper one fails the match, which counts as "off".
        private const string FlatObjectPattern = "\\{(" + TextPattern + ")*\\}";
        private const string TwoLevelObjectPattern = "\\{(" + TextPattern + "|" + FlatObjectPattern + ")*\\}";
        private const string ThreeLevelObjectPattern = "\\{(" + TextPattern + "|" + TwoLevelObjectPattern + ")*\\}";

        /// <summary>
        /// The POSIX extended regular expression install.sh applies to the installed config with its
        /// newlines removed to decide whether top CPU is on: an enabled <c>topCpu</c> block at the TOP
        /// level, the only one the probe reads (<c>Config::top_cpu</c>). Everything before the key must
        /// be the root object's own text, whole strings or balanced nested objects, so a block nested
        /// one level too deep (<c>"probe": { "topCpu": { "enabled": true } }</c>) does not match
        /// (#1507), a brace inside a string value does not unbalance the match, and a key spelled
        /// inside a string is not a key (#1515); the block itself holds no nested object. One source
        /// of truth: the tests apply it to what <see cref="BuildConfigJson"/> emits. Contains no single
        /// quote (it is embedded in '...').
        /// </summary>
        public const string TopCpuEnabledPattern = TopLevelKeyPattern + "\"topCpu\"" + EnabledBlockPattern;

        /// <summary>
        /// The same check as <see cref="TopCpuEnabledPattern"/> for the top-level <c>topDiskIo</c> block
        /// (#1547), the only one the probe and its helper read (<c>Config::top_disk_io</c>): install.sh
        /// enables <see cref="TopDiskIoUnit"/> only when it matches.
        /// </summary>
        public const string TopDiskIoEnabledPattern = TopLevelKeyPattern + "\"topDiskIo\"" + EnabledBlockPattern;

        // The root object's own text up to a top-level key: whole strings or balanced nested objects.
        private const string TopLevelKeyPattern = "^[[:space:]]*\\{(" + TextPattern + "|" + ThreeLevelObjectPattern + ")*";

        // A key's value: a flat object holding "enabled": true.
        private const string EnabledBlockPattern = "[[:space:]]*:[[:space:]]*\\{(" + TextPattern + ")*\"enabled\"[[:space:]]*:[[:space:]]*true";

        /// <summary>Where the systemd unit's LoadCredential= exposes the key to the probe (§4.3).</summary>
        public const string AccessKeyCredentialPath = "/run/credentials/hsm-linux-probe.service/access-key";

        public const string NotStagedMessage =
            "The Linux probe package is not available on this server yet. The server build stages it from the probe-v* release pinned in probe-release.txt into wwwroot/probe/.";

        public const UnixFileMode ScriptMode =
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
            UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
            UnixFileMode.OtherRead | UnixFileMode.OtherExecute;

        public const UnixFileMode DataMode =
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead;

        // The key is a bearer credential: owner-only even before install.sh moves it into place.
        public const UnixFileMode KeyMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;

        private static readonly JsonSerializerOptions _jsonOptions = new() { WriteIndented = true };


        /// <summary>
        /// The one top-level directory every entry sits in, so extracting never scatters files, a key
        /// included, into the current directory or mixes two products' bundles.
        /// </summary>
        public static string BundleFolderName(string productName) => $"hsm-linux-probe-{ShellSafeName(productName)}";

        /// <summary>Download file name for a product.</summary>
        public static string BundleFileName(string productName) => BundleFolderName(productName) + ".tar.gz";

        /// <summary>
        /// The product name as it may appear in the folder the operator types into a root shell
        /// (<c>sudo ./hsm-linux-probe-&lt;product&gt;/install.sh</c>). Product names allow ; &amp; * ( ) #,
        /// so everything outside [A-Za-z0-9._-] becomes '_', runs collapse, leading '.'/'-' go (no hidden
        /// folder, no option-like token), and an empty result falls back to "product".
        /// </summary>
        public static string ShellSafeName(string productName)
        {
            var builder = new StringBuilder();
            foreach (var c in (productName ?? string.Empty).Trim())
            {
                var safe = (c is >= 'a' and <= 'z') || (c is >= 'A' and <= 'Z') || (c is >= '0' and <= '9') || c is '.' or '_' or '-';
                var next = safe ? c : '_';
                if (next == '_' && builder.Length > 0 && builder[^1] == '_')
                    continue;
                builder.Append(next);
            }

            var name = builder.ToString().TrimStart('.', '-', '_').TrimEnd('_');
            return name.Length == 0 ? "product" : name;
        }

        /// <summary>
        /// Picks the staged package among the file names in wwwroot/probe/. Staging clears the folder
        /// first, so exactly one <c>hsm-linux-probe_*.deb</c> is expected; none or several (an
        /// ambiguous, half-cleaned folder) return null, which the endpoint reports as not staged.
        /// </summary>
        public static string SelectStagedPackage(IEnumerable<string> fileNames)
        {
            var packages = fileNames
                .Select(Path.GetFileName)
                .Where(n => n.StartsWith(PackagePrefix, StringComparison.Ordinal) && n.EndsWith(PackageExtension, StringComparison.Ordinal))
                .ToList();

            return packages.Count == 1 ? packages[0] : null;
        }

        /// <summary>
        /// The probe version a staged package name carries (<c>hsm-linux-probe_&lt;ver&gt;_&lt;arch&gt;.deb</c>,
        /// the name staging enforces, #1418), or null when the name does not have that shape.
        /// </summary>
        public static string PackageVersion(string packageFileName)
        {
            var name = Path.GetFileName(packageFileName ?? string.Empty);
            if (!name.StartsWith(PackagePrefix, StringComparison.Ordinal) || !name.EndsWith(PackageExtension, StringComparison.Ordinal))
                return null;

            var parts = name[PackagePrefix.Length..^PackageExtension.Length].Split('_');
            return parts.Length == 2 && parts[0].Length > 0 && parts[1].Length > 0 ? parts[0] : null;
        }

        /// <summary>
        /// Returns why the resolved address cannot be baked into a probe config, or null when it can.
        /// The probe refuses plaintext (its config parser rejects http://), so a bundle pointing at an
        /// http:// address would install and then never connect.
        /// </summary>
        public static string ValidateServerAddress(string address)
        {
            if (address is not null && address.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                return null;

            return $"The Linux probe only connects over HTTPS, but this server's agent connection address is '{address}'. " +
                   "Set Configuration > Agent > Agent connection URL to the https:// address clients reach the Sensor API at.";
        }

        /// <summary>
        /// The generated config.json in the probe schema. It references the key by path only, and
        /// spells out the layout — no computer node and the module node <c>.probe</c> (#1493, #1496)
        /// — rather than relying on the probe's defaults, which differ before 0.6.1 (#1495).
        /// </summary>
        public static string BuildConfigJson(LinuxProbeBundleOptions options)
        {
            var config = new
            {
                hsm = new
                {
                    address = options.ServerAddress,
                    port = options.Port,
                    accessKeyFile = AccessKeyCredentialPath,
                    computerName = "",
                    module = ".probe",
                },
            };

            var json = JsonSerializer.SerializeToNode(config).AsObject();

            // "Report top processes by CPU" (Configuration → Agent): the same block the agent bundle
            // writes, at the same top level of the probe's config (#1479).
            if (options.EnableTopCpu)
                json["topCpu"] = JsonSerializer.SerializeToNode(AgentInstallerBundle.TopCpuBlock);

            return json.ToJsonString(_jsonOptions) + "\n";
        }

        /// <summary>
        /// The installer. Runs as root, installs the package, places config + key + CA, enables the unit.
        /// The key is only ever handled as a file: never echoed, never an argument. With
        /// <paramref name="enableTopCpu"/> it also writes the <see cref="TopCpuDropIn"/> drop-in.
        /// Before anything is changed on the host, the release signature of the package is checked
        /// (#2117); without a valid one the script exits with 1.
        /// </summary>
        public static string BuildInstallScript(bool enableTopCpu = false)
        {
            return Join(
                "#!/usr/bin/env bash",
                "# HSM Linux probe: install this preconfigured bundle.",
                "#   tar xzf hsm-linux-probe-<product>.tar.gz && sudo ./hsm-linux-probe-<product>/install.sh",
                "# Re-running it upgrades the package and keeps an existing /etc/hsm-linux-probe/config.json;",
                "# pass --force-config to replace that config with the one in this bundle.",
                "# One product per host: the probe reports at the product root, so a second host with the",
                "# same product's bundle would write into the same sensors.",
                "# The package's release signature (#2117) is checked first: nothing is changed on this",
                "# host before it is. " + AllowUnsignedVariable + "=1 skips the check, for a package built",
                "# from source.",
                "set -euo pipefail",
                "",
                "UNIT=hsm-linux-probe",
                "CONFIG_DIR=/etc/hsm-linux-probe",
                "CA_TARGET=/usr/local/share/ca-certificates/hsm-server.crt",
                "",
                "force_config=0",
                "for arg in \"$@\"; do",
                "  case \"$arg\" in",
                "    --force-config) force_config=1 ;;",
                "    -h|--help) echo \"Usage: sudo ./install.sh [--force-config]\"; exit 0 ;;",
                "    *) echo \"Unknown option: $arg (usage: sudo ./install.sh [--force-config])\" >&2; exit 2 ;;",
                "  esac",
                "done",
                "",
                "if [ \"$(id -u)\" -ne 0 ]; then",
                "  echo \"ERROR: run this script as root: sudo ./install.sh\" >&2",
                "  exit 1",
                "fi",
                "",
                "cd -- \"$(dirname -- \"${BASH_SOURCE[0]}\")\"",
                "",
                "shopt -s nullglob",
                "packages=(./" + PackagePrefix + "*" + PackageExtension + ")",
                "shopt -u nullglob",
                "if [ \"${#packages[@]}\" -ne 1 ]; then",
                "  echo \"ERROR: expected exactly one " + PackagePrefix + "*" + PackageExtension + " next to this script.\" >&2",
                "  exit 1",
                "fi",
                "if [ ! -f " + ConfigName + " ]; then",
                "  echo \"ERROR: " + ConfigName + " not found next to this script.\" >&2",
                "  exit 1",
                "fi",
                "if [ ! -f " + KeyName + " ] && [ ! -f \"$CONFIG_DIR/" + KeyName + "\" ]; then",
                "  echo \"ERROR: " + KeyName + " not found next to this script and no key is installed yet.\" >&2",
                "  exit 1",
                "fi",
                "",
                "# The release signature (#2117): the package is not installed, and nothing is changed on",
                "# this host, before its signature is checked against the key next to this script. Both",
                "# come from where this bundle came from; a copy of keys/verify-release.sh and the key",
                "# from the repository is what to trust.",
                "if [ \"${" + AllowUnsignedVariable + ":-}\" = \"1\" ]; then",
                "  echo \"WARNING: " + AllowUnsignedVariable + " is set: the release signature of ${packages[0]} is NOT checked.\" >&2",
                "elif ! command -v openssl >/dev/null 2>&1; then",
                "  echo \"ERROR: openssl is not installed, and it is what checks the release signature of ${packages[0]}.\" >&2",
                "  echo \"       Install it (apt-get install -y openssl) and run this script again. Nothing was changed.\" >&2",
                "  exit 1",
                "elif [ ! -f \"${packages[0]}\".sig ] || [ ! -f " + ReleaseKeyFileName + " ]; then",
                "  echo \"ERROR: this bundle carries no release signature of ${packages[0]}: its .sig and \" >&2",
                "  echo \"       " + ReleaseKeyFileName + " are expected next to this script. Nothing is installed from it.\" >&2",
                "  echo \"       For a package built from source, set " + AllowUnsignedVariable + "=1 and run this script again.\" >&2",
                "  exit 1",
                "elif ! openssl dgst -sha256 -verify " + ReleaseKeyFileName + " -signature \"${packages[0]}\".sig \"${packages[0]}\" >/dev/null 2>&1; then",
                "  echo \"ERROR: ${packages[0]} carries no valid release signature for the key " + ReleaseKeyFileName + ": it is\" >&2",
                "  echo \"       not what a release published, or it was changed since. Nothing is installed from this folder.\" >&2",
                "  exit 1",
                "else",
                "  echo \"Release signature of ${packages[0]} is valid (key " + ReleaseKeyFileName + ").\"",
                "fi",
                "",
                "install -d -m 0755 -o root -g root \"$CONFIG_DIR\"",
                "",
                "# Config and key go in BEFORE the package, so the unit's first start already finds them.",
                "if [ ! -f \"$CONFIG_DIR/" + ConfigName + "\" ] || [ \"$force_config\" -eq 1 ]; then",
                "  install -m 0644 -o root -g root " + ConfigName + " \"$CONFIG_DIR/" + ConfigName + "\"",
                "  echo \"Config installed to $CONFIG_DIR/" + ConfigName + ".\"",
                "else",
                "  echo \"Keeping the existing $CONFIG_DIR/" + ConfigName + " (pass --force-config to replace it).\"",
                "fi",
                "",
                "if [ -f " + KeyName + " ]; then",
                "  # From here on the installed copy is the only one that should remain, whatever fails later.",
                "  trap 'if [ -f " + KeyName + " ]; then shred -u " + KeyName + " 2>/dev/null || rm -f " + KeyName + "; fi' EXIT",
                "  install -m 0400 -o root -g root " + KeyName + " \"$CONFIG_DIR/" + KeyName + "\"",
                "  echo \"Access key installed to $CONFIG_DIR/" + KeyName + " (root:root 0400).\"",
                "else",
                "  echo \"Keeping the existing access key in $CONFIG_DIR/" + KeyName + ".\"",
                "fi",
                "",
                "export DEBIAN_FRONTEND=noninteractive",
                "# A fresh or stale package index cannot resolve the package's dependencies.",
                "# An unreachable mirror is not fatal on its own: the install below fails loudly if it matters.",
                "apt-get update || echo \"WARNING: apt-get update failed; installing with the current package index.\" >&2",
                "# --force-confold keeps the config placed above instead of the package's placeholder skeleton.",
                "# ca-certificates always: the probe verifies the server against the system trust store, which a",
                "# minimal host lacks, whether or not this bundle ships server-ca.pem (behind a public-CA proxy it does not).",
                "apt-get install -y -o Dpkg::Options::=--force-confdef -o Dpkg::Options::=--force-confold \\",
                "  \"${packages[0]}\" ca-certificates",
                "",
                "if [ -f " + ServerCaName + " ]; then",
                "  install -d -m 0755 -o root -g root \"$(dirname \"$CA_TARGET\")\"",
                "  install -m 0644 -o root -g root " + ServerCaName + " \"$CA_TARGET\"",
                "  update-ca-certificates",
                "  echo \"Server certificate added to the system trust store ($CA_TARGET).\"",
                "  # Exactly this certificate is trusted: when the server's certificate is renewed, download the bundle",
                "  # again and re-run install.sh.",
                "  echo \"It is valid until $(openssl x509 -noout -enddate -in " + ServerCaName + " 2>/dev/null | cut -d= -f2 || echo 'unknown');\"",
                "  echo \"after the server certificate is renewed, download the bundle again and re-run install.sh.\"",
                "fi",
                "",
                TopCpuDropInScript(enableTopCpu),
                "",
                "systemctl daemon-reload",
                "",
                TopDiskIoServiceScript(),
                "",
                "# A failed start is judged by the status check below, which prints the diagnostics.",
                "systemctl enable --now \"$UNIT\" || true",
                "# Also restart an already running probe so a reinstall picks up the new key, config and CA.",
                "systemctl restart \"$UNIT\" || true",
                "",
                "# Give a probe that cannot start (bad config, unreadable key) time to exit before judging.",
                "sleep 3",
                "systemctl status --no-pager \"$UNIT\" || true",
                "if systemctl is-active --quiet \"$UNIT\"; then",
                "  echo \"HSM Linux probe installed and running.\"",
                "  echo \"NOTE: one product per host: its sensors sit at the product root; do not install this product's bundle on a second host.\"",
                "  echo \"NOTE: the downloaded hsm-linux-probe-*.tar.gz still contains the access key; delete it (shred -u <file>).\"",
                "else",
                "  echo \"WARNING: $UNIT is not active; see: journalctl -u $UNIT\" >&2",
                "  exit 1",
                "fi");
        }

        /// <summary>
        /// The uninstaller: stops and purges the probe, removes the key, config and CA it installed.
        /// It never contacts the HSM server, so the sensor history stays where it is.
        /// </summary>
        public static string BuildUninstallScript()
        {
            return Join(
                "#!/usr/bin/env bash",
                "# HSM Linux probe: remove what install.sh set up on this host.",
                "# Sensor history on the HSM server is not touched; delete it from the HSM UI if wanted.",
                "set -euo pipefail",
                "",
                "UNIT=hsm-linux-probe",
                "PACKAGE=hsm-linux-probe",
                "CONFIG_DIR=/etc/hsm-linux-probe",
                "CA_TARGET=/usr/local/share/ca-certificates/hsm-server.crt",
                "",
                "if [ \"$(id -u)\" -ne 0 ]; then",
                "  echo \"ERROR: run this script as root: sudo ./uninstall.sh\" >&2",
                "  exit 1",
                "fi",
                "",
                "systemctl disable --now \"$UNIT\" 2>/dev/null || true",
                "# topDiskIo helper (advanced, opt-in).",
                "systemctl disable --now " + TopDiskIoUnit + " 2>/dev/null || true",
                "rm -rf " + TopDiskIoRuntimeDirectory,
                "",
                "if dpkg -s \"$PACKAGE\" >/dev/null 2>&1; then",
                "  DEBIAN_FRONTEND=noninteractive apt-get purge -y \"$PACKAGE\"",
                "fi",
                "",
                "# The key is a bearer credential: destroy it the way install.sh destroys the extracted copy.",
                "if [ -f \"$CONFIG_DIR/" + KeyName + "\" ]; then",
                "  shred -u \"$CONFIG_DIR/" + KeyName + "\" 2>/dev/null || rm -f \"$CONFIG_DIR/" + KeyName + "\"",
                "fi",
                "rm -f \"$CONFIG_DIR/" + ConfigName + "\" \"$CONFIG_DIR/" + ConfigName + ".dpkg-dist\" \"$CONFIG_DIR/" + ConfigName + ".dpkg-old\"",
                "rmdir \"$CONFIG_DIR\" 2>/dev/null || true",
                "# The top-CPU drop-in install.sh may have written (a package older than 0.7.0 does not remove it).",
                "rm -f \"" + TopCpuDropIn + "\"",
                "rmdir \"" + DropInDirectory + "\" 2>/dev/null || true",
                "",
                "if [ -f \"$CA_TARGET\" ]; then",
                "  rm -f \"$CA_TARGET\"",
                "  update-ca-certificates",
                "fi",
                "",
                "systemctl daemon-reload",
                "echo \"HSM Linux probe uninstalled. Its sensor history on the HSM server is kept.\"");
        }

        /// <summary>
        /// Assembles the .tar.gz in memory under one <paramref name="folderName"/>/ directory: the
        /// unmodified .deb (under its release file name), the generated config, the key file, the
        /// optional CA certificate and both scripts (mode 0755). Fastest compression: the .deb, by far
        /// the largest entry, is already compressed.
        /// With <paramref name="signature"/> (#2117), the release signature as it is staged, under
        /// <c>&lt;package&gt;.sig</c>, and the release key install.sh checks it against.
        /// </summary>
        public static byte[] BuildTarGz(string folderName, string packageFileName, byte[] package, LinuxProbeBundleOptions options, byte[] signature = null)
        {
            var modified = DateTimeOffset.UtcNow;
            var prefix = folderName + "/";

            using var memory = new MemoryStream();
            using (var gzip = new GZipStream(memory, CompressionLevel.Fastest, leaveOpen: true))
            using (var tar = new TarWriter(gzip, TarEntryFormat.Ustar, leaveOpen: true))
            {
                AddEntry(tar, TarEntryType.Directory, prefix, null, ScriptMode, modified);
                AddEntry(tar, TarEntryType.RegularFile, prefix + packageFileName, package, DataMode, modified);

                if (signature is not null)
                {
                    AddEntry(tar, TarEntryType.RegularFile, prefix + packageFileName + ReleaseSignature.Extension, signature, DataMode, modified);
                    AddEntry(tar, TarEntryType.RegularFile, prefix + ReleaseKeyFileName, Encoding.ASCII.GetBytes(ReleaseSignature.PublicKeyPem), DataMode, modified);
                }

                AddEntry(tar, TarEntryType.RegularFile, prefix + ConfigName, Encoding.UTF8.GetBytes(BuildConfigJson(options)), DataMode, modified);
                AddEntry(tar, TarEntryType.RegularFile, prefix + KeyName, Encoding.ASCII.GetBytes(options.AccessKey + "\n"), KeyMode, modified);

                if (!string.IsNullOrEmpty(options.ServerCaPem))
                    AddEntry(tar, TarEntryType.RegularFile, prefix + ServerCaName, Encoding.ASCII.GetBytes(options.ServerCaPem), DataMode, modified);

                AddEntry(tar, TarEntryType.RegularFile, prefix + InstallScript, Encoding.UTF8.GetBytes(BuildInstallScript(options.EnableTopCpu)), ScriptMode, modified);
                AddEntry(tar, TarEntryType.RegularFile, prefix + UninstallScript, Encoding.UTF8.GetBytes(BuildUninstallScript()), ScriptMode, modified);
            }

            return memory.ToArray();
        }

        private static void AddEntry(TarWriter tar, TarEntryType type, string name, byte[] content, UnixFileMode mode, DateTimeOffset modified)
        {
            using var data = content is null ? null : new MemoryStream(content, writable: false);

            var entry = new UstarTarEntry(type, name)
            {
                Mode = mode,
                ModificationTime = modified,
                Uid = 0,
                Gid = 0,
                UserName = "root",
                GroupName = "root",
            };

            // A directory entry carries no data and rejects even a null stream.
            if (data is not null)
                entry.DataStream = data;

            tar.WriteEntry(entry);
        }

        /// <summary>
        /// The install.sh step for top CPU processes (#1479). The unit mounts /proc with
        /// <c>ProtectProc=invisible</c>, which hides every process but the probe's own, and the top-CPU
        /// sensors read <c>/proc/&lt;pid&gt;/stat</c> of all of them — so the step lifts that one setting for
        /// this unit with a drop-in. <b>The drop-in follows the config actually installed on the host</b>
        /// (the bundle's, or the existing one the script kept), not the bundle's switch: an enabled
        /// <c>topCpu</c> block there writes it, anything else removes it — so a kept config also wins over
        /// a bundle with the switch off. A bundle with the switch on whose config was not installed (kept,
        /// no <c>--force-config</c>) and does not enable top-CPU prints a WARNING naming the way out.
        /// The check is plain POSIX tools over the config with its newlines removed (the block holds no
        /// nested object); a config it cannot read or recognise counts as "off" — the safe side.
        /// uninstall.sh and the package's postrm remove the drop-in too.
        /// </summary>
        private static string TopCpuDropInScript(bool enableTopCpu)
        {
            var lines = new List<string>
            {
                "# Top CPU processes (#1479): the drop-in follows the config installed above, not the bundle alone.",
                "# An enabled topCpu block lets the probe see every process in /proc; anything else keeps the unit's",
                "# ProtectProc=invisible.",
                "TOP_CPU_DROPIN=\"" + TopCpuDropIn + "\"",
                "top_cpu_on=0",
                "# grep reads all of its input (no -q): under pipefail an early exit would SIGPIPE tr and turn a",
                "# match into \"off\".",
                "if tr -d '\\r\\n' 2>/dev/null < \"$CONFIG_DIR/" + ConfigName + "\" \\",
                "  | grep -E '" + TopCpuEnabledPattern + "' >/dev/null; then",
                "  top_cpu_on=1",
                "fi",
                "if [ \"$top_cpu_on\" -eq 1 ]; then",
                "  install -d -m 0755 -o root -g root \"$(dirname \"$TOP_CPU_DROPIN\")\"",
                "  cat > \"$TOP_CPU_DROPIN\" <<'EOF'",
                "# Written by the HSM Linux probe bundle's install.sh: /etc/hsm-linux-probe/config.json enables topCpu.",
                "# The unit's ProtectProc=invisible hides every process but the probe's own from /proc, and the",
                "# top-CPU sensors read /proc/<pid>/stat of every process. Delete this file, then",
                "# systemctl daemon-reload && systemctl restart hsm-linux-probe, to hide them again.",
                "[Service]",
                "ProtectProc=default",
                "EOF",
                "  chmod 0644 \"$TOP_CPU_DROPIN\"",
                "  echo \"Top CPU processes: on in $CONFIG_DIR/" + ConfigName + "; the probe may read every process's /proc entry ($TOP_CPU_DROPIN).\"",
                "else",
                "  if [ -f \"$TOP_CPU_DROPIN\" ]; then",
                "    rm -f \"$TOP_CPU_DROPIN\"",
                "    rmdir \"$(dirname \"$TOP_CPU_DROPIN\")\" 2>/dev/null || true",
                "    echo \"Top CPU processes: off in $CONFIG_DIR/" + ConfigName + "; removed $TOP_CPU_DROPIN (ProtectProc=invisible again).\"",
                "  fi",
            };

            if (enableTopCpu)
            {
                lines.AddRange(new[]
                {
                    "  # This bundle enables top CPU, so its config does; this is reached only when the existing one was kept.",
                    "  echo \"WARNING: this bundle enables top CPU processes, but the existing $CONFIG_DIR/" + ConfigName + " was kept and does not.\" >&2",
                    "  echo \"WARNING: top CPU processes stay off until you re-run: sudo ./install.sh --force-config\" >&2",
                    "  echo \"WARNING: (or enable the topCpu block by hand and add the drop-in: RUNBOOK.md, 'Top CPU processes').\" >&2",
                });
            }

            lines.Add("fi");
            return string.Join("\n", lines);
        }

        /// <summary>
        /// The install.sh step for top disk I/O processes (#1547), run after <c>daemon-reload</c> so the
        /// package's units are known. Reading another user's <c>/proc/&lt;pid&gt;/io</c> needs
        /// <c>CAP_DAC_READ_SEARCH</c> and <c>CAP_SYS_PTRACE</c>, which would let their holder read the whole
        /// host filesystem through <c>/proc/&lt;pid&gt;/root</c>; so the probe holds neither and the package
        /// ships a separate root helper, <see cref="TopDiskIoUnit"/> (disabled), that reads only
        /// <c>/proc/&lt;pid&gt;/{stat,io}</c>, each thread's <c>task/&lt;tid&gt;/io</c> and, for a 15-byte name, the
        /// <c>exe</c> link (#1572, #1573), and writes one snapshot the probe reads. <b>When the config
        /// installed on the host enables the top-level <c>topDiskIo</c> block</b>
        /// (<see cref="TopDiskIoEnabledPattern"/>) the step enables and (re)starts the helper, so it picks up
        /// the config; otherwise it stops and disables it (one neutral line, only when it was enabled or
        /// running — an operator who enabled it by hand must see that) and deletes its preserved snapshot.
        /// The feature is opt-in and not advertised, so on a host that never enabled it the step prints
        /// nothing but a WARNING when the block is on and the unit is missing (a package older than 0.9.0). The bundle never enables <c>topDiskIo</c>
        /// itself (there is no server switch): an operator enables it in the host config and re-runs
        /// install.sh (RUNBOOK "Advanced"). A config it cannot read or recognise counts as "off" — the safe
        /// side. uninstall.sh and the package's prerm disable it too.
        /// </summary>
        private static string TopDiskIoServiceScript()
        {
            return string.Join("\n",
                "# topDiskIo (advanced, opt-in): start/stop the root helper according to the host config.",
                "IO_UNIT=" + TopDiskIoUnit,
                "if tr -d '\\r\\n' 2>/dev/null < \"$CONFIG_DIR/" + ConfigName + "\" \\",
                "  | grep -E '" + TopDiskIoEnabledPattern + "' >/dev/null; then",
                "  if ! { systemctl enable \"$IO_UNIT\" >/dev/null 2>&1 && systemctl restart \"$IO_UNIT\"; }; then",
                "    echo \"WARNING: topDiskIo is on in $CONFIG_DIR/" + ConfigName + ", but $IO_UNIT could not be enabled and started (a package older than 0.9.0?); see: journalctl -u $IO_UNIT\" >&2",
                "  fi",
                "else",
                "  if systemctl is-enabled --quiet \"$IO_UNIT\" 2>/dev/null || systemctl is-active --quiet \"$IO_UNIT\" 2>/dev/null; then",
                "    systemctl disable --now \"$IO_UNIT\" >/dev/null 2>&1 || true",
                "    echo \"Stopped and disabled $IO_UNIT (not enabled in $CONFIG_DIR/" + ConfigName + ").\"",
                "  fi",
                "  rm -rf " + TopDiskIoRuntimeDirectory,
                "fi");
        }

        // Shell scripts need LF line endings, whatever the server OS is.
        private static string Join(params string[] lines) => string.Join("\n", lines) + "\n";
    }
}
