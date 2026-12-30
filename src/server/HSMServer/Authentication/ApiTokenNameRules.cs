using System;

namespace HSMServer.Authentication
{
    // The product rules of an API token's permanent name and its note (#2246,
    // ADR-0028). The name is a segment of the self-monitoring tree path, so beyond
    // the storage bound it must be placeable there: no '/' (the path separator —
    // the name would split into levels), no '\' and no tab (the server refuses
    // every value under such a path — BaseUpdateRequest.TryCheckRequest — so the
    // token's usage would never be recorded and nothing would say so), no leading
    // dot (the tree draws dot-prefixed nodes as service nodes — which also covers
    // the all-dot forms "." and ".."). Other control characters are neutralized by
    // the manager's Sanitize before a name is stored. ApiTokenNameRulesTests pins
    // that every accepted name makes a path the server accepts. The manager
    // enforces the rules as the hard gate inside its create path; the profile
    // controller repeats them for a friendly error.
    public static class ApiTokenNameRules
    {
        public const int MaxNameLength = 100;

        public const int MaxNoteLength = 200;

        // How the MODEL compares two names: trimmed, case-insensitive — names that
        // differ only in case are one name (the ChatNameValidator.IsTaken
        // comparison, #1829). The usage TREE compares spellings exactly: see
        // IApiTokenManager.HasLiveTokenNamed.
        public const StringComparison NameComparison = StringComparison.OrdinalIgnoreCase;


        // Whether a SANITIZED name (control characters neutralized, trimmed — the
        // manager's Sanitize shape) is a valid permanent name. `problem` names the
        // first broken rule in words a user can act on.
        public static bool IsValidName(string sanitizedName, out string problem)
        {
            problem = null;

            if (string.IsNullOrEmpty(sanitizedName))
                problem = "it is blank";
            else if (sanitizedName.Length > MaxNameLength)
                problem = $"it is longer than {MaxNameLength} characters";
            else if (!IsPathSafe(sanitizedName))
                problem = sanitizedName[0] == '.'
                    ? "it starts with a dot"
                    : $"it contains '{FirstUnplaceableChar(sanitizedName)}'";

            return problem is null;
        }

        // The tree-path half of the rules alone, for a name that already comes from
        // a stored record: a row whose boot migration write failed still carries
        // its pre-name free text in Name, which never went through these rules.
        public static bool IsPathSafe(string name)
        {
            if (string.IsNullOrEmpty(name) || name[0] == '.')
                return false;

            foreach (var c in name)
                if (c == '/' || c == '\\' || c == '\t')
                    return false;

            return true;
        }

        private static char FirstUnplaceableChar(string name)
        {
            foreach (var c in name)
                if (c == '/' || c == '\\' || c == '\t')
                    return c;

            return name[0];
        }
    }
}
