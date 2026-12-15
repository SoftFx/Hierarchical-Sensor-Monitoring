//! One container read once on a host (#2118): which `docker_logs` source reads a container that
//! several sources name, on a host whose agent ships several products ("one agent, many
//! products") and inside one product whose modules read containers.
//!
//! The server composes each product's configuration alone, so on a host whose agent ships an
//! application product beside its own host product, a container both name is read twice: once
//! per product, every line stored twice. The helper sees every product's sources together
//! ([`crate::additional::merge`]) and decides here, per host, in two steps.
//!
//! **First between products** ([`resolve_with`]). Each product is taken whole: what one of its
//! sources leaves out for a module of the same product (`leaveOut`, below) is the product's own
//! division, not a container the product does not read, so it plays no part here (#2118 review of
//! 2026-12-15, finding 3: an exclusion of that division made a source "cut into" a prefix another
//! product shares, and both products read it).
//!
//! 1. **A convention yields to an explicit source.** A product's containers convention (its source
//!    `src-containers`, `<tag>-src-containers` for an additional product) leaves out the
//!    containers an explicit containers source of another product names: they are read once,
//!    under that product. Nothing is reported: that is what the convention is for. Two
//!    conventions both read.
//! 2. **Of two module sources, the product that listed the container first reads** (owner,
//!    2026-12-15). A module source (one that carries `module`: the server's source of a product's
//!    module, Linux agent 0.18.18) names each container with the time the product listed it
//!    (`enteredAt`; a type's default container: since when the product uses it); the earlier time
//!    reads, and of two equal times the lower product id. The agent's own product has no
//!    priority. The other leaves the container out with "read by product App, which listed it
//!    first: …".
//! 3. **A module source reads before a source that is not one.** Of a module source and another
//!    explicit source (an administrator's containers source) of different products, the module
//!    source reads ("read by product App, whose module lists it: …"): within one product a module
//!    takes its containers from the product's other sources too (the server's
//!    `LeaveModuleContainersOut`).
//! 4. **Of two other explicit sources, the first product reads**, as before 0.18.18: the agent's
//!    own product first, then the additional products by their tag (the first 8 hex digits of the
//!    product's id); the other reports "read by product App: …" (the own product is "the agent's
//!    own product": the helper is not told its name).
//!
//! A source that leaves containers out reports it through its state ([`crate::status::NotRead`]):
//! the server shows it as the module's or source's problem.
//!
//! **Then within each product.** A source of a product may leave out what a module source of the
//! same product reads (`leaveOut`: a container belongs to one module, the server's rule). It does
//! so only while that module source is applied here (`applicable`): one the host's policy refuses
//! reads nothing, so the other source keeps reading its containers (finding 2 of the review).
//!
//! **Names.** A module source names a container exactly (`prefix: false`: that container only) or
//! by a prefix; every other source's `includeContainers` are prefixes, as Vector matches them. The
//! containers two names both name: of two prefixes the longer one, of a prefix and an exact name
//! the exact name when it starts with the prefix, of two exact names the name when they are equal.
//! A prefix is left out through `excludeContainers` (Vector's prefix match); an exact name
//! through `excludeContainerNames`, which the source's stamp drops, so a convention reading
//! `shop-` that yields the exact `shop-api` still reads `shop-api-admin` (finding 1 of the review).
//!
//! **No container goes unread.** A source that yields never loses a container nobody else reads:
//!
//! * a source narrowed by images or labels (`includeImages`, `includeLabels`) reads some of its
//!   containers only, so it never takes a container from another source;
//! * a source that leaves some of those containers out (an `excludeContainers` of its own longer
//!   than the prefix both name, as `app-worker-x` of `app-` against `app-worker-`) reads part of
//!   them only, so it yields them all instead: it adds the prefix both name to its own
//!   `excludeContainers` and reports it, and the other source reads all of them, the ones it left
//!   out too. This holds against a convention as well. When the other source does not read them
//!   whole either (narrowed, or an exclude of its own that cuts into them), neither yields: they
//!   are read by both, as before;
//! * a source not applied here takes nothing and is taken from by nobody (`applicable`).
//!
//! Folders (two products naming one folder) are not decided here.

use std::collections::{BTreeMap, BTreeSet};

use serde::Deserialize;
use serde_json::Value;

use crate::additional::tag_of_name;
use crate::host_config::HostConfiguration;
use crate::status::NotRead;

/// A module source's `module` (the helper's `schema::ModuleContainers`, which checks it; read here
/// without the helper's schema, which the probe does not build).
#[derive(Clone, Debug, Deserialize)]
#[serde(rename_all = "camelCase")]
struct ModuleContainers {
    product: String,
    containers: Vec<ListedContainer>,
}

#[derive(Clone, Debug, Deserialize)]
#[serde(rename_all = "camelCase")]
struct ListedContainer {
    name: String,
    #[serde(default)]
    prefix: bool,
    entered_at: String,
}

/// An entry of a source's `leaveOut` (`schema::LeaveOut`).
#[derive(Clone, Debug, Deserialize)]
#[serde(rename_all = "camelCase")]
struct LeaveOut {
    source: String,
    containers: Vec<NamedContainer>,
}

#[derive(Clone, Debug, Deserialize)]
#[serde(rename_all = "camelCase")]
struct NamedContainer {
    name: String,
    #[serde(default)]
    prefix: bool,
}

/// The key of a containers convention: `src-containers` (the server keys the convention's source
/// `containers`, ahead of any other source).
pub const CONVENTION_SOURCE: &str = "src-containers";
/// What the agent's own product is called in a report: the helper is not told its name.
pub const OWN_PRODUCT: &str = "the agent's own product";

/// A container name as a source names it.
#[derive(Clone, Debug, PartialEq, Eq, PartialOrd, Ord)]
struct Name {
    text: String,
    /// That container only; otherwise every container whose name starts with `text`.
    exact: bool,
}

impl Name {
    fn prefix(text: &str) -> Name {
        Name {
            text: text.to_string(),
            exact: false,
        }
    }

    /// As a report names it.
    fn shown(&self) -> String {
        if self.exact {
            format!("container '{}' is", self.text)
        } else {
            format!("containers '{}*' are", self.text)
        }
    }
}

/// The containers both names name, as one name; `None`: none.
fn common(a: &Name, b: &Name) -> Option<Name> {
    match (a.exact, b.exact) {
        (false, false) if a.text.starts_with(&b.text) => Some(a.clone()),
        (false, false) if b.text.starts_with(&a.text) => Some(b.clone()),
        (true, false) if a.text.starts_with(&b.text) => Some(a.clone()),
        (false, true) if b.text.starts_with(&a.text) => Some(b.clone()),
        (true, true) if a.text == b.text => Some(a.clone()),
        _ => None,
    }
}

/// A source's own excludes (prefixes) read part of `both` only: an exclude longer than it begins
/// with it. An exact name is one container: never part of it.
fn cuts_into(excludes: &[String], both: &Name) -> bool {
    !both.exact
        && excludes
            .iter()
            .any(|x| x.len() > both.text.len() && x.starts_with(&both.text))
}

/// A source's own excludes leave all of `both` out.
fn covers(excludes: &[String], both: &Name) -> bool {
    excludes.iter().any(|x| both.text.starts_with(x.as_str()))
}

/// A `docker_logs` source as the decision sees it.
#[derive(Debug)]
struct Docker {
    /// Its component id.
    id: String,
    /// The product's tag; `None`: the own product.
    tag: Option<String>,
    convention: bool,
    /// What it reads: a module source's names as listed, any other's `includeContainers` as
    /// prefixes.
    include: Vec<Name>,
    /// A module source: what the product lists for the module.
    module: Option<ModuleContainers>,
    /// Its own `excludeContainers`.
    exclude: Vec<String>,
    /// Narrowed by images or labels: it reads some of its containers only.
    narrowed: bool,
    leave_out: Vec<LeaveOut>,
}

/// How strongly a part of a source keeps a container: the least first.
#[derive(Clone, Debug, PartialEq, Eq, PartialOrd, Ord)]
enum Strength {
    /// A module source's name: the earliest listed first, then the lower product id.
    Module {
        entered: String,
        product: String,
        rank: (bool, String),
    },
    /// Another explicit source: the own product first, then the additional ones by tag.
    Explicit { rank: (bool, String) },
    /// A convention: it takes from nobody.
    Convention,
}

/// The order of the products: the own product first, then the additional products by tag.
fn rank(tag: Option<&str>) -> (bool, String) {
    (tag.is_some(), tag.unwrap_or("").to_string())
}

/// A part of a source that keeps containers with one strength: a module source's name each, any
/// other source whole.
#[derive(Debug)]
struct Unit {
    source: usize,
    names: Vec<Name>,
    strength: Strength,
}

fn strings(table: &serde_json::Map<String, Value>, field: &str) -> Vec<String> {
    table
        .get(field)
        .and_then(Value::as_array)
        .map(|list| {
            list.iter()
                .filter_map(Value::as_str)
                .map(str::to_string)
                .collect()
        })
        .unwrap_or_default()
}

/// The `docker_logs` sources of `configuration` that `applicable` takes, sorted by product.
fn dockers(configuration: &HostConfiguration, applicable: &dyn Fn(&str) -> bool) -> Vec<Docker> {
    let mut found = Vec::new();
    for file in &configuration.files {
        let Some(sources) = file.spec.get("sources").and_then(Value::as_object) else {
            continue;
        };
        for (id, source) in sources {
            let Some(table) = source.as_object() else {
                continue;
            };
            if table.get("type").and_then(Value::as_str) != Some("docker_logs") || !applicable(id) {
                continue;
            }
            let tag = tag_of_name(id).map(str::to_string);
            let key = match &tag {
                Some(tag) => &id[tag.len() + 1..],
                None => id.as_str(),
            };
            let module = table
                .get("module")
                .and_then(|value| serde_json::from_value::<ModuleContainers>(value.clone()).ok())
                .filter(|module| !module.containers.is_empty());
            let include = match &module {
                Some(module) => module
                    .containers
                    .iter()
                    .map(|listed| Name {
                        text: listed.name.clone(),
                        exact: !listed.prefix,
                    })
                    .collect(),
                None => strings(table, "includeContainers")
                    .iter()
                    .map(|text| Name::prefix(text))
                    .collect(),
            };
            let leave_out = table
                .get("leaveOut")
                .and_then(|value| serde_json::from_value::<Vec<LeaveOut>>(value.clone()).ok())
                .unwrap_or_default();
            found.push(Docker {
                id: id.clone(),
                convention: key == CONVENTION_SOURCE && module.is_none(),
                tag,
                include,
                module,
                exclude: strings(table, "excludeContainers"),
                narrowed: !strings(table, "includeImages").is_empty()
                    || !strings(table, "includeLabels").is_empty(),
                leave_out,
            });
        }
    }
    found.sort_by(|a, b| {
        rank(a.tag.as_deref())
            .cmp(&rank(b.tag.as_deref()))
            .then_with(|| a.id.cmp(&b.id))
    });
    found
}

/// Every source split into the parts that keep containers, the strongest first; the conventions
/// last.
fn units(sources: &[Docker]) -> Vec<Unit> {
    let mut units = Vec::new();
    for (index, source) in sources.iter().enumerate() {
        let rank = rank(source.tag.as_deref());
        match &source.module {
            Some(module) => {
                for listed in &module.containers {
                    units.push(Unit {
                        source: index,
                        names: vec![Name {
                            text: listed.name.clone(),
                            exact: !listed.prefix,
                        }],
                        strength: Strength::Module {
                            entered: listed.entered_at.clone(),
                            product: module.product.clone(),
                            rank: rank.clone(),
                        },
                    });
                }
            }
            None => units.push(Unit {
                source: index,
                names: source.include.clone(),
                strength: if source.convention {
                    Strength::Convention
                } else {
                    Strength::Explicit { rank }
                },
            }),
        }
    }
    units.sort_by(|a, b| {
        a.strength
            .cmp(&b.strength)
            .then_with(|| sources[a.source].id.cmp(&sources[b.source].id))
            .then_with(|| a.names.cmp(&b.names))
    });
    units
}

/// What one source leaves out because of the decision: prefixes and exact names.
#[derive(Default)]
struct Added {
    prefixes: Vec<String>,
    exact: Vec<String>,
}

impl Added {
    /// Leave `name` out, unless `own` (the source's own excludes) or what is added already does.
    fn add(&mut self, own: &[String], name: &Name) {
        let covered = own
            .iter()
            .chain(&self.prefixes)
            .any(|x| name.text.starts_with(x.as_str()))
            || (name.exact && self.exact.contains(&name.text));
        if covered {
            return;
        }
        if name.exact {
            self.exact.push(name.text.clone());
        } else {
            // A shorter prefix leaves out what a longer one added before did.
            self.prefixes.retain(|x| !x.starts_with(&name.text));
            self.exact.retain(|x| !x.starts_with(&name.text));
            self.prefixes.push(name.text.clone());
        }
    }
}

/// [`resolve_with`] with every source applied.
pub fn resolve(
    configuration: &HostConfiguration,
    names: &BTreeMap<String, String>,
) -> (HostConfiguration, Vec<NotRead>) {
    resolve_with(configuration, names, &|_| true)
}

/// The configuration with each container read once, and what the sources that leave containers
/// out for another product report. `names`: each additional product's name by tag, for the
/// reports. `applicable`: whether a source (its component id) is applied on this host; one that
/// is not (its file is refused by the host's policy, say) reads nothing, so it takes nothing, and
/// what another source of its product leaves out for it is read by that other source.
pub fn resolve_with(
    configuration: &HostConfiguration,
    names: &BTreeMap<String, String>,
    applicable: &dyn Fn(&str) -> bool,
) -> (HostConfiguration, Vec<NotRead>) {
    let sources = dockers(configuration, applicable);
    let mut added: BTreeMap<usize, Added> = BTreeMap::new();
    let mut not_read = Vec::new();
    let products = sources
        .iter()
        .map(|s| s.tag.clone())
        .collect::<BTreeSet<_>>();
    if products.len() >= 2 {
        between_products(&sources, names, &mut added, &mut not_read);
    }
    within_products(&sources, &mut added);
    if added.is_empty() {
        return (configuration.clone(), not_read);
    }
    let by_id: BTreeMap<&str, &Added> = added
        .iter()
        .map(|(index, added)| (sources[*index].id.as_str(), added))
        .collect();
    let mut configuration = configuration.clone();
    for file in &mut configuration.files {
        let Some(table) = file.spec.get_mut("sources").and_then(Value::as_object_mut) else {
            continue;
        };
        for (id, source) in table.iter_mut() {
            let (Some(added), Some(source)) = (by_id.get(id.as_str()), source.as_object_mut())
            else {
                continue;
            };
            for (field, names) in [
                ("excludeContainers", &added.prefixes),
                ("excludeContainerNames", &added.exact),
            ] {
                if names.is_empty() {
                    continue;
                }
                let list = source
                    .entry(field)
                    .or_insert_with(|| Value::Array(Vec::new()));
                if let Some(list) = list.as_array_mut() {
                    for name in names {
                        if !list.iter().any(|value| value.as_str() == Some(name)) {
                            list.push(Value::String(name.clone()));
                        }
                    }
                }
            }
        }
    }
    (configuration, not_read)
}

/// Why a source leaves containers out to another product's.
#[derive(Clone, Copy, PartialEq, Eq)]
enum Why {
    /// Two module sources: the other product listed it first.
    FirstListed,
    /// The other product's module source lists it; this one is not a module source.
    ModuleLists,
    /// Two other explicit sources: the other product comes first, or this source yields.
    Order,
}

/// Step one: what each source leaves out for another product's sources.
fn between_products(
    sources: &[Docker],
    names: &BTreeMap<String, String>,
    added: &mut BTreeMap<usize, Added>,
    not_read: &mut Vec<NotRead>,
) {
    let units = units(sources);
    let mut reported: BTreeSet<(usize, Name)> = BTreeSet::new();
    let reader = |source: usize| match &sources[source].tag {
        Some(tag) => format!(
            "product {}",
            names.get(tag).map_or(tag.as_str(), String::as_str)
        ),
        None => OWN_PRODUCT.to_string(),
    };
    let mut report = |source: usize, reader: String, why: Why, name: &Name| {
        if !reported.insert((source, name.clone())) {
            return;
        }
        let because = match why {
            Why::FirstListed => ", which listed it first",
            Why::ModuleLists => ", whose module lists it",
            Why::Order => "",
        };
        not_read.push(NotRead {
            source: sources[source].id.clone(),
            container: None,
            detail: format!(
                "read by {reader}{because}: {} read there, not by this source",
                name.shown()
            ),
        });
    };
    // The units take in their order, the strongest first, each from those after it (the
    // conventions are last): when one takes, every unit before it has taken already.
    for (position, claimer) in units.iter().enumerate() {
        let mine = &sources[claimer.source];
        if mine.convention || mine.narrowed {
            continue;
        }
        let own_excludes = &mine.exclude;
        let others: Vec<&Unit> = units[position + 1..]
            .iter()
            .filter(|other| sources[other.source].tag != mine.tag)
            .collect();
        // First what it yields: the containers it reads part of only (an exclude of its own cuts
        // into them) go whole to the other source, when that one reads them whole. What it yields
        // it leaves out, so it takes nothing under it below.
        let mut yielded: Vec<Name> = Vec::new();
        for other in &others {
            let theirs = &sources[other.source];
            for name in &claimer.names {
                for their in &other.names {
                    let Some(both) = common(name, their) else {
                        continue;
                    };
                    if !cuts_into(own_excludes, &both) || covers(own_excludes, &both) {
                        continue;
                    }
                    if theirs.narrowed
                        || cuts_into(&theirs.exclude, &both)
                        || covers(&theirs.exclude, &both)
                    {
                        continue;
                    }
                    report(claimer.source, reader(other.source), Why::Order, &both);
                    if !yielded.contains(&both) {
                        yielded.push(both);
                    }
                }
            }
        }
        for name in &yielded {
            added
                .entry(claimer.source)
                .or_default()
                .add(own_excludes, name);
        }
        let leaves_out: Vec<Name> = own_excludes
            .iter()
            .map(|x| Name::prefix(x))
            .chain(yielded.iter().cloned())
            .collect();
        for other in &others {
            let theirs = &sources[other.source];
            let mut taken: Vec<Name> = Vec::new();
            for name in &claimer.names {
                for their in &other.names {
                    let Some(both) = common(name, their) else {
                        continue;
                    };
                    if leaves_out.iter().any(|x| common(x, &both).is_some())
                        || covers(&theirs.exclude, &both)
                    {
                        continue;
                    }
                    if !taken.contains(&both) {
                        taken.push(both);
                    }
                }
            }
            let why = match (&claimer.strength, &other.strength) {
                (Strength::Module { .. }, Strength::Module { .. }) => Why::FirstListed,
                (Strength::Module { .. }, _) => Why::ModuleLists,
                _ => Why::Order,
            };
            for both in taken {
                if !theirs.convention {
                    report(other.source, reader(claimer.source), why, &both);
                }
                added
                    .entry(other.source)
                    .or_default()
                    .add(&theirs.exclude, &both);
            }
        }
    }
}

/// Step two: what each source leaves out for a module source of its own product, while that
/// module source is applied (it is among `sources`).
fn within_products(sources: &[Docker], added: &mut BTreeMap<usize, Added>) {
    for (index, source) in sources.iter().enumerate() {
        for leave in &source.leave_out {
            let applied = sources
                .iter()
                .any(|s| s.id == leave.source && s.tag == source.tag && s.module.is_some());
            if !applied {
                continue;
            }
            for container in &leave.containers {
                let name = Name {
                    text: container.name.clone(),
                    exact: !container.prefix,
                };
                added.entry(index).or_default().add(&source.exclude, &name);
            }
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::host_config::{ConfigFile, Secrets};
    use serde_json::json;

    const APP: &str = "p0a1b2c3d";
    const SHOP: &str = "p9f8e7d6c";
    const APP_ID: &str = "0a1b2c3d-0000-4000-8000-000000000001";
    const SHOP_ID: &str = "9f8e7d6c-0000-4000-8000-000000000002";
    const OWN_ID: &str = "11111111-0000-4000-8000-000000000003";
    const T1: &str = "2026-12-01T10:00:00.0000000Z";
    const T2: &str = "2026-12-02T10:00:00.0000000Z";

    fn docker(include: &[&str], exclude: &[&str]) -> Value {
        json!({ "type": "docker_logs", "includeContainers": include, "excludeContainers": exclude })
    }

    /// A module source of the product `product`: each name `(name, prefix, enteredAt)`.
    fn module(product: &str, listed: &[(&str, bool, &str)]) -> Value {
        json!({
            "type": "docker_logs",
            "includeContainers": listed.iter().map(|(name, _, _)| *name).collect::<Vec<_>>(),
            "module": {
                "product": product,
                "containers": listed
                    .iter()
                    .map(|(name, prefix, at)| json!({"name": name, "prefix": prefix, "enteredAt": at}))
                    .collect::<Vec<_>>(),
            },
        })
    }

    fn file(name: &str, sources: Value) -> ConfigFile {
        ConfigFile {
            name: name.to_string(),
            version: "1".to_string(),
            spec: json!({ "sources": sources }),
        }
    }

    fn configuration(files: Vec<ConfigFile>) -> HostConfiguration {
        HostConfiguration {
            version: "v".to_string(),
            files,
            secrets: Secrets::default(),
            known_sources: None,
        }
    }

    fn names() -> BTreeMap<String, String> {
        BTreeMap::from([
            (APP.to_string(), "App".to_string()),
            (SHOP.to_string(), "Shop".to_string()),
        ])
    }

    fn list(configuration: &HostConfiguration, id: &str, field: &str) -> Vec<String> {
        configuration
            .files
            .iter()
            .find_map(|f| f.spec["sources"].get(id))
            .and_then(|s| s.get(field))
            .and_then(Value::as_array)
            .map(|l| l.iter().map(|v| v.as_str().unwrap().to_string()).collect())
            .unwrap_or_default()
    }

    fn excludes(configuration: &HostConfiguration, id: &str) -> Vec<String> {
        list(configuration, id, "excludeContainers")
    }

    fn exact(configuration: &HostConfiguration, id: &str) -> Vec<String> {
        list(configuration, id, "excludeContainerNames")
    }

    fn lines(not_read: &[NotRead]) -> Vec<String> {
        not_read.iter().map(NotRead::line).collect()
    }

    fn tagged(tag: &str, id: &str) -> String {
        format!("{tag}-{id}")
    }

    /// The host product's convention lists several prefixes; the application product on the
    /// same host reads two of its containers by an explicit source of its type.
    fn host_and_app() -> HostConfiguration {
        configuration(vec![
            file(
                "source-containers",
                json!({ "src-containers": docker(&["web-", "db-", "app-", "cache-"], &["log-store-"]) }),
            ),
            file(
                &format!("{APP}-source-workers"),
                json!({ format!("{APP}-src-workers"): docker(&["app-worker-", "app-jobs-"], &[]) }),
            ),
        ])
    }

    #[test]
    fn a_convention_leaves_out_the_containers_another_products_explicit_source_reads() {
        let (resolved, not_read) = resolve(&host_and_app(), &names());

        assert_eq!(
            excludes(&resolved, "src-containers"),
            ["log-store-", "app-worker-", "app-jobs-"]
        );
        assert!(excludes(&resolved, &format!("{APP}-src-workers")).is_empty());
        // The convention yields by design: nothing to report.
        assert!(not_read.is_empty());
    }

    #[test]
    fn a_convention_of_an_additional_product_yields_to_the_own_products_explicit_source() {
        let configuration = configuration(vec![
            file(
                "source-shop",
                json!({ "src-shop": docker(&["shop-"], &[]) }),
            ),
            file(
                &format!("{APP}-source-containers"),
                json!({ format!("{APP}-src-containers"): docker(&["shop-api", "app-"], &[]) }),
            ),
        ]);
        let (resolved, not_read) = resolve(&configuration, &names());

        assert_eq!(
            excludes(&resolved, &format!("{APP}-src-containers")),
            ["shop-api"]
        );
        assert!(not_read.is_empty());
    }

    #[test]
    fn of_two_explicit_sources_the_own_product_reads_and_the_other_reports_it() {
        let configuration = configuration(vec![
            file("source-a", json!({ "src-a": docker(&["app-"], &[]) })),
            file(
                &format!("{APP}-source-b"),
                json!({ format!("{APP}-src-b"): docker(&["app-worker-", "other-"], &[]) }),
            ),
        ]);
        let (resolved, not_read) = resolve(&configuration, &names());

        assert_eq!(
            excludes(&resolved, &format!("{APP}-src-b")),
            ["app-worker-"]
        );
        assert!(excludes(&resolved, "src-a").is_empty());
        assert_eq!(
            not_read,
            [NotRead {
                source: format!("{APP}-src-b"),
                container: None,
                detail: format!(
                    "read by {OWN_PRODUCT}: containers 'app-worker-*' are read there, not by this source"
                ),
            }]
        );
    }

    #[test]
    fn of_two_additional_products_the_first_by_tag_reads() {
        // Listed in the other order: the order of the files does not matter.
        let configuration = configuration(vec![
            file(
                &format!("{SHOP}-source-b"),
                json!({ format!("{SHOP}-src-b"): docker(&["app-"], &[]) }),
            ),
            file(
                &format!("{APP}-source-a"),
                json!({ format!("{APP}-src-a"): docker(&["app-api"], &[]) }),
            ),
        ]);
        let (resolved, not_read) = resolve(&configuration, &names());

        assert!(excludes(&resolved, &format!("{APP}-src-a")).is_empty());
        assert_eq!(excludes(&resolved, &format!("{SHOP}-src-b")), ["app-api"]);
        assert_eq!(not_read.len(), 1);
        assert_eq!(not_read[0].source, format!("{SHOP}-src-b"));
        assert!(not_read[0].detail.starts_with("read by product App:"));
    }

    // An earlier source reads `app-` but `app-worker-x`; a later one reads `app-worker-`. Taking
    // the overlap would leave app-worker-x unread, skipping it would read app-worker-y twice: the
    // earlier one yields all of app-worker-*, and the later reads them, app-worker-x too.
    #[test]
    fn a_source_that_leaves_some_of_the_containers_out_yields_them_all_to_an_explicit_source() {
        let configuration = configuration(vec![
            file(
                "source-a",
                json!({ "src-a": docker(&["app-"], &["app-worker-x"]) }),
            ),
            file(
                &format!("{APP}-source-b"),
                json!({ format!("{APP}-src-b"): docker(&["app-worker-"], &[]) }),
            ),
        ]);
        let (resolved, not_read) = resolve(&configuration, &names());

        assert_eq!(
            excludes(&resolved, "src-a"),
            ["app-worker-x", "app-worker-"]
        );
        assert!(excludes(&resolved, &format!("{APP}-src-b")).is_empty());
        assert_eq!(
            lines(&not_read),
            ["src-a: read by product App: containers 'app-worker-*' are read there, not by this source"]
        );
    }

    #[test]
    fn a_source_that_leaves_some_of_the_containers_out_yields_them_all_to_a_convention() {
        let configuration = configuration(vec![
            file(
                "source-a",
                json!({ "src-a": docker(&["app-"], &["app-worker-x"]) }),
            ),
            file(
                &format!("{APP}-source-containers"),
                json!({ format!("{APP}-src-containers"): docker(&["app-worker-", "web-"], &[]) }),
            ),
        ]);
        let (resolved, not_read) = resolve(&configuration, &names());

        // The convention keeps app-worker-*, app-worker-x included; the explicit source reads the
        // rest of app-*.
        assert_eq!(
            excludes(&resolved, "src-a"),
            ["app-worker-x", "app-worker-"]
        );
        assert!(excludes(&resolved, &format!("{APP}-src-containers")).is_empty());
        assert_eq!(
            lines(&not_read),
            ["src-a: read by product App: containers 'app-worker-*' are read there, not by this source"]
        );
    }

    // A third product's source inside what the earlier one yields: the earlier one takes nothing
    // there, and the two later ones decide between them.
    #[test]
    fn what_a_source_yields_it_takes_nothing_under() {
        let configuration = configuration(vec![
            file(
                "source-a",
                json!({ "src-a": docker(&["app-"], &["app-worker-x"]) }),
            ),
            file(
                &format!("{APP}-source-b"),
                json!({ format!("{APP}-src-b"): docker(&["app-worker-"], &[]) }),
            ),
            file(
                &format!("{SHOP}-source-c"),
                json!({ format!("{SHOP}-src-c"): docker(&["app-worker-a"], &[]) }),
            ),
        ]);
        let (resolved, not_read) = resolve(&configuration, &names());

        assert_eq!(
            excludes(&resolved, "src-a"),
            ["app-worker-x", "app-worker-"]
        );
        assert!(excludes(&resolved, &format!("{APP}-src-b")).is_empty());
        assert_eq!(
            excludes(&resolved, &format!("{SHOP}-src-c")),
            ["app-worker-a"]
        );
        assert_eq!(
            lines(&not_read),
            [
                "src-a: read by product App: containers 'app-worker-*' are read there, not by this source".to_string(),
                format!("{SHOP}-src-c: read by product App: containers 'app-worker-a*' are read there, not by this source"),
            ]
        );
    }

    // Both cut into the overlap: whichever yielded would lose containers, so both read it, as before.
    #[test]
    fn when_neither_reads_the_containers_whole_neither_yields() {
        let configuration = configuration(vec![
            file(
                "source-a",
                json!({ "src-a": docker(&["app-"], &["app-worker-x"]) }),
            ),
            file(
                &format!("{APP}-source-b"),
                json!({ format!("{APP}-src-b"): docker(&["app-worker-"], &["app-worker-y"]) }),
            ),
            file(
                &format!("{SHOP}-source-c"),
                json!({ format!("{SHOP}-src-c"): { "type": "docker_logs", "includeContainers": ["app-worker-"], "includeLabels": ["team=a"] } }),
            ),
        ]);
        let (resolved, not_read) = resolve(&configuration, &names());

        assert_eq!(resolved, configuration);
        assert!(not_read.is_empty());
    }

    #[test]
    fn a_source_narrowed_by_images_or_labels_takes_none() {
        let configuration = configuration(vec![
            file(
                "source-a",
                json!({ "src-a": { "type": "docker_logs", "includeContainers": ["app-"], "includeImages": ["registry/app"] } }),
            ),
            file(
                &format!("{APP}-source-containers"),
                json!({ format!("{APP}-src-containers"): docker(&["app-"], &[]) }),
            ),
        ]);
        let (resolved, not_read) = resolve(&configuration, &names());

        assert_eq!(resolved, configuration);
        assert!(not_read.is_empty());
    }

    #[test]
    fn one_product_alone_and_prefixes_that_do_not_meet_change_nothing() {
        let alone = configuration(vec![
            file(
                "source-containers",
                json!({ "src-containers": docker(&["app-"], &[]) }),
            ),
            file(
                "source-a",
                json!({ "src-a": docker(&["app-worker-"], &[]) }),
            ),
        ]);
        assert_eq!(resolve(&alone, &names()), (alone.clone(), vec![]));

        let apart = configuration(vec![
            file(
                "source-containers",
                json!({ "src-containers": docker(&["web-"], &[]) }),
            ),
            file(
                &format!("{APP}-source-a"),
                json!({ format!("{APP}-src-a"): docker(&["app-"], &[]) }),
            ),
        ]);
        assert_eq!(resolve(&apart, &names()), (apart.clone(), vec![]));
    }

    #[test]
    fn several_products_each_prefix_is_reported_once_naming_the_first_that_reads_it() {
        let configuration = configuration(vec![
            file(
                "source-containers",
                json!({ "src-containers": docker(&["web-", "app-"], &[]) }),
            ),
            file("source-a", json!({ "src-a": docker(&["app-api"], &[]) })),
            file(
                &format!("{APP}-source-b"),
                json!({ format!("{APP}-src-b"): docker(&["app-"], &[]) }),
            ),
            file(
                &format!("{SHOP}-source-c"),
                json!({ format!("{SHOP}-src-c"): docker(&["app-api-v2", "app-shop-"], &[]) }),
            ),
        ]);
        let (once, reported) = resolve(&configuration, &names());

        // The own explicit source reads app-api*, App the rest of app-*, Shop none of its prefixes;
        // the own convention none of app-*.
        assert_eq!(excludes(&once, "src-containers"), ["app-"]);
        assert_eq!(excludes(&once, &format!("{APP}-src-b")), ["app-api"]);
        assert_eq!(
            excludes(&once, &format!("{SHOP}-src-c")),
            ["app-api-v2", "app-shop-"]
        );
        assert_eq!(
            lines(&reported),
            [
                format!("{APP}-src-b: read by {OWN_PRODUCT}: containers 'app-api*' are read there, not by this source"),
                format!("{SHOP}-src-c: read by {OWN_PRODUCT}: containers 'app-api-v2*' are read there, not by this source"),
                format!("{SHOP}-src-c: read by product App: containers 'app-shop-*' are read there, not by this source"),
            ]
        );
    }

    // ---- #2118, agent 0.18.18: module sources, exact names, first listed, leaveOut ----

    /// Owner, 2026-12-15: of two products' modules naming one container, the one that listed it
    /// first reads; the agent's own product has no priority.
    #[test]
    fn of_two_module_sources_the_product_that_listed_the_container_first_reads() {
        let configuration = configuration(vec![
            file(
                "source-container-api",
                json!({ "src-container-api": module(OWN_ID, &[("shop-api", false, T2)]) }),
            ),
            file(
                &format!("{APP}-source-container-api"),
                json!({ tagged(APP, "src-container-api"): module(APP_ID, &[("shop-api", false, T1)]) }),
            ),
        ]);
        let (resolved, not_read) = resolve(&configuration, &names());

        assert_eq!(exact(&resolved, "src-container-api"), ["shop-api"]);
        assert!(excludes(&resolved, "src-container-api").is_empty());
        assert!(exact(&resolved, &tagged(APP, "src-container-api")).is_empty());
        assert_eq!(
            lines(&not_read),
            ["src-container-api: read by product App, which listed it first: container 'shop-api' is read there, not by this source"]
        );
    }

    #[test]
    fn of_two_module_sources_listed_at_the_same_time_the_lower_product_id_reads() {
        // App has the lower id.
        let configuration = configuration(vec![
            file(
                &format!("{SHOP}-source-m"),
                json!({ tagged(SHOP, "src-m"): module(SHOP_ID, &[("shop-", true, T1)]) }),
            ),
            file(
                &format!("{APP}-source-m"),
                json!({ tagged(APP, "src-m"): module(APP_ID, &[("shop-", true, T1)]) }),
            ),
            file("source-x", json!({ "src-x": docker(&["web-"], &[]) })),
        ]);
        let (resolved, not_read) = resolve(&configuration, &names());

        assert_eq!(excludes(&resolved, &tagged(SHOP, "src-m")), ["shop-"]);
        assert!(excludes(&resolved, &tagged(APP, "src-m")).is_empty());
        assert_eq!(
            lines(&not_read),
            [format!("{SHOP}-src-m: read by product App, which listed it first: containers 'shop-*' are read there, not by this source")]
        );
        // The own product does not win a tie for being the own product.
        let own = configuration_with_own_tie();
        let (resolved, _) = resolve(&own, &names());
        assert_eq!(excludes(&resolved, "src-m"), ["shop-"]);
        assert!(excludes(&resolved, &tagged(APP, "src-m")).is_empty());
    }

    fn configuration_with_own_tie() -> HostConfiguration {
        configuration(vec![
            file(
                "source-m",
                json!({ "src-m": module("ffffffff-0000-4000-8000-000000000009", &[("shop-", true, T1)]) }),
            ),
            file(
                &format!("{APP}-source-m"),
                json!({ tagged(APP, "src-m"): module(APP_ID, &[("shop-", true, T1)]) }),
            ),
        ])
    }

    /// Finding 1 of the review of 2026-12-15: an exact name is one container. A convention reading
    /// `shop-` leaves out `shop-api` itself and still reads `shop-api-admin`.
    #[test]
    fn a_convention_yields_an_exact_name_and_keeps_the_longer_names() {
        let configuration = configuration(vec![
            file(
                "source-containers",
                json!({ "src-containers": docker(&["shop-"], &[]) }),
            ),
            file(
                &format!("{APP}-source-container-api"),
                json!({ tagged(APP, "src-container-api"): module(APP_ID, &[("shop-api", false, T1)]) }),
            ),
        ]);
        let (resolved, not_read) = resolve(&configuration, &names());

        assert!(excludes(&resolved, "src-containers").is_empty());
        assert_eq!(exact(&resolved, "src-containers"), ["shop-api"]);
        assert!(not_read.is_empty());
    }

    /// An exact name and a longer prefix meet nowhere: `shop-api` and `shop-api-` are two sets.
    #[test]
    fn an_exact_name_and_a_longer_prefix_do_not_meet() {
        let configuration = configuration(vec![
            file(
                "source-m",
                json!({ "src-m": module(OWN_ID, &[("shop-api", false, T2)]) }),
            ),
            file(
                &format!("{APP}-source-m"),
                json!({ tagged(APP, "src-m"): module(APP_ID, &[("shop-api-", true, T1)]) }),
            ),
        ]);
        assert_eq!(
            resolve(&configuration, &names()),
            (configuration.clone(), vec![])
        );
    }

    /// A module source reads before an administrator's explicit source of another product, the
    /// own product's included.
    #[test]
    fn a_module_source_reads_before_another_products_explicit_source() {
        let configuration = configuration(vec![
            file(
                "source-shop",
                json!({ "src-shop": docker(&["shop-"], &[]) }),
            ),
            file(
                &format!("{APP}-source-m"),
                json!({ tagged(APP, "src-m"): module(APP_ID, &[("shop-api", false, T2), ("shop-worker-", true, T2)]) }),
            ),
        ]);
        let (resolved, not_read) = resolve(&configuration, &names());

        assert_eq!(excludes(&resolved, "src-shop"), ["shop-worker-"]);
        assert_eq!(exact(&resolved, "src-shop"), ["shop-api"]);
        assert_eq!(
            lines(&not_read),
            [
                "src-shop: read by product App, whose module lists it: container 'shop-api' is read there, not by this source",
                "src-shop: read by product App, whose module lists it: containers 'shop-worker-*' are read there, not by this source",
            ]
        );
    }

    /// Two products' modules with overlapping prefixes: each container goes to the one that
    /// listed it first, name by name, whatever the product's other names.
    #[test]
    fn two_products_overlapping_prefixes_go_name_by_name_to_the_first_listed() {
        let configuration = configuration(vec![
            file(
                &format!("{APP}-source-m"),
                json!({ tagged(APP, "src-m"): module(APP_ID, &[("shop-", true, T2), ("cart-a", true, T1)]) }),
            ),
            file(
                &format!("{SHOP}-source-m"),
                json!({ tagged(SHOP, "src-m"): module(SHOP_ID, &[("shop-api-", true, T1), ("cart-", true, T2)]) }),
            ),
        ]);
        let (resolved, not_read) = resolve(&configuration, &names());

        // shop-api-* to Shop (listed at T1, App's shop- at T2); cart-a* to App (T1 before T2).
        assert_eq!(excludes(&resolved, &tagged(APP, "src-m")), ["shop-api-"]);
        assert_eq!(excludes(&resolved, &tagged(SHOP, "src-m")), ["cart-a"]);
        assert_eq!(
            lines(&not_read),
            [
                format!("{SHOP}-src-m: read by product App, which listed it first: containers 'cart-a*' are read there, not by this source"),
                format!("{APP}-src-m: read by product Shop, which listed it first: containers 'shop-api-*' are read there, not by this source"),
            ]
        );
    }

    /// The server's division inside a product (`leaveOut`) holds while the module source is
    /// applied: the convention leaves the module's prefix and exact name out.
    #[test]
    fn a_source_leaves_out_what_an_applied_module_source_of_its_product_reads() {
        let configuration = within_one_product();
        let (resolved, not_read) = resolve(&configuration, &BTreeMap::new());

        assert_eq!(excludes(&resolved, "src-containers"), ["shop-worker-"]);
        assert_eq!(exact(&resolved, "src-containers"), ["shop-api"]);
        assert!(not_read.is_empty());
    }

    /// Finding 2 of the review: a module source the host refuses (its policy, say) reads nothing,
    /// so the convention keeps reading its containers.
    #[test]
    fn a_module_source_not_applied_leaves_the_other_source_reading_its_containers() {
        let configuration = within_one_product();
        let (resolved, not_read) = resolve_with(&configuration, &BTreeMap::new(), &|id| {
            id != "src-container-api"
        });

        assert_eq!(resolved, configuration);
        assert!(not_read.is_empty());
    }

    fn within_one_product() -> HostConfiguration {
        let mut convention = docker(&["shop-"], &[]);
        convention["leaveOut"] = json!([{
            "source": "src-container-api",
            "containers": [{"name": "shop-api"}, {"name": "shop-worker-", "prefix": true}],
        }]);
        configuration(vec![
            file("source-containers", json!({ "src-containers": convention })),
            file(
                "source-container-api",
                json!({ "src-container-api": module(OWN_ID, &[("shop-api", false, T1), ("shop-worker-", true, T1)]) }),
            ),
        ])
    }

    /// A `leaveOut` naming a source of another product, or one that is not a module's, is not the
    /// product's division: nothing is left out for it.
    #[test]
    fn a_leave_out_for_another_products_source_is_ignored() {
        let mut convention = docker(&["shop-"], &[]);
        convention["leaveOut"] =
            json!([{"source": tagged(APP, "src-m"), "containers": [{"name": "shop-api"}]}]);
        let configuration = configuration(vec![
            file("source-containers", json!({ "src-containers": convention })),
            file(
                &format!("{APP}-source-m"),
                json!({ tagged(APP, "src-m"): module(APP_ID, &[("web-api", false, T1)]) }),
            ),
        ]);
        let (resolved, _) = resolve(&configuration, &names());

        assert!(exact(&resolved, "src-containers").is_empty());
    }

    /// Finding 3 of the review: the division inside a product does not make its source "cut into"
    /// a prefix another product shares. The own product's admin source reads `shop-` whole for the
    /// decision (its leaveOut is the product's own), so App's explicit `shop-` leaves `shop-` out
    /// and nothing is read twice; inside the own product the module reads `shop-api-`.
    #[test]
    fn the_division_inside_a_product_does_not_cut_into_what_two_products_share() {
        let mut shop = docker(&["shop-"], &[]);
        shop["leaveOut"] = json!([{"source": "src-container-api", "containers": [{"name": "shop-api-", "prefix": true}]}]);
        let configuration = configuration(vec![
            file("source-shop", json!({ "src-shop": shop })),
            file(
                "source-container-api",
                json!({ "src-container-api": module(OWN_ID, &[("shop-api-", true, T1)]) }),
            ),
            file(
                &format!("{APP}-source-shop"),
                json!({ tagged(APP, "src-shop"): docker(&["shop-"], &[]) }),
            ),
        ]);
        let (resolved, not_read) = resolve(&configuration, &names());

        assert_eq!(excludes(&resolved, "src-shop"), ["shop-api-"]);
        assert_eq!(excludes(&resolved, &tagged(APP, "src-shop")), ["shop-"]);
        assert!(excludes(&resolved, "src-container-api").is_empty());
        assert_eq!(
            lines(&not_read),
            [
                format!("{APP}-src-shop: read by {OWN_PRODUCT}, whose module lists it: containers 'shop-api-*' are read there, not by this source"),
                format!("{APP}-src-shop: read by {OWN_PRODUCT}: containers 'shop-*' are read there, not by this source"),
            ]
        );
    }

    /// Requirement 3 with the products the other way: the other product reads `shop-` first, and
    /// the own module still takes its `shop-api-` from it; the own admin source leaves out all of
    /// `shop-`, so every container is read once.
    #[test]
    fn a_product_that_loses_a_prefix_keeps_its_modules_part_of_it() {
        let mut shop = docker(&["shop-"], &[]);
        shop["leaveOut"] = json!([{"source": tagged(APP, "src-container-api"), "containers": [{"name": "shop-api-", "prefix": true}]}]);
        let configuration = configuration(vec![
            file(
                "source-shop",
                json!({ "src-shop": docker(&["shop-"], &[]) }),
            ),
            file(
                &format!("{APP}-source-shop"),
                json!({ tagged(APP, "src-shop"): shop }),
            ),
            file(
                &format!("{APP}-source-container-api"),
                json!({ tagged(APP, "src-container-api"): module(APP_ID, &[("shop-api-", true, T1)]) }),
            ),
        ]);
        let (resolved, _) = resolve(&configuration, &names());

        assert_eq!(excludes(&resolved, "src-shop"), ["shop-api-"]);
        assert_eq!(excludes(&resolved, &tagged(APP, "src-shop")), ["shop-"]);
        assert!(excludes(&resolved, &tagged(APP, "src-container-api")).is_empty());
    }

    /// A module source the policy refuses takes nothing from another product either.
    #[test]
    fn a_source_not_applied_takes_nothing_from_another_product() {
        let configuration = configuration(vec![
            file(
                "source-containers",
                json!({ "src-containers": docker(&["shop-"], &[]) }),
            ),
            file(
                &format!("{APP}-source-m"),
                json!({ tagged(APP, "src-m"): module(APP_ID, &[("shop-api", false, T1)]) }),
            ),
        ]);
        let (resolved, not_read) =
            resolve_with(&configuration, &names(), &|id| id != tagged(APP, "src-m"));

        assert_eq!(resolved, configuration);
        assert!(not_read.is_empty());
    }
}
