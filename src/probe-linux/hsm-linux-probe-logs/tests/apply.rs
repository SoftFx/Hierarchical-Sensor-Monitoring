//! Applying a host configuration (ADR-0026 points 15 and 16) with a scripted Vector: what is
//! staged, validated, moved into place, kept and rolled back, and what the service is asked to do.
//! The real Vector runs the same steps in `bundled_vector.rs`.

#![cfg(all(target_os = "linux", feature = "helper"))]

use std::cell::RefCell;
use std::collections::BTreeMap;
use std::fs;
use std::os::unix::fs::PermissionsExt;
use std::path::{Path, PathBuf};
use std::rc::Rc;
use std::sync::atomic::{AtomicUsize, Ordering};
use std::time::Duration;

use hsm_linux_probe_logs::apply::{
    AppliedState, Applier, FileOutcome, Layout, Timeouts, Validator, VectorOutcome,
};
use hsm_linux_probe_logs::host_config::{ConfigFile, HostConfiguration, Secrets};
use hsm_linux_probe_logs::metrics::{MetricsSource, VectorMetrics};
use hsm_linux_probe_logs::service::VectorService;

static NEXT: AtomicUsize = AtomicUsize::new(0);

/// How the scripted Vector answers a change.
#[derive(Clone, Copy, Debug, PartialEq)]
enum Reload {
    Confirm,
    Refuse,
    /// Never finishes reloading (a sink in retry).
    Hang,
}

#[derive(Debug)]
struct World {
    active: bool,
    reload: Reload,
    /// After a restart Vector does not come up.
    dead_after_restart: bool,
    /// Scrapes since the last service call: the first one is "before the change".
    scrapes: usize,
    reloaded: f64,
    errors: f64,
    calls: Vec<&'static str>,
}

type Shared = Rc<RefCell<World>>;

struct FakeService(Shared);

impl VectorService for FakeService {
    fn is_active(&mut self) -> Result<bool, String> {
        Ok(self.0.borrow().active)
    }
    fn enable_and_start(&mut self) -> Result<(), String> {
        let mut world = self.0.borrow_mut();
        world.calls.push("start");
        world.active = true;
        Ok(())
    }
    fn disable_and_stop(&mut self) -> Result<(), String> {
        let mut world = self.0.borrow_mut();
        world.calls.push("stop");
        world.active = false;
        Ok(())
    }
    fn restart(&mut self) -> Result<(), String> {
        let mut world = self.0.borrow_mut();
        world.calls.push("restart");
        world.active = !world.dead_after_restart;
        world.reloaded = 0.0;
        world.errors = 0.0;
        // The second restart (the rollback) brings it back.
        world.dead_after_restart = false;
        Ok(())
    }
    fn reload(&mut self) -> Result<(), String> {
        self.0.borrow_mut().calls.push("reload");
        Ok(())
    }
}

struct FakeMetrics(Shared);

impl MetricsSource for FakeMetrics {
    fn scrape(&self) -> Result<VectorMetrics, String> {
        let mut world = self.0.borrow_mut();
        if !world.active {
            return Err("connection refused".into());
        }
        world.scrapes += 1;
        if world.scrapes == 2 {
            match world.reload {
                Reload::Confirm => world.reloaded += 1.0,
                Reload::Refuse => world.errors += 1.0,
                Reload::Hang => {}
            }
        }
        Ok(VectorMetrics {
            reloaded_total: world.reloaded,
            reload_errors_total: world.errors,
            errors_total: world.errors,
            discarded_events_total: 0.0,
            uptime_seconds: None,
        })
    }
}

/// Refuses a set that holds a file containing `INVALID`, a file `needs_<x>` without `<x>.json`,
/// or a reference to a secret the staged secrets file lacks. Its message repeats every secret
/// value, which the report must not.
struct FakeValidator {
    calls: Rc<RefCell<usize>>,
}

impl Validator for FakeValidator {
    fn validate(&mut self, files: &[PathBuf]) -> Result<(), String> {
        *self.calls.borrow_mut() += 1;
        let base = fs::read_to_string(&files[0]).unwrap();
        let base: serde_json::Value = serde_json::from_str(&base).unwrap();
        let secrets_path = base["secret"]["store"]["path"].as_str().unwrap();
        let secrets: BTreeMap<String, String> =
            serde_json::from_slice(&fs::read(secrets_path).unwrap()).unwrap();
        let names: Vec<String> = files
            .iter()
            .map(|f| f.file_name().unwrap().to_string_lossy().into_owned())
            .collect();
        for file in &files[1..] {
            let text = fs::read_to_string(file).unwrap();
            let leak = secrets.values().cloned().collect::<Vec<_>>().join(",");
            if text.contains("INVALID") {
                return Err(format!("{}: bad VRL near {leak}", file.display()));
            }
            if let Some(start) = text.find("needs_") {
                let needed = text[start + 6..].split('"').next().unwrap();
                if !names.contains(&format!("{needed}.json")) {
                    return Err(format!("input {needed} does not exist"));
                }
            }
            if let Some(start) = text.find("SECRET[store.") {
                let key = text[start + 13..].split(']').next().unwrap();
                if !secrets.contains_key(key) {
                    return Err(format!("secret {key} not found"));
                }
            }
        }
        Ok(())
    }
}

struct Host {
    dir: PathBuf,
    world: Shared,
    validations: Rc<RefCell<usize>>,
    applier: Applier<FakeValidator, FakeService, FakeMetrics>,
}

impl Host {
    fn new() -> Host {
        let dir = std::env::temp_dir().join(format!(
            "hsm-apply-{}-{}",
            std::process::id(),
            NEXT.fetch_add(1, Ordering::SeqCst)
        ));
        let _ = fs::remove_dir_all(&dir);
        let world = Rc::new(RefCell::new(World {
            active: false,
            reload: Reload::Confirm,
            dead_after_restart: false,
            scrapes: 0,
            reloaded: 0.0,
            errors: 0.0,
            calls: Vec::new(),
        }));
        let validations = Rc::new(RefCell::new(0));
        let applier = Applier {
            layout: Layout {
                state_dir: dir.join("hsm-vector"),
                vector_bin: PathBuf::from("/nonexistent/vector"),
                metrics_address: "127.0.0.1:59598".into(),
            },
            validator: FakeValidator {
                calls: Rc::clone(&validations),
            },
            service: FakeService(Rc::clone(&world)),
            metrics: FakeMetrics(Rc::clone(&world)),
            timeouts: Timeouts {
                reload: Duration::from_millis(300),
                start: Duration::from_millis(300),
                poll: Duration::from_millis(10),
            },
        };
        Host {
            dir,
            world,
            validations,
            applier,
        }
    }

    fn apply(
        &mut self,
        configuration: &HostConfiguration,
    ) -> hsm_linux_probe_logs::apply::ApplyReport {
        {
            let mut world = self.world.borrow_mut();
            world.scrapes = 0;
            world.calls.clear();
        }
        self.applier.apply(configuration)
    }

    fn config(&self, name: &str) -> Option<String> {
        fs::read_to_string(self.applier.layout.config_dir().join(name)).ok()
    }

    fn config_names(&self) -> Vec<String> {
        let mut names: Vec<String> = fs::read_dir(self.applier.layout.config_dir())
            .unwrap()
            .map(|e| e.unwrap().file_name().to_string_lossy().into_owned())
            .collect();
        names.sort();
        names
    }

    fn calls(&self) -> Vec<&'static str> {
        self.world.borrow().calls.clone()
    }
}

impl Drop for Host {
    fn drop(&mut self) {
        let _ = fs::remove_dir_all(&self.dir);
    }
}

fn file(name: &str, version: &str, content: &str) -> ConfigFile {
    ConfigFile {
        name: name.into(),
        version: version.into(),
        content: content.into(),
    }
}

fn configuration(version: &str, files: Vec<ConfigFile>) -> HostConfiguration {
    HostConfiguration {
        version: version.into(),
        files,
        sources: Vec::new(),
        secrets: Secrets(BTreeMap::from([
            ("short_user".into(), "writer".into()),
            ("short_password".into(), "pw-not-real".into()),
        ])),
    }
}

const APP: &str = r#"{"sources": {"app": {"type": "file", "include": ["/var/log/hsm/app/*.log"]}}, "sinks": {"s": {"type": "http", "inputs": ["app"], "auth": {"user": "SECRET[store.short_user]"}}}}"#;

fn mode(path: &Path) -> u32 {
    fs::metadata(path).unwrap().permissions().mode() & 0o777
}

#[test]
fn the_first_configuration_starts_vector_with_its_files_logins_and_base() {
    let mut host = Host::new();
    let report = host.apply(&configuration("v1", vec![file("app.json", "r1", APP)]));
    assert_eq!(report.vector, VectorOutcome::Started, "{report:#?}");
    assert_eq!(
        report.files["app.json"],
        FileOutcome::Applied {
            version: "r1".into()
        }
    );
    assert_eq!(report.sources["app"], "app.json");
    assert!(report.complete());
    assert_eq!(host.calls(), vec!["start"]);
    assert_eq!(host.config("app.json").as_deref(), Some(APP));
    assert_eq!(host.config_names(), vec!["00-base.json", "app.json"]);
    let layout = &host.applier.layout;
    let base: serde_json::Value =
        serde_json::from_str(&host.config("00-base.json").unwrap()).unwrap();
    assert_eq!(base["data_dir"], serde_json::json!(layout.data_dir()));
    assert_eq!(base["api"]["enabled"], false);
    assert_eq!(base["sinks"]["hsm_metrics"]["type"], "prometheus_exporter");
    assert_eq!(base["sinks"]["hsm_metrics"]["address"], "127.0.0.1:59598");
    assert_eq!(base["secret"]["store"]["type"], "file");
    assert_eq!(
        base["secret"]["store"]["path"],
        serde_json::json!(layout.secrets_file())
    );
    assert_eq!(mode(&layout.secrets_file()), 0o600);
    assert_eq!(mode(&layout.config_dir().join("app.json")), 0o600);
    for dir in [
        layout.state_dir.clone(),
        layout.config_dir(),
        layout.staging_dir(),
        layout.data_dir(),
    ] {
        assert_eq!(mode(&dir), 0o700, "{}", dir.display());
    }
    let state = AppliedState::read(&layout.applied_file());
    assert_eq!(state.version, "v1");
    assert_eq!(state.files["app.json"], "r1");
}

/// Every non-empty login is removed from a refusal, however short, and one that is part of
/// another does not leave the rest of the longer one behind.
#[test]
fn a_refusal_quotes_no_login_however_short() {
    let mut host = Host::new();
    let mut desired = configuration(
        "v1",
        vec![file(
            "app.json",
            "r1",
            r#"{"transforms": {"x": {"type": "remap", "source": "INVALID"}}}"#,
        )],
    );
    desired.secrets.0.insert("one".into(), "Q".into());
    desired.secrets.0.insert("two".into(), "Q7".into());
    desired.secrets.0.insert("inner".into(), "writ".into());
    desired.secrets.0.insert("empty".into(), String::new());
    let report = host.apply(&desired);
    let FileOutcome::Refused { reason, .. } = &report.files["app.json"] else {
        panic!("{report:#?}");
    };
    for value in ["Q", "Q7", "writer", "writ", "pw-not-real"] {
        assert!(!reason.contains(value), "{value} leaked: {reason}");
    }
    assert!(reason.contains("bad VRL near"), "{reason}");
}

#[test]
fn the_same_configuration_again_changes_nothing() {
    let mut host = Host::new();
    let configuration = configuration("v1", vec![file("app.json", "r1", APP)]);
    host.apply(&configuration);
    let report = host.apply(&configuration);
    assert_eq!(report.vector, VectorOutcome::Unchanged);
    assert!(host.calls().is_empty(), "{:?}", host.calls());
}

#[test]
fn a_changed_file_is_reloaded_and_confirmed() {
    let mut host = Host::new();
    host.apply(&configuration("v1", vec![file("app.json", "r1", APP)]));
    let changed = APP.replace("app/*.log", "app/*.txt");
    let report = host.apply(&configuration("v2", vec![file("app.json", "r2", &changed)]));
    assert_eq!(report.vector, VectorOutcome::Reloaded, "{report:#?}");
    assert!(
        host.calls().is_empty(),
        "the folder watch reloads, no call: {:?}",
        host.calls()
    );
    assert_eq!(host.config("app.json"), Some(changed));
}

#[test]
fn an_invalid_file_is_refused_and_the_last_good_one_stays() {
    let mut host = Host::new();
    host.apply(&configuration(
        "v1",
        vec![file("app.json", "r1", APP), file("b.json", "r1", "{}")],
    ));
    let report = host.apply(&configuration(
        "v2",
        vec![
            file(
                "app.json",
                "r2",
                r#"{"transforms": {"x": {"type": "remap", "source": "INVALID"}}}"#,
            ),
            file("b.json", "r2", r#"{"b": 2}"#),
            file("new.json", "r2", "not json"),
        ],
    ));
    match &report.files["app.json"] {
        FileOutcome::Refused {
            version,
            reason,
            kept,
        } => {
            assert_eq!(version, "r2");
            assert_eq!(kept.as_deref(), Some("r1"));
            assert!(!reason.contains("pw-not-real"), "a login leaked: {reason}");
            assert!(reason.contains("***"), "{reason}");
        }
        other => panic!("{other:?}"),
    }
    assert!(matches!(
        report.files["new.json"],
        FileOutcome::Refused { kept: None, .. }
    ));
    assert_eq!(
        report.files["b.json"],
        FileOutcome::Applied {
            version: "r2".into()
        }
    );
    assert!(!report.complete());
    assert_eq!(host.config("app.json").as_deref(), Some(APP));
    assert_eq!(host.config("b.json").as_deref(), Some(r#"{"b": 2}"#));
    assert_eq!(host.config("new.json"), None);
    let state = AppliedState::read(&host.applier.layout.applied_file());
    assert_eq!(
        (
            state.files["app.json"].as_str(),
            state.files["b.json"].as_str()
        ),
        ("r1", "r2")
    );
}

#[test]
fn files_that_need_each_other_are_taken_together() {
    let mut host = Host::new();
    // a.json is tried first and fails alone; it is tried again once b.json is in.
    let report = host.apply(&configuration(
        "v1",
        vec![
            file("a.json", "r1", r#"{"x": "needs_b"}"#),
            file("b.json", "r1", "{}"),
        ],
    ));
    assert!(report.complete(), "{report:#?}");
    assert_eq!(
        host.config_names(),
        vec!["00-base.json", "a.json", "b.json"]
    );
    // b.json cannot go while a.json needs it.
    let report = host.apply(&configuration(
        "v2",
        vec![file("a.json", "r1", r#"{"x": "needs_b"}"#)],
    ));
    assert!(
        matches!(report.files["b.json"], FileOutcome::RemovalRefused { .. }),
        "{report:#?}"
    );
    assert!(host.config("b.json").is_some());
}

#[test]
fn a_reload_that_never_completes_is_followed_by_a_restart() {
    let mut host = Host::new();
    host.apply(&configuration("v1", vec![file("app.json", "r1", APP)]));
    host.world.borrow_mut().reload = Reload::Hang;
    let report = host.apply(&configuration(
        "v2",
        vec![file("app.json", "r2", &APP.replace("*.log", "*.out"))],
    ));
    assert_eq!(report.vector, VectorOutcome::Restarted, "{report:#?}");
    assert_eq!(host.calls(), vec!["restart"]);
    assert!(host.config("app.json").unwrap().contains("*.out"));
}

#[test]
fn a_reload_vector_refuses_puts_the_last_good_files_back() {
    let mut host = Host::new();
    host.apply(&configuration("v1", vec![file("app.json", "r1", APP)]));
    host.world.borrow_mut().reload = Reload::Refuse;
    let report = host.apply(&configuration(
        "v2",
        vec![file("app.json", "r2", &APP.replace("*.log", "*.out"))],
    ));
    assert!(
        matches!(report.vector, VectorOutcome::RolledBack { .. }),
        "{report:#?}"
    );
    assert!(matches!(
        report.files["app.json"],
        FileOutcome::Refused { .. }
    ));
    assert_eq!(host.config("app.json").as_deref(), Some(APP));
    assert!(
        host.calls().is_empty(),
        "Vector kept running: {:?}",
        host.calls()
    );
    assert_eq!(
        AppliedState::read(&host.applier.layout.applied_file()).files["app.json"],
        "r1"
    );
}

#[test]
fn a_vector_that_does_not_come_up_is_rolled_back_and_restarted() {
    let mut host = Host::new();
    host.apply(&configuration("v1", vec![file("app.json", "r1", APP)]));
    {
        let mut world = host.world.borrow_mut();
        world.reload = Reload::Hang;
        world.dead_after_restart = true;
    }
    let report = host.apply(&configuration(
        "v2",
        vec![file("app.json", "r2", &APP.replace("*.log", "*.out"))],
    ));
    assert!(
        matches!(report.vector, VectorOutcome::RolledBack { .. }),
        "{report:#?}"
    );
    assert_eq!(host.calls(), vec!["restart", "restart"]);
    assert_eq!(host.config("app.json").as_deref(), Some(APP));
    assert!(host.world.borrow().active);
}

#[test]
fn new_logins_alone_are_written_and_reloaded() {
    let mut host = Host::new();
    let mut configuration = configuration("v1", vec![file("app.json", "r1", APP)]);
    host.apply(&configuration);
    configuration
        .secrets
        .0
        .insert("short_password".into(), "rotated-pw".into());
    let report = host.apply(&configuration);
    assert_eq!(report.secrets, Some(Ok(())));
    assert_eq!(report.vector, VectorOutcome::Reloaded, "{report:#?}");
    assert_eq!(host.calls(), vec!["reload"]);
    let written = fs::read_to_string(host.applier.layout.secrets_file()).unwrap();
    assert!(written.contains("rotated-pw"));
    assert_eq!(mode(&host.applier.layout.secrets_file()), 0o600);
}

#[test]
fn logins_that_break_the_set_in_effect_are_refused() {
    let mut host = Host::new();
    let mut configuration = configuration("v1", vec![file("app.json", "r1", APP)]);
    host.apply(&configuration);
    configuration.secrets.0.remove("short_user");
    let report = host.apply(&configuration);
    assert!(matches!(report.secrets, Some(Err(_))), "{report:#?}");
    assert!(!report.complete());
    let written = fs::read_to_string(host.applier.layout.secrets_file()).unwrap();
    assert!(written.contains("short_user"), "the old logins stay");
    assert_eq!(report.vector, VectorOutcome::Unchanged);
}

#[test]
fn no_files_stop_vector_and_keep_its_data() {
    let mut host = Host::new();
    host.apply(&configuration("v1", vec![file("app.json", "r1", APP)]));
    let checkpoint = host
        .applier
        .layout
        .data_dir()
        .join("app")
        .join("checkpoints.json");
    fs::create_dir_all(checkpoint.parent().unwrap()).unwrap();
    fs::write(&checkpoint, b"{}").unwrap();
    let report = host.apply(&configuration("v2", Vec::new()));
    assert_eq!(report.vector, VectorOutcome::Stopped, "{report:#?}");
    assert_eq!(report.files["app.json"], FileOutcome::Removed);
    assert_eq!(host.calls(), vec!["stop"]);
    assert_eq!(host.config_names(), vec!["00-base.json"]);
    assert!(checkpoint.exists(), "the data directory is never touched");
}

#[test]
fn a_bad_configuration_touches_nothing() {
    let mut host = Host::new();
    host.apply(&configuration("v1", vec![file("app.json", "r1", APP)]));
    let before = *host.validations.borrow();
    let mut bad = configuration("v2", vec![file("../x.json", "r2", "{}")]);
    bad.files.push(file("app.json", "r2", "{}"));
    let report = host.apply(&bad);
    assert!(matches!(report.vector, VectorOutcome::Failed { .. }));
    assert_eq!(*host.validations.borrow(), before);
    assert_eq!(host.config("app.json").as_deref(), Some(APP));
}
