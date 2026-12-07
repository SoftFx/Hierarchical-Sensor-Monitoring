//! Containers whose Docker log file has no size limit (#2034): one sensor per host,
//! `Docker/Containers without log size limit`.
//!
//! An unlimited container log grows until the container is removed, and nothing in HSM deletes
//! it: container logs are bounded only by Docker's own rotation. The facts this rests on (Docker
//! Engine, `docs.docker.com/engine/logging/` and the moby source):
//!
//! * `json-file` (the daemon's default driver) rotates only when `max-size` is set: without it the
//!   capacity is -1, unlimited, and `max-file` has no effect. A `max-size` that is set is a
//!   positive size (the driver refuses to start a container on anything else).
//! * `local` always rotates: 20 MB × 5 files by default, and a negative `max-size` is refused.
//! * `journald`, `syslog`, `fluentd`, `gelf`, `awslogs`, `splunk`, … and `none` write no growing
//!   file under `/var/lib/docker/containers`; the drivers that cannot be read back keep a local
//!   cache ("dual logging") that rotates at 20 MB × 5 by default.
//! * The daemon's defaults (`log-driver`, `log-opts` in `/etc/docker/daemon.json`) are copied into
//!   the container's `HostConfig.LogConfig` when it is created (moby `mergeAndVerifyLogConfig`,
//!   called by `daemon/create.go` before the container is stored), so the inspect shows the
//!   options the container really runs with. A daemon default added later reaches only the
//!   containers created after it: an older container keeps no limit until it is recreated, and
//!   this sensor keeps naming it until then.
//!
//! So the rule is: **`json-file` without a `max-size` option** is unlimited; every other driver,
//! and `json-file` with `max-size`, is not.
//!
//! The value is posted with status Ok; the warning is the default alert's notification (value >
//! 0, `alerts.rs`), as for the other Docker warnings.
//!
//! Pure: the state poll's observations in, the value to post out (only when the set changed), so
//! the edges are unit-tested without Docker or a collector.

use std::collections::{BTreeSet, HashMap};

use super::contract;
use super::engine::InspectLogConfig;

/// The one Docker log driver that writes a host file with no limit unless told otherwise.
pub const UNBOUNDED_DRIVER: &str = "json-file";
/// The `json-file` option that bounds it.
pub const MAX_SIZE_OPTION: &str = "max-size";
/// Containers named in the comment at most; the rest are counted.
pub const MAX_NAMED: usize = 20;

/// What a container's `HostConfig.LogConfig` says about its log file.
#[derive(Clone, Copy, Debug, Default, Eq, PartialEq)]
pub enum LogLimit {
    /// `json-file` without `max-size`: the file grows until the container is removed.
    Unbounded,
    /// A driver that rotates (`local`, `json-file` with `max-size`) or writes no host file.
    Bounded,
    /// The inspect carries no `LogConfig.Type`. The daemon always fills it in at create, so this is
    /// an unexpected answer, logged once, and treated like a failed inspect: the container keeps
    /// the limit last read for it, and one never read is named in the comment as not reported.
    #[default]
    NotReported,
}

/// Classify a container's log configuration.
pub fn classify(config: Option<&InspectLogConfig>) -> LogLimit {
    let Some(config) = config else {
        return LogLimit::NotReported;
    };
    match config.kind.as_str() {
        "" => LogLimit::NotReported,
        UNBOUNDED_DRIVER
            if !config
                .config
                .as_ref()
                .is_some_and(|options| options.contains_key(MAX_SIZE_OPTION)) =>
        {
            LogLimit::Unbounded
        }
        _ => LogLimit::Bounded,
    }
}

/// The sensor's path under the probe's module node.
pub fn path() -> String {
    format!("{}/{}", contract::ROOT, contract::LOG_LIMIT)
}

/// One monitored container as the state poll saw it.
#[derive(Clone, Debug)]
pub struct Seen {
    pub id: String,
    /// How the container is named in the comment: `<container> (<project>/<service>)`.
    pub label: String,
    /// `None` when its inspect failed this poll.
    pub limit: Option<LogLimit>,
}

/// The value to post: the labels of the containers without a limit, and of those whose limit is
/// not known (never read: a failed inspect or one without a log driver), each sorted.
#[derive(Clone, Debug, Default, Eq, PartialEq)]
pub struct Reading {
    pub unlimited: Vec<String>,
    pub unknown: Vec<String>,
}

/// `names` joined, at most [`MAX_NAMED`] of them, then `and N more`.
fn named(names: &[String]) -> String {
    let shown = names.len().min(MAX_NAMED);
    let mut text = names[..shown].join(", ");
    if names.len() > shown {
        text.push_str(&format!(" and {} more", names.len() - shown));
    }
    text
}

impl Reading {
    /// The number of containers known to have no limit. Containers whose limit is not known are not
    /// counted; the comment names them, so the count is visibly incomplete.
    pub fn value(&self) -> i32 {
        i32::try_from(self.unlimited.len()).unwrap_or(i32::MAX)
    }

    /// The containers without a limit by name, then `log driver not reported for: …` when some
    /// limit is not known; none when there is nothing to name. The value is always posted with
    /// status Ok: the warning is the alert's notification (`alerts.rs`), as for the other Docker
    /// warnings.
    pub fn comment(&self) -> Option<String> {
        let mut parts = Vec::new();
        if !self.unlimited.is_empty() {
            parts.push(named(&self.unlimited));
        }
        if !self.unknown.is_empty() {
            parts.push(format!(
                "log driver not reported for: {}",
                named(&self.unknown)
            ));
        }
        (!parts.is_empty()).then(|| parts.join("; "))
    }
}

/// Decides what to post after each state poll: a reading only when the set of containers without
/// a limit, or the set of those whose limit is not known, changed since the last successful post
/// (the first poll after start always posts).
#[derive(Debug, Default)]
pub struct LogLimitWatch {
    /// Container id → whether its log is unlimited, from its last inspect that named a log driver:
    /// a container whose inspect fails or names none keeps what it was.
    known: HashMap<String, bool>,
    /// What was last posted successfully.
    posted: Option<Reading>,
}

impl LogLimitWatch {
    /// The reading to post after this poll, or `None` when it is the one already posted. A container
    /// whose limit was never read and whose inspect failed or named no log driver is listed as
    /// unknown (the caller logs why): it is neither counted nor taken as limited, and it does not
    /// hold back the others.
    pub fn observe(&mut self, seen: &[Seen]) -> Option<Reading> {
        let mut unlimited = BTreeSet::new();
        let mut unknown = BTreeSet::new();
        for container in seen {
            let is_unlimited = match container.limit {
                Some(limit @ (LogLimit::Unbounded | LogLimit::Bounded)) => {
                    let is_unlimited = limit == LogLimit::Unbounded;
                    self.known.insert(container.id.clone(), is_unlimited);
                    is_unlimited
                }
                // No answer, or one without a log driver: unknown, like a failed inspect.
                Some(LogLimit::NotReported) | None => match self.known.get(&container.id) {
                    Some(&is_unlimited) => is_unlimited,
                    None => {
                        unknown.insert(container.label.clone());
                        false
                    }
                },
            };
            if is_unlimited {
                unlimited.insert(container.label.clone());
            }
        }
        self.known
            .retain(|id, _| seen.iter().any(|container| &container.id == id));
        let reading = Reading {
            unlimited: unlimited.into_iter().collect(),
            unknown: unknown.into_iter().collect(),
        };
        (self.posted.as_ref() != Some(&reading)).then_some(reading)
    }

    /// `reading` was posted: the next one is posted only when it differs.
    pub fn posted(&mut self, reading: Reading) {
        self.posted = Some(reading);
    }

    /// What was last posted successfully.
    #[cfg(test)]
    pub(crate) fn last_posted(&self) -> Option<&Reading> {
        self.posted.as_ref()
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::probe_only::docker::engine::ContainerInspect;

    /// The `LogConfig` of an inspect body, parsed as the probe parses the daemon's answer.
    fn log_config(host_config: &str) -> Option<InspectLogConfig> {
        let inspect: ContainerInspect =
            serde_json::from_str(&format!(r#"{{"HostConfig": {host_config}}}"#)).unwrap();
        inspect.host_config.log_config
    }

    fn classify_json(host_config: &str) -> LogLimit {
        classify(log_config(host_config).as_ref())
    }

    #[test]
    fn json_file_without_max_size_is_unbounded() {
        // The daemon's default as `docker inspect` shows it on a host without log-opts.
        assert_eq!(
            classify_json(r#"{"LogConfig": {"Type": "json-file", "Config": {}}}"#),
            LogLimit::Unbounded
        );
        assert_eq!(
            classify_json(r#"{"LogConfig": {"Type": "json-file", "Config": null}}"#),
            LogLimit::Unbounded
        );
        assert_eq!(
            classify_json(r#"{"LogConfig": {"Type": "json-file"}}"#),
            LogLimit::Unbounded
        );
        // max-file alone does nothing without max-size.
        assert_eq!(
            classify_json(r#"{"LogConfig": {"Type": "json-file", "Config": {"max-file": "3"}}}"#),
            LogLimit::Unbounded
        );
    }

    #[test]
    fn json_file_with_max_size_is_bounded() {
        assert_eq!(
            classify_json(
                r#"{"LogConfig": {"Type": "json-file", "Config": {"max-size": "10m", "max-file": "3"}}}"#
            ),
            LogLimit::Bounded
        );
        assert_eq!(
            classify_json(
                r#"{"LogConfig": {"Type": "json-file", "Config": {"max-size": "100k"}}}"#
            ),
            LogLimit::Bounded
        );
    }

    #[test]
    fn local_and_drivers_without_a_host_file_are_bounded() {
        for driver in [
            "local", "journald", "none", "syslog", "fluentd", "gelf", "awslogs", "splunk",
        ] {
            assert_eq!(
                classify_json(&format!(
                    r#"{{"LogConfig": {{"Type": "{driver}", "Config": {{}}}}}}"#
                )),
                LogLimit::Bounded,
                "{driver}"
            );
        }
    }

    #[test]
    fn a_missing_log_config_is_not_reported_not_unbounded() {
        assert_eq!(classify_json(r#"{}"#), LogLimit::NotReported);
        assert_eq!(
            classify_json(r#"{"LogConfig": null}"#),
            LogLimit::NotReported
        );
        assert_eq!(
            classify_json(r#"{"LogConfig": {"Type": "", "Config": {}}}"#),
            LogLimit::NotReported
        );
        // An inspect without a HostConfig at all.
        let inspect: ContainerInspect = serde_json::from_str("{}").unwrap();
        assert_eq!(
            classify(inspect.host_config.log_config.as_ref()),
            LogLimit::NotReported
        );
    }

    #[test]
    fn an_option_value_of_another_type_does_not_fail_the_inspect() {
        // The rest of the inspect (status, restarts, OOM) must never be lost to this field.
        assert_eq!(
            classify_json(r#"{"LogConfig": {"Type": "json-file", "Config": {"max-size": 10}}}"#),
            LogLimit::Bounded
        );
    }

    fn seen(id: &str, label: &str, limit: Option<LogLimit>) -> Seen {
        Seen {
            id: id.into(),
            label: label.into(),
            limit,
        }
    }

    /// Post as the source does after a successful post.
    fn post(watch: &mut LogLimitWatch, seen: &[Seen]) -> Option<Reading> {
        let reading = watch.observe(seen)?;
        watch.posted(reading.clone());
        Some(reading)
    }

    #[test]
    fn the_first_poll_posts_and_an_unchanged_set_is_not_posted_again() {
        let mut watch = LogLimitWatch::default();
        let poll = [
            seen("a", "web-1 (app/web)", Some(LogLimit::Unbounded)),
            seen("b", "db-1 (app/db)", Some(LogLimit::Bounded)),
        ];
        let first = post(&mut watch, &poll).expect("the first poll posts");
        assert_eq!(first.value(), 1);
        assert_eq!(first.comment().as_deref(), Some("web-1 (app/web)"));
        assert_eq!(post(&mut watch, &poll), None);
        assert_eq!(post(&mut watch, &poll), None);
    }

    #[test]
    fn a_change_of_the_set_is_posted_and_all_limited_is_ok_and_quiet() {
        let mut watch = LogLimitWatch::default();
        post(
            &mut watch,
            &[
                seen("a", "web-1 (app/web)", Some(LogLimit::Unbounded)),
                seen("b", "db-1 (app/db)", Some(LogLimit::Bounded)),
            ],
        )
        .unwrap();
        // A second container without a limit appears: posted, both named, sorted.
        let two = post(
            &mut watch,
            &[
                seen("a", "web-1 (app/web)", Some(LogLimit::Unbounded)),
                seen("b", "db-1 (app/db)", Some(LogLimit::Bounded)),
                seen("c", "cache-1 (app/cache)", Some(LogLimit::Unbounded)),
            ],
        )
        .expect("a new unlimited container is a change");
        assert_eq!(two.value(), 2);
        assert_eq!(
            two.comment().as_deref(),
            Some("cache-1 (app/cache), web-1 (app/web)")
        );
        // Both recreated with max-size (new ids): Ok, value 0, no comment.
        let fixed = post(
            &mut watch,
            &[
                seen("d", "web-1 (app/web)", Some(LogLimit::Bounded)),
                seen("b", "db-1 (app/db)", Some(LogLimit::Bounded)),
                seen("e", "cache-1 (app/cache)", Some(LogLimit::Bounded)),
            ],
        )
        .expect("the fix is a change");
        assert_eq!(fixed.value(), 0);
        assert_eq!(fixed.comment(), None);
        // And stays quiet.
        assert_eq!(
            post(
                &mut watch,
                &[
                    seen("d", "web-1 (app/web)", Some(LogLimit::Bounded)),
                    seen("b", "db-1 (app/db)", Some(LogLimit::Bounded)),
                ],
            ),
            None
        );
    }

    #[test]
    fn a_recreate_with_the_same_name_and_config_is_not_a_change() {
        let mut watch = LogLimitWatch::default();
        post(
            &mut watch,
            &[seen("a", "web-1 (app/web)", Some(LogLimit::Unbounded))],
        )
        .unwrap();
        assert_eq!(
            post(
                &mut watch,
                &[seen("z", "web-1 (app/web)", Some(LogLimit::Unbounded))]
            ),
            None
        );
    }

    #[test]
    fn a_failed_post_is_posted_again_at_the_next_poll() {
        let mut watch = LogLimitWatch::default();
        let poll = [seen("a", "web-1 (app/web)", Some(LogLimit::Unbounded))];
        // Not marked posted: the collector refused it.
        assert!(watch.observe(&poll).is_some());
        assert!(watch.observe(&poll).is_some());
    }

    #[test]
    fn a_failed_inspect_keeps_the_known_limit_and_an_unknown_one_is_named() {
        let mut watch = LogLimitWatch::default();
        post(
            &mut watch,
            &[
                seen("a", "web-1 (app/web)", Some(LogLimit::Unbounded)),
                seen("b", "db-1 (app/db)", Some(LogLimit::Bounded)),
            ],
        )
        .unwrap();
        // a's inspect fails: still unlimited, so nothing changed and nothing is posted (it would
        // otherwise drop out of the list as if fixed).
        assert_eq!(
            post(
                &mut watch,
                &[
                    seen("a", "web-1 (app/web)", None),
                    seen("b", "db-1 (app/db)", Some(LogLimit::Bounded)),
                ],
            ),
            None
        );
        // A new container whose inspect fails: not counted, named as unknown.
        let partial = post(
            &mut watch,
            &[
                seen("a", "web-1 (app/web)", Some(LogLimit::Unbounded)),
                seen("n", "new-1 (app/new)", None),
            ],
        )
        .expect("the unknown set changed");
        assert_eq!(partial.value(), 1);
        assert_eq!(partial.unknown, vec!["new-1 (app/new)".to_string()]);
        // Once its inspect answers the change is posted.
        let reading = post(
            &mut watch,
            &[
                seen("a", "web-1 (app/web)", Some(LogLimit::Unbounded)),
                seen("n", "new-1 (app/new)", Some(LogLimit::Unbounded)),
            ],
        )
        .expect("the new container is known now");
        assert_eq!(reading.value(), 2);
    }

    #[test]
    fn an_inspect_without_a_log_config_keeps_the_known_limit() {
        let mut watch = LogLimitWatch::default();
        post(
            &mut watch,
            &[seen("a", "web-1 (app/web)", Some(LogLimit::Unbounded))],
        )
        .unwrap();
        // The next inspect reports no LogConfig: still unlimited, nothing changed, no Ok 0.
        assert_eq!(
            post(
                &mut watch,
                &[seen("a", "web-1 (app/web)", Some(LogLimit::NotReported))]
            ),
            None
        );
        // And it stays known as unlimited: a later removal is a change to 0.
        let reading = post(&mut watch, &[]).expect("the removal is a change");
        assert_eq!(reading.value(), 0);
    }

    #[test]
    fn a_container_that_never_reports_a_driver_does_not_freeze_the_others() {
        let mut watch = LogLimitWatch::default();
        // n never names its log driver (an old daemon, a trimmed capture): the known unlimited one
        // is still posted, and the comment says the count leaves n out.
        let reading = post(
            &mut watch,
            &[
                seen("a", "web-1 (app/web)", Some(LogLimit::Unbounded)),
                seen("n", "new-1 (app/new)", Some(LogLimit::NotReported)),
            ],
        )
        .expect("the known containers are posted");
        assert_eq!(reading.value(), 1);
        assert_eq!(
            reading.comment().as_deref(),
            Some("web-1 (app/web); log driver not reported for: new-1 (app/new)")
        );
        // Unchanged: quiet.
        assert_eq!(
            post(
                &mut watch,
                &[
                    seen("a", "web-1 (app/web)", Some(LogLimit::Unbounded)),
                    seen("n", "new-1 (app/new)", Some(LogLimit::NotReported)),
                ],
            ),
            None
        );
        // Another unlimited container while n stays unknown: posted, not frozen.
        let two = post(
            &mut watch,
            &[
                seen("a", "web-1 (app/web)", Some(LogLimit::Unbounded)),
                seen("c", "cache-1 (app/cache)", Some(LogLimit::Unbounded)),
                seen("n", "new-1 (app/new)", Some(LogLimit::NotReported)),
            ],
        )
        .expect("a change of the known set is posted");
        assert_eq!(two.value(), 2);
        // A clean 0 with an unknown container says so: never a confident 0.
        let zero = post(
            &mut watch,
            &[
                seen("a", "web-1 (app/web)", Some(LogLimit::Bounded)),
                seen("c", "cache-1 (app/cache)", Some(LogLimit::Bounded)),
                seen("n", "new-1 (app/new)", Some(LogLimit::NotReported)),
            ],
        )
        .expect("posted");
        assert_eq!(zero.value(), 0);
        assert_eq!(
            zero.comment().as_deref(),
            Some("log driver not reported for: new-1 (app/new)")
        );
        // Once n reports a driver the unknown set changed: posted, the comment cleared.
        let known = post(
            &mut watch,
            &[
                seen("a", "web-1 (app/web)", Some(LogLimit::Bounded)),
                seen("c", "cache-1 (app/cache)", Some(LogLimit::Bounded)),
                seen("n", "new-1 (app/new)", Some(LogLimit::Bounded)),
            ],
        )
        .expect("the unknown set changed");
        assert_eq!(known.value(), 0);
        assert_eq!(known.comment(), None);
    }

    #[test]
    fn removed_containers_are_forgotten() {
        let mut watch = LogLimitWatch::default();
        post(
            &mut watch,
            &[seen("a", "web-1 (app/web)", Some(LogLimit::Unbounded))],
        )
        .unwrap();
        let reading = post(&mut watch, &[]).expect("a removed container is a change");
        assert_eq!(reading.value(), 0);
        assert!(watch.known.is_empty());
    }

    #[test]
    fn the_comment_names_at_most_max_named_containers() {
        let reading = Reading {
            unlimited: (0..MAX_NAMED + 3).map(|i| format!("c{i:02}")).collect(),
            ..Reading::default()
        };
        let comment = reading.comment().unwrap();
        assert!(comment.starts_with("c00, c01, "), "{comment}");
        assert!(comment.ends_with(" and 3 more"), "{comment}");
        assert_eq!(comment.matches(", ").count(), MAX_NAMED - 1);
        assert_eq!(reading.value(), 23);

        // The unknown ones are capped the same way, after the unlimited ones.
        let reading = Reading {
            unlimited: vec!["a".into()],
            unknown: (0..MAX_NAMED + 1).map(|i| format!("u{i:02}")).collect(),
        };
        let comment = reading.comment().unwrap();
        assert!(
            comment.starts_with("a; log driver not reported for: u00, "),
            "{comment}"
        );
        assert!(comment.ends_with(" and 1 more"), "{comment}");
        assert_eq!(reading.value(), 1);
    }

    #[test]
    fn the_path_is_beside_the_project_nodes() {
        // A Compose project segment is [A-Za-z0-9_-] only, so a name with spaces never collides.
        assert_eq!(path(), "Docker/Containers without log size limit");
        assert!(contract::LOG_LIMIT.contains(' '));
    }
}
