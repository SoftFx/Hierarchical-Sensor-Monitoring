//! One pass of the helper: read what Vector failed to read since the last pass, find the
//! containers the sources name (`crate::containers`), apply the host configuration when it or
//! they changed, survey the log files, track the lag, run the deletion rule when it is due, read
//! Vector's metrics, and build the status the probe posts.

use std::io;
use std::path::{Path, PathBuf};
use std::time::{Duration, Instant, SystemTime};

use crate::additional;
use crate::apply::{policies_of, Applier, StateFs, Validator};
use crate::configure::{InEffect, Inputs};
use crate::containers::{Before, Containers};
use crate::deletion::{Deleter, PassReport};
use crate::files::Survey;
use crate::host_config::{this_host_names, HostConfiguration, SourcePolicy};
use crate::metrics::MetricsSource;
use crate::policy::{Policy, HELPER_DROP_IN, VECTOR_DROP_IN};
pub use crate::report::LagTracker;
use crate::report::{
    mark, pass_problems, source_states, Counter, DeletionTotals, NotReadJudge, PassReadErrors,
    ReadErrorTracker,
};
use crate::service::{VectorService, HELPER_UNIT, UNIT as VECTOR_UNIT};
use crate::status::{NotRead, Status, VectorStatus};
use crate::topology::FileSource;
use crate::unpack::{Limits, Unpacker, Wanted};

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
    /// Docker's containers on this host (#2208).
    pub containers: Containers,
    /// The copies of their compressed logs, once there was something to unpack, and what it could
    /// not do at the last look.
    unpacker: Option<Unpacker>,
    not_unpacked: Vec<(String, String)>,
    /// Docker's folder Vector was restarted for, to see it.
    shown: Option<(u64, u64)>,
    /// The names this host goes by for a source marked with a `host` (#2118, part 4): `None`
    /// reads them every pass ([`this_host_names`]); the tests set them.
    pub host_names: Option<Vec<String>>,
}

impl<V: Validator, S: VectorService, M: MetricsSource> Helper<V, S, M> {
    pub fn new(applier: Applier<V, S, M>, deleter: Deleter, settings: Settings) -> Self {
        let containers = Containers::new(applier.layout.state_dir());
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
            unpacker: None,
            not_unpacked: Vec::new(),
            shown: None,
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
            Ok(mut policy) => {
                let platform = &mut policy.platform;
                platform.containers.clone_from(&self.containers.folder);
                platform.unpacked = self.applier.layout.shared_dir().join("unpacked");
                Some(policy)
            }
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

        // What Vector failed to read since the last pass. Without a reading nothing is measured: the
        // errors are one reading of their own, so a connection that closes after a scrape is not
        // taken for an empty one, and the next reading is measured from the last there was.
        let now_ms = unix_ms(now);
        let read_errors = match self.applier.metrics.read_errors() {
            Ok(errors) => self.read_errors.measure(&errors),
            Err(_) => PassReadErrors::default(),
        };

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
        self.look_through_vector();
        let host_names = &self.host_names;
        // Then the containers of this host are written into the sources that name them (#2208).
        let applier = &mut self.applier;
        let in_effect = applier.applied_specs();
        self.containers.keep(&in_effect);
        let products = handover.iter().flatten().flat_map(|h| &h.products);
        self.containers.learn(
            own.iter()
                .flatten()
                .chain(products.map(|product| &product.configuration)),
            matches!(own, Ok(Some(_))) && handover.is_ok(),
            || Before {
                names: applier.read_through_docker(),
                stopped_ms: applier
                    .stopped_before()
                    .map(|at| unix_ms(at) - IN_FLIGHT_MS),
            },
            now_ms,
        );
        self.applier.containers.refreshed = self.containers.refreshed(&in_effect);
        self.applier.containers.present = self.containers.present();
        let containers = &self.containers;
        let for_host = |c: &HostConfiguration| {
            let names = names.get_or_init(|| host_names.clone().unwrap_or_else(this_host_names));
            containers.fill(&c.for_host(names))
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
        if policy.as_ref().is_some_and(|p| !p.containers.is_empty()) {
            self.show_containers();
        }
        self.unpack();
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
        let containers_policy = policy.clone();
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

        // 6. What is not read: containers the sources name (#2208), the sources Vector reported read
        // errors for (#2101); and what the container sources say of one another (#2118).
        let mut not_read: Vec<NotRead> = match (&self.in_effect.applied, &containers_policy) {
            (Some((configuration, _, _, _)), Some(policy)) => {
                self.containers.not_read(configuration, policy, running)
            }
            _ => Vec::new(),
        };
        not_read.extend(self.containers.not_unpacked(&self.not_unpacked));
        not_read.extend(self.not_read.judge(&read_errors, mono));
        mark(status, self.in_effect.claims.clone(), not_read);
        if let Some(problem) = self.containers.problem() {
            status.problems.push(problem.to_string());
        }
    }

    /// Unpack the compressed logs Vector still has to read, and drop the copies it has read.
    fn unpack(&mut self) {
        let Some(wanted) = self.compressed() else {
            return;
        };
        self.containers.rotated(&wanted);
        let layout = &self.applier.layout;
        let unpacker = self.unpacker.get_or_insert_with(|| {
            Unpacker::new(
                self.containers.folder.clone(),
                layout.shared_dir().join("unpacked"),
                Limits::default(),
                layout.vector_user,
            )
        });
        let outcome = unpacker.pass(
            &wanted,
            &layout.data_dir(),
            &crate::docker_files::fingerprint(),
        );
        self.notes.extend(outcome.notes);
        self.not_unpacked = outcome.problems;
    }

    fn compressed(&self) -> Option<Vec<Wanted>> {
        let in_effect = self.applier.sources_in_effect()?;
        self.containers.compressed(&in_effect)
    }

    /// Between two passes: a log Docker rotated is unpacked at once, as Docker may delete it soon.
    pub fn unpack_rotated(&mut self) {
        let wanted = self.compressed().unwrap_or_default();
        if !wanted.is_empty() && self.containers.rotated(&wanted) {
            self.unpack();
        }
    }

    /// Restart a running Vector that does not see Docker's folder as it is now (Docker came after
    /// Vector started): its view is made when it starts. Once for each folder.
    fn show_containers(&mut self) {
        self.look_through_vector();
        let folder = self.containers.not_in_view();
        if folder.is_none() || folder == self.shown {
            return;
        }
        if !matches!(self.applier.service.is_active(), Ok(true)) {
            return;
        }
        self.shown = folder;
        self.applier.metrics.forget();
        self.notes.push(match self.applier.service.restart() {
            Ok(()) => "Vector restarted to see Docker's folder".into(),
            Err(error) => format!("cannot restart Vector to see Docker's folder: {error}"),
        });
        self.look_through_vector();
    }

    /// Docker's folder as the running Vector sees it. Not looked for where the view is made: this
    /// service has mounts of its own, and the view's do not reach them.
    fn look_through_vector(&mut self) {
        let folder = &self.containers.folder;
        let inside = folder.strip_prefix("/").unwrap_or(folder);
        let root = self.applier.service.root();
        self.containers.view = root.map(|root| root.join(inside));
    }
}

/// What the Vector of an agent before 0.19.0 had read from Docker and not sent yet when it was
/// stopped: systemd 257 killed it at once (hsm-vector.service, ExecStop).
const IN_FLIGHT_MS: i64 = 2_000;

fn unix_ms(time: SystemTime) -> i64 {
    time.duration_since(std::time::UNIX_EPOCH)
        .map_or(0, |d| i64::try_from(d.as_millis()).unwrap_or(i64::MAX))
}

fn not_found(path: &Path) -> bool {
    matches!(std::fs::symlink_metadata(path), Err(error) if error.kind() == io::ErrorKind::NotFound)
}
