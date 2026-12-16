//! What one pass reports, the same on every host (#2040, part W2): the lag of the followed files,
//! Vector's counters across its restarts, what came of the configuration and the state of each
//! source. The Linux helper (`crate::helper`) and the Windows agent (`crate::win::agent`) build
//! their status with these.

use std::collections::{BTreeMap, BTreeSet, HashMap};
use std::time::{Duration, Instant};

use crate::apply::{ApplyReport, FileOutcome, VectorOutcome};
use crate::claims::Said;
use crate::files::{FileId, Survey, Undelivered};
use crate::host_config::SourcePolicy;
use crate::metrics::{ReadErrorKey, ReadErrors};
use crate::rule::{Kept, PassReport};
use crate::status::{LagStatus, NotRead, SourceState, SourceStatus, Status};
use crate::topology::FileSource;

/// How long the oldest undelivered lines of each file have waited: a file's lines that were
/// complete when it was first seen behind are "waiting since" then, until Vector's position passes
/// the end they had; then the next lines start a new wait.
#[derive(Debug, Default)]
pub struct LagTracker {
    waiting: HashMap<FileId, (Instant, u64)>,
}

impl LagTracker {
    /// The lag of what `survey` found, and whether it saw every file.
    pub fn measure(&mut self, survey: &Survey, now: Instant) -> LagStatus {
        let mut status = self.update(&survey.undelivered(), now);
        status.incomplete = incomplete(&survey.doubts);
        status
    }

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

/// The first of the survey's doubts, and how many more.
fn incomplete(doubts: &[String]) -> Option<String> {
    let first = doubts.first()?;
    Some(match doubts.len() - 1 {
        0 => first.clone(),
        more => format!("{first} (and {more} more)"),
    })
}

/// The problems of this pass's survey and of the last deletion pass, for the status and the
/// agent's log. A survey doubt reads as what it is: the lag sensors count only the files the
/// survey saw, and nothing is deleted. A doubt of the deletion pass's own (the writer scan, a
/// folder it could not reopen) reads "deletion skipped"; the survey doubts the deletion pass
/// copied are not repeated.
pub fn pass_problems(survey: &Survey, deletion: Option<&PassReport>) -> Vec<String> {
    let mut problems: Vec<String> = survey
        .doubts
        .iter()
        .map(|doubt| {
            format!(
                "survey incomplete: {doubt}: the lag sensors count only the files it could \
                 see, and nothing is deleted"
            )
        })
        .collect();
    if let Some(report) = deletion {
        problems.extend(
            report
                .doubts
                .iter()
                .filter(|doubt| !survey.doubts.contains(doubt))
                .map(|doubt| format!("deletion skipped: {doubt}")),
        );
    }
    problems
}

/// What the deletion passes deleted since the helper (or the agent) started, for the status.
#[derive(Debug, Default)]
pub struct DeletionTotals {
    pub deleted: u64,
    /// Undelivered files deleted after their retention (the delivery-bound retention, case 3).
    pub undelivered: u64,
    pub last_undelivered: Option<String>,
}

impl DeletionTotals {
    /// Count one pass. Returns a line for each undelivered file it deleted, for the log and the
    /// status (rule 8: such a delete is never silent).
    pub fn add(&mut self, report: &PassReport) -> Vec<String> {
        let lines: Vec<String> = report.expired.iter().map(|file| file.describe()).collect();
        self.deleted = self
            .deleted
            .saturating_add((report.deleted.len() + report.expired.len()) as u64);
        self.undelivered = self.undelivered.saturating_add(lines.len() as u64);
        if let Some(last) = lines.last() {
            self.last_undelivered = Some(last.clone());
        }
        lines
    }

    pub fn write(&self, status: &mut Status) {
        status.deleted_total = self.deleted;
        status.undelivered_deleted_total = self.undelivered;
        status
            .last_undelivered_deleted
            .clone_from(&self.last_undelivered);
    }
}

/// Cumulative counters across Vector restarts.
#[derive(Debug, Default)]
pub struct Counter {
    last: Option<f64>,
    pub total: u64,
}

impl Counter {
    pub fn add(&mut self, now: f64) {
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

/// How much each source's read errors grew since the previous reading (#2101): the series that
/// grew, by how much. Vector's counters restart with Vector: a series lower than before counts from
/// 0; one seen for the first time, or back after missing from a reading, is the baseline (its count
/// may be from before the agent looked, or from a Vector that restarted meanwhile, whose counter
/// can be above the old one: never growth). Only a reading that is unavailable altogether is not
/// measured, which leaves the baselines as they were. At most [`MAX_SERIES`] baselines are kept.
#[derive(Debug, Default)]
pub struct ReadErrorTracker {
    last: HashMap<ReadErrorKey, f64>,
}

/// The most series with a baseline: past it, the rest (in key order) are not measured.
pub const MAX_SERIES: usize = 4096;

/// The read errors of one pass: each series that grew, and by how much.
#[derive(Clone, Debug, Default, PartialEq, Eq)]
pub struct PassReadErrors(pub BTreeMap<ReadErrorKey, u64>);

impl ReadErrorTracker {
    /// Measure a reading. Call it only with a reading of a Vector that answers: without one, the
    /// next reading is measured from the last one there was.
    pub fn measure(&mut self, errors: &ReadErrors) -> PassReadErrors {
        let mut grew = BTreeMap::new();
        let mut next = HashMap::new();
        for (key, &value) in errors.0.iter().take(MAX_SERIES) {
            let delta = match self.last.get(key) {
                Some(&before) if value >= before => value - before,
                // Vector restarted: its counter started again.
                Some(_) => value,
                None => 0.0,
            };
            if delta >= 1.0 {
                grew.insert(key.clone(), delta as u64);
            }
            next.insert(key.clone(), value);
        }
        self.last = next;
        PassReadErrors(grew)
    }
}

/// The first 12 characters of a container id, as `docker ps` shows it.
pub fn short_id(id: &str) -> &str {
    id.get(..12).unwrap_or(id)
}

/// Read errors of one series (source, kind, container) that grow by this much in one pass make
/// its source one Vector does not read (#2101, PR #2113 review).
pub const NOT_READ_AT_ONCE: u64 = 10;

/// How long a source found not read stays so after it was last found so: the probe and the
/// Windows agent read the status every [`crate::sensors::PERIOD`] while the passes run every 30 s,
/// so a finding is in at least one status they read.
pub const NOT_READ_KEPT: Duration = crate::sensors::PERIOD;

/// Which sources Vector does not read (#2101, PR #2113 review). A series of a source's read errors
/// counts when it grew by [`NOT_READ_AT_ONCE`] or more in one pass, or grew in two passes in a row
/// (Vector keeps failing). A single routine error (one `parser_failed` on a json-file rotation, one
/// `connection_failed` when Docker restarts, a file that fails once) does not: it counts only in
/// the `Errors` sensor. A source found not read stays so for [`NOT_READ_KEPT`].
#[derive(Debug, Default)]
pub struct NotReadJudge {
    /// The series that grew in the previous pass, and by how much.
    before: BTreeMap<ReadErrorKey, u64>,
    /// The sources found not read, and when they were last found so.
    found: BTreeMap<String, (NotRead, Instant)>,
}

impl NotReadJudge {
    /// The sources Vector does not read after `pass`, the errors of the `handled` containers (held,
    /// reported on their own) left out.
    pub fn judge(
        &mut self,
        pass: &PassReadErrors,
        handled: &BTreeSet<String>,
        now: Instant,
    ) -> Vec<NotRead> {
        let mut kept_failing = BTreeMap::new();
        for (key, &count) in &pass.0 {
            match self.before.get(key) {
                Some(&before) => {
                    kept_failing.insert(key.clone(), before + count);
                }
                None if count >= NOT_READ_AT_ONCE => {
                    kept_failing.insert(key.clone(), count);
                }
                None => {}
            }
        }
        self.before.clone_from(&pass.0);
        for entry in not_read_sources(&PassReadErrors(kept_failing), handled) {
            self.found.insert(entry.source.clone(), (entry, now));
        }
        self.found
            .retain(|_, (_, at)| now.saturating_duration_since(*at) <= NOT_READ_KEPT);
        self.found
            .values()
            .map(|(entry, _)| entry.clone())
            .collect()
    }
}

/// One entry per source of `pass` (#2101): how many read errors, of which kinds, and the
/// containers named. The errors of `handled` containers (those the agent reports on their own) are
/// left out; a source left with none is not listed. [`NotReadJudge`] decides which errors count.
pub fn not_read_sources(pass: &PassReadErrors, handled: &BTreeSet<String>) -> Vec<NotRead> {
    let mut by_source: BTreeMap<&str, BTreeMap<String, u64>> = BTreeMap::new();
    for (key, &count) in &pass.0 {
        if key
            .container
            .as_ref()
            .is_some_and(|id| handled.contains(id))
        {
            continue;
        }
        let kind = match &key.container {
            Some(id) => format!("{} (container {})", key.kind, short_id(id)),
            None => key.kind.clone(),
        };
        *by_source
            .entry(key.source.as_str())
            .or_default()
            .entry(kind)
            .or_insert(0) += count;
    }
    by_source
        .into_iter()
        .map(|(source, kinds)| {
            let total: u64 = kinds.values().sum();
            let kinds: Vec<String> = kinds
                .iter()
                .map(|(kind, count)| format!("{kind} x{count}"))
                .collect();
            NotRead {
                source: source.to_string(),
                container: None,
                detail: format!(
                    "Vector reported {total} read errors for it recently ({}); its own log \
                     names the file or the reason",
                    kinds.join(", ")
                ),
            }
        })
        .collect()
}

/// The most bytes the texts of one kind take in a source's detail: the collector cuts a comment at
/// 1024 without saying so, and the source's own reason stands last.
const MAX_TEXTS_BYTES: usize = 400;

/// Several texts of one source as one, as many as fit, then how many more there are (the status
/// names each of them in `problems`).
fn joined(texts: &[&str]) -> String {
    let mut text = String::new();
    for (index, one) in texts.iter().enumerate() {
        if index > 0 && text.len() + one.len() > MAX_TEXTS_BYTES {
            return format!("{text}; and {} more", texts.len() - index);
        }
        if index > 0 {
            text.push_str("; ");
        }
        text.push_str(one);
        if text.len() > MAX_TEXTS_BYTES {
            let end = (0..=MAX_TEXTS_BYTES)
                .rev()
                .find(|at| text.is_char_boundary(*at));
            text.truncate(end.unwrap_or(0));
            text.push('…');
        }
    }
    text
}

/// Put what the container sources say of one another (`said`, #2118) and what else Vector does not
/// read (`not_read`, #2101) into the status: a source that does not read something turns `error`,
/// one that reads containers another source reads too at least `read twice`. The detail says what
/// is read twice first, then what another product reads, in the claims' own words alone; then, on a
/// new line, the rest and the reason of the state the source had. The server shows another product
/// the first line only. Each is a problem.
pub fn mark(status: &mut Status, said: Said, not_read: Vec<NotRead>) {
    let details = |entries: &[NotRead], source: &str| {
        let texts: Vec<&str> = entries
            .iter()
            .filter(|entry| entry.source == source)
            .map(|entry| entry.detail.as_str())
            .collect();
        (!texts.is_empty()).then(|| joined(&texts))
    };
    for named in said
        .read_twice
        .iter()
        .chain(&said.not_read)
        .chain(&not_read)
    {
        status.sources.entry(named.source.clone()).or_default();
    }
    for (source, entry) in &mut status.sources {
        let twice = details(&said.read_twice, source);
        let elsewhere = details(&said.not_read, source);
        let missing = details(&not_read, source);
        let own = entry.state.unwrap_or(SourceState::Ok);
        let state = if elsewhere.is_some() || missing.is_some() {
            SourceState::Error
        } else if twice.is_some() {
            own.max(SourceState::ReadTwice)
        } else {
            continue;
        };
        let label = |label: SourceState, text: String| {
            if label == state {
                text
            } else {
                format!("{}: {text}", label.as_str())
            }
        };
        let twice = twice.map(|text| label(SourceState::ReadTwice, text));
        let own = entry.detail.take().map(|text| label(own, text));
        let lines = [[twice, elsewhere], [missing, own]]
            .map(|texts| texts.into_iter().flatten().collect::<Vec<_>>().join("; "))
            .into_iter()
            .filter(|line| !line.is_empty());
        *entry = SourceStatus {
            state: Some(state),
            detail: Some(lines.collect::<Vec<_>>().join(";\n")),
        };
    }
    let not_read = [said.not_read, not_read].concat();
    for (what, entries) in [("not read", &not_read), ("read twice", &said.read_twice)] {
        let lines = entries
            .iter()
            .map(|entry| format!("{what}: {}", entry.line()));
        status.problems.extend(lines);
    }
    status.not_read = not_read;
}

/// The state of each source, the worst of what is known of it: whether its file and its product's
/// pipeline are in effect in the version sent and Vector runs (`running`) with them, how its files
/// are told apart and deleted.
pub fn source_states(
    applied: Option<&ApplyReport>,
    running: bool,
    sources: &[FileSource],
    policies: &[SourcePolicy],
    survey: &Survey,
    deletion: Option<&PassReport>,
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
    if let Some(report) = applied {
        for (id, file) in &report.sources {
            let not_running = || (!running).then(|| "Vector does not run".to_string());
            match report.not_in_effect(file).or_else(not_running) {
                Some(why) => raise(id, SourceState::NotApplied, Some(why)),
                None => raise(id, SourceState::Ok, None),
            }
        }
    }
    for source in sources {
        match applied {
            Some(report) if !report.sources.contains_key(&source.id) => raise(
                &source.id,
                SourceState::NotApplied,
                Some("no longer configured, but still read".into()),
            ),
            _ => raise(&source.id, SourceState::Ok, None),
        }
        if let Some(why) = source.deletion_blockers.first() {
            raise(&source.id, SourceState::DeletionOff, Some(why.clone()));
        } else if let Some(why) = survey.deletion_off.get(&source.id) {
            raise(&source.id, SourceState::DeletionOff, Some(why.clone()));
        } else if !policies.iter().any(|policy| policy.id == source.id) {
            raise(
                &source.id,
                SourceState::DeletionOff,
                Some("no retention from the server".into()),
            );
        }
    }
    if let Some(report) = deletion {
        for expired in &report.expired {
            raise(
                &expired.source,
                SourceState::UndeliveredDeleted,
                Some(expired.describe()),
            );
        }
        for (id, path, kept) in &report.kept {
            let path = path.display().to_string();
            match kept {
                Kept::LineTooLong => raise(id, SourceState::LineTooLong, Some(path)),
                Kept::RepeatedFirstLine => raise(id, SourceState::RepeatedFirstLine, Some(path)),
                Kept::Error { message } => raise(id, SourceState::Error, Some(message.clone())),
                Kept::ReadOnly => raise(
                    id,
                    SourceState::Error,
                    Some(format!("{path} is read-only: not deleted")),
                ),
                Kept::DeletionUnsupported { why } => {
                    raise(id, SourceState::DeletionOff, Some(why.clone()))
                }
                Kept::HiddenNameReadByOtherSource { source } => raise(
                    id,
                    SourceState::DeletionOff,
                    Some(format!(
                        "{path} cannot be deleted: source '{source}' would read its hidden name \
                         but does not read the file; {}",
                        crate::rule::hidden_name_remedy(
                            source,
                            std::path::Path::new(&path)
                                .parent()
                                .unwrap_or(std::path::Path::new("/"))
                        )
                    )),
                ),
                Kept::FinalPathOutsideRoot { path: real } => raise(
                    id,
                    SourceState::Error,
                    Some(format!(
                        "{path} is {real}, outside its deletion root: not deleted"
                    )),
                ),
                _ => {}
            }
        }
    }
    states
}

pub fn problem_of(report: &ApplyReport) -> Option<String> {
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
    use std::time::Duration;

    fn entry(source: &str, detail: &str) -> NotRead {
        NotRead {
            source: source.into(),
            container: None,
            detail: detail.into(),
        }
    }

    fn with_sources(sources: &[(&str, SourceState, Option<&str>)]) -> Status {
        let mut status = Status::new(0, 0);
        for (id, state, detail) in sources {
            let source = SourceStatus {
                state: Some(*state),
                detail: detail.map(str::to_string),
            };
            status.sources.insert((*id).into(), source);
        }
        status
    }

    /// #2118: `read twice` comes first in a source's detail, whatever else is wrong with it; what
    /// is not read makes the state `error`; each is a problem.
    #[test]
    fn what_is_read_twice_comes_first() {
        let mut status = with_sources(&[
            ("conv", SourceState::Ok, None),
            ("refused", SourceState::NotApplied, Some("x.json 1: bad")),
            ("both", SourceState::Ok, None),
        ]);
        let said = Said {
            not_read: vec![entry("both", "d")],
            read_twice: vec![
                entry("conv", "a"),
                entry("conv", "b"),
                entry("refused", "c"),
                entry("both", "e"),
            ],
        };
        mark(&mut status, said, vec![entry("both", "held")]);
        let shown: Vec<String> = status
            .sources
            .iter()
            .map(|(id, s)| {
                format!(
                    "{id}: {:?} {}",
                    s.state.unwrap(),
                    s.detail.as_ref().unwrap()
                )
            })
            .collect();
        assert_eq!(
            shown,
            [
                "both: Error read twice: e; d;\nheld",
                "conv: ReadTwice a; b",
                "refused: NotApplied read twice: c;\nx.json 1: bad",
            ]
        );
        assert_eq!(status.problems.len(), 6);
        assert_eq!(status.problems[2], "read twice: conv: a");
    }

    /// A comment is cut at 1024 bytes on the way to the server: a long error never pushes
    /// `read twice` out of it, and many texts are counted past what fits.
    #[test]
    fn a_long_error_never_hides_what_is_read_twice() {
        let mut status = with_sources(&[("conv", SourceState::NotApplied, Some("y"))]);
        let read_twice = (0..44)
            .map(|i| {
                entry(
                    "conv",
                    &format!("container 'shop-{i:03}' is read here and by product Shop too"),
                )
            })
            .collect();
        let said = Said {
            read_twice,
            ..Said::default()
        };
        mark(
            &mut status,
            said,
            vec![entry("conv", &"\u{44f}".repeat(2000))],
        );
        let detail = status.sources["conv"].detail.clone().unwrap();
        assert!(
            detail.starts_with("read twice: container 'shop-000' is"),
            "{detail}"
        );
        assert!(detail.ends_with("…; not applied: y"), "{detail}");
        assert!(detail.len() < 1024, "{}", detail.len());
        let named = detail.matches("container 'shop-").count();
        assert!(
            detail.contains(&format!("; and {} more;\n", 44 - named)),
            "{detail}"
        );
        assert_eq!(status.problems.len(), 45, "each is a problem of its own");
    }

    /// Rule 7 of the rework: `ok` only when the source's file and its product's pipeline are in
    /// effect in the version sent and Vector runs with them; an outcome that is missing is not ok.
    #[test]
    fn a_source_is_ok_only_with_its_file_and_pipeline_in_effect_and_vector_running() {
        let applied = |v: &str| FileOutcome::Applied { version: v.into() };
        let refused = FileOutcome::Refused {
            version: "2".into(),
            reason: "bad".into(),
            kept: Some("1".into()),
        };
        let report = |files: Vec<(&str, FileOutcome)>, vector: VectorOutcome| ApplyReport {
            version: "v".into(),
            files: files.into_iter().map(|(n, o)| (n.to_string(), o)).collect(),
            secrets: None,
            vector,
            sources: BTreeMap::from([
                ("src-a".to_string(), "a.json".to_string()),
                (
                    "p0000000a-src-b".to_string(),
                    "p0000000a-b.json".to_string(),
                ),
            ]),
            pruned: BTreeMap::new(),
            checkpoints_removed: vec![],
            checkpoint_problems: vec![],
            local: None,
            local_listing: None,
            additional: Default::default(),
            in_effect: BTreeMap::new(),
        };
        let shown = |report: &ApplyReport, running: bool| -> Vec<String> {
            source_states(Some(report), running, &[], &[], &Survey::default(), None)
                .into_values()
                .map(|s| {
                    format!(
                        "{} {}",
                        s.state.unwrap().as_str(),
                        s.detail.unwrap_or_default()
                    )
                })
                .collect()
        };
        let all = |pipeline: FileOutcome| {
            vec![
                ("a.json", applied("1")),
                ("pipeline.json", applied("1")),
                ("p0000000a-b.json", applied("1")),
                ("p0000000a-pipeline.json", pipeline),
            ]
        };
        let good = report(all(applied("1")), VectorOutcome::Reloaded);
        assert_eq!(shown(&good, true), ["ok ", "ok "]);
        let stopped = "not applied Vector does not run";
        assert_eq!(shown(&good, false), [stopped, stopped]);
        // One product's pipeline refused: its sources only.
        let other = report(all(refused.clone()), VectorOutcome::Reloaded);
        assert_eq!(
            shown(&other, true),
            ["not applied p0000000a-pipeline.json 2: bad", "ok "]
        );
        // Nothing was applied at all.
        let failed = VectorOutcome::Failed {
            reason: "disk".into(),
        };
        let why = "not applied Vector does not run with it: disk";
        assert_eq!(shown(&report(vec![], failed), true), [why, why]);
        assert_eq!(
            shown(&report(vec![], VectorOutcome::Unchanged), true),
            [
                "not applied p0000000a-b.json was not applied",
                "not applied a.json was not applied"
            ]
        );
    }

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

    /// Field test 2026-12-07: the store stopped, the file grew past Vector's checkpoint, yet the
    /// lag read {0, 0} because the survey saw no file (its folder could not be opened) and only
    /// had doubts. A survey with doubts marks the lag incomplete, and its doubts read as such,
    /// not as "deletion skipped".
    #[test]
    fn a_survey_with_doubts_marks_the_lag_incomplete() {
        let survey = Survey {
            doubts: vec![
                "/var/log/hsm/app: cannot open: ENOSYS".into(),
                "source 'b' has no data_dir".into(),
            ],
            ..Survey::default()
        };
        let lag = LagTracker::default().measure(&survey, Instant::now());
        assert_eq!((lag.undelivered_bytes, lag.oldest_undelivered_secs), (0, 0));
        assert_eq!(
            lag.incomplete.as_deref(),
            Some("/var/log/hsm/app: cannot open: ENOSYS (and 1 more)")
        );
        assert_eq!(
            LagTracker::default()
                .measure(&Survey::default(), Instant::now())
                .incomplete,
            None
        );

        let report = PassReport {
            doubts: vec![
                "/var/log/hsm/app: cannot open: ENOSYS".into(),
                "writer scan: /proc unreadable".into(),
            ],
            ..PassReport::default()
        };
        let problems = pass_problems(&survey, Some(&report));
        assert_eq!(problems.len(), 3, "{problems:?}");
        assert!(
            problems[0].starts_with("survey incomplete: /var/log/hsm/app: cannot open: ENOSYS")
                && problems[0].contains("the lag sensors count only the files it could see"),
            "{}",
            problems[0]
        );
        assert!(problems[1].starts_with("survey incomplete: source 'b'"));
        assert_eq!(
            problems[2],
            "deletion skipped: writer scan: /proc unreadable"
        );
    }

    /// Each undelivered file a pass deleted is a line for the log, counts in both totals, and
    /// shows on its source until the next deletion pass.
    #[test]
    fn an_undelivered_delete_is_logged_counted_and_shown_on_its_source() {
        use crate::rule::ExpiredFile;
        use std::path::PathBuf;
        let expired = ExpiredFile {
            source: "app".into(),
            path: PathBuf::from("/var/log/hsm/app/old.log"),
            size: 120,
            age_secs: 5_270_400,
            retention_secs: 5_184_000,
            why: "120 of its 120 bytes not acknowledged by the log store".into(),
        };
        let report = PassReport {
            deleted: vec![("app".into(), PathBuf::from("/var/log/hsm/app/done.log"))],
            expired: vec![expired.clone()],
            ..PassReport::default()
        };
        let mut totals = DeletionTotals::default();
        let lines = totals.add(&report);
        assert_eq!(lines, vec![expired.describe()]);
        assert!(
            lines[0].contains("/var/log/hsm/app/old.log")
                && lines[0].contains("120 bytes")
                && lines[0].contains("unchanged for 5270400 s")
                && lines[0].contains("not acknowledged"),
            "{}",
            lines[0]
        );
        let mut status = Status::new(1, 2);
        totals.write(&mut status);
        assert_eq!(
            (status.deleted_total, status.undelivered_deleted_total),
            (2, 1)
        );
        assert_eq!(status.last_undelivered_deleted, Some(expired.describe()));
        let states = source_states(None, true, &[], &[], &Survey::default(), Some(&report));
        assert_eq!(
            states["app"],
            SourceStatus {
                state: Some(SourceState::UndeliveredDeleted),
                detail: Some(expired.describe())
            }
        );
        assert_eq!(
            SourceState::UndeliveredDeleted.as_str(),
            "undelivered deleted"
        );
    }

    /// #2101 (Codex re-review): the baselines are bounded, whatever ids churn through Vector's
    /// metrics.
    #[test]
    fn the_read_error_baselines_are_bounded() {
        use crate::metrics::ReadErrorKey;
        let many = |from: usize| {
            ReadErrors(
                (from..from + 10_000)
                    .map(|i| {
                        (
                            ReadErrorKey {
                                source: "src-containers".into(),
                                kind: "parser_failed".into(),
                                container: Some(format!("{i:064x}")),
                            },
                            1.0,
                        )
                    })
                    .collect(),
            )
        };
        let mut tracker = ReadErrorTracker::default();
        for from in [0, 10_000, 20_000] {
            tracker.measure(&many(from));
            assert_eq!(tracker.last.len(), MAX_SERIES);
        }
    }

    /// PR #2113 review: a single routine error is no source not read; one that grows by 10 at
    /// once, or in two passes in a row, is, and stays so for the probe's period.
    #[test]
    fn a_source_is_not_read_when_its_errors_persist_and_stays_so_for_a_period() {
        use crate::metrics::ReadErrorKey;
        let key = |source: &str, kind: &str| ReadErrorKey {
            source: source.into(),
            kind: kind.into(),
            container: None,
        };
        let pass = |entries: &[(&str, &str, u64)]| {
            PassReadErrors(
                entries
                    .iter()
                    .map(|(source, kind, count)| (key(source, kind), *count))
                    .collect(),
            )
        };
        let none = BTreeSet::new();
        let start = Instant::now();
        let at = |secs: u64| start + Duration::from_secs(secs);
        let mut judge = NotReadJudge::default();

        // Once each, in different series and passes: nothing.
        assert!(judge
            .judge(&pass(&[("src-docker", "parser_failed", 1)]), &none, at(0))
            .is_empty());
        assert!(judge
            .judge(
                &pass(&[("src-docker", "connection_failed", 1)]),
                &none,
                at(30)
            )
            .is_empty());
        assert!(judge.judge(&pass(&[]), &none, at(60)).is_empty());
        // Ten at once: found.
        let found = judge.judge(&pass(&[("src-app", "globbing", 10)]), &none, at(90));
        assert_eq!(found.len(), 1);
        assert!(found[0]
            .detail
            .starts_with("Vector reported 10 read errors for it recently"));
        // Kept for the probe's period, then gone.
        assert_eq!(judge.judge(&pass(&[]), &none, at(150)), found);
        assert!(judge.judge(&pass(&[]), &none, at(151)).is_empty());
        // Two passes in a row: found, with both passes' errors.
        assert!(judge
            .judge(&pass(&[("src-app", "globbing", 1)]), &none, at(180))
            .is_empty());
        let found = judge.judge(&pass(&[("src-app", "globbing", 2)]), &none, at(210));
        assert_eq!(found.len(), 1);
        assert!(found[0]
            .detail
            .starts_with("Vector reported 3 read errors for it recently"));
    }

    /// #2101: what Vector failed to read since the last pass turns the source to `error`, names
    /// it in `problems` and in `notRead`; the first reading is the baseline, a restarted Vector
    /// counts from 0, and a container the agent reports on its own is left out of its source's
    /// line.
    #[test]
    fn read_errors_since_the_last_pass_mark_their_source_not_read() {
        use crate::metrics::ReadErrorKey;
        let id = "5d20c97e41ab84f6103be7295cda0b8e6f1347d2a95c80fe61b23d7a4c95e018";
        let key = |source: &str, kind: &str, container: Option<&str>| ReadErrorKey {
            source: source.into(),
            kind: kind.into(),
            container: container.map(Into::into),
        };
        let reading = |globbing: f64, parse: f64| {
            ReadErrors(BTreeMap::from([
                (key("src-app", "globbing", None), globbing),
                (key("src-containers", "parser_failed", Some(id)), parse),
            ]))
        };
        let mut tracker = ReadErrorTracker::default();
        assert_eq!(
            tracker.measure(&reading(3.0, 100.0)),
            PassReadErrors::default()
        );
        let pass = tracker.measure(&reading(5.0, 2080.0));
        assert_eq!(
            pass,
            PassReadErrors(BTreeMap::from([
                (key("src-app", "globbing", None), 2),
                (key("src-containers", "parser_failed", Some(id)), 1980),
            ]))
        );
        // Vector restarted: from 0.
        assert_eq!(
            tracker.measure(&reading(1.0, 2080.0)).0[&key("src-app", "globbing", None)],
            1
        );
        assert_eq!(
            tracker.measure(&reading(1.0, 2080.0)),
            PassReadErrors::default()
        );
        // A series missing from a reading and back (Vector restarted between them: 100 before,
        // 120 counted since) is a new baseline, never growth; a real loop shows at the next pass.
        let parse = |value: f64| {
            ReadErrors(BTreeMap::from([(
                key("src-containers", "parser_failed", Some(id)),
                value,
            )]))
        };
        let only_app = ReadErrors(BTreeMap::from([(key("src-app", "globbing", None), 1.0)]));
        let mut restarted = ReadErrorTracker::default();
        assert_eq!(restarted.measure(&parse(100.0)), PassReadErrors::default());
        assert_eq!(restarted.measure(&only_app), PassReadErrors::default());
        assert_eq!(restarted.measure(&parse(120.0)), PassReadErrors::default());
        assert_eq!(
            restarted.measure(&parse(2120.0)).0[&key("src-containers", "parser_failed", Some(id))],
            2000
        );

        let not_read = not_read_sources(&pass, &BTreeSet::new());
        assert_eq!(
            not_read,
            vec![
                NotRead {
                    source: "src-app".into(),
                    container: None,
                    detail: "Vector reported 2 read errors for it recently \
                             (globbing x2); its own log names the file or the reason"
                        .into(),
                },
                NotRead {
                    source: "src-containers".into(),
                    container: None,
                    detail: "Vector reported 1980 read errors for it recently \
                             (parser_failed (container 5d20c97e41ab) x1980); its own log names \
                             the file or the reason"
                        .into(),
                },
            ]
        );
        // The held container is reported on its own: its source has no line left.
        let handled = BTreeSet::from([id.to_string()]);
        assert_eq!(not_read_sources(&pass, &handled).len(), 1);

        let mut status = Status::new(1, 2);
        status.sources.insert(
            "src-app".into(),
            SourceStatus {
                state: Some(SourceState::Ok),
                detail: None,
            },
        );
        mark(&mut status, Said::default(), not_read.clone());
        assert_eq!(status.sources["src-app"].state, Some(SourceState::Error));
        assert_eq!(
            status.sources["src-app"].detail.as_deref(),
            Some(not_read[0].detail.as_str())
        );
        assert_eq!(
            status.sources["src-containers"].state,
            Some(SourceState::Error)
        );
        assert_eq!(
            status.problems,
            vec![
                format!("not read: src-app: {}", not_read[0].detail),
                format!("not read: src-containers: {}", not_read[1].detail),
            ]
        );
        assert_eq!(status.not_read, not_read);
        assert_eq!(Status::parse(&status.render()), Ok(status));

        // A source already in error (the deletion pass could not look at its files) keeps its
        // reason; what Vector does not read is added to it (PR #2113 review).
        let mut status = Status::new(1, 2);
        status.sources.insert(
            "src-app".into(),
            SourceStatus {
                state: Some(SourceState::Error),
                detail: Some("cannot open /var/log/hsm/app: permission denied".into()),
            },
        );
        mark(&mut status, Said::default(), vec![not_read[0].clone()]);
        assert_eq!(status.sources["src-app"].state, Some(SourceState::Error));
        assert_eq!(
            status.sources["src-app"].detail,
            Some(format!(
                "{}; cannot open /var/log/hsm/app: permission denied",
                not_read[0].detail
            ))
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
