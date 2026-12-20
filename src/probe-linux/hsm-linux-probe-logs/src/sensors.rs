//! The product-logs sensors (#2040): their table and what one helper status means for them.
//!
//! Every agent that runs the bundled Vector posts the same sensors under the same paths, read from
//! the same status (rule 10: one sensor, one acquisition mechanism), so the table and the readings
//! live here and the agent only posts them through its collector.
//!
//! | Sensor | Type · unit | Alert |
//! |---|---|---|
//! | `Product logs/Vector running` | Bool, TTL 5 min | — (a missing value turns it to Timeout) |
//! | `Product logs/Undelivered bytes` | Int · bytes (saturates at 2 GiB) | — |
//! | `Product logs/Oldest undelivered` | Int · seconds | value > 3600 → notification, hourly |
//! | `Product logs/Errors` | Int · count per minute | — |
//! | `Product logs/Discarded events` | Int · count per minute | — |
//! | `Product logs/Undelivered files deleted` | Int · count per minute; Error with the last file, its size, age and why in the comment when above 0 | value > 0 → notification, hourly |
//! | `Product logs/Not read` | Int · count; status Ok, the sources and containers named in the comment | value > 0 → warning notification, hourly |
//! | `Product logs/Configuration` | String | — |
//! | `Product logs/Other products` | String: the products the host's keys of other products name, then each key's problem (#2118 part 6a, `crate::product_keys`); Error when a key has one | — |
//! | `Product logs/Sources/<source>` | String: `ok`, `repeated first line`, `deletion off`, `line too long`, `undelivered deleted`, `read twice` (Linux, since 0.18.18), `not applied`, `error`; the detail in the comment; also each source of an additional product (`<tag>-src-*`; Linux, since 0.18.18: `error` with "read by product …" when another product reads its containers); at most [`MAX_SOURCES`], the own product's first ([`within_budget`]) | — |
//!
//! "Undelivered" counts complete lines Vector has not read yet: its read position of a file moves
//! only when the log store answered 2xx (ADR-0026 point 7), so a store that refuses or is
//! unreachable shows here first. Errors are Vector's component errors and failed or refused
//! requests (each retry counts), per minute. `Undelivered files deleted` counts the files the
//! delivery-bound retention deleted without their delivery (case 3, `crate::rule`): kept for
//! their retention and unchanged for longer; `Oldest undelivered` is its early warning. `Not read`
//! (#2101) counts what Vector does not read now: the sources it reported read errors for since
//! the helper's last pass, and the containers whose log cannot be read where Docker keeps it
//! (Linux, #2208); each also turns its source's sensor to `error`.

use std::time::Duration;

use serde_json::{json, Value};

use crate::service::HELPER_UNIT;
use crate::status::{LocalStatus, SourceState, Status};

/// What the sensors' texts call the host's own parts: the only thing that differs between the
/// agents' sensors (the paths, types, units, alert and readings are the same).
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct HostNames {
    /// Vector's service, as the `Vector running` description names it.
    pub vector_service: &'static str,
    /// Who posts the sensors, for the same description.
    pub poster: &'static str,
    /// What applies the configuration, as `Configuration` names it.
    pub applier: &'static str,
    /// Where it says why it did not take a configuration.
    pub applier_log: &'static str,
    /// The pointer `Configuration` gives when the report names no problem.
    pub see_log: &'static str,
    /// The host reads Docker containers: `read twice` (#2118) is a state of its sources, and the
    /// other products' sources are posted too. The Windows agent has none (its schema refuses
    /// `docker_logs`), so its sensor table, the golden file its C++ is checked against, does not
    /// name the state.
    pub containers: bool,
}

/// The Linux agent: `hsm-vector.service` and the root helper.
pub const LINUX: HostNames = HostNames {
    vector_service: "`hsm-vector.service`",
    poster: "the root helper's status",
    applier: HELPER_UNIT,
    applier_log: "its journal",
    see_log: "see the helper's log",
    containers: true,
};

/// The Windows agent: the `HsmVector` service, applied by the agent itself.
pub const WINDOWS: HostNames = HostNames {
    vector_service: "the `HsmVector` service",
    poster: "the HSM agent",
    applier: "the HSM agent",
    applier_log: "its log",
    see_log: "see the agent's log",
    containers: false,
};

pub const ROOT: &str = "Product logs";

pub const RUNNING: &str = "Vector running";
pub const UNDELIVERED_BYTES: &str = "Undelivered bytes";
pub const OLDEST_UNDELIVERED: &str = "Oldest undelivered";
pub const ERRORS: &str = "Errors";
pub const DISCARDED_EVENTS: &str = "Discarded events";
pub const UNDELIVERED_FILES_DELETED: &str = "Undelivered files deleted";
pub const NOT_READ: &str = "Not read";
pub const CONFIGURATION: &str = "Configuration";
/// The keys of other products on the host (#2118 part 6a): posted by the agent from its own check
/// (`crate::product_keys`), not from the helper's status.
pub const OTHER_PRODUCTS: &str = "Other products";
/// The folder of the per-source sensors.
pub const SOURCES: &str = "Sources";

/// How often the agent reads the status and posts it.
pub const PERIOD: Duration = Duration::from_secs(60);
/// The helper writes every 30 s: three passes missed is an outage.
pub const STALE: Duration = Duration::from_secs(90);
pub const RUNNING_TTL: Duration = Duration::from_secs(5 * 60);
/// The default alert of `Oldest undelivered` (approved design: more than 1 h).
pub const OLDEST_ALERT_SECS: i32 = 3600;
/// The notification of that alert.
pub const OLDEST_ALERT_TEMPLATE: &str =
    "[$product]$path: log lines waiting $value s for the log store";
/// The default alert of `Undelivered files deleted`: any.
pub const UNDELIVERED_DELETED_ALERT_TARGET: i32 = 0;
/// The notification of that alert.
pub const UNDELIVERED_DELETED_ALERT_TEMPLATE: &str =
    "[$product]$path: $value log files deleted without delivery after their retention";
/// The default alert of `Not read`: any (#2101).
pub const NOT_READ_ALERT_TARGET: i32 = 0;
/// The notification of that alert: the comment names what is not read and why.
pub const NOT_READ_ALERT_TEMPLATE: &str =
    "[$product]$path: Vector does not read $value log source(s) or container(s): $comment";
/// The most entries `Not read` names in its comment; more read `and N more`.
pub const NOT_READ_NAMED: usize = 20;
/// The most sources [`left_out_line`] names; more read `and N more`.
pub const LEFT_OUT_NAMED: usize = 5;
/// At most this many per-source sensors post at once (the server has no sensor delete).
pub const MAX_SOURCES: usize = 100;

pub const UNIT_BYTES: i32 = 1;
pub const UNIT_SECONDS: i32 = 1011;
pub const UNIT_COUNT: i32 = 1100;

/// The Linux agent's [`running_description`].
pub const RUNNING_DESCRIPTION: &str =
    "The Vector that ships this host's logs (`hsm-vector.service`) runs and serves \
     its metrics. Posted every minute by the root helper's status; a missing \
     value turns the sensor to Timeout.";

/// The description of `Vector running`, naming the host's service.
pub fn running_description(names: &HostNames) -> String {
    format!(
        "The Vector that ships this host's logs ({}) runs and serves its metrics. Posted every \
         minute by {}; a missing value turns the sensor to Timeout.",
        names.vector_service, names.poster
    )
}
pub const UNDELIVERED_BYTES_DESCRIPTION: &str =
    "Bytes of complete lines in the log files Vector follows that the log store has \
     not acknowledged yet (Vector's read position moves only on the store's 2xx). \
     Error, with what could not be seen in the comment, when the agent could not \
     look at every followed file: the value then counts only the files it saw.";
pub const ERRORS_DESCRIPTION: &str =
    "Vector's errors in the last minute: component errors and requests to the log \
     store that failed or were refused (each retry counts).";
pub const DISCARDED_EVENTS_DESCRIPTION: &str = "Events Vector discarded in the last minute.";
pub const UNDELIVERED_FILES_DELETED_DESCRIPTION: &str =
    "Log files deleted in the last minute without being delivered: kept for their \
     storage class's retention (never less than the host policy's minRetentionSecs) \
     and unchanged for longer, so the log store would no longer keep their lines \
     either. Error, with the last file, its size, age and why it was not delivered \
     in the comment, when above 0; the agent's log names every file. Alert above 0. \
     `Oldest undelivered` warns long before.";
pub const NOT_READ_DESCRIPTION: &str =
    "Log sources and containers Vector does not read now, each named in the comment with \
     why: a source Vector keeps failing to read (its read errors grew by 10 or more at once, \
     or in two passes in a row; a single error, such as one on a log rotation, counts only in \
     Errors; its own log names the file or the reason), and a container whose log the agent cannot \
     read (another logging driver than `json-file`, Docker's folder moved or missing, a compressed \
     log that cannot be unpacked; Linux only). \
     Status Ok; the source's own sensor is `error` with the same text. Alert above 0.";
pub const CONFIGURATION_DESCRIPTION: &str =
    "The host configuration the server sent for this host's Vector: its \
     version, and whether all of it is in effect (Error: a part was refused \
     or Vector did not take it; the last good configuration keeps running).";
pub const OTHER_PRODUCTS_DESCRIPTION: &str =
    "The other products this agent may serve: the products whose access keys the host's \
     administrator added beside the agent's own key (`--add-product-key`), each checked against \
     the server at start, every hour and when the file changes. `serves also: <product>, ...`, \
     then `a key in <file> line N: <problem>` for a line that is not a key, a key the server \
     refuses or one without canSendLogs (Error). No key is ever shown. No value while the host \
     has no such file.";

/// The description of a source's sensor: the states the host's sources have.
pub fn source_description(names: &HostNames) -> String {
    let read_twice = if names.containers {
        "`read twice` (it reads containers another source reads too, because leaving them out \
         could lose them); "
    } else {
        ""
    };
    format!(
        "The state of this log source on the host: `ok`; `repeated first line` (files start with \
         the same line, Vector reads one of them); `deletion off` (its configuration does not let \
         the agent tell delivered files); `line too long` (a line over max_line_bytes, which \
         Vector discards: the file is not delivered and stays for its retention); `undelivered \
         deleted` (the last deletion pass deleted an undelivered file after its retention); \
         {read_twice}`not applied` (the server's configuration was refused); `error` (the agent \
         could not look at its files, or Vector does not read it or one of its containers: see \
         `Not read`). The comment names the file, the container or the reason."
    )
}

/// The states of a source's sensor on the host, the least bad first.
pub fn source_states(names: &HostNames) -> Vec<&'static str> {
    [
        SourceState::Ok,
        SourceState::RepeatedFirstLine,
        SourceState::DeletionOff,
        SourceState::LineTooLong,
        SourceState::UndeliveredDeleted,
        SourceState::ReadTwice,
        SourceState::NotApplied,
        SourceState::Error,
    ]
    .into_iter()
    .filter(|state| names.containers || *state != SourceState::ReadTwice)
    .map(SourceState::as_str)
    .collect()
}

/// A source's reading: its id, its state and the detail.
pub type SourceReading = (String, String, Option<String>);

/// The sources that get a sensor, and those left out: the first [`MAX_SOURCES`] of
/// [`Readings::sources`], so the own product's come before the other products' (#2118). Of the
/// sources now only: one that is gone takes no place.
pub fn within_budget(sources: &[SourceReading]) -> (&[SourceReading], &[SourceReading]) {
    sources.split_at(sources.len().min(MAX_SOURCES))
}

/// What says that sources have no sensor (rule 8), for the comment of `Configuration` and the
/// agent's log; `None`: every source has one.
pub fn left_out_line(left_out: &[SourceReading]) -> Option<String> {
    let count = left_out.len();
    (count > 0).then(|| {
        let mut named = left_out
            .iter()
            .take(LEFT_OUT_NAMED)
            .map(|(id, _, _)| id.as_str())
            .collect::<Vec<_>>()
            .join(", ");
        if count > LEFT_OUT_NAMED {
            named.push_str(&format!(" and {} more", count - LEFT_OUT_NAMED));
        }
        format!(
            "{count} of this host's log sources have no state sensor (at most {MAX_SOURCES}, the \
             agent's own product first): {named}."
        )
    })
}

/// The description of `Oldest undelivered`, which names its alert's threshold.
pub fn oldest_undelivered_description() -> String {
    format!(
        "How long the oldest lines of this host's log files have waited for the log store's \
         acknowledgement, in seconds (0: nothing waits). Alert above {OLDEST_ALERT_SECS} s: \
         the host keeps an undelivered file only for its storage class's retention, then \
         deletes it (`Undelivered files deleted`), and this is where it shows first. Error, \
         with what could not be seen in the comment, when the agent could not look at every \
         followed file: the value then counts only the files it saw."
    )
}

/// The sensor's path under [`ROOT`].
pub fn path(name: &str) -> String {
    format!("{ROOT}/{name}")
}

/// The path of one source's sensor.
pub fn source_path(id: &str) -> String {
    path(&format!("{SOURCES}/{id}"))
}

/// The sensor table as data, for an agent that registers the sensors from outside Rust (the
/// Windows agent's C++, which checks its own table against the golden
/// `tests/contracts/product-logs/sensors.json` this renders for [`WINDOWS`]).
pub fn table(names: &HostNames) -> Value {
    let int = |name: &str, unit: i32, description: String| {
        json!({"name": name, "path": path(name), "type": "int", "unit": unit,
               "description": description})
    };
    json!({
        "root": ROOT,
        "periodSecs": PERIOD.as_secs(),
        "staleSecs": STALE.as_secs(),
        "maxSources": MAX_SOURCES,
        "sensors": [
            {"name": RUNNING, "path": path(RUNNING), "type": "bool", "aggregateData": true,
             "ttlSecs": RUNNING_TTL.as_secs(), "description": running_description(names)},
            int(UNDELIVERED_BYTES, UNIT_BYTES, UNDELIVERED_BYTES_DESCRIPTION.into()),
            {"name": OLDEST_UNDELIVERED, "path": path(OLDEST_UNDELIVERED), "type": "int",
             "unit": UNIT_SECONDS, "description": oldest_undelivered_description(),
             "alert": {"kind": "instant", "property": "value", "operation": "greaterThan",
                       "target": OLDEST_ALERT_SECS, "template": OLDEST_ALERT_TEMPLATE,
                       "repeat": "hourly", "icon": "warning", "destination": "fromParent"}},
            int(ERRORS, UNIT_COUNT, ERRORS_DESCRIPTION.into()),
            int(DISCARDED_EVENTS, UNIT_COUNT, DISCARDED_EVENTS_DESCRIPTION.into()),
            {"name": UNDELIVERED_FILES_DELETED, "path": path(UNDELIVERED_FILES_DELETED),
             "type": "int", "unit": UNIT_COUNT,
             "description": UNDELIVERED_FILES_DELETED_DESCRIPTION,
             "alert": {"kind": "instant", "property": "value", "operation": "greaterThan",
                       "target": UNDELIVERED_DELETED_ALERT_TARGET,
                       "template": UNDELIVERED_DELETED_ALERT_TEMPLATE,
                       "repeat": "hourly", "icon": "error", "destination": "fromParent"}},
            {"name": NOT_READ, "path": path(NOT_READ), "type": "int", "unit": UNIT_COUNT,
             "description": NOT_READ_DESCRIPTION,
             "alert": {"kind": "instant", "property": "value", "operation": "greaterThan",
                       "target": NOT_READ_ALERT_TARGET, "template": NOT_READ_ALERT_TEMPLATE,
                       "repeat": "hourly", "icon": "warning", "destination": "fromParent"}},
            {"name": CONFIGURATION, "path": path(CONFIGURATION), "type": "string",
             "aggregateData": true, "description": CONFIGURATION_DESCRIPTION},
            {"name": OTHER_PRODUCTS, "path": path(OTHER_PRODUCTS), "type": "string",
             "aggregateData": true, "description": OTHER_PRODUCTS_DESCRIPTION}
        ],
        "source": {"folder": path(SOURCES), "type": "string", "aggregateData": true,
                   "description": source_description(names),
                   "states": source_states(names),
                   "okState": "ok"}
    })
}

/// The status a value carries; the agent maps it to its collector's.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum SensorStatus {
    Ok,
    Error,
}

/// A source's sensor status: Ok only for `ok`, and for the computer's own log while nobody has
/// allowed it on this host (`not applied`, with that as the detail): a choice, not a fault.
pub fn source_status(state: &str, detail: Option<&str>) -> SensorStatus {
    let waits = |detail: &str| {
        // `<file> <version>: <reason>` (ApplyReport::not_in_effect).
        detail
            .split_once(": ")
            .is_some_and(|(_, reason)| crate::policy::is_system_log_not_allowed(reason))
    };
    if state == "ok" || (state == "not applied" && detail.is_some_and(waits)) {
        SensorStatus::Ok
    } else {
        SensorStatus::Error
    }
}

/// The directive's argument when there is nothing to ship.
pub const NOTHING: &str = "none";

/// What the server wants this host to run.
#[derive(Clone, Debug, PartialEq, Eq)]
pub enum Wanted {
    /// `log-configuration:none`: nothing to ship.
    Nothing,
    /// `log-configuration:<version>`.
    Version(String),
}

impl Wanted {
    /// The version as the helper and the sensor name it.
    pub fn version(&self) -> &str {
        match self {
            Wanted::Nothing => NOTHING,
            Wanted::Version(version) => version,
        }
    }
}

/// What has been handed to the helper.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct HandedOver {
    pub version: String,
    /// `CLOCK_MONOTONIC` when the file was in place: a helper status from a pass that began later
    /// has read it.
    pub at_mono_ns: u64,
}

/// What the `Configuration` sensor needs to know of the delivery.
#[derive(Clone, Debug, Default, PartialEq, Eq)]
pub struct Delivery {
    /// What the server wants (the latest directive).
    pub wanted: Option<Wanted>,
    pub handed_over: Option<HandedOver>,
    /// Why the wanted configuration is not handed over: the last fetch failed, or the server's
    /// directive named no version. `None` once it is handed over.
    pub problem: Option<String>,
}

/// What one status means for the sensors; a pure function of the status and the previous one.
#[derive(Clone, Debug, PartialEq)]
pub struct Readings {
    pub running: bool,
    /// Saturates at `i32::MAX` (2 GiB), the widest an Int sensor carries.
    pub undelivered_bytes: i32,
    pub oldest_undelivered_secs: i32,
    /// Why the two above count only part of the files (the survey could not see every one): both
    /// are posted as Error with this comment. `None`: they count every file.
    pub lag_incomplete: Option<String>,
    /// Since the previous status; `None` for the first one, or after the helper restarted (its
    /// totals started again).
    pub errors: Option<i32>,
    pub discarded: Option<i32>,
    /// Undelivered files deleted since the previous status, like `errors`; Error with the last
    /// one in the comment when above 0.
    pub undelivered_deleted: Option<Counted>,
    /// `Not read` (#2101): how many sources and containers Vector does not read now, named in
    /// the comment. Status Ok: the alert, not the status, tells.
    pub not_read: Counted,
    /// `None` until the server sent a configuration. Error too while the `local` folder does
    /// not validate (#2118 part 8).
    pub configuration: Option<(String, SensorStatus)>,
    /// The comment of `Configuration`: the `local` folder's line ([`LocalStatus::line`]), once an
    /// apply judged it.
    pub configuration_comment: Option<String>,
    /// (source, state, detail)
    pub sources: Vec<SourceReading>,
}

/// A count since the previous status, with its status and comment.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct Counted {
    pub value: i32,
    pub status: SensorStatus,
    pub comment: Option<String>,
}

/// `Undelivered files deleted` of `status` since `previous`.
fn undelivered_deleted(status: &Status, previous: Option<&Status>) -> Option<Counted> {
    let value = delta(
        status.undelivered_deleted_total,
        previous.map(|p| p.undelivered_deleted_total),
    )?;
    Some(if value > 0 {
        Counted {
            value,
            status: SensorStatus::Error,
            comment: status.last_undelivered_deleted.clone(),
        }
    } else {
        Counted {
            value,
            status: SensorStatus::Ok,
            comment: None,
        }
    })
}

/// `Not read` of `status`: how many, each named (`<source>: <why>`), at most
/// [`NOT_READ_NAMED`].
fn not_read(status: &Status) -> Counted {
    let lines: Vec<String> = status.not_read.iter().map(|entry| entry.line()).collect();
    let mut comment = lines
        .iter()
        .take(NOT_READ_NAMED)
        .cloned()
        .collect::<Vec<_>>()
        .join("; ");
    if lines.len() > NOT_READ_NAMED {
        comment.push_str(&format!("; and {} more", lines.len() - NOT_READ_NAMED));
    }
    Counted {
        value: saturated(lines.len() as u64),
        status: SensorStatus::Ok,
        comment: (!lines.is_empty()).then_some(comment),
    }
}

fn saturated(value: u64) -> i32 {
    i32::try_from(value).unwrap_or(i32::MAX)
}

fn delta(now: u64, before: Option<u64>) -> Option<i32> {
    match before {
        Some(before) if now >= before => Some(saturated(now - before)),
        _ => None,
    }
}

/// The `Configuration` sensor: always the version first (the server reads it from the text:
/// `<version> applied`, or `<version> not fully applied: <why>`), then, by what went wrong first:
///
/// 1. the probe could not fetch or hand over what the server wants (`delivery.problem`): the
///    version wanted, why, and what the helper has in effect;
/// 2. the helper did not take the handover this pass (`status.handover`: unreadable, refused as a
///    whole, or no good local policy): the version handed over, and why;
/// 3. the helper's pass began after the probe handed a version over, yet it reports another one;
/// 4. else what the helper reports of the configuration it applied.
pub fn configuration_reading(
    status: &Status,
    delivery: Option<&Delivery>,
) -> Option<(String, SensorStatus)> {
    configuration_reading_on(&LINUX, status, delivery)
}

/// [`configuration_reading`] on the host `names` names.
pub fn configuration_reading_on(
    names: &HostNames,
    status: &Status,
    delivery: Option<&Delivery>,
) -> Option<(String, SensorStatus)> {
    let applier = names.applier;
    let helper = status.configuration.as_ref();
    let handed_over = delivery.and_then(|delivery| delivery.handed_over.as_ref());
    if let Some((delivery, problem)) =
        delivery.and_then(|delivery| delivery.problem.as_ref().map(|p| (delivery, p)))
    {
        let wanted = delivery
            .wanted
            .as_ref()
            .map(Wanted::version)
            .or(handed_over.map(|h| h.version.as_str()))
            .or(helper.map(|c| c.version.as_str()))
            .unwrap_or("?");
        let in_effect = match helper {
            Some(c) if c.complete => format!("{} is in effect", c.version),
            Some(c) => format!("{} is partly in effect", c.version),
            None => "nothing is in effect".to_string(),
        };
        return Some((
            format!("{wanted} not fully applied: {problem}; {in_effect}"),
            SensorStatus::Error,
        ));
    }
    if let Some(reason) = &status.handover {
        let version = handed_over
            .map(|h| h.version.as_str())
            .or(helper.map(|c| c.version.as_str()))
            .unwrap_or("?");
        return Some((
            format!("{version} not fully applied: {applier} did not take it: {reason}"),
            SensorStatus::Error,
        ));
    }
    if let Some(handed_over) = handed_over {
        let read_since = handed_over.at_mono_ns != 0 && status.mono_ns > handed_over.at_mono_ns;
        if read_since && helper.map(|c| c.version.as_str()) != Some(handed_over.version.as_str()) {
            return Some((
                format!(
                    "{} not fully applied: {applier} has not taken it (see {})",
                    handed_over.version, names.applier_log
                ),
                SensorStatus::Error,
            ));
        }
    }
    helper.map(|configuration| {
        if configuration.complete {
            (
                format!("{} applied", configuration.version),
                SensorStatus::Ok,
            )
        } else {
            (
                format!(
                    "{} not fully applied: {}",
                    configuration.version,
                    configuration.problem.as_deref().unwrap_or(names.see_log)
                ),
                SensorStatus::Error,
            )
        }
    })
}

impl Readings {
    /// `delivery`: what the probe fetched and handed to the helper, when it fetches; `None` leaves
    /// `Configuration` to the helper's report alone.
    pub fn of(status: &Status, previous: Option<&Status>, delivery: Option<&Delivery>) -> Readings {
        Readings::on(&LINUX, status, previous, delivery)
    }

    /// [`Readings::of`] on the host `names` names.
    pub fn on(
        names: &HostNames,
        status: &Status,
        previous: Option<&Status>,
        delivery: Option<&Delivery>,
    ) -> Readings {
        let mut configuration = configuration_reading_on(names, status, delivery);
        if let (Some((_, sensor)), Some(LocalStatus { error: Some(_), .. })) =
            (&mut configuration, &status.local)
        {
            *sensor = SensorStatus::Error;
        }
        Readings {
            running: status.vector.running,
            undelivered_bytes: saturated(status.lag.undelivered_bytes),
            oldest_undelivered_secs: saturated(status.lag.oldest_undelivered_secs),
            lag_incomplete: status.lag.incomplete.as_ref().map(|doubt| {
                format!("survey incomplete, counts only the files it could see: {doubt}")
            }),
            errors: delta(
                status.vector.errors_total,
                previous.map(|p| p.vector.errors_total),
            ),
            discarded: delta(
                status.vector.discarded_events_total,
                previous.map(|p| p.vector.discarded_events_total),
            ),
            undelivered_deleted: undelivered_deleted(status, previous),
            not_read: not_read(status),
            configuration_comment: configuration
                .as_ref()
                .and(status.local.as_ref())
                .map(LocalStatus::line),
            configuration,
            // The own product's first. An additional product's (#2118 part 6c, `<tag>-src-*`)
            // follow on Linux (0.18.18), so the server can tell that product what this host does
            // with each of its sources; a Windows agent posts `Other products` alone for it.
            sources: [false, true]
                .into_iter()
                .take(1 + usize::from(names.containers))
                .flat_map(|additional| {
                    status.sources.iter().filter(move |(id, _)| {
                        crate::additional::tag_of_name(id).is_some() == additional
                    })
                })
                .filter_map(|(id, source)| {
                    source.state.map(|state| {
                        (
                            id.clone(),
                            state.as_str().to_string(),
                            source.detail.clone(),
                        )
                    })
                })
                .collect(),
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::service::UNIT as VECTOR_UNIT;
    use crate::status::{ConfigurationStatus, LagStatus, SourceStatus, VectorStatus};

    fn status(errors: u64, complete: bool) -> Status {
        let mut status = Status::new(1, 2);
        status.vector = VectorStatus {
            running: true,
            errors_total: errors,
            discarded_events_total: 4,
        };
        status.lag = LagStatus {
            undelivered_bytes: 512,
            oldest_undelivered_secs: 3700,
            incomplete: None,
        };
        status.configuration = Some(ConfigurationStatus {
            version: "rules-7".into(),
            complete,
            problem: (!complete).then(|| "app.json refused".into()),
        });
        status.sources.insert(
            "app".into(),
            SourceStatus {
                state: Some(SourceState::LineTooLong),
                detail: Some("/var/log/hsm/app/a.log".into()),
            },
        );
        status
    }

    /// The `local` folder (#2118 part 8) is the comment of `Configuration`; a broken file there
    /// turns it Error with the text unchanged (the server reads the version from the text).
    #[test]
    fn the_local_folder_is_the_comment_of_configuration() {
        let mut status = status(1, true);
        assert_eq!(
            Readings::of(&status, None, None).configuration_comment,
            None
        );
        status.local = Some(crate::status::LocalStatus::valid(2));
        let readings = Readings::of(&status, None, None);
        assert_eq!(
            readings.configuration,
            Some(("rules-7 applied".into(), SensorStatus::Ok))
        );
        assert_eq!(
            readings.configuration_comment.as_deref(),
            Some("Local Vector config on this host: 2 files, valid. Not managed by HSM.")
        );
        status.local = Some(crate::status::LocalStatus::invalid(
            1,
            "duplicate sink id found: out".into(),
        ));
        let readings = Readings::of(&status, None, None);
        assert_eq!(
            readings.configuration,
            Some(("rules-7 applied".into(), SensorStatus::Error))
        );
        assert_eq!(
            readings.configuration_comment.as_deref(),
            Some(
                "Local Vector config on this host: 1 file, invalid: duplicate sink id found: out. \
                 Not managed by HSM. Vector keeps its last good configuration; HSM's changes wait \
                 until it is fixed."
            )
        );
        // Vector not running (a narrowed policy stopped it and it cannot load the folder): said so.
        status.local.as_mut().unwrap().vector_stopped = true;
        assert_eq!(
            Readings::of(&status, None, None)
                .configuration_comment
                .as_deref(),
            Some(
                "Local Vector config on this host: 1 file, invalid: duplicate sink id found: out. \
                 Not managed by HSM. Vector is stopped; HSM's changes wait until it is fixed."
            )
        );
    }

    /// A survey that could not see every file never posts its partial lag as a confident value.
    #[test]
    fn an_incomplete_survey_turns_both_lag_sensors_to_error() {
        let mut status = status(1, true);
        assert_eq!(Readings::of(&status, None, None).lag_incomplete, None);
        status.lag.incomplete = Some("/var/log/hsm/app: cannot open: ENOSYS".into());
        let readings = Readings::of(&status, None, None);
        assert_eq!(
            readings.lag_incomplete.as_deref(),
            Some(
                "survey incomplete, counts only the files it could see: \
                 /var/log/hsm/app: cannot open: ENOSYS"
            )
        );
        assert_eq!(readings.undelivered_bytes, 512);
    }

    #[test]
    fn the_sensor_table_is_the_agents_contract() {
        // Paths and the alert are what the server and the alert templates key on: an agent on
        // another platform posts exactly these (rule 10).
        assert_eq!(path(RUNNING), "Product logs/Vector running");
        assert_eq!(path(UNDELIVERED_BYTES), "Product logs/Undelivered bytes");
        assert_eq!(path(OLDEST_UNDELIVERED), "Product logs/Oldest undelivered");
        assert_eq!(path(ERRORS), "Product logs/Errors");
        assert_eq!(path(DISCARDED_EVENTS), "Product logs/Discarded events");
        assert_eq!(
            path(UNDELIVERED_FILES_DELETED),
            "Product logs/Undelivered files deleted"
        );
        assert_eq!(path(CONFIGURATION), "Product logs/Configuration");
        assert_eq!(source_path("app"), "Product logs/Sources/app");
        assert_eq!(
            (UNIT_BYTES, UNIT_SECONDS, UNIT_COUNT),
            (1, 1011, 1100),
            "the server's Unit values"
        );
        assert!(oldest_undelivered_description().contains("Alert above 3600 s"));
        assert_eq!(source_status("ok", None), SensorStatus::Ok);
        // The computer's own log not allowed on this host: no fault. Any other refusal is one.
        for (why, expected) in [
            ("the system log: '*' is not in journaldUnits of /etc/p.json", SensorStatus::Ok),
            (
                "the system log: Event Log channel 'System' is not in eventLogChannels of C:\\p.json",
                SensorStatus::Ok,
            ),
            ("journal unit 'app.service' is not in journaldUnits of /etc/p.json", SensorStatus::Error),
            (
                "Event Log channel 'Security' is not in eventLogChannels of C:\\p.json",
                SensorStatus::Error,
            ),
            ("'/srv/x' is not under readRoots of /etc/p.json", SensorStatus::Error),
        ] {
            let detail = format!("source-x.json 1: source 'src-x': {why}");
            assert_eq!(source_status("not applied", Some(&detail)), expected, "{why}");
            assert_eq!(source_status("error", Some(&detail)), SensorStatus::Error);
        }
        assert_eq!(source_status("line too long", None), SensorStatus::Error);
        assert_eq!(Wanted::Nothing.version(), NOTHING);
    }

    /// Bot finding 2 on the step 2 PR: the texts name the host's own service and applier; the
    /// Linux agent's stay what they were.
    #[test]
    fn the_texts_name_the_hosts_own_parts() {
        assert_eq!(running_description(&LINUX), RUNNING_DESCRIPTION);
        let windows = running_description(&WINDOWS);
        assert!(windows.contains("`HsmVector`"), "{windows}");
        assert!(!windows.contains("hsm-vector.service"), "{windows}");
        let mut refused = status(1, true);
        refused.handover = Some("unreadable".into());
        let (text, _) = configuration_reading_on(&WINDOWS, &refused, None).unwrap();
        assert_eq!(
            text,
            "rules-7 not fully applied: the HSM agent did not take it: unreadable"
        );
        let (text, _) = configuration_reading(&refused, None).unwrap();
        assert!(text.contains(HELPER_UNIT), "{text}");
        let (text, _) = configuration_reading_on(&WINDOWS, &status(1, false), None).unwrap();
        assert_eq!(text, "rules-7 not fully applied: app.json refused");
        for names in [LINUX, WINDOWS] {
            let text = table(&names).to_string();
            assert!(!text.contains(if names == LINUX { "HsmVector" } else { "hsm-" }));
        }
        assert!(table(&LINUX).to_string().contains(VECTOR_UNIT));
    }

    /// The Windows agent's sensor table, which its C++ checks its own against (step 4): written
    /// here, `HSM_UPDATE_GOLDEN=1` rewrites it.
    #[test]
    fn the_windows_sensor_table_is_the_golden_file() {
        let path = std::path::Path::new(env!("CARGO_MANIFEST_DIR"))
            .join("../../../tests/contracts/product-logs/sensors.json");
        let mut text = serde_json::to_string_pretty(&table(&WINDOWS)).unwrap();
        text.push('\n');
        if std::env::var_os("HSM_UPDATE_GOLDEN").is_some() {
            std::fs::write(&path, &text).unwrap();
        }
        let on_disk = std::fs::read_to_string(&path)
            .unwrap_or_else(|error| panic!("{}: {error}", path.display()))
            .replace("\r\n", "\n");
        assert_eq!(
            on_disk,
            text,
            "{} is not the Windows sensor table: run the test with HSM_UPDATE_GOLDEN=1",
            path.display()
        );
    }

    #[test]
    fn readings_follow_the_status() {
        let first = Readings::of(&status(10, true), None, None);
        assert!(first.running);
        assert_eq!(
            (first.undelivered_bytes, first.oldest_undelivered_secs),
            (512, 3700)
        );
        assert_eq!(
            (first.errors, first.discarded),
            (None, None),
            "the first one is the baseline"
        );
        assert_eq!(
            first.configuration,
            Some(("rules-7 applied".to_string(), SensorStatus::Ok))
        );
        assert_eq!(
            first.sources,
            vec![(
                "app".to_string(),
                "line too long".to_string(),
                Some("/var/log/hsm/app/a.log".to_string())
            )]
        );
        let second = Readings::of(&status(15, false), Some(&status(10, true)), None);
        assert_eq!((second.errors, second.discarded), (Some(5), Some(0)));
        let (text, sensor_status) = second.configuration.unwrap();
        assert!(
            text.contains("not fully applied: app.json refused"),
            "{text}"
        );
        assert_eq!(sensor_status, SensorStatus::Error);
        // The helper restarted: its totals started again, nothing is posted for that minute.
        assert_eq!(
            Readings::of(&status(3, true), Some(&status(10, true)), None).errors,
            None
        );
        // More than an Int sensor carries: the widest value, not a wrapped one.
        let mut huge = status(10, true);
        huge.lag.undelivered_bytes = 5 << 30;
        assert_eq!(Readings::of(&huge, None, None).undelivered_bytes, i32::MAX);
    }

    /// `read twice` is a state of the Linux agent's sources only: containers are read there alone.
    #[test]
    fn read_twice_is_a_state_of_a_host_that_reads_containers() {
        let state = SourceState::ReadTwice.as_str();
        assert!(source_states(&LINUX).contains(&state));
        assert!(source_description(&LINUX).contains("; `read twice` (it reads containers another"));
        assert!(!source_states(&WINDOWS).contains(&state));
        assert!(!source_description(&WINDOWS).contains(state));
        assert_eq!(source_status(state, None), SensorStatus::Error);
        assert_eq!(table(&LINUX)["source"]["states"][5], state);
    }

    /// Finding 7 of the review of 2bce5dddc..5f0d60b4f: at most 100 sources have a sensor, the
    /// own product's first, and the ones left out are said.
    #[test]
    fn the_own_products_sources_come_first_and_the_ones_left_out_are_said() {
        let mut status = status(10, true);
        status.sources.clear();
        // "p0a1b2c3d-…" sorts before "src-…".
        for i in 0..60 {
            let own = format!("src-{i:03}");
            let other = format!("p0a1b2c3d-src-{i:03}");
            for id in [own, other] {
                status.sources.insert(
                    id,
                    SourceStatus {
                        state: Some(SourceState::Ok),
                        detail: None,
                    },
                );
            }
        }
        let sources = Readings::of(&status, None, None).sources;
        let (kept, left_out) = within_budget(&sources);
        assert_eq!(kept.len(), MAX_SOURCES);
        assert!(kept[..60].iter().all(|(id, _, _)| id.starts_with("src-")));
        assert_eq!(left_out.len(), 20);
        assert_eq!(left_out[0].0, "p0a1b2c3d-src-040");
        assert_eq!(
            left_out_line(left_out).unwrap(),
            "20 of this host's log sources have no state sensor (at most 100, the agent's own \
             product first): p0a1b2c3d-src-040, p0a1b2c3d-src-041, p0a1b2c3d-src-042, \
             p0a1b2c3d-src-043, p0a1b2c3d-src-044 and 15 more."
        );
        assert_eq!(left_out_line(&[]), None);
    }

    /// #2118, 0.18.18: an additional product's sources are posted after the own ones, so the server
    /// can tell that product what this host does with each; a Windows agent posts none of them.
    #[test]
    fn an_additional_products_sources_follow_the_own_sources() {
        let mut status = status(10, true);
        for (id, state, detail) in [
            ("p0a1b2c3d-src-container-api", SourceState::Error, Some("read by product Shop, which listed it first: container 'shop-api' is read there, not by this source")),
            ("p0a1b2c3d-src-app", SourceState::Ok, None),
            ("p0a1b2c3d-src-container-jobs", SourceState::Ok, None),
        ] {
            status.sources.insert(
                id.into(),
                SourceStatus {
                    state: Some(state),
                    detail: detail.map(str::to_string),
                },
            );
        }
        let ids: Vec<String> = Readings::of(&status, None, None)
            .sources
            .into_iter()
            .map(|(id, state, _)| format!("{id}: {state}"))
            .collect();
        assert_eq!(
            ids,
            [
                "app: line too long",
                "p0a1b2c3d-src-app: ok",
                "p0a1b2c3d-src-container-api: error",
                "p0a1b2c3d-src-container-jobs: ok",
            ]
        );
        let windows = Readings::on(&WINDOWS, &status, None, None).sources;
        assert_eq!(windows.len(), 1, "{windows:?}");
    }

    /// `Undelivered files deleted` counts like `Errors`, and is Error with the last file in its
    /// comment when a file was deleted undelivered in the interval.
    #[test]
    fn undelivered_files_deleted_is_a_count_with_the_last_file() {
        let mut before = status(1, true);
        before.undelivered_deleted_total = 2;
        before.last_undelivered_deleted = Some("deleted undelivered /var/log/hsm/a.log".into());
        assert_eq!(
            Readings::of(&before, None, None).undelivered_deleted,
            None,
            "the first status is the baseline"
        );
        let quiet = Readings::of(&before, Some(&before), None);
        assert_eq!(
            quiet.undelivered_deleted,
            Some(Counted {
                value: 0,
                status: SensorStatus::Ok,
                comment: None
            })
        );
        let mut after = before.clone();
        after.undelivered_deleted_total = 5;
        after.last_undelivered_deleted = Some("deleted undelivered /var/log/hsm/b.log".into());
        assert_eq!(
            Readings::of(&after, Some(&before), None).undelivered_deleted,
            Some(Counted {
                value: 3,
                status: SensorStatus::Error,
                comment: Some("deleted undelivered /var/log/hsm/b.log".into())
            })
        );
        // The helper restarted: its total started again.
        assert_eq!(
            Readings::of(&before, Some(&after), None).undelivered_deleted,
            None
        );
        let table = table(&WINDOWS);
        let sensor = table["sensors"]
            .as_array()
            .unwrap()
            .iter()
            .find(|sensor| sensor["name"] == UNDELIVERED_FILES_DELETED)
            .unwrap();
        assert_eq!(sensor["alert"]["target"], 0);
        assert_eq!(sensor["unit"], UNIT_COUNT);
    }

    /// #2101: `Not read` is how many entries the status names, Ok, each named in the comment
    /// (at most 20), and alerts above 0 as a warning.
    #[test]
    fn not_read_counts_and_names_what_vector_does_not_read() {
        use crate::status::NotRead;
        let quiet = Readings::of(&status(1, true), None, None);
        assert_eq!(
            quiet.not_read,
            Counted {
                value: 0,
                status: SensorStatus::Ok,
                comment: None
            }
        );
        let mut looping = status(1, true);
        looping.not_read = vec![NotRead {
            source: "src-containers".into(),
            container: Some("shop-seq (5d20c97e41ab)".into()),
            detail: "container shop-seq (5d20c97e41ab) is not read: its logging driver is 'local'"
                .into(),
        }];
        assert_eq!(
            Readings::of(&looping, None, None).not_read,
            Counted {
                value: 1,
                status: SensorStatus::Ok,
                comment: Some(
                    "src-containers: container shop-seq (5d20c97e41ab) is not read: its \
                     logging driver is 'local'"
                        .into()
                )
            }
        );
        looping.not_read = (0..25)
            .map(|n| NotRead {
                source: format!("s{n:02}"),
                container: None,
                detail: "x".into(),
            })
            .collect();
        let many = Readings::of(&looping, None, None).not_read;
        assert_eq!(many.value, 25);
        assert!(
            many.comment
                .as_deref()
                .unwrap()
                .ends_with("s19: x; and 5 more"),
            "{many:?}"
        );
        for names in [LINUX, WINDOWS] {
            let table = table(&names);
            let sensor = table["sensors"]
                .as_array()
                .unwrap()
                .iter()
                .find(|sensor| sensor["name"] == NOT_READ)
                .unwrap()
                .clone();
            assert_eq!(sensor["path"], "Product logs/Not read");
            assert_eq!(sensor["alert"]["target"], 0);
            assert_eq!(sensor["alert"]["icon"], "warning");
            assert!(sensor["alert"]["template"]
                .as_str()
                .unwrap()
                .contains("$comment"));
        }
    }

    #[test]
    fn configuration_names_what_the_probe_could_not_hand_over() {
        let helper = status(1, true); // rules-7 applied, pass at mono 1 ns
        let handed = |version: &str, at_mono_ns: u64| HandedOver {
            version: version.into(),
            at_mono_ns,
        };
        // Nothing fetched yet, or all in order: the helper's own word.
        let quiet = Delivery::default();
        assert_eq!(
            configuration_reading(&helper, Some(&quiet)),
            Some(("rules-7 applied".to_string(), SensorStatus::Ok))
        );
        // 1. The fetch failed: the version wanted, why, and what stays in effect.
        let failed = Delivery {
            wanted: Some(Wanted::Version("rules-8".into())),
            handed_over: Some(handed("rules-7", 0)),
            problem: Some("not fetched: the server answered 503: no write login".into()),
        };
        assert_eq!(
            configuration_reading(&helper, Some(&failed)),
            Some((
                "rules-8 not fully applied: not fetched: the server answered 503: no write \
                 login; rules-7 is in effect"
                    .to_string(),
                SensorStatus::Error
            ))
        );
        // The sensor posts it.
        assert_eq!(
            Readings::of(&helper, None, Some(&failed)).configuration,
            configuration_reading(&helper, Some(&failed))
        );
        assert_eq!(
            Readings::of(&helper, None, Some(&failed))
                .configuration
                .map(|(_, status)| status),
            Some(SensorStatus::Error)
        );
        let mut nothing_yet = helper.clone();
        nothing_yet.configuration = None;
        let (text, _) = configuration_reading(&nothing_yet, Some(&failed)).unwrap();
        assert!(text.ends_with("; nothing is in effect"), "{text}");
        // 2. The helper refused the handover this pass: the version handed over, and why.
        let mut refused = helper.clone();
        refused.handover = Some(
            "/var/lib/hsm-linux-probe/product-logs/host-configuration.json is readable by others"
                .into(),
        );
        let delivered = Delivery {
            wanted: Some(Wanted::Version("rules-8".into())),
            handed_over: Some(handed("rules-8", 0)),
            problem: None,
        };
        assert_eq!(
            configuration_reading(&refused, Some(&delivered)),
            Some((
                format!(
                    "rules-8 not fully applied: {HELPER_UNIT} did not take it: \
                     /var/lib/hsm-linux-probe/product-logs/host-configuration.json is readable \
                     by others"
                ),
                SensorStatus::Error
            ))
        );
        // Without the probe's fetch (`None`) the helper's refusal still shows.
        let (text, sensor_status) = configuration_reading(&refused, None).unwrap();
        assert!(
            text.starts_with("rules-7 not fully applied: ") && text.contains("readable by others"),
            "{text}"
        );
        assert_eq!(sensor_status, SensorStatus::Error);
        // 3. A pass that began after the handover reports another version.
        let mut later = helper.clone();
        later.mono_ns = 5_000;
        let in_place = Delivery {
            wanted: Some(Wanted::Version("rules-8".into())),
            handed_over: Some(handed("rules-8", 4_000)),
            problem: None,
        };
        let (text, sensor_status) = configuration_reading(&later, Some(&in_place)).unwrap();
        assert!(
            text.starts_with("rules-8 not fully applied: ") && text.contains("has not taken it"),
            "{text}"
        );
        assert_eq!(sensor_status, SensorStatus::Error);
        // ... but a pass that began before it has simply not read it yet.
        later.mono_ns = 3_000;
        assert_eq!(
            configuration_reading(&later, Some(&in_place)),
            Some(("rules-7 applied".to_string(), SensorStatus::Ok))
        );
        // Once it took it, its word again.
        later.mono_ns = 5_000;
        later.configuration.as_mut().unwrap().version = "rules-8".into();
        assert_eq!(
            configuration_reading(&later, Some(&in_place)),
            Some(("rules-8 applied".to_string(), SensorStatus::Ok))
        );
        assert_eq!(
            Readings::of(&later, None, Some(&in_place)).configuration,
            Some(("rules-8 applied".to_string(), SensorStatus::Ok))
        );
    }
}
