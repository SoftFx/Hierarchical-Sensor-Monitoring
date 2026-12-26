//! The host configuration: everything the server decides for this host's Vector, as the helper
//! takes it in.
//!
//! This is an internal interface between the probe and its root helper: the probe writes this file
//! from the server's message (step 3, #2038, sends the same structure), and until then tests and
//! fixtures write it. It holds:
//!
//! * `files` — one entry per log source (plus whatever shared files the server chooses), each with
//!   the rule version it came with and its `spec`: the structure of `crate::schema`, never Vector
//!   configuration. The helper renders Vector's JSON from it; the retention, `maxLineBytes` and
//!   `deleteOutsideRoot` of each `file` source are part of it. The envelope is the same for a
//!   Windows agent (#2040, part W2); only the specs differ, and `crate::schema` reads them by the
//!   host's platform;
//! * `secrets` — the log store's write logins, for Vector's `file` secret backend;
//! * `knownSources` (#2102, server and agent 0.18.3+) — the component ids of the product's sources
//!   this host does not run now (switched off, switched off from the product type, skipped by the
//!   server for a reason that may pass). They keep their read positions: the applier removes the
//!   checkpoint folder only of a source neither in the files nor here. Absent (an older server, or
//!   the probe's own `none`) means nothing is removed.
//!
//! The server keeps one configuration per platform for every host of a product, and a module's
//! folder is reported per host (#2118, part 4): such a `file` source carries the `host` that
//! reported it. [`HostConfiguration::for_host`] leaves out, before anything else sees the
//! configuration, the files of sources marked for another host ([`this_host_names`]).
//!
//! It holds credentials, so the helper reads it only from a regular file that nobody but its owner
//! can read, owned by root or by the probe's user (`read_from`). What it may ask for is bounded by
//! the host's policy (`crate::policy`), which only root writes.

use std::collections::{BTreeMap, BTreeSet};
use std::fmt;
#[cfg(unix)]
use std::path::Path;

use serde::{Deserialize, Serialize};
use serde_json::{Map, Value};

/// The name of the base file, which the helper writes itself.
pub const BASE_FILE: &str = "00-base.json";
/// The largest host configuration the helper reads.
pub const MAX_BYTES: u64 = 16 << 20;
/// The most known sources a configuration may name (the server's `MaxKnownSources`).
pub const MAX_KNOWN_SOURCES: usize = 1024;

/// What the deletion rule needs of one `file` source, from its spec.
#[derive(Clone, Debug, PartialEq, Eq, Serialize, Deserialize)]
pub struct SourcePolicy {
    /// The id of the `file` source.
    pub id: String,
    /// The retention of the log's storage class: a delivered file stays at least this long.
    pub retention_secs: u64,
    /// The source's `max_line_bytes`; must equal the configuration's (fail closed otherwise).
    pub max_line_bytes: u64,
    /// Delete delivered files outside the conventional root (`/var/log/hsm`;
    /// `%ProgramData%\HSM\logs` on Windows) too, within the policy's deletion roots. Off unless
    /// the server says so.
    pub delete_outside_root: bool,
}

/// One file of the configuration.
#[derive(Clone, Debug, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
pub struct ConfigFile {
    /// `<name>.json`: lower-case letters, digits, `-` and `_`.
    pub name: String,
    /// The rule version this file was generated from, reported back as applied or refused.
    pub version: String,
    /// The structure of `crate::schema::FileSpec`, checked and rendered by the helper. Kept as JSON
    /// here so that one bad file is refused alone, not the whole configuration.
    pub spec: Value,
}

/// The log store's write logins: secret key -> value. Never printed.
#[derive(Clone, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(transparent)]
pub struct Secrets(pub BTreeMap<String, String>);

impl fmt::Debug for Secrets {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.debug_set().entries(self.0.keys()).finish()
    }
}

/// The host configuration.
#[derive(Clone, Debug, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
pub struct HostConfiguration {
    /// The version of the whole configuration, as the server numbers it.
    pub version: String,
    #[serde(default)]
    pub files: Vec<ConfigFile>,
    #[serde(default)]
    pub secrets: Secrets,
    /// The component ids of the sources the host keeps the read positions of without running them.
    /// `None` when the server does not say: then no read positions are removed.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub known_sources: Option<BTreeSet<String>>,
}

impl HostConfiguration {
    pub fn parse(text: &str) -> Result<Self, String> {
        let configuration: HostConfiguration = serde_json::from_str(text)
            // serde's message names the field, never a value.
            .map_err(|error| format!("not a host configuration: {error}"))?;
        configuration.check()?;
        Ok(configuration)
    }

    /// Read it from `path`: a regular file (not a link, not a FIFO: it is opened without blocking),
    /// readable by its owner only, owned by one of `owners`.
    #[cfg(unix)]
    pub fn read_from(path: &Path, owners: &[u32]) -> Result<Self, String> {
        use std::os::unix::fs::MetadataExt;
        let (metadata, text) = crate::policy::read_regular(path, MAX_BYTES)
            .map_err(|error| format!("cannot read {}: {error}", path.display()))?;
        if metadata.mode() & 0o077 != 0 {
            return Err(format!(
                "{} is readable by others (mode {:o}); it holds the log store's logins",
                path.display(),
                metadata.mode() & 0o7777
            ));
        }
        if !owners.contains(&metadata.uid()) {
            return Err(format!(
                "{} is owned by uid {}, not by root or the probe",
                path.display(),
                metadata.uid()
            ));
        }
        Self::parse(&text)
    }

    /// The rules every configuration must follow, whatever the server sent. The files' specs are
    /// checked one by one when they are applied (`crate::schema`).
    pub fn check(&self) -> Result<(), String> {
        let mut names = BTreeSet::new();
        for file in &self.files {
            if !valid_file_name(&file.name) {
                return Err(format!(
                    "file name '{}' is not <letters, digits, - or _>.json",
                    file.name
                ));
            }
            if file.name == BASE_FILE {
                return Err(format!("{BASE_FILE} is the helper's own file"));
            }
            if !names.insert(file.name.as_str()) {
                return Err(format!("file '{}' is given twice", file.name));
            }
        }
        for (key, value) in &self.secrets.0 {
            if !valid_secret_key(key) {
                return Err(format!(
                    "secret key '{key}' is not 1-128 of letters, digits, '_', '-' or '.'"
                ));
            }
            if !valid_secret_value(value) {
                // Vector puts the value into the configuration as text: a quote or a backslash
                // would change the configuration around it. The value itself is never named.
                return Err(format!(
                    "secret '{key}': the value must be 1-1024 printable ASCII characters without '\"', '\\' or SECRET["
                ));
            }
        }
        if let Some(known) = &self.known_sources {
            if known.len() > MAX_KNOWN_SOURCES {
                return Err(format!("more than {MAX_KNOWN_SOURCES} known sources"));
            }
            for id in known {
                if !valid_component_id(id) {
                    return Err(format!(
                        "known source '{id}' is not 1-64 of lower-case letters, digits, '_' and '-', or is an hsm_ name"
                    ));
                }
            }
        }
        Ok(())
    }
}

impl HostConfiguration {
    /// This configuration as a host named `names` takes it (#2118, part 4). A file whose spec has
    /// a `file` source with a `host` (a valid one, [`valid_host_name`]) that equals none of
    /// `names` (ASCII, any case) is left out, as if the server had not sent it: it is not
    /// refused, not reported, has no per-source state and no prune note. Every input of the files
    /// that stay naming a component of a left-out file (`<id>` or any output `<id>.<name>`: a
    /// component id holds no `.`) is removed, so the shared pipeline does not lose those inputs
    /// with a note on every other host; a transform or sink left with no input by that goes too,
    /// and so on, and a file left with no component goes. With `knownSources` present, the
    /// left-out sources join it, so their read positions stay for when the host's name comes
    /// back (up to [`MAX_KNOWN_SOURCES`]; past that a left-out source's positions go as those of
    /// a source the server no longer sends). The version stays: it is the configuration the
    /// server sent. A source with a matching `host`, or none, goes on unchanged, and so does one
    /// whose `host` is not a valid name (the schema refuses its file with the reason).
    ///
    /// With no names (none could be read), no name matches: every source marked with a host is
    /// left out, and the unmarked ones go on.
    pub fn for_host(&self, names: &[String]) -> HostConfiguration {
        let mut kept = Vec::with_capacity(self.files.len());
        let mut removed: BTreeSet<String> = BTreeSet::new();
        let mut left_out_sources: Vec<String> = Vec::new();
        for file in &self.files {
            if !is_for_another_host(&file.spec, names) {
                kept.push(file.clone());
                continue;
            }
            for section in SECTIONS {
                if let Some(table) = file.spec.get(section).and_then(Value::as_object) {
                    removed.extend(table.keys().cloned());
                    if section == "sources" {
                        left_out_sources.extend(table.keys().cloned());
                    }
                }
            }
        }
        if kept.len() == self.files.len() {
            return self.clone();
        }
        // Take the left-out components out of every input, link by link.
        loop {
            let mut gone = Vec::new();
            for file in &mut kept {
                let Some(spec) = file.spec.as_object_mut() else {
                    continue;
                };
                for section in ["transforms", "sinks"] {
                    let Some(table) = spec.get_mut(section).and_then(Value::as_object_mut) else {
                        continue;
                    };
                    let mut emptied = Vec::new();
                    for (id, component) in table.iter_mut() {
                        let Some(inputs) =
                            component.get_mut("inputs").and_then(Value::as_array_mut)
                        else {
                            continue;
                        };
                        let before = inputs.len();
                        inputs.retain(|input| {
                            !input.as_str().is_some_and(|input| {
                                removed.contains(input.split('.').next().unwrap_or(input))
                            })
                        });
                        if before > 0 && inputs.is_empty() {
                            emptied.push(id.clone());
                        }
                    }
                    for id in emptied {
                        table.remove(&id);
                        gone.push(id);
                    }
                }
            }
            if gone.is_empty() {
                break;
            }
            removed.extend(gone);
        }
        kept.retain(|file| {
            file.spec.as_object().is_none_or(|spec| {
                SECTIONS.iter().any(|section| {
                    spec.get(*section)
                        .and_then(Value::as_object)
                        .is_some_and(|table| !table.is_empty())
                })
            })
        });
        let mut known_sources = self.known_sources.clone();
        if let Some(known) = &mut known_sources {
            for id in left_out_sources {
                if known.len() >= MAX_KNOWN_SOURCES {
                    break;
                }
                if valid_component_id(&id) {
                    known.insert(id);
                }
            }
        }
        HostConfiguration {
            version: self.version.clone(),
            files: kept,
            secrets: self.secrets.clone(),
            known_sources,
        }
    }
}

const SECTIONS: [&str; 3] = ["sources", "transforms", "sinks"];

/// Whether `spec` has a `file` source marked with a valid `host` that is none of `names`.
fn is_for_another_host(spec: &Value, names: &[String]) -> bool {
    spec.get("sources")
        .and_then(Value::as_object)
        .into_iter()
        .flat_map(Map::values)
        .any(|source| {
            source.get("type").and_then(Value::as_str) == Some("file")
                && source
                    .get("host")
                    .and_then(Value::as_str)
                    .is_some_and(|host| valid_host_name(host) && !is_this_host(host, names))
        })
}

/// Whether `host` is one of `names`, ASCII, in any case.
pub fn is_this_host(host: &str, names: &[String]) -> bool {
    names.iter().any(|name| name.eq_ignore_ascii_case(host))
}

/// A `file` source's `host` (#2118, part 4; the server checks the same): 1 to 253 of
/// `A-Z a-z 0-9 . _ -`, starting with a letter or digit.
pub fn valid_host_name(host: &str) -> bool {
    let bytes = host.as_bytes();
    (1..=253).contains(&bytes.len())
        && bytes[0].is_ascii_alphanumeric()
        && bytes
            .iter()
            .all(|b| b.is_ascii_alphanumeric() || matches!(b, b'.' | b'_' | b'-'))
}

/// The names a Linux host goes by for a `file` source's `host`: its host name (`gethostname`,
/// what Vector's `host` field carries) and that name's first label, before the first `.` (a .NET
/// application on Linux reports `Environment.MachineName`, which is that label). Empty parts are
/// left out.
pub fn linux_host_names(hostname: &str) -> Vec<String> {
    let hostname = hostname.trim();
    let mut names = Vec::new();
    if !hostname.is_empty() {
        names.push(hostname.to_string());
    }
    if let Some((label, _)) = hostname.split_once('.') {
        if !label.is_empty() {
            names.push(label.to_string());
        }
    }
    names
}

/// The names this host goes by for a `file` source's `host` (#2118, part 4), compared in any
/// case ([`is_this_host`]). Linux (any Unix): [`linux_host_names`] of `gethostname`. Windows:
/// `GetComputerNameExW` with `ComputerNamePhysicalDnsHostname` (what Vector's `get_hostname()`
/// and the HSM agent's own computer name are) and `ComputerNamePhysicalNetBIOS` (what a .NET
/// application's `Environment.MachineName` is; it can be cut to 15 characters). A name that
/// cannot be read is left out; with none, no marked source is this host's
/// ([`HostConfiguration::for_host`]).
pub fn this_host_names() -> Vec<String> {
    #[cfg(unix)]
    {
        let mut buffer = [0u8; 256];
        // SAFETY: the buffer is writable for the length given; one byte is kept for the NUL.
        let result = unsafe { libc::gethostname(buffer.as_mut_ptr().cast(), buffer.len() - 1) };
        if result != 0 {
            return Vec::new();
        }
        let end = buffer.iter().position(|b| *b == 0).unwrap_or(buffer.len());
        match std::str::from_utf8(&buffer[..end]) {
            Ok(hostname) => linux_host_names(hostname),
            Err(_) => Vec::new(),
        }
    }
    #[cfg(windows)]
    {
        use windows_sys::Win32::System::SystemInformation::{
            ComputerNamePhysicalDnsHostname, ComputerNamePhysicalNetBIOS,
        };
        let mut names: Vec<String> = Vec::new();
        for format in [ComputerNamePhysicalDnsHostname, ComputerNamePhysicalNetBIOS] {
            if let Some(name) = windows_computer_name(format) {
                if !name.is_empty() && !is_this_host(&name, &names) {
                    names.push(name);
                }
            }
        }
        names
    }
    #[cfg(not(any(unix, windows)))]
    {
        Vec::new()
    }
}

/// One of the computer's names (`GetComputerNameExW`), `None` when it cannot be read.
#[cfg(windows)]
fn windows_computer_name(
    format: windows_sys::Win32::System::SystemInformation::COMPUTER_NAME_FORMAT,
) -> Option<String> {
    use windows_sys::Win32::System::SystemInformation::GetComputerNameExW;
    let mut buffer = vec![0u16; 256];
    for _ in 0..2 {
        let mut size = u32::try_from(buffer.len()).unwrap_or(u32::MAX);
        // SAFETY: the buffer is writable for `size` UTF-16 units; on success `size` is the length
        // written without the NUL, on ERROR_MORE_DATA the length needed with it.
        if unsafe { GetComputerNameExW(format, buffer.as_mut_ptr(), &mut size) } != 0 {
            let len = usize::try_from(size).unwrap_or(0).min(buffer.len());
            return String::from_utf16(&buffer[..len]).ok();
        }
        let needed = usize::try_from(size).unwrap_or(0);
        if needed <= buffer.len() {
            return None;
        }
        buffer = vec![0u16; needed];
    }
    None
}

/// The rule of `schema::check_id` (`^[a-z0-9][a-z0-9_-]{0,63}$`, no `hsm_`/`hsm-` names), kept
/// here because this module is built without the `helper` feature that brings `schema`.
fn valid_component_id(id: &str) -> bool {
    let bytes = id.as_bytes();
    (1..=64).contains(&bytes.len())
        && (bytes[0].is_ascii_lowercase() || bytes[0].is_ascii_digit())
        && bytes
            .iter()
            .all(|b| b.is_ascii_lowercase() || b.is_ascii_digit() || *b == b'_' || *b == b'-')
        && !id.starts_with("hsm_")
        && !id.starts_with("hsm-")
}

fn valid_file_name(name: &str) -> bool {
    let Some(stem) = name.strip_suffix(".json") else {
        return false;
    };
    (1..=64).contains(&stem.len())
        && stem
            .bytes()
            .all(|b| b.is_ascii_lowercase() || b.is_ascii_digit() || b == b'-' || b == b'_')
}

/// What Vector accepts as the key part of `SECRET[backend.key]`.
fn valid_secret_key(key: &str) -> bool {
    (1..=128).contains(&key.len())
        && key
            .bytes()
            .all(|b| b.is_ascii_alphanumeric() || b == b'_' || b == b'-' || b == b'.')
}

/// What can stand inside a JSON string unescaped: printable ASCII but `"` and `\`.
fn valid_secret_value(value: &str) -> bool {
    (1..=1024).contains(&value.len())
        && value
            .bytes()
            .all(|b| (0x20..0x7f).contains(&b) && b != b'"' && b != b'\\')
        && !value.contains("SECRET[")
}

#[cfg(test)]
mod tests {
    use super::*;

    const SAMPLE: &str = r#"{
        "version": "rules-7",
        "files": [{"name": "app.json", "version": "rules-7", "spec": {}}],
        "secrets": {"short_user": "writer", "short_password": "not-a-real-password"}
    }"#;

    #[test]
    fn a_configuration_parses_and_never_prints_a_secret() {
        let configuration = HostConfiguration::parse(SAMPLE).expect("parse");
        assert_eq!(configuration.version, "rules-7");
        assert_eq!(configuration.files[0].name, "app.json");
        let printed = format!("{configuration:?}");
        assert!(!printed.contains("not-a-real-password"), "{printed}");
        assert!(printed.contains("short_password"));
    }

    #[test]
    fn bad_configurations_are_refused() {
        for (from, to) in [
            ("\"app.json\"", "\"../app.json\""),
            ("\"app.json\"", "\"App.json\""),
            ("\"app.json\"", "\"app.yaml\""),
            ("\"app.json\"", "\"00-base.json\""),
            ("\"short_user\"", "\"short user\""),
            ("\"short_user\"", "\"]\""),
            ("\"spec\"", "\"content\""),
            (
                "\"version\": \"rules-7\",",
                "\"version\": \"rules-7\", \"sources\": [],",
            ),
            // Values that would change the configuration they are put into.
            ("\"writer\"", r#""a\", \"x\": \"y""#),
            ("\"writer\"", r#""a\\""#),
            ("\"writer\"", "\"\""),
            ("\"writer\"", "\"SECRET[store.short_password]\""),
            ("\"writer\"", "\"line\\nbreak\""),
        ] {
            let text = SAMPLE.replacen(from, to, 1);
            assert!(HostConfiguration::parse(&text).is_err(), "{to}");
        }
        let twice = SAMPLE.replace(
            r#"[{"name": "app.json", "version": "rules-7", "spec": {}}]"#,
            r#"[{"name": "a.json", "version": "1", "spec": {}}, {"name": "a.json", "version": "1", "spec": {}}]"#,
        );
        assert!(HostConfiguration::parse(&twice).is_err());
        // An error names no value.
        let error = HostConfiguration::parse(&SAMPLE.replace("\"writer\"", "17")).unwrap_err();
        assert!(!error.contains("not-a-real-password"), "{error}");
        let error =
            HostConfiguration::parse(&SAMPLE.replace("\"writer\"", r#""wr\"iter""#)).unwrap_err();
        assert!(!error.contains("wr\"iter"), "{error}");
    }

    /// #2102: the sources the host keeps the read positions of. Absent (an older server) is
    /// `None`, which removes nothing; an empty list is `Some`, which lets the gone ones go.
    #[test]
    fn known_sources_are_component_ids_and_absent_is_not_empty() {
        assert_eq!(
            HostConfiguration::parse(SAMPLE).unwrap().known_sources,
            None
        );
        let with = |list: &str| {
            SAMPLE.replacen(
                "\"version\": \"rules-7\",",
                &format!("\"version\": \"rules-7\", \"knownSources\": {list},"),
                1,
            )
        };
        assert_eq!(
            HostConfiguration::parse(&with("[]")).unwrap().known_sources,
            Some(BTreeSet::new())
        );
        assert_eq!(
            HostConfiguration::parse(&with(r#"["src-b", "src-a"]"#))
                .unwrap()
                .known_sources,
            Some(BTreeSet::from(["src-a".to_string(), "src-b".to_string()]))
        );
        for bad in [
            r#"["../src-a"]"#,
            r#"["Src-a"]"#,
            r#"[""]"#,
            r#"["src a"]"#,
            r#"[17]"#,
            r#""src-a""#,
        ] {
            assert!(HostConfiguration::parse(&with(bad)).is_err(), "{bad}");
        }
        let too_many = format!(
            "[{}]",
            (0..=MAX_KNOWN_SOURCES)
                .map(|i| format!("\"src-{i}\""))
                .collect::<Vec<_>>()
                .join(",")
        );
        assert!(HostConfiguration::parse(&with(&too_many)).is_err());
        // What the probe hands over is what it was sent: the field survives a round trip.
        let parsed = HostConfiguration::parse(&with(r#"["src-a"]"#)).unwrap();
        let again = HostConfiguration::parse(&serde_json::to_string(&parsed).unwrap()).unwrap();
        assert_eq!(again.known_sources, parsed.known_sources);
        let absent = serde_json::to_string(&HostConfiguration::parse(SAMPLE).unwrap()).unwrap();
        assert!(!absent.contains("knownSources"), "{absent}");
    }

    fn file(name: &str, spec: Value) -> ConfigFile {
        ConfigFile {
            name: name.into(),
            version: "v1".into(),
            spec,
        }
    }

    fn folder_source(host: Option<&str>) -> Value {
        let mut source = serde_json::json!({
            "type": "file", "include": ["/var/log/app/*.log"], "maxLineBytes": 4194304,
            "retentionSecs": 86400, "logFilesOnly": true
        });
        if let Some(host) = host {
            source["host"] = Value::String(host.into());
        }
        source
    }

    /// What the server composes for two hosts' folders and one unmarked source (#2118, part 4):
    /// host-a's folder with its stamp, host-b's with a parsing and a route, the shared pipeline
    /// reading every stamp, `p-<key>-out` and route output, one pipeline chain and one file fed by
    /// host-b's source only.
    fn two_hosts() -> HostConfiguration {
        use serde_json::json;
        HostConfiguration {
            version: "cfg-1".into(),
            files: vec![
                file(
                    "source-a.json",
                    json!({
                        "sources": {"src-a": folder_source(Some("host-a"))},
                        "transforms": {"stamp-a": {"type": "remap", "inputs": ["src-a"], "source": "."}}
                    }),
                ),
                file(
                    "source-b.json",
                    json!({
                        "sources": {"src-b": folder_source(Some("host-b"))},
                        "transforms": {
                            "stamp-b": {"type": "remap", "inputs": ["src-b"], "source": "."},
                            "p-b-mask": {"type": "remap", "inputs": ["stamp-b"], "source": ".",
                                         "dropOnError": true, "rerouteDropped": true},
                            "p-b-mask_failed": {"type": "remap", "inputs": ["p-b-mask.dropped"], "source": "."},
                            "p-b-out": {"type": "remap", "inputs": ["p-b-mask", "p-b-mask_failed"], "source": "."},
                            "r-b": {"type": "route", "inputs": ["stamp-b"], "route": {"x": "true"}}
                        }
                    }),
                ),
                file(
                    "source-c.json",
                    json!({
                        "sources": {"src-c": folder_source(None)},
                        "transforms": {"stamp-c": {"type": "remap", "inputs": ["src-c"], "source": "."}}
                    }),
                ),
                file(
                    "only-b.json",
                    json!({"transforms": {"x-b": {"type": "filter", "inputs": ["r-b.x"], "condition": "true"}}}),
                ),
                file(
                    "pipeline.json",
                    json!({
                        "transforms": {
                            "logs_mask": {"type": "remap", "source": ".", "rerouteDropped": true,
                                          "inputs": ["stamp-a", "p-b-out", "r-b.x", "r-b._unmatched", "stamp-c"]},
                            "logs_mask_failed": {"type": "remap", "inputs": ["logs_mask.dropped"], "source": "."},
                            "logs_class": {"type": "route", "inputs": ["logs_mask", "logs_mask_failed"],
                                           "route": {"short": "true"}, "rerouteUnmatched": false},
                            "b_only": {"type": "filter", "inputs": ["p-b-out"], "condition": "true"}
                        },
                        "sinks": {
                            "store-short": {"type": "http", "inputs": ["logs_class.short"]},
                            "store-b": {"type": "http", "inputs": ["b_only"]}
                        }
                    }),
                ),
            ],
            secrets: Secrets::default(),
            known_sources: Some(BTreeSet::from(["src-old".to_string()])),
        }
    }

    fn names(list: &[&str]) -> Vec<String> {
        list.iter().map(|name| (*name).to_string()).collect()
    }

    fn file_names(configuration: &HostConfiguration) -> Vec<&str> {
        configuration
            .files
            .iter()
            .map(|file| file.name.as_str())
            .collect()
    }

    fn spec_of<'a>(configuration: &'a HostConfiguration, name: &str) -> &'a Value {
        &configuration
            .files
            .iter()
            .find(|file| file.name == name)
            .unwrap()
            .spec
    }

    /// #2118, part 4: host-a keeps its own and the unmarked source; host-b's file goes, with
    /// every input naming one of its components and what then reads nothing; the version stays;
    /// host-b's source keeps its read positions.
    #[test]
    fn a_source_marked_for_another_host_is_left_out_silently() {
        let sent = two_hosts();
        for host in [
            names(&["host-a"]),
            names(&["HOST-A"]),
            names(&["other", "Host-A"]),
        ] {
            let mine = sent.for_host(&host);
            assert_eq!(
                file_names(&mine),
                ["source-a.json", "source-c.json", "pipeline.json"],
                "{host:?}"
            );
            assert_eq!(mine.version, "cfg-1");
            assert_eq!(
                spec_of(&mine, "source-a.json"),
                spec_of(&sent, "source-a.json")
            );
            assert_eq!(
                spec_of(&mine, "source-c.json"),
                spec_of(&sent, "source-c.json")
            );
            let pipeline = spec_of(&mine, "pipeline.json");
            assert_eq!(
                pipeline["transforms"]["logs_mask"]["inputs"],
                serde_json::json!(["stamp-a", "stamp-c"])
            );
            assert_eq!(
                pipeline["transforms"]["logs_class"],
                spec_of(&sent, "pipeline.json")["transforms"]["logs_class"]
            );
            assert!(pipeline["transforms"].get("b_only").is_none());
            assert!(pipeline["sinks"].get("store-b").is_none());
            assert!(pipeline["sinks"].get("store-short").is_some());
            assert_eq!(
                mine.known_sources,
                Some(BTreeSet::from(["src-b".to_string(), "src-old".to_string()]))
            );
            assert!(mine.check().is_ok());
        }
        // host-b: the other way round.
        let theirs = sent.for_host(&names(&["host-b"]));
        assert_eq!(
            file_names(&theirs),
            [
                "source-b.json",
                "source-c.json",
                "only-b.json",
                "pipeline.json"
            ]
        );
        assert_eq!(
            spec_of(&theirs, "pipeline.json")["transforms"]["logs_mask"]["inputs"],
            serde_json::json!(["p-b-out", "r-b.x", "r-b._unmatched", "stamp-c"])
        );
        // Both hosts: everything as sent.
        assert_eq!(sent.for_host(&names(&["host-a", "host-b"])), sent);
    }

    /// No names could be read: no marked source is this host's; the unmarked one goes on.
    #[test]
    fn a_host_without_names_reads_no_marked_source() {
        let mine = two_hosts().for_host(&[]);
        assert_eq!(file_names(&mine), ["source-c.json", "pipeline.json"]);
        assert_eq!(
            spec_of(&mine, "pipeline.json")["transforms"]["logs_mask"]["inputs"],
            serde_json::json!(["stamp-c"])
        );
        assert_eq!(
            mine.known_sources,
            Some(BTreeSet::from([
                "src-a".to_string(),
                "src-b".to_string(),
                "src-old".to_string()
            ]))
        );
    }

    /// A configuration with no marked source, or the marks of this host only, is the same value;
    /// no `knownSources` stays none; a mark that is no host name is left for the schema to refuse.
    #[test]
    fn what_is_not_another_hosts_goes_on_unchanged() {
        let mut sent = two_hosts();
        sent.files.retain(|file| file.name != "source-b.json");
        sent.files[0].spec["sources"]["src-a"]
            .as_object_mut()
            .unwrap()
            .remove("host");
        assert_eq!(sent.for_host(&[]), sent);
        let mut bad = two_hosts();
        bad.files[1].spec["sources"]["src-b"]["host"] = Value::String("host b".into());
        let kept = bad.for_host(&names(&["host-a"]));
        assert!(file_names(&kept).contains(&"source-b.json"));
        bad.files[1].spec["sources"]["src-b"]["host"] = serde_json::json!(17);
        assert!(file_names(&bad.for_host(&names(&["host-a"]))).contains(&"source-b.json"));
        // A mark on another type of source is not a folder's: the schema refuses it.
        let mut journal = two_hosts();
        journal.files[1].spec["sources"]["src-b"] = serde_json::json!({"type": "journald", "includeUnits": ["a.service"], "host": "host-b"});
        assert!(file_names(&journal.for_host(&names(&["host-a"]))).contains(&"source-b.json"));
        let mut unknown = two_hosts();
        unknown.known_sources = None;
        assert_eq!(unknown.for_host(&names(&["host-a"])).known_sources, None);
        // At most MAX_KNOWN_SOURCES: past that, the configuration stays one the applier takes.
        let mut full = two_hosts();
        full.known_sources = Some((0..MAX_KNOWN_SOURCES).map(|i| format!("src-{i}")).collect());
        let mine = full.for_host(&names(&["host-a"]));
        assert_eq!(
            mine.known_sources.as_ref().unwrap().len(),
            MAX_KNOWN_SOURCES
        );
        assert!(mine.check().is_ok());
    }

    #[test]
    fn a_linux_host_goes_by_its_name_and_its_first_label() {
        assert_eq!(
            linux_host_names("web-1.prod.example.com"),
            ["web-1.prod.example.com", "web-1"]
        );
        assert_eq!(linux_host_names("garage"), ["garage"]);
        assert_eq!(linux_host_names(" garage\n"), ["garage"]);
        assert!(linux_host_names("").is_empty());
        assert_eq!(linux_host_names(".local"), [".local"]);
        let names = linux_host_names("Web-1.prod.example.com");
        assert!(is_this_host("WEB-1", &names));
        assert!(is_this_host("web-1.PROD.example.com", &names));
        assert!(!is_this_host("web-1.prod", &names));
        assert!(!is_this_host("web-2", &names));
    }

    #[test]
    fn host_names_are_the_servers_shape() {
        for good in ["a", "A1", "1a", "host-a.example_1", &"a".repeat(253)] {
            assert!(valid_host_name(good), "{good}");
        }
        for bad in [
            "",
            "-a",
            ".a",
            "_a",
            "a b",
            "a/b",
            "a\\b",
            "hôte",
            &"a".repeat(254),
        ] {
            assert!(!valid_host_name(bad), "{bad}");
        }
    }

    /// The names are read from the system: never empty on a host this crate runs on. On Windows
    /// the NetBIOS name is `COMPUTERNAME`, what a .NET application reports.
    #[test]
    fn this_host_has_names() {
        let names = this_host_names();
        assert!(!names.is_empty());
        #[cfg(windows)]
        {
            let netbios = std::env::var("COMPUTERNAME").unwrap();
            assert!(is_this_host(&netbios, &names), "{netbios} {names:?}");
        }
    }

    #[cfg(unix)]
    #[test]
    fn the_file_must_be_private_and_owned_by_an_allowed_user() {
        use std::os::unix::fs::{MetadataExt, PermissionsExt};
        let dir = std::env::temp_dir().join(format!("hsm-hostconf-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&dir);
        std::fs::create_dir_all(&dir).unwrap();
        let path = dir.join("host-configuration.json");
        std::fs::write(&path, SAMPLE).unwrap();
        let me = std::fs::metadata(&path).unwrap().uid();
        std::fs::set_permissions(&path, std::fs::Permissions::from_mode(0o644)).unwrap();
        assert!(HostConfiguration::read_from(&path, &[me]).is_err());
        std::fs::set_permissions(&path, std::fs::Permissions::from_mode(0o600)).unwrap();
        assert!(HostConfiguration::read_from(&path, &[me]).is_ok());
        assert!(HostConfiguration::read_from(&path, &[me + 1]).is_err());
        let link = dir.join("link.json");
        std::os::unix::fs::symlink(&path, &link).unwrap();
        assert!(HostConfiguration::read_from(&link, &[me]).is_err());
        // A FIFO is refused at once, not waited on.
        let fifo = dir.join("fifo.json");
        let name = std::ffi::CString::new(fifo.to_string_lossy().as_bytes()).unwrap();
        // SAFETY: mkfifo with a NUL-terminated path.
        assert_eq!(unsafe { libc::mkfifo(name.as_ptr(), 0o600) }, 0);
        assert!(HostConfiguration::read_from(&fifo, &[me]).is_err());
        std::fs::remove_dir_all(&dir).unwrap();
    }
}
