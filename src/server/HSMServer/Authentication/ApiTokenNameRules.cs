using System;

namespace HSMServer.Authentication
{
    // The product rules of an API token's permanent name and its note (#2246,
    // ADR-0028). The name is a segment of the self-monitoring tree path, so beyond
    // the storage bound it must be path-safe: no '/' (a path separator), no leading
    // dot (the tree draws dot-prefixed nodes as service nodes — which also covers the
    // all-dot forms "." and ".."). The manager enforces the rules as the hard gate
    // inside its create path; the profile controller repeats them for a friendly
    // error. Names are compared like chat names (#1829): trimmed, case-insensitive.
    public static class ApiTokenNameRules
    {
        public const int MaxNameLength = 100;

        public const int MaxNoteLength = 200;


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
                problem = sanitizedName[0] == '.' ? "it starts with a dot" : "it contains '/'";

            return problem is null;
        }

        // The tree-path half of the rules alone, for a name that already comes from a
        // stored record: a row whose boot migration write failed still carries its
        // pre-name free text in Name, which never went through these rules.
        public static bool IsPathSafe(string name) =>
            !string.IsNullOrEmpty(name) && name[0] != '.' && !name.Contains('/');

        public static bool SameName(string a, string b) =>
            string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    }
}
