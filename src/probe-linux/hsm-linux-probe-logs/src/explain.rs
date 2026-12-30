//! `hsm-linux-probe-logs --explain` (#2034): what the next deletion pass would do with every log
//! file, and why, changing nothing.
//!
//! It reads what the service reads — the policy, the host configuration, the configuration in
//! effect, Vector's read positions, the files, `/proc` — and runs the pass's own decisions
//! ([`Deleter::explain`]: the rule, the line check, the writer scan, the folder and the hidden
//! name), stopping where a pass would write the journal and rename. Nothing is renamed, deleted or
//! journaled, no journal entry is put back, no status file is written, Vector and its units are
//! not touched. One line per surveyed file says its source, path, size, how long it has not
//! changed, its fingerprint and read positions, and the verdict: `DELETE` (delivered), `DELETE
//! UNDELIVERED` (after its retention, with why), or `KEEP` with the exact [`Kept`] reason.
//!
//! What it cannot know: when the running helper's next pass is due (every 5 minutes after the
//! previous one), and which configuration it applied last (a running helper keeps it while a
//! newer file is refused); it reads the files as they are now.

use std::fmt::Write as _;
use std::path::{Path, PathBuf};
use std::time::SystemTime;

use crate::apply::{policies_of, topology_in};
use crate::deletion::{Deleter, Explanation, JOURNAL_FILE};
use crate::files::{Survey, SurveyedFile};
use crate::fingerprint::Fingerprint;
use crate::host_config::{this_host_names, HostConfiguration, SourcePolicy};
use crate::policy::Policy;
use crate::rule::{undelivered_reason, Kept, Verdict};
use crate::topology::FileSource;

/// What the service is started with, and the host's fixed places.
#[derive(Clone, Debug)]
pub struct Inputs {
    pub policy: PathBuf,
    pub host_configuration: PathBuf,
    /// `/var/lib/hsm-vector`: the configuration in effect (`config/`) and the journal.
    pub state_dir: PathBuf,
    /// Who may own the host configuration: root and the probe's user.
    pub owners: Vec<u32>,
    /// `/proc`, where the writer scan looks.
    pub proc_root: PathBuf,
    /// `/var/log/hsm`.
    pub conventional_root: PathBuf,
}

/// The report, read from the host: the policy from its file.
pub fn explain(inputs: &Inputs, now: SystemTime) -> String {
    explain_with(Policy::read_from(&inputs.policy), inputs, now)
}

/// [`explain`] with the policy already read.
pub fn explain_with(policy: Result<Policy, String>, inputs: &Inputs, now: SystemTime) -> String {
    let mut out = format!(
        "hsm-linux-probe-logs {} --explain: what the next deletion pass would do; it only reads \
         (nothing is renamed, deleted or written)\n",
        env!("CARGO_PKG_VERSION")
    );
    let policy = match policy {
        Ok(policy) => policy,
        Err(error) => {
            let _ = writeln!(
                out,
                "policy {}: {error}: a pass applies and deletes nothing",
                inputs.policy.display()
            );
            return out;
        }
    };
    let _ = writeln!(
        out,
        "policy {}: readRoots {}, deletionRoots {}, minRetentionSecs {} (the quiet period of a \
         delivered file and the floor of every retention), deleteUndelivered {}",
        inputs.policy.display(),
        paths(&policy.read_roots),
        paths(&policy.deletion_roots),
        policy.min_retention_secs,
        policy.delete_undelivered
    );

    // What a helper that applied this file would use: its sources' retention and line limit.
    let policies = match HostConfiguration::read_from(&inputs.host_configuration, &inputs.owners) {
        Ok(sent) => {
            // As the helper takes it: without the sources marked for another host (#2118, part 4).
            let names = this_host_names();
            let configuration = sent.for_host(&names);
            let files: Vec<String> = configuration
                .files
                .iter()
                .map(|file| format!("{} {}", file.name, file.version))
                .collect();
            let other_hosts: Vec<&str> = sent
                .files
                .iter()
                .filter(|file| {
                    !configuration
                        .files
                        .iter()
                        .any(|kept| kept.name == file.name)
                })
                .map(|file| file.name.as_str())
                .collect();
            let _ = writeln!(
                out,
                "host configuration {}: version {}, files [{}]",
                inputs.host_configuration.display(),
                configuration.version,
                files.join(", ")
            );
            if !other_hosts.is_empty() {
                let _ = writeln!(
                    out,
                    "left out as another host's folders (this host is [{}]): [{}]",
                    names.join(", "),
                    other_hosts.join(", ")
                );
            }
            policies_of(&configuration)
        }
        Err(error) => {
            let _ = writeln!(
                out,
                "host configuration {}: {error}: no source has a retention from the server \
                 (a running helper keeps the configuration it applied last)",
                inputs.host_configuration.display()
            );
            Vec::new()
        }
    };

    let config = inputs.state_dir.join("config");
    let sources = match topology_in(&config) {
        Ok(topology) => {
            let sources = topology.file_sources();
            let _ = writeln!(
                out,
                "configuration in effect {}: {} file source(s)",
                config.display(),
                sources.len()
            );
            sources
        }
        Err(error) => {
            let _ = writeln!(
                out,
                "configuration in effect {}: {error}: no file source",
                config.display()
            );
            Vec::new()
        }
    };
    for source in &sources {
        let policy_of = policies.iter().find(|policy| policy.id == source.id);
        out.push_str(&source_line(source, policy_of, &policy));
        out.push('\n');
    }
    for orphan in policies
        .iter()
        .filter(|policy| !sources.iter().any(|source| source.id == policy.id))
    {
        let _ = writeln!(
            out,
            "server retention for '{}', which no file source in effect has",
            orphan.id
        );
    }

    let survey = Survey::take(&sources, &policy.read_roots);
    let journal = inputs.state_dir.join(JOURNAL_FILE);
    let mut deleter = Deleter::new(
        policy.clone(),
        &inputs.conventional_root,
        &inputs.proc_root,
        &journal,
    );
    let explanation = deleter.explain(&sources, &policies, &survey, now);
    out.push_str(&render(
        &explanation,
        &survey,
        &policies,
        &policy,
        &journal,
        now,
    ));
    out
}

/// The journal, the survey, one line per file and the totals.
pub fn render(
    explanation: &Explanation<'_>,
    survey: &Survey,
    policies: &[SourcePolicy],
    host: &Policy,
    journal: &Path,
    now: SystemTime,
) -> String {
    let mut out = String::new();
    match (&explanation.journal_problem, explanation.journal.len()) {
        (Some(problem), _) => {
            let _ = writeln!(
                out,
                "journal {}: {problem}; nothing is deleted until it can be read",
                journal.display()
            );
        }
        (None, 0) => {
            let _ = writeln!(out, "journal {}: empty", journal.display());
        }
        (None, count) => {
            let next = match explanation.restores {
                0 => "the next pass puts none of them back, so it goes on to delete".to_string(),
                moved => format!(
                    "the next pass puts back {moved} of them and deletes nothing (its survey did \
                     not see them)"
                ),
            };
            let _ = writeln!(
                out,
                "journal {}: {count} hidden file(s); {next}",
                journal.display()
            );
            for (entry, outcome) in &explanation.journal {
                let _ = writeln!(
                    out,
                    "  {} (was {}, source {}): the next pass {outcome}",
                    entry.folder.join(&entry.hidden).display(),
                    entry.original,
                    entry.source.as_deref().unwrap_or("?")
                );
            }
        }
    }
    let _ = writeln!(
        out,
        "survey: {} file(s); checkpoints of source(s) [{}]",
        survey.files.len(),
        survey.index.sources().join(", ")
    );
    for doubt in &survey.doubts {
        let _ = writeln!(
            out,
            "survey doubt: {doubt}: nothing is deleted in such a pass"
        );
    }
    for doubt in explanation
        .doubts
        .iter()
        .filter(|doubt| !survey.doubts.contains(doubt))
    {
        let _ = writeln!(out, "deletion doubt: {doubt}");
    }
    let (mut delivered, mut undelivered, mut kept) = (0, 0, 0);
    for (file, outcome) in &explanation.files {
        match outcome {
            Ok(Verdict::Delivered { .. }) => delivered += 1,
            Ok(Verdict::Expired { .. }) => undelivered += 1,
            Err(_) => kept += 1,
        }
        let policy = policies.iter().find(|policy| policy.id == file.source);
        out.push_str(&file_line(
            file,
            outcome,
            survey,
            policy,
            host,
            now,
            explanation.restores,
        ));
        if let Some((_, hidden, pattern)) = explanation
            .matched_hidden_names
            .iter()
            .find(|(matched, _, _)| std::ptr::eq(*matched, *file))
        {
            let _ = write!(
                out,
                "; its hidden name {hidden} matches the pattern '{pattern}' (no free hidden name \
                 avoids every pattern): Vector knows the file by its fingerprint, so it does not \
                 read it again"
            );
        }
        out.push('\n');
    }
    let total = explanation.files.len();
    match explanation.restores {
        0 => {
            let _ = writeln!(
                out,
                "summary: {total} file(s): {delivered} would be deleted as delivered, \
                 {undelivered} as undelivered, {kept} kept"
            );
        }
        moved => {
            let _ = writeln!(
                out,
                "summary: {total} file(s): 0 would be deleted as delivered, 0 as undelivered, \
                 {total} kept in the next pass, which puts back {moved} journaled file(s) and \
                 deletes nothing; the pass after it, on this survey: {delivered} as delivered, \
                 {undelivered} as undelivered, {kept} kept"
            );
        }
    }
    out
}

/// One file source: its patterns, where its read positions are, the server's values and what
/// keeps its files from counting as delivered.
pub fn source_line(source: &FileSource, policy: Option<&SourcePolicy>, host: &Policy) -> String {
    let mut line = format!(
        "source {}: include [{}], exclude [{}], checkpoints {}",
        source.id,
        source.include.join(", "),
        source.exclude.join(", "),
        source.data_dir.as_ref().map_or("none".into(), |dir| dir
            .join(&source.id)
            .display()
            .to_string()),
    );
    match policy {
        Some(policy) => {
            let _ = write!(
                line,
                ", maxLineBytes {} (server {}), retentionSecs {} (server {}, never less than \
                 minRetentionSecs), deleteOutsideRoot {}",
                source.max_line_bytes(),
                policy.max_line_bytes,
                policy.retention_secs.max(host.min_retention_secs),
                policy.retention_secs,
                policy.delete_outside_root
            );
        }
        None => line.push_str(", no retention from the server: its files are kept (NoPolicy)"),
    }
    if source.deletion_blockers.is_empty() {
        line.push_str("; nothing keeps its files from counting as delivered");
    } else {
        let _ = write!(
            line,
            "; its files never count as delivered: {}",
            source.deletion_blockers.join("; ")
        );
    }
    line
}

/// One surveyed file and what a pass would do with it. With `restores` above 0 the next pass puts
/// back that many journaled files and deletes nothing: the file is kept in it, and `outcome` is
/// what the pass after it would do.
pub fn file_line(
    file: &SurveyedFile,
    outcome: &Result<Verdict, Kept>,
    survey: &Survey,
    policy: Option<&SourcePolicy>,
    host: &Policy,
    now: SystemTime,
    restores: usize,
) -> String {
    let age = now
        .duration_since(file.modified)
        .ok()
        .map(|age| age.as_secs());
    let unchanged = age.map_or("modified in the future".into(), |age| {
        format!("unchanged for {age} s")
    });
    let verdict = match outcome {
        Ok(Verdict::Delivered { quiet }) => format!(
            "DELETE: delivered (read to its end in its source only) and unchanged for longer \
             than the quiet period of {} s",
            quiet.as_secs()
        ),
        Ok(Verdict::Expired { why, retention }) => format!(
            "DELETE UNDELIVERED: unchanged for longer than its retention of {} s; {why}",
            retention.as_secs()
        ),
        Err(kept) => {
            let hint = hint(kept, file, policy, host, age);
            if hint.is_empty() {
                format!("KEEP {kept:?}")
            } else {
                format!("KEEP {kept:?}: {hint}")
            }
        }
    };
    let verdict = match restores {
        0 => verdict,
        moved => format!(
            "KEEP in the next pass, which puts back {moved} journaled file(s) and deletes \
             nothing; the pass after it: {verdict}"
        ),
    };
    format!(
        "file {} {}: size {}, {unchanged}, links {}, {}: {verdict}",
        file.source,
        file.path.display(),
        file.size,
        file.links,
        positions(file, survey)
    )
}

/// The file's fingerprint and every read position Vector keeps for it.
fn positions(file: &SurveyedFile, survey: &Survey) -> String {
    match &file.fingerprint {
        Ok(Fingerprint::Checksum(checksum)) => {
            let positions: Vec<String> = survey
                .index
                .positions(*checksum)
                .iter()
                .map(|at| format!("{} at {}", at.source, at.position))
                .collect();
            let shared = survey.checksum_files.get(checksum).copied().unwrap_or(0);
            let shared = if shared > 1 {
                format!(" (shared by {shared} files)")
            } else {
                String::new()
            };
            if positions.is_empty() {
                format!("checksum {checksum}{shared}, no read position")
            } else {
                format!(
                    "checksum {checksum}{shared}, read position {}",
                    positions.join(", ")
                )
            }
        }
        Ok(Fingerprint::TooShort) => "no fingerprint (shorter than its first lines)".into(),
        Ok(Fingerprint::Compressed) => "compressed (no fingerprint)".into(),
        Err(error) => format!("no fingerprint ({error})"),
    }
}

/// What a reason means for this file, beyond its name.
fn hint(
    kept: &Kept,
    file: &SurveyedFile,
    policy: Option<&SourcePolicy>,
    host: &Policy,
    age: Option<u64>,
) -> String {
    if let Some(reason) = undelivered_reason(kept) {
        let Some(policy) = policy else {
            return reason;
        };
        let retention = policy.retention_secs.max(host.min_retention_secs);
        return if host.delete_undelivered {
            let left = age.map_or(retention, |age| retention.saturating_sub(age));
            format!(
                "not delivered ({reason}); deleted once unchanged for longer than its retention \
                 of {retention} s, in about {left} s"
            )
        } else {
            format!("not delivered ({reason}); deleteUndelivered is false: kept for good")
        };
    }
    match kept {
        Kept::SurveyIncomplete => {
            "the survey could not see every file (see its doubts): nothing is deleted".into()
        }
        Kept::NoPolicy => format!(
            "the host configuration sends no retention for source '{}'",
            file.source
        ),
        Kept::HardLinked => format!("{} names (hard links): never deleted", file.links),
        Kept::OutsideRoot => "not under a deletionRoot of the policy, or outside the \
                              conventional root without deleteOutsideRoot"
            .into(),
        Kept::ChangedRecently => {
            let quiet = host.min_retention_secs;
            match age {
                Some(age) => format!(
                    "delivered, but changed {age} s ago, within the quiet period of {quiet} s: \
                     goes in about {} s",
                    quiet.saturating_sub(age)
                ),
                None => "delivered, but its modification time is in the future".into(),
            }
        }
        Kept::OpenForWriting => "a process holds it open for writing (/proc/*/fd)".into(),
        Kept::HiddenNameReadByOtherSource { source } => format!(
            "source '{source}' would read every free hidden name a delete could give it but does \
             not read the file: should the hidden file stay, '{source}' would ship it (Vector \
             keeps read positions per source); {}",
            crate::rule::hidden_name_remedy(source, file.path.parent().unwrap_or(Path::new("/")))
        ),
        Kept::ChangedDuringDelete => {
            "it changed since the survey (inode, size or times); the next pass looks again".into()
        }
        _ => String::new(),
    }
}

fn paths(list: &[PathBuf]) -> String {
    let list: Vec<String> = list.iter().map(|path| path.display().to_string()).collect();
    format!("[{}]", list.join(", "))
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::checkpoints::{Checkpoint, FileFingerprint};
    use std::time::Duration;

    fn file(age: u64, size: u64, checksum: u64) -> (SurveyedFile, SystemTime) {
        let now = SystemTime::UNIX_EPOCH + Duration::from_secs(1_000_000);
        (
            SurveyedFile {
                path: PathBuf::from("/var/log/hsm/fieldtest/static/static-20261207T002147Z.log"),
                source: "src-root".into(),
                id: (1, 2),
                size,
                modified: now - Duration::from_secs(age),
                changed: (0, 0),
                links: 1,
                fingerprint: Ok(Fingerprint::Checksum(checksum)),
                complete_end: None,
            },
            now,
        )
    }

    fn survey(positions: &[(&str, u64, u64)]) -> Survey {
        let mut survey = Survey::default();
        for (source, checksum, position) in positions {
            survey.index.add(
                source,
                &[Checkpoint {
                    fingerprint: FileFingerprint::FirstLinesChecksum(*checksum),
                    position: *position,
                }],
            );
        }
        survey
    }

    fn field_policy() -> (Policy, SourcePolicy) {
        let host = Policy {
            min_retention_secs: 3600,
            delete_undelivered: true,
            ..Policy::default()
        };
        let policy = SourcePolicy {
            id: "src-root".into(),
            retention_secs: 86_400,
            max_line_bytes: 4_194_304,
            delete_outside_root: false,
        };
        (host, policy)
    }

    /// A delivered, quiet file a writer holds open: the line names the exact reason, the size,
    /// the age and the read position.
    #[test]
    fn a_kept_file_shows_its_exact_reason_and_what_the_rule_saw() {
        let (file, now) = file(5_400, 7292, 42);
        let survey = survey(&[("src-root", 42, 7292)]);
        let (host, policy) = field_policy();
        let line = file_line(
            &file,
            &Err(Kept::OpenForWriting),
            &survey,
            Some(&policy),
            &host,
            now,
            0,
        );
        assert_eq!(
            line,
            "file src-root /var/log/hsm/fieldtest/static/static-20261207T002147Z.log: size 7292, \
             unchanged for 5400 s, links 1, checksum 42, read position src-root at 7292: KEEP \
             OpenForWriting: a process holds it open for writing (/proc/*/fd)"
        );
    }

    /// The remedy is one the operator can enter in HSM: a mask relative to the source's folder,
    /// ending in `*.hsm-deleting*` (HSM refuses an absolute mask and a part that starts with '.'
    /// and has a wildcard); under the conventional root, an example relative to it.
    #[test]
    fn a_hidden_name_another_source_reads_prints_a_mask_hsm_takes() {
        let (file, now) = file(5_400, 7292, 42);
        let survey = survey(&[("src-root", 42, 7292)]);
        let (host, policy) = field_policy();
        let line = file_line(
            &file,
            &Err(Kept::HiddenNameReadByOtherSource { source: "b".into() }),
            &survey,
            Some(&policy),
            &host,
            now,
            0,
        );
        for expected in [
            "add to the exclude of source 'b' a mask that ends in *.hsm-deleting*",
            "points at the file's folder '/var/log/hsm/fieldtest/static'",
            "relative to that source's own folder (the conventional root's folder is /var/log/hsm)",
            "for example 'fieldtest/static/*.hsm-deleting*' when it is the conventional root",
            "the exclude only drops the hidden names",
            "narrow its include",
        ] {
            assert!(line.contains(expected), "no '{expected}' in: {line}");
        }
        assert!(
            !line.contains("'/var/log/hsm/fieldtest/static/*.hsm-deleting*'"),
            "{line}"
        );
    }

    #[test]
    fn each_verdict_reads_as_what_the_pass_would_do() {
        let (host, policy) = field_policy();
        let (young, now) = file(600, 7292, 42);
        let read = survey(&[("src-root", 42, 7292)]);
        let line = file_line(
            &young,
            &Err(Kept::ChangedRecently),
            &read,
            Some(&policy),
            &host,
            now,
            0,
        );
        assert!(
            line.ends_with(
                "KEEP ChangedRecently: delivered, but changed 600 s ago, within the quiet period \
                 of 3600 s: goes in about 3000 s"
            ),
            "{line}"
        );

        let twice = survey(&[("src-root", 42, 7292), ("old-src", 42, 7292)]);
        let line = file_line(
            &young,
            &Err(Kept::ReadInSeveralSources),
            &twice,
            Some(&policy),
            &host,
            now,
            0,
        );
        assert!(
            line.contains("read position src-root at 7292, old-src at 7292: KEEP ReadInSeveralSources: not delivered (")
                && line.ends_with("retention of 86400 s, in about 85800 s"),
            "{line}"
        );

        let partly = survey(&[("src-root", 42, 100)]);
        let line = file_line(
            &young,
            &Err(Kept::NotFullyRead {
                position: 100,
                size: 7292,
            }),
            &partly,
            Some(&policy),
            &host,
            now,
            0,
        );
        assert!(
            line.contains("KEEP NotFullyRead { position: 100, size: 7292 }: not delivered (7192 of its 7292 bytes"),
            "{line}"
        );
        let keep_for_good = Policy {
            delete_undelivered: false,
            ..host.clone()
        };
        let line = file_line(
            &young,
            &Err(Kept::NoReadPosition),
            &survey(&[]),
            Some(&policy),
            &keep_for_good,
            now,
            0,
        );
        assert!(
            line.contains("checksum 42, no read position: KEEP NoReadPosition")
                && line.ends_with("deleteUndelivered is false: kept for good"),
            "{line}"
        );

        let (old, now) = file(7_200, 7292, 42);
        let line = file_line(
            &old,
            &Ok(Verdict::Delivered {
                quiet: Duration::from_secs(3600),
            }),
            &read,
            Some(&policy),
            &host,
            now,
            0,
        );
        assert!(
            line.ends_with(
                "DELETE: delivered (read to its end in its source only) and unchanged for longer \
                 than the quiet period of 3600 s"
            ),
            "{line}"
        );
        let line = file_line(
            &old,
            &Ok(Verdict::Expired {
                why: "Vector has no read position for it".into(),
                retention: Duration::from_secs(3600),
            }),
            &survey(&[]),
            Some(&policy),
            &host,
            now,
            0,
        );
        assert!(
            line.ends_with(
                "DELETE UNDELIVERED: unchanged for longer than its retention of 3600 s; Vector \
                 has no read position for it"
            ),
            "{line}"
        );
        let line = file_line(
            &old,
            &Err(Kept::Error {
                message: "writer scan failed".into(),
            }),
            &read,
            Some(&policy),
            &host,
            now,
            0,
        );
        assert!(
            line.ends_with("KEEP Error { message: \"writer scan failed\" }"),
            "{line}"
        );
    }

    /// A pass that puts journaled files back deletes nothing: the file is kept in it, and the
    /// line says what the pass after it would do.
    #[test]
    fn a_pass_that_puts_files_back_keeps_every_file() {
        let (host, policy) = field_policy();
        let (old, now) = file(7_200, 7292, 42);
        let line = file_line(
            &old,
            &Ok(Verdict::Delivered {
                quiet: Duration::from_secs(3600),
            }),
            &survey(&[("src-root", 42, 7292)]),
            Some(&policy),
            &host,
            now,
            2,
        );
        assert!(
            line.ends_with(
                "read position src-root at 7292: KEEP in the next pass, which puts back 2 \
                 journaled file(s) and deletes nothing; the pass after it: DELETE: delivered \
                 (read to its end in its source only) and unchanged for longer than the quiet \
                 period of 3600 s"
            ),
            "{line}"
        );
    }

    #[test]
    fn a_source_line_shows_the_server_values_and_what_blocks_delivery() {
        let (host, policy) = field_policy();
        let mut source = FileSource {
            id: "src-root".into(),
            include: vec!["/var/log/hsm/*/*/*".into()],
            exclude: Vec::new(),
            fingerprint: crate::fingerprint::FingerprintSettings {
                max_line_bytes: 4_194_304,
                ..Default::default()
            },
            data_dir: Some(PathBuf::from("/var/lib/hsm-vector/data")),
            deletion_blockers: Vec::new(),
        };
        assert_eq!(
            source_line(&source, Some(&policy), &host),
            "source src-root: include [/var/log/hsm/*/*/*], exclude [], checkpoints \
             /var/lib/hsm-vector/data/src-root, maxLineBytes 4194304 (server 4194304), \
             retentionSecs 86400 (server 86400, never less than minRetentionSecs), \
             deleteOutsideRoot false; nothing keeps its files from counting as delivered"
        );
        source.deletion_blockers = vec!["sink 'x': no end-to-end acknowledgements".into()];
        let line = source_line(&source, None, &host);
        assert!(
            line.contains("no retention from the server: its files are kept (NoPolicy)")
                && line.ends_with(
                    "its files never count as delivered: sink 'x': no end-to-end acknowledgements"
                ),
            "{line}"
        );
    }
}
