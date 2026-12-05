//! The host log configuration (#2040, part L3): the probe fetches what the server composes for this
//! host's Vector and hands it to the root helper `hsm-linux-probe-logs`.
//!
//! The helper is sandboxed without any network (`IPAddressDeny=any`, `AF_UNIX` only); the probe has
//! the network and the product key. So:
//!
//! 1. the server names the version it wants in the directive `log-configuration:<version>` (or
//!    `log-configuration:none`: nothing to ship). Directives come only to a client that states
//!    `X-Agent-Version`, which the probe does while product logs are on; they arrive on the
//!    collector's send or session thread, where [`Inbox::receive`] only records the latest one;
//! 2. this source (its own thread, so the collector's threads never wait for it) waits until the
//!    directive has held for [`DEBOUNCE`], then fetches `GET /api/agent/log-configuration` through
//!    the collector ([`hsm_collector::Collector::server_get`]: the collector's own server address,
//!    TLS settings, request timeout and key), at most [`MAX_BYTES`];
//! 3. checks it is a host configuration as the helper reads it
//!    (`hsm_linux_probe_logs::host_config::HostConfiguration::parse`), and writes it atomically to
//!    the handover file the helper reads ([`write_handover`]: `0600`, owned by the probe's user, a
//!    regular file renamed into place, no link followed);
//! 4. keeps what is in effect on any failure (an answer other than 200, no answer, a body over the
//!    limit or not a configuration) and tries again after a backoff from [`FIRST_RETRY`] to
//!    [`MAX_RETRY`], or at once when the directive names another version;
//! 5. reports a failure in [`Delivery::problem`], which the `Configuration` sensor
//!    (`product_logs`) posts as an Error, and logs it once per distinct reason.
//!
//! `log-configuration:none` is handed over as an empty configuration with the version `none`: the
//! helper then stops Vector and removes its files (a missing handover would leave Vector running
//! what it had). The same version again changes nothing, and so does a 304 when the file in place
//! holds the wanted version; any other 304 (the server sends none) is a failure like a 503.

use std::fs;
use std::io::{self, Write as _};
use std::path::{Path, PathBuf};
use std::sync::{Arc, Mutex};
use std::time::{Duration, Instant};

use hsm_collector::Collector;
use hsm_linux_probe_io::clock::monotonic_ns;
use hsm_linux_probe_logs::host_config::{self, HostConfiguration};

use super::Source;
use crate::config::ProductLogsConfig;
use crate::logging::Logger;

/// The directive's name.
pub const DIRECTIVE: &str = "log-configuration";
/// The directive's argument when there is nothing to ship.
pub const NOTHING: &str = "none";
/// Where the configuration is fetched. `platform`: the server keys compositions by platform from
/// part W2 on (a missing value is linux); a server before it ignores the argument.
pub const PATH: &str = "/api/agent/log-configuration?platform=linux";
/// The largest configuration the probe fetches: 4 MiB, a quarter of what the helper reads
/// (`host_config::MAX_BYTES`, the server's guard `HostConfigurationSchema.MaxConfigurationBytes`).
///
/// The memory budget: the probe runs under `MemoryMax=64M` and resides in 5–20 MiB. During a fetch
/// the collector's buffer (`std::string`, grown geometrically: up to 2x the body), the copy handed
/// to Rust (made while that buffer lives), and then the text with its parsed form are held at
/// once: about 5x the body at the peak, 20 MiB at this limit, 80 MiB at the helper's 16 (an
/// OOM-kill, a restart, the same directive again: a crash loop that takes every probe sensor
/// with it).
///
/// What the server composes stays far below: one shared `pipeline.json` whose rules' transforms
/// are capped at 256 KiB per host (`ProductLogsValidator.MaxHostRulesBytes`; about 28 KB in the
/// golden `tests/contracts/product-logs/host-configuration.json`), plus one file of about 0.5 KB
/// per source, at most 100 sources (`MaxSources`). A product needs sources of about 37 KB each,
/// hundreds of long masks, to reach the limit; such a configuration is refused here
/// ("not fetched: … larger than 4194304 bytes" in `Configuration`) and the one in effect stays.
pub const MAX_BYTES: usize = 4 << 20;
const _: () = assert!(MAX_BYTES < host_config::MAX_BYTES as usize);
/// The handover file, in [`handover_dir`]; the helper's `--host-configuration` default.
pub const FILE_NAME: &str = "host-configuration.json";
/// The folder of the handover file, under the probe's state directory.
pub const DIR_NAME: &str = "product-logs";
/// How long a directive must hold before it is acted on: a burst of answers carrying changing
/// versions (a rule edited twice in a row) costs one fetch.
pub const DEBOUNCE: Duration = Duration::from_secs(2);
pub const FIRST_RETRY: Duration = Duration::from_secs(30);
pub const MAX_RETRY: Duration = Duration::from_secs(10 * 60);
/// How often the source looks at the inbox.
const TICK: Duration = Duration::from_secs(1);
/// Ends a problem's reason and names the delay before the next try.
const RETRY_NOTE: &str = "; tried again in ";
/// At most this much of a refusal's text is reported.
const MAX_REASON: usize = 300;

/// What the server wants this host to run.
#[derive(Clone, Debug, PartialEq, Eq)]
pub enum Wanted {
    /// `log-configuration:none`: nothing to ship.
    Nothing,
    /// `log-configuration:<version>`.
    Version(String),
}

impl Wanted {
    /// The version as the helper and the sensor name it.
    pub fn version(&self) -> &str {
        match self {
            Wanted::Nothing => NOTHING,
            Wanted::Version(version) => version,
        }
    }
}

/// The directive `log-configuration:<payload>`: `None` for another directive, an error for a
/// payload that is not a version (1–64 of letters, digits, `.`, `_`, `-`).
pub fn parse_directive(verb: &str, payload: &str) -> Option<Result<Wanted, String>> {
    if verb != DIRECTIVE {
        return None;
    }
    let payload = payload.trim();
    if payload == NOTHING {
        return Some(Ok(Wanted::Nothing));
    }
    let valid = (1..=64).contains(&payload.len())
        && payload
            .bytes()
            .all(|b| b.is_ascii_alphanumeric() || b == b'.' || b == b'_' || b == b'-');
    Some(if valid {
        Ok(Wanted::Version(payload.to_string()))
    } else {
        Err(format!(
            "the server's directive {DIRECTIVE}:{} names no version",
            printable(payload, 70)
        ))
    })
}

/// The latest directive, written by the collector's thread and read by this source.
#[derive(Debug, Default)]
pub struct Inbox {
    wanted: Option<Wanted>,
    /// When `wanted` last changed.
    changed_at: Option<Instant>,
    /// A directive that named no version, until one does.
    refused: Option<String>,
}

pub type SharedInbox = Arc<Mutex<Inbox>>;

impl Inbox {
    /// Record a directive (on the collector's thread: no I/O, no logging, one short lock). The
    /// same version again changes nothing, so the server's repeats do not restart the debounce.
    pub fn receive(inbox: &Mutex<Inbox>, verb: &str, payload: &str, now: Instant) {
        let Some(parsed) = parse_directive(verb, payload) else {
            return;
        };
        let mut inbox = inbox.lock().unwrap_or_else(|p| p.into_inner());
        match parsed {
            Ok(wanted) => {
                inbox.refused = None;
                if inbox.wanted.as_ref() != Some(&wanted) {
                    inbox.wanted = Some(wanted);
                    inbox.changed_at = Some(now);
                }
            }
            Err(reason) => inbox.refused = Some(reason),
        }
    }
}

/// What has been handed to the helper.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct HandedOver {
    pub version: String,
    /// `CLOCK_MONOTONIC` when the file was in place: a helper status from a pass that began later
    /// has read it.
    pub at_mono_ns: u64,
}

/// What the `Configuration` sensor needs to know of the delivery.
#[derive(Clone, Debug, Default, PartialEq, Eq)]
pub struct Delivery {
    /// What the server wants (the latest directive).
    pub wanted: Option<Wanted>,
    pub handed_over: Option<HandedOver>,
    /// Why the wanted configuration is not handed over: the last fetch failed, or the server's
    /// directive named no version. `None` once it is handed over.
    pub problem: Option<String>,
}

pub type SharedDelivery = Arc<Mutex<Delivery>>;

/// One GET of the configuration: the HTTP status and the body, or why there is none.
pub type Answer = Result<(u16, Vec<u8>), String>;

/// Gets the configuration from the server.
pub trait Fetch: Send {
    fn fetch(&self) -> Answer;
}

/// The real fetch: through the collector, which uses its own server address, TLS settings,
/// request timeout and key. A stop request ends a transfer within about a second.
pub struct CollectorFetch<'c> {
    pub collector: &'c Collector,
    /// Ends a transfer when it answers true: the probe's stop request.
    pub should_cancel: fn() -> bool,
}

impl Fetch for CollectorFetch<'_> {
    fn fetch(&self) -> Answer {
        self.collector
            .server_get(PATH, MAX_BYTES, &self.should_cancel)
            .map(|answer| (answer.status, answer.body))
            .map_err(|error| error.to_string())
    }
}

/// The source that fetches and hands over.
pub struct Fetcher<F> {
    inbox: SharedInbox,
    delivery: SharedDelivery,
    fetch: F,
    dir: PathBuf,
    /// The directive a completed fetch answered (200 handed over, or a 304 over it): not fetched again until
    /// the directive changes.
    settled: Option<Wanted>,
    /// The directive the backoff below belongs to.
    attempted: Option<Wanted>,
    next_attempt: Option<Instant>,
    retry: Duration,
    /// Why the wanted version is not handed over: the last fetch failed.
    failure: Option<String>,
    /// The last reason logged, so a repeat is not logged again.
    logged: Option<String>,
}

/// The handover folder: `$STATE_DIRECTORY/product-logs` (systemd's `StateDirectory=`, its first
/// entry), else `/var/lib/hsm-linux-probe/product-logs`, where the helper reads by default.
pub fn handover_dir(state_directory: Option<&std::ffi::OsStr>) -> PathBuf {
    super::docker::state::default_state_path(state_directory).with_file_name(DIR_NAME)
}

/// Before Start, when `productLogs.enabled`: [`listen`] with the probe's stop request as the
/// cancel check and the handover in [`handover_dir`]. A collector that refuses is one ERROR and no
/// fetch: the helper keeps what it has, and the other product logs sensors still run.
pub fn register<'c>(
    collector: &'c Collector,
    config: &ProductLogsConfig,
    agent_version: &str,
    logger: &Logger,
) -> Option<(Box<dyn Source + 'c>, SharedDelivery)> {
    if !config.enabled {
        return None;
    }
    let dir = handover_dir(std::env::var_os("STATE_DIRECTORY").as_deref());
    match listen(
        collector,
        agent_version,
        crate::shutdown::is_requested,
        dir.clone(),
    ) {
        Ok((fetcher, delivery)) => {
            logger.info(format!(
                "product logs: the host configuration is fetched on the server's {DIRECTIVE} \
                 directive and handed over in {}",
                dir.join(FILE_NAME).display()
            ));
            Some((Box::new(fetcher), delivery))
        }
        Err(error) => {
            logger.error(format!(
                "product logs: cannot listen for the server's {DIRECTIVE} directive ({error}); \
                 the host configuration is not fetched"
            ));
            None
        }
    }
}

/// Before Start: state `X-Agent-Version` (the server sends directives only to a client that does)
/// and `X-Agent-Platform: linux` on every request, record the server's `log-configuration`
/// directives, and return the source that fetches into `dir` and the delivery the `Configuration`
/// sensor shows.
pub fn listen<'c>(
    collector: &'c Collector,
    agent_version: &str,
    should_cancel: fn() -> bool,
    dir: PathBuf,
) -> hsm_collector::Result<(Fetcher<CollectorFetch<'c>>, SharedDelivery)> {
    let inbox = SharedInbox::default();
    collector.set_extra_request_header("X-Agent-Version", agent_version)?;
    collector.set_extra_request_header("X-Agent-Platform", "linux")?;
    let receiving = Arc::clone(&inbox);
    collector.set_directive_handler(move |verb, payload| {
        Inbox::receive(&receiving, verb, payload, Instant::now())
    })?;
    let delivery = SharedDelivery::default();
    let fetcher = Fetcher::new(
        inbox,
        Arc::clone(&delivery),
        CollectorFetch {
            collector,
            should_cancel,
        },
        dir,
    );
    Ok((fetcher, delivery))
}

impl<F: Fetch> Fetcher<F> {
    /// `dir` holds the handover file; one already there (from before a restart) counts as handed
    /// over, so the same directive again fetches nothing.
    pub fn new(inbox: SharedInbox, delivery: SharedDelivery, fetch: F, dir: PathBuf) -> Self {
        let in_place = read_handed_over(&dir.join(FILE_NAME));
        if let Some(version) = in_place {
            delivery
                .lock()
                .unwrap_or_else(|p| p.into_inner())
                .handed_over = Some(HandedOver {
                version,
                at_mono_ns: 0,
            });
        }
        Self {
            inbox,
            delivery,
            fetch,
            dir,
            settled: None,
            attempted: None,
            next_attempt: None,
            retry: FIRST_RETRY,
            failure: None,
            logged: None,
        }
    }

    /// One look at the inbox, at most one fetch, and one report: the problem of this step is one
    /// text (a refused directive first, then the last fetch's failure), so a retry neither flips the
    /// `Configuration` sensor between two texts nor logs a reason again.
    pub fn step(&mut self, now: Instant, logger: &Logger) {
        let (wanted, changed_at, refused) = {
            let inbox = self.inbox.lock().unwrap_or_else(|p| p.into_inner());
            (
                inbox.wanted.clone(),
                inbox.changed_at,
                inbox.refused.clone(),
            )
        };
        let handed_over = {
            let mut delivery = self.delivery.lock().unwrap_or_else(|p| p.into_inner());
            delivery.wanted = wanted.clone();
            delivery.handed_over.clone()
        };
        if let Some(wanted) = wanted {
            self.attempt(wanted, handed_over, changed_at, now, logger);
        }
        // A refused directive leaves what is wanted and in effect; it says why the server's
        // latest word is ignored.
        let problem = match (refused, &self.failure) {
            (Some(refused), Some(failure)) => Some(format!("{refused}; {failure}")),
            (Some(refused), None) => Some(refused),
            (None, failure) => failure.clone(),
        };
        self.report(problem, logger);
    }

    /// Fetch `wanted` when it is not handed over yet, has held for [`DEBOUNCE`] and its backoff is
    /// over; keeps the failure in `self.failure` until it is handed over or another is wanted.
    fn attempt(
        &mut self,
        wanted: Wanted,
        handed_over: Option<HandedOver>,
        changed_at: Option<Instant>,
        now: Instant,
        logger: &Logger,
    ) {
        if handed_over.as_ref().map(|h| h.version.as_str()) == Some(wanted.version())
            || self.settled.as_ref() == Some(&wanted)
        {
            self.failure = None;
            return;
        }
        if self.attempted.as_ref() != Some(&wanted) {
            // Another version: the old one's failure and backoff no longer apply.
            self.attempted = Some(wanted.clone());
            self.next_attempt = None;
            self.retry = FIRST_RETRY;
            self.failure = None;
        }
        if changed_at.is_some_and(|at| now.saturating_duration_since(at) < DEBOUNCE) {
            return;
        }
        if self.next_attempt.is_some_and(|next| now < next) {
            return;
        }
        match self.deliver(&wanted, logger) {
            Ok(()) => {
                self.settled = Some(wanted);
                self.next_attempt = None;
                self.retry = FIRST_RETRY;
                self.failure = None;
            }
            Err(reason) => {
                self.next_attempt = Some(now + self.retry);
                self.failure = Some(format!(
                    "not fetched: {reason}{RETRY_NOTE}{} s",
                    self.retry.as_secs()
                ));
                self.retry = (self.retry * 2).min(MAX_RETRY);
            }
        }
    }

    /// Fetch (or, for `none`, make) the configuration and hand it over. One parse only (see
    /// [`MAX_BYTES`] for the memory budget).
    fn deliver(&mut self, wanted: &Wanted, logger: &Logger) -> Result<(), String> {
        let (text, version) = match wanted {
            Wanted::Nothing => (
                serde_json::to_string(&HostConfiguration {
                    version: NOTHING.to_string(),
                    ..HostConfiguration::default()
                })
                .map_err(|error| format!("cannot render the empty configuration: {error}"))?,
                NOTHING.to_string(),
            ),
            Wanted::Version(version) => match self.fetch.fetch()? {
                (200, body) => {
                    let text = String::from_utf8(body)
                        .map_err(|_| "the server's answer is not UTF-8 text".to_string())?;
                    // The version is what the helper will report.
                    let sent = HostConfiguration::parse(&text)
                        .map_err(|error| format!("the server's answer is refused: {error}"))?
                        .version;
                    if sent != *version {
                        logger.info(format!(
                            "product logs: the server sent host configuration {sent} for the \
                             directive's {version}"
                        ));
                    }
                    (text, sent)
                }
                (304, _) => {
                    // The server never sends one (no conditional request is made); a proxy might.
                    // "Not modified" is only true when the file in place, as the helper reads it,
                    // holds the wanted version; else nothing is in effect for it: retried.
                    let in_place = read_handed_over(&self.dir.join(FILE_NAME));
                    if in_place.as_deref() != Some(version.as_str()) {
                        return Err(format!(
                            "unexpected 304 from the server: no handover of {version} is in place"
                        ));
                    }
                    self.delivery
                        .lock()
                        .unwrap_or_else(|p| p.into_inner())
                        .handed_over = Some(HandedOver {
                        version: version.clone(),
                        // When it was written is not known: not compared with the helper's passes.
                        at_mono_ns: 0,
                    });
                    return Ok(());
                }
                (status, body) => {
                    let reason = printable(&String::from_utf8_lossy(&body), MAX_REASON);
                    return Err(if reason.is_empty() {
                        format!("the server answered {status}")
                    } else {
                        format!("the server answered {status}: {reason}")
                    });
                }
            },
        };
        write_handover(&self.dir, &text).map_err(|error| {
            format!(
                "cannot write {}: {error}",
                self.dir.join(FILE_NAME).display()
            )
        })?;
        let at_mono_ns = monotonic_ns();
        logger.info(format!(
            "product logs: host configuration {version} handed to the helper ({})",
            self.dir.join(FILE_NAME).display()
        ));
        self.delivery
            .lock()
            .unwrap_or_else(|p| p.into_inner())
            .handed_over = Some(HandedOver {
            version,
            at_mono_ns,
        });
        Ok(())
    }

    /// Publish `problem` for the `Configuration` sensor; log it when its reason changes (the retry
    /// delay it names grows, and does not make a new WARN), and log the recovery once.
    fn report(&mut self, problem: Option<String>, logger: &Logger) {
        let reason = problem
            .as_deref()
            .map(|p| p.split(RETRY_NOTE).next().unwrap_or(p).to_string());
        if reason != self.logged {
            match &problem {
                Some(problem) => logger.warn(format!(
                    "product logs: the host configuration the server wants is not handed over: \
                     {problem} (what is in effect stays)"
                )),
                None if self.logged.is_some() => logger
                    .info("product logs: the host configuration the server wants is handed over"),
                None => {}
            }
            self.logged = reason;
        }
        self.delivery
            .lock()
            .unwrap_or_else(|p| p.into_inner())
            .problem = problem;
    }
}

impl<F: Fetch> Source for Fetcher<F> {
    fn name(&self) -> &'static str {
        "log configuration"
    }

    fn period(&self) -> Duration {
        TICK
    }

    fn sample(&mut self, logger: &Logger) {
        self.step(Instant::now(), logger);
    }
}

/// The version of the handover file in place, when the probe wrote one before.
fn read_handed_over(path: &Path) -> Option<String> {
    #[cfg(unix)]
    {
        // SAFETY: geteuid has no preconditions.
        let me = unsafe { libc::geteuid() };
        HostConfiguration::read_from(path, &[me])
            .ok()
            .map(|configuration| configuration.version)
    }
    #[cfg(not(unix))]
    {
        let _ = path;
        None
    }
}

/// Write `text` as the handover file in `dir`, atomically: a new temp file (`O_EXCL`, so nothing
/// put there is followed or reused), mode `0600` (the helper refuses group or other bits; the
/// file holds the log store's logins), synced, renamed over the file, and the folder synced. The
/// folder is made `0700` when missing and must be a folder of this user, not a link.
#[cfg(unix)]
pub fn write_handover(dir: &Path, text: &str) -> io::Result<()> {
    use std::os::unix::fs::{DirBuilderExt, MetadataExt, OpenOptionsExt, PermissionsExt};

    match fs::symlink_metadata(dir) {
        Ok(metadata) => {
            // SAFETY: geteuid has no preconditions.
            let me = unsafe { libc::geteuid() };
            if !metadata.file_type().is_dir() || metadata.uid() != me {
                return Err(io::Error::other(format!(
                    "{} is not a folder of this user",
                    dir.display()
                )));
            }
        }
        Err(error) if error.kind() == io::ErrorKind::NotFound => {
            fs::DirBuilder::new().mode(0o700).create(dir)?;
        }
        Err(error) => return Err(error),
    }
    let target = dir.join(FILE_NAME);
    let temp = dir.join(format!(".{FILE_NAME}.tmp"));
    // A temp file left by a write that did not finish.
    match fs::remove_file(&temp) {
        Err(error) if error.kind() != io::ErrorKind::NotFound => return Err(error),
        _ => {}
    }
    let written = (|| {
        let mut file = fs::OpenOptions::new()
            .write(true)
            .create_new(true)
            .mode(0o600)
            .custom_flags(libc::O_NOFOLLOW | libc::O_CLOEXEC)
            .open(&temp)?;
        file.set_permissions(fs::Permissions::from_mode(0o600))?;
        file.write_all(text.as_bytes())?;
        file.sync_all()?;
        fs::rename(&temp, &target)?;
        fs::File::open(dir)?.sync_all()
    })();
    if written.is_err() {
        let _ = fs::remove_file(&temp);
    }
    written
}

#[cfg(not(unix))]
pub fn write_handover(_dir: &Path, _text: &str) -> io::Result<()> {
    Err(io::Error::other("the handover is written on Linux only"))
}

/// Text from the network, for a sensor and the log: control characters replaced by `?`, cut.
fn printable(text: &str, max: usize) -> String {
    let mut out: String = text
        .trim()
        .chars()
        .map(|c| if c.is_control() { '?' } else { c })
        .take(max)
        .collect();
    if text.trim().chars().count() > max {
        out.push('…');
    }
    out
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::logging::Level;
    use std::cell::Cell;
    use std::sync::atomic::{AtomicUsize, Ordering};

    static NEXT: AtomicUsize = AtomicUsize::new(0);

    fn temp_dir() -> PathBuf {
        let dir = std::env::temp_dir().join(format!(
            "hsm-probe-log-configuration-{}-{}",
            std::process::id(),
            NEXT.fetch_add(1, Ordering::SeqCst)
        ));
        let _ = fs::remove_dir_all(&dir);
        fs::create_dir_all(&dir).unwrap();
        dir
    }

    /// Answers from a script; counts the fetches.
    struct Scripted {
        answers: Mutex<Vec<Answer>>,
        calls: Arc<AtomicUsize>,
    }

    impl Fetch for Scripted {
        fn fetch(&self) -> Answer {
            self.calls.fetch_add(1, Ordering::SeqCst);
            let mut answers = self.answers.lock().unwrap();
            if answers.is_empty() {
                Err("no more answers".into())
            } else {
                answers.remove(0)
            }
        }
    }

    struct World {
        inbox: SharedInbox,
        delivery: SharedDelivery,
        calls: Arc<AtomicUsize>,
        fetcher: Fetcher<Scripted>,
        dir: PathBuf,
        start: Instant,
        logger: Logger,
        now: Cell<Duration>,
    }

    impl World {
        fn new(answers: Vec<Answer>) -> World {
            Self::in_dir(temp_dir(), answers)
        }

        fn in_dir(dir: PathBuf, answers: Vec<Answer>) -> World {
            let inbox = SharedInbox::default();
            let delivery = SharedDelivery::default();
            let calls = Arc::new(AtomicUsize::new(0));
            let fetcher = Fetcher::new(
                Arc::clone(&inbox),
                Arc::clone(&delivery),
                Scripted {
                    answers: Mutex::new(answers),
                    calls: Arc::clone(&calls),
                },
                dir.join(DIR_NAME),
            );
            World {
                inbox,
                delivery,
                calls,
                fetcher,
                dir,
                start: Instant::now(),
                logger: Logger::new(Level::Error, None),
                now: Cell::new(Duration::ZERO),
            }
        }

        fn at(&self, secs: u64) -> Instant {
            self.start + Duration::from_secs(secs)
        }

        fn directive(&self, payload: &str, secs: u64) {
            Inbox::receive(&self.inbox, DIRECTIVE, payload, self.at(secs));
        }

        fn step(&mut self, secs: u64) {
            self.now.set(Duration::from_secs(secs));
            let now = self.at(secs);
            self.fetcher.step(now, &self.logger);
        }

        fn calls(&self) -> usize {
            self.calls.load(Ordering::SeqCst)
        }

        fn delivery(&self) -> Delivery {
            self.delivery.lock().unwrap().clone()
        }

        fn handover(&self) -> Option<String> {
            fs::read_to_string(self.dir.join(DIR_NAME).join(FILE_NAME)).ok()
        }
    }

    impl Drop for World {
        fn drop(&mut self) {
            let _ = fs::remove_dir_all(&self.dir);
        }
    }

    pub(super) fn configuration(version: &str) -> String {
        format!(
            r#"{{"version":"{version}","files":[{{"name":"app.json","version":"r1","spec":{{}}}}],"secrets":{{"store_password":"not-a-real-password"}}}}"#
        )
    }

    fn ok(version: &str) -> Answer {
        Ok((200, configuration(version).into_bytes()))
    }

    #[test]
    fn directives_name_a_version_or_nothing() {
        assert_eq!(parse_directive("sensor-enable", "module"), None);
        assert_eq!(parse_directive("update-available", "0.8.0"), None);
        assert_eq!(
            parse_directive(DIRECTIVE, "0123456789abcdef"),
            Some(Ok(Wanted::Version("0123456789abcdef".into())))
        );
        assert_eq!(
            parse_directive(DIRECTIVE, "none"),
            Some(Ok(Wanted::Nothing))
        );
        for bad in ["", "a b", "../x", "x/y", &"a".repeat(65), "v1\u{7}"] {
            assert!(
                matches!(parse_directive(DIRECTIVE, bad), Some(Err(_))),
                "{bad:?}"
            );
        }
        let error = parse_directive(DIRECTIVE, "bad\nline")
            .unwrap()
            .unwrap_err();
        assert!(!error.contains('\n'), "{error}");
    }

    #[test]
    fn a_directive_is_acted_on_once_it_has_held_and_its_repeats_do_nothing() {
        let mut world = World::new(vec![ok("aa01"), ok("aa02")]);
        world.step(0);
        assert_eq!(world.calls(), 0, "no directive yet");
        world.directive("aa01", 0);
        world.step(1);
        assert_eq!(world.calls(), 0, "debounced");
        // The server repeats the same version: the debounce does not start again.
        world.directive("aa01", 1);
        world.step(2);
        assert_eq!(world.calls(), 1);
        assert_eq!(world.handover(), Some(configuration("aa01")));
        let delivery = world.delivery();
        assert_eq!(delivery.problem, None);
        assert_eq!(
            delivery.handed_over.as_ref().map(|h| h.version.as_str()),
            Some("aa01")
        );
        // Repeats of the version in place fetch nothing.
        for secs in 3..100 {
            world.directive("aa01", secs);
            world.step(secs);
        }
        assert_eq!(world.calls(), 1);
        // A burst of new versions costs one fetch, of the last one.
        world.directive("bb01", 100);
        world.step(100);
        world.directive("aa02", 101);
        world.step(101);
        world.step(102);
        assert_eq!(world.calls(), 1, "still debounced");
        world.step(103);
        assert_eq!(world.calls(), 2);
        assert_eq!(world.handover(), Some(configuration("aa02")));
    }

    #[test]
    fn a_failed_fetch_keeps_what_is_in_effect_and_backs_off() {
        let mut world = World::new(vec![
            ok("aa01"),
            Ok((503, b"The host configuration is refused: no write login".to_vec())),
            Err("server get failed: internal error (255): GET /api/agent/log-configuration failed: Couldn't connect to server.".into()),
            Ok((200, b"{\"version\": \"aa02\", \"sources\": []}".to_vec())),
            ok("aa02"),
        ]);
        world.directive("aa01", 0);
        world.step(2);
        assert_eq!(world.calls(), 1);
        world.directive("aa02", 10);
        world.step(12);
        assert_eq!(world.calls(), 2);
        let problem = world.delivery().problem.expect("a 503 is a problem");
        assert!(
            problem.contains("the server answered 503: The host configuration is refused"),
            "{problem}"
        );
        assert_eq!(
            world.handover(),
            Some(configuration("aa01")),
            "what is in effect stays"
        );
        // Backoff: 30 s, then 60 s, then 120 s.
        world.step(41);
        assert_eq!(world.calls(), 2);
        world.step(42);
        assert_eq!(world.calls(), 3);
        assert!(world
            .delivery()
            .problem
            .unwrap()
            .contains("Couldn't connect"));
        world.step(101);
        assert_eq!(world.calls(), 3);
        world.step(102);
        assert_eq!(world.calls(), 4);
        let problem = world.delivery().problem.unwrap();
        assert!(
            problem.contains("the server's answer is refused: not a host configuration"),
            "{problem}"
        );
        assert_eq!(world.handover(), Some(configuration("aa01")));
        world.step(221);
        assert_eq!(world.calls(), 4);
        world.step(222);
        assert_eq!(world.calls(), 5);
        assert_eq!(world.delivery().problem, None);
        assert_eq!(world.handover(), Some(configuration("aa02")));
    }

    #[test]
    fn a_failure_is_logged_once_however_long_it_lasts() {
        let mut world = World::new(vec![
            Ok((503, b"refused".to_vec())),
            Ok((503, b"refused".to_vec())),
            Ok((503, b"refused".to_vec())),
            ok("aa01"),
        ]);
        let lines = Arc::new(Mutex::new(Vec::<String>::new()));
        let sink = Arc::clone(&lines);
        world.logger = Logger::with_sink(Level::Info, move |line| {
            sink.lock().unwrap().push(line.to_string())
        });
        world.directive("aa01", 0);
        for secs in 2..300 {
            world.step(secs);
        }
        assert_eq!(world.calls(), 4);
        let lines = lines.lock().unwrap().clone();
        let warnings: Vec<_> = lines.iter().filter(|l| l.contains("WARN")).collect();
        assert_eq!(warnings.len(), 1, "{lines:#?}");
        assert!(warnings[0].contains("the server answered 503: refused"));
        assert_eq!(
            lines
                .iter()
                .filter(|l| l.contains("the server wants is handed over"))
                .count(),
            1,
            "{lines:#?}"
        );
    }

    #[test]
    fn a_refused_directive_and_a_failing_fetch_make_one_stable_problem() {
        let mut world = World::new(vec![Ok((503, b"refused".to_vec())); 8]);
        let lines = Arc::new(Mutex::new(Vec::<String>::new()));
        let sink = Arc::clone(&lines);
        world.logger = Logger::with_sink(Level::Info, move |line| {
            sink.lock().unwrap().push(line.to_string())
        });
        world.directive("aa01", 0);
        world.step(2);
        world.directive("not a version", 3);
        let mut texts = Vec::new();
        for secs in 3..700 {
            world.step(secs);
            texts.push(world.delivery().problem.expect("a problem every step"));
        }
        assert!(world.calls() >= 4, "retried: {}", world.calls());
        // One text, but for the delay it names.
        let reasons: std::collections::BTreeSet<_> = texts
            .iter()
            .map(|t| t.split(RETRY_NOTE).next().unwrap().to_string())
            .collect();
        assert_eq!(reasons.len(), 1, "{reasons:#?}");
        let reason = reasons.into_iter().next().unwrap();
        assert!(
            reason.contains("names no version")
                && reason.contains("not fetched: the server answered 503: refused"),
            "{reason}"
        );
        // One WARN for the fetch alone, one when the refusal joined it; none per retry.
        let lines = lines.lock().unwrap().clone();
        let warnings = lines.iter().filter(|l| l.contains("WARN")).count();
        assert_eq!(warnings, 2, "{lines:#?}");
    }

    #[test]
    fn a_new_version_does_not_wait_for_the_backoff_of_the_old_one() {
        let mut world = World::new(vec![Ok((503, Vec::new())), ok("aa03")]);
        world.directive("aa02", 0);
        world.step(2);
        assert_eq!(world.calls(), 1);
        assert!(world
            .delivery()
            .problem
            .unwrap()
            .contains("the server answered 503;"));
        world.directive("aa03", 5);
        world.step(7);
        assert_eq!(world.calls(), 2);
        assert_eq!(world.handover(), Some(configuration("aa03")));
    }

    #[test]
    fn an_oversize_answer_is_refused_and_a_304_over_the_wanted_handover_changes_nothing() {
        // The collector refuses a body over the limit; the fetcher gets its error.
        let mut world = World::new(vec![
            Err("server get failed: limit exceeded (4): GET /api/agent/log-configuration: the answer is larger than 4194304 bytes.".into()),
            Ok((304, Vec::new())),
        ]);
        world.directive("aa01", 0);
        world.step(2);
        let problem = world.delivery().problem.unwrap();
        assert!(problem.contains("larger than 4194304 bytes"), "{problem}");
        assert_eq!(world.handover(), None);
        // The wanted version is in place by the time a 304 comes: "not modified" is true.
        write_handover(&world.dir.join(DIR_NAME), &configuration("aa01")).unwrap();
        world.step(32);
        assert_eq!(world.calls(), 2);
        assert_eq!(world.delivery().problem, None);
        assert_eq!(
            world.delivery().handed_over.map(|h| h.version),
            Some("aa01".into())
        );
        assert_eq!(
            world.handover(),
            Some(configuration("aa01")),
            "a 304 writes nothing"
        );
        world.step(100);
        assert_eq!(world.calls(), 2, "and is not asked again");
    }

    #[test]
    fn an_unexpected_304_is_a_problem_and_is_retried() {
        let mut world = World::new(vec![
            ok("aa01"),
            Ok((304, Vec::new())),
            Ok((304, Vec::new())),
            ok("aa02"),
        ]);
        world.directive("aa01", 0);
        world.step(2);
        // A 304 for a version that is not in place (a proxy's, say): the old one stays in effect.
        world.directive("aa02", 10);
        world.step(12);
        assert_eq!(world.calls(), 2);
        let problem = world
            .delivery()
            .problem
            .expect("a 304 without the handover");
        assert!(
            problem.contains("unexpected 304 from the server: no handover of aa02 is in place"),
            "{problem}"
        );
        assert_eq!(world.handover(), Some(configuration("aa01")));
        assert_eq!(
            world.delivery().handed_over.map(|h| h.version),
            Some("aa01".into())
        );
        // Retried with the backoff, until the configuration comes.
        world.step(41);
        assert_eq!(world.calls(), 2);
        world.step(42);
        assert_eq!(world.calls(), 3);
        assert!(world.delivery().problem.unwrap().contains("unexpected 304"));
        world.step(102);
        assert_eq!(world.calls(), 4);
        assert_eq!(world.delivery().problem, None);
        assert_eq!(world.handover(), Some(configuration("aa02")));
    }

    #[test]
    fn nothing_to_ship_hands_over_an_empty_configuration() {
        let mut world = World::new(vec![ok("aa01")]);
        world.directive("aa01", 0);
        world.step(2);
        world.directive("none", 10);
        world.step(12);
        assert_eq!(world.calls(), 1, "nothing is fetched for none");
        let handed = HostConfiguration::parse(&world.handover().unwrap()).unwrap();
        assert_eq!(handed.version, "none");
        assert!(handed.files.is_empty() && handed.secrets.0.is_empty());
    }

    #[test]
    fn a_handover_in_place_is_not_fetched_again_after_a_restart() {
        let dir = temp_dir();
        write_handover(&dir.join(DIR_NAME), &configuration("aa01")).unwrap();
        let mut world = World::in_dir(dir, vec![ok("aa01")]);
        world.directive("aa01", 0);
        world.step(5);
        assert_eq!(world.calls(), 0);
        assert_eq!(
            world.delivery().handed_over.map(|h| h.version),
            Some("aa01".into())
        );
    }

    #[test]
    fn a_directive_that_names_no_version_is_reported_and_ignored() {
        let mut world = World::new(vec![ok("aa01")]);
        world.directive("aa01", 0);
        world.step(2);
        world.directive("not a version", 3);
        world.step(10);
        assert_eq!(world.calls(), 1);
        let problem = world.delivery().problem.unwrap();
        assert!(problem.contains("names no version"), "{problem}");
        world.directive("aa01", 11);
        world.step(12);
        assert_eq!(world.delivery().problem, None);
    }

    #[cfg(unix)]
    #[test]
    fn the_handover_is_private_atomic_and_follows_no_link() {
        use std::os::unix::fs::{MetadataExt, PermissionsExt};
        let root = temp_dir();
        let dir = root.join(DIR_NAME);
        write_handover(&dir, &configuration("aa01")).unwrap();
        let file = dir.join(FILE_NAME);
        let metadata = fs::symlink_metadata(&file).unwrap();
        assert!(metadata.file_type().is_file());
        assert_eq!(metadata.mode() & 0o7777, 0o600);
        // SAFETY: geteuid has no preconditions.
        assert_eq!(metadata.uid(), unsafe { libc::geteuid() });
        assert_eq!(fs::symlink_metadata(&dir).unwrap().mode() & 0o7777, 0o700);
        // What the helper accepts: its own reader, with this user as the probe.
        let read = HostConfiguration::read_from(&file, &[metadata.uid()]).unwrap();
        assert_eq!(read.version, "aa01");
        // Replaced in place, no temp file left.
        write_handover(&dir, &configuration("aa02")).unwrap();
        assert_eq!(fs::read_to_string(&file).unwrap(), configuration("aa02"));
        let names: Vec<_> = fs::read_dir(&dir)
            .unwrap()
            .map(|e| e.unwrap().file_name())
            .collect();
        assert_eq!(names, vec![std::ffi::OsString::from(FILE_NAME)]);
        // A link planted at the temp name is not followed: the write replaces the link itself.
        let elsewhere = root.join("elsewhere.json");
        fs::write(&elsewhere, "keep").unwrap();
        std::os::unix::fs::symlink(&elsewhere, dir.join(format!(".{FILE_NAME}.tmp"))).unwrap();
        write_handover(&dir, &configuration("aa03")).unwrap();
        assert_eq!(fs::read_to_string(&elsewhere).unwrap(), "keep");
        assert_eq!(fs::read_to_string(&file).unwrap(), configuration("aa03"));
        // A permissive umask does not widen the file.
        // SAFETY: umask has no preconditions; the old value is put back at once.
        let old = unsafe { libc::umask(0) };
        let written = write_handover(&dir, &configuration("aa04"));
        // SAFETY: as above.
        unsafe { libc::umask(old) };
        written.unwrap();
        assert_eq!(fs::metadata(&file).unwrap().mode() & 0o7777, 0o600);
        // A folder that is a link is refused.
        let linked = root.join("linked");
        std::os::unix::fs::symlink(&dir, &linked).unwrap();
        assert!(write_handover(&linked, &configuration("aa05")).is_err());
        assert_eq!(fs::read_to_string(&file).unwrap(), configuration("aa04"));
        // A folder others may enter is left as it is, but the file stays private.
        fs::set_permissions(&dir, fs::Permissions::from_mode(0o755)).unwrap();
        write_handover(&dir, &configuration("aa06")).unwrap();
        assert_eq!(fs::metadata(&file).unwrap().mode() & 0o7777, 0o600);
        fs::remove_dir_all(&root).unwrap();
    }

    #[test]
    fn the_handover_folder_is_under_the_state_directory() {
        assert_eq!(
            handover_dir(None),
            PathBuf::from("/var/lib/hsm-linux-probe/product-logs")
        );
        assert_eq!(
            handover_dir(Some(std::ffi::OsStr::new("/srv/state"))),
            PathBuf::from("/srv/state/product-logs")
        );
        assert_eq!(
            handover_dir(None).join(FILE_NAME),
            PathBuf::from("/var/lib/hsm-linux-probe/product-logs/host-configuration.json"),
            "where the helper reads by default"
        );
    }
}

/// The whole chain in one process against a loopback stub of the server: the directive comes in a
/// data answer, the configuration is fetched through the real collector with its key and headers,
/// and the handover is what the helper's own reader accepts.
#[cfg(all(test, target_os = "linux"))]
mod chain_tests {
    use super::*;
    use crate::logging::Level;
    use hsm_collector::{CollectorOptions, SensorOptions};
    use std::io::Read;
    use std::net::TcpListener;
    use std::sync::atomic::{AtomicBool, Ordering};

    const KEY: &str = "chain-test-access-key";

    /// Answers every request on 127.0.0.1 (the configuration with `configuration`); records the
    /// request heads.
    fn stub(
        stop: Arc<AtomicBool>,
        heads: Arc<Mutex<Vec<String>>>,
        configuration: String,
    ) -> (u16, std::thread::JoinHandle<()>) {
        let listener = TcpListener::bind("127.0.0.1:0").unwrap();
        let port = listener.local_addr().unwrap().port();
        listener.set_nonblocking(true).unwrap();
        let worker = std::thread::spawn(move || {
            while !stop.load(Ordering::SeqCst) {
                let Ok((mut stream, _)) = listener.accept() else {
                    std::thread::sleep(Duration::from_millis(5));
                    continue;
                };
                stream.set_nonblocking(false).unwrap();
                stream
                    .set_read_timeout(Some(Duration::from_secs(5)))
                    .unwrap();
                let mut raw = Vec::new();
                let mut buffer = [0u8; 8192];
                let head = loop {
                    match stream.read(&mut buffer) {
                        Ok(0) | Err(_) => break None,
                        Ok(n) => raw.extend_from_slice(&buffer[..n]),
                    }
                    if let Some(end) = raw.windows(4).position(|w| w == b"\r\n\r\n") {
                        let head = String::from_utf8_lossy(&raw[..end]).to_string();
                        let length: usize = head
                            .lines()
                            .find_map(|l| {
                                let (n, v) = l.split_once(':')?;
                                n.eq_ignore_ascii_case("content-length")
                                    .then(|| v.trim().parse().ok())?
                            })
                            .unwrap_or(0);
                        while raw.len() < end + 4 + length {
                            match stream.read(&mut buffer) {
                                Ok(0) | Err(_) => break,
                                Ok(n) => raw.extend_from_slice(&buffer[..n]),
                            }
                        }
                        break Some(head);
                    }
                };
                let Some(head) = head else { continue };
                let path = head.split(' ').nth(1).unwrap_or_default().to_string();
                heads.lock().unwrap().push(head.clone());
                let (extra, body) = if path.starts_with("/api/agent/log-configuration") {
                    (String::new(), configuration.clone())
                } else if path.contains("/list") && head.contains("X-Agent-Version:") {
                    // The server sends directives only to a client that states its version.
                    (
                        "X-Hsm-Directive: log-configuration:aa01\r\n".to_string(),
                        String::new(),
                    )
                } else {
                    (String::new(), String::new())
                };
                let answer = format!(
                    "HTTP/1.1 200 OK\r\nContent-Length: {}\r\nConnection: close\r\n{extra}\r\n{body}",
                    body.len()
                );
                let _ = std::io::Write::write_all(&mut stream, answer.as_bytes());
            }
        });
        (port, worker)
    }

    /// The stub serves `configuration`; the fetcher steps until `done` or 30 s. Returns the
    /// delivery and the request heads the stub saw.
    fn chain(
        configuration: String,
        dir: &Path,
        done: impl Fn(&Delivery) -> bool,
    ) -> (Delivery, Vec<String>) {
        let stop = Arc::new(AtomicBool::new(false));
        let heads = Arc::new(Mutex::new(Vec::new()));
        let (port, worker) = stub(Arc::clone(&stop), Arc::clone(&heads), configuration);
        let mut options = CollectorOptions::new(KEY, "http://127.0.0.1", port);
        options.allow_plaintext_transport = true;
        options.module = Some("ChainTest".into());
        options.package_collect_period = Some(Duration::from_millis(50));
        options.request_timeout = Some(Duration::from_secs(10));
        let collector = Collector::new(&options).unwrap();
        collector.use_http_transport().unwrap();
        // The process-wide stop flag may be set by another test: never cancel here.
        let (mut fetcher, delivery) =
            listen(&collector, "9.9.9", || false, dir.to_path_buf()).unwrap();
        let load = collector
            .double_sensor("Load", &SensorOptions::default())
            .unwrap();
        collector.start().unwrap();
        load.add(1.0).unwrap();

        let logger = Logger::new(Level::Error, None);
        let deadline = Instant::now() + Duration::from_secs(30);
        while !done(&delivery.lock().unwrap()) && Instant::now() < deadline {
            fetcher.step(Instant::now(), &logger);
            std::thread::sleep(Duration::from_millis(100));
        }
        collector.stop().unwrap();
        stop.store(true, Ordering::SeqCst);
        worker.join().unwrap();
        let delivery = delivery.lock().unwrap().clone();
        let heads = heads.lock().unwrap().clone();
        (delivery, heads)
    }

    #[test]
    fn a_directive_in_a_data_answer_is_fetched_and_handed_over() {
        let root = std::env::temp_dir().join(format!("hsm-probe-chain-{}", std::process::id()));
        let _ = fs::remove_dir_all(&root);
        fs::create_dir_all(&root).unwrap();
        // A Docker end-to-end run names the probe's real handover folder and runs this as hsm-probe,
        // so the helper binary then reads what this test handed over.
        let dir = std::env::var_os("HSM_PROBE_CHAIN_HANDOVER")
            .map(PathBuf::from)
            .unwrap_or_else(|| root.join(DIR_NAME));
        let (delivery, heads) = chain(super::tests::configuration("aa01"), &dir, |d| {
            d.handed_over.is_some()
        });

        // SAFETY: geteuid has no preconditions.
        let me = unsafe { libc::geteuid() };
        let handed =
            HostConfiguration::read_from(&dir.join(FILE_NAME), &[me]).expect("the helper takes it");
        assert_eq!(handed.version, "aa01");
        assert_eq!(delivery.problem, None);
        assert_eq!(delivery.wanted, Some(Wanted::Version("aa01".into())));
        let get = heads
            .iter()
            .find(|h| h.starts_with("GET /api/agent/log-configuration?platform=linux "))
            .unwrap_or_else(|| panic!("no fetch among {heads:?}"));
        for header in [
            format!("Key: {KEY}"),
            "X-Agent-Version: 9.9.9".into(),
            "X-Agent-Platform: linux".into(),
        ] {
            assert!(
                get.lines().any(|l| l.eq_ignore_ascii_case(&header)),
                "{header} in {get}"
            );
        }
        let data = heads
            .iter()
            .find(|h| h.contains("/list"))
            .expect("a data post");
        assert!(
            data.lines().any(|l| l == "X-Agent-Version: 9.9.9"),
            "{data}"
        );
        fs::remove_dir_all(&root).unwrap();
    }

    #[test]
    fn a_configuration_over_the_probes_limit_is_refused_and_named() {
        assert!(MAX_BYTES < host_config::MAX_BYTES as usize);
        let root = std::env::temp_dir().join(format!("hsm-probe-chain-big-{}", std::process::id()));
        let _ = fs::remove_dir_all(&root);
        fs::create_dir_all(&root).unwrap();
        let dir = root.join(DIR_NAME);
        // A valid configuration, one byte over the probe's limit (well under the helper's).
        let small = super::tests::configuration("aa01");
        let padding = MAX_BYTES + 1 - small.len();
        let big = small.replacen("\"files\"", &format!("{}\"files\"", " ".repeat(padding)), 1);
        assert_eq!(big.len(), MAX_BYTES + 1);
        assert!(HostConfiguration::parse(&big).is_ok());
        let (delivery, _) = chain(big, &dir, |d| d.problem.is_some());
        let problem = delivery.problem.expect("refused");
        assert!(
            problem.contains(&format!("larger than {MAX_BYTES} bytes")),
            "{problem}"
        );
        assert!(!dir.join(FILE_NAME).exists(), "nothing is handed over");
        assert_eq!(delivery.handed_over, None);
        fs::remove_dir_all(&root).unwrap();
    }
}
