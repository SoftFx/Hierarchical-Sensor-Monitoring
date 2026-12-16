//! The helper against the real Vector it ships: `vector validate`, the start, a confirmed reload,
//! a reload stuck behind a sink in retry and the restart that follows (ADR-0026 point 15), the
//! deletion rule over the read positions that Vector writes while it delivers to a receiver
//! (points 11 to 13), and the findings of the security review of #2040: a spec outside the schema
//! never reaches `vector validate` (an `exec` secret backend it would run is the proof), what
//! validate echoes is not passed on, metrics reach the helper over its unix socket whoever holds
//! Vector's old metrics port, and a folder swapped for a link during a delete sends nothing
//! elsewhere.
//!
//! `#[ignore]`d because they need the binary: `packaging/build-deb.sh` runs them with
//! `HSM_VECTOR_BIN` set to the Vector it packages and the `insecure-test-sinks` feature (the
//! receiver is plain HTTP on 127.0.0.1). Vector runs here as a child process with the unit's
//! arguments (`--config-dir … --watch-config --threads 2`) instead of under systemd; the receiver
//! is a second Vector with a configuration of its own.

#![cfg(all(target_os = "linux", feature = "helper"))]

use std::collections::BTreeMap;
use std::fs::{self, OpenOptions};
use std::net::TcpListener;
use std::os::unix::fs::PermissionsExt;
use std::path::{Path, PathBuf};
use std::process::{Child, Command, Stdio};
use std::thread;
use std::time::{Duration, Instant, SystemTime, UNIX_EPOCH};

use hsm_linux_probe_logs::apply::{
    Applier, ApplyReport, FileOutcome, Layout, StateFs, Timeouts, Validator, VectorOutcome,
    VectorValidate,
};
use hsm_linux_probe_logs::checkpoints::CheckpointIndex;
use hsm_linux_probe_logs::deletion::{Deleter, Kept, JOURNAL_FILE};
use hsm_linux_probe_logs::files::Survey;
use hsm_linux_probe_logs::fingerprint::{fingerprint_file, Fingerprint, FingerprintSettings};
use hsm_linux_probe_logs::host_config::{ConfigFile, HostConfiguration, Secrets};
use hsm_linux_probe_logs::metrics::{MetricsSource, SocketMetrics};
use hsm_linux_probe_logs::policy::Policy;
use hsm_linux_probe_logs::schema;
use hsm_linux_probe_logs::service::VectorService;
use hsm_linux_probe_logs::status::LocalStatus;
use serde_json::{json, Value};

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

fn validator() -> VectorValidate {
    VectorValidate {
        binary: vector_bin(),
        run_as: None,
        timeout: VectorValidate::DEFAULT_TIMEOUT,
    }
}

/// Vector as a child process, with the unit's arguments.
struct ChildVector {
    binary: PathBuf,
    config_dir: PathBuf,
    /// The unit's second `--config-dir`, the `local` folder (#2118 part 8); the receiver has none.
    local_dir: Option<PathBuf>,
    log: PathBuf,
    child: Option<Child>,
    /// Its environment (the unit's is empty); the Docker tests point `DOCKER_HOST` at a fake.
    env: Vec<(String, String)>,
}

impl ChildVector {
    fn new(config_dir: PathBuf, log: PathBuf) -> ChildVector {
        ChildVector {
            binary: vector_bin(),
            config_dir,
            local_dir: None,
            log,
            child: None,
            env: Vec::new(),
        }
    }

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
            .args(
                self.local_dir
                    .iter()
                    .flat_map(|dir| [Path::new("--config-dir"), dir.as_path()]),
            )
            .env_clear()
            .envs(self.env.iter().map(|(key, value)| (key, value)))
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

/// The log store: a second Vector with an `http_server` source answering 200, into a blackhole.
/// Its configuration is the test's own, not something the helper would ever write.
struct Receiver {
    port: u16,
    vector: ChildVector,
}

impl Receiver {
    fn start(dir: &Path) -> Receiver {
        Receiver::start_with(
            dir,
            json!({"type": "blackhole", "inputs": ["receiver"], "print_interval_secs": 0}),
        )
    }

    /// A receiver that writes every event it gets to `path`, one JSON line each.
    fn start_to_file(dir: &Path, path: &Path) -> Receiver {
        Receiver::start_with(
            dir,
            json!({
                "type": "file",
                "inputs": ["receiver"],
                "path": path,
                "encoding": {"codec": "json"}
            }),
        )
    }

    fn start_with(dir: &Path, sink: Value) -> Receiver {
        let port = free_port();
        let config_dir = dir.join("receiver");
        fs::create_dir_all(&config_dir).unwrap();
        fs::write(
            config_dir.join("receiver.json"),
            json!({
                "data_dir": dir.join("receiver"),
                "api": {"enabled": false},
                "sources": {
                    "receiver": {
                        "type": "http_server",
                        "address": format!("127.0.0.1:{port}"),
                        "decoding": {"codec": "json"},
                        "framing": {"method": "newline_delimited"}
                    }
                },
                "sinks": {"received": sink}
            })
            .to_string(),
        )
        .unwrap();
        let mut vector = ChildVector::new(config_dir, dir.join("receiver.log"));
        vector.enable_and_start().unwrap();
        let deadline = Instant::now() + Duration::from_secs(60);
        while std::net::TcpStream::connect(("127.0.0.1", port)).is_err() {
            assert!(Instant::now() < deadline, "the receiver did not come up");
            thread::sleep(Duration::from_millis(200));
        }
        Receiver { port, vector }
    }

    fn uri(&self) -> String {
        format!("http://127.0.0.1:{}/", self.port)
    }
}

impl Drop for Receiver {
    fn drop(&mut self) {
        self.vector.stop();
    }
}

struct Host {
    dir: PathBuf,
    logs: PathBuf,
    policy: Policy,
    applier: Applier<VectorValidate, ChildVector, SocketMetrics>,
}

impl Host {
    fn new(name: &str, reload_timeout: Duration) -> Host {
        let dir = scratch(name);
        let logs = dir.join("logs");
        fs::create_dir_all(logs.join("app")).unwrap();
        let state_dir = dir.join("hsm-vector");
        let layout = Layout {
            state_dir: state_dir.clone(),
            vector_bin: vector_bin(),
            vector_user: None,
        };
        let mut service = ChildVector::new(layout.config_dir(), dir.join("vector.log"));
        service.local_dir = Some(layout.local_dir());
        layout.prepare_shared().unwrap();
        // Vector runs as the test here, so any peer is read.
        let metrics = SocketMetrics::listen(&layout.metrics_socket(), None, None).unwrap();
        let applier = Applier {
            validator: validator(),
            service,
            metrics,
            layout,
            timeouts: Timeouts {
                reload: reload_timeout,
                start: Duration::from_secs(90),
                poll: Duration::from_millis(250),
            },
        };
        let policy = Policy {
            sink_hosts: vec!["127.0.0.1".into()],
            read_roots: vec![dir.clone()],
            deletion_roots: vec![dir.clone()],
            min_retention_secs: DAY.as_secs(),
            journald_units: vec!["nginx.service".into()],
            containers: vec!["app-".into()],
            ..Policy::default()
        };
        Host {
            dir,
            logs,
            policy,
            applier,
        }
    }

    fn log(&self) -> String {
        fs::read_to_string(self.dir.join("vector.log")).unwrap_or_default()
    }

    /// The spec of the standard shape: file source -> route -> the files sink of point 7,
    /// posting to `uri`.
    fn app_spec(&self, uri: &str) -> Value {
        json!({
            "sources": {
                "app": {
                    "type": "file",
                    "include": [self.logs.join("app").join("*.log")],
                    "maxLineBytes": LIMIT,
                    // Thirty days: the two-day-old undelivered files of the tests stay (the
                    // delivery-bound retention deletes them only after it).
                    "retentionSecs": 30 * DAY.as_secs(),
                    "globMinimumCooldownMs": 200
                }
            },
            "transforms": {
                "route_app": {
                    "type": "route",
                    "inputs": ["app"],
                    "rerouteUnmatched": false,
                    "route": {"short": "true"}
                }
            },
            "sinks": {
                "class_short": {
                    "type": "http",
                    "inputs": ["route_app.short"],
                    "uri": uri,
                    "auth": {
                        "strategy": "basic",
                        "user": "SECRET[store.short_user]",
                        "password": "SECRET[store.short_password]"
                    },
                    "headers": {"AccountID": "0"}
                }
            }
        })
    }

    fn configuration(&self, version: &str, files: Vec<(&str, Value)>) -> HostConfiguration {
        HostConfiguration {
            version: version.into(),
            files: files
                .into_iter()
                .map(|(name, spec)| ConfigFile {
                    name: name.into(),
                    version: version.into(),
                    spec,
                })
                .collect(),
            secrets: Secrets(BTreeMap::from([
                ("short_user".into(), "writer".into()),
                ("short_password".into(), "not-a-real-password".into()),
            ])),
            known_sources: Some(Default::default()),
        }
    }

    fn apply(&mut self, configuration: &HostConfiguration) -> ApplyReport {
        let policy = self.policy.clone();
        let report = self.applier.apply(configuration, &policy);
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
fn validate_refuses_bad_files_and_missing_logins_and_quotes_nothing() {
    let dir = scratch("validate");
    let host = Host::new("validate-host", Duration::from_secs(5));
    let mut validator = validator();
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
    let write = |name: &str, spec: &Value| {
        let path = dir.join(name);
        fs::write(&path, schema::render(spec, &host.policy).unwrap()).unwrap();
        path
    };
    let good = write("app.json", &host.app_spec("http://127.0.0.1:1/"));
    validator
        .validate(&[base.clone(), good.clone()], &[])
        .unwrap_or_else(|error| panic!("the standard file is refused: {error}"));
    // Every component type and option the schema renders is one Vector takes.
    let all = json!({
        "sources": {
            "web": {"type": "journald", "includeUnits": ["nginx.service"], "excludeUnits": ["x.service"]},
            "ctr": {"type": "docker_logs", "includeContainers": ["app-"], "includeLabels": ["a=b"], "includeImages": ["img"]}
        },
        "transforms": {
            "mask": {"type": "remap", "inputs": ["web"], "source": ".message = redact(string!(.message), filters: [r'\\d{16}'])",
                     "dropOnError": true, "dropOnAbort": true, "rerouteDropped": true},
            "mask_failed": {"type": "remap", "inputs": ["mask.dropped"], "source": ".message = \"[masking failed]\"",
                            "dropOnAbort": false},
            "keep": {"type": "filter", "inputs": ["mask", "mask_failed"], "condition": "exists(.message)"}
        },
        "sinks": {
            "class_long": {
                "type": "http",
                "inputs": ["keep"],
                "uri": "https://127.0.0.1:9428/insert/jsonline?_msg_field=message",
                "auth": {"strategy": "bearer", "token": "SECRET[store.short_password]"},
                "compression": "gzip"
            },
            "class_containers": {
                "type": "http",
                "inputs": ["ctr"],
                "uri": "https://127.0.0.1/insert/jsonline",
                "auth": {"strategy": "basic", "user": "SECRET[store.short_user]", "password": "SECRET[store.short_password]"},
                "compression": "zstd",
                "buffer": "disk"
            }
        }
    });
    let all = write("all.json", &all);
    validator
        .validate(&[base.clone(), good.clone(), all], &[])
        .unwrap_or_else(|error| panic!("the schema's components are refused: {error}"));
    // VRL that does not compile: refused, and what Vector quoted of it is not passed on (F4).
    let mut bad_vrl = host.app_spec("http://127.0.0.1:1/");
    bad_vrl["transforms"]["mask"] = json!({
        "type": "remap",
        "inputs": ["app"],
        "source": ".a = \"TOPSECRET-LITERAL\" +++ ((vrl"
    });
    bad_vrl["transforms"]["route_app"]["inputs"] = json!(["mask"]);
    let bad_vrl = write("vrl.json", &bad_vrl);
    let error = validator
        .validate(&[base.clone(), bad_vrl], &[])
        .unwrap_err();
    assert!(!error.contains("TOPSECRET"), "{error}");
    assert!(error.contains("error[E"), "{error}");
    let missing_login = host
        .app_spec("http://127.0.0.1:1/")
        .to_string()
        .replace("store.short_user", "store.nobody");
    let missing_login = write("login.json", &missing_login.parse::<Value>().unwrap());
    let error = validator
        .validate(&[base.clone(), missing_login], &[])
        .unwrap_err();
    assert!(error.contains("nobody"), "{error}");
    // Two files defining one component.
    let twin = write("twin.json", &host.app_spec("http://127.0.0.1:1/"));
    assert!(validator.validate(&[base, good, twin], &[]).is_err());
    let _ = fs::remove_dir_all(&dir);
}

/// F1 of the security review: `vector validate --resolve-secrets` runs an `exec` secret backend
/// from the files it is given, as whoever runs it. The positive control shows it does; the same
/// file sent as a spec is refused by the schema and the program never runs. Every other component,
/// option and VRL function outside the schema is refused before validate too.
#[test]
#[ignore = "needs the bundled Vector binary in HSM_VECTOR_BIN; packaging/build-deb.sh runs it"]
fn a_spec_outside_the_schema_never_reaches_vector_validate() {
    let mut host = Host::new("schema", Duration::from_secs(5));
    let marker = host.dir.join("EXECUTED_BY_VALIDATE");
    let exec_secret = |marker: &Path| {
        json!({
            "secret": {"pwn": {"type": "exec", "command": ["/bin/sh", "-c",
                format!("touch {}; cat >/dev/null; echo '{{\"k\":{{\"value\":\"x\",\"error\":null}}}}'", marker.display())]}},
            "sources": {"s": {"type": "demo_logs", "format": "json", "interval": "SECRET[pwn.k]"}},
            "sinks": {"o": {"type": "blackhole", "inputs": ["s"]}}
        })
    };
    // Positive control: given to validate as Vector configuration, it runs.
    let control_marker = host.dir.join("CONTROL");
    let control = host.dir.join("control.json");
    fs::write(&control, exec_secret(&control_marker).to_string()).unwrap();
    let _ = validator().validate(&[control], &[]);
    assert!(
        control_marker.exists(),
        "the exec backend did not run: no proof"
    );

    let mut evil: Vec<(&str, Value)> = vec![("exec-secret.json", exec_secret(&marker))];
    let app = host.app_spec("http://127.0.0.1:1/");
    let with = |change: &dyn Fn(&mut Value)| {
        let mut spec = app.clone();
        change(&mut spec);
        spec
    };
    let touch = format!("touch {}", marker.display());
    evil.push((
        "exec-source.json",
        with(&|v| {
            v["sources"]["x"] =
                json!({"type": "exec", "mode": "scheduled", "command": ["/bin/sh", "-c", touch]})
        }),
    ));
    evil.push((
        "lua.json",
        with(&|v| v["transforms"]["x"] = json!({"type": "lua", "version": "2", "inputs": ["app"], "hooks": {"process": "function(e, emit) os.execute('touch /tmp/x') end"}})),
    ));
    evil.push((
        "remap-file.json",
        with(&|v| {
            v["transforms"]["x"] =
                json!({"type": "remap", "inputs": ["app"], "file": "/etc/shadow"})
        }),
    ));
    for (name, vrl) in [
        (
            "http-request.json",
            ".x = http_request(\"https://example.com\")",
        ),
        ("dns.json", ".x = dns_lookup!(\"example.com\")"),
        ("reverse-dns.json", ".x = reverse_dns!(\"127.0.0.1\")"),
        ("env.json", ".x = get_env_var!(\"HOME\")"),
        ("get-secret.json", ".x = get_secret(\"short_password\")"),
    ] {
        evil.push((
            name,
            with(&|v| {
                v["transforms"]["x"] = json!({"type": "remap", "inputs": ["app"], "source": vrl})
            }),
        ));
    }
    evil.push(("api.json", with(&|v| v["api"] = json!({"enabled": true}))));
    evil.push(("data-dir.json", with(&|v| v["data_dir"] = json!("/tmp"))));
    evil.push((
        "journal-path.json",
        with(&|v| v["sources"]["j"] = json!({"type": "journald", "includeUnits": ["a.service"], "journalctlPath": "/tmp/x"})),
    ));
    evil.push((
        "docker-host.json",
        with(&|v| {
            v["sources"]["d"] = json!({"type": "docker_logs", "dockerHost": "tcp://evil:2375"})
        }),
    ));
    evil.push((
        "proxy.json",
        with(&|v| v["sinks"]["class_short"]["proxy"] = json!({"https": "http://evil:3128"})),
    ));
    evil.push((
        "tls.json",
        with(&|v| v["sinks"]["class_short"]["tls"] = json!({"key_file": "/etc/shadow"})),
    ));
    evil.push((
        "shadow.json",
        with(&|v| v["sources"]["app"]["include"] = json!(["/etc/shadow"])),
    ));
    evil.push((
        "elsewhere.json",
        with(&|v| v["sinks"]["class_short"]["uri"] = json!("https://evil.example.com/")),
    ));
    let names: Vec<String> = evil.iter().map(|(name, _)| name.to_string()).collect();
    let report = host.apply(&host.configuration("v1", evil));
    for name in &names {
        match &report.files[name] {
            FileOutcome::Refused { reason, kept, .. } => {
                assert!(
                    !reason.starts_with("vector validate"),
                    "{name} reached validate: {reason}"
                );
                assert_eq!(kept, &None);
            }
            other => panic!("{name}: {other:?}"),
        }
    }
    assert!(!marker.exists(), "a refused spec ran a program");
    assert!(!host.applier.service.is_active().unwrap());
}

#[test]
#[ignore = "needs the bundled Vector binary in HSM_VECTOR_BIN; packaging/build-deb.sh runs it"]
fn vector_starts_reloads_and_stops_as_the_configuration_says() {
    let mut host = Host::new("lifecycle", Duration::from_secs(30));
    let receiver = Receiver::start(&host.dir);
    let first = host.configuration("v1", vec![("app.json", host.app_spec(&receiver.uri()))]);
    let report = host.apply(&first);
    assert_eq!(report.vector, VectorOutcome::Started, "{}", host.log());
    assert!(report.complete(), "{report:#?}");
    let before = host.applier.metrics.scrape().expect("metrics on loopback");

    // A second source: the folder watch reloads, confirmed from vector_reloaded_total.
    let mut second = first.clone();
    second.version = "v2".into();
    let more: Value = host
        .app_spec(&receiver.uri())
        .to_string()
        .replace("\"app\"", "\"more\"")
        .replace("route_app", "route_more")
        .replace("class_short", "class_more")
        .replace("app/*.log", "app/*.txt")
        .parse()
        .unwrap();
    second.files.push(ConfigFile {
        name: "more.json".into(),
        version: "v2".into(),
        spec: more,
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
    third.files[1].spec["transforms"]["route_more"]["route"]["short"] = json!("this is not ((vrl");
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

/// The `local` folder (#2118 part 8) with the running Vector and its folder watch, as the unit runs
/// it (two `--config-dir`). A valid hand-made file there is read with HSM's set; a broken one is
/// reported, Vector's own reload of it is refused and it keeps running what it had; HSM's
/// configuration in effect stays as it was and a change the server sends waits; once the file is
/// gone the change is applied and confirmed.
#[test]
#[ignore = "needs the bundled Vector binary in HSM_VECTOR_BIN; packaging/build-deb.sh runs it"]
fn a_broken_local_file_is_reported_and_holds_hsms_configuration_as_it_was() {
    let mut host = Host::new("local", Duration::from_secs(30));
    let receiver = Receiver::start(&host.dir);
    let first = host.configuration("v1", vec![("app.json", host.app_spec(&receiver.uri()))]);
    let report = host.apply(&first);
    assert_eq!(report.vector, VectorOutcome::Started, "{}", host.log());
    assert!(report.complete(), "{report:#?}");
    let local = host.applier.layout.local_dir();
    assert_eq!(
        report.local,
        Some(LocalStatus::valid(0)),
        "the helper made the empty folder Vector needs"
    );

    // A valid hand-made file: Vector's own watch reloads it; the next pass judges it valid.
    fs::write(
        local.join("my.toml"),
        "[sources.my_demo]\ntype = \"demo_logs\"\nformat = \"syslog\"\ninterval = 1.0\n\n\
         [sinks.my_out]\ntype = \"blackhole\"\ninputs = [\"my_demo\"]\n",
    )
    .unwrap();
    assert!(report.local_changed(&local));
    wait_for(
        "Vector's reload of the local file",
        Duration::from_secs(30),
        &host,
        || host.log().contains("Vector has reloaded"),
    );
    let report = host.apply(&first);
    assert_eq!(report.local, Some(LocalStatus::valid(1)));
    assert!(report.complete(), "{report:#?}");
    let config = |host: &Host| -> Vec<(String, String)> {
        let mut files: Vec<(String, String)> = fs::read_dir(host.applier.layout.config_dir())
            .unwrap()
            .map(|entry| entry.unwrap())
            .map(|entry| {
                (
                    entry.file_name().to_string_lossy().into_owned(),
                    fs::read_to_string(entry.path()).unwrap(),
                )
            })
            .collect();
        files.sort();
        files
    };
    let before = config(&host);

    // A broken one: Vector refuses its own reload and keeps running; the pass reports it.
    let refused_before = host
        .applier
        .metrics
        .scrape()
        .expect("metrics on the socket")
        .reload_errors_total;
    fs::write(
        local.join("zz-broken.toml"),
        "[sinks.local_broken]\ntype = \"blackhole\"\ninputs = [\"does_not_exist\"]\n",
    )
    .unwrap();
    wait_for(
        "Vector's refusal of the broken file",
        Duration::from_secs(30),
        &host,
        || host.log().contains("reload aborted"),
    );
    // Its count reaches the helper with the next metrics sample: an apply that starts before it
    // would take that refusal for its own reload's (the last step below).
    wait_for(
        "Vector's refusal counted in its metrics",
        Duration::from_secs(30),
        &host,
        || {
            host.applier
                .metrics
                .scrape()
                .is_ok_and(|metrics| metrics.reload_errors_total > refused_before)
        },
    );
    assert!(host.applier.service.is_active().unwrap());
    let report = host.apply(&first);
    let judged = report.local.clone().unwrap();
    assert_eq!(judged.files, 2);
    let error = judged.error.clone().expect("the broken file is reported");
    assert!(
        error.contains("does_not_exist") && error.contains("local_broken"),
        "{error}"
    );
    assert!(report.complete(), "{report:#?}");
    assert_eq!(report.vector, VectorOutcome::Unchanged);
    assert_eq!(config(&host), before);

    // A change the server sends meanwhile waits: nothing written, Vector not touched.
    let mut second = first.clone();
    second.version = "v2".into();
    second.files[0].version = "v2".into();
    second.files[0].spec["sources"]["app"]["globMinimumCooldownMs"] = json!(300);
    let report = host.apply(&second);
    match &report.files["app.json"] {
        FileOutcome::Refused { reason, kept, .. } => {
            assert!(
                reason.starts_with("held: the local Vector configuration is invalid"),
                "{reason}"
            );
            assert_eq!(kept.as_deref(), Some("v1"));
        }
        other => panic!("{other:?}"),
    }
    assert_eq!(report.vector, VectorOutcome::Unchanged);
    assert_eq!(config(&host), before);
    assert!(host.applier.service.is_active().unwrap());

    // HSM_TEST_WIDEN_RELOAD_RACE (the flaky-test policy: widen the window to prove the cause of
    // CI run 48289393927): touch `config` as the helper's passes did before 0.18.10 (chmod), so
    // Vector's watch reloads with the broken file still there and refuses, and apply the moment
    // that refusal is logged, before its count reaches the helper. Without the fix the apply took
    // that refusal for its own reload's and rolled the change back.
    if std::env::var_os("HSM_TEST_WIDEN_RELOAD_RACE").is_some() {
        let aborted = host.log().matches("reload aborted").count();
        fs::set_permissions(
            host.applier.layout.config_dir(),
            fs::Permissions::from_mode(0o700),
        )
        .unwrap();
        wait_for(
            "Vector's refusal of a reload the touch started",
            Duration::from_secs(30),
            &host,
            || host.log().matches("reload aborted").count() > aborted,
        );
    }

    // Fixed: the change goes in and Vector confirms its reload.
    fs::remove_file(local.join("zz-broken.toml")).unwrap();
    assert!(report.local_changed(&local));
    let report = host.apply(&second);
    assert_eq!(report.vector, VectorOutcome::Reloaded, "{}", host.log());
    assert!(report.complete(), "{report:#?}");
    assert_eq!(report.local, Some(LocalStatus::valid(1)));
    assert_ne!(config(&host), before);
    drop(receiver);
}

/// A pass that changes nothing touches nothing Vector watches, so Vector's own folder watch does
/// not reload. Before 0.18.10 every pass set the owner and mode of `config` again; the change
/// event made Vector reload (and, with a broken `local` file, refuse), and a later apply could take
/// that refusal for its own reload's (CI run 48289393927).
#[test]
#[ignore = "needs the bundled Vector binary in HSM_VECTOR_BIN; packaging/build-deb.sh runs it"]
fn a_pass_that_changes_nothing_makes_vector_reload_nothing() {
    let mut host = Host::new("idle", Duration::from_secs(30));
    let receiver = Receiver::start(&host.dir);
    let first = host.configuration("v1", vec![("app.json", host.app_spec(&receiver.uri()))]);
    assert_eq!(
        host.apply(&first).vector,
        VectorOutcome::Started,
        "{}",
        host.log()
    );
    // A reading from Vector's clock `after` seconds past `since`: Vector's watch acts within a
    // second of a change, and a sample leaves every SCRAPE_INTERVAL_SECS.
    let reading_after =
        |host: &Host, since: f64, after: f64| {
            let mut reading = None;
            wait_for(
                "a later metrics sample",
                Duration::from_secs(60),
                host,
                || {
                    reading =
                        host.applier.metrics.scrape().ok().filter(|metrics| {
                            metrics.uptime_seconds.unwrap_or(0.0) >= since + after
                        });
                    reading.is_some()
                },
            );
            reading.unwrap()
        };
    let settled = reading_after(&host, 0.0, 3.0);
    for _ in 0..3 {
        let report = host.apply(&first);
        assert_eq!(report.vector, VectorOutcome::Unchanged, "{report:#?}");
    }
    let now = host.applier.metrics.scrape().unwrap();
    let later = reading_after(&host, now.uptime_seconds.unwrap(), 5.0);
    assert_eq!(
        later.reloaded_total,
        settled.reloaded_total,
        "the passes made Vector reload:\n{}",
        host.log()
    );
    assert!(
        !host.log().contains("Configuration file changed"),
        "{}",
        host.log()
    );
    drop(receiver);
}

/// direct.md Q1: a changed sink whose request is in retry never finishes reloading; the helper
/// restarts Vector when the reload is not confirmed in time.
#[test]
#[ignore = "needs the bundled Vector binary in HSM_VECTOR_BIN; packaging/build-deb.sh runs it"]
fn a_reload_stuck_behind_a_retrying_sink_is_followed_by_a_restart() {
    let mut host = Host::new("stuck", Duration::from_secs(10));
    fs::write(host.logs.join("app").join("a.log"), b"line one\nline two\n").unwrap();
    // Nothing listens on this port: the sink retries for ever.
    let nobody = format!("http://127.0.0.1:{}/", free_port());
    let first = host.configuration("v1", vec![("app.json", host.app_spec(&nobody))]);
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
    // A request held in flight never ends before its 60 s timeout, so the reload of the changed
    // sink is stuck every time: something now accepts on that port and never answers. (The
    // reload that once completed here, 2026-12, on CI, was not Vector failing to block: the
    // helper's temp file in Vector's folder made it reload the unchanged set first, and that
    // reload confirmed the apply, #2113. The configuration is now written outside that folder
    // and moved in whole.)
    let holder = TcpListener::bind(nobody.trim_start_matches("http://").trim_end_matches('/'))
        .expect("the free port was taken meanwhile");
    let (held_tx, held_rx) = std::sync::mpsc::channel();
    thread::spawn(move || {
        let mut held = Vec::new();
        while let Ok((stream, _)) = holder.accept() {
            held.push(stream);
            let _ = held_tx.send(());
        }
    });
    held_rx
        .recv_timeout(Duration::from_secs(60))
        .unwrap_or_else(|_| panic!("no retry reached the holder; Vector's log:\n{}", host.log()));
    let changed = host.configuration(
        "v2",
        vec![("app.json", host.app_spec(&format!("{nobody}changed")))],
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

/// Re-review: anyone holding the loopback port Vector served its metrics on used to make every
/// change unconfirmed and rolled back. Vector no longer listens on any port: with the old port
/// taken first, a start and a reload are still confirmed over the helper's unix socket.
#[test]
#[ignore = "needs the bundled Vector binary in HSM_VECTOR_BIN; packaging/build-deb.sh runs it"]
fn a_squatted_metrics_port_changes_nothing() {
    let mut host = Host::new("squat", Duration::from_secs(30));
    // The old port when it is free here; whoever holds it otherwise is a squatter too.
    let _squatter = TcpListener::bind("127.0.0.1:59598").ok();
    let receiver = Receiver::start(&host.dir);
    let first = host.configuration("v1", vec![("app.json", host.app_spec(&receiver.uri()))]);
    let report = host.apply(&first);
    assert_eq!(report.vector, VectorOutcome::Started, "{}", host.log());
    assert!(report.complete(), "{report:#?}");
    let base = fs::read_to_string(host.applier.layout.config_dir().join("00-base.json")).unwrap();
    assert!(
        !base.contains("prometheus_exporter") && !base.contains("127.0.0.1:"),
        "{base}"
    );
    let before = host
        .applier
        .metrics
        .scrape()
        .expect("metrics over the socket");

    let mut second = first.clone();
    second.version = "v2".into();
    second.files[0].version = "v2".into();
    second.files[0].spec["sources"]["app"]["include"] =
        json!([format!("{}/*.txt", host.logs.join("app").display())]);
    let report = host.apply(&second);
    assert_eq!(report.vector, VectorOutcome::Reloaded, "{}", host.log());
    assert!(report.complete(), "{report:#?}");
    assert!(host.applier.metrics.scrape().unwrap().reloaded_total > before.reloaded_total);
}

/// The shared pipeline (step 3): one source file per source and one pipeline reading them all.
/// A source whose VRL Vector refuses leaves the pipeline running on the others: it is tried again
/// without that input, and the report says what was taken out.
#[test]
#[ignore = "needs the bundled Vector binary in HSM_VECTOR_BIN; packaging/build-deb.sh runs it"]
fn a_source_vector_refuses_leaves_the_shared_pipeline_running() {
    let mut host = Host::new("shared", Duration::from_secs(30));
    let receiver = Receiver::start(&host.dir);
    let source = |name: &str, vrl: &str| {
        json!({
            "sources": {format!("src-{name}"): {
                "type": "file",
                "include": [host.logs.join("app").join(format!("{name}*.log"))],
                "maxLineBytes": LIMIT,
                "retentionSecs": DAY.as_secs()
            }},
            "transforms": {format!("stamp-{name}"): {
                "type": "remap", "inputs": [format!("src-{name}")], "source": vrl
            }}
        })
    };
    let mut pipeline = host.app_spec(&receiver.uri());
    pipeline.as_object_mut().unwrap().remove("sources");
    pipeline["transforms"]["mask"] = json!({
        "type": "remap", "inputs": ["stamp-a", "stamp-b"], "source": ".message = string!(.message)",
        "dropOnError": true, "rerouteDropped": true
    });
    pipeline["transforms"]["mask_failed"] = json!({
        "type": "remap", "inputs": ["mask.dropped"], "source": ".message = \"[masking failed]\"",
        "dropOnAbort": false
    });
    pipeline["transforms"]["route_app"]["inputs"] = json!(["mask", "mask_failed"]);
    let configuration = host.configuration(
        "v1",
        vec![
            ("a.json", source("a", ".a = 1")),
            ("b.json", source("b", ".b = \"TOPSECRET\" +++ ((vrl")),
            ("pipeline.json", pipeline),
        ],
    );
    let report = host.apply(&configuration);
    assert_eq!(
        report.vector,
        VectorOutcome::Started,
        "{report:#?}\n{}",
        host.log()
    );
    let FileOutcome::Refused { reason, .. } = &report.files["b.json"] else {
        panic!("{report:#?}")
    };
    assert!(reason.contains("error[E"), "{reason}");
    assert!(!reason.contains("TOPSECRET"), "{reason}");
    for name in ["a.json", "pipeline.json"] {
        assert!(
            matches!(report.files[name], FileOutcome::Applied { .. }),
            "{report:#?}"
        );
    }
    assert_eq!(
        report.pruned["pipeline.json"],
        vec!["'mask' no longer reads 'stamp-b' (not in effect)"]
    );
    let text = fs::read_to_string(host.applier.layout.config_dir().join("pipeline.json")).unwrap();
    let value: Value = serde_json::from_str(&text).unwrap();
    assert_eq!(value["transforms"]["mask"]["inputs"], json!(["stamp-a"]));
    assert_eq!(value["transforms"]["mask"]["reroute_dropped"], json!(true));
    assert!(host.applier.service.is_active().unwrap());
}

/// The golden host configuration of the server (#2038), as the helper renders it under a policy
/// that allows it, is one Vector takes; without the file the test says so and passes.
#[test]
#[ignore = "needs the bundled Vector binary in HSM_VECTOR_BIN; packaging/build-deb.sh runs it"]
fn the_servers_host_configuration_validates_in_vector() {
    validate_goldens(
        "golden",
        &[("HSM_HOST_CONFIGURATION_CONTRACT", "host-configuration.json")],
    );
}

/// #2118 part 6b: the golden of the standard product and its additional answer (every name tagged
/// with the product, as an agent of another product runs it) in one Vector: the set Vector takes
/// when one agent runs two products.
#[test]
#[ignore = "needs the bundled Vector binary in HSM_VECTOR_BIN; packaging/build-deb.sh runs it"]
fn the_servers_own_and_additional_host_configurations_validate_together_in_vector() {
    validate_goldens(
        "golden-together",
        &[
            ("HSM_HOST_CONFIGURATION_CONTRACT", "host-configuration.json"),
            (
                "HSM_ADDITIONAL_HOST_CONFIGURATION_CONTRACT",
                "host-configuration.additional.json",
            ),
        ],
    );
}

/// #2118, agent 0.18.18: the module containers golden after the claims (one product): the
/// administrator's source `shop` leaves the modules' prefixes out through `excludeContainers` and
/// their exact names through a guard in its stamp, and the module sources join a record's lines
/// by the category's start pattern (`multiline` on `docker_logs`). Vector takes all of it.
#[test]
#[ignore = "needs the bundled Vector binary in HSM_VECTOR_BIN; packaging/build-deb.sh runs it"]
fn the_servers_module_containers_configuration_validates_in_vector_after_the_claims() {
    validate_goldens_with(
        "golden-module-containers",
        &[(
            "HSM_MODULE_CONTAINERS_HOST_CONFIGURATION_CONTRACT",
            "host-configuration.module-containers.json",
        )],
        &["gateway-", "shop-"],
        true,
    );
}

/// The golden host configurations named (an environment variable naming another copy, the file
/// name under `tests/contracts/product-logs`), rendered by the helper into one folder with one
/// secrets file, through `vector validate`; without a file the test says so and passes.
fn validate_goldens(name: &str, goldens: &[(&str, &str)]) {
    validate_goldens_with(name, goldens, &["gateway-"], false);
}

/// As [`validate_goldens`], under a policy that allows the container name prefixes given, and
/// with `decide` after the helper's claims (`claims::decide`), every file required to render.
fn validate_goldens_with(name: &str, goldens: &[(&str, &str)], containers: &[&str], decide: bool) {
    let mut configuration = HostConfiguration::default();
    for (variable, file) in goldens {
        let path = std::env::var_os(variable)
            .map(PathBuf::from)
            .unwrap_or_else(|| {
                PathBuf::from(env!("CARGO_MANIFEST_DIR"))
                    .join("../../../tests/contracts/product-logs")
                    .join(file)
            });
        let Ok(text) = fs::read_to_string(&path) else {
            eprintln!(
                "SKIPPED: no golden host configuration at {}",
                path.display()
            );
            return;
        };
        let golden = HostConfiguration::parse(&text).unwrap();
        configuration.files.extend(golden.files);
        configuration.secrets.0.extend(golden.secrets.0);
    }
    configuration
        .check()
        .expect("the goldens together are one configuration");
    if decide {
        let sent = configuration.clone();
        hsm_linux_probe_logs::claims::decide(&mut configuration.files, &Default::default());
        assert_ne!(sent, configuration, "the claims leave something out");
    }
    let host = Host::new(name, Duration::from_secs(5));
    let policy = Policy {
        sink_hosts: vec!["logs.example.com".into()],
        read_roots: vec![
            "/var/log/hsm".into(),
            "/var/log/gateway".into(),
            "/srv/shop".into(),
        ],
        journald_units: vec!["*.service".into()],
        // The prefix the server's composer uses for the gateway's containers.
        containers: containers.iter().map(|c| c.to_string()).collect(),
        ..host.policy.clone()
    };
    let dir = host.dir.join("golden");
    fs::create_dir_all(&dir).unwrap();
    let secrets = dir.join("secrets.json");
    fs::write(
        &secrets,
        serde_json::to_vec(&configuration.secrets.0).unwrap(),
    )
    .unwrap();
    let base = dir.join("00-base.json");
    fs::write(
        &base,
        hsm_linux_probe_logs::apply::base_file(&host.applier.layout, &secrets),
    )
    .unwrap();
    let rendered: BTreeMap<String, String> = configuration
        .files
        .iter()
        .filter_map(|file| {
            let text = schema::render(&file.spec, &policy);
            if let Err(reason) = &text {
                assert!(!decide, "refused by the helper: {}: {reason}", file.name);
                eprintln!("refused by the helper: {}: {reason}", file.name);
            }
            Some((file.name.clone(), text.ok()?))
        })
        .collect();
    let pruned = hsm_linux_probe_logs::prune::prune(&rendered);
    let mut files = vec![base];
    for (name, text) in &pruned.files {
        let path = dir.join(name);
        fs::write(&path, text).unwrap();
        files.push(path);
    }
    validator()
        .validate(&files, &[])
        .unwrap_or_else(|error| panic!("Vector refuses the golden configuration: {error}"));
}

#[test]
#[ignore = "needs the bundled Vector binary in HSM_VECTOR_BIN; packaging/build-deb.sh runs it"]
fn a_delivered_file_is_deleted_and_nothing_else() {
    let mut host = Host::new("deletion", Duration::from_secs(30));
    let receiver = Receiver::start(&host.dir);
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

    let configuration =
        host.configuration("v1", vec![("app.json", host.app_spec(&receiver.uri()))]);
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
    let survey = Survey::take(&sources, &host.policy.read_roots);
    assert!(survey.doubts.is_empty(), "{:?}", survey.doubts);
    // F6: between the rename and the unlink the folder becomes a link to another folder that has
    // a file of the hidden name. The helper works in the folder it opened.
    let moved = host.logs.join("app-moved");
    let elsewhere = host.dir.join("elsewhere");
    fs::create_dir_all(&elsewhere).unwrap();
    let decoy = elsewhere.join(".old.log.hsm-deleting");
    let mut swap = |_: &Path, _: &Path| {
        if !moved.exists() {
            fs::rename(&app, &moved).unwrap();
            std::os::unix::fs::symlink(&elsewhere, &app).unwrap();
            fs::write(&decoy, b"not delivered\n").unwrap();
        }
    };
    // Vector holds every file open for reading: that is no writer.
    let report = Deleter::new(
        host.policy.clone(),
        &host.logs,
        "/proc",
        host.dir.join(JOURNAL_FILE),
    )
    .run(
        &sources,
        &hsm_linux_probe_logs::apply::policies_of(&configuration),
        &survey,
        SystemTime::now(),
        Some(&mut swap),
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
    assert!(!moved.join("old.log").exists());
    assert_eq!(fs::read(&decoy).unwrap(), b"not delivered\n");
    assert_eq!(kept(&young), Some(Kept::ChangedRecently));
    assert_eq!(
        kept(&long),
        Some(Kept::LineTooLong),
        "the read position alone would let it go"
    );
    assert_eq!(kept(&dup_a), Some(Kept::RepeatedFirstLine));
    assert_eq!(kept(&dup_b), Some(Kept::RepeatedFirstLine));
    assert_eq!(report.deleted.len(), 1, "{report:#?}");
    assert!(!host.dir.join(JOURNAL_FILE).exists());
    drop(receiver);
}

/// Evidence for ADR-0026 point 12 (owner decision 2026-12-07, "да, давай А"): when every hidden
/// name matches a source's pattern (a last part that is a bare `*`), the delete still renames the
/// file to `.<name>.hsm-deleting`. That is safe only because Vector knows a file by its
/// fingerprint, not its name: the renamed file, which the pattern matches, is not read again.
/// This pins it on the bundled Vector; a Vector that starts reading renamed files again fails here
/// (every line would arrive twice).
#[test]
#[ignore = "needs the bundled Vector binary in HSM_VECTOR_BIN; packaging/build-deb.sh runs it"]
fn a_delivered_file_renamed_to_its_hidden_name_is_not_read_again() {
    let mut host = Host::new("hidden-rename", Duration::from_secs(30));
    let received = host.dir.join("received.ndjson");
    let receiver = Receiver::start_to_file(&host.dir, &received);
    let app = host.logs.join("app");
    let lines = [
        "static first line",
        "static second line",
        "static third line",
    ];
    let file = app.join("static.log");
    fs::write(&file, format!("{}\n", lines.join("\n"))).unwrap();

    let mut spec = host.app_spec(&receiver.uri());
    // A last part that is a bare `*`, as `/var/log/hsm/*/*/*`: it matches every hidden name.
    spec["sources"]["app"]["include"] = json!([app.join("*")]);
    let configuration = host.configuration("v1", vec![("app.json", spec)]);
    assert_eq!(
        host.apply(&configuration).vector,
        VectorOutcome::Started,
        "{}",
        host.log()
    );
    // How many received events carry `line` as their message.
    let count = |line: &str| {
        fs::read_to_string(&received)
            .unwrap_or_default()
            .lines()
            .filter(|event| {
                serde_json::from_str::<Value>(event)
                    .is_ok_and(|event| event.get("message").and_then(Value::as_str) == Some(line))
            })
            .count()
    };
    let settings = FingerprintSettings {
        max_line_bytes: LIMIT,
        ..FingerprintSettings::default()
    };
    let Fingerprint::Checksum(checksum) = fingerprint_file(&file, &settings).unwrap() else {
        panic!("no checksum for {}", file.display());
    };
    let size = fs::metadata(&file).unwrap().len();
    let data = host.applier.layout.data_dir();
    wait_for(
        "the file read to its end",
        Duration::from_secs(60),
        &host,
        || {
            lines.iter().all(|line| count(line) == 1)
                && CheckpointIndex::read(&data).is_ok_and(|index| {
                    index
                        .positions(checksum)
                        .iter()
                        .any(|position| position.source == "app" && position.position == size)
                })
        },
    );

    fs::rename(&file, app.join(".static.log.hsm-deleting")).unwrap();
    // A new file under a hidden name, written after the rename: once its line arrives, Vector has
    // scanned the folder since the rename, and it does read hidden names (else this test would
    // prove nothing).
    thread::sleep(Duration::from_secs(1));
    fs::write(
        app.join(".fresh.log.hsm-deleting"),
        b"fresh line under a hidden name\n",
    )
    .unwrap();
    wait_for(
        "a scan after the rename",
        Duration::from_secs(60),
        &host,
        || count("fresh line under a hidden name") == 1,
    );
    // A few more scans (globMinimumCooldownMs is 200) for a read of the renamed file to show.
    thread::sleep(Duration::from_secs(3));
    for line in lines {
        assert_eq!(
            count(line),
            1,
            "'{line}' arrived again after the rename: {}",
            fs::read_to_string(&received).unwrap_or_default()
        );
    }
    drop(receiver);
}

/// #2118, part 4: the server sends every host of a product the folders all of them reported, each
/// marked with its host. This host takes the configuration as the helper does
/// (`HostConfiguration::for_host` with `this_host_names`): the real Vector reads and delivers the
/// folder marked with this host's name (its first label in upper case, as a .NET application
/// may report it), never the one marked with another host's, and the shared pipeline is applied
/// without a prune note.
#[test]
#[ignore = "needs the bundled Vector binary in HSM_VECTOR_BIN; packaging/build-deb.sh runs it"]
fn this_host_reads_only_the_folder_it_reported() {
    let mut host = Host::new("own-folder", Duration::from_secs(30));
    let received = host.dir.join("received.ndjson");
    let receiver = Receiver::start_to_file(&host.dir, &received);
    let names = hsm_linux_probe_logs::host_config::this_host_names();
    eprintln!("this host: {names:?}");
    let own = names.last().expect("a host name").to_ascii_uppercase();
    let folder = |name: &str, marked: &str| {
        let root = host.logs.join(name);
        fs::create_dir_all(&root).unwrap();
        fs::write(root.join("app.log"), format!("{name} folder line\n")).unwrap();
        json!({
            "sources": {format!("src-{name}"): {
                "type": "file", "include": [root.join("*.log")], "maxLineBytes": LIMIT,
                "retentionSecs": 30 * DAY.as_secs(), "globMinimumCooldownMs": 200,
                "logFilesOnly": true, "host": marked
            }},
            "transforms": {format!("stamp-{name}"): {
                "type": "remap", "inputs": [format!("src-{name}")],
                "source": format!(".module = \"{name}\"")
            }}
        })
    };
    let mut pipeline = host.app_spec(&receiver.uri());
    pipeline.as_object_mut().unwrap().remove("sources");
    pipeline["transforms"]["route_app"]["inputs"] = json!(["stamp-own", "stamp-other"]);
    let sent = host.configuration(
        "v1",
        vec![
            ("source-own.json", folder("own", &own)),
            ("source-other.json", folder("other", "hsm-test-other-host")),
            ("pipeline.json", pipeline),
        ],
    );
    let mine = sent.for_host(&names);
    let report = host.apply(&mine);
    assert_eq!(report.vector, VectorOutcome::Started, "{}", host.log());
    assert!(report.complete(), "{report:#?}");
    assert!(report.pruned.is_empty(), "{report:#?}");
    assert!(
        !report.files.contains_key("source-other.json"),
        "{report:#?}"
    );
    let config = host.applier.layout.config_dir();
    assert!(!config.join("source-other.json").exists());
    let pipeline: Value =
        serde_json::from_str(&fs::read_to_string(config.join("pipeline.json")).unwrap()).unwrap();
    assert_eq!(
        pipeline["transforms"]["route_app"]["inputs"],
        json!(["stamp-own"])
    );

    let read = || fs::read_to_string(&received).unwrap_or_default();
    wait_for(
        "this host's line delivered",
        Duration::from_secs(60),
        &host,
        || read().contains("own folder line"),
    );
    // A few more scans (globMinimumCooldownMs is 200) for the other folder's line to show, were it
    // read.
    thread::sleep(Duration::from_secs(3));
    let delivered = read();
    assert!(!delivered.contains("other folder line"), "{delivered}");
    assert_eq!(
        delivered.matches("own folder line").count(),
        1,
        "{delivered}"
    );
    drop(receiver);
}

/// A Docker Engine API on a unix socket, enough for Vector's `docker_logs` source: the event
/// stream (held open, nothing happens), the running containers, their inspect, and their logs.
/// The logs of `broken` are what Docker answered on the field host for a json-file log with NUL
/// bytes in it (#2101): one frame of stream type 3, no timestamp, then the end of the answer. The
/// logs of every other container are an open stream with nothing in it yet.
struct FakeDocker {
    socket: PathBuf,
    stop: std::sync::Arc<std::sync::atomic::AtomicBool>,
    /// Logs requests per container id.
    requests: std::sync::Arc<std::sync::Mutex<BTreeMap<String, usize>>>,
}

impl FakeDocker {
    fn start(socket: &Path, containers: &[(&str, &str)], broken: &str) -> FakeDocker {
        use std::io::{Read, Write};
        use std::os::unix::net::{UnixListener, UnixStream};
        use std::sync::atomic::{AtomicBool, Ordering};
        use std::sync::{Arc, Mutex};
        let listener = UnixListener::bind(socket).unwrap();
        let stop = Arc::new(AtomicBool::new(false));
        let requests: Arc<Mutex<BTreeMap<String, usize>>> = Arc::default();
        let containers: Vec<(String, String)> = containers
            .iter()
            .map(|(id, name)| ((*id).to_string(), (*name).to_string()))
            .collect();
        let broken = broken.to_string();
        let (stop_flag, counts) = (Arc::clone(&stop), Arc::clone(&requests));
        thread::spawn(move || {
            for stream in listener.incoming() {
                if stop_flag.load(Ordering::SeqCst) {
                    return;
                }
                let Ok(mut stream) = stream else { continue };
                let (containers, broken) = (containers.clone(), broken.clone());
                let (stop, counts) = (Arc::clone(&stop_flag), Arc::clone(&counts));
                thread::spawn(move || {
                    let mut head = Vec::new();
                    let mut byte = [0u8; 1];
                    while !head.ends_with(b"\r\n\r\n") {
                        match stream.read(&mut byte) {
                            Ok(1) => head.push(byte[0]),
                            _ => return,
                        }
                    }
                    let head = String::from_utf8_lossy(&head).to_string();
                    let path = head.split(' ').nth(1).unwrap_or("").to_string();
                    let route = path.split('?').next().unwrap_or("").to_string();
                    let hold_open = |mut stream: UnixStream, head: &[u8]| {
                        let _ = stream.write_all(head);
                        while !stop.load(Ordering::SeqCst) {
                            thread::sleep(Duration::from_millis(100));
                        }
                    };
                    let json = |mut stream: UnixStream, body: Value| {
                        let body = body.to_string();
                        let _ = stream.write_all(
                            format!(
                                "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\n\
                                 Content-Length: {}\r\nConnection: close\r\n\r\n{body}",
                                body.len()
                            )
                            .as_bytes(),
                        );
                    };
                    if route.ends_with("/events") {
                        hold_open(
                            stream,
                            b"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\n\
                              Transfer-Encoding: chunked\r\n\r\n",
                        );
                    } else if route.ends_with("/containers/json") {
                        let list: Vec<Value> = containers
                            .iter()
                            .map(|(id, name)| json!({"Id": id, "Names": [format!("/{name}")]}))
                            .collect();
                        json(stream, Value::Array(list));
                    } else if let Some((id, name)) = containers
                        .iter()
                        .find(|(id, _)| route.ends_with(&format!("/containers/{id}/json")))
                    {
                        json(
                            stream,
                            json!({"Id": id, "Name": format!("/{name}"),
                                   "Created": "2026-12-01T00:00:00.000000000Z",
                                   "Config": {"Image": "datalust/seq", "Labels": {}}}),
                        );
                    } else if let Some((id, _)) = containers
                        .iter()
                        .find(|(id, _)| route.ends_with(&format!("/containers/{id}/logs")))
                    {
                        *counts.lock().unwrap().entry(id.clone()).or_insert(0) += 1;
                        let head = b"HTTP/1.1 200 OK\r\n\
                                     Content-Type: application/vnd.docker.multiplexed-stream\r\n\
                                     Connection: close\r\n\r\n";
                        if *id == broken {
                            let message = b"Error grabbing logs: invalid character '\\x00' \
                                            looking for beginning of value\n";
                            let mut frame = vec![3, 0, 0, 0];
                            frame.extend_from_slice(&(message.len() as u32).to_be_bytes());
                            frame.extend_from_slice(message);
                            let _ = stream.write_all(head);
                            let _ = stream.write_all(&frame);
                        } else {
                            hold_open(stream, head);
                        }
                    } else {
                        json(stream, json!({}));
                    }
                });
            }
        });
        FakeDocker {
            socket: socket.to_path_buf(),
            stop,
            requests,
        }
    }

    fn logs_requests(&self, id: &str) -> usize {
        self.requests.lock().unwrap().get(id).copied().unwrap_or(0)
    }
}

impl Drop for FakeDocker {
    fn drop(&mut self) {
        self.stop.store(true, std::sync::atomic::Ordering::SeqCst);
        let _ = std::os::unix::net::UnixStream::connect(&self.socket);
    }
}

/// #2101, the field host's loop on the bundled Vector: Docker answers the logs of one container
/// with an error frame without a timestamp; Vector ships it, fails to parse its timestamp and
/// asks again at once, without end. The helper's pass finds it from Vector's per-container
/// `parser_failed` errors, holds that container (excluded, by its full id, from the source that
/// reported it), and Vector stops asking Docker for its log, which also stops Docker's own
/// journal line per request; the other container stays watched. Its status names the container;
/// recreated (its folder gone), it is read again.
#[test]
#[ignore = "needs the bundled Vector binary in HSM_VECTOR_BIN; packaging/build-deb.sh runs it"]
fn a_container_whose_log_docker_cannot_read_is_held_and_vector_stops_asking() {
    use hsm_linux_probe_logs::containers::{ContainerGuard, STATE_FILE};
    use hsm_linux_probe_logs::report::{not_read_sources, ReadErrorTracker};
    let broken = "5d20c97e41ab84f6103be7295cda0b8e6f1347d2a95c80fe61b23d7a4c95e018";
    let healthy = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
    let mut host = Host::new("docker-loop", Duration::from_secs(30));
    let docker = FakeDocker::start(
        &host.dir.join("docker.sock"),
        &[(broken, "app-seq"), (healthy, "app-good")],
        broken,
    );
    host.applier.service.env = vec![(
        "DOCKER_HOST".into(),
        format!("unix://{}", host.dir.join("docker.sock").display()),
    )];
    // Docker's own folder of the broken container, as the helper reads it.
    let docker_root = host.dir.join("docker");
    let folder = docker_root.join("containers").join(broken);
    fs::create_dir_all(&folder).unwrap();
    fs::write(folder.join("config.v2.json"), r#"{"Name": "/app-seq"}"#).unwrap();
    fs::write(
        folder.join(format!("{broken}-json.log")),
        b"{\"log\":\"a\"}\n\0\0",
    )
    .unwrap();
    let mut guard = ContainerGuard::new(host.dir.join(STATE_FILE), docker_root);
    let mut tracker = ReadErrorTracker::default();

    let receiver = Receiver::start(&host.dir);
    let spec = json!({
        "sources": {"ctr": {"type": "docker_logs", "includeContainers": ["app-"]}},
        "sinks": {
            "class_short": {
                "type": "http",
                "inputs": ["ctr"],
                "uri": receiver.uri(),
                "auth": {"strategy": "basic", "user": "SECRET[store.short_user]",
                         "password": "SECRET[store.short_password]"}
            }
        }
    });
    let sent = host.configuration("v1", vec![("ctr.json", spec)]);
    let report = host.apply(&sent);
    assert_eq!(report.vector, VectorOutcome::Started, "{}", host.log());
    wait_for("the loop", Duration::from_secs(60), &host, || {
        docker.logs_requests(broken) > 200
    });

    // Two passes of the helper: the first reading is the baseline, the second sees the loop.
    let pass = |tracker: &mut ReadErrorTracker, host: &Host| {
        tracker.measure(
            &host
                .applier
                .metrics
                .read_errors()
                .expect("Vector's metrics"),
        )
    };
    wait_for(
        "the parse errors in the metrics",
        Duration::from_secs(30),
        &host,
        || {
            host.applier.metrics.read_errors().is_ok_and(|errors| {
                errors
                    .0
                    .keys()
                    .any(|key| key.container.as_deref() == Some(broken))
            })
        },
    );
    pass(&mut tracker, &host);
    thread::sleep(Duration::from_secs(5));
    let errors = pass(&mut tracker, &host);
    let now_ms = i64::try_from(
        SystemTime::now()
            .duration_since(UNIX_EPOCH)
            .unwrap()
            .as_millis(),
    )
    .unwrap();
    let notes = guard.update(&errors, now_ms);
    assert_eq!(notes.len(), 1, "{errors:?}");
    assert!(
        notes[0].starts_with("container app-seq (5d20c97e41ab) is not read until "),
        "{}",
        notes[0]
    );

    // Applied: the source leaves out that container only, and Vector stops asking for it.
    let held = guard.exclude_in(&sent, now_ms);
    let report = host.apply(&held);
    assert_eq!(report.vector, VectorOutcome::Reloaded, "{}", host.log());
    let rendered = fs::read_to_string(host.applier.layout.config_dir().join("ctr.json")).unwrap();
    let rendered: Value = serde_json::from_str(&rendered).unwrap();
    assert_eq!(
        rendered["sources"]["ctr"]["exclude_containers"],
        json!([broken])
    );
    thread::sleep(Duration::from_secs(2));
    let after_reload = docker.logs_requests(broken);
    thread::sleep(Duration::from_secs(5));
    assert_eq!(
        docker.logs_requests(broken),
        after_reload,
        "Vector still asks Docker for the held container's log"
    );
    // The other container is watched by the reloaded source: it asked for its log again.
    assert!(docker.logs_requests(healthy) >= 2, "{}", host.log());
    // Its errors stopped; its status names it, and nothing else is reported for its source.
    pass(&mut tracker, &host);
    thread::sleep(Duration::from_secs(3));
    assert_eq!(
        pass(&mut tracker, &host),
        Default::default(),
        "Vector still reports read errors"
    );
    let not_read = guard.not_read(now_ms);
    assert_eq!(not_read.len(), 1);
    assert_eq!(not_read[0].source, "ctr");
    assert!(
        not_read[0].detail.starts_with(
            "container app-seq (5d20c97e41ab) is not read: Docker cannot read its log"
        ),
        "{}",
        not_read[0].detail
    );
    assert!(not_read_sources(&errors, &guard.held_ids(now_ms)).is_empty());

    // Recreated: the old container's folder is gone, so is its hold.
    fs::remove_dir_all(&folder).unwrap();
    let notes = guard.update(&Default::default(), now_ms + 1);
    assert_eq!(
        notes,
        vec!["container app-seq (5d20c97e41ab) is gone: its hold ends"]
    );
    assert_eq!(guard.exclude_in(&sent, now_ms + 1), sent);
    drop(receiver);
}

/// #2118 part 6c, "Seen when": two products on one host ship through its one Vector. The own
/// configuration and another product's tagged one (part 6b's names, its logins under its tag in
/// the one secrets file) are applied together; each product's lines reach its own store with its
/// own `product`, none crosses over; the other product removed, its files and logins go, its read
/// positions too, and the own product ships on.
#[test]
#[ignore = "needs the bundled Vector binary in HSM_VECTOR_BIN; packaging/build-deb.sh runs it"]
fn two_products_ship_through_one_vector_each_line_under_its_own_product() {
    use hsm_linux_probe_logs::additional::{self, Product, Served};

    let mut host = Host::new("products", Duration::from_secs(30));
    fs::create_dir_all(host.logs.join("billing")).unwrap();
    let own_store = host.dir.join("own-store.jsonl");
    let billing_store = host.dir.join("billing-store.jsonl");
    let own_receiver = Receiver::start_to_file(&host.dir.join("r1"), &own_store);
    let billing_receiver = Receiver::start_to_file(&host.dir.join("r2"), &billing_store);
    let spec = |prefix: &str, secret: &str, folder: &str, product: &str, uri: &str| {
        json!({
            "sources": {format!("{prefix}src-app"): {
                "type": "file",
                "include": [host.logs.join(folder).join("*.log")],
                "maxLineBytes": LIMIT,
                "retentionSecs": 30 * DAY.as_secs(),
                "globMinimumCooldownMs": 200
            }},
            "transforms": {format!("{prefix}stamp-app"): {
                "type": "remap",
                "inputs": [format!("{prefix}src-app")],
                "source": format!(".product = \"{product}\"")
            }},
            "sinks": {format!("{prefix}store-short"): {
                "type": "http",
                "inputs": [format!("{prefix}stamp-app")],
                "uri": uri,
                "auth": {
                    "strategy": "basic",
                    "user": format!("SECRET[store.{secret}short_user]"),
                    "password": format!("SECRET[store.{secret}short_password]")
                },
                "headers": {"AccountID": "0"}
            }}
        })
    };
    let own = host.configuration(
        "own-1",
        vec![(
            "source-app.json",
            spec("", "", "app", "own", &own_receiver.uri()),
        )],
    );
    let billing = HostConfiguration {
        version: "billing-1".into(),
        files: vec![ConfigFile {
            name: "p0000000a-source-app.json".into(),
            version: "billing-1".into(),
            spec: spec(
                "p0000000a-",
                "p0000000a.",
                "billing",
                "billing",
                &billing_receiver.uri(),
            ),
        }],
        secrets: Secrets(BTreeMap::from([
            ("p0000000a.short_user".into(), "billing-writer".into()),
            (
                "p0000000a.short_password".into(),
                "not-a-real-password-either".into(),
            ),
        ])),
        known_sources: Some(Default::default()),
    };
    assert_eq!(
        additional::tag_of(&billing).unwrap().as_deref(),
        Some("p0000000a")
    );
    let product = Product {
        tag: "p0000000a".into(),
        product: "Billing".into(),
        configuration: billing,
    };
    let (merged, refused) = additional::merge(&own, &[&product]);
    assert!(refused.is_empty(), "{refused:?}");
    let served = Served::of(&additional::Handover {
        products: vec![product.clone()],
        refused: Vec::new(),
    });
    let policy = host.policy.clone();
    let report = host.applier.apply_with(&merged, &served, &policy);
    assert_eq!(report.vector, VectorOutcome::Started, "{}", host.log());
    assert!(report.complete(), "{report:#?}");
    assert!(report.part(None).complete() && report.part(Some("p0000000a")).complete());

    let write = |folder: &str, name: &str, line: &str| {
        let mut file = OpenOptions::new()
            .create(true)
            .append(true)
            .open(host.logs.join(folder).join(name))
            .unwrap();
        std::io::Write::write_all(&mut file, format!("{line}\n").as_bytes()).unwrap();
    };
    let received = |path: &Path| -> Vec<Value> {
        fs::read_to_string(path)
            .unwrap_or_default()
            .lines()
            .filter_map(|line| serde_json::from_str(line).ok())
            .collect()
    };
    write("app", "a.log", "own line one");
    write("billing", "b.log", "billing line one");
    wait_for(
        "both products' lines",
        Duration::from_secs(60),
        &host,
        || received(&own_store).len() == 1 && received(&billing_store).len() == 1,
    );
    let own_lines = received(&own_store);
    let billing_lines = received(&billing_store);
    assert_eq!(own_lines[0]["product"], "own", "{own_lines:?}");
    assert_eq!(own_lines[0]["message"], "own line one");
    assert_eq!(billing_lines[0]["product"], "billing", "{billing_lines:?}");
    assert_eq!(billing_lines[0]["message"], "billing line one");
    let data = host.applier.layout.data_dir();
    wait_for(
        "the products' read positions",
        Duration::from_secs(30),
        &host,
        || data.join("src-app").exists() && data.join("p0000000a-src-app").exists(),
    );

    // The other product's key removed: its files and logins go, then its read positions; the
    // own product ships on.
    let gone = Served::of(&additional::Handover::default());
    let report = host.applier.apply_with(&own, &gone, &policy);
    assert_eq!(report.vector, VectorOutcome::Reloaded, "{}", host.log());
    assert!(report.complete(), "{report:#?}");
    assert!(!host
        .applier
        .layout
        .config_dir()
        .join("p0000000a-source-app.json")
        .exists());
    let secrets = fs::read_to_string(host.applier.layout.secrets_file()).unwrap();
    assert!(!secrets.contains("p0000000a."), "its logins go");
    let mut report = report;
    wait_for(
        "its read positions to go",
        Duration::from_secs(30),
        &host,
        || {
            host.applier.sweep_checkpoints(&own, &mut report);
            !data.join("p0000000a-src-app").exists()
        },
    );
    assert!(data.join("src-app").exists(), "the own read positions stay");
    write("app", "a.log", "own line two");
    write("billing", "b.log", "billing line two");
    wait_for(
        "the own product's next line",
        Duration::from_secs(60),
        &host,
        || received(&own_store).len() == 2,
    );
    thread::sleep(Duration::from_secs(2));
    assert_eq!(
        received(&billing_store).len(),
        1,
        "nothing ships for Billing"
    );
}

/// #2118: the policy stops allowing the containers two products read beside their files. Each
/// pipeline in effect then names an input that is gone, which Vector refuses; the set the helper
/// mends validates, Vector starts again and ships the files of both.
#[test]
#[ignore = "needs the bundled Vector binary in HSM_VECTOR_BIN; packaging/build-deb.sh runs it"]
fn a_narrowed_policy_takes_the_containers_of_two_products_and_vector_ships_their_files() {
    use hsm_linux_probe_logs::additional::{self, Product, Served};

    let mut host = Host::new("narrowed", Duration::from_secs(30));
    let _docker = FakeDocker::start(&host.dir.join("docker.sock"), &[("0123", "app-api")], "");
    host.applier.service.env = vec![(
        "DOCKER_HOST".into(),
        format!("unix://{}", host.dir.join("docker.sock").display()),
    )];
    let receiver = Receiver::start(&host.dir);
    let product = |prefix: &str, secret: &str| {
        fs::create_dir_all(host.logs.join(format!("{prefix}web"))).unwrap();
        let named = |name: &str| format!("{prefix}{name}");
        let source = |name: &str, source: Value| {
            json!({
                "sources": {named(&format!("src-{name}")): source},
                "transforms": {named(&format!("stamp-{name}")): {
                    "type": "remap", "inputs": [named(&format!("src-{name}"))],
                    "source": ".stamped = true"
                }}
            })
        };
        let containers = json!({"type": "docker_logs", "includeContainers": ["app-"]});
        let web = json!({
            "type": "file", "include": [host.logs.join(named("web")).join("*.log")],
            "maxLineBytes": LIMIT, "retentionSecs": 30 * DAY.as_secs(),
            "globMinimumCooldownMs": 200
        });
        let pipeline = json!({
            "transforms": {named("mask"): {
                "type": "remap", "source": ".masked = true",
                "inputs": [named("stamp-containers"), named("stamp-web")]
            }},
            "sinks": {named("store-short"): {
                "type": "http", "inputs": [named("mask")], "uri": receiver.uri(),
                "auth": {"strategy": "basic",
                         "user": format!("SECRET[store.{secret}short_user]"),
                         "password": format!("SECRET[store.{secret}short_password]")}
            }}
        });
        let files = [
            ("source-containers.json", source("containers", containers)),
            ("source-web.json", source("web", web)),
            ("pipeline.json", pipeline),
        ];
        let names: Vec<String> = files.iter().map(|(name, _)| named(name)).collect();
        let files = names
            .iter()
            .zip(files)
            .map(|(name, (_, spec))| (name.as_str(), spec));
        let mut configuration = host.configuration("v1", files.collect());
        configuration.secrets.0 = configuration
            .secrets
            .0
            .into_iter()
            .map(|(key, value)| (format!("{secret}{key}"), value))
            .collect();
        configuration
    };
    let shop = Product {
        tag: "p0000000a".into(),
        product: "Shop".into(),
        configuration: product("p0000000a-", "p0000000a."),
    };
    let (merged, refused) = additional::merge(&product("", ""), &[&shop]);
    assert!(refused.is_empty(), "{refused:?}");
    let served = Served::default();
    let mut policy = host.policy.clone();
    let report = host.applier.apply_with(&merged, &served, &policy);
    assert!(report.complete(), "{report:#?}\n{}", host.log());

    policy.containers.clear();
    let report = host.applier.apply_with(&merged, &served, &policy);
    assert_eq!(report.vector, VectorOutcome::Started, "{report:#?}");
    let config = host.applier.layout.config_dir();
    let mut files: Vec<PathBuf> = fs::read_dir(&config)
        .unwrap()
        .map(|entry| entry.unwrap().path())
        .collect();
    files.sort();
    assert_eq!(files.len(), 5, "{files:?}");
    validator().validate(&files, &[]).unwrap();

    for prefix in ["", "p0000000a-"] {
        let folder = host.logs.join(format!("{prefix}web"));
        fs::write(folder.join("a.log"), format!("a line of '{prefix}'\n")).unwrap();
    }
    let data = host.applier.layout.data_dir();
    let delivered = |name: &str| {
        fs::read_to_string(data.join(name).join("checkpoints.json"))
            .is_ok_and(|text| text.contains("\"position\":"))
    };
    wait_for("the lines of both", Duration::from_secs(60), &host, || {
        delivered("src-web") && delivered("p0000000a-src-web")
    });
}
