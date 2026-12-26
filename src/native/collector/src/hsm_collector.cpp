#include "hsm_collector/hsm_collector.h"

#include "cpu_top.hpp"                               // per-process CPU sampling (#1179; _WIN32 only for WindowsCpuSampler)
#include "double_format.hpp"                         // .NET shortest round-trip double text (#1426)
#include "network_speed.hpp"                         // per-interface network speed sampling (#1189; _WIN32 only for WindowsNetworkSampler)
#include "tcp_connection_stats.hpp"                  // TCP connection failure rate sampling (_WIN32 only for WindowsTcpFailureSampler)
#include "windows_info.hpp"                          // Windows OS-info readers (#1189 follow-up; _WIN32 only for ReadWindowsInfo)
#include "platform/hsm_linux_metric_sources.hpp"     // Linux /proc + statvfs metric-source factory (#1414; __linux__ only)
#include "platform/hsm_windows_metric_sources.hpp"   // Windows PDH metric-source factory (#1164; _WIN32 only)
#include "hsm_scheduled_task.hpp"                    // InvokeIsolated + the periodic ScheduledTask
#include "tables/hsm_table_pipeline.hpp"             // table sensors (#1848): in every build, packing with HSM_COLLECTOR_TABLES
#include "tables/hsm_table_test_seams.hpp"           // their test-only seams (not in the public header)
#include "large_files/hsm_large_files.hpp"           // large file values (#1887): in every build, uploads with HSM_COLLECTOR_LARGE_FILES
#include "large_files/hsm_large_file_test_seams.hpp" // their test-only seams
#if defined(HSM_COLLECTOR_LARGE_FILES)
#include "large_files/hsm_large_file_mask.hpp"
#include "large_files/hsm_large_file_platform.hpp"
#include "large_files/hsm_large_file_state.hpp"
#if defined(HSM_COLLECTOR_LARGE_FILES)
#include <nlohmann/json.hpp>
#endif
#endif

#include <algorithm>
#include <atomic>
#include <charconv>
#include <chrono>
#include <cctype>
#include <cmath>
#include <cstddef>
#include <cstdio>
#include <cstring>
#include <ctime>
#include <condition_variable>
#include <cstdint>
#include <deque>
#include <exception>
#include <filesystem>
#include <fstream>
#include <iomanip>
#include <functional>
#include <initializer_list>
#include <limits>
#include <memory>
#include <mutex>
#include <optional>
#include <random>
#include <sstream>
#include <string>
#include <thread>
#include <unordered_map>
#include <unordered_set>
#include <utility>
#include <vector>

#if defined(HSM_COLLECTOR_HTTP)
#include "hsm_http_endpoints.hpp"
#include "hsm_http_transport.hpp"
#include "hsm_session_transport.hpp"
#include "hsm_ws_connection.hpp"
// The answer to a log folder report (#2118 part 4) lists the commands the server refused by path.
#include <nlohmann/json.hpp>
#if defined(HSM_COLLECTOR_TABLES)
#include "tables/hsm_session_table_channel.hpp" // the table connection of the session (#1848)
#endif
#endif

namespace
{
    constexpr size_t MaxCommentLength = 1024;

    // Operative size limit for hsm_sensor_add_file_from_path: the managed FileSensor.SendFile rejects
    // files larger than FileSensorOptions.MaxFileSizeBytes, which DEFAULTS to 10 MiB (clamped to the
    // 128 MiB MaxAllowedFileSizeBytes ceiling). The native file sensor exposes no per-sensor max yet,
    // so it enforces the managed default. The file is buffered in memory and its wire array expands
    // ~4x, so the cap is also the OOM guard.
    constexpr uint64_t MaxFileSensorBytes = 10ull * 1024 * 1024;

    // Splits a filesystem path into file stem + extension, mirroring the managed FileSensor.SendFile
    // (Path.GetFileNameWithoutExtension + FileInfo.Extension.TrimStart('.')).
    void SplitFileStemExtension(const std::string& file_path, std::string& stem, std::string& extension)
    {
        const auto sep = file_path.find_last_of("/\\");
        const std::string file_name = sep == std::string::npos ? file_path : file_path.substr(sep + 1);
        const auto dot = file_name.find_last_of('.');
        if (dot == std::string::npos)
        {
            stem = file_name;
            extension.clear();
        }
        else
        {
            stem = file_name.substr(0, dot);
            extension = file_name.substr(dot + 1);
        }
    }

    // Full lifecycle state machine (overview.md "Lifecycle"), mirroring the managed
    // CollectorStatus: Stopped -> Starting -> Running -> Stopping -> Stopped, and
    // Any-except-Disposed -> Disposed (terminal). Starting/Stopping are transient —
    // they are only observable from another thread while Start()/Stop() runs.
    enum class CollectorState
    {
        Stopped,
        Starting,
        Running,
        Stopping,
        Disposed,
    };

    const char* StateName(CollectorState state)
    {
        switch (state)
        {
        case CollectorState::Stopped:
            return "Stopped";
        case CollectorState::Starting:
            return "Starting";
        case CollectorState::Running:
            return "Running";
        case CollectorState::Stopping:
            return "Stopping";
        case CollectorState::Disposed:
            return "Disposed";
        }
        return "Unknown";
    }

    hsm_collector_status_t ToPublicStatus(CollectorState state)
    {
        switch (state)
        {
        case CollectorState::Stopped:
            return HSM_COLLECTOR_STATUS_STOPPED;
        case CollectorState::Starting:
            return HSM_COLLECTOR_STATUS_STARTING;
        case CollectorState::Running:
            return HSM_COLLECTOR_STATUS_RUNNING;
        case CollectorState::Stopping:
            return HSM_COLLECTOR_STATUS_STOPPING;
        case CollectorState::Disposed:
            return HSM_COLLECTOR_STATUS_DISPOSED;
        }

        return HSM_COLLECTOR_STATUS_STOPPED;
    }

    // A registered lifecycle observer (portable ILifecycleListener). The callback is
    // invoked exception-isolated; user_data must outlive the collector.
    struct LifecycleListener
    {
        hsm_lifecycle_callback_t callback;
        void* user_data;
    };

    // One deduplicated error message: how many occurrences have been collapsed since
    // the last emit, and the system-clock time of that emit (for window expiry).
    struct DedupEntry
    {
        int64_t suppressed;
        int64_t last_logged_ms;
    };

    std::string CopyString(const char* value)
    {
        return value == nullptr ? std::string{} : std::string{ value };
    }

    std::string TrimComment(std::string comment)
    {
        if (comment.size() > MaxCommentLength)
            comment.resize(MaxCommentLength);

        return comment;
    }

    std::string TrimSlashes(const std::string& value)
    {
        const auto first = value.find_first_not_of('/');
        if (first == std::string::npos)
            return std::string{};

        const auto last = value.find_last_not_of('/');
        return value.substr(first, last - first + 1);
    }

    bool IsBlank(const std::string& value)
    {
        return std::all_of(value.begin(), value.end(), [](unsigned char ch) { return std::isspace(ch) != 0; });
    }

    bool IsValidPath(const char* value)
    {
        if (value == nullptr)
            return false;

        return !IsBlank(TrimSlashes(CopyString(value)));
    }

    bool IsValidStatus(hsm_sensor_status_t status)
    {
        switch (status)
        {
        case HSM_SENSOR_STATUS_OFF_TIME:
        case HSM_SENSOR_STATUS_OK:
        case HSM_SENSOR_STATUS_WARNING:
        case HSM_SENSOR_STATUS_ERROR:
            return true;
        default:
            return false;
        }
    }

    // Internal conformance-format escaping (the conformance corpus' own text convention, NOT the
    // real .NET wire). Quote is the short \", non-ASCII passes through verbatim. The shared corpus
    // pins this exact shape across both drivers; do NOT change it. The real System.Text.Json wire
    // escaping lives in EscapeJsonWire below.
    std::string EscapeJson(const std::string& value)
    {
        std::ostringstream output;
        output << std::hex << std::setfill('0');

        for (const auto ch : value)
        {
            const auto byte = static_cast<unsigned char>(ch);

            switch (ch)
            {
            case '\\':
                output << "\\\\";
                break;
            case '"':
                output << "\\\"";
                break;
            case '\b':
                output << "\\b";
                break;
            case '\f':
                output << "\\f";
                break;
            case '\n':
                output << "\\n";
                break;
            case '\r':
                output << "\\r";
                break;
            case '\t':
                output << "\\t";
                break;
            default:
                if (byte < 0x20)
                    output << "\\u" << std::setw(4) << static_cast<int>(byte);
                else
                    output << ch;
                break;
            }
        }

        return output.str();
    }

    void AppendUnicodeEscape(std::ostringstream& output, unsigned int code_unit)
    {
        // Four-digit UPPERCASE hex, matching System.Text.Json (e.g. "<", "é").
        output << "\\u" << std::setw(4) << (code_unit & 0xFFFFu);
    }

    // The exact set of ASCII chars that System.Text.Json's DEFAULT JavaScriptEncoder escapes as
    // \uXXXX (observed by serializing every code point through the real HttpRequest<T> options;
    // see WireFormatGoldenLockTests escaping cases). Note '"' is " here, NOT the short \".
    bool NeedsAsciiUnicodeEscape(unsigned char b)
    {
        switch (b)
        {
        case 0x22: // "
        case 0x26: // &
        case 0x27: // '
        case 0x2B: // +
        case 0x3C: // <
        case 0x3E: // >
        case 0x60: // `
        case 0x7F: // DEL
            return true;
        default:
            return false;
        }
    }

    // Byte-identical to System.Text.Json's default encoder: short escapes for \\ \b \t \n \f \r;
    // everything else that must escape (the HTML-sensitive ASCII set, all other controls, DEL, and
    // every non-ASCII code point) becomes \uXXXX in UTF-16 (surrogate pairs for astral planes),
    // uppercase hex. The double quote is " (not \"). Input is UTF-8; malformed sequences emit
    // the replacement character U+FFFD so the serializer never produces invalid JSON. Used by the
    // real-wire BuildWire* serializers; the internal-format EscapeJson above is a different shape.
    std::string EscapeJsonWire(const std::string& value)
    {
        std::ostringstream output;
        output << std::hex << std::uppercase << std::setfill('0');

        const size_t n = value.size();
        for (size_t i = 0; i < n;)
        {
            const unsigned char b = static_cast<unsigned char>(value[i]);

            switch (b)
            {
            case '\\':
                output << "\\\\";
                ++i;
                continue;
            case '\b':
                output << "\\b";
                ++i;
                continue;
            case '\t':
                output << "\\t";
                ++i;
                continue;
            case '\n':
                output << "\\n";
                ++i;
                continue;
            case '\f':
                output << "\\f";
                ++i;
                continue;
            case '\r':
                output << "\\r";
                ++i;
                continue;
            default:
                break;
            }

            if (b < 0x80)
            {
                if (b < 0x20 || NeedsAsciiUnicodeEscape(b))
                    AppendUnicodeEscape(output, b);
                else
                    output << static_cast<char>(b);
                ++i;
                continue;
            }

            // Decode one UTF-8 code point.
            unsigned int cp = 0;
            size_t len = 0;
            if ((b & 0xE0) == 0xC0)
            {
                cp = b & 0x1Fu;
                len = 2;
            }
            else if ((b & 0xF0) == 0xE0)
            {
                cp = b & 0x0Fu;
                len = 3;
            }
            else if ((b & 0xF8) == 0xF0)
            {
                cp = b & 0x07u;
                len = 4;
            }
            else
            {
                AppendUnicodeEscape(output, 0xFFFD);
                ++i;
                continue;
            }

            if (i + len > n)
            {
                AppendUnicodeEscape(output, 0xFFFD);
                i = n;
                continue;
            }

            bool ok = true;
            for (size_t k = 1; k < len; ++k)
            {
                const unsigned char cont = static_cast<unsigned char>(value[i + k]);
                if ((cont & 0xC0) != 0x80)
                {
                    ok = false;
                    break;
                }
                cp = (cp << 6) | (cont & 0x3Fu);
            }

            if (!ok)
            {
                AppendUnicodeEscape(output, 0xFFFD);
                ++i;
                continue;
            }

            i += len;

            if (cp <= 0xFFFF)
            {
                AppendUnicodeEscape(output, cp);
            }
            else
            {
                cp -= 0x10000;
                AppendUnicodeEscape(output, 0xD800 + (cp >> 10));
                AppendUnicodeEscape(output, 0xDC00 + (cp & 0x3FF));
            }
        }

        return output.str();
    }

    int64_t UnixTimeMilliseconds()
    {
        const auto now = std::chrono::system_clock::now().time_since_epoch();
        return std::chrono::duration_cast<std::chrono::milliseconds>(now).count();
    }

    // .NET System.Text.Json (net8/Core) ISO-8601 UTC: "yyyy-MM-ddTHH:mm:ss[.fff]Z" with the
    // fraction trimmed to its minimal non-zero digits (no fraction when zero), e.g.
    // "2026-06-16T12:00:00Z" and "2026-06-16T12:00:00.123Z". Native payload time is
    // unix-millisecond precision, so the fraction is at most three digits. (#1096 wire contract.)
    std::string IsoUtcFromUnixMs(int64_t unix_ms)
    {
        // Floored division so a pre-epoch (negative) input still yields millis in [0,999] and a
        // correctly floored second, instead of C++ truncate-toward-zero producing a negative
        // remainder and an off-by-one second. Production times are post-epoch; this only matters
        // for the manual-clock test seam.
        int64_t secs64 = unix_ms / 1000;
        int64_t millis64 = unix_ms % 1000;
        if (millis64 < 0)
        {
            millis64 += 1000;
            --secs64;
        }

        const std::time_t secs = static_cast<std::time_t>(secs64);
        const int millis = static_cast<int>(millis64);

        std::tm tm{};
#if defined(_WIN32)
        const bool ok = gmtime_s(&tm, &secs) == 0;
#else
        const bool ok = gmtime_r(&secs, &tm) != nullptr;
#endif
        // Out-of-range second: fail loudly with a distinctive, well-formed sentinel rather than
        // silently emitting a zero-initialized "0000-..." timestamp.
        if (!ok)
            return "0001-01-01T00:00:00Z";

        char buf[40];
        std::snprintf(
            buf, sizeof(buf), "%04d-%02d-%02dT%02d:%02d:%02d",
            tm.tm_year + 1900, tm.tm_mon + 1, tm.tm_mday, tm.tm_hour, tm.tm_min, tm.tm_sec);

        std::string result(buf);
        if (millis != 0)
        {
            char frac[8];
            std::snprintf(frac, sizeof(frac), "%03d", millis);
            std::string f(frac);
            while (f.size() > 1 && f.back() == '0')
                f.pop_back();
            result += '.';
            result += f;
        }

        result += 'Z';
        return result;
    }

    // "dd/MM/yyyy HH:mm:ss" in UTC — the managed SensorBase.DefaultTimeFormat used by
    // ProductVersionSensor for its "Start:"/"Stop:" comments (#1433). Separators are the
    // invariant '/' and ':' the managed side renders on an invariant/en-US host.
    std::string MarkerTimeFromUnixMs(int64_t unix_ms)
    {
        // Floored division, same as IsoUtcFromUnixMs, so a pre-epoch (negative) input still yields a
        // correctly floored second instead of C++ truncate-toward-zero. Unlike that function this one
        // renders no fraction, so there is no millisecond remainder to fix up.
        int64_t secs64 = unix_ms / 1000;
        if (unix_ms % 1000 < 0)
            --secs64;

        const std::time_t secs = static_cast<std::time_t>(secs64);

        std::tm tm{};
#if defined(_WIN32)
        const bool ok = gmtime_s(&tm, &secs) == 0;
#else
        const bool ok = gmtime_r(&secs, &tm) != nullptr;
#endif
        // Out-of-range second: emit a well-formed sentinel rather than a zero-initialized tm.
        if (!ok)
            return "01/01/0001 00:00:00";

        // Sized for the worst case gcc's -Wformat-truncation assumes: six unbounded ints.
        char buf[80];
        std::snprintf(
            buf, sizeof(buf), "%02d/%02d/%04d %02d:%02d:%02d",
            tm.tm_mday, tm.tm_mon + 1, tm.tm_year + 1900, tm.tm_hour, tm.tm_min, tm.tm_sec);

        return std::string(buf);
    }

    // .NET Version.ToString(): "major.minor[.build[.revision]]". A trailing component is emitted
    // only when present (>= 0) and only if every earlier optional component is present too — a
    // revision without a build cannot exist (Version forbids it), so build < 0 drops revision.
    std::string VersionString(int32_t major, int32_t minor, int32_t build, int32_t revision)
    {
        std::string text = std::to_string(major) + "." + std::to_string(minor);
        if (build >= 0)
        {
            text += "." + std::to_string(build);
            if (revision >= 0)
                text += "." + std::to_string(revision);
        }
        return text;
    }

    // .NET TimeSpan "c" (constant/invariant) format: "[-][d.]hh:mm:ss[.fffffff]". The day part is
    // omitted when zero; the fraction is present only when non-zero and is ALWAYS seven digits
    // (100-ns ticks, not trimmed — unlike the ISO time fraction). Input is .NET ticks (100 ns).
    // (#1096 §15 wire contract for TimeSpan sensor values.)
    std::string TimeSpanCFormat(int64_t ticks)
    {
        constexpr uint64_t per_second = 10000000ull;
        constexpr uint64_t per_minute = 60ull * per_second;
        constexpr uint64_t per_hour = 60ull * per_minute;
        constexpr uint64_t per_day = 24ull * per_hour;

        std::string sign;
        // Magnitude in uint64_t: negating ticks as int64_t would be UB for INT64_MIN, which is a
        // legal value here (TimeSpan.MinValue.Ticks == Int64.MinValue). Two's-complement magnitude
        // via unsigned arithmetic is well-defined for the whole range.
        uint64_t total;
        if (ticks < 0)
        {
            sign = "-";
            total = 0ull - static_cast<uint64_t>(ticks);
        }
        else
        {
            total = static_cast<uint64_t>(ticks);
        }

        const uint64_t days = total / per_day;
        total %= per_day;
        const uint64_t hours = total / per_hour;
        total %= per_hour;
        const uint64_t minutes = total / per_minute;
        total %= per_minute;
        const uint64_t seconds = total / per_second;
        const uint64_t fraction = total % per_second;

        char buf[32];
        std::snprintf(
            buf, sizeof(buf), "%02llu:%02llu:%02llu",
            static_cast<unsigned long long>(hours), static_cast<unsigned long long>(minutes),
            static_cast<unsigned long long>(seconds));

        std::string result = sign;
        if (days > 0)
            result += std::to_string(days) + ".";
        result += buf;
        if (fraction > 0)
        {
            char frac[16];
            std::snprintf(frac, sizeof(frac), "%07llu", static_cast<unsigned long long>(fraction));
            result += ".";
            result += frac;
        }

        return result;
    }

    // Real .NET wire JSON for a single value DTO (#1096 §15). Byte-identical to net8
    // System.Text.Json output: property order is most-derived-first then base-last with Type
    // first (Type, Value, Comment, Time, Status, Key, Path); Comment null is emitted as `null`;
    // the obsolete Key is always `null`; Time is ISO-8601 Z. `value_json` is pre-formatted by
    // the caller (DoubleJson for doubles, quoted+escaped for strings/timespan/version, bare for
    // ints/bools/enum). Used by the transport in #1096 PR2; the legacy BuildValueJson stays for
    // the behavior corpus.
    std::string BuildWireValueJson(
        hsm_sensor_type_t type,
        const std::string& value_json,
        const std::string& comment,
        bool comment_is_null,
        hsm_sensor_status_t status,
        int64_t time_ms,
        const std::string& path)
    {
        std::ostringstream json;
        json << "{\"Type\":" << static_cast<int>(type)
             << ",\"Value\":" << value_json
             << ",\"Comment\":" << (comment_is_null ? std::string("null") : ("\"" + EscapeJsonWire(comment) + "\""))
             << ",\"Time\":\"" << IsoUtcFromUnixMs(time_ms) << "\""
             << ",\"Status\":" << static_cast<int>(status)
             << ",\"Key\":null"
             << ",\"Path\":\"" << EscapeJsonWire(path) << "\"}";
        return json.str();
    }

#if defined(HSM_COLLECTOR_HTTP)
    // True when `text` (UTF-8) is empty or consists only of the characters .NET's
    // char.IsWhiteSpace accepts, so that string.IsNullOrWhiteSpace in the managed collector and this
    // agree on the same bytes: U+0009..U+000D, U+0020, U+0085, U+00A0, U+1680, U+2000..U+200A,
    // U+2028, U+2029, U+202F, U+205F, U+3000. Matched as their UTF-8 byte sequences; anything else,
    // an invalid sequence included, is not whitespace.
    bool IsWhiteSpaceOnlyUtf8(const std::string& text)
    {
        const auto byte = [&](size_t at) { return at < text.size() ? static_cast<unsigned char>(text[at]) : 0u; };

        size_t at = 0;
        while (at < text.size())
        {
            const unsigned b0 = byte(at);
            if (b0 == 0x20 || (b0 >= 0x09 && b0 <= 0x0D))
            {
                at += 1;
                continue;
            }

            const unsigned b1 = byte(at + 1);
            if (b0 == 0xC2 && (b1 == 0x85 || b1 == 0xA0))
            {
                at += 2;
                continue;
            }

            const unsigned b2 = byte(at + 2);
            // U+1680
            const bool ogham = b0 == 0xE1 && b1 == 0x9A && b2 == 0x80;
            // U+2000..U+200A, U+2028, U+2029, U+202F
            const bool general = b0 == 0xE2 && b1 == 0x80 && ((b2 >= 0x80 && b2 <= 0x8A) || b2 == 0xA8 || b2 == 0xA9 || b2 == 0xAF);
            // U+205F
            const bool math = b0 == 0xE2 && b1 == 0x81 && b2 == 0x9F;
            // U+3000
            const bool ideographic = b0 == 0xE3 && b1 == 0x80 && b2 == 0x80;
            if (!ogham && !general && !math && !ideographic)
                return false;
            at += 3;
        }
        return true;
    }
#endif

    // .NET serializes List<byte> as a numeric JSON array ([104,105]), NOT base64 (#1096 §15).
    std::string ByteArrayJson(const std::string& content)
    {
        std::ostringstream array;
        array << '[';
        for (size_t i = 0; i < content.size(); ++i)
        {
            if (i != 0)
                array << ',';
            array << static_cast<int>(static_cast<unsigned char>(content[i]));
        }
        array << ']';
        return array.str();
    }

    // Real wire JSON for FileSensorValue: Type, Extension, Name, Value(byte array), Comment,
    // Time, Status, Key, Path (#1096 §15).
    std::string BuildWireFileJson(
        const std::string& extension,
        const std::string& name,
        const std::string& content_utf8,
        const std::string& comment,
        bool comment_is_null,
        hsm_sensor_status_t status,
        int64_t time_ms,
        const std::string& path)
    {
        std::ostringstream json;
        json << "{\"Type\":" << static_cast<int>(HSM_SENSOR_TYPE_FILE)
             << ",\"Extension\":\"" << EscapeJsonWire(extension) << "\""
             << ",\"Name\":\"" << EscapeJsonWire(name) << "\""
             << ",\"Value\":" << ByteArrayJson(content_utf8)
             << ",\"Comment\":" << (comment_is_null ? std::string("null") : ("\"" + EscapeJsonWire(comment) + "\""))
             << ",\"Time\":\"" << IsoUtcFromUnixMs(time_ms) << "\""
             << ",\"Status\":" << static_cast<int>(status)
             << ",\"Key\":null"
             << ",\"Path\":\"" << EscapeJsonWire(path) << "\"}";
        return json.str();
    }

    // Monotonic clock for periodic scheduling and rate elapsed-time math (mirrors the C#
    // collector's Stopwatch-based scheduler/rate sensor; wall-clock jumps must not skew rates).
    int64_t SteadyMilliseconds()
    {
        const auto now = std::chrono::steady_clock::now().time_since_epoch();
        return std::chrono::duration_cast<std::chrono::milliseconds>(now).count();
    }

    // Injectable clock seam (issue #1095 §13). The collector reads time for periodic
    // scheduling through this so a test can drive virtual time; the default RealClock
    // leaves production behavior unchanged. Only the scheduler / periodic-due path is
    // routed through it — payload timestamps and bar alignment keep the real wall clock
    // (there are no conformance time-control verbs, by design — see the spike journal).
    class Clock
    {
    public:
        virtual ~Clock() = default;
        virtual int64_t SteadyNowMs() const = 0;
        virtual int64_t SystemNowMs() const = 0;
    };

    class RealClock : public Clock
    {
    public:
        int64_t SteadyNowMs() const override
        {
            return SteadyMilliseconds();
        }
        int64_t SystemNowMs() const override
        {
            return UnixTimeMilliseconds();
        }
    };

    class ManualClock : public Clock
    {
    public:
        explicit ManualClock(int64_t steady = 0, int64_t system = 0)
            : steady_(steady), system_(system)
        {
        }
        int64_t SteadyNowMs() const override
        {
            return steady_.load();
        }
        int64_t SystemNowMs() const override
        {
            return system_.load();
        }
        void AdvanceMs(int64_t delta)
        {
            steady_ += delta;
            system_ += delta;
        }

    private:
        std::atomic<int64_t> steady_;
        std::atomic<int64_t> system_;
    };

    // InvokeIsolated and ScheduledTask live in hsm_scheduled_task.hpp: the table pipeline's tick
    // (src/tables/) is a second ScheduledTask on the collector's clock.
    using hsm::collector::detail::InvokeIsolated;
    using hsm::collector::detail::ScheduledTask;

    // Built-in rolling file logger (parity with the managed NLog default sink). A background thread
    // drains a queue and appends formatted lines to <dir>/DataCollector_<UTC-date>.txt (every level at
    // or above min_level) and <dir>/DataCollector_error_<UTC-date>.txt (errors only), rolling when the
    // UTC date changes. Enqueue never blocks the caller (the file write happens on the worker); the
    // destructor drains the remaining queue before joining so shutdown logs are not lost. The worker
    // touches only this object (files/queue), never the collector, so it is free of the teardown races
    // the collector's own threads have to guard against.
    class FileLogger
    {
    public:
        FileLogger(std::string directory, hsm_log_level_t min_level)
            : directory_(std::move(directory)), min_level_(min_level)
        {
            std::error_code ec;
            std::filesystem::create_directories(directory_, ec); // best-effort; the file open() is the real gate
            worker_ = std::thread([this] { Run(); });
        }

        FileLogger(const FileLogger&) = delete;
        FileLogger& operator=(const FileLogger&) = delete;

        ~FileLogger()
        {
            {
                std::lock_guard<std::mutex> guard(mutex_);
                stop_ = true;
            }
            cv_.notify_all();
            if (worker_.joinable())
                worker_.join();
        }

        // Non-blocking: stamps wall-clock time (logging uses real time, not the collector's swappable
        // clock) and hands off to the worker. Dropped silently once stopping.
        void Enqueue(hsm_log_level_t level, const std::string& message)
        {
            {
                std::lock_guard<std::mutex> guard(mutex_);
                if (stop_)
                    return;
                queue_.push_back(Entry{ level, message, UnixTimeMilliseconds() });
            }
            cv_.notify_one();
        }

    private:
        struct Entry
        {
            hsm_log_level_t level;
            std::string message;
            int64_t unix_ms;
        };

        void Run()
        {
            std::string open_date;
            std::ofstream all_file;
            std::ofstream err_file;

            std::unique_lock<std::mutex> lock(mutex_);
            for (;;)
            {
                cv_.wait(lock, [this] { return stop_ || !queue_.empty(); });

                std::deque<Entry> batch;
                batch.swap(queue_);
                const bool stopping = stop_;
                lock.unlock();

                for (const auto& e : batch)
                {
                    const std::string date = FormatUtc(e.unix_ms, "%Y-%m-%d");
                    if (date != open_date)
                    {
                        open_date = date;
                        all_file.close();
                        err_file.close();
                        all_file.open(directory_ + "/DataCollector_" + date + ".txt", std::ios::app);
                        err_file.open(directory_ + "/DataCollector_error_" + date + ".txt", std::ios::app);
                    }

                    const std::string line =
                        FormatUtc(e.unix_ms, "%Y-%m-%d %H:%M:%S") + "|" + LevelName(e.level) + "| " + e.message + "\n";
                    if (e.level >= min_level_ && all_file.is_open())
                        all_file << line;
                    if (e.level == HSM_LOG_LEVEL_ERROR && err_file.is_open())
                        err_file << line;
                }

                if (all_file.is_open())
                    all_file.flush();
                if (err_file.is_open())
                    err_file.flush();

                lock.lock();
                if (stopping && queue_.empty())
                    break;
            }
        }

        static const char* LevelName(hsm_log_level_t level)
        {
            switch (level)
            {
            case HSM_LOG_LEVEL_DEBUG:
                return "DEBUG";
            case HSM_LOG_LEVEL_INFO:
                return "INFO";
            default:
                return "ERROR";
            }
        }

        // UTC strftime of a unix-ms instant; a sentinel on an out-of-range second (mirrors the wire ISO
        // helper) so a bad clock never yields a "0000-" file name.
        static std::string FormatUtc(int64_t unix_ms, const char* fmt)
        {
            std::time_t secs = static_cast<std::time_t>(unix_ms / 1000);
            std::tm tm{};
#if defined(_WIN32)
            const bool ok = gmtime_s(&tm, &secs) == 0;
#else
            const bool ok = gmtime_r(&secs, &tm) != nullptr;
#endif
            if (!ok)
                return "0001-01-01";
            char buf[40];
            const size_t n = std::strftime(buf, sizeof(buf), fmt, &tm);
            return std::string(buf, n);
        }

        std::string directory_;
        hsm_log_level_t min_level_;
        std::mutex mutex_;
        std::condition_variable cv_;
        std::deque<Entry> queue_;
        bool stop_ = false;
        std::thread worker_;
    };

    // .NET Core shortest round-trip double text. The implementation lives in double_format.hpp
    // so the prediction sensor's comment (disk_prediction.hpp) renders numbers identically (#1426).
    // A non-finite value is written as the quoted named literal ("NaN", "Infinity", "-Infinity"),
    // byte-for-byte what the managed serializer emits with AllowNamedFloatingPointLiterals — a bare
    // NaN/Infinity token would not be JSON. Validated sample values are always finite; this covers
    // derived numbers (a bar Mean whose sum overflowed near DBL_MAX).
    std::string DoubleJson(double value)
    {
        if (!std::isfinite(value))
            return "\"" + hsm::collector::DoubleToInvariantString(value) + "\"";
        return hsm::collector::DoubleToInvariantString(value);
    }

    struct EnumOptionData
    {
        int32_t key = 0;
        std::string value;
        int32_t color = 0;
        std::string description;
    };

    // ---- Alert model (mirrors HSMDataCollector.Alerts -> AlertUpdateRequest) -------------------
    // One condition; Target.Value is omitted (serialized null) for a LastValue target.
    struct AlertConditionData
    {
        hsm_alert_combination_t combination = HSM_ALERT_COMBINATION_AND;
        hsm_alert_property_t property = HSM_ALERT_PROP_VALUE;
        hsm_alert_operation_t operation = HSM_ALERT_OP_EQUAL;
        hsm_alert_target_type_t target_type = HSM_ALERT_TARGET_CONST;
        bool target_is_null = true;
        std::string target_value;
    };

    // A built alert. Mirrors AlertUpdateRequest field-by-field. has_* flags distinguish an unset
    // (null on the wire) value from a present one. inactivity is the TTL-alert window only (it is
    // not an AlertUpdateRequest field; it feeds AddOrUpdate.TTLs in ticks).
    struct AlertData
    {
        hsm_alert_kind_t kind = HSM_ALERT_KIND_INSTANT;
        std::vector<AlertConditionData> conditions;
        // A SpecialAlertCondition (IfInactivityPeriodIs) builds its action with a NULL conditions list
        // (SpecialAlertAction : base(null, null)), so its wire Conditions is `null`, not `[]`. Data
        // alerts always carry a real list. Set by the default-sensor catalog's TTL alert.
        bool conditions_is_null = false;
        int status = HSM_SENSOR_STATUS_OK; // SensorStatus; managed AlertAction default is Ok
        hsm_alert_destination_mode_t destination = HSM_ALERT_DESTINATION_FROM_PARENT;
        bool has_template = false;
        std::string template_text;
        bool has_icon = false;
        std::string icon; // raw UTF-8; EscapeJsonWire turns non-ASCII into \uXXXX like System.Text.Json
        bool is_disabled = false;
        bool has_confirmation = false;
        int64_t confirmation_ms = 0;
        bool has_scheduled_time = false;
        int64_t scheduled_time_unix_ms = 0;
        // Pre-formatted ISO-8601-Z override for the scheduled time. The default-sensor catalog
        // (#1099) schedules at DateTime(0001-01-01T12:00:00Z), which predates the unix epoch and
        // cannot round-trip through gmtime_s (Windows rejects a negative time_t); set this verbatim
        // string instead. Takes precedence over scheduled_time_unix_ms when present.
        bool has_scheduled_time_iso = false;
        std::string scheduled_time_iso;
        bool has_repeat = false;
        hsm_alert_repeat_mode_t repeat = HSM_ALERT_REPEAT_HOURLY;
        bool has_instant_send = false;
        bool instant_send = false;
        bool has_inactivity = false;
        int64_t inactivity_ms = 0;
    };

    // Managed AlertIcon.ToUtf8() (IconExtensions.cs). Returns the raw UTF-8 emoji bytes; the wire
    // serializer escapes non-ASCII to \uXXXX (astral icons become UTF-16 surrogate pairs).
    std::string AlertIconUtf8(hsm_alert_icon_t icon)
    {
        switch (icon)
        {
        case HSM_ALERT_ICON_OK:
            return "\xE2\x9C\x85"; // U+2705 white heavy check mark
        case HSM_ALERT_ICON_WARNING:
            return "\xE2\x9A\xA0"; // U+26A0 warning sign
        case HSM_ALERT_ICON_ERROR:
            return "\xE2\x9D\x8C"; // U+274C cross mark
        case HSM_ALERT_ICON_PAUSE:
            return "\xE2\x8F\xB8"; // U+23F8 pause
        case HSM_ALERT_ICON_ARROW_UP:
            return "\xE2\xAC\x86"; // U+2B06 upwards arrow
        case HSM_ALERT_ICON_ARROW_DOWN:
            return "\xE2\xAC\x87"; // U+2B07 downwards arrow
        case HSM_ALERT_ICON_CLOCK:
            return "\xF0\x9F\x95\x90"; // U+1F550 clock face one oclock
        case HSM_ALERT_ICON_HOURGLASS:
            return "\xE2\x8C\x9B"; // U+231B hourglass
        default:
            return std::string();
        }
    }

    // Serialize one alert exactly as System.Text.Json renders AlertUpdateRequest (declaration
    // order; numeric enums; default encoder via EscapeJsonWire; ConfirmationPeriod is ticks =
    // ms*10000; ScheduledNotificationTime is ISO-8601-Z). The SAME text is embedded by both the
    // internal corpus registration and the wire registration, so the two never drift.
    std::string BuildAlertJson(const AlertData& alert)
    {
        std::ostringstream json;
        if (alert.conditions_is_null && alert.conditions.empty())
        {
            json << "{\"Conditions\":null";
        }
        else
        {
            json << "{\"Conditions\":[";
            for (size_t i = 0; i < alert.conditions.size(); ++i)
            {
                const auto& cond = alert.conditions[i];
                if (i > 0)
                    json << ",";
                json << "{\"Combination\":" << static_cast<int>(cond.combination)
                     << ",\"Operation\":" << static_cast<int>(cond.operation)
                     << ",\"Property\":" << static_cast<int>(cond.property)
                     << ",\"Target\":{\"Type\":" << static_cast<int>(cond.target_type)
                     << ",\"Value\":" << (cond.target_is_null ? std::string("null") : ("\"" + EscapeJsonWire(cond.target_value) + "\""))
                     << "}}";
            }
            json << "]";
        }
        json << ",\"Status\":" << alert.status
             << ",\"DestinationMode\":" << static_cast<int>(alert.destination)
             << ",\"Template\":" << (alert.has_template ? ("\"" + EscapeJsonWire(alert.template_text) + "\"") : "null")
             << ",\"Icon\":" << (alert.has_icon ? ("\"" + EscapeJsonWire(alert.icon) + "\"") : "null")
             << ",\"IsDisabled\":" << (alert.is_disabled ? "true" : "false")
             << ",\"ConfirmationPeriod\":" << (alert.has_confirmation ? std::to_string(alert.confirmation_ms * 10000) : "null")
             << ",\"ScheduledNotificationTime\":"
             << (alert.has_scheduled_time_iso
                     ? ("\"" + EscapeJsonWire(alert.scheduled_time_iso) + "\"")
                     : (alert.has_scheduled_time ? ("\"" + IsoUtcFromUnixMs(alert.scheduled_time_unix_ms) + "\"") : "null"))
             << ",\"ScheduledRepeatMode\":" << (alert.has_repeat ? std::to_string(static_cast<int>(alert.repeat)) : "null")
             << ",\"ScheduledInstantSend\":" << (alert.has_instant_send ? (alert.instant_send ? "true" : "false") : "null")
             << "}";
        return json.str();
    }

    // "[alert,alert,...]" or "null" when empty — matches a null vs populated List on the wire.
    // present_when_empty renders an empty-but-non-null managed list as "[]" (default-sensor alerts).
    std::string BuildAlertArrayJson(const std::vector<AlertData>& alerts, bool present_when_empty = false)
    {
        if (alerts.empty())
            return present_when_empty ? "[]" : "null";

        std::string text = "[";
        for (size_t i = 0; i < alerts.size(); ++i)
        {
            if (i > 0)
                text += ",";
            text += BuildAlertJson(alerts[i]);
        }
        text += "]";
        return text;
    }

    // Portable registration-option subset mirroring the managed sensor options
    // (registration_contract.hsmtest). has_description=false => "Description":null —
    // managed instant creates default to "", every other sensor family defaults to null.
    // Tri-state for a nullable bool wire field: Unset => null, else true/false. Fixed underlying
    // type so casting an untrusted ABI int (any value) is well-defined (-fsanitize=enum safe).
    enum class TriBool : int32_t
    {
        Unset = -1,
        False = 0,
        True = 1
    };

    // Mirrors the managed SensorLocation: where a non-computer sensor's path is anchored
    // (CalculateSystemPath). Module => ComputerName/Module/Path; Product => Path (root).
    enum class SensorLocation : int32_t
    {
        Module = 0,
        Product = 1
    };

    // DefaultAlertsOptions.LargeFiles (#1886, #1887): asks the server for the alert "new data has been received";
    // set only on the registration of a large-file sensor, never part of hsm_default_alerts_options_t.
    constexpr int64_t kLargeFilesAlertFlag = 4;

    struct RegistrationOptions
    {
        int64_t ttl_ms = 0;
        // Raw TTL ticks override (for sentinels like TimeSpan.MaxValue = Int64.MaxValue "never",
        // which cannot be expressed as whole milliseconds). Takes precedence over ttl_ms.
        bool has_ttl_ticks = false;
        int64_t ttl_ticks = 0;
        int32_t unit = -1;
        bool has_description = false;
        std::string description;
        bool has_enum_options = false;
        std::vector<EnumOptionData> enum_options;
        std::vector<AlertData> alerts;     // AddOrUpdate.Alerts (instant/bar data alerts)
        std::vector<AlertData> ttl_alerts; // AddOrUpdate.TtlAlerts (IfInactivityPeriodIs)
        // Default-sensor prototypes initialize a (possibly empty) Alerts list, so an alert-less
        // default sensor serializes "Alerts":[] — NOT null (which is what a user CreateXSensor with
        // no alerts emits, options.Alerts == null). This flag forces the empty-array rendering.
        bool has_alerts_list = false;

        // Generic SensorOptions surface (#1098 §6). has_*/Unset distinguish "emit null" from a value.
        bool has_keep_history = false;
        int64_t keep_history_ms = 0; // -> KeepHistory ticks
        bool has_self_destroy = false;
        int64_t self_destroy_ms = 0; // -> SelfDestroy ticks
        // Statistics and DisplayUnit are emitted by EVERY managed registration, not as null:
        // SensorOptions.Statistics is a non-nullable StatisticsOptions (default None=0), and the
        // typed-DisplayUnit ToApi overload renders Convert.ToInt32((TDisplayUnit?)null) == 0. So the
        // universal default here is 0 (not null). Bar/enum/service sensors override DisplayUnit to
        // null (their EnumSensorOptions/BarSensorOptions ToApi overloads emit null).
        bool has_display_unit = true;
        int32_t display_unit = 0;
        bool has_statistics = true;
        int32_t statistics = 0; // StatisticsOptions flags (EMA=1)
        TriBool aggregate_data = TriBool::Unset;
        TriBool enable_grafana = TriBool::Unset;
        // IsSingletonSensor on the wire is `singleton | is_computer_sensor` (ApiConverters): a computer
        // sensor always registers as a singleton. is_computer_sensor also drives CalculateSystemPath.
        TriBool is_singleton = TriBool::Unset;
        bool is_computer_sensor = false;
        SensorLocation sensor_location = SensorLocation::Module;
        // DefaultAlertsOptions bitmask (managed [Flags]: DisableTtl=1, DisableStatusChange=2); 0 => None.
        int64_t default_alert_options = 0;
        // AddOrUpdate.PreviousPaths (#1724): full product-relative paths the sensor was registered
        // under before. Empty => the member is omitted (wire and canonical text), exactly as the
        // managed collector omits a null list.
        std::vector<std::string> previous_paths;
    };

    // Prototype merge (DefaultPrototype.Merge): the identity fields (IsComputerSensor / SensorLocation
    // — and at the collector level Path / Type / ComputerName / Module) are PINNED by the prototype
    // and cannot be overridden; every metadata field takes the custom value when the caller set it,
    // else falls back to the prototype default (C# `custom?.X ?? prototype.X`). Returns the merged
    // options the sensor registers with.
    RegistrationOptions MergeRegistrationOptions(const RegistrationOptions& prototype, const RegistrationOptions& custom)
    {
        RegistrationOptions merged = prototype; // identity fields stay pinned to the prototype

        if (custom.ttl_ms > 0 || custom.has_ttl_ticks)
        {
            merged.ttl_ms = custom.ttl_ms;
            merged.has_ttl_ticks = custom.has_ttl_ticks;
            merged.ttl_ticks = custom.ttl_ticks;
        }
        if (custom.unit >= 0)
            merged.unit = custom.unit;
        if (custom.has_description)
        {
            merged.has_description = true;
            merged.description = custom.description;
        }
        if (custom.has_keep_history)
        {
            merged.has_keep_history = true;
            merged.keep_history_ms = custom.keep_history_ms;
        }
        if (custom.has_self_destroy)
        {
            merged.has_self_destroy = true;
            merged.self_destroy_ms = custom.self_destroy_ms;
        }
        if (custom.has_display_unit)
        {
            merged.has_display_unit = true;
            merged.display_unit = custom.display_unit;
        }
        if (custom.has_statistics)
        {
            merged.has_statistics = true;
            merged.statistics = custom.statistics;
        }
        if (custom.aggregate_data != TriBool::Unset)
            merged.aggregate_data = custom.aggregate_data;
        if (custom.enable_grafana != TriBool::Unset)
            merged.enable_grafana = custom.enable_grafana;
        if (custom.is_singleton != TriBool::Unset)
            merged.is_singleton = custom.is_singleton;
        if (!custom.alerts.empty())
            merged.alerts = custom.alerts;
        if (!custom.ttl_alerts.empty())
            merged.ttl_alerts = custom.ttl_alerts;

        return merged;
    }

    // IsSingletonSensor wire value = options.IsSingletonSensor | options.IsComputerSensor (nullable
    // bool OR: null|true=true, null|false=null). Returns "true"/"false"/"null".
    std::string SingletonWireText(const RegistrationOptions& options)
    {
        if (options.is_computer_sensor)
            return "true";
        if (options.is_singleton == TriBool::Unset)
            return "null";
        return options.is_singleton == TriBool::True ? "true" : "false";
    }

    std::string TriBoolWireText(TriBool value)
    {
        if (value == TriBool::Unset)
            return "null";
        return value == TriBool::True ? "true" : "false";
    }

    RegistrationOptions InstantRegistrationDefaults()
    {
        RegistrationOptions options;
        options.has_description = true;
        return options;
    }

    // Enum sensors register through EnumSensorOptions, whose ToApi overload emits DisplayUnit=null
    // (unlike the typed-instant overload's 0). Same instant Description default ("").
    RegistrationOptions EnumRegistrationDefaults()
    {
        RegistrationOptions options = InstantRegistrationDefaults();
        options.has_display_unit = false;
        return options;
    }

    // ---- Default-sensor catalog (#1099) -------------------------------------------------------
    // Each row mirrors a managed Prototypes/Collections/** prototype so the native catalog emits a
    // byte-identical AddOrUpdateSensorRequest. PINNED: path (category + name under .computer/.module),
    // SensorType, OriginalUnit, Statistics, KeepHistory, TTLs, AggregateData/EnableGrafana/Singleton,
    // EnumOptions, and the default alert(s). NOT pinned: Description — the managed originals
    // interpolate machine-specific data (process name, readable periods); the catalog emits a short
    // deterministic line instead (the golden lane overrides the managed Description to match).
    // The .NET-specific time-in-GC sensors are dropped; the Unix surface is the managed parity subset.

    // The fixed scheduled-notification stamp behind every managed ThenSendInstantHourlyScheduledNotification:
    // new DateTime(1, 1, 1, 12, 0, 0, DateTimeKind.Utc), AlertRepeatMode.Hourly, instantSend = true.
    constexpr const char* kDefaultScheduledTimeIso = "0001-01-01T12:00:00Z";

    // The inactivity period of the ".module/Service alive" TTL alert (#1666): 5 minutes, the
    // managed ServiceAlivePrototype.InactivityPeriod.
    constexpr int64_t kServiceAliveInactivityMs = 300000;

    enum class DefaultAlertKind : int32_t
    {
        None = 0,
        EmaScheduledWarning,      // IfEmaMean/IfEmaValue <op> target -> InstantHourly (+Warning icon)
        FreeDiskScheduled,        // IfEmaValue <= target -> InstantHourly + ArrowDown + SensorError ({name} in template)
        ValueNotificationWarning, // IfValue <op> target -> ThenSendNotification + Warning
        ServiceAliveTtl,          // IfInactivityPeriodIs(5 min) -> InstantHourly + Clock + SensorError (TtlAlerts; no conditions)
        ServiceStatus             // IfValue != target + AndConfirmationPeriod(5m) -> InstantHourly
    };

    struct DefaultAlertSpec
    {
        DefaultAlertKind kind = DefaultAlertKind::None;
        hsm_alert_property_t property = HSM_ALERT_PROP_EMA_MEAN;
        hsm_alert_operation_t operation = HSM_ALERT_OP_GREATER_THAN;
        const char* target = nullptr; // Const comparand as text (managed value.ToString())
        const char* tmpl = nullptr;   // notification template ({name} -> resolved sensor name)
    };

    struct DefaultSensorDef
    {
        hsm_default_sensor_t id;
        const char* category; // "" => directly under .computer/.module; "{proc}" => "Process <name>" (fixed "Process process" by design, #1429 — see ResolveDefaultCategory)
        const char* name;     // "{letter}" substituted for per-disk sensors
        hsm_sensor_type_t type;
        bool is_bar;
        bool is_computer;
        int32_t unit;            // -1 => OriginalUnit null
        bool stat_ema;           // Statistics EMA(1) vs None(0) (always emitted)
        bool aggregate_data;     // -> AggregateData true (else null)
        int64_t keep_history_ms; // 0 => KeepHistory null
        bool ttl_never;          // TTLs = [Int64.MaxValue]
        int64_t ttl_ms;          // explicit TTL (0 => none); ignored when ttl_never or a TTL alert is present
        // Scheduling/routing: post_period_ms drives a metric-bound sensor's post cadence (for a bar,
        // the partial-bar post — managed PostDataPeriod). Every default bar shares the managed
        // BarSensorOptions window/tick (kDefaultBarPeriodMs / kMetricBarSampleMs), so those are not
        // per-row. Priority routing is not wired yet.
        bool is_priority;        // queue diagnostics (collector-internal routing, not a wire field)
        int64_t post_period_ms;  // scheduled post period (not a wire field)
        const char* description; // short deterministic line (not byte-pinned)
        DefaultAlertSpec alert;
    };

    // Bar defaults shared by every monitoring bar sensor (BarSensorOptions defaults).
    constexpr int64_t kDefaultBarPeriodMs = 300000; // 5 min
    constexpr int32_t kDefaultBarPrecision = 2;

    // Metric-driven bar sampling (#1164, #1428): a DoubleBar/IntBar default sensor reads its bound
    // metric source at this cadence (managed BarTickPeriod) into a bar of kDefaultBarPeriodMs
    // (BarPeriod), and posts a partial snapshot of that bar every catalog post period (PostDataPeriod).
    constexpr int64_t kMetricBarSampleMs = 5000; // 5 s

    // KeepHistory windows in ms (managed TimeSpan.FromDays(n)); *10000 -> ticks on the wire.
    constexpr int64_t kKeepHistory90dMs = 90LL * 86400000;
    constexpr int64_t kKeepHistory180dMs = 180LL * 86400000;
    constexpr int64_t kKeepHistory1826dMs = 1826LL * 86400000; // 365*5 + 1 (a leap day)

    const DefaultSensorDef kDefaultSensorCatalog[] = {
        // ---- Process (.module/Process <name>/..., DoubleBar, post 15 s) ----
        { HSM_DEFAULT_PROCESS_CPU, "{proc}", "Process CPU", HSM_SENSOR_TYPE_DOUBLE_BAR, true, false, 100 /*Percents*/, false /*None*/, false, 0, true, 0, false, 15000, "Process CPU usage.", {} },
        { HSM_DEFAULT_PROCESS_MEMORY, "{proc}", "Process memory", HSM_SENSOR_TYPE_DOUBLE_BAR, true, false, 3 /*MB*/, true, false, 0, true, 0, false, 15000, "Process RAM usage.", { DefaultAlertKind::EmaScheduledWarning, HSM_ALERT_PROP_EMA_MEAN, HSM_ALERT_OP_GREATER_THAN, "30720", "[$product]$path $property $operation $target $unit" } },
        { HSM_DEFAULT_PROCESS_THREAD_COUNT, "{proc}", "Process thread count", HSM_SENSOR_TYPE_DOUBLE_BAR, true, false, -1, true, false, 0, true, 0, false, 15000, "Process thread count.", { DefaultAlertKind::EmaScheduledWarning, HSM_ALERT_PROP_EMA_MEAN, HSM_ALERT_OP_GREATER_THAN, "2000", "[$product]$path $property $operation $target" } },
        { HSM_DEFAULT_PROCESS_THREADPOOL_THREAD_COUNT, "{proc}", "ThreadPool thread count", HSM_SENSOR_TYPE_DOUBLE_BAR, true, false, -1, true, false, 0, true, 0, false, 15000, "Process ThreadPool used thread count.", { DefaultAlertKind::EmaScheduledWarning, HSM_ALERT_PROP_EMA_MEAN, HSM_ALERT_OP_GREATER_THAN, "2000", "[$product]$path $property $operation $target" } },
        // ---- System (.computer/..., DoubleBar, post 15 s) ----
        { HSM_DEFAULT_TOTAL_CPU, "", "Total CPU", HSM_SENSOR_TYPE_DOUBLE_BAR, true, true, 100, true, false, 0, true, 0, false, 15000, "Total host CPU usage.", { DefaultAlertKind::EmaScheduledWarning, HSM_ALERT_PROP_EMA_MEAN, HSM_ALERT_OP_GREATER_THAN, "50", "[$product]$path $property $operation $target$unit" } },
        { HSM_DEFAULT_FREE_RAM_MEMORY, "", "Free RAM memory", HSM_SENSOR_TYPE_DOUBLE_BAR, true, true, 3, false /*FreeRam never sets Statistics -> None*/, false, 0, true, 0, false, 15000, "Available host RAM.", { DefaultAlertKind::EmaScheduledWarning, HSM_ALERT_PROP_EMA_MEAN, HSM_ALERT_OP_LESS_THAN, "2", "[$product]$path $property $operation $target$unit" } },
        // ---- Disks (.computer/Disks monitoring/..., {letter} per drive) ----
        { HSM_DEFAULT_FREE_DISK_SPACE, "Disks monitoring", "Free space on {letter} disk", HSM_SENSOR_TYPE_DOUBLE, false, true, 3, true, false, 0, true, 0, false, 300000, "Free disk space.", { DefaultAlertKind::FreeDiskScheduled, HSM_ALERT_PROP_EMA_VALUE, HSM_ALERT_OP_LESS_THAN_OR_EQUAL, "20480", "[$product] {name} is running out. Current free space is $value $unit" } },
        { HSM_DEFAULT_FREE_DISK_SPACE_PREDICTION, "Disks monitoring", "Free space on {letter} disk prediction", HSM_SENSOR_TYPE_TIMESPAN, false, true, -1, false, false, 0, true, 0, false, 300000, "Predicted time until the disk is full.", {} },
        { HSM_DEFAULT_ACTIVE_DISK_TIME, "Disks monitoring", "Active time on {letter} disk", HSM_SENSOR_TYPE_DOUBLE_BAR, true, true, 100, true, false, 0, true, 0, false, 15000, "Disk active time.", { DefaultAlertKind::EmaScheduledWarning, HSM_ALERT_PROP_EMA_MEAN, HSM_ALERT_OP_GREATER_THAN_OR_EQUAL, "80", "[$product]$path $property $operation $target$unit" } },
        { HSM_DEFAULT_DISK_QUEUE_LENGTH, "Disks monitoring", "Disk queue length on {letter} disk", HSM_SENSOR_TYPE_DOUBLE_BAR, true, true, 1011 /*Seconds*/, true, false, 0, true, 0, false, 15000, "Disk queue length.", { DefaultAlertKind::EmaScheduledWarning, HSM_ALERT_PROP_EMA_MEAN, HSM_ALERT_OP_GREATER_THAN_OR_EQUAL, "100", "[$product]$path $property $operation $target $unit" } },
        { HSM_DEFAULT_DISK_AVERAGE_WRITE_SPEED, "Disks monitoring", "Average disk write speed on {letter} disk", HSM_SENSOR_TYPE_DOUBLE_BAR, true, true, 2103 /*MBytes_sec*/, true, false, 0, true, 0, false, 15000, "Average disk write speed.", {} },
        // ---- Unix disks (#1414). UnixFreeSpaceOnDiskPrototype / UnixFreeSpaceOnDiskPredictionPrototype:
        // identical to the Windows rows except the name carries NO drive letter (one root mount), which
        // also changes the {name} the free-space alert template interpolates. ----
        { HSM_DEFAULT_UNIX_FREE_DISK_SPACE, "Disks monitoring", "Free space on disk", HSM_SENSOR_TYPE_DOUBLE, false, true, 3, true, false, 0, true, 0, false, 300000, "Free disk space.", { DefaultAlertKind::FreeDiskScheduled, HSM_ALERT_PROP_EMA_VALUE, HSM_ALERT_OP_LESS_THAN_OR_EQUAL, "20480", "[$product] {name} is running out. Current free space is $value $unit" } },
        { HSM_DEFAULT_UNIX_FREE_DISK_SPACE_PREDICTION, "Disks monitoring", "Free space on disk prediction", HSM_SENSOR_TYPE_TIMESPAN, false, true, -1, false, false, 0, true, 0, false, 300000, "Predicted time until the disk is full.", {} },
        // ---- Windows OS info (.computer/Windows OS info/..., post 12 h) ----
        { HSM_DEFAULT_WINDOWS_LAST_RESTART, "Windows OS info", "Last restart", HSM_SENSOR_TYPE_TIMESPAN, false, true, -1, false, false, 0, true, 0, false, 43200000, "Time since the last OS restart.", {} },
        { HSM_DEFAULT_WINDOWS_INSTALL_DATE, "Windows OS info", "Install date", HSM_SENSOR_TYPE_TIMESPAN, false, true, -1, false, false, 0, true, 0, false, 43200000, "Time since the OS install date.", { DefaultAlertKind::ValueNotificationWarning, HSM_ALERT_PROP_VALUE, HSM_ALERT_OP_GREATER_THAN, "1460.00:00:00", "[$product] $sensor. Windows was installed more than $value ago" } },
        { HSM_DEFAULT_WINDOWS_LAST_UPDATE, "Windows OS info", "Last update", HSM_SENSOR_TYPE_TIMESPAN, false, true, -1, false, false, 0, true, 0, false, 43200000, "Time since the last OS update.", { DefaultAlertKind::ValueNotificationWarning, HSM_ALERT_PROP_VALUE, HSM_ALERT_OP_GREATER_THAN, "90.00:00:00", "[$product] $sensor. Windows hasn't been updated for $value" } },
        { HSM_DEFAULT_WINDOWS_VERSION, "Windows OS info", "Version & patch", HSM_SENSOR_TYPE_VERSION, false, true, -1, false, true /*Aggregate*/, 0, true, 0, false, 43200000, "Current OS version.", {} },
        // ---- Windows event logs (.computer/Windows OS info/..., String, post 15 s) ----
        { HSM_DEFAULT_WINDOWS_APPLICATION_ERROR_LOGS, "Windows OS info", "Windows Error Logs (Application)", HSM_SENSOR_TYPE_STRING, false, true, -1, false, true, 0, true, 0, false, 15000, "Application event-log error entries.", {} },
        { HSM_DEFAULT_WINDOWS_SYSTEM_ERROR_LOGS, "Windows OS info", "Windows Error Logs (System)", HSM_SENSOR_TYPE_STRING, false, true, -1, false, true, 0, true, 0, false, 15000, "System event-log error entries.", {} },
        { HSM_DEFAULT_WINDOWS_APPLICATION_WARNING_LOGS, "Windows OS info", "Windows Warning Logs (Application)", HSM_SENSOR_TYPE_STRING, false, true, -1, false, true, 0, true, 0, false, 15000, "Application event-log warning entries.", {} },
        { HSM_DEFAULT_WINDOWS_SYSTEM_WARNING_LOGS, "Windows OS info", "Windows Warning Logs (System)", HSM_SENSOR_TYPE_STRING, false, true, -1, false, true, 0, true, 0, false, 15000, "System event-log warning entries.", {} },
        // ---- Network (.computer/Network/..., Int, post 1 min, KeepHistory 90 d) ----
        { HSM_DEFAULT_NETWORK_CONNECTIONS_ESTABLISHED, "Network", "Connections Established Count", HSM_SENSOR_TYPE_INT, false, true, -1, false, false, kKeepHistory90dMs, false, 300000 /*TTL 5 min*/, false, 60000, "Established TCP connections.", {} },
        { HSM_DEFAULT_NETWORK_CONNECTION_FAILURES, "Network", "Connection Failures Count", HSM_SENSOR_TYPE_INT, false, true, -1, false, false, kKeepHistory90dMs, true, 0, false, 60000, "TCP connection failures.", {} },
        { HSM_DEFAULT_NETWORK_CONNECTIONS_RESET, "Network", "Connections Reset Count", HSM_SENSOR_TYPE_INT, false, true, -1, false, false, kKeepHistory90dMs, true, 0, false, 60000, "TCP connections reset.", {} },
        // ---- Per-interface network speed (.computer/Network/{iface}/..., DoubleBar, MB,sec leaf, 1 min, KeepHistory 90 d, TTL 5 min) ----
        { HSM_DEFAULT_NETWORK_INTERFACE_RECEIVED_MB_SEC, "Network", "{iface}/Received MB,sec", HSM_SENSOR_TYPE_DOUBLE_BAR, true, true, 2103 /*MBytes_sec*/, true, false, kKeepHistory90dMs, false, 300000 /*TTL 5 min*/, false, 60000, "Average received network speed on interface.", {} },
        { HSM_DEFAULT_NETWORK_INTERFACE_SENT_MB_SEC, "Network", "{iface}/Sent MB,sec", HSM_SENSOR_TYPE_DOUBLE_BAR, true, true, 2103 /*MBytes_sec*/, true, false, kKeepHistory90dMs, false, 300000 /*TTL 5 min*/, false, 60000, "Average sent network speed on interface.", {} },
        // ---- Module info (.module/...) ----
        { HSM_DEFAULT_COLLECTOR_ALIVE, "", "Service alive", HSM_SENSOR_TYPE_BOOLEAN, false, false, -1, false, true, kKeepHistory180dMs, false, 0, false, 15000, "DataCollector heartbeat.", { DefaultAlertKind::ServiceAliveTtl, HSM_ALERT_PROP_VALUE, HSM_ALERT_OP_EQUAL, nullptr, "[$product]$path" } },
        { HSM_DEFAULT_COLLECTOR_VERSION, "", "Collector version", HSM_SENSOR_TYPE_VERSION, false, false, -1, false, false, kKeepHistory1826dMs, true, 0, false, 15000, "DataCollector version and start time.", {} },
        { HSM_DEFAULT_COLLECTOR_ERRORS, "", "Collector errors", HSM_SENSOR_TYPE_STRING, false, false, -1, false, true, 0, true, 0, false, 15000, "Errors thrown inside the DataCollector.", {} },
        { HSM_DEFAULT_PRODUCT_VERSION, "", "Version", HSM_SENSOR_TYPE_VERSION, false, false, -1, false, false, kKeepHistory1826dMs, true, 0, false, 15000, "Connected application version and start time.", {} },
        { HSM_DEFAULT_SERVICE_STATUS, "", "Service status", HSM_SENSOR_TYPE_ENUM, false, false, -1, false, true, 0, true, 0, false, 15000, "Windows service status.", { DefaultAlertKind::ServiceStatus, HSM_ALERT_PROP_VALUE, HSM_ALERT_OP_NOT_EQUAL, "4", "[$product]$path $operation Running" } },
        // ---- Queue self-diagnostics (.module/Collector queue stats/..., priority) ----
        // The description here is only the LEADING sentence: ComposeDefaultDescription appends the
        // bar and collector-option sentences exactly like the managed QueueDiagnosticCollection
        // prototypes, so the four rows register byte-identical text in both collectors (#1480).
        { HSM_DEFAULT_QUEUE_OVERFLOW, "Collector queue stats", "Queue overflow", HSM_SENSOR_TYPE_INT_BAR, true, false, 1100 /*Count*/, false, false, 0, true, 0, true, 15000, "The sensor sends the amount of data that was removed from the queue during the overflow process.", {} },
        { HSM_DEFAULT_QUEUE_PACKAGE_VALUES_COUNT, "Collector queue stats", "Items count in package", HSM_SENSOR_TYPE_INT_BAR, true, false, 1100, false, false, 0, true, 0, true, 15000, "The sensor sends information about the number of values in each collected package.", {} },
        { HSM_DEFAULT_QUEUE_PACKAGE_PROCESS_TIME, "Collector queue stats", "Package process time", HSM_SENSOR_TYPE_DOUBLE_BAR, true, false, 1011 /*Seconds*/, false, false, 0, true, 0, true, 15000, "The sensor sends, for each sent package, the average time in seconds its values waited in the send queue before the package was collected.", {} },
        { HSM_DEFAULT_QUEUE_PACKAGE_CONTENT_SIZE, "Collector queue stats", "Package content size", HSM_SENSOR_TYPE_DOUBLE_BAR, true, false, 2 /*KB (#1459: MB at 2-decimal bar precision could only ever read 0)*/, false, false, 0, true, 0, true, 15000, "The sensor sends information about the package body size.", {} },
    };

    // The two TimeSpan-typed disk-prediction rows (Windows per-letter + the Unix letter-less one).
    bool IsDiskPrediction(hsm_default_sensor_t id)
    {
        return id == HSM_DEFAULT_FREE_DISK_SPACE_PREDICTION || id == HSM_DEFAULT_UNIX_FREE_DISK_SPACE_PREDICTION;
    }

    const DefaultSensorDef* FindDefaultSensorDef(hsm_default_sensor_t id)
    {
        for (const auto& def : kDefaultSensorCatalog)
            if (def.id == id)
                return &def;
        return nullptr;
    }

    // Managed TimeSpanExtensions.ToReadableView: the day/hour/minute/second COMPONENTS of the span
    // (truncated, so 20 ms reads "0 seconds"), each "<n> <unit>" with a plural "s" above 1, joined by
    // single spaces. Used where a default-sensor description interpolates a period.
    std::string ReadableTimeSpan(int64_t ms)
    {
        const int64_t total_seconds = ms / 1000;
        const int64_t parts[] = { total_seconds / 86400, (total_seconds / 3600) % 24, (total_seconds / 60) % 60, total_seconds % 60 };
        const char* const units[] = { "day", "hour", "minute", "second" };

        std::string text;
        for (size_t index = 0; index < 4; ++index)
        {
            if (parts[index] == 0)
                continue;
            if (!text.empty())
                text += ' ';
            text += std::to_string(parts[index]) + " " + units[index];
            if (parts[index] > 1)
                text += 's';
        }

        return text.empty() ? "0 seconds" : text;
    }

    // The registered description of a default sensor. The ".module/Collector queue stats" rows are
    // composed from the collector options exactly like the managed QueueDiagnosticCollection
    // prototypes (ApplyOptions + BarSensorOptions.GetBarOptionsInfo, which reads BarPeriod and
    // BarTickPeriod — kDefaultBarPeriodMs / kMetricBarSampleMs here), so both collectors register
    // byte-identical text (#1480). Every other row keeps its catalog line.
    std::string ComposeDefaultDescription(
        const DefaultSensorDef& def, int32_t max_queue_size, int32_t max_values_in_package, int64_t collect_period_ms)
    {
        const std::string lead = def.description ? def.description : "";
        const std::string bar = "Bar period is " + ReadableTimeSpan(kDefaultBarPeriodMs) + " with updates every " +
                                ReadableTimeSpan(kMetricBarSampleMs) + ".";

        switch (def.id)
        {
        case HSM_DEFAULT_QUEUE_OVERFLOW:
            return lead + " " + bar + "  \nCollector max queue size = **" + std::to_string(max_queue_size) +
                   "**, collect period = **" + ReadableTimeSpan(collect_period_ms) + "**.";
        case HSM_DEFAULT_QUEUE_PACKAGE_VALUES_COUNT:
            return lead + " " + bar + " Package max values count = **" + std::to_string(max_values_in_package) + "**.";
        case HSM_DEFAULT_QUEUE_PACKAGE_PROCESS_TIME:
            return lead + " " + bar + " Package collect period = **" + ReadableTimeSpan(collect_period_ms) + "**.";
        case HSM_DEFAULT_QUEUE_PACKAGE_CONTENT_SIZE:
            return lead + " " + bar;
        default:
            return lead;
        }
    }

    // Substitute "{letter}" / "{iface}" in a per-disk / per-interface sensor name.
    // Unknown names are returned unchanged.
    std::string ResolveDefaultSensorName(
        const DefaultSensorDef& def, const char* disk_letter, const char* interface_name = nullptr)
    {
        std::string name = def.name;

        const std::string letter_ph = "{letter}";
        const auto letter_pos = name.find(letter_ph);
        if (letter_pos != std::string::npos)
        {
            std::string letter = (disk_letter && *disk_letter) ? disk_letter : "C";
            name.replace(letter_pos, letter_ph.size(), letter);
        }

        const std::string iface_ph = "{iface}";
        const auto iface_pos = name.find(iface_ph);
        if (iface_pos != std::string::npos)
        {
            std::string iface = (interface_name && *interface_name) ? interface_name : "Ethernet";
            name.replace(iface_pos, iface_ph.size(), iface);
        }

        return name;
    }

    // "{proc}" -> "Process <process_name>"; any other category is literal.
    // DESIGN RULE (#1429, owner-confirmed): native hosts deliberately register process sensors under
    // the FIXED node ".module/Process process" (the fallback below). It is identical on every host, so
    // a single HSM alert template on ".module/Process process/..." applies to every agent. Do NOT
    // substitute the real executable name here. The managed collector's "Process {ProcessName}" is a
    // known, intentional divergence — do not "fix" it in either direction without a product decision.
    std::string ResolveDefaultCategory(const DefaultSensorDef& def, const char* process_name)
    {
        std::string category = def.category;
        if (category == "{proc}")
        {
            const std::string proc = (process_name && *process_name) ? process_name : "process";
            category = "Process " + proc;
        }
        return category;
    }

    AlertData BuildDefaultAlert(const DefaultAlertSpec& spec, const std::string& resolved_name)
    {
        AlertData alert;

        if (spec.kind == DefaultAlertKind::ServiceAliveTtl)
        {
            alert.kind = HSM_ALERT_KIND_TTL; // IfInactivityPeriodIs(5 min)
            alert.conditions_is_null = true; // SpecialAlertAction has a null conditions list
            // The alert's own inactivity period (#1666), managed ServiceAlivePrototype.InactivityPeriod:
            // the collector-off alert fires only after 5 minutes of silence. It becomes the
            // registration's TTLs entry ([3000000000] ticks), byte-identical with the managed one.
            alert.has_inactivity = true;
            alert.inactivity_ms = kServiceAliveInactivityMs;
        }
        else
        {
            AlertConditionData cond;
            cond.combination = HSM_ALERT_COMBINATION_AND;
            cond.property = spec.property;
            cond.operation = spec.operation;
            cond.target_type = HSM_ALERT_TARGET_CONST;
            cond.target_is_null = spec.target == nullptr;
            cond.target_value = spec.target ? spec.target : "";
            alert.conditions.push_back(cond);
        }

        if (spec.tmpl)
        {
            alert.has_template = true;
            std::string tmpl = spec.tmpl;
            const std::string ph = "{name}";
            const auto pos = tmpl.find(ph);
            if (pos != std::string::npos)
                tmpl.replace(pos, ph.size(), resolved_name);
            alert.template_text = std::move(tmpl);
        }

        switch (spec.kind)
        {
        case DefaultAlertKind::FreeDiskScheduled:
            alert.has_icon = true;
            alert.icon = AlertIconUtf8(HSM_ALERT_ICON_ARROW_DOWN);
            alert.status = HSM_SENSOR_STATUS_ERROR; // AndSetSensorError
            break;
        case DefaultAlertKind::ServiceAliveTtl:
            alert.has_icon = true;
            alert.icon = AlertIconUtf8(HSM_ALERT_ICON_CLOCK);
            alert.status = HSM_SENSOR_STATUS_ERROR;
            break;
        case DefaultAlertKind::EmaScheduledWarning:
        case DefaultAlertKind::ValueNotificationWarning:
            alert.has_icon = true;
            alert.icon = AlertIconUtf8(HSM_ALERT_ICON_WARNING);
            break;
        case DefaultAlertKind::ServiceStatus:
            alert.has_confirmation = true;
            alert.confirmation_ms = 300000; // AndConfirmationPeriod(TimeSpan.FromMinutes(5))
            break;
        default:
            break;
        }

        // ValueNotificationWarning uses ThenSendNotification (no schedule); all others use
        // ThenSendInstantHourlyScheduledNotification.
        if (spec.kind != DefaultAlertKind::ValueNotificationWarning)
        {
            alert.has_scheduled_time_iso = true;
            alert.scheduled_time_iso = kDefaultScheduledTimeIso;
            alert.has_repeat = true;
            alert.repeat = HSM_ALERT_REPEAT_HOURLY;
            alert.has_instant_send = true;
            alert.instant_send = true;
        }

        return alert;
    }

    // Build the RegistrationOptions for a default sensor (path is computed by the caller, which has
    // RevealDefaultPath/CalculateSystemPath).
    RegistrationOptions BuildDefaultRegistration(const DefaultSensorDef& def, const std::string& resolved_name)
    {
        RegistrationOptions reg;
        reg.has_description = true;
        reg.description = def.description ? def.description : "";
        reg.has_alerts_list = true; // every default prototype initializes a (maybe empty) Alerts list

        reg.unit = def.unit;
        reg.has_statistics = true; // always emitted (non-nullable managed StatisticsOptions)
        reg.statistics = def.stat_ema ? 1 : 0;
        // Typed instant overloads emit DisplayUnit 0; bar and enum overloads emit null.
        reg.has_display_unit = !(def.is_bar || def.type == HSM_SENSOR_TYPE_ENUM);
        reg.display_unit = 0;

        if (def.keep_history_ms > 0)
        {
            reg.has_keep_history = true;
            reg.keep_history_ms = def.keep_history_ms;
        }

        reg.enable_grafana = TriBool::True; // every default prototype sets EnableForGrafana = true
        if (def.aggregate_data)
            reg.aggregate_data = TriBool::True;

        reg.is_computer_sensor = def.is_computer;

        if (def.alert.kind != DefaultAlertKind::None)
        {
            AlertData alert = BuildDefaultAlert(def.alert, resolved_name);
            if (alert.kind == HSM_ALERT_KIND_TTL)
                reg.ttl_alerts.push_back(std::move(alert)); // TTLs derive from the alert (Service alive: [5 min])
            else
                reg.alerts.push_back(std::move(alert));
        }

        // TTL: a TTL alert (service alive) drives TTLs; otherwise the explicit/never TTL applies.
        if (reg.ttl_alerts.empty())
        {
            if (def.ttl_never)
            {
                reg.has_ttl_ticks = true;
                reg.ttl_ticks = (std::numeric_limits<int64_t>::max)();
            }
            else if (def.ttl_ms > 0)
            {
                reg.ttl_ms = def.ttl_ms;
            }
        }

        // Service status carries the 7 ServiceControllerStatus EnumOptions (fixed ARGB colors).
        if (def.id == HSM_DEFAULT_SERVICE_STATUS)
        {
            reg.has_enum_options = true;
            reg.enum_options = {
                { 1, "Stopped", 0xFF0000, "The service is stopped." },
                { 2, "StartPending", 0xBFFFBF, "The service start pending." },
                { 3, "StopPending", 0xFD6464, "The service stop pending." },
                { 4, "Running", 0x00FF00, "The service is running." },
                { 5, "ContinuePending", 0xFFB403, "The service continue is pending" },
                { 6, "PausePending", 0x809EFF, "The service pause is pending." },
                { 7, "Paused", 0x0314FF, "The service is paused." },
            };
        }

        return reg;
    }

    // ---- Metric-source seam (#1099) -----------------------------------------------------------
    // The native IPerformanceCounter equivalent: an RAII wrapper over the C-callback source a
    // default monitoring sensor reads on each scheduled tick. The production factory is a no-op;
    // installing a real factory (or a fake, for tests) is what feeds live values. Dispose is called
    // exactly once (managed StopAsync); ReadInto returns the read outcome verbatim so the caller can
    // recreate the source on HSM_METRIC_READ_ERROR (managed recreate-on-InvalidOperationException).
    struct MetricSource
    {
        hsm_metric_source_t source{};

        MetricSource() = default;
        explicit MetricSource(const hsm_metric_source_t& s)
            : source(s) {}
        MetricSource(const MetricSource&) = delete;
        MetricSource& operator=(const MetricSource&) = delete;
        ~MetricSource() { Dispose(); }

        // Every call hands the source a freshly zeroed sample carrying the collector's own
        // sizeof + the default OK status, so a source never sees a stale field (#1426).
        static hsm_metric_sample_t FreshSample()
        {
            hsm_metric_sample_t sample{};
            sample.struct_size = sizeof(hsm_metric_sample_t);
            sample.kind = HSM_METRIC_VALUE_DOUBLE;
            sample.status = HSM_SENSOR_STATUS_OK;
            return sample;
        }

        // A typed source answers through read_sample; a legacy double-only one through read, whose
        // outcome is widened into the same sample. Both paths are exercised in production: the two
        // shipped platform factories are typed, a host plugin may still be double-only.
        hsm_metric_read_t ReadInto(hsm_metric_sample_t& sample) const
        {
            if (source.read_sample != nullptr)
                return source.read_sample(source.user_data, &sample);
            if (source.read != nullptr)
                return source.read(source.user_data, &sample.double_value);
            return HSM_METRIC_READ_NO_VALUE;
        }

        bool HasRefresh() const { return source.refresh != nullptr && source.refresh_period_ms > 0; }

        hsm_metric_read_t Refresh(hsm_metric_sample_t& sample) const
        {
            if (!HasRefresh())
                return HSM_METRIC_READ_NO_VALUE;
            return source.refresh(source.user_data, &sample);
        }

        void Dispose()
        {
            if (source.dispose != nullptr)
                source.dispose(source.user_data);
            source = hsm_metric_source_t{};
        }
    };

    // The value a metric-driven sensor posts when its read fails — managed BuildSensorValue's catch
    // arm, which publishes GetDefaultValue() with SensorStatus.Error and the message as the comment.
    std::string DefaultMetricValueJson(hsm_sensor_type_t type)
    {
        // default(TimeSpan) renders as the .NET "c" format "00:00:00"; default(double)/default(int)
        // both render as "0" (shortest round-trip of 0.0 is "0").
        return type == HSM_SENSOR_TYPE_TIMESPAN ? std::string("\"00:00:00\"") : std::string("0");
    }

    // AddOrUpdate.TTLs (ticks). A TTL alert overrides the plain TTL: when ttl_alerts exist the list
    // is each alert's inactivity ticks (null where unset), mirroring ApiConverters
    // (options.TtlAlerts?.Select(a => a.TtlValue?.Ticks) ?? options.TTLs). Else the plain TTL.
    std::string BuildTtlsText(const RegistrationOptions& options)
    {
        if (options.has_ttl_ticks)
            return "[" + std::to_string(options.ttl_ticks) + "]";

        if (!options.ttl_alerts.empty())
        {
            std::string text = "[";
            for (size_t i = 0; i < options.ttl_alerts.size(); ++i)
            {
                if (i > 0)
                    text += ",";
                const auto& alert = options.ttl_alerts[i];
                text += alert.has_inactivity ? std::to_string(alert.inactivity_ms * 10000) : "null";
            }
            text += "]";
            return text;
        }

        if (options.ttl_ms > 0)
            return "[" + std::to_string(options.ttl_ms * 10000) + "]";

        return "null";
    }

    // Canonical cross-language registration text — must stay byte-identical to the C#
    // harness RegistrationText (fixed field order; TTL in .NET ticks = ms * 10000).
    // ',"PreviousPaths":["a","b"]' — or nothing for an empty list (#1724): a registration without
    // previous paths stays byte-identical to the pre-0.13 wire and canonical text.
    template <typename Escape>
    std::string BuildPreviousPathsMember(const std::vector<std::string>& paths, Escape escape)
    {
        if (paths.empty())
            return {};

        std::string member = ",\"PreviousPaths\":[";
        for (size_t i = 0; i < paths.size(); ++i)
        {
            if (i > 0)
                member += ",";
            member += "\"" + escape(paths[i]) + "\"";
        }
        return member + "]";
    }

    std::string BuildRegistrationJson(const std::string& path, hsm_sensor_type_t type, const RegistrationOptions& options)
    {
        const std::string ttl_text = BuildTtlsText(options);

        std::string enums_text = "null";
        if (options.has_enum_options)
        {
            enums_text = "[";
            for (size_t i = 0; i < options.enum_options.size(); ++i)
            {
                const auto& option = options.enum_options[i];
                if (i > 0)
                    enums_text += ",";
                enums_text += "{\"Key\":" + std::to_string(option.key) +
                              ",\"Value\":\"" + EscapeJson(option.value) +
                              "\",\"Color\":" + std::to_string(option.color) +
                              ",\"Description\":\"" + EscapeJson(option.description) + "\"}";
            }
            enums_text += "]";
        }

        return "{\"Command\":\"AddOrUpdate\",\"Path\":\"" + EscapeJson(path) +
               "\",\"SensorType\":" + std::to_string(static_cast<int>(type)) +
               ",\"TTLTicks\":" + ttl_text +
               ",\"OriginalUnit\":" + (options.unit >= 0 ? std::to_string(options.unit) : "null") +
               ",\"Description\":" + (options.has_description ? "\"" + EscapeJson(options.description) + "\"" : "null") +
               ",\"EnumOptions\":" + enums_text +
               ",\"Alerts\":" + BuildAlertArrayJson(options.alerts, options.has_alerts_list) +
               ",\"TtlAlerts\":" + BuildAlertArrayJson(options.ttl_alerts) +
               ",\"KeepHistory\":" + (options.has_keep_history ? std::to_string(options.keep_history_ms * 10000) : "null") +
               ",\"SelfDestroy\":" + (options.has_self_destroy ? std::to_string(options.self_destroy_ms * 10000) : "null") +
               ",\"Statistics\":" + (options.has_statistics ? std::to_string(options.statistics) : "null") +
               ",\"DisplayUnit\":" + (options.has_display_unit ? std::to_string(options.display_unit) : "null") +
               ",\"IsSingletonSensor\":" + SingletonWireText(options) +
               ",\"AggregateData\":" + TriBoolWireText(options.aggregate_data) +
               ",\"EnableGrafana\":" + TriBoolWireText(options.enable_grafana) +
               ",\"DefaultAlertsOptions\":" + std::to_string(options.default_alert_options) +
               BuildPreviousPathsMember(options.previous_paths, EscapeJson) + "}";
    }

    // Real wire JSON for AddOrUpdateSensorRequest (#1096 §15) — byte-identical to net8
    // System.Text.Json. Most fields the native does not model are emitted as their .NET defaults
    // (null / 0 / false). The obsolete TtlAlert/TTL serialize as null (get => null). EnumOption
    // wire order is Key, Value, Description, Color (NOTE: differs from the internal registration
    // text's Key,Value,Color,Description). The Command discriminator is Type:0.
    std::string BuildWireRegistrationJson(const std::string& path, hsm_sensor_type_t type, const RegistrationOptions& options)
    {
        const std::string ttls = BuildTtlsText(options);

        std::string enums = "null";
        if (options.has_enum_options)
        {
            enums = "[";
            for (size_t i = 0; i < options.enum_options.size(); ++i)
            {
                const auto& option = options.enum_options[i];
                if (i > 0)
                    enums += ",";
                enums += "{\"Key\":" + std::to_string(option.key) +
                         ",\"Value\":\"" + EscapeJsonWire(option.value) +
                         "\",\"Description\":\"" + EscapeJsonWire(option.description) +
                         "\",\"Color\":" + std::to_string(option.color) + "}";
            }
            enums += "]";
        }

        std::ostringstream json;
        json << "{\"Type\":0"
             << ",\"Alerts\":" << BuildAlertArrayJson(options.alerts, options.has_alerts_list)
             << ",\"TtlAlerts\":" << BuildAlertArrayJson(options.ttl_alerts)
             << ",\"TtlAlert\":null"
             << ",\"SensorType\":" << static_cast<int>(type)
             << ",\"Description\":" << (options.has_description ? ("\"" + EscapeJsonWire(options.description) + "\"") : "null")
             << ",\"DefaultChats\":null"
             << ",\"KeepHistory\":" << (options.has_keep_history ? std::to_string(options.keep_history_ms * 10000) : "null")
             << ",\"SelfDestroy\":" << (options.has_self_destroy ? std::to_string(options.self_destroy_ms * 10000) : "null")
             << ",\"TTLs\":" << ttls
             << ",\"TTL\":null"
             << ",\"Statistics\":" << (options.has_statistics ? std::to_string(options.statistics) : "null")
             << ",\"IsSingletonSensor\":" << SingletonWireText(options)
             << ",\"AggregateData\":" << TriBoolWireText(options.aggregate_data)
             << ",\"EnableGrafana\":" << TriBoolWireText(options.enable_grafana)
             << ",\"OriginalUnit\":" << (options.unit >= 0 ? std::to_string(options.unit) : "null")
             << ",\"DisplayUnit\":" << (options.has_display_unit ? std::to_string(options.display_unit) : "null")
             << ",\"DefaultAlertsOptions\":" << options.default_alert_options
             << ",\"IsForceUpdate\":false"
             << ",\"EnumOptions\":" << enums
             << BuildPreviousPathsMember(options.previous_paths, EscapeJsonWire)
             << ",\"Key\":null"
             << ",\"Path\":\"" << EscapeJsonWire(path) << "\"}";
        return json.str();
    }

#if defined(HSM_COLLECTOR_HTTP) && defined(HSM_COLLECTOR_TABLES)
    // The registration of a table sensor (#1845, wire contract "Table sensor registration"): the
    // AddOrUpdateSensorRequest of BuildWireRegistrationJson with SensorType 11 and its schema in
    // TableColumns, right after where PreviousPaths would be (a table sensor has none). Byte-identical
    // to the managed golden Registration_of_a_table_sensor_carries_its_columns_after_previous_paths;
    // KeepHistory in ticks, null when none; an empty description is null.
    std::string BuildWireTableRegistrationJson(const hsm::collector::tables::TableRegistration& registration)
    {
        std::ostringstream json;
        json << "{\"Type\":0,\"Alerts\":null,\"TtlAlerts\":null,\"TtlAlert\":null,\"SensorType\":11"
             << ",\"Description\":" << (registration.description.empty() ? std::string("null") : "\"" + EscapeJsonWire(registration.description) + "\"")
             << ",\"DefaultChats\":null"
             << ",\"KeepHistory\":" << (registration.keep_history_ms > 0 ? std::to_string(registration.keep_history_ms * 10000) : std::string("null"))
             << ",\"SelfDestroy\":null,\"TTLs\":null,\"TTL\":null,\"Statistics\":null,\"IsSingletonSensor\":null"
             << ",\"AggregateData\":null,\"EnableGrafana\":null,\"OriginalUnit\":null,\"DisplayUnit\":null"
             << ",\"DefaultAlertsOptions\":0,\"IsForceUpdate\":false,\"EnumOptions\":null"
             << ",\"TableColumns\":[";
        for (size_t i = 0; i < registration.columns.size(); ++i)
        {
            if (i != 0)
                json << ',';
            json << "{\"Name\":\"" << EscapeJsonWire(registration.columns[i].name) << "\",\"Type\":" << static_cast<int>(registration.columns[i].type) << "}";
        }
        json << "],\"Key\":null"
             << ",\"Path\":\"" << EscapeJsonWire(registration.path) << "\"}";
        return json.str();
    }
#endif

    // C# Math.Round(value, precision, MidpointRounding.AwayFromZero) — std::round is
    // half-away-from-zero, matching the double-bar field rounding contract.
    double RoundAwayFromZero(double value, int precision)
    {
        // .NET returns the value unchanged at or above 1e16 (doubleRoundLimit): such a double has no
        // fractional digits to round, and scaling it could overflow to infinity near DBL_MAX.
        if (!(std::abs(value) < 1e16))
            return value;
        const double scale = std::pow(10.0, precision);
        return std::round(value * scale) / scale;
    }

    // Transcription of the C# MonitoringBarBase<T> aggregation state (MonitoringBar.cs).
    // Values are accumulated as doubles for both bar flavors: an int bar's running sum in C#
    // is a double too, so a 1e10 total stays exact and the mean math is bit-identical.
    struct MonitoringBar
    {
        bool is_int = false;
        int precision = 2;
        int64_t period_ms = 1;
        int64_t open_ms = 0;
        int64_t close_ms = 0;
        double total_sum = 0.0;
        double min = 0.0;
        double max = 0.0;
        double first = 0.0;
        double last = 0.0;
        int32_t count = 0;
        // Welford moments for StdDev (#1509) — a running mean and the sum of squared deviations
        // from it (M2), O(1) per sample, no sample storage. Kept apart from total_sum so the wire
        // Mean is unchanged. NATIVE ONLY: the managed collector does not post StdDev (owner
        // decision 2026-10-07, #1529; ADR 0009) — see the wire-contract doc for the operation order
        // a future managed port must reproduce. A pre-aggregated partial carries no spread and
        // makes the bar's StdDev unknown (null).
        double welford_mean = 0.0;
        double welford_m2 = 0.0;
        bool stddev_unknown = false;

        void Init(int64_t now_ms)
        {
            open_ms = now_ms / period_ms * period_ms;
            close_ms = open_ms + period_ms;
            total_sum = 0.0;
            min = 0.0;
            max = 0.0;
            first = 0.0;
            last = 0.0;
            count = 0;
            welford_mean = 0.0;
            welford_m2 = 0.0;
            stddev_unknown = false;
        }

        void AddValue(double value)
        {
            if (count == 0)
            {
                first = value;
                min = value;
                max = value;
                total_sum = value;
            }
            else
            {
                total_sum += value;
                min = std::min(min, value);
                max = std::max(max, value);
            }

            // Before ++count: n is the count including this sample.
            const double n = static_cast<double>(count + 1);
            const double delta = value - welford_mean;
            welford_mean += delta / n;
            welford_m2 += delta * (value - welford_mean);

            last = value;
            ++count;
        }

        // Population standard deviation; 0 for a single sample.
        double StdDev() const
        {
            return count <= 1 ? 0.0 : std::sqrt(welford_m2 / count);
        }

        void AddPartial(double partial_min, double partial_max, double partial_mean, double partial_first, double partial_last, int32_t partial_count)
        {
            if (partial_count < 1)
                return;

            if (count == 0)
            {
                first = partial_first;
                min = partial_min;
                max = partial_max;
            }
            else
            {
                min = std::min(min, partial_min);
                max = std::max(max, partial_max);
            }

            total_sum += partial_mean * partial_count;
            last = partial_last;
            count += partial_count;
            stddev_unknown = true;
        }
    };

    // An int bar has no precision of its own, so its StdDev is rounded to a fixed 2 digits; a
    // double bar's follows the bar precision (half away from zero, like Mean).
    constexpr int kIntBarStdDevDigits = 2;

    // The bar's StdDev wire text: a double on both bar flavors, `null` when unknown.
    // A spread too large for a double (M2 overflows for samples around 1e154 and up) is reported as
    // unknown, never as a non-finite number: the server reads null as "no band".
    std::string BarStdDevJson(const MonitoringBar& bar)
    {
        if (bar.stddev_unknown)
            return "null";

        const double rounded = RoundAwayFromZero(bar.StdDev(), bar.is_int ? kIntBarStdDevDigits : bar.precision);
        if (!std::isfinite(rounded))
            return "null";

        return DoubleJson(rounded);
    }

    // Strict inclusive validation for int partials (PublicBarMonitoringSensor.IsValidPartial).
    bool IsValidIntPartial(int32_t min, int32_t max, int32_t mean, int32_t first, int32_t last, int32_t count)
    {
        return count >= 1 &&
               min <= max &&
               mean >= min && mean <= max &&
               first >= min && first <= max &&
               last >= min && last <= max;
    }

    // FP-tolerant validation for double partials (DoubleBarPublicSensor.IsValidPartial):
    // tolerance = max(1e-12, |max - min| * 1e-9).
    bool IsValidDoublePartial(double min, double max, double mean, double first, double last, int32_t count)
    {
        if (count < 1)
            return false;

        if (!std::isfinite(min) || !std::isfinite(max) || !std::isfinite(mean) ||
            !std::isfinite(first) || !std::isfinite(last))
            return false;

        const double tolerance = std::max(1e-12, std::abs(max - min) * 1e-9);

        return min <= max + tolerance &&
               mean >= min - tolerance && mean <= max + tolerance &&
               first >= min - tolerance && first <= max + tolerance &&
               last >= min - tolerance && last <= max + tolerance;
    }

    std::string BarIntFieldJson(double value)
    {
        return std::to_string(static_cast<long long>(value));
    }

    // Canonical cross-language bar payload — field order and shape mirror the C# harness's
    // BarPayloadText. Numeric asserts compare with tolerance, so double formatting may differ.
    std::string MonitoringBarJson(const MonitoringBar& bar, const std::string& path)
    {
        const double raw_mean = bar.total_sum / bar.count;

        std::string min_text, max_text, mean_text, first_text, last_text;

        if (bar.is_int)
        {
            // C# int bar mean is (int)Math.Round(sum / count) — round-half-to-EVEN.
            // std::nearbyint matches under the default FE_TONEAREST mode; std::round does not.
            min_text = BarIntFieldJson(bar.min);
            max_text = BarIntFieldJson(bar.max);
            mean_text = std::to_string(static_cast<int32_t>(std::nearbyint(raw_mean)));
            first_text = BarIntFieldJson(bar.first);
            last_text = BarIntFieldJson(bar.last);
        }
        else
        {
            // Canonical text is the .NET "R" text the C# harness prints (ToString("R")), so a
            // non-finite derived value (a Mean whose sum overflowed) is the bare named literal here;
            // the WIRE quotes it (DoubleJson), as System.Text.Json does.
            min_text = hsm::collector::DoubleToInvariantString(RoundAwayFromZero(bar.min, bar.precision));
            max_text = hsm::collector::DoubleToInvariantString(RoundAwayFromZero(bar.max, bar.precision));
            mean_text = hsm::collector::DoubleToInvariantString(RoundAwayFromZero(raw_mean, bar.precision));
            first_text = hsm::collector::DoubleToInvariantString(RoundAwayFromZero(bar.first, bar.precision));
            last_text = hsm::collector::DoubleToInvariantString(RoundAwayFromZero(bar.last, bar.precision));
        }

        std::ostringstream json;
        json << "{"
             << "\"Type\":" << (bar.is_int ? static_cast<int>(HSM_SENSOR_TYPE_INT_BAR) : static_cast<int>(HSM_SENSOR_TYPE_DOUBLE_BAR)) << ","
             << "\"Path\":\"" << EscapeJson(path) << "\","
             << "\"Min\":" << min_text << ","
             << "\"Max\":" << max_text << ","
             << "\"Mean\":" << mean_text << ","
             << "\"StdDev\":" << BarStdDevJson(bar) << ","
             << "\"First\":" << first_text << ","
             << "\"Last\":" << last_text << ","
             << "\"Count\":" << bar.count << ","
             << "\"OpenTimeMs\":" << bar.open_ms << ","
             << "\"CloseTimeMs\":" << bar.close_ms << ","
             << "\"Status\":" << static_cast<int>(HSM_SENSOR_STATUS_OK) << ","
             << "\"Comment\":\"\""
             << "}";

        return json.str();
    }

    // Real wire JSON for a bar DTO (#1096 §15): Type, StdDev (#1509), Min, Max, Mean, FirstValue,
    // LastValue, Percentiles(null), OpenTime, CloseTime, Count, Comment(null), Time, Status, Key, Path.
    // Field VALUES reuse the same int/double formatting as the internal MonitoringBarJson.
    std::string BuildWireBarJson(const MonitoringBar& bar, int64_t time_ms, const std::string& path)
    {
        const double raw_mean = bar.total_sum / bar.count;

        std::string min_text, max_text, mean_text, first_text, last_text;
        if (bar.is_int)
        {
            min_text = BarIntFieldJson(bar.min);
            max_text = BarIntFieldJson(bar.max);
            mean_text = std::to_string(static_cast<int32_t>(std::nearbyint(raw_mean)));
            first_text = BarIntFieldJson(bar.first);
            last_text = BarIntFieldJson(bar.last);
        }
        else
        {
            min_text = DoubleJson(RoundAwayFromZero(bar.min, bar.precision));
            max_text = DoubleJson(RoundAwayFromZero(bar.max, bar.precision));
            mean_text = DoubleJson(RoundAwayFromZero(raw_mean, bar.precision));
            first_text = DoubleJson(RoundAwayFromZero(bar.first, bar.precision));
            last_text = DoubleJson(RoundAwayFromZero(bar.last, bar.precision));
        }

        std::ostringstream json;
        json << "{\"Type\":"
             << (bar.is_int ? static_cast<int>(HSM_SENSOR_TYPE_INT_BAR) : static_cast<int>(HSM_SENSOR_TYPE_DOUBLE_BAR))
             // StdDev sits where System.Text.Json puts it for the server's IntBarSensorValue /
             // DoubleBarSensorValue DTO (declared there, so right after Type). The managed collector's
             // bars do not carry it: native = managed + this one field (#1509, #1529).
             << ",\"StdDev\":" << BarStdDevJson(bar)
             << ",\"Min\":" << min_text
             << ",\"Max\":" << max_text
             << ",\"Mean\":" << mean_text
             << ",\"FirstValue\":" << first_text
             << ",\"LastValue\":" << last_text
             << ",\"Percentiles\":null"
             << ",\"OpenTime\":\"" << IsoUtcFromUnixMs(bar.open_ms) << "\""
             << ",\"CloseTime\":\"" << IsoUtcFromUnixMs(bar.close_ms) << "\""
             << ",\"Count\":" << bar.count
             << ",\"Comment\":null"
             << ",\"Time\":\"" << IsoUtcFromUnixMs(time_ms) << "\""
             << ",\"Status\":" << static_cast<int>(HSM_SENSOR_STATUS_OK)
             << ",\"Key\":null"
             << ",\"Path\":\"" << EscapeJsonWire(path) << "\"}";
        return json.str();
    }

    std::string JoinPathParts(std::initializer_list<std::string> parts)
    {
        std::string result;

        for (const auto& part : parts)
        {
            const auto normalized = TrimSlashes(part);
            if (normalized.empty())
                continue;

            size_t start = 0;
            while (start < normalized.size())
            {
                const auto separator = normalized.find('/', start);
                const auto end = separator == std::string::npos ? normalized.size() : separator;

                if (end > start)
                {
                    const auto segment = normalized.substr(start, end - start);
                    if (!IsBlank(segment))
                    {
                        if (!result.empty())
                            result += "/";

                        result += segment;
                    }
                }

                if (separator == std::string::npos)
                    break;

                start = separator + 1;
            }
        }

        return result;
    }

    // A module's log folder (#2118 part 4) is reported under the module's node: the computer and the
    // module joined the way a sensor path joins them (empty parts skipped), e.g. "host-a/Api", or "Api"
    // without a computer name.
    std::string LogFolderNodePath(const std::string& computer_name, const std::string& module)
    {
        return JoinPathParts({ computer_name, module });
    }

    // A kind of logs the module declares with its folder (#2118 part 5b), copied from the caller's
    // hsm_log_kind_t. A start pattern or VRL the caller gave as NULL is absent (null on the wire); ""
    // stays "", as in the managed LogKindDeclaration.
    struct LogKindDeclaration
    {
        std::string name;
        std::string mask;
        std::optional<std::string> start_pattern;
        std::optional<std::string> vrl;
    };

    // The declared kinds of a log folder report, as the ",\"Kinds\":[...]" that follows the folder; ""
    // when the module declares none (the managed JsonRequestConverter leaves a null Kinds out, and the
    // collectors keep "no kinds" as null, never an empty list). `escape` is the wire's or the corpus'.
    std::string BuildLogKindsMember(const std::vector<LogKindDeclaration>& kinds, std::string (*escape)(const std::string&))
    {
        if (kinds.empty())
            return std::string();

        const auto text_or_null = [escape](const std::optional<std::string>& text) {
            return text.has_value() ? "\"" + escape(*text) + "\"" : std::string("null");
        };

        std::string member = ",\"Kinds\":[";
        for (size_t i = 0; i < kinds.size(); ++i)
        {
            if (i != 0)
                member += ",";
            member += "{\"Name\":\"" + escape(kinds[i].name) + "\",\"Mask\":\"" + escape(kinds[i].mask) +
                      "\",\"StartPattern\":" + text_or_null(kinds[i].start_pattern) + ",\"Vrl\":" + text_or_null(kinds[i].vrl) + "}";
        }
        return member + "]";
    }

    // Real wire JSON of LogFolderRequest (Command.LogFolder = "Type":1), byte-identical to net8
    // System.Text.Json: the members of LogFolderRequest first (Kinds, LogKindDeclaration's Name, Mask,
    // StartPattern, Vrl, after the folder and only when the module declares kinds), then BaseRequest's
    // Key and Path. ComputerName is null when the collector has none; the folder and the kinds go as the
    // caller gave them.
    std::string BuildWireLogFolderJson(const std::string& computer_name, const std::string& module, const std::string& folder,
                                       const std::vector<LogKindDeclaration>& kinds)
    {
        return std::string("{\"Type\":1,\"ComputerName\":") +
               (computer_name.empty() ? std::string("null") : "\"" + EscapeJsonWire(computer_name) + "\"") +
               ",\"Module\":\"" + EscapeJsonWire(module) +
               "\",\"Folder\":\"" + EscapeJsonWire(folder) + "\"" + BuildLogKindsMember(kinds, &EscapeJsonWire) +
               ",\"Key\":null,\"Path\":\"" + EscapeJsonWire(LogFolderNodePath(computer_name, module)) + "\"}";
    }

    // The host and module a log folder report names.
    struct LogFolderSource
    {
        std::string computer_name;
        std::string module;
    };

    // Canonical cross-language text of a log folder report (log_folder_contract.hsmtest): must stay
    // byte-identical to the managed driver's text. Escaped with the corpus' EscapeJson.
    std::string BuildLogFolderReportText(const std::string& computer_name, const std::string& module, const std::string& folder,
                                         const std::vector<LogKindDeclaration>& kinds)
    {
        return "{\"Command\":\"LogFolder\",\"Path\":\"" + EscapeJson(LogFolderNodePath(computer_name, module)) +
               "\",\"ComputerName\":" + (computer_name.empty() ? std::string("null") : "\"" + EscapeJson(computer_name) + "\"") +
               ",\"Module\":\"" + EscapeJson(module) + "\",\"Folder\":\"" + EscapeJson(folder) + "\"" +
               BuildLogKindsMember(kinds, &EscapeJson) + "}";
    }

    struct SensorSnapshot
    {
        std::string path;
        hsm_sensor_type_t type;
        std::string value_json;
        hsm_sensor_status_t status;
        std::string comment;
    };

    // A ".module" version sensor that marks the collector's lifecycle (#1433): it re-posts its
    // version value with a "Start: <time>" comment on every Start and a "Stop: <time>" comment on
    // every Stop, mirroring managed ProductVersionSensor.StartAsync/StopAsync. `start_time_ms` is
    // the sensor's creation time and is reused by every Start comment, because managed stamps
    // `options.StartTime` once when the prototype is built and never refreshes it.
    struct VersionMarker
    {
        std::string path;
        hsm_sensor_type_t type;
        std::string value_json;
        int64_t start_time_ms;
        // The run (collector start epoch) this marker's "Start:" value was already emitted for.
        // Registration-while-running and the Start transition both emit, and either can run first,
        // so whichever gets there claims the epoch and the other skips it — one Start marker per
        // run, however the sensor was added (#1433).
        int64_t emitted_start_epoch;
    };

    class NativeCollector;

    class NativeSensor
    {
    public:
        NativeSensor(
            std::weak_ptr<NativeCollector> collector,
            std::string path,
            hsm_sensor_type_t type,
            bool is_last_value,
            std::string default_value_json)
            : collector_(std::move(collector)),
              path_(std::move(path)),
              type_(type),
              is_last_value_(is_last_value),
              last_value_json_(std::move(default_value_json))
        {
        }

        // Bar sensor constructor: the bar opens immediately, aligned to bar_period_ms.
        // Values accumulate regardless of collector state (matching C#: only the publish
        // is gated on Running, not the accumulation).
        NativeSensor(
            std::weak_ptr<NativeCollector> collector,
            std::string path,
            hsm_sensor_type_t type,
            int64_t bar_period_ms,
            int32_t precision)
            : collector_(std::move(collector)),
              path_(std::move(path)),
              type_(type),
              is_last_value_(false),
              is_bar_(true)
        {
            bar_.is_int = type == HSM_SENSOR_TYPE_INT_BAR;
            bar_.precision = static_cast<int>(precision);
            bar_.period_ms = bar_period_ms;
            bar_.Init(UnixTimeMilliseconds());
        }

        // Periodic sensor constructor (rate / function / values-function). Both function
        // pointers null => rate sensor. The first post is due immediately; collector Start
        // re-arms via ResetPeriodicBaseline so restarts also post at once.
        NativeSensor(
            std::weak_ptr<NativeCollector> collector,
            std::string path,
            hsm_sensor_type_t type,
            int64_t post_period_ms,
            hsm_int_function_t int_function,
            hsm_int_values_function_t int_values_function,
            void* function_user_data,
            int32_t max_cache_size)
            : collector_(std::move(collector)),
              path_(std::move(path)),
              type_(type),
              is_last_value_(false),
              is_periodic_(true),
              post_period_ms_(post_period_ms),
              next_post_ms_(SteadyMilliseconds()),
              int_function_(int_function),
              int_values_function_(int_values_function),
              function_user_data_(function_user_data),
              function_max_cache_(max_cache_size)
        {
            // Seed the scheduler hint so a sensor created while the collector is already
            // running is due immediately (managed: dynamic create posts at once); pre-start
            // sensors are re-anchored by ResetPeriodicBaseline on Start.
            next_post_hint_.store(next_post_ms_);
        }

        // File sensor constructor (string-content publishing only).
        NativeSensor(
            std::weak_ptr<NativeCollector> collector,
            std::string path,
            std::string default_file_name,
            std::string extension)
            : collector_(std::move(collector)),
              path_(std::move(path)),
              type_(HSM_SENSOR_TYPE_FILE),
              is_last_value_(false),
              file_name_(std::move(default_file_name)),
              file_extension_(std::move(extension))
        {
        }

        hsm_result_t AddInt(int32_t value, hsm_sensor_status_t status, const char* comment);
        hsm_result_t AddBool(bool value, hsm_sensor_status_t status, const char* comment);
        hsm_result_t AddDouble(double value, hsm_sensor_status_t status, const char* comment);
        hsm_result_t AddString(const char* value, hsm_sensor_status_t status, const char* comment);
        hsm_result_t AddEnum(int32_t value, hsm_sensor_status_t status, const char* comment);
        hsm_result_t AddTimeSpan(int64_t ticks, hsm_sensor_status_t status, const char* comment);
        hsm_result_t AddVersion(int32_t major, int32_t minor, int32_t build, int32_t revision, hsm_sensor_status_t status, const char* comment);
        hsm_result_t AddBarInt(int32_t value);
        hsm_result_t AddBarDouble(double value);
        hsm_result_t AddBarIntPartial(int32_t min, int32_t max, int32_t mean, int32_t first, int32_t last, int32_t count);
        hsm_result_t AddBarDoublePartial(double min, double max, double mean, double first, double last, int32_t count);
        hsm_result_t AddRate(double value, hsm_sensor_status_t status, const char* comment);
        hsm_result_t AddFunctionInt(int32_t value);
        hsm_result_t AddFile(const char* utf8_content, hsm_sensor_status_t status, const char* comment);
        hsm_result_t AddFileFromPath(const char* file_path, hsm_sensor_status_t status, const char* comment);
        hsm_result_t EnqueueFileValue(
            const std::string& content,
            const std::string& name,
            const std::string& extension,
            hsm_sensor_status_t status,
            const char* comment);
        bool TryGetLastValueSnapshot(SensorSnapshot& snapshot) const;
        bool TryFlushBarJson(std::string& out_json);
        void ResetPeriodicBaseline();
        bool TryBuildPeriodicJson(std::string& out_json);
        bool IsPeriodic() const;
        bool MatchesPeriodicShape(hsm_int_function_t int_function, hsm_int_values_function_t int_values_function) const;
        hsm_sensor_type_t Type() const;
        bool IsLastValue() const;

        // The registration inputs and text are guarded by registration_mutex_, a leaf lock (nothing
        // is ever acquired while holding it): AttachAlert may rebuild them while the collector runs
        // (a sensor created at runtime gets its alerts right after its create call), concurrently
        // with the Start snapshot and the worker's registration post reading them.
        std::string RegistrationJson() const
        {
            std::lock_guard<std::mutex> guard(registration_mutex_);
            return registration_json_;
        }

        // Store the registration inputs (full sensor path + options) and build the internal
        // registration text. Keeping the inputs lets AttachAlert rebuild the payload in place.
        void SetRegistration(std::string sensor_path, hsm_sensor_type_t type, RegistrationOptions options)
        {
            std::lock_guard<std::mutex> guard(registration_mutex_);
            registration_path_ = std::move(sensor_path);
            registration_type_ = type;
            registration_options_ = std::move(options);
            registration_json_ = BuildRegistrationJson(registration_path_, registration_type_, registration_options_);
            ++registration_version_;
        }

        // Attach a built alert and rebuild the registration. A TTL alert (IfInactivityPeriodIs) goes
        // to TtlAlerts and drives TTLs; every other alert goes to Alerts. Before Start the rebuilt
        // registration is what Start emits; while the collector runs, the caller (the ABI entry)
        // has the collector re-emit it (NativeCollector::OnRegistrationChanged).
        hsm_result_t AttachAlert(const AlertData& alert)
        {
            std::lock_guard<std::mutex> guard(registration_mutex_);
            if (alert.kind == HSM_ALERT_KIND_TTL)
                registration_options_.ttl_alerts.push_back(alert);
            else
                registration_options_.alerts.push_back(alert);

            registration_json_ = BuildRegistrationJson(registration_path_, registration_type_, registration_options_);
            ++registration_version_;
            return HSM_RESULT_OK;
        }

        // Replace the registration's description (null emits "Description":null, which the server
        // reads as "unchanged"; "" clears) and rebuild the payload. Same re-emission rules as
        // AttachAlert.
        hsm_result_t SetDescription(const char* description)
        {
            std::lock_guard<std::mutex> guard(registration_mutex_);
            registration_options_.has_description = description != nullptr;
            registration_options_.description = description != nullptr ? description : "";
            registration_json_ = BuildRegistrationJson(registration_path_, registration_type_, registration_options_);
            ++registration_version_;
            return HSM_RESULT_OK;
        }

        // Replace the registration's previous paths (#1724) and rebuild the payload. Null entries
        // and entries of ASCII whitespace only are skipped — the managed collector's exact rule
        // (PreviousPathsOf) — and an empty result removes the member. Same re-emission rules as
        // AttachAlert.
        hsm_result_t SetPreviousPaths(const char* const* paths, size_t count)
        {
            std::vector<std::string> kept;
            for (size_t i = 0; i < count; ++i)
            {
                if (paths[i] == nullptr)
                    continue;
                const std::string path = paths[i];
                if (path.find_first_not_of(" \t\n\v\f\r") != std::string::npos)
                    kept.push_back(path);
            }

            std::lock_guard<std::mutex> guard(registration_mutex_);
            registration_options_.previous_paths = std::move(kept);
            registration_json_ = BuildRegistrationJson(registration_path_, registration_type_, registration_options_);
            ++registration_version_;
            return HSM_RESULT_OK;
        }

        // Real wire (System.Text.Json) registration payload, built on demand from the stored inputs.
        std::string WireRegistrationJson() const
        {
            std::lock_guard<std::mutex> guard(registration_mutex_);
            return BuildWireRegistrationJson(registration_path_, registration_type_, registration_options_);
        }

        // The wire payload together with the registration version it reflects, so a successful
        // post can record exactly what the server has seen (MarkRegistrationPosted).
        std::pair<std::string, uint64_t> WireRegistrationSnapshot() const
        {
            std::lock_guard<std::mutex> guard(registration_mutex_);
            return { BuildWireRegistrationJson(registration_path_, registration_type_, registration_options_),
                     registration_version_ };
        }

        void MarkRegistrationPosted(uint64_t version)
        {
            std::lock_guard<std::mutex> guard(registration_mutex_);
            posted_registration_version_ = (std::max)(posted_registration_version_, version);
            // An accepted post of this version (or a newer one) lifts an earlier refusal.
            if (refused_registration_version_ <= version)
                refused_registration_version_ = 0;
        }

        // The server refused this registration: a 4xx to the request, or a per-path error in its answer.
        void MarkRegistrationRefused(uint64_t version)
        {
            std::lock_guard<std::mutex> guard(registration_mutex_);
            refused_registration_version_ = (std::max)(refused_registration_version_, version);
        }

        // Where the current registration stands with the server (a routed file send waits for an
        // acknowledged one, #1887).
        hsm::collector::large_files::RoutedRegistration RegistrationState() const
        {
            std::lock_guard<std::mutex> guard(registration_mutex_);
            if (refused_registration_version_ != 0 && refused_registration_version_ >= registration_version_)
                return hsm::collector::large_files::RoutedRegistration::Refused;
            return posted_registration_version_ < registration_version_ ? hsm::collector::large_files::RoutedRegistration::Pending
                                                                        : hsm::collector::large_files::RoutedRegistration::Acknowledged;
        }

        // The server may not hold the registration after all (a failed post, #1515): pending again.
        void MarkRegistrationUnposted()
        {
            std::lock_guard<std::mutex> guard(registration_mutex_);
            posted_registration_version_ = 0;
        }

        // Whether the server has not yet seen the current registration (a runtime create, or an
        // alert attached after the last post).
        bool RegistrationPostPending() const
        {
            std::lock_guard<std::mutex> guard(registration_mutex_);
            return posted_registration_version_ < registration_version_;
        }

        // The sensor's slot in the collector's recorded registrations for the current run; only
        // read and written under the collector lock. SIZE_MAX = not recorded in this run yet.
        size_t registration_index_ = (std::numeric_limits<size_t>::max)();

        std::shared_ptr<NativeCollector> OwningCollector() const { return collector_.lock(); }

        // Periodic scheduling clock (issue #1095 §13). Set under the collector lock at
        // registration; the periodic due-time and rate elapsed read through it so a test
        // clock can drive cadence. Null falls back to the real monotonic clock.
        void SetClock(std::shared_ptr<Clock> clock) { clock_ = std::move(clock); }

        // Lock-free hint of the next periodic due time (steady ms) for the scheduler's wait
        // computation; std::numeric_limits<int64_t>::max() for a non-periodic sensor.
        int64_t NextPostHint() const { return next_post_hint_.load(); }

        // ---- Metric-source-driven monitoring (#1164) ----
        const std::string& Path() const { return path_; }

        // Mark this sensor as eligible for metric-source binding at Start (a value type whose live
        // values come from a PDH/WMI/plugin reader). post_period_ms is the post cadence; for a
        // DoubleBar/IntBar sensor bar_tick_ms is the sample cadence (managed BarTickPeriod) and the
        // bar window is the sensor's own bar period (managed BarPeriod).
        void MarkMetricCandidate(int64_t post_period_ms, int64_t bar_tick_ms = kMetricBarSampleMs)
        {
            is_metric_candidate_ = true;
            metric_post_period_ms_ = post_period_ms;
            metric_bar_tick_ms_ = bar_tick_ms;
        }

        bool IsMetricCandidate() const { return is_metric_candidate_ && !is_metric_driven_ && !is_partial_posting_; }

        // A catalog DoubleBar/IntBar that no metric source bound — it still posts partial bars like
        // managed BarMonitoringSensorBase (#1428).
        bool IsBuiltInBar() const { return is_metric_candidate_ && IsMetricBar(); }

        // Mark a bar an internal sampler feeds by push (network speed): it joins the partial-post
        // schedule WITHOUT becoming a metric candidate, so a user-installed metric-source factory can
        // never bind it and sample the same bar the sampler is pushing into.
        void MarkBuiltInPushBar(int64_t post_period_ms, int64_t bar_tick_ms)
        {
            is_built_in_push_bar_ = true;
            metric_post_period_ms_ = post_period_ms;
            metric_bar_tick_ms_ = bar_tick_ms;
        }

        bool IsBuiltInPushBar() const { return is_built_in_push_bar_ && IsMetricBar() && !is_partial_posting_; }

        // Bind a freshly created metric source (called on the Start thread before the scheduler runs).
        // Makes the sensor periodic so TickPeriodicSensors drives it; the source is read on the
        // scheduler thread only thereafter.
        void BindMetricSource(std::unique_ptr<MetricSource> source)
        {
            metric_source_ = std::move(source);
            is_metric_driven_ = true;
            ResetMetricRefreshBaseline();

            const int64_t post = metric_post_period_ms_ > 0 ? metric_post_period_ms_ : 15000;
            metric_emit_period_ms_ = post;
            if (IsMetricBar())
            {
                ConfigureBarSchedule();
            }
            else
            {
                // Value sensors (free disk, network): read + post once per period.
                post_period_ms_ = post;
            }
            is_periodic_ = true;
        }

        // A built-in bar fed by pushes (queue diagnostics, network speed) rather than a metric source:
        // the same tick + partial-post schedule, without sampling (managed PublicBarMonitoringSensor —
        // its collect tick only rolls the bar). Called on the Start thread before the scheduler runs,
        // or by the owning sampler for a built-in bar it creates while running (then ResetPeriodicBaseline).
        void EnablePartialPosts()
        {
            {
                std::lock_guard<std::mutex> guard(mutex_);
                metric_emit_period_ms_ = metric_post_period_ms_ > 0 ? metric_post_period_ms_ : 15000;
                ConfigureBarSchedule();
                is_partial_posting_ = true;
            }
            is_periodic_ = true;
        }

        // Dispose the bound source on Stop (managed dispose-on-stop); a restart rebinds. The bar
        // itself is kept: the Stop path flushes it as the final partial (TryFlushBarJson).
        void ResetMetricSource()
        {
            metric_source_.reset();
            metric_refresh_next_ms_ = (std::numeric_limits<int64_t>::max)();
            if (is_metric_driven_ || is_partial_posting_)
            {
                is_metric_driven_ = false;
                is_partial_posting_ = false;
                is_periodic_ = false;
            }
        }

    private:
        hsm_result_t AddValueJson(std::string value_json, hsm_sensor_status_t status, const char* comment);

        int64_t SteadyNowMs() const { return clock_ ? clock_->SteadyNowMs() : SteadyMilliseconds(); }

        // Wall clock for metric-bar window alignment, read through the same seam as the scheduler so
        // a manual test clock drives bar OpenTime/CloseTime deterministically.
        int64_t SystemNowMs() const { return clock_ ? clock_->SystemNowMs() : UnixTimeMilliseconds(); }

        // A DoubleBar/IntBar sensor (the bar constructor ran).
        bool IsMetricBar() const { return is_bar_ && (type_ == HSM_SENSOR_TYPE_DOUBLE_BAR || type_ == HSM_SENSOR_TYPE_INT_BAR); }

        // A bar on the managed two-cadence schedule: metric-sampled or push-fed with partial posts.
        bool HasBarSchedule() const { return IsMetricBar() && (is_metric_driven_ || is_partial_posting_); }

        // Mirrors managed BarMonitoringSensorBase (#1428): two independent cadences over ONE bar of the
        // sensor's bar period. The scheduler's own period is the tick (BarTickPeriod); the partial post
        // (PostDataPeriod, metric_emit_period_ms_) keeps its own due time in metric_next_post_ms_. Each
        // post publishes a snapshot of the in-progress bar with a stable OpenTime, so the server stores
        // one bar per bar period, not one per post.
        void ConfigureBarSchedule()
        {
            post_period_ms_ = metric_bar_tick_ms_ > 0 ? metric_bar_tick_ms_ : kMetricBarSampleMs;
        }

        // Caller holds mutex_. The scheduler hint is the earlier of the two bar cadences.
        void PublishNextDueHintLocked()
        {
            int64_t due = HasBarSchedule() ? (std::min)(next_post_ms_, metric_next_post_ms_) : next_post_ms_;
            if (metric_refresh_next_ms_ < due)
                due = metric_refresh_next_ms_; // the source's auxiliary sampling tick (#1426)
            next_post_hint_.store(due);
        }

        bool TryBuildMetricBarJson(std::string& out_json, const std::shared_ptr<NativeCollector>& collector);
        hsm_metric_read_t ReadMetricSource(
            hsm_metric_sample_t& sample, const std::shared_ptr<NativeCollector>& collector, std::string& failure);
        void RunMetricRefreshIfDue(const std::shared_ptr<NativeCollector>& collector);

        // Anchor the auxiliary refresh cadence on now (bind, rebind after a recreate, restart).
        void ResetMetricRefreshBaseline()
        {
            metric_refresh_next_ms_ =
                metric_source_ && metric_source_->HasRefresh()
                    ? SteadyNowMs() + metric_source_->source.refresh_period_ms
                    : (std::numeric_limits<int64_t>::max)();
        }

        template <typename Accumulate>
        hsm_result_t AccumulateBar(Accumulate&& accumulate);

        std::weak_ptr<NativeCollector> collector_;
        std::string path_;
        hsm_sensor_type_t type_;
        bool is_last_value_;
        bool is_bar_ = false;
        mutable std::mutex mutex_;
        // Orders this sensor's bar publishes against each other (roll-on-add, the scheduled tick roll
        // and the partial post): held across snapshot + enqueue, never nested inside mutex_, and never
        // taken by the collector — so it cannot participate in a lock cycle (#1428).
        std::mutex publish_mutex_;
        std::string last_value_json_;
        hsm_sensor_status_t last_status_ = HSM_SENSOR_STATUS_OFF_TIME;
        std::string last_comment_;
        MonitoringBar bar_;

        // Periodic scheduling clock (real by default) + lock-free next-due hint read by the
        // scheduler without taking the sensor lock.
        std::shared_ptr<Clock> clock_;
        std::atomic<int64_t> next_post_hint_{ (std::numeric_limits<int64_t>::max)() };

        // Periodic (rate / function) state, guarded by mutex_.
        // Atomic: a sampler thread may enable partial posts on a built-in bar it created while running,
        // while the scheduler reads IsPeriodic() without the sensor lock.
        std::atomic<bool> is_periodic_{ false };
        int64_t post_period_ms_ = 0;
        int64_t next_post_ms_ = 0;
        double rate_sum_ = 0.0;
        hsm_sensor_status_t rate_status_ = HSM_SENSOR_STATUS_OK;
        std::string rate_comment_;
        int64_t rate_prev_ms_ = 0;
        bool rate_has_prev_ = false;
        hsm_int_function_t int_function_ = nullptr;
        hsm_int_values_function_t int_values_function_ = nullptr;
        void* function_user_data_ = nullptr;
        std::deque<int32_t> function_values_;
        int32_t function_max_cache_ = 0;

        // Metric-source-driven monitoring (#1164): a default/value sensor whose value each post
        // period comes from the installed metric-source factory (PDH/WMI/plugin). Set at AddDefault
        // (candidate) and bound at Start (driven). The bound source + the periodic state above are
        // touched only by the scheduler thread after Start, so they need no extra lock.
        bool is_metric_candidate_ = false;                // eligible: a value type that a metric source can drive
        bool is_metric_driven_ = false;                   // a source was bound at Start -> periodic reads
        bool is_partial_posting_ = false;                 // a push-fed built-in bar on the partial-post schedule
        bool is_built_in_push_bar_ = false;               // an internal sampler's bar: partial posts, never metric-bound
        bool metric_prime_pending_ = false;               // the Start tick's read only primes the source (not a sample)
        int64_t metric_post_period_ms_ = 0;               // post cadence (catalog post_period for default sensors)
        int64_t metric_bar_tick_ms_ = kMetricBarSampleMs; // bar sample cadence (managed BarTickPeriod)
        int64_t metric_emit_period_ms_ = 0;               // partial-bar post cadence / value post cadence once bound
        int64_t metric_next_post_ms_ = 0;                 // steady due time of the next partial-bar post (bars only)
        // Steady due time of the source's auxiliary refresh tick (#1426); max() when it has none.
        int64_t metric_refresh_next_ms_ = (std::numeric_limits<int64_t>::max)();
        std::unique_ptr<MetricSource> metric_source_;

        // File sensor identity.
        std::string file_name_;
        std::string file_extension_;

        mutable std::mutex registration_mutex_;
        std::string registration_json_;
        std::string registration_path_;
        hsm_sensor_type_t registration_type_ = HSM_SENSOR_TYPE_INT;
        RegistrationOptions registration_options_;
        uint64_t registration_version_ = 0;
        uint64_t posted_registration_version_ = 0;
        uint64_t refused_registration_version_ = 0; // 0: not refused
    };

    namespace tables = hsm::collector::tables;
    namespace large_files = hsm::collector::large_files;

#if defined(HSM_COLLECTOR_LARGE_FILES)
    // A new random id as 32 lower-case hex digits: the `source` of a routed file send (#1887, ADR-0022
    // point 20), so two sends with one name and size are never one file.
    std::string NewGuidText()
    {
        static const char digits[] = "0123456789abcdef";
        std::random_device device;
        std::string text;
        text.reserve(32);
        for (int word = 0; word < 4; ++word)
        {
            const std::uint32_t value = device();
            for (int nibble = 7; nibble >= 0; --nibble)
                text.push_back(digits[(value >> (nibble * 4)) & 0xF]);
        }
        return text;
    }
#endif

    // What a file value needs to travel on the file connection instead of a `list` frame (#1887,
    // ADR-0022 point 20): decided when it is about to be sent, from the frame limit of the session then.
    struct FileRoute
    {
        std::string path; // the sensor's full path
        std::shared_ptr<const std::string> content;
        std::string name;
        std::string extension;
        hsm_sensor_status_t status = HSM_SENSOR_STATUS_OK;
        std::string comment;
        int64_t time_ms = 0;
    };

    class NativeCollector : public std::enable_shared_from_this<NativeCollector>, private tables::TablePipelineHost
    {
    public:
        // 0 selects the managed CollectorOptions default for every numeric field
        // EXCEPT the dedup window, where 0 is a meaningful value (log immediately,
        // no dedup) and is passed through verbatim. Negative fields are rejected
        // before construction (hsm_collector_create validation).
        explicit NativeCollector(const hsm_collector_options_t& options)
            : access_key_(CopyString(options.access_key)),
              server_address_(CopyString(options.server_address)),
              port_(options.port),
              client_name_(CopyString(options.client_name)),
              module_(CopyString(options.module)),
              computer_name_(CopyString(options.computer_name)),
              max_queue_size_(options.max_queue_size > 0 ? options.max_queue_size : 20000),
              max_values_in_package_(options.max_values_in_package > 0 ? options.max_values_in_package : 1000),
              collect_period_ms_(options.package_collect_period_ms > 0 ? options.package_collect_period_ms : 15000),
              request_timeout_ms_(options.request_timeout_ms > 0 ? options.request_timeout_ms : 30000),
              max_sensors_(options.max_sensors > 0 ? options.max_sensors : 100000),
              allow_untrusted_certificate_(options.allow_untrusted_server_certificate),
              allow_plaintext_transport_(options.allow_plaintext_transport),
              dedup_window_ms_(options.exception_deduplicator_window_ms),
              max_deduplicated_messages_(options.max_deduplicated_messages > 0 ? options.max_deduplicated_messages : 1000)
        {
            // The scheduler reads time through clock_ (swappable before Start via SetClock) and
            // wakes at the earliest periodic due-time. Lock order is task -> collector: BOTH the
            // now and due callbacks lock the collector mutex (never the reverse), so clock_ is
            // never read unlocked even if a caller swaps it.
            scheduler_task_ = std::make_unique<ScheduledTask>(
                [this] {
                    std::lock_guard<std::mutex> guard(mutex_);
                    return clock_->SteadyNowMs();
                },
                [this] { return EarliestNextPostMs(); },
                [this] { TickPeriodicSensors(); });

            // Send seam default: record batches into sent_values_ (the behavior corpus and the
            // sent_count/get_sent_json accessors observe this). The HTTP build swaps in a real
            // libcurl POST via TestInstallHttpSender before Start.
            sender_ = [this](std::vector<std::string>& batch) { return RecordBatch(batch); };
        }

        // Test-only seam (no public C ABI surface): swap the scheduling clock before Start.
        // Existing sensors are re-pointed at it too, so a manual clock drives both the
        // scheduler wait and the sensors' due-checks.
        void SetClock(std::shared_ptr<Clock> clock)
        {
            {
                std::lock_guard<std::mutex> guard(mutex_);
                clock_ = clock;
                for (const auto& sensor : sensors_)
                    sensor.second->SetClock(clock_);
            }

            // The send queue stamps on the same clock, so a manual clock also drives the
            // "Package process time" waits. Taken after mutex_ is released: never nested.
            std::lock_guard<std::mutex> guard(queue_mutex_);
            queue_clock_ = std::move(clock);
        }

        void TestInstallManualClock(int64_t base_ms)
        {
            SetClock(std::make_shared<ManualClock>(base_ms, base_ms));
        }

        // Why a registration was rebuilt: the two carry different pointer-lifetime contracts for the
        // text hsm_collector_get_registration_json handed out (see RetireRegistrationLocked).
        enum class RegistrationChange
        {
            AlertAttached,
            DescriptionChanged,
            PreviousPathsChanged,
        };

        // A sensor's registration was rebuilt (an alert attached). Before Start nothing is needed —
        // Start records and posts the current payload. While the collector runs, the sensor's
        // registration for this run is re-recorded in place (so a runtime-created sensor records
        // ONE registration that carries its alerts, as the managed collector's does) and, on the
        // live transport, queued for the server again.
        void OnRegistrationChanged(const std::shared_ptr<NativeSensor>& sensor, RegistrationChange change)
        {
            std::lock_guard<std::mutex> guard(mutex_);
            if (!CanStartNewSensorsLocked())
                return;
            if (sensor->registration_index_ < registrations_.size())
            {
                RetireRegistrationLocked(std::move(registrations_[sensor->registration_index_]), change);
                registrations_[sensor->registration_index_] = sensor->RegistrationJson();
            }
#if defined(HSM_COLLECTOR_HTTP)
            if (send_wire_)
                QueueRuntimeRegistration(sensor);
#endif
        }

        // hsm_collector_get_registration_json hands out pointers into registrations_, so a replaced
        // text is kept rather than freed under a caller. An alert attach keeps it until the
        // collector is destroyed (the 0.9.1 contract; attaches are bounded by the host's alerts). A
        // description change (0.10.0, a new API with its own documented rule) — and a previous-paths
        // change (0.13.0) — keeps the latest kRetiredDescriptionTexts only: a host re-describing a
        // sensor on every replica change must not grow memory without limit.
        void RetireRegistrationLocked(std::string text, RegistrationChange change)
        {
            if (change == RegistrationChange::AlertAttached)
            {
                retired_registrations_.push_back(std::move(text));
                return;
            }
            retired_description_texts_.push_back(std::move(text));
            if (retired_description_texts_.size() > kRetiredDescriptionTexts)
                retired_description_texts_.pop_front();
        }

#if defined(HSM_COLLECTOR_HTTP)
        // Public live transport (HTTP build): swap the in-memory recording sender for a real libcurl
        // POST to the server's batch /list route, and switch payloads to the .NET server WIRE format
        // (Time ISO-8601, bar OpenTime/CloseTime, the Command/SensorType discriminators) so a real
        // HSM server accepts them. Registrations are POSTed to /commands at Start (PostRegistrationsWire).
        // Install before Start, same one-way contract as SetClock — the worker thread only reads
        // sender_/send_wire_ after Start, so the swap needs no lock. One transport per collector;
        // StopWorker Cancel()s an in-flight POST (the CancelPendingRequests primitive) and
        // ResetCancel()s right after the join, so the cancel never outlives the stop of the worker
        // it was meant to interrupt (#1432).
        void UseHttpTransport()
        {
            http_transport_ = std::make_unique<hsm::http::HttpTransport>(
                request_timeout_ms_, /*verify_peer=*/!allow_untrusted_certificate_);
            endpoints_ = hsm::http::MakeEndpoints(server_address_, port_, allow_plaintext_transport_);
            sender_ = [this](std::vector<std::string>& batch) { return HttpSendBatch(batch); };
            send_wire_ = true;
            use_session_ = false;
            // Large files (#1887) need the session: known from now on, so watches and files say so at once.
            if (auto* files = LargeFilesFor(false))
                files->SetTransportUnavailable("large files need the collector session transport, and this collector sends over HTTP "
                                               "(hsm_collector_use_session_transport)");
        }

        // The collector session as the transport (#1668): value batches and registrations travel as
        // frames on one WebSocket and nothing goes over the HTTP routes. Same install contract as
        // UseHttpTransport (before Start, one transport per collector). The session itself is
        // opened by Start and closed by Stop; here only the choice is recorded, because the
        // upgrade's headers include what the host may still set (extra request headers).
        void UseSessionTransport()
        {
            http_transport_.reset();
            endpoints_ = hsm::http::MakeEndpoints(server_address_, port_, allow_plaintext_transport_);
            sender_ = [this](std::vector<std::string>& batch) { return SessionSendBatch(batch); };
            send_wire_ = true;
            use_session_ = true;
            if (auto* files = LargeFilesFor(false))
                files->SetTransportUnavailable(std::string());
        }

        // The line of Start that names the configured server (#2006): the address the requests use,
        // without its userinfo (WithoutUserinfo: a credential has no business in a log line; the
        // access key is never part of the address, it travels in the Key header), and the transport
        // installed. Called by Start before anything is sent. A recording build installs no transport
        // and has no address to say.
        void LogSendAddress()
        {
            if (endpoints_.connection_address.empty())
                return;

            LogMessage(HSM_LOG_LEVEL_INFO,
                       "The collector sends to " + hsm::http::WithoutUserinfo(endpoints_.connection_address) + " over " + (use_session_ ? "the collector session" : "HTTP") + ".");
        }

        // Called by Start, before anything is sent. A new transport object for every run: the
        // previous one, if any, was stopped by the Stop that preceded this Start.
        void StartSessionTransport()
        {
            if (!use_session_)
                return;

            hsm::http::SessionOptions options;
            // "<scheme>://host[:port]/api/sensors" -> "ws[s]://host[:port]/api/sensors/session".
            options.url = endpoints_.connection_address + "/session";
            if (options.url.compare(0, 4, "http") == 0)
                options.url.replace(0, 4, "ws");
            options.verify_peer = !allow_untrusted_certificate_;
            options.headers = {
                { "Key", access_key_ },
                { "ClientName", client_name_ },
                { "X-Collector-Kind", "native" },
                { "X-Collector-Version", HSM_COLLECTOR_VERSION_STRING },
            };
            for (const auto& [hdr_name, hdr_value] : extra_request_headers_)
                options.headers.push_back({ hdr_name, hdr_value });
            options.log = [this](hsm::http::SessionLogLevel level, const std::string& message) {
                if (level == hsm::http::SessionLogLevel::Error)
                    LogError(message);
                else
                    LogMessage(level == hsm::http::SessionLogLevel::Info ? HSM_LOG_LEVEL_INFO : HSM_LOG_LEVEL_DEBUG, message);
            };
            // Directives the server pushes go where the X-Hsm-Directive headers go over HTTP.
            options.on_directive = [this](const std::string& directive) { DispatchServerDirective(directive); };

            auto made = std::make_shared<hsm::http::SessionTransport>(std::move(options));
            session_transport_ = made;
            made->Start();
        }

        // One request of the registration path, over whichever transport is installed, in the
        // shape the HTTP transport answers with. On a session the status is the ack's.
        hsm::http::HttpResponse PostCommands(const std::string& body, const std::vector<hsm::http::HttpHeader>& headers, int64_t timeout_ms)
        {
            if (!use_session_)
                return http_transport_->Post(endpoints_.CommandsList(), body, headers, timeout_ms);

            hsm::http::HttpResponse response;
            if (!session_transport_)
            {
                response.error = "no session";
                return response;
            }
            // The caller has already split a batch down to what fits. What is left too large is
            // one registration that cannot fit a frame on its own: it has no way to the server and
            // trying again does not change that, so it is answered here as the 413 an HTTP server
            // would give, which the caller treats as final. Zero room means no session, which is
            // the transport's to say.
            const size_t room = session_transport_->MaxBodyBytes();
            if (room != 0 && body.size() > room)
            {
                response.transport_ok = true;
                response.status_code = 413;
                response.error = "the registration is larger than a collector session frame";
                return response;
            }
            const auto result = session_transport_->Request("commands", body, timeout_ms);
            response.transport_ok = result.acked;
            response.status_code = result.status;
            response.error = result.error;
            response.body = result.body;
            response.cancelled_unsent = result.cancelled_unsent;
            return response;
        }

        // POST every registration as a wire AddOrUpdate batch to /commands (mirrors the C# command
        // queue, which batch-registers on Start). The wire registration already carries the
        // "Type":0 Command discriminator the server's CommandRequestBaseDeserializationConverter
        // keys on. A failure is logged and Start proceeds; the caller queues a retryable failure for
        // the worker (RetryRegistrations), so a server that is briefly down at Start still learns
        // the sensors' descriptions, units, TTLs and alerts (#1515).
        // `runtime` = a sensor registered AFTER Start — a built-in lazy source (top-CPU process,
        // network interface, service-status, TCP-rate) or any sensor the host creates, or attaches
        // an alert to, while the collector runs (FlushRuntimeRegistrations) — rather than the
        // connect-time batch. It changes the log label (no "on connect") and level (Debug, so
        // per-sample registrations do not spam the log). On success each sensor records the
        // registration version the server has seen.
        //
        // The outcome tells the caller whether to try again. The managed command queue re-enqueues
        // a package whose send failed and re-sends it after PackageCollectPeriod
        // (QueueProcessorBase.DispatchPackageAsync + DelayAfterFailureAsync); a command send does
        // not repeat inside itself (managed 3.6.3, #1659 A3). Native retries
        // on the worker's cycle, which is that same period: a transport failure (no HTTP response)
        // and a 5xx (a server restarting behind its proxy answers 502/503) are retried. A 4xx is
        // final, in managed too since 3.6.2 (#1659 A2): a rejected payload or key never succeeds
        // on repeat, and the values carrying the same key already report it.
        // Split: a batch that went out in several session frames and whose parts ended
        // differently. Each part is already settled (the parts to retry are queued), so the caller
        // has nothing to do; it is not Accepted, so no "registered" line is credited to it.
        enum class RegistrationPost
        {
            Accepted,
            Retry,
            Rejected,
            Split,
            // The log folder report only: the stop cut it before anything of it was given to the connection.
            Unsent,
        };

        RegistrationPost PostRegistrationsWire(const std::vector<std::shared_ptr<NativeSensor>>& sensors, bool runtime = false)
        {
            if (sensors.empty())
                return RegistrationPost::Accepted;

            // No session: nothing can be sent, so nothing is serialized. The session reports its
            // own state; this is the retry the caller already does for an unreachable server.
            if (use_session_ && (!session_transport_ || !session_transport_->IsUp()))
            {
                LogMessage(HSM_LOG_LEVEL_DEBUG, "Not registered " + std::to_string(sensors.size()) +
                                                    " sensor(s): no collector session; retrying on the next send cycle.");
                return RegistrationPost::Retry;
            }

            std::vector<uint64_t> versions;
            versions.reserve(sensors.size());
            std::string body = "[";
            for (size_t i = 0; i < sensors.size(); ++i)
            {
                if (i != 0)
                    body += ',';
                auto snapshot = sensors[i]->WireRegistrationSnapshot();
                body += snapshot.first;
                versions.push_back(snapshot.second);
            }
            body += "]";

            // A batch that does not fit one session frame is posted in halves, each acknowledged
            // and recorded on its own. One registration that does not fit on its own goes on and
            // is answered 413 by PostCommands.
            if (use_session_ && sensors.size() > 1)
            {
                const size_t room = session_transport_->MaxBodyBytes();
                if (room != 0 && body.size() > room)
                {
                    const auto middle = sensors.begin() + static_cast<std::ptrdiff_t>(sensors.size() / 2);
                    const std::vector<std::shared_ptr<NativeSensor>> first_half(sensors.begin(), middle);
                    const std::vector<std::shared_ptr<NativeSensor>> second_half(middle, sensors.end());
                    const RegistrationPost first = PostRegistrationsWire(first_half, runtime);
                    const RegistrationPost second = PostRegistrationsWire(second_half, runtime);
                    if (first == second && first != RegistrationPost::Split)
                        return first;

                    // The halves ended differently. The callers re-queue their whole input on
                    // Retry, which would post an accepted half again and a half refused with a
                    // 4xx on every cycle; so the half to retry is queued here and the caller is
                    // told there is nothing left for it to do.
                    if (first == RegistrationPost::Retry)
                        RetryRegistrations(first_half);
                    if (second == RegistrationPost::Retry)
                        RetryRegistrations(second_half);
                    return RegistrationPost::Split;
                }
            }

            const std::vector<hsm::http::HttpHeader> headers = {
                { "Key", access_key_ },
                { "ClientName", client_name_ },
                { "Content-Type", "application/json" },
            };

            // Inside the stop drain (a runtime registration flushed before the last values) the post
            // gets only what is left of the stop budget, like the drain's value sends (#1432).
            int64_t timeout_ms = request_timeout_ms_;
            if (stop_drain_active_)
            {
                const auto remaining = std::chrono::duration_cast<std::chrono::milliseconds>(
                                           stop_drain_deadline_ - std::chrono::steady_clock::now())
                                           .count();
                if (remaining <= 0)
                    return RegistrationPost::Retry;
                timeout_ms = (std::min<int64_t>)(timeout_ms, remaining);
            }

            const auto response = PostCommands(body, headers, timeout_ms);
            // Name a single sensor by path; the connect batch by count.
            const std::string what = sensors.size() == 1 ? "sensor " + sensors.front()->Path()
                                                         : std::to_string(sensors.size()) + " sensor(s)";
            if (!response.IsSuccess())
            {
                // HTTP status for parity with the value send-fail log; fall back to the transport
                // error text (e.g. "Could not connect to server") when no HTTP response arrived.
                const std::string reason = response.status_code > 0
                                               ? "HTTP " + std::to_string(response.status_code)
                                               : (response.error.empty() ? "no response" : response.error);
                const bool retry = response.status_code <= 0 || response.status_code >= 500;
                const std::string message = "Failed to register " + what + (runtime ? "" : " on connect") + ": " + reason +
                                            (retry ? "; retrying on the next send cycle." : ".");
                // On a session "no ack" is the state of the session, which the session reports
                // itself when it changes; repeating it for every registration attempt is noise.
                if (use_session_ && !response.transport_ok)
                    LogMessage(HSM_LOG_LEVEL_DEBUG, message);
                else
                    LogError(message);
                if (!retry)
                    for (size_t i = 0; i < sensors.size(); ++i)
                        sensors[i]->MarkRegistrationRefused(versions[i]);
                return retry ? RegistrationPost::Retry : RegistrationPost::Rejected;
            }

            for (size_t i = 0; i < sensors.size(); ++i)
                sensors[i]->MarkRegistrationPosted(versions[i]);
#if defined(HSM_COLLECTOR_LARGE_FILES)
            // A session's ack lists the paths it refused: such a sensor is not acknowledged (a routed file
            // send of it takes today's path, #1887). Nothing else reads the list.
            if (use_session_ && !response.body.empty())
            {
                const auto refused = nlohmann::json::parse(response.body, nullptr, /*allow_exceptions=*/false);
                if (refused.is_object())
                    for (size_t i = 0; i < sensors.size(); ++i)
                        if (refused.contains(sensors[i]->Path()))
                            sensors[i]->MarkRegistrationRefused(versions[i]);
            }
#endif
            if (runtime)
                LogMessage(HSM_LOG_LEVEL_DEBUG, "Registered " + what + ".");
            else
                LogMessage(HSM_LOG_LEVEL_INFO, "Registered " + what + " on connect.");
            return RegistrationPost::Accepted;
        }

        // Queue a sensor whose registration the server has not seen yet: created, or given an
        // alert, while the collector runs. The worker posts the queue at its next dispatch cycle,
        // before that cycle's values — the native counterpart of the managed command queue, which
        // sends a runtime AddOrUpdate on its own package period. Deferring to the cycle (instead of
        // posting inside the create call) lets a host attach alerts right after creating the sensor
        // and still register once, alerts included; an alert attached after the post re-queues the
        // sensor, so the server always ends with the full registration. pending_registrations_mutex_
        // is a leaf lock (taken under mutex_ from RegisterSensorLocked).
        void QueueRuntimeRegistration(const std::shared_ptr<NativeSensor>& sensor)
        {
            std::lock_guard<std::mutex> guard(pending_registrations_mutex_);
            for (const auto& pending : pending_registrations_)
                if (pending == sensor)
                    return;
            pending_registrations_.push_back(sensor);
        }

        // Queue sensors whose registration post failed retryably for the worker's next cycle — one
        // entry per sensor however often it fails, so a long outage costs no memory. A sensor the
        // server had already seen (a restart re-registers every sensor) is marked unseen first, or
        // the flush would skip it as posted. The retry is announced when it lands (rule #8).
        void RetryRegistrations(const std::vector<std::shared_ptr<NativeSensor>>& sensors)
        {
            for (const auto& sensor : sensors)
                sensor->MarkRegistrationUnposted();
            {
                std::lock_guard<std::mutex> guard(pending_registrations_mutex_);
                std::unordered_set<const NativeSensor*> queued;
                queued.reserve(pending_registrations_.size() + sensors.size());
                for (const auto& pending : pending_registrations_)
                    queued.insert(pending.get());
                for (const auto& sensor : sensors)
                {
                    if (queued.insert(sensor.get()).second)
                        pending_registrations_.push_back(sensor);
                    // Marked with the push, under the same lock: a flush that swaps the queue either
                    // takes these sensors and their marks together or neither.
                    retried_registrations_.insert(sensor.get());
                }
            }
        }

        // A direct registration post (the Start batch, a built-in source's sensor) whose retryable
        // failure is handed to the worker instead of being dropped.
        void PostRegistrationsOrRetry(const std::vector<std::shared_ptr<NativeSensor>>& sensors, bool runtime)
        {
            if (PostRegistrationsWire(sensors, runtime) == RegistrationPost::Retry)
                RetryRegistrations(sensors);
        }

        // Post every queued registration the server has not seen (worker cycle / stop drain). A post
        // that got no HTTP response or a 5xx re-queues them for the next cycle; a 4xx does not (it
        // would repeat forever). Either failure is logged (dedup'd).
        void FlushRuntimeRegistrations()
        {
            std::vector<std::shared_ptr<NativeSensor>> pending;
            std::unordered_set<const NativeSensor*> retried;
            {
                // Take the retry marks in the same section as the swap, so they always describe the
                // sensors taken: a retry queued by another thread (a built-in source's sampler) after
                // the swap keeps both its sensors and its marks for the next cycle. A retried sensor
                // that is no longer due (the next Start batch landed it) drops its mark here, so a
                // later or concurrent post is never credited with a recovery that did not happen.
                std::lock_guard<std::mutex> guard(pending_registrations_mutex_);
                pending.swap(pending_registrations_);
                retried.swap(retried_registrations_);
            }
            std::vector<std::shared_ptr<NativeSensor>> due;
            size_t due_retried = 0;
            for (auto& sensor : pending)
            {
                if (!sensor->RegistrationPostPending())
                    continue;
                if (retried.count(sensor.get()) != 0)
                    ++due_retried;
                due.push_back(std::move(sensor));
            }
            if (due.empty())
                return;
            const RegistrationPost outcome = PostRegistrationsWire(due, /*runtime=*/true);
            if (outcome == RegistrationPost::Retry)
                RetryRegistrations(due);
            // The recovery line counts only the sensors whose earlier post failed, not a runtime
            // registration that happened to share this flush (#1528).
            else if (outcome == RegistrationPost::Accepted && due_retried != 0)
                LogMessage(HSM_LOG_LEVEL_INFO,
                           "Registered " + std::to_string(due_retried) + " sensor(s) after an earlier failed attempt.");
        }

        // POST the module's log folder (#2118 part 4) as a LogFolder command, ALWAYS in a request of its
        // own: a server that predates the command refuses the whole body (its deserializer throws on the
        // unknown Type) and registrations in the same body would be lost with it. A 4xx is final. No answer
        // or any 5xx is tried again later (SendLogFolderWhenDue): a 5xx is a server or its proxy that
        // restarts, or an HSMServer before 3.43.0, which answers 500 to a command it does not know for good.
        // Each status is said once per report (log_folder_said_). A 200 whose per-path errors name the
        // module's node is a refusal of the server, logged (also when it took the folder and refused some
        // declared kinds: its answer says which, and nothing is retried).
        RegistrationPost PostLogFolderWire(const LogFolderSource& source, const std::string& folder, const std::vector<LogKindDeclaration>& kinds)
        {
            const std::string node = LogFolderNodePath(source.computer_name, source.module);
            if (use_session_ && (!session_transport_ || !session_transport_->IsUp()))
            {
                LogMessage(HSM_LOG_LEVEL_DEBUG, "The log folder of " + node + " was not reported: no collector session.");
                return RegistrationPost::Retry;
            }

            const std::string body = "[" + BuildWireLogFolderJson(source.computer_name, source.module, folder, kinds) + "]";
            const std::vector<hsm::http::HttpHeader> headers = {
                { "Key", access_key_ },
                { "ClientName", client_name_ },
                { "Content-Type", "application/json" },
            };

            // Inside the stop drain the post gets only what is left of the stop budget, like a runtime
            // registration flushed there.
            int64_t timeout_ms = request_timeout_ms_;
            if (stop_drain_active_)
            {
                const auto remaining = std::chrono::duration_cast<std::chrono::milliseconds>(
                                           stop_drain_deadline_ - std::chrono::steady_clock::now())
                                           .count();
                if (remaining <= 0)
                    return RegistrationPost::Retry;
                timeout_ms = (std::min<int64_t>)(timeout_ms, remaining);
            }

            const auto response = PostCommands(body, headers, timeout_ms);
            if (!response.IsSuccess())
            {
                const std::string reason = response.status_code > 0
                                               ? "HTTP " + std::to_string(response.status_code)
                                               : "no answer (" + (response.error.empty() ? std::string("no response") : response.error) + ")";
                const bool retry = response.status_code <= 0 || response.status_code >= 500;
                if (!retry)
                {
                    LogError("The server refused the log folder report of " + node + ": " + reason +
                             ". A server that predates log folder reports does not take them; it is not sent again until the next Start or report.");
                    return RegistrationPost::Rejected;
                }
                if (log_folder_stopping_.load(std::memory_order_acquire))
                    // Cut by the stop, which is no failure.
                    return response.cancelled_unsent ? RegistrationPost::Unsent : RegistrationPost::Retry;
                {
                    std::lock_guard<std::mutex> guard(mutex_);
                    if (!log_folder_said_.insert((std::max<int64_t>)(response.status_code, 0)).second)
                        return RegistrationPost::Retry;
                }
                // The managed collector's words. After the stop drain nothing sends the report again but the next Start.
                const std::string message = "The server did not take the log folder report of " + node + ": " + reason +
                                            (stop_drain_active_
                                                 ? std::string(". It is sent again at the next Start; HSMServer before 3.43.0 never takes it.")
                                                 : ". It is sent again, ever more rarely (up to every " +
                                                       std::to_string(log_folder_retry_max_ms_.load() / 60000) +
                                                       " min), until the server takes it; HSMServer before 3.43.0 never does.");
                // On a session "no ack" is the state of the session, which it reports itself.
                if (use_session_ && !response.transport_ok)
                    LogMessage(HSM_LOG_LEVEL_DEBUG, message);
                else
                    LogError(message);
                return RegistrationPost::Retry;
            }

            // The answer lists the commands the server refused, by path (an empty object, or nothing, when
            // it took them all).
            if (!response.body.empty())
            {
                const auto refused = nlohmann::json::parse(response.body, nullptr, /*allow_exceptions=*/false);
                if (refused.is_object())
                {
                    const auto entry = refused.find(node);
                    if (entry != refused.end())
                    {
                        LogError("The server refused the log folder report of " + node + ": " +
                                 (entry->is_string() ? entry->get<std::string>() : entry->dump()));
                        return RegistrationPost::Rejected;
                    }
                }
            }

            LogMessage(HSM_LOG_LEVEL_INFO, "Reported the log folder of " + node + ": " + folder +
                                               (kinds.empty() ? std::string() : " with " + std::to_string(kinds.size()) + " declared kind(s)"));
            return RegistrationPost::Accepted;
        }

        void SetLogFolderRetryForTests(int64_t first_ms, int64_t max_ms)
        {
            log_folder_retry_first_ms_.store(first_ms);
            log_folder_retry_max_ms_.store(max_ms);
        }

        // No attempt is made while the collector runs, so the stop drain makes the first one. Set before Start.
        void HoldLogFolderReportForTests() { log_folder_held_for_tests_.store(true); }

        static int64_t SteadyMs()
        {
            return std::chrono::duration_cast<std::chrono::milliseconds>(std::chrono::steady_clock::now().time_since_epoch()).count();
        }

        // The pause after `failures` failed attempts (1 for the first): 15 s, then twice as long each time,
        // up to 30 min. The managed collector has the same numbers (LogFolderReporter.DelayAfter).
        int64_t LogFolderRetryDelayMs(int failures) const
        {
            const int64_t max = log_folder_retry_max_ms_.load();
            int64_t delay = log_folder_retry_first_ms_.load();
            for (int i = 1; i < failures && delay < max; ++i)
                delay *= 2;
            return (std::min)(delay, max);
        }

        // The pending report goes as soon as it may, on the report's own thread: the worker, and so the
        // registrations and the values, never wait for the answer to it. The thread exists only in a
        // collector that has reported a folder. Caller holds mutex_, with the state Starting or Running, so
        // a stop, which leaves that state first, joins the thread afterwards; and with log_folder_may_launch_.
        void LaunchLogFolderReportLocked()
        {
            log_folder_stopping_.store(false, std::memory_order_release);
            log_folder_turn_ms_ = 0;
            log_folder_due_ms_.store(SteadyMs(), std::memory_order_release);
            log_folder_task_.Start();
            log_folder_task_.Wake();
        }

        // One due attempt, on the report's thread. Only the latest folder and kinds are ever pending: a flag,
        // not a queue, so an outage costs no memory however many reports come meanwhile; a newer report
        // replaces the pending one and goes at once. An attempt needs a session where the collector is on
        // one, and lets the registrations that wait go first, for kLogFolderRegistrationsWaitMs at most: one
        // the server keeps refusing does not hold the report.
        void SendLogFolderWhenDue()
        {
            const int64_t now = SteadyMs();
            const int64_t poll = (std::max<int64_t>)(10, (std::min<int64_t>)(collect_period_ms_, 1000));
            const bool session_down = use_session_ && (!session_transport_ || !session_transport_->IsUp());
            bool registrations_wait = false;
            {
                std::lock_guard<std::mutex> guard(pending_registrations_mutex_);
                registrations_wait = !pending_registrations_.empty();
            }

            LogFolderSource source;
            std::string folder;
            std::vector<LogKindDeclaration> kinds;
            uint64_t version = 0;
            {
                std::lock_guard<std::mutex> guard(mutex_);
                if (!log_folder_post_pending_ || log_folder_stopping_.load(std::memory_order_acquire))
                {
                    log_folder_due_ms_.store(kLogFolderNotDue, std::memory_order_release);
                    return;
                }
                if (session_down || log_folder_held_for_tests_.load())
                {
                    log_folder_due_ms_.store(now + poll, std::memory_order_release);
                    return;
                }
                if (log_folder_turn_ms_ == 0)
                    log_folder_turn_ms_ = now;
                if (registrations_wait && now - log_folder_turn_ms_ < kLogFolderRegistrationsWaitMs)
                {
                    log_folder_due_ms_.store(now + poll, std::memory_order_release);
                    return;
                }
                source = log_source_;
                folder = log_folder_;
                kinds = log_kinds_;
                version = log_folder_version_;
                ++log_folder_attempts_;
                // Until the answer; a report that comes meanwhile makes itself due.
                log_folder_due_ms_.store(kLogFolderNotDue, std::memory_order_release);
            }

            const RegistrationPost outcome = PostLogFolderWire(source, folder, kinds);

            std::lock_guard<std::mutex> guard(mutex_);
            if (version != log_folder_version_)
                return;
            if (outcome == RegistrationPost::Unsent)
            {
                --log_folder_attempts_; // as it was before this attempt, for the stop drain
                return;
            }
            if (outcome != RegistrationPost::Retry)
            {
                log_folder_post_pending_ = false;
                return;
            }
            log_folder_turn_ms_ = 0;
            log_folder_due_ms_.store(SteadyMs() + LogFolderRetryDelayMs(log_folder_attempts_), std::memory_order_release);
        }

        // The report's part of the stop drain, after the registrations and the values: one attempt for a
        // report that has had none yet, within what is left of the budget. An attempt the stop cut before
        // anything of it was given to the connection is none. A report that waits for a retry, or whose request
        // may have left when the stop cut it, is left to the next Start, which sends the folder again in any
        // case: it does not go twice in one stop, and a server that never answers it does not make the stop longer.
        void FlushUntriedLogFolderReport()
        {
            LogFolderSource source;
            std::string folder;
            std::vector<LogKindDeclaration> kinds;
            {
                std::lock_guard<std::mutex> guard(mutex_);
                const bool untried = log_folder_post_pending_ && log_folder_attempts_ == 0;
                log_folder_post_pending_ = false;
                if (!untried)
                    return;
                source = log_source_;
                folder = log_folder_;
                kinds = log_kinds_;
            }
            PostLogFolderWire(source, folder, kinds);
        }

        // The folder that is kept becomes the report to deliver, in place of one that still waits.
        void NewLogFolderReportLocked()
        {
            log_folder_post_pending_ = true;
            ++log_folder_version_;
            log_folder_attempts_ = 0;
            log_folder_said_.clear();
        }
#endif

        // hsm_collector_report_log_folder (#2118 part 4). The last folder accepted is kept (under mutex_)
        // and sent by every Start; a call while the collector is starting or running is also recorded at
        // once and, on a live transport, posted on the report's own thread (SendLogFolderWhenDue), apart
        // from the worker; until Start has posted the registrations it is left to Start. A call while stopped (or stopping) only stores the folder. A refused call keeps
        // the folder reported before, and every refusal is logged through the error channel (rule 8).
        // hsm_collector_report_log_folder_with_kinds (#2118 part 5b) adds the kinds the module declares:
        // copied here (outside the lock), kept with the folder and replaced with it, so the last call wins
        // for both. No kinds (a count of 0) is "declares none", which takes back the kinds declared before.
        // hsm_collector_report_log_folder_for names another host and module than the options' (nullptr: the
        // options'), kept with the folder like the kinds.
        hsm_result_t ReportLogFolder(const char* folder, const hsm_log_kind_t* kinds = nullptr, size_t kind_count = 0,
                                     const char* computer_name = nullptr, const char* module = nullptr)
        {
            // The checks are in the managed collector's order, so one bad call says the same in both.
            // Blank counts as none: the node's path skips a blank part, so the report would name no module.
            if (module != nullptr && IsBlank(module))
                return RefuseLogFolder(HSM_RESULT_INVALID_ARGUMENT, "the module of the folder is empty");
            if (module == nullptr && IsBlank(module_))
                return RefuseLogFolder(HSM_RESULT_INVALID_STATE, "the collector has no module (set the module of the collector options)");
            if (folder == nullptr || IsBlank(folder))
                return RefuseLogFolder(HSM_RESULT_INVALID_ARGUMENT, "the folder is empty");
            if (kinds == nullptr && kind_count != 0)
                return RefuseLogFolder(HSM_RESULT_INVALID_ARGUMENT, "the kinds are NULL with a count of " + std::to_string(kind_count));

            // Only what would make an obviously broken request is refused here, in the managed collector's
            // order and words; the server checks the rest and refuses a bad kind alone.
            std::vector<LogKindDeclaration> copies;
            copies.reserve(kind_count);
            for (size_t i = 0; i < kind_count; ++i)
            {
                const hsm_log_kind_t& kind = kinds[i];
                if (kind.name == nullptr || IsBlank(kind.name))
                    return RefuseLogFolder(HSM_RESULT_INVALID_ARGUMENT, "the declared kind " + std::to_string(i) + " has no name");
                if (kind.mask == nullptr || IsBlank(kind.mask))
                    return RefuseLogFolder(HSM_RESULT_INVALID_ARGUMENT,
                                           "the declared kind " + std::to_string(i) + " (" + kind.name + ") has no mask");

                LogKindDeclaration copy;
                copy.name = kind.name;
                copy.mask = kind.mask;
                if (kind.start_pattern != nullptr)
                    copy.start_pattern = std::string(kind.start_pattern);
                if (kind.vrl != nullptr)
                    copy.vrl = std::string(kind.vrl);
                copies.push_back(std::move(copy));
            }

            {
                std::lock_guard<std::mutex> guard(mutex_);
                if (state_ != CollectorState::Disposed)
                {
                    log_source_ = { computer_name != nullptr ? std::string(computer_name) : computer_name_,
                                    module != nullptr ? std::string(module) : module_ };
                    log_folder_ = folder;
                    log_kinds_ = std::move(copies);
                    if (CanStartNewSensorsLocked())
                    {
                        RecordLogFolderReportLocked();
#if defined(HSM_COLLECTOR_HTTP)
                        if (send_wire_)
                        {
                            NewLogFolderReportLocked();
                            // Not yet while Start is making the session (its thread would read it) or posting
                            // the registrations, which go first: Start launches what is pending then.
                            if (log_folder_may_launch_)
                                LaunchLogFolderReportLocked();
                        }
#endif
                    }
                    ClearError();
                    return HSM_RESULT_OK;
                }
            }
            return RefuseLogFolder(HSM_RESULT_INVALID_STATE, "the collector is disposed");
        }

        // Caller holds no lock (LogError publishes on a sensor, which takes mutex_).
        hsm_result_t RefuseLogFolder(hsm_result_t result, const std::string& reason)
        {
            const std::string message = "The log folder was not reported: " + reason + ".";
            SetError(result, message);
            LogError(message);
            return result;
        }

        // Records the report of the current folder as due (caller holds mutex_): counted, and its text kept among
        // the last kKeptLogFolderReports, so a collector that reports often or starts many times holds a bounded
        // amount however long it runs.
        void RecordLogFolderReportLocked()
        {
            log_folder_reports_.push_back(BuildLogFolderReportText(log_source_.computer_name, log_source_.module, log_folder_, log_kinds_));
            ++log_folder_report_total_;
            while (log_folder_reports_.size() > kKeptLogFolderReports)
                log_folder_reports_.pop_front();
        }

        size_t LogFolderReportCount() const
        {
            std::lock_guard<std::mutex> guard(mutex_);
            return log_folder_report_total_;
        }

        hsm_result_t LogFolderReportJson(size_t index, const char** out_json) const
        {
            if (out_json == nullptr)
                return HSM_RESULT_INVALID_ARGUMENT;

            std::lock_guard<std::mutex> guard(mutex_);
            const size_t first_kept = log_folder_report_total_ - log_folder_reports_.size();
            if (index >= log_folder_report_total_ || index < first_kept)
            {
                *out_json = nullptr;
                return SetError(HSM_RESULT_NOT_FOUND, index >= log_folder_report_total_
                                                          ? "Log folder report was not found."
                                                          : "Log folder report is no longer kept (only the last two are).");
            }

            // This thread's copy, never a pointer into the collector: another thread may record two more reports and
            // drop the text while the caller reads it, and the C++ wrapper copies it only after this call has
            // returned. Two buffers in turn, as many as the texts kept, so a thread may hold both.
            static thread_local std::string buffers[kKeptLogFolderReports];
            static thread_local size_t last = 0;
            const size_t next = (last + 1) % kKeptLogFolderReports;
            buffers[next] = log_folder_reports_[index - first_kept];
            last = next;
            *out_json = buffers[next].c_str();
            ClearError();
            return HSM_RESULT_OK;
        }

        // Outgoing payload format selector. On the live HTTP path (send_wire_) values/bars serialize
        // to the .NET server WIRE format; otherwise the canonical/behavior-corpus format the
        // in-memory recording sender (and the conformance harness) assert on. send_wire_ is set once
        // before Start and read without a lock (same one-way contract as sender_).
        std::string OutgoingValueJson(
            const std::string& path,
            hsm_sensor_type_t type,
            const std::string& value_json,
            hsm_sensor_status_t status,
            const std::string& comment)
        {
            if (send_wire_)
                return BuildWireValueJson(type, value_json, comment, comment.empty(), status, UnixTimeMilliseconds(), path);
            return BuildValueJson(path, type, value_json, status, comment);
        }

        std::string OutgoingBarJson(const MonitoringBar& bar, const std::string& path)
        {
            if (send_wire_)
                return BuildWireBarJson(bar, UnixTimeMilliseconds(), path);
            return MonitoringBarJson(bar, path);
        }

        // A file value in the outgoing format, as OutgoingValueJson does for the other values. On a
        // live transport it is the FileSensorValue wire (`List<byte>` as a numeric array); before
        // #1660 step 2b it went out in the canonical form below on every transport, which the
        // server cannot read, so over HTTP the whole /list batch around it was refused and sent
        // again on every cycle. The comment is always a string, as the managed file sensor sends
        // it (its AddValue and SendFile pass "" when no comment is given).
        std::string OutgoingFileJson(
            const std::string& path,
            const std::string& content,
            const std::string& name,
            const std::string& extension,
            hsm_sensor_status_t status,
            const std::string& comment,
            int64_t time_ms)
        {
            if (send_wire_)
                return BuildWireFileJson(extension, name, content, comment, /*comment_is_null=*/false, status, time_ms, path);

            // Canonical cross-language file payload (string content asserted as UTF-8 text).
            std::ostringstream json;
            json << "{"
                 << "\"Type\":" << static_cast<int>(HSM_SENSOR_TYPE_FILE) << ","
                 << "\"Path\":\"" << EscapeJson(path) << "\","
                 << "\"Value\":\"" << EscapeJson(content) << "\","
                 << "\"Name\":\"" << EscapeJson(name) << "\","
                 << "\"Extension\":\"" << EscapeJson(extension) << "\","
                 << "\"Status\":" << static_cast<int>(status) << ","
                 << "\"Comment\":\"" << EscapeJson(comment) << "\","
                 << "\"UnixTimeMs\":" << time_ms << "}";
            return json.str();
        }

        // Surface a metric-source read failure through the deduplicated error log so a wedged live
        // reader is visible instead of degrading silently (the PeriodicTask silent-death lesson).
        // recreated=true: the source was rebuilt and the sensor keeps trying; false: the factory
        // declined to rebuild it, so the sensor stops reporting until the next Start.
        void LogMetricSourceError(const std::string& path, bool recreated, const std::string& detail = std::string())
        {
            const std::string suffix = detail.empty() ? std::string() : (" " + detail);
            LogError(
                recreated ? ("Metric source for '" + path + "' failed to read; recreated it." + suffix)
                          : ("Metric source for '" + path + "' is unavailable; sensor will not report until restart." +
                             suffix));
        }

        // A source that reported a read failure. For HSM_METRIC_READ_SAMPLE_ERROR the source is
        // still usable, so nothing is recreated — the failure is only made visible (#1426).
        //
        // Two different strings come out of one failure, matching managed exactly:
        //   * the ERROR CHANNEL gets "Sensor: <path>, <reason>" — managed AddException formats
        //     "Sensor: {SensorPath}, {ex}";
        //   * the returned REASON is what the sensor puts on the Error-status value it posts —
        //     managed BuildSensorValue's catch arm uses ex.Message alone as the comment.
        static std::string MetricFailureReason(const std::string& detail)
        {
            return detail.empty() ? "metric source read failed" : detail;
        }

        std::string ReportMetricSampleError(const std::string& path, const std::string& detail)
        {
            const std::string reason = MetricFailureReason(detail);
            LogError("Sensor: " + path + ", " + reason);
            return reason;
        }

        // Advance the installed manual clock and wake the scheduler so it re-evaluates the
        // virtual due-time at once (no real-time wait).
        void TestAdvanceClock(int64_t delta_ms)
        {
            std::shared_ptr<Clock> clock;
            {
                std::lock_guard<std::mutex> guard(mutex_);
                clock = clock_;
            }

            if (auto* manual = dynamic_cast<ManualClock*>(clock.get()))
                manual->AdvanceMs(delta_ms);

            scheduler_task_->Wake();
            if (auto* pipeline = TablePipelineForTests())
                pipeline->WakeTick();
        }

        // ---- Table sensors (#1848) ---------------------------------------------------------------

        hsm_result_t SetTableOptions(const hsm_table_options_t& options)
        {
            constexpr std::size_t tick_end = offsetof(hsm_table_options_t, tick_period_ms) + sizeof(options.tick_period_ms);
            constexpr std::size_t buffer_end = offsetof(hsm_table_options_t, max_buffer_bytes) + sizeof(options.max_buffer_bytes);
            constexpr std::size_t backlog_end = offsetof(hsm_table_options_t, max_backlog_bytes) + sizeof(options.max_backlog_bytes);
            const std::int64_t tick = options.struct_size >= tick_end ? options.tick_period_ms : 0;
            const std::int64_t buffer = options.struct_size >= buffer_end ? options.max_buffer_bytes : 0;
            const std::int64_t backlog = options.struct_size >= backlog_end ? options.max_backlog_bytes : 0;
            if (tick < 0 || (tick > 0 && tick < 1000) || buffer < 0 || backlog < 0)
                return SetError(HSM_RESULT_INVALID_ARGUMENT, "Table options: the tick period is at least 1000 ms, and no value is negative.");

            std::lock_guard<std::mutex> guard(tables_mutex_);
            if (tables_)
                return SetError(HSM_RESULT_INVALID_STATE, "Table options are set before the first table sensor is created.");
            table_options_.tick_period_ms = tick > 0 ? tick : 10000;
            table_options_.max_buffer_bytes = buffer > 0 ? buffer : 64LL * 1024 * 1024;
            table_options_.max_backlog_bytes = backlog > 0 ? backlog : 64LL * 1024 * 1024;
            ClearError();
            return HSM_RESULT_OK;
        }

        hsm_result_t CreateTableSensor(const std::string& path, const std::vector<tables::TableRegistrationColumn>& columns,
                                       const std::string& description, std::int64_t keep_history_ms, bool at_product,
                                       std::shared_ptr<tables::TableSensor>& out)
        {
            {
                std::lock_guard<std::mutex> guard(mutex_);
                if (state_ == CollectorState::Disposed)
                    return SetError(HSM_RESULT_INVALID_STATE, "Collector is disposed.");
            }

            // The managed form: the location prefix as for every sensor, then the server's normalization.
            const std::string full = at_product ? path : computer_name_ + "/" + module_ + "/" + path;
            const std::string normalized = tables::NormalizeTablePath(full);
            std::string error;
            if (!tables::CheckTablePath(normalized, path, tables::TableBlockLimits{}.max_table_id_length, error))
                return SetError(HSM_RESULT_INVALID_ARGUMENT, error);

            // A mistake of the call makes no pipeline.
            {
                tables::TableSchema schema;
                if (!tables::TablePipeline::BuildSchema(columns, schema, error))
                    return SetError(HSM_RESULT_INVALID_ARGUMENT, error);
            }

            if (before_table_create_lock_for_tests_)
                before_table_create_lock_for_tests_();

            tables::TablePipeline* pipeline = nullptr;
            {
                std::lock_guard<std::mutex> guard(tables_mutex_);
                // Decided under the lock Dispose takes too: a create racing a dispose is either before it
                // (and its sensor is disposed with the rest) or after it, refused with nothing made.
                if (tables_disposed_)
                    return SetError(HSM_RESULT_INVALID_STATE, "Collector is disposed.");
                // The first table sensor makes the pipeline: a collector without one pays nothing.
                if (!tables_)
                    tables_ = std::make_unique<tables::TablePipeline>(static_cast<tables::TablePipelineHost&>(*this), table_options_);
                pipeline = tables_.get();

                std::string reason;
                const auto channel = TableChannelFor(reason);
                if (!pipeline->CreateSensor(normalized, columns, description, keep_history_ms, channel, reason, out, error))
                    return SetError(HSM_RESULT_INVALID_ARGUMENT, error);

                // A table sensor created while the collector runs starts the pipeline's run at once.
                if (tables_may_run_ && !pipeline->Running())
                {
                    AttachTableChannel(channel);
                    pipeline->Start(channel, reason);
                }
            }
            // Reports reach the host's logger only here, with no lock held: a logger may call back
            // into the collector (create a table sensor, read its stats) on this thread.
            pipeline->FlushReports();
            ClearError();
            return HSM_RESULT_OK;
        }

        // The last-error string for a table call that the C boundary refuses.
        hsm_result_t TableFail(hsm_result_t result, std::string message) const
        {
            return SetError(result, std::move(message));
        }

        // Test seams (#1848): a recording channel and a manual tick, both before the first table sensor.
        void TestInstallTableChannel(std::shared_ptr<tables::ITableChannel> channel)
        {
            std::lock_guard<std::mutex> guard(tables_mutex_);
            test_table_channel_ = std::move(channel);
        }

        void TestSetManualTableTick(bool manual)
        {
            std::lock_guard<std::mutex> guard(tables_mutex_);
            table_options_.manual_tick = manual;
        }

#if defined(HSM_COLLECTOR_HTTP) && defined(HSM_COLLECTOR_TABLES)
        // The session table channel when one was made (#1848 part 4), for tests.
        std::shared_ptr<tables::SessionTableChannel> TestSessionTableChannel()
        {
            std::lock_guard<std::mutex> guard(tables_mutex_);
            return session_table_channel_;
        }

        // Shortens the channel's pauses in tests; before the first table sensor.
        void TestSetSessionTableChannelOptions(std::function<void(tables::SessionTableChannelOptions&)> adjust)
        {
            std::lock_guard<std::mutex> guard(tables_mutex_);
            session_table_options_for_tests_ = std::move(adjust);
        }
#endif

        void TestSetBeforeTableCreateLock(std::function<void()> hook)
        {
            before_table_create_lock_for_tests_ = std::move(hook);
        }

        tables::TablePipeline* TablePipelineForTests()
        {
            std::lock_guard<std::mutex> guard(tables_mutex_);
            return tables_.get();
        }

        // Drive the error-routing/dedup path directly (the production routes — validation
        // drops, shutdown discards — are hard to fire deterministically from a unit test).
        void TestLogError(const std::string& message)
        {
            LogError(message);
        }

        ~NativeCollector()
        {
            // The large file uploader first: it uses the session and the collector's functions.
            StopLargeFiles();
            // The table pipeline's tick and delivery thread (joined by its Dispose, idempotent).
            if (tables_)
                tables_->Dispose();
            // Terminal teardown (destroy without an explicit dispose/stop): reclaim ALL worker
            // threads — there is no observable place left to drain into. Every Stop* is idempotent
            // via its joinable()/stop-flag guard, so this is safe whether or not Dispose() ran. The
            // samplers MUST be joined here too: a still-running thread (e.g. the self-monitor, which
            // starts on the module/queue groups) left joinable would make its std::thread member's
            // destructor call std::terminate.
            StopScheduler();
            StopTopCpuSampler();
            StopNetworkSpeedSampler();
            StopTcpFailureRateSampler();
            StopWindowsInfoSampler();
            StopServiceStatusSampler();
            StopSelfMonitor();
            StopWorker();
#if defined(HSM_COLLECTOR_HTTP)
            if (session_transport_)
                session_transport_->Stop(0);
#endif
        }

        // Start: Stopped -> Starting -> Running. Idempotent (Running/Starting -> no-op),
        // rejected once Disposed. The op lock serializes the whole transition against
        // Stop/Dispose so listeners observe a consistent order.
        hsm_result_t Start()
        {
            std::lock_guard<std::mutex> op_guard(op_mutex_);

            // The state flip to Starting AND the registration snapshot happen under one lock:
            // otherwise a CreateSensor interleaving between them would be both in this snapshot
            // and self-register via RegisterSensorLocked (Starting qualifies), double-counting
            // its AddOrUpdate. Every start re-registers every sensor (mirrors C# InitAsync).
            // RegistrationJson is immutable, so reading it under the collector lock keeps the
            // one-way lock order. Map iteration order is unspecified — fixtures assert counts.
            std::vector<std::shared_ptr<NativeSensor>> sensors_snapshot;
            std::vector<std::string> start_values;
            {
                std::lock_guard<std::mutex> guard(mutex_);

                if (state_ == CollectorState::Disposed)
                    return SetError(HSM_RESULT_INVALID_STATE, "Collector is disposed.");

                if (state_ == CollectorState::Running || state_ == CollectorState::Starting)
                {
                    ClearError();
                    return HSM_RESULT_OK;
                }

                state_ = CollectorState::Starting;
#if defined(HSM_COLLECTOR_HTTP)
                log_folder_may_launch_ = false; // until this Start has made its session and posted the registrations
#endif
                ++start_epoch_; // opens a new run for the version markers (#1433)
                ClearError();

                sensors_snapshot.reserve(sensors_.size());
                for (const auto& sensor : sensors_)
                {
                    sensors_snapshot.push_back(sensor.second);
                    sensor.second->registration_index_ = registrations_.size();
                    registrations_.push_back(sensor.second->RegistrationJson());
                }

                // Take the one-shot Start values queued during pre-Start registration; enqueued below
                // once the dispatcher is up (the state is Starting now, so the data gate accepts them).
                start_values.swap(deferred_start_values_);

                // Every Start sends the module's log folder when one was reported (#2118 part 4): recorded
                // now, posted below after the registration batch, in a request of its own.
                if (!log_folder_.empty())
                {
                    RecordLogFolderReportLocked();
#if defined(HSM_COLLECTOR_HTTP)
                    if (send_wire_)
                        NewLogFolderReportLocked();
#endif
                }
            }

            NotifyLifecycle(CollectorState::Starting);

#if defined(HSM_COLLECTOR_HTTP)
            // Which server this run sends to, and over which transport (#2006): said before the
            // session is opened and the registration is posted.
            LogSendAddress();
#endif

            // Bind metric sources (#1164): ask the installed factory for a reader per candidate path.
            // A bound sensor becomes periodic, so binding must precede ResetPeriodicBaseline (which
            // seeds the due-time) and the scheduler start. With no factory installed, candidates stay
            // registration-only (CreateMetricSource returns null). Runs on the Start thread; the
            // bound source is read only on the scheduler thread thereafter.
            for (const auto& sensor : sensors_snapshot)
            {
                if (sensor->IsMetricCandidate())
                {
                    if (auto source = CreateMetricSource(sensor->Path()))
                        sensor->BindMetricSource(std::move(source));
                    else if (sensor->IsBuiltInBar())
                        sensor->EnablePartialPosts(); // push-fed built-in bar: tick-roll + partial posts (#1428)
                }
                else if (sensor->IsBuiltInPushBar())
                {
                    // An internal sampler's bar (network speed): partial posts, never factory-bound.
                    sensor->EnablePartialPosts();
                }
            }

            // Re-arm periodic sensors outside the collector lock (sensor locks are never taken
            // under it): the first post fires immediately, and a restarted rate sensor must not
            // divide by the stopped gap (fresh elapsed baseline — mirrors C# InitAsync).
            for (const auto& sensor : sensors_snapshot)
                sensor->ResetPeriodicBaseline();

#if defined(HSM_COLLECTOR_HTTP)
            // Register every sensor on the server (wire AddOrUpdate batch -> /commands) before the
            // worker starts dispatching values, so a real server knows the sensors first. Recording
            // builds (conformance) never set send_wire_, so this is a no-op there. A server that is
            // down or restarting (a 5xx from its proxy) gets the batch again on every worker cycle
            // until it accepts it (#1515), like the managed command queue's re-enqueue.
            // On a session nothing can be sent before it is up, and Start does not wait for it:
            // the registration batch below then fails at once and is retried by the worker on
            // every cycle until the session accepts it, like a server that is down over HTTP.
            StartSessionTransport();

            if (send_wire_)
            {
                PostRegistrationsOrRetry(sensors_snapshot, /*runtime=*/false);
                // The log folder after the registrations, alone, on a thread of its own: the one kept, or one
                // reported since this Start began. From here on a report launches itself.
                std::lock_guard<std::mutex> guard(mutex_);
                log_folder_may_launch_ = true;
                if (log_folder_post_pending_)
                    LaunchLogFolderReportLocked();
            }
#endif

            StartWorker();
            StartScheduler();
            StartTopCpuSampler();
            StartNetworkSpeedSampler();
            StartTcpFailureRateSampler();
            StartWindowsInfoSampler();
            StartServiceStatusSampler();
            StartSelfMonitor();

            // Drain the one-shot Start values now the worker is up.
            for (auto& json : start_values)
                Enqueue(std::move(json));

            // The table sensors' run (#1848), when the collector has a table sensor. Whether they can
            // send is decided here, at every Start.
            StartTables();

            // Large files (#1887): whether this run can send them, and their uploader.
            StartLargeFiles();

            // Version sensors mark every Start, not just the first (#1433): managed re-Inits and
            // re-Starts every sensor on each collector start, so ProductVersionSensor.StartAsync
            // posts its "Start:" value again after a restart.
            for (auto& json : BuildVersionMarkerValues(/*starting*/ true))
                Enqueue(std::move(json));

            {
                std::lock_guard<std::mutex> guard(mutex_);
                state_ = CollectorState::Running;
            }

            NotifyLifecycle(CollectorState::Running);
            return HSM_RESULT_OK;
        }

        // Stop: Running -> Stopping -> Stopped. Idempotent (Stopped/Disposed -> no-op).
        hsm_result_t Stop()
        {
            // A logger called on the large file uploader's thread must not stop the collector: the stop
            // would join that thread on itself.
            if (OnLargeFileThread())
                return SetError(HSM_RESULT_INVALID_STATE, "Stop was called on the large file uploader's thread (from the logger); it is refused.");
            std::lock_guard<std::mutex> op_guard(op_mutex_);
            return StopCore(/*terminal=*/false);
        }

        // Caller holds op_mutex_. Drives the stop transition exactly once (Stopped/Disposed
        // are no-ops), firing the Stopping/Stopped notifications around the flush+drain.
        // Dispose reuses this so a dispose racing an in-flight Stop joins on op_mutex_ and
        // sees Stopped here — exactly one stopped-notification, no duplicate flush.
        // `terminal` = this stop is a Dispose, not a graceful stop: the drain gets the shorter
        // terminal budget (managed ShutdownMode.TerminalDispose), because a disposing host is on
        // its way out and must not wait the graceful ceiling for a hung server (#1432).
        hsm_result_t StopCore(bool terminal)
        {
            std::vector<std::shared_ptr<NativeSensor>> sensors_snapshot;
            {
                std::lock_guard<std::mutex> guard(mutex_);

                if (state_ == CollectorState::Stopped || state_ == CollectorState::Disposed)
                {
                    ClearError();
                    return HSM_RESULT_OK;
                }

                state_ = CollectorState::Stopping;
                sensors_snapshot.reserve(sensors_.size());
                for (const auto& sensor : sensors_)
                    sensors_snapshot.push_back(sensor.second);

                ClearError();
            }

            NotifyLifecycle(CollectorState::Stopping);

            // Phase 1: stop the periodic scheduler and the optional top-CPU sampler. Posts racing
            // the state flip are dropped by the CanAcceptData gate; rate sums / function posts are
            // deliberately NOT flushed (a partial-window rate is alert-noise risk — only bars
            // preserve data at stop).
            StopScheduler();
            StopTopCpuSampler();
            StopNetworkSpeedSampler();
            StopTcpFailureRateSampler();
            StopWindowsInfoSampler();
            StopServiceStatusSampler();
            StopSelfMonitor();

            // Large files (#1887): the upload in progress is cut (it continues after the next Start) and
            // the uploader is joined, before the session it uses is closed. The routed values no begin was
            // answered for go back to the queue only once the worker is joined (#2013, below).
            StopLargeFileUploader();

            // The table sensors (#1848): rows are refused from now on, the tick is joined, every buffer
            // is taken and packed, and the losses so far go to the overflow sensor through the fold
            // below. Their delivery drains beside the value drain further down. One stop budget, from
            // here, covers their final pack and their delivery.
            tables::TablePipeline* const tables = BeginTableStop(StopDrainBudgetMs(terminal));

            // The self-monitor loop folds overflow once per collect cycle; drops counted since its
            // last pass would otherwise vanish with it. Fold them now, so the flush below carries
            // them (managed adds each drop to the overflow bar at once, and flushes it on stop).
            // Without the Queue overflow sensor nothing is ever folded, so the counter still holds
            // the whole run's drops at the log below, which then has to say so (#1508).
            // Whether the drops have a sensor to go to is the registration state, read apart from
            // the fold: a fold that throws (allocation failure) must not make the log below claim
            // the sensor is not registered.
            const bool overflow_reported = queue_overflow_registered_.load(std::memory_order_acquire);
            try
            {
                PostOverflowDelta(SelfMonitorSnapshot());
            }
            catch (...)
            {
                // A stats post must never break Stop.
            }
            // The overflow sensor's bar of this run is about to be published: later table losses stay
            // in the table ledger and go to the stop line below.
            overflow_bar_closed_.store(true, std::memory_order_release);

            // Dispose bound metric sources now the scheduler has stopped reading them (managed
            // dispose-on-stop; #1164). A restart rebinds via the factory.
            for (const auto& sensor : sensors_snapshot)
                sensor->ResetMetricSource();

            // Phase 2: flush sensors — last-value snapshots and non-empty partial bars — into
            // the queue, bypassing the data gate (this is the explicit stop-flush path).
            std::vector<std::string> flushed;
            for (const auto& sensor : sensors_snapshot)
            {
                SensorSnapshot snapshot;
                if (sensor->TryGetLastValueSnapshot(snapshot))
                    flushed.push_back(OutgoingValueJson(snapshot.path, snapshot.type, snapshot.value_json, snapshot.status, snapshot.comment));

                std::string bar_json;
                if (sensor->TryFlushBarJson(bar_json))
                    flushed.push_back(std::move(bar_json));
            }

            for (auto& json : flushed)
                Enqueue(std::move(json));

            // Version sensors mark the stop (#1433): managed ProductVersionSensor.StopAsync sends
            // its version with a "Stop: <time>" comment before the data processor drains, so the
            // value rides out on the same stop flush. Enqueued here, ahead of the drain below.
            for (auto& json : BuildVersionMarkerValues(/*starting*/ false))
                Enqueue(std::move(json));

            // Phase 3: stop the dispatcher and drain everything still queued. Against a reachable
            // server the drain DELIVERS it (the flushed partial bars, the last values, anything
            // posted just before Stop); a send failure or an exhausted stop budget drops the
            // remainder (the graceful stop must not hang on a dead transport) — same contract as
            // the C# stop flush.
            if (before_worker_stop_for_tests_)
                before_worker_stop_for_tests_();
            StopWorker();
            // The routed values no begin was answered for, back to the queue for the drain below (#2013): given
            // back while the worker still ran, one could be sent by it, its send cancelled by StopWorker after
            // the server had stored it, re-enqueued, and sent a second time by the drain.
            ReleaseRoutedLargeFiles();
            if (tables != nullptr)
                tables->StartDrain();
            DrainQueueOnStop(terminal);
            // When it returns, no thread of the table run exists.
            if (tables != nullptr)
                tables->FinishDrain();

            // The table connection closes before the session (the server closes a table connection
            // whose session ended, and would otherwise do it first), within what is left of the
            // table stop budget, at most a second; with the budget spent the close frame is written
            // once and nothing is waited for.
            CloseTableChannel();

#if defined(HSM_COLLECTOR_HTTP)
            // After the drain, which used the session if it was up. A graceful stop gives the
            // close handshake a moment, so the server sees a normal closure.
            if (session_transport_)
                session_transport_->Stop(terminal ? 0 : kSessionCloseLingerMs);
#endif

            {
                std::lock_guard<std::mutex> guard(mutex_);
                state_ = CollectorState::Stopped;
            }

            // Values lost after the final Queue overflow fold above (an in-flight send failing into
            // a full queue before the worker is joined, evictions by the stop flush's own enqueues,
            // or by values posted while Stopping) can no longer reach this run's bar, which is
            // already flushed. Log them instead (rule #8), and keep them out of the next run's first
            // cycle, which must not report the previous run's drops (#1480 review). Taken after the
            // flip to Stopped: the data gate is closed, so nothing is counted after this.
            // Without the Queue overflow sensor this line is the run's only report of its drops, so
            // it says so and is logged at Error, the native logger's level above Info (rule #8;
            // the C ABI has no Warning level).
            const std::int64_t unreported = queue_overflow_count_.exchange(0, std::memory_order_relaxed);
            if (unreported > 0 && overflow_reported)
                LogMessage(HSM_LOG_LEVEL_INFO,
                           "Collector stop: " + std::to_string(unreported) +
                               " value(s) dropped from the full send queue after the final Queue overflow report.");
            else if (unreported > 0)
                LogMessage(HSM_LOG_LEVEL_ERROR,
                           "Collector stop: " + std::to_string(unreported) +
                               " value(s) dropped from the full send queue during this run (Queue overflow sensor "
                               "not registered).");

            // The one stop line of the table sensors: the rows the run lost that are in no published
            // bar of the Queue overflow sensor. It closes the run's table ledger.
            if (tables != nullptr)
            {
                const std::int64_t table_rows = tables->CloseLedger();
                if (table_rows > 0)
                {
                    try
                    {
                        LogMessage(HSM_LOG_LEVEL_ERROR,
                                   "Collector stop: " + std::to_string(table_rows) +
                                       " table row(s) were lost during this run and are not in the Queue overflow sensor "
                                       "(not registered, or reported after it published its last bar).");
                    }
                    catch (...)
                    {
                        // The rows are counted on their sensors; a line that cannot be built must not
                        // break the stop (nor a destroy that runs it).
                    }
                }
            }

            NotifyLifecycle(CollectorState::Stopped);
            return HSM_RESULT_OK;
        }

        // Dispose: terminal, idempotent, never throws. Stops first if active (firing
        // Stopping/Stopped, like the managed Dispose-from-active path), then Disposed.
        void Dispose()
        {
            if (OnLargeFileThread())
            {
                // See Stop. Said once: the flag is set first, so a logger that calls Dispose again on the line
                // below returns without a second line.
                if (!dispose_on_uploader_said_.exchange(true))
                    LogError("Dispose was called on the large file uploader's thread (from the logger); it is refused.");
                return;
            }
            std::lock_guard<std::mutex> op_guard(op_mutex_);

            {
                std::lock_guard<std::mutex> guard(mutex_);
                if (state_ == CollectorState::Disposed)
                    return;
            }

            StopCore(/*terminal=*/true);

            // Handed-over large files not sent are not kept across a restart: said and counted now.
            if (large_files::LargeFiles* files = LargeFilesFor(false))
                files->Dispose([this](bool error, const std::string& message) { error ? LogError(message) : LogMessage(HSM_LOG_LEVEL_INFO, message); },
                               [this] { TryReportDroppedTableRows(1); });

            {
                std::lock_guard<std::mutex> guard(mutex_);
                state_ = CollectorState::Disposed;
            }

            // Every later call of a table sensor handle is refused from here on, and every later create.
            // The pipeline is disposed after the lock: it joins threads, and nothing it does needs the lock.
            tables::TablePipeline* pipeline = nullptr;
            {
                std::lock_guard<std::mutex> guard(tables_mutex_);
                tables_disposed_ = true;
                pipeline = tables_.get();
            }
            if (pipeline != nullptr)
                pipeline->Dispose();
            // No listener notification for Disposed — mirrors the managed collector, which
            // fires only ToStopping/ToStopped on dispose-from-active and nothing once stopped.
        }

        hsm_collector_status_t Status() const
        {
            std::lock_guard<std::mutex> guard(mutex_);
            return ToPublicStatus(state_);
        }

        // TestConnection is callable in any state (mirrors ConnectionResult). The in-memory
        // sender is always reachable until the HTTP transport lands (#1096); a disposed
        // collector reports invalid state instead of a phantom healthy connection.
        hsm_result_t TestConnection()
        {
            std::lock_guard<std::mutex> guard(mutex_);
            if (state_ == CollectorState::Disposed)
                return SetError(HSM_RESULT_INVALID_STATE, "Collector is disposed.");

            ClearError();
            return HSM_RESULT_OK;
        }

        hsm_result_t AddLifecycleListener(hsm_lifecycle_callback_t callback, void* user_data)
        {
            if (callback == nullptr)
                return HSM_RESULT_INVALID_ARGUMENT;

            // Guarded by its own mutex (not op_mutex_): NotifyLifecycle snapshots under this
            // lock and invokes OUTSIDE it, so a callback that registers another listener does
            // not deadlock on a held lock, and the listener vector is never mutated mid-iteration.
            std::lock_guard<std::mutex> guard(listeners_mutex_);
            lifecycle_listeners_.push_back(LifecycleListener{ callback, user_data });
            return HSM_RESULT_OK;
        }

        void SetLogger(hsm_log_callback_t callback, void* user_data)
        {
            std::lock_guard<std::mutex> guard(logger_mutex_);
            log_callback_ = callback;
            log_user_data_ = user_data;
        }

        // Install the built-in rolling file sink (parity with the managed NLog default). Complements
        // SetLogger: both the callback (if any) and the file receive every message. Call before Start.
        // A second call swaps the sink; an empty directory clears it. The replaced sink is flushed and
        // joined outside the lock so a swap never stalls concurrent logging.
        void EnableFileLogging(const std::string& directory, hsm_log_level_t min_level)
        {
            std::unique_ptr<FileLogger> logger =
                directory.empty() ? nullptr : std::make_unique<FileLogger>(directory, min_level);
            std::unique_ptr<FileLogger> old;
            {
                std::lock_guard<std::mutex> guard(logger_mutex_);
                old = std::move(file_logger_);
                file_logger_ = std::move(logger);
            }
            // `old`'s destructor (drain + join) runs here, outside logger_mutex_.
        }

        hsm_result_t CreateSensor(
            const char* path,
            hsm_sensor_type_t type,
            bool is_last_value,
            const std::string& default_value_json,
            std::shared_ptr<NativeSensor>& out_sensor,
            const RegistrationOptions& registration = InstantRegistrationDefaults())
        {
            if (!IsValidPath(path))
                return SetError(HSM_RESULT_INVALID_ARGUMENT, "Sensor path must not be empty.");

            std::lock_guard<std::mutex> guard(mutex_);
            const auto sensor_path = CalculateSystemPath(path, registration);

            // Registration is closed while Stopping/Disposed: reject without crashing the host
            // (returns an inert null handle), mirroring the managed CanRegisterSensors gate.
            if (!CanRegisterSensorsLocked())
            {
                out_sensor.reset();
                return SetError(HSM_RESULT_INVALID_STATE, "Collector is not accepting sensor registrations.");
            }

            const auto existing = sensors_.find(sensor_path);
            if (existing != sensors_.end())
            {
                // IsPeriodic() closes the cross-family hole: a function-int sensor also has
                // Type == INT / is_last_value == false and must not be returned as an instant
                // int handle (the periodic/file create paths guard symmetrically).
                if (existing->second->Type() != type || existing->second->IsLastValue() != is_last_value || existing->second->IsPeriodic())
                {
                    out_sensor.reset();
                    return SetError(HSM_RESULT_INVALID_ARGUMENT, "Sensor path is already registered with a different type.");
                }

                out_sensor = existing->second;
                ClearError();
                return HSM_RESULT_OK;
            }

            // A registered path returns its existing handle above (idempotent, not counted);
            // a genuinely new sensor is capped at MaxSensors (managed registration cap).
            if (sensors_.size() >= static_cast<size_t>(max_sensors_))
            {
                out_sensor.reset();
                return SetError(HSM_RESULT_LIMIT_EXCEEDED, "MaxSensors limit reached.");
            }

            auto sensor = std::make_shared<NativeSensor>(weak_from_this(), sensor_path, type, is_last_value, default_value_json);
            RegisterSensorLocked(sensor, type, sensor_path, registration);
            sensors_.emplace(sensor_path, sensor);
            out_sensor = std::move(sensor);

            ClearError();
            return HSM_RESULT_OK;
        }

        // Shared registration-cap/idempotency body for a bar sensor at an already-resolved sensor_path.
        // Caller holds mutex_. Mirrors the managed CanRegisterSensors gate (reject inert while
        // Stopping/Disposed), the duplicate-path-is-idempotent rule (same handle, not counted), and the
        // MaxSensors cap. The plain and default-catalog bar creates differ only in how they compute
        // sensor_path + registration; they share this block so the cap/idempotency logic lives once.
        hsm_result_t RegisterBarSensorLocked(
            const std::string& sensor_path,
            hsm_sensor_type_t type,
            int64_t bar_period_ms,
            int32_t precision,
            const RegistrationOptions& registration,
            std::shared_ptr<NativeSensor>& out_sensor)
        {
            if (!CanRegisterSensorsLocked())
            {
                out_sensor.reset();
                return SetError(HSM_RESULT_INVALID_STATE, "Collector is not accepting sensor registrations.");
            }

            const auto existing = sensors_.find(sensor_path);
            if (existing != sensors_.end())
            {
                if (existing->second->Type() != type)
                {
                    out_sensor.reset();
                    return SetError(HSM_RESULT_INVALID_ARGUMENT, "Sensor path is already registered with a different type.");
                }

                out_sensor = existing->second;
                ClearError();
                return HSM_RESULT_OK;
            }

            if (sensors_.size() >= static_cast<size_t>(max_sensors_))
            {
                out_sensor.reset();
                return SetError(HSM_RESULT_LIMIT_EXCEEDED, "MaxSensors limit reached.");
            }

            auto sensor = std::make_shared<NativeSensor>(weak_from_this(), sensor_path, type, bar_period_ms, precision);
            RegisterSensorLocked(sensor, type, sensor_path, registration);
            sensors_.emplace(sensor_path, sensor);
            out_sensor = std::move(sensor);

            ClearError();
            return HSM_RESULT_OK;
        }

        hsm_result_t CreateBarSensor(
            const char* path,
            hsm_sensor_type_t type,
            int64_t bar_period_ms,
            int32_t precision,
            std::shared_ptr<NativeSensor>& out_sensor)
        {
            if (!IsValidPath(path))
                return SetError(HSM_RESULT_INVALID_ARGUMENT, "Sensor path must not be empty.");

            std::lock_guard<std::mutex> guard(mutex_);
            RegistrationOptions bar_registration; // Statistics:0 default; bars emit DisplayUnit:null
            bar_registration.has_display_unit = false;
            return RegisterBarSensorLocked(BuildSensorPath(path), type, bar_period_ms, precision, bar_registration, out_sensor);
        }

        // Bar create with a caller-built registration (full SensorOptions surface). The bar-specific
        // baseline (DisplayUnit:null) is applied by the caller before this; shares RegisterBarSensorLocked.
        hsm_result_t CreateBarSensor(
            const char* path,
            hsm_sensor_type_t type,
            int64_t bar_period_ms,
            int32_t precision,
            RegistrationOptions registration,
            std::shared_ptr<NativeSensor>& out_sensor)
        {
            if (!IsValidPath(path))
                return SetError(HSM_RESULT_INVALID_ARGUMENT, "Sensor path must not be empty.");

            std::lock_guard<std::mutex> guard(mutex_);
            // The options decide the anchor (computer / module / product), as for an instant sensor.
            // Until 0.9.0 this used the module path unconditionally, so is_computer_sensor only
            // forced IsSingletonSensor and the bar still landed under <computer>/<module>/.
            const auto sensor_path = CalculateSystemPath(path, registration);
            return RegisterBarSensorLocked(sensor_path, type, bar_period_ms, precision, registration, out_sensor);
        }

        hsm_result_t CreatePeriodicSensor(
            const char* path,
            hsm_sensor_type_t type,
            int64_t post_period_ms,
            hsm_int_function_t int_function,
            hsm_int_values_function_t int_values_function,
            void* function_user_data,
            int32_t max_cache_size,
            std::shared_ptr<NativeSensor>& out_sensor,
            const RegistrationOptions* registration_override = nullptr)
        {
            if (!IsValidPath(path))
                return SetError(HSM_RESULT_INVALID_ARGUMENT, "Sensor path must not be empty.");

            std::lock_guard<std::mutex> guard(mutex_);
            // A rate-with-options registration carries the anchor (computer / module / product);
            // the plain periodic creates have no options and stay module-anchored. (Before 0.9.0
            // the override was ignored here, like the bar path above.)
            const auto sensor_path = registration_override != nullptr
                                         ? CalculateSystemPath(path, *registration_override)
                                         : BuildSensorPath(path);

            // Registration is closed while Stopping/Disposed: reject without crashing the host
            // (returns an inert null handle), mirroring the managed CanRegisterSensors gate.
            if (!CanRegisterSensorsLocked())
            {
                out_sensor.reset();
                return SetError(HSM_RESULT_INVALID_STATE, "Collector is not accepting sensor registrations.");
            }

            const auto existing = sensors_.find(sensor_path);
            if (existing != sensors_.end())
            {
                // The callback-shape check closes the intra-periodic INT ambiguity: a no-params
                // function and a values-function both register Type == INT, and returning the
                // other flavor's sensor from create would hand back a type-confused handle.
                if (existing->second->Type() != type ||
                    !existing->second->IsPeriodic() ||
                    !existing->second->MatchesPeriodicShape(int_function, int_values_function))
                {
                    out_sensor.reset();
                    return SetError(HSM_RESULT_INVALID_ARGUMENT, "Sensor path is already registered with a different type.");
                }

                out_sensor = existing->second;
                ClearError();
                return HSM_RESULT_OK;
            }

            // A registered path returns its existing handle above (idempotent, not counted);
            // a genuinely new sensor is capped at MaxSensors (managed registration cap).
            if (sensors_.size() >= static_cast<size_t>(max_sensors_))
            {
                out_sensor.reset();
                return SetError(HSM_RESULT_LIMIT_EXCEEDED, "MaxSensors limit reached.");
            }

            auto sensor = std::make_shared<NativeSensor>(
                weak_from_this(), sensor_path, type, post_period_ms,
                int_function, int_values_function, function_user_data, max_cache_size);
            RegistrationOptions periodic_registration; // Statistics:0, DisplayUnit:0 (member defaults)
            if (registration_override != nullptr)
                periodic_registration = *registration_override; // rate-with-options: full surface
            else if (type == HSM_SENSOR_TYPE_RATE)
                periodic_registration.unit = 3000; // RateSensorOptions default Unit = ValueInSecond
            RegisterSensorLocked(sensor, type, sensor_path, periodic_registration);
            sensors_.emplace(sensor_path, sensor);
            out_sensor = std::move(sensor);

            ClearError();
            return HSM_RESULT_OK;
        }

        hsm_result_t CreateFileSensor(
            const char* path,
            const char* default_file_name,
            const char* extension,
            std::shared_ptr<NativeSensor>& out_sensor)
        {
            if (!IsValidPath(path))
                return SetError(HSM_RESULT_INVALID_ARGUMENT, "Sensor path must not be empty.");

            std::lock_guard<std::mutex> guard(mutex_);
            const auto sensor_path = BuildSensorPath(path);

            // Registration is closed while Stopping/Disposed: reject without crashing the host
            // (returns an inert null handle), mirroring the managed CanRegisterSensors gate.
            if (!CanRegisterSensorsLocked())
            {
                out_sensor.reset();
                return SetError(HSM_RESULT_INVALID_STATE, "Collector is not accepting sensor registrations.");
            }

            const auto existing = sensors_.find(sensor_path);
            if (existing != sensors_.end())
            {
                if (existing->second->Type() != HSM_SENSOR_TYPE_FILE)
                {
                    out_sensor.reset();
                    return SetError(HSM_RESULT_INVALID_ARGUMENT, "Sensor path is already registered with a different type.");
                }

                out_sensor = existing->second;
                ClearError();
                return HSM_RESULT_OK;
            }

            // A registered path returns its existing handle above (idempotent, not counted);
            // a genuinely new sensor is capped at MaxSensors (managed registration cap).
            if (sensors_.size() >= static_cast<size_t>(max_sensors_))
            {
                out_sensor.reset();
                return SetError(HSM_RESULT_LIMIT_EXCEEDED, "MaxSensors limit reached.");
            }

            auto sensor = std::make_shared<NativeSensor>(
                weak_from_this(), sensor_path, CopyString(default_file_name), CopyString(extension));
            RegisterSensorLocked(sensor, HSM_SENSOR_TYPE_FILE, sensor_path, RegistrationOptions{});
            sensors_.emplace(sensor_path, sensor);
            out_sensor = std::move(sensor);

            ClearError();
            return HSM_RESULT_OK;
        }

        // Allocate an alert owned by the collector; the returned pointer is stable for the
        // collector's lifetime and is handed back as the opaque hsm_alert_t handle. Alerts are
        // built single-threaded by the caller before attachment; the lock only guards the vector.
        AlertData* CreateAlertData(hsm_alert_kind_t kind)
        {
            std::lock_guard<std::mutex> guard(mutex_);
            auto alert = std::make_shared<AlertData>();
            alert->kind = kind;
            alert_data_.push_back(alert);
            return alert.get();
        }

        // ServiceCommandsSensor: a string sensor at ".module/Service commands" (the CalculateSystemPath
        // computer/module prefix is applied as for any sensor) with the managed Description and the
        // implicit IfReceivedNewValue -> ThenSendNotification("[$product] $value - $comment") alert.
        hsm_result_t CreateServiceCommandsSensor(std::shared_ptr<NativeSensor>& out_sensor)
        {
            RegistrationOptions registration = InstantRegistrationDefaults();
            registration.description =
                "This is a special sensor that sends information about various critical commands (Start, Stop, "
                "Update, Restart, etc.) and information about the initiator.";
            // Prototype defaults (InstantSensorOptionsPrototype): TTL = TimeSpan.MaxValue ("never") and
            // EnableForGrafana = true. ServiceSensorOptions is an EnumSensorOptions -> DisplayUnit null
            // (Statistics = None(0) is the universal default).
            registration.has_ttl_ticks = true;
            registration.ttl_ticks = (std::numeric_limits<int64_t>::max)();
            registration.enable_grafana = TriBool::True;
            registration.has_display_unit = false;

            AlertData alert;
            alert.kind = HSM_ALERT_KIND_INSTANT;
            AlertConditionData received;
            received.combination = HSM_ALERT_COMBINATION_AND;
            received.property = HSM_ALERT_PROP_NEW_SENSOR_DATA;
            received.operation = HSM_ALERT_OP_RECEIVED_NEW_VALUE;
            received.target_type = HSM_ALERT_TARGET_LAST_VALUE;
            received.target_is_null = true;
            alert.conditions.push_back(received);
            alert.has_template = true;
            alert.template_text = "[$product] $value - $comment";
            registration.alerts.push_back(std::move(alert));

            // ServiceCommandsPrototype: RevealDefaultPath(this, Category=null, SensorName) -> the
            // ".module/Service commands" prototype path (then CalculateSystemPath adds the prefix).
            const std::string prototype_path = RevealDefaultPath(std::string{}, "Service commands", false);
            return CreateSensor(prototype_path.c_str(), HSM_SENSOR_TYPE_STRING, false, std::string{}, out_sensor, registration);
        }

        // Register one built-in catalog sensor (#1099). Bar kinds route through a registration-aware
        // bar create; everything else reuses the instant CreateSensor path. The default-sensor
        // Description is intentionally a short deterministic line (not the byte-pinned contract),
        // except the queue-stat rows, which carry the managed text (ComposeDefaultDescription).
        hsm_result_t AddDefaultSensor(
            hsm_default_sensor_t id,
            const hsm_default_sensor_params_t* params,
            std::shared_ptr<NativeSensor>& out_sensor)
        {
            const DefaultSensorDef* def = FindDefaultSensorDef(id);
            if (def == nullptr)
                return SetError(HSM_RESULT_INVALID_ARGUMENT, "Unknown default sensor id.");

            const char* process_name = params != nullptr ? params->process_name : nullptr;
            const char* disk_letter = params != nullptr ? params->disk_letter : nullptr;
            const char* interface_name = params != nullptr ? params->interface_name : nullptr;

            const std::string name = ResolveDefaultSensorName(*def, disk_letter, interface_name);
            const std::string category = ResolveDefaultCategory(*def, process_name);
            RegistrationOptions registration = BuildDefaultRegistration(*def, name);
            registration.description =
                ComposeDefaultDescription(*def, max_queue_size_, max_values_in_package_, collect_period_ms_);
            const std::string prototype_path = RevealDefaultPath(category, name, def->is_computer);

            const hsm_result_t rc = def->is_bar
                                        ? CreateDefaultBarSensor(prototype_path, def->type, kDefaultBarPeriodMs, kDefaultBarPrecision, registration, out_sensor)
                                        : CreateSensor(prototype_path.c_str(), def->type, false, std::string{}, out_sensor, registration);

            // Mark value-typed default sensors as metric candidates (#1164): at Start the installed
            // metric-source factory (PDH/WMI/plugin) is asked for a reader for this path; if it binds,
            // the sensor posts live values each post_period. Non-value default sensors (bool/string/
            // enum/version/timespan heartbeat/self-diagnostic feeds) are not metric-driven.
            // TimeSpan joined the list in #1426: the disk-space prediction is the one TimeSpan-typed
            // catalog row with a live reader, now that the seam can carry a non-double value.
            if (rc == HSM_RESULT_OK && out_sensor &&
                (def->type == HSM_SENSOR_TYPE_DOUBLE_BAR || def->type == HSM_SENSOR_TYPE_INT_BAR ||
                 def->type == HSM_SENSOR_TYPE_DOUBLE || def->type == HSM_SENSOR_TYPE_INT ||
                 (def->type == HSM_SENSOR_TYPE_TIMESPAN && IsDiskPrediction(id))))
            {
                out_sensor->MarkMetricCandidate(def->post_period_ms, kMetricBarSampleMs);
            }

            // Remember where collector errors go. From now on every deduplicated error the collector
            // emits is also posted to this sensor — the managed MessageDeduplicator action does
            // exactly that (logger.Error + CollectorErrors.SendCollectorError), and without it a
            // native error is visible only in a log file nobody watches (#1426, root rule #8).
            if (rc == HSM_RESULT_OK && out_sensor && id == HSM_DEFAULT_COLLECTOR_ERRORS)
            {
                std::lock_guard<std::mutex> guard(logger_mutex_);
                collector_errors_path_ = out_sensor->Path();
            }

            return rc;
        }

        // Bar variant of CreateSensor: a default monitoring bar sensor needs the full RegistrationOptions
        // (unit / statistics / alerts / computer anchoring) and CalculateSystemPath, which the plain
        // CreateBarSensor path does not carry.
        hsm_result_t CreateDefaultBarSensor(
            const std::string& prototype_path,
            hsm_sensor_type_t type,
            int64_t bar_period_ms,
            int32_t precision,
            const RegistrationOptions& registration,
            std::shared_ptr<NativeSensor>& out_sensor)
        {
            if (!IsValidPath(prototype_path.c_str()))
                return SetError(HSM_RESULT_INVALID_ARGUMENT, "Sensor path must not be empty.");

            std::lock_guard<std::mutex> guard(mutex_);
            return RegisterBarSensorLocked(
                CalculateSystemPath(prototype_path, registration), type, bar_period_ms, precision, registration, out_sensor);
        }

        // Create a default (computer/module-anchored) periodic RATE sensor with a caller-built
        // registration — the periodic analogue of CreateDefaultBarSensor (path via CalculateSystemPath,
        // not BuildSensorPath). Used by the TCP-failure-rate sampler.
        hsm_result_t CreateDefaultRateSensor(
            const std::string& prototype_path,
            int64_t post_period_ms,
            const RegistrationOptions& registration,
            std::shared_ptr<NativeSensor>& out_sensor)
        {
            if (!IsValidPath(prototype_path.c_str()))
                return SetError(HSM_RESULT_INVALID_ARGUMENT, "Sensor path must not be empty.");

            std::lock_guard<std::mutex> guard(mutex_);
            const auto sensor_path = CalculateSystemPath(prototype_path, registration);

            if (!CanRegisterSensorsLocked())
            {
                out_sensor.reset();
                return SetError(HSM_RESULT_INVALID_STATE, "Collector is not accepting sensor registrations.");
            }

            const auto existing = sensors_.find(sensor_path);
            if (existing != sensors_.end())
            {
                if (existing->second->Type() != HSM_SENSOR_TYPE_RATE)
                {
                    out_sensor.reset();
                    return SetError(HSM_RESULT_INVALID_ARGUMENT, "Sensor path is already registered with a different type.");
                }

                out_sensor = existing->second;
                ClearError();
                return HSM_RESULT_OK;
            }

            if (sensors_.size() >= static_cast<size_t>(max_sensors_))
            {
                out_sensor.reset();
                return SetError(HSM_RESULT_LIMIT_EXCEEDED, "MaxSensors limit reached.");
            }

            auto sensor = std::make_shared<NativeSensor>(
                weak_from_this(), sensor_path, HSM_SENSOR_TYPE_RATE, post_period_ms, nullptr, nullptr, nullptr, 0);
            RegisterSensorLocked(sensor, HSM_SENSOR_TYPE_RATE, sensor_path, registration);
            sensors_.emplace(sensor_path, sensor);
            out_sensor = std::move(sensor);

            ClearError();
            return HSM_RESULT_OK;
        }

        void SetMetricSourceFactory(hsm_metric_source_factory_fn factory, void* user_data)
        {
            std::lock_guard<std::mutex> guard(mutex_);
            metric_source_factory_ = factory;
            metric_source_factory_ex_ = nullptr;
            metric_source_factory_user_data_ = user_data;
        }

        // The typed factory (#1426) shares the legacy factory's slot: installing either replaces
        // whichever was there, so a collector never holds two competing sources for one path.
        void SetMetricSourceFactoryEx(hsm_metric_source_factory_ex_fn factory, void* user_data)
        {
            std::lock_guard<std::mutex> guard(mutex_);
            metric_source_factory_ = nullptr;
            metric_source_factory_ex_ = factory;
            metric_source_factory_user_data_ = user_data;
        }

        // Ask the installed factory for a source for `sensor_path`. Returns nullptr when no factory is
        // installed or the factory declines (returns 0 / a null read). The returned source disposes
        // itself when destroyed (or recreated). Caller runs on the scheduler thread.
        std::unique_ptr<MetricSource> CreateMetricSource(const std::string& sensor_path)
        {
            hsm_metric_source_factory_fn factory = nullptr;
            hsm_metric_source_factory_ex_fn factory_ex = nullptr;
            void* factory_user_data = nullptr;
            {
                std::lock_guard<std::mutex> guard(mutex_);
                factory = metric_source_factory_;
                factory_ex = metric_source_factory_ex_;
                factory_user_data = metric_source_factory_user_data_;
            }

            hsm_metric_source_t source{};
            source.struct_size = sizeof(hsm_metric_source_t);

            int created = 0;
            if (factory_ex != nullptr)
            {
                created = factory_ex(factory_user_data, sensor_path.c_str(), &source);
            }
            else if (factory != nullptr)
            {
                created = factory(
                    factory_user_data, sensor_path.c_str(), &source.read, &source.dispose, &source.user_data);
            }
            else
            {
                return nullptr;
            }

            if (created == 0 || (source.read == nullptr && source.read_sample == nullptr))
            {
                // Dispose whatever the factory handed back so a half-constructed source can't leak,
                // honoring "dispose is called exactly once" even on this partial-failure path.
                if (source.dispose != nullptr)
                    source.dispose(source.user_data);
                return nullptr;
            }

            return std::make_unique<MetricSource>(source);
        }

        // Test seam: create a source, read up to max_reads samples — disposing and recreating it on a
        // READ_ERROR (managed recreate-on-error) and skipping NO_VALUE ticks — then dispose. Collects
        // the OK samples into out_values (capacity max_reads) and reports how many recreations
        // happened. Exercises the seam lifecycle with a fake factory.
        int32_t TestDriveMetricSource(const std::string& sensor_path, int32_t max_reads, double* out_values, int32_t* out_recreated)
        {
            int32_t collected = 0;
            int32_t recreated = 0;
            auto source = CreateMetricSource(sensor_path);
            for (int32_t i = 0; i < max_reads; ++i)
            {
                if (source == nullptr)
                    break;

                auto sample = MetricSource::FreshSample();
                const auto outcome = source->ReadInto(sample);
                if (outcome == HSM_METRIC_READ_OK)
                {
                    if (out_values != nullptr)
                        out_values[collected] = sample.kind == HSM_METRIC_VALUE_TIMESPAN_MS
                                                    ? static_cast<double>(sample.timespan_ms)
                                                    : sample.double_value;
                    ++collected;
                }
                else if (outcome == HSM_METRIC_READ_ERROR)
                {
                    source.reset(); // dispose the faulted source, then recreate
                    source = CreateMetricSource(sensor_path);
                    ++recreated;
                }
                // NO_VALUE / SAMPLE_ERROR: skip this tick, keep the source.
            }

            if (out_recreated != nullptr)
                *out_recreated = recreated;
            return collected;
        }

        // Test seam: does the installed factory BIND this path at all? Answers the binding decision
        // directly, which counting reads cannot — a row bound to a drive that does not exist on the
        // runner collects no samples either, so "collected nothing" is true both for a correctly
        // declined path and for a mis-bound one, and a disk read that fails answers SAMPLE_ERROR,
        // which keeps the source and so does not move the recreate counter either. The source is
        // created and disposed immediately; nothing is read.
        int32_t TestMetricSourceBinds(const std::string& sensor_path)
        {
            return CreateMetricSource(sensor_path) != nullptr ? 1 : 0;
        }

        hsm_result_t AddValueJson(
            const std::string& path,
            hsm_sensor_type_t type,
            const std::string& value_json,
            hsm_sensor_status_t status,
            const char* comment)
        {
            {
                std::lock_guard<std::mutex> guard(mutex_);

                ClearError();

                if (!CanAcceptDataLocked())
                    return HSM_RESULT_OK;
            }

            Enqueue(OutgoingValueJson(path, type, value_json, status, TrimComment(CopyString(comment))));
            return HSM_RESULT_OK;
        }

        // Publish a one-shot value on Start (mirrors managed SensorBase.StartAsync). Default sensors are
        // registered while the collector is Stopped (the agent adds them before Start), where the data
        // gate drops live values — so when not yet accepting data, the formatted payload is held and
        // drained on the next Start. If the collector is already running (sensor added live), it is
        // enqueued immediately. The payload is formatted now, so its timestamp is registration time
        // (~Start), matching managed, which stamps StartTime at options creation.
        hsm_result_t PostStartValue(
            const std::string& path,
            hsm_sensor_type_t type,
            const std::string& value_json,
            hsm_sensor_status_t status,
            const std::string& comment)
        {
            std::string outgoing = OutgoingValueJson(path, type, value_json, status, TrimComment(comment));
            {
                std::lock_guard<std::mutex> guard(mutex_);
                if (!CanAcceptDataLocked())
                {
                    deferred_start_values_.push_back(std::move(outgoing));
                    return HSM_RESULT_OK;
                }
            }

            Enqueue(std::move(outgoing));
            return HSM_RESULT_OK;
        }

        // Register a version sensor as a lifecycle marker (#1433). From now on the collector
        // re-posts `value_json` with a "Start: <time>" comment on every Start and a
        // "Stop: <time>" comment on every Stop — managed ProductVersionSensor does exactly that
        // from StartAsync/StopAsync, and its sensors are re-Inited on every collector start.
        // Re-registering the same path refreshes the value and keeps the original start time. If this
        // run's Start marker is already out, the refreshed value is NOT re-posted, so a host that
        // re-registers the same path with a DIFFERENT version mid-run ends that run with a "Stop:"
        // carrying the new version against a "Start:" carrying the old one. No in-tree host does
        // that (the version is fixed per process); the next run posts both from the new value.
        // A marker registered on an already-running collector posts its Start value straight away,
        // mirroring the managed dynamic-add path (a sensor added while running is started at once).
        void RegisterVersionMarker(const std::string& path, hsm_sensor_type_t type, std::string value_json)
        {
            int64_t start_time_ms = 0;
            {
                std::lock_guard<std::mutex> guard(mutex_);

                auto existing = std::find_if(
                    version_markers_.begin(), version_markers_.end(),
                    [&path](const VersionMarker& marker) { return marker.path == path; });

                if (existing == version_markers_.end())
                {
                    version_markers_.push_back(
                        VersionMarker{ path, type, std::move(value_json), UnixTimeMilliseconds(), 0 });
                    existing = std::prev(version_markers_.end());
                }
                else
                {
                    existing->value_json = std::move(value_json);
                }

                // Starting/Running only — NOT the Stopping that CanAcceptDataLocked also allows for
                // stop flushes: a "Start:" value enqueued then would land after StopCore has already
                // built this run's "Stop:" marker, leaving a stopped collector reading as just
                // started. Mirrors managed, where a sensor added while RUNNING is started at once.
                if (!CanStartNewSensorsLocked())
                    return; // the next Start emits it — queueing here too would double-post

                if (!TryClaimStartEpochLocked(*existing))
                    return; // this run's Start marker is already out (Start() or an earlier Add)

                start_time_ms = existing->start_time_ms;
                value_json = existing->value_json;
            }

            const std::string start_comment = "Start: " + MarkerTimeFromUnixMs(start_time_ms);
            Enqueue(OutgoingValueJson(path, type, value_json, HSM_SENSOR_STATUS_OK, TrimComment(start_comment)));
        }

        // Caller holds mutex_. True when THIS caller owns emitting the marker's "Start:" value for
        // the current run; false when someone already has.
        bool TryClaimStartEpochLocked(VersionMarker& marker)
        {
            if (marker.emitted_start_epoch == start_epoch_)
                return false;

            marker.emitted_start_epoch = start_epoch_;
            return true;
        }

        // Build the "Start:"/"Stop:" marker payloads for every registered version sensor. The Start
        // comment carries the marker's creation time (managed replays its one StartTime on every
        // restart); the Stop comment carries the moment of the stop.
        std::vector<std::string> BuildVersionMarkerValues(bool starting)
        {
            std::vector<VersionMarker> markers;
            {
                std::lock_guard<std::mutex> guard(mutex_);

                // On Start, take only the markers whose Start value nobody has emitted for this run
                // yet; a sensor registered concurrently with Start() may already have posted its own.
                // Stop takes them all: managed calls StopAsync on every registered sensor.
                for (auto& marker : version_markers_)
                    if (!starting || TryClaimStartEpochLocked(marker))
                        markers.push_back(marker);
            }

            std::vector<std::string> values;
            values.reserve(markers.size());

            for (const auto& marker : markers)
            {
                const std::string comment = starting
                                                ? "Start: " + MarkerTimeFromUnixMs(marker.start_time_ms)
                                                : "Stop: " + MarkerTimeFromUnixMs(UnixTimeMilliseconds());

                values.push_back(
                    OutgoingValueJson(marker.path, marker.type, marker.value_json, HSM_SENSOR_STATUS_OK, TrimComment(comment)));
            }

            return values;
        }

        // Bar publish path (roll-on-add): gated on CanAcceptData exactly like an instant value —
        // a bar that closes while the collector is stopped is dropped, not queued.
        void EnqueueIfRunning(std::string json)
        {
            {
                std::lock_guard<std::mutex> guard(mutex_);

                if (!CanAcceptDataLocked())
                    return;
            }

            Enqueue(std::move(json));
        }

        // File payloads are push-driven (the C# file queue wakes on enqueue instead of waiting
        // out PackageCollectPeriod), so the worker is kicked to dispatch promptly. A collector that
        // is not running is the usual silent no-op.
        void EnqueueFileIfRunning(std::string json, std::shared_ptr<const FileRoute> route = nullptr)
        {
            {
                std::lock_guard<std::mutex> guard(mutex_);

                if (!CanAcceptDataLocked())
                    return;
            }

            Enqueue(std::move(json), /*is_file=*/true, std::move(route));

            {
                std::lock_guard<std::mutex> guard(queue_mutex_);
                dispatch_kick_ = true;
            }

            queue_cv_.notify_all();
        }

        // Public liveness/running check for sensors that want to avoid expensive work (e.g. a disk
        // read) when the collector cannot accept data anyway.
        bool CanAcceptData()
        {
            std::lock_guard<std::mutex> guard(mutex_);
            return CanAcceptDataLocked();
        }

        void SetSendFailNext(int32_t count)
        {
            if (count > 0)
                fail_next_.fetch_add(count);
        }

        // Test seams (#1480): how many sends are parked in the injected hang, and how many retries
        // the queue has dropped at capacity since creation.
        int TestHungSendCount()
        {
            std::lock_guard<std::mutex> guard(hang_mutex_);
            return hung_sends_;
        }

        int64_t TestRequeueDroppedTotal() const { return requeue_dropped_total_.load(std::memory_order_relaxed); }

        void SetSendHang(bool hang)
        {
            {
                std::lock_guard<std::mutex> guard(hang_mutex_);
                send_hang_ = hang;
                hang_ends_with_cancel_ = false;
            }

            hang_cv_.notify_all();
        }

        // Test seams (#1751), for the conformance scenarios of the stop drain. All of them are off
        // in a collector that does not call them.
        //
        // What the injected sender does with every send from now on: accept it (up), fail it at
        // once (down), or hold it until the stop path cancels it (hung, the same hang as
        // SetSendHang).
        enum class TestSendMode
        {
            Up = 0,
            Down = 1,
            Hung = 2,
        };

        void TestSetSendMode(TestSendMode mode)
        {
            {
                std::lock_guard<std::mutex> guard(hang_mutex_);
                send_hang_ = mode == TestSendMode::Hung;
                send_fail_all_ = mode == TestSendMode::Down;
                hang_ends_with_cancel_ = false;
            }

            hang_cv_.notify_all();
        }

        // The injected hang, but the cancellation of a send parked in it ends it: the sends after
        // it pass, so a batch cancelled in flight can be seen to be sent again by the stop drain.
        void TestSetSendHangUntilCancelled()
        {
            std::lock_guard<std::mutex> guard(hang_mutex_);
            send_hang_ = true;
            hang_ends_with_cancel_ = true;
        }

        // Sends the dispatcher has started since creation, whatever became of them.
        int64_t TestSendAttemptCount() const { return send_attempts_.load(std::memory_order_relaxed); }

        void AddExtraRequestHeader(std::string name, std::string value)
        {
            extra_request_headers_.push_back({ std::move(name), std::move(value) });
        }

#if defined(HSM_COLLECTOR_HTTP)
        // One GET of `path` on this collector's server for the host (#2040; hsm_collector_server_get).
        // A transport of its own for each call: it shares neither the kept connection nor the
        // Cancel() of the data path, and a fetch is rare. The headers are those of every request.
        hsm_result_t ServerGet(
            const char* path,
            size_t max_body_bytes,
            hsm_server_get_response_callback_t on_response,
            hsm_server_get_cancel_callback_t should_cancel,
            void* user_data)
        {
            if (path == nullptr || on_response == nullptr || max_body_bytes == 0)
                return SetError(HSM_RESULT_INVALID_ARGUMENT, "A server GET needs a path, a response callback and a body limit.");

            const std::string relative(path);
            const bool printable = std::all_of(relative.begin(), relative.end(), [](char c) { return c > ' ' && c < 0x7f; });
            if (relative.empty() || relative.size() > 2048 || relative[0] != '/' || relative.compare(0, 2, "//") == 0 || !printable)
                return SetError(HSM_RESULT_INVALID_ARGUMENT, "A server GET path starts with '/' and is at most 2048 printable ASCII characters without spaces.");

            {
                std::lock_guard<std::mutex> guard(mutex_);
                if (state_ == CollectorState::Disposed)
                    return SetError(HSM_RESULT_INVALID_STATE, "Collector is disposed.");
            }

            // "<scheme>://<host>[:<port>]/api/sensors": the root is the address every route starts with.
            std::string root = hsm::http::MakeEndpoints(server_address_, port_, allow_plaintext_transport_).connection_address;
            const std::string routes = "/api/sensors";
            if (root.size() >= routes.size() && root.compare(root.size() - routes.size(), routes.size(), routes) == 0)
                root.erase(root.size() - routes.size());

            std::vector<hsm::http::HttpHeader> headers = {
                { "Key", access_key_ },
                { "ClientName", client_name_ },
            };
            for (const auto& [hdr_name, hdr_value] : extra_request_headers_)
                headers.push_back({ hdr_name, hdr_value });

            hsm::http::GetLimits limits;
            limits.max_body_bytes = max_body_bytes;
            if (should_cancel != nullptr)
                limits.should_cancel = [should_cancel, user_data] { return should_cancel(user_data); };

            hsm::http::HttpTransport transport(request_timeout_ms_, /*verify_peer=*/!allow_untrusted_certificate_);
            const auto response = transport.Get(root + relative, headers, limits);
            if (response.body_too_large)
                return SetError(HSM_RESULT_LIMIT_EXCEEDED, "GET " + relative.substr(0, relative.find('?')) + ": " + response.error + ".");
            if (!response.transport_ok)
                return SetError(HSM_RESULT_INTERNAL_ERROR, "GET " + relative.substr(0, relative.find('?')) + " failed: " + response.error + ".");

            on_response(static_cast<int32_t>(response.status_code), response.body.data(), response.body.size(), user_data);
            ClearError();
            return HSM_RESULT_OK;
        }
#endif

        // Optional host override for the reported ".module/Collector version". Empty (default) ->
        // HSM_COLLECTOR_VERSION_STRING (the native collector's own version). A host must NOT set this
        // to its own application version: collector and host (e.g. the agent) are distinct products
        // with distinct version lines. Reserved for embedders that genuinely re-brand the collector.
        void SetCollectorVersionOverride(std::string version) { collector_version_override_ = std::move(version); }
        const std::string& CollectorVersionOverride() const { return collector_version_override_; }

        void SetServerDirectiveHandler(hsm_server_directive_callback_t callback, void* user_data)
        {
            directive_callback_ = callback;
            directive_user_data_ = user_data;
        }

        static std::string BuildValueJson(
            const std::string& path,
            hsm_sensor_type_t type,
            const std::string& value_json,
            hsm_sensor_status_t status,
            const std::string& comment)
        {
            std::ostringstream json;
            json << "{"
                 << "\"Type\":" << static_cast<int>(type) << ","
                 << "\"Path\":\"" << EscapeJson(path) << "\","
                 << "\"Value\":" << value_json << ","
                 << "\"Status\":" << static_cast<int>(status) << ","
                 << "\"Comment\":\"" << EscapeJson(comment) << "\","
                 << "\"UnixTimeMs\":" << UnixTimeMilliseconds()
                 << "}";

            return json.str();
        }

        size_t SentCount() const
        {
            std::lock_guard<std::mutex> guard(mutex_);
            return sent_values_.size();
        }

        hsm_result_t SentJson(size_t index, const char** out_json) const
        {
            if (out_json == nullptr)
                return HSM_RESULT_INVALID_ARGUMENT;

            std::lock_guard<std::mutex> guard(mutex_);

            if (index >= sent_values_.size())
            {
                *out_json = nullptr;
                return SetError(HSM_RESULT_NOT_FOUND, "Sent value was not found.");
            }

            *out_json = sent_values_[index].c_str();
            ClearError();
            return HSM_RESULT_OK;
        }

        size_t RegistrationCount() const
        {
            std::lock_guard<std::mutex> guard(mutex_);
            return registrations_.size();
        }

        hsm_result_t RegistrationJson(size_t index, const char** out_json) const
        {
            if (out_json == nullptr)
                return HSM_RESULT_INVALID_ARGUMENT;

            std::lock_guard<std::mutex> guard(mutex_);

            if (index >= registrations_.size())
            {
                *out_json = nullptr;
                return SetError(HSM_RESULT_NOT_FOUND, "Registration was not found.");
            }

            *out_json = registrations_[index].c_str();
            ClearError();
            return HSM_RESULT_OK;
        }

        // A COPY, never an interior pointer (#1444): any thread may fail an operation and rewrite
        // last_error_ while a host reads it, so the string is copied out under error_mutex_ and the
        // C entry point hands the caller its own thread-local copy.
        std::string LastErrorCopy() const
        {
            std::lock_guard<std::mutex> guard(error_mutex_);
            return last_error_;
        }

        // --- Top-CPU sampling (#1179) ---

        hsm_result_t EnableTopCpuSensors(int32_t count, double min_percent, int32_t period_ms)
        {
            if (count <= 0 || period_ms <= 0)
                return HSM_RESULT_INVALID_ARGUMENT;

#ifndef _WIN32
            (void)count;
            (void)min_percent;
            (void)period_ms;
            return SetError(HSM_RESULT_INVALID_STATE, "Top-CPU sensors are only supported on Windows.");
#else
            std::lock_guard<std::mutex> guard(mutex_);
            if (state_ != CollectorState::Stopped)
                return SetError(HSM_RESULT_INVALID_STATE, "EnableTopCpuSensors must be called before Start.");

            top_cpu_enabled_ = true;
            top_cpu_count_ = count;
            top_cpu_min_percent_ = min_percent < 0.0 ? 0.0 : min_percent;
            top_cpu_period_ms_ = period_ms;
            ClearError();
            return HSM_RESULT_OK;
#endif
        }

        // --- Per-interface network speed sampling (#1189) ---

        hsm_result_t EnableNetworkInterfaceSpeedSensors(int32_t period_ms)
        {
            if (period_ms <= 0)
                return HSM_RESULT_INVALID_ARGUMENT;

#ifndef _WIN32
            (void)period_ms;
            return SetError(HSM_RESULT_INVALID_STATE, "Network speed sensors are only supported on Windows.");
#else
            std::lock_guard<std::mutex> guard(mutex_);
            if (state_ != CollectorState::Stopped)
                return SetError(HSM_RESULT_INVALID_STATE, "EnableNetworkInterfaceSpeedSensors must be called before Start.");

            net_speed_enabled_ = true;
            net_speed_period_ms_ = period_ms;
            ClearError();
            return HSM_RESULT_OK;
#endif
        }

        // --- TCP connection failure rate (push-fed Rate sensor) ---

        hsm_result_t EnableTcpConnectionFailureRateSensor(int32_t period_ms)
        {
            if (period_ms <= 0)
                return HSM_RESULT_INVALID_ARGUMENT;

#ifndef _WIN32
            (void)period_ms;
            return SetError(HSM_RESULT_INVALID_STATE, "TCP connection failure rate sensor is only supported on Windows.");
#else
            // The first period stays (#1752), the rule of the managed
            // IWindowsCollection.AddNetworkConnectionFailuresRate: a later request with another
            // period is not applied and is reported; the same period again is silently one sensor.
            // The call itself still succeeds, as every repeated enable call of this ABI does.
            int32_t kept_period_ms = 0;
            {
                std::lock_guard<std::mutex> guard(mutex_);
                if (state_ != CollectorState::Stopped)
                    return SetError(HSM_RESULT_INVALID_STATE, "EnableTcpConnectionFailureRateSensor must be called before Start.");

                if (!tcp_fail_rate_enabled_)
                {
                    tcp_fail_rate_enabled_ = true;
                    tcp_fail_rate_period_ms_ = period_ms;
                }
                else if (tcp_fail_rate_period_ms_ != period_ms)
                {
                    kept_period_ms = tcp_fail_rate_period_ms_;
                }

                ClearError();
            }

            // Reported outside mutex_, which LogError takes on its way to `.module/Collector errors`.
            // That sensor takes no value while the collector is stopped, so here the report reaches
            // the logger only.
            if (kept_period_ms != 0)
                LogError("The TCP connection failure rate sensor was already enabled with a period of " +
                         std::to_string(kept_period_ms) + " ms; the period of " + std::to_string(period_ms) +
                         " ms of the second request is not applied.");

            return HSM_RESULT_OK;
#endif
        }

        // Test seam (#1752): the sampling period the TCP connection failure rate sensor will run
        // with, or 0 when it was never enabled. The registration does not carry the period, so
        // nothing a test can read on the wire tells which request won.
        int32_t TestTcpFailureRatePeriodMs()
        {
#ifdef _WIN32
            std::lock_guard<std::mutex> guard(mutex_);
            return tcp_fail_rate_enabled_ ? tcp_fail_rate_period_ms_ : 0;
#else
            return 0; // the sensor cannot be enabled off Windows
#endif
        }

        // --- Windows service status (polled enum sensor) ---

        hsm_result_t EnableServiceStatusMonitoring(const char* service_name, int32_t scan_period_ms)
        {
            if (service_name == nullptr || *service_name == '\0' || scan_period_ms <= 0)
                return HSM_RESULT_INVALID_ARGUMENT;

#ifndef _WIN32
            return SetError(HSM_RESULT_INVALID_STATE, "Service status monitoring is only supported on Windows.");
#else
            std::lock_guard<std::mutex> guard(mutex_);
            if (state_ != CollectorState::Stopped)
                return SetError(HSM_RESULT_INVALID_STATE, "EnableServiceStatusMonitoring must be called before Start.");

            service_status_enabled_ = true;
            service_name_ = service_name;
            service_status_scan_period_ms_ = scan_period_ms;
            ClearError();
            return HSM_RESULT_OK;
#endif
        }

        // Enable the Windows OS-info sampler (#1189 follow-up). Must be called before Start.
        hsm_result_t EnableWindowsInfoSensors(int32_t period_ms)
        {
            if (period_ms <= 0)
                return HSM_RESULT_INVALID_ARGUMENT;

#ifndef _WIN32
            (void)period_ms;
            return SetError(HSM_RESULT_INVALID_STATE, "Windows OS-info sensors are only supported on Windows.");
#else
            std::lock_guard<std::mutex> guard(mutex_);
            if (state_ != CollectorState::Stopped)
                return SetError(HSM_RESULT_INVALID_STATE, "EnableWindowsInfoSensors must be called before Start.");

            win_info_enabled_ = true;
            win_info_period_ms_ = period_ms;
            ClearError();
            return HSM_RESULT_OK;
#endif
        }

        // Capture the registered ".module/Service alive" handle and arm the heartbeat (#1198 follow-up):
        // its value was never posted, so the sensor sat registered-but-empty. Idempotent re-registration
        // returns the handle the collector group already created.
        // Adding the group AFTER Start is allowed, so the handle is published under
        // self_monitor_handles_mutex_ — the self-monitor thread is already reading it (#1453).
        void CaptureCollectorMonitoringHandles()
        {
            hsm_default_sensor_params_t params = hsm_default_sensor_params_default();
            std::shared_ptr<NativeSensor> service_alive;
            if (AddDefaultSensor(HSM_DEFAULT_COLLECTOR_ALIVE, &params, service_alive) != HSM_RESULT_OK)
                return;

            {
                std::lock_guard<std::mutex> guard(self_monitor_handles_mutex_);
                self_monitor_handles_.service_alive = std::move(service_alive);
            }

            collector_monitoring_enabled_.store(true, std::memory_order_release);
            EnsureSelfMonitorRunning();
        }

        // Capture the ".module/Collector queue stats" handles so the dispatch path + heartbeat thread
        // post live values instead of leaving the whole category registered-but-empty. Published under
        // the same mutex as the heartbeat handle, and for the same reason (#1453).
        void CaptureQueueDiagnosticHandles()
        {
            hsm_default_sensor_params_t params = hsm_default_sensor_params_default();
            std::shared_ptr<NativeSensor> overflow;
            std::shared_ptr<NativeSensor> items;
            std::shared_ptr<NativeSensor> time;
            std::shared_ptr<NativeSensor> size;
            AddDefaultSensor(HSM_DEFAULT_QUEUE_OVERFLOW, &params, overflow);
            AddDefaultSensor(HSM_DEFAULT_QUEUE_PACKAGE_VALUES_COUNT, &params, items);
            AddDefaultSensor(HSM_DEFAULT_QUEUE_PACKAGE_PROCESS_TIME, &params, time);
            AddDefaultSensor(HSM_DEFAULT_QUEUE_PACKAGE_CONTENT_SIZE, &params, size);

            queue_overflow_registered_.store(static_cast<bool>(overflow), std::memory_order_release);
            {
                std::lock_guard<std::mutex> guard(self_monitor_handles_mutex_);
                self_monitor_handles_.queue_overflow = std::move(overflow);
                self_monitor_handles_.queue_items = std::move(items);
                self_monitor_handles_.queue_time = std::move(time);
                self_monitor_handles_.queue_size = std::move(size);
            }

            queue_diagnostics_enabled_.store(true, std::memory_order_release);
            EnsureSelfMonitorRunning();
        }

        // A host may register a self-monitoring group AFTER Start, and the loop is only armed at
        // Start (it has nothing to post before a group exists), so a late registration would leave
        // the heartbeat registered-but-empty for the rest of the run — which the sensor's 1 min TTL
        // turns into a Timeout alert on a perfectly healthy collector. Arm it here instead.
        //
        // NOT under op_mutex_: a lifecycle listener runs with op_mutex_ held and is allowed to
        // register sensors, so taking it here would self-deadlock that host. The arm/join pair has
        // its own mutex, and the state is read inside it, so a Stop cannot leave a thread created
        // behind its join.
        void EnsureSelfMonitorRunning()
        {
            std::lock_guard<std::mutex> lifecycle_guard(self_monitor_lifecycle_mutex_);

            // Wake a loop that is ALREADY running: it may be sleeping out a long collect period
            // with no heartbeat handle, and the handle just published has to beat now rather than
            // a whole period from now.
            {
                std::lock_guard<std::mutex> guard(self_monitor_cv_mutex_);
                self_monitor_wake_ = true;
            }
            self_monitor_cv_.notify_all();

            {
                std::lock_guard<std::mutex> guard(mutex_);

                // Starting counts on purpose: an Add racing Start (or made from a Starting
                // listener) would otherwise fall between the two arming points — this one declines
                // and Start's own StartSelfMonitor already read the flags — and leave the loop
                // unarmed for the whole run. Arming during Starting can put the first beat in the
                // queue ahead of the Start one-shot values; that is harmless, since the data gate
                // accepts Starting and the worker drains whatever is queued once it is up.
                if (state_ != CollectorState::Starting && state_ != CollectorState::Running)
                    return; // Not started yet: Start arms it. Stopped/Disposed: nothing to arm.
            }

            StartSelfMonitorLocked();
        }

    private:
        // The self-monitoring sensor handles, published as one unit under
        // self_monitor_handles_mutex_ and always read as a whole-struct copy (#1453).
        struct SelfMonitorHandles
        {
            std::shared_ptr<NativeSensor> service_alive;
            std::shared_ptr<NativeSensor> queue_overflow;
            std::shared_ptr<NativeSensor> queue_items;
            std::shared_ptr<NativeSensor> queue_time;
            std::shared_ptr<NativeSensor> queue_size;
        };

        // One snapshot per use: the caller works on its own copy, so a group added after Start can
        // publish new handles without racing the reader (and without holding the mutex over a post).
        SelfMonitorHandles SelfMonitorSnapshot() const
        {
            std::lock_guard<std::mutex> guard(self_monitor_handles_mutex_);
            return self_monitor_handles_;
        }

        hsm_result_t SetError(hsm_result_t result, std::string message) const
        {
            std::lock_guard<std::mutex> guard(error_mutex_);
            last_error_ = std::move(message);
            return result;
        }

        // Why this collector cannot send tables now, or null-and-empty when it can (#1848). Asked when a
        // table sensor is created and at every Start.
        // Caller holds tables_mutex_. The session's table channel is made here, with the first table
        // sensor of a collector on the session: a collector without one has no channel, no connection,
        // no thread and no log line of it.
        std::shared_ptr<tables::ITableChannel> TableChannelFor(std::string& reason)
        {
#if !defined(HSM_COLLECTOR_TABLES)
            reason = "this build of the native collector has no table support (it was built with HSM_COLLECTOR_TABLES=OFF)";
            return nullptr;
#else
            if (test_table_channel_)
            {
                reason.clear();
                return test_table_channel_;
            }
#if defined(HSM_COLLECTOR_HTTP)
            if (!use_session_)
            {
                reason = "table sensors need the collector session transport (hsm_collector_use_session_transport)";
                return nullptr;
            }
            std::string unsupported;
            if (!hsm::http::WebSocketConnection::Supported(&unsupported))
            {
                reason = "table sensors need the collector session, which cannot exist here: " + unsupported;
                return nullptr;
            }
            if (!session_table_channel_)
            {
                tables::SessionTableChannelOptions options;
                options.request_timeout_ms = request_timeout_ms_ > 0 ? request_timeout_ms_ : 30000;
                options.registration_json = [](const tables::TableRegistration& registration) { return BuildWireTableRegistrationJson(registration); };
                // Written by WriteReports, with no lock of the pipeline or of the table state held.
                options.log = [this](bool error, const std::string& message) {
                    if (error)
                        LogError(message);
                    else
                        LogMessage(HSM_LOG_LEVEL_INFO, message);
                };
                if (session_table_options_for_tests_)
                    session_table_options_for_tests_(options);
                session_table_channel_ = std::make_shared<tables::SessionTableChannel>(std::move(options));
            }
            reason.clear();
            return session_table_channel_;
#else
            reason = "table sensors need the collector session transport, and this build has no network transport "
                     "(HSM_COLLECTOR_HTTP=OFF)";
            return nullptr;
#endif
#endif
        }

        // Caller holds tables_mutex_; no thread of the table run exists. The session channel serves the
        // session of this run (a new transport object at every Start).
        void AttachTableChannel(const std::shared_ptr<tables::ITableChannel>& channel)
        {
#if defined(HSM_COLLECTOR_HTTP) && defined(HSM_COLLECTOR_TABLES)
            if (channel && channel == session_table_channel_)
                session_table_channel_->Attach(session_transport_.get());
#else
            (void)channel;
#endif
        }

        // The stop's close of the table connection, after the table drain joined the delivery thread
        // and before the session is closed. Never throws.
        void CloseTableChannel() noexcept
        {
#if defined(HSM_COLLECTOR_HTTP) && defined(HSM_COLLECTOR_TABLES)
            std::shared_ptr<tables::SessionTableChannel> channel;
            {
                std::lock_guard<std::mutex> guard(tables_mutex_);
                channel = session_table_channel_;
            }
            if (!channel)
                return;
            const auto left = std::chrono::duration_cast<std::chrono::milliseconds>(table_stop_deadline_ - std::chrono::steady_clock::now()).count();
            channel->Close((std::max<std::int64_t>)(0, (std::min<std::int64_t>)(left, kTableCloseLingerMs)));
            // Its lines (the end of the connection) reach the host with no table lock held.
            channel->WriteReports();
#endif
        }

    public:
        // ---- Large files (#1887) ----

        // The collector's large files, made on first use. Null after dispose.
        large_files::LargeFiles* LargeFilesFor(bool create)
        {
            std::lock_guard<std::mutex> guard(large_files_mutex_);
            if (!large_files_ && create)
            {
                large_files_ = std::make_unique<large_files::LargeFiles>();
                // Lines said outside a run (before the first Start): written with no lock of large files held.
                large_files_->SetReporter([this](bool error, const std::string& message) {
                    if (error)
                        LogError(message);
                    else
                        LogMessage(HSM_LOG_LEVEL_INFO, message);
                });
#if !defined(HSM_COLLECTOR_LARGE_FILES)
                large_files_->SetBuildUnavailable("this build of the native collector has no large files (it needs HSM_COLLECTOR_HTTP and HSM_COLLECTOR_TABLES)");
#else
                // A transport chosen before the first watch or file (the choice is made before Start).
                if (!use_session_ && http_transport_)
                    large_files_->SetTransportUnavailable("large files need the collector session transport, and this collector sends over HTTP "
                                                          "(hsm_collector_use_session_transport)");
#endif
            }
            return large_files_.get();
        }

        // True on the uploader's thread: a lifecycle call there (from the logger) is refused.
        bool OnLargeFileThread() const
        {
            std::lock_guard<std::mutex> guard(large_files_mutex_);
            return large_files_ && large_files_->IsUploaderThread();
        }

        bool IsDisposed() const
        {
            std::lock_guard<std::mutex> guard(mutex_);
            return state_ == CollectorState::Disposed;
        }

        hsm_result_t SetDataFolder(const char* folder)
        {
            if (IsDisposed())
                return SetError(HSM_RESULT_INVALID_STATE, "Collector is disposed.");
            const std::string text = folder != nullptr ? CopyString(folder) : std::string();
            std::lock_guard<std::mutex> guard(large_files_mutex_);
            data_folder_setting_ = text;
            ClearError();
            return HSM_RESULT_OK;
        }

        // <base>/HSMDataCollector/<identity>, the base the application's folder or the default.
        std::string LargeFileDataFolder()
        {
#if defined(HSM_COLLECTOR_LARGE_FILES)
            std::string base;
            bool fallback = false;
            {
                std::lock_guard<std::mutex> guard(large_files_mutex_);
                base = data_folder_setting_;
            }
            if (!base.empty())
                base = large_files::AbsolutePath(base);
            else
            {
                base = large_files::JoinPath(large_files::LocalDataBase(), "HSMDataCollector");
                if (large_files::LocalDataBase().empty())
                {
                    base = large_files::JoinPath(large_files::TempFolder(), "HSMDataCollector");
                    fallback = true;
                }
            }
            const std::string identity = large_files::Sha16(server_address_ + "|" + std::to_string(port_) + "|" + access_key_ + "|" + computer_name_ + "|" + module_ + "|" +
                                                            large_files::ProcessPath());
            if (fallback)
            {
                bool say = false;
                {
                    std::lock_guard<std::mutex> guard(large_files_mutex_);
                    say = !data_folder_note_said_;
                    data_folder_note_said_ = true;
                }
                if (say)
                    LogError("Large files: this process has no local application data folder; their state is kept in the temporary folder, which may be cleaned (a kept "
                             "file may then be offered again; the server answers \"stored\" for a file it still has).");
            }
            return large_files::JoinPath(base, identity);
#else
            return std::string();
#endif
        }

        // Reads the options up to struct_size, checks them and builds the File sensor's registration.
        hsm_result_t ResolveLargeFileOptions(const char* sensor_path, const hsm_large_file_options_t* given, large_files::ResolvedOptions& resolved,
                                             std::string& full_path, std::string& registration_json)
        {
            hsm_large_file_options_t options = hsm_large_file_options_default();
            if (given != nullptr)
            {
                if (given->struct_size == 0)
                    return SetError(HSM_RESULT_INVALID_ARGUMENT, "struct_size of the large file options is 0.");
                std::memcpy(&options, given, (std::min)(given->struct_size, sizeof options));
                options.struct_size = sizeof options;
            }
            if (options.settle_ms < 0 || (options.settle_ms > 0 && options.settle_ms < 1000))
                return SetError(HSM_RESULT_INVALID_ARGUMENT, "settle_ms must be 0 (the default) or at least 1000.");
            if (options.max_bytes_per_second < 0 && options.max_bytes_per_second != HSM_LARGE_FILE_NO_SPEED_LIMIT)
                return SetError(HSM_RESULT_INVALID_ARGUMENT, "max_bytes_per_second must be 0 (the default), positive or HSM_LARGE_FILE_NO_SPEED_LIMIT.");
            if ((options.keep_source != 0 && options.keep_source != 1) || (options.no_new_file_alert != 0 && options.no_new_file_alert != 1) ||
                (options.not_secure != 0 && options.not_secure != 1))
                return SetError(HSM_RESULT_INVALID_ARGUMENT, "keep_source, no_new_file_alert and not_secure must be 0 or 1.");
            if (options.sensor_location != 0 && options.sensor_location != 1)
                return SetError(HSM_RESULT_INVALID_ARGUMENT, "sensor_location must be 0 (Module) or 1 (Product).");
            if (options.keep_history_ms < 0 || options.ttl_ms < 0 || options.self_destroy_ms < 0)
                return SetError(HSM_RESULT_INVALID_ARGUMENT, "keep_history_ms, ttl_ms and self_destroy_ms must not be negative.");

            const std::string path = sensor_path != nullptr ? CopyString(sensor_path) : std::string();
            const bool has_segment = !tables::NormalizeTablePath(path).empty();
            if (!has_segment || path.find('\\') != std::string::npos || path.find('\t') != std::string::npos)
                return SetError(HSM_RESULT_INVALID_ARGUMENT, "The sensor path must have a segment and no backslash or tab.");

            resolved.settle_ms = options.settle_ms == 0 ? 60000 : options.settle_ms;
            resolved.keep_source = options.keep_source == 1;
            resolved.max_bytes_per_second = options.max_bytes_per_second == 0 ? 10000000 : (options.max_bytes_per_second < 0 ? 0 : options.max_bytes_per_second);
            resolved.new_file_alert = options.no_new_file_alert == 0;
            resolved.secure = options.not_secure == 0;

            // The File sensor's registration: the one hsm_collector_create_file_sensor sends, with the
            // options of a large-file sensor and the flag that asks the server for the alert "new data
            // has been received" (DefaultAlertsOptions.LargeFiles = 4, set here only).
            RegistrationOptions registration{};
            registration.sensor_location = options.sensor_location == 1 ? SensorLocation::Product : SensorLocation::Module;
            if (options.description != nullptr)
            {
                registration.has_description = true;
                registration.description = CopyString(options.description);
            }
            if (options.keep_history_ms > 0)
            {
                registration.has_keep_history = true;
                registration.keep_history_ms = options.keep_history_ms;
            }
            if (options.self_destroy_ms > 0)
            {
                registration.has_self_destroy = true;
                registration.self_destroy_ms = options.self_destroy_ms;
            }
            registration.ttl_ms = options.ttl_ms;
            registration.default_alert_options = resolved.new_file_alert ? kLargeFilesAlertFlag : 0;
            {
                std::lock_guard<std::mutex> guard(mutex_);
                full_path = CalculateSystemPath(path, registration);
            }
            // Every begin names the sensor's full path; the server takes at most 1,024 characters (UTF-16 code
            // units: a code point above U+FFFF counts two), in every build alike.
            size_t units = 0;
            for (const char c : full_path)
            {
                const auto byte = static_cast<unsigned char>(c);
                if ((byte & 0xC0) != 0x80)
                    units += byte >= 0xF0 ? 2 : 1;
            }
            if (units > 1024)
                return SetError(HSM_RESULT_INVALID_ARGUMENT, "The sensor's full path " + full_path + " is longer than the 1024 characters a large file's begin may name.");
            registration_json = BuildWireRegistrationJson(full_path, HSM_SENSOR_TYPE_FILE, registration);
            return HSM_RESULT_OK;
        }

        hsm_result_t WatchLargeFiles(const char* sensor_path, const char* folder, const char* mask, const hsm_large_file_options_t* options,
                                     std::shared_ptr<large_files::WatchState>& out)
        {
            if (IsDisposed())
                return SetError(HSM_RESULT_INVALID_STATE, "Collector is disposed.");
            const std::string folder_text = folder != nullptr ? CopyString(folder) : std::string();
            const std::string mask_text = mask != nullptr ? CopyString(mask) : std::string();
            if (folder_text.empty())
                return SetError(HSM_RESULT_INVALID_ARGUMENT, "The folder must not be empty.");
#if defined(HSM_COLLECTOR_LARGE_FILES)
            std::string why;
            if (!large_files::CheckMask(mask_text, why))
                return SetError(HSM_RESULT_INVALID_ARGUMENT, "The mask is refused: " + why + ".");
#else
            if (mask_text.empty())
                return SetError(HSM_RESULT_INVALID_ARGUMENT, "The mask must not be empty.");
#endif
            auto watch = std::make_shared<large_files::WatchState>();
            const hsm_result_t resolved = ResolveLargeFileOptions(sensor_path, options, watch->options, watch->sensor, watch->registration_json);
            if (resolved != HSM_RESULT_OK)
                return resolved;
#if defined(HSM_COLLECTOR_LARGE_FILES)
            watch->folder = large_files::AbsolutePath(folder_text);
            if (watch->folder.empty())
                return SetError(HSM_RESULT_INVALID_ARGUMENT, "The folder cannot be made absolute.");
#else
            watch->folder = folder_text;
#endif
            watch->mask = mask_text;
            watch->data_folder = LargeFileDataFolder();
            auto* files = LargeFilesFor(true);
            watch->shared = files->Shared();
            watch->id = files->NextId();
            std::string error;
            if (!files->AddWatch(watch, error))
                return IsDisposed() ? SetError(HSM_RESULT_INVALID_STATE, "Collector is disposed.")
                                    : SetError(HSM_RESULT_INVALID_ARGUMENT, "The watch is refused: " + error + ".");
            out = std::move(watch);
            ClearError();
            return HSM_RESULT_OK;
        }

        hsm_result_t SendLargeFile(const char* sensor_path, const char* file_path, const hsm_large_file_options_t* options, std::shared_ptr<large_files::FileState>& out)
        {
            if (IsDisposed())
                return SetError(HSM_RESULT_INVALID_STATE, "Collector is disposed.");
            const std::string path_text = file_path != nullptr ? CopyString(file_path) : std::string();
            if (path_text.empty())
                return SetError(HSM_RESULT_INVALID_ARGUMENT, "The file path must not be empty.");
            auto file = std::make_shared<large_files::FileState>();
            const hsm_result_t resolved = ResolveLargeFileOptions(sensor_path, options, file->options, file->sensor, file->registration_json);
            if (resolved != HSM_RESULT_OK)
                return resolved;
#if defined(HSM_COLLECTOR_LARGE_FILES)
            file->path = large_files::AbsolutePath(path_text);
            if (file->path.empty())
                return SetError(HSM_RESULT_INVALID_ARGUMENT, "The file path cannot be made absolute.");
#else
            file->path = path_text;
#endif
            auto* files = LargeFilesFor(true);
            if (auto pending = files->FindPendingFile(file->path, file->sensor, file->options.secure))
            {
                out = std::move(pending);
                ClearError();
                return HSM_RESULT_OK;
            }
            file->data_folder = LargeFileDataFolder();
            file->shared = files->Shared();
            file->id = files->NextId();
            files->AddFile(file);
            out = std::move(file);
            ClearError();
            return HSM_RESULT_OK;
        }

        // At every Start, after the session transport: whether this run can send, and the uploader.
        void StartLargeFiles() noexcept
        {
#if defined(HSM_COLLECTOR_LARGE_FILES)
            try
            {
                auto* files = LargeFilesFor(true);
                large_files::RunContext context;
                if (!use_session_)
                    context.unavailable_reason = http_transport_ ? "large files need the collector session transport, and this collector sends over HTTP "
                                                                   "(hsm_collector_use_session_transport)"
                                                                 : "large files need the collector session transport (hsm_collector_use_session_transport)";
                std::string unsupported;
                if (context.unavailable_reason.empty() && !hsm::http::WebSocketConnection::Supported(&unsupported))
                    context.unavailable_reason = "large files need the collector session, which cannot exist here: " + unsupported;
                if (context.unavailable_reason.empty() && session_transport_)
                {
                    const auto& session = session_transport_->Options();
                    context.connection.url = session.url;
                    context.connection.headers = session.headers;
                    context.connection.verify_peer = session.verify_peer;
                    context.connection.request_timeout_ms = request_timeout_ms_ > 0 ? request_timeout_ms_ : 30000;
                    if (large_file_connection_for_tests_)
                        large_file_connection_for_tests_(context.connection);
                }
                context.now_ms = [this] { return TableSteadyNowMs(); };
                context.report = [this](bool error, const std::string& message) {
                    if (error)
                        LogError(message);
                    else
                        LogMessage(HSM_LOG_LEVEL_INFO, message);
                };
                context.count_lost_file = [this] { TryReportDroppedTableRows(1); };
                context.count_dropped_value = [this] { queue_overflow_count_.fetch_add(1, std::memory_order_relaxed); };
                context.debug = [this](const std::string& message) { LogMessage(HSM_LOG_LEVEL_DEBUG, message); };
                hsm::http::SessionTransport* session = session_transport_.get();
                context.session = [session] { return session != nullptr ? session->CurrentSession() : hsm::http::SessionIdentity{}; };
                const int64_t timeout = request_timeout_ms_ > 0 ? request_timeout_ms_ : 30000;
                context.commands = [session, timeout](const std::string& body, const std::atomic<bool>& abandon) {
                    return session != nullptr ? session->Request("commands", body, timeout, abandon) : hsm::http::SessionResult{};
                };
                context.wake_session = [session] {
                    if (session != nullptr)
                        session->Wake();
                };
                files->Start(std::move(context));
            }
            catch (...)
            {
                LogError("Large files could not be started for this run; they wait for the next start.");
            }
#endif
        }

        // A file value into the value queue. On a session of a build with large files it carries what a
        // route to the file connection needs; whether it takes that route is decided when it is sent
        // (RouteAtSend), from the frame limit of the session then (ADR-0022 point 20).
        void EnqueueFileValue(const std::string& path, const std::string& content, const std::string& name, const std::string& extension, hsm_sensor_status_t status,
                              const std::string& comment)
        {
            const int64_t time_ms = UnixTimeMilliseconds();
            std::shared_ptr<const FileRoute> route;
#if defined(HSM_COLLECTOR_LARGE_FILES)
            // The route keeps a second copy of the content beside the JSON, so only a value that some session
            // could route gets one: larger than a quarter of the smallest frame limit a server announces
            // (CollectorSessions.MaxFrameBytes is 65,536 at least, so above 16,384 bytes). A smaller value can
            // never be routed and is held once, as its JSON.
            if (use_session_ && content.size() > kMinRoutableFileBytes)
            {
                route_copies_for_tests_.fetch_add(1, std::memory_order_relaxed);
                auto made = std::make_shared<FileRoute>();
                made->path = path;
                made->content = std::make_shared<const std::string>(content);
                made->name = name;
                made->extension = extension;
                made->status = status;
                made->comment = comment;
                made->time_ms = time_ms;
                route = std::move(made);
            }
#endif
            EnqueueFileIfRunning(OutgoingFileJson(path, content, name, extension, status, comment, time_ms), std::move(route));
        }

#if defined(HSM_COLLECTOR_LARGE_FILES)
        // On the sending thread, for a file value about to go in a `list` frame of this session (`room` =
        // the session's body room): Taken or Dropped when it went to the file connection (settled), NotRouted
        // for today's path. Routed: content larger than a quarter of the session's frame limit, the run of
        // large files on, the route not refused on this session, and a name, path and comment a begin can
        // carry. Never during the stop drain (large files are stopped by then).
        large_files::RouteResult RouteAtSend(const FileRoute& route, size_t room) noexcept
        {
            try
            {
                if (stop_drain_active_ || !session_transport_ || !route.content)
                    return large_files::RouteResult::NotRouted;
                const size_t frame = room + hsm::http::SessionTransport::kEnvelopeRoom;
                if (route.content->size() <= frame / 4)
                    return large_files::RouteResult::NotRouted;
                const std::string full_name = route.extension.empty() ? route.name : route.name + "." + route.extension;
                if (!large_files::IsValidUtf8(full_name) || !large_files::IsValidUtf8(route.comment) || !large_files::IsValidUtf8(route.path) ||
                    full_name.empty() || large_files::FileConnection::Utf16Length(full_name) > large_files::kMaxBeginNameUnits ||
                    large_files::FileConnection::Utf16Length(route.path) > large_files::kMaxBeginNameUnits)
                    return large_files::RouteResult::NotRouted;
                auto* files = LargeFilesFor(true);
                if (!files->RouteAvailable(session_transport_->CurrentSession().generation))
                    return large_files::RouteResult::NotRouted;

                std::weak_ptr<NativeSensor> sensor;
                {
                    std::lock_guard<std::mutex> guard(mutex_);
                    const auto found = sensors_.find(route.path);
                    if (found != sensors_.end())
                        sensor = found->second;
                }
                auto routed = std::make_shared<large_files::RoutedFile>();
                routed->sensor = route.path;
                routed->name = full_name;
                routed->content = route.content;
                routed->status = static_cast<int>(route.status);
                routed->comment = route.comment;
                routed->time_ticks = route.time_ms * 10000;
                routed->source = "send:" + NewGuidText();
                routed->registration = [sensor] {
                    const auto alive = sensor.lock();
                    return alive ? alive->RegistrationState() : large_files::RoutedRegistration::Refused;
                };
                // Back to today's path: the value as it was queued (its time kept), never routed again. Into the
                // queue whatever the collector's state: a stop gives these back before its drain sends them.
                const FileRoute back = route;
                // A given-back value is older than everything queued while it waited, so a full queue drops and counts
                // it, as it does a retry, instead of evicting a newer value: at a stop the give-back comes after the
                // flushed last values and bars (#2013), which it must not push out.
                routed->back_to_queue = [this, back](const large_files::RoutedFile&) {
                    std::string json = OutgoingFileJson(back.path, *back.content, back.name, back.extension, back.status, back.comment, back.time_ms);
                    {
                        std::lock_guard<std::mutex> guard(queue_mutex_);
                        if (queue_.size() >= static_cast<size_t>(max_queue_size_))
                            queue_overflow_count_.fetch_add(1, std::memory_order_relaxed);
                        else
                            queue_.push_back(QueuedPayload{ std::move(json), QueueStamp{ queue_clock_->SteadyNowMs(), /*is_file*/ true }, nullptr });
                        dispatch_kick_ = true;
                    }
                    queue_cv_.notify_all();
                };
                return files->Route(std::move(routed));
            }
            catch (...)
            {
                return large_files::RouteResult::NotRouted;
            }
        }
#endif

        void StopLargeFiles() noexcept
        {
            large_files::LargeFiles* files = LargeFilesFor(false);
            if (files != nullptr)
                files->Stop();
        }

        void StopLargeFileUploader() noexcept
        {
            large_files::LargeFiles* files = LargeFilesFor(false);
            if (files != nullptr)
                files->StopUploader();
        }

        void ReleaseRoutedLargeFiles() noexcept
        {
            large_files::LargeFiles* files = LargeFilesFor(false);
            if (files != nullptr)
                files->ReleaseRouted();
        }

    public:
        // For tests (#2013): called by a stop right before it joins the worker, while the worker still sends.
        std::function<void()> before_worker_stop_for_tests_;

    private:
#if defined(HSM_COLLECTOR_LARGE_FILES)
    public:
        // For tests: adjusts the file connection's options of every later run.
        std::function<void(large_files::FileConnectionOptions&)> large_file_connection_for_tests_;

    private:
#endif

        // Never throws: a table run that cannot start leaves the collector's Start as it is (the managed
        // pipeline's Start does not throw either); its sensors say why and refuse their rows.
        void StartTables() noexcept
        {
            overflow_bar_closed_.store(false, std::memory_order_release);
            tables::TablePipeline* pipeline = nullptr;
            try
            {
                std::lock_guard<std::mutex> guard(tables_mutex_);
                tables_may_run_ = true;
                if (!tables_)
                    return;
                pipeline = tables_.get();
                std::string reason;
                const auto channel = TableChannelFor(reason);
                AttachTableChannel(channel);
                pipeline->Start(channel, reason);
            }
            catch (...)
            {
                // Only the reason's text can fail before the pipeline's own (non-throwing) Start: the
                // run is not started, so its rows are refused and counted.
                if (pipeline != nullptr)
                    pipeline->Fault(tables::TableFault::StartFailed);
            }
            // With no lock held (see CreateTableSensor).
            if (pipeline != nullptr)
                pipeline->FlushReports();
        }

        // The first half of the table stop; null when the collector has no table sensor.
        tables::TablePipeline* BeginTableStop(std::int64_t budget_ms) noexcept
        {
            tables::TablePipeline* pipeline = nullptr;
            {
                std::lock_guard<std::mutex> guard(tables_mutex_);
                tables_may_run_ = false;
                pipeline = tables_.get();
            }
            // The same budget as the pipeline's: the table connection closes within what is left of it.
            table_stop_deadline_ = std::chrono::steady_clock::now() + std::chrono::milliseconds((std::max)(std::int64_t{ 0 }, budget_ms));
            if (pipeline != nullptr)
                pipeline->BeginStop(budget_ms);
            return pipeline;
        }

        // TablePipelineHost: called by the pipeline with none of its locks held.
        std::int64_t TableSteadyNowMs() override
        {
            std::lock_guard<std::mutex> guard(mutex_);
            return clock_->SteadyNowMs();
        }

        void ReportTableError(const std::string& message) override
        {
            LogError(message);
        }

        bool TryReportDroppedTableRows(std::int64_t rows) override
        {
            if (!queue_overflow_registered_.load(std::memory_order_acquire) || overflow_bar_closed_.load(std::memory_order_acquire))
                return false;
            queue_overflow_count_.fetch_add(rows, std::memory_order_relaxed);
            return true;
        }

        void ClearError() const
        {
            std::lock_guard<std::mutex> guard(error_mutex_);
            last_error_.clear();
        }

        // --- Lifecycle gates (caller holds mutex_). Same phase table as the managed
        // collector (overview.md "Data gating" / "Sensor registration"). ---

        // Data may be queued while Starting/Running/Stopping (so sensors flush at stop);
        // dropped while Stopped or Disposed.
        bool CanAcceptDataLocked() const
        {
            return state_ == CollectorState::Starting || state_ == CollectorState::Running || state_ == CollectorState::Stopping;
        }

        // A new sensor starts (and registers) immediately only while Starting/Running.
        bool CanStartNewSensorsLocked() const
        {
            return state_ == CollectorState::Starting || state_ == CollectorState::Running;
        }

        // Registration is accepted unless shutting down or terminal (Stopping/Disposed):
        // the union of the configuration (Stopped) and operational (Starting/Running) phases.
        bool CanRegisterSensorsLocked() const
        {
            return state_ != CollectorState::Stopping && state_ != CollectorState::Disposed;
        }

        // Fire a lifecycle transition to every listener, exception-isolated. Caller holds
        // op_mutex_ (never mutex_), so transitions are serialized and callbacks observe them in
        // order. The listener set is snapshotted under listeners_mutex_ and the callbacks run
        // OUTSIDE that lock, so a callback may register another listener (no self-deadlock, no
        // mid-iteration mutation). A listener may read collector state but must not re-enter
        // Start/Stop/Dispose (those hold op_mutex_, which this thread already holds).
        // The line carries the collector's version, as the managed collector's does (#2006).
        void NotifyLifecycle(CollectorState state)
        {
            const auto status = ToPublicStatus(state);
            LogMessage(HSM_LOG_LEVEL_INFO, std::string("DataCollector (v. ") + HSM_COLLECTOR_VERSION_STRING + ") -> " + StateName(state));

            std::vector<LifecycleListener> listeners;
            {
                std::lock_guard<std::mutex> guard(listeners_mutex_);
                listeners = lifecycle_listeners_;
            }

            for (const auto& listener : listeners)
                InvokeIsolated([&] { listener.callback(status, listener.user_data); });
        }

        void LogMessage(hsm_log_level_t level, const std::string& message)
        {
            hsm_log_callback_t callback = nullptr;
            void* user_data = nullptr;
            FileLogger* file_logger = nullptr;
            {
                std::lock_guard<std::mutex> guard(logger_mutex_);
                callback = log_callback_;
                user_data = log_user_data_;
                // Raw ptr is safe: the collector joins every thread that can call LogMessage before
                // file_logger_ is destroyed at teardown, so it cannot be freed under this call.
                file_logger = file_logger_.get();
            }

            // Both sinks receive every message (the file logger applies its own min-level filter).
            if (callback != nullptr)
                InvokeIsolated([&] { callback(level, message.c_str(), user_data); });
            if (file_logger != nullptr)
                InvokeIsolated([&] { file_logger->Enqueue(level, message); });
        }

        // Error routing entry point: validation drops, loop errors and shutdown discards all
        // funnel here.
        //
        // MUST NOT be called while holding mutex_: an emitted message is published on the
        // `.module/Collector errors` sensor (PostCollectorError -> AddValueJson), which takes mutex_,
        // and mutex_ is not recursive. Every current caller runs on a thread that holds neither
        // mutex_ nor queue_mutex_.
        //
        // Errors pass through the deduplicator (window/capacity from the options)
        // so a storm of identical messages collapses to one log line; the suppressed count is
        // flushed as a "(N suppressed)" suffix on the FIRST recurrence after the window elapses
        // (recurrence-driven, not timer-driven — a storm that simply stops leaves its trailing
        // count unemitted; memory is still bounded by capacity eviction). A zero window logs
        // immediately and returns (no dedup) — the managed zero-window contract / double-log guard.
        void LogError(const std::string& message)
        {
            if (dedup_window_ms_ <= 0)
            {
                LogMessage(HSM_LOG_LEVEL_ERROR, message);
                PostCollectorError(message);
                return;
            }

            const auto now_ms = UnixTimeMilliseconds();
            bool emit = false;
            int64_t suppressed = 0;
            {
                std::lock_guard<std::mutex> guard(logger_mutex_);

                auto it = dedup_.find(message);
                if (it == dedup_.end())
                {
                    EvictDedupIfFullLocked(now_ms);
                    dedup_.emplace(message, DedupEntry{ 0, now_ms });
                    emit = true;
                }
                else if (now_ms - it->second.last_logged_ms >= dedup_window_ms_)
                {
                    suppressed = it->second.suppressed;
                    it->second.suppressed = 0;
                    it->second.last_logged_ms = now_ms;
                    emit = true;
                }
                else
                {
                    ++it->second.suppressed;
                }
            }

            if (emit)
            {
                const std::string emitted = suppressed > 0
                                                ? message + " (" + std::to_string(suppressed) + " suppressed)"
                                                : message;
                LogMessage(HSM_LOG_LEVEL_ERROR, emitted);
                PostCollectorError(emitted);
            }
        }

        // Publish an emitted error line on `.module/Collector errors` when that sensor is registered
        // — the managed MessageDeduplicator action's second half (#1426). Only messages that survive
        // deduplication get here, so a storm collapses on the wire exactly as it does in the log.
        // Reentrancy guard: the enqueue path itself reports failures through LogError, and an error
        // raised while publishing an error must not recurse (it still reaches the log).
        void PostCollectorError(const std::string& message)
        {
            static thread_local bool posting = false;
            if (posting)
                return;

            std::string path;
            {
                std::lock_guard<std::mutex> guard(logger_mutex_);
                path = collector_errors_path_;
            }
            if (path.empty())
                return;

            // Scoped so a throw on the enqueue path cannot leave the guard latched for the life of
            // the thread, which would mute every later error on it.
            struct Latch
            {
                bool& flag;
                explicit Latch(bool& f)
                    : flag(f) { flag = true; }
                ~Latch() { flag = false; }
            } latch(posting);

            // Managed CollectorErrorsSensor.SendCollectorError is a plain SendValue: Ok status, no
            // comment. AddValueJson drops the value when the collector is not accepting data.
            AddValueJson(path, HSM_SENSOR_TYPE_STRING, "\"" + EscapeJson(message) + "\"", HSM_SENSOR_STATUS_OK, "");
        }

        // Caller holds logger_mutex_. Bounds the dedup map to max_deduplicated_messages_ by
        // evicting the oldest entry (smallest last_logged_ms) — same capacity+oldest-expiry
        // policy as the managed MessageDeduplicator.
        void EvictDedupIfFullLocked(int64_t /*now_ms*/)
        {
            if (dedup_.size() < static_cast<size_t>(max_deduplicated_messages_))
                return;

            auto oldest = dedup_.begin();
            for (auto it = dedup_.begin(); it != dedup_.end(); ++it)
                if (it->second.last_logged_ms < oldest->second.last_logged_ms)
                    oldest = it;

            if (oldest != dedup_.end())
                dedup_.erase(oldest);
        }

        std::string BuildSensorPath(const std::string& path) const
        {
            return JoinPathParts({ computer_name_, module_, path });
        }

        // CalculateSystemPath (SensorOptions.cs): a computer sensor anchors at ComputerName/Path; a
        // module sensor at ComputerName/Module/Path; a product sensor at the bare Path (root).
        std::string CalculateSystemPath(const std::string& path, const RegistrationOptions& options) const
        {
            if (options.is_computer_sensor)
                return JoinPathParts({ computer_name_, path });
            if (options.sensor_location == SensorLocation::Product)
                return JoinPathParts({ path });
            return JoinPathParts({ computer_name_, module_, path });
        }

        // RevealDefaultPath (DefaultPrototype.cs): default sensors live under the `.computer`/`.module`
        // folder by category. `.computer` for a computer sensor, `.module` otherwise.
        std::string RevealDefaultPath(const std::string& category, const std::string& path, bool is_computer_sensor) const
        {
            return JoinPathParts({ is_computer_sensor ? ".computer" : ".module", category, path });
        }

        // Caller holds mutex_. New sensors register immediately when the collector can start
        // new sensors (Starting/Running — mirrors C# InitAsync on dynamic creation); sensors
        // created before Start are registered by the Start loop.
        void RegisterSensorLocked(
            const std::shared_ptr<NativeSensor>& sensor,
            hsm_sensor_type_t type,
            const std::string& sensor_path,
            const RegistrationOptions& registration)
        {
            sensor->SetClock(clock_);
            sensor->SetRegistration(sensor_path, type, registration);

            if (CanStartNewSensorsLocked())
            {
                sensor->registration_index_ = registrations_.size();
                registrations_.push_back(sensor->RegistrationJson());
#if defined(HSM_COLLECTOR_HTTP)
                // Created while running: the Start batch has already gone, so the server learns
                // of this sensor from the worker's next cycle (the managed collector registers a
                // runtime sensor through its command queue the same way).
                if (send_wire_)
                    QueueRuntimeRegistration(sensor);
#endif

                // A periodic sensor created while running must post immediately: nudge the
                // scheduler so it re-reads the due-time instead of waiting out its current sleep.
                if (sensor->IsPeriodic())
                    scheduler_task_->Wake();
            }
        }

        // When a payload entered the send queue (on queue_clock_) and whether it is a file. It
        // travels with the payload through a failed-send retry — the managed QueueItem<T>.BuildDate.
        struct QueueStamp
        {
            int64_t enqueued_ms;
            bool is_file;
        };

        struct QueuedPayload
        {
            std::string json;
            QueueStamp stamp;
            // Set for a file value that may be routed; null otherwise (and once it went back from a route).
            std::shared_ptr<const FileRoute> route;
        };

        // The queue wait of one package's counted values — managed DataPackage/PackageInfo: the sum
        // of (package collect time - enqueue time) over the values, averaged in seconds (#1480).
        struct PackageWait
        {
            int64_t total_ms = 0;
            size_t values = 0;

            void Add(int64_t wait_ms)
            {
                total_ms += wait_ms;
                ++values;
            }

            double AverageSeconds() const
            {
                return values > 0 ? static_cast<double>(total_ms) / 1000.0 / static_cast<double>(values) : 0.0;
            }
        };

        // FIFO send queue. Lock discipline: `queue_mutex_` and `mutex_` are never held together —
        // the enqueue path locks mutex_ (state check) then queue_mutex_ sequentially, and the
        // dispatcher locks queue_mutex_ (pop) then mutex_ (record) sequentially.
        void Enqueue(std::string json, bool is_file = false, std::shared_ptr<const FileRoute> route = nullptr)
        {
            std::lock_guard<std::mutex> guard(queue_mutex_);

            // Stamped under the queue lock the push needs anyway (no extra lock on this hot path):
            // the managed QueueItem<T>.BuildDate, which "Package process time" measures from (#1480).
            queue_.push_back(QueuedPayload{ std::move(json), QueueStamp{ queue_clock_->SteadyNowMs(), is_file }, std::move(route) });

            // This is the ONLY place a value is dropped: the (large) buffer is full. Monitoring
            // history keeps every value until then; on overflow the oldest is evicted first
            // (position-based FIFO, newest value kept) — same policy as the C# QueueProcessorBase.
            // Count evictions for the ".module/Collector queue stats/Queue overflow" sensor (posted
            // by the self-monitor thread; counting here keeps the hot path lock-free of sensor posts).
            while (queue_.size() > static_cast<size_t>(max_queue_size_))
            {
                queue_.pop_front();
                queue_overflow_count_.fetch_add(1, std::memory_order_relaxed);
            }
        }

        // Retry re-enqueue (caller holds queue_mutex_). A failed package rotates to the TAIL and is
        // retried — for a monitoring-history buffer every value matters, so a retry is NEVER dropped
        // below capacity. The single drop is the #1088 backstop: when the buffer is already FULL the
        // retry is the oldest data (it was popped from the head, and everything still queued was
        // enqueued behind it while its send was in flight), so it is dropped rather than evicting a
        // queued value — never below capacity, matching normal overflow's newest-wins. No retry cap:
        // a retry rides the tail until delivered or, under sustained overflow, FIFO-evicted.
        // The payload keeps its original enqueue stamp, as managed keeps QueueItem.BuildDate across a
        // retry, so the wait a failed send cost still shows in "Package process time" (#1480).
        // A dropped retry is counted in "Queue overflow", one per value, as managed ReEnqueueItem
        // reports each at-capacity retry drop through ReportRequeueEviction (#1088); it used to
        // vanish without a trace (rule #8, #1480).
        void ReEnqueueLocked(QueuedPayload payload)
        {
            if (queue_.size() >= static_cast<size_t>(max_queue_size_))
            {
                queue_overflow_count_.fetch_add(1, std::memory_order_relaxed);
                requeue_dropped_total_.fetch_add(1, std::memory_order_relaxed);
                return;
            }

            queue_.push_back(std::move(payload));
        }

        void StartTopCpuSampler()
        {
#ifdef _WIN32
            if (!top_cpu_enabled_)
                return;
            {
                std::lock_guard<std::mutex> guard(top_cpu_cv_mutex_);
                top_cpu_stop_ = false;
            }
            top_cpu_thread_ = std::thread([this] { RunTopCpuLoop(); });
#endif
        }

        void StopTopCpuSampler()
        {
#ifdef _WIN32
            {
                std::lock_guard<std::mutex> guard(top_cpu_cv_mutex_);
                top_cpu_stop_ = true;
            }
            top_cpu_cv_.notify_all();
            if (top_cpu_thread_.joinable())
                top_cpu_thread_.join();
#endif
        }

        void StartNetworkSpeedSampler()
        {
#ifdef _WIN32
            if (!net_speed_enabled_)
                return;
            {
                std::lock_guard<std::mutex> guard(net_speed_cv_mutex_);
                net_speed_stop_ = false;
            }
            net_speed_thread_ = std::thread([this] { RunNetworkSpeedLoop(); });
#endif
        }

        void StopNetworkSpeedSampler()
        {
#ifdef _WIN32
            {
                std::lock_guard<std::mutex> guard(net_speed_cv_mutex_);
                net_speed_stop_ = true;
            }
            net_speed_cv_.notify_all();
            if (net_speed_thread_.joinable())
                net_speed_thread_.join();
#endif
        }

        void StartTcpFailureRateSampler()
        {
#ifdef _WIN32
            if (!tcp_fail_rate_enabled_)
                return;

            // Create the single rate sensor synchronously here — Start() runs this outside mutex_ with
            // the registration gate open, so it is deterministically registered the moment Start
            // returns; the sampler thread below only PUSHES deltas to it.
            RegistrationOptions opts;
            opts.unit = 3000;      // OriginalUnit = ValueInSecond (rate)
            opts.display_unit = 1; // RateDisplayUnit::PerMinute — admins read it as failures/min (has_display_unit defaults true)
            opts.has_description = true;
            opts.description = "Failed TCP connection attempts per minute (MIB_TCPSTATS.dwAttemptFails, IPv4+IPv6).";
            opts.enable_grafana = TriBool::True;
            opts.is_computer_sensor = true;

            // Alert: a sustained high failure rate is a real problem (a crash-looping service, port
            // exhaustion, a client hammering a dead port). Raise the sensor to Error and notify when the
            // value stays above 1 failed attempt/sec (== 60/min) for 5 minutes — the confirmation period
            // suppresses transient spikes. The threshold is in the sensor's base unit (failures/sec).
            AlertData alert;
            alert.kind = HSM_ALERT_KIND_INSTANT;
            AlertConditionData condition;
            condition.combination = HSM_ALERT_COMBINATION_AND;
            condition.property = HSM_ALERT_PROP_VALUE;
            condition.operation = HSM_ALERT_OP_GREATER_THAN;
            condition.target_type = HSM_ALERT_TARGET_CONST;
            condition.target_is_null = false;
            condition.target_value = "1"; // 1 failed attempt/sec == 60/min
            alert.conditions.push_back(condition);
            alert.status = HSM_SENSOR_STATUS_ERROR; // AndSetSensorError
            alert.has_template = true;
            alert.template_text = "[$product] TCP connection failures elevated: $value/sec failed connection attempts";
            alert.has_icon = true;
            alert.icon = AlertIconUtf8(HSM_ALERT_ICON_ERROR);
            alert.has_confirmation = true;
            alert.confirmation_ms = 300000; // 5 minutes
            opts.has_alerts_list = true;
            opts.alerts.push_back(std::move(alert));

            const std::string path = RevealDefaultPath("Network", "Connection failures rate", /*is_computer_sensor=*/true);
            if (CreateDefaultRateSensor(path, tcp_fail_rate_period_ms_, opts, tcp_fail_rate_sensor_) != HSM_RESULT_OK)
                return;
#if defined(HSM_COLLECTOR_HTTP)
            if (send_wire_)
                PostRegistrationsOrRetry({ tcp_fail_rate_sensor_ }, /*runtime=*/true);
#endif

            {
                std::lock_guard<std::mutex> guard(tcp_fail_rate_cv_mutex_);
                tcp_fail_rate_stop_ = false;
            }
            tcp_fail_rate_thread_ = std::thread([this] { RunTcpFailureRateLoop(); });
#endif
        }

        void StopTcpFailureRateSampler()
        {
#ifdef _WIN32
            {
                std::lock_guard<std::mutex> guard(tcp_fail_rate_cv_mutex_);
                tcp_fail_rate_stop_ = true;
            }
            tcp_fail_rate_cv_.notify_all();
            if (tcp_fail_rate_thread_.joinable())
                tcp_fail_rate_thread_.join();
#endif
        }

        // Per-package queue stats, posted from the dispatch send path's UNLOCKED window. Bars only
        // aggregate (AccumulateBar) — they never enqueue or touch queue_mutex_ — so this is safe there.
        void PostPackageStats(size_t value_count, size_t content_bytes, const PackageWait& wait)
        {
            try
            {
                // Snapshot first (#1453): the queue group may be added while this dispatch runs.
                const SelfMonitorHandles handles = SelfMonitorSnapshot();

                if (handles.queue_items)
                    handles.queue_items->AddBarInt(static_cast<int32_t>(value_count));
                // The average time the package's values waited in the send queue before it was
                // collected, in seconds — managed PackageInfo.AvrTimeInQueue (#1480). Until 0.10.1 this
                // posted the HTTP send duration: a different quantity under the same path and unit.
                // Like managed AddPackageInfo, a package with no counted value posts nothing.
                if (handles.queue_time && wait.values > 0)
                    handles.queue_time->AddBarDouble(wait.AverageSeconds());
                if (handles.queue_size)
                {
                    // KILOBYTES (#1459): a real package is a couple of KB, and the bar's 2-decimal display
                    // precision turned every megabyte reading into a flat 0.00.
                    handles.queue_size->AddBarDouble(static_cast<double>(content_bytes) / 1024.0);
                }
            }
            catch (...)
            {
                // Runs on the dispatch/worker thread — a stats post must never escape it.
            }
        }

        // Arm the loop. Called from Start and, for a group registered later, from
        // EnsureSelfMonitorRunning — which may run on a thread that is ALREADY inside a lifecycle
        // callback and therefore already holds op_mutex_, so the arm/join pair has its own mutex
        // rather than reusing that one.
        void StartSelfMonitor()
        {
            std::lock_guard<std::mutex> guard(self_monitor_lifecycle_mutex_);
            StartSelfMonitorLocked();
        }

        // Caller holds self_monitor_lifecycle_mutex_. Idempotent: a running loop is left alone.
        void StartSelfMonitorLocked()
        {
            if (self_monitor_thread_.joinable())
                return;

            if (!collector_monitoring_enabled_.load(std::memory_order_acquire) &&
                !queue_diagnostics_enabled_.load(std::memory_order_acquire))
                return;
            {
                std::lock_guard<std::mutex> guard(self_monitor_cv_mutex_);
                self_monitor_stop_ = false;
                self_monitor_wake_ = false;
            }
            self_monitor_thread_ = std::thread([this] { RunSelfMonitorLoop(); });
        }

        void StopSelfMonitor()
        {
            // Same mutex as the arm, so a group registered concurrently cannot leave a freshly
            // created loop running behind the join.
            std::lock_guard<std::mutex> lifecycle_guard(self_monitor_lifecycle_mutex_);

            {
                std::lock_guard<std::mutex> guard(self_monitor_cv_mutex_);
                self_monitor_stop_ = true;
            }
            self_monitor_cv_.notify_all();
            if (self_monitor_thread_.joinable())
                self_monitor_thread_.join();
        }

        // Fold the values dropped since the last fold into ".module/Collector queue stats/Queue
        // overflow" — posted only when non-zero so the bar isn't all-zeros. Called by the
        // self-monitor loop once per collect cycle and once more by Stop, after that loop is joined
        // and before the bars are flushed, so drops of the last partial cycle are not lost (#1480).
        // Bars only aggregate here, so no queue lock is involved.
        void PostOverflowDelta(const SelfMonitorHandles& handles)
        {
            if (!handles.queue_overflow)
                return;

            const std::int64_t overflowed = queue_overflow_count_.exchange(0, std::memory_order_relaxed);
            if (overflowed > 0)
                handles.queue_overflow->AddBarInt(static_cast<int32_t>(std::min<std::int64_t>(overflowed, INT32_MAX)));
        }

        // The heartbeat's own post period: the ".module/Service alive" catalog row's PostDataPeriod
        // (15 s), which is the knob managed drives CollectorAlive from (#1437).
        static int64_t ServiceAliveBeatPeriodMs()
        {
            const DefaultSensorDef* def = FindDefaultSensorDef(HSM_DEFAULT_COLLECTOR_ALIVE);
            return def != nullptr && def->post_period_ms > 0 ? def->post_period_ms : 15000;
        }

        // Heartbeat + queue-overflow delta on a dedicated thread (no queue_mutex_ held, so AddBool —
        // which enqueues — is safe). Posts Service alive immediately on start, then every beat period.
        void RunSelfMonitorLoop()
        {
            // TWO independent cadences, each on its own knob (#1437). The heartbeat follows the
            // SENSOR's post period, mirroring managed, where CollectorAlive is a MonitoringSensorBase
            // driven by PostDataPeriod; the overflow counter is sampled once per package-collect
            // cycle, because that is the cycle that evicts values. They default to the same 15 s,
            // but they are different knobs: driving the beat from the collect period meant that
            // raising the collect period above the sensor's registered 1 min TTL made the server
            // call a healthy collector dead.
            const auto beat_period = std::chrono::milliseconds(ServiceAliveBeatPeriodMs());
            const auto overflow_period = std::chrono::milliseconds(collect_period_ms_);

            // Both fire on the first pass: the immediate beat on Start is contractual.
            auto next_beat = std::chrono::steady_clock::now();
            auto next_overflow = next_beat;

            while (true)
            {
                // One snapshot per tick (#1453): a host is allowed to add the collector-monitoring
                // or queue group AFTER Start, which publishes these handles from another thread
                // while this loop is already running.
                const SelfMonitorHandles handles = SelfMonitorSnapshot();
                const auto now = std::chrono::steady_clock::now();

                // Both deadlines advance BEFORE anything is posted, so a throwing post cannot turn
                // the loop into a spin. A handle that is not registered yet leaves ITS deadline in
                // the past, so a group added after Start beats on the very next pass.
                const bool beat_due = handles.service_alive && now >= next_beat;
                if (beat_due)
                    next_beat = now + beat_period;

                const bool overflow_due = now >= next_overflow;
                if (overflow_due)
                    next_overflow = now + overflow_period;

                try
                {
                    if (beat_due)
                    {
                        // The very first heartbeat of the sensor's life is `false` — a start
                        // marker the server renders as the boundary of a new collector run, then
                        // every later beat is `true` (managed CollectorAlive._firstData, #1433).
                        // The flag lives on the collector, not on this thread, because managed
                        // keeps it on the sensor instance: a restart re-runs the loop but does
                        // NOT re-arm the marker, so only the first run after Add posts `false`.
                        const bool alive = !service_alive_first_beat_;
                        service_alive_first_beat_ = false;
                        handles.service_alive->AddBool(alive, HSM_SENSOR_STATUS_OK, nullptr);
                    }

                    if (overflow_due)
                        PostOverflowDelta(handles);
                }
                catch (...)
                {
                    // A post must never let an exception escape this thread (-> std::terminate).
                }

                // Sleep to the earliest pending deadline. next_overflow is always in the future by
                // now, so the wait is bounded even while the heartbeat handle is still unregistered.
                auto wake = next_overflow;
                if (handles.service_alive && next_beat < wake)
                    wake = next_beat;

                const auto wait = wake - std::chrono::steady_clock::now();

                std::unique_lock<std::mutex> lock(self_monitor_cv_mutex_);
                if (self_monitor_stop_)
                    return;

                // The wake flag is part of the predicate on purpose: wait_for with a predicate
                // keeps sleeping through a plain notify, so a handle published mid-sleep would
                // otherwise not be picked up until this deadline expired (which is a whole collect
                // period when only the queue group armed the loop).
                if (wait > std::chrono::steady_clock::duration::zero() &&
                    self_monitor_cv_.wait_for(lock, wait, [this] { return self_monitor_stop_ || self_monitor_wake_; }))
                {
                    if (self_monitor_stop_)
                        return;

                    self_monitor_wake_ = false;
                }
            }
        }

        void RunNetworkSpeedLoop()
        {
#ifdef _WIN32
            hsm::collector::WindowsNetworkSampler sampler;
            std::map<std::string, std::shared_ptr<NativeSensor>> rx_cache;
            std::map<std::string, std::shared_ptr<NativeSensor>> tx_cache;
            const auto period = std::chrono::milliseconds(net_speed_period_ms_);

            // Smallest MB/sec that does NOT round to 0 at the bar's display precision
            // (kDefaultBarPrecision). Sub-threshold trickle (e.g. WSL/Hyper-V keepalives, a few
            // bytes/interval) would post as 0.00 bars that read as "sending zeros", so treat it as
            // no traffic. 0.5/10^2 = 0.005 MB/s (~5 KB/s) at precision 2.
            double bar_scale = 1.0;
            for (int p = 0; p < kDefaultBarPrecision; ++p)
                bar_scale *= 10.0;
            const double min_displayable = 0.5 / bar_scale;

            sampler.Sample(); // seed baseline — first call returns empty map

            while (true)
            {
                {
                    std::unique_lock<std::mutex> lock(net_speed_cv_mutex_);
                    if (net_speed_cv_.wait_for(lock, period, [this] { return net_speed_stop_; }))
                        return;
                }

                try
                {
                    const auto speeds = sampler.Sample();

                    // Create + post one direction's bar lazily, and ONLY when it carries enough
                    // traffic to show as non-zero (>= min_displayable) this interval — a direction
                    // with no meaningful data never spawns a zero/always-zero sensor. Leaf uses
                    // "MB,sec" (not "MB/sec") so the unit isn't split into an extra tree node.
                    auto post_direction = [&](std::map<std::string, std::shared_ptr<NativeSensor>>& cache,
                                              const std::string& iface, const std::string& leaf,
                                              const std::string& descr, double value) {
                        if (value < min_displayable)
                            return;

                        auto it = cache.find(iface);
                        if (it == cache.end())
                        {
                            RegistrationOptions opts;
                            opts.unit = 2103; // MBytes_sec
                            opts.has_statistics = true;
                            opts.statistics = 1;           // EMA
                            opts.has_display_unit = false; // bar → null on wire
                            opts.has_keep_history = true;
                            opts.keep_history_ms = kKeepHistory90dMs;
                            opts.ttl_ms = 300000; // 5 min
                            opts.has_description = true;
                            opts.description = descr + " network speed on interface **" + iface + "**.";
                            opts.has_alerts_list = true;
                            opts.enable_grafana = TriBool::True;
                            opts.is_computer_sensor = true;

                            std::shared_ptr<NativeSensor> sensor;
                            // MUST match the catalog network entries: RevealDefaultPath nests this under
                            // ".computer/Network/..." like every other host sensor. A bare "Network/..."
                            // here (skipping RevealDefaultPath) put the per-interface speed sensors in a
                            // SEPARATE top-level "Network" node next to .computer instead (#1189 bug).
                            const std::string path = RevealDefaultPath("Network", iface + "/" + leaf, /*is_computer_sensor=*/true);
                            if (CreateDefaultBarSensor(path, HSM_SENSOR_TYPE_DOUBLE_BAR, 60000, kDefaultBarPrecision, opts, sensor) != HSM_RESULT_OK)
                                return;

                            // Managed WindowsNetworkInterfaceSpeedMonitor bars: BarPeriod 1 min, BarTickPeriod
                            // 15 s, PostDataPeriod 15 s — partial posts of the minute bar (#1428). Marked as
                            // a built-in bar so a restart's Start loop re-enables the schedule; a sensor
                            // already on it (created in an earlier run) is left alone.
                            if (!sensor->IsPeriodic())
                            {
                                sensor->MarkBuiltInPushBar(15000, 15000);
                                sensor->EnablePartialPosts();
                                sensor->ResetPeriodicBaseline();
                                scheduler_task_->Wake();
                            }

                            it = cache.emplace(iface, sensor).first;
#if defined(HSM_COLLECTOR_HTTP)
                            if (send_wire_)
                                PostRegistrationsOrRetry({ sensor }, /*runtime=*/true);
#endif
                        }

                        it->second->AddBarDouble(value);
                    };

                    for (const auto& [iface, speed] : speeds)
                    {
                        post_direction(rx_cache, iface, "Received MB,sec", "Average received", speed.rx_mb_per_sec);
                        post_direction(tx_cache, iface, "Sent MB,sec", "Average sent", speed.tx_mb_per_sec);
                    }
                }
                catch (...)
                {
                }
            }
#endif
        }

        void RunTcpFailureRateLoop()
        {
#ifdef _WIN32
            // A tick on which neither address family could be read goes to the deduplicated error
            // channel (the log and `.module/Collector errors`), once per window however long it
            // lasts: the sensor goes on posting 0, and that must not pass for a quiet network
            // (#1752, root rule 8). This thread holds neither mutex_ nor queue_mutex_ when it samples.
            hsm::collector::WindowsTcpFailureSampler sampler([this](const std::string& message) { LogError(message); });
            const auto period = std::chrono::milliseconds(tcp_fail_rate_period_ms_);

            try
            {
                sampler.Sample(); // seed baseline — first call returns nullopt
            }
            catch (...)
            {
                // The seeding sample can report now: nothing may leave this thread's function.
            }

            while (true)
            {
                {
                    std::unique_lock<std::mutex> lock(tcp_fail_rate_cv_mutex_);
                    if (tcp_fail_rate_cv_.wait_for(lock, period, [this] { return tcp_fail_rate_stop_; }))
                        return;
                }

                try
                {
                    // Push the interval's failed-attempt delta; the scheduler posts delta/elapsed each
                    // post period. A quiet interval pushes nothing, so the posted rate is 0.
                    if (const auto delta = sampler.Sample())
                        tcp_fail_rate_sensor_->AddRate(*delta, HSM_SENSOR_STATUS_OK, "");
                }
                catch (...)
                {
                }
            }
#endif
        }

        void StartWindowsInfoSampler()
        {
#ifdef _WIN32
            if (!win_info_enabled_)
                return;
            {
                std::lock_guard<std::mutex> guard(win_info_cv_mutex_);
                win_info_stop_ = false;
            }
            win_info_thread_ = std::thread([this] { RunWindowsInfoLoop(); });
#endif
        }

        void StopWindowsInfoSampler()
        {
#ifdef _WIN32
            {
                std::lock_guard<std::mutex> guard(win_info_cv_mutex_);
                win_info_stop_ = true;
            }
            win_info_cv_.notify_all();
            if (win_info_thread_.joinable())
                win_info_thread_.join();
#endif
        }

        void StartServiceStatusSampler()
        {
#ifdef _WIN32
            if (!service_status_enabled_)
                return;

            // Register the standard ".module/Service status" enum sensor (catalog id, byte-identical
            // to managed) synchronously here — Start() runs this with the registration gate open, so it
            // is registered the moment Start returns; the sampler thread only posts to it. The service
            // name drives the live query only, it is not part of the registration.
            hsm_default_sensor_params_t params = hsm_default_sensor_params_default();
            if (AddDefaultSensor(HSM_DEFAULT_SERVICE_STATUS, &params, service_status_sensor_) != HSM_RESULT_OK)
                return;
#if defined(HSM_COLLECTOR_HTTP)
            if (send_wire_)
                PostRegistrationsOrRetry({ service_status_sensor_ }, /*runtime=*/true);
#endif

            {
                std::lock_guard<std::mutex> guard(service_status_cv_mutex_);
                service_status_stop_ = false;
            }
            service_status_thread_ = std::thread([this] { RunServiceStatusLoop(); });
#endif
        }

        void StopServiceStatusSampler()
        {
#ifdef _WIN32
            {
                std::lock_guard<std::mutex> guard(service_status_cv_mutex_);
                service_status_stop_ = true;
            }
            service_status_cv_.notify_all();
            if (service_status_thread_.joinable())
                service_status_thread_.join();
#endif
        }

        void RunServiceStatusLoop()
        {
#ifdef _WIN32
            const auto scan_period = std::chrono::milliseconds(service_status_scan_period_ms_);
            // When the service is missing, post once and then back off for an hour, mirroring the
            // managed WindowsServiceStatusSensor fault-state delay (don't hammer the SCM).
            const auto fault_period = std::chrono::hours(1);

            int last_state = 0; // 0 matches no ServiceControllerStatus, so the first real read posts.
            bool fault = false;

            // Read+post FIRST, then wait: the initial status is published promptly on Start (PR review)
            // rather than one scan period later.
            while (true)
            {
                try
                {
                    const int status = hsm::collector::ReadWindowsServiceStatus(service_name_);
                    if (status >= 1)
                    {
                        fault = false;
                        // Change-detection: only post when the status actually changes (managed parity).
                        if (status != last_state)
                        {
                            service_status_sensor_->AddEnum(status, HSM_SENSOR_STATUS_OK, "");
                            last_state = status;
                        }
                    }
                    else
                    {
                        // Not found / query failure: re-post -1/Error on EVERY fault-period wake. Managed
                        // WindowsServiceStatusSensor re-emits "Service not found!" each time the back-off
                        // expires (no change-suppression on the fault path), so a long-missing service
                        // stays a fresh Error instead of going stale and tripping a TTL inactivity alert.
                        service_status_sensor_->AddEnum(-1, HSM_SENSOR_STATUS_ERROR, "Service not found!");
                        last_state = -1;
                        fault = true;
                    }
                }
                catch (...)
                {
                }

                {
                    std::unique_lock<std::mutex> lock(service_status_cv_mutex_);
                    const auto wait = fault ? std::chrono::duration_cast<std::chrono::milliseconds>(fault_period) : scan_period;
                    if (service_status_cv_.wait_for(lock, wait, [this] { return service_status_stop_; }))
                        return;
                }
            }
#endif
        }

        void RunWindowsInfoLoop()
        {
#ifdef _WIN32
            // Handles for the already-registered "Windows OS info" sensors; AddDefaultSensor is
            // idempotent and returns the existing handle. These typed (TimeSpan/Version) sensors
            // cannot ride the double-only metric path, so this thread posts their values directly.
            std::shared_ptr<NativeSensor> last_restart, install_date, win_version, last_update;
            std::shared_ptr<NativeSensor> app_error, sys_error, app_warning, sys_warning;
            hsm_default_sensor_params_t params = hsm_default_sensor_params_default();
            AddDefaultSensor(HSM_DEFAULT_WINDOWS_LAST_RESTART, &params, last_restart);
            AddDefaultSensor(HSM_DEFAULT_WINDOWS_INSTALL_DATE, &params, install_date);
            AddDefaultSensor(HSM_DEFAULT_WINDOWS_VERSION, &params, win_version);
            AddDefaultSensor(HSM_DEFAULT_WINDOWS_LAST_UPDATE, &params, last_update);
            AddDefaultSensor(HSM_DEFAULT_WINDOWS_APPLICATION_ERROR_LOGS, &params, app_error);
            AddDefaultSensor(HSM_DEFAULT_WINDOWS_SYSTEM_ERROR_LOGS, &params, sys_error);
            AddDefaultSensor(HSM_DEFAULT_WINDOWS_APPLICATION_WARNING_LOGS, &params, app_warning);
            AddDefaultSensor(HSM_DEFAULT_WINDOWS_SYSTEM_WARNING_LOGS, &params, sys_warning);

            hsm::collector::WindowsEventLogReader event_reader;
            const auto period = std::chrono::milliseconds(win_info_period_ms_);

            while (true)
            {
                try
                {
                    const auto info = hsm::collector::ReadWindowsInfo();

                    if (last_restart && info.has_uptime)
                        PostStartValue(last_restart->Path(), last_restart->Type(),
                                       "\"" + EscapeJson(TimeSpanCFormat(info.uptime_ticks)) + "\"",
                                       HSM_SENSOR_STATUS_OK, std::string{});

                    if (install_date && info.has_install_age)
                        PostStartValue(install_date->Path(), install_date->Type(),
                                       "\"" + EscapeJson(TimeSpanCFormat(info.install_age_ticks)) + "\"",
                                       HSM_SENSOR_STATUS_OK, std::string{});

                    if (win_version && info.has_version)
                        // Major.Minor.Build only (revision = -1 drops it) — matches managed
                        // RegistryInfo.GetCurrentWindowsFullBuildVersion() (new Version(maj, min, build),
                        // no UBR). UBR stays available in info.ver_ubr if ever needed in the comment.
                        PostStartValue(win_version->Path(), win_version->Type(),
                                       "\"" + EscapeJson(VersionString(info.ver_major, info.ver_minor, info.ver_build, -1)) + "\"",
                                       HSM_SENSOR_STATUS_OK, info.version_comment);

                    if (last_update && info.has_last_update_age)
                        PostStartValue(last_update->Path(), last_update->Type(),
                                       "\"" + EscapeJson(TimeSpanCFormat(info.last_update_age_ticks)) + "\"",
                                       HSM_SENSOR_STATUS_OK, std::string{});

                    // Event logs: one String value per new Error/Warning entry (Value=eventId,
                    // comment=source+message), mirroring the managed event-driven sensor.
                    for (const auto& rec : event_reader.PollNew())
                    {
                        std::shared_ptr<NativeSensor> target;
                        switch (rec.kind)
                        {
                        case hsm::collector::EventLogKind::ApplicationError:
                            target = app_error;
                            break;
                        case hsm::collector::EventLogKind::SystemError:
                            target = sys_error;
                            break;
                        case hsm::collector::EventLogKind::ApplicationWarning:
                            target = app_warning;
                            break;
                        case hsm::collector::EventLogKind::SystemWarning:
                            target = sys_warning;
                            break;
                        }
                        if (target)
                            PostStartValue(target->Path(), target->Type(),
                                           "\"" + EscapeJson(rec.event_id) + "\"",
                                           HSM_SENSOR_STATUS_OK,
                                           "Source: " + rec.source + ". Message: " + rec.message);
                    }
                }
                catch (...)
                {
                }

                {
                    std::unique_lock<std::mutex> lock(win_info_cv_mutex_);
                    if (win_info_cv_.wait_for(lock, period, [this] { return win_info_stop_; }))
                        return;
                }
            }
#endif
        }

        void RunTopCpuLoop()
        {
#ifdef _WIN32
            hsm::collector::WindowsCpuSampler sampler;
            std::map<std::string, std::shared_ptr<NativeSensor>> sensor_cache;
            const auto period = std::chrono::milliseconds(top_cpu_period_ms_);

            // Dedicated cap on the number of distinct "Top CPU processes/<name>" sensors this
            // feature may ever create. The server sensor registry (sensors_) is permanent — there
            // is no delete-sensor API — so without a bound a host that churns through distinctly
            // named processes (CI/build agents, batch jobs) would grow the namespace without limit
            // and could silently consume the global MaxSensors cap, starving legitimately-busy
            // processes. 8x the per-tick count (min 64) leaves generous headroom for normal
            // rotation of busy processes while containing runaway churn. Once the cap is reached,
            // new names are skipped; already-tracked names keep updating.
            const size_t max_tracked_names =
                std::max<size_t>(static_cast<size_t>(top_cpu_count_) * 8, 64);
            bool cap_logged = false;

            sampler.Sample(); // seed baseline — first call returns empty map, so first post is a true delta

            while (true)
            {
                {
                    std::unique_lock<std::mutex> lock(top_cpu_cv_mutex_);
                    if (top_cpu_cv_.wait_for(lock, period, [this] { return top_cpu_stop_; }))
                        return; // stop requested — exit before touching the collector again
                }

                try
                {
                    const auto by_name = sampler.Sample();
                    const auto top = hsm::collector::SelectTopN(by_name, top_cpu_count_, top_cpu_min_percent_);
                    for (const auto& usage : top)
                    {
                        auto it = sensor_cache.find(usage.name);
                        if (it == sensor_cache.end())
                        {
                            // Dedicated namespace cap: stop creating new per-process sensors once
                            // the bound is reached so transient processes can't grow the registry
                            // without limit or exhaust the global MaxSensors cap. Log once.
                            if (sensor_cache.size() >= max_tracked_names)
                            {
                                if (!cap_logged)
                                {
                                    LogError("top-CPU: tracked-process cap (" +
                                             std::to_string(max_tracked_names) +
                                             ") reached; new process names will not get a sensor.");
                                    cap_logged = true;
                                }
                                continue;
                            }

                            // Creating a sensor from this background thread (after Start) is safe:
                            // CollectorImpl::CreateSensor serializes on mutex_, and the scheduler
                            // reads the registry only via a snapshot under the same lock.
                            // Path line: the resolved exe path, or an explicit "system process" note
                            // when QueryFullProcessImageNameW was denied (protected/system process such
                            // as vmmemWSL / System), so an empty path reads as intentional, not a bug.
                            // Mirrors the managed WindowsTopCpuMonitor description. ASCII-only literal
                            // (plain '-', not an em-dash): this string is the sensor description sent on
                            // the wire, and MSVC without /utf-8 reads narrow literals in the system code
                            // page, so a non-ASCII byte here could turn into mojibake on a non-UTF-8 host.
                            RegistrationOptions opts = InstantRegistrationDefaults();
                            opts.description =
                                "Top **" + std::to_string(top_cpu_count_) + "** CPU consumers"
                                                                            " by % of machine CPU" +
                                (usage.full_path.empty()
                                     ? "\n\n**Path:** _(system process - path unavailable)_"
                                     : "\n\n**Path:** `" + usage.full_path + "`");
                            // Computer-sensor registration — mirrors the managed WindowsTopCpuMonitor
                            // (#1318) for wire parity. Same is_computer_sensor/TTL/grafana shape as the
                            // per-interface network speed sensors (#1189 at L4005-L4016), but this is an
                            // instant sensor: no EMA statistics (network is a bar with statistics=EMA),
                            // and keep_history is left unset so TotalCPUPrototype's server-default
                            // behavior applies identically on both collectors.
                            opts.unit = 100;      // Unit::Percents
                            opts.ttl_ms = 300000; // 5 min
                            opts.enable_grafana = TriBool::True;
                            opts.is_computer_sensor = true;
                            // .NET InstantSensorOptions.ToApi emits DisplayUnit = null (not 0), so the
                            // native registration must too or conformance parity breaks.
                            opts.has_display_unit = false;
                            std::shared_ptr<NativeSensor> sensor;
                            // RevealDefaultPath + is_computer_sensor => CalculateSystemPath produces
                            // <ComputerName>/.computer/Top CPU processes/<name>. A bare
                            // "Top CPU processes/<name>" here would instead create a separate top-level
                            // node next to .computer (#1189 bug class).
                            const std::string path = RevealDefaultPath("Top CPU processes", usage.name, /*is_computer_sensor=*/true);
                            if (CreateSensor(path.c_str(),
                                             HSM_SENSOR_TYPE_DOUBLE, false, "", sensor, opts) == HSM_RESULT_OK)
                            {
                                it = sensor_cache.emplace(usage.name, sensor).first;
#if defined(HSM_COLLECTOR_HTTP)
                                // This sensor was created after Start (lazy), so it was not in the
                                // Start snapshot that PostRegistrationsWire sent. Register it now
                                // so the server gets the description. HttpTransport::Post is
                                // thread-safe (per-call libcurl easy handle).
                                if (send_wire_)
                                    PostRegistrationsOrRetry({ std::move(sensor) }, /*runtime=*/true);
#endif
                            }
                            else
                                continue;
                        }
                        it->second->AddDouble(usage.percent, HSM_SENSOR_STATUS_OK, nullptr);
                    }
                }
                catch (const std::exception& ex)
                {
                    LogError(std::string("top-CPU sampling error: ") + ex.what());
                }
            }
#endif
        }

        // --- End top-CPU sampling ---

        void StartWorker()
        {
            {
                std::lock_guard<std::mutex> guard(hang_mutex_);
                send_cancelled_ = false;
            }

            // No transport ResetCancel here: StopWorker re-arms it right after the join, so a
            // restart's registration POST (sent BEFORE this runs) is never aborted (#1432).

            {
                std::lock_guard<std::mutex> guard(queue_mutex_);
                worker_stop_ = false;
            }

            worker_ = std::thread([this] { WorkerLoop(); });
        }

        void StartScheduler()
        {
            scheduler_task_->Start();
        }

        void StopScheduler()
        {
            scheduler_task_->Stop();
        }

        // Earliest next periodic due time (steady ms) across all periodic sensors; the
        // scheduler sleeps until then instead of polling. Reads each sensor's lock-free hint,
        // so no sensor lock is taken under the collector lock. Far future when nothing periodic.
        int64_t EarliestNextPostMs()
        {
            int64_t earliest = (std::numeric_limits<int64_t>::max)();
            std::lock_guard<std::mutex> guard(mutex_);
            for (const auto& sensor : sensors_)
                if (sensor.second->IsPeriodic())
                    earliest = std::min(earliest, sensor.second->NextPostHint());

            return earliest;
        }

        // Each due periodic sensor builds its post under its own lock and publishes through the
        // data gate. Sensor locks are taken strictly outside the collector lock (snapshot
        // first), same one-way order as everywhere else. A throwing user function callback is
        // isolated so it cannot kill the scheduler loop or starve the other sensors (onError).
        void TickPeriodicSensors()
        {
            std::vector<std::shared_ptr<NativeSensor>> periodic;
            {
                std::lock_guard<std::mutex> guard(mutex_);

                for (const auto& sensor : sensors_)
                    if (sensor.second->IsPeriodic())
                        periodic.push_back(sensor.second);
            }

            for (const auto& sensor : periodic)
            {
                InvokeIsolated([&] {
                    std::string json;
                    if (sensor->TryBuildPeriodicJson(json))
                        EnqueueIfRunning(std::move(json));
                });
            }
        }

        void StopWorker()
        {
            // Cancel in-flight sends FIRST so a worker blocked inside a hung TrySendBatch wakes
            // up (the hung send fails, its batch is re-enqueued) and the join below stays bounded.
            {
                std::lock_guard<std::mutex> guard(hang_mutex_);
                send_cancelled_ = true;
            }

            hang_cv_.notify_all();

#if defined(HSM_COLLECTOR_HTTP)
            // Abort an in-flight POST so a worker blocked in libcurl wakes up (the send fails, the
            // batch re-enqueues, the stop drain retries it) and the join below stays bounded. The
            // xfer-abort reads a lock-free atomic, so this is safe without the hang/queue locks. The same
            // cancel ends an attempt of the log folder report in flight on its own thread.
            log_folder_stopping_.store(true, std::memory_order_release);
            if (http_transport_)
                http_transport_->Cancel();
            if (session_transport_)
                session_transport_->Cancel();
#endif

            {
                std::lock_guard<std::mutex> guard(queue_mutex_);
                worker_stop_ = true;
            }

            queue_cv_.notify_all();

            if (worker_.joinable())
                worker_.join();

#if defined(HSM_COLLECTOR_HTTP)
            log_folder_task_.Stop();
            log_folder_stopping_.store(false, std::memory_order_release);

            // #1432: the cancel is scoped to the joins above, so re-arm the transport as soon as the
            // worker and the report's thread are gone. A sticky cancel flag made everything sent
            // afterwards fail before it left the process — the stop drain (partial bars, last values, the
            // ".module/Version" Stop: post) and, on a restart, the registration batch Start POSTs before
            // StartWorker.
            // Nothing else can be mid-request here: the samplers that register at runtime are
            // stopped before StopWorker, and Stop/Dispose are serialized by op_mutex_, so the only
            // transport user left is the stop drain on this thread.
            if (http_transport_)
                http_transport_->ResetCancel();
            if (session_transport_)
                session_transport_->ResetCancel();
#endif
        }

        void WorkerLoop()
        {
            std::unique_lock<std::mutex> lock(queue_mutex_);

            while (!worker_stop_)
            {
                queue_cv_.wait_for(
                    lock,
                    std::chrono::milliseconds(collect_period_ms_),
                    [this] { return worker_stop_ || dispatch_kick_; });

                if (worker_stop_)
                    break;

                dispatch_kick_ = false;
#if defined(HSM_COLLECTOR_HTTP)
                // Runtime registrations first, so the server knows a new sensor before its values.
                // The queue lock is released around the POST, as around every send.
                if (send_wire_)
                {
                    lock.unlock();
                    FlushRuntimeRegistrations();
                    lock.lock();
                    if (worker_stop_)
                        break;
                }
#endif
                DispatchQueuedLocked(lock, /*clear_remainder_on_failure=*/false);
            }
        }

        // Bounded stop-flush budget, mirroring the managed DataProcessor/ShutdownMode matrix:
        //   graceful stop    -> clamp(RequestTimeout, 1 s, 5 s)  (DataProcessor._stopFlushTimeout)
        //   terminal dispose -> min(that, 1 s)                   (ShutdownMode.StopWaitTimeout)
        // A stop must never hold its host's shutdown hostage to a hung transport, so the drain gets
        // at most this much wall-clock time in total — but against a healthy server that is far more
        // than it needs and the data is delivered (#1432). A disposing host is on its way out (the
        // agent's self-update restart), hence the tighter terminal ceiling.
        int64_t StopDrainBudgetMs(bool terminal) const
        {
            const int64_t timeout = request_timeout_ms_;
            const int64_t graceful = (std::max<int64_t>)(1000, (std::min<int64_t>)(timeout, 5000));
            return terminal ? (std::min<int64_t>)(graceful, 1000) : graceful;
        }

        void DrainQueueOnStop(bool terminal)
        {
            // The deadline is written here and read by HttpSendBatch on this same (stop) thread:
            // the worker is already joined, the samplers are stopped, and op_mutex_ serializes
            // Stop/Dispose, so no other thread sends while the drain runs.
            struct DrainWindow
            {
                NativeCollector& owner;
                DrainWindow(NativeCollector& collector, bool terminal_stop)
                    : owner(collector)
                {
                    owner.stop_drain_deadline_ =
                        std::chrono::steady_clock::now() +
                        std::chrono::milliseconds(owner.StopDrainBudgetMs(terminal_stop));
                    owner.stop_drain_active_ = true;
                }
                ~DrainWindow() { owner.stop_drain_active_ = false; }
            } drain_window(*this, terminal);

#if defined(HSM_COLLECTOR_HTTP)
            // A sensor created (or given an alert) since the worker's last cycle is registered
            // before the drain sends its values; inside the drain window, so it is bounded too.
            if (send_wire_)
                FlushRuntimeRegistrations();
#endif

            size_t dropped = 0;
            {
                std::unique_lock<std::mutex> lock(queue_mutex_);
                dropped = DispatchQueuedLocked(lock, /*clear_remainder_on_failure=*/true);
            }

#if defined(HSM_COLLECTOR_HTTP)
            // Last, so a report takes no budget from a registration or a value; not to a server that has
            // just failed one.
            if (send_wire_ && dropped == 0)
                FlushUntriedLogFolderReport();
#endif

            // Info, not Debug: since #1432 the drain really sends, so a drop here means the server
            // rejected the stop flush or never answered it and that data is gone. Rule #8 says loss
            // must be visible, and Info is what the file sink keeps by default (there is no Warning
            // level in the C ABI, and adding one would be ABI growth this fix does not need). It
            // stays out of the Error sink because it is a contracted bounded-shutdown outcome, not
            // a collector fault — the send failure that caused it is logged as an Error by the send
            // path. One line per restart, so it is not the Event Log spam that made an earlier
            // Error-level version of this too loud. Logged outside the queue lock so a slow sink
            // cannot stall shutdown.
            if (dropped > 0)
                LogMessage(HSM_LOG_LEVEL_INFO,
                           "Collector stop dropped " + std::to_string(dropped) +
                               " pending value(s): the bounded stop flush could not deliver them.");
        }

        // Pops and sends batches of up to max_values_in_package_ until the queue is empty or a
        // send fails. The lock is dropped around the send so enqueues never wait on dispatch.
        // On failure the batch is re-enqueued at the TAIL (ReEnqueueLocked: kept unless the buffer
        // is full, in which case the retry — the oldest data — is dropped by the #1088 backstop) —
        // or, during the stop flush, everything left is dropped so shutdown cannot hang on a
        // failing transport. Returns the number of values dropped (only non-zero on the
        // clear-on-failure stop path).
        size_t DispatchQueuedLocked(std::unique_lock<std::mutex>& lock, bool clear_remainder_on_failure)
        {
            while (!queue_.empty())
            {
                std::vector<std::string> batch;
                // Each payload's stamp, index-aligned with `batch`: the sender only takes the JSON,
                // but a failed send puts every value back with the stamp it first entered with.
                std::vector<QueueStamp> stamps;
                // A file value's route, index-aligned too (null for every other value).
                std::vector<std::shared_ptr<const FileRoute>> routes;
                const auto batch_size = std::min(queue_.size(), static_cast<size_t>(max_values_in_package_));
                batch.reserve(batch_size);
                stamps.reserve(batch_size);
                routes.reserve(batch_size);

                // The package's collect time, read BEFORE the values are popped — managed DataPackage
                // captures its _now at construction — so a value's wait is package time - enqueue time.
                // A file payload is not averaged: the managed file queue never feeds this sensor.
                const int64_t package_ms = queue_clock_->SteadyNowMs();
                PackageWait wait;

                for (size_t index = 0; index < batch_size; ++index)
                {
                    QueuedPayload& front = queue_.front();
                    if (!front.stamp.is_file)
                        wait.Add(package_ms - front.stamp.enqueued_ms);
                    stamps.push_back(front.stamp);
                    batch.push_back(std::move(front.json));
                    routes.push_back(std::move(front.route));
                    queue_.pop_front();
                }

                lock.unlock();

                // Measure the package BEFORE the send: a sender is free to consume the batch
                // (the recording sender moves every value out of it), which made the reported
                // size 0 whatever the unit (#1459). Only when the stats sensors exist — the flag
                // is sticky, so reading it early is the same answer the post path would get, and a
                // collector without the queue group does not walk the batch at all.
                const bool measure_package = queue_diagnostics_enabled_.load(std::memory_order_acquire);
                const size_t batch_values = batch.size();
                size_t batch_bytes = 0;
                if (measure_package && !batch.empty())
                {
                    for (const auto& json : batch)
                        batch_bytes += json.size();

                    // The body is the JSON ARRAY the send path builds from these elements, so
                    // count the brackets and the separating commas too (n + 1 bytes). Managed
                    // measures the serialized body, which includes them; leaving them out here
                    // would keep the two collectors a systematic ~1% apart (rule #10).
                    batch_bytes += batch.size() + 1;
                }

                batch_handled_ = 0;
                batch_routes_ = &routes;
                const auto sent = TrySendBatch(batch);
                batch_routes_ = nullptr;
                // Per-package queue stats — only on a real send (not the stop-flush drop path), posted
                // here in the UNLOCKED window: bars only aggregate, so there's no re-entrancy on
                // queue_mutex_ and no enqueue from within dispatch.
                if (sent && measure_package && !clear_remainder_on_failure)
                    PostPackageStats(batch_values, batch_bytes, wait);
                lock.lock();

                if (!sent)
                {
                    // A sender that delivers a batch in parts (the session, when the batch does
                    // not fit one frame) says how many leading values are settled; only the rest
                    // goes back, or the delivered part would arrive twice.
                    // A value the sender emptied is settled too (dropped and counted by it).
                    const size_t handled = (std::min)(batch_handled_, batch.size());
                    if (clear_remainder_on_failure)
                    {
                        size_t dropped = queue_.size();
                        for (size_t index = handled; index < batch.size(); ++index)
                            dropped += batch[index].empty() ? 0 : 1;
                        queue_.clear();
                        return dropped;
                    }

                    for (size_t index = handled; index < batch.size(); ++index)
                    {
                        if (!batch[index].empty())
                            ReEnqueueLocked(QueuedPayload{ std::move(batch[index]), stamps[index], std::move(routes[index]) });
                    }

                    return 0;
                }
            }

            return 0;
        }

        bool TrySendBatch(std::vector<std::string>& batch)
        {
            // Counted before anything can hang or fail the send (test seam, #1751).
            send_attempts_.fetch_add(1, std::memory_order_relaxed);

            // Injected transport hang: block until the hang is lifted or the stop path cancels
            // in-flight sends. A cancelled hung send is a failed send — the worker re-enqueues
            // the batch and the stop drain drops it, keeping shutdown bounded.
            {
                std::unique_lock<std::mutex> lock(hang_mutex_);

                if (send_hang_)
                {
                    // Counted while parked, so a test knows the batch has left the queue.
                    ++hung_sends_;
                    hang_cv_.wait(lock, [this] { return !send_hang_ || send_cancelled_; });
                    --hung_sends_;

                    if (send_hang_)
                    {
                        // Test seam (#1751): the hang that ends with this cancellation.
                        if (hang_ends_with_cancel_)
                        {
                            hang_ends_with_cancel_ = false;
                            send_hang_ = false;
                        }

                        return false;
                    }
                }

                // Test seam (#1751): a sender that is down fails every send at once.
                if (send_fail_all_)
                    return false;
            }

            // The injected failure fires BEFORE anything is recorded — mirrors the C# harness's
            // RecordingSender, whose failure must throw before any value is captured.
            if (TryConsumeFailToken())
                return false;

            return sender_(batch);
        }

        // Default send seam: record the batch for the behavior corpus + the sent_count/get_sent_json
        // accessors. Swapped for a libcurl POST by TestInstallHttpSender (HTTP build) before Start.
        bool RecordBatch(std::vector<std::string>& batch)
        {
            std::lock_guard<std::mutex> guard(mutex_);

            for (auto& json : batch)
                sent_values_.push_back(std::move(json));

            return true;
        }

#if defined(HSM_COLLECTOR_HTTP)
        // One POST attempt per batch. A non-2xx or transport failure returns false, so the
        // dispatcher re-enqueues the batch at the tail — the same durable-retry contract the C#
        // queue uses (it re-enqueues on PackageSendingInfo.Error != null, including 5xx and 4xx).
        // The Polly-equivalent in-send backoff (RetryPolicy, unit-tested separately) is a
        // non-blocking refinement layered on later; doing it inline would block the single worker
        // thread for up to the RetryPolicy max-delay per batch.
        bool HttpSendBatch(std::vector<std::string>& batch)
        {
            // The data queue batches values to /list (DataHandlers RouteForSensorValue is_batch=true)
            // as a JSON array; each element is the already-serialized wire value.
            std::string body = "[";
            for (size_t index = 0; index < batch.size(); ++index)
            {
                if (index != 0)
                    body += ',';
                body += batch[index];
            }
            body += "]";

            std::vector<hsm::http::HttpHeader> headers = {
                { "Key", access_key_ },
                { "ClientName", client_name_ },
                { "Content-Type", "application/json" },
            };
            // Append extra headers set by the host (e.g. X-Agent-Version from the agent).
            for (const auto& [hdr_name, hdr_value] : extra_request_headers_)
                headers.push_back({ hdr_name, hdr_value });

            // On the stop drain each send gets only what is left of the stop budget, so a hung
            // server costs the host at most that budget instead of the full request timeout. A
            // spent budget drops the batch without even opening a connection (#1432).
            int64_t timeout_ms = request_timeout_ms_;
            if (stop_drain_active_)
            {
                const auto remaining = std::chrono::duration_cast<std::chrono::milliseconds>(
                                           stop_drain_deadline_ - std::chrono::steady_clock::now())
                                           .count();
                if (remaining <= 0)
                    return false;

                timeout_ms = (std::min<int64_t>)(timeout_ms, remaining);
            }

            const auto response = http_transport_->Post(endpoints_.List(), body, headers, timeout_ms);

            // Dispatch any X-Hsm-Directive headers the server included in the response.
            if (directive_callback_ != nullptr && response.IsSuccess())
            {
                for (const auto& h : response.response_headers)
                {
                    if (h.name == "x-hsm-directive")
                        DispatchServerDirective(h.value);
                }
            }

            // Managed-parity send diagnostic (BaseHandlers "Failed to send data ... Code = ..."):
            // report a failed batch with the HTTP status. Deduplicated, so a sustained outage collapses
            // to one line per window (the batch is re-enqueued by the dispatcher — the retry itself is
            // not logged, matching the queue's silent re-enqueue).
            if (!response.IsSuccess())
            {
                const std::string msg = "Failed to send " + std::to_string(batch.size()) + " value(s): HTTP " +
                                        std::to_string(response.status_code) +
                                        (response.error.empty() ? "" : " " + response.error);
                // The level must say what actually happened (#1432). send_cancelled_ stays latched
                // from StopWorker through the drain, so it alone no longer identifies a cancelled
                // send: during the drain the POST is a REAL send, and a 503 / refused connection /
                // TLS error there is a genuine failure that costs data — it keeps the Error level
                // (the drop breadcrumb reports how much was lost). Only a send aborted before the
                // join was truly cancelled by the stop: expected, so Debug, and the text says so
                // instead of blaming the server. Everything else is a normal running failure (Error,
                // deduplicated).
                bool cancelled_by_stop;
                {
                    std::lock_guard<std::mutex> guard(hang_mutex_);
                    cancelled_by_stop = send_cancelled_;
                }
                if (cancelled_by_stop && !stop_drain_active_)
                    LogMessage(HSM_LOG_LEVEL_DEBUG, msg + " (send cancelled by the collector stop)");
                else
                    LogError(msg);
            }

            return response.IsSuccess();
        }
#endif

#if defined(HSM_COLLECTOR_HTTP)
        // One server directive, "name:argument" or a bare name, to the host's callback as verb and
        // payload: the text of one X-Hsm-Directive header line over HTTP, or the body of one
        // {"op":"directive"} push on the session (#1660 step 5). Both paths split it the same way,
        // so the host sees the same calls in the same order whichever transport carried them.
        // A directive that is empty or whitespace only carries nothing and is not handed on, as the
        // managed ServerDirectives.Receive skips it (string.IsNullOrWhiteSpace).
        void DispatchServerDirective(const std::string& directive)
        {
            if (directive_callback_ == nullptr || IsWhiteSpaceOnlyUtf8(directive))
                return;

            const auto colon = directive.find(':');
            if (colon != std::string::npos)
                directive_callback_(directive.substr(0, colon).c_str(), directive.substr(colon + 1).c_str(), directive_user_data_);
            else
                directive_callback_(directive.c_str(), "", directive_user_data_);
        }

        // The data queue's batch as `list` frames on the session. A batch that does not fit one
        // frame is split; every frame is acknowledged on its own. The result is the HTTP rule:
        // 2xx is delivered, anything else (or no ack) sends the batch back to the queue.
        bool SessionSendBatch(std::vector<std::string>& batch)
        {
            // What one frame may wait for its ack: the request timeout, or what is left of the
            // stop budget. Asked again for every frame: a batch split into several frames must
            // not spend the remaining budget once per frame. False = the budget is spent.
            const auto frame_timeout = [this](int64_t& timeout_ms) {
                timeout_ms = request_timeout_ms_;
                if (!stop_drain_active_)
                    return true;

                const auto remaining = std::chrono::duration_cast<std::chrono::milliseconds>(
                                           stop_drain_deadline_ - std::chrono::steady_clock::now())
                                           .count();
                if (remaining <= 0)
                    return false;

                timeout_ms = (std::min<int64_t>)(timeout_ms, remaining);
                return true;
            };

            int64_t timeout_ms = 0;
            if (!frame_timeout(timeout_ms))
                return false;

            const size_t room = session_transport_ ? session_transport_->MaxBodyBytes() : 0;
            if (room == 0)
            {
                LogMessage(HSM_LOG_LEVEL_DEBUG, "Not sent " + std::to_string(batch.size()) + " value(s): no collector session.");
                return false;
            }

            size_t index = 0;
            while (index < batch.size())
            {
                // Everything before this frame was acknowledged, or dropped and counted.
                batch_handled_ = index;
                std::string body = "[";
                size_t count = 0;
                while (index < batch.size())
                {
#if defined(HSM_COLLECTOR_LARGE_FILES)
                    // A file value above a quarter of this session's frame limit takes the file connection
                    // when it is there (ADR-0022 point 20): emptied here, settled (taken or dropped).
                    if (batch_routes_ != nullptr && index < batch_routes_->size() && (*batch_routes_)[index] && !batch[index].empty() &&
                        RouteAtSend(*(*batch_routes_)[index], room) != large_files::RouteResult::NotRouted)
                    {
                        batch[index].clear();
                        ++index;
                        continue;
                    }
#endif
                    const std::string& element = batch[index];
                    // "[" + element + "]" must fit. A value that cannot fit a frame on its own
                    // has no way to the server: dropped and counted, or it would come back with
                    // every retry and block everything behind it.
                    if (element.size() + 2 > room)
                    {
                        LogError("Dropped a value of " + std::to_string(element.size()) +
                                 " bytes: it is larger than a collector session frame (" + std::to_string(room) + " bytes).");
                        queue_overflow_count_.fetch_add(1, std::memory_order_relaxed);
                        // Emptied: settled, whatever happens to the frame around it (the
                        // dispatcher neither re-enqueues nor counts an emptied value).
                        batch[index].clear();
                        ++index;
                        continue;
                    }
                    // The element, the closing "]" and, behind another element, a comma. The
                    // frame's first element pays no comma: with the check above that makes it
                    // always fit, so a frame is never left empty by a value that exactly fills it
                    // (counting the comma there sent such a value round this loop forever).
                    if (body.size() + element.size() + (count != 0 ? 2 : 1) > room)
                        break;
                    if (count != 0)
                        body += ',';
                    body += element;
                    ++count;
                    ++index;
                }
                if (count == 0)
                    continue; // only dropped values were left
                body += ']';

                if (!frame_timeout(timeout_ms))
                    return false;

                const auto result = session_transport_->Request("list", body, timeout_ms);
                if (!result.IsSuccess())
                {
                    const std::string msg = "Failed to send " + std::to_string(count) + " value(s) on the collector session: " +
                                            (result.acked ? "status " + std::to_string(result.status) : std::string("no ack")) +
                                            (result.error.empty() ? "" : " (" + result.error + ")");
                    // A refusal by the server is an error worth a line. "No ack" is the state of
                    // the session, which the session reports itself, and a send cancelled by the
                    // stop is expected.
                    if (result.acked)
                        LogError(msg);
                    else
                        LogMessage(HSM_LOG_LEVEL_DEBUG, msg);
                    return false;
                }
            }
            return true;
        }
#endif

        bool TryConsumeFailToken()
        {
            auto current = fail_next_.load();

            while (current > 0)
            {
                if (fail_next_.compare_exchange_weak(current, current - 1))
                    return true;
            }

            return false;
        }

        mutable std::mutex mutex_;
        CollectorState state_ = CollectorState::Stopped;
        std::unordered_map<std::string, std::shared_ptr<NativeSensor>> sensors_;
        std::vector<std::shared_ptr<AlertData>> alert_data_; // alert handles, owned for the collector's lifetime
        std::vector<std::string> sent_values_;
        std::vector<std::string> registrations_;
        // Registration texts replaced in place by an attach while running (OnRegistrationChanged),
        // kept so a pointer returned by RegistrationJson(index) never dangles.
        std::vector<std::string> retired_registrations_;
        // Texts replaced by hsm_sensor_set_description: the latest kRetiredDescriptionTexts only.
        std::deque<std::string> retired_description_texts_;
        static constexpr size_t kRetiredDescriptionTexts = 256;
        // One-shot values queued (pre-formatted wire/record JSON) while not yet accepting data, drained
        // into the send queue on the next Start. Lets a sensor registered pre-Start emit an initial
        // value on connect (mirrors managed SensorBase.StartAsync) instead of having it dropped by the
        // data gate. Guarded by mutex_.
        std::vector<std::string> deferred_start_values_;
        // Version sensors that re-post their value with a "Start:"/"Stop:" comment on every
        // lifecycle transition (#1433) — mirrors managed ProductVersionSensor. Guarded by mutex_.
        std::vector<VersionMarker> version_markers_;
        // Bumped on every Start (under mutex_, together with the state flip) so a marker's
        // emitted_start_epoch identifies the run its Start value went out for. Starts at 1 because
        // a fresh marker carries 0 = "never emitted".
        int64_t start_epoch_ = 0;
        // The last failed operation's message. Written by SetError/ClearError from ANY thread —
        // host calls and the collector's own workers alike — and read by hsm_collector_last_error,
        // so it has its own LEAF mutex (#1444): it is taken while mutex_ is held, never the other
        // way round, and nothing is called while it is held.
        mutable std::mutex error_mutex_;
        mutable std::string last_error_;

        std::mutex queue_mutex_;
        std::condition_variable queue_cv_;
        std::deque<QueuedPayload> queue_;
        // The clock the send queue stamps with (#1480): the collector's clock_, mirrored here under
        // queue_mutex_ by SetClock so the enqueue path reads it without taking mutex_.
        std::shared_ptr<Clock> queue_clock_ = std::make_shared<RealClock>();
        bool worker_stop_ = false;
        bool dispatch_kick_ = false;
        std::thread worker_;
        std::atomic<int32_t> fail_next_{ 0 };

        // Bounded stop drain (#1432). Written by the stop thread before the drain and read by the
        // send path during it; the worker is joined by then and only starts again after these are
        // cleared (thread creation/join carry the happens-before), so no lock is needed.
        bool stop_drain_active_ = false;
        // Set by a sender that delivers a batch in parts: how many leading values of the batch in
        // flight are settled (delivered, or dropped and counted). Read by the dispatcher after a
        // failed send; only the sending thread touches it.
        size_t batch_handled_ = 0;
        // The routes of the batch in flight, index-aligned with it (DispatchQueuedLocked); only the sending
        // thread touches it, null outside a send.
        const std::vector<std::shared_ptr<const FileRoute>>* batch_routes_ = nullptr;
        std::chrono::steady_clock::time_point stop_drain_deadline_{};

        // Collector self-monitoring (#1198 follow-up): wires VALUES for the registered-but-empty
        // ".module/Service alive" heartbeat and the ".module/Collector queue stats" sensors. Handles
        // are captured when the groups are added. Service alive (a heartbeat) and the queue-overflow
        // delta are posted by a dedicated thread; the per-package stats (items/time/size) are posted
        // from the dispatch send path in its UNLOCKED window (bars only aggregate, never enqueue).
        //
        // A host may add either group AFTER Start, so the handles are published by one thread while
        // the self-monitor thread and the dispatch path already read them (#1453). They therefore
        // live behind self_monitor_handles_mutex_, a LEAF mutex: a reader copies the whole struct
        // and releases it before touching a sensor, so no collector lock is ever taken under it.
        // The two "enabled" flags only gate work, never dereference, so they are plain atomics.
        std::atomic<bool> collector_monitoring_enabled_{ false };
        std::atomic<bool> queue_diagnostics_enabled_{ false };
        // Whether the Queue overflow sensor is registered (its handle is set). Stop reads it for
        // its drop log, independently of whether the handle snapshot succeeds (#1515).
        std::atomic<bool> queue_overflow_registered_{ false };
        mutable std::mutex self_monitor_handles_mutex_;
        SelfMonitorHandles self_monitor_handles_;
        // First heartbeat of the sensor's life posts `false` as a start marker (#1433). Owned by
        // the collector so a Stop/Start cycle does not re-arm it; written only by the self-monitor
        // thread, whose creation and join carry the happens-before against Start/Stop.
        bool service_alive_first_beat_ = true;
        std::atomic<std::int64_t> queue_overflow_count_{ 0 };
        // Retries dropped at capacity since creation — never reset; read only by the test seam, so a
        // test can wait for the drop without racing the self-monitor's fold of queue_overflow_count_.
        std::atomic<std::int64_t> requeue_dropped_total_{ 0 };
        // Guards the self-monitor thread's arm/join pair. Deliberately NOT op_mutex_: a lifecycle
        // listener runs with op_mutex_ held and may register a sensor group, which arms the loop.
        std::mutex self_monitor_lifecycle_mutex_;
        std::thread self_monitor_thread_;
        std::mutex self_monitor_cv_mutex_;
        std::condition_variable self_monitor_cv_;
        bool self_monitor_stop_ = false;
        // Set when a group is registered while the loop is already sleeping, so the loop re-runs
        // its tick at once instead of waiting out the current deadline.
        bool self_monitor_wake_ = false;

        std::mutex hang_mutex_;
        std::condition_variable hang_cv_;
        bool send_hang_ = false;
        bool send_cancelled_ = false;
        int hung_sends_ = 0; // sends parked in the injected hang (test seam), guarded by hang_mutex_
        // Test seams (#1751), guarded by hang_mutex_: every send fails at once; the hang ends with
        // the cancellation of a send parked in it.
        bool send_fail_all_ = false;
        bool hang_ends_with_cancel_ = false;
        std::atomic<std::int64_t> send_attempts_{ 0 }; // sends started since creation (test seam)

        // Extra HTTP request headers injected into every data POST (#1198 agent-directive channel).
        // Set before Start; read only by the worker thread after Start — no lock needed.
        // {name, value} pairs; kept http-free so this compiles in non-HTTP builds (converted to
        // hsm::http::HttpHeader only in the HTTP-guarded send path).
        std::vector<std::pair<std::string, std::string>> extra_request_headers_;
        std::string collector_version_override_; // host-set; overrides HSM_COLLECTOR_VERSION_* for "Collector version"
        // Server-directive callback: called when a data-POST response carries X-Hsm-Directive headers.
        hsm_server_directive_callback_t directive_callback_ = nullptr;
        void* directive_user_data_ = nullptr;

        // Send seam: TrySendBatch delegates here. Default records into sent_values_; the public HTTP
        // transport (UseHttpTransport) swaps in a libcurl POST (installed before Start, read only by
        // the worker thread after Start — no lock needed for the swap).
        std::function<bool(std::vector<std::string>&)> sender_;
        // True once UseHttpTransport installs the live transport: payloads serialize to the .NET
        // server WIRE format instead of the canonical/behavior-corpus format. Set once before Start,
        // read without a lock (same one-way contract as sender_).
        bool send_wire_ = false;
        // Large file values (#1887), in every build (a build without them answers UNAVAILABLE): made with
        // the first watch or file; the data folder the application set.
        mutable std::mutex large_files_mutex_;
        std::unique_ptr<large_files::LargeFiles> large_files_;
        std::atomic<bool> dispose_on_uploader_said_{ false };
#if defined(HSM_COLLECTOR_LARGE_FILES)
        // A file value is routable only above a quarter of the smallest session frame a server announces: the
        // server's CollectorSessions.MaxFrameBytes is at least MinFrameBytes = 64 KiB (65,536 bytes).
        static constexpr size_t kMinRoutableFileBytes = 65536 / 4;
#endif
        // File values given a route copy since creation (test seam).
        std::atomic<std::uint64_t> route_copies_for_tests_{ 0 };

    public:
        std::uint64_t RouteCopiesForTests() const noexcept { return route_copies_for_tests_.load(); }

    private:
        std::string data_folder_setting_;
#if defined(HSM_COLLECTOR_LARGE_FILES)
        bool data_folder_note_said_ = false;
#endif
        // The module's log folder (#2118 part 4), guarded by mutex_: the last folder accepted (empty: none);
        // how many reports were recorded, and the texts of the last kKeptLogFolderReports; and whether the
        // current folder is due for a post.
        static constexpr size_t kKeptLogFolderReports = 2;
        LogFolderSource log_source_; // the host and module the folder was reported for
        std::string log_folder_;
        // The kinds declared with it (#2118 part 5b), in the order of the call; empty: none. Replaced with the
        // folder, so only one declaration is ever held.
        std::vector<LogKindDeclaration> log_kinds_;
        size_t log_folder_report_total_ = 0;
        std::deque<std::string> log_folder_reports_;
#if defined(HSM_COLLECTOR_HTTP)
        bool log_folder_post_pending_ = false;
        bool log_folder_may_launch_ = false;          // set by Start once the session exists and the registrations were posted
        uint64_t log_folder_version_ = 0;             // changes with every report to deliver
        int log_folder_attempts_ = 0;                 // attempts made to deliver the pending report, one in flight included; not one cut unsent
        std::unordered_set<int64_t> log_folder_said_; // the statuses already said for it; 0 for no answer
        int64_t log_folder_turn_ms_ = 0;              // when the attempt due now began to wait for registrations; 0 not yet
        // The delivery of the report (SendLogFolderWhenDue) on a thread of its own, started by the first
        // report of a run and joined by StopWorker. The due time is read by that thread outside mutex_.
        static constexpr int64_t kLogFolderNotDue = (std::numeric_limits<int64_t>::max)();
        static constexpr int64_t kLogFolderRegistrationsWaitMs = 15000;
        std::atomic<int64_t> log_folder_retry_first_ms_{ 15000 }; // a test shortens them
        std::atomic<int64_t> log_folder_retry_max_ms_{ 1800000 };
        std::atomic<bool> log_folder_held_for_tests_{ false };
        std::atomic<int64_t> log_folder_due_ms_{ kLogFolderNotDue };
        std::atomic<bool> log_folder_stopping_{ false };
        ScheduledTask log_folder_task_{ [] { return SteadyMs(); }, [this] { return log_folder_due_ms_.load(std::memory_order_acquire); },
                                        [this] { SendLogFolderWhenDue(); } };
#endif

#if defined(HSM_COLLECTOR_HTTP)
        std::unique_ptr<hsm::http::HttpTransport> http_transport_;
        // The collector session, when it is the transport (UseSessionTransport). Created by Start
        // and stopped by Stop; the pointer itself changes only while no sending thread runs.
        std::shared_ptr<hsm::http::SessionTransport> session_transport_;
        bool use_session_ = false;
        static constexpr int64_t kSessionCloseLingerMs = 1000;
        hsm::http::Endpoints endpoints_;
        // Runtime registrations awaiting the worker's next cycle (QueueRuntimeRegistration).
        std::mutex pending_registrations_mutex_;
        std::vector<std::shared_ptr<NativeSensor>> pending_registrations_;
        // The queued sensors whose registration post failed retryably (RetryRegistrations); the
        // flush that lands them says so at Info, closing the Error line the failure logged (#1515),
        // and counts only these (#1528). Guarded by pending_registrations_mutex_ and swapped out
        // with pending_registrations_, so every entry names a sensor that queue keeps alive.
        std::unordered_set<const NativeSensor*> retried_registrations_;
#endif

        // Periodic scheduler (issue #1095 §13): a single ScheduledTask worker that sleeps
        // until the earliest sensor due-time, read through the swappable clock seam. The
        // clock is shared with each periodic sensor (via SetClock at registration) so a test
        // clock drives both the wait and the sensors' due-checks.
        std::shared_ptr<Clock> clock_ = std::make_shared<RealClock>();
        std::unique_ptr<ScheduledTask> scheduler_task_;

        // Lifecycle operations (Start/Stop/Dispose) serialize on this coarse lock so a
        // dispose racing a stop joins the in-flight transition rather than duplicating
        // it. Listeners are invoked under it (after state_ flips) for consistent order.
        std::mutex op_mutex_;

        // Table sensors (#1848). The pipeline is made by the first table sensor and lives until the
        // collector is destroyed; its run is started by Start and stopped by Stop. tables_mutex_ is NOT
        // op_mutex_: a lifecycle listener runs under op_mutex_ and may create a table sensor.
        std::mutex tables_mutex_;
        std::unique_ptr<tables::TablePipeline> tables_;
        bool tables_may_run_ = false;  // from Start until a stop begins, under tables_mutex_
        bool tables_disposed_ = false; // set by Dispose under tables_mutex_; a later create is refused
        std::function<void()> before_table_create_lock_for_tests_;
        tables::TablePipelineOptions table_options_;
        std::shared_ptr<tables::ITableChannel> test_table_channel_;
        // The stop budget of the table run: its drain and the close of the table connection. Written
        // and read by the stop's thread only (under op_mutex_).
        std::chrono::steady_clock::time_point table_stop_deadline_{};
#if defined(HSM_COLLECTOR_HTTP) && defined(HSM_COLLECTOR_TABLES)
        static constexpr std::int64_t kTableCloseLingerMs = 1000;
        // The table connection of the session (#1848 part 4): made with the first table sensor of a
        // collector on the session, under tables_mutex_.
        std::shared_ptr<tables::SessionTableChannel> session_table_channel_;
        std::function<void(tables::SessionTableChannelOptions&)> session_table_options_for_tests_;
#endif
        // Set when the stop has folded the run's last Queue overflow bar; cleared by Start.
        std::atomic<bool> overflow_bar_closed_{ false };

        // Lifecycle listeners have their own lock: NotifyLifecycle snapshots under it and
        // invokes callbacks outside it, so a callback may add a listener without deadlocking.
        std::mutex listeners_mutex_;
        std::vector<LifecycleListener> lifecycle_listeners_;

        // Pluggable log sink + error deduplicator (overview.md "error-handling").
        std::mutex logger_mutex_;
        hsm_log_callback_t log_callback_ = nullptr;
        void* log_user_data_ = nullptr;
        std::unique_ptr<FileLogger> file_logger_; // built-in file sink (EnableFileLogging); guarded by logger_mutex_
        std::unordered_map<std::string, DedupEntry> dedup_;
        // Full path of the registered `.module/Collector errors` sensor, or empty when the host did
        // not register it. Guarded by logger_mutex_ (written once at registration, read per error).
        std::string collector_errors_path_;

        // [[maybe_unused]] marks options stored to mirror CollectorOptions but consumed only by
        // the HTTP transport (#1096), which has not landed yet — this keeps the clang
        // -Wunused-private-field lane (under -Werror) green without reordering the members
        // (which would trip -Wreorder against the constructor initializer list).
        std::string access_key_;
        std::string server_address_;
        [[maybe_unused]] int32_t port_;
        std::string client_name_;
        std::string module_;
        std::string computer_name_;
        int32_t max_queue_size_;
        int32_t max_values_in_package_;
        int32_t collect_period_ms_;
        int32_t request_timeout_ms_;
        int32_t max_sensors_;
        [[maybe_unused]] bool allow_untrusted_certificate_;
        [[maybe_unused]] bool allow_plaintext_transport_;
        int64_t dedup_window_ms_;
        int32_t max_deduplicated_messages_;
        // Metric-source seam (#1099): the value provider a default monitoring sensor reads on each
        // tick. Null is the no-op production default (no live values until a real factory is set).
        hsm_metric_source_factory_fn metric_source_factory_ = nullptr;
        hsm_metric_source_factory_ex_fn metric_source_factory_ex_ = nullptr;
        void* metric_source_factory_user_data_ = nullptr;

        // Top-CPU sensor sampling (#1179): optional background thread, Windows-only.
#ifdef _WIN32
        bool top_cpu_enabled_ = false;
        int32_t top_cpu_count_ = 0;
        double top_cpu_min_percent_ = 0.0;
        int32_t top_cpu_period_ms_ = 0;
        std::thread top_cpu_thread_;
        std::mutex top_cpu_cv_mutex_;
        std::condition_variable top_cpu_cv_;
        bool top_cpu_stop_ = false;

        // Per-interface network speed sampling (#1189): optional background thread, Windows-only.
        bool net_speed_enabled_ = false;
        int32_t net_speed_period_ms_ = 0;
        std::thread net_speed_thread_;
        std::mutex net_speed_cv_mutex_;
        std::condition_variable net_speed_cv_;
        bool net_speed_stop_ = false;

        // TCP connection failure rate (Windows-only): optional background thread that reads the
        // failed-connection-attempt counter delta each period and pushes it to a single Rate sensor
        // (created synchronously at Start, stored here so the loop only pushes).
        bool tcp_fail_rate_enabled_ = false;
        int32_t tcp_fail_rate_period_ms_ = 0;
        std::shared_ptr<NativeSensor> tcp_fail_rate_sensor_;
        std::thread tcp_fail_rate_thread_;
        std::mutex tcp_fail_rate_cv_mutex_;
        std::condition_variable tcp_fail_rate_cv_;
        bool tcp_fail_rate_stop_ = false;

        // Windows OS-info sampler (#1189 follow-up): a thread that periodically reads + posts the
        // typed "Windows OS info" sensors (TimeSpan/Version), which the double-only metric path can't.
        bool win_info_enabled_ = false;
        int32_t win_info_period_ms_ = 0;
        std::thread win_info_thread_;
        std::mutex win_info_cv_mutex_;
        std::condition_variable win_info_cv_;
        bool win_info_stop_ = false;

        // Windows service-status sampler (wrapper-parity gap #2): polls a named service via the Win32
        // SCM each scan period and posts the ".module/Service status" enum on change. Mirrors the
        // managed WindowsServiceStatusSensor — change-detection, and -1/Error + a long back-off when
        // the service is missing.
        bool service_status_enabled_ = false;
        std::string service_name_;
        int32_t service_status_scan_period_ms_ = 0;
        std::shared_ptr<NativeSensor> service_status_sensor_;
        std::thread service_status_thread_;
        std::mutex service_status_cv_mutex_;
        std::condition_variable service_status_cv_;
        bool service_status_stop_ = false;
#endif
    };

    hsm_result_t NativeSensor::AddInt(int32_t value, hsm_sensor_status_t status, const char* comment)
    {
        if (type_ != HSM_SENSOR_TYPE_INT)
            return HSM_RESULT_INVALID_ARGUMENT;

        return AddValueJson(std::to_string(value), status, comment);
    }

    hsm_result_t NativeSensor::AddBool(bool value, hsm_sensor_status_t status, const char* comment)
    {
        if (type_ != HSM_SENSOR_TYPE_BOOLEAN)
            return HSM_RESULT_INVALID_ARGUMENT;

        return AddValueJson(value ? "true" : "false", status, comment);
    }

    hsm_result_t NativeSensor::AddDouble(double value, hsm_sensor_status_t status, const char* comment)
    {
        if (type_ != HSM_SENSOR_TYPE_DOUBLE)
            return HSM_RESULT_INVALID_ARGUMENT;

        if (!std::isfinite(value))
            return HSM_RESULT_INVALID_ARGUMENT;

        return AddValueJson(DoubleJson(value), status, comment);
    }

    hsm_result_t NativeSensor::AddString(const char* value, hsm_sensor_status_t status, const char* comment)
    {
        if (type_ != HSM_SENSOR_TYPE_STRING)
            return HSM_RESULT_INVALID_ARGUMENT;

        if (value == nullptr)
            return HSM_RESULT_INVALID_ARGUMENT;

        return AddValueJson("\"" + EscapeJson(CopyString(value)) + "\"", status, comment);
    }

    hsm_result_t NativeSensor::AddEnum(int32_t value, hsm_sensor_status_t status, const char* comment)
    {
        if (type_ != HSM_SENSOR_TYPE_ENUM)
            return HSM_RESULT_INVALID_ARGUMENT;

        return AddValueJson(std::to_string(value), status, comment);
    }

    hsm_result_t NativeSensor::AddTimeSpan(int64_t ticks, hsm_sensor_status_t status, const char* comment)
    {
        if (type_ != HSM_SENSOR_TYPE_TIMESPAN)
            return HSM_RESULT_INVALID_ARGUMENT;

        // Value is the "c"-formatted TimeSpan as a JSON string (ASCII-only, so EscapeJson is a no-op).
        return AddValueJson("\"" + EscapeJson(TimeSpanCFormat(ticks)) + "\"", status, comment);
    }

    hsm_result_t NativeSensor::AddVersion(int32_t major, int32_t minor, int32_t build, int32_t revision, hsm_sensor_status_t status, const char* comment)
    {
        if (type_ != HSM_SENSOR_TYPE_VERSION)
            return HSM_RESULT_INVALID_ARGUMENT;

        return AddValueJson("\"" + EscapeJson(VersionString(major, minor, build, revision)) + "\"", status, comment);
    }

    hsm_result_t NativeSensor::AddValueJson(std::string value_json, hsm_sensor_status_t status, const char* comment)
    {
        if (!IsValidStatus(status))
            return HSM_RESULT_INVALID_ARGUMENT;

        const auto collector = collector_.lock();
        if (!collector)
            return HSM_RESULT_INVALID_STATE;

        if (is_last_value_)
        {
            std::lock_guard<std::mutex> guard(mutex_);
            last_value_json_ = std::move(value_json);
            last_status_ = status;
            last_comment_ = TrimComment(CopyString(comment));
            return HSM_RESULT_OK;
        }

        return collector->AddValueJson(path_, type_, value_json, status, comment);
    }

    hsm_result_t NativeSensor::AddBarInt(int32_t value)
    {
        if (type_ != HSM_SENSOR_TYPE_INT_BAR)
            return HSM_RESULT_INVALID_ARGUMENT;

        return AccumulateBar([value](MonitoringBar& bar) { bar.AddValue(static_cast<double>(value)); });
    }

    hsm_result_t NativeSensor::AddBarDouble(double value)
    {
        if (type_ != HSM_SENSOR_TYPE_DOUBLE_BAR)
            return HSM_RESULT_INVALID_ARGUMENT;

        // Silent skip, not an error: matches the C# bar AddValue contract (log-and-continue).
        if (!std::isfinite(value))
            return HSM_RESULT_OK;

        return AccumulateBar([value](MonitoringBar& bar) { bar.AddValue(value); });
    }

    hsm_result_t NativeSensor::AddBarIntPartial(int32_t min, int32_t max, int32_t mean, int32_t first, int32_t last, int32_t count)
    {
        if (type_ != HSM_SENSOR_TYPE_INT_BAR)
            return HSM_RESULT_INVALID_ARGUMENT;

        if (!IsValidIntPartial(min, max, mean, first, last, count))
            return HSM_RESULT_OK;

        return AccumulateBar([=](MonitoringBar& bar) {
            bar.AddPartial(
                static_cast<double>(min),
                static_cast<double>(max),
                static_cast<double>(mean),
                static_cast<double>(first),
                static_cast<double>(last),
                count);
        });
    }

    hsm_result_t NativeSensor::AddBarDoublePartial(double min, double max, double mean, double first, double last, int32_t count)
    {
        if (type_ != HSM_SENSOR_TYPE_DOUBLE_BAR)
            return HSM_RESULT_INVALID_ARGUMENT;

        if (!IsValidDoublePartial(min, max, mean, first, last, count))
            return HSM_RESULT_OK;

        return AccumulateBar([=](MonitoringBar& bar) { bar.AddPartial(min, max, mean, first, last, count); });
    }

    template <typename Accumulate>
    hsm_result_t NativeSensor::AccumulateBar(Accumulate&& accumulate)
    {
        const auto collector = collector_.lock();
        if (!collector)
            return HSM_RESULT_INVALID_STATE;

        // Roll-on-add: a value arriving past the close publishes the closed bar and opens a
        // fresh aligned one. publish_mutex_ spans the snapshot AND the enqueue, so this closed bar
        // cannot be overtaken by a partial of the next window published by the scheduler (#1428) —
        // the server persists on a NEW OpenTime, so a reordering there reorders stored bars. The
        // closed-bar JSON is built under the sensor lock but enqueued after releasing it — the
        // collector takes sensor locks while holding its own, so the reverse nesting would deadlock.
        std::lock_guard<std::mutex> publish_guard(publish_mutex_);

        std::string closed_json;
        {
            std::lock_guard<std::mutex> guard(mutex_);

            // Through the clock seam (real wall clock in production), like the built-in bar schedule
            // that shares this bar (#1428).
            const auto now_ms = SystemNowMs();
            if (bar_.close_ms < now_ms)
            {
                if (bar_.count > 0)
                    closed_json = collector->OutgoingBarJson(bar_, path_);

                bar_.Init(now_ms);
            }

            accumulate(bar_);
        }

        if (!closed_json.empty())
            collector->EnqueueIfRunning(std::move(closed_json));

        return HSM_RESULT_OK;
    }

    hsm_result_t NativeSensor::AddRate(double value, hsm_sensor_status_t status, const char* comment)
    {
        if (type_ != HSM_SENSOR_TYPE_RATE)
            return HSM_RESULT_INVALID_ARGUMENT;

        // Silent skip on invalid value/status — neither the sum nor the sticky state change
        // (mirrors C# MonitoringRateSensor.AddValue: log-and-return).
        if (!std::isfinite(value) || !IsValidStatus(status))
            return HSM_RESULT_OK;

        std::lock_guard<std::mutex> guard(mutex_);

        rate_sum_ += value;
        rate_status_ = status;
        rate_comment_ = TrimComment(CopyString(comment));
        return HSM_RESULT_OK;
    }

    hsm_result_t NativeSensor::AddFunctionInt(int32_t value)
    {
        if (int_values_function_ == nullptr)
            return HSM_RESULT_INVALID_ARGUMENT;

        std::lock_guard<std::mutex> guard(mutex_);

        function_values_.push_back(value);

        while (function_values_.size() > static_cast<size_t>(function_max_cache_))
            function_values_.pop_front();

        return HSM_RESULT_OK;
    }

    hsm_result_t NativeSensor::EnqueueFileValue(
        const std::string& content,
        const std::string& name,
        const std::string& extension,
        hsm_sensor_status_t status,
        const char* comment)
    {
        const auto collector = collector_.lock();
        if (!collector)
            return HSM_RESULT_INVALID_STATE;

        const auto normalized_comment = TrimComment(CopyString(comment));

        // Instant gating: dropped unless the collector is running (values before Start are
        // lost). File payloads dispatch promptly — not gated by the package collect period. On a
        // session a file value travels in a `list` frame like every other value (#1660 step 2b),
        // unless, when it is about to be sent, it is larger than a quarter of that session's frame
        // limit and the file connection is there: then it is a large file value (ADR-0022 point 20,
        // #1887).
        collector->EnqueueFileValue(path_, content, name, extension, status, normalized_comment);
        return HSM_RESULT_OK;
    }

    hsm_result_t NativeSensor::AddFile(const char* utf8_content, hsm_sensor_status_t status, const char* comment)
    {
        if (type_ != HSM_SENSOR_TYPE_FILE)
            return HSM_RESULT_INVALID_ARGUMENT;

        // Mirrors C# FileSensorInstant.AddValue: null content and invalid status are silent no-ops.
        if (utf8_content == nullptr || !IsValidStatus(status))
            return HSM_RESULT_OK;

        // AddValue keeps the sensor's creation-time name/extension (it does not override them).
        return EnqueueFileValue(CopyString(utf8_content), file_name_, file_extension_, status, comment);
    }

    hsm_result_t NativeSensor::AddFileFromPath(const char* file_path, hsm_sensor_status_t status, const char* comment)
    {
        if (type_ != HSM_SENSOR_TYPE_FILE)
            return HSM_RESULT_INVALID_ARGUMENT;

        if (file_path == nullptr)
            return HSM_RESULT_INVALID_ARGUMENT;

        // Mirrors C# FileSensorInstant.SendFile, which returns false for an invalid status — so the
        // send fails (the C++ SendFile wrapper returns false), unlike hsm_sensor_add_file which
        // silently no-ops an invalid status.
        if (!IsValidStatus(status))
            return HSM_RESULT_INVALID_ARGUMENT;

        // Short-circuit BEFORE the disk read: a SendFile before Start (or after Stop) would read the
        // whole file only for the enqueue to drop it. Mirrors C# SendFile, which returns false on
        // !CanAcceptData before touching the file. Keeping `collector` alive also guards the read.
        const auto collector = collector_.lock();
        if (!collector || !collector->CanAcceptData())
            return HSM_RESULT_INVALID_STATE;

        // A specific result code (NOT_FOUND / LIMIT_EXCEEDED) is returned to the caller instead of
        // logging the reason, so a failed read is observable without the collector's logger.
        std::ifstream file(file_path, std::ios::binary | std::ios::ate);
        if (!file)
            return HSM_RESULT_NOT_FOUND;

        const std::streamoff size = file.tellg();
        if (size < 0)
            return HSM_RESULT_NOT_FOUND;

        if (static_cast<uint64_t>(size) > MaxFileSensorBytes)
            return HSM_RESULT_LIMIT_EXCEEDED;

        std::string content(static_cast<size_t>(size), '\0');
        file.seekg(0);
        // A short read (file truncated/shrunk between tellg() and read()) is reported as NOT_FOUND,
        // so the C ABI never surfaces an undocumented code for a transient read failure.
        if (size > 0 && !file.read(&content[0], static_cast<std::streamsize>(size)))
            return HSM_RESULT_NOT_FOUND;

        // SendFile overrides the sensor's creation-time name/extension with the file's own.
        std::string stem;
        std::string extension;
        SplitFileStemExtension(file_path, stem, extension);

        return EnqueueFileValue(content, stem, extension, status, comment);
    }

    void NativeSensor::ResetPeriodicBaseline()
    {
        if (!is_periodic_)
            return;

        std::lock_guard<std::mutex> guard(mutex_);

        // Immediate first post on (re)start; the rate baseline resets so the first sample of a
        // new run does not divide by the stopped gap (mirrors C# MonitoringRateSensor.InitAsync).
        next_post_ms_ = SteadyNowMs();
        rate_has_prev_ = false;
        ResetMetricRefreshBaseline(); // re-anchor the source's auxiliary sampling tick (#1426)

        if (HasBarSchedule())
        {
            const int64_t wall_ms = SystemNowMs();

            // An empty bar is re-anchored to the current window (managed builds it at construction;
            // an empty stale bar would only roll without a post at the first tick, so this is the
            // same observable state, and it keeps the window on the injectable clock).
            if (bar_.count == 0)
                bar_.Init(wall_ms);

            // Partial posts are aligned to wall-clock multiples of the post period, and the first one
            // is a full period away when Start lands exactly on a multiple (managed
            // BarTimeHelper.GetTimerDueTime).
            const int64_t post = metric_emit_period_ms_ > 0 ? metric_emit_period_ms_ : 15000;
            metric_next_post_ms_ = next_post_ms_ + (post - ((wall_ms % post) + post) % post);

            // The tick at Start only PRIMES a metric source: its value is discarded, so the first
            // sample lands one BarTickPeriod after Start as in managed (collect loop delay ==
            // BarTickPeriod) — a gauge (Free RAM, process memory, disk bars) gets no extra sample,
            // and a delta source (Total CPU) seeds its baseline exactly when managed does at Init.
            metric_prime_pending_ = is_metric_driven_;
        }

        PublishNextDueHintLocked();
    }

    bool NativeSensor::TryBuildPeriodicJson(std::string& out_json)
    {
        if (!is_periodic_)
            return false;

        // Outgoing-format selector: the collector chooses wire vs canonical (send_wire_). Reading
        // send_wire_ is lock-free; if the collector is gone (teardown race) fall back to canonical.
        const auto collector = collector_.lock();
        const auto build_value = [&](hsm_sensor_type_t t, const std::string& v, hsm_sensor_status_t s, const std::string& c) {
            return collector ? collector->OutgoingValueJson(path_, t, v, s, c)
                             : NativeCollector::BuildValueJson(path_, t, v, s, c);
        };

        // Metric-bound DoubleBar/IntBar default sensor: its own two-cadence schedule (#1428).
        if (HasBarSchedule())
            return TryBuildMetricBarJson(out_json, collector);

        // The source's auxiliary sampling tick (#1426) runs on its own cadence, which is typically
        // much shorter than the post cadence — so it must be served BEFORE the post-due gate below,
        // not inside the post branch.
        if (is_metric_driven_)
            RunMetricRefreshIfDue(collector);

        // The sensor lock covers only the due-check and the mutable-state snapshot. User
        // callbacks run OUTSIDE it: a callback that re-enters the same sensor (AddRate /
        // AddFunctionInt) must not deadlock on the non-recursive mutex, and arbitrary user
        // code must not block concurrent AddValue calls. The callback pointers and user_data
        // are immutable after construction, so reading them unlocked is safe.
        std::vector<int32_t> values_snapshot;

        {
            std::lock_guard<std::mutex> guard(mutex_);

            const auto now_ms = SteadyNowMs();
            if (now_ms < next_post_ms_)
                return false;

            // Catch up by whole periods: if the worker (or a virtual-clock jump) skipped past
            // several periods, advance to the next future boundary and emit once — a fixed
            // cadence from the start anchor, no backlog of posts (managed fixed-rate schedule).
            // The C ABI rejects a non-positive period at creation; the guard is defensive so a
            // zero/negative period can never spin this loop forever under the sensor lock.
            if (post_period_ms_ > 0)
            {
                do
                    next_post_ms_ += post_period_ms_;
                while (next_post_ms_ <= now_ms);
            }
            else
            {
                next_post_ms_ = now_ms + 1;
            }
            PublishNextDueHintLocked();

            if (type_ == HSM_SENSOR_TYPE_RATE)
            {
                // Divide by the measured elapsed time since the previous post; the first sample
                // falls back to the configured period (C# #1102-E2 contract). Elapsed is read
                // through the clock seam (ms granularity).
                double seconds = post_period_ms_ / 1000.0;
                if (rate_has_prev_)
                {
                    const double elapsed = (now_ms - rate_prev_ms_) / 1000.0;
                    if (elapsed > 0)
                        seconds = elapsed;
                }

                rate_prev_ms_ = now_ms;
                rate_has_prev_ = true;

                const double rate = seconds > 0 ? rate_sum_ / seconds : 0.0;
                rate_sum_ = 0.0;

                out_json = build_value(HSM_SENSOR_TYPE_RATE, DoubleJson(rate), rate_status_, rate_comment_);
                return true;
            }

            if (int_values_function_ != nullptr)
            {
                // Snapshot of the sliding window — the buffer itself is NOT drained.
                values_snapshot.assign(function_values_.begin(), function_values_.end());
            }
        }

        // Metric-source-driven default/value sensor (#1164): read the bound reader OUTSIDE the lock
        // (it may do PDH/WMI/network IO). The source + the metric/periodic state are touched only by the
        // scheduler thread after Start, so no lock is needed. Double/Int post one value per period (the
        // DoubleBar/IntBar sensors took the TryBuildMetricBarJson branch above). NO_VALUE skips this
        // tick; ERROR disposes + recreates the source (managed recreate-on-error) and is logged — and if
        // the factory declines to rebuild, the sensor stops driving rather than silently posting nothing
        // for the rest of the run.
        if (is_metric_driven_)
        {
            auto sample = MetricSource::FreshSample();
            std::string failure;
            const auto outcome = ReadMetricSource(sample, collector, failure);
            if (outcome != HSM_METRIC_READ_OK)
            {
                // A failed read on a VALUE sensor posts one Error-status value carrying the message,
                // exactly as managed BuildSensorValue does when GetValue throws (#1426). A merely
                // empty tick (NO_VALUE) still posts nothing.
                if (failure.empty())
                    return false;

                out_json = build_value(
                    type_, DefaultMetricValueJson(type_), HSM_SENSOR_STATUS_ERROR, TrimComment(failure));
                return true;
            }

            // The source's status and comment are host-supplied and get the same guards every other
            // ingress path applies: an out-of-range status would land outside the server's SensorStatus
            // enum on the wire, and an unbounded comment would break the 1024-char trim invariant.
            const auto raw_status = static_cast<hsm_sensor_status_t>(sample.status);
            const auto status = IsValidStatus(raw_status) ? raw_status : HSM_SENSOR_STATUS_OK;
            const std::string comment =
                TrimComment(sample.comment != nullptr ? std::string(sample.comment) : std::string{});

            if (type_ == HSM_SENSOR_TYPE_TIMESPAN)
            {
                // The seam carries whole milliseconds; the wire carries the .NET "c" format.
                out_json = build_value(
                    HSM_SENSOR_TYPE_TIMESPAN, "\"" + EscapeJson(TimeSpanCFormat(sample.timespan_ms * 10000)) + "\"",
                    status, comment);
            }
            else if (type_ == HSM_SENSOR_TYPE_INT)
            {
                out_json = build_value(
                    HSM_SENSOR_TYPE_INT, std::to_string(static_cast<long long>(std::llround(sample.double_value))),
                    status, comment);
            }
            else
            {
                out_json = build_value(HSM_SENSOR_TYPE_DOUBLE, DoubleJson(sample.double_value), status, comment);
            }
            return true;
        }

        if (int_function_ != nullptr)
        {
            const auto value = int_function_(function_user_data_);
            out_json = build_value(HSM_SENSOR_TYPE_INT, std::to_string(value), HSM_SENSOR_STATUS_OK, std::string{});
            return true;
        }

        if (int_values_function_ != nullptr)
        {
            const auto value = int_values_function_(
                values_snapshot.empty() ? nullptr : values_snapshot.data(),
                static_cast<int32_t>(values_snapshot.size()),
                function_user_data_);

            out_json = build_value(HSM_SENSOR_TYPE_INT, std::to_string(value), HSM_SENSOR_STATUS_OK, std::string{});
            return true;
        }

        return false;
    }

    // Scheduler thread only. Runs the source's auxiliary refresh tick when one is configured and due
    // — the native shape of a managed sensor's own sampling loop (FreeDiskSpacePredictionBase samples
    // free space every 10 min while posting every 5 min). Its outcome never produces a value; only a
    // reported failure is surfaced, deduplicated like any other (#1426).
    void NativeSensor::RunMetricRefreshIfDue(const std::shared_ptr<NativeCollector>& collector)
    {
        if (!metric_source_ || !metric_source_->HasRefresh())
            return;

        const auto now_ms = SteadyNowMs();
        if (now_ms < metric_refresh_next_ms_)
            return;

        const int64_t period = metric_source_->source.refresh_period_ms;
        do
            metric_refresh_next_ms_ += period;
        while (metric_refresh_next_ms_ <= now_ms);

        {
            std::lock_guard<std::mutex> guard(mutex_);
            PublishNextDueHintLocked();
        }

        auto sample = MetricSource::FreshSample();
        const auto outcome = metric_source_->Refresh(sample);
        if (outcome == HSM_METRIC_READ_SAMPLE_ERROR || outcome == HSM_METRIC_READ_ERROR)
        {
            if (collector)
                collector->ReportMetricSampleError(path_, sample.error != nullptr ? sample.error : "");
        }
    }

    // Scheduler thread only. Reads the bound source. SAMPLE_ERROR reports the failure and keeps the
    // source; ERROR disposes + recreates it (managed recreate-on-error, logged), and a declined
    // recreate parks the sensor (no longer periodic). `failure` receives the message a value sensor
    // should post with Error status, and stays empty for a silent NO_VALUE tick.
    hsm_metric_read_t NativeSensor::ReadMetricSource(
        hsm_metric_sample_t& sample, const std::shared_ptr<NativeCollector>& collector, std::string& failure)
    {
        failure.clear();

        const auto outcome = metric_source_ ? metric_source_->ReadInto(sample) : HSM_METRIC_READ_NO_VALUE;

        // A source declares which value field it filled, and the declaration is enforced. Trusting the
        // sensor's type instead would let a source that filled double_value on a TimeSpan sensor (the
        // easy mistake — FreshSample defaults the kind to DOUBLE) publish 00:00:00 from an untouched
        // timespan_ms: a WRONG value with an OK status, which is worse than the read failure this seam
        // exists to surface. A mismatch is reported like any other failed read and posts no sample.
        if (outcome == HSM_METRIC_READ_OK)
        {
            const auto expected_kind =
                type_ == HSM_SENSOR_TYPE_TIMESPAN ? HSM_METRIC_VALUE_TIMESPAN_MS : HSM_METRIC_VALUE_DOUBLE;
            if (sample.kind != expected_kind)
            {
                if (collector)
                    failure = collector->ReportMetricSampleError(path_, "the metric source filled the wrong value field");
                return HSM_METRIC_READ_SAMPLE_ERROR;
            }
        }

        const std::string detail = sample.error != nullptr ? std::string(sample.error) : std::string();

        if (outcome == HSM_METRIC_READ_SAMPLE_ERROR)
        {
            // The source is intact (an unreadable /proc file, a failing statvfs): report and keep it,
            // so a stateful reader does not lose its baseline to a transient failure.
            if (collector)
                failure = collector->ReportMetricSampleError(path_, detail);
            return outcome;
        }

        if (outcome != HSM_METRIC_READ_ERROR)
            return outcome;

        metric_source_.reset();
        if (collector)
            metric_source_ = collector->CreateMetricSource(path_);

        if (collector)
            failure = NativeCollector::MetricFailureReason(detail);

        if (collector && metric_source_)
        {
            collector->LogMetricSourceError(path_, /*recreated=*/true, detail);
            ResetMetricRefreshBaseline();
        }
        else
        {
            // The factory declined to rebuild (or the collector is gone): stop driving this sensor
            // so it can't loop on NO_VALUE forever, and make the stall loud. A metric bar keeps its
            // accumulated samples; the Stop path flushes them.
            if (collector)
                collector->LogMetricSourceError(path_, /*recreated=*/false, detail);
            std::lock_guard<std::mutex> guard(mutex_);
            is_metric_driven_ = false;
            is_periodic_ = false;
            next_post_hint_.store((std::numeric_limits<int64_t>::max)());
        }
        return outcome;
    }

    // Built-in DoubleBar/IntBar sensor (#1428) — metric-bound or push-fed — a transcription of managed
    // BarMonitoringSensorBase + CollectableBarMonitoringSensorBase / PublicBarMonitoringSensor:
    //  - sample tick (BarTickPeriod, post_period_ms_ here; first tick immediately on Start): if the
    //    bar's CloseTime has passed, publish the closed bar and open a fresh one aligned to
    //    floor(now / BarPeriod) (CheckCurrentBar + BuildNewBar), THEN read the source and add the
    //    sample (GetBarData -> AddValue). The roll happens even when the read yields nothing.
    //  - partial post (PostDataPeriod, metric_emit_period_ms_; aligned to wall-clock multiples of it):
    //    publish a snapshot of the in-progress bar — same OpenTime/CloseTime every post of the window,
    //    Count/Min/Max/Mean/Last growing. An empty bar posts nothing (GetValue returns null).
    //  - Stop flushes the non-empty bar once more (TryFlushBarJson), then re-opens it.
    // The server overwrites same-OpenTime partials and persists a bar only when a new OpenTime
    // arrives, so this stores one bar per BarPeriod instead of one per post.
    bool NativeSensor::TryBuildMetricBarJson(std::string& out_json, const std::shared_ptr<NativeCollector>& collector)
    {
        bool sample_due = false;
        bool post_due = false;
        std::string closed_json;

        // BEFORE the due gate, exactly as the value path serves it before its own gate. The refresh
        // cadence is independent of both bar cadences, so a refresh that came due while neither the
        // sample tick nor the partial post is due must still run — otherwise the early return below
        // would leave metric_refresh_next_ms_ in the past, and the scheduler, whose hint folds it in,
        // would take its no-wait branch and spin until the next bar tick.
        RunMetricRefreshIfDue(collector);

        {
            std::lock_guard<std::mutex> guard(mutex_);

            const auto now_ms = SteadyNowMs();
            sample_due = now_ms >= next_post_ms_;
            post_due = now_ms >= metric_next_post_ms_;
            if (!sample_due && !post_due)
                return false;

            // Fixed-rate cadences from their anchors; a skipped stretch (slow worker, virtual-clock
            // jump) fires once and resumes on the grid — no backlog (managed fixed-rate schedule).
            // Both periods are positive (BindMetricSource / ResetPeriodicBaseline fall back to the
            // defaults), the guards only keep a corrupt value from spinning under the sensor lock.
            if (sample_due)
            {
                const int64_t tick = post_period_ms_ > 0 ? post_period_ms_ : kMetricBarSampleMs;
                do
                    next_post_ms_ += tick;
                while (next_post_ms_ <= now_ms);
            }

            if (post_due)
            {
                const int64_t post = metric_emit_period_ms_ > 0 ? metric_emit_period_ms_ : 15000;
                do
                    metric_next_post_ms_ += post;
                while (metric_next_post_ms_ <= now_ms);
            }

            PublishNextDueHintLocked();
        }

        // The roll and its publish share publish_mutex_ with the partial post and with roll-on-add,
        // so a closed bar is always enqueued before any partial of the next window.
        if (sample_due)
        {
            std::lock_guard<std::mutex> publish_guard(publish_mutex_);
            {
                std::lock_guard<std::mutex> guard(mutex_);

                const int64_t wall_ms = SystemNowMs();
                // Runs on the collector's own scheduler thread, so the collector is alive; the guard
                // only keeps a teardown race from rolling a bar nobody can publish.
                if (collector && bar_.close_ms < wall_ms)
                {
                    if (bar_.count > 0)
                        closed_json = collector->OutgoingBarJson(bar_, path_);

                    bar_.Init(wall_ms);
                }
            }

            // Publish outside the sensor lock (the collector takes sensor locks while holding its own).
            if (!closed_json.empty())
                collector->EnqueueIfRunning(std::move(closed_json));
        }

        // A push-fed built-in bar (queue diagnostics, network speed) only rolls on the tick; its values
        // arrive through AddBar* (managed PublicBarMonitoringSensor: CollectBar == CheckCurrentBar).
        if (sample_due && metric_source_)
        {
            auto sample = MetricSource::FreshSample();
            std::string failure;
            const bool prime = metric_prime_pending_;
            metric_prime_pending_ = false;
            // A bar sensor does NOT post an error value: managed CollectableBarMonitoringSensorBase
            // just skips the sample when GetBarData yields nothing, and a read failure only reaches
            // the error channel (which ReadMetricSource already did).
            if (ReadMetricSource(sample, collector, failure) == HSM_METRIC_READ_OK && !prime)
            {
                std::lock_guard<std::mutex> guard(mutex_);
                bar_.AddValue(sample.double_value);
            }
        }

        if (!post_due || !collector)
            return false;

        // Snapshot + enqueue under publish_mutex_, the same lock AccumulateBar's roll takes: the two
        // publishes of one bar are totally ordered in BOTH directions, so neither a newer partial can
        // overtake an older closed bar nor the reverse (managed serializes them through
        // _sendValueInProgress). The lock is released by its guard on every path, including a throw.
        std::string partial_json;
        {
            std::lock_guard<std::mutex> publish_guard(publish_mutex_);
            {
                std::lock_guard<std::mutex> guard(mutex_);
                if (bar_.count <= 0)
                    return false;

                partial_json = collector->OutgoingBarJson(bar_, path_);
            }

            collector->EnqueueIfRunning(std::move(partial_json));
        }

        (void)out_json; // published above, not through the caller
        return false;
    }

    bool NativeSensor::IsPeriodic() const
    {
        return is_periodic_;
    }

    // Distinguishes the periodic sub-kind for duplicate-path detection: rate (both null),
    // no-params function, and values-function all share Type-level identity otherwise (the two
    // function flavors are both Type == INT). Only the callback SHAPE participates — a duplicate
    // create with the same shape but a different callback/user_data still dedupes to the
    // existing sensor, matching the handle-dedup semantics of the other sensor families.
    bool NativeSensor::MatchesPeriodicShape(hsm_int_function_t int_function, hsm_int_values_function_t int_values_function) const
    {
        return (int_function_ != nullptr) == (int_function != nullptr) &&
               (int_values_function_ != nullptr) == (int_values_function != nullptr);
    }

    bool NativeSensor::TryFlushBarJson(std::string& out_json)
    {
        if (!is_bar_)
            return false;

        std::lock_guard<std::mutex> guard(mutex_);

        if (bar_.count <= 0)
            return false;

        const auto collector = collector_.lock();
        out_json = collector ? collector->OutgoingBarJson(bar_, path_) : MonitoringBarJson(bar_, path_);

        // Roll after a successful flush so a stop -> restart -> stop cycle never resends the bar.
        // Through the clock seam: a metric-driven bar's window is anchored on it too (#1428).
        bar_.Init(SystemNowMs());
        return true;
    }

    bool NativeSensor::TryGetLastValueSnapshot(SensorSnapshot& snapshot) const
    {
        if (!is_last_value_)
            return false;

        std::lock_guard<std::mutex> guard(mutex_);
        snapshot.path = path_;
        snapshot.type = type_;
        snapshot.value_json = last_value_json_;
        snapshot.status = last_status_;
        snapshot.comment = last_comment_;
        return true;
    }

    hsm_sensor_type_t NativeSensor::Type() const
    {
        return type_;
    }

    bool NativeSensor::IsLastValue() const
    {
        return is_last_value_;
    }
} // namespace

struct hsm_collector_t
{
    std::shared_ptr<NativeCollector> impl;
};

struct hsm_sensor_t
{
    std::shared_ptr<NativeSensor> impl;
};

static hsm_result_t CreateSensor(
    hsm_collector_t* collector,
    const char* path,
    hsm_sensor_type_t type,
    bool is_last_value,
    const std::string& default_value_json,
    hsm_sensor_t** out_sensor,
    const RegistrationOptions& registration = InstantRegistrationDefaults());

int32_t hsm_collector_version(void)
{
    return HSM_COLLECTOR_VERSION;
}

hsm_result_t hsm_collector_create(const hsm_collector_options_t* options, hsm_collector_t** out_collector)
{
    if (out_collector != nullptr)
        *out_collector = nullptr;

    if (options == nullptr || out_collector == nullptr)
        return HSM_RESULT_INVALID_ARGUMENT;

    if (options->access_key == nullptr || IsBlank(CopyString(options->access_key)))
        return HSM_RESULT_INVALID_ARGUMENT;

    if (options->server_address == nullptr || IsBlank(CopyString(options->server_address)))
        return HSM_RESULT_INVALID_ARGUMENT;

    if (options->port <= 0 || options->port > 65535)
        return HSM_RESULT_INVALID_ARGUMENT;

    // 0 means "managed default" for every numeric field (the dedup window's 0 means
    // log-immediately); a negative value is always invalid.
    if (options->max_queue_size < 0 || options->max_values_in_package < 0 || options->package_collect_period_ms < 0 || options->request_timeout_ms < 0 || options->max_sensors < 0 || options->exception_deduplicator_window_ms < 0 || options->max_deduplicated_messages < 0)
        return HSM_RESULT_INVALID_ARGUMENT;

    try
    {
        *out_collector = new hsm_collector_t{ std::make_shared<NativeCollector>(*options) };
        return HSM_RESULT_OK;
    }
    catch (const std::exception&)
    {
        if (out_collector != nullptr)
            *out_collector = nullptr;

        return HSM_RESULT_INTERNAL_ERROR;
    }
}

void hsm_collector_destroy(hsm_collector_t* collector)
{
    if (collector == nullptr)
        return;

    // Join every worker thread BEFORE dropping the last strong reference. The collector is owned by a
    // single shared_ptr (this handle's `impl`); sensors hold a weak_ptr and transiently lock a strong
    // ref on the scheduler/dispatch threads (collector_.lock() in the periodic tick, bar flush, file
    // send, ...). If the ref count reached zero on one of those workers — e.g. this call races the
    // scheduler mid-tick, which is holding a locked ref — then ~NativeCollector would run ON that
    // worker thread, whose StopScheduler() would self-join and free the ScheduledTask out from under
    // the still-unwinding Loop() (heap-use-after-free reading `stop_`). Dispose() joins all threads
    // while `impl` still holds a strong ref, so afterwards no worker is an owner and destruction always
    // runs on this (the caller's) thread. Idempotent: a no-op if the collector is already Disposed.
    if (collector->impl)
        collector->impl->Dispose();

    delete collector;
}

hsm_result_t hsm_collector_start(hsm_collector_t* collector)
{
    if (collector == nullptr)
        return HSM_RESULT_INVALID_ARGUMENT;

    return collector->impl->Start();
}

hsm_result_t hsm_collector_stop(hsm_collector_t* collector)
{
    if (collector == nullptr)
        return HSM_RESULT_INVALID_ARGUMENT;

    return collector->impl->Stop();
}

hsm_collector_status_t hsm_collector_status(const hsm_collector_t* collector)
{
    if (collector == nullptr)
        return HSM_COLLECTOR_STATUS_DISPOSED;

    return collector->impl->Status();
}

void hsm_collector_dispose(hsm_collector_t* collector)
{
    if (collector == nullptr)
        return;

    collector->impl->Dispose();
}

hsm_result_t hsm_collector_test_connection(hsm_collector_t* collector)
{
    if (collector == nullptr)
        return HSM_RESULT_INVALID_ARGUMENT;

    return collector->impl->TestConnection();
}

hsm_result_t hsm_collector_add_lifecycle_listener(
    hsm_collector_t* collector,
    hsm_lifecycle_callback_t callback,
    void* user_data)
{
    if (collector == nullptr)
        return HSM_RESULT_INVALID_ARGUMENT;

    return collector->impl->AddLifecycleListener(callback, user_data);
}

hsm_result_t hsm_collector_set_logger(hsm_collector_t* collector, hsm_log_callback_t callback, void* user_data)
{
    if (collector == nullptr)
        return HSM_RESULT_INVALID_ARGUMENT;

    collector->impl->SetLogger(callback, user_data);
    return HSM_RESULT_OK;
}

hsm_result_t hsm_collector_enable_file_logging(hsm_collector_t* collector, const char* directory, hsm_log_level_t min_level)
{
    if (collector == nullptr || directory == nullptr)
        return HSM_RESULT_INVALID_ARGUMENT;

    collector->impl->EnableFileLogging(directory, min_level);
    return HSM_RESULT_OK;
}

// Test-only seam — deliberately NOT declared in the public header. The native unit tests
// forward-declare these to drive the scheduler's clock without real-time sleeps (the
// injectable clock seam, issue #1095 §13). Install before Start; advance while running.
extern "C" void hsm_collector_test_install_manual_clock(hsm_collector_t* collector, int64_t base_ms)
{
    if (collector != nullptr)
        collector->impl->TestInstallManualClock(base_ms);
}

extern "C" void hsm_collector_test_advance_clock_ms(hsm_collector_t* collector, int64_t delta_ms)
{
    if (collector != nullptr)
        collector->impl->TestAdvanceClock(delta_ms);
}

// Test-only (#1480): sends currently parked in the injected transport hang, and retries the queue has
// dropped at capacity since creation. Not in the public header, like the clock seams above.
extern "C" int32_t hsm_collector_test_hung_send_count(hsm_collector_t* collector)
{
    return collector != nullptr ? collector->impl->TestHungSendCount() : 0;
}

extern "C" int64_t hsm_collector_test_requeue_dropped_total(hsm_collector_t* collector)
{
    return collector != nullptr ? collector->impl->TestRequeueDroppedTotal() : 0;
}

// Test-only (#1751), for the conformance scenarios of the stop drain; not in the public header.
// What the injected sender does with every send from now on: 0 accepts it, 1 fails it at once,
// 2 holds it until the stop path cancels it. Any other value is ignored.
extern "C" void hsm_collector_test_set_send_mode(hsm_collector_t* collector, int32_t mode)
{
    if (collector != nullptr && mode >= 0 && mode <= 2)
        collector->impl->TestSetSendMode(static_cast<NativeCollector::TestSendMode>(mode));
}

// The injected hang that ends with the cancellation of a send parked in it.
extern "C" void hsm_collector_test_set_send_hang_until_cancelled(hsm_collector_t* collector)
{
    if (collector != nullptr)
        collector->impl->TestSetSendHangUntilCancelled();
}

// Sends the dispatcher has started since the collector was created, whatever became of them.
extern "C" int64_t hsm_collector_test_send_attempt_count(hsm_collector_t* collector)
{
    return collector != nullptr ? collector->impl->TestSendAttemptCount() : 0;
}

extern "C" void hsm_collector_test_log_error(hsm_collector_t* collector, const char* message)
{
    if (collector != nullptr && message != nullptr)
        collector->impl->TestLogError(message);
}

// Test-only (#1752): the period the TCP connection failure rate sensor will sample with, 0 when it
// is not enabled. Not in the public header, like the seams above.
extern "C" int32_t hsm_collector_test_tcp_failure_rate_period_ms(hsm_collector_t* collector)
{
    return collector != nullptr ? collector->impl->TestTcpFailureRatePeriodMs() : 0;
}

// Public live transport (#1165): switch the collector from the in-memory recording sender to a real
// libcurl POST to the server (wire-format values + registration POST to /commands at Start). Install
// before Start. Returns HSM_RESULT_INVALID_STATE when the library was built without HSM_COLLECTOR_HTTP
// (no transport compiled in).
extern "C" hsm_result_t hsm_collector_use_http_transport(hsm_collector_t* collector)
{
    if (collector == nullptr || collector->impl == nullptr)
        return HSM_RESULT_INVALID_ARGUMENT;
#if defined(HSM_COLLECTOR_HTTP)
    // Must be installed before Start: the worker thread reads sender_/send_wire_ lock-free, so
    // swapping the transport on a running collector would be a data race. Reject unless stopped.
    if (collector->impl->Status() != HSM_COLLECTOR_STATUS_STOPPED)
        return HSM_RESULT_INVALID_STATE;
    collector->impl->UseHttpTransport();
    return HSM_RESULT_OK;
#else
    return HSM_RESULT_INVALID_STATE;
#endif
}

// Make the collector session the transport (#1668): one WebSocket to the server instead of the
// HTTP routes. Same contract as hsm_collector_use_http_transport: before Start, and
// HSM_RESULT_INVALID_STATE when the library was built without HSM_COLLECTOR_HTTP. Whether a
// session can actually be opened (the server has sessions, this libcurl has WebSocket) is found
// out at Start and reported through the log; the collector never switches to HTTP by itself.
extern "C" hsm_result_t hsm_collector_use_session_transport(hsm_collector_t* collector)
{
    if (collector == nullptr || collector->impl == nullptr)
        return HSM_RESULT_INVALID_ARGUMENT;
#if defined(HSM_COLLECTOR_HTTP)
    if (collector->impl->Status() != HSM_COLLECTOR_STATUS_STOPPED)
        return HSM_RESULT_INVALID_STATE;
    collector->impl->UseSessionTransport();
    return HSM_RESULT_OK;
#else
    return HSM_RESULT_INVALID_STATE;
#endif
}

// Install the ready-made Windows PDH / Win32 metric-source factory (#1164) so the value-typed
// default sensors (Total CPU, Free RAM, disk gauges, free disk, process counters, TCP connections)
// produce live values at Start. Call before Start. Returns HSM_RESULT_INVALID_STATE off Windows.
extern "C" hsm_result_t hsm_collector_install_windows_metric_sources(hsm_collector_t* collector)
{
    if (collector == nullptr || collector->impl == nullptr)
        return HSM_RESULT_INVALID_ARGUMENT;
#if defined(_WIN32)
    // Install before Start: the factory binds sources during Start. Reject on a running collector so
    // the install can't no-op silently against already-bound sensors.
    if (collector->impl->Status() != HSM_COLLECTOR_STATUS_STOPPED)
        return HSM_RESULT_INVALID_STATE;
    collector->impl->SetMetricSourceFactoryEx(&hsm::platform::WindowsMetricSourceFactory, nullptr);
    return HSM_RESULT_OK;
#else
    return HSM_RESULT_INVALID_STATE;
#endif
}

// Install the ready-made Linux /proc + statvfs metric-source factory (#1414) so the Unix catalog's
// value-typed default sensors (Total CPU, Free RAM, free disk space, process CPU / memory / thread
// count) produce live values at Start. Symmetric to the Windows entry point above: call before
// Start, and it returns HSM_RESULT_INVALID_STATE off Linux.
extern "C" hsm_result_t hsm_collector_install_linux_metric_sources(hsm_collector_t* collector)
{
    if (collector == nullptr || collector->impl == nullptr)
        return HSM_RESULT_INVALID_ARGUMENT;
#if defined(__linux__)
    // Install before Start: the factory binds sources during Start. Reject on a running collector so
    // the install can't no-op silently against already-bound sensors.
    if (collector->impl->Status() != HSM_COLLECTOR_STATUS_STOPPED)
        return HSM_RESULT_INVALID_STATE;
    collector->impl->SetMetricSourceFactoryEx(&hsm::platform::LinuxMetricSourceFactory, nullptr);
    return HSM_RESULT_OK;
#else
    return HSM_RESULT_INVALID_STATE;
#endif
}

#if defined(HSM_COLLECTOR_HTTP)
// Test seam (#1097): the native unit tests exercise the real queue -> worker -> POST path against
// the in-proc capture server. Now an alias of the public hsm_collector_use_http_transport.
extern "C" void hsm_collector_test_install_http_sender(hsm_collector_t* collector)
{
    if (collector != nullptr && collector->impl != nullptr)
        collector->impl->UseHttpTransport();
}
#endif

// Test-only seam (#1096): exercise the real-wire serializers directly from the native unit
// tests without a live collector. Return into a thread-local buffer (valid until the next call
// on the same thread). Not in the public header.
extern "C" const char* hsm_collector_test_iso_from_unix_ms(int64_t unix_ms)
{
    static thread_local std::string buffer;
    buffer = IsoUtcFromUnixMs(unix_ms);
    return buffer.c_str();
}

extern "C" const char* hsm_collector_test_timespan_c_format(int64_t ticks)
{
    static thread_local std::string buffer;
    buffer = TimeSpanCFormat(ticks);
    return buffer.c_str();
}

extern "C" const char* hsm_collector_test_wire_value_json(
    int32_t type,
    const char* value_json,
    const char* comment,
    int comment_is_null,
    int32_t status,
    int64_t time_ms,
    const char* path)
{
    static thread_local std::string buffer;
    buffer = BuildWireValueJson(
        static_cast<hsm_sensor_type_t>(type),
        value_json != nullptr ? value_json : "",
        comment != nullptr ? comment : "",
        comment_is_null != 0,
        static_cast<hsm_sensor_status_t>(status),
        time_ms,
        path != nullptr ? path : "");
    return buffer.c_str();
}

extern "C" const char* hsm_collector_test_wire_bar_json(
    int is_int,
    double min,
    double max,
    double total_sum,
    double first,
    double last,
    int32_t count,
    int precision,
    double welford_m2,
    int stddev_unknown,
    int64_t open_ms,
    int64_t close_ms,
    int64_t time_ms,
    const char* path)
{
    static thread_local std::string buffer;
    MonitoringBar bar;
    bar.is_int = is_int != 0;
    bar.precision = precision;
    bar.open_ms = open_ms;
    bar.close_ms = close_ms;
    bar.total_sum = total_sum;
    bar.min = min;
    bar.max = max;
    bar.first = first;
    bar.last = last;
    bar.count = count;
    bar.welford_m2 = welford_m2;
    bar.stddev_unknown = stddev_unknown != 0;
    buffer = BuildWireBarJson(bar, time_ms, path != nullptr ? path : "");
    return buffer.c_str();
}

extern "C" const char* hsm_collector_test_wire_file_json(
    const char* extension,
    const char* name,
    const char* content,
    const char* comment,
    int comment_is_null,
    int32_t status,
    int64_t time_ms,
    const char* path)
{
    static thread_local std::string buffer;
    buffer = BuildWireFileJson(
        extension != nullptr ? extension : "",
        name != nullptr ? name : "",
        content != nullptr ? content : "",
        comment != nullptr ? comment : "",
        comment_is_null != 0,
        static_cast<hsm_sensor_status_t>(status),
        time_ms,
        path != nullptr ? path : "");
    return buffer.c_str();
}

extern "C" const char* hsm_collector_test_wire_registration_json(
    int32_t type,
    int64_t ttl_ms,
    int32_t unit,
    int has_description,
    const char* description,
    int has_enum,
    int32_t enum_key,
    const char* enum_value,
    const char* enum_description,
    int32_t enum_color,
    const char* path)
{
    static thread_local std::string buffer;
    RegistrationOptions options;
    options.ttl_ms = ttl_ms;
    options.unit = unit;
    options.has_description = has_description != 0;
    options.description = description != nullptr ? description : "";
    if (has_enum != 0)
    {
        options.has_enum_options = true;
        options.enum_options.push_back(EnumOptionData{
            enum_key,
            enum_value != nullptr ? enum_value : "",
            enum_color,
            enum_description != nullptr ? enum_description : "" });
    }
    buffer = BuildWireRegistrationJson(path != nullptr ? path : "", static_cast<hsm_sensor_type_t>(type), options);
    return buffer.c_str();
}

#if defined(HSM_COLLECTOR_HTTP)
// The retry pauses of the log folder report (#2118): the first and the longest. Set before the report.
extern "C" void hsm_collector_test_set_log_folder_retry(hsm_collector_t* collector, int64_t first_ms, int64_t max_ms)
{
    collector->impl->SetLogFolderRetryForTests(first_ms, max_ms);
}

// No attempt of the log folder report until the stop drain. Set before Start.
extern "C" void hsm_collector_test_hold_log_folder_report(hsm_collector_t* collector)
{
    collector->impl->HoldLogFolderReportForTests();
}

extern "C" int64_t hsm_collector_test_log_folder_retry_delay_ms(hsm_collector_t* collector, int failures)
{
    return collector->impl->LogFolderRetryDelayMs(failures);
}
#endif

// The LogFolderRequest wire of a collector with this computer name (NULL or "" = none) and module (#2118 part 4).
extern "C" const char* hsm_collector_test_wire_log_folder_json(const char* computer_name, const char* module, const char* folder)
{
    static thread_local std::string buffer;
    buffer = BuildWireLogFolderJson(computer_name != nullptr ? computer_name : "", module != nullptr ? module : "", folder != nullptr ? folder : "", {});
    return buffer.c_str();
}

// The same with declared kinds (#2118 part 5b): NULL name or mask as "", NULL start pattern or VRL as none.
extern "C" const char* hsm_collector_test_wire_log_folder_kinds_json(
    const char* computer_name, const char* module, const char* folder, const hsm_log_kind_t* kinds, size_t kind_count)
{
    static thread_local std::string buffer;
    std::vector<LogKindDeclaration> declared;
    for (size_t i = 0; kinds != nullptr && i < kind_count; ++i)
    {
        LogKindDeclaration kind;
        kind.name = kinds[i].name != nullptr ? kinds[i].name : "";
        kind.mask = kinds[i].mask != nullptr ? kinds[i].mask : "";
        if (kinds[i].start_pattern != nullptr)
            kind.start_pattern = std::string(kinds[i].start_pattern);
        if (kinds[i].vrl != nullptr)
            kind.vrl = std::string(kinds[i].vrl);
        declared.push_back(std::move(kind));
    }
    buffer = BuildWireLogFolderJson(computer_name != nullptr ? computer_name : "", module != nullptr ? module : "", folder != nullptr ? folder : "", declared);
    return buffer.c_str();
}

// Wire registration JSON for a default-sensor id at its PROTOTYPE path (no collector prefix), so a
// golden test can compare it against the managed prototype's `Get(null)` -> ToApi -> HttpRequest
// bytes. process_name/disk_letter substitute the volatile path segments (NULL => "process"/"C").
extern "C" const char* hsm_collector_test_default_sensor_wire_json(
    int32_t id,
    const char* process_name,
    const char* disk_letter)
{
    static thread_local std::string buffer;
    const DefaultSensorDef* def = FindDefaultSensorDef(static_cast<hsm_default_sensor_t>(id));
    if (def == nullptr)
    {
        buffer = "null";
        return buffer.c_str();
    }

    const std::string name = ResolveDefaultSensorName(*def, disk_letter);
    const std::string category = ResolveDefaultCategory(*def, process_name);
    const RegistrationOptions registration = BuildDefaultRegistration(*def, name);
    const std::string prototype_path = JoinPathParts({ def->is_computer ? ".computer" : ".module", category, name });
    buffer = BuildWireRegistrationJson(prototype_path, def->type, registration);
    return buffer.c_str();
}

hsm_result_t hsm_collector_create_int_sensor(
    hsm_collector_t* collector,
    const char* path,
    hsm_sensor_t** out_sensor)
{
    return CreateSensor(collector, path, HSM_SENSOR_TYPE_INT, false, std::string{}, out_sensor);
}

hsm_result_t hsm_collector_create_bool_sensor(
    hsm_collector_t* collector,
    const char* path,
    hsm_sensor_t** out_sensor)
{
    return CreateSensor(collector, path, HSM_SENSOR_TYPE_BOOLEAN, false, std::string{}, out_sensor);
}

hsm_result_t hsm_collector_create_double_sensor(
    hsm_collector_t* collector,
    const char* path,
    hsm_sensor_t** out_sensor)
{
    return CreateSensor(collector, path, HSM_SENSOR_TYPE_DOUBLE, false, std::string{}, out_sensor);
}

// A custom Double sensor whose value is produced by the installed metric-source factory each
// post_period_ms (#1164 value-source plugin): at Start the factory is asked for a reader for this
// path; if it binds, the sensor posts the read value periodically (instead of the app calling
// AddValue). The crypto-quote plugin is the canonical use. post_period_ms must be > 0.
hsm_result_t hsm_collector_create_metric_double_sensor(
    hsm_collector_t* collector,
    const char* path,
    int64_t post_period_ms,
    hsm_sensor_t** out_sensor)
{
    if (post_period_ms <= 0)
        return HSM_RESULT_INVALID_ARGUMENT;

    const auto result = CreateSensor(collector, path, HSM_SENSOR_TYPE_DOUBLE, false, std::string{}, out_sensor);
    if (result == HSM_RESULT_OK && out_sensor != nullptr && *out_sensor != nullptr)
        (*out_sensor)->impl->MarkMetricCandidate(post_period_ms);
    return result;
}

hsm_result_t hsm_collector_create_string_sensor(
    hsm_collector_t* collector,
    const char* path,
    hsm_sensor_t** out_sensor)
{
    return CreateSensor(collector, path, HSM_SENSOR_TYPE_STRING, false, std::string{}, out_sensor);
}

hsm_result_t hsm_collector_create_enum_sensor(
    hsm_collector_t* collector,
    const char* path,
    hsm_sensor_t** out_sensor)
{
    return CreateSensor(collector, path, HSM_SENSOR_TYPE_ENUM, false, std::string{}, out_sensor, EnumRegistrationDefaults());
}

hsm_result_t hsm_collector_create_timespan_sensor(
    hsm_collector_t* collector,
    const char* path,
    hsm_sensor_t** out_sensor)
{
    return CreateSensor(collector, path, HSM_SENSOR_TYPE_TIMESPAN, false, std::string{}, out_sensor);
}

hsm_result_t hsm_collector_create_version_sensor(
    hsm_collector_t* collector,
    const char* path,
    hsm_sensor_t** out_sensor)
{
    return CreateSensor(collector, path, HSM_SENSOR_TYPE_VERSION, false, std::string{}, out_sensor);
}

hsm_result_t hsm_collector_create_last_value_int_sensor(
    hsm_collector_t* collector,
    const char* path,
    int32_t default_value,
    hsm_sensor_t** out_sensor)
{
    return CreateSensor(collector, path, HSM_SENSOR_TYPE_INT, true, std::to_string(default_value), out_sensor);
}

hsm_result_t hsm_collector_create_last_value_bool_sensor(
    hsm_collector_t* collector,
    const char* path,
    bool default_value,
    hsm_sensor_t** out_sensor)
{
    return CreateSensor(collector, path, HSM_SENSOR_TYPE_BOOLEAN, true, default_value ? "true" : "false", out_sensor);
}

hsm_result_t hsm_collector_create_last_value_double_sensor(
    hsm_collector_t* collector,
    const char* path,
    double default_value,
    hsm_sensor_t** out_sensor)
{
    if (!std::isfinite(default_value))
    {
        if (out_sensor != nullptr)
            *out_sensor = nullptr;

        return HSM_RESULT_INVALID_ARGUMENT;
    }

    return CreateSensor(collector, path, HSM_SENSOR_TYPE_DOUBLE, true, DoubleJson(default_value), out_sensor);
}

hsm_result_t hsm_collector_create_last_value_string_sensor(
    hsm_collector_t* collector,
    const char* path,
    const char* default_value,
    hsm_sensor_t** out_sensor)
{
    if (default_value == nullptr)
    {
        if (out_sensor != nullptr)
            *out_sensor = nullptr;

        return HSM_RESULT_INVALID_ARGUMENT;
    }

    return CreateSensor(
        collector,
        path,
        HSM_SENSOR_TYPE_STRING,
        true,
        "\"" + EscapeJson(CopyString(default_value)) + "\"",
        out_sensor);
}

static hsm_result_t CreateSensor(
    hsm_collector_t* collector,
    const char* path,
    hsm_sensor_type_t type,
    bool is_last_value,
    const std::string& default_value_json,
    hsm_sensor_t** out_sensor,
    const RegistrationOptions& registration)
{
    if (out_sensor != nullptr)
        *out_sensor = nullptr;

    if (collector == nullptr || out_sensor == nullptr)
        return HSM_RESULT_INVALID_ARGUMENT;

    std::shared_ptr<NativeSensor> sensor;
    const auto result = collector->impl->CreateSensor(path, type, is_last_value, default_value_json, sensor, registration);
    if (result != HSM_RESULT_OK)
        return result;

    *out_sensor = new hsm_sensor_t{ std::move(sensor) };
    return HSM_RESULT_OK;
}

hsm_result_t hsm_collector_create_int_sensor_with_options(
    hsm_collector_t* collector,
    const char* path,
    int64_t ttl_ms,
    int32_t unit,
    const char* description,
    hsm_sensor_t** out_sensor)
{
    auto registration = InstantRegistrationDefaults();
    registration.ttl_ms = ttl_ms;
    registration.unit = unit;
    registration.description = CopyString(description);

    return CreateSensor(collector, path, HSM_SENSOR_TYPE_INT, false, std::string{}, out_sensor, registration);
}

hsm_sensor_options_t hsm_sensor_options_default(void)
{
    hsm_sensor_options_t options{};
    options.ttl_ms = 0;
    options.unit = -1;
    options.description = nullptr;
    options.keep_history_ms = 0;
    options.self_destroy_ms = 0;
    options.display_unit = -1;
    options.statistics = -1;
    options.is_singleton = -1;
    options.aggregate_data = -1;
    options.enable_grafana = -1;
    options.is_computer_sensor = false;
    options.sensor_location = 0;
    options.default_alert_options = 0;
    return options;
}

// Copies the full SensorOptions surface onto a registration that already carries its kind's
// defaults (InstantRegistrationDefaults / EnumRegistrationDefaults). Shared by the generic instant
// create and the enum create, so the two cannot drift in how a sentinel maps to "null".
static void ApplySensorOptions(RegistrationOptions& registration, const hsm_sensor_options_t& options)
{
    registration.ttl_ms = options.ttl_ms;
    registration.unit = options.unit;
    registration.description = CopyString(options.description);

    if (options.keep_history_ms > 0)
    {
        registration.has_keep_history = true;
        registration.keep_history_ms = options.keep_history_ms;
    }
    if (options.self_destroy_ms > 0)
    {
        registration.has_self_destroy = true;
        registration.self_destroy_ms = options.self_destroy_ms;
    }
    if (options.display_unit >= 0)
    {
        registration.has_display_unit = true;
        registration.display_unit = options.display_unit;
    }
    if (options.statistics >= 0)
    {
        registration.has_statistics = true;
        registration.statistics = options.statistics;
    }
    registration.is_singleton = static_cast<TriBool>(options.is_singleton);
    registration.aggregate_data = static_cast<TriBool>(options.aggregate_data);
    registration.enable_grafana = static_cast<TriBool>(options.enable_grafana);
    registration.is_computer_sensor = options.is_computer_sensor;
    registration.sensor_location = options.sensor_location == 1 ? SensorLocation::Product : SensorLocation::Module;
    registration.default_alert_options = options.default_alert_options;
}

// Enum options are copied into the registration; the caller's strings are borrowed for the call only.
static void CopyEnumOptions(RegistrationOptions& registration, const hsm_enum_option_t* enum_options, size_t enum_option_count)
{
    registration.has_enum_options = true;
    registration.enum_options.reserve(enum_option_count);
    for (size_t i = 0; i < enum_option_count; ++i)
        registration.enum_options.push_back(EnumOptionData{
            enum_options[i].key,
            CopyString(enum_options[i].value),
            enum_options[i].color,
            CopyString(enum_options[i].description) });
}

hsm_result_t hsm_collector_create_sensor_with_options(
    hsm_collector_t* collector,
    const char* path,
    hsm_sensor_type_t type,
    const hsm_sensor_options_t* options,
    hsm_sensor_t** out_sensor)
{
    if (out_sensor != nullptr)
        *out_sensor = nullptr;

    if (options == nullptr)
        return HSM_RESULT_INVALID_ARGUMENT;

    auto registration = InstantRegistrationDefaults(); // has_description=true (instant default "")
    ApplySensorOptions(registration, *options);

    return CreateSensor(collector, path, type, false, std::string{}, out_sensor, registration);
}

hsm_result_t hsm_collector_create_enum_sensor_with_options(
    hsm_collector_t* collector,
    const char* path,
    const char* description,
    const hsm_enum_option_t* enum_options,
    size_t enum_option_count,
    hsm_sensor_t** out_sensor)
{
    if (enum_options == nullptr && enum_option_count > 0)
    {
        if (out_sensor != nullptr)
            *out_sensor = nullptr;
        return HSM_RESULT_INVALID_ARGUMENT;
    }

    auto registration = EnumRegistrationDefaults();
    registration.description = CopyString(description);
    CopyEnumOptions(registration, enum_options, enum_option_count);

    return CreateSensor(collector, path, HSM_SENSOR_TYPE_ENUM, false, std::string{}, out_sensor, registration);
}

hsm_result_t hsm_collector_create_enum_sensor_with_sensor_options(
    hsm_collector_t* collector,
    const char* path,
    const hsm_sensor_options_t* options,
    const hsm_enum_option_t* enum_options,
    size_t enum_option_count,
    hsm_sensor_t** out_sensor)
{
    if (out_sensor != nullptr)
        *out_sensor = nullptr;

    if (options == nullptr || (enum_options == nullptr && enum_option_count > 0))
        return HSM_RESULT_INVALID_ARGUMENT;

    // The managed EnumSensorOptions is an InstantSensorOptions: the same options surface, with the
    // enum kind's DisplayUnit:null default (EnumRegistrationDefaults) instead of the typed-instant 0.
    auto registration = EnumRegistrationDefaults();
    ApplySensorOptions(registration, *options);
    CopyEnumOptions(registration, enum_options, enum_option_count);

    return CreateSensor(collector, path, HSM_SENSOR_TYPE_ENUM, false, std::string{}, out_sensor, registration);
}

size_t hsm_collector_registration_count(const hsm_collector_t* collector)
{
    if (collector == nullptr)
        return 0;

    return collector->impl->RegistrationCount();
}

hsm_result_t hsm_collector_get_registration_json(const hsm_collector_t* collector, size_t index, const char** out_json)
{
    if (out_json != nullptr)
        *out_json = nullptr;

    if (collector == nullptr)
        return HSM_RESULT_INVALID_ARGUMENT;

    return collector->impl->RegistrationJson(index, out_json);
}

hsm_result_t hsm_collector_report_log_folder(hsm_collector_t* collector, const char* folder)
{
    if (collector == nullptr)
        return HSM_RESULT_INVALID_ARGUMENT;

    try
    {
        return collector->impl->ReportLogFolder(folder);
    }
    catch (...)
    {
        return HSM_RESULT_INTERNAL_ERROR;
    }
}

hsm_result_t hsm_collector_report_log_folder_for(hsm_collector_t* collector, const char* computer_name, const char* module, const char* folder)
{
    if (collector == nullptr)
        return HSM_RESULT_INVALID_ARGUMENT;

    try
    {
        return collector->impl->ReportLogFolder(folder, nullptr, 0, computer_name, module);
    }
    catch (...)
    {
        return HSM_RESULT_INTERNAL_ERROR;
    }
}

hsm_result_t hsm_collector_report_log_folder_with_kinds(hsm_collector_t* collector, const char* folder, const hsm_log_kind_t* kinds, size_t kind_count)
{
    if (collector == nullptr)
        return HSM_RESULT_INVALID_ARGUMENT;

    try
    {
        return collector->impl->ReportLogFolder(folder, kinds, kind_count);
    }
    catch (...)
    {
        return HSM_RESULT_INTERNAL_ERROR;
    }
}

size_t hsm_collector_log_folder_report_count(const hsm_collector_t* collector)
{
    if (collector == nullptr)
        return 0;

    return collector->impl->LogFolderReportCount();
}

hsm_result_t hsm_collector_get_log_folder_report_json(const hsm_collector_t* collector, size_t index, const char** out_json)
{
    if (out_json != nullptr)
        *out_json = nullptr;

    if (collector == nullptr)
        return HSM_RESULT_INVALID_ARGUMENT;

    try
    {
        return collector->impl->LogFolderReportJson(index, out_json);
    }
    catch (...)
    {
        return HSM_RESULT_INTERNAL_ERROR;
    }
}

static hsm_result_t CreateBarSensor(
    hsm_collector_t* collector,
    const char* path,
    hsm_sensor_type_t type,
    int64_t bar_period_ms,
    int64_t post_period_ms,
    int32_t precision,
    hsm_sensor_t** out_sensor)
{
    if (out_sensor != nullptr)
        *out_sensor = nullptr;

    if (collector == nullptr || out_sensor == nullptr)
        return HSM_RESULT_INVALID_ARGUMENT;

    if (bar_period_ms <= 0 || post_period_ms < 0)
        return HSM_RESULT_INVALID_ARGUMENT;

    if (precision < 0 || precision > 15)
        return HSM_RESULT_INVALID_ARGUMENT;

    std::shared_ptr<NativeSensor> sensor;
    const auto result = collector->impl->CreateBarSensor(path, type, bar_period_ms, precision, sensor);
    if (result != HSM_RESULT_OK)
        return result;

    *out_sensor = new hsm_sensor_t{ std::move(sensor) };
    return HSM_RESULT_OK;
}

static hsm_result_t CreateBarSensorWithOptions(
    hsm_collector_t* collector,
    const char* path,
    hsm_sensor_type_t type,
    int64_t bar_period_ms,
    int64_t post_period_ms,
    int32_t precision,
    const hsm_sensor_options_t* options,
    hsm_sensor_t** out_sensor)
{
    if (out_sensor != nullptr)
        *out_sensor = nullptr;

    if (collector == nullptr || out_sensor == nullptr || options == nullptr)
        return HSM_RESULT_INVALID_ARGUMENT;

    if (bar_period_ms <= 0 || post_period_ms < 0)
        return HSM_RESULT_INVALID_ARGUMENT;

    if (precision < 0 || precision > 15)
        return HSM_RESULT_INVALID_ARGUMENT;

    // Start from the bar baseline (Statistics:0, DisplayUnit:null — identical to the no-options bar
    // path) and apply the caller's SensorOptions overrides, so a default options struct reproduces the
    // no-options bar registration byte-for-byte.
    RegistrationOptions registration;
    registration.has_display_unit = false;
    registration.ttl_ms = options->ttl_ms;
    registration.unit = options->unit;
    if (options->description != nullptr)
    {
        registration.has_description = true;
        registration.description = CopyString(options->description);
    }
    if (options->keep_history_ms > 0)
    {
        registration.has_keep_history = true;
        registration.keep_history_ms = options->keep_history_ms;
    }
    if (options->self_destroy_ms > 0)
    {
        registration.has_self_destroy = true;
        registration.self_destroy_ms = options->self_destroy_ms;
    }
    // options->display_unit is intentionally ignored: managed BarSensorOptions is
    // SensorOptions<NoDisplayUnit>, so bars always register DisplayUnit:null.
    if (options->statistics >= 0)
    {
        registration.has_statistics = true;
        registration.statistics = options->statistics;
    }
    registration.is_singleton = static_cast<TriBool>(options->is_singleton);
    registration.aggregate_data = static_cast<TriBool>(options->aggregate_data);
    registration.enable_grafana = static_cast<TriBool>(options->enable_grafana);
    registration.is_computer_sensor = options->is_computer_sensor;
    registration.sensor_location = options->sensor_location == 1 ? SensorLocation::Product : SensorLocation::Module;
    registration.default_alert_options = options->default_alert_options;

    std::shared_ptr<NativeSensor> sensor;
    const auto result = collector->impl->CreateBarSensor(path, type, bar_period_ms, precision, std::move(registration), sensor);
    if (result != HSM_RESULT_OK)
        return result;

    *out_sensor = new hsm_sensor_t{ std::move(sensor) };
    return HSM_RESULT_OK;
}

hsm_result_t hsm_collector_create_int_bar_sensor(
    hsm_collector_t* collector,
    const char* path,
    int64_t bar_period_ms,
    int64_t post_period_ms,
    hsm_sensor_t** out_sensor)
{
    return CreateBarSensor(collector, path, HSM_SENSOR_TYPE_INT_BAR, bar_period_ms, post_period_ms, 0, out_sensor);
}

hsm_result_t hsm_collector_create_double_bar_sensor(
    hsm_collector_t* collector,
    const char* path,
    int64_t bar_period_ms,
    int64_t post_period_ms,
    int32_t precision,
    hsm_sensor_t** out_sensor)
{
    return CreateBarSensor(collector, path, HSM_SENSOR_TYPE_DOUBLE_BAR, bar_period_ms, post_period_ms, precision, out_sensor);
}

hsm_result_t hsm_collector_create_int_bar_sensor_with_options(
    hsm_collector_t* collector,
    const char* path,
    int64_t bar_period_ms,
    int64_t post_period_ms,
    const hsm_sensor_options_t* options,
    hsm_sensor_t** out_sensor)
{
    return CreateBarSensorWithOptions(collector, path, HSM_SENSOR_TYPE_INT_BAR, bar_period_ms, post_period_ms, 0, options, out_sensor);
}

hsm_result_t hsm_collector_create_double_bar_sensor_with_options(
    hsm_collector_t* collector,
    const char* path,
    int64_t bar_period_ms,
    int64_t post_period_ms,
    int32_t precision,
    const hsm_sensor_options_t* options,
    hsm_sensor_t** out_sensor)
{
    return CreateBarSensorWithOptions(collector, path, HSM_SENSOR_TYPE_DOUBLE_BAR, bar_period_ms, post_period_ms, precision, options, out_sensor);
}

static hsm_result_t CreatePeriodicSensorHandle(
    hsm_collector_t* collector,
    const char* path,
    hsm_sensor_type_t type,
    int64_t post_period_ms,
    hsm_int_function_t function,
    hsm_int_values_function_t values_function,
    void* user_data,
    int32_t max_cache_size,
    hsm_sensor_t** out_sensor,
    const RegistrationOptions* registration_override = nullptr)
{
    if (out_sensor != nullptr)
        *out_sensor = nullptr;

    if (collector == nullptr || out_sensor == nullptr)
        return HSM_RESULT_INVALID_ARGUMENT;

    if (post_period_ms <= 0)
        return HSM_RESULT_INVALID_ARGUMENT;

    std::shared_ptr<NativeSensor> sensor;
    const auto result = collector->impl->CreatePeriodicSensor(
        path, type, post_period_ms, function, values_function, user_data, max_cache_size, sensor, registration_override);
    if (result != HSM_RESULT_OK)
        return result;

    *out_sensor = new hsm_sensor_t{ std::move(sensor) };
    return HSM_RESULT_OK;
}

hsm_result_t hsm_collector_create_rate_sensor(
    hsm_collector_t* collector,
    const char* path,
    int64_t post_period_ms,
    hsm_sensor_t** out_sensor)
{
    return CreatePeriodicSensorHandle(collector, path, HSM_SENSOR_TYPE_RATE, post_period_ms, nullptr, nullptr, nullptr, 0, out_sensor);
}

hsm_result_t hsm_collector_create_rate_sensor_with_options(
    hsm_collector_t* collector,
    const char* path,
    int64_t post_period_ms,
    const hsm_sensor_options_t* options,
    hsm_sensor_t** out_sensor)
{
    if (out_sensor != nullptr)
        *out_sensor = nullptr;

    if (options == nullptr)
        return HSM_RESULT_INVALID_ARGUMENT;

    // Mirror RateSensorOptions.ToApi(): start from the rate defaults (Description null,
    // DisplayUnit 0, Statistics 0; all member defaults of RegistrationOptions) and apply the
    // caller's overrides. Two rate-specific defaults differ from the generic instant mapping:
    // OriginalUnit defaults to ValueInSecond (3000) and DisplayUnit is always emitted (never null).
    RegistrationOptions registration;
    registration.ttl_ms = options->ttl_ms;
    registration.unit = options->unit >= 0 ? options->unit : 3000; // OriginalUnit default ValueInSecond
    if (options->description != nullptr)
    {
        registration.has_description = true;
        registration.description = CopyString(options->description);
    }
    if (options->keep_history_ms > 0)
    {
        registration.has_keep_history = true;
        registration.keep_history_ms = options->keep_history_ms;
    }
    if (options->self_destroy_ms > 0)
    {
        registration.has_self_destroy = true;
        registration.self_destroy_ms = options->self_destroy_ms;
    }
    if (options->display_unit >= 0)
        registration.display_unit = options->display_unit; // has_display_unit stays true (member default)
    if (options->statistics >= 0)
        registration.statistics = options->statistics; // has_statistics stays true (member default)
    registration.is_singleton = static_cast<TriBool>(options->is_singleton);
    registration.aggregate_data = static_cast<TriBool>(options->aggregate_data);
    registration.enable_grafana = static_cast<TriBool>(options->enable_grafana);
    registration.is_computer_sensor = options->is_computer_sensor;
    registration.sensor_location = options->sensor_location == 1 ? SensorLocation::Product : SensorLocation::Module;
    registration.default_alert_options = options->default_alert_options;

    return CreatePeriodicSensorHandle(
        collector, path, HSM_SENSOR_TYPE_RATE, post_period_ms, nullptr, nullptr, nullptr, 0, out_sensor, &registration);
}

hsm_result_t hsm_collector_create_function_int_sensor(
    hsm_collector_t* collector,
    const char* path,
    int64_t post_period_ms,
    hsm_int_function_t function,
    void* user_data,
    hsm_sensor_t** out_sensor)
{
    if (function == nullptr)
    {
        if (out_sensor != nullptr)
            *out_sensor = nullptr;

        return HSM_RESULT_INVALID_ARGUMENT;
    }

    return CreatePeriodicSensorHandle(collector, path, HSM_SENSOR_TYPE_INT, post_period_ms, function, nullptr, user_data, 0, out_sensor);
}

hsm_result_t hsm_collector_create_values_function_int_sensor(
    hsm_collector_t* collector,
    const char* path,
    int64_t post_period_ms,
    int32_t max_cache_size,
    hsm_int_values_function_t function,
    void* user_data,
    hsm_sensor_t** out_sensor)
{
    if (function == nullptr || max_cache_size <= 0)
    {
        if (out_sensor != nullptr)
            *out_sensor = nullptr;

        return HSM_RESULT_INVALID_ARGUMENT;
    }

    return CreatePeriodicSensorHandle(collector, path, HSM_SENSOR_TYPE_INT, post_period_ms, nullptr, function, user_data, max_cache_size, out_sensor);
}

hsm_result_t hsm_collector_create_file_sensor(
    hsm_collector_t* collector,
    const char* path,
    const char* default_file_name,
    const char* extension,
    hsm_sensor_t** out_sensor)
{
    if (out_sensor != nullptr)
        *out_sensor = nullptr;

    if (collector == nullptr || out_sensor == nullptr)
        return HSM_RESULT_INVALID_ARGUMENT;

    std::shared_ptr<NativeSensor> sensor;
    const auto result = collector->impl->CreateFileSensor(path, default_file_name, extension, sensor);
    if (result != HSM_RESULT_OK)
        return result;

    *out_sensor = new hsm_sensor_t{ std::move(sensor) };
    return HSM_RESULT_OK;
}

void hsm_sensor_release(hsm_sensor_t* sensor)
{
    delete sensor;
}

hsm_result_t hsm_sensor_add_int(
    hsm_sensor_t* sensor,
    int32_t value,
    hsm_sensor_status_t status,
    const char* comment)
{
    if (sensor == nullptr)
        return HSM_RESULT_INVALID_ARGUMENT;

    return sensor->impl->AddInt(value, status, comment);
}

hsm_result_t hsm_sensor_add_bool(
    hsm_sensor_t* sensor,
    bool value,
    hsm_sensor_status_t status,
    const char* comment)
{
    if (sensor == nullptr)
        return HSM_RESULT_INVALID_ARGUMENT;

    return sensor->impl->AddBool(value, status, comment);
}

hsm_result_t hsm_sensor_add_double(
    hsm_sensor_t* sensor,
    double value,
    hsm_sensor_status_t status,
    const char* comment)
{
    if (sensor == nullptr)
        return HSM_RESULT_INVALID_ARGUMENT;

    return sensor->impl->AddDouble(value, status, comment);
}

hsm_result_t hsm_sensor_add_string(
    hsm_sensor_t* sensor,
    const char* value,
    hsm_sensor_status_t status,
    const char* comment)
{
    if (sensor == nullptr)
        return HSM_RESULT_INVALID_ARGUMENT;

    return sensor->impl->AddString(value, status, comment);
}

hsm_result_t hsm_sensor_add_enum(
    hsm_sensor_t* sensor,
    int32_t value,
    hsm_sensor_status_t status,
    const char* comment)
{
    if (sensor == nullptr)
        return HSM_RESULT_INVALID_ARGUMENT;

    return sensor->impl->AddEnum(value, status, comment);
}

hsm_result_t hsm_sensor_add_timespan(
    hsm_sensor_t* sensor,
    int64_t ticks,
    hsm_sensor_status_t status,
    const char* comment)
{
    if (sensor == nullptr)
        return HSM_RESULT_INVALID_ARGUMENT;

    return sensor->impl->AddTimeSpan(ticks, status, comment);
}

hsm_result_t hsm_sensor_add_version(
    hsm_sensor_t* sensor,
    int32_t major,
    int32_t minor,
    int32_t build,
    int32_t revision,
    hsm_sensor_status_t status,
    const char* comment)
{
    if (sensor == nullptr)
        return HSM_RESULT_INVALID_ARGUMENT;

    return sensor->impl->AddVersion(major, minor, build, revision, status, comment);
}

hsm_result_t hsm_sensor_add_bar_int(hsm_sensor_t* sensor, int32_t value)
{
    if (sensor == nullptr)
        return HSM_RESULT_INVALID_ARGUMENT;

    return sensor->impl->AddBarInt(value);
}

hsm_result_t hsm_sensor_add_bar_double(hsm_sensor_t* sensor, double value)
{
    if (sensor == nullptr)
        return HSM_RESULT_INVALID_ARGUMENT;

    return sensor->impl->AddBarDouble(value);
}

hsm_result_t hsm_sensor_add_bar_int_partial(
    hsm_sensor_t* sensor,
    int32_t min,
    int32_t max,
    int32_t mean,
    int32_t first,
    int32_t last,
    int32_t count)
{
    if (sensor == nullptr)
        return HSM_RESULT_INVALID_ARGUMENT;

    return sensor->impl->AddBarIntPartial(min, max, mean, first, last, count);
}

hsm_result_t hsm_sensor_add_bar_double_partial(
    hsm_sensor_t* sensor,
    double min,
    double max,
    double mean,
    double first,
    double last,
    int32_t count)
{
    if (sensor == nullptr)
        return HSM_RESULT_INVALID_ARGUMENT;

    return sensor->impl->AddBarDoublePartial(min, max, mean, first, last, count);
}

hsm_result_t hsm_sensor_add_rate(
    hsm_sensor_t* sensor,
    double value,
    hsm_sensor_status_t status,
    const char* comment)
{
    if (sensor == nullptr)
        return HSM_RESULT_INVALID_ARGUMENT;

    return sensor->impl->AddRate(value, status, comment);
}

hsm_result_t hsm_sensor_add_function_int(hsm_sensor_t* sensor, int32_t value)
{
    if (sensor == nullptr)
        return HSM_RESULT_INVALID_ARGUMENT;

    return sensor->impl->AddFunctionInt(value);
}

hsm_result_t hsm_sensor_add_file(
    hsm_sensor_t* sensor,
    const char* utf8_content,
    hsm_sensor_status_t status,
    const char* comment)
{
    if (sensor == nullptr)
        return HSM_RESULT_INVALID_ARGUMENT;

    return sensor->impl->AddFile(utf8_content, status, comment);
}

hsm_result_t hsm_sensor_add_file_from_path(
    hsm_sensor_t* sensor,
    const char* file_path,
    hsm_sensor_status_t status,
    const char* comment)
{
    if (sensor == nullptr)
        return HSM_RESULT_INVALID_ARGUMENT;

    return sensor->impl->AddFileFromPath(file_path, status, comment);
}

void hsm_collector_set_send_fail_next(hsm_collector_t* collector, int32_t count)
{
    if (collector != nullptr)
        collector->impl->SetSendFailNext(count);
}

void hsm_collector_set_send_hang(hsm_collector_t* collector, bool hang)
{
    if (collector != nullptr)
        collector->impl->SetSendHang(hang);
}

// ---- Agent-directive channel (#1198) -------------------------------------------------------

hsm_result_t hsm_collector_set_extra_request_header(hsm_collector_t* collector, const char* name, const char* value)
{
    if (collector == nullptr || name == nullptr || value == nullptr)
        return HSM_RESULT_INVALID_ARGUMENT;
    collector->impl->AddExtraRequestHeader(name, value);
    return HSM_RESULT_OK;
}

hsm_result_t hsm_collector_server_get(
    hsm_collector_t* collector,
    const char* path,
    size_t max_body_bytes,
    hsm_server_get_response_callback_t on_response,
    hsm_server_get_cancel_callback_t should_cancel,
    void* user_data)
{
    if (collector == nullptr || collector->impl == nullptr)
        return HSM_RESULT_INVALID_ARGUMENT;
#if defined(HSM_COLLECTOR_HTTP)
    return collector->impl->ServerGet(path, max_body_bytes, on_response, should_cancel, user_data);
#else
    (void)path;
    (void)max_body_bytes;
    (void)on_response;
    (void)should_cancel;
    (void)user_data;
    return HSM_RESULT_INVALID_STATE;
#endif
}

hsm_result_t hsm_collector_set_collector_version_override(hsm_collector_t* collector, const char* version)
{
    if (collector == nullptr || version == nullptr)
        return HSM_RESULT_INVALID_ARGUMENT;
    collector->impl->SetCollectorVersionOverride(version);
    return HSM_RESULT_OK;
}

hsm_result_t hsm_collector_set_server_directive_handler(
    hsm_collector_t* collector,
    hsm_server_directive_callback_t callback,
    void* user_data)
{
    if (collector == nullptr)
        return HSM_RESULT_INVALID_ARGUMENT;
    collector->impl->SetServerDirectiveHandler(callback, user_data);
    return HSM_RESULT_OK;
}

size_t hsm_collector_sent_count(const hsm_collector_t* collector)
{
    if (collector == nullptr)
        return 0;

    return collector->impl->SentCount();
}

hsm_result_t hsm_collector_get_sent_json(const hsm_collector_t* collector, size_t index, const char** out_json)
{
    if (out_json != nullptr)
        *out_json = nullptr;

    if (collector == nullptr)
        return HSM_RESULT_INVALID_ARGUMENT;

    return collector->impl->SentJson(index, out_json);
}

const char* hsm_collector_last_error(const hsm_collector_t* collector)
{
    // The caller reads a pointer into THIS THREAD's copy of the message, never into the
    // collector's own storage (#1444). Any thread — a host call or one of the collector's worker
    // threads — can fail an operation and rewrite the stored string, so an interior pointer could
    // be reallocated while the caller was still reading it, and no locking on the caller's side
    // could prevent that. The thread-local buffer is refreshed on every call and stays valid until
    // the SAME thread calls this function again: the classic C last-error contract, which fixes
    // every existing foreign-language wrapper without an ABI change or a wrapper change.
    // ONE buffer per thread, shared by every collector handle: a call for collector B
    // overwrites the text a previous call for collector A returned on this thread.
    static thread_local std::string buffer;

    // A null handle keeps its static literal — nothing to copy, and a caller that kept that
    // pointer across another call still reads the same text it did before 0.8.2.
    if (collector == nullptr)
        return "Collector handle is null.";

    buffer = collector->impl->LastErrorCopy();
    return buffer.c_str();
}

// ---- Alert builders -----------------------------------------------------------------------------
// hsm_alert_t is an opaque alias for the collector-owned AlertData; the handle stays valid for the
// collector's lifetime (no separate release).
hsm_result_t hsm_collector_create_alert(
    hsm_collector_t* collector,
    hsm_alert_kind_t kind,
    hsm_alert_t** out_alert)
{
    if (out_alert != nullptr)
        *out_alert = nullptr;

    if (collector == nullptr || out_alert == nullptr)
        return HSM_RESULT_INVALID_ARGUMENT;

    *out_alert = reinterpret_cast<hsm_alert_t*>(collector->impl->CreateAlertData(kind));
    return HSM_RESULT_OK;
}

hsm_result_t hsm_alert_add_condition(
    hsm_alert_t* alert,
    hsm_alert_combination_t combination,
    hsm_alert_property_t property,
    hsm_alert_operation_t operation,
    hsm_alert_target_type_t target_type,
    const char* target_value)
{
    if (alert == nullptr)
        return HSM_RESULT_INVALID_ARGUMENT;

    AlertConditionData condition;
    condition.combination = combination;
    condition.property = property;
    condition.operation = operation;
    condition.target_type = target_type;
    // A LastValue target carries no comparand (serialized null); a Const target without an explicit
    // value also stays null (matches the managed DSL passing target?.ToString() == null).
    condition.target_is_null = target_type == HSM_ALERT_TARGET_LAST_VALUE || target_value == nullptr;
    condition.target_value = condition.target_is_null ? std::string{} : target_value;

    reinterpret_cast<AlertData*>(alert)->conditions.push_back(std::move(condition));
    return HSM_RESULT_OK;
}

hsm_result_t hsm_alert_set_notification(
    hsm_alert_t* alert,
    const char* notification_template,
    hsm_alert_destination_mode_t destination)
{
    if (alert == nullptr)
        return HSM_RESULT_INVALID_ARGUMENT;

    auto* data = reinterpret_cast<AlertData*>(alert);
    data->has_template = notification_template != nullptr;
    data->template_text = notification_template != nullptr ? notification_template : "";
    data->destination = destination;
    return HSM_RESULT_OK;
}

hsm_result_t hsm_alert_set_scheduled_notification(
    hsm_alert_t* alert,
    const char* notification_template,
    int64_t time_unix_ms,
    hsm_alert_repeat_mode_t repeat_mode,
    bool instant_send,
    hsm_alert_destination_mode_t destination)
{
    if (alert == nullptr)
        return HSM_RESULT_INVALID_ARGUMENT;

    auto* data = reinterpret_cast<AlertData*>(alert);
    data->has_template = notification_template != nullptr;
    data->template_text = notification_template != nullptr ? notification_template : "";
    data->destination = destination;
    data->has_scheduled_time = true;
    data->scheduled_time_unix_ms = time_unix_ms;
    data->has_repeat = true;
    data->repeat = repeat_mode;
    data->has_instant_send = true;
    data->instant_send = instant_send;
    return HSM_RESULT_OK;
}

hsm_result_t hsm_alert_set_icon(hsm_alert_t* alert, hsm_alert_icon_t icon)
{
    if (alert == nullptr)
        return HSM_RESULT_INVALID_ARGUMENT;

    auto* data = reinterpret_cast<AlertData*>(alert);
    data->has_icon = true; // managed AndSetIcon always sets Icon (empty string for an unknown enum)
    data->icon = AlertIconUtf8(icon);
    return HSM_RESULT_OK;
}

hsm_result_t hsm_alert_set_icon_raw(hsm_alert_t* alert, const char* utf8_icon)
{
    if (alert == nullptr)
        return HSM_RESULT_INVALID_ARGUMENT;

    auto* data = reinterpret_cast<AlertData*>(alert);
    data->has_icon = utf8_icon != nullptr;
    data->icon = utf8_icon != nullptr ? utf8_icon : "";
    return HSM_RESULT_OK;
}

hsm_result_t hsm_alert_set_sensor_error(hsm_alert_t* alert)
{
    if (alert == nullptr)
        return HSM_RESULT_INVALID_ARGUMENT;

    reinterpret_cast<AlertData*>(alert)->status = HSM_SENSOR_STATUS_ERROR;
    return HSM_RESULT_OK;
}

hsm_result_t hsm_alert_set_confirmation_period(hsm_alert_t* alert, int64_t period_ms)
{
    if (alert == nullptr)
        return HSM_RESULT_INVALID_ARGUMENT;

    auto* data = reinterpret_cast<AlertData*>(alert);
    data->has_confirmation = true;
    data->confirmation_ms = period_ms;
    return HSM_RESULT_OK;
}

hsm_result_t hsm_alert_set_disabled(hsm_alert_t* alert, bool disabled)
{
    if (alert == nullptr)
        return HSM_RESULT_INVALID_ARGUMENT;

    reinterpret_cast<AlertData*>(alert)->is_disabled = disabled;
    return HSM_RESULT_OK;
}

hsm_result_t hsm_alert_set_inactivity_period(hsm_alert_t* alert, int64_t period_ms)
{
    if (alert == nullptr)
        return HSM_RESULT_INVALID_ARGUMENT;

    auto* data = reinterpret_cast<AlertData*>(alert);
    data->has_inactivity = true;
    data->inactivity_ms = period_ms;
    return HSM_RESULT_OK;
}

hsm_result_t hsm_sensor_set_previous_paths(hsm_sensor_t* sensor, const char* const* previous_paths, size_t count)
{
    if (sensor == nullptr || (previous_paths == nullptr && count > 0))
        return HSM_RESULT_INVALID_ARGUMENT;

    const hsm_result_t result = sensor->impl->SetPreviousPaths(previous_paths, count);
    if (result == HSM_RESULT_OK)
    {
        if (const auto collector = sensor->impl->OwningCollector())
            collector->OnRegistrationChanged(sensor->impl, NativeCollector::RegistrationChange::PreviousPathsChanged);
    }
    return result;
}

hsm_result_t hsm_sensor_set_description(hsm_sensor_t* sensor, const char* description)
{
    if (sensor == nullptr)
        return HSM_RESULT_INVALID_ARGUMENT;

    const hsm_result_t result = sensor->impl->SetDescription(description);
    // Re-emitted exactly like an attach: before Start nothing to do, while running the run's
    // recorded registration is replaced and the sensor re-queued for the server.
    if (result == HSM_RESULT_OK)
    {
        if (const auto collector = sensor->impl->OwningCollector())
            collector->OnRegistrationChanged(sensor->impl, NativeCollector::RegistrationChange::DescriptionChanged);
    }
    return result;
}

hsm_result_t hsm_sensor_attach_alert(hsm_sensor_t* sensor, hsm_alert_t* alert)
{
    if (sensor == nullptr || alert == nullptr)
        return HSM_RESULT_INVALID_ARGUMENT;

    const hsm_result_t result = sensor->impl->AttachAlert(*reinterpret_cast<AlertData*>(alert));
    // A sensor created while the collector runs is registered by the worker's next cycle; an alert
    // attached now (typically right after the create call) rides that registration, or — if it
    // already went out — re-registers the sensor, so a runtime sensor carries its alerts too.
    if (result == HSM_RESULT_OK)
    {
        if (const auto collector = sensor->impl->OwningCollector())
            collector->OnRegistrationChanged(sensor->impl, NativeCollector::RegistrationChange::AlertAttached);
    }
    return result;
}

// Test-only: the wire (System.Text.Json) registration payload of a built sensor, including any
// attached alerts — the byte source the native_wire_* unit tests pin against the .NET golden.
extern "C" const char* hsm_sensor_test_wire_registration_json(hsm_sensor_t* sensor)
{
    static thread_local std::string buffer;
    buffer = sensor != nullptr ? sensor->impl->WireRegistrationJson() : std::string{};
    return buffer.c_str();
}

// Test-only: one alert serialized as System.Text.Json renders AlertUpdateRequest.
extern "C" const char* hsm_alert_test_wire_json(hsm_alert_t* alert)
{
    static thread_local std::string buffer;
    buffer = alert != nullptr ? BuildAlertJson(*reinterpret_cast<AlertData*>(alert)) : std::string{};
    return buffer.c_str();
}

// Test-only: merge a prototype (identity is_computer + a TTL/description default) with custom
// overrides and return the merged internal registration text — pins the prototype-merge contract.
extern "C" const char* hsm_collector_test_merge_registration_json(
    int proto_is_computer,
    int64_t proto_ttl_ms,
    const char* proto_description,
    int64_t custom_ttl_ms,
    const char* custom_description,
    int custom_has_description,
    const char* path)
{
    static thread_local std::string buffer;

    RegistrationOptions prototype = InstantRegistrationDefaults();
    prototype.is_computer_sensor = proto_is_computer != 0;
    prototype.ttl_ms = proto_ttl_ms;
    prototype.description = proto_description != nullptr ? proto_description : "";

    RegistrationOptions custom; // a fresh "user options": has_description false unless set
    custom.ttl_ms = custom_ttl_ms;
    if (custom_has_description != 0)
    {
        custom.has_description = true;
        custom.description = custom_description != nullptr ? custom_description : "";
    }

    const auto merged = MergeRegistrationOptions(prototype, custom);
    buffer = BuildRegistrationJson(path != nullptr ? path : "", HSM_SENSOR_TYPE_INT, merged);
    return buffer.c_str();
}

// ---- Service-commands sensor --------------------------------------------------------------------
hsm_result_t hsm_collector_create_service_commands_sensor(hsm_collector_t* collector, hsm_sensor_t** out_sensor)
{
    if (out_sensor != nullptr)
        *out_sensor = nullptr;

    if (collector == nullptr || out_sensor == nullptr)
        return HSM_RESULT_INVALID_ARGUMENT;

    std::shared_ptr<NativeSensor> sensor;
    const auto result = collector->impl->CreateServiceCommandsSensor(sensor);
    if (result != HSM_RESULT_OK)
        return result;

    *out_sensor = new hsm_sensor_t{ std::move(sensor) };
    return HSM_RESULT_OK;
}

// A command posts the command string as the value with "Initiator: <initiator>" as the comment
// (SensorBase.SendValue default status Ok), matching ServiceCommandsSensor.SendCustomCommand.
hsm_result_t hsm_service_commands_send_custom(hsm_sensor_t* sensor, const char* command, const char* initiator)
{
    if (sensor == nullptr || command == nullptr)
        return HSM_RESULT_INVALID_ARGUMENT;

    const std::string comment = std::string("Initiator: ") + (initiator != nullptr ? initiator : "");
    return sensor->impl->AddString(command, HSM_SENSOR_STATUS_OK, comment.c_str());
}

hsm_result_t hsm_service_commands_send_restart(hsm_sensor_t* sensor, const char* initiator)
{
    return hsm_service_commands_send_custom(sensor, "Service restart", initiator);
}

hsm_result_t hsm_service_commands_send_start(hsm_sensor_t* sensor, const char* initiator)
{
    return hsm_service_commands_send_custom(sensor, "Service start", initiator);
}

hsm_result_t hsm_service_commands_send_stop(hsm_sensor_t* sensor, const char* initiator)
{
    return hsm_service_commands_send_custom(sensor, "Service stop", initiator);
}

hsm_result_t hsm_service_commands_send_update(hsm_sensor_t* sensor, const char* initiator)
{
    return hsm_service_commands_send_custom(sensor, "Service update", initiator);
}

hsm_result_t hsm_service_commands_send_update_version(
    hsm_sensor_t* sensor,
    const char* initiator,
    const char* new_version,
    const char* old_version)
{
    const std::string new_text = new_version != nullptr ? new_version : "";
    const bool has_old = old_version != nullptr && old_version[0] != '\0';
    const std::string command = has_old
                                    ? "Service update from " + std::string(old_version) + " to " + new_text
                                    : "Service update to " + new_text;
    return hsm_service_commands_send_custom(sensor, command.c_str(), initiator);
}

// ---- Default-sensor catalog (#1099) -------------------------------------------------------------
hsm_default_sensor_params_t hsm_default_sensor_params_default(void)
{
    hsm_default_sensor_params_t params{};
    params.process_name = nullptr;
    params.disk_letter = nullptr;
    params.interface_name = nullptr;
    params.service_name = nullptr;
    params.is_host_service = 1;
    params.product_version = nullptr;
    return params;
}

hsm_result_t hsm_collector_add_default_sensor(
    hsm_collector_t* collector,
    hsm_default_sensor_t id,
    const hsm_default_sensor_params_t* params,
    hsm_sensor_t** out_sensor)
{
    if (out_sensor != nullptr)
        *out_sensor = nullptr;

    if (collector == nullptr)
        return HSM_RESULT_INVALID_ARGUMENT;

    std::shared_ptr<NativeSensor> sensor;
    const auto result = collector->impl->AddDefaultSensor(id, params, sensor);
    if (result != HSM_RESULT_OK)
        return result;

    if (out_sensor != nullptr)
        *out_sensor = new hsm_sensor_t{ std::move(sensor) };
    return HSM_RESULT_OK;
}

namespace
{
    // Register each id with default params, stopping on the first failure. Bulk helpers do not hand
    // back handles — the sensors live in the collector like any registered sensor.
    hsm_result_t AddDefaultSensorGroup(
        hsm_collector_t* collector,
        const hsm_default_sensor_t* ids,
        size_t count)
    {
        const hsm_default_sensor_params_t params = hsm_default_sensor_params_default();
        for (size_t i = 0; i < count; ++i)
        {
            std::shared_ptr<NativeSensor> sensor;
            const auto result = collector->impl->AddDefaultSensor(ids[i], &params, sensor);
            if (result != HSM_RESULT_OK)
                return result;
        }
        return HSM_RESULT_OK;
    }

    constexpr hsm_default_sensor_t kProcessGroup[] = {
        HSM_DEFAULT_PROCESS_CPU, HSM_DEFAULT_PROCESS_MEMORY,
        HSM_DEFAULT_PROCESS_THREAD_COUNT, HSM_DEFAULT_PROCESS_THREADPOOL_THREAD_COUNT
    };
    constexpr hsm_default_sensor_t kSystemGroup[] = {
        HSM_DEFAULT_TOTAL_CPU, HSM_DEFAULT_FREE_RAM_MEMORY
    };
    // The disk group is compiled per platform (#1414): each array is referenced by exactly one
    // branch of add_disk_monitoring_sensors, so the other would be an unused-constant warning under
    // -Werror.
#if defined(__linux__)
    // Managed UnixSensorsCollection.AddDiskMonitoringSensors = free space + prediction only: the
    // remaining three are PDH LogicalDisk counters with no Unix counterpart.
    constexpr hsm_default_sensor_t kUnixDiskGroup[] = {
        HSM_DEFAULT_UNIX_FREE_DISK_SPACE, HSM_DEFAULT_UNIX_FREE_DISK_SPACE_PREDICTION
    };
#else
    constexpr hsm_default_sensor_t kDiskGroup[] = {
        HSM_DEFAULT_FREE_DISK_SPACE, HSM_DEFAULT_FREE_DISK_SPACE_PREDICTION,
        HSM_DEFAULT_ACTIVE_DISK_TIME, HSM_DEFAULT_DISK_QUEUE_LENGTH, HSM_DEFAULT_DISK_AVERAGE_WRITE_SPEED
    };
#endif
    // Order mirrors the managed AddWindowsInfoMonitoringSensors: install/last-update/last-restart/
    // version, then AddAllWindowsLogs (app-error, sys-error, app-warning, sys-warning). The 4 log
    // sensors MUST be here — dropping them would make add_all_default_sensors register fewer sensors
    // than the managed surface (registration is idempotent, so order itself is not wire-observable).
    constexpr hsm_default_sensor_t kWindowsInfoGroup[] = {
        HSM_DEFAULT_WINDOWS_INSTALL_DATE, HSM_DEFAULT_WINDOWS_LAST_UPDATE,
        HSM_DEFAULT_WINDOWS_LAST_RESTART, HSM_DEFAULT_WINDOWS_VERSION,
        HSM_DEFAULT_WINDOWS_APPLICATION_ERROR_LOGS, HSM_DEFAULT_WINDOWS_SYSTEM_ERROR_LOGS,
        HSM_DEFAULT_WINDOWS_APPLICATION_WARNING_LOGS, HSM_DEFAULT_WINDOWS_SYSTEM_WARNING_LOGS
    };
    // Managed AddAllNetworkSensors order: failures -> established -> reset.
    constexpr hsm_default_sensor_t kNetworkGroup[] = {
        HSM_DEFAULT_NETWORK_CONNECTION_FAILURES, HSM_DEFAULT_NETWORK_CONNECTIONS_ESTABLISHED,
        HSM_DEFAULT_NETWORK_CONNECTIONS_RESET
    };
    // service_status (64) is intentionally NOT in any group — it matches managed, where a host
    // service status is subscribed separately, not via AddAll*. Reachable via add_default_sensor.
    constexpr hsm_default_sensor_t kCollectorGroup[] = {
        HSM_DEFAULT_COLLECTOR_ALIVE, HSM_DEFAULT_COLLECTOR_VERSION, HSM_DEFAULT_COLLECTOR_ERRORS
    };
    constexpr hsm_default_sensor_t kQueueGroup[] = {
        HSM_DEFAULT_QUEUE_OVERFLOW, HSM_DEFAULT_QUEUE_PACKAGE_VALUES_COUNT,
        HSM_DEFAULT_QUEUE_PACKAGE_PROCESS_TIME, HSM_DEFAULT_QUEUE_PACKAGE_CONTENT_SIZE
    };

    template <size_t N>
    hsm_result_t AddGroup(hsm_collector_t* collector, const hsm_default_sensor_t (&ids)[N])
    {
        return AddDefaultSensorGroup(collector, ids, N);
    }
} // namespace

hsm_result_t hsm_collector_add_process_monitoring_sensors(hsm_collector_t* collector)
{
    return collector != nullptr ? AddGroup(collector, kProcessGroup) : HSM_RESULT_INVALID_ARGUMENT;
}

hsm_result_t hsm_collector_add_system_monitoring_sensors(hsm_collector_t* collector)
{
    return collector != nullptr ? AddGroup(collector, kSystemGroup) : HSM_RESULT_INVALID_ARGUMENT;
}

hsm_result_t hsm_collector_add_disk_monitoring_sensors(hsm_collector_t* collector)
{
    if (collector == nullptr)
        return HSM_RESULT_INVALID_ARGUMENT;
#if defined(__linux__)
    // Unix hosts report one root mount, so the managed UnixSensorsCollection registers the
    // letter-less pair and none of the PDH-only LogicalDisk counters (#1414).
    return AddGroup(collector, kUnixDiskGroup);
#else
    // Registers the single default disk ("C"), not the managed per-drive fan-out — live
    // DriveInfo.GetDrives() enumeration is the #1099 live-value follow-up. So add_all_default_sensors
    // currently registers only the C-drive disk sensors.
    return AddGroup(collector, kDiskGroup);
#endif
}

hsm_result_t hsm_collector_add_windows_info_monitoring_sensors(hsm_collector_t* collector)
{
    return collector != nullptr ? AddGroup(collector, kWindowsInfoGroup) : HSM_RESULT_INVALID_ARGUMENT;
}

hsm_result_t hsm_collector_add_all_network_sensors(hsm_collector_t* collector)
{
    return collector != nullptr ? AddGroup(collector, kNetworkGroup) : HSM_RESULT_INVALID_ARGUMENT;
}

namespace
{
    // Parse a .NET-style version string ("M.m[.b[.r]]") into components. Major/minor default to 0,
    // build/revision to -1 (absent) so VersionString reproduces the original shape. Parsing stops at
    // the first non-digit/non-dot component; per-component values saturate at INT32_MAX. Non-throwing
    // and allocation-free — product versions are well-formed, but a malformed string must not throw.
    void ParseVersionString(const char* text, int32_t& major, int32_t& minor, int32_t& build, int32_t& revision)
    {
        int32_t parts[4] = { 0, 0, -1, -1 };
        if (text != nullptr)
        {
            const char* p = text;
            for (int idx = 0; idx < 4 && *p >= '0' && *p <= '9'; ++idx)
            {
                int64_t value = 0;
                while (*p >= '0' && *p <= '9')
                {
                    value = value * 10 + (*p - '0');
                    if (value > INT32_MAX)
                        value = INT32_MAX;
                    ++p;
                }
                parts[idx] = static_cast<int32_t>(value);
                if (*p != '.')
                    break;
                ++p; // consume the separator
            }
        }
        major = parts[0];
        minor = parts[1];
        build = parts[2];
        revision = parts[3];
    }

    // Register a freshly added version sensor as a lifecycle marker, mirroring managed
    // ProductVersionSensor: its "<version>" value is posted with a "Start: <dd/MM/yyyy HH:mm:ss>"
    // comment on every Start and a "Stop: <dd/MM/yyyy HH:mm:ss>" comment on every Stop (#1433).
    // Registration normally happens pre-Start (the agent adds sensors before Start), where the data
    // gate would drop a direct send — the collector emits the value from its Start transition instead.
    void RegisterVersionMarkerSensor(NativeCollector* impl, const std::shared_ptr<NativeSensor>& sensor, const char* version_text)
    {
        if (impl == nullptr || !sensor)
            return;

        int32_t major = 0, minor = 0, build = -1, revision = -1;
        ParseVersionString(version_text, major, minor, build, revision);

        const std::string value_json = "\"" + EscapeJson(VersionString(major, minor, build, revision)) + "\"";
        impl->RegisterVersionMarker(sensor->Path(), sensor->Type(), value_json);
    }
} // namespace

hsm_result_t hsm_collector_add_collector_monitoring_sensors(hsm_collector_t* collector)
{
    if (collector == nullptr)
        return HSM_RESULT_INVALID_ARGUMENT;

    const hsm_result_t result = AddGroup(collector, kCollectorGroup);

    // The collector knows its own compile-time version — emit it once so ".module/Collector version"
    // carries a value instead of registering empty. Re-registration is idempotent and returns the
    // existing handle (the group already registered it). Mirrors managed AddCollectorVersion.
    if (result == HSM_RESULT_OK)
    {
        hsm_default_sensor_params_t params = hsm_default_sensor_params_default();
        std::shared_ptr<NativeSensor> collector_version;
        if (collector->impl->AddDefaultSensor(HSM_DEFAULT_COLLECTOR_VERSION, &params, collector_version) == HSM_RESULT_OK)
        {
            // Report the native collector's OWN version (HSM_COLLECTOR_VERSION_STRING), independent of
            // the managed C# collector, the host application (e.g. the agent), and the server — each is
            // a distinct product with its own version. An explicit host override still wins if set.
            const std::string& override_ver = collector->impl->CollectorVersionOverride();
            const std::string version = override_ver.empty()
                                            ? std::string(HSM_COLLECTOR_VERSION_STRING)
                                            : override_ver;
            RegisterVersionMarkerSensor(collector->impl.get(), collector_version, version.c_str());
        }

        // Wire the Service alive heartbeat — the group registered it above but its value was never
        // posted (registered-but-empty); the self-monitor thread now posts it.
        collector->impl->CaptureCollectorMonitoringHandles();
    }

    return result;
}

hsm_result_t hsm_collector_add_all_queue_diagnostic_sensors(hsm_collector_t* collector)
{
    if (collector == nullptr)
        return HSM_RESULT_INVALID_ARGUMENT;

    const hsm_result_t result = AddGroup(collector, kQueueGroup);
    if (result == HSM_RESULT_OK)
        collector->impl->CaptureQueueDiagnosticHandles(); // wire the queue-stat values (were empty)

    return result;
}

hsm_result_t hsm_collector_add_all_computer_sensors(hsm_collector_t* collector)
{
    if (collector == nullptr)
        return HSM_RESULT_INVALID_ARGUMENT;

    hsm_result_t result = hsm_collector_add_system_monitoring_sensors(collector);
    if (result == HSM_RESULT_OK)
        result = hsm_collector_add_disk_monitoring_sensors(collector);
#if !defined(__linux__)
    // Managed UnixSensorsCollection.AddAllComputerSensors is system + disk only. The Windows OS
    // info, event-log and network-connection nodes are PDH/registry/EventLog-sourced: on Linux they
    // could never produce a value, so registering them would only plant permanently empty sensors in
    // the server tree (#1414). Windows behavior is unchanged.
    if (result == HSM_RESULT_OK)
        result = hsm_collector_add_windows_info_monitoring_sensors(collector);
    if (result == HSM_RESULT_OK)
        result = hsm_collector_add_all_network_sensors(collector);
#endif
#ifdef _WIN32
    // Best-effort: top-CPU and network speed require pre-Start setup; ignore errors when called
    // after Start (e.g. from a test that starts first, then adds sensors).
    if (result == HSM_RESULT_OK)
        hsm_collector_enable_top_cpu_sensors(collector, 10, 1.0, 60000);
    if (result == HSM_RESULT_OK)
        hsm_collector_enable_network_interface_speed_sensors(collector, 10000); // 10 s sample period
    if (result == HSM_RESULT_OK)
        collector->impl->EnableWindowsInfoSensors(60000); // Windows OS-info refresh: 60 s
#endif
    return result;
}

hsm_result_t hsm_collector_add_all_module_sensors(hsm_collector_t* collector, const char* product_version)
{
    if (collector == nullptr)
        return HSM_RESULT_INVALID_ARGUMENT;

    hsm_result_t result = hsm_collector_add_process_monitoring_sensors(collector);
    if (result == HSM_RESULT_OK)
        result = hsm_collector_add_collector_monitoring_sensors(collector);
    if (result == HSM_RESULT_OK)
        result = hsm_collector_add_all_queue_diagnostic_sensors(collector);
    if (result == HSM_RESULT_OK && product_version != nullptr && product_version[0] != '\0')
    {
        hsm_default_sensor_params_t params = hsm_default_sensor_params_default();
        params.product_version = product_version;
        std::shared_ptr<NativeSensor> sensor;
        result = collector->impl->AddDefaultSensor(HSM_DEFAULT_PRODUCT_VERSION, &params, sensor);

        // Emit the connected application's version + start time once so ".module/Version" carries a
        // value instead of registering empty. Mirrors managed ProductVersionSensor.StartAsync.
        if (result == HSM_RESULT_OK)
            RegisterVersionMarkerSensor(collector->impl.get(), sensor, product_version);
    }
    return result;
}

hsm_result_t hsm_collector_add_all_default_sensors(hsm_collector_t* collector, const char* product_version)
{
    if (collector == nullptr)
        return HSM_RESULT_INVALID_ARGUMENT;

    const hsm_result_t result = hsm_collector_add_all_computer_sensors(collector);
    return result == HSM_RESULT_OK ? hsm_collector_add_all_module_sensors(collector, product_version) : result;
}

hsm_result_t hsm_collector_enable_top_cpu_sensors(
    hsm_collector_t* collector,
    int32_t count,
    double min_percent,
    int32_t period_ms)
{
    if (collector == nullptr)
        return HSM_RESULT_INVALID_ARGUMENT;

    return collector->impl->EnableTopCpuSensors(count, min_percent, period_ms);
}

hsm_result_t hsm_collector_enable_network_interface_speed_sensors(
    hsm_collector_t* collector,
    int32_t period_ms)
{
    if (collector == nullptr)
        return HSM_RESULT_INVALID_ARGUMENT;

    return collector->impl->EnableNetworkInterfaceSpeedSensors(period_ms);
}

hsm_result_t hsm_collector_enable_tcp_connection_failure_rate_sensor(
    hsm_collector_t* collector,
    int32_t period_ms)
{
    if (collector == nullptr)
        return HSM_RESULT_INVALID_ARGUMENT;

    return collector->impl->EnableTcpConnectionFailureRateSensor(period_ms);
}

hsm_result_t hsm_collector_enable_service_status_monitoring(
    hsm_collector_t* collector,
    const char* service_name,
    int32_t scan_period_ms)
{
    if (collector == nullptr)
        return HSM_RESULT_INVALID_ARGUMENT;

    return collector->impl->EnableServiceStatusMonitoring(service_name, scan_period_ms);
}

hsm_result_t hsm_collector_set_metric_source_factory(
    hsm_collector_t* collector,
    hsm_metric_source_factory_fn factory,
    void* factory_user_data)
{
    if (collector == nullptr)
        return HSM_RESULT_INVALID_ARGUMENT;

    collector->impl->SetMetricSourceFactory(factory, factory_user_data);
    return HSM_RESULT_OK;
}

extern "C" hsm_result_t hsm_collector_set_metric_source_factory_ex(
    hsm_collector_t* collector,
    hsm_metric_source_factory_ex_fn factory,
    void* factory_user_data)
{
    if (collector == nullptr)
        return HSM_RESULT_INVALID_ARGUMENT;

    collector->impl->SetMetricSourceFactoryEx(factory, factory_user_data);
    return HSM_RESULT_OK;
}

// Test hook: drive the metric-source seam lifecycle (create -> read with recreate-on-error -> dispose)
// against the installed factory for `sensor_path`. Returns the number of OK samples written to
// out_values; *out_recreated receives how many times a READ_ERROR forced a dispose+recreate.
extern "C" int32_t hsm_collector_test_metric_source_binds(hsm_collector_t* collector, const char* sensor_path)
{
    if (collector == nullptr || collector->impl == nullptr || sensor_path == nullptr)
        return 0;

    return collector->impl->TestMetricSourceBinds(sensor_path);
}

extern "C" int32_t hsm_collector_test_drive_metric_source(
    hsm_collector_t* collector,
    const char* sensor_path,
    int32_t max_reads,
    double* out_values,
    int32_t* out_recreated)
{
    if (collector == nullptr || sensor_path == nullptr || max_reads < 0)
        return 0;
    return collector->impl->TestDriveMetricSource(sensor_path, max_reads, out_values, out_recreated);
}

// Test hook (#1426), deliberately NOT in the public header: a TimeSpan sensor driven by the
// installed metric-source factory, which is what the disk-space prediction catalog row is. The
// public surface has hsm_collector_create_metric_double_sensor for the double case; a custom
// TimeSpan metric sensor has no host use yet, so the conformance corpus reaches it through here
// rather than growing the ABI for a test.
extern "C" hsm_result_t hsm_collector_test_create_metric_timespan_sensor(
    hsm_collector_t* collector,
    const char* path,
    int64_t post_period_ms,
    hsm_sensor_t** out_sensor)
{
    if (post_period_ms <= 0)
    {
        if (out_sensor != nullptr)
            *out_sensor = nullptr;
        return HSM_RESULT_INVALID_ARGUMENT;
    }

    const auto result = CreateSensor(collector, path, HSM_SENSOR_TYPE_TIMESPAN, false, std::string{}, out_sensor);
    if (result == HSM_RESULT_OK && out_sensor != nullptr && *out_sensor != nullptr)
        (*out_sensor)->impl->MarkMetricCandidate(post_period_ms);
    return result;
}

// Test hook (#1428), deliberately NOT in the public header: a DoubleBar/IntBar sensor driven by the
// installed metric-source factory exactly like a default bar sensor (sample tick -> bar window ->
// partial posts), but with explicit short periods so the conformance corpus can observe the
// partial-post contract in real time. The catalog sensors use 5 min / 5 s / 15 s, which no
// wall-clock fixture can wait out. is_int selects IntBar (precision ignored) vs DoubleBar.
extern "C" hsm_result_t hsm_collector_test_create_sampled_bar_sensor(
    hsm_collector_t* collector,
    const char* path,
    int32_t is_int,
    int64_t bar_period_ms,
    int64_t bar_tick_ms,
    int64_t post_period_ms,
    int32_t precision,
    hsm_sensor_t** out_sensor)
{
    if (bar_tick_ms <= 0 || post_period_ms <= 0)
    {
        if (out_sensor != nullptr)
            *out_sensor = nullptr;
        return HSM_RESULT_INVALID_ARGUMENT;
    }

    const auto result = CreateBarSensor(
        collector, path, is_int != 0 ? HSM_SENSOR_TYPE_INT_BAR : HSM_SENSOR_TYPE_DOUBLE_BAR,
        bar_period_ms, post_period_ms, is_int != 0 ? 0 : precision, out_sensor);
    if (result == HSM_RESULT_OK && out_sensor != nullptr && *out_sensor != nullptr)
        (*out_sensor)->impl->MarkMetricCandidate(post_period_ms, bar_tick_ms);
    return result;
}

// ---- Table sensors (#1848) ----------------------------------------------------------------------------
//
// The handle holds the sensor (shared with the pipeline); the sensor holds only the pipeline's shared
// block, never the collector: an application thread in an add call can never become the collector's
// last owner, and once the collector is disposed every call on the handle is refused.
struct hsm_table_sensor_t
{
    std::shared_ptr<hsm::collector::tables::TableSensor> impl;
};

namespace
{
    // True when a struct of `struct_size` bytes (as the caller knows it) holds `field_end` bytes.
    bool Holds(size_t struct_size, size_t field_end)
    {
        return struct_size >= field_end;
    }
} // namespace

hsm_table_sensor_options_t hsm_table_sensor_options_default(void)
{
    hsm_table_sensor_options_t options{};
    options.struct_size = sizeof(hsm_table_sensor_options_t);
    options.description = nullptr;
    options.keep_history_ms = 0;
    options.sensor_location = 0;
    return options;
}

hsm_result_t hsm_collector_set_table_options(hsm_collector_t* collector, const hsm_table_options_t* options)
{
    if (collector == nullptr || options == nullptr || options->struct_size == 0)
        return HSM_RESULT_INVALID_ARGUMENT;

    try
    {
        // Only the bytes the caller says it has are read: a copy of them, the rest zero (the defaults).
        hsm_table_options_t copy{};
        std::memcpy(&copy, options, (std::min)(options->struct_size, sizeof copy));
        copy.struct_size = options->struct_size;
        return collector->impl->SetTableOptions(copy);
    }
    catch (...)
    {
        return HSM_RESULT_INTERNAL_ERROR;
    }
}

hsm_result_t hsm_collector_create_table_sensor(hsm_collector_t* collector, const char* path, const hsm_table_column_t* columns, size_t column_count, const hsm_table_sensor_options_t* options, hsm_table_sensor_t** out_sensor)
{
    if (out_sensor != nullptr)
        *out_sensor = nullptr;
    if (collector == nullptr)
        return HSM_RESULT_INVALID_ARGUMENT;

    try
    {
        auto& impl = *collector->impl;
        if (path == nullptr || out_sensor == nullptr)
            return impl.TableFail(HSM_RESULT_INVALID_ARGUMENT, "A table sensor needs a path and a place for its handle.");
        if (column_count > 0 && columns == nullptr)
            return impl.TableFail(HSM_RESULT_INVALID_ARGUMENT, "The columns of the table sensor are NULL.");

        std::string description;
        std::int64_t keep_history_ms = 0;
        bool at_product = false;
        if (options != nullptr)
        {
            const size_t size = options->struct_size;
            if (size == 0)
                return impl.TableFail(HSM_RESULT_INVALID_ARGUMENT, "hsm_table_sensor_options_t.struct_size is 0.");
            if (Holds(size, offsetof(hsm_table_sensor_options_t, description) + sizeof(options->description)) && options->description != nullptr)
                description = options->description;
            if (Holds(size, offsetof(hsm_table_sensor_options_t, keep_history_ms) + sizeof(options->keep_history_ms)))
                keep_history_ms = options->keep_history_ms;
            if (Holds(size, offsetof(hsm_table_sensor_options_t, sensor_location) + sizeof(options->sensor_location)))
            {
                if (options->sensor_location != 0 && options->sensor_location != 1)
                    return impl.TableFail(HSM_RESULT_INVALID_ARGUMENT, "sensor_location is 0 (Module) or 1 (Product).");
                at_product = options->sensor_location == 1;
            }
            if (keep_history_ms < 0)
                return impl.TableFail(HSM_RESULT_INVALID_ARGUMENT, "keep_history_ms is negative.");
        }

        std::vector<hsm::collector::tables::TableRegistrationColumn> list;
        list.reserve(column_count);
        for (size_t i = 0; i < column_count; ++i)
        {
            if (columns[i].name == nullptr)
                return impl.TableFail(HSM_RESULT_INVALID_ARGUMENT, "Column " + std::to_string(i) + " has no name.");
            const auto type = static_cast<int32_t>(columns[i].type);
            if (type != HSM_TABLE_COLUMN_INT64 && type != HSM_TABLE_COLUMN_DOUBLE)
                return impl.TableFail(HSM_RESULT_INVALID_ARGUMENT,
                                      std::string("Column '") + columns[i].name + "' has the type " + std::to_string(type) +
                                          "; a value column is HSM_TABLE_COLUMN_DOUBLE or HSM_TABLE_COLUMN_INT64.");
            list.push_back({ columns[i].name, static_cast<hsm::collector::tables::TableColumnType>(type) });
        }

        std::shared_ptr<hsm::collector::tables::TableSensor> sensor;
        const hsm_result_t result = impl.CreateTableSensor(path, list, description, keep_history_ms, at_product, sensor);
        if (result != HSM_RESULT_OK)
            return result;

        *out_sensor = new hsm_table_sensor_t{ std::move(sensor) };
        return HSM_RESULT_OK;
    }
    catch (...)
    {
        return HSM_RESULT_INTERNAL_ERROR;
    }
}

void hsm_table_sensor_release(hsm_table_sensor_t* sensor)
{
    delete sensor;
}

hsm_result_t hsm_table_sensor_add_row(hsm_table_sensor_t* sensor, int64_t time_unix_ns, const hsm_table_cell_t* cells, size_t cell_count, const uint8_t* nulls)
{
    if (sensor == nullptr || !sensor->impl || cells == nullptr || cell_count != sensor->impl->ColumnCount())
        return HSM_RESULT_INVALID_ARGUMENT;
    return sensor->impl->Add(&time_unix_ns, cells, nulls, 1);
}

hsm_result_t hsm_table_sensor_add_rows(hsm_table_sensor_t* sensor, const int64_t* times_unix_ns, const hsm_table_cell_t* cells, const uint8_t* nulls, size_t row_count, size_t* out_rows_taken)
{
    if (out_rows_taken != nullptr)
        *out_rows_taken = 0;
    if (sensor == nullptr || !sensor->impl)
        return HSM_RESULT_INVALID_ARGUMENT;
    if (row_count == 0)
        return HSM_RESULT_OK;
    if (times_unix_ns == nullptr || cells == nullptr)
        return HSM_RESULT_INVALID_ARGUMENT;

    const hsm_result_t result = sensor->impl->Add(times_unix_ns, cells, nulls, row_count);
    if (result == HSM_RESULT_OK && out_rows_taken != nullptr)
        *out_rows_taken = row_count;
    return result;
}

hsm_result_t hsm_table_sensor_get_stats(const hsm_table_sensor_t* sensor, hsm_table_sensor_stats_t* out)
{
    if (sensor == nullptr || !sensor->impl || out == nullptr || out->struct_size == 0)
        return HSM_RESULT_INVALID_ARGUMENT;

    const size_t size = out->struct_size;
    const auto& impl = *sensor->impl;
    if (Holds(size, offsetof(hsm_table_sensor_stats_t, state) + sizeof(out->state)))
        out->state = impl.State();
    if (Holds(size, offsetof(hsm_table_sensor_stats_t, rows_accepted) + sizeof(out->rows_accepted)))
        out->rows_accepted = impl.RowsAccepted();
    if (Holds(size, offsetof(hsm_table_sensor_stats_t, rows_dropped) + sizeof(out->rows_dropped)))
        out->rows_dropped = impl.RowsDropped();
    return HSM_RESULT_OK;
}

size_t hsm_table_sensor_state_reason(const hsm_table_sensor_t* sensor, char* buffer, size_t size)
{
    if (buffer != nullptr && size > 0)
        buffer[0] = '\0';
    if (sensor == nullptr || !sensor->impl)
        return 0;

    try
    {
        const std::string reason = sensor->impl->Reason();
        if (buffer != nullptr && size > 0)
        {
            const size_t copied = (std::min)(reason.size(), size - 1);
            std::memcpy(buffer, reason.data(), copied);
            buffer[copied] = '\0';
        }
        return reason.size();
    }
    catch (...)
    {
        return 0;
    }
}

const char* hsm_table_sensor_path(const hsm_table_sensor_t* sensor)
{
    if (sensor == nullptr || !sensor->impl)
        return nullptr;
    return sensor->impl->Path().c_str();
}

namespace hsm::collector::tables::test
{
    void InstallChannel(hsm_collector_t* collector, std::shared_ptr<ITableChannel> channel)
    {
        collector->impl->TestInstallTableChannel(std::move(channel));
    }

    void SetManualTick(hsm_collector_t* collector, bool manual)
    {
        collector->impl->TestSetManualTableTick(manual);
    }

    void RunTick(hsm_collector_t* collector)
    {
        if (auto* pipeline = collector->impl->TablePipelineForTests())
            pipeline->RunTickNow();
    }

    TablePipeline* Pipeline(hsm_collector_t* collector)
    {
        return collector->impl->TablePipelineForTests();
    }

    TableSensor* Sensor(hsm_table_sensor_t* sensor)
    {
        return sensor == nullptr ? nullptr : sensor->impl.get();
    }

    void SetBeforeCreateLock(hsm_collector_t* collector, std::function<void()> hook)
    {
        collector->impl->TestSetBeforeTableCreateLock(std::move(hook));
    }

    void ServiceChannelNow(hsm_collector_t* collector)
    {
        if (auto* pipeline = collector->impl->TablePipelineForTests())
            pipeline->ServiceChannelNow();
    }

#if defined(HSM_COLLECTOR_HTTP) && defined(HSM_COLLECTOR_TABLES)
    std::shared_ptr<SessionTableChannel> SessionChannel(hsm_collector_t* collector)
    {
        return collector->impl->TestSessionTableChannel();
    }

    void SetSessionChannelOptions(hsm_collector_t* collector, std::function<void(SessionTableChannelOptions&)> adjust)
    {
        collector->impl->TestSetSessionTableChannelOptions(std::move(adjust));
    }
#endif
} // namespace hsm::collector::tables::test

// ---- Large files (#1887) -----------------------------------------------------------------------------

struct hsm_large_file_watch_t
{
    std::shared_ptr<hsm::collector::large_files::WatchState> state;
};

struct hsm_large_file_t
{
    std::shared_ptr<hsm::collector::large_files::FileState> state;
};

namespace
{
    size_t CopyReason(const std::string& text, char* buffer, size_t size)
    {
        if (buffer != nullptr && size > 0)
        {
            const size_t count = (std::min)(text.size(), size - 1);
            std::memcpy(buffer, text.data(), count);
            buffer[count] = '\0';
        }
        return text.size();
    }
} // namespace

hsm_large_file_options_t hsm_large_file_options_default(void)
{
    hsm_large_file_options_t options;
    std::memset(&options, 0, sizeof options);
    options.struct_size = sizeof options;
    return options;
}

hsm_result_t hsm_collector_set_data_folder(hsm_collector_t* collector, const char* folder)
{
    if (collector == nullptr)
        return HSM_RESULT_INVALID_ARGUMENT;
    try
    {
        return collector->impl->SetDataFolder(folder);
    }
    catch (...)
    {
        return HSM_RESULT_INTERNAL_ERROR;
    }
}

hsm_result_t hsm_collector_watch_large_files(hsm_collector_t* collector, const char* sensor_path, const char* folder, const char* mask,
                                             const hsm_large_file_options_t* options, hsm_large_file_watch_t** out_watch)
{
    if (out_watch != nullptr)
        *out_watch = nullptr;
    if (collector == nullptr)
        return HSM_RESULT_INVALID_ARGUMENT;
    try
    {
        std::shared_ptr<hsm::collector::large_files::WatchState> watch;
        const hsm_result_t result = collector->impl->WatchLargeFiles(sensor_path, folder, mask, options, watch);
        if (result == HSM_RESULT_OK && out_watch != nullptr)
            *out_watch = new hsm_large_file_watch_t{ std::move(watch) };
        return result;
    }
    catch (...)
    {
        return HSM_RESULT_INTERNAL_ERROR;
    }
}

hsm_result_t hsm_large_file_watch_get_stats(const hsm_large_file_watch_t* watch, hsm_large_file_watch_stats_t* out)
{
    if (watch == nullptr || out == nullptr || out->struct_size == 0)
        return HSM_RESULT_INVALID_ARGUMENT;
    hsm_large_file_watch_stats_t stats;
    std::memset(&stats, 0, sizeof stats);
    stats.struct_size = (std::min)(out->struct_size, sizeof stats);
    stats.state = static_cast<hsm_large_file_watch_state_t>(watch->state->state.load());
    stats.files_stored = watch->state->files_stored.load();
    stats.files_not_sent = watch->state->files_not_sent.load();
    std::memcpy(out, &stats, (std::min)(out->struct_size, sizeof stats));
    return HSM_RESULT_OK;
}

size_t hsm_large_file_watch_state_reason(const hsm_large_file_watch_t* watch, char* buffer, size_t size)
{
    if (watch == nullptr)
        return CopyReason(std::string(), buffer, size);
    try
    {
        return CopyReason(watch->state->Reason(), buffer, size);
    }
    catch (...)
    {
        return CopyReason(std::string(), buffer, size);
    }
}

void hsm_large_file_watch_release(hsm_large_file_watch_t* watch)
{
    if (watch == nullptr)
        return;
    auto& state = *watch->state;
    state.released.store(true);
    state.state.store(HSM_LARGE_FILE_WATCH_STOPPED);
    if (state.shared)
        state.shared->Cut(state.id);
    delete watch;
}

hsm_result_t hsm_collector_send_large_file(hsm_collector_t* collector, const char* sensor_path, const char* file_path, const hsm_large_file_options_t* options,
                                           hsm_large_file_t** out_file)
{
    if (out_file != nullptr)
        *out_file = nullptr;
    if (collector == nullptr)
        return HSM_RESULT_INVALID_ARGUMENT;
    try
    {
        std::shared_ptr<hsm::collector::large_files::FileState> file;
        const hsm_result_t result = collector->impl->SendLargeFile(sensor_path, file_path, options, file);
        if (result == HSM_RESULT_OK && out_file != nullptr)
            *out_file = new hsm_large_file_t{ std::move(file) };
        return result;
    }
    catch (...)
    {
        return HSM_RESULT_INTERNAL_ERROR;
    }
}

hsm_result_t hsm_large_file_get_result(const hsm_large_file_t* file, hsm_large_file_result_t* out)
{
    if (file == nullptr || out == nullptr || out->struct_size == 0)
        return HSM_RESULT_INVALID_ARGUMENT;
    hsm_large_file_result_t result;
    std::memset(&result, 0, sizeof result);
    result.struct_size = (std::min)(out->struct_size, sizeof result);
    result.outcome = static_cast<hsm_large_file_outcome_t>(file->state->outcome.load());
    result.source_deleted = file->state->source_deleted.load();
    const int64_t ticks = result.outcome == HSM_LARGE_FILE_STORED ? file->state->stored_ticks.load() : 0;
    result.stored_time_unix_ns = ticks > 0 && ticks < INT64_MAX / 100 ? ticks * 100 : 0;
    std::memcpy(out, &result, (std::min)(out->struct_size, sizeof result));
    return HSM_RESULT_OK;
}

size_t hsm_large_file_reason(const hsm_large_file_t* file, char* buffer, size_t size)
{
    if (file == nullptr)
        return CopyReason(std::string(), buffer, size);
    try
    {
        const int outcome = file->state->outcome.load();
        return CopyReason(outcome == HSM_LARGE_FILE_PENDING || outcome == HSM_LARGE_FILE_STORED ? std::string() : file->state->Reason(), buffer, size);
    }
    catch (...)
    {
        return CopyReason(std::string(), buffer, size);
    }
}

void hsm_large_file_cancel(hsm_large_file_t* file)
{
    if (file == nullptr)
        return;
    auto& state = *file->state;
    state.Cancel("cancelled by the application");
    if (state.shared)
        state.shared->Cut(state.id);
}

void hsm_large_file_release(hsm_large_file_t* file)
{
    delete file;
}

namespace hsm::collector::large_files::test
{
    LargeFiles* Of(hsm_collector_t* collector)
    {
        return collector->impl->LargeFilesFor(true);
    }

    void ScanNow(hsm_collector_t* collector)
    {
        if (auto* files = collector->impl->LargeFilesFor(false))
            files->ScanNowForTests();
    }

    void OnWait(hsm_collector_t* collector, std::function<void(const std::string& what, std::int64_t ms)> hook)
    {
        collector->impl->LargeFilesFor(true)->on_wait_for_tests = std::move(hook);
    }

    void AdjustConnection(hsm_collector_t* collector, std::function<void(FileConnectionOptions&)> adjust)
    {
#if defined(HSM_COLLECTOR_LARGE_FILES)
        collector->impl->large_file_connection_for_tests_ = std::move(adjust);
#else
        (void)collector;
        (void)adjust;
#endif
    }

    bool UploaderAlive(hsm_collector_t* collector)
    {
        auto* files = collector->impl->LargeFilesFor(false);
        return files != nullptr && files->UploaderAliveForTests();
    }

    void OnFinish(hsm_collector_t* collector, std::function<void(const std::string& phase)> hook)
    {
        collector->impl->LargeFilesFor(true)->on_finish_for_tests = std::move(hook);
    }

    std::uint64_t RouteCopies(hsm_collector_t* collector)
    {
        return collector->impl->RouteCopiesForTests();
    }

    std::size_t RoutedWaiting(hsm_collector_t* collector)
    {
        auto* files = collector->impl->LargeFilesFor(false);
        return files != nullptr ? files->RoutedWaitingForTests() : 0;
    }

    void BeforeWorkerStop(hsm_collector_t* collector, std::function<void()> hook)
    {
        collector->impl->before_worker_stop_for_tests_ = std::move(hook);
    }
} // namespace hsm::collector::large_files::test
