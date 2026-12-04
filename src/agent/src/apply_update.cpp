// HSM Agent — the update commands, --check-update and --update (#2026).
//
// An administrator runs them on the machine (over SSH, RDP, PowerShell Remoting, PSExec or an
// orchestrator). The running agent never polls the server and never replaces its own binary: the
// server serves the binary and nothing more, so a compromised server cannot push code to a fleet.
//
// Both commands read the server address and the access key from the config, fetch
// GET /api/agent/version and compare its version with HSM_AGENT_VERSION (JudgeUpdate).
//
// Both run as the installed exe, and refuse any other copy (one run from a downloaded bundle):
// the version they compare is the one compiled into the exe that runs them, and the previous
// binary that --update rolls back to stays in place because the installed exe is the image the
// --update process runs under — the service's start-up cleanup cannot delete it.
//
// --check-update prints the two versions and exits. --update goes on, in this very process:
//   1. Make sure the HSMAgent service is registered with %ProgramFiles%\HSM Agent\hsm-agent.exe,
//      the file the swap replaces. A service registered with another binary (installed by hand
//      from another folder) would go on running that one: --update refuses, nothing is changed.
//      So does one whose start type is disabled: the gate could not start it.
//   2. Download GET /api/agent/exe (Key header), verify the SHA-256 against the manifest, stage
//      the file as hsm-agent.new.exe — held open until the service is stopped, so that a service
//      started again meanwhile cannot delete it as a leftover.
//   3. Stop the HSMAgent service through the SCM; wait up to 60 s for STOPPED. One that is still
//      starting is asked again, until it runs and can take the stop.
//   4. MoveFileEx: hsm-agent.exe → hsm-agent.old.exe   (rename, not delete; rollback target)
//   5. MoveFileEx: hsm-agent.new.exe → hsm-agent.exe    (atomic rename)
//   6. Start the service — a start of this own: one already running was started by something else
//      in the meantime (a restart helper, the SCM's recovery) and is stopped and started once more —
//      then the health gate: poll the status for up to 30 s. When the service does not reach
//      RUNNING, stop it (asked for 15 s, a version still starting included), put the old binary
//      back and start it again. A service that was stopped before the update is stopped again once
//      the gate is passed.
//
// This process is the installed binary itself (no other copy runs --update), so the swap renames a
// running image (allowed on Windows) and never deletes one. The service removes hsm-agent.old.exe
// at its next start: the one right after the swap comes while this process still runs under that
// name.
//
// Exit codes, apart from the agent's usual 1 (error), so that a script or an orchestrator can tell
// the outcomes apart:
//   --check-update   10  the server offers a newer version
//                    11  the server offers an older version
//   --update         11  the server offers an older version: --allow-downgrade is needed
//                    2   the new version did not pass the health gate (it did not start, or did
//                        not reach RUNNING in 30 s), was rolled back, and the previous version
//                        runs again (when it ran before)
// Every other failure is 1, and the message says what the machine is left like: the previous
// binary could not be put back (the new one stays), the new version would not stop for the
// rollback (it goes on running until someone stops it), or the previous version could not be
// started again. A misspelt argument is 1 too when --update was asked for: 2 then would read as
// an outcome of the update.
//
// HTTP: WinHTTP, over TLS whatever scheme server.address names. --update verifies the server's
// certificate whatever the config says (the binary it installs runs as SYSTEM, and its SHA-256
// comes over the same connection);
// --allow-untrusted accepts a certificate that is not trusted for one update. --check-update
// changes nothing and honours allow_untrusted_certificate, as the sensor data does.
// SHA-256: Windows BCrypt (CNG).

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
#include "agent/version.hpp"

#include <array>
#include <bcrypt.h>
#include <cstdio>
#include <iostream>
#include <sstream>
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

        int Refuse(const std::wstring& what) // a message with paths in it
        {
            std::wcerr << L"hsm-agent: --update: " << what << std::endl;
            return 1;
        }

        // ---- Service helpers -------------------------------------------------------------------------

        // Wait until the service status matches `target_state` or timeout_ms elapses.
        // Uses GetTickCount64() to avoid the 32-bit wrap every ~49 days.
        bool WaitForServiceState(SC_HANDLE svc, DWORD target_state, DWORD timeout_ms)
        {
            const ULONGLONG deadline = GetTickCount64() + timeout_ms;
            while (true)
            {
                SERVICE_STATUS ss = {};
                if (!QueryServiceStatus(svc, &ss))
                    return false;
                if (ss.dwCurrentState == target_state)
                    return true;
                if (GetTickCount64() >= deadline)
                    return false;
                Sleep(500);
            }
        }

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

        // The service's current state; SERVICE_STOPPED when it cannot be read (then nothing is
        // started again after a failure).
        DWORD ServiceState(SC_HANDLE svc)
        {
            SERVICE_STATUS status = {};
            return QueryServiceStatus(svc, &status) ? status.dwCurrentState : SERVICE_STOPPED;
        }

        // StartServiceW with its outcome as an error code: ERROR_SUCCESS when this process started
        // the service, ERROR_SERVICE_ALREADY_RUNNING when something else had it running, another
        // error when it did not start.
        DWORD TryStartService(SC_HANDLE svc)
        {
            if (StartServiceW(svc, 0, nullptr))
                return ERROR_SUCCESS;
            return GetLastError();
        }

        // Start the service, and count one that is already running: a restart helper may have
        // started it in between, on the binary in place. For starting again after a failure that
        // changed nothing on disk.
        bool StartAgent(SC_HANDLE svc)
        {
            const DWORD code = TryStartService(svc);
            return code == ERROR_SUCCESS || code == ERROR_SERVICE_ALREADY_RUNNING;
        }

        // Stop the service and wait for STOPPED, at most `timeout_ms`. A service that is still
        // starting cannot take the stop yet, and can once it runs: it is asked again, every half
        // second, as long as there is time. One that took a stop, or is stopping on its own, is only
        // waited for. ERROR_SUCCESS when it is stopped, ERROR_TIMEOUT when it is not in time;
        // otherwise the error of a status that could not be read, or of a control the service
        // refused for good (paused, for one).
        DWORD StopService(SC_HANDLE svc, DWORD timeout_ms)
        {
            const ULONGLONG deadline = GetTickCount64() + timeout_ms;
            bool stop_taken = false;
            while (true)
            {
                SERVICE_STATUS status = {};
                if (!QueryServiceStatus(svc, &status))
                    return GetLastError();
                if (status.dwCurrentState == SERVICE_STOPPED)
                    return ERROR_SUCCESS;
                if (GetTickCount64() >= deadline)
                    return ERROR_TIMEOUT;

                if (stop_taken)
                {
                    Sleep(500);
                    continue;
                }

                SERVICE_STATUS report = {};
                if (ControlService(svc, SERVICE_CONTROL_STOP, &report))
                {
                    stop_taken = true;
                }
                else
                {
                    const DWORD code = GetLastError();
                    // The state again: it may have changed since it was read.
                    if (!QueryServiceStatus(svc, &status))
                        return code;
                    if (status.dwCurrentState == SERVICE_STOPPED)
                        return ERROR_SUCCESS;
                    // A stop under way, not this one's.
                    stop_taken = status.dwCurrentState == SERVICE_STOP_PENDING;
                    // Still starting: asked again. Refused for good by anything else.
                    if (!stop_taken && status.dwCurrentState != SERVICE_START_PENDING)
                        return code;
                }
                Sleep(500);
            }
        }

        // Why a stop did not end in STOPPED, for a message.
        std::string DescribeStopError(DWORD error)
        {
            return error == ERROR_TIMEOUT ? "it did not stop in time" : "error " + std::to_string(error);
        }

        enum class StartOutcome
        {
            Started,     // by this process, on the binary in place
            NotStarted,  // the service is not running
            WouldNotStop // started by something else, and it would not stop: it runs on
        };

        // Start the service, and see it started by this process. One that is already running was
        // started by something else since the service was last seen stopped — a restart helper that
        // a directive spawned, the SCM's recovery — on whichever binary was in place at that
        // moment, which need not be the one in place now: it is stopped and started once more, so
        // that what runs is known to be the binary in place. `error` is the one of the start that
        // failed, when the outcome is NotStarted.
        StartOutcome StartOnTheBinaryInPlace(SC_HANDLE svc, DWORD& error)
        {
            error = TryStartService(svc);
            if (error == ERROR_SUCCESS)
                return StartOutcome::Started;
            if (error != ERROR_SERVICE_ALREADY_RUNNING)
                return StartOutcome::NotStarted;

            Log("update: the HSMAgent service was started again by something else in the meantime: stopping and starting it once more, on the binary in place");
            if (StopService(svc, 60000) != ERROR_SUCCESS)
                return StartOutcome::WouldNotStop;
            error = TryStartService(svc);
            return error == ERROR_SUCCESS ? StartOutcome::Started : StartOutcome::NotStarted;
        }

        // What the SCM holds for a service that --update needs to know.
        struct ServiceRegistration
        {
            std::wstring binary_path; // as registered: quotes and arguments included
            DWORD start_type = SERVICE_DEMAND_START;
        };

        // The registration of the service. The Win32 error when it cannot be read, ERROR_SUCCESS
        // when it can.
        DWORD ReadServiceRegistration(SC_HANDLE svc, ServiceRegistration& registration)
        {
            DWORD needed = 0;
            if (!QueryServiceConfigW(svc, nullptr, 0, &needed))
                return GetLastError();

            std::vector<BYTE> buffer(needed);
            auto* config = reinterpret_cast<QUERY_SERVICE_CONFIGW*>(buffer.data());
            if (!QueryServiceConfigW(svc, config, needed, &needed))
                return GetLastError();

            registration.binary_path = config->lpBinaryPathName == nullptr ? std::wstring() : config->lpBinaryPathName;
            registration.start_type = config->dwStartType;
            return ERROR_SUCCESS;
        }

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

        // What GET /api/agent/version says about the binary the server serves.
        struct Offered
        {
            std::string version;
            std::string sha256;
        };

        // Tiny JSON reader: pull a single string field from a flat JSON object. The version
        // manifest is simple: { "version": "0.6.7", "sha256": "..." }.
        bool ExtractJsonString(const std::string& json, const std::string& key, std::string& out)
        {
            // Find "key": then the next quoted string.
            std::string needle = "\"" + key + "\"";
            auto pos = json.find(needle);
            if (pos == std::string::npos)
                return false;
            pos += needle.size();
            while (pos < json.size() && (json[pos] == ' ' || json[pos] == '\t' || json[pos] == ':'))
                ++pos;
            if (pos >= json.size() || json[pos] != '"')
                return false;
            ++pos;
            out.clear();
            while (pos < json.size() && json[pos] != '"')
                out += json[pos++];
            return true;
        }

        // "HTTP 401", or "no answer" for the 0 HttpGet returns when the transport itself failed.
        std::string DescribeStatus(int status)
        {
            return status == 0 ? std::string("no answer") : "HTTP " + std::to_string(status);
        }

        // Whether a connection to the server skips the checks of its certificate. --check-update
        // changes nothing and takes the config's setting, as the sensor data does. --update takes
        // it only with --allow-untrusted on the command line: the binary it installs runs as SYSTEM,
        // and its SHA-256 comes over the same connection, so an unverified connection would prove
        // nothing about the binary.
        bool SkipsCertificateChecks(const AgentConfig& config, bool allow_untrusted)
        {
            return config.allow_untrusted_certificate && allow_untrusted;
        }

        bool FetchOffered(const AgentConfig& config, bool allow_untrusted, Offered& offered, std::string& error)
        {
            const ServerUrl url = ParseServerUrl(config.server_address, config.port);
            if (!url.ok)
            {
                error = "cannot parse server.address '" + config.server_address + "'";
                return false;
            }

            const std::string where = url.host + ":" + std::to_string(url.port);

            WinHttpSession sess(url.host, url.port, SkipsCertificateChecks(config, allow_untrusted));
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
                if (status == 0 && config.allow_untrusted_certificate && !allow_untrusted)
                {
                    error += "; if this is the server's certificate (not trusted, as the config says it may be), --allow-untrusted"
                             " accepts it for this update";
                }
                return false;
            }

            const std::string manifest(body.begin(), body.end());
            // Both there and both said: a SHA-256 that is not in the manifest is not one.
            if (!ExtractJsonString(manifest, "version", offered.version) || !ExtractJsonString(manifest, "sha256", offered.sha256) ||
                offered.version.empty() || offered.sha256.empty())
            {
                error = "the answer of GET /api/agent/version on " + where + " carries no version and SHA-256";
                return false;
            }

            return true;
        }

        // Both commands must be the installed exe. Its compiled-in version is the installed one
        // they report, and --update keeps the previous binary as its rollback target only when the
        // installed exe is the image this process runs under: run from a copy (a downloaded bundle)
        // it is not that image, the new version's start-up cleanup deletes hsm-agent.old.exe, and
        // a failed health gate has nothing to roll back to. False, with the refusal printed under
        // `command`, when this is another copy.
        bool IsInstalledExe(const wchar_t* command)
        {
            const std::wstring running = CurrentExePath();
            if (IsExe(running, InstallExePath()))
                return true;

            std::wcerr << L"hsm-agent: " << command << L": run the installed exe, " << InstallExePath() << L": this one is " << running
                       << L". The version compared is the one built into the exe that runs the command, and the previous"
                          L" binary is kept for a rollback only when that exe is the installed one." << std::endl;
            return false;
        }

        // What both commands need first: elevation (the data dir admits only SYSTEM and
        // Administrators, #1279, and so does the service), the installed service, the config and
        // the manifest. `allow_untrusted` is what the command makes of a certificate that is not
        // trusted (SkipsCertificateChecks). On failure `error` says why, and nothing has been
        // touched.
        bool Prepare(const std::wstring& config_path, bool allow_untrusted, AgentConfig& config, Offered& offered, std::string& error)
        {
            if (!IsElevated())
            {
                error = "requires elevation (run as Administrator)";
                return false;
            }

            // An update replaces the binary of the installed service; where there is none, the
            // install script of a downloaded bundle is the way.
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
                // to stop and start when it goes as far as the swap (Install).
                service.svc = OpenServiceW(service.scm, kServiceName, SERVICE_QUERY_STATUS);
                if (service.svc == nullptr)
                {
                    const DWORD code = GetLastError();
                    error = code == ERROR_SERVICE_DOES_NOT_EXIST
                        ? std::string("the HSMAgent service is not installed; install it with install-hsmagent-service.cmd from a downloaded bundle")
                        : "cannot open the HSMAgent service (error " + std::to_string(code) + ")";
                    return false;
                }
            }

            return LoadConfig(config_path, config, error) && FetchOffered(config, allow_untrusted, offered, error);
        }

        // ---- Download and stage (step 2) -------------------------------------------------------------

        // The SHA-256 of what is left to read of the open file, as lower-case hex; empty on failure.
        std::string Sha256OfOpenFile(HANDLE file)
        {
            BCRYPT_ALG_HANDLE alg = nullptr;
            BCRYPT_HASH_HANDLE hash = nullptr;
            if (BCryptOpenAlgorithmProvider(&alg, BCRYPT_SHA256_ALGORITHM, nullptr, 0) != 0)
                return {};

            std::string result;
            do
            {
                DWORD hash_len = 0, cb_data = 0;
                if (BCryptGetProperty(alg, BCRYPT_HASH_LENGTH, reinterpret_cast<PUCHAR>(&hash_len), sizeof(DWORD), &cb_data, 0) != 0)
                    break;

                if (BCryptCreateHash(alg, &hash, nullptr, 0, nullptr, 0, 0) != 0)
                    break;

                // Read in chunks and feed to the hash.
                bool file_ok = true;
                std::array<BYTE, 65536> buf;
                DWORD read = 0;
                while (ReadFile(file, buf.data(), static_cast<DWORD>(buf.size()), &read, nullptr) && read > 0)
                {
                    if (BCryptHashData(hash, buf.data(), read, 0) != 0)
                    {
                        file_ok = false;
                        break;
                    }
                }
                if (!file_ok)
                    break;

                std::vector<BYTE> digest(hash_len);
                if (BCryptFinishHash(hash, digest.data(), hash_len, 0) != 0)
                    break;

                std::ostringstream ss;
                for (BYTE b : digest)
                {
                    char hex[3];
                    std::snprintf(hex, sizeof(hex), "%02x", b);
                    ss << hex;
                }
                result = ss.str();
            } while (false);

            if (hash)
                BCryptDestroyHash(hash);
            BCryptCloseAlgorithmProvider(alg, 0);
            return result;
        }

        // The staged binary, held open without sharing from its creation until the service is
        // stopped for the swap: the service's start-up cleanup, should the service be started again
        // meanwhile, cannot delete it, and no rename can touch it either.
        struct StagedFile
        {
            HANDLE handle = INVALID_HANDLE_VALUE;

            StagedFile() = default;
            StagedFile(const StagedFile&) = delete;
            StagedFile& operator=(const StagedFile&) = delete;
            ~StagedFile() { Reset(); }

            void Reset()
            {
                if (handle != INVALID_HANDLE_VALUE)
                {
                    CloseHandle(handle);
                    handle = INVALID_HANDLE_VALUE;
                }
            }
        };

        // Download the binary with the agent's own access key, check it against the SHA-256 the
        // manifest announces, and stage it as hsm-agent.new.exe — held open in `staged` until the
        // service is stopped. On failure nothing is left behind.
        bool Stage(const AgentConfig& config, bool allow_untrusted, const Offered& offered, const std::wstring& new_exe, StagedFile& staged)
        {
            const ServerUrl url = ParseServerUrl(config.server_address, config.port);
            const std::string where = url.host + ":" + std::to_string(url.port);

            Log("update: downloading version " + offered.version + " from " + where);

            // Said, and written to the Event Log, when the administrator accepted it: what this
            // connection proves about the binary is its SHA-256, and nothing more.
            const bool skips_certificate_checks = SkipsCertificateChecks(config, allow_untrusted);
            if (skips_certificate_checks)
                Log("update: the server's certificate is not trusted (--allow-untrusted was given)");

            WinHttpSession sess(url.host, url.port, skips_certificate_checks);
            if (!sess.Valid())
            {
                LogErr("update: cannot open a connection to " + where);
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
            if (exe_body.empty())
            {
                LogErr("update: GET /api/agent/exe on " + where + " is empty; nothing is changed");
                return false;
            }

            // Held open without sharing from here on: see StagedFile.
            staged.handle = CreateFileW(new_exe.c_str(), GENERIC_READ | GENERIC_WRITE, 0, nullptr, CREATE_ALWAYS, FILE_ATTRIBUTE_NORMAL, nullptr);
            if (staged.handle == INVALID_HANDLE_VALUE)
            {
                const DWORD code = GetLastError();
                LogErr("update: cannot write hsm-agent.new.exe (error " + std::to_string(code) + ")");
                return false;
            }

            const auto failed = [&](const std::string& why) {
                staged.Reset();
                DeleteFileW(new_exe.c_str());
                LogErr("update: " + why + "; nothing is changed");
                return false;
            };

            DWORD written = 0;
            const BOOL written_ok = WriteFile(staged.handle, exe_body.data(), static_cast<DWORD>(exe_body.size()), &written, nullptr);
            if (!written_ok || written != static_cast<DWORD>(exe_body.size()))
                return failed("hsm-agent.new.exe could not be written in full");

            LARGE_INTEGER beginning = {};
            if (!SetFilePointerEx(staged.handle, beginning, nullptr, FILE_BEGIN))
                return failed("cannot read hsm-agent.new.exe back to check it");

            const std::string actual_sha256 = Sha256OfOpenFile(staged.handle);
            if (actual_sha256.empty())
                return failed("cannot compute the SHA-256 of the downloaded binary");

            // Against the manifest's SHA-256 only (GET /api/agent/version): a hash read off the
            // response that carries the binary would prove nothing about it.
            if (actual_sha256 != offered.sha256)
                return failed("SHA-256 mismatch: the manifest announces " + offered.sha256 + ", the download is " + actual_sha256);

            Log("update: SHA-256 verified, staged as hsm-agent.new.exe");
            return true;
        }

        // ---- Stop, swap, start, health gate (steps 3 to 6) -------------------------------------------

        // The staged file is of no use once the update is given up before the swap. It is closed
        // first: held without sharing, it could not be deleted.
        int Aborted(StagedFile& staged, const std::wstring& new_exe)
        {
            staged.Reset();
            DeleteFileW(new_exe.c_str());
            return 1;
        }

        // A failure after the stop and before the swap. The old binary is where it was, so the old
        // version runs again if it was running: an update that changed nothing must not leave the
        // agent down.
        int Interrupted(StagedFile& staged, SC_HANDLE svc, bool was_running, const std::wstring& new_exe)
        {
            staged.Reset();
            DeleteFileW(new_exe.c_str());

            if (was_running && !StartAgent(svc))
            {
                const DWORD code = GetLastError();
                LogErr("update: the HSMAgent service could not be started again (error " + std::to_string(code) + "): it is stopped, start it");
            }

            return 1;
        }

        // The new binary back to hsm-agent.new.exe, the previous one back as hsm-agent.exe. False
        // when there was no previous binary to put back: the new one then stays where it is — a
        // version that did not pass the gate is still what the service is registered with.
        bool PutPreviousBack(const std::wstring& install_exe, const std::wstring& new_exe, const std::wstring& old_exe)
        {
            // Nothing is moved until the previous binary is known to be there.
            if (!IsFile(old_exe))
                return false;

            MoveFileExW(install_exe.c_str(), new_exe.c_str(), MOVEFILE_REPLACE_EXISTING);
            if (MoveFileExW(old_exe.c_str(), install_exe.c_str(), MOVEFILE_REPLACE_EXISTING))
                return true;

            // The new binary was moved out of the way: it goes back, so that there is one.
            MoveFileExW(new_exe.c_str(), install_exe.c_str(), MOVEFILE_REPLACE_EXISTING);
            return false;
        }

        // A service that would not stop, so that nothing can be started on the binary in place.
        // The previous binary goes back for its next start, and nothing is started now. Exit code
        // 1, not a rollback: whatever runs goes on running until someone stops it.
        int LeftRunning(const std::wstring& install_exe, const std::wstring& new_exe, const std::wstring& old_exe, const std::string& why)
        {
            const bool back = PutPreviousBack(install_exe, new_exe, old_exe);
            LogErr("update: " + why + "; " +
                   std::string(back ? "the previous binary is back as hsm-agent.exe and runs at the next start of the service"
                                    : "the new binary is left as hsm-agent.exe, there was no previous one to put back") +
                   ": stop the service (sc stop HSMAgent) or restart the machine, then start it");
            return 1;
        }

        // The service is stopped. The new binary back to hsm-agent.new.exe, the previous one back as
        // hsm-agent.exe and, when it was running before the update, started again — by this process.
        // Exit code 2, apart from 1: what failed is the new version, not the machine. It is 1 when
        // the previous version does not run in the end: 2 promises an orchestrator that the machine
        // is as it was.
        int RolledBack(SC_HANDLE svc, const std::wstring& install_exe, const std::wstring& new_exe, const std::wstring& old_exe, bool was_running)
        {
            if (!PutPreviousBack(install_exe, new_exe, old_exe))
            {
                LogErr("update: rollback: hsm-agent.old.exe is gone or could not be put back as hsm-agent.exe; the new binary is left as hsm-agent.exe;"
                       " run the install script of the previous release to go back to it");
                return 1;
            }

            if (was_running)
            {
                DWORD error = ERROR_SUCCESS;
                const StartOutcome start = StartOnTheBinaryInPlace(svc, error);
                if (start == StartOutcome::WouldNotStop)
                {
                    LogErr("update: rollback: the previous binary is back as hsm-agent.exe, but the HSMAgent service, started again by something else"
                           " in the meantime, would not stop: stop it (sc stop HSMAgent), then start it");
                    return 1;
                }
                if (start != StartOutcome::Started)
                {
                    LogErr("update: rollback: the previous binary is back as hsm-agent.exe, but the HSMAgent service could not be started on it (error " +
                           std::to_string(error) + "): it is stopped, start it");
                    return 1;
                }
            }

            LogErr("update: rolled back to " HSM_AGENT_VERSION);
            return kUpdateRolledBackExitCode;
        }

        int Install(const AgentConfig& config, bool allow_untrusted, const Offered& offered)
        {
            const std::wstring install_exe = InstallExePath();
            const std::wstring new_exe = NewExePath();
            const std::wstring old_exe = OldExePath();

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

            // The swap replaces install_exe. A service registered with another binary (a manual
            // install from another folder) would go on running that one, and the health gate would
            // pass on it: the update would be reported a success that never reached the service.
            ServiceRegistration registration;
            const DWORD read_error = ReadServiceRegistration(service.svc, registration);
            if (read_error != ERROR_SUCCESS)
            {
                return Refuse("cannot read what the HSMAgent service is registered with (error " + std::to_string(read_error) +
                              "); nothing is changed");
            }
            if (!ServiceBinaryIs(registration.binary_path, install_exe))
            {
                return Refuse(L"the HSMAgent service is registered with the binary " + registration.binary_path + L", not with " + install_exe +
                              L", the one --update replaces; nothing is changed. Run the install script of a downloaded bundle instead:"
                              L" it installs the agent in " + ProgramFilesAgentDir() +
                              L" and registers the service there, and --update works from then on.");
            }

            // The health gate starts the new version. A service whose start type is disabled cannot
            // be started: the gate would fail on every machine that has it so, and a good release be
            // reported as a bad one.
            if (registration.start_type == SERVICE_DISABLED)
            {
                return Refuse("the HSMAgent service is disabled (its start type), so the new version could not be started for its health gate;"
                              " nothing is changed. Enable it first (sc config HSMAgent start= auto), then run --update again");
            }

            // --- Step 2: download, verify, stage --------------------------------------------------
            StagedFile staged;
            if (!Stage(config, allow_untrusted, offered, new_exe, staged))
                return 1;

            // --- Step 3: stop the service ---------------------------------------------------------
            // A service that was running must be running again if the swap fails; one that was
            // stopped stays stopped.
            const bool was_running = ServiceState(service.svc) != SERVICE_STOPPED;

            if (was_running)
                Log("update: stopping the HSMAgent service (up to 60 s)");
            const DWORD stop_error = StopService(service.svc, 60000);
            if (stop_error != ERROR_SUCCESS)
            {
                // Left as it is: a service that is still stopping cannot be started, and the staged
                // binary is of no use without the swap.
                LogErr("update: cannot stop the HSMAgent service (" + DescribeStopError(stop_error) + "); nothing is changed");
                return Aborted(staged, new_exe);
            }

            if (was_running)
                Log("update: the HSMAgent service is stopped");

            // --- Steps 4 and 5: the rename dance ---------------------------------------------------
            // Rename, never delete: this process is the installed binary itself, which Windows lets
            // be renamed but not removed while it runs. The staged file is closed here, no sooner:
            // the service is stopped, so nothing starts to delete it as a leftover, and the rename
            // needs it closed.
            staged.Reset();
            DeleteFileW(old_exe.c_str()); // a stale .old of an earlier update
            if (!MoveFileExW(install_exe.c_str(), old_exe.c_str(), MOVEFILE_REPLACE_EXISTING))
            {
                const DWORD code = GetLastError();
                LogErr("update: cannot rename hsm-agent.exe to hsm-agent.old.exe (error " + std::to_string(code) + "): nothing is changed");
                return Interrupted(staged, service.svc, was_running, new_exe);
            }

            if (!MoveFileExW(new_exe.c_str(), install_exe.c_str(), MOVEFILE_REPLACE_EXISTING))
            {
                const DWORD code = GetLastError();
                // Try to restore the old binary.
                const BOOL restored = MoveFileExW(old_exe.c_str(), install_exe.c_str(), MOVEFILE_REPLACE_EXISTING);
                LogErr("update: cannot rename hsm-agent.new.exe to hsm-agent.exe (error " + std::to_string(code) + ")" +
                       std::string(restored ? "; the previous binary is back in place"
                                            : "; the previous binary could not be put back either: hsm-agent.exe is missing,"
                                              " rename hsm-agent.old.exe to hsm-agent.exe or run the install script again"));
                if (!restored)
                    return 1; // nothing to start: both files stay where they are for the manual repair

                return Interrupted(staged, service.svc, was_running, new_exe);
            }

            Log("update: binary swapped");

            // --- Step 6: start and the health gate --------------------------------------------------
            // Only a start of this own goes through the gate (StartOnTheBinaryInPlace): what
            // reaches RUNNING is then known to be the new binary.
            DWORD error = ERROR_SUCCESS;
            const StartOutcome start = StartOnTheBinaryInPlace(service.svc, error);
            if (start == StartOutcome::WouldNotStop)
            {
                return LeftRunning(install_exe, new_exe, old_exe,
                                   "the HSMAgent service, started again by something else during the swap, would not stop within 60 s");
            }
            if (start != StartOutcome::Started)
            {
                LogErr("update: the HSMAgent service does not start with version " + offered.version + " (error " + std::to_string(error) + ")");
                return RolledBack(service.svc, install_exe, new_exe, old_exe, was_running);
            }

            Log("update: health gate: waiting up to 30 s for the service to reach RUNNING");
            if (!WaitForServiceState(service.svc, SERVICE_RUNNING, 30000))
            {
                LogErr("update: version " + offered.version + " did not reach RUNNING within 30 s");

                // Stop whatever the new version is doing, so that its binary can go back. One that
                // takes long to start may still be in START_PENDING, where a service takes no stop:
                // StopService asks again until it runs and stops. One that is not stopped after 15 s
                // is left running: that is not a rollback.
                if (StopService(service.svc, 15000) != ERROR_SUCCESS)
                {
                    return LeftRunning(install_exe, new_exe, old_exe,
                                       "the new version is not stopped 15 s after the health gate failed and may still be running");
                }

                return RolledBack(service.svc, install_exe, new_exe, old_exe, was_running);
            }

            if (was_running)
            {
                Log("update: version " + offered.version + " is running (the previous one was " HSM_AGENT_VERSION ")");
                return 0;
            }

            // The gate had to start the service. One that was stopped before the update is stopped
            // again: the update leaves the machine as its administrator had it.
            Log("update: version " + offered.version + " passed its health gate (the previous one was " HSM_AGENT_VERSION ")");
            Log("update: the HSMAgent service was stopped before the update: stopping it again");
            const DWORD again_error = StopService(service.svc, 60000);
            if (again_error != ERROR_SUCCESS)
            {
                LogErr("update: the HSMAgent service, stopped before the update, could not be stopped again (" + DescribeStopError(again_error) +
                       "): it runs the new version; stop it (sc stop HSMAgent)");
            }
            return 0;
        }
    } // namespace

    int RunCheckUpdate(const std::wstring& config_path)
    {
        if (!IsInstalledExe(L"--check-update"))
            return 1;

        AgentConfig config;
        Offered offered;
        std::string error;
        // It changes nothing: a certificate the config does not trust is good enough to read a version.
        if (!Prepare(config_path, /*allow_untrusted=*/true, config, offered, error))
        {
            std::cerr << "hsm-agent: --check-update: " << error << std::endl;
            return 1;
        }

        switch (JudgeUpdate(offered.version, HSM_AGENT_VERSION, /*allow_downgrade=*/false))
        {
        case UpdateVerdict::UpToDate:
            std::cout << "hsm-agent " HSM_AGENT_VERSION " is up to date: the server offers " << offered.version << "." << std::endl;
            return 0;
        case UpdateVerdict::Install: // no downgrade flag: the offered version is newer
            std::cout << "hsm-agent " HSM_AGENT_VERSION ": the server offers a newer version, " << offered.version
                      << " (hsm-agent.exe --update installs it)." << std::endl;
            return kUpdateOfferedNewerExitCode;
        case UpdateVerdict::Older:
            std::cout << "hsm-agent " HSM_AGENT_VERSION ": the server offers an older version, " << offered.version << "." << std::endl;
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
        if (!IsInstalledExe(L"--update"))
            return 1;

        AgentConfig config;
        Offered offered;
        std::string error;
        if (!Prepare(config_path, allow_untrusted, config, offered, error))
            return Refuse(error);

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
        case UpdateVerdict::Unreadable:
            return Refuse("cannot compare the versions: the server offers '" + offered.version +
                          "', this agent is " HSM_AGENT_VERSION " (both must be x.y.z).");
        case UpdateVerdict::Install:
            break;
        }

        return Install(config, allow_untrusted, offered);
    }

    // ---- --restart-service: bounce the service to apply a config change (no binary swap) ----------

    int RunRestartService()
    {
        SC_HANDLE scm = OpenSCManagerW(nullptr, nullptr, SC_MANAGER_CONNECT);
        if (!scm)
        {
            LogErr("restart: cannot open SCM");
            return 1;
        }

        SC_HANDLE svc = OpenServiceW(scm, kServiceName, SERVICE_QUERY_STATUS | SERVICE_START);
        if (!svc)
        {
            CloseServiceHandle(scm);
            LogErr("restart: cannot open HSMAgent service");
            return 1;
        }

        // The caller RequestStop()s right after spawning us, so wait for the graceful shutdown to
        // finish before starting a fresh process (which re-reads config.json).
        Log("restart: waiting for HSMAgent to stop (up to 60 s)...");
        if (!WaitForServiceState(svc, SERVICE_STOPPED, 60000))
        {
            CloseServiceHandle(svc);
            CloseServiceHandle(scm);
            LogErr("restart: HSMAgent did not stop within 60 s — leaving it as-is");
            return 1;
        }

        if (!StartServiceW(svc, 0, nullptr))
        {
            const DWORD err = GetLastError();
            // ALREADY_RUNNING: a second --restart-service helper (several groups toggled in one
            // response) already started it — that is success, not failure.
            if (err != ERROR_SERVICE_ALREADY_RUNNING)
            {
                CloseServiceHandle(svc);
                CloseServiceHandle(scm);
                LogErr("restart: StartService failed (" + std::to_string(err) + ") — service is stopped");
                return 1;
            }
        }

        Log("restart: HSMAgent restarted to apply a configuration change");
        CloseServiceHandle(svc);
        CloseServiceHandle(scm);
        return 0;
    }

    bool SpawnRestartService()
    {
        wchar_t exe_path[MAX_PATH] = {};
        if (!GetModuleFileNameW(nullptr, exe_path, MAX_PATH))
            return false;

        std::wstring cmd_line = std::wstring(L"\"") + exe_path + L"\" --restart-service";
        STARTUPINFOW si = {};
        si.cb = sizeof(si);
        PROCESS_INFORMATION pi = {};
        if (!CreateProcessW(nullptr, cmd_line.data(), nullptr, nullptr, FALSE,
                            DETACHED_PROCESS | CREATE_NO_WINDOW, nullptr, nullptr, &si, &pi))
            return false;

        CloseHandle(pi.hThread);
        CloseHandle(pi.hProcess);
        return true;
    }

} // namespace hsm::agent
