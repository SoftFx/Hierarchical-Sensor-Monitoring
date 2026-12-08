//! One pass of the Windows agent's product logs (#2040, part W2): the Linux helper's pass
//! (`crate::helper`) with the Windows layer under it. The agent's worker thread calls it (through
//! `hsm_logs_pass`) after it wrote the host configuration it fetched into its handover folder, and
//! every 30 s besides:
//!
//! 0. the host's policy ([`crate::win::policy_file`]); without a good one nothing is applied and
//!    nothing deleted;
//! 1. the host configuration, applied by the portable `Applier` when it changed (or, not fully
//!    applied, every retry period);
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

use crate::apply::{policies_for, Applier, ApplyReport, StateFs, Timeouts};
use crate::files::Survey;
use crate::host_config::{HostConfiguration, SourcePolicy, BASE_FILE, MAX_BYTES};
use crate::metrics::MetricsSource;
use crate::platform::{PathFlavor, Platform};
use crate::policy::Policy;
use crate::report::{
    mark_not_read, pass_problems, problem_of, source_states, Counter, DeletionTotals, LagTracker,
    NotReadJudge, ReadErrorTracker,
};
use crate::rule::PassReport;
use crate::service::VectorService;
use crate::status::{ConfigurationStatus, Status, VectorStatus};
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
    applied: Option<(HostConfiguration, Policy, ApplyReport, Instant)>,
    deletion: Option<(PassReport, Instant)>,
    /// The sources' read errors since the last pass (#2101).
    read_errors: ReadErrorTracker,
    /// Which sources Vector does not read, kept for the agent's posting period (#2101).
    not_read: NotReadJudge,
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
            applied: None,
            deletion: None,
            read_errors: ReadErrorTracker::default(),
            not_read: NotReadJudge::default(),
        })
    }

    /// One pass (see the module). `handover`: the host configuration the agent wrote.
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

        // 1. The configuration.
        let mut applied_now = false;
        if let Some(policy) = &policy {
            match read_handover(handover) {
                Ok(Some(configuration)) => {
                    let due = match &self.applied {
                        None => true,
                        Some((last, last_policy, report, at)) => {
                            *last != configuration
                                || last_policy != policy
                                || (report.retry_wanted()
                                    && mono.saturating_duration_since(*at) >= self.retry_period)
                                // The `local` folder changed (#2118 part 8): judged again.
                                || report.local_changed(&self.applier.layout.local_dir())
                        }
                    };
                    if due {
                        let report = self.applier.apply(&configuration, policy);
                        // The agent logs each read-position folder removed (#2102).
                        status.notes = report.checkpoint_notes();
                        self.applied = Some((configuration, policy.clone(), report, mono));
                        applied_now = true;
                    }
                }
                // No configuration yet: nothing is shipped; Vector is left as it is.
                Ok(None) => {}
                Err(error) => {
                    status.handover = Some(error.clone());
                    status.problems.push(error);
                }
            }
        }
        // A pass that did not apply sweeps again (#2102): Vector may write the checkpoints of a
        // dropped source after the apply's sweep. Logged only when something is removed.
        if let (false, Some(_), Some((configuration, _, report, _))) =
            (applied_now, &policy, &mut self.applied)
        {
            status
                .notes
                .extend(self.applier.sweep_checkpoints(configuration, report));
        }
        if let Some((configuration, _, report, _)) = &self.applied {
            status.configuration = Some(ConfigurationStatus {
                version: configuration.version.clone(),
                complete: report.complete(),
                problem: problem_of(report),
            });
            status.local.clone_from(&report.local);
            status
                .problems
                .extend(report.checkpoint_problems.iter().cloned());
        }
        let policies: Vec<SourcePolicy> = self
            .applied
            .as_ref()
            .map(|(configuration, _, _, _)| policies_for(configuration, PathFlavor::Windows))
            .unwrap_or_default();

        // 2. What is in effect and the files it follows.
        let sources: Vec<FileSource> = match self.applier.topology_in_effect() {
            Ok(topology) => topology.file_sources(),
            Err(error) => {
                if self.applied.is_some() {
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
        status.vector = VectorStatus {
            running: matches!(active, Ok(true)) && metrics.is_ok(),
            errors_total: self.errors.total,
            discarded_events_total: self.discarded.total,
        };
        if let Err(error) = active {
            status.problems.push(error);
        }

        // 5. Per source.
        status.sources = source_states(
            self.applied.as_ref().map(|(_, _, report, _)| report),
            &sources,
            &policies,
            &survey,
            self.deletion.as_ref().map(|(report, _)| report),
        );
        let not_read = self.not_read.judge(&read_errors, &Default::default(), mono);
        mark_not_read(&mut status, not_read);
        status
    }
}

/// The host configuration the agent handed over: `None` when there is none yet. A regular file
/// with one name, not a link, at most [`MAX_BYTES`]; it sits in the agent's own folder, which only
/// SYSTEM and the administrators may write (step 4).
pub fn read_handover(path: &Path) -> Result<Option<HostConfiguration>, String> {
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
    if facts.size > MAX_BYTES {
        return Err(format!(
            "{} is larger than {MAX_BYTES} bytes",
            path.display()
        ));
    }
    let mut text = String::new();
    (&file)
        .take(MAX_BYTES)
        .read_to_string(&mut text)
        .map_err(|error| format!("cannot read {}: {error}", path.display()))?;
    HostConfiguration::parse(&text).map(Some)
}
