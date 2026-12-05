//! The host's own limits on product logs: `/etc/hsm-linux-probe/logs-policy.json`.
//!
//! Whoever writes the host configuration (the probe, from the server's message) decides what Vector
//! reads, where it sends it and what the helper deletes. This file, which only root writes, bounds
//! all three, and the host configuration can only narrow it:
//!
//! * `sinkHosts` — the only hosts an `http` sink may post to (exact names, compared without case);
//!   none by default, so nothing is shipped until the operator (or the server bundle's
//!   `install.sh`) names the log store;
//! * `readRoots` — the folders a `file` source may read under (default `/var/log`);
//! * `deletionRoots` — the folders delivered files may be deleted under (default `/var/log/hsm`);
//!   a source deletes outside `/var/log/hsm` only when it also says `deleteOutsideRoot`;
//! * `minRetentionSecs` — no source keeps a delivered file for less (default one day).
//!
//! A missing file means the defaults. A file that is not a regular root-owned file, is writable by
//! anyone but root, or does not parse is an error, and the helper then applies nothing and deletes
//! nothing.
//!
//! Every sink is checked by [`Policy::check_sink`], the one place a server signature over the
//! configuration would also be checked, if the owner chooses signatures over this list.

use std::path::{Component, Path, PathBuf};

use serde::{Deserialize, Serialize};

/// Where the package and the operator keep it.
pub const DEFAULT_PATH: &str = "/etc/hsm-linux-probe/logs-policy.json";
/// The conventional root of product logs (ADR-0026).
pub const CONVENTIONAL_ROOT: &str = "/var/log/hsm";

/// The policy, as read.
#[derive(Clone, Debug, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
pub struct Policy {
    #[serde(default)]
    pub sink_hosts: Vec<String>,
    #[serde(default = "default_read_roots")]
    pub read_roots: Vec<PathBuf>,
    #[serde(default = "default_deletion_roots")]
    pub deletion_roots: Vec<PathBuf>,
    #[serde(default = "default_min_retention_secs")]
    pub min_retention_secs: u64,
}

fn default_read_roots() -> Vec<PathBuf> {
    vec![PathBuf::from("/var/log")]
}

fn default_deletion_roots() -> Vec<PathBuf> {
    vec![PathBuf::from(CONVENTIONAL_ROOT)]
}

fn default_min_retention_secs() -> u64 {
    86_400
}

impl Default for Policy {
    fn default() -> Self {
        Self {
            sink_hosts: Vec::new(),
            read_roots: default_read_roots(),
            deletion_roots: default_deletion_roots(),
            min_retention_secs: default_min_retention_secs(),
        }
    }
}

/// `path` is absolute and has no `.`, `..` or empty component.
pub fn is_plain_absolute(path: &Path) -> bool {
    path.is_absolute()
        && path
            .components()
            .all(|component| matches!(component, Component::RootDir | Component::Normal(_)))
        && !path.as_os_str().to_string_lossy().contains("//")
}

/// `path` is `root` or below it, component by component (not as text).
pub fn is_under(path: &Path, root: &Path) -> bool {
    path.starts_with(root)
}

impl Policy {
    pub fn parse(text: &str) -> Result<Policy, String> {
        let policy: Policy = serde_json::from_str(text)
            .map_err(|error| format!("{DEFAULT_PATH} does not parse: {error}"))?;
        policy.check()?;
        Ok(policy)
    }

    fn check(&self) -> Result<(), String> {
        for host in &self.sink_hosts {
            if !valid_host(host) {
                return Err(format!("sinkHosts: '{host}' is not a host name"));
            }
        }
        for (what, roots) in [
            ("readRoots", &self.read_roots),
            ("deletionRoots", &self.deletion_roots),
        ] {
            for root in roots {
                // A deletion root becomes a ReadWritePaths= entry of the unit: a space, quote,
                // backslash or `%` there would make it another path or a specifier.
                let printable = root.to_str().is_some_and(|text| {
                    text.bytes()
                        .all(|b| b.is_ascii_graphic() && !b"\"'\\%".contains(&b))
                });
                if !is_plain_absolute(root) || root == Path::new("/") || !printable {
                    return Err(format!(
                        "{what}: '{}' is not an absolute folder below / (printable ASCII, no space, quote, '\\' or '%')",
                        root.display()
                    ));
                }
            }
        }
        Ok(())
    }

    /// Read it from `path`: a missing file is the defaults; anything else must be a regular file
    /// owned by root that only root may write. Opened without following a link and without
    /// blocking (a FIFO is refused, not waited on).
    #[cfg(unix)]
    pub fn read_from(path: &Path) -> Result<Policy, String> {
        use std::os::unix::fs::MetadataExt;
        let (metadata, text) = match read_regular(path, 1 << 20) {
            Ok(read) => read,
            Err(error) if error.kind() == std::io::ErrorKind::NotFound => {
                return Ok(Policy::default())
            }
            Err(error) => return Err(format!("cannot read {}: {error}", path.display())),
        };
        if metadata.uid() != 0 || metadata.mode() & 0o022 != 0 {
            return Err(format!(
                "{} must be owned by root and writable by root only (uid {}, mode {:o})",
                path.display(),
                metadata.uid(),
                metadata.mode() & 0o7777
            ));
        }
        Policy::parse(&text)
    }

    /// The single check of a sink's destination. `host` is the host part of its `https` URI.
    /// A signature check of the server's configuration would go here too: the policy would then
    /// hold the server's public key instead of (or besides) the list of hosts.
    pub fn check_sink(&self, host: &str) -> Result<(), String> {
        if self
            .sink_hosts
            .iter()
            .any(|allowed| allowed.eq_ignore_ascii_case(host))
        {
            Ok(())
        } else {
            Err(format!(
                "sink host '{host}' is not in sinkHosts of {DEFAULT_PATH}"
            ))
        }
    }

    /// A `file` source may read under `prefix` (the part of a pattern before its first wildcard).
    pub fn check_read(&self, prefix: &Path) -> Result<(), String> {
        if self.read_roots.iter().any(|root| is_under(prefix, root)) {
            Ok(())
        } else {
            Err(format!(
                "'{}' is not under readRoots of {DEFAULT_PATH}",
                prefix.display()
            ))
        }
    }

    /// May a delivered file at `path` be deleted, for a source that does or does not allow
    /// deleting outside the conventional root ([`CONVENTIONAL_ROOT`]; tests use another)? A
    /// textual check of a plain absolute path; the delete itself opens the folder beneath its
    /// root without following links (`crate::folder`).
    pub fn may_delete(&self, path: &Path, delete_outside_root: bool, conventional: &Path) -> bool {
        is_plain_absolute(path)
            && self.deletion_roots.iter().any(|root| is_under(path, root))
            && (delete_outside_root || is_under(path, conventional))
    }

    /// The deletion root `path` is under (the deepest), to open folders beneath it.
    pub fn deletion_root_of(&self, path: &Path) -> Option<&Path> {
        self.deletion_roots
            .iter()
            .filter(|root| is_under(path, root))
            .max_by_key(|root| root.components().count())
            .map(PathBuf::as_path)
    }

    /// `ReadWritePaths=` of the helper's unit for the deletion roots (a drop-in written from this
    /// file by `hsm-linux-probe-logs --write-unit-drop-in`): the unit is read-only everywhere
    /// else.
    pub fn unit_drop_in(&self) -> String {
        let mut text = String::from(
            "# Written by hsm-linux-probe-logs --write-unit-drop-in from /etc/hsm-linux-probe/logs-policy.json\n\
             # (deletionRoots). Run it again and `systemctl daemon-reload` after editing that file.\n\
             [Service]\n",
        );
        for root in &self.deletion_roots {
            // '-': a root that does not exist yet does not stop the unit.
            text.push_str(&format!("ReadWritePaths=-{}\n", root.display()));
        }
        text
    }
}

fn valid_host(host: &str) -> bool {
    (1..=253).contains(&host.len())
        && host
            .bytes()
            .all(|b| b.is_ascii_alphanumeric() || b == b'-' || b == b'.')
        && !host.starts_with('.')
        && !host.ends_with('.')
}

/// Open `path` as a regular file without following a link or blocking, and read at most `limit`
/// bytes of it.
#[cfg(unix)]
pub fn read_regular(path: &Path, limit: u64) -> std::io::Result<(std::fs::Metadata, String)> {
    use std::io::Read;
    use std::os::unix::fs::OpenOptionsExt;
    let file = std::fs::OpenOptions::new()
        .read(true)
        .custom_flags(libc::O_NOFOLLOW | libc::O_NONBLOCK)
        .open(path)?;
    let metadata = file.metadata()?;
    if !metadata.is_file() {
        return Err(std::io::Error::new(
            std::io::ErrorKind::InvalidData,
            "not a regular file",
        ));
    }
    if metadata.len() > limit {
        return Err(std::io::Error::new(
            std::io::ErrorKind::InvalidData,
            format!("larger than {limit} bytes"),
        ));
    }
    let mut text = String::new();
    file.take(limit).read_to_string(&mut text)?;
    Ok((metadata, text))
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn defaults_ship_nothing_and_delete_only_under_the_conventional_root() {
        let policy = Policy::parse("{}").unwrap();
        assert_eq!(policy, Policy::default());
        assert!(policy.check_sink("logs.example.com").is_err());
        assert!(policy.check_read(Path::new("/var/log/hsm/app")).is_ok());
        assert!(policy.check_read(Path::new("/etc")).is_err());
        assert!(policy.check_read(Path::new("/var/logs")).is_err());
        let conventional = Path::new(CONVENTIONAL_ROOT);
        assert!(policy.may_delete(Path::new("/var/log/hsm/app/a.log"), false, conventional));
        assert!(!policy.may_delete(Path::new("/var/log/other/a.log"), true, conventional));
        assert!(!policy.may_delete(Path::new("/var/log/hsm/../a.log"), true, conventional));
    }

    #[test]
    fn the_host_configuration_can_only_narrow_it() {
        let policy = Policy::parse(
            r#"{"sinkHosts": ["Logs.Example.com"], "deletionRoots": ["/var/log/hsm", "/srv/app/logs"]}"#,
        )
        .unwrap();
        assert!(policy.check_sink("logs.example.com").is_ok());
        assert!(policy.check_sink("evil.example.com").is_err());
        // Outside the conventional root only with the source's consent, and only under a root.
        let conventional = Path::new(CONVENTIONAL_ROOT);
        assert!(!policy.may_delete(Path::new("/srv/app/logs/a.log"), false, conventional));
        assert!(policy.may_delete(Path::new("/srv/app/logs/a.log"), true, conventional));
        assert!(!policy.may_delete(Path::new("/srv/other/a.log"), true, conventional));
        assert_eq!(
            policy.deletion_root_of(Path::new("/srv/app/logs/x/a.log")),
            Some(Path::new("/srv/app/logs"))
        );
        assert!(policy
            .unit_drop_in()
            .contains("ReadWritePaths=-/srv/app/logs\n"));
    }

    /// The file the package seeds is the defaults, written out.
    #[test]
    fn the_packaged_example_is_the_defaults() {
        let example = include_str!("../../packaging/logs-policy.example.json");
        assert_eq!(Policy::parse(example).unwrap(), Policy::default());
    }

    #[test]
    fn bad_policies_are_refused() {
        for text in [
            r#"{"deletionRoots": ["var/log"]}"#,
            r#"{"deletionRoots": ["/var/log/../etc"]}"#,
            r#"{"readRoots": ["/"]}"#,
            r#"{"sinkHosts": ["a b"]}"#,
            r#"{"sinkHosts": ["user@host"]}"#,
            r#"{"unknown": 1}"#,
            // A deletion root becomes a ReadWritePaths= line: no second path, quote or specifier.
            r#"{"deletionRoots": ["/var/log/hsm /etc"]}"#,
            r#"{"deletionRoots": ["/var/log/\"x\""]}"#,
            r#"{"deletionRoots": ["/var/log/%h"]}"#,
            r#"{"deletionRoots": ["/var/log/a\\b"]}"#,
            r#"{"deletionRoots": ["/var/log/a\nReadWritePaths=/etc"]}"#,
            r#"{"readRoots": ["/var/log/\t"]}"#,
        ] {
            assert!(Policy::parse(text).is_err(), "{text}");
        }
    }

    #[cfg(unix)]
    #[test]
    fn only_a_regular_file_is_read_and_a_fifo_does_not_block() {
        let dir = std::env::temp_dir().join(format!("hsm-policy-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&dir);
        std::fs::create_dir_all(&dir).unwrap();
        assert_eq!(
            Policy::read_from(&dir.join("missing.json")).unwrap(),
            Policy::default()
        );
        let fifo = dir.join("fifo.json");
        let name = std::ffi::CString::new(fifo.to_string_lossy().as_bytes()).unwrap();
        // SAFETY: mkfifo with a NUL-terminated path.
        assert_eq!(unsafe { libc::mkfifo(name.as_ptr(), 0o600) }, 0);
        assert!(Policy::read_from(&fifo).is_err());
        let link = dir.join("link.json");
        std::os::unix::fs::symlink("/etc/hostname", &link).unwrap();
        assert!(Policy::read_from(&link).is_err());
        std::fs::remove_dir_all(&dir).unwrap();
    }
}
