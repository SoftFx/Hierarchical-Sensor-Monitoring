//! What one pass reports, the same on every host (#2040, part W2): the lag of the followed files,
//! Vector's counters across its restarts, what came of the configuration and the state of each
//! source. The Linux helper (`crate::helper`) and the Windows agent (`crate::win::agent`) build
//! their status with these.

use std::collections::{BTreeMap, HashMap};
use std::path::Path;
use std::time::Instant;

use crate::apply::{ApplyReport, FileOutcome, VectorOutcome};
use crate::files::{FileId, Survey, Undelivered};
use crate::host_config::SourcePolicy;
use crate::rule::{Kept, PassReport};
use crate::status::{LagStatus, SourceState, SourceStatus, Status};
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

pub fn source_states(
    applied: Option<&ApplyReport>,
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
                Kept::HiddenNameReadByOtherSource { source } => {
                    let folder = Path::new(&path).parent().unwrap_or(Path::new("/"));
                    let exclude = crate::rule::hidden_names_exclude(folder);
                    raise(
                        id,
                        SourceState::DeletionOff,
                        Some(format!(
                            "{path} cannot be deleted: source '{source}' would read its hidden \
                             name (.<name>.hsm-deleting) but does not read the file; narrow that \
                             source's include, or add to its exclude '{exclude}'"
                        )),
                    )
                }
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
        let states = source_states(None, &[], &[], &Survey::default(), Some(&report));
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
