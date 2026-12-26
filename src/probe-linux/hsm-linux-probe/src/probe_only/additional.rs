//! The configurations of the other products this host serves (#2118 part 6c): fetched with each
//! product's own key and handed to the helper beside the own one.
//!
//! The rounds and their rules (the polling, the failures, a renamed product, the restart, the
//! redaction and the handover's limit) are the shared crate's
//! ([`hsm_linux_probe_logs::shipper`]), which the Windows agent runs too (part 6c-2). The probe's
//! part is the GET itself ([`CollectorConfigurationFetch`]: a collector with the probe's options
//! and the product's key, never started) and the handover's write (`0600`, atomically, no link
//! followed: `log_configuration::write_handover_as`).

use hsm_collector::{Collector, CollectorOptions};
use hsm_linux_probe_logs::additional::PATH;
use hsm_linux_probe_logs::product_keys::Answer;
pub use hsm_linux_probe_logs::shipper::{ConfigurationFetch, LogLevel, ServedKey, Shipper};

use super::log_configuration;
use crate::logging::Logger;
use crate::probe::PROBE_VERSION;
use crate::secret;

/// The real fetch: a collector with the probe's options and the product's key, never started,
/// one GET (as the key check, `product_keys::CollectorKeyCheck`) that states the agent's version
/// and platform as the own fetch does.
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
        log_configuration::state_agent(&collector, PROBE_VERSION)
            .map_err(|error| error.to_string())?;
        collector
            .server_get(PATH, log_configuration::MAX_BYTES, &self.should_cancel)
            .map(|answer| (answer.status, answer.body))
            .map_err(|error| error.to_string())
    }
}

/// A round's lines, into the probe's log.
pub fn log_into(logger: &Logger) -> impl FnMut(LogLevel, String) + '_ {
    move |level, text| match level {
        LogLevel::Info => logger.info(text),
        LogLevel::Warn => logger.warn(text),
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::logging::Level;
    use hsm_linux_probe_logs::additional::{self, FILE_NAME};
    use hsm_linux_probe_logs::product_keys::parse;
    use std::path::PathBuf;
    use std::time::{Duration, Instant};

    const A: &str = "0f8fad5b-d9cb-469f-a165-70867728950e";
    const B: &str = "7c9e6679-7425-40de-944b-e07fc1f90ae7";
    const OWN: &str = "1b4e28ba-2fa1-11d2-883f-0016d3cca427";
    /// Every key the probe holds in these tests.
    const KEYS: [&str; 3] = [A, B, OWN];

    fn temp_dir() -> PathBuf {
        let dir = std::env::temp_dir().join(format!(
            "hsm-probe-additional-{}-{:?}",
            std::process::id(),
            std::thread::current().id()
        ));
        let _ = std::fs::remove_dir_all(&dir);
        std::fs::create_dir_all(&dir).unwrap();
        dir
    }

    fn tagged(tag: &str, version: &str) -> String {
        format!(
            r#"{{"version":"{version}","files":[{{"name":"{tag}-source-app.json","version":"r1","spec":{{"sources":{{"{tag}-src-app":{{"type":"file","include":["/var/log/hsm/a/*.log"],"maxLineBytes":102400}}}}}}}}],"secrets":{{"{tag}.short_user":"u","{tag}.short_password":"not-a-real-password"}},"knownSources":["{tag}-src-old"]}}"#
        )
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

    /// The real fetch against a stub server (#2118 part 6c, "Seen when"): two keys, two
    /// configurations, each asked for with `as=additional` and its own key (never the probe's),
    /// both handed over for the helper in a file only the probe may read. Each request states the
    /// agent's version and platform: without the version the server leaves out what only newer
    /// agents take (a product's module containers, `knownSources`).
    #[test]
    fn two_keys_fetch_two_configurations_from_the_server_and_both_are_handed_over() {
        use std::io::{Read as _, Write as _};
        use std::os::unix::fs::MetadataExt;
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
        let mut shipper = Shipper::new(
            dir.join("product-logs"),
            fetch,
            7,
            log_configuration::write_handover_as,
        );
        let logger = Logger::new(Level::Error, None);
        let served = served(&[(A, "Billing"), (B, "Gateway")]);
        assert!(shipper.round(&served, &KEYS, true, Instant::now(), &mut log_into(&logger)));
        let heads = server.join().unwrap();
        for head in &heads {
            assert!(head.starts_with(&format!("GET {PATH} ")), "{head}");
            assert!(!head.contains(OWN), "never the probe's own key: {head}");
            let version = format!("X-Agent-Version: {PROBE_VERSION}");
            assert!(head.lines().any(|l| l == version), "{head}");
            assert!(
                head.lines().any(|l| l == "X-Agent-Platform: linux"),
                "{head}"
            );
        }
        let file = dir.join("product-logs").join(FILE_NAME);
        assert_eq!(std::fs::metadata(&file).unwrap().mode() & 0o777, 0o600);
        // SAFETY: geteuid has no preconditions.
        let me = unsafe { libc::geteuid() };
        let read = additional::read_from(&file, &[me]).unwrap().unwrap();
        let products: Vec<(&str, &str, &str)> = read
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
            ],
            "the helper takes it"
        );
        let states: Vec<String> = shipper
            .states(None)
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
        let text = std::fs::read_to_string(&file).unwrap();
        assert!(!text.contains(&A[..8]) && !text.contains(&B[..8]));
        let _ = std::fs::remove_dir_all(&dir);
    }
}
