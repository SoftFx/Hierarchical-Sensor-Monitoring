//! The configurations of the other products this host serves (#2118 part 6c): fetched with each
//! product's own key and handed to the helper beside the own one.
//!
//! The keys come from the host's keys file (part 6a, `product_keys`): every key the last check
//! found to be a product's that may send logs (the first key of each product). For each, every
//! [`POLL_SECS`] plus up to [`POLL_JITTER_SECS`] (and right after every key check), the probe gets
//! `GET /api/agent/log-configuration?platform=linux&as=additional` with that product's key in the
//! `Key` header, never the probe's own ([`ConfigurationFetch`]). The directive names the own
//! version only, so the probe asks; what it hands over changes only when a product's version does.
//!
//! What each answer does to the product's entry of the handover
//! (`<handover dir>/additional-configurations.json`, [`additional::FILE_NAME`]):
//!
//! * 200: checked as the helper checks it (a host configuration whose every name carries one
//!   product tag, [`additional::tag_of`]) and handed over when its version is new; refused (what
//!   is in effect stays) when it is not, or when all products together would pass
//!   [`additional::MAX_HANDOVER_BYTES`];
//! * 404 (the product has nothing to send) and a 200 that names nothing: the product's files go
//!   and its read positions stay, as for the own product's `log-configuration:none`;
//! * 401 or 403 (the key is unknown, blocked, or lost `canSendLogs`): the product goes at once,
//!   with its read positions. A key the check refuses, or one removed from the file (seen after
//!   the restart the host command makes), likewise: its product goes at the round after the
//!   check, once the check has said something final of every key of the file;
//! * no answer, or another status (503 while the server refuses the composition): what is in
//!   effect for the product stays, and it is asked again at the next round.
//!
//! No key is ever logged or posted: what comes back from the server or the transfer goes through
//! `product_keys::redact_all` first, with every key the probe holds (the file's and its own: an
//! answer for one key may carry another). The handover is kept within
//! [`additional::MAX_HANDOVER_BYTES`] as the answers come: one that would pass it is not kept. The handover holds the products' write logins, as the own one,
//! and is written the same way (`0600`, atomically, no link followed).

use std::collections::BTreeMap;
use std::hash::BuildHasher;
use std::path::PathBuf;
use std::time::{Duration, Instant};

use hsm_collector::{Collector, CollectorOptions};
use hsm_linux_probe_logs::additional::{
    self, rendered_entry_len, FILE_NAME, MAX_HANDOVER_BYTES, PATH, POLL_JITTER_SECS, POLL_SECS,
    RENDERED_ENVELOPE_BYTES,
};
use hsm_linux_probe_logs::host_config::HostConfiguration;
use hsm_linux_probe_logs::product_keys::{redact_all, Answer, Key};
use hsm_linux_probe_logs::status::Status;

use super::log_configuration::{self, write_handover_as};
use crate::logging::Logger;
use crate::secret;

/// At most this much of a server's refusal is reported.
const MAX_REASON: usize = 200;

/// One GET of an additional product's configuration with that product's key.
pub trait ConfigurationFetch: Send {
    fn fetch(&self, key: &str) -> Answer;
}

/// The real fetch: a collector with the probe's options and the product's key, never started,
/// one GET (as the key check, `product_keys::CollectorKeyCheck`).
pub struct CollectorConfigurationFetch {
    /// The probe's options; its `access_key` is replaced for each fetch.
    pub template: CollectorOptions,
    pub should_cancel: fn() -> bool,
}

impl ConfigurationFetch for CollectorConfigurationFetch {
    fn fetch(&self, key: &str) -> Answer {
        let mut options = self.template.clone();
        options.access_key = key.to_string();
        let collector = Collector::new(&options);
        // The collector copied the key; wipe this copy now.
        secret::wipe(&mut options.access_key);
        let collector = collector.map_err(|error| error.to_string())?;
        collector
            .server_get(PATH, log_configuration::MAX_BYTES, &self.should_cancel)
            .map(|answer| (answer.status, answer.body))
            .map_err(|error| error.to_string())
    }
}

/// A product the last key check found the agent serves: its key and its name.
pub struct ServedKey {
    pub key: Key,
    pub product: String,
}

impl std::fmt::Debug for ServedKey {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        write!(f, "ServedKey({}, {:?})", self.product, self.key)
    }
}

/// What the last round got for one product.
#[derive(Clone, Debug, PartialEq, Eq)]
pub enum Fetched {
    /// Its configuration of this version is handed over.
    Handed(String),
    /// The server has nothing to send for it (404, or a configuration that names nothing).
    NothingToSend,
    /// The server refuses the key (401, 403): its configuration is removed.
    Refused(String),
    /// No configuration this round (no answer, another status, or one the probe refuses): what
    /// is in effect for it stays.
    Failed(String),
}

/// One product of the handover.
#[derive(Clone, Debug, PartialEq, Eq)]
struct Entry {
    product: String,
    version: String,
    /// The configuration's JSON as the server sent it and the probe checked it.
    text: String,
    /// What it adds to the handover ([`rendered_entry_len`]).
    size: usize,
}

impl Entry {
    fn new(tag: &str, product: String, version: String, text: String) -> Self {
        let size = rendered_entry_len(tag, &product, &text);
        Self {
            product,
            version,
            text,
            size,
        }
    }
}

/// Whether `entries` without `leaving` and with `adding` bytes more stay within
/// [`MAX_HANDOVER_BYTES`] once rendered.
fn fits(entries: &BTreeMap<String, Entry>, leaving: &[&str], adding: usize) -> bool {
    let kept: usize = entries
        .iter()
        .filter(|(tag, _)| !leaving.contains(&tag.as_str()))
        .map(|(_, entry)| entry.size)
        .sum();
    RENDERED_ENVELOPE_BYTES + kept + adding <= MAX_HANDOVER_BYTES
}

/// What a 404 leaves of a product: no file (the helper removes them), no known sources (its read
/// positions stay).
fn nothing_to_send() -> String {
    serde_json::to_string(&HostConfiguration {
        version: hsm_linux_probe_logs::sensors::NOTHING.to_string(),
        ..HostConfiguration::default()
    })
    .unwrap_or_default()
}

/// The rounds of fetches and the handover.
pub struct Shipper<F> {
    dir: PathBuf,
    fetch: F,
    /// Tag -> what is handed over for it now.
    entries: BTreeMap<String, Entry>,
    /// Product -> what the last round got for it.
    fetched: BTreeMap<String, Fetched>,
    next: Option<Instant>,
    /// The state of the jitter's generator.
    seed: u64,
    /// Why the handover could not be written, until it is.
    problem: Option<String>,
    /// Tag -> a fingerprint of the key that last claimed it: a product is found by its key, not
    /// by its name, which the server may change. A keyed hash with this process's random keys,
    /// never written anywhere: it cannot be checked against a guessed key, and after a restart
    /// the entries are known by name only.
    owners: BTreeMap<String, u64>,
    salt: std::collections::hash_map::RandomState,
}

impl<F: ConfigurationFetch> Shipper<F> {
    /// `dir` holds the handover; one already there (from before a restart) is what is in effect,
    /// until the first round says otherwise.
    pub fn new(dir: PathBuf, fetch: F, seed: u64) -> Self {
        let entries = std::fs::read_to_string(dir.join(FILE_NAME))
            .map(|text| additional::entries_of(&text))
            .unwrap_or_default()
            .into_iter()
            .filter_map(|(tag, product, text)| {
                let version = HostConfiguration::parse(&text).ok()?.version;
                let entry = Entry::new(&tag, product, version, text);
                Some((tag, entry))
            })
            .collect();
        Self {
            dir,
            fetch,
            entries,
            fetched: BTreeMap::new(),
            next: None,
            seed: seed | 1,
            problem: None,
            owners: BTreeMap::new(),
            salt: std::collections::hash_map::RandomState::new(),
        }
    }

    /// Whether a round is due.
    pub fn due(&self, now: Instant) -> bool {
        self.next.is_none_or(|next| now >= next)
    }

    /// The next jitter, 0..=[`POLL_JITTER_SECS`] s (xorshift: the fleet only needs spreading).
    fn jitter(&mut self) -> Duration {
        self.seed ^= self.seed << 13;
        self.seed ^= self.seed >> 7;
        self.seed ^= self.seed << 17;
        Duration::from_secs(self.seed % (POLL_JITTER_SECS + 1))
    }

    /// One round: fetch every product of `served`, then hand over what changed. `keys`: every key
    /// the probe holds, kept out of whatever is reported. `complete`: the last key check said
    /// something final of every key of the file, so an entry no served product claims goes.
    pub fn round(
        &mut self,
        served: &[ServedKey],
        keys: &[&str],
        complete: bool,
        now: Instant,
        logger: &Logger,
    ) {
        self.next = Some(now + Duration::from_secs(POLL_SECS) + self.jitter());
        let mut entries = self.entries.clone();
        let mut claimed: Vec<String> = Vec::new();
        // The products whose key the server refuses: they go at once.
        let mut dropped: Vec<String> = Vec::new();
        let mut fetched = BTreeMap::new();
        // The tags claimed this round, by the fingerprint of the key that claimed them.
        let mut owners: BTreeMap<String, u64> = BTreeMap::new();
        // A product whose entry was not found (renamed while the probe was down: an entry from
        // before a restart is known by name only) and whose answer did not name its tag: an
        // entry no one claims may be its, so none whose owner is unknown goes this round. After
        // no answer it stays as it is; after "nothing to send" it names nothing, as that
        // product's own entry would (its files go, its read positions stay).
        let mut unsure = false;
        let mut idle = false;
        for served in served {
            let fingerprint = self.salt.hash_one(served.key.expose());
            // The product's entry so far: by its key, else by its name.
            let previous = self
                .owners
                .iter()
                .find(|(tag, owner)| **owner == fingerprint && entries.contains_key(*tag))
                .map(|(tag, _)| tag.clone())
                .or_else(|| {
                    entries
                        .iter()
                        .find(|(_, entry)| entry.product == served.product)
                        .map(|(tag, _)| tag.clone())
                });
            // Renamed on the server: the entry takes the new name.
            if let Some(entry) = previous.as_ref().and_then(|tag| entries.get_mut(tag)) {
                if entry.product != served.product {
                    let tag = previous.as_deref().unwrap_or_default();
                    let text = std::mem::take(&mut entry.text);
                    *entry = Entry::new(tag, served.product.clone(), entry.version.clone(), text);
                }
            }
            let claimed_before = claimed.len();
            let found = previous.is_some();
            let answer = self.fetch.fetch(served.key.expose());
            let outcome = match answer {
                Ok((200, body)) => match accept(&body) {
                    Ok(Some((tag, configuration, text))) => {
                        let version = configuration.version.clone();
                        drop(configuration);
                        let unchanged = previous.as_deref() == Some(tag.as_str())
                            && entries.get(&tag).is_some_and(|e| e.version == version);
                        let size = rendered_entry_len(&tag, &served.product, &text);
                        let leaving: Vec<&str> = [Some(tag.as_str()), previous.as_deref()]
                            .into_iter()
                            .flatten()
                            .collect();
                        if claimed.contains(&tag) {
                            claimed.extend(previous);
                            Fetched::Failed(format!(
                                "its configuration carries the tag {tag} of another product served"
                            ))
                        } else if !unchanged && !fits(&entries, &leaving, size) {
                            // Not kept: what is in effect for it stays, within the limit.
                            claimed.extend(previous);
                            Fetched::Failed(format!(
                                "the configurations of the products served together would be \
                                 larger than {MAX_HANDOVER_BYTES} bytes; this one is {} bytes",
                                text.len()
                            ))
                        } else {
                            if let Some(previous) = previous.filter(|p| *p != tag) {
                                entries.remove(&previous);
                            }
                            if unchanged {
                                if let Some(entry) = entries.get_mut(&tag) {
                                    if entry.product != served.product {
                                        let text = std::mem::take(&mut entry.text);
                                        *entry = Entry::new(
                                            &tag,
                                            served.product.clone(),
                                            entry.version.clone(),
                                            text,
                                        );
                                    }
                                }
                            } else {
                                let entry =
                                    Entry::new(&tag, served.product.clone(), version.clone(), text);
                                entries.insert(tag.clone(), entry);
                            }
                            claimed.push(tag);
                            Fetched::Handed(version)
                        }
                    }
                    Ok(None) => self.nothing(&mut entries, &mut claimed, previous, served),
                    Err(reason) => {
                        claimed.extend(previous);
                        Fetched::Failed(format!(
                            "the server's answer is refused: {}",
                            redact_all(&reason, keys)
                        ))
                    }
                },
                Ok((404, _)) => self.nothing(&mut entries, &mut claimed, previous, served),
                Ok((status @ (401 | 403), body)) => {
                    dropped.extend(previous);
                    let why = reason_of(&body, keys);
                    Fetched::Refused(if why.is_empty() {
                        format!("the server refuses the key ({status})")
                    } else {
                        format!("the server refuses the key ({status}): {why}")
                    })
                }
                Ok((status, body)) => {
                    claimed.extend(previous);
                    let why = reason_of(&body, keys);
                    Fetched::Failed(if why.is_empty() {
                        format!("the server answered {status}")
                    } else {
                        format!("the server answered {status}: {why}")
                    })
                }
                Err(error) => {
                    claimed.extend(previous);
                    Fetched::Failed(redact_all(&error, keys))
                }
            };
            if claimed.len() > claimed_before {
                if let Some(tag) = claimed.last() {
                    owners.insert(tag.clone(), fingerprint);
                }
            } else if !found {
                match outcome {
                    Fetched::Refused(_) => {}
                    Fetched::NothingToSend => idle = true,
                    _ => unsure = true,
                }
            }
            fetched.insert(served.product.clone(), outcome);
        }
        // An entry no product claims: its key is gone from the file, refused, or may not send
        // logs. It goes only when the check said so of every key, and, while it is not known
        // whose it is, only when every product without an entry named its tag.
        let known = &self.owners;
        let unknown = |tag: &String| {
            !claimed.contains(tag) && !known.contains_key(tag) && !owners.contains_key(tag)
        };
        entries.retain(|tag, _| {
            !dropped.contains(tag)
                && (claimed.contains(tag) || !complete || ((unsure || idle) && unknown(tag)))
        });
        if complete && idle && !unsure {
            for (tag, entry) in entries.iter_mut().filter(|(tag, _)| unknown(tag)) {
                let nothing = hsm_linux_probe_logs::sensors::NOTHING.to_string();
                *entry = Entry::new(tag, entry.product.clone(), nothing, nothing_to_send());
            }
        }
        // Owners known before stay for the entries no one claimed this round (a check that did
        // not answer for every key).
        for (tag, owner) in &self.owners {
            if entries.contains_key(tag) && !owners.contains_key(tag) {
                owners.insert(tag.clone(), *owner);
            }
        }
        self.owners = owners;
        self.fetched = fetched;
        if entries != self.entries || self.problem.is_some() {
            match self.write(&entries) {
                Ok(()) => {
                    for (tag, entry) in &entries {
                        if self.entries.get(tag) != Some(entry) {
                            logger.info(format!(
                                "product logs: the configuration {} of '{}' handed to the helper",
                                entry.version, entry.product
                            ));
                        }
                    }
                    for (tag, entry) in &self.entries {
                        if !entries.contains_key(tag) {
                            logger.info(format!(
                                "product logs: '{}' is served no more: its configuration, logins \
                                 and read positions go",
                                entry.product
                            ));
                        }
                    }
                    self.entries = entries;
                    self.problem = None;
                }
                Err(error) => {
                    let problem = format!(
                        "cannot write {}: {error}",
                        self.dir.join(FILE_NAME).display()
                    );
                    if self.problem.as_ref() != Some(&problem) {
                        logger.warn(format!("product logs: {problem} (what is in effect stays)"));
                    }
                    self.problem = Some(problem);
                }
            }
        }
    }

    /// A product with nothing to send: its entry, if it has one, names nothing (its files go, its
    /// read positions stay).
    fn nothing(
        &self,
        entries: &mut BTreeMap<String, Entry>,
        claimed: &mut Vec<String>,
        previous: Option<String>,
        served: &ServedKey,
    ) -> Fetched {
        if let Some(tag) = previous {
            // Smaller than any configuration that names something: it always fits.
            let entry = Entry::new(
                &tag,
                served.product.clone(),
                hsm_linux_probe_logs::sensors::NOTHING.to_string(),
                nothing_to_send(),
            );
            entries.insert(tag.clone(), entry);
            claimed.push(tag);
        }
        Fetched::NothingToSend
    }

    /// Write the handover, or remove it when no product is left.
    fn write(&self, entries: &BTreeMap<String, Entry>) -> std::io::Result<()> {
        if entries.is_empty() {
            return match std::fs::remove_file(self.dir.join(FILE_NAME)) {
                Err(error) if error.kind() != std::io::ErrorKind::NotFound => Err(error),
                _ => Ok(()),
            };
        }
        let text = additional::render(
            entries
                .iter()
                .map(|(tag, e)| (tag.as_str(), e.product.as_str(), e.text.as_str())),
        );
        write_handover_as(&self.dir, FILE_NAME, &text)
    }

    /// What the agent ships of each product of `served`, for `Other products`: (product, state,
    /// error). `status`: the helper's last report.
    pub fn states(
        &self,
        served: &[ServedKey],
        status: Option<&Status>,
    ) -> Vec<(String, String, bool)> {
        served
            .iter()
            .filter_map(|served| {
                let fetched = self.fetched.get(&served.product)?;
                let entry = self
                    .entries
                    .iter()
                    .find(|(_, entry)| entry.product == served.product);
                let in_effect = |text: String| match entry {
                    Some((_, entry)) => format!("{text}; {} stays in effect", entry.version),
                    None => text,
                };
                let (state, error) = match fetched {
                    Fetched::Handed(version) => {
                        let helper = entry
                            .and_then(|(tag, _)| status?.additional.get(tag))
                            .filter(|state| state.version.as_deref() == Some(version.as_str()));
                        match helper {
                            Some(state) => (state.line(), !state.complete),
                            None if entry.is_some() => {
                                (format!("{version} handed over to the helper"), false)
                            }
                            None => (format!("{version} not handed over to the helper"), true),
                        }
                    }
                    Fetched::NothingToSend => ("nothing to send".to_string(), false),
                    Fetched::Refused(why) => (format!("{why}; not shipped"), true),
                    Fetched::Failed(why) => (in_effect(format!("not fetched: {why}")), true),
                };
                let state = match &self.problem {
                    Some(problem) => format!("{state}; {problem}"),
                    None => state,
                };
                Some((
                    served.product.clone(),
                    state,
                    error || self.problem.is_some(),
                ))
            })
            .collect()
    }
}

/// A 200's body as an additional configuration: `Ok(None)` when it names nothing.
fn accept(body: &[u8]) -> Result<Option<(String, HostConfiguration, String)>, String> {
    let text = std::str::from_utf8(body).map_err(|_| "not UTF-8 text".to_string())?;
    let configuration = HostConfiguration::parse(text)?;
    Ok(
        additional::tag_of(&configuration)?
            .map(|tag| (tag, configuration, text.trim().to_string())),
    )
}

/// A refusal's text, without any key the probe holds, one short line.
fn reason_of(body: &[u8], keys: &[&str]) -> String {
    let text = String::from_utf8_lossy(body);
    let text = match serde_json::from_str::<serde_json::Value>(&text) {
        Ok(serde_json::Value::String(inner)) => inner,
        _ => text.into_owned(),
    };
    let text: String = redact_all(&text, keys)
        .chars()
        .map(|c| if c.is_control() { ' ' } else { c })
        .collect();
    let text = text.trim();
    if text.chars().count() > MAX_REASON {
        text.chars().take(MAX_REASON).collect::<String>() + "…"
    } else {
        text.to_string()
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::logging::Level;
    use hsm_linux_probe_logs::product_keys::parse;
    use hsm_linux_probe_logs::status::AdditionalStatus;
    use std::sync::atomic::{AtomicUsize, Ordering};
    use std::sync::{Arc, Mutex};

    const A: &str = "0f8fad5b-d9cb-469f-a165-70867728950e";
    const B: &str = "7c9e6679-7425-40de-944b-e07fc1f90ae7";
    const OWN: &str = "1b4e28ba-2fa1-11d2-883f-0016d3cca427";
    /// Every key the probe holds in these tests.
    const KEYS: [&str; 3] = [A, B, OWN];

    static NEXT: AtomicUsize = AtomicUsize::new(0);

    fn temp_dir() -> PathBuf {
        let dir = std::env::temp_dir().join(format!(
            "hsm-probe-additional-{}-{}",
            std::process::id(),
            NEXT.fetch_add(1, Ordering::SeqCst)
        ));
        let _ = std::fs::remove_dir_all(&dir);
        std::fs::create_dir_all(&dir).unwrap();
        dir
    }

    /// Answers per key from a script, recording every key asked with.
    #[derive(Clone, Default)]
    struct Scripted {
        answers: Arc<Mutex<BTreeMap<String, Vec<Answer>>>>,
        asked: Arc<Mutex<Vec<String>>>,
    }

    impl Scripted {
        fn answer(&self, key: &str, answer: Answer) {
            self.answers
                .lock()
                .unwrap()
                .entry(key.to_string())
                .or_default()
                .push(answer);
        }
    }

    impl ConfigurationFetch for Scripted {
        fn fetch(&self, key: &str) -> Answer {
            self.asked.lock().unwrap().push(key.to_string());
            let mut answers = self.answers.lock().unwrap();
            match answers.get_mut(key) {
                Some(list) if list.len() > 1 => list.remove(0),
                Some(list) if list.len() == 1 => list[0].clone(),
                _ => Err(format!("GET {PATH} failed for {key}")),
            }
        }
    }

    pub(crate) fn tagged(tag: &str, version: &str) -> String {
        format!(
            r#"{{"version":"{version}","files":[{{"name":"{tag}-source-app.json","version":"r1","spec":{{"sources":{{"{tag}-src-app":{{"type":"file","include":["/var/log/hsm/a/*.log"],"maxLineBytes":102400}}}}}}}}],"secrets":{{"{tag}.short_user":"u","{tag}.short_password":"not-a-real-password"}},"knownSources":["{tag}-src-old"]}}"#
        )
    }

    fn ok(tag: &str, version: &str) -> Answer {
        Ok((200, tagged(tag, version).into_bytes()))
    }

    /// The products served: (key, product).
    fn served(keys: &[(&str, &str)]) -> Vec<ServedKey> {
        let text: String = keys.iter().map(|(key, _)| format!("{key}\n")).collect();
        parse(&text, None)
            .keys
            .into_iter()
            .zip(keys)
            .map(|(key, (_, product))| ServedKey {
                key,
                product: product.to_string(),
            })
            .collect()
    }

    struct World {
        dir: PathBuf,
        fetch: Scripted,
        shipper: Shipper<Scripted>,
        start: Instant,
        logger: Logger,
    }

    impl World {
        fn new() -> World {
            Self::in_dir(temp_dir())
        }

        fn in_dir(dir: PathBuf) -> World {
            let fetch = Scripted::default();
            let shipper = Shipper::new(dir.join("product-logs"), fetch.clone(), 42);
            World {
                dir,
                fetch,
                shipper,
                start: Instant::now(),
                logger: Logger::new(Level::Error, None),
            }
        }

        fn round(&mut self, secs: u64, served: &[ServedKey], complete: bool) {
            let now = self.start + Duration::from_secs(secs);
            self.shipper
                .round(served, &KEYS, complete, now, &self.logger);
        }

        fn handover(&self) -> Option<additional::Handover> {
            let text =
                std::fs::read_to_string(self.dir.join("product-logs").join(FILE_NAME)).ok()?;
            Some(additional::parse(&text).unwrap())
        }

        fn versions(&self) -> Vec<(String, String, String)> {
            self.handover()
                .map(|h| {
                    h.products
                        .into_iter()
                        .map(|p| (p.tag, p.product, p.configuration.version))
                        .collect()
                })
                .unwrap_or_default()
        }
    }

    impl Drop for World {
        fn drop(&mut self) {
            let _ = std::fs::remove_dir_all(&self.dir);
        }
    }

    fn entry(tag: &str, product: &str, version: &str) -> (String, String, String) {
        (tag.into(), product.into(), version.into())
    }

    #[test]
    fn each_product_is_fetched_with_its_own_key_and_both_are_handed_over() {
        let mut world = World::new();
        world.fetch.answer(A, ok("p0000000a", "va1"));
        world.fetch.answer(B, ok("p0000000b", "vb1"));
        let served = served(&[(A, "Billing"), (B, "Gateway")]);
        world.round(0, &served, true);
        assert_eq!(*world.fetch.asked.lock().unwrap(), [A, B]);
        assert_eq!(
            world.versions(),
            [
                entry("p0000000a", "Billing", "va1"),
                entry("p0000000b", "Gateway", "vb1")
            ]
        );
        #[cfg(unix)]
        {
            use std::os::unix::fs::MetadataExt;
            let file = world.dir.join("product-logs").join(FILE_NAME);
            assert_eq!(std::fs::metadata(&file).unwrap().mode() & 0o777, 0o600);
            // SAFETY: geteuid has no preconditions.
            let me = unsafe { libc::geteuid() };
            let read = additional::read_from(&file, &[me]).unwrap().unwrap();
            assert_eq!(read.products.len(), 2, "the helper takes it");
        }
        // The handover never holds a key.
        let text = std::fs::read_to_string(world.dir.join("product-logs").join(FILE_NAME)).unwrap();
        assert!(!text.contains(&A[..8]) && !text.contains(&B[..8]));
    }

    #[test]
    fn rounds_come_every_minute_with_jitter_and_only_a_new_version_is_handed_over() {
        let mut world = World::new();
        world.fetch.answer(A, ok("p0000000a", "va1"));
        world.fetch.answer(A, ok("p0000000a", "va1"));
        world.fetch.answer(A, ok("p0000000a", "va2"));
        let served = served(&[(A, "Billing")]);
        assert!(world.shipper.due(world.start));
        world.round(0, &served, true);
        let next = world.shipper.next.unwrap() - world.start;
        assert!(
            next >= Duration::from_secs(POLL_SECS)
                && next <= Duration::from_secs(POLL_SECS + POLL_JITTER_SECS),
            "{next:?}"
        );
        assert!(!world.shipper.due(world.start + Duration::from_secs(59)));
        let file = world.dir.join("product-logs").join(FILE_NAME);
        let written = std::fs::metadata(&file).unwrap().modified().unwrap();
        std::thread::sleep(Duration::from_millis(20));
        world.round(80, &served, true);
        assert_eq!(
            std::fs::metadata(&file).unwrap().modified().unwrap(),
            written,
            "the same version is not written again"
        );
        world.round(160, &served, true);
        assert_eq!(world.versions(), [entry("p0000000a", "Billing", "va2")]);
        assert_eq!(world.fetch.asked.lock().unwrap().len(), 3);
        // Jitters differ between rounds.
        let mut seen = std::collections::BTreeSet::new();
        for _ in 0..20 {
            seen.insert(world.shipper.jitter());
        }
        assert!(seen.len() > 3, "{seen:?}");
    }

    #[test]
    fn a_failed_fetch_keeps_what_is_in_effect_and_a_refused_key_drops_the_product() {
        let mut world = World::new();
        world.fetch.answer(A, ok("p0000000a", "va1"));
        world.fetch.answer(
            A,
            Ok((
                503,
                b"\"The host configuration is refused: an older product has the tag\"".to_vec(),
            )),
        );
        world.fetch.answer(A, Err(format!("GET failed for {A}")));
        world.fetch.answer(A, Ok((200, b"{\"version\":\"x\",\"files\":[{\"name\":\"source-own.json\",\"version\":\"r\",\"spec\":{}}]}".to_vec())));
        world.fetch.answer(
            A,
            Ok((403, format!("\"AccessKey {A} is blocked.\"").into_bytes())),
        );
        let served = served(&[(A, "Billing")]);
        world.round(0, &served, true);
        for (secs, reason) in [
            (100, "not fetched: the server answered 503: The host configuration is refused"),
            (200, "not fetched: GET failed for <key>"),
            (300, "not fetched: the server's answer is refused: 'source-own.json' carries no product tag"),
        ] {
            world.round(secs, &served, true);
            assert_eq!(world.versions(), [entry("p0000000a", "Billing", "va1")], "{reason}");
            let states = world.shipper.states(&served, None);
            assert_eq!(states.len(), 1);
            assert!(states[0].1.starts_with(reason), "{:?}", states[0]);
            assert!(states[0].1.ends_with("; va1 stays in effect"), "{:?}", states[0]);
            assert!(states[0].2, "an error");
            assert!(!states[0].1.contains(&A[..8]), "{:?}", states[0]);
        }
        world.round(400, &served, true);
        assert_eq!(
            world.handover(),
            None,
            "the product goes: no handover is left"
        );
        let states = world.shipper.states(&served, None);
        assert_eq!(
            states[0].1,
            "the server refuses the key (403): AccessKey <key> is blocked.; not shipped"
        );
    }

    #[test]
    fn nothing_to_send_removes_the_files_and_keeps_the_read_positions() {
        let mut world = World::new();
        world.fetch.answer(A, ok("p0000000a", "va1"));
        world.fetch.answer(A, Ok((404, Vec::new())));
        let served = served(&[(A, "Billing")]);
        world.round(0, &served, true);
        world.round(100, &served, true);
        let handover = world.handover().unwrap();
        assert_eq!(handover.products.len(), 1);
        let product = &handover.products[0];
        assert_eq!(product.tag, "p0000000a");
        assert!(product.configuration.files.is_empty());
        assert!(product.configuration.secrets.0.is_empty());
        assert_eq!(
            product.configuration.known_sources, None,
            "its read positions stay"
        );
        assert_eq!(world.shipper.states(&served, None)[0].1, "nothing to send");
    }

    /// The bot's finding on part 6c: a product renamed on the server is found by its key, so a
    /// failed fetch right after the rename keeps what is in effect under the new name.
    #[test]
    fn a_renamed_product_whose_fetch_fails_keeps_what_is_in_effect() {
        let mut world = World::new();
        world.fetch.answer(A, ok("p0000000a", "va1"));
        world.fetch.answer(A, Ok((503, b"\"busy\"".to_vec())));
        world.round(0, &served(&[(A, "Billing")]), true);
        let renamed = served(&[(A, "Billing Ltd")]);
        world.round(100, &renamed, true);
        assert_eq!(world.versions(), [entry("p0000000a", "Billing Ltd", "va1")]);
        assert_eq!(
            world.shipper.states(&renamed, None)[0].1,
            "not fetched: the server answered 503: busy; va1 stays in effect"
        );
    }

    /// Renamed, then nothing to send: its files go and its read positions stay, as without the
    /// rename.
    #[test]
    fn a_renamed_product_with_nothing_to_send_keeps_its_read_positions() {
        let mut world = World::new();
        world.fetch.answer(A, ok("p0000000a", "va1"));
        world.fetch.answer(A, Ok((404, Vec::new())));
        world.round(0, &served(&[(A, "Billing")]), true);
        world.round(100, &served(&[(A, "Billing Ltd")]), true);
        let handover = world.handover().unwrap();
        assert_eq!(handover.products.len(), 1);
        let product = &handover.products[0];
        assert_eq!(
            (product.tag.as_str(), product.product.as_str()),
            ("p0000000a", "Billing Ltd")
        );
        assert!(product.configuration.files.is_empty());
        assert_eq!(
            product.configuration.known_sources, None,
            "its read positions stay"
        );
    }

    /// Renamed while the probe was down: after the restart the entry is known by its old name
    /// only. While the renamed product's answer does not name its tag (no answer, 503, 404), no
    /// unclaimed entry goes; once it does, the entry is its.
    #[test]
    fn a_product_renamed_while_the_probe_was_down_is_not_swept_after_the_restart() {
        let mut world = World::new();
        world.fetch.answer(A, ok("p0000000a", "va1"));
        world.fetch.answer(B, ok("p0000000b", "vb1"));
        world.round(0, &served(&[(A, "Billing"), (B, "Gateway")]), true);
        let dir = std::mem::take(&mut world.dir);
        drop(world);
        let mut world = World::in_dir(dir);
        world.fetch.answer(A, Ok((503, Vec::new())));
        world.fetch.answer(A, Ok((404, Vec::new())));
        world.fetch.answer(A, ok("p0000000a", "va2"));
        world.fetch.answer(B, ok("p0000000b", "vb1"));
        let renamed = served(&[(A, "Billing Ltd"), (B, "Gateway")]);
        world.round(0, &renamed, true);
        let kept = [
            entry("p0000000a", "Billing", "va1"),
            entry("p0000000b", "Gateway", "vb1"),
        ];
        assert_eq!(world.versions(), kept, "a 503 sweeps nothing");
        world.round(100, &renamed, true);
        assert_eq!(
            world.versions(),
            [
                entry("p0000000a", "Billing", "none"),
                entry("p0000000b", "Gateway", "vb1")
            ],
            "a 404 sweeps nothing: the entry no one claims names nothing, its read positions stay"
        );
        world.round(200, &renamed, true);
        assert_eq!(
            world.versions(),
            [
                entry("p0000000a", "Billing Ltd", "va2"),
                entry("p0000000b", "Gateway", "vb1")
            ]
        );
    }

    /// After a restart, "nothing to send" for a product renamed while the probe was down: no
    /// entry is known to be its, so every entry no one claims names nothing (a product whose key
    /// went while the probe was down ships nothing more, and no read position goes) until its
    /// answer names its tag.
    #[test]
    fn after_a_restart_nothing_to_send_of_a_renamed_product_stops_the_unclaimed_and_keeps_their_positions(
    ) {
        let mut world = World::new();
        world.fetch.answer(A, ok("p0000000a", "va1"));
        world.fetch.answer(B, ok("p0000000b", "vb1"));
        world.round(0, &served(&[(A, "Billing"), (B, "Gateway")]), true);
        let dir = std::mem::take(&mut world.dir);
        drop(world);
        let mut world = World::in_dir(dir);
        world.fetch.answer(A, Ok((404, Vec::new())));
        world.fetch.answer(A, ok("p0000000a", "va2"));
        let renamed = served(&[(A, "Billing Ltd")]);
        world.round(0, &renamed, true);
        assert_eq!(
            world.versions(),
            [
                entry("p0000000a", "Billing", "none"),
                entry("p0000000b", "Gateway", "none")
            ]
        );
        let handover = world.handover().unwrap();
        assert!(handover
            .products
            .iter()
            .all(|p| p.configuration.files.is_empty()
                && p.configuration.secrets.0.is_empty()
                && p.configuration.known_sources.is_none()));
        world.round(100, &renamed, true);
        assert_eq!(world.versions(), [entry("p0000000a", "Billing Ltd", "va2")]);
    }

    #[test]
    fn a_key_removed_from_the_file_drops_its_product_once_the_check_is_final() {
        let mut world = World::new();
        world.fetch.answer(A, ok("p0000000a", "va1"));
        world.fetch.answer(B, ok("p0000000b", "vb1"));
        world.round(0, &served(&[(A, "Billing"), (B, "Gateway")]), true);
        // After the restart: a new shipper reads what is handed over; B's key is gone.
        let dir = std::mem::take(&mut world.dir);
        drop(world);
        let mut world = World::in_dir(dir);
        world.fetch.answer(A, Err("no answer".into()));
        let only_a = served(&[(A, "Billing")]);
        // The check did not reach the server for every key: nothing goes.
        world.round(0, &only_a, false);
        assert_eq!(world.versions().len(), 2);
        // A's fetch fails, but A keeps its entry by name; B is no product served: it goes.
        world.round(100, &only_a, true);
        assert_eq!(world.versions(), [entry("p0000000a", "Billing", "va1")]);
        // No key at all (the file removed): everything goes.
        world.round(200, &[], true);
        assert_eq!(world.handover(), None);
    }

    #[test]
    fn the_handover_stays_within_its_limit() {
        let mut world = World::new();
        let big = |tag: &str| {
            let text = tagged(tag, "v1");
            let pad = " ".repeat(MAX_HANDOVER_BYTES * 2 / 3);
            Ok((
                200,
                text.replacen("\"files\"", &format!("{pad}\"files\""), 1)
                    .into_bytes(),
            ))
        };
        world.fetch.answer(A, big("p0000000a"));
        world.fetch.answer(B, big("p0000000b"));
        let served = served(&[(A, "Billing"), (B, "Gateway")]);
        world.round(0, &served, true);
        assert_eq!(world.versions(), [entry("p0000000a", "Billing", "v1")]);
        let states = world.shipper.states(&served, None);
        assert!(states[1].1.contains("would be larger than"), "{states:?}");
    }

    /// An answer made `bytes` long once rendered for `product` (padding before `files`).
    fn sized(tag: &str, version: &str, product: &str, bytes: usize) -> Answer {
        let text = tagged(tag, version);
        let base = rendered_entry_len(tag, product, &text);
        let pad = " ".repeat(bytes - base);
        Ok((
            200,
            text.replacen("\"files\"", &format!("{pad}\"files\""), 1)
                .into_bytes(),
        ))
    }

    /// Codex's finding on part 6c: the limit is kept as the answers come, so an answer that would
    /// pass it is not kept (what is in effect for its product stays), and a later one that fits
    /// still is; the file written is within the limit.
    #[test]
    fn the_limit_stops_keeping_answers_as_they_come() {
        let mut world = World::new();
        let third = MAX_HANDOVER_BYTES / 3;
        world
            .fetch
            .answer(A, sized("p0000000a", "va1", "Billing", 2 * third));
        world
            .fetch
            .answer(B, sized("p0000000b", "vb1", "Gateway", 2 * third));
        let c = "2c1d7e4a-9b3f-4e8d-a1c2-5f6e7d8c9b0a";
        world
            .fetch
            .answer(c, sized("p0000000c", "vc1", "Shop", third / 2));
        let served = served(&[(A, "Billing"), (B, "Gateway"), (c, "Shop")]);
        world.round(0, &served, true);
        assert_eq!(
            world.versions(),
            [
                entry("p0000000a", "Billing", "va1"),
                entry("p0000000c", "Shop", "vc1")
            ]
        );
        assert!(
            world
                .shipper
                .entries
                .values()
                .map(|e| e.size)
                .sum::<usize>()
                <= MAX_HANDOVER_BYTES
        );
        let file = world.dir.join("product-logs").join(FILE_NAME);
        assert!(std::fs::metadata(&file).unwrap().len() as usize <= MAX_HANDOVER_BYTES);
        let states = world.shipper.states(&served, None);
        assert!(
            states[1].1.starts_with("not fetched: the configurations of the products served together would be larger than"),
            "{states:?}"
        );
        assert!(states[1].2);

        // Billing grows past what is left: its version in effect stays, and so does Shop.
        world.fetch.answer(
            A,
            sized("p0000000a", "va2", "Billing", 2 * third + third / 2 + 1024),
        );
        world.round(100, &served, true);
        assert_eq!(
            world.versions(),
            [
                entry("p0000000a", "Billing", "va1"),
                entry("p0000000c", "Shop", "vc1")
            ]
        );
    }

    /// A product name JSON escapes (every `"` is two bytes in the file) counts as written: an
    /// answer that fits only by its unescaped length is not kept.
    #[test]
    fn an_escaped_product_name_counts_as_the_file_holds_it() {
        let mut world = World::new();
        let name = "\"".repeat(4096);
        let text = tagged("p0000000a", "va1");
        // Within the limit by the name's own length, past it by its escaped one.
        let unescaped =
            RENDERED_ENVELOPE_BYTES + rendered_entry_len("p0000000a", "", &text) + name.len();
        let pad = " ".repeat(MAX_HANDOVER_BYTES - unescaped);
        world.fetch.answer(
            A,
            Ok((
                200,
                text.replacen("\"files\"", &format!("{pad}\"files\""), 1)
                    .into_bytes(),
            )),
        );
        let quoted = served(&[(A, name.as_str())]);
        world.round(0, &quoted, true);
        assert!(world.versions().is_empty());
        let states = world.shipper.states(&quoted, None);
        assert!(states[0].1.contains("would be larger than"), "{states:?}");

        // The same answer with a plain name of that length fits.
        let mut world = World::new();
        let plain = "b".repeat(4096);
        world.fetch.answer(
            A,
            Ok((
                200,
                tagged("p0000000a", "va1")
                    .replacen("\"files\"", &format!("{pad}\"files\""), 1)
                    .into_bytes(),
            )),
        );
        world.round(0, &served(&[(A, plain.as_str())]), true);
        assert_eq!(world.versions().len(), 1);
        let file = world.dir.join("product-logs").join(FILE_NAME);
        assert!(std::fs::metadata(&file).unwrap().len() as usize <= MAX_HANDOVER_BYTES);
    }

    /// Codex's finding on part 6c: the server's answer for one key, or the transfer's error, may
    /// carry another key of the file or the probe's own: none of them is reported.
    #[test]
    fn what_the_server_says_quotes_no_key_the_probe_holds() {
        let mut world = World::new();
        world.fetch.answer(
            A,
            Ok((
                403,
                format!(
                    "\"AccessKey {A} is blocked; {B} and {}\"",
                    OWN.to_uppercase()
                )
                .into_bytes(),
            )),
        );
        world.fetch.answer(
            B,
            Ok((
                503,
                format!("refused for {}", A.replace('-', "")).into_bytes(),
            )),
        );
        let served = served(&[(A, "Billing"), (B, "Gateway")]);
        world.round(0, &served, true);
        let mut world_errors = World::new();
        world_errors
            .fetch
            .answer(A, Err(format!("GET failed: {B} {OWN}")));
        world_errors
            .fetch
            .answer(B, Ok((200, format!("not json {OWN}").into_bytes())));
        world_errors.round(0, &served, true);
        let states = format!(
            "{:?} {:?}",
            world.shipper.states(&served, None),
            world_errors.shipper.states(&served, None)
        );
        for key in KEYS {
            assert!(!states.to_ascii_lowercase().contains(&key[..8]), "{states}");
        }
        assert!(states.contains("<key>"), "{states}");
    }

    #[test]
    fn the_state_names_what_the_helper_applied() {
        let mut world = World::new();
        world.fetch.answer(A, ok("p0000000a", "va1"));
        let served = served(&[(A, "Billing")]);
        world.round(0, &served, true);
        assert_eq!(
            world.shipper.states(&served, None),
            [(
                "Billing".to_string(),
                "va1 handed over to the helper".to_string(),
                false
            )]
        );
        let mut status = Status::new(1, 2);
        status.additional.insert(
            "p0000000a".into(),
            AdditionalStatus {
                product: "Billing".into(),
                version: Some("va1".into()),
                complete: true,
                problem: None,
            },
        );
        assert_eq!(
            world.shipper.states(&served, Some(&status)),
            [("Billing".to_string(), "applied va1".to_string(), false)]
        );
        status.additional.get_mut("p0000000a").unwrap().complete = false;
        status.additional.get_mut("p0000000a").unwrap().problem =
            Some("p0000000a-source-app.json r1 refused: x".into());
        let states = world.shipper.states(&served, Some(&status));
        assert_eq!(
            states[0].1,
            "va1 not fully applied: p0000000a-source-app.json r1 refused: x"
        );
        assert!(states[0].2);
    }

    /// The real fetch against a stub server (#2118 part 6c, "Seen when"): two keys, two
    /// configurations, each asked for with `as=additional` and its own key (never the probe's),
    /// both handed over for the helper.
    #[test]
    fn two_keys_fetch_two_configurations_from_the_server_and_both_are_handed_over() {
        use std::io::{Read as _, Write as _};
        let listener = std::net::TcpListener::bind("127.0.0.1:0").unwrap();
        let port = listener.local_addr().unwrap().port();
        let server = std::thread::spawn(move || {
            let mut heads = Vec::new();
            for _ in 0..2 {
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
                let head = String::from_utf8_lossy(&raw).to_string();
                let body = if head.lines().any(|l| l == format!("Key: {A}")) {
                    tagged("p0000000a", "va1")
                } else if head.lines().any(|l| l == format!("Key: {B}")) {
                    tagged("p0000000b", "vb1")
                } else {
                    String::new()
                };
                let status = if body.is_empty() {
                    "401 Unauthorized"
                } else {
                    "200 OK"
                };
                let answer = format!(
                    "HTTP/1.1 {status}\r\nContent-Length: {}\r\nConnection: close\r\n\r\n{body}",
                    body.len()
                );
                let _ = stream.write_all(answer.as_bytes());
                heads.push(head);
            }
            heads
        });
        let mut template = CollectorOptions::new(OWN, "http://127.0.0.1", port);
        template.allow_plaintext_transport = true;
        template.request_timeout = Some(Duration::from_secs(10));
        let fetch = CollectorConfigurationFetch {
            template,
            should_cancel: || false,
        };
        let dir = temp_dir();
        let mut shipper = Shipper::new(dir.join("product-logs"), fetch, 7);
        let logger = Logger::new(Level::Error, None);
        let served = served(&[(A, "Billing"), (B, "Gateway")]);
        shipper.round(&served, &KEYS, true, Instant::now(), &logger);
        let heads = server.join().unwrap();
        for head in &heads {
            assert!(head.starts_with(&format!("GET {PATH} ")), "{head}");
            assert!(!head.contains(OWN), "never the probe's own key: {head}");
        }
        let text = std::fs::read_to_string(dir.join("product-logs").join(FILE_NAME)).unwrap();
        let handover = additional::parse(&text).unwrap();
        let products: Vec<(&str, &str, &str)> = handover
            .products
            .iter()
            .map(|p| {
                (
                    p.tag.as_str(),
                    p.product.as_str(),
                    p.configuration.version.as_str(),
                )
            })
            .collect();
        assert_eq!(
            products,
            [
                ("p0000000a", "Billing", "va1"),
                ("p0000000b", "Gateway", "vb1")
            ]
        );
        let states: Vec<String> = shipper
            .states(&served, None)
            .iter()
            .map(|(product, state, _)| format!("{product}: {state}"))
            .collect();
        assert_eq!(
            states,
            [
                "Billing: va1 handed over to the helper",
                "Gateway: vb1 handed over to the helper"
            ]
        );
        assert!(!text.contains(&A[..8]) && !text.contains(&B[..8]));
        let _ = std::fs::remove_dir_all(&dir);
    }
}
