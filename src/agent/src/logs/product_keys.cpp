// The keys of other products on this host (#2118 part 6a): see product_keys.hpp.

#include "agent/product_keys.hpp"

#include "agent/paths.hpp"

#include <hsm_agent_logs.h>
#include <nlohmann/json.hpp>

#include <algorithm>
#include <exception>
#include <utility>

#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#ifndef NOMINMAX
#define NOMINMAX
#endif
#include <windows.h>

namespace hsm::agent::logs
{
    namespace hc = hsm::collector;
    namespace fs = std::filesystem;
    using json = nlohmann::json;

    namespace
    {
        // A string the library returned, overwritten and freed by the library when it goes.
        struct Owned
        {
            char* text = nullptr;
            explicit Owned(char* t) : text(t) {}
            ~Owned() { hsm_logs_free(text); }
            Owned(const Owned&) = delete;
            Owned& operator=(const Owned&) = delete;
            std::string str() const { return text != nullptr ? std::string(text) : std::string(); }
        };

        const char* OrNull(const std::string& text) { return text.empty() ? nullptr : text.c_str(); }

        // The keys file, at most one byte past the library's 16 KiB (it reports a larger file as such), read
        // into one buffer of its final size: a growing buffer, or a stream's, would leave keys where it was.
        // False when it cannot be opened or read (`out` is then empty).
        bool ReadKeysFile(const std::wstring& path, std::string& out)
        {
            constexpr std::size_t kMost = (std::size_t{ 16 } << 10) + 1;
            WipeSecret(out);
            HANDLE handle = CreateFileW(path.c_str(), GENERIC_READ, FILE_SHARE_READ, nullptr, OPEN_EXISTING,
                                        FILE_FLAG_OPEN_REPARSE_POINT, nullptr);
            if (handle == INVALID_HANDLE_VALUE)
                return false;
            LARGE_INTEGER size{};
            bool ok = GetFileSizeEx(handle, &size) != 0;
            if (ok)
            {
                out.resize(static_cast<std::size_t>(std::min<long long>(size.QuadPart, static_cast<long long>(kMost))));
                std::size_t done = 0;
                while (ok && done < out.size())
                {
                    DWORD read = 0;
                    ok = ReadFile(handle, out.data() + done, static_cast<DWORD>(out.size() - done), &read, nullptr) != 0;
                    if (ok && read == 0)
                        break;
                    done += read;
                }
                if (ok)
                    out.resize(done);
                else
                    WipeSecret(out);
            }
            CloseHandle(handle);
            return ok;
        }

        // Every string of a parsed answer that held keys overwritten, then the answer dropped.
        void WipeJsonStrings(json& value)
        {
            if (value.is_string())
                WipeSecret(value.get_ref<std::string&>());
            else if (value.is_structured())
                for (auto& item : value)
                    WipeJsonStrings(item);
            value = nullptr;
        }

        // The library's answer, parsed; false with `error` (the library's, or why it does not parse).
        // `failure` is taken by reference: it is read only after the call that fills it has run (the order
        // in which arguments are evaluated is unspecified, and MSVC goes right to left).
        bool Call(char* answer, char*& failure, json& out, std::string& error)
        {
            Owned text(answer);
            Owned why(failure);
            if (answer == nullptr)
            {
                error = failure != nullptr ? why.str() : std::string("no reason given");
                return false;
            }
            try
            {
                out = json::parse(text.text);
                return true;
            }
            catch (const std::exception& e)
            {
                error = std::string("the library answered something unreadable: ") + e.what();
                return false;
            }
        }
    } // namespace

    fs::path ProductKeysFile()
    {
        return fs::path(ProgramDataAgentDir()) / L"product-keys.txt";
    }

    void WipeSecret(std::string& text)
    {
        if (!text.empty())
            SecureZeroMemory(text.data(), text.size());
        text.clear();
    }

    bool ParseProductKeys(const std::string& bytes, const std::string& own_key, std::vector<KeyLine>& out,
                          std::string& error)
    {
        out.clear();
        char* failure = nullptr;
        json parsed;
        if (!Call(hsm_logs_product_keys_parse(bytes.data(), bytes.size(), OrNull(own_key), &failure), failure, parsed,
                  error))
            return false;
        bool ok = true;
        try
        {
            for (auto& entry : parsed.at("keys"))
            {
                auto& key = entry.at("key").get_ref<std::string&>();
                out.emplace_back(entry.at("line").get<int>(), key);
                // The parsed JSON held the keys too: overwritten before it goes.
                WipeSecret(key);
            }
        }
        catch (const std::exception& e)
        {
            error = std::string("the parsed keys are unreadable: ") + e.what();
            out.clear();
            ok = false;
        }
        WipeJsonStrings(parsed);
        return ok;
    }

    std::optional<ProductKeysReport> ReportProductKeys(const std::string& shown, const std::string& bytes,
                                                       const std::string& own_key, const std::string& file_problem,
                                                       const std::vector<KeyAnswer>& answers, std::string& error)
    {
        json input = { { "file", shown }, { "answers", json::array() } };
        if (!file_problem.empty())
            input["fileProblem"] = file_problem;
        for (const auto& [line, answer] : answers)
        {
            if (answer.ok)
                input["answers"].push_back({ { "line", line }, { "status", answer.status }, { "body", answer.body } });
            else
                input["answers"].push_back({ { "line", line }, { "error", answer.error } });
        }
        // Bodies from the network may not be UTF-8: replaced, never thrown.
        const std::string text = input.dump(-1, ' ', false, json::error_handler_t::replace);
        char* failure = nullptr;
        json report;
        if (!Call(hsm_logs_product_keys_report(text.c_str(), bytes.data(), bytes.size(), OrNull(own_key), &failure),
                  failure, report, error))
            return std::nullopt;
        try
        {
            ProductKeysReport out{ report.at("value").get<std::string>(), report.at("error").get<bool>(),
                                   report.at("retrySoon").get<bool>() };
            for (const auto& served : report.at("served"))
                out.served.emplace_back(served.at("line").get<int>(), served.at("product").get<std::string>());
            out.complete = report.at("complete").get<bool>();
            return out;
        }
        catch (const std::exception& e)
        {
            error = std::string("the report is unreadable: ") + e.what();
            return std::nullopt;
        }
    }

    bool AddProductKey(const std::string& existing, const std::string& key, const std::string& own_key, AddedKey& out,
                       std::string& error)
    {
        char* failure = nullptr;
        json added;
        if (!Call(hsm_logs_product_keys_add(existing.data(), existing.size(), key.c_str(), OrNull(own_key), &failure),
                  failure, added, error))
            return false;
        bool ok = true;
        try
        {
            out.added = added.at("added").get<bool>();
            out.line = added.at("line").get<int>();
            if (out.added)
                out.text = added.at("text").get<std::string>();
        }
        catch (const std::exception& e)
        {
            error = std::string("the edit is unreadable: ") + e.what();
            ok = false;
        }
        // The new file (every key in it) was in the JSON too.
        WipeJsonStrings(added);
        return ok;
    }

    bool AddProductKeyToFile(const fs::path& file, const std::string& key, const std::string& own_key,
                             std::vector<std::string>& out, std::string& error)
    {
        const std::wstring path = file.wstring();
        const std::string shown = file.u8string();
        std::string existing;
        const DWORD attributes = GetFileAttributesW(path.c_str());
        if (attributes != INVALID_FILE_ATTRIBUTES)
        {
            if ((attributes & FILE_ATTRIBUTE_REPARSE_POINT) != 0 || (attributes & FILE_ATTRIBUTE_DIRECTORY) != 0)
            {
                error = shown + " is not a plain file (a link or a folder); nothing was changed";
                return false;
            }
            if (!ReadKeysFile(path, existing))
            {
                error = "cannot read " + shown + "; nothing was changed";
                return false;
            }
        }
        AddedKey added;
        const bool ok = AddProductKey(existing, key, own_key, added, error);
        WipeSecret(existing);
        if (!ok)
            return false;
        if (!added.added)
        {
            out.push_back("the key is already on line " + std::to_string(added.line) + " of " + shown + "; nothing to do");
            return true;
        }

        // A temporary file of its own in the same folder: it takes the folder's inherited DACL, and the
        // replace is one rename. A stale one is never reused.
        const fs::path temp = fs::path(file).concat(L".add-product-key.tmp");
        DeleteFileW(temp.c_str());
        HANDLE handle = CreateFileW(temp.c_str(), GENERIC_WRITE, 0, nullptr, CREATE_NEW, FILE_ATTRIBUTE_NORMAL, nullptr);
        if (handle == INVALID_HANDLE_VALUE)
        {
            error = "cannot create " + temp.u8string() + " (error " + std::to_string(GetLastError()) + "); nothing was changed";
            return false;
        }
        DWORD written = 0;
        const BOOL wrote = WriteFile(handle, added.text.data(), static_cast<DWORD>(added.text.size()), &written, nullptr) &&
                           written == added.text.size() && FlushFileBuffers(handle);
        const DWORD write_error = GetLastError();
        CloseHandle(handle);
        if (!wrote)
        {
            DeleteFileW(temp.c_str());
            error = "cannot write " + temp.u8string() + " (error " + std::to_string(write_error) + "); nothing was changed";
            return false;
        }
        if (!MoveFileExW(temp.c_str(), path.c_str(), MOVEFILE_REPLACE_EXISTING | MOVEFILE_WRITE_THROUGH))
        {
            const DWORD move_error = GetLastError();
            DeleteFileW(temp.c_str());
            error = "cannot replace " + shown + " (error " + std::to_string(move_error) + "); nothing was changed";
            return false;
        }
        out.push_back("added the key on line " + std::to_string(added.line) + " of " + shown +
                      "; the agent checks it within a minute, nothing to restart");
        return true;
    }

    KeyGetFn MakeCollectorKeyCheck(hc::CollectorOptions options, std::function<bool()> cancel)
    {
        // Only the address, the port and the TLS settings matter: no headers, no directives, not the agent's key.
        options.extra_request_headers.clear();
        options.on_server_directive = nullptr;
        WipeSecret(options.access_key);
        return [options, cancel](const std::string& key) -> Answer {
            hc::CollectorOptions mine = options;
            mine.access_key = key;
            try
            {
                hc::Collector collector(mine);
                WipeSecret(mine.access_key);
                return GetThroughCollector(collector.handle(), kProductKeysPath, kProductKeyAnswerBytes, cancel);
            }
            catch (const std::exception& e)
            {
                WipeSecret(mine.access_key);
                Answer failed;
                failed.error = e.what();
                return failed;
            }
        };
    }

    // --- The worker's part -------------------------------------------------------------------------------

    ProductKeys::ProductKeys(fs::path file, std::string own_key, KeyGetFn get, LogFn log, CheckedFn checked)
        : file_(std::move(file)), shown_(file_.u8string()), own_key_(std::move(own_key)), get_(std::move(get)),
          log_(std::move(log)), checked_fn_(std::move(checked))
    {
    }

    ProductKeys::~ProductKeys()
    {
        WipeSecret(own_key_);
        WipeSecret(bytes_);
    }

    std::optional<Reading> ProductKeys::Step(std::uint64_t now_ms)
    {
        if (in_round_)
        {
            if (next_key_ < keys_.size())
            {
                const KeyLine& key = keys_[next_key_++];
                Answer answer;
                try
                {
                    answer = get_ ? get_(key.key) : Answer{};
                    if (!get_)
                        answer.error = "no check";
                }
                catch (const std::exception& e)
                {
                    answer = Answer{};
                    answer.error = std::string("the check failed: ") + e.what();
                }
                answers_.push_back({ key.line, std::move(answer) });
            }
            return next_key_ >= keys_.size() ? Finish(now_ms) : std::nullopt;
        }

        if (next_look_ && now_ms < *next_look_)
            return std::nullopt;
        next_look_ = now_ms + kProductKeysLookMs;

        const std::wstring path = file_.wstring();
        std::optional<std::size_t> digest;
        std::string bytes;
        std::string problem;
        const DWORD attributes = GetFileAttributesW(path.c_str());
        if (attributes != INVALID_FILE_ATTRIBUTES)
        {
            if ((attributes & FILE_ATTRIBUTE_REPARSE_POINT) != 0 || (attributes & FILE_ATTRIBUTE_DIRECTORY) != 0)
                problem = "is not a plain file (a link or a folder): no key is read";
            else if (!ReadKeysFile(path, bytes))
                problem = "cannot be read: no key is read";
            digest = std::hash<std::string>{}(problem.empty() ? bytes : problem);
        }

        const bool due = !ran_ || digest != checked_ || (next_check_ && now_ms >= *next_check_);
        if (!due)
        {
            WipeSecret(bytes);
            return std::nullopt;
        }
        if (!digest)
        {
            // No file: no value; the file gone after a value was posted says so.
            ran_ = true;
            checked_ = std::nullopt;
            next_check_ = now_ms + kProductKeysCheckMs;
            if (checked_fn_)
            {
                // No key, and that is final: every other product goes.
                ProductKeysReport none;
                none.value = "serves no other product";
                none.complete = true;
                none.no_file = true;
                checked_fn_(std::string(), none);
            }
            if (!posted_)
                return std::nullopt;
            Reading reading;
            reading.path = kOtherProductsPath;
            reading.type = Reading::Type::String;
            reading.string_value = "serves no other product";
            return reading;
        }
        Begin(now_ms, std::move(bytes), std::move(problem), *digest);
        return keys_.empty() ? Finish(now_ms) : std::nullopt;
    }

    void ProductKeys::Begin(std::uint64_t now_ms, std::string bytes, std::string file_problem, std::size_t digest)
    {
        (void)now_ms;
        ran_ = true;
        checked_ = digest;
        in_round_ = true;
        bytes_ = std::move(bytes);
        file_problem_ = std::move(file_problem);
        keys_.clear();
        answers_.clear();
        next_key_ = 0;
        if (!file_problem_.empty())
            return;
        std::string error;
        if (!ParseProductKeys(bytes_, own_key_, keys_, error))
        {
            file_problem_ = "cannot be read: " + error;
            keys_.clear();
        }
    }

    std::optional<Reading> ProductKeys::Finish(std::uint64_t now_ms)
    {
        in_round_ = false;
        std::string error;
        const auto report = ReportProductKeys(shown_, bytes_, own_key_, file_problem_, answers_, error);
        if (report && checked_fn_)
            checked_fn_(bytes_, *report);
        WipeSecret(bytes_);
        keys_.clear();
        answers_.clear();
        next_check_ = now_ms + (report && report->retry_soon ? kProductKeysRetryMs : kProductKeysCheckMs);
        if (!report)
        {
            if (log_)
                log_(hc::LogLevel::Error, "product logs: the keys of other products are not reported: " + error);
            return std::nullopt;
        }
        // The value, with each product's state, is logged where it is posted (other_products.hpp).
        posted_ = true;
        Reading reading;
        reading.path = kOtherProductsPath;
        reading.type = Reading::Type::String;
        reading.string_value = report->value;
        reading.error = report->error;
        return reading;
    }
} // namespace hsm::agent::logs
