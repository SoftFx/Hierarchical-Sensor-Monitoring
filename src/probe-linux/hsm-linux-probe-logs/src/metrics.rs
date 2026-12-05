//! Vector's internal metrics, from the `prometheus_exporter` the base file binds to loopback
//! (ADR-0026 point 15). The HTTP request and the Prometheus text format are both handled by
//! libraries (`minreq`, `prometheus-parse`).
//!
//! What the helper reads:
//!
//! * `vector_reloaded_total` — a configuration change reloaded (`VectorReloaded`);
//! * `vector_component_errors_total` with `error_code` `config_load`, `reload` or `recovery` — a
//!   reload refused or rolled back;
//! * every `vector_component_errors_total`, `vector_http_client_errors_total` (a request that got
//!   no answer, retried) and `vector_http_client_responses_total` with a 4xx or 5xx `status` (a
//!   request the store refused, retried) — the errors sensor;
//! * every `vector_component_discarded_events_total` — the discarded events sensor;
//! * `vector_uptime_seconds` — a Vector that restarted.
//!
//! A counter that Vector has not incremented yet is not exported at all; it reads as 0.
//!
//! Any local user can listen on a loopback port that is free, and Vector's `prometheus_exporter`
//! listens on TCP only (its `address` is a socket address; there is no unix socket). So before it
//! trusts an answer the helper checks that every listening socket on the port belongs to Vector's
//! main process ([`check_listener_owner`]: the socket inodes of `/proc/net/tcp` and `tcp6` against
//! the descriptors of `/proc/<MainPID>/fd`). A squatter that took the port while Vector was down
//! then gets no request at all.

use prometheus_parse::{Scrape, Value};

/// The default port of the exporter, kept free for a Vector installed by other means.
pub const VECTOR_DEFAULT_PORT: u16 = 9598;
/// Where the helper's Vector serves its metrics.
pub const DEFAULT_ADDRESS: &str = "127.0.0.1:59598";

#[derive(Clone, Copy, Debug, Default, PartialEq)]
pub struct VectorMetrics {
    pub reloaded_total: f64,
    /// Reloads refused or rolled back, and failed recoveries.
    pub reload_errors_total: f64,
    pub errors_total: f64,
    pub discarded_events_total: f64,
    pub uptime_seconds: Option<f64>,
}

/// Read them.
pub trait MetricsSource {
    fn scrape(&self) -> Result<VectorMetrics, String>;
}

/// The pid that must own the metrics listener (Vector's main process), when there is one.
pub type OwnerPid = Box<dyn Fn() -> Result<u32, String> + Send>;

/// `GET http://<address>/metrics`, after the listener is checked to be `owner`'s.
pub struct HttpMetrics {
    pub address: String,
    pub timeout_secs: u64,
    /// `None` only where nothing else can listen (none in production).
    pub owner: Option<OwnerPid>,
}

/// Every socket listening on TCP `port` (IPv4 or IPv6, any address) belongs to process `pid`,
/// and there is at least one.
#[cfg(target_os = "linux")]
pub fn check_listener_owner(
    proc_root: &std::path::Path,
    port: u16,
    pid: u32,
) -> Result<(), String> {
    let mut inodes = std::collections::BTreeSet::new();
    for table in ["net/tcp", "net/tcp6"] {
        let path = proc_root.join(table);
        let text = match std::fs::read_to_string(&path) {
            Ok(text) => text,
            Err(error) if table == "net/tcp6" && error.kind() == std::io::ErrorKind::NotFound => {
                continue
            }
            Err(error) => return Err(format!("cannot read {}: {error}", path.display())),
        };
        // sl local_address rem_address st tx:rx tr:when retrnsmt uid timeout inode ...
        for line in text.lines().skip(1) {
            let fields: Vec<&str> = line.split_whitespace().collect();
            let (Some(local), Some(state), Some(inode)) =
                (fields.get(1), fields.get(3), fields.get(9))
            else {
                continue;
            };
            let listening_on_port = *state == "0A"
                && local
                    .rsplit_once(':')
                    .and_then(|(_, hex)| u16::from_str_radix(hex, 16).ok())
                    == Some(port);
            if listening_on_port {
                inodes.insert(inode.to_string());
            }
        }
    }
    if inodes.is_empty() {
        return Err(format!("nothing listens on port {port}"));
    }
    let fd_dir = proc_root.join(pid.to_string()).join("fd");
    let mut owned = std::collections::BTreeSet::new();
    for entry in std::fs::read_dir(&fd_dir)
        .map_err(|error| format!("cannot list {}: {error}", fd_dir.display()))?
        .flatten()
    {
        if let Ok(target) = std::fs::read_link(entry.path()) {
            if let Some(inode) = target
                .to_str()
                .and_then(|target| target.strip_prefix("socket:["))
                .and_then(|rest| rest.strip_suffix(']'))
            {
                owned.insert(inode.to_string());
            }
        }
    }
    if inodes.is_subset(&owned) {
        Ok(())
    } else {
        Err(format!(
            "a socket listening on port {port} is not Vector's (pid {pid}): not scraped"
        ))
    }
}

impl MetricsSource for HttpMetrics {
    fn scrape(&self) -> Result<VectorMetrics, String> {
        if let Some(owner) = &self.owner {
            let pid = owner()?;
            let port = self
                .address
                .rsplit_once(':')
                .and_then(|(_, port)| port.parse::<u16>().ok())
                .ok_or_else(|| format!("{}: no port", self.address))?;
            #[cfg(target_os = "linux")]
            check_listener_owner(std::path::Path::new("/proc"), port, pid)?;
            #[cfg(not(target_os = "linux"))]
            let _ = (pid, port);
        }
        let url = format!("http://{}/metrics", self.address);
        let response = minreq::get(&url)
            .with_timeout(self.timeout_secs)
            .send()
            .map_err(|error| format!("{url}: {error}"))?;
        if response.status_code != 200 {
            return Err(format!("{url}: HTTP {}", response.status_code));
        }
        let text = response
            .as_str()
            .map_err(|error| format!("{url}: {error}"))?;
        parse(text)
    }
}

fn number(value: &Value) -> Option<f64> {
    match value {
        Value::Counter(n) | Value::Gauge(n) | Value::Untyped(n) => Some(*n),
        _ => None,
    }
}

/// Parse the exposition text.
pub fn parse(text: &str) -> Result<VectorMetrics, String> {
    let scrape = Scrape::parse(text.lines().map(|line| Ok(line.to_owned())))
        .map_err(|error| format!("not Prometheus text: {error}"))?;
    let mut metrics = VectorMetrics::default();
    for sample in &scrape.samples {
        let Some(value) = number(&sample.value) else {
            continue;
        };
        match sample.metric.as_str() {
            "vector_reloaded_total" => metrics.reloaded_total += value,
            "vector_component_errors_total" => {
                metrics.errors_total += value;
                if matches!(
                    sample.labels.get("error_code"),
                    Some("config_load" | "reload" | "recovery")
                ) {
                    metrics.reload_errors_total += value;
                }
            }
            // A request that failed (no connection, a timeout) or that the store refused: the
            // sink retries it, and Vector counts it here, not in component_errors_total.
            "vector_http_client_errors_total" => metrics.errors_total += value,
            "vector_http_client_responses_total" => {
                if sample
                    .labels
                    .get("status")
                    .and_then(|status| status.parse::<u16>().ok())
                    .is_some_and(|status| status >= 400)
                {
                    metrics.errors_total += value;
                }
            }
            "vector_component_discarded_events_total" => {
                metrics.discarded_events_total += value;
            }
            "vector_uptime_seconds" => {
                metrics.uptime_seconds = Some(metrics.uptime_seconds.unwrap_or(0.0).max(value));
            }
            _ => {}
        }
    }
    Ok(metrics)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn the_counters_the_helper_needs_are_summed() {
        let text = "\
# HELP vector_reloaded_total reloaded_total
# TYPE vector_reloaded_total counter
vector_reloaded_total{host=\"h\"} 2 1764900000000
# TYPE vector_component_errors_total counter
vector_component_errors_total{error_code=\"config_load\",error_type=\"configuration_failed\",host=\"h\",stage=\"processing\"} 1 1764900000000
vector_component_errors_total{component_id=\"class_short\",component_kind=\"sink\",error_type=\"request_failed\",host=\"h\",stage=\"sending\"} 5 1764900000000
# TYPE vector_component_discarded_events_total counter
vector_component_discarded_events_total{component_id=\"app\",host=\"h\",intentional=\"false\"} 3 1764900000000
# TYPE vector_uptime_seconds gauge
vector_uptime_seconds{host=\"h\"} 42.5 1764900000000
# TYPE vector_other gauge
vector_other 7
# TYPE vector_http_client_errors_total counter
vector_http_client_errors_total{component_id=\"class_short\",error_kind=\"HTTP request failed: client error (Connect)\",host=\"h\"} 4 1764900000000
# TYPE vector_http_client_responses_total counter
vector_http_client_responses_total{component_id=\"class_short\",host=\"h\",status=\"200\"} 100 1764900000000
vector_http_client_responses_total{component_id=\"class_short\",host=\"h\",status=\"401\"} 2 1764900000000
vector_http_client_responses_total{component_id=\"class_short\",host=\"h\",status=\"502\"} 3 1764900000000
";
        assert_eq!(
            parse(text).unwrap(),
            VectorMetrics {
                reloaded_total: 2.0,
                reload_errors_total: 1.0,
                errors_total: 15.0,
                discarded_events_total: 3.0,
                uptime_seconds: Some(42.5),
            }
        );
        assert_eq!(parse("").unwrap(), VectorMetrics::default());
    }

    /// A listener of this process passes for this process and for no other; a squatter's
    /// listener is never sent a request.
    #[cfg(target_os = "linux")]
    #[test]
    fn only_the_owners_listener_is_scraped() {
        let listener = std::net::TcpListener::bind("127.0.0.1:0").unwrap();
        let port = listener.local_addr().unwrap().port();
        let proc_root = std::path::Path::new("/proc");
        check_listener_owner(proc_root, port, std::process::id()).unwrap();
        let error = check_listener_owner(proc_root, port, 1).unwrap_err();
        assert!(error.contains("not Vector's"), "{error}");
        let squatted = HttpMetrics {
            address: format!("127.0.0.1:{port}"),
            timeout_secs: 1,
            owner: Some(Box::new(|| Ok(1))),
        };
        assert!(squatted.scrape().unwrap_err().contains("not Vector's"));
        drop(listener);
        assert!(check_listener_owner(proc_root, port, std::process::id())
            .unwrap_err()
            .contains("nothing listens"));
    }

    #[test]
    fn the_metrics_port_is_not_vectors_default() {
        assert!(!DEFAULT_ADDRESS.ends_with(&format!(":{VECTOR_DEFAULT_PORT}")));
        assert!(DEFAULT_ADDRESS.starts_with("127.0.0.1:"));
    }
}
