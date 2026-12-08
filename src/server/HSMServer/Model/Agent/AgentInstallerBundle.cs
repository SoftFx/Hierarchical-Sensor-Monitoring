using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.Json;

namespace HSMServer.Model.Agent
{
    /// <summary>
    /// Parameters baked into one per-product agent bundle. <see cref="AccessKey"/> is the product's
    /// access-key GUID (string) the agent sends in the <c>Key</c> header. <see cref="EnableTopCpu"/>
    /// adds a <c>topCpu</c> block so the installed agent also reports the top processes by CPU (#1175).
    /// <see cref="DownloadsPageUrl"/> is the absolute URL of this server's Downloads page, quoted in the
    /// bundle's README.txt (#1559); null leaves only the generic menu hint.
    /// </summary>
    public sealed record AgentBundleOptions(string ServerAddress, int Port, string AccessKey, bool AllowUntrustedCertificate, bool EnableTopCpu = false, string DownloadsPageUrl = null);

    /// <summary>
    /// Builds the downloadable HSM Agent bundle (epic #1167, W7): a zip of the byte-identical signed
    /// <c>hsm-agent.exe</c> + a generated <c>config.json</c> (server address + key) + silent
    /// install/uninstall scripts + a README.txt (#1559). The exe is NEVER modified — all per-product data lives in
    /// <c>config.json</c> (Authenticode invariant). Install is 100% native C++ (the exe self-installs);
    /// no .NET/MSI on the client. Pure + side-effect-free so it is unit-tested without a web host.
    /// The release signature (#2117, ADR-0028) travels with the exe: <c>hsm-agent.exe.sig</c> as it is
    /// staged, the verifier and the release key, and an install script that runs the exe only after it
    /// checked the signature. The script, the verifier and the key come from the server like the rest
    /// of the archive, so they stand between a replaced exe and an untouched server; against a server
    /// taken over stands the operator's check with the repository's copy, which the README asks for.
    /// </summary>
    public static class AgentInstallerBundle
    {
        public const string ExeName = "hsm-agent.exe";
        public const string SignatureName = ExeName + ReleaseSignature.Extension;
        public const string ConfigName = "config.json";
        public const string InstallScript = "install-hsmagent-service.cmd";
        public const string UninstallScript = "uninstall-hsmagent-service.cmd";
        public const string ReadmeName = "README.txt";

        /// <summary>
        /// What the install script checks the signature with: <c>keys/verify-release.ps1</c> and the
        /// release key, both written into the zip under these names.
        /// </summary>
        public const string VerifyScriptName = "verify-release.ps1";
        public const string ReleaseKeyFileName = ReleaseSignature.ReleaseKeyFileName;

        /// <summary>
        /// Set to 1, the install script installs without checking the signature: for an exe built from
        /// source, which no release lane signed. The script says that it skips the check.
        /// </summary>
        public const string AllowUnsignedVariable = "HSM_AGENT_ALLOW_UNSIGNED";

        /// <summary>Directory under wwwroot the server build stages the pinned agent exe + version.txt into.</summary>
        public const string StagingFolder = "agent";
        public const string VersionFileName = "version.txt";

        public const string NotStagedMessage =
            "The agent binary is not available on this server yet. Publish hsm-agent.exe to wwwroot/agent/.";

        private static readonly JsonSerializerOptions _jsonOptions = new() { WriteIndented = true };

        /// <summary>The generated config.json — matches the agent's config schema (only address + key required).</summary>
        public static string BuildConfigJson(AgentBundleOptions options)
        {
            // A Dictionary (not an anonymous type) so the optional topCpu block can be added
            // conditionally; each value's own property names serialize verbatim (camelCase as written).
            var config = new Dictionary<string, object>
            {
                ["server"] = new
                {
                    address = options.ServerAddress,
                    port = options.Port,
                    accessKey = options.AccessKey,
                    allowUntrustedCertificate = options.AllowUntrustedCertificate,
                },
                ["identity"] = new
                {
                    computerName = "auto",
                },
            };

            if (options.EnableTopCpu)
            {
                // Server-side opt-in (Configuration → Agent). Ship the agent's topCpu defaults so the
                // installed service reports the top processes by CPU once a minute.
                config["topCpu"] = TopCpuBlock;
            }

            return JsonSerializer.Serialize(config, _jsonOptions);
        }

        /// <summary>
        /// The <c>topCpu</c> block both bundles write when "Report top processes by CPU" is on: the
        /// Windows agent's and the Linux probe's (#1479) read the same keys. NOTE: these defaults mirror
        /// AgentConfig in the agent (src/agent/include/agent/config.hpp) — keep in sync.
        /// </summary>
        internal static object TopCpuBlock { get; } = new
        {
            enabled = true,
            periodMs = 60000,
            minPercent = 1.0,
            count = 10,
        };

        /// <summary>
        /// Installer script: checks the release signature of the exe (#2117), stops any running service,
        /// copies the exe, restricts the data dir to SYSTEM + Administrators (#1279, before the
        /// key-bearing config lands in it), copies config on first install only (never overwrites a
        /// user-customised config), registers and starts the service. Requires Administrator (prints an
        /// error and pauses if not elevated).
        /// A refusal leaves nothing changed and ends with exit code 1. Each refusal goes through a
        /// label to an `exit /b 1` of its own: `exit /b` inside a parenthesized block that has more
        /// lines after it does not hand its code to the caller, and an orchestrator reads the code.
        /// The verifier's exit code is read as any code but 0, not with `if errorlevel 1`: a verifier
        /// that crashed ends with a negative code, which that form lets through.
        /// </summary>
        public static string BuildInstallScript()
        {
            return Join(
                "@echo off",
                "setlocal",
                ":: HSM Agent — fresh install or reinstall.",
                ":: Requires Administrator: right-click > Run as administrator.",
                "::",
                ":: Expected layout (cmake copies exe here automatically after build):",
                "::   install-hsmagent-service.cmd  <- this file",
                "::   uninstall-hsmagent-service.cmd",
                "::   hsm-agent.exe                 <- built by cmake, gitignored",
                "::   hsm-agent.exe.sig             <- its release signature (#2117)",
                "::   verify-release.ps1, " + ReleaseKeyFileName + "  <- what checks the signature",
                "::   config.json                   <- edit before first install if needed",
                "",
                "net session >nul 2>&1",
                "if %errorlevel% neq 0 (",
                "  echo ERROR: Run this script as Administrator ^(right-click ^> Run as administrator^).",
                "  pause",
                "  exit /b 1",
                ")",
                "",
                "if not exist \"%~dp0" + ExeName + "\" (",
                "  echo ERROR: " + ExeName + " not found next to this script.",
                "  echo Build the project first ^(cmake --build^) — it copies the exe here automatically.",
                "  pause & exit /b 1",
                ")",
                "",
                ":: The release signature (#2117): " + ExeName + " is not run before its signature is checked",
                ":: against the key next to this script. Nothing is installed without a valid one.",
                ":: " + AllowUnsignedVariable + "=1 skips the check, for an exe built from source.",
                "if \"%" + AllowUnsignedVariable + "%\"==\"1\" (",
                "  echo WARNING: " + AllowUnsignedVariable + " is set: the release signature of " + ExeName + " is NOT checked.",
                "  goto signature_ok",
                ")",
                "if not exist \"%~dp0" + SignatureName + "\" goto no_signature",
                ":: Any exit code but 0 refuses: a verifier that crashed ends with a negative one, which \"if errorlevel 1\" lets through.",
                "powershell.exe -NoProfile -ExecutionPolicy Bypass -File \"%~dp0" + VerifyScriptName + "\" -File \"%~dp0" + ExeName + "\" -Signature \"%~dp0" + SignatureName + "\" -PublicKeyPem \"%~dp0" + ReleaseKeyFileName + "\"",
                "if not \"%errorlevel%\"==\"0\" goto bad_signature",
                ":signature_ok",
                "",
                "set \"INSTALL_DIR=%ProgramFiles%\\HSM Agent\"",
                "set \"DATA_DIR=%ProgramData%\\HSM Agent\"",
                "",
                ":: Stop gracefully if already running (handles reinstall/upgrade).",
                "sc query HSMAgent >nul 2>&1",
                "if %errorlevel% equ 0 (",
                "  echo Stopping existing HSMAgent...",
                "  sc stop HSMAgent >nul 2>&1",
                "  timeout /t 3 /nobreak >nul",
                ")",
                "",
                "if not exist \"%INSTALL_DIR%\" mkdir \"%INSTALL_DIR%\"",
                "if not exist \"%DATA_DIR%\"  mkdir \"%DATA_DIR%\"",
                "",
                ":: Refuse a data dir that is a junction / symbolic link (a non-admin can pre-create one under",
                ":: %ProgramData%): icacls and the config copy would otherwise act on whatever it points at.",
                ":: The FOR \"~a\" modifier shows \"l\" for a reparse point; the \"-\" prefix keeps the value non-empty.",
                "for %%A in (\"%DATA_DIR%\") do set \"DATA_DIR_ATTR=-%%~aA\"",
                "if not \"%DATA_DIR_ATTR:l=%\"==\"%DATA_DIR_ATTR%\" (",
                "  echo ERROR: %DATA_DIR% is a junction or symbolic link. Remove it and run this script again.",
                "  pause & exit /b 1",
                ")",
                "",
                ":: config.json holds the product access key (#1279): make the data dir owned by Administrators and",
                ":: SYSTEM + Administrators only, inheritance from %ProgramData% (BUILTIN\\Users read) removed, BEFORE",
                ":: the config is copied in. The service re-applies the same owner + DACL on every start. SIDs, not",
                ":: names (localized Windows): S-1-5-18 = NT AUTHORITY\\SYSTEM, S-1-5-32-544 = BUILTIN\\Administrators.",
                ":: The owner goes first (icacls cannot combine /setowner with /grant): it also takes back a dir that a",
                ":: non-admin pre-created, whose owner would otherwise keep the right to rewrite the DACL.",
                "icacls \"%DATA_DIR%\" /setowner *S-1-5-32-544 >nul",
                "if %errorlevel% neq 0 (",
                "  echo ERROR: could not make Administrators the owner of %DATA_DIR% ^(icacls failed^). Config not installed.",
                "  pause & exit /b 1",
                ")",
                "icacls \"%DATA_DIR%\" /inheritance:r /grant *S-1-5-18:(OI)(CI)F /grant *S-1-5-32-544:(OI)(CI)F >nul",
                "if %errorlevel% neq 0 (",
                "  echo ERROR: could not restrict access to %DATA_DIR% ^(icacls failed^). Config not installed.",
                "  pause & exit /b 1",
                ")",
                "",
                "echo Installing version:",
                "\"%~dp0" + ExeName + "\" --version",
                "echo.",
                "copy /Y \"%~dp0" + ExeName + "\" \"%INSTALL_DIR%\\" + ExeName + "\" >nul",
                "",
                ":: Copy config only on first install — never overwrite a user-customised config.",
                "if exist \"%~dp0" + ConfigName + "\" (",
                "  if not exist \"%DATA_DIR%\\" + ConfigName + "\" (",
                "    copy /Y \"%~dp0" + ConfigName + "\" \"%DATA_DIR%\\" + ConfigName + "\" >nul",
                "    echo Config installed to %DATA_DIR%\\" + ConfigName,
                "  ) else (",
                "    echo Keeping existing config at %DATA_DIR%\\" + ConfigName,
                "  )",
                ")",
                "",
                "\"%INSTALL_DIR%\\" + ExeName + "\" --install",
                "if %errorlevel% neq 0 (",
                "  echo HSM Agent --install failed. & pause & exit /b 1",
                ")",
                "sc start HSMAgent",
                "if %errorlevel% neq 0 (",
                "  echo HSM Agent failed to start. & pause & exit /b 1",
                ")",
                "echo HSM Agent installed and started.",
                "pause",
                "endlocal",
                "exit /b 0",
                "",
                ":no_signature",
                "echo ERROR: " + SignatureName + " is missing next to this script. This archive carries no",
                "echo release signature, and nothing is installed from it.",
                "echo For an exe built from source, set " + AllowUnsignedVariable + "=1 and run this script again.",
                "pause",
                "exit /b 1",
                "",
                ":bad_signature",
                "echo ERROR: " + ExeName + " carries no valid release signature ^(see above^): it is not what a",
                "echo release published, or it was changed since. Install nothing from this folder.",
                "pause",
                "exit /b 1");
        }

        /// <summary>Uninstaller script: deregisters the service and removes the installed exe. Requires Administrator.</summary>
        public static string BuildUninstallScript()
        {
            return Join(
                "@echo off",
                "setlocal",
                "net session >nul 2>&1",
                "if %errorlevel% neq 0 (",
                "  echo ERROR: Run this script as Administrator ^(right-click ^> Run as administrator^).",
                "  pause",
                "  exit /b 1",
                ")",
                "set \"INSTALL_DIR=%ProgramFiles%\\HSM Agent\"",
                "if exist \"%INSTALL_DIR%\\" + ExeName + "\" \"%INSTALL_DIR%\\" + ExeName + "\" --uninstall",
                "if exist \"%INSTALL_DIR%\\" + ExeName + "\" del /Q \"%INSTALL_DIR%\\" + ExeName + "\"",
                "echo HSM Agent uninstalled.",
                "endlocal");
        }

        /// <summary>
        /// README.txt for the bundle (#1559): what each file is, install/uninstall as Administrator, where
        /// the config and logs live, the service name, the admin-only data dir (#1279), how to update, and
        /// that the exe is the same for every product. Plain ASCII with CRLF so Notepad on any Windows
        /// shows it as written. <paramref name="downloadsPageUrl"/> (optional) is quoted as the place to
        /// get fresh bundles. <paramref name="signed"/> says whether the archive carries the release
        /// signature of the exe (#2117): what the install script then checks, and where the copy to trust
        /// it against comes from — or, without one, why the script installs nothing.
        /// </summary>
        public static string BuildReadme(string downloadsPageUrl = null, bool signed = true)
        {
            var lines = new List<string>
            {
                "HSM Agent for Windows",
                "=====================",
                "",
                "The HSM Agent is a Windows service that streams this computer's metrics (CPU, memory,",
                "disks, network) to the HSM server this archive was downloaded from.",
                "",
                "Files",
                "-----",
                ExeName + "                   The agent. Windows starts it as a service; double-clicking",
                "                                it does not install anything (from 0.5.45 it shows a hint,",
                "                                older builds only print one line and exit).",
                ConfigName + "                     This product's settings: the server address and the product",
                "                                access key.",
                InstallScript + "    Installs (or reinstalls) and starts the service.",
                UninstallScript + "  Stops and removes the service.",
                ReadmeName + "                      This file.",
            };

            if (signed)
            {
                lines.AddRange(new[]
                {
                    SignatureName + "          The release signature of " + ExeName + ": what " + InstallScript,
                    "                                checks before the agent is run once.",
                    VerifyScriptName + "        Checks the signature. Windows PowerShell 5.1, nothing else needed.",
                    ReleaseKeyFileName + "       The release key: the public half of the key a release is signed with.",
                });
            }

            lines.AddRange(new[]
            {
                "",
                "Install",
                "-------",
                "1. Extract the whole archive into one folder.",
                "2. Right-click " + InstallScript + " and choose \"Run as administrator\".",
                "   The script checks the release signature of " + ExeName + " (see below), copies " + ExeName + " to",
                "   %ProgramFiles%\\HSM Agent, copies " + ConfigName + " to",
                "   %ProgramData%\\HSM Agent (only when no config is there yet), registers the Windows",
                "   service HSMAgent (automatic start) and starts it.",
                "3. The computer then appears in this product's tree on the HSM server.",
                "",
                "Uninstall",
                "---------",
                "Right-click " + UninstallScript + " and choose \"Run as administrator\".",
                "It stops and removes the HSMAgent service and the installed exe. The data folder",
                "%ProgramData%\\HSM Agent (config and logs) is kept; delete it as Administrator if it is",
                "no longer needed.",
                "",
                "Configuration and logs",
                "----------------------",
                "Service name:  HSMAgent (services.msc, or: sc query HSMAgent)",
                "Config:        %ProgramData%\\HSM Agent\\" + ConfigName,
                "Logs:          %ProgramData%\\HSM Agent\\logs\\hsm-agent.log",
                "               Errors also go to the Windows Application Event Log, source HSMAgent.",
                "",
                ConfigName + " holds the product access key, so the data dir %ProgramData%\\HSM Agent is",
                "restricted to SYSTEM and Administrators (#1279): the install script sets its permissions,",
                "and from agent 0.5.44 on every service start re-applies them. Open it, read the logs or edit",
                "the config as Administrator.",
                "After editing the config, restart the service: sc stop HSMAgent, then sc start HSMAgent.",
                "",
                "For troubleshooting, run the agent in the foreground from an Administrator prompt",
                "(stop the service first; Ctrl-C to quit):",
                "    \"%ProgramFiles%\\HSM Agent\\" + ExeName + "\" --console --config \"%ProgramData%\\HSM Agent\\" + ConfigName + "\"",
                "",
            });

            lines.AddRange(signed ? SignedReadme() : UnsignedReadme());

            lines.AddRange(new[]
            {
                "Updating",
                "--------",
                "The agent never updates itself; an administrator does it, in one of two ways.",
                "- From this server: in an Administrator prompt, run the installed " + ExeName,
                "  with --update: the exe the HSMAgent service is registered with, wherever the",
                "  agent was installed (sc qc HSMAgent prints it). By default that is",
                "    \"%ProgramFiles%\\HSM Agent\\hsm-agent.exe\" --update",
                "  It downloads the version this server offers, stops the service, replaces",
                "  " + ExeName + " and starts the service again; " + ConfigName + " is kept. A copy run from",
                "  anywhere else exits with 1 and names the installed exe. It says so when the",
                "  agent is already up to date.",
                "  --check-update only compares the versions and changes nothing.",
                "  To install an older version than the running one (the server was pointed back at",
                "  it), add --allow-downgrade: down to 0.6.8, and no further.",
                "  --update verifies this server's certificate. If it is not trusted (a self-signed",
                "  one), add --allow-untrusted. From agent 0.6.8 on, --update installs only a",
                "  binary with a valid release signature, whatever else it was given.",
                "- From an archive: download a fresh archive and run " + InstallScript + " as Administrator",
                "  again. It stops the service, replaces " + ExeName + " and starts it again; the existing",
                "  %ProgramData%\\HSM Agent\\" + ConfigName + " is kept as it is. To move an installed agent to",
                "  another product, replace that " + ConfigName + " with the one from the new archive (as",
                "  Administrator), then restart the service.",
                "",
                "One exe for every product",
                "-------------------------",
                ExeName + " is identical in every download, for every product; only " + ConfigName + " differs.",
                "",
                "Downloads",
                "---------",
                "Fresh archives for this or any other product (Windows agent and Linux probe) are on the",
                "Downloads page of the HSM server (main menu > Downloads, administrators only).",
            });

            if (!string.IsNullOrWhiteSpace(downloadsPageUrl))
                lines.Add(downloadsPageUrl);

            return Join(lines.ToArray());
        }

        // The README's section on the release signature of an archive that carries one (#2117): what
        // the install script checks, and that the copy to trust the check against is the repository's,
        // not this server's.
        private static string[] SignedReadme()
        {
            return new[]
            {
                "Release signature",
                "------------------",
                ExeName + " carries a release signature, " + SignatureName + ", made with a key that is in",
                "no HSM server (#2117): a server cannot pass off a program of its own as the agent.",
                InstallScript + " checks the signature before it runs " + ExeName + " once, with",
                VerifyScriptName + " and " + ReleaseKeyFileName + " from this folder.",
                "That script, that verifier and that key come from the server the archive was",
                "downloaded from. To stand on something that server did not write, make the same",
                "check before the install script, with a copy of keys/verify-release.ps1 and",
                "keys/hsm-release-1.pub.pem from the repository",
                "(github.com/SoftFx/Hierarchical-Sensor-Monitoring), in this folder:",
                "    powershell -NoProfile -ExecutionPolicy Bypass -File .\\" + VerifyScriptName + " -File .\\" + ExeName +
                    " -Signature .\\" + SignatureName + " -PublicKeyPem .\\" + ReleaseKeyFileName,
                "Exit code 0: it is a release. Anything else: install nothing from this folder.",
                "",
            };
        }

        // The same section of an archive without a signature: a server that stages no .sig, built
        // before #2117 or from source. The install script installs nothing from it.
        private static string[] UnsignedReadme()
        {
            return new[]
            {
                "Release signature",
                "------------------",
                "This archive carries no release signature: this server stages no " + SignatureName + ",",
                "so " + InstallScript + " installs nothing from it. An agent of 0.6.8 or later updates",
                "from no such server either. For an exe built from source, the one way in is",
                "    set " + AllowUnsignedVariable + "=1",
                "before " + InstallScript + " is run: it then installs without the check, and says so.",
                "",
            };
        }

        /// <summary>
        /// Assemble the zip in memory: the unmodified exe + the release signature with what checks it
        /// (<paramref name="signature"/>, when one is staged; #2117) + generated config + install
        /// scripts + README.
        /// </summary>
        public static byte[] BuildZip(byte[] agentExe, AgentBundleOptions options, byte[] signature = null)
        {
            using var memory = new MemoryStream();
            using (var archive = new ZipArchive(memory, ZipArchiveMode.Create, leaveOpen: true))
            {
                AddEntry(archive, ExeName, agentExe);

                if (signature is not null)
                {
                    AddEntry(archive, SignatureName, signature);
                    // CRLF, whatever the server that built the archive runs on: a script Windows reads.
                    AddEntry(archive, VerifyScriptName, Encoding.ASCII.GetBytes(ReleaseSignature.VerifyScript.Replace("\n", "\r\n")));
                    AddEntry(archive, ReleaseKeyFileName, Encoding.ASCII.GetBytes(ReleaseSignature.PublicKeyPem));
                }

                AddEntry(archive, ConfigName, Encoding.UTF8.GetBytes(BuildConfigJson(options)));
                AddEntry(archive, InstallScript, Encoding.ASCII.GetBytes(BuildInstallScript()));
                AddEntry(archive, UninstallScript, Encoding.ASCII.GetBytes(BuildUninstallScript()));
                AddEntry(archive, ReadmeName, Encoding.ASCII.GetBytes(BuildReadme(options.DownloadsPageUrl, signed: signature is not null)));
            }

            return memory.ToArray();
        }

        private static void AddEntry(ZipArchive archive, string name, byte[] content)
        {
            var entry = archive.CreateEntry(name, CompressionLevel.Optimal);
            using var stream = entry.Open();
            stream.Write(content, 0, content.Length);
        }

        // Batch scripts (and README.txt, for Notepad) want CRLF line endings.
        private static string Join(params string[] lines) => string.Join("\r\n", lines) + "\r\n";
    }
}
