//! One pass of the helper: apply the host configuration when it changed, survey the log files,
//! track the lag, run the deletion rule when it is due, read Vector's metrics, and build the
//! status the probe posts.

use std::collections::{BTreeMap, HashMap};
use std::io;
use std::path::{Path, PathBuf};
use std::time::{Duration, Instant, SystemTime};

use crate::apply::{policies_of, Applier, ApplyReport, FileOutcome, Validator, VectorOutcome};
use crate::deletion::{Deleter, Kept, PassReport};
use crate::files::{Survey, Undelivered};
use crate::host_config::{HostConfiguration, SourcePolicy};
use crate::metrics::MetricsSource;
use crate::policy::{Policy, HELPER_DROP_IN, VECTOR_DROP_IN};
use crate::service::{VectorService, HELPER_UNIT, UNIT as VECTOR_UNIT};
use crate::status::{
    ConfigurationStatus, LagStatus, SourceState, SourceStatus, Status, VectorStatus,
};
use crate::topology::FileSource;
use crate::writers::FileId;

/// What the helper is told at start.
#[derive(Clone, Debug)]
pub struct Settings {
    /// The host configuration the probe writes.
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

/// How long the oldest undelivered lines of each file have waited: a file's lines that were
/// complete when it was first seen behind are "waiting since" then, until Vector's position passes
/// the end they had; then the next lines start a new wait.
#[derive(Debug, Default)]
pub struct LagTracker {
    waiting: HashMap<FileId, (Instant, u64)>,
}

impl LagTracker {
    pub fn update(&mut self, behind: &[Undelivered], now: Instant) -> LagStatus {
        let mut next = HashMap::new();
        let mut status = LagStatus::default();
        for file in behind {
            status.undelivered_bytes += file.end - file.position;
            let entry = match self.waiting.get(&file.id) {
                Some((since, target)) if file.position < *target => (*since, *target),
                _ => (now, file.end),
            };
            status.oldest_undelivered_secs = status
                .oldest_undelivered_secs
                .max(now.saturating_duration_since(entry.0).as_secs());
            next.insert(file.id, entry);
        }
        self.waiting = next;
        status
    }
}

/// Cumulative counters across Vector restarts.
#[derive(Debug, Default)]
struct Counter {
    last: Option<f64>,
    total: u64,
}

impl Counter {
    fn add(&mut self, now: f64) {
        let delta = match self.last {
            Some(last) if now >= last => now - last,
            // Vector restarted: its counter started again.
            Some(_) => now,
            // The first reading is the baseline.
            None => 0.0,
        };
        self.total = self.total.saturating_add(delta as u64);
        self.last = Some(now);
    }
}

pub struct Helper<V, S, M> {
    pub applier: Applier<V, S, M>,
    pub deleter: Deleter,
    pub settings: Settings,
    lag: LagTracker,
    errors: Counter,
    discarded: Counter,
    deleted_total: u64,
    /// The configuration applied last, the policy it was applied within, and what came of it.
    applied: Option<(HostConfiguration, Policy, ApplyReport, Instant)>,
    /// The last deletion pass and when it ran.
    deletion: Option<(PassReport, Instant)>,
    /// What deletion passes put back, for the log ([`Helper::take_notes`]).
    notes: Vec<String>,
}

impl<V: Validator, S: VectorService, M: MetricsSource> Helper<V, S, M> {
    pub fn new(applier: Applier<V, S, M>, deleter: Deleter, settings: Settings) -> Self {
        Self {
            applier,
            deleter,
            settings,
            lag: LagTracker::default(),
            errors: Counter::default(),
            discarded: Counter::default(),
            deleted_total: 0,
            applied: None,
            deletion: None,
            notes: Vec::new(),
        }
    }

    /// What the deletion passes since the last call put back, for the log.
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

        // 1. The configuration.
        match (
            &policy,
            HostConfiguration::read_from(&self.settings.host_configuration, &self.settings.owners),
        ) {
            (None, _) => {}
            (Some(policy), Ok(configuration)) => {
                let due = match &self.applied {
                    None => true,
                    Some((last, last_policy, report, at)) => {
                        *last != configuration
                            || last_policy != policy
                            || (!report.complete()
                                && mono.saturating_duration_since(*at)
                                    >= self.settings.retry_period)
                    }
                };
                if due {
                    let report = self.applier.apply(&configuration, policy);
                    self.applied = Some((configuration, policy.clone(), report, mono));
                }
            }
            (Some(_), Err(error)) if not_found(&self.settings.host_configuration) => {
                // No configuration yet: nothing is shipped; Vector is left as it is.
                let _ = error;
            }
            (Some(_), Err(error)) => {
                status.handover = Some(error.clone());
                status.problems.push(error);
            }
        }
        if let Some((configuration, _, report, _)) = &self.applied {
            status.configuration = Some(ConfigurationStatus {
                version: configuration.version.clone(),
                complete: report.complete(),
                problem: problem_of(report),
            });
        }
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
        status.lag = self.lag.update(&survey.undelivered(), mono);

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
            self.deleted_total += report.deleted.len() as u64;
            self.notes.extend(report.notes.iter().cloned());
            self.deletion = Some((report, mono));
        }
        if let Some((report, _)) = &self.deletion {
            status.problems.extend(
                report
                    .doubts
                    .iter()
                    .map(|doubt| format!("deletion skipped: {doubt}")),
            );
            status.problems.extend(report.hidden.iter().cloned());
        }
        status.deleted_total = self.deleted_total;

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
        status.sources = self.source_states(&sources, &policies);
    }

    fn source_states(
        &self,
        sources: &[FileSource],
        policies: &[SourcePolicy],
    ) -> BTreeMap<String, SourceStatus> {
        let mut states: BTreeMap<String, SourceStatus> = BTreeMap::new();
        let mut raise = |id: &str, state: SourceState, detail: Option<String>| {
            let entry = states.entry(id.to_string()).or_default();
            if entry.state.is_none_or(|current| state > current) {
                *entry = SourceStatus {
                    state: Some(state),
                    detail,
                };
            }
        };
        if let Some((_, _, report, _)) = &self.applied {
            for (id, file) in &report.sources {
                match report.files.get(file) {
                    Some(FileOutcome::Refused {
                        version, reason, ..
                    }) => raise(
                        id,
                        SourceState::NotApplied,
                        Some(format!("{file} {version}: {reason}")),
                    ),
                    _ => raise(id, SourceState::Ok, None),
                }
            }
        }
        for source in sources {
            raise(&source.id, SourceState::Ok, None);
            if let Some(why) = source.deletion_blockers.first() {
                raise(&source.id, SourceState::DeletionOff, Some(why.clone()));
            } else if !policies.iter().any(|policy| policy.id == source.id) {
                raise(
                    &source.id,
                    SourceState::DeletionOff,
                    Some("no retention from the server".into()),
                );
            }
        }
        if let Some((report, _)) = &self.deletion {
            for (id, path, kept) in &report.kept {
                let path = path.display().to_string();
                match kept {
                    Kept::LineTooLong => raise(id, SourceState::LineTooLong, Some(path)),
                    Kept::RepeatedFirstLine => {
                        raise(id, SourceState::RepeatedFirstLine, Some(path))
                    }
                    Kept::Error { message } => raise(id, SourceState::Error, Some(message.clone())),
                    _ => {}
                }
            }
        }
        states
    }
}

fn not_found(path: &Path) -> bool {
    matches!(std::fs::symlink_metadata(path), Err(error) if error.kind() == io::ErrorKind::NotFound)
}

fn problem_of(report: &ApplyReport) -> Option<String> {
    let mut problems = Vec::new();
    match &report.vector {
        VectorOutcome::RolledBack { reason } => problems.push(format!("rolled back: {reason}")),
        VectorOutcome::Failed { reason } => problems.push(format!("failed: {reason}")),
        VectorOutcome::Restarted => {
            problems.push("the reload was not confirmed; Vector was restarted".into())
        }
        _ => {}
    }
    if let Some(Err(reason)) = &report.secrets {
        problems.push(format!("logins refused: {reason}"));
    }
    for (name, outcome) in &report.files {
        match outcome {
            FileOutcome::Refused {
                version, reason, ..
            } => problems.push(format!("{name} {version} refused: {reason}")),
            FileOutcome::RemovalRefused { reason, .. } => {
                problems.push(format!("{name} not removed: {reason}"))
            }
            _ => {}
        }
    }
    for (name, notes) in &report.pruned {
        for note in notes {
            problems.push(format!("{name}: {note}"));
        }
    }
    (!problems.is_empty()).then(|| problems.join("; "))
}

#[cfg(test)]
mod tests {
    use super::*;

    fn behind(ino: u64, position: u64, end: u64) -> Undelivered {
        Undelivered {
            id: (1, ino),
            source: "app".into(),
            position,
            end,
        }
    }

    #[test]
    fn the_oldest_wait_restarts_only_when_its_lines_are_read() {
        let mut lag = LagTracker::default();
        let start = Instant::now();
        let at = |secs| start + Duration::from_secs(secs);
        // Behind at 0..100: waiting since 0.
        assert_eq!(
            lag.update(&[behind(1, 0, 100)], at(0))
                .oldest_undelivered_secs,
            0
        );
        // More lines come, Vector reads some but not past 100: still waiting since 0.
        let status = lag.update(&[behind(1, 50, 300)], at(60));
        assert_eq!(
            (status.undelivered_bytes, status.oldest_undelivered_secs),
            (250, 60)
        );
        // Past 100: the wait starts again for the lines up to 300.
        assert_eq!(
            lag.update(&[behind(1, 120, 300)], at(90))
                .oldest_undelivered_secs,
            0
        );
        assert_eq!(
            lag.update(&[behind(1, 150, 400)], at(200))
                .oldest_undelivered_secs,
            110
        );
        // Caught up: nothing waits.
        assert_eq!(lag.update(&[], at(210)), LagStatus::default());
        assert_eq!(
            lag.update(&[behind(1, 400, 500)], at(220))
                .oldest_undelivered_secs,
            0
        );
    }

    #[test]
    fn counters_carry_across_restarts() {
        let mut counter = Counter::default();
        counter.add(10.0);
        assert_eq!(counter.total, 0);
        counter.add(15.0);
        assert_eq!(counter.total, 5);
        counter.add(2.0);
        assert_eq!(counter.total, 7);
        counter.add(3.0);
        assert_eq!(counter.total, 8);
    }
}
