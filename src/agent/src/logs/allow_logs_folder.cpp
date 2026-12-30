// hsm-agent --allow-logs-folder (#2118 part 7): see allow_logs_folder.hpp.

#include "agent/allow_logs_folder.hpp"

#include <hsm_agent_logs.h>
#include <nlohmann/json.hpp>

#include <fstream>
#include <sstream>

namespace hsm::agent::vector
{
    namespace fs = std::filesystem;

    namespace
    {
        std::string Utf8(const fs::path& path) { return path.u8string(); }

        // A string the Rust library returned, freed.
        std::string Take(char* text)
        {
            std::string out = text != nullptr ? text : "";
            hsm_logs_free(text);
            return out;
        }

        // The policy file's text: "{}" when there is none (the defaults).
        bool ReadPolicy(const fs::path& path, std::string& text, std::string& error)
        {
            std::error_code ec;
            if (!fs::exists(path, ec))
            {
                text = "{}";
                return true;
            }
            std::ifstream in(path, std::ios::binary);
            if (!in)
            {
                error = "cannot read " + Utf8(path) + "; nothing was changed";
                return false;
            }
            std::ostringstream content;
            content << in.rdbuf();
            text = content.str();
            return true;
        }
    } // namespace

    bool AllowLogsFolder(const std::wstring& folder, const AllowLogsFolderOptions& options, std::vector<std::string>& out,
                         std::string& error)
    {
        const fs::path policy_file = options.program_data / L"HSM" / L"logs-policy.json";
        std::string text;
        if (!ReadPolicy(policy_file, text, error))
            return false;

        char* failure = nullptr;
        const std::string answer = Take(hsm_logs_allow_read_root(text.c_str(), Utf8(options.program_data).c_str(),
                                                                 Utf8(fs::path(folder)).c_str(), &failure));
        if (failure != nullptr)
        {
            error = Take(failure);
            return false;
        }
        nlohmann::json edit;
        try
        {
            edit = nlohmann::json::parse(answer);
        }
        catch (const std::exception& e)
        {
            error = std::string("the policy edit answered something unreadable: ") + e.what();
            return false;
        }
        const fs::path root = fs::u8path(edit.value("folder", std::string()));
        if (!edit.value("added", false))
        {
            out.push_back("'" + Utf8(root) + "' is already allowed: it is under '" + edit.value("coveredBy", std::string()) +
                          "' of readRoots in " + Utf8(policy_file) + "; nothing to do");
            return true;
        }

        // Vector's read first: readRoots then never names a folder Vector cannot read.
        if (!GrantVectorRead(root, options.stop_at, options.how, out, error))
            return false;
        if (!ReplacePolicyFile(policy_file, edit.value("policy", std::string()), options.how, error))
        {
            error += "; HsmVector's read access was granted, readRoots is unchanged";
            return false;
        }
        out.push_back("added '" + Utf8(root) + "' to readRoots in " + Utf8(policy_file) +
                      "; the agent reads it again within 30 s, nothing to restart");
        return true;
    }

    bool AllowSystemLog(const AllowLogsFolderOptions& options, std::vector<std::string>& out, std::string& error)
    {
        const fs::path policy_file = options.program_data / L"HSM" / L"logs-policy.json";
        std::string text;
        if (!ReadPolicy(policy_file, text, error))
            return false;

        char* failure = nullptr;
        const std::string edited =
            Take(hsm_logs_allow_system_log(text.c_str(), Utf8(options.program_data).c_str(), &failure));
        if (failure != nullptr)
        {
            error = Take(failure);
            return false;
        }
        if (edited.empty())
        {
            out.push_back("the system log is already allowed in " + Utf8(policy_file) + "; nothing to do");
            return true;
        }
        if (!ReplacePolicyFile(policy_file, edited, options.how, error))
        {
            error += "; nothing was changed";
            return false;
        }
        out.push_back("the Event Log channels System and Application are in eventLogChannels of " + Utf8(policy_file) +
                      "; the agent reads it again within 30 s, nothing to restart");
        return true;
    }
} // namespace hsm::agent::vector
