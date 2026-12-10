//! One pass of the helper: read what Vector failed to read since the last pass (and hold the
//! containers whose log Docker cannot read, `crate::containers`), apply the host configuration
//! when it changed, survey the log files, track the lag, run the deletion rule when it is due, read
//! Vector's metrics, and build the status the probe posts.

use std::collections::BTreeMap;
use std::io;
use std::path::{Path, PathBuf};
use std::time::{Duration, Instant, SystemTime};

use crate::additional::{self, Handover, Product, Served};
use crate::apply::{policies_of, Applier, ApplyReport, StateFs, Validator, VectorOutcome};
use crate::containers::{ContainerGuard, DEFAULT_DOCKER_ROOT, STATE_FILE as HELD_CONTAINERS};
use crate::deletion::{Deleter, PassReport};
use crate::files::Survey;
use crate::host_config::{this_host_names, HostConfiguration, SourcePolicy};
use crate::metrics::MetricsSource;
use crate::policy::{Policy, HELPER_DROP_IN, VECTOR_DROP_IN};
pub use crate::report::LagTracker;
use crate::report::{
    mark_not_read, pass_problems, problem_of, source_states, Counter, DeletionTotals, NotReadJudge,
    PassReadErrors, ReadErrorTracker,
};
use crate::service::{VectorService, HELPER_UNIT, UNIT as VECTOR_UNIT};
use crate::status::{AdditionalStatus, ConfigurationStatus, Status, VectorStatus};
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
    /// The configuration applied last (the own one with the additional products' beside it), the
    /// policy it was applied within, and what came of it.
    applied: Option<(HostConfiguration, Policy, ApplyReport, Instant)>,
    /// The last apply was made without an own configuration (the probe has handed none over yet,
    /// only additional products'): nothing is reported for the own product.
    own_missing: bool,
    /// The own configuration the last apply was given: while the own handover is missing it is
    /// applied as it was, so the own files stay as they are (as before part 6c) and only the
    /// additional products change.
    own_last: Option<HostConfiguration>,
    /// The additional products' handover as last read (#2118 part 6c): kept while the file cannot
    /// be read, so what is in effect for them stays.
    additional: Option<Handover>,
    /// Each additional product's configuration as in effect after the last apply Vector ran.
    additional_good: BTreeMap<String, HostConfiguration>,
    /// The additional configurations left out because Vector did not run with them (a refused
    /// reload, or logins that broke the set), with why and when: not tried again until they
    /// change or the retry period has passed, so they never hold the own product back.
    additional_held: BTreeMap<String, (HostConfiguration, String, Instant)>,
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
            applied: None,
            own_missing: false,
            own_last: None,
            additional: None,
            additional_good: BTreeMap::new(),
            additional_held: BTreeMap::new(),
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
        // 6c). A product refused alone never holds the own configuration or another product back.
        let (handover, served) = self.read_additional(status);
        let mut applied_now = false;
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
        let shipped_additional = !self.additional_good.is_empty()
            || !self.additional_held.is_empty()
            || self
                .applied
                .as_ref()
                .is_some_and(|(configuration, _, _, _)| {
                    configuration
                        .files
                        .iter()
                        .any(|file| additional::tag_of_name(&file.name).is_some())
                });
        let mut merge_refused = Vec::new();
        match (&policy, own) {
            (None, _) => {}
            (Some(policy), Ok(own))
                if own.is_some() || !handover.products.is_empty() || shipped_additional =>
            {
                // Missing: the own configuration as the last apply had it (none before any).
                let own_missing = own.is_none() && self.own_last.is_none();
                // The sources marked for another host are left out before anything else sees the
                // configuration (#2118, part 4): apply, deletion, the status and the sensors all
                // see the same set. A host whose names cannot be read has none, so every marked
                // source is left out (`HostConfiguration::for_host`).
                let names = self.host_names.clone().unwrap_or_else(this_host_names);
                let containers = &self.containers;
                let for_host =
                    |c: &HostConfiguration| containers.exclude_in(&c.for_host(&names), now_ms);
                let own = match own {
                    Some(own) => for_host(&own),
                    None => self.own_last.clone().unwrap_or_default(),
                };
                let products: Vec<Product> = handover
                    .products
                    .iter()
                    .map(|p| Product {
                        configuration: for_host(&p.configuration),
                        ..p.clone()
                    })
                    .collect();
                // A configuration Vector did not run with waits until it changes or its retry is
                // due; meanwhile the product's last good one stays in effect (none: it is left out).
                let wanted: Vec<Wanted> = products
                    .iter()
                    .filter_map(|p| match self.additional_held.get(&p.tag) {
                        Some((held, _, at))
                            if *held == p.configuration
                                && mono.saturating_duration_since(*at)
                                    < self.settings.retry_period =>
                        {
                            self.last_good(p)
                        }
                        _ => Some(Wanted {
                            product: p.clone(),
                            last_good: false,
                        }),
                    })
                    .collect();
                let (configuration, refused) = additional::merge(&own, &products_of(&wanted));
                merge_refused = refused;
                let due = match &self.applied {
                    None => true,
                    Some((last, last_policy, report, at)) => {
                        *last != configuration
                            || last_policy != policy
                            || (report.retry_wanted()
                                && mono.saturating_duration_since(*at)
                                    >= self.settings.retry_period)
                            // The `local` folder changed (#2118 part 8): judged again.
                            || report.local_changed(&self.applier.layout.local_dir())
                    }
                };
                if due {
                    let (configuration, report) =
                        self.apply_products(&own, wanted, configuration, &served, policy, mono);
                    // Each read-position folder removed goes to the journal (#2102).
                    self.notes.extend(report.checkpoint_notes());
                    self.applied = Some((configuration, policy.clone(), report, mono));
                    self.own_missing = own_missing;
                    if !own_missing {
                        self.own_last = Some(own);
                    }
                    applied_now = true;
                }
            }
            (Some(_), Ok(_)) => {
                // No configuration yet: nothing is shipped; Vector is left as it is.
            }
            (Some(_), Err(error)) => {
                status.handover = Some(error.clone());
                status.problems.push(error);
            }
        }
        // The products served now decide what the sweeps keep, applied or not (a refused entry
        // that went, a handover that could not be read).
        if let Some((_, _, report, _)) = &mut self.applied {
            report.additional = served;
        }
        // A pass that did not apply sweeps again (#2102): Vector may write the checkpoints of a
        // dropped source after the apply's sweep. Logged only when something is removed.
        if let (false, Some(_), Some((configuration, _, report, _))) =
            (applied_now, &policy, &mut self.applied)
        {
            self.notes
                .extend(self.applier.sweep_checkpoints(configuration, report));
        }
        if let Some((configuration, _, report, _)) = &self.applied {
            if !self.own_missing {
                // The own product's part only: an additional product refused is its own report's.
                let own = report.part(None);
                status.configuration = Some(ConfigurationStatus {
                    version: configuration.version.clone(),
                    complete: own.complete(),
                    problem: problem_of(&own),
                });
            }
            status.local.clone_from(&report.local);
            status
                .problems
                .extend(report.checkpoint_problems.iter().cloned());
        }
        status.additional = self.additional_states(&handover, &merge_refused);
        let policies: Vec<SourcePolicy> = self
            .applied
            .as_ref()
            .map(|(configuration, _, _, _)| policies_of(configuration))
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
            self.applied.as_ref().map(|(_, _, report, _)| report),
            &sources,
            &policies,
            &survey,
            self.deletion.as_ref().map(|(report, _)| report),
        );

        // 6. What Vector does not read: the containers held, and the sources it reported read
        // errors for (#2101).
        let mut not_read = self.containers.not_read(now_ms);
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

impl<V: Validator, S: VectorService, M: MetricsSource> Helper<V, S, M> {
    /// The additional products' handover (#2118 part 6c) and what the sweep knows of them. No
    /// file: no additional product (their read positions go). A file that cannot be read is a
    /// problem of the pass: the last one read stays in effect, and with none (the helper just
    /// started) the tagged read positions are left alone.
    fn read_additional(&mut self, status: &mut Status) -> (Handover, Served) {
        let path = self
            .settings
            .host_configuration
            .with_file_name(additional::FILE_NAME);
        match additional::read_from(&path, &self.settings.owners) {
            Ok(handover) => {
                let handover = handover.unwrap_or_default();
                let served = Served::of(&handover);
                self.additional = Some(handover.clone());
                (handover, served)
            }
            Err(error) => {
                let problem = format!("additional products: {error}; what is in effect stays");
                status.additional_handover = Some(problem.clone());
                status.problems.push(problem);
                match &self.additional {
                    Some(handover) => (handover.clone(), Served::of(handover)),
                    None => (Handover::default(), Served::default()),
                }
            }
        }
    }

    /// A held product's last good configuration, to keep in effect while it waits; `None`: it
    /// never ran, so it is left out.
    fn last_good(&self, product: &Product) -> Option<Wanted> {
        self.additional_good.get(&product.tag).map(|good| Wanted {
            product: Product {
                configuration: good.clone(),
                ..product.clone()
            },
            last_good: true,
        })
    }

    /// Hold `product`'s configuration: Vector did not run with it (`reason`).
    fn hold(&mut self, product: &Product, reason: &str, mono: Instant) {
        let why =
            format!("left out: Vector did not run with it beside the other products: {reason}");
        self.additional_held.insert(
            product.tag.clone(),
            (product.configuration.clone(), why, mono),
        );
    }

    /// Apply `configuration` (`own` with `wanted` beside it). When Vector does not run with it (a
    /// refused reload or start, or logins that break the set) and an additional configuration
    /// is new or changed since the last apply Vector ran with, the set with their last good
    /// configurations instead (none: without them) is applied; when Vector runs with that, the
    /// one changed product is held with why, or, when several changed, each is added back alone
    /// and only those Vector does not run with are held. The own product goes on either way.
    /// Returns what is in effect and its report.
    fn apply_products(
        &mut self,
        own: &HostConfiguration,
        wanted: Vec<Wanted>,
        configuration: HostConfiguration,
        served: &Served,
        policy: &Policy,
        mono: Instant,
    ) -> (HostConfiguration, ApplyReport) {
        let report = self.applier.apply_with(&configuration, served, policy);
        let changed: Vec<Product> = wanted
            .iter()
            .filter(|w| self.additional_good.get(&w.product.tag) != Some(&w.product.configuration))
            .map(|w| w.product.clone())
            .collect();
        let (configuration, report, applied) = match vector_refused(&report) {
            Some(reason) if !changed.is_empty() => {
                // The set with the changed products' last good configurations instead (none:
                // without them).
                let mut current: Vec<Wanted> = wanted
                    .iter()
                    .filter_map(|w| {
                        if changed.iter().any(|c| c.tag == w.product.tag) {
                            self.last_good(&w.product)
                        } else {
                            Some(w.clone())
                        }
                    })
                    .collect();
                let (mut in_effect, _) = additional::merge(own, &products_of(&current));
                let mut last = self.applier.apply_with(&in_effect, served, policy);
                if vector_refused(&last).is_some() {
                    // The set fails without them too: the fault is not theirs.
                    (configuration, report, wanted)
                } else if let [only] = changed.as_slice() {
                    self.hold(only, &reason, mono);
                    (in_effect, last, current)
                } else {
                    // Several changed (every product after the helper starts): each is added back
                    // alone, and only those Vector does not run with are held, so one broken
                    // product never keeps the others out. One apply per changed product, at most
                    // as many as the keys file holds.
                    for product in &changed {
                        let mut candidate: Vec<Wanted> = current
                            .iter()
                            .filter(|w| w.product.tag != product.tag)
                            .cloned()
                            .collect();
                        candidate.push(Wanted {
                            product: product.clone(),
                            last_good: false,
                        });
                        let (with, _) = additional::merge(own, &products_of(&candidate));
                        let attempt = self.applier.apply_with(&with, served, policy);
                        match vector_refused(&attempt) {
                            None => {
                                current = candidate;
                                in_effect = with;
                                // The read positions the apply it follows removed are journalled.
                                self.notes.extend(last.checkpoint_notes());
                                last = attempt;
                            }
                            Some(why) => self.hold(product, &why, mono),
                        }
                    }
                    (in_effect, last, current)
                }
            }
            _ => (configuration, report, wanted),
        };
        if vector_refused(&report).is_none() {
            for wanted in &applied {
                let product = &wanted.product;
                let in_effect = configuration
                    .files
                    .iter()
                    .any(|f| additional::tag_of_name(&f.name) == Some(product.tag.as_str()))
                    || product.configuration.files.is_empty();
                if in_effect {
                    if !wanted.last_good {
                        self.additional_held.remove(&product.tag);
                    }
                    self.additional_good
                        .insert(product.tag.clone(), product.configuration.clone());
                }
            }
        }
        // Products the probe no longer hands over are forgotten.
        if let Some(tags) = &served.tags {
            self.additional_good.retain(|tag, _| tags.contains_key(tag));
            self.additional_held.retain(|tag, _| tags.contains_key(tag));
        }
        (configuration, report)
    }

    /// The state of each additional product the probe handed over, by tag (an entry without a
    /// valid tag by its product's name).
    fn additional_states(
        &self,
        handover: &Handover,
        merge_refused: &[additional::Refused],
    ) -> BTreeMap<String, AdditionalStatus> {
        let mut states = BTreeMap::new();
        let report = self.applied.as_ref().map(|(_, _, report, _)| report);
        for product in &handover.products {
            let version = Some(product.configuration.version.clone());
            let refused = merge_refused
                .iter()
                .find(|r| r.tag == product.tag)
                .map(|r| r.reason.clone())
                .or_else(|| {
                    let (_, why, _) = self.additional_held.get(&product.tag)?;
                    Some(match self.additional_good.get(&product.tag) {
                        Some(good) => format!("{why}; {} stays in effect", good.version),
                        None => why.clone(),
                    })
                });
            let (complete, problem) = match (refused, report) {
                (Some(reason), _) => (false, Some(reason)),
                (None, Some(report)) => {
                    let part = report.part(Some(&product.tag));
                    (part.complete(), problem_of(&part))
                }
                (None, None) => (false, Some("not applied yet".into())),
            };
            states.insert(
                product.tag.clone(),
                AdditionalStatus {
                    product: product.product.clone(),
                    version,
                    complete,
                    problem,
                },
            );
        }
        for refused in &handover.refused {
            let key = if additional::is_tag(&refused.tag) {
                refused.tag.clone()
            } else {
                refused.product.clone()
            };
            states.entry(key).or_insert_with(|| AdditionalStatus {
                product: refused.product.clone(),
                version: None,
                complete: false,
                problem: Some(format!("refused: {}", refused.reason)),
            });
        }
        states
    }
}

/// An additional product as it goes into an apply: the configuration handed over, or its last
/// good one while the handed one is held (`last_good`).
#[derive(Clone, Debug)]
struct Wanted {
    product: Product,
    last_good: bool,
}

fn products_of(wanted: &[Wanted]) -> Vec<&Product> {
    wanted.iter().map(|w| &w.product).collect()
}

/// Why Vector does not run with what an apply aimed at: a reload refused or a start that failed
/// (the files rolled back), or logins that break the set; `None` when it does.
fn vector_refused(report: &ApplyReport) -> Option<String> {
    match (&report.vector, &report.secrets) {
        (VectorOutcome::RolledBack { reason } | VectorOutcome::Failed { reason }, _) => {
            Some(reason.clone())
        }
        (_, Some(Err(reason))) => Some(format!("logins refused: {reason}")),
        _ => None,
    }
}

fn not_found(path: &Path) -> bool {
    matches!(std::fs::symlink_metadata(path), Err(error) if error.kind() == io::ErrorKind::NotFound)
}
