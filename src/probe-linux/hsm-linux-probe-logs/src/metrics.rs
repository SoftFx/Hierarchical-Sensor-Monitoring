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

/// `GET http://<address>/metrics`.
pub struct HttpMetrics {
    pub address: String,
    pub timeout_secs: u64,
}

impl MetricsSource for HttpMetrics {
    fn scrape(&self) -> Result<VectorMetrics, String> {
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

    #[test]
    fn the_metrics_port_is_not_vectors_default() {
        assert!(!DEFAULT_ADDRESS.ends_with(&format!(":{VECTOR_DEFAULT_PORT}")));
        assert!(DEFAULT_ADDRESS.starts_with("127.0.0.1:"));
    }
}
