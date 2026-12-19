//! Docker's containers as the helper finds them for the `docker_logs` sources (#2208).
//!
//! Vector reads Docker's json-file logs itself (`crate::docker_files`) and has no access to the
//! Docker socket. The server names containers, so root looks them up here, in Docker's own folder
//! ([`DOCKER_CONTAINERS`]): the name, image, labels and time of creation in a container's `config.v2.json`, its
//! logging driver and rotation in `hostconfig.json`. Nothing else of those files is kept: they hold
//! the container's environment.
//!
//! * **A recreated container** has a new id and a new file. The helper looks at the folder twice a
//!   second ([`Containers::changed`]) and applies again when what a source reads changed; the file
//!   is read from its start. A container created and removed before that is not read.
//! * **A deleted container** stays in the configuration while Vector still has a file of it open
//!   ([`LINGER`]): its last lines are read through that file only.
//! * **A configuration that stays** because the new one is refused goes on with the containers of
//!   now ([`Containers::keep`], [`Containers::refreshed`]).
//! * **From when on.** A source reads a container from the time the name came into the source, not
//!   what Docker kept from before. That time is kept in [`STATE_FILE`] for each name, so a
//!   container made while the helper did not run is read whole. On the first run after an agent that
//!   read containers through the Docker socket it is the time that agent's Vector was stopped.
//! * **What is not read is said** on the source ([`Containers::not_read`]): a container with another
//!   logging driver, Docker's folder elsewhere, a folder Vector does not see.

use std::collections::{BTreeMap, BTreeSet};
use std::os::unix::fs::MetadataExt;
use std::path::{Path, PathBuf};
use std::time::{Duration, Instant};

use serde::{Deserialize, Serialize};
use serde_json::{json, Value};

use crate::host_config::HostConfiguration;
use crate::policy::{read_regular, Policy, DOCKER_CONTAINERS};
use crate::report::short_id;
use crate::schema::{check_container_name, is_container_id, DockerLogsSourceSpec, FoundContainer};
use crate::status::NotRead;
use crate::topology::container_files;
use crate::unpack::Wanted;
use crate::view::open_root_trusting;

/// Docker's own configuration.
pub const DAEMON_FILE: &str = "/etc/docker/daemon.json";
/// The file under Vector's state folder that keeps since when each name is read.
pub const STATE_FILE: &str = "container-sources.json";
/// What agents before 0.19.0 kept there: the containers whose log the Docker API could not read.
const OLD_STATE_FILE: &str = "unread-containers.json";

const FORMAT: &str = "hsm-container-sources";
const VERSION: u32 = 1;
/// The largest configuration file of a container that is read.
const MAX_CONFIG_BYTES: u64 = 4 << 20;
/// The most rotated files of one container that are read (Docker's `max-file`).
const MAX_ROTATED: u32 = 999;

/// A container as its two files describe it.
#[derive(Clone, Debug, PartialEq, Eq)]
struct Container {
    name: String,
    created: String,
    image: String,
    labels: BTreeMap<String, String>,
    driver: String,
    rotated: u32,
    compressed: bool,
}

/// What a file was when it was read: inode, length, time.
type Stamp = (u64, u64, i64, i64);

/// Since when a source reads each name (Unix, ms), by source id; a prefix ends with `*`.
type Since = BTreeMap<String, BTreeMap<String, i64>>;

#[derive(Serialize, Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
struct StateFile {
    format: String,
    version: u32,
    sources: Since,
}

/// What an agent that read containers through the Docker socket left: the names each source read,
/// and when its Vector was stopped.
#[derive(Clone, Debug, Default)]
pub struct Before {
    pub names: BTreeMap<String, Vec<String>>,
    pub stopped_ms: Option<i64>,
}

/// The containers of this host, and since when each source reads them.
pub struct Containers {
    pub folder: PathBuf,
    pub daemon_file: PathBuf,
    /// Vector's view of the folder (`crate::view`); `None`: not compared (the tests).
    pub view: Option<PathBuf>,
    /// Whose the folders above it may be ([`open_root_trusting`]): root's.
    pub owners: Vec<u32>,
    state: PathBuf,
    /// By id, with what its `config.v2.json` was.
    seen: BTreeMap<String, (Stamp, Container)>,
    folder_problem: Option<String>,
    since: Option<Since>,
    state_problem: Option<String>,
    /// The sources of the configuration learned last, and what each read then.
    sources: BTreeMap<String, DockerLogsSourceSpec>,
    listed: Vec<(String, Vec<FoundContainer>)>,
    /// Those sources are all there are.
    complete: bool,
    /// When the folders of the compressed containers changed last, at the last [`Self::rotated`].
    folders: BTreeMap<String, (i64, i64)>,
    /// The containers of `seen` Docker has deleted, and when that was found.
    gone: BTreeMap<String, Instant>,
    /// [`LINGER`], shorter in the tests.
    linger: Duration,
    /// The container sources of the files in effect ([`Self::keep`]).
    kept: Vec<(String, DockerLogsSourceSpec)>,
}

/// How long a deleted container stays configured at least. Vector looks at a quiet file every 2 s
/// and closes a deleted one once it read it to its end; the container goes when it has.
const LINGER: Duration = Duration::from_secs(5);
/// The longest it stays while Vector does not get on (the log store does not answer).
const LINGER_AT_MOST: Duration = Duration::from_secs(3600);

/// The names a source reads, a prefix with a `*`.
fn names(docker: &DockerLogsSourceSpec) -> Vec<String> {
    match &docker.module {
        Some(module) => module
            .containers
            .iter()
            .map(|c| format!("{}{}", c.name, if c.prefix { "*" } else { "" }))
            .collect(),
        None => docker
            .include_containers
            .iter()
            .map(|name| format!("{name}*"))
            .collect(),
    }
}

/// Whether `name` (of [`names`]) takes the container or the name `other`.
fn takes(name: &str, other: &str) -> bool {
    match name.strip_suffix('*') {
        Some(prefix) => other.starts_with(prefix),
        None => name == other,
    }
}

/// Whether the image filter names `image`: the image itself, or any tag of it.
fn is_image(filter: &str, image: &str) -> bool {
    let name = match image.rsplit_once(':') {
        Some((name, tag)) if !tag.contains('/') => name,
        _ => image,
    };
    filter == image || filter == name
}

/// Whether the label filter (`key` or `key=value`) names one of `labels`.
fn has_label(filter: &str, labels: &BTreeMap<String, String>) -> bool {
    match filter.split_once('=') {
        Some((key, value)) => labels.get(key).is_some_and(|v| v == value),
        None => labels.contains_key(filter),
    }
}

/// The names the source reads `container` by; none: its filters do not take it.
fn read_by(docker: &DockerLogsSourceSpec, container: &Container) -> Vec<String> {
    let name = &container.name;
    let images = &docker.include_images;
    let labels = &docker.include_labels;
    let excluded = docker
        .exclude_containers
        .iter()
        .any(|x| name.starts_with(x.as_str()));
    let image = images.is_empty() || images.iter().any(|i| is_image(i, &container.image));
    // Docker's filters: any of the images, all of the labels.
    let label = labels.iter().all(|l| has_label(l, &container.labels));
    if excluded || !image || !label {
        return Vec::new();
    }
    let mut by = names(docker);
    by.retain(|one| takes(one, name));
    by
}

/// The `docker_logs` sources of a configuration, by id. One outside the schema has none: its file
/// is refused.
fn sources_of(configuration: &HostConfiguration) -> Vec<(String, DockerLogsSourceSpec)> {
    sources_in(configuration.files.iter().map(|file| &file.spec))
}

fn sources_in<'a>(specs: impl Iterator<Item = &'a Value>) -> Vec<(String, DockerLogsSourceSpec)> {
    specs
        .filter_map(|spec| spec.get("sources")?.as_object())
        .flatten()
        .filter_map(|(id, source)| Some((id.clone(), container_source(source)?)))
        .collect()
}

fn container_source(source: &Value) -> Option<DockerLogsSourceSpec> {
    let mut table = source.as_object()?.clone();
    if table.remove("type")?.as_str() != Some("docker_logs") {
        return None;
    }
    serde_json::from_value(Value::Object(table)).ok()
}

fn read_json(path: &Path) -> Option<Value> {
    serde_json::from_str(&read_regular(path, MAX_CONFIG_BYTES).ok()?.1).ok()
}

/// The container of `folder`; `None` while Docker has not written all of it.
fn read_container(folder: &Path) -> Option<Container> {
    let config = read_json(&folder.join("config.v2.json"))?;
    let host = read_json(&folder.join("hostconfig.json"))?;
    let text = |value: &Value| value.as_str().unwrap_or_default().to_string();
    let name = text(&config["Name"]).trim_start_matches('/').to_string();
    check_container_name("", &name).ok()?;
    let log = &host["LogConfig"];
    let option = |key: &str| log["Config"][key].as_str();
    // Docker rotates only with a `max-size`, and keeps `max-file` files, the current one included.
    let files = option("max-file").and_then(|n| n.parse::<u32>().ok());
    let rotated = match option("max-size") {
        Some(size) if size != "-1" => files.unwrap_or(1).saturating_sub(1).min(MAX_ROTATED),
        _ => 0,
    };
    Some(Container {
        name,
        created: text(&config["Created"]),
        image: text(&config["Config"]["Image"]),
        labels: serde_json::from_value(config["Config"]["Labels"].clone()).unwrap_or_default(),
        driver: text(&log["Type"]),
        rotated,
        // As Docker reads it (Go's `strconv.ParseBool`).
        compressed: rotated > 0
            && option("compress")
                .is_some_and(|on| ["1", "t", "T", "true", "TRUE", "True"].contains(&on)),
    })
}

impl Containers {
    /// The host's containers, the times kept in `state_dir`.
    pub fn new(state_dir: &Path) -> Self {
        let _ = std::fs::remove_file(state_dir.join(OLD_STATE_FILE));
        Self {
            folder: DOCKER_CONTAINERS.into(),
            daemon_file: DAEMON_FILE.into(),
            view: None,
            owners: vec![0],
            state: state_dir.join(STATE_FILE),
            seen: BTreeMap::new(),
            folder_problem: None,
            since: None,
            state_problem: None,
            sources: BTreeMap::new(),
            listed: Vec::new(),
            complete: false,
            folders: BTreeMap::new(),
            gone: BTreeMap::new(),
            linger: LINGER,
            kept: Vec::new(),
        }
    }

    /// Why the times could not be read or written, for the status.
    pub fn problem(&self) -> Option<&str> {
        self.state_problem.as_deref()
    }

    /// Why Docker's folder cannot be read, if it cannot.
    fn check_folder(&self) -> Option<String> {
        let shown = self.folder.display();
        let default = self.folder.parent().unwrap_or(&self.folder);
        if let Some(daemon) = read_json(&self.daemon_file) {
            let file = self.daemon_file.display();
            // `graph` is what Docker before 17.05 called it.
            let moved = ["data-root", "graph"]
                .into_iter()
                .filter_map(|key| daemon[key].as_str())
                .find(|root| Path::new(root) != default);
            if let Some(root) = moved {
                return Some(format!(
                    "Docker keeps its containers in {root} (data-root in {file}), and only those \
                     in {shown} are read"
                ));
            }
            let remap = daemon["userns-remap"].as_str().unwrap_or_default();
            if !remap.is_empty() {
                return Some(format!(
                    "Docker keeps its containers in a folder of its own for userns-remap \
                     ({file}), and only those in {shown} are read"
                ));
            }
        }
        match open_root_trusting(&self.folder, &self.owners) {
            Ok(Some(_)) => None,
            Ok(None) => Some(format!(
                "{shown} does not exist: Docker is not on this host, or keeps its containers \
                 elsewhere"
            )),
            Err(why) => Some(format!("{shown}: {why}")),
        }
    }

    /// Look at Docker's folder; a container whose files did not change is not read again.
    fn look(&mut self) {
        self.folder_problem = self.check_folder();
        let mut seen = BTreeMap::new();
        let entries = match (&self.folder_problem, std::fs::read_dir(&self.folder)) {
            (Some(_), _) => None,
            (None, Ok(entries)) => Some(entries),
            (None, Err(error)) => {
                self.folder_problem = Some(format!("{}: {error}", self.folder.display()));
                None
            }
        };
        for entry in entries.into_iter().flatten().flatten() {
            let Ok(id) = entry.file_name().into_string() else {
                continue;
            };
            if !is_container_id(&id) {
                continue;
            }
            let folder = self.folder.join(&id);
            let Ok(m) = std::fs::symlink_metadata(folder.join("config.v2.json")) else {
                continue;
            };
            let stamp = (m.ino(), m.len(), m.mtime(), m.mtime_nsec());
            let known = self.seen.remove(&id).filter(|(then, _)| *then == stamp);
            if let Some(known) = known.or_else(|| Some((stamp, read_container(&folder)?))) {
                seen.insert(id, known);
            }
        }
        // What is left was there before.
        let mut left = std::mem::take(&mut self.seen);
        if self.folder_problem.is_some() {
            left.clear();
        }
        let read = self.listed.iter().flat_map(|(_, found)| found);
        let read: BTreeSet<&str> = read.map(|found| found.id.as_str()).collect();
        left.retain(|id, _| read.contains(id.as_str()));
        self.gone.retain(|id, _| left.contains_key(id));
        for id in left.keys() {
            self.gone.entry(id.clone()).or_insert_with(Instant::now);
        }
        let due = |since: &Instant| since.elapsed() >= self.linger;
        if self.gone.values().any(due) {
            let open = self.open_in_vector();
            left.retain(|id, _| {
                let since = &self.gone[id];
                !due(since)
                    || (since.elapsed() < LINGER_AT_MOST && open.iter().any(|f| f.contains(id)))
            });
        }
        seen.append(&mut left);
        self.seen = seen;
    }

    /// The files Vector has open, as the kernel names them.
    fn open_in_vector(&self) -> Vec<String> {
        // `/proc/<pid>/root/...`
        let inside = self.folder.strip_prefix("/").unwrap_or(&self.folder);
        let depth = inside.components().count();
        let root = self.view.as_ref().and_then(|v| v.ancestors().nth(depth));
        let files = root.and_then(|root| std::fs::read_dir(root.with_file_name("fd")).ok());
        files
            .into_iter()
            .flatten()
            .filter_map(|file| std::fs::read_link(file.ok()?.path()).ok())
            .map(|file| file.to_string_lossy().into_owned())
            .collect()
    }

    /// The short ids of the containers there are, for the read positions of those that are gone;
    /// `None`: not known now.
    pub fn present(&self) -> Option<BTreeSet<String>> {
        let ids = self.seen.keys().filter_map(|id| id.get(..12));
        (self.folder_problem.is_none()).then(|| ids.map(String::from).collect())
    }

    /// The specs in effect: while a new version of one is refused it stays, so its containers are
    /// looked for too.
    pub fn keep(&mut self, specs: &BTreeMap<String, Value>) {
        self.kept = sources_in(specs.values());
    }

    /// Those of `specs` (in effect) that name other containers by now, with these.
    pub fn refreshed(&self, specs: &BTreeMap<String, Value>) -> BTreeMap<String, Value> {
        let now = specs.iter().map(|(name, spec)| {
            let mut now = spec.clone();
            self.fill_spec(&mut now);
            (name.clone(), now)
        });
        now.filter(|(name, now)| specs[name] != *now).collect()
    }

    /// What the source `id` reads of the containers seen last, the oldest first.
    fn found(&self, id: &str, docker: &DockerLogsSourceSpec) -> Vec<FoundContainer> {
        let since = self.since.as_ref().and_then(|since| since.get(id));
        let mut found: Vec<FoundContainer> = self
            .seen
            .iter()
            .filter(|(_, (_, container))| container.driver == "json-file")
            .filter_map(|(container_id, (_, container))| {
                let by = read_by(docker, container);
                if by.is_empty() {
                    return None;
                }
                let since_ms = by
                    .iter()
                    .filter_map(|name| since?.get(name).copied())
                    .min()
                    // Not known for a configuration kept from before (a product held back): as it
                    // was then.
                    .or_else(|| {
                        let before = docker.found.iter().find(|f| f.id == *container_id)?;
                        Some(before.since_ms)
                    })?;
                Some(FoundContainer {
                    id: container_id.clone(),
                    name: container.name.clone(),
                    created: container.created.clone(),
                    image: container.image.clone(),
                    labels: container.labels.clone(),
                    rotated: container.rotated,
                    compressed: container.compressed,
                    since_ms,
                })
            })
            .collect();
        found.sort_by(|a, b| (&a.created, &a.id).cmp(&(&b.created, &b.id)));
        found
    }

    /// Look at the folder and settle since when each name of `configurations` is read: one that is
    /// new to its source, from `now_ms` on. With `all` they are all there is: the times of a source
    /// that is gone are forgotten. `before` is asked once, on the first run.
    pub fn learn<'a>(
        &mut self,
        configurations: impl Iterator<Item = &'a HostConfiguration>,
        all: bool,
        before: impl FnOnce() -> Before,
        now_ms: i64,
    ) {
        self.look();
        self.complete |= all;
        let first = matches!(std::fs::symlink_metadata(&self.state),
            Err(error) if error.kind() == std::io::ErrorKind::NotFound);
        let kept = match self.since.take() {
            Some(since) => since,
            None => self.read_state(first),
        };
        let mut sources: BTreeMap<String, DockerLogsSourceSpec> =
            configurations.flat_map(sources_of).collect();
        let mut since = Since::new();
        if !all {
            since.clone_from(&kept);
            for (id, docker) in std::mem::take(&mut self.sources) {
                sources.entry(id).or_insert(docker);
            }
        }
        let before = if first && !sources.is_empty() {
            before()
        } else {
            Before::default()
        };
        let known = |id: &str, name: &str| {
            let read_before = before.names.get(id).map_or(&[][..], Vec::as_slice);
            kept.get(id)
                .into_iter()
                .flatten()
                // A name that a prefix took before was read before.
                .filter(|(known, _)| *known == name || takes(known, name))
                .map(|(_, &time)| time)
                .min()
                .or_else(|| {
                    let read = read_before.iter().any(|prefix| name.starts_with(prefix));
                    before.stopped_ms.filter(|_| read)
                })
        };
        for (id, docker) in &sources {
            let times = names(docker).into_iter().map(|name| {
                let time = known(id, &name).unwrap_or(now_ms);
                (name, time)
            });
            since.insert(id.clone(), times.collect());
        }
        for (id, docker) in &self.kept {
            for name in names(docker) {
                if let Some(time) = known(id, &name) {
                    let times = since.entry(id.clone()).or_default();
                    times.entry(name).or_insert(time);
                }
            }
        }
        if since != kept || (first && !sources.is_empty()) || self.state_problem.is_some() {
            self.write_state(&since);
        }
        self.since = Some(since);
        self.sources = sources;
        self.listed = self.list();
    }

    fn read_state(&mut self, first: bool) -> Since {
        if first {
            return Since::new();
        }
        let file = read_regular(&self.state, MAX_CONFIG_BYTES)
            .map_err(|error| error.to_string())
            .and_then(|(_, text)| {
                serde_json::from_str::<StateFile>(&text).map_err(|error| error.to_string())
            });
        let why = match file {
            Ok(file) if file.format == FORMAT && file.version == VERSION => return file.sources,
            Ok(_) => "another format".to_string(),
            Err(error) => error,
        };
        eprintln!(
            "hsm-linux-probe-logs: cannot read {}: {why}; containers are read from now on",
            self.state.display()
        );
        Since::new()
    }

    fn write_state(&mut self, since: &Since) {
        let file = StateFile {
            format: FORMAT.into(),
            version: VERSION,
            sources: since.clone(),
        };
        let mut text = serde_json::to_string_pretty(&file).unwrap_or_default();
        text.push('\n');
        let written = crate::status::write_atomic(&self.state, &text);
        self.state_problem = written.err().map(|error| {
            format!(
                "cannot write {}: {error}; a restart of the helper forgets since when containers \
                 are read",
                self.state.display()
            )
        });
    }

    /// What each source reads; one whose version in effect differs, for both.
    fn list(&self) -> Vec<(String, Vec<FoundContainer>)> {
        let plain = |docker: &DockerLogsSourceSpec| DockerLogsSourceSpec {
            found: Vec::new(),
            left_out: Vec::new(),
            ..docker.clone()
        };
        let kept = self.kept.iter().map(|(id, docker)| (id, docker));
        let other = kept.filter(|(id, kept)| {
            let sent = self.sources.get(*id);
            sent.is_none_or(|sent| plain(sent) != plain(kept))
        });
        self.sources
            .iter()
            .chain(other)
            .map(|(id, docker)| (id.clone(), self.found(id, docker)))
            .collect()
    }

    /// Whether a source would read other containers than at the last pass.
    pub fn changed(&mut self) -> bool {
        if self.sources.is_empty() && self.kept.is_empty() {
            return false;
        }
        self.look();
        self.list() != self.listed
    }

    /// The containers Docker compresses the rotated logs of, for `crate::unpack`, with the sources
    /// Vector has (`in_effect`): one it was refused reads nothing. `None` while not every source is
    /// known, so that no copy goes for that.
    pub fn compressed(&self, in_effect: &BTreeSet<String>) -> Option<Vec<Wanted>> {
        let mut wanted: BTreeMap<&str, Wanted> = BTreeMap::new();
        for (source, found) in &self.listed {
            for container in found.iter().filter(|container| container.compressed) {
                let folder = container_files(source, &container.id);
                if !in_effect.contains(&folder) {
                    continue;
                }
                let entry = wanted.entry(&container.id).or_insert_with(|| Wanted {
                    id: container.id.clone(),
                    name: container.name.clone(),
                    sources: BTreeMap::new(),
                });
                entry.sources.insert(folder, container.since_ms);
            }
        }
        self.complete.then(|| wanted.into_values().collect())
    }

    /// Whether Docker rotated or compressed a log of `wanted` since the last call.
    pub fn rotated(&mut self, wanted: &[Wanted]) -> bool {
        let changed = |one: &Wanted| {
            let m = std::fs::metadata(self.folder.join(&one.id)).ok()?;
            Some((one.id.clone(), (m.mtime(), m.mtime_nsec())))
        };
        let folders = wanted.iter().filter_map(changed).collect();
        let before = std::mem::replace(&mut self.folders, folders);
        before != self.folders
    }

    /// What the unpacker could not do (`problems`, by container), on the sources that read it.
    pub fn not_unpacked(&self, problems: &[(String, String)]) -> Vec<NotRead> {
        let mut out = Vec::new();
        for (id, text) in problems {
            let mut said = BTreeSet::new();
            for (source, found) in &self.listed {
                let container = found.iter().find(|container| container.id == *id);
                if let Some(container) = container.filter(|_| said.insert(source)) {
                    out.push(NotRead {
                        source: source.clone(),
                        container: Some(format!("{} ({})", container.name, short_id(id))),
                        detail: text.clone(),
                    });
                }
            }
        }
        out
    }

    /// `configuration` with the containers each `docker_logs` source reads as its `found`,
    /// whatever was there.
    pub fn fill(&self, configuration: &HostConfiguration) -> HostConfiguration {
        let mut configuration = configuration.clone();
        for file in &mut configuration.files {
            self.fill_spec(&mut file.spec);
        }
        configuration
    }

    fn fill_spec(&self, spec: &mut Value) {
        let sources = spec.get_mut("sources").and_then(Value::as_object_mut);
        for (id, source) in sources.into_iter().flatten() {
            let found = container_source(source).map(|docker| self.found(id, &docker));
            if let Some(table) = source.as_object_mut() {
                table.remove("found");
                if let Some(found) = found.filter(|found| !found.is_empty()) {
                    table.insert("found".into(), json!(found));
                }
            }
        }
    }

    /// Docker's folder (device, inode) when Vector's view shows another one: Docker was installed,
    /// or its folder made again, since Vector started.
    pub fn not_in_view(&self) -> Option<(u64, u64)> {
        let view = self.view.as_ref()?;
        if self.sources.is_empty() || self.folder_problem.is_some() {
            return None;
        }
        let id = |path: &Path| std::fs::metadata(path).map(|m| (m.dev(), m.ino())).ok();
        let folder = id(&self.folder)?;
        (id(view) != Some(folder)).then_some(folder)
    }

    /// The containers the sources of `configuration` name and do not read, and why; of a source
    /// `policy` refuses nothing is said. `running`: Vector runs, so it has a view.
    pub fn not_read(
        &self,
        configuration: &HostConfiguration,
        policy: &Policy,
        running: bool,
    ) -> Vec<NotRead> {
        let mut out = Vec::new();
        let unseen = self.not_in_view().filter(|_| running).map(|_| {
            format!(
                "Vector does not see {}: `journalctl -u hsm-vector-view` says why",
                self.folder.display()
            )
        });
        for (source, docker) in sources_of(configuration) {
            let mut named = docker.include_containers.iter();
            if named.any(|name| policy.check_container(name).is_err()) {
                continue;
            }
            let mut say = |container: Option<String>, detail: String| {
                out.push(NotRead {
                    source: source.clone(),
                    container,
                    detail,
                });
            };
            if let Some(why) = self.folder_problem.as_ref().or(unseen.as_ref()) {
                say(None, format!("its containers are not read: {why}"));
                continue;
            }
            for (id, (_, container)) in &self.seen {
                if read_by(&docker, container).is_empty() {
                    continue;
                }
                let label = format!("{} ({})", container.name, short_id(id));
                let why = if container.driver != "json-file" {
                    format!(
                        "its logging driver is '{}', and only json-file keeps the log where the \
                         agent reads it",
                        container.driver
                    )
                } else if self.closed_to_vector(id) {
                    "this version of Docker keeps the container's folder for root alone".into()
                } else {
                    continue;
                };
                let detail = format!("container {label} is not read: {why}");
                say(Some(label), detail);
            }
        }
        out
    }

    /// The narrow view gives Vector what root's group may read (`crate::view`); an old Docker
    /// makes a container's folder for root alone.
    fn closed_to_vector(&self, id: &str) -> bool {
        let stat = |path: &Path| std::fs::metadata(path).ok();
        let Some(view) = self.view.as_ref().and_then(|view| stat(view)) else {
            return false;
        };
        let narrow = stat(&self.folder).is_some_and(|folder| folder.gid() != view.gid());
        narrow && stat(&self.folder.join(id)).is_some_and(|m| m.mode() & 0o010 == 0)
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::fs;

    /// A Docker folder of the test's own.
    struct Host {
        dir: PathBuf,
        containers: Containers,
    }

    impl Host {
        fn new(name: &str) -> Host {
            let dir = std::env::temp_dir().join(format!("hsm-ctr-{name}-{}", std::process::id()));
            let _ = fs::remove_dir_all(&dir);
            fs::create_dir_all(dir.join("docker/containers")).unwrap();
            fs::create_dir_all(dir.join("state")).unwrap();
            let containers = Self::containers(&dir);
            Host { dir, containers }
        }

        fn containers(dir: &Path) -> Containers {
            let mut containers = Containers::new(&dir.join("state"));
            containers.folder = dir.join("docker/containers");
            containers.daemon_file = dir.join("daemon.json");
            containers.owners = vec![0, fs::metadata(dir).unwrap().uid()];
            containers
        }

        fn restart(&mut self) {
            self.containers = Self::containers(&self.dir);
        }

        fn add(&self, id: char, name: &str, log: Value) -> String {
            let id = id.to_string().repeat(64);
            let folder = self.dir.join("docker/containers").join(&id);
            fs::create_dir_all(&folder).unwrap();
            let config = json!({
                "Name": format!("/{name}"),
                "Created": format!("2026-12-01T10:00:0{}Z", &id[..1]),
                "Config": {"Image": "shop/api:1.2", "Labels": {"tier": "web"}, "Env": ["KEY=hidden"]}
            });
            let host = json!({ "LogConfig": log });
            fs::write(folder.join("hostconfig.json"), host.to_string()).unwrap();
            fs::write(folder.join("config.v2.json"), config.to_string()).unwrap();
            id
        }

        fn learn(&mut self, configuration: &HostConfiguration, now_ms: i64) {
            let configurations = [configuration.clone()];
            self.containers
                .learn(configurations.iter(), true, Before::default, now_ms);
        }

        /// The name and since when, of what the source reads.
        fn read(&self, configuration: &HostConfiguration) -> Vec<(String, i64)> {
            let filled = self.containers.fill(configuration);
            let found = &filled.files[0].spec["sources"]["src"]["found"];
            let found: Vec<FoundContainer> =
                serde_json::from_value(found.clone()).unwrap_or_default();
            found.into_iter().map(|f| (f.name, f.since_ms)).collect()
        }
    }

    impl Drop for Host {
        fn drop(&mut self) {
            let _ = fs::remove_dir_all(&self.dir);
        }
    }

    fn json_file() -> Value {
        json!({"Type": "json-file", "Config": {}})
    }

    fn source(source: Value) -> HostConfiguration {
        let mut configuration = HostConfiguration::default();
        let mut spec = json!({"sources": {"src": source}});
        spec["sources"]["src"]["type"] = json!("docker_logs");
        configuration.files.push(crate::host_config::ConfigFile {
            name: "source.json".into(),
            version: "v1".into(),
            spec,
        });
        configuration
    }

    /// A module's source: exact names, and prefixes as the server marks them.
    fn module(names: &[(&str, bool)]) -> HostConfiguration {
        let listed: Vec<Value> = names
            .iter()
            .map(|(name, prefix)| {
                let mut entry = json!({"name": name, "enteredAt": "2026-12-01T10:00:00.0000000Z"});
                if *prefix {
                    entry["prefix"] = json!(true);
                }
                entry
            })
            .collect();
        source(json!({
            "includeContainers": names.iter().map(|(name, _)| name).collect::<Vec<_>>(),
            "module": {"product": "0a1b2c3d-0000-4000-8000-000000000001", "containers": listed}
        }))
    }

    fn at(names: &[(&str, i64)]) -> Vec<(String, i64)> {
        names.iter().map(|(n, t)| (n.to_string(), *t)).collect()
    }

    #[test]
    fn a_module_reads_its_exact_names_and_its_prefixes_only() {
        let mut host = Host::new("match");
        for (id, name) in [
            ('1', "shop-api"),
            ('2', "shop-api-2"),
            ('3', "shop-job-7"),
            ('4', "db"),
        ] {
            host.add(id, name, json_file());
        }
        let sent = module(&[("shop-api", false), ("shop-job-", true)]);
        host.learn(&sent, 50);
        assert_eq!(
            host.read(&sent),
            at(&[("shop-api", 50), ("shop-job-7", 50)])
        );
        // The filters of an administrator's source.
        for (filter, value, reads) in [
            ("includeImages", "shop/api", true),
            ("includeImages", "shop/api:1.2", true),
            ("includeImages", "shop/api:1", false),
            ("includeLabels", "tier", true),
            ("includeLabels", "tier=web", true),
            ("includeLabels", "tier=db", false),
            ("excludeContainers", "shop-", false),
        ] {
            let sent = source(json!({"includeContainers": ["shop-api"], filter: [value]}));
            host.learn(&sent, 50);
            let count = host.read(&sent).len();
            assert_eq!(count, if reads { 2 } else { 0 }, "{filter} {value}");
        }
    }

    /// What the helper keeps of a container holds nothing of its environment.
    #[test]
    fn rotation_is_read_from_the_container_and_its_environment_is_not_kept() {
        let mut host = Host::new("rotation");
        let log = |config: Value| json!({"Type": "json-file", "Config": config});
        host.add(
            '1',
            "a",
            log(json!({"max-size": "10m", "max-file": "5", "compress": "true"})),
        );
        host.add('2', "b", log(json!({"max-size": "10m"})));
        host.add('3', "c", log(json!({"max-file": "5"})));
        host.add(
            '4',
            "d",
            log(json!({"max-size": "-1", "max-file": "4000000000"})),
        );
        host.add(
            '5',
            "e",
            log(json!({"max-size": "1k", "max-file": "4000000000"})),
        );
        let sent = source(json!({"includeContainers": ["a", "b", "c", "d", "e"]}));
        host.learn(&sent, 1);
        let filled = host.containers.fill(&sent);
        let text = serde_json::to_string(&filled.files[0].spec).unwrap();
        assert!(!text.contains("hidden"), "{text}");
        let found: Vec<FoundContainer> =
            serde_json::from_value(filled.files[0].spec["sources"]["src"]["found"].clone())
                .unwrap();
        let rotated: Vec<(u32, bool)> = found.iter().map(|f| (f.rotated, f.compressed)).collect();
        assert_eq!(
            rotated,
            [(4, true), (0, false), (0, false), (0, false), (999, false)]
        );
    }

    /// The time a name came into the source stays with the name: over a restart of the helper, for
    /// the container made again, and for one that was made while the helper did not run.
    #[test]
    fn since_when_a_name_is_read_outlives_its_container_and_the_helper() {
        let mut host = Host::new("since");
        let old = host.add('1', "shop-api", json_file());
        let sent = module(&[("shop-api", false)]);
        host.learn(&sent, 100);
        assert!(!host.containers.changed());

        fs::remove_dir_all(host.dir.join("docker/containers").join(old)).unwrap();
        host.restart();
        host.add('2', "shop-api", json_file());
        host.learn(&sent, 900);
        assert_eq!(host.read(&sent), at(&[("shop-api", 100)]));

        // A name that is added begins now; a prefix over a known name does not take it back.
        let wider = module(&[("shop-api", false), ("shop-", true)]);
        host.add('3', "shop-web", json_file());
        host.learn(&wider, 1000);
        assert_eq!(
            host.read(&wider),
            at(&[("shop-api", 100), ("shop-web", 1000)])
        );
        // A name a prefix took before goes on from there.
        let named = module(&[("shop-web", false)]);
        host.learn(&named, 2000);
        assert_eq!(host.read(&named), at(&[("shop-web", 1000)]));
        // Taken out and put in again: from then on.
        host.learn(&source(json!({"includeContainers": ["x"]})), 3000);
        host.learn(&named, 4000);
        assert_eq!(host.read(&named), at(&[("shop-web", 4000)]));
        assert_eq!(host.containers.problem(), None);
    }

    /// The first run after an agent that read through the Docker socket goes on where its Vector
    /// was stopped, for the names that one read; later runs do not ask.
    #[test]
    fn the_first_run_goes_on_where_the_agent_before_stopped() {
        let mut host = Host::new("before");
        fs::write(host.dir.join("state").join(OLD_STATE_FILE), "{}").unwrap();
        host.restart();
        assert!(!host.dir.join("state").join(OLD_STATE_FILE).exists());
        host.add('1', "shop-api", json_file());
        host.add('2', "shop-web", json_file());
        let sent = module(&[("shop-api", false), ("shop-web", false)]);
        let before = || Before {
            names: BTreeMap::from([("src".into(), vec!["shop-api".into()])]),
            stopped_ms: Some(70),
        };
        let configurations = [sent.clone()];
        host.containers
            .learn(configurations.iter(), true, before, 100);
        assert_eq!(host.read(&sent), at(&[("shop-api", 70), ("shop-web", 100)]));
        host.restart();
        host.containers
            .learn(configurations.iter(), true, || panic!("asked again"), 200);
        assert_eq!(host.read(&sent), at(&[("shop-api", 70), ("shop-web", 100)]));
    }

    /// Docker makes the folder before its files are whole: the container is found at the next look.
    #[test]
    fn a_container_docker_is_still_writing_is_found_at_the_next_look() {
        let mut host = Host::new("writing");
        let sent = module(&[("shop-api", false)]);
        host.learn(&sent, 1);
        let folder = host.dir.join("docker/containers").join("1".repeat(64));
        fs::create_dir_all(&folder).unwrap();
        assert!(!host.containers.changed());
        fs::write(folder.join("config.v2.json"), r#"{"Name": "/shop-"#).unwrap();
        assert!(!host.containers.changed());
        host.add('1', "shop-api", json_file());
        assert!(host.containers.changed());
        host.learn(&sent, 2);
        assert!(!host.containers.changed());
        // Compose renames the new container once the old one is gone.
        host.add('2', "tmp_shop-api", json_file());
        assert!(!host.containers.changed());
        fs::remove_dir_all(&folder).unwrap();
        host.add('2', "shop-api", json_file());
        assert!(host.containers.changed());
    }

    #[test]
    fn what_is_not_read_says_why() {
        let mut host = Host::new("why");
        host.add('1', "shop-api", json!({"Type": "journald", "Config": {}}));
        host.add('2', "shop-web", json_file());
        let sent = module(&[("shop-api", false), ("shop-web", false), ("gone", false)]);
        let why = |host: &mut Host| -> Vec<String> {
            host.learn(&sent, 1);
            let not_read = {
                let policy = r#"{"containers": ["shop-", "gone"]}"#;
                let policy = Policy::parse(policy).unwrap();
                let nothing = host.containers.not_read(&sent, &Policy::default(), true);
                assert!(nothing.is_empty(), "{nothing:?}");
                host.containers.not_read(&sent, &policy, true)
            };
            not_read.iter().map(NotRead::line).collect()
        };
        assert_eq!(
            why(&mut host),
            [
                "src: container shop-api (111111111111) is not read: its logging driver is \
              'journald', and only json-file keeps the log where the agent reads it"
            ]
        );
        assert_eq!(host.read(&sent), at(&[("shop-web", 1)]));

        // Another view than the folder: Vector would read nothing.
        host.containers.view = Some(host.dir.join("state"));
        assert!(why(&mut host)[0].contains("Vector does not see"));
        assert!(host.containers.not_in_view().is_some());
        host.containers.view = Some(host.containers.folder.clone());
        assert_eq!(why(&mut host).len(), 1);
        assert!(host.containers.not_in_view().is_none());

        for (daemon, part) in [
            (
                r#"{"data-root": "/data/docker"}"#,
                "in /data/docker (data-root in",
            ),
            (
                r#"{"graph": "/data/docker"}"#,
                "in /data/docker (data-root in",
            ),
            (r#"{"userns-remap": "default"}"#, "for userns-remap"),
        ] {
            fs::write(host.dir.join("daemon.json"), daemon).unwrap();
            let said = why(&mut host);
            assert_eq!(said.len(), 1, "{said:?}");
            assert!(said[0].contains(part), "{said:?}");
            assert!(host.read(&sent).is_empty());
        }
        let root = json!({"data-root": host.dir.join("docker")}).to_string();
        fs::write(host.dir.join("daemon.json"), root).unwrap();
        assert_eq!(why(&mut host).len(), 1);
        fs::remove_dir_all(host.dir.join("docker")).unwrap();
        assert!(why(&mut host)[0].contains("does not exist"));
    }

    /// `found` is the host's: what a server sends there goes.
    #[test]
    fn what_the_server_sends_as_found_is_dropped() {
        let mut host = Host::new("sent");
        let mut sent = module(&[("shop-api", false)]);
        sent.files[0].spec["sources"]["src"]["found"] = json!([{
            "id": "f".repeat(64), "name": "secrets", "created": "", "image": "", "labels": {},
            "rotated": 0, "compressed": false, "sinceMs": 0
        }]);
        host.learn(&sent, 1);
        let filled = host.containers.fill(&sent);
        assert!(filled.files[0].spec["sources"]["src"]
            .get("found")
            .is_none());
    }

    /// A container that is read stays a while after Docker deleted it, and as long as Vector has a
    /// file of it open; one nobody reads goes at once.
    #[test]
    fn a_deleted_container_stays_until_vector_read_it() {
        let mut host = Host::new("gone");
        let id = host.add('1', "shop-api", json!({"Type": "json-file"}));
        let other = host.add('2', "web", json!({"Type": "json-file"}));
        let sent = source(json!({"includeContainers": ["shop-"]}));
        host.learn(&sent, 5);
        let folder = host.containers.folder.clone();
        let fd = host.dir.join("proc/7/fd");
        fs::create_dir_all(&fd).unwrap();
        let inside = folder.strip_prefix("/").unwrap();
        host.containers.view = Some(host.dir.join("proc/7/root").join(inside));
        host.containers.linger = Duration::from_millis(200);
        fs::remove_dir_all(folder.join(other)).unwrap();
        assert!(!host.containers.changed());
        fs::remove_dir_all(folder.join(&id)).unwrap();
        assert!(!host.containers.changed());
        let open = fd.join("9");
        let deleted = format!("/{id}/{id}-json.log (deleted)");
        std::os::unix::fs::symlink(deleted, &open).unwrap();
        std::thread::sleep(host.containers.linger);
        assert!(!host.containers.changed());
        host.learn(&sent, 6);
        assert_eq!(host.read(&sent), at(&[("shop-api", 5)]));
        fs::remove_file(open).unwrap();
        assert!(host.containers.changed());
        host.learn(&sent, 7);
        assert!(!host.containers.changed());
        assert_eq!(host.read(&sent), at(&[]));
    }

    /// While the new version of a source is refused, the one in effect reads the containers of now,
    /// each name since it was read first.
    #[test]
    fn a_source_kept_in_effect_goes_on_with_a_container_made_again() {
        let mut host = Host::new("kept");
        let first = host.add('1', "shop-api", json_file());
        let old = module(&[("shop-api", false)]);
        host.learn(&old, 5);
        let spec = host.containers.fill(&old).files[0].spec.clone();
        let in_effect = BTreeMap::from([("f.json".to_string(), spec)]);
        let new = module(&[("shop-web", false)]);
        host.containers.keep(&in_effect);
        host.learn(&new, 6);
        assert!(host.containers.refreshed(&in_effect).is_empty());
        host.containers.linger = Duration::ZERO;
        fs::remove_dir_all(host.containers.folder.join(first)).unwrap();
        let second = host.add('2', "shop-api", json_file());
        assert!(host.containers.changed());
        host.learn(&new, 7);
        let now = &host.containers.refreshed(&in_effect)["f.json"];
        let found = container_source(&now["sources"]["src"]).unwrap().found;
        assert_eq!(found.len(), 1);
        assert_eq!((&found[0].id, found[0].since_ms), (&second, 5));
    }

    /// Only what Docker compresses is unpacked, for every source that reads it; nothing is asked
    /// for while a handover is missing, or the copies there are would go.
    #[test]
    fn what_docker_compresses_is_unpacked_for_each_source() {
        let mut host = Host::new("compressed");
        let log = |compress: &str| {
            json!({"Type": "json-file", "Config": {
            "max-size": "1m", "max-file": "3", "compress": compress}})
        };
        let id = host.add('1', "shop-api", log("true"));
        host.add('2', "shop-web", log("false"));
        let mut sent = source(json!({"includeContainers": ["shop-"]}));
        let sources = &mut sent.files[0].spec["sources"];
        sources["other"] = sources["src"].clone();
        let configurations = [sent.clone()];
        host.containers
            .learn(configurations.iter(), false, Before::default, 5);
        let both = ["other", "src"].map(|source| container_files(source, &id));
        let in_effect = BTreeSet::from(both.clone());
        assert!(host.containers.compressed(&in_effect).is_none());
        host.learn(&sent, 5);
        let wanted = host.containers.compressed(&in_effect).unwrap();
        assert_eq!(wanted.len(), 1);
        assert_eq!(wanted[0].id, id);
        assert_eq!(wanted[0].sources, BTreeMap::from(both.map(|s| (s, 5))));
        // A source the host's policy refuses is not in effect: nothing is unpacked for it.
        let none = host.containers.compressed(&BTreeSet::new());
        assert!(none.unwrap().is_empty());
        assert!(host.containers.rotated(&wanted));
        assert!(!host.containers.rotated(&wanted));
        let not_read = host.containers.not_unpacked(&[(id, "it waits".into())]);
        assert_eq!(not_read.len(), 2);
        assert_eq!(not_read[1].line(), "src: it waits");
    }

    #[test]
    fn times_that_cannot_be_read_begin_now_and_are_written_again() {
        let mut host = Host::new("broken");
        host.add('1', "shop-api", json_file());
        fs::write(host.dir.join("state").join(STATE_FILE), "{").unwrap();
        let sent = module(&[("shop-api", false)]);
        host.learn(&sent, 7);
        assert_eq!(host.read(&sent), at(&[("shop-api", 7)]));
        host.restart();
        host.learn(&sent, 8);
        assert_eq!(host.read(&sent), at(&[("shop-api", 7)]));
    }
}
