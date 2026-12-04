#ifndef _CRT_SECURE_NO_WARNINGS
#define _CRT_SECURE_NO_WARNINGS
#endif

#include "agent/version.hpp"

#include <cstdio>

namespace hsm::agent
{
    namespace
    {
        struct SemVer
        {
            int major = 0, minor = 0, patch = 0;
            bool ok = false;
        };

        // The leading "major.minor.patch" of the text; anything after it is not looked at.
        SemVer ParseVersion(const std::string& s)
        {
            SemVer v;
            if (std::sscanf(s.c_str(), "%d.%d.%d", &v.major, &v.minor, &v.patch) == 3)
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

        return (order > 0 || allow_downgrade) ? UpdateVerdict::Install : UpdateVerdict::Older;
    }
} // namespace hsm::agent
