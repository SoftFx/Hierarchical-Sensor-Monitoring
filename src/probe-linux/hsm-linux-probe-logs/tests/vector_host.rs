//! The helper against the real Vector it ships: `vector validate`, the start, a confirmed reload,
//! a reload stuck behind a sink in retry and the restart that follows (ADR-0026 point 15), and the
//! deletion rule over the read positions that Vector writes while it delivers to a receiver
//! (points 11 to 13).
//!
//! `#[ignore]`d because they need the binary: `packaging/build-deb.sh` runs them with
//! `HSM_VECTOR_BIN` set to the Vector it packages. Vector runs here as a child process with the
//! unit's arguments (`--config-dir … --watch-config --threads 2`) instead of under systemd.

#![cfg(all(target_os = "linux", feature = "helper"))]

use std::collections::BTreeMap;
use std::fs::{self, OpenOptions};
use std::net::TcpListener;
use std::path::{Path, PathBuf};
use std::process::{Child, Command, Stdio};
use std::thread;
use std::time::{Duration, Instant, SystemTime, UNIX_EPOCH};

use hsm_linux_probe_logs::apply::{
    Applier, ApplyReport, FileOutcome, Layout, Timeouts, Validator, VectorOutcome, VectorValidate,
};
use hsm_linux_probe_logs::checkpoints::CheckpointIndex;
use hsm_linux_probe_logs::deletion::{Deleter, Kept};
use hsm_linux_probe_logs::files::Survey;
use hsm_linux_probe_logs::fingerprint::{fingerprint_file, Fingerprint, FingerprintSettings};
use hsm_linux_probe_logs::host_config::{ConfigFile, HostConfiguration, Secrets, SourcePolicy};
use hsm_linux_probe_logs::metrics::{HttpMetrics, MetricsSource};
use hsm_linux_probe_logs::service::VectorService;
use serde_json::json;

const LIMIT: usize = 1024;
const DAY: Duration = Duration::from_secs(86_400);
/// The unit waits 75 s (`TimeoutStopSec=`); the tests do not need Vector's whole 60 s drain.
const STOP_TIMEOUT: Duration = Duration::from_secs(15);

fn vector_bin() -> PathBuf {
    let vector = std::env::var_os("HSM_VECTOR_BIN")
        .map(PathBuf::from)
        .expect("HSM_VECTOR_BIN must name the Vector binary the package ships");
    assert!(
        vector.is_file(),
        "HSM_VECTOR_BIN={} is not a file",
        vector.display()
    );
    vector
}

fn scratch(name: &str) -> PathBuf {
    let nanos = SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .unwrap()
        .as_nanos();
    let dir = std::env::temp_dir().join(format!(
        "hsm-vector-host-{name}-{}-{nanos}",
        std::process::id()
    ));
    fs::create_dir_all(&dir).unwrap();
    dir
}

fn free_port() -> u16 {
    TcpListener::bind("127.0.0.1:0")
        .unwrap()
        .local_addr()
        .unwrap()
        .port()
}

/// Vector as a child process, with the unit's arguments.
struct ChildVector {
    binary: PathBuf,
    config_dir: PathBuf,
    log: PathBuf,
    child: Option<Child>,
}

impl ChildVector {
    fn signal(&self, signal: libc::c_int) {
        if let Some(child) = &self.child {
            // SAFETY: kill(2) on our own child's pid.
            unsafe { libc::kill(child.id() as libc::pid_t, signal) };
        }
    }

    /// As systemd stops the unit: SIGTERM, then SIGKILL after the stop timeout (the unit's
    /// `TimeoutStopSec=`, shorter here). A Vector whose reload is stuck behind a sink in retry
    /// does not act on SIGTERM at all: only the SIGKILL ends it.
    fn stop(&mut self) {
        self.signal(libc::SIGTERM);
        if let Some(mut child) = self.child.take() {
            let deadline = Instant::now() + STOP_TIMEOUT;
            while matches!(child.try_wait(), Ok(None)) && Instant::now() < deadline {
                thread::sleep(Duration::from_millis(100));
            }
            if matches!(child.try_wait(), Ok(None)) {
                eprintln!("Vector did not stop on SIGTERM within {STOP_TIMEOUT:?}: SIGKILL");
                let _ = child.kill();
            }
            let _ = child.wait();
        }
    }
}

impl Drop for ChildVector {
    fn drop(&mut self) {
        if let Some(mut child) = self.child.take() {
            let _ = child.kill();
            let _ = child.wait();
        }
    }
}

impl VectorService for ChildVector {
    fn is_active(&mut self) -> Result<bool, String> {
        Ok(self
            .child
            .as_mut()
            .is_some_and(|child| matches!(child.try_wait(), Ok(None))))
    }
    fn enable_and_start(&mut self) -> Result<(), String> {
        if self.is_active()? {
            return Ok(());
        }
        let log = OpenOptions::new()
            .create(true)
            .append(true)
            .open(&self.log)
            .unwrap();
        let child = Command::new(&self.binary)
            .args(["--threads", "2", "--watch-config", "--config-dir"])
            .arg(&self.config_dir)
            .env_clear()
            .stdin(Stdio::null())
            .stdout(log.try_clone().unwrap())
            .stderr(log)
            .spawn()
            .map_err(|error| error.to_string())?;
        self.child = Some(child);
        Ok(())
    }
    fn disable_and_stop(&mut self) -> Result<(), String> {
        self.stop();
        Ok(())
    }
    fn restart(&mut self) -> Result<(), String> {
        self.stop();
        self.enable_and_start()
    }
    fn reload(&mut self) -> Result<(), String> {
        self.signal(libc::SIGHUP);
        Ok(())
    }
}

struct Host {
    dir: PathBuf,
    logs: PathBuf,
    receiver_port: u16,
    applier: Applier<VectorValidate, ChildVector, HttpMetrics>,
}

impl Host {
    fn new(name: &str, reload_timeout: Duration) -> Host {
        let dir = scratch(name);
        let logs = dir.join("logs");
        fs::create_dir_all(logs.join("app")).unwrap();
        let metrics_address = format!("127.0.0.1:{}", free_port());
        let state_dir = dir.join("hsm-vector");
        let layout = Layout {
            state_dir: state_dir.clone(),
            vector_bin: vector_bin(),
            metrics_address: metrics_address.clone(),
        };
        let applier = Applier {
            validator: VectorValidate {
                binary: vector_bin(),
            },
            service: ChildVector {
                binary: vector_bin(),
                config_dir: layout.config_dir(),
                log: dir.join("vector.log"),
                child: None,
            },
            metrics: HttpMetrics {
                address: metrics_address,
                timeout_secs: 2,
            },
            layout,
            timeouts: Timeouts {
                reload: reload_timeout,
                start: Duration::from_secs(90),
                poll: Duration::from_millis(250),
            },
        };
        Host {
            dir,
            logs,
            receiver_port: free_port(),
            applier,
        }
    }

    fn log(&self) -> String {
        fs::read_to_string(self.dir.join("vector.log")).unwrap_or_default()
    }

    /// The source file of the standard shape: file source -> route -> the files sink of point 7,
    /// posting to `uri`.
    fn app_file(&self, uri: &str) -> String {
        json!({
            "sources": {
                "app": {
                    "type": "file",
                    "include": [self.logs.join("app").join("*.log")],
                    "max_line_bytes": LIMIT,
                    "glob_minimum_cooldown_ms": 200
                }
            },
            "transforms": {
                "route_app": {
                    "type": "route",
                    "inputs": ["app"],
                    "reroute_unmatched": false,
                    "route": {"short": "true"}
                }
            },
            "sinks": {
                "class_short": {
                    "type": "http",
                    "inputs": ["route_app.short"],
                    "uri": uri,
                    "method": "post",
                    "encoding": {"codec": "json"},
                    "framing": {"method": "newline_delimited"},
                    "auth": {
                        "strategy": "basic",
                        "user": "SECRET[store.short_user]",
                        "password": "SECRET[store.short_password]"
                    },
                    "batch": {"max_events": 1000, "timeout_secs": 0.2},
                    "acknowledgements": {"enabled": true},
                    "buffer": {"type": "memory", "max_events": 1000, "when_full": "block"},
                    "retry_strategy": {"type": "all"}
                }
            }
        })
        .to_string()
    }

    /// A receiver in the same Vector: an `http_server` source answering 200, into a blackhole.
    fn receiver_file(&self) -> String {
        json!({
            "sources": {
                "receiver": {
                    "type": "http_server",
                    "address": format!("127.0.0.1:{}", self.receiver_port),
                    "decoding": {"codec": "json"},
                    "framing": {"method": "newline_delimited"}
                }
            },
            "sinks": {"received": {"type": "blackhole", "inputs": ["receiver"], "print_interval_secs": 0}}
        })
        .to_string()
    }

    fn receiver_uri(&self) -> String {
        format!("http://127.0.0.1:{}/", self.receiver_port)
    }

    fn configuration(&self, version: &str, files: Vec<(&str, String)>) -> HostConfiguration {
        HostConfiguration {
            version: version.into(),
            files: files
                .into_iter()
                .map(|(name, content)| ConfigFile {
                    name: name.into(),
                    version: version.into(),
                    content,
                })
                .collect(),
            sources: vec![SourcePolicy {
                id: "app".into(),
                retention_secs: DAY.as_secs(),
                max_line_bytes: LIMIT as u64,
                delete_outside_root: false,
            }],
            secrets: Secrets(BTreeMap::from([
                ("short_user".into(), "writer".into()),
                ("short_password".into(), "not-a-real-password".into()),
            ])),
        }
    }

    fn apply(&mut self, configuration: &HostConfiguration) -> ApplyReport {
        let report = self.applier.apply(configuration);
        eprintln!("apply {}: {report:?}", configuration.version);
        report
    }
}

impl Drop for Host {
    fn drop(&mut self) {
        self.applier.service.stop();
        if !thread::panicking() {
            let _ = fs::remove_dir_all(&self.dir);
        }
    }
}

fn wait_for(what: &str, deadline: Duration, host: &Host, mut done: impl FnMut() -> bool) {
    let started = Instant::now();
    while !done() {
        assert!(
            started.elapsed() < deadline,
            "{what} not within {deadline:?}; Vector's log:\n{}",
            host.log()
        );
        thread::sleep(Duration::from_millis(200));
    }
}

#[test]
#[ignore = "needs the bundled Vector binary in HSM_VECTOR_BIN; packaging/build-deb.sh runs it"]
fn validate_refuses_bad_files_and_missing_logins() {
    let dir = scratch("validate");
    let host = Host::new("validate-host", Duration::from_secs(5));
    let mut validator = VectorValidate {
        binary: vector_bin(),
    };
    let secrets = dir.join("secrets.json");
    fs::write(
        &secrets,
        br#"{"short_user": "writer", "short_password": "pw"}"#,
    )
    .unwrap();
    let base = dir.join("00-base.json");
    fs::write(
        &base,
        hsm_linux_probe_logs::apply::base_file(&host.applier.layout, &secrets),
    )
    .unwrap();
    let write = |name: &str, text: &str| {
        let path = dir.join(name);
        fs::write(&path, text).unwrap();
        path
    };
    let good = write("app.json", &host.app_file("http://127.0.0.1:1/"));
    validator
        .validate(&[base.clone(), good.clone()])
        .unwrap_or_else(|error| panic!("the standard file is refused: {error}"));
    let bad_vrl = write(
        "vrl.json",
        r#"{"sources": {"s": {"type": "demo_logs", "format": "json"}}, "transforms": {"t": {"type": "remap", "inputs": ["s"], "source": "this is not ((vrl"}}, "sinks": {"o": {"type": "blackhole", "inputs": ["t"]}}}"#,
    );
    assert!(validator.validate(&[base.clone(), bad_vrl]).is_err());
    let missing_login = write(
        "login.json",
        &host
            .app_file("http://127.0.0.1:1/")
            .replace("store.short_user", "store.nobody"),
    );
    let error = validator
        .validate(&[base.clone(), missing_login])
        .unwrap_err();
    assert!(error.contains("nobody"), "{error}");
    // Two files defining one component.
    let twin = write("twin.json", &host.app_file("http://127.0.0.1:1/"));
    assert!(validator.validate(&[base, good, twin]).is_err());
    let _ = fs::remove_dir_all(&dir);
}

#[test]
#[ignore = "needs the bundled Vector binary in HSM_VECTOR_BIN; packaging/build-deb.sh runs it"]
fn vector_starts_reloads_and_stops_as_the_configuration_says() {
    let mut host = Host::new("lifecycle", Duration::from_secs(30));
    let first = host.configuration(
        "v1",
        vec![
            ("receiver.json", host.receiver_file()),
            ("app.json", host.app_file(&host.receiver_uri())),
        ],
    );
    let report = host.apply(&first);
    assert_eq!(report.vector, VectorOutcome::Started, "{}", host.log());
    assert!(report.complete(), "{report:#?}");
    let before = host.applier.metrics.scrape().expect("metrics on loopback");

    // A second source: the folder watch reloads, confirmed from vector_reloaded_total.
    let mut second = first.clone();
    second.version = "v2".into();
    second.files.push(ConfigFile {
        name: "more.json".into(),
        version: "v2".into(),
        content: host
            .app_file(&host.receiver_uri())
            .replace("\"app\"", "\"more\"")
            .replace("route_app", "route_more")
            .replace("class_short", "class_more")
            .replace("app/*.log", "app/*.txt"),
    });
    let report = host.apply(&second);
    assert_eq!(report.vector, VectorOutcome::Reloaded, "{}", host.log());
    let after = host.applier.metrics.scrape().unwrap();
    assert!(after.reloaded_total > before.reloaded_total);

    // Rotated write logins only: no configuration file changes, so the folder watch sees nothing;
    // the helper's SIGHUP (`systemctl kill` in production) reloads with the new secrets (point 16).
    let mut rotated = second.clone();
    rotated.version = "v2b".into();
    rotated
        .secrets
        .0
        .insert("short_password".into(), "another-test-password".into());
    let report = host.apply(&rotated);
    assert_eq!(report.vector, VectorOutcome::Reloaded, "{}", host.log());
    assert!(report.complete(), "{report:#?}");
    assert!(host.applier.metrics.scrape().unwrap().reloaded_total > after.reloaded_total);
    let second = rotated;

    // A file Vector would refuse never reaches its folder; Vector keeps running.
    let mut third = second.clone();
    third.version = "v3".into();
    third.files[2].content = third.files[2].content.replace("\"route\"", "\"rout\"");
    let report = host.apply(&third);
    assert!(
        matches!(report.files["more.json"], FileOutcome::Refused { .. }),
        "{report:#?}"
    );
    assert_eq!(report.vector, VectorOutcome::Unchanged);
    assert!(host.applier.service.is_active().unwrap());

    // No files: stopped.
    let report = host.apply(&host.configuration("v4", Vec::new()));
    assert_eq!(report.vector, VectorOutcome::Stopped);
    assert!(!host.applier.service.is_active().unwrap());
}

/// direct.md Q1: a changed sink whose request is in retry never finishes reloading; the helper
/// restarts Vector when the reload is not confirmed in time.
#[test]
#[ignore = "needs the bundled Vector binary in HSM_VECTOR_BIN; packaging/build-deb.sh runs it"]
fn a_reload_stuck_behind_a_retrying_sink_is_followed_by_a_restart() {
    let mut host = Host::new("stuck", Duration::from_secs(10));
    fs::write(host.logs.join("app").join("a.log"), b"line one\nline two\n").unwrap();
    // Nothing listens on the receiver port: the sink retries for ever.
    let first = host.configuration(
        "v1",
        vec![("app.json", host.app_file(&host.receiver_uri()))],
    );
    assert_eq!(
        host.apply(&first).vector,
        VectorOutcome::Started,
        "{}",
        host.log()
    );
    wait_for("the sink retrying", Duration::from_secs(30), &host, || {
        host.log().contains("Retrying after error")
    });
    // A request in retry counts as an error in the errors sensor.
    wait_for(
        "the retry counted as an error",
        Duration::from_secs(30),
        &host,
        || {
            host.applier
                .metrics
                .scrape()
                .is_ok_and(|metrics| metrics.errors_total > 0.0)
        },
    );
    let changed = host.configuration(
        "v2",
        vec![(
            "app.json",
            host.app_file(&format!("{}changed", host.receiver_uri())),
        )],
    );
    let report = host.apply(&changed);
    assert_eq!(
        report.vector,
        VectorOutcome::Restarted,
        "{report:#?}\n{}",
        host.log()
    );
    assert!(report.complete());
}

#[test]
#[ignore = "needs the bundled Vector binary in HSM_VECTOR_BIN; packaging/build-deb.sh runs it"]
fn a_delivered_file_is_deleted_and_nothing_else() {
    let mut host = Host::new("deletion", Duration::from_secs(30));
    let app = host.logs.join("app");
    let write = |name: &str, content: Vec<u8>| {
        let path = app.join(name);
        fs::write(&path, content).unwrap();
        path
    };
    let old = write("old.log", b"old first line\nold second line\n".to_vec());
    let young = write("young.log", b"young first line\n".to_vec());
    // A line over max_line_bytes: Vector discards it and moves its position past it.
    let mut content = b"long first line\n".to_vec();
    content.extend(vec![b'x'; LIMIT + 10]);
    content.extend_from_slice(b"\nafter the long line\n");
    let long = write("long.log", content);
    let dup_a = write("dup_a.log", b"same banner\nA\n".to_vec());
    let dup_b = write("dup_b.log", b"same banner\nBB\n".to_vec());

    let configuration = host.configuration(
        "v1",
        vec![
            ("receiver.json", host.receiver_file()),
            ("app.json", host.app_file(&host.receiver_uri())),
        ],
    );
    assert_eq!(
        host.apply(&configuration).vector,
        VectorOutcome::Started,
        "{}",
        host.log()
    );

    let settings = FingerprintSettings {
        max_line_bytes: LIMIT,
        ..FingerprintSettings::default()
    };
    let checksum = |path: &Path| match fingerprint_file(path, &settings).unwrap() {
        Fingerprint::Checksum(checksum) => checksum,
        other => panic!("{}: {other:?}", path.display()),
    };
    let data = host.applier.layout.data_dir();
    wait_for(
        "delivery to the receiver",
        Duration::from_secs(60),
        &host,
        || {
            let Ok(index) = CheckpointIndex::read(&data) else {
                return false;
            };
            [&old, &young, &long].iter().all(|path| {
                let size = fs::metadata(path).unwrap().len();
                index
                    .positions(checksum(path))
                    .iter()
                    .any(|position| position.source == "app" && position.position == size)
            })
        },
    );

    for path in [&old, &long, &dup_a, &dup_b] {
        OpenOptions::new()
            .append(true)
            .open(path)
            .unwrap()
            .set_modified(SystemTime::now() - 2 * DAY)
            .unwrap();
    }
    let topology = host.applier.topology_in_effect().unwrap();
    let sources = topology.file_sources();
    let survey = Survey::take(&sources);
    assert!(survey.doubts.is_empty(), "{:?}", survey.doubts);
    // Vector holds every file open for reading: that is no writer.
    let report = Deleter::new(&host.logs, "/proc").run(
        &sources,
        &configuration.sources,
        &survey,
        SystemTime::now(),
        None,
    );
    let kept = |path: &Path| {
        report
            .kept
            .iter()
            .find(|(_, kept, _)| kept == path)
            .map(|(_, _, why)| why.clone())
    };
    assert!(
        report.deleted.iter().any(|(_, path)| path == &old),
        "{report:#?}"
    );
    assert!(!old.exists());
    assert_eq!(kept(&young), Some(Kept::NotOlderThanRetention));
    assert_eq!(
        kept(&long),
        Some(Kept::LineTooLong),
        "the read position alone would let it go"
    );
    assert_eq!(kept(&dup_a), Some(Kept::RepeatedFirstLine));
    assert_eq!(kept(&dup_b), Some(Kept::RepeatedFirstLine));
    assert_eq!(report.deleted.len(), 1, "{report:#?}");
}
