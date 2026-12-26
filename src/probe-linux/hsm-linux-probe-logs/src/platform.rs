//! The host's path rules (#2040, part W2): Linux and Windows agents share this crate, and each
//! reads paths its own way.
//!
//! The flavor is a runtime value, not a `cfg`: the Linux CI checks the Windows golden host
//! configuration with the Windows rules, and the Windows agent could check a Linux one. Paths are
//! compared as text (their encoded bytes), never through `std::path`, whose rules are the build
//! host's:
//!
//! * [`PathFlavor::Posix`] — `/` separates; [`is_under`] compares component by component exactly
//!   as `Path::starts_with` does on Unix (repeated `/` and an interior `.` are no component);
//! * [`PathFlavor::Windows`] — `\` and `/` separate; a path is absolute only with a drive letter
//!   (`C:\Logs`); [`is_under`] compares components without ASCII case. Only what names one file in
//!   one way is plain ([`is_plain_absolute`]): no UNC or device path, no alternate data stream, no
//!   part Windows rewrites (trailing dots or spaces), no 8.3 short name, no device name.
//!
//! The Windows folder and mask rules mirror the server's `WindowsPaths` (`check_windows_folder`,
//! `check_windows_mask`) and its Event Log checks (`check_channel`, `check_event_query`), message
//! for message, so that the server never sends what the agent refuses.

use std::path::{Path, PathBuf};

/// How the host spells paths.
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub enum PathFlavor {
    /// Linux.
    #[default]
    Posix,
    /// Windows: drive letters, `\` or `/`, names compared without case.
    Windows,
}

impl PathFlavor {
    /// The flavor of the system this build runs on.
    pub const fn native() -> PathFlavor {
        if cfg!(windows) {
            PathFlavor::Windows
        } else {
            PathFlavor::Posix
        }
    }

    /// The separator this crate writes.
    pub const fn separator(self) -> char {
        match self {
            PathFlavor::Posix => '/',
            PathFlavor::Windows => '\\',
        }
    }

    /// A byte that separates components.
    pub const fn is_separator(self, byte: u8) -> bool {
        match self {
            PathFlavor::Posix => byte == b'/',
            PathFlavor::Windows => byte == b'/' || byte == b'\\',
        }
    }
}

/// What differs between the hosts besides the path rules: the conventional root of product logs
/// (ADR-0026: what a `file` source with `root: convention` reads, and the default read and
/// deletion root) and where the host's policy file is, for the messages that name it.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct Platform {
    pub flavor: PathFlavor,
    pub conventional_root: PathBuf,
    /// The folder the agent writes its own log to: read by default beside the conventional root,
    /// for the agent's own product only, and never deleted in.
    pub agent_logs: PathBuf,
    pub policy_file: String,
    /// Docker's containers folder and the copies of its compressed files, as Vector sees them
    /// (`crate::docker_files`); a Windows agent reads no containers.
    pub containers: PathBuf,
    pub unpacked: PathBuf,
}

impl Platform {
    /// The Linux agent: `/var/log/hsm`, `/etc/hsm-linux-probe/logs-policy.json`.
    pub fn linux() -> Platform {
        Platform {
            flavor: PathFlavor::Posix,
            conventional_root: PathBuf::from(crate::policy::CONVENTIONAL_ROOT),
            agent_logs: PathBuf::from(crate::policy::AGENT_LOGS),
            policy_file: crate::policy::DEFAULT_PATH.to_string(),
            containers: PathBuf::from(crate::policy::DOCKER_CONTAINERS),
            unpacked: PathBuf::from("/var/lib/hsm-vector/shared/unpacked"),
        }
    }

    /// The Windows agent, under `program_data` (`%ProgramData%`, `C:\ProgramData` on most hosts):
    /// `<program_data>\HSM\logs` and `<program_data>\HSM\logs-policy.json`.
    ///
    /// `program_data` comes from the environment, so it is checked as a source's folder is: a
    /// drive-letter folder of plain names (no `..`, 8.3 short name or non-ASCII name). The
    /// conventional root is a read and deletion root by default, and every pattern of a
    /// `convention` source starts with it.
    pub fn windows(program_data: &str) -> Result<Platform, String> {
        let base = join(program_data, "HSM", PathFlavor::Windows);
        let conventional_root = join(&base, "logs", PathFlavor::Windows);
        check_windows_folder(&conventional_root)
            .map_err(|error| format!("%ProgramData% '{program_data}': {error}"))?;
        if !is_plain_absolute(Path::new(&conventional_root), PathFlavor::Windows) {
            return Err(format!(
                "%ProgramData% '{program_data}' is not a plain drive-letter folder"
            ));
        }
        Ok(Platform {
            flavor: PathFlavor::Windows,
            conventional_root: PathBuf::from(conventional_root),
            agent_logs: PathBuf::from(join(program_data, r"HSM Agent\logs", PathFlavor::Windows)),
            policy_file: join(&base, "logs-policy.json", PathFlavor::Windows),
            containers: PathBuf::new(),
            unpacked: PathBuf::new(),
        })
    }
}

impl Default for Platform {
    fn default() -> Self {
        Platform::linux()
    }
}

/// `relative` below `base`, with one separator between them.
pub fn join(base: &str, relative: &str, flavor: PathFlavor) -> String {
    if base
        .as_bytes()
        .last()
        .is_some_and(|byte| flavor.is_separator(*byte))
    {
        format!("{base}{relative}")
    } else {
        format!("{base}{}{relative}", flavor.separator())
    }
}

fn bytes(path: &Path) -> &[u8] {
    path.as_os_str().as_encoded_bytes()
}

/// `C:` followed by a separator or nothing: the length of the drive part, 2.
fn drive(text: &[u8], flavor: PathFlavor) -> Option<usize> {
    match text {
        [letter, b':'] if letter.is_ascii_alphabetic() => Some(2),
        [letter, b':', next, ..] if letter.is_ascii_alphabetic() && flavor.is_separator(*next) => {
            Some(2)
        }
        _ => None,
    }
}

/// The components of a path as `Path::components` makes them on Unix: the root as `/`, no empty
/// part, no `.` but a leading one of a relative path.
fn posix_components(text: &[u8]) -> Vec<&[u8]> {
    let absolute = text.first() == Some(&b'/');
    let mut out: Vec<&[u8]> = Vec::new();
    if absolute {
        out.push(b"/");
    }
    for (index, part) in text.split(|byte| *byte == b'/').enumerate() {
        if part.is_empty() {
            continue;
        }
        if part == b"." {
            if !absolute && index == 0 {
                out.push(part);
            }
            continue;
        }
        out.push(part);
    }
    out
}

/// The components of a drive-letter path: the drive (`C:`) and every non-empty name.
fn windows_components(text: &[u8]) -> Option<Vec<&[u8]>> {
    drive(text, PathFlavor::Windows)?;
    Some(
        text.split(|byte| PathFlavor::Windows.is_separator(*byte))
            .filter(|part| !part.is_empty())
            .collect(),
    )
}

/// `path` is `root` or below it, component by component (not as text). Windows: both must be
/// drive-letter paths, and names are compared without ASCII case.
pub fn is_under(path: &Path, root: &Path, flavor: PathFlavor) -> bool {
    match flavor {
        PathFlavor::Posix => {
            let path = posix_components(bytes(path));
            let root = posix_components(bytes(root));
            path.len() >= root.len() && path.iter().zip(&root).all(|(a, b)| a == b)
        }
        PathFlavor::Windows => {
            let (Some(path), Some(root)) = (
                windows_components(bytes(path)),
                windows_components(bytes(root)),
            ) else {
                return false;
            };
            path.len() >= root.len()
                && path
                    .iter()
                    .zip(&root)
                    .all(|(a, b)| a.eq_ignore_ascii_case(b))
        }
    }
}

/// How many components `path` has, as [`is_under`] counts them (the root or the drive is one).
pub fn component_count(path: &Path, flavor: PathFlavor) -> usize {
    match flavor {
        PathFlavor::Posix => posix_components(bytes(path)).len(),
        PathFlavor::Windows => windows_components(bytes(path)).map_or(0, |parts| parts.len()),
    }
}

/// `path` is absolute and names one file in one way.
///
/// * Posix: starts with `/` and has no `.`, `..` or empty component. Checked on the text:
///   `Path::components` drops an interior `.` silently.
/// * Windows: a drive-letter path (`C:\` alone too) whose every name is a plain Windows name:
///   not empty, `.` or `..`; no control character, `<`, `>`, `"`, `|` or `:`; not ending with a
///   dot or a space; no 8.3 short name (`~` and a digit); no device name. A UNC or device path
///   (`\\server\share`, `\\?\`) is not.
pub fn is_plain_absolute(path: &Path, flavor: PathFlavor) -> bool {
    match flavor {
        PathFlavor::Posix => {
            let Some(text) = path.to_str() else {
                return false;
            };
            let Some(rest) = text.strip_prefix('/') else {
                return false;
            };
            rest.is_empty()
                || rest
                    .split('/')
                    .all(|part| !part.is_empty() && part != "." && part != "..")
        }
        PathFlavor::Windows => {
            let Some(text) = path.to_str() else {
                return false;
            };
            let raw = text.as_bytes();
            if drive(raw, flavor).is_none() || raw.len() < 3 {
                return false;
            }
            let rest = &text[3..];
            rest.is_empty()
                || rest
                    .split(['\\', '/'])
                    .all(|part| plain_windows_name(part).is_ok())
        }
    }
}

/// One name of a Windows path, as a file is named (wildcards are ordinary characters here).
fn plain_windows_name(part: &str) -> Result<(), String> {
    if matches!(part, "" | "." | "..") {
        return Err("no empty, '.' or '..' part".into());
    }
    if part
        .chars()
        .any(|c| (c as u32) < 0x20 || c as u32 == 0x7f || FORBIDDEN.contains(&c))
    {
        return Err(format!(
            "the part '{part}' has a character Windows does not allow in a name (<, >, \", | or a control character)"
        ));
    }
    if part.contains(':') {
        return Err(format!(
            "the part '{part}' names an alternate data stream (':' only after the drive letter)"
        ));
    }
    rewritten_or_alias(part)
}

/// Trailing dots or spaces, an 8.3 short name, a device name: a name Windows reads as another.
fn rewritten_or_alias(part: &str) -> Result<(), String> {
    if part.ends_with('.') || part.ends_with(' ') {
        return Err(format!(
            "the part '{part}' ends with a dot or a space (Windows drops them, so it names another file)"
        ));
    }
    if is_short_name(part) {
        return Err(format!(
            "the part '{part}' is an 8.3 short name ('~' and a digit): use the long name"
        ));
    }
    if is_device_name(part.trim_end_matches(' ')) {
        return Err(format!(
            "the part '{part}' is a reserved device name (CON, PRN, AUX, NUL, COM1-9, LPT1-9)"
        ));
    }
    Ok(())
}

// --- The server's WindowsPaths, rule for rule. ---------------------------------------------------

/// The longest folder path a Windows source names.
pub const MAX_WINDOWS_PATH: usize = 1024;
/// Characters Windows refuses in a name (besides the separators and `:`).
const FORBIDDEN: [char; 4] = ['<', '>', '"', '|'];
/// Wildcards of a mask.
const WILDCARDS: [char; 6] = ['*', '?', '[', ']', '{', '}'];

/// `~` and a digit (`PROGRA~1`, `LOGFIL~2.TXT`).
fn is_short_name(part: &str) -> bool {
    part.as_bytes()
        .windows(2)
        .any(|pair| pair[0] == b'~' && pair[1].is_ascii_digit())
}

/// `CON`, `PRN`, `AUX`, `NUL`, `COM0`-`COM9`, `LPT0`-`LPT9` (and their superscript digits),
/// `CONIN$`, `CONOUT$`, alone or with an extension, in any case.
fn is_device_name(part: &str) -> bool {
    let stem = part.split('.').next().unwrap_or(part);
    let upper = stem.to_ascii_uppercase();
    if matches!(
        upper.as_str(),
        "CON" | "PRN" | "AUX" | "NUL" | "CONIN$" | "CONOUT$"
    ) {
        return true;
    }
    let mut chars = upper.chars();
    let head: String = chars.by_ref().take(3).collect();
    let rest: Vec<char> = chars.collect();
    (head == "COM" || head == "LPT")
        && rest.len() == 1
        && (rest[0].is_ascii_digit() || matches!(rest[0], '¹' | '²' | '³'))
}

/// The server's `HostConfigurationSchema.CheckPlainName`: printable ASCII, no `{{`.
fn check_plain_name(text: &str) -> Option<&'static str> {
    if text
        .chars()
        .any(|c| (c as u32) < 0x20 || (c as u32) >= 0x7f)
    {
        Some("non-ASCII folder and file names are not supported yet (printable ASCII only)")
    } else if text.contains("{{") {
        Some("no '{{' (the configuration reads it as a template)")
    } else {
        None
    }
}

/// A path part a pattern may not have: empty, `.`, `..`, or starting with `.` and having a
/// wildcard (the glob Vector uses would match it against `.` and `..`).
pub fn is_refused_pattern_part(part: &str) -> bool {
    matches!(part, "" | "." | "..")
        || (part.starts_with('.') && part.contains(['*', '?', '[', '{']))
}

/// One name of a folder or a mask.
fn check_part(part: &str, mask: bool) -> Result<(), String> {
    if matches!(part, "" | "." | "..") {
        return Err("no empty, '.' or '..' part".into());
    }
    if part
        .chars()
        .any(|c| (c as u32) < 0x20 || c as u32 == 0x7f || FORBIDDEN.contains(&c))
    {
        return Err(format!(
            "the part '{part}' has a character Windows does not allow in a name (<, >, \", | or a control character)"
        ));
    }
    if part.contains(':') {
        return Err(format!(
            "the part '{part}' names an alternate data stream (':' only after the drive letter)"
        ));
    }
    if let Some(problem) = check_plain_name(part) {
        return Err(format!("the part '{part}': {problem}"));
    }
    if !mask && part.contains(WILDCARDS) {
        return Err("no wildcard in a folder".into());
    }
    rewritten_or_alias(part)
}

fn utf16_len(text: &str) -> usize {
    text.encode_utf16().count()
}

/// A folder a Windows `file` source reads (`C:\Logs\App`): a drive-letter path, one trailing
/// separator allowed, the drive's root too.
pub fn check_windows_folder(path: &str) -> Result<(), String> {
    if path.is_empty() || utf16_len(path) > MAX_WINDOWS_PATH {
        return Err(format!("a path of 1 to {MAX_WINDOWS_PATH} characters"));
    }
    if path.starts_with("\\\\") || path.starts_with("//") {
        return Err(
            r"a UNC or device path (\\server\share, \\?\, \\.\) is not read: a drive-letter path (C:\Logs\App)"
                .into(),
        );
    }
    let raw = path.as_bytes();
    if !(raw.len() >= 3
        && raw[0].is_ascii_alphabetic()
        && raw[1] == b':'
        && PathFlavor::Windows.is_separator(raw[2]))
    {
        return Err(r"an absolute drive-letter path (C:\Logs\App)".into());
    }
    if path.contains(WILDCARDS) {
        return Err("the path names a folder; file masks go to 'include'".into());
    }
    let mut parts: Vec<&str> = path[3..].split(['\\', '/']).collect();
    if parts.len() > 1 && parts.last().is_some_and(|last| last.is_empty()) {
        parts.pop();
    }
    if parts.len() == 1 && parts[0].is_empty() {
        return Ok(());
    }
    for part in parts {
        check_part(part, false)?;
    }
    Ok(())
}

/// A file mask relative to a Windows folder (`*.log`, `Archives\*.txt`).
pub fn check_windows_mask(mask: &str) -> Result<(), String> {
    if mask.is_empty() || utf16_len(mask) > 256 {
        return Err("a mask of 1 to 256 characters".into());
    }
    let raw = mask.as_bytes();
    if raw[0] == b'\\' || raw[0] == b'/' || (raw.len() >= 2 && raw[1] == b':') {
        return Err("a mask relative to the folder, not an absolute path".into());
    }
    for part in mask.split(['\\', '/']) {
        if is_refused_pattern_part(part) {
            return Err(format!(
                "the part '{part}': no empty, '.' or '..' part, no wildcard in a part that starts with '.'"
            ));
        }
        check_part(part, true)?;
    }
    Ok(())
}

/// An absolute Windows pattern as the agent renders it (a source's folder joined with one of its
/// masks): a drive-letter path whose every part is a plain name or a mask part.
pub fn check_windows_pattern(pattern: &str) -> Result<(), String> {
    let raw = pattern.as_bytes();
    let drive_letter = raw.len() >= 3
        && raw[0].is_ascii_alphabetic()
        && raw[1] == b':'
        && PathFlavor::Windows.is_separator(raw[2]);
    if !drive_letter {
        return Err("not an absolute drive-letter pattern".into());
    }
    for part in pattern[3..].split(['\\', '/']) {
        if is_refused_pattern_part(part) {
            return Err(format!(
                "the part '{part}': no empty, '.' or '..' part, no wildcard in a part that starts with '.'"
            ));
        }
        check_part(part, true)?;
    }
    Ok(())
}

/// The folder a pattern reads under: the part before its first wildcard, up to its last
/// separator (Posix: `/` for a pattern right under the root; Windows: `C:\` for one right under
/// the drive's root).
pub fn pattern_folder(pattern: &str, flavor: PathFlavor) -> &str {
    let literal = pattern
        .find(['*', '?', '[', '{'])
        .map_or(pattern, |at| &pattern[..at]);
    match flavor {
        PathFlavor::Posix => match literal.rfind('/') {
            Some(0) => "/",
            Some(at) => &literal[..at],
            None => "",
        },
        PathFlavor::Windows => match literal.rfind(['\\', '/']) {
            Some(2) if drive(literal.as_bytes(), flavor).is_some() => &literal[..3],
            Some(at) => &literal[..at],
            None => "",
        },
    }
}

/// May the glob `pattern` match a file in `folder` or below it? Part by part: a part with a wildcard
/// is compared by the text before its first and after its last one only, so the answer errs to yes.
pub fn may_reach(pattern: &str, folder: &Path, flavor: PathFlavor) -> bool {
    let parts = |path: &[u8]| -> Option<Vec<Vec<u8>>> {
        let parts = match flavor {
            PathFlavor::Posix => posix_components(path),
            PathFlavor::Windows => windows_components(path)?,
        };
        Some(parts.iter().map(|part| part.to_ascii_lowercase()).collect())
    };
    let (Some(pattern), Some(folder)) = (parts(pattern.as_bytes()), parts(bytes(folder))) else {
        return false;
    };
    for (at, name) in folder.iter().enumerate() {
        let Some(part) = pattern.get(at) else {
            return false;
        };
        if part == b"**" {
            return true;
        }
        let wild = |byte: &u8| b"*?[]{}".contains(byte);
        let fits = match (part.iter().position(wild), part.iter().rposition(wild)) {
            (Some(first), Some(last)) => {
                name.starts_with(&part[..first]) && name.ends_with(&part[last + 1..])
            }
            _ => part == name,
        };
        if !fits {
            return false;
        }
    }
    // The folder itself is no file: the pattern must go on into it.
    pattern.len() > folder.len()
}

// --- Windows Event Log: the server's CheckChannel and CheckEventQuery. -------------------------

/// Vector 0.63's `windows_event_log`: at most 63 channels a source.
pub const MAX_EVENT_LOG_CHANNELS: usize = 63;
/// The longest channel name.
pub const MAX_CHANNEL_LENGTH: usize = 256;
/// The longest event query.
pub const MAX_EVENT_QUERY_LENGTH: usize = 4096;
/// What Vector refuses in an event query.
const UNSAFE_QUERY_PATTERNS: [&str; 6] = [
    "javascript:",
    "vbscript:",
    "file://",
    "ftp:",
    "<script",
    "</script",
];

/// A Windows Event Log channel name (`Application`, `Microsoft-Windows-PowerShell/Operational`,
/// `Windows PowerShell`): letters, digits, spaces, `.`, `_`, `-`, `/`; no wildcard (Vector refuses
/// them), no quote or angle bracket; not starting with anything but a letter or digit, not
/// ending with a space.
pub fn check_channel(channel: &str) -> Result<(), String> {
    let bytes = channel.as_bytes();
    let inner = |b: &u8| b.is_ascii_alphanumeric() || b" ._/-".contains(b);
    let shaped = !bytes.is_empty()
        && bytes.len() <= MAX_CHANNEL_LENGTH
        && bytes[0].is_ascii_alphanumeric()
        && bytes.iter().all(inner)
        && (bytes.len() == 1 || bytes[bytes.len() - 1] != b' ');
    if !shaped {
        return Err(format!(
            "channel '{channel}' is not a channel name (1 to {MAX_CHANNEL_LENGTH} letters, digits, spaces, '.', '_', '-' or '/'; no wildcard)"
        ));
    }
    if channel.contains("SECRET[") {
        return Err(format!(
            "channel '{channel}': SECRET[ is allowed in auth only"
        ));
    }
    Ok(())
}

/// The event filter of a `windows_event_log` source: plain XPath over the source's own channels.
/// An XML query (`<QueryList>`) names channels of its own, so it is refused. As Vector checks it
/// too: at most 4096 characters, balanced brackets and parentheses, none of the patterns it
/// refuses.
pub fn check_event_query(query: &str) -> Result<(), String> {
    if query.trim().is_empty() || utf16_len(query) > MAX_EVENT_QUERY_LENGTH {
        return Err(format!(
            "the event query is empty or longer than {MAX_EVENT_QUERY_LENGTH} characters"
        ));
    }
    if query.trim_start().starts_with('<') {
        return Err(
            "the event query is plain XPath (*[System[Level<=3]]); an XML query names channels of its own"
                .into(),
        );
    }
    if query.chars().any(char::is_control) {
        return Err("the event query has control characters".into());
    }
    if query.contains("SECRET[") {
        return Err("the event query: SECRET[ is allowed in auth only".into());
    }
    let (mut brackets, mut parentheses) = (0i64, 0i64);
    for c in query.chars() {
        brackets += match c {
            '[' => 1,
            ']' => -1,
            _ => 0,
        };
        parentheses += match c {
            '(' => 1,
            ')' => -1,
            _ => 0,
        };
        if brackets < 0 || parentheses < 0 {
            break;
        }
    }
    if brackets != 0 || parentheses != 0 {
        return Err("the event query has unbalanced brackets or parentheses".into());
    }
    let lower = query.to_ascii_lowercase();
    if let Some(pattern) = UNSAFE_QUERY_PATTERNS
        .iter()
        .find(|pattern| lower.contains(*pattern))
    {
        return Err(format!(
            "the event query has '{pattern}', which Vector refuses"
        ));
    }
    Ok(())
}

#[cfg(test)]
mod tests {
    use super::*;

    #[cfg(unix)]
    const POSIX_CASES: &[&str] = &[
        "/",
        "//",
        "/var",
        "/var/",
        "/var//log",
        "/var/./log",
        "/var/log/hsm",
        "/var/log/hsm/",
        "/var/log/hsm/app/a.log",
        "/var/log/hsmx",
        "/var/log/hsm/../x",
        "var/log",
        "./var",
        ".",
        "",
        "/srv/app/logs",
        "/srv/app/logs/x/a.log",
    ];

    /// The Posix flavor compares exactly as `Path::starts_with` on Unix, which the Linux agent
    /// used before the flavor existed.
    #[cfg(unix)]
    #[test]
    fn posix_is_under_is_path_starts_with() {
        for path in POSIX_CASES {
            for root in POSIX_CASES {
                assert_eq!(
                    is_under(Path::new(path), Path::new(root), PathFlavor::Posix),
                    Path::new(path).starts_with(root),
                    "{path} under {root}"
                );
            }
        }
    }

    #[cfg(unix)]
    #[test]
    fn posix_component_count_is_paths() {
        for path in POSIX_CASES {
            assert_eq!(
                component_count(Path::new(path), PathFlavor::Posix),
                Path::new(path).components().count(),
                "{path}"
            );
        }
    }

    #[test]
    fn posix_paths() {
        let under =
            |path: &str, root: &str| is_under(Path::new(path), Path::new(root), PathFlavor::Posix);
        assert!(under("/var/log/hsm/app", "/var/log/hsm"));
        assert!(under("/var/log/hsm", "/var/log/hsm/"));
        assert!(!under("/var/log/hsmx", "/var/log/hsm"));
        assert!(!under("/VAR/log/hsm", "/var/log/hsm"));
        let plain = |path: &str| is_plain_absolute(Path::new(path), PathFlavor::Posix);
        assert!(plain("/") && plain("/var/log/hsm"));
        for path in [
            "var/log",
            "/var/log/",
            "/var//log",
            "/var/./log",
            "/var/../log",
            "",
        ] {
            assert!(!plain(path), "{path}");
        }
    }

    #[test]
    fn windows_paths_compare_without_case_and_with_drive_letters() {
        let under = |path: &str, root: &str| {
            is_under(Path::new(path), Path::new(root), PathFlavor::Windows)
        };
        assert!(under(r"C:\Logs\App\a.log", r"C:\Logs"));
        assert!(under(r"c:\logs\app", r"C:\LOGS\"));
        assert!(under(r"C:/Logs/App", r"C:\Logs"));
        assert!(under(r"C:\Logs", r"C:\"));
        assert!(under(r"C:\Logs", "C:"));
        assert!(!under(r"D:\Logs", r"C:\Logs"));
        assert!(!under(r"C:\Logsx", r"C:\Logs"));
        assert!(!under(r"\\server\share\Logs", r"C:\Logs"));
        assert!(!under(r"C:\Logs", r"\\server\share"));
        assert!(!under("Logs\\App", "Logs"));
        let plain = |path: &str| is_plain_absolute(Path::new(path), PathFlavor::Windows);
        assert!(plain(r"C:\") && plain(r"C:\Logs\App\a[1].log") && plain("D:/Logs"));
        for path in [
            r"C:\Logs\",
            r"C:\Logs\\App",
            r"C:\Logs\.\App",
            r"C:\Logs\..\Windows",
            r"\\server\share\a.log",
            r"\\?\C:\Logs",
            r"C:Logs",
            r"Logs\App",
            r"C:\Logs\a.log:stream",
            r"C:\Logs\a.log.",
            r"C:\Logs\a.log ",
            r"C:\PROGRA~1\a.log",
            r"C:\Logs\nul.txt",
            r"C:\Logs\COM1",
            "C:\\Logs\\a\u{1}b",
            r"C:\Logs\a|b",
        ] {
            assert!(!plain(path), "{path}");
        }
    }

    /// The server's `WindowsPathsTests`, case for case where they apply to the agent.
    #[test]
    fn windows_folders_and_masks_follow_the_server() {
        for folder in [
            r"C:\Logs\App",
            r"C:\Logs\App\",
            r"C:\",
            "D:/Logs/App",
            r"C:\Program Files\App\logs",
        ] {
            check_windows_folder(folder).unwrap_or_else(|error| panic!("{folder}: {error}"));
        }
        for folder in [
            "",
            r"\\server\share\logs",
            r"\\?\C:\Logs",
            r"\\.\C:\Logs",
            "//server/share",
            r"Logs\App",
            "C:Logs",
            "/var/log/hsm",
            r"C:\Logs\*",
            r"C:\Logs\a:b",
            r"C:\Logs\App.",
            r"C:\Logs\App ",
            r"C:\PROGRA~1\App",
            r"C:\Logs\CON",
            r"C:\Logs\nul.txt",
            r"C:\Logs\..\Windows",
            r"C:\Logs\\App",
            r"C:\Logs\a<b",
            "C:\\Logs\\Журнал",
            r"C:\Logs\{{x}}",
        ] {
            assert!(check_windows_folder(folder).is_err(), "{folder}");
        }
        assert!(check_windows_folder(&format!(r"C:\{}", "a".repeat(1100))).is_err());
        for mask in [
            "*.log",
            r"Archives\*.txt",
            "app-*.log",
            r"*\*\*",
            "a/b/*.log",
        ] {
            check_windows_mask(mask).unwrap_or_else(|error| panic!("{mask}: {error}"));
        }
        for mask in [
            "",
            r"\*.log",
            "/x.log",
            r"C:\x.log",
            r"..\*.log",
            r".*\x.log",
            r"a\\b",
            "a.log:stream",
            "x.log.",
            "LOGFIL~2.TXT",
            "aux.log",
            "a|b",
        ] {
            assert!(check_windows_mask(mask).is_err(), "{mask}");
        }
    }

    #[test]
    fn channels_and_queries_follow_the_server() {
        for channel in [
            "Application",
            "System",
            "Microsoft-Windows-PowerShell/Operational",
            "Windows PowerShell",
            "A",
        ] {
            check_channel(channel).unwrap_or_else(|error| panic!("{channel}: {error}"));
        }
        for channel in [
            "",
            "App*",
            "App?",
            " Application",
            "Application ",
            "App\"x",
            "<x>",
            "-App",
        ] {
            assert!(check_channel(channel).is_err(), "{channel}");
        }
        assert!(check_channel(&"a".repeat(257)).is_err());
        check_event_query("*[System[Level<=3]]").unwrap();
        check_event_query("*[System[(EventID=4624 or EventID=4625)]]").unwrap();
        for query in [
            "",
            "   ",
            "<QueryList><Query/></QueryList>",
            "  <QueryList/>",
            "*[System[Level<=3]",
            "*[System[(Level<=3]]",
            "*]System[",
            "*[System[x='JavaScript:1']]",
            "*[System[x='file://c']]",
            "*[System\n[Level<=3]]",
            "*[System[x='SECRET[store.k]']]",
        ] {
            assert!(check_event_query(query).is_err(), "{query:?}");
        }
        assert!(check_event_query(&format!("*[{}]", "a".repeat(4096))).is_err());
    }

    #[test]
    fn windows_patterns_and_their_folders() {
        check_windows_pattern(r"C:\ProgramData\HSM\logs\*\*\*").unwrap();
        check_windows_pattern(r"C:\Logs\Gateway\archive\*.txt").unwrap();
        for pattern in [
            r"\\server\share\*.log",
            r"Logs\*.log",
            r"C:\Logs\..\*.log",
            r"C:\Logs\.*\x.log",
            r"C:\Logs\a:b\*.log",
            r"C:\PROGRA~1\*.log",
        ] {
            assert!(check_windows_pattern(pattern).is_err(), "{pattern}");
        }
        let folder = |pattern| pattern_folder(pattern, PathFlavor::Windows);
        assert_eq!(folder(r"C:\Logs\Gateway\*.log"), r"C:\Logs\Gateway");
        assert_eq!(
            folder(r"C:\Logs\Gateway\archive\*.txt"),
            r"C:\Logs\Gateway\archive"
        );
        assert_eq!(
            folder(r"C:\ProgramData\HSM\logs\*\*\*"),
            r"C:\ProgramData\HSM\logs"
        );
        assert_eq!(folder(r"C:\*.log"), r"C:\");
        assert_eq!(folder("D:/Logs/*.log"), "D:/Logs");
        let posix = |pattern| pattern_folder(pattern, PathFlavor::Posix);
        assert_eq!(posix("/var/log/hsm/app/*.log"), "/var/log/hsm/app");
        assert_eq!(posix("/**"), "/");
    }

    #[test]
    fn joins_and_platforms() {
        assert_eq!(
            join(r"C:\Logs", "*.log", PathFlavor::Windows),
            r"C:\Logs\*.log"
        );
        assert_eq!(
            join(r"C:\Logs\", "*.log", PathFlavor::Windows),
            r"C:\Logs\*.log"
        );
        assert_eq!(
            join("/var/log/hsm", "x", PathFlavor::Posix),
            "/var/log/hsm/x"
        );
        let windows = Platform::windows(r"C:\ProgramData").unwrap();
        assert_eq!(
            Platform::windows(r"D:\Data\").unwrap().conventional_root,
            PathBuf::from(r"D:\Data\HSM\logs")
        );
        for program_data in [
            r"C:\Données",
            r"C:\PROGRA~3",
            r"C:\ProgramData\..\Windows",
            r"\\server\share",
            r"\\?\C:\ProgramData",
            "ProgramData",
            "",
        ] {
            assert!(Platform::windows(program_data).is_err(), "{program_data}");
        }
        assert_eq!(
            windows.conventional_root,
            PathBuf::from(r"C:\ProgramData\HSM\logs")
        );
        assert_eq!(windows.policy_file, r"C:\ProgramData\HSM\logs-policy.json");
        assert_eq!(Platform::default(), Platform::linux());
        assert_eq!(
            Platform::linux().conventional_root,
            PathBuf::from("/var/log/hsm")
        );
    }
}
