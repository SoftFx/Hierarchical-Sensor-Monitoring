//! The keys of other products on the host (#2118 part 6a, "one agent, many products").
//!
//! The host's administrator lists the access keys of the other products the agent may serve, one
//! key per line, in a file beside the agent's own access key and protected like it:
//!
//! * Linux: `/etc/credstore/hsm-linux-probe.product-keys` ([`LINUX_FILE`]), root's, `0400`, in
//!   systemd's credential store (root's, `0700`), handed to the probe by its unit's
//!   `LoadCredential=` as the credential [`CREDENTIAL`], as the access key is. The unit names it
//!   by its store name ([`LINUX_STORE_NAME`]), not by a path: for that form a missing file is not
//!   fatal, so a host without keys, or whose file was removed, starts the probe as before (a
//!   missing absolute path would stop the unit from starting). The probe reads the copy systemd
//!   made when it started: a change is seen after a restart, which the host command makes;
//! * Windows: `%ProgramData%\HSM Agent\product-keys.txt` ([`WINDOWS_FILE_NAME`]), beside
//!   `config.json`, in the folder only SYSTEM and the Administrators may open.
//!
//! The agent checks each key against the server ([`PATH`], with that key as its `Key` header) at
//! start, every hour and when the file changes, and reports the products it may serve on the
//! sensor `Product logs/Other products` ([`crate::sensors::OTHER_PRODUCTS`]): `serves also: A, B`,
//! then `a key in <file> line N: <problem>` for each key that is not one, is refused, or may not
//! send logs. The server cannot add a product to an agent: only the host's administrator can, by
//! adding a key here (`hsm-linux-probe-logs --add-product-key`, `hsm-agent --add-product-key`).
//!
//! **No key is ever in a message.** Every text this module makes names a line, never a key; what
//! comes from outside (the server's answer, a transfer error) goes through [`redact`] first. The
//! tests assert it on every message.
//!
//! The same code serves both agents: the Linux probe calls it directly, the Windows agent over
//! the C ABI of `hsm-agent-logs-ffi` (`hsm_logs_product_keys_*`).

use serde_json::Value;

/// The most keys an agent serves besides its own.
pub const MAX_KEYS: usize = 20;
/// The longest file read: 20 keys are under 1 KiB, the rest is for comments.
pub const MAX_BYTES: usize = 16 * 1024;
/// The server's key check (`GET`, the key in the `Key` header).
pub const PATH: &str = "/api/agent/key";
/// The longest answer of the check read.
pub const MAX_ANSWER_BYTES: usize = 16 * 1024;
/// systemd's credential store, which `LoadCredential=` searches for a credential named by its
/// store name.
pub const LINUX_STORE: &str = "/etc/credstore";
/// The file's name in it: `LoadCredential=product-keys:hsm-linux-probe.product-keys` in the
/// probe's unit (`packaging/hsm-linux-probe.service`).
pub const LINUX_STORE_NAME: &str = "hsm-linux-probe.product-keys";
/// The file on a Linux host.
pub const LINUX_FILE: &str = "/etc/credstore/hsm-linux-probe.product-keys";
/// The Linux agent's own access key, which the file must not hold.
pub const LINUX_ACCESS_KEY: &str = "/etc/hsm-linux-probe/access-key";
/// The `LoadCredential=` name the probe's unit gives the file.
pub const CREDENTIAL: &str = "product-keys";
/// The file's name on a Windows host, in `%ProgramData%\HSM Agent`.
pub const WINDOWS_FILE_NAME: &str = "product-keys.txt";
/// How often the keys are checked again when nothing changed.
pub const CHECK_PERIOD_SECS: u64 = 60 * 60;
/// How soon a check that did not reach the server is tried again.
pub const RETRY_SECS: u64 = 5 * 60;

const MAX_PRODUCT_CHARS: usize = 200;
const MAX_DETAIL_CHARS: usize = 200;
const MAX_VALUE_CHARS: usize = 4000;

const NOT_A_KEY: &str =
    "not an access key (one key per line: 8-4-4-4-12 hexadecimal digits; '#' starts a comment)";

/// One key of the file: its line and the key, lower-case. Its `Debug` never shows the key, and
/// the key is overwritten when it is dropped.
pub struct Key {
    line: usize,
    value: String,
}

impl Key {
    /// The line of the file the key is on (from 1).
    pub fn line(&self) -> usize {
        self.line
    }

    /// The key, for the `Key` header of its check only.
    pub fn expose(&self) -> &str {
        &self.value
    }
}

impl std::fmt::Debug for Key {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        write!(f, "Key(line {}, <redacted>)", self.line)
    }
}

impl Drop for Key {
    fn drop(&mut self) {
        wipe(&mut self.value);
    }
}

/// Overwrite a string's bytes and clear it (best effort, as the probe's access key).
pub fn wipe(value: &mut String) {
    // SAFETY: zeros are valid UTF-8, and the buffer is cleared right after.
    wipe_bytes(unsafe { value.as_mut_vec() });
}

/// Overwrite bytes that held keys (a file read whole), then clear them.
pub fn wipe_bytes(bytes: &mut Vec<u8>) {
    for byte in bytes.iter_mut() {
        // SAFETY: a valid, aligned byte of the vector.
        unsafe { std::ptr::write_volatile(byte, 0) };
    }
    bytes.clear();
}

/// What is wrong with the file (`line: None`) or with one of its lines.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct Problem {
    pub line: Option<usize>,
    pub text: String,
}

impl Problem {
    pub fn file(text: impl Into<String>) -> Self {
        Self {
            line: None,
            text: text.into(),
        }
    }

    fn at(line: usize, text: impl Into<String>) -> Self {
        Self {
            line: Some(line),
            text: text.into(),
        }
    }
}

/// The file as read: the keys to check and what is wrong with the rest.
#[derive(Debug, Default)]
pub struct Parsed {
    pub keys: Vec<Key>,
    pub problems: Vec<Problem>,
}

/// Whether `text` is an access key as the server's pages show it: 8-4-4-4-12 hexadecimal digits.
pub fn is_key(text: &str) -> bool {
    let bytes = text.as_bytes();
    bytes.len() == 36
        && bytes.iter().enumerate().all(|(i, b)| match i {
            8 | 13 | 18 | 23 => *b == b'-',
            _ => b.is_ascii_hexdigit(),
        })
}

/// The file's bytes as [`parse`] reads them: too large or not UTF-8 is one problem and no key.
pub fn parse_bytes(bytes: &[u8], own_key: Option<&str>) -> Parsed {
    if bytes.len() > MAX_BYTES {
        return Parsed {
            keys: Vec::new(),
            problems: vec![Problem::file(format!(
                "is larger than {MAX_BYTES} bytes: no key is read"
            ))],
        };
    }
    match std::str::from_utf8(bytes) {
        Ok(text) => parse(text, own_key),
        Err(_) => Parsed {
            keys: Vec::new(),
            problems: vec![Problem::file("is not UTF-8 text: no key is read")],
        },
    }
}

/// The keys of `text`: one per line; blank lines and lines starting with `#` are skipped; a line
/// that is not a key, a key already on an earlier line, and the agent's own key (`own_key`) are
/// problems; after [`MAX_KEYS`] keys the rest is one problem.
pub fn parse(text: &str, own_key: Option<&str>) -> Parsed {
    let text = text.strip_prefix('\u{feff}').unwrap_or(text);
    // Every lower-case copy is a `Key`, overwritten when it goes: the agent's own here, each line's
    // below (one that is refused as well).
    let own = own_key.map(|key| Key {
        line: 0,
        value: key.trim().to_ascii_lowercase(),
    });
    let mut parsed = Parsed::default();
    for (index, raw) in text.split('\n').enumerate() {
        let line = index + 1;
        let entry = raw.trim();
        if entry.is_empty() || entry.starts_with('#') {
            continue;
        }
        if !is_key(entry) {
            parsed.problems.push(Problem::at(line, NOT_A_KEY));
            continue;
        }
        let key = Key {
            line,
            value: entry.to_ascii_lowercase(),
        };
        if own.as_ref().is_some_and(|own| own.value == key.value) {
            parsed.problems.push(Problem::at(
                line,
                "this agent's own access key: it serves its own product already",
            ));
            continue;
        }
        if let Some(earlier) = parsed.keys.iter().find(|k| k.value == key.value) {
            parsed.problems.push(Problem::at(
                line,
                format!("the same key as line {}", earlier.line),
            ));
            continue;
        }
        if parsed.keys.len() == MAX_KEYS {
            parsed.problems.push(Problem::at(
                line,
                format!(
                    "more than {MAX_KEYS} keys, the most an agent serves: this line and the ones after it are not read"
                ),
            ));
            break;
        }
        parsed.keys.push(key);
    }
    parsed
}

/// One GET of the check: the HTTP status and the body, or why there is none (the probe's fetch).
pub type Answer = Result<(u16, Vec<u8>), String>;

/// What the server said of one key.
#[derive(Clone, Debug, PartialEq, Eq)]
pub enum Check {
    /// A key of `product`; `can_send_logs`: it may receive the product's log configuration.
    Serves {
        product: String,
        can_send_logs: bool,
    },
    /// The server refuses the key.
    Refused(String),
    /// No answer that says: tried again sooner ([`RETRY_SECS`]).
    NotChecked(String),
}

/// `text` with every spelling of `key` (any case, with or without its hyphens) replaced.
pub fn redact(text: &str, key: &str) -> String {
    let mut out = text.to_string();
    // The copies of the key made here are overwritten when they go, the text's lower case too.
    let mut plain = key.replace('-', "");
    for needle in [key, plain.as_str()] {
        if needle.len() < 8 {
            continue;
        }
        let mut needle = needle.to_ascii_lowercase();
        loop {
            let mut lower = out.to_ascii_lowercase();
            let found = lower.find(&needle);
            wipe(&mut lower);
            match found {
                Some(at) => out.replace_range(at..at + needle.len(), "<key>"),
                None => break,
            }
        }
        wipe(&mut needle);
    }
    wipe(&mut plain);
    out
}

/// `text` with every spelling of each of `keys` replaced. Everything the server says (a product's
/// name, a refusal, a transfer error) reaches a log, a sensor or the status only through this,
/// with every key the agent holds ([`keys_of`]): an answer for one key may carry another one, or
/// the agent's own (#2118 part 6c).
pub fn redact_all(text: &str, keys: &[&str]) -> String {
    let mut out = text.to_string();
    for key in keys {
        let mut previous = std::mem::take(&mut out);
        out = redact(&previous, key);
        wipe(&mut previous);
    }
    out
}

/// Every key the agent holds: those of `parsed` and its own.
pub fn keys_of<'a>(parsed: &'a Parsed, own: Option<&'a str>) -> Vec<&'a str> {
    parsed.keys.iter().map(Key::expose).chain(own).collect()
}

/// Control characters become spaces, the ends are trimmed, and at most `max` characters are kept.
fn clean(text: &str, max: usize) -> String {
    let text: String = text
        .chars()
        .map(|c| if c.is_control() { ' ' } else { c })
        .collect();
    let text = text.trim();
    if text.chars().count() <= max {
        text.to_string()
    } else {
        let mut cut: String = text.chars().take(max).collect();
        cut.push('…');
        cut
    }
}

/// What `answer` says of a key; `keys`: every key the agent holds ([`keys_of`]), taken out of
/// what is quoted.
pub fn check_of(answer: &Answer, keys: &[&str]) -> Check {
    match answer {
        Err(error) => Check::NotChecked(format!(
            "not checked: {}",
            clean(&redact_all(error, keys), MAX_DETAIL_CHARS)
        )),
        Ok((200, body)) => {
            let parsed: Option<(String, bool)> = serde_json::from_slice::<Value>(body)
                .ok()
                .and_then(|value| {
                    let product = value.get("product")?.as_str()?.to_string();
                    let can_send_logs = value.get("canSendLogs")?.as_bool()?;
                    Some((product, can_send_logs))
                });
            match parsed {
                Some((product, can_send_logs)) if !product.trim().is_empty() => Check::Serves {
                    product: clean(&redact_all(&product, keys), MAX_PRODUCT_CHARS),
                    can_send_logs,
                },
                _ => {
                    Check::NotChecked("not checked: the server's answer is not a key check".into())
                }
            }
        }
        Ok((401, _)) => Check::Refused("the server does not know this key".into()),
        Ok((403, body)) => {
            let text = String::from_utf8_lossy(body);
            // ASP.NET writes a string result as text or as a JSON string.
            let text = match serde_json::from_str::<Value>(&text) {
                Ok(Value::String(inner)) => inner,
                _ => text.into_owned(),
            };
            let why = clean(&redact_all(&text, keys), MAX_DETAIL_CHARS);
            Check::Refused(if why.is_empty() {
                "the server refuses this key".into()
            } else {
                format!("the server refuses this key: {why}")
            })
        }
        Ok((404, _)) => Check::NotChecked(format!(
            "not checked: the server has no key check ({PATH}); it is older than this agent"
        )),
        Ok((status, _)) => Check::NotChecked(format!("not checked: the server answered {status}")),
    }
}

/// The value of `Product logs/Other products`.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct Report {
    pub value: String,
    /// Posted as Error: a line of the file or a key has a problem.
    pub error: bool,
    /// A key was not checked (no answer): check again after [`RETRY_SECS`].
    pub retry_soon: bool,
}

/// The report of the file `file` (as the sensor names it), read as `parsed`, whose keys the
/// server answered `checks` (line, check) of.
pub fn report(file: &str, parsed: &Parsed, checks: &[(usize, Check)]) -> Report {
    let mut served: Vec<(String, usize)> = Vec::new();
    let mut problems: Vec<Problem> = parsed.problems.clone();
    let mut retry_soon = false;
    for (line, check) in checks {
        match check {
            Check::Serves {
                product,
                can_send_logs: true,
            } => match served.iter().find(|(name, _)| name == product) {
                Some((_, first)) => problems.push(Problem::at(
                    *line,
                    format!("another key of '{product}', as line {first}"),
                )),
                None => served.push((product.clone(), *line)),
            },
            Check::Serves {
                product,
                can_send_logs: false,
            } => problems.push(Problem::at(
                *line,
                format!(
                    "the key of '{product}' may not send logs: give it canSendLogs on the server"
                ),
            )),
            Check::Refused(why) => problems.push(Problem::at(*line, why.clone())),
            Check::NotChecked(why) => {
                retry_soon = true;
                problems.push(Problem::at(*line, why.clone()));
            }
        }
    }
    problems.sort_by_key(|problem| problem.line);
    let mut value = if served.is_empty() {
        "serves no other product".to_string()
    } else {
        format!(
            "serves also: {}",
            served
                .iter()
                .map(|(name, _)| name.as_str())
                .collect::<Vec<_>>()
                .join(", ")
        )
    };
    for problem in &problems {
        match problem.line {
            Some(line) => {
                value.push_str(&format!("; a key in {file} line {line}: {}", problem.text))
            }
            None => value.push_str(&format!("; {file} {}", problem.text)),
        }
    }
    Report {
        value: clean(&value, MAX_VALUE_CHARS),
        error: !problems.is_empty(),
        retry_soon,
    }
}

/// Whether a check reached the server and said something final of every key of `parsed`, and
/// the file could be read: only then may a product no key serves any more be dropped (#2118
/// part 6c). A key not checked (no answer) may still be one of them.
pub fn complete(parsed: &Parsed, checks: &[(usize, Check)]) -> bool {
    parsed.problems.iter().all(|problem| problem.line.is_some())
        && !checks
            .iter()
            .any(|(_, check)| matches!(check, Check::NotChecked(_)))
}

/// The lines of `parsed` whose keys the agent serves, as [`report`] names them in `serves also`:
/// a key of a product that may send logs, the first of each product.
pub fn served_lines(checks: &[(usize, Check)]) -> Vec<(usize, String)> {
    let mut served: Vec<(usize, String)> = Vec::new();
    for (line, check) in checks {
        if let Check::Serves {
            product,
            can_send_logs: true,
        } = check
        {
            if !served.iter().any(|(_, name)| name == product) {
                served.push((*line, product.clone()));
            }
        }
    }
    served
}

/// `report` with what the agent ships of each product it serves (#2118 part 6c): `; <product>:
/// <state>` each, the state `applied <version>` or why not (`error`: Error).
pub fn with_products(mut report: Report, states: &[(String, String, bool)]) -> Report {
    for (product, state, error) in states {
        report.value.push_str(&format!("; {product}: {state}"));
        report.error |= *error;
    }
    report.value = clean(&report.value, MAX_VALUE_CHARS);
    report
}

/// What [`add_key`] makes of the file.
#[derive(Debug, PartialEq, Eq)]
pub enum Added {
    /// The new text, with the key on `line`.
    Added { line: usize, text: String },
    /// The key is already on `line`: nothing to write.
    Present { line: usize },
}

/// The file `existing` with `key` added on a line of its own at the end, the rest kept as it is
/// (`--add-product-key` on either agent). Refused, with a message that never holds the key: a key
/// that is not one, the agent's own key (`own_key`), and a file that already has [`MAX_KEYS`].
pub fn add_key(existing: &str, key: &str, own_key: Option<&str>) -> Result<Added, String> {
    // The lower-case copies are overwritten whatever the outcome.
    let mut key = key.trim().to_ascii_lowercase();
    let mut own = own_key.map(|own| own.trim().to_ascii_lowercase());
    let added = add_lowered(existing, &key, own.as_deref());
    wipe(&mut key);
    if let Some(own) = own.as_mut() {
        wipe(own);
    }
    added
}

fn add_lowered(existing: &str, key: &str, own_key: Option<&str>) -> Result<Added, String> {
    if !is_key(key) {
        return Err(
            "what was given is not an access key (8-4-4-4-12 hexadecimal digits); nothing was changed"
                .into(),
        );
    }
    if own_key == Some(key) {
        return Err(
            "that is this agent's own access key: it serves its own product already; nothing was changed"
                .into(),
        );
    }
    let parsed = parse(existing, None);
    if let Some(present) = parsed.keys.iter().find(|k| k.value == key) {
        return Ok(Added::Present { line: present.line });
    }
    if parsed.keys.len() >= MAX_KEYS {
        return Err(format!(
            "the file already has {MAX_KEYS} keys, the most an agent serves; nothing was changed"
        ));
    }
    // Room for all of it at once: a growing string would leave the keys in the buffer it left.
    let mut text = String::with_capacity(existing.len() + key.len() + 2);
    text.push_str(existing);
    if !text.is_empty() && !text.ends_with('\n') {
        text.push('\n');
    }
    let line = text.split('\n').count();
    text.push_str(key);
    text.push('\n');
    Ok(Added::Added { line, text })
}

#[cfg(test)]
mod tests {
    use super::*;

    const A: &str = "0f8fad5b-d9cb-469f-a165-70867728950e";
    const B: &str = "7c9e6679-7425-40de-944b-e07fc1f90ae7";
    const OWN: &str = "1b4e28ba-2fa1-11d2-883f-0016d3cca427";

    /// No spelling of any key used in these tests is in `text`.
    fn assert_no_key(text: &str) {
        let lower = text.to_ascii_lowercase();
        for key in [A, B, OWN] {
            assert!(!lower.contains(key), "a key in: {text}");
            assert!(!lower.contains(&key.replace('-', "")), "a key in: {text}");
            // Not even a prefix: the first group of each key.
            assert!(!lower.contains(&key[..8]), "a key's prefix in: {text}");
        }
    }

    fn lines(parsed: &Parsed) -> Vec<usize> {
        parsed.keys.iter().map(Key::line).collect()
    }

    #[test]
    fn keys_are_read_one_per_line_with_comments_and_blank_lines_skipped() {
        let text = format!(
            "\u{feff}# keys of the other products\n\n  {}  \r\n#{B}\n{B}\n",
            A.to_uppercase()
        );
        let parsed = parse(&text, None);
        assert_eq!(lines(&parsed), [3, 5]);
        assert_eq!(parsed.keys[0].expose(), A);
        assert_eq!(parsed.keys[1].expose(), B);
        assert!(parsed.problems.is_empty());
        assert_eq!(format!("{:?}", parsed.keys[0]), "Key(line 3, <redacted>)");
        assert_no_key(&format!("{parsed:?}"));
    }

    #[test]
    fn malformed_duplicate_and_own_keys_are_problems_that_name_the_line_only() {
        let broken = &A[..35]; // one digit short
        let text = format!(
            "{A}\n{broken}\nkey={B}\n{{\"key\": \"{B}\"}}\n{}\n{OWN}\n",
            A.to_uppercase()
        );
        let parsed = parse(&text, Some(OWN));
        assert_eq!(lines(&parsed), [1]);
        let problems: Vec<_> = parsed
            .problems
            .iter()
            .map(|p| (p.line, p.text.as_str()))
            .collect();
        assert_eq!(
            problems,
            [
                (Some(2), NOT_A_KEY),
                (Some(3), NOT_A_KEY),
                (Some(4), NOT_A_KEY),
                (Some(5), "the same key as line 1"),
                (
                    Some(6),
                    "this agent's own access key: it serves its own product already"
                ),
            ]
        );
        for problem in &parsed.problems {
            assert_no_key(&problem.text);
        }
    }

    #[test]
    fn at_most_twenty_keys_are_read() {
        let keys: Vec<String> = (0..25)
            .map(|i| format!("00000000-0000-0000-0000-{i:012x}"))
            .collect();
        let parsed = parse(&keys.join("\n"), None);
        assert_eq!(parsed.keys.len(), MAX_KEYS);
        assert_eq!(parsed.problems.len(), 1);
        assert_eq!(parsed.problems[0].line, Some(21));
        assert!(parsed.problems[0].text.starts_with("more than 20 keys"));
    }

    #[test]
    fn a_file_too_large_or_not_utf8_reads_no_key() {
        let large = format!("{A}\n{}", "#".repeat(MAX_BYTES));
        let parsed = parse_bytes(large.as_bytes(), None);
        assert!(parsed.keys.is_empty());
        assert_eq!(
            parsed.problems,
            [Problem::file("is larger than 16384 bytes: no key is read")]
        );
        let mut bytes = A.as_bytes().to_vec();
        bytes.extend_from_slice(b"\n\xff\xfe\n");
        let parsed = parse_bytes(&bytes, None);
        assert!(parsed.keys.is_empty());
        assert_eq!(
            parsed.problems,
            [Problem::file("is not UTF-8 text: no key is read")]
        );
    }

    fn answer(status: u16, body: &str) -> Answer {
        Ok((status, body.as_bytes().to_vec()))
    }

    #[test]
    fn the_server_answers_become_checks_that_never_quote_the_key() {
        assert_eq!(
            check_of(
                &answer(200, r#"{"product":"Billing","canSendLogs":true}"#),
                &[A]
            ),
            Check::Serves {
                product: "Billing".into(),
                can_send_logs: true
            }
        );
        assert_eq!(
            check_of(
                &answer(200, r#"{"product":"Billing","canSendLogs":false}"#),
                &[A]
            ),
            Check::Serves {
                product: "Billing".into(),
                can_send_logs: false
            }
        );
        let echoed = format!("\"AccessKey {} is blocked.\"", A.to_uppercase());
        let checks = [
            check_of(&answer(200, "not json"), &[A]),
            check_of(&answer(200, r#"{"product":"","canSendLogs":true}"#), &[A]),
            check_of(&answer(401, "A valid product access key is required"), &[A]),
            check_of(&answer(403, &echoed), &[A]),
            check_of(&answer(403, ""), &[A]),
            check_of(&answer(404, ""), &[A]),
            check_of(&answer(503, ""), &[A]),
            check_of(
                &Err(format!("GET /api/agent/key failed: {}", A.replace('-', ""))),
                &[A],
            ),
        ];
        assert_eq!(
            checks[..3],
            [
                Check::NotChecked("not checked: the server's answer is not a key check".into()),
                Check::NotChecked("not checked: the server's answer is not a key check".into()),
                Check::Refused("the server does not know this key".into()),
            ]
        );
        assert_eq!(
            checks[3],
            Check::Refused("the server refuses this key: AccessKey <key> is blocked.".into())
        );
        assert_eq!(
            checks[4],
            Check::Refused("the server refuses this key".into())
        );
        assert!(matches!(&checks[5], Check::NotChecked(t) if t.contains("older than this agent")));
        assert_eq!(
            checks[6],
            Check::NotChecked("not checked: the server answered 503".into())
        );
        assert_eq!(
            checks[7],
            Check::NotChecked("not checked: GET /api/agent/key failed: <key>".into())
        );
        for check in &checks {
            assert_no_key(&format!("{check:?}"));
        }
    }

    #[test]
    fn the_report_names_the_products_and_each_problem_by_line() {
        let parsed = parse(&format!("{A}\nnot a key\n{B}\n{OWN}\n"), None);
        let checks = [
            (
                1,
                Check::Serves {
                    product: "Billing".into(),
                    can_send_logs: true,
                },
            ),
            (
                3,
                Check::Serves {
                    product: "Billing".into(),
                    can_send_logs: true,
                },
            ),
            (
                4,
                Check::Serves {
                    product: "Gateway".into(),
                    can_send_logs: false,
                },
            ),
        ];
        let report = report(
            "/etc/credstore/hsm-linux-probe.product-keys",
            &parsed,
            &checks,
        );
        assert_eq!(
            report.value,
            format!(
                "serves also: Billing; a key in /etc/credstore/hsm-linux-probe.product-keys line 2: {NOT_A_KEY}; \
                 a key in /etc/credstore/hsm-linux-probe.product-keys line 3: another key of 'Billing', as line 1; \
                 a key in /etc/credstore/hsm-linux-probe.product-keys line 4: the key of 'Gateway' may not send logs: \
                 give it canSendLogs on the server"
            )
        );
        assert!(report.error);
        assert!(!report.retry_soon);
        assert_no_key(&report.value);
    }

    #[test]
    fn a_report_without_problems_is_ok_and_one_not_checked_is_retried_soon() {
        let parsed = parse(&format!("{A}\n{B}\n"), None);
        let ok = report(
            "f",
            &parsed,
            &[
                (
                    1,
                    Check::Serves {
                        product: "Billing".into(),
                        can_send_logs: true,
                    },
                ),
                (
                    2,
                    Check::Serves {
                        product: "Gateway".into(),
                        can_send_logs: true,
                    },
                ),
            ],
        );
        assert_eq!(
            ok,
            Report {
                value: "serves also: Billing, Gateway".into(),
                error: false,
                retry_soon: false
            }
        );

        let empty = report("f", &parse("# none yet\n", None), &[]);
        assert_eq!(
            empty,
            Report {
                value: "serves no other product".into(),
                error: false,
                retry_soon: false
            }
        );

        let away = report(
            "f",
            &parsed,
            &[
                (1, check_of(&Err("timeout".into()), &[A])),
                (
                    2,
                    Check::Refused("the server does not know this key".into()),
                ),
            ],
        );
        assert_eq!(
            away.value,
            "serves no other product; a key in f line 1: not checked: timeout; a key in f line 2: the server does not know this key"
        );
        assert!(away.error && away.retry_soon);

        let file = report(
            "f",
            &Parsed {
                keys: Vec::new(),
                problems: vec![Problem::file("is readable beyond its owner")],
            },
            &[],
        );
        assert_eq!(
            file.value,
            "serves no other product; f is readable beyond its owner"
        );
        assert!(file.error);
    }

    #[test]
    fn a_key_is_added_on_a_line_of_its_own_and_the_rest_is_kept() {
        assert_eq!(
            add_key("", A, None),
            Ok(Added::Added {
                line: 1,
                text: format!("{A}\n")
            })
        );
        let existing = format!("# billing\n{A}");
        assert_eq!(
            add_key(&existing, &format!("  {}\n", B.to_uppercase()), Some(OWN)),
            Ok(Added::Added {
                line: 3,
                text: format!("# billing\n{A}\n{B}\n")
            })
        );
        assert_eq!(
            add_key(&format!("{A}\n"), &A.to_uppercase(), None),
            Ok(Added::Present { line: 1 })
        );
        // A broken line is kept as it is (the agent reports it).
        assert_eq!(
            add_key("not a key\n", A, None),
            Ok(Added::Added {
                line: 2,
                text: format!("not a key\n{A}\n")
            })
        );
    }

    #[test]
    fn adding_refuses_a_non_key_the_own_key_and_a_full_file_without_quoting_the_key() {
        let full: String = (0..MAX_KEYS)
            .map(|i| format!("00000000-0000-0000-0000-{i:012x}\n"))
            .collect();
        let refusals = [
            add_key("", &A[..30], None),
            add_key("", &format!("{A}x"), None),
            add_key("", OWN, Some(&OWN.to_uppercase())),
            add_key(&full, A, None),
        ];
        for refusal in &refusals {
            let message = refusal.as_ref().expect_err("refused");
            assert!(message.ends_with("nothing was changed"), "{message}");
            assert_no_key(message);
        }
    }

    #[test]
    fn the_products_shipped_are_the_first_key_of_each_that_may_send_logs() {
        let serves = |product: &str, can_send_logs| Check::Serves {
            product: product.into(),
            can_send_logs,
        };
        let checks = [
            (1, serves("Billing", true)),
            (2, serves("Gateway", false)),
            (3, Check::Refused("403".into())),
            (4, serves("Billing", true)),
            (5, serves("Archive", true)),
        ];
        assert_eq!(
            served_lines(&checks),
            [(1, "Billing".to_string()), (5, "Archive".to_string())]
        );

        // Only an answer of every key, and a file read whole, may drop a product.
        let parsed = parse(&format!("{A}\n{B}\n"), None);
        assert!(complete(&parsed, &checks));
        let away = [(1, Check::NotChecked("no answer".into()))];
        assert!(!complete(&parsed, &away));
        let mut unreadable = parse("", None);
        unreadable.problems.push(Problem::file("not UTF-8 text"));
        assert!(!complete(&unreadable, &[]));
        let mut bad_line = parse("", None);
        bad_line.problems.push(Problem::at(2, "not a key"));
        assert!(complete(&bad_line, &[]));
    }

    #[test]
    fn the_report_names_what_is_shipped_of_each_product() {
        let base = Report {
            value: "serves also: Billing, Gateway".into(),
            error: false,
            retry_soon: false,
        };
        let shipped = with_products(
            base.clone(),
            &[
                ("Billing".into(), "applied v7".into(), false),
                (
                    "Gateway".into(),
                    "not fetched: no answer; v2 stays in effect".into(),
                    true,
                ),
            ],
        );
        assert_eq!(
            shipped.value,
            "serves also: Billing, Gateway; Billing: applied v7; \
             Gateway: not fetched: no answer; v2 stays in effect"
        );
        assert!(shipped.error);
        assert_eq!(with_products(base.clone(), &[]), base);
        let long = with_products(base, &[("Billing".into(), "x".repeat(10_000), false)]);
        assert_eq!(
            long.value.chars().count(),
            MAX_VALUE_CHARS + 1,
            "cut, with the ellipsis"
        );
    }

    /// Codex's finding on part 6c: an answer for one key that carries another key of the file, or
    /// the agent's own, quotes none of them.
    #[test]
    fn an_answer_for_one_key_quotes_no_key_the_agent_holds() {
        let parsed = parse(&format!("{A}\n{B}\n"), None);
        let keys = keys_of(&parsed, Some(OWN));
        assert_eq!(keys, [A, B, OWN]);
        let named = format!(
            r#"{{"product":"Billing {B} {}","canSendLogs":true}}"#,
            OWN.to_uppercase()
        );
        let refused = format!("\"AccessKey {A} is blocked; see {}\"", B.replace('-', ""));
        let checks = [
            check_of(&answer(200, &named), &keys),
            check_of(&answer(403, &refused), &keys),
            check_of(&Err(format!("failed for {OWN} and {B}")), &keys),
        ];
        let text = format!("{checks:?}");
        assert_no_key(&text);
        assert_eq!(
            checks[0],
            Check::Serves {
                product: "Billing <key> <key>".into(),
                can_send_logs: true
            }
        );
        let report = report(
            "f",
            &parsed,
            &[(1, checks[0].clone()), (2, checks[1].clone())],
        );
        assert_no_key(&report.value);
        assert_eq!(redact_all("no key here", &keys), "no key here");
    }

    #[test]
    fn redact_takes_out_every_spelling_of_the_key() {
        let text = format!("{} and {} and {}", A, A.to_uppercase(), A.replace('-', ""));
        assert_eq!(redact(&text, A), "<key> and <key> and <key>");
        assert_eq!(redact("nothing", A), "nothing");
    }
}
