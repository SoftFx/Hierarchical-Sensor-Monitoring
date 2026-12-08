//! The Windows layer against the real Vector for Windows (#2040, part W2): the server's Windows
//! golden (`tests/contracts/product-logs/host-configuration.windows.json`) applied by the portable
//! `Applier` over the Windows `StateFs`, with `vector validate` run the way the agent runs it
//! (restricted token, low integrity, job object, empty environment). The service and the metrics
//! are fakes: this checks what Vector says of the files the agent writes.
//!
//! `#[ignore]`d because it needs the Vector binary:
//!
//! ```text
//! HSM_VECTOR_BIN=C:\path\to\vector.exe cargo test -p hsm-linux-probe-logs --test windows_vector -- --include-ignored
//! ```

#![cfg(all(windows, feature = "helper"))]

use std::collections::BTreeSet;
use std::path::PathBuf;

use hsm_linux_probe_logs::apply::{Applier, StateFs, Timeouts, Validator};
use hsm_linux_probe_logs::host_config::HostConfiguration;
use hsm_linux_probe_logs::metrics::{MetricsSource, VectorMetrics};
use hsm_linux_probe_logs::platform::Platform;
use hsm_linux_probe_logs::policy::Policy;
use hsm_linux_probe_logs::schema;
use hsm_linux_probe_logs::service::VectorService;
use hsm_linux_probe_logs::win::validate::WinValidate;
use hsm_linux_probe_logs::win::writes::WinState;

struct Service(bool);

impl VectorService for Service {
    fn is_active(&mut self) -> Result<bool, String> {
        Ok(self.0)
    }
    fn enable_and_start(&mut self) -> Result<(), String> {
        self.0 = true;
        Ok(())
    }
    fn disable_and_stop(&mut self) -> Result<(), String> {
        self.0 = false;
        Ok(())
    }
    fn restart(&mut self) -> Result<(), String> {
        Ok(())
    }
    fn reload(&mut self) -> Result<(), String> {
        Ok(())
    }
}

struct Metrics;

impl MetricsSource for Metrics {
    fn scrape(&self) -> Result<VectorMetrics, String> {
        Ok(VectorMetrics::default())
    }
}

fn vector() -> PathBuf {
    let vector = std::env::var_os("HSM_VECTOR_BIN")
        .map(PathBuf::from)
        .expect("HSM_VECTOR_BIN must name vector.exe");
    assert!(
        vector.is_file(),
        "HSM_VECTOR_BIN={} is not a file",
        vector.display()
    );
    vector
}

/// A fresh folder under the long name of %TEMP% (the layer refuses 8.3 names).
fn scratch(name: &str) -> PathBuf {
    let base = std::fs::canonicalize(std::env::temp_dir()).unwrap();
    let base = base.display().to_string();
    let base = PathBuf::from(base.strip_prefix(r"\\?\").unwrap_or(&base));
    let dir = base.join(format!("hsm-windows-vector-{name}-{}", std::process::id()));
    let _ = std::fs::remove_dir_all(&dir);
    std::fs::create_dir_all(&dir).unwrap();
    dir
}

#[test]
#[ignore = "needs vector.exe in HSM_VECTOR_BIN"]
fn vector_for_windows_takes_the_windows_golden_as_the_agent_writes_it() {
    let golden = PathBuf::from(env!("CARGO_MANIFEST_DIR"))
        .join("../../../tests/contracts/product-logs/host-configuration.windows.json");
    let configuration =
        HostConfiguration::parse(&std::fs::read_to_string(&golden).unwrap()).unwrap();
    let platform = Platform::windows(r"C:\ProgramData").unwrap();

    // A policy that allows what the golden reads (as in tests/contract.rs).
    let mut read_roots = BTreeSet::from([platform.conventional_root.display().to_string()]);
    let mut channels = BTreeSet::new();
    for file in &configuration.files {
        for source in file.spec["sources"]
            .as_object()
            .into_iter()
            .flatten()
            .map(|(_, s)| s)
        {
            if let Some(root) = source["root"].as_str() {
                if root != schema::CONVENTION_ROOT {
                    read_roots.insert(root.to_string());
                }
            }
            for channel in source["channels"].as_array().into_iter().flatten() {
                channels.insert(channel.as_str().unwrap().to_string());
            }
        }
    }
    let policy = Policy::parse_for(
        &serde_json::json!({
            "sinkHosts": ["logs.example.com"],
            "readRoots": read_roots,
            "eventLogChannels": channels,
        })
        .to_string(),
        platform,
    )
    .unwrap();

    let dir = scratch("golden");
    let state = WinState {
        state_dir: dir.join("vector"),
    };
    let mut applier = Applier {
        layout: state.clone(),
        validator: WinValidate::new(vector()),
        service: Service(false),
        metrics: Metrics,
        timeouts: Timeouts::default(),
    };
    let report = applier.apply(&configuration, &policy);
    eprintln!("{report:#?}");
    assert!(report.complete(), "{report:#?}");
    for file in &configuration.files {
        assert!(
            state.config_dir().join(&file.name).is_file(),
            "{}",
            file.name
        );
    }
    assert!(applier.service.0, "Vector was started");
    std::fs::remove_dir_all(&dir).unwrap();
}

/// What Vector refuses comes back as a refusal, and what it takes as success: the restricted
/// child really ran Vector.
#[test]
#[ignore = "needs vector.exe in HSM_VECTOR_BIN"]
fn the_restricted_validate_answers_as_vector_does() {
    let dir = scratch("validate");
    let good = dir.join("good.json");
    std::fs::write(
        &good,
        r#"{"sources": {"x": {"type": "demo_logs", "format": "json"}},
            "sinks": {"y": {"type": "blackhole", "inputs": ["x"]}}}"#,
    )
    .unwrap();
    WinValidate::new(vector()).validate(&[good]).unwrap();
    let broken = dir.join("broken.json");
    std::fs::write(&broken, r#"{"sources": {"x": {"type": "no_such_source"}}}"#).unwrap();
    let error = WinValidate::new(vector()).validate(&[broken]).unwrap_err();
    eprintln!("refused: {error}");
    assert!(error.starts_with("vector validate exited"), "{error}");
    std::fs::remove_dir_all(&dir).unwrap();
}

/// What a product with two hosts' module folders sends (#2118, part 4): one folder marked with
/// this computer's NetBIOS name in lower case (what a .NET application reports, in another case),
/// one marked with another host's name, and the shared pipeline reading both stamps into a sink
/// posting to `uri`.
fn two_hosts_folders(dir: &std::path::Path, uri: &str) -> HostConfiguration {
    let own = std::env::var("COMPUTERNAME").unwrap().to_ascii_lowercase();
    let folder = |name: &str, host: &str| {
        let root = dir.join(name);
        std::fs::create_dir_all(&root).unwrap();
        std::fs::write(root.join("app.log"), format!("{name} folder line\r\n")).unwrap();
        serde_json::json!({
            "sources": {format!("src-{name}"): {
                "type": "file", "root": root.display().to_string(), "include": ["*.log"],
                "maxLineBytes": 4096, "retentionSecs": 86400, "logFilesOnly": true,
                "globMinimumCooldownMs": 200, "host": host
            }},
            "transforms": {format!("stamp-{name}"): {
                "type": "remap", "inputs": [format!("src-{name}")],
                "source": format!(".module = \"{name}\"")
            }}
        })
    };
    let file =
        |name: &str, spec: serde_json::Value| hsm_linux_probe_logs::host_config::ConfigFile {
            name: name.into(),
            version: "r1".into(),
            spec,
        };
    HostConfiguration {
        version: "v1".into(),
        files: vec![
            file("source-own.json", folder("own", &own)),
            file("source-other.json", folder("other", "hsm-test-other-host")),
            file(
                "pipeline.json",
                serde_json::json!({
                    "transforms": {"logs_class": {
                        "type": "route", "inputs": ["stamp-own", "stamp-other"],
                        "route": {"short": "true"}, "rerouteUnmatched": false
                    }},
                    "sinks": {"store-short": {
                        "type": "http", "inputs": ["logs_class.short"], "uri": uri,
                        "auth": {"strategy": "basic", "user": "SECRET[store.short_user]",
                                 "password": "SECRET[store.short_password]"}
                    }}
                }),
            ),
        ],
        secrets: hsm_linux_probe_logs::host_config::Secrets(std::collections::BTreeMap::from([
            ("short_user".into(), "writer".into()),
            ("short_password".into(), "not-a-real-password".into()),
        ])),
        known_sources: Some(BTreeSet::new()),
    }
}

fn two_hosts_policy(dir: &std::path::Path) -> Policy {
    Policy::parse_for(
        &serde_json::json!({"sinkHosts": ["127.0.0.1"], "readRoots": [dir.display().to_string()]})
            .to_string(),
        Platform::windows(r"C:\ProgramData").unwrap(),
    )
    .unwrap()
}

/// Apply what this host takes of [`two_hosts_folders`] with the real `vector validate`: the
/// folder marked for another host is not in the set Vector validates, not refused, and the shared
/// pipeline reads only this host's stamp without a prune note.
fn apply_this_hosts_folder(
    dir: &std::path::Path,
    uri: &str,
) -> (Applier<WinValidate, Service, Metrics, WinState>, WinState) {
    let sent = two_hosts_folders(dir, uri);
    let names = hsm_linux_probe_logs::host_config::this_host_names();
    eprintln!("this host: {names:?}");
    let mine = sent.for_host(&names);
    let state = WinState {
        state_dir: dir.join("vector"),
    };
    let mut applier = Applier {
        layout: state.clone(),
        validator: WinValidate::new(vector()),
        service: Service(false),
        metrics: Metrics,
        // The fake metrics never confirm a reload: do not wait the agent's 30 s for it.
        timeouts: Timeouts {
            reload: std::time::Duration::from_secs(1),
            poll: std::time::Duration::from_millis(100),
            ..Timeouts::default()
        },
    };
    let report = applier.apply(&mine, &two_hosts_policy(dir));
    eprintln!("{report:#?}");
    assert!(report.complete(), "{report:#?}");
    assert!(report.pruned.is_empty(), "{report:#?}");
    assert!(
        !report.files.contains_key("source-other.json"),
        "{report:#?}"
    );
    assert!(!report.sources.contains_key("src-other"), "{report:#?}");
    assert!(state.config_dir().join("source-own.json").is_file());
    assert!(!state.config_dir().join("source-other.json").exists());
    let pipeline: serde_json::Value = serde_json::from_str(
        &std::fs::read_to_string(state.config_dir().join("pipeline.json")).unwrap(),
    )
    .unwrap();
    assert_eq!(
        pipeline["transforms"]["logs_class"]["inputs"],
        serde_json::json!(["stamp-own"])
    );
    // Without the filter the other host's folder would be read here too: it is valid on its own.
    let all = applier.apply(&sent, &two_hosts_policy(dir));
    assert!(all.complete(), "{all:#?}");
    assert!(state.config_dir().join("source-other.json").is_file());
    let report = applier.apply(&mine, &two_hosts_policy(dir));
    assert!(report.complete(), "{report:#?}");
    assert!(!state.config_dir().join("source-other.json").exists());
    (applier, state)
}

/// #2118, part 4: a host reads only the folder reported by itself, checked by the real Vector's
/// `vector validate` (the delivery is `this_host_reads_only_its_own_folder_end_to_end`, which
/// needs the `insecure-test-sinks` feature for its plain-HTTP receiver).
#[test]
#[ignore = "needs vector.exe in HSM_VECTOR_BIN"]
fn vector_validates_only_this_hosts_folder() {
    let dir = scratch("own-folder");
    apply_this_hosts_folder(&dir, "https://127.0.0.1:9/insert/jsonline");
    std::fs::remove_dir_all(&dir).unwrap();
}

/// #2118, part 4, end to end: the applied set run by the real Vector delivers this host's folder's
/// line to a receiver (a second Vector) and never the other host's.
///
/// ```text
/// HSM_VECTOR_BIN=C:\path\to\vector.exe cargo test -p hsm-linux-probe-logs --features insecure-test-sinks --test windows_vector -- --include-ignored
/// ```
#[cfg(feature = "insecure-test-sinks")]
#[test]
#[ignore = "needs vector.exe in HSM_VECTOR_BIN"]
fn this_host_reads_only_its_own_folder_end_to_end() {
    use std::process::{Child, Command, Stdio};
    use std::time::{Duration, Instant};

    struct Killed(Child);
    impl Drop for Killed {
        fn drop(&mut self) {
            let _ = self.0.kill();
            let _ = self.0.wait();
        }
    }
    let run = |config_dir: &std::path::Path, log: &std::path::Path| {
        let log = std::fs::File::create(log).unwrap();
        Killed(
            Command::new(vector())
                .args(["--threads", "2", "--config-dir"])
                .arg(config_dir)
                .stdin(Stdio::null())
                .stdout(log.try_clone().unwrap())
                .stderr(log)
                .spawn()
                .unwrap(),
        )
    };

    let dir = scratch("own-folder-e2e");
    // The receiver: a second Vector with an http_server source, writing what it gets to a file.
    let port = std::net::TcpListener::bind("127.0.0.1:0")
        .unwrap()
        .local_addr()
        .unwrap()
        .port();
    let receiver_dir = dir.join("receiver");
    std::fs::create_dir_all(receiver_dir.join("data")).unwrap();
    let received = dir.join("received.json");
    std::fs::write(
        receiver_dir.join("receiver.json"),
        serde_json::json!({
            "data_dir": receiver_dir.join("data"),
            "api": {"enabled": false},
            "sources": {"receiver": {
                "type": "http_server", "address": format!("127.0.0.1:{port}"),
                "decoding": {"codec": "json"}, "framing": {"method": "newline_delimited"}
            }},
            "sinks": {"received": {
                "type": "file", "inputs": ["receiver"], "path": received,
                "encoding": {"codec": "json"}
            }}
        })
        .to_string(),
    )
    .unwrap();
    let _receiver = run(&receiver_dir, &dir.join("receiver.log"));
    let deadline = Instant::now() + Duration::from_secs(60);
    while std::net::TcpStream::connect(("127.0.0.1", port)).is_err() {
        assert!(Instant::now() < deadline, "the receiver did not come up");
        std::thread::sleep(Duration::from_millis(200));
    }

    let (_applier, state) = apply_this_hosts_folder(&dir, &format!("http://127.0.0.1:{port}/"));
    let _vector = run(&state.config_dir(), &dir.join("vector.log"));
    let read = || std::fs::read_to_string(&received).unwrap_or_default();
    let deadline = Instant::now() + Duration::from_secs(60);
    while !read().contains("own folder line") {
        assert!(
            Instant::now() < deadline,
            "this host's line not delivered; Vector's log:\n{}",
            std::fs::read_to_string(dir.join("vector.log")).unwrap_or_default()
        );
        std::thread::sleep(Duration::from_millis(200));
    }
    // Long enough for the other folder's line to have come with it, were it read.
    std::thread::sleep(Duration::from_secs(5));
    let delivered = read();
    eprintln!("delivered:\n{delivered}");
    assert!(!delivered.contains("other folder line"), "{delivered}");
    assert_eq!(
        delivered.matches("own folder line").count(),
        1,
        "{delivered}"
    );
    drop(_vector);
    drop(_receiver);
    let _ = std::fs::remove_dir_all(&dir);
}
