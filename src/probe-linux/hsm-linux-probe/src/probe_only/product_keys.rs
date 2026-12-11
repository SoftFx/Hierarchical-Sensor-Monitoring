//! The keys of other products on this host (#2118 part 6a): `<module>/Product logs/Other products`.
//!
//! The host's administrator lists the access keys of the other products this agent may serve in
//! `/etc/credstore/hsm-linux-probe.product-keys` (root's, `0400`, in systemd's credential store;
//! `hsm-linux-probe-logs --add-product-key` writes it), and the probe's unit
//! (`LoadCredential=product-keys:hsm-linux-probe.product-keys`) hands it to the probe as the
//! credential `product-keys`, as it hands the access key: the probe reads it from
//! `$CREDENTIALS_DIRECTORY`, nobody else on the host can. The unit names it by its store name, so a
//! host without the file starts the probe as before. The copy is made when the probe starts: a
//! change, the file's removal included, is seen after a restart (the host command restarts the
//! probe; after an edit by hand, `systemctl restart hsm-linux-probe`). A copy readable beyond its
//! owner is refused (no key is read), where the access key only warns: this file is new and has
//! no installed base to keep running.
//!
//! The source checks every key against the server (`GET /api/agent/key` with that key as `Key`,
//! through a collector made for the check with the probe's own address and TLS settings and never
//! started) right after the probe starts, every hour, after 5 minutes when a check got no answer,
//! and when the file changes; and posts what the shared crate makes of it
//! (`hsm_linux_probe_logs::product_keys::report`). No file: no value. No key is ever logged or
//! posted.
//!
//! The products whose keys may send logs are shipped (#2118 part 6c, `additional`): after every
//! check and every minute or so, each one's configuration is fetched with its key and handed to
//! the helper beside the own one; the sensor then says, after the check's report, what became of
//! each (`; <product>: applied <version>`, or why not, from the helper's status).

use std::collections::hash_map::DefaultHasher;
use std::hash::{Hash, Hasher};
use std::io::Read as _;
use std::path::{Path, PathBuf};
use std::time::{Duration, Instant};

use hsm_collector::{Collector, CollectorOptions, SensorOptions, SensorStatus, StringSensor};
use hsm_linux_probe_logs::product_keys::{
    self, check_of, complete, keys_of, parse_bytes, served_lines, with_products, Answer, Key,
    Parsed, Problem, Report, CHECK_PERIOD_SECS, CREDENTIAL, LINUX_FILE, MAX_ANSWER_BYTES,
    MAX_BYTES, PATH, RETRY_SECS,
};
use hsm_linux_probe_logs::status::Status;

use super::additional::{
    log_into, CollectorConfigurationFetch, ConfigurationFetch, ServedKey, Shipper,
};
use hsm_linux_probe_logs::sensors::{path, OTHER_PRODUCTS, OTHER_PRODUCTS_DESCRIPTION};

use super::Source;
use crate::config::ProductLogsConfig;
use crate::logging::Logger;
use crate::secret::{self, Secret};

/// How often the source looks at the file (a check runs only when one is due).
const PERIOD: Duration = Duration::from_secs(60);

/// One GET of the check with `key` as the access key.
pub trait KeyCheck: Send {
    fn get(&self, key: &str) -> Answer;
}

/// The real check: a collector with the probe's options and `key`, never started, one GET.
pub struct CollectorKeyCheck {
    /// The probe's options; its `access_key` is replaced for each check.
    pub template: CollectorOptions,
    pub should_cancel: fn() -> bool,
}

impl KeyCheck for CollectorKeyCheck {
    fn get(&self, key: &str) -> Answer {
        let mut options = self.template.clone();
        options.access_key = key.to_string();
        let collector = Collector::new(&options);
        // The collector copied the key; wipe this copy now.
        secret::wipe(&mut options.access_key);
        let collector = collector.map_err(|error| error.to_string())?;
        collector
            .server_get(PATH, MAX_ANSWER_BYTES, &self.should_cancel)
            .map(|answer| (answer.status, answer.body))
            .map_err(|error| error.to_string())
    }
}

/// What the source reads and how it checks, apart from the collector it posts through.
pub struct Checker<C> {
    /// The probe's copy of the file (the credential).
    pub file: PathBuf,
    /// The file as the report names it: where the administrator edits it.
    pub shown: String,
    /// The probe's own access key, which the file must not hold.
    pub own_key_file: Option<PathBuf>,
    pub check: C,
}

impl<C: KeyCheck> Checker<C> {
    /// The file's bytes, `None` when there is none, or the problem that stops it being read.
    fn read(&self) -> Option<Result<Vec<u8>, Problem>> {
        let file = match std::fs::File::open(&self.file) {
            Ok(file) => file,
            Err(error) if error.kind() == std::io::ErrorKind::NotFound => return None,
            Err(error) => return Some(Err(Problem::file(format!("cannot be read: {error}")))),
        };
        if secret::is_readable_beyond_owner(&self.file) == Some(true) {
            return Some(Err(Problem::file(
                "is readable beyond its owner: no key is read; it must be root's with mode 0400 \
                 (hsm-linux-probe-logs --add-product-key writes it so)",
            )));
        }
        // Room for the most read at once: a growing buffer would leave keys where it was.
        let mut bytes = Vec::with_capacity(MAX_BYTES + 1);
        Some(
            match file.take(MAX_BYTES as u64 + 1).read_to_end(&mut bytes) {
                Ok(_) => Ok(bytes),
                Err(error) => {
                    // What was read before the error is overwritten too.
                    product_keys::wipe_bytes(&mut bytes);
                    Err(Problem::file(format!("cannot be read: {error}")))
                }
            },
        )
    }

    /// A digest of what the file holds now (`None`: no file), to see it change.
    pub fn digest(&self) -> Option<u64> {
        let bytes = match self.read()? {
            Ok(bytes) => bytes,
            Err(problem) => problem.text.into_bytes(),
        };
        let mut hasher = DefaultHasher::new();
        bytes.hash(&mut hasher);
        let digest = hasher.finish();
        let mut bytes = bytes;
        product_keys::wipe_bytes(&mut bytes);
        Some(digest)
    }

    /// Read, check every key, report. `None`: there is no file. (The tests read the report alone.)
    #[cfg(test)]
    pub fn run(&self) -> Option<Report> {
        self.check().map(|checked| checked.report)
    }

    /// Read, check every key and report, with the keys of the products served (#2118 part 6c).
    /// `None`: there is no file.
    pub fn check(&self) -> Option<Checked> {
        let bytes = self.read()?;
        let own = self
            .own_key_file
            .as_deref()
            .and_then(|path| Secret::read_from_file(path).ok());
        let parsed = match bytes {
            Ok(mut bytes) => {
                let parsed = parse_bytes(&bytes, own.as_ref().map(Secret::expose));
                product_keys::wipe_bytes(&mut bytes);
                parsed
            }
            Err(problem) => Parsed {
                keys: Vec::new(),
                problems: vec![problem],
            },
        };
        // What the server says of one key is quoted without any key the probe holds.
        let checks: Vec<_> = {
            let keys = keys_of(&parsed, own.as_ref().map(Secret::expose));
            parsed
                .keys
                .iter()
                .map(|key| (key.line(), check_of(&self.check.get(key.expose()), &keys)))
                .collect()
        };
        let report = product_keys::report(&self.shown, &parsed, &checks);
        let complete = complete(&parsed, &checks);
        let lines = served_lines(&checks);
        let mut served = Vec::new();
        let mut others = Vec::new();
        for key in parsed.keys {
            match lines.iter().find(|(line, _)| *line == key.line()) {
                Some((_, product)) => served.push(ServedKey {
                    key,
                    product: product.clone(),
                }),
                None => others.push(key),
            }
        }
        Some(Checked {
            report,
            served,
            others,
            own,
            complete,
        })
    }
}

/// What a check found: the report, the keys of the products served (the first key of each
/// product that may send logs), and whether it said something final of every key.
pub struct Checked {
    pub report: Report,
    pub served: Vec<ServedKey>,
    /// The other keys of the file and the probe's own: what the server says of a product is
    /// quoted without them too.
    pub others: Vec<Key>,
    pub own: Option<Secret>,
    pub complete: bool,
}

/// The source: [`Checker`] on its schedule, posted on `Product logs/Other products`, and the
/// products it serves shipped ([`Shipper`]).
pub struct ProductKeys<'c, C, F> {
    collector: &'c Collector,
    checker: Checker<C>,
    sensor: Option<StringSensor<'c>>,
    /// The digest of the file the last check read, and when the next is due.
    checked: Option<Option<u64>>,
    next: Option<Instant>,
    /// The last check's report (`None`: no file).
    report: Option<Report>,
    /// The keys of the products served, from the last check, and whether it was final.
    served: Vec<ServedKey>,
    /// The other keys the probe holds, from the last check: kept out of what is reported.
    others: Vec<Key>,
    own: Option<Secret>,
    complete: bool,
    shipper: Shipper<F>,
    /// The helper's status, where it reports what it applied of each product.
    status_path: PathBuf,
    /// The last value posted: an unchanged one is posted again only after a check.
    posted: Option<Report>,
    /// The last report logged, so a repeat is not logged again.
    logged: Option<Report>,
}

/// With `productLogs.enabled`: the source over the credential `product-keys` of the unit (no
/// `$CREDENTIALS_DIRECTORY`, as in a run outside systemd: none).
pub fn register<'c>(
    collector: &'c Collector,
    config: &ProductLogsConfig,
    template: CollectorOptions,
    own_key_file: Option<PathBuf>,
    status_path: &Path,
    logger: &Logger,
) -> Option<Box<dyn Source + 'c>> {
    if !config.enabled {
        return None;
    }
    let directory = std::env::var_os("CREDENTIALS_DIRECTORY").filter(|dir| !dir.is_empty())?;
    let file = Path::new(&directory).join(CREDENTIAL);
    logger.info(format!(
        "product logs: the keys of other products are read from {LINUX_FILE} (the credential \
         {CREDENTIAL}) and checked every {} min",
        CHECK_PERIOD_SECS / 60
    ));
    let shipper = Shipper::new(
        super::log_configuration::handover_dir(std::env::var_os("STATE_DIRECTORY").as_deref()),
        CollectorConfigurationFetch {
            template: template.clone(),
            should_cancel: crate::shutdown::is_requested,
        },
        jitter_seed(),
        super::log_configuration::write_handover_as,
    );
    Some(Box::new(ProductKeys {
        collector,
        checker: Checker {
            file,
            shown: LINUX_FILE.to_string(),
            own_key_file,
            check: CollectorKeyCheck {
                template,
                should_cancel: crate::shutdown::is_requested,
            },
        },
        sensor: None,
        checked: None,
        next: None,
        report: None,
        served: Vec::new(),
        others: Vec::new(),
        own: None,
        complete: false,
        shipper,
        status_path: status_path.to_path_buf(),
        posted: None,
        logged: None,
    }))
}

/// A seed for the rounds' jitter that differs between hosts and starts.
fn jitter_seed() -> u64 {
    let mut hasher = DefaultHasher::new();
    std::process::id().hash(&mut hasher);
    std::time::SystemTime::now().hash(&mut hasher);
    hasher.finish()
}

/// A check is due at the first sample, when the file changed since the last one (`checked`: the
/// digest it read), and when `next` has come.
fn due(
    checked: Option<Option<u64>>,
    next: Option<Instant>,
    now: Instant,
    digest: Option<u64>,
) -> bool {
    checked != Some(digest) || next.is_none_or(|next| now >= next)
}

impl<'c, C: KeyCheck, F: ConfigurationFetch> ProductKeys<'c, C, F> {
    fn post(&mut self, report: &Report, logger: &Logger) {
        if self.sensor.is_none() {
            let options = SensorOptions::default()
                .with_aggregate_data(true)
                .with_description(OTHER_PRODUCTS_DESCRIPTION);
            match self
                .collector
                .string_sensor(&path(OTHER_PRODUCTS), &options)
            {
                Ok(sensor) => self.sensor = Some(sensor),
                Err(error) => {
                    logger.error(format!("product logs: {OTHER_PRODUCTS}: {error}"));
                    return;
                }
            }
        }
        let status = if report.error {
            SensorStatus::Error
        } else {
            SensorStatus::Ok
        };
        if let Some(sensor) = &self.sensor {
            if let Err(error) = sensor.add_with(&report.value, status, None) {
                logger.error(format!("product logs: {OTHER_PRODUCTS}: {error}"));
            }
        }
    }
}

impl<C: KeyCheck, F: ConfigurationFetch> Source for ProductKeys<'_, C, F> {
    fn name(&self) -> &'static str {
        "product keys"
    }

    fn period(&self) -> Duration {
        PERIOD
    }

    fn sample(&mut self, logger: &Logger) {
        let now = Instant::now();
        let digest = self.checker.digest();
        let check_due = due(self.checked, self.next, now, digest);
        if check_due {
            let checked = self.checker.check();
            self.checked = Some(digest);
            let wait = match &checked {
                Some(checked) if checked.report.retry_soon => RETRY_SECS,
                _ => CHECK_PERIOD_SECS,
            };
            self.next = Some(now + Duration::from_secs(wait));
            match checked {
                Some(checked) => {
                    self.report = Some(checked.report);
                    self.served = checked.served;
                    self.others = checked.others;
                    self.own = checked.own;
                    self.complete = checked.complete;
                }
                // No file: no key, and that is final.
                None => {
                    self.report = None;
                    self.served = Vec::new();
                    self.others = Vec::new();
                    self.own = None;
                    self.complete = true;
                }
            }
        }
        // The products served (#2118 part 6c): right after a check, then every minute or so.
        if check_due || self.shipper.due(now) {
            let keys: Vec<&str> = self
                .served
                .iter()
                .map(|served| served.key.expose())
                .chain(self.others.iter().map(Key::expose))
                .chain(self.own.as_ref().map(Secret::expose))
                .collect();
            self.shipper.round(
                &self.served,
                &keys,
                self.complete,
                now,
                &mut log_into(logger),
            );
        }
        let status = std::fs::read_to_string(&self.status_path)
            .ok()
            .and_then(|text| Status::parse(&text).ok());
        let states = self.shipper.states(status.as_ref());
        // The file gone after a value was posted: say so rather than leave the last value standing.
        let report = self.report.clone().or_else(|| {
            self.sensor.is_some().then(|| Report {
                value: "serves no other product".into(),
                error: false,
                retry_soon: false,
            })
        });
        let Some(report) = report else {
            return;
        };
        let report = with_products(report, &states);
        if !check_due && self.posted.as_ref() == Some(&report) {
            return;
        }
        self.post(&report, logger);
        self.posted = Some(report.clone());
        if self.logged.as_ref() != Some(&report) {
            let line = format!("product logs: {OTHER_PRODUCTS}: {}", report.value);
            if report.error {
                logger.warn(line);
            } else {
                logger.info(line);
            }
            self.logged = Some(report);
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::os::unix::fs::PermissionsExt;
    use std::sync::{Arc, Mutex};

    const A: &str = "0f8fad5b-d9cb-469f-a165-70867728950e";
    const B: &str = "7c9e6679-7425-40de-944b-e07fc1f90ae7";
    const OWN: &str = "1b4e28ba-2fa1-11d2-883f-0016d3cca427";

    /// Answers per key, and the keys asked for.
    #[derive(Clone, Default)]
    struct Scripted {
        asked: Arc<Mutex<Vec<String>>>,
    }

    impl KeyCheck for Scripted {
        fn get(&self, key: &str) -> Answer {
            self.asked.lock().unwrap().push(key.to_string());
            match key {
                A => Ok((200, br#"{"product":"Billing","canSendLogs":true}"#.to_vec())),
                B => Ok((403, format!("\"AccessKey {key} is blocked.\"").into_bytes())),
                _ => Err(format!("GET {PATH} failed for {key}")),
            }
        }
    }

    /// The real check sends the other product's key, not the probe's, to the key check.
    #[test]
    fn the_collector_check_sends_the_other_key_to_the_key_check() {
        use std::io::{Read as _, Write as _};
        let listener = std::net::TcpListener::bind("127.0.0.1:0").unwrap();
        let port = listener.local_addr().unwrap().port();
        let server = std::thread::spawn(move || {
            let (mut stream, _) = listener.accept().unwrap();
            stream
                .set_read_timeout(Some(Duration::from_secs(5)))
                .unwrap();
            let mut raw = Vec::new();
            let mut buffer = [0u8; 4096];
            while !raw.windows(4).any(|w| w == b"\r\n\r\n") {
                match stream.read(&mut buffer) {
                    Ok(0) | Err(_) => break,
                    Ok(n) => raw.extend_from_slice(&buffer[..n]),
                }
            }
            let body = r#"{"product":"Billing","canSendLogs":true}"#;
            let answer = format!(
                "HTTP/1.1 200 OK\r\nContent-Length: {}\r\nConnection: close\r\n\r\n{body}",
                body.len()
            );
            let _ = stream.write_all(answer.as_bytes());
            String::from_utf8_lossy(&raw).to_string()
        });
        let mut template = CollectorOptions::new(OWN, "http://127.0.0.1", port);
        template.allow_plaintext_transport = true;
        template.request_timeout = Some(Duration::from_secs(10));
        let check = CollectorKeyCheck {
            template,
            should_cancel: || false,
        };
        let answer = check.get(A).unwrap();
        let head = server.join().unwrap();
        assert_eq!(answer.0, 200);
        assert!(head.starts_with(&format!("GET {PATH} ")), "{head}");
        assert!(head.lines().any(|l| l == format!("Key: {A}")), "{head}");
        assert!(!head.contains(OWN), "{head}");
    }

    struct Dir(PathBuf);

    impl Drop for Dir {
        fn drop(&mut self) {
            let _ = std::fs::remove_dir_all(&self.0);
        }
    }

    fn dir(name: &str) -> Dir {
        let dir =
            std::env::temp_dir().join(format!("hsm-probe-keys-{name}-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&dir);
        std::fs::create_dir_all(&dir).unwrap();
        Dir(dir)
    }

    fn write(path: &Path, text: &str, mode: u32) {
        // A 0400 file cannot be written again by its non-root owner (CI runs unprivileged): replace it.
        let _ = std::fs::remove_file(path);
        std::fs::write(path, text).unwrap();
        std::fs::set_permissions(path, std::fs::Permissions::from_mode(mode)).unwrap();
    }

    fn checker(dir: &Path, check: Scripted) -> Checker<Scripted> {
        Checker {
            file: dir.join(CREDENTIAL),
            shown: LINUX_FILE.into(),
            own_key_file: Some(dir.join("access-key")),
            check,
        }
    }

    fn assert_no_key(text: &str) {
        for key in [A, B, OWN] {
            assert!(
                !text.to_ascii_lowercase().contains(&key[..8]),
                "a key in: {text}"
            );
        }
    }

    #[test]
    fn no_file_no_value() {
        let dir = dir("none");
        assert!(checker(&dir.0, Scripted::default()).run().is_none());
        assert!(checker(&dir.0, Scripted::default()).digest().is_none());
    }

    #[test]
    fn every_key_is_checked_and_reported_by_line_without_the_key() {
        let dir = dir("report");
        write(&dir.0.join("access-key"), &format!("{OWN}\n"), 0o400);
        write(
            &dir.0.join(CREDENTIAL),
            &format!("{A}\n{B}\n{OWN}\nnot a key\n"),
            0o400,
        );
        let check = Scripted::default();
        let report = checker(&dir.0, check.clone()).run().unwrap();
        assert_eq!(*check.asked.lock().unwrap(), [A, B]);
        assert!(report.value.starts_with(
            "serves also: Billing; a key in /etc/credstore/hsm-linux-probe.product-keys line 2: the server refuses this key: AccessKey <key> is blocked.; \
             a key in /etc/credstore/hsm-linux-probe.product-keys line 3: this agent's own access key"
        ), "{}", report.value);
        assert!(report.error);
        assert_no_key(&report.value);
    }

    #[test]
    fn a_file_readable_beyond_its_owner_is_refused_and_no_key_is_sent() {
        let dir = dir("open");
        write(&dir.0.join(CREDENTIAL), &format!("{A}\n"), 0o644);
        let check = Scripted::default();
        let report = checker(&dir.0, check.clone()).run().unwrap();
        assert!(check.asked.lock().unwrap().is_empty());
        assert!(report.error);
        assert!(
            report.value.starts_with(
                "serves no other product; /etc/credstore/hsm-linux-probe.product-keys is readable beyond its owner"
            ),
            "{}",
            report.value
        );
    }

    #[test]
    fn a_check_without_an_answer_is_retried_soon_and_logged_without_the_key() {
        let dir = dir("away");
        let unknown = "11111111-2222-3333-4444-555555555555";
        write(&dir.0.join(CREDENTIAL), &format!("{unknown}\n"), 0o400);
        let report = checker(&dir.0, Scripted::default()).run().unwrap();
        assert!(report.retry_soon);
        assert_eq!(
            report.value,
            "serves no other product; a key in /etc/credstore/hsm-linux-probe.product-keys line 1: not checked: GET /api/agent/key failed for <key>"
        );
    }

    #[test]
    fn a_check_is_due_at_start_when_the_file_changes_and_when_its_time_comes() {
        let dir = dir("due");
        write(&dir.0.join(CREDENTIAL), &format!("{A}\n"), 0o400);
        let checker = checker(&dir.0, Scripted::default());
        let digest = checker.digest();
        let now = Instant::now();
        assert!(due(None, None, now, digest));
        let next = Some(now + Duration::from_secs(CHECK_PERIOD_SECS));
        assert!(!due(Some(digest), next, now, digest));
        assert!(due(
            Some(digest),
            next,
            now + Duration::from_secs(CHECK_PERIOD_SECS),
            digest
        ));
        write(&dir.0.join(CREDENTIAL), &format!("{A}\n{B}\n"), 0o400);
        assert!(due(Some(digest), next, now, checker.digest()));
        // The file removed: due once more (and then no value).
        std::fs::remove_file(dir.0.join(CREDENTIAL)).unwrap();
        assert!(due(Some(digest), next, now, checker.digest()));
    }
}
