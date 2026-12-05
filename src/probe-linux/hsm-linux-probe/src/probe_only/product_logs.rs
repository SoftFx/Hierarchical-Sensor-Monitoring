//! Product logs (#2040): the sensors of the Vector that ships this host's logs.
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
//! # Two processes
//!
//! Vector runs under its own unit (`hsm-vector.service`) as the system user `hsm-vector`, with
//! only `CAP_DAC_READ_SEARCH` and a `TemporaryFileSystem=/:ro` view that binds the policy's read
//! roots read-only; everything that needs root — writing its configuration, starting and
//! restarting it, reading `/proc` and deleting delivered files — is done by the root helper
//! `hsm-linux-probe-logs` (`hsm-linux-probe-logs.service`). The helper replaces its status file every 30 s; this source
//! reads it every minute and posts it. A status that is missing, unreadable or older than three
//! helper passes is one WARN per outage and nothing is posted, so `Vector running` turns to
//! Timeout.
//!
//! "Undelivered" counts complete lines Vector has not read yet: its read position of a file moves
//! only when the log store answered 2xx (ADR-0026 point 7), so a store that refuses or is
//! unreachable shows here first. Errors are Vector's component errors and failed or refused
//! requests (each retry counts), per minute.

use std::collections::HashMap;
use std::path::{Path, PathBuf};
use std::time::Duration;

use hsm_collector::{
    instant_hourly_schedule_anchor, AlertCombination, AlertDestination, AlertIcon, AlertKind,
    AlertOperation, AlertProperty, AlertRepeat, AlertTarget, BoolSensor, Collector, IntSensor,
    SensorOptions, SensorStatus, StringSensor,
};
use hsm_linux_probe_io::clock::monotonic_ns;
use hsm_linux_probe_logs::status::Status;

use super::{FailureLog, Source};
use crate::config::ProductLogsConfig;
use crate::logging::{Level, Logger};

pub const ROOT: &str = "Product logs";
/// The helper's status (`hsm_linux_probe_logs::status`).
pub const STATUS: &str = hsm_linux_probe_logs::status::DEFAULT_PATH;
pub const HELPER_UNIT: &str = "hsm-linux-probe-logs.service";

const PERIOD: Duration = Duration::from_secs(60);
/// The helper writes every 30 s: three passes missed is an outage.
const STALE: Duration = Duration::from_secs(90);
const RUNNING_TTL: Duration = Duration::from_secs(5 * 60);
/// The default alert of `Oldest undelivered` (approved design: more than 1 h).
pub const OLDEST_ALERT_SECS: i32 = 3600;
/// At most this many per-source sensors (the server has no sensor delete).
const MAX_SOURCES: usize = 100;

const UNIT_BYTES: i32 = 1;
const UNIT_SECONDS: i32 = 1011;
const UNIT_COUNT: i32 = 1100;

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

impl Readings {
    pub fn of(status: &Status, previous: Option<&Status>) -> Readings {
        let configuration = status.configuration.as_ref().map(|configuration| {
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
        });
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

/// Register the source when `productLogs.enabled`. Every sensor registers at its first value.
pub fn register<'c>(
    collector: &'c Collector,
    config: &ProductLogsConfig,
    status: &Path,
    logger: &Logger,
) -> Option<Box<dyn Source + 'c>> {
    if !config.enabled {
        logger.log(
            Level::Debug,
            "product logs: off (productLogs.enabled = false)",
        );
        return None;
    }
    logger.info(format!(
        "product logs: from {} ({HELPER_UNIT}) every {} s under {ROOT}/",
        status.display(),
        PERIOD.as_secs()
    ));
    Some(Box::new(ProductLogs {
        collector,
        status_path: status.to_path_buf(),
        previous: None,
        sensors: Sensors::default(),
        failures: FailureLog::default(),
        cap_logged: false,
    }))
}

#[derive(Default)]
struct Sensors<'c> {
    running: Option<BoolSensor<'c>>,
    undelivered: Option<IntSensor<'c>>,
    oldest: Option<IntSensor<'c>>,
    errors: Option<IntSensor<'c>>,
    discarded: Option<IntSensor<'c>>,
    configuration: Option<StringSensor<'c>>,
    sources: HashMap<String, StringSensor<'c>>,
}

struct ProductLogs<'c> {
    collector: &'c Collector,
    status_path: PathBuf,
    previous: Option<Status>,
    sensors: Sensors<'c>,
    failures: FailureLog,
    cap_logged: bool,
}

const WHAT: &str = "product logs";

fn path(name: &str) -> String {
    format!("{ROOT}/{name}")
}

impl ProductLogs<'_> {
    fn read(&self, now_ns: u64) -> Result<Status, String> {
        let text = std::fs::read_to_string(&self.status_path).map_err(|error| {
            format!(
                "cannot read {} ({HELPER_UNIT}): {error}",
                self.status_path.display()
            )
        })?;
        let status = Status::parse(&text)?;
        let age = Duration::from_nanos(now_ns.saturating_sub(status.mono_ns));
        if age > STALE {
            return Err(format!(
                "{} is {} s old: {HELPER_UNIT} is not running",
                self.status_path.display(),
                age.as_secs()
            ));
        }
        Ok(status)
    }

    fn post(&mut self, readings: &Readings, logger: &Logger) {
        let collector = self.collector;
        let mut problems = Vec::new();
        if self.sensors.running.is_none() {
            let options = SensorOptions::default()
                .with_ttl(RUNNING_TTL)
                .with_aggregate_data(true)
                .with_description(
                    "The Vector that ships this host's logs (`hsm-vector.service`) runs and serves \
                     its metrics. Posted every minute by the root helper's status; a missing \
                     value turns the sensor to Timeout.",
                );
            match collector.bool_sensor(&path("Vector running"), &options) {
                Ok(sensor) => self.sensors.running = Some(sensor),
                Err(error) => problems.push(format!("Vector running: {error}")),
            }
        }
        if let Some(sensor) = &self.sensors.running {
            if let Err(error) = sensor.add(readings.running) {
                problems.push(format!("Vector running: {error}"));
            }
        }
        for (slot, name, value, unit, description) in [
            (
                &mut self.sensors.undelivered,
                "Undelivered bytes",
                Some(readings.undelivered_bytes),
                UNIT_BYTES,
                "Bytes of complete lines in the log files Vector follows that the log store has \
                 not acknowledged yet (Vector's read position moves only on the store's 2xx).",
            ),
            (
                &mut self.sensors.errors,
                "Errors",
                readings.errors,
                UNIT_COUNT,
                "Vector's errors in the last minute: component errors and requests to the log \
                 store that failed or were refused (each retry counts).",
            ),
            (
                &mut self.sensors.discarded,
                "Discarded events",
                readings.discarded,
                UNIT_COUNT,
                "Events Vector discarded in the last minute.",
            ),
        ] {
            let Some(value) = value else { continue };
            if slot.is_none() {
                let options = SensorOptions::default()
                    .with_unit(unit)
                    .with_description(description);
                match collector.int_sensor(&path(name), &options) {
                    Ok(sensor) => *slot = Some(sensor),
                    Err(error) => {
                        problems.push(format!("{name}: {error}"));
                        continue;
                    }
                }
            }
            if let Some(sensor) = slot {
                if let Err(error) = sensor.add(value) {
                    problems.push(format!("{name}: {error}"));
                }
            }
        }
        if self.sensors.oldest.is_none() {
            match register_oldest(collector) {
                Ok(sensor) => self.sensors.oldest = Some(sensor),
                Err(error) => problems.push(format!("Oldest undelivered: {error}")),
            }
        }
        if let Some(sensor) = &self.sensors.oldest {
            if let Err(error) = sensor.add(readings.oldest_undelivered_secs) {
                problems.push(format!("Oldest undelivered: {error}"));
            }
        }
        if let Some((text, status)) = &readings.configuration {
            if self.sensors.configuration.is_none() {
                let options = SensorOptions::default()
                    .with_aggregate_data(true)
                    .with_description(
                        "The host configuration the server sent for this host's Vector: its \
                         version, and whether all of it is in effect (Error: a part was refused \
                         or Vector did not take it; the last good configuration keeps running).",
                    );
                match collector.string_sensor(&path("Configuration"), &options) {
                    Ok(sensor) => self.sensors.configuration = Some(sensor),
                    Err(error) => problems.push(format!("Configuration: {error}")),
                }
            }
            if let Some(sensor) = &self.sensors.configuration {
                if let Err(error) = sensor.add_with(text, *status, None) {
                    problems.push(format!("Configuration: {error}"));
                }
            }
        }
        for (id, state, detail) in &readings.sources {
            if !self.sensors.sources.contains_key(id) {
                if self.sensors.sources.len() >= MAX_SOURCES {
                    if !self.cap_logged {
                        logger.warn(format!(
                            "{WHAT}: {MAX_SOURCES} sources have a sensor, the cap; new ones get none"
                        ));
                        self.cap_logged = true;
                    }
                    continue;
                }
                let options = SensorOptions::default()
                    .with_aggregate_data(true)
                    .with_description(
                        "The state of this log source on the host: `ok`; `repeated first line` \
                         (files start with the same line, Vector reads one of them); `deletion \
                         off` (its configuration does not let the agent delete delivered files); \
                         `line too long` (a line over max_line_bytes, which Vector discards: the \
                         file stays until an administrator acts); `not applied` (the server's \
                         configuration was refused); `error`. The comment names the file or the \
                         reason.",
                    );
                match collector.string_sensor(&path(&format!("Sources/{id}")), &options) {
                    Ok(sensor) => {
                        self.sensors.sources.insert(id.clone(), sensor);
                    }
                    Err(error) => {
                        problems.push(format!("Sources/{id}: {error}"));
                        continue;
                    }
                }
            }
            if let Some(sensor) = self.sensors.sources.get(id) {
                let status = if state == "ok" {
                    SensorStatus::Ok
                } else {
                    SensorStatus::Error
                };
                if let Err(error) = sensor.add_with(state, status, detail.as_deref()) {
                    problems.push(format!("Sources/{id}: {error}"));
                }
            }
        }
        if problems.is_empty() {
            self.failures.succeeded(logger, WHAT);
        } else {
            self.failures.failed(logger, WHAT, &problems.join("; "));
        }
    }
}

fn register_oldest(collector: &Collector) -> hsm_collector::Result<IntSensor<'_>> {
    let options = SensorOptions::default()
        .with_unit(UNIT_SECONDS)
        .with_description(format!(
            "How long the oldest lines of this host's log files have waited for the log store's \
             acknowledgement, in seconds (0: nothing waits). Alert above {OLDEST_ALERT_SECS} s: \
             the host keeps its files while delivery is broken, and this is where it shows."
        ));
    let sensor = collector.int_sensor(&path("Oldest undelivered"), &options)?;
    let alert = collector
        .alert(AlertKind::Instant)?
        .condition(
            AlertCombination::And,
            AlertProperty::Value,
            AlertOperation::GreaterThan,
            AlertTarget::Const(OLDEST_ALERT_SECS.to_string()),
        )?
        .scheduled_notification(
            "[$product]$path: log lines waiting $value s for the log store",
            instant_hourly_schedule_anchor(),
            AlertRepeat::Hourly,
            true,
            AlertDestination::FromParent,
        )?
        .icon(AlertIcon::Warning)?
        .build();
    sensor.attach_alert(&alert)?;
    Ok(sensor)
}

impl Source for ProductLogs<'_> {
    fn name(&self) -> &'static str {
        "product logs"
    }

    fn period(&self) -> Duration {
        PERIOD
    }

    fn sample(&mut self, logger: &Logger) {
        match self.read(monotonic_ns()) {
            Ok(status) => {
                let readings = Readings::of(&status, self.previous.as_ref());
                self.post(&readings, logger);
                self.previous = Some(status);
            }
            Err(error) => {
                // Totals after an outage are measured from the next good status.
                self.previous = None;
                self.failures.failed(logger, WHAT, &error);
            }
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use hsm_linux_probe_logs::status::{
        ConfigurationStatus, LagStatus, SourceState, SourceStatus, VectorStatus,
    };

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
    fn readings_follow_the_status() {
        let first = Readings::of(&status(10, true), None);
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
        let second = Readings::of(&status(15, false), Some(&status(10, true)));
        assert_eq!((second.errors, second.discarded), (Some(5), Some(0)));
        let (text, sensor_status) = second.configuration.unwrap();
        assert!(
            text.contains("not fully applied: app.json refused"),
            "{text}"
        );
        assert_eq!(sensor_status, SensorStatus::Error);
        // The helper restarted: its totals started again, nothing is posted for that minute.
        assert_eq!(
            Readings::of(&status(3, true), Some(&status(10, true))).errors,
            None
        );
        // More than an Int sensor carries: the widest value, not a wrapped one.
        let mut huge = status(10, true);
        huge.lag.undelivered_bytes = 5 << 30;
        assert_eq!(Readings::of(&huge, None).undelivered_bytes, i32::MAX);
    }

    #[test]
    fn a_stale_or_missing_status_is_not_read() {
        let dir = std::env::temp_dir().join(format!("hsm-product-logs-{}", std::process::id()));
        std::fs::create_dir_all(&dir).unwrap();
        let file = dir.join("status.json");
        let collector = crate::probe_only::docker::tests::test_collector();
        let source = ProductLogs {
            collector: &collector,
            status_path: file.clone(),
            previous: None,
            sensors: Sensors::default(),
            failures: FailureLog::default(),
            cap_logged: false,
        };
        assert!(source.read(1_000).is_err(), "missing");
        let mut written = status(1, true);
        written.mono_ns = 1_000_000_000;
        std::fs::write(&file, written.render()).unwrap();
        assert!(source.read(2_000_000_000).is_ok());
        assert!(
            source
                .read(1_000_000_000 + STALE.as_nanos() as u64 + 1)
                .is_err(),
            "stale"
        );
        std::fs::write(&file, "{").unwrap();
        assert!(source.read(2_000_000_000).is_err(), "broken");
        std::fs::remove_dir_all(&dir).unwrap();
    }
}
