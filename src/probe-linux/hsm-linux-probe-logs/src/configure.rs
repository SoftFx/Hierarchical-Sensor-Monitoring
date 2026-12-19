//! The configuration step of a pass, the same on both agents (#2118 parts 6c and 6c-2): the own
//! host configuration with the additional products' beside it ([`crate::additional`]) applied
//! through the one [`Applier`], with what Vector does not run with held. The Linux helper
//! (`crate::helper`) and the Windows agent (`crate::win::agent`) read the two handovers their own
//! way and hand them here; everything after the reading is this one implementation.
//!
//! * A product refused alone (a file the policy or `vector validate` refuses, a name without its
//!   tag, a clash with the own configuration) never holds the own configuration or another
//!   product back.
//! * When Vector will not run with the whole set and a product's configuration is new or changed,
//!   the set is applied again without it (its last good configuration instead); if that runs, the
//!   product is held with why, until it changes or the retry period has passed. When several
//!   changed in one pass (every product after the agent starts: what ran is known only in
//!   memory), each is added back alone, one apply per product, and only those Vector does not run
//!   with are held.
//! * A missing own handover leaves the own files as the last apply had them; the additional
//!   products are still added and removed beside them.
//! * Read positions: an own source's follow the own `knownSources`, a tagged one's its product
//!   ([`Served`]); while the products' handover cannot be read, no tagged folder is touched.

use std::collections::BTreeMap;
use std::time::{Duration, Instant};

use crate::additional::{self, Handover, Product, Served};
use crate::apply::{self, Applier, ApplyReport, FileOutcome, StateFs, Validator, VectorOutcome};
use crate::claims::{self, Said};
use crate::host_config::HostConfiguration;
use crate::metrics::MetricsSource;
use crate::policy::Policy;
use crate::report::problem_of;
use crate::service::VectorService;
use crate::status::{AdditionalStatus, ConfigurationStatus, Status};

/// What one pass hands the step.
pub struct Inputs<'a> {
    /// The host's policy; `None`: none good, nothing is applied.
    pub policy: Option<&'a Policy>,
    /// The own handover: `Ok(None)` when there is none (yet, or its file was removed).
    pub own: Result<Option<HostConfiguration>, String>,
    /// The additional products' handover: `Ok(None)` when there is none (no other product).
    pub additional: Result<Option<Handover>, String>,
    /// How often a configuration not fully applied, or a product held, is tried again.
    pub retry_period: Duration,
    pub mono: Instant,
}

/// What is in effect between passes: the configuration applied last (the own one with the
/// additional products' beside it), and what is known of each product.
#[derive(Default)]
pub struct InEffect {
    /// The configuration applied last, the policy it was applied within, and what came of it.
    pub applied: Option<(HostConfiguration, Policy, ApplyReport, Instant)>,
    /// The last apply was made without an own configuration (none handed over yet, only
    /// additional products'): nothing is reported for the own product.
    own_missing: bool,
    /// The own configuration the last apply was given: while the own handover is missing it is
    /// applied as it was, so the own files stay as they are and only the additional products
    /// change.
    own_last: Option<HostConfiguration>,
    /// The additional products' handover as last read: kept while the file cannot be read, so
    /// what is in effect for them stays.
    additional: Option<Handover>,
    /// Each additional product's configuration as in effect after the last apply Vector ran.
    additional_good: BTreeMap<String, HostConfiguration>,
    /// The additional configurations left out because Vector did not run with them (a refused
    /// reload, or logins that broke the set), with why and when: not tried again until they
    /// change or the retry period has passed, so they never hold the own product back.
    additional_held: BTreeMap<String, (HostConfiguration, String, Instant)>,
    /// What the container sources in effect say of one another, after the last apply.
    pub claims: Said,
}

impl InEffect {
    /// The step: apply when something changed (or a retry is due), sweep the read positions of
    /// sources that are gone, and write the own product's and each additional product's state
    /// into `status`. `for_host`: what of a configuration is this host's (the sources marked for
    /// another host left out, and on Linux the containers held). `notes`: what the agent's log
    /// keeps (each read-position folder removed). True when it applied.
    pub fn step<V, S, M, L>(
        &mut self,
        applier: &mut Applier<V, S, M, L>,
        inputs: Inputs<'_>,
        for_host: &dyn Fn(&HostConfiguration) -> HostConfiguration,
        status: &mut Status,
        notes: &mut Vec<String>,
    ) -> bool
    where
        V: Validator,
        S: VectorService,
        M: MetricsSource,
        L: StateFs + Clone,
    {
        let Inputs {
            policy,
            own,
            additional,
            retry_period,
            mono,
        } = inputs;
        let (handover, served) = self.read_additional(additional, applier, status);
        let mut applied_now = false;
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
        match (policy, own) {
            (None, _) => {}
            (Some(policy), Ok(own))
                if own.is_some() || !handover.products.is_empty() || shipped_additional =>
            {
                // Missing: the own configuration as the last apply had it (none before any).
                if own.is_none() && self.own_last.is_none() {
                    // The agent just started: what it applied before is on disk.
                    self.own_last = applier.products_in_effect().remove(&None);
                }
                let own_missing = own.is_none() && self.own_last.is_none();
                let own = match own {
                    Some(own) => for_host(&own),
                    None => self.own_last.as_ref().map(for_host).unwrap_or_default(),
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
                                && mono.saturating_duration_since(*at) < retry_period =>
                        {
                            self.last_good(p).map(|mut good| {
                                // Its containers may have been made again since.
                                let configuration = &mut good.product.configuration;
                                *configuration = for_host(configuration);
                                good
                            })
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
                            || applier.containers.due()
                            || last_policy != policy
                            || (report.retry_wanted()
                                && mono.saturating_duration_since(*at) >= retry_period)
                            // The `local` folder changed (#2118 part 8): judged again.
                            || report.local_changed(&applier.layout.local_dir())
                    }
                };
                if due {
                    let (configuration, mut report) = self.apply_products(
                        applier,
                        &own,
                        wanted,
                        configuration,
                        &served,
                        policy,
                        mono,
                        notes,
                    );
                    self.mark_held(&mut report);
                    self.claims = claims::said(
                        report.in_effect.values(),
                        &additional::product_names(&handover),
                    );
                    // Each read-position folder removed goes to the log (#2102).
                    notes.extend(report.checkpoint_notes());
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
            (applied_now, policy, &mut self.applied)
        {
            notes.extend(applier.sweep_checkpoints(configuration, report));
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
        applied_now
    }

    /// The additional products' handover and what the sweep knows of them. No file: no
    /// additional product (their read positions go). A file that cannot be read is a problem of
    /// the pass: the last one read stays in effect; with none (the agent just started) what is in
    /// effect on disk does, and the tagged read positions are left alone.
    fn read_additional<V, S, M, L>(
        &mut self,
        read: Result<Option<Handover>, String>,
        applier: &Applier<V, S, M, L>,
        status: &mut Status,
    ) -> (Handover, Served)
    where
        V: Validator,
        S: VectorService,
        M: MetricsSource,
        L: StateFs + Clone,
    {
        match read {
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
                    None => {
                        let products = applier
                            .products_in_effect()
                            .into_iter()
                            .filter_map(|(tag, configuration)| {
                                let tag = tag?;
                                let product = tag.clone();
                                Some(Product {
                                    tag,
                                    product,
                                    configuration,
                                })
                            })
                            .collect();
                        let handover = Handover {
                            products,
                            ..Handover::default()
                        };
                        (handover, Served::default())
                    }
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

    /// The files of a held product's configuration are not in effect as sent: the report says so,
    /// and its sources are the ones sent.
    fn mark_held(&self, report: &mut ApplyReport) {
        let of = |name: &str, tag: &str| additional::tag_of_name(name) == Some(tag);
        for (tag, (configuration, why, _)) in &self.additional_held {
            report.sources.retain(|id, _| !of(id, tag));
            for (name, outcome) in &mut report.files {
                if let (true, FileOutcome::Applied { version }) = (of(name, tag), &*outcome) {
                    if !configuration.files.iter().any(|file| file.name == *name) {
                        *outcome = FileOutcome::RemovalRefused {
                            version: version.clone(),
                            reason: why.clone(),
                        };
                    }
                }
            }
            for file in &configuration.files {
                let kept = match report.files.get(&file.name) {
                    Some(FileOutcome::Applied { version }) if *version == file.version => continue,
                    Some(FileOutcome::Applied { version }) => Some(version.clone()),
                    _ => None,
                };
                let refused = FileOutcome::Refused {
                    version: file.version.clone(),
                    reason: why.clone(),
                    kept,
                };
                report.files.insert(file.name.clone(), refused);
            }
            report.sources.extend(apply::sources_of(configuration));
        }
    }

    /// Apply `configuration` (`own` with `wanted` beside it). When Vector does not run with it (a
    /// refused reload or start) and an additional configuration is new or changed since the last
    /// apply Vector ran with, the set with their last good configurations instead (none: without
    /// them) is applied; when Vector runs with that, the one changed product is held with why, or,
    /// when several changed, each is added back alone and only those Vector does not run with are
    /// held. The own product goes on either way.
    /// Returns what is in effect and its report.
    #[allow(clippy::too_many_arguments)]
    fn apply_products<V, S, M, L>(
        &mut self,
        applier: &mut Applier<V, S, M, L>,
        own: &HostConfiguration,
        wanted: Vec<Wanted>,
        configuration: HostConfiguration,
        served: &Served,
        policy: &Policy,
        mono: Instant,
        notes: &mut Vec<String>,
    ) -> (HostConfiguration, ApplyReport)
    where
        V: Validator,
        S: VectorService,
        M: MetricsSource,
        L: StateFs + Clone,
    {
        let report = applier.apply_with(&configuration, served, policy);
        let changed: Vec<Product> = wanted
            .iter()
            .filter(|w| self.additional_good.get(&w.product.tag) != Some(&w.product.configuration))
            .map(|w| w.product.clone())
            .collect();
        let (configuration, report, applied) = match vector_refused(&report) {
            Some(reason) if !changed.is_empty() && !held_by_local(&report) => {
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
                // Until every product is back (#2102: one left out for now is no product that is
                // gone), no additional product's read positions go: the next pass sweeps them.
                let unswept = Served::default();
                let mut last = applier.apply_with(&in_effect, &unswept, policy);
                if vector_refused(&last).is_some() || held_by_local(&last) {
                    // The set fails without them too: the fault is not theirs.
                    (configuration, report, wanted)
                } else if let [only] = changed.as_slice() {
                    self.hold(only, &reason, mono);
                    (in_effect, last, current)
                } else {
                    // Several changed (every product after the agent starts): each is added back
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
                        let attempt = applier.apply_with(&with, &unswept, policy);
                        match vector_refused(&attempt) {
                            None => {
                                current = candidate;
                                in_effect = with;
                                // The read positions the apply it follows removed are logged.
                                notes.extend(last.checkpoint_notes());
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
        if vector_refused(&report).is_none() && !held_by_local(&report) {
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
                    // Vector ran with all of it only when nothing of it was refused; else what is
                    // in effect of it is the good one, as it is.
                    let tag = &product.tag;
                    let good = if report.part(Some(tag)).complete() {
                        Some(product.configuration.clone())
                    } else {
                        applier.products_in_effect().remove(&Some(tag.clone()))
                    };
                    match good {
                        Some(good) => self.additional_good.insert(tag.clone(), good),
                        None => self.additional_good.remove(tag),
                    };
                }
            }
        }
        // Products the agent no longer hands over are forgotten.
        if let Some(tags) = &served.tags {
            self.additional_good.retain(|tag, _| tags.contains_key(tag));
            self.additional_held.retain(|tag, _| tags.contains_key(tag));
        }
        (configuration, report)
    }

    /// The state of each additional product handed over, by tag (an entry without a valid tag
    /// by its product's name).
    fn additional_states(
        &self,
        handover: &Handover,
        merge_refused: &[additional::Refused],
    ) -> BTreeMap<String, AdditionalStatus> {
        let mut states = BTreeMap::new();
        let report = self.applied.as_ref().map(|(_, _, report, _)| report);
        for product in &handover.products {
            let version = Some(product.configuration.version.clone()).filter(|v| !v.is_empty());
            let refused = merge_refused
                .iter()
                .find(|r| r.tag == product.tag)
                .map(|r| r.reason.clone())
                .or_else(|| {
                    let (_, why, _) = self.additional_held.get(&product.tag)?;
                    Some(match self.additional_good.get(&product.tag) {
                        Some(good) if good.version.is_empty() => {
                            format!("{why}; its files in effect stay")
                        }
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

/// Whether the `local` folder held the apply: what it aimed at was not tried, so it neither ran nor
/// was refused.
fn held_by_local(report: &ApplyReport) -> bool {
    report
        .local
        .as_ref()
        .is_some_and(|local| local.error.is_some())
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
