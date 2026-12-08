// HSM Agent — the update commands, --check-update and --update (#2026, #2117).
//
// An administrator runs them on the machine (over SSH, RDP, PowerShell Remoting, PSExec or an
// orchestrator). The running agent never polls the server and never replaces its own binary: the
// server serves the binary and nothing more, so a compromised server cannot push code to a fleet.
//
// Both commands read the server address and the access key from the config, fetch
// GET /api/agent/version and compare its version with HSM_AGENT_VERSION (JudgeUpdate).
//
// Both run as the installed exe — the binary the HSMAgent service is registered with, wherever the
// agent is installed (#1812) — and refuse any other copy (one run from a downloaded bundle): the
// version they compare is the one compiled into the exe that runs them, and only the service's own
// binary can be swapped under the service. --update then goes on, in this very process:
//   1. Refuse a service whose start type is disabled: the health gate could not start it.
//   2. Download GET /api/agent/exe (Key header), verify the SHA-256 against the manifest, then the
//      release signature against the key this agent was built with (#2117) — the hash and the
//      manifest both come from the server, the signature cannot — and stage the file as
//      hsm-agent.new.exe — held open until the service is stopped, so that a service started again
//      meanwhile cannot delete it as a leftover.
//   3. ApplyStagedUpdate (apply_update.cpp): stop, swap, start, the health gate, the rollback.
//
// Exit codes, apart from the agent's usual 1 (error), so that a script or an orchestrator can tell
// the outcomes apart:
//   --check-update   10  the server offers a newer version
//                    11  the server offers an older version, one under the floor included
//   --update         11  the server offers an older version: --allow-downgrade is needed
//                    2   the new version did not pass the health gate, was rolled back, and the
//                        previous version runs again (when it ran before)
// Every other failure is 1, and the message says what the machine is left like (apply_update.hpp):
// a binary without a valid release signature among them, and the service is not even stopped for it.
// A misspelt argument is 1 too when --update was asked for: 2 then would read as an outcome of the
// update.
//
// HTTP: WinHTTP, over TLS whatever scheme server.address names. --update verifies the server's
// certificate whatever the config says (the binary it installs runs as SYSTEM);
// --allow-untrusted accepts a certificate that is not trusted for one update: what the connection
// then proves about the binary is its SHA-256 alone, and the release signature stands between the
// server and the service. --check-update changes nothing and honours
// allow_untrusted_certificate, as the sensor data does.
// What stands between the server and the binary — the manifest, the certificate policy, the staged
// file's SHA-256, its release signature — is update_checks.hpp, a library of its own so that the
// tests drive it.
//
// Nothing under kOldestInstallableVersion is installed, --allow-downgrade or not (version.hpp): an
// agent older than that takes any binary its server serves.

#ifndef _CRT_SECURE_NO_WARNINGS
#define _CRT_SECURE_NO_WARNINGS
#endif

#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#include <windows.h>
#include <winsvc.h>

#include "agent/apply_update.hpp"
#include "agent/config.hpp"
#include "agent/event_log.hpp"
#include "agent/paths.hpp"
#include "agent/server_http.hpp"
#include "agent/service_install.hpp"
#include "agent/update_checks.hpp"
#include "agent/update_command.hpp"
#include "agent/version.hpp"

#include <iostream>
#include <string>
#include <vector>

namespace hsm::agent
{
    namespace
    {
        // ---- Event Log -------------------------------------------------------------------------------
        //
        // What --update does to the binary and the service is written to the Application Event Log
        // (source HSMAgent) as well as to the console: the trail of the updates made to a machine.
        // What changes nothing — the whole of --check-update, and --update until its download
        // starts — is reported on the console only.

        EventLogSink& EventLog()
        {
            static EventLogSink sink; // registered once, for the life of the process
            return sink;
        }

        void Log(const std::string& msg)
        {
            std::cout << "hsm-agent: " << msg << std::endl;
            EventLog().ReportInformation(msg);
        }

        void LogErr(const std::string& msg)
        {
            std::cerr << "hsm-agent: " << msg << std::endl;
            EventLog().ReportError(msg);
        }

        // A refusal of --update that changes nothing: the console only, and exit 1.
        int Refuse(const std::string& what)
        {
            std::cerr << "hsm-agent: --update: " << what << std::endl;
            return 1;
        }

        // ---- What the command looks at itself ---------------------------------------------------------

        // The SCM and the HSMAgent service, closed together on every way out.
        struct ServiceHandles
        {
            SC_HANDLE scm = nullptr;
            SC_HANDLE svc = nullptr;

            ~ServiceHandles()
            {
                if (svc != nullptr)
                    CloseServiceHandle(svc);
                if (scm != nullptr)
                    CloseServiceHandle(scm);
            }
        };

        // ---- Config and manifest ---------------------------------------------------------------------

        bool LoadConfig(const std::wstring& config_path, AgentConfig& config, std::string& error)
        {
            std::string text;
            if (!ReadTextFileWide(config_path, text))
            {
                std::wcerr << L"hsm-agent: cannot read config file: " << config_path << std::endl;
                error = "the config file cannot be read";
                return false;
            }

            // On a parse failure `error` says what is wrong with the file.
            return ParseAgentConfig(text, config, error);
        }

        // "HTTP 401", or "no answer" for the 0 HttpGet returns when the transport itself failed.
        std::string DescribeStatus(int status)
        {
            return status == 0 ? std::string("no answer") : "HTTP " + std::to_string(status);
        }

        bool FetchOffered(const AgentConfig& config, UntrustedCertificate policy, Offered& offered, std::string& error)
        {
            const ServerUrl url = ParseServerUrl(config.server_address, config.port);
            if (!url.ok)
            {
                error = "cannot parse server.address '" + config.server_address + "'";
                return false;
            }

            const std::string where = url.host + ":" + std::to_string(url.port);

            WinHttpSession sess(url.host, url.port, SkipsCertificateChecks(config, policy));
            if (!sess.Valid())
            {
                error = "cannot open a connection to " + where;
                return false;
            }

            std::vector<char> body;
            const int status = HttpGet(sess, L"/api/agent/version", L"", body);
            if (status != 200)
            {
                error = "GET /api/agent/version on " + where + ": " + DescribeStatus(status);
                // The config says the certificate may not be trusted, and this command does not
                // accept that: a connection that did not open may well be the certificate.
                if (status == 0 && config.allow_untrusted_certificate && policy == UntrustedCertificate::Refused)
                {
                    error += "; if this is the server's certificate (not trusted, as the config says it may be), --allow-untrusted"
                             " accepts it for this update";
                }
                return false;
            }

            const std::string manifest(body.begin(), body.end());
            // Both there and both said (ParseVersionManifest).
            if (!ParseVersionManifest(manifest, offered))
            {
                error = "the answer of GET /api/agent/version on " + where + " carries no version and SHA-256";
                return false;
            }

            return true;
        }

        // What both commands need first, and what changes nothing. In this order:
        // - both must be the installed exe, the binary the HSMAgent service is registered with
        //   (`command` names the one that runs): another copy's version is not the installed
        //   agent's, and a copy could not swap the binary the service runs;
        // - elevation (the data dir admits only SYSTEM and Administrators, #1279, and so does the
        //   service);
        // - the installed service, whose registration ends up in `registration` (what the SCM holds
        //   for it, ReadServiceRegistration);
        // - the config and the manifest (`policy` is what the command makes of a certificate that is
        //   not trusted, SkipsCertificateChecks).
        // On failure `error` says why — or is empty, when it was printed already — and nothing has
        // been touched.
        bool Prepare(const std::wstring& config_path, UntrustedCertificate policy, const wchar_t* command, ServiceRegistration& registration,
                     AgentConfig& config, Offered& offered, std::string& error)
        {
            {
                ServiceHandles service;
                service.scm = OpenSCManagerW(nullptr, nullptr, SC_MANAGER_CONNECT);
                if (service.scm == nullptr)
                {
                    const DWORD code = GetLastError();
                    error = "cannot open the service control manager (error " + std::to_string(code) + ")";
                    return false;
                }

                // Only looked at: --check-update changes nothing, and --update asks for the rights
                // to stop and start when it goes as far as the swap.
                service.svc = OpenServiceW(service.scm, kServiceName, SERVICE_QUERY_STATUS | SERVICE_QUERY_CONFIG);
                if (service.svc == nullptr)
                {
                    const DWORD code = GetLastError();
                    error = code == ERROR_SERVICE_DOES_NOT_EXIST
                                ? std::string("the HSMAgent service is not installed; install it with install-hsmagent-service.cmd from a downloaded bundle")
                                : "cannot open the HSMAgent service (error " + std::to_string(code) + ")";
                    return false;
                }

                const DWORD read_error = ReadServiceRegistration(service.svc, registration);
                if (read_error != ERROR_SUCCESS)
                {
                    error = "cannot read what the HSMAgent service is registered with (error " + std::to_string(read_error) + ")";
                    return false;
                }
            }

            const std::wstring running = CurrentExePath();
            if (!ServiceBinaryIs(registration.binary_path, running))
            {
                std::wcerr << L"hsm-agent: " << command << L": run the installed exe, " << ExeOfServiceBinaryPath(registration.binary_path)
                           << L": this one is " << running << L". The version compared is the one built into the exe that runs the command,"
                                                     L" and only the installed exe can replace the binary the service runs."
                           << std::endl;
                error.clear();
                return false;
            }

            if (!IsElevated())
            {
                error = "requires elevation (run as Administrator)";
                return false;
            }

            return LoadConfig(config_path, config, error) && FetchOffered(config, policy, offered, error);
        }

        // ---- Download and stage ----------------------------------------------------------------------

        // Download the binary with the agent's own access key, check it against the SHA-256 the
        // manifest announces and against the release signature (#2117), and stage it as
        // hsm-agent.new.exe — held open in `staged` until the service is stopped. On failure nothing
        // is left behind.
        bool Stage(const AgentConfig& config, UntrustedCertificate policy, const Offered& offered, const std::wstring& new_exe, StagedFile& staged)
        {
            const ServerUrl url = ParseServerUrl(config.server_address, config.port);
            const std::string where = url.host + ":" + std::to_string(url.port);

            Log("update: downloading version " + offered.version + " from " + where);

            // Said, and written to the Event Log, when the administrator accepted it: what this
            // connection proves about the binary is its SHA-256. The release signature is checked
            // whatever the connection proved.
            if (SkipsCertificateChecks(config, policy))
                Log("update: the server's certificate is not trusted (--allow-untrusted was given)");

            WinHttpSession sess(url.host, url.port, SkipsCertificateChecks(config, policy));
            if (!sess.Valid())
            {
                LogErr("update: cannot open a connection to " + where + "; nothing is changed");
                return false;
            }

            std::vector<char> exe_body;
            const std::wstring key_header = L"Key: " + Utf8ToWide(config.access_key);
            const int status = HttpGet(sess, L"/api/agent/exe", key_header, exe_body);
            if (status != 200)
            {
                // 401: the access key of the config is not one this server knows.
                LogErr("update: GET /api/agent/exe on " + where + ": " + DescribeStatus(status) + "; nothing is changed");
                return false;
            }

            // What was downloaded is checked against the manifest, and signed by a release key,
            // before it is left on the disk (StageDownloaded says why when it is refused: an empty
            // download, another hash, no signature or one of another key).
            std::string why;
            if (!StageDownloaded(exe_body, offered.sha256, offered.signature, new_exe, staged, why))
            {
                LogErr("update: " + why + "; nothing is changed");
                return false;
            }

            Log("update: SHA-256 verified, release signature verified (key " + ReleaseKeyFingerprint() + "), staged as hsm-agent.new.exe");
            return true;
        }

        // ---- The update itself -----------------------------------------------------------------------

        int Install(const AgentConfig& config, UntrustedCertificate policy, const Offered& offered, const ServiceRegistration& registration)
        {
            const UpdateFiles files = CurrentUpdateFiles();
            if (files.exe.empty())
                return Refuse("cannot resolve the install directory of hsm-agent.exe; nothing is changed");

            // The health gate starts the new version. A service whose start type is disabled cannot
            // be started: the gate would fail on every machine that has it so, and a good release be
            // reported as a bad one.
            if (registration.start_type == SERVICE_DISABLED)
            {
                return Refuse("the HSMAgent service is disabled (its start type), so the new version could not be started for its health gate;"
                              " nothing is changed. Enable it first (sc config HSMAgent start= auto), then run --update again");
            }

            ServiceHandles service;
            service.scm = OpenSCManagerW(nullptr, nullptr, SC_MANAGER_CONNECT);
            if (service.scm == nullptr)
            {
                const DWORD code = GetLastError();
                return Refuse("cannot open the service control manager (error " + std::to_string(code) + "); nothing is changed");
            }

            service.svc = OpenServiceW(service.scm, kServiceName, SERVICE_QUERY_CONFIG | SERVICE_QUERY_STATUS | SERVICE_START | SERVICE_STOP);
            if (service.svc == nullptr)
            {
                const DWORD code = GetLastError();
                return Refuse("cannot open the HSMAgent service (error " + std::to_string(code) + "); nothing is changed");
            }

            StagedFile staged;
            if (!Stage(config, policy, offered, files.new_exe, staged))
                return 1;

            ApplyHooks hooks;
            hooks.log = [](bool is_error, const std::string& message) { is_error ? LogErr(message) : Log(message); };
            hooks.release_staged = [&staged] { staged.Reset(); };
            return ApplyStagedUpdate(files, *ScmServiceControlFor(service.svc, hooks.log), UpdateVersions{ HSM_AGENT_VERSION, offered.version }, hooks);
        }

        // Said by both commands of a version under the floor, each in its own words around it.
        std::string BelowTheFloor(const std::string& offered)
        {
            return std::string("the server offers ") + offered + ", older than " + kOldestInstallableVersion +
                   " — the first version that checks a release signature, and one that old takes any binary"
                   " its server serves (#2117)";
        }

        // A manifest without a signature is still a manifest: what is said of it here, so that an
        // inventory sees why --update would refuse before it runs it.
        void SayWhenUnsigned(const Offered& offered, const wchar_t* command)
        {
            if (offered.signature.empty())
                std::cerr << "hsm-agent: " << command << ": the server's manifest carries no release signature: --update would refuse"
                             " version " << offered.version << " (this server stages no hsm-agent.exe.sig)" << std::endl;
        }
    } // namespace

    int RunCheckUpdate(const std::wstring& config_path)
    {
        ServiceRegistration registration;
        AgentConfig config;
        Offered offered;
        std::string error;
        // It changes nothing: a certificate the config does not trust is good enough to read a version.
        if (!Prepare(config_path, UntrustedCertificate::AsTheConfigSays, L"--check-update", registration, config, offered, error))
        {
            if (!error.empty())
                std::cerr << "hsm-agent: --check-update: " << error << std::endl;
            return 1;
        }

        switch (JudgeUpdate(offered.version, HSM_AGENT_VERSION, /*allow_downgrade=*/false))
        {
        case UpdateVerdict::UpToDate:
            std::cout << "hsm-agent " HSM_AGENT_VERSION " is up to date: the server offers " << offered.version << "." << std::endl;
            return 0;
        case UpdateVerdict::Install: // no downgrade flag: the offered version is newer
            SayWhenUnsigned(offered, L"--check-update");
            std::cout << "hsm-agent " HSM_AGENT_VERSION ": the server offers a newer version, " << offered.version
                      << " (hsm-agent.exe --update installs it)." << std::endl;
            return kUpdateOfferedNewerExitCode;
        case UpdateVerdict::Older:
            std::cout << "hsm-agent " HSM_AGENT_VERSION ": the server offers an older version, " << offered.version << "." << std::endl;
            return kUpdateOfferedOlderExitCode;
        case UpdateVerdict::BelowFloor:
            std::cout << "hsm-agent " HSM_AGENT_VERSION ": " << BelowTheFloor(offered.version)
                      << ". --update does not install it, --allow-downgrade or not; its install script does." << std::endl;
            return kUpdateOfferedOlderExitCode;
        case UpdateVerdict::Unreadable:
            std::cerr << "hsm-agent: --check-update: cannot compare the versions: the server offers '" << offered.version
                      << "', this agent is " HSM_AGENT_VERSION " (both must be x.y.z)." << std::endl;
            return 1;
        }
        return 1;
    }

    int RunUpdate(const std::wstring& config_path, bool allow_downgrade, bool allow_untrusted)
    {
        ServiceRegistration registration;
        AgentConfig config;
        Offered offered;
        std::string error;
        // The binary is installed only over a connection that proves what it is, unless the
        // administrator accepted that it does not.
        const UntrustedCertificate policy = allow_untrusted ? UntrustedCertificate::AsTheConfigSays : UntrustedCertificate::Refused;
        if (!Prepare(config_path, policy, L"--update", registration, config, offered, error))
            return error.empty() ? 1 : Refuse(error);

        // Said, not refused: the flag is harmless when it has nothing to do.
        if (allow_untrusted && !config.allow_untrusted_certificate)
        {
            std::cerr << "hsm-agent: --update: --allow-untrusted has no effect here: the config does not say the server's certificate"
                         " may be untrusted, so the certificate is verified" << std::endl;
        }

        switch (JudgeUpdate(offered.version, HSM_AGENT_VERSION, allow_downgrade))
        {
        case UpdateVerdict::UpToDate:
            std::cout << "hsm-agent " HSM_AGENT_VERSION ": already up to date." << std::endl;
            return 0;
        case UpdateVerdict::Older:
            std::cerr << "hsm-agent " HSM_AGENT_VERSION ": the server offers an older version, " << offered.version
                      << "; --allow-downgrade is needed to install it." << std::endl;
            return kUpdateOfferedOlderExitCode;
        case UpdateVerdict::BelowFloor:
            // Exit 1, not 11: --allow-downgrade is not what is missing.
            return Refuse(BelowTheFloor(offered.version) + "; nothing is changed. To go back to it, run the install script of that release");
        case UpdateVerdict::Unreadable:
            return Refuse("cannot compare the versions: the server offers '" + offered.version +
                          "', this agent is " HSM_AGENT_VERSION " (both must be x.y.z).");
        case UpdateVerdict::Install:
            break;
        }

        // Said before anything is downloaded, though the refusal itself is made where it is certain:
        // the signature is checked of the file, not of the manifest.
        SayWhenUnsigned(offered, L"--update");
        return Install(config, policy, offered, registration);
    }
} // namespace hsm::agent
