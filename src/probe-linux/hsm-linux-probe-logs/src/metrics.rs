//! Vector's internal metrics (ADR-0026 point 15), sent by Vector to the helper over a unix socket.
//!
//! The base file routes `internal_metrics` through a filter (only the series below) into a `socket`
//! sink in unix mode, JSON lines (`{"name", "namespace", "tags", "counter"|"gauge": {"value"}}`),
//! connected to `/var/lib/hsm-vector/shared/metrics.sock`. The helper creates that socket and listens on
//! it ([`SocketMetrics`]); only root can create a file in that folder and only root and Vector's
//! group can reach it, and a connection whose peer is not Vector's user is closed unread. Before,
//! Vector served the metrics on a loopback TCP port, which any local user could take first (the
//! second security review: every later change then went unconfirmed and was rolled back); Vector's
//! `prometheus_exporter` has no unix-socket mode.
//!
//! What the helper reads:
//!
//! * `vector_reloaded_total` — a configuration change reloaded (`VectorReloaded`);
//! * `vector_component_errors_total` with `error_code` `config_load`, `reload` or `recovery` — a
//!   reload refused or rolled back;
//! * every `vector_component_errors_total`, `vector_http_client_errors_total` (a request that got
//!   no answer, retried) and `vector_http_client_responses_total` with a 4xx or 5xx `status` (a
//!   request the store refused, retried) — the errors sensor;
//! * every `vector_component_discarded_events_total` but the base file's own filter's
//!   ([`METRIC_FILTER_ID`]) — the discarded events sensor. That filter drops every internal metric
//!   outside [`SENT_SERIES`] (`intentional="true"`), about 165 a scrape: no log line is lost
//!   there. Other intentional drops still count: a route without `reroute_unmatched` drops the
//!   lines no class takes, and those are lost lines; a container source drops on purpose the lines
//!   of a container whose name only starts with one it reads (`claims`), and those count too;
//! * `vector_uptime_seconds` — a Vector that restarted;
//! * every `vector_component_errors_total` of a **source** (`component_kind="source"`), by source,
//!   kind and container ([`ReadErrors`], #2101): Vector failed to read part of that source's input.
//!   Vector 0.63 labels them `component_id` and `error_code` (a `file` source: `globbing`,
//!   `watching`, `reading_fingerprint`, `writing_checkpoints`, …) or `error_type` (`journald`,
//!   `docker_logs`); a `docker_logs` error about one container (`parser_failed`: a log line without
//!   a timestamp, which is what Docker sends when it cannot read a container's json-file log;
//!   `request_failed`, `configuration_failed`) also carries `container_id`, the full id, never the
//!   name. `reading_line_from_file` (a line over `max_line_bytes`) is not one: the file goes on
//!   being read, and the source already shows `line too long`. A `file` error carries no path
//!   (only with the source's `internal_metrics.include_file_tag`, which the helper does not set:
//!   Vector calls the tag's cardinality unbounded).
//!
//! A counter that Vector has not incremented yet is not sent at all; it reads as 0. A reading is
//! the latest value of every series of the current connection, and only while that connection
//! has sent something within [`SocketMetrics::fresh`]; a connection that ends (Vector stopped)
//! leaves no reading behind.

use std::collections::{BTreeMap, HashMap};
use std::time::{Duration, Instant};

use serde::Deserialize;

/// How often Vector sends its metrics (the base file's `scrape_interval_secs`).
pub const SCRAPE_INTERVAL_SECS: u64 = 2;
/// The series the base file lets through to the helper (Vector's names, without `vector_`).
pub const SENT_SERIES: &[&str] = &[
    "reloaded_total",
    "component_errors_total",
    "http_client_errors_total",
    "http_client_responses_total",
    "component_discarded_events_total",
    "uptime_seconds",
];
/// The base file's filter that lets only [`SENT_SERIES`] through to the helper. What it drops is
/// not counted as discarded events.
pub const METRIC_FILTER_ID: &str = "hsm_metric_series";

#[derive(Clone, Copy, Debug, Default, PartialEq)]
pub struct VectorMetrics {
    pub reloaded_total: f64,
    /// Reloads refused or rolled back, and failed recoveries.
    pub reload_errors_total: f64,
    /// Of those, the reloads refused because the configuration on disk did not load
    /// (`error_code="config_load"`: what `vector validate` judges too).
    pub config_load_errors_total: f64,
    pub errors_total: f64,
    pub discarded_events_total: f64,
    pub uptime_seconds: Option<f64>,
}

/// One series of a source's read errors: the source, what Vector calls the error, and the
/// container it is about (`docker_logs` only; Vector's full id).
#[derive(Clone, Debug, PartialEq, Eq, PartialOrd, Ord, Hash)]
pub struct ReadErrorKey {
    pub source: String,
    pub kind: String,
    pub container: Option<String>,
}

/// The read errors of every source, each series' latest value (#2101). Counters, like the others:
/// they restart with Vector.
#[derive(Clone, Debug, Default, PartialEq)]
pub struct ReadErrors(pub BTreeMap<ReadErrorKey, f64>);

/// `error_code` of a file source's line over `max_line_bytes`: a line dropped, not a read failure.
pub const LINE_TOO_LONG_CODE: &str = "reading_line_from_file";

impl ReadErrors {
    /// Add one sample of series `name` (with the `vector_` prefix) and its labels.
    fn add(&mut self, name: &str, label: impl Fn(&str) -> Option<String>, value: f64) {
        if name != "vector_component_errors_total"
            || label("component_kind").as_deref() != Some("source")
        {
            return;
        }
        let Some(id) = label("component_id") else {
            return;
        };
        let source = crate::topology::configured_source(&id).to_string();
        let Some(kind) = label("error_code").or_else(|| label("error_type")) else {
            return;
        };
        if kind == LINE_TOO_LONG_CODE {
            return;
        }
        let key = ReadErrorKey {
            source,
            kind,
            container: label("container_id"),
        };
        *self.0.entry(key).or_insert(0.0) += value;
    }
}

/// Read them.
pub trait MetricsSource {
    fn scrape(&self) -> Result<VectorMetrics, String>;
    /// Vector is about to be (re)started: what the old one sent is not a reading of the new one.
    fn forget(&self) {}
    /// The sources' read errors (#2101): one reading, taken and checked as [`MetricsSource::scrape`]
    /// checks its own, never pieced together from two. `Err` when there is no current reading (no
    /// connection, or one that just closed): an unavailable reading is not an empty one, and the
    /// caller measures nothing from it.
    fn read_errors(&self) -> Result<ReadErrors, String> {
        Err("this source does not read Vector's errors".into())
    }
}

impl VectorMetrics {
    /// Add one sample of series `name` (with the `vector_` prefix) and its labels.
    fn add(&mut self, name: &str, label: impl Fn(&str) -> Option<String>, value: f64) {
        match name {
            "vector_reloaded_total" => self.reloaded_total += value,
            "vector_component_errors_total" => {
                self.errors_total += value;
                if matches!(
                    label("error_code").as_deref(),
                    Some("config_load" | "reload" | "recovery")
                ) {
                    self.reload_errors_total += value;
                }
                if label("error_code").as_deref() == Some("config_load") {
                    self.config_load_errors_total += value;
                }
            }
            // A request that failed (no connection, a timeout) or that the store refused: the
            // sink retries it, and Vector counts it here, not in component_errors_total.
            "vector_http_client_errors_total" => self.errors_total += value,
            "vector_http_client_responses_total" => {
                if label("status")
                    .and_then(|status| status.parse::<u16>().ok())
                    .is_some_and(|status| status >= 400)
                {
                    self.errors_total += value;
                }
            }
            // The metric filter's drops are the series the helper does not read, not events.
            "vector_component_discarded_events_total" => {
                if label("component_id").as_deref() != Some(METRIC_FILTER_ID) {
                    self.discarded_events_total += value;
                }
            }
            "vector_uptime_seconds" => {
                self.uptime_seconds = Some(self.uptime_seconds.unwrap_or(0.0).max(value));
            }
            _ => {}
        }
    }
}

/// One metric event as Vector's `json` codec writes it.
#[derive(Debug, Deserialize)]
struct Event {
    name: String,
    #[serde(default)]
    namespace: Option<String>,
    #[serde(default)]
    tags: BTreeMap<String, String>,
    #[serde(default)]
    counter: Option<Sample>,
    #[serde(default)]
    gauge: Option<Sample>,
}

#[derive(Debug, Deserialize)]
struct Sample {
    value: f64,
}

/// The series of the current connection, by name and tags. (Windows reads the same lines from
/// files, `crate::win::metrics`, as one connection per Vector process.)
#[derive(Default)]
pub(crate) struct State {
    /// The connection whose lines count; lines of any other are ignored.
    pub(crate) current: u64,
    /// The last connection accepted.
    #[cfg_attr(not(target_os = "linux"), allow(dead_code))]
    pub(crate) accepted: u64,
    pub(crate) series: HashMap<String, (String, BTreeMap<String, String>, f64)>,
    pub(crate) last: Option<Instant>,
}

impl State {
    /// Take one line of connection `connection`. Not a metric event: ignored.
    pub(crate) fn take(&mut self, connection: u64, line: &[u8], now: Instant) {
        if connection != self.current {
            return;
        }
        let Ok(event) = serde_json::from_slice::<Event>(line) else {
            return;
        };
        let Some(value) = event.counter.or(event.gauge).map(|sample| sample.value) else {
            return;
        };
        let name = match &event.namespace {
            Some(namespace) => format!("{namespace}_{}", event.name),
            None => event.name.clone(),
        };
        let key = format!("{name}{:?}", event.tags);
        self.series.insert(key, (name, event.tags, value));
        self.last = Some(now);
    }

    /// A line came within `fresh` of `now`.
    fn current(&self, fresh: Duration, now: Instant) -> Result<(), String> {
        match self.last {
            Some(last) if now.duration_since(last) <= fresh => Ok(()),
            Some(last) => Err(format!(
                "Vector has sent no metrics for {} s",
                now.duration_since(last).as_secs()
            )),
            None => Err("Vector has sent no metrics".into()),
        }
    }

    pub(crate) fn reading(&self, fresh: Duration, now: Instant) -> Result<VectorMetrics, String> {
        self.current(fresh, now)?;
        let mut metrics = VectorMetrics::default();
        for (name, tags, value) in self.series.values() {
            metrics.add(name, |key| tags.get(key).cloned(), *value);
        }
        Ok(metrics)
    }

    /// The read errors of the series held now; `Err` when there is no current reading, as for
    /// [`State::reading`].
    pub(crate) fn read_errors(&self, fresh: Duration, now: Instant) -> Result<ReadErrors, String> {
        self.current(fresh, now)?;
        let mut errors = ReadErrors::default();
        for (name, tags, value) in self.series.values() {
            errors.add(name, |key| tags.get(key).cloned(), *value);
        }
        Ok(errors)
    }
}

#[cfg(target_os = "linux")]
pub use socket::SocketMetrics;

#[cfg(target_os = "linux")]
mod socket {
    use std::io::{BufRead, BufReader, Read};
    use std::os::fd::AsRawFd;
    use std::os::unix::fs::{FileTypeExt, PermissionsExt};
    use std::os::unix::net::{UnixListener, UnixStream};
    use std::path::{Path, PathBuf};
    use std::sync::atomic::{AtomicBool, AtomicUsize, Ordering};
    use std::sync::{Arc, Mutex};
    use std::thread;
    use std::time::{Duration, Instant};

    use super::{MetricsSource, State, VectorMetrics, SCRAPE_INTERVAL_SECS};

    /// The longest line read; a longer one closes the connection.
    const MAX_LINE: u64 = 64 * 1024;
    /// Connections read at once (Vector keeps one).
    const MAX_CONNECTIONS: usize = 4;

    /// The helper's end of the metrics socket: a listener thread that keeps the latest value of
    /// every series Vector sends.
    pub struct SocketMetrics {
        pub path: PathBuf,
        /// A reading is current while the connection sent something within this.
        pub fresh: Duration,
        state: Arc<Mutex<State>>,
        stop: Arc<AtomicBool>,
    }

    /// The uid of the process at the other end of a unix socket.
    fn peer_uid(stream: &UnixStream) -> Option<u32> {
        let mut credentials = libc::ucred {
            pid: 0,
            uid: 0,
            gid: 0,
        };
        let mut length = std::mem::size_of::<libc::ucred>() as libc::socklen_t;
        // SAFETY: SO_PEERCRED fills a ucred of the length given.
        let result = unsafe {
            libc::getsockopt(
                stream.as_raw_fd(),
                libc::SOL_SOCKET,
                libc::SO_PEERCRED,
                (&mut credentials as *mut libc::ucred).cast(),
                &mut length,
            )
        };
        (result == 0).then_some(credentials.uid)
    }

    impl SocketMetrics {
        /// Listen on `path`, replacing a socket left there (the folder is root's: nobody else can
        /// have put anything there). `group`: the socket's group (Vector's), mode 0660; without
        /// it 0600. `peer`: the only uid whose connection is read (Vector's user); `None` reads
        /// any (the tests, where Vector runs as the test).
        pub fn listen(path: &Path, group: Option<u32>, peer: Option<u32>) -> Result<Self, String> {
            match std::fs::symlink_metadata(path) {
                Ok(metadata) if metadata.file_type().is_socket() => {
                    std::fs::remove_file(path)
                        .map_err(|error| format!("cannot remove {}: {error}", path.display()))?;
                }
                Ok(_) => {
                    return Err(format!(
                        "{} is there and is not a socket: not replaced",
                        path.display()
                    ))
                }
                Err(_) => {}
            }
            let listener = UnixListener::bind(path)
                .map_err(|error| format!("cannot listen on {}: {error}", path.display()))?;
            if let Some(group) = group {
                std::os::unix::fs::chown(path, None, Some(group))
                    .map_err(|error| format!("cannot chown {}: {error}", path.display()))?;
            }
            let mode = if group.is_some() { 0o660 } else { 0o600 };
            std::fs::set_permissions(path, std::fs::Permissions::from_mode(mode))
                .map_err(|error| format!("cannot chmod {}: {error}", path.display()))?;
            let state = Arc::new(Mutex::new(State::default()));
            let stop = Arc::new(AtomicBool::new(false));
            let readers = Arc::new(AtomicUsize::new(0));
            {
                let state = Arc::clone(&state);
                let stop = Arc::clone(&stop);
                thread::Builder::new()
                    .name("metrics-listener".into())
                    .spawn(move || {
                        for stream in listener.incoming() {
                            if stop.load(Ordering::SeqCst) {
                                return;
                            }
                            let Ok(stream) = stream else {
                                // Out of descriptors, say: do not spin.
                                thread::sleep(Duration::from_millis(100));
                                continue;
                            };
                            if peer.is_some() && peer_uid(&stream) != peer {
                                continue;
                            }
                            if readers.load(Ordering::SeqCst) >= MAX_CONNECTIONS {
                                continue;
                            }
                            let connection = {
                                let mut state = state.lock().unwrap_or_else(|e| e.into_inner());
                                state.accepted += 1;
                                state.current = state.accepted;
                                state.series.clear();
                                state.last = None;
                                state.current
                            };
                            readers.fetch_add(1, Ordering::SeqCst);
                            let reader_state = Arc::clone(&state);
                            let reader_count = Arc::clone(&readers);
                            let spawned = thread::Builder::new()
                                .name("metrics-reader".into())
                                .spawn(move || {
                                    read_connection(stream, connection, &reader_state);
                                    reader_count.fetch_sub(1, Ordering::SeqCst);
                                });
                            if spawned.is_err() {
                                // The stream went with the closure: closed, not read.
                                readers.fetch_sub(1, Ordering::SeqCst);
                            }
                        }
                    })
                    .map_err(|error| format!("cannot start the metrics listener: {error}"))?;
            }
            Ok(SocketMetrics {
                path: path.to_path_buf(),
                fresh: Duration::from_secs(5 * SCRAPE_INTERVAL_SECS),
                state,
                stop,
            })
        }
    }

    /// Read lines until the connection ends; then, if it is still the current one, no reading
    /// is left.
    fn read_connection(stream: UnixStream, connection: u64, state: &Mutex<State>) {
        let mut reader = BufReader::new(stream);
        let mut line = Vec::new();
        loop {
            line.clear();
            match reader.by_ref().take(MAX_LINE).read_until(b'\n', &mut line) {
                Ok(0) | Err(_) => break,
                Ok(_) if line.last() != Some(&b'\n') => break,
                Ok(_) => {
                    let mut state = state.lock().unwrap_or_else(|e| e.into_inner());
                    state.take(connection, &line, Instant::now());
                }
            }
        }
        let mut state = state.lock().unwrap_or_else(|e| e.into_inner());
        if state.current == connection {
            state.series.clear();
            state.last = None;
        }
    }

    impl MetricsSource for SocketMetrics {
        fn scrape(&self) -> Result<VectorMetrics, String> {
            let state = self.state.lock().unwrap_or_else(|e| e.into_inner());
            state.reading(self.fresh, Instant::now())
        }

        fn read_errors(&self) -> Result<super::ReadErrors, String> {
            let state = self.state.lock().unwrap_or_else(|e| e.into_inner());
            state.read_errors(self.fresh, Instant::now())
        }

        fn forget(&self) {
            let mut state = self.state.lock().unwrap_or_else(|e| e.into_inner());
            // Lines of the connection open now (the old Vector's) no longer count.
            state.current = u64::MAX;
            state.series.clear();
            state.last = None;
        }
    }

    impl Drop for SocketMetrics {
        fn drop(&mut self) {
            self.stop.store(true, Ordering::SeqCst);
            // Wake the listener so it sees the flag.
            let _ = UnixStream::connect(&self.path);
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn line(name: &str, tags: &str, kind: &str, value: f64) -> Vec<u8> {
        format!(r#"{{"name":"{name}","namespace":"vector","tags":{tags},"timestamp":"2026-12-05T07:30:28Z","kind":"absolute","{kind}":{{"value":{value}}}}}"#).into_bytes()
    }

    /// The base file's metric filter drops every series the helper does not read; that is no lost
    /// event (field test: 48 933 after 5 minutes, no line lost). Any other component's drop counts.
    #[test]
    fn the_metric_filters_drops_are_not_discarded_events() {
        let discarded = |component: &str| {
            let mut metrics = VectorMetrics::default();
            metrics.add(
                "vector_component_discarded_events_total",
                |key| match key {
                    "component_id" => Some(component.to_string()),
                    "intentional" => Some("true".into()),
                    _ => None,
                },
                165.0,
            );
            metrics.discarded_events_total
        };
        assert_eq!(METRIC_FILTER_ID, "hsm_metric_series");
        assert_eq!(discarded(METRIC_FILTER_ID), 0.0);
        assert_eq!(discarded("logs_class"), 165.0);
        assert_eq!(discarded("app"), 165.0);
        // The base file's filter is the one with that id.
        let base: serde_json::Value = serde_json::from_str(&crate::apply::base_file_with(
            std::path::Path::new("/d"),
            std::path::Path::new("/s"),
            serde_json::json!({"type": "blackhole", "inputs": [METRIC_FILTER_ID]}),
        ))
        .unwrap();
        assert_eq!(base["transforms"][METRIC_FILTER_ID]["type"], "filter");
    }

    /// The latest value of each series counts once, as Vector 0.63's json codec writes them.
    #[test]
    fn the_counters_the_helper_needs_are_summed() {
        let now = Instant::now();
        let mut state = State {
            current: 1,
            accepted: 1,
            ..State::default()
        };
        for (name, tags, kind, value) in [
            ("reloaded_total", r#"{"host":"h"}"#, "counter", 1.0),
            ("reloaded_total", r#"{"host":"h"}"#, "counter", 2.0),
            (
                "component_errors_total",
                r#"{"error_code":"config_load","host":"h"}"#,
                "counter",
                1.0,
            ),
            (
                "component_errors_total",
                r#"{"component_id":"class_short","error_type":"request_failed"}"#,
                "counter",
                5.0,
            ),
            (
                "component_discarded_events_total",
                r#"{"component_id":"app"}"#,
                "counter",
                3.0,
            ),
            // A route's unmatched lines: dropped on purpose, and lost all the same.
            (
                "component_discarded_events_total",
                r#"{"component_id":"logs_class","component_type":"route","intentional":"true"}"#,
                "counter",
                6.0,
            ),
            // The base file's metric filter dropping the series the helper does not read.
            (
                "component_discarded_events_total",
                r#"{"component_id":"hsm_metric_series","component_type":"filter","intentional":"true"}"#,
                "counter",
                48933.0,
            ),
            ("uptime_seconds", r#"{"host":"h"}"#, "gauge", 42.5),
            ("other", r#"{}"#, "gauge", 7.0),
            (
                "http_client_errors_total",
                r#"{"component_id":"class_short"}"#,
                "counter",
                4.0,
            ),
            (
                "http_client_responses_total",
                r#"{"status":"200"}"#,
                "counter",
                100.0,
            ),
            (
                "http_client_responses_total",
                r#"{"status":"401"}"#,
                "counter",
                2.0,
            ),
            (
                "http_client_responses_total",
                r#"{"status":"502"}"#,
                "counter",
                3.0,
            ),
        ] {
            state.take(1, &line(name, tags, kind, value), now);
        }
        state.take(1, b"not json\n", now);
        state.take(
            2,
            &line("reloaded_total", r#"{"host":"x"}"#, "counter", 9.0),
            now,
        );
        assert_eq!(
            state.reading(Duration::from_secs(10), now).unwrap(),
            VectorMetrics {
                reloaded_total: 2.0,
                reload_errors_total: 1.0,
                config_load_errors_total: 1.0,
                errors_total: 15.0,
                discarded_events_total: 9.0,
                uptime_seconds: Some(42.5),
            }
        );
        assert!(state
            .reading(Duration::from_secs(10), now + Duration::from_secs(11))
            .unwrap_err()
            .contains("no metrics for 11 s"));
        assert!(State::default()
            .reading(Duration::from_secs(10), now)
            .is_err());
    }

    /// #2101: the read errors of each source, as the bundled Vector 0.63 sent them while its
    /// `docker_logs` source looped on Docker's error line (lines taken from a run against a fake
    /// Docker answering the logs request with a stream-type-3 frame and no timestamp). The
    /// container is labelled by its full id; a sink's or transform's errors and a line too long
    /// are not read errors.
    #[test]
    fn the_read_errors_are_per_source_kind_and_container() {
        let id = "5d20c97e00000000000000000000000000000000000000000000000000000000";
        let now = Instant::now();
        let mut state = State {
            current: 1,
            accepted: 1,
            ..State::default()
        };
        let fresh = Duration::from_secs(10);
        assert!(state.read_errors(fresh, now).is_err(), "no reading yet");
        let lines = [
            format!(r#"{{"name":"component_errors_total","namespace":"vector","tags":{{"component_id":"src-containers","component_kind":"source","component_type":"docker_logs","container_id":"{id}","error_type":"parser_failed","host":"870ba670c8fc","stage":"processing"}},"timestamp":"2026-12-07T15:16:39.731306091Z","kind":"absolute","counter":{{"value":30069.0}}}}"#),
            r#"{"name":"component_errors_total","namespace":"vector","tags":{"component_id":"src-containers","component_kind":"source","component_type":"docker_logs","error_type":"connection_failed","stage":"receiving"},"kind":"absolute","counter":{"value":2.0}}"#.into(),
            r#"{"name":"component_errors_total","namespace":"vector","tags":{"component_id":"src-app","component_kind":"source","component_type":"file","error_code":"globbing","error_type":"reader_failed","stage":"receiving"},"kind":"absolute","counter":{"value":3.0}}"#.into(),
            r#"{"name":"component_errors_total","namespace":"vector","tags":{"component_id":"src-app","component_kind":"source","component_type":"file","error_code":"reading_line_from_file","error_type":"condition_failed","stage":"receiving"},"kind":"absolute","counter":{"value":5.0}}"#.into(),
            r#"{"name":"component_errors_total","namespace":"vector","tags":{"component_id":"class_short","component_kind":"sink","component_type":"http","error_type":"request_failed"},"kind":"absolute","counter":{"value":9.0}}"#.into(),
            r#"{"name":"component_received_events_total","namespace":"vector","tags":{"component_id":"src-containers","component_kind":"source","container_name":"/broken-seq"},"kind":"absolute","counter":{"value":30069.0}}"#.into(),
        ];
        for line in &lines {
            state.take(1, line.as_bytes(), now);
        }
        let key = |source: &str, kind: &str, container: Option<&str>| ReadErrorKey {
            source: source.into(),
            kind: kind.into(),
            container: container.map(Into::into),
        };
        assert_eq!(
            state.read_errors(fresh, now),
            Ok(ReadErrors(BTreeMap::from([
                (key("src-containers", "parser_failed", Some(id)), 30069.0),
                (key("src-containers", "connection_failed", None), 2.0),
                (key("src-app", "globbing", None), 3.0),
            ])))
        );
        // All of them still count in the errors sensor.
        assert_eq!(
            state
                .reading(Duration::from_secs(10), now)
                .unwrap()
                .errors_total,
            30069.0 + 2.0 + 3.0 + 5.0 + 9.0
        );
        // A reading gone stale, or one whose connection closed, is unavailable, not empty.
        assert!(state
            .read_errors(fresh, now + fresh + Duration::from_secs(1))
            .is_err());
        state.series.clear();
        state.last = None;
        assert!(state.read_errors(fresh, now).is_err());
    }

    /// Vector's lines arrive over the socket; a connection from a user that is not Vector's is
    /// never read; after `forget` the old connection no longer counts, and when a connection ends
    /// nothing is left of it. No TCP port is involved, so nothing can be squatted.
    #[cfg(target_os = "linux")]
    #[test]
    fn metrics_come_over_the_socket_from_vectors_user_only() {
        use std::io::Write;
        use std::os::unix::net::UnixStream;
        let dir = std::env::temp_dir().join(format!("hsm-metrics-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&dir);
        std::fs::create_dir_all(&dir).unwrap();
        let wait = |metrics: &SocketMetrics, ok: bool| {
            let deadline = Instant::now() + Duration::from_secs(5);
            while metrics.scrape().is_ok() != ok && Instant::now() < deadline {
                std::thread::sleep(Duration::from_millis(20));
            }
            metrics.scrape()
        };
        // SAFETY: getuid has no failure mode.
        let me = unsafe { libc::getuid() };
        let path = dir.join("metrics.sock");
        // A stale socket is replaced.
        drop(std::os::unix::net::UnixListener::bind(&path).unwrap());
        let metrics = SocketMetrics::listen(&path, None, Some(me)).unwrap();
        assert!(metrics.scrape().is_err());
        let mut vector = UnixStream::connect(&path).unwrap();
        let mut sent = line("reloaded_total", r#"{"host":"h"}"#, "counter", 3.0);
        sent.push(b'\n');
        vector.write_all(&sent).unwrap();
        assert_eq!(wait(&metrics, true).unwrap().reloaded_total, 3.0);
        metrics.forget();
        assert!(metrics.scrape().is_err());
        vector.write_all(&sent).unwrap();
        std::thread::sleep(Duration::from_millis(200));
        assert!(
            metrics.scrape().is_err(),
            "the old connection counted after forget"
        );
        let mut restarted = UnixStream::connect(&path).unwrap();
        restarted.write_all(&sent).unwrap();
        assert_eq!(wait(&metrics, true).unwrap().reloaded_total, 3.0);
        drop(restarted);
        assert!(
            wait(&metrics, false).is_err(),
            "a closed connection left a reading"
        );
        drop(metrics);
        // Something that is not a socket is never replaced.
        std::fs::remove_file(&path).unwrap();
        std::fs::write(&path, b"x").unwrap();
        assert!(SocketMetrics::listen(&path, None, None).is_err());
        std::fs::remove_dir_all(&dir).unwrap();
    }

    /// Third review, finding 6: a listener for Vector's uid never reads a peer of another uid,
    /// however long it writes (the same lines from Vector's uid are read: the test above).
    #[cfg(target_os = "linux")]
    #[test]
    fn another_users_metrics_are_never_read() {
        use std::io::Write;
        use std::os::unix::net::UnixStream;
        let dir = std::env::temp_dir().join(format!("hsm-metrics-peer-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&dir);
        std::fs::create_dir_all(&dir).unwrap();
        // SAFETY: getuid has no failure mode.
        let me = unsafe { libc::getuid() };
        let vectors_uid = me.wrapping_add(1);
        let path = dir.join("metrics.sock");
        let metrics = SocketMetrics::listen(&path, None, Some(vectors_uid)).unwrap();
        let mut sent = line("reloaded_total", r#"{"host":"h"}"#, "counter", 3.0);
        sent.push(b'\n');
        let mut other = UnixStream::connect(&path).unwrap();
        let deadline = Instant::now() + Duration::from_secs(1);
        while Instant::now() < deadline {
            // The listener may close the connection: later writes then fail, which is fine.
            let _ = other.write_all(&sent);
            assert!(
                metrics.scrape().is_err(),
                "another user's metrics were read"
            );
            std::thread::sleep(Duration::from_millis(50));
        }
        assert!(
            metrics.scrape().is_err(),
            "another user's metrics were read"
        );
        drop(metrics);
        std::fs::remove_dir_all(&dir).unwrap();
    }
}
