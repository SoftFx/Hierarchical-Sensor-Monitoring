#pragma once

/// @file
/// @brief The logs of the other products this host serves (#2118 part 6c-2). Windows-only.
///
/// The keys of other products (product_keys.hpp) name the products this agent serves besides its own. For each,
/// the agent fetches that product's configuration with that product's own key (`GET
/// /api/agent/log-configuration?platform=windows&as=additional`, through a collector made for the request with
/// the agent's options and never started; the agent's own key is never sent), right after every key check and
/// every 60 s plus up to 15 s of jitter, and hands what it got to the pass in `additional-configurations.json`
/// beside its own handover. The pass applies them beside the own configuration with the Linux agent's rules: a
/// product Vector refuses is refused alone, a product no longer served goes with its logins and read positions.
///
/// The rules of the rounds (what a failure keeps, a renamed product, a restart, the redaction, the handover's
/// 4 MiB) are the shared Rust code's (`hsm_logs_shipper_*`), the Linux agent's too; the agent only makes the
/// GETs. They run on a thread of their own, so a slow server never holds up the worker's passes and posts; the
/// worker runs a pass as soon as a round changed the handover.
///
/// `Product logs/Other products` says after the keys' report what became of each product (`; <product>:
/// applied <version>`, or why not), product names only, never a key.

#include "agent/product_keys.hpp"
#include "agent/product_logs.hpp"

#include <atomic>
#include <condition_variable>
#include <cstdint>
#include <filesystem>
#include <functional>
#include <map>
#include <memory>
#include <mutex>
#include <optional>
#include <string>
#include <thread>
#include <utility>
#include <vector>

namespace hsm::agent::logs
{
    /// The configuration of another product, asked for with its key.
    inline constexpr const char* kAdditionalPath = "/api/agent/log-configuration?platform=windows&as=additional";
    /// How often the thread looks whether a round is due.
    inline constexpr std::uint64_t kOtherProductsTickMs = 1000;

    /// One GET with another product's key; `cancel` ends a transfer within about a second.
    using ProductGetFn = std::function<Answer(const std::string& key, const std::function<bool()>& cancel)>;

    /// The real GET: a collector with `options` (the agent's: address, port, TLS) and the product's key, never
    /// started, one GET of `kAdditionalPath`, at most `kMaxBytes`.
    ProductGetFn MakeCollectorConfigurationFetch(hsm::collector::CollectorOptions options);

    /// The keys' check and the shipping of what they serve, as the worker drives them.
    class OtherProducts : public OtherProductsSource
    {
    public:
        /// `handover_dir`: the folder of the own handover. `own_key`: the agent's, kept out of every text.
        OtherProducts(std::filesystem::path keys_file, std::filesystem::path handover_dir, std::string own_key,
                      KeyGetFn check, ProductGetFn get, LogFn log);
        ~OtherProducts() override;
        OtherProducts(const OtherProducts&) = delete;
        OtherProducts& operator=(const OtherProducts&) = delete;

        /// Starts the rounds' thread (a test drives `Round` itself instead).
        void Start() override;
        /// Stops it: a GET under way is cancelled, the round it was in hands nothing over.
        void Stop() override;
        std::optional<Reading> Step(std::uint64_t now_ms, const std::string& status) override;
        bool TakeHanded() override;

        /// One round when one is due (after a key check, or its period passed); true when one ran.
        bool Round();

    private:
        void RoundReport(const std::string& error);
        void Run();
        void Checked(const std::string& bytes, const ProductKeysReport& report);
        std::optional<ProductKeysReport> With(const ProductKeysReport& report, const std::string& status);
        void Report(const std::string& what, const std::string& error);
        bool Stopping() const { return stopping_->load(); }

        std::filesystem::path dir_;
        std::string own_key_;
        ProductGetFn get_;
        LogFn log_;
        ProductKeys keys_;
        hsm_logs_shipper_t* handle_ = nullptr;

        // The keys' last report (worker thread): nullopt before a check and while there is no file.
        std::optional<ProductKeysReport> report_;
        bool checked_now_ = false;
        std::optional<ProductKeysReport> posted_;
        std::optional<ProductKeysReport> logged_;
        std::string last_status_;
        std::uint64_t seen_rounds_ = 0;
        std::map<std::string, std::string> failures_;

        // What the next round works from (guarded by mutex_).
        std::mutex mutex_;
        std::condition_variable cv_;
        bool stop_ = false;
        bool ever_checked_ = false;
        bool round_now_ = false;
        std::string bytes_;
        std::vector<std::pair<int, std::string>> served_;
        bool complete_ = false;
        std::thread thread_;

        std::shared_ptr<std::atomic<bool>> stopping_ = std::make_shared<std::atomic<bool>>(false);
        std::atomic<bool> handed_{ false };
        std::atomic<std::uint64_t> rounds_{ 0 };
        // The rounds' log lines, written on the rounds' thread.
        std::mutex log_mutex_;
        std::string round_failure_;
    };
} // namespace hsm::agent::logs
