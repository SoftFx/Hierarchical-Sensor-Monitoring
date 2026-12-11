#pragma once

/// @file
/// @brief The keys of other products on this host (#2118 part 6a, "one agent, many products"). Windows-only.
///
/// The host's administrator lists the access keys of the other products this agent may serve in
/// `%ProgramData%\HSM Agent\product-keys.txt`, one key per line (`hsm-agent --add-product-key` adds one).
/// The file sits beside `config.json`, which holds the agent's own key, in the folder only SYSTEM and the
/// Administrators may open (`ApplyAgentDirectoryDacl`, re-applied at every start): the same protection as the
/// agent's own key. The agent (LocalSystem) reads it; nobody else on the host can.
///
/// While product logs are on, the worker checks every key against the server (`GET /api/agent/key` with that
/// key as `Key`, through a collector made for the check with the agent's own options and never started) at
/// start, every hour, after 5 minutes when a check got no answer, and when the file changes, and posts
/// `Product logs/Other products`: `serves also: <product>, ...`, then `a key in <file> line N: <problem>`. The
/// parsing, the judgement of the answers and the text are the shared Rust code's (`hsm_logs_product_keys_*`),
/// the Linux agent's too. No key is ever logged or posted. The products the keys serve are shipped by
/// other_products.hpp (#2118 part 6c-2), which also posts the value with each product's state.

#include "agent/product_logs.hpp"

#include <cstdint>
#include <filesystem>
#include <functional>
#include <optional>
#include <string>
#include <utility>
#include <vector>

namespace hsm::agent::logs
{
    /// The server's key check.
    inline constexpr const char* kProductKeysPath = "/api/agent/key";
    /// The longest answer of it read.
    inline constexpr std::size_t kProductKeyAnswerBytes = std::size_t{ 16 } << 10;
    /// The sensor.
    inline constexpr const char* kOtherProductsPath = "Product logs/Other products";
    /// How often the file is looked at, the keys checked again when nothing changed, and how soon a check
    /// that got no answer is tried again.
    inline constexpr std::uint64_t kProductKeysLookMs = 60 * 1000;
    inline constexpr std::uint64_t kProductKeysCheckMs = 60 * 60 * 1000;
    inline constexpr std::uint64_t kProductKeysRetryMs = 5 * 60 * 1000;

    /// `%ProgramData%\HSM Agent\product-keys.txt`.
    std::filesystem::path ProductKeysFile();

    /// Overwrite a string that held a key, then clear it.
    void WipeSecret(std::string& text);

    /// One key of the file; the key is overwritten when it goes.
    struct KeyLine
    {
        int line = 0;
        std::string key;
        KeyLine() = default;
        KeyLine(int l, std::string k) : line(l), key(std::move(k)) {}
        KeyLine(const KeyLine&) = default;
        KeyLine& operator=(const KeyLine&) = default;
        ~KeyLine() { WipeSecret(key); }
    };

    /// The answer of one key's check.
    struct KeyAnswer
    {
        int line = 0;
        Answer answer;
    };

    /// The value of `Product logs/Other products`, and what the check found to ship.
    struct ProductKeysReport
    {
        std::string value;
        bool error = false;
        bool retry_soon = false;
        /// The products whose logs the agent ships (#2118 part 6c-2), by the line of their key: the first key
        /// of each product that may send logs.
        std::vector<std::pair<int, std::string>> served;
        /// The check said something final of every key of the file: a product no key serves any more goes.
        bool complete = false;
        /// There is no file: no value is posted unless one was before.
        bool no_file = false;

        bool operator==(const ProductKeysReport& other) const
        {
            return value == other.value && error == other.error;
        }
    };

    // --- The library (hsm_agent_logs.h), without exceptions ---------------------------------------------

    /// The keys of `bytes` to check (`own_key`: the agent's, which the file must not hold).
    bool ParseProductKeys(const std::string& bytes, const std::string& own_key, std::vector<KeyLine>& out,
                          std::string& error);
    /// The report of the file `shown`, read as `bytes` (or not read: `file_problem`), with one answer per key.
    std::optional<ProductKeysReport> ReportProductKeys(const std::string& shown, const std::string& bytes,
                                                       const std::string& own_key, const std::string& file_problem,
                                                       const std::vector<KeyAnswer>& answers, std::string& error);

    struct AddedKey
    {
        bool added = false;
        int line = 0;
        /// The new file (when added).
        std::string text;
        ~AddedKey() { WipeSecret(text); }
    };
    /// `existing` with `key` added on a line of its own; false with a message that never holds the key.
    bool AddProductKey(const std::string& existing, const std::string& key, const std::string& own_key, AddedKey& out,
                       std::string& error);

    /// `hsm-agent --add-product-key`'s edit: `key` added to `file` (created when missing), replaced through a
    /// temporary file in the same folder, so the file keeps the folder's protection (`ApplyAgentDirectoryDacl`;
    /// the caller applies it first). A file that is a link or a folder is refused. `out` gets what was done, with
    /// line numbers only; false with a message that never holds the key.
    bool AddProductKeyToFile(const std::filesystem::path& file, const std::string& key, const std::string& own_key,
                             std::vector<std::string>& out, std::string& error);

    // --- The check -----------------------------------------------------------------------------------------

    using KeyGetFn = std::function<Answer(const std::string& key)>;
    /// A round of checks ended: the file as read (empty: none, or not read) and its report.
    using CheckedFn = std::function<void(const std::string& bytes, const ProductKeysReport& report)>;

    /// The real check: a collector with `options` (the agent's: address, port, TLS) and `key`, never started,
    /// one GET of `kProductKeysPath`. `cancel` (may be empty) ends a transfer within about a second.
    KeyGetFn MakeCollectorKeyCheck(hsm::collector::CollectorOptions options, std::function<bool()> cancel);

    /// The worker's part: at most one look at the file per `kProductKeysLookMs`, at most one key checked per
    /// step (a check blocks for up to the request timeout, and passes must go on), the reading when a round of
    /// checks ends. Runs on the worker's thread only.
    class ProductKeys
    {
    public:
        /// `checked` (may be empty) is called at the end of every round of checks, on this thread, before the
        /// file's bytes are wiped (the other products' shipping, other_products.hpp).
        ProductKeys(std::filesystem::path file, std::string own_key, KeyGetFn get, LogFn log, CheckedFn checked = {});
        ~ProductKeys();
        ProductKeys(const ProductKeys&) = delete;
        ProductKeys& operator=(const ProductKeys&) = delete;

        /// One step; the reading to post when a round ended (nullopt otherwise).
        std::optional<Reading> Step(std::uint64_t now_ms);

    private:
        void Begin(std::uint64_t now_ms, std::string bytes, std::string file_problem, std::size_t digest);
        std::optional<Reading> Finish(std::uint64_t now_ms);

        std::filesystem::path file_;
        std::string shown_;
        std::string own_key_;
        KeyGetFn get_;
        LogFn log_;
        CheckedFn checked_fn_;

        std::optional<std::uint64_t> next_look_;
        std::optional<std::uint64_t> next_check_;
        /// The digest of what the last round read (nullopt: no file then), and whether a round ever ran.
        std::optional<std::size_t> checked_;
        bool ran_ = false;
        bool posted_ = false;

        // The round under way.
        bool in_round_ = false;
        std::string bytes_;
        std::string file_problem_;
        std::vector<KeyLine> keys_;
        std::size_t next_key_ = 0;
        std::vector<KeyAnswer> answers_;
    };
} // namespace hsm::agent::logs
