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
