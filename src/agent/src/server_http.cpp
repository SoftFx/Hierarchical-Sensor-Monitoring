// HSM Agent — one HTTPS GET to the agent's own server, over WinHTTP (#1655, #2026).
//
// WinHTTP is built into Windows, so the agent needs no HTTP dependency of its own for the two
// requests it makes beside the collector's data: the retired-port probe and the update commands.

#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#include <windows.h>
#include <winhttp.h>

#include "agent/server_http.hpp"

#include <cstring>

namespace hsm::agent
{
    ServerUrl ParseServerUrl(const std::string& address, int config_port)
    {
        ServerUrl u;
        u.port = config_port;
        std::string addr = address;
        // Either scheme is stripped the same way: the request goes over TLS whichever was written.
        for (const char* scheme : { "https://", "http://" })
        {
            const size_t length = std::strlen(scheme);
            if (addr.compare(0, length, scheme) == 0)
            {
                addr = addr.substr(length);
                break;
            }
        }
        // strip trailing slash or path
        const auto slash = addr.find('/');
        if (slash != std::string::npos)
            addr = addr.substr(0, slash);
        // A port written into the address is dropped, not taken: `config_port` always wins, the way
        // the collector's endpoint builder treats it (HostOnly: the port is passed on its own). So
        // whatever the agent asks of its own server goes where its data goes. A port left in the
        // address by the retired-port migration (#1655 rewrites `port`, not the address) would else
        // send the update commands to a port nothing listens on. Only digits after the last colon
        // are a port: a bracketed IPv6 literal ("[::1]") keeps its colons.
        const auto colon = addr.rfind(':');
        if (colon != std::string::npos)
        {
            const std::string after = addr.substr(colon + 1);
            if (!after.empty() && after.find_first_not_of("0123456789") == std::string::npos)
                addr = addr.substr(0, colon);
        }
        u.host = addr;
        u.ok = !u.host.empty();
        return u;
    }

    std::wstring Utf8ToWide(const std::string& s)
    {
        if (s.empty())
            return {};
        const int needed = MultiByteToWideChar(CP_UTF8, 0, s.c_str(), -1, nullptr, 0);
        if (needed <= 0)
            return {};
        std::wstring w(static_cast<std::size_t>(needed - 1), L'\0');
        MultiByteToWideChar(CP_UTF8, 0, s.c_str(), -1, w.data(), needed);
        return w;
    }

    WinHttpSession::WinHttpSession(const std::string& host, int port, bool allow_untr, DWORD access_type)
        : allow_untrusted(allow_untr)
    {
        session = WinHttpOpen(L"HSMAgent/1.0", access_type, WINHTTP_NO_PROXY_NAME, WINHTTP_NO_PROXY_BYPASS, 0);
        if (!session)
            return;

        connect = WinHttpConnect(session, Utf8ToWide(host).c_str(), static_cast<INTERNET_PORT>(port), 0);
    }

    WinHttpSession::~WinHttpSession()
    {
        if (connect)
            WinHttpCloseHandle(connect);
        if (session)
            WinHttpCloseHandle(session);
    }

    int HttpGet(const WinHttpSession& sess, const std::wstring& path, const std::wstring& extra_headers, std::vector<char>& body_out,
                const std::wstring* resp_header_name, std::string* resp_header_out, int timeout_ms)
    {
        if (!sess.Valid())
            return 0;

        // Always: the agent has no way to send a request in plain text.
        HINTERNET req = WinHttpOpenRequest(sess.connect, L"GET", path.c_str(), nullptr, WINHTTP_NO_REFERER, WINHTTP_DEFAULT_ACCEPT_TYPES,
                                           WINHTTP_FLAG_SECURE);
        if (!req)
            return 0;

        if (!extra_headers.empty())
            WinHttpAddRequestHeaders(req, extra_headers.c_str(), static_cast<DWORD>(-1L), WINHTTP_ADDREQ_FLAG_ADD);

        // Set on the request handle itself: it is the handle WinHttpSendRequest/ReceiveResponse use,
        // so the values apply regardless of what the session or connect handle carries.
        if (timeout_ms > 0)
            WinHttpSetTimeouts(req, timeout_ms, timeout_ms, timeout_ms, timeout_ms);

        // WINHTTP_OPTION_SECURITY_FLAGS must be set on the request handle, not the session.
        if (sess.allow_untrusted)
        {
            DWORD sec_flags = SECURITY_FLAG_IGNORE_UNKNOWN_CA | SECURITY_FLAG_IGNORE_CERT_DATE_INVALID |
                              SECURITY_FLAG_IGNORE_CERT_CN_INVALID | SECURITY_FLAG_IGNORE_CERT_WRONG_USAGE;
            WinHttpSetOption(req, WINHTTP_OPTION_SECURITY_FLAGS, &sec_flags, sizeof(sec_flags));
        }

        bool sent = WinHttpSendRequest(req, WINHTTP_NO_ADDITIONAL_HEADERS, 0, WINHTTP_NO_REQUEST_DATA, 0, 0, 0) &&
                    WinHttpReceiveResponse(req, nullptr);

        int status = 0;
        if (sent)
        {
            DWORD status_code = 0, cb = sizeof(DWORD);
            if (WinHttpQueryHeaders(req, WINHTTP_QUERY_STATUS_CODE | WINHTTP_QUERY_FLAG_NUMBER, WINHTTP_HEADER_NAME_BY_INDEX, &status_code, &cb, WINHTTP_NO_HEADER_INDEX))
                status = static_cast<int>(status_code);

            if (status == 200)
            {
                // Read optional named response header.
                if (resp_header_name && resp_header_out)
                {
                    DWORD hdr_size = 0;
                    WinHttpQueryHeaders(req, WINHTTP_QUERY_CUSTOM, resp_header_name->c_str(), WINHTTP_NO_OUTPUT_BUFFER, &hdr_size, WINHTTP_NO_HEADER_INDEX);
                    if (GetLastError() == ERROR_INSUFFICIENT_BUFFER)
                    {
                        std::wstring wval(hdr_size / sizeof(wchar_t), L'\0');
                        if (WinHttpQueryHeaders(req, WINHTTP_QUERY_CUSTOM, resp_header_name->c_str(), wval.data(), &hdr_size, WINHTTP_NO_HEADER_INDEX))
                        {
                            // strip null terminator that WinHttp appends
                            while (!wval.empty() && wval.back() == L'\0')
                                wval.pop_back();
                            const int n = WideCharToMultiByte(CP_UTF8, 0, wval.c_str(), -1, nullptr, 0, nullptr, nullptr);
                            if (n > 0)
                            {
                                std::string s(static_cast<std::size_t>(n - 1), '\0');
                                WideCharToMultiByte(CP_UTF8, 0, wval.c_str(), -1, s.data(), n, nullptr, nullptr);
                                *resp_header_out = std::move(s);
                            }
                        }
                    }
                }

                // Stream the body.
                DWORD avail = 0;
                while (WinHttpQueryDataAvailable(req, &avail) && avail > 0)
                {
                    const std::size_t off = body_out.size();
                    body_out.resize(off + avail);
                    DWORD read = 0;
                    if (!WinHttpReadData(req, body_out.data() + off, avail, &read))
                    {
                        body_out.resize(off);
                        break;
                    }
                    body_out.resize(off + read);
                }
            }
        }

        WinHttpCloseHandle(req);
        return status;
    }
} // namespace hsm::agent
