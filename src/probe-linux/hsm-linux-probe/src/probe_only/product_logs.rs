//! Product logs (#2040): the sensors of the Vector that ships this host's logs.
//!
//! The sensor table and what a status means for it are the crate's
//! (`hsm_linux_probe_logs::sensors`), shared with any agent that runs the bundled Vector (rule 10);
//! this source reads the status and posts the readings through the collector.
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
//! # The host's name
//!
//! By default the probe names no computer (its sensors sit directly under the module), so the
//! server cannot tell which host ships the logs. [`HOST`] tells it (#2118): this probe's own
//! sensor, not the crate's, since the Windows agent has its computer name in every path. It does
//! not need the status and is posted every pass, before it: the host is named while the helper is
//! away, and a server that lost the value has it again a minute later.

use std::collections::HashMap;
use std::path::{Path, PathBuf};
use std::time::Duration;

use hsm_collector::{
    instant_hourly_schedule_anchor, AlertCombination, AlertDestination, AlertIcon, AlertKind,
    AlertOperation, AlertProperty, AlertRepeat, AlertTarget, BoolSensor, Collector, IntSensor,
    SensorOptions, SensorStatus, StringSensor,
};
use hsm_linux_probe_io::clock::monotonic_ns;
use hsm_linux_probe_logs::host_config::this_host_names;
use hsm_linux_probe_logs::sensors::{
    self, oldest_undelivered_description, path, source_path, Readings, CONFIGURATION,
    CONFIGURATION_DESCRIPTION, DISCARDED_EVENTS, DISCARDED_EVENTS_DESCRIPTION, ERRORS,
    ERRORS_DESCRIPTION, NOT_READ, NOT_READ_ALERT_TARGET, NOT_READ_ALERT_TEMPLATE,
    NOT_READ_DESCRIPTION, OLDEST_ALERT_TEMPLATE, OLDEST_UNDELIVERED, PERIOD, RUNNING,
    RUNNING_DESCRIPTION, RUNNING_TTL, SOURCES, STALE, UNDELIVERED_BYTES,
    UNDELIVERED_BYTES_DESCRIPTION, UNDELIVERED_DELETED_ALERT_TARGET,
    UNDELIVERED_DELETED_ALERT_TEMPLATE, UNDELIVERED_FILES_DELETED,
    UNDELIVERED_FILES_DELETED_DESCRIPTION, UNIT_BYTES, UNIT_COUNT, UNIT_SECONDS,
};
use hsm_linux_probe_logs::status::Status;

use super::log_configuration::SharedDelivery;
use super::{FailureLog, Source};
use crate::config::ProductLogsConfig;
use crate::logging::{Level, Logger};

pub use hsm_linux_probe_logs::sensors::{OLDEST_ALERT_SECS, ROOT};
/// The helper's status (`hsm_linux_probe_logs::status`).
pub const STATUS: &str = hsm_linux_probe_logs::status::DEFAULT_PATH;
pub use hsm_linux_probe_logs::service::HELPER_UNIT;

/// The sensor with this host's name, beside `Configuration` (the server's
/// `HostLogConfigurationService.ReportHost`).
pub const HOST: &str = "Host";
const HOST_DESCRIPTION: &str =
    "The name of this host, as its log lines carry it in `host`: the server shows it as the host \
     that ships the product's logs. Posted every minute; no value when the name cannot be read.";

/// The collector's status of a reading's.
fn collector_status(status: sensors::SensorStatus) -> SensorStatus {
    match status {
        sensors::SensorStatus::Ok => SensorStatus::Ok,
        sensors::SensorStatus::Error => SensorStatus::Error,
    }
}

/// Register the source when `productLogs.enabled`. Every sensor registers at its first value.
pub fn register<'c>(
    collector: &'c Collector,
    config: &ProductLogsConfig,
    status: &Path,
    delivery: Option<SharedDelivery>,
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
        host_names: this_host_names,
        delivery,
        baselines: Baselines::default(),
        sensors: Sensors::default(),
        failures: FailureLog::default(),
        host_failures: FailureLog::default(),
        left_out: None,
    }))
}

/// The statuses the counters are measured from (rule 8: no increment is lost to a failed post),
/// as the Windows agent's `PostBaselines`. `Errors`, `Discarded events` and `Undelivered files
/// deleted` are the change of a total since a previous status: each is measured from the last
/// status posted, except a counter whose post failed, which stays measured from its older status,
/// so its next post covers the failed interval too. Per counter, because the collector posts
/// sensor by sensor.
#[derive(Default)]
struct Baselines {
    last: Option<Status>,
    /// Counter -> the older status a counter whose post failed is still measured from.
    held: HashMap<&'static str, Status>,
}

impl Baselines {
    /// The readings of `status` to post now (`Readings::of`, the held counters from their status).
    fn readings(&self, status: &Status, delivery: Option<&sensors::Delivery>) -> Readings {
        let mut readings = Readings::of(status, self.last.as_ref(), delivery);
        if let Some(older) = self.held.get(ERRORS) {
            readings.errors = Readings::of(status, Some(older), delivery).errors;
        }
        if let Some(older) = self.held.get(DISCARDED_EVENTS) {
            readings.discarded = Readings::of(status, Some(older), delivery).discarded;
        }
        if let Some(older) = self.held.get(UNDELIVERED_FILES_DELETED) {
            readings.undelivered_deleted =
                Readings::of(status, Some(older), delivery).undelivered_deleted;
        }
        readings
    }

    /// After a post of `readings`, measured from `status`; `failed`: the sensors not posted. A
    /// counter not delivered stays where it was; everything else moves on to `status`.
    fn posted(&mut self, status: Status, readings: &Readings, failed: &[&'static str]) {
        let mut held = HashMap::new();
        for (name, value) in [
            (ERRORS, readings.errors),
            (DISCARDED_EVENTS, readings.discarded),
            (
                UNDELIVERED_FILES_DELETED,
                readings.undelivered_deleted.as_ref().map(|c| c.value),
            ),
        ] {
            if value.is_none() || !failed.contains(&name) {
                continue;
            }
            if let Some(older) = self.held.remove(name).or_else(|| self.last.clone()) {
                held.insert(name, older);
            }
        }
        self.held = held;
        self.last = Some(status);
    }

    /// Totals after an outage are measured from the next good status.
    fn reset(&mut self) {
        self.last = None;
        self.held.clear();
    }
}

#[derive(Default)]
struct Sensors<'c> {
    host: Option<StringSensor<'c>>,
    running: Option<BoolSensor<'c>>,
    undelivered: Option<IntSensor<'c>>,
    oldest: Option<IntSensor<'c>>,
    errors: Option<IntSensor<'c>>,
    discarded: Option<IntSensor<'c>>,
    undelivered_deleted: Option<IntSensor<'c>>,
    not_read: Option<IntSensor<'c>>,
    configuration: Option<StringSensor<'c>>,
    sources: HashMap<String, StringSensor<'c>>,
}

struct ProductLogs<'c> {
    collector: &'c Collector,
    status_path: PathBuf,
    /// This host's names, the full one first; injectable for tests.
    host_names: fn() -> Vec<String>,
    /// What the probe hands the helper (`log_configuration`), shown in `Configuration`.
    delivery: Option<SharedDelivery>,
    baselines: Baselines,
    sensors: Sensors<'c>,
    failures: FailureLog,
    host_failures: FailureLog,
    /// What the log last said of the sources without a sensor ([`sensors::left_out_line`]).
    left_out: Option<String>,
}

const WHAT: &str = "product logs";

impl ProductLogs<'_> {
    /// Posts [`HOST`]: the full host name, the one Vector's `get_hostname()` gives.
    fn post_host(&mut self) -> Result<(), String> {
        let name = (self.host_names)()
            .into_iter()
            .next()
            .ok_or("the host name is empty or cannot be read")?;
        if self.sensors.host.is_none() {
            let options = SensorOptions::default()
                .with_aggregate_data(true)
                .with_description(HOST_DESCRIPTION);
            let sensor = self.collector.string_sensor(&path(HOST), &options);
            self.sensors.host = Some(sensor.map_err(|error| error.to_string())?);
        }
        if let Some(sensor) = &self.sensors.host {
            sensor
                .add_with(&name, SensorStatus::Ok, None)
                .map_err(|error| error.to_string())?;
        }
        Ok(())
    }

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

    /// Posts `readings`; returns the numeric sensors (`Undelivered bytes`, `Errors`, `Discarded
    /// events`, `Undelivered files deleted`) that were not posted, what [`Baselines::posted`]
    /// needs.
    fn post(&mut self, readings: &Readings, logger: &Logger) -> Vec<&'static str> {
        let collector = self.collector;
        let mut problems = Vec::new();
        let mut failed = Vec::new();
        if self.sensors.running.is_none() {
            let options = SensorOptions::default()
                .with_ttl(RUNNING_TTL)
                .with_aggregate_data(true)
                .with_description(RUNNING_DESCRIPTION);
            match collector.bool_sensor(&path(RUNNING), &options) {
                Ok(sensor) => self.sensors.running = Some(sensor),
                Err(error) => problems.push(format!("{RUNNING}: {error}")),
            }
        }
        if let Some(sensor) = &self.sensors.running {
            if let Err(error) = sensor.add(readings.running) {
                problems.push(format!("{RUNNING}: {error}"));
            }
        }
        // A survey that could not see every file: both lag sensors are Error with why.
        let lag_comment = readings.lag_incomplete.as_deref();
        let lag_status = match lag_comment {
            Some(_) => SensorStatus::Error,
            None => SensorStatus::Ok,
        };
        for (slot, name, value, unit, description, lag) in [
            (
                &mut self.sensors.undelivered,
                UNDELIVERED_BYTES,
                Some(readings.undelivered_bytes),
                UNIT_BYTES,
                UNDELIVERED_BYTES_DESCRIPTION,
                true,
            ),
            (
                &mut self.sensors.errors,
                ERRORS,
                readings.errors,
                UNIT_COUNT,
                ERRORS_DESCRIPTION,
                false,
            ),
            (
                &mut self.sensors.discarded,
                DISCARDED_EVENTS,
                readings.discarded,
                UNIT_COUNT,
                DISCARDED_EVENTS_DESCRIPTION,
                false,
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
                        failed.push(name);
                        continue;
                    }
                }
            }
            if let Some(sensor) = slot {
                let added = if lag {
                    sensor.add_with(value, lag_status, lag_comment)
                } else {
                    sensor.add(value)
                };
                if let Err(error) = added {
                    problems.push(format!("{name}: {error}"));
                    failed.push(name);
                }
            }
        }
        if let Some(counted) = &readings.undelivered_deleted {
            let name = UNDELIVERED_FILES_DELETED;
            if self.sensors.undelivered_deleted.is_none() {
                match register_undelivered_deleted(collector) {
                    Ok(sensor) => self.sensors.undelivered_deleted = Some(sensor),
                    Err(error) => {
                        problems.push(format!("{name}: {error}"));
                        failed.push(name);
                    }
                }
            }
            if let Some(sensor) = &self.sensors.undelivered_deleted {
                if let Err(error) = sensor.add_with(
                    counted.value,
                    collector_status(counted.status),
                    counted.comment.as_deref(),
                ) {
                    problems.push(format!("{name}: {error}"));
                    failed.push(name);
                }
            }
        }
        // What Vector does not read (#2101): a state, Ok, named in the comment; the alert tells.
        if self.sensors.not_read.is_none() {
            match register_not_read(collector) {
                Ok(sensor) => self.sensors.not_read = Some(sensor),
                Err(error) => problems.push(format!("{NOT_READ}: {error}")),
            }
        }
        if let Some(sensor) = &self.sensors.not_read {
            let counted = &readings.not_read;
            if let Err(error) = sensor.add_with(
                counted.value,
                collector_status(counted.status),
                counted.comment.as_deref(),
            ) {
                problems.push(format!("{NOT_READ}: {error}"));
            }
        }
        if self.sensors.oldest.is_none() {
            match register_oldest(collector) {
                Ok(sensor) => self.sensors.oldest = Some(sensor),
                Err(error) => problems.push(format!("{OLDEST_UNDELIVERED}: {error}")),
            }
        }
        if let Some(sensor) = &self.sensors.oldest {
            if let Err(error) =
                sensor.add_with(readings.oldest_undelivered_secs, lag_status, lag_comment)
            {
                problems.push(format!("{OLDEST_UNDELIVERED}: {error}"));
            }
        }
        let (posted_sources, left_out) = sensors::within_budget(&readings.sources);
        let left_out = sensors::left_out_line(left_out);
        if left_out != self.left_out {
            match &left_out {
                Some(line) => logger.warn(format!("{WHAT}: {line}")),
                None => logger.info(format!("{WHAT}: every log source has a state sensor again")),
            }
            self.left_out.clone_from(&left_out);
        }
        if let Some((text, status)) = &readings.configuration {
            if self.sensors.configuration.is_none() {
                let options = SensorOptions::default()
                    .with_aggregate_data(true)
                    .with_description(CONFIGURATION_DESCRIPTION);
                match collector.string_sensor(&path(CONFIGURATION), &options) {
                    Ok(sensor) => self.sensors.configuration = Some(sensor),
                    Err(error) => problems.push(format!("{CONFIGURATION}: {error}")),
                }
            }
            if let Some(sensor) = &self.sensors.configuration {
                // The comment: the `local` folder's line (#2118 part 8), then the sources without
                // a sensor. The server reads the first by how the comment starts.
                let comment: Vec<&str> = [&readings.configuration_comment, &left_out]
                    .into_iter()
                    .flatten()
                    .map(String::as_str)
                    .collect();
                let comment = (!comment.is_empty()).then(|| comment.join(" "));
                if let Err(error) =
                    sensor.add_with(text, collector_status(*status), comment.as_deref())
                {
                    problems.push(format!("{CONFIGURATION}: {error}"));
                }
            }
        }
        // A source that is gone, or left out now, gives its place up.
        self.sensors
            .sources
            .retain(|id, _| posted_sources.iter().any(|(posted, _, _)| posted == id));
        for (id, state, detail) in posted_sources {
            if !self.sensors.sources.contains_key(id) {
                let options = SensorOptions::default()
                    .with_aggregate_data(true)
                    .with_description(sensors::source_description(&sensors::LINUX));
                match collector.string_sensor(&source_path(id), &options) {
                    Ok(sensor) => {
                        self.sensors.sources.insert(id.clone(), sensor);
                    }
                    Err(error) => {
                        problems.push(format!("{SOURCES}/{id}: {error}"));
                        continue;
                    }
                }
            }
            if let Some(sensor) = self.sensors.sources.get(id) {
                let status = collector_status(sensors::source_status(state));
                if let Err(error) = sensor.add_with(state, status, detail.as_deref()) {
                    problems.push(format!("{SOURCES}/{id}: {error}"));
                }
            }
        }
        if problems.is_empty() {
            self.failures.succeeded(logger, WHAT);
        } else {
            self.failures.failed(logger, WHAT, &problems.join("; "));
        }
        failed
    }
}

/// `Undelivered files deleted`, with its alert: any file deleted undelivered notifies, hourly.
fn register_undelivered_deleted(collector: &Collector) -> hsm_collector::Result<IntSensor<'_>> {
    let options = SensorOptions::default()
        .with_unit(UNIT_COUNT)
        .with_description(UNDELIVERED_FILES_DELETED_DESCRIPTION);
    let sensor = collector.int_sensor(&path(UNDELIVERED_FILES_DELETED), &options)?;
    let alert = collector
        .alert(AlertKind::Instant)?
        .condition(
            AlertCombination::And,
            AlertProperty::Value,
            AlertOperation::GreaterThan,
            AlertTarget::Const(UNDELIVERED_DELETED_ALERT_TARGET.to_string()),
        )?
        .scheduled_notification(
            UNDELIVERED_DELETED_ALERT_TEMPLATE,
            instant_hourly_schedule_anchor(),
            AlertRepeat::Hourly,
            true,
            AlertDestination::FromParent,
        )?
        .icon(AlertIcon::Error)?
        .build();
    sensor.attach_alert(&alert)?;
    Ok(sensor)
}

/// `Not read`, with its alert: anything Vector does not read notifies, hourly, as a warning.
fn register_not_read(collector: &Collector) -> hsm_collector::Result<IntSensor<'_>> {
    let options = SensorOptions::default()
        .with_unit(UNIT_COUNT)
        .with_description(NOT_READ_DESCRIPTION);
    let sensor = collector.int_sensor(&path(NOT_READ), &options)?;
    let alert = collector
        .alert(AlertKind::Instant)?
        .condition(
            AlertCombination::And,
            AlertProperty::Value,
            AlertOperation::GreaterThan,
            AlertTarget::Const(NOT_READ_ALERT_TARGET.to_string()),
        )?
        .scheduled_notification(
            NOT_READ_ALERT_TEMPLATE,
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

fn register_oldest(collector: &Collector) -> hsm_collector::Result<IntSensor<'_>> {
    let options = SensorOptions::default()
        .with_unit(UNIT_SECONDS)
        .with_description(oldest_undelivered_description());
    let sensor = collector.int_sensor(&path(OLDEST_UNDELIVERED), &options)?;
    let alert = collector
        .alert(AlertKind::Instant)?
        .condition(
            AlertCombination::And,
            AlertProperty::Value,
            AlertOperation::GreaterThan,
            AlertTarget::Const(OLDEST_ALERT_SECS.to_string()),
        )?
        .scheduled_notification(
            OLDEST_ALERT_TEMPLATE,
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
        let what = path(HOST);
        match self.post_host() {
            Ok(()) => self.host_failures.succeeded(logger, &what),
            Err(error) => self.host_failures.failed(logger, &what, &error),
        }
        match self.read(monotonic_ns()) {
            Ok(status) => {
                let delivery = self
                    .delivery
                    .as_ref()
                    .map(|shared| shared.lock().unwrap_or_else(|p| p.into_inner()).clone());
                let readings = self.baselines.readings(&status, delivery.as_ref());
                let failed = self.post(&readings, logger);
                // Only what was delivered moves on (rule 8).
                self.baselines.posted(status, &readings, &failed);
            }
            Err(error) => {
                // Totals after an outage are measured from the next good status.
                self.baselines.reset();
                self.failures.failed(logger, WHAT, &error);
            }
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use hsm_linux_probe_logs::host_config::linux_host_names;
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

    fn source<'c>(
        collector: &'c Collector,
        status_path: &Path,
        host_names: fn() -> Vec<String>,
    ) -> ProductLogs<'c> {
        ProductLogs {
            collector,
            status_path: status_path.to_path_buf(),
            host_names,
            delivery: None,
            baselines: Baselines::default(),
            sensors: Sensors::default(),
            failures: FailureLog::default(),
            host_failures: FailureLog::default(),
            left_out: None,
        }
    }

    /// The values of `Product logs/Host` after two passes without the helper's status.
    fn posted_hosts(host_names: fn() -> Vec<String>) -> Vec<String> {
        let collector = crate::probe_only::docker::tests::test_collector();
        let logger = Logger::new(Level::Error, None);
        let status = Path::new("/nonexistent/status.json");
        let mut source = source(&collector, status, host_names);
        collector.start().unwrap();
        source.sample(&logger);
        source.sample(&logger);
        collector.stop().unwrap();
        let is_host = |json: &serde_json::Value| json["Path"] == ".probe/Product logs/Host";
        let registered = collector
            .registrations()
            .iter()
            .filter(|json| is_host(&serde_json::from_str(json).unwrap()))
            .count();
        let posted: Vec<String> = collector
            .sent_payloads()
            .iter()
            .flat_map(|json| match serde_json::from_str(json).unwrap() {
                serde_json::Value::Array(values) => values,
                value => vec![value],
            })
            .filter(is_host)
            .map(|value| value["Value"].as_str().unwrap().to_string())
            .collect();
        assert_eq!(registered, usize::from(!posted.is_empty()));
        posted
    }

    /// A status with `own` sources of the agent's product (from `first`) and `others` of another.
    fn many_sources(first: usize, own: usize, others: usize) -> Status {
        let mut status = status(1, true);
        status.sources.clear();
        let own = (first..first + own).map(|i| format!("src-{i:03}"));
        let others: Vec<String> = (0..others)
            .map(|i| format!("p0a1b2c3d-src-{i:03}"))
            .collect();
        status.additional_containers.extend(others.iter().cloned());
        for id in own.chain(others) {
            status.sources.insert(
                id,
                SourceStatus {
                    state: Some(SourceState::Ok),
                    detail: None,
                },
            );
        }
        status
    }

    /// Finding 7 of the review of 2bce5dddc..5f0d60b4f: another product's sources used the places
    /// of the 100 up, and a source that was gone kept its place. The own ones displace the
    /// others, a gone one frees its place, and what has no sensor is said in the log and in the
    /// comment of `Configuration`.
    #[test]
    fn the_own_products_sources_get_their_sensors_first_and_a_gone_one_frees_its_place() {
        let collector = crate::probe_only::docker::tests::test_collector();
        let lines = std::sync::Arc::new(std::sync::Mutex::new(Vec::new()));
        let sink = lines.clone();
        let logger = Logger::with_sink(Level::Info, move |line| {
            sink.lock().unwrap().push(line.to_string())
        });
        let mut source = source(&collector, Path::new("/nonexistent/status.json"), Vec::new);
        collector.start().unwrap();
        let mut post = |status: &Status| {
            let failed = source.post(&Readings::of(status, None, None), &logger);
            assert!(failed.is_empty(), "{failed:?}");
            source
                .sensors
                .sources
                .keys()
                .cloned()
                .collect::<Vec<String>>()
        };
        let own = |posted: &[String]| posted.iter().filter(|id| id.starts_with("src-")).count();

        // The other product's alone fill the places; then 60 own ones come and displace 60.
        assert_eq!(post(&many_sources(0, 0, 100)).len(), 100);
        assert!(lines.lock().unwrap().is_empty());
        let posted = post(&many_sources(0, 60, 100));
        assert_eq!((posted.len(), own(&posted)), (100, 60));
        assert_eq!(lines.lock().unwrap().len(), 1, "said once");
        post(&many_sources(0, 60, 100));
        assert_eq!(lines.lock().unwrap().len(), 1, "said once");
        // 60 others own ones instead: the first 60 give their places up.
        let posted = post(&many_sources(60, 60, 100));
        assert_eq!((posted.len(), own(&posted)), (100, 60));
        assert!(posted.contains(&"src-119".to_string()));
        // All have a place again.
        let posted = post(&many_sources(60, 60, 40));
        assert_eq!((posted.len(), own(&posted)), (100, 60));
        collector.stop().unwrap();

        let lines = lines.lock().unwrap();
        assert_eq!(lines.len(), 2, "{lines:?}");
        let said = "60 of this host's log sources have no state sensor (at most 100, the agent's own product first): p0a1b2c3d-src-040, p0a1b2c3d-src-041, p0a1b2c3d-src-042, p0a1b2c3d-src-043, p0a1b2c3d-src-044 and 55 more.";
        assert!(lines[0].contains(said), "{}", lines[0]);
        assert!(lines[1].contains("every log source has a state sensor again"));
        assert!(
            collector
                .sent_payloads()
                .iter()
                .any(|json| json.contains("Product logs/Configuration")
                    && json.contains("60 of this host's log sources have no state sensor")),
            "the server is told"
        );
    }

    /// #2118: the host is named at every pass, also while the helper's status is away, by the name
    /// Vector stamps into `host` (the full one, not its first label).
    #[test]
    fn the_host_name_is_posted_every_pass_without_the_helper() {
        assert_eq!(
            posted_hosts(|| linux_host_names("app-1.example.com")),
            ["app-1.example.com", "app-1.example.com"]
        );
    }

    #[test]
    fn a_host_without_a_name_posts_none() {
        assert!(posted_hosts(|| linux_host_names("")).is_empty());
    }

    #[test]
    fn a_stale_or_missing_status_is_not_read() {
        let dir = std::env::temp_dir().join(format!("hsm-product-logs-{}", std::process::id()));
        std::fs::create_dir_all(&dir).unwrap();
        let file = dir.join("status.json");
        let collector = crate::probe_only::docker::tests::test_collector();
        let source = source(&collector, &file, Vec::new);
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

    /// A post that fails keeps the counter increments of its interval: the next good post carries
    /// them (rule 8); a counter that was posted is not repeated. The Windows agent's
    /// `product_logs_failed_post_keeps_its_counter_increments`.
    #[test]
    fn a_failed_post_keeps_its_counter_increments() {
        let at = |errors: u64, discarded: u64| {
            let mut status = status(errors, true);
            status.vector.discarded_events_total = discarded;
            status
        };
        let mut baselines = Baselines::default();

        let first = at(10, 4);
        let readings = baselines.readings(&first, None);
        assert_eq!(readings.errors, None, "no counter before a previous status");
        baselines.posted(first, &readings, &[]);

        let second = at(15, 5);
        let readings = baselines.readings(&second, None);
        assert_eq!((readings.errors, readings.discarded), (Some(5), Some(1)));
        baselines.posted(second, &readings, &[ERRORS]);

        let third = at(17, 8);
        let readings = baselines.readings(&third, None);
        assert_eq!(
            readings.errors,
            Some(7),
            "the failed interval's 5 errors come with the next post's 2"
        );
        assert_eq!(
            readings.discarded,
            Some(3),
            "a counter that was posted is not repeated"
        );
        baselines.posted(third, &readings, &[]);

        let fourth = at(18, 8);
        let readings = baselines.readings(&fourth, None);
        assert_eq!(
            (readings.errors, readings.discarded),
            (Some(1), Some(0)),
            "back to one interval once delivered"
        );

        baselines.reset();
        let readings = baselines.readings(&fourth, None);
        assert_eq!(
            readings.errors, None,
            "after a reset the totals start again"
        );
    }

    /// `Undelivered files deleted` keeps a failed interval's files too (rule 8), with the last
    /// file in its comment.
    #[test]
    fn a_failed_post_keeps_its_undelivered_deletions() {
        let at = |total: u64, last: &str| {
            let mut status = status(1, true);
            status.undelivered_deleted_total = total;
            status.last_undelivered_deleted = Some(last.into());
            status
        };
        let mut baselines = Baselines::default();
        let first = at(0, "none");
        let readings = baselines.readings(&first, None);
        assert_eq!(readings.undelivered_deleted, None);
        baselines.posted(first, &readings, &[]);

        let second = at(2, "deleted undelivered /var/log/hsm/a.log");
        let readings = baselines.readings(&second, None);
        assert_eq!(readings.undelivered_deleted.as_ref().unwrap().value, 2);
        baselines.posted(second, &readings, &[UNDELIVERED_FILES_DELETED]);

        let third = at(3, "deleted undelivered /var/log/hsm/b.log");
        let counted = baselines
            .readings(&third, None)
            .undelivered_deleted
            .unwrap();
        assert_eq!(
            counted.value, 3,
            "the failed interval's 2 come with this one"
        );
        assert_eq!(counted.status, sensors::SensorStatus::Error);
        assert_eq!(
            counted.comment.as_deref(),
            Some("deleted undelivered /var/log/hsm/b.log")
        );
    }
}
