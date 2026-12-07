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
//! It holds credentials, so the helper reads it only from a regular file that nobody but its owner
//! can read, owned by root or by the probe's user (`read_from`). What it may ask for is bounded by
//! the host's policy (`crate::policy`), which only root writes.

use std::collections::{BTreeMap, BTreeSet};
use std::fmt;
#[cfg(unix)]
use std::path::Path;

use serde::{Deserialize, Serialize};
use serde_json::Value;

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
