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
use std::time::Duration;

use hsm_linux_probe_logs::apply::{
    Applier, FileOutcome, StateFs, Timeouts, Validator, VectorOutcome,
};
use hsm_linux_probe_logs::host_config::HostConfiguration;
use hsm_linux_probe_logs::metrics::{MetricsSource, VectorMetrics};
use hsm_linux_probe_logs::platform::Platform;
use hsm_linux_probe_logs::policy::Policy;
use hsm_linux_probe_logs::schema;
use hsm_linux_probe_logs::service::VectorService;
use hsm_linux_probe_logs::status::LocalStatus;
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
    let golden = PathBuf::from(env!("CARGO_MANIFEST_DIR"))
        .join("../../../tests/contracts/product-logs/host-configuration.windows.json");
    let configuration =
        HostConfiguration::parse(&std::fs::read_to_string(&golden).unwrap()).unwrap();
    let platform = Platform::windows(r"C:\ProgramData").unwrap();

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
    assert_eq!(
        report.local,
        Some(LocalStatus {
            files: 1,
            error: None
        })
    );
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
    assert_eq!(
        report.local,
        Some(LocalStatus {
            files: 1,
            error: None
        })
    );
    assert_eq!(
        report.files[&changed.files[0].name],
        FileOutcome::Applied {
            version: "changed".into()
        }
    );
    std::fs::remove_dir_all(&dir).unwrap();
}
