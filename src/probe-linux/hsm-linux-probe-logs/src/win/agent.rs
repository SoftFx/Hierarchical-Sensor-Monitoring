//! One pass of the Windows agent's product logs (#2040, part W2): the Linux helper's pass
//! (`crate::helper`) with the Windows layer under it. The agent's worker thread calls it (through
//! `hsm_logs_pass`) after it wrote the host configuration it fetched into its handover folder, and
//! every 30 s besides:
//!
//! 0. the host's policy ([`crate::win::policy_file`]); without a good one nothing is applied and
//!    nothing deleted;
//! 1. the host configuration, with the other products' configurations beside it (#2118 part 6c-2,
//!    `additional-configurations.json` beside the own handover), applied by the portable `Applier`
//!    through the step the Linux helper runs too ([`crate::configure`]) when it changed (or, not
//!    fully applied, every retry period);
//! 2. the survey of the files the sources in effect follow, and their lag;
//! 3. the deletion rule when due ([`crate::win::deletion`]);
//! 4. Vector's state and counters;
//! 5. each source's state.
//!
//! The result is the same status the Linux helper writes, and the same readings come of it.

use std::fs::OpenOptions;
use std::io::Read;
use std::os::windows::fs::OpenOptionsExt;
use std::path::{Path, PathBuf};
use std::time::{Duration, Instant, SystemTime};

use serde::Deserialize;
use windows_sys::Win32::Storage::FileSystem::FILE_FLAG_OPEN_REPARSE_POINT;
use windows_sys::Win32::System::SystemInformation::GetTickCount64;

use crate::additional::{self, Handover};
use crate::apply::{policies_for, Applier, StateFs, Timeouts};
use crate::configure::{InEffect, Inputs};
use crate::files::Survey;
use crate::host_config::{this_host_names, HostConfiguration, SourcePolicy, BASE_FILE, MAX_BYTES};
use crate::metrics::MetricsSource;
use crate::platform::{PathFlavor, Platform};
use crate::policy::Policy;
use crate::report::{
    mark, pass_problems, source_states, Counter, DeletionTotals, LagTracker, NotReadJudge,
    ReadErrorTracker,
};
use crate::rule::PassReport;
use crate::service::VectorService;
use crate::status::{Status, VectorStatus};
use crate::topology::FileSource;
use crate::win::deletion::WinDeleter;
use crate::win::handles::Facts;
use crate::win::metrics::FileMetrics;
use crate::win::policy_file::read_policy;
use crate::win::service::{HostCallbacks, ScmService};
use crate::win::validate::WinValidate;
use crate::win::writes::WinState;

/// Where everything is, as the agent passes it to `hsm_logs_open` (JSON, camelCase).
#[derive(Clone, Debug, Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
pub struct Layout {
    /// `%ProgramData%` (`C:\ProgramData`): the conventional root and the policy file are below.
    pub program_data: String,
    /// `%ProgramData%\HSM\vector`: `config\`, `data\`, `staging\`, `shared\`, `metrics\`.
    pub state_dir: PathBuf,
    /// `<agent dir>\vector\bin\vector.exe`.
    pub vector_bin: PathBuf,
    /// Another policy file than `%ProgramData%\HSM\logs-policy.json` (tests).
    #[serde(default)]
    pub policy_file: Option<PathBuf>,
    #[serde(default = "default_period")]
    pub deletion_period_secs: u64,
    #[serde(default = "default_period")]
    pub retry_period_secs: u64,
    #[serde(default = "default_validate_timeout")]
    pub validate_timeout_secs: u64,
}

fn default_period() -> u64 {
    300
}

fn default_validate_timeout() -> u64 {
    WinValidate::DEFAULT_TIMEOUT.as_secs()
}

/// The product logs of one Windows agent, between passes.
pub struct WindowsAgent<V = WinValidate, S = ScmService, M = FileMetrics> {
    pub applier: Applier<V, S, M, WinState>,
    pub deleter: WinDeleter,
    pub platform: Platform,
    pub policy_file: PathBuf,
    pub deletion_period: Duration,
    pub retry_period: Duration,
    lag: LagTracker,
    errors: Counter,
    discarded: Counter,
    deleted: DeletionTotals,
    /// The configuration in effect (the own one with the other products' beside it) and what is
    /// known of each product (#2118 part 6c-2).
    pub in_effect: InEffect,
    deletion: Option<(PassReport, Instant)>,
    /// The sources' read errors since the last pass (#2101).
    read_errors: ReadErrorTracker,
    /// Which sources Vector does not read, kept for the agent's posting period (#2101).
    not_read: NotReadJudge,
    /// The names this host goes by for a source marked with a `host` (#2118, part 4): `None`
    /// reads them every pass ([`this_host_names`]); the tests set them.
    pub host_names: Option<Vec<String>>,
}

/// Milliseconds since the system started, in ns (`GetTickCount64`): the status's `monoNs`, a
/// clock the agent's C++ reads too.
pub fn mono_ns() -> u64 {
    // SAFETY: no arguments, no failure.
    unsafe { GetTickCount64() }.saturating_mul(1_000_000)
}

impl WindowsAgent {
    /// The agent's real one: `HsmVector` through `host`.
    pub fn open(layout: &Layout, host: HostCallbacks) -> Result<Self, String> {
        let state = WinState {
            state_dir: layout.state_dir.clone(),
        };
        let service = ScmService::new(host, state.config_dir().join(BASE_FILE))?;
        let metrics = FileMetrics::new(state.metrics_dir());
        let mut validator = WinValidate::new(layout.vector_bin.clone());
        validator.timeout = Duration::from_secs(layout.validate_timeout_secs);
        WindowsAgent::with(layout, state, validator, service, metrics)
    }
}

impl<V: crate::apply::Validator, S: VectorService, M: MetricsSource> WindowsAgent<V, S, M> {
    /// The pass over any validator, service and metrics (the tests' fakes).
    pub fn with(
        layout: &Layout,
        state: WinState,
        validator: V,
        service: S,
        metrics: M,
    ) -> Result<Self, String> {
        let platform = Platform::windows(&layout.program_data)?;
        if !crate::platform::is_plain_absolute(&layout.state_dir, PathFlavor::Windows) {
            return Err(format!(
                "stateDir '{}' is not a plain drive-letter path",
                layout.state_dir.display()
            ));
        }
        let policy_file = layout
            .policy_file
            .clone()
            .unwrap_or_else(|| PathBuf::from(&platform.policy_file));
        Ok(Self {
            applier: Applier {
                layout: state,
                validator,
                service,
                metrics,
                timeouts: Timeouts::default(),
                containers: Default::default(),
            },
            deleter: WinDeleter::new(Policy::defaults_for(platform.clone())),
            platform,
            policy_file,
            deletion_period: Duration::from_secs(layout.deletion_period_secs),
            retry_period: Duration::from_secs(layout.retry_period_secs),
            lag: LagTracker::default(),
            errors: Counter::default(),
            discarded: Counter::default(),
            deleted: DeletionTotals::default(),
            in_effect: InEffect::default(),
            deletion: None,
            read_errors: ReadErrorTracker::default(),
            not_read: NotReadJudge::default(),
            host_names: None,
        })
    }

    /// One pass (see the module). `handover`: the host configuration the agent wrote; the other
    /// products' configurations are in [`additional::FILE_NAME`] beside it.
    pub fn pass(
        &mut self,
        handover: &Path,
        now: SystemTime,
        mono: Instant,
        wall_ms: i64,
    ) -> Status {
        let mut status = Status::new(mono_ns(), wall_ms);
        // 0. The host's policy.
        let policy = match read_policy(&self.policy_file, self.platform.clone()) {
            Ok(policy) => Some(policy),
            Err(error) => {
                let problem = format!("{error}: nothing is applied or deleted");
                status.handover = Some(problem.clone());
                status.problems.push(problem);
                None
            }
        };

        // 1. The configuration: the own one and the other products' beside it (#2118 part 6c-2).
        // The sources marked for another host are left out before anything else sees a
        // configuration (#2118, part 4): apply, deletion, the status and the readings all see the
        // same set. A host whose names cannot be read has none, so every marked source is left out
        // (`HostConfiguration::for_host`). Read once, when there is something to apply.
        let own = read_handover(handover);
        let others = read_additional(&handover.with_file_name(additional::FILE_NAME));
        let names = std::cell::OnceCell::new();
        let host_names = &self.host_names;
        let for_host = |c: &HostConfiguration| {
            c.for_host(names.get_or_init(|| host_names.clone().unwrap_or_else(this_host_names)))
        };
        let mut notes = Vec::new();
        self.in_effect.step(
            &mut self.applier,
            Inputs {
                policy: policy.as_ref(),
                own,
                additional: others,
                retry_period: self.retry_period,
                mono,
            },
            &for_host,
            &mut status,
            &mut notes,
        );
        // The agent logs each read-position folder removed (#2102).
        status.notes.extend(notes);
        let policies: Vec<SourcePolicy> = self
            .in_effect
            .applied
            .as_ref()
            .map(|(configuration, _, _, _)| policies_for(configuration, PathFlavor::Windows))
            .unwrap_or_default();

        // 2. What is in effect and the files it follows.
        let sources: Vec<FileSource> = match self.applier.topology_in_effect() {
            Ok(topology) => topology.file_sources(),
            Err(error) => {
                if self.in_effect.applied.is_some() {
                    status
                        .problems
                        .push(format!("configuration in effect: {error}"));
                }
                Vec::new()
            }
        };
        let read_roots = policy
            .as_ref()
            .map(|policy| policy.read_roots.clone())
            .unwrap_or_default();
        let survey = Survey::take(&sources, &read_roots);
        status.lag = self.lag.measure(&survey, mono);

        // 3. Deletion, when due.
        let due = self
            .deletion
            .as_ref()
            .is_none_or(|(_, at)| mono.saturating_duration_since(*at) >= self.deletion_period);
        if let (true, Some(policy)) = (due, policy) {
            self.deleter.policy = policy;
            let report = self.deleter.run(&sources, &policies, &survey, now, None);
            // The agent logs each line (rule 8: an undelivered file is never deleted silently).
            status.undelivered_deleted = self.deleted.add(&report);
            self.deletion = Some((report, mono));
        }
        status.problems.extend(pass_problems(
            &survey,
            self.deletion.as_ref().map(|(report, _)| report),
        ));
        self.deleted.write(&mut status);

        // 4. Vector.
        let active = self.applier.service.is_active();
        let metrics = self.applier.metrics.scrape();
        if let Ok(metrics) = &metrics {
            self.errors.add(metrics.errors_total);
            self.discarded.add(metrics.discarded_events_total);
        }
        // The sources Vector reported read errors for since the last pass (#2101).
        let read_errors = match self.applier.metrics.read_errors() {
            Ok(errors) => self.read_errors.measure(&errors),
            Err(_) => Default::default(),
        };
        let running = matches!(active, Ok(true));
        status.vector = VectorStatus {
            running: running && metrics.is_ok(),
            errors_total: self.errors.total,
            discarded_events_total: self.discarded.total,
        };
        if let Err(error) = active {
            status.problems.push(error);
        }

        // 5. Per source.
        status.sources = source_states(
            self.in_effect
                .applied
                .as_ref()
                .map(|(_, _, report, _)| report),
            running,
            &sources,
            &policies,
            &survey,
            self.deletion.as_ref().map(|(report, _)| report),
        );
        let not_read = self.not_read.judge(&read_errors, mono);
        mark(&mut status, Default::default(), not_read);
        status
    }
}

/// The host configuration the agent handed over: `None` when there is none yet. A regular file
/// with one name, not a link, at most [`MAX_BYTES`]; it sits in the agent's own folder, which only
/// SYSTEM and the administrators may write (step 4).
pub fn read_handover(path: &Path) -> Result<Option<HostConfiguration>, String> {
    match read_regular(path, MAX_BYTES)? {
        Some(text) => HostConfiguration::parse(&text).map(Some),
        None => Ok(None),
    }
}

/// The other products' configurations the agent handed over beside its own (#2118 part 6c-2):
/// `None` when there is none (no other product). Read as the own one is, at most
/// [`additional::MAX_HANDOVER_BYTES`]; an entry the helper cannot take is refused alone
/// ([`additional::parse`]).
pub fn read_additional(path: &Path) -> Result<Option<Handover>, String> {
    match read_regular(path, additional::MAX_HANDOVER_BYTES as u64)? {
        Some(text) => additional::parse(&text).map(Some),
        None => Ok(None),
    }
}

/// The text of `path`: a regular file with one name, not a link, at most `max` bytes; `None`
/// when there is none.
fn read_regular(path: &Path, max: u64) -> Result<Option<String>, String> {
    let file = match OpenOptions::new()
        .read(true)
        .custom_flags(FILE_FLAG_OPEN_REPARSE_POINT)
        .open(path)
    {
        Ok(file) => file,
        Err(error) if error.kind() == std::io::ErrorKind::NotFound => return Ok(None),
        Err(error) => return Err(format!("cannot read {}: {error}", path.display())),
    };
    let facts =
        Facts::of(&file).map_err(|error| format!("cannot stat {}: {error}", path.display()))?;
    if facts.is_link() || facts.directory || facts.links != 1 {
        return Err(format!(
            "{} is not a regular file with one name: not read",
            path.display()
        ));
    }
    if facts.size > max {
        return Err(format!("{} is larger than {max} bytes", path.display()));
    }
    let mut text = String::new();
    (&file)
        .take(max)
        .read_to_string(&mut text)
        .map_err(|error| format!("cannot read {}: {error}", path.display()))?;
    Ok(Some(text))
}

/// The other products' handover as the agent writes it (`hsm_logs_shipper_*`, #2118 part 6c-2):
/// `dir` must be a folder that is not a link (the install, or the agent's preparation of the
/// state directory, made it with its ACL: only SYSTEM and the administrators), and the file is
/// replaced atomically ([`crate::win::writes::write_atomic`]): it holds the products' logins.
pub fn write_handover(dir: &Path, name: &str, text: &str) -> std::io::Result<()> {
    use std::os::windows::fs::MetadataExt;
    use windows_sys::Win32::Storage::FileSystem::FILE_ATTRIBUTE_REPARSE_POINT;
    let metadata = std::fs::symlink_metadata(dir).map_err(|error| {
        std::io::Error::new(
            error.kind(),
            format!(
                "{} is missing (the install, or the agent while HsmVector is stopped, creates it):                  {error}",
                dir.display()
            ),
        )
    })?;
    if metadata.file_attributes() & FILE_ATTRIBUTE_REPARSE_POINT != 0 || !metadata.is_dir() {
        return Err(std::io::Error::other(format!(
            "{} is not a plain folder: not written",
            dir.display()
        )));
    }
    crate::win::writes::write_atomic(&dir.join(name), text.as_bytes())
}

#[cfg(test)]
mod tests {
    use std::cell::Cell;
    use std::collections::BTreeSet;
    use std::rc::Rc;

    use serde_json::{json, Value};

    use super::*;
    use crate::apply::Validator;
    use crate::host_config::{ConfigFile, Secrets};
    use crate::metrics::VectorMetrics;

    struct Accept;

    impl Validator for Accept {
        fn validate(&mut self, _files: &[PathBuf], _dirs: &[PathBuf]) -> Result<(), String> {
            Ok(())
        }
    }

    struct Service(Rc<Cell<bool>>);

    impl VectorService for Service {
        fn is_active(&mut self) -> Result<bool, String> {
            Ok(self.0.get())
        }
        fn enable_and_start(&mut self) -> Result<(), String> {
            self.0.set(true);
            Ok(())
        }
        fn disable_and_stop(&mut self) -> Result<(), String> {
            self.0.set(false);
            Ok(())
        }
        fn restart(&mut self) -> Result<(), String> {
            Ok(())
        }
        fn reload(&mut self) -> Result<(), String> {
            Ok(())
        }
    }

    /// A Vector that confirms every reload: its count goes up at every scrape.
    struct Metrics(Rc<Cell<bool>>, Cell<f64>);

    impl MetricsSource for Metrics {
        fn scrape(&self) -> Result<VectorMetrics, String> {
            if !self.0.get() {
                return Err("not running".into());
            }
            self.1.set(self.1.get() + 1.0);
            Ok(VectorMetrics {
                reloaded_total: self.1.get(),
                ..VectorMetrics::default()
            })
        }
    }

    /// A fresh folder under the long name of %TEMP% (the layer refuses 8.3 names).
    fn scratch(name: &str) -> PathBuf {
        let base = std::fs::canonicalize(std::env::temp_dir()).unwrap();
        let base = base.display().to_string();
        let base = PathBuf::from(base.strip_prefix(r"\\?\").unwrap_or(&base));
        let dir = base.join(format!("hsm-win-agent-{name}-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&dir);
        std::fs::create_dir_all(&dir).unwrap();
        protect(&dir);
        dir
    }

    /// Only SYSTEM, the Administrators and this account on `dir` and below, as on the agent's
    /// state directory: a %TEMP% may grant others more, which the trust check of the `local`
    /// folder (#2118 part 8) refuses.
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

    /// #2118, part 4, on the Windows agent: the folder marked with this host's NetBIOS name (in
    /// another case) and the unmarked one are applied; the one marked for another host is left
    /// out before the apply: no refusal, no state, no prune note, its read positions kept.
    #[test]
    fn the_agent_applies_only_the_folders_marked_for_its_host() {
        let dir = scratch("host");
        let program_data = dir.join("pd");
        let logs = program_data.join("HSM").join("logs");
        let layout = Layout {
            program_data: program_data.display().to_string(),
            state_dir: dir.join("vector"),
            vector_bin: dir.join("vector.exe"),
            policy_file: None,
            deletion_period_secs: 300,
            retry_period_secs: 300,
            validate_timeout_secs: 30,
        };
        let state = WinState {
            state_dir: layout.state_dir.clone(),
        };
        let running = Rc::new(Cell::new(false));
        let mut agent = WindowsAgent::with(
            &layout,
            state.clone(),
            Accept,
            Service(Rc::clone(&running)),
            Metrics(Rc::clone(&running), Cell::new(0.0)),
        )
        .unwrap();
        agent.applier.timeouts.poll = Duration::from_millis(10);
        agent.host_names = Some(vec!["win-a.corp.example".into(), "WIN-A".into()]);

        let folder = |name: &str, host: Option<&str>| {
            let mut source = json!({
                "type": "file", "root": logs.join(name).display().to_string(),
                "include": ["*.log"], "maxLineBytes": 4096, "retentionSecs": 86400,
                "logFilesOnly": true
            });
            if let Some(host) = host {
                source["host"] = json!(host);
            }
            json!({
                "sources": {format!("src-{name}"): source},
                "transforms": {format!("stamp-{name}"): {
                    "type": "remap", "inputs": [format!("src-{name}")], "source": "."
                }}
            })
        };
        let file = |name: &str, spec: Value| ConfigFile {
            name: name.into(),
            version: "r1".into(),
            spec,
        };
        let sent = HostConfiguration {
            version: "v1".into(),
            files: vec![
                file("a.json", folder("a", Some("win-a"))),
                file("b.json", folder("b", Some("WIN-B"))),
                file("c.json", folder("c", None)),
                file(
                    "pipeline.json",
                    json!({"transforms": {
                        "mask": {"type": "remap", "inputs": ["stamp-a", "stamp-b", "stamp-c"],
                                 "source": ".", "dropOnError": true, "rerouteDropped": true},
                        "mask_failed": {"type": "remap", "inputs": ["mask.dropped"], "source": "."}
                    }}),
                ),
            ],
            secrets: Secrets::default(),
            known_sources: Some(BTreeSet::new()),
        };
        let handover = dir.join("host-configuration.json");
        std::fs::write(&handover, serde_json::to_string(&sent).unwrap()).unwrap();
        let in_effect = || {
            let mut names: Vec<String> = std::fs::read_dir(state.config_dir())
                .unwrap()
                .map(|entry| entry.unwrap().file_name().to_string_lossy().into_owned())
                .collect();
            names.sort();
            names
        };

        let status = agent.pass(&handover, SystemTime::now(), Instant::now(), 0);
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
        let pipeline: Value = serde_json::from_str(
            &std::fs::read_to_string(state.config_dir().join("pipeline.json")).unwrap(),
        )
        .unwrap();
        assert_eq!(
            pipeline["transforms"]["mask"]["inputs"],
            json!(["stamp-a", "stamp-c"])
        );
        assert!(status.sources.contains_key("src-a"), "{status:#?}");
        assert!(status.sources.contains_key("src-c"), "{status:#?}");
        assert!(!status.sources.contains_key("src-b"), "{status:#?}");

        // The other host's read positions stay at the next pass's sweep.
        let positions = state.data_dir().join("src-b");
        std::fs::create_dir_all(&positions).unwrap();
        std::fs::write(positions.join("checkpoints.json"), b"{}").unwrap();
        let status = agent.pass(&handover, SystemTime::now(), Instant::now(), 0);
        assert!(positions.exists(), "{status:#?}");
        assert!(status.notes.is_empty(), "{status:#?}");
        drop(agent);
        std::fs::remove_dir_all(&dir).unwrap();
    }

    /// A `vector validate` that refuses a set with a file holding the field `bogus`, as Vector
    /// refuses a field it does not know.
    struct RefuseBogus;

    impl Validator for RefuseBogus {
        fn validate(&mut self, files: &[PathBuf], _dirs: &[PathBuf]) -> Result<(), String> {
            let bogus = files.iter().any(|file| {
                std::fs::read_to_string(file).is_ok_and(|text| text.contains("\"bogus\""))
            });
            if bogus {
                Err("unknown field `bogus`".into())
            } else {
                Ok(())
            }
        }
    }

    /// #2118 part 6c-2 on the Windows agent: the own configuration and two other products'
    /// beside it in one config folder and one secrets file; a product `vector validate` refuses is
    /// refused alone (the own one and the other product stay applied); a product no longer
    /// handed over goes with its read positions, and the own ones stay.
    #[test]
    fn the_agent_ships_other_products_beside_its_own_and_one_refused_breaks_nothing() {
        let dir = scratch("additional");
        let program_data = dir.join("pd");
        let logs = program_data.join("HSM").join("logs");
        let layout = Layout {
            program_data: program_data.display().to_string(),
            state_dir: dir.join("vector"),
            vector_bin: dir.join("vector.exe"),
            policy_file: None,
            deletion_period_secs: 300,
            retry_period_secs: 300,
            validate_timeout_secs: 30,
        };
        let state = WinState {
            state_dir: layout.state_dir.clone(),
        };
        let running = Rc::new(Cell::new(false));
        let mut agent = WindowsAgent::with(
            &layout,
            state.clone(),
            RefuseBogus,
            Service(Rc::clone(&running)),
            Metrics(Rc::clone(&running), Cell::new(0.0)),
        )
        .unwrap();
        agent.applier.timeouts.poll = Duration::from_millis(10);
        agent.host_names = Some(vec!["WIN-A".into()]);

        // Each product reads a folder of its own.
        let source = |prefix: &str, name: &str| {
            json!({
                "sources": {format!("{prefix}src-{name}"): {
                    "type": "file", "root": logs.join(format!("{prefix}{name}")).display().to_string(),
                    "include": ["*.log"], "maxLineBytes": 4096, "retentionSecs": 86400,
                    "logFilesOnly": true
                }},
                "transforms": {format!("{prefix}stamp-{name}"): {
                    "type": "remap", "inputs": [format!("{prefix}src-{name}")], "source": "."
                }}
            })
        };
        let own = HostConfiguration {
            version: "own-1".into(),
            files: vec![ConfigFile {
                name: "source-own.json".into(),
                version: "r1".into(),
                spec: source("", "own"),
            }],
            secrets: Secrets([("short_user".to_string(), "not-a-real-login".to_string())].into()),
            known_sources: Some(BTreeSet::from(["src-own".to_string()])),
        };
        let tagged = |tag: &str, version: &str| HostConfiguration {
            version: version.into(),
            files: vec![ConfigFile {
                name: format!("{tag}-source-app.json"),
                version: "r1".into(),
                spec: source(&format!("{tag}-"), "app"),
            }],
            secrets: Secrets(
                [(format!("{tag}.short_user"), "not-a-real-login".to_string())].into(),
            ),
            known_sources: Some(BTreeSet::from([format!("{tag}-src-app")])),
        };
        let handover = dir.join("host-configuration.json");
        std::fs::write(&handover, serde_json::to_string(&own).unwrap()).unwrap();
        let others = handover.with_file_name(additional::FILE_NAME);
        let hand_over = |products: &[(&str, &str, &HostConfiguration)]| {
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
            let text = additional::render(
                texts
                    .iter()
                    .map(|(t, p, c)| (t.as_str(), p.as_str(), c.as_str())),
            );
            std::fs::write(&others, text).unwrap();
        };
        let in_effect = || {
            let mut names: Vec<String> = std::fs::read_dir(state.config_dir())
                .unwrap()
                .map(|entry| entry.unwrap().file_name().to_string_lossy().into_owned())
                .collect();
            names.sort();
            names
        };
        let secrets = || -> Value {
            serde_json::from_str(&std::fs::read_to_string(state.secrets_file()).unwrap()).unwrap()
        };

        let a = tagged("p0000000a", "va1");
        let b = tagged("p0000000b", "vb1");
        hand_over(&[("p0000000a", "Billing", &a), ("p0000000b", "Gateway", &b)]);
        let status = agent.pass(&handover, SystemTime::now(), Instant::now(), 0);
        assert_eq!(
            in_effect(),
            [
                "00-base.json",
                "p0000000a-source-app.json",
                "p0000000b-source-app.json",
                "source-own.json"
            ],
            "{status:#?}"
        );
        assert_eq!(
            secrets(),
            json!({"short_user": "not-a-real-login", "p0000000a.short_user": "not-a-real-login", "p0000000b.short_user": "not-a-real-login"}),
            "one secrets file, each product's logins under its tag"
        );
        let own_state = status.configuration.as_ref().unwrap();
        assert_eq!(
            (own_state.version.as_str(), own_state.complete),
            ("own-1", true)
        );
        for (tag, version) in [("p0000000a", "va1"), ("p0000000b", "vb1")] {
            let state = &status.additional[tag];
            assert_eq!(state.version.as_deref(), Some(version), "{status:#?}");
            assert!(state.complete, "{tag}: {status:#?}");
        }
        // Every source is surveyed; the readings keep the tagged ones out of the own per-source
        // sensors (`sensors::readings`, as on Linux).
        let surveyed: Vec<&str> = status.sources.keys().map(String::as_str).collect();
        assert_eq!(
            surveyed,
            ["p0000000a-src-app", "p0000000b-src-app", "src-own"],
            "{status:#?}"
        );

        // Gateway's next version is one Vector refuses: refused alone, the rest stays.
        let mut b2 = tagged("p0000000b", "vb2");
        b2.files[0].version = "r2".into();
        b2.files[0].spec["sources"]["p0000000b-src-app"]["bogus"] = json!(true);
        hand_over(&[("p0000000a", "Billing", &a), ("p0000000b", "Gateway", &b2)]);
        let status = agent.pass(&handover, SystemTime::now(), Instant::now(), 0);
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
                .contains("unknown field"),
            "{status:#?}"
        );
        assert!(in_effect().contains(&"source-own.json".to_string()));
        assert!(in_effect().contains(&"p0000000a-source-app.json".to_string()));

        // Gateway is served no more: its files, logins and read positions go; the own and
        // Billing's stay.
        for folder in ["src-own", "p0000000a-src-app", "p0000000b-src-app"] {
            let positions = state.data_dir().join(folder);
            std::fs::create_dir_all(&positions).unwrap();
            std::fs::write(positions.join("checkpoints.json"), b"{}").unwrap();
        }
        hand_over(&[("p0000000a", "Billing", &a)]);
        let status = agent.pass(&handover, SystemTime::now(), Instant::now(), 0);
        assert_eq!(
            in_effect(),
            [
                "00-base.json",
                "p0000000a-source-app.json",
                "source-own.json"
            ],
            "{status:#?}"
        );
        assert_eq!(
            secrets(),
            json!({"short_user": "not-a-real-login", "p0000000a.short_user": "not-a-real-login"})
        );
        assert!(
            !state.data_dir().join("p0000000b-src-app").exists(),
            "{status:#?}"
        );
        assert!(state.data_dir().join("p0000000a-src-app").exists());
        assert!(state.data_dir().join("src-own").exists());
        assert!(!status.additional.contains_key("p0000000b"));

        // No other product at all: Billing goes too, the own configuration stays.
        std::fs::remove_file(&others).unwrap();
        let status = agent.pass(&handover, SystemTime::now(), Instant::now(), 0);
        assert_eq!(
            in_effect(),
            ["00-base.json", "source-own.json"],
            "{status:#?}"
        );
        assert!(status.configuration.as_ref().unwrap().complete);
        assert!(status.additional.is_empty());
        drop(agent);
        std::fs::remove_dir_all(&dir).unwrap();
    }
}
