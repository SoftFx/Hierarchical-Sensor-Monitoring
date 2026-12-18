//! One container read once on a host (#2118): which `docker_logs` source reads a container that
//! several sources name, on a host whose agent ships several products ("one agent, many
//! products") and inside one product whose modules read containers.
//!
//! The server composes each product's configuration alone, so only the host sees that two products
//! name one container. The applier asks [`decide`] before it stages anything, and again each time
//! it finds a product that is not clean, so nothing is left out for a source that is not in effect:
//!
//! * A product is **clean** when every file sent for it will be in effect in the version sent, its
//!   pipeline included (nothing refused, kept or not removed). Only clean products take part: the
//!   sources of any other product read what they were sent to read, possibly twice, and nobody
//!   leaves a container to them.
//! * **Between products** the strongest source that names a container reads it and the others leave
//!   it out: a module's source before any other (the earliest `enteredAt` first, then the lower
//!   product id), then the other sources (the agent's own product first, then by tag). A
//!   containers convention takes nothing. Neither does a source that does not read all of its
//!   containers (an image, label, name or container id it is narrowed by, or a drop in the stamp
//!   of a source that is no module's).
//! * **Within a product** a source leaves out what `leaveOut` names for a module's source that
//!   lists it.
//! * A source that would leave out more than [`MAX_LISTED_CONTAINERS`] exact names leaves out
//!   nothing.
//!
//! What a source leaves out is its spec's `leftOut`, which only the helper writes: without it the
//! spec is as the server sent it ([`as_sent`]). What the sources say of it ([`said`]) is worked
//! out from the files in effect, however they came to be: two sources that can read one container,
//! neither leaving it out, both say `read twice`.
//!
//! Folders (two products naming one folder) are not decided here.

use std::collections::{BTreeMap, BTreeSet};

use serde_json::{json, Value};

use crate::additional::tag_of_name;
use crate::docker_files;
use crate::host_config::ConfigFile;
use crate::platform::PathFlavor;
use crate::schema::{
    DockerLogsSourceSpec, FileSpec, LeftOut, NamedContainer, SourceSpec, TransformSpec,
    MAX_LISTED_CONTAINERS,
};
use crate::status::NotRead;
use crate::topology::configured_source;

/// The key of a containers convention: `src-containers` (the server keys the convention's source
/// `containers`, ahead of any other source).
pub const CONVENTION_SOURCE: &str = "src-containers";
/// What the agent's own product is called in a report: the helper is not told its name.
pub const OWN_PRODUCT: &str = "the agent's own product";

/// A product by its tag; `None`: the agent's own.
pub type ProductTag = Option<String>;

/// A `docker_logs` source.
struct Source {
    id: String,
    product: ProductTag,
    spec: DockerLogsSourceSpec,
    /// What it reads: a module source's names as listed, any other's `includeContainers` as
    /// prefixes.
    names: Vec<NamedContainer>,
    /// Narrowed by images or labels, or by a drop in its file that the spec does not explain.
    narrowed: bool,
}

impl Source {
    fn convention(&self) -> bool {
        let tag = self.product.as_ref().map_or(0, |tag| tag.len() + 1);
        self.spec.module.is_none() && self.id[tag..] == *CONVENTION_SOURCE
    }

    /// It leaves all of `name` out.
    fn leaves(&self, name: &NamedContainer) -> bool {
        let excluded = |x: &String| name.name.starts_with(x.as_str());
        self.spec.exclude_containers.iter().any(excluded)
            || self.spec.left_out.iter().any(|left| left.covers(name))
    }

    /// As the reports of a source of `product` name it.
    fn shown_to(&self, product: &ProductTag, names: &BTreeMap<String, String>) -> String {
        match &self.product {
            same if same == product => format!("this product's source '{}'", self.id),
            Some(tag) => format!("product {}", names.get(tag).unwrap_or(tag)),
            None => OWN_PRODUCT.to_string(),
        }
    }
}

impl NamedContainer {
    /// Every container `other` names is named here too.
    fn covers(&self, other: &NamedContainer) -> bool {
        if self.prefix {
            other.name.starts_with(&self.name)
        } else {
            !other.prefix && other.name == self.name
        }
    }

    /// The containers both name, as one name; `None`: none.
    fn common(&self, other: &NamedContainer) -> Option<NamedContainer> {
        if self.covers(other) {
            Some(other.clone())
        } else {
            other.covers(self).then(|| self.clone())
        }
    }

    fn shown(&self) -> String {
        if self.prefix {
            format!("containers '{}*' are", self.name)
        } else {
            format!("container '{}' is", self.name)
        }
    }
}

impl LeftOut {
    fn covers(&self, name: &NamedContainer) -> bool {
        self.container.covers(name)
    }
}

/// The `docker_logs` sources of `specs`, by id. A spec outside the schema has none (the applier
/// refuses its file).
fn sources<'a>(specs: impl Iterator<Item = &'a Value>) -> Vec<Source> {
    let mut found = Vec::new();
    for spec in specs.filter(|spec| reads_containers(spec)) {
        let Ok(file) = FileSpec::parse_for(spec, PathFlavor::Posix) else {
            continue;
        };
        let drops = file
            .transforms
            .values()
            .any(|t| matches!(t, TransformSpec::Remap(remap) if remap.source.contains("abort")));
        for (id, source) in file.sources {
            let SourceSpec::DockerLogs(spec) = source else {
                continue;
            };
            let names = match &spec.module {
                Some(module) => module
                    .containers
                    .iter()
                    .map(|c| NamedContainer {
                        name: c.name.clone(),
                        prefix: c.prefix,
                    })
                    .collect(),
                None => spec
                    .include_containers
                    .iter()
                    .map(|name| NamedContainer {
                        name: name.clone(),
                        prefix: true,
                    })
                    .collect(),
            };
            found.push(Source {
                product: tag_of_name(&id).map(str::to_string),
                names,
                narrowed: !spec.include_images.is_empty()
                    || !spec.include_labels.is_empty()
                    || (drops && spec.module.is_none()),
                id,
                spec,
            });
        }
    }
    found.sort_by(|a, b| (&a.product, &a.id).cmp(&(&b.product, &b.id)));
    found
}

/// Whether a file's spec has a `docker_logs` source.
pub fn reads_containers(spec: &Value) -> bool {
    tables(spec)
        .any(|(_, source)| source.get("type").and_then(Value::as_str) == Some("docker_logs"))
}

fn tables(spec: &Value) -> impl Iterator<Item = (&String, &Value)> {
    spec.get("sources")
        .and_then(Value::as_object)
        .into_iter()
        .flatten()
}

/// `spec` with its sources' `leftOut` as `left` has it (by source id; none: no field).
fn with_left_out(spec: &Value, left: &BTreeMap<&str, &Vec<LeftOut>>) -> Value {
    let mut spec = spec.clone();
    if let Some(sources) = spec.get_mut("sources").and_then(Value::as_object_mut) {
        for (id, source) in sources.iter_mut() {
            let Some(source) = source.as_object_mut() else {
                continue;
            };
            source.remove("leftOut");
            if let Some(left) = left.get(id.as_str()).filter(|left| !left.is_empty()) {
                source.insert("leftOut".into(), json!(left));
            }
        }
    }
    spec
}

/// A file's spec as the server sent it: nothing left out for another source.
pub fn as_sent(spec: &Value) -> Value {
    with_left_out(spec, &BTreeMap::new())
}

/// What a file Vector keeps is known to read when only its text is: the names it includes, as this
/// agent renders them (`crate::docker_files`) or one before 0.19.0 did. What it leaves out is not
/// known, so it counts as reading all.
pub fn of_text(text: &str) -> Value {
    let file: Value = serde_json::from_str(text).unwrap_or_default();
    let read: serde_json::Map<String, Value> = tables(&file)
        .filter_map(|(id, source)| {
            let id = configured_source(id);
            let include = match docker_files::filters_of(&file, id) {
                Some(names) => json!(names),
                None => source.get("include_containers")?.clone(),
            };
            Some((
                id.to_string(),
                json!({"type": "docker_logs", "includeContainers": include}),
            ))
        })
        .collect();
    json!({ "sources": read })
}

/// How strongly a source keeps `name`, the strongest first (see the module); conventions last.
fn strength(source: &Source, index: usize) -> (u8, &str, &str, &str) {
    let tag = source.product.as_deref().unwrap_or("");
    match &source.spec.module {
        Some(module) => (
            0,
            &module.containers[index].entered_at,
            &module.product,
            tag,
        ),
        None => (1 + u8::from(source.convention()), "", "", tag),
    }
}

/// Write into each container source of `files` what it leaves out (see the module), for the
/// products but those `not_clean` names.
pub fn decide(files: &mut [ConfigFile], not_clean: &BTreeSet<ProductTag>) {
    let mut sources = sources(files.iter().map(|file| &file.spec));
    sources.retain(|source| !not_clean.contains(&source.product));
    let mut left: Vec<Vec<LeftOut>> = sources.iter().map(|_| Vec::new()).collect();
    let leave = |left: &mut Vec<LeftOut>, container: NamedContainer, to: &Source| {
        if !left.iter().any(|known| known.covers(&container)) {
            left.push(LeftOut {
                container,
                to: to.id.clone(),
            });
        }
    };

    // Between products: each name takes from the weaker ones, the strongest first.
    let mut names: Vec<(usize, usize)> = Vec::new();
    if sources
        .iter()
        .any(|source| source.product != sources[0].product)
    {
        names = (0..sources.len())
            .flat_map(|s| (0..sources[s].names.len()).map(move |n| (s, n)))
            .collect();
        names.sort_by_key(|&(s, n)| (strength(&sources[s], n), s, n));
    }
    for (position, &(by, n)) in names.iter().enumerate() {
        let taker = &sources[by];
        if taker.narrowed || taker.convention() || !taker.spec.exclude_containers.is_empty() {
            continue;
        }
        for &(from, theirs) in &names[position + 1..] {
            let weaker = &sources[from];
            if weaker.product == taker.product {
                continue;
            }
            let Some(both) = taker.names[n].common(&weaker.names[theirs]) else {
                continue;
            };
            // What the taker left out itself is read elsewhere; when part of it is read by the very
            // source it would take the rest from, both read the rest.
            let given = left[by].iter().any(|known| {
                known.covers(&both)
                    || (known.to == weaker.id && known.container.common(&both).is_some())
            });
            if !given {
                leave(&mut left[from], both, taker);
            }
        }
    }

    // Within each product.
    for (index, source) in sources.iter().enumerate() {
        for asked in &source.spec.leave_out {
            let Some(module) = sources.iter().find(|module| {
                module.id == asked.source
                    && module.product == source.product
                    && module.spec.module.is_some()
                    && !module.narrowed
            }) else {
                continue;
            };
            for name in &asked.containers {
                if module.names.iter().any(|listed| listed.covers(name))
                    && !module
                        .spec
                        .exclude_containers
                        .iter()
                        .any(|x| x.starts_with(&name.name) || name.name.starts_with(x.as_str()))
                {
                    leave(&mut left[index], name.clone(), module);
                }
            }
        }
    }

    for left in &mut left {
        if left.iter().filter(|left| !left.container.prefix).count() > MAX_LISTED_CONTAINERS {
            left.clear();
        }
    }
    let left: BTreeMap<&str, &Vec<LeftOut>> = sources
        .iter()
        .map(|source| source.id.as_str())
        .zip(&left)
        .collect();
    for file in files.iter_mut().filter(|file| reads_containers(&file.spec)) {
        file.spec = with_left_out(&file.spec, &left);
    }
}

/// What the container sources say of one another.
#[derive(Clone, Debug, Default, PartialEq)]
pub struct Said {
    /// The sources that leave containers to another product's source (a convention does so
    /// silently).
    pub not_read: Vec<NotRead>,
    /// The sources that read containers another source reads too.
    pub read_twice: Vec<NotRead>,
}

/// What the sources of the files in effect (their specs, with what each leaves out) say. `names`:
/// each additional product's name by tag.
pub fn said<'a>(specs: impl Iterator<Item = &'a Value>, names: &BTreeMap<String, String>) -> Said {
    let sources = sources(specs);
    let mut said = Said::default();
    let entry = |source: &Source, detail: String| NotRead {
        source: source.id.clone(),
        container: None,
        detail,
    };
    for source in sources.iter().filter(|source| !source.convention()) {
        for left in &source.spec.left_out {
            let Some(reader) = sources.iter().find(|reader| reader.id == left.to) else {
                continue;
            };
            if reader.product == source.product {
                continue;
            }
            let why = match (&reader.spec.module, &source.spec.module) {
                (Some(_), Some(_)) => ", which listed it first",
                (Some(_), None) => ", whose module lists it",
                _ => "",
            };
            said.not_read.push(entry(
                source,
                format!(
                    "read by {}{why}: {} read there, not by this source",
                    reader.shown_to(&source.product, names),
                    left.container.shown()
                ),
            ));
        }
    }
    for (index, one) in sources.iter().enumerate() {
        for other in &sources[index + 1..] {
            let both: BTreeSet<NamedContainer> = one
                .names
                .iter()
                .flat_map(|a| other.names.iter().filter_map(|b| a.common(b)))
                .filter(|both| !one.leaves(both) && !other.leaves(both))
                .collect();
            for both in both {
                for (source, reader) in [(one, other), (other, one)] {
                    said.read_twice.push(entry(
                        source,
                        format!(
                            "{} read here and by {} too",
                            both.shown(),
                            reader.shown_to(&source.product, names)
                        ),
                    ));
                }
            }
        }
    }
    said
}

#[cfg(test)]
mod tests {
    use super::*;

    const APP: &str = "p0a1b2c3d";
    const SHOP: &str = "p9f8e7d6c";

    /// A module source of product number `product`: names (`x-`: a prefix) and the day listed.
    fn module(product: u8, listed: &[(&str, u8)]) -> Value {
        let containers: Vec<Value> = listed
            .iter()
            .map(|(name, day)| {
                json!({
                    "name": name, "prefix": name.ends_with('-'),
                    "enteredAt": format!("2026-12-{day:02}T10:00:00.0000000Z")
                })
            })
            .collect();
        json!({
            "type": "docker_logs",
            "includeContainers": listed.iter().map(|(name, _)| *name).collect::<Vec<_>>(),
            "module": {
                "product": format!("0000000{product}-0000-4000-8000-000000000000"),
                "containers": containers,
            },
        })
    }

    fn plain(include: &[&str]) -> Value {
        json!({"type": "docker_logs", "includeContainers": include})
    }

    fn leaving(mut source: Value, module: &str, names: &[&str]) -> Value {
        let names: Vec<Value> = names
            .iter()
            .map(|name| json!({"name": name, "prefix": name.ends_with('-')}))
            .collect();
        source["leaveOut"] = json!([{"source": module, "containers": names}]);
        source
    }

    /// One file per source, with its stamp.
    fn files(sources: &[(&str, Value)]) -> Vec<ConfigFile> {
        sources
            .iter()
            .map(|(id, source)| ConfigFile {
                name: format!("{id}.json"),
                version: "1".into(),
                spec: json!({
                    "sources": {*id: source},
                    "transforms": {format!("{id}-stamp"): {
                        "type": "remap", "inputs": [id], "source": ".x = 1"
                    }}
                }),
            })
            .collect()
    }

    /// What each source leaves out (`<source>: <name> -> <reader>`), and what is said.
    fn decided(files: &mut [ConfigFile]) -> (Vec<String>, Said) {
        decide(files, &BTreeSet::new());
        let left = sources(files.iter().map(|file| &file.spec))
            .iter()
            .flat_map(|source| {
                let shown = |left: &LeftOut| {
                    let star = if left.container.prefix { "*" } else { "" };
                    format!(
                        "{}: {}{star} -> {}",
                        source.id, left.container.name, left.to
                    )
                };
                source.spec.left_out.iter().map(shown).collect::<Vec<_>>()
            })
            .collect();
        let names = BTreeMap::from([
            (APP.to_string(), "App".to_string()),
            (SHOP.to_string(), "Shop".to_string()),
        ]);
        (left, said(files.iter().map(|file| &file.spec), &names))
    }

    fn lines(entries: &[NotRead]) -> Vec<String> {
        entries.iter().map(NotRead::line).collect()
    }

    /// The first real use: one product that lists its own containers. Its convention leaves them to
    /// its modules, each read once, nothing said; an entry for a name the module does not list
    /// is ignored (finding 23).
    #[test]
    fn one_product_reads_each_of_its_containers_once() {
        let convention = leaving(plain(&["app-"]), "src-m", &["app-api", "app-job-"]);
        let mut all = files(&[
            (CONVENTION_SOURCE, convention.clone()),
            ("src-m", module(1, &[("app-api", 1), ("app-job-", 1)])),
        ]);
        let (left, said) = decided(&mut all);
        assert_eq!(
            left,
            [
                "src-containers: app-api -> src-m",
                "src-containers: app-job-* -> src-m"
            ]
        );
        assert_eq!(said, Said::default());

        let mut all = files(&[
            (CONVENTION_SOURCE, convention),
            ("src-m", module(1, &[("app-web", 1)])),
        ]);
        let (left, said) = decided(&mut all);
        assert!(left.is_empty(), "{left:?}");
        assert_eq!(
            said.read_twice.len(),
            2,
            "the server left app-web out of leaveOut"
        );
    }

    /// The order between products, and what each source that loses a name says.
    #[test]
    fn the_strongest_source_of_the_products_reads() {
        let app = |id: &str| format!("{APP}-{id}");
        let (first, admin, convention) = (app("src-m"), app("src-x"), app(CONVENTION_SOURCE));
        let mut all = files(&[
            (
                "src-m",
                module(2, &[("app-api", 2), ("app-web", 1), ("app-job", 1)]),
            ),
            ("src-a", plain(&["gw-"])),
            (
                &first,
                module(1, &[("app-api", 1), ("app-web", 2), ("app-job", 1)]),
            ),
            (&admin, plain(&["app-api", "gw-in"])),
            (&convention, plain(&["gw-"])),
        ]);
        let (left, said) = decided(&mut all);
        assert_eq!(
            left,
            [
                format!("src-m: app-api -> {first}"),
                format!("src-m: app-job -> {first}"),
                format!("{convention}: gw-* -> src-a"),
                format!("{first}: app-web -> src-m"),
                format!("{admin}: gw-in* -> src-a"),
            ]
        );
        assert_eq!(
            lines(&said.not_read),
            [
                "src-m: read by product App, which listed it first: container 'app-api' is read there, not by this source".to_string(),
                "src-m: read by product App, which listed it first: container 'app-job' is read there, not by this source".to_string(),
                format!("{first}: read by the agent's own product, which listed it first: container 'app-web' is read there, not by this source"),
                format!("{admin}: read by the agent's own product: containers 'gw-in*' are read there, not by this source"),
            ]
        );
        // Two sources of App name app-api and the server did not divide them: both say it.
        assert_eq!(
            lines(&said.read_twice),
            [
                format!("{first}: container 'app-api' is read here and by this product's source '{admin}' too"),
                format!("{admin}: container 'app-api' is read here and by this product's source '{first}' too"),
            ]
        );
    }

    /// A source that does not read all its containers takes none (findings 5 and 6): by image,
    /// label, container id or name, or by a drop in its stamp. Nor does a convention. Both read.
    #[test]
    fn a_source_that_reads_only_some_of_its_containers_takes_none() {
        let id = "5d20c97e41ab84f6103be7295cda0b8e6f1347d2a95c80fe61b23d7a4c95e018";
        let mut cases: Vec<(String, Vec<ConfigFile>)> = Vec::new();
        for (field, value) in [
            ("includeImages", "shop/api"),
            ("includeLabels", "team=blue"),
            ("excludeContainers", "app-api"),
            ("excludeContainers", id),
        ] {
            let mut narrowed = plain(&["app-"]);
            narrowed[field] = json!([value]);
            cases.push((format!("{field} {value}"), files(&[("src-a", narrowed)])));
        }
        let mut dropping = files(&[("src-a", plain(&["app-"]))]);
        dropping[0].spec["transforms"]["src-a-stamp"]["source"] =
            json!("if includes([\"x\"], string(.image) ?? \"\") { abort }");
        cases.push(("a drop in the stamp".into(), dropping));
        cases.push((
            "convention".into(),
            files(&[(CONVENTION_SOURCE, plain(&["app-"]))]),
        ));
        let theirs = format!("{SHOP}-{CONVENTION_SOURCE}");
        for (name, mut all) in cases {
            all.extend(files(&[(&theirs, plain(&["app-", "gw-"]))]));
            let (left, said) = decided(&mut all);
            assert!(left.is_empty(), "{name}: {left:?}");
            assert_eq!(said.read_twice.len(), 2, "{name}: {said:?}");
        }
    }

    /// Finding 17: what is said is what is left at the end, not what was met on the way. `A` reads
    /// some of `app-api`, so both other products read it; `B` takes all of `app-` from `C`.
    #[test]
    fn nothing_is_said_of_what_a_later_product_took() {
        let (b, c) = (
            format!("{APP}-src-b"),
            format!("{SHOP}-{CONVENTION_SOURCE}"),
        );
        let mut narrowed = plain(&["app-api"]);
        narrowed["includeImages"] = json!(["x"]);
        let mut all = files(&[
            ("src-a", narrowed),
            (&b, plain(&["app-"])),
            (&c, plain(&["app-", "jobs-"])),
        ]);
        let (left, said) = decided(&mut all);
        assert_eq!(left, [format!("{c}: app-* -> {b}")]);
        assert_eq!(
            lines(&said.read_twice),
            [
                "src-a: containers 'app-api*' are read here and by product App too".to_string(),
                format!(
                    "{b}: containers 'app-api*' are read here and by the agent's own product too"
                ),
            ]
        );
    }

    /// Two products each listed a part of the other's prefix first: the part goes to who listed it
    /// first, and the rest is read by both rather than by nobody.
    #[test]
    fn a_source_does_not_take_the_rest_from_the_one_that_reads_a_part_for_it() {
        let shop = format!("{SHOP}-src-m");
        let mut all = files(&[
            ("src-m", module(1, &[("app-web", 1), ("app-", 3)])),
            (&shop, module(2, &[("app-", 2)])),
        ]);
        let (left, said) = decided(&mut all);
        assert_eq!(left, [format!("{shop}: app-web -> src-m")]);
        assert_eq!(said.read_twice.len(), 2, "{said:?}");
    }

    /// Point 5: past 256 exact names a source leaves out none of them and says it.
    #[test]
    fn past_the_most_exact_names_a_source_leaves_out_none() {
        for (count, limit) in [
            (MAX_LISTED_CONTAINERS, true),
            (MAX_LISTED_CONTAINERS + 1, false),
        ] {
            let names: Vec<String> = (0..count).map(|i| format!("app-{i}")).collect();
            let one: Vec<(&str, u8)> = names[..200].iter().map(|n| (n.as_str(), 1)).collect();
            let two: Vec<(&str, u8)> = names[200..].iter().map(|n| (n.as_str(), 1)).collect();
            let theirs = format!("{SHOP}-{CONVENTION_SOURCE}");
            let mut all = files(&[
                ("src-1", module(1, &one)),
                ("src-2", module(1, &two)),
                (&theirs, plain(&["app-"])),
            ]);
            let (left, said) = decided(&mut all);
            assert_eq!(left.len(), if limit { count } else { 0 });
            assert_eq!(said.read_twice.len(), if limit { 0 } else { 2 * count });
        }
    }

    /// A product that is not clean takes nothing and leaves nothing, its own `leaveOut` included.
    #[test]
    fn a_product_that_is_not_clean_reads_what_it_was_sent() {
        let theirs = format!("{SHOP}-src-a");
        let convention = leaving(plain(&["app-"]), "src-m", &["app-api"]);
        let mut all = files(&[
            (CONVENTION_SOURCE, convention),
            ("src-m", module(1, &[("app-api", 1)])),
            (&theirs, plain(&["app-"])),
        ]);
        let sent = all.clone();
        decide(&mut all, &BTreeSet::new());
        assert_ne!(all, sent);
        decide(&mut all, &BTreeSet::from([None]));
        assert_eq!(all, sent, "what was left out before is taken out again");
    }

    /// Of a file whose spec is not known, what its text says: the names, nothing left out.
    #[test]
    fn a_text_without_its_spec_counts_as_reading_all_it_names() {
        let text = r#"{"sources": {"src-a": {"type": "docker_logs", "include_containers": ["app-"],
            "exclude_containers": ["app-api"]}, "src-f": {"type": "file"}}}"#;
        assert_eq!(
            of_text(text),
            json!({"sources": {"src-a": plain(&["app-"])}})
        );
    }
}
