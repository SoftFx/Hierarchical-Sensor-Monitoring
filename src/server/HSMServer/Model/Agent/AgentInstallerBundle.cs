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
    /// </summary>
    public static class AgentInstallerBundle
    {
        public const string ExeName = "hsm-agent.exe";
        public const string ConfigName = "config.json";
        public const string InstallScript = "install-hsmagent-service.cmd";
        public const string UninstallScript = "uninstall-hsmagent-service.cmd";
        public const string ReadmeName = "README.txt";

        /// <summary>
        /// The bundle folder the install script hands to <c>hsm-agent.exe --install --vector-from</c>
        /// (product logs, #2040). The server does not put it into the zip yet; the script skips the
        /// step when the folder is absent.
        /// </summary>
        public const string VectorFolder = "vector";

        /// <summary>
        /// Exit code of <c>hsm-agent.exe --install</c> when the agent's service is installed and only the
        /// Vector step failed (<c>kExitVectorStepFailed</c> in <c>src/agent/include/agent/exit_codes.hpp</c>):
        /// the install script starts HSMAgent anyway and then exits with it.
        /// </summary>
        public const string VectorStepFailedExitCode = "3";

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
        /// Installer script: stops any running service, copies the exe, restricts the data dir to
        /// SYSTEM + Administrators (#1279, before the key-bearing config lands in it), copies config on
        /// first install only (never overwrites a user-customised config), registers and starts the service.
        /// A <see cref="VectorFolder"/> beside the script is handed to <c>--install --vector-from</c> (#2040).
        /// Requires Administrator (prints an error and pauses if not elevated).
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
                "::   vector\\                       <- optional: fetch-vector.ps1 output (bin\\vector.exe + licences)",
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
                ":: The agent's Vector (product logs, #2040): a bundle with a vector\\ folder installs or updates it",
                ":: beside the agent (service HsmVector, not started until the server configures it). Exit code 3 means",
                ":: the agent's service is installed and only the Vector step failed: HSMAgent is started all the same",
                ":: (metrics do not wait for the log shipper), and the script ends with code 3 after saying so.",
                "set \"VECTOR_FROM=\"",
                "if exist \"%~dp0" + VectorFolder + "\\bin\\vector.exe\" set VECTOR_FROM=--vector-from \"%~dp0" + VectorFolder + "\"",
                "\"%INSTALL_DIR%\\" + ExeName + "\" --install %VECTOR_FROM%",
                "set \"INSTALL_RC=%errorlevel%\"",
                "if %INSTALL_RC% neq 0 if %INSTALL_RC% neq " + VectorStepFailedExitCode + " (",
                "  echo HSM Agent --install failed. & pause & exit /b 1",
                ")",
                "sc start HSMAgent",
                "if %errorlevel% neq 0 (",
                "  echo HSM Agent failed to start. & pause & exit /b 1",
                ")",
                "if %INSTALL_RC% equ " + VectorStepFailedExitCode + " (",
                "  echo HSM Agent installed and started, but installing its Vector failed ^(see the error above^); run this script again once it is fixed.",
                "  pause & exit /b " + VectorStepFailedExitCode,
                ")",
                "echo HSM Agent installed and started.",
                "pause",
                "endlocal");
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
        /// get fresh bundles.
        /// </summary>
        public static string BuildReadme(string downloadsPageUrl = null)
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
                "",
                "Install",
                "-------",
                "1. Extract the whole archive into one folder.",
                "2. Right-click " + InstallScript + " and choose \"Run as administrator\".",
                "   The script copies " + ExeName + " to %ProgramFiles%\\HSM Agent, copies " + ConfigName + " to",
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
                "  it), add --allow-downgrade.",
                "  --update verifies this server's certificate. If it is not trusted (a self-signed",
                "  one), add --allow-untrusted: the binary is then checked by its SHA-256 alone,",
                "  which came over the same connection.",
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
            };

            if (!string.IsNullOrWhiteSpace(downloadsPageUrl))
                lines.Add(downloadsPageUrl);

            return Join(lines.ToArray());
        }

        /// <summary>Assemble the zip in memory: the unmodified exe + generated config + install scripts + README.</summary>
        public static byte[] BuildZip(byte[] agentExe, AgentBundleOptions options)
        {
            using var memory = new MemoryStream();
            using (var archive = new ZipArchive(memory, ZipArchiveMode.Create, leaveOpen: true))
            {
                AddEntry(archive, ExeName, agentExe);
                AddEntry(archive, ConfigName, Encoding.UTF8.GetBytes(BuildConfigJson(options)));
                AddEntry(archive, InstallScript, Encoding.ASCII.GetBytes(BuildInstallScript()));
                AddEntry(archive, UninstallScript, Encoding.ASCII.GetBytes(BuildUninstallScript()));
                AddEntry(archive, ReadmeName, Encoding.ASCII.GetBytes(BuildReadme(options.DownloadsPageUrl)));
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
