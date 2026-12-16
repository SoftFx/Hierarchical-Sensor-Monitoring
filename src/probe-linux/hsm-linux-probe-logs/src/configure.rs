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

use std::collections::{BTreeMap, BTreeSet};
use std::time::{Duration, Instant};

use serde_json::Value;

use crate::additional::{self, Handover, Product, Served};
use crate::apply::{Applier, ApplyReport, FileOutcome, StateFs, Validator, VectorOutcome};
use crate::host_config::HostConfiguration;
use crate::metrics::MetricsSource;
use crate::policy::Policy;
use crate::report::problem_of;
use crate::service::VectorService;
use crate::status::{AdditionalStatus, ConfigurationStatus, NotRead, Status};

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
    /// What the claims of the configuration in effect report ([`crate::claims`]), decided with it.
    claims: Claims,
    /// The files of container sources Vector refused (#2118): file -> (the version sent, the
    /// version Vector keeps of it, if any). While that version is sent, the claims follow the
    /// file in effect: the kept version's spec when it is known
    /// ([`InEffect::containers_applied`]), otherwise the source counts as not applied, so other
    /// sources read its containers too (read twice, never by nobody; the file is `not applied`
    /// with Vector's reason).
    refused_containers: BTreeMap<String, (String, Option<String>)>,
    /// The container sources' files as last applied: file -> (version, spec as Vector got it,
    /// with what the claims left out), so the claims can follow a version Vector keeps.
    containers_applied: BTreeMap<String, (String, Value)>,
}

/// What the claims of a configuration report.
#[derive(Clone, Debug, Default)]
struct Claims {
    /// The sources that leave containers out because another product's source reads them.
    not_read: Vec<NotRead>,
    /// The sources that read containers another source reads too, rather than lose them.
    read_twice: Vec<NotRead>,
}

impl InEffect {
    /// The sources of the configuration in effect that leave containers out because another
    /// product's source reads them ([`crate::claims`]), for the status.
    pub fn claims_not_read(&self) -> Vec<NotRead> {
        if self.applied.is_none() {
            return Vec::new();
        }
        self.claims.not_read.clone()
    }

    /// The sources of the configuration in effect that read containers another source reads too,
    /// because leaving them out could lose them ([`crate::claims::Decided::read_twice`]).
    pub fn claims_read_twice(&self) -> Vec<NotRead> {
        if self.applied.is_none() {
            return Vec::new();
        }
        self.claims.read_twice.clone()
    }

    /// Of the container sources' files Vector refused in the version sent now (`raw`: every file
    /// as handed over), the spec of the version it keeps where it is known, and the files whose
    /// source runs nothing known here.
    fn containers_in_effect(
        &self,
        raw: &BTreeMap<String, (String, Value)>,
    ) -> (BTreeMap<String, Value>, BTreeSet<String>) {
        let mut kept = BTreeMap::new();
        let mut unknown = BTreeSet::new();
        for (name, (sent, kept_version)) in &self.refused_containers {
            if raw.get(name).map(|(version, _)| version) != Some(sent) {
                continue;
            }
            match kept_version.as_ref().and_then(|k| {
                self.containers_applied
                    .get(name)
                    .filter(|(version, _)| version == k)
            }) {
                Some((_, spec)) => {
                    kept.insert(name.clone(), spec.clone());
                }
                None => {
                    unknown.insert(name.clone());
                }
            }
        }
        (kept, unknown)
    }

    /// `own` with `products` beside it ([`additional::merge_with`]), every container read once
    /// as the files are in effect here: a source is taken as applied unless its file is refused
    /// by the helper's own checks under `policy`; a container source's file Vector refused counts
    /// as the version Vector keeps of it (its spec as last applied, which the claims cannot
    /// change), or as not applied when that is not known (review of 5f0d60b4f, point 1). A file
    /// the claims would make refused stays as handed over and its sources read twice instead
    /// (point 2).
    fn merged(
        &self,
        own: &HostConfiguration,
        products: &[&Product],
        policy: &Policy,
    ) -> (HostConfiguration, Vec<additional::Refused>, Claims) {
        let raw = raw_files(own, products);
        let (kept, unknown) = self.containers_in_effect(&raw);
        let (decided, refused) = additional::merge_with(own, products, &|view| {
            let mut here = additional::Here::default();
            for file in &mut view.files {
                if let Some(spec) = kept.get(&file.name) {
                    file.spec = spec.clone();
                    here.fixed.extend(source_ids(spec));
                } else if unknown.contains(&file.name)
                    || crate::schema::render(&file.spec, policy).is_err()
                {
                    here.not_applied.extend(source_ids(&file.spec));
                }
            }
            crate::claims::follow_modules(view, &here.fixed);
            here
        });
        let crate::claims::Decided {
            mut configuration,
            mut not_read,
            mut read_twice,
        } = decided;
        for name in &unknown {
            let (Some((_, spec)), Some((_, Some(version)))) =
                (raw.get(name), self.refused_containers.get(name))
            else {
                continue;
            };
            // After a start of the agent: what the version Vector keeps reads is not known here.
            for source in source_ids(spec) {
                read_twice.push(NotRead {
                    source,
                    container: None,
                    detail: format!(
                        "Vector refuses this source's new configuration and keeps {version} of it, \
                         applied before the agent started: the containers that one reads may be \
                         read by other sources too"
                    ),
                });
            }
        }
        let mut reverted = BTreeSet::new();
        for file in &mut configuration.files {
            let Some((_, handed)) = raw.get(&file.name) else {
                continue;
            };
            if kept.contains_key(&file.name) {
                // Vector refuses this version anyway: it is sent as handed over.
                file.spec = handed.clone();
                continue;
            }
            if file.spec == *handed {
                continue;
            }
            let Err(reason) = crate::schema::render(&file.spec, policy) else {
                continue;
            };
            if crate::schema::render(handed, policy).is_err() {
                continue;
            }
            for id in changed_sources(handed, &file.spec) {
                read_twice.push(NotRead {
                    source: id.clone(),
                    container: None,
                    detail: format!(
                        "containers other sources read are read here too: leaving them out would make this source's file refused ({reason})"
                    ),
                });
                reverted.insert(id);
            }
            file.spec = handed.clone();
        }
        not_read.retain(|entry| !reverted.contains(&entry.source));
        (
            configuration,
            refused,
            Claims {
                not_read,
                read_twice,
            },
        )
    }

    /// After an apply of `applied` (`raw`: its files as handed over): a container source's file
    /// Vector refused is remembered with the version it keeps, if any; one applied is
    /// remembered as in effect. True when that changed how the claims see the files.
    fn note_refused_containers(
        &mut self,
        raw: &BTreeMap<String, (String, Value)>,
        applied: &HostConfiguration,
        report: &ApplyReport,
    ) -> bool {
        let before = self.containers_in_effect(raw);
        // A refused reload or a failed apply refuses every change at once: not the file's own.
        let vector_ran = vector_refused(report).is_none();
        for (name, (sent, spec)) in raw {
            if !has_container_source(spec) {
                continue;
            }
            match report.files.get(name) {
                Some(FileOutcome::Refused { version, kept, .. })
                    if vector_ran && version == sent =>
                {
                    self.refused_containers
                        .insert(name.clone(), (version.clone(), kept.clone()));
                }
                Some(FileOutcome::Applied { version }) if version == sent => {
                    self.refused_containers.remove(name);
                    let spec = applied.files.iter().find(|file| file.name == *name);
                    if let Some(spec) = spec.map(|file| file.spec.clone()) {
                        self.containers_applied
                            .insert(name.clone(), (version.clone(), spec));
                    }
                }
                _ => {}
            }
        }
        self.refused_containers
            .retain(|name, (sent, _)| raw.get(name).is_some_and(|(version, _)| version == sent));
        self.containers_applied
            .retain(|name, _| raw.contains_key(name));
        self.containers_in_effect(raw) != before
    }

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
        let (handover, served) = self.read_additional(additional, status);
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
                let own_missing = own.is_none() && self.own_last.is_none();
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
                                && mono.saturating_duration_since(*at) < retry_period =>
                        {
                            self.last_good(p)
                        }
                        _ => Some(Wanted {
                            product: p.clone(),
                            last_good: false,
                        }),
                    })
                    .collect();
                let (configuration, refused, _) = self.merged(&own, &products_of(&wanted), policy);
                merge_refused = refused;
                let due = match &self.applied {
                    None => true,
                    Some((last, last_policy, report, at)) => {
                        *last != configuration
                            || last_policy != policy
                            || (report.retry_wanted()
                                && mono.saturating_duration_since(*at) >= retry_period)
                            // The `local` folder changed (#2118 part 8): judged again.
                            || report.local_changed(&applier.layout.local_dir())
                    }
                };
                if due {
                    let (mut configuration, mut report, mut claims) = self.apply_products(
                        applier,
                        &own,
                        wanted.clone(),
                        configuration,
                        &served,
                        policy,
                        mono,
                        notes,
                    );
                    // A container source's file Vector refused: the claims follow the version it
                    // keeps, at once (#2118).
                    let raw = raw_files(&own, &products_of(&wanted));
                    if self.note_refused_containers(&raw, &configuration, &report) {
                        let (again, _, _) = self.merged(&own, &products_of(&wanted), policy);
                        if again != configuration {
                            notes.extend(report.checkpoint_notes());
                            (configuration, report, claims) = self.apply_products(
                                applier, &own, wanted, again, &served, policy, mono, notes,
                            );
                            self.note_refused_containers(&raw, &configuration, &report);
                        }
                    }
                    self.claims = claims;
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
    /// the pass: the last one read stays in effect, and with none (the agent just started) the
    /// tagged read positions are left alone.
    fn read_additional(
        &mut self,
        read: Result<Option<Handover>, String>,
        status: &mut Status,
    ) -> (Handover, Served) {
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
    ) -> (HostConfiguration, ApplyReport, Claims)
    where
        V: Validator,
        S: VectorService,
        M: MetricsSource,
        L: StateFs + Clone,
    {
        let (_, _, claims) = self.merged(own, &products_of(&wanted), policy);
        let report = applier.apply_with(&configuration, served, policy);
        let changed: Vec<Product> = wanted
            .iter()
            .filter(|w| self.additional_good.get(&w.product.tag) != Some(&w.product.configuration))
            .map(|w| w.product.clone())
            .collect();
        let (configuration, report, applied, claims) = match vector_refused(&report) {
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
                let (mut in_effect, _, mut in_effect_claims) =
                    self.merged(own, &products_of(&current), policy);
                let mut last = applier.apply_with(&in_effect, served, policy);
                if vector_refused(&last).is_some() {
                    // The set fails without them too: the fault is not theirs.
                    (configuration, report, wanted, claims)
                } else if let [only] = changed.as_slice() {
                    self.hold(only, &reason, mono);
                    (in_effect, last, current, in_effect_claims)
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
                        let (with, _, with_claims) =
                            self.merged(own, &products_of(&candidate), policy);
                        let attempt = applier.apply_with(&with, served, policy);
                        match vector_refused(&attempt) {
                            None => {
                                current = candidate;
                                in_effect = with;
                                in_effect_claims = with_claims;
                                // The read positions the apply it follows removed are logged.
                                notes.extend(last.checkpoint_notes());
                                last = attempt;
                            }
                            Some(why) => self.hold(product, &why, mono),
                        }
                    }
                    (in_effect, last, current, in_effect_claims)
                }
            }
            _ => (configuration, report, wanted, claims),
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
        // Products the agent no longer hands over are forgotten.
        if let Some(tags) = &served.tags {
            self.additional_good.retain(|tag, _| tags.contains_key(tag));
            self.additional_held.retain(|tag, _| tags.contains_key(tag));
        }
        (configuration, report, claims)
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

/// Every file of `own` and of `products` as handed over: name -> (version, spec).
fn raw_files(own: &HostConfiguration, products: &[&Product]) -> BTreeMap<String, (String, Value)> {
    let mut raw = BTreeMap::new();
    for file in own
        .files
        .iter()
        .chain(products.iter().flat_map(|p| p.configuration.files.iter()))
    {
        raw.entry(file.name.clone())
            .or_insert_with(|| (file.version.clone(), file.spec.clone()));
    }
    raw
}

/// The sources of a file the claims changed.
fn changed_sources(handed: &Value, claimed: &Value) -> Vec<String> {
    source_ids(claimed)
        .into_iter()
        .filter(|id| handed["sources"].get(id) != claimed["sources"].get(id))
        .collect()
}

/// The ids of the sources of one file's spec.
fn source_ids(spec: &Value) -> Vec<String> {
    spec.get("sources")
        .and_then(Value::as_object)
        .map(|sources| sources.keys().cloned().collect())
        .unwrap_or_default()
}

/// Whether one file's spec has a container source.
fn has_container_source(spec: &Value) -> bool {
    spec.get("sources")
        .and_then(Value::as_object)
        .is_some_and(|sources| {
            sources
                .values()
                .any(|source| source.get("type").and_then(Value::as_str) == Some("docker_logs"))
        })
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
