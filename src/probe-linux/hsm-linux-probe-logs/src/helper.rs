//! One pass of the helper: read what Vector failed to read since the last pass (and hold the
//! containers whose log Docker cannot read, `crate::containers`), apply the host configuration
//! when it changed, survey the log files, track the lag, run the deletion rule when it is due, read
//! Vector's metrics, and build the status the probe posts.

use std::io;
use std::path::{Path, PathBuf};
use std::time::{Duration, Instant, SystemTime};

use crate::additional;
use crate::apply::{policies_of, Applier, StateFs, Validator};
use crate::configure::{InEffect, Inputs};
use crate::containers::{ContainerGuard, DEFAULT_DOCKER_ROOT, STATE_FILE as HELD_CONTAINERS};
use crate::deletion::{Deleter, PassReport};
use crate::files::Survey;
use crate::host_config::{this_host_names, HostConfiguration, SourcePolicy};
use crate::metrics::MetricsSource;
use crate::policy::{Policy, HELPER_DROP_IN, VECTOR_DROP_IN};
pub use crate::report::LagTracker;
use crate::report::{
    mark_not_read, mark_read_twice, pass_problems, source_states, Counter, DeletionTotals,
    NotReadJudge, PassReadErrors, ReadErrorTracker,
};
use crate::service::{VectorService, HELPER_UNIT, UNIT as VECTOR_UNIT};
use crate::status::{Status, VectorStatus};
use crate::topology::FileSource;

/// What the helper is told at start.
#[derive(Clone, Debug)]
pub struct Settings {
    /// The host configuration the probe writes. The additional products' configurations
    /// (#2118 part 6c) are in the file [`additional::FILE_NAME`] beside it.
    pub host_configuration: PathBuf,
    /// The host's policy (`/etc/hsm-linux-probe/logs-policy.json`), read every pass.
    pub policy: PathBuf,
    /// Who may own it: root and the probe's user.
    pub owners: Vec<u32>,
    /// The systemd unit folder holding the drop-ins made from the policy
    /// ([`Policy::unit_drop_ins`]), reported when they no longer match it; `None` checks nothing.
    pub unit_folder: Option<PathBuf>,
    /// How often the deletion rule runs.
    pub deletion_period: Duration,
    /// How often a configuration that was not fully applied is tried again.
    pub retry_period: Duration,
}

pub struct Helper<V, S, M> {
    pub applier: Applier<V, S, M>,
    pub deleter: Deleter,
    pub settings: Settings,
    lag: LagTracker,
    errors: Counter,
    discarded: Counter,
    deleted: DeletionTotals,
    /// The configuration in effect (the own one with the additional products' beside it) and what
    /// is known of each product (#2118 part 6c, `crate::configure`, shared with the Windows agent).
    pub in_effect: InEffect,
    /// The last deletion pass and when it ran.
    deletion: Option<(PassReport, Instant)>,
    /// What deletion passes put back, and the undelivered files they deleted, for the log
    /// ([`Helper::take_notes`]).
    notes: Vec<String>,
    /// The sources' read errors since the last pass (#2101).
    read_errors: ReadErrorTracker,
    /// Which sources Vector does not read, kept for the probe's period (#2101).
    not_read: NotReadJudge,
    /// The containers not read because Docker cannot read their log (#2101).
    pub containers: ContainerGuard,
    /// The names this host goes by for a source marked with a `host` (#2118, part 4): `None`
    /// reads them every pass ([`this_host_names`]); the tests set them.
    pub host_names: Option<Vec<String>>,
}

impl<V: Validator, S: VectorService, M: MetricsSource> Helper<V, S, M> {
    pub fn new(applier: Applier<V, S, M>, deleter: Deleter, settings: Settings) -> Self {
        let containers = ContainerGuard::new(
            applier.layout.state_dir().join(HELD_CONTAINERS),
            DEFAULT_DOCKER_ROOT.into(),
        );
        Self {
            applier,
            deleter,
            settings,
            lag: LagTracker::default(),
            errors: Counter::default(),
            discarded: Counter::default(),
            deleted: DeletionTotals::default(),
            in_effect: InEffect::default(),
            deletion: None,
            notes: Vec::new(),
            read_errors: ReadErrorTracker::default(),
            not_read: NotReadJudge::default(),
            containers,
            host_names: None,
        }
    }

    /// What the deletion passes since the last call put back, and each undelivered file they
    /// deleted, for the log.
    pub fn take_notes(&mut self) -> Vec<String> {
        std::mem::take(&mut self.notes)
    }

    /// One pass. `after_rename` is the deletion rule's test seam.
    pub fn pass(
        &mut self,
        now: SystemTime,
        mono: Instant,
        status: &mut Status,
        after_rename: Option<crate::deletion::AfterRename<'_>>,
    ) {
        // 0. The host's policy. Without a good one nothing is applied and nothing deleted.
        let policy = match Policy::read_from(&self.settings.policy) {
            Ok(policy) => Some(policy),
            Err(error) => {
                let problem = format!("{error}: nothing is applied or deleted");
                status.handover = Some(problem.clone());
                status.problems.push(problem);
                None
            }
        };
        if let (Some(policy), Some(folder)) = (&policy, &self.settings.unit_folder) {
            status.problems.extend(policy.stale_drop_ins(folder));
            // What the units run with: their views are made from the policy when they start.
            for (unit, drop_in) in [(HELPER_UNIT, HELPER_DROP_IN), (VECTOR_UNIT, VECTOR_DROP_IN)] {
                match self.applier.service.unit_state(unit) {
                    Ok(Some(state)) => status
                        .problems
                        .extend(state.stale(unit, &[&folder.join(drop_in), &self.settings.policy])),
                    Ok(None) => {}
                    Err(error) => status.problems.push(error),
                }
            }
            // Roots another user could replace are left out of the views.
            status.problems.extend(crate::view::root_problems(policy));
        }

        // What Vector failed to read since the last pass, and the containers it re-reads an error
        // line of in a loop: those are held (left out of their sources) before the configuration
        // is applied (#2101). Without a reading nothing is measured or changed: the errors are one
        // reading of their own, so a connection that closes after a scrape is not taken for an
        // empty one, and the next reading is measured from the last there was.
        let now_ms = now
            .duration_since(std::time::UNIX_EPOCH)
            .map_or(0, |d| i64::try_from(d.as_millis()).unwrap_or(i64::MAX));
        let read_errors = match self.applier.metrics.read_errors() {
            Ok(errors) => self.read_errors.measure(&errors),
            Err(_) => PassReadErrors::default(),
        };
        let held = self.containers.update(&read_errors, now_ms);
        self.notes.extend(held);

        // 1. The configuration: the own one and the additional products' beside it (#2118 part
        // 6c), the step both agents share (`crate::configure`). A product refused alone never
        // holds the own configuration or another product back.
        let own = match HostConfiguration::read_from(
            &self.settings.host_configuration,
            &self.settings.owners,
        ) {
            Ok(configuration) => Ok(Some(configuration)),
            // No own configuration (yet, or its file was removed): the own files are left as they
            // are, and Vector too unless additional products are shipped (or were).
            Err(_) if not_found(&self.settings.host_configuration) => Ok(None),
            Err(error) => Err(error),
        };
        let path = self
            .settings
            .host_configuration
            .with_file_name(additional::FILE_NAME);
        let handover = additional::read_from(&path, &self.settings.owners);
        // The sources marked for another host are left out before anything else sees the
        // configuration (#2118, part 4): apply, deletion, the status and the sensors all see the
        // same set. A host whose names cannot be read has none, so every marked source is left
        // out (`HostConfiguration::for_host`). Read once, when there is something to apply.
        let names = std::cell::OnceCell::new();
        let host_names = &self.host_names;
        let containers = &self.containers;
        let for_host = |c: &HostConfiguration| {
            let names = names.get_or_init(|| host_names.clone().unwrap_or_else(this_host_names));
            containers.exclude_in(&c.for_host(names), now_ms)
        };
        self.in_effect.step(
            &mut self.applier,
            Inputs {
                policy: policy.as_ref(),
                own,
                additional: handover,
                retry_period: self.settings.retry_period,
                mono,
            },
            &for_host,
            status,
            &mut self.notes,
        );
        let policies: Vec<SourcePolicy> = self
            .in_effect
            .applied
            .as_ref()
            .map(|(configuration, _, _, _)| policies_of(configuration))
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
        // Without a good policy no root is known: nothing is surveyed.
        let read_roots = policy
            .as_ref()
            .map(|policy| policy.read_roots.clone())
            .unwrap_or_default();
        let survey = Survey::take(&sources, &read_roots);
        status.lag = self.lag.measure(&survey, mono);

        // 3. Deletion, when due: the first pass with a good policy, with or without sources,
        // puts back what the journal names (a delete that did not finish) before anything is
        // deleted.
        let due = self.deletion.as_ref().is_none_or(|(_, at)| {
            mono.saturating_duration_since(*at) >= self.settings.deletion_period
        });
        if let (true, Some(policy)) = (due, policy) {
            self.deleter.policy = policy;
            let report = self
                .deleter
                .run(&sources, &policies, &survey, now, after_rename);
            let undelivered = self.deleted.add(&report);
            self.notes.extend(report.notes.iter().cloned());
            self.notes.extend(undelivered.iter().cloned());
            status.undelivered_deleted = undelivered;
            self.deletion = Some((report, mono));
        }
        let deletion = self.deletion.as_ref().map(|(report, _)| report);
        status.problems.extend(pass_problems(&survey, deletion));
        if let Some(report) = deletion {
            status.problems.extend(report.hidden.iter().cloned());
        }
        self.deleted.write(status);

        // 4. Vector.
        let active = self.applier.service.is_active();
        let metrics = self.applier.metrics.scrape();
        if let Ok(metrics) = &metrics {
            self.errors.add(metrics.errors_total);
            self.discarded.add(metrics.discarded_events_total);
        }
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
            self.in_effect
                .applied
                .as_ref()
                .map(|(_, _, report, _)| report),
            &sources,
            &policies,
            &survey,
            self.deletion.as_ref().map(|(report, _)| report),
        );

        // The other products' container sources, whose state the probe posts beside the own
        // sources (#2118).
        status.additional_containers = self
            .in_effect
            .applied
            .as_ref()
            .map(|(configuration, _, _, _)| additional_container_sources(configuration))
            .unwrap_or_default();

        // 6. The sources that read containers another source reads too rather than lose them
        // (#2118); then what Vector does not read: the containers held, the sources it reported
        // read errors for (#2101), and the containers another product's source reads (#2118).
        mark_read_twice(status, self.in_effect.claims_read_twice());
        let mut not_read = self.containers.not_read(now_ms);
        not_read.extend(self.in_effect.claims_not_read());
        not_read.extend(
            self.not_read
                .judge(&read_errors, &self.containers.held_ids(now_ms), mono),
        );
        mark_not_read(status, not_read);
        if let Some(problem) = self.containers.problem() {
            status.problems.push(problem.to_string());
        }
    }
}

/// The `docker_logs` sources of the additional products (their ids carry a product's tag).
fn additional_container_sources(
    configuration: &crate::host_config::HostConfiguration,
) -> std::collections::BTreeSet<String> {
    configuration
        .files
        .iter()
        .filter_map(|file| {
            file.spec
                .get("sources")
                .and_then(serde_json::Value::as_object)
        })
        .flatten()
        .filter(|(id, source)| {
            crate::additional::tag_of_name(id).is_some()
                && source.get("type").and_then(serde_json::Value::as_str) == Some("docker_logs")
        })
        .map(|(id, _)| id.clone())
        .collect()
}

fn not_found(path: &Path) -> bool {
    matches!(std::fs::symlink_metadata(path), Err(error) if error.kind() == io::ErrorKind::NotFound)
}
