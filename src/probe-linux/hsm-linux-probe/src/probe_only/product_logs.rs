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

use std::collections::HashMap;
use std::path::{Path, PathBuf};
use std::time::Duration;

use hsm_collector::{
    instant_hourly_schedule_anchor, AlertCombination, AlertDestination, AlertIcon, AlertKind,
    AlertOperation, AlertProperty, AlertRepeat, AlertTarget, BoolSensor, Collector, IntSensor,
    SensorOptions, SensorStatus, StringSensor,
};
use hsm_linux_probe_io::clock::monotonic_ns;
use hsm_linux_probe_logs::sensors::{
    self, oldest_undelivered_description, path, source_path, Readings, CONFIGURATION,
    CONFIGURATION_DESCRIPTION, DISCARDED_EVENTS, DISCARDED_EVENTS_DESCRIPTION, ERRORS,
    ERRORS_DESCRIPTION, MAX_SOURCES, OLDEST_ALERT_TEMPLATE, OLDEST_UNDELIVERED, PERIOD, RUNNING,
    RUNNING_DESCRIPTION, RUNNING_TTL, SOURCES, SOURCE_DESCRIPTION, STALE, UNDELIVERED_BYTES,
    UNDELIVERED_BYTES_DESCRIPTION, UNIT_BYTES, UNIT_COUNT, UNIT_SECONDS,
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
        delivery,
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
    /// What the probe hands the helper (`log_configuration`), shown in `Configuration`.
    delivery: Option<SharedDelivery>,
    previous: Option<Status>,
    sensors: Sensors<'c>,
    failures: FailureLog,
    cap_logged: bool,
}

const WHAT: &str = "product logs";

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
        for (slot, name, value, unit, description) in [
            (
                &mut self.sensors.undelivered,
                UNDELIVERED_BYTES,
                Some(readings.undelivered_bytes),
                UNIT_BYTES,
                UNDELIVERED_BYTES_DESCRIPTION,
            ),
            (
                &mut self.sensors.errors,
                ERRORS,
                readings.errors,
                UNIT_COUNT,
                ERRORS_DESCRIPTION,
            ),
            (
                &mut self.sensors.discarded,
                DISCARDED_EVENTS,
                readings.discarded,
                UNIT_COUNT,
                DISCARDED_EVENTS_DESCRIPTION,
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
                Err(error) => problems.push(format!("{OLDEST_UNDELIVERED}: {error}")),
            }
        }
        if let Some(sensor) = &self.sensors.oldest {
            if let Err(error) = sensor.add(readings.oldest_undelivered_secs) {
                problems.push(format!("{OLDEST_UNDELIVERED}: {error}"));
            }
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
                if let Err(error) = sensor.add_with(text, collector_status(*status), None) {
                    problems.push(format!("{CONFIGURATION}: {error}"));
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
                    .with_description(SOURCE_DESCRIPTION);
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
    }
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
        match self.read(monotonic_ns()) {
            Ok(status) => {
                let delivery = self
                    .delivery
                    .as_ref()
                    .map(|shared| shared.lock().unwrap_or_else(|p| p.into_inner()).clone());
                let readings = Readings::of(&status, self.previous.as_ref(), delivery.as_ref());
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
    fn a_stale_or_missing_status_is_not_read() {
        let dir = std::env::temp_dir().join(format!("hsm-product-logs-{}", std::process::id()));
        std::fs::create_dir_all(&dir).unwrap();
        let file = dir.join("status.json");
        let collector = crate::probe_only::docker::tests::test_collector();
        let source = ProductLogs {
            collector: &collector,
            status_path: file.clone(),
            delivery: None,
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
