// The logs of the other products this host serves (#2118 part 6c-2): see other_products.hpp.

#include "agent/other_products.hpp"

#include <hsm_agent_logs.h>
#include <nlohmann/json.hpp>

#include <chrono>
#include <exception>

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

        // The library's answer, parsed; false with `error`. `failure` is read only after the call that fills
        // it has run (the order of argument evaluation is unspecified).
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

        // Whether `text` is UTF-8 as the library reads it (no lone surrogates, no overlong forms).
        bool IsUtf8(const std::string& text)
        {
            try
            {
                (void)json(text).dump();
                return true;
            }
            catch (const json::exception&)
            {
                return false;
            }
        }

        std::string Hex(const std::string& bytes)
        {
            static const char kDigits[] = "0123456789abcdef";
            std::string out;
            out.reserve(bytes.size() * 2);
            for (const char c : bytes)
            {
                const auto byte = static_cast<unsigned char>(c);
                out.push_back(kDigits[byte >> 4]);
                out.push_back(kDigits[byte & 0x0f]);
            }
            return out;
        }

        Reading ReadingOf(const ProductKeysReport& report)
        {
            Reading reading;
            reading.path = kOtherProductsPath;
            reading.type = Reading::Type::String;
            reading.string_value = report.value;
            reading.error = report.error;
            return reading;
        }
    } // namespace

    ProductGetFn MakeCollectorConfigurationFetch(hc::CollectorOptions options)
    {
        // Only the address, the port and the TLS settings matter: no headers, no directives, not the agent's key.
        options.extra_request_headers.clear();
        options.on_server_directive = nullptr;
        WipeSecret(options.access_key);
        return [options](const std::string& key, const std::function<bool()>& cancel) -> Answer {
            hc::CollectorOptions mine = options;
            mine.access_key = key;
            try
            {
                hc::Collector collector(mine);
                WipeSecret(mine.access_key);
                return GetThroughCollector(collector.handle(), kAdditionalPath, kMaxBytes, cancel);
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

    OtherProducts::OtherProducts(fs::path keys_file, fs::path handover_dir, std::string own_key, KeyGetFn check,
                                 ProductGetFn get, LogFn log)
        : dir_(std::move(handover_dir)), own_key_(own_key), get_(std::move(get)), log_(log),
          keys_(std::move(keys_file), std::move(own_key), std::move(check), log,
                [this](const std::string& bytes, const ProductKeysReport& report) { Checked(bytes, report); })
    {
        char* failure = nullptr;
        const std::string dir = dir_.u8string();
        handle_ = hsm_logs_shipper_open(dir.c_str(), &failure);
        Owned why(failure);
        if (handle_ == nullptr)
            Report("open", "the other products are not shipped: " +
                               (failure != nullptr ? why.str() : std::string("no reason given")));
    }

    OtherProducts::~OtherProducts()
    {
        Stop();
        hsm_logs_shipper_close(handle_);
        handle_ = nullptr;
        WipeSecret(own_key_);
        WipeSecret(bytes_);
    }

    void OtherProducts::Start()
    {
        std::lock_guard<std::mutex> lock(mutex_);
        if (thread_.joinable() || stop_ || handle_ == nullptr)
            return;
        // Rule 6: without the thread the other products are not shipped; the rest runs on.
        try
        {
            thread_ = std::thread([this] { Run(); });
        }
        catch (const std::exception& e)
        {
            RoundReport(std::string("the other products are not shipped: their thread cannot start: ") + e.what());
        }
    }

    void OtherProducts::Stop()
    {
        stopping_->store(true);
        {
            std::lock_guard<std::mutex> lock(mutex_);
            stop_ = true;
        }
        cv_.notify_all();
        if (thread_.joinable() && thread_.get_id() != std::this_thread::get_id())
            thread_.join();
    }

    void OtherProducts::Run()
    {
        for (;;)
        {
            {
                std::unique_lock<std::mutex> wait(mutex_);
                cv_.wait_for(wait, std::chrono::milliseconds(kOtherProductsTickMs), [this] { return stop_ || round_now_; });
                if (stop_)
                    return;
            }
            try
            {
                Round();
            }
            catch (const std::exception& e)
            {
                RoundReport(std::string("a round failed: ") + e.what());
            }
            catch (...)
            {
                RoundReport("a round failed");
            }
        }
    }

    void OtherProducts::Checked(const std::string& bytes, const ProductKeysReport& report)
    {
        checked_now_ = true;
        report_.reset();
        if (!report.no_file)
            report_ = report;
        {
            std::lock_guard<std::mutex> lock(mutex_);
            ever_checked_ = true;
            round_now_ = true;
            WipeSecret(bytes_);
            bytes_ = bytes;
            served_ = report.served;
            complete_ = report.complete;
        }
        cv_.notify_all();
    }

    bool OtherProducts::Round()
    {
        if (handle_ == nullptr)
            return false;
        std::string bytes;
        std::vector<std::pair<int, std::string>> served;
        bool complete = false;
        {
            std::lock_guard<std::mutex> lock(mutex_);
            if (!ever_checked_ || stop_)
                return false;
            if (!round_now_ && hsm_logs_shipper_due(handle_) == 0)
                return false;
            round_now_ = false;
            bytes = bytes_;
            served = served_;
            complete = complete_;
        }

        // The keys of the products served, read from the file by line, as the check read them.
        std::vector<KeyLine> keys;
        std::string parse_error;
        if (!served.empty() && !ParseProductKeys(bytes, own_key_, keys, parse_error))
            keys.clear();
        json input = { { "served", json::array() }, { "complete", complete }, { "answers", json::array() } };
        const auto stopping = stopping_;
        const std::function<bool()> cancel = [stopping] { return stopping->load(); };
        for (const auto& [line, product] : served)
        {
            input["served"].push_back({ { "line", line }, { "product", product } });
            Answer answer;
            const KeyLine* key = nullptr;
            for (const auto& candidate : keys)
                if (candidate.line == line)
                    key = &candidate;
            if (key == nullptr)
                answer.error = parse_error.empty() ? "the key is not in the file any more" : "the keys are not read: " + parse_error;
            else
            {
                try
                {
                    answer = get_ ? get_(key->key, cancel) : Answer{};
                    if (!get_)
                        answer.error = "no fetch";
                }
                catch (const std::exception& e)
                {
                    answer = Answer{};
                    answer.error = std::string("the fetch failed: ") + e.what();
                }
            }
            if (Stopping())
            {
                // A round cut short hands nothing over: what is in effect stays.
                WipeSecret(bytes);
                return false;
            }
            if (!answer.ok)
                input["answers"].push_back({ { "line", line }, { "error", answer.error } });
            else if (IsUtf8(answer.body))
                input["answers"].push_back({ { "line", line }, { "status", answer.status }, { "body", answer.body } });
            else
                input["answers"].push_back({ { "line", line }, { "status", answer.status }, { "bodyHex", Hex(answer.body) } });
        }
        keys.clear();

        std::string text;
        try
        {
            text = input.dump();
        }
        catch (const std::exception& e)
        {
            WipeSecret(bytes);
            RoundReport(std::string("a round's answers cannot be handed to the library: ") + e.what());
            return false;
        }
        char* failure = nullptr;
        json out;
        std::string error;
        const bool ok = Call(hsm_logs_shipper_round(handle_, text.c_str(), bytes.data(), bytes.size(),
                                                    own_key_.empty() ? nullptr : own_key_.c_str(), &failure),
                             failure, out, error);
        WipeSecret(bytes);
        if (!ok)
        {
            RoundReport("a round failed: " + error);
            return true;
        }
        RoundReport("");
        try
        {
            if (log_)
                for (const auto& line : out.at("log"))
                    log_(line.at("level").get<std::string>() == "info" ? hc::LogLevel::Info : hc::LogLevel::Error,
                         line.at("text").get<std::string>());
            if (out.at("handed").get<bool>())
                handed_.store(true);
        }
        catch (const std::exception& e)
        {
            RoundReport(std::string("a round's answer is unreadable: ") + e.what());
        }
        rounds_.fetch_add(1);
        return true;
    }

    bool OtherProducts::TakeHanded()
    {
        return handed_.exchange(false);
    }

    std::optional<Reading> OtherProducts::Step(std::uint64_t now_ms, const std::string& status)
    {
        checked_now_ = false;
        (void)keys_.Step(now_ms);
        const bool check_due = checked_now_;
        // No file after a value was posted: say so rather than leave the last value standing.
        std::optional<ProductKeysReport> report = report_;
        if (!report && posted_)
        {
            report = ProductKeysReport{};
            report->value = "serves no other product";
        }
        if (!report)
            return std::nullopt;
        const std::uint64_t rounds = rounds_.load();
        if (!check_due && posted_ && status == last_status_ && rounds == seen_rounds_)
            return std::nullopt;
        last_status_ = status;
        seen_rounds_ = rounds;
        const auto combined = With(*report, status).value_or(*report);
        if (!check_due && posted_ && *posted_ == combined)
            return std::nullopt;
        posted_ = combined;
        if (log_ && !(logged_ && *logged_ == combined))
            log_(combined.error ? hc::LogLevel::Error : hc::LogLevel::Info,
                 std::string("product logs: Other products: ") + combined.value);
        logged_ = combined;
        return ReadingOf(combined);
    }

    std::optional<ProductKeysReport> OtherProducts::With(const ProductKeysReport& report, const std::string& status)
    {
        if (handle_ == nullptr)
            return std::nullopt;
        std::string text;
        try
        {
            text = json{ { "value", report.value }, { "error", report.error } }.dump();
        }
        catch (const std::exception& e)
        {
            Report("report", std::string("the state of each product is not reported: ") + e.what());
            return std::nullopt;
        }
        char* failure = nullptr;
        json out;
        std::string error;
        if (!Call(hsm_logs_shipper_report(handle_, text.c_str(), status.empty() ? nullptr : status.c_str(), &failure),
                  failure, out, error))
        {
            Report("report", "the state of each product is not reported: " + error);
            return std::nullopt;
        }
        try
        {
            ProductKeysReport combined = report;
            combined.value = out.at("value").get<std::string>();
            combined.error = out.at("error").get<bool>();
            Report("report", "");
            return combined;
        }
        catch (const std::exception& e)
        {
            Report("report", std::string("the state of each product is unreadable: ") + e.what());
            return std::nullopt;
        }
    }

    void OtherProducts::Report(const std::string& what, const std::string& error)
    {
        auto& last = failures_[what];
        if (!error.empty() && last != error && log_)
            log_(hc::LogLevel::Error, "product logs: " + error);
        last = error;
    }

    void OtherProducts::RoundReport(const std::string& error)
    {
        std::lock_guard<std::mutex> lock(log_mutex_);
        if (!error.empty() && round_failure_ != error && log_)
            log_(hc::LogLevel::Error, "product logs: " + error);
        round_failure_ = error;
    }
} // namespace hsm::agent::logs
