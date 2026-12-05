//! The host configuration: everything the server decides for this host's Vector, as the helper
//! takes it in.
//!
//! This is an internal interface between the probe and its root helper, not the server's message:
//! the server-to-agent format is step 3's (#2038), and the probe turns that message into this
//! file. Until then tests and fixtures write it. It holds:
//!
//! * `files` — the Vector configuration files the server generated for this host (one per log
//!   source, plus whatever shared files it chooses), each with the rule version it came with;
//! * `sources` — per `file` source, what the deletion rule needs that the configuration does not
//!   say: the retention, the `max_line_bytes` it expects, whether files outside the conventional
//!   root may be deleted;
//! * `secrets` — the log store's write logins, for Vector's `file` secret backend.
//!
//! It holds credentials, so the helper reads it only from a regular file that nobody but its owner
//! can read, owned by root or by the probe's user (`read_from`).

use std::collections::{BTreeMap, BTreeSet};
use std::fmt;
use std::path::Path;

use serde::{Deserialize, Serialize};

/// The name of the base file, which the helper writes itself.
pub const BASE_FILE: &str = "00-base.json";

/// What the server says about one log source, besides its Vector configuration.
#[derive(Clone, Debug, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
pub struct SourcePolicy {
    /// The id of the `file` source in the configuration.
    pub id: String,
    /// The retention of the log's storage class: a delivered file stays at least this long.
    pub retention_secs: u64,
    /// The source's `max_line_bytes`; must equal the configuration's (fail closed otherwise).
    pub max_line_bytes: u64,
    /// Delete delivered files outside the conventional root (`/var/log/hsm`) too. Off unless the
    /// server says so.
    #[serde(default)]
    pub delete_outside_root: bool,
}

/// One generated Vector configuration file.
#[derive(Clone, Debug, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
pub struct ConfigFile {
    /// `<name>.json`: lower-case letters, digits, `-` and `_`.
    pub name: String,
    /// The rule version this file was generated from, reported back as applied or refused.
    pub version: String,
    /// The JSON text, written as it is.
    pub content: String,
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
    pub sources: Vec<SourcePolicy>,
    #[serde(default)]
    pub secrets: Secrets,
}

impl HostConfiguration {
    pub fn parse(text: &str) -> Result<Self, String> {
        let configuration: HostConfiguration = serde_json::from_str(text)
            // serde's message names the field, never a value.
            .map_err(|error| format!("not a host configuration: {error}"))?;
        configuration.check()?;
        Ok(configuration)
    }

    /// Read it from `path`: a regular file (not a link), readable by its owner only, owned by one
    /// of `owners`.
    #[cfg(unix)]
    pub fn read_from(path: &Path, owners: &[u32]) -> Result<Self, String> {
        use std::io::Read;
        use std::os::unix::fs::{MetadataExt, OpenOptionsExt};
        let mut file = std::fs::OpenOptions::new()
            .read(true)
            .custom_flags(libc::O_NOFOLLOW)
            .open(path)
            .map_err(|error| format!("cannot open {}: {error}", path.display()))?;
        let metadata = file
            .metadata()
            .map_err(|error| format!("cannot stat {}: {error}", path.display()))?;
        if !metadata.is_file() {
            return Err(format!("{} is not a regular file", path.display()));
        }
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
        let mut text = String::new();
        file.read_to_string(&mut text)
            .map_err(|error| format!("cannot read {}: {error}", path.display()))?;
        Self::parse(&text)
    }

    /// The rules every configuration must follow, whatever the server sent.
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
        let mut ids = BTreeSet::new();
        for source in &self.sources {
            if !ids.insert(source.id.as_str()) {
                return Err(format!("source '{}' is given twice", source.id));
            }
            if source.max_line_bytes == 0 {
                return Err(format!("source '{}' has max_line_bytes 0", source.id));
            }
        }
        for key in self.secrets.0.keys() {
            if !valid_secret_key(key) {
                return Err(format!(
                    "secret key '{key}' is not 1-128 of letters, digits, '_', '-' or '.'"
                ));
            }
        }
        Ok(())
    }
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

#[cfg(test)]
mod tests {
    use super::*;

    const SAMPLE: &str = r#"{
        "version": "rules-7",
        "files": [{"name": "app.json", "version": "rules-7", "content": "{}"}],
        "sources": [{"id": "app", "retentionSecs": 2592000, "maxLineBytes": 4194304}],
        "secrets": {"short_user": "writer", "short_password": "not-a-real-password"}
    }"#;

    #[test]
    fn a_configuration_parses_and_never_prints_a_secret() {
        let configuration = HostConfiguration::parse(SAMPLE).expect("parse");
        assert_eq!(configuration.version, "rules-7");
        assert_eq!(configuration.files[0].name, "app.json");
        assert!(!configuration.sources[0].delete_outside_root);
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
            ("4194304", "0"),
            ("\"retentionSecs\"", "\"retention\""),
        ] {
            let text = SAMPLE.replacen(from, to, 1);
            assert!(HostConfiguration::parse(&text).is_err(), "{to}");
        }
        let twice = SAMPLE.replace(
            r#"[{"name": "app.json", "version": "rules-7", "content": "{}"}]"#,
            r#"[{"name": "a.json", "version": "1", "content": "{}"}, {"name": "a.json", "version": "1", "content": "{}"}]"#,
        );
        assert!(HostConfiguration::parse(&twice).is_err());
        // A parse error names no value.
        let error = HostConfiguration::parse(&SAMPLE.replace("\"writer\"", "17")).unwrap_err();
        assert!(!error.contains("not-a-real-password"), "{error}");
    }

    #[cfg(unix)]
    #[test]
    fn the_file_must_be_private_and_owned_by_an_allowed_user() {
        use std::os::unix::fs::{MetadataExt, PermissionsExt};
        let dir = std::env::temp_dir().join(format!("hsm-hostconf-{}", std::process::id()));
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
        std::fs::remove_dir_all(&dir).unwrap();
    }
}
