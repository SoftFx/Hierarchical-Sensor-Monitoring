//! The host's own limits on product logs: `/etc/hsm-linux-probe/logs-policy.json` on Linux,
//! `%ProgramData%\HSM\logs-policy.json` on Windows (#2040, part W2).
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
//! * `minRetentionSecs` — the quiet period of the delivery-bound retention (`crate::rule`): a
//!   delivered file is deleted only once it has not changed for this long, so a program that
//!   opens, appends and closes per write keeps its current file between writes; also the floor of
//!   the retention an undelivered file is kept for (a source's shorter retention is raised to it).
//!   Default one hour; the server sends nothing for it;
//! * `deleteUndelivered` — whether an undelivered file is deleted once it has not changed for
//!   longer than its source's retention (case 3 of the delivery-bound retention; default `true`).
//!   `false` keeps such files until they are delivered or someone removes them: the host owner's
//!   local ceiling, as every field here;
//! * `journaldUnits` — the journal units a `journald` source may read: glob patterns over the unit
//!   name (`app-*.service`); none by default, so no journal is shipped;
//! * `containers` — container name prefixes a `docker_logs` source may read (Vector matches its
//!   container filters as prefixes too); none by default, so `docker_logs` is refused. With one,
//!   Vector's unit also sees [`DOCKER_CONTAINERS`], never the Docker socket.
//!
//! A Windows host's file ([`Policy::parse_for`] with [`Platform::windows`]) has the same fields
//! but `journaldUnits` and `containers`, which it refuses, plus `eventLogChannels`, which a Linux
//! file refuses: the Event Log channels a `windows_event_log` source may read (exact names,
//! compared without case), none by default. Its roots are drive-letter folders, compared without
//! case ([`crate::platform`]); its conventional root is `%ProgramData%\HSM\logs`.
//!
//! A missing file means the defaults. A file that is not a regular root-owned file, is writable by
//! anyone but root, or does not parse is an error, and the helper then applies nothing and deletes
//! nothing.
//!
//! Every sink is checked by [`Policy::check_sink`], the one place a server signature over the
//! configuration would also be checked, if the owner chooses signatures over this list.

use std::path::{Path, PathBuf};

use serde::{Deserialize, Deserializer};

use crate::platform::{self, PathFlavor, Platform};

/// Where the package and the operator keep it.
pub const DEFAULT_PATH: &str = "/etc/hsm-linux-probe/logs-policy.json";
/// The conventional root of product logs (ADR-0026).
pub const CONVENTIONAL_ROOT: &str = "/var/log/hsm";
/// Where Docker keeps a folder per container, its `json-file` logs in it.
pub const DOCKER_CONTAINERS: &str = "/var/lib/docker/containers";

/// The entry of `journaldUnits` that allows the whole journal.
pub const WHOLE_JOURNAL: &str = "*";
/// What the refusal of the computer's own log says after its source: nobody has allowed it on this
/// host yet (`--allow-system-log`), which is a choice and no fault.
const SYSTEM_LOG: &str = "the system log: ";
/// The Event Log channels of a Windows computer's own log.
pub const SYSTEM_LOG_CHANNELS: [&str; 2] = ["System", "Application"];

/// The policy, as read.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct Policy {
    pub sink_hosts: Vec<String>,
    pub read_roots: Vec<PathBuf>,
    pub deletion_roots: Vec<PathBuf>,
    /// The quiet period, and the floor of a source's retention.
    pub min_retention_secs: u64,
    /// Case 3 of the delivery-bound retention is allowed on this host.
    pub delete_undelivered: bool,
    /// Linux only.
    pub journald_units: Vec<String>,
    /// Linux only.
    pub containers: Vec<String>,
    /// Windows only: the Event Log channels a `windows_event_log` source may read.
    pub event_log_channels: Vec<String>,
    /// The host it was read for: its path rules and conventional root. Linux by default.
    pub platform: Platform,
}

/// The Linux file, as it always was.
#[derive(Deserialize)]
#[serde(rename = "Policy", rename_all = "camelCase", deny_unknown_fields)]
struct LinuxFile {
    #[serde(default)]
    sink_hosts: Vec<String>,
    #[serde(default = "default_read_roots")]
    read_roots: Vec<PathBuf>,
    #[serde(default = "default_deletion_roots")]
    deletion_roots: Vec<PathBuf>,
    #[serde(default = "default_min_retention_secs")]
    min_retention_secs: u64,
    #[serde(default = "default_delete_undelivered")]
    delete_undelivered: bool,
    #[serde(default)]
    journald_units: Vec<String>,
    #[serde(default)]
    containers: Vec<String>,
}

/// The Windows file: no journal, no containers; Event Log channels. The roots default to the
/// host's conventional root, which is known only at run time.
#[derive(Deserialize)]
#[serde(rename = "Policy", rename_all = "camelCase", deny_unknown_fields)]
struct WindowsFile {
    #[serde(default)]
    sink_hosts: Vec<String>,
    #[serde(default, deserialize_with = "present")]
    read_roots: Option<Vec<PathBuf>>,
    #[serde(default, deserialize_with = "present")]
    deletion_roots: Option<Vec<PathBuf>>,
    #[serde(default = "default_min_retention_secs")]
    min_retention_secs: u64,
    #[serde(default = "default_delete_undelivered")]
    delete_undelivered: bool,
    #[serde(default)]
    event_log_channels: Vec<String>,
}

/// A field that is there (`null` is not a value of it).
fn present<'de, D: Deserializer<'de>, T: Deserialize<'de>>(
    deserializer: D,
) -> Result<Option<T>, D::Error> {
    T::deserialize(deserializer).map(Some)
}

/// The folder the Linux agent writes its own log to (its unit's `LogsDirectory=`).
pub const AGENT_LOGS: &str = "/var/log/hsm-linux-probe";

fn default_read_roots() -> Vec<PathBuf> {
    vec![PathBuf::from(CONVENTIONAL_ROOT)]
}

fn default_deletion_roots() -> Vec<PathBuf> {
    vec![PathBuf::from(CONVENTIONAL_ROOT)]
}

/// One hour: long enough for a program that writes a line now and then, short enough that a
/// delivered file does not stay a day.
fn default_min_retention_secs() -> u64 {
    3_600
}

fn default_delete_undelivered() -> bool {
    true
}

impl Default for Policy {
    fn default() -> Self {
        Policy::defaults_for(Platform::linux())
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

/// The file's read roots and the agent's own log folder, which every host allows whatever its file
/// says: files written before the agent shipped its log name only their own folders. A root that
/// already covers it stays alone.
fn with_agent_logs(mut roots: Vec<PathBuf>, platform: &Platform) -> Vec<PathBuf> {
    let own = &platform.agent_logs;
    if !roots
        .iter()
        .any(|root| platform::is_under(own, root, platform.flavor))
    {
        roots.push(own.clone());
    }
    roots
}

/// `path` is absolute and has no `.`, `..` or empty component (Linux's rules,
/// [`platform::is_plain_absolute`]). Checked on the text: `Path::components` drops an interior
/// `.` silently.
pub fn is_plain_absolute(path: &Path) -> bool {
    platform::is_plain_absolute(path, PathFlavor::Posix)
}

/// `path` is `root` or below it, component by component (not as text; Linux's rules,
/// [`platform::is_under`]).
pub fn is_under(path: &Path, root: &Path) -> bool {
    platform::is_under(path, root, PathFlavor::Posix)
}

impl Policy {
    /// The defaults of a host: nothing shipped, the conventional root read and deleted in, the
    /// agent's own logs read.
    pub fn defaults_for(platform: Platform) -> Policy {
        Policy {
            sink_hosts: Vec::new(),
            read_roots: vec![
                platform.conventional_root.clone(),
                platform.agent_logs.clone(),
            ],
            deletion_roots: vec![platform.conventional_root.clone()],
            min_retention_secs: default_min_retention_secs(),
            delete_undelivered: default_delete_undelivered(),
            journald_units: Vec::new(),
            containers: Vec::new(),
            event_log_channels: Vec::new(),
            platform,
        }
    }

    /// A Linux host's file.
    pub fn parse(text: &str) -> Result<Policy, String> {
        Policy::parse_for(text, Platform::linux())
    }

    /// The file of a host of `platform`: each has its own fields (see the module).
    pub fn parse_for(text: &str, platform: Platform) -> Result<Policy, String> {
        let does_not_parse =
            |error: serde_json::Error| format!("{} does not parse: {error}", platform.policy_file);
        let policy = match platform.flavor {
            PathFlavor::Posix => {
                let file: LinuxFile = serde_json::from_str(text).map_err(does_not_parse)?;
                Policy {
                    sink_hosts: file.sink_hosts,
                    read_roots: with_agent_logs(file.read_roots, &platform),
                    deletion_roots: file.deletion_roots,
                    min_retention_secs: file.min_retention_secs,
                    delete_undelivered: file.delete_undelivered,
                    journald_units: file.journald_units,
                    containers: file.containers,
                    event_log_channels: Vec::new(),
                    platform,
                }
            }
            PathFlavor::Windows => {
                let file: WindowsFile = serde_json::from_str(text).map_err(does_not_parse)?;
                let defaults = Policy::defaults_for(platform);
                let platform = &defaults.platform;
                Policy {
                    sink_hosts: file.sink_hosts,
                    read_roots: match file.read_roots {
                        Some(roots) => with_agent_logs(roots, platform),
                        None => defaults.read_roots,
                    },
                    deletion_roots: file.deletion_roots.unwrap_or(defaults.deletion_roots),
                    min_retention_secs: file.min_retention_secs,
                    delete_undelivered: file.delete_undelivered,
                    event_log_channels: file.event_log_channels,
                    ..defaults
                }
            }
        };
        policy.check()?;
        Ok(policy)
    }

    fn flavor(&self) -> PathFlavor {
        self.platform.flavor
    }

    /// Where the host keeps this file, for the messages that name it.
    pub fn file(&self) -> &str {
        &self.platform.policy_file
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
                match self.flavor() {
                    PathFlavor::Posix => {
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
                    PathFlavor::Windows => {
                        // As the server takes a source's folder, without a trailing separator,
                        // and not a whole drive.
                        let text = root.to_str().unwrap_or_default();
                        let folder = platform::check_windows_folder(text);
                        if folder.is_err()
                            || !platform::is_plain_absolute(root, PathFlavor::Windows)
                            || text.len() <= 3
                        {
                            return Err(format!(
                                "{what}: '{}' is not an absolute drive-letter folder below a drive's root (C:\\Logs\\App){}",
                                root.display(),
                                folder.err().map(|error| format!(": {error}")).unwrap_or_default()
                            ));
                        }
                    }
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
        for channel in &self.event_log_channels {
            platform::check_channel(channel)
                .map_err(|error| format!("eventLogChannels: {error}"))?;
        }
        Ok(())
    }

    /// A `windows_event_log` source may read `channel` only when `eventLogChannels` names it
    /// (Windows compares channel names without case).
    pub fn check_event_log_channel(&self, channel: &str) -> Result<(), String> {
        if self
            .event_log_channels
            .iter()
            .any(|allowed| allowed.eq_ignore_ascii_case(channel))
        {
            Ok(())
        } else {
            Err(format!(
                "Event Log channel '{channel}' is not in eventLogChannels of {}",
                self.file()
            ))
        }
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
                "journal unit '{unit}' is not in journaldUnits of {}",
                self.file()
            ))
        }
    }

    /// The whole journal, kernel lines included, may be read only when `journaldUnits` holds the
    /// pattern `*` itself: a narrower pattern, however many units it matches, does not allow it. It
    /// holds the lines of every program of the computer, so it is read for the agent's own product
    /// only, never for another one this agent serves (a tagged name).
    pub fn check_whole_journal(&self, component: &str) -> Result<(), String> {
        if crate::additional::tag_of_name(component).is_some() {
            return Err("the whole journal is read for the agent's own product only".to_string());
        }
        if self.journald_units.iter().any(|unit| unit == WHOLE_JOURNAL) {
            Ok(())
        } else {
            Err(format!(
                "{SYSTEM_LOG}'{WHOLE_JOURNAL}' is not in journaldUnits of {}",
                self.file()
            ))
        }
    }

    /// The computer's own log of a Windows host, [`SYSTEM_LOG_CHANNELS`], may be read only when
    /// `eventLogChannels` names both.
    pub fn check_system_log_channels(&self) -> Result<(), String> {
        SYSTEM_LOG_CHANNELS.iter().try_for_each(|channel| {
            self.check_event_log_channel(channel)
                .map_err(|error| format!("{SYSTEM_LOG}{error}"))
        })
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
                "container filter '{filter}' is not under containers of {}",
                self.file()
            ))
        }
    }

    /// Read it from `path`: a missing file is the defaults; anything else must be a regular file
    /// owned by root that only root may write. Opened without following a link and without
    /// blocking (a FIFO is refused, not waited on).
    #[cfg(unix)]
    pub fn read_from(path: &Path) -> Result<Policy, String> {
        match read_text_from(path)? {
            Some(text) => Policy::parse(&text),
            None => Ok(Policy::default()),
        }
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
                "sink host '{host}' is not in sinkHosts of {}",
                self.file()
            ))
        }
    }

    /// A `file` source may read under `prefix` (the part of a pattern before its first wildcard).
    pub fn check_read(&self, prefix: &Path) -> Result<(), String> {
        if self
            .read_roots
            .iter()
            .any(|root| platform::is_under(prefix, root, self.flavor()))
        {
            Ok(())
        } else {
            Err(format!(
                "'{}' is not under readRoots of {}",
                prefix.display(),
                self.file()
            ))
        }
    }

    /// [`Policy::check_read`] of the folder of `pattern`, for the source `component`. The agent's own
    /// log is its own product's: a source of another product this agent serves (a tagged name) may
    /// not read it, although the host allows the folder, nor reach it with wildcards from a folder
    /// above it that the host allows.
    pub fn check_read_by(&self, component: &str, pattern: &str) -> Result<(), String> {
        self.check_read(Path::new(platform::pattern_folder(pattern, self.flavor())))?;
        let own = &self.platform.agent_logs;
        if crate::additional::tag_of_name(component).is_some()
            && platform::may_reach(pattern, own, self.flavor())
        {
            return Err(format!(
                "'{pattern}' reads the agent's own log folder '{}': read for the agent's own product only",
                own.display()
            ));
        }
        Ok(())
    }

    /// May a delivered file at `path` be deleted, for a source that does or does not allow
    /// deleting outside the conventional root ([`CONVENTIONAL_ROOT`]; tests use another)? A
    /// textual check of a plain absolute path; the delete itself opens the folder beneath its
    /// root without following links (`crate::folder`).
    pub fn may_delete(&self, path: &Path, delete_outside_root: bool, conventional: &Path) -> bool {
        let flavor = self.flavor();
        platform::is_plain_absolute(path, flavor)
            && self
                .deletion_roots
                .iter()
                .any(|root| platform::is_under(path, root, flavor))
            && (delete_outside_root || platform::is_under(path, conventional, flavor))
    }

    /// The deletion root `path` is under (the deepest), to open folders beneath it.
    pub fn deletion_root_of(&self, path: &Path) -> Option<&Path> {
        self.deletion_roots
            .iter()
            .filter(|root| platform::is_under(path, root, self.flavor()))
            .max_by_key(|root| platform::component_count(root, self.flavor()))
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
        Self::outermost_for(roots, PathFlavor::Posix)
    }

    fn outermost_for(roots: &[PathBuf], flavor: PathFlavor) -> Vec<&Path> {
        let under = |path: &Path, root: &Path| platform::is_under(path, root, flavor);
        let same = |a: &Path, b: &Path| under(a, b) && under(b, a);
        let mut out: Vec<&Path> = Vec::new();
        for root in roots {
            let covered = roots
                .iter()
                .any(|other| under(root, other) && !under(other, root));
            if !covered && !out.iter().any(|kept| same(kept, root)) {
                out.push(root);
            }
        }
        out
    }

    /// The roots of a view: the read roots for Vector's, the deletion roots for the helper's.
    pub fn view_roots(&self, kind: ViewKind) -> Vec<&Path> {
        match kind {
            ViewKind::Read => Self::outermost_for(&self.read_roots, self.flavor()),
            ViewKind::Delete => Self::outermost_for(&self.deletion_roots, self.flavor()),
        }
    }

    /// [`DOCKER_CONTAINERS`] where the read view holds it as a bind of its own: `containers` names
    /// a prefix and no read root already covers the folder.
    pub fn docker_containers(&self) -> Option<&'static Path> {
        let folder = Path::new(DOCKER_CONTAINERS);
        let covered = self
            .read_roots
            .iter()
            .any(|root| platform::is_under(folder, root, self.flavor()));
        (!self.containers.is_empty() && !covered).then_some(folder)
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
    /// only when `journaldUnits` names a unit and Docker's containers folder, from the same view,
    /// only when `containers` names a prefix. A link under a read root is not followed at all. The
    /// Docker socket is never there: whoever writes to it is root on the host.
    pub fn vector_drop_in(&self) -> String {
        let mut text = String::from(
            "# Written by hsm-linux-probe-logs --write-unit-drop-ins from /etc/hsm-linux-probe/logs-policy.json\n\
             # (readRoots, journaldUnits, containers): the host folders Vector sees. Run it again,\n\
             # `systemctl daemon-reload` and `systemctl try-restart hsm-vector` after editing that file.\n\
             [Service]\n",
        );
        let roots = self.view_roots(ViewKind::Read);
        for root in roots.into_iter().chain(self.docker_containers()) {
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
        text
    }
}

/// The text of the Linux policy file at `path`, under the rules of [`Policy::read_from`]: `None`
/// when there is none.
#[cfg(unix)]
pub fn read_text_from(path: &Path) -> Result<Option<String>, String> {
    use std::os::unix::fs::MetadataExt;
    let (metadata, text) = match read_regular(path, 1 << 20) {
        Ok(read) => read,
        Err(error) if error.kind() == std::io::ErrorKind::NotFound => return Ok(None),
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
    Ok(Some(text))
}

/// What [`allow_read_root`] made of the policy file.
#[derive(Clone, Debug, PartialEq, Eq)]
pub enum Allowed {
    /// The folder was added to `readRoots`: the new text of the file.
    Added { folder: PathBuf, text: String },
    /// A listed root already covers the folder: the file stays as it is.
    Covered { folder: PathBuf, root: PathBuf },
}

/// The keys of the policy file in the order the package and the Windows install write them.
const LINUX_KEYS: &[&str] = &[
    "sinkHosts",
    "readRoots",
    "deletionRoots",
    "minRetentionSecs",
    "deleteUndelivered",
    "journaldUnits",
    "containers",
];
const WINDOWS_KEYS: &[&str] = &[
    "sinkHosts",
    "readRoots",
    "deletionRoots",
    "minRetentionSecs",
    "deleteUndelivered",
    "eventLogChannels",
];

/// The folders of the agent and its Vector that hold their configuration and logins: never
/// allowed as a log folder, nor a folder above one.
fn agent_folders(platform: &Platform) -> Vec<PathBuf> {
    match platform.flavor {
        PathFlavor::Posix => [
            "/etc/hsm-linux-probe",
            "/var/lib/hsm-linux-probe",
            "/var/lib/hsm-vector",
        ]
        .into_iter()
        .map(PathBuf::from)
        .collect(),
        PathFlavor::Windows => {
            // `<ProgramData>\HSM\logs` (`Platform::windows`): the state is beside the logs, the
            // agent's own data folder beside `HSM`.
            let logs = platform.conventional_root.to_string_lossy();
            let Some(hsm) = logs.strip_suffix(r"\logs") else {
                return Vec::new();
            };
            let program_data = hsm.strip_suffix(r"\HSM").unwrap_or(hsm);
            vec![
                PathBuf::from(format!(r"{hsm}\vector")),
                PathBuf::from(format!(r"{program_data}\HSM Agent")),
            ]
        }
    }
}

/// Allow Vector to read `folder` on this host (#2118 part 7): the edit of the policy file both
/// agents make for `hsm-linux-probe-logs --allow-folder` and `hsm-agent --allow-logs-folder`, so
/// they edit it the same way. `text` is the file as it is (`"{}"` for a missing one), checked as
/// the agent reads it; a file that does not parse is not edited.
///
/// `folder` must be absolute (trailing separators are dropped). When a root of `readRoots` (the
/// default one included, when the file has none) already covers it, nothing changes. Otherwise it
/// is appended to `readRoots`, every other key keeps its value, and the text is written one key a
/// line in the package's order; the result is checked as the agent will read it, so a folder the
/// file cannot hold as a root (a space or `:` in a Linux one, an 8.3 name in a Windows one) is
/// refused here, before anything is written. So is a folder that is, or holds, one of the
/// agent's own folders (its configuration and the log store's logins). Whether the folder exists,
/// and the rights Vector needs to read it, are the caller's (they differ per host).
pub fn allow_read_root(text: &str, platform: Platform, folder: &str) -> Result<Allowed, String> {
    let flavor = platform.flavor;
    let file = platform.policy_file.clone();
    let policy = Policy::parse_for(text, platform.clone())
        .map_err(|error| format!("{error}; fix the file first, nothing was changed"))?;
    let trimmed = match flavor {
        PathFlavor::Posix => folder.trim_end_matches('/'),
        PathFlavor::Windows => folder.trim_end_matches(['\\', '/']),
    };
    let absolute = match flavor {
        PathFlavor::Posix => trimmed.starts_with('/') && is_plain_absolute(Path::new(trimmed)),
        PathFlavor::Windows => {
            platform::check_windows_folder(trimmed).is_ok()
                && platform::is_plain_absolute(Path::new(trimmed), PathFlavor::Windows)
                && trimmed.len() > 3
        }
    };
    if !absolute {
        let example = match flavor {
            PathFlavor::Posix => "/srv/app/logs",
            PathFlavor::Windows => r"D:\Logs\App",
        };
        return Err(format!(
            "'{folder}' is not an absolute folder below the root ({example}): nothing was changed"
        ));
    }
    let folder = PathBuf::from(match flavor {
        PathFlavor::Posix => trimmed.to_string(),
        PathFlavor::Windows => trimmed.replace('/', "\\"),
    });
    let agent_logs = platform::is_under(&folder, &platform.agent_logs, flavor);
    if let Some(own) = agent_folders(&platform).into_iter().find(|own| {
        !agent_logs
            && (platform::is_under(&folder, own, flavor)
                || platform::is_under(own, &folder, flavor))
    }) {
        return Err(format!(
            "'{}' is or holds the agent's own folder '{}' (its configuration and logins): it is not a log folder; nothing was changed",
            folder.display(),
            own.display()
        ));
    }
    if let Some(root) = policy
        .read_roots
        .iter()
        .find(|root| platform::is_under(&folder, root, flavor))
    {
        return Ok(Allowed::Covered {
            folder,
            root: root.clone(),
        });
    }

    let mut fields: serde_json::Map<String, serde_json::Value> =
        serde_json::from_str(text).map_err(|error| format!("{file} does not parse: {error}"))?;
    // A file without readRoots reads the conventional root: it stays a root. The agent's own log
    // folder is allowed without being listed, so it is not written.
    let mut roots: Vec<serde_json::Value> = match fields.get("readRoots") {
        Some(serde_json::Value::Array(listed)) => listed.clone(),
        _ => vec![serde_json::json!(platform
            .conventional_root
            .to_string_lossy())],
    };
    roots.push(serde_json::json!(folder.to_string_lossy()));
    fields.insert("readRoots".into(), serde_json::json!(roots));
    let out = policy_text(&fields, flavor);
    Policy::parse_for(&out, platform).map_err(|error| {
        format!(
            "'{}' cannot be a root of {file}: {error}; nothing was changed",
            folder.display()
        )
    })?;
    Ok(Allowed::Added { folder, text: out })
}

/// Whether `reason`, why a file is refused, is only that the computer's own log is not allowed on
/// this host ([`Policy::check_whole_journal`], [`Policy::check_system_log_channels`]): the whole
/// reason, as the check of the file's source gives it.
pub fn is_system_log_not_allowed(reason: &str) -> bool {
    reason
        .strip_prefix("source '")
        .and_then(|rest| rest.split_once("': "))
        .is_some_and(|(id, why)| {
            !id.contains('\'')
                && why.starts_with(SYSTEM_LOG)
                && (why.contains(" is not in journaldUnits of ")
                    || why.contains(" is not in eventLogChannels of "))
        })
}

/// The policy file's text, one key a line in the package's order.
fn policy_text(fields: &serde_json::Map<String, serde_json::Value>, flavor: PathFlavor) -> String {
    let keys = match flavor {
        PathFlavor::Posix => LINUX_KEYS,
        PathFlavor::Windows => WINDOWS_KEYS,
    };
    let lines: Vec<String> = keys
        .iter()
        .filter_map(|key| {
            fields
                .get(*key)
                .map(|value| format!("  \"{key}\": {value}"))
        })
        .collect();
    format!("{{\n{}\n}}\n", lines.join(",\n"))
}

/// Allow Vector to read the computer's own log on this host: the edit of the policy file that both
/// agents make for `--allow-system-log`. `*` is added to `journaldUnits` of a Linux file, the
/// missing ones of [`SYSTEM_LOG_CHANNELS`] to `eventLogChannels` of a Windows one; every other key
/// keeps its value. The new text, or `None` when the file allows it already. A file that does not
/// parse is not edited.
pub fn allow_system_log(text: &str, platform: Platform) -> Result<Option<String>, String> {
    let policy = Policy::parse_for(text, platform.clone())
        .map_err(|error| format!("{error}; fix the file first, nothing was changed"))?;
    let (key, missing): (&str, Vec<&str>) = match platform.flavor {
        PathFlavor::Posix => (
            "journaldUnits",
            [WHOLE_JOURNAL]
                .into_iter()
                .filter(|all| !policy.journald_units.iter().any(|unit| unit == all))
                .collect(),
        ),
        PathFlavor::Windows => (
            "eventLogChannels",
            SYSTEM_LOG_CHANNELS
                .into_iter()
                .filter(|channel| policy.check_event_log_channel(channel).is_err())
                .collect(),
        ),
    };
    if missing.is_empty() {
        return Ok(None);
    }
    let mut fields: serde_json::Map<String, serde_json::Value> = serde_json::from_str(text)
        .map_err(|error| format!("{} does not parse: {error}", platform.policy_file))?;
    let mut listed = match fields.get(key) {
        Some(serde_json::Value::Array(listed)) => listed.clone(),
        _ => Vec::new(),
    };
    listed.extend(missing.into_iter().map(|name| serde_json::json!(name)));
    fields.insert(key.into(), serde_json::json!(listed));
    let out = policy_text(&fields, platform.flavor);
    Policy::parse_for(&out, platform).map_err(|error| format!("{error}; nothing was changed"))?;
    Ok(Some(out))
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

/// [`read_regular`] on Windows: the file is opened without following a reparse point, and one
/// that is a reparse point (a symbolic link, a junction, anything else) or a directory is refused.
#[cfg(windows)]
pub fn read_regular(path: &Path, limit: u64) -> std::io::Result<(std::fs::Metadata, String)> {
    use std::io::Read;
    use std::os::windows::fs::{MetadataExt, OpenOptionsExt};
    /// `FILE_FLAG_OPEN_REPARSE_POINT` and `FILE_ATTRIBUTE_REPARSE_POINT`.
    const OPEN_REPARSE_POINT: u32 = 0x0020_0000;
    const REPARSE_POINT: u32 = 0x400;
    let file = std::fs::OpenOptions::new()
        .read(true)
        .custom_flags(OPEN_REPARSE_POINT)
        .open(path)?;
    let metadata = file.metadata()?;
    if !metadata.is_file() || metadata.file_attributes() & REPARSE_POINT != 0 {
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
        assert!(!policy.may_delete(
            Path::new("/var/log/hsm-linux-probe/a.log"),
            true,
            conventional
        ));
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
        // would make its target writable). systemd's drop-ins: Linux paths, joined as Linux joins.
        #[cfg(unix)]
        {
            let helper = policy.unit_drop_in();
            assert!(helper.contains(
                "BindPaths=-/run/hsm-linux-probe-view/delete/srv/app/logs:/srv/app/logs\n"
            ));
            assert!(!helper.contains("ReadWritePaths"));
        }
    }

    /// Vector's unit sees the read roots from their view, and the journal and Docker's containers
    /// folder only when the policy allows a unit or a container. The Docker socket never.
    /// (systemd's drop-ins: Linux only.)
    #[cfg(unix)]
    #[test]
    fn vectors_view_of_the_host_follows_the_policy() {
        let defaults = Policy::default().vector_drop_in();
        assert!(defaults.contains(
            "[Service]\nBindReadOnlyPaths=-/run/hsm-linux-probe-view/read/var/log/hsm:/var/log/hsm\n"
        ));
        assert!(!defaults.contains("/var/log/journal"));
        assert!(!defaults.contains("docker"));
        assert!(defaults.contains(
            "BindReadOnlyPaths=-/run/hsm-linux-probe-view/read/var/log/hsm-linux-probe:/var/log/hsm-linux-probe\n"
        ));
        assert_eq!(defaults.matches("Paths=").count(), 2);
        let policy = Policy::parse(
            r#"{"readRoots": ["/var/log/hsm", "/srv/app/logs", "/var/log/hsm/app", "/srv/app/logs"],
                "journaldUnits": ["nginx.service"], "containers": ["app-"]}"#,
        )
        .unwrap();
        let text = policy.vector_drop_in();
        assert!(text.contains(
            "BindReadOnlyPaths=-/run/hsm-linux-probe-view/read/srv/app/logs:/srv/app/logs\n"
        ));
        // A root inside another and a repeated one are bound once, by the outer one. The agent's own
        // log folder is beside the file's roots.
        assert_eq!(
            text.matches("BindReadOnlyPaths=-/run/").count(),
            4,
            "{text}"
        );
        assert!(!text.contains("/var/log/hsm/app"));
        assert!(text
            .contains("BindReadOnlyPaths=-/var/log/journal -/run/log/journal -/etc/machine-id\n"));
        assert!(text.contains(
            "BindReadOnlyPaths=-/run/hsm-linux-probe-view/read/var/lib/docker/containers:/var/lib/docker/containers\n"
        ));
        assert!(!text.contains("docker.sock"));
        let [(helper, _), (vector, vector_text)] = policy.unit_drop_ins();
        assert_eq!(helper, "hsm-linux-probe-logs.service.d/policy.conf");
        assert_eq!(vector, "hsm-vector.service.d/policy.conf");
        assert_eq!(vector_text, text);
    }

    /// A read root that covers Docker's containers folder already shows it: no second bind. One
    /// below it or beside it does not.
    #[cfg(unix)]
    #[test]
    fn the_containers_folder_is_bound_once() {
        for (root, own_bind) in [
            ("/var/lib/docker/containers", false),
            ("/var/lib/docker", false),
            ("/var/lib/docker/containers/abc", true),
            ("/var/lib/docker/containers2", true),
        ] {
            let policy = Policy::parse(&format!(
                r#"{{"readRoots": ["{root}"], "containers": ["app-"]}}"#
            ))
            .unwrap();
            assert_eq!(policy.docker_containers().is_some(), own_bind, "{root}");
            let text = policy.vector_drop_in();
            assert_eq!(
                text.contains(":/var/lib/docker/containers\n"),
                own_bind || root == DOCKER_CONTAINERS,
                "{text}"
            );
            assert_eq!(text.matches("Paths=").count(), 2 + usize::from(own_bind));
            assert!(!text.contains("docker.sock"));
        }
        assert_eq!(Policy::default().docker_containers(), None);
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

    /// The quiet period defaults to an hour and deleting undelivered files to allowed; both are
    /// the host owner's (no server field touches them), on Linux and Windows alike.
    #[test]
    fn the_quiet_period_and_the_undelivered_switch() {
        for platform in [Platform::linux(), windows()] {
            let defaults = Policy::parse_for("{}", platform.clone()).unwrap();
            assert_eq!(defaults.min_retention_secs, 3600);
            assert!(defaults.delete_undelivered);
            let set = Policy::parse_for(
                r#"{"minRetentionSecs": 86400, "deleteUndelivered": false}"#,
                platform.clone(),
            )
            .unwrap();
            assert_eq!(set.min_retention_secs, 86_400);
            assert!(!set.delete_undelivered);
            assert!(Policy::parse_for(r#"{"deleteUndelivered": "no"}"#, platform).is_err());
        }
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

    fn windows() -> Platform {
        Platform::windows(r"C:\ProgramData").unwrap()
    }

    /// A Windows host's file: its own fields, drive-letter roots compared without case, and the
    /// conventional root under `%ProgramData%`.
    #[test]
    fn a_windows_policy_has_its_own_fields_and_path_rules() {
        let defaults = Policy::parse_for("{}", windows()).unwrap();
        assert_eq!(defaults, Policy::defaults_for(windows()));
        assert_eq!(
            defaults.read_roots,
            vec![
                PathBuf::from(r"C:\ProgramData\HSM\logs"),
                PathBuf::from(r"C:\ProgramData\HSM Agent\logs")
            ]
        );
        assert!(defaults.event_log_channels.is_empty());
        let conventional = defaults.platform.conventional_root.clone();
        assert!(defaults
            .check_read(Path::new(r"c:\programdata\hsm\LOGS\app"))
            .is_ok());
        assert!(defaults.check_read(Path::new(r"C:\Windows")).is_err());
        assert!(defaults.may_delete(
            Path::new(r"C:\ProgramData\HSM\logs\app\x\a.log"),
            false,
            &conventional
        ));
        assert!(!defaults.may_delete(
            Path::new(r"C:\ProgramData\HSM\logs\app\PROGRA~1\a.log"),
            false,
            &conventional
        ));
        let error = defaults.check_sink("logs.example.com").unwrap_err();
        assert!(
            error.contains(r"C:\ProgramData\HSM\logs-policy.json"),
            "{error}"
        );

        let policy = Policy::parse_for(
            r#"{"sinkHosts": ["logs.example.com"], "readRoots": ["C:\\Logs\\Gateway", "D:/Apps/Logs"],
                "deletionRoots": ["C:\\ProgramData\\HSM\\logs", "C:\\Logs"], "eventLogChannels": ["Application", "System"]}"#,
            windows(),
        )
        .unwrap();
        assert!(policy
            .check_read(Path::new(r"C:\LOGS\gateway\archive"))
            .is_ok());
        assert!(policy.check_read(Path::new(r"D:\Apps\Logs")).is_ok());
        assert!(policy.check_read(Path::new(r"C:\Logs")).is_err());
        assert!(policy.check_event_log_channel("application").is_ok());
        assert!(policy.check_event_log_channel("Security").is_err());
        assert!(!policy.may_delete(Path::new(r"C:\Logs\a.log"), false, &conventional));
        assert!(policy.may_delete(Path::new(r"C:\Logs\a.log"), true, &conventional));
        assert_eq!(
            policy.deletion_root_of(Path::new(r"c:\logs\x\a.log")),
            Some(Path::new(r"C:\Logs"))
        );

        for text in [
            // Linux's fields are not a Windows host's.
            r#"{"journaldUnits": ["nginx.service"]}"#,
            r#"{"containers": []}"#,
            r#"{"readRoots": null}"#,
            r#"{"readRoots": ["/var/log/hsm"]}"#,
            r#"{"readRoots": ["C:\\"]}"#,
            r#"{"readRoots": ["C:\\Logs\\"]}"#,
            r#"{"readRoots": ["\\\\server\\share\\logs"]}"#,
            r#"{"readRoots": ["C:\\Logs\\..\\Windows"]}"#,
            r#"{"readRoots": ["C:\\PROGRA~1\\App"]}"#,
            r#"{"deletionRoots": ["C:\\Logs\\a:b"]}"#,
            r#"{"deletionRoots": ["Logs"]}"#,
            r#"{"eventLogChannels": ["App*"]}"#,
            r#"{"eventLogChannels": [""]}"#,
        ] {
            assert!(Policy::parse_for(text, windows()).is_err(), "{text}");
        }
        // And a Linux host refuses the Windows field.
        assert!(Policy::parse(r#"{"eventLogChannels": ["Application"]}"#).is_err());
    }

    /// `--allow-folder` (#2118 part 7) on a Linux file: the folder is appended to readRoots and
    /// every other key keeps its value, in the package's order.
    #[test]
    fn allowing_a_folder_adds_it_to_read_roots_and_keeps_the_rest() {
        let file = r#"{"containers": ["app-"], "sinkHosts": ["logs.example.com"],
                       "readRoots": ["/var/log/hsm"], "deletionRoots": ["/var/log/hsm", "/srv/old"],
                       "minRetentionSecs": 86400, "deleteUndelivered": false, "journaldUnits": ["nginx.service"]}"#;
        let Allowed::Added { folder, text } =
            allow_read_root(file, Platform::linux(), "/srv/billing/logs/").unwrap()
        else {
            panic!("not added");
        };
        assert_eq!(folder, PathBuf::from("/srv/billing/logs"));
        assert_eq!(
            text,
            "{\n  \"sinkHosts\": [\"logs.example.com\"],\n  \"readRoots\": [\"/var/log/hsm\",\"/srv/billing/logs\"],\n  \
             \"deletionRoots\": [\"/var/log/hsm\",\"/srv/old\"],\n  \"minRetentionSecs\": 86400,\n  \
             \"deleteUndelivered\": false,\n  \"journaldUnits\": [\"nginx.service\"],\n  \"containers\": [\"app-\"]\n}\n"
        );
        let before = Policy::parse(file).unwrap();
        let after = Policy::parse(&text).unwrap();
        assert_eq!(
            after,
            Policy {
                read_roots: vec![
                    "/var/log/hsm".into(),
                    "/srv/billing/logs".into(),
                    AGENT_LOGS.into()
                ],
                ..before
            }
        );
        assert!(after.check_read(Path::new("/srv/billing/logs/api")).is_ok());
        // Run again on what it wrote: nothing to do.
        assert_eq!(
            allow_read_root(&text, Platform::linux(), "/srv/billing/logs").unwrap(),
            Allowed::Covered {
                folder: "/srv/billing/logs".into(),
                root: "/srv/billing/logs".into()
            }
        );
    }

    /// Every host reads the agent's own log folder, whatever its file says, on both platforms and
    /// for the own product only; nothing else of the agent's is opened with it.
    #[test]
    fn the_agents_own_logs_are_read_for_its_own_product_only() {
        for (text, platform, logs, beside) in [
            (
                "{}",
                Platform::linux(),
                AGENT_LOGS,
                "/var/lib/hsm-linux-probe",
            ),
            (
                r#"{"readRoots": ["/srv/logs"]}"#,
                Platform::linux(),
                AGENT_LOGS,
                "/etc/hsm-linux-probe",
            ),
            (
                r#"{"readRoots": []}"#,
                windows(),
                r"c:\programdata\hsm agent\logs",
                r"C:\ProgramData\HSM Agent",
            ),
        ] {
            let policy = Policy::parse_for(text, platform.clone()).unwrap();
            let pattern = format!(
                "{logs}{}*.log",
                if logs.contains('\\') { '\\' } else { '/' }
            );
            assert!(policy.check_read_by("src-agent", &pattern).is_ok());
            let error = policy
                .check_read_by("p0000000a-src-agent", &pattern)
                .unwrap_err();
            assert!(error.contains("own product only"), "{error}");
            assert!(policy.check_read(Path::new(beside)).is_err());
            assert!(matches!(
                allow_read_root(text, platform, logs).unwrap(),
                Allowed::Covered { .. }
            ));
        }
        // A listed folder above it covers it: one root, and other products still do not read it.
        let policy = Policy::parse(r#"{"readRoots": ["/var/log"]}"#).unwrap();
        assert_eq!(policy.read_roots, vec![PathBuf::from("/var/log")]);
        for (pattern, reaches) in [
            ("/var/log/hsm-linux-probe/*.log", true),
            ("/var/log/*/*.log", true),
            ("/var/log/hsm-*probe/*.log", true),
            ("/var/log/**/*.log", true),
            ("/var/log/*.log", false),
            ("/var/log/app*/*.log", false),
            ("/var/log/hsm/*/*.log", false),
        ] {
            let other = policy.check_read_by("p0000000a-src-app", pattern);
            assert_eq!(other.is_err(), reaches, "{pattern}: {other:?}");
            assert!(policy.check_read_by("src-app", pattern).is_ok());
        }
        let policy = Policy::parse_for(r#"{"readRoots": ["C:\\ProgramData"]}"#, windows()).unwrap();
        for (pattern, reaches) in [
            (r"C:\ProgramData\hsm agen*\logs\*.log", true),
            (r"C:\ProgramData\App\logs\*.log", false),
        ] {
            let other = policy.check_read_by("p0000000a-src-app", pattern);
            assert_eq!(other.is_err(), reaches, "{pattern}: {other:?}");
        }
    }

    /// A folder a listed root covers changes nothing; a file without readRoots (or no file, `{}`)
    /// keeps its default root beside the new one.
    #[test]
    fn allowing_a_covered_folder_changes_nothing_and_the_default_root_stays() {
        assert_eq!(
            allow_read_root("{}", Platform::linux(), "/var/log/hsm/billing").unwrap(),
            Allowed::Covered {
                folder: "/var/log/hsm/billing".into(),
                root: "/var/log/hsm".into()
            }
        );
        let Allowed::Added { text, .. } =
            allow_read_root(r#"{"sinkHosts": []}"#, Platform::linux(), "/opt/app/logs").unwrap()
        else {
            panic!("not added");
        };
        assert_eq!(
            text,
            "{\n  \"sinkHosts\": [],\n  \"readRoots\": [\"/var/log/hsm\",\"/opt/app/logs\"]\n}\n"
        );
        // A parent covers what appears under it later.
        let Allowed::Added { text, .. } =
            allow_read_root("{}", Platform::linux(), "/srv/apps").unwrap()
        else {
            panic!("not added");
        };
        assert!(matches!(
            allow_read_root(&text, Platform::linux(), "/srv/apps/new-module/logs").unwrap(),
            Allowed::Covered { .. }
        ));
    }

    /// A relative folder, `/`, `..`, a folder the file cannot hold as a root and a broken file
    /// are refused, and nothing is written.
    #[test]
    fn allowing_a_folder_refuses_what_cannot_be_a_root() {
        for folder in [
            "logs",
            "srv/logs",
            "/",
            "",
            "/srv/../etc",
            "/srv/./logs",
            "/srv/my logs",
            "/srv/a:b",
            // The agent's own folders, and the folders above them.
            "/var/lib/hsm-vector",
            "/var/lib/hsm-vector/shared",
            "/var/lib",
            "/etc",
            "/etc/hsm-linux-probe",
        ] {
            let error = allow_read_root("{}", Platform::linux(), folder).unwrap_err();
            assert!(error.contains("nothing was changed"), "{folder}: {error}");
        }
        let error =
            allow_read_root("{\"unknown\": 1}", Platform::linux(), "/srv/logs").unwrap_err();
        assert!(error.contains("fix the file first"), "{error}");
        assert!(allow_read_root("not json", Platform::linux(), "/srv/logs").is_err());
    }

    /// The same edit on a Windows file: its own keys, drive-letter folders compared without case,
    /// `/` written as `\`.
    #[test]
    fn allowing_a_folder_on_windows() {
        let file = r#"{"sinkHosts": ["logs.example.com"], "eventLogChannels": ["Application"]}"#;
        let Allowed::Added { folder, text } =
            allow_read_root(file, windows(), r"D:/Logs/Billing\").unwrap()
        else {
            panic!("not added");
        };
        assert_eq!(folder, PathBuf::from(r"D:\Logs\Billing"));
        assert_eq!(
            text,
            "{\n  \"sinkHosts\": [\"logs.example.com\"],\n  \"readRoots\": [\"C:\\\\ProgramData\\\\HSM\\\\logs\",\"D:\\\\Logs\\\\Billing\"],\n  \
             \"eventLogChannels\": [\"Application\"]\n}\n"
        );
        let policy = Policy::parse_for(&text, windows()).unwrap();
        assert_eq!(policy.event_log_channels, vec!["Application".to_string()]);
        assert!(matches!(
            allow_read_root(&text, windows(), r"d:\logs\billing\api").unwrap(),
            Allowed::Covered { .. }
        ));
        for folder in [
            r"Logs\App",
            r"D:\",
            r"\\server\share\logs",
            r"D:\PROGRA~1\App",
            "/var/log/app",
            // The agent's own folders, and the folders above them.
            r"C:\ProgramData",
            r"C:\ProgramData\HSM",
            r"c:\programdata\hsm\vector\shared",
            r"C:\ProgramData\HSM Agent",
        ] {
            let error = allow_read_root(file, windows(), folder).unwrap_err();
            assert!(error.contains("nothing was changed"), "{folder}: {error}");
        }
        // The conventional root is not the agent's state: below it is covered.
        assert!(matches!(
            allow_read_root(file, windows(), r"C:\ProgramData\HSM\logs\billing").unwrap(),
            Allowed::Covered { .. }
        ));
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

    /// `--allow-system-log`: only the field of the platform changes, once.
    #[test]
    fn the_system_log_is_allowed_by_one_field_and_the_rest_stays() {
        let linux = r#"{"sinkHosts": ["logs.example.com"], "journaldUnits": ["app.service"]}"#;
        let text = allow_system_log(linux, Platform::linux()).unwrap().unwrap();
        assert_eq!(
            text,
            "{\n  \"sinkHosts\": [\"logs.example.com\"],\n  \"journaldUnits\": [\"app.service\",\"*\"]\n}\n"
        );
        let policy = Policy::parse(&text).unwrap();
        policy.check_whole_journal("src-system").unwrap();
        assert_eq!(allow_system_log(&text, Platform::linux()).unwrap(), None);

        let windows = Platform::windows(r"C:\ProgramData").unwrap();
        let text = allow_system_log(r#"{"eventLogChannels": ["application"]}"#, windows.clone())
            .unwrap()
            .unwrap();
        let policy = Policy::parse_for(&text, windows.clone()).unwrap();
        assert_eq!(policy.event_log_channels, ["application", "System"]);
        policy.check_system_log_channels().unwrap();
        assert!(policy.check_event_log_channel("Security").is_err());
        assert_eq!(allow_system_log(&text, windows).unwrap(), None);

        allow_system_log("{", Platform::linux()).unwrap_err();
    }

    /// The whole journal needs `*` itself, and is never read for another product.
    #[test]
    fn the_whole_journal_needs_the_star_and_the_agents_own_product() {
        let narrow = Policy::parse(r#"{"journaldUnits": ["*.service", "?*"]}"#).unwrap();
        let error = narrow.check_whole_journal("src-system").unwrap_err();
        assert!(is_system_log_not_allowed(&format!(
            "source 'src-system': {error}"
        )));
        let all = Policy::parse(r#"{"journaldUnits": ["*"]}"#).unwrap();
        all.check_whole_journal("src-system").unwrap();
        let error = all.check_whole_journal("p0123abcd-src-system").unwrap_err();
        assert!(!is_system_log_not_allowed(&format!(
            "source 'p0123abcd-src-system': {error}"
        )));
    }
}
