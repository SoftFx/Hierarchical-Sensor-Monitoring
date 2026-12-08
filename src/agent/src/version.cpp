#ifndef _CRT_SECURE_NO_WARNINGS
#define _CRT_SECURE_NO_WARNINGS
#endif

#include "agent/version.hpp"

#include <limits>

namespace hsm::agent
{
    namespace
    {
        struct SemVer
        {
            int major = 0, minor = 0, patch = 0;
            bool ok = false;
        };

        // The number that starts at `at` in `s`: digits only, no sign. False when none starts there,
        // or when it would not fit an int (no version has such a part).
        bool Number(const std::string& s, std::size_t& at, int& value)
        {
            std::size_t i = at;
            int number = 0;
            for (; i < s.size() && s[i] >= '0' && s[i] <= '9'; ++i)
            {
                const int digit = s[i] - '0';
                if (number > (std::numeric_limits<int>::max() - digit) / 10)
                    return false;
                number = number * 10 + digit;
            }
            if (i == at)
                return false;
            at = i;
            value = number;
            return true;
        }

        // The text as "major.minor.patch", and nothing else but whitespace around it: three numbers
        // of digits. A pre-release ("0.6.8-rc1") is not a release: taken for its number, it would be
        // installed as 0.6.8, and the release itself then judged "already up to date". An agent is
        // versioned x.y.z and nothing else (the release lane checks its tag against
        // project(HsmAgent VERSION)), so a text that is not that is not an agent's version.
        SemVer ParseVersion(const std::string& s)
        {
            SemVer v;
            const auto first = s.find_first_not_of(" \t\r\n");
            if (first == std::string::npos)
                return v;
            std::size_t at = first;
            if (Number(s, at, v.major) && at + 1 < s.size() && s[at] == '.' && Number(s, ++at, v.minor) && at + 1 < s.size() && s[at] == '.' &&
                Number(s, ++at, v.patch) && s.find_first_not_of(" \t\r\n", at) == std::string::npos)
                v.ok = true;
            return v;
        }

        // Negative, zero or positive: `a` before, at or after `b`.
        int Compare(const SemVer& a, const SemVer& b)
        {
            if (a.major != b.major)
                return a.major < b.major ? -1 : 1;
            if (a.minor != b.minor)
                return a.minor < b.minor ? -1 : 1;
            if (a.patch != b.patch)
                return a.patch < b.patch ? -1 : 1;
            return 0;
        }
    } // namespace

    UpdateVerdict JudgeUpdate(const std::string& offered, const std::string& installed, bool allow_downgrade)
    {
        const SemVer offered_version = ParseVersion(offered);
        const SemVer installed_version = ParseVersion(installed);
        if (!offered_version.ok || !installed_version.ok)
            return UpdateVerdict::Unreadable;

        const int order = Compare(offered_version, installed_version);
        if (order == 0)
            return UpdateVerdict::UpToDate;

        // Before the flag has a say (#2117): an offered version under the floor is never installed.
        if (Compare(offered_version, ParseVersion(kOldestInstallableVersion)) < 0)
            return UpdateVerdict::BelowFloor;

        return (order > 0 || allow_downgrade) ? UpdateVerdict::Install : UpdateVerdict::Older;
    }
} // namespace hsm::agent
