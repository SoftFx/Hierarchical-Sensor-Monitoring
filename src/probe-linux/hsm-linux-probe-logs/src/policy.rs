//! The host's own limits on product logs: `/etc/hsm-linux-probe/logs-policy.json`.
//!
//! Whoever writes the host configuration (the probe, from the server's message) decides what Vector
//! reads, where it sends it and what the helper deletes. This file, which only root writes, bounds
//! all three, and the host configuration can only narrow it:
//!
//! * `sinkHosts` — the only hosts an `http` sink may post to (exact names, compared without case);
//!   none by default, so nothing is shipped until the operator (or the server bundle's
//!   `install.sh`) names the log store;
//! * `readRoots` — the folders a `file` source may read under (default `/var/log/hsm`); also the
//!   only log folders Vector's unit sees at all ([`Policy::vector_drop_in`]), bound from the read
//!   view ([`ViewKind`]: root mounts each one there before the unit starts, only when no other user
//!   can replace it, `nosymfollow`), so no link under them is followed at all;
//! * `deletionRoots` — the folders delivered files may be deleted under (default `/var/log/hsm`);
//!   a source deletes outside `/var/log/hsm` only when it also says `deleteOutsideRoot`; the only
//!   folders the helper's unit may write in ([`Policy::unit_drop_in`], `BindPaths=` from the delete
//!   view, never `ReadWritePaths=`, which follows a link put in a root's place);
//! * `minRetentionSecs` — no source keeps a delivered file for less (default one day);
//! * `journaldUnits` — the journal units a `journald` source may read: glob patterns over the unit
//!   name (`app-*.service`); none by default, so no journal is shipped;
//! * `containers` — container name prefixes a `docker_logs` source may read (Vector matches its
//!   container filters as prefixes too); none by default, so `docker_logs` is refused.
//!
//! A missing file means the defaults. A file that is not a regular root-owned file, is writable by
//! anyone but root, or does not parse is an error, and the helper then applies nothing and deletes
//! nothing.
//!
//! Every sink is checked by [`Policy::check_sink`], the one place a server signature over the
//! configuration would also be checked, if the owner chooses signatures over this list.

use std::path::{Path, PathBuf};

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
    #[serde(default)]
    pub journald_units: Vec<String>,
    #[serde(default)]
    pub containers: Vec<String>,
}

fn default_read_roots() -> Vec<PathBuf> {
    vec![PathBuf::from(CONVENTIONAL_ROOT)]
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
            journald_units: Vec::new(),
            containers: Vec::new(),
        }
    }
}

/// A container name or name prefix: what Docker allows in a name.
fn valid_container_prefix(prefix: &str) -> bool {
    (1..=128).contains(&prefix.len())
        && prefix
            .bytes()
            .next()
            .is_some_and(|b| b.is_ascii_alphanumeric())
        && prefix
            .bytes()
            .all(|b| b.is_ascii_alphanumeric() || b"_.-".contains(&b))
}

/// A unit name pattern: unit name characters plus the glob's `*`, `?`, `[`, `]`.
fn valid_unit_pattern(pattern: &str) -> bool {
    (1..=256).contains(&pattern.len())
        && pattern
            .bytes()
            .all(|b| b.is_ascii_alphanumeric() || b":_.@-*?[]".contains(&b))
}

/// `path` is absolute and has no `.`, `..` or empty component. Checked on the text:
/// `Path::components` drops an interior `.` silently.
pub fn is_plain_absolute(path: &Path) -> bool {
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
                // Roots become BindPaths= and BindReadOnlyPaths= entries of the units: a
                // space, quote, backslash, `%` or `:` there would make it another path, a
                // specifier or a bind destination.
                let printable = root.to_str().is_some_and(|text| {
                    text.bytes()
                        .all(|b| b.is_ascii_graphic() && !b"\"'\\%:".contains(&b))
                });
                if !is_plain_absolute(root) || root == Path::new("/") || !printable {
                    return Err(format!(
                        "{what}: '{}' is not an absolute folder below / (printable ASCII, no space, quote, '\\', '%' or ':')",
                        root.display()
                    ));
                }
            }
        }
        for pattern in &self.journald_units {
            if !valid_unit_pattern(pattern) {
                return Err(format!(
                    "journaldUnits: '{pattern}' is not a unit name pattern"
                ));
            }
            #[cfg(feature = "helper")]
            glob::Pattern::new(pattern)
                .map_err(|error| format!("journaldUnits: '{pattern}': {error}"))?;
        }
        for prefix in &self.containers {
            if !valid_container_prefix(prefix) {
                return Err(format!(
                    "containers: '{prefix}' is not a container name prefix"
                ));
            }
        }
        Ok(())
    }

    /// A `journald` source may read `unit` (as Vector reads it: `.service` added to a name
    /// without a dot) only when a `journaldUnits` pattern matches it.
    #[cfg(feature = "helper")]
    pub fn check_journald_unit(&self, unit: &str) -> Result<(), String> {
        let unit = if unit.contains('.') {
            unit.to_string()
        } else {
            format!("{unit}.service")
        };
        let allowed = self
            .journald_units
            .iter()
            .any(|pattern| glob::Pattern::new(pattern).is_ok_and(|pattern| pattern.matches(&unit)));
        if allowed {
            Ok(())
        } else {
            Err(format!(
                "journal unit '{unit}' is not in journaldUnits of {DEFAULT_PATH}"
            ))
        }
    }

    /// A `docker_logs` include filter. Vector includes a container whose name or id starts with
    /// it, so it must start with a `containers` prefix and contain a character a container id
    /// (hex) cannot, or it would also take every container whose id starts with it.
    pub fn check_container(&self, filter: &str) -> Result<(), String> {
        if !valid_container_prefix(filter) {
            return Err(format!(
                "container filter '{filter}' is not a container name"
            ));
        }
        if filter
            .bytes()
            .all(|b| b.is_ascii_digit() || (b'a'..=b'f').contains(&b))
        {
            return Err(format!(
                "container filter '{filter}' could also match container ids"
            ));
        }
        if self
            .containers
            .iter()
            .any(|prefix| filter.starts_with(prefix.as_str()))
        {
            Ok(())
        } else {
            Err(format!(
                "container filter '{filter}' is not under containers of {DEFAULT_PATH}"
            ))
        }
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

    /// The systemd drop-ins made from this file, as (path under the systemd unit folder, text);
    /// `hsm-linux-probe-logs --write-unit-drop-ins` writes them and the helper reports them when
    /// they no longer match the policy.
    pub fn unit_drop_ins(&self) -> [(&'static str, String); 2] {
        [
            (HELPER_DROP_IN, self.unit_drop_in()),
            (VECTOR_DROP_IN, self.vector_drop_in()),
        ]
    }

    /// The drop-ins under `folder` that do not hold what this policy makes (missing or edited
    /// after it), as one problem each: until they are written again the units still run with the
    /// folders of the old policy.
    pub fn stale_drop_ins(&self, folder: &Path) -> Vec<String> {
        self.unit_drop_ins()
            .into_iter()
            .filter_map(|(name, text)| {
                let path = folder.join(name);
                let current = std::fs::read_to_string(&path).ok();
                (current.as_deref() != Some(text.as_str())).then(|| {
                    format!(
                        "{} does not match {DEFAULT_PATH}: run `hsm-linux-probe-logs --write-unit-drop-ins`, \
                         `systemctl daemon-reload` and `systemctl try-restart hsm-linux-probe-logs hsm-vector`",
                        path.display()
                    )
                })
            })
            .collect()
    }

    /// The roots of a view that are not under another one of it (the outer one already holds
    /// them), each once.
    pub fn outermost(roots: &[PathBuf]) -> Vec<&Path> {
        let mut out: Vec<&Path> = Vec::new();
        for root in roots {
            let covered = roots
                .iter()
                .any(|other| other != root && is_under(root, other));
            if !covered && !out.contains(&root.as_path()) {
                out.push(root);
            }
        }
        out
    }

    /// The roots of a view: the read roots for Vector's, the deletion roots for the helper's.
    pub fn view_roots(&self, kind: ViewKind) -> Vec<&Path> {
        match kind {
            ViewKind::Read => Self::outermost(&self.read_roots),
            ViewKind::Delete => Self::outermost(&self.deletion_roots),
        }
    }

    /// The helper unit's deletion roots: each bound read-write from its view
    /// (`hsm-linux-probe-logs --prepare-view delete`, run as root before the unit starts), the
    /// unit being read-only everywhere else. A root the view does not hold (a link, or a parent
    /// another user may change) stays read-only.
    pub fn unit_drop_in(&self) -> String {
        let mut text = String::from(
            "# Written by hsm-linux-probe-logs --write-unit-drop-ins from /etc/hsm-linux-probe/logs-policy.json\n\
             # (deletionRoots). Run it again and `systemctl daemon-reload` after editing that file.\n\
             [Service]\n",
        );
        for root in self.view_roots(ViewKind::Delete) {
            // '-': a root the view does not hold does not stop the unit.
            text.push_str(&format!(
                "BindPaths=-{}:{}\n",
                ViewKind::Delete.path_of(root).display(),
                root.display()
            ));
        }
        text
    }

    /// What Vector's unit sees of the host besides the fixed paths of the unit itself: the unit
    /// starts from an empty read-only root (`TemporaryFileSystem=/:ro`), and this drop-in binds the
    /// read roots from their view (`hsm-linux-probe-logs --prepare-view read`, run as root before
    /// Vector starts: binds that follow no link, of roots no other user can replace), the journal
    /// only when `journaldUnits` names a unit and the Docker socket only when `containers` names a
    /// prefix. A link under a read root is not followed at all.
    pub fn vector_drop_in(&self) -> String {
        let mut text = String::from(
            "# Written by hsm-linux-probe-logs --write-unit-drop-ins from /etc/hsm-linux-probe/logs-policy.json\n\
             # (readRoots, journaldUnits, containers): the host folders Vector sees. Run it again,\n\
             # `systemctl daemon-reload` and `systemctl try-restart hsm-vector` after editing that file.\n\
             [Service]\n",
        );
        for root in self.view_roots(ViewKind::Read) {
            // '-': a root the view does not hold does not stop the unit.
            text.push_str(&format!(
                "BindReadOnlyPaths=-{}:{}\n",
                ViewKind::Read.path_of(root).display(),
                root.display()
            ));
        }
        if !self.journald_units.is_empty() {
            // journalctl finds the journal of this machine by its id.
            text.push_str(
                "BindReadOnlyPaths=-/var/log/journal -/run/log/journal -/etc/machine-id\n",
            );
        }
        if !self.containers.is_empty() {
            // Connecting to it also needs the docker group (docker-access.sh's docker.conf).
            text.push_str("BindPaths=-/var/run/docker.sock\n");
        }
        text
    }
}

/// Where root prepares the folders the units bind (`crate::view`): binds of the policy's roots
/// that follow no link, made only of roots no other user can replace.
pub const VIEW_DIR: &str = "/run/hsm-linux-probe-view";

/// Which roots a view holds, and for which unit.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum ViewKind {
    /// The read roots, read-only, for Vector's unit.
    Read,
    /// The deletion roots, writable, for the helper's unit.
    Delete,
}

impl ViewKind {
    pub fn name(self) -> &'static str {
        match self {
            ViewKind::Read => "read",
            ViewKind::Delete => "delete",
        }
    }

    pub fn parse(text: &str) -> Option<ViewKind> {
        match text {
            "read" => Some(ViewKind::Read),
            "delete" => Some(ViewKind::Delete),
            _ => None,
        }
    }

    /// The view's folder under [`VIEW_DIR`].
    pub fn dir(self) -> PathBuf {
        Path::new(VIEW_DIR).join(self.name())
    }

    /// Where the view holds `root`: its path below the view's folder.
    pub fn path_of(self, root: &Path) -> PathBuf {
        let below = root.strip_prefix("/").unwrap_or(root);
        self.dir().join(below)
    }
}

/// The helper unit's drop-in, under the systemd unit folder.
pub const HELPER_DROP_IN: &str = "hsm-linux-probe-logs.service.d/policy.conf";
/// Vector's unit's drop-in, under the systemd unit folder.
pub const VECTOR_DROP_IN: &str = "hsm-vector.service.d/policy.conf";
/// Where the package keeps both.
pub const DEFAULT_UNIT_FOLDER: &str = "/etc/systemd/system";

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
        // Writable only through the view root prepares, never the path itself (a link there
        // would make its target writable).
        let helper = policy.unit_drop_in();
        assert!(helper
            .contains("BindPaths=-/run/hsm-linux-probe-view/delete/srv/app/logs:/srv/app/logs\n"));
        assert!(!helper.contains("ReadWritePaths"));
    }

    /// Vector's unit sees the read roots from their view, and the journal and the Docker socket
    /// only when the policy allows a unit or a container.
    #[test]
    fn vectors_view_of_the_host_follows_the_policy() {
        let defaults = Policy::default().vector_drop_in();
        assert!(defaults.contains(
            "[Service]\nBindReadOnlyPaths=-/run/hsm-linux-probe-view/read/var/log/hsm:/var/log/hsm\n"
        ));
        assert!(!defaults.contains("/var/log/journal"));
        assert!(!defaults.contains("docker.sock"));
        assert_eq!(defaults.matches("Paths=").count(), 1);
        let policy = Policy::parse(
            r#"{"readRoots": ["/var/log/hsm", "/srv/app/logs", "/var/log/hsm/app", "/srv/app/logs"],
                "journaldUnits": ["nginx.service"], "containers": ["app-"]}"#,
        )
        .unwrap();
        let text = policy.vector_drop_in();
        assert!(text.contains(
            "BindReadOnlyPaths=-/run/hsm-linux-probe-view/read/srv/app/logs:/srv/app/logs\n"
        ));
        // A root inside another and a repeated one are bound once, by the outer one.
        assert_eq!(
            text.matches("BindReadOnlyPaths=-/run/").count(),
            2,
            "{text}"
        );
        assert!(!text.contains("/var/log/hsm/app"));
        assert!(text
            .contains("BindReadOnlyPaths=-/var/log/journal -/run/log/journal -/etc/machine-id\n"));
        assert!(text.contains("BindPaths=-/var/run/docker.sock\n"));
        let [(helper, _), (vector, vector_text)] = policy.unit_drop_ins();
        assert_eq!(helper, "hsm-linux-probe-logs.service.d/policy.conf");
        assert_eq!(vector, "hsm-vector.service.d/policy.conf");
        assert_eq!(vector_text, text);
    }

    /// Drop-ins written from another policy, or not written at all, are reported.
    #[test]
    fn drop_ins_that_do_not_match_the_policy_are_reported() {
        let folder =
            std::env::temp_dir().join(format!("hsm-policy-drop-ins-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&folder);
        let policy = Policy::default();
        assert_eq!(policy.stale_drop_ins(&folder).len(), 2);
        for (name, text) in policy.unit_drop_ins() {
            let path = folder.join(name);
            std::fs::create_dir_all(path.parent().unwrap()).unwrap();
            std::fs::write(path, text).unwrap();
        }
        assert!(policy.stale_drop_ins(&folder).is_empty());
        let wider = Policy::parse(r#"{"readRoots": ["/var/log/hsm", "/srv/logs"]}"#).unwrap();
        let stale = wider.stale_drop_ins(&folder);
        assert_eq!(stale.len(), 1);
        assert!(stale[0].contains("hsm-vector.service.d/policy.conf"));
        let _ = std::fs::remove_dir_all(&folder);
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
            r#"{"deletionRoots": ["/var/log/./hsm"]}"#,
            r#"{"readRoots": ["/var/log/hsm/."]}"#,
            r#"{"readRoots": ["/var/log:/etc"]}"#,
            r#"{"journaldUnits": ["ssh service"]}"#,
            r#"{"journaldUnits": ["app-[.service"]}"#,
            r#"{"containers": ["-app"]}"#,
            r#"{"containers": ["app/x"]}"#,
            r#"{"readRoots": ["/"]}"#,
            r#"{"sinkHosts": ["a b"]}"#,
            r#"{"sinkHosts": ["user@host"]}"#,
            r#"{"unknown": 1}"#,
            // A root becomes a BindPaths= line: no second path, quote, specifier or destination.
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
