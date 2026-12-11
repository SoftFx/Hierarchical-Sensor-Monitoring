#pragma once

/// @file
/// @brief One HTTPS GET to the agent's own server, over WinHTTP (#1655, #2026).
///
/// Shared by the retired-port probe of the runtime (`agent_runtime.cpp`) and by the update
/// commands (`update_command.cpp`). Always TLS, whatever scheme `server.address` names: the agent
/// never sends a request to its server in plain text (its collector sends an `http://` address over
/// TLS as well), and there is no way to ask `HttpGet` for another transport. `allow_untrusted` lets
/// a self-signed server work where the caller accepts it: the sensor data mirrors the config
/// setting, and the update commands are told by `SkipsCertificateChecks` (`update_checks.hpp`):
/// `--update` verifies the certificate whatever the config says, unless `--allow-untrusted` is given.

#include <string>
#include <vector>

#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#include <windows.h>
#include <winhttp.h>

namespace hsm::agent
{
    /// Where the configured server answers — over TLS, always.
    struct ServerUrl
    {
        std::string host;
        int port = 443;
        bool ok = false;
    };

    /// `address` is `server.address`: `https://host[:port][/path]`, `http://…` or a bare host. All
    /// three name the same kind of server: the scheme only tells where the host starts. The port is
    /// `config_port` always: one written into the address is dropped, not taken, as the collector's
    /// endpoint builder drops it — the agent's requests go where its data goes.
    ServerUrl ParseServerUrl(const std::string& address, int config_port);

    std::wstring Utf8ToWide(const std::string& s);

    /// A connection to one host; owns the WinHTTP session and connect handles.
    struct WinHttpSession
    {
        HINTERNET session = nullptr;
        HINTERNET connect = nullptr;
        bool allow_untrusted = false; // forwarded to each request handle (session-level has no effect)

        explicit WinHttpSession(const std::string& host, int port, bool allow_untr,
                                DWORD access_type = WINHTTP_ACCESS_TYPE_DEFAULT_PROXY);
        ~WinHttpSession();

        WinHttpSession(const WinHttpSession&) = delete;
        WinHttpSession& operator=(const WinHttpSession&) = delete;

        bool Valid() const { return session != nullptr && connect != nullptr; }
    };

    /// Do a GET request over TLS; return the body in `body_out` and optionally read a named
    /// response header. Returns the HTTP status code, or 0 on transport failure. A positive
    /// `timeout_ms` replaces WinHTTP's default timeouts (resolve, connect, send, receive) for this
    /// request.
    int HttpGet(const WinHttpSession& sess, const std::wstring& path, const std::wstring& extra_headers, std::vector<char>& body_out,
                const std::wstring* resp_header_name = nullptr, std::string* resp_header_out = nullptr, int timeout_ms = 0);
} // namespace hsm::agent
