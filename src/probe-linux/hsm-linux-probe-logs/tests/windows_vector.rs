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
use std::path::{Path, PathBuf};
use std::time::{Duration, Instant};

use hsm_linux_probe_logs::additional;
use hsm_linux_probe_logs::apply::{
    Applier, FileOutcome, StateFs, Timeouts, Validator, VectorOutcome,
};
use hsm_linux_probe_logs::configure::{InEffect, Inputs};
use hsm_linux_probe_logs::host_config::HostConfiguration;
use hsm_linux_probe_logs::metrics::{MetricsSource, VectorMetrics};
use hsm_linux_probe_logs::platform::Platform;
use hsm_linux_probe_logs::policy::Policy;
use hsm_linux_probe_logs::schema;
use hsm_linux_probe_logs::service::VectorService;
use hsm_linux_probe_logs::status::{LocalStatus, Status};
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
    protect(&dir);
    dir
}

/// Only SYSTEM, the Administrators and this account on `dir` and below, as on the agent's state
/// directory: a %TEMP% may grant others more (here a sandbox's users), which the trust check of
/// the `local` folder (#2118 part 8) refuses.
fn protect(dir: &Path) {
    let user = format!(
        "{}\\{}:(OI)(CI)F",
        std::env::var("USERDOMAIN").unwrap(),
        std::env::var("USERNAME").unwrap()
    );
    let status = std::process::Command::new("icacls")
        .arg(dir)
        .args([
            "/inheritance:r",
            "/grant:r",
            "*S-1-5-18:(OI)(CI)F",
            "*S-1-5-32-544:(OI)(CI)F",
            &user,
        ])
        .stdout(std::process::Stdio::null())
        .status()
        .unwrap();
    assert!(status.success(), "icacls {}", dir.display());
}

/// The server's Windows golden and a policy that allows what it reads (as in tests/contract.rs).
fn golden() -> (HostConfiguration, Policy) {
    golden_with(&[])
}

/// [`golden`], with the policy allowing `channels` too.
fn golden_with(more_channels: &[&str]) -> (HostConfiguration, Policy) {
    let golden = PathBuf::from(env!("CARGO_MANIFEST_DIR"))
        .join("../../../tests/contracts/product-logs/host-configuration.windows.json");
    let configuration =
        HostConfiguration::parse(&std::fs::read_to_string(&golden).unwrap()).unwrap();
    let platform = Platform::windows(r"C:\ProgramData").unwrap();

    let mut read_roots = BTreeSet::from([platform.conventional_root.display().to_string()]);
    let mut channels: BTreeSet<String> = more_channels.iter().map(|c| c.to_string()).collect();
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
    (configuration, policy)
}

#[test]
#[ignore = "needs vector.exe in HSM_VECTOR_BIN"]
fn vector_for_windows_takes_the_windows_golden_as_the_agent_writes_it() {
    let (configuration, policy) = golden();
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
        containers: Default::default(),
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
    WinValidate::new(vector()).validate(&[good], &[]).unwrap();
    let broken = dir.join("broken.json");
    std::fs::write(&broken, r#"{"sources": {"x": {"type": "no_such_source"}}}"#).unwrap();
    let error = WinValidate::new(vector())
        .validate(&[broken], &[])
        .unwrap_err();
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
        containers: Default::default(),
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

/// The `local` folder (#2118 part 8) is Vector's second `--config-dir`: validated with HSM's set
/// by the real Vector. A valid file there is counted and HSM's configuration applies; a broken one
/// is reported with Vector's first error line, and HSM's configuration in effect stays exactly as
/// it was (its files, their versions, Vector left alone) while a change the server sends waits;
/// once the file is fixed the next apply takes the change.
#[test]
#[ignore = "needs vector.exe in HSM_VECTOR_BIN"]
fn a_broken_local_file_is_reported_and_holds_hsms_configuration_as_it_was() {
    let (configuration, policy) = golden();
    let dir = scratch("local");
    let state = WinState {
        state_dir: dir.join("vector"),
    };
    let local = state.local_dir();
    std::fs::create_dir_all(&local).unwrap();
    std::fs::write(
        local.join("my.toml"),
        "[sources.my_demo]\ntype = \"demo_logs\"\nformat = \"syslog\"\n\n\
         [sinks.my_out]\ntype = \"blackhole\"\ninputs = [\"my_demo\"]\n",
    )
    .unwrap();
    let mut applier = Applier {
        layout: state.clone(),
        validator: WinValidate::new(vector()),
        service: Service(false),
        metrics: Metrics,
        timeouts: Timeouts {
            reload: Duration::from_secs(1),
            start: Duration::from_secs(1),
            poll: Duration::from_millis(100),
        },
        containers: Default::default(),
    };
    let in_effect = |state: &WinState| -> Vec<(String, String)> {
        let mut files: Vec<(String, String)> = std::fs::read_dir(state.config_dir())
            .unwrap()
            .map(|entry| entry.unwrap())
            .map(|entry| {
                (
                    entry.file_name().to_string_lossy().into_owned(),
                    std::fs::read_to_string(entry.path()).unwrap(),
                )
            })
            .collect();
        files.sort();
        files
    };

    // A valid local file: counted, and HSM's configuration applies on top of it.
    let report = applier.apply(&configuration, &policy);
    assert!(report.complete(), "{report:#?}");
    assert_eq!(report.local, Some(LocalStatus::valid(1)));
    assert_eq!(
        report.local.as_ref().unwrap().line(),
        "Local Vector config on this host: 1 file, valid. Not managed by HSM."
    );
    assert!(applier.service.0, "Vector was started");
    assert!(!report.local_changed(&local));
    let before = in_effect(&state);
    let applied_before = std::fs::read_to_string(state.applied_file()).unwrap();

    // A broken local file: the next pass sees the folder changed and judges it again.
    std::fs::write(
        local.join("zz-broken.toml"),
        "[sinks.local_broken]\ntype = \"blackhole\"\ninputs = [\"does_not_exist\"]\n",
    )
    .unwrap();
    assert!(report.local_changed(&local));
    let report = applier.apply(&configuration, &policy);
    eprintln!("{report:#?}");
    let judged = report.local.clone().unwrap();
    assert_eq!(judged.files, 2);
    let error = judged.error.clone().expect("the broken file is reported");
    assert!(
        error.contains("does_not_exist") && error.contains("local_broken"),
        "{error}"
    );
    eprintln!("{}", judged.line());
    assert!(
        judged.line().contains("2 files, invalid: "),
        "{}",
        judged.line()
    );
    // Nothing of HSM's changed: in effect as sent, so complete, and Vector left alone.
    assert!(report.complete(), "{report:#?}");
    assert_eq!(report.vector, VectorOutcome::Unchanged);
    assert_eq!(in_effect(&state), before);

    // A change the server sends meanwhile waits: refused as held, the version in effect kept.
    let mut changed = configuration.clone();
    changed.version = "changed".into();
    changed.files[0].version = "changed".into();
    let report = applier.apply(&changed, &policy);
    eprintln!("{report:#?}");
    assert!(!report.complete());
    match &report.files[&changed.files[0].name] {
        FileOutcome::Refused { reason, kept, .. } => {
            assert!(
                reason.starts_with("held: the local Vector configuration is invalid"),
                "{reason}"
            );
            assert_eq!(
                kept.as_deref(),
                Some(configuration.files[0].version.as_str())
            );
        }
        other => panic!("{other:?}"),
    }
    assert_eq!(report.vector, VectorOutcome::Unchanged);
    assert_eq!(in_effect(&state), before);
    assert_eq!(
        std::fs::read_to_string(state.applied_file()).unwrap(),
        applied_before,
        "the record of what is in effect is untouched"
    );

    // Fixed: the folder changed, and the next apply takes the change.
    std::fs::remove_file(local.join("zz-broken.toml")).unwrap();
    assert!(report.local_changed(&local));
    let report = applier.apply(&changed, &policy);
    assert!(report.complete(), "{report:#?}");
    assert_eq!(report.local, Some(LocalStatus::valid(1)));
    assert_eq!(
        report.files[&changed.files[0].name],
        FileOutcome::Applied {
            version: "changed".into()
        }
    );
    std::fs::remove_dir_all(&dir).unwrap();
}

/// `configuration` as the server sends it for another product (#2118 part 6c): every file,
/// component, input, login and known source under `tag`.
fn tagged(configuration: &HostConfiguration, tag: &str) -> HostConfiguration {
    let mut value = serde_json::to_value(configuration).unwrap();
    let prefix = |name: &str| format!("{tag}-{name}");
    value["version"] = format!("{tag}-{}", configuration.version).into();
    for file in value["files"].as_array_mut().unwrap() {
        file["name"] = prefix(file["name"].as_str().unwrap()).into();
        let spec = file["spec"].as_object_mut().unwrap();
        for section in ["sources", "transforms", "sinks"] {
            let Some(components) = spec.get_mut(section).and_then(|s| s.as_object_mut()) else {
                continue;
            };
            let renamed: serde_json::Map<String, serde_json::Value> = std::mem::take(components)
                .into_iter()
                .map(|(id, mut component)| {
                    if let Some(inputs) = component.get_mut("inputs").and_then(|i| i.as_array_mut())
                    {
                        for input in inputs {
                            *input = prefix(input.as_str().unwrap()).into();
                        }
                    }
                    (prefix(&id), component)
                })
                .collect();
            *components = renamed;
        }
        let text = file["spec"]
            .to_string()
            .replace("SECRET[store.", &format!("SECRET[store.{tag}."));
        file["spec"] = serde_json::from_str(&text).unwrap();
    }
    let secrets = std::mem::take(value["secrets"].as_object_mut().unwrap());
    value["secrets"] = secrets
        .into_iter()
        .map(|(name, secret)| (format!("{tag}.{name}"), secret))
        .collect::<serde_json::Map<_, _>>()
        .into();
    if let Some(known) = value["knownSources"].as_array_mut() {
        for source in known {
            *source = prefix(source.as_str().unwrap()).into();
        }
    }
    serde_json::from_value(value).unwrap()
}

/// `configuration`'s Event Log source reading `channels` instead.
fn reading_channels(configuration: &mut HostConfiguration, channels: &[&str]) {
    let file = configuration
        .files
        .iter_mut()
        .find(|file| file.name.ends_with("source-events.json"))
        .expect("the golden reads the Event Log");
    for source in file.spec["sources"].as_object_mut().unwrap().values_mut() {
        source["channels"] = serde_json::json!(channels);
    }
    file.version = format!("{}-{}", file.version, channels.join("-"));
    configuration.version = format!("{}-{}", configuration.version, channels.join("-"));
}

/// #2118 part 6c-2 on Windows, against the real Vector: two other products beside the own
/// configuration, all three applied in one set; a product whose new configuration Vector refuses
/// (it claims an Event Log channel the own configuration reads: Vector lets one component have
/// it) is refused alone (its last good one stays, the own one and the other product are
/// untouched); a product no longer handed over goes.
#[test]
#[ignore = "needs vector.exe in HSM_VECTOR_BIN"]
fn vector_for_windows_runs_other_products_beside_the_own_one() {
    let (own, policy) = golden_with(&["Setup", "Security"]);
    let mut a = tagged(&own, "p0000000a");
    reading_channels(&mut a, &["Setup"]);
    let mut b = tagged(&own, "p0000000b");
    reading_channels(&mut b, &["Security"]);
    let dir = scratch("additional");
    let state = WinState {
        state_dir: dir.join("vector"),
    };
    let mut applier = Applier {
        layout: state.clone(),
        validator: WinValidate::new(vector()),
        service: Service(false),
        metrics: Metrics,
        timeouts: Timeouts {
            reload: Duration::from_secs(1),
            start: Duration::from_secs(1),
            poll: Duration::from_millis(100),
        },
        containers: Default::default(),
    };
    let mut in_effect = InEffect::default();
    let step = |in_effect: &mut InEffect,
                applier: &mut Applier<WinValidate, Service, Metrics, WinState>,
                products: &[(&str, &str, &HostConfiguration)]| {
        let texts: Vec<(String, String, String)> = products
            .iter()
            .map(|(tag, product, configuration)| {
                (
                    tag.to_string(),
                    product.to_string(),
                    serde_json::to_string(configuration).unwrap(),
                )
            })
            .collect();
        let handover = additional::parse(&additional::render(
            texts
                .iter()
                .map(|(t, p, c)| (t.as_str(), p.as_str(), c.as_str())),
        ))
        .unwrap();
        let mut status = Status::new(0, 0);
        let mut notes = Vec::new();
        in_effect.step(
            applier,
            Inputs {
                policy: Some(&policy),
                own: Ok(Some(own.clone())),
                additional: Ok(Some(handover)),
                retry_period: Duration::from_secs(300),
                mono: Instant::now(),
            },
            &|configuration| configuration.clone(),
            &mut status,
            &mut notes,
        );
        status
    };
    let in_config = |state: &WinState, prefix: &str| -> usize {
        std::fs::read_dir(state.config_dir())
            .unwrap()
            .filter(|entry| {
                entry
                    .as_ref()
                    .unwrap()
                    .file_name()
                    .to_string_lossy()
                    .starts_with(prefix)
            })
            .count()
    };

    let status = step(
        &mut in_effect,
        &mut applier,
        &[("p0000000a", "Billing", &a), ("p0000000b", "Gateway", &b)],
    );
    assert!(
        status.configuration.as_ref().unwrap().complete,
        "{status:#?}"
    );
    for tag in ["p0000000a", "p0000000b"] {
        assert!(status.additional[tag].complete, "{tag}: {status:#?}");
        assert_eq!(in_config(&state, tag), own.files.len(), "{tag}");
    }
    assert!(applier.service.0, "Vector runs the three");

    // Gateway's next configuration reads the own configuration's channel: Vector refuses it, and
    // Gateway alone.
    let mut b2 = tagged(&own, "p0000000b");
    reading_channels(&mut b2, &["Application"]);
    let status = step(
        &mut in_effect,
        &mut applier,
        &[("p0000000a", "Billing", &a), ("p0000000b", "Gateway", &b2)],
    );
    eprintln!("{status:#?}");
    assert!(
        status.configuration.as_ref().unwrap().complete,
        "{status:#?}"
    );
    assert!(status.additional["p0000000a"].complete, "{status:#?}");
    let gateway = &status.additional["p0000000b"];
    assert!(!gateway.complete, "{status:#?}");
    assert!(
        gateway
            .problem
            .as_deref()
            .unwrap_or_default()
            .contains("claimed by multiple components"),
        "Vector's reason: {status:#?}"
    );
    assert_eq!(
        in_config(&state, "p0000000b"),
        own.files.len(),
        "its last good configuration stays"
    );

    // Gateway is served no more: its files go, the own ones and Billing's stay.
    let status = step(
        &mut in_effect,
        &mut applier,
        &[("p0000000a", "Billing", &a)],
    );
    assert!(
        status.configuration.as_ref().unwrap().complete,
        "{status:#?}"
    );
    assert!(status.additional["p0000000a"].complete, "{status:#?}");
    assert!(!status.additional.contains_key("p0000000b"));
    assert_eq!(in_config(&state, "p0000000b"), 0);
    assert_eq!(in_config(&state, "p0000000a"), own.files.len());

    // Everything new at once (the agent's start on a fresh host): the own configuration keeps the
    // channel, the other product is refused.
    let fresh = WinState {
        state_dir: dir.join("fresh"),
    };
    applier.layout = fresh.clone();
    let mut in_effect = InEffect::default();
    let status = step(
        &mut in_effect,
        &mut applier,
        &[("p0000000b", "Gateway", &b2)],
    );
    assert!(
        status.configuration.as_ref().unwrap().complete,
        "{status:#?}"
    );
    assert!(!status.additional["p0000000b"].complete, "{status:#?}");
    assert_eq!(
        in_config(&fresh, "source-events.json"),
        1,
        "the own Event Log source runs"
    );
    std::fs::remove_dir_all(&dir).unwrap();
}
