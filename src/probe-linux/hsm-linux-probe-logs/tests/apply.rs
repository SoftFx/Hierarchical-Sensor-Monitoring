//! Applying a host configuration (ADR-0026 points 15 and 16) with a scripted Vector: what is
//! rendered, staged, validated, moved into place, kept and rolled back, and what the service is
//! asked to do. The real Vector runs the same steps in `vector_host.rs`.

#![cfg(all(target_os = "linux", feature = "helper"))]

use std::cell::RefCell;
use std::collections::{BTreeMap, BTreeSet};
use std::fs;
use std::os::unix::fs::{MetadataExt, PermissionsExt};
use std::path::{Path, PathBuf};
use std::rc::Rc;
use std::sync::atomic::{AtomicUsize, Ordering};
use std::time::Duration;

use hsm_linux_probe_logs::apply::{
    AppliedState, Applier, FileOutcome, Layout, StateFs, Timeouts, Validator, VectorOutcome,
};
use hsm_linux_probe_logs::host_config::{ConfigFile, HostConfiguration, Secrets};
use hsm_linux_probe_logs::metrics::{MetricsSource, ReadErrorKey, ReadErrors, VectorMetrics};
use hsm_linux_probe_logs::policy::Policy;
use hsm_linux_probe_logs::schema;
use hsm_linux_probe_logs::service::VectorService;
use serde_json::{json, Value};

static NEXT: AtomicUsize = AtomicUsize::new(0);

/// How the scripted Vector answers a change.
#[derive(Clone, Copy, Debug, PartialEq)]
enum Reload {
    Confirm,
    Refuse,
    /// Never finishes reloading (a sink in retry).
    Hang,
    /// First counts a refusal of the configuration on disk from before the change (Vector's own
    /// watch reloading an earlier state of the `local` folder), then the reload of the change.
    StaleRefusalThenConfirm,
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
    /// Of `errors`, the refusals of a configuration that did not load.
    config_load_errors: f64,
    calls: Vec<&'static str>,
    /// The sources' read errors Vector reports (#2101); `None` while that reading is unavailable
    /// (its metrics connection closed after the scrape).
    read_errors: Option<ReadErrors>,
    /// Instead of `reload`: Vector watches this config folder and refuses every state of it in
    /// which a file holds the marker, and loads every other (the folder's state last seen).
    breaker: Option<(PathBuf, &'static str, u64)>,
    /// Started on a folder in a state it refuses: it exits, until it is started on another.
    exited: bool,
}

impl World {
    fn runs(&self) -> bool {
        self.active && !self.exited
    }

    /// Vector starts: on what its folder holds now.
    fn start(&mut self) {
        self.active = true;
        self.exited = false;
        if let Some((dir, marker, _)) = self.breaker.clone() {
            let (state, broken) = folder_state(&dir, marker);
            self.breaker = Some((dir, marker, state));
            self.exited = broken;
        }
    }
}

/// The state of a config folder (names and contents), and whether a file holds `marker`.
fn folder_state(dir: &Path, marker: &str) -> (u64, bool) {
    use std::hash::{Hash, Hasher};
    let mut names: Vec<PathBuf> = fs::read_dir(dir)
        .map(|entries| entries.map(|entry| entry.unwrap().path()).collect())
        .unwrap_or_default();
    names.sort();
    let mut hasher = std::collections::hash_map::DefaultHasher::new();
    let mut broken = false;
    for name in names {
        let text = fs::read_to_string(&name).unwrap_or_default();
        broken |= text.contains(marker);
        name.hash(&mut hasher);
        text.hash(&mut hasher);
    }
    (hasher.finish(), broken)
}

type Shared = Rc<RefCell<World>>;

struct FakeService(Shared);

impl VectorService for FakeService {
    fn is_active(&mut self) -> Result<bool, String> {
        Ok(self.0.borrow().runs())
    }
    fn enable_and_start(&mut self) -> Result<(), String> {
        let mut world = self.0.borrow_mut();
        world.calls.push("start");
        world.start();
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
        world.start();
        world.active = !world.dead_after_restart;
        world.reloaded = 0.0;
        world.errors = 0.0;
        world.config_load_errors = 0.0;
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
        if !world.runs() {
            return Err("connection refused".into());
        }
        world.scrapes += 1;
        if let Some((dir, marker, seen)) = world.breaker.clone() {
            let (state, broken) = folder_state(&dir, marker);
            if state != seen {
                world.breaker = Some((dir, marker, state));
                if broken {
                    world.errors += 1.0;
                } else {
                    world.reloaded += 1.0;
                }
            }
        } else if world.scrapes == 2 {
            match world.reload {
                Reload::Confirm => world.reloaded += 1.0,
                Reload::Refuse => world.errors += 1.0,
                Reload::Hang => {}
                Reload::StaleRefusalThenConfirm => {
                    world.errors += 1.0;
                    world.config_load_errors += 1.0;
                }
            }
        }
        if world.scrapes == 3 && world.reload == Reload::StaleRefusalThenConfirm {
            world.reloaded += 1.0;
        }
        Ok(VectorMetrics {
            reloaded_total: world.reloaded,
            reload_errors_total: world.errors,
            config_load_errors_total: world.config_load_errors,
            errors_total: world.errors,
            discarded_events_total: 0.0,
            uptime_seconds: None,
        })
    }

    /// As the socket's: no reading while Vector is not running.
    fn read_errors(&self) -> Result<ReadErrors, String> {
        let world = self.0.borrow();
        if !world.active {
            return Err("Vector has sent no metrics".into());
        }
        world
            .read_errors
            .clone()
            .ok_or_else(|| "Vector has sent no metrics".to_string())
    }
}

/// Refuses a set that holds an input naming no component, a file containing `INVALID`, a file
/// `needs_<x>` without `<x>.json`, or a reference to a secret the staged secrets file lacks. Its message repeats every secret
/// value, which the report must not. It records the name of every file it was shown.
struct FakeValidator {
    calls: Rc<RefCell<usize>>,
    seen: Rc<RefCell<Vec<String>>>,
}

impl Validator for FakeValidator {
    fn validate(&mut self, files: &[PathBuf], dirs: &[PathBuf]) -> Result<(), String> {
        *self.calls.borrow_mut() += 1;
        // Like Vector, every file of a configuration folder (the `local` folder) joins the set;
        // the fake reads only JSON.
        let mut files = files.to_vec();
        for dir in dirs {
            let mut local: Vec<PathBuf> = fs::read_dir(dir)
                .map_err(|error| format!("Config file not found in path: {error}"))?
                .map(|entry| entry.unwrap().path())
                .filter(|path| path.extension().is_some_and(|e| e == "json"))
                .collect();
            local.sort();
            files.extend(local);
        }
        let files = files.as_slice();
        let base = fs::read_to_string(&files[0]).unwrap();
        let base: Value = serde_json::from_str(&base).unwrap();
        let secrets_path = base["secret"]["store"]["path"].as_str().unwrap();
        let secrets: BTreeMap<String, String> =
            serde_json::from_slice(&fs::read(secrets_path).unwrap()).unwrap();
        let names: Vec<String> = files
            .iter()
            .map(|f| f.file_name().unwrap().to_string_lossy().into_owned())
            .collect();
        self.seen.borrow_mut().extend(names.iter().cloned());
        // Like Vector: every input names a component of the set (`<id>` or `<id>.<output>`).
        let parsed: Vec<Value> = files
            .iter()
            .filter_map(|file| serde_json::from_str(&fs::read_to_string(file).ok()?).ok())
            .collect();
        let sections = ["sources", "transforms", "sinks"];
        let ids: Vec<&String> = parsed
            .iter()
            .flat_map(|file| sections.iter().filter_map(|s| file.get(*s)?.as_object()))
            .flat_map(|table| table.keys())
            .collect();
        for table in parsed
            .iter()
            .flat_map(|file| sections.iter().filter_map(|s| file.get(*s)?.as_object()))
        {
            for (id, component) in table {
                for input in component["inputs"].as_array().into_iter().flatten() {
                    let input = input.as_str().unwrap();
                    let target = input.split('.').next().unwrap();
                    if !ids.iter().any(|id| id.as_str() == target) {
                        return Err(format!("input '{input}' of '{id}' does not exist"));
                    }
                }
            }
        }
        // Like Vector: what only one component may have (a Windows event log channel, a port),
        // named here `CLAIMS_<what>`, claimed by two is refused.
        let mut claimed: Vec<String> = Vec::new();
        for file in &files[1..] {
            let text = fs::read_to_string(file).unwrap();
            let mut rest = text.as_str();
            while let Some(start) = rest.find("CLAIMS_") {
                let what = rest[start + 7..]
                    .split(|c: char| !c.is_ascii_alphanumeric())
                    .next()
                    .unwrap()
                    .to_string();
                if claimed.contains(&what) {
                    return Err(format!(
                        "Resource `{what}` is claimed by multiple components"
                    ));
                }
                claimed.push(what);
                rest = &rest[start + 7..];
            }
        }
        for file in &files[1..] {
            let text = fs::read_to_string(file).unwrap();
            let leak = secrets.values().cloned().collect::<Vec<_>>().join(",");
            if text.contains("INVALID") {
                return Err(format!("{}: bad VRL near {leak}", file.display()));
            }
            if let Some(start) = text.find("needs_") {
                let needed = text[start + 6..]
                    .split(|c: char| !c.is_ascii_alphanumeric())
                    .next()
                    .unwrap();
                if !names.contains(&format!("{needed}.json")) {
                    return Err(format!("input {needed} does not exist"));
                }
            }
            let mut rest = text.as_str();
            while let Some(start) = rest.find("SECRET[store.") {
                let key = rest[start + 13..].split(']').next().unwrap();
                if !secrets.contains_key(key) {
                    return Err(format!("secret {key} not found"));
                }
                rest = &rest[start + 13..];
            }
        }
        Ok(())
    }
}

/// A fresh folder for one host's state.
fn scratch_dir() -> PathBuf {
    scratch_dir_in(&std::env::temp_dir())
}

fn scratch_dir_in(base: &Path) -> PathBuf {
    let dir = base.join(format!(
        "hsm-apply-{}-{}",
        std::process::id(),
        NEXT.fetch_add(1, Ordering::SeqCst)
    ));
    let _ = fs::remove_dir_all(&dir);
    dir
}

fn host_policy() -> Policy {
    Policy::parse(r#"{"sinkHosts": ["logs.example.com"], "journaldUnits": ["nginx.service"]}"#)
        .unwrap()
}

/// A Vector that is not running and confirms every reload.
fn new_world() -> Shared {
    Rc::new(RefCell::new(World {
        active: false,
        reload: Reload::Confirm,
        dead_after_restart: false,
        scrapes: 0,
        reloaded: 0.0,
        errors: 0.0,
        config_load_errors: 0.0,
        calls: Vec::new(),
        read_errors: Some(ReadErrors::default()),
        breaker: None,
        exited: false,
    }))
}

struct Host {
    dir: PathBuf,
    world: Shared,
    validations: Rc<RefCell<usize>>,
    seen: Rc<RefCell<Vec<String>>>,
    policy: Policy,
    applier: Applier<FakeValidator, FakeService, FakeMetrics>,
}

impl Host {
    fn new() -> Host {
        Self::with_user(None)
    }

    fn with_user(vector_user: Option<(u32, u32)>) -> Host {
        Self::in_dir(scratch_dir(), vector_user)
    }

    fn in_dir(dir: PathBuf, vector_user: Option<(u32, u32)>) -> Host {
        let world = new_world();
        let validations = Rc::new(RefCell::new(0));
        let seen = Rc::new(RefCell::new(Vec::new()));
        let applier = fake_applier(&dir, &world, &validations, &seen, vector_user);
        Host {
            dir,
            world,
            validations,
            seen,
            policy: host_policy(),
            applier,
        }
    }
}

fn fake_applier(
    dir: &Path,
    world: &Shared,
    validations: &Rc<RefCell<usize>>,
    seen: &Rc<RefCell<Vec<String>>>,
    vector_user: Option<(u32, u32)>,
) -> Applier<FakeValidator, FakeService, FakeMetrics> {
    Applier {
        layout: Layout {
            state_dir: dir.join("hsm-vector"),
            vector_bin: PathBuf::from("/nonexistent/vector"),
            vector_user,
        },
        validator: FakeValidator {
            calls: Rc::clone(validations),
            seen: Rc::clone(seen),
        },
        service: FakeService(Rc::clone(world)),
        metrics: FakeMetrics(Rc::clone(world)),
        timeouts: Timeouts {
            reload: Duration::from_millis(300),
            start: Duration::from_millis(300),
            poll: Duration::from_millis(10),
        },
        containers: Default::default(),
    }
}

impl Host {
    fn apply(
        &mut self,
        configuration: &HostConfiguration,
    ) -> hsm_linux_probe_logs::apply::ApplyReport {
        {
            let mut world = self.world.borrow_mut();
            world.scrapes = 0;
            world.calls.clear();
        }
        self.seen.borrow_mut().clear();
        let policy = self.policy.clone();
        self.applier.apply(configuration, &policy)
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

    /// The same, none before the first apply.
    fn config_names_or_none(&self) -> Vec<String> {
        match self.applier.layout.config_dir().is_dir() {
            true => self.config_names(),
            false => Vec::new(),
        }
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

fn file(name: &str, version: &str, spec: Value) -> ConfigFile {
    ConfigFile {
        name: name.into(),
        version: version.into(),
        spec,
    }
}

/// A configuration from a server that names the sources it keeps (#2102): none here.
fn configuration(version: &str, files: Vec<ConfigFile>) -> HostConfiguration {
    HostConfiguration {
        version: version.into(),
        files,
        secrets: Secrets(BTreeMap::from([
            ("short_user".into(), "writer".into()),
            ("short_password".into(), "pw-not-real".into()),
        ])),
        known_sources: Some(BTreeSet::new()),
    }
}

/// The same, with the component ids of the sources the product keeps but the host does not run.
fn configuration_knowing(
    version: &str,
    files: Vec<ConfigFile>,
    known: &[&str],
) -> HostConfiguration {
    HostConfiguration {
        known_sources: Some(known.iter().map(|id| id.to_string()).collect()),
        ..configuration(version, files)
    }
}

/// A file source reading `pattern`, shipped by the files sink.
fn app_with(pattern: &str) -> Value {
    json!({
        "sources": {
            "app": {
                "type": "file",
                "include": [pattern],
                "maxLineBytes": 4096,
                "retentionSecs": 86400
            }
        },
        "sinks": {
            "s": {
                "type": "http",
                "inputs": ["app"],
                "uri": "https://logs.example.com/insert/jsonline",
                "auth": {"strategy": "basic", "user": "SECRET[store.short_user]", "password": "SECRET[store.short_password]"}
            }
        }
    })
}

fn app() -> Value {
    app_with("/var/log/hsm/app/*.log")
}

/// A remap of `app` whose VRL is `source` (the fake validator reads `INVALID` and `needs_<x>`).
fn remap(id: &str, source: &str) -> Value {
    json!({"transforms": {id: {"type": "remap", "inputs": ["app"], "source": source}}})
}

fn rendered(spec: &Value) -> String {
    schema::render(
        spec,
        &Policy::parse(r#"{"sinkHosts": ["logs.example.com"]}"#).unwrap(),
    )
    .unwrap()
}

fn mode(path: &Path) -> u32 {
    fs::metadata(path).unwrap().permissions().mode() & 0o777
}

#[test]
fn the_first_configuration_starts_vector_with_its_files_logins_and_base() {
    let mut host = Host::new();
    let report = host.apply(&configuration("v1", vec![file("app.json", "r1", app())]));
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
    assert_eq!(host.config("app.json"), Some(rendered(&app())));
    assert_eq!(host.config_names(), vec!["00-base.json", "app.json"]);
    let layout = &host.applier.layout;
    let base: Value = serde_json::from_str(&host.config("00-base.json").unwrap()).unwrap();
    assert_eq!(base["data_dir"], json!(layout.data_dir()));
    assert_eq!(base["api"]["enabled"], false);
    // Metrics go to the helper's unix socket, never to a TCP port.
    assert_eq!(base["sinks"]["hsm_metrics"]["type"], "socket");
    assert_eq!(base["sinks"]["hsm_metrics"]["mode"], "unix");
    assert_eq!(
        base["sinks"]["hsm_metrics"]["path"],
        json!(layout.metrics_socket())
    );
    assert_eq!(
        base["sinks"]["hsm_metrics"]["inputs"],
        json!(["hsm_metric_series"])
    );
    assert_eq!(base["secret"]["store"]["type"], "file");
    assert_eq!(
        base["secret"]["store"]["path"],
        json!(layout.secrets_file())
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

/// With Vector's own user, what Vector reads is root's with Vector's group reading it, and only
/// the data directory is Vector's.
#[test]
fn vectors_group_reads_what_the_helper_writes() {
    // Our own uid and primary gid: a chown to them always succeeds.
    let probe = std::env::temp_dir().join(format!("hsm-apply-ids-{}", std::process::id()));
    fs::write(&probe, b"").unwrap();
    let (uid, gid) = {
        let metadata = fs::metadata(&probe).unwrap();
        (metadata.uid(), metadata.gid())
    };
    fs::remove_file(&probe).unwrap();
    let mut host = Host::with_user(Some((uid, gid)));
    let report = host.apply(&configuration("v1", vec![file("app.json", "r1", app())]));
    assert!(report.complete(), "{report:#?}");
    let layout = &host.applier.layout;
    for path in [
        layout.secrets_file(),
        layout.config_dir().join("app.json"),
        layout.config_dir().join("00-base.json"),
        layout.staging_dir().join("secrets.json"),
    ] {
        let metadata = fs::metadata(&path).unwrap();
        assert_eq!(
            (mode(&path), metadata.gid()),
            (0o640, gid),
            "{}",
            path.display()
        );
    }
    for dir in [
        layout.state_dir.clone(),
        layout.config_dir(),
        layout.staging_dir(),
    ] {
        assert_eq!(mode(&dir), 0o750, "{}", dir.display());
    }
    assert_eq!(mode(&layout.data_dir()), 0o700);
    // An existing data directory is never changed.
    fs::set_permissions(layout.data_dir(), fs::Permissions::from_mode(0o755)).unwrap();
    host.apply(&configuration("v2", vec![file("app.json", "r1", app())]));
    assert_eq!(mode(&host.applier.layout.data_dir()), 0o755);
}

/// What the schema or the policy refuses never reaches `vector validate`, and the last good
/// version stays.
#[test]
fn a_spec_outside_the_schema_is_refused_before_validate() {
    let mut host = Host::new();
    host.apply(&configuration("v1", vec![file("app.json", "r1", app())]));
    let mut exec_secret = app();
    exec_secret["secret"] = json!({"x": {"type": "exec", "command": ["/bin/touch", "/tmp/x"]}});
    let report = host.apply(&configuration(
        "v2",
        vec![
            file("app.json", "r2", exec_secret),
            file(
                "evil.json",
                "r2",
                json!({"sources": {"e": {"type": "exec", "command": ["id"]}}}),
            ),
            file(
                "shadow.json",
                "r2",
                app_with("/etc/shadow")
                    .to_string()
                    .replace("\"app\"", "\"shadow\"")
                    .replace("\"s\"", "\"t\"")
                    .parse()
                    .unwrap(),
            ),
        ],
    ));
    for name in ["app.json", "evil.json", "shadow.json"] {
        assert!(
            matches!(report.files[name], FileOutcome::Refused { .. }),
            "{name}: {report:#?}"
        );
        if name != "app.json" {
            assert!(!host.seen.borrow().contains(&name.to_string()), "{name}");
        }
    }
    let FileOutcome::Refused { reason, kept, .. } = &report.files["app.json"] else {
        unreachable!()
    };
    assert!(reason.contains("unknown field `secret`"), "{reason}");
    assert_eq!(kept.as_deref(), Some("r1"));
    assert_eq!(host.config("app.json"), Some(rendered(&app())));
    assert_eq!(host.config("evil.json"), None);
    let FileOutcome::Refused { reason, .. } = &report.files["shadow.json"] else {
        unreachable!()
    };
    assert!(reason.contains("readRoots"), "{reason}");
}

/// A policy narrowed after a file was applied: Vector stops, the file goes, and a configuration
/// within the new policy starts it again.
#[test]
fn a_file_the_narrowed_policy_no_longer_allows_stops_vector_and_goes() {
    let mut host = Host::new();
    let first = configuration(
        "v1",
        vec![
            file("app.json", "r1", app()),
            file(
                "other.json",
                "r1",
                json!({"sources": {"web": {"type": "journald", "includeUnits": ["nginx.service"]}}}),
            ),
        ],
    );
    assert!(host.apply(&first).complete());
    host.policy = Policy::parse(
        r#"{"sinkHosts": ["store.example.org"], "journaldUnits": ["nginx.service"]}"#,
    )
    .unwrap();
    let report = host.apply(&first);
    assert_eq!(report.vector, VectorOutcome::Started, "{report:#?}");
    assert_eq!(host.calls(), vec!["stop", "start"]);
    let FileOutcome::Refused { reason, kept, .. } = &report.files["app.json"] else {
        panic!("{report:#?}")
    };
    assert!(reason.contains("sinkHosts"), "{reason}");
    assert_eq!(kept, &None);
    assert_eq!(host.config("app.json"), None);
    assert!(host.config("other.json").is_some());
    // Nothing left that runs: stopped, not started.
    let only_app = configuration("v2", vec![file("app.json", "r1", app())]);
    host.policy = Policy::default();
    let _ = host.apply(&only_app);
    assert_eq!(host.config_names(), vec!["00-base.json"]);
}

/// Every non-empty login is removed from a refusal, however short, and one that is part of
/// another does not leave the rest of the longer one behind.
#[test]
fn a_refusal_quotes_no_login_however_short() {
    let mut host = Host::new();
    let mut desired = configuration(
        "v1",
        vec![
            file("app.json", "r1", app()),
            file("x.json", "r1", remap("x", ".x = \"INVALID\"")),
        ],
    );
    desired.secrets.0.insert("one".into(), "Q".into());
    desired.secrets.0.insert("two".into(), "Q7".into());
    desired.secrets.0.insert("inner".into(), "writ".into());
    let report = host.apply(&desired);
    let FileOutcome::Refused { reason, .. } = &report.files["x.json"] else {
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
    let configuration = configuration("v1", vec![file("app.json", "r1", app())]);
    host.apply(&configuration);
    let report = host.apply(&configuration);
    assert_eq!(report.vector, VectorOutcome::Unchanged);
    assert!(host.calls().is_empty(), "{:?}", host.calls());
}

#[test]
fn a_changed_file_is_reloaded_and_confirmed() {
    let mut host = Host::new();
    host.apply(&configuration("v1", vec![file("app.json", "r1", app())]));
    let changed = app_with("/var/log/hsm/app/*.txt");
    let report = host.apply(&configuration(
        "v2",
        vec![file("app.json", "r2", changed.clone())],
    ));
    assert_eq!(report.vector, VectorOutcome::Reloaded, "{report:#?}");
    assert!(
        host.calls().is_empty(),
        "the folder watch reloads, no call: {:?}",
        host.calls()
    );
    assert_eq!(host.config("app.json"), Some(rendered(&changed)));
}

#[test]
fn an_invalid_file_is_refused_and_the_last_good_one_stays() {
    let mut host = Host::new();
    host.apply(&configuration(
        "v1",
        vec![
            file("app.json", "r1", app()),
            file("b.json", "r1", remap("b", ".")),
        ],
    ));
    let mut invalid = app();
    invalid["transforms"] = remap("x", ".x = \"INVALID\"")["transforms"].clone();
    invalid["sinks"]["s"]["inputs"] = json!(["x"]);
    let b2 = remap("b", ".b = 2");
    let report = host.apply(&configuration(
        "v2",
        vec![
            file("app.json", "r2", invalid),
            file("b.json", "r2", b2.clone()),
            file("new.json", "r2", json!("not an object")),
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
    assert_eq!(host.config("app.json"), Some(rendered(&app())));
    assert_eq!(host.config("b.json"), Some(rendered(&b2)));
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
            file("a.json", "r1", remap("a", ".x = \"needs_b\"")),
            file("b.json", "r1", app()),
        ],
    ));
    assert!(report.complete(), "{report:#?}");
    assert_eq!(
        host.config_names(),
        vec!["00-base.json", "a.json", "b.json"]
    );
    // b.json cannot go while the a.json in effect needs it (its new version is refused).
    let report = host.apply(&configuration(
        "v2",
        vec![file("a.json", "r2", source("own", ".x = \"INVALID\""))],
    ));
    assert!(
        matches!(
            report.files["a.json"],
            FileOutcome::Refused { kept: Some(_), .. }
        ),
        "{report:#?}"
    );
    assert!(
        matches!(report.files["b.json"], FileOutcome::RemovalRefused { .. }),
        "{report:#?}"
    );
    assert!(host.config("b.json").is_some());
}

/// A file source `src-<name>` under `/var/log/hsm/<name>` and its stamp remap `stamp-<name>`
/// (VRL `vrl`), as the server sends one file per source.
fn source(name: &str, vrl: &str) -> Value {
    source_at(name, &format!("/var/log/hsm/{name}/*.log"), vrl)
}

fn source_at(name: &str, pattern: &str, vrl: &str) -> Value {
    json!({
        "sources": {format!("src-{name}"): {
            "type": "file", "include": [pattern], "maxLineBytes": 4096, "retentionSecs": 86400
        }},
        "transforms": {format!("stamp-{name}"): {
            "type": "remap", "inputs": [format!("src-{name}")], "source": vrl
        }}
    })
}

/// The shared pipeline: a masking remap over every stamp (a runtime error goes to
/// `mask.dropped`), a remap marking those lines, and the store.
fn pipeline(stamps: &[&str]) -> Value {
    json!({
        "transforms": {
            "mask": {"type": "remap", "inputs": stamps, "source": ".",
                     "dropOnError": true, "rerouteDropped": true},
            "mask_failed": {"type": "remap", "inputs": ["mask.dropped"],
                            "source": ".mask_failed = true", "dropOnAbort": false}
        },
        "sinks": {
            "store": {
                "type": "http",
                "inputs": ["mask", "mask_failed"],
                "uri": "https://logs.example.com/insert/jsonline",
                "auth": {"strategy": "basic", "user": "SECRET[store.short_user]", "password": "SECRET[store.short_password]"}
            }
        }
    })
}

fn inputs_of(host: &Host, name: &str, section: &str, id: &str) -> Value {
    let text = host
        .config(name)
        .unwrap_or_else(|| panic!("{name} is not in effect"));
    serde_json::from_str::<Value>(&text).unwrap()[section][id]["inputs"].clone()
}

/// The computer's own log where nobody has allowed it: the other source is shipped and the
/// configuration counts as applied; once the policy allows it, it is read from its new lines on.
#[test]
fn a_system_log_not_allowed_yet_is_no_failed_apply() {
    let mut host = Host::new();
    let system = |id: &str| {
        let mut spec = source(id, ".a = 1");
        spec["sources"][format!("src-{id}")] = json!({"type": "journald", "wholeJournal": true});
        spec
    };
    let wanted = configuration(
        "v1",
        vec![
            file("a.json", "r1", source("a", ".a = 1")),
            file("system.json", "r1", system("sys")),
            file("pipeline.json", "r1", pipeline(&["stamp-a", "stamp-sys"])),
        ],
    );
    let report = host.apply(&wanted);
    assert_eq!(report.vector, VectorOutcome::Started, "{report:#?}");
    assert!(report.complete(), "{report:#?}");
    assert!(!report.retry_wanted());
    assert!(report.pruned.is_empty(), "{report:#?}");
    assert_eq!(hsm_linux_probe_logs::report::problem_of(&report), None);
    assert!(host.config("a.json").is_some());
    assert_eq!(host.config("system.json"), None);
    let why = report.not_in_effect("system.json").unwrap();
    assert!(why.contains("'*' is not in journaldUnits of "), "{why}");

    // Another refusal beside it is a failed apply as before, and names only itself.
    let mut files = wanted.files.clone();
    files.push(file(
        "b.json",
        "r1",
        source_at("b", "/etc/b/*.log", ".b = 1"),
    ));
    let report = host.apply(&configuration("v2", files));
    assert!(!report.complete());
    let problem = hsm_linux_probe_logs::report::problem_of(&report).unwrap();
    assert!(
        problem.contains("readRoots") && !problem.contains("journaldUnits"),
        "{problem}"
    );

    host.policy =
        Policy::parse(r#"{"sinkHosts": ["logs.example.com"], "journaldUnits": ["*"]}"#).unwrap();
    let report = host.apply(&wanted);
    assert!(
        report.complete() && report.not_in_effect("system.json").is_none(),
        "{report:#?}"
    );
    let text: Value = serde_json::from_str(&host.config("system.json").unwrap()).unwrap();
    assert_eq!(
        text["sources"]["src-sys"],
        json!({"type": "journald", "since_now": true, "extra_args": ["--boot=all", "--merge"]})
    );
}

/// The computer's own log the only source (a template of it alone, the convention switched off):
/// not allowed yet, the pipeline has nothing left to run, and that waits with it, no failed apply.
#[test]
fn a_pipeline_that_reads_only_the_waiting_system_log_waits_too() {
    let mut host = Host::new();
    let mut system = source("sys", ".a = 1");
    system["sources"]["src-sys"] = json!({"type": "journald", "wholeJournal": true});
    let wanted = configuration(
        "v1",
        vec![
            file("system.json", "r1", system),
            file("pipeline.json", "r1", pipeline(&["stamp-sys"])),
        ],
    );
    let report = host.apply(&wanted);
    assert!(report.complete(), "{report:#?}");
    assert_eq!(hsm_linux_probe_logs::report::problem_of(&report), None);
    assert!(
        report.files["pipeline.json"].waits_for_system_log(),
        "{report:#?}"
    );

    // A pipeline emptied for another reason too stays a failed apply.
    let wanted = configuration(
        "v2",
        vec![
            file("system.json", "r1", {
                let mut spec = source("sys", ".a = 1");
                spec["sources"]["src-sys"] = json!({"type": "journald", "wholeJournal": true});
                spec
            }),
            file("b.json", "r1", source_at("b", "/etc/b/*.log", ".b = 1")),
            file("pipeline.json", "r1", pipeline(&["stamp-sys", "stamp-b"])),
        ],
    );
    let report = host.apply(&wanted);
    assert!(!report.complete(), "{report:#?}");
    assert!(!report.files["pipeline.json"].waits_for_system_log());
}

/// One source outside the policy: it is refused, the pipeline stops reading it and ships the
/// other one, and the report says what was taken out.
#[test]
fn a_source_the_policy_refuses_leaves_the_shared_pipeline_running() {
    let mut host = Host::new();
    let report = host.apply(&configuration(
        "v1",
        vec![
            file("a.json", "r1", source("a", ".a = 1")),
            file("b.json", "r1", source_at("b", "/etc/b/*.log", ".b = 1")),
            file("pipeline.json", "r1", pipeline(&["stamp-a", "stamp-b"])),
        ],
    ));
    assert_eq!(report.vector, VectorOutcome::Started, "{report:#?}");
    let FileOutcome::Refused { reason, kept, .. } = &report.files["b.json"] else {
        panic!("{report:#?}")
    };
    assert!(reason.contains("readRoots"), "{reason}");
    assert_eq!(kept, &None);
    for name in ["a.json", "pipeline.json"] {
        assert_eq!(
            report.files[name],
            FileOutcome::Applied {
                version: "r1".into()
            },
            "{report:#?}"
        );
    }
    assert_eq!(
        report.pruned["pipeline.json"],
        vec!["'mask' no longer reads 'stamp-b' (not in effect)"]
    );
    assert!(!report.complete());
    assert_eq!(
        inputs_of(&host, "pipeline.json", "transforms", "mask"),
        json!(["stamp-a"])
    );
    assert_eq!(
        inputs_of(&host, "pipeline.json", "transforms", "mask_failed"),
        json!(["mask.dropped"])
    );
    assert_eq!(host.config("b.json"), None);
    assert_eq!(report.sources["src-b"], "b.json");

    // The same configuration again: nothing to change, still reported.
    let again = host.apply(&configuration(
        "v1",
        vec![
            file("a.json", "r1", source("a", ".a = 1")),
            file("b.json", "r1", source_at("b", "/etc/b/*.log", ".b = 1")),
            file("pipeline.json", "r1", pipeline(&["stamp-a", "stamp-b"])),
        ],
    ));
    assert_eq!(again.vector, VectorOutcome::Unchanged, "{again:#?}");
    assert_eq!(again.pruned, report.pruned);

    // The source fixed: the pipeline reads both again.
    let fixed = host.apply(&configuration(
        "v2",
        vec![
            file("a.json", "r1", source("a", ".a = 1")),
            file("b.json", "r2", source("b", ".b = 1")),
            file("pipeline.json", "r1", pipeline(&["stamp-a", "stamp-b"])),
        ],
    ));
    assert!(fixed.complete(), "{fixed:#?}");
    assert_eq!(
        inputs_of(&host, "pipeline.json", "transforms", "mask"),
        json!(["stamp-a", "stamp-b"])
    );
}

/// A source Vector refuses: the pipeline, refused with it at first, is tried again without it.
#[test]
fn a_source_vector_refuses_leaves_the_shared_pipeline_running() {
    let mut host = Host::new();
    let report = host.apply(&configuration(
        "v1",
        vec![
            file("a.json", "r1", source("a", ".a = 1")),
            file("b.json", "r1", source("b", ".b = \"INVALID\"")),
            file("pipeline.json", "r1", pipeline(&["stamp-a", "stamp-b"])),
        ],
    ));
    assert_eq!(report.vector, VectorOutcome::Started, "{report:#?}");
    let FileOutcome::Refused { reason, .. } = &report.files["b.json"] else {
        panic!("{report:#?}")
    };
    assert!(reason.contains("bad VRL"), "{reason}");
    assert!(
        matches!(report.files["pipeline.json"], FileOutcome::Applied { .. }),
        "{report:#?}"
    );
    assert_eq!(
        inputs_of(&host, "pipeline.json", "transforms", "mask"),
        json!(["stamp-a"])
    );
    assert_eq!(
        report.pruned["pipeline.json"],
        vec!["'mask' no longer reads 'stamp-b' (not in effect)"]
    );

    // Its last good version in effect: the pipeline keeps reading that one.
    let fixed = host.apply(&configuration(
        "v2",
        vec![
            file("a.json", "r1", source("a", ".a = 1")),
            file("b.json", "r2", source("b", ".b = 1")),
            file("pipeline.json", "r1", pipeline(&["stamp-a", "stamp-b"])),
        ],
    ));
    assert!(fixed.complete(), "{fixed:#?}");
    let broken = host.apply(&configuration(
        "v3",
        vec![
            file("a.json", "r1", source("a", ".a = 1")),
            file("b.json", "r3", source("b", ".b = \"INVALID\"")),
            file("pipeline.json", "r1", pipeline(&["stamp-a", "stamp-b"])),
        ],
    ));
    assert!(
        matches!(&broken.files["b.json"], FileOutcome::Refused { kept: Some(kept), .. } if kept == "r2"),
        "{broken:#?}"
    );
    assert!(broken.pruned.is_empty(), "{broken:#?}");
    assert_eq!(
        inputs_of(&host, "pipeline.json", "transforms", "mask"),
        json!(["stamp-a", "stamp-b"])
    );
}

/// No source left: the pipeline has nothing to run, is refused, and goes from effect.
#[test]
fn a_pipeline_with_no_source_left_is_refused_and_goes() {
    let mut host = Host::new();
    assert!(host
        .apply(&configuration(
            "v1",
            vec![
                file("a.json", "r1", source("a", ".a = 1")),
                file("pipeline.json", "r1", pipeline(&["stamp-a", "stamp-b"])),
            ],
        ))
        .files
        .values()
        .all(|outcome| matches!(outcome, FileOutcome::Applied { .. })));
    assert!(host.config("pipeline.json").is_some());
    let report = host.apply(&configuration(
        "v2",
        vec![
            file("b.json", "r1", source_at("b", "/etc/b/*.log", ".b = 1")),
            file("pipeline.json", "r1", pipeline(&["stamp-a", "stamp-b"])),
        ],
    ));
    let FileOutcome::Refused { reason, kept, .. } = &report.files["pipeline.json"] else {
        panic!("{report:#?}")
    };
    assert!(reason.contains("nothing of it is left to run"), "{reason}");
    assert!(reason.contains("'store' dropped"), "{reason}");
    assert_eq!(kept, &None);
    assert_eq!(report.files["a.json"], FileOutcome::Removed);
    assert_eq!(host.config_names(), vec!["00-base.json"]);
    assert_eq!(report.vector, VectorOutcome::Stopped, "{report:#?}");
}

#[test]
fn a_reload_that_never_completes_is_followed_by_a_restart() {
    let mut host = Host::new();
    host.apply(&configuration("v1", vec![file("app.json", "r1", app())]));
    host.world.borrow_mut().reload = Reload::Hang;
    let report = host.apply(&configuration(
        "v2",
        vec![file("app.json", "r2", app_with("/var/log/hsm/app/*.out"))],
    ));
    assert_eq!(report.vector, VectorOutcome::Restarted, "{report:#?}");
    assert_eq!(host.calls(), vec!["restart"]);
    assert!(host.config("app.json").unwrap().contains("*.out"));
}

#[test]
fn a_reload_vector_refuses_puts_the_last_good_files_back() {
    let mut host = Host::new();
    host.apply(&configuration("v1", vec![file("app.json", "r1", app())]));
    host.world.borrow_mut().reload = Reload::Refuse;
    let report = host.apply(&configuration(
        "v2",
        vec![file("app.json", "r2", app_with("/var/log/hsm/app/*.out"))],
    ));
    assert!(
        matches!(report.vector, VectorOutcome::RolledBack { .. }),
        "{report:#?}"
    );
    assert!(matches!(
        report.files["app.json"],
        FileOutcome::Refused { .. }
    ));
    assert_eq!(host.config("app.json"), Some(rendered(&app())));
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

/// A refusal Vector counts after the change was taken but of the configuration as it was before
/// (its own folder watch reloading an earlier state of `local`, CI run 48289393927) is not the
/// change's: what is on disk validates, so the apply waits for the reload of the change.
#[test]
fn a_refusal_of_what_was_on_disk_before_the_change_is_not_taken_for_its_own() {
    let mut host = Host::new();
    host.apply(&configuration("v1", vec![file("app.json", "r1", app())]));
    host.world.borrow_mut().reload = Reload::StaleRefusalThenConfirm;
    let changed = app_with("/var/log/hsm/app/*.out");
    let report = host.apply(&configuration(
        "v2",
        vec![file("app.json", "r2", changed.clone())],
    ));
    assert_eq!(report.vector, VectorOutcome::Reloaded, "{report:#?}");
    assert_eq!(
        report.files["app.json"],
        FileOutcome::Applied {
            version: "r2".into()
        }
    );
    assert_eq!(host.config("app.json"), Some(rendered(&changed)));
}

/// A change Vector did refuse is rolled back, and the report names the version kept: the one in
/// effect before, not an empty one (CI run 48289393927 showed `kept: Some("")`).
#[test]
fn a_rolled_back_change_reports_the_version_kept() {
    let mut host = Host::new();
    host.apply(&configuration("v1", vec![file("app.json", "r1", app())]));
    host.world.borrow_mut().reload = Reload::Refuse;
    let report = host.apply(&configuration(
        "v2",
        vec![file("app.json", "r2", app_with("/var/log/hsm/app/*.out"))],
    ));
    match &report.files["app.json"] {
        FileOutcome::Refused { version, kept, .. } => {
            assert_eq!(version, "r2");
            assert_eq!(kept.as_deref(), Some("r1"), "{report:#?}");
        }
        other => panic!("{other:?}"),
    }
}

#[test]
fn a_vector_that_does_not_come_up_is_rolled_back_and_restarted() {
    let mut host = Host::new();
    host.apply(&configuration("v1", vec![file("app.json", "r1", app())]));
    {
        let mut world = host.world.borrow_mut();
        world.reload = Reload::Hang;
        world.dead_after_restart = true;
    }
    let report = host.apply(&configuration(
        "v2",
        vec![file("app.json", "r2", app_with("/var/log/hsm/app/*.out"))],
    ));
    assert!(
        matches!(report.vector, VectorOutcome::RolledBack { .. }),
        "{report:#?}"
    );
    assert_eq!(host.calls(), vec!["restart", "restart"]);
    assert_eq!(host.config("app.json"), Some(rendered(&app())));
    assert!(host.world.borrow().active);
}

#[test]
fn new_logins_alone_are_written_and_reloaded() {
    let mut host = Host::new();
    let mut configuration = configuration("v1", vec![file("app.json", "r1", app())]);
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

/// Vector's configuration folder, name -> text, every entry (a temp file too).
type Folder = BTreeMap<String, String>;

fn folder(dir: &Path) -> Folder {
    fs::read_dir(dir)
        .map(|entries| {
            entries
                .map(|entry| {
                    let entry = entry.unwrap();
                    let text = fs::read_to_string(entry.path()).unwrap_or_default();
                    (entry.file_name().to_string_lossy().into_owned(), text)
                })
                .collect()
        })
        .unwrap_or_default()
}

/// What the helper did, in order, as Vector's folder watch would see it.
#[derive(Debug)]
enum Seen {
    /// A file being written, its bytes not yet in place (where a slow disk's fsync waits), and
    /// the configuration folder at that moment.
    Write { to: PathBuf, config: Folder },
    /// A written file moved to `to`.
    Move { to: PathBuf },
    /// A folder synced.
    Sync(PathBuf),
}

/// The real layout, but every write pauses between its temp file and the rename to look at
/// the configuration folder (#2113).
#[derive(Clone)]
struct Watched {
    layout: Layout,
    seen: Rc<RefCell<Vec<Seen>>>,
}

impl Watched {
    fn write(&self, path: &Path, bytes: &[u8]) -> std::io::Result<()> {
        let mut temp = std::ffi::OsString::from(".");
        temp.push(path.file_name().unwrap());
        temp.push(".tmp");
        let temp = path.with_file_name(temp);
        fs::write(&temp, bytes)?;
        self.seen.borrow_mut().push(Seen::Write {
            to: path.to_path_buf(),
            config: folder(&StateFs::config_dir(&self.layout)),
        });
        fs::rename(&temp, path)
    }
}

impl StateFs for Watched {
    fn state_dir(&self) -> &Path {
        &self.layout.state_dir
    }
    fn base_file(&self, secrets_file: &Path) -> String {
        StateFs::base_file(&self.layout, secrets_file)
    }
    fn own_dir(&self, path: &Path) -> Result<(), String> {
        StateFs::own_dir(&self.layout, path)
    }
    fn prepare_data_dir(&self, path: &Path) -> Result<(), String> {
        StateFs::prepare_data_dir(&self.layout, path)
    }
    fn write_shared(&self, path: &Path, bytes: &[u8]) -> std::io::Result<()> {
        self.write(path, bytes)
    }
    fn write_secrets(&self, path: &Path, secrets: &Secrets) -> std::io::Result<()> {
        self.write(path, &hsm_linux_probe_logs::secrets::render(secrets))
    }
    fn write_private(&self, path: &Path, bytes: &[u8]) -> std::io::Result<()> {
        self.write(path, bytes)
    }
    fn move_into(&self, from: &Path, to: &Path) -> std::io::Result<()> {
        self.seen.borrow_mut().push(Seen::Move {
            to: to.to_path_buf(),
        });
        StateFs::move_into(&self.layout, from, to)
    }
    fn sync_dir(&self, dir: &Path) -> std::io::Result<()> {
        self.seen.borrow_mut().push(Seen::Sync(dir.to_path_buf()));
        StateFs::sync_dir(&self.layout, dir)
    }
}

/// A host whose writes are [`Watched`].
struct WatchedHost {
    dir: PathBuf,
    world: Shared,
    seen: Rc<RefCell<Vec<Seen>>>,
    policy: Policy,
    applier: Applier<FakeValidator, FakeService, FakeMetrics, Watched>,
}

impl WatchedHost {
    fn new() -> WatchedHost {
        let dir = scratch_dir();
        let world = new_world();
        let Applier {
            layout,
            validator,
            service,
            metrics,
            timeouts,
            ..
        } = fake_applier(
            &dir,
            &world,
            &Rc::new(RefCell::new(0)),
            &Rc::new(RefCell::new(Vec::new())),
            None,
        );
        let seen = Rc::new(RefCell::new(Vec::new()));
        WatchedHost {
            dir,
            world,
            seen: Rc::clone(&seen),
            policy: host_policy(),
            applier: Applier {
                layout: Watched { layout, seen },
                validator,
                service,
                metrics,
                timeouts,
                containers: Default::default(),
            },
        }
    }

    fn apply(
        &mut self,
        configuration: &HostConfiguration,
    ) -> hsm_linux_probe_logs::apply::ApplyReport {
        self.world.borrow_mut().scrapes = 0;
        self.seen.borrow_mut().clear();
        let policy = self.policy.clone();
        self.applier.apply(configuration, &policy)
    }

    fn config(&self) -> Folder {
        folder(&self.applier.layout.config_dir())
    }

    /// Every configuration folder a write saw: one of `sets`, and never a temp file. The files
    /// land in Vector's folder in `moves` runs of moves back to back, each followed by one sync of
    /// the folder.
    fn writes_saw_only(&self, sets: &[&Folder], moves: usize) {
        let seen = self.seen.borrow();
        let config = self.applier.layout.config_dir();
        let mut runs = 0;
        let mut in_run = false;
        for step in seen.iter() {
            match step {
                Seen::Move { to } if to.parent() == Some(config.as_path()) => in_run = true,
                Seen::Move { to } => panic!("moved elsewhere: {}", to.display()),
                Seen::Sync(dir) if *dir == config && in_run => {
                    runs += 1;
                    in_run = false;
                }
                Seen::Sync(dir) => panic!("synced {} with no move before it", dir.display()),
                Seen::Write { to, .. } if in_run => {
                    panic!("{} written between two moves into place", to.display())
                }
                Seen::Write { .. } => {}
            }
        }
        assert!(!in_run, "moved into place, never synced: {seen:#?}");
        assert_eq!(runs, moves, "{seen:#?}");
        let writes: Vec<(&PathBuf, &Folder)> = seen
            .iter()
            .filter_map(|step| match step {
                Seen::Write { to, config } => Some((to, config)),
                _ => None,
            })
            .collect();
        assert!(!writes.is_empty(), "no write");
        for (to, config) in writes {
            assert!(
                config.keys().all(|name| !name.starts_with('.')),
                "a temp file in Vector's folder while {} was written: {:?}",
                to.display(),
                config.keys().collect::<Vec<_>>()
            );
            assert!(
                sets.contains(&config),
                "half a set in Vector's folder while {} was written: {:?}",
                to.display(),
                config.keys().collect::<Vec<_>>()
            );
        }
    }
}

impl Drop for WatchedHost {
    fn drop(&mut self) {
        let _ = fs::remove_dir_all(&self.dir);
    }
}

/// Vector reloads on any change in its folder (#2113): a temp file of the helper's there, or
/// the first file of a change in place while the next was still being written, made it reload a
/// set that was not the one applied, and that reload confirmed the apply. Every write here
/// pauses where a slow disk's fsync would: Vector's folder holds the set before the apply or the
/// one after it, whole, and nothing else.
#[test]
fn vector_sees_no_temp_file_and_no_half_written_set() {
    let mut host = WatchedHost::new();
    // The base file, the logins and the application's file, from nothing.
    let report = host.apply(&configuration("v1", vec![file("app.json", "r1", app())]));
    assert_eq!(report.vector, VectorOutcome::Started, "{report:#?}");
    let first = host.config();
    assert_eq!(
        first.keys().collect::<Vec<_>>(),
        vec!["00-base.json", "app.json"]
    );
    // Nothing, then all of it (`applied.json` is written after).
    host.writes_saw_only(&[&Folder::new(), &first], 1);
    assert!(host.seen.borrow().iter().any(
        |step| matches!(step, Seen::Write { to, .. } if *to == host.applier.layout.secrets_file())
    ));

    // Two files and the logins at once.
    let changed = app_with("/var/log/hsm/app/*.txt");
    let more = remap("more", ".more = true");
    let mut second = configuration(
        "v2",
        vec![
            file("app.json", "r2", changed.clone()),
            file("more.json", "r1", more.clone()),
        ],
    );
    second
        .secrets
        .0
        .insert("short_password".into(), "rotated-pw".into());
    let report = host.apply(&second);
    assert_eq!(report.vector, VectorOutcome::Reloaded, "{report:#?}");
    let mut expected = first.clone();
    expected.insert("app.json".into(), rendered(&changed));
    expected.insert("more.json".into(), rendered(&more));
    assert_eq!(host.config(), expected);
    host.writes_saw_only(&[&first, &expected], 1);
}

/// The way back is written the same way: while the last good files are written again, Vector's
/// folder holds the whole refused set, then the whole good one.
#[test]
fn a_rollback_puts_the_last_good_set_back_whole() {
    let mut host = WatchedHost::new();
    host.apply(&configuration("v1", vec![file("app.json", "r1", app())]));
    let good = host.config();
    host.world.borrow_mut().reload = Reload::Refuse;
    let changed = app_with("/var/log/hsm/app/*.out");
    let more = remap("more", ".more = true");
    let report = host.apply(&configuration(
        "v2",
        vec![
            file("app.json", "r2", changed.clone()),
            file("more.json", "r1", more.clone()),
        ],
    ));
    assert!(
        matches!(report.vector, VectorOutcome::RolledBack { .. }),
        "{report:#?}"
    );
    let mut refused = good.clone();
    refused.insert("app.json".into(), rendered(&changed));
    refused.insert("more.json".into(), rendered(&more));
    // Into place, then back.
    host.writes_saw_only(&[&good, &refused], 2);
    assert_eq!(host.config(), good);
}

#[test]
fn a_file_naming_a_login_not_sent_is_refused_and_keeps_the_one_it_names() {
    let mut host = Host::new();
    let mut configuration = configuration("v1", vec![file("app.json", "r1", app())]);
    host.apply(&configuration);
    configuration.secrets.0.remove("short_user");
    configuration.secrets.0.insert("other".into(), "x".into());
    let report = host.apply(&configuration);
    let refused = FileOutcome::Refused {
        version: "r1".into(),
        reason: "it names the login 'short_user', not sent".into(),
        kept: Some("r1".into()),
    };
    assert_eq!(report.files["app.json"], refused, "{report:#?}");
    assert!(!report.complete());
    let written = fs::read_to_string(host.applier.layout.secrets_file()).unwrap();
    assert!(written.contains("short_user"), "the login it names stays");
    assert!(written.contains("other"), "the rest is taken");
    assert_eq!(report.vector, VectorOutcome::Reloaded);
    // Once nothing names it, it goes.
    let mut changed = app();
    changed["sinks"]["s"]["auth"]["user"] = json!("SECRET[store.other]");
    configuration.files = vec![file("app.json", "r2", changed)];
    assert!(host.apply(&configuration).complete());
    let written = fs::read_to_string(host.applier.layout.secrets_file()).unwrap();
    assert!(!written.contains("short_user"));
}

#[test]
fn no_files_stop_vector_and_keep_its_data() {
    let mut host = Host::new();
    host.apply(&configuration("v1", vec![file("app.json", "r1", app())]));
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
    assert!(
        checkpoint.exists(),
        "only the read positions of a source that is gone leave the data directory"
    );
}

/// A file of the `local` folder whose sink reads a component nobody has.
fn broken_local(host: &Host) -> PathBuf {
    let path = host.applier.layout.local_dir().join("broken.json");
    let text =
        json!({"sinks": {"local_broken": {"type": "blackhole", "inputs": ["does_not_exist"]}}});
    fs::write(&path, text.to_string()).unwrap();
    path
}

#[test]
fn a_broken_local_file_holds_every_change_until_it_is_fixed() {
    let mut host = Host::new();
    let first = host.apply(&configuration("v1", vec![file("app.json", "r1", app())]));
    assert_eq!(
        first
            .local
            .as_ref()
            .map(|local| (local.files, local.error.clone())),
        Some((0, None)),
        "{first:#?}"
    );
    let broken = broken_local(&host);
    assert!(first.local_changed(&host.applier.layout.local_dir()));
    let changed = app_with("/var/log/hsm/app/*.txt");
    let report = host.apply(&configuration(
        "v2",
        vec![file("app.json", "r2", changed.clone())],
    ));
    let local = report.local.clone().unwrap();
    assert_eq!(local.files, 1);
    let error = local.error.unwrap();
    assert!(error.contains("does not exist"), "{error}");
    match &report.files["app.json"] {
        FileOutcome::Refused { kept, reason, .. } => {
            assert_eq!(kept.as_deref(), Some("r1"));
            assert!(
                reason.starts_with("held: the local Vector configuration"),
                "{reason}"
            );
        }
        other => panic!("{other:?}"),
    }
    assert_eq!(report.vector, VectorOutcome::Unchanged);
    assert!(
        host.calls().is_empty(),
        "no reload, no restart: {:?}",
        host.calls()
    );
    assert_eq!(host.config("app.json"), Some(rendered(&app())));
    assert!(!report.local_changed(&host.applier.layout.local_dir()));

    fs::remove_file(broken).unwrap();
    assert!(report.local_changed(&host.applier.layout.local_dir()));
    let fixed = host.apply(&configuration(
        "v2",
        vec![file("app.json", "r2", changed.clone())],
    ));
    assert_eq!(fixed.vector, VectorOutcome::Reloaded, "{fixed:#?}");
    assert_eq!(host.config("app.json"), Some(rendered(&changed)));
}

/// A `local` folder others may write is not trusted: reported with why, HSM's changes held without
/// a validate, and applied once the folder is the administrators' again (a permission fixed is a
/// change of the folder).
#[test]
fn a_local_folder_others_may_write_holds_every_change_until_it_is_fixed() {
    let mut host = Host::new();
    host.apply(&configuration("v1", vec![file("app.json", "r1", app())]));
    let local = host.applier.layout.local_dir();
    fs::set_permissions(&local, fs::Permissions::from_mode(0o777)).unwrap();
    let validations = *host.validations.borrow();
    let changed = app_with("/var/log/hsm/app/*.txt");
    let report = host.apply(&configuration(
        "v2",
        vec![file("app.json", "r2", changed.clone())],
    ));
    let error = report.local.clone().unwrap().error.unwrap();
    assert!(
        error.starts_with("not trusted: ") && error.contains("writable by group or others"),
        "{error}"
    );
    match &report.files["app.json"] {
        FileOutcome::Refused { kept, reason, .. } => {
            assert_eq!(kept.as_deref(), Some("r1"));
            assert!(reason.contains("not trusted"), "{reason}");
        }
        other => panic!("{other:?}"),
    }
    assert_eq!(
        *host.validations.borrow(),
        validations,
        "nothing is validated against a folder that is not trusted"
    );
    assert_eq!(report.vector, VectorOutcome::Unchanged);
    assert_eq!(host.config("app.json"), Some(rendered(&app())));
    assert!(!report.local_changed(&local));

    fs::set_permissions(&local, fs::Permissions::from_mode(0o750)).unwrap();
    assert!(
        report.local_changed(&local),
        "a permission fixed is a change"
    );
    let fixed = host.apply(&configuration(
        "v2",
        vec![file("app.json", "r2", changed.clone())],
    ));
    assert_eq!(fixed.vector, VectorOutcome::Reloaded, "{fixed:#?}");
    assert_eq!(fixed.local.unwrap().error, None);
    assert_eq!(host.config("app.json"), Some(rendered(&changed)));
}

/// A file of the `local` folder whose sink reads the source of `app()` (a copy of HSM's logs).
fn local_reading_app(host: &Host) {
    let rendered: Value = serde_json::from_str(&rendered(&app())).unwrap();
    let source = rendered["sources"]
        .as_object()
        .unwrap()
        .keys()
        .next()
        .unwrap();
    let text = json!({"sinks": {"local_copy": {"type": "blackhole", "inputs": [source]}}});
    fs::write(
        host.applier.layout.local_dir().join("copy.json"),
        text.to_string(),
    )
    .unwrap();
}

/// A local file reading a source only the configuration sent has (a fresh host; the same after an
/// empty configuration or a narrowed policy) is judged with that configuration: applied, not held.
#[test]
fn a_local_file_reading_a_source_only_the_configuration_sent_has_is_not_held() {
    let mut host = Host::new();
    fs::create_dir_all(host.applier.layout.local_dir()).unwrap();
    fs::set_permissions(
        host.applier.layout.local_dir(),
        fs::Permissions::from_mode(0o750),
    )
    .unwrap();
    local_reading_app(&host);
    let report = host.apply(&configuration("v1", vec![file("app.json", "r1", app())]));
    assert_eq!(report.vector, VectorOutcome::Started, "{report:#?}");
    assert!(report.complete(), "{report:#?}");
    assert_eq!(
        report
            .local
            .as_ref()
            .map(|local| (local.files, local.error.clone())),
        Some((1, None))
    );
    assert_eq!(host.config("app.json"), Some(rendered(&app())));
}

/// When a login HSM's own set names was not sent, a local file reading one of its sources is not
/// blamed: the file that names it is refused, what is in effect stays, and nothing is held.
#[test]
fn a_local_file_reading_hsms_source_is_not_blamed_for_logins_that_break_the_set() {
    let mut host = Host::new();
    let mut configuration = configuration("v1", vec![file("app.json", "r1", app())]);
    assert!(host.apply(&configuration).complete());
    local_reading_app(&host);
    configuration.secrets.0.remove("short_user");
    let report = host.apply(&configuration);
    assert!(!report.complete());
    assert_eq!(host.config("app.json"), Some(rendered(&app())));
    assert!(
        !report.files.values().any(|outcome| matches!(
            outcome,
            FileOutcome::Refused { reason, .. } if reason.starts_with("held:")
        )),
        "{report:#?}"
    );
    assert_eq!(report.local.unwrap().error, None);
    assert_eq!(report.vector, VectorOutcome::Unchanged);
}

/// Two configured sources, the first shipped to `logs.example.com`, so a narrowed policy refuses it.
fn app_and_web(version: &str) -> HostConfiguration {
    configuration(
        version,
        vec![
            file("app.json", "r1", app()),
            file(
                "other.json",
                "r1",
                json!({"sources": {"web": {"type": "journald", "includeUnits": ["nginx.service"]}}}),
            ),
        ],
    )
}

fn narrow(host: &mut Host) {
    host.policy = Policy::parse(
        r#"{"sinkHosts": ["store.example.org"], "journaldUnits": ["nginx.service"]}"#,
    )
    .unwrap();
}

/// A narrowed policy stops Vector for the file it refuses. A trusted `local` file that reads a login
/// the configuration sent drops is held (it fails with the set the apply reaches), but what is left
/// still loads with it and the logins in effect, so Vector starts again on what it ran before.
#[test]
fn a_hold_starts_vector_again_after_a_narrowed_policy_when_a_trusted_folder_loads_with_the_rest() {
    let mut host = Host::new();
    assert!(host.apply(&app_and_web("v1")).complete());
    let text = json!({"sinks": {"local_login": {
        "type": "blackhole", "inputs": [], "user": "SECRET[store.short_user]"
    }}});
    fs::write(
        host.applier.layout.local_dir().join("login.json"),
        text.to_string(),
    )
    .unwrap();
    narrow(&mut host);
    let mut configuration = app_and_web("v1");
    configuration.secrets.0.remove("short_user");
    let report = host.apply(&configuration);
    let local = report.local.clone().unwrap();
    assert!(
        local.error.as_deref().unwrap().contains("short_user"),
        "{report:#?}"
    );
    assert_eq!(report.vector, VectorOutcome::Started, "{report:#?}");
    assert!(!local.vector_stopped, "{report:#?}");
    assert_eq!(host.calls(), vec!["stop", "start"]);
    assert!(
        matches!(
            &report.files["app.json"],
            FileOutcome::Refused { kept: None, .. }
        ),
        "{report:#?}"
    );
    assert_eq!(host.config("app.json"), None);
    assert!(host.config("other.json").is_some());
    let written = fs::read_to_string(host.applier.layout.secrets_file()).unwrap();
    assert!(written.contains("short_user"), "the logins in effect stay");
}

/// The same with a `local` folder that is not trusted (others may write it) but whose file would
/// load: Vector is never started on it, since it would run that content with the store's logins.
/// It stays stopped, and the folder's line says so.
#[test]
fn a_hold_for_an_untrusted_folder_leaves_vector_stopped_after_a_narrowed_policy_even_if_it_loads() {
    let mut host = Host::new();
    assert!(host.apply(&app_and_web("v1")).complete());
    let text = json!({"sinks": {"local_fine": {"type": "blackhole", "inputs": []}}});
    fs::write(
        host.applier.layout.local_dir().join("fine.json"),
        text.to_string(),
    )
    .unwrap();
    fs::set_permissions(
        host.applier.layout.local_dir(),
        fs::Permissions::from_mode(0o777),
    )
    .unwrap();
    narrow(&mut host);
    let report = host.apply(&app_and_web("v1"));
    let local = report.local.clone().unwrap();
    assert!(local.error.as_deref().unwrap().starts_with("not trusted: "));
    assert_eq!(report.vector, VectorOutcome::Stopped, "{report:#?}");
    assert_eq!(host.calls(), vec!["stop"]);
    assert!(local.vector_stopped, "{report:#?}");
    assert!(
        local.line().contains("Vector is stopped;"),
        "{}",
        local.line()
    );
    assert_eq!(host.config("app.json"), None);
    assert!(host.config("other.json").is_some());
}

/// The same with a broken local file: Vector cannot load what is left with it (it would exit), so it
/// stays stopped, and the folder's line says Vector is stopped, not that it keeps its last good
/// configuration.
#[test]
fn a_hold_after_a_narrowed_policy_says_vector_is_stopped_when_it_cannot_load_the_rest() {
    let mut host = Host::new();
    assert!(host.apply(&app_and_web("v1")).complete());
    broken_local(&host);
    narrow(&mut host);
    let report = host.apply(&app_and_web("v1"));
    assert_eq!(report.vector, VectorOutcome::Stopped, "{report:#?}");
    assert_eq!(host.calls(), vec!["stop"]);
    let local = report.local.clone().unwrap();
    assert!(local.vector_stopped, "{report:#?}");
    assert!(
        local.line().contains("Vector is stopped;"),
        "{}",
        local.line()
    );
}

#[test]
fn no_files_stop_vector_even_with_a_broken_local_file() {
    let mut host = Host::new();
    host.apply(&configuration("v1", vec![file("app.json", "r1", app())]));
    broken_local(&host);
    let report = host.apply(&configuration("v2", Vec::new()));
    assert_eq!(report.vector, VectorOutcome::Stopped, "{report:#?}");
    assert_eq!(report.files["app.json"], FileOutcome::Removed);
    assert_eq!(report.local, None, "a stopped Vector reads no local folder");
    assert_eq!(host.config_names(), vec!["00-base.json"]);
}

/// The checkpoint folders `data/src-<id>` of the sources of `names`, each with a read position,
/// as Vector leaves them.
fn checkpoints(host: &Host, names: &[&str]) {
    for name in names {
        let dir = host.applier.layout.data_dir().join(name);
        fs::create_dir_all(&dir).unwrap();
        fs::write(
            dir.join("checkpoints.json"),
            br#"{"version":"1","checkpoints":[]}"#,
        )
        .unwrap();
    }
}

fn data_names(host: &Host) -> Vec<String> {
    let mut names: Vec<String> = fs::read_dir(host.applier.layout.data_dir())
        .unwrap()
        .map(|e| e.unwrap().file_name().to_string_lossy().into_owned())
        .collect();
    names.sort();
    names
}

fn two_sources() -> Vec<ConfigFile> {
    vec![
        file("a.json", "r1", source("a", ".a = 1")),
        file("b.json", "r1", source("b", ".b = 1")),
        file("pipeline.json", "r1", pipeline(&["stamp-a", "stamp-b"])),
    ]
}

/// #2102: a source the configuration no longer has loses its checkpoint folder once Vector runs
/// without it (a stale folder keeps every file it read counted as read in several sources, so
/// never deleted); every other source keeps its own, and nothing else in the data folder moves.
#[test]
fn a_dropped_source_loses_its_checkpoints_and_the_others_keep_theirs() {
    let mut host = Host::new();
    host.apply(&configuration("v1", two_sources()));
    checkpoints(&host, &["src-a", "src-b", "src-gone-long-ago"]);
    let data = host.applier.layout.data_dir();
    fs::create_dir_all(data.join("buffer").join("v2").join("store")).unwrap();
    fs::create_dir_all(data.join("other")).unwrap();
    fs::write(data.join("src-not-a-folder"), b"x").unwrap();

    let report = host.apply(&configuration(
        "v2",
        vec![
            file("a.json", "r1", source("a", ".a = 1")),
            file("pipeline.json", "r2", pipeline(&["stamp-a"])),
        ],
    ));

    assert_eq!(report.vector, VectorOutcome::Reloaded, "{report:#?}");
    assert_eq!(report.files["b.json"], FileOutcome::Removed);
    assert_eq!(
        report.checkpoints_removed,
        vec!["src-b".to_string(), "src-gone-long-ago".to_string()]
    );
    assert!(report.checkpoint_problems.is_empty(), "{report:#?}");
    assert!(report.complete(), "{report:#?}");
    assert_eq!(
        data_names(&host),
        vec!["buffer", "other", "src-a", "src-not-a-folder"]
    );
    assert!(data.join("buffer").join("v2").join("store").is_dir());
}

/// The same sources in another order (and the same configuration again): every folder stays.
#[test]
fn the_same_sources_in_another_order_keep_every_checkpoint() {
    let mut host = Host::new();
    host.apply(&configuration("v1", two_sources()));
    checkpoints(&host, &["src-a", "src-b"]);

    let mut reordered = two_sources();
    reordered.reverse();
    let report = host.apply(&configuration("v2", reordered));
    assert!(report.checkpoints_removed.is_empty(), "{report:#?}");
    let again = host.apply(&configuration("v2", two_sources()));
    assert_eq!(again.vector, VectorOutcome::Unchanged, "{again:#?}");

    assert!(again.checkpoints_removed.is_empty(), "{again:#?}");
    assert_eq!(data_names(&host), vec!["src-a", "src-b"]);
}

/// A source the configuration still sends keeps its folder even while it is not in effect (the
/// policy refuses it now; a wider policy brings it back where it was).
#[test]
fn a_source_the_policy_refuses_keeps_its_checkpoints() {
    let mut host = Host::new();
    host.apply(&configuration("v1", two_sources()));
    checkpoints(&host, &["src-a", "src-b"]);

    let report = host.apply(&configuration(
        "v2",
        vec![
            file("a.json", "r1", source("a", ".a = 1")),
            file("b.json", "r2", source_at("b", "/etc/b/*.log", ".b = 1")),
            file("pipeline.json", "r1", pipeline(&["stamp-a", "stamp-b"])),
        ],
    ));

    assert!(
        matches!(report.files["b.json"], FileOutcome::Refused { .. }),
        "{report:#?}"
    );
    assert!(report.checkpoints_removed.is_empty(), "{report:#?}");
    assert_eq!(data_names(&host), vec!["src-a", "src-b"]);
}

/// A journal cursor (`checkpoint.txt`) stays: without it a journald source added back reads the
/// whole journal again, and it holds no file a deletion could be blocked by.
#[test]
fn a_dropped_journal_source_keeps_its_cursor() {
    let mut host = Host::new();
    host.apply(&configuration("v1", two_sources()));
    let cursor = host.applier.layout.data_dir().join("src-web");
    fs::create_dir_all(&cursor).unwrap();
    fs::write(cursor.join("checkpoint.txt"), b"s=1;i=2").unwrap();

    let report = host.apply(&configuration(
        "v2",
        vec![
            file("a.json", "r1", source("a", ".a = 1")),
            file("pipeline.json", "r2", pipeline(&["stamp-a"])),
        ],
    ));

    assert_eq!(report.vector, VectorOutcome::Reloaded, "{report:#?}");
    assert!(report.checkpoints_removed.is_empty(), "{report:#?}");
    assert!(cursor.join("checkpoint.txt").is_file());
}

/// Vector refused the change and still runs the old set: nothing is removed.
#[test]
fn a_rolled_back_change_removes_no_checkpoint() {
    let mut host = Host::new();
    host.apply(&configuration("v1", two_sources()));
    checkpoints(&host, &["src-a", "src-b"]);
    host.world.borrow_mut().reload = Reload::Refuse;

    let report = host.apply(&configuration(
        "v2",
        vec![
            file("a.json", "r1", source("a", ".a = 1")),
            file("pipeline.json", "r2", pipeline(&["stamp-a"])),
        ],
    ));

    assert!(
        matches!(report.vector, VectorOutcome::RolledBack { .. }),
        "{report:#?}"
    );
    assert!(report.checkpoints_removed.is_empty(), "{report:#?}");
    assert_eq!(data_names(&host), vec!["src-a", "src-b"]);
}

/// #2102, bot's finding on PR #2107: a source the product switched off (or switched off from its
/// type, or one the server skips for now) is in `knownSources`, not in the files. It keeps its
/// folder, and switched on again it reads on where it stopped.
#[test]
fn a_switched_off_source_keeps_its_checkpoints_and_reads_on_when_back() {
    let mut host = Host::new();
    host.apply(&configuration("v1", two_sources()));
    checkpoints(&host, &["src-a", "src-b"]);
    let position = host
        .applier
        .layout
        .data_dir()
        .join("src-b")
        .join("checkpoints.json");
    fs::write(
        &position,
        br#"{"version":"1","checkpoints":[{"pos":4096}]}"#,
    )
    .unwrap();

    let off = host.apply(&configuration_knowing(
        "v2",
        vec![
            file("a.json", "r1", source("a", ".a = 1")),
            file("pipeline.json", "r2", pipeline(&["stamp-a"])),
        ],
        &["src-b"],
    ));
    assert_eq!(off.vector, VectorOutcome::Reloaded, "{off:#?}");
    assert_eq!(off.files["b.json"], FileOutcome::Removed);
    assert!(off.checkpoints_removed.is_empty(), "{off:#?}");
    assert_eq!(data_names(&host), vec!["src-a", "src-b"]);

    let back = host.apply(&configuration("v3", two_sources()));
    assert_eq!(back.vector, VectorOutcome::Reloaded, "{back:#?}");
    assert!(back.checkpoints_removed.is_empty(), "{back:#?}");
    assert_eq!(
        fs::read(&position).unwrap(),
        br#"{"version":"1","checkpoints":[{"pos":4096}]}"#,
        "the source reads on where it stopped"
    );
}

/// A source deleted from the configuration loses its folder, also when it was switched off
/// before; the switched-off ones still keep theirs.
#[test]
fn a_deleted_source_loses_its_checkpoints_and_a_switched_off_one_keeps_them() {
    let mut host = Host::new();
    host.apply(&configuration("v1", two_sources()));
    checkpoints(&host, &["src-a", "src-b", "src-c"]);

    let report = host.apply(&configuration_knowing(
        "v2",
        vec![
            file("a.json", "r1", source("a", ".a = 1")),
            file("pipeline.json", "r2", pipeline(&["stamp-a"])),
        ],
        &["src-c"],
    ));
    assert_eq!(report.checkpoints_removed, vec!["src-b".to_string()]);
    assert_eq!(data_names(&host), vec!["src-a", "src-c"]);

    // Deleted while it was switched off: gone from knownSources too.
    let deleted = host.apply(&configuration_knowing(
        "v3",
        vec![
            file("a.json", "r1", source("a", ".a = 1")),
            file("pipeline.json", "r2", pipeline(&["stamp-a"])),
        ],
        &[],
    ));
    assert_eq!(deleted.checkpoints_removed, vec!["src-c".to_string()]);
    assert_eq!(data_names(&host), vec!["src-a"]);
}

/// A server older than this agent sends no `knownSources`: it cannot say which sources it keeps,
/// so nothing is removed (what the agent did before #2102).
#[test]
fn without_known_sources_no_checkpoint_is_removed() {
    let mut host = Host::new();
    host.apply(&configuration("v1", two_sources()));
    checkpoints(&host, &["src-a", "src-b", "src-gone-long-ago"]);

    let report = host.apply(&HostConfiguration {
        known_sources: None,
        ..configuration(
            "v2",
            vec![
                file("a.json", "r1", source("a", ".a = 1")),
                file("pipeline.json", "r2", pipeline(&["stamp-a"])),
            ],
        )
    });

    assert_eq!(report.vector, VectorOutcome::Reloaded, "{report:#?}");
    assert!(report.checkpoints_removed.is_empty(), "{report:#?}");
    assert!(report.checkpoint_problems.is_empty(), "{report:#?}");
    assert_eq!(
        data_names(&host),
        vec!["src-a", "src-b", "src-gone-long-ago"]
    );
}

/// #2102, bot's second finding on PR #2107: a `file` source writes its checkpoints once more when
/// Vector drops it, on a blocking task, which may land after the reload is confirmed and so after
/// the apply's cleanup. Every pass sweeps again with the configuration in effect: the folder goes
/// at the next one, a steady state removes (and logs) nothing, and without `knownSources`
/// nothing is swept.
#[test]
fn a_folder_vector_writes_again_after_the_apply_goes_at_the_next_sweep() {
    let mut host = Host::new();
    host.apply(&configuration("v1", two_sources()));
    checkpoints(&host, &["src-a", "src-b"]);
    let v2 = configuration(
        "v2",
        vec![
            file("a.json", "r1", source("a", ".a = 1")),
            file("pipeline.json", "r2", pipeline(&["stamp-a"])),
        ],
    );
    let mut report = host.apply(&v2);
    assert_eq!(report.checkpoints_removed, vec!["src-b".to_string()]);

    // Vector's last write of the dropped source, after the reload.
    checkpoints(&host, &["src-b"]);
    let notes = host.applier.sweep_checkpoints(&v2, &mut report);
    assert_eq!(
        notes,
        vec!["removed the read positions src-b: its source is no longer configured".to_string()]
    );
    assert_eq!(data_names(&host), vec!["src-a"]);
    assert!(report.checkpoint_problems.is_empty(), "{report:#?}");
    assert!(
        host.applier.sweep_checkpoints(&v2, &mut report).is_empty(),
        "a steady state removes nothing"
    );

    // A configuration that names no known sources sweeps nothing.
    checkpoints(&host, &["src-b"]);
    let unknown = HostConfiguration {
        known_sources: None,
        ..v2.clone()
    };
    assert!(host
        .applier
        .sweep_checkpoints(&unknown, &mut report)
        .is_empty());
    assert_eq!(data_names(&host), vec!["src-a", "src-b"]);

    // A known source keeps its folder at the sweep too.
    let known = configuration_knowing("v2", v2.files.clone(), &["src-b"]);
    assert!(host
        .applier
        .sweep_checkpoints(&known, &mut report)
        .is_empty());
    assert_eq!(data_names(&host), vec!["src-a", "src-b"]);
}

/// After a rollback Vector runs the old set: the sweep removes nothing, as the apply did not.
#[test]
fn no_sweep_after_a_rolled_back_change() {
    let mut host = Host::new();
    host.apply(&configuration("v1", two_sources()));
    checkpoints(&host, &["src-a", "src-b"]);
    host.world.borrow_mut().reload = Reload::Refuse;
    let v2 = configuration(
        "v2",
        vec![
            file("a.json", "r1", source("a", ".a = 1")),
            file("pipeline.json", "r2", pipeline(&["stamp-a"])),
        ],
    );
    let mut report = host.apply(&v2);
    assert!(
        matches!(report.vector, VectorOutcome::RolledBack { .. }),
        "{report:#?}"
    );

    assert!(host.applier.sweep_checkpoints(&v2, &mut report).is_empty());
    assert_eq!(data_names(&host), vec!["src-a", "src-b"]);
}

/// The helper sweeps on every pass, not only when it applies: a folder Vector wrote again after
/// the apply goes at the next pass and is logged once; a pass with nothing to remove logs nothing.
#[test]
fn every_helper_pass_sweeps_the_read_positions_of_sources_that_are_gone() {
    use hsm_linux_probe_logs::deletion::Deleter;
    use hsm_linux_probe_logs::helper::{Helper, Settings};
    use hsm_linux_probe_logs::status::Status;
    use std::time::{Instant, SystemTime};

    let dir = std::env::temp_dir().join(format!(
        "hsm-sweep-{}-{}",
        std::process::id(),
        NEXT.fetch_add(1, Ordering::SeqCst)
    ));
    let _ = fs::remove_dir_all(&dir);
    fs::create_dir_all(&dir).unwrap();
    let me = fs::metadata(&dir).unwrap().uid();
    let world: Shared = Rc::new(RefCell::new(World {
        active: false,
        reload: Reload::Confirm,
        dead_after_restart: false,
        scrapes: 0,
        reloaded: 0.0,
        errors: 0.0,
        config_load_errors: 0.0,
        calls: Vec::new(),
        read_errors: Some(ReadErrors::default()),
        breaker: None,
        exited: false,
    }));
    let applier = fake_applier(
        &dir,
        &world,
        &Rc::new(RefCell::new(0)),
        &Rc::new(RefCell::new(Vec::new())),
        None,
    );
    let data = applier.layout.data_dir();
    let handover = dir.join("host-configuration.json");
    let settings = Settings {
        host_configuration: handover.clone(),
        policy: dir.join("no-policy.json"),
        owners: vec![me],
        unit_folder: None,
        deletion_period: Duration::from_secs(300),
        retry_period: Duration::from_secs(300),
    };
    let deleter = Deleter::new(
        Policy::default(),
        dir.join("logs"),
        dir.join("proc"),
        dir.join("deleting.json"),
    );
    let mut helper = Helper::new(applier, deleter, settings);
    let hand_over = |configuration: &HostConfiguration| {
        fs::write(&handover, serde_json::to_string(configuration).unwrap()).unwrap();
        fs::set_permissions(&handover, fs::Permissions::from_mode(0o600)).unwrap();
    };
    let read_positions = |name: &str| {
        fs::create_dir_all(data.join(name)).unwrap();
        fs::write(data.join(name).join("checkpoints.json"), b"{}").unwrap();
    };
    let removed = |notes: Vec<String>| {
        notes
            .into_iter()
            .filter(|note| note.starts_with("removed the read positions"))
            .collect::<Vec<_>>()
    };
    let pass = |helper: &mut Helper<FakeValidator, FakeService, FakeMetrics>| {
        let mut status = Status::new(1, 2);
        helper.pass(SystemTime::now(), Instant::now(), &mut status, None);
        status
    };

    hand_over(&configuration(
        "v1",
        vec![
            file("a.json", "r1", source("a", ".a = 1")),
            file("b.json", "r1", source("b", ".b = 1")),
        ],
    ));
    pass(&mut helper);
    read_positions("src-a");
    read_positions("src-b");

    hand_over(&configuration(
        "v2",
        vec![file("a.json", "r1", source("a", ".a = 1"))],
    ));
    let status = pass(&mut helper);
    assert_eq!(
        status.configuration.as_ref().map(|c| c.version.as_str()),
        Some("v2"),
        "{status:#?}"
    );
    assert_eq!(removed(helper.take_notes()).len(), 1);
    assert!(!data.join("src-b").exists());

    // Vector's late write: the next pass (same configuration, nothing applied) removes it again.
    read_positions("src-b");
    pass(&mut helper);
    assert!(!data.join("src-b").exists(), "swept at the next pass");
    assert_eq!(
        removed(helper.take_notes()),
        vec!["removed the read positions src-b: its source is no longer configured".to_string()]
    );
    assert!(data.join("src-a").exists());

    // Nothing to remove: nothing logged.
    pass(&mut helper);
    assert!(removed(helper.take_notes()).is_empty());
    fs::remove_dir_all(&dir).unwrap();
}

/// A folder that cannot be removed is reported, never a failed apply.
#[test]
fn a_folder_that_cannot_go_is_reported_and_the_apply_stands() {
    // SAFETY: no arguments.
    if unsafe { libc::geteuid() } == 0 {
        // Root removes it anyway: the case needs a user the permissions stop.
        return;
    }
    let mut host = Host::new();
    host.apply(&configuration("v1", two_sources()));
    checkpoints(&host, &["src-a", "src-b"]);
    let locked = host.applier.layout.data_dir().join("src-b");
    fs::set_permissions(&locked, fs::Permissions::from_mode(0o500)).unwrap();

    let report = host.apply(&configuration(
        "v2",
        vec![
            file("a.json", "r1", source("a", ".a = 1")),
            file("pipeline.json", "r2", pipeline(&["stamp-a"])),
        ],
    ));
    fs::set_permissions(&locked, fs::Permissions::from_mode(0o700)).unwrap();

    assert_eq!(report.vector, VectorOutcome::Reloaded, "{report:#?}");
    assert!(report.complete(), "{report:#?}");
    assert!(report.checkpoints_removed.is_empty(), "{report:#?}");
    assert_eq!(report.checkpoint_problems.len(), 1, "{report:#?}");
    assert!(
        report.checkpoint_problems[0].contains("src-b"),
        "{report:#?}"
    );
}

#[test]
fn a_bad_configuration_touches_nothing() {
    let mut host = Host::new();
    host.apply(&configuration("v1", vec![file("app.json", "r1", app())]));
    let before = *host.validations.borrow();
    let mut bad = configuration("v2", vec![file("../x.json", "r2", app())]);
    bad.files
        .push(file("app.json", "r2", app_with("/var/log/hsm/x/*")));
    let report = host.apply(&bad);
    assert!(matches!(report.vector, VectorOutcome::Failed { .. }));
    assert_eq!(*host.validations.borrow(), before);
    assert_eq!(host.config("app.json"), Some(rendered(&app())));
}

/// What the helper does with the handover the probe writes (#2040, part L3): a file it cannot
/// take is named in the status (`handover`), which the probe shows in `Configuration`; a good one
/// is applied and clears it. Runs as any user: a missing policy is the default policy.
#[test]
fn a_handover_the_helper_cannot_take_is_named_in_its_status() {
    use hsm_linux_probe_logs::deletion::Deleter;
    use hsm_linux_probe_logs::helper::{Helper, Settings};
    use hsm_linux_probe_logs::status::Status;
    use std::time::{Instant, SystemTime};

    let dir = std::env::temp_dir().join(format!(
        "hsm-handover-{}-{}",
        std::process::id(),
        NEXT.fetch_add(1, Ordering::SeqCst)
    ));
    let _ = fs::remove_dir_all(&dir);
    fs::create_dir_all(&dir).unwrap();
    let me = fs::metadata(&dir).unwrap().uid();
    let world: Shared = Rc::new(RefCell::new(World {
        active: false,
        reload: Reload::Confirm,
        dead_after_restart: false,
        scrapes: 0,
        reloaded: 0.0,
        errors: 0.0,
        config_load_errors: 0.0,
        calls: Vec::new(),
        read_errors: Some(ReadErrors::default()),
        breaker: None,
        exited: false,
    }));
    let applier = fake_applier(
        &dir,
        &world,
        &Rc::new(RefCell::new(0)),
        &Rc::new(RefCell::new(Vec::new())),
        None,
    );
    let handover = dir.join("host-configuration.json");
    let settings = Settings {
        host_configuration: handover.clone(),
        policy: dir.join("no-policy.json"),
        owners: vec![me],
        unit_folder: None,
        deletion_period: Duration::from_secs(300),
        retry_period: Duration::from_secs(300),
    };
    let deleter = Deleter::new(
        Policy::default(),
        dir.join("logs"),
        dir.join("proc"),
        dir.join("deleting.json"),
    );
    let mut helper = Helper::new(applier, deleter, settings);
    let mut pass = || {
        let mut status = Status::new(1, 2);
        helper.pass(SystemTime::now(), Instant::now(), &mut status, None);
        status
    };

    // Nothing handed over yet: nothing to say.
    let status = pass();
    assert_eq!(status.handover, None, "{status:#?}");

    // Readable by others: refused, and the status says why.
    let text = r#"{"version": "aa11", "files": [], "secrets": {}}"#;
    fs::write(&handover, text).unwrap();
    fs::set_permissions(&handover, fs::Permissions::from_mode(0o644)).unwrap();
    let status = pass();
    let reason = status
        .handover
        .clone()
        .expect("a refused handover is named");
    assert!(reason.contains("readable by others"), "{reason}");
    assert!(status.problems.contains(&reason), "{status:#?}");
    assert_eq!(status.configuration, None);

    // Not a host configuration: refused as a whole.
    fs::write(&handover, r#"{"version": "aa12", "sources": []}"#).unwrap();
    fs::set_permissions(&handover, fs::Permissions::from_mode(0o600)).unwrap();
    let reason = pass().handover.expect("a broken handover is named");
    assert!(reason.contains("not a host configuration"), "{reason}");

    // Private and well formed: applied, nothing to say.
    fs::write(&handover, text).unwrap();
    let status = pass();
    assert_eq!(status.handover, None, "{status:#?}");
    assert_eq!(
        status.configuration.as_ref().map(|c| c.version.as_str()),
        Some("aa11")
    );
    fs::remove_dir_all(&dir).unwrap();
}

/// The container the not-read tests hold (#2101).
const NOT_READ_ID: &str = "5d20c97e41ab84f6103be7295cda0b8e6f1347d2a95c80fe61b23d7a4c95e018";

fn read_key(source: &str, kind: &str, container: Option<&str>) -> ReadErrorKey {
    ReadErrorKey {
        source: source.into(),
        kind: kind.into(),
        container: container.map(Into::into),
    }
}

type NotReadHelper = hsm_linux_probe_logs::helper::Helper<FakeValidator, FakeService, FakeMetrics>;

/// The two files Docker keeps of a container, as far as the helper reads them.
fn write_container(folder: &Path, name: &str, driver: &str) {
    fs::create_dir_all(folder).unwrap();
    let config = json!({
        "Name": format!("/{name}"), "Created": "2026-12-01T10:00:00.5Z",
        "Config": {"Image": "img:1", "Labels": {}}
    });
    let host = json!({"LogConfig": {"Type": driver, "Config": {}}});
    fs::write(folder.join("hostconfig.json"), host.to_string()).unwrap();
    fs::write(folder.join("config.v2.json"), config.to_string()).unwrap();
}

/// A helper with no policy, a Docker folder holding container [`NOT_READ_ID`] (`shop-seq`),
/// and Vector's state folder, for the not-read tests (#2101).
fn not_read_helper(name: &str) -> (PathBuf, Shared, NotReadHelper) {
    use hsm_linux_probe_logs::deletion::Deleter;
    use hsm_linux_probe_logs::helper::{Helper, Settings};

    let dir = std::env::temp_dir().join(format!(
        "hsm-{name}-{}-{}",
        std::process::id(),
        NEXT.fetch_add(1, Ordering::SeqCst)
    ));
    let _ = fs::remove_dir_all(&dir);
    fs::create_dir_all(&dir).unwrap();
    let me = fs::metadata(&dir).unwrap().uid();
    let world: Shared = Rc::new(RefCell::new(World {
        active: true,
        reload: Reload::Confirm,
        dead_after_restart: false,
        scrapes: 0,
        reloaded: 0.0,
        errors: 0.0,
        config_load_errors: 0.0,
        calls: Vec::new(),
        read_errors: Some(ReadErrors::default()),
        breaker: None,
        exited: false,
    }));
    let applier = fake_applier(
        &dir,
        &world,
        &Rc::new(RefCell::new(0)),
        &Rc::new(RefCell::new(Vec::new())),
        None,
    );
    let settings = Settings {
        host_configuration: dir.join("host-configuration.json"),
        policy: dir.join("no-policy.json"),
        owners: vec![me],
        unit_folder: None,
        deletion_period: Duration::from_secs(300),
        retry_period: Duration::from_secs(300),
    };
    let deleter = Deleter::new(
        Policy::default(),
        dir.join("logs"),
        dir.join("proc"),
        dir.join("deleting.json"),
    );
    let folder = dir.join("docker").join("containers").join(NOT_READ_ID);
    fs::create_dir_all(&folder).unwrap();
    write_container(&folder, "shop-seq", "json-file");
    // Vector's state folder, which the package makes.
    fs::create_dir_all(dir.join("hsm-vector")).unwrap();
    let mut helper = Helper::new(applier, deleter, settings);
    helper.containers.folder = dir.join("docker").join("containers");
    helper.containers.daemon_file = dir.join("daemon.json");
    helper.containers.owners = vec![0, me];
    (dir, world, helper)
}

/// One pass of `helper` `at` seconds after `start`, Vector's error reading being `errors`.
fn not_read_pass(
    helper: &mut NotReadHelper,
    world: &Shared,
    start: std::time::Instant,
    at: u64,
    errors: Option<ReadErrors>,
) -> hsm_linux_probe_logs::status::Status {
    use std::time::SystemTime;
    world.borrow_mut().read_errors = errors;
    let mut status = hsm_linux_probe_logs::status::Status::new(1, 2);
    helper.pass(
        SystemTime::now(),
        start + Duration::from_secs(at),
        &mut status,
        None,
    );
    status
}

/// #2101: a pass reads what Vector failed to read since the last one. A source whose read errors
/// grow by 10 or more turns `error`, is named in `problems` and in `notRead`. A Vector that does
/// not answer measures nothing.
#[test]
fn a_pass_names_what_vector_does_not_read() {
    use hsm_linux_probe_logs::status::SourceState;
    use std::time::Instant;

    let (dir, world, mut helper) = not_read_helper("not-read");
    let start = Instant::now();
    let reading = |globbing: f64, parse: f64| {
        ReadErrors(BTreeMap::from([
            (read_key("src-app", "globbing", None), globbing),
            (
                read_key("src-containers", "parser_failed", Some(NOT_READ_ID)),
                parse,
            ),
        ]))
    };
    let mut pass =
        |at: u64, errors: Option<ReadErrors>| not_read_pass(&mut helper, &world, start, at, errors);

    // The first reading is the baseline: nothing is said.
    let status = pass(0, Some(reading(3.0, 100.0)));
    assert!(status.not_read.is_empty(), "{status:#?}");

    // The error reading is unavailable for one pass (Vector's metrics connection closed between
    // the scrape and the reading; Codex review): nothing is measured, and the next pass still
    // sees the growth since the baseline.
    let status = pass(30, None);
    assert!(status.not_read.is_empty(), "{status:#?}");

    let status = pass(60, Some(reading(15.0, 2080.0)));
    assert_eq!(status.not_read.len(), 2, "{status:#?}");
    let container = status
        .not_read
        .iter()
        .find(|entry| entry.source == "src-containers")
        .unwrap()
        .clone();
    assert!(
        container
            .detail
            .starts_with("Vector reported 1980 read errors for it"),
        "{}",
        container.detail
    );
    assert_eq!(
        status.sources["src-containers"].state,
        Some(SourceState::Error)
    );
    assert_eq!(
        status.sources["src-containers"].detail.as_deref(),
        Some(container.detail.as_str())
    );
    assert_eq!(status.sources["src-app"].state, Some(SourceState::Error));
    assert!(
        status
            .problems
            .contains(&format!("not read: src-containers: {}", container.detail)),
        "{:#?}",
        status.problems
    );
    assert!(
        status.problems.iter().any(|problem| problem
            .starts_with("not read: src-app: Vector reported 12 read errors for it")),
        "{:#?}",
        status.problems
    );
    // No new errors for longer than the probe's period: the source is read again.
    let status = pass(200, Some(reading(15.0, 2080.0)));
    assert!(status.not_read.is_empty(), "{status:#?}");
    assert_eq!(status.sources.get("src-app").and_then(|s| s.state), None);

    // Vector does not answer: nothing is measured.
    world.borrow_mut().active = false;
    let status = pass(230, Some(reading(50.0, 9000.0)));
    assert!(status.not_read.is_empty(), "{status:#?}");
    fs::remove_dir_all(&dir).unwrap();
}

/// PR #2113 review: the helper passes every 30 s, the probe reads the status every 60 s. A source
/// Vector does not read in the pass the probe skips is still in the status the probe reads, so
/// `Not read`, its `Sources/<id>` and the problem show it; it goes once nothing grew for longer
/// than the probe's period.
#[test]
fn a_source_not_read_stays_until_the_probe_has_read_it() {
    use hsm_linux_probe_logs::sensors::Readings;
    use hsm_linux_probe_logs::status::SourceState;
    use std::time::Instant;

    let (dir, world, mut helper) = not_read_helper("not-read-kept");
    let start = Instant::now();
    let reading = |globbing: f64| {
        ReadErrors(BTreeMap::from([(
            read_key("src-app", "globbing", None),
            globbing,
        )]))
    };
    let mut pass =
        |at: u64, errors: Option<ReadErrors>| not_read_pass(&mut helper, &world, start, at, errors);

    pass(0, Some(reading(3.0)));
    // The pass the probe does not read: Vector failed to read src-app 20 times.
    let skipped = pass(30, Some(reading(23.0)));
    assert_eq!(skipped.not_read.len(), 1, "{skipped:#?}");
    // The pass the probe reads: nothing new, and it still shows.
    let read = pass(60, Some(reading(23.0)));
    assert_eq!(read.not_read, skipped.not_read, "{read:#?}");
    assert_eq!(read.sources["src-app"].state, Some(SourceState::Error));
    assert!(read
        .problems
        .iter()
        .any(|problem| problem.starts_with("not read: src-app: ")));
    let readings = Readings::of(&read, None, None);
    assert_eq!(readings.not_read.value, 1);
    assert!(
        readings
            .not_read
            .comment
            .as_deref()
            .is_some_and(|comment| comment.starts_with("src-app: Vector reported 20 read errors")),
        "{:?}",
        readings.not_read
    );

    // Nothing grew for longer than the probe's period: it is read again.
    let status = pass(120, Some(reading(23.0)));
    assert!(status.not_read.is_empty(), "{status:#?}");
    assert_eq!(status.sources.get("src-app").and_then(|s| s.state), None);
    fs::remove_dir_all(&dir).unwrap();
}

/// PR #2113 review: a single routine error is not a source Vector does not read. One
/// `parser_failed` of a healthy container (a json-file rotation) and one `connection_failed` (a
/// Docker daemon restart) raise nothing; they stay in the `Errors` counter only. An error that
/// grows in two passes in a row does.
#[test]
fn a_single_routine_error_is_not_a_source_not_read() {
    use hsm_linux_probe_logs::status::SourceState;
    use std::time::Instant;

    let (dir, world, mut helper) = not_read_helper("not-read-noise");
    let start = Instant::now();
    let healthy = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
    let reading = |rotation: f64, connection: f64, globbing: f64| {
        ReadErrors(BTreeMap::from([
            (
                read_key("src-containers", "parser_failed", Some(healthy)),
                rotation,
            ),
            (
                read_key("src-containers", "connection_failed", None),
                connection,
            ),
            (read_key("src-app", "globbing", None), globbing),
        ]))
    };
    let mut pass =
        |at: u64, errors: Option<ReadErrors>| not_read_pass(&mut helper, &world, start, at, errors);

    pass(0, Some(reading(5.0, 2.0, 3.0)));
    for (at, errors) in [
        // A rotation: one error line.
        (30, reading(6.0, 2.0, 3.0)),
        // A Docker daemon restart.
        (60, reading(6.0, 3.0, 3.0)),
        (90, reading(6.0, 3.0, 3.0)),
        // A file source fails once.
        (120, reading(6.0, 3.0, 4.0)),
    ] {
        let status = pass(at, Some(errors));
        assert!(status.not_read.is_empty(), "at {at} s: {status:#?}");
        assert!(
            status
                .sources
                .values()
                .all(|source| source.state != Some(SourceState::Error)),
            "at {at} s: {status:#?}"
        );
    }
    // It fails again in the next pass: Vector keeps failing to read it.
    let status = pass(150, Some(reading(6.0, 3.0, 5.0)));
    assert_eq!(status.not_read.len(), 1, "{status:#?}");
    assert_eq!(status.not_read[0].source, "src-app");
    assert_eq!(status.sources["src-app"].state, Some(SourceState::Error));
    fs::remove_dir_all(&dir).unwrap();
}

/// #2118, part 4: the server composes one configuration for every host of a product, with a
/// module's folder marked with the host that reported it. The helper applies its own host's
/// (matched by the first label, in any case: what a .NET application reports) and the unmarked
/// source; the other host's file is not refused, not reported and not a state of its own, and the
/// shared pipeline is not pruned. Its read positions stay (it joins `knownSources`), and when the
/// host's name changes the other file is applied instead.
#[test]
fn a_helper_applies_only_the_folders_marked_for_its_host() {
    use hsm_linux_probe_logs::deletion::Deleter;
    use hsm_linux_probe_logs::helper::{Helper, Settings};
    use hsm_linux_probe_logs::status::Status;
    use std::time::{Instant, SystemTime};

    let dir = scratch_dir();
    fs::create_dir_all(&dir).unwrap();
    let me = fs::metadata(&dir).unwrap().uid();
    let world = new_world();
    let applier = fake_applier(
        &dir,
        &world,
        &Rc::new(RefCell::new(0)),
        &Rc::new(RefCell::new(Vec::new())),
        None,
    );
    let data = applier.layout.data_dir();
    let config_dir = applier.layout.config_dir();
    let handover = dir.join("host-configuration.json");
    let settings = Settings {
        host_configuration: handover.clone(),
        policy: dir.join("no-policy.json"),
        owners: vec![me],
        unit_folder: None,
        deletion_period: Duration::from_secs(300),
        retry_period: Duration::from_secs(300),
    };
    let deleter = Deleter::new(
        Policy::default(),
        dir.join("logs"),
        dir.join("proc"),
        dir.join("deleting.json"),
    );
    let mut helper = Helper::new(applier, deleter, settings);
    helper.host_names = Some(vec!["web-1.example.com".into(), "web-1".into()]);

    let marked = |name: &str, host: &str| {
        let mut spec = source(name, &format!(".{name} = 1"));
        spec["sources"][format!("src-{name}")]["host"] = json!(host);
        spec["sources"][format!("src-{name}")]["logFilesOnly"] = json!(true);
        spec
    };
    // The policy's defaults allow no sink: the pipeline here is its transforms.
    let mut shared = pipeline(&["stamp-a", "stamp-b", "stamp-c"]);
    shared.as_object_mut().unwrap().remove("sinks");
    let sent = configuration(
        "v1",
        vec![
            file("a.json", "r1", marked("a", "WEB-1")),
            file("b.json", "r1", marked("b", "web-2")),
            file("c.json", "r1", source("c", ".c = 1")),
            file("pipeline.json", "r1", shared),
        ],
    );
    fs::write(&handover, serde_json::to_string(&sent).unwrap()).unwrap();
    fs::set_permissions(&handover, fs::Permissions::from_mode(0o600)).unwrap();
    let pass = |helper: &mut Helper<FakeValidator, FakeService, FakeMetrics>| {
        let mut status = Status::new(1, 2);
        helper.pass(SystemTime::now(), Instant::now(), &mut status, None);
        status
    };
    let in_effect = || {
        let mut names: Vec<String> = fs::read_dir(&config_dir)
            .unwrap()
            .map(|entry| entry.unwrap().file_name().to_string_lossy().into_owned())
            .collect();
        names.sort();
        names
    };
    let mask_inputs = || {
        let text = fs::read_to_string(config_dir.join("pipeline.json")).unwrap();
        serde_json::from_str::<Value>(&text).unwrap()["transforms"]["mask"]["inputs"].clone()
    };

    let status = pass(&mut helper);
    let applied = status.configuration.as_ref().unwrap();
    assert_eq!(applied.version, "v1");
    assert!(applied.complete, "{status:#?}");
    assert_eq!(
        applied.problem, None,
        "nothing refused or pruned: {status:#?}"
    );
    assert_eq!(
        in_effect(),
        ["00-base.json", "a.json", "c.json", "pipeline.json"]
    );
    assert_eq!(mask_inputs(), json!(["stamp-a", "stamp-c"]));
    assert!(status.sources.contains_key("src-a"), "{status:#?}");
    assert!(status.sources.contains_key("src-c"), "{status:#?}");
    assert!(!status.sources.contains_key("src-b"), "{status:#?}");
    assert!(
        !status
            .problems
            .iter()
            .any(|problem| problem.contains("src-b") || problem.contains("b.json")),
        "{status:#?}"
    );

    // The other host's read positions stay: its source is known, not gone.
    for id in ["src-a", "src-b"] {
        fs::create_dir_all(data.join(id)).unwrap();
        fs::write(data.join(id).join("checkpoints.json"), b"{}").unwrap();
    }
    pass(&mut helper);
    assert!(data.join("src-b").exists());
    assert!(helper
        .take_notes()
        .iter()
        .all(|note| !note.starts_with("removed the read positions")));

    // The host is renamed web-2: the other folder is its own now, and the first one keeps its
    // read positions in turn.
    helper.host_names = Some(vec!["web-2".into()]);
    let status = pass(&mut helper);
    assert!(
        status.configuration.as_ref().unwrap().complete,
        "{status:#?}"
    );
    assert_eq!(
        in_effect(),
        ["00-base.json", "b.json", "c.json", "pipeline.json"]
    );
    assert_eq!(mask_inputs(), json!(["stamp-b", "stamp-c"]));
    assert!(data.join("src-a").exists() && data.join("src-b").exists());

    // A host whose names cannot be read reads no marked folder.
    helper.host_names = Some(Vec::new());
    let status = pass(&mut helper);
    assert!(
        status.configuration.as_ref().unwrap().complete,
        "{status:#?}"
    );
    assert_eq!(in_effect(), ["00-base.json", "c.json", "pipeline.json"]);
    assert_eq!(mask_inputs(), json!(["stamp-c"]));
    fs::remove_dir_all(&dir).unwrap();
}

// #2118 part 6c: other products shipped beside the own one.

/// A source of the additional product `tag`, as its tagged answer names it (part 6b).
fn tagged_source(tag: &str, name: &str, vrl: &str) -> Value {
    json!({
        "sources": {format!("{tag}-src-{name}"): {
            "type": "file", "include": [format!("/var/log/hsm/{tag}-{name}/*.log")],
            "maxLineBytes": 4096, "retentionSecs": 86400
        }},
        "transforms": {format!("{tag}-stamp-{name}"): {
            "type": "remap", "inputs": [format!("{tag}-src-{name}")], "source": vrl
        }}
    })
}

/// The additional answer of the product `tag`: one file per source, its logins, and the known
/// sources it names (`None`: none).
fn tagged_product(
    tag: &str,
    version: &str,
    sources: &[(&str, &str)],
    known: Option<&[&str]>,
) -> HostConfiguration {
    HostConfiguration {
        version: version.into(),
        files: sources
            .iter()
            .map(|(name, vrl)| {
                file(
                    &format!("{tag}-source-{name}.json"),
                    "r1",
                    tagged_source(tag, name, vrl),
                )
            })
            .collect(),
        secrets: Secrets(BTreeMap::from([
            (format!("{tag}.short_user"), format!("{tag}-writer")),
            (format!("{tag}.short_password"), "pw-not-real-either".into()),
        ])),
        known_sources: known.map(|ids| ids.iter().map(|id| id.to_string()).collect()),
    }
}

fn served(products: &[(&str, Option<&[&str]>)]) -> hsm_linux_probe_logs::additional::Served {
    hsm_linux_probe_logs::additional::Served {
        tags: Some(
            products
                .iter()
                .map(|(tag, known)| {
                    (
                        tag.to_string(),
                        known.map(|ids| ids.iter().map(|id| id.to_string()).collect()),
                    )
                })
                .collect(),
        ),
    }
}

impl Host {
    /// Apply the own configuration with `products` beside it, for the products `served`.
    fn apply_products(
        &mut self,
        own: &HostConfiguration,
        products: &[&HostConfiguration],
        served: &hsm_linux_probe_logs::additional::Served,
    ) -> hsm_linux_probe_logs::apply::ApplyReport {
        let products: Vec<hsm_linux_probe_logs::additional::Product> = products
            .iter()
            .map(|configuration| hsm_linux_probe_logs::additional::Product {
                tag: configuration.files[0].name[..9].to_string(),
                product: "P".into(),
                configuration: (*configuration).clone(),
            })
            .collect();
        let refs: Vec<_> = products.iter().collect();
        let (merged, refused) = hsm_linux_probe_logs::additional::merge(own, &refs);
        assert!(refused.is_empty(), "{refused:?}");
        {
            let mut world = self.world.borrow_mut();
            world.scrapes = 0;
            world.calls.clear();
        }
        let policy = self.policy.clone();
        self.applier.apply_with(&merged, served, &policy)
    }
}

/// Codex's finding on part 6b: the sweep knew only `src-*`. An additional product's removed
/// source loses its read positions like an own one, a product served no more loses all of its,
/// one whose configuration names no known sources keeps them, and the own product's are kept
/// exactly as before. While the products are not known, no tagged folder is touched.
#[test]
fn an_additional_products_read_positions_follow_its_product_and_the_own_ones_stay() {
    let mut host = Host::new();
    let own = configuration("v1", two_sources());
    let a1 = tagged_product(
        "p0000000a",
        "a1",
        &[("x", ".x = 1"), ("y", ".y = 1")],
        Some(&[]),
    );
    let report = host.apply_products(&own, &[&a1], &served(&[("p0000000a", Some(&[]))]));
    assert!(report.complete(), "{report:#?}");
    checkpoints(
        &host,
        &[
            "src-a",
            "src-b",
            "p0000000a-src-x",
            "p0000000a-src-y",
            "p0000000b-src-z",
            "p0000000c-src-w",
        ],
    );
    fs::create_dir_all(host.applier.layout.data_dir().join("p0000000a-buffer")).unwrap();

    // A's source y is removed; B is served no more; C names no known sources.
    let a2 = tagged_product("p0000000a", "a2", &[("x", ".x = 1")], Some(&[]));
    let report = host.apply_products(
        &own,
        &[&a2],
        &served(&[("p0000000a", Some(&[])), ("p0000000c", None)]),
    );
    assert_eq!(report.vector, VectorOutcome::Reloaded, "{report:#?}");
    assert_eq!(
        report.checkpoints_removed,
        vec!["p0000000a-src-y".to_string(), "p0000000b-src-z".to_string()]
    );
    assert_eq!(
        data_names(&host),
        vec![
            "p0000000a-buffer",
            "p0000000a-src-x",
            "p0000000c-src-w",
            "src-a",
            "src-b"
        ]
    );
    // The own product's part of the report knows nothing of A, and A's nothing of the own.
    assert!(report
        .part(None)
        .files
        .keys()
        .all(|n| !n.starts_with('p') || n == "pipeline.json"));
    assert_eq!(
        report.part(Some("p0000000a")).checkpoints_removed,
        vec!["p0000000a-src-y".to_string()]
    );

    // The products are not known (a handover the helper could not read): nothing tagged goes,
    // and the own rule is as before.
    checkpoints(&host, &["p0000000b-src-z"]);
    let mut report = host.apply_products(&own, &[&a2], &Default::default());
    assert!(report.checkpoints_removed.is_empty(), "{report:#?}");
    assert!(host.applier.sweep_checkpoints(&own, &mut report).is_empty());

    // A's key is removed: every folder of A goes, the own ones stay.
    let report = host.apply_products(&own, &[], &served(&[]));
    assert_eq!(
        report.checkpoints_removed,
        vec![
            "p0000000a-src-x".to_string(),
            "p0000000b-src-z".to_string(),
            "p0000000c-src-w".to_string()
        ]
    );
    assert_eq!(
        data_names(&host),
        vec!["p0000000a-buffer", "src-a", "src-b"]
    );

    // An own configuration that names no known sources keeps the own folders, and an additional
    // product's still follow it.
    checkpoints(&host, &["src-gone", "p0000000d-src-v"]);
    let unknown_own = HostConfiguration {
        known_sources: None,
        ..own.clone()
    };
    let report = host.apply_products(&unknown_own, &[], &served(&[]));
    assert_eq!(
        report.checkpoints_removed,
        vec!["p0000000d-src-v".to_string()]
    );
    assert!(data_names(&host).contains(&"src-gone".to_string()));
}

/// The products' logins share the one secrets file, each under its own tag; a product removed
/// takes its logins and files with it, and the own ones stay.
#[test]
fn the_products_logins_share_one_secrets_file_and_go_with_their_product() {
    let mut host = Host::new();
    let own = configuration("v1", two_sources());
    let a = tagged_product("p0000000a", "a1", &[("x", ".x = 1")], Some(&[]));
    let b = tagged_product("p0000000b", "b1", &[("y", ".y = 1")], Some(&[]));
    let both = served(&[("p0000000a", Some(&[])), ("p0000000b", Some(&[]))]);
    let report = host.apply_products(&own, &[&a, &b], &both);
    assert!(report.complete(), "{report:#?}");
    let keys = |host: &Host| -> Vec<String> {
        let text = fs::read_to_string(host.applier.layout.secrets_file()).unwrap();
        serde_json::from_str::<BTreeMap<String, String>>(&text)
            .unwrap()
            .into_keys()
            .collect()
    };
    assert_eq!(
        keys(&host),
        [
            "p0000000a.short_password",
            "p0000000a.short_user",
            "p0000000b.short_password",
            "p0000000b.short_user",
            "short_password",
            "short_user"
        ]
    );
    assert!(host.config("p0000000a-source-x.json").is_some());
    assert!(host.config("p0000000b-source-y.json").is_some());

    let report = host.apply_products(&own, &[&a], &served(&[("p0000000a", Some(&[]))]));
    assert!(report.complete(), "{report:#?}");
    assert_eq!(
        keys(&host),
        [
            "p0000000a.short_password",
            "p0000000a.short_user",
            "short_password",
            "short_user"
        ]
    );
    assert!(host.config("p0000000b-source-y.json").is_none());
    assert_eq!(
        report.files.get("p0000000b-source-y.json"),
        Some(&FileOutcome::Removed)
    );
    assert!(host.config("a.json").is_some() && host.config("pipeline.json").is_some());
}

/// A helper with the own handover and the additional products' beside it, the policy's defaults
/// (no sink), and a Vector that confirms every reload.
struct ProductsHelper {
    dir: PathBuf,
    world: Shared,
    helper: hsm_linux_probe_logs::helper::Helper<FakeValidator, FakeService, FakeMetrics>,
}

impl ProductsHelper {
    fn new() -> ProductsHelper {
        use hsm_linux_probe_logs::deletion::Deleter;
        use hsm_linux_probe_logs::helper::{Helper, Settings};
        let dir = scratch_dir();
        fs::create_dir_all(&dir).unwrap();
        let me = fs::metadata(&dir).unwrap().uid();
        let world = new_world();
        let applier = fake_applier(
            &dir,
            &world,
            &Rc::new(RefCell::new(0)),
            &Rc::new(RefCell::new(Vec::new())),
            None,
        );
        let settings = Settings {
            host_configuration: dir.join("host-configuration.json"),
            policy: dir.join("no-policy.json"),
            owners: vec![me],
            unit_folder: None,
            deletion_period: Duration::from_secs(300),
            retry_period: Duration::from_secs(3600),
        };
        let deleter = Deleter::new(
            Policy::default(),
            dir.join("logs"),
            dir.join("proc"),
            dir.join("deleting.json"),
        );
        let mut helper = Helper::new(applier, deleter, settings);
        helper.host_names = Some(vec!["web-1".into()]);
        ProductsHelper { dir, world, helper }
    }

    /// From now on Vector refuses every state of its config folder with a file holding `marker`.
    fn break_on(&self, marker: &'static str) {
        let dir = self.helper.applier.layout.config_dir();
        let (state, _) = folder_state(&dir, marker);
        self.world.borrow_mut().breaker = Some((dir, marker, state));
    }

    /// The helper restarted (an upgrade): what it kept in memory is gone, the host's files stay.
    fn restart(&mut self) {
        use hsm_linux_probe_logs::deletion::Deleter;
        use hsm_linux_probe_logs::helper::Helper;
        let applier = fake_applier(
            &self.dir,
            &self.world,
            &Rc::new(RefCell::new(0)),
            &Rc::new(RefCell::new(Vec::new())),
            None,
        );
        let deleter = Deleter::new(
            Policy::default(),
            self.dir.join("logs"),
            self.dir.join("proc"),
            self.dir.join("deleting.json"),
        );
        let settings = self.helper.settings.clone();
        self.helper = Helper::new(applier, deleter, settings);
        self.helper.host_names = Some(vec!["web-1".into()]);
    }

    fn hand_over_own(&self, configuration: &HostConfiguration) {
        let path = self.dir.join("host-configuration.json");
        let _ = fs::remove_file(&path);
        fs::write(&path, serde_json::to_string(configuration).unwrap()).unwrap();
        fs::set_permissions(&path, fs::Permissions::from_mode(0o600)).unwrap();
    }

    fn hand_over(&self, products: &[(&str, &HostConfiguration)]) {
        let path = self.dir.join(hsm_linux_probe_logs::additional::FILE_NAME);
        let _ = fs::remove_file(&path);
        if products.is_empty() {
            return;
        }
        let texts: Vec<(String, String, String)> = products
            .iter()
            .map(|(name, configuration)| {
                (
                    configuration.files[0].name[..9].to_string(),
                    name.to_string(),
                    serde_json::to_string(configuration).unwrap(),
                )
            })
            .collect();
        let text = hsm_linux_probe_logs::additional::render(
            texts
                .iter()
                .map(|(t, p, c)| (t.as_str(), p.as_str(), c.as_str())),
        );
        fs::write(&path, text).unwrap();
        fs::set_permissions(&path, fs::Permissions::from_mode(0o600)).unwrap();
    }

    fn pass_at(&mut self, mono: std::time::Instant) -> hsm_linux_probe_logs::status::Status {
        {
            let mut world = self.world.borrow_mut();
            world.scrapes = 0;
            world.calls.clear();
        }
        let mut status = hsm_linux_probe_logs::status::Status::new(1, 2);
        self.helper
            .pass(std::time::SystemTime::now(), mono, &mut status, None);
        status
    }

    fn pass(&mut self) -> hsm_linux_probe_logs::status::Status {
        self.pass_at(std::time::Instant::now())
    }

    fn in_effect(&self) -> Vec<String> {
        let mut names: Vec<String> = fs::read_dir(self.helper.applier.layout.config_dir())
            .unwrap()
            .map(|entry| entry.unwrap().file_name().to_string_lossy().into_owned())
            .collect();
        names.sort();
        names
    }
}

impl Drop for ProductsHelper {
    fn drop(&mut self) {
        let _ = fs::remove_dir_all(&self.dir);
    }
}

/// A source another product is sent keeps its read positions though this host does not run it
/// now: marked with a host while the host's names cannot be read, and switched on again while the
/// own handover cannot be read (nothing is applied). One no longer sent nor known loses them.
#[test]
fn another_products_sent_source_keeps_its_read_positions_while_it_is_not_run() {
    let mut world = ProductsHelper::new();
    let own = own_without_sink("v1");
    let product = |version: &str, sources: &[(&str, &str)], known: &[&str]| {
        let mut sent = tagged_product("p0000000a", version, sources, Some(known));
        sent.files[0].spec["sources"]["p0000000a-src-x"]["host"] = json!("web-1");
        sent
    };
    let (x, y) = (("x", ".x = 1"), ("y", ".y = 1"));
    world.hand_over_own(&own);
    world.hand_over(&[("Billing", &product("a1", &[x, y], &[]))]);
    world.pass();
    let data = world.helper.applier.layout.data_dir();
    let folder = |name: &str| data.join(format!("p0000000a-src-{name}"));
    for name in ["x", "y"] {
        fs::create_dir_all(folder(name)).unwrap();
    }

    world.helper.host_names = Some(Vec::new());
    world.pass();
    assert!(!world
        .in_effect()
        .contains(&"p0000000a-source-x.json".to_string()));
    assert!(folder("x").exists(), "the host's names cannot be read");
    world.helper.host_names = Some(vec!["web-1".into()]);

    world.hand_over(&[("Billing", &product("a2", &[x], &["p0000000a-src-y"]))]);
    world.pass();
    assert!(folder("y").exists(), "switched off");
    fs::write(world.dir.join("host-configuration.json"), "{").unwrap();
    world.hand_over(&[("Billing", &product("a3", &[x, y], &[]))]);
    world.pass();
    assert!(
        folder("y").exists(),
        "on again, the own handover unreadable"
    );

    world.hand_over_own(&own);
    world.hand_over(&[("Billing", &product("a4", &[x], &[]))]);
    world.pass();
    assert!(folder("x").exists() && !folder("y").exists(), "y is gone");
}

/// The own product's sources without a sink (the policy's defaults allow none).
fn own_without_sink(version: &str) -> HostConfiguration {
    let mut shared = pipeline(&["stamp-a"]);
    shared.as_object_mut().unwrap().remove("sinks");
    configuration(
        version,
        vec![
            file("a.json", "r1", source("a", ".a = 1")),
            file("pipeline.json", "r1", shared),
        ],
    )
}

/// Two configurations that claim what Vector lets only one component have (on Windows an event
/// log channel, #2118 part 6c-2), new together (the agent's start): the own configuration keeps
/// it and the other product's file is refused, never the other way round.
#[test]
fn a_product_claiming_what_the_own_configuration_reads_is_refused_not_the_own_one() {
    let mut world = ProductsHelper::new();
    let mut own = own_without_sink("v1");
    own.files[0] = file("a.json", "r1", source("a", ".a = \"CLAIMS_channel\""));
    let a = tagged_product(
        "p0000000a",
        "a1",
        &[("x", ".x = \"CLAIMS_channel\"")],
        Some(&[]),
    );
    world.hand_over_own(&own);
    world.hand_over(&[("Billing", &a)]);
    let status = world.pass();
    assert!(
        status.configuration.as_ref().unwrap().complete,
        "{status:#?}"
    );
    let billing = &status.additional["p0000000a"];
    assert!(!billing.complete, "{status:#?}");
    assert!(
        billing.line().contains("claimed by multiple components"),
        "{}",
        billing.line()
    );
    assert_eq!(
        world.in_effect(),
        ["00-base.json", "a.json", "pipeline.json"]
    );
}

/// "Seen when" of part 6c: two products on one host ship through its one agent. The own
/// configuration and two additional ones are applied together; a file Vector refuses in one
/// product is refused alone, and the own product and the other product are fully applied and
/// report so; the products' sources are not the own product's sensors.
#[test]
fn two_products_ship_beside_the_own_one_and_a_refused_file_stays_with_its_product() {
    let mut world = ProductsHelper::new();
    let own = own_without_sink("v1");
    let a = tagged_product("p0000000a", "a1", &[("x", ".x = 1")], Some(&[]));
    let b = tagged_product("p0000000b", "b1", &[("y", "INVALID")], Some(&[]));
    world.hand_over_own(&own);
    world.hand_over(&[("Billing", &a), ("Gateway", &b)]);

    let status = world.pass();
    let configuration = status.configuration.clone().unwrap();
    assert_eq!(configuration.version, "v1");
    assert!(configuration.complete, "{status:#?}");
    assert_eq!(configuration.problem, None, "{status:#?}");
    let billing = &status.additional["p0000000a"];
    assert_eq!(
        (
            billing.product.as_str(),
            billing.version.as_deref(),
            billing.complete
        ),
        ("Billing", Some("a1"), true),
        "{status:#?}"
    );
    assert_eq!(billing.line(), "applied a1");
    let gateway = &status.additional["p0000000b"];
    assert!(!gateway.complete, "{status:#?}");
    let line = gateway.line();
    assert!(
        line.starts_with("b1 not fully applied: p0000000b-source-y.json r1 refused"),
        "{line}"
    );
    assert!(!line.contains("pw-not-real"), "{line}");
    assert_eq!(
        world.in_effect(),
        [
            "00-base.json",
            "a.json",
            "p0000000a-source-x.json",
            "pipeline.json"
        ]
    );
    // The products' sources follow the own product's among the sensors.
    assert!(
        status.sources.contains_key("p0000000a-src-x"),
        "{status:#?}"
    );
    let readings = hsm_linux_probe_logs::sensors::Readings::of(&status, None, None);
    let ids: Vec<&str> = readings
        .sources
        .iter()
        .map(|(id, _, _)| id.as_str())
        .collect();
    assert_eq!(ids, ["src-a", "p0000000a-src-x", "p0000000b-src-y"]);

    // Gateway's key is removed: its entry goes, and so do its read positions; the rest stays.
    let data = world.helper.applier.layout.data_dir();
    for id in ["src-a", "p0000000a-src-x", "p0000000b-src-y"] {
        fs::create_dir_all(data.join(id)).unwrap();
        fs::write(data.join(id).join("checkpoints.json"), b"{}").unwrap();
    }
    world.hand_over(&[("Billing", &a)]);
    let status = world.pass();
    assert!(status.configuration.as_ref().unwrap().complete);
    assert_eq!(status.additional.keys().collect::<Vec<_>>(), ["p0000000a"]);
    assert!(!data.join("p0000000b-src-y").exists());
    assert!(data.join("src-a").exists() && data.join("p0000000a-src-x").exists());

    // No product left (the file removed): Billing goes too, the own product runs on.
    world.hand_over(&[]);
    let status = world.pass();
    assert!(status.additional.is_empty());
    assert_eq!(
        world.in_effect(),
        ["00-base.json", "a.json", "pipeline.json"]
    );
    assert!(!data.join("p0000000a-src-x").exists() && data.join("src-a").exists());
    assert!(status.configuration.unwrap().complete);
}

/// A new product's configuration that Vector will not run with (its reload refused) is left out
/// with why, and the own product goes on as applied; the product is tried again when it changes
/// or the retry period has passed.
#[test]
fn a_product_vector_will_not_run_with_is_left_out_and_the_own_one_goes_on() {
    let mut world = ProductsHelper::new();
    let own = own_without_sink("v1");
    world.hand_over_own(&own);
    let status = world.pass();
    assert!(status.configuration.unwrap().complete);

    let a = tagged_product("p0000000a", "a1", &[("x", ".x = 1")], Some(&[]));
    world.hand_over(&[("Billing", &a)]);
    world.world.borrow_mut().reload = Reload::Refuse;
    let start = std::time::Instant::now();
    let status = world.pass_at(start);
    let configuration = status.configuration.clone().unwrap();
    assert!(
        configuration.complete,
        "the own product goes on: {status:#?}"
    );
    assert_eq!(configuration.problem, None, "{status:#?}");
    let billing = &status.additional["p0000000a"];
    assert!(!billing.complete);
    assert!(
        billing
            .line()
            .starts_with("a1 not fully applied: left out: Vector did not run with it"),
        "{}",
        billing.line()
    );
    assert_eq!(
        world.in_effect(),
        ["00-base.json", "a.json", "pipeline.json"]
    );

    // Not tried again pass after pass.
    let status = world.pass_at(start + Duration::from_secs(30));
    assert!(
        world.world.borrow().calls.is_empty(),
        "{:?}",
        world.world.borrow().calls
    );
    assert!(!status.additional["p0000000a"].complete);

    // After the retry period, with a Vector that takes it: applied.
    world.world.borrow_mut().reload = Reload::Confirm;
    let status = world.pass_at(start + Duration::from_secs(3601));
    assert_eq!(
        status.additional["p0000000a"].line(),
        "applied a1",
        "{status:#?}"
    );
    assert_eq!(
        world.in_effect(),
        [
            "00-base.json",
            "a.json",
            "p0000000a-source-x.json",
            "pipeline.json"
        ]
    );
}

/// A product's new configuration Vector will not run with is held, and its last good one stays
/// in effect meanwhile (not removed), with both versions named.
#[test]
fn a_products_change_vector_will_not_run_with_keeps_its_last_good_one() {
    let mut world = ProductsHelper::new();
    world.hand_over_own(&own_without_sink("v1"));
    let a1 = tagged_product("p0000000a", "a1", &[("x", ".x = 1")], Some(&[]));
    world.hand_over(&[("Billing", &a1)]);
    let start = std::time::Instant::now();
    let status = world.pass_at(start);
    assert_eq!(status.additional["p0000000a"].line(), "applied a1");

    let a2 = tagged_product("p0000000a", "a2", &[("y", ".y = 1")], Some(&[]));
    world.hand_over(&[("Billing", &a2)]);
    world.world.borrow_mut().reload = Reload::Refuse;
    let status = world.pass_at(start + Duration::from_secs(30));
    assert!(
        status.configuration.clone().unwrap().complete,
        "{status:#?}"
    );
    let line = status.additional["p0000000a"].line();
    assert!(
        line.starts_with("a2 not fully applied: left out: Vector did not run with it")
            && line.ends_with("; a1 stays in effect"),
        "{line}"
    );
    assert_eq!(
        world.in_effect(),
        [
            "00-base.json",
            "a.json",
            "p0000000a-source-x.json",
            "pipeline.json"
        ]
    );

    // The next pass keeps a1 and does not try a2 again.
    let status = world.pass_at(start + Duration::from_secs(60));
    assert!(
        world.world.borrow().calls.is_empty(),
        "{:?}",
        world.world.borrow().calls
    );
    assert!(status.additional["p0000000a"]
        .line()
        .ends_with("; a1 stays in effect"));
    assert!(world
        .in_effect()
        .contains(&"p0000000a-source-x.json".to_string()));
}

const BREAKS: &str = "BREAKS_VECTOR";

/// The bot's finding on part 6c: when several products changed in one pass (every product after
/// the helper starts) and Vector does not run with the set, only the products it refuses are
/// held: each is added back alone, so a healthy product beside a broken one ships.
#[test]
fn of_two_new_products_only_the_one_vector_refuses_is_held() {
    let mut world = ProductsHelper::new();
    world.hand_over_own(&own_without_sink("v1"));
    let start = std::time::Instant::now();
    world.pass_at(start);
    world.break_on(BREAKS);
    let broken = tagged_product(
        "p0000000a",
        "a1",
        &[("x", ".x = \"BREAKS_VECTOR\"")],
        Some(&[]),
    );
    let healthy = tagged_product("p0000000b", "b1", &[("y", ".y = 1")], Some(&[]));
    world.hand_over(&[("Billing", &broken), ("Gateway", &healthy)]);
    let status = world.pass_at(start + Duration::from_secs(30));
    assert!(
        status.configuration.clone().unwrap().complete,
        "{status:#?}"
    );
    assert_eq!(
        status.additional["p0000000b"].line(),
        "applied b1",
        "{status:#?}"
    );
    let line = status.additional["p0000000a"].line();
    assert!(
        line.starts_with("a1 not fully applied: left out: Vector did not run with it"),
        "{line}"
    );
    assert_eq!(
        world.in_effect(),
        [
            "00-base.json",
            "a.json",
            "p0000000b-source-y.json",
            "pipeline.json"
        ]
    );

    // Its retry does not take the healthy one out: Billing is held again, Gateway runs on.
    let status = world.pass_at(start + Duration::from_secs(30 + 3601));
    assert_eq!(
        status.additional["p0000000b"].line(),
        "applied b1",
        "{status:#?}"
    );
    assert!(!status.additional["p0000000a"].complete);
    assert_eq!(
        world.in_effect(),
        [
            "00-base.json",
            "a.json",
            "p0000000b-source-y.json",
            "pipeline.json"
        ]
    );

    // Fixed: both ship.
    let fixed = tagged_product("p0000000a", "a2", &[("x", ".x = 1")], Some(&[]));
    world.hand_over(&[("Billing", &fixed), ("Gateway", &healthy)]);
    let status = world.pass_at(start + Duration::from_secs(30 + 3601 + 30));
    assert_eq!(
        status.additional["p0000000a"].line(),
        "applied a2",
        "{status:#?}"
    );
    assert_eq!(
        status.additional["p0000000b"].line(),
        "applied b1",
        "{status:#?}"
    );
}

/// After a helper restart every product counts as changed (what ran is known only in memory):
/// one product that breaks the set still does not take the other out.
#[test]
fn after_a_restart_one_broken_product_does_not_take_the_others_out() {
    let mut world = ProductsHelper::new();
    world.hand_over_own(&own_without_sink("v1"));
    let a1 = tagged_product("p0000000a", "a1", &[("x", ".x = 1")], Some(&[]));
    let b1 = tagged_product("p0000000b", "b1", &[("y", ".y = 1")], Some(&[]));
    world.hand_over(&[("Billing", &a1), ("Gateway", &b1)]);
    let status = world.pass();
    assert_eq!(status.additional["p0000000a"].line(), "applied a1");
    assert_eq!(status.additional["p0000000b"].line(), "applied b1");

    world.restart();
    world.break_on(BREAKS);
    let a2 = tagged_product(
        "p0000000a",
        "a2",
        &[("x", ".x = \"BREAKS_VECTOR\"")],
        Some(&[]),
    );
    world.hand_over(&[("Billing", &a2), ("Gateway", &b1)]);
    let status = world.pass();
    assert!(
        status.configuration.clone().unwrap().complete,
        "{status:#?}"
    );
    assert_eq!(
        status.additional["p0000000b"].line(),
        "applied b1",
        "{status:#?}"
    );
    assert!(!status.additional["p0000000a"].complete, "{status:#?}");
    assert!(world
        .in_effect()
        .contains(&"p0000000b-source-y.json".to_string()));
    assert!(world.in_effect().contains(&"a.json".to_string()));
}

/// The bot's finding on part 6c: a missing own handover leaves the own files as they are (as
/// before part 6c), and the additional products are still added and removed beside them.
#[test]
fn a_missing_own_handover_leaves_the_own_files_and_products_still_change() {
    let mut world = ProductsHelper::new();
    world.hand_over_own(&own_without_sink("v1"));
    world.pass();
    let own_files = ["00-base.json", "a.json", "pipeline.json"];
    assert_eq!(world.in_effect(), own_files);

    fs::remove_file(world.dir.join("host-configuration.json")).unwrap();
    let status = world.pass();
    assert_eq!(world.in_effect(), own_files);
    assert!(
        world.world.borrow().calls.is_empty(),
        "{:?}",
        world.world.borrow().calls
    );
    assert_eq!(status.configuration.unwrap().version, "v1");

    let a = tagged_product("p0000000a", "a1", &[("x", ".x = 1")], Some(&[]));
    world.hand_over(&[("Billing", &a)]);
    let status = world.pass();
    assert_eq!(
        status.additional["p0000000a"].line(),
        "applied a1",
        "{status:#?}"
    );
    assert_eq!(
        world.in_effect(),
        [
            "00-base.json",
            "a.json",
            "p0000000a-source-x.json",
            "pipeline.json"
        ]
    );

    world.hand_over(&[]);
    world.pass();
    assert_eq!(world.in_effect(), own_files);
}

/// A host that never shipped another product: a missing own handover changes nothing at all.
#[test]
fn a_missing_own_handover_on_a_host_without_products_changes_nothing() {
    let mut world = ProductsHelper::new();
    world.hand_over_own(&own_without_sink("v1"));
    world.pass();
    fs::remove_file(world.dir.join("host-configuration.json")).unwrap();
    world.pass();
    assert!(
        world.world.borrow().calls.is_empty(),
        "{:?}",
        world.world.borrow().calls
    );
    assert_eq!(
        world.in_effect(),
        ["00-base.json", "a.json", "pipeline.json"]
    );
}

/// A handover of the products the helper cannot take as a whole (readable by others) changes
/// nothing for them and is named; one entry it cannot take is refused alone.
#[test]
fn a_products_handover_the_helper_cannot_read_keeps_what_is_in_effect() {
    let mut world = ProductsHelper::new();
    let own = own_without_sink("v1");
    let a = tagged_product("p0000000a", "a1", &[("x", ".x = 1")], Some(&[]));
    world.hand_over_own(&own);
    world.hand_over(&[("Billing", &a)]);
    world.pass();
    let data = world.helper.applier.layout.data_dir();
    fs::create_dir_all(data.join("p0000000a-src-x")).unwrap();

    let path = world.dir.join(hsm_linux_probe_logs::additional::FILE_NAME);
    fs::set_permissions(&path, fs::Permissions::from_mode(0o644)).unwrap();
    let status = world.pass();
    let problem = status.additional_handover.clone().unwrap();
    assert!(problem.contains("readable by others"), "{problem}");
    assert!(world
        .in_effect()
        .contains(&"p0000000a-source-x.json".to_string()));
    assert!(data.join("p0000000a-src-x").exists());
    assert!(status.configuration.unwrap().complete);

    // An entry tagged with another product's tag is refused alone, and its product's read
    // positions stay.
    let mut wrong = tagged_product("p0000000b", "b1", &[("y", ".y = 1")], Some(&[]));
    wrong.files[0].name = "p0000000c-source-y.json".into();
    world.hand_over(&[("Billing", &a), ("Gateway", &wrong)]);
    let status = world.pass();
    assert!(status.additional_handover.is_none());
    assert_eq!(status.additional["p0000000a"].line(), "applied a1");
    let refused = &status.additional["p0000000c"];
    assert!(
        refused.problem.as_deref().unwrap().starts_with(
            "refused: component 'p0000000b-src-y' does not carry the product's tag p0000000c"
        ),
        "{refused:?}"
    );
}

/// A product's containers as the server composes them for a 0.18.18 agent (#2118): its
/// convention reads `app-` and leaves out `app-api`, which its module source `api` reads. `vrl`:
/// the module stamp's VRL (the fake validator refuses `INVALID`); `listed`: the module's names.
fn module_containers(vrl: &str, listed: &[&str]) -> Vec<ConfigFile> {
    let mut convention = source_at("containers", "/unused", ".kind = \"c\"");
    convention["sources"]["src-containers"] = json!({
        "type": "docker_logs",
        "includeContainers": ["app-"],
        "leaveOut": [{"source": "src-container-api", "containers": [{"name": "app-api"}]}]
    });
    let mut module = source_at("container-api", "/unused", vrl);
    module["sources"]["src-container-api"] = json!({
        "type": "docker_logs",
        "includeContainers": listed,
        "module": {
            "product": "0a1b2c3d-0000-4000-8000-000000000001",
            "containers": listed
                .iter()
                .map(|name| json!({"name": name, "enteredAt": "2026-12-01T10:00:00.0000000Z"}))
                .collect::<Vec<_>>()
        }
    });
    vec![
        file("source-containers.json", "r1", convention),
        file("source-container-api.json", "r1", module),
        file(
            "pipeline.json",
            "r1",
            pipeline(&["stamp-containers", "stamp-container-api"]),
        ),
    ]
}

impl Host {
    /// One configuration step of the helper with the own configuration only.
    fn step(
        &mut self,
        in_effect: &mut hsm_linux_probe_logs::configure::InEffect,
        own: &HostConfiguration,
    ) {
        self.step_with(in_effect, own, None);
    }

    /// One configuration step with the additional product `p0000000a`, "Shop", beside it.
    fn step_with(
        &mut self,
        in_effect: &mut hsm_linux_probe_logs::configure::InEffect,
        own: &HostConfiguration,
        shop: Option<&HostConfiguration>,
    ) -> hsm_linux_probe_logs::status::Status {
        let policy = self.policy.clone();
        let mut status = hsm_linux_probe_logs::status::Status::new(0, 0);
        let mut notes = Vec::new();
        in_effect.step(
            &mut self.applier,
            hsm_linux_probe_logs::configure::Inputs {
                policy: Some(&policy),
                own: Ok(Some(own.clone())),
                additional: Ok(shop.map(|shop| hsm_linux_probe_logs::additional::Handover {
                    products: vec![hsm_linux_probe_logs::additional::Product {
                        tag: SHOP.into(),
                        product: "Shop".into(),
                        configuration: shop.clone(),
                    }],
                    refused: vec![],
                })),
                retry_period: Duration::from_secs(300),
                mono: std::time::Instant::now(),
            },
            &|configuration| configuration.clone(),
            &mut status,
            &mut notes,
        );
        status
    }

    /// The last transform of the convention's source, which drops what it leaves out.
    fn convention(&self) -> String {
        let text = self.config("source-containers.json").unwrap();
        serde_json::from_str::<Value>(&text).unwrap()["transforms"]["src-containers"]["source"]
            .as_str()
            .unwrap()
            .to_string()
    }
}

const SHOP: &str = "p0000000a";

/// The additional product "Shop": one container source, `source`, with its stamp and sink.
fn shop_containers(version: &str, source: Value) -> HostConfiguration {
    let mut spec = tagged_source(SHOP, "ctr", ".kind = \"shop\"");
    spec["sources"][format!("{SHOP}-src-ctr")] = source;
    let mut shop = tagged_product(SHOP, version, &[], Some(&[]));
    shop.files = vec![file(&format!("{SHOP}-source-ctr.json"), version, spec)];
    shop
}

/// A module source of the product Shop, which listed `name` before the own product did.
fn shop_module(name: &str) -> Value {
    json!({
        "type": "docker_logs",
        "includeContainers": [name],
        "module": {
            "product": "00000000-0000-4000-8000-000000000002",
            "containers": [{"name": name, "enteredAt": "2026-11-01T10:00:00.0000000Z"}]
        }
    })
}

fn containers_policy() -> Policy {
    Policy::parse(r#"{"sinkHosts": ["logs.example.com"], "containers": ["app-"]}"#).unwrap()
}

/// #2118: while the module source is applied, the convention leaves its container out.
#[test]
fn a_convention_leaves_out_what_its_products_applied_module_source_reads() {
    let mut host = Host::new();
    host.policy = containers_policy();
    let mut in_effect = hsm_linux_probe_logs::configure::InEffect::default();
    host.step(
        &mut in_effect,
        &configuration("v1", module_containers(".kind = \"api\"", &["app-api"])),
    );

    assert!(host.config("source-container-api.json").is_some());
    assert!(
        host.convention()
            .contains("\nif hsm_c == \"app-api\" { abort }\n"),
        "{}",
        host.convention()
    );
}

/// Finding 2 of the review of 2026-12-15: a module source the host's policy refuses reads
/// nothing, so the convention keeps reading its container.
#[test]
fn a_module_source_the_policy_refuses_leaves_its_container_to_the_convention() {
    let mut host = Host::new();
    host.policy = containers_policy();
    let mut in_effect = hsm_linux_probe_logs::configure::InEffect::default();
    // `web-api` is outside the policy: the module's file is refused.
    host.step(
        &mut in_effect,
        &configuration(
            "v1",
            module_containers(".kind = \"api\"", &["app-api", "web-api"]),
        ),
    );

    assert_eq!(host.config("source-container-api.json"), None);
    assert!(!host.convention().contains("hsm_c =="));
}

/// The same when Vector refuses the module's file: the helper applies again without the
/// division, and stays so while that version is sent.
#[test]
fn a_module_source_vector_refuses_leaves_its_container_to_the_convention() {
    let mut host = Host::new();
    host.policy = containers_policy();
    let mut in_effect = hsm_linux_probe_logs::configure::InEffect::default();
    let refused = configuration("v1", module_containers(".x = \"INVALID\"", &["app-api"]));
    host.step(&mut in_effect, &refused);

    assert_eq!(host.config("source-container-api.json"), None);
    assert!(!host.convention().contains("hsm_c =="));
    let validations = *host.validations.borrow();
    host.step(&mut in_effect, &refused);
    assert_eq!(
        *host.validations.borrow(),
        validations,
        "the same configuration again is not applied again"
    );
    assert!(!host.convention().contains("hsm_c =="));

    // A version Vector takes divides the containers again.
    let mut fixed = module_containers(".kind = \"api\"", &["app-api"]);
    fixed[1].version = "r2".into();
    host.step(&mut in_effect, &configuration("v2", fixed));
    assert!(host.config("source-container-api.json").is_some());
    assert!(host
        .convention()
        .contains("if hsm_c == \"app-api\" { abort }"));
}

/// #2208: while a new version of a container source is refused, the one in effect goes on with the
/// containers of now; the read positions of a container go when Docker deleted it.
#[test]
fn a_kept_source_reads_a_container_made_again_and_the_deleted_ones_positions_go() {
    let mut host = Host::new();
    host.policy = containers_policy();
    let mut in_effect = hsm_linux_probe_logs::configure::InEffect::default();
    let (old, new) = ("1".repeat(64), "2".repeat(64));
    let with = |id: &str, vrl: &str| {
        let mut files = module_containers(vrl, &["app-api"]);
        files[1].spec["sources"]["src-container-api"]["found"] = json!([{
            "id": id, "name": "app-api", "created": "2026-12-01T10:00:00.5Z", "image": "img:1",
            "labels": {}, "rotated": 0, "compressed": false, "sinceMs": 5
        }]);
        files[1].version = vrl.into();
        files
    };
    let data = host.applier.layout.data_dir();
    let folder = |id: &str| data.join(format!("src-container-api__files_{}", &id[..12]));
    let (old_folder, new_folder) = (folder(&old), folder(&new));
    host.applier.containers.present = Some([old[..12].to_string()].into());
    host.step(&mut in_effect, &configuration("v1", with(&old, ".a = 1")));
    let text = |host: &Host| host.config("source-container-api.json").unwrap();
    assert!(text(&host).contains(&old));
    fs::create_dir_all(&old_folder).unwrap();
    fs::create_dir_all(&new_folder).unwrap();

    let refused = configuration("v2", with(&new, ".x = \"INVALID\""));
    let kept = with(&new, ".a = 1")[1].spec.clone();
    let name = "source-container-api.json".to_string();
    host.applier.containers.refreshed = [(name, kept)].into();
    host.applier.containers.present = Some([new[..12].to_string()].into());
    host.step(&mut in_effect, &refused);
    let now = text(&host);
    assert!(now.contains(&new) && !now.contains(&old), "{now}");
    assert!(now.contains(".a = 1"), "{now}");
    assert!(!old_folder.exists() && new_folder.exists());
    let specs = host.applier.applied_specs();
    let spec = &specs["source-container-api.json"];
    assert_eq!(spec["sources"]["src-container-api"]["found"][0]["id"], new);
    // Not due for the same containers again.
    assert!(!host.applier.containers.due());
}

/// What a container source leaves out, as rendered: the line that drops it, if there is one.
fn drops(text: &str) -> String {
    let file: Value = serde_json::from_str(text).unwrap();
    let transforms = file["transforms"].as_object();
    transforms
        .into_iter()
        .flatten()
        .filter_map(|(_, transform)| transform["source"].as_str())
        .flat_map(str::lines)
        .filter(|line| line.starts_with("if hsm_c == ") || line.starts_with("if starts_with(hsm_c"))
        .collect()
}

/// Where each container source of the files in effect leaves something out, as rendered.
fn left_out(host: &Host) -> Vec<String> {
    let mut found = Vec::new();
    for name in host.config_names() {
        if !drops(&host.config(&name).unwrap()).is_empty() {
            found.push(name);
        }
    }
    found
}

fn lines(entries: &[hsm_linux_probe_logs::status::NotRead]) -> Vec<String> {
    entries.iter().map(|entry| entry.line()).collect()
}

/// The own product's containers, the module renamed from `app-old` to `name`.
fn renamed(vrl: &str, name: &str, version: &str) -> Vec<ConfigFile> {
    let mut files = module_containers(vrl, &[name]);
    files[0].spec["sources"]["src-containers"]["leaveOut"][0]["containers"][0]["name"] =
        json!(name);
    files[0].version = version.into();
    files[1].version = version.into();
    files
}

/// Findings 10 and 11 of the review: the module changes its name and Vector refuses the new
/// version. The product is not clean, so its convention leaves out nothing: the module's version
/// before still reads `app-old` and nobody else reads `app-new`. Both sources say what is read
/// twice, also after a restart of the helper.
#[test]
fn a_product_whose_new_version_is_refused_reads_twice_and_says_so() {
    for name in ["app-new", "jobs-new"] {
        let mut host = Host::new();
        host.policy = Policy::parse(
            r#"{"sinkHosts": ["logs.example.com"], "containers": ["app-", "jobs-"]}"#,
        )
        .unwrap();
        let mut in_effect = hsm_linux_probe_logs::configure::InEffect::default();
        host.step(
            &mut in_effect,
            &configuration("v1", renamed(".kind = \"api\"", "app-old", "r1")),
        );
        assert_eq!(left_out(&host), ["source-containers.json"]);
        assert!(in_effect.claims.read_twice.is_empty());

        let mut files = renamed(".x = \"INVALID\"", name, "r2");
        if name == "jobs-new" {
            // Out of the convention's prefix: the server leaves the entry out altogether.
            files[0].spec["sources"]["src-containers"]
                .as_object_mut()
                .unwrap()
                .remove("leaveOut");
        }
        let refused = configuration("v2", files);
        for _restart in 0..2 {
            host.step(&mut in_effect, &refused);
            assert!(host.config("source-container-api.json").is_some());
            assert_eq!(left_out(&host), [""; 0]);
            assert_eq!(
                lines(&in_effect.claims.read_twice),
                [
                    "src-container-api: container 'app-old' is read here and by this product's source 'src-containers' too",
                    "src-containers: container 'app-old' is read here and by this product's source 'src-container-api' too",
                ]
            );
            in_effect = Default::default();
        }
    }
}

/// The source itself drops what it leaves out, so it does so whatever reads it: here a filter, not
/// a remap (finding 16).
#[test]
fn a_source_that_a_filter_reads_leaves_names_out_too() {
    let mut host = Host::new();
    host.policy = containers_policy();
    let mut in_effect = hsm_linux_probe_logs::configure::InEffect::default();
    let mut files = module_containers(".kind = \"api\"", &["app-api"]);
    files[0].spec["transforms"]["stamp-containers"] =
        json!({"type": "filter", "inputs": ["src-containers"], "condition": "true"});
    let sent = configuration("v1", files);
    host.step(&mut in_effect, &sent);

    assert!(host.config("source-containers.json").is_some());
    assert!(host.config("source-container-api.json").is_some());
    assert_eq!(left_out(&host), ["source-containers.json"]);
    assert!(in_effect.claims.read_twice.is_empty());
    assert!(in_effect.applied.as_ref().unwrap().2.complete());
    let validations = *host.validations.borrow();
    host.step(&mut in_effect, &sent);
    assert_eq!(*host.validations.borrow(), validations);
}

/// Finding 1: the own module leaves `app-api` to Shop, which listed it first; its next version is
/// refused and Shop is removed. The version kept is rendered again without what it left out, so
/// it reads the container nobody else reads; also when the helper restarted in between.
#[test]
fn a_kept_version_leaves_out_nothing_for_a_product_that_is_gone() {
    for restart in [false, true] {
        let mut host = Host::new();
        host.policy = containers_policy();
        let mut in_effect = hsm_linux_probe_logs::configure::InEffect::default();
        let only_module = |vrl: &str, version: &str| {
            let mut files = module_containers(vrl, &["app-api"]);
            files.remove(0);
            files[0].version = version.into();
            files[1].spec = pipeline(&["stamp-container-api"]);
            configuration(version, files)
        };
        let shop = shop_containers("s1", shop_module("app-api"));
        host.step_with(&mut in_effect, &only_module(".x = 1", "r1"), Some(&shop));
        assert_eq!(left_out(&host), ["source-container-api.json"]);
        assert_eq!(
            lines(&in_effect.claims.not_read),
            ["src-container-api: read by product Shop, which listed it first: container 'app-api' is read there, not by this source"]
        );

        if restart {
            in_effect = Default::default();
        }
        host.step_with(&mut in_effect, &only_module(".x = \"INVALID\"", "r2"), None);
        let kept = host.config("source-container-api.json").unwrap();
        assert!(kept.contains(".x = 1"), "{kept}");
        assert_eq!(left_out(&host), [""; 0]);
        assert!(in_effect.claims.not_read.is_empty());
    }
}

/// Findings 3 and 4 and the second review's two: a source whose own file or whose product's
/// pipeline is refused takes nothing, from the first apply on, after a restart of the helper too.
/// Vector is shown no set in which the other product leaves the container out.
#[test]
fn a_product_not_fully_in_effect_never_takes_a_container() {
    for refused in ["source", "pipeline"] {
        let mut host = Host::new();
        host.policy = containers_policy();
        let mut in_effect = hsm_linux_probe_logs::configure::InEffect::default();
        let own = configuration("v1", module_containers(".x = 1", &["app-api"]));
        let mut shop = shop_containers("s1", shop_module("app-api"));
        let pipe = |vrl: &str| {
            json!({"transforms": {format!("{SHOP}-mask"): {
                "type": "remap", "inputs": [format!("{SHOP}-stamp-ctr")], "source": vrl
            }}})
        };
        shop.files
            .push(file(&format!("{SHOP}-pipeline.json"), "s1", pipe(".")));
        if refused == "pipeline" {
            shop.files[1].spec = pipe("INVALID");
        } else {
            shop.files[0].spec["transforms"][format!("{SHOP}-stamp-ctr")]["source"] =
                json!("INVALID");
        }
        host.step(&mut in_effect, &own);
        for _restart in 0..2 {
            let before = host.world.borrow().reloaded;
            host.step_with(&mut in_effect, &own, Some(&shop));
            assert!(
                host.world.borrow().reloaded <= before + 1.0,
                "one change at most"
            );
            // Only the division inside the own product.
            assert_eq!(left_out(&host), ["source-containers.json"], "{refused}");
            let twice = in_effect.claims.read_twice.len();
            assert_eq!(twice, if refused == "pipeline" { 2 } else { 0 });
            in_effect = Default::default();
        }
    }
}

/// Finding 12: what Vector keeps of a product that is gone, or of a source that is no container
/// source any more, is still read there and said, and the product takes part in nothing.
#[test]
fn a_file_that_stays_though_it_should_go_is_still_counted() {
    let mut host = Host::new();
    host.policy = containers_policy();
    let mut in_effect = hsm_linux_probe_logs::configure::InEffect::default();
    let own = configuration("v1", module_containers(".x = 1", &["app-api"]));
    host.step(&mut in_effect, &own);

    // The module becomes a folder the policy does not allow: its container version stays.
    let mut files = module_containers(".x = 1", &["app-api"]);
    files[0].spec["sources"]["src-containers"]
        .as_object_mut()
        .unwrap()
        .remove("leaveOut");
    files[1] = file(
        "source-container-api.json",
        "r2",
        source_at("container-api", "/etc/x", ".x = 1"),
    );
    host.step(&mut in_effect, &configuration("v2", files));
    assert!(host
        .config("source-container-api.json")
        .unwrap()
        .contains("docker_logs"));
    assert_eq!(in_effect.claims.read_twice.len(), 2);
}

/// A file no longer sent that Vector cannot go without makes its product not clean too: its module
/// takes nothing, though every file sent is in effect.
#[test]
fn a_file_that_cannot_be_removed_makes_its_product_not_clean() {
    let mut host = Host::new();
    host.policy = containers_policy();
    let mut in_effect = hsm_linux_probe_logs::configure::InEffect::default();
    let module = |sent: usize| {
        let mut files = module_containers(".x = 1", &["app-api"]);
        files.remove(0);
        files[0].spec["transforms"]["stamp-container-api"]["source"] = json!(".x = \"needs_x\"");
        files[1].spec = pipeline(&["stamp-container-api"]);
        let other = json!({"type": "docker_logs", "includeContainers": ["app-other"]});
        files.push(file("x.json", "r1", json!({"sources": {"src-x": other}})));
        files.truncate(sent);
        configuration(&format!("v{sent}"), files)
    };
    let shop = shop_containers(
        "s1",
        json!({"type": "docker_logs", "includeContainers": ["app-"]}),
    );
    host.step_with(&mut in_effect, &module(3), Some(&shop));
    assert_eq!(left_out(&host), [format!("{SHOP}-source-ctr.json")]);

    host.step_with(&mut in_effect, &module(2), Some(&shop));
    let outcome = &in_effect.applied.as_ref().unwrap().2.files["x.json"];
    assert!(
        matches!(outcome, FileOutcome::RemovalRefused { .. }),
        "{outcome:?}"
    );
    assert_eq!(left_out(&host), [""; 0]);
    assert_eq!(
        in_effect.claims.read_twice.len(),
        4,
        "app-api and app-other"
    );
}

/// Findings 2 and 14: an apply that changes nothing (a broken `local` folder, a reload Vector
/// refuses) leaves what is said as it is: it is said of what runs.
#[test]
fn what_is_said_is_said_of_the_files_that_run() {
    let mut host = Host::new();
    host.policy = containers_policy();
    let mut in_effect = hsm_linux_probe_logs::configure::InEffect::default();
    let reading = |name: &str, version: &str| {
        let mut files = module_containers(".x = 1", &["app-api"]);
        files.truncate(1);
        let convention = files[0].spec["sources"]["src-containers"]
            .as_object_mut()
            .unwrap();
        convention.remove("leaveOut");
        convention["includeContainers"] = json!([name]);
        files[0].version = version.into();
        configuration(version, files)
    };
    let mut theirs = json!({"type": "docker_logs", "includeContainers": ["app-"]});
    theirs["includeImages"] = json!(["shop/api"]);
    let shop = shop_containers("s1", theirs);
    host.step_with(&mut in_effect, &reading("app-a", "r1"), Some(&shop));
    let said = in_effect.claims.clone();
    assert_eq!(said.read_twice.len(), 2);

    host.world.borrow_mut().reload = Reload::Refuse;
    host.world.borrow_mut().scrapes = 0;
    host.step_with(&mut in_effect, &reading("app-b", "r2"), Some(&shop));
    assert!(matches!(
        in_effect.applied.as_ref().unwrap().2.vector,
        VectorOutcome::RolledBack { .. }
    ));
    assert_eq!(in_effect.claims, said);

    host.world.borrow_mut().reload = Reload::Confirm;
    let local = host.applier.layout.local_dir();
    fs::create_dir_all(&local).unwrap();
    fs::write(local.join("x.json"), "\"INVALID\"").unwrap();
    host.step_with(&mut in_effect, &reading("app-c", "r3"), Some(&shop));
    assert!(in_effect
        .applied
        .as_ref()
        .unwrap()
        .2
        .local
        .as_ref()
        .unwrap()
        .error
        .is_some());
    assert_eq!(in_effect.claims, said);
}

/// Not only a module's file: an administrator's container source Vector refuses reads nothing, so
/// it takes nothing from another product's convention.
#[test]
fn a_container_source_vector_refuses_takes_nothing_from_another_product() {
    let mut host = Host::new();
    host.policy = containers_policy();
    let mut in_effect = hsm_linux_probe_logs::configure::InEffect::default();
    let own = |vrl: &str, version: &str| {
        let mut source = source_at("admin", "/unused", vrl);
        source["sources"]["src-admin"] =
            json!({"type": "docker_logs", "includeContainers": ["app-api"]});
        configuration(
            version,
            vec![
                file("source-admin.json", version, source),
                file("pipeline.json", "r1", pipeline(&["stamp-admin"])),
            ],
        )
    };
    let mut shop = shop_containers(
        "s1",
        json!({"type": "docker_logs", "includeContainers": ["app-"]}),
    );
    let source = shop.files[0].spec["sources"]
        .as_object_mut()
        .unwrap()
        .remove(&format!("{SHOP}-src-ctr"))
        .unwrap();
    shop.files[0].spec["sources"][format!("{SHOP}-src-containers")] = source;
    shop.files[0].spec["transforms"][format!("{SHOP}-stamp-ctr")]["inputs"] =
        json!([format!("{SHOP}-src-containers")]);
    let of_shop = |host: &Host| host.config(&format!("{SHOP}-source-ctr.json")).unwrap();

    host.step_with(&mut in_effect, &own(".x = \"INVALID\"", "v1"), Some(&shop));
    assert_eq!(host.config("source-admin.json"), None);
    assert!(drops(&of_shop(&host)).is_empty(), "{}", of_shop(&host));

    host.step_with(&mut in_effect, &own(".kind = \"a\"", "v2"), Some(&shop));
    assert!(host.config("source-admin.json").is_some());
    assert!(!drops(&of_shop(&host)).is_empty(), "{}", of_shop(&host));
}

/// After a restart a broken new product makes the set apply in steps, without every other
/// product first: a product left out for a moment is not gone, so its read positions stay.
#[test]
fn a_product_left_out_for_a_moment_keeps_its_read_positions() {
    let mut world = ProductsHelper::new();
    world.hand_over_own(&own_without_sink("v1"));
    let a = tagged_product("p0000000a", "a1", &[("x", ".x = 1")], Some(&[]));
    world.hand_over(&[("Billing", &a)]);
    world.pass();
    let data = world.helper.applier.layout.data_dir();
    let positions = data.join("p0000000a-src-x");
    fs::create_dir_all(&positions).unwrap();

    world.restart();
    world.break_on(BREAKS);
    let b = tagged_product(
        "p0000000b",
        "b1",
        &[("y", ".y = \"BREAKS_VECTOR\"")],
        Some(&[]),
    );
    world.hand_over(&[("Billing", &a), ("Gateway", &b)]);
    let status = world.pass();
    assert_eq!(status.additional["p0000000a"].line(), "applied a1");
    assert!(!status.additional["p0000000b"].complete);
    assert!(positions.exists());

    // The source gone for good takes them with it, as before.
    world.hand_over(&[("Gateway", &b)]);
    world.pass();
    assert!(!positions.exists());
}

/// Two products whose files name their own logins are removed in one handover: neither file can
/// go alone (the other's logins are gone too), both go together.
#[test]
fn two_products_removed_together_both_go() {
    let mut host = Host::new();
    let own = configuration("v1", two_sources());
    let with_sink = |tag: &str| {
        let mut product = tagged_product(tag, "x1", &[("x", ".x = 1")], Some(&[]));
        product.files.push(file(
            &format!("{tag}-pipeline.json"),
            "r1",
            json!({"sinks": {format!("{tag}-store"): {
                "type": "http", "inputs": [format!("{tag}-stamp-x")],
                "uri": "https://logs.example.com/insert/jsonline",
                "auth": {"strategy": "basic",
                         "user": format!("SECRET[store.{tag}.short_user]"),
                         "password": format!("SECRET[store.{tag}.short_password]")}
            }}}),
        ));
        product
    };
    let (a, b) = (with_sink("p0000000a"), with_sink("p0000000b"));
    let both = served(&[("p0000000a", Some(&[])), ("p0000000b", Some(&[]))]);
    let report = host.apply_products(&own, &[&a, &b], &both);
    assert!(report.complete(), "{report:#?}");

    let report = host.apply_products(&own, &[], &served(&[]));
    assert!(report.complete(), "{report:#?}");
    assert_eq!(
        host.config_names(),
        ["00-base.json", "a.json", "b.json", "pipeline.json"]
    );
}

/// The helper starts while one of the two handovers is missing or cannot be read: what it applied
/// before stays, for the own product and for the others.
#[test]
fn a_handover_missing_after_a_restart_leaves_what_is_in_effect() {
    let mut world = ProductsHelper::new();
    let a = tagged_product("p0000000a", "a1", &[("x", ".x = 1")], Some(&[]));
    world.hand_over_own(&own_without_sink("v1"));
    world.hand_over(&[("Billing", &a)]);
    world.pass();
    let all = world.in_effect();
    assert_eq!(all.len(), 4, "{all:?}");
    let data = world.helper.applier.layout.data_dir();
    let positions = data.join("p0000000a-src-x");
    fs::create_dir_all(&positions).unwrap();

    let own = world.dir.join("host-configuration.json");
    let others = world.dir.join(hsm_linux_probe_logs::additional::FILE_NAME);

    fs::remove_file(&own).unwrap();
    world.restart();
    let status = world.pass();
    assert_eq!(world.in_effect(), all, "the own handover is missing");
    assert_eq!(status.configuration.unwrap().version, "v1");

    world.hand_over_own(&own_without_sink("v1"));
    fs::set_permissions(&others, fs::Permissions::from_mode(0o644)).unwrap();
    world.restart();
    for _ in 0..2 {
        let status = world.pass();
        assert!(status.additional_handover.is_some());
        assert_eq!(
            world.in_effect(),
            all,
            "the products' handover is unreadable"
        );
    }
    assert!(positions.exists());

    // Both are back: nothing changed.
    fs::set_permissions(&others, fs::Permissions::from_mode(0o600)).unwrap();
    let status = world.pass();
    assert_eq!(status.additional["p0000000a"].line(), "applied a1");
    assert_eq!(world.in_effect(), all);
}

/// A product as [`two_readers`] and the tests after it use it: a container source and a file source,
/// and a pipeline over the stamps `read` with a sink that uses the product's own logins. `tag:
/// None`: the own product.
fn containers_and_web(
    tag: Option<&str>,
    version: &str,
    web: &str,
    read: &[&str],
) -> HostConfiguration {
    let named = |name: &str| tag.map_or(name.to_string(), |tag| format!("{tag}-{name}"));
    let key = |name: &str| tag.map_or(name.to_string(), |tag| format!("{tag}.{name}"));
    let source = |name: &str, source: Value, vrl: &str| {
        json!({
            "sources": {named(&format!("src-{name}")): source},
            "transforms": {named(&format!("stamp-{name}")): {
                "type": "remap", "inputs": [named(&format!("src-{name}"))], "source": vrl
            }}
        })
    };
    let containers = json!({"type": "docker_logs", "includeContainers": ["app-"]});
    let files = json!({"type": "file", "maxLineBytes": 4096, "retentionSecs": 86400,
                       "include": [format!("/var/log/hsm/{}/*.log", named("web"))]});
    let stamps: Vec<String> = read
        .iter()
        .map(|name| named(&format!("stamp-{name}")))
        .collect();
    let pipeline = json!({
        "transforms": {named("mask"): {"type": "remap", "inputs": stamps, "source": "."}},
        "sinks": {named("store"): {
            "type": "http", "inputs": [named("mask")],
            "uri": "https://logs.example.com/insert/jsonline",
            "auth": {"strategy": "basic",
                     "user": format!("SECRET[store.{}]", key("short_user")),
                     "password": format!("SECRET[store.{}]", key("short_password"))}
        }}
    });
    let named_file = |name: &str, spec| file(&format!("{}.json", named(name)), version, spec);
    HostConfiguration {
        version: version.into(),
        files: vec![
            named_file(
                "source-containers",
                source("containers", containers, ".c = 1"),
            ),
            named_file("source-web", source("web", files, web)),
            named_file("pipeline", pipeline),
        ],
        secrets: Secrets(BTreeMap::from([
            (key("short_user"), "writer".into()),
            (key("short_password"), "pw-not-real".into()),
        ])),
        known_sources: Some(BTreeSet::new()),
    }
}

const BOTH: [&str; 2] = ["containers", "web"];

/// What the sources of `names` in effect ship: those whose stamp their product's pipeline reads.
fn shipped(host: &Host) -> Vec<String> {
    let inputs: Vec<String> = host
        .config_names()
        .iter()
        .filter(|name| name.ends_with("pipeline.json"))
        .flat_map(|name| {
            let text = host.config(name).unwrap();
            let file: Value = serde_json::from_str(&text).unwrap();
            let masks = file["transforms"].as_object().unwrap().clone();
            masks
                .values()
                .flat_map(|mask| mask["inputs"].as_array().unwrap().clone())
                .map(|input| input.as_str().unwrap().to_string())
                .collect::<Vec<_>>()
        })
        .collect();
    inputs
}

/// The policy stops allowing the containers two products read beside their files: each pipeline in
/// effect then names an input that is gone. Vector goes on with the files of both, also when one
/// more file is refused in the same pass, and also with the `local` folder there.
#[test]
fn a_narrowed_policy_takes_the_containers_of_two_products_and_their_files_go_on() {
    for web in [".w = 1", "INVALID"] {
        let mut host = Host::new();
        host.policy = containers_policy();
        let mut in_effect = hsm_linux_probe_logs::configure::InEffect::default();
        let shop = containers_and_web(Some(SHOP), "v1", ".w = 1", &BOTH);
        let status = host.step_with(
            &mut in_effect,
            &containers_and_web(None, "v1", ".w = 1", &BOTH),
            Some(&shop),
        );
        assert!(status.configuration.unwrap().complete);
        assert_eq!(shipped(&host).len(), 4);

        host.policy = Policy::parse(r#"{"sinkHosts": ["logs.example.com"]}"#).unwrap();
        let own = containers_and_web(None, if web == "INVALID" { "v2" } else { "v1" }, web, &BOTH);
        host.step_with(&mut in_effect, &own, Some(&shop));
        let report = &in_effect.applied.as_ref().unwrap().2;
        assert!(host.world.borrow().active, "{web}: {report:#?}");
        assert_eq!(
            shipped(&host),
            [format!("{SHOP}-stamp-web"), "stamp-web".to_string()],
            "{web}: {report:#?}"
        );
        assert!(host.config("source-containers.json").is_none());
    }
}

/// A host the agent before this one left with Vector stopped and pipelines naming what is gone
/// runs again after the upgrade.
#[test]
fn a_set_left_broken_on_disk_is_mended() {
    let mut host = Host::new();
    host.policy = containers_policy();
    let own = containers_and_web(None, "v1", ".w = 1", &BOTH);
    let shop = containers_and_web(Some(SHOP), "v1", ".w = 1", &BOTH);
    let mut in_effect = hsm_linux_probe_logs::configure::InEffect::default();
    host.step_with(&mut in_effect, &own, Some(&shop));
    let config = host.applier.layout.config_dir();
    fs::remove_file(config.join("source-containers.json")).unwrap();
    fs::remove_file(config.join(format!("{SHOP}-source-containers.json"))).unwrap();
    host.world.borrow_mut().active = false;

    host.policy = Policy::parse(r#"{"sinkHosts": ["logs.example.com"]}"#).unwrap();
    let mut in_effect = hsm_linux_probe_logs::configure::InEffect::default();
    host.step_with(&mut in_effect, &own, Some(&shop));
    assert!(host.world.borrow().active);
    assert_eq!(shipped(&host).len(), 2);
}

/// Two products with logins of their own are removed in the pass in which the own product drops a
/// source: all of it goes, also when a file of the own product is refused in the same pass.
#[test]
fn two_products_go_while_the_own_one_drops_a_source() {
    for web in [".w = 2", "INVALID"] {
        let mut host = Host::new();
        host.policy = containers_policy();
        let own = containers_and_web(None, "v1", ".w = 1", &BOTH);
        let a = containers_and_web(Some("p0000000a"), "v1", ".w = 1", &["web"]);
        let b = containers_and_web(Some("p0000000b"), "v1", ".w = 1", &["web"]);
        let both = served(&[("p0000000a", Some(&[])), ("p0000000b", Some(&[]))]);
        assert!(host.apply_products(&own, &[&a, &b], &both).complete());

        let mut own = containers_and_web(None, "v2", web, &["web"]);
        own.files.remove(0);
        let report = host.apply_products(&own, &[], &served(&[]));
        assert!(
            !host
                .config_names()
                .iter()
                .any(|name| name.starts_with('p') && name != "pipeline.json"),
            "{web}: {report:#?}"
        );
        assert!(report.secrets.is_none_or(|secrets| secrets.is_ok()));
        assert!(host.config("source-containers.json").is_none());
        assert_eq!(shipped(&host), ["stamp-web"]);
    }
}

/// While a broken `local` file holds a product's new configuration, that configuration never ran:
/// refused by Vector later, it is the product held with why, and the others go on.
#[test]
fn a_configuration_the_local_folder_held_is_not_taken_for_one_that_ran() {
    let mut host = Host::new();
    host.policy = containers_policy();
    let dir = host.applier.layout.config_dir();
    let mut in_effect = hsm_linux_probe_logs::configure::InEffect::default();
    let own = containers_and_web(None, "v1", ".w = 1", &BOTH);
    let shop = containers_and_web(Some(SHOP), "v1", ".w = 1", &BOTH);
    host.step_with(&mut in_effect, &own, Some(&shop));
    let (state, _) = folder_state(&dir, BREAKS);
    host.world.borrow_mut().breaker = Some((dir, BREAKS, state));

    let broken = broken_local(&host);
    let shop = containers_and_web(Some(SHOP), "v2", ".w = \"BREAKS_VECTOR\"", &BOTH);
    host.step_with(&mut in_effect, &own, Some(&shop));

    fs::remove_file(broken).unwrap();
    let own = containers_and_web(None, "v2", ".w = 2", &BOTH);
    let status = host.step_with(&mut in_effect, &own, Some(&shop));
    assert!(host.config("source-web.json").unwrap().contains(".w = 2"));
    let configuration = status.configuration.unwrap();
    assert!(configuration.complete, "{configuration:#?}");
    let problem = status.additional[SHOP].problem.clone().unwrap();
    assert!(
        problem.contains("left out") && problem.ends_with("v1 stays in effect"),
        "{problem}"
    );
    assert!(host
        .config(&format!("{SHOP}-source-web.json"))
        .unwrap()
        .contains(".w = 1"));
}

/// New logins held by the `local` folder are no refusal of Vector's: the product is not left out
/// for the retry period, it is applied as soon as the folder is mended.
#[test]
fn new_logins_the_local_folder_held_are_applied_once_it_is_mended() {
    let mut host = Host::new();
    host.policy = containers_policy();
    let mut in_effect = hsm_linux_probe_logs::configure::InEffect::default();
    let own = containers_and_web(None, "v1", ".w = 1", &BOTH);
    let shop = containers_and_web(Some(SHOP), "v1", ".w = 1", &BOTH);
    host.step_with(&mut in_effect, &own, Some(&shop));
    let dir = host.applier.layout.config_dir();
    let (state, _) = folder_state(&dir, BREAKS);
    host.world.borrow_mut().breaker = Some((dir, BREAKS, state));
    let broken = broken_local(&host);
    let mut shop = containers_and_web(Some(SHOP), "v2", ".w = 2", &BOTH);
    let key = format!("{SHOP}.short_password");
    shop.secrets.0.insert(key, "pw-not-real-2".into());
    host.step_with(&mut in_effect, &own, Some(&shop));
    fs::remove_file(broken).unwrap();
    let status = host.step_with(&mut in_effect, &own, Some(&shop));
    assert_eq!(status.additional[SHOP].line(), "applied v2");
}

/// The first start after an agent whose `applied.json` holds no specs, with a handover missing or
/// unreadable: what each product has in effect stays and Vector keeps running with it; what the
/// policy no longer allows still goes.
#[test]
fn a_handover_missing_at_the_first_start_after_an_upgrade_leaves_what_is_in_effect() {
    for own_is_there in [true, false] {
        let mut host = Host::new();
        host.policy = containers_policy();
        let own = containers_and_web(None, "v1", ".w = 1", &BOTH);
        let shop = containers_and_web(Some(SHOP), "v1", ".w = 1", &BOTH);
        let mut in_effect = hsm_linux_probe_logs::configure::InEffect::default();
        host.step_with(&mut in_effect, &own, Some(&shop));
        let path = host.applier.layout.applied_file();
        let mut old = AppliedState::read(&path);
        old.specs.clear();
        fs::write(&path, serde_json::to_string(&old).unwrap()).unwrap();
        let files: BTreeMap<String, Option<String>> = host
            .config_names()
            .into_iter()
            .map(|name| (name.clone(), host.config(&name)))
            .collect();

        let mut in_effect = hsm_linux_probe_logs::configure::InEffect::default();
        let mut step = |host: &mut Host, products: bool| {
            let policy = host.policy.clone();
            let mut status = hsm_linux_probe_logs::status::Status::new(0, 0);
            let handover = hsm_linux_probe_logs::additional::Handover {
                products: vec![hsm_linux_probe_logs::additional::Product {
                    tag: SHOP.into(),
                    product: "Shop".into(),
                    configuration: shop.clone(),
                }],
                refused: vec![],
            };
            let inputs = hsm_linux_probe_logs::configure::Inputs {
                policy: Some(&policy),
                own: Ok((own_is_there || products).then(|| own.clone())),
                additional: if own_is_there && !products {
                    Err("not readable".into())
                } else {
                    Ok(Some(handover))
                },
                retry_period: Duration::from_secs(300),
                mono: std::time::Instant::now(),
            };
            in_effect.step(
                &mut host.applier,
                inputs,
                &|configuration| configuration.clone(),
                &mut status,
                &mut Vec::new(),
            );
            in_effect.applied.as_ref().unwrap().2.clone()
        };
        for _ in 0..2 {
            let report = step(&mut host, false);
            assert!(report.complete(), "{report:#?}");
            for (name, text) in &files {
                assert_eq!(host.config(name), *text, "{name}");
            }
        }
        // The policy narrows before the handover is back.
        host.policy = Policy::parse(r#"{"sinkHosts": ["logs.example.com"]}"#).unwrap();
        let report = step(&mut host, false);
        assert!(host.world.borrow().active, "{report:#?}");
        assert_eq!(shipped(&host).len(), 2, "{report:#?}");
        // Both are there: what is in effect is known again.
        host.policy = containers_policy();
        let report = step(&mut host, true);
        assert!(report.complete(), "{report:#?}");
        assert_eq!(shipped(&host).len(), 4);
        assert_eq!(AppliedState::read(&path).specs.len(), 6);
    }
}

/// A source left `app-api` to Shop, which is gone; its own handover was missing then and its spec is
/// not known. While the `local` folder holds the next apply it is not said to be in effect as sent:
/// nobody reads `app-api`.
#[test]
fn a_held_source_whose_spec_is_not_known_is_not_said_to_be_applied() {
    let mut host = Host::new();
    host.policy = containers_policy();
    let mut files = module_containers(".x = 1", &["app-api"]);
    files.remove(0);
    files[1].spec = pipeline(&["stamp-container-api"]);
    let own = configuration("v1", files);
    let shop = shop_containers("s1", shop_module("app-api"));
    host.step_with(&mut Default::default(), &own, Some(&shop));
    assert_eq!(left_out(&host), ["source-container-api.json"]);
    let path = host.applier.layout.applied_file();
    let mut old = AppliedState::read(&path);
    old.specs.clear();
    fs::write(&path, serde_json::to_string(&old).unwrap()).unwrap();

    let mut in_effect = hsm_linux_probe_logs::configure::InEffect::default();
    let shop = tagged_product(SHOP, "s2", &[("web", ".w = 1")], Some(&[]));
    let policy = host.policy.clone();
    let inputs = hsm_linux_probe_logs::configure::Inputs {
        policy: Some(&policy),
        own: Ok(None),
        additional: Ok(Some(hsm_linux_probe_logs::additional::Handover {
            products: vec![hsm_linux_probe_logs::additional::Product {
                tag: SHOP.into(),
                product: "Shop".into(),
                configuration: shop.clone(),
            }],
            refused: vec![],
        })),
        retry_period: Duration::from_secs(300),
        mono: std::time::Instant::now(),
    };
    in_effect.step(
        &mut host.applier,
        inputs,
        &|configuration| configuration.clone(),
        &mut hsm_linux_probe_logs::status::Status::new(0, 0),
        &mut Vec::new(),
    );
    assert_eq!(left_out(&host), ["source-container-api.json"]);

    let broken = broken_local(&host);
    host.step_with(&mut in_effect, &own, Some(&shop));
    let outcome = in_effect.applied.as_ref().unwrap().2.files["source-container-api.json"].clone();
    assert!(
        matches!(outcome, FileOutcome::Refused { .. }),
        "{outcome:?}"
    );
    fs::remove_file(broken).unwrap();
    host.step_with(&mut in_effect, &own, Some(&shop));
    assert_eq!(left_out(&host), [""; 0]);
    assert!(in_effect.applied.as_ref().unwrap().2.complete());
}

/// A file of the own product is refused in the pass that changes its logins: its last good version
/// stays with the login it names, and another product's change is applied.
#[test]
fn a_refused_file_keeps_its_login_and_the_other_products_go_on() {
    let mut host = Host::new();
    host.policy = containers_policy();
    let own = containers_and_web(None, "v1", ".w = 1", &BOTH);
    let shop = containers_and_web(Some(SHOP), "v1", ".w = 1", &BOTH);
    let products = served(&[(SHOP, Some(&[]))]);
    assert!(host.apply_products(&own, &[&shop], &products).complete());

    let mut own = containers_and_web(None, "v2", ".w = 1", &BOTH);
    let pipeline = &mut own.files[2].spec;
    pipeline["transforms"]["mask"]["source"] = json!("INVALID");
    pipeline["sinks"]["store"]["auth"]["user"] = json!("SECRET[store.short_user_2]");
    let user = own.secrets.0.remove("short_user").unwrap();
    own.secrets.0.insert("short_user_2".into(), user);
    let shop = containers_and_web(Some(SHOP), "v2", ".w = 2", &BOTH);
    let report = host.apply_products(&own, &[&shop], &products);
    assert!(report.part(Some(SHOP)).complete(), "{report:#?}");
    assert!(
        matches!(&report.files["pipeline.json"],
                 FileOutcome::Refused { kept: Some(kept), .. } if kept == "v1"),
        "{report:#?}"
    );
    let logins = fs::read_to_string(host.applier.layout.secrets_file()).unwrap();
    assert!(logins.contains("\"short_user\""), "what stays names it");
    assert_eq!(shipped(&host).len(), 4);
}

/// Nothing runs yet and Vector exits with the first product's configuration: its files do not stay
/// behind as if they had run, so they are not kept when its next version is refused, and another
/// product runs.
#[test]
fn a_configuration_vector_exits_with_at_its_first_start_leaves_nothing_behind() {
    let mut world = ProductsHelper::new();
    world.break_on(BREAKS);
    world.hand_over_own(&configuration("v1", vec![]));
    let a = tagged_product("p0000000a", "a1", &[("x", ".x = \"BREAKS_VECTOR\"")], None);
    world.hand_over(&[("Billing", &a)]);
    world.pass();
    assert_eq!(world.in_effect(), ["00-base.json"]);
    assert!(!world.world.borrow().active);

    let mut a = tagged_product("p0000000a", "a2", &[("x", "INVALID")], None);
    a.files[0].version = "r2".into();
    let b = tagged_product("p0000000b", "b1", &[("y", ".y = 1")], None);
    world.hand_over(&[("Billing", &a), ("Gateway", &b)]);
    let status = world.pass();
    assert_eq!(status.additional["p0000000b"].line(), "applied b1");
    assert!(world.world.borrow().runs());
    assert_eq!(
        world.in_effect(),
        ["00-base.json", "p0000000b-source-y.json"]
    );
}

/// Product `p0000000a` with the file source `x` and a container the policy does not allow: a file of
/// it is refused for good.
fn with_a_refused_container(version: &str, x: &str, vrl: &str) -> HostConfiguration {
    let mut product = tagged_product("p0000000a", version, &[("x", vrl)], None);
    product.files[0].version = x.into();
    product.files.push(file(
        "p0000000a-source-ctr.json",
        "r1",
        json!({"sources": {"p0000000a-src-ctr": {"type": "docker_logs", "includeContainers": ["db-"]}},
               "transforms": {"p0000000a-stamp-ctr": {
                   "type": "remap", "inputs": ["p0000000a-src-ctr"], "source": ".x = 1"}}}),
    ));
    product
}

impl ProductsHelper {
    /// The file source `x` of [`with_a_refused_container`] in effect: its text, and what changes when
    /// it is written again.
    fn healthy(&self) -> Option<(String, (u64, i64, i64))> {
        let dir = self.helper.applier.layout.config_dir();
        let path = dir.join("p0000000a-source-x.json");
        let text = fs::read_to_string(&path).ok()?;
        let of = fs::metadata(&path).unwrap();
        Some((text, (of.ino(), of.mtime(), of.mtime_nsec())))
    }
}

/// A file refused for good does not cost the product its last good files when Vector does not run
/// with its next configuration.
#[test]
fn a_product_with_a_file_refused_for_good_keeps_the_others_when_its_next_one_is_refused() {
    let mut world = ProductsHelper::new();
    world.break_on(BREAKS);
    world.hand_over_own(&own_without_sink("v1"));
    world.hand_over(&[("Billing", &with_a_refused_container("a1", "r1", ".x = 1"))]);
    world.pass();
    let (before, _) = world.healthy().expect("x is in effect");

    let broken = with_a_refused_container("a2", "r2", ".x = \"BREAKS_VECTOR\"");
    world.hand_over(&[("Billing", &broken)]);
    for _ in 0..2 {
        let status = world.pass();
        let now = world.healthy().map(|(text, _)| text);
        assert_eq!(now.as_ref(), Some(&before), "{status:#?}");
        let line = status.additional["p0000000a"].line();
        assert!(line.ends_with("; its files in effect stay"), "{line}");
    }
}

/// Nor are its files removed and written again at every retry of another product Vector does not
/// run with.
#[test]
fn a_product_with_a_file_refused_for_good_is_left_alone_when_another_one_is_tried() {
    let mut world = ProductsHelper::new();
    world.break_on(BREAKS);
    world.hand_over_own(&own_without_sink("v1"));
    let a = with_a_refused_container("a1", "r1", ".x = 1");
    world.hand_over(&[("Billing", &a)]);
    world.pass();
    let before = world.healthy().expect("x is in effect");

    let b = tagged_product("p0000000b", "b1", &[("y", ".y = \"BREAKS_VECTOR\"")], None);
    world.hand_over(&[("Billing", &a), ("Gateway", &b)]);
    let start = std::time::Instant::now();
    for hours in 0..3 {
        let status = world.pass_at(start + Duration::from_secs(hours * 3601));
        assert!(!status.additional["p0000000b"].complete);
        assert_eq!(world.healthy().as_ref(), Some(&before), "{status:#?}");
    }
}

/// What was in effect at a start with an unreadable handover is not what a product goes back to
/// once another version ran.
#[test]
fn a_product_goes_back_to_what_ran_last_not_to_what_the_agent_found_at_its_start() {
    let mut world = ProductsHelper::new();
    world.break_on(BREAKS);
    world.hand_over_own(&own_without_sink("v1"));
    world.hand_over(&[("Billing", &with_a_refused_container("a1", "r1", ".x = 1"))]);
    world.pass();
    world.restart();
    let path = world.dir.join(hsm_linux_probe_logs::additional::FILE_NAME);
    fs::write(&path, "not a handover").unwrap();
    let found = world.pass().additional["p0000000a"].line();

    world.hand_over(&[("Billing", &with_a_refused_container("a2", "r2", ".x = 2"))]);
    world.pass();
    let (second, _) = world.healthy().expect("x is in effect");
    assert!(second.contains(".x = 2"), "{second}");
    let broken = with_a_refused_container("a3", "r3", ".x = \"BREAKS_VECTOR\"");
    world.hand_over(&[("Billing", &broken)]);
    let status = world.pass();
    assert_eq!(
        world.healthy().map(|(text, _)| text),
        Some(second),
        "{status:#?}"
    );
    assert_eq!(found, "applied ?", "its version is not known");
}

/// A small deterministic generator (xorshift).
struct Random(u64);

impl Random {
    fn below(&mut self, n: usize) -> usize {
        self.0 ^= self.0 << 13;
        self.0 ^= self.0 >> 7;
        self.0 ^= self.0 << 17;
        (self.0 >> 11) as usize % n
    }

    fn chance(&mut self, percent: usize) -> bool {
        self.below(100) < percent
    }

    fn of<'a>(&mut self, items: &[&'a str]) -> &'a str {
        items[self.below(items.len())]
    }
}

const PREFIXES: [&str; 6] = ["app-", "app-a", "app-api", "app-w", "app-web", "app-job"];
const EXACT: [&str; 5] = ["app-api", "app-api-2", "app-web", "app-web-1", "app-job"];
/// The containers of the host: a name, and whether its image is `blue`.
const ALL: [&str; 6] = [
    "app-api",
    "app-api-2",
    "app-web",
    "app-web-1",
    "app-job",
    "app-",
];
/// What the stamp of a source drops that excludes the blue image.
const DROPS_BLUE: &str = "if includes([\"blue\"], string(.image) ?? \"\") { abort }";

/// The step a file in effect was sent at: every stamp and mask of [`random_product`] names it.
fn version_of_text(text: &str) -> String {
    let at = text.find(".v = ").expect("a stamp or a mask") + 5;
    let digits = text[at..].chars().take_while(char::is_ascii_digit);
    format!("r{}", digits.collect::<String>())
}

/// A random configuration of one product as a server composes it: a convention, an administrator's
/// source and modules, a file source, and a pipeline with or without a sink and logins whose keys
/// come and go; some refused by the policy or by Vector, some breaking the reload.
fn random_product(random: &mut Random, tag: Option<&str>, version: usize) -> HostConfiguration {
    let named = |name: String| tag.map_or(name.clone(), |tag| format!("{tag}-{name}"));
    let mut sources: Vec<(String, Value, String)> = Vec::new();
    let mut listed: Vec<(String, String, bool)> = Vec::new();
    for module in 0..random.below(3) {
        let key = format!("container-{module}");
        let mut names: BTreeMap<String, bool> = BTreeMap::new();
        for _ in 0..1 + random.below(2) {
            let prefix = random.chance(40);
            let name = random.of(if prefix { &PREFIXES } else { &EXACT });
            names.insert(name.to_string(), prefix);
        }
        let containers: Vec<Value> = names
            .iter()
            .map(|(name, prefix)| {
                let day = 1 + random.below(4);
                json!({"name": name, "prefix": prefix,
                       "enteredAt": format!("2026-12-0{day}T10:00:00.0000000Z")})
            })
            .collect();
        for (name, prefix) in &names {
            listed.push((named(format!("src-{key}")), name.clone(), *prefix));
        }
        let mut source = json!({
            "type": "docker_logs",
            "includeContainers": names.keys().collect::<Vec<_>>(),
            "module": {"product": format!("{:08x}-0000-4000-8000-000000000000", random.below(3)),
                       "containers": containers}
        });
        if random.chance(5) {
            // A container held: its id.
            source["excludeContainers"] = json!(["5d20c97e41ab84f6"]);
        }
        sources.push((key, source, ".x = 1".into()));
    }
    for (key, percent) in [("containers", 70), ("admin", 40)] {
        if !random.chance(percent) {
            continue;
        }
        let include = random.of(&PREFIXES);
        let mut source = json!({"type": "docker_logs", "includeContainers": [include]});
        let mut vrl = ".x = 1";
        match random.below(12) {
            0 => source["includeImages"] = json!(["blue"]),
            1 => source["excludeContainers"] = json!([random.of(&PREFIXES)]),
            2 => vrl = DROPS_BLUE,
            _ => {}
        }
        let mut leave: BTreeMap<&String, Vec<Value>> = BTreeMap::new();
        for (module, name, prefix) in &listed {
            let meets =
                name.starts_with(include) || (*prefix && include.starts_with(name.as_str()));
            if meets || random.chance(3) {
                let name = if random.chance(3) {
                    random.of(&EXACT)
                } else {
                    name
                };
                let entry = json!({"name": name, "prefix": prefix});
                leave.entry(module).or_default().push(entry);
            }
        }
        if !leave.is_empty() {
            source["leaveOut"] = leave
                .iter()
                .map(|(module, names)| json!({"source": module, "containers": names}))
                .collect();
        }
        sources.push((key.into(), source, vrl.into()));
    }
    if random.chance(50) {
        let source = json!({"type": "file", "maxLineBytes": 4096, "retentionSecs": 86400,
                            "include": [format!("/var/log/hsm/{}/*.log", named("web".into()))]});
        sources.push(("web".into(), source, ".x = 1".into()));
    }
    let mut files = Vec::new();
    let mut secrets: BTreeMap<String, String> = BTreeMap::new();
    for (key, mut source, mut vrl) in sources.clone() {
        match random.below(30) {
            0 => vrl = "INVALID".into(),
            1 => vrl = "BREAKS_VECTOR".into(),
            2 => {
                source["includeContainers"] = json!(["web-api"]);
                source.as_object_mut().unwrap().remove("module");
            }
            _ => {}
        }
        let vrl = format!("{vrl}\n.v = {version}");
        let (id, stamp) = (named(format!("src-{key}")), named(format!("stamp-{key}")));
        files.push(file(
            &format!("{}.json", named(format!("source-{key}"))),
            &format!("r{version}"),
            json!({"sources": {&id: source},
                   "transforms": {stamp: {"type": "remap", "inputs": [&id], "source": vrl}}}),
        ));
    }
    if !files.is_empty() {
        let stamps: Vec<String> = sources
            .iter()
            .map(|(key, _, _)| named(format!("stamp-{key}")))
            .collect();
        let vrl = if random.chance(8) { "INVALID" } else { "." };
        let mask = named("mask".into());
        let mut spec = json!({"transforms": {&mask: {
            "type": "remap", "inputs": stamps, "source": format!("{vrl}\n.v = {version}")}}});
        if random.chance(60) {
            let key = |name: &str| tag.map_or(name.into(), |tag| format!("{tag}.{name}"));
            let keys = [
                key(random.of(&["user", "writer", "writer2"])),
                key("password"),
            ];
            let [user, password] = keys.clone().map(|key| format!("SECRET[store.{key}]"));
            spec["sinks"] = json!({named("store".into()): {
                "type": "http", "inputs": [mask],
                "uri": "https://logs.example.com/insert/jsonline",
                "auth": {"strategy": "basic", "user": user, "password": password}}});
            let values = ["one", "two"].map(|value| format!("{value}-not-real"));
            secrets.extend(
                keys.into_iter()
                    .map(|key| (key, values[random.below(2)].clone())),
            );
        }
        files.push(file(
            &format!("{}.json", named("pipeline".into())),
            &format!("r{version}"),
            spec,
        ));
    }
    let mut product = configuration(&format!("v{version}"), files);
    product.secrets = Secrets(secrets);
    product
}

/// A container source in effect: its id, the spec it was sent with, what Vector was given of it,
/// and whether the pipeline of its product reads it.
struct InEffectSource {
    id: String,
    sent: Value,
    drops: String,
    stamp: String,
    shipped: bool,
}

impl InEffectSource {
    /// What it was sent to read of the container `name`.
    fn wants(&self, name: &str, blue: bool) -> bool {
        let strings = |field: &str| -> Vec<String> {
            let list = self.sent[field].as_array().cloned().unwrap_or_default();
            list.iter()
                .map(|v| v.as_str().unwrap().to_string())
                .collect()
        };
        let listed = match self.sent["module"]["containers"].as_array() {
            Some(containers) => containers.iter().any(|c| {
                let entry = c["name"].as_str().unwrap();
                name == entry || (c["prefix"] == true && name.starts_with(entry))
            }),
            None => strings("includeContainers")
                .iter()
                .any(|x| name.starts_with(x)),
        };
        listed
            && !strings("excludeContainers")
                .iter()
                .any(|x| name.starts_with(x))
            && (blue || strings("includeImages").is_empty())
            && !(blue && self.stamp.contains(DROPS_BLUE))
    }

    /// What Vector reads of it.
    fn reads(&self, name: &str, blue: bool) -> bool {
        let mut tests = self
            .drops
            .trim_start_matches("if ")
            .trim_end_matches(" { abort }")
            .split(" || ");
        let dropped = tests.any(|test| {
            let of = |start: &str, end: &str| test.strip_prefix(start)?.strip_suffix(end);
            of("hsm_c == \"", "\"").is_some_and(|x| x == name)
                || of("starts_with(hsm_c, \"", "\")").is_some_and(|x| name.starts_with(x))
        });
        self.wants(name, blue) && !dropped
    }
}

/// The container sources of Vector's folder, with the spec each file was sent with.
fn sources_in_effect(host: &Host, sent: &BTreeMap<(String, String), Value>) -> Vec<InEffectSource> {
    let files: BTreeMap<String, Value> = host
        .config_names()
        .into_iter()
        .filter(|name| name != "00-base.json")
        .map(|name| {
            (
                name.clone(),
                serde_json::from_str(&host.config(&name).unwrap()).unwrap(),
            )
        })
        .collect();
    let shipped: Vec<String> = files
        .iter()
        .filter(|(name, _)| name.ends_with("pipeline.json"))
        .flat_map(|(_, file)| file["transforms"].as_object().unwrap().values())
        .flat_map(|mask| mask["inputs"].as_array().unwrap())
        .map(|input| input.as_str().unwrap().to_string())
        .collect();
    let mut found = Vec::new();
    for (name, file) in files
        .iter()
        .filter(|(name, _)| !name.ends_with("pipeline.json"))
    {
        let spec = &sent[&(name.clone(), version_of_text(&file.to_string()))];
        for (id, source) in file["sources"].as_object().unwrap() {
            assert_eq!(source["type"], "file");
            let id = hsm_linux_probe_logs::topology::configured_source(id).to_string();
            let (stamp, remap) = file["transforms"]
                .as_object()
                .unwrap()
                .iter()
                .find(|(name, _)| name.contains("stamp"))
                .unwrap();
            found.push(InEffectSource {
                sent: spec["sources"][&id].clone(),
                drops: drops(&file.to_string()),
                id,
                stamp: remap["source"].as_str().unwrap().to_string(),
                shipped: shipped.contains(stamp),
            });
        }
    }
    found
}

/// The rule itself, over the real apply: three products changing at random on one host, with files
/// and pipelines refused by the policy and by Vector, reloads that fail, a broken `local` folder,
/// a narrowed policy, products added and removed, logins whose keys come and go, restarts of the
/// helper, some after a crash between the set and `applied.json`, some the first after an agent
/// that kept no specs, with a handover missing. After every step, of the files Vector has:
///
/// * a container a source that says `ok` was sent to read and ships is read and shipped by one;
/// * every source that reads a container another one reads too says `read twice`;
/// * a source that says `ok` has its file and its product's pipeline in effect as sent last;
/// * Vector runs while one product has a source the policy allows and Vector takes, and a product
///   without a fault of its own is in effect whatever is wrong with another;
/// * a product whose handover is missing keeps its files, and a source in effect that is still sent
///   and allowed stays (as it was or as sent now), whatever is refused beside it.
#[test]
fn no_container_goes_unread_every_double_read_is_said_and_every_ok_is_true() {
    const STEPS: usize = 25;
    let hosts = std::env::var("PROP").map_or(10_000, |n| n.parse().unwrap()) / STEPS;
    let threads = std::thread::available_parallelism().map_or(4, usize::from);
    let counts = std::thread::scope(|scope| {
        let workers: Vec<_> = (0..threads)
            .map(|worker| {
                scope.spawn(move || {
                    let mut counts = [0; 6];
                    for host in (worker..hosts).step_by(threads) {
                        random_host(host, STEPS, &mut counts);
                    }
                    counts
                })
            })
            .collect();
        let mut counts = [0; 6];
        for worker in workers {
            let of_worker = worker.join().expect("see the failed step above");
            counts
                .iter_mut()
                .zip(of_worker)
                .for_each(|(sum, count)| *sum += count);
        }
        counts
    });
    // The steps did what they are here for: containers read once that several sources name, read
    // twice, files kept, sources not ok and ok, a handover missing.
    eprintln!("{counts:?}");
    assert!(counts.iter().all(|count| *count > 400), "{counts:?}");
}

/// One host through `steps` random changes; what it saw is added to `counts`.
fn random_host(seed: usize, steps: usize, counts: &mut [usize; 6]) {
    use hsm_linux_probe_logs::report::{mark, source_states};
    use hsm_linux_probe_logs::status::SourceState;

    let tags = [None, Some("p0000000a"), Some("p0000000b")];
    let mut random = Random(0x9E37_79B9_7F4A_7C15 ^ ((seed as u64 + 1) << 20));
    let [shared, twice, kept, failed, ok, missing] = counts;
    {
        // In memory where there is such a folder: every apply waits for the disk several times.
        let memory = Path::new("/dev/shm");
        let temp = std::env::temp_dir();
        let base = if memory.is_dir() { memory } else { &temp };
        let mut host = Host::in_dir(scratch_dir_in(base), None);
        host.policy = containers_policy();
        let dir = host.applier.layout.config_dir();
        host.world.borrow_mut().breaker = Some((dir, BREAKS, 0));
        host.applier.timeouts = Timeouts {
            reload: Duration::from_millis(30),
            start: Duration::from_millis(30),
            poll: Duration::from_millis(1),
        };
        let local = host.applier.layout.local_dir().join("x.json");
        let mut in_effect = hsm_linux_probe_logs::configure::InEffect::default();
        let mut products: Vec<Option<HostConfiguration>> = vec![None; 3];
        let mut sent: BTreeMap<(String, String), Value> = BTreeMap::new();
        // The products that have a file the policy never allows.
        let refused_for_good = [(); 3].map(|()| random.chance(25));
        // The products the helper saw run since it started, or since they came back.
        let mut seen = [false; 3];
        for step in 1..=steps {
            for (index, tag) in tags.iter().enumerate() {
                if products[index].is_none() || random.chance(35) {
                    let mut product = random_product(&mut random, *tag, step);
                    if refused_for_good[index] {
                        let named = |name: &str| tag.map_or(name.into(), |t| format!("{t}-{name}"));
                        let refused = file(
                            &format!("{}.json", named("refused")),
                            "r1",
                            json!({"sources": {named("src-refused"): {
                                "type": "docker_logs", "includeContainers": ["db-"]}}}),
                        );
                        product.files.insert(0, refused);
                    }
                    for file in &product.files {
                        sent.insert((file.name.clone(), file.version.clone()), file.spec.clone());
                    }
                    products[index] = Some(product);
                }
                if index > 0 && random.chance(15) {
                    products[index] = None;
                }
            }
            let applied_file = host.applier.layout.applied_file();
            let before: Vec<String> = host.config_names_or_none();
            let versions: BTreeMap<String, String> = before
                .iter()
                .filter(|name| name.contains("source"))
                .map(|name| (name.clone(), version_of_text(&host.config(name).unwrap())))
                .collect();
            let restarted = random.chance(10);
            if restarted {
                in_effect = Default::default();
                seen = [false; 3];
                if random.chance(50) && applied_file.exists() {
                    let mut old = AppliedState::read(&applied_file);
                    old.specs.clear();
                    fs::write(&applied_file, serde_json::to_string(&old).unwrap()).unwrap();
                }
            }
            // The product whose handover is missing (the own one) or not readable (the others').
            let own_missing = restarted && random.chance(30);
            let others_missing = restarted && !own_missing && random.chance(40);
            let is_missing = |tag: Option<&str>| match tag {
                None => own_missing,
                Some(_) => others_missing,
            };
            let narrowed = random.below(50);
            host.policy = match narrowed {
                0 => Policy::parse(r#"{"containers": ["app-a"]}"#).unwrap(),
                1 => Policy::parse(r#"{"sinkHosts": ["logs.example.com"]}"#).unwrap(),
                2 => {
                    let text = r#"{"sinkHosts": ["logs.example.com"], "containers": ["app-a"]}"#;
                    Policy::parse(text).unwrap()
                }
                _ => containers_policy(),
            };
            let _ = fs::remove_file(&local);
            let held = random.chance(4) && local.parent().unwrap().exists();
            if held {
                fs::write(&local, "\"INVALID\"").unwrap();
            }
            let handover = hsm_linux_probe_logs::additional::Handover {
                products: (1..3)
                    .filter_map(|index| {
                        Some(hsm_linux_probe_logs::additional::Product {
                            tag: tags[index]?.into(),
                            product: format!("Product {index}"),
                            configuration: products[index].clone()?,
                        })
                    })
                    .collect(),
                refused: vec![],
            };
            let policy = host.policy.clone();
            let mut status = hsm_linux_probe_logs::status::Status::new(0, 0);
            let inputs = hsm_linux_probe_logs::configure::Inputs {
                policy: Some(&policy),
                own: Ok(products[0].clone().filter(|_| !own_missing)),
                additional: if others_missing {
                    Err("not readable".into())
                } else {
                    Ok(Some(handover))
                },
                retry_period: Duration::from_secs(300),
                mono: std::time::Instant::now(),
            };
            let for_host = |c: &HostConfiguration| c.clone();
            let state_before = fs::read(&applied_file).ok();
            in_effect.step(
                &mut host.applier,
                inputs,
                &for_host,
                &mut status,
                &mut Vec::new(),
            );

            let running = host.world.borrow().runs();
            let Some((_, _, report, _)) = &in_effect.applied else {
                continue; // No handover at all and nothing in effect.
            };
            status.sources =
                source_states(Some(report), running, &[], &[], &Default::default(), None);
            mark(&mut status, in_effect.claims.clone(), vec![]);
            let is_ok = |id: &str| {
                let state = status.sources.get(id).and_then(|state| state.state);
                state == Some(SourceState::Ok)
            };
            let sources = sources_in_effect(&host, &sent);
            let context = || {
                let files: Vec<String> = host
                    .config_names()
                    .iter()
                    .map(|name| format!("{name}: {}", host.config(name).unwrap()))
                    .collect();
                format!(
                    "host {seed}, step {step}: {report:#?}\n{}",
                    files.join("\n")
                )
            };
            let said: BTreeSet<&str> = in_effect
                .claims
                .read_twice
                .iter()
                .map(|entry| entry.source.as_str())
                .collect();
            for name in ALL.into_iter().filter(|_| running) {
                for blue in [false, true] {
                    let readers: Vec<&InEffectSource> =
                        sources.iter().filter(|s| s.reads(name, blue)).collect();
                    let wanted = sources
                        .iter()
                        .filter(|s| s.shipped && s.wants(name, blue) && is_ok(&s.id))
                        .count();
                    assert!(
                        wanted == 0 || readers.iter().any(|reader| reader.shipped),
                        "{name} (blue: {blue}) is read by nobody, {}",
                        context()
                    );
                    *shared += usize::from(wanted > 1 && readers.len() == 1);
                    if readers.len() > 1 {
                        *twice += 1;
                        for reader in &readers {
                            assert!(
                                said.contains(reader.id.as_str()),
                                "{name}: {} does not say it, {}",
                                reader.id,
                                context()
                            );
                        }
                    }
                }
            }
            let in_effect_as = |name: &str| host.config(name).map(|text| version_of_text(&text));
            for ((tag, product), seen) in tags.iter().zip(&products).zip(seen) {
                let ours = |name: &&String| {
                    hsm_linux_probe_logs::additional::tag_of_name(name) == *tag
                        && *name != "00-base.json"
                };
                if is_missing(*tag) {
                    *missing += 1;
                    for name in before.iter().filter(ours) {
                        assert!(
                            narrowed < 3 || host.config(name).is_some(),
                            "{name} is gone, {}",
                            context()
                        );
                    }
                    continue;
                }
                let Some(product) = product else { continue };
                let valid = |file: &ConfigFile| {
                    let text = schema::render(&file.spec, &policy);
                    text.is_ok_and(|text| !text.contains("INVALID"))
                };
                let mut sources = product.files.iter().filter(|f| f.name.contains("source"));
                let breaks = |product: &HostConfiguration| {
                    product
                        .files
                        .iter()
                        .any(|f| f.spec.to_string().contains(BREAKS))
                };
                // (Before the helper saw a product run it has nothing to go back to: it is left out
                // while another one, or itself, is found to break Vector.)
                for file in product.files.iter().filter(|_| seen) {
                    let Some(version) = versions.get(&file.name) else {
                        continue;
                    };
                    let was = &sent[&(file.name.clone(), version.clone())];
                    assert!(
                        schema::render(was, &policy).is_err() || host.config(&file.name).is_some(),
                        "{} was healthy and is gone, {}",
                        file.name,
                        context()
                    );
                }
                // (Not when the own configuration is one Vector exits with: nothing holds the own
                // product.)
                let own_breaks = products[0].as_ref().is_some_and(breaks);
                assert!(
                    running || held || own_breaks || breaks(product) || !sources.any(valid),
                    "Vector is stopped, {}",
                    context()
                );
                if !held
                    && !products.iter().flatten().any(breaks)
                    && product.files.iter().all(valid)
                {
                    for file in &product.files {
                        assert_eq!(
                            in_effect_as(&file.name),
                            Some(file.version.clone()),
                            "{} is kept out, {}",
                            file.name,
                            context()
                        );
                    }
                }
            }
            let own_breaks = products[0]
                .iter()
                .flat_map(|own| &own.files)
                .any(|file| file.spec.to_string().contains(BREAKS));
            for (seen, product) in seen.iter_mut().zip(&products) {
                *seen = product.is_some() && (*seen || !held && !own_breaks);
            }
            for (id, state) in &status.sources {
                if state.state != Some(SourceState::Ok) {
                    *failed += 1;
                    continue;
                }
                *ok += 1;
                let tag = tags
                    .iter()
                    .position(|tag| tag.is_some_and(|tag| id.starts_with(tag)));
                if is_missing(tag.and_then(|tag| tags[tag])) {
                    continue; // As it was before the restart.
                }
                let product = products[tag.unwrap_or(0)].as_ref().unwrap();
                let source = product
                    .files
                    .iter()
                    .find(|f| f.spec["sources"].get(id).is_some());
                for file in [source, product.files.last()] {
                    let file = file.unwrap_or_else(|| panic!("{id} is not sent, {}", context()));
                    // After a rollback the version before it is in effect: ok when Vector is
                    // given the same of both.
                    let text = |spec: &Value| schema::render(spec, &policy).unwrap();
                    let same = in_effect_as(&file.name).is_some_and(|version| {
                        let before = &sent[&(file.name.clone(), version.clone())];
                        version == file.version || text(before) == text(&file.spec)
                    });
                    assert!(running && same, "{id} is not ok, {}", context());
                }
            }
            *kept += report
                .files
                .values()
                .filter(|outcome| matches!(outcome, FileOutcome::Refused { kept: Some(_), .. }))
                .count();
            if random.chance(4) {
                // It stopped before it wrote what is in effect.
                match state_before {
                    Some(bytes) => fs::write(&applied_file, bytes).unwrap(),
                    // (Nor is it there when the `local` folder held the first apply.)
                    None => drop(fs::remove_file(&applied_file)),
                }
                in_effect = Default::default();
                seen = [false; 3];
            }
        }
    }
}
