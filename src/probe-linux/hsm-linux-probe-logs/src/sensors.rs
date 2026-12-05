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
//! | `Product logs/Configuration` | String | — |
//! | `Product logs/Sources/<source>` | String: `ok`, `repeated first line`, `deletion off`, `line too long`, `not applied`, `error`; the detail in the comment | — |
//!
//! "Undelivered" counts complete lines Vector has not read yet: its read position of a file moves
//! only when the log store answered 2xx (ADR-0026 point 7), so a store that refuses or is
//! unreachable shows here first. Errors are Vector's component errors and failed or refused
//! requests (each retry counts), per minute.

use std::time::Duration;

use crate::service::HELPER_UNIT;
use crate::status::Status;

pub const ROOT: &str = "Product logs";

pub const RUNNING: &str = "Vector running";
pub const UNDELIVERED_BYTES: &str = "Undelivered bytes";
pub const OLDEST_UNDELIVERED: &str = "Oldest undelivered";
pub const ERRORS: &str = "Errors";
pub const DISCARDED_EVENTS: &str = "Discarded events";
pub const CONFIGURATION: &str = "Configuration";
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
/// At most this many per-source sensors (the server has no sensor delete).
pub const MAX_SOURCES: usize = 100;

pub const UNIT_BYTES: i32 = 1;
pub const UNIT_SECONDS: i32 = 1011;
pub const UNIT_COUNT: i32 = 1100;

pub const RUNNING_DESCRIPTION: &str =
    "The Vector that ships this host's logs (`hsm-vector.service`) runs and serves \
     its metrics. Posted every minute by the root helper's status; a missing \
     value turns the sensor to Timeout.";
pub const UNDELIVERED_BYTES_DESCRIPTION: &str =
    "Bytes of complete lines in the log files Vector follows that the log store has \
     not acknowledged yet (Vector's read position moves only on the store's 2xx).";
pub const ERRORS_DESCRIPTION: &str =
    "Vector's errors in the last minute: component errors and requests to the log \
     store that failed or were refused (each retry counts).";
pub const DISCARDED_EVENTS_DESCRIPTION: &str = "Events Vector discarded in the last minute.";
pub const CONFIGURATION_DESCRIPTION: &str =
    "The host configuration the server sent for this host's Vector: its \
     version, and whether all of it is in effect (Error: a part was refused \
     or Vector did not take it; the last good configuration keeps running).";
pub const SOURCE_DESCRIPTION: &str =
    "The state of this log source on the host: `ok`; `repeated first line` \
     (files start with the same line, Vector reads one of them); `deletion \
     off` (its configuration does not let the agent delete delivered files); \
     `line too long` (a line over max_line_bytes, which Vector discards: the \
     file stays until an administrator acts); `not applied` (the server's \
     configuration was refused); `error`. The comment names the file or the \
     reason.";

/// The description of `Oldest undelivered`, which names its alert's threshold.
pub fn oldest_undelivered_description() -> String {
    format!(
        "How long the oldest lines of this host's log files have waited for the log store's \
         acknowledgement, in seconds (0: nothing waits). Alert above {OLDEST_ALERT_SECS} s: \
         the host keeps its files while delivery is broken, and this is where it shows."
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

/// The status a value carries; the agent maps it to its collector's.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum SensorStatus {
    Ok,
    Error,
}

/// A source's sensor status: Ok only for `ok`.
pub fn source_status(state: &str) -> SensorStatus {
    if state == "ok" {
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
    /// Since the previous status; `None` for the first one, or after the helper restarted (its
    /// totals started again).
    pub errors: Option<i32>,
    pub discarded: Option<i32>,
    /// `None` until the server sent a configuration.
    pub configuration: Option<(String, SensorStatus)>,
    /// (source, state, detail)
    pub sources: Vec<(String, String, Option<String>)>,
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
            format!("{version} not fully applied: {HELPER_UNIT} did not take it: {reason}"),
            SensorStatus::Error,
        ));
    }
    if let Some(handed_over) = handed_over {
        let read_since = handed_over.at_mono_ns != 0 && status.mono_ns > handed_over.at_mono_ns;
        if read_since && helper.map(|c| c.version.as_str()) != Some(handed_over.version.as_str()) {
            return Some((
                format!(
                    "{} not fully applied: {HELPER_UNIT} has not taken it (see its journal)",
                    handed_over.version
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
                    configuration
                        .problem
                        .as_deref()
                        .unwrap_or("see the helper's log")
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
        let configuration = configuration_reading(status, delivery);
        Readings {
            running: status.vector.running,
            undelivered_bytes: saturated(status.lag.undelivered_bytes),
            oldest_undelivered_secs: saturated(status.lag.oldest_undelivered_secs),
            errors: delta(
                status.vector.errors_total,
                previous.map(|p| p.vector.errors_total),
            ),
            discarded: delta(
                status.vector.discarded_events_total,
                previous.map(|p| p.vector.discarded_events_total),
            ),
            configuration,
            sources: status
                .sources
                .iter()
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
    use crate::status::{ConfigurationStatus, LagStatus, SourceState, SourceStatus, VectorStatus};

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

    #[test]
    fn the_sensor_table_is_the_agents_contract() {
        // Paths and the alert are what the server and the alert templates key on: an agent on
        // another platform posts exactly these (rule 10).
        assert_eq!(path(RUNNING), "Product logs/Vector running");
        assert_eq!(path(UNDELIVERED_BYTES), "Product logs/Undelivered bytes");
        assert_eq!(path(OLDEST_UNDELIVERED), "Product logs/Oldest undelivered");
        assert_eq!(path(ERRORS), "Product logs/Errors");
        assert_eq!(path(DISCARDED_EVENTS), "Product logs/Discarded events");
        assert_eq!(path(CONFIGURATION), "Product logs/Configuration");
        assert_eq!(source_path("app"), "Product logs/Sources/app");
        assert_eq!(
            (UNIT_BYTES, UNIT_SECONDS, UNIT_COUNT),
            (1, 1011, 1100),
            "the server's Unit values"
        );
        assert!(oldest_undelivered_description().contains("Alert above 3600 s"));
        assert_eq!(source_status("ok"), SensorStatus::Ok);
        assert_eq!(source_status("line too long"), SensorStatus::Error);
        assert_eq!(Wanted::Nothing.version(), NOTHING);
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
