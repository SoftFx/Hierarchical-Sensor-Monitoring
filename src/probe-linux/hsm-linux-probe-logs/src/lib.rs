//! Product logs on the host (epic #2034, step 5 #2040): the root helper of the HSM Linux probe that
//! runs the bundled Vector.
//!
//! Vector reads and ships the log files straight to the log store; HSM only configures it
//! (ADR-0026). This crate is the agent's side of that:
//!
//! * [`fingerprint`] and [`checkpoints`] — the two Vector internals the agent depends on: the file
//!   fingerprint (CRC-64/ECMA-182 of the first lines) and the file that keeps Vector's read
//!   position per fingerprint. The version is pinned (`src/vector/vector.pin`) and the tests that
//!   `packaging/build-deb.sh` runs against the binary it packages check both against what that
//!   Vector writes (point 13);
//! * [`topology`] — what the agent reads of the configuration in effect;
//! * `files` — the log files the sources follow, their fingerprints and read positions;
//! * `writers` — which files a process holds open for writing (`/proc`);
//! * `deletion` — the deletion rule of points 11 and 12 and its safe delete, inside folders opened
//!   without following links (`folder`) and with a journal of the names it hides;
//! * `explain` — `hsm-linux-probe-logs --explain`: the same decisions for every file, printed,
//!   changing nothing;
//! * [`host_config`] — the host configuration the helper applies (its input from the probe);
//! * `schema` — the structure of each of its files, which the helper checks and renders into
//!   Vector's JSON itself (a fixed set of components, no Vector configuration from outside);
//! * `prune` — inputs that name nothing in effect taken out of the set, so one refused source
//!   does not stop the shared pipeline;
//! * [`platform`] — the host's path rules (Linux or Windows), a runtime value, so either agent's
//!   configuration can be checked anywhere;
//! * [`policy`] — the host's own limits (`/etc/hsm-linux-probe/logs-policy.json`, root's): the
//!   sink hosts, the folders read and the folders deleted in; the host configuration only narrows
//!   them;
//! * `secrets` — the log store's write logins in Vector's `file` secret backend;
//! * `apply` — base file, staging, `vector validate`, the move into place, the reload check and
//!   the restart when a reload does not complete (point 15);
//! * `view` — the folders root binds for the two units before they start: roots no other user can
//!   replace, bound so that no link under them is followed;
//! * `service` and `metrics` — `hsm-vector.service` through systemd, and Vector's internal
//!   metrics over a unix socket only Vector's user may connect to;
//! * [`product_keys`] — the keys of other products the host's administrator lets the agent
//!   serve (#2118 part 6a): their file, its check against the server and its report;
//! * [`additional`] — the configurations of those other products, fetched with each product's
//!   key and shipped beside the own one (#2118 part 6c): their handover, their tag rule, their
//!   merge and what their read positions follow;
//! * [`shipper`] — the rounds that fetch them, the same on both agents (#2118 parts 6c and 6c-2):
//!   the polling, the failures, a renamed product, the restart and the handover's limit;
//! * [`status`] — what the helper reports to the probe, which posts it as sensors;
//! * [`sensors`] — those sensors: their table (paths, types, units, alert) and what one status
//!   means for them, the same for every agent that runs the bundled Vector;
//! * `claims` — a container several sources name on one host is read once, while the products
//!   concerned have everything sent for them in effect; else it is read twice, and said;
//! * `containers` — the containers whose log Docker cannot read: Vector re-reads Docker's error
//!   line in a loop, so the helper stops reading that one container until it is recreated or its
//!   log changes (#2101);
//! * `unpack` — Docker's compressed rotated logs, unpacked so that Vector goes on reading them
//!   (#2208);
//! * `configure` — the configuration step of a pass, the same on both agents (#2118 part 6c-2):
//!   the own configuration and the other products' applied together, a refused product held;
//! * `helper` — one pass of the helper (`src/main.rs` runs it every 30 s).
//!
//! The probe itself uses only [`status`], [`sensors`], [`product_keys`], [`additional`] and
//! [`shipper`] and builds this crate without the `helper` feature.

pub mod additional;
pub mod checkpoints;
pub mod fingerprint;
pub mod host_config;
pub mod platform;
pub mod policy;
pub mod product_keys;
pub mod sensors;
pub mod shipper;
pub mod status;
pub mod topology;

#[cfg(feature = "helper")]
pub mod claims;
#[cfg(feature = "helper")]
pub mod prune;
#[cfg(all(any(target_os = "linux", windows), feature = "helper"))]
pub mod report;
#[cfg(all(any(target_os = "linux", windows), feature = "helper"))]
pub mod rule;
#[cfg(feature = "helper")]
pub mod schema;

#[cfg(feature = "helper")]
pub mod apply;
#[cfg(all(any(target_os = "linux", windows), feature = "helper"))]
pub mod configure;
#[cfg(all(target_os = "linux", feature = "helper"))]
pub mod containers;
#[cfg(all(target_os = "linux", feature = "helper"))]
pub mod deletion;
#[cfg(feature = "helper")]
pub mod docker_files;
#[cfg(all(target_os = "linux", feature = "helper"))]
pub mod explain;
#[cfg(all(any(target_os = "linux", windows), feature = "helper"))]
pub mod files;
#[cfg(all(target_os = "linux", feature = "helper"))]
pub mod folder;
#[cfg(all(target_os = "linux", feature = "helper"))]
pub mod helper;
#[cfg(feature = "helper")]
pub mod metrics;
#[cfg(target_os = "linux")]
pub mod secrets;
pub mod service;
#[cfg(all(target_os = "linux", feature = "helper"))]
pub mod unpack;
#[cfg(all(target_os = "linux", feature = "helper"))]
pub mod view;
#[cfg(all(windows, feature = "helper"))]
pub mod win;
#[cfg(target_os = "linux")]
pub mod writers;
