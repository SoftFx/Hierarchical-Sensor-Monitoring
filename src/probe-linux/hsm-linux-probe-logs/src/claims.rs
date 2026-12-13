//! One container read once on a host that ships several products (#2118, "one agent, many
//! products"): which product's `docker_logs` source reads a container that two products' sources
//! name.
//!
//! The server composes each product's configuration alone, so on a host whose agent ships an
//! application product beside its own host product, a container both name is read twice: once
//! per product, every line stored twice. The helper sees every product's sources together
//! ([`crate::additional::merge`]) and decides here, per host:
//!
//! 1. **A convention yields to an explicit source.** A product's containers convention (its
//!    source `src-containers`, `<tag>-src-containers` for an additional product) leaves out the
//!    containers an explicit containers source of another product names: they are read once,
//!    under that product. Nothing is reported: that is what the convention is for.
//! 2. **Of two explicit sources, the first product reads.** Two explicit sources of different
//!    products that name the same containers: the first product in `rank` order reads them (the
//!    agent's own product first, then the additional products by their tag, the first 8 hex digits
//!    of the product's id), and the other source leaves them out and reports it (`read by product
//!    App: containers 'app-api*' are read there, not by this source`; the own product is "the
//!    agent's own product": the helper is not told its name) through its state
//!    ([`crate::status::NotRead`]): an administrator meant both.
//!
//! What a source names is its `includeContainers`: Vector matches a name (or an id) by its prefix,
//! and so does `excludeContainers`. Two prefixes name the same containers when one begins with the
//! other; the containers both name are those of the longer one, which the source that yields adds
//! to its `excludeContainers`. A source that yields never loses a container nobody else reads:
//!
//! * a source narrowed by images or labels (`includeImages`, `includeLabels`) reads some of its
//!   containers only, so it never takes a container from another source;
//! * a source that leaves some of those containers out (an `excludeContainers` longer than the
//!   prefix both name, as `app-worker-x` of `app-` against `app-worker-`) reads part of them only,
//!   so it yields them all instead: it adds the prefix both name to its own `excludeContainers` and
//!   reports it, and the other source reads all of them, the ones it left out too. This holds
//!   against a convention as well (the convention would lose the ones the explicit source leaves
//!   out). When the other source does not read them whole either (narrowed, or an exclude of its
//!   own that cuts into them), neither yields: they are read by both, as before.
//!
//! Folders (two products naming one folder) are not decided here.
//!
//! The decision is a function of the configuration and the product names alone, and the same on
//! a configuration it has already decided ([`resolve`] of its own result changes nothing and
//! reports the same), so the status of a pass is read off the configuration in effect.

use std::collections::{BTreeMap, BTreeSet};

use serde_json::Value;

use crate::additional::tag_of_name;
use crate::host_config::HostConfiguration;
use crate::status::NotRead;

/// The key of a containers convention: `src-containers` (the server keys the convention's source
/// `containers`, ahead of any other source).
pub const CONVENTION_SOURCE: &str = "src-containers";
/// What the agent's own product is called in a report: the helper is not told its name.
pub const OWN_PRODUCT: &str = "the agent's own product";

/// A `docker_logs` source as the decision sees it.
#[derive(Debug)]
struct Docker {
    /// Its component id.
    id: String,
    /// The product's tag; `None`: the own product.
    tag: Option<String>,
    convention: bool,
    include: Vec<String>,
    exclude: Vec<String>,
    /// Narrowed by images or labels: it reads some of its containers only.
    narrowed: bool,
}

/// The order in which products read a container two explicit sources name: the own product
/// first, then the additional products by tag.
fn rank(tag: Option<&str>) -> (bool, &str) {
    (tag.is_some(), tag.unwrap_or(""))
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

fn overlap(a: &str, b: &str) -> bool {
    a.starts_with(b) || b.starts_with(a)
}

/// The containers two prefixes both name, as one prefix (the longer); `None`: none.
fn common<'a>(a: &'a str, b: &'a str) -> Option<&'a str> {
    if a.starts_with(b) {
        Some(a)
    } else if b.starts_with(a) {
        Some(b)
    } else {
        None
    }
}

/// An exclude longer than `prefix` that begins with it: the source reads part of those containers.
fn cuts_into(excludes: &[&String], prefix: &str) -> bool {
    excludes
        .iter()
        .any(|x| x.len() > prefix.len() && x.starts_with(prefix))
}

/// An exclude that `prefix` begins with (shorter only, unless `or_equal`): the source reads none
/// of those containers.
fn covers(excludes: &[&String], prefix: &str, or_equal: bool) -> bool {
    excludes.iter().any(|x| {
        prefix.starts_with(x.as_str())
            && (x.len() < prefix.len() || (or_equal && x.len() == prefix.len()))
    })
}

fn dockers(configuration: &HostConfiguration) -> Vec<Docker> {
    let mut found = Vec::new();
    for file in &configuration.files {
        let Some(sources) = file.spec.get("sources").and_then(Value::as_object) else {
            continue;
        };
        for (id, source) in sources {
            let Some(table) = source.as_object() else {
                continue;
            };
            if table.get("type").and_then(Value::as_str) != Some("docker_logs") {
                continue;
            }
            let tag = tag_of_name(id).map(str::to_string);
            let key = match &tag {
                Some(tag) => &id[tag.len() + 1..],
                None => id.as_str(),
            };
            found.push(Docker {
                id: id.clone(),
                tag,
                convention: key == CONVENTION_SOURCE,
                include: strings(table, "includeContainers"),
                exclude: strings(table, "excludeContainers"),
                narrowed: !strings(table, "includeImages").is_empty()
                    || !strings(table, "includeLabels").is_empty(),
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

/// The configuration with each container read once, and what the explicit sources that yield
/// report. `names`: each additional product's name by tag, for the reports.
pub fn resolve(
    configuration: &HostConfiguration,
    names: &BTreeMap<String, String>,
) -> (HostConfiguration, Vec<NotRead>) {
    let sources = dockers(configuration);
    let mut not_read = Vec::new();
    let products = sources
        .iter()
        .map(|s| s.tag.clone())
        .collect::<BTreeSet<_>>();
    if products.len() < 2 {
        return (configuration.clone(), not_read);
    }
    // What sources before each one took from it, and what it leaves out because of that, by index.
    let mut claimed: Vec<Vec<String>> = vec![Vec::new(); sources.len()];
    let mut added: BTreeMap<usize, Vec<String>> = BTreeMap::new();
    let mut reported: BTreeSet<(usize, String)> = BTreeSet::new();
    // The explicit sources take in rank order, so when one takes, all that sources before it took
    // from it is known: what it leaves out for them is read by them, and does not keep it from
    // taking (a configuration already decided has those in its excludes, so it decides the same).
    let reader = |index: usize| match &sources[index].tag {
        Some(tag) => format!(
            "product {}",
            names.get(tag).map_or(tag.as_str(), String::as_str)
        ),
        None => OWN_PRODUCT.to_string(),
    };
    let report = |source: usize, reader: String, prefix: &str| NotRead {
        source: sources[source].id.clone(),
        container: None,
        detail: format!(
            "read by {reader}: containers '{prefix}*' are read there, not by this source"
        ),
    };
    for claimer in 0..sources.len() {
        if sources[claimer].convention || sources[claimer].narrowed {
            continue;
        }
        let own_excludes: Vec<&String> = sources[claimer]
            .exclude
            .iter()
            .filter(|x| !claimed[claimer].contains(x))
            .collect();
        let others: Vec<usize> = (0..sources.len())
            .filter(|&other| other != claimer && sources[other].tag != sources[claimer].tag)
            // An explicit source takes from those after it only; a convention from anybody.
            .filter(|&other| sources[other].convention || other > claimer)
            .collect();
        // First what it yields: the containers it reads part of only (an exclude of its own cuts
        // into them) go whole to the other source, when that one reads them whole. What it yields
        // it leaves out, so it takes nothing under it below.
        let mut yielded: Vec<String> = Vec::new();
        for &other in &others {
            let their_excludes: Vec<&String> = sources[other]
                .exclude
                .iter()
                .filter(|x| !claimed[other].contains(x))
                .collect();
            for mine in &sources[claimer].include {
                for theirs in &sources[other].include {
                    let Some(both) = common(mine, theirs) else {
                        continue;
                    };
                    if !cuts_into(&own_excludes, both) || covers(&own_excludes, both, false) {
                        continue;
                    }
                    if sources[other].narrowed
                        || cuts_into(&their_excludes, both)
                        || covers(&their_excludes, both, true)
                    {
                        continue;
                    }
                    if reported.insert((claimer, both.to_string())) {
                        not_read.push(report(claimer, reader(other), both));
                    }
                    if !yielded.iter().any(|y| y == both) {
                        yielded.push(both.to_string());
                    }
                }
            }
        }
        for prefix in &yielded {
            let covered = sources[claimer]
                .exclude
                .iter()
                .chain(added.get(&claimer).into_iter().flatten())
                .any(|x| prefix.starts_with(x.as_str()));
            if !covered {
                added.entry(claimer).or_default().push(prefix.clone());
            }
        }
        let leaves_out: Vec<&String> = own_excludes.iter().copied().chain(yielded.iter()).collect();
        for &other in &others {
            let mut taken: Vec<String> = Vec::new();
            for mine in &sources[claimer].include {
                for theirs in &sources[other].include {
                    let Some(both) = common(mine, theirs) else {
                        continue;
                    };
                    if leaves_out.iter().any(|x| overlap(x, both)) {
                        continue;
                    }
                    if !taken.iter().any(|t| t == both) {
                        taken.push(both.to_string());
                    }
                }
            }
            for prefix in taken {
                if !sources[other].convention && reported.insert((other, prefix.clone())) {
                    not_read.push(report(other, reader(claimer), &prefix));
                }
                if !claimed[other].contains(&prefix) {
                    claimed[other].push(prefix.clone());
                }
                // Left out already (by itself, or by a shorter prefix): nothing to add.
                let covered = sources[other]
                    .exclude
                    .iter()
                    .chain(added.get(&other).into_iter().flatten())
                    .any(|x| prefix.starts_with(x.as_str()));
                if !covered {
                    added.entry(other).or_default().push(prefix);
                }
            }
        }
    }
    if added.is_empty() {
        return (configuration.clone(), not_read);
    }
    let by_id: BTreeMap<&str, &Vec<String>> = added
        .iter()
        .map(|(index, prefixes)| (sources[*index].id.as_str(), prefixes))
        .collect();
    let mut configuration = configuration.clone();
    for file in &mut configuration.files {
        let Some(table) = file.spec.get_mut("sources").and_then(Value::as_object_mut) else {
            continue;
        };
        for (id, source) in table.iter_mut() {
            let (Some(prefixes), Some(source)) = (by_id.get(id.as_str()), source.as_object_mut())
            else {
                continue;
            };
            let excludes = source
                .entry("excludeContainers")
                .or_insert_with(|| Value::Array(Vec::new()));
            if let Some(list) = excludes.as_array_mut() {
                for prefix in prefixes.iter() {
                    if !list.iter().any(|value| value.as_str() == Some(prefix)) {
                        list.push(Value::String(prefix.clone()));
                    }
                }
            }
        }
    }
    (configuration, not_read)
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::host_config::{ConfigFile, Secrets};
    use serde_json::json;

    const APP: &str = "p0a1b2c3d";
    const SHOP: &str = "p9f8e7d6c";

    fn docker(include: &[&str], exclude: &[&str]) -> Value {
        json!({ "type": "docker_logs", "includeContainers": include, "excludeContainers": exclude })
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

    fn excludes(configuration: &HostConfiguration, id: &str) -> Vec<String> {
        configuration
            .files
            .iter()
            .find_map(|f| f.spec["sources"].get(id))
            .and_then(|s| s.get("excludeContainers"))
            .and_then(Value::as_array)
            .map(|l| l.iter().map(|v| v.as_str().unwrap().to_string()).collect())
            .unwrap_or_default()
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
            not_read.iter().map(NotRead::line).collect::<Vec<_>>(),
            ["src-a: read by product App: containers 'app-worker-*' are read there, not by this source"]
        );
        assert_eq!(resolve(&resolved, &names()), (resolved.clone(), not_read));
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
            not_read.iter().map(NotRead::line).collect::<Vec<_>>(),
            ["src-a: read by product App: containers 'app-worker-*' are read there, not by this source"]
        );
        assert_eq!(resolve(&resolved, &names()), (resolved.clone(), not_read));
    }

    // A third product's source inside what the earlier one yields: the earlier one takes nothing
    // there, and the two later ones decide between them; still decided the same a second time.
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
            not_read.iter().map(NotRead::line).collect::<Vec<_>>(),
            [
                "src-a: read by product App: containers 'app-worker-*' are read there, not by this source".to_string(),
                format!("{SHOP}-src-c: read by product App: containers 'app-worker-a*' are read there, not by this source"),
            ]
        );
        assert_eq!(resolve(&resolved, &names()), (resolved.clone(), not_read));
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
    fn deciding_a_decided_configuration_changes_nothing_and_reports_the_same() {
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
        let (twice, again) = resolve(&once, &names());

        assert_eq!(once, twice);
        assert_eq!(reported, again);
        // The own explicit source reads app-api*, App the rest of app-*, Shop none of its prefixes;
        // the own convention none of app-*.
        assert_eq!(excludes(&once, "src-containers"), ["app-"]);
        assert_eq!(excludes(&once, &format!("{APP}-src-b")), ["app-api"]);
        assert_eq!(
            excludes(&once, &format!("{SHOP}-src-c")),
            ["app-api-v2", "app-shop-"]
        );
        // Each prefix a source leaves out is reported once, naming the first product that reads it.
        let lines: Vec<String> = reported.iter().map(NotRead::line).collect();
        assert_eq!(
            lines,
            [
                format!("{APP}-src-b: read by {OWN_PRODUCT}: containers 'app-api*' are read there, not by this source"),
                format!("{SHOP}-src-c: read by {OWN_PRODUCT}: containers 'app-api-v2*' are read there, not by this source"),
                format!("{SHOP}-src-c: read by product App: containers 'app-shop-*' are read there, not by this source"),
            ]
        );
    }
}
